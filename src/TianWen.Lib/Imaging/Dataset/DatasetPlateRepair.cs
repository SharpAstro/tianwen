using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.IO;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.Lib.Imaging.Dataset;

/// <summary>
/// <c>tianwen dataset repair-plates</c>: every plate of a starless-plates root (the store's, R8's, or the teacher's combined
/// plates) repaired against its master (<see cref="StarlessPlateRepair"/>) into a NEW root of the same layout, so the training
/// export reads it as it reads any store. The source root is only read.
/// </summary>
/// <remarks>
/// <para>The new root holds each repaired <c>&lt;stem&gt;_plate.fits</c> beside copies of the plate's sidecars the export reads
/// (<see cref="SideFileSuffixes"/>: its star catalogue, field profile and subtracted and inpainted footprints, which the repair
/// does not change), a record per plate in <c>stats/</c><see cref="StoreFileName"/> (what was done about the cores, and the
/// dig fill's share), and a provenance line per run. Resumable: a plate the store holds is skipped unless forced; create
/// <c>&lt;out&gt;/</c><see cref="StopFileName"/> to stop before the next plate.</para>
/// <para>Masters are looked for as <c>&lt;stem&gt;.fits</c> in the given folders, in order (a bake's <c>session-masters</c>).</para>
/// </remarks>
public static class DatasetPlateRepair
{
    /// <summary>The store's file name under <c>&lt;out&gt;/stats/</c>.</summary>
    public const string StoreFileName = "plate-repair.jsonl";

    /// <summary>The provenance file's name under <c>&lt;out&gt;/stats/</c>, a line per run.</summary>
    public const string ProvenanceFileName = "plate-repair.provenance.jsonl";

    /// <summary>The stop file in the output root: the run stops before its next plate and deletes it.</summary>
    public const string StopFileName = "repair.stop";

    /// <summary>The plate file's suffix after the stem.</summary>
    public const string PlateSuffix = "_plate.fits";

    /// <summary>The sidecars copied beside a repaired plate, by their suffix after the stem.</summary>
    public static readonly ImmutableArray<string> SideFileSuffixes =
        ["_plate.stars.csv", "_plate.profile.json", "_plate.subtracted.fits.gz", "_plate.inpainted.fits.gz"];

    /// <summary>A session id's plate stem, as a bake names its master and a store its plate (<c>/</c> and <c>|</c> become
    /// <c>_</c>).</summary>
    public static string StemOf(string sessionId) => SessionRegistrar.Sanitize(sessionId);

    /// <summary>What to run.</summary>
    /// <param name="PlatesDir">The source root's <c>plates</c> folder.</param>
    /// <param name="MasterDirs">The folders the masters are looked for in, in order.</param>
    /// <param name="OutputRoot">The new root: plates land in <c>plates/</c>, the store in <c>stats/</c>.</param>
    /// <param name="Catalogue">Which catalogue core protection asks.</param>
    /// <param name="Stems">Only these plates (by stem), or every plate when default (a caller that means a list passes it non-empty).</param>
    /// <param name="Force">Repair a plate the store already holds again.</param>
    /// <param name="CoreMinPeakSigma">The bar a core is looked for at (<see cref="StarlessPlateRepair.Repair"/>), or null for the finder's own.</param>
    public sealed record RunOptions(
        string PlatesDir, ImmutableArray<string> MasterDirs, string OutputRoot, CoreCatalogueChoice Catalogue = CoreCatalogueChoice.Auto,
        ImmutableArray<string> Stems = default, bool Force = false, double? CoreMinPeakSigma = null);

    /// <summary>One plate's record.</summary>
    public sealed record PlateRepairRecord(
        string Stem, DateTimeOffset RepairedUtc, string Master, string SourcePlate, int Width, int Height, int Channels,
        PlateCoreDecision Cores, int CoreCount, int GalaxyCores, int PeaksInCores, int StarsLeftOut, long CorePixels, double DigShare);

    /// <summary>What built a run's plates.</summary>
    public sealed record PlateRepairProvenance(
        DateTimeOffset StartedUtc, string Version, string? Commit, string PlatesDir, ImmutableArray<string> MasterDirs, string Catalogue, bool Force,
        double? CoreMinPeakSigma = null);

    /// <summary>What a run did.</summary>
    public sealed record RunResult(int Repaired, int Skipped, int Missing, int Failed, bool Stopped);

    /// <summary>Runs the repair.</summary>
    public static async Task<RunResult> RunAsync(RunOptions options, ICelestialObjectDB? embedded, ILogger? logger = null,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Directory.Exists(options.PlatesDir))
        {
            throw new DirectoryNotFoundException($"no plates folder at {options.PlatesDir}");
        }
        var outPlates = Path.Combine(options.OutputRoot, "plates");
        var statsDir = Path.Combine(options.OutputRoot, "stats");
        if (Path.GetFullPath(outPlates).Equals(Path.GetFullPath(options.PlatesDir), StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("the repaired plates go to a new root, never over the source plates", nameof(options));
        }
        Directory.CreateDirectory(outPlates);
        Directory.CreateDirectory(statsDir);
        var storePath = Path.Combine(statsDir, StoreFileName);
        var stopPath = Path.Combine(options.OutputRoot, StopFileName);
        if (File.Exists(stopPath))
        {
            File.Delete(stopPath);
            progress?.Report($"[repair] cleared a stop file left by an earlier run ({stopPath})");
        }
        var done = await JsonLinesFile.ReadLastPerKeyAsync(storePath, DatasetPlateRepairJsonContext.Default.PlateRepairRecord,
            static r => r.Stem, "plate repair store", logger, cancellationToken);
        await JsonLinesFile.AppendRecordAsync(Path.Combine(statsDir, ProvenanceFileName),
            new PlateRepairProvenance(DateTimeOffset.UtcNow, BuildInfo.Version, BuildInfo.CommitSha, options.PlatesDir, options.MasterDirs,
                CoreCatalogue.Word(options.Catalogue), options.Force, options.CoreMinPeakSigma),
            DatasetPlateRepairJsonContext.Default.PlateRepairProvenance, cancellationToken);

        var only = options.Stems.IsDefaultOrEmpty ? null : new HashSet<string>(options.Stems, StringComparer.Ordinal);
        var stems = FileEnumeration.EnumerateFiles(options.PlatesDir, PlateSuffix, recursive: false)
            .Select(static p => Path.GetFileName(p))
            .Where(static n => n.EndsWith(PlateSuffix, StringComparison.Ordinal))
            .Select(static n => n[..^PlateSuffix.Length])
            .Where(s => only is null || only.Contains(s))
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (only is not null)
        {
            var found = new HashSet<string>(stems, StringComparer.Ordinal);
            foreach (var unmatched in only.Where(s => !found.Contains(s)).Order(StringComparer.Ordinal))
            {
                progress?.Report($"[repair] requested but no plate of that stem in {options.PlatesDir}: {unmatched}");
            }
        }
        int repaired = 0, skipped = 0, missing = 0, failed = 0;
        foreach (var stem in stems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!options.Force && done.ContainsKey(stem))
            {
                skipped++;
                continue;
            }
            if (File.Exists(stopPath))
            {
                File.Delete(stopPath);
                progress?.Report($"[repair] stopped by {StopFileName} before {stem}");
                return new RunResult(repaired, skipped, missing, failed, Stopped: true);
            }
            var masterPath = options.MasterDirs.Select(d => Path.Combine(d, stem + ".fits")).FirstOrDefault(File.Exists);
            if (masterPath is null)
            {
                missing++;
                progress?.Report($"[repair] {stem}: no master in {string.Join(", ", options.MasterDirs)}, not repaired");
                continue;
            }
            try
            {
                var record = await RepairOneAsync(options, stem, masterPath, outPlates, embedded, progress, cancellationToken);
                await JsonLinesFile.AppendRecordAsync(storePath, record, DatasetPlateRepairJsonContext.Default.PlateRepairRecord, cancellationToken);
                repaired++;
                progress?.Report(string.Create(CultureInfo.InvariantCulture,
                    $"[repair] {stem}: cores {record.Cores} ({record.CoreCount} found, {record.GalaxyCores} a galaxy's, {record.StarsLeftOut} of {record.PeaksInCores} peaks left removed over all {record.CoreCount} cores, {record.CorePixels} px put back), dig fill {record.DigShare:P2}"));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
            {
                failed++;
                logger?.LogWarning(ex, "Plate repair failed for {Stem}", stem);
                progress?.Report($"[repair] {stem}: FAILED, {ex.Message}");
            }
        }
        return new RunResult(repaired, skipped, missing, failed, Stopped: false);
    }

    private static async Task<PlateRepairRecord> RepairOneAsync(RunOptions options, string stem, string masterPath, string outPlates,
        ICelestialObjectDB? embedded, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var sourcePlate = Path.Combine(options.PlatesDir, stem + PlateSuffix);
        if (!Image.TryReadFitsFile(masterPath, out var raw, out var wcs))
        {
            throw new InvalidDataException($"the master will not read: {masterPath}");
        }
        // Read as a master, as every step reads one: its uncovered ring (exact zero) is absent.
        var master = MasterAlignment.MaskAbsent(raw);
        raw.Release();
        if (!Image.TryReadFitsFile(sourcePlate, out var plate, out _))
        {
            master.Release();
            throw new InvalidDataException($"the plate will not read: {sourcePlate}");
        }
        try
        {
            if (master.Width != plate.Width || master.Height != plate.Height)
            {
                throw new InvalidDataException($"the plate is {plate.Width}x{plate.Height}, its master {master.Width}x{master.Height}");
            }
            var outcome = await StarlessPlateRepair.RepairAsync(master, wcs, plate, options.Catalogue, embedded,
                line => progress?.Report($"[repair] {stem}: {line}"), options.CoreMinPeakSigma, cancellationToken);
            var outPath = Path.Combine(outPlates, stem + PlateSuffix);
            OperationOutput.Write(outcome.Plate, outPath, wcs);
            foreach (var suffix in SideFileSuffixes)
            {
                var side = Path.Combine(options.PlatesDir, stem + suffix);
                if (File.Exists(side))
                {
                    File.Copy(side, Path.Combine(outPlates, stem + suffix), overwrite: true);
                }
            }
            if (!ReferenceEquals(outcome.Plate, plate))
            {
                outcome.Plate.Release();
            }
            return new PlateRepairRecord(stem, DateTimeOffset.UtcNow, masterPath, sourcePlate, plate.Width, plate.Height, plate.ChannelCount,
                outcome.Cores, outcome.CoreCount, outcome.GalaxyCores, outcome.PeaksInCores, outcome.StarsLeftOut, outcome.CorePixels, outcome.DigShare);
        }
        finally
        {
            master.Release();
            plate.Release();
        }
    }
}

[JsonSerializable(typeof(DatasetPlateRepair.PlateRepairRecord))]
[JsonSerializable(typeof(DatasetPlateRepair.PlateRepairProvenance))]
[JsonSourceGenerationOptions(WriteIndented = false, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    UseStringEnumConverter = true)]
internal partial class DatasetPlateRepairJsonContext : JsonSerializerContext;

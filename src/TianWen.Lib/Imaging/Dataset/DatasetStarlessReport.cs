using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging.Sources;
using TianWen.Lib.Imaging.StarRemoval;

namespace TianWen.Lib.Imaging.Dataset;

/// <summary>
/// R0's report (docs/plans/star-remover-training.md, "R0: the classical plate builder"): every named master through
/// <see cref="ClassicalStarRemover"/>, its plate and fill mask written beside each other, its measures appended to a JSONL
/// store as each master finishes and the markdown table re-rendered after each, so a stopped run keeps what it measured.
/// </summary>
public static class DatasetStarlessReport
{
    /// <summary>The store's file name under <c>&lt;out&gt;/stats/</c>.</summary>
    public const string StoreFileName = "starless-plates.jsonl";

    /// <summary>The markdown report's file name under <c>&lt;out&gt;/stats/</c>.</summary>
    public const string ReportFileName = "starless-plates.md";

    /// <summary>
    /// The provenance record's file name under <c>&lt;out&gt;/stats/</c>, beside the store: one line per run
    /// (<see cref="StarlessRunProvenance"/>), appended as the run starts, before its first master.
    /// </summary>
    /// <remarks>
    /// <para>A plate carries no record of the code that made it, as a bake's master does not (the bake's launcher writes
    /// <c>bake-provenance.json</c> for that, <c>tools/run-dataset-bake.ps1</c>). So every run says what built it: the
    /// library's version and commit (<see cref="BuildInfo"/>, the commit the SDK appends to the informational version,
    /// which is the one the launcher reads off the binary), when it started, and the builder's options.</para>
    /// <para>Lines, not one object: a run stopped and resumed under another commit keeps the record of both, and a
    /// master's <see cref="StarlessMasterRecord.MeasuredUtc"/> falls in the run that started last before it.</para>
    /// </remarks>
    public const string ProvenanceFileName = "starless-plates.provenance.jsonl";

    /// <summary>
    /// The stop file, in the output root: create it and the run stops before its NEXT master, the one in progress finished
    /// and recorded, so the next run (which skips every master the store holds) picks up exactly there. The run deletes the
    /// file as it honours it, and one left over from an earlier stop is cleared, with a warning, when a run starts.
    /// </summary>
    /// <remarks>It exists so a run over a whole pool, hours long, can be ended without ending the process, as the bake's
    /// <c>build.stop</c> does: a killed run leaves the master in progress with its plate written and no record.</remarks>
    public const string StopFileName = "starless.stop";

    /// <summary>What to run.</summary>
    /// <param name="Masters">The master FITS files.</param>
    /// <param name="OutputRoot">Plates land in <c>plates/</c>, the store and the report in <c>stats/</c>.</param>
    /// <param name="WritePlates">Write each plate and its fill mask.</param>
    /// <param name="ProbeHoles">Holes per radius for the fill probe; 0 skips it.</param>
    /// <param name="Force">Measure a master already in the store again (the new record wins).</param>
    /// <param name="ProfilesOnly">Build no plate: give each plate already in <c>plates/</c> its field profile
    /// (<see cref="StarlessFieldProfile"/>), measured as the builder measures it, where it has none (every one with
    /// <paramref name="Force"/>), and check it against the beta the store recorded for the plate.</param>
    /// <param name="Plate">The builder's knobs; null is the design's defaults.</param>
    /// <param name="Catalogue">The star catalogue asked, on a plate-solved master, which point sources can be stars
    /// (<see cref="ClassicalStarRemover.BuildAsync(Image, IReadOnlyList{FrameStar}, StarlessPlateOptions, ILogger, CancellationToken)"/>).</param>
    /// <param name="GiantsFirst">Take the giant stars out by measurement before the builder sees a master
    /// (<see cref="ClassicalStarRemover.BuildAfterGiantsAsync"/>). Not read by a <paramref name="ProfilesOnly"/> run, which measures
    /// each master as its plate was built, by the store's record of it.</param>
    public sealed record RunOptions(
        ImmutableArray<string> Masters, string OutputRoot, bool WritePlates = true, int ProbeHoles = 100, bool Force = false, bool ProfilesOnly = false,
        StarlessPlateOptions? Plate = null, CoreCatalogueChoice Catalogue = CoreCatalogueChoice.None, bool GiantsFirst = false);

    /// <summary>What a run did.</summary>
    public sealed record RunResult(int Measured, int Skipped, int Failed, string ReportPath, bool Stopped = false);

    /// <summary>What built a run's plates (<see cref="ProvenanceFileName"/>).</summary>
    /// <param name="StartedUtc">When the run started.</param>
    /// <param name="Version">The library's version (<see cref="BuildInfo.Version"/>).</param>
    /// <param name="Commit">The commit the library was built from (<see cref="BuildInfo.CommitSha"/>); null for a build
    /// with no source-control information.</param>
    /// <param name="BuiltUtc">When the library's file was written (<see cref="BuildInfo.BuiltUtc"/>).</param>
    /// <param name="Builder">The options every plate of the run is built with.</param>
    /// <param name="Masters">How many masters the run was given.</param>
    /// <param name="WritePlates">Whether it writes the plates, or measures only.</param>
    /// <param name="Force">Whether it builds masters the store already holds again.</param>
    /// <param name="ProfilesOnly">Whether it builds no plate and writes field profiles only.</param>
    /// <param name="Catalogue">The star catalogue asked about each solved master's sources (<see cref="CoreCatalogue.Source"/>); null for a
    /// run from before one was.</param>
    /// <param name="GiantsFirst">Whether the giant stars were taken out by measurement before the builder saw a master; false for a
    /// <paramref name="ProfilesOnly"/> run, which follows each master's own record.</param>
    public sealed record StarlessRunProvenance(
        DateTimeOffset StartedUtc, string Version, string? Commit, DateTime? BuiltUtc, StarlessPlateOptions Builder,
        int Masters, bool WritePlates, bool Force, bool ProfilesOnly, string? Catalogue = null, bool GiantsFirst = false);

    /// <summary>One master's record in the store.</summary>
    /// <param name="Master">The master's file name.</param>
    /// <param name="Statistics">The builder's measures.</param>
    /// <param name="Fill">The fill probe per hole radius.</param>
    /// <param name="CoreRadii">The plate's filled regions' equivalent radii: count, p50, p90, max.</param>
    /// <param name="Giants">Of the saturated stars, those taken out by measurement before the builder saw the master.</param>
    /// <param name="GiantsFirst">Whether that step ran on the master: with none taken out, it found no giant.</param>
    /// <param name="ColoursOffPx">How far off green, px, the master has its red or blue in the corner where one lies furthest, where its stars were taken
    /// out of each colour where that colour lies (<see cref="StarlessPlate.Colours"/>); 0 where they went out of all colours at one place.</param>
    /// <param name="ColourGapPx">The gap the plate was built with (<see cref="StarlessPlateOptions.ColourGapPx"/>), which says which colours were laid on
    /// green: a profile measured afterwards lays the same ones. 0 for a record from before colours were laid.</param>
    public sealed record StarlessMasterRecord(
        string Master, int Width, int Height, int Channels, DateTimeOffset MeasuredUtc,
        int Found, int Subtracted, int Knots, int TooNarrow, int NoFit, int Merged, int Saturated, int SecondPass,
        StarlessPlateStatistics Statistics, ImmutableArray<FillProbeBand> Fill, ImmutableArray<float> CoreRadii, int Giants = 0, bool GiantsFirst = false,
        float ColoursOffPx = 0f, float ColourGapPx = 0f);

    /// <summary>Runs the report. <paramref name="embedded"/> is the catalogue asked where no star database is installed.</summary>
    public static async Task<RunResult> RunAsync(
        RunOptions options, ILogger? logger = null, IProgress<string>? progress = null, ICelestialObjectDB? embedded = null, CancellationToken cancellationToken = default)
    {
        var statsDir = Path.Combine(options.OutputRoot, "stats");
        var platesDir = Path.Combine(options.OutputRoot, "plates");
        Directory.CreateDirectory(statsDir);
        if (options.WritePlates)
        {
            Directory.CreateDirectory(platesDir);
        }
        var storePath = Path.Combine(statsDir, StoreFileName);
        var reportPath = Path.Combine(statsDir, ReportFileName);
        var store = await ReadAsync(storePath, logger, cancellationToken);
        var stopPath = Path.Combine(options.OutputRoot, StopFileName);
        if (File.Exists(stopPath))
        {
            File.Delete(stopPath);
            logger?.LogWarning("A stop file from an earlier run was cleared: {Path}", stopPath);
            progress?.Report($"[starless] cleared a stop file left by an earlier run ({stopPath})");
        }

        // Written once, before the first master: what builds every plate of this run.
        var builder = options.Plate ?? StarlessPlateOptions.Default;
        await JsonLinesFile.AppendRecordAsync(
            Path.Combine(statsDir, ProvenanceFileName),
            new StarlessRunProvenance(DateTimeOffset.UtcNow, BuildInfo.Version, BuildInfo.CommitSha, BuildInfo.BuiltUtc, builder,
                options.Masters.Length, options.WritePlates, options.Force, options.ProfilesOnly, CoreCatalogue.Source(options.Catalogue),
                options.GiantsFirst && !options.ProfilesOnly),
            DatasetStarlessJsonContext.Default.StarlessRunProvenance, cancellationToken);

        if (options.ProfilesOnly)
        {
            return await ProfilesAsync(options, builder, platesDir, store, stopPath, reportPath, logger, progress, embedded, cancellationToken);
        }

        int measured = 0, skipped = 0, failed = 0;
        var stopped = false;
        foreach (var path in options.Masters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (!options.Force && store.ContainsKey(name))
            {
                skipped++;
                continue;
            }
            // Between masters only: the one before has its plate and its record, so stopping leaves nothing half done.
            if (File.Exists(stopPath))
            {
                File.Delete(stopPath);
                stopped = true;
                logger?.LogInformation("Stop file found before {Master}; stopping", name);
                progress?.Report($"[starless] {StopFileName} found: stopping before {name}; every master before it is complete");
                break;
            }
            try
            {
                if (!Image.TryReadFitsFile(path, out var image, out var wcs) || image is null)
                {
                    progress?.Report($"[starless] {name}: not a readable image, skipped");
                    failed++;
                    continue;
                }
                var stars = await CoreCatalogue.ReadAsync(options.Catalogue, wcs, image.Width, image.Height, embedded, say: null, cancellationToken);
                if (stars is not null && wcs is { } solution && embedded is not null)
                {
                    await embedded.InitDBAsync(waitForTycho2BulkLoad: false, cancellationToken);
                    stars = GalaxyNuclei.WithoutNuclei(stars, embedded, solution, image.Width, image.Height);
                }
                if (options.Catalogue is not CoreCatalogueChoice.None)
                {
                    progress?.Report($"[starless] {name}: " + (stars is null ? "no catalogued stars, each source is judged by its form alone" : $"{stars.Count} catalogued stars"));
                }
                // The scene either way: without the giant step the builder still has to know the globular clusters.
                var scene = await SceneAsync(wcs, image, embedded, cancellationToken);
                var plate = options.GiantsFirst
                    ? await ClassicalStarRemover.BuildAfterGiantsAsync(image, scene, stars, builder, logger, cancellationToken)
                    : await ClassicalStarRemover.BuildWithoutGiantStepAsync(image, scene, stars, builder, logger, cancellationToken);
                var fill = options.ProbeHoles > 0
                    ? StarlessFillProbe.Measure(plate, StarlessFillProbe.DefaultRadii, options.ProbeHoles, cancellationToken: cancellationToken)
                    : ImmutableArray<FillProbeBand>.Empty;
                var cores = StarlessFillProbe.CoreRadii(plate);
                if (options.WritePlates)
                {
                    var stem = Path.GetFileNameWithoutExtension(name);
                    plate.Plate.WriteToFitsFile(Path.Combine(platesDir, stem + "_plate.fits"), wcs);
                    // The other half of the split the pipeline uses (stars = input - starless, RecombineMode.Additive):
                    // the two plates add back to the master exactly.
                    var starsOnly = StarsOnly(image, plate.Plate);
                    starsOnly.WriteToFitsFile(Path.Combine(platesDir, stem + "_stars.fits"), wcs);
                    starsOnly.Release();
                    SourceDetectionWriter.WriteMap(StarlessMasks.InpaintedPathFor(platesDir, stem), SourceDetectionWriter.MaskToImage(plate.Inpainted), "INPAINTED", wcs);
                    SourceDetectionWriter.WriteMap(StarlessMasks.SubtractedPathFor(platesDir, stem), SourceDetectionWriter.MaskToImage(plate.Subtracted), "SUBTRACTED", wcs);
                    await StarlessCatalogue.WriteAsync(StarlessCatalogue.PathFor(platesDir, stem), plate.Stars, cancellationToken);
                    if (plate.FieldProfile is { } profile)
                    {
                        await StarlessFieldProfile.WriteAsync(StarlessFieldProfile.PathFor(platesDir, stem), profile, cancellationToken);
                    }
                }
                var (channels, width, height) = image.Shape;
                var sources = plate.Stars;
                var record = new StarlessMasterRecord(
                    name, width, height, channels, DateTimeOffset.UtcNow,
                    sources.Length,
                    sources.Count(static s => s.Outcome == StarFitOutcome.Subtracted),
                    sources.Count(static s => s.Outcome == StarFitOutcome.Knot),
                    sources.Count(static s => s.Outcome == StarFitOutcome.TooNarrow),
                    sources.Count(static s => s.Outcome == StarFitOutcome.NoFit),
                    sources.Count(static s => s.Outcome == StarFitOutcome.Merged),
                    sources.Count(static s => s.Saturated),
                    sources.Count(static s => s.SecondPass),
                    plate.Statistics, fill, Summarise(cores), plate.Giants, options.GiantsFirst, plate.Colours.MaxLength, builder.ColourGapPx);
                await JsonLinesFile.AppendRecordAsync(storePath, record, DatasetStarlessJsonContext.Default.StarlessMasterRecord, cancellationToken);
                store[name] = record;
                image.Release();
                measured++;
                progress?.Report($"[starless] {name}: {record.Found} found, {record.Subtracted} subtracted, {(record.Giants > 0 ? $"{record.Giants} of them giants by measurement, " : "")}{record.Knots} knots, inpaint {plate.Statistics.InpaintFraction:P2}, {plate.Statistics.DugCores} dug cores refilled{(record.ColoursOffPx > 0f ? $", each colour where it lies (up to {record.ColoursOffPx:F2} px off green)" : "")}, {plate.Statistics.Seconds:F0} s");
                await WriteMarkdownAsync(reportPath, store.Values, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger?.LogError(ex, "Starless report: {Master} failed", name);
                progress?.Report($"[starless] {name}: failed ({ex.Message})");
                failed++;
            }
        }
        await WriteMarkdownAsync(reportPath, store.Values, cancellationToken);
        return new RunResult(measured, skipped, failed, reportPath, stopped);
    }

    // The profiles-only pass: a plate built before profiles were kept is given the one its builder subtracted with, measured
    // again by the same calibration (deterministic on the same master), and the store's own record of that calibration (the
    // luminance's beta) says whether it is the same one. The record also says whether the plate's builder saw the master without its
    // giants; a step that took none out measures what no step does, and a master with no record is measured without it. So with its colours laid
    // together, by the gap the record says the plate was built with: a plate from before that is measured on the master as it is.
    private static async Task<RunResult> ProfilesAsync(
        RunOptions options, StarlessPlateOptions builder, string platesDir, Dictionary<string, StarlessMasterRecord> store, string stopPath,
        string reportPath, ILogger? logger, IProgress<string>? progress, ICelestialObjectDB? embedded, CancellationToken cancellationToken)
    {
        int measured = 0, skipped = 0, failed = 0;
        var stopped = false;
        foreach (var path in options.Masters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            var stem = Path.GetFileNameWithoutExtension(name);
            var profilePath = StarlessFieldProfile.PathFor(platesDir, stem);
            if (!File.Exists(Path.Combine(platesDir, stem + "_plate.fits")) || (!options.Force && File.Exists(profilePath)))
            {
                skipped++;
                continue;
            }
            if (File.Exists(stopPath))
            {
                File.Delete(stopPath);
                stopped = true;
                progress?.Report($"[starless] {StopFileName} found: stopping before {name}; every profile before it is written");
                break;
            }
            try
            {
                if (!Image.TryReadFitsFile(path, out var image, out var wcs) || image is null)
                {
                    progress?.Report($"[starless] {name}: not a readable image, skipped");
                    failed++;
                    continue;
                }
                store.TryGetValue(name, out var record);
                var asBuilt = builder with { ColourGapPx = record?.ColourGapPx ?? 0f };
                var profile = record is { Giants: > 0 }
                    ? await ClassicalStarRemover.MeasureFieldProfileAfterGiantsAsync(image, await SceneAsync(wcs, image, embedded, cancellationToken), asBuilt, logger, cancellationToken)
                    : await ClassicalStarRemover.MeasureFieldProfileAsync(image, asBuilt, logger, cancellationToken);
                image.Release();
                var check = record is not null
                    ? Math.Abs(profile.Luminance.Beta - record.Statistics.FieldBeta) <= 1e-3 * Math.Max(1.0, record.Statistics.FieldBeta)
                        ? "matches the plate's beta"
                        : $"beta {profile.Luminance.Beta:F3} against the plate's {record.Statistics.FieldBeta:F3}: NOT the plate's calibration"
                    : "no store record to check against";
                await StarlessFieldProfile.WriteAsync(profilePath, profile, cancellationToken);
                measured++;
                progress?.Report($"[starless] {name}: profile written, luminance FWHM {profile.Luminance.Fwhm:F2} px beta {profile.Luminance.Beta:F2}, table {profile.Luminance.Table.Length} bins; {check}");
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger?.LogError(ex, "Starless profiles: {Master} failed", name);
                progress?.Report($"[starless] {name}: failed ({ex.Message})");
                failed++;
            }
        }
        return new RunResult(measured, skipped, failed, reportPath, stopped);
    }

    // What the catalogue says is on a master, by which its giants and globular clusters are told; nothing where there is no catalogue at hand.
    private static async Task<CatalogueScene?> SceneAsync(WCS? wcs, Image image, ICelestialObjectDB? embedded, CancellationToken cancellationToken)
        => embedded is null ? null : await CatalogueScene.FromSolutionAsync(wcs, image.Width, image.Height, embedded, cancellationToken);

    private static Image StarsOnly(Image input, Image starless)
    {
        var (channels, width, height) = input.Shape;
        var planes = Image.CreateChannelData(channels, height, width);
        var min = float.PositiveInfinity;
        var max = float.NegativeInfinity;
        for (var c = 0; c < channels; c++)
        {
            var a = input.GetChannelSpan(c);
            var b = starless.GetChannelSpan(c);
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var i = y * width + x;
                    var v = a[i] - b[i];
                    planes[c][y, x] = v;
                    if (float.IsFinite(v))
                    {
                        min = Math.Min(min, v);
                        max = Math.Max(max, v);
                    }
                }
            }
        }
        if (min > max)
        {
            min = max = 0f;
        }
        return new Image(planes, BitDepth.Float32, max, min, 0f, input.ImageMeta);
    }

    /// <summary>Reads the store, last record per master winning.</summary>
    public static Task<Dictionary<string, StarlessMasterRecord>> ReadAsync(string path, ILogger? logger = null, CancellationToken cancellationToken = default)
        => JsonLinesFile.ReadLastPerKeyAsync(path, DatasetStarlessJsonContext.Default.StarlessMasterRecord, static r => r.Master, "starless store", logger, cancellationToken);

    private static ImmutableArray<float> Summarise(ImmutableArray<float> sorted)
        => sorted.Length == 0
            ? ImmutableArray.Create(0f, float.NaN, float.NaN, float.NaN)
            : ImmutableArray.Create((float)sorted.Length, sorted[sorted.Length / 2], sorted[(int)(0.9 * (sorted.Length - 1))], sorted[^1]);

    private static async Task WriteMarkdownAsync(string path, IEnumerable<StarlessMasterRecord> records, CancellationToken ct)
    {
        static string F(float v, string format = "F2") => float.IsFinite(v) ? v.ToString(format, CultureInfo.InvariantCulture) : "-";
        var sb = new StringBuilder();
        sb.AppendLine("# Starless plates (R0)");
        sb.AppendLine();
        sb.AppendLine("docs/plans/star-remover-training.md, \"R0: the classical plate builder\". Residual: RMS of plate minus local sky");
        sb.AppendLine("within one FWHM of a subtracted, not inpainted star, in local sigma (pure noise reads 1), median per band.");
        sb.AppendLine("Leftover: point sources the finder still sees on the plate, as a fraction of the first pass's, per band; in");
        sb.AppendLine("brackets the share of those outside every subtracted star's footprint (never subtracted: a missed star, a spike).");
        sb.AppendLine("Fill: the signal the fill got wrong on known pixels, in local sigma with both noises out (0 is perfect),");
        sb.AppendLine("on smooth / structured holes; grain is the filled hole's scatter over the original's.");
        sb.AppendLine();
        sb.AppendLine("Giants: of the saturated stars, those taken out by measurement before the builder saw the master;");
        sb.AppendLine("\"no giant step\" where the step was not run on the master.");
        sb.AppendLine();
        sb.AppendLine("Colours: how far off green, px, red or blue lies in the corner where it lies furthest, on a master whose stars were taken out");
        sb.AppendLine("of each colour where that colour lies (#2926); \"-\" where they went out of all colours at one place.");
        sb.AppendLine();
        sb.AppendLine("Holes: subtracted stars whose core sits more than 3 sigma over root n below the plate's own sky in an annulus");
        sb.AppendLine("beyond them, as a percentage of the band (5-20 / 20-100 / 100+), against the null: the same test at random");
        sb.AppendLine("star-free places of the plate, which a correlated noise fails more often than a Gaussian would.");
        sb.AppendLine();
        sb.AppendLine("Speckles: subtracted stars with a core pixel (within 3 px) more than 4 sigma below the plate's sky 6 to 12 px out,");
        sb.AppendLine("on the luminance, as a percentage of the band (0-20 / 20-100 / 100-1000 / 1000+), against the null: the same test");
        sb.AppendLine("at sky positions at least 10 px from every source. A hole is a core whose MEAN is low; a speckle is a dark pixel the");
        sb.AppendLine("mean hides beside a bright one, a star subtracted a fraction of a pixel off.");
        sb.AppendLine();
        sb.AppendLine("| Master | ch | found | sub | knots | sat | colours | holes | speckles | inpaint | resid 5-10 / 10-20 / 20-50 / 50-100 / 100+ | bias 5-20 / 100+ | leftover 5-10 / 10-20 / 20+ | faint centre / corners | FWHM, beta (field) | cores n / p50 / p90 / max px | fill r6 | fill r12 | fill r24 | grain r12 | s |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var r in records.OrderBy(static r => r.Master, StringComparer.OrdinalIgnoreCase))
        {
            var st = r.Statistics;
            var b = st.Bands;
            string Fill(int radius)
            {
                var f = r.Fill.FirstOrDefault(x => x.Radius == radius);
                return f.Holes == 0 ? "-" : $"{F(f.StructureErrorSmooth)} / {F(f.StructureErrorStructured)} ({f.SmoothHoles}/{f.StructuredHoles})";
            }
            var leftoverHigh = b.Skip(2).Sum(static x => x.Found) is var found && found > 0 ? (float)b.Skip(2).Sum(static x => x.Leftover) / found : float.NaN;
            var g12 = r.Fill.FirstOrDefault(x => x.Radius == 12).GrainRatio;
            sb.Append("| ").Append(r.Master).Append(" | ").Append(r.Channels)
                .Append(" | ").Append(r.Found).Append(" | ").Append(r.Subtracted).Append(" | ").Append(r.Knots + r.TooNarrow).Append(" | ").Append(r.Saturated).Append(!r.GiantsFirst ? " (no giant step)" : r.Giants > 0 ? string.Create(CultureInfo.InvariantCulture, $" ({r.Giants} giants)") : "")
                .Append(" | ").Append(r.ColoursOffPx > 0f ? F(r.ColoursOffPx) : "-")
                .Append(" | ").Append(HolePercent(b.Take(2))).Append(" / ").Append(HolePercent(b.Skip(2).Take(2))).Append(" / ").Append(HolePercent(b.Skip(4)))
                .Append(" (null ").Append(F(st.HoleNullRate * 100f)).Append(")")
                .Append(" | ").Append(SpeckleCell(st.Speckles))
                .Append(" | ").Append(F(st.InpaintFraction * 100f)).Append("%")
                .Append(" | ").Append(string.Join(" / ", b.Select(x => F(x.ResidualMedian))))
                .Append(" | ").Append(F(Median(b.Take(2).Select(static x => x.BiasMedian)))).Append(" / ").Append(F(b[^1].BiasMedian))
                .Append(" | ").Append(F(b[0].LeftoverFraction)).Append(" (").Append(F(Away(b[0]))).Append(") / ").Append(F(b[1].LeftoverFraction)).Append(" (").Append(F(Away(b[1]))).Append(") / ").Append(F(leftoverHigh))
                .Append(" | ").Append(F(st.FaintResidualCentre)).Append(" / ").Append(F(st.FaintResidualCorners))
                .Append(" | ").Append(F(st.FwhmPx[^1])).Append(", ").Append(F(st.MoffatBeta[^1])).Append(" (").Append(F(st.FieldBeta)).Append(")")
                .Append(" | ").Append(F(r.CoreRadii[0], "F0")).Append(" / ").Append(F(r.CoreRadii[1], "F1")).Append(" / ").Append(F(r.CoreRadii[2], "F1")).Append(" / ").Append(F(r.CoreRadii[3], "F1"))
                .Append(" | ").Append(Fill(6)).Append(" | ").Append(Fill(12)).Append(" | ").Append(Fill(24))
                .Append(" | ").Append(F(g12))
                .Append(" | ").Append(F((float)st.Seconds, "F0"))
                .AppendLine(" |");
        }
        await File.WriteAllTextAsync(path, sb.ToString(), ct);
    }

    private static string SpeckleCell(SpeckleReport? report)
    {
        if (report is null)
        {
            return "-";
        }
        static string P(SpeckleBand b) => b.Sites > 0 ? (100f * b.Rate).ToString("F1", CultureInfo.InvariantCulture) : "-";
        var cell = string.Join(" / ", report.Bands.Select(P)) + " (null " + P(report.Null) + ")";
        if (report.Backgrounds.IsDefaultOrEmpty)
        {
            return cell;
        }
        // By background (smooth, textured, strongly textured), each against its own null.
        return cell + "; by texture " + string.Join(" ; ", report.Backgrounds.Select(c =>
            string.Join("/", c.Bands.Select(P)) + " (" + P(c.Null) + ")"));
    }

    private static string HolePercent(IEnumerable<StarlessBand> bands)
    {
        var list = bands.ToList();
        var subtracted = list.Sum(static b => b.Subtracted);
        return subtracted > 0 ? (100.0 * list.Sum(static b => b.Holes) / subtracted).ToString("F2", CultureInfo.InvariantCulture) : "-";
    }

    private static float Away(StarlessBand band) => band.Leftover > 0 ? (float)band.LeftoverAway / band.Leftover : float.NaN;

    private static float Median(IEnumerable<float> values)
    {
        var arr = values.Where(float.IsFinite).OrderBy(static v => v).ToArray();
        return arr.Length == 0 ? float.NaN : arr[arr.Length / 2];
    }
}

// NaN is a legitimate value here (a band with no clean star has no median), so the named literals are allowed.
[JsonSerializable(typeof(DatasetStarlessReport.StarlessMasterRecord))]
[JsonSerializable(typeof(DatasetStarlessReport.StarlessRunProvenance))]
[JsonSourceGenerationOptions(WriteIndented = false, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals)]
internal partial class DatasetStarlessJsonContext : JsonSerializerContext;

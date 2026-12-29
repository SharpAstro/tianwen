using Microsoft.Extensions.Logging;
using nom.tam.fits;
using nom.tam.util;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Calibration;

namespace TianWen.Lib.Imaging.Dataset;

/// <summary>
/// Archive-wide calibration-master cache for the dataset builder. Builds one master per
/// <see cref="MasterGroupKey"/> group and caches it on disk in a SHARED directory (not per-run),
/// so a dark/bias library reused across many sessions is built exactly once and reused across
/// runs. Cache validity is gated on an <b>input-set fingerprint</b> stamped into the master's
/// FITS header (frame count + a digest of the sorted input identities): a grown or changed
/// library invalidates its stale master and rebuilds, rather than silently serving the old one
/// on a slug match.
/// <para>A calibration group flagged <see cref="CalibrationResolver.CalGroup.IsMaster"/> takes the
/// separate FOREIGN-master path (<see cref="LoadForeignMasterAsync"/>): an already-integrated master
/// (e.g. an Astro Pixel Processor MD-IG dark) is loaded directly rather than rebuilt from raw subs.
/// This exists because a camera's proper calibration library sometimes survives only as a master. A
/// tool-normalised subtractive master ([0,1]) is rescaled back to ADU so it can be subtracted from
/// raw-ADU lights; a foreign flat is re-normalised to mean~1. Raw groups (the common case) are still
/// built from raw calibration frames whose provenance we control.</para>
/// </summary>
/// <param name="mastersDir">Shared cache directory (created if missing). Lives under the build
/// output root, e.g. <c>&lt;out&gt;/masters</c>.</param>
public sealed class MasterCache(string mastersDir, ILogger? logger = null)
{
    // Keyed by (sensor-config group, optical train, master flag, epoch suffix): two cameras that
    // share a sensor model produce the same MasterGroupKey, so without the train in the key a second
    // body's build would either cross-serve the first's cached Task (in-flight map) or overwrite its
    // file (same slug) -- silently calibrating one camera's lights with another's master. The master
    // flag keeps a foreign already-integrated master group distinct from a raw group of the same
    // config (they take different paths -- direct load vs median build). The epoch suffix keeps two
    // EPOCHS of one config (task #25: a library re-shot years later) from cross-serving each other,
    // exactly the same failure shape as the train. A foreign master also carries the scale it was
    // asked for: from [0,1] that scale is in its pixels, and a load asked without one answers null,
    // which must not be what a later asker who has one is given.
    private readonly ConcurrentDictionary<(MasterGroupKey Key, CalibrationResolver.CalTrain Train, bool IsMaster, string Epoch, float? Scale), Task<Image?>> _inFlight = new();

    /// <summary>
    /// Said of a flat whose pedestal is a finished master, in its cache fingerprint and in the session
    /// ledger's calibration digest. Such a pedestal stored from 0 to 1 was once asked for with no full
    /// scale and so left out, under a fingerprint of the same frames; this makes that flat, and the
    /// sessions calibrated with it, be made again.
    /// </summary>
    internal const string FinishedPedestalRecipe = "+scaled";

    /// <summary>
    /// Returns the master for a calibration group. For a raw group (<paramref name="isMaster"/> =
    /// false) it builds the master if the on-disk cache is missing or fingerprint-stale, else loads
    /// the cached file, returning null when the group has too few frames to combine (&lt; 2). For a
    /// FOREIGN master group (<paramref name="isMaster"/> = true) it loads the already-integrated
    /// master file directly (no rebuild). Concurrent calls for the same key + train + flag + epoch
    /// share one build/load.
    /// </summary>
    /// <param name="normalizedAduScale">ADU full-scale to rescale a NORMALISED foreign subtractive
    /// master ([0,1]) back into, so it can be subtracted from raw-ADU lights. Derived by the caller
    /// from the lights' storage bit depth (Int16 -&gt; 65535); null when it can't be determined (a
    /// float light), in which case a normalised subtractive master is skipped rather than
    /// mis-subtracted. Ignored for raw builds and for flats (divisive, re-normalised to mean~1). A
    /// flat's pedestal is asked for with the raw flats' own full scale.</param>
    /// <param name="flatPedestal">Bias (or dark-flat) group to remove from each raw flat before it
    /// is normalised; see <see cref="MasterFrameBuilder.BuildFlatMasterAsync"/> for why that matters.
    /// Resolved recursively through this same cache, so the pedestal master is itself built once and
    /// shared. Ignored for every type but a raw <see cref="FrameType.Flat"/> build.</param>
    /// <param name="epochSuffix">The group's <see cref="CalibrationResolver.CalGroup.EpochSuffix"/>:
    /// non-empty only when the config split into several epochs, in which case it lands in the cache
    /// filename (and the in-flight key) so each epoch's master lives on its own path. Empty keeps
    /// the legacy filename, so single-epoch archives keep their existing cache.</param>
    public Task<Image?> GetOrBuildAsync(
        MasterGroupKey key, CalibrationResolver.CalTrain train, IReadOnlyList<FrameInfo> inputs,
        bool isMaster = false, float? normalizedAduScale = null,
        CalibrationResolver.CalGroup? flatPedestal = null, string epochSuffix = "",
        CancellationToken cancellationToken = default)
        => _inFlight.GetOrAdd((key, train, isMaster, epochSuffix, isMaster ? normalizedAduScale : null), _ => isMaster
            ? LoadForeignMasterAsync(inputs, normalizedAduScale, cancellationToken)
            : BuildOrLoadAsync(key, train, inputs, flatPedestal, epochSuffix, cancellationToken));

    private async Task<Image?> BuildOrLoadAsync(
        MasterGroupKey key, CalibrationResolver.CalTrain train, IReadOnlyList<FrameInfo> inputs,
        CalibrationResolver.CalGroup? flatPedestal, string epochSuffix, CancellationToken ct)
    {
        if (inputs.Count < 2)
        {
            logger?.LogWarning("Calibration group {Slug} has only {Count} frame(s), skipped (need >= 2).", key.Slug(), inputs.Count);
            return null;
        }

        Directory.CreateDirectory(mastersDir);
        // The train suffix keeps two same-sensor cameras' masters on distinct paths (empty for a
        // header-less archive, preserving the legacy filename); the epoch suffix does the same for
        // two epochs of one config.
        var masterPath = Path.Combine(mastersDir, $"master_{key.Slug()}{train.SlugSuffix()}{epochSuffix}.fits");

        // A pedestal changes the master's PIXELS without changing its input set, so folding the
        // pedestal group's own fingerprint into this one is what stops a flat cached before the
        // subtraction existed (or built against a since-grown bias library) from being served
        // forever on a slug match.
        var usePedestal = key.Type is FrameType.Flat && flatPedestal is not null;
        var fingerprint = MasterFrameBuilder.InputSetFingerprint(inputs, usePedestal ? flatPedestal?.Frames : null);
        if (usePedestal && flatPedestal is { IsMaster: true })
        {
            fingerprint += FinishedPedestalRecipe;
        }

        if (File.Exists(masterPath))
        {
            if (MasterFrameBuilder.ReadInputSet(masterPath) == (fingerprint, inputs.Count)
                && Image.TryReadFitsFile(masterPath, out var cached) && cached is not null)
            {
                logger?.LogInformation("  master {File} cache hit ({Count} inputs)", Path.GetFileName(masterPath), inputs.Count);
                return cached;
            }
            logger?.LogInformation("  master {File} stale (input set changed), rebuilding", Path.GetFileName(masterPath));
        }

        // Resolved only on a cache MISS: the fingerprint above already accounts for the pedestal, so
        // a valid cached flat never pays for building one.
        Image? pedestalMaster = null;
        if (usePedestal && flatPedestal is not null)
        {
            // The raw flats say the scale a finished pedestal stored from 0 to 1 is brought back to.
            pedestalMaster = await GetOrBuildAsync(
                flatPedestal.Key, flatPedestal.Train, flatPedestal.Frames, flatPedestal.IsMaster,
                normalizedAduScale: inputs[0].BitDepth.UnsignedFullScale is { } fullScale ? (float)fullScale : null,
                epochSuffix: flatPedestal.EpochSuffix, cancellationToken: ct);
            logger?.LogInformation("  flat {Slug} pedestal: {Pedestal}",
                key.Slug(), pedestalMaster is null ? "NONE (unbuildable)" : flatPedestal.Key.Slug());
        }

        var master = key.Type switch
        {
            FrameType.Bias => await MasterFrameBuilder.BuildBiasMasterAsync(inputs, ct),
            FrameType.Dark or FrameType.DarkFlat => await MasterFrameBuilder.BuildDarkMasterAsync(inputs, ct),
            FrameType.Flat => await MasterFrameBuilder.BuildFlatMasterAsync(inputs, pedestalMaster, logger, ct),
            _ => throw new ArgumentException($"Not a calibration frame type: {key.Type}", nameof(key)),
        };
        // The shared provenance cards (SWCREATE declaring the builder + the input capture-date
        // span as DATE-BEG/DATE-END, so a blend can never again be invisible), plus this cache's
        // own fingerprint pair.
        var extraHeaders = MasterFrameBuilder.ProvenanceHeaders(inputs);
        MasterFrameBuilder.AddInputSetCards(extraHeaders, fingerprint, inputs.Count);
        master.WriteToFitsFile(masterPath, null, extraHeaders);
        logger?.LogInformation("  master {File} built ({Count} inputs, {Range})", Path.GetFileName(masterPath), inputs.Count,
            TemperatureClusters.DescribeRange(inputs));
        return master;
    }

    /// <summary>
    /// Loads a FOREIGN, already-integrated master (IMAGETYP=MASTERDARK / MASTERFLAT / MASTERBIAS,
    /// e.g. Astro Pixel Processor's MD-IG / MF-IG files) directly from disk, with no &gt;=2-raw median
    /// rebuild because the frame already IS the master. It exists because a camera's proper calibration
    /// library sometimes survives only as a master (the raw subs long since deleted); the difference
    /// between calibrating those sessions and skipping them. Several identical copies of one master
    /// can coexist (a master reused across sessions), so the ordinally-first path is chosen and the
    /// pick never depends on enumeration order. What it takes to bring one to our scale is
    /// <see cref="FinishedMaster"/>'s, which <c>tianwen stack</c> asks too.
    /// </summary>
    /// <param name="normalizedAduScale">The lights' storage full-scale, derived by the caller; null for a
    /// float light, for which a dark or bias stored from 0 to 1 is skipped rather than mis-subtracted.</param>
    private async Task<Image?> LoadForeignMasterAsync(
        IReadOnlyList<FrameInfo> inputs, float? normalizedAduScale, CancellationToken ct)
        => inputs.Count == 0
            ? null
            : await FinishedMaster.LoadAsync(inputs.OrderBy(f => f.Path, StringComparer.Ordinal).First(), normalizedAduScale, logger, inputs.Count, ct);
}

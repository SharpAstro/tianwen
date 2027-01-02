using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using TianWen.Lib.Geometry;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.IO;
using TianWen.Lib.Astrometry.Comets;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Library-side end-to-end stacking orchestrator. Walks a folder of raw
/// FITS lights + calibration frames, builds bias/dark/flat masters,
/// registers + integrates each light group, plate-solves the master, and
/// writes one <c>master_&lt;group&gt;.fits</c> (+ an autocrop variant) per
/// group with WCS embedded.
///
/// <para>What the pipeline does NOT do (deliberate layering -- these need
/// UI.Abstractions for SPCC + stretch math):</para>
/// <list type="bullet">
///   <item>White balance (SPCC or sky-bg fallback).</item>
///   <item>Background neutralisation gain solve.</item>
///   <item>PNG preview render with stretch.</item>
/// </list>
/// <para>Callers (CLI, manual test, future TUI) get one
/// <see cref="GroupResult"/> per integrated group via the streaming
/// <see cref="IAsyncEnumerable{T}"/> and can run their own display
/// pipeline on the emitted master.</para>
/// </summary>
/// <param name="options">Per-run inputs.</param>
/// <param name="logger">Receives human-readable progress + diagnostic
/// lines (the same lines the manual test used to mirror to
/// <c>stack-run.log</c>).</param>
/// <param name="catalogDb">Optional celestial-object DB for plate-solving
/// the integrated master. The caller owns the DB lifecycle (tests share
/// one process-wide; the CLI initialises once at startup). When null,
/// plate-solve is skipped and the FITS is written without a WCS.</param>
/// <param name="progress">Optional structured progress sink. The pipeline
/// emits a tick per phase transition + once per integrated frame /
/// strip via the strategy's own progress callback.</param>
/// <param name="enhanceProgress">Optional per-step AI-enhance progress sink,
/// forwarded to the SharpenPipeline during the <c>--enhance</c> pass so the long
/// deblur / denoise steps aren't a silent terminal.</param>
public sealed partial class StackingPipeline(
    StackingOptions options,
    ILogger logger,
    ICelestialObjectDB? catalogDb = null,
    IProgress<StackingProgress>? progress = null,
    Enhancement.SharpenPipeline? sharpenPipeline = null,
    IProgress<Enhancement.EnhanceProgress>? enhanceProgress = null,
    Enhancement.IStarRemover? starRemover = null,
    IExternal? external = null,
    IGraphicsCards? graphicsCards = null)
{
    /// <summary>
    /// For a test: each stack as it is combined (a layer's, a mosaic panel's, the picture that the panels are joined into), before it is brought to the scale that it is written in. By its enhance none of
    /// these may still be held.
    /// </summary>
    internal Action<IntegrationResult>? StackCombined { get; init; }

    /// <summary>
    /// The graphics card that adds a drizzle up (<see cref="StackingOptions.Device"/>); null leaves it to the processor. One that was asked for and is not there ends the stack, for somebody
    /// wanted to know.
    /// </summary>
    private IGraphicsCard? CardForADrizzle()
    {
        if (options.Device.Kind == ComputeDeviceKind.Processor)
        {
            return null;
        }
        var (card, whyNot) = _card.Value;
        if (card is not null)
        {
            return card;
        }
        if (options.Device.Kind == ComputeDeviceKind.Card)
        {
            throw new InvalidOperationException($"device {options.Device}: {whyNot}");
        }
        logger.LogInformation("  [drizzle] added up by the processor: {WhyNot}", whyNot);
        return null;
    }

    // Asked once a run, for finding the cards and checking that the chosen one adds up right takes up to a second. Whoever asks while that goes on waits for it.
    private readonly Lazy<(IGraphicsCard? Card, string? WhyNot)> _card = new(() => graphicsCards is null ? (null, "nothing here computes on graphics cards")
        : graphicsCards.TryChoose(options.Device, out var card, out var whyNot) ? (card, null) : (null, whyNot));

    /// <summary>Work that is begun before somebody needs what it finds. However its caller ends, this is waited for: a driver may be in the middle of something. What goes wrong in it comes up again for
    /// whoever asks.</summary>
    private readonly struct Ahead(Task work) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await work.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>
    /// Picks a pixel rejector for the integration step based on frame
    /// count. Defaults from the manual test against the SoL dataset:
    /// LFC for small N (best per-iteration quality, ~8x slower than
    /// sigma at large N), Winsorized for medium, asymmetric SigmaClip
    /// (low=3, high=5) for large N (speed wins; high-kappa keeps stars).
    ///
    /// <remarks>
    /// <para>The KIND is chosen by frame count and the THRESHOLDS are a separate
    /// decision, which is why the overrides substitute into whichever kind the count
    /// picked rather than selecting a kind of their own. The count is about how many
    /// samples the estimator has to work with; the sigma pair is about what the caller
    /// is trying to throw away.</para>
    /// <para>The defaults are deliberately asymmetric the STAR-KEEPING way, and a
    /// comet layer wants the opposite. Comet-aligned, a star touches any given canvas
    /// cell in a handful of frames out of N, so it is a textbook high outlier -- and
    /// <c>HighSigma: 5</c> exists precisely to let a real star through. Lowering the
    /// high side is what makes rejection a second line of defence behind
    /// <c>--remove-stars</c> instead of working against it.</para>
    /// </remarks>
    /// </summary>
    /// <param name="frameCount">Matched frames; picks the rejector kind.</param>
    /// <param name="lowSigma">Overrides the low (dark-outlier) threshold. Null keeps the per-kind default.</param>
    /// <param name="highSigma">Overrides the high (bright-outlier) threshold. Null keeps the per-kind default.</param>
    public static IPixelRejector? BuildRejector(int frameCount, float? lowSigma = null, float? highSigma = null) => frameCount switch
    {
        < 5  => null,
        < 30 => new LinearFitClipRejector(LowSigma: lowSigma ?? 3f, HighSigma: highSigma ?? 3f, MaxIterations: 5),
        < 60 => new WinsorizedSigmaClipRejector(LowSigma: lowSigma ?? 3f, HighSigma: highSigma ?? 5f, MaxIterations: 5),
        _    => new SigmaClipRejector(LowSigma: lowSigma ?? 3f, HighSigma: highSigma ?? 5f, MaxIterations: 5),
    };

    /// <summary>
    /// Remove stars from ONE frame, splitting a Bayer mosaic into its four photosite planes first
    /// and running the remover on each.
    ///
    /// <remarks>
    /// <para>A star in a CFA mosaic is a CHECKERBOARD, not a point spread function: neighbouring
    /// pixels are different colours, and a remover trained on ordinary astronomical images is asked
    /// to read them as adjacent samples of one signal. Measured on a real calibrated 60 s sub over
    /// 419 stars, residuals in units of the frame's own noise: whole-mosaic leaves red with a
    /// +15.94 sigma tail while green digs -6.35 sigma holes -- red-positive, green-negative, which
    /// is MAGENTA, and is exactly the coloured streaking that showed up in the comet layer. Split
    /// into planes, the same frame gives R/G/B tails of 5.73 / 5.67 / 4.81 and holes of
    /// -3.71 / -3.61 / -3.68: the channel asymmetry is gone.</para>
    /// <para>Each plane is enhanced SEPARATELY as a single-channel image, which is how the
    /// measurement was taken; handing the remover one four-channel image would invite it to read the
    /// planes as colour plus alpha. Full RGB demosaicing first scores slightly better again (tails
    /// 4.17 / 3.93 / 3.83) but yields a three-channel plate, which cannot feed Bayer drizzle --
    /// splitting keeps the raw CFA, so it buys most of the gain and forces no downstream choice.
    /// White-balancing first was measured and does NOTHING (identical to two decimals), so the
    /// interleaving is the mechanism and the colour balance is not.</para>
    /// <para>Cost is four half-resolution calls against one full-resolution call: about 12 s versus
    /// 8 s per frame on this box, so roughly 50% slower rather than faster.</para>
    /// </remarks>
    /// </summary>
    private static async ValueTask<Image> RemoveStarsFromFrameAsync(
        Image frame, StarRemovalMode mode, Enhancement.IStarRemover starRemover, ILogger logger, CancellationToken ct)
    {
        // Whole-mosaic is the default and is what a frame carrying an extended target wants; see
        // StarRemovalMode for the trade and the numbers behind it. Anything that is not a Bayer CFA
        // (mono, or already-debayered colour) has no interleaving to undo either way. Note the
        // SensorType.RGGB test admits EVERY Bayer pattern -- it names the CFA, and GRBG / GBRG / BGGR
        // carry their rotation in BayerOffsetX/Y -- so this is not a restriction to one camera family.
        if (mode is not StarRemovalMode.SplitCfa
            || frame.ChannelCount != 1
            || frame.ImageMeta.SensorType is not SensorType.RGGB)
        {
            return await starRemover.EnhanceAsync(frame, ct);
        }

        // OWNERSHIP: this method BORROWS frame -- it never releases it, and never returns it. The
        // caller owns frame (and releases it in its own finally) and owns whatever comes back. That
        // is the same contract IStarRemover.EnhanceAsync has, so the mosaic branch above can simply
        // forward. Getting it wrong here is silent: releasing frame would hand the same buffer back
        // to the camera twice, and returning frame would make the caller release one image twice.
        var split = frame.SplitBayerChannels();
        var cleaned = new Image[4];
        Image merged;
        try
        {
            for (var c = 0; c < 4; c++)
            {
                // AsSingleChannel is a borrowed VIEW onto split (shared array, no buffer), so it is
                // not released; split owns those arrays and is released below.
                cleaned[c] = await starRemover.EnhanceAsync(split.AsSingleChannel(c), ct);
            }

            // MergeBayerChannels allocates the mosaic and COPIES into it, so the cleaned planes are
            // dead the moment it returns -- which is what makes releasing them in the finally safe.
            var quad = new Image(
                [cleaned[0].GetChannelArray(0), cleaned[1].GetChannelArray(0), cleaned[2].GetChannelArray(0), cleaned[3].GetChannelArray(0)],
                BitDepth.Float32, frame.MaxValue, frame.MinValue, frame.Pedestal, frame.ImageMeta);
            merged = quad.MergeBayerChannels();
        }
        finally
        {
            split.Release();
            foreach (var plane in cleaned)
            {
                plane?.Release();
            }
        }

        if (merged.Width == frame.Width && merged.Height == frame.Height)
        {
            return merged;
        }

        // SplitBayerChannels floor-divides, so an ODD width or height loses its last row / column and
        // the merge returns smaller. Real frames ARE odd -- this sensor is 4164 x 2795. The geometry
        // cannot change, because every per-frame transform in the manifest was solved against the
        // original raster. So build a FULL-SIZE result seeded from the calibrated frame and overwrite
        // the region that was actually processed; the surviving edge keeps its calibrated pixels,
        // leaving stars in at most one row and one column at the frame boundary, which the footprint
        // autocrop trims off a dithered session. A fabricated fill would be worse: it invents data
        // where the sensor has some. Seeded by COPY rather than by handing back frame, because frame
        // belongs to the caller.
        var padded = Image.CreateChannelData(1, frame.Height, frame.Width);
        var dst = padded[0];
        var edge = frame.GetChannelArray(0);
        for (var y = 0; y < frame.Height; y++)
        {
            for (var x = 0; x < frame.Width; x++)
            {
                dst[y, x] = edge[y, x];
            }
        }
        var core = merged.GetChannelArray(0);
        for (var y = 0; y < merged.Height; y++)
        {
            for (var x = 0; x < merged.Width; x++)
            {
                dst[y, x] = core[y, x];
            }
        }
        logger.LogDebug("  [starless] odd raster {W}x{H}: kept {DX} column(s), {DY} row(s) of calibrated edge",
            frame.Width, frame.Height, frame.Width - merged.Width, frame.Height - merged.Height);
        merged.Release();
        return new Image(padded, BitDepth.Float32, frame.MaxValue, frame.MinValue, frame.Pedestal, frame.ImageMeta);
    }


    /// <summary>
    /// Deletes the masters a previous run left in <paramref name="outputDir"/> that this run replaces, and
    /// only those: files this writer produced (SWCREATE header check), never the <c>masters/</c> calibration
    /// cache, never a FITS someone parked there.
    /// </summary>
    /// <remarks>
    /// A run with <c>--group-filter</c> or <c>--group-exclude</c> stacks some of the data root's groups and
    /// must leave the others' masters alone. Restacking one target of a night into the folder that held
    /// both used to delete the other target's FITS, PNG kept, so the folder read as complete until a
    /// file was opened (2026-10-19, Sculptor's master gone after a Tarantula restack).
    /// </remarks>
    private void WipeStaleMasters(string outputDir, IReadOnlyCollection<string> everySlug, IReadOnlySet<string> selectedSlugs, bool filtered)
    {
        var wipedCount = 0;
        var keptCount = 0;
        foreach (var f in FileEnumeration.EnumerateFiles(outputDir, ".fits", recursive: false))
        {
            if (!IntegrationFitsWriter.IsTianWenMaster(f)
                || !IsStaleMaster(Path.GetFileName(f), everySlug, selectedSlugs, filtered))
            {
                keptCount++;
                continue;
            }
            try { File.Delete(f); wipedCount++; }
            catch (IOException ex) { logger.LogWarning("  [wipe] failed to delete {Path}: {Msg}", f, ex.Message); }
        }
        if (wipedCount > 0 || keptCount > 0)
        {
            logger.LogInformation("[wipe] removed {Wiped} stale master(s); kept {Kept} other FITS in {Dir}",
                wipedCount, keptCount, outputDir);
        }
    }

    /// <summary>
    /// A strategy's ticks as the run's <see cref="StackingPhase.Integrating"/> ticks, passed on INLINE, on the strategy's thread, as it
    /// reports them. Not <see cref="Progress{T}"/>: that posts each tick to the thread pool, which the integration's own parallel
    /// loops hold, so the ticks ran late or after the run, and the strip stood on the last registration line through the whole
    /// integration (31.2 s for 135 lights of 2048 px on DE1, StackPhaseTimingProbe). Null when nobody listens.
    /// </summary>
    internal static IProgress<IntegrationProgress>? IntegrationTicks(IProgress<StackingProgress>? progress, string slug)
        => progress is null
            ? null
            : new SynchronousProgress<IntegrationProgress>(p => progress.Report(
                new StackingProgress(StackingPhase.Integrating, slug, p.CompletedItems, p.TotalItems, p)));

    /// <summary>The progress line of a light that the registration leaves out; <paramref name="skip"/> is null where a manifest chose the frames and does not list this one as matched.</summary>
    internal static string LeftOutText(string name, int stars, RegisterLoop.SkipCause? skip, string against = "the reference") => $"{name}: left out, {WhyLeftOut(stars, skip, against)}";

    /// <summary>Why the registration leaves a light out, in words.</summary>
    /// <param name="against">What its stars were held against: the reference, or a mosaic's panels.</param>
    private static string WhyLeftOut(int stars, RegisterLoop.SkipCause? skip, string against) => skip switch
    {
        RegisterLoop.SkipCause.TooFewStars => $"{stars} stars are too few to match",
        RegisterLoop.SkipCause.NoQuadFit => $"{stars} stars did not match {against}",
        RegisterLoop.SkipCause.TooLittleInCommon => "too little sky in common with the reference",
        RegisterLoop.SkipCause.StarsTwice => "every star twice, the telescope moved",
        _ => "not a matched frame in the manifest",
    };

    /// <summary>A light's guiding as the reject log line names it: the value the gate judged (peak or RMS) in arcseconds, or "unknown".</summary>
    internal static string GuidingText(GuidingStats? guiding, bool peak)
    {
        if (guiding is not { } g) return "unknown";
        var x = peak && float.IsFinite(g.Peak) ? g.Peak : g.RmsTotal;
        return $"{x:F2} arcsec {(peak && float.IsFinite(g.Peak) ? "peak" : "RMS")} over {g.SampleCount} samples";
    }

    /// <summary>
    /// <paramref name="slug"/>, or when an earlier group already took it, the slug with the first free <c>_2</c>, <c>_3</c>...
    /// suffix: every group of a run writes under a name of its own.
    /// </summary>
    internal static string UniqueSlug(string slug, IEnumerable<string> taken)
    {
        var used = taken.ToHashSet(StringComparer.Ordinal);
        if (!used.Contains(slug))
        {
            return slug;
        }

        var n = 2;
        while (used.Contains($"{slug}_{n}"))
        {
            n++;
        }
        return $"{slug}_{n}";
    }

    /// <summary>
    /// Whether a master file named <paramref name="fileName"/> is replaced by this run. Its group is the
    /// LONGEST slug it is named after (<c>master_&lt;slug&gt;</c> then '.' or '_'), so one slug that
    /// prefixes another cannot claim the other's files. A group this run stacks: replaced. A group the
    /// data root has but the filter left out: kept. A file of no group here: replaced only by an
    /// unfiltered run, which owns the whole folder.
    /// </summary>
    internal static bool IsStaleMaster(string fileName, IReadOnlyCollection<string> everySlug, IReadOnlySet<string> selectedSlugs, bool filtered)
    {
        const string Prefix = "master_";
        string? owner = null;
        if (fileName.StartsWith(Prefix, StringComparison.Ordinal))
        {
            var rest = fileName.AsSpan(Prefix.Length);
            foreach (var slug in everySlug)
            {
                if (rest.Length > slug.Length
                    && rest.StartsWith(slug, StringComparison.Ordinal)
                    && rest[slug.Length] is '.' or '_'
                    && (owner is null || slug.Length > owner.Length))
                {
                    owner = slug;
                }
            }
        }
        return owner is null ? !filtered : selectedSlugs.Contains(owner);
    }

    /// <summary>
    /// Run the pipeline, yielding one <see cref="GroupResult"/> per
    /// light group as it finishes. Groups stream in
    /// <see cref="LightGroupKey"/> order; an empty enumerable means no
    /// light groups passed the include/exclude filter (or no lights were
    /// found at all). A group can yield a result with non-empty
    /// <see cref="GroupResult.SkipReason"/> if it failed to register two
    /// or more frames or had no usable reference.
    /// </summary>
    public async IAsyncEnumerable<GroupResult> RunAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (options.MosaicRefusal is { } noMosaic)
        {
            throw new IntegrationRefusedException(noMosaic);
        }
        var outputDir = options.OutputDir;
        var mastersDir = options.MastersFolder ?? Path.Combine(outputDir, "masters");
        Directory.CreateDirectory(outputDir);
        Directory.CreateDirectory(mastersDir);
        // Stale masters from a previous run are wiped once the groups are known (WipeStaleMasters), so
        // a run that stacks some of the groups leaves the others' masters alone.
        // Stale _staging from a previous run that died mid-group can
        // balloon to multiple GB per group and fill the disk on re-run.
        var stagingRoot = Path.Combine(outputDir, "_staging");
        if (Directory.Exists(stagingRoot))
        {
            try { Directory.Delete(stagingRoot, recursive: true); }
            catch { /* best-effort cleanup; per-group code surfaces if it still fails */ }
        }

        // Construct the tracker AFTER the wipe + staging cleanup so the
        // baseline disk reading reflects the run's actual starting point
        // (not the pre-cleanup state including stale outputs that we just
        // deleted). RAM baseline is "right before we open any FITS files",
        // which is the most useful reference for "how much did the pipeline
        // consume" questions.
        var hostTracker = new HostSnapshotTracker(outputDir);
        logger.LogInformation("[start] data={DataRoot} out={OutputDir}", options.DataRoot, outputDir);
        hostTracker.Log(logger, "start");

        // -----------------------------------------------------------------
        // 1) Enumerate ALL FITS recursively + group by frame type
        // -----------------------------------------------------------------
        progress?.Report(new StackingProgress(StackingPhase.Scanning, "", 0, 0));
        var sw = Stopwatch.StartNew();
        var scan = await ScanFramesAsync(options.DataRoot, outputDir, options.IncludeIntegrations, options.IncludeSuspectedCloud, options.Reassigned, ct);
        var allFrames = scan.Frames;
        var (integrationSkipped, rejectionMapSkipped, integrationKept) =
            (scan.IntegrationsSkipped, scan.RejectionMapsSkipped, scan.IntegrationsKept);
        if (rejectionMapSkipped > 0)
        {
            logger.LogInformation("[scan] ignored {Count} map sidecar(s) (rejection, coverage, bad pixel, saturation, standard error)", rejectionMapSkipped);
        }
        if (scan.Masters.Count > 0)
        {
            logger.LogInformation("[scan] {Count} finished master(s) of another program ({Kinds}): one that the lights or a flat take is used as it is", scan.Masters.Count,
                string.Join(", ", scan.Masters.GroupBy(static master => master.FrameType).Select(static kind => $"{kind.Count()} {kind.Key}")));
        }
        if (integrationSkipped > 0)
        {
            logger.LogInformation("[scan] ignored {Count} TianWen product(s) (STACK_N or TianWen SWCREATE); pass --include-integrations to keep them",
                integrationSkipped);
        }
        if (integrationKept > 0)
        {
            logger.LogInformation("[scan] keeping {Count} integration(s) as input (IncludeIntegrations=true)",
                integrationKept);
        }
        if (scan.SuspectedCloudSkipped > 0)
        {
            logger.LogInformation("[scan] left out {Count} frame(s) named {Prefix}...; pass --include-maybe-cloud to keep them",
                scan.SuspectedCloudSkipped, CaptureRejection.SuspectedCloudPrefix);
        }
        if (scan.WorkdirSkipped > 0)
        {
            logger.LogInformation("[scan] left out {Count} file(s) under {Workdir}, the capture's project folder", scan.WorkdirSkipped, WorkdirName);
        }
        if (scan.KindsFromFolders > 0)
        {
            logger.LogInformation("[scan] {Count} frame(s) state no IMAGETYP and were taken for what their folder's name says: {Folders}", scan.KindsFromFolders,
                string.Join(", ", allFrames.Where(static f => f.KindFolder is not null).GroupBy(static f => (f.KindFolder, f.FrameType))
                    .Select(static g => $"{g.Count()} in {g.Key.KindFolder} as {g.Key.FrameType}")));
        }
        logger.LogInformation("[scan] {Count} frames in {ElapsedMs} ms", allFrames.Count, sw.ElapsedMilliseconds);
        // Surface the scan summary on the progress channel (a CLI / TUI floors
        // its console at Warning, so the LogInformation lines above are file-only
        // -- and a silently re-ingested product is exactly the footgun this run
        // just guarded against, so it must be visible).
        progress?.Report(new StackingProgress(
            StackingPhase.Scanning, "", 0, 0,
            Scan: new ScanSummary(allFrames.Count, integrationSkipped, rejectionMapSkipped, integrationKept)
            {
                SuspectedCloudSkipped = scan.SuspectedCloudSkipped,
                KindsFromFolders = scan.KindsFromFolders,
                FinishedMasters = scan.Masters.Count,
            }));
        hostTracker.Log(logger, "scan");

        var byType = allFrames.GroupBy(f => f.FrameType).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var (type, frames) in byType)
        {
            logger.LogInformation("  {Type}: {Count} frames", type, frames.Count);
        }

        // -----------------------------------------------------------------
        // 2) Build calibration masters per group
        // -----------------------------------------------------------------
        progress?.Report(new StackingProgress(StackingPhase.BuildingMasters, "", 0, 0));
        // Each master's share of the masters stage, weighed by its frames (StackingProgress.RunShareFrom on its ticks): a bar over the
        // stage alone (Calibrate, #2567) moves through every master and does not start again at each.
        // The frames of the sets the plan makes a master of, never every frame of a kind: a set PlanMasters leaves out (under two frames)
        // has no share, so the last master's end is the bar's (pilot's review of #2659).
        // Another program's finished masters are sets too, of the one file they are.
        sw.Restart();
        var sets = await PlanSetsAsync(byType, scan.Masters, ct);
        _calibrationFrames = sets.All.Sum(static planned => planned.Frames.Count);
        _calibrationFramesBefore = 0;
        var (biasMasters, darkMasters, darkFlatMasters, flatMasters) = await BuildAllMastersAsync(sets, mastersDir, ct);
        logger.LogInformation("[masters] {Bias} bias, {Dark} dark, {DarkFlat} dark-flat, {Flat} flat ready in {ElapsedMs} ms",
            biasMasters.Count, darkMasters.Count, darkFlatMasters.Count, flatMasters.Count, sw.ElapsedMilliseconds);
        hostTracker.Log(logger, "masters");
        if (options.MastersOnly)
        {
            // Calibrate (#2567): the masters are what was asked for.
            yield break;
        }

        // -----------------------------------------------------------------
        // 3) For each lights group, run the integration pipeline
        // -----------------------------------------------------------------
        if (!byType.TryGetValue(FrameType.Light, out var lights) || lights.Count == 0)
        {
            logger.LogInformation("[lights] none found; nothing to integrate");
            yield break;
        }

        // Light grouping uses LightGroupKey = (calibration signature + OBJECT
        // header). NINA writes every target's lights into one LIGHT/ folder,
        // so a 288-frame session can mix two targets imaged in the same
        // night. Frames of different targets look at different sky and
        // never register against each other -- they must end up in
        // separate groups.
        // With a temperature tolerance, frames of one target that drifted across a degree boundary
        // stay in one group (LightGroupKey.Assign); at the default of 0 this is FromFrame per frame.
        // The groups, their names and the ghosts left out are StackCalibration.PlanLightGroups's, which Calibrate's
        // inspection reads too, so the groups it describes are the groups stacked here.
        var plan = StackCalibration.PlanLightGroups(lights, options);
        logger.LogInformation("[lights] {Count} lights in {Groups} group(s){Tolerance}", lights.Count, plan.Groups,
            options.LightGroupTemperatureToleranceC > 0 ? $" (temperature tolerance {options.LightGroupTemperatureToleranceC:0.#} C)" : "");
        var everySlug = plan.EverySlug;

        if (options.GroupExclude.Length > 0)
        {
            logger.LogInformation("[filter] {Before} group(s) -> {After} after excluding '{Exclude}'",
                plan.Groups, plan.AfterExclude, options.GroupExclude);
        }
        if (options.GroupFilter.Length > 0)
        {
            logger.LogInformation("[filter] {Before} group(s) -> {After} after filter '{Filter}'",
                plan.AfterExclude, plan.AfterFilter, options.GroupFilter);
        }
        WipeStaleMasters(outputDir, everySlug, plan.SelectedSlugs,
            filtered: options.GroupFilter.Length > 0 || options.GroupExclude.Length > 0);

        // Expand each LightGroupKey-keyed group into one or more
        // (key, slug, frames) sub-groups. The default path (no pier-side
        // split) yields a single sub-group per LightGroupKey using the
        // canonical slug. With SplitByPierSide=true, each LightGroupKey
        // explodes into up to three sub-groups (East / West / Unknown),
        // each with its own slug suffix and frame list.
        if (options.SplitByPierSide)
        {
            logger.LogInformation("[lights] pier-side split: {Groups} -> {SubGroups} sub-group(s)",
                plan.AfterFilter, plan.Split);
        }

        // A slug names the group's files, so two groups under one slug write one master each over the other, and the
        // run reports both as written. The slug carries what usually tells groups apart, not every field of the key.
        foreach (var (slug, unique) in plan.Renamed)
        {
            logger.LogWarning("[lights] two groups share the name {Slug}; the second is written as {Unique}", slug, unique);
        }

        // Drop tiny sub-groups silently. These are almost always ghosts from
        // MasterGroupKey drift -- a single frame's CCDTemperature rounding
        // to -4C instead of -5C, or an offset value that drifted mid-session,
        // partitions an otherwise-uniform observation into a "real" group
        // (most of the frames) plus a handful of 1-2 frame stragglers. Each
        // straggler then trickles through registration, fails the "matched
        // >= 2" check, and emits a SKIPPED warning per group -- pure log
        // noise. Pre-filtering at scan time means one summary instead of
        // N warnings. Threshold of 4 lines up with the smallest viable
        // integration count; below it kappa-sigma rejection has nothing
        // to clip against and the result is statistically meaningless
        // anyway. Real 4+ frame sub-groups still process normally.
        const int MinSubGroupFramesToProcess = StackCalibration.MinSubGroupFrames;
        var tinySubGroups = plan.Ghosts;
        if (tinySubGroups.Count > 0)
        {
            var totalDropped = tinySubGroups.Sum(g => g.Frames.Count);
            logger.LogInformation(
                "[lights] dropped {Count} ghost sub-group(s) below MinSubGroupFrames={Min} ({Frames} frames total, likely header-drift artifacts)",
                tinySubGroups.Count, MinSubGroupFramesToProcess, totalDropped);
            // Per-ghost diagnostic: surface every field of the
            // MasterGroupKey since the slug strips the ones that usually
            // drift (Offset, FilterName, exact TemperatureC, dimensions).
            // One Debug-level line per ghost so the file logger captures it
            // for post-mortem but the console (Warning min) stays quiet.
            foreach (var ghost in tinySubGroups)
            {
                var k = ghost.Key.CalibrationKey;
                var sample = ghost.Frames[0];
                logger.LogDebug(
                    "[lights/ghost] {Slug} ({Frames} fr): temp={Temp}C filter={Filter} offset={Offset} gain={Gain} dim={W}x{H}x{Ch} sensor={Sensor} sample={Path}",
                    ghost.Slug, ghost.Frames.Count,
                    k.TemperatureC?.ToString() ?? "n/a", k.FilterIdentity.Length > 0 ? k.FilterIdentity : "(empty)",
                    k.Offset, k.Gain, k.Width, k.Height, k.ChannelCount, k.SensorType,
                    System.IO.Path.GetFileName(sample.Path));
            }
        }
        // Where they are all there is, no other group says what became of the run: it would end having made nothing, and why would stand in the log alone.
        if (plan.SubGroups.Count == 0)
        {
            foreach (var tooSmall in tinySubGroups)
            {
                yield return new GroupResult(tooSmall.Slug, tooSmall.Frames.Count, FramesMatched: 0, Result: null, MasterFitsPath: null, PreviewPngPath: null, Elapsed: TimeSpan.Zero,
                    SkipReason: $"{StackCalibration.GroupTooSmallWords}, and it has {tooSmall.Frames.Count}");
            }
        }

        // Each group's share of the run, weighed by its lights, so a bar over the whole run goes on moving through every group after the first.
        var plannedLights = plan.SubGroups.Sum(static group => group.Frames.Count);
        var lightsBefore = 0;
        foreach (var group in plan.SubGroups)
        {
            ct.ThrowIfCancellationRequested();
            var runShare = plannedLights > 0 ? (lightsBefore / (double)plannedLights, group.Frames.Count / (double)plannedLights) : (0.0, 1.0);
            lightsBefore += group.Frames.Count;
            var result = await ProcessLightGroupAsync(
                group, darkMasters, flatMasters, biasMasters, outputDir, hostTracker, runShare, ct);
            yield return result;
        }

        hostTracker.Log(logger, "end");
        ReportOutstandingChannelBuffers(logger);
        logger.LogInformation("[end]");
    }

    /// <summary>
    /// End-of-run buffer-ownership check (P2 of <c>docs/plans/frame-lifecycle.md</c>). DEBUG only;
    /// the call itself is compiled out of Release.
    /// </summary>
    /// <remarks>
    /// <para>This is the hook the plan exists for. Both tile-pipelined strategies read their raw
    /// frame and never released it, which was free while file loads owned their arrays and became a
    /// real leak the instant the read was pooled -- and nothing said so, in the type system or
    /// anywhere else, until someone watched process memory. Nothing should still be outstanding once
    /// the last group has been written, so anything here names the producer that forgot.</para>
    /// <para>No forced collection: a dropped frame is reported as outstanding whether or not the
    /// collector has got to it yet, so the cheap sweep answers the same question as the blocking one
    /// and a stack run does not pay a Gen2 pause to ask.</para>
    /// </remarks>
    [Conditional("DEBUG")]
    private static void ReportOutstandingChannelBuffers(ILogger logger)
    {
        var report = ChannelBufferLeakTracker.Report();
        if (report.LiveCount == 0 && report.LeakCount == 0)
        {
            return;
        }

        // The pool's own accounting beside it, because the two answer halves of one question: the
        // tracker says how many arrays were lent and never handed back, the pool says how much it is
        // holding and how much it refused. A shortfall in the first with the second at its ceiling is
        // a different diagnosis from a shortfall on an empty pool.
        logger.LogWarning(
            "[end] channel buffers were not released: {Report} | pool retained {RetainedMiB} MiB, budget evictions {Evictions}",
            report.Describe(),
            Array2DPool<float>.RetainedBytes >> 20,
            Array2DPool<float>.BudgetEvictionCount);
    }

    // =====================================================================
    // Per-group orchestration
    // =====================================================================

    /// <summary>The selector never picks a strategy that cannot stack the lights, but one stated by hand is taken as it is.</summary>
    private void RefuseTilePipelinedWhereItCannotStack(SensorType sensor)
    {
        if (TilePipelinedStrategy.RefusalFor(sensor, options.StackDebayerAlg, options.WarpInterpolation) is { } why)
        {
            throw new IntegrationRefusedException($"--strategy TilePipelined cannot stack these lights: {why}. Choose another, such as --strategy Float16Staged.");
        }
    }

    private async Task<GroupResult> ProcessLightGroupAsync(
        LightSubGroup group,
        List<(MasterSet Set, Image Master)> darkMasters,
        List<(MasterSet Set, Image Master)> flatMasters,
        List<(MasterSet Set, Image Master)> biasMasters,
        string outputDir,
        HostSnapshotTracker hostTracker,
        (double From, double Span) runShare,
        CancellationToken ct)
    {
        // The stated memory budget (never part of a step's key: the pixels are the same) is in scope for this group's
        // planning and its strategy run, which read it through MemoryBudget.Current.
        // Only when the options state one: with none, the budget a caller already put in scope (the contained worker's)
        // stays, rather than being replaced by "no budget".
        using var memoryBudgetScope = MemoryBudget.Scope(new MemoryBudget(options.MemoryBudgetBytes ?? MemoryBudget.Current.StatedBytes));
        // slug carries any pier-side / future sub-group suffix on top of
        // key.Slug() -- it's the canonical name for filenames + logs in this
        // method. Tied to a single group, so we capture it once up top.
        var (key, slug, lightList) = group;
        var calKey = key.CalibrationKey;
        var groupSw = Stopwatch.StartNew();
        // Per-stage wall time with Items AND Pixels (StageTimings, the type the dataset registrar
        // already records into), so throughput is stored on the GroupResult rather than re-derived
        // from log lines -- the log-derived version of the dataset baseline got a stage wrong by
        // normalising per input frame, which is exactly what stored denominators prevent.
        var timings = new StageTimings();
        logger.LogInformation("=== Light group: {Slug} ({Count} frames) ===", slug, lightList.Count);

        // Before the first light is read. A comet's layers choose for themselves where the stated strategy cannot build them, so theirs is
        // asked once it is chosen.
        if (options is { ForcedStrategy: IntegrationStrategyKind.TilePipelined, CometRatePxPerHour: null, CometTrack: null, CometDesignation: null })
        {
            RefuseTilePipelinedWhereItCannotStack(calKey.SensorType);
        }

        // What each light goes through: one set of masters for the group, and in a mosaic one for each night and camera setting.
        var calibration = CalibrationOf(group, darkMasters, flatMasters, biasMasters);
        // The session-derived bad-pixel accumulator (task #22): counts per-sensor-pixel outlier
        // persistence across the lights during the measure pass, so BuildMask (after registration,
        // when the transforms can prove the session moved) can flag the defects the dark never
        // showed -- the measured A/B left 35 of 52 residual clusters standing on dark-derived
        // masking alone, six of them byte-identical to the unmasked run. For every group with masking
        // enabled, drizzled or not. The per-frame outlier sigma shares options.HotPixelSigma with the
        // dark detector, so one knob (and zero) governs both producers.
        var drizzleMinFrames = options.DrizzleOptions?.MinFrameCount ?? DrizzleStrategy.AutoSelectMinFrameCount;
        // One map per NIGHT, their union taken below: persistence is a share of the frames voting, so over several
        // nights a photosite warm on one of them only would fall under both votes (BadPixelAccumulator.Nights).
        var nightOf = options.HotPixelSigma > 0f
            ? BadPixelAccumulator.Nights(lightList, static f => f.Meta.ExposureStartTime)
            : null;
        var badPixelAccumulators = nightOf?.Values.Distinct().ToDictionary(static n => n, _ => new BadPixelAccumulator(options.HotPixelSigma));

        // 3a. Pick reference by composite PSF quality.
        //
        // Score = StarCount / (max(HFD, 1) * (1 + 4 * Ellipticity)).
        // Picks the frame with the most stars, weighted down by broad
        // PSF (HFD) and elongation (ecc). Rewards sharp-round-many-stars
        // simultaneously. A bloated frame with 10000 stars loses to a
        // sharp frame with 5000 stars whenever the HFD difference is
        // >2x; an elongated frame is penalised regardless of count
        // (factor 5 at ecc=1, factor 3 at ecc=0.5). Pre-refactor logic
        // picked by star count alone, which let low-altitude bloated
        // early frames win on dense fields even when their PSF was 30%
        // broader -- bad reference for the rest of the session to
        // register against.
        // Read BEFORE the measure pass (it needs nothing the pass finds): a manifest also carries each frame's colour offsets, and a
        // frame that has them is not measured, since a derived plate (a starless layer) has no stars to read them on (#1993).
        // A manifest DRIVES this run rather than informing it: frame list, reference and every star
        // transform come from the earlier run, and the register pass below is skipped entirely. That
        // is what makes a starless layer possible -- StarXTerminator leaves no point sources, so a
        // starless plate has no quads and cannot be star-registered at any tolerance.
        //
        // Frames are matched by a digest of their DATA section, except that a DERIVED plate has
        // different pixels by construction, so it carries SRCDGST naming the frame it came from. A
        // raw re-run matches on its own digest and needs no such card.
        StackManifest? manifest = null;
        Dictionary<string, ManifestFrame>? manifestByDigest = null;
        Dictionary<DateTime, ManifestFrame>? manifestByEpoch = null;
        if (options.ManifestPath is { Length: > 0 } manifestPath)
        {
            manifest = await StackManifest.TryReadAsync(manifestPath, ct);
            if (manifest is null)
            {
                logger.LogWarning("  [manifest] {Path} could not be read; this group registers normally", manifestPath);
            }
            else if (manifest.IsMosaic)
            {
                var reason = $"{Path.GetFileName(manifestPath)} is a mosaic's manifest, whose photos lie bent on its canvas: it says only about where, so nothing else can be stacked by it";
                logger.LogError("  [manifest] {Reason}", reason);
                return new GroupResult(slug, lightList.Count, 0, Result: null, MasterFitsPath: null,
                    PreviewPngPath: null, Elapsed: groupSw.Elapsed, SkipReason: reason, Stages: timings.Snapshot());
            }
            else
            {
                if (!string.Equals(manifest.Slug, slug, StringComparison.Ordinal))
                {
                    // Not fatal: a manifest is per-master, and re-stacking the same frames under a
                    // different grouping is legitimate. Worth saying out loud, because the alternative
                    // reading is that the wrong file was passed.
                    logger.LogWarning(
                        "  [manifest] slug is \"{ManifestSlug}\" but this group is \"{Slug}\"; using it anyway",
                        manifest.Slug, slug);
                }
                manifestByDigest = manifest.MatchedByDigest();
                manifestByEpoch = BuildEpochIndex(manifest, logger);
                logger.LogInformation(
                    "  [manifest] {Path}: {Matched} selectable of {Total} frames, reference {Ref}, epoch fallback {Epoch}",
                    manifestPath, manifestByDigest.Count, manifest.Frames.Length,
                    Path.GetFileNameWithoutExtension(manifest.ReferencePath),
                    manifestByEpoch is null ? "unavailable (duplicate epochs)" : "available");
            }
        }
        // A frame's entry in the manifest: by its own data digest, else by the SRCDGST a derived plate carries, else by exposure
        // epoch (the same three joins the register pass below uses, see there for why).
        ManifestFrame? ManifestEntryOf(FrameInfo frame, string digest)
        {
            ManifestFrame? entry = null;
            if (digest.Length > 0)
            {
                _ = manifestByDigest?.TryGetValue(digest, out entry);
            }
            return entry ?? (manifestByEpoch is not null && manifestByEpoch.TryGetValue(frame.Meta.ExposureStartTime.UtcDateTime, out var byEpoch) ? byEpoch : null);
        }

        // Per-group staging dir. Cleaned up by the chosen strategy.
        var stagingDir = Path.Combine(outputDir, "_staging", slug);

        // The job as the selector is asked about it. Snapshot factory probes free
        // RAM + disk; the selector wants those for its budget gate.
        // SensorType is pulled from the group key (the canonical scan-time
        // value), not from the reference frame's meta -- they agree by
        // construction since grouping keys on SensorType, but the group
        // key is the source of truth for the whole group's invariants.
        // Drizzle strategies key CanRun off this in their Evaluate.
        IntegrationProbe ProbeOf(int frames, int frameWidth, int frameHeight, int canvasWidth, int canvasHeight, DrizzleFeed? feed) => IntegrationProbe.Snapshot(
            frameCount: frames,
            frameWidth: frameWidth,
            frameHeight: frameHeight,
            channelCount: 3,
            canvasWidth: canvasWidth,
            canvasHeight: canvasHeight,
            stagingDir: stagingDir,
            sensorType: calKey.SensorType,
            stagingDiskKind: DiskKind.Ssd,
            interpolation: options.WarpInterpolation,
            debayer: options.StackDebayerAlg,
            feed: feed);

        // Whether the pick will be a drizzle, as far as it can be told before a light is registered: with every light of the group, a canvas of one frame's size, and
        // frames that were moved until they are seen not to have been.
        bool ADrizzleIsLikely()
        {
            var probe = ProbeOf(lightList.Count, calKey.Width, calKey.Height, calKey.Width, calKey.Height, feed: null);
            return IntegrationStrategySelector.TryPick(options.NominalProbe ? probe.ToNominalHost() : probe, out var likely, out _, pool: StrategyPool(options, drizzleMinFrames))
                && DrizzleStrategy.Is(likely.Chosen.Kind);
        }

        var measureStart = StageTimings.Start();
        long measuredPixels = 0;
        var frameCandidates = new List<(FrameInfo Frame, FrameMetrics Metrics, float Score, StarList Stars)>(lightList.Count);
        // The viewer's grade of each light, taken here because this is the one place a light is calibrated and its stars found
        // BEFORE normalization (CloudRejection; null when the option is off, so nothing extra is read).
        // A grading run takes every grade whatever the cloud option says: its answer shows each light's sky (#2649).
        // A grading went before (#2649): where this group is judged here after all, it is judged with the grading's cut and cloud choice.
        var cloudGrades = (options.Graded?.RejectCloud ?? options.RejectCloud) || options.MeasureOnly ? ImmutableDictionary.CreateBuilder<string, LightGrade>(StringComparer.OrdinalIgnoreCase) : null;
        // Each colour frame's red and blue offsets from green, read off the stars this pass already found (#1993), keyed by the
        // light's own path: the register pass, the quality and cloud filters and the starless swap all rebuild the matched
        // list, and a path survives all of them where an index would not. Null when the option is off, and in a grading run, which places no frame.
        var colourShifts = options.AlignColours && !options.MeasureOnly ? new Dictionary<string, ChannelShifts>(StringComparer.OrdinalIgnoreCase) : null;
        // The same offsets as the stack's DEMOSAIC leaves them (colour demosaics pull red and blue toward green, so a debayered plane
        // holds only part of what the mosaic read: AHD about 80 % of red's, 50 % of blue's), which the strategies that warp debayered
        // planes remove: correcting those by the mosaic's full shift overshoots by the difference (0.05 px on blue in the
        // ColourAlignmentStackingTests lights). Read on the demosaic the stack itself will use.
        var demosaicedShifts = colourShifts is not null ? new Dictionary<string, ChannelShifts>(StringComparer.OrdinalIgnoreCase) : null;
        // A drizzle never debayers and has no use for them, and reading them was a fifth of this pass (69 of 330 s on 243 lights of
        // 9 megapixels). But which way a layer is stacked is picked only once its lights are registered. So where a drizzle is forced, or
        // is what the selector picks from what is known by now, the reading waits for the pick, and a layer that debayers after all (its
        // frames lie in one place, say) has it taken then (ReadWhatWaitedAsync): the same reading on the same lights, so no master depends
        // on when it was read. "The selector will probably pick drizzle" is a reason to wait, never one to leave the planes uncorrected.
        // A comet run reads at once where nothing is forced: as a rule one of its layers debayers.
        var drizzleAhead = !options.MeasureOnly
            && (options.ForcedStrategy is not null ? options.StatesADrizzle
                : options is { CometRatePxPerHour: null, CometTrack: null, CometDesignation: null } && ADrizzleIsLikely());
        var demosaicedWaits = demosaicedShifts is not null && drizzleAhead;
        var waiting = new List<(FrameInfo Light, StarList Stars, ManifestFrame? Recorded)>();
        // And a graphics card is looked for while the lights are measured: once they are ready to be added up everything would wait for it.
        await using var cardAhead = new Ahead(drizzleAhead && options.Device.Kind != ComputeDeviceKind.Processor ? Task.Run(() => _card.Value, CancellationToken.None) : Task.CompletedTask);
        // What each frame read, turned into shifts once all have: how much larger the lens draws a colour is the run's to say (#2916).
        var mosaicReadingOf = new Dictionary<string, ChannelOffsetsResult>(StringComparer.OrdinalIgnoreCase);
        var demosaicedReadingOf = new Dictionary<string, ChannelOffsetsResult>(StringComparer.OrdinalIgnoreCase);
        var colourReadings = new List<ChannelOffsetsResult>();
        var colourUnmeasured = 0;
        var demosaicedMissing = 0;
        var demosaicedMeasuredOnRerun = 0;
        var demosaicedReadOnTheLight = 0;
        // As this pass calibrates: what lies on the sensor (Calibrator.Covered) is known only once the lights are registered.
        var measuringCalibration = calibration;

        // What was read of one light's demosaiced offsets (ReadDemosaicedAsync), put with the others'.
        void TakeDemosaiced(FrameInfo light, DemosaicedReading read)
        {
            if (read.Offsets is { } offsets)
            {
                demosaicedReadingOf[light.Path] = offsets;
            }
            switch (read.On)
            {
                case DemosaicedOn.ThePlatesLight:
                    demosaicedReadOnTheLight++;
                    break;
                case DemosaicedOn.ThePlate:
                    demosaicedMeasuredOnRerun++;
                    break;
                case DemosaicedOn.Nothing:
                    demosaicedMissing++;
                    break;
            }
        }

        // Once every light that owes the reading has it: how much larger the demosaic leaves a colour is the run's to say, and each light's shifts follow.
        Vector3 SettleDemosaiced(Dictionary<string, ChannelShifts> shifts)
        {
            var left = ColourMagnification.OfRun(demosaicedReadingOf.Values);
            foreach (var (path, reading) in demosaicedReadingOf)
            {
                shifts[path] = ChannelShifts.From(reading, left);
            }
            return left;
        }

        // Where a manifest run read what its manifest lacks.
        void SayWhereDemosaicedWasRead()
        {
            if (demosaicedMeasuredOnRerun > 0)
            {
                logger.LogInformation(
                    "  colour alignment: the manifest holds the mosaic reading only for {Count} frames; their demosaiced offsets were measured on this run's own frames",
                    demosaicedMeasuredOnRerun);
            }
            if (demosaicedReadOnTheLight > 0)
            {
                logger.LogInformation(
                    "  colour alignment: the manifest holds the mosaic reading only, and the demosaiced offsets were read on the lights that the manifest names, for {Count} frames",
                    demosaicedReadOnTheLight);
            }
            if (demosaicedMissing > 0)
            {
                logger.LogWarning(
                    "  colour alignment: the manifest holds the mosaic reading only for {Count} frames, this run's plates have no stars to read the demosaiced "
                        + "offsets on, and the lights they were made from are not where the manifest says; those frames' debayered planes are not colour-aligned "
                        + "(the mosaic's full shift would overshoot)",
                    demosaicedMissing);
            }
        }
        // How far apart the two greens stood on each light that had them brought to one level (#2922).
        var greensApart = new List<float>();
        var warmths = new List<float>(lightList.Count);
        // Each light's data digest, taken once when a manifest is in play (the offsets lookup below and the transform lookup after
        // the measure pass both join on it).
        var lightDigests = manifest is not null ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : null;
        // And the digest of its own data, taken as it was measured, by which this run's manifest names it.
        var dataDigests = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var colourFromManifest = 0;
        // What is darker on each light than its darkest sky, which the registered lights together tell to be on the sensor or in the sky (SensorDroplets, #2573).
        var darkPatches = new Dictionary<string, DarkPatches>(StringComparer.OrdinalIgnoreCase);
        // How bright each colour light shows its sky and its stars, and how much of the stars' light that is beside the others', which a drizzle's lights are brought to one contrast by
        // (SharedContrast). By path, as the colours' offsets are.
        var brightness = new Dictionary<string, FrameBrightness>(StringComparer.OrdinalIgnoreCase);
        var starlight = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
        // What a light says by itself is read for several lights at once (MeasureLightAsync, which looks at no other light); what they say together is added up here, in
        // their own order, so that no result depends on how many are under way or on which is done first.
        var said = new Dictionary<string, LightSays>(StringComparer.OrdinalIgnoreCase);
        // Each light's photosites at the ADC ceiling, for the count of them over the stack (SaturationCounter, #1991).
        var clipped = calKey.SensorType == SensorType.RGGB && !options.MeasureOnly ? new Dictionary<string, SaturationCounter.Noted>(StringComparer.OrdinalIgnoreCase) : null;
        var measuring = new Measuring(calibration, VotesOnBadPixels: badPixelAccumulators is not null, Grades: cloudGrades is not null,
            ReadsColours: colourShifts is not null, ReadsDemosaiced: demosaicedShifts is not null && !demosaicedWaits, ReadsBrightness: !options.MeasureOnly,
            NotesClipped: clipped is not null, ManifestEntryOf: manifest is not null ? ManifestEntryOf : null);
        var lightsAtOnce = options.LightsAtOnce ?? LightsAtOnce(calKey.Width, calKey.Height, Environment.ProcessorCount, MemoryBudget.Current.FreeBytes);
        // Said, because it goes by the memory that is free now, which nobody can look up afterwards.
        logger.LogInformation("  measuring {Count} lights, {AtOnce} at a time", lightList.Count, lightsAtOnce);
        // The measure pass is the long one (load, calibrate, find the stars) and used to say nothing until
        // it ended, which left a status at the share of the phase before it for minutes.
        progress?.Report(new StackingProgress(StackingPhase.Measuring, slug, 0, lightList.Count) { RunShareFrom = runShare.From, RunShareSpan = runShare.Span });
        await foreach (var measured in MeasureLightsAsync(lightList, lightsAtOnce, measuring, calKey.Width, calKey.Height, ct))
        {
            var (lf, stars, metrics) = measured;
            measuredPixels += measured.Pixels;
            said[lf.Path] = measured.Says;
            warmths.Add(measured.Says.OfTheWarm);
            if (measured.Says.GreensApart > 0f)
            {
                greensApart.Add(measured.Says.GreensApart);
            }
            if (badPixelAccumulators is { } accumulators && nightOf is { } nights)
            {
                accumulators[nights[lf]].Add(measured.Votes);
            }
            darkPatches[lf.Path] = measured.Dark;
            if (clipped is not null && measured.Clipped is { } atTheCeiling)
            {
                clipped[lf.Path] = atTheCeiling;
            }
            if (lightDigests is not null && measured.Digest is { } digest)
            {
                lightDigests[lf.Path] = digest;
            }
            if (measured.DataDigest is { } dataDigest)
            {
                dataDigests[lf.Path] = dataDigest;
            }
            if (colourShifts is not null && demosaicedShifts is not null)
            {
                if (measured.OffsetsFrom is { } recorded && recorded.TryGetColourShifts(out var recordedMosaic, out var recordedDemosaiced))
                {
                    colourShifts[lf.Path] = recordedMosaic;
                    if (recordedDemosaiced is { } known)
                    {
                        demosaicedShifts[lf.Path] = known;
                    }
                    else if (demosaicedWaits)
                    {
                        waiting.Add((lf, stars, recorded));
                    }
                    colourFromManifest++;
                }
                else if (measured.Mosaic is { } reading)
                {
                    mosaicReadingOf[lf.Path] = reading;
                    if (!reading.IsMeasured)
                    {
                        colourUnmeasured++;
                        demosaicedReadingOf[lf.Path] = reading;
                    }
                    else
                    {
                        colourReadings.Add(reading);
                        if (demosaicedWaits)
                        {
                            waiting.Add((lf, stars, null));
                        }
                    }
                }
                if (measured.Demosaiced is { } left)
                {
                    TakeDemosaiced(lf, left);
                }
            }
            if (measured.Brightness is { } shown)
            {
                brightness[lf.Path] = shown;
            }
            if (cloudGrades is not null && measured.Grade is { } grade)
            {
                cloudGrades[lf.Path] = grade;
            }
            // The star list is RETAINED (the dataset registrar's model): registration is centroid
            // work, so keeping it makes the register pass below pixel-free instead of reloading,
            // re-calibrating and re-detecting every frame this loop just measured. Centroids only,
            // tens of KB per frame -- the registrar retains them for whole 300-sub sessions.
            frameCandidates.Add((lf, metrics, FrameRegistration.ReferenceScore(metrics), stars));
            progress?.Report(new StackingProgress(StackingPhase.Measuring, slug, frameCandidates.Count, lightList.Count)
            {
                Item = $"{Path.GetFileName(lf.Path)}: calibrated, {stars.Count} stars, HFD {metrics.MedianHfd:0.0}",
            });
        }
        timings.Record(StageNames.Measure, measureStart, lightList.Count, measuredPixels);
        calibration.SayHowWarm(logger, lightList, warmths);
        if (greensApart.Count > 0)
        {
            logger.LogInformation(
                "  the camera's two greens stand {Apart:0.00} of a pixel's noise apart on {Count} of {Total} lights; each is brought to one level",
                StatisticsHelper.MedianFast(CollectionsMarshal.AsSpan(greensApart)), greensApart.Count, lightList.Count);
        }
        var colourLarger = ColourMagnification.OfRun(colourReadings);
        if (colourShifts is not null)
        {
            foreach (var (path, reading) in mosaicReadingOf)
            {
                colourShifts[path] = ChannelShifts.From(reading, colourLarger);
            }
        }
        Vector3? demosaicedLarger = demosaicedShifts is not null && !demosaicedWaits ? SettleDemosaiced(demosaicedShifts) : null;
        if (colourFromManifest > 0)
        {
            logger.LogInformation(
                "  colour alignment: {FromManifest} frames took their offsets from the manifest, {Measured} measured on this run's plates",
                colourFromManifest, colourReadings.Count);
        }
        SayWhereDemosaicedWasRead();
        if (colourReadings.Count + colourUnmeasured > 0)
        {
            ColourAlignmentReport.Log(logger, colourReadings, colourUnmeasured, colourLarger, demosaicedLarger);
        }

        if (options.MeasureOnly)
        {
            return await JudgeMeasuredAsync(slug, lightList, frameCandidates, cloudGrades, groupSw, timings, ct);
        }

        // Digest every candidate ONCE, here, so both the reference lookup and the per-frame
        // transform lookup below read the same map.
        Dictionary<string, FrameInfo>? candidateByDigest = null;
        if (manifest is not null)
        {
            candidateByDigest = new Dictionary<string, FrameInfo>(frameCandidates.Count, StringComparer.Ordinal);
            var digested = new string[frameCandidates.Count];
            Parallel.For(0, frameCandidates.Count, new ParallelOptions { CancellationToken = ct }, i =>
            {
                digested[i] = lightDigests is not null && lightDigests.TryGetValue(frameCandidates[i].Frame.Path, out var known)
                    ? known
                    : FrameProvenance.SourceDigestOf(frameCandidates[i].Frame.Path);
            });
            for (var i = 0; i < frameCandidates.Count; i++)
            {
                if (digested[i].Length > 0)
                {
                    candidateByDigest[digested[i]] = frameCandidates[i].Frame;
                }
            }
        }

        // Reference selection: explicit ReferenceFrameHint wins (substring
        // match on path, first hit), otherwise composite-quality score.
        // The hint is a debug knob for isolating Bayer-drizzle artifacts
        // that correlate with reference choice -- pinning to a frame near
        // the temporal MIDDLE of the session keeps per-frame rotation
        // residuals symmetric around zero so per-channel drizzle coverage
        // stays balanced.
        FrameInfo? reference = null;
        // A manifest's reference OUTRANKS both the hint and the score, and a miss is fatal rather
        // than a fallback. Silently picking a different reference is the exact failure the manifest
        // exists to prevent: a different canvas origin and orientation, two layers that do not
        // overlay, and a screen combine that is meaningless rather than merely inconsistent. That
        // is invisible in every per-frame log line, so it has to stop the run.
        if (manifest is not null && candidateByDigest is not null)
        {
            if (!candidateByDigest.TryGetValue(manifest.ReferenceDigest, out var manifestRef))
            {
                var reason =
                    $"manifest reference {Path.GetFileName(manifest.ReferencePath)} " +
                    $"(digest {manifest.ReferenceDigest[..Math.Min(12, manifest.ReferenceDigest.Length)]}) " +
                    $"is not among this run's {frameCandidates.Count} frames";
                logger.LogError("  [manifest] {Reason}", reason);
                return new GroupResult(slug, lightList.Count, 0, Result: null, MasterFitsPath: null,
                    PreviewPngPath: null, Elapsed: groupSw.Elapsed, SkipReason: reason,
                    Stages: timings.Snapshot());
            }
            reference = manifestRef;
            logger.LogInformation("  [manifest] reference pinned to {File}", Path.GetFileName(reference.Path));
        }
        if (reference is null && !string.IsNullOrEmpty(options.ReferenceFrameHint))
        {
            var hint = options.ReferenceFrameHint;
            var match = frameCandidates.FirstOrDefault(c =>
                c.Frame.Path.Contains(hint, StringComparison.OrdinalIgnoreCase));
            if (match.Frame is not null)
            {
                reference = match.Frame;
                logger.LogInformation("  [refHint] pinning reference to {File} (hint=\"{Hint}\")",
                    Path.GetFileName(reference.Path), hint);
            }
            else
            {
                logger.LogWarning("  [refHint] no candidate path matches \"{Hint}\"; falling back to score-based pick", hint);
            }
        }
        // A light left out by hand (#1644) is never the score's pick: it would be the canvas every kept light registers onto while left
        // out itself. A reference pinned by the manifest or the hint stays (the canvas is theirs to name), and the log says it is left out.
        var handOutForReference = new HashSet<string>(options.RejectedByHand.IsDefaultOrEmpty ? [] : options.RejectedByHand.Select(FrameReassignment.Normalise), StringComparer.OrdinalIgnoreCase);
        bool IsHandOut(FrameInfo frame) => handOutForReference.Contains(FrameReassignment.PlaceOf(options.DataRoot, frame.Path) ?? Path.GetFileName(frame.Path));
        if (reference is not null && IsHandOut(reference))
        {
            logger.LogWarning("  reference {File} is left out by hand, but it was pinned, so the lights are still registered onto it", Path.GetFileName(reference.Path));
        }
        // A mosaic's lights show different parts of the sky: which of them show the same one, and where on the sky each of them lies, is read off the stars of all of them before one is placed. Its
        // reference is the light that the middle panel was placed by.
        MosaicPlan? mosaic = null;
        if (options.Mosaic)
        {
            var planStart = StageTimings.Start();
            if (reference is not null)
            {
                logger.LogWarning("  [mosaic] {File} is not taken as the reference: a mosaic's canvas lies about its middle panel", Path.GetFileName(reference.Path));
            }
            (mosaic, var whyNot) = await PlanMosaicAsync(frameCandidates, IsHandOut, calibration, calKey.Width, calKey.Height, ct);
            timings.Record(StageNames.Register, planStart, 0);
            if (mosaic is null)
            {
                logger.LogWarning("  [skip] {Reason}", whyNot);
                return new GroupResult(slug, lightList.Count, 0, Result: null, MasterFitsPath: null,
                    PreviewPngPath: null, Elapsed: groupSw.Elapsed, SkipReason: whyNot,
                    Stages: timings.Snapshot());
            }
            reference = frameCandidates[mosaic.Panels[mosaic.Middle].Best].Frame;
        }
        if (reference is null && FrameRegistration.TryPickReference(frameCandidates.Where(c => !IsHandOut(c.Frame)), static c => c.Score, static c => c.Stars, out var picked))
        {
            reference = picked.Frame;
        }
        if (reference is null)
        {
            logger.LogWarning("  [skip] no reference frame could be picked");
            return new GroupResult(slug, lightList.Count, 0, Result: null, MasterFitsPath: null,
                PreviewPngPath: null, Elapsed: groupSw.Elapsed, SkipReason: "no reference frame could be picked",
                Stages: timings.Snapshot());
        }
        var refCandidate = frameCandidates.First(s => s.Frame.Path == reference.Path);
        logger.LogInformation("  reference: {File} (stars={Stars} hfd={Hfd:F2} ecc={Ecc:F3} score={Score:F1}, {ElapsedMs} ms)",
            Path.GetFileName(reference.Path),
            refCandidate.Metrics.StarCount,
            refCandidate.Metrics.MedianHfd,
            refCandidate.Metrics.MedianEllipticity,
            refCandidate.Score,
            (long)Stopwatch.GetElapsedTime(measureStart).TotalMilliseconds);

        // The reference raw stays loaded once: its meta + dims feed the drizzle gate, the canvas
        // and the post-processor. Registration itself no longer reads it -- the register phase
        // works entirely from the star lists the measure pass retained (the reference's included),
        // which is what deleted this method's second detect-per-frame pass. Reference prep charges
        // to the register stage, mirroring the registrar (its register stage opens with the
        // reference quad build).
        var registerStart = StageTimings.Start();
        var referenceRaw = await reference.LoadFullAsync(ct);
        // Grab the FITS header WCS as a plate-solve search hint. N.I.N.A.
        // captures usually stamp approximate RA/DEC keywords; we pass
        // these to CatalogPlateSolver so it knows where to look.
        WCS? searchHint = null;
        if (!Image.TryReadFitsFile(reference.Path, out _, out searchHint))
        {
            logger.LogWarning("  [warn] couldn't reread ref FITS for WCS hint: {Path}", reference.Path);
        }
        // Comet mode: the canvas rate either came from the caller or is derived HERE, before any
        // frame is registered, because the compose below needs it per frame. Deriving it needs the
        // reference frame's own WCS, which is why this is the one place in the pipeline that
        // plate-solves anything other than the finished master -- registration itself is
        // frame-to-frame star matching and never needed to know where the sky was.
        //
        // An explicit rate wins over a designation, so --comet-rate stays the offline answer and the
        // override for an ephemeris that turns out to be wrong.
        var cometRate = options.CometRatePxPerHour;
        // The full fit, kept alongside the bare rate because the STAR layer needs the one thing a
        // rate cannot carry: where the body actually IS. A manual --comet-rate has no anchor by
        // construction (a rate is a difference, and the flag states only the difference), so that
        // path can register on the comet but cannot mask it out of the companion layer.
        CometRate? cometFit = null;
        // Why a track given as a file cannot serve these frames (another site, another night), said in the skip.
        string? cometTrackRefusal = null;
        // A track given as a file (CometTrack) is the comet named as surely as a designation is.
        if (cometRate is null && (options.CometTrack is not null || options.CometDesignation is not null))
        {
            (cometFit, cometTrackRefusal) = await TryResolveCometRateAsync(lightList, referenceRaw, searchHint, ct);
            cometRate = cometFit?.PxPerHour;
            if (cometRate is null)
            {
                // REFUSE, never fall back to a star-aligned stack. The caller asked for the body to
                // be registered; a star-aligned master is a different product that happens to land
                // at the same path, carry the same slug and look entirely plausible. Nothing
                // downstream can tell the two apart -- the header records the strategy, not what the
                // registration was ON -- so the fallback turned a failed ephemeris lookup into a
                // silently wrong deliverable. That is the same failure class as an AI enhancer
                // handed out-of-distribution input: a confident answer to a question nobody asked.
                //
                // Found on C/2025 R2 (SWAN), where the designation was being sent to Horizons in its
                // compact form and rejected. The run went on to spend its whole integration
                // producing a duplicate of a master that already existed.
                // Worded by what was given: a track file is no --comet to drop, and a workbench step has neither option.
                // The track's own fault sends the person to another track; anything else (the reference frame would not
                // solve, the fit failed) leaves the track as it is and says what is wrong instead.
                var reason = options.CometTrack is { } givenTrack
                    ? $"comet registration on the track of \"{givenTrack.Designation}\" gave no rate: "
                        + (cometTrackRefusal is { } trackFault
                            ? $"{trackFault}; give a track asked from these frames' site over their night, or a rate"
                            : "the reference frame did not plate-solve or the track could not be fitted to it (the log says which); a reference "
                                + "frame that solves, or a rate, is needed")
                    : $"comet registration was requested for \""
                        + (string.IsNullOrWhiteSpace(options.CometDesignation) ? referenceRaw.ImageMeta.ObjectName : options.CometDesignation)
                        + "\" but no rate could be derived; pass --comet-rate dx,dy to supply one, or drop --comet to stack star-aligned on purpose";
                logger.LogWarning("  [skip] {Reason}", reason);
                return new GroupResult(slug, lightList.Count, 0, Result: null, MasterFitsPath: null,
                    PreviewPngPath: null, Elapsed: groupSw.Elapsed, SkipReason: reason,
                    Stages: timings.Snapshot());
            }
        }

        // No registrar at all under a manifest. Not merely unnecessary: for a starless layer the
        // reference itself has no stars, so building reference quads from its list is meaningless
        // work on an empty list.
        // Nor for a mosaic, whose lights have their places already.
        using var registerLoop = manifest is null && mosaic is null
            ? await RegisterLoop.CreateAsync(refCandidate.Stars, options.QuadStars, referenceRaw.Width, referenceRaw.Height, ct)
            : null;
        // State the fingerprint set on SUCCESS, not only when registration collapses. Both counts
        // were already computed here and thrown away, and their absence is what makes the
        // still-pending port of the dataset builder's two registration fixes (detect pre-debayer
        // rather than on an interpolated colour plane; cap QuadStars at the bright end) unmeasurable
        // on this path: the effect shows up as a change in reference stars and quads BEFORE it shows
        // up as a change in how many frames register, and a run that registers everything both ways
        // would otherwise look identical. Mirrors SessionRegistrar's line of the same shape so the
        // two paths' logs can be read side by side.
        if (registerLoop is not null)
        {
            logger.LogInformation("  reference {File} stars={Stars} quads={Quads} (top {Cap})",
                Path.GetFileName(reference.Path), registerLoop.ReferenceStarCount, registerLoop.ReferenceQuadCount, options.QuadStars);
        }
        // Reference-frame metrics so the matched tuple gets a real
        // FrameMetrics even for the reference (which never goes through
        // the register loop). Used by the post-registration quality
        // filter -- without it the reference would be a (0,0,0) outlier
        // and always survive even if it's actually the worst.
        var referenceMetrics = refCandidate.Metrics;

        // Diagnostic per-frame dumps (--save-calibrated / --save-normalized). Built once and
        // handed to the strategies; null when neither flag is set, so the off path allocates
        // nothing and every existing run is byte-identical.
        var intermediates = options.SaveCalibrated || options.SaveNormalized
            ? new IntermediateFrameWriter(stagingDir, options.SaveCalibrated, options.SaveNormalized, logger)
            : null;

        if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true);
        Directory.CreateDirectory(stagingDir);

        // One frame's colour shifts, or none: a frame the measure pass did not read (too few stars, a mono frame, the option off)
        // is placed by its transform alone, which is what every frame was before colour alignment.
        ChannelShifts ColourShiftsOf(string lightPath)
            => colourShifts is not null && colourShifts.TryGetValue(lightPath, out var shifts) ? shifts : ChannelShifts.None;

        // The same frame's offsets as the stack's demosaic leaves them, for the strategies that warp debayered planes.
        ChannelShifts DemosaicedColourShiftsOf(string lightPath)
            => demosaicedShifts is not null && demosaicedShifts.TryGetValue(lightPath, out var shifts) ? shifts : ChannelShifts.None;

        var referencePath = reference.Path;
        bool IsReference(FrameInfo light) => string.Equals(light.Path, referencePath, StringComparison.OrdinalIgnoreCase);

        // Where the register loop puts a light; null for one that it is not asked about: the reference, and every light whose place comes from a manifest or from a mosaic.
        async Task<(int Number, RegisterLoop.Attempt? Placed)> PlaceAsync(int number, CancellationToken stop)
        {
            var candidate = frameCandidates[number];
            if (registerLoop is null || IsReference(candidate.Frame))
            {
                return (number, null);
            }
            return (number, await registerLoop.PlaceAsync(candidate.Stars, stop));
        }

        // 3b. Per-light: register the RETAINED star lists against the reference through the shared
        // RegisterLoop (min-stars floor -> quad-form -> tolerance ladder -> rigid refine, plus the
        // census + skip counters -- the same loop body the dataset registrar runs). No pixel is
        // read in this phase any more; the warp producer loads frames when integration streams.
        // The skip split by CAUSE matters because a bare tally cannot separate a DETECTION problem
        // (few quads anywhere) from a PURITY one (plenty of quads on both sides that still do not
        // correspond), and those have opposite fixes.
        // Starless rides ALONGSIDE the original rather than replacing it: the comet layer wants the
        // star-removed plate and the star layer wants its stars, and one run now builds both.
        var matched = new List<MatchedLight>();
        // Every candidate's fate and its STAR solution, for the manifest. Parallel to `matched` only
        // for the frames that survive; a skipped frame is recorded here and absent there, which is the
        // whole point (see StackManifest: "considered and rejected" and "never offered" differ).
        var manifestFates = new List<(FrameInfo Frame, FrameFate Fate, Matrix3x2? Star)>(frameCandidates.Count);
        var skipCount = 0;
        // What the manifest records beside a frame's fate: its measured metrics and the reasons the quality gate named, by path.
        var frameExtras = new Dictionary<string, (FrameMetrics Metrics, FrameRejectReason Reasons)>(StringComparer.OrdinalIgnoreCase);
        // Where a light lies is found by its stars and the reference's alone, so several are asked at once. What follows takes them one by one, in their order.
        await foreach (var (number, placed) in SideBySide.SelectAsync([.. Enumerable.Range(0, frameCandidates.Count)], Environment.ProcessorCount, PlaceAsync, ct))
        {
            ct.ThrowIfCancellationRequested();
            var candidate = frameCandidates[number];
            var name = Path.GetFileNameWithoutExtension(candidate.Frame.Path);

            Matrix3x2? transform;
            // Why the register loop, or the mosaic, left the frame out; stays null where a manifest chose the frames.
            RegisterLoop.SkipCause? skip = null;
            var matchedAgainst = mosaic is null ? "the reference" : "any panel of the mosaic";
            var frameMetrics = candidate.Metrics;
            // A DERIVED plate has different pixels by construction, so it can only be matched by
            // provenance. SRCDGST states it outright and is preferred; failing that, the exposure
            // epoch is a join that costs nothing, because sxt preserves DATE-OBS and the manifest
            // already records it. The uniqueness of those epochs is checked ONCE when the map is
            // built -- a duplicated epoch would silently hand one frame another's transform, so
            // the map is simply not offered in that case.
            var entry = manifestByDigest is null ? null : ManifestEntryOf(
                candidate.Frame,
                lightDigests is not null && lightDigests.TryGetValue(candidate.Frame.Path, out var digest) ? digest : "");
            // What the light's stars said, the reference's too, for a plate without them has none to ask: what a star remover leaves of a star passes for one, and is not one.
            if (entry?.Starlight is [var red, var green, var blue])
            {
                starlight[candidate.Frame.Path] = new Vector3(red, green, blue);
            }
            var inMosaic = mosaic?.Lights[number];
            if (inMosaic is { } laid)
            {
                // On the canvas, about where all of it lies; exactly, patch by patch, it says so itself.
                transform = laid.Place?.Whole;
                manifestFates.Add((candidate.Frame, laid.Fate, transform));
                if (transform is null)
                {
                    skip = laid.Fate switch
                    {
                        FrameFate.SkippedTooFewStars => RegisterLoop.SkipCause.TooFewStars,
                        FrameFate.SkippedStarsTwice => RegisterLoop.SkipCause.StarsTwice,
                        _ => RegisterLoop.SkipCause.NoQuadFit,
                    };
                    logger.LogInformation("  [{Name}] -> SKIP (no place in the mosaic: {Why})", name, WhyLeftOut(candidate.Stars.Count, skip, matchedAgainst));
                }
            }
            else if (IsReference(candidate.Frame))
            {
                transform = Matrix3x2.Identity;
                frameMetrics = referenceMetrics;
                registerLoop?.AddReference(referenceMetrics);
                manifestFates.Add((candidate.Frame, FrameFate.Matched, Matrix3x2.Identity));
            }
            else if (manifestByDigest is not null)
            {
                // Selection AND transform both come from the manifest. A frame it does not list as
                // matched is dropped here rather than registered on its own: the layers must agree on
                // depth, and a frame the star layer rejected for bad stars is precisely the one that
                // must not quietly contribute to the comet layer.
                if (entry?.AsMatrix() is { } fromManifest)
                {
                    transform = fromManifest;
                    manifestFates.Add((candidate.Frame, FrameFate.Matched, fromManifest));
                }
                else
                {
                    // Not recorded in this run's manifest at all. The manifest distinguishes a frame
                    // that was considered and rejected from one that was never offered, and a frame
                    // the INPUT manifest did not list as matched was never offered to this run: the
                    // selection came from that manifest, not from here. Listing it as a quality
                    // reject re-listed the whole 244-frame group behind a stack of its 79-frame
                    // third, and a downstream split reading that manifest would have re-offered
                    // every frame the third had been cut to exclude.
                    transform = null;
                    logger.LogInformation("  [{Name}] -> SKIP (not a matched frame in the manifest)", name);
                }
            }
            else
            {
                // A null manifest is exactly what builds the register loop above, so arriving here
                // without one is a contradiction rather than a case to handle.
                if (registerLoop is not { } loop || placed is not { } found)
                {
                    throw new InvalidOperationException("No manifest and no register loop: nothing can register this frame.");
                }
                var attempt = loop.Count(found, candidate.Stars.Count, candidate.Metrics);
                transform = attempt.Transform;
                skip = attempt.Skip;
                manifestFates.Add((candidate.Frame, attempt.Skip switch
                {
                    RegisterLoop.SkipCause.TooFewStars => FrameFate.SkippedTooFewStars,
                    RegisterLoop.SkipCause.NoQuadFit => FrameFate.SkippedNoQuadFit,
                    RegisterLoop.SkipCause.TooLittleInCommon => FrameFate.SkippedTooLittleInCommon,
                    RegisterLoop.SkipCause.StarsTwice => FrameFate.SkippedStarsTwice,
                    _ => FrameFate.Matched,
                }, attempt.Transform));
                switch (attempt.Skip)
                {
                    case RegisterLoop.SkipCause.TooFewStars:
                        logger.LogInformation("  [{Name}] stars={Stars} -> SKIP (too few stars)",
                            name, candidate.Stars.Count);
                        break;
                    case RegisterLoop.SkipCause.StarsTwice when attempt.TwiceBy is { } apart:
                        logger.LogInformation("  [{Name}] stars={Stars} -> SKIP (it shows its stars twice, {Off:F0} px apart: the telescope moved while it was exposed)",
                            name, candidate.Stars.Count, apart.Length());
                        break;
                    case RegisterLoop.SkipCause.NoQuadFit:
                        logger.LogInformation(
                            "  [{Name}] stars={Stars} quads={Quads} vs reference quads={RefQuads} -> SKIP (no quad fit at any tolerance)",
                            name, candidate.Stars.Count, attempt.LightQuads, loop.ReferenceQuadCount);
                        break;
                    case RegisterLoop.SkipCause.TooLittleInCommon when attempt.FarOff is { } farOff:
                        var middle = new Vector2(referenceRaw.Width / 2f, referenceRaw.Height / 2f);
                        var off = Vector2.Transform(middle, farOff) - middle;
                        logger.LogInformation(
                            "  [{Name}] stars={Stars} -> SKIP (it shares {InCommon:F0} % of its picture with the reference, under the {Least:F0} % a stack takes: its middle lies {Off:F0} px off, {OffX:F0} across and {OffY:F0} down)",
                            name, candidate.Stars.Count, 100f * attempt.InCommon, 100f * FrameRegistration.LeastInCommon, off.Length(), off.X, off.Y);
                        break;
                    default:
                        if (attempt.TwiceBy is { } between)
                        {
                            logger.LogInformation("  [{Name}] it shows its stars twice, {Off:F0} px apart, the second time much fainter: the telescope moved while it was exposed", name, between.Length());
                        }
                        if (attempt.QuadStars > options.QuadStars)
                        {
                            logger.LogInformation("  [{Name}] its {Fewer} brightest stars found no fit, its {More} brightest did; it shares {InCommon:F0} % of its picture with the reference",
                                name, options.QuadStars, attempt.QuadStars, 100f * attempt.InCommon);
                        }
                        logger.LogInformation(
                            "  [{Name}] stars={Stars} quads={Quads} hfd={Hfd:F2} fwhm={Fwhm:F2} ecc={Ecc:F3} -> MATCH qt={Tol:F3} refine: rot={Rot:F3}° s={Scale:F5} t=({Tx:F2},{Ty:F2}) rms={Rms:F2}px from {RefMatched} pairs, {Unmoved} unmoved dropped",
                            name, candidate.Stars.Count, attempt.LightQuads,
                            frameMetrics.MedianHfd, frameMetrics.MedianFwhm, frameMetrics.MedianEllipticity,
                            attempt.QuadTolerance, attempt.RefineRotationDeg, attempt.RefineScale,
                            attempt.RefineTx, attempt.RefineTy, attempt.RefineRmsPx, attempt.RefineMatchedPairs, attempt.RefineUnmovedDropped);
                        break;
                }
            }
            frameExtras[candidate.Frame.Path] = (frameMetrics, FrameRejectReason.Kept);

            // Comet tracking: re-reference this frame onto the MOVING target. The star solution put it
            // on the reference's star grid; subtracting the target's drift since the reference epoch
            // pins the target instead. Composed AFTER the star solution so it acts in canvas space,
            // which is the only basis where the target's motion is separable from dither and field
            // rotation. The reference frame needs no special case: its dt is zero.
            //
            // The star solution is KEPT rather than overwritten, because the companion star layer is
            // that same registration without the compose. Re-deriving it later by composing the
            // inverse translation would be exact arithmetic and still wrong as a design: it would put
            // the definition of the compose in two places, and the second copy only breaks when the
            // first one changes.
            var starOnly = transform;
            if (cometRate is { } cometDrift && transform is { } starSolution)
            {
                transform = CometCompose.ToCometGrid(
                    starSolution, cometDrift, CometCompose.DriftHours(candidate.Frame.Meta, reference.Meta));
            }

            if (transform is null)
            {
                skipCount++;
                progress?.Report(new StackingProgress(StackingPhase.Registering, slug, matched.Count + skipCount, lightList.Count)
                {
                    Item = LeftOutText(name, candidate.Stars.Count, skip, matchedAgainst),
                });
                continue;
            }

            matched.Add(new MatchedLight(candidate.Frame, null, transform.Value, starOnly ?? transform.Value, frameMetrics) { Panel = inMosaic?.Panel ?? 0, Place = inMosaic?.Place });
            progress?.Report(new StackingProgress(StackingPhase.Registering, slug, matched.Count + skipCount, lightList.Count)
            {
                Item = $"{name}: registered, {candidate.Stars.Count} stars, shift {transform.Value.M31:+0.0;-0.0} {transform.Value.M32:+0.0;-0.0} px, "
                    + $"rotation {MathF.Atan2(transform.Value.M12, transform.Value.M11) * 180f / MathF.PI:0.00} deg",
            });
        }
        if (manifestByDigest is null)
        {
            CompareStarlight(matched, brightness, referenceRaw.Width, referenceRaw.Height, starlight);
        }
        // One census, reused by the summary line here and the collapse warning below -- two
        // renderings of the same numbers is how one of them ends up stale (the registrar learned
        // that with its min/max quad range, which is inside the census now).
        var registrationCensus = registerLoop is null
            ? "n/a (manifest)"
            : RegistrationCensus.Describe(registerLoop.MeasureCensus());
        if (mosaic is not null)
        {
            logger.LogInformation("  {Matched}/{Attempted} lights have a place in the mosaic, a canvas of {Width}x{Height}", matched.Count, lightList.Count, mosaic.Width, mosaic.Height);
        }
        else if (registerLoop is null)
        {
            logger.LogInformation(
                "  adopted {Matched}/{Attempted} transforms from the manifest (skipped {Skipped} not listed as matched) in {ElapsedMs} ms",
                matched.Count, lightList.Count, skipCount,
                (long)Stopwatch.GetElapsedTime(registerStart).TotalMilliseconds);
        }
        else
        {
            logger.LogInformation(
                "  registered {Matched}/{Attempted} frames (skipped {Skipped}: {For}) in {ElapsedMs} ms; census {Census}",
                matched.Count, lightList.Count, skipCount, registerLoop.SkippedFor,
                (long)Stopwatch.GetElapsedTime(registerStart).TotalMilliseconds, registrationCensus);
        }
        // Items = every frame attempted (a failed match still cost its quad-form + tolerance
        // ladder). Pixels are ZERO now, same as the registrar's register stage: this phase works
        // from the retained star lists, and the reload + re-detect pass whose pixel throughput used
        // to be recorded here is the double-detect the collapse removed (task #21). Pinned by the
        // synthetic pipeline test.
        timings.Record(StageNames.Register, registerStart, lightList.Count);
        hostTracker.Log(logger, $"register/{slug}");

        // Whoever is left out for what a person, a grading step, the quality gate or the cloud judge says of it.
        var judged = mosaic is null ? await JudgeAsync(slug, lightList, matched, mosaic: false, manifest, manifestFates, frameExtras, cloudGrades?.ToImmutable(), ct)
            : await JudgePanelsAsync(slug, lightList, matched, mosaic, manifestFates, frameExtras, cloudGrades?.ToImmutable(), ct);
        matched = judged.Kept;
        var (recordedLimits, leftOutForQuality, leftOutForCloud) = (judged.Limits, judged.LeftOutForQuality, judged.LeftOutForCloud);

        // What goes into the stack, one line each: the integration weighs every kept frame alike (its rejection is per pixel, and says
        // so in its own strip lines), so a kept frame is "stacked" at weight 1 and a frame left out was said above, with its cause.
        foreach (var kept in matched)
        {
            progress?.Report(new StackingProgress(StackingPhase.Registering, slug, matched.Count, lightList.Count)
            {
                Item = $"{Path.GetFileNameWithoutExtension(kept.Light.Path)}: stacked, weight 1, HFD {kept.Metrics.MedianHfd:0.00} px, {kept.Metrics.StarCount} stars",
            });
        }

        if (matched.Count < 2 && CloudRejection.EmptiedGroupReason(matched.Count + leftOutForCloud, leftOutForCloud) is { } cloudReason)
        {
            // The frames registered; the cloud filter took them, so the registration census below would point at the wrong step.
            logger.LogWarning("  [skip] {Reason}", cloudReason);
            try { Directory.Delete(stagingDir, recursive: true); } catch { /* hygiene */ }
            return new GroupResult(slug, lightList.Count, matched.Count, Result: null, MasterFitsPath: null,
                PreviewPngPath: null, Elapsed: groupSw.Elapsed, SkipReason: cloudReason, Stages: timings.Snapshot());
        }

        if (matched.Count < 2)
        {
            // WARNING level is what a run's log actually shows, so it has to be self-diagnosing:
            // the census separates a detection problem (few quads anywhere) from a purity one
            // (plenty of quads on both sides that do not correspond), and those have opposite
            // fixes. Same shape as SessionRegistrar's collapse warning, so the two paths' logs
            // read side by side.
            if (mosaic is not null)
            {
                logger.LogWarning("  [skip] no panel of the mosaic has two lights to stack");
            }
            else if (registerLoop is null)
            {
                logger.LogWarning(
                    "  [skip] fewer than 2 matched frames; integration would be meaningless. reference {RefFile}, and the manifest selected too few of this run's frames -- check it describes these frames",
                    Path.GetFileName(reference.Path));
            }
            else
            {
                logger.LogWarning(
                    "  [skip] fewer than 2 matched frames; integration would be meaningless. reference {RefFile} stars={RefStars} quads={RefQuads}, skipped {For}. census {Census}",
                    Path.GetFileName(reference.Path), registerLoop.ReferenceStarCount, registerLoop.ReferenceQuadCount,
                    registerLoop.SkippedFor, registrationCensus);
            }
            try { Directory.Delete(stagingDir, recursive: true); } catch { /* hygiene */ }
            return new GroupResult(slug, lightList.Count, matched.Count, Result: null, MasterFitsPath: null,
                PreviewPngPath: null, Elapsed: groupSw.Elapsed, SkipReason: "fewer than 2 matched frames",
                Stages: timings.Snapshot());
        }

        // What lay on the sensor for a part of the run (dew, #2573) has no data in the lights that show it, whichever way they are stacked: every strategy calibrates through this calibrator. A
        // star remover reads whole frames, so its plates are made without, and lose the same places when they are stacked. Where that leaves a stack without data, it says so (MarkWhereNoLightReached).
        var forStarRemoval = calibration;
        // A mosaic's panel is combined by itself, and no other reaches its sky outside the overlap, so each has to show the sky under a place by itself. Without a mosaic all lights are of panel 0.
        var covered = SensorDroplets.OnTheSensor([.. matched.Select(m => (darkPatches.GetValueOrDefault(m.Light.Path, DarkPatches.None), m.StarTransform))], referenceRaw.Width, referenceRaw.Height,
            logger, drizzle: options.DrizzleOptions, integrations: [.. matched.Index().GroupBy(static light => light.Item.Panel, static light => light.Index).Select(static panel => panel.ToImmutableArray())]);
        if (!covered.IsEmpty)
        {
            calibration = calibration.WithoutDataAt(covered);
        }

        // Per-frame star removal, the comet LAYER (artifact 3 of docs/plans/comet-integration.md).
        //
        // <para>Placed HERE, between registration and integration, because that is the only point
        // where both halves are true: the frames have already been registered WITH their stars (a
        // starless plate has no quads and cannot be registered at all), and nothing has integrated
        // yet. Removing the stars per frame before integrating is what keeps the trails out, rather
        // than trying to reject them statistically afterwards.</para>
        //
        // <para><b>sxt must see CALIBRATED pixels.</b> It is a network trained on astronomical
        // images, and a raw frame carries a pedestal, dark current, hot pixels and vignetting -- hot
        // pixels look like faint stars, and vignetting moves the local background it separates star
        // from sky against. So each frame is calibrated here and the starless result is written out
        // ALREADY CALIBRATED, and integration is then handed a no-op calibrator. Calibrating twice
        // is the failure this avoids, and it would be silent: bias and dark subtracted twice, flat
        // divided twice, and a master that merely looks a bit wrong.</para>
        var integrationCalibration = calibration;
        if (options.RemoveStarsPerFrame)
        {
            // Asked of what the per-frame path calls, the parameterless EnhanceAsync, whose backend is Auto.
            if (!Enhancement.IEnhancerAvailability.ServesAny(starRemover, Enhancement.EnhanceOptions.Default))
            {
                var reason = "--remove-stars needs a star remover, and none serves: RC-Astro StarXTerminator is not installed or not licensed, and TianWen's own remover's weights are not installed";
                logger.LogError("  [starless] {Reason}", reason);
                try { Directory.Delete(stagingDir, recursive: true); } catch { /* hygiene */ }
                return new GroupResult(slug, lightList.Count, matched.Count, Result: null, MasterFitsPath: null,
                    PreviewPngPath: null, Elapsed: groupSw.Elapsed, SkipReason: reason, Stages: timings.Snapshot());
            }

            // Beside the calibration-master cache, NOT under _staging: staging is wiped at the start
            // of every group, and these plates are the one intermediate worth keeping across runs into
            // the same output directory (see the reuse below). Each carries SRCDGST + STARMODE, which
            // is what makes reuse safe, and a TianWen SWCREATE, which is what keeps the scan from ever
            // ingesting one as a light.
            var starlessDir = Path.Combine(outputDir, "starless", slug);
            Directory.CreateDirectory(starlessDir);
            var starlessStart = StageTimings.Start();
            long starlessPixels = 0;
            var reusedPlates = 0;
            for (var i = 0; i < matched.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (light, transform) = (matched[i].Light, matched[i].Transform);
                var starlessPath = Path.Combine(starlessDir, Path.GetFileNameWithoutExtension(light.Path) + "_starless.fits");
                var sourceDigest = FrameProvenance.SourceDigestOf(light.Path);

                // Reuse a plate an earlier run into this output directory already made of THIS frame in
                // THIS mode. Star removal is deterministic in its inputs and costs ~7 s a frame, so
                // iterating on anything downstream of it (the rejector, the star layer, the composite)
                // would otherwise pay ten minutes per attempt for pixels that cannot come out different.
                // Identity is the digest, never the filename: the plate carries SRCDGST for exactly this.
                // A plate with no mode card predates the card and was made in the default mode.
                if (File.Exists(starlessPath)
                    && FrameProvenance.TryReadSourceDigest(starlessPath) == sourceDigest
                    && (FrameProvenance.TryReadCard(starlessPath, StarRemovalModeKeyword) ?? nameof(StarRemovalMode.Mosaic))
                        == options.StarRemovalMode.ToString())
                {
                    reusedPlates++;
                    matched[i] = matched[i] with { Starless = light with { Path = starlessPath } };
                    continue;
                }

                var calibrated = RawLightDecoder.DecodeCalibrate(new RawLightSource(light.Path, transform), forStarRemoval.For(light), nameof(StackingPipeline), intermediates);
                Image starless;
                try
                {
                    // sxt must see [0, 1] pixels, not ADU. A star remover normalises internally and
                    // CLIPS what is already above its range, so handing it a 16-bit calibrated frame
                    // (sky background ~3900 ADU) returns a plate that is uniformly 1.0 -- every pixel
                    // white, no error, no warning. Measured on a real sub: ADU in (min 1796 / med 3928
                    // / max 65535) came back min = med = max = 1, while the same frame divided by
                    // 65535 came back min 0.028 / med 0.055 / max 0.14, which is a correct starless
                    // plate (background preserved, saturated peaks gone with the stars).
                    //
                    // The divisor is the CONTAINER full scale, not the frame's own peak: every frame
                    // in the group must be divided by the same number or the integration sums
                    // inconsistently scaled data. See ScaleToFullScaleInPlace.
                    var fullScale = light.BitDepth.UnsignedFullScale is { } scale ? (float)scale : calibrated.MaxValue;
                    starless = await RemoveStarsFromFrameAsync(
                        calibrated.ScaleToFullScaleInPlace(fullScale), options.StarRemovalMode, starRemover, logger, ct);
                }
                finally
                {
                    // Apply consumed the raw and handed us ownership; the enhancer returns a new
                    // plate, so the calibrated input is ours to release either way.
                    calibrated.Release();
                }

                starlessPixels += (long)starless.Width * starless.Height;
                starless.WriteToFitsFile(starlessPath, null, new Dictionary<string, (object Value, string Comment)>
                {
                    // Provenance, so the plate is not mistakable for a light if it outlives the run,
                    // and so a manifest-driven consumer can match it back without a filename rule.
                    [FrameProvenance.SourceDigestKeyword] = (sourceDigest, "Data digest of the frame this was derived from"),
                    ["STARLESS"] = (true, "Stars removed per-frame before integration"),
                    [StarRemovalModeKeyword] = (options.StarRemovalMode.ToString(), "How the CFA frame was shaped for the star remover"),
                    // Ours, so the scan's provenance skip drops it if it ever lands beside the lights;
                    // the star remover otherwise hands back the capture software's own SWCREATE.
                    ["SWCREATE"] = (IntegrationFitsWriter.SoftwareCreator, "Software that created this plate"),
                    // The plate is [0, 1] by construction (above), so DECLARE that rather than leave
                    // the integrator to infer a scale from the plate's own observed peak. A starless
                    // plate's peak is far below full scale -- the brightest thing in the frame was a
                    // star and the stars are gone -- so an inferred scale would divide the master by
                    // ~0.14 and land it 7x brighter than the star-aligned master it has to be
                    // screen-combined with. SATURATE is what Image.TryReadFitsFile parses back into
                    // ImageMeta.SensorFullScaleAdu, hence into UnitScaleDivisor.
                    ["SATURATE"] = (1.0, "Full scale of these pixels; the plate is unit-referred"),
                });
                starless.Release();

                // Keep the original. Replacing it here is what used to make --remove-stars unusable for a
                // two-layer run: every later consumer, the star layer included, saw only starless plates.
                matched[i] = matched[i] with { Starless = light with { Path = starlessPath } };
                if ((i + 1) % 15 == 0 || i + 1 == matched.Count)
                {
                    logger.LogInformation("  [starless] {Done}/{Total}", i + 1, matched.Count);
                }
            }
            timings.Record(StageNames.Measure, starlessStart, matched.Count, starlessPixels);
            // Everything downstream reads ALREADY-CALIBRATED pixels from here on.
            integrationCalibration = GroupCalibration.None.WithoutDataAt(calibration.For(reference).Covered);
            logger.LogInformation(
                "  [starless] {Count} frames in {Dir} ({Reused} reused from an earlier run) in {ElapsedMs} ms; integration calibration disabled",
                matched.Count, starlessDir, reusedPlates, (long)Stopwatch.GetElapsedTime(starlessStart).TotalMilliseconds);
        }

        // The up-front gate below runs for a FORCED BayerDrizzle (--strategy BayerDrizzle; the selector may also
        // pick it at scale), so we fail fast with a clear reason rather than producing
        // a NaN-riddled master at low frame count or on a Mono / Color
        // sensor where the per-pixel Bayer dispatch is meaningless. Both
        // checks would otherwise sneak through into RunAsync and produce
        // either a useless master (low N) or a wrong-channel-assignment
        // master (non-RGGB).
        // Both drizzle variants share the same algorithmic preconditions
        // (RGGB sensor for Bayer dispatch + enough matched frames for
        // robust R/B coverage); only memory layout differs. Gate them
        // identically.
        // Not where drizzle is opted out (StatesADrizzle): what the stated drizzle needs then says nothing about this group,
        // which is stacked by another strategy.
        if (options.StatesADrizzle)
        {
            var drizzleOpts = options.DrizzleOptions ?? new DrizzleOptions();
            var kindName = options.ForcedStrategy.Value;
            if (referenceRaw.ImageMeta.SensorType != SensorType.RGGB)
            {
                logger.LogWarning("  [skip] {Kind} requires SensorType.RGGB (got {Sensor})",
                    kindName, referenceRaw.ImageMeta.SensorType);
                try { Directory.Delete(stagingDir, recursive: true); } catch { /* hygiene */ }
                return new GroupResult(slug, lightList.Count, matched.Count, Result: null, MasterFitsPath: null,
                    PreviewPngPath: null, Elapsed: groupSw.Elapsed,
                    SkipReason: $"{kindName} requires SensorType.RGGB (got {referenceRaw.ImageMeta.SensorType})",
                    Stages: timings.Snapshot());
            }
            // Counted AFTER the star-quality and the cloud filter, because a drizzle's coverage is made of the frames that
            // are integrated. The reason says when it was a filter that took the group under the minimum (#1992, #2419).
            // Of a mosaic each panel is counted by itself.
            var tooFew = mosaic is null
                ? matched.Count < drizzleOpts.MinFrameCount ? DrizzleStrategy.ForcedSkipReason(kindName, drizzleOpts.MinFrameCount, matched.Count, leftOutForQuality, leftOutForCloud) : null
                : matched.GroupBy(static light => light.Panel).MinBy(static panel => panel.Count()) is { } fewest && fewest.Count() < drizzleOpts.MinFrameCount
                    ? $"{kindName} requires >= {drizzleOpts.MinFrameCount} matched frames in every panel of a mosaic, and panel {fewest.Key + 1} ({mosaic.Panels[fewest.Key].Name}) has {fewest.Count()}: "
                        + "--drizzle-min-frames lowers the minimum" : null;
            if (tooFew is { } drizzleReason)
            {
                logger.LogWarning("  [skip] {Reason}", drizzleReason);
                try { Directory.Delete(stagingDir, recursive: true); } catch { /* hygiene */ }
                return new GroupResult(slug, lightList.Count, matched.Count, Result: null, MasterFitsPath: null,
                    PreviewPngPath: null, Elapsed: groupSw.Elapsed,
                    SkipReason: drizzleReason,
                    Stages: timings.Snapshot());
            }
        }

        // Compute the union bounding box of all matched frames' source
        // footprints in reference space + per-frame canvas-space AABBs +
        // intersection rectangle for stretch stats.
        var transforms = matched.ConvertAll(m => m.Transform);

        // The session-derived map joins the dark-derived one as a UNION when it can be built
        // (enough frames, the transforms prove real dither/drift, flagged fraction sane): the two
        // flag nearly DISJOINT real populations (see BadPixelAccumulator.UnionInto), so preferring
        // either alone discards a measured good. BuildMask refuses with a logged reason otherwise
        // and the dark mask stands alone.
        var shownBy = new Dictionary<int, BitMatrix[]>();
        if (badPixelAccumulators is { } builtAccumulators && nightOf is { } frameNights)
        {
            foreach (var (night, accumulator) in builtAccumulators.OrderBy(static kv => kv.Key))
            {
                var nightTransforms = matched.Where(m => frameNights.TryGetValue(m.Light, out var n) && n == night).Select(static m => m.Transform).ToList();
                var context = builtAccumulators.Count > 1 ? $"night {night + 1} of {builtAccumulators.Count}" : null;
                if (accumulator.BuildMask(nightTransforms, logger, context) is { } nightMask)
                {
                    shownBy[night] = nightMask;
                }
            }
        }

        // The photosites that say nothing true of the sky in the lights given: those that the nights they were taken in showed, and those that their masters know.
        BitMatrix[]? BadPixelsOf(List<MatchedLight> lights)
        {
            var (width, height) = (referenceRaw.Width, referenceRaw.Height);
            var nights = lights.Select(light => nightOf is not null && nightOf.TryGetValue(light.Light, out var night) ? night : -1).ToHashSet();
            var shown = UnionOf([.. shownBy.Where(each => nights.Contains(each.Key)).OrderBy(static each => each.Key).Select(static each => each.Value)], width, height);
            LightCalibration[] masters = [.. calibration.All.Where(each => each.KnownBad is { Length: > 0 } && lights.Exists(light => ReferenceEquals(calibration.OfLight(light.Light), each)))];
            if (shown is null)
            {
                return UnionOf([.. masters.Select(static each => each.KnownBad).OfType<BitMatrix[]>()], width, height);
            }
            if (UnionOf([.. masters.Where(each => each.Size == (width, height)).Select(static each => each.KnownBad).OfType<BitMatrix[]>()], width, height) is not { } known)
            {
                return shown;
            }
            var (shared, regOnly, darkOnly) = BadPixelAccumulator.Overlap(shown[0], known[0], width, height);
            logger.LogInformation(
                "  bad-pixel masks: {Shared} px shared, {RegOnly} registration-only, {DarkOnly} dark-only; masking their union",
                shared, regOnly, darkOnly);
            return UnionOf([shown, known], width, height);
        }
        var badPixelMask = BadPixelsOf(matched);

        // The reading that waited for the pick, now that a layer debayers. Each light is loaded and calibrated once more as the measure pass did it, the ones left out since
        // among them (how much larger a colour is drawn is said by them all), so that it is that pass's reading to the bit. A second look at every light is the price of a
        // wrong guess, and why the reading waits only where a drizzle was likely.
        async Task ReadWhatWaitedAsync(IntegrationStrategyKind picked, CancellationToken token)
        {
            if (demosaicedShifts is null || waiting.Count == 0)
            {
                return;
            }
            logger.LogInformation("  colour alignment: {Kind} demosaics the lights, so what that leaves of their colours' offsets is read now, on {Count} lights",
                picked, waiting.Count);
            var start = StageTimings.Start();
            var pixels = 0L;
            await foreach (var (light, read, samples) in SideBySide.SelectAsync(waiting, lightsAtOnce, async (owed, stop) =>
            {
                var raw = await owed.Light.LoadFullAsync(stop);
                var size = (long)raw.Width * raw.Height;
                return (owed.Light, Read: await ReadDemosaicedAsync(owed.Light, measuringCalibration.For(owed.Light).Apply(raw), owed.Stars, owed.Recorded, stop), Samples: size);
            }, token))
            {
                pixels += samples;
                TakeDemosaiced(light, read);
                progress?.Report(new StackingProgress(StackingPhase.Registering, slug, matched.Count, lightList.Count)
                {
                    Item = $"{Path.GetFileName(light.Path)}: colours read as the demosaic leaves them",
                });
            }
            timings.Record(StageNames.Measure, start, waiting.Count, pixels);
            waiting.Clear();
            var left = SettleDemosaiced(demosaicedShifts);
            SayWhereDemosaicedWasRead();
            if (left != Vector3.Zero)
            {
                ColourAlignmentReport.LogDemosaiced(logger, left, demosaicedReadingOf.Values.First(static r => r.IsMeasured).Middle.Length());
            }
        }

        // One layer's worth of integrate-and-write. A comet run emits TWO masters, and they are
        // combinable only if they agree on the reference frame, the canvas origin, the debayer, the
        // rejector and the frame set -- so both come from this one function, differing only in the
        // four arguments. Two separate runs can differ in every one of those, which is why this is
        // not simply "run the tool twice".
        string? layerSkipReason = null;
        var notEnhanced = new List<NotEnhancedMaster>();
        async Task<(string MasterPath, MasterWriteResult Post, long MaskedPixels,
                    IntegrationResult Integration, Matrix3x2 CanvasShift,
                    PixelRect ReachedRect, IntegrationStrategyKind Strategy)?> IntegrateLayerAsync(
            IReadOnlyList<Matrix3x2> layerTransforms,
            CometMask? layerMask,
            CometModel? layerModel,
            bool useStarless,
            string layerSuffix,
            AlignmentProvenance layerAlignment,
            CancellationToken token)
            => await CombineToWriteAsync(layerTransforms, layerMask, layerModel, useStarless, token) is { } combined
                ? await WriteLayerAsync(combined, layerSuffix, layerAlignment, solution: null) : null;

        // A comet's picture is composed from its layers in the units they were combined in. Any other master goes on in the scale it is written in, so that it lies in memory once and not twice: a method
        // of its own, so that the stack as it was combined ends with it.
        async Task<CombinedLayer?> CombineToWriteAsync(IReadOnlyList<Matrix3x2> layerTransforms, CometMask? layerMask, CometModel? layerModel, bool useStarless, CancellationToken token)
            => await CombineLayerAsync(matched, layerTransforms, bent: null, layerMask, layerModel, useStarless, token) is { } combined
                ? cometRate is null ? combined with { Result = MasterPostProcessor.OnUnitScale(combined.Result, logger) } : combined
                : null;

        // The first half: the lights of a layer combined, with nothing written yet. A mosaic does it for each of its panels, whose lights lie bent on its canvas, in a window of that canvas.
        async Task<CombinedLayer?> CombineLayerAsync(
            List<MatchedLight> lights,
            IReadOnlyList<Matrix3x2> layerTransforms,
            BentLights? bent,
            CometMask? layerMask,
            CometModel? layerModel,
            bool useStarless,
            CancellationToken token)
        {
            // Which plate this layer consumes, and therefore which calibrator. The starless plates
            // were calibrated before star removal, so calibrating them again would subtract bias and
            // dark twice and divide by the flat twice; the originals still need the real thing. With
            // no --remove-stars the two are the same object and this is a no-op distinction.
            var layerCalibration = useStarless ? integrationCalibration : calibration;
            // Of a mosaic only the nights and the masters of the lights that are combined here count, or a dozen nights would take their photosites from each of them.
            var layerBadPixels = bent is null ? badPixelMask : BadPixelsOf(lights);
            var (canvasShift, outOriginX, outOriginY, outWidth, outHeight) = bent is { Window: var window }
                ? (Matrix3x2.Identity, window.X, window.Y, window.Width, window.Height)
                : CanvasGeometry.ComputeUnionCanvas(layerTransforms, referenceRaw.Width, referenceRaw.Height);
            logger.LogInformation("  [canvas] union bbox = {W}x{H} (origin {X},{Y} {In})",
                outWidth, outHeight, outOriginX, outOriginY, bent is null ? "in ref space" : "on the mosaic's canvas");

            // What brings each light to the contrast of the others where the layer is drizzled. A plate without stars has its light's: it is that light, with its stars taken out.
            var contrasts = ContrastsOf(lights, brightness, starlight);

            // One preparation for BOTH producers: load, calibrate for this layer, and take the body
            // out of the raw CFA frame (subtract it, or blank it) before anything debayers or warps.
            // Doing it on the raw mosaic is what lets one implementation serve both integration
            // paths: the standard path warps afterwards, the drizzle path forward-projects the same
            // CFA samples, and both skip a NaN without depositing weight, so coverage needs nothing
            // added to either. This was two copies of the same block once, and a fix to one of them
            // was a fix to half the strategies.
            var bodyOnGrid = cometFit is { } gridFit ? CometCompose.BodyOnGrid(gridFit, reference.Meta) : default;
            // What of each frame went for the body, in the frame's own place: a strategy prepares several at once, and each frame once a pass.
            var bodyPixels = new int[lights.Count];
            var bodyAmplitudes = new float[]?[lights.Count];
            // What each frame said of itself in the first pass, for the second: a plate without stars is not the light that was measured, and says it anew.
            var saidHere = new LightSays?[lights.Count];
            // Its planes are the pool's: both takers below give the frame on to a strategy that releases it once it has read it.
            async Task<(Image Calibrated, Matrix3x2 TransformOrig)> PrepareFrameAsync(int fi, CancellationToken token)
            {
                var lightInfo = useStarless && lights[fi].Starless is { } sl ? sl : lights[fi].Light;
                var transformOrig = layerTransforms[fi];
                token.ThrowIfCancellationRequested();
                var lightRaw = await lightInfo.LoadFullAsync(pooled: true, token);
                // integrationCalibration, NOT calibration: under --remove-stars these frames are the
                // starless plates, already calibrated before star removal. Calibrating again would
                // subtract bias and dark twice and divide by the flat twice, silently.
                var calibrated = layerCalibration.For(lights[fi].Light).Apply(lightRaw, out LightSays says, saidHere[fi] ?? said.GetValueOrDefault(lightInfo.Path));
                saidHere[fi] = says;
                // Subtracting the body beats excluding it and takes precedence. The mask throws away
                // every frame the comet is anywhere near, which is affordable only when the body moves
                // much further than its coma is wide -- 10P moves 45 px in 3.5 h and masking it is
                // arithmetically impossible. See CometModel.
                // The body's light is centred on the frame's MID-exposure, so that is the instant its
                // position is evaluated at; the compose itself is indifferent (see CometCompose).
                var midExposure = lightInfo.Meta.ExposureStartTime + lightInfo.Meta.ExposureDuration / 2;
                if (layerModel is { } model && cometRate is { } modelRate && cometFit is not null)
                {
                    // source -> the COMET-ALIGNED reference grid, the one basis where the body does
                    // not move, so the model needs no per-frame position of its own.
                    var toCometGrid = CometCompose.ToCometGrid(
                        transformOrig, modelRate, CometCompose.DriftHours(lightInfo.Meta, reference.Meta));
                    var cfa = calibrated.ImageMeta.SensorType.GetBayerPatternMatrix(
                        calibrated.ImageMeta.BayerOffsetX, calibrated.ImageMeta.BayerOffsetY);
                    // One amplitude PER CHANNEL: the comet layer normalised each channel to its own
                    // sky, so the model's channels are in different units and a pooled amplitude
                    // paints a colour cast along the track (SWAN: red -0.84 sigma, blue +0.36).
                    var amplitudes = new float[model.ChannelCount];
                    if (model.FitScales(calibrated, toCometGrid, bodyOnGrid, cfa, amplitudes))
                    {
                        // The nucleus takes its own amplitude: it is as sharp as this frame's seeing
                        // and the coma's amplitude does not know that. A no-op without a spliced core.
                        var coreAmplitudes = new float[model.ChannelCount];
                        model.FitCoreScales(calibrated, toCometGrid, bodyOnGrid, cfa, amplitudes, coreAmplitudes);
                        bodyPixels[fi] = model.SubtractFrom(calibrated, toCometGrid, bodyOnGrid, cfa, amplitudes, coreAmplitudes);
                        bodyAmplitudes[fi] = amplitudes;
                    }
                }
                else if (layerMask is { } cometMask)
                {
                    // source -> REFERENCE, never source -> canvas. The canvas shift differs per layer
                    // (each layer's union bounding box comes from its own transforms), and the mask
                    // must not depend on which layer is being built.
                    var srcToRef = transformOrig;
                    if (cometMask.SourcePositionAt(srcToRef, midExposure) is { } centre)
                    {
                        bodyPixels[fi] = CometMask.Punch(calibrated, centre, cometMask.SourceRadius(srcToRef));
                    }
                }
                // Skipped under --remove-stars: integrationCalibration is a no-op there and these
                // frames are the starless plates, which are already on disk.
                if (!options.RemoveStarsPerFrame)
                {
                    intermediates?.SaveCalibrated(calibrated, lightInfo.Path);
                }
                return (calibrated, transformOrig);
            }

            // Loads a matched frame and warps it into the BB canvas -- the ONE place this group's
            // pixels are read after the measure pass. Loads
            // per frame, deliberately uncached: the register phase no longer reads pixels, so the load
            // that used to fill the pipeline-level cache is gone and per-frame totals are unchanged;
            // a strategy of several passes keeps what it needs itself, or asks for a frame again. Several are asked for at once.
            async Task<Image> WarpedFrameAsync(int fi, CancellationToken token)
            {
                var (calibrated, transformOrig) = await PrepareFrameAsync(fi, token);
                // The shared debayer + warp step (FrameRegistration.AdoptOntoCanvasAsync) -- the same
                // few lines the dataset registrar runs, so the two paths cannot drift here.
                return await FrameRegistration.AdoptOntoCanvasAsync(
                    calibrated, bent?.Places[fi] ?? LightPatches.InOnePiece(calibrated.Width, calibrated.Height, transformOrig * canvasShift),
                    options.StackDebayerAlg, outWidth, outHeight, options.WarpInterpolation, DemosaicedColourShiftsOf(lights[fi].Light.Path), layerBadPixels, token);
            }

            // Drizzle producer: the calibrated 1-channel raw CFA frame +
            // composed source->canvas affine. NO debayer, NO warp -- DrizzleStrategy
            // forward-projects each Bayer sample onto the output grid itself.
            // Only handed over when the BayerDrizzle strategy is chosen; the strategy
            // asks for several at once, releases each once it is added up, and never asks for a warped one.
            async Task<RawBayerFrame> RawBayerFrameAsync(int fi, CancellationToken token)
            {
                var (calibrated, transformOrig) = await PrepareFrameAsync(fi, token);
                return new RawBayerFrame(calibrated, transformOrig * canvasShift, ColourShiftsOf(lights[fi].Light.Path)) { Bent = bent?.Places[fi], Contrast = contrasts[fi] };
            }

            // Snapshot host + pick strategy.
            var probe = ProbeOf(lights.Count, referenceRaw.Width, referenceRaw.Height, outWidth, outHeight, FeedOf(bent is null ? transforms : layerTransforms));
            IEnumerable<IIntegrationStrategy>? pool = StrategyPool(options, drizzleMinFrames);
            // A masked layer needs a strategy that (a) consumes the producers above and (b) normalises
            // per frame. Two kinds still fail (a); BayerDrizzle no longer fails (b) (see below) but
            // stays excluded here regardless -- the filter is deliberately conservative pending its
            // own re-run of the "Result, same strategy on both sides" measurement further down this
            // file, not evidence that a normalised BayerDrizzle is unsafe for a masked layer:
            //
            //   TilePipelined, TilePipelinedDrizzle -- bypass the producers entirely, re-loading,
            //   calibrating and warping each raw light themselves per tile from RawLightSources. The
            //   mask is simply never applied and the comet integrates straight back into the layer
            //   built to exclude it.
            //
            //   BayerDrizzle, TilePipelinedDrizzle -- both now normalise each frame's sky level before
            //   deposit (the same per-frame mechanism Normalizer/Integrator apply everywhere else; see
            //   DrizzleStrategy.RunAsync). The premise this exclusion used to state here -- "every
            //   interior pixel averages the same frames, so a session-long sky trend is one constant
            //   across the whole master" -- was never true even WITHOUT a mask: drizzle's forward-
            //   project deposit spreads weight UNEVENLY across the 2x2 CFA phases under sub-pixel
            //   dither (measured 13-30% per-frame variance), so a session-long sky trend baked a fixed
            //   phase-locked colour bias into every BayerDrizzle/TilePipelinedDrizzle master, masked or
            //   not (see docs/architecture/stacking-render-pipeline.md and
            //   DrizzlePerFrameNormalizationTests). Normalising each frame before deposit fixes that
            //   root cause directly, independent of masking.
            //
            // Measured on C/2025 R2, whose sky rose 504 ADU (1.6%) monotonically as the field set. The
            // masked drizzle layer removed a clean coma profile across the track (2.89 sigma at the
            // centreline, zero by 70 px) while along the track the removal ran +4.50 sigma at the
            // late-session end and -1.08 sigma at the early-session end -- negative meaning the mask
            // made the layer BRIGHTER there. A comet residual cannot do that; it sweeps every track
            // position equally and must be flat. That measurement predates the normalisation fix and
            // has not been re-run against a normalised BayerDrizzle.
            //
            // The same rule holds for a star layer the comet's MODEL is subtracted from, and the mask's filter
            // used to be the only one (it read `layerMask is not null && layerModel is null`): from 2026-08-26 a
            // modelled star layer could pick TilePipelined, which never runs the subtraction, and on 10P on
            // 2026-11-25 a host short of memory did, logged "the model subtraction touched NO pixels in any
            // frame" and wrote no composite. And a comet layer stacked from per-frame starless plates must not
            // be drizzled: drizzle clips each sample once, against its cell's mean and spread from one
            // statistics pass, which the residue trail of a bright star (a few frames of many) inflates, where
            // the debayered strategies clip iteratively. On 10P the drizzled starless layer kept that residue at
            // -14.8 sigma along the track (chroma, 2.23% of the coma beyond 3) against -4.0 (0.31%) for a
            // sigma-clipped one, and it came back as the coloured ring round the coma in the composite.
            var preferredStrategy = options.ForcedStrategy;
            // useStarless only says "the starless plate where there is one": every primary layer passes it, a sidereal
            // stack's too, so the plates exist only under RemoveStarsPerFrame. Only a comet-aligned grid is a comet layer:
            // a sidereal stack with --remove-stars keeps every strategy (no drift, so no trail residue on the grid).
            var starless = useStarless && options.RemoveStarsPerFrame && cometRate is not null;
            var cannot = bent is null ? CometLayerExclusions(masked: layerMask is not null, modelled: layerModel is not null, starless) : MosaicExclusions;
            if (cannot is { Count: > 0 } excluded)
            {
                pool = (pool ?? IntegrationStrategySelector.DefaultStrategies())
                    .Where(s => !excluded.ContainsKey(s.Kind) && (bent is null || DrizzleStrategy.Is(s.Kind) == bent.Drizzled))
                    .ToArray();
                if (preferredStrategy is { } forced && excluded.TryGetValue(forced, out var why))
                {
                    logger.LogWarning(
                        "  {What} --strategy {Kind} cannot build this layer correctly ({Why}); letting the selector pick for this layer",
                        bent is null ? "[comet]" : "[mosaic]", preferredStrategy, why);
                    preferredStrategy = null;
                }
            }
            // A workbench step (NominalProbe) chooses against a fixed nominal host, so one key holds one master on every
            // computer; this computer's own probe then only has to fit the one chosen, and refuses in words where it cannot.
            var selection = IntegrationStrategySelector.PickForHost(
                probe, options.NominalProbe, lights.Count, preferredStrategy, pool);
            logger.LogInformation("  [strategy] picked {Kind} -- {Notes}", selection.Chosen.Kind, selection.Notes);
            if (selection.Chosen.Kind == preferredStrategy && DrizzleStrategy.Is(selection.Chosen.Kind) && DrizzleStrategy.FeedReason(selection.Chosen.Kind, probe) is { } poorlyFed)
            {
                logger.LogWarning("  [drizzle] asked for, so it runs, but {Reason}", poorlyFed);
            }
            else if (preferredStrategy is null && cannot is not { Count: > 0 } && !DrizzleStrategy.Is(selection.Chosen.Kind) && DrizzleStrategy.FeedReason(IntegrationStrategyKind.BayerDrizzle, probe) is { } whyNot)
            {
                logger.LogInformation("  [drizzle] not used: {Reason}. Every light is demosaiced by itself ({Demosaic})", whyNot, options.StackDebayerAlg.DisplayName);
            }
            if (!covered.IsEmpty && DrizzleStrategy.Is(selection.Chosen.Kind))
            {
                layerCalibration = layerCalibration.WithoutDataAt(SensorDroplets.ForADrizzle(covered, logger));
            }
            if (selection.Chosen.Kind == IntegrationStrategyKind.TilePipelined)
            {
                RefuseTilePipelinedWhereItCannotStack(key.CalibrationKey.SensorType);
            }
            if (!DrizzleStrategy.Is(selection.Chosen.Kind))
            {
                await ReadWhatWaitedAsync(selection.Chosen.Kind, token);
            }

            // A colour plane shifted onto green lands up to its shift outside the quad the transform alone draws, and a
            // footprint-staged strategy writes nothing beyond a footprint: widen every one by the longest shift of the group.
            // After the pick, for the demosaiced planes' shifts can have waited for it.
            var footprintMargin = 0;
            for (var fi = 0; fi < lights.Count; fi++)
            {
                footprintMargin = Math.Max(footprintMargin,
                    Math.Max(ColourShiftsOf(lights[fi].Light.Path).HaloPx, DemosaicedColourShiftsOf(lights[fi].Light.Path).HaloPx));
            }
            if (bent is not null)
            {
                // Each light as if it were not bent, and as much more round it as it is.
                footprintMargin += (int)MathF.Ceiling(bent.Places.Max(static place => place.Bend));
            }
            var (frameFootprints, statsRect, reachedRect) = CanvasGeometry.ComputeFootprintsAndStatsRect(
                layerTransforms, canvasShift, referenceRaw.Width, referenceRaw.Height, outWidth, outHeight, footprintMargin);

            logger.LogInformation("  [sink] {Sink} (canvas {GB:F2} GB)", selection.Sink, probe.CanvasBytes / 1e9);
            var sinkFactory = SinkFactories.Create(selection.Sink, stagingDir);

            var rejector = BuildRejector(lights.Count, options.RejectLowSigma, options.RejectHighSigma);
            // Log the thresholds, not just the kind: an A/B over the sigma pair is otherwise
            // indistinguishable in the log from an A/B over anything else in the run.
            logger.LogInformation("  rejector: {Rejector}{Sigmas}",
                rejector?.GetType().Name ?? "<none>",
                rejector switch
                {
                    SigmaClipRejector s => $" (low {s.LowSigma}, high {s.HighSigma})",
                    WinsorizedSigmaClipRejector w => $" (low {w.LowSigma}, high {w.HighSigma})",
                    LinearFitClipRejector l => $" (low {l.LowSigma}, high {l.HighSigma})",
                    _ => "",
                });

            var rawSources = new List<RawLightSource>(lights.Count);
            for (var fi = 0; fi < lights.Count; fi++)
            {
                rawSources.Add(new RawLightSource(
                    Path: (useStarless && lights[fi].Starless is { } sl ? sl : lights[fi].Light).Path,
                TransformToCanvas: layerTransforms[fi] * canvasShift,
                // Keyed by the ORIGINAL light even for a starless plate: the plate is that frame, calibrated and with its stars
                // taken out, and its colours still sit where the lens put them.
                ColourShifts: ColourShiftsOf(lights[fi].Light.Path),
                DemosaicedColourShifts: DemosaicedColourShiftsOf(lights[fi].Light.Path))
                { Bent = bent?.Places[fi], Contrast = contrasts[fi] });
            }

            // Forward strategy progress into the StackingProgress channel.
            var integrationProgress = IntegrationTicks(progress, slug);

            // Drizzle dispatch: BayerDrizzle (streaming, full-canvas accumulator)
            // and TilePipelinedDrizzle (strip-pipelined accumulator) both run
            // the drizzle algorithm and need DrizzleOptions + the bad-pixel
            // mask. They differ in producer plumbing: streaming uses
            // RawBayerFrameAt (each frame loaded once a pass), tile-pipelined uses
            // RawLightSources (multi-pass per strip from cached calibrated
            // bayer). The bool `isDrizzle` gates BOTH; the producer pick
            // happens inside that branch.
            var isStreamingDrizzle = selection.Chosen.Kind == IntegrationStrategyKind.BayerDrizzle;
            var isTiledDrizzle = selection.Chosen.Kind == IntegrationStrategyKind.TilePipelinedDrizzle;
            var isDrizzle = isStreamingDrizzle || isTiledDrizzle;
            if (isDrizzle)
            {
                SayContrasts(lights, contrasts, brightness, starlight, fromManifest: manifestByDigest is not null);
            }
            var job = new IntegrationJob(
                WarpedFrameAt: WarpedFrameAsync,
                ExpectedFrameCount: lights.Count,
                Options: new IntegrationOptions(Rejector: rejector),
                StagingDir: stagingDir,
                StatsRect: statsRect,
                FrameFootprints: frameFootprints,
                RawLightSources: rawSources,
                // Read by the tile strategies alone, which calibrate a light themselves and take no part in a mosaic: its lights are the only ones with more than one set of masters.
                Calibrator: layerCalibration.For(reference),
                DebayerAlgorithm: options.StackDebayerAlg,
                WarpInterpolation: options.WarpInterpolation,
                CanvasWidth: outWidth,
                CanvasHeight: outHeight,
                Progress: integrationProgress,
                MasterSinkFactory: sinkFactory,
                Intermediates: intermediates,
                RawBayerFrameAt: isStreamingDrizzle ? RawBayerFrameAsync : null,
                DrizzleOptions: isDrizzle ? (options.DrizzleOptions ?? new DrizzleOptions()) : null,
                // Handed over whoever integrates, as the dataset path already does. A drizzle leaves
                // its photosites out of the deposit and TilePipelined repairs them before its
                // demosaic; the other strategies' frames were repaired by their producer (#453). The
                // mask is also PROVENANCE, written beside the master, and gating provenance on which
                // strategy happened to run is how a fact about the sensor goes missing.
                BadPixelMask: layerBadPixels,
                Logger: logger)
            {
                Card = isStreamingDrizzle ? CardForADrizzle() : null,
                CardOnly = options.Device.Kind == ComputeDeviceKind.Card,
            };
            if (options.Device.Kind == ComputeDeviceKind.Card && !isStreamingDrizzle)
            {
                logger.LogWarning("  [strategy] {Kind} computes on the processor alone, so nothing of this stack is done on {Device}", selection.Chosen.Kind, options.Device);
            }

            // index i in Integrator's frame list is lights[i] here, so a normalized dump can be
            // named after its light rather than numbered.
            intermediates?.SetFrameOrder([.. lights.Select(static m => m.Light.Path)]);

            var integrateStart = StageTimings.Start();
            IntegrationResult intResult;
            try
            {
                // The planes of the frames that a drizzle has under way, which the pool has no room for otherwise.
                using var kept = isStreamingDrizzle ? Array2DPool<float>.Hold(LightsAtOnce(calKey.Width, calKey.Height, Environment.ProcessorCount, MemoryBudget.Current.FreeBytes) * 2, calKey.Height, calKey.Width) : null;
                intResult = await selection.Chosen.RunAsync(job, ct);
            }
            catch (NotImplementedException ex)
            {
                logger.LogWarning("  [strategy] {Kind} threw NotImplementedException: {Msg}", selection.Chosen.Kind, ex.Message);
                try { Directory.Delete(stagingDir, recursive: true); } catch { /* hygiene */ }
                layerSkipReason = $"strategy {selection.Chosen.Kind} not implemented";
                return null;
            }
            // A droplet whose sky no other light shows leaves a hole, and only a drizzle writes one that whoever shows the stack fills.
            if (!covered.IsEmpty && CoveragePlane.MarkWhereNoLightReached(intResult, intResult.Master.AbsentPixels()) is > 0 and var holes)
            {
                logger.LogInformation("  [dew] {Pixels} pixels inside the stack have no data in one colour or more, under a drop or for any other reason, and whoever shows or enhances it fills them from those round them", holes);
            }
            // Same canvas-pixel accounting as the registrar's integrate stage. Warp has no stage of its
            // own on this path, deliberately: the strategies stream the warp inside their own pass (the
            // producer yields warped frames), so its cost is inseparable from integration here, whereas
            // the registrar warps eagerly to scratch FITS and legitimately times it apart.
            timings.Record(StageNames.Integrate, integrateStart, lights.Count, (long)lights.Count * outWidth * outHeight);
            // Which spots were at the ADC ceiling in the subs (#1991), judged on the RAW photosites of the original
            // lights (a starless plate is unit-referred and has no ceiling), noted as each was measured, and carried through
            // the same transforms the strategy used. Colour sensors only: the count exists for SPCC's clip gate.
            if (key.CalibrationKey.SensorType == SensorType.RGGB)
            {
                var saturationSources = new List<RawLightSource>(lights.Count);
                for (var fi = 0; fi < lights.Count; fi++)
                {
                    saturationSources.Add(new RawLightSource(lights[fi].Light.Path, layerTransforms[fi] * canvasShift) { Bent = bent?.Places[fi] });
                }
                var atOnce = LightsAtOnce(referenceRaw.Width, referenceRaw.Height, Environment.ProcessorCount, MemoryBudget.Current.FreeBytes);
                if (await SaturationCounter.CountAsync(saturationSources, clipped, outWidth, outHeight, atOnce, logger, ct) is { } saturationCount)
                {
                    intResult = intResult with { Saturation = saturationCount };
                }
            }
            logger.LogInformation("  integrated in {ElapsedMs} ms (frames={Frames}, rejections={Rej}, rate={Rate:P2})",
                (long)Stopwatch.GetElapsedTime(integrateStart).TotalMilliseconds, intResult.FrameCount, intResult.TotalRejections, intResult.MeanRejectionRate);
            if (intResult.DrizzleTotalDeposits > 0)
            {
                logger.LogInformation("  drizzle clip rejected {Rejected} of {Total} deposits ({Fraction:P3})",
                    intResult.DrizzleRejectedDeposits, intResult.DrizzleTotalDeposits,
                    (double)intResult.DrizzleRejectedDeposits / intResult.DrizzleTotalDeposits);
            }
            hostTracker.Log(logger, $"integrate/{slug}");
            StackCombined?.Invoke(intResult);
            return new CombinedLayer(intResult, selection.Chosen.Kind, canvasShift, new PixelRect(outOriginX, outOriginY, outWidth, outHeight), reachedRect,
                bodyPixels.Sum(static px => (long)px), [.. bodyAmplitudes.OfType<float[]>()]);
        }

        // The second half. A mosaic's canvas has its plate solution already, and is not cropped to what every light reached, which is nothing.
        async Task<(string MasterPath, MasterWriteResult Post, long MaskedPixels,
                    IntegrationResult Integration, Matrix3x2 CanvasShift,
                    PixelRect ReachedRect, IntegrationStrategyKind Strategy)?> WriteLayerAsync(
            CombinedLayer layer, string layerSuffix, AlignmentProvenance layerAlignment, WCS? solution)
        {
            var (intResult, strategyKind, canvasShift, canvas, reachedRect, blanked, fitted) = layer;
            // 3c. Plate-solve the master + write FITS (+ autocrop). No
            // SPCC / bg-neut / PNG render: those are display-side, handled
            // by the caller against the emitted master.
            progress?.Report(new StackingProgress(StackingPhase.PostProcessing, slug, 0, 0));
            // Drizzle masters land under master_<slug>_drizzle.fits so a user
            // A/B-ing drizzle vs the default on the same dataset doesn't
            // silently overwrite. Other strategies share the canonical
            // master_<slug>.fits name -- their differences (memory layout,
            // staging, rejection kernel) are invisible in the output FITS
            // data itself, so a strategy-per-filename split would just add
            // noise. The strategy IS recorded in the SWCREATE+STRATEGY
            // headers regardless of strategy, so provenance stays queryable.
            // Both drizzle variants emit byte-equivalent output (same kernel,
            // same final divide), so they share the _drizzle infix. Other
            // strategies share the canonical master_<slug>.fits name -- their
            // differences in memory layout / staging / rejection kernel are
            // invisible in the output FITS bytes.
            var strategySuffix = strategyKind is IntegrationStrategyKind.BayerDrizzle
                or IntegrationStrategyKind.TilePipelinedDrizzle
                ? "_drizzle"
                : "";
            var masterPath = Path.Combine(outputDir, $"master_{slug}{layerSuffix}{strategySuffix}.fits");
            var refImageDim = referenceRaw.GetImageDim();
            // The catalogue solves the master only where the run asks for that: a comet run may hold one for its
            // reference frame alone (StackingOptions.SolveMaster).
            var postProcessor = new MasterPostProcessor(logger, options.SolveMaster ? catalogDb : null, options.Enhance ? sharpenPipeline : null, enhanceProgress)
            {
                Colours = options.Colours,
                White = options.White,
            };
            var postStart = StageTimings.Start();
            var postResult = await postProcessor.WriteMasterAsync(
                intResult, masterPath, searchHint, refImageDim, referenceRaw.ImageMeta, reachedRect, strategyKind,
                enhance: options.Enhance, enhanceBlend: options.EnhanceBlend, splitPlates: options.SplitPlates,
                enhanceOptions: options.EnhanceOptions ?? Enhancement.EnhanceOptions.Default,
                outputs: options.RenderOutputs, previewBoost: options.PreviewBoost,
                ultraHdrPeakNits: options.UltraHdrPeakNits,
                inheritedWhiteBalance: options.InheritedWhiteBalance,
                // Stamped on every master, sidereal included: absence would otherwise mean either
                // "star-aligned" or "written before the card existed". The canvas origin rides along
                // so two masters from this reference can be overlaid without this run's log.
                alignment: layerAlignment with
                {
                    // A mosaic's canvas lies on the sky and not on the reference's pixels.
                    CanvasOriginX = layerAlignment.IsMosaic ? null : canvas.X,
                    CanvasOriginY = layerAlignment.IsMosaic ? null : canvas.Y,
                    ReferenceFrame = Path.GetFileName(reference.Path),
                },
                badPixelMask: badPixelMask,
                solution: solution,
                ct: ct);
            timings.Record(StageNames.Post, postStart, 1, (long)canvas.Width * canvas.Height);
            if (postResult.EnhanceFailure is { } why)
            {
                notEnhanced.Add(new NotEnhancedMaster(masterPath, why));
            }
            if (intResult.TotalRejections > 0)
            {
                logger.LogInformation("  wrote {Path}",
                    IntegrationFitsWriter.CompressedPathFor(IntegrationFitsWriter.RejectionPathFor(masterPath)));
            }

            if (fitted.Length > 0)
            {
                logger.LogInformation(
                    "  [comet] model subtracted from {N}/{Total} frames, mean amplitude per channel {Scales}",
                    fitted.Length, matched.Count,
                    string.Join("/", Enumerable.Range(0, fitted[0].Length)
                        .Select(c => fitted.Average(of => (double)of[c]).ToString("F1", System.Globalization.CultureInfo.InvariantCulture))));
            }
            return (masterPath, postResult, blanked, intResult, canvasShift, reachedRect, strategyKind);
        }

        // How lights that land so would feed the cells of a drizzle; null for a camera without a colour mosaic, which is never drizzled.
        DrizzleFeed? FeedOf(IReadOnlyList<Matrix3x2> places) => calKey.SensorType == SensorType.RGGB
            ? DrizzleCoverage.Of(places, referenceRaw.Width, referenceRaw.Height, (options.DrizzleOptions ?? new DrizzleOptions()).Pixfrac)
            : null;

        DrizzleFeed? FeedOfPart(IReadOnlyList<LightPatches> places) => FeedOf([.. places.Select(static place => place.Whole)]);

        // Whether a person said what combines a mosaic's lights, and it is something that can.
        bool StatesAMosaicStrategy() => options.ForcedStrategy is { } stated && !MosaicExclusions.ContainsKey(stated);

        // Whether a mosaic is drizzled: all of its panels or none. It is one picture, and what comes after reads one grain and one shape of star off the whole of it.
        bool DrizzleAllPanels(MosaicPlan plan, IReadOnlyList<MosaicPart> panels)
        {
            if (StatesAMosaicStrategy())
            {
                return options.StatesADrizzle;
            }
            var pool = (StrategyPool(options, drizzleMinFrames) ?? IntegrationStrategySelector.DefaultStrategies()).Where(static s => !MosaicExclusions.ContainsKey(s.Kind)).ToArray();
            var (drizzled, whyNot) = (0, "");
            foreach (var (number, _, lights, places, window) in panels)
            {
                var probe = ProbeOf(lights.Count, referenceRaw.Width, referenceRaw.Height, window.Width, window.Height, FeedOfPart(places));
                if (!IntegrationStrategySelector.TryPick(options.NominalProbe ? probe.ToNominalHost() : probe, out var pick, out _, pool: pool))
                {
                    return false;
                }
                if (DrizzleStrategy.Is(pick.Chosen.Kind))
                {
                    drizzled++;
                }
                else if (whyNot.Length == 0)
                {
                    var rationale = pick.Considered.FirstOrDefault(static each => DrizzleStrategy.Is(each.Strategy.Kind)) is { Fit: { CanRun: false } fit } ? fit.Rationale : $"{pick.Chosen.Kind} suits it better";
                    whyNot = $"panel {number + 1} ({plan.Panels[number].Name}) is not: {rationale}";
                }
            }
            if (drizzled > 0 && drizzled < panels.Count)
            {
                logger.LogInformation("  [mosaic] {Count} of {Panels} panels could be drizzled, and {WhyNot}. A mosaic is one picture, so none is", drizzled, panels.Count, whyNot);
            }
            return drizzled == panels.Count;
        }

        // A mosaic: each panel, or each night of it that has the lights for that, combined in its own window of the canvas, and all of them joined into one picture.
        async Task<(string MasterPath, MasterWriteResult Post, long MaskedPixels,
                    IntegrationResult Integration, Matrix3x2 CanvasShift,
                    PixelRect ReachedRect, IntegrationStrategyKind Strategy)?> IntegrateMosaicAsync(MosaicPlan plan, CancellationToken token)
        {
            if (await JoinedAsync(plan, token) is not var (picture, strategy))
            {
                return null;
            }
            var canvas = new PixelRect(0, 0, plan.Width, plan.Height);
            return await WriteLayerAsync(new CombinedLayer(picture, strategy, Matrix3x2.Identity, canvas, canvas, BlankedPixels: 0, []), layerSuffix: "", AlignmentProvenance.Mosaic, plan.Canvas);
        }

        // The panels combined and joined. A method of its own, for their stacks are gigabytes that go with it: what comes after, an enhance above all, needs that memory.
        async Task<(IntegrationResult Picture, IntegrationStrategyKind Strategy)?> JoinedAsync(MosaicPlan plan, CancellationToken token)
        {
            var panels = matched.GroupBy(static light => light.Panel).OrderBy(static panel => panel.Key).Select(panel => PartOf(plan, panel.Key, [.. panel], whose: null)).ToArray();
            var isDrizzled = DrizzleAllPanels(plan, panels);
            // A drizzle that was asked for is not refused for lights that were hardly moved, and one that the stack chose is.
            var parts = PartsThatFit(plan, panels, isDrizzled ? drizzleMinFrames : LeastOfASet, calKey.SensorType == SensorType.Monochrome ? 1 : 3,
                isDrizzled && !StatesAMosaicStrategy() ? part => FeedOfPart(part.Places) is { } feed && DrizzleStrategy.IsPoorlyFed(feed) : null);

            var stacks = new List<(CombinedLayer Layer, MosaicJoin.Panel Panel)>(parts.Length);
            foreach (var part in parts)
            {
                var (lights, places, window) = (part.Lights, part.Places, part.Window);
                logger.LogInformation("  [mosaic] {Part}: {Count} lights, {Width}x{Height} at ({X}, {Y})", part.Name, lights.Count, window.Width, window.Height, window.X, window.Y);
                var bent = new BentLights(window, [.. places.Select(place => place.From(window.X, window.Y))], isDrizzled);
                if (await CombineLayerAsync(lights, [.. bent.Places.Select(static place => place.Whole)], bent, layerMask: null, layerModel: null, useStarless: false, token) is not { } layer)
                {
                    return null;
                }
                stacks.Add((layer, new MosaicJoin.Panel(layer.Result, window.X, window.Y, plan.Panels[part.Panel].Stars)));
            }

            // The middle panel keeps its brightness; where the judges left nothing of it, the part with the most lights does.
            var middle = Array.IndexOf(parts, (parts.Any(part => part.Panel == plan.Middle) ? parts.Where(part => part.Panel == plan.Middle) : parts).MaxBy(static part => part.Lights.Count));
            var joinStart = StageTimings.Start();
            var (picture, fittings) = MosaicJoin.Join([.. stacks.Select(static stack => stack.Panel)], middle, plan.Width, plan.Height, StarRadiusOf(parts.Select(static part => part.Lights)), token);
            timings.Record(StageNames.Integrate, joinStart, 0);
            SayHowTheyWereJoined(parts, fittings);
            if (plan.Name is { } name)
            {
                picture = picture with { Master = picture.Master.WithObjectName(name) };
            }
            StackCombined?.Invoke(picture);
            return (MasterPostProcessor.OnUnitScale(picture, logger), stacks[middle].Layer.Strategy);
        }

        // The finished image of a comet run: the star layer plus the body, added back once. Written
        // through the same post-processor as every other master, so it plate-solves (it has stars),
        // gets its own SPCC (it has stars AND the comet, which neither layer alone offers) and renders
        // the same way. Units: the model is in the COMET layer's pixel units and the star layer is in
        // its own; both are normalised so each channel's sky median sits at the integrator's target,
        // so the ratio of the two skies is the gain between them -- 1.0 when both layers took the same
        // strategy, and the right number when one drizzled (no normalisation, sky at 0.0145) and the
        // other did not. Measured rather than assumed, because the day the two strategies differ is
        // the day an assumed 1.0 adds a comet 34x too faint and nobody notices.
        async Task<string?> WriteCompositeAsync(
            IntegrationResult starLayer, Image cometMaster, CometModel bodyModel, Vector2 bodyOnStarCanvas,
            PixelRect layerReachedRect, IntegrationStrategyKind layerStrategy, AlignmentProvenance cometAlignment,
            CancellationToken token)
        {
            var compositeStart = StageTimings.Start();
            var starMaster = starLayer.Master;
            if (starMaster.ChannelCount != bodyModel.ChannelCount)
            {
                logger.LogWarning(
                    "  [comet] composite skipped: the star layer has {Star} channels and the body model {Model}",
                    starMaster.ChannelCount, bodyModel.ChannelCount);
                return null;
            }
            var gains = new float[starMaster.ChannelCount];
            for (var c = 0; c < gains.Length; c++)
            {
                var starSky = SkyMedian(starMaster, c);
                var cometSky = SkyMedian(cometMaster, c);
                gains[c] = starSky > 0f && cometSky > 0f ? starSky / cometSky : 1f;
            }
            var planes = new float[starMaster.ChannelCount][,];
            for (var c = 0; c < planes.Length; c++)
            {
                planes[c] = starMaster.GetChannelArray(c).Copy();
            }
            var placed = bodyModel.AddTo(planes, bodyOnStarCanvas, gains);
            if (placed == 0)
            {
                // The subtraction touched pixels in every frame, so the model is real; the only way to
                // place none of it is a position off the star canvas, i.e. the wrong basis.
                logger.LogWarning(
                    "  [comet] composite skipped: the body at ({X:F1}, {Y:F1}) lands on no pixel of the {W}x{H} star canvas",
                    bodyOnStarCanvas.X, bodyOnStarCanvas.Y, starMaster.Width, starMaster.Height);
                return null;
            }
            var composite = IntegratedMaster.Composite(starMaster, planes);
            var path = Path.Combine(outputDir, $"master_{slug}_composite.fits");
            var postProcessor = new MasterPostProcessor(logger, options.SolveMaster ? catalogDb : null, options.Enhance ? sharpenPipeline : null, enhanceProgress)
            {
                Colours = options.Colours,
                White = options.White,
            };
            var written = await postProcessor.WriteMasterAsync(
                starLayer with { Master = composite }, path, searchHint, referenceRaw.GetImageDim(), referenceRaw.ImageMeta,
                layerReachedRect, layerStrategy,
                enhance: options.Enhance, enhanceBlend: options.EnhanceBlend, splitPlates: options.SplitPlates,
                enhanceOptions: options.EnhanceOptions ?? Enhancement.EnhanceOptions.Default,
                outputs: options.RenderOutputs, previewBoost: options.PreviewBoost,
                ultraHdrPeakNits: options.UltraHdrPeakNits,
                inheritedWhiteBalance: options.InheritedWhiteBalance,
                // Says what this is: registered on the stars, with the body composited in. The drift
                // and its source travel with it so the placement is reproducible from the header.
                alignment: new AlignmentProvenance("Composite", cometAlignment.TargetBody, cometAlignment.DriftPxPerHour, cometAlignment.RateSource),
                badPixelMask: badPixelMask,
                ct: token);
            timings.Record(StageNames.Post, compositeStart, 1, (long)starMaster.Width * starMaster.Height);
            if (written.EnhanceFailure is { } why)
            {
                notEnhanced.Add(new NotEnhancedMaster(path, why));
            }
            logger.LogInformation(
                "  [comet] composite wrote {Path}: body placed at ({X:F2}, {Y:F2}) on the star canvas over {Px:N0} px, "
                    + "reach {Reach:F0} px, comet->star gain {Gains}, in {ElapsedMs} ms",
                path, bodyOnStarCanvas.X, bodyOnStarCanvas.Y, placed, bodyModel.ReachPx,
                string.Join("/", Array.ConvertAll(gains, g => g.ToString("F4", System.Globalization.CultureInfo.InvariantCulture))),
                (long)Stopwatch.GetElapsedTime(compositeStart).TotalMilliseconds);
            return path;
        }

        string? compositePath = null;
        string? starLayerPath = null;

        // The primary layer: comet-aligned when a rate is in play, an ordinary star stack otherwise.
        // Never masked -- on a comet-aligned canvas the body is the one thing that must survive.
        var primaryAlignment = cometRate is { } appliedDrift
            ? new AlignmentProvenance(
                "Comet",
                // A bare --comet reads the body from the frames' own OBJECT card, so fall back to it
                // rather than leaving TRACKOBJ absent on exactly the runs that used it. A track file names its own.
                options.CometTrack?.Designation ?? (string.IsNullOrWhiteSpace(options.CometDesignation)
                    ? (string.IsNullOrWhiteSpace(referenceRaw.ImageMeta.ObjectName) ? null : referenceRaw.ImageMeta.ObjectName)
                    : options.CometDesignation),
                appliedDrift,
                options.CometRatePxPerHour is not null ? "Manual" : "Horizons")
            : AlignmentProvenance.Sidereal;

        if ((mosaic is null
                ? await IntegrateLayerAsync(transforms, layerMask: null, layerModel: null, useStarless: true, layerSuffix: "", primaryAlignment, ct)
                : await IntegrateMosaicAsync(mosaic, ct)) is not { } primary)
        {
            return new GroupResult(slug, lightList.Count, matched.Count, Result: null, MasterFitsPath: null,
                PreviewPngPath: null, Elapsed: groupSw.Elapsed,
                SkipReason: layerSkipReason ?? "integration produced no master",
                Stages: timings.Snapshot());
        }
        var masterPath = primary.MasterPath;
        var postResult = primary.Post;

        // The companion STAR layer. Same frames, same reference, same canvas maths -- the comet
        // excluded per frame instead of registered on. See CometMask for why exclusion rather than
        // rejection: kappa-sigma removes the compact nucleus trail and structurally cannot remove the
        // diffuse coma, because at a pixel the body crosses it is present in a large fraction of the
        // frames rather than a small one.
        //
        // A failure here must never lose the comet master that was just written, so every refusal
        // below logs and carries on rather than returning.
        if (options.CometStarLayer && cometRate is not null)
        {
            var starLayerStart = StageTimings.Start();
            var pixelScale = referenceRaw.GetImageDim()?.PixelScale ?? 0.0;
            if (cometFit is not { } fit)
            {
                // --comet-rate states a difference and nothing else, so there is no anchor and no way
                // to know WHERE to exclude. Detecting the body in the pixels is the obvious
                // alternative and is exactly the step that has failed repeatedly on this data (a
                // star, a negative matched-filter peak, a green-ish star), so it is not attempted.
                logger.LogWarning(
                    "  [comet] star layer needs the body's position, which a manual --comet-rate does not carry; "
                        + "pass --comet <designation> to derive it from the ephemeris");
            }
            else if (!(pixelScale > 0.0))
            {
                logger.LogWarning(
                    "  [comet] star layer skipped: the reference frame states no pixel scale, so a {Arcsec:F0}\" "
                        + "mask cannot be sized in pixels", options.CometMaskArcsec);
            }
            else
            {
                // Where the body actually sits on the comet-aligned grid, which is NOT the bare
                // anchor. The compose is translate(-rate * (t_i - t_REF)) while the anchor describes
                // t_ANCHOR, the first ephemeris sample, so the body settles at
                // anchor + rate * (t_ref - t_anchor), evaluated at the reference's MID-exposure where
                // its light is centred. Those two epochs differ by up to the length of the session;
                // at 245 px/hr that is several hundred pixels, which is enough to crop the model out
                // of empty sky. That is exactly what happened on the first run, and it reported "the
                // star-removed difference holds no comet" rather than anything about position -- the
                // failure names the symptom, so the position is logged here.
                var cometOnGrid = CometCompose.BodyOnGrid(fit, reference.Meta);
                logger.LogInformation(
                    "  [comet] body sits at ({Gx:F2}, {Gy:F2}) on the comet-aligned grid "
                        + "(anchor ({Ax:F1}, {Ay:F1}) at {Epoch:u} carried {Hours:F3} h to the reference mid-exposure)",
                    cometOnGrid.X, cometOnGrid.Y, fit.AnchorPx.X, fit.AnchorPx.Y, fit.AnchorEpoch.UtcDateTime,
                    (reference.Meta.ExposureStartTime + reference.Meta.ExposureDuration / 2 - fit.AnchorEpoch).TotalHours);

                var radiusPx = (float)(options.CometMaskArcsec / pixelScale);
                var mask = new CometMask(
                    // Used exactly as SkyToPixel returned it. The repo rule about never subtracting a
                    // pixel applies here and matters more than usual: unlike the rate, an absolute
                    // position has no cancellation to protect it from a convention mistake.
                    fit.AnchorPx,
                    fit.PxPerHour,
                    fit.AnchorEpoch,
                    radiusPx);
                logger.LogInformation(
                    "  [comet] star layer: excluding r={Radius:F0} px ({Arcsec:F0}\" at {Scale:F3}\"/px) around the body, "
                        + "anchor ({Ax:F1}, {Ay:F1}) at {Epoch:u}",
                    radiusPx, options.CometMaskArcsec, pixelScale,
                    mask.AnchorRefPx.X, mask.AnchorRefPx.Y, fit.AnchorEpoch.UtcDateTime);

                // Prefer SUBTRACTING the body to excluding it. The model comes from the comet
                // layer just written: a star remover run on a comet-aligned plate removes the comet
                // (there the coma is the only compact source, every star being a streak), so the
                // difference is the comet alone. Measured on SWAN, that recovers 100% of it out to
                // 120 px and leaks no star trails at all. Masking stays as the fallback for a host
                // where no star remover serves -- it is strictly worse, and on a slow body like 10P
                // it cannot work at all. SERVES, not registered: a deferred RC-Astro remover is
                // registered on every host, and on one without the product its first use throws.
                CometModel? model = null;
                if (!Enhancement.IEnhancerAvailability.Serves(starRemover, primary.Integration.Master.ChannelCount, Enhancement.EnhanceOptions.Default))
                {
                    logger.LogInformation(
                        "  [comet] no star remover serves this master, so the star layer falls back to EXCLUDING the body. "
                            + "RC-Astro StarXTerminator (installed and licensed) subtracts it instead, which keeps "
                            + "every frame and removes the tail and the coma wings a disc cannot reach");
                }
                else
                {
                    var modelStart = StageTimings.Start();
                    model = await CometModel.TryBuildAsync(
                        primary.Integration.Master,
                        // Already starless when --remove-stars built the comet layer from per-frame
                        // star-removed plates: the master then holds the comet and nothing else, so
                        // there is no difference to take and no trail residue to fight.
                        options.RemoveStarsPerFrame,
                        Vector2.Transform(cometOnGrid, primary.CanvasShift),
                        // Stars streak along the drift vector on a comet-aligned plate, which is what
                        // lets the model's trail residue be removed by shape.
                        fit.PxPerHour,
                        starRemover, logger, ct);
                    if (model is null)
                    {
                        logger.LogWarning("  [comet] falling back to EXCLUDING the body; the model could not be built");
                    }
                    else
                    {
                        logger.LogInformation("  [comet] model ready in {ElapsedMs} ms",
                            (long)Stopwatch.GetElapsedTime(modelStart).TotalMilliseconds);
                        if (options.RemoveStarsPerFrame)
                        {
                            // The plates the model came from had their stars removed, and a star
                            // remover takes a comet's central condensation with them. The frames still
                            // have it, so without this the nucleus stays in every frame of the star
                            // layer as a line along the track (10P: +2 to +3.5 sigma). Restore it from a
                            // small comet-aligned median stack of the RAW frames, which the remover
                            // never saw. Costs one read + calibration per frame.
                            var coreStart = StageTimings.Start();
                            var rawFrames = new List<(FrameInfo Light, Matrix3x2 StarTransform)>(matched.Count);
                            foreach (var m in matched)
                            {
                                rawFrames.Add((m.Light, m.StarTransform));
                            }
                            var rawCore = await CometRawCore.StackAsync(
                                rawFrames, fit.PxPerHour, reference.Meta, cometOnGrid, model.ChannelCount,
                                CometRawCore.DefaultRadiusPx, calibration.For(reference), logger, ct);
                            if (rawCore is not null)
                            {
                                model.SpliceCore(rawCore, innerPx: 12f, featherPx: 6f, logger);
                            }
                            logger.LogInformation("  [comet] nucleus restored from the raw frames in {ElapsedMs} ms",
                                (long)Stopwatch.GetElapsedTime(coreStart).TotalMilliseconds);
                        }
                    }
                }

                var starTransforms = matched.ConvertAll(m => m.StarTransform);
                var starLayer = await IntegrateLayerAsync(
                    starTransforms, model is null ? mask : null, model,
                    useStarless: false, layerSuffix: "_stars", AlignmentProvenance.Sidereal, ct);
                // Wherever the layer was written it is a result of the run, even one that warns below.
                starLayerPath = starLayer?.MasterPath;
                if (starLayer is not { } star)
                {
                    logger.LogWarning("  [comet] star layer skipped: {Reason}",
                        layerSkipReason ?? "integration produced no master");
                }
                else if (star.MaskedPixels == 0)
                {
                    // Nothing was blanked in ANY frame, which no correct run produces: the body is on
                    // the sensor by construction, it is what the session was pointed at. This is the
                    // signature of an anchor in the wrong basis, and the resulting master would carry
                    // an untouched comet while looking entirely plausible. Say so.
                    logger.LogWarning(
                        "  [comet] star layer wrote {Path} but {What} touched NO pixels in any frame -- "
                            + "the anchor is very likely in the wrong basis; treat that master as untouched",
                        star.MasterPath, model is null ? "the mask" : "the model subtraction");
                }
                else
                {
                    // Blanked pixels summed over every frame, with the per-frame average beside it:
                    // the average is the one a reader can check against pi*r^2 at a glance, and a
                    // total that silently reads as a per-frame count invites exactly that mistake.
                    logger.LogInformation(
                        "  [comet] star layer wrote {Path} by {What} ({Px:N0} px over {Frames} frames, "
                            + "{PerFrame:N0}/frame) in {ElapsedMs} ms",
                        star.MasterPath, model is null ? "EXCLUDING the body" : "SUBTRACTING the body",
                        star.MaskedPixels, matched.Count,
                        star.MaskedPixels / Math.Max(matched.Count, 1),
                        (long)Stopwatch.GetElapsedTime(starLayerStart).TotalMilliseconds);

                    // The finished image: the star layer with the body added back ONCE, where the
                    // ephemeris puts it at the reference epoch. The same model that came out of every
                    // frame goes in here, so the composite is the star layer plus exactly the comet,
                    // placed by the same reference-space point the subtraction used -- no WCS, no
                    // centroid, and no chance of the two disagreeing. The hand-built version of this
                    // placed the body from a typed RA/Dec through the star layer's WCS and a
                    // core-weighted centroid that locked onto a star 40 px away and missed by 46 px.
                    if (options.CometComposite && model is { } bodyModel)
                    {
                        compositePath = await WriteCompositeAsync(
                            star.Integration, primary.Integration.Master, bodyModel,
                            Vector2.Transform(cometOnGrid, star.CanvasShift),
                            star.ReachedRect, star.Strategy, primaryAlignment, ct);
                    }
                }
            }
        }

        // The manifest is written AFTER the master, so it can only ever describe a run that produced
        // one. A manifest beside a missing or failed master would be consumed happily by the next
        // layer and pin it to inputs nothing ever integrated.
        try
        {
            var writtenManifestPath = StackManifest.PathFor(masterPath);
            var digestStart = StageTimings.Start();
            // The measure pass took them, each while its light's file was still in memory. What it could not read is read here, a full
            // read of the frame, in parallel.
            var digests = new string[manifestFates.Count];
            Parallel.For(0, manifestFates.Count, new ParallelOptions { CancellationToken = ct }, i =>
            {
                var path = manifestFates[i].Frame.Path;
                digests[i] = dataDigests.TryGetValue(path, out var taken) ? taken : StackManifest.DigestData(path);
            });
            var manifestEntries = new ManifestFrame[manifestFates.Count];
            for (var i = 0; i < manifestFates.Count; i++)
            {
                var (frame, fate, star) = manifestFates[i];
                manifestEntries[i] = new ManifestFrame(
                    frame.Path,
                    digests[i],
                    fate,
                    frame.Meta.ExposureStartTime,
                    star is { } m ? ManifestFrame.From(m) : null,
                    // The offsets this run placed the frame's colours by, taken from its own measure pass or, on a manifest run, from
                    // the manifest it was given: written through so a layer of a layer keeps them (#1993).
                    colourShifts is not null && colourShifts.TryGetValue(frame.Path, out var mosaicShifts)
                        ? ManifestFrame.OffsetsFrom(
                            mosaicShifts,
                            demosaicedShifts is not null && demosaicedShifts.TryGetValue(frame.Path, out var demosaiced) ? demosaiced : null)
                        : null,
                    // What the frame measured and what the gate said of it (#1644), so an inspection after the stack reads what the
                    // stack read and never measures again.
                    frameExtras.TryGetValue(frame.Path, out var extra)
                        ? new ManifestMetrics { Hfd = extra.Metrics.MedianHfd, Fwhm = extra.Metrics.MedianFwhm, Ellipticity = extra.Metrics.MedianEllipticity, Stars = extra.Metrics.StarCount }
                        : null,
                    frame.Meta.Guiding is { } guided
                        ? new ManifestGuiding { RmsTotal = guided.RmsTotal, Peak = guided.Peak, Samples = guided.SampleCount }
                        : null,
                    frameExtras.TryGetValue(frame.Path, out var drawnFor) && drawnFor.Reasons != FrameRejectReason.Kept ? drawnFor.Reasons.ToString() : null,
                    cloudGrades is not null && cloudGrades.TryGetValue(frame.Path, out var gradeOf) ? gradeOf.SkyLevel : float.NaN,
                    colourShifts is not null && colourShifts.TryGetValue(frame.Path, out var sized)
                        ? ManifestFrame.MagnificationFrom(
                            sized, demosaicedShifts is not null && demosaicedShifts.TryGetValue(frame.Path, out var sizedDemosaiced) ? sizedDemosaiced : null)
                        : null)
                {
                    Starlight = starlight.TryGetValue(frame.Path, out var share) ? [share.X, share.Y, share.Z] : null,
                };
            }
            var referenceDigest = "";
            for (var i = 0; i < manifestFates.Count; i++)
            {
                if (string.Equals(manifestFates[i].Frame.Path, reference.Path, StringComparison.OrdinalIgnoreCase))
                {
                    referenceDigest = digests[i];
                    break;
                }
            }
            var writtenManifest = new StackManifest(
                StackManifest.CurrentSchemaVersion,
                slug,
                IntegrationFitsWriter.SoftwareCreator,
                DateTimeOffset.UtcNow,
                reference.Path,
                referenceDigest,
                options.SnrMin,
                options.MinStars,
                manifestEntries,
                recordedLimits)
            {
                IsMosaic = mosaic is not null,
            };
            await writtenManifest.WriteAsync(writtenManifestPath, ct);
            logger.LogInformation(
                "  wrote {Path} ({Matched} matched / {Total} frames, reference {Ref}, digests in {ElapsedMs} ms)",
                writtenManifestPath, matched.Count, manifestEntries.Length,
                Path.GetFileNameWithoutExtension(reference.Path),
                (long)Stopwatch.GetElapsedTime(digestStart).TotalMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A manifest is an enabler for a LATER run, so failing to write one must not lose the
            // master this run just produced.
            logger.LogWarning(ex, "  [manifest] could not be written; this master is still valid");
        }
        var previewPath = Path.ChangeExtension(masterPath, ".png");
        return new GroupResult(
            slug,
            FramesAttempted: lightList.Count,
            FramesMatched: matched.Count,
            Result: postResult.Result,
            MasterFitsPath: masterPath,
            PreviewPngPath: previewPath,
            Elapsed: groupSw.Elapsed,
            Spcc: postResult.Spcc,
            Stages: timings.Snapshot(),
            CompositeFitsPath: compositePath)
        {
            // What an unstated strategy resolved to, and by which rule, so a line can say it (the verb's and a step's).
            Strategy = primary.Strategy,
            StarLayerFitsPath = starLayerPath,
            StrategyFrom = primary.Strategy == options.ForcedStrategy ? "stated"
                : options.NominalProbe ? "chosen for the nominal computer" : "chosen for this computer",
            NotEnhanced = [.. notEnhanced],
        };
    }

    /// <summary>FITS card on a per-frame starless plate naming the <see cref="StarRemovalMode"/> it was
    /// made in, so a later run reuses the plate only for the same mode.</summary>
    private const string StarRemovalModeKeyword = "STARMODE";

    /// <summary>Median of one channel's finite pixels over a coarse subsample: the sky level of a
    /// master, for relating two layers' units. The comet's Blend step reads its plate's sky through it too (#2568).</summary>
    internal static float SkyMedian(Image image, int channel)
    {
        var step = Math.Max(1, Math.Min(image.Width, image.Height) / 512);
        var values = new List<float>((image.Width / step + 1) * (image.Height / step + 1));
        for (var y = 0; y < image.Height; y += step)
        {
            for (var x = 0; x < image.Width; x += step)
            {
                var v = image[channel, y, x];
                if (float.IsFinite(v))
                {
                    values.Add(v);
                }
            }
        }
        if (values.Count == 0)
        {
            return 0f;
        }
        values.Sort();
        return values[values.Count / 2];
    }

    // =====================================================================
    // Helpers (moved from StackingEndToEndManualTest verbatim minus log
    // chatter; behaviour-identical)
    // =====================================================================

    /// <param name="frames">Calibration frames of one type; grouped internally by
    /// <see cref="MasterGroupKey"/>.</param>
    /// <param name="builder">Combiner for this frame type.</param>
    /// <param name="mastersDir">Where masters are cached.</param>
    /// <param name="pathSuffix">Appended to the cached master's filename. Used to give a master
    /// built a NEW way a new name, so a file cached by an older version is simply not found and is
    /// rebuilt. This cache trusts any file it finds (no fingerprint), so the name is the only place
    /// a change in how the master is built can be recorded.</param>
    /// <param name="ct">Cancellation.</param>
    /// <summary>
    /// Derives the comet's canvas rate for this group: plate-solve the reference frame, ask JPL
    /// Horizons for a TOPOCENTRIC track over the group's own time span, fit a straight line through
    /// the projected pixel positions.
    ///
    /// <para>Every failure answers <c>null</c> rather than throwing. A comet stack that silently
    /// becomes a star stack would be a bad outcome, which is why the caller says so loudly -- but a
    /// stack that dies because JPL was unreachable would be a worse one, and the explicit
    /// <c>CometRatePxPerHour</c> exists precisely so an offline run has an answer.</para>
    ///
    /// <para><b>The residual is logged and nothing gates on it.</b> It measures how STRAIGHT the
    /// track was, never whether it pointed the right way, and a geocentric (wrong) track fits
    /// straighter than the correct one because parallax is exactly what bends the correct one. It is
    /// here to catch a body too fast for one linear rate, not to validate the ephemeris.</para>
    /// </summary>
    /// <summary>
    /// Matched manifest frames keyed by exposure epoch, or <c>null</c> when any two share one.
    ///
    /// <para>This is the join for a DERIVED plate, whose pixels differ from its original by
    /// construction and can therefore never digest to it. <c>DATE-OBS</c> survives star removal
    /// (measured: 102 of 106 cards do) and the manifest already records the epoch, so this costs
    /// nothing to offer -- unlike stamping a provenance card into 135 files.</para>
    ///
    /// <para>It is refused outright on a duplicate rather than resolved by some tie-break, because
    /// the failure mode is handing one frame ANOTHER frame's transform: a plausible-looking master
    /// that is subtly misregistered, with nothing in any log to say so. One camera cannot start two
    /// exposures at the same instant, so a duplicate means the input set is not what it looks like
    /// (two OTAs merged, a frame duplicated) and that deserves to fail loudly.</para>
    /// </summary>
    private static Dictionary<DateTime, ManifestFrame>? BuildEpochIndex(StackManifest manifest, ILogger logger)
    {
        var byEpoch = new Dictionary<DateTime, ManifestFrame>(manifest.Frames.Length);
        foreach (var frame in manifest.Frames)
        {
            if (frame.Fate is not FrameFate.Matched)
            {
                continue;
            }
            var epoch = frame.ExposureStartUtc.UtcDateTime;
            if (!byEpoch.TryAdd(epoch, frame))
            {
                logger.LogWarning(
                    "  [manifest] two matched frames share exposure epoch {Epoch:O}; the epoch fallback is disabled for this run, so a derived plate must carry {Card}",
                    epoch, FrameProvenance.SourceDigestKeyword);
                return null;
            }
        }
        return byEpoch;
    }

    /// <summary>
    /// The strategies a group's pick is made from, or null for the default ones. Two reasons to deviate from the default:
    /// <list type="number">
    ///   <item><c>--no-bayer-drizzle</c>: filter both drizzle variants out so auto-pick falls back to the standard path.</item>
    ///   <item><c>--drizzle-min-frames N</c> (N other than <see cref="DrizzleStrategy.AutoSelectMinFrameCount"/>): replace the default drizzle instances with ones constructed against the
    ///   user-overridden minimum, so the auto-pick gate matches what the user asked for. Without this, it would only affect the
    ///   pre-strategy gate (which fires ONLY on <c>--strategy=BayerDrizzle/TilePipelinedDrizzle</c> without <c>--no-bayer-drizzle</c>), leaving the auto-pick path
    ///   still using the default minimum.</item>
    /// </list>
    /// <see cref="StackingOptions.ForcedStrategy"/> wins only where this pool holds it: it then bypasses CanRun, and one the pool does not hold is
    /// ranked past. So <c>--no-bayer-drizzle</c> with <c>--strategy=BayerDrizzle</c> gets a demosaicing strategy, not a drizzle.
    /// </summary>
    private static IIntegrationStrategy[]? StrategyPool(StackingOptions options, int drizzleMinFrames)
    {
        if (options.DisableBayerDrizzle)
        {
            return [.. IntegrationStrategySelector.DefaultStrategies().Where(static s => !DrizzleStrategy.Is(s.Kind))];
        }

        return drizzleMinFrames == DrizzleStrategy.AutoSelectMinFrameCount ? null : [.. IntegrationStrategySelector.DefaultStrategies()
            .Select(s => s.Kind switch
            {
                IntegrationStrategyKind.BayerDrizzle => new DrizzleStrategy(minFrameCount: drizzleMinFrames),
                IntegrationStrategyKind.TilePipelinedDrizzle => new TilePipelinedDrizzleStrategy(minFrameCount: drizzleMinFrames),
                _ => s,
            })];
    }

    /// <returns>The fit, or null; and where a track given as a file (<see cref="StackingOptions.CometTrack"/>) cannot
    /// serve these frames, why, in words for the group's skip.</returns>
    private async Task<(CometRate? Fit, string? TrackRefusal)> TryResolveCometRateAsync(
        IReadOnlyList<FrameInfo> lightList,
        Image referenceRaw,
        WCS? searchHint,
        CancellationToken ct)
    {
        if (catalogDb is not { } db)
        {
            logger.LogWarning("  [comet] no catalog DB, so the reference frame cannot be plate-solved");
            return (null, null);
        }

        // The window spans every frame in the group, not just the reference: the compose measures
        // each frame's drift from the reference epoch, so the fit has to be valid across the lot.
        var first = DateTimeOffset.MaxValue;
        var last = DateTimeOffset.MinValue;
        foreach (var lf in lightList)
        {
            var start = lf.Meta.ExposureStartTime;
            if (start < first) { first = start; }
            var end = start + lf.Meta.ExposureDuration;
            if (end > last) { last = end; }
        }

        var meta = referenceRaw.ImageMeta;
        // A track given as a file is checked against these frames before anything is solved: asked from their
        // site, and covering their night. It is the comet's own, so no designation is read off the frames.
        CometTrackRequest? request = null;
        if (options.CometTrack is { } given)
        {
            if (given.RefusalFor(meta.Latitude, meta.Longitude, first, last) is { } refusal)
            {
                logger.LogWarning("  [comet] {Refusal}", refusal);
                return (null, refusal);
            }
        }
        else
        {
            request = CometTrackRequest.TryBuild(
                options.CometDesignation, meta.ObjectName,
                meta.Latitude, meta.Longitude, meta.SiteElevation, first, last);
            if (request is null)
            {
                logger.LogWarning(
                    "  [comet] no ephemeris request from OBJECT=\"{Object}\" at SITELAT={Lat} SITELONG={Lon}: need a comet designation and a known site",
                    meta.ObjectName, meta.Latitude, meta.Longitude);
                return (null, null);
            }
        }

        // Tycho-2 is what the solver matches against; the CLI kicks this off at startup so it has
        // usually landed by now and this returns through the idempotent fast path.
        await db.InitDBAsync(waitForTycho2BulkLoad: true, cancellationToken: ct);
        var solveStart = StageTimings.Start();
        var solved = await new CatalogPlateSolver(db, logger).SolveImageAsync(
            referenceRaw, imageDim: referenceRaw.GetImageDim(), searchOrigin: searchHint, cancellationToken: ct);
        if (solved.Solution is not { } referenceWcs)
        {
            logger.LogWarning("  [comet] the reference frame did not plate-solve, so the ephemeris cannot be projected");
            return (null, null);
        }
        logger.LogInformation("  [comet] reference solved in {ElapsedMs} ms",
            (long)Stopwatch.GetElapsedTime(solveStart).TotalMilliseconds);

        // The track: the file's samples that bracket this group, or Horizons' answer to the request built above, which
        // spans the same window. Either way they go to the same fit.
        ImmutableArray<EphemerisSample> track;
        CometRate? fitted;
        string designation;
        double siteLat, siteLon, siteElev;
        if (options.CometTrack is { } file)
        {
            (track, designation, siteLat, siteLon, siteElev) = (file.Bracketing(first, last), file.Designation, file.SiteLatDeg, file.SiteLonDeg, file.SiteElevMetres);
            logger.LogInformation("  [comet] the track of {Designation} from its file: {Count} of its {Total} samples bracket the group, no network asked",
                designation, track.Length, file.Samples.Length);
            fitted = FitTrackFile(referenceWcs, file, first, last);
        }
        else
        {
            var asked = request ?? throw new InvalidOperationException("a comet run with no track file builds its Horizons request before solving");
            track = await new HorizonsObserverSource(logger).TryFetchTrackAsync(
                asked.Designation, asked.SiteLatDeg, asked.SiteLonDeg, asked.SiteElevMetres,
                asked.Start, asked.Stop, asked.Step, ct);
            (designation, siteLat, siteLon, siteElev) = (asked.Designation, asked.SiteLatDeg, asked.SiteLonDeg, asked.SiteElevMetres);
            if (track.Length < 2)
            {
                logger.LogWarning("  [comet] Horizons returned {Count} usable positions for {Designation}",
                    track.Length, asked.Designation);
                return (null, null);
            }

            fitted = CometRateSolver.SolveCanvasRatePxPerHour(referenceWcs, track.AsSpan());
        }

        if (fitted is not { } rate)
        {
            logger.LogWarning("  [comet] the track could not be fitted to a rate");
            return (null, null);
        }

        logger.LogInformation(
            "  [comet] {Designation} from ({Lat:F4}, {Lon:F4}, {Elev:F0} m): {Count} samples over {Hours:F2} h -> "
                + "rate ({Vx:F3}, {Vy:F3}) px/hr, |v|={Mag:F2} px/hr, straightness residual {Residual:F3} px",
            designation, siteLat, siteLon, siteElev,
            rate.SampleCount, (track[^1].TimeUtc - track[0].TimeUtc).TotalHours,
            rate.PxPerHour.X, rate.PxPerHour.Y, rate.PxPerHour.Length(), rate.MaxResidualPx);
        return (rate, null);
    }

    /// <summary>
    /// The integration strategies a comet layer must not be built by, each with the reason in words (#2489). A star
    /// layer the comet is masked out of, or its model subtracted from, needs the frame producers that do it, and
    /// TilePipelined and TilePipelinedDrizzle re-read each frame themselves and bypass them; a masked layer also keeps
    /// BayerDrizzle out pending its re-validation; and a comet layer stacked from per-frame starless plates keeps both
    /// drizzles out, whose one-pass clip keeps the trail residue the star remover leaves (on 10P, -14.8 sigma against
    /// -4.0 for a sigma clip, and the coloured ring round the coma in the composite). Empty for any other layer.
    /// </summary>
    /// <param name="masked">The layer has the comet masked out (the fallback without a model).</param>
    /// <param name="modelled">The layer has the comet's model subtracted from every frame.</param>
    /// <param name="starless">The layer is stacked from per-frame starless plates.</param>
    internal static IReadOnlyDictionary<IntegrationStrategyKind, string> CometLayerExclusions(bool masked, bool modelled, bool starless)
    {
        var excluded = new Dictionary<IntegrationStrategyKind, string>();
        if (masked || modelled)
        {
            const string bypasses = "it re-reads each frame itself, so the comet would never be masked out of or subtracted from this layer";
            excluded[IntegrationStrategyKind.TilePipelined] = bypasses;
            excluded[IntegrationStrategyKind.TilePipelinedDrizzle] = bypasses;
        }

        if (masked && !modelled)
        {
            excluded[IntegrationStrategyKind.BayerDrizzle] = "a masked layer keeps it out pending re-validation of the normalised-drizzle measurement";
        }

        if (starless)
        {
            const string clipsOnce = "a drizzle clips each sample once, and keeps the trail residue the star remover leaves on the starless plates";
            excluded.TryAdd(IntegrationStrategyKind.BayerDrizzle, clipsOnce);
            excluded.TryAdd(IntegrationStrategyKind.TilePipelinedDrizzle, clipsOnce);
        }

        return excluded;
    }

    /// <summary>What <see cref="ScanFramesAsync"/> found: the frames a stack takes, in the order the folder gave them,
    /// and how many of each kind it left out (or, for integrations, kept).</summary>
    internal sealed record FrameScan(List<FrameInfo> Frames, int IntegrationsSkipped, int RejectionMapsSkipped,
        int IntegrationsKept, int SuspectedCloudSkipped, int WorkdirSkipped = 0)
    {
        /// <summary>The finished calibration masters of another program (<see cref="FrameInfo.IsMaster"/>): beside the frames and never among
        /// them, since whoever combines or lists raw frames must not take a whole master for one (#682).</summary>
        public IReadOnlyList<FrameInfo> Masters { get; init; } = [];

        /// <summary>How many of <see cref="Frames"/> say nothing of their kind and were taken for what their folder's name says (<see cref="FrameInfo.KindFolder"/>).</summary>
        public int KindsFromFolders => Frames.Count(static frame => frame.KindFolder is not null);
    }

    /// <summary>The folder of a capture's project: the frames of the capture never include what is under it.</summary>
    public const string WorkdirName = "workdir";

    /// <summary>
    /// The frames a stack takes from <paramref name="dataRoot"/>, read recursively: every FITS under it less anything
    /// under <paramref name="outputDir"/>, anything under the capture's own project folder (<c>&lt;dataRoot&gt;/</c><see cref="WorkdirName"/>,
    /// counted in <see cref="FrameScan.WorkdirSkipped"/>; a <c>workdir</c> deeper down is read like any other folder), a
    /// map sidecar (rejection, coverage, bad pixel, saturation, standard error), and an integration (ours, or another tool's such as Astro
    /// Pixel Processor's composites) or any other TianWen product unless <paramref name="includeIntegrations"/>. Another program's finished
    /// calibration masters come apart from the frames, in <see cref="FrameScan.Masters"/>. A file whose cards
    /// say nothing of its kind takes the one its folder's name says (<see cref="FolderFrameKind"/>, noted in <see cref="FrameInfo.KindFolder"/>);
    /// a file named in <paramref name="reassigned"/> takes the kind the person set over what its cards and folder say. The one scan a stack and
    /// a comet's track request share (<see cref="CometTrackFetch.RequestForAsync"/>), so a track is asked for the night the
    /// stack registers (#2489).
    /// </summary>
    internal static async Task<FrameScan> ScanFramesAsync(string dataRoot, string? outputDir, bool includeIntegrations,
        bool includeSuspectedCloud, ImmutableArray<FrameReassignment> reassigned, CancellationToken ct,
        IProgress<Workbench.CaptureReadProgress>? progress = null)
    {
        // The project's own folder is never a frame of the capture it belongs to, whatever the output folder is (#2553).
        var source = new FitsFolderFrameSource(dataRoot, recursive: true)
        {
            IncludeSuspectedCloud = includeSuspectedCloud,
            ExcludedFolder = Path.Combine(dataRoot, WorkdirName),
            // A map an earlier run left under the output folder is that run's product, dropped below, not a map of this capture.
            UncountedMapFolder = outputDir,
            Progress = progress is null ? null : (read, total) => progress.Report(new Workbench.CaptureReadProgress(read, total)),
        };
        var kinds = FrameReassignment.LookupOf(reassigned);
        var allFrames = new List<FrameInfo>();
        // The output folder with one separator on its end, as FitsFolderFrameSource holds its excluded folder: without it a
        // folder beside the output whose name begins with the output's (-o D:/M42 beside D:/M42-src) reads as inside it,
        // and every frame of that folder was dropped without a word.
        var outputDirWithSeparator = outputDir is null
            ? null
            : Path.GetFullPath(outputDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var integrationSkipped = 0;
        var integrationKept = 0;
        var masters = new List<FrameInfo>();
        await foreach (var frame in source.EnumerateAsync(ct))
        {
            // Skip anything under outputDir: masters and previous runs' outputs would otherwise be ingested as fresh
            // lights. Path.GetFullPath normalises separators, so the StartsWith check is reliable on Windows.
            if (outputDirWithSeparator is not null && Path.GetFullPath(frame.Path).StartsWith(outputDirWithSeparator, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            // Map sidecars (rejection, coverage, bad pixel, saturation, standard error) never reach here:
            // FitsFolderFrameSource leaves them out by name before the header read and counts them in
            // MapSidecarsSkipped, which is the one count this scan reports.
            // A kind the person set stands over what the cards and the folder said.
            var place = FrameReassignment.PlaceOf(dataRoot, frame.Path);
            var set = kinds.Count > 0 && place is not null && kinds.TryGetValue(place, out var kind) ? kind : null as FrameType?;
            // A foreign MASTER calibration frame (IMAGETYP=MASTERDARK / MASTERFLAT /
            // MASTERBIAS, or APP's CALFRAME) parses to its underlying FrameType (Dark / Flat /
            // Bias). It goes into a list of its own, never among the raw frames: combining it
            // with them would fold a whole master in as if it were one raw frame. Until
            // 2026-12-29 it was left out altogether (#682).
            if (frame.Meta.IsMaster && (set ?? frame.FrameType) is FrameType.Bias or FrameType.Dark or FrameType.DarkFlat or FrameType.Flat)
            {
                masters.Add(set is { } ofMaster ? frame with { Meta = frame.Meta with { FrameType = ofMaster } } : frame);
                continue;
            }
            // Three markers identify a stacked or derived FITS that must not be
            // re-ingested as a fresh light:
            //   * IsIntegration -- a stacking master (the rejection branch above
            //     already filtered rejection maps, so this is an integrated
            //     master), ours by STACK_N or a foreign one by its own count
            //     card or a live stack's accumulated EXPTIME.
            //   * IMAGETYP='Master Light' -- PixInsight's integration, which
            //     carries no count card.
            //   * A TianWen SWCREATE -- ANY of our derived products. An AI
            //     sharpen / enhance output inherits the master's SWCREATE but
            //     carries NO STACK_N and an IMAGETYP=Light copied from the
            //     original subs, so the STACK_N check alone misses it -- which
            //     is exactly how processed outputs in an adjacent output-*/ dir
            //     get partitioned into ghost MasterGroupKey buckets and silently
            //     re-stacked.
            // Default policy is to drop all three. IncludeIntegrations opts in for
            // two-stage mosaic stacking where each panel is integrated
            // separately, then the panel masters are re-stacked.
            // A finished calibration master is none of them: here is only one that
            // the person called a light, or nothing (None).
            var calledOtherwise = set is not null && frame.Meta is { IsMaster: true, FrameType: FrameType.Bias or FrameType.Dark or FrameType.DarkFlat or FrameType.Flat };
            if (!calledOtherwise && (frame.IsIntegration || frame.Meta is { IsMaster: true, FrameType: FrameType.Light }
                || IntegrationFitsWriter.IsTianWenProduct(frame.Meta.SWCreator, frame.Meta.SWModifier)))
            {
                if (includeIntegrations)
                {
                    integrationKept++;
                }
                else
                {
                    integrationSkipped++;
                    continue;
                }
            }
            // None leaves the file out of the stack (a frame of no kind is neither light nor calibration), and it is told apart from a
            // file the scan never met.
            if (set is { } ofFrame)
            {
                allFrames.Add(frame with { Meta = frame.Meta with { FrameType = ofFrame } });
                continue;
            }
            // No card says what this is, but its folder does (darks/): until 2026-12-22 the import page listed such a file as
            // a dark and the stack, which read the cards alone, left it out without a word. A card that says a kind nobody
            // here knows (a bad pixel map) is no reason to ask the folder: the file has said it is something else.
            if (place is not null && frame.Meta is { FrameType: FrameType.None, UnknownFrameType: null } && FolderFrameKind.Of(place) is { } named)
            {
                allFrames.Add(frame with { Meta = frame.Meta with { FrameType = named.Kind }, KindFolder = named.Folder });
                continue;
            }
            allFrames.Add(frame);
        }

        return new FrameScan(allFrames, integrationSkipped, source.MapSidecarsSkipped, integrationKept, source.SuspectedCloudSkipped, source.ExcludedSkipped) { Masters = masters };
    }

    /// <summary>
    /// The rate and place a track FILE gives a group: fitted through the samples that bracket the group's frames
    /// (<see cref="CometTrack.Bracketing"/>), never the whole file, so a file asked for the night serves each group on its
    /// own window as a live fetch of that window would (#2517's review). The one place that choice is made.
    /// </summary>
    internal static CometRate? FitTrackFile(WCS referenceWcs, CometTrack file, DateTimeOffset firstExposureStart, DateTimeOffset lastExposureEnd)
        => CometRateSolver.SolveCanvasRatePxPerHour(referenceWcs, file.Bracketing(firstExposureStart, lastExposureEnd).AsSpan());

    /// <summary>One calibration master the run built or found already built, as <see cref="Masters"/> lists it.</summary>
    /// <param name="Kind">The kind of frames it combines.</param>
    /// <param name="File">Its file's name in the masters folder.</param>
    /// <param name="Frames">How many frames it combines.</param>
    /// <param name="WasThere">True where it was found built from the same frames, false where this run built it.</param>
    public readonly record struct MasterMade(string Kind, string File, int Frames, bool WasThere);

    private readonly List<MasterMade> _masters = [];

    /// <summary>The calibration masters this run built or found built, in the order it took them (bias, dark, dark-flat, flat): what a
    /// Calibrate step (#2567) lists. Read after the run.</summary>
    public IReadOnlyList<MasterMade> Masters => _masters;

    // The calibration frames of the run, and those of the masters taken so far: each master's share of the masters stage.
    private int _calibrationFrames;
    private int _calibrationFramesBefore;

    // Another program's finished masters as they were read, by their file, until they are filed with the others (BuildMastersAsync).
    private readonly Dictionary<string, Image> _finishedMasters = new(StringComparer.Ordinal);

    // Every flat set of the capture, the finished ones that nothing takes among them: what a group without a flat is told of.
    private IReadOnlyList<MasterSet> _plannedFlats = [];

    /// <summary>
    /// The sets this run makes a master of: every set of raw frames, and of another program's finished masters those something here takes
    /// (<see cref="StackCalibration.OnlyTaken"/>), each read now. A scan reads headers alone, so one that is cut off in its pixels, or whose
    /// scale cannot be told, is found out only here; it is no candidate, and the choice is made again without it.
    /// </summary>
    private async Task<StackCalibration.Sets> PlanSetsAsync(IReadOnlyDictionary<FrameType, List<FrameInfo>> byType, IReadOnlyList<FrameInfo> finished, CancellationToken ct)
    {
        while (true)
        {
            var planned = StackCalibration.PlanSets(byType, finished);
            _plannedFlats = planned.Flats;
            var sets = StackCalibration.OnlyTaken(planned, byType.GetValueOrDefault(FrameType.Light), options);
            var unread = new HashSet<string>(StringComparer.Ordinal);
            foreach (var set in sets.All.Where(set => set.IsFinished && !_finishedMasters.ContainsKey(set.Frames[0].Path)))
            {
                if (await FinishedMaster.LoadAsync(set.Frames[0], set.RawFullScale, logger, cancellationToken: ct) is { } master)
                {
                    _finishedMasters[set.Frames[0].Path] = master;
                }
                else
                {
                    unread.Add(set.Frames[0].Path);
                }
            }

            if (unread.Count == 0)
            {
                return sets;
            }

            finished = [.. finished.Where(master => !unread.Contains(master.Path))];
        }
    }

    /// <summary>Builds the masters of every set of the plan, or takes them where they lie.</summary>
    private async Task<(List<(MasterSet Set, Image Master)> Biases, List<(MasterSet Set, Image Master)> Darks, List<(MasterSet Set, Image Master)> DarkFlats, List<(MasterSet Set, Image Master)> Flats)>
        BuildAllMastersAsync(StackCalibration.Sets sets, string mastersDir, CancellationToken ct)
    {
        var (biases, darks, darkFlats, flats) = sets;
        // A master has all of its frames in memory at once, and the next one asks for as many again.
        using var inHand = sets.All.Where(static set => !set.IsFinished).MaxBy(static set => (long)set.Frames.Count * set.Key.Width * set.Key.Height) is { } most
            ? Array2DPool<float>.Hold(most.Frames.Count * most.Key.ChannelCount, most.Key.Height, most.Key.Width)
            : null;
        var biasMasters = await BuildMastersAsync(biases, static (set, loaded, combined, token) => MasterFrameBuilder.BuildBiasMasterAsync(set.Frames, token, loaded, combined), mastersDir, ct);
        var darkMasters = await BuildMastersAsync(darks, static (set, loaded, combined, token) => MasterFrameBuilder.BuildDarkMasterAsync(set.Frames, token, loaded, combined), mastersDir, ct);
        // A dark-flat master is built exactly like a dark (median, pedestal retained); its job is
        // to be the flat's pedestal below. It deliberately keeps its bias in, so subtracting it
        // whole removes offset + the thermal signal the flat accumulated in one step (the DSS
        // model reaches the same flat algebraically via bias-subtracted stages).
        var darkFlatMasters = await BuildMastersAsync(darkFlats, static (set, loaded, combined, token) => MasterFrameBuilder.BuildDarkMasterAsync(set.Frames, token, loaded, combined), mastersDir, ct);

        // Flats are built AFTER bias + dark-flats so each can have its own pedestal removed before
        // it is normalised (a raw flat is offset + signal, and normalising that divides the offset
        // in, so the master under-corrects by offset/(offset+signal): about 2% on a real ASI533
        // frame). Which pedestal is StackCalibration.PlanFlats's; the flat's file states its frames
        // beside the flat's own (MasterSet.IsBuiltIn), so a bias or a dark flat added to the capture
        // since makes the flat again. Until 2026-12-22 the file stated only the flat's own frames and
        // its name the KINDS of pedestal there were, so a flat of the same kinds stayed in service.
        // Darks at a flat-like exposure are dark-flats whatever their label (N.I.N.A. writes
        // flat-matched sets as IMAGETYP=DARK), so they are among the pedestals behind the same
        // hard ratio gate the resolver uses; a real light-dark never passes it.
        var pedestalMasters = biasMasters.Concat(darkFlatMasters).Concat(darkMasters).ToList();
        var flatMasters = await BuildMastersAsync(
            flats,
            async (set, loaded, combined, token) =>
            {
                logger.LogInformation("  flat pedestal: {Pedestal}", set.Pedestal?.Key.Slug() ?? "NONE");
                var pedestal = set.Pedestal is null ? null : pedestalMasters.First(each => ReferenceEquals(each.Set, set.Pedestal)).Master;
                return await MasterFrameBuilder.BuildFlatMasterAsync(set.Frames, pedestal, logger, token, loaded, combined);
            },
            mastersDir, ct);
        return (biasMasters, darkMasters, darkFlatMasters, flatMasters);
    }

    /// <summary>
    /// One master per calibration set of <paramref name="sets"/>, cached under <paramref name="mastersDir"/>. The sets, their keys, their
    /// pedestals and their files are <see cref="StackCalibration"/>'s (<see cref="StackCalibration.PlanMasters"/>,
    /// <see cref="StackCalibration.PlanFlats"/>), which Calibrate's inspection reads too. The builder is handed the set, whose key its master is
    /// filed and matched under, so nothing downstream re-derives it from a single frame. Another program's finished master is not combined: it
    /// is filed as it was read (<see cref="PlanSetsAsync"/>).
    /// </summary>
    internal async Task<List<(MasterSet Set, Image Master)>> BuildMastersAsync(
        IReadOnlyList<MasterSet> sets,
        Func<MasterSet, IProgress<int>, IProgress<(int Done, int Total)>, CancellationToken, Task<Image>> builder,
        string mastersDir,
        CancellationToken ct)
    {
        var masters = new List<(MasterSet, Image)>();
        foreach (var planned in sets)
        {
            var (key, set) = (planned.Key, planned.Set);
            var list = set.Frames;
            // This master's share of the stage, by its frames; every tick of it says so.
            var shareFrom = _calibrationFrames > 0 ? _calibrationFramesBefore / (double)_calibrationFrames : 0.0;
            var shareSpan = _calibrationFrames > 0 ? list.Count / (double)_calibrationFrames : 0.0;
            _calibrationFramesBefore += list.Count;
            void Tick(StackingProgress tick) => progress?.Report(tick with { RunShareFrom = shareFrom, RunShareSpan = shareSpan });
            var masterPath = Path.Combine(mastersDir, planned.FileName);
            // Another program's finished master as it was read, which is held here no longer: it is this list's from now on, or its file's is.
            var finished = planned.IsFinished && _finishedMasters.Remove(list[0].Path, out var read) ? read : null;

            // Cache hit: a master from a previous run, trusted only when it declares THIS set of
            // frames. A master is a pure function of its inputs and the builder, but its NAME
            // says which configuration it serves, never which frames built it: once calibration
            // was grouped by temperature run (#307 #96), a drifting run's master took the name
            // one degree's master already had, and a cache trusting the name served that one.
            // A master declaring no input set (every one written before this check) is rebuilt
            // once, and so is a flat that states no pedestal beside its frames (written before
            // 2026-12-22). A master written since also states what was IN its frames, so frames
            // put in the place of others under their names and dates are seen.
            if (File.Exists(masterPath))
            {
                if (planned.IsBuiltIn(mastersDir)
                    && Image.TryReadFitsFile(masterPath, out var cached) && cached is not null)
                {
                    masters.Add((planned, cached));
                    _masters.Add(new MasterMade(KindOf(list), planned.FileName, planned.RawFrames, WasThere: true));
                    logger.LogInformation("  cached {File} ({Count} input frames)", Path.GetFileName(masterPath), list.Count);
                    // Its whole share is done: every frame of it counted, so the bar stands at the share's end, not its start.
                    Tick(new StackingProgress(StackingPhase.BuildingMasters, key.Slug(), list.Count, list.Count)
                    {
                        Item = $"kept {Path.GetFileName(masterPath)} ({list.Count} frames, already built)",
                    });
                    continue;
                }
                logger.LogInformation("  {File} was built from other frames than this set's {Count}{Pedestal}, rebuilding",
                    Path.GetFileName(masterPath), list.Count, planned.Pedestal is null ? "" : ", or on another pedestal");
            }

            var from = planned.IsFinished ? Path.GetFileName(list[0].Path) : $"{list.Count} frames";
            Tick(new StackingProgress(StackingPhase.BuildingMasters, key.Slug(), masters.Count, 0) { Item = $"building {Path.GetFileName(masterPath)} from {from}" });
            var buildStart = Stopwatch.GetTimestamp();
            // Each frame read is a tick of its own (done of the set's total), so a master of a hundred frames never stands still.
            var slug = key.Slug();
            var readFile = Path.GetFileName(masterPath);
            var reads = new SynchronousProgress<int>(done => Tick(new StackingProgress(StackingPhase.BuildingMasters, slug, done, list.Count)
            {
                Item = $"{readFile}: read frame {done} of {list.Count}",
            }));
            // And so is each strip of the combine that follows the reads: the median of 200 bias frames of 2048 px stood 5.2 s
            // on the last read's line on DE1 (StackPhaseTimingProbe).
            var combines = new SynchronousProgress<(int Done, int Total)>(strip => Tick(new StackingProgress(StackingPhase.BuildingMasters, slug, strip.Done, strip.Total)
            {
                Unit = "strip",
                Item = $"{readFile}: combined strip {strip.Done} of {strip.Total}",
            }));
            var master = !planned.IsFinished ? await builder(planned, reads, combines, ct)
                : finished ?? throw new InvalidOperationException($"{list[0].Path} is a finished master that was never read, and one is not built of itself.");
            masters.Add((planned, master));
            // Shared provenance cards (SWCREATE + DATE-BEG/DATE-END): this write had the same
            // defect the dataset cache had -- the master inherited its subs' SWCREATE and
            // declared nothing about itself or its input span. Plus the input set the check
            // above reads back.
            var headers = MasterFrameBuilder.ProvenanceHeaders(list);
            planned.AddInputSetCards(headers);
            master.WriteToFitsFile(masterPath, null, headers);
            _masters.Add(new MasterMade(KindOf(list), planned.FileName, planned.RawFrames, WasThere: false));
            logger.LogInformation("  built {File} ({Count} input frames, {Start:yyyy-MM-dd}..{End:yyyy-MM-dd}, {Range})",
                Path.GetFileName(masterPath), list.Count, set.Start, set.End, TemperatureClusters.DescribeRange(list));
            Tick(new StackingProgress(StackingPhase.BuildingMasters, key.Slug(), masters.Count, 0)
            {
                Item = $"built {Path.GetFileName(masterPath)} from {from} in {Stopwatch.GetElapsedTime(buildStart).TotalSeconds:0.#} s",
            });
        }
        return masters;
    }

    private static List<MasterSet> SetsOf(List<(MasterSet Set, Image Master)> masters) => [.. masters.Select(static master => master.Set)];

    // The kind of frames a master combines, as its set's frames say.
    private static string KindOf(IReadOnlyList<FrameInfo> set) => set.Count > 0 ? set[0].Meta.FrameType.ToString() : string.Empty;

    /// <summary>What a master is being matched FOR, because the consumers weight different
    /// physics: a DARK must be a plausible light-dark (exposure band excludes mislabeled dark-flats,
    /// gain is a hard gate -- a wrong-gain dark mis-scales the fixed pattern it exists to remove); a
    /// flat PEDESTAL is ranked by the error it leaves in the flat (the caller pre-gates the candidate
    /// pool). A FLAT is no kind here: what suits lights in one is an order of its own
    /// (<see cref="StackCalibration.BestFlat"/>).</summary>
    internal enum MasterMatchKind { Dark, FlatPedestal, Bias }

    /// <summary>The master at <paramref name="index"/> of a <see cref="StackCalibration.ChooseFor"/> answer, or none for -1.</summary>
    private static (Image? Master, MasterGroupKey? Key) Picked(List<(MasterSet Set, Image Master)> masters, int index)
        => index < 0 ? (null, null) : (masters[index].Master, masters[index].Set.Key);

}

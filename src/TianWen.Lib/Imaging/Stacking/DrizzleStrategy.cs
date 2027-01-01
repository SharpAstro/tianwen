using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using TianWen.Lib.Geometry;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Bayer drizzle (Fruchter &amp; Hook 2002 style) -- forward-projects each
/// raw CFA pixel as a square "drop" onto the per-channel output grid with
/// weighted accumulation, then divides flux by total weight. The key
/// distinguishing property is what it AVOIDS: no AHD / VNG / bilinear
/// debayer interpolation. Each Bayer sample lands in its own colour
/// channel only (R, G, or B per <see cref="SensorType.GetBayerPatternMatrix"/>);
/// the "missing" R value at a G Bayer position is filled in by real R
/// measurements from other frames whose dither put a real R Bayer cell at
/// that same sky position. No channel value is ever interpolated -- every
/// master pixel's R, G, and B come from actual Bayer samples across the
/// stack.
///
/// <para>This is meaningful even at <see cref="DrizzleOptions.OutputScale"/>
/// = 10 (1.0x, same grid as the reference frame): the standard
/// calibrate-debayer-warp-stack path runs each frame through a demosaic
/// (<see cref="StackingOptions.DefaultDebayer"/> by default), which guesses 2/3 of every pixel's
/// channel values and introduces chromatic fringes near star edges + false-
/// colour speckle in noise. Drizzle skips that step entirely, so colour
/// fidelity is bounded by Bayer sample SNR, not by interpolation kernel
/// quality. Phase 2 will lift <see cref="DrizzleOptions.OutputScale"/> to
/// 20 (2.0x) and layer sub-Bayer resolution recovery on top of the existing
/// colour-fidelity win.</para>
///
/// <para>At <see cref="DrizzleOptions.Pixfrac"/> = 1.0 each drop covers a
/// full unit cell, so per-pixel work is O(4) output cells touched per input
/// pixel, and a handful of frames that were moved from one to the next feed every
/// cell of red and blue from several photosites (<see cref="DrizzleCoverage"/>).</para>
///
/// <para>Auto-picked wherever it can be: <see cref="Evaluate"/> reports <c>CanRun = true</c> for an RGGB sensor with at
/// least <see cref="AutoSelectMinFrameCount"/> frames that feed its cells (<see cref="FeedReason"/>), within the RAM budget, so
/// <see cref="IntegrationStrategySelector"/> may choose it. Layers it cannot build correctly (a comet layer of
/// per-frame starless plates, or a masked one) exclude it through the pipeline's comet-layer filter.
/// The user override path (<c>--strategy BayerDrizzle</c>) still routes here. The pipeline gates frame count + Bayer
/// pattern before invoking the strategy, so this class assumes valid inputs.</para>
/// </summary>
public sealed class DrizzleStrategy : IIntegrationStrategy
{
    /// <summary>Default minimum matched-frame count for drizzle auto-select:
    /// under it nothing finds an outlier (<see cref="StackingPipeline.BuildRejector"/>).
    /// It IS <see cref="DrizzleOptions.MinFrameCount"/>'s
    /// default; the pipeline can override this per-run by constructing
    /// the strategy with a custom <c>minFrameCount</c> so
    /// <c>--drizzle-min-frames N</c> drives both the auto-pick gate here
    /// and the pre-strategy gate in <see cref="StackingPipeline"/>
    /// uniformly.</summary>
    /// <remarks>
    /// It was 60 until January 2027, for fear of holes in red and blue, each of which has a quarter of the photosites. But how many photosites feed a
    /// cell depends on how the frames were moved (<see cref="FeedReason"/>) more than on how many they are, and what a small stack got in the drizzle's place was a demosaic, which
    /// has red and blue wrong (#2787). The same 33 frames of Eta Carinae through a 3 nm filter, and 18, 12, 8 and 6 of them, had no hole drizzled and gave one colour balance, red 0.527 to 0.532 and blue
    /// 1.050 to 1.059 of green; demosaiced (AHD) they gave 0.42 and 0.95. Against a drizzle of other frames of that night bright stars' red was off by 3 to 6 % drizzled and by 22 % demosaiced.
    /// </remarks>
    public const int AutoSelectMinFrameCount = 5;

    /// <summary>
    /// The skip reason for a FORCED drizzle whose group has fewer frames than the drizzle needs (#1992, #2419). Where the
    /// group REGISTERED enough and it was a frame filter that took it under the minimum (the star-quality filter, the
    /// cloud filter, or the two together), the reason says which, how many each left out, and what keeps the frames.
    /// </summary>
    /// <remarks>
    /// The gate counts the <paramref name="matched"/> frames that are integrated, and goes on doing so: a drizzle's coverage
    /// is made of those, and a gate that counted the group before the filters would run a forced drizzle on 3 frames of 8.
    /// But both filters are on by default, so a group of just over the minimum is skipped when a few are left out, and
    /// a count alone ("got 4") sends the reader to the registration, which may have matched them all.
    /// </remarks>
    /// <param name="matched">The frames left to integrate, after both filters.</param>
    /// <param name="leftOutForQuality">What the star-quality filter left out, which runs first, on everything that registered.</param>
    /// <param name="leftOutForCloud">What the cloud filter left out of the frames the quality filter kept.</param>
    internal static string ForcedSkipReason(IntegrationStrategyKind kind, int minFrames, int matched, int leftOutForQuality, int leftOutForCloud)
    {
        var registered = matched + leftOutForQuality + leftOutForCloud;
        var plain = $"{kind} requires >= {minFrames} matched frames (got {matched}";
        if (registered < minFrames || registered == matched)
        {
            // Short before any filter, or no filter left anything out: the registration is where to look.
            return plain + ")";
        }

        const string Lower = "--drizzle-min-frames lowers the minimum)";
        return (leftOutForQuality, leftOutForCloud) switch
        {
            (0, _) => $"{plain}: {leftOutForCloud} of {registered} were left out for cloud or twilight; --reject-cloud false keeps them, {Lower}",
            (_, 0) => $"{plain}: {leftOutForQuality} of {registered} were left out by the star-quality filter; --quality-reject-sigma 0 keeps them, {Lower}",
            _ => $"{plain}: of {registered} registered, {leftOutForQuality} were left out by the star-quality filter and {leftOutForCloud} for cloud or twilight; "
                + $"--quality-reject-sigma 0 and --reject-cloud false keep them, {Lower}",
        };
    }

    /// <summary>Whether <paramref name="kind"/> is one of the two drizzles, which put each photosite down where it belongs and demosaic nothing.</summary>
    internal static bool Is(IntegrationStrategyKind kind) => kind is IntegrationStrategyKind.BayerDrizzle or IntegrationStrategyKind.TilePipelinedDrizzle;

    private readonly IntegrationCostModel _costs;
    private readonly int _minFrameCount;

    public DrizzleStrategy(IntegrationCostModel? costs = null, int minFrameCount = AutoSelectMinFrameCount)
    {
        _costs = costs ?? new IntegrationCostModel();
        _minFrameCount = minFrameCount;
    }

    public IntegrationStrategyKind Kind => IntegrationStrategyKind.BayerDrizzle;

    /// <summary>Phase-1 drizzle at scale=10 is roughly forward-bilinear --
    /// fidelity is comparable to <see cref="InRamAllFramesStrategy"/> (1.00)
    /// on Bayer inputs that would otherwise be debayered. We score it lower
    /// (0.92), which ranks it against the other drizzle alone: where one of the two can
    /// run, the selector asks no strategy that demosaics.</summary>
    public double FidelityScore => 0.92;

    public bool SupportsLiveStacking => false;

    /// <summary>Canvas planes per channel a rejecting drizzle target of <paramref name="frames"/> frames holds: flux and weight, the statistics pass's three
    /// moments and its slope, the standard error's (<see cref="DrizzleScatter.PlanesPerChannel"/>), where its light comes from (<see cref="DrizzlePlaces.PlanesPerChannel"/>), and four more where a cell
    /// is judged with its neighbours (<see cref="DrizzleClip.WithNeighbours"/>): what it got by itself, and the three moments of all frames but the one that is judged.</summary>
    internal static int PlanesPerChannel(int frames) => 6 + DrizzleScatter.PlanesPerChannel + DrizzlePlaces.PlanesPerChannel + (frames < DrizzleClip.LeastForACellAlone ? 4 : 0);

    /// <summary>
    /// The largest share of its cells that may hang on one photosite (<see cref="DrizzleFeed.ThinShare"/>) for a mosaic to be drizzled without being asked for.
    /// </summary>
    /// <remarks>
    /// A demosaic has every colour of every cell in every frame, and repairs the known defects before it (#453), so a night that did not move is the demosaic's. Until January 2027 the question was how many
    /// of the frames show the sky in one place, at most 0.4 of them. It refused what a drizzle does well: of drawn nights of 5 to 12 frames, each dithered by 3 px root mean square, it let
    /// 25 to 56 in 100 pass, and by 1.5 px at most 4, where 94 to 100 and 78 to 100 have no cell that hangs on one photosite.
    /// </remarks>
    public const float MostThinlyCovered = 0.01f;

    /// <summary>
    /// The furthest beside its middle that a cell's red and blue may come from (<see cref="DrizzleFeed.OffMiddle"/>), px, for a mosaic to be drizzled without being asked for. Too few frames, or
    /// too little moved, are demosaiced (<see cref="StackingOptions.DefaultDebayer"/>).
    /// </summary>
    /// <remarks>
    /// Each cell's light is put back to its middle (<see cref="DrizzlePlaces"/>), and what that leaves grows with this distance. Drawn stars with the places of 29 nights' frames look as they should up to 0.31, and from
    /// 0.36 on have single pixels of another colour at their edges; before the cells were put back that began at 0.3, and the limit was 0.25. By the numbers red is off by 1.4 % of a star's peak from 0.25 to 0.35 and by 2.1 %
    /// beyond, and one demosaiced by held MHC by 1.7 and 2.1 %, whose stars are too bright besides, by 2 to 9 % in green and less in red and blue, which a drizzle's never are. Of the archive's nights of 5 lights and more
    /// through a colour camera 65 of 68 lie under it. Frames dithered by 3 px do in 73 of 100 nights of 5, in 94 of 8 and in 98 of 10.
    /// </remarks>
    public const float MostOffMiddle = 0.35f;

    /// <summary>Whether frames that feed the cells so are too few, or were moved too little, for a drizzle that nobody asked for.</summary>
    internal static bool IsPoorlyFed(DrizzleFeed feed) => feed.ThinShare > MostThinlyCovered || feed.OffMiddle > MostOffMiddle;

    /// <summary>Why a drizzle does not build this stack by itself: what its frames would leave of the picture; null where they feed its cells well, or nobody asked.</summary>
    internal static string? FeedReason(IntegrationStrategyKind kind, IntegrationProbe probe) => probe.Feed switch
    {
        { ThinShare: > MostThinlyCovered } feed => string.Create(CultureInfo.InvariantCulture,
            $"{kind} needs frames that were moved from one to the next ({100 * feed.ThinShare:0.#} % of the red and blue would come from one photosite alone, at most {100 * MostThinlyCovered:0.#} % may), or a defect leaves a hole"),
        { OffMiddle: > MostOffMiddle } feed => string.Create(CultureInfo.InvariantCulture,
            $"{kind} needs more frames, or frames that were moved further (a pixel's red and blue would come from {feed.OffMiddle:0.00} px beside it, at most {MostOffMiddle:0.00} may), or stars get pixels of other colours"),
        _ => null,
    };

    public StrategyFit Evaluate(IntegrationProbe probe, ResourceBudget budget)
    {
        // RAM profile: flux + weight planes are both canvas-sized at 3
        // channels (drizzle ignores ChannelCount and always emits RGB), plus
        // one in-flight calibrated 1-channel raw frame. No N-scaling on the
        // accumulators -- streaming drizzle holds everything full-canvas.
        // A rejecting drizzle (every run the pipeline hands a rejector, i.e. 5 frames and up, which is
        // what a drizzle takes too) also holds the statistics pass's three moment planes and the slope plane
        // derived from them beside the output pair, the standard error's (DrizzleScatter) and its light's places
        // (DrizzlePlaces), so eleven planes per channel, or fifteen of few frames, not two (PlanesPerChannel).
        var fluxWeightBytes = (long)probe.CanvasWidth * probe.CanvasHeight * 3 * sizeof(float) * PlanesPerChannel(probe.FrameCount);
        var inFlightRam = (long)probe.FrameWidth * probe.FrameHeight * sizeof(float); // 1-channel calibrated bayer
        var ram = fluxWeightBytes + inFlightRam;

        // CanRun gate: drizzle dispatches Bayer samples by physical filter
        // position, so it's RGGB-only. Below MinFrameCount nothing finds an
        // outlier, and frames that hardly moved feed a cell of R or B from
        // one photosite, a hole where that is a defect -- worse than just
        // running the standard path with its interpolation. Selector gates
        // both off rather than surfacing the problem post-hoc.
        if (probe.SensorType != SensorType.RGGB)
        {
            return new StrategyFit(
                CanRun: false,
                EstimatedRamBytes: ram,
                EstimatedDiskBytes: 0,
                EstimatedDuration: TimeSpan.Zero,
                Rationale: $"BayerDrizzle requires SensorType.RGGB (got {probe.SensorType})");
        }
        if (probe.FrameCount < _minFrameCount)
        {
            return new StrategyFit(
                CanRun: false,
                EstimatedRamBytes: ram,
                EstimatedDiskBytes: 0,
                EstimatedDuration: TimeSpan.Zero,
                Rationale: $"BayerDrizzle needs >= {_minFrameCount} matched frames (got {probe.FrameCount})");
        }
        if (FeedReason(Kind, probe) is { } poorlyFed)
        {
            return new StrategyFit(CanRun: false, EstimatedRamBytes: ram, EstimatedDiskBytes: 0, EstimatedDuration: TimeSpan.Zero, Rationale: poorlyFed);
        }
        if (ram > budget.AllowedRam(probe))
        {
            return new StrategyFit(
                CanRun: false,
                EstimatedRamBytes: ram,
                EstimatedDiskBytes: 0,
                EstimatedDuration: TimeSpan.Zero,
                Rationale: $"BayerDrizzle flux+weight planes ({Format.GB(ram)}) exceed budget ({Format.GB(budget.AllowedRam(probe))})");
        }

        // Wall-time = load+calibrate (every frame, full source) + forward-
        // project (every frame, full source, ~4 cells per pixel), TWICE, since a rejecting drizzle
        // (every run of 5 frames or more) projects once for the moments and once to deposit what
        // passes the clip. No debayer and no warp; those phases are replaced by the drizzle deposit
        // + final divide.
        var loadCalibrate = _costs.LoadAndCalibrateAllFrames(probe);
        var projectMs = 2.0 * probe.FrameWidth * probe.FrameHeight * probe.FrameCount * _costs.CpuNsPerDrizzleProjectPixel / 1e6;
        var eta = loadCalibrate + TimeSpan.FromMilliseconds(projectMs);

        return new StrategyFit(
            CanRun: true,
            EstimatedRamBytes: ram,
            EstimatedDiskBytes: 0,
            EstimatedDuration: eta,
            Rationale: $"drizzle forward-project (no debayer; flux+weight {Format.GB(ram)})");
    }

    public async ValueTask<IntegrationResult> RunAsync(IntegrationJob job, CancellationToken ct)
        => (await RunSubsetsAsync(job, [new DrizzleSubset(default, job.Options.Rejector)], ct))[0];

    /// <summary>
    /// Several drizzle integrations over one stream of frames, in ONE pair of passes: each frame is
    /// loaded, calibrated and prepared once per pass and deposited into every <see cref="DrizzleSubset"/>
    /// that lists it. What the dataset bake builds per session (the master, its two halves, each pier
    /// side and its halves) used to be up to nine integrations, each streaming its frames from the
    /// archive twice; now it is two streams whatever the number of targets.
    /// </summary>
    /// <remarks>
    /// <para><b>Each target is exactly the integration <see cref="RunAsync"/> would have run on its own
    /// frames</b>, bit for bit: its own accumulators, its own statistics, its own clip (the rejector,
    /// and so the thresholds, depend on the target's frame count), its own first-frame metadata, and its
    /// frames deposited in the same order. Only the loading is shared, and which blocks of the canvas say
    /// nothing of the sky (<see cref="LocalSky.SteepBlocks"/>, a giant star's): the stream's first frame
    /// that reaches one says so for every target. A half-master pair judged
    /// against the master's statistics would no longer be independent of the other half, which is the
    /// property N2N training needs from it; this keeps them independent.</para>
    /// <para><b>Several frames are prepared at once and deposited one after the other in the stream's order</b>
    /// (<see cref="SideBySide"/>, <see cref="IntegrationJob.FramesAtOnce"/>), so every cell's sums are formed as
    /// they are with one at a time, bit for bit. What is read off a frame in the first pass (its colours'
    /// medians, its own sky) is kept for the second, which only loads it again. Every deposit is split across canvas
    /// strips in parallel (<see cref="DrizzleKernel"/>), which is also bit-identical to the serial deposit.</para>
    /// </remarks>
    /// <param name="subsets">Targets, in the order the results come back. A target's frames are
    /// ascending indices into <paramref name="job"/>'s frames (<see cref="IntegrationJob.RawBayerFrameAt"/>)
    /// stream; a default array means every frame.</param>
    public async ValueTask<ImmutableArray<IntegrationResult>> RunSubsetsAsync(
        IntegrationJob job, IReadOnlyList<DrizzleSubset> subsets, CancellationToken ct)
    {
        if (job.RawBayerFrameAt is not { } frameAt)
        {
            throw new InvalidOperationException(
                "DrizzleStrategy needs IntegrationJob.RawBayerFrameAt; the pipeline " +
                "wires this on only when --strategy BayerDrizzle is selected.");
        }

        var options = job.DrizzleOptions ?? new DrizzleOptions();
        if (options.OutputScale != DrizzleOptions.OutputScalePhase1)
        {
            throw new NotSupportedException(
                $"DrizzleOptions.OutputScale={options.OutputScale} is Phase 2; " +
                $"Phase 1 only supports OutputScale={DrizzleOptions.OutputScalePhase1} (1.0x grid).");
        }

        var canvasW = job.CanvasWidth;
        var canvasH = job.CanvasHeight;
        if (canvasW <= 0 || canvasH <= 0)
        {
            throw new InvalidOperationException(
                $"DrizzleStrategy needs CanvasWidth/Height on the job (got {canvasW}x{canvasH}); " +
                "the pipeline computes these from the union-BB transform set.");
        }

        if (subsets.Count == 0)
        {
            throw new ArgumentException("No drizzle targets to integrate.", nameof(subsets));
        }

        var halfP = options.Pixfrac * 0.5f;
        DrizzleClip?[] clips = [.. subsets.Select(subset => DrizzleClip.From(subset.Rejector, subset.Frames.IsDefault ? job.ExpectedFrameCount : subset.Frames.Length))];
        if (job.Card is { } card)
        {
            if (Array.Exists(clips, static clip => clip is { WithNeighbours: true }))
            {
                // No fault of the card's, so it stops nobody who asked for it, as a stack that is demosaiced does not. Such a stack takes seconds.
                job.Logger?.Log(job.CardOnly ? LogLevel.Warning : LogLevel.Information,
                    "  [drizzle] added up by the processor: with fewer than {Least} frames a cell is judged together with its neighbours, which {Card} does not do", DrizzleClip.LeastForACellAlone, card.Name);
            }
            else if (card.TryDrizzle(canvasW, canvasH, halfP, clips, out var whyNot) is { } onTheCard)
            {
                using (onTheCard)
                {
                    try
                    {
                        job.Logger?.LogInformation("  [drizzle] added up on {Card}", card.Name);
                        return await AddUpAsync(job, frameAt, subsets, clips, onTheCard, ct);
                    }
                    catch (DrizzleAdderException ex) when (!job.CardOnly)
                    {
                        job.Logger?.LogWarning(ex, "  [drizzle] {Card} gave up, so the processor starts over", card.Name);
                    }
                }
            }
            else if (job.CardOnly)
            {
                throw new InvalidOperationException($"{card.Name} cannot add this stack up: {whyNot}");
            }
            else
            {
                job.Logger?.LogInformation("  [drizzle] added up by the processor: {Card} has {WhyNot}", card.Name, whyNot);
            }
        }

        using var processor = new ProcessorDrizzle(canvasW, canvasH, halfP, clips);
        return await AddUpAsync(job, frameAt, subsets, clips, processor, ct);
    }

    /// <summary>The two passes over the frames, whoever adds them up.</summary>
    private static async Task<ImmutableArray<IntegrationResult>> AddUpAsync(
        IntegrationJob job, Func<int, CancellationToken, Task<RawBayerFrame>> frameAt, IReadOnlyList<DrizzleSubset> subsets, DrizzleClip?[] clips, IDrizzleAdder adder, CancellationToken ct)
    {
        var options = job.DrizzleOptions ?? new DrizzleOptions();
        var (canvasW, canvasH) = (job.CanvasWidth, job.CanvasHeight);
        // Per-frame, per-CFA-COLOUR normalisation -- the same mechanism every other integration
        // strategy applies (Integrator / TilePipelinedStrategy normalise each of a debayered frame's
        // R/G/B planes independently via Normalizer.ComputeStats' per-ChannelCount loop), now here
        // too via Normalizer.ComputeCfaStats/ApplyCfa: Red, Green and Blue photosites are each mapped
        // onto job.Options.NormalizationTarget with their OWN scale before deposit. A raw Bayer plane
        // is ChannelCount=1 (three colours sharing one array), so the per-channel discretion every
        // other strategy gets for free needs the CFA traversal instead.
        //
        // A single WHOLE-FRAME scalar (the first version of this fix, "fix(stacking): drizzle
        // normalises per frame") is not enough: it is dominated by green (2x the photosites of red or
        // blue) and cannot follow a per-colour sky drift -- measured on a real session, G background
        // fell 46% while R/G and B/G held within ~3%, a small but real chromatic drift the pooled
        // scalar cannot see. Combined with drizzle's uneven per-CFA-phase deposit weighting (measured
        // 13-30% per-frame variance -- see DrizzleKernel/StackingPipeline comments and
        // docs/architecture/stacking-render-pipeline.md), that residual per-colour drift still baked a
        // phase-locked colour bias into the master, just a smaller one than the unnormalised original.
        // Falls back to the previous unnormalised behaviour (scale by the frame's own UnitScaleDivisor
        // at the very end) only when a caller explicitly disables normalisation.
        //
        // This DOES change matched-star R/G, B/G colour ratios substantially relative to an unfixed or
        // single-scalar master (measured ~3.7x, ~1.6x) -- checked deliberately, and it is expected, not
        // a regression: a per-colour scale divides every pixel of that colour (star included) by that
        // colour's own sky level, which is exactly what Integrator/TilePipelinedStrategy's EXISTING
        // per-channel normalisation already does to every debayered master (confirmed: it washes
        // RgbBayerSyntheticFixture's R/G/B medians to EXACTLY 1.0000, not the raw gain ratio). Raw
        // camera colour was never meant to survive integration on EITHER path -- SPCC restores it
        // afterward, against real Gaia photometry, on the finished master. See
        // docs/architecture/stacking-render-pipeline.md § 1 for the full comparison.
        //
        // The scale is the frame's sky's only where nothing better is known. Where the frames' stars were compared (RawBayerFrame.Contrast),
        // each colour's sky goes onto the target by an offset and what stands over it by the scale that makes the stars alike: a sky that
        // fell over the night gave the later frames more contrast, and a bright nebula came out as a grid of dots (SharedContrast).
        var applyNormalization = job.Options.ApplyNormalization;
        var normalizationTarget = job.Options.NormalizationTarget;
        // Bad-pixel mask is 1-channel (the raw Bayer plane is 1-channel
        // pre-debayer). We pick the first channel of the mask -- callers
        // wiring a multi-channel mask onto a Bayer drizzle producer
        // either have a bug or are mosaicking. Either way, channel 0 is
        // the right read for our raw CFA input.
        BitMatrix? defects = job.BadPixelMask is { Length: > 0 } masks ? masks[0] : null;

        // Outlier rejection, from the rejector the pipeline built for each target. Drizzle used to
        // ignore it ("no kappa-sigma rejection by design", on the grounds that coverage weight is the
        // natural mask), which confused two questions: weight says whether any frame covered a cell,
        // rejection says whether THIS frame's sample there is an outlier. A satellite or airplane
        // trail has full coverage and is an outlier, so every one in a drizzled session reached its
        // master (the Omega Cen 2024-02-16 gallery card carried an airplane through the cluster).
        // With a clip, the frames are loaded TWICE: once to accumulate each cell's moments, once
        // to deposit only the samples that pass against the rest of their cell. See DrizzleClip.
        var targets = new Target[subsets.Count];
        for (var t = 0; t < targets.Length; t++)
        {
            targets[t] = new Target(t, subsets[t], clips[t]);
        }

        var shares = new List<DrizzleShare>(targets.Length);
        var frameIndex = 0;
        // A tick per frame in each pass, so the strip moves through a drizzle as it does through the staged strategies.
        var swStrat = Stopwatch.StartNew();
        var n = job.ExpectedFrameCount;
        // Each frame's own local sky, which its photosites are deposited less of (LocalSky): a target's master is
        // given back what its own frames' come to. Read in the first pass and used again in the second.
        var skies = new List<LocalSky>(n);
        var steep = options.LeavesSteepBlocksOut ? new LocalSky.SteepBlocks() : null;
        // What puts a frame's photosites on the stack's level, its sky with it: found in the first pass, and the second one's too.
        var levels = new OntoTheLevel[n];
        // The targets' planes are in memory by now, so what is free is what the frames under way may take. The canvas stands for a frame here: it is never the smaller by much.
        var atOnce = job.FramesAtOnce ?? FramesAtOnce(canvasW, canvasH, Environment.ProcessorCount, MemoryBudget.Current.FreeBytes);
        int[] stream = [.. Enumerable.Range(0, n)];
        await foreach (var read in SideBySide.SelectAsync(stream, atOnce, ReadAsync, ct))
        {
            ct.ThrowIfCancellationRequested();
            var frame = read.Frame;
            // Here and not beside the reading, for the first frame that reaches a giant star's block says for all whether it is read (SteepBlocks).
            var sky = read.Sky is { } blocks ? LocalSky.Of(blocks, steep) : null;
            if (sky is not null)
            {
                skies.Add(sky);
            }
            levels[frameIndex] = new OntoTheLevel(read.Whole, sky);
            shares.Clear();
            for (var t = 0; t < targets.Length; t++)
            {
                if (targets[t].Takes(frameIndex))
                {
                    targets[t].Observe(frame);
                    shares.Add(new DrizzleShare(t, clips[t] is null ? DrizzleSums.Everything : DrizzleSums.Moments, defects));
                }
            }
            // The whole frame over the whole canvas. The kernel handles the chunked hot-pixel-mask fast path internally so the streaming drizzle and the tile-pipelined variant share one deposit
            // implementation -- a previous version inlined the loop here and diverged subtly from the half-pixel convention in the warp path, producing dumbbell stars in combined-pier-flip output.
            adder.Add(Added(frame, frameIndex), shares);
            frame.RawCfa.Release();

            frameIndex++;
            job.Progress?.Report(new IntegrationProgress(IntegrationPhase.LoadingFrames, frameIndex, n, swStrat.Elapsed));
        }

        foreach (var target in targets)
        {
            target.EndPass(frameIndex);
        }

        if (Array.Exists(clips, static clip => clip is not null))
        {
            adder.EndMoments();
            foreach (var target in targets)
            {
                target.ReadBlocked(skies);
            }
            frameIndex = 0;
            // Only loaded again: its level and its sky are known.
            await foreach (var frame in SideBySide.SelectAsync(stream, atOnce, frameAt, ct))
            {
                ct.ThrowIfCancellationRequested();
                shares.Clear();
                for (var t = 0; t < targets.Length; t++)
                {
                    if (!targets[t].Takes(frameIndex) || clips[t] is null)
                    {
                        continue;
                    }

                    // Where something stands before this frame's sky, none of it (SkyClip): its photosites there are masked.
                    var blocked = targets[t].Blocked is { } sky && sky.Touches(targets[t].At)
                        ? skies[frameIndex].LeftOut(frame.RawCfa, sky, targets[t].At, defects)
                        : defects;
                    shares.Add(new DrizzleShare(t, DrizzleSums.Clipped, blocked));
                }
                if (shares.Count > 0)
                {
                    adder.Add(Added(frame, frameIndex), shares);
                }
                frame.RawCfa.Release();

                frameIndex++;
                job.Progress?.Report(new IntegrationProgress(IntegrationPhase.Integrating, frameIndex, n, swStrat.Elapsed));
            }
        }

        job.Progress?.Report(new IntegrationProgress(IntegrationPhase.Finalizing, 0, 1, swStrat.Elapsed));
        var results = ImmutableArray.CreateBuilder<IntegrationResult>(targets.Length);
        for (var t = 0; t < targets.Length; t++)
        {
            results.Add(targets[t].Finalise(adder.End(t), applyNormalization, canvasW, canvasH, skies));
        }
        return results.MoveToImmutable();

        DrizzleFrame Added(RawBayerFrame frame, int index) => new(frame.RawCfa, levels[index], frame.Place, PatternOf(frame), frame.ColourShifts) { Defects = defects };

        // One frame loaded, and what the first pass reads off it: how its colours come onto the stack's level, and its own sky
        // place by place. It looks at no other frame, so several are read at once.
        //
        // Nothing is written into the frame, nor beside it: the level and the sky are taken as each photosite is deposited
        // (OntoTheLevel), before the deposit exactly like TilePipelinedStrategy normalises its debayered-but-not-yet-warped frame.
        // The medians are whole-frame (there is no canvas-space StatsRect to restrict to here -- the raw CFA plane is still in
        // SOURCE coordinates, pre-warp), and per CFA colour (not the pooled whole-plane scalar) -- see the comment above.
        // Unnormalised, the sky still has to agree across frames at every phase, so a caller that keeps the linear scale (the
        // dataset bake) shifts each colour onto one reference sky.
        async Task<FrameRead> ReadAsync(int index, CancellationToken token)
        {
            var frame = await frameAt(index, token);
            var pattern = PatternOf(frame);
            var whole = applyNormalization
                ? frame.Contrast is { } contrast
                    ? CfaLevel.AtContrast(Normalizer.ComputeCfaStats(frame.RawCfa), contrast, normalizationTarget, pattern)
                    : CfaLevel.Normalised(Normalizer.ComputeCfaStats(frame.RawCfa), normalizationTarget, pattern)
                : job.Options.DrizzleSkyReference is { } skyReference
                    ? CfaLevel.OnReference(Normalizer.ComputeCfaStats(frame.RawCfa), skyReference, pattern)
                    : CfaLevel.Unchanged;
            // That is the sky of the whole frame. What it did in one place of it (a gradient that turned, haze) would still
            // reach the rows this frame feeds and not the next ones, so each place is levelled by its own (LocalSky).
            return new FrameRead(frame, whole, options.LevelsLocalSky
                ? LocalSky.Read(frame.RawCfa, whole, pattern, frame.Place, frame.ColourShifts, canvasW, canvasH)
                : null);
        }

        // Bayer dispatch is direct: sensor pixel (ySrc, xSrc) has a
        // fixed physical Bayer color set by the sensor's filter array
        // -- the mount's pointing orientation doesn't change which
        // colour each pixel measured. The registration transform
        // handles the spatial mapping to canvas; the channel
        // assignment stays in sensor coordinates. (A previous
        // commit added an "M11 < 0 means flipped, swap BayerOffset"
        // path here -- that was incorrect and caused R/B channel
        // miscoloring in regions only post-flip frames covered.
        // Streaks seen in combined-flip drizzle masters come from
        // sub-pixel registration residual across the flip, not from
        // Bayer dispatch; the fix for those is per-frame
        // astrometric refinement, not a pattern swap.)
        static int[,] PatternOf(RawBayerFrame frame)
        {
            var meta = frame.RawCfa.ImageMeta;
            return meta.SensorType.GetBayerPatternMatrix(meta.BayerOffsetX, meta.BayerOffsetY);
        }
    }

    /// <summary>
    /// How many frames are under way at once: as many as <see cref="StackingPipeline.LightsAtOnce"/> says, but never fewer than two, the one depositing and the one prepared
    /// behind it. <see cref="SideBySide"/> starts the next item only when it is asked, so with one nothing would be loaded while a frame deposits.
    /// </summary>
    internal static int FramesAtOnce(int width, int height, int processors, long freeBytes)
        => Math.Max(2, StackingPipeline.LightsAtOnce(width, height, processors, freeBytes));

    /// <summary>One frame of the first pass, and what was read off it before it is deposited: its colours' <paramref name="Whole"/> level, and its blocks' <paramref name="Sky"/> (null
    /// where the frames are not levelled place by place).</summary>
    private readonly record struct FrameRead(RawBayerFrame Frame, CfaLevel Whole, LocalSky.Readings? Sky);

    /// <summary>One integration of a fused run: its accumulators, statistics, clip, and first-frame
    /// metadata, exactly the state <see cref="RunAsync"/> keeps for its one integration.</summary>
    private sealed class Target(int index, DrizzleSubset subset, DrizzleClip? clip)
    {
        private readonly ImmutableArray<int> _frames = subset.Frames;
        private int _cursor;
        private int _taken;
        private ImageMeta? _refMeta;
        private float _sourceMaxValue = 1.0f;
        // The first frame's pedestal, which an UNNORMALISED drizzle keeps in its data (every sample is
        // divided by sourceMaxValue and nothing is subtracted), so the master states it in those units.
        private float _sourcePedestal;
        private int _frameCount;

        /// <summary>Where this target's own frames are left out because something stands before their sky, or null for nowhere.</summary>
        public SkyClip? Blocked { get; private set; }

        /// <summary>The place among this target's own frames of the one it took last in this pass.</summary>
        public int At => _taken - 1;

        /// <summary>Reads <see cref="Blocked"/> off every streamed frame's local sky, at the clip's own thresholds.</summary>
        public void ReadBlocked(IReadOnlyList<LocalSky> skies)
            => Blocked = clip is { } test && skies.Count > 0 ? LocalSky.ClipOf(skies, Own(skies.Count), test.LowSigma, test.HighSigma) : null;

        /// <summary>The streamed frames that are this target's, of <paramref name="streamed"/>.</summary>
        private IReadOnlyList<int> Own(int streamed) => _frames.IsDefault ? [.. Enumerable.Range(0, streamed)] : _frames;

        /// <summary>Whether frame <paramref name="frameIndex"/> of the stream belongs to this target.
        /// Called once per frame, in stream order.</summary>
        public bool Takes(int frameIndex)
        {
            if (_frames.IsDefault)
            {
                _taken++;
                return true;
            }

            if (_cursor < _frames.Length && _frames[_cursor] == frameIndex)
            {
                _cursor++;
                _taken++;
                return true;
            }

            return false;
        }

        /// <summary>First-pass bookkeeping for a frame this target takes.</summary>
        public void Observe(RawBayerFrame frame)
        {
            if (_refMeta is null)
            {
                _refMeta = frame.RawCfa.ImageMeta;
                // UnitScaleDivisor, not MaxValue: the canonical [0, 1] divisor, which prefers a
                // DECLARED full scale (ImageMeta.SensorFullScaleAdu, i.e. a FITS SATURATE card) over
                // the frame's own observed peak. A no-op for raw subs, which declare nothing and fall
                // back to the peak exactly as before. It matters for a frame whose peak is not its
                // full scale -- a per-frame starless plate, whose brightest pixel was a star that has
                // been removed, so its peak understates its scale by ~7x.
                _sourceMaxValue = frame.RawCfa.UnitScaleDivisor;
                _sourcePedestal = frame.RawCfa.Pedestal;
            }
            _frameCount++;
        }

        /// <summary>After a pass: every frame the target named must have been in the stream. Rewinds
        /// for the next pass.</summary>
        public void EndPass(int streamLength)
        {
            if (!_frames.IsDefault && _cursor != _frames.Length)
            {
                throw new ArgumentException(
                    $"Drizzle target {index} names frame {_frames[_cursor]}, past the {streamLength} the stream produced (or out of order).");
            }
            _cursor = 0;
            _taken = 0;
        }

        /// <summary>The target's master, made of <paramref name="planes"/> in place; <paramref name="skies"/> are the streamed frames' local skies (empty where they were
        /// not levelled); what this target's own frames' come to is given back to it.</summary>
        public IntegrationResult Finalise(DrizzlePlanes planes, bool applyNormalization, int canvasW, int canvasH, IReadOnlyList<LocalSky> skies)
        {
            // Per-channel flux sum + per-channel coverage-weight sum. The final master cell value is flux/weight;
            // cells with weight=0 land as NaN to mark uncovered regions. 3 channels (R, G, B) baked in -- drizzle
            // on a non-RGGB sensor isn't meaningful and is gated out upstream.
            var (flux, weight) = (planes.Flux, planes.Weight);
            if (Blocked is { } blocked)
            {
                planes.Moments?.FillEmpty(flux, weight, blocked, firstRow: 0);
            }
            if (_frameCount == 0 || _refMeta is not { } refMeta)
            {
                throw new InvalidOperationException($"DrizzleStrategy received zero frames for target {index}.");
            }

            // Final divide -- master[c, y, x] = flux / weight, NaN where weight is zero. The kernel
            // helper mutates flux in place and returns the covered-cell count for the coverage-rate
            // stat. Shared with TilePipelinedDrizzleStrategy so the post-processing path is identical
            // regardless of memory layout. When normalisation ran, every deposited sample already sits
            // near [0, 1] (median ~= normalizationTarget) -- dividing by sourceMaxValue here as well
            // would double-scale, so invMax is the identity in that case; it only falls back to the raw
            // ADU-to-unit conversion when a caller explicitly disabled normalisation.
            var invMax = applyNormalization
                ? 1f
                : _sourceMaxValue > 0f ? 1f / _sourceMaxValue : 1f;
            var totalCells = (long)canvasH * canvasW * 3;
            // Before the divide, which turns the kept flux into the master in place: the error needs the kept sums.
            // Only a rejecting drizzle has the statistics pass that its scatter is centred on, so an unclipped one (under
            // five frames, which a drizzle runs at only when it is told to) reports none.
            var standardError = planes.Scatter is { } scatter
                ? StandardErrorPlane.FromPlanes(scatter.StandardError(weight, invMax), refMeta)
                : null;
            var coveredCells = DrizzleKernel.FinaliseDivide(flux, weight, invMax, canvasH, canvasW);
            // Before the sky's level comes back on: that is worked out for each cell's middle as it is.
            planes.Places.PutBack(flux, weight);
            if (skies.Count > 0)
            {
                LocalSky.LevelOf(skies, Own(skies.Count)).AddTo(flux, invMax);
            }

            var master = IntegratedMaster.Labelled(new Image(
                data: flux,
                bitDepth: BitDepth.Float32,
                maxValue: 1.0f,
                minValue: 0f,
                pedestal: _sourcePedestal * invMax,
                imageMeta: refMeta), normalised: applyNormalization, onUnitScale: !applyNormalization);

            // Coverage map doubles as the rejection map: per-channel weight
            // accumulated; low-coverage cells are effectively "rejected" by
            // having less signal contribute to their average. We do NOT divide
            // weight by the number of frames here -- the raw weight sum is
            // more informative for QA (a cell with weight=10.0 saw 10 unit-
            // drops; weight<1.0 is suspiciously under-covered).
            var coverageMap = CoveragePlane.FromDrizzleWeights(weight, refMeta);

            // Drizzle's outlier rejection is per SAMPLE, not per output cell (see DrizzleClip), so it
            // has no per-cell rejection fraction to put here and reports its count separately
            // (DrizzleRejectedDeposits). The IntegrationResult rejection fields carry coverage instead:
            //   TotalRejections    -> uncovered (weight==0) cells on the canvas
            //   RejectionMap       -> per-channel coverage weight buffer
            //   MeanRejectionRate  -> fraction of canvas cells uncovered
            // This piggybacks on the existing IntegrationFitsWriter contract:
            // the writer emits the rejection-map FITS when TotalRejections > 0,
            // which is exactly what we want -- the coverage map only lands on
            // disk when there are actually holes worth inspecting. A well-
            // dithered run with full coverage drops the side-car file entirely.
            var uncovered = totalCells - coveredCells;
            // Drizzle rejects per sample, so it has no per-cell rejection fraction to report. Its
            // accumulated per-pixel weight is coverage and says so by WHERE it is put, rather than by a
            // flag on a field named for the other thing; the clip's own count travels beside it.
            return new IntegrationResult(
                Master: master,
                RejectionMap: null,
                FrameCount: _frameCount,
                TotalRejections: uncovered,
                MeanRejectionRate: (double)uncovered / totalCells)
            {
                Coverage = coverageMap,
                DrizzleRejectedDeposits = planes.LeftOut,
                DrizzleTotalDeposits = planes.Judged,
                StandardError = standardError,
            };
        }
    }
}

/// <summary>One target of <see cref="DrizzleStrategy.RunSubsetsAsync"/>: which frames of the stream it
/// integrates (ascending indices; default means all), and the rejector its clip thresholds come from,
/// which depends on its own frame count (<c>StackingPipeline.BuildRejector</c>).</summary>
public readonly record struct DrizzleSubset(ImmutableArray<int> Frames, IPixelRejector? Rejector);

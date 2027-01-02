using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using TianWen.Lib.Geometry;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Calibration;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// A single raw light frame ready to be consumed tile-by-tile by
/// <see cref="TilePipelinedStrategy"/>. The strategy is responsible for
/// loading the FITS file, calibrating, debayering, and warping into the
/// output canvas; <see cref="TransformToCanvas"/> already accounts for the
/// per-group canvas-shift translation.
/// </summary>
/// <param name="Path">Absolute path to the raw light FITS file.</param>
/// <param name="TransformToCanvas">Affine that takes a (source x, y) and
/// maps to (canvas x, y). Composed by the orchestrator as
/// <c>transformToReference * canvasShift</c>.</param>
/// <param name="ColourShifts">How far this frame's red and blue sat from green, in source pixels, as the stacker's measure
/// pass read them from the frame's stars on the calibrated MOSAIC (#1993); a strategy that places the raw photosites itself
/// (drizzle) applies them per colour, so red and blue land on green. <c>default</c> (no shift) is every caller that never
/// measured.</param>
/// <param name="DemosaicedColourShifts">The same frame's offsets as they stand AFTER the stack's demosaic, read once by the measure
/// pass on the demosaiced frame (#1993): every colour demosaic pulls red and blue toward green, so the shift left in a debayered
/// plane is smaller than the mosaic's, and a strategy that warps debayered planes (<see cref="TilePipelinedStrategy"/>) must
/// remove what is left, not what the sky had. <c>default</c> when the frame was not read.</param>
public sealed record RawLightSource(
    string Path, Matrix3x2 TransformToCanvas, ChannelShifts ColourShifts = default, ChannelShifts DemosaicedColourShifts = default)
{
    /// <summary>Where the light lies on the canvas patch by patch, for one that lies bent, as in a mosaic; null where <see cref="TransformToCanvas"/> says it for all of it.</summary>
    internal LightPatches? Bent { get; init; }

    /// <summary>What brings the light to the contrast of its stack's others in a drizzle, and what it counts there; null where that is not known (<see cref="SharedContrast"/>).</summary>
    internal FrameContrast? Contrast { get; init; }
}

/// <summary>
/// Everything an <see cref="IIntegrationStrategy.RunAsync"/> implementation
/// needs to turn N registered + warped frames into a master.
/// </summary>
/// <param name="WarpedFrameAt">Makes one of the <paramref name="ExpectedFrameCount"/> frames by its number, warped to the union-BB canvas
/// (<see cref="IntegrationProbe.CanvasWidth"/> × <see cref="IntegrationProbe.CanvasHeight"/>);
/// the strategy is not responsible for warping. By number and not as a stream, because <b>several are asked for at once</b>
/// (<see cref="FramesUnderWay"/>), and each once a pass: the making of one looks at no other and writes nothing that another one reads. The
/// strategy OWNS what it is given and releases it once it has read it (the frame-ownership conventions on <see cref="Image"/>), so staged
/// strategies never hold all N in RAM.</param>
/// <param name="ExpectedFrameCount">How many frames there are.</param>
/// <param name="Options">Rejector + combiner + normalization knobs, same as
/// the existing <see cref="IntegrationOptions"/>.</param>
/// <param name="StagingDir">Directory the staged strategies may write to.
/// Created if absent; cleanup is the strategy's responsibility unless the
/// caller wants to inspect intermediate files.</param>
/// <param name="StatsRect">Per-frame normalisation stats are taken over this
/// rectangle (intersection of all warped frame footprints on the canvas).
/// Pass <see cref="PixelRect.Empty"/> to fall back to whole-frame stats.</param>
/// <param name="FrameFootprints">Per-frame non-NaN bounding boxes on the
/// canvas, by the frame's number as in <see cref="WarpedFrameAt"/>.
/// Used by the footprint <see cref="StagedStrategy"/> to write only the footprint
/// sub-region of each frame to disk; ignored by strategies that stage the
/// full canvas. <c>null</c> = fall back to full-canvas staging.</param>
/// <param name="RawLightSources">Per-frame raw FITS path + transform-to-canvas.
/// Used by <see cref="TilePipelinedStrategy"/> to bypass <see cref="WarpedFrameAt"/>
/// entirely -- the strategy loads, calibrates, debayers, and warps
/// per-tile from the raw FITS. <c>null</c> means the strategy can't run
/// (will throw NotImplementedException). Provided in the same frame order
/// as <see cref="WarpedFrameAt"/> numbers them, so per-frame stats lookups stay
/// consistent across strategies.</param>
/// <param name="Calibrator">Required by <see cref="TilePipelinedStrategy"/>
/// (or any future strategy that calibrates raw input). Other strategies
/// consume already-calibrated frames from the producer and ignore this.</param>
/// <param name="DebayerAlgorithm">Which debayer algorithm
/// <see cref="TilePipelinedStrategy"/> applies on the raw input. Other
/// strategies receive already-debayered frames from the producer and
/// ignore this.</param>
/// <param name="CanvasWidth">Output canvas width. Filled in by the
/// orchestrator from the same union-BB computation that drives
/// <see cref="WarpedFrameAt"/>. Used by <see cref="TilePipelinedStrategy"/>
/// and the drizzles to size their output buffer + tile grid, and by every
/// strategy to work out how many frames fit into memory at once
/// (<see cref="FramesUnderWay"/>). Those that are given warped frames take
/// the output's size from them, so 0 works there: one frame at a time.</param>
/// <param name="CanvasHeight">See <see cref="CanvasWidth"/>.</param>
public sealed record IntegrationJob(
    Func<int, CancellationToken, Task<Image>> WarpedFrameAt,
    int ExpectedFrameCount,
    IntegrationOptions Options,
    string StagingDir,
    PixelRect StatsRect,
    IReadOnlyList<PixelRect>? FrameFootprints = null,
    IReadOnlyList<RawLightSource>? RawLightSources = null,
    Calibrator? Calibrator = null,
    DebayerAlgorithm DebayerAlgorithm = DebayerAlgorithm.VNG,
    int CanvasWidth = 0,
    int CanvasHeight = 0,
    // Optional structured progress sink. Strategies report semantic events
    // (e.g. LoadingFrames 200/244) at natural checkpoints; the consumer
    // (test orchestrator today, GUI later) formats / throttles / computes
    // ETA. Status only, NOT a general logging channel -- use ILogger via
    // strategy constructor injection for warnings/debug/diagnostics.
    IProgress<IntegrationProgress>? Progress = null,
    // Optional master-canvas sink factory. Strategies that compose the
    // master via Integrator / StreamingIntegrator pass this through; null
    // (default) falls back to ArraySink (today's behaviour). Set by the
    // caller from IntegrationStrategySelector.Selection.Sink via
    // SinkFactories.Create when canvas size pressures the RAM budget.
    // Reject map stays ArraySink across the board -- it's 1-channel and
    // small, not the target of Phase 10's mmap optimisation.
    Func<int, int, int, IIntegrationSink>? MasterSinkFactory = null,
    // Optional diagnostic sink for per-frame intermediates (--save-calibrated /
    // --save-normalized). Null (default) writes nothing, which is the behaviour every
    // existing caller gets. Strategies pass it into RawLightDecoder.DecodeCalibrate.
    IntermediateFrameWriter? Intermediates = null,
    // Raw-CFA producer for DrizzleStrategy ONLY. Loads one of the ExpectedFrameCount
    // frames by its number: a calibrated 1-channel Bayer plane + its source->canvas
    // affine; the strategy applies the transform itself (forward, no inversion) when
    // projecting drops onto the output grid. By number and not as a stream, because
    // SEVERAL ARE ASKED FOR AT ONCE, and each once a pass: a load looks at no other
    // frame and writes nothing that another one reads. The strategy OWNS what it is given
    // and releases it once it is added up (frame-ownership conventions on Image). Other strategies leave this null
    // and ask WarpedFrameAt instead. Kept separate (rather than overloading
    // WarpedFrameAt) so the contracts stay distinct and a misuse would
    // surface as a NullReferenceException rather than as a silent
    // "we got 1-channel where 3-channel was expected" miscompare.
    Func<int, CancellationToken, Task<RawBayerFrame>>? RawBayerFrameAt = null,
    // Drizzle parameters (pixfrac, output scale, min frame count). Only
    // read by DrizzleStrategy; other strategies ignore. Null means the
    // strategy receives DrizzleOptions defaults if it runs at all.
    DrizzleOptions? DrizzleOptions = null,
    // Per-channel mask of the sensor's defective photosites, on the raw frame, built upstream
    // from the masters and the lights (BadPixelDetection.BuildMaskFromMasters, BadPixelAccumulator).
    // A drizzle skips the flagged cells in its accumulation pass. TilePipelined repairs them from
    // their own colour's neighbours before it demosaics (BadPixelDetection.WithMaskedFromNeighbours,
    // #453); the other strategies take frames whose producer did that already (WarpedFrameAt,
    // FrameRegistration.AdoptOntoCanvasAsync).
    BitMatrix[]? BadPixelMask = null,
    // The resampling kernel every strategy that warps places its frames with (WarpedFrameAt's
    // producer applies it upstream; TilePipelined warps per strip and reads it here). Clamped
    // Lanczos-3 since 7.1; bilinear is every master built before R1, see WarpInterpolation.
    WarpInterpolation WarpInterpolation = WarpInterpolation.Lanczos3Clamped,
    // Optional diagnostics log for the strategies that debayer a frame themselves (TilePipelined): handed to
    // the debayer, which says at Debug when a frame's CFA gain was left at unity (#1991). Null says nothing.
    ILogger? Logger = null)
{
    /// <summary>The graphics card that adds a <see cref="DrizzleStrategy"/>'s frames up, to the processor's sums to the bit; null leaves it to the processor.</summary>
    public IGraphicsCard? Card { get; init; }

    /// <summary>Whether a <see cref="Card"/> that cannot do it ends the integration, for somebody asked for that card; the processor takes it over else.</summary>
    public bool CardOnly { get; init; }

    /// <summary>
    /// How many frames a strategy prepares at once; null is as many as this computer's processor and memory take (<see cref="StackingPipeline.LightsAtOnce"/>), for <see cref="DrizzleStrategy"/> never
    /// fewer than two (<see cref="DrizzleStrategy.FramesAtOnce"/>), for the others never more than <see cref="StackingPipeline.MostWholeFramesAtOnce"/>. Never a part of a result: the tests state it to show that.
    /// </summary>
    internal int? FramesAtOnce { get; init; }

    /// <summary>A warped frame's statistics, over <see cref="StatsRect"/> where there is one, else over all of it.</summary>
    internal NormalizationStats StatsOf(Image warped)
        => StatsRect.Width > 0 && StatsRect.Height > 0 ? Normalizer.ComputeStats(warped, StatsRect) : Normalizer.ComputeStats(warped);

    /// <summary>How many of <see cref="WarpedFrameAt"/>'s frames are under way at once where <paramref name="freeBytes"/> are free. One where the canvas is not stated, for nobody knows what a frame takes then.</summary>
    internal int FramesUnderWay(long freeBytes)
        => FramesAtOnce ?? (CanvasWidth > 0 && CanvasHeight > 0
            ? Math.Min(StackingPipeline.MostWholeFramesAtOnce, StackingPipeline.LightsAtOnce(CanvasWidth, CanvasHeight, Environment.ProcessorCount, freeBytes)) : 1);
}

/// <summary>
/// Coarse-grained pipeline phase reported by integration strategies. Phases
/// model the order user-visible work happens in, not internal strategy passes:
/// a strategy may visit the same phase multiple times (TilePipelined revisits
/// <see cref="LoadingFrames"/> on pass-2 cache misses) and may skip phases
/// it doesn't need.
/// </summary>
public enum IntegrationPhase
{
    /// <summary>Decoding raw FITS + calibration + debayer + per-frame stats.
    /// CompletedItems = frames decoded so far; TotalItems = frame count.</summary>
    LoadingFrames,

    /// <summary>Affine warp from source grid into the canvas grid.
    /// CompletedItems = frames or strips warped (strategy-specific);
    /// TotalItems = total to warp.</summary>
    Warping,

    /// <summary>Per-frame measures taken before the combine: the intensity normalization to the reference and each
    /// frame's drift blocks. CompletedItems = frames measured; TotalItems = frame count.</summary>
    Normalizing,

    /// <summary>Per-pixel rejection + combine into the master (potentially
    /// per-strip for tile-pipelined strategies). CompletedItems = strips
    /// integrated or chunks combined; TotalItems = total units.</summary>
    Integrating,

    /// <summary>Final master + rejection-map assembly. Usually a single
    /// event with CompletedItems = TotalItems = 1 just before return.</summary>
    Finalizing,
}

/// <summary>
/// One progress event from an integration strategy. Pure data; the consumer
/// is responsible for translating to log / UI / ETA inference. Elapsed is
/// wall-clock since the strategy started so the consumer can compute simple
/// linear-projection ETAs without each strategy carrying its own stopwatch.
/// </summary>
public sealed record IntegrationProgress(
    IntegrationPhase Phase,
    int CompletedItems,
    int TotalItems,
    TimeSpan Elapsed)
{
    /// <summary>
    /// The combine's ticks (<see cref="Integrator.Integrate"/>, <see cref="StreamingIntegrator.Integrate"/>: phase, done, of
    /// total) as <paramref name="progress"/>'s, timed from the strategy's start <paramref name="since"/>; null when nobody
    /// listens, so the combine counts nothing for no one.
    /// </summary>
    internal static Action<IntegrationPhase, int, int>? Ticks(IProgress<IntegrationProgress>? progress, System.Diagnostics.Stopwatch since)
        => progress is null ? null : (phase, done, total) => progress.Report(new IntegrationProgress(phase, done, total, since.Elapsed));
}

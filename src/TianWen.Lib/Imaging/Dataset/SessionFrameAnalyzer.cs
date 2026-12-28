using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Dataset;

/// <summary>
/// Per-frame quality measurement + session-relative gating for the dataset builder.
/// Measurement is calibrate → <see cref="Image.FindStarsAsync"/> on the pre-debayer image
/// → median PSF metrics (see <see cref="MeasureAsync"/> for why detection is pre-debayer;
/// this deliberately no longer mirrors the stacking pipeline, which still detects on a
/// colour-debayered channel), and
/// the gate decision is the existing pure <see cref="FrameQualityFilter"/> (MAD-based,
/// relative to the session's own median: absolute thresholds don't transfer across
/// focal lengths). One path, one implementation.
///
/// <para><b>Which metric actually discriminates</b> (measured on the reference archive's
/// 2026-02-20 hand-flagged bad frames vs a healthy 2026-02-16 session, same ASI533MC Pro on
/// a Samyang 135 f/2): <b>star count</b> is the load-bearing metric. On a fast refractor,
/// ellipticity is a near-constant of the optics (~0.56 median for both good AND bad frames, 
/// corner elongation), so it barely separates and an absolute ceiling would reject everything.
/// And HFD is <i>inverted</i> under transparency loss: clouded frames measure LOWER median HFD
/// (2.0 vs 2.8) because only bright, tight stellar cores survive detection. Transparency loss
/// shows up as a collapse in star count (bad median 1261 vs good p10 2671), which the
/// left-tail <see cref="FrameRejectReason.StarCountTooLow"/> check catches. HFD/ellipticity are
/// retained because other rigs/failure modes (defocus, tracking) do move them, but they are not
/// the discriminator for this archive's dominant failure mode.</para>
///
/// <para><b>What the gate cannot catch:</b> a per-frame PSF/transparency gate rejects frames that
/// are bad <i>for the reasons it measures</i>. Some hand-flagged bad frames are metrically
/// indistinguishable from good ones (normal star count, HFD, ellipticity); bad for reasons this
/// gate doesn't see (satellite trails, gradients, the last clear frame before clouds). Those
/// survive by design; catching them needs orthogonal detectors, not a tighter PSF threshold.</para>
/// </summary>
public static class SessionFrameAnalyzer
{
    /// <summary>A light with its measured PSF metrics and detected stars. The star list is
    /// retained so the registration stage never re-runs detection on gated frames.</summary>
    public sealed record AnalyzedFrame(FrameInfo Frame, FrameMetrics Metrics, StarList Stars)
    {
        /// <summary>What is darker on it than its darkest sky: a droplet on the sensor, or a cloud (<see cref="SensorDroplets.PatchesOn"/>).</summary>
        public DarkPatches Dark { get; init; } = DarkPatches.None;

        /// <summary>The part of its dark's warmth that it has (<see cref="DarkWarmth"/>); NaN where nothing says so.</summary>
        public float Warmth { get; init; } = float.NaN;
    }

    /// <summary>Gate outcome over one session: kept frames in input order + per-reject reasons.</summary>
    public sealed record GateResult(
        ImmutableArray<AnalyzedFrame> Kept,
        ImmutableArray<(AnalyzedFrame Frame, FrameRejectReason Reason)> Rejected,
        bool KeepFloorTriggered,
        FrameGateLimits Limits);

    /// <summary>
    /// Loads one light, applies calibration when masters are available, and measures star
    /// metrics. Returns the metrics plus the star list.
    /// All intermediate images are transient (FITS-loaded, no camera buffers to recycle).
    /// <para><b>Detection runs on the PRE-DEBAYER image</b>, so
    /// <see cref="Image.FindStarsAsync"/> takes its own <c>BilinearMono</c> path for an RGGB frame
    /// and folds all four photosites into one luminance plane. Detecting on a channel of a
    /// colour-debayered frame is what this replaced, and it was wrong for a reason that does not
    /// show up on a star-rich field: R and B are quarter-density planes, so interpolation
    /// manufactures ~1000 spurious detections per frame that pass the only size floor
    /// (<c>HFD &gt; 0.8</c>) because the kernel smooths them into plausible round blobs. Measured
    /// on Helix 2025-08-09, only 7.8% of red-plane detections reproduced on the next sub, against
    /// 31.8% mono and 41.9% green, and the session failed to register at all. Mono also keeps the
    /// choice independent of the filter, which a per-channel pick cannot: under a dual or quad-band
    /// filter the green photosites carry OIII plus continuum while red carries Ha alone.
    /// Coordinates are unaffected, <c>BilinearMono</c> is full-resolution on the same grid.</para>
    /// <para>The debayer below is retained deliberately and is not dead weight to be tidied away
    /// without measuring: <see cref="Image.DebayerAsync"/> can rescale its input in place, so it
    /// participates in what detection then sees. The 314/314 result was measured with it present.
    /// </para>
    /// </summary>
    public static async Task<AnalyzedFrame> MeasureAsync(
        FrameInfo frame,
        Calibrator? calibrator = null,
        DebayerAlgorithm debayerAlgorithm = DebayerAlgorithm.VNG,
        float snrMin = 5f,
        int minStars = 2000,
        BadPixelAccumulator? badPixels = null,
        BitMatrix[]? knownBad = null,
        CancellationToken cancellationToken = default)
    {
        var raw = await frame.LoadFullAsync(cancellationToken);
        var calibrated = (calibrator ?? Calibrator.NoMasters).Apply(raw, out _, out var warmth);
        // The measure pass is the one place the calibrated pixels are already in hand, so the
        // session bad-pixel accumulator (task #22) piggybacks here rather than costing its own
        // load+calibrate pass. BEFORE DetectAsync, whose internal debayer can rescale the
        // calibrated frame in place -- the accumulator must see the values the warp/drizzle
        // passes' own Apply emits.
        badPixels?.Accumulate(calibrated);
        var dark = SensorDroplets.PatchesOn(calibrated);
        // The shared detect site. The debayer inside it is retained deliberately (DebayerAsync can
        // rescale its input in place, so it participates in what detection sees). The masters' known defects
        // (knownBad, BadPixelDetection.BuildMaskFromMasters) are read as their neighbours there, so none is a star.
        var (stars, debayered) = await FrameRegistration.DetectAsync(
            calibrated, debayerAlgorithm, snrMin, minStars, knownBad: knownBad, cancellationToken: cancellationToken);
        var metrics = FrameRegistration.MetricsFrom(stars);

        // The detector's width is a registration statistic: on an OSC frame the mosaic mono path
        // reads about 1.70 px whatever the seeing (a whole night at 1.70 while the green plane ran
        // 1.7 to 2.5, deconvolver-training.md E2.10a). The width that reads seeing is the bright-star
        // profile fit on the debayered GREEN plane, taken at the detector's own positions so it
        // costs no second detection; NaN where the fit refuses, which the record then says.
        if (stars.Count > 0)
        {
            var green = Math.Min(1, debayered.ChannelCount - 1);
            var fit = PsfProfileFit.Measure(debayered, green, stars, out _, selection: PsfProfileFit.StarSelection.SignalFloor);
            metrics = metrics with { FitFwhmGreen = fit is { } f ? (float)f.Fwhm : float.NaN };
        }

        return new AnalyzedFrame(frame, metrics, stars) { Dark = dark, Warmth = warmth };
    }

    /// <summary>
    /// Applies the session-relative quality gate. <paramref name="sigma"/> is the MAD
    /// threshold in standard-deviation-equivalent units (the stacker's
    /// <c>--quality-reject-sigma</c> knob); frames with zero detected stars are always
    /// rejected regardless of the filter (they would poison the session medians and can
    /// never register anyway).
    /// </summary>
    public static GateResult ApplyGate(IReadOnlyList<AnalyzedFrame> frames, float sigma, float maxRejectFraction = FrameQualityFilter.DefaultMaxRejectFraction)
    {
        // The zero-star hard reject used to be done HERE, before the filter saw the frames, with a
        // comment explaining that the keep floor could otherwise reprieve one. That rule now lives
        // inside FrameQualityFilter, where it excludes such frames from the statistics and from the
        // floor, so `tianwen stack` gets it too instead of only the bake. This method is left as a
        // straight adapter: frames in, gate verdict out, no second opinion.
        Span<FrameMetrics> metrics = frames.Count < 512 ? stackalloc FrameMetrics[frames.Count] : new FrameMetrics[frames.Count];
        for (var i = 0; i < frames.Count; i++)
        {
            metrics[i] = frames[i].Metrics;
        }
        // Each light's own guiding rides in its already parsed Meta: no second header read.
        var guiding = new GuidingStats?[frames.Count];
        for (var i = 0; i < frames.Count; i++)
        {
            guiding[i] = frames[i].Frame.Meta.Guiding;
        }
        var result = FrameQualityFilter.Filter(metrics, sigma, maxRejectFraction, guiding);

        var kept = ImmutableArray.CreateBuilder<AnalyzedFrame>(result.KeptCount);
        var rejected = ImmutableArray.CreateBuilder<(AnalyzedFrame, FrameRejectReason)>();
        for (var i = 0; i < frames.Count; i++)
        {
            if (result.Reasons[i] == FrameRejectReason.Kept)
            {
                kept.Add(frames[i]);
            }
            else
            {
                rejected.Add((frames[i], result.Reasons[i]));
            }
        }
        return new GateResult(kept.ToImmutable(), rejected.ToImmutable(), result.FloorTriggered, result.Limits);
    }
}

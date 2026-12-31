using System;
using System.Collections.Immutable;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// The single implementation of the star-quad registration primitives, shared by
/// <see cref="StackingPipeline"/> and the dataset builder's <c>SessionRegistrar</c>.
///
/// <para><b>Why this exists.</b> Those two were parallel implementations of one algorithm
/// (measure -> gate -> pick reference -> quad-match -> refine -> integrate), and they drifted in
/// BOTH directions, each drift costing real damage before anyone noticed:</para>
/// <list type="bullet">
/// <item>The dataset path moved detection onto the pre-debayer luminance and capped the quad set at
/// the bright end, deliberately leaving stacking alone. Measured on a real session, at quad-forming
/// depths the debayered-channel-0 route could not produce even 20 mutual matches between
/// consecutive subs while the pre-debayer route reproduced at 92%.</item>
/// <item>Stacking learned to mask hot pixels from the dark after they survived visibly into a
/// master. The dataset path never got it, and wrote hot-pixel clusters into 45 of 64 masters of the
/// AI training set, where they are far harder to notice and are learned by the model.</item>
/// <item><c>TryMatchAsync</c>, the tolerance ladder, <c>MinStarsForMatch</c> and the reference score
/// were four verbatim copies, three of them documented as copies rather than shared.</item>
/// </list>
///
/// <para>The asymmetry is the point: a drift on the stacking path shows up in one master and gets
/// noticed, while a drift on the dataset path silently poisons every model trained afterwards. So
/// the primitives live here, once, and a change to registration behaviour is a change to both
/// consumers by construction.</para>
///
/// <para>What legitimately stays per-consumer: how frames are GROUPED (session identity vs light
/// group), what is done with the result (tiles + half-masters vs plate-solve + preview), and two
/// policy knobs (the quality gate's keep-floor, and whether a matched dark is demanded before
/// drizzling). Everything else belongs here.</para>
/// </summary>
public static partial class FrameRegistration
{
    /// <summary>
    /// Minimum detected stars for a stable quad-invariant fit. Matches the matcher's internal
    /// <c>minStars/4 = 6</c> quad-correspondence floor with headroom.
    /// </summary>
    public const int MinStarsForMatch = 24;

    /// <summary>
    /// Top-K brightest stars that form quad fingerprints.
    /// <para>100, not the 500 the stacker used to pass, and the reason is combinatorial rather than
    /// a matter of taste. A quad matches only when the same four stars form it in both frames, so
    /// with a fraction p of the top-K detections real, at most about p^4 of quads can match, and p
    /// falls with depth. Measured on Helix 2025-08-09: 68% at top-50, 59% at top-100, 41% at
    /// top-200, 32% over all 601 detections. At 500 the faint tail dominates the fingerprint set and
    /// the session registered 0 of 313 subs; at 100 it registered 314 of 314.</para>
    /// </summary>
    public const int DefaultQuadStars = 100;

    /// <summary>
    /// Quad-match tolerance ladder, tight first, first match wins.
    /// <para>The lower rungs suit a dense all-stars quad set where small drift only nudges the
    /// invariants fractionally; the top-K path has ~20x fewer quads and a much sparser signature
    /// space, so cross-flip frames typically match at 0.1-0.2. The 0.5 ceiling is a runaway guard,
    /// and false-positive cross-object pairs are still rejected downstream by the affine validator
    /// plus RANSAC min-inlier=4 even there.</para>
    /// </summary>
    public static readonly ImmutableArray<float> QuadTolerances = [0.008f, 0.02f, 0.05f, 0.1f, 0.2f, 0.5f];

    /// <summary>
    /// Composite reference-frame quality score: rewards sharp, round and many simultaneously.
    /// <para>Picking by star count alone (which this replaced) let low-altitude bloated early frames
    /// win on dense fields even when their PSF was 30% broader, which is a bad reference for the
    /// rest of the session to register against. A frame with 10000 stars loses to one with 5000
    /// whenever the HFD difference exceeds 2x, and elongation is penalised regardless of count
    /// (factor 5 at ecc 1.0, factor 3 at ecc 0.5).</para>
    /// </summary>
    public static float ReferenceScore(in FrameMetrics metrics)
        => metrics.StarCount / (MathF.Max(metrics.MedianHfd, 1f) * (1f + 4f * metrics.MedianEllipticity));

    /// <summary>Per-frame PSF medians from an already-detected star list. One pass, no re-detection.</summary>
    public static FrameMetrics MetricsFrom(StarList stars) => new(
        MedianHfd: stars.MapReduceStarProperty(SampleKind.HFD, AggregationMethod.Median),
        MedianFwhm: stars.MapReduceStarProperty(SampleKind.FWHM, AggregationMethod.Median),
        MedianEllipticity: stars.MapReduceStarProperty(SampleKind.Ellipticity, AggregationMethod.Median),
        StarCount: stars.Count);

    /// <summary>
    /// Finds the registration stars of a calibrated frame. This is the ONE detect site; both pipelines route through it.
    ///
    /// <para><b>Detection runs on the PRE-DEBAYER image</b>, so <see cref="Image.FindStarsAsync"/>
    /// takes its own <c>BilinearMono</c> path for an RGGB frame and folds all four photosites into
    /// one luminance plane. Detecting on a channel of a colour-debayered frame is what this
    /// replaced, and it is wrong for a reason that does not show up on a star-rich field: R and B
    /// are quarter-density planes, so interpolation manufactures ~1000 spurious detections per frame
    /// that pass the only size floor because the kernel smooths them into plausible round blobs.
    /// Mono also keeps the choice independent of the filter, which a per-channel pick cannot: under
    /// a dual or quad-band filter the green photosites carry OIII plus continuum while red carries
    /// Ha alone. Coordinates are unaffected, <c>BilinearMono</c> is full-resolution on the same
    /// grid.</para>
    ///
    /// <para><b>No colour demosaic is made for it.</b> One used to come first, and that order was kept for what it did to the frame: a debayer could
    /// rescale its input in place, so it had a part in what detection saw. <see cref="Image.DebayerAsync(DebayerAlgorithm, bool, CancellationToken)"/>
    /// has left its input alone since then, and the stars are the same without it (<c>DemosaicedChannelOffsetsTests</c>). A caller that reads the colour
    /// planes asks <see cref="DetectAsync"/>.</para>
    ///
    /// <para><b>A photosite the masks already call bad is read as its neighbours</b>
    /// (<paramref name="knownBad"/>, <see cref="BadPixelDetection.WithMaskedFromNeighbours"/>), on a copy. A defect sits at the same sensor position in every
    /// sub and in the reference, so as a "star" it registers a sub at the identity wherever it is: the SV605CC
    /// Sculptor flats' condensation rings did exactly that to 52 of 154 subs.</para>
    /// </summary>
    /// <returns>The stars, and the frame they were found on: <paramref name="calibrated"/> itself when there is no mask or nothing in it, else the copy with
    /// the known defects read as their neighbours. A reading taken at the stars' positions (<see cref="Image.ChannelOffsets"/>)
    /// is taken on that frame, so a defect beside a star cannot bias it any more than it could bias the detection (#1993). The copy is the one
    /// detection already made, never a second.</returns>
    public static async Task<(StarList Stars, Image Masked)> FindStarsAsync(
        Image calibrated,
        float snrMin,
        int minStars,
        SpikeGuard spikeGuard = SpikeGuard.PeakShare,
        BitMatrix[]? knownBad = null,
        CancellationToken cancellationToken = default)
    {
        var detectOn = knownBad is null ? calibrated : BadPixelDetection.WithMaskedFromNeighbours(calibrated, knownBad);
        var stars = await detectOn.FindStarsAsync(
            channel: 0, snrMin: snrMin, minStars: minStars, spikeGuard: spikeGuard, cancellationToken: cancellationToken);
        return (stars, detectOn);
    }

    /// <summary><see cref="FindStarsAsync"/>, with the calibrated frame demosaiced beside it for a caller that reads its colour planes. The known
    /// defects are still in those.</summary>
    public static async Task<(StarList Stars, Image Debayered)> DetectAsync(
        Image calibrated,
        DebayerAlgorithm debayerAlgorithm,
        float snrMin,
        int minStars,
        SpikeGuard spikeGuard = SpikeGuard.PeakShare,
        BitMatrix[]? knownBad = null,
        CancellationToken cancellationToken = default)
    {
        var (stars, _) = await FindStarsAsync(calibrated, snrMin, minStars, spikeGuard, knownBad, cancellationToken);
        return (stars, await calibrated.DebayerAsync(debayerAlgorithm, cancellationToken: cancellationToken));
    }

    /// <summary>
    /// Quad match across <see cref="QuadTolerances"/>, tight first, loosening on failure.
    /// <c>FindFitAsync</c> memoises the quad build per <paramref name="quadStars"/> key, so a looser
    /// retry only re-runs the match pass, not the expensive quad construction.
    /// </summary>
    /// <returns>The affine solution and the tolerance it matched at, or a null solution with NaN
    /// diagnostics when no rung fits.</returns>
    public static async Task<(Matrix3x2? Solution, float QuadTolerance, float RmsResidualPx)> TryMatchAsync(
        SortedStarList light, SortedStarList reference, int quadStars)
    {
        foreach (var tolerance in QuadTolerances)
        {
            var (solution, rmsPx) = await light.FindOffsetAndRotationWithRmsAsync(
                reference, minimumCount: 6, quadTolerance: tolerance, maxStars: quadStars);
            if (solution is not null)
            {
                return (solution, tolerance, rmsPx);
            }
        }

        // No rung's AFFINE passed. Its acceptance demands scale ratio and skew within 1e-3, a shape test the quad
        // stage cannot pass reliably: its inliers are quad centres agreeing to about a pixel, and over a 3000 px
        // field a pixel is already 1e-3 of shape. Measured on the SV605CC Sculptor of 2026-09-12: subs that
        // plate-solve at their neighbours' pointing found 13 to 39 consistent quad pairs against the reference and
        // were thrown out at a scale ratio of +0.0012 to +0.0020 and skew to -0.0018; 0039 against its own
        // neighbour, two minutes apart, read +0.0023. Two frames of one camera differ by a SIMILARITY, which cannot
        // shear, so it is fitted to the same inliers and taken where it holds; the rigid refinement over every star
        // then sets the transform as for any other sub. Only after the affine failed on every rung, so a sub
        // registered today keeps exactly its transform.
        foreach (var tolerance in QuadTolerances)
        {
            if (await light.FindFitAsync(reference, minimumCount: 6, quadTolerance: tolerance, maxStars: quadStars) is { } table
                && table.FitSimilarityTransform() is { } similarity
                && table.ComputeRmsResidualPx(similarity) is var rmsPx and <= SimilarityFallbackMaxRmsPx)
            {
                return (similarity, tolerance, rmsPx);
            }
        }
        return (null, float.NaN, float.NaN);
    }

    /// <summary>The largest RMS over the quad-centre inliers at which <see cref="TryMatchAsync"/> takes a similarity
    /// after every affine failed its shape test. The Sculptor subs it was measured on read 1.1 to 1.7 px; the
    /// refinement that follows pairs stars within 5 px.</summary>
    public const float SimilarityFallbackMaxRmsPx = 2f;

    /// <summary>
    /// Debayers a calibrated frame and warps it onto the union canvas. These few lines
    /// were byte-identical in both pipelines -- their only divergence was what happens to the
    /// result (the stacker hands it to a streaming integrator, the registrar writes a scratch
    /// FITS, or warps a sub it wrote none of once more) -- and a divergence HERE would be silent behavioural drift between the master a user
    /// sees and the master a model trains on, the exact class of drift this file exists to end.
    ///
    /// <para><b>It takes the frame</b>, as its name says (the frame-ownership notes on <see cref="Image"/>): defects are repaired in its own planes, it is released as soon as
    /// it is demosaiced, and what comes back is the caller's to release. That may be the very frame, where there was nothing to demosaic and nothing to move; else its planes are the pool's, so one frame
    /// after another is made ready in the same memory.</para>
    ///
    /// <para><b>Each colour is placed on green here too</b> (<paramref name="colourShifts"/>, #1993): the debayered planes are
    /// warped one by one, each by the frame's transform composed with that colour's own source-space shift. A caller states it
    /// either way, <see cref="ChannelShifts.None"/> being the plain warp, so a path that does not align colours says so at its
    /// call site rather than by omission.</para>
    ///
    /// <para><b>A known defect is repaired before the demosaic</b> (<paramref name="knownBad"/>, #453): it takes its own colour's
    /// value beside it, or its own where a star lies on it (<see cref="BadPixelDetection.WithMaskedFromNeighbours"/>). The demosaic would spread it over the photosites
    /// round it, and a clip across the frames takes it out only where the sky moved from frame to frame: on a comet's night of 21
    /// subs, 16 of them at one pointing, and on one of 11 that never moved, it stood in the stack as a coloured dot. A drizzle leaves such a
    /// photosite out of its deposit instead, so only the stacks that demosaic come through here. Stated by every caller, null
    /// where nothing is known.</para>
    /// </summary>
    public static Task<Image> AdoptOntoCanvasAsync(
        Image calibrated,
        Matrix3x2 toCanvas,
        DebayerAlgorithm debayerAlgorithm,
        int canvasWidth,
        int canvasHeight,
        WarpInterpolation interpolation,
        ChannelShifts colourShifts,
        BitMatrix[]? knownBad,
        CancellationToken cancellationToken = default)
        => AdoptOntoCanvasAsync(calibrated, LightPatches.InOnePiece(calibrated.Width, calibrated.Height, toCanvas), debayerAlgorithm, canvasWidth, canvasHeight, interpolation, colourShifts, knownBad,
            cancellationToken);

    /// <summary>The same for a light that may lie bent on its canvas, as in a mosaic.</summary>
    internal static async Task<Image> AdoptOntoCanvasAsync(
        Image calibrated,
        LightPatches place,
        DebayerAlgorithm debayerAlgorithm,
        int canvasWidth,
        int canvasHeight,
        WarpInterpolation interpolation,
        ChannelShifts colourShifts,
        BitMatrix[]? knownBad,
        CancellationToken cancellationToken = default)
    {
        var frame = knownBad is null ? calibrated : BadPixelDetection.AdoptWithMaskedFromNeighbours(calibrated, knownBad);
        if (frame.NeedsDemosaic)
        {
            var colours = await frame.DebayerPooledAsync(debayerAlgorithm, cancellationToken);
            frame.Release();
            frame = colours;
        }
        if (frame.LiesOnTheGrid(place, canvasWidth, canvasHeight, colourShifts))
        {
            return frame;
        }
        var warped = await frame.WarpPooledAsync(place, canvasWidth, canvasHeight, interpolation, colourShifts, cancellationToken);
        frame.Release();
        return warped;
    }
}

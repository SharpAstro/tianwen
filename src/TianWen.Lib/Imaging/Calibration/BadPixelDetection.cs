using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Calibration;

/// <summary>
/// Hot-pixel detection from a master dark frame. A hot pixel is one whose
/// dark current is so far above the median that no realistic dark-subtraction
/// (which removes the AVERAGE per-pixel offset) can eliminate the per-frame
/// shot-noise variance the pixel contributes. The standard fix is to drop
/// these pixels entirely -- mark them NaN in the calibrated light frames so
/// downstream integrators / drizzle accumulators skip them.
/// </summary>
public static class BadPixelDetection
{
    /// <summary>Subsample stride used when computing the per-lattice median +
    /// MAD of the dark master. Denser than the original stride=32 because the
    /// iterative loop (<see cref="BuildMaskFromDark"/>) leans on the sample
    /// containing actual hot pixels: each iteration excludes the flagged
    /// strided positions and re-estimates noise stats from the inlier
    /// remainder, which only helps if a meaningful fraction of the sample
    /// IS contaminated. At this stride a 6224x4168 IMX455 dark yields ~530k
    /// samples per channel -- big enough to contain dozens of hot pixels at
    /// typical 0.01-0.1 % hot-pixel rates, so excluding them measurably
    /// tightens the MAD between iterations. Sort cost stays under 10 ms per
    /// channel per iteration.
    ///
    /// <para><b>It must stay ODD, which is not a detail.</b> It was 8, and an
    /// even stride walking a CFA mosaic lands on (even, even) at EVERY position:
    /// the sample is then one Bayer colour rather than the frame, and the noise
    /// scale of that one colour is applied to the other three. Measured on the
    /// eta Carinae ASI294MC master dark, whose four photosite colours sit at
    /// R 540, G 520, G 520, B 621 ADU: the stride-8 sample WAS the red plane
    /// (median 540, MAD collapsed, non-zero-tail fallback 4.0), which put the
    /// sigma-8 threshold at 587.4432 -- below blue's own floor -- so 100.000 %
    /// of the blue photosites were flagged as hot and the master came out with
    /// no blue at all. The dispatch in <see cref="BuildMaskFromDark"/> is the
    /// real fix; an odd stride is what keeps a mosaic whose pattern was never
    /// declared from failing the same way silently.</para></summary>
    private const int StatStride = 7;

    /// <summary>Conventional MAD-to-Gaussian-sigma factor. Median +
    /// <see cref="GaussianFactor"/> * MAD approximates median + 1*sigma
    /// for a Gaussian distribution, which is what the
    /// <c>sigmaThreshold</c> parameter effectively maps to.</summary>
    private const float GaussianFactor = 1.4826f;

    /// <summary>Default iteration cap for kappa-sigma convergence in
    /// <see cref="BuildMaskFromDark"/>. Typical real-data convergence
    /// happens in 2-4 iterations; the cap is a runaway guard for
    /// pathological inputs (uniform dark, single-bin distribution, etc.).</summary>
    private const int DefaultMaxIterations = 10;

    /// <summary>Default convergence floor: stop iterating when an iteration
    /// adds fewer than this fraction of the channel's total pixel count to
    /// the mask. 0.0001 = 0.01 % (~2600 pixels on a 26 MP frame) -- small
    /// enough that "we've found nearly everything" but big enough that we
    /// don't iterate forever chasing noise-floor flicker.</summary>
    private const float DefaultConvergenceFraction = 0.0001f;

    /// <summary>
    /// Runaway guard for the noise-scale loop: an iteration that would flag
    /// more than this fraction of the channel has put its threshold inside the
    /// BULK of the distribution rather than in the defect tail, so its
    /// median/MAD are degenerate and the previous iteration's estimate is kept.
    ///
    /// <para>This is not hypothetical. Traced on a real ASI533 master dark at
    /// gain 252, sigma 1: iteration 0 flagged 330,021 px, which shifted the
    /// sample median 780 -> 778 and HALVED the MAD 4.0 -> 2.0, dropping the
    /// threshold and letting iteration 1 flag a further 1,522,096 -- 20.5% of
    /// the frame, 59% of it pixels that fifteen independent Astro Pixel
    /// Processor runs never once flagged. <see cref="DefaultConvergenceFraction"/>
    /// cannot catch this: "stop once an iteration adds under 0.01%" only fires
    /// after the run has finished consuming the distribution.</para>
    ///
    /// <para>1% is far above any plausible defect population (the measured
    /// consensus defect set for that sensor is 0.203% of the frame) and far
    /// below a runaway, so a sane threshold can never trip it.</para>
    ///
    /// <para><b>It guards the CHOSEN threshold too, not only the loop.</b> Bounding
    /// the estimation alone leaves the one step that actually writes the mask
    /// unguarded, and that is the step the eta Carinae ASI294MC dark went through:
    /// its phase-1 estimate converged on iteration 0 without ever tripping this,
    /// and the threshold it produced then flagged 25.17% of the sensor, which was
    /// applied. Past this fraction the threshold is raised until no more than this is
    /// left, the photosites that stand out most (#453): a camera without a cooler
    /// has that many warm ones, and masking none of them left the hottest in the stack.</para>
    /// </summary>
    public const float DefaultMaxMaskedFraction = 0.01f;

    /// <summary>
    /// Defect budget: the fraction of a channel that may plausibly be bad. The
    /// threshold walks DOWN from the caller's sigma while the flagged count
    /// stays within this, which is what makes the result comparable across
    /// darks. Pass 0 to disable and use the caller's sigma verbatim.
    ///
    /// <para><b>Why sigma alone does not work.</b> It is not a portable unit
    /// here. On a bias-dominated cooled-CMOS dark the MAD is quantized (values
    /// of exactly 4.0 and 2.0 ADU were observed) and collapses to 0 often
    /// enough that the non-zero-tail fallback below is the live path, so the
    /// scale sigma multiplies differs between two darks from the SAME sensor at
    /// different gain. Measured against a consensus defect set of 18,393 px,
    /// a fixed sigma 8 recovers 32.95% of it on one dark and 74.77% on
    /// another; walking down to a 0.3% budget recovers 85.99% and 88.69%
    /// respectively, at unchanged contamination (~1.9% either way).</para>
    /// </summary>
    public const float DefaultTargetMaskedFraction = 0.003f;

    /// <summary>Multiplicative step for the budget walk. 0.75 costs at most a
    /// handful of extra passes between a typical sigma 8 and the floor while
    /// landing close enough to the budget that a finer step buys nothing.</summary>
    private const float SigmaStepDown = 0.75f;

    /// <summary>Floor for the budget walk. A backstop only: the walk normally
    /// stops because the next step would exceed the budget. It matters solely
    /// for a pathological dark whose defect tail never reaches the budget at
    /// any threshold, where continuing would eventually flag the whole frame.</summary>
    private const float MinSigma = 0.25f;

    /// <summary>
    /// Per-channel hot-pixel mask: <c>true</c> bit = pixel stands above the
    /// median of its same-lattice neighbours by more than sigma * 1.4826 * the
    /// converged MAD, masked from downstream integration (a smooth warm region of
    /// the sensor is dark current the dark subtracts, never a defect). One <see cref="BitMatrix"/> per channel keeps
    /// the memory footprint at 1 bit/pixel (8x denser than <c>bool[,]</c>
    /// -- ~3 MB per 6k frame channel vs 26 MB).
    ///
    /// <para>The kappa-sigma loop iterates until convergence: each pass
    /// recomputes the median + MAD over the strided sample positions that
    /// are NOT YET masked. Outliers (hot pixels) in the sample inflate the
    /// initial MAD; excluding them on the next iteration tightens MAD,
    /// drops the threshold (in absolute ADU), and catches more borderline
    /// pixels. The mask grows monotonically -- never un-mask -- and the
    /// loop terminates when an iteration adds fewer than
    /// <paramref name="convergenceFraction"/> of total pixels, or after
    /// <paramref name="maxIterations"/> as a safety cap. This is the
    /// standard astro pipeline approach (PixInsight CosmeticCorrection,
    /// Astro Pixel Processor, DeepSkyStacker bad-pixel rejection all do
    /// equivalent iterative kappa-sigma) and catches the warm-borderline
    /// pixels a one-shot threshold misses.</para>
    /// </summary>
    /// <param name="darkMaster">Master dark frame.</param>
    /// <param name="sigmaThreshold">Threshold in Gaussian sigmas. Typical
    /// good value is 8 -- once the iterative loop has converged, anything
    /// 8 sigma above the noise floor is a hot pixel by definition (no
    /// legitimate dark current spread reaches 8 sigma above the cleaned
    /// median). Pass 0 or negative to return <c>null</c> (disable masking).</param>
    /// <param name="logger">Optional logger -- receives one
    /// <c>Information</c> line per channel summarising the converged mask
    /// (count + iterations + final threshold) and per-iteration
    /// <c>Debug</c> lines for forensics.</param>
    /// <param name="maxIterations">Hard cap on iterations. Defaults to
    /// <see cref="DefaultMaxIterations"/>; tighter values (3-5) for
    /// runtime-sensitive paths.</param>
    /// <param name="convergenceFraction">Stop when newly-masked pixels in
    /// one iteration drop below <c>fraction * totalChannelPx</c>. Defaults
    /// to <see cref="DefaultConvergenceFraction"/> (0.01 % of channel
    /// pixels).</param>
    /// <returns>A per-channel mask <c>BitMatrix[ChannelCount]</c> or
    /// <c>null</c> when masking is disabled.</returns>
    public static BitMatrix[]? BuildMaskFromDark(
        Image darkMaster,
        float sigmaThreshold,
        ILogger? logger = null,
        int maxIterations = DefaultMaxIterations,
        float convergenceFraction = DefaultConvergenceFraction,
        float maxMaskedFraction = DefaultMaxMaskedFraction,
        float targetMaskedFraction = DefaultTargetMaskedFraction)
    {
        if (sigmaThreshold <= 0f)
        {
            return null;
        }
        var channelCount = darkMaster.ChannelCount;

        // A CFA dark is ONE channel carrying four interleaved populations, and they do not share a
        // level: on the eta Carinae ASI294MC dark the blue photosites sit 101 ADU above the red ones
        // before a single photon is involved (a non-neutral in-camera white balance scales the
        // PEDESTAL, which its 32 us bias shows just as clearly). One median and one MAD over the
        // mosaic therefore describe none of the four, and the threshold they produce is measured
        // from one colour's floor and applied to another's -- see StatStride for what that cost.
        // Each Bayer position gets its own estimate instead. Which COLOUR a position holds does not
        // matter to the statistic, only that the four are separated, so this is pattern-agnostic and
        // the offsets are read solely to name the colour in the log.
        var isMosaic = channelCount == 1 && darkMaster.ImageMeta.SensorType is SensorType.RGGB;

        var masks = new BitMatrix[channelCount];
        for (var c = 0; c < channelCount; c++)
        {
            var data = darkMaster.GetChannelArray(c);
            var mask = new BitMatrix(data.GetLength(0), data.GetLength(1));
            masks[c] = mask;

            if (isMosaic)
            {
                for (var dy = 0; dy < 2; dy++)
                {
                    for (var dx = 0; dx < 2; dx++)
                    {
                        MaskLattice(data, mask,
                            $"ch={c} cfa=({dy},{dx}) {CfaColourAt(dy, dx, darkMaster.ImageMeta)}",
                            dy, dx, step: 2,
                            sigmaThreshold, maxIterations, convergenceFraction,
                            maxMaskedFraction, targetMaskedFraction, logger);
                    }
                }
            }
            else
            {
                MaskLattice(data, mask, $"ch={c}", 0, 0, step: 1,
                    sigmaThreshold, maxIterations, convergenceFraction,
                    maxMaskedFraction, targetMaskedFraction, logger);
            }
        }
        return masks;
    }

    /// <summary>
    /// The photosite colour at mosaic position (<paramref name="dy"/>, <paramref name="dx"/>), for the
    /// log alone. <see cref="SensorType.RGGB"/> is the canonical base and the pattern's own origin is
    /// carried as <see cref="ImageMeta.BayerOffsetX"/> / <see cref="ImageMeta.BayerOffsetY"/>, so
    /// GRBG, GBRG and BGGR are the same base read from a shifted corner.
    /// </summary>
    private static string CfaColourAt(int dy, int dx, in ImageMeta meta)
        => ((dy + meta.BayerOffsetY) & 1, (dx + meta.BayerOffsetX) & 1) switch
        {
            (0, 0) => "R",
            (1, 1) => "B",
            _ => "G",
        };

    /// <summary>
    /// Counts the masked pixels (true bits) across all channels. Useful
    /// for the pipeline log -- a typical CMOS sensor reports a few hundred
    /// to several thousand hot pixels after iterative convergence; very
    /// different orders of magnitude hint at a bad sigma choice or a
    /// corrupted dark.
    /// </summary>
    /// <remarks>
    /// Counted a word at a time rather than a bit at a time, and over the matrix's OWN extent
    /// rather than a width and height passed alongside it: a mask is 64 bits per load, a real one
    /// is sparse enough that most of those words are zero, and the dimensions cannot be handed in
    /// wrong when they are not handed in at all. The padding bits of a short last word are never
    /// set, so they cannot be counted.
    /// </remarks>
    public static int CountMaskedPixels(BitMatrix[]? mask)
    {
        if (mask is null) return 0;
        var total = 0;
        for (var c = 0; c < mask.Length; c++)
        {
            var m = mask[c];
            var wordsPerRow = m.WordsPerRow;
            for (var y = 0; y < m.Rows; y++)
            {
                for (var w = 0; w < wordsPerRow; w++)
                {
                    total += BitOperations.PopCount(m.GetWord(y, w));
                }
            }
        }
        return total;
    }

    /// <summary>
    /// How far a master flat photosite may sit from the median of its own colour's neighbourhood before it is a
    /// defect of the FLAT rather than the sensor's response: 10%.
    ///
    /// <para>A flat's photosite-to-photosite scatter is the sensor's response non-uniformity plus the master's own
    /// noise, under a percent, while everything a flat exists to correct (vignetting, a dust shadow cast from the
    /// window or the filter) is smooth over the 14 px a 7x7 neighbourhood of one colour spans. Measured on the SVBONY
    /// SV605CC master flat of 2026-10-17: a robust scatter of 0.44%, a 99.99th percentile of 1.97%, and 24 photosites
    /// past 10% anywhere but where condensation had formed on the sensor while it cooled for the flats. There, 499
    /// droplets of about 15 photosites each read 15 to 75% off, each a small lens: a bright core in a dark ring.</para>
    /// </summary>
    public const float DefaultMaxFlatDeviation = 0.10f;

    /// <summary>Half-width, in steps of one colour's lattice, of the neighbourhood <see cref="BuildMaskFromFlat"/>
    /// judges a photosite against: 7x7 of its own colour, so a droplet covering a few of them is outvoted.</summary>
    private const int FlatNeighbourhoodRadius = 3;

    /// <summary>
    /// The photosites of a master flat that sit more than <paramref name="maxDeviation"/> off the median of their own
    /// colour's 7x7 neighbourhood: a defect of the flat, never the sensor's response (see
    /// <see cref="DefaultMaxFlatDeviation"/>).
    ///
    /// <para><b>Why the stack needs it.</b> Condensation on the sensor during a flat run is in the flat and not in the
    /// lights, so dividing a light by that flat writes its inverse into every sub at the same sensor positions: a dark
    /// core in a bright ring, hundreds of times. On the SV605CC Sculptor nights the rings were 15 to 42 of the 100
    /// brightest detections of every calibrated sub, and since they sit where they sit in the reference too, 52 of 154
    /// September subs registered on them at the identity, 50 to 67 px from where their stars were. Masking them keeps
    /// them out of drizzle, and <see cref="Stacking.FrameRegistration.FindStarsAsync"/> reads them as their neighbours, so they are
    /// no stars. A defect that is real (in the lights as in the flat) is masked as well, which costs it the coverage
    /// the dither brings back and nothing else.</para>
    /// </summary>
    public static BitMatrix[] BuildMaskFromFlat(Image flatMaster, float maxDeviation = DefaultMaxFlatDeviation, ILogger? logger = null)
    {
        var channelCount = flatMaster.ChannelCount;
        var step = FlatLatticeStep(flatMaster);
        var masks = new BitMatrix[channelCount];
        var flagged = 0L;
        for (var c = 0; c < channelCount; c++)
        {
            var data = flatMaster.GetChannelArray(c);
            var (h, w) = (data.GetLength(0), data.GetLength(1));
            var mask = new BitMatrix(h, w);
            masks[c] = mask;
            // A band writes only its own rows of the mask, and a row is whole words, so the bands share none.
            ParallelFor.RunBands(h, (from, to) =>
            {
                Span<float> scratch = stackalloc float[FlatNeighbourhoodSize];
                for (var y = from; y < to; y++)
                {
                    for (var x = 0; x < w;)
                    {
                        // All but a few photosites of a flat stand near their neighbours, and that is told of many at once.
                        var (ask, next) = MayBeOff(data, y, x, step, maxDeviation);
                        for (; ask != 0; ask &= ask - 1)
                        {
                            var at = x + BitOperations.TrailingZeroCount(ask);
                            if (FlatRatio(data, y, at, step, scratch) is var ratio && MathF.Abs(ratio - 1f) > maxDeviation)
                            {
                                mask[y, at] = true;
                            }
                        }
                        x += next;
                    }
                }
            });
            flagged += mask.PopCount();
        }
        logger?.LogInformation(
            "  flat defects: {Count} photosites more than {Deviation:P0} off their own colour's neighbours, masked and kept out of star detection{Hint}",
            flagged, maxDeviation,
            flagged > 1000 ? " (that many is something on the sensor while the flats were taken: condensation or dust)" : "");
        return masks;
    }

    /// <summary>
    /// Which of the next photosites have to be asked whether they lie more than <paramref name="maxDeviation"/> off the median of their neighbours (<see cref="FlatRatio"/>), a bit
    /// for each, and how many were looked at: eight, or one beside an edge, where neighbours are mirrored.
    /// </summary>
    /// <remarks>Where more than half of the neighbours lie so near to a photosite that it would not be off any of them, it is not off the middle one either, so nobody has to find
    /// that one. "So near" is a hundred thousandth less than the deviation allows, far more than the rounding of the division it stands for.</remarks>
    internal static (uint Ask, int Next) MayBeOff(float[,] data, int y, int x, int step, float maxDeviation)
    {
        const int half = (FlatNeighbourhoodSize - 1) / 2;
        const int across = (2 * FlatNeighbourhoodRadius) + 1;
        var (reach, count) = (FlatNeighbourhoodRadius * step, Vector256<float>.Count);
        if (!Vector128.IsHardwareAccelerated || y < reach || x < reach || y + reach >= data.GetLength(0) || x + count + reach > data.GetLength(1))
        {
            return (1u, 1);
        }
        var its = Vector256.LoadUnsafe(ref data[y, x]);
        var least = its * (1.00001f / (1f + maxDeviation));
        var most = its * (0.99999f / (1f - Math.Min(maxDeviation, 0.9f)));
        var (near, enough) = (Vector256<int>.Zero, Vector256.Create(half));
        for (var row = 0; row < across; row++)
        {
            ref var first = ref data[y + ((row - FlatNeighbourhoodRadius) * step), x - reach];
            for (var column = 0; column < across; column++)
            {
                if (row != FlatNeighbourhoodRadius || column != FlatNeighbourhoodRadius)
                {
                    var beside = Vector256.LoadUnsafe(ref first, (nuint)(column * step));
                    near -= (Vector256.GreaterThanOrEqual(beside, least) & Vector256.LessThanOrEqual(beside, most)).AsInt32();
                }
            }
            if (row >= FlatNeighbourhoodRadius && Vector256.GreaterThanAll(near, enough))
            {
                return (0u, count);
            }
        }
        return (Vector256.LessThanOrEqual(near, enough).ExtractMostSignificantBits(), count);
    }

    /// <summary>The lattice a flat's photosite is judged on: 2 on a one-channel mosaic, whose four colours are four
    /// populations, else 1.</summary>
    internal static int FlatLatticeStep(Image flat) => flat.ChannelCount == 1 && flat.ImageMeta.SensorType is SensorType.RGGB ? 2 : 1;

    /// <summary>The scratch <see cref="FlatNeighbourMedian"/> needs: the 7x7 neighbourhood of one colour.</summary>
    internal const int FlatNeighbourhoodSize = (2 * FlatNeighbourhoodRadius + 1) * (2 * FlatNeighbourhoodRadius + 1);

    /// <summary>A flat photosite over the median of its own colour's 7x7 neighbourhood
    /// (<see cref="FlatNeighbourMedian"/>); NaN where either is not a positive finite number.</summary>
    internal static float FlatRatio(float[,] data, int y, int x, int step, Span<float> scratch)
    {
        var v = data[y, x];
        var median = FlatNeighbourMedian(data, y, x, step, null, scratch);
        return float.IsFinite(v) && median > 0f ? v / median : float.NaN;
    }

    /// <summary>
    /// The median of the photosites of (<paramref name="y"/>, <paramref name="x"/>)'s own colour within
    /// <see cref="FlatNeighbourhoodRadius"/> lattice steps: itself left out, as is any set in
    /// <paramref name="exclude"/> or not finite, and a neighbour past the edge mirrored about the edge photosite. NaN
    /// when none is left. The ONE neighbourhood a flat's photosite is judged against (<see cref="BuildMaskFromFlat"/>)
    /// and repaired from (<see cref="FlatDefects"/>), so the two cannot disagree about what "its neighbours" are.
    /// </summary>
    internal static float FlatNeighbourMedian(float[,] data, int y, int x, int step, BitMatrix? exclude, Span<float> scratch)
    {
        var (h, w) = (data.GetLength(0), data.GetLength(1));
        var (y0, x0) = (y % step, x % step);
        var (ly, lx) = (y / step, x / step);
        var latH = (h - y0 + step - 1) / step;
        var latW = (w - x0 + step - 1) / step;
        var count = 0;
        for (var dy = -FlatNeighbourhoodRadius; dy <= FlatNeighbourhoodRadius; dy++)
        {
            var ny = Mirror(ly + dy, latH);
            for (var dx = -FlatNeighbourhoodRadius; dx <= FlatNeighbourhoodRadius; dx++)
            {
                var nx = Mirror(lx + dx, latW);
                if (ny == ly && nx == lx)
                {
                    continue;
                }
                var (py, px) = (y0 + ny * step, x0 + nx * step);
                if (exclude is { } skip && skip[py, px])
                {
                    continue;
                }
                var u = data[py, px];
                if (float.IsFinite(u))
                {
                    scratch[count++] = u;
                }
            }
        }
        if (count == 0)
        {
            return float.NaN;
        }
        var some = scratch[..count];
        some.Sort();
        return (count & 1) == 1 ? some[count / 2] : 0.5f * (some[(count / 2) - 1] + some[count / 2]);

        static int Mirror(int i, int length)
            => i < 0 ? Math.Min(-i, length - 1) : i >= length ? Math.Max((2 * (length - 1)) - i, 0) : i;
    }

    /// <summary>
    /// The bad-pixel mask the calibration masters give before a single light is read: the darks'
    /// (<see cref="BuildMaskFromDark"/>) and the flat's (<see cref="BuildMaskFromFlat"/>), as their union. The ONE
    /// call the stacker and the dataset registrar both make, so neither can have one without the other.
    /// <paramref name="sigmaThreshold"/> 0 disables all, as it always disabled the dark's; null when no master
    /// is given. One whose geometry is not the first dark's is left out, said in the log.
    /// </summary>
    /// <param name="darkMasters">The dark that is subtracted first, then those that only say which photosites are hot (<see cref="Dataset.CalibrationResolver.DefectDarksAsync"/>).</param>
    /// <param name="flatMaster">The flat, or null.</param>
    /// <param name="sigmaThreshold">How far a dark's photosite stands out before it is hot.</param>
    /// <param name="logger">Optional log.</param>
    public static BitMatrix[]? BuildMaskFromMasters(IReadOnlyList<Image> darkMasters, Image? flatMaster, float sigmaThreshold, ILogger? logger = null)
    {
        if (sigmaThreshold <= 0f)
        {
            return null;
        }
        BitMatrix[]? mask = null;
        Image? first = null;
        foreach (var dark in darkMasters)
        {
            Join(dark, BuildMaskFromDark(dark, sigmaThreshold, logger), "a dark");
        }
        if (flatMaster is not null)
        {
            Join(flatMaster, BuildMaskFromFlat(flatMaster, logger: logger), "the flat");
        }
        return mask;

        void Join(Image master, BitMatrix[]? defects, string which)
        {
            if (defects is null)
            {
                return;
            }
            if (mask is null || first is null)
            {
                (mask, first) = (defects, master);
                return;
            }
            if (mask.Length != defects.Length || first.Width != master.Width || first.Height != master.Height)
            {
                logger?.LogWarning("  {Which} ({Width}x{Height}x{Channels}) is not the first dark's shape, so its defects are not masked", which, master.Width, master.Height, master.ChannelCount);
                return;
            }
            for (var c = 0; c < mask.Length; c++)
            {
                BadPixelAccumulator.UnionInto(mask[c], defects[c], first.Width, first.Height);
            }
        }
    }

    /// <summary>
    /// <paramref name="image"/> with every photosite set in <paramref name="mask"/> replaced by the median of the
    /// unmasked photosites of its own colour around it (the 8 nearest, or the 24 nearest when fewer than 3 of those are
    /// usable), in new planes; the same instance when the mask holds nothing. What star detection reads, so a defect the
    /// masks already know is never a star: a NaN would not do, since the detector's debayer spreads it into holes it
    /// then reads as geometry.
    /// </summary>
    /// <param name="image">A calibrated frame, a mosaic or not.</param>
    /// <param name="mask">The photosites known to be defective, a map per channel.</param>
    /// <param name="keepStars">What goes into a stack keeps the stars that lie on a masked photosite (<see cref="OnAStar"/>). Off for
    /// what star detection reads.</param>
    public static Image WithMaskedFromNeighbours(Image image, BitMatrix[] mask, bool keepStars = false)
    {
        var (channels, width, height) = image.Shape;
        if (mask.Length != channels || !mask.Any(static m => m.Any()))
        {
            return image;
        }
        var step = StepOf(image);
        var planes = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            var src = image.GetChannelArray(c);
            planes[c] = src.Copy();
            Replace(src, planes[c], mask[c], step, keepStars ? new BlockNoise(src, mask[c]) : null);
        }
        return new Image(planes, image.BitDepth, image.MaxValue, image.MinValue, image.Pedestal, image.ImageMeta);
    }

    /// <summary>
    /// <see cref="WithMaskedFromNeighbours"/> in the picture's own planes, stars kept, for one who gives it away: what comes back has them, and what is owed for them (<see cref="Image.HandOver"/>). A masked
    /// photosite takes its value from ones that are not, so the order they are replaced in does not matter.
    /// </summary>
    internal static Image AdoptWithMaskedFromNeighbours(Image image, BitMatrix[] mask)
    {
        if (mask.Length != image.ChannelCount || !mask.Any(static m => m.Any()))
        {
            return image;
        }
        for (var c = 0; c < mask.Length; c++)
        {
            var plane = image.GetChannelArray(c);
            Replace(plane, plane, mask[c], StepOf(image), new BlockNoise(plane, mask[c]));
        }
        // Another picture, for what this one remembers of its samples is of those it had.
        return image.HandOver(image.BitDepth, image.MinValue);
    }

    /// <summary>
    /// <see cref="WithMaskedFromNeighbours"/> without a copy, for one who has <paramref name="image"/> alone and needs its defects again afterwards: they read as their neighbours until the
    /// answer is disposed, which puts every value back.
    /// </summary>
    /// <param name="image">A calibrated frame, a mosaic or not. Nobody reads it, but through <see cref="HiddenDefects.Image"/>, until then.</param>
    /// <param name="mask">The photosites known to be defective, a map per channel; null for none.</param>
    internal static HiddenDefects Hide(Image image, BitMatrix[]? mask)
        => mask is null || mask.Length != image.ChannelCount || !mask.Any(static m => m.Any()) ? new HiddenDefects(image) : new HiddenDefects(image, mask);

    /// <summary>A frame whose known defects read as their neighbours for as long as this lives (<see cref="Hide"/>).</summary>
    internal sealed class HiddenDefects : IDisposable
    {
        private readonly (float[,] Plane, BitMatrix Mask, float[] Own)[] _hidden;

        internal HiddenDefects(Image image) => (Image, _hidden) = (image, []);

        internal HiddenDefects(Image image, BitMatrix[] mask)
        {
            _hidden = new (float[,], BitMatrix, float[])[mask.Length];
            for (var c = 0; c < mask.Length; c++)
            {
                var plane = image.GetChannelArray(c);
                var own = new List<float>();
                for (var y = 0; y < image.Height; y++)
                {
                    for (var x = mask[c].NextSetBit(y, 0); x >= 0; x = mask[c].NextSetBit(y, x + 1))
                    {
                        own.Add(plane[y, x]);
                    }
                }
                _hidden[c] = (plane, mask[c], [.. own]);
                Replace(plane, plane, mask[c], StepOf(image), noise: null);
            }
            // The same planes in a picture of its own: what one remembers of its samples (its stars, the levels of its colours) is not the other's.
            Image = new Image([.. _hidden.Select(static each => each.Plane)], image.BitDepth, image.MaxValue, image.MinValue, image.Pedestal, image.ImageMeta);
        }

        /// <summary>The frame without its defects; the very one that was given where the mask holds nothing.</summary>
        public Image Image { get; }

        public void Dispose()
        {
            foreach (var (plane, mask, own) in _hidden)
            {
                var next = 0;
                for (var y = 0; y < plane.GetLength(0); y++)
                {
                    for (var x = mask.NextSetBit(y, 0); x >= 0; x = mask.NextSetBit(y, x + 1))
                    {
                        plane[y, x] = own[next++];
                    }
                }
            }
        }
    }

    // How far off the next photosite of the same colour is.
    private static int StepOf(Image image) => image.ChannelCount == 1 && image.ImageMeta.SensorType is SensorType.RGGB ? 2 : 1;

    // Every masked sample of `from` as its neighbours have it, written into `to`, which may be the same plane: a masked one is asked for nothing but itself.
    private static void Replace(float[,] from, float[,] to, BitMatrix mask, int step, BlockNoise? noise)
    {
        var (height, width) = (from.GetLength(0), from.GetLength(1));
        Span<float> n = stackalloc float[24];
        for (var y = 0; y < height; y++)
        {
            for (var x = mask.NextSetBit(y, 0); x >= 0; x = mask.NextSetBit(y, x + 1))
            {
                if (noise is not null && OnAStar(from, mask, noise, y, x) is { } star)
                {
                    to[y, x] = star;
                    continue;
                }
                var count = 0;
                for (var ring = 1; ring <= 2 && count < 3; ring++)
                {
                    count = 0;
                    for (var dy = -ring; dy <= ring; dy++)
                    {
                        var ny = y + dy * step;
                        if (ny < 0 || ny >= height)
                        {
                            continue;
                        }
                        for (var dx = -ring; dx <= ring; dx++)
                        {
                            var nx = x + dx * step;
                            if ((dy == 0 && dx == 0) || nx < 0 || nx >= width || mask[ny, nx] || !float.IsFinite(from[ny, nx]))
                            {
                                continue;
                            }
                            n[count++] = from[ny, nx];
                        }
                    }
                }
                if (count > 0)
                {
                    to[y, x] = Middle(n[..count]);
                }
            }
        }
    }

    // The photosites beside a masked one stand out from their surroundings by more than so many noises, in the middle, where a star lies on it: twice what
    // eight of them do by chance. Then it is believed up to so many times what they stand out by, a small star's top being some four times as high. What
    // is higher is the photosite's own and says nothing of the star, which is taken for so many times theirs.
    private const float StarNoises = 1f, BelievedTimes = 7f, StarTimes = 3f;

    /// <summary>
    /// The value of a masked photosite that a star lies on; null where none does.
    /// </summary>
    /// <remarks>
    /// <para>The middle one of its own colour is two photosites off, where a small star has next to no light: put in its place it takes the star's whole top
    /// off, in that colour. A night whose sky moves hits another star in every frame; in one that never moves it is the same star every time. What a hot photosite still has once the
    /// dark is off is little beside a star: on the Rosette of 2021-12-31 (eleven subs that never moved, a camera without a cooler, 1 % masked) 3.5
    /// noises of the stack in the middle, 22 at the worst hundredth. So the photosites beside it, which on a mosaic are of the other colours, are asked whether a star is there.</para>
    /// <para>Measured there on good photosites with such a rest put on them (2026-12-27), the mean of the eleven subs against the true one: at 728 star tops of 30 to 100 noises
    /// half of the errors lie between 1 % and 8 % of the star's height, and nine in ten between 17 % too dark and 18 % too bright, where the plain replacement loses all of
    /// it. On plain sky the plain replacement stays: a bounded value runs dark there.</para>
    /// </remarks>
    private static float? OnAStar(float[,] data, BitMatrix mask, BlockNoise noise, int y, int x)
    {
        if (!float.IsFinite(data[y, x]) || MiddleTwoOff(data, mask, y, x) is not { } ground || noise.At(y, x) is not { } own)
        {
            return null;
        }
        Span<float> beside = stackalloc float[8];
        var count = 0;
        for (var ny = Math.Max(y - 1, 0); ny <= Math.Min(y + 1, data.GetLength(0) - 1); ny++)
        {
            for (var nx = Math.Max(x - 1, 0); nx <= Math.Min(x + 1, data.GetLength(1) - 1); nx++)
            {
                if (!mask[ny, nx] && float.IsFinite(data[ny, nx]) && MiddleTwoOff(data, mask, ny, nx) is { } around && noise.At(ny, nx) is { } spread)
                {
                    beside[count++] = (data[ny, nx] - around) / spread;
                }
            }
        }
        var stands = count >= 3 ? Middle(beside[..count]) * own : 0f;
        if (!(stands > StarNoises * own))
        {
            return null;
        }
        var over = Math.Max(data[y, x] - ground, 0f);
        return ground + (over <= BelievedTimes * stands ? over : StarTimes * stands);
    }

    // The middle one of the eight photosites two off, all of a photosite's own colour on a mosaic; null where fewer than three can be used.
    private static float? MiddleTwoOff(float[,] data, BitMatrix mask, int y, int x)
    {
        Span<float> some = stackalloc float[8];
        var count = 0;
        for (var dy = -2; dy <= 2; dy += 2)
        {
            var ny = y + dy;
            if (ny < 0 || ny >= data.GetLength(0))
            {
                continue;
            }
            for (var dx = -2; dx <= 2; dx += 2)
            {
                var nx = x + dx;
                if ((dy != 0 || dx != 0) && nx >= 0 && nx < data.GetLength(1) && !mask[ny, nx] && float.IsFinite(data[ny, nx]))
                {
                    some[count++] = data[ny, nx];
                }
            }
        }
        return count >= 3 ? Middle(some[..count]) : null;
    }

    private static float Middle(Span<float> some)
    {
        some.Sort();
        return (some.Length & 1) == 1 ? some[some.Length / 2] : 0.5f * (some[(some.Length / 2) - 1] + some[some.Length / 2]);
    }

    /// <summary>
    /// How much a photosite differs by chance from the middle one two off, by block of the frame and by which photosite of a mosaic's cell it is. Read when it is asked for,
    /// from a part of the block's photosites. Read any closer about a bright star it would be the star's own wings.
    /// </summary>
    private sealed class BlockNoise(float[,] data, BitMatrix mask)
    {
        private const int Side = 64, Stride = 8, Least = 16;

        private readonly int _across = (data.GetLength(1) + Side - 1) / Side;
        private readonly float?[] _known = new float?[((data.GetLength(0) + Side - 1) / Side) * ((data.GetLength(1) + Side - 1) / Side) * 4];

        /// <summary>The noise at a photosite; null where its block has too few to say, or none at all.</summary>
        public float? At(int y, int x)
        {
            ref var known = ref _known[((((y / Side) * _across) + (x / Side)) * 4) + ((y & 1) * 2) + (x & 1)];
            var noise = known ??= Read((y / Side * Side) + (y & 1), (x / Side * Side) + (x & 1));
            return noise > 0 ? noise : null;
        }

        private float Read(int top, int left)
        {
            Span<float> off = stackalloc float[Side / Stride * (Side / Stride)];
            var count = 0;
            for (var y = top; y < Math.Min(top + Side, data.GetLength(0)); y += Stride)
            {
                for (var x = left; x < Math.Min(left + Side, data.GetLength(1)); x += Stride)
                {
                    if (!mask[y, x] && float.IsFinite(data[y, x]) && MiddleTwoOff(data, mask, y, x) is { } middle)
                    {
                        off[count++] = Math.Abs(data[y, x] - middle);
                    }
                }
            }
            return count >= Least ? 1.4826f * Middle(off[..count]) : 0f;
        }
    }

    /// <summary>
    /// Masks one LATTICE of a channel -- the whole channel (<paramref name="step"/> 1), or one Bayer
    /// position of a mosaic (<paramref name="step"/> 2) -- in two SEPARATE phases, which is the whole
    /// point of the shape:
    ///
    /// <list type="number">
    /// <item>Converge a noise scale (median + MAD) by iterative kappa-sigma
    /// over the strided sample, guarded by <paramref name="maxMaskedFraction"/>.</item>
    /// <item>Choose the final threshold by walking sigma DOWN from the caller's
    /// value while the flagged count stays inside
    /// <paramref name="targetMaskedFraction"/>, then mask once.</item>
    /// </list>
    ///
    /// <para><b>Why they must be separate.</b> The original single loop grew
    /// the mask AND re-derived the noise scale from the surviving sample on
    /// every iteration. Since the mask only ever grows, the sample only ever
    /// shrinks, so the estimate could only tighten and the threshold could only
    /// fall -- positive feedback the moment the threshold reached the bulk of
    /// the distribution. Estimating the scale ONCE, from a sample the final
    /// threshold has not touched, removes that coupling structurally rather
    /// than bounding it. The guard in phase 1 remains as a backstop for a
    /// pathological dark.</para>
    /// </summary>
    /// <param name="data">The whole channel. Only the lattice is read and only the lattice is written.</param>
    /// <param name="mask">Full-channel mask, shared by every lattice of that channel.</param>
    /// <param name="label">How this lattice names itself in the log, e.g. <c>ch=0 cfa=(1,1) B</c>.</param>
    /// <param name="yStart">First row of the lattice.</param>
    /// <param name="xStart">First column of the lattice.</param>
    /// <param name="step">1 for a whole channel, 2 for one Bayer position of a mosaic.</param>
    private static void MaskLattice(
        float[,] data, BitMatrix mask, string label,
        int yStart, int xStart, int step,
        float sigmaThreshold, int maxIterations, float convergenceFraction,
        float maxMaskedFraction, float targetMaskedFraction,
        ILogger? logger)
    {
        var h = data.GetLength(0);
        var w = data.GetLength(1);
        // The lattice's own extent, which is what every fraction below is measured against: a budget
        // of a quarter-frame lattice has to mean the same thing as a budget of a whole channel, or
        // the four CFA phases would each be allowed four times the defects.
        var latH = (h - yStart + step - 1) / step;
        var latW = (w - xStart + step - 1) / step;
        if (latH <= 0 || latW <= 0)
        {
            return;
        }
        var totalPx = (long)latH * latW;
        var convergenceFloor = (long)(totalPx * convergenceFraction);
        var runawayCeiling = maxMaskedFraction > 0f
            ? (long)(totalPx * maxMaskedFraction)
            : long.MaxValue;

        // Strided sample collected once; reused (with exclusion filtering)
        // across the estimation iterations. Positions are no longer needed:
        // phase 1 works purely on the sample, and the single full-lattice pass
        // happens in phase 2 once the threshold is settled.
        var sampleCount = ((latH + StatStride - 1) / StatStride) * ((latW + StatStride - 1) / StatStride);
        var sampleValues = new float[sampleCount];
        var idx = 0;
        for (var ly = 0; ly < latH; ly += StatStride)
        {
            for (var lx = 0; lx < latW; lx += StatStride)
            {
                sampleValues[idx++] = data[yStart + ly * step, xStart + lx * step];
            }
        }
        var totalSample = idx;

        // One strided sample stands for this many real pixels, which is how a
        // sample-side count is compared against the whole-frame guard and
        // convergence floor without a full-channel pass per iteration.
        var pixelsPerSample = totalSample > 0 ? totalPx / (double)totalSample : 1.0;

        var excluded = new bool[totalSample];
        var workBuf = new float[totalSample];
        var acceptedMedian = 0f;
        var acceptedMad = 0f;
        var haveEstimate = false;
        var iterRan = 0;

        // PHASE 1: converge a noise scale. Nothing here builds the mask.
        for (var iter = 0; iter < maxIterations; iter++)
        {
            iterRan = iter + 1;

            // Filter the strided sample to positions not yet excluded. After
            // iter 0 these are guaranteed non-hot (we just excluded the hot
            // ones), so the median + MAD anchor to the inlier distribution.
            var liveCount = 0;
            for (var i = 0; i < totalSample; i++)
            {
                if (!excluded[i])
                {
                    workBuf[liveCount++] = sampleValues[i];
                }
            }
            // Degenerate: every strided sample has been excluded. Stop -- the
            // channel's distribution is so contaminated that one more iteration
            // would have no signal to anchor against.
            if (liveCount == 0)
            {
                break;
            }

            Array.Sort(workBuf, 0, liveCount);
            var median = workBuf[liveCount / 2];

            // Reuse the buffer for the absolute-deviation array. We've
            // already consumed the sorted samples to read the median.
            for (var i = 0; i < liveCount; i++)
            {
                workBuf[i] = MathF.Abs(workBuf[i] - median);
            }
            Array.Sort(workBuf, 0, liveCount);
            var mad = workBuf[liveCount / 2];

            // MAD = 0 on cooled-CMOS bias-dominated darks: at -5C on an
            // IMX571, 60s of dark current is sub-ADU, so the master dark
            // is essentially uniform bias with a long hot-pixel tail.
            // 50%+ of pixels collapse to a single quantized value, the
            // median absolute deviation is 0 by construction, and the
            // textbook threshold (median + sigma * MAD) degenerates to
            // the median itself -- which would mark half the channel as
            // "hot". Fall back to the median of the NON-ZERO absolute
            // deviations: this anchors the noise scale to the typical
            // step between the bias floor and the next-quantized level
            // (a few ADU on this sensor), ignoring the degenerate
            // delta-function at exactly the bias level.
            if (mad <= 0f)
            {
                // Find the first non-zero deviation. workBuf is sorted
                // ascending, so a linear scan from the start lands on the
                // first non-zero entry quickly (most zeros are clustered
                // at the bottom).
                var firstNonZero = 0;
                while (firstNonZero < liveCount && workBuf[firstNonZero] <= 0f) firstNonZero++;
                if (firstNonZero >= liveCount)
                {
                    // Truly uniform channel (every strided sample
                    // identical). Can't recover a noise scale; bail.
                    logger?.LogDebug("  hot-pixel {Lattice} iter={Iter}: every strided sample identical to median; stopping",
                        label, iter);
                    break;
                }
                // Median of the non-zero deviation tail.
                mad = workBuf[firstNonZero + (liveCount - firstNonZero) / 2];
                logger?.LogDebug("  hot-pixel {Lattice} iter={Iter}: MAD=0 (bias-dominated dark); using non-zero-tail MAD={Mad:F4}",
                    label, iter, mad);
            }

            var threshold = median + sigmaThreshold * GaussianFactor * mad;

            // Exclude, on the SAMPLE only. Exclusions grow monotonically: a
            // sample excluded in iter K stays excluded, because it was
            // identified with the cleanest statistics available at the time and
            // re-admitting it would contaminate the very estimate that
            // excluded it.
            long newlyExcluded = 0;
            for (var i = 0; i < totalSample; i++)
            {
                if (!excluded[i] && sampleValues[i] > threshold)
                {
                    excluded[i] = true;
                    newlyExcluded++;
                }
            }
            var estimatedFullFrame = (long)(newlyExcluded * pixelsPerSample);

            logger?.LogDebug(
                "  hot-pixel {Lattice} iter={Iter}: median={Med:F4} mad={Mad:F4} threshold={T:F4} sample-excluded={Excluded} (~{Est} px)",
                label, iter, median, mad, threshold, newlyExcluded, estimatedFullFrame);

            // RUNAWAY GUARD. Iteration 0 is always accepted: its median + MAD
            // come from the complete strided sample with nothing excluded, so
            // it is the most trustworthy estimate available and there is
            // nothing earlier to fall back to. From iteration 1 on, a pass that
            // would flag more than the ceiling has put its threshold inside the
            // bulk rather than the defect tail, which means its MAD has already
            // collapsed; keep the previous estimate and stop.
            if (iter > 0 && estimatedFullFrame > runawayCeiling)
            {
                logger?.LogWarning(
                    "  hot-pixel {Lattice} iter={Iter}: refining the noise scale would flag ~{Est} px (over the {Ceiling} px guard); keeping the iter-{Prev} estimate median={Med:F4} mad={Mad:F4}",
                    label, iter, estimatedFullFrame, runawayCeiling, iter - 1, acceptedMedian, acceptedMad);
                break;
            }

            acceptedMedian = median;
            acceptedMad = mad;
            haveEstimate = true;

            // Convergence: newly-excluded below the absolute floor, or exactly
            // zero (full convergence). Iter 0 always excludes something in
            // practice; subsequent iters tail off.
            if (newlyExcluded == 0 || estimatedFullFrame < convergenceFloor)
            {
                break;
            }
        }

        if (!haveEstimate)
        {
            logger?.LogWarning(
                "  hot-pixel {Lattice}: no usable noise scale (uniform or fully contaminated lattice); masking nothing",
                label);
            return;
        }

        // PHASE 2: choose the threshold against the defect budget, then mask
        // once. The noise scale is now FIXED, so lowering sigma can only lower
        // the threshold and can only raise the count -- monotone, with no path
        // back into the estimate. That is what makes walking down safe here
        // when it was catastrophic inside the old combined loop.
        //
        // A photosite is judged by how far it stands above its OWN NEIGHBOURS (the median of the up to 8
        // around it on this lattice), not above the lattice's median. A defect is a delta; a sensor's warm
        // corner is a smooth rise the dark subtracts like any other dark current. Against the lattice's
        // median the SV605CC's warm corner (916 against 804 ADU, falling off over 20 px) was flagged whole,
        // about 820 photosites, and as the subs of the Tarantula of 2026-10-17 moved only +-9 px no frame
        // filled that corner of the drizzled master, which kept a hole with 197 pixels at zero weight. On a
        // flat dark the two references agree to the neighbours' own noise, so a defect is found as before.
        var excess = ExcessOverNeighbours(data, yStart, xStart, step, latH, latW);
        var chosenSigma = sigmaThreshold;
        var chosenThreshold = chosenSigma * GaussianFactor * acceptedMad;
        var chosenCount = CountAbove(excess, chosenThreshold);

        if (targetMaskedFraction > 0f)
        {
            var budget = (long)(totalPx * targetMaskedFraction);
            if (chosenCount > budget)
            {
                // The caller's own sigma already exceeds the budget. Left alone
                // deliberately: the budget exists to let the threshold descend
                // safely, not to discard detections the caller asked for. A
                // dark that does this is worth looking at.
                logger?.LogWarning(
                    "  hot-pixel {Lattice}: sigma={Sigma:F2} already flags {Count} px, over the {Budget} px budget; not lowering further",
                    label, chosenSigma, chosenCount, budget);
            }
            else
            {
                while (chosenSigma * SigmaStepDown >= MinSigma)
                {
                    var nextSigma = chosenSigma * SigmaStepDown;
                    var nextThreshold = nextSigma * GaussianFactor * acceptedMad;
                    var nextCount = CountAbove(excess, nextThreshold);
                    if (nextCount > budget)
                    {
                        break;
                    }
                    chosenSigma = nextSigma;
                    chosenThreshold = nextThreshold;
                    chosenCount = nextCount;
                }
            }
        }

        // The chosen threshold gets the SAME guard the estimation loop has: no more of a lattice is masked than this. A
        // count past it is not a reason to mask nothing, which is what stood here until #453: the threshold is raised to where
        // that many are left, the photosites that stand out most. The dark of a camera without a cooler is where it happens (an
        // ASI294MC at 28 C for 240 s: 13.7 % of every lattice over eight sigma, all of it real dark current), and masking
        // nothing there left 1,963 coloured dots in the stack of a night whose frames never moved, 1,948 of them photosites
        // of the hottest hundredth. Masking too much cannot come back either: the eta Carinae dark that once lost its whole blue
        // plane to a threshold taken from red's floor is judged lattice by lattice now, by each photosite's own neighbours.
        if (chosenCount > runawayCeiling)
        {
            var (tooMany, tooLow) = (chosenCount, chosenThreshold);
            using var ranked = ScratchMemory.Rent<float>(excess.Length);
            var finite = ranked.GetSpan()[..StatisticsHelper.CompactFinite(MemoryMarshal.CreateReadOnlySpan(ref excess[0, 0], excess.Length), ranked.GetSpan())];
            chosenThreshold = StatisticsHelper.NthSmallest(finite, finite.Length - 1 - (int)runawayCeiling);
            chosenSigma = chosenThreshold / (GaussianFactor * acceptedMad);
            chosenCount = CountAbove(excess, chosenThreshold);
            logger?.LogWarning(
                "  hot-pixel {Lattice}: {Low:F1} over the neighbours flags {Count} px, {Pct:F2}% of the lattice and past the {Ceiling} px guard: a warm sensor. "
                + "Raised to {T:F1} (sigma={Sigma:F1}), so the {Kept} px that stand out most are masked.",
                label, tooLow, tooMany, tooMany * 100.0 / totalPx, runawayCeiling, chosenThreshold, chosenSigma, chosenCount);
        }

        for (var ly = 0; ly < latH; ly++)
        {
            var y = yStart + ly * step;
            for (var lx = 0; lx < latW; lx++)
            {
                if (excess[ly, lx] > chosenThreshold)
                {
                    mask[y, xStart + lx * step] = true;
                }
            }
        }

        logger?.LogInformation(
            "  hot-pixel {Lattice}: {Count} px ({Pct:F3}% of lattice) at sigma={Sigma:F2}, {T:F4} over the neighbours (median={Med:F4} mad={Mad:F4}, {Iters} estimation iter(s))",
            label, chosenCount, chosenCount * 100.0 / totalPx, chosenSigma, chosenThreshold,
            acceptedMedian, acceptedMad, iterRan);
    }

    /// <summary>
    /// Each lattice pixel's value minus the median of its 8 neighbours ON THE SAME LATTICE (a mosaic's
    /// neighbours of one colour, <paramref name="step"/> 2 apart), NaN where the pixel is not finite or has no
    /// finite neighbour. An even count takes the mean of the two middle values. A neighbour past the edge
    /// MIRRORS about the edge pixel, so a border pixel is judged by 8 neighbours as an interior one is: with
    /// only the 5 on its side, a dark with any structure across the edge read a ring of false defects.
    /// </summary>
    internal static float[,] ExcessOverNeighbours(float[,] data, int yStart, int xStart, int step, int latH, int latW)
    {
        var excess = new float[latH, latW];
        // Away from the edges all eight are there, and eight pixels are done at once wherever they and their neighbours have a value.
        var network = new MedianNetwork(8);
        ParallelFor.RunBands(latH, (from, to) =>
        {
            Span<float> n = stackalloc float[8];
            for (var ly = from; ly < to; ly++)
            {
                for (var lx = 0; lx < latW;)
                {
                    if (step <= 2 && ly > 0 && lx > 0 && ly < latH - 1 && lx + Vector256<float>.Count < latW && ExcessOfEight(ly, lx))
                    {
                        lx += Vector256<float>.Count;
                        continue;
                    }
                    excess[ly, lx] = ExcessOf(ly, lx, n);
                    lx++;
                }
            }
        });
        return excess;

        bool ExcessOfEight(int ly, int lx)
        {
            Span<Vector256<float>> beside = stackalloc Vector256<float>[8];
            var its = Eight(ly, lx);
            var finite = Vector256.Equals(its - its, Vector256<float>.Zero);
            for (var i = 0; i < beside.Length; i++)
            {
                // Those about a pixel, row by row, itself left out.
                var at = i < 4 ? i : i + 1;
                var one = Eight(ly + (at / 3) - 1, lx + (at % 3) - 1);
                finite &= Vector256.Equals(one - one, Vector256<float>.Zero);
                beside[i] = one;
            }
            if (!Vector256.EqualsAll(finite.AsInt32(), Vector256<int>.AllBitsSet))
            {
                return false;
            }
            (its - network.Of(beside)).StoreUnsafe(ref excess[ly, lx]);
            return true;
        }

        // Eight pixels of the lattice in a row.
        Vector256<float> Eight(int ly, int lx)
        {
            ref var first = ref data[yStart + (ly * step), xStart + (lx * step)];
            return step == 1 ? Vector256.LoadUnsafe(ref first) : EverySecond.Eight(ref first);
        }

        float ExcessOf(int ly, int lx, Span<float> n)
        {
            var v = data[yStart + ly * step, xStart + lx * step];
            var count = 0;
            for (var dy = -1; dy <= 1; dy++)
            {
                var ny = Mirror(ly + dy, latH);
                for (var dx = -1; dx <= 1; dx++)
                {
                    var nx = Mirror(lx + dx, latW);
                    if ((dy == 0 && dx == 0) || (ny == ly && nx == lx))
                    {
                        continue;
                    }
                    var u = data[yStart + ny * step, xStart + nx * step];
                    if (float.IsFinite(u))
                    {
                        n[count++] = u;
                    }
                }
            }
            if (!float.IsFinite(v) || count == 0)
            {
                return float.NaN;
            }
            var some = n[..count];
            some.Sort();
            var median = (count & 1) == 1 ? some[count / 2] : 0.5f * (some[(count / 2) - 1] + some[count / 2]);
            return v - median;
        }

        // About the edge sample, never repeating it; a lattice one pixel wide has nothing to mirror to.
        static int Mirror(int i, int length)
            => i < 0 ? Math.Min(-i, length - 1) : i >= length ? Math.Max((2 * (length - 1)) - i, 0) : i;
    }

    /// <summary>Lattice pixels whose excess is strictly above <paramref name="threshold"/>. Kept separate
    /// so the budget walk reads as "how many would this threshold flag" without
    /// allocating or mutating a mask per candidate.</summary>
    internal static long CountAbove(float[,] excess, float threshold)
    {
        if (excess.Length == 0)
        {
            return 0;
        }
        var values = MemoryMarshal.CreateReadOnlySpan(ref excess[0, 0], excess.Length);
        // Each lane counts its own: one that is above holds -1.
        var (above, limit, i) = (Vector<int>.Zero, new Vector<float>(threshold), 0);
        for (; i <= values.Length - Vector<float>.Count; i += Vector<float>.Count)
        {
            above -= Vector.GreaterThan(new Vector<float>(values[i..]), limit);
        }
        var count = (long)Vector.Sum(above);
        for (; i < values.Length; i++)
        {
            count += values[i] > threshold ? 1 : 0;
        }
        return count;
    }
}

using System;
using System.Collections.Immutable;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading;
using System.Threading.Tasks;
using static TianWen.Lib.Stat.StatisticsHelper;

namespace TianWen.Lib.Imaging;

public partial class Image
{
    /// <summary>
    /// Computes luminance stretch statistics (pedestal, median, MAD) from a color image.
    /// Builds a Rec. 709 luminance channel and computes histogram statistics on it.
    /// Falls back to channel 0 stats for mono images.
    /// </summary>
    /// <remarks>
    /// <b>A Bayer mosaic is measured IN PLACE, over every photosite with equal weight</b> -- a
    /// luminance in all but the weighting, and the same stat the viewer document takes for a mosaic.
    /// It used to materialise a full debayer to reach the Rec. 709 path, which is three scalars bought
    /// with a whole interpolated three-plane copy of the frame: on a 6000x4000 OSC sub that is some
    /// 288 MB allocated and thrown away. No caller ever paid it -- the document passes
    /// <see cref="DebayerAlgorithm.None"/> and computes the mosaic case itself, and the test harness
    /// guards on <c>ChannelCount >= 3</c>, which a mosaic is not -- so this was a trap standing open
    /// for the next caller rather than a cost anything was bearing.
    /// <para>The <c>debayerAlgorithm</c> parameter went with it, rather than staying as a dead knob
    /// that selects nothing: the mosaic branch was the only thing it ever fed.</para>
    /// </remarks>
    public async Task<(float Pedestal, float Median, float MAD)> GetLumaStretchStatsAsync(CancellationToken cancellationToken = default)
    {
        if (imageMeta.SensorType is SensorType.RGGB)
        {
            return GetPedestralMedianAndMADScaledToUnit(0);
        }

        if (ChannelCount < 3)
        {
            return GetPedestralMedianAndMADScaledToUnit(0);
        }

        return await Task.Run(() =>
        {
            var (_, width, height) = Shape;
            var needsNorm = !IsUnitReferred;
            var normFactor = 1.0f / MaxValue;

            // Rented: the luma plane is read once, for a median and a MAD, and was a new full-size array on
            // every call (every colour document, so every live master a planetary stack publishes). Every
            // sample is written below, so a recycled plane carries nothing in.
            var lumaChannel = Array2DPool<float>.Rent(height, width);
            try
            {
                var lumaMin = lumaChannel.Length > 0 ? BuildLumaPlane(lumaChannel, needsNorm, normFactor) : float.MaxValue;
                if (lumaMin == float.MaxValue) lumaMin = 0f;

                var lumaImage = new Image([lumaChannel], BitDepth.Float32, 1.0f, lumaMin, 0f,
                    imageMeta with { SensorType = SensorType.Monochrome });
                // Its bins in parallel row bands: this is a document open's statistic, and with no running
                // sum kept, a band's counts are all there is to merge.
                return lumaImage.PedestralMedianAndMadScaledToUnit(0, pixelStride: 1, cfa: null, inBands: true, lumaImage.CanvasToLeaveOut());
            }
            finally
            {
                Array2DPool<float>.Return(lumaChannel);
            }
        }, cancellationToken);
    }

    // A chunk has to hold this many pixels for another chunk to pay for its thread.
    private const int MinPixelsPerLumaChunk = 1 << 20;

    /// <summary>
    /// The Rec. 709 luminance of every pixel into <paramref name="luma"/> (NaN where any channel is NaN), and
    /// the minimum of the rest: bit for bit what the one-pixel-at-a-time loop this replaced wrote and returned.
    /// </summary>
    /// <remarks>
    /// <para><b>Four pixels at a time, in parallel chunks.</b> A pixel's luminance depends on that pixel alone,
    /// and each lane computes it with <c>LumaWeighting.Rec709.ToLuma</c>'s own expression and order, so the plane
    /// is the loop's.</para>
    /// <para><b>The minimum is order-free but for one thing: the sign of a zero.</b> The loop kept the first of
    /// equal values (<c>l &lt; min</c>), and -0 equals +0. So the chunks find the minimum, and a zero minimum is
    /// then the FIRST zero in walk order: with no negative value anywhere, that is the one the loop settled on
    /// and never replaced. The minimum becomes the luminance image's pedestal, so its sign reaches the
    /// statistic.</para>
    /// <para>Internal for its test, which holds the plane and the minimum to the scalar loop.</para>
    /// </remarks>
    internal float BuildLumaPlane(float[,] luma, bool needsNorm, float normFactor, int minPixelsPerChunk = MinPixelsPerLumaChunk)
    {
        var n = luma.Length;
        // Residency resolved ONCE, and every plane read as a flat span: this loop went through the
        // Planes accessor three times per pixel, which is the per-sample residency check Image.cs
        // documents at +8.7 to +20.3 percent on the resample loops, on top of a [y, x] index each.
        var r = GetChannelArray(0);
        var g = GetChannelArray(1);
        var b = GetChannelArray(2);
        var chunks = Math.Clamp(n / Math.Max(1, minPixelsPerChunk), 1, Environment.ProcessorCount);

        float min;
        if (chunks == 1)
        {
            min = LumaRange(r, g, b, luma, 0, n, needsNorm, normFactor);
        }
        else
        {
            var chunkMins = new float[chunks];
            ParallelFor.Run(chunks, chunk =>
            {
                var start = (int)((long)n * chunk / chunks);
                var end = (int)((long)n * (chunk + 1) / chunks);
                chunkMins[chunk] = LumaRange(r, g, b, luma, start, end, needsNorm, normFactor);
            });

            min = float.MaxValue;
            foreach (var chunkMin in chunkMins)
            {
                if (chunkMin < min)
                {
                    min = chunkMin;
                }
            }
        }

        if (min == 0f)
        {
            var plane = MemoryMarshal.CreateReadOnlySpan(ref luma[0, 0], n);
            for (var i = 0; i < n; i++)
            {
                if (plane[i] == 0f)
                {
                    return plane[i];
                }
            }
        }

        return min;
    }

    // Pixels [start, end) of the luminance plane, and their minimum by the loop's rule within the range.
    private static float LumaRange(float[,] rPlane, float[,] gPlane, float[,] bPlane, float[,] lumaPlane, int start, int end, bool needsNorm, float normFactor)
    {
        var n = lumaPlane.Length;
        var r = MemoryMarshal.CreateReadOnlySpan(ref rPlane[0, 0], n);
        var g = MemoryMarshal.CreateReadOnlySpan(ref gPlane[0, 0], n);
        var b = MemoryMarshal.CreateReadOnlySpan(ref bPlane[0, 0], n);
        var luma = MemoryMarshal.CreateSpan(ref lumaPlane[0, 0], n);
        var (wR, wG, wB) = LumaWeighting.Rec709.Weights;
        var min = float.MaxValue;
        var i = start;

        if (Vector128.IsHardwareAccelerated)
        {
            var vWR = Vector128.Create(wR);
            var vWG = Vector128.Create(wG);
            var vWB = Vector128.Create(wB);
            var vNorm = Vector128.Create(normFactor);
            var vNaN = Vector128.Create(float.NaN);
            var vMin = Vector128.Create(float.MaxValue);
            ref var rOrigin = ref MemoryMarshal.GetReference(r);
            ref var gOrigin = ref MemoryMarshal.GetReference(g);
            ref var bOrigin = ref MemoryMarshal.GetReference(b);
            ref var lumaOrigin = ref MemoryMarshal.GetReference(luma);
            for (; i + 4 <= end; i += 4)
            {
                var rv = Vector128.LoadUnsafe(ref rOrigin, (nuint)i);
                var gv = Vector128.LoadUnsafe(ref gOrigin, (nuint)i);
                var bv = Vector128.LoadUnsafe(ref bOrigin, (nuint)i);
                // Tested before the normalisation, as the loop tested the channels as read.
                var ordered = Vector128.Equals(rv, rv) & Vector128.Equals(gv, gv) & Vector128.Equals(bv, bv);
                if (needsNorm)
                {
                    rv *= vNorm;
                    gv *= vNorm;
                    bv *= vNorm;
                }

                // ToLuma's expression and order: wR * r + wG * g, then + wB * b.
                var l = vWR * rv + vWG * gv + vWB * bv;
                var lane = Vector128.ConditionalSelect(ordered, l, vNaN);
                lane.StoreUnsafe(ref lumaOrigin, (nuint)i);
                // The loop's rule per lane: a NaN never compares less, and an equal value never replaces.
                vMin = Vector128.ConditionalSelect(Vector128.LessThan(lane, vMin), lane, vMin);
            }

            for (var k = 0; k < 4; k++)
            {
                var laneMin = vMin.GetElement(k);
                if (laneMin < min)
                {
                    min = laneMin;
                }
            }
        }

        for (; i < end; i++)
        {
            var rv = r[i];
            var gv = g[i];
            var bv = b[i];
            if (float.IsNaN(rv) || float.IsNaN(gv) || float.IsNaN(bv))
            {
                luma[i] = float.NaN;
            }
            else
            {
                if (needsNorm) { rv *= normFactor; gv *= normFactor; bv *= normFactor; }
                var l = LumaWeighting.Rec709.ToLuma(rv, gv, bv);
                luma[i] = l;
                if (l < min) min = l;
            }
        }

        return min;
    }

    /// <summary>
    /// Computes the stretch parameters (shadows, midtones, highlights, rescale) from channel statistics.
    /// These can be passed as GPU shader uniforms to perform the stretch on the GPU.
    /// </summary>
    public static (double Shadows, double Midtones, double Highlights, double Rescale) ComputeStretchParameters(
        float median, float mad, double stretchFactor, double shadowsClipping)
    {
        double shadows, midtones, highlights, rescale;

        if (median > 0.5)
        {
            shadows = 0f;
            highlights = median - shadowsClipping * mad * MAD_TO_SD;
            rescale = 1.0 / (highlights - 0);
            midtones = MidtonesTransferFunction(stretchFactor, 1f - (highlights - median) * rescale);
        }
        else
        {
            shadows = median + shadowsClipping * mad * MAD_TO_SD;
            rescale = 1.0 / (1.0 - shadows);
            midtones = MidtonesTransferFunction(stretchFactor, (median - shadows) * rescale);
            highlights = 1;
        }

        return (shadows, midtones, highlights, rescale);
    }

    /// <summary>
    /// Midtones Transfer Function (PixInsight STF formula).
    /// Maps [0,1] → [0,1] with midtone balance controlling the curve shape.
    /// This is the single source of truth: the GLSL shader reimplements the same formula.
    /// </summary>
    /// <summary>
    /// Slope of <see cref="MidtonesTransferFunction"/> at <paramref name="value"/>:
    /// <c>d/dx MTF(m, x) = m(1 - m) / ((2m - 1)x - m)^2</c>.
    /// </summary>
    /// <remarks>
    /// The stretch is steep near black, so a small LINEAR perturbation becomes a much larger stretched
    /// one, by exactly this factor to first order. That is what converts a noise measurement taken in
    /// one domain into the other: the training manifest's <c>NoiseMad</c> columns are stretched-domain
    /// numbers, and an injector that has to add noise in LINEAR units needs the local slope to divide
    /// by. Exact for the transform, first-order in the perturbation, which is the right order for a
    /// sigma that sits far below the level it is measured at.
    /// </remarks>
    public static double MidtonesTransferFunctionSlope(double midToneBalance, double value)
    {
        var d = Math.FusedMultiplyAdd(Math.FusedMultiplyAdd(2, midToneBalance, -1), Math.Clamp(value, 0, 1d), -midToneBalance);
        return midToneBalance * (1 - midToneBalance) / (d * d);
    }

    public static double MidtonesTransferFunction(double midToneBalance, double value)
    {
        var clamped = Math.Clamp(value, 0, 1d);
        if (value == clamped)
        {
            return (midToneBalance - 1) * value / Math.FusedMultiplyAdd(Math.FusedMultiplyAdd(2, midToneBalance, -1), value, - midToneBalance);
        }
        else
        {
            return clamped;
        }
    }

    /// <summary>
    /// Derives the PixInsight midtones balance β such that
    /// <see cref="MidtonesTransferFunction"/>(β, <paramref name="origMedian"/>) ==
    /// <paramref name="targetMedian"/>.
    /// </summary>
    /// <remarks>
    /// The bare PixInsight STF formula <c>MTF(m, x) = (m - 1)·x / ((2m - 1)·x - m)</c>
    /// always lands <c>MTF(m, m) = 0.5</c>. When you want a stretch that lands an
    /// empirical median at a chosen output median (e.g. 0.25 to match
    /// SetiAstroSuite Pro's AI4 NAFNet pre-stretch), translate the parameters via
    /// this helper and then call <see cref="MidtonesTransferFunction"/> directly:
    /// <c>var β = MidtonesBalanceFor(origMed, 0.25); MTF(β, origMed) == 0.25</c>.
    /// Used by <see cref="MtfStretch"/> / <see cref="MtfUnstretch"/>; exposed
    /// publicly so callers can do scalar previews without instantiating an
    /// <see cref="Image"/>.
    /// </remarks>
    public static double MidtonesBalanceFor(double origMedian, double targetMedian)
        => origMedian * (targetMedian - 1.0)
           / (targetMedian * (2.0 * origMedian - 1.0) - origMedian);

    /// <summary>
    /// Adaptive per-channel MTF stretch: subtract each channel's minimum
    /// (auto-pedestal) then apply <see cref="MidtonesTransferFunction"/> with the
    /// midtones balance that maps the channel's shifted median to
    /// <paramref name="targetMedian"/>. Returns a new image with the stretched
    /// data in [0, 1]; the source is not mutated.
    /// </summary>
    /// <remarks>
    /// This is the *input-normalisation* stretch used by ML pipelines that
    /// expect a specific histogram shape (e.g. SetiAstroSuite Pro's AI4 NAFNet
    /// models expect <paramref name="targetMedian"/> = 0.25). It is intentionally
    /// the bare-minimum stretch -- min subtract + MTF, nothing else. Compare
    /// with <see cref="StretchChannelCpu"/>, which is the full *display* pipeline
    /// (pedestal + background-neutralisation + WB + shadows + MTF + rescale).
    /// <para>The forward stretch is round-trippable via <see cref="MtfUnstretch"/>
    /// using the <paramref name="origMin"/> + <paramref name="balances"/> tuple
    /// returned here. NaN inputs are preserved verbatim.</para>
    /// </remarks>
    /// <param name="targetMedian">Output median each channel's median is mapped to.</param>
    /// <param name="origMin">Out: per-channel minimum that was subtracted before MTF.</param>
    /// <param name="balances">Out: per-channel midtones balance β used in the MTF.</param>
    public Image MtfStretch(double targetMedian, out float[] origMin, out double[] balances)
    {
        (origMin, balances) = MtfStretchParameters(targetMedian);
        return MtfStretchWith(origMin, balances);
    }

    /// <summary>
    /// The per-channel parameters <see cref="MtfStretch"/> measures, without applying them: each
    /// channel's minimum, and the midtones balance that maps its median above that minimum to
    /// <paramref name="targetMedian"/>. <see cref="MtfStretchWith"/> applies them, and the two together
    /// ARE <see cref="MtfStretch"/>, bit for bit.
    /// </summary>
    /// <remarks>
    /// <para><paramref name="exclude"/> keeps pixels out of the MEASUREMENT only (the transform still maps
    /// every pixel): how a caller keeps the canvas ring (<see cref="AbsentPixels"/>) from becoming every
    /// channel's floor. See <see cref="MinAndShiftedMedian"/>.</para>
    /// <para>When a channel is all NaN (or all excluded), or its shifted median is 0 (a flat plane), the
    /// balance is undefined, and 0.5 is used: the MTF is then the identity in [0, 1], so the stretch is a
    /// no-op on that channel and the unstretch (1 - β = 0.5) stays one too.</para>
    /// </remarks>
    public (float[] OrigMin, double[] Balances) MtfStretchParameters(double targetMedian, BitMatrix? exclude = null)
    {
        var channels = ChannelCount;
        var origMin = new float[channels];
        var balances = new double[channels];
        // Each channel is measured on its own (a full-frame selection, the stretch's main cost), so the channels
        // run side by side; every answer is the serial one.
        ParallelFor.Run(channels, c =>
        {
            var (min, median) = MinAndShiftedMedian(c, exclude);
            origMin[c] = min;
            balances[c] = median > 0f ? MidtonesBalanceFor(median, targetMedian) : 0.5;
        });

        return (origMin, balances);
    }

    /// <summary>
    /// <see cref="MtfStretchParameters"/> with each channel's black point set by its SKY NOISE and not by its darkest
    /// pixel: the black point is <paramref name="blackPointSigma"/> sky-noise sigma (<see cref="TryEstimateSkyNoise"/>)
    /// under the channel's median, and the balance maps the median, which then stands that far above it, to
    /// <paramref name="targetMedian"/>. <see cref="MtfStretchWith"/> applies them as it applies the measured ones.
    /// </summary>
    /// <remarks>
    /// <para><b>Why.</b> A channel's minimum is one pixel. On 123 colour masters it lay 8 to 228 sky sigma under the sky,
    /// and three pixels of a frame decided how hard a model fed this stretch saw every star in it: two nights of one
    /// field, differing by those pixels, came out as two different pictures (#2309). A depth in noise sigma is the same
    /// on every frame and moves by nothing when a dark pixel does.</para>
    /// <para><b>A pixel under the black point is clipped to it</b> by <see cref="MtfStretchWith"/> and comes back from
    /// <see cref="MtfUnstretch"/> at the black point, so its own value is lost. At 40 sigma that is a hole or a dead
    /// pixel, never sky.</para>
    /// </remarks>
    /// <param name="targetMedian">Output median each channel's median is mapped to.</param>
    /// <param name="blackPointSigma">How many sky-noise sigma under its median each channel's black point lies; over 0.</param>
    /// <param name="exclude">Pixels left out of the median and of the noise (the canvas ring).</param>
    /// <exception cref="InvalidOperationException">A channel has no sky noise to give
    /// (<see cref="TryEstimateSkyNoise"/> answered <see langword="false"/>): a black point by noise cannot be set, and
    /// falling back to the minimum would put the frame in another domain without a word.</exception>
    public (float[] OrigMin, double[] Balances) MtfStretchParametersFromSkyNoise(double targetMedian, double blackPointSigma, BitMatrix? exclude = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blackPointSigma);
        var channels = ChannelCount;
        var origMin = new float[channels];
        var balances = new double[channels];
        var measured = new bool[channels];
        // As in MtfStretchParameters, each channel is measured on its own, so they run side by side.
        ParallelFor.Run(channels, c =>
        {
            if (!TryEstimateSkyNoise(c, exclude, out var sigma))
            {
                return;
            }
            var (min, shiftedMedian) = MinAndShiftedMedian(c, exclude);
            var above = blackPointSigma * sigma;
            origMin[c] = (float)(min + (double)shiftedMedian - above);
            balances[c] = MidtonesBalanceFor(above, targetMedian);
            measured[c] = true;
        });
        var missing = Array.IndexOf(measured, false);
        if (missing >= 0)
        {
            throw NoSkyNoise(missing);
        }

        return (origMin, balances);
    }

    /// <summary>
    /// <see cref="MtfStretchParameters"/> with each channel's black point at a low QUANTILE of its pixels rather than at its
    /// darkest one: the value <paramref name="blackPointQuantile"/> of the way up the channel's measured pixels, and the
    /// balance mapping the median, which then stands that far above it, to <paramref name="targetMedian"/>.
    /// <see cref="MtfStretchWith"/> applies them as it applies the measured ones.
    /// </summary>
    /// <remarks>
    /// <para><b>Why (#2309, R11).</b> The minimum is one pixel, and one negative pit inside a saturated star set the green
    /// channel's black point of the comet frame of 2026-05-11 at 209 sky sigma under its median where red's and blue's lay at
    /// 34 and 47: a model's grey output unstretched green there (#2642). At the 1e-5 quantile the three channels lie at 25.0,
    /// 24.6 and 24.8 sigma. Where no such pixel exists the quantile is the minimum's neighbour (the Tarantula scorecard
    /// master: 9.3 / 11.0 / 10.2 sigma at the minimum, 8.1 / 10.2 / 9.0 at the quantile), so a frame is stretched almost as
    /// every model before was trained, which a depth in sky sigma is not (R4i, R10: a 40 sigma depth took the Tarantula's
    /// bright peaks).</para>
    /// <para><b>A pixel under the black point is clipped to it</b> by <see cref="MtfStretchWith"/>, as under a depth: at
    /// 1e-5 that is the frame's darkest hundred-thousandth.</para>
    /// </remarks>
    /// <param name="targetMedian">Output median each channel's median is mapped to.</param>
    /// <param name="blackPointQuantile">The share of each channel's measured pixels that lies under its black point; in
    /// (0, 0.5).</param>
    /// <param name="exclude">Pixels left out of the quantile and of the median (the canvas ring).</param>
    public (float[] OrigMin, double[] Balances) MtfStretchParametersFromQuantile(double targetMedian, double blackPointQuantile, BitMatrix? exclude = null)
    {
        if (!(blackPointQuantile > 0 && blackPointQuantile < 0.5))
        {
            throw new ArgumentOutOfRangeException(nameof(blackPointQuantile), blackPointQuantile, "a black point's quantile lies in (0, 0.5)");
        }
        var channels = ChannelCount;
        var origMin = new float[channels];
        var balances = new double[channels];
        // As in MtfStretchParameters, each channel is measured on its own, so they run side by side.
        ParallelFor.Run(channels, c =>
        {
            var (black, shiftedMedian) = QuantileAndShiftedMedian(c, blackPointQuantile, exclude);
            origMin[c] = black;
            balances[c] = shiftedMedian > 0f ? MidtonesBalanceFor(shiftedMedian, targetMedian) : 0.5;
        });

        return (origMin, balances);
    }

    /// <summary>How far under the quantile, in sky sigma (<see cref="TryEstimateSkyNoise"/>), a bounded depth's black point may
    /// go (<see cref="TryBoundedSkyNoiseBlackPoint"/>, #2870): the darkest region's own noise stands above it rather than across
    /// it. Part of the bounded rule as a model's contract states it (a depth and a quantile together), so another value is
    /// another rule and needs a contract field of its own before it changes.</summary>
    public const double BlackPointBoundMarginSigma = 3.0;

    /// <summary>
    /// One channel's black point by a depth in sky noise bounded by a quantile (#2870), and how far the channel's median stands
    /// above it. The black point is the depth's (<see cref="MtfStretchParametersFromSkyNoise"/>), unless the value at
    /// <paramref name="blackPointQuantile"/> (<see cref="QuantileAndShiftedMedian"/>) less
    /// <see cref="BlackPointBoundMarginSigma"/> sky sigma lies lower, and then that. The one routine of the rule: the training
    /// export, the model runner and the training board's photo all come through here
    /// (<c>ChunkedNafnetRunner.InputStretchParameters</c> says why each part of it is what it is).
    /// </summary>
    /// <param name="channel">The channel to measure.</param>
    /// <param name="blackPointSigma">How many sky-noise sigma under its median the depth's black point lies; over 0.</param>
    /// <param name="blackPointQuantile">The quantile that bounds it; in (0, 0.5).</param>
    /// <param name="exclude">Pixels left out of every measurement (the canvas ring).</param>
    /// <param name="blackPoint">The black point, in the image's own units; NaN when there is none to give.</param>
    /// <param name="medianAbove">The channel's median above <paramref name="blackPoint"/>, which the balance is made from.</param>
    /// <returns><see langword="false"/> when the channel has no sky noise to count a depth in.</returns>
    public bool TryBoundedSkyNoiseBlackPoint(int channel, double blackPointSigma, double blackPointQuantile, BitMatrix? exclude,
        out float blackPoint, out double medianAbove)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blackPointSigma);
        if (!(blackPointQuantile > 0 && blackPointQuantile < 0.5))
        {
            throw new ArgumentOutOfRangeException(nameof(blackPointQuantile), blackPointQuantile, "a black point's quantile lies in (0, 0.5)");
        }
        if (!TryEstimateSkyNoise(channel, exclude, out var sigma))
        {
            (blackPoint, medianAbove) = (float.NaN, double.NaN);
            return false;
        }
        var (min, shiftedMedian) = MinAndShiftedMedian(channel, exclude);
        medianAbove = blackPointSigma * sigma;
        blackPoint = (float)(min + (double)shiftedMedian - medianAbove);
        var (atQuantile, _) = QuantileAndShiftedMedian(channel, blackPointQuantile, exclude);
        var floor = atQuantile - (BlackPointBoundMarginSigma * sigma);
        if (floor < blackPoint)
        {
            // The median is read back from the depth's black point, a float, as every export and model of this rule had it.
            var median = blackPoint + (blackPointSigma * sigma);
            (blackPoint, medianAbove) = ((float)floor, median - floor);
        }
        return true;
    }

    /// <summary>
    /// <see cref="MtfStretchParametersFromSkyNoise"/> with each channel's depth bounded by a quantile of its pixels
    /// (<see cref="TryBoundedSkyNoiseBlackPoint"/>), so that real dark sky lying further under the median than the depth is not
    /// clipped. A frame whose sky reaches no deeper than the depth gets the depth's parameters to the bit.
    /// </summary>
    /// <param name="targetMedian">Output median each channel's median is mapped to.</param>
    /// <param name="blackPointSigma">How many sky-noise sigma under its median the depth's black point lies; over 0.</param>
    /// <param name="blackPointQuantile">The quantile that bounds it; in (0, 0.5).</param>
    /// <param name="exclude">Pixels left out of every measurement (the canvas ring).</param>
    /// <exception cref="InvalidOperationException">A channel has no sky noise to give, as
    /// <see cref="MtfStretchParametersFromSkyNoise"/> refuses it.</exception>
    public (float[] OrigMin, double[] Balances) MtfStretchParametersFromBoundedSkyNoise(double targetMedian, double blackPointSigma,
        double blackPointQuantile, BitMatrix? exclude = null)
    {
        var channels = ChannelCount;
        var origMin = new float[channels];
        var balances = new double[channels];
        var measured = new bool[channels];
        // As in MtfStretchParameters, each channel is measured on its own, so they run side by side.
        ParallelFor.Run(channels, c =>
        {
            if (TryBoundedSkyNoiseBlackPoint(c, blackPointSigma, blackPointQuantile, exclude, out var black, out var above))
            {
                origMin[c] = black;
                balances[c] = MidtonesBalanceFor(above, targetMedian);
                measured[c] = true;
            }
        });
        var missing = Array.IndexOf(measured, false);
        return missing < 0 ? (origMin, balances) : throw NoSkyNoise(missing);
    }

    private static InvalidOperationException NoSkyNoise(int channel)
        => new($"channel {channel} has no {SkyNoiseBlock} px block free of absent pixels with noise in it, so there is no sky noise to set a black point by");

    /// <summary>
    /// One channel's value at <paramref name="quantile"/> of its measured pixels (the black point of
    /// <see cref="MtfStretchParametersFromQuantile"/>) and its median above that value, NaN and <paramref name="exclude"/>
    /// skipped as <see cref="MinAndShiftedMedian"/> skips them. The value is the order statistic at rank
    /// <c>floor(quantile * (count - 1))</c>, so a quantile under one pixel's share is the minimum itself.
    /// </summary>
    /// <remarks>An all-NaN or all-excluded channel answers 0 and 0, as <see cref="MinAndShiftedMedian"/> does.</remarks>
    public (float BlackPoint, float ShiftedMedian) QuantileAndShiftedMedian(int channel, double quantile, BitMatrix? exclude = null)
    {
        var (_, width, height) = Shape;
        if (exclude is { } shape && (shape.Rows != height || shape.Columns != width))
        {
            throw new ArgumentException(
                $"exclude is {shape.Columns}x{shape.Rows} and the image {width}x{height}", nameof(exclude));
        }

        var src = GetChannelSpan(channel);
        var pixelCount = width * height;
        using var scratch = ScratchMemory.Rent<float>(pixelCount);
        var values = scratch.AsSpan();
        var count = 0;
        if (exclude is { } skip)
        {
            for (var y = 0; y < height; y++)
            {
                var words = skip.RowWords(y);
                var row = src.Slice(y * width, width);
                for (var x = 0; x < width; x++)
                {
                    var v = row[x];
                    if (!float.IsNaN(v) && (words[x >> 6] & (1ul << (x & 63))) == 0) values[count++] = v;
                }
            }
        }
        else
        {
            for (var i = 0; i < pixelCount; i++)
            {
                var v = src[i];
                if (!float.IsNaN(v)) values[count++] = v;
            }
        }
        if (count == 0)
        {
            return (0f, 0f);
        }

        var measured = values[..count];
        var black = NthSmallest(measured, (int)Math.Floor(quantile * (count - 1)));
        // NthSmallest reorders the span; the median does not depend on the order it is handed.
        var median = MedianFast(measured);
        return (black, median - black);
    }

    /// <summary>
    /// One channel's minimum and its median above that minimum, NaN skipped: the two numbers the NAFNet
    /// pre-stretch reads, both its linearity test and the stretch itself, so the two cannot disagree
    /// about what the frame's floor is.
    /// </summary>
    /// <remarks>
    /// <para><b>A pixel set in <paramref name="exclude"/> is not measured.</b> The reason it exists is the
    /// canvas ring: counted, a ring's exact zero is the minimum, so a frame's whole sky becomes "median
    /// above the floor", which read 0.20 to 0.26 on three real masters whose ringless neighbours read
    /// 0.06 (see <see cref="AbsentPixels"/>). Only what the caller names is skipped; an interior zero is
    /// a measurement and still counts.</para>
    /// <para>An all-NaN or all-excluded channel answers a minimum of 0 and a median of 0, the values the
    /// stretch has always fallen back to.</para>
    /// </remarks>
    /// <param name="channel">The channel to measure.</param>
    /// <param name="exclude">Pixels to leave out, <c>[row, column]</c> over this image's own geometry.</param>
    public (float Min, float ShiftedMedian) MinAndShiftedMedian(int channel, BitMatrix? exclude = null)
    {
        var (_, width, height) = Shape;
        if (exclude is { } shape && (shape.Rows != height || shape.Columns != width))
        {
            throw new ArgumentException(
                $"exclude is {shape.Columns}x{shape.Rows} and the image {width}x{height}", nameof(exclude));
        }

        var src = GetChannelSpan(channel);
        var pixelCount = width * height;

        var min = float.PositiveInfinity;
        if (exclude is { } skip)
        {
            for (var y = 0; y < height; y++)
            {
                var words = skip.RowWords(y);
                var row = src.Slice(y * width, width);
                for (var x = 0; x < width; x++)
                {
                    var v = row[x];
                    if (!float.IsNaN(v) && v < min && (words[x >> 6] & (1ul << (x & 63))) == 0) min = v;
                }
            }
        }
        else
        {
            for (var i = 0; i < pixelCount; i++)
            {
                var v = src[i];
                if (!float.IsNaN(v) && v < min) min = v;
            }
        }
        if (float.IsPositiveInfinity(min)) min = 0f;

        using var scratch = ScratchMemory.Rent<float>(pixelCount);
        var shifted = scratch.AsSpan();
        var count = 0;
        if (exclude is { } skipped)
        {
            for (var y = 0; y < height; y++)
            {
                var words = skipped.RowWords(y);
                var row = src.Slice(y * width, width);
                for (var x = 0; x < width; x++)
                {
                    var v = row[x];
                    if (!float.IsNaN(v) && (words[x >> 6] & (1ul << (x & 63))) == 0) shifted[count++] = v - min;
                }
            }
        }
        else
        {
            for (var i = 0; i < pixelCount; i++)
            {
                var v = src[i];
                if (!float.IsNaN(v)) shifted[count++] = v - min;
            }
        }

        return (min, count > 0 ? MedianFast(shifted[..count]) : 0f);
    }

    /// <summary>
    /// The forward <see cref="MtfStretch"/> with the parameters GIVEN rather than measured: subtract
    /// <paramref name="origMin"/> per channel, then apply the MTF with <paramref name="balances"/>.
    /// The exact inverse of <see cref="MtfUnstretch"/>, and the same operation
    /// <see cref="MtfStretch"/> performs after it has derived those two from the image.
    /// </summary>
    /// <remarks>
    /// This exists for training pairs, where both sides must land in ONE domain
    /// (docs/plans/deconvolver-training.md section 2). A degraded frame's own minimum and median move
    /// a little against its target's, so a pair stretched with each side's own parameters encodes the
    /// stretch difference as signal and the net learns to undo the stretch instead of the degradation.
    /// The target's parameters are the honest choice: at inference there is no target, the input IS
    /// the frame, and its own parameters are what the exporter's input side would have had.
    /// <para>A second consequence makes the whole exporter cheap: with the parameters fixed by the
    /// target, the transform is pointwise and identical everywhere, so a degradation can be applied to
    /// one CELL rather than to the whole canvas per draw.</para>
    /// </remarks>
    /// <param name="origMin">Per-channel minimum to subtract; length must be the channel count.</param>
    /// <param name="balances">Per-channel midtones balance; length must be the channel count.</param>
    public Image MtfStretchWith(ReadOnlySpan<float> origMin, ReadOnlySpan<double> balances)
    {
        var (channels, width, height) = Shape;
        ArgumentOutOfRangeException.ThrowIfNotEqual(origMin.Length, channels);
        ArgumentOutOfRangeException.ThrowIfNotEqual(balances.Length, channels);

        var pixelCount = width * height;
        var newData = CreateChannelData(channels, height, width);
        var mins = origMin.ToArray();
        var betas = balances.ToArray();
        // Pointwise, so it runs in parallel row bands over every channel at once with every value unchanged; a
        // cell-sized image stays on the calling thread, where scheduling would cost more than the work.
        const int bandRows = 64;
        var bands = (height + bandRows - 1) / bandRows;
        void StretchBand(int job)
        {
            var c = job / bands;
            var y0 = (job % bands) * bandRows;
            var rows = Math.Min(bandRows, height - y0);
            var plane = Planes[c].Data;
            var src = MemoryMarshal.CreateReadOnlySpan(ref plane[0, 0], pixelCount).Slice(y0 * width, rows * width);
            var dst = MemoryMarshal.CreateSpan(ref newData[c][0, 0], pixelCount).Slice(y0 * width, rows * width);
            var min = mins[c];
            var beta = betas[c];
            for (var i = 0; i < src.Length; i++)
            {
                var v = src[i];
                if (float.IsNaN(v))
                {
                    dst[i] = float.NaN;
                }
                else
                {
                    var shifted = v - min;
                    if (shifted < 0f) shifted = 0f;  // float wobble guard, as in MtfStretch
                    dst[i] = (float)MidtonesTransferFunction(beta, shifted);
                }
            }
        }
        if (pixelCount < (1 << 17))
        {
            for (var job = 0; job < channels * bands; job++)
            {
                StretchBand(job);
            }
        }
        else
        {
            ParallelFor.Run(channels * bands, StretchBand);
        }

        return new Image(newData, BitDepth.Float32, 1.0f, 0f, 0f, ImageMeta);
    }

    /// <summary>
    /// Applies the PixInsight MTF formula with a <i>fixed</i> midtones balance
    /// to every pixel (no per-channel auto-targeting). The companion to
    /// <see cref="MtfStretch"/>: same underlying curve, but the curve is the
    /// SAME for every channel and every input median. Use this when the data's
    /// channel median doesn't represent the "interesting" tonal anchor --
    /// notably for stars-only plates after star removal, where the median is
    /// near zero (mostly background pixels with sparse bright peaks) and
    /// auto-targeting that median to e.g. 0.25 would lift the background by
    /// 250x and saturate every star.
    /// </summary>
    /// <param name="midtones">Midtones balance in (0, 1). 0.5 = identity;
    /// values &lt; 0.5 lift shadows (typical stretch); &gt; 0.5 darkens.</param>
    public Image FixedMidtonesStretch(double midtones)
    {
        var (channels, width, height) = Shape;
        var pixelCount = width * height;
        var newData = CreateChannelData(channels, height, width);
        for (var c = 0; c < channels; c++)
        {
            var src = GetChannelSpan(c);
            var dst = MemoryMarshal.CreateSpan(ref newData[c][0, 0], pixelCount);
            for (var i = 0; i < pixelCount; i++)
            {
                var v = src[i];
                dst[i] = float.IsNaN(v) ? float.NaN : (float)MidtonesTransferFunction(midtones, v);
            }
        }
        return new Image(newData, BitDepth.Float32, 1.0f, 0f, 0f, imageMeta);
    }

    /// <summary>
    /// Frank Sackenheim's StarStretch curve from the SAS Pro / PixInsight
    /// StarStretch script: applies a single fixed-midtones MTF curve where
    /// <c>midtones = 1 / (3^amount + 1)</c>. Pure pass-through wrapper around
    /// <see cref="FixedMidtonesStretch"/> with the SAS Pro slider semantics
    /// baked in.
    /// </summary>
    /// <param name="amount">SAS Pro "amount" slider value. SAS Pro's UI default
    /// is 5.0 (factor = 243, midtones ≈ 0.004) -- aggressive lift designed
    /// for star plates extracted from already-stretched images. On linear
    /// stars-only plates (median near zero), values in the 1.5 - 3.0 range
    /// usually produce well-balanced stretches. Higher = stronger stretch.</param>
    public Image StarStretch(double amount) => FixedMidtonesStretch(1.0 / (Math.Pow(3.0, amount) + 1.0));

    /// <summary>
    /// Hyperbolic-arcsin stretch (Siril's <c>asinh</c> command). For
    /// multi-channel images each channel is scaled by a SHARED factor
    /// derived from per-pixel luminance, so chrominance is preserved by
    /// construction -- the right tool when star colour or any colour
    /// fidelity matters under stretching.
    /// </summary>
    /// <remarks>
    /// <para>Mono: <c>out = (in - bp) * asinh(in * β) / (in * asinh(β))</c></para>
    /// <para>Colour: <c>out_c = (in_c - bp) * asinh(luma * β) / (luma * asinh(β))</c>
    /// where <c>luma</c> is computed from the three channels via
    /// <paramref name="lumaWeighting"/> (Rec.709 default, matches the rest
    /// of the stretch pipeline).</para>
    /// <para>The <c>asinh(x)/x</c> term has a 0/0 form as <c>x → 0</c>;
    /// the limit is <c>β</c>. We switch to that limit below 1e-5 luma to
    /// avoid the singularity without introducing visible discontinuity.</para>
    /// <para>Per Siril's docs the formula scales ALL channels by the same
    /// luma-derived factor -- that's what preserves star colour. Verified
    /// by inspection: <c>out_r / out_g = (in_r - bp) / (in_g - bp)</c>,
    /// independent of β. So a blue star stays blue at any stretch strength,
    /// and a desaturation can only come from the <c>(in - bp)</c> term
    /// when one channel sits near the bp.</para>
    /// </remarks>
    /// <param name="beta">Stretch strength (Siril's "stretch" param).
    /// Typical range 1-1000. Larger = more aggressive lift. Default
    /// callers should pick based on linear vs already-stretched input
    /// (linear stars-only ~10-50, already-stretched starless ~3-10).</param>
    /// <param name="blackPoint">Subtracted from each channel before the
    /// scaled output. Use 0 for a pre-subtracted plate (e.g. stars-only
    /// after star-removal); use the post-stretch bg peak when stretching
    /// data that still has a bg pedestal. Range <c>[0, 1)</c>.</param>
    /// <param name="lumaWeighting">Weighting profile for the per-pixel
    /// luminance in the colour formula. Default <see cref="LumaWeighting.Rec709"/>;
    /// the codebase's <c>StretchUniforms.LumaWeights</c> convention.</param>
    public Image AsinhStretch(double beta, double blackPoint = 0.0, LumaWeighting lumaWeighting = LumaWeighting.Rec709)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(beta, 1.0);
        ArgumentOutOfRangeException.ThrowIfNegative(blackPoint);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(blackPoint, 1.0);

        var (channels, width, height) = Shape;
        var pixelCount = width * height;
        var newData = CreateChannelData(channels, height, width);
        var bp = (float)blackPoint;
        var betaF = (float)beta;
        var asinhBeta = (float)Math.Asinh(beta);
        var invAsinhBeta = 1f / asinhBeta;
        // Limit of asinh(luma * β) / luma as luma → 0 is β; precompute the
        // resulting scale = β / asinh(β) so the near-zero branch is a single
        // multiply.

        if (channels == 1)
        {
            var src = GetChannelSpan(0);
            var dst = MemoryMarshal.CreateSpan(ref newData[0][0, 0], pixelCount);
            for (var i = 0; i < pixelCount; i++)
            {
                var v = src[i];
                if (float.IsNaN(v)) { dst[i] = float.NaN; continue; }
                dst[i] = (v - bp) * AsinhLumaScale(v, betaF, invAsinhBeta);
            }
        }
        else if (channels >= 3)
        {
            var (wR, wG, wB) = lumaWeighting.Weights;
            var src0 = GetChannelSpan(0);
            var src1 = GetChannelSpan(1);
            var src2 = GetChannelSpan(2);
            var dst0 = MemoryMarshal.CreateSpan(ref newData[0][0, 0], pixelCount);
            var dst1 = MemoryMarshal.CreateSpan(ref newData[1][0, 0], pixelCount);
            var dst2 = MemoryMarshal.CreateSpan(ref newData[2][0, 0], pixelCount);
            for (var i = 0; i < pixelCount; i++)
            {
                var r = src0[i];
                var g = src1[i];
                var b = src2[i];
                if (float.IsNaN(r) || float.IsNaN(g) || float.IsNaN(b))
                {
                    dst0[i] = float.NaN; dst1[i] = float.NaN; dst2[i] = float.NaN;
                    continue;
                }
                var scale = AsinhLumaScale(wR * r + wG * g + wB * b, betaF, invAsinhBeta);
                dst0[i] = (r - bp) * scale;
                dst1[i] = (g - bp) * scale;
                dst2[i] = (b - bp) * scale;
            }
        }
        else
        {
            throw new NotSupportedException(
                $"AsinhStretch supports 1-channel (mono) or 3+ channel (RGB+) images; got {channels} channels.");
        }

        return new Image(newData, BitDepth.Float32, 1.0f, 0f, 0f, imageMeta);
    }

    /// <summary>
    /// The factor <see cref="AsinhStretch"/> multiplies a pixel by, from its luminance: <c>asinh(luma * beta) / (luma *
    /// asinh(beta))</c>, or its limit <c>beta / asinh(beta)</c> below 1e-5, where the ratio is 0/0. The one definition for the
    /// stretch and the star split's screen (<see cref="ScreenedStars"/>, the shader's star screen).
    /// </summary>
    /// <param name="invAsinhBeta">One over <c>asinh(beta)</c>, computed once by the caller.</param>
    public static float AsinhLumaScale(float luma, float beta, float invAsinhBeta)
        => luma < 1e-5f ? beta * invAsinhBeta : (float)Math.Asinh(luma * beta) * invAsinhBeta / luma;

    /// <summary>
    /// Estimates the background histogram peak (mode) of channel 0 by
    /// bucketing pixel values into a coarse 256-bin histogram and returning
    /// the bin centre of the most-populated bin. For stretched astro frames
    /// most pixels ARE background, so the mode is a good proxy for "where
    /// the sky sits" -- matches what a colour picker in Photoshop / Affinity
    /// reads when sampling background regions.
    /// </summary>
    /// <remarks>
    /// Channel 0 is enough for a calibration step -- the channels are usually
    /// close after background neutralisation. NaN values are skipped.
    /// Returns 0 if the channel is empty / all-NaN.
    /// </remarks>
    public float EstimateBackgroundPeak()
    {
        const int Bins = 256;
        Span<int> hist = stackalloc int[Bins];
        var src = GetChannelSpan(0);
        for (var i = 0; i < src.Length; i++)
        {
            var v = src[i];
            if (float.IsNaN(v)) continue;
            var clamped = Math.Clamp(v, 0f, 1f);
            var idx = Math.Min((int)(clamped * Bins), Bins - 1);
            hist[idx]++;
        }
        var peakIdx = 0;
        var peakCount = 0;
        for (var i = 0; i < Bins; i++)
        {
            if (hist[i] > peakCount) { peakCount = hist[i]; peakIdx = i; }
        }
        return (peakIdx + 0.5f) / Bins;
    }

    /// <summary>
    /// Estimates the rising edge of the histogram -- the pixel value at which
    /// the histogram first lifts off the floor on the way up to the main peak
    /// (background mode). This is the "where the histogram starts lifting up
    /// towards the peak" point Paul (Polymath Astro) and other GHS practitioners
    /// recommend as the GHS symmetry point on linear-input frames: stretching
    /// pivots around the lift-off so the noise floor below isn't dragged up but
    /// everything above (including the background bulk) gets the full curve.
    /// </summary>
    /// <remarks>
    /// Uses a 4096-bin histogram (~0.00024 step) on channel 0 -- enough
    /// resolution to land within ~0.0005 of Paul's hand-picked SP=0.003 for
    /// linear-bg ~0.005 frames. Walks LEFT from the mode bin and stops at the
    /// first bin whose count falls below <paramref name="thresholdFraction"/>
    /// of the peak. NaN values are skipped. Returns 0 if the channel is empty
    /// / all-NaN.
    /// </remarks>
    /// <param name="thresholdFraction">Fraction of the peak count below which
    /// a bin is considered "off the floor". Default 0.05 (5% of peak) -- low
    /// enough to find the true lift-off, high enough to ignore single-bin
    /// noise tails. Range (0, 1).</param>
    public float EstimateRisingEdge(int channel = 0, float thresholdFraction = 0.05f)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(channel);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(channel, ChannelCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(thresholdFraction);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(thresholdFraction, 1.0f);

        const int Bins = 4096;
        Span<int> hist = stackalloc int[Bins];
        var src = GetChannelSpan(channel);
        for (var i = 0; i < src.Length; i++)
        {
            var v = src[i];
            if (float.IsNaN(v)) continue;
            var clamped = Math.Clamp(v, 0f, 1f);
            var idx = Math.Min((int)(clamped * Bins), Bins - 1);
            hist[idx]++;
        }
        var peakIdx = 0;
        var peakCount = 0;
        for (var i = 0; i < Bins; i++)
        {
            if (hist[i] > peakCount) { peakCount = hist[i]; peakIdx = i; }
        }
        if (peakCount == 0) return 0f;

        var threshold = peakCount * thresholdFraction;
        var edgeIdx = peakIdx;
        while (edgeIdx > 0 && hist[edgeIdx] >= threshold) edgeIdx--;
        return (edgeIdx + 0.5f) / Bins;
    }

    /// <summary>
    /// Generalized Hyperbolic Stretch (Mike Cranfield's PixInsight script
    /// family, as ported in SAS Pro <c>ghs_dialog_pro.py</c>). Five-parameter
    /// tone curve with independent shadow / highlight protection points --
    /// addresses MTF's "single hyperbolic" limitation by exposing the
    /// protection regions as separate controls.
    /// </summary>
    /// <remarks>
    /// <para>The curve is constructed in a parametric (us, vp) form with
    /// us as the LUT index (uniform [0, 1]) and vp as the output at that
    /// index. The function passes through (0, 0), (0.5, SP), and (1, 1) by
    /// construction: input pixel value <c>x = us</c> maps to
    /// <c>output = vp(us)</c>. <see cref="BuildGhsLut"/> is exposed so the
    /// LUT can be inspected / tested separately from the per-pixel loop.</para>
    ///
    /// <para>LP / HP protection: linear blend between the raw GHS curve and
    /// identity in the respective region (below / above SP). <c>0</c> = no
    /// protection (raw GHS); <c>1</c> = full identity (no stretch in that
    /// region). The gamma tail (<paramref name="gamma"/>) is rarely needed
    /// and defaults to 1.0 (off).</para>
    /// </remarks>
    /// <param name="lnD">Stretch factor, in the user-facing
    /// <c>ln(D + 1)</c> convention from the PixInsight slider (the
    /// screenshot's <c>1.30</c> -- internally converts to
    /// <c>D = exp(lnD) - 1</c>). 0 = identity (no stretch); larger lifts
    /// the shadows more aggressively. Range &gt;= 0. Default <c>1.3</c>
    /// matches Paul (Polymath Astro)'s example case-1 (linear -> display)
    /// stretch.</param>
    /// <param name="b">Local stretch intensity. <b>Signed:</b> negative
    /// values pick the logarithmic / power-with-negative-B branches,
    /// zero picks the exponential branch, positive picks the
    /// hyperbolic / harmonic branch. Larger |b| = more focused stretch
    /// around SP. Range any finite double. Default <c>-1.0</c>
    /// (logarithmic) matches Paul's example settings.</param>
    /// <param name="sp">Symmetry point in [LP, HP]. <b>Input pixel value
    /// where the curve has maximum gradient</b> -- the inflection point.
    /// Typically set to the histogram lift-off (the linear bg peak) for
    /// stretch-from-linear use; the screenshot uses 0.57 for an
    /// already-MTF-stretched input. Default <c>0.5</c>.</param>
    /// <param name="lp">Lowlight (shadow) protection point in [0, SP].
    /// Below LP the curve is linear at the gradient evaluated at LP --
    /// hard floor that preserves shadow texture. Default <c>0.0</c>
    /// (no shadow protection).</param>
    /// <param name="hp">Highlight protection point in [SP, 1]. Above HP
    /// the curve is linear at the gradient evaluated at HP -- prevents
    /// the upper tail from being compressed to identity. Default
    /// <c>1.0</c> (no highlight protection).</param>
    public Image GeneralizedHyperbolicStretch(
        double lnD = 1.3,
        double b = -1.0,
        double sp = 0.5,
        double lp = 0.0,
        double hp = 1.0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lnD);
        ArgumentOutOfRangeException.ThrowIfNegative(sp);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sp, 1.0);
        ArgumentOutOfRangeException.ThrowIfNegative(lp);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lp, sp);
        ArgumentOutOfRangeException.ThrowIfLessThan(hp, sp);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(hp, 1.0);

        const int LutSize = 65536;
        var lut = new float[LutSize];
        BuildGhsLut(lut, lnD, b, sp, lp, hp);

        var (channels, width, height) = Shape;
        var pixelCount = width * height;
        var newData = CreateChannelData(channels, height, width);
        for (var c = 0; c < channels; c++)
        {
            var src = GetChannelSpan(c);
            var dst = MemoryMarshal.CreateSpan(ref newData[c][0, 0], pixelCount);
            ApplyLutToChannel(src, dst, lut);
        }
        return new Image(newData, BitDepth.Float32, 1.0f, 0f, 0f, imageMeta);
    }

    /// <summary>
    /// Per-channel GHS overload: applies a SEPARATE curve to each channel
    /// using the corresponding entry of <paramref name="lnD"/>,
    /// <paramref name="b"/>, <paramref name="sp"/>, <paramref name="lp"/>,
    /// <paramref name="hp"/>. PixInsight's "unlinked" stretch mode --
    /// useful when channels carry unequal bg levels (typical for an
    /// OSC drizzle without prior bg neutralisation), where the linked
    /// overload produces a colour cast.
    /// </summary>
    /// <remarks>
    /// All parameter arrays must have the same length as
    /// <see cref="ChannelCount"/>. Caller is responsible for deriving
    /// the per-channel parameters (typically: SP via
    /// <see cref="EstimateRisingEdge"/> per channel, LnD via
    /// <see cref="ConvergeGhsStretchFactor"/> per channel).
    /// </remarks>
    public Image GeneralizedHyperbolicStretchPerChannel(
        ReadOnlySpan<double> lnD, ReadOnlySpan<double> b,
        ReadOnlySpan<double> sp, ReadOnlySpan<double> lp,
        ReadOnlySpan<double> hp)
    {
        var (channels, width, height) = Shape;
        if (lnD.Length != channels || b.Length != channels || sp.Length != channels
            || lp.Length != channels || hp.Length != channels)
        {
            throw new ArgumentException(
                $"Per-channel parameter arrays must have length {channels} (got lnD={lnD.Length}, b={b.Length}, sp={sp.Length}, lp={lp.Length}, hp={hp.Length})");
        }

        const int LutSize = 65536;
        var lut = new float[LutSize];
        var pixelCount = width * height;
        var newData = CreateChannelData(channels, height, width);
        for (var c = 0; c < channels; c++)
        {
            BuildGhsLut(lut, lnD[c], b[c], sp[c], lp[c], hp[c]);
            var src = GetChannelSpan(c);
            var dst = MemoryMarshal.CreateSpan(ref newData[c][0, 0], pixelCount);
            ApplyLutToChannel(src, dst, lut);
        }
        return new Image(newData, BitDepth.Float32, 1.0f, 0f, 0f, imageMeta);
    }

    /// <summary>
    /// Maps every pixel in <paramref name="src"/> through
    /// <paramref name="lut"/> with linear interpolation between LUT
    /// entries; writes to <paramref name="dst"/>. NaN pixels pass through
    /// unmodified. Extracted to keep the linked + per-channel overloads
    /// from duplicating the per-pixel loop.
    /// </summary>
    private static void ApplyLutToChannel(ReadOnlySpan<float> src, Span<float> dst, ReadOnlySpan<float> lut)
    {
        var lutSize = lut.Length;
        for (var i = 0; i < src.Length; i++)
        {
            var v = src[i];
            if (float.IsNaN(v)) { dst[i] = float.NaN; continue; }
            var clamped = Math.Clamp(v, 0f, 1f);
            var idx = clamped * (lutSize - 1);
            var i0 = (int)idx;
            if (i0 >= lutSize - 1) { dst[i] = lut[lutSize - 1]; continue; }
            var frac = idx - i0;
            dst[i] = lut[i0] * (1f - frac) + lut[i0 + 1] * frac;
        }
    }

    /// <summary>
    /// Pre-computed coefficient set for one branch of the GHS curve. Each
    /// segment of the piecewise function (<c>z &lt; LP</c>,
    /// <c>LP &lt;= z &lt; SP</c>, <c>SP &lt;= z &lt;= HP</c>,
    /// <c>z &gt; HP</c>) reads its coefficients from this struct.
    /// <c>e2</c> / <c>e3</c> are only used by the power-form branches
    /// (<c>B != 0</c> and <c>B != -1</c>); other branches leave them at 0.
    /// Order + meaning match Mike Cranfield's reference PixInsight
    /// implementation (<c>GHSStretch.js</c> lines 902-1040). Internal so
    /// the convergence helper can probe coefficients independently of
    /// the LUT build.
    /// </summary>
    internal readonly record struct GhsCoefficients(
        double A1, double B1,
        double A2, double B2, double C2, double D2, double E2,
        double A3, double B3, double C3, double D3, double E3,
        double A4, double B4);

    /// <summary>
    /// Derives the 4-segment piecewise GHS coefficients for the supplied
    /// curve parameters. Faithful port of <c>GHSStretch.js</c> section 5
    /// (lines 902-1040). The output curve passes through <c>(0, 0)</c>
    /// and <c>(1, 1)</c> and is continuous at LP / SP / HP by construction.
    /// </summary>
    /// <param name="D">Stretch factor in linear units
    /// (<c>D = exp(lnD) - 1</c>); not the user-facing slider value.</param>
    /// <param name="b">Local stretch intensity (signed). The sign +
    /// magnitude select the branch:
    /// <c>b == -1</c> logarithmic, <c>b &lt; 0</c> power (negative b),
    /// <c>b == 0</c> exponential, <c>b &gt; 0</c> hyperbolic.</param>
    internal static GhsCoefficients ComputeGhsCoefficients(double D, double b, double sp, double lp, double hp)
    {
        double qlp, q0, qwp, q1, q;
        double a1, b1, a2, b2_, c2, d2, e2 = 0.0, a3, b3, c3, d3, e3 = 0.0, a4, b4;

        if (b == -1.0)
        {
            // Logarithmic branch: y = a + b * ln(c + d * z).
            qlp = -Math.Log(1.0 + D * (sp - lp));
            q0 = qlp - D * lp / (1.0 + D * (sp - lp));
            qwp = Math.Log(1.0 + D * (hp - sp));
            q1 = qwp + D * (1.0 - hp) / (1.0 + D * (hp - sp));
            q = 1.0 / (q1 - q0);

            a1 = 0.0;
            b1 = D / (1.0 + D * (sp - lp)) * q;

            a2 = -q0 * q;
            b2_ = -q;
            c2 = 1.0 + D * sp;
            d2 = -D;

            a3 = -q0 * q;
            b3 = q;
            c3 = 1.0 - D * sp;
            d3 = D;

            a4 = (qwp - q0 - D * hp / (1.0 + D * (hp - sp))) * q;
            b4 = q * D / (1.0 + D * (hp - sp));
        }
        else if (b < 0.0)
        {
            // Power branch with negative b: y = a + b * (c + d * z)^e.
            // Sign flip on b matches the reference's internal handling.
            var B = -b;
            qlp = (1.0 - Math.Pow(1.0 + D * B * (sp - lp), (B - 1.0) / B)) / (B - 1.0);
            q0 = qlp - D * lp * Math.Pow(1.0 + D * B * (sp - lp), -1.0 / B);
            qwp = (Math.Pow(1.0 + D * B * (hp - sp), (B - 1.0) / B) - 1.0) / (B - 1.0);
            q1 = qwp + D * (1.0 - hp) * Math.Pow(1.0 + D * B * (hp - sp), -1.0 / B);
            q = 1.0 / (q1 - q0);

            a1 = 0.0;
            b1 = D * Math.Pow(1.0 + D * B * (sp - lp), -1.0 / B) * q;

            a2 = (1.0 / (B - 1.0) - q0) * q;
            b2_ = -q / (B - 1.0);
            c2 = 1.0 + D * B * sp;
            d2 = -D * B;
            e2 = (B - 1.0) / B;

            a3 = (-1.0 / (B - 1.0) - q0) * q;
            b3 = q / (B - 1.0);
            c3 = 1.0 - D * B * sp;
            d3 = D * B;
            e3 = (B - 1.0) / B;

            a4 = (qwp - q0 - D * hp * Math.Pow(1.0 + D * B * (hp - sp), -1.0 / B)) * q;
            b4 = D * Math.Pow(1.0 + D * B * (hp - sp), -1.0 / B) * q;
        }
        else if (b == 0.0)
        {
            // Exponential branch: y = a + b * exp(c + d * z).
            qlp = Math.Exp(-D * (sp - lp));
            q0 = qlp - D * lp * Math.Exp(-D * (sp - lp));
            qwp = 2.0 - Math.Exp(-D * (hp - sp));
            q1 = qwp + D * (1.0 - hp) * Math.Exp(-D * (hp - sp));
            q = 1.0 / (q1 - q0);

            a1 = 0.0;
            b1 = D * Math.Exp(-D * (sp - lp)) * q;

            a2 = -q0 * q;
            b2_ = q;
            c2 = -D * sp;
            d2 = D;

            a3 = (2.0 - q0) * q;
            b3 = -q;
            c3 = D * sp;
            d3 = -D;

            a4 = (qwp - q0 - D * hp * Math.Exp(-D * (hp - sp))) * q;
            b4 = D * Math.Exp(-D * (hp - sp)) * q;
        }
        else
        {
            // b > 0: Hyperbolic / harmonic branch:
            // y = a + b * (c + d * z)^e with e = -1/b.
            qlp = Math.Pow(1.0 + D * b * (sp - lp), -1.0 / b);
            q0 = qlp - D * lp * Math.Pow(1.0 + D * b * (sp - lp), -(1.0 + b) / b);
            qwp = 2.0 - Math.Pow(1.0 + D * b * (hp - sp), -1.0 / b);
            q1 = qwp + D * (1.0 - hp) * Math.Pow(1.0 + D * b * (hp - sp), -(1.0 + b) / b);
            q = 1.0 / (q1 - q0);

            a1 = 0.0;
            b1 = D * Math.Pow(1.0 + D * b * (sp - lp), -(1.0 + b) / b) * q;

            a2 = -q0 * q;
            b2_ = q;
            c2 = 1.0 + D * b * sp;
            d2 = -D * b;
            e2 = -1.0 / b;

            a3 = (2.0 - q0) * q;
            b3 = -q;
            c3 = 1.0 - D * b * sp;
            d3 = D * b;
            e3 = -1.0 / b;

            a4 = (qwp - q0 - D * hp * Math.Pow(1.0 + D * b * (hp - sp), -(b + 1.0) / b)) * q;
            b4 = D * Math.Pow(1.0 + D * b * (hp - sp), -(b + 1.0) / b) * q;
        }

        return new GhsCoefficients(a1, b1, a2, b2_, c2, d2, e2, a3, b3, c3, d3, e3, a4, b4);
    }

    /// <summary>
    /// Evaluates the GHS curve at a single input value <paramref name="z"/>
    /// in <c>[0, 1]</c> given the pre-computed
    /// <paramref name="coeff"/> and the branch selector
    /// <paramref name="b"/>. The 4 piecewise regions are dispatched by
    /// comparing <c>z</c> against <c>lp</c> / <c>sp</c> / <c>hp</c>.
    /// </summary>
    internal static double EvaluateGhs(in GhsCoefficients coeff, double z, double b, double lp, double sp, double hp)
    {
        if (z < lp) return coeff.A1 + coeff.B1 * z;
        if (z > hp) return coeff.A4 + coeff.B4 * z;

        if (b == -1.0)
        {
            return z < sp
                ? coeff.A2 + coeff.B2 * Math.Log(coeff.C2 + coeff.D2 * z)
                : coeff.A3 + coeff.B3 * Math.Log(coeff.C3 + coeff.D3 * z);
        }
        if (b == 0.0)
        {
            return z < sp
                ? coeff.A2 + coeff.B2 * Math.Exp(coeff.C2 + coeff.D2 * z)
                : coeff.A3 + coeff.B3 * Math.Exp(coeff.C3 + coeff.D3 * z);
        }
        // Power form -- the (B-1)/B sign flip in the negative-b branch is
        // already baked into the coefficients (e2 / e3).
        return z < sp
            ? coeff.A2 + coeff.B2 * Math.Pow(coeff.C2 + coeff.D2 * z, coeff.E2)
            : coeff.A3 + coeff.B3 * Math.Pow(coeff.C3 + coeff.D3 * z, coeff.E3);
    }

    /// <summary>
    /// Populates <paramref name="lut"/> with the GHS tone curve sampled
    /// at uniform input values <c>i / (N - 1)</c>. Faithful port of
    /// Mike Cranfield's reference PixInsight script
    /// (<c>mikec1485/GHS/src/scripts/.../lib/GHSStretch.js</c>),
    /// 4 piecewise regions with branch selection on <paramref name="b"/>.
    /// </summary>
    /// <param name="lnD">User-facing slider value
    /// (<c>D_actual = exp(lnD) - 1</c>). 0 = identity.</param>
    /// <param name="b">Signed local stretch intensity.</param>
    /// <param name="sp">Symmetry point (input value where curve hinges).</param>
    /// <param name="lp">Shadow protection point.</param>
    /// <param name="hp">Highlight protection point.</param>
    internal static void BuildGhsLut(
        Span<float> lut, double lnD, double b, double sp, double lp, double hp)
    {
        var n = lut.Length;
        var D = Math.Exp(lnD) - 1.0;

        if (D <= 0.0)
        {
            // Identity (lnD == 0 or invalid). Caller validates lnD >= 0;
            // explicit identity here is robust against floating-point
            // rounding of exp(0) - 1 to a tiny negative.
            for (var i = 0; i < n; i++) lut[i] = (float)i / (n - 1);
            return;
        }

        var coeff = ComputeGhsCoefficients(D, b, sp, lp, hp);
        for (var i = 0; i < n; i++)
        {
            var z = (double)i / (n - 1);
            var y = EvaluateGhs(coeff, z, b, lp, sp, hp);
            lut[i] = (float)Math.Clamp(y, 0.0, 1.0);
        }

        // Monotonic correction (np.maximum.accumulate equivalent). Guards
        // against tiny non-monotonic dips that the floating-point arithmetic
        // can introduce near LP / SP / HP boundary transitions.
        var running = lut[0];
        for (var i = 1; i < n; i++)
        {
            if (lut[i] < running) lut[i] = running;
            else running = lut[i];
        }
    }

    /// <summary>
    /// Reinhard-style soft highlight compression. Below <paramref name="knee"/>
    /// the curve is identity (no change). Above <paramref name="knee"/> values
    /// are compressed by <c>v_out = knee + range · t / (1 + amount · t)</c>
    /// where <c>t = (v - knee) / (1 - knee)</c>. As <paramref name="amount"/>
    /// rises the asymptote of the compressed region drops further below 1.0,
    /// so saturated pixels get pulled back from clipping. Identity at the
    /// midpoint is preserved by virtue of <paramref name="knee"/> being above
    /// 0.5 in typical use. Pairs with <see cref="ReduceBackground"/>: bg-pull
    /// handles the low end, this handles the high end, the two are independent
    /// (asymmetric overall curve passing through (0.5, 0.5) at identity).
    /// </summary>
    /// <param name="knee">Threshold above which compression starts. Default
    /// <c>0.7</c> -- below the typical Frank-0.25 stretched median so the
    /// nebula-bright regions get gentle roll-off while pure mid-tones stay
    /// untouched. Range (0, 1).</param>
    /// <param name="amount">Compression strength. <c>0</c> = no compression
    /// (identity above knee); higher = stronger roll-off. <c>1.0</c> maps
    /// <c>v=1.0</c> to <c>knee + (1-knee)/2</c> -- a useful default that
    /// recovers ~half the headroom above the knee. Range &gt;= 0.</param>
    public Image CompressHighlights(double knee, double amount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(knee);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(knee, 1.0);
        ArgumentOutOfRangeException.ThrowIfNegative(amount);

        var (channels, width, height) = Shape;
        var pixelCount = width * height;
        var newData = CreateChannelData(channels, height, width);
        var k = (float)knee;
        var a = (float)amount;
        for (var c = 0; c < channels; c++)
        {
            var src = GetChannelSpan(c);
            var dst = MemoryMarshal.CreateSpan(ref newData[c][0, 0], pixelCount);
            for (var i = 0; i < pixelCount; i++)
            {
                var v = src[i];
                dst[i] = float.IsNaN(v) ? float.NaN : ApplyHdr(v, a, k);
            }
        }
        return new Image(newData, BitDepth.Float32, 1.0f, 0f, 0f, imageMeta);
    }

    /// <summary>
    /// Pulls background luminosity down via a symmetric S-curve through
    /// five control points: <c>(0,0), (bg, bg·c), (0.5, 0.5),
    /// (1-bg, 1-bg·c), (1, 1)</c>. Identity at the midpoint, symmetric
    /// around it, monotonic. Cubic Hermite spline interpolation between
    /// control points (smooth, no kinks). Matches the "reduce background
    /// luminosity" curve in Affinity / Photoshop workflows on stretched
    /// astro frames -- darken the histogram peak (background) while
    /// preserving highlights and bright structure.
    /// </summary>
    /// <param name="backgroundPeak">The X anchor of the low control point.
    /// Typically the histogram peak post-stretch (call
    /// <see cref="EstimateBackgroundPeak"/> to auto-derive). Must be in
    /// <c>(0, 0.5)</c>.</param>
    /// <param name="compression">How aggressively to pull the background
    /// down. The low control point is mapped to <c>backgroundPeak · compression</c>.
    /// Default <c>0.10</c> matches the empirically-measured 3/255 ≈ 0.012
    /// background in finished Affinity work (for a typical 0.112 stretched
    /// background peak). Must be in <c>(0, 1]</c>; 1.0 = no reduction.</param>
    public Image ReduceBackground(double backgroundPeak, double compression)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(backgroundPeak);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(backgroundPeak, 0.5);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(compression);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(compression, 1.0);

        // The display's own code, pixel for pixel: a colour plate through ReduceBackgroundRgb (the hue kept, as the viewer
        // and the shader's reduceBackgroundRgb), a mono one through ReduceBackgroundValue. A NaN channel stays NaN and the
        // pixel is scaled by its other channels.
        var (bg, k) = ((float)backgroundPeak, (float)compression);
        var (channels, width, height) = Shape;
        var pixelCount = width * height;
        var newData = CreateChannelData(channels, height, width);
        if (channels == 3)
        {
            var srcR = GetChannelSpan(0);
            var srcG = GetChannelSpan(1);
            var srcB = GetChannelSpan(2);
            var dstR = MemoryMarshal.CreateSpan(ref newData[0][0, 0], pixelCount);
            var dstG = MemoryMarshal.CreateSpan(ref newData[1][0, 0], pixelCount);
            var dstB = MemoryMarshal.CreateSpan(ref newData[2][0, 0], pixelCount);
            for (var i = 0; i < pixelCount; i++)
            {
                var (r, g, b) = (srcR[i], srcG[i], srcB[i]);
                var (rr, gg, bb) = (float.IsNaN(r) ? 0f : r, float.IsNaN(g) ? 0f : g, float.IsNaN(b) ? 0f : b);
                ReduceBackgroundRgb(ref rr, ref gg, ref bb, bg, k);
                dstR[i] = float.IsNaN(r) ? float.NaN : rr;
                dstG[i] = float.IsNaN(g) ? float.NaN : gg;
                dstB[i] = float.IsNaN(b) ? float.NaN : bb;
            }
        }
        else
        {
            for (var c = 0; c < channels; c++)
            {
                var src = GetChannelSpan(c);
                var dst = MemoryMarshal.CreateSpan(ref newData[c][0, 0], pixelCount);
                for (var i = 0; i < pixelCount; i++)
                {
                    var v = src[i];
                    dst[i] = float.IsNaN(v) ? float.NaN : ReduceBackgroundValue(v, bg, k);
                }
            }
        }
        return new Image(newData, BitDepth.Float32, 1.0f, 0f, 0f, imageMeta);
    }

    /// <summary>
    /// One stretched value through the <see cref="ReduceBackground"/> curve: the cubic Hermite through <c>(0, 0), (bg, bg c),
    /// (0.5, 0.5), (1 - bg, 1 - bg c), (1, 1)</c> with finite-difference tangents limited to keep it monotonic, the value
    /// clamped to [0, 1] first. The ONE
    /// definition, which the LUT, the render (<see cref="StretchUniforms.BackgroundSky"/>) and the shader's
    /// <c>reduceBackground</c> all follow. Outside its domain (<paramref name="backgroundPeak"/> not in (0, 0.5), or
    /// <paramref name="compression"/> not in (0, 1)) it is the identity.
    /// </summary>
    public static float ReduceBackgroundValue(float v, float backgroundPeak, float compression)
    {
        var bg = backgroundPeak;
        if (!(bg > 0f && bg < 0.5f && compression > 0f && compression < 1f))
        {
            return v;
        }
        var t = Math.Clamp(v, 0f, 1f);
        var bgY = bg * compression;

        // The two segment slopes either side of each control point; the curve is symmetric about (0.5, 0.5), so the
        // outer pair and the inner pair are the same numbers mirrored.
        var sOuter = bgY / bg;                          // (0,0)-(bg,bgY), and (1-bg,1-bgY)-(1,1)
        var sInner = (0.5f - bgY) / (0.5f - bg);        // (bg,bgY)-(0.5,0.5), and (0.5,0.5)-(1-bg,1-bgY)
        var mEdge = sOuter;
        // The averaged tangent at the sky point, held to three times each neighbouring secant (Fritsch and Carlson's
        // sufficient condition), or a bright sky under a strong compression (0.3 at 0.2) overshoots: the cubic dipped below
        // zero just above black. Inert at the defaults, where the average is already inside the bound.
        var mBg = MathF.Min(0.5f * (sOuter + sInner), 3f * MathF.Min(sOuter, sInner));
        var mMid = sInner;

        float x0, x1, y0, y1, m0, m1;
        if (t <= bg) { (x0, x1, y0, y1, m0, m1) = (0f, bg, 0f, bgY, mEdge, mBg); }
        else if (t <= 0.5f) { (x0, x1, y0, y1, m0, m1) = (bg, 0.5f, bgY, 0.5f, mBg, mMid); }
        else if (t <= 1f - bg) { (x0, x1, y0, y1, m0, m1) = (0.5f, 1f - bg, 0.5f, 1f - bgY, mMid, mBg); }
        else { (x0, x1, y0, y1, m0, m1) = (1f - bg, 1f, 1f - bgY, 1f, mBg, mEdge); }

        var h = x1 - x0;
        var u = (t - x0) / h;
        var u2 = u * u;
        var u3 = u2 * u;
        return ((2f * u3 - 3f * u2 + 1f) * y0)
             + ((u3 - 2f * u2 + u) * h * m0)
             + ((-2f * u3 + 3f * u2) * y1)
             + ((u3 - u2) * h * m1);
    }

    /// <summary>
    /// The background reduce on one colour pixel: the whole pixel scaled by what <see cref="ReduceBackgroundValue"/> does to
    /// its brightest channel, so the reduce changes how bright a pixel is and never its hue. Taken a channel at a time, the
    /// curve's upper half (which compresses toward white) held a bright core's red near the top while its green rose, and a
    /// galaxy's orange core went yellow-white. Scaled by the brightest channel, no channel passes 1. The shader's
    /// <c>reduceBackgroundRgb</c> follows it.
    /// </summary>
    public static void ReduceBackgroundRgb(ref float r, ref float g, ref float b, float backgroundPeak, float compression)
    {
        var m = MathF.Max(r, MathF.Max(g, b));
        if (!(m > 0f))
        {
            return;
        }
        var k = ReduceBackgroundValue(MathF.Min(m, 1f), backgroundPeak, compression) / MathF.Min(m, 1f);
        r *= k;
        g *= k;
        b *= k;
    }

    /// <summary>
    /// Inverse of <see cref="MtfStretch"/>. Applies
    /// <see cref="MidtonesTransferFunction"/> with <c>1 - β</c> (which is the
    /// algebraic inverse of MTF with balance β) then adds the per-channel
    /// minimum back. Returns a new image; the source is not mutated.
    /// </summary>
    /// <remarks>
    /// Identity: <c>MTF⁻¹(β, y) == MTF(1 - β, y)</c>. This is why we don't ship a
    /// separate InverseMtf -- the existing
    /// <see cref="MidtonesTransferFunction"/> primitive handles both directions
    /// when you pass it <c>1 - β</c>. NaN inputs are preserved verbatim. The
    /// returned image's <see cref="MaxValue"/> is the empirically observed peak
    /// (re-computed during the pass), since MTF⁻¹ can produce values outside
    /// <c>[0, 1]</c> if the network output excursions exceed the training range.
    /// </remarks>
    public Image MtfUnstretch(ReadOnlySpan<float> origMin, ReadOnlySpan<double> balances)
    {
        var (channels, width, height) = Shape;
        if (origMin.Length != channels)
            throw new ArgumentException($"origMin length ({origMin.Length}) must match channel count ({channels})", nameof(origMin));
        if (balances.Length != channels)
            throw new ArgumentException($"balances length ({balances.Length}) must match channel count ({channels})", nameof(balances));

        var pixelCount = width * height;
        var newData = CreateChannelData(channels, height, width);
        var actualMax = float.NegativeInfinity;

        for (var c = 0; c < channels; c++)
        {
            var src = GetChannelSpan(c);
            var dst = MemoryMarshal.CreateSpan(ref newData[c][0, 0], pixelCount);
            var inverseBeta = 1.0 - balances[c];
            var min = origMin[c];

            for (var i = 0; i < pixelCount; i++)
            {
                var v = src[i];
                if (float.IsNaN(v))
                {
                    dst[i] = float.NaN;
                }
                else
                {
                    // Inverse MTF identity: MTF⁻¹(β, y) == MTF(1 - β, y).
                    var unstretched = (float)MidtonesTransferFunction(inverseBeta, v) + min;
                    dst[i] = unstretched;
                    if (unstretched > actualMax) actualMax = unstretched;
                }
            }
        }

        if (float.IsNegativeInfinity(actualMax)) actualMax = 1.0f;
        return new Image(newData, BitDepth.Float32, actualMax, 0f, 0f, imageMeta);
    }

    /// <summary>
    /// Applies the stretch pipeline to a single value: normalize, subtract pedestal, rescale, MTF.
    /// Matches both the CPU stretch loop and the GLSL <c>stretchChannel()</c> function exactly.
    /// </summary>
    public static float StretchValue(float rawValue, float normFactor, float pedestal, double shadows, double midtones, double rescale)
    {
        var norm = rawValue * normFactor - pedestal;
        var rescaled = (norm - shadows) * rescale;
        return (float)MidtonesTransferFunction(midtones, rescaled);
    }

    /// <summary>
    /// Applies a curves boost to a stretched pixel value. Lifts faint detail above the
    /// background while preserving blacks and highlights.
    /// Matches the GLSL <c>applyCurve</c> in the Vulkan fragment shader exactly.
    /// </summary>
    /// <param name="v">Stretched pixel value in [0, 1].</param>
    /// <param name="boost">Boost amount (0 = off, typical range 0.25–1.5).</param>
    /// <param name="backgroundLevel">Post-stretch background level (symmetry point of the curve).</param>
    public static float ApplyBoost(float v, float boost, float backgroundLevel)
    {
        const float hp = 0.85f;
        if (v <= 0f || v >= 1f || backgroundLevel <= 0f || backgroundLevel >= hp)
        {
            return v;
        }

        var sp = MathF.Min(backgroundLevel * (1f + 0.1f * boost), hp - 0.01f);
        if (v <= sp)
        {
            var t = v / sp;
            var darkPower = 1f + boost * 3f;
            return sp * MathF.Pow(t, darkPower);
        }
        else if (v < hp)
        {
            var t = (v - sp) / (hp - sp);
            return sp + (hp - sp) * MathF.Pow(t, 1f / (1f + boost));
        }

        return v;
    }

    /// <summary>
    /// Applies a LUT-based curve to a stretched pixel value via linear interpolation.
    /// Use <see cref="FritschCarlsonSpline"/> to build the LUT.
    /// </summary>
    /// <summary>
    /// The spline at a <paramref name="strength"/>, the Boost dial's in spline mode: how far a value moves toward the curve,
    /// 0 none (the mode is off at zero boost, as the power-law boost is), 1 the curve itself, above 1 past it. The shader's
    /// spline branch is the same expression.
    /// </summary>
    public static float ApplyCurveLut(float v, ReadOnlySpan<float> lut, float strength)
        => v + (strength * (ApplyCurveLut(v, lut) - v));

    public static float ApplyCurveLut(float v, ReadOnlySpan<float> lut)
    {
        var idx = v * (lut.Length - 1);
        var i = (int)idx;
        var frac = idx - i;
        if (i >= lut.Length - 1) return lut[^1];
        if (i < 0) return lut[0];
        return lut[i] * (1f - frac) + lut[i + 1] * frac;
    }

    /// <summary>
    /// CPU mirror of the GLSL <c>stretchChannel()</c> function; single source of truth for the
    /// per-channel stretch pipeline (pedestal subtract -> bg neutralization -> WB -> MTF). Both
    /// the Vulkan fragment shader and CPU consumers (<c>ConsoleImageRenderer</c>, headless
    /// renderers, tests) must produce the same result for the same <see cref="StretchUniforms"/>.
    /// </summary>
    public static float StretchChannelCpu(float raw, int channel, in StretchUniforms u)
        => StretchNormalisedCpu(raw * u.NormFactor - PickChannel(u.Pedestal, channel), channel, u);

    /// <summary>
    /// The part of <see cref="StretchChannelCpu"/> that follows the pedestal subtraction: background
    /// neutralisation, then white balance, then the curve. Split out because a caller that already
    /// holds a PEDESTAL-SUBTRACTED, unit-scaled value must not subtract it twice.
    /// </summary>
    /// <remarks>
    /// <b>Exists so the pre-curve chain has ONE definition.</b>
    /// <see cref="StretchUniforms.ComputePostStretchBackground"/> used to re-implement it as a bare
    /// <see cref="StretchValue"/>, which silently omitted both the neutralisation and the white
    /// balance -- while the curve it fed them to had been derived in post-WB space. With SPCC active
    /// that put the answer far below where the sky actually renders, so the contrast boost's pivot
    /// landed UNDER the background and lifted it instead of pushing it down: "after SPCC and boost
    /// 50% the background is a lot brighter", and correct with the calibration off, which is exactly
    /// the shape of a missing white balance.
    /// </remarks>
    public static float StretchNormalisedCpu(float norm, int channel, in StretchUniforms u)
    {
        var bn = PickChannel(u.BackgroundNeutralization, channel);
        var wb = PickChannel(u.WhiteBalance, channel);
        var sh = PickChannel(u.Shadows, channel);
        var mt = PickChannel(u.Midtones, channel);
        var re = PickChannel(u.Rescale, channel);

        // Background neutralization: out = norm * g + (1 - g)
        norm = norm * bn + (1f - bn);
        norm = MathF.Max(norm * wb, 0f);
        return StretchValue(norm, 1f, 0f, sh, mt, re);
    }

    /// <summary>
    /// CPU mirror of the GLSL Luma stretch path (<c>stretchMode == 3</c>). Per-channel pedestal
    /// subtract + WB -> weighted luma -> MTF -> scale all channels by Y'/Y, and where that takes a channel past 1, keep the
    /// luminance and pull the colour toward grey until the largest channel is 1 (#2627). Matches the GLSL
    /// exactly, including the omission of background neutralization (which is only applied in
    /// the per-channel Linked/Unlinked path). Weights come from <see cref="StretchUniforms.LumaWeights"/>
    /// so Rec.709 / Rec.601 / Rec.2020 selections flow through without code changes.
    /// </summary>
    public static (float R, float G, float B) StretchLumaPixelCpu(float r, float g, float b, in StretchUniforms u)
    {
        var nr = r * u.NormFactor;
        var ng = g * u.NormFactor;
        var nb = b * u.NormFactor;
        // Background neutralisation, then white balance, as every other mode's pre-curve chain (StretchNormalisedCpu): the
        // Luma curve is SOLVED against both (StretchSolver, ComputePostStretchBackground), and applying only the balance left
        // a coloured sky coloured, the enhanced L-Quad Sculptor master a flat blue field in Luma.
        var bn = u.BackgroundNeutralization;
        var prr = MathF.Max(((nr - u.Pedestal.R) * bn.R + (1f - bn.R)) * u.WhiteBalance.R, 0f);
        var prg = MathF.Max(((ng - u.Pedestal.G) * bn.G + (1f - bn.G)) * u.WhiteBalance.G, 0f);
        var prb = MathF.Max(((nb - u.Pedestal.B) * bn.B + (1f - bn.B)) * u.WhiteBalance.B, 0f);
        var yNorm = u.LumaWeights.R * prr + u.LumaWeights.G * prg + u.LumaWeights.B * prb;
        // The colour is kept ABOVE THE BLACK POINT (the curve's shadow), not above the pedestal: each channel's ratio is its
        // signal's, not its signal plus the sky under it, which every pixel of a galaxy shares and which turned its colour
        // to grey (the enhanced Sculptor master: core R 0.0018 / G 0.0014 / B 0.0011 above a levelled sky of 0.0104).
        var shadow = u.LumaStretch.Shadow;
        var yAbove = yNorm - shadow;
        var yPrime = (float)MidtonesTransferFunction(u.LumaStretch.Midtones, yAbove * u.LumaStretch.Rescale);
        var ar = MathF.Max(prr - shadow, 0f);
        var ag = MathF.Max(prg - shadow, 0f);
        var ab = MathF.Max(prb - shadow, 0f);
        var scale = yAbove > 1e-7f ? yPrime / yAbove : 0f;
        var (cr, cg, cb) = ClipKeepingLuminance(ar * scale, ag * scale, ab * scale, u.LumaWeights);
        return (
            Math.Clamp(cr, 0f, 1f),
            Math.Clamp(cg, 0f, 1f),
            Math.Clamp(cb, 0f, 1f));
    }

    /// <summary>
    /// A pixel drawn at its own luminance (read with <paramref name="weights"/>), its colour pulled toward the grey of that
    /// luminance only as far as it takes to bring every channel into [0, 1]; a pixel past white is white, one at or below black
    /// is black. A pixel already in range is returned as it is. The Luma stretch, the end of the tone, a star split's screened
    /// stars and the saturation step all clip through it, as the shader's <c>clipKeepingLuminance</c> does.
    /// </summary>
    /// <remarks>
    /// <para>Holding the hue instead, the whole pixel scaled down by its largest channel, drew a pixel at its luminance over its
    /// largest channel: a figure of its colour alone, so a star core bluer than its rim drew darker than the rim, a donut, in
    /// grey too (#2627). A bright core now goes whiter rather than darker, the owner's choice of 2026-12-02.</para>
    /// <para>A channel the stars' saturation pushed below 0 is brought up the same way, toward the grey, not set to 0: zeroing
    /// it raised the pixel's luminance above its curve's (a bright pure red core drew at 0.75 where its asinh gave 0.51).</para>
    /// </remarks>
    public static (float R, float G, float B) ClipKeepingLuminance(float r, float g, float b, (float R, float G, float B) weights)
    {
        var grey = (weights.R * r) + (weights.G * g) + (weights.B * b);
        if (grey >= 1f)
        {
            return (1f, 1f, 1f);
        }
        if (!(grey > 0f))
        {
            return (0f, 0f, 0f);
        }
        var toward = Toward(b, grey, Toward(g, grey, Toward(r, grey, 1f)));
        return toward >= 1f ? (r, g, b) : (grey + ((r - grey) * toward), grey + ((g - grey) * toward), grey + ((b - grey) * toward));

        // How far toward its own value a channel may go from the grey and stay in [0, 1], the least of the channels so far.
        static float Toward(float c, float grey, float least)
            => c > 1f ? MathF.Min(least, (1f - grey) / (c - grey)) : c < 0f ? MathF.Min(least, grey / (grey - c)) : least;
    }

    /// <summary>
    /// CPU mirror of the GLSL <c>applyHdr()</c> soft-knee compression. Above <paramref name="knee"/>,
    /// values are compressed via <c>knee + range * t / (1 + amount * t)</c>.
    /// </summary>
    public static float ApplyHdr(float v, float amount, float knee)
    {
        if (v <= knee) return v;
        var range = 1f - knee;
        var t = (v - knee) / range;
        return knee + range * t / (1f + amount * t);
    }

    /// <summary>
    /// The star split's composite of one channel: a stretched starless value with the stars plate's stretched value screened
    /// over it, <c>1 - (1 - a)(1 - s)</c>, the blend the CLI's <c>--dual-stretch</c> recombines with. CPU mirror of the
    /// shader's <c>starScreen</c>.
    /// </summary>
    public static float ScreenStars(float picture, float star)
    {
        // a + s(1 - a), the screen written so a pixel with no star comes back exactly as it was.
        var a = Math.Clamp(picture, 0f, 1f);
        var b = Math.Clamp(star, 0f, 1f);
        return a + (b * (1f - a));
    }

    private readonly ref struct StarScreen(ScreenedStars? curve, ReadOnlySpan<float> r, ReadOnlySpan<float> g, ReadOnlySpan<float> b)
    {
        public ScreenedStars? Curve { get; } = curve;
        public ReadOnlySpan<float> R { get; } = r;
        public ReadOnlySpan<float> G { get; } = g;
        public ReadOnlySpan<float> B { get; } = b;
    }

    /// <summary>The stars plate's channels for <see cref="RenderStretchedRgba"/>, a mono plate read as grey; none for a plate of
    /// another shape.</summary>
    private static StarScreen StarScreenSpans(ScreenedStars? screen, int width, int height)
    {
        if (screen?.Stars is not { } stars || stars.Width != width || stars.Height != height)
        {
            return default;
        }
        var r = stars.GetChannelSpan(0);
        return stars.ChannelCount >= 3
            ? new StarScreen(screen, r, stars.GetChannelSpan(1), stars.GetChannelSpan(2))
            : new StarScreen(screen, r, r, r);
    }

    /// <summary>
    /// Where the finish applies, from a pixel's STRETCHED luminance <paramref name="luma"/> against the post-stretch
    /// <paramref name="background"/>: 0 at and below the background, rising smoothly to 1 a quarter of the way from the
    /// background to white, then easing back to 0 over the last fifth below white, so the sky's noise and the star cores are
    /// left alone (the Affinity masked contrast boost's mask, read per pixel so the GPU computes the same one). CPU mirror of
    /// the shader's <c>finishMask</c>.
    /// </summary>
    public static float FinishMask(float luma, float background)
    {
        var span = MathF.Max(1f - background, 1e-3f);
        var low = Math.Clamp((luma - background) / (0.25f * span), 0f, 1f);
        low = low * low * (3f - 2f * low);
        var high = Math.Clamp((1f - luma) / 0.2f, 0f, 1f);
        return low * high;
    }

    /// <summary>
    /// The finish (<see cref="StretchUniforms.FinishContrast"/>, <see cref="StretchUniforms.FinishSaturation"/>) on one
    /// stretched pixel, in place, after the soft clip: the luminance takes an S-curve between the background and white
    /// (a smoothstep, whose slope at the middle is 1.5) blended in by <paramref name="contrast"/> and the mask, the channels
    /// scaled with it so the colour is kept; then each channel moves away from the new luminance by
    /// <paramref name="saturation"/>, also through the mask. CPU mirror of the shader's <c>applyFinish</c>. Mono frames take
    /// the contrast only (pass the same value in all three).
    /// </summary>
    public static void ApplyFinish(ref float r, ref float g, ref float b, float contrast, float saturation, float background,
        (float R, float G, float B) lumaWeights)
    {
        var luma = lumaWeights.R * r + lumaWeights.G * g + lumaWeights.B * b;
        var mask = FinishMask(luma, background);
        if (mask <= 0f)
        {
            return;
        }
        if (contrast > 0f && luma > 1e-6f)
        {
            var span = MathF.Max(1f - background, 1e-3f);
            var t = Math.Clamp((luma - background) / span, 0f, 1f);
            var curved = t * t * (3f - 2f * t);
            var target = background + span * (t + contrast * (curved - t));
            var scale = (luma + mask * (target - luma)) / luma;
            r *= scale;
            g *= scale;
            b *= scale;
            luma *= scale;
        }
        if (saturation != 1f)
        {
            var k = 1f + mask * (saturation - 1f);
            r = MathF.Max(luma + (r - luma) * k, 0f);
            g = MathF.Max(luma + (g - luma) * k, 0f);
            b = MathF.Max(luma + (b - luma) * k, 0f);
        }
    }

    /// <summary>
    /// A palette for two lines on one stretched pixel of a colour camera behind a filter that passes hydrogen and oxygen, in place: red stays
    /// hydrogen, and green and blue are the oxygen with as much of the hydrogen in each as <paramref name="mix"/> says. The oxygen is first made as
    /// bright as the hydrogen by <paramref name="curve"/> (<see cref="StretchUniforms.Oxygen"/>). A grey sky stays grey in every palette, for the two
    /// shares of a colour make one. CPU twin of the shader's <c>linesMixed</c>.
    /// </summary>
    /// <remarks>
    /// <para><see cref="LinePalette.Foraxx"/>'s green goes by how much of both lines a pixel holds: where both are strong with the hydrogen, which turns
    /// gold, and elsewhere with the oxygen, which stays teal. The formula is The Coldest Nights' dynamic combination for two lines, on stretched pictures
    /// whose skies agree: <c>f = (O H)^(1 - O H)</c>, <c>G = f H + (1 - f) O</c>
    /// (https://thecoldestnights.com/2020/06/pixinsight-dynamic-narrowband-combinations-with-pixelmath/, written here from the formula, and
    /// credited as its author asks). The name is that of Paulyman Astro's PixInsight script.</para>
    /// <para>The camera's green and blue both see the oxygen line. Two in three of its photosites that do are green, so the oxygen is two
    /// parts green and one part blue.</para>
    /// </remarks>
    public static void LayPalette(ref float r, ref float g, ref float b, in LineMix mix, in OxygenCurve curve = default)
    {
        (g, b) = curve.Of(g, b);
        var oxygen = (2f * g + b) / 3f;
        var both = Math.Clamp(r * oxygen, 0f, 1f);
        var inGreen = mix.Green < 0f ? MathF.Pow(both, 1f - both) : mix.Green;
        g = inGreen * r + (1f - inGreen) * oxygen;
        b = mix.Blue * r + (1f - mix.Blue) * oxygen;
    }

    /// <summary>
    /// <see cref="LayPalette"/> on every pixel of a stretched colour image, for a picture that is saved (the workbench's Palette step). One that is
    /// only drawn gets it in the stretch itself (<see cref="StretchUniforms.Palette"/>). A no-op copy for a mono image.
    /// </summary>
    /// <remarks>
    /// Where the image asked for its colours in a certain way (<see cref="ImageMeta.Colours"/>), that is done now, so the result asks for
    /// nothing: shown again as it was asked for, the palette would be put on a second time.
    /// </remarks>
    public Image WithPalette(LinePalette palette)
    {
        var planes = CopyChannelData();
        if (planes.Length >= 3)
        {
            var mix = palette.Mix;
            var (red, green, blue) = (planes[0], planes[1], planes[2]);
            var width = Width;
            Parallel.For(0, Height, y =>
            {
                var r = MemoryMarshal.CreateSpan(ref red[y, 0], width);
                var g = MemoryMarshal.CreateSpan(ref green[y, 0], width);
                var b = MemoryMarshal.CreateSpan(ref blue[y, 0], width);
                for (var x = 0; x < r.Length; x++)
                {
                    // A pixel one colour is missing from stays as it is: there is nothing to mix it with.
                    if (!float.IsNaN(r[x] + g[x] + b[x]))
                    {
                        LayPalette(ref r[x], ref g[x], ref b[x], mix);
                    }
                }
            });
        }

        return new Image(planes, BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta with { Colours = PictureColours.Auto, LinesApart = false }, SamplesAreUnitReferred);
    }

    private static float PickChannel((float R, float G, float B) v, int ch) => ch switch
    {
        0 => v.R,
        1 => v.G,
        _ => v.B,
    };

    /// <summary>
    /// Predicts the post-stretch output scale (1 / max) so a caller can stamp
    /// <see cref="StretchUniforms.NormalizeScale"/> before rendering. Walks each channel's
    /// histogram from the top to find the brightest raw value, then pushes it through the
    /// full chain (stretch + curves + HDR): identical to the per-pixel path in
    /// <see cref="RenderStretchedRgba"/>. The stretch + curves + HDR stages are all monotonic,
    /// so the brightest raw value yields the brightest post-stretch value. Returns 1.0 (no-op)
    /// when the predicted max is &lt;= ~1, since further upscaling can only saturate.
    /// </summary>
    /// <remarks>
    /// Approximation: histogram bins are quantised, so the predicted max is the top bin's
    /// centre value rather than the true rendered max. For practical astro inputs this lands
    /// within ~1% of <c>np.max(out)</c> and avoids the GPU reduction-pass needed for exact
    /// parity with SetiAstro's <c>out / out.max()</c>. The CPU and GPU consume the same
    /// uniform so they stay in lockstep regardless.
    /// </remarks>
    public static float PredictPostStretchMaxScale(
        in StretchUniforms u,
        ReadOnlySpan<ImageHistogram> histograms,
        int curvesMode = 0,
        ReadOnlySpan<float> curveLut = default,
        float curvesBoost = 0f,
        float curvesMidpoint = 0.25f,
        float hdrAmount = 0f,
        float hdrKnee = 0.8f)
    {
        if (u.Mode is StretchMode.None || histograms.IsEmpty)
        {
            return 1f;
        }

        var hasLut = curvesMode == 1 && !curveLut.IsEmpty && curvesBoost > 0f;
        var maxOverall = 0f;

        if (u.Mode is StretchMode.Luma && histograms.Length >= 3)
        {
            // Luma path: take the brightest sample of *each* channel independently and run
            // the full luma kernel on the (r,g,b) triple. This is conservative; the same
            // pixel won't usually peak in all three channels, but matches the monotonicity
            // assumption used elsewhere and avoids needing the joint per-pixel histogram.
            var rRaw = TopBinCenter(histograms[0]);
            var gRaw = TopBinCenter(histograms[1]);
            var bRaw = TopBinCenter(histograms[2]);
            var (rL, gL, bL) = StretchLumaPixelCpu(rRaw, gRaw, bRaw, u);

            // Apply LumaBlend mix with the per-channel linked output (as the kernel does for both renders)
            if (u.LumaBlend < 1f)
            {
                var rLnk = StretchChannelCpu(rRaw, 0, u);
                var gLnk = StretchChannelCpu(gRaw, 1, u);
                var bLnk = StretchChannelCpu(bRaw, 2, u);
                var b = Math.Clamp(u.LumaBlend, 0f, 1f);
                var omb = 1f - b;
                rL = omb * rLnk + b * rL;
                gL = omb * gLnk + b * gL;
                bL = omb * bLnk + b * bL;
            }

            maxOverall = MathF.Max(rL, MathF.Max(gL, bL));
        }
        else
        {
            // The brightest of each colour as one pixel, as in the Luma path: what takes the lines apart and a palette each read more than one of them.
            var isColour = histograms.Length >= 3;
            var (r, g, b) = (TopBinCenter(histograms[0]), histograms.Length > 1 ? TopBinCenter(histograms[1]) : 0f, isColour ? TopBinCenter(histograms[2]) : 0f);
            if (isColour)
            {
                (r, g, b) = u.Lines.Of(r, g, b);
            }

            (r, g, b) = (StretchChannelCpu(r, 0, u), histograms.Length > 1 ? StretchChannelCpu(g, 1, u) : 0f, isColour ? StretchChannelCpu(b, 2, u) : 0f);
            if (isColour && u.Palette is { } palette)
            {
                LayPalette(ref r, ref g, ref b, palette.Mix, u.Oxygen);
            }

            maxOverall = MathF.Max(r, MathF.Max(g, b));
        }

        // Apply the background reduce, curves + HDR to the predicted peak. All are monotonic in [0,1].
        if (u.HasBackgroundReduce)
        {
            maxOverall = ReduceBackgroundValue(maxOverall, curvesMidpoint, u.BackgroundReduceCompression(curvesMidpoint));
            curvesMidpoint = u.ReducedBackground(curvesMidpoint);
        }
        if (hasLut) maxOverall = ApplyCurveLut(maxOverall, curveLut, curvesBoost);
        else if (curvesBoost > 0f) maxOverall = ApplyBoost(maxOverall, curvesBoost, curvesMidpoint);
        if (hdrAmount > 0f) maxOverall = ApplyHdr(maxOverall, hdrAmount, hdrKnee);

        // Only return a > 1 scale when the predicted max actually leaves headroom.
        return maxOverall > 1e-6f && maxOverall < 1f ? 1f / maxOverall : 1f;

        // In the picture's own units, which is what the stretch is given: a picture in camera units is binned in those, one of 0 to 1 in 65535ths.
        static float TopBinCenter(ImageHistogram hist)
        {
            var bins = hist.Histogram;
            var invBinMax = 1f / (hist.RescaledMaxValue ?? 1f);
            for (var i = bins.Length - 1; i >= 0; i--)
            {
                if (bins[i] > 0) return (i + 0.5f) * invBinMax;
            }
            return 0f;
        }
    }

    /// <summary>
    /// Builds <see cref="StretchUniforms"/> for a high-key PLANETARY preview: a gentle,
    /// near-linear stretch tuned for a bright disk on a dark sky -- the opposite regime
    /// from the deep-sky <c>MasterPreviewRenderer</c> auto-stretch, whose MTF targets a
    /// FAINT background and so blows a planetary disk out to a white blob.
    /// <para>
    /// The recipe (validated against AutoStakkert-style references): subtract a PER-CHANNEL
    /// black point at <paramref name="blackPercentile"/>, then apply a single COMMON scale so
    /// the brightest channel's <paramref name="whitePercentile"/> value lands at 1.0. The
    /// common scale is the load-bearing bit -- a per-channel white point renormalises each
    /// channel independently and tints the faint sky (typically blue, since B sits on a higher
    /// floor); a shared scale preserves channel ratios so the background stays colour-neutral.
    /// A mild midtones lift approximating gamma <paramref name="gamma"/> opens up the belts
    /// without the heavy lift a nebula needs.
    /// </para>
    /// <para>
    /// A colour-balanced master (<see cref="ImageMeta.IsColourBalanced"/>) takes ONE black point,
    /// the highest of the channels' percentiles: its sky is already at zero in every channel and
    /// only its noise differs, so a per-channel percentile would tint it (#1229).
    /// </para>
    /// </summary>
    /// <remarks>
    /// Returned as <see cref="StretchMode.Unlinked"/> (the per-channel render branch) with
    /// <see cref="StretchUniforms.Pedestal"/> = the per-channel black point, a shared
    /// <see cref="StretchUniforms.Rescale"/>, and <see cref="StretchUniforms.Midtones"/>
    /// derived from <paramref name="gamma"/> via <see cref="MidtonesBalanceFor"/>. The whole
    /// affine map (subtract percentile, divide by percentile range) is scale-invariant, so it
    /// is computed in the image's native value space with <c>NormFactor = 1</c>; the result is
    /// identical regardless of <see cref="MaxValue"/>. Mono images replicate channel 0's
    /// black point + scale across the output triple. Feed the result straight to
    /// <see cref="RenderStretchedRgba16"/> / <see cref="RenderStretchedRgba"/>.
    /// </remarks>
    /// <param name="blackPercentile">Per-channel black point, fractional rank in [0, 1).
    /// Default 0.005 (0.5th percentile) sits just below the sky noise floor, so the sky reads
    /// as a faint neutral grey rather than crushed black (keeps the halo visible).</param>
    /// <param name="whitePercentile">White point, fractional rank in (0, 1]. Default 0.999
    /// keeps the disk just under clipping while ignoring hot-pixel outliers.</param>
    /// <param name="gamma">Midtones gamma. 1.0 = pure linear (midtones = identity); &lt; 1
    /// lifts midtones (default 0.75, a gentle belt-opening lift); &gt; 1 darkens.</param>
    public StretchUniforms ComputePlanetaryStretchUniforms(
        double blackPercentile = 0.005,
        double whitePercentile = 0.999,
        double gamma = 0.75)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(blackPercentile);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(blackPercentile, 1.0);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(whitePercentile);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(whitePercentile, 1.0);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(gamma);

        var (channels, width, height) = Shape;
        var pixelCount = width * height;
        var statChannels = Math.Min(channels, 3);

        Span<float> lo = stackalloc float[3];
        Span<float> hi = stackalloc float[3];
        using var scratch = ScratchMemory.Rent<float>(pixelCount);
        var values = scratch.AsSpan();
        for (var c = 0; c < statChannels; c++)
        {
            var src = GetChannelSpan(c);
            // Collect non-NaN samples, then read both percentiles off the (in-place
            // permuted) buffer -- the second PercentileFast re-partitions the first's
            // permutation, which is fine since it does not require sorted input.
            var count = 0;
            for (var i = 0; i < pixelCount; i++)
            {
                var v = src[i];
                if (!float.IsNaN(v)) values[count++] = v;
            }
            if (count == 0) { lo[c] = 0f; hi[c] = 1f; continue; }
            var buf = values[..count];
            lo[c] = PercentileFast(buf, blackPercentile);
            hi[c] = PercentileFast(buf, whitePercentile);
        }

        // A colour-balanced master's sky sits at zero in every channel (the balance took each
        // channel's sky off), but its noise is wider where the balance's gain is larger (blue's
        // 1.3 to 1.5), so a percentile a channel set that channel's black point further below the
        // sky and tinted it navy (#1229). One black point for all three, the highest of the
        // channels' percentiles, renders the sky alike in each. An unbalanced master keeps one a
        // channel: there it is what takes the channels' unequal skies off.
        if (statChannels >= 3 && ImageMeta.IsColourBalanced)
        {
            var common = MathF.Max(lo[0], MathF.Max(lo[1], lo[2]));
            lo[0] = lo[1] = lo[2] = common;
        }

        // Common scale: the largest per-channel dynamic range maps to [0, 1]; the others
        // map below 1.0, preserving the channel ratios (neutral sky).
        var commonRange = 0f;
        for (var c = 0; c < statChannels; c++)
        {
            commonRange = MathF.Max(commonRange, hi[c] - lo[c]);
        }
        var commonScale = commonRange > 0f ? 1f / commonRange : 1f;

        // gamma -> MTF midtones: choose midtones so MTF(midtones, 0.5) == 0.5^gamma, i.e. the
        // curve matches a gamma at the midpoint. gamma == 1 -> midtones 0.5 (identity).
        var midtones = (float)MidtonesBalanceFor(0.5, Math.Pow(0.5, gamma));

        // Mono: replicate channel 0's black point + scale so the grey output triple matches.
        var loTriple = statChannels >= 3
            ? (lo[0], lo[1], lo[2])
            : (lo[0], lo[0], lo[0]);

        return new StretchUniforms(
            StretchMode.Unlinked,
            NormFactor: 1f,
            Pedestal: loTriple,
            Shadows: (0f, 0f, 0f),
            Midtones: (midtones, midtones, midtones),
            Highlights: (1f, 1f, 1f),
            Rescale: (commonScale, commonScale, commonScale));
    }

    /// <summary>
    /// The one stretched pixel of the CPU renders: built once per render from the image's channels, the uniforms and the
    /// render arguments, it takes a pixel index through every stage (stretch, background reduce, dust, curves, HDR, finish,
    /// normalise, the clip that keeps the luminance, star screen) and hands back the three linear values in [0, ..].
    /// <see cref="RenderStretchedRgba"/> and <see cref="RenderStretchedRgba16"/> only quantise them, so the two cannot drift
    /// apart (#2734).
    /// </summary>
    private readonly ref struct StretchedPixel
    {
        private readonly StretchUniforms u;
        private readonly LinesTakenApart lines;
        private readonly bool takesLinesApart;
        private readonly bool laysPalette;
        private readonly LineMix mix;
        private readonly bool isColor;
        private readonly ReadOnlySpan<float> ch0;
        private readonly ReadOnlySpan<float> ch1;
        private readonly ReadOnlySpan<float> ch2;
        private readonly float curvesBoost;
        private readonly ReadOnlySpan<float> curveLut;
        private readonly float curvesMidpoint;
        private readonly float hdrAmount;
        private readonly float hdrKnee;
        private readonly bool hasLut;
        private readonly bool hasFinish;
        private readonly float reduceCompression;
        private readonly bool reduce;
        private readonly float pivot;
        private readonly StarScreen stars;

        public StretchedPixel(Image image, in StretchUniforms u, float curvesBoost, int curvesMode, ReadOnlySpan<float> curveLut,
            float curvesMidpoint, float hdrAmount, float hdrKnee, ScreenedStars? starScreen)
            : this(image.GetChannelSpan(0), image.ChannelCount >= 3 ? image.GetChannelSpan(1) : default, image.ChannelCount >= 3 ? image.GetChannelSpan(2) : default,
                u, curvesBoost, curvesMode, curveLut, curvesMidpoint, hdrAmount, hdrKnee, StarScreenSpans(starScreen, image.Width, image.Height))
        {
        }

        /// <summary>Over the pixels of some rows: one plane for a mono picture, the other two empty, or three.</summary>
        public StretchedPixel(ReadOnlySpan<float> red, ReadOnlySpan<float> green, ReadOnlySpan<float> blue, in StretchUniforms u, float curvesBoost, int curvesMode, ReadOnlySpan<float> curveLut,
            float curvesMidpoint, float hdrAmount, float hdrKnee, StarScreen stars)
        {
            this.u = u;
            lines = u.Lines;
            takesLinesApart = !lines.IsNone;
            laysPalette = u.Palette is not null;
            mix = u.Palette?.Mix ?? default;
            isColor = !green.IsEmpty;
            ch0 = red;
            ch1 = green;
            ch2 = blue;
            this.curvesBoost = curvesBoost;
            this.curveLut = curveLut;
            this.curvesMidpoint = curvesMidpoint;
            this.hdrAmount = hdrAmount;
            this.hdrKnee = hdrKnee;
            hasLut = curvesMode == 1 && !curveLut.IsEmpty && curvesBoost > 0f;
            hasFinish = u.HasFinish;
            reduceCompression = u.BackgroundReduceCompression(curvesMidpoint);
            reduce = reduceCompression < 1f;
            pivot = u.ReducedBackground(curvesMidpoint);
            this.stars = stars;
        }

        /// <param name="i">The pixel.</param>
        /// <param name="x">Where it lies in its row.</param>
        /// <param name="dust">What the dark structures leave the pixels of that row.</param>
        /// <param name="rOut">Its red.</param>
        /// <param name="gOut">Its green.</param>
        /// <param name="bOut">Its blue.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Compute(int i, int x, in DustRow dust, out float rOut, out float gOut, out float bOut)
        {
        if (isColor)
        {
            var (rRaw, gRaw, bRaw) = (ch0[i], ch1[i], ch2[i]);
            if (takesLinesApart)
            {
                (rRaw, gRaw, bRaw) = lines.Of(rRaw, gRaw, bRaw);
            }

            if (u.Mode is StretchMode.Luma)
            {
                var (rL, gL, bL) = StretchLumaPixelCpu(rRaw, gRaw, bRaw, u);
                // LumaBlend == 1: pure luma (status quo). < 1: blend with the per-channel
                // linked path computed here on the fly, matching the GLSL Luma branch.
                if (u.LumaBlend < 1f)
                {
                    var rLnk = StretchChannelCpu(rRaw, 0, u);
                    var gLnk = StretchChannelCpu(gRaw, 1, u);
                    var bLnk = StretchChannelCpu(bRaw, 2, u);
                    var b = Math.Clamp(u.LumaBlend, 0f, 1f);
                    var omb = 1f - b;
                    rOut = omb * rLnk + b * rL;
                    gOut = omb * gLnk + b * gL;
                    bOut = omb * bLnk + b * bL;
                }
                else
                {
                    rOut = rL; gOut = gL; bOut = bL;
                }
            }
            else if (u.Mode is StretchMode.None)
            {
                // Linear display: no stretch curve to carry the WB multiply, so apply WhiteBalance
                // directly here (mirrors the GLSL None path). Neutral WB == passthrough.
                rOut = MathF.Max(rRaw * u.WhiteBalance.R, 0f);
                gOut = MathF.Max(gRaw * u.WhiteBalance.G, 0f);
                bOut = MathF.Max(bRaw * u.WhiteBalance.B, 0f);
            }
            else
            {
                rOut = StretchChannelCpu(rRaw, 0, u);
                gOut = StretchChannelCpu(gRaw, 1, u);
                bOut = StretchChannelCpu(bRaw, 2, u);
            }

            // The palette mixes what the stretch gave, before anything else is done to it.
            if (laysPalette)
            {
                LayPalette(ref rOut, ref gOut, ref bOut, mix, u.Oxygen);
            }
        }
        else
        {
            // Mono: WB is meaningless for a single channel, so None stays a straight passthrough
            // (mirrors the GLSL mono path, which does not apply WhiteBalance in None mode).
            var raw = ch0[i];
            rOut = u.Mode is StretchMode.None ? raw : StretchChannelCpu(raw, 0, u);
            gOut = bOut = rOut;
        }

        // The background reduce, straight after the stretch: the curve through the sky the stretch left
        // (curvesMidpoint) to the level asked for, on the whole pixel by its brightest channel so the hue stays the
        // stretch's, as the shader's reduceBackgroundRgb. Every later stage pivots on the reduced sky (pivot), which is
        // where the background now is.
        if (reduce)
        {
            ReduceBackgroundRgb(ref rOut, ref gOut, ref bOut, curvesMidpoint, reduceCompression);
        }

        // The dark structures, before the tone: the whole pixel by one factor, so the hue stays, as the shader's dustKept.
        if (!dust.IsNone)
        {
            var kept = dust.Of(x, isColor ? (rOut + gOut + bOut) / 3f : rOut);
            rOut *= kept;
            gOut *= kept;
            bOut *= kept;
        }

        if (hasLut)
        {
            rOut = ApplyCurveLut(rOut, curveLut, curvesBoost);
            gOut = ApplyCurveLut(gOut, curveLut, curvesBoost);
            bOut = ApplyCurveLut(bOut, curveLut, curvesBoost);
        }
        else if (curvesBoost > 0f)
        {
            rOut = ApplyBoost(rOut, curvesBoost, pivot);
            gOut = ApplyBoost(gOut, curvesBoost, pivot);
            bOut = ApplyBoost(bOut, curvesBoost, pivot);
        }

        if (hdrAmount > 0f)
        {
            rOut = ApplyHdr(rOut, hdrAmount, hdrKnee);
            gOut = ApplyHdr(gOut, hdrAmount, hdrKnee);
            bOut = ApplyHdr(bOut, hdrAmount, hdrKnee);
        }

        // The finish (masked contrast and saturation), after the soft clip as in the shader.
        if (hasFinish)
        {
            ApplyFinish(ref rOut, ref gOut, ref bOut, u.FinishContrast, isColor ? u.FinishSaturation : 1f, pivot, u.LumaWeights);
        }

        // Optional post-stretch normalize: rescale so the predicted brightest pixel
        // (computed by PredictPostStretchMaxScale) lands at 1.0. Default scale=1 = no-op.
        if (u.NormalizeScale != 1f)
        {
            rOut *= u.NormalizeScale;
            gOut *= u.NormalizeScale;
            bOut *= u.NormalizeScale;
        }

        // What the tone drove past white, by more saturation or by the normalise, is drawn at its own luminance and gives up only as
        // much colour as it must (ClipKeepingLuminance, #2627), as in the shader. Scaled down by its largest channel it was darker in
        // a saved picture than on the screen, where that channel alone was cut off.
        if (MathF.Max(rOut, MathF.Max(gOut, bOut)) > 1f)
        {
            (rOut, gOut, bOut) = ClipKeepingLuminance(rOut, gOut, bOut, u.LumaWeights);
        }

        // The star split: the stars plate, stretched by its own colour asinh, screened over the starless picture after
        // everything the picture took (ScreenedStars.Display, ScreenStars, the shader's starScreen).
        if (stars.Curve is { } starCurve)
        {
            var (sr, sg, sb) = starCurve.Display(stars.R[i], stars.G[i], stars.B[i]);
            rOut = ScreenStars(rOut, sr);
            gOut = ScreenStars(gOut, sg);
            bOut = ScreenStars(bOut, sb);
        }
        }
    }

    /// <summary>
    /// CPU mirror of the full GLSL fragment shader (image path); renders this image into an RGBA
    /// buffer at native resolution. Used by tests and headless renderers that cannot use the GPU.
    /// The pipeline order matches GLSL exactly: stretch (per-channel or luma) -> background reduce -> dust -> curves
    /// (LUT or boost) -> HDR -> clamp to [0, 1] -> byte. For Bayer images, debayer first via
    /// <see cref="DebayerAsync"/>.
    /// </summary>
    /// <param name="u">Stretch parameters from <c>AstroImageDocument.ComputeStretchUniforms</c>.</param>
    /// <param name="rgba32">Output buffer, length = Width * Height * 4 (RGBA bytes).</param>
    /// <param name="curvesBoost">Power-law boost amount; ignored when <paramref name="curvesMode"/> is 1.</param>
    /// <param name="curvesMode">0 = power-law boost, 1 = Fritsch-Carlson LUT.</param>
    /// <param name="curveLut">33-entry LUT used when <paramref name="curvesMode"/> is 1.</param>
    /// <param name="curvesMidpoint">Post-stretch background level: the power-law boost's midpoint and the finish's mask
    /// background (<see cref="FinishMask"/>).</param>
    /// <param name="hdrAmount">HDR knee-compression amount; 0 = off.</param>
    /// <param name="hdrKnee">HDR knee point.</param>
    public void RenderStretchedRgba(
        in StretchUniforms u,
        Span<byte> rgba32,
        float curvesBoost = 0f,
        int curvesMode = 0,
        ReadOnlySpan<float> curveLut = default,
        float curvesMidpoint = 0.25f,
        float hdrAmount = 0f,
        float hdrKnee = 0.8f,
        ScreenedStars? starScreen = null)
    {
        var (_, width, height) = Shape;
        var pixelCount = width * height;
        if (rgba32.Length < pixelCount * 4)
            throw new ArgumentException($"rgba32 length ({rgba32.Length}) too small for {width}x{height} ({pixelCount * 4} bytes needed)", nameof(rgba32));

        var pixel = new StretchedPixel(this, u, curvesBoost, curvesMode, curveLut, curvesMidpoint, hdrAmount, hdrKnee, starScreen);
        using var forDust = u.RentForDust();
        for (var y = 0; y < height; y++)
        {
            var dust = u.DustOn(y, forDust);
            for (var x = 0; x < width; x++)
            {
                var i = (y * width) + x;
                pixel.Compute(i, x, dust, out var rOut, out var gOut, out var bOut);
                var o = i * 4;
                rgba32[o] = (byte)(MathF.Max(rOut, 0f) * 255f);
                rgba32[o + 1] = (byte)(MathF.Max(gOut, 0f) * 255f);
                rgba32[o + 2] = (byte)(MathF.Max(bOut, 0f) * 255f);
                rgba32[o + 3] = 255;
            }
        }
    }

    /// <summary>
    /// 16-bit-per-channel writer beside <see cref="RenderStretchedRgba"/>. Both call the one
    /// stretched-pixel kernel (<c>StretchedPixel</c>) -- only the final quantisation
    /// differs: <c>* 65535</c> into <see cref="ushort"/> instead of <c>* 255</c>
    /// into <see cref="byte"/>. Used by <see cref="MasterPreviewRenderer"/>
    /// and the dual-stretch companion writer to emit 16-bit PNG via
    /// SharpAstro.Png 3.0's <c>PngWriter.EncodeRgba16</c>, which eliminates
    /// the banding the 8-bit path produces on smooth nebula gradients
    /// (256 levels -> 65,536 levels per channel).
    /// </summary>
    /// <param name="u">Stretch uniforms; same as <see cref="RenderStretchedRgba"/>.</param>
    /// <param name="rgba64">Output buffer in host byte order, length = Width * Height * 4 (interleaved RGBA ushorts).
    /// SharpAstro.Png handles the BE byte-swap PNG requires internally; callers pass host order.</param>
    public void RenderStretchedRgba16(
        in StretchUniforms u,
        Span<ushort> rgba64,
        float curvesBoost = 0f,
        int curvesMode = 0,
        ReadOnlySpan<float> curveLut = default,
        float curvesMidpoint = 0.25f,
        float hdrAmount = 0f,
        float hdrKnee = 0.8f,
        ScreenedStars? starScreen = null)
    {
        var (_, width, height) = Shape;
        var pixelCount = width * height;
        if (rgba64.Length < pixelCount * 4)
            throw new ArgumentException($"rgba64 length ({rgba64.Length}) too small for {width}x{height} ({pixelCount * 4} ushorts needed)", nameof(rgba64));

        var pixel = new StretchedPixel(this, u, curvesBoost, curvesMode, curveLut, curvesMidpoint, hdrAmount, hdrKnee, starScreen);
        using var forDust = u.RentForDust();
        for (var y = 0; y < height; y++)
        {
            var dust = u.DustOn(y, forDust);
            for (var x = 0; x < width; x++)
            {
                var i = (y * width) + x;
                pixel.Compute(i, x, dust, out var rOut, out var gOut, out var bOut);
                var o = i * 4;
                rgba64[o] = (ushort)(MathF.Max(rOut, 0f) * 65535f);
                rgba64[o + 1] = (ushort)(MathF.Max(gOut, 0f) * 65535f);
                rgba64[o + 2] = (ushort)(MathF.Max(bOut, 0f) * 65535f);
                rgba64[o + 3] = 65535;
            }
        }
    }

    /// <summary>
    /// How bright the pixels of some rows are drawn, each the mean of its colours, by the stages up to the background reduce: what <see cref="DustMap.Of"/> looks for dark structures in, so nobody has to keep
    /// a stretched copy of the picture for it.
    /// </summary>
    /// <param name="stars">Stars that are in this picture and are taken off it first, or null.</param>
    /// <param name="u">What shows it (<see cref="StretchUniforms.BeforeTheDust"/>).</param>
    /// <param name="background">The stretched sky.</param>
    /// <param name="from">The first row.</param>
    /// <param name="rows">How many rows.</param>
    /// <param name="light">Takes them, row after row.</param>
    internal void StretchedLight(Image? stars, in StretchUniforms u, float background, int from, int rows, Span<float> light)
    {
        var (start, count) = (from * Width, rows * Width);
        var colours = ChannelCount >= 3 ? 3 : 1;
        using var starless = stars is null ? null : ScratchMemory.Rent<float>(colours * count);
        var pixel = new StretchedPixel(Plane(0), colours == 3 ? Plane(1) : default, colours == 3 ? Plane(2) : default,
            u, curvesBoost: 0f, curvesMode: 0, curveLut: default, background, hdrAmount: 0f, hdrKnee: 1f, stars: default);
        for (var i = 0; i < count; i++)
        {
            pixel.Compute(i, 0, default, out var r, out var g, out var b);
            light[i] = colours == 3 ? (MathF.Max(r, 0f) + MathF.Max(g, 0f) + MathF.Max(b, 0f)) / 3f : MathF.Max(r, 0f);
        }

        ReadOnlySpan<float> Plane(int c)
        {
            var plane = GetChannelSpan(c).Slice(start, count);
            if (stars is null || starless is null)
            {
                return plane;
            }

            var without = starless.AsSpan().Slice(c * count, count);
            TensorPrimitives.Subtract(plane, stars.GetChannelSpan(c).Slice(start, count), without);
            return without;
        }
    }

    /// <summary>
    /// Renders this image to display-referred LINEAR RGB float (3 channels, interleaved,
    /// row-major, 1.0 = SDR white) -- the HDR half of the Ultra HDR gain-map pair fed to
    /// <c>SharpAstro.Jpeg.JpegGainMap.Compute</c>. It deliberately BYPASSES the MTF blowout:
    /// <see cref="MidtonesTransferFunction"/> clamps its input to [0, 1], so a bright core
    /// (star / nebula / galaxy) that the linear master captured with full structure is
    /// flattened to a white plate by <see cref="RenderStretchedRgba16"/>. Here the per-channel
    /// signal is taken PRE-MTF -- <c>rescaled = (norm - shadows) * rescale</c>, the linear value
    /// where 1.0 == the stretch's white point -- which is unbounded, so a core keeps its true
    /// multiple of SDR white and its gradient.
    /// <para>
    /// The rendition matches the SDR base below the clip and only diverges above it, so the
    /// fitted gain map is ~0 over the faint nebula (identical on SDR + HDR) and carries real
    /// boost only where the SDR stretch clipped. Per pixel: <c>base_lin = sRGB-EOTF(sdr)</c>;
    /// where NO channel clipped (<c>rescaled &lt;= 1</c>) the output is <c>base_lin</c> verbatim
    /// (gain 1); where it clipped, <c>out = base_lin * G</c> with
    /// <c>G = Rec709(rescaled) / Rec709(base_lin)</c> rolled off toward <paramref name="headroom"/>.
    /// Gating on the clip (not on the raw luminance ratio) is load-bearing: the MTF lifts shadows
    /// while the sRGB EOTF pulls them back, so <c>rescaled &gt; base_lin</c> in the faint field too
    /// -- reading that as a boost would push the background into HDR. Multiplying the (already
    /// colour-calibrated) base by ONE luminance gain preserves its hue -- a gray gain map recovers
    /// highlight STRUCTURE, not saturation (per-channel re-saturation would need an RGB gain map,
    /// a later refinement).
    /// </para>
    /// </summary>
    /// <param name="u">The SAME uniforms the SDR render used. Only the per-channel path
    /// (<see cref="StretchMode.Unlinked"/> / <see cref="StretchMode.Linked"/>) is supported --
    /// what <c>MasterPreviewRenderer</c> always uses; Luma / None are not modelled here.</param>
    /// <param name="sdrRgba"><see cref="RenderStretchedRgba16"/>'s output (host-order RGBA
    /// ushorts, length &gt;= Width*Height*4): the display-referred base the HDR rendition is
    /// anchored to, so below the clip HDR == SDR (gain 0).</param>
    /// <param name="hdrRgb">Output: Width*Height*3 interleaved linear-light floats, 1.0 = SDR white.</param>
    /// <param name="headroom">Linear display headroom cap (&gt;= 1): cores roll off smoothly
    /// toward this multiple of SDR white so the fitted <c>HdrCapacityMax</c> is a reachable
    /// peak. 1 disables the boost (flat map).</param>
    public void RenderHdrLinearRgb(in StretchUniforms u, ReadOnlySpan<ushort> sdrRgba, Span<float> hdrRgb, float headroom)
    {
        var (channelCount, width, height) = Shape;
        var pixelCount = width * height;
        if (sdrRgba.Length < pixelCount * 4)
            throw new ArgumentException($"sdrRgba length ({sdrRgba.Length}) too small for {width}x{height} ({pixelCount * 4} ushorts needed)", nameof(sdrRgba));
        if (hdrRgb.Length < pixelCount * 3)
            throw new ArgumentException($"hdrRgb length ({hdrRgb.Length}) too small for {width}x{height} ({pixelCount * 3} floats needed)", nameof(hdrRgb));

        var isColor = channelCount >= 3;
        var ch0 = GetChannelSpan(0);
        var ch1 = isColor ? GetChannelSpan(1) : default;
        var ch2 = isColor ? GetChannelSpan(2) : default;
        var (lw, gw, bw) = u.LumaWeights;
        var laysPalette = u.Palette is not null;
        var mix = u.Palette?.Mix ?? default;

        for (var i = 0; i < pixelCount; i++)
        {
            // Pre-MTF linear signal (1.0 = SDR white) per channel. The core gradient
            // survives here -- MTF would clamp it to a flat 1.0.
            float rr, rg, rb;
            if (isColor)
            {
                var (rRaw, gRaw, bRaw) = u.Lines.Of(ch0[i], ch1[i], ch2[i]);
                rr = RescaledLinear(rRaw, 0, u);
                rg = RescaledLinear(gRaw, 1, u);
                rb = RescaledLinear(bRaw, 2, u);
                if (laysPalette)
                {
                    // The base is the palette's picture, so its light is weighed against the palette's.
                    LayPalette(ref rr, ref rg, ref rb, mix);
                }
            }
            else
            {
                rr = rg = rb = RescaledLinear(ch0[i], 0, u);
            }

            // Base linear = the SDR display value linearized (the encoded base the gain map
            // reconstructs from), so below the clip HDR == SDR and the fitted gain lands at 0.
            var o4 = i * 4;
            var br = Bt2020Pq.SrgbEotf(sdrRgba[o4] / 65535f);
            var bg = Bt2020Pq.SrgbEotf(sdrRgba[o4 + 1] / 65535f);
            var bb = Bt2020Pq.SrgbEotf(sdrRgba[o4 + 2] / 65535f);

            // A pixel enters the HDR recovery zone only where the MTF stretch CLIPPED it -- some
            // channel's pre-MTF linear signal exceeded the white point (rescaled > 1, the value the
            // MTF flattens to 1.0). Below the clip the HDR rendition equals the linearized SDR base
            // EXACTLY (gain 1), so SDR and HDR agree across the whole faint field and the fitted gain
            // map is ~0 there; the MTF's shadow-lift vs the sRGB EOTF must NOT be read as a boost
            // (that spurious ratio is why the gate is on the clip, not on Rec709(rescaled)/base).
            // Above the clip the pixel is boosted by the luminance ratio of the recovered linear
            // signal to the (saturated) SDR luminance, rolled off toward the display headroom. One
            // gain for all three channels preserves the base's hue.
            var maxRescaled = MathF.Max(rr, MathF.Max(rg, rb));
            float gain;
            if (maxRescaled <= 1f)
            {
                gain = 1f;
            }
            else
            {
                var yBase = lw * br + gw * bg + bw * bb;
                var yRescaled = lw * rr + gw * rg + bw * rb;
                var g = yBase > 1e-6f ? yRescaled / yBase : 1f;
                gain = g <= 1f ? 1f : RollOffHeadroom(g, headroom);
            }

            var o3 = i * 3;
            hdrRgb[o3] = br * gain;
            hdrRgb[o3 + 1] = bg * gain;
            hdrRgb[o3 + 2] = bb * gain;
        }
    }

    /// <summary>Per-channel PRE-MTF linear signal in the stretch's coordinate space
    /// (1.0 == the white point): the same normalize -&gt; bg-neut -&gt; WB chain as
    /// <see cref="StretchChannelCpu"/>, then <c>(norm - shadows) * rescale</c> WITHOUT the
    /// midtones transfer function (which clamps to [0, 1] and flattens the highlight).
    /// Clamped at 0 below.</summary>
    private static float RescaledLinear(float raw, int channel, in StretchUniforms u)
    {
        var ped = PickChannel(u.Pedestal, channel);
        var bn = PickChannel(u.BackgroundNeutralization, channel);
        var wb = PickChannel(u.WhiteBalance, channel);
        var sh = PickChannel(u.Shadows, channel);
        var re = PickChannel(u.Rescale, channel);

        var norm = raw * u.NormFactor - ped;
        norm = norm * bn + (1f - bn);
        norm = MathF.Max(norm * wb, 0f);
        return MathF.Max((norm - sh) * re, 0f);
    }

    /// <summary>Smooth, monotonic soft cap for the highlight luminance gain: identity at
    /// <paramref name="gain"/> == 1, asymptotes to <paramref name="headroom"/> as the gain
    /// grows, so a 50-100x core lands in reachable display headroom (the fitted
    /// <c>HdrCapacityMax</c>) instead of a peak no display reaches. <paramref name="gain"/>
    /// is assumed &gt;= 1; <paramref name="headroom"/> &lt;= 1 disables HDR (returns 1).</summary>
    private static float RollOffHeadroom(float gain, float headroom)
    {
        if (headroom <= 1f) return 1f;
        var t = gain - 1f;
        return 1f + t / (1f + t / (headroom - 1f));
    }

    /// <summary>
    /// Iteratively adjusts <c>stretchFactor</c> until the post-stretch median of the histogram
    /// converges to <paramref name="targetMedian"/>. Uses bisection over the histogram bins
    ///, each bin's midpoint value is fed through <see cref="StretchValue"/> with the current
    /// trial parameters, and the cumulative count walk finds the post-stretch median.
    /// </summary>
    /// <param name="histogram">Pre-computed histogram for the channel or luma.</param>
    /// <param name="pedestal">Pedestal value as returned by <c>GetPedestralMedianAndMADScaledToUnit</c>.</param>
    /// <param name="median">Median value as returned by <c>GetPedestralMedianAndMADScaledToUnit</c>.</param>
    /// <param name="mad">MAD value as returned by <c>GetPedestralMedianAndMADScaledToUnit</c>.</param>
    /// <param name="initialFactor">User-requested stretch factor (clamped to [0.001, 0.5]).</param>
    /// <param name="targetMedian">Desired post-stretch median (default 0.25, PixInsight STF convention).</param>
    /// <param name="maxIterations">Maximum bisection iterations (default 20).</param>
    /// <param name="tolerance">Convergence tolerance on the post-stretch median (default 0.005).</param>
    /// <param name="whiteBalance">If non-1, the convergence operates in WB-scaled space:
    /// median/mad/binNorm are all multiplied by this factor before deriving shadows and
    /// computing the post-stretch median. Use the per-channel WB or, for luma convergence,
    /// the Rec.709-weighted WB scalar. Without this, convergence finds a factor X assuming
    /// pre-WB shadow positions, but the per-channel rendering then applies WB-scaled stats; 
    /// each channel's actual post-stretch median ends up offset from the target.</param>
    /// <returns>The converged stretch factor and corresponding midtones value.</returns>
    public static (double ConvergedFactor, double ConvergedMidtones) ConvergeStretchFactor(
        ImageHistogram histogram,
        float pedestal, float median, float mad,
        double initialFactor,
        double shadowsClipping = -3d,
        double targetMedian = 0.25,
        int maxIterations = 20,
        double tolerance = 0.005,
        float whiteBalance = 1f)
    {
        var bins = histogram.Histogram;
        var binMax = (float)(histogram.RescaledMaxValue ?? 65535f);
        var invBinMax = 1f / binMax;
        // Half of a pixel COUNT. Kept in double so the cumulative comparison below stays
        // exact -- see the accumulator note there.
        var halfTotal = histogram.Total * 0.5;

        // Apply WB to convergence stats so shadow/midtones/rescale match the post-WB rendering.
        var wbMedian = median * whiteBalance;
        var wbMad = mad * whiteBalance;

        // Bisection bounds for stretchFactor
        var lo = 0.001;
        var hi = 0.5;
        var factor = Math.Clamp(initialFactor, lo, hi);
        double midtones = 0;

        // Pre-compute normalized bin-centre values [0,1] in post-WB space.
        var binValues = new float[bins.Length];
        for (var i = 0; i < bins.Length; i++)
        {
            binValues[i] = (i + 0.5f) * invBinMax * whiteBalance;
        }

        for (var iter = 0; iter < maxIterations; iter++)
        {
            var (shadows, m, highlights, rescale) = ComputeStretchParameters(wbMedian, wbMad, factor, shadowsClipping);
            midtones = m;

            // Walk histogram bins, accumulate stretched counts to find post-stretch median.
            // The accumulator is a COUNT and must be integral: as a float it saturated at
            // 2^24 = 16,777,216, which every modern full-frame sensor exceeds (a 24 MP frame
            // is 24,000,000 px), after which `+= bins[i]` silently rounded small bins away.
            // Benign on a background-dominated astro frame, where halfTotal is reached in the
            // first few bins; wrong on an image whose median bin is late (a photo or a drawing,
            // where most pixels sit near white spread over many bins), which shifted the
            // post-stretch median index and therefore the converged stretch. Same failure mode
            // the total_value comment in Image.Histogram.cs documents.
            var cumulative = 0L;
            var medianIdx = -1;
            for (var i = 0; i < bins.Length; i++)
            {
                cumulative += bins[i];
                if (cumulative >= halfTotal)
                {
                    medianIdx = i;
                    break;
                }
            }

            if (medianIdx < 0) break;

            // Compute the stretched value at the median bin
            var binNorm = binValues[medianIdx];
            var stretchedMedian = StretchValue(binNorm, /*normFactor*/1f, pedestal, shadows, m, rescale);

            if (Math.Abs(stretchedMedian - targetMedian) <= tolerance)
            {
                return (factor, midtones);
            }

            // Bisect. The post-stretch median is monotonically *increasing* in stretchFactor for
            // typical (median<0.5) astro images: at factor=0.001 the MTF midtones value collapses
            // to ~1 and output goes to 0; at factor=0.5 midtones=0.5 (identity) and output is the
            // rescaled value. So:
            //   too bright (stretchedMedian > target)  ->  factor too HIGH  ->  bisect lower (hi = factor)
            //   too dim   (stretchedMedian < target)   ->  factor too LOW   ->  bisect upper (lo = factor)
            if (stretchedMedian > targetMedian)
            {
                hi = factor;
            }
            else
            {
                lo = factor;
            }
            factor = (lo + hi) * 0.5;
        }

        return (factor, midtones);
    }

    /// <summary>
    /// Which post-stretch metric <see cref="ConvergeGhsStretchFactor"/>
    /// bisects against. <see cref="Median"/> is the historical default
    /// (PixInsight STF convention); <see cref="Mode"/> targets the bg
    /// peak instead, matching Paul (Polymath Astro)'s "lift the
    /// histogram peak to ~0.25" recipe. Mode-target produces a visibly
    /// brighter result for typical astro frames because median sits
    /// above mode (long signal tail), so converging the median to 0.25
    /// leaves the bg peak well below it.
    /// </summary>
    public enum GhsConvergeTarget
    {
        Median,
        Mode,
    }

    /// <summary>
    /// Result of <see cref="ConvergeGhsStretchFactor"/>. <see cref="LnD"/>
    /// is the converged stretch factor (user-facing
    /// <c>ln(D + 1)</c> convention); <see cref="PostStretchMedian"/> /
    /// <see cref="PostStretchMode"/> / <see cref="LogSlopeRSquared"/>
    /// report where the converged curve landed (both metrics are always
    /// computed, regardless of which one the bisection targeted).
    /// <see cref="Converged"/> is true iff the bisection satisfied the
    /// caller's tolerance on the chosen target metric.
    /// </summary>
    public readonly record struct GhsConvergence(
        double LnD,
        double PostStretchMedian,
        double PostStretchMode,
        double LogSlopeRSquared,
        bool Converged);

    /// <summary>
    /// Bisects <c>LnD</c> until the post-stretch metric selected by
    /// <paramref name="target"/> lands within <paramref name="tolerance"/>
    /// of <paramref name="targetValue"/>. <c>B</c>, <c>SP</c>, <c>LP</c>,
    /// <c>HP</c> are fixed across the bisection -- LnD is the natural
    /// single variable that controls curve strength, mirroring
    /// <see cref="ConvergeStretchFactor"/> for MTF. Cheap: each iteration
    /// builds a 65536-entry LUT once and walks the histogram bins through
    /// it; no per-pixel pass through the image. Reports the post-stretch
    /// log-slope R^2 as an advisory quality marker; it does NOT drive
    /// convergence (narrowband / steep nebula inputs naturally violate
    /// the exponential-decay assumption the R^2 measures against, and
    /// the metric is left for the operator to interpret).
    /// </summary>
    /// <remarks>
    /// <para>Monotonicity: higher <c>LnD</c> = larger <c>D</c> = stronger
    /// curve = higher post-stretch median (and higher post-stretch mode)
    /// for stretch-from-linear use where <c>SP &lt; target</c>.
    /// Bisection direction: <c>metric &lt; target</c> -> raise lo;
    /// <c>metric &gt; target</c> -> lower hi.</para>
    ///
    /// <para><see cref="GhsConvergeTarget.Median"/> is the historical
    /// PixInsight STF default and converges to a stretched look where the
    /// bulk of the histogram lands at the requested value. For typical
    /// linear astro frames this leaves the bg peak (mode) well below the
    /// target median, producing a dim-looking result.
    /// <see cref="GhsConvergeTarget.Mode"/> targets the bg peak instead,
    /// matching Paul (Polymath Astro)'s recipe.</para>
    ///
    /// <para>The log-slope R^2 is computed at the converged LnD only.
    /// Score &gt;= 0.9 generally indicates a well-stretched broadband
    /// astro frame (exponential decay above the bg peak); &lt; 0.7 is
    /// either narrowband (legitimate violation of the decay model) or
    /// a poor stretch. Use as a hint, not a hard gate.</para>
    /// </remarks>
    /// <param name="histogram">Pre-computed channel-0 histogram. Must
    /// have <see cref="ImageHistogram.Total"/> &gt; 0.</param>
    /// <param name="b">GHS signed local stretch intensity. Default
    /// <c>8.0</c> (Paul's case-1 hyperbolic branch).</param>
    /// <param name="sp">Symmetry point. Caller-supplied (typically
    /// <see cref="EstimateRisingEdge"/> on the linear input).</param>
    /// <param name="lp">Shadow protection point.</param>
    /// <param name="hp">Highlight protection point.</param>
    /// <param name="targetValue">Desired post-stretch value of the chosen
    /// <paramref name="target"/> metric. Default <c>0.25</c> (PixInsight
    /// STF convention for median; Paul's bg-lift recipe for mode).</param>
    /// <param name="tolerance">Convergence tolerance on
    /// <paramref name="targetValue"/>. Default <c>0.01</c>.</param>
    /// <param name="minLnD">Lower bisection bound. Default <c>0.1</c>.</param>
    /// <param name="maxLnD">Upper bisection bound. Default <c>8.0</c>
    /// (corresponds to D ~= 2980 -- extreme stretch). The reference
    /// PixInsight script uses a slider range to roughly 8.</param>
    /// <param name="maxIterations">Bisection iteration cap. Default <c>20</c>.</param>
    /// <param name="target">Which post-stretch metric to bisect against.
    /// Default <see cref="GhsConvergeTarget.Median"/>.</param>
    public static GhsConvergence ConvergeGhsStretchFactor(
        ImageHistogram histogram,
        double b = 8.0,
        double sp = 0.05,
        double lp = 0.0,
        double hp = 0.8,
        double targetValue = 0.25,
        double tolerance = 0.01,
        double minLnD = 0.1,
        double maxLnD = 8.0,
        int maxIterations = 20,
        GhsConvergeTarget target = GhsConvergeTarget.Median)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLnD - minLnD);

        if (histogram.Total <= 0)
        {
            return new GhsConvergence(1.30, double.NaN, double.NaN, double.NaN, Converged: false);
        }

        const int LutSize = 65536;
        Span<float> lut = new float[LutSize];
        var bins = histogram.Histogram;
        var binCount = bins.Length;
        var halfTotal = histogram.Total * 0.5;
        var binMax = histogram.RescaledMaxValue ?? 65535f;
        var invBinMax = 1f / binMax;

        // Scratch projection buffer reused across iterations when we need
        // the post-stretch mode (median uses the cumulative-walk shortcut
        // and doesn't need a projection).
        var postBins = target == GhsConvergeTarget.Mode ? new uint[binCount] : null;

        var lo = minLnD;
        var hi = maxLnD;
        var lnD = Math.Clamp(1.30, lo, hi);
        var lastMedian = double.NaN;
        var lastMode = double.NaN;
        var converged = false;

        for (var iter = 0; iter < maxIterations; iter++)
        {
            BuildGhsLut(lut, lnD, b, sp, lp, hp);
            lastMedian = ComputePostStretchMedian(lut, bins, halfTotal, invBinMax);
            double metric;
            // The scratch bins exist EXACTLY when the target is Mode (see their declaration), so
            // their presence is the same condition said in the form that carries the array with it.
            if (postBins is not null)
            {
                lastMode = ComputePostStretchMode(lut, bins, invBinMax, postBins);
                metric = lastMode;
            }
            else
            {
                metric = lastMedian;
            }

            if (double.IsNaN(metric)) break;
            if (Math.Abs(metric - targetValue) <= tolerance)
            {
                converged = true;
                break;
            }

            // metric < target -> curve too weak -> raise lnD.
            if (metric < targetValue) lo = lnD;
            else hi = lnD;
            lnD = (lo + hi) * 0.5;
        }

        // Final pass on the converged LnD to compute both metrics + R^2.
        // Whichever metric wasn't the bisection target is still computed
        // for telemetry so the caller sees the full picture.
        BuildGhsLut(lut, lnD, b, sp, lp, hp);
        if (double.IsNaN(lastMedian))
        {
            lastMedian = ComputePostStretchMedian(lut, bins, halfTotal, invBinMax);
        }
        if (double.IsNaN(lastMode))
        {
            postBins ??= new uint[binCount];
            lastMode = ComputePostStretchMode(lut, bins, invBinMax, postBins);
        }
        var rSquared = ComputeLogSlopeRSquared(lut, bins, invBinMax);

        return new GhsConvergence(lnD, lastMedian, lastMode, rSquared, converged);
    }

    /// <summary>
    /// Walks <paramref name="bins"/> through <paramref name="lut"/> to
    /// find the post-stretch median (the post-stretch value at which
    /// cumulative count first reaches <paramref name="halfTotal"/>).
    /// Same idea as <see cref="ConvergeStretchFactor"/>'s inner loop but
    /// generalised: each bin's center value maps through the LUT to its
    /// post-stretch value; cumulative bin counts find the 50th percentile.
    /// </summary>
    private static double ComputePostStretchMedian(
        ReadOnlySpan<float> lut, ImmutableArray<uint> bins, double halfTotal, float invBinMax)
    {
        var binCount = bins.Length;
        // A count, so integral -- see the note in ConvergeStretchFactor.
        var cumulative = 0L;
        for (var i = 0; i < binCount; i++)
        {
            cumulative += bins[i];
            if (cumulative >= halfTotal)
            {
                var v = (i + 0.5f) * invBinMax;
                if (v > 1f) v = 1f;
                var idx = v * (lut.Length - 1);
                var i0 = (int)idx;
                if (i0 >= lut.Length - 1) return lut[lut.Length - 1];
                var frac = idx - i0;
                return lut[i0] * (1f - frac) + lut[i0 + 1] * frac;
            }
        }
        return double.NaN;
    }

    /// <summary>
    /// Projects <paramref name="bins"/> through <paramref name="lut"/>
    /// into <paramref name="postBins"/> (caller-owned, length == bins;
    /// cleared on entry) and returns the post-stretch mode -- the
    /// centre value of the most populated post-stretch bin. Returns
    /// <see cref="double.NaN"/> when no input bin is populated. Caller
    /// reuses <paramref name="postBins"/> across iterations to avoid
    /// per-iteration allocation.
    /// </summary>
    /// <remarks>
    /// The stretch warps bin widths, so the post-stretch mode is NOT
    /// the LUT value of the input mode: multiple input bins can pile
    /// into a single post-stretch bin where the curve is steep.
    /// Projection is therefore the only correct way to find it.
    /// O(binCount) per call.
    /// </remarks>
    private static double ComputePostStretchMode(
        ReadOnlySpan<float> lut, ImmutableArray<uint> bins, float invBinMax, uint[] postBins)
    {
        var binCount = bins.Length;
        Array.Clear(postBins);
        for (var i = 0; i < binCount; i++)
        {
            if (bins[i] == 0) continue;
            var v = (i + 0.5f) * invBinMax;
            if (v > 1f) v = 1f;
            var idx = v * (lut.Length - 1);
            var i0 = (int)idx;
            var stretched = i0 >= lut.Length - 1
                ? lut[lut.Length - 1]
                : lut[i0] + (lut[i0 + 1] - lut[i0]) * (idx - i0);
            var outIdx = (int)(stretched * (binCount - 1));
            if (outIdx < 0) outIdx = 0;
            else if (outIdx >= binCount) outIdx = binCount - 1;
            postBins[outIdx] += bins[i];
        }

        var peakIdx = 0;
        var peakCount = 0u;
        for (var i = 0; i < binCount; i++)
        {
            if (postBins[i] > peakCount) { peakCount = postBins[i]; peakIdx = i; }
        }
        if (peakCount == 0) return double.NaN;
        return (peakIdx + 0.5) / binCount;
    }

    /// <summary>
    /// Computes the R^2 of a least-squares linear fit on
    /// <c>(value, log(count))</c> sampled from the post-stretch
    /// histogram above the bg peak. A well-stretched broadband astro
    /// frame produces approximate exponential decay above the bg peak
    /// -- linear when plotted log-y, R^2 close to 1. Narrowband or
    /// steep nebula inputs naturally fail this; the metric is advisory.
    /// </summary>
    /// <returns>R^2 in <c>[0, 1]</c>, or <see cref="double.NaN"/> when
    /// the post-stretch histogram lacks enough non-empty bins above
    /// the peak to fit a line (e.g. all pixels collapse to a single
    /// bin under an extreme stretch).</returns>
    private static double ComputeLogSlopeRSquared(
        ReadOnlySpan<float> lut, ImmutableArray<uint> bins, float invBinMax)
    {
        var binCount = bins.Length;
        // Project input histogram into a post-stretch histogram by
        // mapping each input bin's center value through the LUT, then
        // find the peak. Shared with the Mode-target convergence path
        // via ComputePostStretchMode.
        var postBins = new uint[binCount];
        var modeValue = ComputePostStretchMode(lut, bins, invBinMax, postBins);
        if (double.IsNaN(modeValue)) return double.NaN;
        var peakIdx = (int)(modeValue * binCount);
        if (peakIdx >= binCount) peakIdx = binCount - 1;

        // Sample from just above the peak through 0.95 of the top bin.
        // Skip a small margin past the peak (we want the decay region,
        // not the peak itself); cap at 0.95 to avoid the edge artifacts
        // that often live in the final few bins.
        var startIdx = peakIdx + (int)(binCount * 0.02);  // 2% past peak
        var endIdx = (int)(binCount * 0.95);
        if (endIdx - startIdx < 16) return double.NaN; // too few sample bins

        // Build the (x, y) pairs: x = bin value, y = log(count + 1)
        // -- the +1 epsilon prevents log(0) on empty bins without
        // distorting the regression on populated ones.
        // Compute regression statistics in a single pass.
        double sumX = 0, sumY = 0, sumXX = 0, sumXY = 0;
        var n = 0;
        for (var i = startIdx; i <= endIdx; i++)
        {
            var x = (double)i / (binCount - 1);
            var y = Math.Log(postBins[i] + 1.0);
            sumX += x;
            sumY += y;
            sumXX += x * x;
            sumXY += x * y;
            n++;
        }
        if (n < 2) return double.NaN;

        var meanX = sumX / n;
        var meanY = sumY / n;
        var varX = sumXX / n - meanX * meanX;
        if (varX <= 0) return double.NaN;
        var covXY = sumXY / n - meanX * meanY;
        var slope = covXY / varX;
        var intercept = meanY - slope * meanX;

        double ssTot = 0, ssRes = 0;
        for (var i = startIdx; i <= endIdx; i++)
        {
            var x = (double)i / (binCount - 1);
            var y = Math.Log(postBins[i] + 1.0);
            var yHat = intercept + slope * x;
            ssTot += (y - meanY) * (y - meanY);
            ssRes += (y - yHat) * (y - yHat);
        }
        if (ssTot <= 0) return double.NaN;
        return Math.Clamp(1.0 - ssRes / ssTot, 0.0, 1.0);
    }
}

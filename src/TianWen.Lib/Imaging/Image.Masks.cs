using System;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging;

public partial class Image
{
    // Rec.709 luma, the codebase default (see StretchUniforms.LumaWeights). Masks are shape-only,
    // so the exact weights barely matter; kept as a default callers can override.
    private static readonly (float R, float G, float B) DefaultLumaWeights = (0.2126f, 0.7152f, 0.0722f);

    /// <summary>
    /// Builds a feathered <b>luminance range mask</b> as a single-channel <see cref="Image"/> in [0, 1]:
    /// ~1 over mid-tone signal (nebulosity), ~0 in the background, and ~0 in the brightest highlights
    /// (star cores). This is the reusable primitive behind masked saturation, masked contrast boost, and
    /// any other "affect the signal, protect the background and stars" operation -- feed it to
    /// <see cref="BlendThroughMask"/>. The result is an ordinary <see cref="Image"/>, so it renders,
    /// exports, and reports statistics like any other (handy for previewing what a step will touch).
    /// </summary>
    /// <param name="shadowPercentile">Luminance percentile taken as the background anchor; the mask is 0
    /// at or below it. Default 40 (the 40th percentile is a robust background estimate for a stretched
    /// deep-sky frame). In [0, 100].</param>
    /// <param name="shadowGamma">Exponent applied to the shadow ramp; &gt;1 pulls faint signal down so only
    /// clearly-above-background pixels get full weight. Default 1.5.</param>
    /// <param name="highlightStart">Luminance where the highlight roll-off begins; above this the mask
    /// fades back to 0 to protect star cores / clipped highlights. Default 0.9. In (0, 1].</param>
    /// <param name="highlightWidth">Width of the highlight roll-off below <paramref name="highlightStart"/>.
    /// Default 0.3; smaller = sharper highlight protection.</param>
    /// <param name="blurSigma">Gaussian feather (pixels) so the mask has no hard edges. Default 3. 0 = no
    /// blur.</param>
    /// <param name="lumaWeights">Luminance weights; defaults to Rec.709.</param>
    /// <returns>A single-channel <see cref="Image"/> mask in [0, 1], same Width/Height as the source.</returns>
    public Image LuminanceRangeMask(
        float shadowPercentile = 40f,
        float shadowGamma = 1.5f,
        float highlightStart = 0.9f,
        float highlightWidth = 0.3f,
        float blurSigma = 3f,
        (float R, float G, float B)? lumaWeights = null)
    {
        var w = Width;
        var h = Height;
        var count = w * h;

        // Luminance. Mono images use the single channel directly.
        var luma = new float[count];
        if (ChannelCount >= 3)
        {
            var (wr, wg, wb) = lumaWeights ?? DefaultLumaWeights;
            var r = GetChannelSpan(0);
            var g = GetChannelSpan(1);
            var b = GetChannelSpan(2);
            for (var i = 0; i < count; i++)
            {
                luma[i] = wr * r[i] + wg * g[i] + wb * b[i];
            }
        }
        else
        {
            GetChannelSpan(0).CopyTo(luma);
        }

        // Background anchor + peak. PercentileFast reorders its buffer, so percentile off a scratch copy.
        var scratch = new float[count];
        luma.CopyTo(scratch, 0);
        var bg = StatisticsHelper.PercentileFast(scratch, Math.Clamp(shadowPercentile / 100f, 0f, 1f));
        var maxL = float.NegativeInfinity;
        for (var i = 0; i < count; i++)
        {
            if (luma[i] > maxL) maxL = luma[i];
        }

        var invSpan = 1f / MathF.Max(maxL - bg, 1e-5f);
        var invHi = highlightWidth > 0f ? 1f / highlightWidth : float.PositiveInfinity;

        var mask = new float[count];
        for (var i = 0; i < count; i++)
        {
            var l = luma[i];
            // Shadow ramp: rise from background to peak, steepened by gamma.
            var low = Clamp01((l - bg) * invSpan);
            if (shadowGamma != 1f) low = MathF.Pow(low, shadowGamma);
            // Highlight roll-off: fade to 0 above highlightStart to protect star cores.
            var high = highlightWidth > 0f ? Clamp01((highlightStart - l) * invHi) : 1f;
            mask[i] = low * high;
        }

        if (blurSigma > 0f)
        {
            mask = SeparableGaussianBlur(mask, w, h, blurSigma);
        }

        var channel = new float[h, w];
        MemoryMarshal.CreateSpan(ref mask[0], count).CopyTo(MemoryMarshal.CreateSpan(ref channel[0, 0], count));
        return FromChannel(channel, maxValue: 1f, minValue: 0f);
    }

    /// <summary>
    /// Blends <paramref name="processed"/> into this image through a single-channel <paramref name="mask"/>:
    /// <c>result = this * (1 - mask) + processed * mask</c>, per pixel, broadcast across all channels. This
    /// is what makes any whole-image operation "masked" -- e.g.
    /// <c>img.BlendThroughMask(img.Saturate(2.5f), img.LuminanceRangeMask())</c>. The mask is used verbatim
    /// (not re-clamped), so pre-scale it if you want a partial-strength apply.
    /// </summary>
    /// <param name="processed">The processed image to blend in where the mask is high. Same shape as this.</param>
    /// <param name="mask">Single-channel blend factor in [0, 1], same Width/Height as this.</param>
    /// <exception cref="ArgumentException">Shapes mismatch, or the mask is not single-channel.</exception>
    public Image BlendThroughMask(Image processed, Image mask)
    {
        ValidateSameShape(processed);
        if (mask.Width != Width || mask.Height != Height)
        {
            throw new ArgumentException(
                $"Mask shape mismatch: image is {Height}x{Width}, mask is {mask.Height}x{mask.Width}.",
                nameof(mask));
        }
        if (mask.ChannelCount != 1)
        {
            throw new ArgumentException($"Mask must be single-channel, got {mask.ChannelCount} channels.", nameof(mask));
        }

        var m = mask.GetChannelSpan(0);
        var dst = CreateChannelData(ChannelCount, Height, Width);
        for (var c = 0; c < ChannelCount; c++)
        {
            var baseSpan = GetChannelSpan(c);
            var procSpan = processed.GetChannelSpan(c);
            var output = MemoryMarshal.CreateSpan(ref dst[c][0, 0], dst[c].Length);
            // output = base + (proc - base) * mask  == base*(1-m) + proc*m
            for (var i = 0; i < output.Length; i++)
            {
                output[i] = baseSpan[i] + (procSpan[i] - baseSpan[i]) * m[i];
            }
        }
        return new Image(dst, BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta);
    }

    /// <summary>
    /// Colour saturation: pushes each channel away from its per-pixel luminance by
    /// <paramref name="boost"/> (<c>out = L + (in - L) * boost</c>), brought back at its own luminance
    /// (<see cref="ClipKeepingLuminance"/>) where it leaves [0, 1], or the image's own peak where that
    /// is above 1 (a deblurred star's, <see cref="ImageMeta.UnitReferred"/>). Whole-image and
    /// unmasked -- compose with <see cref="LuminanceRangeMask"/> + <see cref="BlendThroughMask"/> for a
    /// masked saturation that leaves the background and star cores alone. A no-op copy for &lt;3-channel
    /// (mono) images.
    /// </summary>
    /// <param name="boost">Saturation multiplier. 1 = unchanged, &gt;1 more saturated, &lt;1 desaturated.</param>
    /// <param name="lumaWeights">Luminance weights; defaults to Rec.709.</param>
    public Image Saturate(float boost, (float R, float G, float B)? lumaWeights = null)
    {
        if (ChannelCount < 3)
        {
            return new Image(CopyChannelData(), BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta);
        }

        var weights = lumaWeights ?? DefaultLumaWeights;
        var top = MathF.Max(1f, MaxValue);
        var dst = CreateChannelData(ChannelCount, Height, Width);
        var r = GetChannelSpan(0);
        var g = GetChannelSpan(1);
        var b = GetChannelSpan(2);
        var rDst = MemoryMarshal.CreateSpan(ref dst[0][0, 0], dst[0].Length);
        var gDst = MemoryMarshal.CreateSpan(ref dst[1][0, 0], dst[1].Length);
        var bDst = MemoryMarshal.CreateSpan(ref dst[2][0, 0], dst[2].Length);
        for (var i = 0; i < rDst.Length; i++)
        {
            var l = weights.R * r[i] + weights.G * g[i] + weights.B * b[i];
            (rDst[i], gDst[i], bDst[i]) = InRange(
                MathF.Max(l + (r[i] - l) * boost, 0f), MathF.Max(l + (g[i] - l) * boost, 0f), MathF.Max(l + (b[i] - l) * boost, 0f), top, weights);
        }
        for (var c = 3; c < ChannelCount; c++)
        {
            GetChannelSpan(c).CopyTo(MemoryMarshal.CreateSpan(ref dst[c][0, 0], dst[c].Length));
        }
        return new Image(dst, BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta);
    }

    /// <summary>
    /// <see cref="Saturate"/> where there is signal: the sky at and below <paramref name="background"/> and the star cores keep their
    /// colour, through the mask the display's finish uses (<see cref="ApplyFinish"/>, <see cref="FinishMask"/>), so a saved image has
    /// the colour the viewer's Tone popover shows. A no-op copy for a mono image.
    /// </summary>
    /// <param name="boost">Saturation multiplier. 1 = unchanged, &gt;1 more saturated, &lt;1 desaturated.</param>
    /// <param name="background">The stretched sky's level, in [0, 1) (<see cref="EstimateBackgroundPeak"/>).</param>
    /// <param name="lumaWeights">Luminance weights; defaults to Rec.709.</param>
    public Image SaturateSignal(float boost, float background, (float R, float G, float B)? lumaWeights = null)
    {
        var dst = CopyChannelData();
        if (ChannelCount >= 3)
        {
            var weights = lumaWeights ?? DefaultLumaWeights;
            var top = MathF.Max(1f, MaxValue);
            var r = MemoryMarshal.CreateSpan(ref dst[0][0, 0], dst[0].Length);
            var g = MemoryMarshal.CreateSpan(ref dst[1][0, 0], dst[1].Length);
            var b = MemoryMarshal.CreateSpan(ref dst[2][0, 0], dst[2].Length);
            for (var i = 0; i < r.Length; i++)
            {
                // A pixel one colour is missing from has no luminance to move about; it stays as it is.
                if (float.IsNaN(r[i] + g[i] + b[i]))
                {
                    continue;
                }

                ApplyFinish(ref r[i], ref g[i], ref b[i], contrast: 0f, boost, background, weights);
                (r[i], g[i], b[i]) = InRange(r[i], g[i], b[i], top, weights);
            }
        }

        return new Image(dst, BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta);
    }

    /// <summary>
    /// Contrast boost via the shared <see cref="ApplyBoost"/> S-curve (the same curve the stretch pipeline
    /// uses), applied per channel. Whole-image and unmasked -- compose with <see cref="LuminanceRangeMask"/>
    /// + <see cref="BlendThroughMask"/> for a masked contrast boost that leaves the background alone (the
    /// Affinity "masked contrast boost" macro). Expects stretched values in [0, 1].
    /// </summary>
    /// <param name="boost">Boost amount (0 = off, typical 0.25-1.5).</param>
    /// <param name="backgroundLevel">Symmetry point of the curve (post-stretch background). Null derives it
    /// from <see cref="EstimateBackgroundPeak"/>.</param>
    public Image ContrastBoost(float boost, float? backgroundLevel = null)
    {
        var bg = backgroundLevel ?? EstimateBackgroundPeak();
        var dst = CreateChannelData(ChannelCount, Height, Width);
        for (var c = 0; c < ChannelCount; c++)
        {
            var src = GetChannelSpan(c);
            var output = MemoryMarshal.CreateSpan(ref dst[c][0, 0], dst[c].Length);
            for (var i = 0; i < output.Length; i++)
            {
                output[i] = ApplyBoost(src[i], boost, bg);
            }
        }
        return new Image(dst, BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta);
    }

    /// <summary>
    /// Per-pixel complement <c>1 - v</c>, per channel. The mask-inversion primitive: an inverted
    /// <see cref="LuminanceRangeMask"/> selects the background instead of the signal (e.g. for a
    /// background-only smoothing pass through <see cref="BlendThroughMask"/>). Expects unit-range
    /// [0, 1] input (a mask or stretched data); values outside come out outside symmetrically.
    /// NaN propagates.
    /// </summary>
    public Image Invert()
    {
        var dst = CreateChannelData(ChannelCount, Height, Width);
        for (var c = 0; c < ChannelCount; c++)
        {
            var src = GetChannelSpan(c);
            var output = MemoryMarshal.CreateSpan(ref dst[c][0, 0], dst[c].Length);
            for (var i = 0; i < output.Length; i++)
            {
                output[i] = 1f - src[i];
            }
        }
        return new Image(dst, BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta);
    }

    /// <summary>
    /// Hard threshold, per channel: <c>v &gt;= threshold ? 1 : 0</c>. Turns a soft mask (or a
    /// stretched image) into a binary selection; follow with <see cref="GaussianBlur"/> to
    /// feather the hard edge back into a usable blend mask (the classic binarize-then-feather
    /// mask recipe). NaN maps to 0 (not selected).
    /// </summary>
    /// <param name="threshold">Selection cut-off in [0, 1].</param>
    public Image Binarize(float threshold)
    {
        var dst = CreateChannelData(ChannelCount, Height, Width);
        for (var c = 0; c < ChannelCount; c++)
        {
            var src = GetChannelSpan(c);
            var output = MemoryMarshal.CreateSpan(ref dst[c][0, 0], dst[c].Length);
            for (var i = 0; i < output.Length; i++)
            {
                output[i] = src[i] >= threshold ? 1f : 0f;
            }
        }
        return new Image(dst, BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta);
    }

    /// <summary>
    /// Per-channel separable Gaussian blur (edge-clamped). On a mask this IS feathering --
    /// soften a hard selection edge (e.g. after <see cref="Binarize"/>) so the blend through
    /// <see cref="BlendThroughMask"/> has no visible seam; the same kernel
    /// <see cref="LuminanceRangeMask"/> applies internally via its <c>blurSigma</c> parameter.
    /// Returns the same instance (no allocation) when <paramref name="sigma"/> is &lt;= 0.
    /// </summary>
    /// <param name="sigma">Gaussian sigma in pixels. Kernel radius is <c>ceil(3 * sigma)</c>.</param>
    public Image GaussianBlur(float sigma)
    {
        if (sigma <= 0f)
        {
            return this;
        }

        var w = Width;
        var h = Height;
        var dst = CreateChannelData(ChannelCount, h, w);
        var flat = new float[w * h];
        for (var c = 0; c < ChannelCount; c++)
        {
            GetChannelSpan(c).CopyTo(flat);
            var blurred = SeparableGaussianBlur(flat, w, h, sigma);
            MemoryMarshal.CreateSpan(ref blurred[0], blurred.Length)
                .CopyTo(MemoryMarshal.CreateSpan(ref dst[c][0, 0], dst[c].Length));
        }
        return new Image(dst, BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta);
    }

    // A pixel that stronger colour took past the top is brought back at its own luminance, as the display does (ClipKeepingLuminance).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (float R, float G, float B) InRange(float r, float g, float b, float top, (float R, float G, float B) weights)
    {
        if (!(MathF.Max(r, MathF.Max(g, b)) > top))
        {
            return (r, g, b);
        }

        var (red, green, blue) = ClipKeepingLuminance(r / top, g / top, b / top, weights);
        return (red * top, green * top, blue * top);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Clamp01(float v) => ClampTo(v, 1f);

    private static float ClampTo(float v, float top) => v < 0f ? 0f : v > top ? top : v;

    /// <summary>
    /// Separable Gaussian blur on a row-major <c>float[]</c> (edge-clamped both axes). A plain flat-raster
    /// blur -- distinct from <c>MilkyWayTextureBaker.GaussianBlur</c>, which is spherical (RA-wrap,
    /// dec-scaled sigma) and not applicable here. Also the low-pass of the denoiser's per-pixel noise plane
    /// (<see cref="Degradation.StretchedNoise"/>), so the plane the exporter writes and the one the runner
    /// computes are smoothed by the same code.
    /// </summary>
    /// <remarks>
    /// <b>Bit for bit the plain two-loop blur, faster.</b> Each output pixel is still the sum of its taps in
    /// ascending tap order starting from zero, one multiply and one add per tap, so every value equals the
    /// scalar loop's exactly; what changed is only the order in which PIXELS are visited. Both passes add one tap
    /// across a whole row at a time (vectorised, and the vertical pass reads rows front to back instead of
    /// striding a column per pixel), and rows run in parallel. It is the noise estimator's inner cost: the tile
    /// export blurs every channel of every sub, and the scalar form made that export six to thirteen times its
    /// pre-plane time (2026-09-29). <c>GaussianBlurParityTests</c> holds the two equal.
    /// </remarks>
    internal static float[] SeparableGaussianBlur(float[] src, int w, int h, float sigma)
    {
        var radius = Math.Max(1, (int)MathF.Ceiling(sigma * 3f));
        var kernel = new float[radius * 2 + 1];
        var twoSigmaSq = 2f * sigma * sigma;
        var norm = 0f;
        for (var i = -radius; i <= radius; i++)
        {
            var k = MathF.Exp(-i * i / twoSigmaSq);
            kernel[i + radius] = k;
            norm += k;
        }
        var inv = 1f / norm;
        for (var i = 0; i < kernel.Length; i++) kernel[i] *= inv;

        var tmp = new float[src.Length];
        var dst = new float[src.Length];
        if ((long)w * h < BlurParallelMinPixels)
        {
            for (var y = 0; y < h; y++)
            {
                BlurRowHorizontal(src.AsSpan(y * w, w), tmp.AsSpan(y * w, w), kernel, radius);
            }
            for (var y = 0; y < h; y++)
            {
                BlurRowVertical(tmp, dst.AsSpan(y * w, w), y, w, h, kernel, radius);
            }
        }
        else
        {
            ParallelFor.Run(h, y => BlurRowHorizontal(src.AsSpan(y * w, w), tmp.AsSpan(y * w, w), kernel, radius));
            ParallelFor.Run(h, y => BlurRowVertical(tmp, dst.AsSpan(y * w, w), y, w, h, kernel, radius));
        }
        return dst;
    }

    /// <summary>Below this many pixels a blur runs on the calling thread: a tile's plane is 65,536 and is cheaper
    /// serial than scheduled.</summary>
    private const long BlurParallelMinPixels = 1 << 17;

    /// <summary>One row of the horizontal pass: tap by tap across the row, each pixel's taps in ascending order,
    /// the samples past either end clamped to the edge sample as the scalar loop clamps them.</summary>
    private static void BlurRowHorizontal(ReadOnlySpan<float> row, Span<float> output, float[] kernel, int radius)
    {
        var w = row.Length;
        output.Clear();
        for (var t = -radius; t <= radius; t++)
        {
            var k = kernel[t + radius];
            // x + t < 0 for x below leftEnd, x + t >= w from rightStart on; between them the tap reads row[x + t].
            var leftEnd = Math.Min(w, Math.Max(0, -t));
            var rightStart = Math.Max(leftEnd, Math.Min(w, w - t));
            var first = row[0] * k;
            for (var x = 0; x < leftEnd; x++)
            {
                output[x] += first;
            }
            // On a row narrower than the kernel every tap can clamp, and the interior is empty (its start index
            // then lies outside the row, so it must not be sliced at all).
            if (rightStart > leftEnd)
            {
                AddScaled(row.Slice(leftEnd + t, rightStart - leftEnd), k, output.Slice(leftEnd, rightStart - leftEnd));
            }
            var last = row[w - 1] * k;
            for (var x = rightStart; x < w; x++)
            {
                output[x] += last;
            }
        }
    }

    /// <summary>One row of the vertical pass: the source rows the taps reach, each added whole, in tap order.</summary>
    private static void BlurRowVertical(float[] tmp, Span<float> output, int y, int w, int h, float[] kernel, int radius)
    {
        output.Clear();
        for (var t = -radius; t <= radius; t++)
        {
            var sy = y + t;
            if (sy < 0) sy = 0; else if (sy >= h) sy = h - 1;
            AddScaled(tmp.AsSpan(sy * w, w), kernel[t + radius], output);
        }
    }

    /// <summary><c>acc[i] += src[i] * k</c>: a multiply then an add, each rounded to float, exactly the scalar
    /// statement, so the vector lanes and the scalar tail agree with the plain loop bit for bit.</summary>
    private static void AddScaled(ReadOnlySpan<float> src, float k, Span<float> acc)
    {
        var i = 0;
        if (System.Numerics.Vector.IsHardwareAccelerated && src.Length >= System.Numerics.Vector<float>.Count)
        {
            var kv = new System.Numerics.Vector<float>(k);
            var n = System.Numerics.Vector<float>.Count;
            for (; i <= src.Length - n; i += n)
            {
                var product = new System.Numerics.Vector<float>(src.Slice(i, n)) * kv;
                (new System.Numerics.Vector<float>(acc.Slice(i, n)) + product).CopyTo(acc.Slice(i, n));
            }
        }
        for (; i < src.Length; i++)
        {
            acc[i] += src[i] * k;
        }
    }
}

/// <summary>
/// Knobs for a headless render's masked finish (the background- and star-core-protected saturation and contrast), which
/// is the stretch's own stage (<see cref="StretchUniforms.FinishContrast"/>, <see cref="StretchUniforms.FinishSaturation"/>,
/// <see cref="Image.ApplyFinish"/>), the one the viewer's Tone popover drives. Defaults are the identity so an all-default
/// instance is a no-op; consumers should treat a null options reference the same way.
/// </summary>
/// <param name="Saturation">Saturation multiplier through the signal mask. 1 = off; typical 1.3-2.0 for a finished
/// deep-sky render. Ignored on mono images.</param>
/// <param name="ContrastBoost">Masked contrast against the background, 0 (off) to 1 (the full S-curve); a larger value is
/// held at 1 (<see cref="ToFinishContrast"/>).</param>
public sealed record MaskedBoostOptions(float Saturation = 1f, float ContrastBoost = 0f)
{
    /// <summary>
    /// How much darker dust lanes and dark clouds are drawn, 0 (off) and up, at 1 a lane about twice as deep: the viewer's Tone &gt; Dust lanes, a stage of its own before the curves
    /// (<see cref="StretchUniforms.DustAmount"/>).
    /// </summary>
    public float DustAmount { get; init; }

    /// <summary>True when every knob is at its identity value -- callers skip the pass entirely.</summary>
    public bool IsNoOp => Saturation == 1f && ContrastBoost == 0f && !(DustAmount > 0f);

    /// <summary>
    /// <see cref="ContrastBoost"/> as the render's finish takes it (<see cref="StretchUniforms.FinishContrast"/>, 0 to 1):
    /// the masked contrast of a headless render is the stretch's own stage, the one the viewer's Tone popover drives, and a
    /// value above 1 is held at 1, the full S-curve.
    /// </summary>
    public static float ToFinishContrast(float contrastBoost) => Math.Clamp(contrastBoost, 0f, 1f);
}

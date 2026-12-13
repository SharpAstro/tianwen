using System;
using TianWen.Lib.Imaging;

namespace TianWen.Lib.Tests.Helpers;

// TEMPORARY. This file exists only to prove that #2734's refactor (one stretched-pixel kernel under RenderStretchedRgba and
// RenderStretchedRgba16) changed no output: it holds verbatim copies of the two methods as they were before the refactor.
// The next leg of the flight deletes it, with StretchRenderPreKernelParityTests.
internal static class StretchRenderPreKernelOracle
{
    private readonly ref struct StarScreen(ScreenedStars? curve, ReadOnlySpan<float> r, ReadOnlySpan<float> g, ReadOnlySpan<float> b)
    {
        public ScreenedStars? Curve { get; } = curve;
        public ReadOnlySpan<float> R { get; } = r;
        public ReadOnlySpan<float> G { get; } = g;
        public ReadOnlySpan<float> B { get; } = b;
    }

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

    internal static void Render8(
        Image img,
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
        var (channelCount, width, height) = img.Shape;
        var pixelCount = width * height;
        if (rgba32.Length < pixelCount * 4)
            throw new ArgumentException($"rgba32 length ({rgba32.Length}) too small for {width}x{height} ({pixelCount * 4} bytes needed)", nameof(rgba32));

        var isColor = channelCount >= 3;
        var ch0 = img.GetChannelSpan(0);
        var ch1 = isColor ? img.GetChannelSpan(1) : default;
        var ch2 = isColor ? img.GetChannelSpan(2) : default;
        var hasLut = curvesMode == 1 && !curveLut.IsEmpty && curvesBoost > 0f;
        var hasFinish = u.HasFinish;
        var reduceCompression = u.BackgroundReduceCompression(curvesMidpoint);
        var reduce = reduceCompression < 1f;
        var pivot = u.ReducedBackground(curvesMidpoint);
        var stars = StarScreenSpans(starScreen, width, height);

        for (var i = 0; i < pixelCount; i++)
        {
            float rOut, gOut, bOut;

            if (isColor)
            {
                var rRaw = ch0[i];
                var gRaw = ch1[i];
                var bRaw = ch2[i];

                if (u.Mode is StretchMode.Luma)
                {
                    var (rL, gL, bL) = Image.StretchLumaPixelCpu(rRaw, gRaw, bRaw, u);
                    // LumaBlend == 1: pure luma (status quo). < 1: blend with the per-channel
                    // linked path computed here on the fly, matching the GLSL Luma branch.
                    if (u.LumaBlend < 1f)
                    {
                        var rLnk = Image.StretchChannelCpu(rRaw, 0, u);
                        var gLnk = Image.StretchChannelCpu(gRaw, 1, u);
                        var bLnk = Image.StretchChannelCpu(bRaw, 2, u);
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
                    rOut = Image.StretchChannelCpu(rRaw, 0, u);
                    gOut = Image.StretchChannelCpu(gRaw, 1, u);
                    bOut = Image.StretchChannelCpu(bRaw, 2, u);
                }
            }
            else
            {
                // Mono: WB is meaningless for a single channel, so None stays a straight passthrough
                // (mirrors the GLSL mono path, which does not apply WhiteBalance in None mode).
                var raw = ch0[i];
                rOut = u.Mode is StretchMode.None ? raw : Image.StretchChannelCpu(raw, 0, u);
                gOut = bOut = rOut;
            }

            // The background reduce, straight after the stretch: the curve through the sky the stretch left
            // (curvesMidpoint) to the level asked for, on the whole pixel by its brightest channel so the hue stays the
            // stretch's, as the shader's reduceBackgroundRgb. Every later stage pivots on the reduced sky (pivot), which is
            // where the background now is.
            if (reduce)
            {
                Image.ReduceBackgroundRgb(ref rOut, ref gOut, ref bOut, curvesMidpoint, reduceCompression);
            }

            if (hasLut)
            {
                rOut = Image.ApplyCurveLut(rOut, curveLut, curvesBoost);
                gOut = Image.ApplyCurveLut(gOut, curveLut, curvesBoost);
                bOut = Image.ApplyCurveLut(bOut, curveLut, curvesBoost);
            }
            else if (curvesBoost > 0f)
            {
                rOut = Image.ApplyBoost(rOut, curvesBoost, pivot);
                gOut = Image.ApplyBoost(gOut, curvesBoost, pivot);
                bOut = Image.ApplyBoost(bOut, curvesBoost, pivot);
            }

            if (hdrAmount > 0f)
            {
                rOut = Image.ApplyHdr(rOut, hdrAmount, hdrKnee);
                gOut = Image.ApplyHdr(gOut, hdrAmount, hdrKnee);
                bOut = Image.ApplyHdr(bOut, hdrAmount, hdrKnee);
            }

            // The finish (masked contrast and saturation), after the soft clip as in the shader.
            if (hasFinish)
            {
                Image.ApplyFinish(ref rOut, ref gOut, ref bOut, u.FinishContrast, isColor ? u.FinishSaturation : 1f, pivot, u.LumaWeights);
            }

            // Optional post-stretch normalize: rescale so the predicted brightest pixel
            // (computed by PredictPostStretchMaxScale) lands at 1.0. Default scale=1 = no-op.
            if (u.NormalizeScale != 1f)
            {
                rOut *= u.NormalizeScale;
                gOut *= u.NormalizeScale;
                bOut *= u.NormalizeScale;
            }

            // The star split: the stars plate, stretched by its own colour asinh, screened over the starless picture after
            // everything the picture took (ScreenedStars.Display, ScreenStars, the shader's starScreen).
            if (stars.Curve is { } starCurve)
            {
                var (sr, sg, sb) = starCurve.Display(stars.R[i], stars.G[i], stars.B[i]);
                rOut = Image.ScreenStars(rOut, sr);
                gOut = Image.ScreenStars(gOut, sg);
                bOut = Image.ScreenStars(bOut, sb);
            }

            // Gamut-preserving max-channel scale -- see comment on the
            // 16-bit mirror RenderStretchedRgba16 below for the rationale.
            var maxOut = MathF.Max(rOut, MathF.Max(gOut, bOut));
            if (maxOut > 1f)
            {
                var s = 1f / maxOut;
                rOut *= s; gOut *= s; bOut *= s;
            }
            var o = i * 4;
            rgba32[o] = (byte)(MathF.Max(rOut, 0f) * 255f);
            rgba32[o + 1] = (byte)(MathF.Max(gOut, 0f) * 255f);
            rgba32[o + 2] = (byte)(MathF.Max(bOut, 0f) * 255f);
            rgba32[o + 3] = 255;
        }
    }

    internal static void Render16(
        Image img,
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
        var (channelCount, width, height) = img.Shape;
        var pixelCount = width * height;
        if (rgba64.Length < pixelCount * 4)
            throw new ArgumentException($"rgba64 length ({rgba64.Length}) too small for {width}x{height} ({pixelCount * 4} ushorts needed)", nameof(rgba64));

        var isColor = channelCount >= 3;
        var ch0 = img.GetChannelSpan(0);
        var ch1 = isColor ? img.GetChannelSpan(1) : default;
        var ch2 = isColor ? img.GetChannelSpan(2) : default;
        var hasLut = curvesMode == 1 && !curveLut.IsEmpty && curvesBoost > 0f;
        var hasFinish = u.HasFinish;
        var reduceCompression = u.BackgroundReduceCompression(curvesMidpoint);
        var reduce = reduceCompression < 1f;
        var pivot = u.ReducedBackground(curvesMidpoint);
        var stars = StarScreenSpans(starScreen, width, height);

        for (var i = 0; i < pixelCount; i++)
        {
            float rOut, gOut, bOut;

            if (isColor)
            {
                var rRaw = ch0[i];
                var gRaw = ch1[i];
                var bRaw = ch2[i];

                if (u.Mode is StretchMode.Luma)
                {
                    var (rL, gL, bL) = Image.StretchLumaPixelCpu(rRaw, gRaw, bRaw, u);
                    if (u.LumaBlend < 1f)
                    {
                        var rLnk = Image.StretchChannelCpu(rRaw, 0, u);
                        var gLnk = Image.StretchChannelCpu(gRaw, 1, u);
                        var bLnk = Image.StretchChannelCpu(bRaw, 2, u);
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
                    // Linear display: apply WhiteBalance directly (mirrors the GLSL None path and the
                    // 8-bit RenderStretchedRgba above). Neutral WB == passthrough.
                    rOut = MathF.Max(rRaw * u.WhiteBalance.R, 0f);
                    gOut = MathF.Max(gRaw * u.WhiteBalance.G, 0f);
                    bOut = MathF.Max(bRaw * u.WhiteBalance.B, 0f);
                }
                else
                {
                    rOut = Image.StretchChannelCpu(rRaw, 0, u);
                    gOut = Image.StretchChannelCpu(gRaw, 1, u);
                    bOut = Image.StretchChannelCpu(bRaw, 2, u);
                }
            }
            else
            {
                // Mono: WB is meaningless for a single channel; None stays a straight passthrough.
                var raw = ch0[i];
                rOut = u.Mode is StretchMode.None ? raw : Image.StretchChannelCpu(raw, 0, u);
                gOut = bOut = rOut;
            }

            // The background reduce, straight after the stretch: the curve through the sky the stretch left
            // (curvesMidpoint) to the level asked for, on the whole pixel by its brightest channel so the hue stays the
            // stretch's, as the shader's reduceBackgroundRgb. Every later stage pivots on the reduced sky (pivot), which is
            // where the background now is.
            if (reduce)
            {
                Image.ReduceBackgroundRgb(ref rOut, ref gOut, ref bOut, curvesMidpoint, reduceCompression);
            }

            if (hasLut)
            {
                rOut = Image.ApplyCurveLut(rOut, curveLut, curvesBoost);
                gOut = Image.ApplyCurveLut(gOut, curveLut, curvesBoost);
                bOut = Image.ApplyCurveLut(bOut, curveLut, curvesBoost);
            }
            else if (curvesBoost > 0f)
            {
                rOut = Image.ApplyBoost(rOut, curvesBoost, pivot);
                gOut = Image.ApplyBoost(gOut, curvesBoost, pivot);
                bOut = Image.ApplyBoost(bOut, curvesBoost, pivot);
            }

            if (hdrAmount > 0f)
            {
                rOut = Image.ApplyHdr(rOut, hdrAmount, hdrKnee);
                gOut = Image.ApplyHdr(gOut, hdrAmount, hdrKnee);
                bOut = Image.ApplyHdr(bOut, hdrAmount, hdrKnee);
            }

            // The finish (masked contrast and saturation), after the soft clip as in the shader.
            if (hasFinish)
            {
                Image.ApplyFinish(ref rOut, ref gOut, ref bOut, u.FinishContrast, isColor ? u.FinishSaturation : 1f, pivot, u.LumaWeights);
            }

            if (u.NormalizeScale != 1f)
            {
                rOut *= u.NormalizeScale;
                gOut *= u.NormalizeScale;
                bOut *= u.NormalizeScale;
            }

            // The star split: the stars plate, stretched by its own colour asinh, screened over the starless picture after
            // everything the picture took (ScreenedStars.Display, ScreenStars, the shader's starScreen).
            if (stars.Curve is { } starCurve)
            {
                var (sr, sg, sb) = starCurve.Display(stars.R[i], stars.G[i], stars.B[i]);
                rOut = Image.ScreenStars(rOut, sr);
                gOut = Image.ScreenStars(gOut, sg);
                bOut = Image.ScreenStars(bOut, sb);
            }

            // Gamut-preserving max-channel scale before per-channel clamp:
            // a saturated overshoot would otherwise hit one channel's ceiling
            // first and skew the hue. Scaling all three by 1/max keeps the
            // colour ratio (the pixel desaturates toward white instead of
            // shifting hue). Negative values from float wobble get clamped
            // to 0; max-scale only fires when at least one channel >1.
            var maxOut = MathF.Max(rOut, MathF.Max(gOut, bOut));
            if (maxOut > 1f)
            {
                var s = 1f / maxOut;
                rOut *= s; gOut *= s; bOut *= s;
            }
            var o = i * 4;
            rgba64[o] = (ushort)(MathF.Max(rOut, 0f) * 65535f);
            rgba64[o + 1] = (ushort)(MathF.Max(gOut, 0f) * 65535f);
            rgba64[o + 2] = (ushort)(MathF.Max(bOut, 0f) * 65535f);
            rgba64[o + 3] = 65535;
        }
    }
}

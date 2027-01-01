using System;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging;

/// <summary>
/// Pure-math producer of <see cref="StretchUniforms"/> + the sky-background
/// white-balance fallback. Lives in <c>TianWen.Lib</c> (no GPU, no UI, no
/// <c>AstroImageDocument</c> dependency) so the Lib-side stacking renderer
/// (<see cref="Stacking.MasterPreviewRenderer"/>) and the
/// <c>TianWen.UI.Abstractions</c> viewer share ONE implementation. The viewer's
/// <c>AstroImageDocument.ComputeStretchUniforms</c> / <c>ComputeSkyBackgroundWB</c>
/// forward here, so it remains the single producer the GLSL + CPU stretch paths
/// agree on.
/// </summary>
public static class StretchSolver
{
    /// <summary>
    /// Computes stretch shader uniforms from stats directly -- no
    /// <c>AstroImageDocument</c> needed. When <paramref name="whiteBalance"/> is
    /// non-null, per-channel stats are scaled by the WB multipliers before
    /// deriving shadows/midtones/rescale, so the shadow clip lands in the same
    /// coordinate space as the post-WB norm in the GLSL stretch loop. Without this
    /// adjustment, channels reduced by WB (e.g. B with wb=0.94) would have their
    /// post-WB norm fall below the un-adjusted shadow and clamp to zero, tinting
    /// the bg toward the boosted channels.
    /// <para>
    /// <paramref name="shaderWhiteBalance"/> is the triple written to
    /// <see cref="StretchUniforms.WhiteBalance"/> (the per-channel shader multiply).
    /// It defaults to <paramref name="whiteBalance"/>, so a single-WB caller is
    /// unchanged. Passing a <i>different</i> value decouples the shader multiply
    /// from the stat scaling: that is how a MANUAL WB slider stays visible even in
    /// a per-channel auto-normalised stretch (the manual portion multiplies but
    /// does not scale the stats, so the curve can't re-absorb it), while the AUTO
    /// calibration keeps scaling the stats to preserve a neutral background.
    /// </para>
    /// <para>
    /// <paramref name="imageUnitReferred"/> is the image's own answer (<c>Image.IsUnitReferred</c>), for an
    /// image that says it is unit-referred whatever its peak (a deblurred one, #2504): such an image is
    /// read at face value, as its histogram is. Without it the peak decides, as it always did.
    /// </para>
    /// </summary>
    public static StretchUniforms ComputeStretchUniforms(
        StretchMode mode,
        StretchParameters parameters,
        ChannelStretchStats[] perChannelStats,
        ChannelStretchStats? lumaStats,
        float imageMaxValue,
        (float R, float G, float B)? whiteBalance = null,
        (float R, float G, float B)? lumaWeights = null,
        (float R, float G, float B)? shaderWhiteBalance = null,
        (float R, float G, float B)? backgroundNeutralization = null,
        double? noiseScale = null,
        bool imageUnitReferred = false)
    {
        // The frame's measured noise times how much an enhance took out of it (ImageMeta.NoiseReduction), so the black point
        // is sized by the data's real depth and not by what a denoiser left: every mode below reads its MAD through this.
        if (noiseScale is { } scale and > 1)
        {
            var k = (float)scale;
            var scaled = new ChannelStretchStats[perChannelStats.Length];
            for (var c = 0; c < scaled.Length; c++)
            {
                scaled[c] = perChannelStats[c] with { Mad = perChannelStats[c].Mad * k };
            }
            perChannelStats = scaled;
            lumaStats = lumaStats is { } l ? l with { Mad = l.Mad * k } : null;
        }

        // Default luma weighting is Rec.709 -- matches the previous hardcoded constants
        // and keeps existing callers (no lumaWeights argument) on the same numerical path.
        var weights = lumaWeights ?? LumaWeighting.Rec709.Weights;

        // The shader multiply defaults to the stat-scaling WB, so single-WB callers are unchanged.
        var shaderWb = shaderWhiteBalance ?? whiteBalance ?? (1f, 1f, 1f);

        // Auto is a UI intent resolved by the producer (StretchModeExtensions.ResolveAuto) and must
        // not reach here; if one ever does, treat it as Linked rather than write mode 4 into a uniform
        // the shader has no branch for. Not the resolution point on purpose: this layer is pure math and
        // knows nothing about whether a calibration is active.
        // Planetary likewise: its producer resolves it from the frame's percentiles (Image.ComputePlanetaryStretchUniforms), which
        // these statistics do not carry.
        if (mode is StretchMode.Auto or StretchMode.Planetary)
        {
            mode = StretchMode.Linked;
        }

        // The Foraxx palette mixes colours that have each been stretched by themselves, so it is Unlinked with a word to the renderer.
        if (mode is StretchMode.Foraxx)
        {
            return ComputeStretchUniforms(StretchMode.Unlinked, parameters, perChannelStats, lumaStats, imageMaxValue, whiteBalance, lumaWeights,
                shaderWhiteBalance, backgroundNeutralization, noiseScale: null, imageUnitReferred) with { IsForaxx = true };
        }

        if (mode is StretchMode.None)
        {
            // Linear display: there is no stretch curve to carry a WB multiply, so the WB is applied
            // directly in the None path of the shader / CPU renderer from this uniform. A neutral shaderWb
            // leaves the previous default-(1,1,1) behaviour identical. This is what lets a manual WB slider
            // (or auto calibration) act on a SER, which opens in linear mode (StretchMode.None).
            return new StretchUniforms(StretchMode.None, 1f, default, default, default, default, default)
            { LumaWeights = weights, WhiteBalance = shaderWb };
        }

        var normFactor = imageUnitReferred || Image.IsUnitScalePeak(imageMaxValue) ? 1f : 1f / imageMaxValue;
        var factor = parameters.Factor;
        var clipping = parameters.ShadowsClipping;
        var wb = whiteBalance ?? (1f, 1f, 1f);
        var bn = backgroundNeutralization ?? (1f, 1f, 1f);

        if (mode is StretchMode.Luma && lumaStats is { } luma)
        {
            // Luma stretch uses the chosen luminance weighting over the neutralised, WB-adjusted channels, so the luma
            // median and MAD are carried through both before the curve is solved (below).

            // Use per-channel pedestals for background subtraction (avoids green cast from RGGB);
            // luma-derived midtone/shadows/rescale live in LumaStretch.
            var chStats = perChannelStats;
            var ped0 = chStats.Length > 0 ? chStats[0].Pedestal : luma.Pedestal;
            var ped1 = chStats.Length > 1 ? chStats[1].Pedestal : ped0;
            var ped2 = chStats.Length > 2 ? chStats[2].Pedestal : ped0;

            // The luma median in the coordinates the PIXEL path computes luminance in: above the weighted per-channel
            // pedestals it subtracts, not above the luminance's own pedestal, which the stats measured it from. The two
            // differ by however far the sky sits above the channels' pedestals, and a curve solved in the other one put its
            // shadow point that far below every sky pixel: an enhanced master whose sky was levelled to 0.0104 above
            // per-channel pedestals of 0, its luminance pedestal 0.0103, rendered as a white field in Luma.
            var lumaMedian = luma.Pedestal + luma.Median - ((weights.R * ped0) + (weights.G * ped1) + (weights.B * ped2));
            // Carried through each channel's OWN neutralisation and balance and then weighted, as the pixel path computes
            // its luminance: never the averaged gains times the averaged balance, a product of averages that is not the
            // average of the products. On the unenhanced Sculptor master (a sky levelled to 0.01056, SPCC 0.424/1/1.407,
            // MinPivot gains 1/1.006/1.007) that put the sky at 0.00514 where its pixels arrive at 0.0045, the black point
            // above every sky pixel, and Luma drew the sky black.
            var (lr, lrd) = Prepared(new ChannelStretchStats(0f, lumaMedian, luma.Mad), bn.R, wb.R);
            var (lg, lgd) = Prepared(new ChannelStretchStats(0f, lumaMedian, luma.Mad), bn.G, wb.G);
            var (lb, lbd) = Prepared(new ChannelStretchStats(0f, lumaMedian, luma.Mad), bn.B, wb.B);
            var (s, m, h, r) = Image.ComputeStretchParameters(
                (weights.R * lr) + (weights.G * lg) + (weights.B * lb), (weights.R * lrd) + (weights.G * lgd) + (weights.B * lbd),
                factor, clipping);

            // Always compute per-channel linked params alongside the luma scalar so that a
            // LumaBlend < 1 caller has the linked branch ready in the shader without a UBO
            // re-upload. Falls back to channel 0 if a stat slot is missing.
            var lch0 = chStats.Length > 0 ? chStats[0] : new ChannelStretchStats(0f, luma.Median, luma.Mad);
            var lch1 = chStats.Length > 1 ? chStats[1] : lch0;
            var lch2 = chStats.Length > 2 ? chStats[2] : lch0;
            var (lm0, ld0) = Prepared(lch0, bn.R, wb.R);
            var (lm1, ld1) = Prepared(lch1, bn.G, wb.G);
            var (lm2, ld2) = Prepared(lch2, bn.B, wb.B);
            var lp0 = Image.ComputeStretchParameters(lm0, ld0, factor, clipping);
            var lp1 = Image.ComputeStretchParameters(lm1, ld1, factor, clipping);
            var lp2 = Image.ComputeStretchParameters(lm2, ld2, factor, clipping);

            return new StretchUniforms(
                Mode: StretchMode.Luma,
                NormFactor: normFactor,
                Pedestal: (ped0, ped1, ped2),
                Shadows: ((float)lp0.Shadows, (float)lp1.Shadows, (float)lp2.Shadows),
                Midtones: ((float)lp0.Midtones, (float)lp1.Midtones, (float)lp2.Midtones),
                Highlights: ((float)lp0.Highlights, (float)lp1.Highlights, (float)lp2.Highlights),
                Rescale: ((float)lp0.Rescale, (float)lp1.Rescale, (float)lp2.Rescale))
            {
                WhiteBalance = shaderWb,
                LumaWeights = weights,
                BackgroundNeutralization = bn,
                LumaStretch = ((float)s, (float)m, (float)r),
            };
        }

        // Linked or unlinked
        var stats = perChannelStats;
        var ch0 = stats.Length > 0 ? stats[0] : default;
        var ch1 = stats.Length > 1 ? stats[1] : ch0;
        var ch2 = stats.Length > 2 ? stats[2] : ch0;

        // Every transform the shader applies BEFORE the curve, applied to the stats that POSITION
        // that curve. See Prepared: the WB half was always here, the neutralisation half was not.
        var (m0, d0) = Prepared(ch0, bn.R, wb.R);
        var (m1, d1) = Prepared(ch1, bn.G, wb.G);
        var (m2, d2) = Prepared(ch2, bn.B, wb.B);

        if (mode is StretchMode.Linked)
        {
            // ONE curve, derived from the mean of the per-channel WB-applied stats and applied
            // IDENTICALLY to all three channels. This is PixInsight's linked STF (and Siril's linked
            // autostretch): the reference implementation averages the per-channel medians and MADs,
            // computes a single (shadows, midtones, highlights), and shares it across R/G/B.
            //
            // Sharing the CURVE is the whole point, and replicating the STATS is not the same thing.
            // The previous form did the latter -- ch1 = ch2 = ch0, then each channel's copy scaled by
            // its OWN white-balance multiplier -- which yields three DIFFERENT curves whose anchors
            // move in lockstep with the very multipliers they are supposed to reveal. Channel c's
            // curve was fitted so that median0 * wb_c lands on the stretch target while its data
            // arrives as median_c * wb_c, so the rendered ratio came out as median_c / median0 with
            // wb_c divided out exactly. A white balance therefore had NO effect on a linked render:
            // three wildly different SPCC triples rendered to within noise of each other, which is
            // what made a correct photometric calibration look like a no-op.
            //
            // Unlinked keeps that absorbing behaviour on purpose: a per-channel auto-normalised
            // curve neutralises the background, which is exactly what an unlinked STF is FOR (see
            // the shaderWhiteBalance note above -- the AUTO calibration is meant to be re-absorbed
            // there, and only the MANUAL multiply survives). Linked is the mode that must preserve
            // colour, so the two now differ in BEHAVIOUR and not merely in which stats they copy.
            //
            // The WB still scales the stats that POSITION the shared curve, because the shader
            // multiplies before the curve and the shadow clip has to land in that same post-WB
            // space. It cannot cancel any more: one common anchor against three differently
            // multiplied channels leaves the ratios between them intact.
            // With a background neutralisation in play these three medians are EQUAL by construction
            // (that is what the gains solve for), so the shared anchor lands exactly on the common
            // background instead of straddling three that the WB has pulled apart. Without one they
            // are the WB-scaled medians, as before.
            var jointMedian = stats.Length >= 3 ? (m0 + m1 + m2) / 3f : m0;
            var jointMad = stats.Length >= 3 ? (d0 + d1 + d2) / 3f : d0;

            var pl = Image.ComputeStretchParameters(jointMedian, jointMad, factor, clipping);
            var shadows = (float)pl.Shadows;
            var midtones = (float)pl.Midtones;
            var highlights = (float)pl.Highlights;
            var rescale = (float)pl.Rescale;

            return new StretchUniforms(
                Mode: mode,
                NormFactor: normFactor,
                // Pedestal stays per-slot, but every slot holds the same number: it is derived from
                // the image-wide MinValue (see Image.GetPedestralMedianAndMADScaledToUnit), not per
                // channel. Were it ever to become genuinely per-channel it would have to be averaged
                // here too -- a per-channel additive offset ahead of a shared curve IS a background
                // neutralisation, and would quietly undo part of what this mode exists to preserve.
                Pedestal: (ch0.Pedestal, ch1.Pedestal, ch2.Pedestal),
                Shadows: (shadows, shadows, shadows),
                Midtones: (midtones, midtones, midtones),
                Highlights: (highlights, highlights, highlights),
                Rescale: (rescale, rescale, rescale))
            { WhiteBalance = shaderWb, LumaWeights = weights, BackgroundNeutralization = bn };
        }

        // Unlinked: each channel auto-normalises against its own stats. WB scales each channel's
        // value range linearly (post-WB_median = wb * pre-WB_median, post-WB_mad = wb * pre-WB_mad),
        // so the stretch params come from the scaled stats and the shadow clip stays consistent with
        // the post-WB norm the shader sees.
        var p0 = Image.ComputeStretchParameters(m0, d0, factor, clipping);
        var p1 = Image.ComputeStretchParameters(m1, d1, factor, clipping);
        var p2 = Image.ComputeStretchParameters(m2, d2, factor, clipping);

        return new StretchUniforms(
            Mode: mode,
            NormFactor: normFactor,
            Pedestal: (ch0.Pedestal, ch1.Pedestal, ch2.Pedestal),
            Shadows: ((float)p0.Shadows, (float)p1.Shadows, (float)p2.Shadows),
            Midtones: ((float)p0.Midtones, (float)p1.Midtones, (float)p2.Midtones),
            Highlights: ((float)p0.Highlights, (float)p1.Highlights, (float)p2.Highlights),
            Rescale: ((float)p0.Rescale, (float)p1.Rescale, (float)p2.Rescale))
        { WhiteBalance = shaderWb, LumaWeights = weights, BackgroundNeutralization = bn };
    }

    /// <summary>
    /// One channel's stats carried through every transform the shader applies BEFORE the curve those
    /// stats position: background neutralisation, then white balance. (The pedestal is already out --
    /// <see cref="ChannelStretchStats.Median"/> is pedestal-subtracted.)
    /// </summary>
    /// <remarks>
    /// <para>The WB half was always here. The NEUTRALISATION half was not, and its absence is not a
    /// rounding matter on a deep master: the gains are an AFFINE map anchored at white
    /// (<c>out = v*g + (1-g)</c>, see <see cref="BackgroundNeutralization"/>), so the <c>(1-g)</c> term
    /// is an ABSOLUTE offset that does not shrink as the signal does. On a sky at 0.0037 with a MAD of
    /// 9.4e-5, gains of 0.06 percent moved the background by 8.7 MADs.</para>
    /// <para>So each channel's curve was anchored where its data no longer arrived: measured
    /// 0/182/17 on the Sag Triplet HOO composite where a neutral render is 25/25/25 -- R below its
    /// clip and black, G far above its clip and blown. The gains themselves were correct all along;
    /// nothing downstream had been told about them.</para>
    /// </remarks>
    private static (float Median, float Mad) Prepared(in ChannelStretchStats s, float bn, float wb)
        => ((s.Median * bn + (1f - bn)) * wb, s.Mad * bn * wb);

    /// <summary>
    /// Derives an (R, G, B) white-balance triple from the median colour of the
    /// darkest 10% of star-masked sky pixels in a 3-channel image. The
    /// "sky should be grey" assumption: divide G by R and G by B, clamp the
    /// ratios to [0.5, 2], and return them as the multipliers that, applied
    /// to the channels, neutralise the sky cast.
    /// <para>Pure function -- safe to call from headless pipelines (the
    /// stacking E2E uses it as a fallback when SPCC can't run because no
    /// plate-solve / sensor throughput is available). Returns <c>null</c>
    /// when too few clean samples remain after the star-mask exclusion
    /// (&lt; 100) or green collapses to ~0.</para>
    /// </summary>
    public static (float R, float G, float B)? ComputeSkyBackgroundWB(Image image, BitMatrix starMask)
    {
        var (_, width, height) = image.Shape;
        var x0 = width / 20; var x1 = width - x0;   // skip 5% border
        var y0 = height / 20; var y1 = height - y0;
        var maxSamples = width * height / 16;
        var sr = new float[maxSamples]; var sg = new float[maxSamples]; var sb = new float[maxSamples];
        var yBuf = new float[maxSamples];
        var n = 0;

        for (var y = y0; y < y1 && n < maxSamples; y += 4)
            for (var x = x0; x < x1 && n < maxSamples; x += 4)
            {
                if (starMask[y, x]) continue;
                var r = image[0, y, x]; var g = image[1, y, x]; var b = image[2, y, x];
                if (float.IsNaN(r) || float.IsNaN(g) || float.IsNaN(b)) continue;
                yBuf[n] = LumaWeighting.Rec709.ToLuma(r, g, b);
                sr[n] = r; sg[n] = g; sb[n] = b;
                n++;
            }

        if (n < 100) return null;

        // Sort by luminance to find darkest 10% pixel indices
        var idx = new int[n]; for (var i = 0; i < n; i++) idx[i] = i;
        Array.Sort(yBuf, idx, 0, n);
        var k = Math.Max(n / 10, 10);

        // Collect RGB values of darkest k pixels and median-filter
        var darkR = new float[k]; var darkG = new float[k]; var darkB = new float[k];
        for (var i = 0; i < k; i++) { darkR[i] = sr[idx[i]]; darkG[i] = sg[idx[i]]; darkB[i] = sb[idx[i]]; }
        // sorted[k / 2] by selection: bit-identical to the sort this replaced, and these buffers
        // are built here and read only for the median.
        var medR = StatisticsHelper.NthSmallest(darkR, k / 2);
        var medG = StatisticsHelper.NthSmallest(darkG, k / 2);
        var medB = StatisticsHelper.NthSmallest(darkB, k / 2);
        if (medG <= 1e-7f) return null;

        return (Math.Clamp(medG / medR, 0.5f, 2f), 1f, Math.Clamp(medG / medB, 0.5f, 2f));
    }

    /// <summary>
    /// Composes a manual WB triple on top of an auto colour-calibration WB by component-wise
    /// multiply. A neutral (1,1,1) or null <paramref name="manual"/> returns <paramref name="auto"/>
    /// verbatim (so the auto-only numeric path is bit-identical); a null <paramref name="auto"/>
    /// with a non-neutral manual returns the manual triple alone. Pure -- shared by the viewer
    /// document, the live-frame preview, and any in-pipeline render that layers manual over auto WB.
    /// </summary>
    public static (float R, float G, float B)? ComposeWhiteBalance(
        (float R, float G, float B)? auto, (float R, float G, float B)? manual)
    {
        if (manual is not { } m || (m.R == 1f && m.G == 1f && m.B == 1f))
        {
            return auto;
        }
        var a = auto ?? (R: 1f, G: 1f, B: 1f);
        return (a.R * m.R, a.G * m.G, a.B * m.B);
    }

    /// <summary>
    /// The inverse of <see cref="ComposeWhiteBalance"/>: the MANUAL triple that, composed over
    /// <paramref name="auto"/>, produces <paramref name="effective"/>.
    ///
    /// <para>Exists because the white-balance sliders display and edit the EFFECTIVE multiplier --
    /// what the shader actually multiplies by, and the only number worth showing -- while the
    /// pipeline has to keep the auto and manual halves separate underneath, since only the auto half
    /// scales the stretch stats. Dropping a slider handle is therefore a statement about the
    /// effective value that has to be turned back into a manual factor.</para>
    ///
    /// <para>Lives here, beside the forward direction, so the two cannot disagree about composition
    /// order -- and so the arithmetic is unit-testable without a renderer, which a private helper on
    /// the widget was not. A zero or negative auto component (never produced by a calibration, but
    /// cheap to be safe about) passes the target through rather than dividing.</para>
    /// </summary>
    public static (float R, float G, float B) DecomposeWhiteBalance(
        (float R, float G, float B) auto, (float R, float G, float B) effective)
        => (auto.R > 0f ? effective.R / auto.R : effective.R,
            auto.G > 0f ? effective.G / auto.G : effective.G,
            auto.B > 0f ? effective.B / auto.B : effective.B);

    /// <summary>
    /// Resolves a <see cref="LumaWeighting"/> profile to the concrete (R,G,B) triple stored in
    /// <see cref="StretchUniforms.LumaWeights"/>. For <see cref="LumaWeighting.SensorMatched"/>
    /// queries <see cref="FilterCurveDatabase"/> for the sensor's broadband response (keyed on
    /// <paramref name="meta"/>); falls back to Rec.709 if the database is not loaded or the sensor
    /// name cannot be matched. Pure -- the viewer document forwards to this.
    /// </summary>
    public static (float R, float G, float B) ResolveLumaWeights(LumaWeighting weighting, ImageMeta meta)
    {
        if (weighting is LumaWeighting.SensorMatched
            && FilterCurveDatabase.TryComputeSensorLumaWeights(meta, out var sensorW))
        {
            return sensorW;
        }
        return weighting.Weights;
    }

    /// <summary>
    /// How close three channel medians must sit, as a fraction of the smallest, for the frame's
    /// backgrounds to count as ALREADY LEVEL: 0.15 percent, measured rather than chosen. The enhanced
    /// 10P drizzle master that prompted the rule had its medians within 0.15 percent of each other and
    /// an Astro Pixel Processor HOO composite sits at 0.1 percent; an uncalibrated OSC sky is percents
    /// apart, which is what an SPCC triple of 1.44 / 1.00 / 1.23 describes.
    /// </summary>
    public const float ChannelAgreementTolerance = 0.0015f;

    /// <summary>
    /// Whether a frame's per-channel backgrounds are already level, so nothing downstream should
    /// neutralise them a second time. The fourth input to <see cref="StretchModeExtensions.ResolveAuto"/>,
    /// and the one that used to have a single home.
    /// </summary>
    /// <remarks>
    /// <para><b>Measured, never declared</b>, from the per-channel medians the stretch already has in
    /// hand; a provenance flag could only ever be right about our own enhance output, while the frames
    /// that most need the answer were flattened in another tool. It lived on the viewer's document
    /// alone, so the headless render resolved its stretch mode from three inputs where the viewer used
    /// four, and a levelled colour master with no calibration to show rendered Linked on screen and
    /// Unlinked from the command line. Here, beside <see cref="CollectPerChannelStats"/>, both read it.</para>
    /// <para>Fewer than three entries, or a non-positive median (an empty or fully clipped plane),
    /// is not the regime the question is about and answers false rather than dividing.</para>
    /// </remarks>
    public static bool ChannelsAgree(ReadOnlySpan<ChannelStretchStats> stats)
    {
        if (stats.Length < 3)
        {
            return false;
        }

        float min = float.MaxValue, max = float.MinValue;
        for (var c = 0; c < 3; c++)
        {
            var m = stats[c].Median;
            if (m < min) { min = m; }
            if (m > max) { max = m; }
        }

        return min > 0f && max / min - 1f <= ChannelAgreementTolerance;
    }

    /// <summary>
    /// Collects the per-channel (pedestal, median, MAD) stretch stats for <paramref name="channelCount"/>
    /// channels of <paramref name="image"/> via <see cref="Image.GetPedestralMedianAndMADScaledToUnit"/>.
    /// The plain stat-scan loop shared by the viewer document and the in-pipeline preview renderer
    /// (each then layers its own WB / bg-neut adjustment on top).
    /// </summary>
    /// <remarks>
    /// <b>A Bayer mosaic is three colours in one plane, and comes back as three entries</b> -- R, G, B,
    /// each taken over its own photosites on the mosaic in place (<see cref="CfaChannel"/>), whatever
    /// <paramref name="channelCount"/> says. One entry for the whole mosaic, broadcast three ways by
    /// <see cref="ComputeStretchUniforms"/>, is what made Linked and Unlinked solve the SAME curve on
    /// every OSC sub and left background neutralisation nothing to neutralise: the shader debayers
    /// before the curve, so the curve has to be positioned by the colour it will meet.
    /// </remarks>
    /// <param name="pixelStride">Subsample every Nth row and column. The live preview uses it to bound
    /// the scan on a full-frame sensor; a CFA walk doubles an odd stride to stay on its phase, so the
    /// three colours together still visit what one full-frame scan at this stride would.</param>
    public static ChannelStretchStats[] CollectPerChannelStats(Image image, int channelCount, int pixelStride = 1)
        => StatsWithout(image.CanvasToLeaveOut(pixelStride), image, channelCount, pixelStride);

    /// <summary>
    /// <see cref="CollectPerChannelStats"/> for a frame off a camera, as a live view shows it. It lies on no canvas (<see cref="Image.AbsentPixels"/>): its zeros are what the sensor read, they
    /// count, and how many of them join would change from one frame to the next.
    /// </summary>
    public static ChannelStretchStats[] CollectFrameStats(Image frame, int channelCount, int pixelStride = 1)
        => StatsWithout(canvas: null, frame, channelCount, pixelStride);

    private static ChannelStretchStats[] StatsWithout(BitMatrix? canvas, Image image, int channelCount, int pixelStride)
    {
        if (image.IsCfaMosaic)
        {
            return
            [
                CfaStats(image, CfaChannel.Red, pixelStride),
                CfaStats(image, CfaChannel.Green, pixelStride),
                CfaStats(image, CfaChannel.Blue, pixelStride),
            ];
        }

        var perChannelStats = new ChannelStretchStats[channelCount];
        for (var c = 0; c < channelCount; c++)
        {
            var (ped, med, mad) = image.PedestralMedianAndMadWithout(canvas, c, pixelStride);
            perChannelStats[c] = new ChannelStretchStats(ped, med, mad);
        }
        return perChannelStats;
    }

    private static ChannelStretchStats CfaStats(Image mosaic, CfaChannel cfa, int pixelStride)
    {
        var (ped, med, mad) = mosaic.GetPedestralMedianAndMADScaledToUnit(0, pixelStride, cfa);
        return new ChannelStretchStats(ped, med, mad);
    }

    /// <summary>
    /// The per-channel HISTOGRAMS a display draws -- the panel's table and the histogram overlay --
    /// with the same channel rule <see cref="CollectPerChannelStats"/> uses: three for a Bayer mosaic,
    /// one per plane otherwise.
    /// </summary>
    /// <remarks>
    /// <para>Beside the stats collector rather than inside it, because the two want DIFFERENT
    /// histograms and conflating them would be a silent numeric bug: the stats are taken with the
    /// pedestal removed (the shader subtracts it before the curve, so the median that positions the
    /// curve must be in that same space) while what a viewer draws is the frame's own levels. Same
    /// channel rule, two passes, one place each.</para>
    /// <para>This is the ONLY place that decides what a display's "channels" are, so
    /// <see cref="AstroImageDocument"/> and the live preview cannot drift into disagreeing about
    /// whether a mosaic has one or three.</para>
    /// </remarks>
    public static ImageHistogram[] CollectChannelHistograms(Image image, int pixelStride = 1)
        => HistogramsWithout(image.CanvasToLeaveOut(pixelStride), image, pixelStride);

    /// <summary><see cref="CollectChannelHistograms"/> for a frame off a camera, whose zeros count (<see cref="CollectFrameStats"/>).</summary>
    public static ImageHistogram[] CollectFrameHistograms(Image frame, int pixelStride = 1) => HistogramsWithout(canvas: null, frame, pixelStride);

    private static ImageHistogram[] HistogramsWithout(BitMatrix? canvas, Image image, int pixelStride)
    {
        if (image.IsCfaMosaic)
        {
            return
            [
                image.Statistics(0, pixelStride: pixelStride, cfa: CfaChannel.Red),
                image.Statistics(0, pixelStride: pixelStride, cfa: CfaChannel.Green),
                image.Statistics(0, pixelStride: pixelStride, cfa: CfaChannel.Blue),
            ];
        }

        var histograms = new ImageHistogram[image.ChannelCount];
        for (var c = 0; c < histograms.Length; c++)
        {
            histograms[c] = image.StatisticsWithout(canvas, c, pixelStride: pixelStride);
        }
        return histograms;
    }

    /// <summary>
    /// <see cref="CollectPerChannelStats"/> and <see cref="CollectChannelHistograms"/> at once, entry for
    /// entry and bit for bit, from ONE walk per channel (<see cref="Image.GetStats"/>) where the two took two.
    /// Same channel rule: three entries for a Bayer mosaic, one per plane otherwise.
    /// </summary>
    /// <remarks>
    /// <para>What a document open wants, since it takes both. The two collectors stay for the callers that
    /// want one of them.</para>
    /// <para>The channels are walked in PARALLEL, which changes no bit: each has its own bins and its own
    /// running sum, so nothing one computes depends on when another ran, and the order within a channel,
    /// which the ordered sum does depend on, is the walk's own.</para>
    /// </remarks>
    public static (ChannelStretchStats[] Stretch, ImageHistogram[] Histograms) CollectStats(Image image, int pixelStride = 1)
    {
        var mosaic = image.IsCfaMosaic;
        var count = mosaic ? CfaColours.Length : image.ChannelCount;
        var stretch = new ChannelStretchStats[count];
        var histograms = new ImageHistogram[count];
        var canvas = mosaic ? null : image.CanvasToLeaveOut(pixelStride);
        ParallelFor.Run(count, i =>
        {
            var (histogram, stats) = mosaic
                ? image.GetStats(0, pixelStride, CfaColours[i])
                : image.GetStatsWithout(canvas, i, pixelStride);
            histograms[i] = histogram;
            stretch[i] = stats;
        });
        return (stretch, histograms);
    }

    // The order CollectPerChannelStats and CollectChannelHistograms give a mosaic's three entries in.
    private static readonly CfaChannel[] CfaColours = [CfaChannel.Red, CfaChannel.Green, CfaChannel.Blue];
}

using System;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using TianWen.Lib;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Degradation;
using TianWen.Lib.Stat;

namespace TianWen.AI.Imaging.Onnx;

/// <summary>
/// Chunked inference for the in-house Noise2Noise denoiser: linear <c>[0, 1]</c> in, linear out, and
/// the same MTF round-trip as <see cref="ChunkedNafnetRunner"/> in between. Shares its tiling helpers
/// (<see cref="ChunkedInference"/>) and its border convention, and differs in the two ways that made
/// reusing it impossible: the conditioning plane and the fixed tile.
/// </summary>
/// <remarks>
/// <para><b>The MTF round-trip is the exporter's, and it is the one preprocessing step there is.</b>
/// <c>DatasetTileExporter</c> stores every training tile after
/// <see cref="ChunkedNafnetRunner.ApplyInputStretch"/> (one whole-frame, per-channel stretch to a
/// median of 0.25; the trainer reads the bytes as stored), so that same call on the whole input,
/// before chunking, is what puts a frame in the domain the net was trained in, and
/// <see cref="Image.MtfUnstretch"/> with the parameters it returned brings the answer back to the
/// input's units before the blend. Until 2026-09-02 this runner fed a linear frame verbatim on the
/// belief that the net had "trained on linear tiles", which put a real master about 100x below the
/// level and the sigma of every tile it had seen. Measured on the 163-sub Bubble master
/// (<c>N2nSeamProbe</c>, one process, same file): the verbatim path removed 10 / 9 / 17 percent of
/// the noise (R/G/B), cut EVERY star's peak by about 30 percent whatever its brightness (amplitude
/// kept 0.70, flat from SNR 8 to 100+), and the level prior dragged each chunk by a median 0.074 in
/// linear units on a sky of 0.0019, some 740 input MADs that <see cref="RestoreLevel"/> then put
/// back (the reason the PR #184 seams were as large as they were). Through the exporter's stretch the
/// same weights remove 13 / 23 / 36 percent, keep 0.73 of a faint star's amplitude rising to 0.93 at
/// the bright end, move no background pixel by more than 10 MAD, and the per-chunk drag falls to
/// 0.0029 on a level of 0.25. That is hypothesis H0 of <c>docs/plans/denoiser-training.md</c>,
/// confirmed; the per-SNR table is in its run log.</para>
///
/// <para>The auto-detect inside <c>ApplyInputStretch</c> is part of the contract, not a convenience:
/// a frame whose median already sits above 0.125 is fed as it is, exactly as the exporter would have
/// stored it, so a pre-stretched input takes the same path in training and here, and a frame this
/// runner has stretched itself is not stretched twice.</para>
///
/// <para><b>The conditioning is per tile, in one of two kinds the graph's inputs decide.</b> A
/// SCALAR graph (image + <c>strength</c>) takes a fourth plane holding the tile's own measured
/// background sigma and computes it itself from the tile it is handed, so this runner never
/// touches it -- deliberately: a host-computed sigma invites computing it once for the whole image,
/// which still runs, still looks like a denoiser, and feeds the model a number it never saw.</para>
///
/// <para>A PLANE graph (image + <c>plane</c>, E16's per-pixel conditioning, <c>n2n_export.py</c>'s
/// <c>mapped</c> shape) takes the noise the input carries PER PIXEL, and that plane is the host's to
/// compute, because it rests on a whole-frame estimate. It is computed exactly as the eval's planes
/// were (<c>DatasetNoisePlaneExporter</c>): one calibration per channel for the whole frame
/// (<see cref="StretchedNoise.EstimateCalibration"/> on the linear input, with the stretch this runner
/// applies, the identity where the auto-detect skips it), then for EACH chunk, on the very stretched
/// and padded tile the net is fed, <see cref="StretchedNoise.Plane"/> at the frame's own depth
/// (<see cref="MasterPlaneDepth"/>). The tile is part of the plane's definition (its two low-passes see
/// the tile's edges), which is why the plane is made per chunk rather than cut from a whole-frame
/// one.</para>
///
/// <para><b>Fixed 256 px tiles, read off the graph.</b> This UNet has two pooling levels and needs
/// spatial dims divisible by 4, not NAFNet's 16 -- but the binding constraint is stricter than
/// either: the graph declares <c>[N, 3, 256, 256]</c> because the sigma estimator's support region
/// IS the tile (see <see cref="OnnxIoNames.ImageInputTileSize"/>). Every chunk is therefore padded
/// up to exactly the declared size, never to a multiple.</para>
///
/// <para><b>The user-facing strength is the blend, not the graph's <c>strength</c> input.</b>
/// Measured over four held-out sessions, lying to the model about sigma is the worse of the two
/// dials on three independent counts: it saturates well before "barely touch it" (at a 6.7x
/// understatement three of four observers still sat below the noise level the blend reaches at
/// a = 0.1), its reachable range varies by 4x between observers so one knob position means
/// different things on different data, and fabricated point sources RISE by 2.6x to 6.3x toward
/// its gentle end -- told its input is clean, the model reads noise as signal and sharpens it.
/// The blend is a convex combination of two images that already exist, so it is exactly monotone,
/// spans the full range to "untouched" by construction, and cannot invent. The scalar graph's
/// input is pinned to 1.0 here and kept only because removing it would mean re-exporting; a plane
/// graph has no such input, and its plane is never scaled.</para>
/// </remarks>
internal static class N2nLinearRunner
{
    /// <summary>
    /// The depth a plane graph's plane is computed at: the frame's OWN noise. The calibration is estimated from
    /// the frame itself, which makes one unit of depth that frame's noise (a master's, as the eval's master planes
    /// were made; training drew its planes at the injected depth plus the master's, on the same scale).
    /// </summary>
    internal const double MasterPlaneDepth = 1.0;

    /// <summary>
    /// The most the denoiser may move a pixel, in units of the noise that pixel carries (its frame's own calibration at
    /// the pixel's input level, <see cref="LinearDegradation.NoiseCalibration.SigmaAt"/> at <see cref="MasterPlaneDepth"/>),
    /// either way (#1708).
    /// </summary>
    /// <remarks>
    /// <para><b>Why a bound at all.</b> The net works in the MTF-stretched domain, and near the top of it the inverse
    /// stretch is steep: a pixel at 0.998 stretched comes back with its stretched error multiplied by 50 to 160, and an
    /// output of 1 or more comes back as the ceiling. A core's remains on a starless plate sit exactly there. Measured on
    /// held-out starless plates (2026-12-05, <c>N2nBrightPixelProbe</c>): on eta Car 2026-02-20 the net lifted 0.998 to
    /// 1.0005 and a pixel of 0.132 came back as 1.0, 9,812 times its own noise; on V1045 Ori 96 channel-pixels rose by more
    /// than 0.1.</para>
    /// <para><b>Why 32.</b> A denoiser that removes noise moves a pixel by about the noise it carries: on those plates and
    /// the Tarantula's 99.9 percent of moves are under 6 times it. Above 32 times, no pixel under 0.5 stretched moved on
    /// StarXTerminator's plates of eta Car, V1045 Ori or the Tarantula at one view; every such move sat in the top tenth of
    /// the stretched range, plus one frame corner on the Horsehead. (At four views a few fall outside it on those plates
    /// too: on the Lagoon's 1 under 0.5 and 4 at 0.87 to 0.90, on V1045 Ori's 1 at 0.65.) The bound binds on 1 to 5 pixels
    /// in 100,000 there and leaves the sky alone.</para>
    /// <para><b>Where coverage is thin the frame's noise is not the pixel's</b> (#2652). On the TianWen star remover's eta
    /// Car plates 46 to 54 channel-pixels under 0.5 stretched moved over 32 times the frame's noise, all raised, 1 to 4 px
    /// from the canvas ring, where the master's coverage is 1 or 3 frames of 54: their own noise is 7.3 or 4.2 times the
    /// frame's there. Measured against the frame's noise scaled by <see cref="CoverageNoiseScales"/>, none is over 32 (R9c's
    /// plate: 54 to 0; over 8, 17,194 to 26). So where a coverage plane is handed in, the bound takes it.</para>
    /// <para><b>The top of the stretch is two things</b> (#2652, docs/plans/denoiser-training.md, "Bright pixels on a
    /// starless plate are thrown to the ceiling"): the net's own move at a compact core, told its surroundings' noise by
    /// the low-passed plane, and the level restore (<see cref="N2nLevelRestore"/>), which as a stretched constant made
    /// four fifths of the moves over 32 on twelve starless plates; as one linear pedestal, the default since 2026-12-07,
    /// it makes almost none (7,309 to 1,576, against 1,565 with no restore), so what the bound still holds is the net's.</para>
    /// </remarks>
    internal const double MaxMoveInSigmas = 32.0;

    /// <summary>
    /// Which quantile of a coverage plane's covered pixels is taken as the depth the frame's own noise was measured at
    /// (#2652): the calibration answers with the quietest quarter of the frame's blocks
    /// (<see cref="StretchedNoise.EstimateQuantile"/>), and the quietest blocks are the best covered, so the reference is
    /// the coverage the best-covered quarter of the pixels reaches.
    /// </summary>
    internal const double CoverageReferenceQuantile = 1.0 - StretchedNoise.EstimateQuantile;

    /// <summary>
    /// How <see cref="Run"/> puts each chunk's level back when a caller does not say: one linear pedestal, adopted at the
    /// owner's word ("Adopt it", 2026-12-07) after E18a; the remarks on <see cref="RestoreLevel"/> say why.
    /// </summary>
    internal const N2nLevelRestore DefaultLevelRestore = N2nLevelRestore.Pedestal;

    /// <summary>
    /// How much noisier each pixel is than the frame's calibration says, from the master's coverage plane (#2652):
    /// <c>sqrt(reference / coverage)</c>, the reference being <see cref="CoverageReferenceQuantile"/> of the covered pixels'
    /// coverage, and never under 1. A stack's noise falls as the square root of the frames (or the drizzle weight) a pixel
    /// holds, and the frame's calibration was read where coverage is full, so a corner two frames of 57 reached carries
    /// about 5.3 times the noise the calibration states there, and the bound loosens by that much. Where coverage is at
    /// or above the reference the scale is 1, so the bound is the frame's own as it was: a drizzle weight's pixel-to-pixel
    /// spread never tightens it. A pixel with no finite coverage above zero (the canvas ring, whose output is the input's)
    /// keeps the frame's own noise.
    /// </summary>
    /// <param name="coverage">The coverage plane on the frame's own grid: one channel (a frame count, the stacker's
    /// <c>CoveragePlane</c>) shared by every channel, or one per channel (a drizzle's per-channel weights).</param>
    /// <param name="channels">The frame's channel count.</param>
    /// <param name="width">The frame's width.</param>
    /// <param name="height">The frame's height.</param>
    /// <returns>One scale plane per frame channel, row-major; channels sharing one coverage channel share one array.</returns>
    /// <exception cref="ArgumentException">The plane is not on the frame's grid, or has neither one channel nor the
    /// frame's count.</exception>
    internal static float[][] CoverageNoiseScales(Image coverage, int channels, int width, int height)
    {
        var (coverageChannels, coverageWidth, coverageHeight) = coverage.Shape;
        if (coverageWidth != width || coverageHeight != height)
        {
            throw new ArgumentException(
                $"the coverage plane is {coverageWidth}x{coverageHeight} and the frame {width}x{height}: crop the coverage as the master was cropped",
                nameof(coverage));
        }
        if (coverageChannels != 1 && coverageChannels != channels)
        {
            throw new ArgumentException(
                $"the coverage plane has {coverageChannels} channels and the frame {channels}: it takes one shared plane or one per channel",
                nameof(coverage));
        }

        var perCoverageChannel = new float[coverageChannels][];
        for (var c = 0; c < coverageChannels; c++)
        {
            var plane = coverage.GetChannelSpan(c);
            // The covered values stand in the answer's own array while their reference is picked, for every entry of it is
            // written anew below. A plane of the shared pool would stay there afterwards, 512 MB for a mosaic's.
            var scales = new float[plane.Length];
            var count = 0;
            foreach (var v in plane)
            {
                if (float.IsFinite(v) && v > 0f)
                {
                    scales[count++] = v;
                }
            }
            if (count == 0)
            {
                Array.Fill(scales, 1f);
            }
            else
            {
                var reference = StatisticsHelper.PercentileFast(scales.AsSpan(0, count), CoverageReferenceQuantile);
                for (var i = 0; i < plane.Length; i++)
                {
                    var v = plane[i];
                    scales[i] = float.IsFinite(v) && v > 0f && v < reference ? MathF.Sqrt(reference / v) : 1f;
                }
            }
            perCoverageChannel[c] = scales;
        }

        var result = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            result[c] = perCoverageChannel[coverageChannels == 1 ? 0 : c];
        }
        return result;
    }

    /// <summary>
    /// <paramref name="denoised"/> held within <see cref="MaxMoveInSigmas"/> times each pixel's own noise of
    /// <paramref name="source"/> (<see cref="MaxMoveInSigmas"/>), in place, in the frame's linear units. Returns how many
    /// pixels it moved. A non-finite source or output is left as it is.
    /// </summary>
    /// <param name="noiseScale">Empty, or per pixel how much noisier the pixel is than <paramref name="calibration"/> says
    /// (<see cref="CoverageNoiseScales"/>, #2652), the bound scaled by it; a non-finite or non-positive entry counts as 1.</param>
    internal static int BoundToNoise(ReadOnlySpan<float> source, Span<float> denoised, in LinearDegradation.NoiseCalibration calibration, double maxMoveInSigmas = MaxMoveInSigmas, ReadOnlySpan<float> noiseScale = default)
    {
        if (!noiseScale.IsEmpty && noiseScale.Length != denoised.Length)
        {
            throw new ArgumentException($"the noise scale holds {noiseScale.Length} pixels and the plane {denoised.Length}", nameof(noiseScale));
        }
        var bound = 0;
        for (var i = 0; i < denoised.Length; i++)
        {
            var s = source[i];
            var d = denoised[i];
            if (!float.IsFinite(s) || !float.IsFinite(d))
            {
                continue;
            }
            var scale = noiseScale.IsEmpty || !(noiseScale[i] > 0f) || !float.IsFinite(noiseScale[i]) ? 1.0 : noiseScale[i];
            var limit = (float)(maxMoveInSigmas * scale * calibration.SigmaAt(s, MasterPlaneDepth));
            if (!(limit > 0f))
            {
                // No noise to measure a move against: leave the pixel, never pin it to its source.
                continue;
            }
            if (d > s + limit)
            {
                denoised[i] = s + limit;
                bound++;
            }
            else if (d < s - limit)
            {
                denoised[i] = s - limit;
                bound++;
            }
        }
        return bound;
    }

    /// <summary>
    /// A frame's per-channel stretch and noise calibration for a plane graph: the stretch this runner applied (the
    /// identity, a midtones balance of 0.5 from zero, where the auto-detect fed the frame as it came) and one
    /// calibration per channel estimated from the linear frame through that stretch, the covered pixels only.
    /// </summary>
    internal static (StretchedNoise.ChannelStretch[] Stretches, LinearDegradation.NoiseCalibration[] Calibrations) FrameNoise(
        Image input, bool stretchApplied, float[]? origMin, double[]? balances, BitMatrix? absent)
    {
        if (!TryFrameNoise(input, stretchApplied, origMin, balances, absent, out var stretches, out var calibrations))
        {
            throw new NotSupportedException(
                $"N2nLinearRunner: the frame has no {StretchedNoise.EstimateBlockPx} px block free of the canvas ring and NaN, " +
                "so its noise cannot be estimated and a plane-conditioned model has nothing to be told.");
        }
        return (stretches, calibrations);
    }

    /// <summary><see cref="FrameNoise"/> for a caller that can run without it: false when the frame has no block to
    /// estimate its noise from.</summary>
    internal static bool TryFrameNoise(
        Image input, bool stretchApplied, float[]? origMin, double[]? balances, BitMatrix? absent,
        out StretchedNoise.ChannelStretch[] stretches, [NotNullWhen(true)] out LinearDegradation.NoiseCalibration[]? calibrations)
    {
        var channels = input.ChannelCount;
        stretches = new StretchedNoise.ChannelStretch[channels];
        for (var c = 0; c < channels; c++)
        {
            stretches[c] = stretchApplied && origMin is { } min && balances is { } balance
                ? new StretchedNoise.ChannelStretch(balance[c], min[c])
                : new StretchedNoise.ChannelStretch(0.5, 0.0);
        }
        return StretchedNoise.TryEstimateCalibration(input, stretches, absent, out calibrations);
    }

    /// <summary>
    /// The plane of one chunk as a plane graph is fed it: <see cref="StretchedNoise.Plane"/> over the chunk's stretched
    /// channels (CHW, <paramref name="tileW"/> x <paramref name="tileH"/>, padding included) at
    /// <see cref="MasterPlaneDepth"/>.
    /// </summary>
    internal static float[] ChunkPlane(
        ReadOnlySpan<float> chw, int channels, int tileW, int tileH,
        StretchedNoise.ChannelStretch[] stretches, LinearDegradation.NoiseCalibration[] calibrations)
    {
        var n = tileW * tileH;
        var planes = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            planes[c] = chw.Slice(c * n, n).ToArray();
        }
        return StretchedNoise.Plane(planes, tileW, tileH, stretches, calibrations, MasterPlaneDepth);
    }

    /// <summary>
    /// <see cref="ChunkPlane"/> from the frame's MEASURED noise (E16c step 2, S5): <c>StretchedNoise.MeasuredPlane</c> with its bound
    /// over the chunk's stretched channels and its standard error per channel (<paramref name="sigmaChw"/>, CHW, cut at the
    /// same place and padded the same way, in the units the stretch was measured in, NaN where none was measured), each pixel
    /// held at or under what <see cref="ChunkPlane"/> reads there from <paramref name="calibrations"/>. The estimate reads the
    /// frame with its stars in; the measurement is the noise between them, and at a star it is the star's own scatter over the
    /// frames, which no training tile paired with a star.
    /// </summary>
    internal static float[] ChunkMeasuredPlane(
        ReadOnlySpan<float> chw, ReadOnlySpan<float> sigmaChw, int channels, int tileW, int tileH, StretchedNoise.ChannelStretch[] stretches,
        LinearDegradation.NoiseCalibration[] calibrations)
    {
        var n = tileW * tileH;
        var planes = new float[channels][];
        var sigmas = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            planes[c] = chw.Slice(c * n, n).ToArray();
            sigmas[c] = sigmaChw.Slice(c * n, n).ToArray();
        }
        return StretchedNoise.MeasuredPlane(planes, sigmas, tileW, tileH, stretches, calibrations, MasterPlaneDepth);
    }

    /// <summary>
    /// <see cref="FramePlane"/> from the frame's measured noise (<paramref name="standardError"/>, on the frame's grid and in
    /// its units), as <see cref="ChunkMeasuredPlane"/> makes a chunk's.
    /// </summary>
    internal static float[] FrameMeasuredPlane(Image stretched, Image standardError, StretchedNoise.ChannelStretch[] stretches,
        LinearDegradation.NoiseCalibration[] calibrations)
    {
        var (channels, width, height) = stretched.Shape;
        var planes = new float[channels][];
        var sigmas = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            planes[c] = stretched.GetChannelSpan(c).ToArray();
            sigmas[c] = standardError.GetChannelSpan(c).ToArray();
        }
        return StretchedNoise.MeasuredPlane(planes, sigmas, width, height, stretches, calibrations, MasterPlaneDepth);
    }

    /// <summary>
    /// The plane of a whole stretched frame, as <see cref="ChunkPlane"/> makes a chunk's (the same function, the same
    /// depth): what a context model's context plane is cut from (R15, <c>ContextWindow</c>), where every window needs the
    /// plane far beyond its own tile.
    /// </summary>
    internal static float[] FramePlane(
        Image stretched, StretchedNoise.ChannelStretch[] stretches, LinearDegradation.NoiseCalibration[] calibrations)
    {
        var (channels, width, height) = stretched.Shape;
        var planes = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            planes[c] = stretched.GetChannelSpan(c).ToArray();
        }
        return StretchedNoise.Plane(planes, width, height, stretches, calibrations, MasterPlaneDepth);
    }

    /// <summary>
    /// Run one denoise pass over <paramref name="input"/> and blend the result back toward it.
    /// </summary>
    /// <param name="input">Source image, linear and normalised to <c>[0, 1]</c> -- the same scale
    /// the exporter normalised its frames to before stretching them
    /// (<see cref="Image.UnitScaleDivisor"/>).</param>
    /// <param name="blend">User-facing strength in <c>(0, 1]</c>: the output is
    /// <c>input + blend * (denoised - input)</c>, so 1.0 is the model's full opinion and values
    /// below it walk back toward the untouched input.</param>
    /// <param name="overlap">Inter-chunk overlap; must be at least
    /// <c>2 * <see cref="AiNafnetInputs.StitchBorderPx"/></c> for the retained inner regions to
    /// abut without leaving a gap. What is left over above that minimum,
    /// <c>overlap - 2 * border</c>, is the band the retained regions SHARE, and it is passed to
    /// <see cref="ChunkedInference.Stitch"/> as the feather width -- so at exactly the minimum the
    /// regions merely touch, there is nothing to blend across, and
    /// <see cref="RestoreLevel"/>'s per-chunk offsets step at the join. The default 64 against a
    /// 16 px border leaves 32 px to ramp over.</param>
    /// <param name="strengthInputName">A scalar graph's <c>strength</c> input; null for a plane graph.</param>
    /// <param name="planeInputName">A plane graph's <c>plane</c> input; null for a scalar graph. Exactly one of the
    /// two is given, and <see cref="OnnxIoNames.IsImagePlusPlane"/> says which the graph is.</param>
    /// <param name="views">How many of each chunk's flips and quarter turns the net sees, their outputs turned back and
    /// averaged before the level is restored: 1 (the chunk as it is, the path every run took before E17), 2 (and its
    /// mirror), 4 (the quarter turns) or 8, in <see cref="StarRemoverRunner.Views"/>' order. The plane is made once from
    /// the chunk as it is and turned with it, as the star remover does.</param>
    /// <param name="coverage">The master's coverage plane on the input's own grid, or null: where it is given, the bound
    /// (<see cref="MaxMoveInSigmas"/>) takes each pixel's noise as the frame's scaled by its coverage
    /// (<see cref="CoverageNoiseScales"/>, #2652). It changes nothing the net sees.</param>
    /// <param name="levelRestore">How each chunk's level is put back (<see cref="N2nLevelRestore"/>): one linear pedestal
    /// unless a probe asks for another (<see cref="RestoreLevel"/>'s remarks say why).</param>
    /// <param name="wellCoveredStretch">The stretch's statistics from the well-covered area alone
    /// (<see cref="WellCoveredStretch"/>), as a model whose contract says so was trained (<see cref="ModelContract.StretchWellCovered"/>);
    /// the area is <paramref name="coverage"/>'s crop where it is given and the autocrop estimate otherwise.</param>
    public static N2nRunResult Run(
        Image input,
        InferenceSession session,
        string imageInputName,
        string? strengthInputName,
        string? planeInputName,
        string outputName,
        float blend,
        int overlap,
        int views = 1,
        CancellationToken ct = default,
        double maxMoveInSigmas = MaxMoveInSigmas,
        Image? coverage = null,
        N2nLevelRestore levelRestore = DefaultLevelRestore,
        bool wellCoveredStretch = false)
    {
        if ((strengthInputName is null) == (planeInputName is null))
        {
            throw new ArgumentException("exactly one of a strength input (a scalar graph) or a plane input (a plane graph) is given");
        }
        var viewSet = StarRemoverRunner.Views(views);
        var (channels, srcW, srcH) = input.Shape;
        var border = AiNafnetInputs.StitchBorderPx;
        // Read before any inference, so a coverage plane on another grid refuses at once rather than after the net has run.
        var noiseScales = coverage is null ? null : CoverageNoiseScales(coverage, channels, srcW, srcH);

        // The tile size is the model's, not ours. A dynamic spatial axis would mean this graph is
        // not the one this runner was written for, so it is an error rather than a fallback.
        var (declaredH, declaredW) = OnnxIoNames.ImageInputTileSize(session, imageInputName);
        if (declaredH is not { } tileH || declaredW is not { } tileW)
        {
            throw new InvalidOperationException(
                $"N2nLinearRunner: '{imageInputName}' must declare a fixed tile size, got " +
                $"[{declaredH?.ToString() ?? "dynamic"}, {declaredW?.ToString() ?? "dynamic"}]. " +
                "The sigma-conditioning plane is measured over the tile, so the tile size is part " +
                "of the model contract.");
        }
        if (overlap < 2 * border)
        {
            throw new ArgumentOutOfRangeException(
                nameof(overlap), overlap,
                $"must be at least 2 * StitchBorderPx ({2 * border}) so the retained inner regions abut.");
        }
        if (viewSet.Length > 1 && tileH != tileW)
        {
            throw new InvalidOperationException(
                $"N2nLinearRunner: {views} views turn the tile, which takes a square one; the graph declares {tileW}x{tileH}.");
        }
        // Where each view's pixel comes from (view[i] = tile[map[i]]); null for the one view, whose path is the old one.
        var viewMaps = viewSet.Length > 1 ? viewSet.Select(v => StarRemoverRunner.ViewMap(v, tileW)).ToArray() : null;

        var modelChannels = OnnxIoNames.ImageInputChannels(session, imageInputName, fallback: channels);
        if (channels != modelChannels)
        {
            throw new NotSupportedException(
                $"N2nLinearRunner: model takes {modelChannels} channels and the source has {channels}. " +
                "This net has no mono weight bundle and was trained purely on " +
                "one-shot-colour masters, so replicating a mono channel across the three slots would " +
                "be feeding it a distribution nobody has measured it on.");
        }

        var totalSw = Stopwatch.StartNew();
        var phaseSw = Stopwatch.StartNew();

        // 0. Into the training domain: the exporter's whole-frame stretch, or nothing when the
        //    auto-detect says the frame is already there (see the class remarks). Both measure covered
        //    pixels only; the canvas ring is found once here and handed back untouched in step 5.
        var absent = input.AbsentPixels();
        var (stretched, stretchApplied, origMin, balances) = ChunkedNafnetRunner.ApplyInputStretch(input, absent, blackPointSigma: null,
            wellCoveredStretch, coverage);
        // The frame's own noise, once: a plane graph's whole-frame half of the conditioning (see the class remarks), and for
        // every graph what the output is held to (MaxMoveInSigmas). A scalar graph needs no plane, so a frame whose noise
        // cannot be estimated still runs there, unbounded, as it did before the bound.
        StretchedNoise.ChannelStretch[]? planeStretches = null;
        LinearDegradation.NoiseCalibration[]? planeCalibrations = null;
        LinearDegradation.NoiseCalibration[]? boundCalibrations;
        if (planeInputName is not null)
        {
            (planeStretches, planeCalibrations) = FrameNoise(input, stretchApplied, origMin, balances, absent);
            boundCalibrations = planeCalibrations;
        }
        else
        {
            TryFrameNoise(input, stretchApplied, origMin, balances, absent, out _, out boundCalibrations);
        }
        // A channel with no measurable noise (zero sigma, as a flat frame gives) is left alone pixel by pixel in
        // BoundToNoise, so the other channels keep their bound.
        var stretchMs = phaseSw.ElapsedMilliseconds; phaseSw.Restart();
        ct.ThrowIfCancellationRequested();

        // 1. Border the stretched frame so its own edges are covered by a chunk interior, then tile.
        var paddedChannels = new float[channels][];
        int paddedW = 0, paddedH = 0;
        for (var c = 0; c < channels; c++)
        {
            paddedChannels[c] = ChunkedInference.AddBorder(
                stretched.GetChannelSpan(c), srcW, srcH, border, out paddedW, out paddedH);
        }
        ct.ThrowIfCancellationRequested();

        var chunksByChannel = new ImmutableArray<ChunkedInference.Chunk>[channels];
        for (var c = 0; c < channels; c++)
        {
            chunksByChannel[c] = ChunkedInference.Split(paddedChannels[c], paddedW, paddedH, tileW, overlap);
        }
        var chunkCount = chunksByChannel[0].Length;
        var prepMs = phaseSw.ElapsedMilliseconds; phaseSw.Restart();

        // 2. Inference. Every chunk is fed at exactly the declared tile size; edge chunks come out
        //    of Split clipped to the source bounds, so they are replicate-padded up (never
        //    zero-padded -- a hard edge is structure the net would try to preserve).
        var outChunksByChannel = new ChunkedInference.Chunk[channels][];
        for (var c = 0; c < channels; c++) outChunksByChannel[c] = new ChunkedInference.Chunk[chunkCount];

        var planeStride = tileH * tileW;
        var strengthValue = strengthInputName is not null
            ? NamedOnnxValue.CreateFromTensor(strengthInputName, new DenseTensor<float>(new[] { 1.0f }.AsMemory(), ReadOnlySpan<int>.Empty))
            : null;
        // |offset| per (channel, chunk) from RestoreLevel, kept for the result: how far the net's
        // level prior dragged each tile is the number that says whether the input sat in the
        // net's training band (see the remarks on RestoreLevel).
        var levelOffsets = new float[channels * chunkCount];

        for (var i = 0; i < chunkCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            var refChunk = chunksByChannel[0][i];
            var h = refChunk.Height;
            var w = refChunk.Width;
            if (h > tileH || w > tileW)
            {
                throw new InvalidOperationException(
                    $"N2nLinearRunner: chunk {i} is {w}x{h}, larger than the model tile {tileW}x{tileH}.");
            }

            using var pooled = ArrayPoolHelper.Rent<float>(channels * planeStride);
            var tensorMemory = pooled.AsMemory();
            var imageTensor = new DenseTensor<float>(tensorMemory, [1, channels, tileH, tileW]);
            var span = pooled.AsSpan();

            for (var c = 0; c < channels; c++)
            {
                var srcData = chunksByChannel[c][i].Data;
                var chOffset = c * planeStride;
                for (var y = 0; y < h; y++)
                {
                    var dstRow = chOffset + y * tileW;
                    srcData.AsSpan(y * w, w).CopyTo(span.Slice(dstRow, w));
                    if (tileW > w)
                    {
                        var rightmost = srcData[y * w + w - 1];
                        span.Slice(dstRow + w, tileW - w).Fill(rightmost);
                    }
                }
                if (tileH > h)
                {
                    var lastRow = span.Slice(chOffset + (h - 1) * tileW, tileW);
                    for (var y = h; y < tileH; y++)
                    {
                        lastRow.CopyTo(span.Slice(chOffset + y * tileW, tileW));
                    }
                }
            }

            // The second input: the scalar graph's fixed strength, or this chunk's own plane, made from the very
            // stretched and padded tile the net is fed.
            float[]? chunkPlane = planeInputName is null
                ? null
                : planeStretches is { } stretches && planeCalibrations is { } calibrations
                    ? ChunkPlane(span[..(channels * planeStride)], channels, tileW, tileH, stretches, calibrations)
                    : throw new InvalidOperationException("N2nLinearRunner: a plane graph reached a chunk without its frame's noise");
            NamedOnnxValue Conditioning(float[]? plane) => strengthValue
                ?? (planeInputName is { } planeName && plane is not null
                    ? NamedOnnxValue.CreateFromTensor(planeName, new DenseTensor<float>(plane.AsMemory(), [1, 1, tileH, tileW]))
                    : throw new InvalidOperationException("N2nLinearRunner: a plane graph reached a view without its plane"));

            if (viewMaps is null)
            {
                using var result = session.Run(
                [
                    NamedOnnxValue.CreateFromTensor(imageInputName, imageTensor),
                    Conditioning(chunkPlane),
                ]);
                TakeChunk(i, h, w, result[0].AsTensor<float>().ToDenseTensor().Buffer.Span);
            }
            else
            {
                // E17: each view of the tile and its plane through the net, turned back, the views averaged.
                var mean = new float[channels * planeStride];
                using var viewPooled = ArrayPoolHelper.Rent<float>(channels * planeStride);
                var viewSpan = viewPooled.AsSpan()[..(channels * planeStride)];
                var viewPlane = chunkPlane is null ? null : new float[planeStride];
                foreach (var map in viewMaps)
                {
                    for (var c = 0; c < channels; c++)
                    {
                        var from = span.Slice(c * planeStride, planeStride);
                        var to = viewSpan.Slice(c * planeStride, planeStride);
                        for (var k = 0; k < planeStride; k++) to[k] = from[map[k]];
                    }
                    if (chunkPlane is not null && viewPlane is not null)
                    {
                        for (var k = 0; k < planeStride; k++) viewPlane[k] = chunkPlane[map[k]];
                    }
                    using var result = session.Run(
                    [
                        NamedOnnxValue.CreateFromTensor(imageInputName,
                            new DenseTensor<float>(viewPooled.AsMemory()[..(channels * planeStride)], [1, channels, tileH, tileW])),
                        Conditioning(viewPlane),
                    ]);
                    var viewOut = result[0].AsTensor<float>().ToDenseTensor().Buffer.Span;
                    for (var c = 0; c < channels; c++)
                    {
                        var from = viewOut.Slice(c * planeStride, planeStride);
                        var to = mean.AsSpan(c * planeStride, planeStride);
                        for (var k = 0; k < planeStride; k++) to[map[k]] += from[k];
                    }
                }
                var scale = 1f / viewMaps.Length;
                for (var k = 0; k < mean.Length; k++) mean[k] *= scale;
                TakeChunk(i, h, w, mean);
            }
        }

        // One chunk's answer (tile-sized, CHW) cut to the chunk, its level restored, and kept for the stitch.
        void TakeChunk(int i, int h, int w, ReadOnlySpan<float> outSpan)
        {
            for (var c = 0; c < channels; c++)
            {
                var srcChunk = chunksByChannel[c][i];
                var outData = new float[h * w];
                var chOffset = c * planeStride;
                for (var y = 0; y < h; y++)
                {
                    outSpan.Slice(chOffset + y * tileW, w).CopyTo(outData.AsSpan(y * w, w));
                }
                // The channel's midtones balance: the identity's 0.5 where the auto-detect fed the frame as it came.
                var balance = stretchApplied && balances is { } b ? b[c] : 0.5;
                levelOffsets[c * chunkCount + i] = MathF.Abs(RestoreLevel(srcChunk.Data.AsSpan(0, h * w), outData, levelRestore, balance));
                outChunksByChannel[c][i] = srcChunk with { Data = outData };
            }
        }
        var inferMs = phaseSw.ElapsedMilliseconds; phaseSw.Restart();
        var levelOffsetMax = 0f;
        foreach (var offset in levelOffsets) levelOffsetMax = MathF.Max(levelOffsetMax, offset);
        var levelOffsetMedian = StatisticsHelper.MedianFast(levelOffsets);

        // 3. Stitch and un-border, per channel, still in the net's domain.
        var inferredData = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            var stitched = new float[paddedW * paddedH];
            ChunkedInference.Stitch(outChunksByChannel[c], stitched, paddedW, paddedH, border,
                featherPx: overlap - 2 * border);
            var unpadded = ChunkedInference.RemoveBorder(stitched, paddedW, paddedH, border);
            var plane = new float[srcH, srcW];
            unpadded.AsSpan().CopyTo(MemoryMarshal.CreateSpan(ref plane[0, 0], srcW * srcH));
            inferredData[c] = plane;
        }
        var stitchMs = phaseSw.ElapsedMilliseconds; phaseSw.Restart();

        // 4. Back to the input's units with the parameters the stretch returned, exactly as
        //    ChunkedNafnetRunner does; a frame that was fed as it is comes back as it is.
        var inferred = new Image(inferredData, BitDepth.Float32, 1.0f, 0f, 0f, input.ImageMeta);
        // The stretch parameters are asked for alongside the flag: ApplyInputStretch only reports
        // applied WITH them, so this is the same condition said in the form that carries the values.
        var restored = stretchApplied && origMin is { } restoreMin && balances is { } restoreBalances
            ? inferred.MtfUnstretch(restoreMin, restoreBalances)
            : inferred;

        // 5. Held to each pixel's own noise (MaxMoveInSigmas, #1708; scaled by the master's coverage where it is given,
        //    #2652), then blended back toward the input, in the input's units, in one pass over the plane. The blend is
        //    applied here rather than per chunk because it is linear, so the two are identical and this way it is stated once.
        var outChannelData = new float[channels][,];
        int? boundPixels = boundCalibrations is null ? null : 0;
        for (var c = 0; c < channels; c++)
        {
            var plane = new float[srcH, srcW];
            var dst = MemoryMarshal.CreateSpan(ref plane[0, 0], srcW * srcH);
            var src = input.GetChannelSpan(c);
            restored.GetChannelSpan(c).CopyTo(dst);
            // The canvas ring leaves exactly as it came: stretched from a floor above zero it clamps to
            // 0, and 0 unstretches to that floor rather than the zero it was. Put back first, so the bound's
            // count is of covered pixels only and the blend leaves it be (src + blend * 0).
            if (absent is { } ring)
            {
                Image.CopyAbsent(src, dst, srcW, ring);
            }
            if (boundCalibrations is { } calibrations)
            {
                boundPixels += BoundToNoise(src, dst, calibrations[c], maxMoveInSigmas, noiseScales is { } scales ? scales[c] : default);
            }
            if (blend < 1.0f)
            {
                for (var k = 0; k < dst.Length; k++)
                {
                    dst[k] = src[k] + blend * (dst[k] - src[k]);
                }
            }
            outChannelData[c] = plane;
        }
        var unstretchMs = phaseSw.ElapsedMilliseconds;

        var output = new Image(outChannelData, BitDepth.Float32, input.MaxValue, input.MinValue, 0f, input.ImageMeta);
        return new N2nRunResult(
            output, chunkCount, tileW, stretchApplied, stretchMs, prepMs, inferMs, stitchMs, unstretchMs,
            totalSw.ElapsedMilliseconds, levelOffsetMedian, levelOffsetMax, boundPixels);
    }

    /// <summary>
    /// Add back the constant that makes <paramref name="denoised"/> share
    /// <paramref name="source"/>'s median. Per channel, per chunk, in place.
    /// </summary>
    /// <remarks>
    /// <para><b>This is a correction for a measured defect, not a stylistic touch-up.</b> The net
    /// carries a learned prior about sky level from its training sessions and drags an input
    /// toward it: over 49 held-out tiles the shift in a channel's median correlates with that
    /// channel's input level at <b>-0.988</b>, and only -0.278 with its noise. Because the prior is
    /// per channel it does not land equally on R, G and B -- the worst held-out tile moved
    /// R +0.017, G +0.002, B +0.048, which is a heavy blue cast, not an offset. Any master whose
    /// sky sits below the training set's would have come out miscoloured.</para>
    ///
    /// <para><b>Widening the pool weakened the prior and did not remove it,</b> which is why this
    /// stays unconditional. The measurements above were taken on v19d's eight sessions; the
    /// seventeen-session checkpoint that replaced it on 2026-09-06 leaves a bright-decile cast
    /// spread of 0.019 on the eta Car master where v19d left 0.044. Smaller, still a cast, and
    /// still per channel.</para>
    ///
    /// <para><b>It cannot cost anything the model was selected on.</b> A per-channel constant moves
    /// neither a standard deviation nor a background sigma nor a local star amplitude: measured,
    /// the per-channel std changes by at most 3.7e-9 and the background sigma by 1.7e-7, i.e. by
    /// float round-off. So the frontier numbers this checkpoint was picked on are unaffected, and
    /// the correction is free.</para>
    ///
    /// <para><b>Per chunk rather than per image, because that is where the shift is produced.</b>
    /// The prior acts on each tile's own local level, so a single global offset would correct the
    /// average and leave the variation between tiles as a low-frequency stain. Correcting locally
    /// removes it where it is made.</para>
    ///
    /// <para><b>It is therefore this method that makes the stitch feather load-bearing, and the
    /// two must be read together.</b> Neighbouring chunks measure different pixels, so they get
    /// different offsets BY CONSTRUCTION -- that is the point of correcting locally, not a defect.
    /// An unweighted overlap average does not smooth that difference out: it renders a difference
    /// of D as two hard edges of D/2 at the shared band's boundaries, which measured 1.0x the
    /// background sigma (111x the local column-to-column variation) on a real master and read as a
    /// grid at the chunk stride. <see cref="ChunkedInference.Stitch"/> is passed a feather width
    /// for exactly this reason. Widening the correction's scope is NOT the alternative fix: a
    /// global offset reintroduces the stain this is here to remove.</para>
    ///
    /// <para>The median, not the mean: on an astro frame it is dominated by background rather than
    /// by however many stars the tile happens to hold, so a bright chunk and an empty one are
    /// corrected on the same footing.</para>
    ///
    /// <para><b>At the top of the stretch the stretched constant is the wrong unit</b> (#2652). The net does not shift a
    /// core near 1 by the sky's offset (on V1045 Ori's clipped region it moves it by a tenth to two thirds of it), and the
    /// inverse stretch multiplies whatever is added there 30 to 160 times, so the constant alone moved V1045 Ori's cores
    /// by hundreds of their own sigma: on twelve starless plates it made 5,700 of the 7,300 moves over 32 times a pixel's
    /// noise. <see cref="N2nLevelRestore.Pedestal"/> puts the same offset back as one linear constant, which changes the
    /// sky by 0.002 to 0.006 of a pixel's noise and leaves a core where the net put it.</para>
    ///
    /// <para><b>So the pedestal is the default</b>, adopted at the owner's word ("Adopt it", 2026-12-07) after E18a
    /// (docs/plans/denoiser-training.md, "E18a's result"): on the twelve starless plates it leaves 1,576 moves over 32 own
    /// sigma against the stretched constant's 7,309 (the rest are the net's own, as with no restore at all), and on E17's
    /// eval it lowers the bright levels' error left by up to 0.01 for at most 0.004 of bright detail kept. The eval cannot
    /// see the stretched constant at all, which is why it was never caught there. Other pixels for the same settings, so
    /// <see cref="N2nDenoiser.Name"/> says the restore and every stored enhance step keys anew.
    /// <see cref="N2nLevelRestore.Stretched"/> stays selectable for a probe that compares the two.</para>
    /// </remarks>
    /// <returns>The offset that was added at the chunk's median level, 0 when nothing was (a non-finite median leaves the
    /// chunk alone, and <see cref="N2nLevelRestore.None"/> adds nothing).</returns>
    internal static float RestoreLevel(ReadOnlySpan<float> source, Span<float> denoised, N2nLevelRestore mode, double balance)
    {
        if (mode == N2nLevelRestore.None) return 0f;
        using var scratch = ArrayPoolHelper.Rent<float>(source.Length * 2);
        var buffer = scratch.AsSpan();
        var srcScratch = buffer[..source.Length];
        var denScratch = buffer.Slice(source.Length, denoised.Length);
        source.CopyTo(srcScratch);
        denoised.CopyTo(denScratch);

        // MedianFast reorders its input, which is why both go through scratch copies.
        var sourceMedian = StatisticsHelper.MedianFast(srcScratch);
        var denoisedMedian = StatisticsHelper.MedianFast(denScratch);
        var offset = sourceMedian - denoisedMedian;
        if (offset == 0f || !float.IsFinite(offset)) return 0f;
        if (mode == N2nLevelRestore.Stretched || balance == 0.5)
        {
            for (var i = 0; i < denoised.Length; i++) denoised[i] += offset;
            return offset;
        }
        // N2nLevelRestore.Pedestal: one linear constant, the two medians' difference in linear units, added to each output
        // pixel in linear and stretched back. The stretch is monotone, so the chunk's median lands on the source's as the
        // stretched constant puts it; the sky's correction is that constant's to first order, and a core near 1, where the
        // stretch is thousands of times flatter, keeps the net's answer.
        var inverse = 1.0 - balance;
        var pedestal = Image.MidtonesTransferFunction(inverse, sourceMedian) - Image.MidtonesTransferFunction(inverse, denoisedMedian);
        for (var i = 0; i < denoised.Length; i++)
        {
            denoised[i] = (float)Image.MidtonesTransferFunction(balance, Image.MidtonesTransferFunction(inverse, denoised[i]) + pedestal);
        }
        return offset;
    }
}

/// <summary>
/// How <see cref="N2nLinearRunner.Run"/> puts back the level the net's prior drags each chunk by (#2652, the remarks on
/// its <c>RestoreLevel</c>).
/// </summary>
internal enum N2nLevelRestore
{
    /// <summary>The chunk's median offset added to every pixel in the stretched domain, what every run did until #2652
    /// (adopted out 2026-12-07; kept for a probe). At the top of the stretch the inverse multiplies it 30 to 160 times, so
    /// a core moves by hundreds of its own sigma that the net never made.</summary>
    Stretched = 0,

    /// <summary>The same level as one linear pedestal: the chunk's two medians' difference in linear units, added to each
    /// output pixel in linear and stretched back, so the median lands where the constant puts it. The sky's correction is
    /// the stretched constant's to first order; a core at the top of the stretch keeps the net's own answer. The default
    /// since the owner adopted it, 2026-12-07, after E18a. (First measured in a first-order form that read the stretch's
    /// slope off the noisy source pixel, which lets the input's noise modulate the restore; in linear this one is a
    /// constant.)</summary>
    Pedestal = 1,

    /// <summary>No restore: the net's own output, for a probe that separates the net's move from the restore's.</summary>
    None = 2,
}

/// <summary>
/// Per-call result + timing breakdown from <see cref="N2nLinearRunner.Run"/>, the shape of
/// <see cref="ChunkedNafnetResult"/> plus the two level-restore statistics. <see cref="StretchApplied"/>
/// is the auto-detect's decision (false for an input already in the training band);
/// <see cref="UnstretchMs"/> covers the inverse MTF and the blend, which share a pass.
/// <see cref="LevelOffsetMedianAbs"/> / <see cref="LevelOffsetMaxAbs"/> are |offset| over every
/// (channel, chunk) that <c>RestoreLevel</c> added, in the domain the net saw: a drag that is a
/// large fraction of the level says the input sat outside the training band, which is how the
/// verbatim-input defect would have been visible in a log line had this existed then.
/// <see cref="BoundPixels"/> counts the channel-pixels <see cref="N2nLinearRunner.MaxMoveInSigmas"/> held back (#1708), over covered pixels only, and is null when no bound was in force (a scalar graph whose frame had no noise estimate, or a zero one).
/// </summary>
internal sealed record N2nRunResult(
    Image Output,
    int ChunkCount,
    int TileSize,
    bool StretchApplied,
    long StretchMs,
    long PrepMs,
    long InferMs,
    long StitchMs,
    long UnstretchMs,
    long TotalMs,
    float LevelOffsetMedianAbs,
    float LevelOffsetMaxAbs,
    int? BoundPixels);

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using TianWen.Lib;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Stat;

namespace TianWen.AI.Imaging.Onnx;

/// <summary>
/// Shared chunked-inference pipeline for the NAFNet-shaped ONNX enhancers. Each
/// concrete enhancer (<see cref="OnnxNonStellarDeconvolver"/> today, a psf01 graph's shell; TianWen's own
/// deconvolver runs through <see cref="OperatorDeconvolutionRunner"/> instead; the SETI Astro star remover and
/// sharpener that also ran here went with the SAS tier on 2026-09-26) supplies a session + IO names +
/// model channel count + any per-call extra inputs (e.g. the
/// PSF-conditional scalar) and gets a <see cref="ChunkedNafnetResult"/>
/// back with the output image plus per-phase timings.
/// </summary>
/// <remarks>
/// <para>Pipeline order: <see cref="Image.MtfStretch"/> ->
/// <see cref="ChunkedInference.AddBorder"/> per channel ->
/// <see cref="ChunkedInference.Split"/> per channel -> NCHW tensor pack +
/// <see cref="InferenceSession.Run(IReadOnlyCollection{NamedOnnxValue})"/>
/// per chunk -> tensor unpack ->
/// <see cref="ChunkedInference.Stitch"/> per channel ->
/// <see cref="ChunkedInference.RemoveBorder"/> per channel ->
/// <see cref="Image.MtfUnstretch"/>.</para>
///
/// <para>Channel-count handling. The model's expected channel count is read off its own declared
/// input shape (<see cref="OnnxIoNames.ImageInputChannels"/>), not supplied by the caller: every
/// SETI Astro AI4 NAFNet this ran turned out to take 3 channels, including the ones named "mono",
/// which differed from their colour siblings in training data rather than in tensor shape. If the source channel
/// count differs from the model's, the runner tiles source channel 0 across all model input slots
/// (source=1, model=3 -- the canonical mono case) and extracts only output channel 0. If source
/// matches model (3->3 or 1->1), a direct per-channel copy is used. Source=3 with model=1 is
/// rejected -- we never need it, and silently down-mixing would be wrong.</para>
/// </remarks>
public static class ChunkedNafnetRunner
{
    /// <summary>
    /// Run one inference pass against <paramref name="session"/> over the
    /// chunked + bordered representation of <paramref name="input"/>.
    /// </summary>
    /// <param name="input">Source image in <c>[0, 1]</c>.</param>
    /// <param name="session">Already-loaded ORT session.</param>
    /// <param name="imageInputName">Name of the image input on the ONNX
    /// model (resolved by the caller -- single-input models have one
    /// metadata key, multi-input models classify by rank).</param>
    /// <param name="outputName">Name of the output tensor.</param>
    /// <param name="chunkSize">Tile size in pixels.</param>
    /// <param name="overlap">Inter-chunk overlap in pixels (must be &gt;= 2 *
    /// <see cref="AiNafnetInputs.StitchBorderPx"/> for the inner regions
    /// to abut without coverage gaps).</param>
    /// <param name="extraInputs">Additional ONNX inputs reused across every
    /// chunk -- e.g. the <c>psf01</c> scalar for the PSF-conditional
    /// non-stellar deconvolver. Pass <c>null</c> for single-input models.</param>
    /// <param name="extraInputsForChunk">Additional ONNX inputs that DIFFER per chunk, by chunk
    /// index -- the per-tile <c>psf01</c> of a deconvolver that measures its PSF per region. The
    /// index is the position in <see cref="ChunkedInference.Layout"/> over the BORDERED plane
    /// (<c>source + 2 * AiNafnetInputs.StitchBorderPx</c> on each axis), which is the grid this runner
    /// splits on. Wins over <paramref name="extraInputs"/> for any chunk it returns non-null for.</param>
    public static ChunkedNafnetResult Run(
        Image input,
        InferenceSession session,
        string imageInputName,
        string outputName,
        int chunkSize,
        int overlap,
        IReadOnlyList<NamedOnnxValue>? extraInputs = null,
        CancellationToken ct = default,
        Func<int, IReadOnlyList<NamedOnnxValue>?>? extraInputsForChunk = null)
    {
        var (sourceChannels, srcW, srcH) = input.Shape;

        // The model's own declared input shape decides how many channel slots to pack -- never the
        // caller's belief about which weight bundle it loaded. See OnnxIoNames.ImageInputChannels
        // for why "mono model" does not imply "one channel".
        var modelChannels = OnnxIoNames.ImageInputChannels(session, imageInputName, fallback: sourceChannels);
        ValidateChannels(sourceChannels, modelChannels);

        var totalSw = Stopwatch.StartNew();
        var phaseSw = Stopwatch.StartNew();

        // 1. MTF input-normalisation stretch -- ONLY when the input looks
        //    linear. SAS Pro heuristic: if median(channel0 - min) >=
        //    StretchAutoDetectMedianThreshold (0.125), the input is presumed
        //    already-stretched and we skip the MtfStretch/MtfUnstretch
        //    round-trip entirely. Critical for pre-stretched inputs because
        //    the MTF curve is nonlinearly steep near saturation, and a
        //    redundant round-trip there amplifies per-channel noise around
        //    bright stars (the artefact reported on the first
        //    Skull-and-Crossbones run). The canvas ring is measured once, here:
        //    the stretch leaves it out of its statistics and step 8 puts it back.
        var absent = input.AbsentPixels();
        var (stretched, stretchApplied, origMin, balances) = ApplyInputStretch(input, absent);
        var stretchMs = phaseSw.ElapsedMilliseconds; phaseSw.Restart();
        ct.ThrowIfCancellationRequested();

        // 2. AddBorder per source channel.
        var border = AiNafnetInputs.StitchBorderPx;
        var paddedSrcChannels = new float[sourceChannels][];
        int paddedW = 0, paddedH = 0;
        for (var c = 0; c < sourceChannels; c++)
        {
            paddedSrcChannels[c] = ChunkedInference.AddBorder(
                stretched.GetChannelSpan(c), srcW, srcH, border, out paddedW, out paddedH);
        }
        ct.ThrowIfCancellationRequested();

        // 3. Split per source channel.
        var srcChunksByChannel = new ImmutableArray<ChunkedInference.Chunk>[sourceChannels];
        for (var c = 0; c < sourceChannels; c++)
        {
            srcChunksByChannel[c] = ChunkedInference.Split(paddedSrcChannels[c], paddedW, paddedH, chunkSize, overlap);
        }
        var chunkCount = srcChunksByChannel[0].Length;
        var prepMs = phaseSw.ElapsedMilliseconds; phaseSw.Restart();

        // 4. Inference loop. For source==model, copy each source channel into
        //    the matching model input slot. For source==1, model==3 (mono
        //    via tile-to-3), replicate source channel 0 into all 3 model
        //    slots and we'll later extract only output channel 0.
        var outputChunksByChannel = new ChunkedInference.Chunk[sourceChannels][];
        for (var c = 0; c < sourceChannels; c++) outputChunksByChannel[c] = new ChunkedInference.Chunk[chunkCount];

        var tileMonoToModel = sourceChannels == 1 && modelChannels == 3;

        // Per-chunk input tensors come from the shared ArrayPool via
        // ArrayPoolHelper.Rent<float> (using-scoped SharedObject<T>). On a
        // multi-megapixel input this saves ~hundreds of MB of GC churn
        // (256 chunks * 3 channels * chunkSize * chunkSize * 4 bytes);
        // without pooling the inference loop spends a noticeable fraction
        // of its time in Gen2 GC.

        // NAFNet has 4 levels of stride-2 downsampling -> the spatial dims of
        // every tensor it sees must be divisible by 16 (= 2^4). Interior
        // chunks happen to satisfy this when chunkSize/overlap are chosen to,
        // but edge chunks at the right/bottom of the padded image are
        // whatever-was-left, often NOT divisible. We pad each chunk locally
        // up to the next multiple of 16, run inference, then crop the
        // output back. Padding strategy: replicate the source's rightmost
        // column + bottom row into the padded region (matches SAS Pro's
        // _pad2d_to_multiple(mode="reflect") for the typical case of 1-15
        // pixels of interior padding, and avoids the sharp-edge artefact
        // zero-padding would create).
        const int NafnetMultiple = 16;

        for (var i = 0; i < chunkCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            var refChunk = srcChunksByChannel[0][i];
            var h = refChunk.Height;
            var w = refChunk.Width;
            var infH = ((h + NafnetMultiple - 1) / NafnetMultiple) * NafnetMultiple;
            var infW = ((w + NafnetMultiple - 1) / NafnetMultiple) * NafnetMultiple;
            var infPlaneStride = infH * infW;
            var tensorElementCount = modelChannels * infPlaneStride;

            // Rent from the shared pool via the using-scoped helper. The
            // SharedObject<T>'s AsMemory()/AsSpan() return the exact
            // requested length (ArrayPool.Rent itself may return a larger
            // buffer; SharedObject hides that detail).
            using var pooled = ArrayPoolHelper.Rent<float>(tensorElementCount);
            {
                var tensorMemory = pooled.AsMemory();
                var imageTensor = new DenseTensor<float>(tensorMemory, [1, modelChannels, infH, infW]);
                var imageSpan = pooled.AsSpan();

                // Pack source chunk(s) into the top-left of each model channel
                // slot with replicate-pad on the right/bottom.
                for (var modelCh = 0; modelCh < modelChannels; modelCh++)
                {
                    var sourceCh = tileMonoToModel ? 0 : modelCh;
                    var srcData = srcChunksByChannel[sourceCh][i].Data;
                    var chOffset = modelCh * infPlaneStride;

                    for (var y = 0; y < h; y++)
                    {
                        var srcRowOffset = y * w;
                        var dstRowOffset = chOffset + y * infW;
                        srcData.AsSpan(srcRowOffset, w).CopyTo(imageSpan.Slice(dstRowOffset, w));
                        if (infW > w)
                        {
                            // Replicate the rightmost source column across the padded
                            // columns (avoids sharp-edge artefacts in the network).
                            var rightmost = srcData[srcRowOffset + w - 1];
                            for (var x = w; x < infW; x++) imageSpan[dstRowOffset + x] = rightmost;
                        }
                    }
                    if (infH > h)
                    {
                        // Replicate the bottom (already replicate-padded on the
                        // right) row down to the padded height.
                        var lastRow = imageSpan.Slice(chOffset + (h - 1) * infW, infW);
                        for (var y = h; y < infH; y++)
                        {
                            lastRow.CopyTo(imageSpan.Slice(chOffset + y * infW, infW));
                        }
                    }
                }

                // Build the input list. Each Run call's input list contains the
                // current chunk's image tensor plus any caller-supplied extras
                // (e.g. psf01): the shared set, or this chunk's own when the caller
                // measures per tile. A shared extra's tensor reference is reused
                // across chunks safely, since the session only reads it.
                var chunkExtras = extraInputsForChunk?.Invoke(i) ?? extraInputs;
                var inputs = new List<NamedOnnxValue>(1 + (chunkExtras?.Count ?? 0))
                {
                    NamedOnnxValue.CreateFromTensor(imageInputName, imageTensor),
                };
                if (chunkExtras is { Count: > 0 }) inputs.AddRange(chunkExtras);

                using var result = session.Run(inputs);
                var outputTensor = result[0].AsTensor<float>();
                var outSpan = outputTensor.ToDenseTensor().Buffer.Span;

                // Crop the output back to the source chunk's actual h*w (drop
                // the replicate-padded right/bottom strip). Output buffers
                // belong to Chunk.Data which lives until Stitch runs, so we
                // can't pool these without restructuring Chunk's lifecycle --
                // leave them as fresh arrays for now.
                for (var c = 0; c < sourceChannels; c++)
                {
                    var outData = new float[h * w];
                    var chOffset = c * infPlaneStride;
                    for (var y = 0; y < h; y++)
                    {
                        outSpan.Slice(chOffset + y * infW, w).CopyTo(outData.AsSpan(y * w, w));
                    }
                    outputChunksByChannel[c][i] = refChunk with { Data = outData };
                }
            }
            // `pooled` returned to the pool on scope exit.
        }
        var inferMs = phaseSw.ElapsedMilliseconds; phaseSw.Restart();

        // 5. Stitch per channel.
        var stitchedChannels = new float[sourceChannels][];
        for (var c = 0; c < sourceChannels; c++)
        {
            stitchedChannels[c] = new float[paddedW * paddedH];
            ChunkedInference.Stitch(outputChunksByChannel[c], stitchedChannels[c], paddedW, paddedH, border);
        }
        ct.ThrowIfCancellationRequested();

        // 6. RemoveBorder + rebuild Image data jagged array.
        var outChannelData = new float[sourceChannels][,];
        for (var c = 0; c < sourceChannels; c++)
        {
            var unpadded = ChunkedInference.RemoveBorder(stitchedChannels[c], paddedW, paddedH, border);
            var plane = new float[srcH, srcW];
            var dst = MemoryMarshal.CreateSpan(ref plane[0, 0], srcW * srcH);
            unpadded.AsSpan().CopyTo(dst);
            outChannelData[c] = plane;
        }
        var stitchMs = phaseSw.ElapsedMilliseconds; phaseSw.Restart();

        var inferenceResult = new Image(outChannelData, BitDepth.Float32, 1.0f, 0f, 0f, input.ImageMeta);

        // 7. Inverse MTF -> source units, ONLY when the forward stretch was
        //    applied. Skip path returns the inference output directly --
        //    network output is already in the same domain as the source.
        Image output;
        long unstretchMs;
        if (stretchApplied && origMin is { } restoreMin && balances is { } restoreBalances)
        {
            output = inferenceResult.MtfUnstretch(restoreMin, restoreBalances);
            unstretchMs = phaseSw.ElapsedMilliseconds;
        }
        else
        {
            output = inferenceResult;
            unstretchMs = 0;
        }

        // 8. The canvas ring comes back exactly as it went in. A pixel no frame reached is not the
        //    model's to change, and it cannot survive the round trip on its own: stretched from a floor
        //    above zero it clamps to 0, and 0 unstretches to that floor, not to the zero it was.
        if (absent is { } ring)
        {
            var ringed = new float[sourceChannels][,];
            for (var c = 0; c < sourceChannels; c++)
            {
                var plane = new float[srcH, srcW];
                var dst = MemoryMarshal.CreateSpan(ref plane[0, 0], srcW * srcH);
                output.GetChannelSpan(c).CopyTo(dst);
                Image.CopyAbsent(input.GetChannelSpan(c), dst, srcW, ring);
                ringed[c] = plane;
            }
            output = new Image(ringed, BitDepth.Float32, output.MaxValue, output.MinValue, output.Pedestal, input.ImageMeta);
        }
        var totalMs = totalSw.ElapsedMilliseconds;

        return new ChunkedNafnetResult(
            output, chunkCount, modelChannels, stretchMs, prepMs, inferMs, stitchMs, unstretchMs, totalMs, stretchApplied);
    }

    /// <summary>
    /// The exact NAFNet input pre-stretch this runner applies before inference: the SAS Pro
    /// auto-detect (<see cref="NeedsStretch"/>) gating an <see cref="Image.MtfStretch"/> to
    /// <see cref="AiNafnetInputs.TargetMedian"/>. Returns the (possibly identical) image to feed
    /// the network plus the inverse-transform state (<paramref name="OrigMin"/> /
    /// <paramref name="Balances"/> are non-null only when <paramref name="Applied"/> is true, and
    /// are what <see cref="Image.MtfUnstretch"/> needs to map the network output back to source
    /// units). Exposed so the dataset tile exporter bakes its training tiles with byte-identical
    /// preprocessing to inference (zero train/inference skew, plan §2.4); the single source of
    /// truth for "how a linear frame becomes a NAFNet input".
    /// </summary>
    /// <remarks>
    /// <b>Only COVERED pixels are measured.</b> The canvas ring (<see cref="Image.AbsentPixels"/>) is
    /// left out of the linearity test and of the stretch's minimum and median, and still mapped by the
    /// transform. Counted, its exact zero was every channel's floor: three E13 masters with a bright
    /// sky read 0.20 to 0.26 against the 0.125 threshold, were refused by the exporter and would have
    /// been handed to a net unstretched, and a ringed master that passed was stretched from 0 rather
    /// than from its own darkest sky. A frame with no ring is unaffected, bit for bit.
    /// </remarks>
    internal static (Image Stretched, bool Applied, float[]? OrigMin, double[]? Balances) ApplyInputStretch(Image input)
        => ApplyInputStretch(input, input.AbsentPixels());

    /// <summary>
    /// <see cref="ApplyInputStretch(Image)"/> for a caller that has already measured the canvas ring,
    /// because it must also put the ring back after inference (<see cref="Image.CopyAbsent"/>).
    /// </summary>
    internal static (Image Stretched, bool Applied, float[]? OrigMin, double[]? Balances) ApplyInputStretch(Image input, BitMatrix? absent)
        => ApplyInputStretch(input, absent, blackPointSigma: null);

    /// <summary>
    /// <see cref="ApplyInputStretch(Image, BitMatrix?)"/> for a model trained with its black point set by sky noise:
    /// <paramref name="blackPointSigma"/> is that depth, or <see langword="null"/> for every model before, whose black
    /// point is each channel's minimum (<see cref="InputStretchParameters(Image, BitMatrix?, double?)"/>).
    /// </summary>
    internal static (Image Stretched, bool Applied, float[]? OrigMin, double[]? Balances) ApplyInputStretch(Image input, BitMatrix? absent, double? blackPointSigma)
        => ApplyInputStretch(input, absent, blackPointSigma, wellCovered: false);

    /// <summary>
    /// <see cref="ApplyInputStretch(Image, BitMatrix?, double?)"/> with the statistics read where the model's contract says:
    /// with <paramref name="wellCovered"/> over the well-covered area alone (<see cref="WellCoveredStretch"/>,
    /// <see cref="ModelContract.StretchWellCovered"/>), from <paramref name="coverage"/> where the frame comes with its
    /// coverage plane and from the autocrop estimate otherwise; without it over every covered pixel, as every model before.
    /// </summary>
    internal static (Image Stretched, bool Applied, float[]? OrigMin, double[]? Balances) ApplyInputStretch(
        Image input, BitMatrix? absent, double? blackPointSigma, bool wellCovered, Image? coverage = null, double? blackPointQuantile = null)
    {
        var (applied, origMin, balances) = InputStretchParameters(input, absent, blackPointSigma, wellCovered, coverage,
            blackPointQuantile: blackPointQuantile);
        return applied && origMin is not null && balances is not null
            ? (input.MtfStretchWith(origMin, balances), true, origMin, balances)
            : (input, false, null, null);
    }

    /// <summary>
    /// <see cref="InputStretchParameters(Image, BitMatrix?, double?)"/> under the stretch-area rule: with
    /// <paramref name="wellCovered"/> the statistics leave out every pixel outside the well-covered area as well as the
    /// canvas ring (<see cref="WellCoveredStretch.Excluding(Image, BitMatrix?, Image?)"/>). The one place the option enters
    /// the stretch, for the star remover, the denoiser and the dataset exporters alike. <paramref name="blackPointQuantile"/>
    /// names the quantile rule (<see cref="InputStretchParameters(Image, BitMatrix?, double?, double?)"/>) and is read over
    /// the same pixels.
    /// </summary>
    internal static (bool Applied, float[]? OrigMin, double[]? Balances) InputStretchParameters(
        Image input, BitMatrix? absent, double? blackPointSigma, bool wellCovered, Image? coverage = null, PixelRect? area = null,
        double? blackPointQuantile = null)
        => InputStretchParameters(input, wellCovered ? WellCoveredStretch.Excluding(input, absent, coverage, area) : absent, blackPointSigma,
            blackPointQuantile);

    /// <summary>
    /// The parameters <see cref="ApplyInputStretch(Image, BitMatrix?)"/> would stretch <paramref name="input"/> with, without
    /// stretching it: for a caller that stretches ANOTHER frame with them, as the star-remover export stretches its plate with
    /// its master's (#1776), so both halves of the pair land where inference puts the master.
    /// </summary>
    internal static (bool Applied, float[]? OrigMin, double[]? Balances) InputStretchParameters(Image input, BitMatrix? absent)
        => InputStretchParameters(input, absent, blackPointSigma: null);

    /// <summary>
    /// <see cref="InputStretchParameters(Image, BitMatrix?)"/> with the black point's rule named. With
    /// <paramref name="blackPointSigma"/> each channel's black point lies that many sky-noise sigma under its median
    /// (<see cref="Image.MtfStretchParametersFromSkyNoise"/>, #2309); without it the black point is the channel's
    /// minimum, as every model before was trained. The export and the runner both come through here, so a model is fed
    /// at inference what its tiles were written with, whichever rule that is.
    /// </summary>
    /// <remarks>The linearity test asks one question under either rule, how far channel 0's median stands above its black
    /// point, and each rule answers it with its own black point: the minimum's with the channel's minimum
    /// (<see cref="NeedsStretch(Image, BitMatrix?)"/>), the depth's with <paramref name="blackPointSigma"/> times the
    /// channel's sky noise. Under the depth rule no single pixel decides it, which is the point of that rule (#2309): a
    /// frame whose deepest hole lifts its median past the threshold above its minimum is still stretched. A channel 0
    /// with no sky noise to measure is not judged here; <see cref="Image.MtfStretchParametersFromSkyNoise"/> refuses it.
    /// <para><b>What the depth's test does not read (#2336).</b> It reads how quiet the sky is and nothing of where the
    /// median stands in the range, which is the rule's own measure: a frame the depth rule has stretched carries its
    /// median at <see cref="AiNafnetInputs.TargetMedian"/> with depth times sigma near 0.19, so 0.125 or over means the
    /// frame is already where the training frames are. The cost is a frame whose noise is no longer its own: one that
    /// was denoised, or stretched and is quiet, reads as linear and is stretched, and its black point then lies close
    /// under its sky, where real dark structure can fall beneath it and be clipped. No model with a depth in its
    /// contract ships until a guard on what falls under the black point is measured and in.</para></remarks>
    internal static (bool Applied, float[]? OrigMin, double[]? Balances) InputStretchParameters(Image input, BitMatrix? absent, double? blackPointSigma)
        => InputStretchParameters(input, absent, blackPointSigma, blackPointQuantile: null);

    /// <summary>
    /// <see cref="InputStretchParameters(Image, BitMatrix?, double?)"/> with the third rule beside the depth and the
    /// minimum: with <paramref name="blackPointQuantile"/> each channel's black point is that quantile of its measured
    /// pixels (<see cref="Image.MtfStretchParametersFromQuantile"/>, #2309, R11).
    /// <para><b>Both together: the depth, bounded by the quantile</b> (#2870). Each channel's black point is the depth's,
    /// unless the quantile less <see cref="BlackPointBoundMarginSigma"/> sky sigma lies lower, and then that, each with its own
    /// balance, so the sky's median lands on <see cref="AiNafnetInputs.TargetMedian"/> either way. The depth alone puts the black point
    /// <paramref name="blackPointSigma"/> sky sigma under the median whatever the frame holds below it: on a deep stack
    /// with a large gradient (a nebula field, a frame-filling galaxy, a vignetted corner) real dark sky lies further under
    /// the median than that and clips to zero, one channel at a time (green first, the quietest): on the training board's
    /// truths of 2026-12-21, 94 % of Running Chicken 2026-02-20's held zeros (the worst 95 % of its green), an LMC
    /// 2023-09-15 corner 83 %, Lagoon 2025-05-25 21 truths over 1 %, and the stretched photo under the same black point
    /// clipped as much. Bounded, fewer than the quantile's share of a channel's measured pixels fall under its black point,
    /// and a frame whose sky reaches no deeper than the depth keeps the depth's stretch to the bit.</para>
    /// <para><b>Why a margin under the quantile.</b> The quantile alone puts its whole share under the black point, and on a
    /// frame with one dark corner that share is all in the corner: at 1e-3 a Running Chicken 2026-02-20 truth there kept 3.9 %
    /// of its green at zero. A deeper quantile reaches the pits instead (Centaurus A's darkest 1e-5 lies 27 to 54 sky sigma
    /// down, against 5 at 1e-3), and one colour's black point then stands apart from the others, which the depth rule exists
    /// to prevent. 1e-3 less three sky sigma clips 2e-7 of Running Chicken's green and 1e-5 or less of the LMC, and leaves
    /// Centaurus A at the depth in every colour.</para>
    /// </summary>
    /// <remarks>The quantile's linearity test is the minimum's with the quantile in the minimum's place: channel 0's median
    /// above it, held against <see cref="AiNafnetInputs.StretchAutoDetectMedianThreshold"/>.</remarks>
    /// <summary>How far under the quantile, in sky sigma (<see cref="Image.TryEstimateSkyNoise"/>), a bounded depth's black
    /// point may go (#2870): the darkest region's own noise stands above it rather than across it. Part of the bounded rule
    /// as a contract states it (a depth and a quantile together), so another value is another rule and needs a contract
    /// field of its own before it changes.</summary>
    internal const double BlackPointBoundMarginSigma = 3.0;

    internal static (bool Applied, float[]? OrigMin, double[]? Balances) InputStretchParameters(Image input, BitMatrix? absent, double? blackPointSigma,
        double? blackPointQuantile)
    {
        var needs = blackPointSigma is { } gateDepth ? NeedsStretch(input, absent, gateDepth)
            : blackPointQuantile is { } gateQuantile ? input.QuantileAndShiftedMedian(0, gateQuantile, absent).ShiftedMedian < AiNafnetInputs.StretchAutoDetectMedianThreshold
            : NeedsStretch(input, absent);
        if (!needs)
        {
            // Already in (or near) the NAFNet training distribution; feed it verbatim and skip
            // the inverse round-trip. Critical for pre-stretched inputs (GHS/ABE), where the MTF
            // nonlinearity near saturation amplifies per-channel noise around bright stars.
            return (false, null, null);
        }
        var (origMin, balances) = blackPointSigma is { } depth
            ? input.MtfStretchParametersFromSkyNoise(AiNafnetInputs.TargetMedian, depth, absent)
            : blackPointQuantile is { } quantile
                ? input.MtfStretchParametersFromQuantile(AiNafnetInputs.TargetMedian, quantile, absent)
                : input.MtfStretchParameters(AiNafnetInputs.TargetMedian, absent);
        if (blackPointSigma is { } boundedDepth && blackPointQuantile is { } bound)
        {
            // The depth bounded by the quantile less BlackPointBoundMarginSigma sky sigma: a channel whose bound lies under the
            // depth's black point takes the bound, and the balance that maps its median, as far above the bound, to the target.
            // The depth rule's black point is its median less the depth in sky sigma, so the median is read back from it.
            var (quantileMin, _) = input.MtfStretchParametersFromQuantile(AiNafnetInputs.TargetMedian, bound, absent);
            float[] min = [.. origMin];
            double[] bal = [.. balances];
            for (var c = 0; c < min.Length; c++)
            {
                if (!input.TryEstimateSkyNoise(c, absent, out var sigma))
                {
                    continue;
                }
                var floor = quantileMin[c] - (BlackPointBoundMarginSigma * sigma);
                if (floor < min[c])
                {
                    var median = min[c] + (boundedDepth * sigma);
                    (min[c], bal[c]) = ((float)floor, Image.MidtonesBalanceFor(median - floor, AiNafnetInputs.TargetMedian));
                }
            }
            return (true, min, bal);
        }
        return (true, origMin, balances);
    }

    /// <summary>
    /// SAS Pro auto-detect: an input with median(channel0 - min) below
    /// <see cref="AiNafnetInputs.StretchAutoDetectMedianThreshold"/> is
    /// "linear-ish" and needs MtfStretch; anything above is presumed
    /// already-stretched and the round-trip is skipped. Measured over covered
    /// pixels only (<paramref name="absent"/> is the canvas ring), through the
    /// same <see cref="Image.MinAndShiftedMedian"/> the stretch reads, and an
    /// all-NaN or empty channel still answers "stretch".
    /// </summary>
    private static bool NeedsStretch(Image input, BitMatrix? absent)
        => input.MinAndShiftedMedian(0, absent).ShiftedMedian < AiNafnetInputs.StretchAutoDetectMedianThreshold;

    /// <summary>
    /// <see cref="NeedsStretch(Image, BitMatrix?)"/> under the depth rule: channel 0's median stands
    /// <paramref name="blackPointSigma"/> sky-noise sigma above its black point, and that height is what is held against
    /// <see cref="AiNafnetInputs.StretchAutoDetectMedianThreshold"/>. A channel with no sky noise to measure answers
    /// "stretch", so the refusal comes from the stretch itself and names the channel.
    /// </summary>
    private static bool NeedsStretch(Image input, BitMatrix? absent, double blackPointSigma)
        => !input.TryEstimateSkyNoise(0, absent, out var sigma)
            || blackPointSigma * sigma < AiNafnetInputs.StretchAutoDetectMedianThreshold;

    private static void ValidateChannels(int sourceChannels, int modelChannels)
    {
        if (sourceChannels is not (1 or 3))
        {
            throw new NotSupportedException(
                $"ChunkedNafnetRunner requires 1 or 3 source channels, got {sourceChannels}.");
        }
        if (modelChannels is not (1 or 3))
        {
            throw new NotSupportedException(
                $"ChunkedNafnetRunner requires modelChannels 1 or 3, got {modelChannels}.");
        }
        if (sourceChannels == 3 && modelChannels == 1)
        {
            // We never need this: no model we run takes one channel for a
            // colour source. Reducing a 3-channel source to 1 (e.g. by
            // luminance) would silently lose chrominance and produce
            // surprising output.
            throw new NotSupportedException(
                "ChunkedNafnetRunner: cannot feed a 3-channel source to a 1-channel model -- " +
                "would require luminance reduction that loses chrominance information.");
        }
    }
}

/// <summary>
/// Per-call result + timing breakdown returned by <see cref="ChunkedNafnetRunner.Run"/>.
/// The enhancer that called the runner emits its own log line using these
/// values so individual enhancers retain their distinct log categories.
/// <see cref="StretchApplied"/> reflects the auto-detect decision: <c>true</c>
/// means the MtfStretch/MtfUnstretch round-trip ran; <c>false</c> means
/// the input was already in (or near) the NAFNet training distribution and
/// the source was fed to the network verbatim.
/// <see cref="ModelChannels"/> is what the model declared it wanted, which the
/// enhancers log beside the source channel count so the mono-tiling decision is
/// legible after the fact rather than inferred from a crash.
/// </summary>
public sealed record ChunkedNafnetResult(
    Image Output,
    int ChunkCount,
    int ModelChannels,
    long StretchMs,
    long PrepMs,
    long InferMs,
    long StitchMs,
    long UnstretchMs,
    long TotalMs,
    bool StretchApplied);

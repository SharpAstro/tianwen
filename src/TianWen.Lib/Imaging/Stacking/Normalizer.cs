using System;
using System.Buffers;
using TianWen.Lib.Geometry;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using static TianWen.Lib.Stat.StatisticsHelper;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Per-frame stats needed to normalize an image to a common median: the additive floor and the
/// median pixel value per channel. SetiAstro's <c>normalize_images</c> uses a single luma-weighted
/// median + min; ours splits per-channel because downstream consumers (the integrator) operate
/// per-channel anyway and a per-channel normalization preserves colour balance more faithfully
/// than scaling all channels by a single luma-derived scalar.
/// </summary>
/// <param name="PerChannelFloor">
/// The additive anchor per channel: the value that maps to zero. This is the frame's
/// <see cref="Image.Pedestal"/> (the calibrated zero, which every frame of a group shares), NOT the
/// frame's minimum pixel. It used to be the minimum, and that made the gain of every frame and
/// channel a function of whatever its single most negative pixel happened to be: a hot pixel, a
/// cosmic ray, a flat that reaches zero in a corner (the calibrator divides by
/// <c>max(flat, epsilon)</c> and makes a spike of ~1e9), or a demosaic overshoot beside a saturated
/// star. Measured across one 89-frame session (SV605CC, 30 s): with the AHD debayer the red
/// channel's gain wandered by x3.7 from frame to frame, green by x2.3 and blue by x3.0, each
/// channel independently; with MHC a single flat-edge spike put the min at -1e9 and mapped every
/// pixel of every frame onto the target to within a few float ulps, so the star layer integrated
/// to a constant. Frames entering a stack with random per-channel gains is a photometric error the
/// rejector then acts on, and it is what a colour calibration downstream cannot undo.
/// </param>
/// <param name="PerChannelMedian">Median pixel value per channel (50th percentile).</param>
public sealed record NormalizationStats(float[] PerChannelFloor, float[] PerChannelMedian);

/// <summary>
/// Per-frame intensity normalization. Transforms each input pixel as
/// <c>out = (in - floor) * (target / (median - floor))</c> so that, after normalization, the
/// frame's zero sits at zero and its median lands at <paramref name="targetMedian"/>
/// (typically 0.5 for [0, 1] float data, or the reference frame's median). This makes frames at
/// different transparency / sky brightness comparable for stack rejection + combine. The floor is
/// the frame's pedestal, so the only per-frame quantity in the map is the sky median: the gain of a
/// frame follows its sky and nothing else (see <see cref="NormalizationStats"/> for what anchoring
/// on the minimum did instead).
/// <para>
/// Per-channel: each channel uses its own median. For mono / raw-Bayer (1 channel), this matches a
/// luma-based normalizer exactly. For true RGB, it preserves channel balance better than a single
/// luma-weighted scalar would.
/// </para>
/// </summary>
public static class Normalizer
{
    /// <summary>
    /// Computes <see cref="NormalizationStats"/> for an image: the pedestal as the per-channel
    /// floor, and the per-channel median. Median via quickselect
    /// (<see cref="StatisticsHelper.MedianFast(System.Span{float})"/>) on an ArrayPool-rented
    /// copy: O(n) instead of O(n log n) and zero long-lived allocations. Channels run in parallel.
    /// For a 3008^2 channel this is ~150 ms per channel (was ~1.5-2 s with sort-based path on the
    /// same hardware) -- benchmarked on the stacking-pipeline hot path where the call runs once per
    /// warped frame.
    /// </summary>
    public static NormalizationStats ComputeStats(Image image)
    {
        var c = image.ChannelCount;
        var floors = new float[c];
        var medians = new float[c];
        Array.Fill(floors, image.Pedestal);

        // Parallel across channels: 3 in the typical RGB case, so this is
        // mostly a wash on bigger machines, but free with Parallel.For and
        // matters on the 2- and 1-channel paths via cache-locality.
        Parallel.For(0, c, ch =>
        {
            var channel = image.GetChannelArray(ch);
            var span = MemoryMarshal.CreateReadOnlySpan(ref channel[0, 0], channel.Length);

            // Rent rather than allocate: a 3008^2 channel is 36 MB, and 244 frames x 3
            // channels is ~26 GB of churn the GC would otherwise have to collect. The pool
            // returns oversize buffers, so slice to the valid count.
            using var buf = ArrayPoolHelper.Rent<float>(span.Length);
            var n = CompactFinite(span, buf.AsSpan(), out _);
            medians[ch] = n == 0 ? floors[ch] : MedianFast(buf.AsSpan(0, n));
        });

        return new NormalizationStats(floors, medians);
    }

    /// <summary>
    /// Box-restricted overload of <see cref="ComputeStats(Image)"/>. Takes the median only over
    /// pixels inside <paramref name="box"/>, ignoring NaN. Used by the stacking pipeline to compute
    /// per-frame stats over the geometric intersection of all warped frames' footprints on the
    /// canvas (the rotated-quad-intersection AABB), so a frame's median is read where every frame
    /// has data rather than being pulled by its own NaN edge regions.
    /// <para>
    /// Falls back to whole-image stats if <paramref name="box"/> is empty
    /// (intersection was disjoint) or clamps to image bounds.
    /// </para>
    /// </summary>
    public static NormalizationStats ComputeStats(Image image, PixelRect box)
    {
        var x0 = Math.Max(0, box.X);
        var y0 = Math.Max(0, box.Y);
        var x1 = Math.Min(image.Width,  box.Right);
        var y1 = Math.Min(image.Height, box.Bottom);
        if (x1 <= x0 || y1 <= y0) return ComputeStats(image);

        var c = image.ChannelCount;
        var floors = new float[c];
        var medians = new float[c];
        Array.Fill(floors, image.Pedestal);
        var count = (x1 - x0) * (y1 - y0);
        var width = image.Width;

        Parallel.For(0, c, ch =>
        {
            var channel = image.GetChannelArray(ch);
            var flat = MemoryMarshal.CreateReadOnlySpan(ref channel[0, 0], channel.Length);

            // Rented from the pool to avoid 3-channel x N-frame GC churn on the stacking hot
            // path. A box row is contiguous, so the compaction runs row by row straight into the
            // scratch with flat indexing instead of channel[y, x].
            using var buf = ArrayPoolHelper.Rent<float>(count);
            var n = 0;
            for (var y = y0; y < y1; y++)
            {
                var row = flat.Slice(y * width + x0, x1 - x0);
                n += CompactFinite(row, buf.AsSpan(n), out _);
            }
            // An all-NaN box has no median; the floor stands in, and the scale then falls back
            // to identity in ComputeScale.
            medians[ch] = n == 0 ? floors[ch] : MedianFast(buf.AsSpan(0, n));
        });

        return new NormalizationStats(floors, medians);
    }

    /// <summary>
    /// Whole-frame normalize. Returns a new <see cref="Image"/> with
    /// per-channel <c>(pixel - floor) * (target / (median - floor))</c>.
    /// </summary>
    /// <exception cref="ArgumentException">Stats array lengths don't match
    /// the image's channel count.</exception>
    public static Image Apply(Image image, NormalizationStats stats, float targetMedian)
    {
        var c = image.ChannelCount;
        if (stats.PerChannelFloor.Length != c || stats.PerChannelMedian.Length != c)
        {
            throw new ArgumentException(
                $"Stats arrays must have length ChannelCount ({c}); got Floor={stats.PerChannelFloor.Length}, Median={stats.PerChannelMedian.Length}.",
                nameof(stats));
        }

        var dst = Image.CreateChannelData(c, image.Height, image.Width);
        for (var ch = 0; ch < c; ch++)
        {
            var scale = ComputeScale(stats.PerChannelMedian[ch], stats.PerChannelFloor[ch], targetMedian);
            var srcChannel = image.GetChannelArray(ch);
            var srcSpan = MemoryMarshal.CreateReadOnlySpan(ref srcChannel[0, 0], srcChannel.Length);
            var dstSpan = MemoryMarshal.CreateSpan(ref dst[ch][0, 0], dst[ch].Length);
            NormalizeVec(srcSpan, stats.PerChannelFloor[ch], scale, dstSpan);
        }

        // The pedestal has been mapped to zero, so the result carries none.
        return new Image(dst, BitDepth.Float32, image.MaxValue, 0f, 0f, image.ImageMeta);
    }

    /// <summary>
    /// Tile-mode normalization: applies the per-channel transform to a
    /// row-major tile slice. Used by the Phase 8 tile-pipelined integrator
    /// so no full normalized image ever materialises.
    /// </summary>
    public static void ApplyTile(
        ReadOnlySpan<float> src,
        int channel,
        NormalizationStats stats,
        float targetMedian,
        Span<float> dst)
    {
        if (src.Length != dst.Length)
        {
            throw new ArgumentException($"src/dst length mismatch: {src.Length} vs {dst.Length}.", nameof(dst));
        }
        if ((uint)channel >= (uint)stats.PerChannelFloor.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(channel), $"Channel {channel} out of range (stats has {stats.PerChannelFloor.Length}).");
        }

        var floor = stats.PerChannelFloor[channel];
        var scale = ComputeScale(stats.PerChannelMedian[channel], floor, targetMedian);
        NormalizeVec(src, floor, scale, dst);
    }

    /// <summary>
    /// The multiplicative term of the map, shared by every consumer that applies the stats itself
    /// (the in-RAM and streaming integrators keep per-frame scalars rather than a normalized copy).
    /// </summary>
    public static float ComputeScale(float median, float floor, float targetMedian)
    {
        // out = (in - floor) * scale, with the median mapping to targetMedian:
        // targetMedian = (median - floor) * scale -> scale = targetMedian / (median - floor).
        // A median at or below the floor has no sky to normalize on; identity, never a division.
        var denom = median - floor;
        return denom > 0f ? targetMedian / denom : 1f;
    }

    /// <summary><see cref="ComputeScale"/> for every channel of <paramref name="stats"/>.</summary>
    internal static float[] ComputeScales(NormalizationStats stats, float targetMedian)
    {
        var scales = new float[stats.PerChannelMedian.Length];
        for (var c = 0; c < scales.Length; c++)
        {
            scales[c] = ComputeScale(stats.PerChannelMedian[c], stats.PerChannelFloor[c], targetMedian);
        }
        return scales;
    }

    private static void NormalizeVec(ReadOnlySpan<float> src, float floor, float scale, Span<float> dst)
    {
        var width = Vector<float>.Count;
        var floorVec = new Vector<float>(floor);
        var scaleVec = new Vector<float>(scale);

        var i = 0;
        for (; i <= src.Length - width; i += width)
        {
            var v = new Vector<float>(src[i..]);
            ((v - floorVec) * scaleVec).CopyTo(dst[i..]);
        }
        for (; i < src.Length; i++)
        {
            dst[i] = (src[i] - floor) * scale;
        }
    }

    /// <summary>
    /// Per-CFA-colour <see cref="NormalizationStats"/>: the drizzle-path counterpart of the
    /// per-channel stats every debayered strategy already takes. A debayered frame has
    /// <c>ChannelCount == 3</c>, so <see cref="ComputeStats(Image)"/>'s per-channel loop already
    /// normalises R, G and B independently; a raw Bayer plane is <c>ChannelCount == 1</c> (three
    /// colours sharing one array), so the same independence needs a per-colour traversal instead of
    /// a per-channel one. <see cref="Green"/> is the pooled statistic over BOTH green phases (G1 and
    /// G2 together), matching <see cref="CfaChannel.Green"/>'s own definition -- not the mean of two
    /// half-plane statistics.
    /// </summary>
    public sealed record CfaNormalizationStats(NormalizationStats Red, NormalizationStats Green, NormalizationStats Blue);

    /// <summary>
    /// Computes <see cref="CfaNormalizationStats"/> for a raw (pre-debayer) Bayer mosaic: the
    /// pedestal as each colour's floor (same anchor <see cref="ComputeStats(Image)"/> uses -- never
    /// a pixel statistic, see the class remarks above), and each colour's own median via quickselect
    /// (<see cref="StatisticsHelper.MedianFast(Span{float})"/>, the same exact-median primitive
    /// <see cref="ComputeStats(Image)"/> uses, not the coarser histogram-binned median
    /// <see cref="Image.Statistics"/> returns). The traversal itself -- which photosites belong to
    /// which colour -- is NOT hand-rolled here: it reuses <see cref="Image.CfaPhaseStarts"/> /
    /// <see cref="Image.CfaStep"/>, the exact primitive <see cref="Image.Histogram"/> and
    /// <see cref="StretchSolver.CollectPerChannelStats"/> already walk a mosaic with, so a colour's
    /// stats come from its own photosites and nothing else -- no <see cref="Image.SplitBayerChannels"/>
    /// copy. Colours run in parallel, mirroring <see cref="ComputeStats(Image)"/>'s per-channel
    /// parallelism.
    /// </summary>
    public static CfaNormalizationStats ComputeCfaStats(Image image)
    {
        if (!image.IsCfaMosaic)
        {
            throw new ArgumentException(
                $"ComputeCfaStats requires a single-channel Bayer CFA mosaic; got {image.ChannelCount} "
                    + $"channel(s), {image.ImageMeta.SensorType}.",
                nameof(image));
        }

        var results = new NormalizationStats[3];
        Parallel.For(0, 3, i => results[i] = ComputeCfaChannelStats(image, (CfaChannel)i));
        return new CfaNormalizationStats(results[0], results[1], results[2]);
    }

    private static NormalizationStats ComputeCfaChannelStats(Image image, CfaChannel cfa)
    {
        var width = image.Width;
        var height = image.Height;
        var channel = image.GetChannelArray(0);
        var flat = MemoryMarshal.CreateReadOnlySpan(ref channel[0, 0], channel.Length);

        Span<(int Row, int Col)> phaseStarts = stackalloc (int Row, int Col)[2];
        var phaseCount = image.CfaPhaseStarts(cfa, phaseStarts);
        var step = Image.CfaStep(cfa, 1);

        // Upper bound on sample count: green visits two phases, red/blue one, each at up to
        // ceil(h/2) x ceil(w/2) photosites. Renting the green-sized bound for every colour keeps
        // this a single ArrayPool call regardless of which colour is being gathered.
        var maxSamples = phaseCount * ((height + 1) / 2) * ((width + 1) / 2);
        using var buf = ArrayPoolHelper.Rent<float>(Math.Max(1, maxSamples));
        var n = 0;
        for (var phase = 0; phase < phaseCount; phase++)
        {
            var (rowStart, colStart) = phaseStarts[phase];
            for (var h = rowStart; h < height; h += step)
            {
                var row = flat.Slice(h * width, width);
                for (var w = colStart; w < width; w += step)
                {
                    // NaN only, exactly as ComputeStats' CompactFinite has it, so both paths
                    // rank the same samples. CompactFinite keeps infinities despite its name, and
                    // a median ranks one like any bright outlier. NormalizerCfaTests pins the
                    // agreement, infinities included.
                    var v = row[w];
                    if (!float.IsNaN(v))
                    {
                        buf[n++] = v;
                    }
                }
            }
        }

        var median = n == 0 ? image.Pedestal : MedianFast(buf.AsSpan(0, n));
        return new NormalizationStats([image.Pedestal], [median]);
    }

    /// <summary>
    /// Per-CFA-colour whole-frame normalize: the drizzle-path counterpart of <see cref="Apply"/>.
    /// Each of Red, Green and Blue is mapped onto <paramref name="targetMedian"/> independently
    /// using its OWN <see cref="NormalizationStats"/> (from <see cref="ComputeCfaStats"/>), so a
    /// per-colour sky drift (e.g. a transparency change that reddens or blues the background across
    /// a session) is removed the same way <see cref="Apply"/> removes a whole-frame trend -- a single
    /// frame-wide scalar cannot follow that, since it is dominated by whichever colour has the most
    /// photosites (green, at 2x red or blue). Reuses <see cref="Image.CfaPhaseStarts"/> /
    /// <see cref="Image.CfaStep"/> for the write-back traversal, same as the stats gather above.
    /// </summary>
    public static Image ApplyCfa(Image image, CfaNormalizationStats stats, float targetMedian)
    {
        if (!image.IsCfaMosaic)
        {
            throw new ArgumentException(
                $"ApplyCfa requires a single-channel Bayer CFA mosaic; got {image.ChannelCount} "
                    + $"channel(s), {image.ImageMeta.SensorType}.",
                nameof(image));
        }

        var srcChannel = image.GetChannelArray(0);
        var dst = Image.CreateChannelData(1, image.Height, image.Width);
        ApplyCfaColours(image, srcChannel, dst[0], stats, targetMedian);

        // The pedestal has been mapped to zero per colour, so the result carries none -- same
        // post-condition as Apply.
        return new Image(dst, BitDepth.Float32, image.MaxValue, 0f, 0f, image.ImageMeta);
    }

    /// <summary>
    /// <see cref="ApplyCfa"/> written into <paramref name="image"/>'s own plane: the same arithmetic,
    /// bit for bit, with no destination plane allocated.
    /// </summary>
    /// <remarks>
    /// <para><b>Frame ownership: convention 4, a CONSUMED input</b> (see the remarks on
    /// <see cref="Image"/>). The result is a new <see cref="Image"/> over the very same array, and
    /// <paramref name="image"/> must not be read again: its pixels are now normalised while its labels
    /// still describe the calibrated frame. For a caller that OWNS the frame and keeps only the
    /// normalised one, which is <see cref="TilePipelinedDrizzleStrategy"/> caching every calibrated
    /// frame for the whole run: the copy there was a whole plane per frame (about 36 MB at 3008
    /// squared), garbage the moment the normalised frame replaced the calibrated one.
    /// <see cref="DrizzleStrategy"/> writes neither: it reads each frame once a pass, and puts every
    /// photosite on the level as it deposits it (<see cref="OntoTheLevel"/>).</para>
    /// <para>In place is safe because the colours are disjoint photosites and each write reads only
    /// the photosite it replaces, after the statistics were taken.</para>
    /// <para>The channel's buffer is deliberately NOT carried onto the result, as in
    /// <see cref="Image.ScaleFloatValuesToUnitInPlace"/>: release responsibility stays with the
    /// consumed original, and carrying the ref would double-release a refcount-1 buffer.</para>
    /// <para>Internal on purpose: a consuming call on a public package surface is a way to corrupt a
    /// caller's frame silently, and the one caller that owns its frames is in this assembly.</para>
    /// </remarks>
    internal static Image ApplyCfaInPlace(Image image, CfaNormalizationStats stats, float targetMedian)
    {
        if (!image.IsCfaMosaic)
        {
            throw new ArgumentException(
                $"ApplyCfaInPlace requires a single-channel Bayer CFA mosaic; got {image.ChannelCount} "
                    + $"channel(s), {image.ImageMeta.SensorType}.",
                nameof(image));
        }

        var plane = image.GetChannelArray(0);
        ApplyCfaColours(image, plane, plane, stats, targetMedian);

        return new Image([plane], BitDepth.Float32, image.MaxValue, 0f, 0f, image.ImageMeta);
    }

    /// <summary>
    /// The per-colour write behind <see cref="ApplyCfa"/> and <see cref="ApplyCfaInPlace"/>;
    /// <paramref name="src"/> and <paramref name="dst"/> may be the same array.
    /// </summary>
    private static void ApplyCfaColours(Image image, float[,] src, float[,] dst, CfaNormalizationStats stats, float targetMedian)
    {
        var width = image.Width;
        var height = image.Height;
        var srcFlat = MemoryMarshal.CreateReadOnlySpan(ref src[0, 0], src.Length);
        var dstFlat = MemoryMarshal.CreateSpan(ref dst[0, 0], dst.Length);

        ApplyCfaChannel(image, CfaChannel.Red, srcFlat, dstFlat, width, height, stats.Red, targetMedian);
        ApplyCfaChannel(image, CfaChannel.Green, srcFlat, dstFlat, width, height, stats.Green, targetMedian);
        ApplyCfaChannel(image, CfaChannel.Blue, srcFlat, dstFlat, width, height, stats.Blue, targetMedian);
    }

    private static void ApplyCfaChannel(
        Image image, CfaChannel cfa, ReadOnlySpan<float> src, Span<float> dst,
        int width, int height, NormalizationStats stats, float targetMedian)
    {
        var floor = stats.PerChannelFloor[0];
        WriteCfaChannel(image, cfa, src, dst, width, height, floor, ComputeScale(stats.PerChannelMedian[0], floor, targetMedian));
    }

    /// <summary>
    /// Shifts each CFA colour's sky onto <paramref name="reference"/>'s: every photosite of a colour
    /// moves by that colour's median difference, so the frame's per-colour medians become the
    /// reference's while its scale, its pedestal and every star's excess over the sky stay exactly
    /// what they were. The unnormalised drizzle's counterpart of <see cref="ApplyCfa"/>; see
    /// <see cref="IntegrationOptions.DrizzleSkyReference"/> for why an unnormalised drizzle needs it.
    /// </summary>
    public static Image OffsetCfaToReference(Image image, CfaNormalizationStats stats, CfaNormalizationStats reference)
    {
        if (!image.IsCfaMosaic)
        {
            throw new ArgumentException(
                $"OffsetCfaToReference requires a single-channel Bayer CFA mosaic; got {image.ChannelCount} "
                    + $"channel(s), {image.ImageMeta.SensorType}.",
                nameof(image));
        }

        var dst = Image.CreateChannelData(1, image.Height, image.Width);
        OffsetCfaColours(image, image.GetChannelArray(0), dst[0], stats, reference);
        return new Image(dst, BitDepth.Float32, image.MaxValue, image.MinValue, image.Pedestal, image.ImageMeta);
    }

    /// <summary>
    /// <see cref="OffsetCfaToReference"/> written into <paramref name="image"/>'s own plane, bit for
    /// bit the same. <b>Consumes</b> <paramref name="image"/>, exactly as
    /// <see cref="ApplyCfaInPlace"/> does and for the same one caller.
    /// </summary>
    internal static Image OffsetCfaToReferenceInPlace(Image image, CfaNormalizationStats stats, CfaNormalizationStats reference)
    {
        if (!image.IsCfaMosaic)
        {
            throw new ArgumentException(
                $"OffsetCfaToReferenceInPlace requires a single-channel Bayer CFA mosaic; got {image.ChannelCount} "
                    + $"channel(s), {image.ImageMeta.SensorType}.",
                nameof(image));
        }

        var plane = image.GetChannelArray(0);
        OffsetCfaColours(image, plane, plane, stats, reference);
        return new Image([plane], BitDepth.Float32, image.MaxValue, image.MinValue, image.Pedestal, image.ImageMeta);
    }

    private static void OffsetCfaColours(Image image, float[,] src, float[,] dst, CfaNormalizationStats stats, CfaNormalizationStats reference)
    {
        var width = image.Width;
        var height = image.Height;
        var srcFlat = MemoryMarshal.CreateReadOnlySpan(ref src[0, 0], src.Length);
        var dstFlat = MemoryMarshal.CreateSpan(ref dst[0, 0], dst.Length);

        WriteCfaChannel(image, CfaChannel.Red, srcFlat, dstFlat, width, height,
            stats.Red.PerChannelMedian[0] - reference.Red.PerChannelMedian[0], 1f);
        WriteCfaChannel(image, CfaChannel.Green, srcFlat, dstFlat, width, height,
            stats.Green.PerChannelMedian[0] - reference.Green.PerChannelMedian[0], 1f);
        WriteCfaChannel(image, CfaChannel.Blue, srcFlat, dstFlat, width, height,
            stats.Blue.PerChannelMedian[0] - reference.Blue.PerChannelMedian[0], 1f);
    }

    /// <summary>The one traversal of a colour's photosites that writes: <c>dst = (src - subtract) * multiply</c>.</summary>
    private static void WriteCfaChannel(
        Image image, CfaChannel cfa, ReadOnlySpan<float> src, Span<float> dst,
        int width, int height, float subtract, float multiply)
    {
        Span<(int Row, int Col)> phaseStarts = stackalloc (int Row, int Col)[2];
        var phaseCount = image.CfaPhaseStarts(cfa, phaseStarts);
        var step = Image.CfaStep(cfa, 1);

        for (var phase = 0; phase < phaseCount; phase++)
        {
            var (rowStart, colStart) = phaseStarts[phase];
            for (var h = rowStart; h < height; h += step)
            {
                var rowOffset = h * width;
                for (var w = colStart; w < width; w += step)
                {
                    var idx = rowOffset + w;
                    dst[idx] = (src[idx] - subtract) * multiply;
                }
            }
        }
    }
}

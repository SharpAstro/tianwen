using System;
using TianWen.Lib.Geometry;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging;

public partial class Image
{
    /// <summary>
    /// Finds the offset and rotation between this image and another image by matching stars.
    /// </summary>
    /// <param name="other">Image to base rotation and offset on (i.e. reference image)</param>
    /// <param name="snrMin">Mininum signal to noise ratio to consider for stars</param>
    /// <param name="maxStars">Maximum number of stars to consider</param>
    /// <param name="maxRetries"></param>
    /// <param name="minStars">Mininum of stars required to find matching quads</param>
    /// <param name="quadTolerance">factor of how difference to consider quads matching.</param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    /// <remarks>
    /// Returns null if not enough stars are found or no match is found.
    /// Note that the returned offset is in the coordinate system of this image, so it can be used to align this image to the other image.
    /// Currently only images of same pixel scale are supported.
    /// </remarks>
    public async Task<Matrix3x2?> FindOffsetAndRotationAsync(Image other, int channel, int otherChannel, float snrMin = 20f, int maxStars = 500, int maxRetries = 2, int minStars = 24, float quadTolerance = 0.008f, CancellationToken cancellationToken = default)
    {
        // FindOffsetAndRotation needs minStars correspondences for a stable
        // affine fit; pass that all the way through so the retry loop terminates
        // as soon as we have enough.
        var starList1Task = FindStarsAsync(channel, snrMin, maxStars, minStars, maxRetries, cancellationToken: cancellationToken);
        var starList2Task = other.FindStarsAsync(otherChannel, snrMin, maxStars, minStars, maxRetries, cancellationToken: cancellationToken);

        var starLists = await Task.WhenAll(starList1Task, starList2Task);

        if (starLists[0].Count >= minStars && starLists[1].Count >= minStars)
        {
            using var sorted = new SortedStarList(starLists[0]);
            return await sorted.FindOffsetAndRotationAsync(starLists[1], minStars / 4, quadTolerance);
        }

        return null;
    }

    /// <summary>
    /// Transforms the image using the given 3x2 affine transformation matrix. The output image will be large enough to contain the entire transformed image. The pixel values are calculated using bilinear interpolation. Note that the transformation is applied in reverse order, so the inverse of the given matrix is used to calculate the source pixel for each destination pixel. This allows for correct handling of rotations and scaling. If the transformation is not invertible, an exception is thrown. Note that this method can be computationally expensive for large images or complex transformations, so it should be used with caution. Also note that this method does not perform any cropping or padding.
    /// </summary>
    /// <param name="transform"></param>
    /// <returns></returns>
    /// <exception cref="ArgumentException"></exception>
    public Task<Image> TransformAsync(in Matrix3x2 transform, CancellationToken cancellationToken = default)
    {
        if (transform.IsIdentity)
        {
            return Task.FromResult(this);
        }

        var (_, width, height) = Shape;
        var tl_p = Vector2.Transform(Vector2.Zero, transform);
        var tr_p = Vector2.Transform(new Vector2(width, 0), transform);
        var bl_p = Vector2.Transform(new Vector2(0, height), transform);
        var br_p = Vector2.Transform(new Vector2(width, height), transform);

        var top = MathF.Min(MathF.Min(tl_p.Y, tr_p.Y), MathF.Min(bl_p.Y, br_p.Y));
        var left = MathF.Min(MathF.Min(tl_p.X, tr_p.X), MathF.Min(bl_p.X, br_p.X));
        var bottom = MathF.Max(MathF.Max(tl_p.Y, tr_p.Y), MathF.Max(bl_p.Y, br_p.Y));
        var right = MathF.Max(MathF.Max(tl_p.X, tr_p.X), MathF.Max(bl_p.X, br_p.X));

        return DoTransformationAsync(transform, new Vector2(left, top), new Vector2(right, bottom), cancellationToken);
    }

    /// <summary>
    /// Warps this image into a fixed-size reference grid by inverse-mapping each
    /// output pixel through <paramref name="transform"/> and sampling the source
    /// via bilinear interpolation. Out-of-source-bounds output pixels are NaN.
    /// <para>
    /// Unlike <see cref="TransformAsync"/> (which sizes the output to contain
    /// the rotated source extents), this method's output is exactly
    /// <paramref name="refWidth"/> by <paramref name="refHeight"/>; required
    /// by the stacking integrator so every aligned frame samples the same
    /// reference grid and pixel index N maps to the same sky position across
    /// frames.
    /// </para>
    /// </summary>
    /// <param name="transform">Affine source -> reference mapping as returned
    /// by <see cref="FindOffsetAndRotationAsync"/>. The inverse is applied
    /// per output pixel.</param>
    /// <param name="refWidth">Output (reference grid) width in pixels.</param>
    /// <param name="refHeight">Output (reference grid) height in pixels.</param>
    /// <exception cref="ArgumentException"><paramref name="transform"/> is not invertible.</exception>
    public Task<Image> WarpToReferenceGridAsync(Matrix3x2 transform, int refWidth, int refHeight, CancellationToken cancellationToken = default)
        => WarpToReferenceGridAsync(transform, refWidth, refHeight, WarpInterpolation.Lanczos3Clamped, cancellationToken);

    /// <summary>
    /// <see cref="WarpToReferenceGridAsync(Matrix3x2, int, int, CancellationToken)"/> with the resampling
    /// kernel chosen: <see cref="WarpInterpolation.Lanczos3Clamped"/> is that method exactly (the default
    /// since 7.1) and keeps a 2 px star's width where <see cref="WarpInterpolation.Bilinear"/>, the
    /// kernel before it, adds up to a pixel of it in quadrature (the enum's remarks carry the measurement).
    /// </summary>
    public Task<Image> WarpToReferenceGridAsync(Matrix3x2 transform, int refWidth, int refHeight, WarpInterpolation interpolation, CancellationToken cancellationToken = default)
        => WarpToReferenceGridAsync(transform, refWidth, refHeight, interpolation, ChannelShifts.None, cancellationToken);

    /// <summary>
    /// The warp with each colour plane of a three-plane image placed on the reference colour first
    /// (<paramref name="shifts"/>, #1993): plane <c>c</c> is sampled through <see cref="ChannelShifts.Compose"/>, its own
    /// source-space translation then <paramref name="transform"/>. <see cref="ChannelShifts.None"/> is the warp above, bit for
    /// bit; an image that is not three planes ignores the shifts.
    /// </summary>
    public Task<Image> WarpToReferenceGridAsync(Matrix3x2 transform, int refWidth, int refHeight, WarpInterpolation interpolation, ChannelShifts shifts, CancellationToken cancellationToken = default)
        => WarpToReferenceGridAsync(LightPatches.InOnePiece(Width, Height, transform), refWidth, refHeight, interpolation, shifts, cancellationToken);

    /// <summary>
    /// The same for an image that may lie bent on the grid, as a light of a mosaic does (<see cref="LightPatches"/>): each small block of the grid is read through the patch that lies there. In one
    /// piece it is the warp above, bit for bit.
    /// </summary>
    internal async Task<Image> WarpToReferenceGridAsync(LightPatches place, int refWidth, int refHeight, WarpInterpolation interpolation, ChannelShifts shifts, CancellationToken cancellationToken = default)
    {
        if (LiesOnTheGrid(place, refWidth, refHeight, shifts))
        {
            return this;
        }
        var output = CreateChannelData(ChannelCount, refHeight, refWidth);
        await WarpIntoAsync(output, place, interpolation, shifts, cancellationToken);
        return new Image(output, BitDepth.Float32, MaxValue, MinValue, pedestal, MetaOnTheGrid);
    }

    /// <summary>
    /// The same in planes of the pool, for one who releases what comes back, and only of a picture that does not lie on the grid already (<see cref="LiesOnTheGrid"/>). This picture stays as it is, and
    /// its owner's.
    /// </summary>
    internal async Task<Image> WarpPooledAsync(LightPatches place, int refWidth, int refHeight, WarpInterpolation interpolation, ChannelShifts shifts, CancellationToken cancellationToken)
    {
        var output = RentPlanes(ChannelCount, refHeight, refWidth);
        await WarpIntoAsync(output, place, interpolation, shifts, cancellationToken);
        return OfRented(output, BitDepth.Float32, MaxValue, MinValue, pedestal, MetaOnTheGrid);
    }

    /// <summary>
    /// Whether a warp would have nothing to move, and hands back the very picture it was given. The reference frame in StackingPipeline
    /// is registered against itself with transform = Matrix3x2.Identity
    /// and the canvas grid is sized to the reference dims, so this
    /// is so once per group and avoids the per-pixel
    /// sample + NaN-bounds check that otherwise runs over the full
    /// canvas. Matches the precedent in TransformAsync where
    /// identity already short-circuits.
    /// </summary>
    internal bool LiesOnTheGrid(LightPatches place, int refWidth, int refHeight, ChannelShifts shifts)
        => (ChannelCount != 3 || shifts.IsZero) && place.Count <= 1 && place.Whole.IsIdentity && refWidth == Width && refHeight == Height;

    // The pixels sit on the reference grid then, not where the input's origin on its own stack's frame said: the card is dropped
    // (a caller that knows the reference's origin states it), never left stating a place the pixels no longer are (#2568). So is the area
    // every frame reaches, which is a rectangle of the input's own grid.
    private ImageMeta MetaOnTheGrid => imageMeta with { Alignment = null, StackSection = null };

    /// <summary>The warp itself, into <paramref name="output"/>, whose planes are of the grid's size and which it writes every sample of: NaN where the picture does not reach.</summary>
    private async Task WarpIntoAsync(float[][,] output, LightPatches place, WarpInterpolation interpolation, ChannelShifts shifts, CancellationToken cancellationToken)
    {
        var shifted = ChannelCount == 3 && !shifts.IsZero;
        var bent = place.Count > 1;
        var channelCount = ChannelCount;
        var srcW = Width;
        var srcH = Height;
        var (refHeight, refWidth) = (output[0].GetLength(0), output[0].GetLength(1));
        // How many columns and rows of the grid are read through one patch. A patch is four times as wide, so what it is off a little past its edge is not much more than within.
        const int Block = 32;
        var step = bent ? Block : refWidth;

        // Residency resolved once for the whole warp rather than once per destination pixel, and note
        // the rows run in PARALLEL: sampling by channel index had every worker re-checking, and against
        // an evicted image every worker would have raced into the rebuild.
        var srcPlanes = ResidentPlanes();

        for (var c = 0; c < channelCount; c++)
        {
            var channel = c;
            var dstChannel = output[channel];
            var srcPlane = srcPlanes[channel];
            var back = place.Back(shifted ? shifts : ChannelShifts.None, channel);
            // Null for every other kernel, and for a plane with no noise to set the root's scale by: the clamped kernel then, today's.
            var rooted = interpolation == WarpInterpolation.Lanczos3Rooted ? RootedPlane.TryCreate(this, channel, srcPlane) : null;
            var plainKernel = interpolation == WarpInterpolation.Lanczos3Rooted ? WarpInterpolation.Lanczos3Clamped : interpolation;
            // On the pool: the caller has its thread back while the rows are worked out.
            await Task.Run(() => ParallelFor.RunBands(refHeight, (firstRow, endRow) =>
            {
                // The source plane's flat view, once per band: a span cannot be captured by the lambda.
                var src = MemoryMarshal.CreateReadOnlySpan(ref srcPlane[0, 0], srcPlane.Length);
                for (var y = firstRow; y < endRow; y++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var dstRow = MemoryMarshal.CreateSpan(ref dstChannel[y, 0], refWidth);
                    for (var first = 0; first < refWidth; first += step)
                    {
                        var inverseTransform = back[bent ? place.NumberNear(new Vector2(first + (Block / 2), (y / Block * Block) + (Block / 2))) : 0];
                        var part = dstRow[first..Math.Min(first + step, refWidth)];
                        if (rooted is null)
                        {
                            WarpRow(src, srcW, srcH, inverseTransform, first, y, part, plainKernel);
                        }
                        else
                        {
                            rooted.WarpRow(srcW, srcH, inverseTransform, first, y, part);
                        }
                    }
                }
            }), cancellationToken);
        }
    }

    /// <summary>
    /// Warp just <paramref name="canvasRegion"/> (a sub-rectangle of the
    /// reference canvas) instead of the full canvas. Output is a new
    /// <see cref="Image"/> whose dimensions equal <c>canvasRegion.Width</c> x
    /// <c>canvasRegion.Height</c>; output pixel <c>(c, r)</c> corresponds to
    /// canvas pixel <c>(canvasRegion.X + c, canvasRegion.Y + r)</c>.
    /// Out-of-source-bounds output pixels are <see cref="float.NaN"/>.
    /// <para>
    /// Same inverse-mapped bilinear sampling as
    /// <see cref="WarpToReferenceGridAsync"/>, but the output never holds the
    /// full canvas in memory: used by
    /// <c>TilePipelinedStrategy</c> so peak RAM per frame is bounded by the
    /// strip size instead of the full canvas. <paramref name="canvasWidth"/>
    /// and <paramref name="canvasHeight"/> aren't strictly needed for the
    /// arithmetic (the inverse transform doesn't care about canvas bounds),
    /// but the strategy carries them through to keep the API parallel with
    /// <see cref="WarpToReferenceGridAsync"/>.
    /// </para>
    /// </summary>
    /// <param name="transform">Affine source -> canvas mapping.</param>
    /// <param name="canvasRegion">Sub-rectangle of the canvas to materialize.
    /// Must lie within <c>[0, canvasWidth) x [0, canvasHeight)</c>.</param>
    /// <param name="canvasWidth">Full canvas width (informational; bounds-checked
    /// against <paramref name="canvasRegion"/>).</param>
    /// <param name="canvasHeight">Full canvas height (informational; bounds-checked
    /// against <paramref name="canvasRegion"/>).</param>
    public Task<Image> WarpRegionAsync(
        Matrix3x2 transform,
        PixelRect canvasRegion,
        int canvasWidth,
        int canvasHeight,
        CancellationToken cancellationToken = default)
        => WarpRegionAsync(transform, canvasRegion, canvasWidth, canvasHeight, WarpInterpolation.Lanczos3Clamped, cancellationToken);

    /// <summary>The region warp with the resampling kernel chosen; see
    /// <see cref="WarpToReferenceGridAsync(Matrix3x2, int, int, WarpInterpolation, CancellationToken)"/>.</summary>
    public Task<Image> WarpRegionAsync(
        Matrix3x2 transform,
        PixelRect canvasRegion,
        int canvasWidth,
        int canvasHeight,
        WarpInterpolation interpolation,
        CancellationToken cancellationToken = default)
        => WarpRegionAsync(transform, canvasRegion, canvasWidth, canvasHeight, interpolation, ChannelShifts.None, cancellationToken);

    /// <summary>The region warp with each colour plane placed on the reference colour first; see
    /// <see cref="WarpToReferenceGridAsync(Matrix3x2, int, int, WarpInterpolation, ChannelShifts, CancellationToken)"/>.</summary>
    public async Task<Image> WarpRegionAsync(
        Matrix3x2 transform,
        PixelRect canvasRegion,
        int canvasWidth,
        int canvasHeight,
        WarpInterpolation interpolation,
        ChannelShifts shifts,
        CancellationToken cancellationToken = default)
    {
        // The root's scale and sky are a whole plane's: a caller that holds a strip would give each strip its own, and a seam.
        if (interpolation == WarpInterpolation.Lanczos3Rooted)
        {
            throw new ArgumentOutOfRangeException(nameof(interpolation), interpolation, "Lanczos3Rooted shifts whole frames, which the tile-pipelined strategy does not: choose another, such as --strategy Float16Staged (#2444).");
        }

        var shifted = ChannelCount == 3 && !shifts.IsZero;
        if (canvasRegion.X < 0 || canvasRegion.Y < 0
            || canvasRegion.Right > canvasWidth || canvasRegion.Bottom > canvasHeight
            || canvasRegion.Width <= 0 || canvasRegion.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(canvasRegion),
                $"Region {canvasRegion} out of canvas bounds [0,0)-({canvasWidth},{canvasHeight}).");
        }

        var channelCount = ChannelCount;
        var srcW = Width;
        var srcH = Height;
        var regionW = canvasRegion.Width;
        var regionH = canvasRegion.Height;
        var x0 = canvasRegion.X;
        var y0 = canvasRegion.Y;

        // Identity-skip fast path. Under identity, source coords equal
        // canvas coords; sampling collapses to a strided copy of the
        // source's [x0..x0+regionW, y0..y0+regionH] sub-rect into the
        // region-sized output. Pixels whose canvas position falls
        // outside the source remain NaN. The TilePipelined strategy
        // calls WarpRegionAsync once per strip per frame; under
        // identity (the reference frame's strips) that's `stripsTotal`
        // calls saved from the bilinear sampler.
        if (!shifted && transform.IsIdentity)
        {
            var copied = CreateChannelData(channelCount, regionH, regionW);
            // Intersect canvas region with source bounds. The reference
            // frame's source dims equal canvas dims, so fullyInside is
            // the common case and we can skip the NaN pre-fill pass.
            var copyX0 = Math.Max(0, x0);
            var copyY0 = Math.Max(0, y0);
            var copyX1 = Math.Min(srcW, x0 + regionW);
            var copyY1 = Math.Min(srcH, y0 + regionH);
            var fullyInside = copyX0 == x0 && copyY0 == y0
                && copyX1 == x0 + regionW && copyY1 == y0 + regionH;
            for (var c = 0; c < channelCount; c++)
            {
                var dst = copied[c];
                if (!fullyInside)
                {
                    // Vectorized fill -- Span<float>.Fill uses SIMD where
                    // available; a per-pixel loop here would dominate the
                    // fast path on big strips. CreateSpan over a float[,]
                    // is the in-house idiom (Image.Arithmetic.cs et al.).
                    MemoryMarshal.CreateSpan(ref dst[0, 0], dst.Length).Fill(float.NaN);
                }
                if (copyX1 > copyX0 && copyY1 > copyY0)
                {
                    var srcCh = GetChannelArray(c);
                    var rowLen = copyX1 - copyX0;
                    for (var sy = copyY0; sy < copyY1; sy++)
                    {
                        // Row-wise BlockCopy is faster than the scalar
                        // copy loop when rowLen is non-trivial.
                        var dstRow = MemoryMarshal.CreateSpan(ref dst[sy - y0, copyX0 - x0], rowLen);
                        var srcRow = MemoryMarshal.CreateSpan(ref srcCh[sy, copyX0], rowLen);
                        srcRow.CopyTo(dstRow);
                    }
                }
            }
            await Task.CompletedTask;
            return new Image(copied, BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta);
        }

        var inverses = InverseTransformsPerChannel(transform, shifts, shifted, channelCount);

        var output = CreateChannelData(channelCount, regionH, regionW);

        // Residency resolved once per operation, not once per sampled pixel.
        var regionPlanes = ResidentPlanes();

        for (var c = 0; c < channelCount; c++)
        {
            var channel = c;
            var dstChannel = output[channel];
            var srcPlane = regionPlanes[channel];
            var inverseTransform = inverses[channel];
            ParallelFor.RunBands(regionH, (firstRow, endRow) =>
            {
                var src = MemoryMarshal.CreateReadOnlySpan(ref srcPlane[0, 0], srcPlane.Length);
                for (var dy = firstRow; dy < endRow; dy++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    WarpRow(src, srcW, srcH, inverseTransform, x0, y0 + dy, MemoryMarshal.CreateSpan(ref dstChannel[dy, 0], regionW), interpolation);
                }
            });
        }

        // Yield to keep the public API async-shaped: the body is fully
        // synchronous after parallel.for completion, but returning a Task
        // keeps callers consistent with WarpToReferenceGridAsync.
        await Task.CompletedTask;
        return new Image(output, BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta);
    }

    /// <summary>
    /// The inverse of each plane's transform: the one <paramref name="transform"/> for every plane, or, when
    /// <paramref name="shifted"/>, each colour's own (<see cref="ChannelShifts.Compose"/>), whose inverse is that of the
    /// transform with the colour's translation after it.
    /// </summary>
    private static Matrix3x2[] InverseTransformsPerChannel(Matrix3x2 transform, ChannelShifts shifts, bool shifted, int channelCount)
    {
        var inverses = new Matrix3x2[channelCount];
        for (var c = 0; c < channelCount; c++)
        {
            var forChannel = shifted ? shifts.Compose(c, transform) : transform;
            if (!Matrix3x2.Invert(forChannel, out inverses[c]))
            {
                throw new ArgumentException("Transform is not invertible", nameof(transform));
            }
        }
        return inverses;
    }

    /// <summary>
    /// Some pixels side by side in row <paramref name="y"/> of a grid, from column <paramref name="x"/> on, each read where <paramref name="back"/> puts it in the
    /// source, by the kernel chosen; not a number where that is outside of it.
    /// </summary>
    private static void WarpRow(ReadOnlySpan<float> plane, int width, int height, Matrix3x2 back, int x, int y, Span<float> row, WarpInterpolation interpolation)
    {
        if (interpolation is WarpInterpolation.Lanczos3 or WarpInterpolation.Lanczos3Clamped)
        {
            LanczosRow.Fill(plane, width, height, back, x, y, row, interpolation == WarpInterpolation.Lanczos3 ? 1f : LanczosClampingThreshold);
            return;
        }

        for (var i = 0; i < row.Length; i++)
        {
            var at = Vector2.Transform(new Vector2(x + i, y), back);
            row[i] = at.X >= 0 && at.X < width && at.Y >= 0 && at.Y < height ? Sample(plane, width, height, at.X, at.Y, interpolation) : float.NaN;
        }
    }

    /// <summary>One source sample at a fractional position, by the kernel chosen. The caller has
    /// already checked the position lies inside the source, and holds the plane as a flat view taken
    /// once per row (see <see cref="SubpixelValue(ReadOnlySpan{float}, int, int, float, float)"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Sample(ReadOnlySpan<float> plane, int width, int height, float x, float y, WarpInterpolation interpolation)
        => interpolation switch
        {
            WarpInterpolation.Lanczos3 => Lanczos3Value(plane, width, height, x, y, clampThreshold: 1f),
            // The rooted kernel is the warp's own, on a plane it has rooted: a fold of taps has no such plane, so it is
            // refused where it is asked, never read as another kernel.
            WarpInterpolation.Lanczos3Rooted => throw new ArgumentOutOfRangeException(nameof(interpolation), interpolation, "Lanczos3Rooted is for still stacks, which warp whole frames (#2444)."),
            WarpInterpolation.Lanczos3Clamped => Lanczos3Value(plane, width, height, x, y, LanczosClampingThreshold),
            _ => SubpixelValue(plane, width, height, x, y),
        };

    /// <summary>
    /// The Lanczos clamping threshold: the ratio of negative-lobe to positive-lobe contribution above
    /// which the negative lobes are attenuated (PixInsight's rule, PCL <c>LanczosInterpolation</c>, used under the
    /// PixInsight Class Library License: NOTICE carries its acknowledgment and its text).
    /// PixInsight ships 0.3; this is 0.7, measured (2026-09-12, the sweep in the plan's R1 section):
    /// on a 2.12 px mono Gaussian at half phase the clamp at 0.3 lifts every star's skirt, 0.73 px of
    /// second-moment FWHM in quadrature (the half-maximum width is untouched at every threshold), and
    /// the widening falls to 0.30 at 0.5 and to nothing from 0.6 up, while the ring a per-plane spike
    /// draws stays at 0.7 to 0.8 percent of the peak through 0.7 and only then climbs (1.3 at 0.8,
    /// 3.9 at 0.9, 5.9 unclamped). 0.7 is the last value that is inert on a smooth profile and still
    /// bounds the ring. Not a knob, so the kernel means one thing; see
    /// <see cref="WarpInterpolation.Lanczos3Clamped"/>.
    /// </summary>
    internal const float LanczosClampingThreshold = 0.7f;

    /// <summary>
    /// Lanczos-3 resampling: the sinc kernel windowed to a = 3, six taps an axis about the position,
    /// weights normalised over the taps that exist (a tap outside the plane or on a NaN drops out), so
    /// a constant plane stays constant and an integer position returns the pixel exactly (the kernel
    /// is 1 at zero and 0 at every other integer). NaN where no tap is left, and where pixels without data take more than
    /// half of what its positive lobes weigh (<see cref="TooMuchIsLost"/>).
    /// <para>With a <paramref name="clampThreshold"/> below 1, the one part here that is not the textbook kernel:
    /// PixInsight's rule (PCL <c>LanczosInterpolation</c>), re-implemented from its source and credited in NOTICE
    /// with its licence. The weighted samples are summed by SIGN into a positive
    /// part (sp, wp) and a negative part (sn, wn, both stored as magnitudes); with r = sn / sp, a
    /// sample whose negative lobes outweigh its positive ones (r at or above 1) is the positive lobes
    /// alone, one above the threshold has its negative part scaled by 1 - ((r - t) / (1 - t))^2, and one
    /// below is the plain kernel. The sign is that of the weighted sample, as in PCL, so on
    /// non-negative data it is the lobe's sign; a sample with a negative tap is the plain kernel, since
    /// there the rule's denominator can vanish (a sky at zero with its noise read 1e17). Continuous in r,
    /// so no seam appears where the clamp starts. A threshold of 1 is the plain kernel. The public surface exposes ONE value,
    /// <see cref="LanczosClampingThreshold"/>; the parameter exists so the choice can be measured.</para>
    /// </summary>
    internal static float Lanczos3Value(float[,] plane, float x, float y, float clampThreshold = 1f)
    {
        var height = plane.GetLength(0);
        var width = plane.GetLength(1);
        if (height == 0 || width == 0)
        {
            return float.NaN;
        }

        return Lanczos3Value(MemoryMarshal.CreateReadOnlySpan(ref plane[0, 0], plane.Length), width, height, x, y, clampThreshold);
    }

    /// <summary>The whole number at or below <paramref name="place"/>, a place in a picture: what (int)MathF.Floor gives, which is a call to a function in a program made for any x64 processor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int WholeBelow(float place)
    {
        var whole = (int)place;
        return whole > place ? whole - 1 : whole;
    }

    /// <summary>
    /// <see cref="Lanczos3Value(float[,], float, float, float)"/> over a flat row-major view of the
    /// plane, which a loop sampling every destination pixel takes once per row rather than per sample.
    /// Thirty-six taps per destination pixel is the densest read in the library, and a <c>[sy, sx]</c>
    /// on a <c>float[,]</c> costs a multiply and two bounds checks per tap that a row slice pays once
    /// (<c>PlaneAccessBenchmarks.Lanczos3</c>).
    /// </summary>
    internal static float Lanczos3Value(ReadOnlySpan<float> flat, int width, int height, float x, float y, float clampThreshold = 1f)
    {
        var x0 = WholeBelow(x);
        var y0 = WholeBelow(y);
        Span<float> wx = stackalloc float[6];
        Span<float> wy = stackalloc float[6];
        Lanczos3Weights(x - x0, wx);
        Lanczos3Weights(y - y0, wy);

        // Positive and negative parts kept apart (sn and wn as magnitudes), which is the plain sum
        // sp - sn over wp - wn until the clamp scales the negative part.
        var sp = 0f;
        var wp = 0f;
        var sn = 0f;
        var wn = 0f;
        var taps = 0;
        var lost = 0f;
        var negative = false;
        for (var j = 0; j < 6; j++)
        {
            var sy = y0 - 2 + j;
            if (sy < 0 || sy >= height || wy[j] == 0f)
            {
                continue;
            }

            var row = flat.Slice(sy * width, width);
            for (var i = 0; i < 6; i++)
            {
                var sx = x0 - 2 + i;
                if (sx < 0 || sx >= width || wx[i] == 0f)
                {
                    continue;
                }

                var v = row[sx];
                var w = wx[i] * wy[j];
                if (float.IsNaN(v))
                {
                    lost += MathF.Max(w, 0f);
                    continue;
                }

                var s = w * v;
                taps++;
                negative |= v < 0f;
                if (s < 0f)
                {
                    sn -= s;
                    wn -= w;
                }
                else
                {
                    sp += s;
                    wp += w;
                }
            }
        }

        if (lost > 0f)
        {
            Span<float> weights = stackalloc float[36];
            for (var k = 0; k < 36; k++)
            {
                weights[k] = wx[k % 6] * wy[k / 6];
            }
            if (TooMuchIsLost(lost, weights))
            {
                return float.NaN;
            }
        }
        return Lanczos3Finish(sp, wp, sn, wn, taps, negative, clampThreshold);
    }

    /// <summary>
    /// Whether the pixels without data round a place take more than half of what the positive lobes of its kernel weigh, <paramref name="lost"/>
    /// of all of <paramref name="weights"/>: the place then has no data either, as under the bilinear warp whose nearest pixel has none.
    /// </summary>
    /// <remarks>
    /// What is left near the middle of a gap is the kernel's far lobes, a few hundredths each and half of them negative. Scaled up to one they
    /// draw their own noise many times over, and where only negative ones were left the clamped kernel's answer was zero: a mean of light
    /// frames had single pixels a quarter too dark round every place where one of them had no data (a droplet of dew on the sensor, #2573;
    /// a column that a flat says nothing of). A tap outside the plane is not lost: a frame's own edge is as it was, to the bit.
    /// </remarks>
    private static bool TooMuchIsLost(float lost, ReadOnlySpan<float> weights)
    {
        var all = 0f;
        foreach (var w in weights)
        {
            all += MathF.Max(w, 0f);
        }
        return lost > 0.5f * all;
    }

    // The value from the positive and negative parts of a Lanczos-3 sum, the clamp applied: Lanczos3Value's, and the
    // translate fold's (AccumulateTranslatedLanczos). The clamp is PixInsight's rule for NON-NEGATIVE data, where a weighted
    // sample's sign is its lobe's: a negative tap (a sky at zero with its noise, a dark-subtracted frame) puts a positive
    // lobe's weight into the negative part, and the clamped denominator wp - c wn can then come near zero, which read 1e17 on a
    // planetary fixture. A sample with a negative tap takes the plain kernel, sum over weight for any sign; one without is the
    // clamp exactly as before.
    private static float Lanczos3Finish(float sp, float wp, float sn, float wn, int taps, bool negative, float clampThreshold)
    {
        if (taps == 0)
        {
            return float.NaN;
        }

        if (clampThreshold < 1f && sn > 0f && !negative)
        {
            if (sp == 0f)
            {
                return 0f;
            }

            var r = sn / sp;
            if (r >= 1f)
            {
                return wp > 0f ? sp / wp : float.NaN;
            }

            if (r > clampThreshold)
            {
                r = (r - clampThreshold) / (1f - clampThreshold);
                var c = 1f - (r * r);
                sn *= c;
                wn *= c;
            }
        }

        var weight = wp - wn;
        return MathF.Abs(weight) > 1e-6f ? (sp - sn) / weight : float.NaN;
    }

    /// <summary>The Lanczos window with a = 3: sinc(t) times sinc(t / 3) for |t| under 3, else 0.
    /// Kept as the definition <see cref="Lanczos3Weights"/> is pinned against; not on the hot path.</summary>
    internal static float Lanczos3(float t)
    {
        if (t == 0f)
        {
            return 1f;
        }

        if (t <= -3f || t >= 3f)
        {
            return 0f;
        }

        var pt = MathF.PI * t;
        return 3f * MathF.Sin(pt) * MathF.Sin(pt / 3f) / (pt * pt);
    }

    /// <summary>cos and sin of <c>PI * (2 - i) / 3</c>, the per-tap constant of the angle addition below.</summary>
    private static ReadOnlySpan<double> TapCos => [-0.5, 0.5, 1.0, 0.5, -0.5, -1.0];

    private static ReadOnlySpan<double> TapSin =>
        [0.86602540378443865, 0.86602540378443865, 0.0, -0.86602540378443865, -0.86602540378443865, 0.0];

    /// <summary>
    /// The six weights of one axis for a sample whose fractional position is <paramref name="f"/> in
    /// [0, 1), taps at <c>t = f + 2 - i</c>.
    /// <para><b>Two trig calls, not twelve, and it is exact algebra rather than a table.</b> The taps of
    /// an axis share one fraction, so their sines are not six independent values:
    /// <c>sin(PI*t_i)</c> is <c>(-1)^i sin(PI*f)</c>, and <c>sin(PI*t_i/3)</c> is
    /// <c>sin(a)cos(PHI_i) + cos(a)sin(PHI_i)</c> for <c>a = PI*f/3</c> and a constant
    /// <c>PHI_i = PI*(2-i)/3</c>. Measured on x64, the twelve <c>MathF.Sin</c> calls the direct form
    /// made were 72 percent of <see cref="Lanczos3Value(ReadOnlySpan{float}, int, int, float, float, float)"/>
    /// at both a 4 MB and a 16 MB working set, and this runs the whole kernel at 1.9x
    /// (<c>docs/architecture/image-pipeline.md</c>, "How a plane is READ").</para>
    /// <para><b>In double, and that is required rather than cautious.</b> Two things cancel here. The
    /// angle addition's halves are both about 0.433 for the tap nearest the sample and cancel to about
    /// 1e-4, and <c>sin(PI*f)</c> for f near 1 sits on the sine's zero crossing, where the rounding of
    /// <c>PI*f</c> is the whole of the answer. Both are four digits float does not have to spare, and
    /// <c>1/(pt*pt)</c> turns the relative loss into an absolute error on a weight of about 1. In double
    /// the same four come out of sixteen: measured against a double reference over 10,001 fractions this
    /// is worst 3.0e-8 where the direct float form is 2.9e-7, so it is ten times NEARER the truth, not a
    /// trade.</para>
    /// <para><b>The tap offset must be formed in double too.</b> <c>f + 2 - i</c> with an int literal is
    /// float arithmetic that only widens on assignment, and <c>fl(f + 2)</c> rounds by up to half an ulp
    /// of 3. Sines taken from the exact fraction against a denominator taken from a rounded offset
    /// describe different sample positions and read as a 2.4e-3 weight error at the nearest tap. The
    /// direct form is immune only because it rounds both halves the same way.</para>
    /// </summary>
    internal static void Lanczos3Weights(float f, Span<float> w)
    {
        var sinPif = Math.Sin(Math.PI * f);
        var (sinA, cosA) = Math.SinCos(Math.PI * f / 3.0);
        for (var i = 0; i < 6; i++)
        {
            var t = (double)f + 2 - i;
            if (t == 0.0)
            {
                w[i] = 1f;
                continue;
            }

            if (t <= -3.0 || t >= 3.0)
            {
                w[i] = 0f;
                continue;
            }

            var s1 = (i & 1) == 0 ? sinPif : -sinPif;
            var s2 = (sinA * TapCos[i]) + (cosA * TapSin[i]);
            var pt = Math.PI * t;
            w[i] = (float)(3.0 * s1 * s2 / (pt * pt));
        }
    }

    private async Task<Image> DoTransformationAsync(Matrix3x2 transform, Vector2 tl, Vector2 br, CancellationToken cancellationToken = default)
    {
        var translated = transform * Matrix3x2.CreateTranslation(-tl);
        if (!Matrix3x2.Invert(translated, out var inverseTransform))
        {
            throw new ArgumentException("Transform is not invertible", nameof(transform));
        }

        var newWidth = (int)MathF.Ceiling(br.X - tl.X);
        var newHeight = (int)MathF.Ceiling(br.Y - tl.Y);

        var channelCount = ChannelCount;
        var width = Width;
        var height = Height;
        var transformedData = CreateChannelData(channelCount, newHeight, newWidth);

        // Residency resolved once per operation, not once per sampled pixel.
        var transformPlanes = ResidentPlanes();

        var parallelOptions = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = Environment.ProcessorCount * 4
        };

        for (var c = 0; c < channelCount; c++)
        {
            var channel = c;
            var dstChannel = transformedData[channel];
            var srcPlane = transformPlanes[channel];
            await Parallel.ForAsync(0, newHeight, parallelOptions, async (y, ct) => await Task.Run(() =>
            {
                var src = MemoryMarshal.CreateReadOnlySpan(ref srcPlane[0, 0], srcPlane.Length);
                var dstRow = MemoryMarshal.CreateSpan(ref dstChannel[y, 0], newWidth);
                for (var x = 0; x < newWidth; x++)
                {
                    var sourcePos = Vector2.Transform(new Vector2(x, y), inverseTransform);
                    dstRow[x] = sourcePos.X >= 0 && sourcePos.X < width && sourcePos.Y >= 0 && sourcePos.Y < height
                        ? SubpixelValue(src, width, height, sourcePos.X, sourcePos.Y)
                        : float.NaN;
                }

                return ValueTask.CompletedTask;
            }, ct));
        }

        return new Image(transformedData, BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta);
    }

    /// <summary>
    /// One sample for a planetary accumulate, by the kernel chosen. Bilinear goes through <see cref="SubpixelValue(float[,], float, float)"/>
    /// exactly as before, its own rule for the plane's edge included, so a bilinear stack is unchanged to the bit. Any
    /// other kernel samples only a position inside the plane (NaN outside, which the accumulate skips).
    /// </summary>
    /// <remarks>
    /// Why the kernel matters there: a stack of frames resampled bilinearly at sub-pixel phases spread evenly is, on
    /// average, convolved with the bilinear kernel's triangle, whose transfer is sinc squared an axis: 0.81 at 0.25 cycles a
    /// pixel and 0.41 at Nyquist, where Lanczos-3's stays at 1.0 to 0.3 cycles a pixel (docs/plans/planetary-restoration.md,
    /// R5 part 3).
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float AccumulateSample(float[,] plane, float x, float y, WarpInterpolation interpolation)
    {
        if (interpolation == WarpInterpolation.Lanczos3Rooted)
        {
            throw new ArgumentOutOfRangeException(nameof(interpolation), interpolation, "Lanczos3Rooted is for still stacks, which warp whole frames (#2444).");
        }

        if (interpolation == WarpInterpolation.Bilinear)
        {
            return SubpixelValue(plane, x, y);
        }

        var height = plane.GetLength(0);
        var width = plane.GetLength(1);
        return x >= 0 && x < width && y >= 0 && y < height
            ? Sample(MemoryMarshal.CreateReadOnlySpan(ref plane[0, 0], plane.Length), width, height, x, y, interpolation)
            : float.NaN;
    }

    /// <summary>
    /// Accumulates this image -- translated by (<paramref name="dx"/>, <paramref name="dy"/>) and scaled
    /// by <paramref name="weight"/> -- into caller-owned per-channel accumulators plus a shared per-pixel
    /// weight plane. For output pixel <c>(x, y)</c> it samples this image at <c>(x + dx, y + dy)</c> via
    /// the shared bilinear <see cref="SubpixelValue"/>; a pixel whose sample falls out of bounds (or whose
    /// neighbourhood is incomplete -> NaN) contributes nothing and its weight is not added, so the
    /// integrated edges stay unbiased. The output grid size is taken from <paramref name="weightAccum"/>.
    /// This is the translate-and-average kernel of the planetary global-align integrator (a pure
    /// translation; the per-AP mesh warp is a separate Phase 5 primitive). <paramref name="interpolation"/>
    /// other than bilinear samples by that kernel instead (<see cref="AccumulateSample"/>).
    /// </summary>
    internal void AccumulateTranslatedInto(float[][,] channelAccum, float[,] weightAccum, float dx, float dy, float weight,
        WarpInterpolation interpolation = WarpInterpolation.Bilinear)
    {
        var outH = weightAccum.GetLength(0);
        var outW = weightAccum.GetLength(1);
        var channels = ChannelCount;

        // Its fold sums the taps itself and would leave the root out without a word.
        if (interpolation == WarpInterpolation.Lanczos3Rooted)
        {
            throw new ArgumentOutOfRangeException(nameof(interpolation), interpolation, "Lanczos3Rooted is for still stacks (#2444).");
        }

        // Residency resolved once per operation, not once per sampled pixel.
        var planes = ResidentPlanes();

        if (interpolation != WarpInterpolation.Bilinear)
        {
            AccumulateTranslatedLanczos(planes, channelAccum, weightAccum, dx, dy, weight,
                interpolation == WarpInterpolation.Lanczos3Clamped ? LanczosClampingThreshold : 1f, interpolation);
            return;
        }

        // In bands of output rows: each pixel gathers from the frame into its own cell, so a band's pixels sum as they did in
        // one walk, bit for bit (ParallelFor.RunBands).
        ParallelFor.RunBands(outH, (yStart, yEnd) =>
        {
            Span<float> samples = stackalloc float[channels];
            for (var y = yStart; y < yEnd; y++)
            {
                var sy = y + dy;
                for (var x = 0; x < outW; x++)
                {
                    var sx = x + dx;

                    var ok = true;
                    for (var c = 0; c < channels; c++)
                    {
                        var v = AccumulateSample(planes[c], sx, sy, interpolation);
                        if (float.IsNaN(v))
                        {
                            ok = false;
                            break;
                        }

                        samples[c] = v;
                    }

                    if (!ok)
                    {
                        continue;
                    }

                    for (var c = 0; c < channels; c++)
                    {
                        channelAccum[c][y, x] += weight * samples[c];
                    }

                    weightAccum[y, x] += weight;
                }
            }
        });
    }

    // AccumulateTranslatedInto by Lanczos-3. A translation samples every output pixel at the same fractional phase, so the six
    // weights an axis are taken once for the frame, and a pixel whose 36 taps all lie inside the source reads them by row with no
    // bounds check; the taps, the NaN rule and the clamp are Lanczos3Value's, and the pixels near the edge go through it. The
    // phase is dx's own fraction, where a sample at x + dx rounded it a little differently at every x (in the seventh digit).
    // A planetary fold takes 36 taps a pixel where bilinear takes 4, and a live window folds every frame it shows
    // (RollingFoldBenchmarks).
    private void AccumulateTranslatedLanczos(float[][,] planes, float[][,] channelAccum, float[,] weightAccum, float dx, float dy, float weight,
        float clampThreshold, WarpInterpolation interpolation)
    {
        var outH = weightAccum.GetLength(0);
        var outW = weightAccum.GetLength(1);
        var (width, height, channels) = (Width, Height, ChannelCount);
        var (ix, iy) = ((int)MathF.Floor(dx), (int)MathF.Floor(dy));
        Span<float> wx = stackalloc float[6];
        Span<float> wy = stackalloc float[6];
        Lanczos3Weights(dx - ix, wx);
        Lanczos3Weights(dy - iy, wy);
        // An array, not a stackalloc: the bands below share it, and a lambda cannot capture a span.
        var w2 = new float[36];
        for (var j = 0; j < 6; j++)
        {
            for (var i = 0; i < 6; i++)
            {
                w2[(j * 6) + i] = wx[i] * wy[j];
            }
        }

        // Output pixels whose taps (x + ix - 2 to x + ix + 3) all lie in the source.
        var (xFrom, xTo) = (Math.Max(0, 2 - ix), Math.Min(outW - 1, width - 4 - ix));
        var (yFrom, yTo) = (Math.Max(0, 2 - iy), Math.Min(outH - 1, height - 4 - iy));
        // In bands of output rows, bit for bit as one walk (ParallelFor.RunBands).
        ParallelFor.RunBands(outH, (yStart, yEnd) =>
        {
            Span<float> samples = stackalloc float[channels];
            for (var y = yStart; y < yEnd; y++)
            {
                var rowInside = y >= yFrom && y <= yTo;
                for (var x = 0; x < outW; x++)
                {
                    var ok = true;
                    for (var c = 0; c < channels; c++)
                    {
                        var v = rowInside && x >= xFrom && x <= xTo
                            ? Lanczos3Interior(MemoryMarshal.CreateReadOnlySpan(ref planes[c][0, 0], planes[c].Length), width, x + ix - 2, y + iy - 2, w2, clampThreshold)
                            : AccumulateSample(planes[c], x + dx, y + dy, interpolation);
                        if (float.IsNaN(v))
                        {
                            ok = false;
                            break;
                        }
                        samples[c] = v;
                    }
                    if (!ok)
                    {
                        continue;
                    }
                    for (var c = 0; c < channels; c++)
                    {
                        channelAccum[c][y, x] += weight * samples[c];
                    }
                    weightAccum[y, x] += weight;
                }
            }
        });
    }

    // Lanczos3Value's sum over a 6 by 6 block whose corner (x0, y0) and every tap lie inside the plane, the weights given.
    private static float Lanczos3Interior(ReadOnlySpan<float> flat, int width, int x0, int y0, ReadOnlySpan<float> w2, float clampThreshold)
    {
        var sp = 0f;
        var wp = 0f;
        var sn = 0f;
        var wn = 0f;
        var taps = 0;
        var lost = 0f;
        var negative = false;
        for (var j = 0; j < 6; j++)
        {
            var row = flat.Slice(((y0 + j) * width) + x0, 6);
            var weights = w2.Slice(j * 6, 6);
            for (var i = 0; i < 6; i++)
            {
                var w = weights[i];
                var v = row[i];
                if (w == 0f)
                {
                    continue;
                }
                if (float.IsNaN(v))
                {
                    lost += MathF.Max(w, 0f);
                    continue;
                }
                var s = w * v;
                taps++;
                negative |= v < 0f;
                if (s < 0f)
                {
                    sn -= s;
                    wn -= w;
                }
                else
                {
                    sp += s;
                    wp += w;
                }
            }
        }
        return lost > 0f && TooMuchIsLost(lost, w2) ? float.NaN : Lanczos3Finish(sp, wp, sn, wn, taps, negative, clampThreshold);
    }

    /// <summary>
    /// Warps this image onto the reference grid by a per-pixel <see cref="Planetary.DisplacementMesh"/>:
    /// output pixel <c>(x, y)</c> samples this image at <c>(x + ox, y + oy)</c> where <c>(ox, oy)</c> is
    /// the mesh displacement there, via the shared bilinear <see cref="SubpixelValue"/>. The same mesh
    /// (built on the luminance proxy) is applied to every channel, so CFA sub-planes stay co-registered.
    /// Out-of-bounds samples become NaN (the integrator treats those as zero-weight). The output is the
    /// same size as this image. This is the alignment-point analogue of the affine
    /// <see cref="WarpToReferenceGridAsync"/> -- it corrects seeing distortion that varies across the disk.
    /// </summary>
    public Task<Image> WarpByMeshAsync(Planetary.DisplacementMesh mesh, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        var channelCount = ChannelCount;
        var width = Width;
        var height = Height;
        var warped = CreateChannelData(channelCount, height, width);

        // Residency resolved once per operation, not once per sampled pixel.
        var planes = ResidentPlanes();

        var parallelOptions = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = Environment.ProcessorCount,
        };

        Parallel.For(0, height, parallelOptions, y =>
        {
            for (var x = 0; x < width; x++)
            {
                var (ox, oy) = mesh.Sample(x, y);
                var sx = x + ox;
                var sy = y + oy;
                var inBounds = sx >= 0 && sx < width && sy >= 0 && sy < height;
                for (var c = 0; c < channelCount; c++)
                {
                    warped[c][y, x] = inBounds ? SubpixelValue(planes[c], sx, sy) : float.NaN;
                }
            }
        });

        return Task.FromResult(new Image(warped, BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta));
    }

    /// <summary>
    /// Accumulates this image, warped onto the reference grid by <paramref name="mesh"/> and scaled by
    /// <paramref name="weight"/>, into caller-owned per-channel accumulators + a shared per-pixel weight
    /// plane (the mesh-warp analogue of <see cref="AccumulateTranslatedInto"/>). Out-of-bounds samples
    /// contribute nothing and add no weight, so integrated edges stay unbiased. Used by the per-AP
    /// planetary integrator to fold a frame in with no intermediate warped-image allocation. A mesh over a de-rotation
    /// (<see cref="Planetary.DisplacementMesh.Derotation"/>) relights each sample as it lands.
    /// </summary>
    internal void AccumulateByMeshInto(float[][,] channelAccum, float[,] weightAccum, Planetary.DisplacementMesh mesh, float weight,
        WarpInterpolation interpolation = WarpInterpolation.Bilinear, float[,]? outputWeight = null)
    {
        var outH = weightAccum.GetLength(0);
        var outW = weightAccum.GetLength(1);
        var channels = ChannelCount;
        var relit = mesh.Derotation is not null;

        // Residency resolved once per operation, not once per sampled pixel.
        var planes = ResidentPlanes();

        // In bands of output rows, bit for bit as one walk (ParallelFor.RunBands): the mesh is read only.
        ParallelFor.RunBands(outH, (yStart, yEnd) =>
        {
            Span<float> samples = stackalloc float[channels];
            for (var y = yStart; y < yEnd; y++)
            {
                for (var x = 0; x < outW; x++)
                {
                    var (ox, oy) = mesh.Sample(x, y);
                    var sx = x + ox;
                    var sy = y + oy;

                    var ok = true;
                    for (var c = 0; c < channels; c++)
                    {
                        var v = AccumulateSample(planes[c], sx, sy, interpolation);
                        if (float.IsNaN(v))
                        {
                            ok = false;
                            break;
                        }

                        samples[c] = v;
                    }

                    if (!ok)
                    {
                        continue;
                    }

                    // A pixel's own share of the frame (PlanetaryStackOptions.PointKeep: the points about it that kept the frame).
                    var pixelWeight = outputWeight is null ? weight : weight * outputWeight[y, x];
                    if (pixelWeight <= 0f)
                    {
                        continue;
                    }

                    var gain = relit ? pixelWeight * mesh.RelightAt(x, y) : pixelWeight;
                    for (var c = 0; c < channels; c++)
                    {
                        channelAccum[c][y, x] += gain * samples[c];
                    }

                    weightAccum[y, x] += pixelWeight;
                }
            }
        });
    }

    /// <summary>
    /// Per-AP "best-of" accumulate: like <see cref="AccumulateByMeshInto"/>, but the per-pixel weight is
    /// <c>globalWeight * frameLocalQuality(sourcePixel)</c> -- the frame's local sharpness sampled at the
    /// same mesh-warped source location as the data. So each output pixel is drawn more from the frames
    /// that were locally sharp at the feature landing there: a continuous, seam-free version of the
    /// lucky-imaging "different disk regions sharp in different frames" stack. <paramref name="frameLocalQuality"/>
    /// is in this image's coordinates (same dimensions); it is sampled nearest-neighbour (it is already a
    /// smooth, slowly-varying map). Out-of-bounds data samples contribute nothing.
    /// <para>
    /// <paramref name="signalConfidence"/> (optional, in OUTPUT coordinates) gates the per-pixel sharpness
    /// weight: the effective weight is <c>globalWeight * (conf * localQ + (1 - conf))</c>. Where confidence
    /// is ~1 (the bright disk body) the lucky-imaging best-of weighting applies in full; where it is ~0
    /// (faint halo / sky) it blends to a uniform weight, so the integrator is an unbiased mean there. This
    /// stops the local-sharpness weight from amplifying a real-but-subtle halo into a bright ring (it would
    /// otherwise preferentially pick the frames where the faint region was brightest). Null = no gate.
    /// </para>
    /// </summary>
    internal void AccumulateByMeshWeightedInto(float[][,] channelAccum, float[,] weightAccum, Planetary.DisplacementMesh mesh, float[,] frameLocalQuality, float globalWeight, float[,]? signalConfidence = null,
        WarpInterpolation interpolation = WarpInterpolation.Bilinear, float[,]? outputWeight = null)
    {
        var outH = weightAccum.GetLength(0);
        var outW = weightAccum.GetLength(1);
        var channels = ChannelCount;

        // Residency resolved once per operation, not once per sampled pixel.
        var planes = ResidentPlanes();
        var width = Width;
        var height = Height;
        var relit = mesh.Derotation is not null;

        // In bands of output rows, bit for bit as one walk (ParallelFor.RunBands): the mesh, the quality map and the gate are
        // read only. The batch stack's fold, and most of its time in one walk (57 % of a 3,000-frame stack, 2026-10-02).
        ParallelFor.RunBands(outH, (yStart, yEnd) =>
        {
            Span<float> samples = stackalloc float[channels];
            for (var y = yStart; y < yEnd; y++)
            {
                for (var x = 0; x < outW; x++)
                {
                    var (ox, oy) = mesh.Sample(x, y);
                    var sx = x + ox;
                    var sy = y + oy;

                    var ok = true;
                    for (var c = 0; c < channels; c++)
                    {
                        var v = AccumulateSample(planes[c], sx, sy, interpolation);
                        if (float.IsNaN(v))
                        {
                            ok = false;
                            break;
                        }

                        samples[c] = v;
                    }

                    if (!ok)
                    {
                        continue;
                    }

                    var qx = Math.Clamp((int)MathF.Round(sx), 0, width - 1);
                    var qy = Math.Clamp((int)MathF.Round(sy), 0, height - 1);
                    var localQ = frameLocalQuality[qy, qx];
                    // Gate the per-pixel sharpness weight by output-space signal confidence: blend toward a
                    // uniform weight (1) wherever there is little real signal, so faint regions are an unbiased
                    // mean instead of a brightness-biased "best-of" that amplifies the halo.
                    var q = signalConfidence is null
                        ? localQ
                        : (signalConfidence[y, x] * localQ) + (1f - signalConfidence[y, x]);
                    var weight = outputWeight is null ? globalWeight * q : globalWeight * q * outputWeight[y, x];
                    if (weight <= 0f)
                    {
                        continue;
                    }

                    var gain = relit ? weight * mesh.RelightAt(x, y) : weight;
                    for (var c = 0; c < channels; c++)
                    {
                        channelAccum[c][y, x] += gain * samples[c];
                    }

                    weightAccum[y, x] += weight;
                }
            }
        });
    }

    /// <summary>
    /// Returns a binned copy of this image where every <paramref name="factor"/> x
    /// <paramref name="factor"/> block of source pixels becomes one mean-pooled
    /// pixel in the output. Used by the plate solver to drop the per-pass cost
    /// of <see cref="FindStarsAsync"/> on heavily oversampled frames -- a 0.97"/px
    /// 9576x6388 polar preview binned at <c>factor=2</c> drops to 4788x3194
    /// (~4x fewer pixels, ~4x faster star detection) while keeping every
    /// detectable star intact.
    /// </summary>
    /// <remarks>
    /// <para>Mean-pool was chosen over sum-pool because it leaves the data
    /// scale and the existing Background / detection-level heuristics
    /// untouched -- callers can swap <see cref="FindStarsAsync"/> input
    /// without retuning thresholds.</para>
    /// <para>The output's <see cref="ImageMeta.PixelSizeX"/>,
    /// <see cref="ImageMeta.PixelSizeY"/>, <see cref="ImageMeta.BinX"/>,
    /// <see cref="ImageMeta.BinY"/> are scaled to match the binned scale, so
    /// <see cref="GetImageDim"/> on the result reports the correct pixel
    /// scale. Star centroids returned from a downsampled detection are in
    /// downsampled coordinates -- callers must multiply by
    /// <paramref name="factor"/> to get back to original pixel space (and
    /// account for the half-pixel offset, see code).</para>
    /// </remarks>
    /// <summary>
    /// A copy of the rectangle given, in image pixels, clamped to the frame.
    /// </summary>
    /// <remarks>
    /// <para>Copies rather than views, because <see cref="Image"/> owns rectangular planes and every
    /// consumer indexes them as such; a stride-and-origin view would change that contract for one
    /// caller. So this costs a full set of planes at the cropped size, which is why nothing calls it
    /// per frame: the viewer's own crop is a clip, not this (see ViewerState.DisplayCrop).</para>
    /// <para>Statistics come across unchanged, deliberately. MaxValue, MinValue and the pedestal
    /// describe the EXPOSURE, and cropping a border away does not re-expose it. Recomputing them here
    /// would silently re-stretch a saved crop relative to the screen it was cropped on.</para>
    /// </remarks>
    /// <param name="rect">The region to keep, in image pixels. Clamped to the frame.</param>
    /// <exception cref="ArgumentException">The rectangle keeps nothing once clamped.</exception>
    public Image Crop(PixelRect rect)
    {
        var x0 = Math.Max(0, rect.X);
        var y0 = Math.Max(0, rect.Y);
        var x1 = Math.Min(Width, rect.Right);
        var y1 = Math.Min(Height, rect.Bottom);
        var cw = x1 - x0;
        var ch = y1 - y0;
        if (cw <= 0 || ch <= 0)
        {
            throw new ArgumentException(
                $"Crop rect {rect} produces empty image after clamping to {Width}x{Height}.", nameof(rect));
        }

        var channelCount = ChannelCount;
        var data = new float[channelCount][,];
        for (var c = 0; c < channelCount; c++)
        {
            var dst = new float[ch, cw];
            for (var y = 0; y < ch; y++)
            {
                for (var x = 0; x < cw; x++)
                {
                    dst[y, x] = this[c, y0 + y, x0 + x];
                }
            }
            data[c] = dst;
        }

        // The origin on the stack's reference frame moves with the pixels, so a crop still says where it sits (#2568), and so do the area
        // every frame reaches and the lit and the shielded section. None is left where the crop holds nothing of it.
        // A mosaic's colours move too: an odd origin puts another colour's photosite in the corner, and with the offsets left as they were a
        // raw frame cropped there came out with its colours exchanged.
        var isMosaic = IsCfaMosaic;
        var meta = ImageMeta with
        {
            Alignment = ImageMeta.Alignment?.ForCrop(x0, y0),
            StackSection = Kept(ImageMeta.StackSection),
            DataSection = Kept(ImageMeta.DataSection),
            BiasSection = Kept(ImageMeta.BiasSection),
            BayerOffsetX = isMosaic ? (ImageMeta.BayerOffsetX + x0) & 1 : ImageMeta.BayerOffsetX,
            BayerOffsetY = isMosaic ? (ImageMeta.BayerOffsetY + y0) & 1 : ImageMeta.BayerOffsetY,
        };
        return new Image(data, BitDepth.Float32, MaxValue, MinValue, Pedestal, meta);

        PixelRect? Kept(PixelRect? section)
            => section is { } rectangle && PixelRect.Intersect(rectangle, new PixelRect(x0, y0, cw, ch)) is { IsEmpty: false } kept
                ? new PixelRect(kept.X - x0, kept.Y - y0, kept.Width, kept.Height)
                : null;
    }

    /// <param name="factor">Bin factor (must be &gt;= 2). 1 returns the
    /// caller unchanged.</param>
    public Image Downsample(int factor)
    {
        if (factor < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(factor), factor, "factor must be >= 1");
        }
        if (factor == 1)
        {
            return this;
        }

        var (channelCount, srcWidth, srcHeight) = Shape;
        return DownsampleInto(factor, CreateChannelData(channelCount, srcHeight / factor, srcWidth / factor));
    }

    /// <summary>
    /// <see cref="Downsample"/> into planes rented from <see cref="Array2DPool{T}"/>, for a caller that only
    /// DETECTS on the result and lets it go, which every plate solver does on every frame: 26 MB of new
    /// planes per polar-alignment refine at factor 2 on a 26 MP sensor. Dispose the result as soon as the
    /// detection is done and read its <see cref="RentedImage.Image"/> no further. A factor of 1 is this image
    /// itself, with nothing to return.
    /// </summary>
    internal RentedImage DownsampleRented(int factor)
    {
        if (factor < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(factor), factor, "factor must be >= 1");
        }
        if (factor == 1)
        {
            return new RentedImage(this, null);
        }

        var (channelCount, srcWidth, srcHeight) = Shape;
        var planes = new float[channelCount][,];
        for (var c = 0; c < channelCount; c++)
        {
            planes[c] = Array2DPool<float>.Rent(srcHeight / factor, srcWidth / factor);
        }
        return new RentedImage(DownsampleInto(factor, planes), planes);
    }

    // The one block-averaging loop, into one [Height / factor, Width / factor] plane per channel. It writes
    // every destination pixel, so a rented plane's previous contents never show.
    private Image DownsampleInto(int factor, float[][,] dst)
    {
        var (channelCount, srcWidth, srcHeight) = Shape;
        var dstWidth = srcWidth / factor;
        var dstHeight = srcHeight / factor;
        if (dst.Length != channelCount)
        {
            throw new ArgumentException($"{dst.Length} planes for {channelCount} channels", nameof(dst));
        }

        for (var c = 0; c < channelCount; c++)
        {
            if (dst[c].GetLength(0) != dstHeight || dst[c].GetLength(1) != dstWidth)
            {
                throw new ArgumentException($"Plane {c} is {dst[c].GetLength(1)}x{dst[c].GetLength(0)}, not {dstWidth}x{dstHeight}", nameof(dst));
            }

            var src = Planes[c].Data;
            for (var y = 0; y < dstHeight; y++)
            {
                var srcY0 = y * factor;
                for (var x = 0; x < dstWidth; x++)
                {
                    var srcX0 = x * factor;
                    // NaN-aware block average: a drizzle master has NaN at
                    // zero-coverage cells around the edge of the canvas.
                    // The naive `sum += NaN` propagates NaN to the entire
                    // output cell whenever any of the 4 (or factor^2) source
                    // cells is NaN, which thickens the NaN ring by one
                    // downsampled cell per Downsample call and -- worse --
                    // poisons FindStarsAsync's input around the autocrop
                    // boundary. Sum non-NaN cells, divide by their count;
                    // only emit NaN when every cell in the block is NaN.
                    var sum = 0f;
                    var validCount = 0;
                    for (var dy = 0; dy < factor; dy++)
                    {
                        for (var dx = 0; dx < factor; dx++)
                        {
                            var v = src[srcY0 + dy, srcX0 + dx];
                            if (!float.IsNaN(v))
                            {
                                sum += v;
                                validCount++;
                            }
                        }
                    }
                    dst[c][y, x] = validCount > 0 ? sum / validCount : float.NaN;
                }
            }
        }

        // Update metadata so GetImageDim reports the binned pixel scale.
        // GetImageDim uses meta.PixelSizeX * meta.BinX as the effective pixel
        // pitch -- scale only PixelSizeX (the effective pitch on the binned
        // image truly is `factor` times larger), leave BinX alone since it
        // refers to camera hardware binning, not this software downsample. A DECLARED scale scales
        // too: GetImageDim prefers it, so leaving it alone reported the un-downsampled scale for any
        // frame that stated one (NaN stays NaN).
        var newMeta = MetaForGrid(factor, factor);

        return new Image(dst, bitDepth, MaxValue, MinValue, pedestal, newMeta);
    }

    /// <summary>
    /// A raw mosaic made small, in colour and with nothing demosaiced: each pixel holds the means of the red, the green and the blue photosites in its block of
    /// <paramref name="factor"/> by <paramref name="factor"/>. Those that hold no number are left out, as by <see cref="Downsample"/>.
    /// </summary>
    /// <param name="factor">An even number, so that every block holds whole cells of the pattern.</param>
    internal Image DownsampleMosaic(int factor)
    {
        if (!IsCfaMosaic)
        {
            throw new InvalidOperationException("only a raw mosaic has its colours in different pixels");
        }
        if (factor < 2 || (factor & 1) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(factor), factor, "factor must be even, so that every block holds all three colours");
        }

        var (width, height) = (Width / factor, Height / factor);
        var dst = CreateChannelData(3, height, width);
        var pattern = imageMeta.SensorType.GetBayerPatternMatrix(imageMeta.BayerOffsetX & 1, imageMeta.BayerOffsetY & 1);
        var src = Planes[0].Data;
        Span<float> sum = stackalloc float[3];
        Span<int> count = stackalloc int[3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                sum.Clear();
                count.Clear();
                for (var dy = 0; dy < factor; dy++)
                {
                    for (var dx = 0; dx < factor; dx++)
                    {
                        var v = src[(y * factor) + dy, (x * factor) + dx];
                        if (!float.IsNaN(v))
                        {
                            var c = pattern[dy & 1, dx & 1];
                            sum[c] += v;
                            count[c]++;
                        }
                    }
                }

                for (var c = 0; c < 3; c++)
                {
                    dst[c][y, x] = count[c] > 0 ? sum[c] / count[c] : float.NaN;
                }
            }
        }

        return new Image(dst, bitDepth, MaxValue, MinValue, pedestal,
            MetaForGrid(factor, factor) with { SensorType = SensorType.Color, BayerOffsetX = 0, BayerOffsetY = 0 });
    }
}

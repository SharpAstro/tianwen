using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging;

/// <summary>
/// The "a trous" (with holes) / starlet wavelet transform with a B3-spline scaling function -- the
/// multi-scale decomposition Registax/AstroSurface use for planetary sharpening. A plane is split into
/// <c>scaleCount</c> detail layers (finest first) plus a smooth residual. Each successive approximation is
/// the previous one convolved with the B3 kernel dilated by 2^j (the "holes"), and the detail at scale j is
/// the difference of consecutive approximations. The layers sum back to the original exactly
/// (<c>c0 = residual + sum(detail)</c>), so reconstruction with per-layer gains is a linear, artefact-
/// controlled sharpener. Boundary handling is mirror (reflect), which keeps the kernel unit-sum at the edge.
/// </summary>
public static class ATrousWaveletTransform
{
    // B3-spline (cubic) 1D scaling kernel; the 2D kernel is its separable (outer) product. Sums to 1.
    private const float K0 = 1f / 16f;  // taps at +/-2*step
    private const float K1 = 4f / 16f;  // taps at +/-1*step
    private const float K2 = 6f / 16f;  // centre tap

    /// <summary>
    /// Decomposes a single <paramref name="width"/> x <paramref name="height"/> plane (row-major) into
    /// <paramref name="scaleCount"/> detail layers plus a residual. The detail layers are ordered finest
    /// first (scale 0 = the highest spatial frequencies).
    /// </summary>
    public static WaveletDecomposition Decompose(ReadOnlySpan<float> plane, int width, int height, int scaleCount)
    {
        Validate(plane, width, height, scaleCount);
        var detail = new float[scaleCount][];
        var planes = new Memory<float>[scaleCount];
        for (var j = 0; j < scaleCount; j++)
        {
            planes[j] = detail[j] = new float[plane.Length];
        }

        var residual = new float[plane.Length];
        Peel(plane, width, height, planes, residual, new float[plane.Length], new float[plane.Length]);
        return new WaveletDecomposition(detail, residual, width, height);
    }

    /// <summary>
    /// <see cref="Decompose"/>, to the bit, into one block of <see cref="ScratchMemory"/>: for a caller that is done with the layers when it
    /// returns (<c>using</c>). A planetary gain fit splits seven planes into forty layers a time, and made anew they were garbage that only a
    /// full collection takes away (#2895).
    /// </summary>
    internal static RentedWaveletLayers RentLayers(ReadOnlySpan<float> plane, int width, int height, int scaleCount)
    {
        Validate(plane, width, height, scaleCount);
        var cells = plane.Length;
        var block = ScratchMemory.Rent<float>((scaleCount + 1) * cells);
        var planes = new Memory<float>[scaleCount];
        for (var j = 0; j < scaleCount; j++)
        {
            planes[j] = block.AsMemory().Slice(j * cells, cells);
        }

        using var work = ScratchMemory.Rent<float>(2 * cells);
        Peel(plane, width, height, planes, block.AsMemory()[(scaleCount * cells)..], work.AsMemory()[..cells], work.AsMemory()[cells..]);
        return new RentedWaveletLayers(block, cells, scaleCount);
    }

    private static void Validate(ReadOnlySpan<float> plane, int width, int height, int scaleCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegative(scaleCount);
        if (plane.Length != width * height)
        {
            throw new ArgumentException($"Plane length {plane.Length} does not match {width}x{height}.", nameof(plane));
        }
    }

    // Peels the layers off `plane` into `details`, finest first, and leaves in `residual` the smoothest approximation, after all detail was
    // peeled off. Every plane is as large as `plane` and is overwritten in full.
    private static void Peel(ReadOnlySpan<float> plane, int width, int height, ReadOnlySpan<Memory<float>> details, Memory<float> residual, Memory<float> other, Memory<float> scratch)
    {
        // c holds the current approximation c_j; next receives the smoother c_{j+1}; scratch is the
        // horizontal-pass intermediate. The two are swapped between scales so there are only three, and c starts on the one that
        // the swaps bring back to `residual`.
        var (c, next) = details.Length % 2 == 0 ? (residual, other) : (other, residual);
        plane.CopyTo(c.Span);
        for (var j = 0; j < details.Length; j++)
        {
            ConvolveSeparable(c, next, scratch, width, height, 1 << j);
            ReadOnlySpan<float> rough = c.Span;
            ReadOnlySpan<float> smooth = next.Span;
            var d = details[j].Span;
            for (var i = 0; i < d.Length; i++)
            {
                d[i] = rough[i] - smooth[i];
            }

            (c, next) = (next, c); // c_{j+1} becomes the input for the next scale; reuse the old buffer
        }
    }

    /// <summary>
    /// Decomposes and reconstructs in one call, into caller-supplied buffers (rented by
    /// <see cref="WaveletSharpen"/>): the two working planes <paramref name="c"/> and <paramref name="next"/>,
    /// one detail plane per scale in <paramref name="details"/>, and <paramref name="destination"/> for the
    /// result, all <paramref name="height"/> x <paramref name="width"/>. Every buffer is fully overwritten,
    /// so a rented one carries nothing in.
    /// </summary>
    /// <remarks>
    /// <para>The same arithmetic, in the same order, as <see cref="Decompose"/> followed by
    /// <see cref="WaveletDecomposition.Reconstruct"/>, so the result is bit for bit theirs (pinned by
    /// <c>ASharpenRentsItsWorkingLayersAndMatchesTheReferenceDecompositionExactly</c>). Those two allocate
    /// three working planes, a plane per scale and the result, per call: ten planes a channel at the
    /// planetary default of six scales, on every live master a sharpen publishes.</para>
    /// <para><paramref name="destination"/> doubles as the convolution scratch while decomposing, since
    /// nothing is written to it until the reconstruction: that keeps the rented set at eight planes for six
    /// scales, the most <c>Array2DPool</c> keeps of one shape, so a steady sharpen misses the pool never.</para>
    /// </remarks>
    internal static void DecomposeAndReconstructInto(
        ReadOnlySpan<float> plane, int width, int height, ReadOnlySpan<float> gains, ReadOnlySpan<float> thresholds,
        float[,] destination, float[,] c, float[,] next, float[][,] details)
    {
        var n = width * height;
        if (plane.Length != n || destination.Length != n)
        {
            throw new ArgumentException($"Plane and destination must both be {width}x{height}.");
        }

        if (gains.Length != details.Length || (!thresholds.IsEmpty && thresholds.Length != details.Length))
        {
            throw new ArgumentException($"Expected {details.Length} gains and 0 or {details.Length} thresholds.");
        }

        plane.CopyTo(Flat(c, n));
        for (var j = 0; j < details.Length; j++)
        {
            ConvolveSeparable(c, next, destination, width, height, 1 << j);
            ReadOnlySpan<float> cj = Flat(c, n);
            ReadOnlySpan<float> smoother = Flat(next, n);
            var d = Flat(details[j], n);
            for (var i = 0; i < n; i++)
            {
                d[i] = cj[i] - smoother[i];
            }

            (c, next) = (next, c);
        }

        // c holds the residual. Reconstruct exactly as WaveletDecomposition.Reconstruct does: the residual
        // first, then each layer in order. The scratch contents in destination are overwritten here.
        var result = Flat(destination, n);
        Flat(c, n).CopyTo(result);
        for (var j = 0; j < details.Length; j++)
        {
            WaveletDecomposition.AddLayer(result, Flat(details[j], n), gains[j], thresholds.IsEmpty ? 0f : thresholds[j]);
        }
    }

    private static Span<float> Flat(float[,] plane, int n) => MemoryMarshal.CreateSpan(ref plane[0, 0], n);

    /// <summary>
    /// Separable B3 convolution with a hole step (dilation): horizontal pass <paramref name="src"/> -&gt;
    /// <paramref name="scratch"/>, vertical pass <paramref name="scratch"/> -&gt; <paramref name="dst"/>.
    /// Mirror (reflect-101) boundary. Planes are flat row-major of length width*height.
    /// </summary>
    internal static void ConvolveSeparable(Memory<float> src, Memory<float> dst, Memory<float> scratch, int width, int height, int step)
    {
        var s2 = step * 2;
        Parallel.For(0, height, y => HorizontalRow(src.Span, scratch.Span, y, width, step, s2));
        Parallel.For(0, height, y => VerticalRow(scratch.Span, dst.Span, y, width, height, step, s2));
    }

    /// <summary>The same convolution over 2-D planes, as <see cref="DecomposeAndReconstructInto"/> rents them.</summary>
    private static void ConvolveSeparable(float[,] src, float[,] dst, float[,] scratch, int width, int height, int step)
    {
        var n = width * height;
        var s2 = step * 2;
        Parallel.For(0, height, y => HorizontalRow(Flat(src, n), Flat(scratch, n), y, width, step, s2));
        Parallel.For(0, height, y => VerticalRow(Flat(scratch, n), Flat(dst, n), y, width, height, step, s2));
    }

    // One row of the horizontal pass, the kernel both overloads run, so a flat and a 2-D plane get the same
    // arithmetic in the same order.
    private static void HorizontalRow(ReadOnlySpan<float> src, Span<float> scratch, int y, int width, int step, int s2)
    {
        var row = y * width;
        for (var x = 0; x < width; x++)
        {
            var xm2 = Reflect(x - s2, width);
            var xm1 = Reflect(x - step, width);
            var xp1 = Reflect(x + step, width);
            var xp2 = Reflect(x + s2, width);
            scratch[row + x] =
                (K0 * (src[row + xm2] + src[row + xp2]))
                + (K1 * (src[row + xm1] + src[row + xp1]))
                + (K2 * src[row + x]);
        }
    }

    // One row of the vertical pass.
    private static void VerticalRow(ReadOnlySpan<float> scratch, Span<float> dst, int y, int width, int height, int step, int s2)
    {
        var ym2 = Reflect(y - s2, height) * width;
        var ym1 = Reflect(y - step, height) * width;
        var yp1 = Reflect(y + step, height) * width;
        var yp2 = Reflect(y + s2, height) * width;
        var row = y * width;
        for (var x = 0; x < width; x++)
        {
            dst[row + x] =
                (K0 * (scratch[ym2 + x] + scratch[yp2 + x]))
                + (K1 * (scratch[ym1 + x] + scratch[yp1 + x]))
                + (K2 * scratch[row + x]);
        }
    }

    // Reflect-101 index mirror (a[-1]=a[1], a[n]=a[n-2]); loops to cover large dilation steps near small dims. The one such mirror: the
    // planetary finishing reads its windows through it too (the audit on #1343 found a private copy there).
    internal static int Reflect(int i, int n)
    {
        if (n == 1)
        {
            return 0;
        }

        while (i < 0 || i >= n)
        {
            if (i < 0)
            {
                i = -i;
            }

            if (i >= n)
            {
                i = (2 * n) - 2 - i;
            }
        }

        return i;
    }
}

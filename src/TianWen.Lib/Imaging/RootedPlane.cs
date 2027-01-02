using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging;

/// <summary>
/// One colour plane with its brightness above the sky taken to the square root, for <see cref="WarpInterpolation.Lanczos3Rooted"/> (#2444).
/// </summary>
/// <remarks>
/// <para>The Lanczos kernel undershoots beside a star under 2 px wide: a pixel darker than the sky in the stack. On the root the star is
/// less steep, so the kernel undershoots less and the star comes back a little taller and narrower. A value <c>x</c> above the sky
/// becomes <c>s (sqrt(1 + 2 x / s) - 1)</c>, a straight line within the noise and a root past <see cref="Scale"/>, and below the sky
/// the same mirrored. The result is held at or above the lowest of the four pixels round the position.</para>
/// <para>It is taken only where the 16 pixels round the position span more than <see cref="Scale"/>, that is beside a star; everywhere else
/// the value is <see cref="WarpInterpolation.Lanczos3Clamped"/>'s to the bit. Noise on a curve has a bias: taken everywhere, the root put the
/// faint light of M83 1 percent low in a stack of 45 frames.</para>
/// <para>The scale is <see cref="NoisesPerScale"/> sky noises. It is not critical: 5 to 20 noises read the same on drawn and real
/// stars.</para>
/// </remarks>
internal sealed class RootedPlane
{
    /// <summary>The root's scale in units of <see cref="Image.TryEstimateSkyNoise"/>'s noise.</summary>
    public const float NoisesPerScale = 15f;

    private readonly float[,] _original;
    private readonly float[,] _rooted;

    private RootedPlane(float[,] original, float[,] rooted, float sky, float scale)
    {
        _original = original;
        _rooted = rooted;
        Sky = sky;
        Scale = scale;
    }

    /// <summary>The plane's median, the level the root is measured from.</summary>
    public float Sky { get; }

    /// <summary>The brightness above the sky at which the root departs from a straight line.</summary>
    public float Scale { get; }

    /// <summary>Takes <paramref name="plane"/>, channel <paramref name="channel"/> of <paramref name="image"/>, to its root; null where the
    /// image has no noise to set the scale by, and the kernel is then the clamped one (<c>Lanczos3Clamped</c>).</summary>
    public static RootedPlane? TryCreate(Image image, int channel, float[,] plane)
    {
        if (!image.TryEstimateSkyNoise(channel, null, out var noise) || !(noise > 0f) || !float.IsFinite(noise))
        {
            return null;
        }

        var sky = SampledMedian(plane);
        if (!float.IsFinite(sky))
        {
            return null;
        }

        var scale = NoisesPerScale * noise;
        var (height, width) = (plane.GetLength(0), plane.GetLength(1));
        var rooted = new float[height, width];
        ParallelFor.Run(height, y =>
        {
            var from = MemoryMarshal.CreateReadOnlySpan(ref plane[y, 0], width);
            var to = MemoryMarshal.CreateSpan(ref rooted[y, 0], width);
            for (var x = 0; x < width; x++)
            {
                to[x] = Root(from[x] - sky, scale);
            }
        });
        return new RootedPlane(plane, rooted, sky, scale);
    }

    /// <summary>
    /// Some pixels side by side in row <paramref name="y"/> of a grid, from column <paramref name="x"/> on, each read where <paramref name="back"/> puts it in the
    /// plane, and not a number where that is outside of it. A whole-pixel position is that pixel, to the bit.
    /// </summary>
    public void WarpRow(int width, int height, Matrix3x2 back, int x, int y, Span<float> row)
    {
        var original = MemoryMarshal.CreateReadOnlySpan(ref _original[0, 0], _original.Length);
        // The clamped kernel for all of them, which is right for every one but those beside a star.
        LanczosRow.Fill(original, width, height, back, x, y, row, Image.LanczosClampingThreshold);
        for (var i = 0; i < row.Length; i++)
        {
            var at = Vector2.Transform(new Vector2(x + i, y), back);
            if (at.X >= 0 && at.X < width && at.Y >= 0 && at.Y < height)
            {
                var (x0, y0) = (Image.WholeBelow(at.X), Image.WholeBelow(at.Y));
                if ((at.X != x0 || at.Y != y0) && IsSteep(original, width, height, x0, y0))
                {
                    row[i] = OnTheRoot(width, height, at.X, at.Y, x0, y0);
                }
            }
        }
    }

    private float OnTheRoot(int width, int height, float x, float y, int x0, int y0)
    {
        var rooted = MemoryMarshal.CreateReadOnlySpan(ref _rooted[0, 0], _rooted.Length);
        var value = Image.Lanczos3Value(rooted, width, height, x, y);
        var lowest = float.PositiveInfinity;
        for (var sy = y0; sy <= Math.Min(y0 + 1, height - 1); sy++)
        {
            for (var sx = x0; sx <= Math.Min(x0 + 1, width - 1); sx++)
            {
                var v = rooted[(sy * width) + sx];
                if (v < lowest)
                {
                    lowest = v;
                }
            }
        }

        // A NaN value has no pixel round it and stays NaN: no comparison with it is true.
        return Sky + Unroot(value < lowest && !float.IsPositiveInfinity(lowest) ? lowest : value, Scale);
    }

    // Whether the 16 pixels round the position span more than the scale. A NaN among them does not count.
    private bool IsSteep(ReadOnlySpan<float> plane, int width, int height, int x0, int y0)
    {
        var (lowest, highest) = (float.PositiveInfinity, float.NegativeInfinity);
        for (var sy = Math.Max(y0 - 1, 0); sy <= Math.Min(y0 + 2, height - 1); sy++)
        {
            var row = plane.Slice(sy * width, width);
            for (var sx = Math.Max(x0 - 1, 0); sx <= Math.Min(x0 + 2, width - 1); sx++)
            {
                var v = row[sx];
                if (v < lowest)
                {
                    lowest = v;
                }

                if (v > highest)
                {
                    highest = v;
                }
            }
        }

        return highest - lowest > Scale;
    }

    /// <summary><paramref name="x"/> above the sky, on the root; NaN stays NaN.</summary>
    internal static float Root(float x, float scale)
    {
        var root = scale * (MathF.Sqrt(1f + (2f * MathF.Abs(x) / scale)) - 1f);
        return x < 0f ? -root : root;
    }

    /// <summary>The inverse of <see cref="Root"/>.</summary>
    internal static float Unroot(float u, float scale) => u + (u * MathF.Abs(u) / (2f * scale));

    // The median of up to a million pixels spread over the plane: a stride that shares no factor with a mosaic's period or a round width.
    private static float SampledMedian(float[,] plane)
    {
        var all = MemoryMarshal.CreateReadOnlySpan(ref plane[0, 0], plane.Length);
        var stride = Math.Max(1, (plane.Length / 1_000_000 * 2) + 1);
        while (stride > 1 && plane.GetLength(1) % stride == 0)
        {
            stride += 2;
        }

        var sample = new float[(all.Length / stride) + 1];
        var n = 0;
        for (var i = 0; i < all.Length; i += stride)
        {
            if (float.IsFinite(all[i]))
            {
                sample[n++] = all[i];
            }
        }

        if (n == 0)
        {
            return float.NaN;
        }

        Array.Sort(sample, 0, n);
        return sample[n / 2];
    }
}

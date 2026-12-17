using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging;

/// <summary>
/// Whether a frame's grain repeats every second pixel: a Bayer grid a stack kept (a drizzle of few frames). The grain is each pixel
/// less the mean of its four neighbours, over 64 px blocks and clipped at four of its own sigma so that no star decides; the reading is
/// how strongly it agrees with the grain two pixels along and two down, over its variance. White noise reads 0.05 (two
/// such differences share one neighbour), noise a stack has smoothed reads a little under zero, and a one-pixel grid near one.
/// </summary>
/// <remarks>
/// Measured on the 38 drizzled stacks of 2026-12: the Lagoon 2025-05-25's second half (15 frames) reads +0.33 in red, the other 37
/// +0.07 at most, and the same sessions' demosaiced stacks +0.02 at most. <see cref="Bar"/> stands between, at twice the highest good one.
/// </remarks>
public static class PixelPatternGrain
{
    /// <summary>At or over this a frame's grain is a pixel grid.</summary>
    public const double Bar = 0.15;

    /// <summary>A block's side, pixels.</summary>
    public const int BlockSize = 64;

    /// <summary>
    /// One block's reading, or null where it holds a pixel that is not a number, or no grain at all (a flat block: a canvas
    /// ring, or a plane that is empty). The block and the pixel round it lie inside the plane.
    /// </summary>
    public static double? Block(ReadOnlySpan<float> plane, int width, int x0, int y0)
    {
        const int n = BlockSize;
        var grain = new float[n * n];
        double mean = 0;
        for (var y = 0; y < n; y++)
        {
            for (var x = 0; x < n; x++)
            {
                var at = ((y0 + y) * width) + x0 + x;
                var g = plane[at] - ((plane[at - 1] + plane[at + 1] + plane[at - width] + plane[at + width]) / 4f);
                if (!float.IsFinite(g))
                {
                    return null;
                }
                grain[(y * n) + x] = g;
                mean += g;
            }
        }
        mean /= grain.Length;
        var size = new float[grain.Length];
        for (var i = 0; i < grain.Length; i++)
        {
            grain[i] -= (float)mean;
            size[i] = MathF.Abs(grain[i]);
        }
        var sigma = StatisticsHelper.NthSmallest(size, size.Length / 2) * 1.4826f;
        if (!(sigma > 0))
        {
            return null;
        }
        double variance = 0, across = 0, down = 0;
        for (var i = 0; i < grain.Length; i++)
        {
            grain[i] = Math.Clamp(grain[i], -4f * sigma, 4f * sigma);
            variance += grain[i] * (double)grain[i];
        }
        for (var y = 0; y < n; y++)
        {
            for (var x = 0; x < n; x++)
            {
                var g = (double)grain[(y * n) + x];
                if (x + 2 < n)
                {
                    across += g * grain[(y * n) + x + 2];
                }
                if (y + 2 < n)
                {
                    down += g * grain[((y + 2) * n) + x];
                }
            }
        }
        var pairs = n * (n - 2);
        return (across + down) / (2.0 * pairs) / (variance / grain.Length);
    }

    /// <summary>Every block of a plane on a grid <paramref name="step"/> pixels apart, at least a pixel from its edge, added to
    /// <paramref name="into"/>.</summary>
    public static void AddBlocks(ReadOnlySpan<float> plane, int width, int height, int step, List<double> into)
    {
        for (var y = 1; y + BlockSize < height; y += step)
        {
            for (var x = 1; x + BlockSize < width; x += step)
            {
                if (Block(plane, width, x, y) is { } r)
                {
                    into.Add(r);
                }
            }
        }
    }

    /// <summary>The frame's reading (<see cref="OfBlocks"/>), from blocks 192 px apart.</summary>
    public static double Measure(Image image)
    {
        var byChannel = new List<double>[image.ChannelCount];
        for (var c = 0; c < byChannel.Length; c++)
        {
            byChannel[c] = [];
            AddBlocks(image.GetChannelSpan(c), image.Width, image.Height, 3 * BlockSize, byChannel[c]);
        }
        return OfBlocks(byChannel);
    }

    /// <summary>One reading from each channel's blocks: the median of the channel where that is highest; NaN where no block could be read.</summary>
    public static double OfBlocks(IEnumerable<List<double>> byChannel)
    {
        var worst = double.NaN;
        foreach (var blocks in byChannel)
        {
            if (blocks.Count == 0)
            {
                continue;
            }
            var median = StatisticsHelper.MedianFast(CollectionsMarshal.AsSpan(blocks));
            worst = double.IsNaN(worst) ? median : Math.Max(worst, median);
        }
        return worst;
    }
}

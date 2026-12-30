using System;
using TianWen.Lib.Imaging;

namespace TianWen.Lib.Tests;

/// <summary>
/// The adaptive homogeneity-directed demosaic, one value at a time and with a plane for every step: what <see cref="AhdTiles"/> has to give, to the bit. It is the program's own as it was until 2026-12-31.
/// </summary>
internal static class AhdByTheBook
{
    private const int Red = 0, Green = 1, Blue = 2;

    /// <param name="mosaic">One value for each photosite.</param>
    /// <param name="pattern">The colour of each photosite of two rows and two columns.</param>
    /// <param name="gainR">What red is divided by at first and multiplied with at the end.</param>
    /// <param name="gainB">The same for blue.</param>
    /// <param name="scale">What every value is multiplied with at the end.</param>
    public static float[][,] Demosaic(float[,] mosaic, int[,] pattern, float gainR, float gainB, float scale)
    {
        var (height, width) = (mosaic.GetLength(0), mosaic.GetLength(1));
        var level = new[] { 1f / gainR, 1f, 1f / gainB };
        var source = new float[height, width];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                source[y, x] = mosaic[y, x] * level[pattern[y & 1, x & 1]];
            }
        }

        var h = Planes(height, width);
        var v = Planes(height, width);
        for (var y = 2; y < height - 2; y++)
        {
            for (var x = 2; x < width - 2; x++)
            {
                Guess(source, pattern, y, x, h, v);
            }
        }

        var chosen = Planes(height, width);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (y < 4 || y >= height - 4 || x < 4 || x >= width - 4)
                {
                    for (var c = 0; c < 3; c++)
                    {
                        chosen[c][y, x] = pattern[y & 1, x & 1] == c ? source[y, x] : MeanRound(source, pattern, y, x, c);
                    }
                    continue;
                }
                var votes = Votes(h, v, y, x);
                for (var c = 0; c < 3; c++)
                {
                    chosen[c][y, x] = votes > 0 ? h[c][y, x] : votes < 0 ? v[c][y, x] : (h[c][y, x] + v[c][y, x]) * 0.5f;
                }
            }
        }

        var back = new[] { scale * gainR, scale, scale * gainB };
        var result = Planes(height, width);
        var nine = new float[9];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                for (var c = 0; c < 3; c++)
                {
                    if (c == Green || y == 0 || x == 0 || y == height - 1 || x == width - 1)
                    {
                        result[c][y, x] = chosen[c][y, x] * back[c];
                        continue;
                    }
                    var count = 0;
                    for (var dy = -1; dy <= 1; dy++)
                    {
                        for (var dx = -1; dx <= 1; dx++)
                        {
                            nine[count] = chosen[c][y + dy, x + dx] - chosen[Green][y + dy, x + dx];
                            count += float.IsNaN(nine[count]) ? 0 : 1;
                        }
                    }
                    Array.Sort(nine, 0, count);
                    // The middle one, or halfway between the two middle ones where some have no data and an even number is left.
                    var middle = count == 0 ? float.NaN : (count & 1) == 1 ? nine[count / 2] : (nine[(count / 2) - 1] + nine[count / 2]) * 0.5f;
                    result[c][y, x] = (chosen[Green][y, x] + middle) * back[c];
                }
            }
        }
        return result;
    }

    private static float[][,] Planes(int height, int width) => [new float[height, width], new float[height, width], new float[height, width]];

    // The colours at one place with green taken from the side, and with green taken from above and below.
    private static void Guess(float[,] s, int[,] pattern, int y, int x, float[][,] h, float[][,] v)
    {
        var here = s[y, x];
        var known = pattern[y & 1, x & 1];
        if (known == Green)
        {
            var beside = pattern[y & 1, (x + 1) & 1];
            foreach (var guess in new[] { h, v })
            {
                guess[Green][y, x] = here;
                guess[beside][y, x] = (s[y, x - 1] + s[y, x + 1]) * 0.5f;
                guess[Red + Blue - beside][y, x] = (s[y - 1, x] + s[y + 1, x]) * 0.5f;
            }
            return;
        }
        var (west, east, north, south) = (s[y, x - 1], s[y, x + 1], s[y - 1, x], s[y + 1, x]);
        var greenH = ((west + east) * 0.5f) + (((2 * here) - s[y, x - 2] - s[y, x + 2]) * 0.25f);
        var greenV = ((north + south) * 0.5f) + (((2 * here) - s[y - 2, x] - s[y + 2, x]) * 0.25f);
        var over = ((s[y - 1, x - 1] - ((north + west) * 0.5f)) + (s[y - 1, x + 1] - ((north + east) * 0.5f))
            + (s[y + 1, x - 1] - ((south + west) * 0.5f)) + (s[y + 1, x + 1] - ((south + east) * 0.5f))) * 0.25f;
        (h[known][y, x], h[Green][y, x], h[Red + Blue - known][y, x]) = (here, greenH, greenH + over);
        (v[known][y, x], v[Green][y, x], v[Red + Blue - known][y, x]) = (here, greenV, greenV + over);
    }

    // How many more of the 24 pixels round a place are more like it under the guess from the side than under the other one.
    private static int Votes(float[][,] h, float[][,] v, int y, int x)
    {
        var votes = 0;
        for (var dy = -2; dy <= 2; dy++)
        {
            for (var dx = -2; dx <= 2; dx++)
            {
                if (dy == 0 && dx == 0)
                {
                    continue;
                }
                var (byH, byV) = (Apart(h, y, x, y + dy, x + dx), Apart(v, y, x, y + dy, x + dx));
                votes += byH < byV ? 1 : byV < byH ? -1 : 0;
            }
        }
        return votes;
    }

    private static float Apart(float[][,] planes, int y, int x, int otherY, int otherX)
    {
        var (light, red, blue) = Of(planes, y, x);
        var (otherLight, otherRed, otherBlue) = Of(planes, otherY, otherX);
        return MathF.Abs(light - otherLight) + MathF.Abs(red - otherRed) + MathF.Abs(blue - otherBlue);
    }

    private static (float Light, float Red, float Blue) Of(float[][,] planes, int y, int x)
    {
        var (r, g, b) = (planes[Red][y, x], planes[Green][y, x], planes[Blue][y, x]);
        var (wR, wG, wB) = LumaWeighting.Rec709.Weights;
        return (MathF.FusedMultiplyAdd(wR, r, MathF.FusedMultiplyAdd(wG, g, wB * b)), r - g, b - g);
    }

    private static float MeanRound(float[,] source, int[,] pattern, int y, int x, int colour)
    {
        var (sum, count) = (0f, 0);
        for (var ny = Math.Max(0, y - 2); ny <= Math.Min(source.GetLength(0) - 1, y + 2); ny++)
        {
            for (var nx = Math.Max(0, x - 2); nx <= Math.Min(source.GetLength(1) - 1, x + 2); nx++)
            {
                if (pattern[ny & 1, nx & 1] == colour)
                {
                    sum += source[ny, nx];
                    count++;
                }
            }
        }
        return count > 0 ? sum / count : 0f;
    }
}

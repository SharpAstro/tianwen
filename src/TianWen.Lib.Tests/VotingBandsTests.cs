using System;
using System.Linq;
using System.Runtime.InteropServices;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A frame's votes on its bad photosites are cast a band of rows at a time, with three rows of blocks in hand, and counted for 64 photosites at once (<see cref="VotingBands"/>). They are the votes that each
/// photosite has by itself over the whole frame: its residual by sorting its neighbours, the grain of each block by sorting the block, and what stands beside it by sorting that.
/// </summary>
public class VotingBandsTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(1, 203, 157)]
    [InlineData(2, 203, 157)]
    [InlineData(2, 100, 1600)] // several bands
    [InlineData(1, 64, 900)]
    [InlineData(2, 65, 34)]
    [InlineData(2, 32, 32)] // one block
    [InlineData(1, 9, 5)]
    public void EveryVoteIsThatOfThePhotositeByItself(int step, int width, int height)
    {
        var data = Frame(step, width, height);
        SubplaneGrain[] grains = [.. new SubplaneGrain[] { new(44.5f, 990f, 0.0011f), new(47.25f, 1480f, 0.0009f), new(43.125f, 1501f, 0f), new(46.75f, 1990f, 0.002f) }.Take(step * step)];
        float[] deltas = [.. new[] { 210f, 220f, 205f, 215f }.Take(step * step)];
        var (strong, weak) = (new BitMatrix(height, width), new BitMatrix(height, width));

        new VotingBands(data, step, grains, deltas, strong, weak).Cast();

        var (expectedStrong, expectedWeak, raised) = OneByOne(data, step, grains, deltas);
        var (strongs, weaks) = (0, 0);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                (strong[y, x], weak[y, x]).ShouldBe((expectedStrong[y, x], expectedWeak[y, x]), $"({x}, {y}) of {width} x {height}, step {step}");
                (strongs, weaks) = (strongs + (strong[y, x] ? 1 : 0), weaks + (weak[y, x] ? 1 : 0));
            }
        }
        output.WriteLine($"{width} x {height}, step {step}: {strongs} strong votes, {weaks} weak ones, {raised} blocks with a bar over the frame's");
        if (width * height >= 30_000)
        {
            strongs.ShouldBeGreaterThan(20, "there are strong votes to compare");
            weaks.ShouldBeGreaterThan(strongs, "and weak ones");
            raised.ShouldBeGreaterThan(1, "and blocks whose grain raises the bar");
        }
    }

    private static (BitMatrix Strong, BitMatrix Weak, int Raised) OneByOne(float[,] data, int step, SubplaneGrain[] grains, float[] deltas)
    {
        const int side = BadPixelAccumulator.GrainBlock;
        var (height, width) = (data.GetLength(0), data.GetLength(1));
        var (strong, weak) = (new BitMatrix(height, width), new BitMatrix(height, width));
        var residuals = new float[height, width];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                residuals[y, x] = float.NaN;
                if (y < step || x < step || y >= height - step || x >= width - step)
                {
                    continue;
                }
                if (NeighbourResiduals.Of(Row(data, y - step), Row(data, y), Row(data, y + step), step, x, grains[SubplaneOf(x, y)]) is { } one)
                {
                    residuals[y, x] = one;
                    continue;
                }
                strong[y, x] = true;
                weak[y, x] = true;
            }
        }

        var grain = new float[(height + side - 1) / side, (width + side - 1) / side];
        for (var down = 0; down < grain.GetLength(0); down++)
        {
            for (var across = 0; across < grain.GetLength(1); across++)
            {
                float[] off = [.. from y in Enumerable.Range(down * side, Math.Min(side, height - (down * side)))
                                  from x in Enumerable.Range(across * side, Math.Min(side, width - (across * side)))
                                  where float.IsFinite(residuals[y, x])
                                  orderby MathF.Abs(residuals[y, x])
                                  select MathF.Abs(residuals[y, x])];
                var middle = off.Length == 0 ? 0f : off.Length % 2 == 1 ? off[off.Length / 2] : (off[(off.Length / 2) - 1] + off[off.Length / 2]) * 0.5f;
                grain[down, across] = middle * BadPixelAccumulator.GaussianFactor * BadPixelAccumulator.WeakOutlierSigma;
            }
        }
        var raised = 0;
        for (var down = 0; down < grain.GetLength(0); down++)
        {
            for (var across = 0; across < grain.GetLength(1); across++)
            {
                var most = 0f;
                for (var y = Math.Max(0, down - 1); y <= Math.Min(grain.GetLength(0) - 1, down + 1); y++)
                {
                    for (var x = Math.Max(0, across - 1); x <= Math.Min(grain.GetLength(1) - 1, across + 1); x++)
                    {
                        most = MathF.Max(most, grain[y, x]);
                    }
                }
                var bar = most > BadPixelAccumulator.GrainCounts ? most : 1f;
                raised += bar > 1f ? 1 : 0;
                for (var y = Math.Max(step, down * side); y < Math.Min(height - step, (down + 1) * side); y++)
                {
                    for (var x = Math.Max(step, across * side); x < Math.Min(width - step, (across + 1) * side); x++)
                    {
                        NeighbourResiduals.VoteOf(Row(residuals, y - 1), Row(residuals, y), Row(residuals, y + 1), x, bar, (grains[SubplaneOf(x, y)].Bar, deltas[SubplaneOf(x, y)]), strong.RowWords(y), weak.RowWords(y));
                    }
                }
            }
        }
        return (strong, weak, raised);

        int SubplaneOf(int x, int y) => ((y % step) * step) + (x % step);

        static ReadOnlySpan<float> Row(float[,] plane, int y) => MemoryMarshal.CreateReadOnlySpan(ref plane[y, 0], plane.GetLength(1));
    }

    // Noise about each colour's own level, a corner with three times as much, stars, lone photosites that are off either way, and gaps.
    private static float[,] Frame(int step, int width, int height)
    {
        var random = new Random((width * 7) + step);
        var frame = new float[height, width];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var noise = 20f * 1.7f * (random.NextSingle() + random.NextSingle() + random.NextSingle() + random.NextSingle() - 2f);
                frame[y, x] = 1000f + (step == 2 ? 500f * ((x % 2) + (y % 2)) : 0f) + (x > width / 2 && y > height * 2 / 3 ? 3f * noise : noise);
            }
        }
        for (var star = 0; star < width * height / 900; star++)
        {
            var (sx, sy, top) = (random.Next(width), random.Next(height), 200f * MathF.Exp(random.NextSingle() * 5f));
            for (var y = Math.Max(0, sy - 6); y < Math.Min(height, sy + 7); y++)
            {
                for (var x = Math.Max(0, sx - 6); x < Math.Min(width, sx + 7); x++)
                {
                    frame[y, x] += top * MathF.Exp(-(((x - sx) * (x - sx)) + ((y - sy) * (y - sy))) / 3f);
                }
            }
        }
        for (var i = 0; i < width * height / 200; i++)
        {
            frame[random.Next(height), random.Next(width)] += random.Next(2) == 0 ? 4000f : -700f;
        }
        for (var i = 0; i < width * height / 300; i++)
        {
            frame[random.Next(height), random.Next(width)] = random.Next(4) switch { 0 => float.PositiveInfinity, 1 => float.NegativeInfinity, _ => float.NaN };
        }
        return frame;
    }

    /// <summary>
    /// How the grain grows with the light is read off the residuals in the order of their light, which is found by counting. Whole numbers have many of one light: where a part of them ends among those, which of
    /// them it still holds is as the plain sort puts them.
    /// </summary>
    [Theory]
    [InlineData(40, false)] // too few to say
    [InlineData(700, false)]
    [InlineData(30_000, false)]
    [InlineData(700, true)]
    [InlineData(30_000, true)]
    public void TheGrainsGrowthIsThatOfTheSortedResiduals(int count, bool areWhole)
    {
        var random = new Random(count);
        var (off, light) = (new float[count], new float[count]);
        for (var i = 0; i < count; i++)
        {
            light[i] = 900f + (random.Next(4) == 0 ? 3000f * MathF.Pow(random.NextSingle(), 3f) : 20f * random.NextSingle());
            off[i] = 25f * MathF.Sqrt(1f + (0.002f * (light[i] - 900f))) * (random.NextSingle() + random.NextSingle() + random.NextSingle() - 1.5f);
            if (areWhole)
            {
                (off[i], light[i]) = (MathF.Round(off[i]), MathF.Round(light[i]));
            }
        }

        var grown = BadPixelAccumulator.GrowthWithLight([.. off], [.. light], new float[count]);

        grown.ShouldBe(Sorted(off, light));
        if (count > 40)
        {
            grown.PerLevel.ShouldBeInRange(0.0005f, 0.006f, "it grows, and the frame was made with 0.002");
        }
    }

    private static (float DarkLevel, float PerLevel) Sorted(float[] off, float[] light)
    {
        double[] parts = [0.5, 0.6, 0.7, 0.8, 0.9, 0.95, 0.98, 0.99, 0.995, 0.998, 1.0];
        var half = off.Length / 2;
        if (half < 30)
        {
            return (0f, 0f);
        }
        light.AsSpan().Sort(off.AsSpan());
        var darkLevel = light[half / 2];
        var dark = SpreadOf(0, half);
        var (along, square) = (0.0, 0.0);
        for (var i = 0; i + 1 < parts.Length; i++)
        {
            var (from, to) = ((int)(parts[i] * off.Length), (int)(parts[i + 1] * off.Length));
            if (to - from < 30)
            {
                continue;
            }
            var spread = SpreadOf(from, to) / dark;
            var variance = Math.Max(spread * spread, 1e-6);
            var above = (double)light[(from + to) / 2] - darkLevel;
            var weight = (to - from) / (variance * variance);
            along += weight * above * (variance - 1.0);
            square += weight * above * above;
        }
        return (darkLevel, (float)Math.Max(0.0, along / square));

        float SpreadOf(int from, int to) => BadPixelAccumulator.SpreadOf(off.AsSpan()[from..to], new float[to - from]);
    }
}

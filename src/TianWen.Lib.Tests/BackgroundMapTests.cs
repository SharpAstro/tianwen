using System;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging.Sources;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>What of a <see cref="BackgroundMap"/> is worked out many pixels at a time, or looked for where it was last found, is to the bit what the plain way says.</summary>
public class BackgroundMapTests
{
    /// <summary>
    /// A cell's numbers are looked for near those of the cell before. Wherever that is, and if nobody knows, they are what clipping about a median and a deviation taken by sorting makes of the cell.
    /// </summary>
    [Theory]
    [InlineData("sky")]
    [InlineData("stars")]
    [InlineData("whole numbers")]
    [InlineData("one value")]
    [InlineData("two values")]
    [InlineData("two skies")]
    public void ACellsNumbersAreTheSortedOnesWhereverTheyAreLookedFor(string what)
    {
        var random = new Random(5);
        foreach (var length in new[] { 8, 9, 63, 1000, 4096 })
        {
            var values = new float[length];
            for (var i = 0; i < length; i++)
            {
                var noise = 60f * (random.NextSingle() + random.NextSingle() + random.NextSingle() - 1.5f);
                values[i] = what switch
                {
                    "stars" => 1000f + noise + (random.Next(12) == 0 ? random.Next(30_000) : 0),
                    "whole numbers" => MathF.Round(1000f + (noise / 40f)),
                    "one value" => 512f,
                    "two values" => random.Next(3) == 0 ? 900f : 100f,
                    "two skies" => (random.Next(2) == 0 ? 1000f : 1400f) + noise,
                    _ => 1000f + noise,
                };
            }
            var (expected, before) = (Sorted(values, 3f, 5), Sorted(values, 3f, 0));
            foreach (var near in new[]
            {
                (float.NaN, float.NaN), (before.Median, before.Mad), (before.Median + 1f, before.Mad * 1.05f), (before.Median - (3f * before.Mad), before.Mad * 0.6f), (0f, 1f), (1e9f, 1e9f), (before.Median, 0f),
            })
            {
                var lookedFor = near;
                var (median, sigma, kept) = BackgroundMap.ClippedMedianAndSigma([.. values], 3f, 5, new float[ClipRounds.Scratch * length], ref lookedFor);

                (median, sigma, kept).ShouldBe((expected.Median, 1.4826f * expected.Mad, expected.Kept), $"{length} of {what}, looked for near {near}");
                lookedFor.ShouldBe((before.Median, before.Mad), "what the next cell is told: its numbers before a clip, for that is where the next one's are looked for");
            }
        }
    }

    private static (float Median, float Mad, int Kept) Sorted(float[] values, float clipSigma, int iterations)
    {
        var kept = values.Order().ToArray();
        for (var round = 0; ; round++)
        {
            var median = Middle(kept);
            var mad = Middle([.. kept.Select(v => MathF.Abs(v - median)).Order()]);
            var sigma = 1.4826f * mad;
            var next = kept.Where(v => v >= median - (clipSigma * sigma) && v <= median + (clipSigma * sigma)).ToArray();
            if (round == iterations || !(sigma > 0f) || next.Length == kept.Length || next.Length < 3)
            {
                return (median, mad, kept.Length);
            }
            kept = next;
        }

        static float Middle(float[] sorted) => sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) * 0.5f;
    }

    [Theory]
    [InlineData(640, 200, 64)]
    [InlineData(203, 157, 50)]
    [InlineData(130, 97, 13)]
    [InlineData(70, 300, 64)]
    [InlineData(31, 9, 64)] // one cell
    [InlineData(5, 5, 4)]
    public void ARowIsItsPixelsOneByOne(int width, int height, int block)
    {
        var random = new Random(3);
        var plane = new float[width * height];
        for (var i = 0; i < plane.Length; i++)
        {
            plane[i] = 1000f + (0.3f * (i % width)) - (0.7f * (i / width)) + (60f * random.NextSingle() * (1 + (i % width / 40)));
        }
        var map = BackgroundMap.Estimate(plane, width, height, new BackgroundMapOptions(BlockSize: block));
        var (background, rms) = (new float[width], new float[width]);
        var (wholeBackground, wholeRms) = (new float[width * height], new float[width * height]);
        map.FillBackground(wholeBackground);
        map.FillRms(wholeRms);

        for (var y = 0; y < height; y++)
        {
            map.FillRow(y, background, rms);

            for (var x = 0; x < width; x++)
            {
                (background[x], rms[x]).ShouldBe((map.BackgroundAt(x, y), map.RmsAt(x, y)), $"({x}, {y})");
                (wholeBackground[(y * width) + x], wholeRms[(y * width) + x]).ShouldBe((background[x], rms[x]), $"({x}, {y}) of the plane");
            }
        }
    }
}

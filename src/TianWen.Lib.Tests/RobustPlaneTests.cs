using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Shouldly;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The fit of a frame's local sky (<see cref="RobustPlane"/>) looks for each median near the last one and forms its sums three at a time. Neither may move a bit of what it comes to, so it is
/// held against the plain loop it replaced, one value after the other and every median by a selection over all of them.
/// </summary>
public class RobustPlaneTests
{
    /// <summary>What a block's photosites can be like: how many there are, what they hold, and how the next block's level stands to this one's.</summary>
    public static TheoryData<string> Kinds => ["noise", "a slope", "a star", "whole counts", "nearly all one count", "all one count", "two values", "the level jumps", "few", "on one line"];

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ItIsThePlainFitToTheBit(string kind)
    {
        var random = new Random(kind.Length * 7919);
        var fit = new RobustPlane(2);
        var spreads = 0;
        for (var block = 0; block < 400; block++)
        {
            var n = kind == "few" ? 1 + (block % 20) : 200 + random.Next(170);
            var (values, weights, at) = Block(kind, n, block, random);
            var middle = new Vector2(at.Average(static p => p.X), at.Average(static p => p.Y));

            var (height, spread) = fit.At(middle, values, weights, at, block % 2);
            var (plainHeight, plainSpread) = PlainFit(middle, values, weights, at);

            BitConverter.SingleToInt32Bits(height).ShouldBe(BitConverter.SingleToInt32Bits(plainHeight), $"block {block} of {n}: {height:R} against {plainHeight:R}");
            BitConverter.SingleToInt32Bits(spread).ShouldBe(BitConverter.SingleToInt32Bits(plainSpread), $"block {block} of {n}: spread {spread:R} against {plainSpread:R}");
            spreads += spread > 0 ? 1 : 0;
        }
        // One count throughout has no spread and needs no plane; every other kind is fitted.
        (spreads > 300).ShouldBe(kind != "all one count");
    }

    [Fact]
    public void TheMedianLookedForNearby_IsTheMedianWhereverItIsLookedFor()
    {
        var random = new Random(4);
        foreach (var n in Enumerable.Range(1, 129).Concat([290, 291, 292, 1003]))
        {
            // Whole numbers from few, so many are equal, and some of them the median.
            float[] values = [.. Enumerable.Range(0, n).Select(_ => n % 3 == 0 ? random.Next(9) : (float)random.NextDouble() * 9f)];
            var median = StatisticsHelper.MedianFast([.. values]);
            foreach (var near in new[] { median, median + 0.4f, median - 0.4f, 0f, 9f, -100f, float.NaN })
            {
                foreach (var reach in new[] { 0f, 0.05f, 0.5f, 3f, 200f, float.PositiveInfinity, float.NaN })
                {
                    StatisticsHelper.MedianNear([.. values], near, reach, new float[n]).ShouldBe(median, $"{n} values, looked for {reach} to either side of {near}");
                }
            }
        }
    }

    private static (float[] Values, float[] Weights, Vector2[] At) Block(string kind, int n, int block, Random random)
    {
        var (values, weights, at) = (new float[n], new float[n], new Vector2[n]);
        var level = kind == "the level jumps" ? 0.5f + (block * 13 % 7) : 0.5f + (0.0001f * block);
        for (var i = 0; i < n; i++)
        {
            at[i] = new Vector2(1000.25f + (2f * (i % 17)), 700.5f + (kind == "on one line" ? 0f : 2f * (i / 17)) + (0.003f * i));
            weights[i] = i % 11 == 0 ? (float)random.NextDouble() : 1f;
            var noise = (float)(Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Sin(2 * Math.PI * random.NextDouble()));
            var star = Vector2.DistanceSquared(at[i], new Vector2(1010f, 712f));
            values[i] = kind switch
            {
                "a slope" => level + (0.01f * noise) + (0.004f * (at[i].X - 1000f)) - (0.002f * (at[i].Y - 700f)),
                "a star" => level + (0.01f * noise) + (4f / (1f + star)),
                "whole counts" => MathF.Round(500f + (2f * noise)),
                "nearly all one count" => random.Next(4) == 0 ? 501f : 500f,
                "all one count" => 500f,
                "two values" => i % 2 == 0 ? level : level + 1f,
                _ => level + (0.01f * noise),
            };
        }
        return (values, weights, at);
    }

    /// <summary>The fit as it was written before: the values one after the other, and every median by a selection over all of them.</summary>
    private static (float Height, float Spread) PlainFit(Vector2 middle, ReadOnlySpan<float> values, ReadOnlySpan<float> weights, ReadOnlySpan<Vector2> at)
    {
        var off = values.ToArray();
        var (median, sigma) = StatisticsHelper.RobustSigma(off);
        var (height, slopeX, slopeY) = ((double)median, 0d, 0d);
        for (var step = 0; step < 5 && sigma > 0; step++)
        {
            var perReach = 1.0 / (StatisticsHelper.BiweightReach * sigma);
            double w = 0, x = 0, y = 0, xx = 0, xy = 0, yy = 0, v = 0, xv = 0, yv = 0;
            for (var i = 0; i < values.Length; i++)
            {
                double dx = at[i].X - middle.X, dy = at[i].Y - middle.Y;
                var residual = values[i] - height - (slopeX * dx) - (slopeY * dy);
                var u = residual * perReach;
                var inside = 1.0 - (u * u);
                if (inside <= 0)
                {
                    continue;
                }
                var share = inside * inside * weights[i];
                w += share;
                x += share * dx;
                y += share * dy;
                xx += share * dx * dx;
                xy += share * dx * dy;
                yy += share * dy * dy;
                v += share * residual;
                xv += share * dx * residual;
                yv += share * dy * residual;
            }
            if (!(w > 0))
            {
                break;
            }
            var (cxx, cxy, cyy) = (xx - (x * x / w), xy - (x * y / w), yy - (y * y / w));
            var (cxv, cyv) = (xv - (x * v / w), yv - (y * v / w));
            var determinant = (cxx * cyy) - (cxy * cxy);
            var (bx, by) = determinant > 1e-6 * w * w ? (((cxv * cyy) - (cyv * cxy)) / determinant, ((cyv * cxx) - (cxv * cxy)) / determinant) : (0d, 0d);
            height += (v - (bx * x) - (by * y)) / w;
            slopeX += bx;
            slopeY += by;
            for (var i = 0; i < values.Length; i++)
            {
                off[i] = (float)(values[i] - height - (slopeX * (at[i].X - middle.X)) - (slopeY * (at[i].Y - middle.Y)));
            }
            sigma = StatisticsHelper.RobustSigma(off).Sigma;
        }
        return ((float)height, (float)sigma);
    }
}

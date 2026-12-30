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
/// The fit of a frame's local sky (<see cref="RobustPlane"/>) is made eight photosites at a time, in single precision, and looks for each median near the last one. What it comes to is what its
/// sums are written out one value at a time, to the bit, so it is the same on every processor; and as good as nothing off the same fit in double precision.
/// </summary>
public class RobustPlaneTests(ITestOutputHelper output)
{
    /// <summary>What a block's photosites can be like: how many there are, what they hold, and how the next block's level stands to this one's.</summary>
    public static TheoryData<string> Kinds => ["noise", "a slope", "a star", "whole counts", "nearly all one count", "all one count", "two values", "the level jumps", "few", "on one line"];

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ItIsTheFitOneValueAtATimeToTheBit(string kind)
    {
        var random = new Random(kind.Length * 7919);
        var fit = new RobustPlane(2);
        var spreads = 0;
        for (var block = 0; block < 400; block++)
        {
            var samples = Block(kind, block, random).Samples;
            samples.Centre();

            var (height, spread) = fit.At(samples, block % 2);
            var (plainHeight, plainSpread) = OneByOne(samples);

            var n = samples.Count;
            BitConverter.SingleToInt32Bits(height).ShouldBe(BitConverter.SingleToInt32Bits(plainHeight), $"block {block} of {n}: {height:R} against {plainHeight:R}");
            BitConverter.SingleToInt32Bits(spread).ShouldBe(BitConverter.SingleToInt32Bits(plainSpread), $"block {block} of {n}: spread {spread:R} against {plainSpread:R}");
            spreads += spread > 0 ? 1 : 0;
        }
        // One count throughout has no spread and needs no plane; every other kind is fitted.
        (spreads > 300).ShouldBe(kind != "all one count");
    }

    /// <summary>Held against the fit in double precision, which it replaced: the skies lie far less than their own noise apart, which is the spread over the root of the number of values.</summary>
    [Theory]
    [InlineData("noise")]
    [InlineData("a slope")]
    [InlineData("a star")]
    [InlineData("whole counts")]
    [InlineData("the level jumps")]
    [InlineData("on one line")]
    public void SinglePrecisionCostsNothing(string kind)
    {
        var random = new Random(kind.Length * 104729);
        var fit = new RobustPlane(1);
        var (apart, worst) = (0.0, 0.0);
        const int blocks = 400;
        for (var block = 0; block < blocks; block++)
        {
            var (samples, middle, values, weights, at) = Block(kind, block, random);
            var (_, its) = samples.Centre();

            var (height, spread) = fit.At(samples, 0);
            var (plainHeight, plainSpread) = PlainFit(middle + its, values, weights, at);

            var off = Math.Abs(height - plainHeight) / (plainSpread / Math.Sqrt(values.Length));
            (apart, worst) = (apart + (off / blocks), Math.Max(worst, off));
            spread.ShouldBe(plainSpread, 0.01 * plainSpread, $"block {block}");
        }
        output.WriteLine($"{kind}: {apart:E1} of a sky's own noise apart on average, {worst:E1} at most");
        apart.ShouldBeLessThan(1e-3);
        worst.ShouldBeLessThan(0.02);
    }

    /// <summary>The middle that a block's photosites have together, by what each counts, whatever their number.</summary>
    [Fact]
    public void TheyAreCentredByWhatTheyCount()
    {
        var random = new Random(5);
        for (var n = 0; n < 40; n++)
        {
            var samples = new PlaneSamples();
            samples.Clear(n);
            var (weight, x, y) = (0.0, 0.0, 0.0);
            for (var i = 0; i < n; i++)
            {
                (samples.Values[i], samples.Weights[i], samples.X[i], samples.Y[i]) = (1f, random.NextSingle(), 30f * (random.NextSingle() - 0.3f), 30f * (random.NextSingle() - 0.6f));
                (weight, x, y) = (weight + samples.Weights[i], x + ((double)samples.Weights[i] * samples.X[i]), y + ((double)samples.Weights[i] * samples.Y[i]));
            }
            // What an earlier block left there counts nothing.
            samples.Weights.AsSpan(n).Fill(1000f);
            samples.Count = n;
            float[] before = [.. samples.X.AsSpan(0, n)];

            var (its, middle) = samples.Centre();

            its.ShouldBe((float)weight, 1e-4f, $"{n} photosites");
            if (n > 0)
            {
                middle.X.ShouldBe((float)(x / weight), 1e-4f, $"{n} photosites");
                middle.Y.ShouldBe((float)(y / weight), 1e-4f, $"{n} photosites");
                samples.X[n - 1].ShouldBe(before[n - 1] - middle.X, $"{n} photosites");
            }
        }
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

    // A block's photosites, about a place near their middle, and the same on the canvas.
    private static (PlaneSamples Samples, Vector2 About, float[] Values, float[] Weights, Vector2[] At) Block(string kind, int block, Random random)
    {
        var n = kind == "few" ? 1 + (block % 20) : 200 + random.Next(170);
        var (values, weights, at) = (new float[n], new float[n], new Vector2[n]);
        var level = kind == "the level jumps" ? 0.5f + (block * 13 % 7) : 0.5f + (0.0001f * block);
        var samples = new PlaneSamples();
        samples.Clear(n);
        var about = new Vector2(1016f, 716f);
        for (var i = 0; i < n; i++)
        {
            // On one line they lie along the rows, or slanting.
            var across = 2f * (kind == "on one line" ? i % 23 : i % 17);
            at[i] = new Vector2(1000.25f + across, 700.5f + (kind == "on one line" ? block % 2 * across : 2f * (i / 17)) + (kind == "on one line" ? 0f : 0.003f * i));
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
            (samples.Values[i], samples.Weights[i], samples.X[i], samples.Y[i]) = (values[i], weights[i], at[i].X - about.X, at[i].Y - about.Y);
        }
        samples.Count = n;
        return (samples, about, values, weights, at);
    }

    /// <summary>The fit as it is, written out: a value goes to the partial sum of its number modulo eight, and those are added up in one order.</summary>
    private static (float Height, float Spread) OneByOne(PlaneSamples samples)
    {
        var n = samples.Count;
        float[] left = [.. samples.Values.AsSpan(0, n)];
        var (height, sigma) = StatisticsHelper.RobustSigma(left);
        var (slopeX, slopeY) = (0f, 0f);
        for (var step = 0; step < 5 && sigma > 0; step++)
        {
            var perReach = 1f / ((float)StatisticsHelper.BiweightReach * (float)sigma);
            var parts = new float[9, 8];
            for (var i = 0; i < n; i++)
            {
                var (x, y) = (samples.X[i], samples.Y[i]);
                var off = samples.Values[i] - height - (x * slopeX) - (y * slopeY);
                var u = off * perReach;
                var inside = MathF.Max(1f - (u * u), 0f);
                var share = inside * inside * samples.Weights[i];
                var (shareX, shareY) = (share * x, share * y);
                float[] each = [share, shareX, shareY, share * off, shareX * x, shareX * y, shareY * y, shareX * off, shareY * off];
                for (var s = 0; s < each.Length; s++)
                {
                    parts[s, i % 8] += each[s];
                }
            }
            var w = Sum(0);
            if (!(w > 0f))
            {
                break;
            }
            var (sumX, sumY, sumV) = (Sum(1), Sum(2), Sum(3));
            var (xx, xy, yy) = (Sum(4) - (sumX * sumX / w), Sum(5) - (sumX * sumY / w), Sum(6) - (sumY * sumY / w));
            var (xv, yv) = (Sum(7) - (sumX * sumV / w), Sum(8) - (sumY * sumV / w));
            var determinant = (xx * yy) - (xy * xy);
            var (moreX, moreY) = determinant > MathF.Max(1e-6f * w * w, 1e-4f * xx * yy) ? (((xv * yy) - (yv * xy)) / determinant, ((yv * xx) - (xv * xy)) / determinant) : (0f, 0f);
            height += (sumV - (moreX * sumX) - (moreY * sumY)) / w;
            slopeX += moreX;
            slopeY += moreY;
            for (var i = 0; i < n; i++)
            {
                left[i] = samples.Values[i] - height - (samples.X[i] * slopeX) - (samples.Y[i] * slopeY);
            }
            sigma = StatisticsHelper.RobustSigma(left).Sigma;

            float Sum(int s) => parts[s, 0] + parts[s, 4] + (parts[s, 1] + parts[s, 5]) + (parts[s, 2] + parts[s, 6] + (parts[s, 3] + parts[s, 7]));
        }
        return (height, (float)sigma);
    }

    /// <summary>The fit as it was written at first: in double precision, one value after the other, and every median by a selection over all of them.</summary>
    internal static (float Height, float Spread) PlainFit(Vector2 middle, ReadOnlySpan<float> values, ReadOnlySpan<float> weights, ReadOnlySpan<Vector2> at)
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

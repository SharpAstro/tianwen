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
/// sums are written out one value at a time, to the bit, so it is the same on every processor. It takes two or three steps, and those end as good as nothing off the place where a hundred steps
/// in double precision do.
/// </summary>
public class RobustPlaneTests(ITestOutputHelper output)
{
    /// <summary>What a block's photosites can be like: how many there are, what they hold, and how the next block's level stands to this one's.</summary>
    public static TheoryData<string> Kinds => ["noise", "a slope", "a star", "whole counts", "nearly all one count", "all one count", "all one count where it starts", "two values", "the level jumps", "few", "on one line", "a hard edge", "a soft edge", "a saturated disc"];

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

    /// <summary>Held against the same fit in double precision that goes on until it rests: the skies lie far less than their own noise apart, which is the spread over the root of the number of
    /// values.</summary>
    [Theory]
    [InlineData("noise", 2.05, 0.01, 0.1)]
    [InlineData("the level jumps", 2.05, 0.01, 0.1)]
    [InlineData("on one line", 2.05, 0.01, 0.3)]
    [InlineData("whole counts", 2.35, 0.03, 0.3)]
    // The noise of whole counts is read in coarse steps, so a block of them is now and then fitted again.
    // A slope of thirteen times the noise from one edge to the other, and a star that fills the block.
    [InlineData("a slope", 4.2, 0.01, 0.3)]
    [InlineData("a star", 4.0, 0.1, 1.0)]
    public void AFewStepsEndWhereManyDo(string kind, double steps, double mostApart, double mostAtWorst)
    {
        var random = new Random(kind.Length * 104729);
        var fit = new RobustPlane(1);
        var (apart, worst, lean, taken) = (0.0, 0.0, 0.0, 0.0);
        var (spreadsApart, worstSpread) = (0.0, 0.0);
        const int blocks = 400;
        for (var block = 0; block < blocks; block++)
        {
            var (samples, middle, values, weights, at) = Block(kind, block, random);
            var (_, its) = samples.Centre();

            var (height, spread) = fit.At(samples, 0);
            var (plainHeight, plainSpread) = PlainFit(middle + its, values, weights, at);

            var off = (height - plainHeight) / (plainSpread / Math.Sqrt(values.Length));
            (apart, worst, lean) = (apart + (Math.Abs(off) / blocks), Math.Max(worst, Math.Abs(off)), lean + (off / blocks));
            taken += (double)fit.Steps / blocks;
            var wider = Math.Abs((spread / plainSpread) - 1);
            (spreadsApart, worstSpread) = (spreadsApart + (wider / blocks), Math.Max(worstSpread, wider));
        }
        output.WriteLine($"{kind}: {apart:0.000} of a sky's own noise apart on average, {worst:0.000} at most, {lean:0.0000} to one side, after {taken:0.00} steps; "
            + $"the spreads {100 * spreadsApart:0.00} % apart, {100 * worstSpread:0.0} % at most");
        apart.ShouldBeLessThan(mostApart);
        worst.ShouldBeLessThan(mostAtWorst);
        taken.ShouldBeLessThan(steps);
        // A spread of so few values is known to five or six percent.
        spreadsApart.ShouldBeLessThan(0.02);
        worstSpread.ShouldBeLessThan(0.12);
    }

    /// <summary>A block half under a bright object has two places where the fit rests. The quick one alone ended on the object far more often than the plain five steps do (#3056); such a block
    /// is in doubt and fitted as those do, and a block of sky is not.</summary>
    [Theory]
    [InlineData("noise")]
    [InlineData("a slope")]
    [InlineData("a hard edge")]
    [InlineData("a soft edge")]
    [InlineData("a saturated disc")]
    public void ABlockHalfUnderAnObjectFindsTheSkyAsOftenAsThePlainStepsDo(string kind)
    {
        var random = new Random(kind.Length * 31);
        var fit = new RobustPlane(1);
        var (lost, careful) = (0, 0);
        const int blocks = 400;
        for (var block = 0; block < blocks; block++)
        {
            var (samples, middle, values, weights, at) = Block(kind, block, random);
            var (_, its) = samples.Centre();

            var (height, _) = fit.At(samples, 0);
            var (rest, _) = PlainFit(middle + its, values, weights, at);
            var (plain, _) = CarefulOneByOne(samples);

            var noise = 0.01 / Math.Sqrt(values.Length);
            lost += Math.Abs(height - rest) > 20 * noise && Math.Abs(plain - rest) < noise ? 1 : 0;
            careful += fit.Careful ? 1 : 0;
        }
        output.WriteLine($"{kind}: {lost} of {blocks} lost, {careful} fitted again");
        lost.ShouldBe(0);
        if (kind is "noise" or "a slope")
        {
            careful.ShouldBeLessThan(blocks / 20);
        }
    }

    /// <summary>Of an ordinary field of stars, few blocks are fitted twice: a star is in few of the pairs that say what the noise is, and moves the spread only where it is large.</summary>
    [Fact]
    public void FewBlocksOfAStarFieldAreFittedTwice()
    {
        var random = new Random(11);
        var fit = new RobustPlane(1);
        var careful = 0;
        const int blocks = 2000;
        for (var block = 0; block < blocks; block++)
        {
            var (samples, about, _, _, at) = Block("noise", block, random);
            // One star a block on the average, most of them faint: as many as ten times brighter are some six times rarer. A frame of 9 megapixels then has 9000 of them.
            for (var stars = random.Next(3); stars > 0; stars--)
            {
                var place = about + new Vector2(32f * (random.NextSingle() - 0.5f), 32f * (random.NextSingle() - 0.5f));
                var peak = 0.02f * MathF.Pow(1f - random.NextSingle(), -1.25f);
                for (var i = 0; i < samples.Count; i++)
                {
                    samples.Values[i] += peak * MathF.Exp(-Vector2.DistanceSquared(at[i], place) / 8f);
                }
            }
            samples.Centre();
            fit.At(samples, 0);
            careful += fit.Careful ? 1 : 0;
        }
        output.WriteLine($"{careful} of {blocks} blocks fitted again");
        careful.ShouldBeLessThan(blocks / 20);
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
            // An object that covers 45 to 57 of the block's hundred, its edge across it: straight and sharp or soft, or a disc that the sensor cannot tell apart.
            var (turn, cover) = (2.4 * block, 0.45f + (0.01f * (block % 13)));
            var across2 = ((float)Math.Cos(turn) * (at[i].X - about.X)) + ((float)Math.Sin(turn) * (at[i].Y - about.Y));
            var onEdge = across2 - (34f * (0.5f - cover));
            var disc = Vector2.Distance(at[i], about + (18f * new Vector2((float)Math.Cos(turn), (float)Math.Sin(turn))));
            values[i] = kind switch
            {
                "a hard edge" => level + (0.01f * noise) + (onEdge > 0f ? 0.3f : 0f),
                "a soft edge" => level + (0.01f * noise) + (0.3f * Math.Clamp(0.5f + (onEdge / 4f), 0f, 1f)),
                "a saturated disc" => disc < 40f * cover ? 1f + level : level + (0.01f * noise),
                "a slope" => level + (0.01f * noise) + (0.004f * (at[i].X - 1000f)) - (0.002f * (at[i].Y - 700f)),
                "a star" => level + (0.01f * noise) + (4f / (1f + star)),
                "whole counts" => MathF.Round(500f + (2f * noise)),
                "nearly all one count" => random.Next(4) == 0 ? 501f : 500f,
                "all one count" => 500f,
                "all one count where it starts" => i / 8 % RobustPlane.StartFromEvery == 1 ? 501f : 500f,
                "two values" => i % 2 == 0 ? level : level + 1f,
                _ => level + (0.01f * noise),
            };
            (samples.Values[i], samples.Weights[i], samples.X[i], samples.Y[i]) = (values[i], weights[i], at[i].X - about.X, at[i].Y - about.Y);
        }
        samples.Count = n;
        return (samples, about, values, weights, at);
    }

    /// <summary>The fit as it is, written out: the quick one, and the careful one for a block that it leaves in doubt.</summary>
    private static (float Height, float Spread) OneByOne(PlaneSamples samples)
    {
        var n = samples.Count;
        float[] all = [.. samples.Values.AsSpan(0, n)];
        var few = n >= RobustPlane.StartFromEvery * RobustPlane.FewestToStartFrom;
        var (height, sigma) = StatisticsHelper.RobustSigma(few ? [.. all.Take(n / 8 * 8).Where((_, i) => i / 8 % RobustPlane.StartFromEvery == 0)] : [.. all]);
        if (sigma == 0)
        {
            (height, sigma) = StatisticsHelper.RobustSigma([.. all]);
        }
        var (slopeX, slopeY) = (0f, 0f);
        for (var step = 1; sigma > 0; step++)
        {
            if (StepOneByOne(samples, height, slopeX, slopeY, sigma) is not var (more, moreX, moreY))
            {
                break;
            }
            height += RobustPlane.Further * more;
            slopeX += RobustPlane.Further * moreX;
            slopeY += RobustPlane.Further * moreY;
            var moved = MathF.Abs(more) + (RobustPlane.ToTheEdge * (MathF.Abs(moreX) + MathF.Abs(moreY)));
            if (step == RobustPlane.MostSteps || (step > 1 && moved < RobustPlane.Enough * (float)sigma))
            {
                break;
            }
            sigma = Spread([.. Enumerable.Range(0, n).Select(i => MathF.Abs(samples.Values[i] - height - (samples.X[i] * slopeX) - (samples.Y[i] * slopeY)))]);
        }
        var every = few ? RobustPlane.StartFromEvery : 1;
        float[] pairs = [.. Enumerable.Range(1, Math.Max((n / 8 * 8) - 1, 0)).Where(i => i % 8 != 0 && i / 8 % every == 0).Select(i => MathF.Abs(all[i] - all[i - 1]))];
        var noise = pairs.Length == 0 ? 0f : (float)(1.4826 / Math.Sqrt(2)) * StatisticsHelper.MedianFast(pairs);
        return noise > 0 && sigma <= RobustPlane.Doubt * noise && sigma * RobustPlane.Doubt >= noise ? (height, (float)sigma) : CarefulOneByOne(samples);
    }

    // The fit as it was before it was made quick: from the median of all values, five plain steps.
    private static (float Height, float Spread) CarefulOneByOne(PlaneSamples samples)
    {
        var n = samples.Count;
        var (height, sigma) = StatisticsHelper.RobustSigma([.. samples.Values.AsSpan(0, n)]);
        var (slopeX, slopeY) = (0f, 0f);
        for (var step = 0; step < RobustPlane.CarefulSteps && sigma > 0; step++)
        {
            if (StepOneByOne(samples, height, slopeX, slopeY, sigma) is not var (more, moreX, moreY))
            {
                break;
            }
            (height, slopeX, slopeY) = (height + more, slopeX + moreX, slopeY + moreY);
            sigma = StatisticsHelper.RobustSigma([.. Enumerable.Range(0, n).Select(i => samples.Values[i] - height - (samples.X[i] * slopeX) - (samples.Y[i] * slopeY))]).Sigma;
        }
        return (height, (float)Spread([.. Enumerable.Range(0, n).Select(i => MathF.Abs(samples.Values[i] - height - (samples.X[i] * slopeX) - (samples.Y[i] * slopeY)))]));
    }

    // What a plane has still to go by its sums: a value goes to the partial sum of its number modulo eight, and those are added up in one order.
    private static (float Height, float SlopeX, float SlopeY)? StepOneByOne(PlaneSamples samples, float height, float slopeX, float slopeY, double sigma)
    {
        var perReach = 1f / ((float)StatisticsHelper.BiweightReach * (float)sigma);
        var parts = new float[9, 8];
        for (var i = 0; i < samples.Count; i++)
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
            return null;
        }
        var (sumX, sumY, sumV) = (Sum(1), Sum(2), Sum(3));
        var (xx, xy, yy) = (Sum(4) - (sumX * sumX / w), Sum(5) - (sumX * sumY / w), Sum(6) - (sumY * sumY / w));
        var (xv, yv) = (Sum(7) - (sumX * sumV / w), Sum(8) - (sumY * sumV / w));
        var determinant = (xx * yy) - (xy * xy);
        var (moreX, moreY) = determinant > MathF.Max(1e-6f * w * w, 1e-4f * xx * yy) ? (((xv * yy) - (yv * xy)) / determinant, ((yv * xx) - (xv * xy)) / determinant) : (0f, 0f);
        return ((sumV - (moreX * sumX) - (moreY * sumY)) / w, moreX, moreY);

        float Sum(int s) => parts[s, 0] + parts[s, 4] + (parts[s, 1] + parts[s, 5]) + (parts[s, 2] + parts[s, 6] + (parts[s, 3] + parts[s, 7]));
    }

    // The robust sigma of values that lie so far from where they belong; where over half of them lie there, by the nearest that does not.
    private static double Spread(float[] far)
        => StatisticsHelper.MedianFast([.. far]) is > 0 and var middle ? 1.4826 * middle : 0.74 * far.Where(static f => f > 0).DefaultIfEmpty(0).Min();

    /// <summary>The same fit in double precision, one value after the other, from the middle of all of them and by what its sums say, until it rests.</summary>
    internal static (float Height, float Spread) PlainFit(Vector2 middle, ReadOnlySpan<float> values, ReadOnlySpan<float> weights, ReadOnlySpan<Vector2> at)
    {
        var far = values.ToArray();
        var (median, sigma) = StatisticsHelper.RobustSigma(far);
        var (height, slopeX, slopeY) = ((double)median, 0d, 0d);
        for (var step = 0; step < 100 && sigma > 0; step++)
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
                far[i] = (float)Math.Abs(values[i] - height - (slopeX * (at[i].X - middle.X)) - (slopeY * (at[i].Y - middle.Y)));
            }
            sigma = Spread(far);
        }
        return ((float)height, (float)sigma);
    }
}

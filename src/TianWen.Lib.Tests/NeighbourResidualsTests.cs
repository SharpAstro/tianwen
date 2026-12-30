using System;
using System.Linq;
using System.Runtime.InteropServices;
using Shouldly;
using TianWen.Lib.Imaging.Calibration;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="NeighbourResiduals"/> takes a row's photosites eight at a time, and says to the bit what the plain way says of each by itself: on a mosaic and on a single plane, in rows of any width,
/// beside stars, defects and photosites without a value.
/// </summary>
public class NeighbourResidualsTests
{
    private const int Height = 40;

    public static TheoryData<int, int, bool> Frames => new(
        from step in new[] { 1, 2 }
        from width in new[] { 5, 11, 12, 63, 64, 203, 640 }
        from gaps in new[] { false, true }
        select (step, width, gaps));

    [Theory]
    [MemberData(nameof(Frames))]
    public void ARowsResidualsAreThoseOfItsPhotositesOneByOne(int step, int width, bool gaps)
    {
        var frame = Frame(width, gaps);
        SubplaneGrain[] grains = [new(210.5f, 990f, 0.0011f), new(222.25f, 1080f, 0.0009f), new(214.125f, 1031f, 0f), new(219.75f, 1121f, 0.002f)];
        for (var y = step; y < Height - step; y++)
        {
            var (even, odd) = (grains[(y % step) * step], grains[((y % step) * step) + step - 1]);
            var expected = new float[width];
            var actual = new float[width];
            expected.AsSpan().Fill(-7f);
            actual.AsSpan().Fill(-7f);
            var hasNotFinite = false;
            for (var x = step; x < width - step; x++)
            {
                if (NeighbourResiduals.Of(Row(y - step), Row(y), Row(y + step), step, x, x % 2 == 0 ? even : odd) is { } one)
                {
                    expected[x] = one;
                }
                else
                {
                    hasNotFinite = true;
                }
            }

            NeighbourResiduals.OfRow(Row(y - step), Row(y), Row(y + step), step, even, odd, actual).ShouldBe(hasNotFinite);

            FirstDifference(actual, expected).ShouldBe(-1, $"row {y}, step {step}, {width} wide");
        }

        ReadOnlySpan<float> Row(int y) => frame.AsSpan(y * width, width);
    }

    [Theory]
    [MemberData(nameof(Frames))]
    public void ARowsVotesAreThoseOfItsPhotositesOneByOne(int step, int width, bool gaps)
    {
        // Residuals as a frame of noise has them, a photosite in eight past the bar, with stars and lone defects.
        var z = Frame(width, gaps);
        foreach (ref var v in z.AsSpan())
        {
            v = (v - 1000f) / 90f;
        }
        var bars = Enumerable.Range(0, (width / BadPixelAccumulator.GrainBlock) + 1).Select(static block => block % 3 == 1 ? 1.6f : 1f).ToArray();
        var (even, odd) = ((1.4f, 7.5f), (1.6f, 7f));
        var votes = (Strong: 0, Weak: 0);
        for (var y = step; y < Height - step; y++)
        {
            var words = (width + 63) / 64;
            var (strong, weak, expectedStrong, expectedWeak) = (new ulong[words], new ulong[words], new ulong[words], new ulong[words]);
            for (var x = step; x < width - step; x++)
            {
                NeighbourResiduals.VoteOf(z, width, y * width, x, bars[x / BadPixelAccumulator.GrainBlock], x % 2 == 0 ? even : odd, expectedStrong, expectedWeak);
            }

            NeighbourResiduals.VotesOfRow(z, width, y, step, bars, even, odd, strong, weak);

            strong.ShouldBe(expectedStrong, $"strong, row {y}, step {step}, {width} wide");
            weak.ShouldBe(expectedWeak, $"weak, row {y}, step {step}, {width} wide");
            votes = (votes.Strong + strong.Sum(static word => (int)ulong.PopCount(word)), votes.Weak + weak.Sum(static word => (int)ulong.PopCount(word)));
        }
        if (width >= 203)
        {
            votes.Strong.ShouldBeGreaterThan(0, "there are strong votes to compare");
            votes.Weak.ShouldBeGreaterThan(votes.Strong, "and weak ones");
        }
    }

    private static float[] Frame(int width, bool gaps)
    {
        var random = new Random(21);
        var frame = new float[width * Height];
        for (var i = 0; i < frame.Length; i++)
        {
            frame[i] = 1000f + (90f * (random.NextSingle() + random.NextSingle() + random.NextSingle() + random.NextSingle() - 2f) * 1.7f);
        }
        for (var star = 0; star < frame.Length / 400; star++)
        {
            var (sx, sy, top) = (random.Next(width), random.Next(Height), 200f * MathF.Exp(random.NextSingle() * 6f));
            for (var i = 0; i < frame.Length; i++)
            {
                var (dx, dy) = ((i % width) - sx, (i / width) - sy);
                frame[i] += top * MathF.Exp(-((dx * dx) + (dy * dy)) / 4f);
            }
        }
        for (var defect = 0; defect < frame.Length / 150; defect++)
        {
            frame[random.Next(frame.Length)] += random.Next(2) == 0 ? 5000f : -900f;
        }
        if (gaps)
        {
            for (var gap = 0; gap < frame.Length / 60; gap++)
            {
                frame[random.Next(frame.Length)] = random.Next(4) switch { 0 => float.PositiveInfinity, 1 => float.NegativeInfinity, _ => float.NaN };
            }
        }
        return frame;
    }

    /// <summary>Where the two first have other bits; -1 where they nowhere do.</summary>
    private static int FirstDifference(float[] actual, float[] expected)
    {
        var same = MemoryMarshal.Cast<float, int>(actual).CommonPrefixLength(MemoryMarshal.Cast<float, int>(expected));
        return same == expected.Length ? -1 : same;
    }
}

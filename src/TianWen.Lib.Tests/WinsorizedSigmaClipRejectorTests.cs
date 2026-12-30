using System;
using Shouldly;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

public class WinsorizedSigmaClipRejectorTests
{
    private static (int kept, float[] mask) RejectWithMask(ReadOnlySpan<float> column, float low = 3f, float high = 3f, int maxIter = 5)
    {
        var mask = new float[column.Length];
        var kept = new WinsorizedSigmaClipRejector(low, high, maxIter).Reject(column, mask);
        return (kept, mask);
    }

    [Fact]
    public void AllIdentical_NoRejections()
    {
        float[] column = [0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f];

        var (kept, mask) = RejectWithMask(column);

        kept.ShouldBe(8);
        foreach (var m in mask) m.ShouldBe(1f);
    }

    [Fact]
    public void OneFarOutlier_RejectsOutlierKeepsRest()
    {
        float[] column = [0.50f, 0.51f, 0.49f, 0.50f, 0.498f, 99.0f, 0.51f, 0.49f];

        var (kept, mask) = RejectWithMask(column);

        kept.ShouldBe(7);
        mask[5].ShouldBe(0f);
        for (var i = 0; i < column.Length; i++)
        {
            if (i != 5) mask[i].ShouldBe(1f);
        }
    }

    /// <summary>
    /// Pulling the outermost values in moves neither the median nor the median deviation while the bound lies two of the latter out or more, and nothing else is asked of them. So this and the plain sigma
    /// clip keep the same samples, also on the pixel of a dithered star, half of whose frames show its core and half its wing (the first column).
    /// </summary>
    [Fact]
    public void FromTwoMedianDeviationsOn_KeepsWhatThePlainSigmaClipKeeps()
    {
        var random = new Random(30);
        var dithered = new float[20];
        for (var i = 0; i < 20; i++) dithered[i] = i < 10 ? 0.10f + 0.01f * i : 0.85f + 0.01f * (i - 10);

        var (columns, rejections) = (0, 0);
        foreach (var (low, high) in new[] { (WinsorizedSigmaClipRejector.LeastThatIsASigmaClip, WinsorizedSigmaClipRejector.LeastThatIsASigmaClip), (1.5f, 2f), (3f, 3f), (3f, 5f) })
        {
            KeepsTheSame(dithered, low, high).ShouldBeTrue();
            for (var n = 3; n <= 60; n++)
            {
                for (var round = 0; round < 40; round++)
                {
                    var column = Column(random, n, round);
                    KeepsTheSame(column, low, high).ShouldBeTrue($"{n} samples at {low} and {high}: {string.Join(" ", column)}");
                    rejections += n - RejectWithMask(column, low, high).kept;
                    columns++;
                }
            }
        }
        rejections.ShouldBeGreaterThan(columns / 2, "there was something to reject");
    }

    /// <summary>
    /// A bound nearer than that can move the median deviation. Here the two middle distances from the median are 0.2 and 10, their half-way 5.1. A low bound at 0.9 sigmas (6.8) pulls the 10 in to it, the
    /// half-way becomes 3.5, and the high bound, three sigmas out, comes down from 22.7 to 15.6.
    /// </summary>
    [Fact]
    public void ANearerBoundOnOneSideTightensTheOther()
    {
        float[] column = [-12f, -10f, -0.2f, -0.1f, 0.1f, 0.2f, 16f, 17f];

        KeepsTheSame(column, 0.9f, 3f, rounds: 1).ShouldBeFalse();
        KeepsTheSame(column, WinsorizedSigmaClipRejector.LeastThatIsASigmaClip, 3f, rounds: 1).ShouldBeTrue();
    }

    private static bool KeepsTheSame(float[] column, float low, float high, int rounds = 5)
    {
        var plain = new float[column.Length];
        var (kept, mask) = RejectWithMask(column, low, high, rounds);
        return new SigmaClipRejector(low, high, rounds).Reject(column, plain) == kept && mask.AsSpan().SequenceEqual(plain);
    }

    /// <summary>Noise with outliers, some of them samples that are not there, some columns of a few steps only.</summary>
    private static float[] Column(Random random, int n, int round)
    {
        var column = new float[n];
        for (var i = 0; i < n; i++)
        {
            var v = 0.1f + (0.01f * (random.NextSingle() + random.NextSingle() - 1f)) + (random.Next(8) == 0 ? 0.1f * (random.NextSingle() - 0.3f) : 0f);
            column[i] = random.Next(20) == 0 ? float.NaN : round % 4 == 0 ? MathF.Round(v * 300f) / 300f : v;
        }
        return column;
    }

    [Fact]
    public void AsymmetricSigma_StrictHighLooseLow()
    {
        // 9 clean + 1 high outlier. Strict high rejects, loose high keeps.
        float[] column = [0.50f, 0.51f, 0.49f, 0.50f, 0.51f, 0.49f, 0.50f, 0.51f, 0.49f, 0.65f];

        var (_, maskStrict) = RejectWithMask(column, low: 10f, high: 2f, maxIter: 1);
        var (_, maskLoose) = RejectWithMask(column, low: 10f, high: 20f, maxIter: 1);

        maskStrict[9].ShouldBe(0f);
        maskLoose[9].ShouldBe(1f);
    }

    [Fact]
    public void TooFewSamples_ReturnsAllKept()
    {
        float[] column = [0.5f, 100.0f];

        var (kept, mask) = RejectWithMask(column);

        kept.ShouldBe(2);
        foreach (var m in mask) m.ShouldBe(1f);
    }

    [Fact]
    public void DegenerateAllZeroVariance_NoRejections()
    {
        float[] column = [0.5f, 0.5f, 0.5f];

        var (kept, mask) = RejectWithMask(column);

        kept.ShouldBe(3);
        foreach (var m in mask) m.ShouldBe(1f);
    }

    [Fact]
    public void MaskLengthMismatch_Throws()
    {
        var rejector = new WinsorizedSigmaClipRejector();
        var column = new float[5];
        var mask = new float[4];

        Should.Throw<ArgumentException>(() => rejector.Reject(column, mask));
    }
}

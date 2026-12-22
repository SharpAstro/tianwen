using System;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging.Degradation;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>#1241: the grain of a stack of demosaiced frames, drawn the way the stack makes it.</summary>
[Collection("Imaging")]
public sealed class SensorNoiseTests
{
    private const int Size = 256;

    /// <summary>The likenesses read on empty sky of five demosaiced masters (next pixel 0.47, 0.36, 0.47 and diagonal 0.28, 0.11,
    /// 0.28 in red, green and blue; red with green 0.11 at one pixel), which nothing here is fitted to.</summary>
    [Fact]
    public void RedAndBlueAreSmootherThanGreenAsInADemosaicedMaster()
    {
        var fields = SensorNoise.Fields(Size, 16, new Random(3), [0.8, 1.0, 0.9]);
        fields.Length.ShouldBe(3);
        foreach (var field in fields)
        {
            field.Average(static v => (double)v).ShouldBe(0.0, 1e-3);
            field.Average(static v => (double)v * v).ShouldBe(1.0, 1e-3);
        }
        (double Next, double Diagonal)[] photo = [(0.47, 0.28), (0.36, 0.11), (0.47, 0.28)];
        for (var c = 0; c < 3; c++)
        {
            ((Likeness(fields[c], fields[c], 1, 0) + Likeness(fields[c], fields[c], 0, 1)) / 2.0).ShouldBe(photo[c].Next, 0.05, $"colour {c}, the next pixel");
            Likeness(fields[c], fields[c], 1, 1).ShouldBe(photo[c].Diagonal, 0.05, $"colour {c}, the diagonal");
        }
        Likeness(fields[0], fields[1], 0, 0).ShouldBe(0.10, 0.05, "red with green");
    }

    /// <summary>Only the colours' ratios count, not the unit they are given in, and one seed is one draw.</summary>
    [Fact]
    public void TheUnitOfTheNoiseDoesNotCount()
    {
        var adu = SensorNoise.Fields(32, 4, new Random(9), [160.0, 200.0, 180.0]);
        var unit = SensorNoise.Fields(32, 4, new Random(9), [0.0016, 0.002, 0.0018]);
        var other = SensorNoise.Fields(32, 4, new Random(10), [160.0, 200.0, 180.0]);
        for (var c = 0; c < 3; c++)
        {
            for (var i = 0; i < adu[c].Length; i++)
            {
                unit[c][i].ShouldBe(adu[c][i], 1e-3f);
            }
        }
        other[0].ShouldNotBe(adu[0]);
    }

    [Theory]
    [InlineData(1.0, 1.0)]
    [InlineData(1.0, 0.0, 1.0)]
    [InlineData(1.0, double.NaN, 1.0)]
    public void ANoiseThatIsNoColourSensorsIsRefused(params double[] sigmas)
        => Should.Throw<ArgumentException>(() => SensorNoise.Fields(32, 4, new Random(1), sigmas));

    private static double Likeness(float[] a, float[] b, int dx, int dy)
    {
        var sum = 0.0;
        for (var y = 0; y < Size - dy; y++)
        {
            for (var x = 0; x < Size - dx; x++)
            {
                sum += (double)a[((y + dy) * Size) + x + dx] * b[(y * Size) + x];
            }
        }
        return sum / ((Size - dx) * (Size - dy));
    }
}

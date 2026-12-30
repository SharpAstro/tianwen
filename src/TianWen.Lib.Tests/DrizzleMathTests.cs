using System;
using System.IO;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The drizzle's arithmetic as a graphics card can repeat it (<see cref="DrizzleMath"/>): with no division, no root and nothing in double. That it gives the card's bits is the card's tests' to
/// say; here, that it is as right as what it replaced.
/// </summary>
public class DrizzleMathTests
{
    /// <summary>
    /// Each contribution of cells of 60 is judged three ways: from sums in double, which is the truth, and from the float sums that the stacker keeps, by the test as it is and by the one before
    /// it, in double with a division and a root. How bright the cell is, counted in its noise, says how many digits of the sums cancel.
    /// </summary>
    [Theory]
    [InlineData(0f, 0)]
    [InlineData(10f, 2)]
    [InlineData(100f, 30)]
    [InlineData(1000f, 3000)]
    public void TheTestWithoutARoot_IsWrongNoMoreOftenThanTheOneItReplaced(float brightness, int mostWrong)
    {
        const int Cells = 10_000, Contributions = 60;
        var random = new Random(1);
        var clip = new DrizzleClip(3f, 5f);
        var (leftOut, wrong, wrongBefore) = (0, 0, 0);
        for (var cell = 0; cell < Cells; cell++)
        {
            var (values, areas) = (new float[Contributions], new float[Contributions]);
            var (sum, weight, squares) = (0f, 0f, 0f);
            var (trueSum, trueWeight, trueSquares) = (0d, 0d, 0d);
            for (var i = 0; i < Contributions; i++)
            {
                var noise = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Sin(2 * Math.PI * random.NextDouble());
                // Every twentieth one five times as noisy, so there is something to leave out.
                values[i] = (float)(0.02 * (brightness + (noise * (i % 20 == 0 ? 5 : 1))));
                areas[i] = (float)random.NextDouble();
                var weighted = values[i] * areas[i];
                sum += weighted;
                weight += areas[i];
                squares += values[i] * weighted;
                trueSum += (double)values[i] * areas[i];
                trueWeight += areas[i];
                trueSquares += (double)values[i] * values[i] * areas[i];
            }
            for (var i = 0; i < Contributions; i++)
            {
                var right = InDouble(clip, values[i], areas[i], trueSum, trueWeight, trueSquares);
                leftOut += right ? 0 : 1;
                wrong += clip.Keeps(values[i], areas[i], sum, weight, squares, 0f) == right ? 0 : 1;
                wrongBefore += InDouble(clip, values[i], areas[i], sum, weight, squares) == right ? 0 : 1;
            }
        }

        leftOut.ShouldBeGreaterThan(8_000, "there is something to leave out");
        wrong.ShouldBeLessThanOrEqualTo(mostWrong, $"of {Cells * Contributions}; the one before was wrong {wrongBefore} times");
        wrong.ShouldBeLessThanOrEqualTo((int)(1.2 * wrongBefore) + 2, "no more often than the one before");
    }

    /// <summary>
    /// The shader compiler takes the file as it is, so it holds nothing that only C# reads. A product that is added to without <c>product(a, b)</c> gives another last digit on a card, which only a
    /// card's test sees, so the ones that need no such care are few and named here.
    /// </summary>
    [Fact]
    public void EveryProductThatSomethingIsAddedTo_IsWrittenAsOne()
    {
        if (NoWallClockDeadlineTests.FindSourceRoot() is not { } root)
        {
            return;
        }

        var lines = File.ReadAllLines(Path.Combine(root, "TianWen.Lib", "Imaging", "Stacking", "DrizzleMath.cs"));
        lines.SelectMany(static line => line).ShouldAllBe(static c => c < 128, "the shader compiler reads ASCII only");

        string[] bare = [.. lines.Select(static line => line.Trim()).Where(static line => line.Contains(" * ", StringComparison.Ordinal) && !line.StartsWith("//", StringComparison.Ordinal))];
        // Compared and not added to, or handed to product() with nothing added.
        bare.ShouldBe([
            "float allowed = product(slopeScale * slope, others);",
            "bool notTooHigh = over <= 0.0f || over * over <= highSigma * highSigma * spread;",
            "bool notTooLow = under <= 0.0f || under * under <= lowSigma * lowSigma * spread;"]);
    }

    /// <summary>The test as it was: the mean and the spread of the others by a division and a root, in double.</summary>
    private static bool InDouble(DrizzleClip clip, double value, double area, double sum, double weight, double squares)
    {
        var others = weight - area;
        if (others < clip.MinOtherWeight)
        {
            return true;
        }
        var mean = (sum - (value * area)) / others;
        var variance = ((squares - (value * value * area)) / others) - (mean * mean);
        if (variance <= 0)
        {
            return true;
        }
        var spread = Math.Sqrt(variance);
        return value - mean <= clip.HighSigma * spread && mean - value <= clip.LowSigma * spread;
    }
}

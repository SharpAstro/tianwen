using System;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>What a frame's sky is read on place by place (#2815): the picture's blocks, what is read between them, and the robust mean of a block.</summary>
[Collection("Imaging")]
public class BlockGridTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(272, 272, 32)]
    [InlineData(272, 272, 64)]
    [InlineData(1001, 750, 32)]
    [InlineData(40, 9, 32)]
    public void APictureIsDividedEvenly(int width, int height, int side)
    {
        var grid = BlockGrid.For(width, height, side);

        (grid.Columns * grid.ColumnWidth).ShouldBe(width, 1e-3f);
        (grid.Rows * grid.RowHeight).ShouldBe(height, 1e-3f);
        grid.ColumnWidth.ShouldBeInRange(Math.Min(width, 0.75f * side), 1.5f * side);
        grid.RowHeight.ShouldBeInRange(Math.Min(height, 0.75f * side), 1.5f * side);
    }

    /// <summary>A sky that slopes is read as it is, out to the picture's last pixel and not to the outermost block's middle.</summary>
    [Fact]
    public void ASlopeIsReadExactlyUpToTheEdge()
    {
        var grid = BlockGrid.For(272, 200, 64);
        // A pixel's middle is its index, so a block's is half a pixel before the middle of its edges.
        static float Slope(float x, float y) => 100f + (0.3f * x) - (0.2f * y);
        var values = Enumerable.Range(0, grid.Blocks)
            .Select(i => Slope(((i % grid.Columns) + 0.5f) * grid.ColumnWidth - 0.5f, ((i / grid.Columns) + 0.5f) * grid.RowHeight - 0.5f)).ToArray();
        var surface = new BlockSurface([values], grid);

        foreach (var (x, y) in new[] { (0, 0), (271, 0), (0, 199), (271, 199), (136, 100), (3, 150) })
        {
            surface.At(0, x, y).ShouldBe(Slope(x, y), 1e-3f, $"({x}, {y})");
        }
    }

    [Fact]
    public void ABlockThatWasNotReadTakesItsNeighbours()
    {
        var grid = new BlockGrid(128, 96, 4, 3);
        float[] values = [1, 1, float.NaN, float.NaN, 1, 3, float.NaN, float.NaN, 1, 1, float.NaN, float.NaN];

        grid.Hold(values).ShouldBeTrue();

        values[2].ShouldBe(1f);
        values[6].ShouldBe(3f);
        // The next ring out has the ring before it and, within its own ring, nothing yet.
        values[3].ShouldBe(1f);
        values[7].ShouldBe(3f);
        values.ShouldAllBe(v => float.IsFinite(v));

        float[] none = [.. Enumerable.Repeat(float.NaN, grid.Blocks)];
        grid.Hold(none).ShouldBeFalse();
        none.ShouldAllBe(v => float.IsNaN(v));
    }

    /// <summary>Nearly the plain mean's noise on samples that are only noise, and as good as blind to a tenth of them being something else.</summary>
    [Fact]
    public void TheRobustMeanIsNearlyAsQuietAsTheMeanAndDoesNotSeeAFewOthers()
    {
        var rng = new Random(2815);
        const int Trials = 4000, Count = 100;
        var values = new float[Count];
        var scratch = new float[Count];
        double robust = 0, plain = 0, hit = 0;
        for (var t = 0; t < Trials; t++)
        {
            for (var i = 0; i < Count; i++)
            {
                values[i] = (float)(Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble()));
            }
            var mean = values.Average();
            var biweight = StatisticsHelper.BiweightMean(values, scratch);
            robust += (double)biweight * biweight;
            plain += (double)mean * mean;
            for (var i = 0; i < Count / 10; i++)
            {
                values[i] += 8f;
            }
            hit += StatisticsHelper.BiweightMean(values, scratch);
        }

        output.WriteLine($"variance over the mean's: {robust / plain:F3}; a tenth of the samples 8 sigma up move it by {hit / Trials:F4} sigma, the mean by 0.8");
        (robust / plain).ShouldBeLessThan(1.08);
        (hit / Trials).ShouldBeLessThan(0.05);
    }

    [Fact]
    public void WhereMostValuesAgreeToTheLastBitTheRobustMeanIsTheirs()
    {
        var scratch = new float[8];
        StatisticsHelper.BiweightMean([], scratch).ShouldBe(float.NaN);
        StatisticsHelper.BiweightMean([3f], scratch).ShouldBe(3f);
        StatisticsHelper.BiweightMean([2f, 2f, 2f, 2f], scratch).ShouldBe(2f);
        StatisticsHelper.BiweightMean([2f, 2.1f, 2f, 2f, 9f], scratch).ShouldBe(2f);
    }

    /// <summary>A sensor quieter than its own step: over half the samples are one count, and how far they spread is read off the next one.</summary>
    [Fact]
    public void TheSpreadOfCoarseCountsIsReadOffTheNextOne()
    {
        var (median, sigma) = StatisticsHelper.RobustSigma([.. Enumerable.Range(0, 20).Select(static i => i < 6 ? 101f : 100f)]);

        median.ShouldBe(100f);
        sigma.ShouldBe(0.74, 1e-3);
        StatisticsHelper.RobustSigma([5f, 5f, 5f]).Sigma.ShouldBe(0);
    }
}

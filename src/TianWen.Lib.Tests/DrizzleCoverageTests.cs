using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using CommunityToolkit.HighPerformance;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>Whether the frames of a colour camera feed every cell of a drizzle, read off where they lie (<see cref="DrizzleCoverage"/>).</summary>
public class DrizzleCoverageTests(ITestOutputHelper output)
{
    private const int Width = 600, Height = 400;

    private static float Share(IEnumerable<Matrix3x2> frames) => DrizzleCoverage.ThinShare([.. frames], Width, Height, pixfrac: 1f);

    /// <summary>Moved by whole pixels a photosite makes one cell, so what each cell gets can be counted on the fingers.</summary>
    [Theory]
    [InlineData(new[] { 0, 0 }, 1f)]
    [InlineData(new[] { 0, 0, 0, 0, 0, 0, 0, 0 }, 1f)] // frames on each other: a cell has one photosite however many they are
    [InlineData(new[] { 0, 0, 2, 0 }, 0.75f)] // red lands on every fourth cell, there from two photosites, and nowhere else
    [InlineData(new[] { 0, 0, 1, 0, 0, 1, 1, 1 }, 1f)] // every cell its one
    [InlineData(new[] { 0, 0, 1, 0, 0, 1, 1, 1, 2, 2, 3, 2, 2, 3 }, 0.25f)] // three of four cells a second one
    [InlineData(new[] { 0, 0, 1, 0, 0, 1, 1, 1, 2, 2, 3, 2, 2, 3, 3, 3 }, 0f)] // and all of them
    public void ACellHangsOnThePhotositeThatNoOtherStandsBeside(int[] moves, float expected)
        => Share(moves.Chunk(2).Select(static move => Matrix3x2.CreateTranslation(move[0], move[1]))).ShouldBe(expected);

    /// <summary>
    /// What a night may do and may not. A dither of 1.5 or 3 px feeds the cells of nearly every night of 8 frames, though most of them show the sky in one place; a mount that only drifts a pixel or none feeds those of
    /// none, and frames in two places only a part.
    /// </summary>
    [Theory]
    [InlineData(5, 3f, 85, 100)]
    [InlineData(8, 1.5f, 90, 100)]
    [InlineData(8, 3f, 97, 100)]
    [InlineData(12, 3f, 99, 100)]
    [InlineData(8, 0.2f, 0, 3)]
    [InlineData(40, 0.1f, 0, 3)]
    public void ANightThatWasDitheredFeedsItsCells(int frames, float dither, int least, int most)
    {
        var fed = Enumerable.Range(0, 100).Count(night =>
        {
            var rng = new Random((1000 * frames) + night);
            return Share([.. Enumerable.Range(0, frames).Select(_ => Matrix3x2.CreateTranslation(100f + (dither * Gaussian(rng)), 50f + (dither * Gaussian(rng))))]) <= DrizzleStrategy.MostThinlyCovered;
        });
        output.WriteLine($"{frames} frames dithered by {dither} px: {fed} of 100 nights");

        fed.ShouldBeInRange(least, most);
    }

    [Fact]
    public void FramesInTwoPlacesFeedAPartOfTheCells()
        => Share(Enumerable.Range(0, 40).Select(static f => Matrix3x2.CreateTranslation(f % 2 == 0 ? Vector2.Zero : new Vector2(17.4f, 5.3f)))).ShouldBeInRange(0.5f, 0.9f);

    /// <summary>After a meridian flip the frames lie the other way round: they are dithered as before, and an edge that only some of them reach is not asked about, be it one that two frames cannot feed.</summary>
    [Theory]
    [InlineData(6)]
    [InlineData(10)]
    public void FramesOnBothSidesOfTheMeridianAreAskedAboutWhereNearlyAllOfThemReach(int before)
    {
        var rng = new Random(7);
        var turned = Matrix3x2.CreateRotation(MathF.PI, new Vector2(Width / 2f, Height / 2f));

        Share(Enumerable.Range(0, 12).Select(f => (f < before ? Matrix3x2.Identity : turned) * Matrix3x2.CreateTranslation((f < before ? 0f : 90f) + (3f * Gaussian(rng)), 3f * Gaussian(rng)))).ShouldBe(0f);
    }

    [Fact]
    public void FramesThatSayNothingFeedNothing()
    {
        Share([]).ShouldBe(1f);
        Share([default, default]).ShouldBe(1f, "a transform that puts all on one point places nothing");
        Share([default, .. Enumerable.Range(0, 8).Select(static f => RgbBayerSyntheticFixture.Moved(f)).Select(static moved => Matrix3x2.CreateTranslation((float)moved.DX, (float)moved.DY))]).ShouldBe(0f);
    }

    /// <summary>The drizzle itself: a photosite that is left out as a defect leaves a hole in frames that were hardly moved, and none in those that were, which is what is asked beforehand.</summary>
    [Theory]
    [InlineData(3f, false)]
    [InlineData(0.05f, true)]
    public async Task ADefectLeavesAHoleWhereTheAnswerSaysSo(float dither, bool holes)
    {
        const int Side = 128, Margin = 12, Canvas = Side + (2 * Margin), Frames = 8;
        var rng = new Random(11);
        Matrix3x2[] places = [.. Enumerable.Range(0, Frames).Select(_ => Matrix3x2.CreateTranslation(Margin + Math.Clamp(dither * Gaussian(rng), -9f, 9f), Margin + Math.Clamp(dither * Gaussian(rng), -9f, 9f)))];
        var defects = new BitMatrix(Side, Side);
        for (var i = 0; i < 60; i++)
        {
            defects[rng.Next(40, 88), rng.Next(40, 88)] = true;
        }
        var frames = places.Select(static place =>
        {
            var plane = new float[Side, Side];
            plane.AsSpan2D().Fill(500f);
            return new RawBayerFrame(new Image([plane], BitDepth.Float32, maxValue: 65535f, minValue: 0f, pedestal: 0f, imageMeta: new ImageMeta { SensorType = SensorType.RGGB }), place);
        }).ToList();
        var job = DrizzleOutlierRejectionTests.BuildJob(frames, new IntegrationOptions(Rejector: StackingPipeline.BuildRejector(Frames), ApplyNormalization: false), Canvas, Canvas) with { BadPixelMask = [defects] };

        var stack = (await new DrizzleStrategy().RunAsync(job, TestContext.Current.CancellationToken)).Master;

        var empty = Enumerable.Range(0, 3).Sum(c => Enumerable.Range(2 * Margin, Canvas - (4 * Margin)).Sum(y => Enumerable.Range(2 * Margin, Canvas - (4 * Margin)).Count(x => float.IsNaN(stack.GetChannelArray(c)[y, x]))));
        output.WriteLine($"dithered by {dither} px: {empty} cells without data");
        (empty > 0).ShouldBe(holes);
        (DrizzleCoverage.ThinShare(places, Side, Side, pixfrac: 1f) > DrizzleStrategy.MostThinlyCovered).ShouldBe(holes);
    }

    private static float Gaussian(Random rng) => (float)(Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Sin(2.0 * Math.PI * rng.NextDouble()));
}

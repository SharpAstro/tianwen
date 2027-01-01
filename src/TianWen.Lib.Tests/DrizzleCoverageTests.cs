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

    private static DrizzleFeed Feed(IEnumerable<Matrix3x2> frames) => DrizzleCoverage.Of([.. frames], Width, Height, pixfrac: 1f);

    private static float Share(IEnumerable<Matrix3x2> frames) => Feed(frames).ThinShare;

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

    /// <summary>Moved by halves and quarters: where a cell's light comes from on average, over the four cells of the pattern; a cell that gets none counts as a whole pixel off.</summary>
    [Theory]
    [InlineData(new[] { 0f, 0f }, 3 * 1.0)] // red lands on every fourth cell, in its middle, and nowhere else
    [InlineData(new[] { 0f, 0f, 1f, 0f, 0f, 1f, 1f, 1f }, 0.0)] // and here on every one
    [InlineData(new[] { 0f, 0f, 1f, 0f, 0f, 1f, 1f, 1f, 0.5f, 0f }, 2 * (1 / 6.0) * (1 / 6.0))] // half of a drop for two cells each, half a pixel beside their middles, beside the whole one that each has
    [InlineData(new[] { 0.5f, 0f, 0.5f, 1f }, 4 * 0.25)] // each photosite between two cells: both show what lies between them
    [InlineData(new[] { 0.25f, 0f, 1f, 0f, 0f, 1f, 1f, 1f }, (0.25 * 0.25) + (0.15 * 0.15))] // a cell's one drop a quarter to the right, and a quarter of it in the next cell, beside the whole one there
    [InlineData(new[] { -0.25f, 0f, 0.25f, 0f, 1f, 0f, 0f, 1f, 1f, 1f }, 0.0)] // one to the left and one to the right are in the middle together
    public void ACellShowsWhereItsLightComesFrom(float[] moves, double squares)
        => Feed(moves.Chunk(2).Select(static move => Matrix3x2.CreateTranslation(move[0], move[1]))).OffMiddle.ShouldBe((float)Math.Sqrt(squares / 4), 1e-4f);

    /// <summary>
    /// Not only how far a night is dithered counts, but how often: of 5 frames three in four nights feed the cells evenly enough to be drizzled unasked, and nearly all do of 10. Frames that lie on
    /// each other but for a twentieth of a pixel give half of their cells light from both sides alike, and next to none of it.
    /// </summary>
    [Theory]
    [InlineData(5, 3f, 58, 88)]
    [InlineData(10, 3f, 92, 100)]
    [InlineData(20, 3f, 98, 100)]
    [InlineData(20, 0.05f, 0, 0)]
    public void ANightNeedsFramesInManyPlaces(int frames, float dither, int least, int most)
    {
        var even = Enumerable.Range(0, 100).Count(night =>
        {
            var rng = new Random((1000 * frames) + night);
            return !DrizzleStrategy.IsPoorlyFed(Feed([.. Enumerable.Range(0, frames).Select(_ => Matrix3x2.CreateTranslation(100f + (dither * Gaussian(rng)), 50f + (dither * Gaussian(rng))))]));
        });
        output.WriteLine($"{frames} frames dithered by {dither} px: {even} of 100 nights");

        even.ShouldBeInRange(least, most);
    }

    /// <summary>
    /// The drizzle itself: its stars are off by a twentieth to a tenth of what is asked beforehand, be the night one of many places or of few, so the question is the right one, also since each cell's light is put
    /// back to its middle (<see cref="DrizzlePlaces"/>), before which it was a tenth to a seventh. Against a drizzle of
    /// frames on a raster of a sixteenth of a cell, for a drop makes a star wider and that is no fault.
    /// </summary>
    [Fact]
    public async Task AStarIsOffByWhatItsCellsAreFedBesideTheirMiddle()
    {
        const int Side = 128, Margin = 12, Canvas = Side + (2 * Margin);
        (Vector2 At, float Peak)[] stars = [.. Enumerable.Range(0, 25).Select(static i => (new Vector2(Margin + 24 + (20 * (i % 5)) + (0.37f * (i % 7)), Margin + 24 + (20 * (i / 5)) + (0.23f * (i % 9))), 20_000f))];
        var truth = await StackAsync(Enumerable.Range(0, 64).Select(static i => new Vector2(0.25f * (i % 8), 0.25f * (i / 8))));

        var rng = new Random(5);
        List<(float Off, double Error)> nights = [];
        foreach (var (places, frames) in new[] { (30, 30), (12, 12), (3, 30), (2, 20), (5, 5), (4, 24) })
        {
            Vector2[] visited = [.. Enumerable.Range(0, places).Select(_ => new Vector2(Math.Clamp(3f * Gaussian(rng), -9f, 9f), Math.Clamp(3f * Gaussian(rng), -9f, 9f)))];
            Vector2[] moves = [.. Enumerable.Range(0, frames).Select(f => visited[f % places] + new Vector2(0.05f * Gaussian(rng), 0.05f * Gaussian(rng)))];
            var off = DrizzleCoverage.Of([.. moves.Select(static move => Matrix3x2.CreateTranslation(move))], Side, Side, pixfrac: 1f).OffMiddle;
            var error = ErrorAtTheStars(await StackAsync(moves), truth);
            output.WriteLine($"{frames} frames in {places} places: {off:0.000} px beside the middle, and the stars {100 * error:0.0} % off, {100 * error / off:0.0} % a pixel");
            nights.Add((off, error));
        }

        nights.Min(static night => night.Off).ShouldBeLessThan(0.15f);
        nights.Max(static night => night.Off).ShouldBeGreaterThan(0.35f);
        nights.ShouldAllBe(static night => night.Error > 0.035 * night.Off && night.Error < 0.1 * night.Off);

        async Task<Image> StackAsync(IEnumerable<Vector2> moves)
        {
            var frames = moves.Select(move =>
            {
                var plane = new float[Side, Side];
                plane.AsSpan2D().Fill(500f);
                foreach (var (at, peak) in stars)
                {
                    // Where the frame shows it; nothing of it is left 8 px on.
                    var here = at - move - new Vector2(Margin);
                    for (var y = Math.Max(0, (int)here.Y - 8); y < Math.Min(Side, (int)here.Y + 10); y++)
                    {
                        for (var x = Math.Max(0, (int)here.X - 8); x < Math.Min(Side, (int)here.X + 10); x++)
                        {
                            plane[y, x] += peak * MathF.Exp(-Vector2.DistanceSquared(new Vector2(x, y), here) / (2f * 1.2f * 1.2f));
                        }
                    }
                }
                return new RawBayerFrame(new Image([plane], BitDepth.Float32, maxValue: 65535f, minValue: 0f, pedestal: 0f, imageMeta: new ImageMeta { SensorType = SensorType.RGGB }), Matrix3x2.CreateTranslation(move + new Vector2(Margin)));
            }).ToList();
            var job = DrizzleOutlierRejectionTests.BuildJob(frames, new IntegrationOptions(ApplyNormalization: false), Canvas, Canvas);
            return (await new DrizzleStrategy().RunAsync(job, TestContext.Current.CancellationToken)).Master;
        }

        // Red's, root mean square over the pixels round each star, as a share of its peak.
        double ErrorAtTheStars(Image stack, Image whole)
        {
            var (plane, right) = (stack.GetChannelArray(0), whole.GetChannelArray(0));
            var each = stars.Select(star =>
            {
                var (sum, n, peak) = (0.0, 0, 0f);
                for (var y = (int)star.At.Y - 6; y <= (int)star.At.Y + 7; y++)
                {
                    for (var x = (int)star.At.X - 6; x <= (int)star.At.X + 7; x++)
                    {
                        if (Vector2.DistanceSquared(new Vector2(x, y), star.At) < 36f && !float.IsNaN(plane[y, x]))
                        {
                            (sum, n, peak) = (sum + Math.Pow(plane[y, x] - right[y, x], 2), n + 1, MathF.Max(peak, right[y, x]));
                        }
                    }
                }
                return Math.Sqrt(sum / n) / (peak - right[2 * Margin, 2 * Margin]);
            });
            return each.Average();
        }
    }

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
        Feed([]).ShouldBe(new DrizzleFeed(1f, 1f));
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
        (DrizzleCoverage.Of(places, Side, Side, pixfrac: 1f).ThinShare > DrizzleStrategy.MostThinlyCovered).ShouldBe(holes);
    }

    private static float Gaussian(Random rng) => (float)(Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Sin(2.0 * Math.PI * rng.NextDouble()));
}

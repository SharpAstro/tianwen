using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>A drawn photo whose red lies up to 0.8 px off its green, and two plates of it: with each colour of a star taken out where it lies, and all at one
/// place.</summary>
public sealed class RedApartFixture : IAsyncLifetime
{
    internal static readonly (double Dx, double Dy, double Larger) Red = (.45, -.2, 4e-4);

    internal ClassicalStarRemoverTests.Field Field { get; } = ClassicalStarRemoverTests.MakeField(3, red: Red);

    internal StarlessPlate WhereItLies { get; private set; } = null!;

    internal StarlessPlate AtOnePlace { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        using var hold = ScratchMemory.HoldStartsAsNaN();
        var ct = TestContext.Current.CancellationToken;
        var whereItLies = ClassicalStarRemover.BuildAsync(Field.Image, cancellationToken: ct);
        var atOnePlace = ClassicalStarRemover.BuildAsync(Field.Image, StarlessPlateOptions.Default with { ColourGapPx = 0f }, cancellationToken: ct);
        await Task.WhenAll(whereItLies, atOnePlace);
        (WhereItLies, AtOnePlace) = (await whereItLies, await atOnePlace);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// The truth builder on a photo whose red does not lie on its green (#2926, <see cref="ColoursOnGreen"/>): a star's red goes where it lies, a filled place
/// has the grain of the photo there, and everything else is the photo's own.
/// </summary>
public class ColoursOnGreenTests(RedApartFixture built, ITestOutputHelper output) : IClassFixture<RedApartFixture>
{
    private const int Size = ClassicalStarRemoverTests.Size;
    private const double Sigma = ClassicalStarRemoverTests.Sigma;

    [Fact]
    public void WhereRedLiesIsReadOffTheStars()
    {
        var (corner, red) = (Math.Sqrt(2) * (Size - 1) / 2, RedApartFixture.Red);

        output.WriteLine($"red ({built.WhereItLies.Colours.Red.X:0.000}, {built.WhereItLies.Colours.Red.Y:0.000}), {built.WhereItLies.Colours.Larger.X * corner:0.000} px more in the corners; {built.WhereItLies.Colours}");
        ((double)built.WhereItLies.Colours.Red.X).ShouldBe(red.Dx, .03);
        ((double)built.WhereItLies.Colours.Red.Y).ShouldBe(red.Dy, .03);
        (built.WhereItLies.Colours.Larger.X * corner).ShouldBe(red.Larger * corner, .05);
        built.WhereItLies.Colours.Blue.ShouldBe(Vector2.Zero);
        built.AtOnePlace.Colours.IsZero.ShouldBeTrue();
    }

    [Fact]
    public void ASmallStarsRedGoesWhereItLies()
    {
        var (own, green, blue) = (LeftAtSmallStars(built.WhereItLies, 0), LeftAtSmallStars(built.WhereItLies, 1), LeftAtSmallStars(built.WhereItLies, 2));
        var (one, greenAtOne) = (LeftAtSmallStars(built.AtOnePlace, 0), LeftAtSmallStars(built.AtOnePlace, 1));

        output.WriteLine($"left at {own.Stars} small stars, noises: red {own.Left:0.00}, green {green.Left:0.00}, blue {blue.Left:0.00}, {own.Filled:P0} of them filled; "
            + $"at one place red {one.Left:0.00}, green {greenAtOne.Left:0.00}, {one.Filled:P0} filled");
        own.Left.ShouldBeLessThan(green.Left + .15); // as clean as the colour that never moved
        own.Left.ShouldBeLessThan(one.Left / 2);
        green.Left.ShouldBeLessThan(greenAtOne.Left); // which the red beside it pulls the fit away from
        own.Filled.ShouldBeLessThan(one.Filled / 2);
    }

    // The scatter of plate less truth over the pixels of each star's core in one colour, in the photo's noises, and how many of the stars have a filled pixel there.
    private (double Left, int Stars, double Filled) LeftAtSmallStars(StarlessPlate plate, int channel)
    {
        var (values, truth) = (plate.Plate.GetChannelSpan(channel).ToArray(), built.Field.Truth[channel]);
        var (left, filled, stars) = (new List<double>(), 0, 0);
        foreach (var star in built.Field.Stars.Where(s => s.Peak is > 12 * Sigma and < 40 * Sigma && IsAlone(s)))
        {
            var (x, y) = channel == 0 ? ClassicalStarRemoverTests.InRed(star.X, star.Y, RedApartFixture.Red) : (star.X, star.Y);
            var (cx, cy, squares, isFilled) = ((int)Math.Round(x), (int)Math.Round(y), 0.0, false);
            for (var j = -1; j <= 1; j++)
            {
                for (var i = -1; i <= 1; i++)
                {
                    var at = ((cy + j) * Size) + cx + i;
                    squares += Math.Pow((values[at] - truth[at]) / Sigma, 2);
                    isFilled |= plate.Inpainted[cy + j, cx + i];
                }
            }
            stars++;
            if (isFilled)
            {
                filled++;
                continue;
            }
            left.Add(Math.Sqrt(squares / 9));
        }
        return (left.Order().ElementAt(left.Count / 2), stars, filled / (double)stars);
    }

    private bool IsAlone(ClassicalStarRemoverTests.Injected star)
        => star.X is > 40 and < Size - 40 && star.Y is > 40 and < Size - 40
            && built.Field.Stars.All(s => ReferenceEquals(s, star) || Math.Pow(s.X - star.X, 2) + Math.Pow(s.Y - star.Y, 2) > (s.Saturated ? 90 * 90 : 14 * 14));

    // Resampled as a whole, red would have another noise everywhere, half a sigma off the photo's.
    [Fact]
    public void AwayFromTheStarsEveryPixelIsThePhotosOwn()
    {
        for (var c = 0; c < 3; c++)
        {
            var plate = built.WhereItLies.Plate.GetChannelSpan(c);
            var photo = built.Field.Image.GetChannelSpan(c);
            var (same, away, most, over) = (0, 0, 0.0, 0);
            for (var i = 0; i < photo.Length; i++)
            {
                if (!built.WhereItLies.Subtracted[i / Size, i % Size] && !built.WhereItLies.Inpainted[i / Size, i % Size])
                {
                    away++;
                    same += plate[i] == photo[i] ? 1 : 0;
                    most = Math.Max(most, Math.Abs(plate[i] - photo[i]) / Sigma);
                    over += Math.Abs(plate[i] - photo[i]) > .2 * Sigma ? 1 : 0;
                }
            }
            output.WriteLine($"colour {c}: {same} of {away} pixels away from the stars to the bit, the furthest {most:0.000} noises off, {over} more than 0.2");
            away.ShouldBeGreaterThan(Size * Size / 2);
            most.ShouldBeLessThan(.6);
            over.ShouldBeLessThan(away / 1000);
        }
    }

    [Fact]
    public void AFilledPlaceHasTheGrainOfThePhotoRoundIt()
    {
        for (var c = 0; c < 3; c++)
        {
            var plate = built.WhereItLies.Plate.GetChannelSpan(c);
            var (inside, outside) = (new List<double>(), new List<double>());
            for (var y = 20; y < Size - 20; y++)
            {
                for (var x = 20; x < Size - 21; x++)
                {
                    var (filled, taken) = (built.WhereItLies.Inpainted[y, x] && built.WhereItLies.Inpainted[y, x + 1], built.WhereItLies.Subtracted[y, x] || built.WhereItLies.Subtracted[y, x + 1]);
                    var isEdge = filled && !(built.WhereItLies.Inpainted[y, x - 1] && built.WhereItLies.Inpainted[y, x + 2] && built.WhereItLies.Inpainted[y - 1, x] && built.WhereItLies.Inpainted[y + 1, x]);
                    if (filled ? !isEdge : !taken)
                    {
                        (filled ? inside : outside).Add(Math.Abs(plate[(y * Size) + x + 1] - plate[(y * Size) + x]));
                    }
                }
            }
            var grain = inside.Order().ElementAt(inside.Count / 2) / outside.Order().ElementAt(outside.Count / 2);
            output.WriteLine($"colour {c}: the grain of {inside.Count} filled pixels is {grain:0.000} of the sky's");
            grain.ShouldBe(1.0, .06);
        }
    }

    [Theory]
    [InlineData(1, .1f)]
    [InlineData(3, .1f)]
    [InlineData(3, 0f)]
    public async Task APhotoWhoseColoursLieTogetherIsLeftAsItIs(int channels, float from)
    {
        var field = ClassicalStarRemoverTests.MakeField(channels, red: from == 0f ? RedApartFixture.Red : default);

        (await ColoursOnGreen.LayAsync(field.Image, from, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    // By whole pixels the laid colour and what is carried back are exact.
    [Fact]
    public void WhatWasTakenGoesFromWhereTheColourLies()
    {
        const int width = 40, height = 32, off = 2, down = -1;
        var random = new Random(5);
        var planes = Enumerable.Range(0, 3).Select(_ => new float[height, width]).ToArray();
        foreach (var plane in planes)
        {
            for (var i = 0; i < plane.Length; i++)
            {
                plane[i / width, i % width] = i % width < 3 ? 0f : 1f + (float)random.NextDouble(); // three columns no frame reached
            }
        }
        var photo = new Image(planes, BitDepth.Float32, 2f, 0f, 0f, new ImageMeta { SensorType = SensorType.Color });
        var colours = ColoursOnGreen.Lay(photo, new ChannelShifts(new Vector2(off, down), Vector2.Zero, Vector2.Zero), TestContext.Current.CancellationToken);
        var (left, subtracted, inpainted) = (Enumerable.Range(0, 3).Select(c => CopyOf(colours.Laid.GetChannelArray(c))).ToArray(), new BitMatrix(height, width), new BitMatrix(height, width));
        foreach (var plane in left)
        {
            plane[10, 20] -= .5f;
        }
        subtracted[10, 20] = true;
        inpainted[20, 12] = inpainted[20, 13] = true; // the middle of a giant: a guess, and not marked as subtracted
        subtracted[20 + down, 12 + off] = true;
        // Red's filling, at levels no pixel of the photo has, and two of them: the light taken would give each pixel its own, the filling gives their level.
        (left[0][20, 12], left[0][20, 13]) = (10f, 20f);
        var beside = Math.Exp(-1 / (2 * 1.5 * 1.5)); // the weight of the filled pixel one along, ColoursOnGreen's Gaussian of 1.5 px
        var (first, second) = ((float)((10 + (20 * beside)) / (1 + beside)), (float)((20 + (10 * beside)) / (1 + beside)));
        var statistics = new StarlessPlateStatistics([], 0f, 0, 0f, 0f, [2.5f, 2.5f, 2.5f, 2.5f], [3f, 3f, 3f, 3f], 1f, 3f, 0f, [0f, 0f, 0f], 0);

        var back = colours.Back(new StarlessPlate(new Image(left, BitDepth.Float32, 2f, 0f, 0f, photo.ImageMeta), subtracted, inpainted, [], statistics), seed: 1, TestContext.Current.CancellationToken);

        var (red, green, blue) = (back.Plate.GetChannelArray(0), back.Plate.GetChannelArray(1), back.Plate.GetChannelArray(2));
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var (isHole, isRedHole) = (y == 20 && x is 12 or 13, y == 20 + down && x - off is 12 or 13);
                green[y, x].ShouldBe(left[1][y, x]);
                blue[y, x].ShouldBe(left[2][y, x]);
                if (isRedHole)
                {
                    red[y, x].ShouldBe(x == 12 + off ? first : second, 1.5f, "the filling's level, within its grain");
                }
                else
                {
                    red[y, x].ShouldBe(y == 10 + down && x == 20 + off ? planes[0][y, x] - .5f : planes[0][y, x], $"red at {x}, {y}");
                }
                back.Inpainted[y, x].ShouldBe(isHole || isRedHole, $"filled at {x}, {y}");
                back.Subtracted[y, x].ShouldBe((y == 10 && x == 20) || (y == 10 + down && x == 20 + off) || (y == 20 + (2 * down) && x == 12 + (2 * off)), $"subtracted at {x}, {y}");
            }
        }
        back.Statistics.InpaintFraction.ShouldBe(4f / ((width - 3) * height), 1e-6f);
        back.Colours.Red.ShouldBe(new Vector2(off, down));

        static float[,] CopyOf(float[,] plane)
        {
            var copy = new float[plane.GetLength(0), plane.GetLength(1)];
            Array.Copy(plane, copy, plane.Length);
            return copy;
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// #2280: an image turned and flipped (<see cref="Image.RotatedAsync"/>, <see cref="Image.Reoriented"/>), and the plate solution that goes
/// with it (<see cref="WCS.ReorientedBy"/>).
/// </summary>
[Collection("Imaging")]
public sealed class ImageRotateTests
{
    private const double Scale = 4e-4;

    private static Image Make(int width, int height, Func<int, int, float> value, ImageMeta meta = default)
    {
        var plane = new float[height, width];
        var (min, max) = (float.PositiveInfinity, float.NegativeInfinity);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                plane[y, x] = value(x, y);
                (min, max) = (MathF.Min(min, plane[y, x]), MathF.Max(max, plane[y, x]));
            }
        }
        return new Image([plane], BitDepth.Float32, max, min, 0f, meta);
    }

    // The image as rows of digits, top row first, as it is shown.
    private static string[] Rows(Image image)
    {
        var rows = new string[image.Height];
        for (var y = 0; y < rows.Length; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                rows[y] += image[0, y, x].ToString("0");
            }
        }
        return rows;
    }

    /// <summary>Clockwise is clockwise to the eye, and the flip comes before the turn.</summary>
    [Theory]
    [InlineData(ImageFlip.None, 90, new[] { "41", "52", "63" })]
    [InlineData(ImageFlip.None, 180, new[] { "654", "321" })]
    [InlineData(ImageFlip.None, 270, new[] { "36", "25", "14" })]
    [InlineData(ImageFlip.None, -90, new[] { "36", "25", "14" })]
    [InlineData(ImageFlip.None, 360, new[] { "123", "456" })]
    [InlineData(ImageFlip.Horizontal, 0, new[] { "321", "654" })]
    [InlineData(ImageFlip.Vertical, 0, new[] { "456", "123" })]
    [InlineData(ImageFlip.Horizontal, 90, new[] { "63", "52", "41" })]
    public async Task AFlipAndAQuarterTurnMoveEveryPixelWhole(ImageFlip flip, double angle, string[] expected)
    {
        var image = Make(3, 2, static (x, y) => 1 + x + (3 * y));
        var map = PixelGridMap.For(3, 2, flip, angle);

        map.IsExact.ShouldBeTrue();
        Rows(await image.RotatedAsync(map, TestContext.Current.CancellationToken)).ShouldBe(expected);
    }

    /// <summary>Another angle resamples: the picture keeps its middle and its light, and grows to hold its corners, which are empty.</summary>
    [Fact]
    public async Task AnotherAngleKeepsAStarWhereTheMapSaysAndLeavesTheCornersEmpty()
    {
        var (starX, starY) = (60.0, 20.0);
        var image = Make(100, 60, (x, y) => 0.1f + (0.8f * (float)Math.Exp(-(((x - starX) * (x - starX)) + ((y - starY) * (y - starY))) / 8.0)));
        var map = PixelGridMap.For(100, 60, ImageFlip.None, 30);

        var turned = await image.RotatedAsync(map, TestContext.Current.CancellationToken);

        (turned.Width, turned.Height).ShouldBe((117, 102), "100 cos 30 + 60 sin 30 by 100 sin 30 + 60 cos 30");
        float.IsNaN(turned[0, 0, 0]).ShouldBeTrue();
        float.IsNaN(turned[0, 101, 116]).ShouldBeTrue();
        var (sumX, sumY, sum) = (0.0, 0.0, 0.0);
        var (toX, toY) = map.Apply(starX, starY);
        for (var y = (int)toY - 8; y <= (int)toY + 8; y++)
        {
            for (var x = (int)toX - 8; x <= (int)toX + 8; x++)
            {
                var light = turned[0, y, x] - 0.1;
                (sumX, sumY, sum) = (sumX + (light * x), sumY + (light * y), sum + light);
            }
        }
        (sumX / sum).ShouldBe(toX, 0.02);
        (sumY / sum).ShouldBe(toY, 0.02);
        sum.ShouldBe(0.8 * 8 * Math.PI, 0.2, "the star has the light it had");
    }

    /// <summary>The sky under a place in the picture is the same before and after, distortion included, both ways.</summary>
    [Theory]
    [InlineData(ImageFlip.None, 90)]
    [InlineData(ImageFlip.None, 180)]
    [InlineData(ImageFlip.Horizontal, 0)]
    [InlineData(ImageFlip.Vertical, 270)]
    [InlineData(ImageFlip.None, 33.3)]
    [InlineData(ImageFlip.Horizontal, -71.9)]
    public void TheSkyStaysUnderThePicture(ImageFlip flip, double angle)
    {
        double[,] Terms(double a, double b) => new[,] { { 0, 0, b, 0 }, { 0, a, b / 2000, 0 }, { a, 0, 0, 0 }, { b / 1000, 0, 0, 0 } };
        var wcs = new WCS(5.5, -8.2)
        {
            CRPix1 = 1500, CRPix2 = 1000,
            CD1_1 = -3.9e-4, CD1_2 = 2.1e-5, CD2_1 = 1.9e-5, CD2_2 = 4.0e-4,
            SipOrder = 3,
            SipA = Terms(2e-6, -1e-6), SipB = Terms(-1.5e-6, 3e-6), SipAP = Terms(-2e-6, 1e-6), SipBP = Terms(1.5e-6, -3e-6),
        };
        var map = PixelGridMap.For(3000, 2000, flip, angle);

        var turned = wcs.ReorientedBy(map);

        foreach (var (x, y) in new[] { (0.0, 0.0), (1500.0, 1000.0), (2999.0, 1999.0), (400.0, 1800.0) })
        {
            var (newX, newY) = map.Apply(x, y);
            var sky = wcs.PixelToSky(x, y).ShouldNotBeNull();
            var skyAfter = turned.PixelToSky(newX, newY).ShouldNotBeNull();
            skyAfter.RA.ShouldBe(sky.RA, 1e-10);
            skyAfter.Dec.ShouldBe(sky.Dec, 1e-9);

            var back = wcs.SkyToPixel(sky.RA, sky.Dec).ShouldNotBeNull();
            var (backX, backY) = map.Apply(back.X, back.Y);
            var backAfter = turned.SkyToPixel(sky.RA, sky.Dec).ShouldNotBeNull();
            backAfter.X.ShouldBe(backX, 1e-6, "the inverse distortion is turned too");
            backAfter.Y.ShouldBe(backY, 1e-6);
        }
    }

    /// <summary>What the metadata says in pixels turns with them, and what only held along the old axes is gone.</summary>
    [Fact]
    public void TheMetadataFollowsThePixelGrid()
    {
        var meta = new ImageMeta
        {
            PixelSizeX = 3f, PixelSizeY = 5f, BinX = 1, BinY = 2, DeclaredPixelScale = 1.5f,
            DataSection = new PixelRect(3, 0, 13, 8),
            StackSection = new PixelRect(2, 1, 13, 6),
            BiasSection = new PixelRect(0, 0, 2, 8),
            LimbEdge = 2.5,
            Alignment = new AlignmentProvenance("Sidereal", CanvasOriginX: 4, CanvasOriginY: 6, ReferenceFrame: "ref.fits", DriftPxPerHour: new Vector2(4f, 6f)),
        };

        var turned = Make(16, 8, static (x, _) => x, meta).Reoriented(PixelGridMap.For(16, 8, ImageFlip.None, 90)).ImageMeta;

        (turned.PixelSizeX, turned.PixelSizeY, turned.BinX, turned.BinY).ShouldBe((5f, 3f, 2, 1));
        turned.DeclaredPixelScale.ShouldBe(1.5f);
        turned.DataSection.ShouldBe(new PixelRect(0, 3, 8, 13));
        turned.StackSection.ShouldBe(new PixelRect(1, 2, 6, 13));
        turned.BiasSection.ShouldBe(new PixelRect(0, 0, 8, 2), "the left edge is at the top now");
        turned.LimbEdge.ShouldBe(2.5);
        var alignment = turned.Alignment.ShouldNotBeNull();
        (alignment.CanvasOriginX, alignment.CanvasOriginY).ShouldBe((null, null));
        (alignment.Basis, alignment.ReferenceFrame).ShouldBe(("Sidereal", "ref.fits"));
        alignment.DriftPxPerHour.ShouldBe(new Vector2(-6f, 4f), "what moved down moves left");
    }

    [Fact]
    public void ARawColourMosaicIsNotTurned()
        => Should.Throw<InvalidOperationException>(() => Make(8, 8, static (x, _) => x, new ImageMeta { SensorType = SensorType.RGGB })
            .Reoriented(PixelGridMap.For(8, 8, ImageFlip.Horizontal, 0))).Message.ShouldContain("Debayer");

    /// <summary>A map states the size it was made for; an image of another size is refused by name, whatever the map would do to its corners.</summary>
    [Fact]
    public void ReorientedRefusesAMapMadeForAnotherSize()
    {
        var image = Make(6, 4, static (x, y) => x + y);

        var message = Should.Throw<ArgumentException>(() => image.Reoriented(PixelGridMap.For(3, 2, ImageFlip.Horizontal, 90))).Message;

        message.ShouldContain("3 x 2");
        message.ShouldContain("6 x 4");
        Should.NotThrow(() => image.Reoriented(PixelGridMap.For(6, 4, ImageFlip.Horizontal, 90)));
    }

    [Fact]
    public async Task RotatedAsyncRefusesAMapMadeForAnotherSize()
    {
        var image = Make(6, 4, static (x, y) => x + y);

        // A smaller image under a bigger map: no corner leaves the grid, so only the stated size can tell.
        var message = (await Should.ThrowAsync<ArgumentException>(() => image.RotatedAsync(PixelGridMap.For(12, 8, ImageFlip.None, 33), TestContext.Current.CancellationToken))).Message;

        message.ShouldContain("12 x 8");
        message.ShouldContain("6 x 4");
    }

    /// <summary>
    /// North up, off a frame whose north points <paramref name="northAt"/> degrees clockwise from up, mirrored or not: afterwards north is up
    /// and east is where the mirror leaves it.
    /// </summary>
    [Theory]
    [InlineData(0, false, 0)]
    [InlineData(90, false, -90)]
    [InlineData(180, false, 180)]
    [InlineData(-37.5, false, 37.5)]
    [InlineData(20, true, -20)]
    [InlineData(90.001, false, -90)]
    public void NorthUpPutsNorthAtTheTop(double northAt, bool mirrored, double expected)
    {
        var (sin, cos) = Math.SinCos(double.DegreesToRadians(northAt));
        // North is (sin, -cos) of a step to the eye, rows growing downward; east is a quarter turn anticlockwise of it, or clockwise in a mirror.
        var east = mirrored ? -1 : 1;
        var wcs = new WCS(5.5, 30)
        {
            CRPix1 = 1000, CRPix2 = 700,
            CD1_1 = -cos * Scale * east, CD1_2 = -sin * Scale * east, CD2_1 = sin * Scale, CD2_2 = -cos * Scale,
        };

        RotateOperation.TryNorthUp(wcs, 3000, 2000, ImageFlip.None, out var angle, out var refusal).ShouldBeTrue(refusal);

        angle.ShouldBe(expected, 1e-9);
        var turned = wcs.ReorientedBy(PixelGridMap.For(3000, 2000, ImageFlip.None, angle));
        CoordinateUtils.ConditionDegreesSigned(turned.SkyPositionAngleToPixelAngleDeg(0) - 270).ShouldBe(0, 0.002);
        CoordinateUtils.ConditionDegreesSigned(turned.SkyPositionAngleToPixelAngleDeg(90) - (mirrored ? 0 : 180)).ShouldBe(0, 0.002);
    }

    [Fact]
    public void NorthUpNeedsAPlateSolution()
    {
        RotateOperation.TryNorthUp(null, 100, 80, ImageFlip.None, out _, out var none).ShouldBeFalse();
        none.ShouldNotBeNull().ShouldContain("solve it first");
        // A centre with no scale or angle, and a scale and angle the header only estimated.
        RotateOperation.TryNorthUp(new WCS(5.5, 30), 100, 80, ImageFlip.None, out _, out _).ShouldBeFalse();
        RotateOperation.TryNorthUp(new WCS(5.5, 30) { CRPix1 = 1, CRPix2 = 1, CD1_1 = -Scale, CD1_2 = 0, CD2_1 = 0, CD2_2 = -Scale, IsApproximate = true },
            100, 80, ImageFlip.None, out _, out _).ShouldBeFalse();
    }

    [Fact]
    public void TheSettingsSayOneTurn()
    {
        var rotate = new RotateOperation();
        rotate.Refusal(new RotateSettings()).ShouldNotBeNull().ShouldContain("say an angle");
        rotate.Refusal(new RotateSettings { Angle = 360 }).ShouldNotBeNull();
        rotate.Refusal(new RotateSettings { Angle = 10, NorthUp = true }).ShouldNotBeNull().ShouldContain("not both");
        rotate.Refusal(new RotateSettings { Angle = double.NaN }).ShouldNotBeNull();
        rotate.Refusal(new RotateSettings { Angle = 400 }).ShouldNotBeNull();
        rotate.Refusal(new RotateSettings { NorthUp = true }).ShouldBeNull();
        rotate.Refusal(new RotateSettings { Flip = ImageFlip.Vertical }).ShouldBeNull();
    }

    /// <summary>The file: a mirrored picture turned north up says so, and its plate solution reads back with north at the top.</summary>
    [Fact]
    public async Task TheWrittenFileHasNorthAtTheTop()
    {
        using var folders = new TempFolders();
        var folder = folders.Create("rotate").FullName;
        var (from, to) = (Path.Combine(folder, "m.fits"), Path.Combine(folder, "up.fits"));
        // North to the right and east at the bottom, as the eye sees it: a mirror of the sky.
        var wcs = new WCS(5.5, 30) { CRPix1 = 30, CRPix2 = 20, CD1_1 = 0, CD1_2 = Scale, CD2_1 = Scale, CD2_2 = 0 };
        Make(64, 48, static (x, y) => 0.1f + (x * 0.001f) + (y * 0.002f)).WriteToFitsFile(from, wcs);
        var said = new List<string>();

        var outcome = await new RotateOperation().RunAsync(new RotateSettings { NorthUp = true }, [OperationInput.FromFile(from)], to, said.Add, TestContext.Current.CancellationToken);

        outcome.ShouldBe(OperationOutcome.Done);
        said.ShouldContain(static line => line.Contains("turned 90 degrees anticlockwise to north up") && line.Contains("every pixel as it was"));
        said.ShouldContain(static line => line.Contains("--flip horizontal"));
        Image.TryReadFitsFile(to, out var image, out var read).ShouldBeTrue();
        (image.ShouldNotBeNull().Width, image.Height).ShouldBe((48, 64));
        read.ShouldNotBeNull().SkyPositionAngleToPixelAngleDeg(0).ShouldBe(270, 1e-6);
    }
}

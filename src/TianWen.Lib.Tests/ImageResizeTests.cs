using System;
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
/// #2281: an image resized as a picture a person keeps (<see cref="Image.Resize"/>), and the plate solution that goes with it
/// (<see cref="WCS.ResizedBy"/>).
/// </summary>
[Collection("Imaging")]
public sealed class ImageResizeTests
{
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

    /// <summary>A star one pixel wide keeps its light at an eighth of the size, wherever it stands; four-neighbour sampling loses it.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(7)]
    public void EverySourcePixelCountsWhenAnImageShrinks(int offset)
    {
        var star = Make(64, 64, (x, y) => x == 24 + offset && y == 24 + offset ? 64f : 0f);

        var small = star.Resize(8, 8);

        var sum = 0f;
        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 8; x++)
            {
                sum += small[0, y, x];
            }
        }
        // The level is an average, so a 64th of the pixels hold a 64th of the sum.
        sum.ShouldBe(1f, 1e-4f);
        small[0, 3, 3].ShouldBe(1f, 1e-4f, "the block the star stands in has all of it");
    }

    /// <summary>At a factor that is not a whole number a source pixel two new ones share goes to both, each by its part.</summary>
    [Fact]
    public void APixelTwoNewOnesShareIsSplitByItsParts()
    {
        var row = Make(3, 1, static (x, _) => x switch { 0 => 3f, 1 => 6f, _ => 12f });

        var two = row.Resize(2, 1);

        // Each new pixel covers one and a half old ones.
        two[0, 0, 0].ShouldBe((3f + (0.5f * 6f)) / 1.5f, 1e-5f);
        two[0, 0, 1].ShouldBe(((0.5f * 6f) + 12f) / 1.5f, 1e-5f);
        two.MaxValue.ShouldBe(10f, 1e-5f);
        two.MinValue.ShouldBe(4f, 1e-5f);
    }

    /// <summary>A whole factor is the bin: the same pixels as <see cref="Image.Downsample"/>.</summary>
    [Fact]
    public void AWholeFactorIsTheBin()
    {
        var image = Make(24, 16, static (x, y) => 1f + (x * 0.37f) + (y * y * 0.11f));

        var (resized, binned) = (image.Resize(6, 4), image.Downsample(4));

        for (var y = 0; y < 4; y++)
        {
            for (var x = 0; x < 6; x++)
            {
                resized[0, y, x].ShouldBe(binned[0, y, x], 1e-4f);
            }
        }
    }

    /// <summary>A larger image is interpolated linearly: a ramp stays one, and its ends stay what they were.</summary>
    [Fact]
    public void AnEnlargedRampStaysARamp()
    {
        var ramp = Make(4, 3, static (x, _) => x);

        var large = ramp.Resize(8, 6);

        large[0, 2, 0].ShouldBe(0f, 1e-5f);
        large[0, 2, 1].ShouldBe(0.25f, 1e-5f);
        large[0, 2, 4].ShouldBe(1.75f, 1e-5f);
        large[0, 2, 7].ShouldBe(3f, 1e-5f);
    }

    /// <summary>A sample that is not there is left out; a new pixel is empty only where all under it is.</summary>
    [Fact]
    public void AnAbsentSampleIsLeftOutOfTheAverage()
    {
        var ring = Make(4, 2, static (x, _) => x < 3 ? x == 2 ? 5f : float.NaN : 7f);

        var small = ring.Resize(2, 1);

        float.IsNaN(small[0, 0, 0]).ShouldBeTrue();
        small[0, 0, 1].ShouldBe(6f, 1e-5f);
    }

    /// <summary>What the metadata says in pixels follows the new grid, and what only held on the old one is gone.</summary>
    [Fact]
    public void TheMetadataFollowsThePixelGrid()
    {
        var meta = new ImageMeta
        {
            PixelSizeX = 3.76f, PixelSizeY = 3.76f, BinX = 1, BinY = 1, FocalLength = 530, DeclaredPixelScale = 1.5f,
            DataSection = new PixelRect(3, 0, 13, 8),
            StackSection = new PixelRect(1, 0, 14, 8),
            LimbEdge = 2.5,
            Alignment = new AlignmentProvenance("Sidereal", CanvasOriginX: 4, CanvasOriginY: 6, ReferenceFrame: "ref.fits", DriftPxPerHour: new System.Numerics.Vector2(4f, 6f)),
        };

        var half = Make(16, 8, static (x, _) => x, meta).Resize(8, 4).ImageMeta;

        half.PixelSizeX.ShouldBe(7.52f, 1e-4f);
        half.PixelSizeY.ShouldBe(7.52f, 1e-4f);
        half.DeclaredPixelScale.ShouldBe(3f, 1e-5f);
        half.DataSection.ShouldBe(new PixelRect(2, 0, 6, 4), "the new pixel that is half shielded is not lit");
        half.StackSection.ShouldBe(new PixelRect(1, 0, 6, 4), "the new pixel that not every frame reaches whole is outside");
        var alignment = half.Alignment.ShouldNotBeNull();
        alignment.CanvasOriginX.ShouldBeNull();
        alignment.Basis.ShouldBe("Sidereal");
        alignment.ReferenceFrame.ShouldBe("ref.fits");
        alignment.DriftPxPerHour.ShouldBe(new System.Numerics.Vector2(2f, 3f), "the drift is in pixels, which are twice as large");
        half.LimbEdge.ShouldBeNull();
    }

    [Fact]
    public void ARawColourMosaicIsNotResized()
        => Should.Throw<InvalidOperationException>(() => Make(8, 8, static (x, _) => x, new ImageMeta { SensorType = SensorType.RGGB }).Resize(4, 4))
            .Message.ShouldContain("Debayer");

    /// <summary>
    /// The sky under a place in the picture is the same before and after, distortion included: the old pixel (x, y) is the new
    /// (x + 0.5) / factor - 0.5. The factors differ by axis, as they do where a side is rounded to a whole pixel.
    /// </summary>
    [Theory]
    [InlineData(2.0, 2.0)]
    [InlineData(0.5, 0.5)]
    [InlineData(2.9985, 3.0021)]
    public void TheSkyStaysUnderThePicture(double factorX, double factorY)
    {
        double[,] Terms(double a, double b) => new[,] { { 0, 0, b, 0 }, { 0, a, 0, 0 }, { a, 0, 0, 0 }, { b / 1000, 0, 0, 0 } };
        var wcs = new WCS(5.5, -8.2)
        {
            CRPix1 = 1500, CRPix2 = 1000,
            CD1_1 = -3.9e-4, CD1_2 = 2.1e-5, CD2_1 = 1.9e-5, CD2_2 = 4.0e-4,
            SipOrder = 3,
            SipA = Terms(2e-6, -1e-6), SipB = Terms(-1.5e-6, 3e-6), SipAP = Terms(-2e-6, 1e-6), SipBP = Terms(1.5e-6, -3e-6),
        };

        var resized = wcs.ResizedBy(factorX, factorY);

        foreach (var (x, y) in new[] { (-0.5, -0.5), (0.0, 0.0), (1500.0, 1000.0), (2999.5, 1999.5), (400.0, 1800.0) })
        {
            var (newX, newY) = (((x + 0.5) / factorX) - 0.5, ((y + 0.5) / factorY) - 0.5);
            var sky = wcs.PixelToSky(x, y).ShouldNotBeNull();
            var skyAfter = resized.PixelToSky(newX, newY).ShouldNotBeNull();
            skyAfter.RA.ShouldBe(sky.RA, 1e-10);
            skyAfter.Dec.ShouldBe(sky.Dec, 1e-9);

            var back = wcs.SkyToPixel(sky.RA, sky.Dec).ShouldNotBeNull();
            var backAfter = resized.SkyToPixel(sky.RA, sky.Dec).ShouldNotBeNull();
            backAfter.X.ShouldBe(((back.X + 0.5) / factorX) - 0.5, 1e-6, "the inverse distortion is scaled too");
            backAfter.Y.ShouldBe(((back.Y + 0.5) / factorY) - 0.5, 1e-6);
        }
    }

    [Theory]
    [InlineData(0.5, 0, 0, 0, 50, 40)]
    [InlineData(0, 33, 0, 0, 33, 26)]
    [InlineData(0, 0, 160, 0, 200, 160)]
    [InlineData(0, 0, 0, 3, 34, 27)]
    public void OneSettingSaysTheSizeAndTheProportionsStay(double scale, int width, int height, int bin, int expectedWidth, int expectedHeight)
    {
        var settings = new ResizeSettings { Scale = scale, Width = width, Height = height, Bin = bin };

        new ResizeOperation().Refusal(settings).ShouldBeNull();
        ResizeOperation.TryResolve(settings, 102 - (bin == 0 ? 2 : 0), 81 - (bin == 0 ? 1 : 0), out var newWidth, out var newHeight, out var refusal).ShouldBeTrue(refusal);
        (newWidth, newHeight).ShouldBe((expectedWidth, expectedHeight));
    }

    [Fact]
    public void ASizeThatIsNoneIsRefusedInWords()
    {
        var resize = new ResizeOperation();
        resize.Refusal(new ResizeSettings()).ShouldNotBeNull().ShouldContain("one way");
        resize.Refusal(new ResizeSettings { Scale = 0.5, Width = 100 }).ShouldNotBeNull().ShouldContain("one way");
        resize.Refusal(new ResizeSettings { Scale = double.NaN }).ShouldNotBeNull();
        resize.Refusal(new ResizeSettings { Scale = 5 }).ShouldNotBeNull();
        resize.Refusal(new ResizeSettings { Width = -3 }).ShouldNotBeNull();
        resize.Refusal(new ResizeSettings { Bin = 1 }).ShouldNotBeNull();

        ResizeOperation.TryResolve(new ResizeSettings { Width = 1000 }, 100, 80, out _, out _, out var tooLarge).ShouldBeFalse();
        tooLarge.ShouldNotBeNull().ShouldContain("10 times");
        ResizeOperation.TryResolve(new ResizeSettings { Bin = 90 }, 100, 80, out _, out _, out var nothing).ShouldBeFalse();
        nothing.ShouldNotBeNull().ShouldContain("nothing is left");
        ResizeOperation.TryResolve(new ResizeSettings { Width = 100 }, 100, 80, out _, out _, out var same).ShouldBeFalse();
        same.ShouldNotBeNull().ShouldContain("already");
    }
}

using System;
using System.Numerics;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Pins <see cref="MasterAutoCrop"/> as <c>tianwen stack</c> asks it (#2291): the <c>_autocrop</c> is the frames' outline intersection
/// clipped to the master's own coverage plane. On the SV605CC Tarantula of 2026-10-17 the dark mask dropped the sensor's
/// warm corner from every sub, the subs moved only +-9 px, and the outline crop kept a 22 px wedge no frame reached.
/// </summary>
public class AutocropCoverageClipTests
{
    private const int Size = 256;
    private static readonly PixelRect Geometric = new(4, 4, Size - 8, Size - 8);

    /// <summary>The crop step <c>MasterPostProcessor</c> runs, over a master of even sky: the product's own choice of rule.</summary>
    private static PixelRect StackCrop(Image? coverage)
        => MasterPostProcessor.StackCrop(Plane(static (_, _) => 0.25f), Geometric, coverage);

    [Fact]
    public void AHoleInsideTheOutlinesIsCroppedOut()
    {
        // A drizzle weight plane, as the hole arises there (a masked photosite is simply not deposited): cells
        // scatter about 10 % inside full coverage, and a corner wedge no frame reached sits inside the outline crop.
        var coverage = Plane(static (x, y) => x + y < 28 ? 0f : 40f * (0.9f + (0.2f * (((x * 7) + (y * 13)) % 17) / 16f)));

        var clipped = StackCrop(coverage);

        clipped.ShouldNotBe(Geometric);
        Geometric.Contains(clipped).ShouldBeTrue("the coverage clip only ever shrinks the outline crop");
        ZerosIn(Geometric, coverage).ShouldBe(210, "the wedge is inside the outline crop");
        // The clip works on 8 px blocks, so at most the tip of one block's share of the wedge may stay.
        ZerosIn(clipped, coverage).ShouldBeLessThanOrEqualTo(10, $"the crop {clipped} keeps the wedge out");
    }

    private static int ZerosIn(PixelRect rect, Image coverage)
    {
        var zeros = 0;
        for (var y = rect.Top; y < rect.Bottom; y++)
        {
            for (var x = rect.Left; x < rect.Right; x++)
            {
                zeros += coverage.GetChannelSpan(0)[(y * Size) + x] > 0f ? 0 : 1;
            }
        }
        return zeros;
    }

    /// <summary>
    /// The clip removes absence, not a few percent of noise. Clipped by the viewer's 0.95 rule the Tarantula, its corner
    /// no longer masked, lost 34 good columns to one 16 px block beside the rim at 0.927 of full weight.
    /// </summary>
    [Fact]
    public void AMildDeficitBesideTheRimCostsNothing()
    {
        var coverage = Plane(static (x, y) => x >= Size - 20 && y >= 96 && y < 112 ? 40f * 0.927f : 40f);

        StackCrop(coverage).ShouldBe(Geometric);

        // The rule the viewer crops by, on the same plane: it has no outline to go by, so it takes the block for rim.
        MasterAutoCrop.Scan(Plane(static (_, _) => 0.25f), Geometric, coverage, MasterAutoCropRule.ForViewing).Rect.Width
            .ShouldBeLessThan(Geometric.Width - 10);
    }

    /// <summary>The outline is the rim: a strip one frame of many short lies outside it, and half of full weight would keep it.</summary>
    [Fact]
    public void ThePlaneNeverWidensTheOutline()
    {
        var narrow = new PixelRect(4, 4, Size - 60, Size - 8);

        MasterAutoCrop.Scan(Plane(static (_, _) => 0.25f), narrow, Plane(static (x, _) => x >= Size - 56 ? 30f : 31f), MasterAutoCropRule.ForStack)
            .Rect.ShouldBe(narrow);
    }

    [Fact]
    public void APlaneOnAnotherGridOrWithNothingCoveredLeavesTheOutlineCropAlone()
    {
        var master = Plane(static (_, _) => 0.25f);
        var other = new Image([new float[Size, Size / 2]], BitDepth.Float32, maxValue: 31f, minValue: 0f, pedestal: 0f,
            imageMeta: new ImageMeta { Instrument = "synth", SensorType = SensorType.Monochrome });

        MasterAutoCrop.Scan(master, Geometric, other, MasterAutoCropRule.ForStack).ShouldBe(new MasterAutoCropResult(Geometric, FromCoverage: false, Declined: false));
        StackCrop(Plane(static (_, _) => float.NaN)).ShouldBe(Geometric);
    }

    /// <summary>Frames that share no area have no crop, whatever the plane says.</summary>
    [Fact]
    public void AnEmptyOutlineStaysEmpty()
        => MasterAutoCrop.Scan(Plane(static (_, _) => 0.25f), PixelRect.Empty, Plane(static (_, _) => 31f), MasterAutoCropRule.ForStack).Rect.IsEmpty.ShouldBeTrue();

    [Fact]
    public void FullCoverageLeavesTheOutlineCropAlone()
        => StackCrop(Plane(static (_, _) => 31f)).ShouldBe(Geometric);

    [Fact]
    public void NoCoveragePlaneLeavesTheOutlineCropAlone()
        => StackCrop(coverage: null).ShouldBe(Geometric);

    /// <summary>The post-processor crops by the stack's rule: the viewer's would bring the 34-column loss back.</summary>
    [Fact]
    public void ThePostProcessorCropsByTheStacksRule()
    {
        var coverage = Plane(static (x, y) => x >= Size - 20 && y >= 96 && y < 112 ? 40f * 0.927f : 40f);

        MasterPostProcessor.StackCrop(Plane(static (_, _) => 0.25f), Geometric, coverage).ShouldBe(Geometric);
    }

    /// <summary>Holes alone only make sense beside an outline, so the overloads that take none refuse such a rule.</summary>
    [Fact]
    public void ARuleThatNeedsAnOutlineIsRefusedByTheOverloadsWithNone()
    {
        var master = Plane(static (_, _) => 0.25f);

        Should.Throw<System.ArgumentException>(() => MasterAutoCrop.Scan(master, "no-such-master.fits", MasterAutoCropRule.ForStack));
        Should.Throw<System.ArgumentException>(() => MasterAutoCrop.Scan(master, filePath: null, MasterAutoCropRule.ForStack));
    }

    /// <summary>
    /// A stack of 15 whose clip left two frames out of the lower left half of the picture, because their sky stood off there
    /// (#2952): 13 of 15 is under both of the plane's own bounds, and the part touches the border.
    /// </summary>
    private static Image TwoFramesLeftOut(bool counts)
        => Plane((x, y) => (y > x ? 13f : 15f) * (counts ? 1f : 0.9f + (0.2f * (((x * 7) + (y * 13)) % 17) / 16f)));

    private static Image Unstated() => Plane(static (_, _) => 0.25f);
    private static Image Stated() => Unstated().WithStackSection(Geometric);

    /// <summary>
    /// What a coverage plane counts is the frames that were used, not those that reach. Of the Lagoon's flip side of 2025-05-25 the
    /// crop kept 11 % that way, and the training export 24 tiles where it had 40, all of them in one corner.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFrameLeftOutOfAPartOfThePictureIsNoEdgeWhereTheMasterStatesWhatAllReach(bool counts)
    {
        // Premise: the plane alone says rim, and a rectangle beside a diagonal keeps a quarter of the picture or so.
        var alone = MasterAutoCrop.Scan(Unstated(), MasterAutoCropRule.ForViewing, () => TwoFramesLeftOut(counts)).Rect;
        ((long)alone.Width * alone.Height).ShouldBeLessThan((long)Size * Size * 2 / 5);

        MasterAutoCrop.Scan(Stated(), MasterAutoCropRule.ForViewing, () => TwoFramesLeftOut(counts)).Rect.ShouldBe(Geometric);
        WellCoveredStretch.Area(Stated(), TwoFramesLeftOut(counts)).ShouldBe(Geometric, "a model's stretch is measured over the same area");
    }

    /// <summary>The file of a stack opens cropped as the stack crops it: what is a hole there is one here.</summary>
    [Fact]
    public void HolesComeOffTheStatedAreaAsTheyDoInTheStack()
    {
        var wedge = Plane(static (x, y) => x + y < 28 ? 0f : 40f);

        var opened = MasterAutoCrop.Scan(Stated(), MasterAutoCropRule.ForViewing, () => wedge).Rect;

        opened.ShouldBe(StackCrop(wedge));
        opened.ShouldNotBe(Geometric);
    }

    /// <summary>A mosaic's empty corners are part of it: it opens whole, where a crop to the largest full rectangle would cut off the panels beside them.</summary>
    [Fact]
    public void AMosaicOpensWhole()
    {
        var whole = new PixelRect(0, 0, Size, Size);
        var mosaic = Unstated().WithStackSection(whole);
        // An L: a quarter of the canvas is empty.
        var ell = Plane(static (x, y) => x >= Size / 2 && y < Size / 2 ? 0f : 12f);
        MasterAutoCrop.Scan(mosaic, MasterAutoCropRule.ForViewing, () => ell).Rect.ShouldNotBe(whole, "premise: in any other master that is a hole at its edge");

        MasterAutoCrop.Scan(mosaic.WithAlignment(AlignmentProvenance.Mosaic), MasterAutoCropRule.ForViewing, () => ell).Rect.ShouldBe(whole);
    }

    /// <summary>A crop by a program that keeps cards it does not know leaves one that no longer fits, and it is not believed.</summary>
    [Fact]
    public void AStatedAreaThatDoesNotLieInTheImageIsNotUsed()
    {
        var elsewhere = Unstated().WithStackSection(new PixelRect(8, 8, Size, Size));

        MasterAutoCrop.Scan(elsewhere, MasterAutoCropRule.ForViewing, () => TwoFramesLeftOut(counts: false)).Rect
            .ShouldBe(MasterAutoCrop.Scan(Unstated(), MasterAutoCropRule.ForViewing, () => TwoFramesLeftOut(counts: false)).Rect);
    }

    /// <summary>The stated area moves with the pixels, so the stack's <c>_autocrop</c> is not cropped a second time.</summary>
    [Fact]
    public void TheStatedAreaMovesWithACrop()
    {
        var cropped = Stated().Crop(Geometric);

        cropped.ImageMeta.StackSection.ShouldBe(new PixelRect(0, 0, Geometric.Width, Geometric.Height));
        MasterAutoCrop.Scan(cropped, MasterAutoCropRule.ForViewing, () => TwoFramesLeftOut(counts: false).Crop(Geometric)).Rect
            .ShouldBe(new PixelRect(0, 0, Geometric.Width, Geometric.Height));

        Stated().Crop(new PixelRect(0, 0, 40, 30)).ImageMeta.StackSection.ShouldBe(new PixelRect(4, 4, 36, 26));
        Stated().Crop(new PixelRect(0, 0, 4, 4)).ImageMeta.StackSection.ShouldBeNull("nothing of the area is left");
    }

    /// <summary>
    /// With a sub turned against the others, the box around what every sub reaches holds corners that not all of them do
    /// (#2952): what is stated and cropped to lies inside it.
    /// </summary>
    [Theory]
    [InlineData(0f)]
    [InlineData(2f)]
    [InlineData(10f)]
    [InlineData(178f)]
    public void TheReachedAreaLiesInEveryTurnedFrame(float degrees)
    {
        const int Width = 3000, Height = 2000;
        var turned = Matrix3x2.CreateRotation(float.DegreesToRadians(degrees), new Vector2(Width / 2f, Height / 2f));
        Matrix3x2[] transforms = [Matrix3x2.Identity, Matrix3x2.CreateTranslation(3.4f, -2.6f), turned];

        var (_, box, reached) = CanvasGeometry.ComputeFootprintsAndStatsRect(
            transforms, Matrix3x2.Identity, Width, Height, Width, Height);

        foreach (var transform in transforms)
        {
            Matrix3x2.Invert(transform, out var back).ShouldBeTrue();
            foreach (var (x, y) in new[] { (reached.X, reached.Y), (reached.Right, reached.Y), (reached.X, reached.Bottom), (reached.Right, reached.Bottom) })
            {
                var source = Vector2.Transform(new Vector2(x, y), back);
                source.X.ShouldBeInRange(-0.01f, Width + 0.01f);
                source.Y.ShouldBeInRange(-0.01f, Height + 0.01f);
            }
        }

        // And it is no smaller than it has to be: the frame shrunk by what the turn takes off a side is such a rectangle too.
        var taken = (int)(Width / 2f * MathF.Abs(MathF.Sin(float.DegreesToRadians(degrees)))) + 4;
        ((long)reached.Width * reached.Height).ShouldBeGreaterThanOrEqualTo((long)(Width - (2 * taken)) * (Height - (2 * taken)));
        ((long)reached.Width * reached.Height).ShouldBeLessThanOrEqualTo((long)box.Width * box.Height);
        if (degrees == 0f)
        {
            reached.ShouldBe(box);
        }
    }

    /// <summary>
    /// With frames only shifted, what every sub reaches is known from the shifts alone. The clip leaves a vertex of an edge
    /// that lies on a whole pixel off it by an ulp, which cost a column or a row of it in a few stacks of a thousand (#2952).
    /// </summary>
    [Fact]
    public void AShiftedStackLosesNoRowOrColumnToRounding()
    {
        const int Side = 3008;
        var random = new System.Random(2952);
        float Shift() => random.Next(-300, 301) / 10f;

        for (var stack = 0; stack < 3000; stack++)
        {
            var transforms = new Matrix3x2[5];
            for (var f = 0; f < transforms.Length; f++)
            {
                transforms[f] = Matrix3x2.CreateTranslation(Shift(), Shift());
            }
            var (canvasShift, _, _, width, height) = CanvasGeometry.ComputeUnionCanvas(transforms, Side, Side);

            var (_, _, reached) = CanvasGeometry.ComputeFootprintsAndStatsRect(
                transforms, canvasShift, Side, Side, width, height);

            float left = 0, top = 0, right = width, bottom = height;
            foreach (var transform in transforms)
            {
                var placed = transform * canvasShift;
                left = MathF.Max(left, placed.M31);
                top = MathF.Max(top, placed.M32);
                right = MathF.Min(right, placed.M31 + Side);
                bottom = MathF.Min(bottom, placed.M32 + Side);
            }
            var x = (int)MathF.Ceiling(left - 0.01f);
            var y = (int)MathF.Ceiling(top - 0.01f);
            var expected = new PixelRect(x, y, (int)MathF.Floor(right + 0.01f) - x, (int)MathF.Floor(bottom + 0.01f) - y);

            reached.ShouldBe(expected, $"stack {stack}");
        }
    }

    /// <summary>
    /// The warp samples a frame only inside it, so a frame that starts a few thousandths of a pixel past a whole one
    /// leaves that whole column and row empty, and one that ends so much short of it leaves the last (#2952).
    /// </summary>
    [Theory]
    [InlineData(5.0063f, 6, 994)]
    [InlineData(5.0004f, 6, 994)]
    [InlineData(-5.0063f, 0, 994)]
    [InlineData(5f, 5, 995)]
    public void ASmallPartOfAPixelThatAFrameDoesNotReachIsNotStated(float shift, int start, int length)
    {
        const int Side = 1000;
        Matrix3x2[] transforms = [Matrix3x2.Identity, Matrix3x2.CreateTranslation(shift, shift)];

        var (_, _, reached) = CanvasGeometry.ComputeFootprintsAndStatsRect(
            transforms, Matrix3x2.Identity, Side, Side, Side, Side);

        reached.ShouldBe(new PixelRect(start, start, length, length));
    }

    /// <summary>
    /// A data root can hold two copies of a turned sub, which register to the same transform, or to one an ulp off. Clipping
    /// by the same quad twice crosses its edges with their own line, which put a vertex at infinity: the run died of an
    /// array of that many columns, or the master stated no area (#2952).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATurnedSubHeldTwiceReachesWhatItReachesOnce(bool anUlpOff)
    {
        const int Width = 200, Height = 160;
        var turned = new Matrix3x2(0.999924302f, 0.0123047177f, -0.0123047177f, 0.999924302f, 3.14333987f, -2.08518696f);
        var copy = turned;
        if (anUlpOff)
        {
            copy.M12 = MathF.BitIncrement(copy.M12);
        }

        var (_, _, once) = CanvasGeometry.ComputeFootprintsAndStatsRect(
            [Matrix3x2.Identity, turned], Matrix3x2.Identity, Width, Height, Width, Height);
        var (_, _, twice) = CanvasGeometry.ComputeFootprintsAndStatsRect(
            [Matrix3x2.Identity, turned, copy], Matrix3x2.Identity, Width, Height, Width, Height);

        once.ShouldNotBe(PixelRect.Empty);
        twice.ShouldBe(once);
    }

    /// <summary>
    /// Three turned subs and a copy of the first, exact or one ulp off in one entry (row major, as the constructor takes
    /// it). Clipping by both copies emptied the statistics area and with it the stated one, or put a vertex of the
    /// statistics area beyond the canvas (#2952).
    /// </summary>
    [Theory]
    // An exact copy: the statistics area came out empty.
    [InlineData(new[] { 0.997939825f, -0.0641568825f, 0.0641568825f, 0.997939825f, -1.35004973f, 13.4322224f },
        new[] { 0.997913361f, -0.0645674691f, 0.0645674691f, 0.997913361f, -10.1112099f, -0.571642399f },
        new[] { 0.999028563f, 0.0440677479f, -0.0440677479f, 0.999028563f, 7.77416706f, -0.313047886f },
        0, 0)]
    // One ulp off: empty.
    [InlineData(new[] { 0.9972602f, 0.07397343f, -0.07397343f, 0.9972602f, 0.53660834f, -14.756392f },
        new[] { 0.9997934f, 0.020325f, -0.020325f, 0.9997934f, 13.952647f, 4.5943913f },
        new[] { 0.9988462f, -0.048024412f, 0.048024412f, 0.9988462f, 10.147962f, -13.92728f },
        1, -1)]
    // One ulp off: a row above the canvas.
    [InlineData(new[] { 0.99832886f, -0.05778863f, 0.05778863f, 0.99832886f, -10.85706f, 6.472493f },
        new[] { 0.999753f, -0.022223808f, 0.022223808f, 0.999753f, 7.5412893f, -7.785192f },
        new[] { 0.9993909f, 0.034898214f, -0.034898214f, 0.9993909f, 6.554308f, -5.8351235f },
        0, 1)]
    // One ulp off: a vertex at infinity.
    [InlineData(new[] { 0.9978565f, 0.065440565f, -0.065440565f, 0.9978565f, 4.8152914f, -6.669827f },
        new[] { 0.9998121f, -0.019382866f, 0.019382866f, 0.9998121f, 1.7812238f, 13.794124f },
        new[] { 0.9999897f, 0.0045380895f, -0.0045380895f, 0.9999897f, 2.3724787f, -14.075748f },
        4, 1)]
    public void ASubHeldTwiceAmongTurnedSubsLeavesBothAreasAsTheyAre(float[] a, float[] b, float[] c, int entry, int ulps)
    {
        const int Width = 200, Height = 160;
        var copy = (float[])[.. a];
        if (ulps != 0)
        {
            copy[entry] = ulps > 0 ? MathF.BitIncrement(copy[entry]) : MathF.BitDecrement(copy[entry]);
        }

        static Matrix3x2 M(float[] m) => new Matrix3x2(m[0], m[1], m[2], m[3], m[4], m[5]);

        var (_, onceStats, onceReached) = CanvasGeometry.ComputeFootprintsAndStatsRect(
            [Matrix3x2.Identity, M(a), M(b), M(c)], Matrix3x2.Identity, Width, Height, Width, Height);
        var (_, twiceStats, twiceReached) = CanvasGeometry.ComputeFootprintsAndStatsRect(
            [Matrix3x2.Identity, M(a), M(copy), M(b), M(c)], Matrix3x2.Identity, Width, Height, Width, Height);

        onceReached.ShouldNotBe(PixelRect.Empty);
        twiceReached.ShouldBe(onceReached);
        twiceStats.ShouldBe(onceStats);
    }

    private static Image Plane(System.Func<int, int, float> valueAt)
    {
        var plane = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                plane[y, x] = valueAt(x, y);
            }
        }
        return new Image([plane], BitDepth.Float32, maxValue: 31f, minValue: 0f, pedestal: 0f,
            imageMeta: new ImageMeta { Instrument = "synth", SensorType = SensorType.Monochrome });
    }
}

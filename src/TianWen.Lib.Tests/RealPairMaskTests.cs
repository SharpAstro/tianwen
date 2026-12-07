using System;
using Shouldly;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Which pixels of a real pair count in the loss (<see cref="RealPairMask"/>): the builder's subtracted footprint, away
/// from the sources it kept and from its saturated stars, and never an absent pixel.
/// </summary>
public class RealPairMaskTests
{
    private const int W = 160;
    private const int H = 120;
    private const double Fwhm = 2.5;

    private static FittedStar Star(float x, float y, StarFitOutcome outcome, bool saturated = false)
        => new FittedStar(x, y, 50f, 0.1f, 1f, 0.01f, 0.001f, outcome, saturated, false, float.NaN, float.NaN, false, float.NaN);

    // A footprint of discs of the radius round each position.
    private static BitMatrix Footprint(double radius, params (double X, double Y)[] at)
    {
        var mask = new BitMatrix(H, W);
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                foreach (var (cx, cy) in at)
                {
                    if (((x - cx) * (x - cx)) + ((y - cy) * (y - cy)) <= radius * radius)
                    {
                        mask[y, x] = true;
                    }
                }
            }
        }
        return mask;
    }

    [Fact]
    public void ASubtractedStarsFootprintCountsAndNothingOutsideItDoes()
    {
        var footprint = Footprint(6, (40, 40), (100, 80));
        FittedStar[] catalogue = [Star(40, 40, StarFitOutcome.Subtracted), Star(100, 80, StarFitOutcome.Subtracted)];

        var counted = RealPairMask.Counted(footprint, catalogue, Fwhm);

        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                counted[y, x].ShouldBe(footprint[y, x], $"x{x} y{y}: with nothing kept and nothing saturated the footprint is the mask");
            }
        }
        counted.PopCount().ShouldBeGreaterThan(200, "two discs of 6 px");
    }

    [Theory]
    [InlineData(StarFitOutcome.Knot)]
    [InlineData(StarFitOutcome.TooNarrow)]
    [InlineData(StarFitOutcome.NoFit)]
    [InlineData(StarFitOutcome.Merged)]
    public void TheSkyNearASourceTheBuilderKeptDoesNotCount(StarFitOutcome keptAs)
    {
        // A subtracted star at (40, 40) and a kept source 5 px to its right: the footprint's side toward it is set aside.
        var footprint = Footprint(6, (40, 40));
        FittedStar[] catalogue = [Star(40, 40, StarFitOutcome.Subtracted), Star(45, 40, keptAs)];
        var reach = RealPairMask.KeptSourceFwhm * Fwhm;

        var counted = RealPairMask.Counted(footprint, catalogue, Fwhm);

        var setAside = 0;
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                var near = ((x - 45.0) * (x - 45.0)) + ((y - 40.0) * (y - 40.0)) <= reach * reach;
                counted[y, x].ShouldBe(footprint[y, x] && !near, $"x{x} y{y}");
                if (footprint[y, x] && near)
                {
                    setAside++;
                }
            }
        }
        setAside.ShouldBeGreaterThan(20, "the kept source's zone overlaps the footprint");
        counted[40, 36].ShouldBeTrue("the far side of the star, over two PSF widths from the kept source, still counts");
    }

    [Fact]
    public void ASaturatedStarSetsItsReachAsideAndAStarBeyondItStillCounts()
    {
        // A saturated star whose footprint is 40 px wide, and an ordinary star 50 px away.
        var footprint = Footprint(20, (60, 60));
        var ordinary = Footprint(5, (120, 60));
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                footprint[y, x] = footprint[y, x] || ordinary[y, x];
            }
        }
        FittedStar[] catalogue = [Star(60, 60, StarFitOutcome.Subtracted, saturated: true), Star(120, 60, StarFitOutcome.Subtracted)];

        var counted = RealPairMask.Counted(footprint, catalogue, Fwhm);

        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                var inReach = ((x - 60.0) * (x - 60.0)) + ((y - 60.0) * (y - 60.0)) <= RealPairMask.SaturatedReachPx * RealPairMask.SaturatedReachPx;
                counted[y, x].ShouldBe(footprint[y, x] && !inReach, $"x{x} y{y}");
            }
        }
        counted[60, 60].ShouldBeFalse("the saturated core");
        counted[60, 120].ShouldBeTrue("the ordinary star's core, 60 px from the saturated one");
        counted[60, 116].ShouldBeTrue("its near side, 56 px away");
    }

    [Fact]
    public void AZoneIsCutAtTheFramesEdgeAndAnAbsentPixelNeverCounts()
    {
        // The whole frame is footprint; a kept source sits on the corner pixel and a saturated star off the frame's right edge.
        var footprint = new BitMatrix(H, W);
        footprint.SetAll();
        footprint.ClearPadding();
        FittedStar[] catalogue = [Star(0, 0, StarFitOutcome.Knot), Star(W + 10, 60, StarFitOutcome.Subtracted, saturated: true)];
        var absent = new BitMatrix(H, W);
        absent[100, 20] = true;

        var counted = RealPairMask.Counted(footprint, catalogue, Fwhm, absent);

        counted[0, 0].ShouldBeFalse("the kept source's own pixel");
        counted[0, 5].ShouldBeFalse("5 px from it, inside two PSF widths");
        counted[0, 6].ShouldBeTrue("6 px from it, outside");
        counted[60, W - 1].ShouldBeFalse("11 px from the saturated star beyond the edge");
        counted[60, W - 20].ShouldBeFalse("30 px from it, on the reach");
        counted[60, W - 21].ShouldBeTrue("31 px from it");
        counted[100, 20].ShouldBeFalse("an absent pixel");
        counted[100, 21].ShouldBeTrue("its neighbour");
    }

    [Fact]
    public void AWidthThatIsNoWidthAndAnAbsentMaskOfAnotherShapeAreRefused()
    {
        var footprint = new BitMatrix(H, W);
        Should.Throw<ArgumentOutOfRangeException>(() => RealPairMask.Counted(footprint, [], 0.0));
        Should.Throw<ArgumentOutOfRangeException>(() => RealPairMask.Counted(footprint, [], double.NaN));
        Should.Throw<ArgumentException>(() => RealPairMask.Counted(footprint, [], Fwhm, new BitMatrix(H, W + 1)));
    }

    private static GalaxyNuclei.Profile Disc(int x, int y, int radius) => new(x, y, radius, [new float[radius + 1]]);

    [Fact]
    public void OverlappingNucleusDiscsAreOrderIndependentAndNeverClearEachOther()
    {
        // A is saturated, B 30 px away: A's own entry is foreign to B, and its 30 px zone covers A's whole centre.
        var catalogue = new[] { Star(60, 60, StarFitOutcome.Subtracted, saturated: true) };
        var a = Disc(60, 60, 40);
        var b = Disc(90, 60, 40);
        var first = new BitMatrix(H, W);
        RealPairMask.AddNucleusDiscs(first, [a, b], catalogue, Fwhm);
        var second = new BitMatrix(H, W);
        RealPairMask.AddNucleusDiscs(second, [b, a], catalogue, Fwhm);
        first[60, 60].ShouldBeTrue("A's centre stays counted when B is looped after it");
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                second[y, x].ShouldBe(first[y, x], $"x{x} y{y}: the order of the nuclei changes nothing");
            }
        }
        first[60, 110].ShouldBeTrue("B's far side, clear of A's zone, counts");
    }

    [Fact]
    public void ANucleusOwnEntryOffItsCentreIsNotForeign()
    {
        // The smallest disc (radius 8, half is 4) and a saturated entry 6 px off: it is the nucleus's own, not a block.
        var counted = new BitMatrix(H, W);
        RealPairMask.AddNucleusDiscs(counted, [Disc(60, 60, 8)], [Star(66, 60, StarFitOutcome.Subtracted, saturated: true)], Fwhm);
        counted[60, 60].ShouldBeTrue("the disc's centre counts");
    }

    [Fact]
    public void ADiscNeverCountsAnAbsentPixelOrAForeignKeptSourcesZone()
    {
        var absent = new BitMatrix(H, W);
        absent[60, 62] = true;
        var counted = new BitMatrix(H, W);
        RealPairMask.AddNucleusDiscs(counted, [Disc(60, 60, 40)], [Star(60, 90, StarFitOutcome.Knot)], Fwhm, absent);
        counted[60, 62].ShouldBeFalse("an absent pixel");
        counted[60, 63].ShouldBeTrue("its neighbour");
        counted[90, 60].ShouldBeFalse("the kept source's own pixel");
        counted[60, 60].ShouldBeTrue("the nucleus's centre");
    }

    [Fact]
    public void BlockedIsTheZonesOfKeptSourcesAndSaturatedStarsOnly()
    {
        var catalogue = new[]
        {
            Star(40, 40, StarFitOutcome.Subtracted),
            Star(80, 40, StarFitOutcome.Subtracted, saturated: true),
            Star(120, 40, StarFitOutcome.Knot),
        };
        var blocked = RealPairMask.Blocked(catalogue, Fwhm, H, W);
        blocked[40, 120].ShouldBeTrue("a kept source's centre");
        blocked[40, 120 + 5].ShouldBeTrue("inside its 2 PSF zone");
        blocked[40, 120 + 6].ShouldBeFalse("outside it");
        blocked[40, 40].ShouldBeFalse("a plainly subtracted star blocks nothing");
        blocked[40, 80].ShouldBeTrue("a saturated star's centre");
        blocked[40, 80 + 29].ShouldBeTrue("inside its 30 px reach");
        blocked[40, 80 + 31].ShouldBeFalse("outside it");
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What the star overlay shows (#2206): every star of the frame, where the detector that measures stars leaves most of a rich
/// field out, and which of them the catalogue has.
/// </summary>
public class StarMarksTests
{
    private const float Fwhm = 3f;
    private const float Sky = 0.1f;
    private const float Noise = 0.002f;

    private static readonly WCS Anywhere = new WCS(5.5, -5.0);

    /// <summary>An even sky with noise, the stars on it, and on a mosaic each photosite colour at a level of its own.</summary>
    private static Image Frame(int width, int height, IEnumerable<(float X, float Y, float Peak)> stars, bool mosaic = false, (int X, int Y)[]? warmPixels = null, float glow = 0f)
    {
        var random = new Random(2206);
        var plane = new float[height, width];
        ReadOnlySpan<float> levels = [0.6f, 1f, 1f, 1.5f];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var gauss = MathF.Sqrt(-2f * MathF.Log(1f - random.NextSingle())) * MathF.Cos(2f * MathF.PI * random.NextSingle());
                // A glow over the middle, as high as asked for and a sixth of the frame wide.
                var (fromX, fromY) = ((x - (width / 2f)) * 6f / width, (y - (height / 2f)) * 6f / height);
                plane[y, x] = ((Sky + (glow * MathF.Exp(-((fromX * fromX) + (fromY * fromY)) / 2f))) * (mosaic ? levels[((y & 1) << 1) | (x & 1)] : 1f)) + (Noise * gauss);
            }
        }

        const float s = Fwhm / 2.3548f;
        foreach (var (sx, sy, peak) in stars)
        {
            for (var y = Math.Max(0, (int)sy - 12); y < Math.Min(height, (int)sy + 13); y++)
            {
                for (var x = Math.Max(0, (int)sx - 12); x < Math.Min(width, (int)sx + 13); x++)
                {
                    plane[y, x] += peak * MathF.Exp(-(((x - sx) * (x - sx)) + ((y - sy) * (y - sy))) / (2f * s * s));
                }
            }
        }
        foreach (var (x, y) in warmPixels ?? [])
        {
            plane[y, x] += 0.2f;
        }

        return new Image([plane], BitDepth.Float32, maxValue: 1f, minValue: 0f, pedestal: 0f,
            new ImageMeta { Instrument = "synth", SensorType = mosaic ? SensorType.RGGB : SensorType.Monochrome });
    }

    private static int FoundNear(IEnumerable<StarMark> marks, float x, float y, float within = 1f)
        => marks.Count(m => MathF.Abs(m.X - x) <= within && MathF.Abs(m.Y - y) <= within);

    [Fact]
    public async Task EveryStarOfTheFrameIsFoundWhereTheMeasuringDetectorLeavesSomeOut()
    {
        // Bright ones and faint ones on a grid, and one nearer the edge than the measuring detector looks (15 px).
        var stars = (from row in Enumerable.Range(0, 8) from column in Enumerable.Range(0, 10)
            select (X: 40.3f + (column * 45f), Y: 40.7f + (row * 45f), Peak: (row + column) % 2 == 0 ? 0.2f : 0.012f)).Append((X: 5f, Y: 200f, Peak: 0.05f)).ToArray();
        var image = Frame(500, 400, stars);

        var found = FrameStarFinder.Find(image, Fwhm, cancellationToken: TestContext.Current.CancellationToken);

        stars.ShouldAllBe(star => FoundNear(found, star.X, star.Y, 1f) == 1);
        found.Length.ShouldBeLessThanOrEqualTo(stars.Length + 3, "and next to nothing that is no star");
        found.Select(static m => m.Significance).ShouldBeInOrder(SortDirection.Descending);

        var measured = await image.FindStarsAsync(0, snrMin: 10f, maxStars: 2000, cancellationToken: TestContext.Current.CancellationToken);
        measured.Count.ShouldBeLessThan(stars.Length, "the detector the overlay used to show leaves some out, and stays as it is");
    }

    [Fact]
    public void AWarmPixelIsNoStar()
    {
        (int X, int Y)[] warm = [(60, 60), (61, 140), (200, 61), (231, 177)];

        var found = FrameStarFinder.Find(Frame(300, 240, [(150.2f, 120.4f, 0.1f)], warmPixels: warm), Fwhm, cancellationToken: TestContext.Current.CancellationToken);

        FoundNear(found, 150.2f, 120.4f).ShouldBe(1);
        warm.ShouldAllBe(pixel => FoundNear(found, pixel.X, pixel.Y, 2f) == 0);
    }

    [Fact]
    public void AMosaicsColourPatternIsNoStarFieldAndItsStarsStandWhereTheyAre()
    {
        (int X, int Y)[] warm = [(60, 60), (61, 140)];
        var stars = new (float X, float Y, float Peak)[] { (100f, 80f, 0.1f), (201.5f, 150.25f, 0.05f), (40.5f, 200f, 0.15f) };

        var found = FrameStarFinder.Find(Frame(300, 240, stars, mosaic: true, warmPixels: warm), Fwhm, cancellationToken: TestContext.Current.CancellationToken);

        stars.ShouldAllBe(star => FoundNear(found, star.X, star.Y, 0.5f) == 1);
        found.Length.ShouldBeLessThanOrEqualTo(stars.Length + 2);
    }

    /// <summary>
    /// The top of a glow is no star field either. The finder's own sky is too coarse to follow it, so that each ripple of the noise there stands above it, which the star remover sorts out later. A
    /// solver has to know which are stars: those that stand out from a ring drawn closely round them, wherever on the glow they are.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnTheTopOfAGlowOnlyTheStarsStandOut(bool mosaic)
    {
        var stars = (from row in Enumerable.Range(0, 6) from column in Enumerable.Range(0, 6) select (X: 60.3f + (column * 96f), Y: 60.7f + (row * 96f), Peak: 0.016f)).ToArray();
        var image = Frame(600, 600, stars, mosaic, glow: 0.3f);

        var all = FrameStarFinder.Find(image, Fwhm, cancellationToken: TestContext.Current.CancellationToken);
        var standingOut = FrameStarFinder.FindStandingOut(image, Fwhm, TestContext.Current.CancellationToken);

        var found = stars.Where(star => FoundNear(all, star.X, star.Y, 1f) > 0).ToArray();
        found.Length.ShouldBeGreaterThan(stars.Length * 3 / 4, "premise: on the steepest of the glow the finder misses a few, but no more");
        all.Length.ShouldBeGreaterThan(2 * stars.Length, "premise: the glow's top is full of what is no star");
        found.ShouldAllBe(star => FoundNear(standingOut, star.X, star.Y, 1f) > 0);
        standingOut.Length.ShouldBeLessThan(found.Length * 3 / 2);
        standingOut.ShouldBeSubsetOf(all, "and in the same order, by how significant they are");
        standingOut.Select(static m => m.Significance).ShouldBeInOrder(SortDirection.Descending);
    }

    /// <summary>A frame of several tiles: a star on the line between two is one star.</summary>
    [Fact]
    public void AStarOnATilesEdgeIsFoundOnce()
    {
        var stars = new (float X, float Y, float Peak)[] { (1535.5f, 100f, 0.1f), (1536f, 200f, 0.1f), (1500f, 300f, 0.1f), (1600f, 301f, 0.1f) };

        var found = FrameStarFinder.Find(Frame(1800, 400, stars), Fwhm, cancellationToken: TestContext.Current.CancellationToken);

        stars.ShouldAllBe(star => FoundNear(found, star.X, star.Y) == 1);
    }

    private static StarMarks Marks(params (float X, float Y, float Significance)[] found)
        => StarMarks.OfFrame([.. found.Select(static f => new StarMark(f.X, f.Y, f.Significance, null))], null, "none yet");

    [Fact]
    public void ACataloguedStarIsTheNearestFoundOneWithinReachAndEachFoundStarIsTakenOnce()
    {
        var marks = Marks((10f, 10f, 50f), (15.2f, 10f, 20f), (100f, 100f, 9f));

        // Two catalogue stars between the first pair, both nearest to the first of it; one with nothing near it; one just out of reach.
        var matched = marks.WithCatalogue([new FrameStar(12.5f, 10f, 11f), new FrameStar(10.5f, 10f, 8f), new FrameStar(50f, 50f, 7f), new FrameStar(100f, 103.5f, 9f)], Anywhere, Fwhm);

        matched.Found[0].Catalogue.ShouldBe(new FrameStar(10.5f, 10f, 8f), "the brighter one chose first");
        matched.Found[1].Catalogue.ShouldBe(new FrameStar(12.5f, 10f, 11f), "its nearest was taken");
        matched.Found[2].Catalogue.ShouldBeNull("3.5 px is out of a 3 px reach");
        matched.CatalogueOnly.Select(static s => s.Magnitude).ShouldBe([7f, 9f], "the brightest first");
        (matched.Matched, matched.Catalogued, matched.WhyNoCatalogue).ShouldBe((2, 4, null));
    }

    /// <summary>The catalogue gives a bright star once for each designation it goes by: that is one star, and it was found.</summary>
    [Fact]
    public void AStarTheCatalogueListsTwiceIsOneStar()
    {
        var marks = Marks((10f, 10f, 50f)).WithCatalogue(
            [new FrameStar(10.1f, 10f, 6.49f), new FrameStar(10.1f, 10.2f, 6.44f), new FrameStar(40f, 40f, 9f), new FrameStar(40.3f, 40f, 9.1f)], Anywhere, Fwhm);

        marks.Found[0].Catalogue.ShouldBe(new FrameStar(10.1f, 10.2f, 6.44f));
        marks.CatalogueOnly.ShouldBe([new FrameStar(40f, 40f, 9f)]);
        (marks.Matched, marks.Catalogued).ShouldBe((1, 2));
    }

    [Fact]
    public void AnotherPlateSolutionStartsTheMatchingAfresh()
    {
        var first = Marks((10f, 10f, 50f)).WithCatalogue([new FrameStar(10f, 10f, 8f)], Anywhere, Fwhm);

        var second = first.WithCatalogue([new FrameStar(60f, 60f, 8f)], Anywhere, Fwhm);

        (second.Matched, second.CatalogueOnly.Length).ShouldBe((0, 1));
    }

    [Fact]
    public void AFrameWithNoCatalogueKeepsNoCatalogueLinkFromAnEarlierSolution()
    {
        var solved = Marks((10f, 10f, 50f)).WithCatalogue([new FrameStar(10f, 10f, 8f)], Anywhere, Fwhm);

        var without = StarMarks.OfFrame(solved.Found, Anywhere, "No catalogue stars: no catalogue");

        without.Found[0].Catalogue.ShouldBeNull();
        (without.Matched, without.Catalogued).ShouldBe((0, 0));
    }

    [Fact]
    public void WhatTheCatalogueSaysAtAPlaceIsTheNearestStars()
    {
        var marks = Marks((10f, 10f, 50f), (30f, 30f, 8f)).WithCatalogue([new FrameStar(10.5f, 10f, 8f), new FrameStar(80f, 80f, 6f)], Anywhere, Fwhm);

        marks.CatalogueAt(10f, 10f, Fwhm).ShouldBe(new FrameStar(10.5f, 10f, 8f));
        marks.CatalogueAt(30f, 30f, Fwhm).ShouldBeNull("found, and not in the catalogue");
        marks.CatalogueAt(80f, 81f, Fwhm).ShouldBe(new FrameStar(80f, 80f, 6f));
        marks.CatalogueAt(200f, 200f, Fwhm).ShouldBeNull();
    }
}

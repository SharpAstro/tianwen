using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>What the star catalogue says of the point sources of a solved photo (<see cref="CatalogueWitness"/>).</summary>
public class CatalogueWitnessTests
{
    private const double Fwhm = 3.0;
    private const double Scale = 15.0;

    // A hundred lone stars, 60 px apart, of 40 to 390 in light, the catalogue a little off each in place and brightness.
    private static (List<PointSource> Found, List<FrameStar> Stars) Sky()
    {
        var rng = new Random(3);
        var (found, stars) = (new List<PointSource>(), new List<FrameStar>());
        for (var k = 0; k < 100; k++)
        {
            var (x, y, light) = (40f + 60 * (k % 10), 40f + 60 * (k / 10), (float)(40.0 * Math.Pow(390.0 / 40.0, rng.NextDouble())));
            found.Add(Source(x, y, light));
            stars.Add(Star(x + 0.4f, y - 0.3f, light * Math.Pow(10.0, 0.1 * (rng.NextDouble() - 0.5))));
        }
        return (found, stars);
    }

    private static PointSource Source(float x, float y, double light) => new((float)x, (float)y, (int)x, (int)y, (float)light, (float)(light / 4.0));

    private static FrameStar Star(double x, double y, double light) => new((float)x, (float)y, (float)(Scale - 2.5 * Math.Log10(light)));

    private static CatalogueFinding Ask(double x, double y, double light, params FrameStar[] here) => AskWhereStarsBurnOutAt(double.PositiveInfinity, x, y, light, here);

    private static CatalogueFinding AskWhereStarsBurnOutAt(double burntPeak, double x, double y, double light, params FrameStar[] here)
    {
        var (found, stars) = Sky();
        var asked = Source((float)x, (float)y, light);
        FrameStar[] all = [.. stars, .. here];
        var witness = CatalogueWitness.Read(all, [.. found], static s => s.Significance, Fwhm, burntPeak).ShouldNotBeNull();
        return witness.Judge([.. found, asked], static s => s.Significance)[^1];
    }

    [Fact]
    public void TheStarsOfThePhotoAreStars()
    {
        var (found, stars) = Sky();
        var witness = CatalogueWitness.Read(stars, [.. found], static s => s.Significance, Fwhm).ShouldNotBeNull();

        var said = witness.Judge([.. found], static s => s.Significance);

        said.ShouldAllBe(static f => f.Word == CatalogueWord.Star && !f.IsStanding);
    }

    /// <summary>
    /// A database that goes three magnitudes deeper than a source has it if it is a star, but by its blue light: a carbon star is two magnitudes fainter there, and
    /// one of the Small Magellanic Cloud stood in its truth plate as no star. One with the blue light of the others is none.
    /// </summary>
    [Theory]
    [InlineData(0.6, true)]
    [InlineData(0.05, false)]
    [InlineData(0.0, false)]
    public void WhatHasNextToNoBlueLightMayBeAStarThatTheCatalogueLacks(double blueShare, bool isSurelyNone)
    {
        var (found, stars) = Sky();
        var rng = new Random(4);
        stars.AddRange(Enumerable.Range(0, 2000).Select(_ => Star(10.0 + (600.0 * rng.NextDouble()), 10.0 + (600.0 * rng.NextDouble()), 10.0 + (10.0 * rng.NextDouble()))));
        var asked = Source(70, 70, 200);
        double Blue(PointSource s) => s.Significance * (s == asked ? blueShare : 0.6);
        var witness = CatalogueWitness.Read(stars, [.. found], static s => s.Significance, Fwhm, blue: Blue).ShouldNotBeNull();

        var said = witness.Judge([.. found, asked], static s => s.Significance, Blue)[^1];

        said.IsWithoutLight.ShouldBeTrue("the catalogue has no star there");
        said.IsSurelyNoStar.ShouldBe(isSurelyNone);
    }

    [Fact]
    public void ABrightSourceWithNoStarOrAFarFainterOneIsNoStar()
    {
        Ask(70, 70, 300).Word.ShouldBe(CatalogueWord.NoStar);
        Ask(70, 70, 300, Star(70.5, 70, 33)).Word.ShouldBe(CatalogueWord.NoStar);
    }

    [Fact]
    public void OnlyASourceTheCatalogueHasNextToNothingOfIsWithoutLight()
    {
        Ask(310, 310, 200).IsWithoutLight.ShouldBeTrue();
        Ask(310, 310, 200, Star(310, 310, 10)).IsWithoutLight.ShouldBeTrue();
        // A star reddened by dust, through a narrow red filter.
        Ask(310, 310, 200, Star(310, 310, 40)).IsWithoutLight.ShouldBeFalse();
    }

    [Fact]
    public void AStarOfAThirdOfTheLightIsStillTheSource()
        => Ask(70, 70, 300, Star(70.5, 70, 100)).Word.ShouldBe(CatalogueWord.Star);

    [Fact]
    public void NothingIsSaidOfASourceFainterThanTheCatalogueGoes()
        => Ask(70, 70, 30).Word.ShouldBe(CatalogueWord.Silent);

    [Fact]
    public void NothingIsSaidOnTheFlankOfAFarBrighterStarOrABurntOutOne()
    {
        // 8 px from it, past where it could be the source's own.
        Ask(70, 70, 300, Star(78, 70, 1800)).Word.ShouldBe(CatalogueWord.Silent);
        Ask(70, 70, 300, Star(78, 70, 900)).Word.ShouldBe(CatalogueWord.NoStar);
        AskWhereStarsBurnOutAt(200, 70, 70, 300, Star(78, 70, 900)).Word.ShouldBe(CatalogueWord.Silent);
        AskWhereStarsBurnOutAt(200, 70, 70, 300, Star(78, 70, 60)).Word.ShouldBe(CatalogueWord.NoStar);
    }

    [Fact]
    public void AStarIsGivenOutOnceSoWhatIsFoundWhereItWasTakenHasNone()
    {
        var (found, stars) = Sky();
        var witness = CatalogueWitness.Read(stars, [.. found], static s => s.Significance, Fwhm).ShouldNotBeNull();
        witness.Judge([.. found], static s => s.Significance);

        var left = Source(found[44].X + 1.5f, found[44].Y, found[44].Significance);

        witness.Judge([left], static s => s.Significance)[0].Word.ShouldNotBe(CatalogueWord.Star);
    }

    [Fact]
    public async Task AGalaxysCoreIsNoStarThoughTheStarCatalogueListsIt()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var wcs = CataloguePlanesTests.FrameAt(3.5631, -36.1404, 2.0, 800);
        var core = GalaxyNuclei.InFrame(db, wcs, 800, 800).Single(static g => g.Name == "NGC 1365");
        FrameStar[] stars = [new((float)core.X + 0.8f, (float)core.Y, 14f), new((float)core.X + 9f, (float)core.Y, 14f)];

        GalaxyNuclei.WithoutNuclei(stars, db, wcs, 800, 800).ShouldBe([stars[1]]);
    }

    [Fact]
    public void ACataloguedStarThatStillStandsIsNamedOnceWhereItWouldShow()
    {
        var (found, stars) = Sky();
        // One that would show and is in the catalogue twice, one too faint to, and two beside a star that was taken: one a part of it, one not.
        var (left, beside) = (found[1], found[11]);
        (beside.PeakX, beside.PeakY).ShouldBe((100, 100));
        FrameStar[] all = [.. stars, Star(70, 70, 100), Star(70.1, 70, 100), Star(130, 70, 4), Star(101, 100, 30), Star(100, 102.5, 30)];
        var witness = CatalogueWitness.Read(all, [.. found], static s => s.Significance, Fwhm).ShouldNotBeNull();
        witness.Judge([.. found], static s => s.Significance);

        // One source was left standing, so its own star is named though it was given to it. The others' own are not, also where a star was taken
        // out a little way off.
        var named = witness.StillStanding(
            [.. found.Select((s, i) => s == left ? ((double, double)?)null : (s.X + (s == beside || i % 10 != 5 ? 0.0 : 2.0), (double)s.Y))], [],
            1.5, 700, 700, static (_, _) => 1.0, static (_, _) => 2.0);

        named.Select(static n => (n.Source.PeakX, n.Source.PeakY)).ShouldBe([(70, 70), (100, 103), (left.PeakX, left.PeakY)], ignoreOrder: true);
        named.ShouldAllBe(static n => n.Finding.Word == CatalogueWord.Star && n.Finding.IsStanding && n.Finding.MostPeak >= n.Finding.StarPeak);
        named.Single(static n => n.Source.PeakX == 70).Finding.StarPeak.ShouldBe(100 / 4.0, 4.0);
    }

    [Theory]
    [InlineData(0.0, true)]
    [InlineData(0.1, true)]
    [InlineData(1.0, false)]
    public void AStarThatStillStandsIsPutWhereTheLoneStarsNearItSayTheCatalogueIsOff(double shake, bool exact)
    {
        // The catalogue is 0.4 px right of and 0.3 px over the photo's stars, and their fits shake about their places.
        var (found, stars) = Sky();
        FrameStar[] all = [.. stars, Star(70.4, 69.7, 100)];
        var witness = CatalogueWitness.Read(all, [.. found], static s => s.Significance, Fwhm).ShouldNotBeNull();
        witness.Judge([.. found], static s => s.Significance);

        var named = witness.StillStanding(
            [.. found.Select((s, i) => ((double, double)?)(s.X + shake * (i % 2 == 0 ? 1 : -1), s.Y + shake * (i % 3 - 1)))], [],
            1.5, 700, 700, static (_, _) => 1.0, static (_, _) => 2.0).ShouldHaveSingleItem();

        ((double)named.Source.X).ShouldBe(70.0, 0.02 + shake);
        ((double)named.Source.Y).ShouldBe(70.0, 0.02 + shake);
        named.Finding.IsExact.ShouldBe(exact);
    }

    [Fact]
    public void AGroupOfStarsIsOnlyStarsAndANebulaWithAStarOnItOrBesideItIsNot()
    {
        // Three that bring all of the light between them; one that brings a third of it; and one bright enough, but off to the side.
        Ask(70, 70, 300, Star(69, 70, 150), Star(71, 70, 150), Star(70, 71.5, 100)).IsOnlyStars.ShouldBeTrue();
        Ask(70, 70, 300, Star(70, 70, 100)).ShouldSatisfyAllConditions(static f => f.Word.ShouldBe(CatalogueWord.Star), static f => f.IsOnlyStars.ShouldBeFalse());
        Ask(70, 70, 300, Star(72.9, 70, 250)).ShouldSatisfyAllConditions(static f => f.Word.ShouldBe(CatalogueWord.Star), static f => f.IsOnlyStars.ShouldBeFalse());
        Ask(70, 70, 300).IsOnlyStars.ShouldBeFalse();
    }

    [Fact]
    public void WithoutEnoughLoneStarsThereIsNoWitness()
    {
        var (found, stars) = Sky();
        CatalogueWitness.Read(stars.Take(CatalogueWitness.MinCalibrationStars - 1).ToList(), [.. found], static s => s.Significance, Fwhm).ShouldBeNull();
    }
}

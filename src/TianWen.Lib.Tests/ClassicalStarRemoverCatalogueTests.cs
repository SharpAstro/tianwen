using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;
using static TianWen.Lib.Tests.ClassicalStarRemoverTests;

namespace TianWen.Lib.Tests;

/// <summary>
/// One sky with every small thing in it that the star catalogue has to tell from a star, each with no other star near, and its two plates: by form
/// alone, and with the catalogue asked. Ten tests read them. Each of those made its own two at first, which took CI over two minutes (#2905).
/// </summary>
public sealed class AskedSkyFixture : IAsyncLifetime
{
    internal const double Small = 60 * Sigma, Bright = 200 * Sigma, Narrow = 0.4;

    // Over half as high as the photo's stars burn out.
    internal const double GalaxyCore = 0.6 * (Clip - Sky);

    internal static readonly (double X, double Y) FlatNebula = (600, 800), FlatPair = (250, 700), NebulaLikeAStar = (200, 250), StarLikeTheNebula = (300, 250),
        HotPixel = (400, 250), NarrowStar = (500, 250), Galaxy = (800, 250), Flank = (900, 500), Group = (600, 650), SoftNebula = (100, 600);

    // Five stars within two star widths, of which the catalogue lacks the last two, as it does in most groups on real photos.
    internal static readonly (double X, double Y)[] InTheGroup =
        [(Group.X - 2.0, Group.Y - 1.5), (Group.X + 1.5, Group.Y - 2.0), (Group.X - 0.5, Group.Y + 2.5), (Group.X + 2.5, Group.Y + 1.0), (Group.X - 3.2, Group.Y + 1.2)];

    // Three stars about a nebula, on its flank.
    internal static readonly (double X, double Y)[] OnTheFlank = [(Flank.X + 10, Flank.Y), (Flank.X - 5, Flank.Y + 8.7), (Flank.X - 5, Flank.Y - 8.7)];

    // A star in the middle of a small nebula with a flat top, so many px wide, the star so much of its height.
    internal static readonly (double X, double Y, double Radius, double Share)[] StarOnNebula = [(700, 500, 5, 1.0), (800, 500, 8, 0.4)];

    // A nebula of two lobes, 7 px apart, and a star of so many times their height so far from its middle.
    internal static readonly (double X, double Y, double Dx, double Dy, double Share)[] StarByLobes = [(500, 500, -8, 5.5, 3.0), (600, 500, 0, 0.5, 0.25)];

    // A bright star, and light with no star in the catalogue so far beside it, so many noises high and so many stars wide.
    internal static readonly (double X, double Y, double Off, double Height, double Wide)[] BesideAStar = [(700, 650, 4, 50, 2.2), (800, 650, 5, 90, 2.5), (900, 650, 0, 60, 8)];

    private StarlessPlate? _byForm, _asked;

    internal Field Field { get; } = MakeField(1,
        flats: [(FlatNebula.X, FlatNebula.Y, Bright, 7.0), (Flank.X, Flank.Y, Bright, 12.0), .. StarOnNebula.Select(static n => (n.X, n.Y, Small, n.Radius))],
        blobs: [(NebulaLikeAStar.X, NebulaLikeAStar.Y, Small, 1.45), (StarLikeTheNebula.X, StarLikeTheNebula.Y, Small, 1.45),
            (HotPixel.X, HotPixel.Y, Bright, Narrow), (NarrowStar.X, NarrowStar.Y, Bright, Narrow),
            (Galaxy.X, Galaxy.Y, 0.7 * GalaxyCore, 1.3), (Galaxy.X, Galaxy.Y, 0.3 * GalaxyCore, 4.0), (SoftNebula.X, SoftNebula.Y, Bright, 6.0),
            .. StarByLobes.SelectMany(static n => new[] { (n.X - 3.5, n.Y, Small, 1.8), (n.X + 3.5, n.Y, Small, 1.8) }),
            .. BesideAStar.Select(static s => (s.X + s.Off, s.Y, s.Height * Sigma, s.Wide))],
        extra: [new(FlatPair.X, FlatPair.Y, Bright, false), new(FlatPair.X + 1.5, FlatPair.Y, Bright, false), new(SoftNebula.X, SoftNebula.Y, Bright / 2, false),
            .. OnTheFlank.Select(static at => new Injected(at.X, at.Y, Bright / 5, false)),
            .. InTheGroup.Select(static at => new Injected(at.X, at.Y, Small, false)),
            .. StarOnNebula.Select(static n => new Injected(n.X, n.Y, n.Share * Small, false)),
            .. StarByLobes.Select(static n => new Injected(n.X + n.Dx, n.Y + n.Dy, n.Share * Small, false)),
            .. BesideAStar.Select(static s => new Injected(s.X, s.Y, 300 * Sigma, false))],
        clear: [FlatNebula, FlatPair, NebulaLikeAStar, StarLikeTheNebula, HotPixel, NarrowStar, Galaxy, Flank, Group, SoftNebula, .. StarOnNebula.Select(static n => (n.X, n.Y)),
            .. StarByLobes.Select(static n => (n.X, n.Y)), .. BesideAStar.Select(static s => (s.X, s.Y))]);

    internal StarlessPlate ByForm => _byForm ?? throw new InvalidOperationException("the plate by form is not made yet");

    internal StarlessPlate Asked => _asked ?? throw new InvalidOperationException("the plate that asks the catalogue is not made yet");

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        // What the photo has as stars, and a star at the second of each two that look alike.
        List<FrameStar> catalogue = [.. ClassicalStarRemoverCatalogueTests.CatalogueOf(Field, lacks: InTheGroup[3..]),
            ClassicalStarRemoverCatalogueTests.CatalogueStarOf(StarLikeTheNebula.X + 0.2, StarLikeTheNebula.Y + 0.1, Small),
            ClassicalStarRemoverCatalogueTests.CatalogueStarOf(NarrowStar.X + 0.2, NarrowStar.Y + 0.1, Bright * 2 * Narrow * Narrow / (1 + (Narrow * Narrow)))];
        _byForm = await ClassicalStarRemover.BuildAsync(Field.Image, cancellationToken: ct);
        _asked = await ClassicalStarRemover.BuildAsync(Field.Image, catalogue, options: null, cancellationToken: ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// The classical builder where it asks the star catalogue what is a star (<see cref="CatalogueWitness"/>, #2903), on the drawn skies of
/// <see cref="ClassicalStarRemoverTests"/>: small nebulae, a galaxy's core and what a star leaves of itself look like stars, and stars on a nebula do not.
/// </summary>
public class ClassicalStarRemoverCatalogueTests(AskedSkyFixture sky, ITestOutputHelper output) : IClassFixture<AskedSkyFixture>
{
    // The drawn stars as a catalogue has them, each up to 0.2 magnitudes and 0.3 px off, without those at the places it lacks.
    internal static List<FrameStar> CatalogueOf(Field field, (double X, double Y)[]? lacks = null)
    {
        var rng = new Random(11);
        var entries = field.Stars.Select(s => (s.X, s.Y, Entry: new FrameStar((float)(s.X + 0.6 * (rng.NextDouble() - 0.5)), (float)(s.Y + 0.6 * (rng.NextDouble() - 0.5)),
            (float)(20.0 - 2.5 * Math.Log10(s.Peak / Sigma) + 0.4 * (rng.NextDouble() - 0.5))))).ToList();
        return [.. entries.Where(e => lacks?.Contains((e.X, e.Y)) is not true).Select(static e => e.Entry)];
    }

    internal static FrameStar CatalogueStarOf(double x, double y, double peak) => new((float)x, (float)y, (float)(20.0 - 2.5 * Math.Log10(peak / Sigma)));

    private static FittedStar[] Around(StarlessPlate plate, double x, double y, double within)
        => [.. plate.Stars.Where(s => Math.Abs(s.X - x) < within && Math.Abs(s.Y - y) < within)];

    private void Say(string what, FittedStar[] sources)
        => output.WriteLine($"{what}: " + string.Join("; ", sources.Select(static s => $"{s.Outcome} burnt={s.Saturated} w={s.WidthScale:F2} z={s.Significance:F1}")));

    // Of the two plates of the one sky.
    private double ByForm(double x, double y, double radius) => ErrorRms(sky.ByForm, sky.Field, x, y, radius);

    private double Asked(double x, double y, double radius) => ErrorRms(sky.Asked, sky.Field, x, y, radius);

    [Fact]
    public void ABrightNebulaWithAFlatTopIsNoBurntOutStarAndStays()
    {
        // The Ghost Head beside the Tarantula: brighter than most stars, five pixels and more within 2 % of its top, and far
        // under the height at which that photo's stars burn out. Taken for a burnt-out star, it was gone from the plate.
        // And a star's own flat top of the same height: two stars of one brightness 1.5 px apart, which must go.
        var ((x, y), (px, py)) = (AskedSkyFixture.FlatNebula, AskedSkyFixture.FlatPair);
        WithinTwoPercentOfTheTop(sky.Field, (int)x, (int)y, 10).ShouldBeGreaterThan(5, "it has to look burnt out, or this shows nothing");
        foreach (var plate in new[] { sky.ByForm, sky.Asked })
        {
            var (on, pair) = (Around(plate, x, y, 10), Around(plate, px + 0.75, py, 3));
            Say("on the nebula", on);
            Say("the two stars", pair);
            on.ShouldNotBeEmpty();
            on.ShouldNotContain(static s => s.Saturated || s.Outcome == StarFitOutcome.Subtracted);
            ErrorRms(plate, sky.Field, x, y, 10.0).ShouldBeLessThan(0.5);
            pair.ShouldContain(static s => s.Outcome == StarFitOutcome.Subtracted);
            ErrorRms(plate, sky.Field, px + 0.75, py, 8.0).ShouldBeLessThan(3.0);
        }
    }

    private static int WithinTwoPercentOfTheTop(Field field, int x, int y, int reach)
    {
        var plane = field.Image.GetChannelSpan(0);
        var top = float.NegativeInfinity;
        for (var yy = y - reach; yy <= y + reach; yy++)
        {
            for (var xx = x - reach; xx <= x + reach; xx++)
            {
                top = Math.Max(top, plane[yy * Size + xx]);
            }
        }
        var near = 0;
        for (var yy = y - reach; yy <= y + reach; yy++)
        {
            for (var xx = x - reach; xx <= x + reach; xx++)
            {
                near += plane[yy * Size + xx] >= 0.98f * top ? 1 : 0;
            }
        }
        return near;
    }

    [Fact]
    public void ASmallNebulaStaysWhereTheCatalogueHasNoStarForIt()
    {
        // Two of them alike, less than half as wide again as a star, which by form alone are both stars. The catalogue has a star of
        // that brightness at the second, and none at the first.
        var ((x, y), (sx, sy)) = (AskedSkyFixture.NebulaLikeAStar, AskedSkyFixture.StarLikeTheNebula);
        Say("by form, the first", Around(sky.ByForm, x, y, 4));
        Say("by form, the second", Around(sky.ByForm, sx, sy, 4));
        Say("asked, the first", Around(sky.Asked, x, y, 4));
        Say("asked, the second", Around(sky.Asked, sx, sy, 4));

        Around(sky.ByForm, x, y, 4).ShouldContain(static s => s.Outcome == StarFitOutcome.Subtracted, "kept by its form it shows nothing");
        Around(sky.ByForm, sx, sy, 4).ShouldContain(static s => s.Outcome == StarFitOutcome.Subtracted);
        Around(sky.Asked, x, y, 4).ShouldNotContain(static s => s.Outcome == StarFitOutcome.Subtracted);
        Asked(x, y, 6.0).ShouldBeLessThan(0.5);
        Around(sky.Asked, sx, sy, 4).ShouldContain(static s => s.Outcome == StarFitOutcome.Subtracted);
    }

    [Fact]
    public void AStarOfHardlyMoreThanAPixelGoesWhereTheCatalogueHasItAndAHotPixelStays()
    {
        // Two of them alike, 0.4 times as wide as a star of this field. The catalogue has a star of that light at the second.
        var ((x, y), (sx, sy)) = (AskedSkyFixture.HotPixel, AskedSkyFixture.NarrowStar);
        Say("no star", Around(sky.Asked, x, y, 4));
        Say("a star", Around(sky.Asked, sx, sy, 4));
        var plate = sky.Asked.Plate.GetChannelSpan(0);
        var truth = sky.Field.Truth[0];
        var (hot, star) = ((int)y * Size + (int)x, (int)sy * Size + (int)sx);
        var round = (truth[star - 6] + truth[star + 6] + truth[star - 6 * Size] + truth[star + 6 * Size]) / 4;
        output.WriteLine($"over the sky, in noises: {(plate[hot] - round) / Sigma:F0} and {(plate[star] - round) / Sigma:F1}");

        Around(sky.ByForm, sx, sy, 4).ShouldContain(static s => s.Outcome == StarFitOutcome.TooNarrow, "taken by its form it shows nothing");
        Around(sky.Asked, x, y, 4).ShouldContain(static s => s.Outcome == StarFitOutcome.TooNarrow);
        plate[hot].ShouldBe(sky.Field.Image.GetChannelSpan(0)[hot], (float)(0.1 * Sigma));
        Around(sky.Asked, sx, sy, 4).ShouldContain(static s => s.Outcome == StarFitOutcome.Subtracted && !s.SecondPass);
        ((plate[star] - round) / Sigma).ShouldBe(0.0, 4.0);
    }

    [Fact]
    public void AStarOnASmallNebulaGoesAndTheNebulaStaysWhereTheCatalogueHasTheStar()
    {
        // On the wider one the star is so little of the light that what is found there is the nebula, and the star still stands after it.
        foreach (var (x, y, radius, share) in AskedSkyFixture.StarOnNebula)
        {
            var (left, now) = (ByForm(x, y, 2.0), Asked(x, y, 2.0));
            Say($"{radius} px wide, by form", Around(sky.ByForm, x, y, 5));
            Say($"{radius} px wide, asked", Around(sky.Asked, x, y, 5));
            output.WriteLine($"off the nebula without the star, within 2 px: {left:F1} noises by form, {now:F1} asked; within 8 px {Asked(x, y, 8.0):F1}");
            Around(sky.Asked, x, y, 5).ShouldContain(static s => s.Outcome == StarFitOutcome.Subtracted);
            now.ShouldBeLessThan(0.4 * share * AskedSkyFixture.Small / Sigma);
            now.ShouldBeLessThan(0.6 * left);
        }
    }

    [Fact]
    public void AStarOnANebulasFlankWithNoPeakOfItsOwnGoesWhereTheCatalogueHasIt()
    {
        // On the steep side of a nebula five times as high the star makes a shoulder, never a peak.
        foreach (var (x, y) in AskedSkyFixture.OnTheFlank)
        {
            Say($"by form, within 2 px {ByForm(x, y, 2.0):F1} noises off", Around(sky.ByForm, x, y, 3));
            Say($"asked, within 2 px {Asked(x, y, 2.0):F1} noises off", Around(sky.Asked, x, y, 3));
            Around(sky.Asked, x, y, 1).ShouldContain(static s => s.Outcome == StarFitOutcome.Subtracted && s.Catalogue == CatalogueWord.Star && s.CatalogueShare == 1f);
        }
        AskedSkyFixture.OnTheFlank.Average(at => Asked(at.X, at.Y, 2.0)).ShouldBeLessThan(0.4 * AskedSkyFixture.OnTheFlank.Average(at => ByForm(at.X, at.Y, 2.0)));
    }

    [Fact]
    public void TheHumpOfASoftNebulaIsNoPartOfTheStarOnIt()
    {
        // In the middle of a round nebula six times as wide and twice as high. Over a plane of sky the nebula's own hump counted as star, which
        // came out at the most the catalogue allows it, a third too high.
        var (x, y) = AskedSkyFixture.SoftNebula;
        var star = Around(sky.Asked, x, y, 1.5);
        Say($"asked, within 2 px {Asked(x, y, 2.0):F1} noises off", star);
        output.WriteLine("taken at " + string.Join(", ", star.Select(static s => $"{s.Amplitude / Sigma:F1}")) + $" noises of {AskedSkyFixture.Bright / 2 / Sigma:F0}");
        star.ShouldContain(static s => s.Outcome == StarFitOutcome.Subtracted && s.Catalogue == CatalogueWord.Star);
        Asked(x, y, 2.0).ShouldBeLessThan(0.1 * AskedSkyFixture.Bright / 2 / Sigma);
    }

    [Theory]
    [InlineData(1.1, 0.8, false, 1.1)]    // a height the star may have, whatever the bent sky leaves of it
    [InlineData(0.9, -0.4, false, 0.9)]
    [InlineData(2.6, 1.2, true, 1.2)]     // a nebula's hump, counted as star over a plane
    [InlineData(2.6, 1.6, false, 1.3)]    // more than the most by both
    [InlineData(3.8, 0.2, false, 0.0)]    // no star at all
    [InlineData(3.8, -1.3, false, 0.0)]
    [InlineData(3.8, double.NaN, false, 0.0)]
    [InlineData(0.2, 1.1, false, 0.0)]    // under a quarter of its light
    [InlineData(double.NaN, 1.1, false, 0.0)]
    public void OnlyAStarFoundTooHighIsAskedForAgainWithASkyThatBends(double plane, double bent, bool isBent, double height)
        => ClassicalStarRemover.StandingHeight(200 * plane, 200 * bent, star: 200, most: 1.3 * 200).ShouldBe(height > 0 ? (isBent, 200 * height) : null);

    [Fact]
    public void ASmallNebulaKeepsItsLightWhereAStarByItOrInItGoes()
    {
        // Two lobes of one small nebula, and a star of three times their height two star widths from the nearer, or a weak one between them.
        foreach (var (x, y, dx, dy, share) in AskedSkyFixture.StarByLobes)
        {
            Say($"a star of {share} times its height, asked", Around(sky.Asked, x - 2, y + 2, 9));
            output.WriteLine($"off the nebula, over both lobes: {ByForm(x, y, 6.0):F1} noises by form, {Asked(x, y, 6.0):F1} asked, of {AskedSkyFixture.Small / Sigma:F0}");
            Around(sky.Asked, x + dx, y + dy, 1.5).ShouldContain(static s => s.Outcome == StarFitOutcome.Subtracted);
            Asked(x, y, 6.0).ShouldBeLessThan(0.1 * AskedSkyFixture.Small / Sigma);
        }
    }

    [Fact]
    public void AGroupOfStarsTooCloseToPartGoesWholeWhereTheCatalogueHasThem()
    {
        // Five stars within two star widths: one source, too wide for a star, which by form alone is a knot of a nebula. The catalogue has three
        // of them, over half of its light. Taken star by star, the other two would stand.
        var (x, y) = AskedSkyFixture.Group;
        var (left, now) = (ByForm(x, y, 5.0), Asked(x, y, 5.0));
        Say("by form", Around(sky.ByForm, x, y, 6));
        Say("asked", Around(sky.Asked, x, y, 6));
        output.WriteLine($"off the sky without the group, within 5 px: {left:F1} noises by form, {now:F1} asked, of {AskedSkyFixture.Small / Sigma:F0} a star");
        Around(sky.ByForm, x, y, 6).ShouldContain(static s => s.Outcome == StarFitOutcome.Knot, "taken by its form it shows nothing");
        now.ShouldBeLessThan(0.1 * left);
        now.ShouldBeLessThan(0.1 * AskedSkyFixture.Small / Sigma);
    }

    [Fact]
    public void ACentreDimmerThanItsOwnWingsIsAGalaxysWhereTheCatalogueHasNoLight()
    {
        // The bright centre of M105: over half as high as the photo's stars burn out, not flat, in a wide halo that a star of its height has
        // not. That is how a star undersampled and burnt out looks as well, so by its form it is one.
        var (x, y) = AskedSkyFixture.Galaxy;
        Say("by form", Around(sky.ByForm, x, y, 10));
        Say("asked", Around(sky.Asked, x, y, 10));
        output.WriteLine($"off the galaxy, within 10 px: {ByForm(x, y, 10.0):F1} noises by form, {Asked(x, y, 10.0):F1} asked");
        Around(sky.ByForm, x, y, 3).ShouldContain(static s => s.Saturated && s.Outcome == StarFitOutcome.Subtracted, "kept by its form it shows nothing");
        Around(sky.Asked, x, y, 3).ShouldNotContain(static s => s.Outcome == StarFitOutcome.Subtracted);
        Asked(x, y, 10.0).ShouldBeLessThan(1.0);
    }

    [Fact]
    public void WhatABrightStarLeavesOfItselfIsFilledAndAGlowWiderThanItStays()
    {
        // A lens throws a star's red out of focus and beside the rest: a soft disc that only shows once the star is taken out. The catalogue has
        // no star for it, as it has none for a small nebula. A glow wider than the star's own disc is a nebula with the star on it.
        foreach (var (x, y, off, height, wide) in AskedSkyFixture.BesideAStar)
        {
            // The mean light over 5 x 5 pixels, over the sky, by what was drawn there.
            var left = Enumerable.Range(0, 25).Average(i => sky.Asked.Plate.GetChannelSpan(0)[((int)y - 2 + (i / 5)) * Size + (int)(x + off) - 2 + (i % 5)] - Sky) / (height * Sigma);
            Say($"beside the star, {off} px off and {wide} stars wide: {left:F2} of it stands", Around(sky.Asked, x, y, 8));
            Around(sky.Asked, x, y, 8).Any(static s => s.SecondPass && s.Outcome is StarFitOutcome.Knot or StarFitOutcome.NoFit).ShouldBeTrue("or there is nothing to tell apart");
            if (off > 0)
            {
                left.ShouldBeLessThan(0.3, "0.6 and 0.7 of them stood, kept as nebulae");
            }
            else
            {
                left.ShouldBeGreaterThan(0.45, "the star takes a part of it with itself, and the fill took most of the rest");
            }
        }
    }

    [Fact]
    public void ACatalogueOfThePhotosOwnStarsTakesNoFewerOfThem()
    {
        int Taken(StarlessPlate plate) => sky.Field.Stars.Count(s => Around(plate, s.X, s.Y, 1.5).Any(static f => f.Outcome == StarFitOutcome.Subtracted));
        var (before, now) = (Taken(sky.ByForm), Taken(sky.Asked));
        output.WriteLine($"of {sky.Field.Stars.Count} stars {before} taken by form, {now} asked");
        now.ShouldBeGreaterThanOrEqualTo(before);
        Around(sky.Asked, sky.Field.Knot.X, sky.Field.Knot.Y, 6).ShouldNotContain(static s => s.Outcome == StarFitOutcome.Subtracted);
    }

    [Fact(Timeout = 300_000)]
    public async Task WhatAPairLeavesIsNoStarOfHardlyMoreThanAPixel()
    {
        // Pairs that go as one fit. What is left where the second star was is narrow too, and the catalogue has a star there; taken for that
        // star, it undid a pair of the Carina photo of 2024-03-07, and both stood.
        var pairs = Enumerable.Range(0, 24).Select(static j => 4 + 8 * j).Select(static k => (X: 70.0 + 63 * (k % 15), Y: 90.0 + 67 * (k / 15), Apart: 4.4 + 0.1 * (k % 10), Turn: 0.7 * k)).ToArray();
        var second = pairs.Select(static p => (X: p.X + p.Apart * Math.Cos(p.Turn), Y: p.Y + p.Apart * Math.Sin(p.Turn))).ToArray();
        var field = MakeField(1, seed: 22, extra: [.. pairs.Select(static p => new Injected(p.X, p.Y, 41 * Sigma, false)), .. second.Select(static p => new Injected(p.X, p.Y, 37.6 * Sigma, false))]);

        var plate = await ClassicalStarRemover.BuildAsync(field.Image, CatalogueOf(field), options: null, cancellationToken: TestContext.Current.CancellationToken);

        var scraps = pairs.Zip(second, (a, b) => Around(plate, (a.X + b.X) / 2, (a.Y + b.Y) / 2, 5)).SelectMany(static s => s)
            .Where(static s => s.Outcome == StarFitOutcome.Subtracted && s.WidthScale < 0.5).ToArray();
        Say($"taken at under half a star's width, of {pairs.Length} pairs", scraps);
        scraps.ShouldBeEmpty();
        pairs.Concat(pairs.Zip(second, static (a, b) => (b.X, b.Y, a.Apart, a.Turn))).Max(p => ErrorRms(plate, field, p.X, p.Y, 2.0)).ShouldBeLessThan(5.0);
    }

    [Fact(Timeout = 300_000)]
    [Trait("Category", "Heavy")]
    public async Task WhereTooFewStarsBurnOutTheCatalogueSaysWhichFlatTopIsAStars()
    {
        // Two burnt-out stars, too few to read a height off, one of them a giant whose brightest pixel lies far from its middle; and a nebula
        // with a flat top. And five soft spots with a far brighter star in the catalogue: burnt out by its word, but none near as high.
        const double height = 200 * Sigma;
        (double X, double Y)[] soft = [(150.0, 150.0), (850.0, 150.0), (150.0, 850.0), (850.0, 850.0), (512.0, 900.0)], burnt = [(250.0, 700.0), (512.0, 512.0)];
        var field = MakeField(1, giant: (512.0, 512.0, 5.0e3), flats: [(600.0, 800.0, height, 7.0), .. soft.Select(static at => (at.X, at.Y, height, 4.0))],
            extra: [new Injected(250.0, 700.0, 20.0, true)], burntOut: false);
        List<FrameStar> catalogue = [.. CatalogueOf(field), .. soft.Select(static at => CatalogueStarOf(at.X, at.Y, 6 * height))];
        var ct = TestContext.Current.CancellationToken;

        WithinTwoPercentOfTheTop(field, 600, 800, 10).ShouldBeGreaterThan(5, "it has to look burnt out, or this shows nothing");
        var byForm = await ClassicalStarRemover.BuildAsync(field.Image, cancellationToken: ct);
        Say("by form, the nebula", Around(byForm, 600, 800, 10));
        Around(byForm, 600, 800, 10).ShouldContain(static s => s.Saturated && s.Outcome == StarFitOutcome.Subtracted, "kept by its form it shows nothing");

        var plate = await ClassicalStarRemover.BuildAsync(field.Image, catalogue, options: null, cancellationToken: ct);
        foreach (var (x, y) in soft)
        {
            Say("asked, a soft spot", Around(plate, x, y, 2));
            Around(plate, x, y, 2).ShouldContain(static s => s.Saturated && s.CatalogueShare >= CatalogueWitness.BurntOutShare, "burnt out by the catalogue's word, or it shows nothing");
        }
        Say("asked, the nebula", Around(plate, 600, 800, 10));
        Around(plate, 600, 800, 10).ShouldNotContain(static s => s.Outcome == StarFitOutcome.Subtracted);
        ErrorRms(plate, field, 600, 800, 10.0).ShouldBeLessThan(0.5);
        foreach (var (x, y) in burnt)
        {
            Say("asked, a star", Around(plate, x, y, 3));
            Around(plate, x, y, 3).ShouldContain(static s => s.Saturated && s.Outcome == StarFitOutcome.Subtracted);
        }
    }

    [Theory(Timeout = 300_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALumpBesideAGiantOrAtThePhotosEndIsJudgedByItsForm(bool catalogued)
    {
        // A little wider than a star, a lump is a nebula's where the catalogue has no star. Beside a giant it is the giant's own, whether or not
        // the catalogue has the giant, and at the photo's end it is a star that is cut or has its centre past it.
        const double height = 100 * Sigma, wide = 1.45;
        var field = MakeField(1, giant: (512.0, 512.0, 5.0e3), blobs: [(540.0, 512.0, height, wide), (Size - Ring - 7.0, 640.0, height, wide), (600.0, 800.0, height, wide)]);
        List<FrameStar> catalogue = [.. CatalogueOf(field).Where(s => catalogued || Math.Abs(s.X - 512.0f) > 1f || Math.Abs(s.Y - 512.0f) > 1f)];
        catalogue.Count.ShouldBe(field.Stars.Count - (catalogued ? 0 : 1));

        var plate = await ClassicalStarRemover.BuildAsync(field.Image, catalogue, options: null, cancellationToken: TestContext.Current.CancellationToken);

        Say("beside the giant", Around(plate, 540, 512, 3));
        Say("at the end", Around(plate, Size - Ring - 7, 640, 3));
        Say("far from both", Around(plate, 600, 800, 3));
        Around(plate, 540, 512, 3).ShouldContain(static s => s.Outcome == StarFitOutcome.Subtracted && s.Significance > 50f);
        Around(plate, Size - Ring - 7, 640, 3).ShouldContain(static s => s.Outcome == StarFitOutcome.Subtracted && s.Significance > 50f);
        Around(plate, 600, 800, 3).ShouldNotContain(static s => s.Outcome == StarFitOutcome.Subtracted);
        Around(plate, 512, 512, 3).ShouldContain(static s => s.Saturated && s.Outcome == StarFitOutcome.Subtracted, "the giant itself goes either way");
    }
}

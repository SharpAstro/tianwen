using System;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;
using static TianWen.Lib.Tests.ClassicalStarRemoverTests;

namespace TianWen.Lib.Tests;

/// <summary>
/// What looks like a faint star to the builder of the truth plates and is none: small sources that the star catalogue has no star for although it has every one
/// as bright (<see cref="CatalogueFinding.IsSurelyNoStar"/>); where it does not go so deep, those on bright nebula that do not stand over all their eight sides
/// (<see cref="NebulaKnots"/>, #2933); and the peaks of the noise along a step in a stack's frame count (#2936).
/// </summary>
public class NebulaKnotsTests(ITestOutputHelper output)
{
    [Theory(Timeout = 300_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatTheCatalogueHasNoStarForStaysWhereItIsAKnotOrTheCatalogueWouldHaveIt(bool isDeep)
    {
        // On the bright nebula, 60 noises over the sky, small knots, and a star that the catalogue has. On the faint one, 25 noises, a ridge that looks like a row
        // of stars, and a source as a star is that the catalogue has none for. One more of those on plain sky, which by moonlight is 45 noises brighter there than
        // at the other side. In a crowded field a catalogue ends where these are, and the two may well be stars that it lacks. One that goes four magnitudes deeper
        // would have them: they are small galaxies.
        (double X, double Y) bright = (700, 650), faint = (250, 280), starOnBright = (700, 650), lackedOnFaint = (225, 255), lackedOnSky = (900, 150);
        var knots = Enumerable.Range(0, 6).Select(k => (X: bright.X + (40 * Math.Cos(k * Math.PI / 3)), Y: bright.Y + (40 * Math.Sin(k * Math.PI / 3)), Wide: 1.0 + (0.05 * k))).ToArray();
        var ridge = Enumerable.Range(-3, 7).Select(k => (X: faint.X + 25 + (4.6 * k), Y: faint.Y + 25 + (1.8 * k))).ToArray();
        Injected[] lacked = [new(lackedOnFaint.X, lackedOnFaint.Y, 35 * Sigma, false), new(lackedOnSky.X, lackedOnSky.Y, 35 * Sigma, false)];
        (double, double, double, double)[] blobs = [.. knots.Select(static k => (k.X, k.Y, 30 * Sigma, k.Wide)), .. ridge.Select(static r => (r.X, r.Y, 26 * Sigma, 1.0)),
            .. isDeep ? lacked.Select(static s => (s.X, s.Y, s.Peak, 1.0)) : []];
        var field = MakeField(1, slope: 0.05, flats: [(bright.X, bright.Y, 60 * Sigma, 100), (faint.X, faint.Y, 25 * Sigma, 90)], blobs: blobs,
            extra: [new(starOnBright.X, starOnBright.Y, 60 * Sigma, false), .. isDeep ? [] : lacked],
            clear: [bright, faint, lackedOnSky, lackedOnFaint, ridge[^1], .. knots.Select(static k => (k.X, k.Y))]);
        var rng = new Random(5);
        List<FrameStar> catalogue = [.. ClassicalStarRemoverCatalogueTests.CatalogueOf(field, lacks: [lackedOnFaint, lackedOnSky]),
            .. Enumerable.Range(0, isDeep ? 3000 : 0).Select(_ => new FrameStar((float)(Size * rng.NextDouble()), (float)(Size * rng.NextDouble()), (float)(20.2 + rng.NextDouble())))];
        var plate = await ClassicalStarRemover.BuildAsync(field.Image, catalogue, options: null, cancellationToken: TestContext.Current.CancellationToken);

        foreach (var (name, x, y, isStar) in knots.Select(static (k, i) => ($"knot {i}", k.X, k.Y, false)).Concat(ridge.Select(static (r, i) => ($"ridge {i}", r.X, r.Y, false)))
            .Concat([("star", starOnBright.X, starOnBright.Y, true), ("lacked, on nebula", lackedOnFaint.X, lackedOnFaint.Y, !isDeep), ("lacked, on plain sky", lackedOnSky.X, lackedOnSky.Y, !isDeep)]))
        {
            var near = plate.Stars.Where(s => Math.Abs(s.X - x) < 1.5 && Math.Abs(s.Y - y) < 1.5).ToArray();
            var off = ErrorRms(plate, field, x, y, 3.0);
            output.WriteLine($"{name}: {off:F2} noises off; " + string.Join("; ", near.Select(static s => $"{s.Outcome} w={s.WidthScale:F2} z={s.Significance:F1} over the sky {s.SkyAbove:F0} {s.Catalogue}")));
            if (isStar)
            {
                near.ShouldContain(static s => s.Outcome == StarFitOutcome.Subtracted, name);
                off.ShouldBeLessThan(2.0, name);
            }
            else
            {
                near.ShouldNotContain(static s => s.Outcome == StarFitOutcome.Subtracted, name);
                off.ShouldBeLessThan(0.5, name);
            }
        }
        plate.Stars.Count(s => s.Outcome == StarFitOutcome.Knot && knots.Any(k => Math.Abs(s.X - k.X) < 1.5 && Math.Abs(s.Y - k.Y) < 1.5)).ShouldBeGreaterThan(3, "knots that nothing found show nothing");
        if (isDeep)
        {
            plate.Stars.ShouldContain(s => s.Outcome == StarFitOutcome.Knot && Math.Abs(s.X - lackedOnSky.X) < 1.5 && Math.Abs(s.Y - lackedOnSky.Y) < 1.5, "found, and left");
        }
    }

    /// <summary>
    /// Two sources on plain sky that a catalogue lacks although it goes four magnitudes deeper than they are bright. One is as blue as the stars: a small galaxy.
    /// The other is a carbon star, with next to no blue light, and the catalogue is cut off by that.
    /// </summary>
    [Fact(Timeout = 300_000)]
    public async Task ACarbonStarIsAStarAlthoughTheCatalogueGoesFarDeeper()
    {
        (double X, double Y) galaxy = (900, 400), carbon = (250, 300);
        var field = MakeField(3, extra: [new(galaxy.X, galaxy.Y, 40 * Sigma, false)], burntOut: false, clear: [galaxy, carbon]);
        var planes = new float[3][,];
        for (var c = 0; c < planes.Length; c++)
        {
            planes[c] = new float[Size, Size];
            var light = field.Image.GetChannelSpan(c);
            var height = (c switch { 0 => 80, 1 => 20, _ => 0 }) * Sigma;
            for (var i = 0; i < light.Length; i++)
            {
                var (dx, dy) = ((i % Size) - carbon.X, (i / Size) - carbon.Y);
                // As the scene's stars are drawn, 3 px wide.
                planes[c][i / Size, i % Size] = light[i] + (float)(height * Math.Pow(1.0 + (((dx * dx) + (dy * dy)) * 4.0 * (Math.Pow(2.0, 1.0 / 3.0) - 1.0) / 9.0), -3.0));
            }
        }
        var photo = new Image(planes, field.Image.BitDepth, field.Image.MaxValue, 0f, 0f, field.Image.ImageMeta);
        var rng = new Random(5);
        List<FrameStar> catalogue = [.. ClassicalStarRemoverCatalogueTests.CatalogueOf(field, lacks: [galaxy]),
            .. Enumerable.Range(0, 3000).Select(_ => new FrameStar((float)(Size * rng.NextDouble()), (float)(Size * rng.NextDouble()), (float)(20.2 + rng.NextDouble())))];
        var plate = await ClassicalStarRemover.BuildAsync(photo, catalogue, options: null, cancellationToken: TestContext.Current.CancellationToken);

        StarFitOutcome[] At((double X, double Y) at) => [.. plate.Stars.Where(s => Math.Abs(s.X - at.X) < 1.5 && Math.Abs(s.Y - at.Y) < 1.5).Select(static s => s.Outcome)];
        output.WriteLine($"galaxy: {string.Join(", ", At(galaxy))}; carbon star: {string.Join(", ", At(carbon))}, {ErrorRms(plate, field, carbon.X, carbon.Y, 3.0):F2} noises off");
        At(galaxy).ShouldBe([StarFitOutcome.Knot]);
        At(carbon).ShouldBe([StarFitOutcome.Subtracted]);
        ErrorRms(plate, field, carbon.X, carbon.Y, 3.0).ShouldBeLessThan(2.0);
    }

    /// <summary>
    /// What glows in a globular cluster is starlight, and what stands in it are its stars, run into one another: the catalogue lacks two in three of them in the
    /// core of Omega Centauri. The same small sources stay on a nebula.
    /// </summary>
    [Fact(Timeout = 300_000)]
    public async Task InAGlobularClusterTheyAreStars()
    {
        (double X, double Y) cluster = (300, 300), nebula = (700, 700);
        (double X, double Y)[] Six((double X, double Y) about) => [.. Enumerable.Range(0, 6).Select(k => (about.X + (40 * Math.Cos(k * Math.PI / 3)), about.Y + (40 * Math.Sin(k * Math.PI / 3))))];
        var (stars, knots) = (Six(cluster), Six(nebula));
        var field = MakeField(1, flats: [(cluster.X, cluster.Y, 60 * Sigma, 100), (nebula.X, nebula.Y, 60 * Sigma, 100)],
            blobs: [.. stars.Concat(knots).Select(static k => (k.X, k.Y, 30 * Sigma, 1.0))], clear: [cluster, nebula, .. stars, .. knots]);
        var scene = CatalogueScene.Unsolved with { Solved = true, PixelScaleArcsec = 4.0, Globulars = [new GalaxyNuclei.Ellipse("a cluster", cluster.X, cluster.Y, 100, 100, 0.0, true)] };
        var plate = await ClassicalStarRemover.BuildAfterGiantsAsync(field.Image, scene, ClassicalStarRemoverCatalogueTests.CatalogueOf(field), cancellationToken: TestContext.Current.CancellationToken);

        int Taken((double X, double Y)[] of) => of.Count(at => plate.Stars.Any(s => s.Outcome == StarFitOutcome.Subtracted && Math.Abs(s.X - at.X) < 1.5 && Math.Abs(s.Y - at.Y) < 1.5));
        output.WriteLine($"taken out: {Taken(stars)} of {stars.Length} in the cluster, {Taken(knots)} of {knots.Length} on the nebula");
        Taken(stars).ShouldBe(stars.Length);
        Taken(knots).ShouldBe(0);
    }

    [Fact(Timeout = 300_000)]
    public async Task AStepInAStacksFrameCountIsNoRowOfStars()
    {
        // The rows from here on hold fewer frames and are 18 noises darker, as at the lower edge of the Orion photo of 2022-12-03. The finder weighs a source
        // against the sky of a block, and beside the step that is far too dark for the bright side: every peak of the noise there was a star.
        const int Step = 960;
        (double X, double Y)[] beside = [(300.3, Step - 5.2), (620.6, Step + 5.4)];
        var even = MakeField(1, extra: [.. beside.Select(static at => new Injected(at.X, at.Y, 40 * Sigma, false))], clear: beside);
        var (light, planes, truth) = (even.Image.GetChannelSpan(0).ToArray(), new float[Size, Size], even.Truth[0].AsSpan().ToArray());
        for (var i = 0; i < light.Length; i++)
        {
            var down = i / Size >= Step && light[i] > 0 ? (float)(18 * Sigma) : 0f;
            planes[i / Size, i % Size] = light[i] - down;
            truth[i] -= down;
        }
        var field = even with { Image = new Image([planes], even.Image.BitDepth, even.Image.MaxValue, 0f, 0f, even.Image.ImageMeta), Truth = [truth] };
        var plate = await ClassicalStarRemover.BuildAsync(field.Image, ClassicalStarRemoverCatalogueTests.CatalogueOf(field), options: null, cancellationToken: TestContext.Current.CancellationToken);

        var along = plate.Stars.Where(static s => s.Y >= Step - 12 && s.Y < Step + 2).ToArray();
        var drawn = along.Where(s => field.Stars.Any(d => Math.Abs(d.X - s.X) < 4 && Math.Abs(d.Y - s.Y) < 4)).ToArray();
        var taken = along.Except(drawn).Count(static s => s.Outcome == StarFitOutcome.Subtracted);
        output.WriteLine($"{along.Length} sources along the step, {drawn.Length} of them drawn stars; of the others {taken} were taken out");
        (along.Length - drawn.Length).ShouldBeGreaterThan(20, "with no peak of the noise found there this shows nothing");
        taken.ShouldBeLessThan(10, "57 of them were before");
        foreach (var (x, y) in beside)
        {
            output.WriteLine($"star at {x}, {y}: " + string.Join("; ", plate.Stars.Where(s => Math.Abs(s.X - x) < 5 && Math.Abs(s.Y - y) < 5).Select(static s => $"({s.X:F1}, {s.Y:F1}) {s.Outcome} {s.Model} w={s.WidthScale:F2} z={s.Significance:F1}")));
            plate.Stars.ShouldContain(s => Math.Abs(s.X - x) < 1 && Math.Abs(s.Y - y) < 1 && s.Outcome == StarFitOutcome.Subtracted, $"the star at {x}, {y}");
        }
    }

    /// <summary>A star, the same star on the edge of something as bright, and one of a row: how far each stands over its highest side.</summary>
    [Theory]
    [InlineData("alone", 0.95, 1.0)]
    [InlineData("on an edge", -0.4, -0.2)]
    [InlineData("in a row", -0.1, 0.1)]
    [InlineData("on a slope", 0.3, 0.5)]
    public void AStarStandsOverItsSurroundingsOnEverySide(string how, double from, double to)
    {
        const int Side = 41;
        const double At = 20.3;
        var light = new float[Side * Side];
        for (var y = 0; y < Side; y++)
        {
            for (var x = 0; x < Side; x++)
            {
                double Star(double sx, double sy) => 10.0 * Math.Pow(1.0 + ((((x - sx) * (x - sx)) + ((y - sy) * (y - sy))) / 3.0), -3.0);
                light[(y * Side) + x] = (float)(50.0 + how switch
                {
                    "on an edge" => Star(At, At) + (x > At ? 10.0 : 0.0),
                    "in a row" => Enumerable.Range(-6, 13).Sum(k => Star(At + (2.0 * k), At)),
                    "on a slope" => Star(At, At) + (0.8 * (x - At)),
                    _ => Star(At, At),
                });
            }
        }
        var side = SourceSides.At(light, Side, absent: null, PixelRect.FromLTRB(0, 0, Side, Side), At, At, fwhm: 2.0).OverTheHighest;
        output.WriteLine($"{how}: {side:F2}");
        side.ShouldBeInRange(from, to);
        double.IsNaN(SourceSides.At(light, Side, absent: null, PixelRect.FromLTRB(19, 0, Side, Side), At, At, fwhm: 2.0).OverTheHighest).ShouldBeTrue("a side that cannot be read");
    }

    /// <summary>The brighter the nebula, the more a source has to stand out that the catalogue has no star for; what cannot be read is no knot.</summary>
    [Theory]
    [InlineData(5, -1.0, false)]
    [InlineData(15, 0.0, false)]
    [InlineData(18, 0.1, true)]
    [InlineData(18, 0.2, false)]
    [InlineData(25, 0.4, true)]
    [InlineData(25, 0.5, false)]
    [InlineData(50, 1.0, true)]
    [InlineData(18, double.NaN, false)]
    public void TheBrighterTheNebulaTheLessASourceIsAStar(double ground, double side, bool isKnot) => NebulaKnots.IsKnot(ground, side).ShouldBe(isKnot);
}

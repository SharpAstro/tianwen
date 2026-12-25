using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.Imaging.StarRemoval.Giants;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>A colour photo with a giant star, spikes and a reflection, and what the step makes of it: measured once, looked at by
/// every test of the class.</summary>
public sealed class GiantStarRemovalFixture
{
    internal GiantStarScene Scene { get; } = GiantStarScene.Draw(size: 900, channels: 3, spikes: true, reflection: true, stars: 700, nebula: 9, seed: 11);

    internal Image Photo { get; }

    internal Image Plate { get; }

    internal ImmutableArray<RemovedGiant> Giants { get; }

    public GiantStarRemovalFixture()
    {
        // The colours of a stack end a few pixels apart, so along an edge the photo is empty in one of them and not in the others.
        for (var i = 0; i < Scene.Size; i++)
        {
            Scene.Photo[1][0, i] = 0;
            Scene.Photo[2][Scene.Size - 1, i] = float.NaN;
        }
        Photo = Scene.PhotoImage;
        (Plate, Giants) = GiantStarRemoval.Apply(Photo, catalogue: null, progress: null, TestContext.Current.CancellationToken);
    }
}

/// <summary>The giant with a nebula of its own, and a bright knot in it, among four others: three tests look at it, and it is taken apart
/// once for all of them, which spares two whole runs of the step (#2900).</summary>
public sealed class LitGiantFixture
{
    internal const double WidePx = 60, Light = 25, KnotTowards = 2.9;
    internal const int Seed = 53;

    internal GiantStarScene Scene { get; } = Draw(WidePx, Light, wisps: 0, lobes: 0, Knot(KnotTowards));

    internal Image Plate { get; }

    internal ImmutableArray<RemovedGiant> Giants { get; }

    public LitGiantFixture()
        => (Plate, Giants) = GiantStarRemoval.Apply(Scene.PhotoImage, catalogue: null, progress: null, TestContext.Current.CancellationToken);

    internal static GiantStarScene Draw(double widePx, double light, double wisps, double lobes, (double Dx, double Dy, double WidePx, double Light)? knot = null)
        => GiantStarScene.Draw(size: 1000, channels: 1, spikes: false, reflection: false, stars: 500, nebula: 0, seed: Seed,
            lit: (widePx, light), others: GiantStarScene.FourOthers, wisps: wisps, lobes: lobes, knot: knot);

    // As IC 349 stands beside Merope: at least as bright there as the star's own light, and twice as wide as a star.
    internal static (double Dx, double Dy, double WidePx, double Light) Knot(double towards)
        => (24 * Math.Cos(towards), 24 * Math.Sin(towards), 2.4, 300);
}

/// <summary>
/// <see cref="GiantStarRemoval"/>, the step before TianWen's own star remover: a star as bright as Antares is measured on the photo
/// and taken out, and everything that is not its light stays. The scenes are drawn, so the photo without the giant is known pixel
/// by pixel; how the step does on real photos is in docs/plans/star-remover-training.md, "Giant stars by measurement".
/// </summary>
// Not in the "Imaging" collection, which runs its classes one at a time for no reason but grouping: this class is its longest, and the
// one switch it shares with another class (ScratchMemory.StartsAsNaN) changes no answer that is right (#2054, #2900).
public class GiantStarRemovalTests(GiantStarRemovalFixture measured, LitGiantFixture litGiant, ITestOutputHelper output)
    : IClassFixture<GiantStarRemovalFixture>, IClassFixture<LitGiantFixture>
{
    // Everything left between two distances from a place, in units of the sky's noise: the plate less the photo that never had the
    // giant. `butNot` leaves out what is within 40 px of a second place.
    private static double[] LeftBetween(GiantStarScene scene, Image plate, int channel, double x0, double y0, double from, double to, (double X, double Y)? butNot = null)
    {
        const double about = 40;
        var left = new List<double>();
        for (var y = 0; y < scene.Size; y++)
        {
            for (var x = 0; x < scene.Size; x++)
            {
                var r = Math.Sqrt(((x - x0) * (x - x0)) + ((y - y0) * (y - y0)));
                if (r >= from && r < to && (butNot is not { } other || Math.Pow(x - other.X, 2) + Math.Pow(y - other.Y, 2) > about * about))
                {
                    left.Add((plate[channel, y, x] - scene.Truth[channel][y, x]) / GiantStarScene.Noise);
                }
            }
        }
        left.Sort();
        return [.. left];
    }

    private static double Middle(double[] sorted) => sorted[sorted.Length / 2];

    private static double Spread(double[] sorted) => (sorted[(int)(sorted.Length * .84)] - sorted[(int)(sorted.Length * .16)]) / 2;

    // No light left round a giant and none too much taken (the middle value), neither rays nor holes (the spread), and a filled
    // middle at the ground's level. `often` is how many times the sure bounds these are, for a nebula the measurement has to share
    // its light with.
    private void ShouldLeaveTheRest(GiantStarScene scene, Image plate, RemovedGiant giant, double often = 1, (double X, double Y)? butNot = null, double? level = null,
        double filledLevel = 1.5, double filledSpread = 2.2)
    {
        (double From, double To, double Middle, double Spread)[] rings = [(giant.FilledPx + 2, 45, .3, .8), (45, 90, .3, .4), (90, 180, .25, .2), (180, 440, .12, .07)];
        var wrong = new List<string>();
        for (var c = 0; c < scene.Photo.Length; c++)
        {
            foreach (var (from, to, middle, spread) in rings)
            {
                var left = LeftBetween(scene, plate, c, giant.X, giant.Y, from, to, butNot);
                if (left.Length < 1000)
                {
                    // A small photo has none of it but its corners' ends.
                    continue;
                }
                var most = level ?? (often * middle);
                var says = string.Create(CultureInfo.InvariantCulture, $"colour {c}, {from:0} to {to:0} px: middle {Middle(left):+0.000;-0.000} (at most {most:0.00}), spread {Spread(left):0.000} (at most {often * spread:0.00}), all {left[0]:0.0} to {left[^1]:0.0} of the sky's noise");
                output.WriteLine(says);
                if (Math.Abs(Middle(left)) > most || Spread(left) > often * spread)
                {
                    wrong.Add(says);
                }
            }
            // The middle cannot be measured: it is filled with the ground about it and grain like the photo's, so this is the
            // difference of two skies: 1.4 for the grain alone. A star of the measurement's own making would stand out of it.
            var filled = LeftBetween(scene, plate, c, giant.X, giant.Y, 0, giant.FilledPx - 2);
            var fills = string.Create(CultureInfo.InvariantCulture, $"colour {c}, filled: middle {Middle(filled):+0.00;-0.00}, spread {Spread(filled):0.00}, all {filled[0]:0.0} to {filled[^1]:0.0}");
            output.WriteLine(fills);
            if (Math.Abs(Middle(filled)) > filledLevel || Spread(filled) < .8 || Spread(filled) > filledSpread || filled[^1] > Math.Max(8, filledLevel + 6.5))
            {
                wrong.Add(fills);
            }
        }
        wrong.ShouldBeEmpty();
    }

    [Fact]
    public void AGiantWithSpikesAndAReflectionIsTakenOutAndTheRestOfThePhotoStays()
    {
        var giant = measured.Giants.ShouldHaveSingleItem();
        output.WriteLine(giant.Describe());
        giant.X.ShouldBe(measured.Scene.X, .5);
        giant.Y.ShouldBe(measured.Scene.Y, .5);
        giant.FilledPx.ShouldBeInRange(giant.BurntPx + 2, 30, "only its middle is filled");
        giant.Spikes.Length.ShouldBe(4, "a spider's cross is four arms");
        giant.ReflectionPx.ShouldBe(38, 4);
        ShouldLeaveTheRest(measured.Scene, measured.Plate, giant, often: 2.7);
    }

    [Theory]
    [InlineData(400, false, 1, 23, .6)]
    [InlineData(260, true, 1, 23, 1.5)]
    [InlineData(236, false, 4, 4, 3)]
    public void OfAPhotoCutCloseAboutItTheGiantIsTakenOutToo(int size, bool spikes, double strength, int seed, double level)
    {
        // With no sky 400 px from the giant its far light was not read at all: the halo stayed, a reflection of its own making went,
        // and the giant was reported as taken out. On a small photo a direction beside a spike is half on it for as far as the photo
        // goes, and passed for a spike of its own. And of a brighter giant 7 noises too much were taken, by the first pass's choice of law.
        var scene = GiantStarScene.Draw(size, channels: 1, spikes, reflection: false, stars: size * size / 1500, nebula: 0, seed, strength: strength);

        var (plate, giants) = GiantStarRemoval.Apply(scene.PhotoImage, catalogue: null, progress: null, TestContext.Current.CancellationToken);

        var giant = giants.ShouldHaveSingleItem();
        output.WriteLine(giant.Describe());
        giant.ReflectionPx.ShouldBe(0);
        giant.Spikes.Length.ShouldBe(spikes ? 4 : 0);
        ShouldLeaveTheRest(scene, plate, giant, often: 2, level: level);
    }

    [Fact]
    public void TwoGiantsBesideEachOtherAreBothTakenOutAndNeitherIsTakenForTheOthersRays()
    {
        // The second is 150 px off: its glow lies in the first one's rings, where it would pass for a ray and, turned round, for a hole.
        var scene = GiantStarScene.Draw(size: 900, channels: 1, spikes: false, reflection: false, stars: 500, nebula: 0, seed: 31, beside: (-140, 55, .4, false));

        var (plate, giants) = GiantStarRemoval.Apply(scene.PhotoImage, catalogue: null, progress: null, TestContext.Current.CancellationToken);

        giants.Length.ShouldBe(2);
        foreach (var giant in giants)
        {
            output.WriteLine(giant.Describe());
            ShouldLeaveTheRest(scene, plate, giant, often: 1.5);
        }
        giants[0].X.ShouldBe(scene.X, .5);
        giants[1].X.ShouldBe(scene.X - 140, .5);
    }

    [Theory]
    [InlineData(30, 120, 0, 0, Traits = ["Category", "Heavy"])] // 30.9 s on CI
    [InlineData(LitGiantFixture.WidePx, LitGiantFixture.Light, 0, 0)]
    [InlineData(110, 60, 0, 0, Traits = ["Category", "Heavy"])] // 25 to 47 s on CI, by what runs beside it
    [InlineData(90, 40, .25, .03, Traits = ["Category", "Heavy"])] // 34.9 s on CI
    public void AGiantWithANebulaOfItsOwnIsTakenOutAndTheNebulaStays(double widePx, double light, double wisps, double lobes)
    {
        // As Merope has on every photo of the Pleiades: a glow round the star that no other star of the photo has, wisps in it, and the
        // star's own glow a few hundredths off from the others'.
        GiantStarScene scene;
        Image plate;
        ImmutableArray<RemovedGiant> giants;
        if ((widePx, light, wisps, lobes) is (LitGiantFixture.WidePx, LitGiantFixture.Light, 0, 0))
        {
            (scene, plate, giants) = (litGiant.Scene, litGiant.Plate, litGiant.Giants);
        }
        else
        {
            scene = LitGiantFixture.Draw(widePx, light, wisps, lobes);
            (plate, giants) = GiantStarRemoval.Apply(scene.PhotoImage, catalogue: null, progress: null, TestContext.Current.CancellationToken);
        }

        giants.Length.ShouldBe(5);
        giants[^1].HasNebula.ShouldBeTrue("the others say what is the telescope's, so they come first");
        foreach (var taken in giants)
        {
            output.WriteLine(taken.Describe());
        }
        var giant = giants.Where(static taken => taken.HasNebula).ShouldHaveSingleItem();
        giant.X.ShouldBe(scene.X, .5);
        giant.Y.ShouldBe(scene.Y, .5);
        // Nothing is seen of the nebula within 13 px of the star: how high it goes on there is a guess, a twelfth of it off at most, and
        // a wisp that runs through is known to a third of its height. So the filled middle alone is held to wider limits than the other
        // drawn scenes, which #2897 asked for all of it: the three round ones leave 2.3, 2.3 and 7 noises there.
        ShouldLeaveTheRest(scene, plate, giant, often: 2.7, filledLevel: 1.5 + (light / 12),
            filledSpread: Math.Sqrt((2.2 * 2.2) + (.03 * light * .03 * light) + (wisps * light * wisps * light / 9)));
    }

    [Fact]
    [Trait("Category", "Heavy")] // 30.4 s on CI
    public void WhatIsTakenApartDoesNotDependOnWhatARentedGridHeldBefore()
    {
        // The solve and the ground under its light work in ScratchMemory, which starts with whatever was there. The fixture's run
        // started so; this one starts with NaN in every block.
        float[] second;
        using (ScratchMemory.HoldStartsAsNaN())
        {
            var (plate, giants) = GiantStarRemoval.Apply(litGiant.Scene.PhotoImage, catalogue: null, progress: null, TestContext.Current.CancellationToken);
            giants.Count(static giant => giant.HasNebula).ShouldBe(1);
            second = plate.GetChannelSpan(0).ToArray();
        }

        litGiant.Giants.Count(static giant => giant.HasNebula).ShouldBe(1);
        var first = litGiant.Plate.GetChannelSpan(0);
        first.Length.ShouldBe(second.Length);
        var changed = 0;
        for (var i = 0; i < first.Length; i++)
        {
            changed += BitConverter.SingleToInt32Bits(first[i]) != BitConverter.SingleToInt32Bits(second[i]) ? 1 : 0;
        }
        changed.ShouldBe(0, $"of {second.Length} pixels, with every block full of NaN to begin with");
    }

    [Theory]
    [InlineData(LitGiantFixture.KnotTowards, LitGiantFixture.Seed)]
    [InlineData(.8, 54, Traits = ["Category", "Heavy"])] // 36.9 s on CI
    public void ABrightKnotOfTheNebulaStaysAsItIs(double towards, int seed)
    {
        var (scene, plate, giants) = (litGiant.Scene, litGiant.Plate, litGiant.Giants);
        if (seed != LitGiantFixture.Seed)
        {
            // And where the star is three times as bright, with lobes in its glow.
            scene = GiantStarScene.Draw(size: 1000, channels: 1, spikes: false, reflection: false, stars: 300, nebula: 0, seed: seed, strength: 3,
                lit: (LitGiantFixture.WidePx, LitGiantFixture.Light), others: GiantStarScene.FourOthers, lobes: .03, knot: LitGiantFixture.Knot(towards));
            (plate, giants) = GiantStarRemoval.Apply(scene.PhotoImage, catalogue: null, progress: null, TestContext.Current.CancellationToken);
        }
        var (dx, dy, wide, light) = LitGiantFixture.Knot(towards);

        giants.Where(static taken => taken.HasNebula).ShouldHaveSingleItem().X.ShouldBe(scene.X, .5);
        var (wrong, all, most) = (0.0, 0.0, 0.0);
        for (var y = (int)(scene.Y + dy) - 8; y <= scene.Y + dy + 9; y++)
        {
            for (var x = (int)(scene.X + dx) - 8; x <= scene.X + dx + 9; x++)
            {
                var knot = light * Math.Exp(-(Math.Pow(x - scene.X - dx, 2) + Math.Pow(y - scene.Y - dy, 2)) / (2 * wide * wide));
                var left = (plate[0, y, x] - scene.Truth[0][y, x]) / GiantStarScene.Noise;
                (wrong, all, most) = (wrong + (left * left), all + (knot * knot), Math.Max(most, left));
            }
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"the knot is off by {Math.Sqrt(wrong / all):0.00} of itself, at most {most:0} noises too bright where it is {light:0} high"));
        // Put back as the stars that fit it, it was off by four fifths of itself, and its middle was twice as bright as it is.
        Math.Sqrt(wrong / all).ShouldBeLessThan(.4);
        most.ShouldBeLessThan(.2 * light);
    }

    [Fact]
    public void AGiantWithANebulaOfItsOwnStaysWhereNoTwoOthersCanSayWhatIsTheTelescopes()
    {
        var scene = GiantStarScene.Draw(size: 1000, channels: 1, spikes: false, reflection: false, stars: 100, nebula: 0, seed: 53,
            lit: (60, 25), others: GiantStarScene.FourOthers);
        // Two of the others are no stars of the catalogue: they still show that the giant has a nebula, and one is left to be taken.
        var catalogue = new CatalogueScene(true, 2.0, [new FrameStar((float)scene.X, (float)scene.Y, 1.1f),
            new FrameStar((float)(scene.X + GiantStarScene.FourOthers[1].Dx), (float)(scene.Y + GiantStarScene.FourOthers[1].Dy), 1.6f)], [], []);

        var progress = new Steps();

        var (plate, giants) = GiantStarRemoval.Apply(scene.PhotoImage, catalogue, progress, TestContext.Current.CancellationToken);

        giants.ShouldHaveSingleItem().X.ShouldBe(scene.X + GiantStarScene.FourOthers[1].Dx, .5);
        progress.Reported.ShouldBe([.5f, 1f], "the one left standing is done with too");
        // But for the last of the light that the other one, 505 px off, throws there.
        foreach (var (dx, dy) in (ReadOnlySpan<(int, int)>)[(0, 0), (20, 0), (0, -60)])
        {
            var (x, y) = ((int)scene.X + dx, (int)scene.Y + dy);
            plate[0, y, x].ShouldBe(scene.Photo[0][y, x], .1f * GiantStarScene.Noise);
        }
    }

    [Fact]
    public void AStrongStarBesideAGiantThatIsLeftToTheRemoverKeepsItsLight()
    {
        // 165 px off, and not in the catalogue, as a far globular cluster is not, so it is not taken itself.
        var scene = GiantStarScene.Draw(size: 700, channels: 1, spikes: false, reflection: false, stars: 300, nebula: 0, seed: 37, beside: (160, 40, .5, true));
        var catalogue = new CatalogueScene(true, 2.0, [new FrameStar((float)scene.X, (float)scene.Y, 1.1f)], [], []);

        var (plate, giants) = GiantStarRemoval.Apply(scene.PhotoImage, catalogue, progress: null, TestContext.Current.CancellationToken);

        var giant = giants.ShouldHaveSingleItem();
        giant.X.ShouldBe(scene.X, .5);
        var (x, y) = (scene.X + 160, scene.Y + 40);
        ShouldLeaveTheRest(scene, plate, giant, often: 1.5, butNot: (x, y));
        // Its own light, where it stands and round it: a hundredth of it may go, never more.
        foreach (var (from, to) in ((double, double)[])[(0, 6), (10, 14), (20, 28)])
        {
            var left = LeftBetween(scene, plate, 0, x, y, from, to);
            var light = Middle(LeftBetween(new GiantStarScene { Size = scene.Size, X = x, Y = y, Photo = scene.Photo, Truth = [new float[scene.Size, scene.Size]], Stars = [] }, scene.TruthImage, 0, x, y, from, to)) - 500;
            output.WriteLine($"the star beside it, {from:0} to {to:0} px: {Middle(left):+0.00;-0.00} of its {light:0} noises gone or added");
            Math.Abs(Middle(left)).ShouldBeLessThan(Math.Max(1, .01 * light));
        }
    }

    [Fact]
    public void AReflectionCentredOnAVeryBrightStarLeavesNoDisc()
    {
        // As at Atlas and Alcyone on a deep photo of the Pleiades: 60 px out the star has 150 times the noise still, and no law of the
        // glow holds the edge of the disc 85 px out.
        const double light = 6;
        var scene = GiantStarScene.Draw(size: 900, channels: 1, spikes: false, reflection: false, stars: 300, nebula: 0, seed: 43, strength: 14, centred: (85, light));

        var (plate, giants) = GiantStarRemoval.Apply(scene.PhotoImage, catalogue: null, progress: null, TestContext.Current.CancellationToken);

        var giant = giants.ShouldHaveSingleItem();
        output.WriteLine(giant.Describe());
        var (inside, outside) = (Middle(LeftBetween(scene, plate, 0, giant.X, giant.Y, 45, 75)), Middle(LeftBetween(scene, plate, 0, giant.X, giant.Y, 95, 150)));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"left of the disc's {light} noises: {inside:+0.00;-0.00} inside it, {outside:+0.00;-0.00} outside"));
        (inside - outside).ShouldBe(0, light / 4);
    }

    // The darkest and the brightest place of a ring round the giant and the middle value of them all, each place the mean of 9 by 9 pixels
    // of the plate less the photo that never had the giant, in units of the sky's noise; none within `apart` px of `butNot`, nor beside a
    // small star, whose light may go with the giant's where it is too faint to be known for one.
    private static ((double Light, int X, int Y) Darkest, (double Light, int X, int Y) Brightest, double Middle) Places(GiantStarScene scene, Image plate,
        double from, double to, (double X, double Y) butNot, double apart)
    {
        const int half = 4, across = (2 * half) + 1;
        const double besideStar = 14;
        (double Light, int X, int Y) darkest = (double.PositiveInfinity, 0, 0), brightest = (double.NegativeInfinity, 0, 0);
        var all = new List<double>();
        for (var y = (int)(scene.Y - to); y <= scene.Y + to; y += 3)
        {
            for (var x = (int)(scene.X - to); x <= scene.X + to; x += 3)
            {
                var r = Math.Sqrt(Math.Pow(x - scene.X, 2) + Math.Pow(y - scene.Y, 2));
                if (r < from || r > to || Math.Sqrt(Math.Pow(x - butNot.X, 2) + Math.Pow(y - butNot.Y, 2)) < apart
                    || scene.Stars.Any(star => Math.Sqrt(Math.Pow(x - star.X, 2) + Math.Pow(y - star.Y, 2)) < besideStar))
                {
                    continue;
                }
                var sum = 0.0;
                for (var i = 0; i < across * across; i++)
                {
                    var (px, py) = (x - half + (i % across), y - half + (i / across));
                    sum += plate[0, py, px] - scene.Truth[0][py, px];
                }
                var mean = sum / (across * across) / GiantStarScene.Noise;
                all.Add(mean);
                if (mean < darkest.Light)
                {
                    darkest = (mean, x, y);
                }
                if (mean > brightest.Light)
                {
                    brightest = (mean, x, y);
                }
            }
        }
        return (darkest, brightest, GiantMath.Median(all));
    }

    [Theory]
    // Its rest was taken for a ray, and five dark spots stood round the giant as far out as the star.
    [InlineData(41)]
    // A small star stands half in its light, 17 px from it. The half that was seen was taken for the giant's light, an arc 1.7 noises high.
    [InlineData(43)]
    public void ABrightStarOfAPhotoThatDrawsItsStarsWideDigsNoHolesRoundAGiantBesideIt(int seed)
    {
        // As on a photo of the Pleiades: a star not burnt, 88 px off, whose light reaches 30 px from its middle, further than the small
        // stars' form is read.
        var scene = GiantStarScene.Draw(size: 700, channels: 1, spikes: false, reflection: false, stars: 160, nebula: 0, seed,
            starFwhm: 6.5, bright: (-8, -88, .55));

        var (plate, giants) = GiantStarRemoval.Apply(scene.PhotoImage, catalogue: null, progress: null, TestContext.Current.CancellationToken);

        var giant = giants.ShouldHaveSingleItem();
        output.WriteLine(giant.Describe());
        giant.X.ShouldBe(scene.X, .5);
        var (darkest, brightest, middle) = Places(scene, plate, giant.FilledPx + 12, 150, (scene.X - 8, scene.Y - 88), apart: 34);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"places round the giant: {darkest.Light:+0.00;-0.00} at {darkest.X}, {darkest.Y} to {brightest.Light:+0.00;-0.00} at {brightest.X}, {brightest.Y}, in the sky's noise, their middle value {middle:+0.00;-0.00}; the star is at {scene.X - 8:0}, {scene.Y - 88:0}"));
        // The giant's own light 100 px out is known to some tenths of a noise, all the way round alike. A hole or an arc is what differs from that.
        middle.ShouldBe(0, .5);
        (darkest.Light - middle).ShouldBeGreaterThan(-.9);
        (brightest.Light - middle).ShouldBeLessThan(.9);
    }

    // The rays read off a light that is known by direction and distance: 1 for the round glow, the rays on top of it. `seen` says where
    // the photo can be used (what is not is hidden by another star's glow), `glow` how strong the round glow is, in noises.
    private static (GiantWindow Window, float[] Rays, float[] Fine, double[] Lift) RaysOf(Func<double, double, double> relative, Func<double, double, bool> seen, Func<double, double> glow,
        Func<double, double, double>? believed = null)
    {
        const int side = 411;
        var window = new GiantWindow(side, 205.4, 204.8);
        var (plane, hidden, share) = (new float[side * side], new bool[side * side], new float[side * side]);
        for (var i = 0; i < plane.Length; i++)
        {
            var (direction, r) = (DirectionOf(window, i), (double)window.Distance[i]);
            (plane[i], hidden[i]) = ((float)relative(direction, r), !seen(direction, r));
            // Nothing is believed in a hidden place, and all of the rest is if not said otherwise.
            share[i] = hidden[i] ? 0 : (float)(believed?.Invoke(direction, r) ?? 1);
        }
        var reader = new GiantRays(window);
        var (rays, fine, lift, _) = reader.Read(reader.Unroll(plane), reader.Seen(hidden), reader.Seen(hidden), reader.Unroll(share), glow, noise: 1);
        return (window, rays, fine, lift);
    }

    private static double DirectionOf(GiantWindow window, int i) => Math.Atan2((i / window.Side) - window.Y, (i % window.Side) - window.X);

    [Fact]
    public void BesideANebulaTheRaysAndSpikesAreTakenAndTheWispsStay()
    {
        // As beside Merope: the star's own fine rays are 3 % of its light, and one spike is far higher. The nebula's wisps point at the star
        // as they do, but from 55 px out, and are 4 noises high where the light has gone down to 40. Behind another star's glow, on the
        // other side of the spike, nothing can be read.
        const double spikeAt = 1, hiddenAt = spikeAt + Math.PI, hiddenFromPx = 60;
        static double Glow(double r) => 5000 * Math.Pow(12 / Math.Max(r, 5), 3);
        static double Rays(double direction, double r) => .042 * Math.Cos(31 * direction) * Glow(r);
        static double Spike(double direction, double r) => 30 * Math.Pow(40 / r, 1.5) * Math.Exp(-Math.Pow(Math.IEEERemainder(direction - spikeAt, 2 * Math.PI) * r / 2, 2));
        static double Wisps(double direction, double r) => 4 * GiantFilters.Step(50, 65, r) * Math.Cos((14 * direction) + .7);
        static bool Hidden(double direction, double r) => r > hiddenFromPx && Math.Abs(Math.IEEERemainder(direction - hiddenAt, 2 * Math.PI)) < .3;
        const int side = 411;
        var window = new GiantWindow(side, 205.4, 204.8);
        var (plane, hidden) = (new float[side * side], new bool[side * side]);
        for (var i = 0; i < plane.Length; i++)
        {
            var (direction, r) = (DirectionOf(window, i), window.Distance[i]);
            hidden[i] = Hidden(direction, r);
            plane[i] = (float)(1 + ((Rays(direction, r) + Spike(direction, r) + Wisps(direction, r) + (hidden[i] ? 500 : 0)) / Glow(r)));
        }
        var reader = new GiantRays(window);
        var open = reader.Seen(hidden);

        var (own, share, wisps) = reader.ReadAmongWisps(reader.Unroll(plane), open, open, Glow, noise: 1, fromPx: 20);

        var (near, far, spikes, spikesLeft, behind) = (new List<double>(), new List<double>(), new List<double>(), new List<double>(), 0.0);
        for (var i = 0; i < plane.Length; i++)
        {
            var (direction, r) = (DirectionOf(window, i), window.Distance[i]);
            var (taken, rays, spike) = (own[i] * Glow(r), Rays(direction, r), Spike(direction, r));
            if (hidden[i])
            {
                behind = Math.Max(behind, Math.Abs(taken));
            }
            else if (r is > 24 and < 45)
            {
                if (Math.Abs(Math.IEEERemainder(direction - spikeAt, 2 * Math.PI)) > .3)
                {
                    near.Add(Math.Pow((taken - rays) / Glow(r), 2));
                }
            }
            else if (r is > 70 and < 110)
            {
                far.Add(Math.Pow(taken - rays - spike, 2));
                if (Math.Abs(Math.IEEERemainder(direction - spikeAt, 2 * Math.PI)) * r < .8)
                {
                    spikes.Add(spike);
                    spikesLeft.Add(Math.Abs(spike - taken));
                }
            }
        }
        var (offNear, offFar) = (Math.Sqrt(near.Average()), Math.Sqrt(far.Average()));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"rays {share:0.0%} of the light, wisps {wisps:0.0} noises; off by {offNear:0.0%} of the light near the star, by {offFar:0.00} noises where the wisps are; of a spike {spikes.Average():0.0} noises high {spikesLeft.Average():0.0} are left; behind the other star's glow at most {behind:0.0} are taken"));
        share.ShouldBeInRange(.015, .04);
        wisps.ShouldBeInRange(2, 3.6, "4 noises high is 2.8 on the average");
        offNear.ShouldBeLessThan(.01, "the rays near the star, 3 % of its light, are taken");
        offFar.ShouldBeLessThan(.65, "the wisps stay: with all that is as fine taken it is 2.6, and with every direction followed as a spike is .8");
        spikesLeft.Average().ShouldBeLessThan(.45 * spikes.Average(), "the spike goes, though the wisps cross it");
        behind.ShouldBeLessThan(3, "a ray goes on behind the other star's glow, and nothing of that star is one");
    }

    [Fact]
    public void ARingAllTheWayRoundIsTheStarsOwnAndAWispIsNot()
    {
        // As at Electra: rings of 5 thousandths of its light, a dozen pixels apart, that the photo's other giants do not have. A wisp of the
        // nebula as high as they are stands in one direction only.
        const int side = 411, readTo = 130;
        const double fromPx = 20;
        var window = new GiantWindow(side, 205.4, 204.8);
        static double Wave(double r) => .005 * Math.Cos(2 * Math.PI * r / 12);
        double[] Read(Func<double, bool> isThere)
        {
            var share = new float[side * side];
            for (var i = 0; i < share.Length; i++)
            {
                share[i] = (float)(1 + (isThere(DirectionOf(window, i)) ? Wave(window.Distance[i]) : 0));
            }
            return GiantStarMeasurement.OwnRings(share, GiantStarMeasurement.Eighths(window, Array.ConvertAll(share, static _ => true), fromPx, readTo));
        }
        // Against what is there, by the distance: 1 is all of it.
        double Off(double[] rings, double times)
        {
            var (off, all) = (0.0, 0.0);
            for (var k = 30; k < readTo - 10; k++)
            {
                (off, all) = (off + Math.Pow(rings[k] - (times * Wave(k + .5)), 2), all + Math.Pow(Wave(k + .5), 2));
            }
            return Math.Sqrt(off / all);
        }

        var (rings, wisp) = (Off(Read(static _ => true), 1), Off(Read(static direction => direction is > .05 and < .75), 0));

        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"of the rings {rings:0.000} are left, of the wisp {wisp:0.000} are taken"));
        rings.ShouldBeLessThan(.2);
        wisp.ShouldBeLessThan(.08, "an eighth of it, if the eighths were not held against each other");
    }

    [Fact]
    public void ARayGoesOnBehindAnotherStarsGlowAsAShareOfTheStarsLight()
    {
        // Next to its burnt middle a giant's light falls off steeply. A ray that was followed from there into another star's glow, fading as
        // slowly as a ray may, soon had as much light as all the giant: a dark streak on one of two photos of the Pleiades.
        const double rayAt = 1, hiddenFromPx = 25, share = .1;
        static double Glow(double r) => 5000 * Math.Pow(12 / Math.Max(r, 5), 6);
        const int side = 411;
        var window = new GiantWindow(side, 205.4, 204.8);
        var (plane, hidden) = (new float[side * side], new bool[side * side]);
        double OffTheRay(int i) => Math.Abs(Math.IEEERemainder(DirectionOf(window, i) - rayAt, 2 * Math.PI)) * window.Distance[i];
        for (var i = 0; i < plane.Length; i++)
        {
            hidden[i] = window.Distance[i] > hiddenFromPx && OffTheRay(i) < .5 * window.Distance[i];
            plane[i] = (float)(1 + (share * Math.Exp(-Math.Pow(OffTheRay(i) / 1.5, 2))) + (hidden[i] ? 500 / Glow(window.Distance[i]) : 0));
        }
        var reader = new GiantRays(window);
        var open = reader.Seen(hidden);

        var (own, _, _) = reader.ReadAmongWisps(reader.Unroll(plane), open, open, Glow, noise: 1, fromPx: 14);

        // The most that is taken there, as a share of the star's light.
        double Taken(double fromPx, double toPx) => Enumerable.Range(0, own.Length).Where(i => window.Distance[i] >= fromPx && window.Distance[i] < toPx && OffTheRay(i) < 3).Max(i => own[i]);
        var (before, atTheEdge, behind) = (Taken(22, 23), Taken(26, 27), Taken(38, 42));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"of a ray that is {share:0.0%} of the star's light {before:0.0%} are taken 22 px out, {atTheEdge:0.0%} just behind the edge and {behind:0.0%} from 38 px on"));
        before.ShouldBeGreaterThan(.4 * share, "one this narrow is read half as high as it is");
        (atTheEdge / before).ShouldBeInRange(.7, 1.4, "or there is a step at the edge");
        (behind / before).ShouldBeLessThan(2, "a ray's share grows a little on its way out");
    }

    [Fact]
    public void WhatHidesAPlaceIsNoRayThatGoesOnBehindIt()
    {
        // A bright knot of the nebula beside the giant. The place is hidden, and past its edge the knot goes on: 44 noises are seen there. The
        // giant has rays of 3 % of its light, but none towards the knot. As a share of that light 44 noises are little at the near edge and much at
        // the far one, and further in, where the giant is brighter, that share was a line 38 noises deep through the knot next to Merope.
        const double knotAt = .8, knotPx = 27, hiddenPx = 8, wide = 3.8, high = 400;
        static double Glow(double r) => 2300 * Math.Pow(17 / Math.Max(r, 5), 3.3);
        const int side = 411;
        var window = new GiantWindow(side, 205.4, 204.8);
        var (plane, hidden) = (new float[side * side], new bool[side * side]);
        double ToTheKnot(int i) => Math.Sqrt(Math.Pow((i % side) - window.X - (knotPx * Math.Cos(knotAt)), 2) + Math.Pow((i / side) - window.Y - (knotPx * Math.Sin(knotAt)), 2));
        for (var i = 0; i < plane.Length; i++)
        {
            var direction = DirectionOf(window, i);
            var ray = Math.Abs(Math.IEEERemainder(direction - knotAt, 2 * Math.PI)) < .6 ? 0 : .03 * Math.Cos(31 * direction);
            var knot = high * Math.Exp(-Math.Pow(ToTheKnot(i) / wide, 2) / 2);
            (plane[i], hidden[i]) = ((float)(1 + ray + (knot / Glow(window.Distance[i]))), ToTheKnot(i) < hiddenPx);
        }
        var reader = new GiantRays(window);

        var (own, share, _) = reader.ReadAmongWisps(reader.Unroll(plane), reader.Seen(hidden), reader.Seen(new bool[hidden.Length]), Glow, noise: 1, fromPx: 18);

        var taken = Enumerable.Range(0, own.Length).Where(i => hidden[i] && window.Distance[i] > 18.5).Select(i => own[i] * Glow(window.Distance[i])).ToArray();
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"rays {share:0.0%} of the light; in the hidden place between {taken.Min():0.0} and {taken.Max():0.0} noises are taken for one"));
        share.ShouldBeGreaterThan(.01, "or nothing would be taken anywhere");
        taken.Max().ShouldBeLessThan(10);
        taken.Min().ShouldBeGreaterThan(-10);
    }

    [Fact]
    public void ANarrowBrightThingBesideAGiantMakesNoRaysElsewhere()
    {
        // The giant's faint fine rays, and to one side something twenty times as bright as the glow.
        static double Ray(double direction) => .05 * Math.Cos(9 * direction);
        var (window, rays, fine, _) = RaysOf(static (direction, r) => 1 + Ray(direction) + (r is > 65 and < 105 && Math.Abs(direction - .4) < .2 ? 20 : 0),
            static (_, _) => true, static _ => 1000);

        var most = (Rays: 0.0, Fine: 0.0);
        for (var i = 0; i < rays.Length; i++)
        {
            // Within some 60 degrees of it the slow changes may still follow it.
            if (window.Distance[i] is > 65 and < 105 && Math.Abs(Math.IEEERemainder(DirectionOf(window, i) - .4, 2 * Math.PI)) > 1.1)
            {
                var ray = Ray(DirectionOf(window, i));
                most = (Math.Max(most.Rays, Math.Abs(rays[i] - ray)), Math.Max(most.Fine, Math.Abs(fine[i] - ray)));
            }
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"off the rays that are there: {most.Rays:0.000}, {most.Fine:0.000} of the round glow"));
        most.Rays.ShouldBeLessThan(.12);
        most.Fine.ShouldBeLessThan(.12);
    }

    [Fact]
    public void ARayTakesNoMoreLightFarOutThanItHasNearerTheStar()
    {
        // Two neighbours hide the photo on either side of a gap three degrees wide, 60 px out and further, and the little that is seen
        // in the gap 88 to 110 px out holds ten noises of their light.
        static double Glow(double r) => 500 * Math.Pow(12 / Math.Max(r, 5), 2.4);
        static double Ray(double direction) => .4 * Math.Exp(-Math.Pow((direction + 1.5) / .03, 2));
        static bool InTheGap(double direction, double r) => r is > 88 and < 110 && Math.Abs(direction - .4) < .026;
        var (window, rays, _, _) = RaysOf(static (direction, r) => 1 + Ray(direction) + (InTheGap(direction, r) ? 10 / Glow(r) : 0),
            static (direction, r) => InTheGap(direction, r) || !(r is > 60 and < 110 && Math.Abs(direction - .4) < .3), Glow);

        var (inTheGap, ofTheRay, count) = (0.0, 0.0, 0);
        for (var i = 0; i < rays.Length; i++)
        {
            var (direction, r) = (DirectionOf(window, i), window.Distance[i]);
            if (InTheGap(direction, r))
            {
                inTheGap = Math.Max(inTheGap, rays[i] * Glow(r));
            }
            if (r is > 60 and < 100 && Math.Abs(direction + 1.5) < .01)
            {
                (ofTheRay, count) = (ofTheRay + rays[i], count + 1);
            }
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"taken in the gap: {inTheGap:0.00} noises of 10; the giant's own ray: {ofTheRay / count:0.00} of its .4"));
        inTheGap.ShouldBeLessThan(.7);
        (ofTheRay / count).ShouldBeInRange(.3, .42, "a ray of the giant's own is still read");
    }

    // The middle value of what was read between two distances where `at` says so.
    private static double ReadAt(GiantWindow window, float[] rays, double from, double to, Func<double, bool> at)
    {
        var read = new List<double>();
        for (var i = 0; i < rays.Length; i++)
        {
            if (window.Distance[i] > from && window.Distance[i] < to && at(DirectionOf(window, i)))
            {
                read.Add(rays[i]);
            }
        }
        read.Sort();
        return Middle([.. read]);
    }

    [Fact]
    public void WhereAnotherStarHidesTheGiantsLightNoRayIsReadIntoIt()
    {
        // The giant's light holds a third more along one line than on average, and on that line another star's glow lies over it. The
        // place was given the ring's middle value, a third less than what is slow there, and so much of the glow stayed behind.
        static bool Hidden(double direction, double r) => r is > 70 and < 160 && Math.Abs(direction - .4) < .35;
        var (window, rays, fine, _) = RaysOf(static (direction, _) => 1 + (.3 * Math.Cos(2 * (direction - .4))), static (direction, r) => !Hidden(direction, r), static _ => 1000);

        var (whole, own) = (ReadAt(window, rays, 97, 118, static direction => Math.Abs(direction - .4) < .2), ReadAt(window, fine, 97, 118, static direction => Math.Abs(direction - .4) < .2));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"read where nothing is seen: {whole:+0.000;-0.000}, {own:+0.000;-0.000} of the round glow"));
        whole.ShouldBe(0, .04);
        own.ShouldBe(0, .04);
    }

    [Fact]
    public void TheLightRoundAnotherStarsPlaceIsNoRayOfTheGiants()
    {
        // Another star 60 px from the giant. Where the place it hides ends, 32 px from it, a twentieth of the giant's glow is its light still, and less
        // further on. Read as a ray that goes on into the place, it was taken off there too, and left a dark rim just inside.
        const double far = 60, reach = 32;
        static double Off(double direction, double r) => Math.Sqrt(Math.Pow((r * Math.Cos(direction - .4)) - far, 2) + Math.Pow(r * Math.Sin(direction - .4), 2));
        static double Left(double direction, double r) => Math.Exp((reach - Off(direction, r)) / 8);
        var (window, rays, fine, _) = RaysOf(static (direction, r) => 1 + (.05 * Left(direction, r)), static (direction, r) => Off(direction, r) > reach, static _ => 100,
            static (direction, r) => OtherStars.Believed((float)Left(direction, r)));

        var (most, count) = (0.0, 0);
        for (var i = 0; i < rays.Length; i++)
        {
            var (direction, r) = (DirectionOf(window, i), window.Distance[i]);
            if (r < far && Math.Abs(direction - .4) < .35 && Off(direction, r) is > reach - 4 and < reach - 1)
            {
                (most, count) = (Math.Max(most, Math.Max(rays[i], fine[i])), count + 1);
            }
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"just inside the place, on {count} pixels: at most {most:0.000} of the glow read as a ray"));
        count.ShouldBeGreaterThan(50);
        most.ShouldBeLessThan(.032);
    }

    // The form read off 81 stars 40 px apart, their middles a little beside the pixels'. `star` is a star's light in noises, by the
    // place about its middle.
    private static (StarForm? Form, int Used) FormOf(Func<double, double, double> star)
    {
        const int size = 360, apart = 40;
        static double About(int at) => (at % apart) - (apart / 2) - (.3 * ((at / apart % 3) - 1));
        var rng = new Random(5);
        var (plane, distance) = (new float[size * size], new float[size * size]);
        Array.Fill(distance, 1000);
        for (var i = 0; i < plane.Length; i++)
        {
            plane[i] = (float)(star(About(i % size), About(i / size)) + StarInjection.Gaussian(rng));
        }
        var form = StarForm.Measure([plane], size, size, [1], new bool[plane.Length], [10000], distance, out var used);
        return (form, used);
    }

    [Fact]
    public void AStarsFormIsNowhereUnderNothing()
    {
        // The ground under a star is read 8.5 to 11 px from it. Where the lens draws a wing on one side it reaches that far, and the
        // other side came out .6 % of the star under nothing: beside a star thousands of times the noise high, a dark arc.
        var (form, used) = FormOf(static (dx, dy) =>
        {
            var r = Math.Sqrt((dx * dx) + (dy * dy));
            return 300 * (Math.Exp(-r * r / 3) + (dx > 0 && r is > 4 and < 13 ? .01 : 0));
        });

        used.ShouldBeGreaterThan(60);
        form.ShouldNotBeNull();
        Span<double> height = stackalloc double[1];
        var least = 0.0;
        for (var i = 0; i < 97 * 97; i++)
        {
            form.At(((i % 97) / 4.0) - 12, ((i / 97) / 4.0) - 12, height);
            least = Math.Min(least, height[0]);
        }
        least.ShouldBe(0);
        form.At(7, 0, height);
        height[0].ShouldBeInRange(.002, .012, "the wing is still there");
    }

    [Fact]
    public void AGrainOnTheRidgeOfAWispIsNoStarAndAStarThereIsOne()
    {
        // Beside Merope some 240 grains of noise on the ridges of the nebula's wisps passed for small stars. What a star is fitted with there is
        // the ridge's own height, and right round it the ridge is as high. The wisps here are 10 noises high and 40 px apart, and two stars
        // of 5 noises were fitted on their ridges: the first is one, and at the second there is only the ridge.
        const double fitted = 5;
        var (form, _) = FormOf(static (dx, dy) => 300 * Math.Exp(-((dx * dx) + (dy * dy)) / 5));
        form.ShouldNotBeNull();
        var window = new GiantWindow(411, 205.4, 204.8);
        var count = window.Distance.Length;
        NearStar[] stars = [new(245, 120, NearStar.PlainFitPx, [fitted]), new(285, 300, NearStar.PlainFitPx, [fitted])];
        var (rest, noise) = (new float[count], new float[count]);
        Span<double> height = stackalloc double[1];
        for (var i = 0; i < count; i++)
        {
            var (x, y) = (i % window.Side, i / window.Side);
            form.At(x - stars[1].X, y - stars[1].Y, height);
            (rest[i], noise[i]) = ((float)((5 * (1 + Math.Cos(2 * Math.PI * (x - 205) / 40.0))) - (fitted * height[0])), 1);
        }

        bool[] Sure(bool amongWisps) => new NearStarCheck(form, window, [1], burnt: new bool[count], amongWisps: amongWisps)
            .Judge(stars, [rest], giant: [new float[count]], noise: [noise]).Sure;

        Sure(amongWisps: true).ShouldBe([true, false]);
        Sure(amongWisps: false).ShouldBe([true, true], "beside a star that has no nebula nothing is asked");
    }

    [Fact]
    public void StarsDrawnWideShowTheirFormToo()
    {
        // 7 px across, as on the photo of the Pleiades of 2022-01-05. Such a star still has .4 of its light 4 px from its middle, and
        // that was taken for a second star: not one of 165 was thought to stand alone, and the small ones beside a giant stayed.
        var (form, used) = FormOf(static (dx, dy) => 300 * Math.Exp(-((dx * dx) + (dy * dy)) / 18));

        used.ShouldBeGreaterThan(60);
        form.ShouldNotBeNull();
        Span<double> height = stackalloc double[1];
        form.At(0, 4, height);
        height[0].ShouldBe(Math.Exp(-16.0 / 18), .03);
    }

    [Fact]
    public void AShadowInTheGiantsLightIsItsOwnAndANebulaBesideItIsNot()
    {
        // Something in the telescope's way takes .4 of the light over some 40 degrees; on the other side a nebula adds as much.
        var (window, rays, _, _) = RaysOf(static (direction, _) => 1 - Broad(direction, -2) + Broad(direction, 1), static (_, _) => true, static _ => 1000);

        var (shadow, nebula) = (ReadAt(window, rays, 97, 118, static direction => Math.Abs(direction + 2) < .1), ReadAt(window, rays, 97, 118, static direction => Math.Abs(direction - 1) < .1));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"in the shadow: {shadow:+0.000;-0.000} of -.4; at the nebula: {nebula:+0.000;-0.000} of .4"));
        shadow.ShouldBe(-.4, .06, "all of the round glow taken off would leave a dark place");
        nebula.ShouldBeLessThan(.1, "a nebula's light stays on the plate");
    }

    [Fact]
    public void RoundAWeakGiantANebulasLanesAreNoRays()
    {
        // A star in the eta Carinae nebula: its glow is down to ten noises 16 px out and to one 30 px out. The nebula's lanes further out
        // were taken for the star's rays, as Antares has them there, and a flat grey disc 70 px wide each way was left.
        static double Weak(double r) => 10 * Math.Pow(16 / Math.Max(r, 5), 3.7);
        static double Lanes(double direction) => (6 * Math.Cos(3 * direction)) + (4 * Math.Cos(9 * direction));
        var (window, rays, _, _) = RaysOf(static (direction, r) => 1 + (Lanes(direction) / Weak(r)), static (_, _) => true, Weak);

        var most = 0.0;
        for (var i = 0; i < rays.Length; i++)
        {
            if (window.Distance[i] is > 40 and < 70)
            {
                most = Math.Max(most, rays[i] * Weak(window.Distance[i]));
            }
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"taken of the brightest lane, 40 to 70 px out: {most:0.00} noises of 10"));
        // The lanes reach in to the star here. What one holds where the glow is strong passes for a ray that falls off from there on, and at
        // 40 px that is a quarter of it. By a strong giant's distances it was all of it.
        most.ShouldBeLessThan(3);
    }

    // .4 more light over some 40 degrees about one direction.
    private static double Broad(double direction, double at) => .4 * Math.Exp(-Math.Pow(Math.IEEERemainder(direction - at, 2 * Math.PI) / .45, 2));

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    public void TheGroundIsNotRaisedByARingAsUnevenUpAsDown(int up, int down)
    {
        const double glow = 1000;
        var (_, _, _, lift) = RaysOf((direction, _) => 1 + (up * Broad(direction, 1)) - (down * Broad(direction, -2)), static (_, _) => true, static _ => glow);

        // Filling the low side alone makes the ring's middle brighter by the high side's share of it. A shadow alone or a nebula alone
        // has nothing across from it to make up for.
        var share = .4 * .45 * Math.Sqrt(Math.PI) / (2 * Math.PI);
        var tooBright = GiantRays.LiftAt(lift, 107) / glow;
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"up {up}, down {down}: too bright by {tooBright:0.0000} of the glow; the high side adds {up * share:0.0000}"));
        tooBright.ShouldBe(up * down * share, .15 * share);
    }

    [Fact]
    public void BehindAnotherStarsGlowThePlateHoldsWhatThePhotoHasThere()
    {
        // Near the giant six noises too much were taken, and the ground drawn through that, 37 to 81 px out, rises with the distance.
        // 126 px out, where it was never read, it is some 15 noises over the photo: a bright disc stood round every star left to the
        // remover there, for its place was held to that ground.
        const float noise = 1e-4f, sky = .05f;
        var window = new GiantWindow(411, 205.4, 204.8);
        var count = window.Distance.Length;
        var (rest, giant, scatter, hidden) = (new float[count], new float[count], new float[count], new bool[count]);
        for (var i = 0; i < count; i++)
        {
            var (dx, dy) = ((i % window.Side) - window.X + 125, (i / window.Side) - window.Y + 18);
            hidden[i] = Math.Sqrt((dx * dx) + (dy * dy)) < 47;
            rest[i] = sky - (float)(6 * noise * (1 - GiantFilters.Step(55, 75, window.Distance[i])));
            giant[i] = (float)(noise * 5200 * Math.Pow(12 / Math.Max(window.Distance[i], 5), 2.4));
            scatter[i] = noise;
        }
        var finish = new GiantFinish(window, [noise], fillPx: 36, hidden, burnt: new bool[count], [giant], [scatter], believed: Array.ConvertAll(hidden, static hides => hides ? 0f : 1));

        var plate = finish.Plate([rest], [rest], stars: null, fit: null, check: null, grain: [new float[count]], top: [1])[0];

        var most = 0.0;
        for (var i = 0; i < count; i++)
        {
            most = hidden[i] ? Math.Max(most, Math.Abs(plate[i] - rest[i]) / noise) : most;
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"behind the other star's glow the plate is at most {most:0.00} noises off the photo less the giant"));
        most.ShouldBeLessThan(.5);
    }

    // The finish beside a giant that stands in the middle of a nebula 120 noises high and 30 px wide, which is known. The photo less the
    // giant is that nebula and, so many noises more, what a place adds to it. Both and the plate, in noises. The giant's light is this
    // many noises 12 px out, and believed by this share; where that is 0 another star's glow hides it. A small star of that form may stand so far from it, so
    // many noises high. Some pixels may be left out of the reading, as a small star's are.
    private static (GiantWindow Window, float[] Nebula, float[] Photo, float[] Plate) FinishOverAKnownNebula(Func<double, double, double> more, Func<double, double, double> believed,
        double strength = 5200, (StarForm Form, double Dx, double Dy, double Light)? small = null, Func<double, double, bool>? masked = null)
    {
        const float noise = 1e-4f;
        const double sky = 500;
        var window = new GiantWindow(411, 205.4, 204.8);
        var count = window.Distance.Length;
        var (nebula, photo, giant, scatter, share) = (new float[count], new float[count], new float[count], new float[count], new float[count]);
        for (var i = 0; i < count; i++)
        {
            var (dx, dy, r) = ((i % window.Side) - window.X, (i / window.Side) - window.Y, window.Distance[i]);
            nebula[i] = (float)(noise * (sky + (120 * Math.Exp(-r * r / (2 * 30 * 30)))));
            photo[i] = (float)(nebula[i] + (noise * more(dx, dy)));
            giant[i] = (float)(noise * strength * Math.Pow(12 / Math.Max(r, 5), 2.4));
            (scatter[i], share[i]) = (noise, (float)believed(dx, dy));
        }
        var hidden = new bool[count];
        for (var i = 0; i < count; i++)
        {
            hidden[i] = share[i] <= 0 || masked?.Invoke((i % window.Side) - window.X, (i / window.Side) - window.Y) == true;
        }
        var finish = new GiantFinish(window, [noise], fillPx: 16, hidden, burnt: new bool[count], [giant], [scatter], share, ground: new GiantFinish.Ground([nebula], 13));
        var rest = photo.AsSpan().ToArray();
        var (stars, fit, check) = (default(NearStar[]), default(NearStarFit), default(NearStarCheck));
        if (small is { } star)
        {
            stars = [new(window.X + star.Dx, window.Y + star.Dy, NearStar.PlainFitPx, [noise * star.Light])];
            (fit, check) = (new NearStarFit(star.Form, window.Side, TestContext.Current.CancellationToken), new NearStarCheck(star.Form, window, [noise], burnt: new bool[count], amongWisps: true));
            var drawn = fit.Draw(stars)[0];
            for (var i = 0; i < count; i++)
            {
                photo[i] += drawn[i];
            }
        }
        var plate = finish.Plate([photo], [rest], stars, fit, check, grain: [new float[count]], top: [1])[0];
        float[] InNoises(float[] plane) => Array.ConvertAll(plane, static v => v / noise);
        return (window, InNoises(nebula), InNoises(photo), InNoises(plate));
    }

    [Fact]
    public void AKnownNebulaIsNotLoweredBesideTheGiant()
    {
        // Smoothed over 9 px along with the photo, its slope came out up to 5 noises too low just past the filled middle.
        var (window, nebula, _, plate) = FinishOverAKnownNebula(static (_, _) => 0, static (_, _) => 1);

        var most = Enumerable.Range(0, plate.Length).Where(i => window.Distance[i] < 120).Max(i => (double)Math.Abs(plate[i] - nebula[i]));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"at most {most:0.00} noises off the nebula"));
        most.ShouldBeLessThan(.3);
    }

    [Theory]
    [InlineData(600)]
    [InlineData(1200)]
    public void ASmallStarStaysWhereThePhotoSurelyShowsItThoughTheCheckDoubtsIt(double light)
    {
        // The bright knot next to Merope is fitted by three small stars, and is none. On one night the check doubted two of them and on the next
        // none. Towards the giant's burnt middle the photo is believed less and less, so without those two the knot ended in an arc round
        // Merope. This one stands in 2,100 noises of the giant's light: 600 are less than the check asks of a star there, 1,200 are more.
        var (form, _) = FormOf(static (dx, dy) => 300 * Math.Exp(-((dx * dx) + (dy * dy)) / 5));
        const double dx = -16.5, dy = 5.8;
        var (window, _, photo, plate) = FinishOverAKnownNebula(static (_, _) => 0, static (_, _) => 1, small: (form.ShouldNotBeNull(), dx, dy, light));

        var most = Enumerable.Range(0, plate.Length).Where(i => window.Distance[i] < 40).Max(i => (double)Math.Abs(plate[i] - photo[i]));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"of {light:0} noises at most {most:0.0} are gone or added"));
        most.ShouldBeLessThan(.02 * light);
    }

    [Theory]
    [InlineData(5, 30)]
    [InlineData(10, 30)]
    [InlineData(10, 40)]
    [InlineData(-10, 40)]
    public void AMaskWithNothingInItComesOutLikeWhatIsRoundIt(double more, double atPx)
    {
        // Beside the giant the nebula is believed over the photo's own wide light, so many noises more here. The pixels of a small star are left
        // out of the reading, and once kept all of it: a disc as wide as the mask stood on the plate, up to 8 noises high.
        const double maskPx = 5;
        var (window, nebula, _, plate) = FinishOverAKnownNebula((_, _) => more, static (_, _) => 1, masked: (dx, dy) => Math.Pow(dx - atPx, 2) + (dy * dy) <= maskPx * maskPx);

        double Over(double fromPx, double toPx) => Enumerable.Range(0, plate.Length)
            .Where(i => Math.Sqrt(Math.Pow((i % window.Side) - window.X - atPx, 2) + Math.Pow((i / window.Side) - window.Y, 2)) is var r && r >= fromPx && r < toPx)
            .Average(i => (double)(plate[i] - nebula[i]));
        var (inside, round) = (Over(0, maskPx), Over(maskPx + 2, maskPx + 5));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"over the nebula in the mask {inside:+0.0;-0.0} noises, round it {round:+0.0;-0.0}"));
        inside.ShouldBe(round, .8);
    }

    [Fact]
    public void WhereAnotherStarsGlowBeginsBesideAKnownNebulaThereIsNoEdge()
    {
        // Beside the giant the nebula is believed over the photo's own wide light, 10 noises more here, and wisps this strong are held to what the sky
        // shows. Behind the border the photo stays as it is, and a dark step stood there beside Maia. Towards it the giant's light is believed less.
        const double borderPx = 40, overPx = 14;
        var (window, _, photo, plate) = FinishOverAKnownNebula(static (dx, _) => 10 + (10 * Math.Cos(2 * Math.PI * dx / 23)), static (_, dy) => 1 - GiantFilters.Step(borderPx - overPx, borderPx, dy));

        double Taken(int x, int beforePx)
        {
            var at = (((int)(window.Y + borderPx) - beforePx) * window.Side) + x;
            return photo[at] - plate[at];
        }
        var (taken, steps) = (new List<double>(), new List<double>());
        for (var x = 150; x < 260; x++)
        {
            taken.Add(Math.Abs(Taken(x, (int)overPx + 2)));
            steps.AddRange(Enumerable.Range(-3, 20).Select(before => Math.Abs(Taken(x, before) - Taken(x, before + 1))));
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"before that up to {taken.Max():0.00} noises are taken off or added; from one row to the next at most {steps.Max():0.00} change"));
        taken.Max().ShouldBeGreaterThan(4, "or there is nothing to make a step of");
        steps.Max().ShouldBeLessThan(1.5);
    }

    [Fact]
    public void WhatIsWrongNextToTheFillDarkensNothingFurtherOut()
    {
        // On one side the light of a giant no stronger than this was taken 40 noises too high in the last pixels before its burnt middle, a
        // tenth of it. Averaged with the others those pixels put a dark crescent into the plate further out, where the light is so weak that
        // the photo is believed (a star of the Pleiades, on one of two nights).
        var (window, nebula, _, plate) = FinishOverAKnownNebula(static (dx, dy) => dx > 0 && (dx * dx) + (dy * dy) < 17.5 * 17.5 ? -40 : 0, static (_, _) => 1, strength: 420);

        var most = Enumerable.Range(0, plate.Length).Where(i => window.Distance[i] is > 20 and < 120).Max(i => (double)Math.Abs(plate[i] - nebula[i]));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"at most {most:0.00} noises off the nebula from 20 px out"));
        most.ShouldBeLessThan(1.5);
    }

    [Fact]
    public void ASmallStarInAnotherStarsGlowIsNotCutOffWhereTheFillEnds()
    {
        // 27 px from the giant, where another star's glow lies over the photo. Everything there up to 24 px was the fill, and the star had
        // its nearer side cut off with a straight edge (the Pleiades again).
        const double at = 27, high = 40;
        var (window, _, photo, plate) = FinishOverAKnownNebula(static (dx, dy) => high * Math.Exp(-((dx * dx) + Math.Pow(dy + at, 2)) / 12), static (_, dy) => dy < -20 ? 0 : 1, strength: 420);

        var most = 0.0;
        for (var i = 0; i < plate.Length; i++)
        {
            var (dx, dy) = ((i % window.Side) - window.X, (i / window.Side) - window.Y);
            most = dy < -21.5 && Math.Abs(dx) < 8 && window.Distance[i] < 40 ? Math.Max(most, Math.Abs(plate[i] - photo[i])) : most;
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"the small star is at most {most:0.00} of its {high} noises off the photo's"));
        most.ShouldBeLessThan(2);
    }

    [Fact]
    public void ASmallStarBesideTheGiantKeepsItsLight()
    {
        var giant = measured.Giants.ShouldHaveSingleItem();
        var scene = measured.Scene;
        var kept = new List<double>();
        foreach (var (x, y, peak) in scene.Stars)
        {
            var r = Math.Sqrt(((x - scene.X) * (x - scene.X)) + ((y - scene.Y) * (y - scene.Y)));
            if (peak < 40 || r < giant.FilledPx + 6 || r > 150 || x < 5 || y < 5 || x > scene.Size - 6 || y > scene.Size - 6)
            {
                continue;
            }
            // Its light in a small aperture, in the plate and in the photo that never had the giant, both over their own sky.
            double plate = 0, truth = 0;
            for (var py = (int)Math.Round(y) - 3; py <= (int)Math.Round(y) + 3; py++)
            {
                for (var px = (int)Math.Round(x) - 3; px <= (int)Math.Round(x) + 3; px++)
                {
                    plate += measured.Plate[1, py, px] - .05;
                    truth += scene.Truth[1][py, px] - .05;
                }
            }
            kept.Add(plate / truth);
        }
        output.WriteLine($"{kept.Count} stars: {string.Join(" ", kept.Select(static k => k.ToString("0.00", CultureInfo.InvariantCulture)))}");
        kept.Count.ShouldBeGreaterThan(5);
        kept.ShouldAllBe(static share => share > .85 && share < 1.15);
    }

    [Theory]
    [InlineData(1700, false)]
    [InlineData(20000, true)]
    public void OnlyAStrongStarShinesOnPastItsForm(double top, bool wing)
    {
        // Light that is no star's lies round a star near a giant in the Running Chicken nebula, 8 noises of it out to 16 px. Taken for the
        // star's it was more at every pass, and a faint arc stayed there. A star that shines on past its form has no more than two
        // thousandths of its light there.
        const int size = 101;
        var (form, _) = FormOf(static (dx, dy) => 300 * Math.Exp(-((dx * dx) + (dy * dy)) / 3));
        var rng = new Random(8);
        var (light, noise, usable) = (new float[size * size], new float[size * size], new bool[size * size]);
        for (var i = 0; i < light.Length; i++)
        {
            var (dx, dy) = ((i % size) - 50.2, (i / size) - 49.7);
            var r = Math.Sqrt((dx * dx) + (dy * dy));
            light[i] = (float)((top * Math.Exp(-r * r / 3)) + (8 / (1 + Math.Exp(r - 16))) + StarInjection.Gaussian(rng));
            (noise[i], usable[i]) = (1, true);
        }

        var stars = new NearStarFit(form.ShouldNotBeNull(), size, TestContext.Current.CancellationToken)
            .Search([light], [noise], usable, known: null, burnt: new bool[size * size], rounds: 2, threshold: 5);

        var star = stars.MaxBy(static found => found.Light[0]).ShouldNotBeNull();
        star.Light[0].ShouldBe(top, .15 * top);
        (star.Wing.Length > 0).ShouldBe(wing);
    }

    [Theory]
    [InlineData(43)]
    [InlineData(45)]
    public void ABurntStarBesideAGiantStaysAsItIs(int seed)
    {
        // As 24 Tauri, 41 px from Alcyone, and one in Orion's sword: a star tens of thousands of noises high shines on where the stars its
        // form is read off have long sunk into the noise. That light was cut into false small stars, and single pixels were lifted up to
        // a fit that is not that exact, so the remover left a ring of coloured dots of it. This one stands in 200 noises of the giant's
        // light, whose rays cannot be seen under it: a tenth of that is what it may gain or lose. Closer in its flank is thousands of
        // noises high, and known to some 4 % of that.
        const double dx = 33, dy = -18, mostOff = 15, mostUneven = 30;
        var scene = GiantStarScene.Draw(size: 700, channels: 1, spikes: false, reflection: false, stars: 300, nebula: 0, seed, starFwhm: 3.5,
            bright: (dx, dy, 9.4), strength: 6);

        var (plate, giants) = GiantStarRemoval.Apply(scene.PhotoImage, catalogue: null, progress: null, TestContext.Current.CancellationToken);

        giants.ShouldHaveSingleItem().X.ShouldBe(scene.X, .5);
        var wrong = new List<string>();
        foreach (var (from, to) in ((double, double)[])[(5.5, 7), (7, 8.5), (8.5, 10), (10, 12)])
        {
            var left = LeftBetween(scene, plate, 0, scene.X + dx, scene.Y + dy, from, to);
            var says = string.Create(CultureInfo.InvariantCulture, $"{from:0.0} to {to:0.0} px from it: {Middle(left):+0.0;-0.0} noises, uneven by {Spread(left):0.0}");
            output.WriteLine(says);
            if (Math.Abs(Middle(left)) > mostOff || Spread(left) > mostUneven)
            {
                wrong.Add(says);
            }
        }
        wrong.ShouldBeEmpty();
    }

    [Fact]
    public void ThePlateIsNeverBrighterThanThePhoto()
    {
        // So the stars, the photo less the plate, are never negative.
        var over = 0;
        var most = 0.0;
        for (var c = 0; c < 3; c++)
        {
            for (var y = 0; y < measured.Scene.Size; y++)
            {
                for (var x = 0; x < measured.Scene.Size; x++)
                {
                    var more = (measured.Plate[c, y, x] - measured.Photo[c, y, x]) / GiantStarScene.Noise;
                    if (more > 0)
                    {
                        (over, most) = (over + 1, Math.Max(most, more));
                    }
                }
            }
        }
        output.WriteLine($"{over} pixels over the photo, by at most {most:0.000} of the noise");
        over.ShouldBe(0);
    }

    [Fact]
    public void APixelWithoutDataInOneColourStaysWithoutInThatOne()
    {
        for (var x = 0; x < measured.Scene.Size; x++)
        {
            BitConverter.SingleToInt32Bits(measured.Plate[1, 0, x]).ShouldBe(0, "an exact zero stays one: a tiny number in its place moves the black point a remover stretches that colour with");
            measured.Plate[2, measured.Scene.Size - 1, x].ShouldBe(float.NaN);
            measured.Plate[0, 0, x].ShouldNotBe(0, "the other colours have data there");
        }
    }

    [Fact]
    public void ThePhotoItselfIsNotTouched()
    {
        for (var c = 0; c < 3; c++)
        {
            for (var y = 0; y < measured.Scene.Size; y += 7)
            {
                for (var x = 0; x < measured.Scene.Size; x += 7)
                {
                    measured.Photo[c, y, x].ShouldBe(measured.Scene.Photo[c][y, x]);
                }
            }
        }
        measured.Plate.ShouldNotBeSameAs(measured.Photo);
        measured.Plate.ImageMeta.ShouldBe(measured.Photo.ImageMeta);
    }

    [Fact]
    public void AMonoPhotoIsMeasuredAsAColourOneAndPixelsWithoutDataStayAsTheyWere()
    {
        var scene = GiantStarScene.Draw(size: 700, channels: 1, spikes: false, reflection: false, stars: 420, nebula: 0, seed: 23);
        // An empty row and an empty corner, as a stack's border leaves them: one marked by zeros, one by no number.
        for (var x = 0; x < scene.Size; x++)
        {
            scene.Photo[0][0, x] = 0;
        }
        for (var y = scene.Size - 30; y < scene.Size; y++)
        {
            for (var x = scene.Size - 40; x < scene.Size; x++)
            {
                scene.Photo[0][y, x] = float.NaN;
            }
        }

        var (plate, giants) = GiantStarRemoval.Apply(scene.PhotoImage, catalogue: null, progress: null, TestContext.Current.CancellationToken);

        var giant = giants.ShouldHaveSingleItem();
        output.WriteLine(giant.Describe());
        giant.Spikes.ShouldBeEmpty();
        for (var x = 0; x < scene.Size; x++)
        {
            BitConverter.SingleToInt32Bits(plate[0, 0, x]).ShouldBe(0, "an empty pixel stays an exact zero: a tiny number in its place moves the black point a remover stretches with");
        }
        plate[0, scene.Size - 1, scene.Size - 1].ShouldBe(float.NaN);
        plate[0, scene.Size - 30, scene.Size - 40].ShouldBe(float.NaN);
        for (var x = 0; x < scene.Size; x++)
        {
            (scene.Truth[0][0, x], scene.Truth[0][scene.Size - 1, x]) = (plate[0, 0, x], plate[0, scene.Size - 1, x]);
        }
        ShouldLeaveTheRest(scene, plate, giant);
    }

    [Fact]
    public void APhotoWithoutAGiantIsHandedBackAsItIs()
    {
        var truth = measured.Scene.TruthImage;

        var (plate, giants) = GiantStarRemoval.Apply(truth, catalogue: null, progress: null, TestContext.Current.CancellationToken);

        plate.ShouldBeSameAs(truth);
        giants.ShouldBeEmpty();
    }

    [Fact]
    public void ACancelledRunEnds()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Should.Throw<OperationCanceledException>(() => GiantStarRemoval.Apply(measured.Photo, catalogue: null, progress: null, cancelled.Token));
    }

    // What the finder takes of the photo with a catalogue that lists one star `away` px from the giant; `solved` for a photo whose
    // place on the sky is known.
    private int Taken(double away, float magnitude, bool solved = true)
    {
        var scene = measured.Scene;
        var catalogue = new CatalogueScene(solved, 2.0, [new FrameStar((float)(scene.X + away), (float)scene.Y, magnitude)], [], []);
        var planes = Enumerable.Range(0, 3).Select(c => measured.Photo.GetChannelSpan(c).ToArray()).ToArray();
        return GiantStarFinder.Giants(GiantStarFinder.BrightStars(planes, scene.Size, scene.Size), GiantStarFinder.StarHalfPx(planes, scene.Size, scene.Size), catalogue).Count;
    }

    [Fact]
    public void OnASolvedPhotoAGiantIsAStarOfTheCatalogue()
    {
        // A globular cluster far off, a comet or a planet has the shape, and no entry.
        Taken(away: 2, magnitude: 4).ShouldBe(1);
        Taken(away: 20, magnitude: 9).ShouldBe(0, "a faint star beside it is not it");
        // The catalogue's places are the year 2000's, and Alpha Centauri has moved 100 arcsec since: 50 px here.
        Taken(away: 50, magnitude: 0).ShouldBe(1);
        Taken(away: 70, magnitude: 0).ShouldBe(0);
        Taken(away: 70, magnitude: 0, solved: false).ShouldBe(1, "with no plate solution the shape decides");
    }

    // Whether the finder takes the star in the middle of a drawn photo for a giant: `light` over the ground at a distance across
    // and down from that star, in units of the noise. `fromLeft` is how far from the photo's left edge the star stands; the photo
    // has no data left of `dataFrom`.
    private static int TakenOf(Func<double, double, double, double> light, double? fromLeft = null, int dataFrom = 0, int size = 500)
        => FoundOf(light, fromLeft, dataFrom, size).Plain;

    // The same, whether it is a giant like the others or one with a nebula of its own.
    private static (int Plain, int WithNebula) FoundOf(Func<double, double, double, double> light, double? fromLeft = null, int dataFrom = 0, int size = 500)
    {
        var rng = new Random(5);
        var plane = new float[size * size];
        var (cx, cy) = (fromLeft ?? ((size / 2) + .2), (size / 2) - .4);
        for (var i = 0; i < plane.Length; i++)
        {
            var (dx, dy) = ((i % size) - cx, (i / size) - cy);
            plane[i] = i % size < dataFrom ? float.NaN
                : (float)Math.Min(.05 + (GiantStarScene.Noise * (light(dx, dy, Math.Sqrt((dx * dx) + (dy * dy))) + StarInjection.Gaussian(rng))), GiantStarScene.Ceiling);
        }
        var (plain, withNebula) = GiantStarFinder.GiantsByNebula(GiantStarFinder.BrightStars([plane], size, size), starHalfPx: 0, catalogue: null);
        return (plain.Count(InTheMiddle), withNebula.Count(InTheMiddle));

        bool InTheMiddle(GiantCandidate giant) => Math.Abs(giant.X - cx) < 3 && Math.Abs(giant.Y - cy) < 3;
    }

    // A burnt star with a halo that falls as real ones do.
    private static double Giant(double r) => (2e6 * Math.Pow(1 + (r * r / 3.5), -3)) + (500 * Math.Pow(12 / Math.Max(r, 5), 2.4));

    [Fact]
    public void AClusterAComaAndANebulaKnotAreNoGiants()
    {
        TakenOf(static (_, _, r) => Giant(r)).ShouldBe(1);
        // A globular cluster as 47 Tucanae is at 3 arcsec a pixel: a bright middle and a wide skirt.
        TakenOf(static (_, _, r) => 6000 / (1 + (r * r / 25))).ShouldBe(0, "a cluster's light does not fall off outside its middle");
        // A comet's coma falls as one over the distance.
        TakenOf(static (_, _, r) => 9000 / Math.Max(r, 1.5)).ShouldBe(0, "a coma is too much light far out");
        // A knot in a nebula: 45 times the noise and flat, as on the Great Orion Nebula in H-alpha.
        TakenOf(static (_, _, r) => 45 / (1 + Math.Pow(r / 17, 6))).ShouldBe(0, "a knot has no burnt top");
    }

    [Fact]
    public void AGiantWhereThePhotoEndsIsLeftToTheRemover()
    {
        TakenOf(static (_, _, r) => Giant(r), fromLeft: 80).ShouldBe(1);
        TakenOf(static (_, _, r) => Giant(r), fromLeft: 40).ShouldBe(0, "half of its glow is off the photo");
        // The empty border of a stack is an end of the photo as well.
        TakenOf(static (_, _, r) => Giant(r), dataFrom: 170).ShouldBe(1);
        TakenOf(static (_, _, r) => Giant(r), dataFrom: 210).ShouldBe(0, "half of its glow is where the stack has no data");
    }

    [Fact]
    public void AGiantWithHardlyAnySkyFarFromItIsLeftToTheRemover()
    {
        // The star's glow and the ground under it are told apart by how they change with the distance.
        TakenOf(static (_, _, r) => Giant(r), size: 240).ShouldBe(1);
        TakenOf(static (_, _, r) => Giant(r), size: 216).ShouldBe(0, "too much would be taken, and a hole left");
        TakenOf(static (_, _, r) => Giant(r), fromLeft: 65, size: 216).ShouldBe(1, "the sky on one side is enough");
        TakenOf(static (_, _, r) => Giant(r), dataFrom: 180, size: 480).ShouldBe(1, "as it is where the stack has no data on the other");
    }

    [Fact]
    public void OnlyTheStrongestOfManyGiantsAreTaken()
    {
        // Every one of them a giant by itself, the strongest first, as the finder lists them.
        var stars = Enumerable.Range(0, GiantStarFinder.MostGiants + 15)
            .Select(static k => new GiantCandidate(300 * k, 300, TopPx: 6, Glare: 5000 - (30 * k), Fall: .05, Round: .9, Top: 9000, Skirt: .02, Uneven: .5, Beside: 0, Inside: true, Glow: [])).ToList();

        GiantStarFinder.Giants(stars, starHalfPx: 0, catalogue: null).ShouldBe(stars.Take(GiantStarFinder.MostGiants));
    }

    [Theory]
    [InlineData(2.6)]
    [InlineData(7)]
    public void HowWideAPhotoDrawsItsStarsIsReadOffThem(double fwhm)
    {
        var scene = GiantStarScene.Draw(size: 700, channels: 1, spikes: false, reflection: false, stars: 400, nebula: 30, seed: 11, starFwhm: fwhm);

        // A star's highest pixel stands up to half a pixel off its middle.
        GiantStarFinder.StarHalfPx([scene.PhotoImage.GetChannelSpan(0).ToArray()], scene.Size, scene.Size).ShouldBe(fwhm / 2, .15 * fwhm);
    }

    [Fact]
    public void WhereStarsAreDrawnWideAGiantsLightHasToReachFurther()
    {
        // The two deep photos of the Pleiades draw a star 6 and 7 px wide. 12 px from one of 250 noises there is still the star's own body,
        // which the remover takes well; the step brought back the small stars it covers and left a faint arc beside many.
        static bool Taken(double glare, double starHalfPx)
            => GiantStarFinder.Giants([new(300, 300, TopPx: 9, glare, Fall: .04, Round: .9, Top: 9000, Skirt: .02, Uneven: .5, Beside: 0, Inside: true, Glow: [])], starHalfPx, catalogue: null).Count == 1;

        Taken(glare: 250, starHalfPx: 1.6).ShouldBeTrue();
        Taken(glare: 250, starHalfPx: 3.5).ShouldBeFalse();
        Taken(glare: 2500, starHalfPx: 3.5).ShouldBeTrue();
    }

    [Fact]
    public void AGiantInANebulaAsBrightAsItsGlowIsLeftToTheRemover()
    {
        // The measurement cannot tell the nebula's light from the star's there and takes both; the remover does better.
        TakenOf(static (dx, dy, r) => Giant(r) + (25 * Math.Cos(2 * Math.Atan2(dy, dx)) * Math.Min(r / 80, 1))).ShouldBe(0, "the ground is as uneven as a nebula's");
        TakenOf(static (dx, dy, r) => Giant(r) + (2 * Math.Cos(2 * Math.Atan2(dy, dx)) * Math.Min(r / 80, 1))).ShouldBe(1, "a faint nebula is no harm");
    }

    [Fact]
    public void AStarInAGiantsGlowIsHeldToFallOffAsTheGiantDoes()
    {
        // As the companion of Taygeta, 59 px from it: most of the light 24 px from the companion is Taygeta's. It seemed to keep a
        // quarter of its own there, and the place hidden for it took up a third of what the giant is measured by.
        static GiantCandidate Star(double x, double glare, double fall)
            => new(x, 300, TopPx: 6, glare, fall, Round: .9, Top: 9000, Skirt: .02, Uneven: .5, Beside: 0, Inside: true, Glow: []);
        var giant = Star(300, glare: 29900, fall: .04);
        var companion = Star(359, glare: 140, fall: .25);

        companion.InTheLightOf(giant).ShouldBe(companion with { Fall = .04 });
        companion.InTheLightOf(giant).ReachOf(2).ShouldBeLessThan(.6 * companion.ReachOf(2));
        giant.InTheLightOf(companion).ShouldBe(giant, "the stronger of the two");
        var farOff = companion with { X = 500 };
        farOff.InTheLightOf(giant).ShouldBe(farOff, "out of the giant's glow a star keeps what was read");
    }

    // What the star in the middle is found to be with four others on the photo to hold it against. `star` is a star's light by its share
    // (1 for the middle one, less for the others) and the distance from it, `ground` what else there is by the place about the middle.
    private static (int Plain, int WithNebula) FoundOfFive(Func<double, double, double> star, Func<double, double, double>? ground = null)
    {
        static double From(double dx, double dy, double x, double y) => Math.Sqrt(((dx - x) * (dx - x)) + ((dy - y) * (dy - y)));
        return FoundOf((dx, dy, r) => star(1, r) + star(.5, From(dx, dy, -330, -310)) + star(.3, From(dx, dy, 320, 330)) + star(.4, From(dx, dy, -325, 315))
            + star(.35, From(dx, dy, 335, -320)) + (ground?.Invoke(dx, dy) ?? 0), size: 900);
    }

    [Fact]
    public void AGiantWithANebulaOfItsOwnIsToldFromTheOthers()
    {
        // As Merope has in the Pleiades: round and even, but the other stars of the photo have no such light far out.
        FoundOfFive(static (share, r) => share * Giant(r)).ShouldBe((1, 0), "five stars with the same glow");
        FoundOfFive(static (share, r) => (share * Giant(r)) + (share == 1 ? 120 * Math.Exp(-r * r / (2 * 30 * 30)) : 0)).ShouldBe((0, 1));
        TakenOf(static (_, _, r) => Giant(r) + (120 * Math.Exp(-r * r / (2 * 30 * 30)))).ShouldBe(1, "with no other star nothing says it is a nebula");
    }

    [Fact]
    public void AFaintGiantWithANebulaOfItsOwnIsToldFromTheOthersToo()
    {
        // As HD 37776 in IC 432, half a degree from Alnitak: hardly a giant, its nebula a few noises high and 200 px across. The glow of
        // a star so weak was not read at all, and the whole nebula went with it.
        static double Faint(double share, double r) => (share == 1 ? .085 : 1) * Giant(r);
        FoundOfFive(static (share, r) => Faint(share, r)).ShouldBe((1, 0), "five stars with the same glow");
        FoundOfFive(static (share, r) => Faint(share, r) + (share == 1 ? 10 * Math.Exp(-r * r / (2 * 60 * 60)) : 0)).ShouldBe((0, 1));
    }

    [Fact]
    public void WhereTheGroundIsUnevenAWiderGlowIsTheNebulas()
    {
        // As eta Carinae in ionised sulphur, right beside the Keyhole: a third more glow than the photo's other stars have. By itself
        // that may be the star's own form; on ground as uneven as a bright nebula's it is the nebula, and it left a dark hole there.
        static double Wider(double share, double r) => Giant(r) + (share == 1 ? 45 * Math.Exp(-r * r / (2 * 30 * 30)) : 0);
        static double Uneven(double dx, double dy) => 8 * Math.Cos(2 * Math.Atan2(dy, dx)) * Math.Min(Math.Sqrt((dx * dx) + (dy * dy)) / 80, 1);
        FoundOfFive(static (share, r) => Wider(share, r)).ShouldBe((1, 0), "on even ground");
        FoundOfFive(static (_, r) => Giant(r), Uneven).ShouldBe((1, 0), "no wider than the others");
        FoundOfFive(static (share, r) => Wider(share, r), Uneven).ShouldBe((0, 1));
    }

    [Fact]
    public void NoOneStarsWordSaysThatAGiantHasANebula()
    {
        // The brightest star but the Trapezium's on a photo of Orion's sword (2021-11-28), its readings as they are there. The one other
        // strong star stands in a hollow of the nebula, and its glow seems to end early; the rest are too weak to say either way.
        static GiantCandidate Star(double x, double light, double kept)
            => new(x, 300, TopPx: 6, Glare: light, Fall: .05, Round: .9, Top: 9000, Skirt: .02, Uneven: .5, Beside: 0, Inside: true,
                Glow: [new GlowReading(light, kept), null, null, null, null]);
        var giant = Star(300, 1113, .0270);
        GiantCandidate[] others = [Star(700, 427, .0062), Star(1100, 70, .0217), Star(1500, 57, .0078), Star(1900, 46, .0206), Star(2300, 43, .0049)];
        bool Taken(params ReadOnlySpan<GiantCandidate> more) => GiantStarFinder.Giants([giant, .. more, .. others], starHalfPx: 0, catalogue: null).Contains(giant);

        Taken().ShouldBeTrue("one star says it has too much light far out");
        Taken(Star(2700, 410, .0070)).ShouldBeFalse("two say so");
        Taken(Star(2700, 410, .0250)).ShouldBeTrue("the second has as much");
    }

    [Fact]
    public void ABurntGiantWithANebulaOfItsOwnIsToldFromTheOthersToo()
    {
        // A photo so deep that its brightest star is burnt 14 px out. Merope's nebula on the two photos of 2022-01-04 and 05 is a
        // hundred noises high, a few hundredths of the star's light where that can be read again, and most of the light further out.
        // Taken with the star it left a black hole.
        static double Deep(double share, double r) => 25 * share * Giant(r);
        FoundOfFive(static (share, r) => Deep(share, r)).ShouldBe((1, 0), "five stars with the same glow");
        FoundOfFive(static (share, r) => Deep(share, r) + (share == 1 ? 100 * Math.Exp(-r * r / (2 * 110 * 110)) : 0)).ShouldBe((0, 1));
        // As much light far out, but every star has its share of it: haze, as round Antares on the night of 2026-04-21.
        FoundOfFive(static (share, r) => Deep(share, r) + (300 * share * Math.Pow(1 + (r * r / (90 * 90)), -1.5))).ShouldBe((1, 0));
    }

    [Fact]
    public void AGiantBesideAnEqualIsLeftToTheRemover()
    {
        // As the double south of iota Orionis: one of the two would be left standing in the middle of what was taken.
        foreach (var apart in (ReadOnlySpan<double>)[12, 17])
        {
            TakenOf((dx, dy, r) => Giant(r) + (.5 * Giant(Math.Sqrt(((dx - apart) * (dx - apart)) + (dy * dy))))).ShouldBe(0, $"{apart} px apart");
        }
    }

    [Fact]
    public void ASmallCompanionWithTheHighestPixelDoesNotHideAGiant()
    {
        // Sigma Orionis: all of a burnt top is about as high, and the star 14 px from it has one pixel a little higher.
        static double Companion(double dx, double dy) => 8000 * Math.Pow(1 + ((((dx - 9.8) * (dx - 9.8)) + ((dy - 10.4) * (dy - 10.4))) / 3.5), -3);
        TakenOf(static (dx, dy, r) => Math.Min(Giant(r), 8000) + Companion(dx, dy)).ShouldBe(1);
    }

    [Fact]
    public void TwoGiantsCloseTogetherAreBothFound()
    {
        // As close as the pair at the end of the Pleiades' tail: where only one was found, the other was left standing in a black ring.
        const int size = 420;
        for (var shift = 0; shift < 16; shift += 5)
        {
            // Wherever the two fall on the blocks the finder looks through.
            var stars = new (double X, double Y)[] { (200.2 + shift, 215.6 + shift), (219.4 + shift, 187.1 + shift) };
            var rng = new Random(5);
            var plane = new float[size * size];
            for (var i = 0; i < plane.Length; i++)
            {
                var light = stars.Sum(star => 2 * Giant(Math.Sqrt(Math.Pow((i % size) - star.X, 2) + Math.Pow((i / size) - star.Y, 2))));
                plane[i] = (float)Math.Min(.05 + (GiantStarScene.Noise * (light + StarInjection.Gaussian(rng))), GiantStarScene.Ceiling);
            }

            var giants = GiantStarFinder.Giants(GiantStarFinder.BrightStars([plane], size, size), starHalfPx: 0, catalogue: null);

            giants.Count.ShouldBe(2, $"shifted by {shift} px");
            foreach (var (x, y) in stars)
            {
                giants.ShouldContain(giant => Math.Abs(giant.X - x) < 1 && Math.Abs(giant.Y - y) < 1, $"shifted by {shift} px");
            }
        }
    }

    [Theory]
    [InlineData(97, 95, 5, 0)]
    [InlineData(110, 60, 13, 12)]
    [InlineData(20, 31, 13, 0)]
    [InlineData(9, 7, 13, 3)]
    public void TheMedianOfASquareIsTheMiddleOfItsSortedValues(int width, int height, int square, int levels)
    {
        // `levels` for a plane of few values, so that many are alike.
        var rng = new Random(3);
        var plane = new float[width * height];
        for (var i = 0; i < plane.Length; i++)
        {
            plane[i] = levels > 0 ? rng.Next(levels) : (float)rng.NextDouble();
        }

        var median = GiantFilters.Median(plane, width, height, square);

        var values = new float[square * square];
        for (var i = 0; i < plane.Length; i++)
        {
            for (var k = 0; k < values.Length; k++)
            {
                var (x, y) = ((i % width) + (k % square) - (square / 2), (i / width) + (k / square) - (square / 2));
                values[k] = plane[(DigFill.Mirror(y, height) * width) + DigFill.Mirror(x, width)];
            }
            Array.Sort(values);
            median[i].ShouldBe(values[values.Length / 2]);
        }
    }

    /// <summary>Says whether it takes the giant step, keeps what it was handed, and takes nothing out itself.</summary>
    private sealed class Recorder(bool takesGiantStep) : IStarRemover
    {
        public string Name => "Test/Recorder";

        public bool TakesGiantStep => takesGiantStep;

        public bool TakesCatalogue => true;

        public Image? Handed { get; private set; }

        public CatalogueScene? Scene { get; private set; }

        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
        {
            Handed = input.Clone();
            return Task.FromResult(input.Clone());
        }

        public Task<Image> EnhanceAsync(Image input, EnhanceOptions options, IProgress<float>? progress = null, CancellationToken cancellationToken = default)
        {
            Scene = options.Catalogue;
            progress?.Report(1f);
            return EnhanceAsync(input, cancellationToken);
        }
    }

    [Fact]
    public async Task TheSplitTakesTheGiantOutBeforeOurRemoverAndPutsItsLightInTheStars()
    {
        var ct = TestContext.Current.CancellationToken;
        var scene = measured.Scene;
        var remover = new Recorder(takesGiantStep: true);
        // The catalogue lists the giant and a small star beside it.
        var options = EnhanceOptions.Default with
        {
            Catalogue = new CatalogueScene(true, 2.0, [new FrameStar((float)scene.X, (float)scene.Y, 1.1f), new FrameStar((float)scene.X + 60, (float)scene.Y, 8f)], [], []),
        };

        var progress = new Steps();

        var (starless, stars, _, _, giants) = await NarrowbandCombination.SplitStarsAsync([measured.Photo], remover, removeGiants: true,
            protectCores: null, fillDigs: false, catalogStars: null, holdAtOrUnderPlane: true, options, standardErrors: null, progress, ct);

        giants.ShouldNotBeNull().ShouldHaveSingleItem().ShouldHaveSingleItem();
        var handed = remover.Handed.ShouldNotBeNull();
        var (gx, gy) = ((int)scene.X, (int)scene.Y);
        for (var c = 0; c < 3; c++)
        {
            handed[c, gy, gx].ShouldBe(measured.Plate[c, gy, gx], "the remover never sees the giant");
            starless[0][c, gy, gx].ShouldBe(measured.Plate[c, gy, gx]);
            // Plate plus stars is the photo as it came, the giant's light among the stars.
            (starless[0][c, gy, gx] + stars[0][c, gy, gx]).ShouldBe(measured.Photo[c, gy, gx], 1e-6f);
            stars[0][c, gy, gx].ShouldBeGreaterThan(.5f);
        }
        remover.Scene.ShouldNotBeNull().Stars.ShouldHaveSingleItem().Magnitude.ShouldBe(8f, "the planes point at no star that is gone");
        progress.Reported.ShouldBe([.3f, 1f], "the giant's part of the bar, then the remover's");
    }

    [Fact]
    public async Task TakingAGiantOutProtectsNoMoreOfANebulaThanBefore()
    {
        // A nebula 200 px from the giant, bright enough for a core of its own, the two glows running into each other.
        var scene = GiantStarScene.Draw(size: 700, channels: 1, spikes: false, reflection: false, stars: 300, nebula: 0, seed: 41);
        foreach (var plane in (float[][,])[scene.Photo[0], scene.Truth[0]])
        {
            for (var y = 0; y < scene.Size; y++)
            {
                for (var x = 0; x < scene.Size; x++)
                {
                    var (dx, dy) = (x - scene.X - 200, y - scene.Y);
                    var nebula = 90 * Math.Exp(-((dx * dx) + (dy * dy)) / (2.0 * 45 * 45));
                    plane[y, x] = Math.Min(plane[y, x] + (float)(GiantStarScene.Noise * nebula), GiantStarScene.Ceiling);
                }
            }
        }
        ExtendedCoreMask.Find(scene.PhotoImage).Cores.ShouldBeEmpty("the two are one source, and it peaks on a star");
        ExtendedCoreMask.Find(scene.TruthImage).Cores.ShouldHaveSingleItem("the nebula alone has a core");

        var (_, _, cores, _, giants) = await NarrowbandCombination.SplitStarsAsync([scene.PhotoImage], new Recorder(takesGiantStep: true), removeGiants: true,
            ExtendedCoreMask.Options.Default, fillDigs: false, catalogStars: null, holdAtOrUnderPlane: true, EnhanceOptions.Default, standardErrors: null, progress: null,
            TestContext.Current.CancellationToken);

        giants.ShouldNotBeNull().ShouldHaveSingleItem().ShouldHaveSingleItem();
        cores.ShouldNotBeNull().ShouldHaveSingleItem().Cores.ShouldBeEmpty("a core here would put the nebula's small stars back");
    }

    private sealed class Steps : IProgress<float>
    {
        public List<float> Reported { get; } = [];

        public void Report(float value) => Reported.Add(value);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ARemoverThatDoesNotTakeTheStepOrACallerThatTurnsItOffIsHandedThePhotoAsItIs(bool takesIt, bool turnedOn)
    {
        var remover = new Recorder(takesIt);

        var (_, _, _, _, giants) = await NarrowbandCombination.SplitStarsAsync([measured.Photo], remover, removeGiants: turnedOn,
            protectCores: null, fillDigs: false, catalogStars: null, holdAtOrUnderPlane: true, EnhanceOptions.Default, standardErrors: null, progress: null,
            TestContext.Current.CancellationToken);

        giants.ShouldBeNull();
        var (gx, gy) = ((int)measured.Scene.X, (int)measured.Scene.Y);
        remover.Handed.ShouldNotBeNull()[0, gy, gx].ShouldBe(GiantStarScene.Ceiling);
    }
}

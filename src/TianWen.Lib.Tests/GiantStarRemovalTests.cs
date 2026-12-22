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

/// <summary>
/// <see cref="GiantStarRemoval"/>, the step before TianWen's own star remover: a star as bright as Antares is measured on the photo
/// and taken out, and everything that is not its light stays. The scenes are drawn, so the photo without the giant is known pixel
/// by pixel; how the step does on real photos is in docs/plans/star-remover-training.md, "Giant stars by measurement".
/// </summary>
[Collection("Imaging")]
public class GiantStarRemovalTests(GiantStarRemovalFixture measured, ITestOutputHelper output) : IClassFixture<GiantStarRemovalFixture>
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
    private void ShouldLeaveTheRest(GiantStarScene scene, Image plate, RemovedGiant giant, double often = 1, (double X, double Y)? butNot = null, double? level = null)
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
            if (Math.Abs(Middle(filled)) > 1.5 || Spread(filled) is < .8 or > 2.2 || filled[^1] > 8)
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

    // The darkest and the brightest place of a ring round the giant, each the mean of 9 by 9 pixels of the plate less the photo that
    // never had the giant, in units of the sky's noise; none within `apart` px of `butNot`, nor beside a small star, whose light may
    // go with the giant's where it is too faint to be known for one.
    private static ((double Light, int X, int Y) Darkest, (double Light, int X, int Y) Brightest) Places(GiantStarScene scene, Image plate, double from, double to, (double X, double Y) butNot, double apart)
    {
        const int half = 4, across = (2 * half) + 1;
        const double besideStar = 14;
        (double Light, int X, int Y) darkest = (double.PositiveInfinity, 0, 0), brightest = (double.NegativeInfinity, 0, 0);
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
        return (darkest, brightest);
    }

    [Fact]
    public void ABrightStarOfAPhotoThatDrawsItsStarsWideDigsNoHolesRoundAGiantBesideIt()
    {
        // As on a photo of the Pleiades: a star not burnt, 88 px off, whose light reaches 30 px from its middle, further than the small
        // stars' form is read. Its rest was taken for a ray, and five dark spots stood round the giant as far out as the star.
        var scene = GiantStarScene.Draw(size: 700, channels: 1, spikes: false, reflection: false, stars: 160, nebula: 0, seed: 41,
            starFwhm: 6.5, bright: (-8, -88, .55));

        var (plate, giants) = GiantStarRemoval.Apply(scene.PhotoImage, catalogue: null, progress: null, TestContext.Current.CancellationToken);

        var giant = giants.ShouldHaveSingleItem();
        output.WriteLine(giant.Describe());
        giant.X.ShouldBe(scene.X, .5);
        var (darkest, brightest) = Places(scene, plate, giant.FilledPx + 12, 150, (scene.X - 8, scene.Y - 88), apart: 34);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"places round the giant: {darkest.Light:+0.00;-0.00} at {darkest.X}, {darkest.Y} to {brightest.Light:+0.00;-0.00} at {brightest.X}, {brightest.Y}, in the sky's noise; the star is at {scene.X - 8:0}, {scene.Y - 88:0}"));
        darkest.Light.ShouldBeGreaterThan(-1);
        brightest.Light.ShouldBeLessThan(1);
    }

    // The rays read off a light that is known by direction and distance: 1 for the round glow, the rays on top of it. `seen` says where
    // the photo can be used (what is not is hidden by another star's glow), `glow` how strong the round glow is, in noises.
    private static (GiantWindow Window, float[] Rays, float[] Fine, double[] Lift) RaysOf(Func<double, double, double> relative, Func<double, double, bool> seen, Func<double, double> glow)
    {
        const int side = 411;
        var window = new GiantWindow(side, 205.4, 204.8);
        var (plane, hidden) = (new float[side * side], new bool[side * side]);
        for (var i = 0; i < plane.Length; i++)
        {
            plane[i] = (float)relative(DirectionOf(window, i), window.Distance[i]);
            hidden[i] = !seen(DirectionOf(window, i), window.Distance[i]);
        }
        var reader = new GiantRays(window);
        var (rays, fine, lift) = reader.Read(reader.Unroll(plane), reader.Seen(hidden), reader.Seen(hidden), glow, noise: 1);
        return (window, rays, fine, lift);
    }

    private static double DirectionOf(GiantWindow window, int i) => Math.Atan2((i / window.Side) - window.Y, (i % window.Side) - window.X);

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
        // Another star 60 px from the giant, its light as strong as the giant's glow where the place it hides ends, 32 px from it, and
        // less further on. Read as a ray that goes on into the place, it was taken off there too, and left a dark rim just inside.
        const double far = 60, reach = 32;
        static double Off(double direction, double r) => Math.Sqrt(Math.Pow((r * Math.Cos(direction - .4)) - far, 2) + Math.Pow(r * Math.Sin(direction - .4), 2));
        var (window, rays, fine, _) = RaysOf(static (direction, r) => 1 + Math.Exp((reach - Off(direction, r)) / 8), static (direction, r) => Off(direction, r) > reach, static _ => 100);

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
        most.ShouldBeLessThan(.05);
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
        var finish = new GiantFinish(window, [noise], fillPx: 36, hidden, burnt: new bool[count], [giant], [scatter]);

        var plate = finish.Plate([rest], [rest], stars: null, fit: null, check: null, grain: [new float[count]], top: [1])[0];

        var most = 0.0;
        for (var i = 0; i < count; i++)
        {
            most = hidden[i] ? Math.Max(most, Math.Abs(plate[i] - rest[i]) / noise) : most;
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"behind the other star's glow the plate is at most {most:0.00} noises off the photo less the giant"));
        most.ShouldBeLessThan(.5);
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
        return GiantStarFinder.Giants(GiantStarFinder.BrightStars([plane], size, size), starHalfPx: 0, catalogue: null)
            .Count(giant => Math.Abs(giant.X - cx) < 3 && Math.Abs(giant.Y - cy) < 3);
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

    // Whether the star in the middle is taken with four others on the photo to hold it against. `star` is a star's light by its share
    // (1 for the middle one, less for the others) and the distance from it, `ground` what else there is by the place about the middle.
    private static int TakenOfFive(Func<double, double, double> star, Func<double, double, double>? ground = null)
    {
        static double From(double dx, double dy, double x, double y) => Math.Sqrt(((dx - x) * (dx - x)) + ((dy - y) * (dy - y)));
        return TakenOf((dx, dy, r) => star(1, r) + star(.5, From(dx, dy, -330, -310)) + star(.3, From(dx, dy, 320, 330)) + star(.4, From(dx, dy, -325, 315))
            + star(.35, From(dx, dy, 335, -320)) + (ground?.Invoke(dx, dy) ?? 0), size: 900);
    }

    [Fact]
    public void AGiantWithANebulaOfItsOwnIsLeftToTheRemover()
    {
        // As Merope has in the Pleiades: round and even, but the other stars of the photo have no such light far out.
        TakenOfFive(static (share, r) => share * Giant(r)).ShouldBe(1, "five stars with the same glow");
        TakenOfFive(static (share, r) => (share * Giant(r)) + (share == 1 ? 120 * Math.Exp(-r * r / (2 * 30 * 30)) : 0)).ShouldBe(0);
        TakenOf(static (_, _, r) => Giant(r) + (120 * Math.Exp(-r * r / (2 * 30 * 30)))).ShouldBe(1, "with no other star nothing says it is a nebula");
    }

    [Fact]
    public void AFaintGiantWithANebulaOfItsOwnIsLeftToTheRemoverToo()
    {
        // As HD 37776 in IC 432, half a degree from Alnitak: hardly a giant, its nebula a few noises high and 200 px across. The glow of
        // a star so weak was not read at all, and the whole nebula went with it.
        static double Faint(double share, double r) => (share == 1 ? .085 : 1) * Giant(r);
        TakenOfFive(static (share, r) => Faint(share, r)).ShouldBe(1, "five stars with the same glow");
        TakenOfFive(static (share, r) => Faint(share, r) + (share == 1 ? 10 * Math.Exp(-r * r / (2 * 60 * 60)) : 0)).ShouldBe(0);
    }

    [Fact]
    public void WhereTheGroundIsUnevenAWiderGlowIsTheNebulas()
    {
        // As eta Carinae in ionised sulphur, right beside the Keyhole: a third more glow than the photo's other stars have. By itself
        // that may be the star's own form; on ground as uneven as a bright nebula's it is the nebula, and it left a dark hole there.
        static double Wider(double share, double r) => Giant(r) + (share == 1 ? 45 * Math.Exp(-r * r / (2 * 30 * 30)) : 0);
        static double Uneven(double dx, double dy) => 8 * Math.Cos(2 * Math.Atan2(dy, dx)) * Math.Min(Math.Sqrt((dx * dx) + (dy * dy)) / 80, 1);
        TakenOfFive(static (share, r) => Wider(share, r)).ShouldBe(1, "on even ground");
        TakenOfFive(static (_, r) => Giant(r), Uneven).ShouldBe(1, "no wider than the others");
        TakenOfFive(static (share, r) => Wider(share, r), Uneven).ShouldBe(0);
    }

    [Fact]
    public void NoOneStarsWordTurnsAGiantAway()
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
    public void ABurntGiantWithANebulaOfItsOwnIsLeftToTheRemover()
    {
        // A photo so deep that its brightest star is burnt 14 px out. Merope's nebula on the two photos of 2022-01-04 and 05 is a
        // hundred noises high, a few hundredths of the star's light where that can be read again, and most of the light further out.
        // Taken with the star it left a black hole.
        static double Deep(double share, double r) => 25 * share * Giant(r);
        TakenOfFive(static (share, r) => Deep(share, r)).ShouldBe(1, "five stars with the same glow");
        TakenOfFive(static (share, r) => Deep(share, r) + (share == 1 ? 100 * Math.Exp(-r * r / (2 * 110 * 110)) : 0)).ShouldBe(0);
        // As much light far out, but every star has its share of it: haze, as round Antares on the night of 2026-04-21.
        TakenOfFive(static (share, r) => Deep(share, r) + (300 * share * Math.Pow(1 + (r * r / (90 * 90)), -1.5))).ShouldBe(1);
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

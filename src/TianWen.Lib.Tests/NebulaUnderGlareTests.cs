using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.Imaging.StarRemoval.Giants;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The light of a giant star and the nebula round it, taken apart (<see cref="NebulaUnderGlare"/>), and what that needs to know: the glow
/// the photo's other giants have (<see cref="SharedGlow"/>) and how the nebula goes from place to place (<see cref="NebulaTexture"/>).
/// Everything is drawn, in units of the sky's noise, so what comes back can be held against what was put in.
/// </summary>
[Collection("Imaging")]
public class NebulaUnderGlareTests(ITestOutputHelper output)
{
    private const int Side = (2 * GiantStarMeasurement.InnerHalf) + 1;
    // The star is read from the first of these on, and the giants it is held against are known from the second on.
    private const double Sky = 500, FromPx = 18, OthersFromPx = 14;

    private static readonly GiantWindow Window = new(Side, GiantStarMeasurement.InnerHalf + .2, GiantStarMeasurement.InnerHalf - .3);

    // A giant of a photo, its glow falling as real ones do, with this share more and less twice round it, turned this far.
    private static GiantGlow Glow(double x, double y, double strength = 1, double lobes = 0, double turn = 0, params (double One, double Other)[] spikes)
        => GlowIn(1, x, y, strength, lobes, turn, spikes);

    // The same in several colours, all alike.
    private static GiantGlow GlowIn(int channels, double x, double y, double strength = 1, double lobes = 0, double turn = 0, (double One, double Other)[]? spikes = null,
        double fromPx = OthersFromPx)
    {
        var round = new double[SharedGlow.Distances];
        for (var step = 0; step < round.Length; step++)
        {
            round[step] = strength * 2600 * Math.Pow(12 / GiantRays.DistanceOf(step), 2.4);
        }
        var rays = new float[GiantRays.Steps * GiantRays.Directions];
        for (var i = 0; i < rays.Length; i++)
        {
            rays[i] = (float)(lobes * Math.Cos((2 * GiantRays.AngleOf(i % GiantRays.Directions)) + turn));
        }
        var each = Enumerable.Range(0, channels).ToArray();
        return new GiantGlow(x, y, fromPx, Array.ConvertAll(each, static _ => 1.0), Array.ConvertAll(each, _ => round), Array.ConvertAll(each, _ => rays), spikes ?? []);
    }

    private static SharedGlow Shared(params GiantGlow[] giants) => SharedGlow.From(giants, 0, 0, halfDiagonalPx: 2000).ShouldNotBeNull();

    // Wisps along a direction, this many pixels from one to the next.
    private static double Wisp(double dx, double dy, double turn, double apartPx)
        => Math.Cos(2 * Math.PI * ((dy * Math.Cos(turn)) - (dx * Math.Sin(turn))) / apartPx);

    private static float[] Draw(Func<double, double, double, double> light, int seed)
    {
        var rng = new Random(seed);
        var plane = new float[Side * Side];
        for (var i = 0; i < plane.Length; i++)
        {
            var (dx, dy) = ((i % Side) - Window.X, (i / Side) - Window.Y);
            plane[i] = (float)(light(dx, dy, Window.Distance[i]) + StarInjection.Gaussian(rng));
        }
        return plane;
    }

    private static double Middle(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted[sorted.Length / 2];
    }

    [Theory]
    [InlineData(0, 0, 1)]
    [InlineData(30, 45, 2)]
    [InlineData(60, 30, 3)]
    [InlineData(25, 100, 4)]
    public void TheNebulaComesBackThoughTheStarsGlowIsNotQuiteTheOthers(double height, double widePx, int seed)
    {
        // The star's own glow has 5 % more and less light twice round it and 3 % three times round it: 40 noises where it can first be read,
        // and more than the nebula out to 35 px. The first way left all of that in the photo, a dark crescent with an edge on one side.
        const double strength = 1.4, shiftX = .7, shiftY = -.4, turn = .32;
        var shared = Shared(Glow(-300, 200), Glow(400, 100, .8), Glow(100, -500, .5));
        double Nebula(double dx, double dy, double r)
            => widePx == 0 ? 0 : height * Math.Exp(-r * r / (2 * widePx * widePx)) * (1 + (.3 * Wisp(dx, dy, turn, 44)));
        double Star(double dx, double dy)
        {
            var angle = Math.Atan2(dy, dx);
            return strength * shared.LightAt(0, dx - shiftX, dy - shiftY) * (1 + (.05 * Math.Cos((2 * angle) + .4)) + (.03 * Math.Cos((3 * angle) + 1)));
        }
        var photo = Draw((dx, dy, r) => Sky + Nebula(dx, dy, r) + (r > FromPx - 4 ? Star(dx, dy) : 1e4), seed);
        // A small star left out next to the giant, as the measurement leaves one out.
        var known = Array.ConvertAll(Window.Distance, static r => r > FromPx - 3);
        for (var i = 0; i < known.Length; i++)
        {
            known[i] &= Math.Pow((i % Side) - Window.X - 24, 2) + Math.Pow((i / Side) - Window.Y - 9, 2) > 36;
        }

        var apart = NebulaUnderGlare.Read([photo], known, shared, Window, [1], FromPx, times: null, TestContext.Current.CancellationToken).ShouldNotBeNull();

        var (gotStrength, gotX, gotY) = apart.Strength[0];
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"strength {gotStrength:0.000}, shift {gotX:0.00} {gotY:0.00}, times {apart.Times.Off} {apart.Times.Lit}"));
        // Its middle, the first pixels past it, and further out: the level, and how uneven what is left is. In the middle nothing is seen, and
        // the first pixels lie under a thousand noises of light.
        var wrong = new List<string>();
        foreach (var (from, to, level, uneven) in (ReadOnlySpan<(double, double, double, double)>)[(0, 15, 6 + (.35 * height), 5 + (.15 * height)), (15, 30, 8, 4 + (.1 * height)), (30, 60, 2.5, 6), (60, 120, 1, 2)])
        {
            var left = new List<double>();
            for (var i = 0; i < known.Length; i++)
            {
                if (Window.Distance[i] >= from && Window.Distance[i] < to)
                {
                    left.Add(apart.Nebula[0][i] - Sky - Nebula((i % Side) - Window.X, (i / Side) - Window.Y, Window.Distance[i]));
                }
            }
            var middle = Middle(left);
            var spread = 1.4826 * Middle(left.Select(v => Math.Abs(v - middle)));
            var line = string.Create(CultureInfo.InvariantCulture, $"{from:0} to {to:0} px: {middle:+0.00;-0.00} (at most {level:0.0}), uneven by {spread:0.00} noises (at most {uneven:0.0})");
            output.WriteLine(line);
            if (Math.Abs(middle) > level || spread > uneven)
            {
                wrong.Add(line);
            }
        }
        wrong.ShouldBeEmpty();
        if (height == 0)
        {
            apart.Times.Lit.ShouldBe(0, "a plain star lights no nebula of its own");
        }
        gotStrength.ShouldBe(strength, .02 * strength);
        gotX.ShouldBe(shiftX, .5);
        gotY.ShouldBe(shiftY, .5);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ANebulaIsNoHigherForAStarThatShinesALittleLessCloseInThanTheOthers(int seed)
    {
        // Up to a tenth less light close in than the other giants have, and the photo is a hair likelier with a nebula that is smooth eight times as high
        // round the star as elsewhere, where twice as high is right. That made it 5 to 8 noises too high out to 60 px, as it did on one night round
        // Electra, whose nebula came out as high as Maia's. On another night, and through a small telescope, it is half as high.
        const double height = 60, widePx = 40, uneven = 4, lessPx = 45;
        var shared = Shared(Glow(-300, 200), Glow(400, 100, .8), Glow(100, -500, .5));
        double Nebula(double dx, double dy, double r) => (height * Math.Exp(-r * r / (2 * widePx * widePx))) + (uneven * Wisp(dx, dy, .32, 44));
        var photo = Draw((dx, dy, r) => Sky + Nebula(dx, dy, r) + (r > FromPx - 4 ? 1.4 * shared.LightAt(0, dx, dy) * (1 - (.1 * Math.Exp(-r * r / (2 * lessPx * lessPx)))) : 1e4), seed);

        var apart = NebulaUnderGlare.Read([photo], Array.ConvertAll(Window.Distance, static r => r > FromPx - 3), shared, Window, [1], FromPx, times: null,
            TestContext.Current.CancellationToken).ShouldNotBeNull();

        double Over(double from, double to)
        {
            var left = new List<double>();
            for (var i = 0; i < photo.Length; i++)
            {
                if (Window.Distance[i] >= from && Window.Distance[i] < to)
                {
                    left.Add(apart.Nebula[0][i] - Sky - Nebula((i % Side) - Window.X, (i / Side) - Window.Y, Window.Distance[i]));
                }
            }
            return Middle(left);
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"lit {apart.Times.Lit} times; {Over(0, 15):+0.0;-0.0} noises too high under the star, {Over(15, 30):+0.0;-0.0} next to it"));
        apart.Times.Lit.ShouldBe(2);
        Over(0, 15).ShouldBe(0, 3);
        Over(15, 30).ShouldBe(0, 4);
    }

    [Fact]
    public void AStarIsReadNoNearerInThanTheOthersAreKnown()
    {
        // Weaker than the others, it can be read from 18 px on, and they only from 26. Nearer in their light is given half as strong as it
        // is, and held against that the star came out a sixth too strong and its nebula too dark.
        const double strength = .77, high = 60, widePx = 60;
        var shared = Shared(GlowIn(1, -300, 200, fromPx: 26), GlowIn(1, 400, 100, .8, fromPx: 27), GlowIn(1, 100, -500, .6, fromPx: 26));
        var photo = Draw((_, _, r) => Sky + (high * Math.Exp(-r * r / (2 * widePx * widePx))) + (strength * 2600 * Math.Pow(12 / Math.Max(r, 5), 2.4)), seed: 8);
        var known = Array.ConvertAll(Window.Distance, static r => r > FromPx - 3);

        var apart = NebulaUnderGlare.Read([photo], known, shared, Window, [1], FromPx, times: null, TestContext.Current.CancellationToken).ShouldNotBeNull();

        shared.FromPx.ShouldBeInRange(26, 28.5);
        apart.FromPx.ShouldBe(shared.FromPx);
        apart.Strength[0].Strength.ShouldBe(strength, .02 * strength);
        var left = Enumerable.Range(0, known.Length).Where(i => Window.Distance[i] is > 28 and < 60)
            .Select(i => apart.Nebula[0][i] - Sky - (high * Math.Exp(-Window.Distance[i] * Window.Distance[i] / (2 * widePx * widePx))));
        Middle(left).ShouldBe(0, 2.5);
    }

    [Fact]
    public void TheColoursTogetherSayWhatIsNebula()
    {
        // A blue nebula of wisps under a white star whose glow is off by the same few hundredths in every colour. What is off in all three alike
        // is the light, and what has the nebula's colour is nebula; each colour by itself knows neither, and is off by nearly twice as much.
        const double height = 12, turn = .35;
        double[] hue = [.4, 1, 1.05];
        var shared = Shared(GlowIn(3, -300, 200), GlowIn(3, 400, 100, .8), GlowIn(3, 100, -500, .5));
        var rng = new Random(3);
        var waves = Enumerable.Range(0, 60).Select(_ => (Along: StarInjection.Gaussian(rng) / 70, Across: StarInjection.Gaussian(rng) / 25, Phase: rng.NextDouble() * 2 * Math.PI)).ToArray();
        var (sin, cos) = Math.SinCos(turn);
        double Nebula(double dx, double dy)
        {
            var (along, across) = ((dx * cos) + (dy * sin), (dy * cos) - (dx * sin));
            return height * Math.Sqrt(2.0 / waves.Length) * waves.Sum(wave => Math.Cos((along * wave.Along) + (across * wave.Across) + wave.Phase));
        }
        double Star(int c, double dx, double dy)
        {
            var angle = Math.Atan2(dy, dx);
            return 1.4 * shared.LightAt(c, dx - .7, dy + .4) * (1 + (.05 * Math.Cos((2 * angle) + .4)) + (.03 * Math.Cos((3 * angle) + 1)));
        }
        var photo = Enumerable.Range(0, 3).Select(c => Draw((dx, dy, r) => Sky + (hue[c] * Nebula(dx, dy)) + (r > FromPx - 4 ? Star(c, dx, dy) : 1e4), seed: 20 + c)).ToArray();
        var known = Array.ConvertAll(Window.Distance, static r => r > FromPx - 3);

        double[] Off(float[][] planes, double[] sigma, SharedGlow glow, double[] colours)
        {
            var apart = NebulaUnderGlare.Read(planes, known, glow, Window, sigma, FromPx, times: null, TestContext.Current.CancellationToken).ShouldNotBeNull();
            return [.. colours.Select((share, c) => Math.Sqrt(Enumerable.Range(0, known.Length).Where(i => Window.Distance[i] is > 15 and < 60)
                .Average(i => Math.Pow(apart.Nebula[c][i] - Sky - (share * Nebula((i % Side) - Window.X, (i / Side) - Window.Y)), 2))))];
        }
        var together = Off(photo, [1, 1, 1], shared, hue);
        var alone = Enumerable.Range(0, 3).Select(c => Off([photo[c]], [1], Shared(Glow(-300, 200), Glow(400, 100, .8), Glow(100, -500, .5)), [hue[c]])[0]).ToArray();

        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"off by, noises, 15 to 60 px: together {together[0]:0.0} {together[1]:0.0} {together[2]:0.0}, each alone {alone[0]:0.0} {alone[1]:0.0} {alone[2]:0.0}"));
        for (var c = 0; c < together.Length; c++)
        {
            together[c].ShouldBeLessThan(.8 * alone[c]);
        }
    }

    [Fact]
    public void WhatWasFoundLikeliestOnceIsTakenAsItIsTheNextTime()
    {
        var shared = Shared(Glow(-300, 200), Glow(400, 100, .8));
        var photo = Draw((dx, dy, r) => Sky + shared.LightAt(0, dx, dy), seed: 5);
        var known = Array.ConvertAll(Window.Distance, static r => r > FromPx - 3);

        var apart = NebulaUnderGlare.Read([photo], known, shared, Window, [1], FromPx, times: (4, 8), TestContext.Current.CancellationToken).ShouldNotBeNull();

        apart.Times.ShouldBe((4, 8));
    }

    [Fact]
    public void NothingIsToldApartWhereTooLittleOfThePhotoCanBeUsed()
    {
        var shared = Shared(Glow(-300, 200), Glow(400, 100, .8));
        var known = Array.ConvertAll(Window.Distance, static r => r is > 20 and < 24);

        NebulaUnderGlare.Read([new float[Side * Side]], known, shared, Window, [1], FromPx, times: null, TestContext.Current.CancellationToken).ShouldBeNull();
    }

    [Theory]
    [InlineData(20)]
    [InlineData(75)]
    [InlineData(140)]
    public void ANebulasTextureSaysWhichWayItsWispsRun(double degrees)
    {
        // Waves of every phase, three times as long along the wisps as across them.
        var (rng, turn) = (new Random(17), double.DegreesToRadians(degrees));
        var (sin, cos) = Math.SinCos(turn);
        var waves = Enumerable.Range(0, 60).Select(_ => (Along: StarInjection.Gaussian(rng) / 45, Across: StarInjection.Gaussian(rng) / 15, Phase: rng.NextDouble() * 2 * Math.PI)).ToArray();
        var photo = Draw((dx, dy, _) =>
        {
            var (along, across) = ((dx * cos) + (dy * sin), (dy * cos) - (dx * sin));
            return 12 * Math.Sqrt(2.0 / waves.Length) * waves.Sum(wave => Math.Cos((along * wave.Along) + (across * wave.Across) + wave.Phase));
        }, seed: 6);

        var texture = NebulaTexture.Read([photo], Array.ConvertAll(photo, static _ => true), Window);

        output.WriteLine(texture.ToString());
        Math.Abs(Math.IEEERemainder(texture.Turn - turn, Math.PI)).ShouldBeLessThan(double.DegreesToRadians(16));
        (texture.AlongPx / texture.AcrossPx).ShouldBeInRange(2, 6);
        texture.HeightOf(0).ShouldBeInRange(6, 24);
    }

    [Fact]
    public void ANebulasColoursGoTogetherInItsTexture()
    {
        var rng = new Random(18);
        var waves = Enumerable.Range(0, 60).Select(_ => (X: StarInjection.Gaussian(rng) / 30, Y: StarInjection.Gaussian(rng) / 30, Phase: rng.NextDouble() * 2 * Math.PI)).ToArray();
        double Nebula(double dx, double dy) => Math.Sqrt(2.0 / waves.Length) * waves.Sum(wave => Math.Cos((dx * wave.X) + (dy * wave.Y) + wave.Phase));
        // Red shines where the others are dark, as hydrogen beside a cloud that throws starlight back.
        double[] heights = [-5, 10, 12];
        var photo = heights.Select((height, c) => Draw((dx, dy, _) => Sky + (height * Nebula(dx, dy)), seed: 30 + c)).ToArray();

        var texture = NebulaTexture.Read(photo, Array.ConvertAll(photo[0], static _ => true), Window);

        for (var c = 0; c < heights.Length; c++)
        {
            for (var d = 0; d < c; d++)
            {
                var alike = texture.Together[c][d] / (texture.HeightOf(c) * texture.HeightOf(d));
                alike.ShouldBe(Math.Sign(heights[c] * heights[d]), .05);
            }
        }
        (texture.HeightOf(1) / texture.HeightOf(2)).ShouldBe(10.0 / 12, .05);
        (texture.HeightOf(0) / texture.HeightOf(1)).ShouldBe(.5, .05);
    }

    [Fact]
    public void ASkyWithoutANebulaHasNoTextureOverItsNoise()
    {
        var photo = Draw(static (_, _, _) => Sky, seed: 7);

        NebulaTexture.Read([photo], Array.ConvertAll(photo, static _ => true), Window).HeightOf(0).ShouldBe(1, .2);
        NebulaTexture.Read([photo], new bool[photo.Length], Window).HeightOf(0).ShouldBe(1, "nothing to read");
    }

    [Fact]
    public void TheGiantsNearAPlaceSayMoreOfItsGlow()
    {
        // A telescope whose stars have their lobes one way on the photo's left and the other way on its right.
        GiantGlow[] giants = [Glow(100, 200, 1, .08, 0), Glow(150, 900, .9, .08, 0), Glow(3700, 300, .8, .08, Math.PI), Glow(3800, 800, .7, .08, Math.PI), Glow(3600, 500, .6, .08, Math.PI)];

        double LobeAt(double x) => (SharedGlow.From(giants, x, 500, 2100) is { } glow ? glow.LightAt(0, 30, 0) / glow.RoundAt(0, 30) : double.NaN) - 1;

        LobeAt(120).ShouldBe(.08, .01, "though three of the five are on the right");
        LobeAt(3700).ShouldBe(-.08, .01);
    }

    [Fact]
    public void ALineThatOneStarAloneHasIsNoSpiderSpike()
    {
        // Alcyone has two arms on a photo of the Pleiades whose telescope has no spider, and every star with a nebula was given them.
        var (cross, other) = (((.3, .3 + Math.PI), (1.87, 1.87 + Math.PI)), (1.1, 1.1 + Math.PI));
        Shared(Glow(0, 0, 1, 0, 0, other), Glow(9, 0), Glow(0, 9), Glow(9, 9)).Spikes.ShouldBeEmpty();
        Shared(Glow(0, 0, 1, 0, 0, other), Glow(9, 0)).Spikes.ShouldBeEmpty("one of two");
        // A spider's cross is in all that are bright enough to show it, here three of four; the odd line of one of them is not.
        Shared(Glow(0, 0, 1, 0, 0, cross.Item1, cross.Item2, other), Glow(9, 0, .8, 0, 0, cross.Item2, cross.Item1), Glow(0, 9, .5, 0, 0, cross.Item1, cross.Item2), Glow(9, 9, .2))
            .Spikes.ShouldBe([cross.Item1, cross.Item2]);
        // The two ends of one line may be given either way round.
        Shared(Glow(0, 0, 1, 0, 0, (.3, .3 + Math.PI)), Glow(9, 0, 1, 0, 0, (.31 + Math.PI, .31))).Spikes.Length.ShouldBe(1);
    }
}

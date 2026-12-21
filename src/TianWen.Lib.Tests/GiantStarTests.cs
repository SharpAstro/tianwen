using Shouldly;
using System;
using System.Collections.Immutable;
using System.Linq;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// #2292's giant saturated stars (<see cref="GiantStarDraw"/>, <c>dataset degrade --giant-stars</c>): a flat top as wide as the
/// Pleiads our remover leaves whole, a shoulder past it and a far wing out past the measured halo's reach, drawn from a stream of
/// its own.
/// </summary>
[Collection("Imaging")]
public class GiantStarTests
{
    /// <summary>
    /// The owner, 2026-12-21, of board draws whose giants were up to 15 times wider than any star of their frame: "row 2 and 4
    /// look like supernovas". Held to a session, a giant's tops run from the session's largest real top to the factor times it,
    /// never under the 2 px a giant takes nor over 64; every other setting of the draw is kept; and every top drawn lies inside.
    /// </summary>
    [Theory]
    [InlineData(2.4, 1.5, 2.4, 3.6)]
    [InlineData(1.5, 1.5, 2.0, 2.25)]
    [InlineData(7.1, 1.0, 7.1, 7.1)]
    [InlineData(50.0, 1.5, 50.0, 64.0)]
    public void HeldToASessionAGiantsTopsAreThatSessionsOwn(double sessionTop, double factor, double min, double max)
    {
        var draw = new GiantStarDraw(0.03)
        {
            AureoleBetaRange = (1.0, 1.8), AureoleAt3TopRange = (0.001, 0.02), OnFaintestBackground = true, Chromatic = true, Pedestal = true,
        };
        var held = draw.WithinSession(sessionTop, factor);
        held.MinTopPx.ShouldBe(min, 1e-12);
        held.MaxTopPx.ShouldBe(max, 1e-12);
        held.Share.ShouldBe(draw.Share);
        held.AureoleBetaRange.ShouldBe(draw.AureoleBetaRange);
        held.AureoleAt3TopRange.ShouldBe(draw.AureoleAt3TopRange);
        (held.OnFaintestBackground, held.OnBrightestBackground, held.BesideBurnt, held.Chromatic, held.Pedestal).ShouldBe((true, false, false, true, true));
        var rng = new Random(7);
        for (var i = 0; i < 2000; i++)
        {
            held.DrawShape(rng).TopPx.ShouldBeInRange(min - 1e-9, max + 1e-9);
        }
        Should.Throw<ArgumentOutOfRangeException>(() => draw.WithinSession(sessionTop, 0.9));
        Should.Throw<ArgumentOutOfRangeException>(() => draw.WithinSession(0.0, factor));
        held.SpikesFromTheirTop.ShouldBeTrue();
        draw.SpikesFromTheirTop.ShouldBeFalse();
    }

    /// <summary>
    /// #2879: a giant held to a session of small stars carries the session's spikes only as a drawn saturated star of its top
    /// would, from <see cref="StarSpikeDraw.MinTopPx"/>: on HD 76358 2026-01-05 the held giants (2.0 to 2.4 px tops) threw 18-ray
    /// starbursts 3 to 14 times the real target star's. The same numbers on a giant not held, or held to a big star's top, carry
    /// them as before.
    /// </summary>
    [Fact]
    public void AGiantHeldUnderTheSpikedTopCarriesNoSpikes()
    {
        var spikes = new StarSpikeDraw(0.3, PsfFwhmPx: 2.5) { LineCount = 9 };
        ReadOnlySpan<double> u = [0.5, 0.5, 0.5, 0.5, 0.5, 0.5, 0.0];
        var plain = new GiantStarDraw(1.0);
        var small = plain.WithinSession(2.0);
        var big = plain.WithinSession(7.1);
        var rng = new Random(11);
        for (var i = 0; i < 50; i++)
        {
            var smallShape = small.DrawShape(rng);
            smallShape.TopPx.ShouldBeLessThan(StarSpikeDraw.MinTopPx);
            small.LookedProfiles(smallShape, 3, 1, 0.01, spikes, u).ShouldAllBe(static p => p.Spikes.IsNone, "a 2 to 3 px top carries no spikes");
            plain.LookedProfiles(smallShape, 3, 1, 0.01, spikes, u).ShouldAllBe(static p => !p.Spikes.IsNone, "the same top on a draw not held carries them");
            var bigShape = big.DrawShape(rng);
            big.LookedProfiles(bigShape, 3, 1, 0.01, spikes, u).ShouldAllBe(static p => !p.Spikes.IsNone, "a big star's top carries them");

            var besideSmall = small.ForBurntCore();
            besideSmall.SpikesFromTheirTop.ShouldBeTrue();
            var besideSmallShape = besideSmall.DrawShape(rng);
            besideSmallShape.TopPx.ShouldBeLessThan(StarSpikeDraw.MinTopPx);
            besideSmall.LookedProfiles(besideSmallShape, 3, 1, 0.01, spikes, u).ShouldAllBe(static p => p.Spikes.IsNone, "the star beside a burnt core on a held small session carries no spikes");
            var besideBig = big.ForBurntCore();
            besideBig.LookedProfiles(besideBig.DrawShape(rng), 3, 1, 0.01, spikes, u).ShouldAllBe(static p => !p.Spikes.IsNone, "beside a burnt core at a big top it carries them");
        }
        plain.ForBurntCore().SpikesFromTheirTop.ShouldBeFalse();
    }

    private const int Size = 256;
    private const float Sky = 0.05f;

    private static float[][] Flat(int channels) => [.. Enumerable.Range(0, channels).Select(static _ => Enumerable.Repeat(Sky, Size * Size).ToArray())];

    // The brightest channel's radius where the rendered light first falls under 99 % of the clip above the sky, read along +x.
    private static double TopAlongX(float[] plane, InjectedStar star, double clip)
    {
        var y = (int)Math.Round(star.Y);
        var x0 = (int)Math.Round(star.X);
        for (var x = x0; x < Size; x++)
        {
            if (plane[(y * Size) + x] < Sky + (0.99 * (clip - Sky)))
            {
                return x - star.X;
            }
        }
        return double.PositiveInfinity;
    }

    [Theory]
    [InlineData("0.25", 0.25, GiantStarDraw.DefaultMinTopPx, GiantStarDraw.DefaultMaxTopPx)]
    [InlineData("1,10,30", 1.0, 10.0, 30.0)]
    [InlineData(" 0.5 , 8 , 8 ", 0.5, 8.0, 8.0)]
    [InlineData("0", 0.0, GiantStarDraw.DefaultMinTopPx, GiantStarDraw.DefaultMaxTopPx)]
    public void ParseReadsTheShareAndTheTopRadii(string text, double share, double min, double max)
    {
        var draw = GiantStarDraw.TryParse(text).ShouldNotBeNull();
        (draw.Share, draw.MinTopPx, draw.MaxTopPx).ShouldBe((share, min, max));
    }

    [Theory]
    [InlineData("-0.1")]
    [InlineData("1.5")]
    [InlineData("0.5,10")]
    [InlineData("0.5,20,10")]
    [InlineData("0.5,1,10")]
    [InlineData("0.5,10,80")]
    [InlineData("half")]
    public void ParseRefusesWhatIsNoDraw(string text) => GiantStarDraw.TryParse(text).ShouldBeNull();

    [Fact]
    public void AShapeFallsToTheClipAtItsTopAndItsAureoleIsWhatItWasDrawnAt()
    {
        var rng = new Random(11);
        var draw = new GiantStarDraw(1.0);
        for (var i = 0; i < 200; i++)
        {
            var shape = draw.DrawShape(rng);
            shape.TopPx.ShouldBeInRange(GiantStarDraw.DefaultMinTopPx, GiantStarDraw.DefaultMaxTopPx);
            shape.CoreScale.ShouldBeInRange(GiantStarDraw.MinCoreScale, GiantStarDraw.MaxCoreScale);
            shape.CoreBeta.ShouldBeInRange(GiantStarDraw.MinCoreBeta, GiantStarDraw.MaxCoreBeta);
            shape.AureoleBeta.ShouldBeInRange(GiantStarDraw.MinAureoleBeta, GiantStarDraw.MaxAureoleBeta);
            shape.AureoleAt3Top.ShouldBeInRange(GiantStarDraw.MinAureoleAt3Top, GiantStarDraw.MaxAureoleAt3Top);
            shape.AureoleFraction.ShouldBeGreaterThan(0.0);

            // The profile the injector draws (the shoulder's Moffat and the aureole as its outer halo) is the shape's light.
            var profile = shape.Profile;
            var atTop = shape.LightAt(shape.TopPx);
            foreach (var r in new[] { 0.0, 1.0, 0.5 * shape.TopPx, shape.TopPx, 60.0, 127.5, 200.0, 340.0 })
            {
                (profile.At(r, 0.0) + profile.Outer.AtRadius(r)).ShouldBe(shape.LightAt(r), 1e-12 * shape.LightAt(0.0), $"r {r}");
            }
            // And it reaches past the 128 px every other star stops at, above a noise floor of a millionth of the clip.
            profile.RadiusAtFraction(1e-6 * atTop).ShouldBeGreaterThan(StarInjection.MaxRadiusPx);
            // The aureole's own light at three top radii is the drawn share of the light at the top.
            (shape.AureoleAt(3.0 * shape.TopPx) / atTop).ShouldBe(shape.AureoleAt3Top, 1e-9);
            // It falls: past the top every ring is dimmer than the one inside it.
            shape.LightAt(1.5 * shape.TopPx).ShouldBeLessThan(atTop);
            shape.LightAt(4.0 * shape.TopPx).ShouldBeLessThan(shape.LightAt(2.0 * shape.TopPx));
        }
    }

    [Theory]
    [InlineData(1, 8.0)]
    [InlineData(2, 14.0)]
    [InlineData(3, 22.0)]
    public void ARenderedGiantIsFlatOutToItsTopAndItsWingReachesPastTheMeasuredHalo(int seed, double top)
    {
        var draw = new GiantStarDraw(1.0, top, top);
        var below = Flat(3);
        ImmutableArray<double> clips = [0.9, 0.85, 0.95];
        var star = draw.Draw(new Random(seed), Size, below, null, [0.4, 1.0, 0.7], clips).ShouldNotBeNull();
        star.Saturated.ShouldBeTrue();
        star.ClipLevels.ShouldBe(clips, "every channel takes a level, so it clips wherever its light passes it");
        star.Amplitudes[1].ShouldBeGreaterThan(star.Amplitudes[2]);
        star.Amplitudes[2].ShouldBeGreaterThan(star.Amplitudes[0], "the colour is the source star's");
        star.X.ShouldBeInRange(GiantStarDraw.EdgeMarginPx, Size - GiantStarDraw.EdgeMarginPx);
        star.Y.ShouldBeInRange(GiantStarDraw.EdgeMarginPx, Size - GiantStarDraw.EdgeMarginPx);

        // A floor far under any wing here, so what is read is the profile and not where the render stops for the noise.
        var floors = new double[] { 1e-9, 1e-9, 1e-9 };
        var render = StarInjection.Render(below, Size, Size, null, [star], floors, new Random(5));
        // The brightest channel (green) is flat at its clip out to the drawn top, within the virtual subs' scatter of a pixel.
        TopAlongX(render.Planes[1], star, clips[1]).ShouldBe(top, 1.5);
        // The centre is the clip in every channel: a giant's top is white whatever its colour.
        var centre = ((int)Math.Round(star.Y) * Size) + (int)Math.Round(star.X);
        for (var c = 0; c < 3; c++)
        {
            render.Planes[c][centre].ShouldBe((float)clips[c], 1e-5f);
        }
        // The far wing stands above the sky well past the 45 px the measured saturated stars' halos end at
        // (InjectionPopulation.PlateHaloReachPx), on the side the tile holds.
        var farX = star.X < Size / 2 ? (int)Math.Round(star.X) + 60 : (int)Math.Round(star.X) - 60;
        var far = render.Planes[1][((int)Math.Round(star.Y) * Size) + farX] - Sky;
        far.ShouldBeGreaterThan(1e-5f * (float)(clips[1] - Sky));
        far.ShouldBeLessThan(0.25f * (float)(clips[1] - Sky), "and it has fallen far under the clip");
        // No edge: along the row and along the diagonal to the tile's farthest corner, the light falls from 60 px out to the
        // tile's edge, never to the sky, and never by more over 2 px than a wing falling as r^-10 (the steepest shoulder) does
        // there, about 20 % at 90 px. A first version cut the wing at the render's 128 px (a hard-edged disc) and a second
        // rolled it off from 96 to 127 px (a softer disc, still an edge no real star has).
        var cornerX = star.X < Size / 2 ? Size - 1 : 0;
        var cornerY = star.Y < Size / 2 ? Size - 1 : 0;
        var (sx, sy) = ((double)Math.Sign(cornerX - star.X), (double)Math.Sign(cornerY - star.Y));
        foreach (var (ux, uy) in new[] { (sx, 0.0), (sx / Math.Sqrt(2.0), sy / Math.Sqrt(2.0)) })
        {
            var previous = double.NaN;
            for (var d = 60; ; d += 2)
            {
                var x = (int)Math.Round(star.X + (ux * d));
                var y = (int)Math.Round(star.Y + (uy * d));
                if (x < 0 || x >= Size || y < 0 || y >= Size)
                {
                    break;
                }
                var v = render.Planes[1][(y * Size) + x] - Sky;
                v.ShouldBeGreaterThan(0f, $"{d} px out: the wing reaches the tile's edge");
                if (double.IsFinite(previous) && d >= 90)
                {
                    // 0.7, not 0.8: a sample's pixel lies up to 0.7 px off its radius, so two neighbours can be 2.7 px apart.
                    (v / previous).ShouldBeGreaterThan(0.7, $"{d} px out: no step");
                }
                previous = v;
            }
        }
    }

    [Fact]
    public void TheDrawTakesTheSameNumbersFromItsStreamWhateverItDraws()
    {
        var below = Flat(1);
        var always = new GiantStarDraw(1.0);
        var never = new GiantStarDraw(1e-12);
        var a = new Random(42);
        var b = new Random(42);
        always.Draw(a, Size, below, null, [1.0], [0.9]).ShouldNotBeNull();
        never.Draw(b, Size, below, null, [1.0], [0.9]).ShouldBeNull();
        a.NextDouble().ShouldBe(b.NextDouble(), "a held and an unheld giant leave the stream at the same place");
    }

    [Fact]
    public void TheSameSeedDrawsTheSameGiantAndAnAbsentCentreIsNotTaken()
    {
        var below = Flat(1);
        var draw = new GiantStarDraw(1.0);
        var first = draw.Draw(new Random(7), Size, below, null, [1.0], [0.9]).ShouldNotBeNull();
        var again = draw.Draw(new Random(7), Size, below, null, [1.0], [0.9]).ShouldNotBeNull();
        (again.X, again.Y, again.Amplitudes[0]).ShouldBe((first.X, first.Y, first.Amplitudes[0]));

        // Every pixel absent: no place holds the giant, so the draw gains none.
        var absent = new BitMatrix(Size, Size);
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                absent[y, x] = true;
            }
        }
        draw.Draw(new Random(7), Size, below, absent, [1.0], [0.9]).ShouldBeNull();
        // A clip that does not stand above the background draws none either.
        draw.Draw(new Random(7), Size, below, null, [1.0], [Sky]).ShouldBeNull();
    }

    [Theory]
    [InlineData("1.0,1.8,0.001,0.02", 1.0, 1.8, 0.001, 0.02)]
    [InlineData("0.5, 1.3, 0.001, 0.08", 0.5, 1.3, 0.001, 0.08)]
    public void TheAureoleRangesParse(string text, double betaMin, double betaMax, double at3Min, double at3Max)
    {
        var parsed = GiantStarDraw.TryParseAureole(text).ShouldNotBeNull();
        parsed.Beta.ShouldBe((betaMin, betaMax));
        parsed.At3.ShouldBe((at3Min, at3Max));
    }

    [Theory]
    [InlineData("1.0,1.8,0.001")]
    [InlineData("1.8,1.0,0.001,0.02")]
    [InlineData("1.0,1.8,0.02,0.001")]
    [InlineData("0,1.8,0.001,0.02")]
    [InlineData("1.0,1.8,0.001,1.0")]
    [InlineData("a,b,c,d")]
    public void TheAureoleRefusesWhatIsNoRange(string text) => GiantStarDraw.TryParseAureole(text).ShouldBeNull();

    /// <summary>R11's ranges are the ones drawn, and the shape takes the same numbers of the stream as R10's: a draw of the
    /// default ranges and one of R11's leave the stream at the same place and differ only in the aureole.</summary>
    [Fact]
    public void TheAureoleRangesAreTheOnesDrawnFromTheSameNumbers()
    {
        var r10 = new GiantStarDraw(1.0);
        var r11 = r10 with { AureoleBetaRange = (1.0, 1.8), AureoleAt3TopRange = (0.001, 0.02) };
        var a = new Random(5);
        var b = new Random(5);
        for (var i = 0; i < 500; i++)
        {
            var old = r10.DrawShape(a);
            var shape = r11.DrawShape(b);
            (shape.TopPx, shape.CoreScale, shape.CoreBeta).ShouldBe((old.TopPx, old.CoreScale, old.CoreBeta));
            shape.AureoleBeta.ShouldBeInRange(1.0, 1.8);
            shape.AureoleAt3Top.ShouldBeInRange(0.001, 0.02);
        }
        a.NextDouble().ShouldBe(b.NextDouble());
    }

    /// <summary>With <see cref="GiantStarDraw.OnBrightestBackground"/> the giant stands where the background is brightest among
    /// its tries (here a bright half of the tile), not at the first try, and the draw leaves the stream where the plain draw does.</summary>
    [Fact]
    public void AGiantOnTheBrightestBackgroundStandsInTheBrightHalfAndTakesTheSameNumbers()
    {
        // The right half of the tile holds a nebula at three times the sky.
        var below = Flat(1);
        for (var y = 0; y < Size; y++)
        {
            for (var x = Size / 2; x < Size; x++)
            {
                below[0][(y * Size) + x] = 3 * Sky;
            }
        }
        var plain = new GiantStarDraw(1.0);
        var onNebula = plain with { OnBrightestBackground = true };
        var inTheNebula = 0;
        for (var seed = 0; seed < 50; seed++)
        {
            var a = new Random(seed);
            var b = new Random(seed);
            plain.Draw(a, Size, below, null, [1.0], [0.9]).ShouldNotBeNull();
            var star = onNebula.Draw(b, Size, below, null, [1.0], [0.9]).ShouldNotBeNull();
            a.NextDouble().ShouldBe(b.NextDouble(), "the placement reads the same tries");
            if (star.X >= Size / 2)
            {
                inTheNebula++;
            }
        }
        // Eight tries miss the bright half only with probability 1/256 each draw.
        inTheNebula.ShouldBeGreaterThanOrEqualTo(48);
    }

    /// <summary>Ground above half the clip (a burnt core the truth keeps) is never a giant's place: in a tile whose left third
    /// stands at two thirds of the clip and whose middle third holds a nebula under half of it, the giant stands in the nebula
    /// and never on the near-clipped third.</summary>
    [Fact]
    public void AGiantOnTheBrightestBackgroundNeverStandsOnGroundOverHalfItsClip()
    {
        const double clip = 0.9;
        var below = Flat(1);
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size / 3; x++)
            {
                below[0][(y * Size) + x] = (float)(clip * 2 / 3);
            }
            for (var x = Size / 3; x < 2 * Size / 3; x++)
            {
                below[0][(y * Size) + x] = 3 * Sky;
            }
        }
        var onNebula = new GiantStarDraw(1.0) { OnBrightestBackground = true };
        var inTheNebula = 0;
        for (var seed = 0; seed < 50; seed++)
        {
            var star = onNebula.Draw(new Random(seed), Size, below, null, [1.0], [clip]);
            if (star is null)
            {
                continue;
            }
            (star.X >= Size / 3.0).ShouldBeTrue($"seed {seed}: a giant stood on the near-clipped third at x {star.X:F0}");
            if (star.X < 2 * Size / 3.0)
            {
                inTheNebula++;
            }
        }
        inTheNebula.ShouldBeGreaterThanOrEqualTo(40);
    }

    /// <summary>With the option, a giant never stands inside the keep-out disc (the draw's burnt core), however bright the
    /// ground there; without it the disc is not read, so R10's draws are what they were.</summary>
    [Fact]
    public void AGiantOnTheBrightestBackgroundKeepsOutOfTheBurntCore()
    {
        // A bright core in the middle under half the clip, the rest a dimmer nebula.
        var below = Flat(1);
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var r = Math.Sqrt(((x - 128.0) * (x - 128.0)) + ((y - 128.0) * (y - 128.0)));
                below[0][(y * Size) + x] = r < 60 ? 0.4f : 2 * Sky;
            }
        }
        (double X, double Y, double RadiusPx)[] keepOut = [(128.0, 128.0, 80.0)];
        var plain = new GiantStarDraw(1.0);
        var onNebula = plain with { OnBrightestBackground = true };
        var landedInTheDiscWithoutIt = 0;
        for (var seed = 0; seed < 50; seed++)
        {
            // The control: the same seed without the keep-out stands in the disc (the brightest ground is the core).
            var free = onNebula.Draw(new Random(seed), Size, below, null, [1.0], [0.9]);
            if (free is not null && Math.Sqrt(((free.X - 128) * (free.X - 128)) + ((free.Y - 128) * (free.Y - 128))) < 80.0)
            {
                landedInTheDiscWithoutIt++;
            }
            var star = onNebula.Draw(new Random(seed), Size, below, null, [1.0], [0.9], keepOut);
            if (star is not null)
            {
                Math.Sqrt(((star.X - 128) * (star.X - 128)) + ((star.Y - 128) * (star.Y - 128))).ShouldBeGreaterThanOrEqualTo(80.0, $"seed {seed}");
            }
            var a = plain.Draw(new Random(seed), Size, below, null, [1.0], [0.9], keepOut);
            var b = plain.Draw(new Random(seed), Size, below, null, [1.0], [0.9]);
            (a?.X, a?.Y).ShouldBe((b?.X, b?.Y), "without the option the disc is not read");
        }
        landedInTheDiscWithoutIt.ShouldBeGreaterThan(10, "the keep-out is what moves the giants: without it many stand in the core");
    }

    /// <summary>#2739: the star beside a burnt core keeps off the keep-out discs and off ground over half its clip with no placement
    /// option, is held at any share, and reads the same numbers of the stream whether or not it finds a place.</summary>
    [Fact]
    public void TheStarBesideABurntCoreKeepsOffTheDiscsAndOverBrightGroundWhateverThePlacement()
    {
        var below = Flat(1);
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                below[0][(y * Size) + x] = x < 40 ? 0.8f : 2 * Sky;
            }
        }
        (double X, double Y, double RadiusPx)[] keepOut = [(128.0, 128.0, 70.0)];
        var beside = new GiantStarDraw(0.0).ForBurntCore();
        beside.BesideBurnt.ShouldBeTrue();
        beside.Share.ShouldBe(1.0);
        var held = 0;
        for (var seed = 0; seed < 50; seed++)
        {
            var star = beside.Draw(new Random(seed), Size, below, null, [1.0], [0.9], keepOut);
            if (star is null)
            {
                continue;
            }
            held++;
            Math.Sqrt(((star.X - 128) * (star.X - 128)) + ((star.Y - 128) * (star.Y - 128))).ShouldBeGreaterThanOrEqualTo(70.0, $"seed {seed}");
            star.X.ShouldBeGreaterThanOrEqualTo(39.5, $"seed {seed}: ground over half the clip (0.8 of 0.9) is no place (the pixel is the rounded one)");
            star.Saturated.ShouldBeTrue();
            star.TopPx.ShouldNotBeNull();
        }
        held.ShouldBeGreaterThan(10);

        // A plain giant of the same shape does not read the disc, so its places differ: the keep-out is the star's own rule.
        var plain = new GiantStarDraw(1.0);
        Enumerable.Range(0, 50).Count(seed => plain.Draw(new Random(seed), Size, below, null, [1.0], [0.9], keepOut) is { } g
            && Math.Sqrt(((g.X - 128) * (g.X - 128)) + ((g.Y - 128) * (g.Y - 128))) < 70.0).ShouldBeGreaterThan(0);

        // Held or not, the stream is read in full.
        var a = new Random(5);
        var b = new Random(5);
        beside.Draw(a, Size, below, null, [1.0], [0.9], keepOut);
        beside.Draw(b, Size, below, null, [1.0], [0.9], [(128.0, 128.0, 1000.0)]);
        a.NextDouble().ShouldBe(b.NextDouble());
    }

    /// <summary>A tile whose every ground is over half the clip has no place for a giant: the draw gives none, and reads the same
    /// numbers of the stream as a draw that places one.</summary>
    [Fact]
    public void AGiantOnTheBrightestBackgroundWithNoGroundUnderHalfItsClipDrawsNone()
    {
        var below = Flat(1);
        Array.Fill(below[0], 0.8f);
        var onNebula = new GiantStarDraw(1.0) { OnBrightestBackground = true };
        var plain = new GiantStarDraw(1.0);
        for (var seed = 0; seed < 20; seed++)
        {
            var a = new Random(seed);
            var b = new Random(seed);
            onNebula.Draw(a, Size, below, null, [1.0], [0.9]).ShouldBeNull($"seed {seed}");
            plain.Draw(b, Size, below, null, [1.0], [0.9]);
            a.NextDouble().ShouldBe(b.NextDouble(), "the stream is read in full");
        }
    }
}

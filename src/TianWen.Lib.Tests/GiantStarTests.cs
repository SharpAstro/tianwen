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
    public void ParseReadsTheShareAndTheTopRadii(string text, double share, double min, double max)
    {
        var draw = GiantStarDraw.TryParse(text).ShouldNotBeNull();
        (draw.Share, draw.MinTopPx, draw.MaxTopPx).ShouldBe((share, min, max));
    }

    [Theory]
    [InlineData("0")]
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

            // The profile the injector draws (the shoulder's Moffat and the table under it) is the shape's light, at every
            // whole radius the table holds, to its float precision.
            var profile = shape.Profile;
            var atTop = shape.LightAt(shape.TopPx);
            foreach (var r in new[] { 0, 1, 3, 10, 30, 60, 95, 100, 110, 120 })
            {
                (profile.At(r, 0.0) + profile.Outer.AtRadius(r)).ShouldBe(shape.LightAt(r), (1e-6 * shape.LightAt(r)) + (1e-7 * atTop), $"r {r}");
            }
            // Rolled off: nothing from the reach on, out past the farthest pixel a render reaches.
            for (var r = (double)GiantShape.ReachPx; r <= StarInjection.MaxRadiusPx + 1; r += 0.5)
            {
                Math.Abs(profile.At(r, 0.0) + profile.Outer.AtRadius(r)).ShouldBeLessThan(1e-5 * atTop, $"r {r}");
            }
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

        var floors = new double[] { 1e-6, 1e-6, 1e-6 };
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
        // No rim: along the row, on the side the tile holds most of, the light only falls from 90 px out, and from the
        // reach on nothing is drawn (a first version cut a bright aureole at the render's 128 px as a hard-edged disc).
        var row = (int)Math.Round(star.Y) * Size;
        var step = star.X < Size / 2 ? 1 : -1;
        var previous = float.PositiveInfinity;
        for (var d = 90; d < Size; d++)
        {
            var x = (int)Math.Round(star.X) + (step * d);
            if (x < 0 || x >= Size)
            {
                break;
            }
            var v = render.Planes[1][row + x];
            v.ShouldBeLessThanOrEqualTo(previous + 1e-7f, $"{d} px out");
            // Two pixels past the reach, so no virtual sub's offset centre (a quarter pixel's scatter) still reaches it.
            if (Math.Abs(x - star.X) >= GiantShape.ReachPx + 2)
            {
                v.ShouldBe(Sky, 1e-6f * (float)(clips[1] - Sky), $"{d} px out, past the reach");
            }
            previous = v;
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
}

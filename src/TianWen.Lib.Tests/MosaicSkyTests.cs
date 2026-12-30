using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Mosaics of a round sky through a real lens: from the stars alone, and the plate solution of one light, every light of every panel lies on the canvas where the sky has it.
/// </summary>
public class MosaicSkyTests(ITestOutputHelper output)
{
    private const int Side = 3008;
    private const double Middle = (Side - 1) / 2.0;

    /// <summary>
    /// Seven panels, one in the middle, that share a quarter with it: at 135 mm they lie 4 degrees apart, and by a shift, a turn and a scale a far corner would be 20 pixels off. Then with a lens that
    /// draws the corners 0.3 % farther out, and with a long one.
    /// </summary>
    [Theory]
    [InlineData(135.0, 0.0, 1)]
    [InlineData(135.0, 0.003, 2)]
    [InlineData(800.0, 0.0005, 3)]
    public async Task OnePlateSolutionPlacesARingOfPanels(double focalLength, double bend, int seed)
    {
        var night = new Night(focalLength, bend, seed, [(0, 0), (0.75, 0), (0.375, 0.72), (-0.375, 0.72), (-0.75, 0), (-0.375, -0.72), (0.375, -0.72)]);
        night.Take(5);

        var (worst, middle) = await night.OffAsync(output);

        worst.ShouldBeLessThan(0.2);
        middle.ShouldBeLessThan(0.05);
    }

    /// <summary>In a grid of twenty the far panels are three steps from the middle, and what each step is off does not add up: each panel lies on all that it touches.</summary>
    [Fact]
    public async Task PanelsFarFromTheMiddleLieAsWellAsTheNearOnes()
    {
        var night = new Night(200.0, 0.001, 4, [.. Enumerable.Range(0, 20).Select(static i => (0.78 * ((i % 5) - 2), 0.78 * ((i / 5) - 1.5)))]);
        night.Take(3);

        var (worst, middle) = await night.OffAsync(output);

        worst.ShouldBeLessThan(0.25);
        middle.ShouldBeLessThan(0.08);
    }

    /// <summary>A panel that touches no other has the place that its own plate solution gives it.</summary>
    [Fact]
    public async Task APanelThatStandsAloneLiesWhereItsPlateSolutionSays()
    {
        var night = new Night(135.0, 0.002, 5, [(0, 0), (0.75, 0), (2.2, 0.3)]);
        night.Take(4);

        var (worst, _) = await night.OffAsync(output);

        worst.ShouldBeLessThan(0.2);
        night.Solved.ShouldBe(2);
    }

    /// <summary>The canvas is flat about the middle of the middle light, with its scale and turn, and holds all of every light and little more.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheCanvasHoldsEveryLightAndLiesAsTheMiddleOne(bool mirrored)
    {
        var camera = new Camera(135.0, 0.003);
        var middle = camera.Pointed(8.58, -45.2, 0.7, mirrored);
        WCS[] lights = [middle, camera.Pointed(8.9, -46.9, 0.71, mirrored), camera.Pointed(8.3, -43.0, 0.7 + Math.PI, mirrored)];

        var (canvas, width, height) = MosaicSky.Canvas(middle, lights, Side, Side).ShouldNotBeNull();

        canvas.HasSip.ShouldBeFalse();
        canvas.PixelScaleArcsec.ShouldBe(middle.PixelScaleArcsec, 1e-6 * middle.PixelScaleArcsec);
        var (least, most) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
        for (var i = 0; i < lights.Length; i++)
        {
            var place = MosaicSky.On(canvas, lights[i], Side, Side).ShouldNotBeNull();
            foreach (var corner in (ReadOnlySpan<(int X, int Y)>)[(0, 0), (Side - 1, 0), (0, Side - 1), (Side - 1, Side - 1)])
            {
                var at = Vector2.Transform(new Vector2(corner.X, corner.Y), place.Of(corner.X, corner.Y).ToCanvas);
                (least, most) = (Vector2.Min(least, at), Vector2.Max(most, at));
            }
            if (i == 0)
            {
                // Neither turned nor scaled on it.
                place.Whole.M11.ShouldBe(1f, 1e-4f);
                place.Whole.M12.ShouldBe(0f, 1e-4f);
                place.Whole.M21.ShouldBe(0f, 1e-4f);
                place.Whole.M22.ShouldBe(1f, 1e-4f);
            }
        }
        least.X.ShouldBeInRange(-0.5f, 40f);
        least.Y.ShouldBeInRange(-0.5f, 40f);
        most.X.ShouldBeInRange(width - 41f, width - 0.5f);
        most.Y.ShouldBeInRange(height - 41f, height - 0.5f);
    }

    /// <summary>A light on the other side of the sky has no place on the canvas of this one, so there is none for both.</summary>
    [Fact]
    public void ThereIsNoCanvasForHalfOfTheSky()
    {
        var camera = new Camera(135.0, 0.0);

        MosaicSky.Canvas(camera.Pointed(8.58, -45.2, 0, false), [camera.Pointed(8.58, -45.2, 0, false), camera.Pointed(20.6, 45.0, 0, false)], Side, Side).ShouldBeNull();
    }

    /// <summary>A lens and a sensor of <see cref="Side"/> pixels of 3.76 um: a place that the lens draws at r from the middle lies at r (1 + bend r^2), r in half sides.</summary>
    private sealed class Camera(double focalLength, double bend)
    {
        public double DegreesPerPixel { get; } = double.RadiansToDegrees(0.00376 / focalLength);

        public WCS Pointed(double ra, double dec, double turned, bool mirrored)
        {
            var (sin, cos) = Math.SinCos(turned);
            var parity = mirrored ? -1 : 1;
            var wcs = new WCS(ra, dec)
            {
                CRPix1 = Middle, CRPix2 = Middle,
                CD1_1 = -DegreesPerPixel * cos * parity, CD1_2 = DegreesPerPixel * sin, CD2_1 = DegreesPerPixel * sin * parity, CD2_2 = DegreesPerPixel * cos,
            };
            if (bend == 0)
            {
                return wcs;
            }
            var k = bend / (Side * Side / 4.0);
            var (a, b) = (new double[4, 4], new double[4, 4]);
            (a[3, 0], a[1, 2], b[0, 3], b[2, 1]) = (k, k, k, k);
            return wcs with { SipA = a, SipB = b, SipOrder = 3 };
        }

        /// <summary>Where a light has a place of the sky, to the last digit: the inverse of <see cref="WCS.PixelToSky"/>.</summary>
        public (double X, double Y)? Drawn(WCS light, double ra, double dec)
        {
            if ((light with { SipA = null, SipB = null, SipOrder = 0 }).SkyToPixel(ra, dec) is not { } straight)
            {
                return null;
            }
            var (u, v) = (straight.X - Middle, straight.Y - Middle);
            var (x, y) = (u, v);
            for (var round = 0; round < 30; round++)
            {
                var farther = 1 + (bend * ((x * x) + (y * y)) / (Side * Side / 4.0));
                (x, y) = (u / farther, v / farther);
            }
            return (x + Middle, y + Middle);
        }
    }

    /// <summary>A sky full of stars, and lights of panels that lie on it at the given places, in sides of a light.</summary>
    private sealed class Night(double focalLength, double bend, int seed, (double X, double Y)[] panels)
    {
        private readonly Camera _camera = new(focalLength, bend);
        private readonly Random _random = new(seed);
        private readonly List<WCS> _truth = [];
        private readonly List<MosaicPanels.Light> _lights = [];

        /// <summary>How many panels were plate solved.</summary>
        public int Solved { get; private set; }

        /// <summary>So many lights of every panel, panel after panel, dithered and turned a little, some on the other side of the meridian.</summary>
        public void Take(int each)
        {
            var side = Side * _camera.DegreesPerPixel;
            var plane = new WCS(8.58, -45.2) { CD1_1 = 1, CD1_2 = 0, CD2_1 = 0, CD2_2 = 1, CRPix1 = 0, CRPix2 = 0 };
            var (left, right, top, bottom) = (panels.Min(static p => p.X) - 0.7, panels.Max(static p => p.X) + 0.7, panels.Min(static p => p.Y) - 0.7, panels.Max(static p => p.Y) + 0.7);
            var sky = new (double Ra, double Dec, float Flux)[(int)(1200 * (right - left) * (bottom - top))];
            for (var i = 0; i < sky.Length; i++)
            {
                var at = plane.PixelToSky(side * (left + ((right - left) * _random.NextDouble())), side * (top + ((bottom - top) * _random.NextDouble()))).ShouldNotBeNull();
                sky[i] = (at.RA, at.Dec, 200f / MathF.Pow(1f - _random.NextSingle(), 1f / 1.1f));
            }
            for (var i = 0; i < each * panels.Length; i++)
            {
                var (x, y) = panels[i / each];
                var at = plane.PixelToSky(side * (x + Around(0.012)), side * (y + Around(0.012))).ShouldNotBeNull();
                var truth = _camera.Pointed(at.RA, at.Dec, (_random.Next(3) == 0 ? Math.PI : 0) + Around(0.01), mirrored: false);
                var seen = new ConcurrentBag<ImagedStar>();
                foreach (var (ra, dec, flux) in sky)
                {
                    if (_camera.Drawn(truth, ra, dec) is { } pixel && (pixel.X + Around(0.2), pixel.Y + Around(0.2)) is var (px, py) && px >= 0 && py >= 0 && px < Side && py < Side
                        && (flux > 600f || _random.Next(5) > 0))
                    {
                        seen.Add(new ImagedStar(2f, 2f, 20f, flux * (1f + (float)Around(0.1)), (float)px, (float)py, 0.1f));
                    }
                }
                _truth.Add(truth);
                _lights.Add(new MosaicPanels.Light(new StarList(seen)));
            }
        }

        /// <summary>How far the farthest place of any light lies from where it should on the canvas, and the middle one of all places.</summary>
        public async Task<(double Worst, double Middle)> OffAsync(ITestOutputHelper output)
        {
            var layout = await MosaicPanels.FindAsync(_lights, Side, Side, TestContext.Current.CancellationToken);
            layout.Panels.Length.ShouldBe(panels.Length);
            var stars = _lights.ConvertAll(static light => new SortedStarList(light.Stars));
            // The solver's part: the middle panel's first light, and that of a panel that stands alone.
            var solved = Enumerable.Range(0, layout.Panels.Length).Where(p => p == layout.Centre || layout.Panels[p].Through < 0).ToDictionary(static p => p, p => _truth[layout.Panels[p].First]);
            Solved = solved.Count;

            var solutions = MosaicSky.OfPanels([.. layout.Panels.Select(panel => (stars[panel.First], panel.Touching))], solved);
            var lights = new WCS[_lights.Count];
            for (var p = 0; p < solutions.Length; p++)
            {
                var first = layout.Panels[p].First;
                lights[first] = solutions[p].ShouldNotBeNull($"panel {p}");
                foreach (var (index, toPanel, _) in layout.Panels[p].Lights.Skip(1))
                {
                    lights[index] = MosaicSky.Solve(stars[index], [(new MosaicSky.Known(stars[first], lights[first]), toPanel)], showsTheSame: true).ShouldNotBeNull($"light {index}").Solution;
                }
            }
            var (canvas, width, height) = MosaicSky.Canvas(lights[layout.Panels[layout.Centre].First], lights, Side, Side).ShouldNotBeNull();

            var off = new List<double>();
            var byPanel = new List<string>();
            for (var p = 0; p < layout.Panels.Length; p++)
            {
                var worstOfPanel = 0.0;
                foreach (var (index, _, _) in layout.Panels[p].Lights)
                {
                    var place = MosaicSky.On(canvas, lights[index], Side, Side).ShouldNotBeNull();
                    for (var i = 0; i <= 4; i++)
                    {
                        for (var j = 0; j <= 4; j++)
                        {
                            var (x, y) = (i * (Side - 1) / 4, j * (Side - 1) / 4);
                            var sky = _truth[index].PixelToSky(x, y).ShouldNotBeNull();
                            var should = canvas.SkyToPixel(sky.RA, sky.Dec).ShouldNotBeNull();
                            var at = Vector2.Transform(new Vector2(x, y), place.Of(x, y).ToCanvas);
                            off.Add(Math.Sqrt(((at.X - should.X) * (at.X - should.X)) + ((at.Y - should.Y) * (at.Y - should.Y))));
                            worstOfPanel = Math.Max(worstOfPanel, off[^1]);
                        }
                    }
                }
                byPanel.Add($"{worstOfPanel:F2}");
            }
            off.Sort();
            output.WriteLine($"{focalLength} mm: canvas {width} x {height}, {layout.Matches} matches, worst of each panel {string.Join(", ", byPanel)} px, middle of all places {off[off.Count / 2]:F3} px");
            stars.ForEach(static list => list.Dispose());
            return (off[^1], off[off.Count / 2]);
        }

        private double Around(double by) => ((2 * _random.NextDouble()) - 1) * by;
    }
}

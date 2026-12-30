using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

public class LightPatchesTests
{
    private const int Side = 3008;

    /// <summary>
    /// A light of a round sky on a canvas that is flat about another place, through a lens that draws its corners farther out: by its patches every photosite lies within a tenth of a pixel of where it
    /// should, and two patches agree as well about the edge between them. The whole light as one patch is off by many pixels.
    /// </summary>
    [Theory]
    [InlineData(135.0, 3.8, 0.0, 0.02, 1.0)]
    [InlineData(135.0, 7.6, 0.003, 0.10, 5.0)]
    [InlineData(800.0, 0.65, 0.0, 0.01, 0.0)]
    public void ABentLightLiesWhereItShouldByItsPatches(double focalLength, double degreesApart, double bend, double atMost, double asOneAtLeast)
    {
        var toCanvas = FlatOnFlat(focalLength, degreesApart, bend);

        var patches = All(LightPatches.Bent(Side, Side, toCanvas));

        patches.Length.ShouldBe(24 * 24);
        patches.Sum(static patch => (long)patch.Part.Width * patch.Part.Height).ShouldBe((long)Side * Side);
        patches.ShouldAllBe(static patch => patch.Part.X % 2 == 0 && patch.Part.Y % 2 == 0);
        patches.Max(patch => WorstOff(patch, toCanvas)).ShouldBeLessThan(atMost);
        All(LightPatches.Bent(Side, Side, toCanvas, Side)).Max(patch => WorstOff(patch, toCanvas)).ShouldBeGreaterThan(asOneAtLeast);
    }

    /// <summary>Where nothing is bent every patch says what the whole light would.</summary>
    [Fact]
    public void AnUnbentLightHasOnePlace()
    {
        var place = Matrix3x2.CreateRotation(2f) * Matrix3x2.CreateTranslation(700f, -300f);

        foreach (var patch in All(LightPatches.Bent(1000, 500, (x, y) => Vector2.Transform(new Vector2((float)x, (float)y), place) is var at ? (at.X, at.Y) : null)))
        {
            foreach (var corner in (ReadOnlySpan<Vector2>)[new(patch.Part.X, patch.Part.Y), new(patch.Part.X + patch.Part.Width, patch.Part.Y + patch.Part.Height)])
            {
                Vector2.Distance(Vector2.Transform(corner, patch.ToCanvas), Vector2.Transform(corner, place)).ShouldBeLessThan(2e-3f);
            }
        }
    }

    /// <summary>A light that reaches past what the canvas can show, a quarter of the sky from its middle, has no place on it.</summary>
    [Fact]
    public void ALightThatTheCanvasCannotShowHasNoPlace()
        => LightPatches.Bent(256, 256, static (x, y) => x < 128 ? (x, y) : null).ShouldBeNull();

    /// <summary>How far a light is bent, which box of the canvas it lies in, and where it lies in a window of that canvas: what a panel's own stack is laid out by.</summary>
    [Fact]
    public void ABentLightSaysHowFarItReaches()
    {
        var toCanvas = FlatOnFlat(135.0, 3.8, 0.003);
        var patches = LightPatches.Bent(Side, Side, toCanvas).ShouldNotBeNull();

        var (least, most) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
        var bend = 0f;
        foreach (var (x, y) in from i in Enumerable.Range(0, 48) from corner in new[] { (i * 64.0, -0.5), (i * 64.0, Side - 0.5), (-0.5, i * 64.0), (Side - 0.5, i * 64.0), (Side - 0.5, Side - 0.5) } select corner)
        {
            var at = toCanvas(x, y).ShouldNotBeNull();
            var there = new Vector2((float)at.X, (float)at.Y);
            (least, most) = (Vector2.Min(least, there), Vector2.Max(most, there));
            bend = Math.Max(bend, Vector2.Distance(there, Vector2.Transform(new Vector2((float)x, (float)y), patches.Whole)));
        }
        patches.Bend.ShouldBeInRange(bend - 0.2f, bend + 0.2f);
        var reach = patches.Reach;
        ((float)reach.X).ShouldBeInRange(least.X - 1.2f, least.X + 0.2f);
        ((float)reach.Y).ShouldBeInRange(least.Y - 1.2f, least.Y + 0.2f);
        ((float)reach.Right).ShouldBeInRange(most.X + 0.8f, most.X + 2.2f);
        ((float)reach.Bottom).ShouldBeInRange(most.Y + 0.8f, most.Y + 2.2f);

        var window = patches.From(reach.X, reach.Y);
        window.Reach.ShouldBe(new PixelRect(0, 0, reach.Width, reach.Height));
        window.Count.ShouldBe(patches.Count);
        LightPatches.InOnePiece(Side, Side, patches.Whole).Bend.ShouldBe(0f);
    }

    /// <summary>Whatever is asked for a photosite, or for a place on the canvas, the patch that says it is the one it lies in; beside the light it is the nearest.</summary>
    [Fact]
    public void APatchIsFoundByWhatLiesInIt()
    {
        var turned = Matrix3x2.CreateRotation(-1.2f) * Matrix3x2.CreateScale(1.5f) * Matrix3x2.CreateTranslation(300f, 900f);
        var patches = LightPatches.Bent(700, 450, (x, y) => Vector2.Transform(new Vector2((float)x, (float)y), turned) is var at ? (at.X, at.Y) : null).ShouldNotBeNull();
        foreach (var (x, y) in (ReadOnlySpan<(int, int)>)[(0, 0), (127, 128), (699, 449), (300, 200)])
        {
            patches.Of(x, y).Part.Contains(x, y).ShouldBeTrue($"{x}, {y}");
            // Half a pixel in, for a place on the line between two patches is in either.
            patches.Near(Vector2.Transform(new Vector2(x + 0.5f, y + 0.5f), turned)).Part.Contains(x, y).ShouldBeTrue($"{x}, {y} on the canvas");
        }
        patches.Near(Vector2.Transform(new Vector2(-900f, 9000f), turned)).Part.ShouldBe(patches.Of(0, 449).Part);
        LightPatches.InOnePiece(700, 450, turned).Turns.ShouldHaveSingleItem().ShouldHaveSingleItem().ShouldBe(new LightPatch(new PixelRect(0, 0, 700, 450), turned));
    }

    /// <summary>In the corners of a bent light too, where the patch of its middle would point many pixels beside.</summary>
    [Fact]
    public void APatchIsFoundWhereTheLightIsBent()
    {
        var toCanvas = FlatOnFlat(135, 7.6, 0.003);
        var patches = LightPatches.Bent(Side, Side, toCanvas).ShouldNotBeNull();
        foreach (var (x, y) in (ReadOnlySpan<(int, int)>)[(0, 0), (127, 128), (Side - 1, 0), (0, Side - 1), (Side - 1, Side - 1), (1500, 2047)])
        {
            var at = toCanvas(x + 0.4, y + 0.4).ShouldNotBeNull();
            patches.Near(new Vector2((float)at.X, (float)at.Y)).Part.Contains(x, y).ShouldBeTrue($"{x}, {y}");
        }
    }

    /// <summary>
    /// The other way round, as a light is warped: each pixel of the canvas is read off the place of the light that lies there. The light's planes say where they were read, blue beside the others by what
    /// the lens put it beside green.
    /// </summary>
    [Fact]
    public async Task ABentLightIsWarpedFromWhereItLies()
    {
        const int Width = 700, Height = 450;
        var (red, green, blue) = (new float[Height, Width], new float[Height, Width], new float[Height, Width]);
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                (red[y, x], green[y, x], blue[y, x]) = (x, y, x);
            }
        }
        var light = new Image([red, green, blue], BitDepth.Float32, Width, 0f, 0f, new ImageMeta { SensorType = SensorType.Color });
        // A strongly bent one, by up to 15 px.
        static (double X, double Y)? ToCanvas(double x, double y) => (x + (2.4e-5 * x * x) + (1.6e-5 * y * y), y + (2e-5 * x * y));
        var place = LightPatches.Bent(Width, Height, ToCanvas).ShouldNotBeNull();

        var warped = await light.WarpToReferenceGridAsync(place, 740, 470, WarpInterpolation.Bilinear, new ChannelShifts(default, default, new Vector2(0.75f, 0f)), TestContext.Current.CancellationToken);

        var (fromX, fromY, blueX) = (warped.GetChannelArray(0), warped.GetChannelArray(1), warped.GetChannelArray(2));
        var (read, worst) = (0, 0.0);
        for (var y = 0; y < 470; y++)
        {
            for (var x = 0; x < 740; x++)
            {
                if (float.IsNaN(fromX[y, x]))
                {
                    continue;
                }
                read++;
                // Past the light's last column or row a place between two pixels has only one of them.
                if (!(blueX[y, x] < Width - 1.01f && fromY[y, x] < Height - 1.01f))
                {
                    continue;
                }
                var at = ToCanvas(fromX[y, x], fromY[y, x]).ShouldNotBeNull();
                worst = Math.Max(worst, Math.Max(Math.Abs(at.X - x), Math.Abs(at.Y - y)));
                (blueX[y, x] - fromX[y, x]).ShouldBe(0.75f, 1e-3f);
            }
        }
        // All of the light, which is a little larger on the canvas.
        read.ShouldBeInRange(Width * Height * 101 / 100, Width * Height * 104 / 100);
        worst.ShouldBeInRange(0.01, 0.15);
    }

    /// <summary>Two patches of one turn never touch: there is a whole patch between them, along the rows or down the columns.</summary>
    [Fact]
    public void PatchesOfOneTurnAreAPatchApart()
    {
        var turns = LightPatches.Bent(700, 450, static (x, y) => (x, y)).ShouldNotBeNull().Turns;

        turns.Length.ShouldBe(4);
        turns.Sum(static turn => turn.Length).ShouldBe(6 * 4);
        foreach (var turn in turns)
        {
            for (var i = 0; i < turn.Length; i++)
            {
                for (var j = 0; j < i; j++)
                {
                    var (one, other) = (turn[j].Part, turn[i].Part);
                    Math.Max(Math.Abs(one.X - other.X), Math.Abs(one.Y - other.Y)).ShouldBeGreaterThanOrEqualTo(2 * LightPatches.Side);
                }
            }
        }
    }

    private static LightPatch[] All(LightPatches? patches) => [.. patches.ShouldNotBeNull().Turns.SelectMany(static turn => turn)];

    private static double WorstOff(LightPatch patch, Func<double, double, (double X, double Y)?> toCanvas)
    {
        var worst = 0.0;
        for (var i = 0; i <= 8; i++)
        {
            for (var j = 0; j <= 8; j++)
            {
                var (x, y) = (patch.Part.X - 0.5 + (patch.Part.Width * i / 8.0), patch.Part.Y - 0.5 + (patch.Part.Height * j / 8.0));
                var truth = toCanvas(x, y).ShouldNotBeNull();
                var at = Vector2.Transform(new Vector2((float)x, (float)y), patch.ToCanvas);
                worst = Math.Max(worst, Math.Sqrt(((at.X - truth.X) * (at.X - truth.X)) + ((at.Y - truth.Y) * (at.Y - truth.Y))));
            }
        }
        return worst;
    }

    // Pixels of 3.76 um. The lens draws a place at r from the middle at r (1 - bend r^2), r in half sides, and the canvas is flat about a place that lies so many degrees along the light's rows.
    private static Func<double, double, (double X, double Y)?> FlatOnFlat(double focalLength, double degreesApart, double bend)
    {
        var pixel = 0.00376 / focalLength;
        var (sin, cos) = Math.SinCos(double.DegreesToRadians(degreesApart));
        return (x, y) =>
        {
            var (dx, dy) = (x - (Side / 2.0), y - (Side / 2.0));
            var straight = 1 + (bend * ((dx * dx) + (dy * dy)) / (Side * Side / 4.0));
            var (u, v) = (dx * straight * pixel, dy * straight * pixel);
            var depth = cos - (sin * u);
            return depth <= 0 ? null : ((((cos * u) + sin) / depth / pixel) + 5000, (v / depth / pixel) + 2000);
        };
    }
}

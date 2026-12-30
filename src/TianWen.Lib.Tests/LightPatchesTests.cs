using System;
using System.Linq;
using System.Numerics;
using Shouldly;
using TianWen.Lib.Geometry;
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

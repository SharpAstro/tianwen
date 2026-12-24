using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Shouldly;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

public class HoleFillTests(ITestOutputHelper output)
{
    private const int Size = 260;
    private const int HoleSide = 7;
    private const float Sigma = 0.001f;

    // The slope: how many sigmas the light rises a pixel down, and falls a pixel to the right. Read from the differences of neighbours it is noise:
    // the grain came out over three times too strong.
    [Theory]
    [InlineData(0.0)]
    [InlineData(4.0)]
    public void TheGrainInAHoleIsThePhotosOwnJustRoundIt(double slope)
    {
        // A hundred and sixty holes, as stars' cores leave them. Their grain is read by how far a pixel lies off the middle of its neighbours, which a slope leaves alone.
        var rng = new Random(5);
        var white = Enumerable.Range(0, Size * (Size + 2)).Select(_ => Normal(rng)).ToArray();
        var (plane, holes) = (new float[Size * Size], new BitMatrix(Size, Size));
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                // Neighbours along the row share some of their noise, as a stack's do.
                var at = y * (Size + 2) + x + 1;
                var noise = (0.2 * white[at - 1] + white[at] + 0.2 * white[at + 1]) / Math.Sqrt(1.08);
                plane[y * Size + x] = 0.1f + Sigma * (float)(slope * (y - x) + noise);
                holes[y, x] = IsInAHole(x, y);
            }
        }
        var photos = Grain(plane, holes, inHoles: false);

        HoleFill.Fill([plane], Size, Size, holes, absent: null, fwhm: 2.5, seed: 1, ceiling: null, CancellationToken.None);

        var filled = Grain(plane, holes, inHoles: true);
        output.WriteLine($"slope {slope}: the grain in the holes is {filled / photos:F2} times the photo's");
        (filled / photos).ShouldBeInRange(0.8, 1.35);
    }

    // How many pixels a dead one has been drawn over, away from the hole, as a stack whose frames drift leaves it.
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void ADeadPixelAtAHolesEdgeHasNoSayInItsFill(int trail)
    {
        var rng = new Random(7);
        var (sound, holes) = DrawnSky(rng, static (_, _) => 0);
        var dead = sound.ToArray();
        DrawDeadPixels(rng, dead, trail);

        var (soundOff, deadOff) = (OffTheSky(holes, static (_, _) => 0, sound).Max(Math.Abs), OffTheSky(holes, static (_, _) => 0, dead).Max(Math.Abs));

        output.WriteLine($"the middle of the worst hole is {soundOff:F2} sigmas off the sky, with dead pixels at a side of each {deadOff:F2}");
        deadOff.ShouldBeLessThan(1.3 * soundOff);
    }

    // A plate's holes are filled more than once while it is cleaned. Where the last fill came when the pixels between the hole and an island were known,
    // the island gave it nothing, and there is nothing to take out: on the Large Magellanic Cloud of 2021-12-11 it left a blue disc.
    [Fact]
    public void AHoleAnIslandGaveNothingStaysAsItIs()
    {
        var rng = new Random(7);
        var (plane, holes) = DrawnSky(rng, static (_, _) => 0);
        HoleFill.Fill([plane], Size, Size, holes, absent: null, fwhm: 2.5, seed: 1, ceiling: null, CancellationToken.None);
        var filled = plane.ToArray();
        DrawDeadPixels(rng, plane, trail: 1);

        HoleFill.TakeIslandsOut([plane], Size, Size, holes, absent: null, fwhm: 2.5, ceiling: null, CancellationToken.None);

        Pixels.Where(at => holes[at.Y, at.X]).Max(at => Math.Abs(plane[at.Y * Size + at.X] - filled[at.Y * Size + at.X])).ShouldBe(0);
    }

    // Left out of one colour alone, the rest of a star beside a hole would give the hole the others' colour.
    [Fact]
    public void AnIslandInOneColourHasNoSayInTheOthers()
    {
        // At a side of each hole three pixels of a star's rest: 15 sigmas in the second colour, and in the first 3, too few for an island.
        var rng = new Random(7);
        var ((first, holes), (second, _)) = (DrawnSky(rng, static (_, _) => 0), DrawnSky(rng, static (_, _) => 0));
        var sound = OffTheSky(holes, static (_, _) => 0, first.ToArray()).Average();
        foreach (var (x, y) in Holes)
        {
            for (var at = (y - 1) * Size + x + 2; at <= (y - 1) * Size + x + 4; at++)
            {
                first[at] += 3 * Sigma;
                second[at] += 15 * Sigma;
            }
        }

        var (alone, together) = (OffTheSky(holes, static (_, _) => 0, first.ToArray()).Average(), OffTheSky(holes, static (_, _) => 0, first, second).Average());

        output.WriteLine($"in the first colour the holes' middles are {sound:F3} sigmas off the sky, with the rest beside them {alone:F3}, and {together:F3} filled together with the second");
        (alone - sound).ShouldBeGreaterThan(0.15, "it has to matter in the first colour, or this shows nothing");
        (together - sound).ShouldBeLessThan(0.05);
    }

    public enum Nebula { Edge, Filaments, Mottled }

    // The light of a nebula in sigmas: its steep edge, 20 of them a pixel over 14 pixels, along each row of holes; filaments three pixels wide and 20 high
    // that run into the holes; or spots of three by three pixels, each up to 7 brighter or darker. The pixels there lie far off the middle of those
    // round them, and are right.
    [Theory]
    [InlineData(Nebula.Edge)]
    [InlineData(Nebula.Filaments)]
    [InlineData(Nebula.Mottled)]
    public void WhatANebulaHasAtAHolesEdgeKeepsItsSayInTheFill(Nebula nebula)
    {
        var (rng, spots) = (new Random(7), new double[Size, Size]);
        foreach (var (x, y) in Pixels)
        {
            spots[y, x] = 14 * rng.NextDouble() - 7;
        }
        var (plane, holes) = DrawnSky(rng, nebula switch
        {
            Nebula.Edge => static (_, y) => 20 * (14 * (y / 28) + Math.Clamp(y % 28 - 14, 0, 14)),
            Nebula.Filaments => static (x, _) => x % 12 < 3 ? 20 : 0,
            _ => (x, y) => spots[y / 3, x / 3],
        });
        var near = new BitMatrix(Size, Size);
        foreach (var (x, y) in Pixels.Where(at => holes[at.Y, at.X]))
        {
            near[y, x] = true;
        }
        near.DilateSquare(HoleFill.EdgeReach);

        var islands = HoleFill.Islands(plane, Enumerable.Repeat(Sigma, plane.Length).ToArray(), Size, Size, holes, near, CancellationToken.None);

        var (beside, inIslands) = (Pixels.Count(at => near[at.Y, at.X] && !holes[at.Y, at.X]), Pixels.Count(at => islands[at.Y, at.X]));
        output.WriteLine($"{inIslands} of {beside} sound pixels beside a hole are taken for islands");
        inIslands.ShouldBeLessThan(beside / 100);
    }

    private static double Normal(Random rng) => Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble());

    private static IEnumerable<(int X, int Y)> Pixels => Enumerable.Range(0, Size * Size).Select(static at => (at % Size, at / Size));

    private static (float[] Plane, BitMatrix Holes) DrawnSky(Random rng, Func<int, int, double> light)
    {
        var (plane, holes) = (new float[Size * Size], new BitMatrix(Size, Size));
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                plane[y * Size + x] = 0.1f + Sigma * (float)(light(x, y) + Normal(rng));
                holes[y, x] = IsInAHole(x, y);
            }
        }
        return (plane, holes);
    }

    // In the middle of a side of each hole three pixels 15 sigmas too dark, as cold pixels of one colour are on a stack.
    private static void DrawDeadPixels(Random rng, float[] plane, int trail)
    {
        foreach (var (x, y) in Holes)
        {
            var (isBeside, isBefore) = (rng.Next(2) == 0, rng.Next(2) == 0);
            for (var along = 2; along <= 4; along++)
            {
                for (var away = 1; away <= trail; away++)
                {
                    var outside = isBefore ? -away : HoleSide - 1 + away;
                    plane[isBeside ? (y + along) * Size + x + outside : (y + outside) * Size + x + along] -= 15 * Sigma;
                }
            }
        }
    }

    // Fills the holes: how many sigmas the middle of each lies off the sky without its noise, in the first plane.
    private static double[] OffTheSky(BitMatrix holes, Func<int, int, double> light, params float[][] planes)
    {
        // What the fill works in starts as NaN, so an answer that reads what it never wrote shows it.
        using var nan = ScratchMemory.HoldStartsAsNaN();
        HoleFill.Fill(planes, Size, Size, holes, absent: null, fwhm: 2.5, seed: 1, ceiling: null, CancellationToken.None);
        HoleFill.TakeIslandsOut(planes, Size, Size, holes, absent: null, fwhm: 2.5, ceiling: null, CancellationToken.None);
        var inside = Enumerable.Range(1, HoleSide - 2).ToArray();
        return [.. Holes.Select(h => inside.SelectMany(dy => inside.Select(dx => (X: h.X + dx, Y: h.Y + dy)))
            .Average(at => (planes[0][at.Y * Size + at.X] - 0.1) / Sigma - light(at.X, at.Y)))];
    }

    // The upper left corners.
    private static readonly (int X, int Y)[] Holes =
        [.. Enumerable.Range(0, 8).SelectMany(static row => Enumerable.Range(0, 20).Select(column => (10 + 12 * column, 18 + 28 * row)))];

    private static bool IsInAHole(int x, int y) => IsHoleRow(y) && x is >= 10 and < 250 && (x - 10) % 12 < HoleSide;

    private static bool IsHoleRow(int y) => y is >= 18 and < 242 && (y - 18) % 28 < HoleSide;

    // How far a pixel lies off the middle of the two beside it, over the holes' rows: 1.4826 times the median of it.
    private static double Grain(float[] plane, BitMatrix holes, bool inHoles)
    {
        var off = new List<double>();
        for (var y = 0; y < Size; y++)
        {
            for (var x = 1; x < Size - 1; x++)
            {
                if (IsHoleRow(y) && holes[y, x - 1] == inHoles && holes[y, x] == inHoles && holes[y, x + 1] == inHoles)
                {
                    off.Add(Math.Abs(plane[y * Size + x - 1] - 2.0 * plane[y * Size + x] + plane[y * Size + x + 1]));
                }
            }
        }
        off.Sort();
        return 1.4826 * off[off.Count / 2];
    }
}

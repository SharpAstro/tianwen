using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.Imaging.StarRemoval.Giants;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What stands at the same place beside several giants is the telescope's light: a dot that passed for a small star, and two faint patches of light opposite each
/// other that passed for a nebula. On two photos of the Pleiades both stayed on the plate (#2919).
/// </summary>
public class GiantStarTelescopeLightTests(ITestOutputHelper output)
{
    // Beside each giant a few small stars at places of their own, their light a share of the giant's between a hundredth and a half.
    private static List<ImmutableArray<WeighedSpot>> Stars(int giants, int each, int seed, double within = 45)
    {
        var rng = new Random(seed);
        return [.. Enumerable.Range(0, giants).Select(_ => Enumerable.Range(0, each).Select(_ =>
        {
            var (r, angle) = (within * Math.Sqrt(rng.NextDouble()), rng.NextDouble() * 2 * Math.PI);
            return new WeighedSpot(r * Math.Cos(angle), r * Math.Sin(angle), Math.Pow(10, -2 + (1.7 * rng.NextDouble())), IsStar: true);
        }).ToImmutableArray())];
    }

    // The telescope's dot beside the first so many of them, not quite at one place and not quite the same share of each one's light.
    private static void Dot(List<ImmutableArray<WeighedSpot>> giants, int beside, double share, bool isStar = true)
    {
        var rng = new Random(9);
        for (var g = 0; g < beside; g++)
        {
            giants[g] = giants[g].Add(new WeighedSpot(16 + (.8 * (rng.NextDouble() - .5)), 17 + (.8 * (rng.NextDouble() - .5)), share * (.7 + (.7 * rng.NextDouble())), isStar));
        }
    }

    [Theory]
    [InlineData(8, 8, true)]
    [InlineData(8, 4, true)]
    [InlineData(8, 3, false)]
    [InlineData(40, 4, true)]
    public void ASpotAtOnePlaceBesideFourGiantsIsTheTelescopes(int giants, int beside, bool isShared)
    {
        var spots = Stars(giants, each: 4, seed: 3);
        Dot(spots, beside, share: .04);
        // A star of its own at that very place beside one more giant.
        spots[^1] = spots[^1].Add(new WeighedSpot(16.2, 16.9, .4, IsStar: true));

        var shared = SharedSpots.From(spots);

        (shared is not null).ShouldBe(isShared);
        if (shared is not null)
        {
            shared.Has(16.1, 17.2, .05).ShouldBeTrue();
            shared.Has(16.2, 16.9, .4).ShouldBeFalse("it has ten times as much light there as the dot");
            shared.Has(20.8, 22.1, .05).ShouldBeTrue("the same spike has its knot a third further out");
            shared.Has(32, 34, .05).ShouldBeFalse("that is twice as far out");
            shared.Has(11.4, 12.1, .05).ShouldBeTrue("a knot of the same spike may be that much nearer too");
            shared.Has(8, 8.5, .05).ShouldBeFalse("that is twice as near");
            shared.Has(22, 17, .05).ShouldBeFalse("that is beside the spike");
            shared.Has(-16, -17, .05).ShouldBeFalse("that is on the giant's other side");
            spots.SelectMany(static beside => beside).Count(spot => spot.Share < .1 && shared.Has(spot.Dx, spot.Dy, spot.Share) && Math.Abs(spot.Dx - 16) > 3).ShouldBe(0);
        }
    }

    /// <summary>Where every giant has dozens of small stars beside it, four of them stand at the same place by chance, here and there.</summary>
    [Fact]
    public void InACrowdFourAreNoSign()
    {
        var spots = Stars(giants: 40, each: 40, seed: 5);

        SharedSpots.From(spots).ShouldBeNull();
    }

    /// <summary>Spots are kept from each giant's glare, which ends close by for most: one of a single giant far out says nothing of how crowded it is near in.</summary>
    [Fact]
    public void OneSpotFarOutDoesNotMakeFourInACrowdASign()
    {
        var found = 0;
        for (var seed = 0; seed < 100; seed++)
        {
            var spots = Stars(giants: 30, each: 6, seed, within: 20);
            var without = SharedSpots.From(spots)?.Count ?? 0;
            spots[0] = spots[0].Add(new WeighedSpot(200, 0, .1, IsStar: true));

            (SharedSpots.From(spots)?.Count ?? 0).ShouldBe(without, $"field {seed}");
            found += without > 0 ? 1 : 0;
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"a place found by chance in {found} of 100 fields"));
        found.ShouldBeLessThan(5);
    }

    [Fact]
    public void WhereNoneOfThemPassedForAStarThereIsNothingToDo()
    {
        var spots = Stars(giants: 10, each: 4, seed: 3);
        Dot(spots, beside: 9, share: .04, isStar: false);

        SharedSpots.From(spots).ShouldBeNull();
    }

    // Giants all over a photo 3000 px wide whose light falls as a real one's does, each with two sides that hold a twentieth more than its round glow, as far out as
    // it is seen, and next to every other one a nebula.
    private static List<GiantSides> Giants(int count, double more, double nebula)
    {
        var rng = new Random(11);
        var giants = new List<GiantSides>();
        for (var k = 0; k < count; k++)
        {
            var strength = 600.0 / (k + 1);
            var round = Enumerable.Range(0, GiantRays.Steps).Select(step => strength * Math.Pow(30 / GiantRays.DistanceOf(step), 2.5)).ToArray();
            var (sides, towards) = (new float[GiantRays.Steps * GiantRays.Directions], rng.NextDouble() * 2 * Math.PI);
            for (var i = 0; i < sides.Length; i++)
            {
                var (step, angle) = (i / GiantRays.Directions, GiantRays.AngleOf(i % GiantRays.Directions));
                var cloud = k % 2 == 1 ? nebula * Math.Max(Math.Cos(angle - towards), 0) / round[step] : 0;
                sides[i] = (float)((more * Math.Cos(2 * (angle - .7))) + cloud + (.02 * (rng.NextDouble() - .5)));
            }
            giants.Add(new GiantSides(rng.NextDouble() * 3000, rng.NextDouble() * 3000, [round], [GiantSides.Of(sides)]));
        }
        return giants;
    }

    [Theory]
    [InlineData(20, .05, 0)]
    [InlineData(20, .05, 4)]
    [InlineData(9, .05, 2)]
    public void WhatASideOfAllGiantsHoldsMoreIsRead(int count, double more, double nebula)
    {
        var giants = Giants(count, more, nebula);

        var shared = GiantSides.OnTheGrid(TelescopeLight.OfTheOthers(giants, giants[0].X, giants[0].Y, halfDiagonalPx: 2121)[0]);

        foreach (var r in (double[])[50, 70, 100])
        {
            var ring = shared.AsSpan(GiantRays.StepAt(r) * GiantRays.Directions, GiantRays.Directions).ToArray();
            var (along, across) = (ring[DirectionAt(.7)], ring[DirectionAt(.7 + (Math.PI / 2))]);
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{r} px out: {100 * along:0.0} % more on the bright side, {100 * across:0.0} % on the other; drawn with {100 * more:0.0} and {-100 * more:0.0}"));
            along.ShouldBe((float)more, .025f);
            across.ShouldBe(0);
        }
        TelescopeLight.From([], giants, 2121).ShouldNotBeNull();

        static int DirectionAt(double angle) => (int)Math.Round((angle + Math.PI) / (2 * Math.PI) * GiantRays.Directions) % GiantRays.Directions;
    }

    /// <summary>The whole step on a photo with five giants: beside four of them stands the telescope's dot, which looks like a small star, and beside the fifth, at
    /// that very place, a star.</summary>
    [Fact]
    [Trait("Category", "Heavy")] // 40 to 59 s on CI
    public void ADotBesideFourGiantsGoesAndAStarAtThatPlaceBesideAFifthStays()
    {
        // Smaller and there are too few stars out of the giants' glare for the strongest giant to know what a star looks like.
        var scene = GiantStarScene.Draw(size: 1000, channels: 1, spikes: false, reflection: false, stars: 300, nebula: 0, seed: 53, others: GiantStarScene.FourOthers);
        var giants = new List<(double X, double Y, double Share)> { (scene.X, scene.Y, 1) };
        giants.AddRange(GiantStarScene.FourOthers.Select(o => (scene.X + o.Dx, scene.Y + o.Dy, o.Share)));
        foreach (var (x, y, share) in giants.Skip(1))
        {
            Stamp(scene.Photo[0], x + DotDx, y + DotDy, Dots * share);
        }
        foreach (var plane in (float[][,])[scene.Photo[0], scene.Truth[0]])
        {
            Stamp(plane, giants[0].X + DotDx, giants[0].Y + DotDy, AStar);
        }

        var (plate, removed) = GiantStarRemoval.Apply(scene.PhotoImage, catalogue: null, progress: null, TestContext.Current.CancellationToken);

        removed.Length.ShouldBe(5);
        var left = giants.ConvertAll(giant => (Plate: OnTheDot(giant.X, giant.Y, (x, y) => plate.GetChannelSpan(0)[(y * scene.Size) + x]), Truth: OnTheDot(giant.X, giant.Y, (x, y) => scene.Truth[0][y, x])));
        foreach (var ((x, y, share), (has, should)) in giants.Zip(left))
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"beside the giant at {x:0}, {y:0} ({share:0.0} of the first one's light): {has - should:+0.0;-0.0} noises too much on that place, where {should:0.0} belong"));
        }
        foreach (var (has, should) in left)
        {
            (has - should).ShouldBe(0, 5);
        }
        left[0].Truth.ShouldBeGreaterThan(100, "the star is no part of the giant");
    }

    // Where the telescope's dot stands beside a giant, how high beside the strongest one, and how high a star is, in noises.
    private const double DotDx = 16, DotDy = 17, Dots = 30, AStar = 200;

    private static void Stamp(float[,] plane, double x, double y, double noises)
    {
        for (var py = (int)y - 12; py <= (int)y + 13; py++)
        {
            for (var px = (int)x - 12; px <= (int)x + 13; px++)
            {
                // As wide as the photo's stars: 2.6 px at half their height.
                var r2 = ((px - x) * (px - x)) + ((py - y) * (py - y));
                plane[py, px] = (float)Math.Min(plane[py, px] + (GiantStarScene.Noise * noises * Math.Pow(1 + (r2 / 6.503), -3)), GiantStarScene.Ceiling);
            }
        }
    }

    // The mean of the 3 x 3 px on the dot's place beside a giant, over the ring 6 to 9 px about it, in noises.
    private static double OnTheDot(double giantX, double giantY, Func<int, int, float> at)
    {
        var (x, y) = ((int)Math.Round(giantX + DotDx), (int)Math.Round(giantY + DotDy));
        var (on, ring) = (0.0, new List<double>());
        for (var j = -9; j <= 9; j++)
        {
            for (var i = -9; i <= 9; i++)
            {
                if (Math.Max(Math.Abs(i), Math.Abs(j)) <= 1)
                {
                    on += at(x + i, y + j) / 9;
                }
                else if (Math.Sqrt((i * i) + (j * j)) is > 6 and < 9)
                {
                    ring.Add(at(x + i, y + j));
                }
            }
        }
        return (on - GiantMath.Median(ring)) / GiantStarScene.Noise;
    }

    /// <summary>One giant by itself: its dot passes for a star and stays. Where the photo's other giants say that it is the telescope's it goes, and a star at that
    /// place does not.</summary>
    [Fact]
    public void ADotThatTheOthersHaveTooGoesAndAStarThereStays()
    {
        var alone = Measured(Dots, telescope: null, out var before);
        var dot = alone.Spots.Where(static spot => spot.IsStar && Math.Abs(spot.Dx - DotDx) < 1.5 && Math.Abs(spot.Dy - DotDy) < 1.5).ShouldHaveSingleItem();
        var known = new TelescopeLight(SharedSpots.From([[dot], [dot], [dot], [dot]]).ShouldNotBeNull(), Sides: null);

        Measured(Dots, known, out var after);
        Measured(AStar, known, out var star);

        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"the dot: {before:0.0} noises stay by itself, {after:0.0} where the others have it; a star at that place: {star:0.0}"));
        before.ShouldBeGreaterThan(10);
        after.ShouldBe(0, 4);
        star.ShouldBeGreaterThan(100);

        static GiantStarMeasurement Measured(double noises, TelescopeLight? telescope, out double left)
        {
            var scene = GiantStarScene.Draw(size: 501, channels: 1, spikes: false, reflection: false, stars: 120, nebula: 0, seed: 53);
            Stamp(scene.Photo[0], scene.X + DotDx, scene.Y + DotDy, noises);
            var measured = new GiantStarMeasurement([OnAWindow(scene)], others: null, shared: null, spider: [], TestContext.Current.CancellationToken, telescope);
            var plate = measured.Plate().ShouldNotBeNull();
            left = OnTheDot(scene.X, scene.Y, (x, y) => plate[0][OnTheWindow(scene, x, y)]);
            return measured;
        }
    }

    /// <summary>More light on two sides of a giant may be a nebula's, so far out it stays, unless the photo's other giants have the same.</summary>
    [Fact]
    public void ASideThatAllGiantsHaveIsTakenHoweverFarOut()
    {
        var scene = GiantStarScene.Draw(size: 701, channels: 1, spikes: false, reflection: false, stars: 120, nebula: 0, seed: 61, strength: 8, lobes: .12);
        var photo = OnAWindow(scene);
        var alone = new GiantStarMeasurement([photo], others: null, shared: null, spider: [], TestContext.Current.CancellationToken);
        var before = MostLeftOnASide(scene, alone.Plate().ShouldNotBeNull());
        var own = alone.Sides(0, 0).ShouldNotBeNull();
        GiantSides[] all = [own, .. Enumerable.Range(1, 8).Select(k => own with { X = own.X + (250 * k) })];

        var known = new TelescopeLight(Spots: null, Array.ConvertAll(TelescopeLight.OfTheOthers(all, own.X, own.Y, halfDiagonalPx: 2000), GiantSides.OnTheGrid));
        var after = MostLeftOnASide(scene, new GiantStarMeasurement([photo], others: null, shared: null, spider: [], TestContext.Current.CancellationToken, known).Plate().ShouldNotBeNull());

        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"60 to 100 px out the side with the most light left has {before:0.0} noises by itself and {after:0.0} where the others say it is the telescope's"));
        before.ShouldBeGreaterThan(2);
        after.ShouldBeLessThan(.5);
    }

    private const int Side = (2 * GiantStarMeasurement.WholeHalf) + 1;

    // The photo in the middle of a giant's window, with nothing outside it, as the step hands it on.
    private static float[] OnAWindow(GiantStarScene scene)
    {
        var window = new float[Side * Side];
        for (var i = 0; i < scene.Size * scene.Size; i++)
        {
            window[OnTheWindow(scene, i % scene.Size, i / scene.Size)] = scene.Photo[0][i / scene.Size, i % scene.Size];
        }
        return window;
    }

    private static int OnTheWindow(GiantStarScene scene, int x, int y) => ((y + ((Side - scene.Size) / 2)) * Side) + x + ((Side - scene.Size) / 2);

    // The most light that is left in an eighth of the ring from 60 to 100 px, over the photo without the giant, in noises.
    private static double MostLeftOnASide(GiantStarScene scene, float[][] plate)
    {
        var (sums, counts) = (new double[24], new int[24]);
        for (var i = 0; i < scene.Size * scene.Size; i++)
        {
            var (x, y) = (i % scene.Size, i / scene.Size);
            var (dx, dy) = (x - scene.X, y - scene.Y);
            if (Math.Sqrt((dx * dx) + (dy * dy)) is > 60 and < 100)
            {
                var side = (int)((Math.Atan2(dy, dx) + Math.PI) / (2 * Math.PI) * sums.Length) % sums.Length;
                (sums[side], counts[side]) = (sums[side] + ((plate[0][OnTheWindow(scene, x, y)] - scene.Truth[0][y, x]) / GiantStarScene.Noise), counts[side] + 1);
            }
        }
        return Enumerable.Range(0, sums.Length).Max(k => Enumerable.Range(k, 3).Average(j => sums[j % sums.Length] / counts[j % sums.Length]));
    }

    [Theory]
    [InlineData(20, 0, 0)]
    [InlineData(7, .05, 0)]
    public void AllTheSameOrTooFewSayNothing(int count, double more, double nebula) => TelescopeLight.From([], Giants(count, more, nebula), 2121).ShouldBeNull();
}

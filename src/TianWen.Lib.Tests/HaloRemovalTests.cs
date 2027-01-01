using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Console.Lib;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using TianWen.Cli;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.BackgroundExtraction;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.Imaging.StarRemoval.Giants;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The halos round bright stars (#1659), on drawn pictures: a sky with clouds that slopes, its grain, the stars, and round some of them a disc of known height, in the starless
/// picture or with the stars. So what is left over the truth is known to the pixel.
/// </summary>
public sealed class HaloRemovalTests(ITestOutputHelper output) : IDisposable
{
    private const int Side = 700;
    private const float Noise = 1e-5f, Sky = 0.004f;

    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    /// <summary>The discs there are: a flat one, as a filter throws, and one that is brighter at its rim, as a very bright star's is.</summary>
    public enum Kind
    {
        Flat,
        Hollow,
    }

    /// <summary>The picture a star removal leaves a halo in.</summary>
    public enum Holder
    {
        /// <summary>The starless one, as RC-Astro's remover does. The stars are spots and nothing round them.</summary>
        Starless,

        /// <summary>The one of the stars, as ours does: under the star's own glow, and the sky's grain went with it.</summary>
        Stars,
    }

    // Where the stars with a halo stand, and those without one.
    private static readonly (int X, int Y)[] WithHalo = [(170, 180), (520, 160), (350, 350), (180, 530), (530, 520)];
    private static readonly (int X, int Y)[] Without = [(350, 90), (90, 350), (610, 350), (350, 610)];

    // One star in the middle with a halo, and those without one.
    private static readonly (int X, int Y) Middle = WithHalo[2];

    // A drawn field: the sky without a star; the light of the stars, which is all there is over it but a halo; and the two pictures a star removal makes of it.
    private sealed record Field(float[][,] Truth, float[][,] StarLight, float[][,] Starless, float[][,] Stars)
    {
        public (Image Starless, Image Stars) Pictures() => (Picture(Starless), Picture(Stars));

        public float[][,] Of(Holder holder) => holder is Holder.Starless ? Starless : Stars;
    }

    // A sky without a star: a slope and clouds of some noises' height; and its grain.
    private static (float[][,] Smooth, float[][,] Grain) DrawnSky(int channels, double cloudsInNoises, int seed = 7)
    {
        var random = new Random(seed);
        var waves = Enumerable.Range(0, 40).Select(_ => (X: (random.NextDouble() - 0.5) * 0.06, Y: (random.NextDouble() - 0.5) * 0.06, At: random.NextDouble() * 2 * Math.PI)).ToArray();
        // Each wave along a row and along a column; a pixel takes them together.
        var across = Array.ConvertAll(waves, static wave => Enumerable.Range(0, Side).Select(x => Math.SinCos(wave.X * x)).ToArray());
        var down = Array.ConvertAll(waves, static wave => Enumerable.Range(0, Side).Select(y => Math.SinCos((wave.Y * y) + wave.At)).ToArray());
        var (smooth, grain) = (Image.CreateChannelData(channels, Side, Side), Image.CreateChannelData(channels, Side, Side));
        for (var y = 0; y < Side; y++)
        {
            for (var x = 0; x < Side; x++)
            {
                var cloud = 0.0;
                for (var wave = 0; wave < waves.Length; wave++)
                {
                    cloud += ((across[wave][x].Sin * down[wave][y].Cos) + (across[wave][x].Cos * down[wave][y].Sin)) / Math.Sqrt(waves.Length / 2.0);
                }

                for (var c = 0; c < channels; c++)
                {
                    smooth[c][y, x] = (float)(Sky + (Noise * ((0.004 * x) + (cloudsInNoises * (1 - (0.3 * c)) * cloud))));
                    grain[c][y, x] = (float)(Noise * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble()));
                }
            }
        }

        return (smooth, grain);
    }

    // The field with these stars (their light in noises, all colours added up). With the stars as the holder each has a glow of its own, so many noises high at 7 px, and the grain
    // near it is in their picture and not in the starless one.
    private static Field Drawn(Holder holder, int channels, double cloudsInNoises, double glow, params (int X, int Y, double Light)[] stars)
    {
        var (smooth, grain) = DrawnSky(channels, cloudsInNoises);
        var truth = Sum(smooth, grain);
        var light = Image.CreateChannelData(channels, Side, Side);
        foreach (var (atX, atY, all) in stars)
        {
            // A fainter star's glow is as much weaker.
            var itsGlow = holder is Holder.Stars ? glow * all / stars.Max(static star => star.Light) : 0;
            foreach (var plane in light)
            {
                for (var y = atY - 70; y <= atY + 70; y++)
                {
                    for (var x = atX - 70; x <= atX + 70; x++)
                    {
                        var r = Distance((x, y), (atX, atY));
                        plane[y, x] += (float)(Noise * ((r < 6 ? all / channels * Math.Exp(-r * r / 2) / (2 * Math.PI) : 0) + (r < 70 ? itsGlow * Math.Pow(7 / Math.Max(r, 5), 2.7) : 0)));
                    }
                }
            }
        }

        var (starless, itsStars) = (Copy(truth), Copy(light));
        if (holder is Holder.Stars)
        {
            foreach (var (atX, atY, _) in stars)
            {
                for (var y = atY - 28; y <= atY + 28; y++)
                {
                    for (var x = atX - 28; x <= atX + 28; x++)
                    {
                        for (var c = 0; c < channels && Distance((x, y), (atX, atY)) < 28; c++)
                        {
                            (starless[c][y, x], itsStars[c][y, x]) = (smooth[c][y, x], light[c][y, x] + grain[c][y, x]);
                        }
                    }
                }
            }
        }

        return new Field(truth, light, starless, itsStars);
    }

    private static double HaloAt(Kind kind, double dx, double dy, double lopsided, double radius)
    {
        var r = Math.Sqrt((dx * dx) + (dy * dy));
        var round = (kind is Kind.Flat ? 1 : 0.6 + (0.4 * Math.Pow(r / radius, 2))) / (1 + Math.Exp((r - radius) / 1.2));
        return round * (1 + (lopsided * Math.Min(r / radius, 1) * (r > 0 ? dx / r : 0)));
    }

    private static void AddHalo(float[][,] planes, (int X, int Y) star, Kind kind, double height, double lopsided = 0.2, double radius = 24)
    {
        for (var c = 0; c < planes.Length; c++)
        {
            for (var y = Math.Max(star.Y - 90, 0); y < Math.Min(star.Y + 90, Side); y++)
            {
                for (var x = Math.Max(star.X - 90, 0); x < Math.Min(star.X + 90, Side); x++)
                {
                    planes[c][y, x] += (float)(height * Noise * (1.2 - (0.2 * c)) * HaloAt(kind, x - star.X, y - star.Y, lopsided, radius));
                }
            }
        }
    }

    private static float[][,] Copy(float[][,] planes) => Array.ConvertAll(planes, static plane =>
    {
        var copy = new float[plane.GetLength(0), plane.GetLength(1)];
        Array.Copy(plane, copy, plane.Length);
        return copy;
    });

    private static float[][,] Sum(float[][,] one, float[][,] other)
    {
        var sum = Copy(one);
        EachPixel(sum.Length, (c, x, y) => sum[c][y, x] += other[c][y, x]);
        return sum;
    }

    private static void EachPixel(int channels, Action<int, int, int> work)
    {
        for (var c = 0; c < channels; c++)
        {
            for (var y = 0; y < Side; y++)
            {
                for (var x = 0; x < Side; x++)
                {
                    work(c, x, y);
                }
            }
        }
    }

    private static double Distance((int X, int Y) one, (int X, int Y) other) => Math.Sqrt(Math.Pow(one.X - other.X, 2) + Math.Pow(one.Y - other.Y, 2));

    private static Image Picture(float[][,] planes)
    {
        var (most, least) = (float.MinValue, float.MaxValue);
        foreach (var plane in planes)
        {
            foreach (var value in plane)
            {
                (most, least) = float.IsFinite(value) ? (Math.Max(most, value), Math.Min(least, value)) : (most, least);
            }
        }

        return new Image(planes, BitDepth.Float32, most, least, 0f, new ImageMeta { TargetRA = double.NaN, TargetDec = double.NaN });
    }

    // How far a picture lies over what it should be, from one distance to another round a place, in noises, the mean of all colours.
    private static double Over(Func<int, int, int, float> picture, Func<int, int, int, float> should, int channels, (int X, int Y) place, double from, double to)
    {
        var (sum, count) = (0.0, 0);
        for (var c = 0; c < channels; c++)
        {
            for (var y = place.Y - (int)to; y <= place.Y + (int)to; y++)
            {
                for (var x = place.X - (int)to; x <= place.X + (int)to; x++)
                {
                    var r = Distance((x, y), place);
                    if (r >= from && r <= to)
                    {
                        (sum, count) = (sum + ((picture(c, x, y) - should(c, x, y)) / Noise), count + 1);
                    }
                }
            }
        }

        return sum / count;
    }

    private static Func<int, int, int, float> At(Image picture) => (c, x, y) => picture.GetChannelSpan(c)[(y * Side) + x];

    private static Func<int, int, int, float> At(float[][,] planes) => (c, x, y) => planes[c][y, x];

    private static Func<int, int, int, float> Both(Func<int, int, int, float> one, Func<int, int, int, float> other) => (c, x, y) => one(c, x, y) + other(c, x, y);

    // How far the two pictures put together lie over the field without a halo, near a star.
    private static double LeftOver(Image starless, Image stars, Field field, (int X, int Y) star, double within = 24)
        => Over(Both(At(starless), At(stars)), Both(At(field.Truth), At(field.StarLight)), field.Truth.Length, star, 0, within);

    // The grain in a picture round a star: how much neighbouring pixels differ, in noises.
    private static double GrainOf(Image picture, (int X, int Y) star)
    {
        var differences = new List<double>();
        for (var y = star.Y - 22; y <= star.Y + 22; y++)
        {
            for (var x = star.X - 22; x <= star.X + 22; x++)
            {
                if (Distance((x, y), star) is >= 13 and <= 22)
                {
                    differences.Add((At(picture)(1, x + 1, y) - At(picture)(1, x, y)) / Noise);
                }
            }
        }

        var middle = differences.Order().ElementAt(differences.Count / 2);
        return 1.4826 * differences.Select(one => Math.Abs(one - middle)).Order().ElementAt(differences.Count / 2) / Math.Sqrt(2);
    }

    // Stars so bright that a halo is a small part of their light.
    private static (int X, int Y, double Light)[] Bright(params (int X, int Y)[] places) => Array.ConvertAll(places, static place => (place.X, place.Y, 1e6));

    [Theory]
    [InlineData(Holder.Starless, Kind.Flat, 3.0, 3)]
    [InlineData(Holder.Starless, Kind.Flat, 12.0, 3)]
    [InlineData(Holder.Starless, Kind.Flat, 30.0, 3)]
    [InlineData(Holder.Starless, Kind.Flat, 12.0, 1)]
    [InlineData(Holder.Starless, Kind.Hollow, 12.0, 3)]
    [InlineData(Holder.Starless, Kind.Hollow, 30.0, 3)]
    [InlineData(Holder.Stars, Kind.Flat, 3.0, 3)]
    [InlineData(Holder.Stars, Kind.Flat, 12.0, 3)]
    [InlineData(Holder.Stars, Kind.Flat, 30.0, 3)]
    [InlineData(Holder.Stars, Kind.Flat, 12.0, 1)]
    [InlineData(Holder.Stars, Kind.Hollow, 12.0, 3)]
    [InlineData(Holder.Stars, Kind.Hollow, 30.0, 3)]
    public void AHaloGoesAndTheSkyAndTheStarStay(Holder holder, Kind kind, double height, int channels)
    {
        // The faintest over a sky as calm as real ones are where there is little nebula. Over a more uneven one it may stay: the tenth of it that would show that it does not end is less than what
        // such a sky does by itself.
        var field = Drawn(holder, channels, cloudsInNoises: height < 5 ? 0.3 : 1, glow: 8, Bright([.. WithHalo, .. Without]));
        foreach (var star in WithHalo)
        {
            AddHalo(field.Of(holder), star, kind, height);
        }

        var (starless, stars) = field.Pictures();
        var (plate, light, halos) = HaloRemoval.Apply(starless, stars, TestContext.Current.CancellationToken);

        halos.Select(static halo => ((int)halo.X, (int)halo.Y)).ShouldBe(WithHalo, ignoreOrder: true, "each star with a halo, and no other");
        halos.ShouldAllBe(static halo => halo.RadiusPx > 23 && halo.RadiusPx < 26, "24 px is where their light falls to half");
        foreach (var star in WithHalo)
        {
            var (before, after) = (LeftOver(starless, stars, field, star), LeftOver(plate, light, field, star));
            var sky = Over(At(plate), At(field.Truth), channels, star, 0, 24);
            output.WriteLine($"{star}: {before:0.00} noises over the truth, then {after:0.00}; the starless picture {sky:0.00}");
            // Under zero for a hollow disc among the stars: it is lower where the star's glow is read than inside its edge, which is what is taken off that reading.
            after.ShouldBeInRange(-0.8, 1.2);
            sky.ShouldBeInRange(-0.5, 1);
        }

        // Stars are never less than nothing (#2433): no pixel of their picture that held something or nothing holds less than nothing now.
        EachPixel(channels, (c, x, y) =>
        {
            if (field.Stars[c][y, x] >= 0 && light.GetChannelSpan(c)[(y * Side) + x] < 0)
            {
                Assert.Fail($"the stars' picture is under zero in channel {c} at {x}, {y}");
            }
        });

        // Far from them nothing moved, to the bit.
        foreach (var (now, was) in new[] { (plate, field.Starless), (light, field.Stars) })
        {
            EachPixel(channels, (c, x, y) =>
            {
                if (now.GetChannelSpan(c)[(y * Side) + x] != was[c][y, x] && !WithHalo.Any(star => Distance((x, y), star) <= 70))
                {
                    Assert.Fail($"channel {c} at {x}, {y} changed, and no halo is near");
                }
            });
        }
    }

    [Theory]
    [InlineData(Holder.Starless)]
    [InlineData(Holder.Stars)]
    public void PicturesWithoutAHaloComeBackAsTheyAre(Holder holder)
    {
        var (starless, stars) = Drawn(holder, 3, cloudsInNoises: 1, glow: 40, Bright([.. WithHalo, .. Without])).Pictures();

        var (plate, light, halos) = HaloRemoval.Apply(starless, stars, TestContext.Current.CancellationToken);

        halos.ShouldBeEmpty();
        plate.ShouldBeSameAs(starless);
        light.ShouldBeSameAs(stars);
        var none = Picture(Image.CreateChannelData(3, Side, Side));
        HaloRemoval.Apply(starless, none, TestContext.Current.CancellationToken).Stars.ShouldBeSameAs(none, "and those without a star");
    }

    /// <summary>The same disc over a dark sky and over a bright one: how much of it is left does not depend on how bright the sky is.</summary>
    [Theory]
    [InlineData(Holder.Starless, 17.0)]
    [InlineData(Holder.Starless, 24.0)]
    [InlineData(Holder.Stars, 24.0)]
    public void WhatComesOffDoesNotDependOnTheLevelOfTheSky(Holder holder, double radius)
    {
        var left = Array.ConvertAll([0f, 400f, 5000f], skyInNoises =>
        {
            var field = Drawn(holder, 3, cloudsInNoises: 0.5, glow: 8, Bright([Middle, .. Without]));
            var more = (skyInNoises * Noise) - Sky;
            EachPixel(3, (c, x, y) => (field.Truth[c][y, x], field.Starless[c][y, x]) = (field.Truth[c][y, x] + more, field.Starless[c][y, x] + more));
            AddHalo(field.Of(holder), Middle, Kind.Flat, 19, radius: radius);

            var (starless, stars) = field.Pictures();
            var (plate, light, halos) = HaloRemoval.Apply(starless, stars, TestContext.Current.CancellationToken);

            halos.ShouldHaveSingleItem($"the disc over a sky of {skyInNoises} noises");
            return Over(At(plate), At(field.Truth), 3, Middle, 0, radius);
        });

        output.WriteLine($"left over the truth in the starless picture over a sky of 0, 400 and 5000 noises: {left[0]:0.00}, {left[1]:0.00}, {left[2]:0.00}");
        foreach (var at in left)
        {
            at.ShouldBe(left[0], 0.05);
            at.ShouldBeInRange(-0.5, 1.5);
        }
    }

    /// <summary>What a nebula can look like at a star, which it knows nothing of, or which it lies round.</summary>
    public enum NotAHalo
    {
        CloudThatEndsAtTheStar,
        ThreadThroughTheStar,
        Slope,
        RisesTowardsTheStar,
        SoftGlow,
        FlatRoundTheStarAndFades,
        TwoWings,
        ShellWithAGap,
    }

    [Theory]
    [InlineData(NotAHalo.CloudThatEndsAtTheStar, Holder.Starless)]
    [InlineData(NotAHalo.ThreadThroughTheStar, Holder.Starless)]
    [InlineData(NotAHalo.Slope, Holder.Starless)]
    [InlineData(NotAHalo.RisesTowardsTheStar, Holder.Starless)]
    [InlineData(NotAHalo.SoftGlow, Holder.Starless)]
    [InlineData(NotAHalo.FlatRoundTheStarAndFades, Holder.Starless)]
    [InlineData(NotAHalo.TwoWings, Holder.Starless)]
    [InlineData(NotAHalo.ShellWithAGap, Holder.Starless)]
    [InlineData(NotAHalo.CloudThatEndsAtTheStar, Holder.Stars)]
    [InlineData(NotAHalo.ThreadThroughTheStar, Holder.Stars)]
    [InlineData(NotAHalo.Slope, Holder.Stars)]
    [InlineData(NotAHalo.RisesTowardsTheStar, Holder.Stars)]
    [InlineData(NotAHalo.SoftGlow, Holder.Stars)]
    [InlineData(NotAHalo.FlatRoundTheStarAndFades, Holder.Stars)]
    [InlineData(NotAHalo.TwoWings, Holder.Stars)]
    [InlineData(NotAHalo.ShellWithAGap, Holder.Stars)]
    public void ANebulaIsNoHalo(NotAHalo what, Holder holder)
    {
        // The light of NGC 2023 round its star, as it stands in a stack: how high at how many pixels from it, against the noise. And that of a nebula in the Horsehead's field that is
        // flat round its star, all colours together. The last two end as sharply as a halo does, and only their sides tell: two of them nine times as high as the two others, or a quarter of it half as high.
        double[] at = [0, 5, 9, 13, 17, 21, 25, 29, 33, 37, 42, 48, 60], high = [120, 110, 80.6, 61, 47.2, 36.1, 32.8, 28.2, 21.2, 12.4, 6.4, 2.4, 0];
        double[] atFlat = [0, 27, 29, 31, 33, 35, 37, 39, 42, 48, 54, 64, 80], highFlat = [8, 7.7, 6.5, 5.7, 5.1, 4.5, 3.7, 3.2, 2.5, 2.2, 1.4, 0.8, 0];
        var field = Drawn(holder, 3, cloudsInNoises: 0.5, glow: 40, Bright(WithHalo));
        foreach (var plane in field.Of(holder))
        {
            for (var y = Middle.Y - 100; y < Middle.Y + 100; y++)
            {
                for (var x = Middle.X - 100; x < Middle.X + 100; x++)
                {
                    var (dx, dy, r) = (x - Middle.X, y - Middle.Y, Distance((x, y), Middle));
                    var edge = 1 / (1 + Math.Exp((r - 24) / 1.2));
                    var fades = Math.Clamp((100 - Math.Max(Math.Abs(dx), Math.Abs(dy))) / 30.0, 0, 1);
                    plane[y, x] += (float)(Noise * fades * (what switch
                    {
                        NotAHalo.CloudThatEndsAtTheStar => 12 / (1 + Math.Exp(-dx / 3.0)),
                        NotAHalo.ThreadThroughTheStar => 12 * Math.Exp(-Math.Pow((dx + (0.5 * dy)) / 5.0, 2)),
                        NotAHalo.Slope => 0.15 * dx,
                        NotAHalo.RisesTowardsTheStar => GiantMath.Read(at, high, r),
                        NotAHalo.FlatRoundTheStarAndFades => 3 * GiantMath.Read(atFlat, highFlat, r) / Math.Sqrt(3),
                        NotAHalo.TwoWings => 25 * edge * (1 + (0.8 * Math.Cos(2 * Math.Atan2(dy, dx)))),
                        NotAHalo.ShellWithAGap => 15 * edge * (dx > 0 && dy > 0 ? 0.45 : 1),
                        _ => 30 * Math.Exp(-Math.Pow(r / 16, 1.3)),
                    }));
                }
            }
        }

        var (starless, stars) = field.Pictures();
        var (plate, light, halos) = HaloRemoval.Apply(starless, stars, TestContext.Current.CancellationToken);

        halos.ShouldBeEmpty();
        plate.ShouldBeSameAs(starless);
        light.ShouldBeSameAs(stars);
    }

    [Theory]
    [InlineData(Holder.Starless)]
    [InlineData(Holder.Stars)]
    public void ADiscWithMoreLightThanItsStarCanThrowIsNotTheStars(Holder holder)
    {
        // A planetary nebula: a disc as round and flat as any halo, and a star in its middle with a quarter of its light, or ten times as much.
        var its = 12 * 3 * Math.PI * 24 * 24;
        foreach (var (light, halos) in new[] { (its / 4, 0), (its * 10, 1) })
        {
            var field = Drawn(holder, 3, cloudsInNoises: 0.5, glow: 40, [(Middle.X, Middle.Y, light), .. Bright(Without)]);
            AddHalo(field.Of(holder), Middle, Kind.Flat, 12, lopsided: 0);
            var (starless, stars) = field.Pictures();

            HaloRemoval.Apply(starless, stars, TestContext.Current.CancellationToken).Halos.Length.ShouldBe(halos);
        }
    }

    [Fact]
    public void WhereAHaloIsWeakerNoHoleIsLeft()
    {
        var field = Drawn(Holder.Starless, 3, cloudsInNoises: 0, glow: 0, Bright([Middle, .. Without]));
        AddHalo(field.Starless, Middle, Kind.Flat, 20, lopsided: 0);
        // A small notch in the disc, narrower than what its shape is told by: nothing stood there to be taken off.
        EachPixel(3, (c, x, y) =>
        {
            if (Distance((x, y), Middle) < 90 && Math.Abs(Math.Atan2(y - Middle.Y, x - Middle.X)) < Math.PI / 15)
            {
                field.Starless[c][y, x] = field.Truth[c][y, x];
            }
        });

        var (starless, stars) = field.Pictures();
        var (plate, light, halos) = HaloRemoval.Apply(starless, stars, TestContext.Current.CancellationToken);

        halos.Length.ShouldBe(1);
        LeftOver(plate, light, field, (Middle.X + 19, Middle.Y), 2).ShouldBeGreaterThan(-1.5);
        LeftOver(plate, light, field, (Middle.X - 15, Middle.Y), 6).ShouldBeLessThan(2);
    }

    [Theory]
    [InlineData(Holder.Starless)]
    [InlineData(Holder.Stars)]
    public void AStarInABrighterOnesHaloKeepsItsLight(Holder holder)
    {
        var neighbour = (X: Middle.X + 14, Y: Middle.Y + 6);
        var field = Drawn(holder, 3, cloudsInNoises: 0.5, glow: 40, [(Middle.X, Middle.Y, 1e6), (neighbour.X, neighbour.Y, 5e5), .. Bright(Without)]);
        AddHalo(field.Of(holder), Middle, Kind.Flat, 20);

        var (starless, stars) = field.Pictures();
        var (plate, light, halos) = HaloRemoval.Apply(starless, stars, TestContext.Current.CancellationToken);

        halos.ShouldHaveSingleItem().X.ShouldBe(Middle.X);
        LeftOver(plate, light, field, Middle).ShouldBeInRange(-0.7, 1.7);
        // It has some 4,000 noises on each of these pixels.
        LeftOver(plate, light, field, neighbour, 6).ShouldBeInRange(-6, 6);
    }

    /// <summary>The brighter one's halo hides the other's edge on one side. Asked only in the pictures as they came, the other kept its own.</summary>
    [Theory]
    [InlineData(28, 12)]
    [InlineData(37, 16)]
    [InlineData(40, 17)]
    public void OfTwoStarsCloseTogetherBothLoseTheirHalos(int right, int down)
    {
        var other = (X: Middle.X + right, Y: Middle.Y + down);
        var field = Drawn(Holder.Starless, 3, cloudsInNoises: 0.5, glow: 40, [(Middle.X, Middle.Y, 1e6), (other.X, other.Y, 5e5), .. Bright(Without)]);
        AddHalo(field.Starless, Middle, Kind.Flat, 12);
        AddHalo(field.Starless, other, Kind.Flat, 12);

        var (starless, stars) = field.Pictures();
        var (plate, light, halos) = HaloRemoval.Apply(starless, stars, TestContext.Current.CancellationToken);

        halos.Select(static halo => ((int)halo.X, (int)halo.Y)).ShouldBe([Middle, other]);
        foreach (var star in new[] { Middle, other })
        {
            output.WriteLine($"{star}: {LeftOver(starless, stars, field, star, 22):0.0} noises over the truth, then {LeftOver(plate, light, field, star, 22):0.00}");
            LeftOver(plate, light, field, star, 22).ShouldBeInRange(-1, 3);
        }
    }

    [Fact]
    public void TheGrainThatWentWithAHaloGoesBackToTheSky()
    {
        var field = Drawn(Holder.Stars, 3, cloudsInNoises: 0.5, glow: 3, Bright([Middle, .. Without]));
        AddHalo(field.Stars, Middle, Kind.Flat, 12);

        var (starless, stars) = field.Pictures();
        var (plate, light, halos) = HaloRemoval.Apply(starless, stars, TestContext.Current.CancellationToken);

        halos.Length.ShouldBe(1);
        output.WriteLine($"grain of the starless picture {GrainOf(starless, Middle):0.00}, then {GrainOf(plate, Middle):0.00}; of the stars' {GrainOf(stars, Middle):0.00}, then {GrainOf(light, Middle):0.00}");
        GrainOf(starless, Middle).ShouldBeLessThan(0.1, "premise: the star removal took it");
        GrainOf(plate, Middle).ShouldBeInRange(0.6, 1.2);
        GrainOf(light, Middle).ShouldBeLessThan(0.4);
        // Another star's stays where it is, for nothing was taken off there.
        GrainOf(plate, Without[0]).ShouldBe(GrainOf(starless, Without[0]));
    }

    [Fact]
    public void WhatIsLeftOfTheStarsOwnGlowGoesToTheStars()
    {
        // The star removal left a tenth of the star's glow in the starless picture, under the halo.
        var field = Drawn(Holder.Stars, 3, cloudsInNoises: 0.5, glow: 40, Bright([Middle, .. Without]));
        var left = Copy(field.StarLight);
        EachPixel(3, (c, x, y) =>
        {
            var r = Distance((x, y), Middle);
            var part = r is >= 6 and < 60 ? 0.1f * left[c][y, x] : 0;
            field.Starless[c][y, x] += part;
            field.Stars[c][y, x] -= part;
        });
        AddHalo(field.Starless, Middle, Kind.Flat, 25);

        var (starless, stars) = field.Pictures();
        var (plate, light, halos) = HaloRemoval.Apply(starless, stars, TestContext.Current.CancellationToken);

        halos.Length.ShouldBe(1);
        var (before, after) = (Over(At(field.Stars), At(field.StarLight), 3, Middle, 10, 18), Over(At(light), At(field.StarLight), 3, Middle, 10, 18));
        output.WriteLine($"the stars' picture against their light 10 to 18 px out: {before:0.00} noises, then {after:0.00}; the starless one over the sky {Over(At(plate), At(field.Truth), 3, Middle, 10, 18):0.00}");
        before.ShouldBeLessThan(-0.4, "premise: a tenth of it is missing there");
        after.ShouldBeGreaterThan(-0.3);
        Over(At(plate), At(field.Truth), 3, Middle, 10, 18).ShouldBeInRange(-0.5, 0.6);
        LeftOver(plate, light, field, Middle).ShouldBeInRange(-0.7, 1.6);
    }

    [Theory]
    [InlineData(Holder.Starless)]
    [InlineData(Holder.Stars)]
    public void PixelsWithoutDataStayAsTheyAreAndTheInputsAreNotWrittenTo(Holder holder)
    {
        var field = Drawn(holder, 3, cloudsInNoises: 0.5, glow: 8, Bright([Middle, .. Without]));
        AddHalo(field.Of(holder), Middle, Kind.Flat, 20);
        foreach (var plane in field.Starless)
        {
            for (var x = 0; x < Side; x++)
            {
                (plane[Middle.Y + 30, x], plane[Middle.Y + 31, x]) = (float.NaN, 0f);
            }
        }

        var (starlessAsItCame, starsAsTheyCame) = (Copy(field.Starless), Copy(field.Stars));
        var (starless, stars) = field.Pictures();
        var (plate, light, halos) = HaloRemoval.Apply(starless, stars, TestContext.Current.CancellationToken);

        halos.Length.ShouldBe(1);
        for (var c = 0; c < 3; c++)
        {
            plate.GetChannelSpan(c).Slice((Middle.Y + 30) * Side, Side).ToArray().ShouldAllBe(static value => float.IsNaN(value));
            plate.GetChannelSpan(c).Slice((Middle.Y + 31) * Side, Side).ToArray().ShouldAllBe(static value => value == 0);
            light.GetChannelSpan(c).Slice((Middle.Y + 30) * Side, 2 * Side).SequenceEqual(stars.GetChannelSpan(c).Slice((Middle.Y + 30) * Side, 2 * Side)).ShouldBeTrue();
            starless.GetChannelSpan(c).SequenceEqual(MemoryMarshal.CreateReadOnlySpan(ref starlessAsItCame[c][0, 0], starlessAsItCame[c].Length)).ShouldBeTrue();
            stars.GetChannelSpan(c).SequenceEqual(MemoryMarshal.CreateReadOnlySpan(ref starsAsTheyCame[c][0, 0], starsAsTheyCame[c].Length)).ShouldBeTrue();
        }
    }

    /// <summary>A remover that cuts everything at a little over the sky: the cores of narrow stars go, and what stands lower round them stays, as a halo does.</summary>
    private sealed class CutAtACeiling : IStarRemover
    {
        public string Name => "Test/Ceiling";

        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
        {
            var planes = Image.CreateChannelData(input.ChannelCount, input.Height, input.Width);
            var most = 0f;
            for (var c = 0; c < planes.Length; c++)
            {
                var from = input.GetChannelSpan(c);
                var sorted = from.ToArray();
                Array.Sort(sorted);
                var ceiling = sorted[sorted.Length / 2] * 1.1f;
                var to = MemoryMarshal.CreateSpan(ref planes[c][0, 0], planes[c].Length);
                for (var i = 0; i < to.Length; i++)
                {
                    to[i] = Math.Min(from[i], ceiling);
                }

                most = Math.Max(most, ceiling);
            }

            return Task.FromResult(new Image(planes, BitDepth.Float32, most, 0f, 0f, input.ImageMeta));
        }
    }

    // A photo of stars on the drawn sky, those of WithHalo with a disc round them; and the same without the discs.
    private static (Image Photo, Field Field) Photo()
    {
        var field = Drawn(Holder.Starless, 3, cloudsInNoises: 0.5, glow: 0, Bright([.. WithHalo, .. Without]));
        foreach (var star in WithHalo)
        {
            AddHalo(field.Starless, star, Kind.Flat, 15);
        }

        return (Picture(Sum(field.Starless, field.Stars)), field);
    }

    private static void ShouldBeTheSame(Image actual, Image expected)
    {
        actual.Shape.ShouldBe(expected.Shape);
        for (var c = 0; c < expected.ChannelCount; c++)
        {
            actual.GetChannelSpan(c).SequenceEqual(expected.GetChannelSpan(c)).ShouldBeTrue($"channel {c}");
        }
    }

    private static Image Read(string? path)
    {
        Image.TryReadFitsFile(path.ShouldNotBeNull(), out var image).ShouldBeTrue();
        return image.ShouldNotBeNull();
    }

    [Fact(Timeout = 120_000)]
    public async Task AskedForItIsTheLastStepOfAStarRemovalInAProjectAndOnTheCommandLine()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("halo-step-").FullName;
        var path = Path.Combine(folder, "photo.fits");
        var (photo, field) = Photo();
        photo.WriteToFitsFile(path);
        var plain = new JsonObject { ["catalogue"] = "none", ["protectCores"] = false };
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("plain", path, WorkbenchFixtures.Edit(RemoveStarsOperation.Id, plain)),
            WorkbenchFixtures.Picture("clean", path, WorkbenchFixtures.Edit(RemoveStarsOperation.Id, new JsonObject { ["catalogue"] = "none", ["protectCores"] = false, ["removeHalos"] = true }))), ct);
        var said = new List<string>();
        var runner = new WorkbenchRunner(new OperationCatalog([new RemoveStarsOperation(new CutAtACeiling())]));

        var report = await runner.RunAsync(folder, new WorkbenchRunOptions { Say = said.Add }, ct);

        report.Succeeded.ShouldBeTrue(string.Join("; ", report.Images.SelectMany(static image => image.Steps).Select(static step => step.Message)));
        said.ShouldContain(line => line.Contains("5 halos taken off", StringComparison.Ordinal));
        var (without, clean) = (report.Images[0].Steps[0], report.Images[1].Steps[0]);
        without.CommandLine.ShouldNotContain("--remove-halos");
        clean.CommandLine.ShouldContain("--remove-halos");
        var (plate, cleaned) = (Read(without.Output), Read(clean.Output));
        foreach (var star in WithHalo)
        {
            Over(At(plate), At(field.Truth), 3, star, 5, 20).ShouldBeGreaterThan(12);
            // What is left of the star, cut at the ceiling, stands in the middle of it.
            Over(At(cleaned), At(field.Truth), 3, star, 5, 20).ShouldBeLessThan(1.5);
        }

        // The step's own command line writes the same picture.
        var host = Substitute.For<IConsoleHost>();
        var image = new ImageSubCommand(host, new SharpenPipeline(), new CutAtACeiling(), Substitute.For<IGradientCorrector>(), Substitute.For<IBackgroundExtractor>(),
            new MasterPreviewRenderer(catalogDb: null, NullLogger.Instance)).Build();
        var line = clean.CommandLine.ToArray();
        var written = Path.Combine(folder, "by-hand.fits");
        line[Array.IndexOf(line, "-o") + 1] = written;
        (await image.Parse(line[2..]).InvokeAsync(cancellationToken: ct)).ShouldBe(0);
        ShouldBeTheSame(Read(written), cleaned);
    }

    [Fact(Timeout = 120_000)]
    public async Task AnEnhanceTakesThemOffBothItsPicturesAndDoesNotPutThemBack()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipeline = new SharpenPipeline(starRemover: new CutAtACeiling());
        SharpenRequest Request() => new(Photo().Photo, [new RemoveStarsStep(), new RecombineStep()], KeepIntermediates: SharpenIntermediates.StarsAndStarlessLineage);

        var plain = await pipeline.ProcessAsync(Request(), EnhanceOptions.Default, cancellationToken: ct);
        var clean = await pipeline.ProcessAsync(Request(), EnhanceOptions.Default with { RemoveHalos = true }, cancellationToken: ct);

        var (plate, stars, halos) = HaloRemoval.Apply(plain.Starless.ShouldNotBeNull(), plain.StarsOnly.ShouldNotBeNull(), ct);
        halos.Length.ShouldBe(WithHalo.Length);
        ShouldBeTheSame(clean.Starless.ShouldNotBeNull(), plate);
        ShouldBeTheSame(clean.StarsOnly.ShouldNotBeNull(), stars);
        // Put together again the picture has its stars, and no halo.
        var final = clean.Final.ShouldNotBeNull();
        foreach (var (x, y) in WithHalo)
        {
            At(final)(1, x, y).ShouldBe(At(plate)(1, x, y) + At(stars)(1, x, y), 1e-6f);
        }
    }

    /// <summary>A step that does not ask for it keeps the settings' text it had before there was the setting, and with it its key and its stored result.</summary>
    [Fact]
    public void OffTheSettingIsNoPartOfAStepsSettingsText()
    {
        IOperation[] operations = [new RemoveStarsOperation(new CutAtACeiling()), new EnhanceOperation(new SharpenPipeline())];
        foreach (var operation in operations)
        {
            operation.DefaultSettings.ShouldNotContain("removeHalos", Case.Sensitive, operation.Description.Id);
            OperationSettingsForm.Describe(operation).Single(static field => field.Name == "removeHalos").Default.ShouldBe("false", operation.Description.Id);
        }

        JsonSerializer.Serialize(new RemoveStarsSettings { RemoveHalos = true }, OperationSettingsJsonContext.Default.RemoveStarsSettings).ShouldContain("\"removeHalos\":true");
        JsonSerializer.Serialize(new EnhanceSettings { RemoveHalos = true }, OperationSettingsJsonContext.Default.EnhanceSettings).ShouldContain("\"removeHalos\":true");
    }

    [Fact]
    public void TheEnhancesSettingReachesItsOptionsItsLineAndTheStepsItIsLaidOutIn()
    {
        var asked = new EnhanceSettings { RemoveHalos = true };
        EnhanceOperation.TryOptions(asked, out var options, out _).ShouldBeTrue();
        options.RemoveHalos.ShouldBeTrue();
        EnhanceOperation.TryOptions(new EnhanceSettings(), out var plain, out _).ShouldBeTrue();
        plain.RemoveHalos.ShouldBeFalse("nothing is taken off unless it is asked for");

        var enhance = new EnhanceOperation(new SharpenPipeline());
        enhance.CommandLine(asked, ["in.fits"], "out.fits").ShouldContain("--remove-halos");
        enhance.CommandLine(new EnhanceSettings(), ["in.fits"], "out.fits").ShouldNotContain("--remove-halos");

        var program = LinearEnhanceProgram.For(new EnhanceCapabilities(Deblur: false, GradientCorrection: false, StarRemoval: true, StellarSharpen: false, Deconvolve: false, Denoise: false));
        var photo = Photo().Photo;
        foreach (var (settings, expected) in new[] { (asked, true), (new EnhanceSettings(), false) })
        {
            var (images, refusal) = EnhanceChain.ImagesFor(program, settings, photo, "night", new ProjectImage { Path = "in.fits" });
            refusal.ShouldBeNull();
            var split = images.SelectMany(static image => image.Edits).Single(static edit => edit.Operation == RemoveStarsOperation.Id);
            (split.Settings?["removeHalos"]?.GetValue<bool>() ?? false).ShouldBe(expected);
        }
    }
}

using System;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Dew on the sensor (#2573). The M42 of 2022-12-03 had thirty-seven droplets: black rings about a bright middle that stayed at their place on the sensor, shrank and were gone from its last two lights. The first
/// sixteen of the 31 held them over the same sky, so its stack had seventeen black rings. Drawn here: what is on the sensor and what is in the sky, by where each stays.
/// </summary>
public sealed class SensorDropletsTests(ITestOutputHelper output)
{
    private const int Size = 512;
    private const float Sky = 1000f, Noise = 20f;
    private static readonly Vector2 Nebula = new(150f, 330f);

    // The last lies on the drawn nebula, where even its ring is no darker than the darkest sky of the light.
    private static readonly Spot[] Dew = [new(101.3, 120.8, 5), new(240.1, 260.4, 7), new(402.6, 95.2, 10), new(330.5, 420.9, 18), new(150.2, 345.7, 7)];

    // Three pointings, the last on the other side of the pier; and how much of a droplet each light still shows.
    private static readonly Matrix3x2[] Night = [.. Enumerable.Range(0, 12).Select(static i => i < 5 ? Matrix3x2.Identity : i < 9 ? Matrix3x2.CreateTranslation(31f, -44f) : Matrix3x2.CreateRotation(MathF.PI, new Vector2(Size / 2f)))];
    private static readonly float[] Fading = [1f, 1f, 1f, 1f, 1f, 0.9f, 0.7f, 0.5f, 0.3f, 0.12f, 0f, 0f];

    // A shadow through which the sky can still be seen: its ring lets two thirds of the light through.
    private const float Pale = 0.36f;

    /// <summary>
    /// How dark a light's sky is anywhere, and round each place, is looked for near the last one's and in rows that are blurred as they are read: it is what sorting the values of the whole says.
    /// </summary>
    [Theory]
    [InlineData(300, 210)]
    [InlineData(97, 64)]
    [InlineData(78, 60)] // blocks of 39, of which 32 are taken sixteen at a time and the rest one by one
    [InlineData(65, 33)]
    public void TheDarkestSkyIsThatOfTheSortedValues(int columns, int rows)
    {
        var random = new Random(9);
        var quads = new float[columns * rows];
        for (var i = 0; i < quads.Length; i++)
        {
            // A sky that grows brighter across and down, a dark corner, and stars.
            var (x, y) = (i % columns, i / columns);
            quads[i] = 1000f + (0.4f * x) + (1.5f * y) - (x < 40 && y < 30 ? 150f : 0f) + (Noise * (random.NextSingle() + random.NextSingle() - 1f)) + (random.Next(200) == 0 ? 5000f : 0f);
        }

        float[] calm = [.. quads];
        BoxBlur.Thrice(calm, columns, rows, SensorDroplets.CalmReach);
        float[] some = [.. from y in Enumerable.Range(0, rows)
                           from x in Enumerable.Range(0, columns)
                           where y % SensorDroplets.Every == 0 && x % SensorDroplets.Every == 0 && y >= SensorDroplets.Every && x >= SensorDroplets.Every && y < rows - SensorDroplets.Every && x < columns - SensorDroplets.Every
                           orderby calm[(y * columns) + x]
                           select calm[(y * columns) + x]];
        SensorDroplets.DarkestSky(quads, columns, rows).ShouldBe(some[(int)(SensorDroplets.DarkestPart * (some.Length - 1))]);

        var grid = BlockGrid.For(columns, rows, SensorDroplets.RoundQuads);
        // Whatever noise the caller states: it says how far round the last block's value the next one's is looked for.
        foreach (var noise in new[] { Noise / 3f, 1e-3f, 1e6f, 0f })
        {
            var round = SensorDroplets.DarkestRoundAbout(quads, columns, rows, noise).Of(0);
            for (var block = 0; block < grid.Blocks; block++)
            {
                float[] its = [.. from y in Enumerable.Range(0, rows)
                                  from x in Enumerable.Range(0, columns)
                                  where y % 2 == 0 && x % 2 == 0 && grid.BlockOf(x, y) == block
                                  orderby quads[(y * columns) + x]
                                  select quads[(y * columns) + x]];
                round[block].ShouldBe(its[(int)(SensorDroplets.DarkestTenth * (its.Length - 1))], $"block {block} of {grid.Blocks}, for a noise of {noise}");
            }
        }
    }

    /// <summary>The quads and their means are worked out many at a time, and are to the bit what they are one by one: at the edges, beside photosites without a value, in photos of any width.</summary>
    [Theory]
    [InlineData(64, 40)]
    [InlineData(203, 57)]
    [InlineData(19, 11)]
    public void QuadsAndTheirMeansAreThoseOfOneAtATime(int width, int height)
    {
        var random = new Random(6);
        var plane = new float[height, width];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                plane[y, x] = random.Next(50) switch { 0 => float.NaN, 1 => float.PositiveInfinity, _ => 1000f + (90f * (x % 2)) + (200f * random.NextSingle()) };
            }
        }
        var light = new Image([plane], BitDepth.Float32, 65535f, 0f, 0f, new ImageMeta { SensorType = SensorType.RGGB });
        var (columns, rows) = (width / 2, height / 2);
        foreach (float[] levels in new float[][] { [1100f, 1190f, 1100f, 1190f], [1100f, 0f, 1100f, 1190f] })
        {
            var quads = new float[columns * rows];
            for (var row = 0; row < rows; row++)
            {
                SensorDroplets.QuadsOf(light, levels, row, quads.AsSpan(row * columns, columns));
            }
            var means = new float[columns * rows];
            SensorDroplets.MeansOf(quads, means, columns, rows);

            for (var y = 0; y < rows; y++)
            {
                for (var x = 0; x < columns; x++)
                {
                    quads[(y * columns) + x].ShouldBe(SensorDroplets.QuadAt(light, levels, x, y), $"the quad ({x}, {y})");
                    var (sum, n) = (0f, 0);
                    for (var row = Math.Max(0, y - 1); row <= Math.Min(rows - 1, y + 1); row++)
                    {
                        for (var column = Math.Max(0, x - 1); column <= Math.Min(columns - 1, x + 1); column++)
                        {
                            (sum, n) = (sum + quads[(row * columns) + column], n + 1);
                        }
                    }
                    means[(y * columns) + x].ShouldBe(sum / n, $"the mean about ({x}, {y})");
                }
            }
        }
    }

    [Fact]
    public void ADropletHasNoDataInTheLightsThatShowItAndInNoOther()
    {
        Image[] lights = [.. Night.Select((t, i) => Light(i, t, [], [.. Dew.Select(d => d with { Strength = Fading[i] })]))];

        var places = SensorDroplets.OnTheSensor([.. lights.Select((l, i) => (SensorDroplets.PatchesOn(l), Night[i]))], Size, Size);

        output.WriteLine(string.Join("; ", places.Select(static p => $"({p.X:0.0},{p.Y:0.0}) r {p.Radius:0.0}")));
        places.Length.ShouldBe(Dew.Length);
        LeastOfSix(lights[0], Dew[4], Dew[4].Radius).ShouldBeGreaterThan(LeastOfSix(lights[0], new Spot(40, 60, 0), 25), "the ring on the nebula is brighter than plain sky, or this scene does not show that");
        foreach (var droplet in Dew)
        {
            places.Count(p => Math.Abs(p.X - droplet.X) < 1.5 && Math.Abs(p.Y - droplet.Y) < 1.5 && p.Radius >= droplet.Radius && p.Radius <= droplet.Radius + 8).ShouldBe(1, $"the droplet at ({droplet.X}, {droplet.Y})");
        }
        for (var i = 0; i < lights.Length; i++)
        {
            var without = SensorDroplets.Without(lights[i], places);
            if (Fading[i] == 0f)
            {
                without.ShouldBeSameAs(lights[i], "a light that shows none is left as it is");
                continue;
            }
            var (plane, was) = (without.GetChannelArray(0), lights[i].GetChannelArray(0));
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    if (float.IsNaN(plane[y, x]))
                    {
                        places.Any(p => Far(p.X, p.Y, x, y) <= p.Radius).ShouldBeTrue();
                        continue;
                    }
                    plane[y, x].ShouldBe(was[y, x]);
                    // A tenth of its shadow can hardly be seen on one light, and stands in the stack where most lights have it. On the slope of the nebula a third has to go.
                    Dew.Any(d => Fading[i] >= (IsOnTheNebula(d, Night[i]) ? 0.3f : 0.12f) && Far(d.X, d.Y, x, y) <= d.Radius).ShouldBeFalse($"light {i} has data at ({x}, {y}), under a droplet");
                }
            }
        }
    }

    /// <summary>The first droplets of a night that stood at one pointing: nothing but their going tells them.</summary>
    [Fact]
    public void ADropletThatGoesWhileTheSkyStandsStillIsOnTheSensor()
    {
        var lights = Enumerable.Range(0, 9).Select(static i => SensorDroplets.PatchesOn(Light(i, Matrix3x2.Identity, [], [.. Dew.Select(d => d with { Strength = i < 5 ? 1f : 0f })])));

        SensorDroplets.OnTheSensor([.. lights.Select(static p => (p, Matrix3x2.Identity))], Size, Size).Length.ShouldBe(Dew.Length);
    }

    /// <summary>
    /// A stack of the M42 took seventeen lights by itself, and one of them looked elsewhere: thirteen black rings stayed for want of a second. One is enough, and for a drizzle too. Where its photosites land on the
    /// very middle of cells it has red for one cell in four: the others are filled, which is better than a black ring, and a pale shadow stays.
    /// </summary>
    [Theory]
    [InlineData(30.5f, -43.5f, true)]
    [InlineData(31.02f, -44.01f, true)]
    [InlineData(31f, -44f, false)]
    public void OneLightThatShowsTheSkyIsEnough(float dx, float dy, bool isReachedByADrizzle)
    {
        var places = SensorDroplets.OnTheSensor(NightThatMovedOnce(dx, dy, Dew), Size, Size);

        output.WriteLine(string.Join("; ", places));
        places.Length.ShouldBe(Dew.Length);
        places.ShouldAllBe(static place => place.TakesMostOfTheLight);
        places.ShouldAllBe(place => place.IsReachedByADrizzle == isReachedByADrizzle);
        SensorDroplets.ForADrizzle(places).Length.ShouldBe(Dew.Length);

        // Two that lie on plain sky.
        var pale = SensorDroplets.OnTheSensor(NightThatMovedOnce(dx, dy, [Dew[0] with { Strength = Pale }, Dew[2] with { Strength = Pale }]), Size, Size);
        pale.Length.ShouldBe(2);
        pale.ShouldAllBe(static place => !place.TakesMostOfTheLight);
        SensorDroplets.ForADrizzle(pale).Length.ShouldBe(isReachedByADrizzle ? 2 : 0);
    }

    /// <summary>
    /// A dataset integrates halves of a session too. The one light that shows the sky is in one half only, so the other would have a hole: pale shadows stay. With two such lights, one in each half, they go. A droplet, which hides
    /// its sky, goes in any case.
    /// </summary>
    [Theory]
    [InlineData(1, Pale, false)]
    [InlineData(2, Pale, true)]
    [InlineData(1, 1f, true)]
    public void AShadowGoesOnlyWhereEveryIntegrationShowsTheSkyUnderIt(int elsewhere, float strength, bool goes)
    {
        Spot[] spots = [Dew[0] with { Strength = strength }, Dew[2] with { Strength = strength }];
        (DarkPatches Dark, Matrix3x2 ToReference)[] lights = [.. Enumerable.Range(0, 8 + elsewhere).Select(static i => i < 8 ? Matrix3x2.CreateTranslation(0.3f * i, 0.2f * i) : Matrix3x2.CreateTranslation(30.5f, -43.5f))
            .Select((toReference, i) => (SensorDroplets.PatchesOn(Light(i, toReference, [], spots)), toReference))];
        ImmutableArray<int> all = [.. Enumerable.Range(0, lights.Length)];

        var places = SensorDroplets.OnTheSensor(lights, Size, Size, integrations: [all, [.. all.Where(static i => i % 2 == 0)], [.. all.Where(static i => i % 2 == 1)]]);

        lights.Min(static light => Listed(light.Dark)).ShouldBeGreaterThanOrEqualTo(2, "or this scene shows nothing");
        places.Length.ShouldBe(goes ? 2 : 0);
    }

    /// <summary>
    /// The last light looks 31 photosites to the right of the others. At the left edge it does not show what they hide, and a pale shadow stays; where it shows a part of that, the rest would be a hole. At the right edge it
    /// shows all of it. That nobody shows what the shadow hides on the last light itself, out where that one alone reaches, keeps none in the stack. A droplet goes wherever it lies.
    /// </summary>
    [Theory]
    [InlineData(22, Pale, false)]
    [InlineData(36, Pale, false)]
    [InlineData(52, Pale, true)]
    [InlineData(Size - 22, Pale, true)]
    [InlineData(22, 1f, true)]
    [InlineData(36, 1f, true)]
    public void AShadowNearAnEdgeGoesWhereTheLastLightShowsWhatMostOfThemHide(int x, float strength, bool goes)
    {
        var lights = NightThatMovedOnce(31f, -44f, [new(x, 200, 7, strength)]);

        lights.Min(static light => Listed(light.Dark)).ShouldBeGreaterThanOrEqualTo(1, "or this scene shows nothing");
        SensorDroplets.OnTheSensor(lights, Size, Size).Length.ShouldBe(goes ? 1 : 0);
    }

    /// <summary>A droplet beside the sensor's edge, gone after a while. The sky drifts by two pixels, and the lights without it no longer show the outermost photosites of what it hid: no reason to keep it.</summary>
    [Theory]
    [InlineData(10, 200)]
    [InlineData(300, Size - 11)]
    public void ADropletBesideTheEdgeGoesAsAnyOther(int x, int y)
    {
        (DarkPatches Dark, Matrix3x2 ToReference)[] lights = [.. Enumerable.Range(0, 9).Select(i => Matrix3x2.CreateTranslation(0.25f * i, -0.25f * i))
            .Select((toReference, i) => (SensorDroplets.PatchesOn(Light(i, toReference, [], i < 5 ? [new(x, y, 7)] : [])), toReference))];

        lights.Take(5).ShouldAllBe(static light => light.Dark.Patches.Length == 1);
        SensorDroplets.OnTheSensor(lights, Size, Size).Length.ShouldBe(1);
    }

    /// <summary>
    /// The sky under one shadow lies half under another on the only light that looks elsewhere. Without the two it would be a hole, so the first stays where it is pale; what the second hides is shown. Two droplets go both: the last
    /// black ring in the stack that is made of the M42 by itself lay so (2027-01-02).
    /// </summary>
    [Theory]
    [InlineData(Pale, 1)]
    [InlineData(1f, 2)]
    public void AShadowStaysWhereAnotherLiesOnTheSkyUnderIt(float strength, int go)
    {
        Spot[] two = [new(400.1, 150.4, 7, strength), new(400.1 - 30.5 + 8, 150.4 + 43.5, 7, strength)];

        var places = SensorDroplets.OnTheSensor(NightThatMovedOnce(30.5f, -43.5f, two), Size, Size);

        places.Length.ShouldBe(go);
        places.Count(place => place.IsReachedByADrizzle && Far(place.X, place.Y, two[1].X, two[1].Y) < 2).ShouldBe(1);
        places.Count(place => !place.IsReachedByADrizzle && Far(place.X, place.Y, two[0].X, two[0].Y) < 2).ShouldBe(go - 1);
    }

    /// <summary>Eight lights that look at one sky, to two pixels, and a ninth that looks elsewhere. All of them show the droplets.</summary>
    private static (DarkPatches Dark, Matrix3x2 ToReference)[] NightThatMovedOnce(float dx, float dy, Spot[] droplets)
        => [.. Enumerable.Range(0, 9).Select(i => i < 8 ? Matrix3x2.CreateTranslation(0.3f * i, 0.2f * i) : Matrix3x2.CreateTranslation(dx, dy))
            .Select((toReference, i) => (SensorDroplets.PatchesOn(Light(i, toReference, [], droplets)), toReference))];

    /// <summary>The smallest of that night were six to ten photosites across: a ring one quad wide about a bright middle, and no mean of nine quads is dark there.</summary>
    [Theory]
    [InlineData(3.6)]
    [InlineData(4.2)]
    [InlineData(4.8)]
    public void TheSmallestDropletsAreFoundInTheirQuads(double radius)
    {
        Spot[] small = [new(101.3, 120.8, radius), new(240.1, 260.4, radius), new(402.6, 95.2, radius), new(330.5, 420.9, radius)];
        (DarkPatches Dark, Matrix3x2)[] lights = [.. Enumerable.Range(0, 9).Select(i => (SensorDroplets.PatchesOn(Light(i, Matrix3x2.Identity, [], [.. small.Select(d => d with { Strength = i < 5 ? 1f : 0f })])), Matrix3x2.Identity))];

        var places = SensorDroplets.OnTheSensor(lights, Size, Size);

        output.WriteLine($"{lights[0].Dark.Patches.Length} patches and {lights[0].Dark.Small.Length} small ones on the first light; " + string.Join("; ", places.Select(static p => $"({p.X:0.0},{p.Y:0.0}) r {p.Radius:0.0}")));
        lights[8].Dark.Small.ShouldBeEmpty();
        places.Length.ShouldBe(small.Length);
        foreach (var droplet in small)
        {
            places.Count(p => Far(p.X, p.Y, droplet.X, droplet.Y) < 2 && p.Radius >= droplet.Radius).ShouldBe(1, $"the droplet at ({droplet.X}, {droplet.Y})");
        }
    }

    /// <summary>
    /// The smallest of that night, eight photosites across, dried within four lights. On the second and the third there are four dark quads with paler ones between them, and while only the dark ones counted it was listed on the first
    /// light alone: a tiny ring stayed in the stack (2027-01-02).
    /// </summary>
    [Fact]
    public void TheSmallestIsListedOnEveryLightUntilItIsDry()
    {
        // On plain sky, its middle in that of quad (200, 48).
        var (x, y) = (400.5, 96.5);
        Spot[] drying = [new(x, y, 4.1, Middle: 0.55f), new(x, y, 3.55, Middle: 0.6f), new(x, y, 3.2, 0.8f, Middle: 0.5f), new(x, y, 3.2, 0.3f, Middle: 0.4f)];
        Image[] lights = [.. Enumerable.Range(0, 9).Select(i => Light(i, Matrix3x2.Identity, [], i < drying.Length ? [drying[i]] : []))];
        // As on the real lights: dark at the corners of three by three quads, and those do not touch. Each photosite over what the drawn sky gives its colour there.
        float[] levels = [.. new[] { 0.6f, 1f, 1f, 0.75f }.Select(colour => colour * Sky * (1f + (0.12f * (float)x / Size)))];
        var second = Enumerable.Range(0, 9).Select(k => SensorDroplets.QuadAt(lights[1], levels, 200 + (k % 3) - 1, 48 + (k / 3) - 1)).ToArray();
        output.WriteLine("the second light's quads: " + string.Join(" ", second.Select(static v => $"{v:0.00}")));
        new[] { second[0], second[2], second[6], second[8] }.ShouldAllBe(static v => v < 0.7f, "premise: the corners are dark");
        new[] { second[1], second[3], second[5], second[7] }.ShouldAllBe(static v => v > 0.9f, "premise: what lies between them is not");

        DarkPatches[] patches = [.. lights.Select(SensorDroplets.PatchesOn)];

        output.WriteLine(string.Join("; ", patches.Select(static (p, i) => $"light {i}: " + string.Join(" ", p.Small.Select(static s => $"({s.X:0.0},{s.Y:0.0}) {s.Across:0} across, {s.Level:0.00}")))));
        for (var i = 0; i < patches.Length; i++)
        {
            patches[i].Small.Length.ShouldBe(i < drying.Length ? 1 : 0, $"light {i}");
        }
        var place = SensorDroplets.OnTheSensor([.. patches.Select(static p => (p, Matrix3x2.Identity))], Size, Size).ShouldHaveSingleItem();
        Far(place.X, place.Y, x, y).ShouldBeLessThan(1);
    }

    /// <summary>A small droplet on a long dark lane that is no patch: its paler quads hang together with the lane, and its dark ones tell it.</summary>
    [Fact]
    public void ASmallOneIsFoundWhereItsPalerQuadsRunOn()
    {
        var light = Light(0, Matrix3x2.Identity, [], [new(340.5, 200.5, 4.1, Middle: 0.55f)]);
        var plane = light.GetChannelArray(0);
        for (var y = 80; y < 330; y++)
        {
            for (var x = 338; x < 342; x++)
            {
                plane[y, x] *= 0.76f;
            }
        }

        var small = SensorDroplets.PatchesOn(light).Small.ShouldHaveSingleItem();

        Far(small.X, small.Y, 340.5, 200.5).ShouldBeLessThan(3);
        small.Across.ShouldBeLessThan(14);
    }

    /// <summary>
    /// It lay there as long as the sky stood still and was gone once it moved on, so neither tells it. But the glow of our own air is before every cloud, and nothing in the sky is as dark as the ring of a droplet.
    /// A cloud that takes two thirds of the light stays.
    /// </summary>
    [Theory]
    [InlineData(0.93f, 4)]
    [InlineData(0.55f, 0)]
    public void WhatIsFarDarkerThanAnySkyIsOnTheSensorWhateverTheOthersSay(float takes, int places)
    {
        Spot[] rings = [.. Dew.Take(4).Select(d => d with { Strength = takes / 0.93f })];
        (DarkPatches Dark, Matrix3x2)[] lights = [.. Night.Select((t, i) => (SensorDroplets.PatchesOn(Light(i, t, [], i < 5 ? rings : [])), t))];

        lights[0].Dark.Patches.Length.ShouldBe(rings.Length, "or this scene shows nothing");
        SensorDroplets.OnTheSensor(lights, Size, Size).Length.ShouldBe(places);
    }

    /// <summary>
    /// The Moon rises. A cloud takes the same light away as before, which is now a small part of a bright sky, and the light no longer lists it: it did not go, it cannot be told.
    /// </summary>
    [Fact]
    public void ACloudThatABrightSkyHidesHasNotGone()
    {
        Spot[] clouds = [new(130, 200, 14, 0.5f), new(300, 310, 9, 0.5f)];
        (DarkPatches Dark, Matrix3x2)[] lights = [.. Enumerable.Range(0, 10).Select(i => (SensorDroplets.PatchesOn(Light(i, Matrix3x2.Identity, clouds, [], glow: i < 5 ? 0f : 6f * Sky)), Matrix3x2.Identity))];

        lights[0].Dark.Patches.Length.ShouldBe(clouds.Length, "or this scene shows nothing");
        lights[9].Dark.Patches.ShouldBeEmpty("or this scene shows nothing");
        SensorDroplets.OnTheSensor(lights, Size, Size).ShouldBeEmpty();
    }

    /// <summary>Through a narrow filter a nebula may fill the whole field, and a small cloud before it is then darker than anything else on the light.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACloudBeforeANebulaStays(bool theSkyMoves)
    {
        Spot[] clouds = [new(130, 200, 14, 0.5f), new(300, 310, 9, 0.6f), new(350, 150, 20, 0.4f)];
        var night = theSkyMoves ? Night : [.. Night.Select(static _ => Matrix3x2.Identity)];
        (DarkPatches Dark, Matrix3x2)[] lights = [.. night.Select((t, i) => (SensorDroplets.PatchesOn(Light(i, t, clouds, [])), t))];

        lights.Min(static l => l.Dark.Patches.Length).ShouldBe(clouds.Length, "or this scene shows nothing");
        SensorDroplets.OnTheSensor(lights, Size, Size).ShouldBeEmpty();
    }

    /// <summary>A speck that every light shows, as where no flat was taken. Where the sky moved on it has the sky from other lights; where it did not, a hole would be no better than a shadow, unless that is nearly black.</summary>
    [Theory]
    [InlineData(9f, Pale, true)]
    [InlineData(1.2f, Pale, false)]
    [InlineData(1.2f, 0.6f, true)]
    public void AShadowOnEveryLightGoesWhereTheSkyMovedOn(float step, float strength, bool goes)
    {
        (DarkPatches Dark, Matrix3x2)[] lights = [.. Enumerable.Range(0, 10).Select(i => Matrix3x2.CreateTranslation(step * i, 0f)).Select((t, i) => (SensorDroplets.PatchesOn(Light(i, t, [], [Dew[2] with { Strength = strength }])), t))];

        lights.ShouldAllBe(static l => l.Dark.Patches.Length == 1);
        SensorDroplets.OnTheSensor(lights, Size, Size).Length.ShouldBe(goes ? 1 : 0);
    }

    [Fact]
    public void ALightWithoutDewHasNoPatchAndNeitherHasOneThatIsNearlyAllNoise()
    {
        SensorDroplets.PatchesOn(Light(0, Matrix3x2.Identity, [], [])).Patches.ShouldBeEmpty();
        // Three nanometres of sky, darker than its own grain; a droplet on it cannot be told, and nothing is taken for one.
        SensorDroplets.PatchesOn(Light(1, Matrix3x2.Identity, [], [Dew[0]], noise: 0.8f * Sky)).Patches.ShouldBeEmpty();
        // A single photosite that is dead, and a camera of one colour.
        var light = Light(2, Matrix3x2.Identity, [], [], mosaic: false);
        light.GetChannelArray(0)[77, 88] = 0f;
        SensorDroplets.PatchesOn(light).Patches.ShouldBeEmpty();
    }

    /// <summary>
    /// The telescope goes on, and the droplet lies beside a dark cloud, whose sky is darker still than the third that the droplet takes there: nobody can tell whether it is there, and a stack had it, with the light of its middle
    /// for a star. Where a quarter of the lights show that sky with photosites that nothing lies on, the place is given up by those that cannot tell. Fewer are not enough, and then it stays as it is.
    /// </summary>
    [Theory]
    [InlineData(6, 7, 1f, true)]
    [InlineData(3, 12, 1f, false)]
    // The first lights lie on each other, with their photosites on the very middle of a drizzle's cells: of them it has red for one cell in four.
    [InlineData(6, 7, 0f, false)]
    public void ALightThatCannotTellGivesAPlaceUpWhereManyOthersShowThatSky(int before, int after, float moved, bool isGivenUp)
    {
        var droplet = new Spot(240.1, 260.4, 7);
        // Its edge lies ten photosites from the droplet's middle on the lights after the move, and far from it on those before.
        var cloud = new Spot(droplet.X + 31 + 50, droplet.Y - 44, 40, Strength: 0.45f);
        Matrix3x2[] night = [.. Enumerable.Range(0, before + after).Select(i => i < before ? Matrix3x2.CreateTranslation(0.3f * moved * i, 0.4f * moved * i) : Matrix3x2.CreateTranslation(31f + (0.3f * (i - before)), -44f + (0.4f * (i - before))))];
        Image[] lights = [.. night.Select((t, i) => Light(i, t, [cloud], [droplet with { Strength = i < before ? 1f : 0.35f }]))];

        var place = SensorDroplets.OnTheSensor([.. lights.Select((l, i) => (SensorDroplets.PatchesOn(l), night[i]))], Size, Size).ShouldHaveSingleItem();

        Far(place.X, place.Y, droplet.X, droplet.Y).ShouldBeLessThan(2);
        place.IsGivenUpInDoubt.ShouldBe(isGivenUp);
        for (var i = 0; i < lights.Length; i++)
        {
            var with = SensorDroplets.Without(lights[i], [place with { IsGivenUpInDoubt = false }]);
            ReferenceEquals(with, lights[i]).ShouldBe(i >= before, $"premise: light {i} shows the droplet, or nobody can tell");
            var plane = SensorDroplets.Without(lights[i], [place]).GetChannelArray(0);
            float.IsNaN(plane[(int)droplet.Y, (int)droplet.X]).ShouldBe(i < before || isGivenUp, $"light {i}");
            float.IsFinite(plane[(int)droplet.Y + 20, (int)droplet.X]).ShouldBeTrue("beside it there is data");
        }
        // And where the sky is even, or the nebula slopes as here, it can be told that there is nothing.
        var clear = Light(99, Matrix3x2.Identity, [cloud], []);
        SensorDroplets.Without(clear, [place]).ShouldBeSameAs(clear);
    }

    /// <summary>Four of the eight lights of each half look elsewhere, or four of one half and one of the other: that one is enough where a place is seen, and too little where nobody can tell.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void APlaceIsGivenUpInDoubtWhereEveryIntegrationHasManyOthers(bool inOneHalf, bool isGivenUp)
    {
        // Lights 0, 2, 4 and so on are one half.
        bool Elsewhere(int i) => inOneHalf ? i == 2 || i % 4 == 1 : i % 4 >= 2;
        (DarkPatches Dark, Matrix3x2 ToReference)[] lights = [.. Enumerable.Range(0, 16).Select(i => Matrix3x2.CreateTranslation((0.3f * i) + (Elsewhere(i) ? 31f : 0f), (0.4f * i) - (Elsewhere(i) ? 44f : 0f)))
            .Select(static (toReference, i) => (SensorDroplets.PatchesOn(Light(i, toReference, [], [Dew[1]])), toReference))];

        var place = SensorDroplets.OnTheSensor(lights, Size, Size, integrations: [[.. Enumerable.Range(0, 8).Select(static i => 2 * i)], [.. Enumerable.Range(0, 8).Select(static i => (2 * i) + 1)]]).ShouldHaveSingleItem();

        place.IsReachedByADrizzle.ShouldBeTrue("premise: one light that shows the sky is enough where the place is seen");
        place.IsGivenUpInDoubt.ShouldBe(isGivenUp);
    }

    /// <summary>
    /// Two droplets that two lights show; then the telescope goes on twice, and the sky under the first on four lights lies under the second on the next four. Nobody knows which of those can tell, so neither is given up in doubt:
    /// that sky might have no light at all.
    /// </summary>
    [Fact]
    public void TwoPlacesAreNotGivenUpForEachOther()
    {
        var (first, next, last) = (new Vector2(0f, 0f), new Vector2(31f, -44f), new Vector2(-40f, 30f));
        Spot[] two = [new(240.1, 260.4, 7), new(240.1 + next.X - last.X, 260.4 + next.Y - last.Y, 7)];
        (DarkPatches Dark, Matrix3x2 ToReference)[] lights = [.. Enumerable.Range(0, 10).Select(i => Matrix3x2.CreateTranslation((i < 2 ? first : i < 6 ? next : last) + new Vector2(0.3f * i, 0.4f * i)))
            .Select((toReference, i) => (SensorDroplets.PatchesOn(Light(i, toReference, [], i < 2 ? two : [])), toReference))];

        var places = SensorDroplets.OnTheSensor(lights, Size, Size);

        places.Length.ShouldBe(2);
        places.ShouldAllBe(static place => place.IsReachedByADrizzle && !place.IsGivenUpInDoubt);
    }

    /// <summary>What calibrates the lights once they are registered leaves out what lay on the sensor, and takes over the light it is given as ever.</summary>
    [Fact]
    public void ACalibratorThatKnowsThePlacesTakesTheirData()
    {
        var released = 0;
        var drawn = Light(0, Matrix3x2.Identity, [], Dew);
        var plane = drawn.GetChannelArray(0);
        var light = new Image([new Channel(plane, default, 0f, 65535f, 0) { Buffer = new ChannelBuffer(plane, onRelease: _ => released++) }], BitDepth.Float32, 0f, drawn.ImageMeta);
        var calibrator = new Calibrator() with { Covered = [new SensorPlace(Dew[1].X, Dew[1].Y, 9), new SensorPlace(60, 400, 9)] };

        var calibrated = calibrator.Apply(light).GetChannelArray(0);

        released.ShouldBe(1);
        float.IsNaN(calibrated[260, 240]).ShouldBeTrue();
        float.IsFinite(calibrated[400, 60]).ShouldBeTrue("nothing lies there on this light");
        float.IsFinite(calibrated[95, 402]).ShouldBeTrue("nobody said that anything lies there");
    }

    /// <summary>The least mean of six by six photosites, which hold every colour alike, about a place.</summary>
    private static float LeastOfSix(Image light, Spot at, double reach)
    {
        var (plane, least) = (light.GetChannelArray(0), float.MaxValue);
        for (var y = (int)(at.Y - reach); y <= at.Y + reach; y += 2)
        {
            for (var x = (int)(at.X - reach); x <= at.X + reach; x += 2)
            {
                var sum = 0f;
                for (var k = 0; k < 36; k++)
                {
                    sum += plane[y - 2 + (k / 6), x - 2 + (k % 6)];
                }
                least = Math.Min(least, sum / 36f);
            }
        }
        return least;
    }

    private static int Listed(DarkPatches dark) => dark.Patches.Length + dark.Small.Length;

    private static bool IsOnTheNebula(Spot droplet, Matrix3x2 toReference) => Vector2.Distance(Vector2.Transform(new Vector2((float)droplet.X, (float)droplet.Y), toReference), Nebula) < 150f;

    private static double Far(double x, double y, double toX, double toY) => Math.Sqrt(((x - toX) * (x - toX)) + ((y - toY) * (y - toY)));

    /// <summary>
    /// A round thing of a light: on the sky a cloud that lets <paramref name="Strength"/> of the light behind it through, on the sensor a droplet of that strength, whose bright middle takes <paramref name="Middle"/> of its radius.
    /// </summary>
    private readonly record struct Spot(double X, double Y, double Radius, float Strength = 1f, float Middle = 0.45f);

    /// <summary>A light whose sky lies as <paramref name="toReference"/> says: a slope, a nebula, stars, <paramref name="clouds"/>, and <paramref name="glow"/> of the air over it all; then the droplets, the mosaic's colours and the grain.</summary>
    private static Image Light(int seed, Matrix3x2 toReference, Spot[] clouds, Spot[] droplets, float noise = Noise, bool mosaic = true, float glow = 0f)
    {
        var random = new Random(100 + seed);
        var stars = new Random(11);
        (float X, float Y, float Height)[] field = [.. Enumerable.Range(0, 260).Select(_ => ((700f * stars.NextSingle()) - 90f, (700f * stars.NextSingle()) - 90f, 200f + (9000f * MathF.Pow(stars.NextSingle(), 6f))))];
        var light = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var at = Vector2.Transform(new Vector2(x, y), toReference);
                light[y, x] = Sky * (1f + (0.12f * at.X / Size) + (3f * MathF.Exp(-Vector2.DistanceSquared(at, Nebula) / (2f * 60f * 60f))));
                foreach (var cloud in clouds)
                {
                    var inside = Math.Clamp((cloud.Radius - Far(cloud.X, cloud.Y, at.X, at.Y)) / 3.0, 0.0, 1.0);
                    light[y, x] *= 1f - ((1f - cloud.Strength) * (float)inside);
                }
                light[y, x] += glow;
            }
        }
        Matrix3x2.Invert(toReference, out var toSensor).ShouldBeTrue();
        foreach (var (starX, starY, height) in field)
        {
            var star = Vector2.Transform(new Vector2(starX, starY), toSensor);
            for (var y = Math.Max(0, (int)star.Y - 8); y <= Math.Min(Size - 1, (int)star.Y + 8); y++)
            {
                for (var x = Math.Max(0, (int)star.X - 8); x <= Math.Min(Size - 1, (int)star.X + 8); x++)
                {
                    light[y, x] += height * MathF.Exp(-Vector2.DistanceSquared(star, new Vector2(x, y)) / 3.2f);
                }
            }
        }
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                foreach (var droplet in droplets)
                {
                    if (Far(droplet.X, droplet.Y, x, y) > droplet.Radius + 1.0)
                    {
                        continue;
                    }
                    // A ring that takes nearly all light, about a middle that gathers it, and a photosite has the light of its whole face.
                    const int face = 4;
                    var sum = 0f;
                    for (var k = 0; k < face * face; k++)
                    {
                        var part = Far(droplet.X, droplet.Y, x - 0.5 + (((k % face) + 0.5) / face), y - 0.5 + (((k / face) + 0.5) / face)) / droplet.Radius;
                        sum += part > 1.0 ? 1f : part > droplet.Middle ? 1f - (0.93f * droplet.Strength) : 1f + (1.4f * droplet.Strength);
                    }
                    light[y, x] *= sum / (face * face);
                }
                var colour = !mosaic ? 1f : ((y & 1) + (x & 1)) switch { 0 => 0.6f, 1 => 1f, _ => 0.75f };
                light[y, x] = (colour * light[y, x]) + (noise * MathF.Sqrt(-2f * MathF.Log(1f - random.NextSingle())) * MathF.Cos(2f * MathF.PI * random.NextSingle()));
            }
        }
        return new Image([light], BitDepth.Float32, 65535f, 0f, 0f, new ImageMeta("dew", DateTime.UnixEpoch, TimeSpan.FromSeconds(120), FrameType.Light, "", 3.76f, 3.76f, 250,
            FocuserPositions.None, Filter.Unknown, 1, 1, 0f, mosaic ? SensorType.RGGB : SensorType.Monochrome, 0, 0, RowOrder.TopDown, float.NaN, float.NaN));
    }
}

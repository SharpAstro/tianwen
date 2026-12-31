using System;
using System.Collections.Generic;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="Image.AnalyseStar(int, int, int, int, out ImagedStar, out StarMeasurementContext, float, float)"/> does in each step only what the next one needs, takes many pixels at once and looks for
/// the sky where its caller says it is. Every number it gives is, to the bit, the one that walking through the box and the aperture pixel by pixel gives.
/// </summary>
public class AnalyseStarTests(ITestOutputHelper output)
{
    private const int Width = 170, Height = 130;

    /// <summary>Boxes of every size there is, with those whose rows are just under, at and just over the bits of a word (31 and 32), and the detection's own (14).</summary>
    [Theory]
    [InlineData("counts", 200)]
    [InlineData("parts of one", 200)]
    [InlineData("gaps", 120)]
    [InlineData("no noise", 120)]
    [InlineData("rings", 160)]
    public void EveryNumberIsThatOfThePixelsOneByOne(string kind, int leastMeasured)
    {
        var random = new Random(71);
        var plane = Frame(kind, random, out var stars);
        var image = new Image([plane], kind == "parts of one" ? BitDepth.Float32 : BitDepth.Int16, kind == "parts of one" ? 1f : 65535f, 0f, kind == "no noise" ? 0f : 0.002f, new ImageMeta());
        var (measured, refused, besideTheEdge) = (0, 0, 0);
        var ofRadius = new SortedDictionary<int, int>();
        foreach (var radius in new[] { 2, 3, 4, 5, 8, 13, 14, 21, 30, 31, 32, 33, 50 })
        {
            foreach (var (x, y) in Places(radius, stars, random))
            {
                var expected = Plain(plane, image, x, y, radius);

                // What the caller says of the sky decides how soon it is found, and nothing else: nobody knows, it is right, it is a little off, it is nonsense.
                var (sky, noise) = expected is { } its ? (its.Context.Background, its.Context.NoiseSd) : (900f, 25f);
                foreach (var (nearSky, nearNoise) in new[] { (float.NaN, float.NaN), (sky, noise), (sky + noise, 0.7f * noise), (-1e6f, 1e-3f) })
                {
                    var isStar = image.AnalyseStar(0, x, y, radius, out var star, out var context, nearSky, nearNoise);

                    (isStar ? (star, context) : ((ImagedStar, StarMeasurementContext)?)null).ShouldBe(expected, $"({x}, {y}), a box of {radius}, told a sky of {nearSky} and a noise of {nearNoise}");
                    if (!isStar)
                    {
                        star.ShouldBe(default);
                    }
                }
                measured += expected is null ? 0 : 1;
                ofRadius[radius] = ofRadius.GetValueOrDefault(radius) + (expected is null ? 0 : 1);
                refused += expected is null ? 1 : 0;
                besideTheEdge += expected is null || Math.Min(Math.Min(x, y), Math.Min(Width - 1 - x, Height - 1 - y)) > 2 * radius ? 0 : 1;
            }
        }
        output.WriteLine($"{kind}: {measured} measured, {refused} refused, {besideTheEdge} beside the edge; by box {string.Join(", ", ofRadius.Select(static each => $"{each.Key}: {each.Value}"))}");
        measured.ShouldBeGreaterThan(leastMeasured, "there are stars to compare");
        refused.ShouldBeGreaterThan(100, "and places without one");
        besideTheEdge.ShouldBeGreaterThan(20, "and stars whose every smaller box is asked for its middle");
    }

    /// <summary>
    /// The light over the sky is held against three times the noise as a float for the star's middle and as a double for its rim, and one that lies between the two still counts for the rim alone.
    /// </summary>
    [Fact]
    public void WhatLiesBetweenTheTwoLimitsOfTheNoiseCountsForTheRim()
    {
        // A deviation whose threefold comes out greater as a float than it is, so that the float itself is over the limit.
        var deviation = 1f;
        while (!((float)(3.0 * (deviation * 1.4826f)) > 3.0 * (deviation * 1.4826f)))
        {
            deviation = MathF.BitIncrement(deviation);
        }
        var limit = (float)(3.0 * (deviation * 1.4826f));
        var plane = new float[Height, Width];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                plane[y, x] = ((x + y) % 3) switch { 0 => 0f, 1 => deviation, _ => -deviation };
            }
        }
        var (cx, cy) = (60, 50);
        for (var i = -5; i <= 5; i++)
        {
            for (var j = -5; j <= 5; j++)
            {
                var r = (int)MathF.Round(MathF.Sqrt((i * i) + (j * j)));
                plane[cy + i, cx + j] = r <= 2 ? 1000f - (200f * r) : r == 3 ? limit : plane[cy + i, cx + j];
            }
        }
        var image = new Image([plane], BitDepth.Float32, 1000f, -deviation, 0f, new ImageMeta());

        image.AnalyseStar(0, cx, cy, 14, out var star, out var context).ShouldBeTrue();

        (star, context).ShouldBe(Plain(plane, image, cx, cy, 14).ShouldNotBeNull());
        context.ApertureRadius.ShouldBe(4, "the ring at three pixels is lit, and the first dark one is at four");
    }

    /// <summary>
    /// The samples round a star's middle are taken four at a time where each has four pixels round it, and one by one elsewhere: past the frame's edge, beside a gap, and where a place is so close under
    /// a whole pixel that a step to it comes out as the next one, for past a power of two a float has fewer places after the point.
    /// </summary>
    [Fact]
    public void EverySampleOfASquareIsTheOneTakenByItself()
    {
        var random = new Random(8);
        foreach (var kind in new[] { "counts", "gaps" })
        {
            var plane = Frame(kind, random, out _);
            var values = System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref plane[0, 0], plane.Length);
            foreach (var radius in new[] { 3, 4, 9, 16 })
            {
                var side = (2 * radius) + 1;
                var samples = new float[side * side];
                for (var i = 0; i < 400; i++)
                {
                    var (xc, yc) = (random.NextSingle() * Width, random.NextSingle() * Height);
                    // On a pixel, a hair under one, and a hair under the last one before a power of two.
                    xc = (i % 5) switch { 0 => MathF.Floor(xc), 1 => MathF.BitDecrement(MathF.Floor(xc) + 1f), 2 => MathF.BitDecrement(64f - random.Next(1, radius + 1)), _ => xc };
                    yc = (i % 7) switch { 0 => MathF.Floor(yc), 1 => MathF.BitDecrement(MathF.Floor(yc) + 1f), 2 => MathF.BitDecrement(64f - random.Next(1, radius + 1)), _ => yc };

                    Image.SampleSquare(values, Width, Height, xc, yc, radius, samples);

                    for (var at = 0; at < samples.Length; at++)
                    {
                        var (dx, dy) = ((at % side) - radius, (at / side) - radius);
                        samples[at].ShouldBe(Image.SubpixelValue(values, Width, Height, xc + dx, yc + dy), $"({dx}, {dy}) from ({xc:R}, {yc:R}) of {kind}");
                    }
                }
            }
        }
    }

    // The stars' own places, moved by up to two pixels, and as many from anywhere, the frame's border among them.
    private static IEnumerable<(int X, int Y)> Places(int radius, List<(int X, int Y)> stars, Random random)
    {
        for (var i = 0; i < 70; i++)
        {
            var (x, y) = stars[i % stars.Count];
            yield return (x + random.Next(-2, 3), y + random.Next(-2, 3));
            yield return (random.Next(Width), random.Next(Height));
        }
        // As close to the border as a box is taken, and one closer.
        foreach (var off in new[] { radius + 1, radius + 2 })
        {
            yield return (off, Height / 2);
            yield return (Width / 2, off);
            yield return (Width - 1 - off, Height / 2);
            yield return (Width / 2, Height - 1 - off);
        }
    }

    private static float[,] Frame(string kind, Random random, out List<(int X, int Y)> stars)
    {
        var plane = new float[Height, Width];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                plane[y, x] = 900f + (kind == "no noise" ? 0f : 25f * 1.7f * (random.NextSingle() + random.NextSingle() + random.NextSingle() + random.NextSingle() - 2f));
            }
        }
        stars = [];
        for (var i = 0; i < (kind == "rings" ? 9 : 70); i++)
        {
            var (cx, cy, top) = (random.NextSingle() * Width, random.NextSingle() * Height, 150f * MathF.Exp(random.NextSingle() * 5.5f));
            var wide = kind == "rings" ? 3f + (12f * random.NextSingle()) : 0.7f + (2f * random.NextSingle());
            stars.Add(((int)cx, (int)cy));
            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    var r = MathF.Sqrt(((x - cx) * (x - cx)) + ((y - cy) * (y - cy)));
                    // A star, or the ring that a telescope with a mirror before its opening makes of one out of focus.
                    plane[y, x] += kind == "rings" ? (r > 0.4f * wide && r < wide ? top : 0f) : top * MathF.Exp(-r * r / (2f * wide * wide));
                }
            }
        }
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var value = MathF.Round(MathF.Min(plane[y, x], 65535f));
                plane[y, x] = kind == "parts of one" ? value / 65535f
                    : kind == "gaps" && random.Next(70) == 0 ? random.Next(5) switch { 0 => float.PositiveInfinity, 1 => float.NegativeInfinity, _ => float.NaN }
                    : value;
            }
        }
        return plane;
    }

    /// <summary>The measurement as it is written down, without a thought for time: a sorted annulus, the whole of every smaller box, and each sample taken where it is asked for.</summary>
    private static (ImagedStar Star, StarMeasurementContext Context)? Plain(float[,] plane, Image image, int x1, int y1, int box)
    {
        if (x1 - box - 1 <= 0 || x1 + box + 1 >= Width - 1 || y1 - box - 1 <= 0 || y1 + box + 1 >= Height - 1)
        {
            return null;
        }
        var annulus = new List<float>();
        for (var i = -box - 1; i <= box + 1; i++)
        {
            for (var j = -box - 1; j <= box + 1; j++)
            {
                var distance = (i * i) + (j * j);
                if (distance > box * box && distance <= (box + 1) * (box + 1) && plane[y1 + i, x1 + j] is var value && !float.IsNaN(value))
                {
                    annulus.Add(value);
                }
            }
        }
        var bg = Middle(annulus);
        var sd = Middle([.. annulus.Select(value => MathF.Abs(value - bg))]) * 1.4826f;
        if (sd == 0)
        {
            sd = image.Pedestal > 0 ? image.Pedestal : 1f;
        }

        float xc, yc;
        bool boxed;
        do
        {
            var (sum, sumX, sumY, lit) = (0f, 0f, 0f, 0);
            for (var i = -box; i <= box; i++)
            {
                for (var j = -box; j <= box; j++)
                {
                    if (plane[y1 + i, x1 + j] - bg is var over && over > 3f * sd)
                    {
                        sum += over;
                        sumX += over * j;
                        sumY += over * i;
                        lit++;
                    }
                }
            }
            if (sum <= 12 * sd)
            {
                return null;
            }
            (xc, yc) = (x1 + (sumX / sum), y1 + (sumY / sum));
            if (xc - box < 0 || xc + box > Width - 1 || yc - box < 0 || yc + box > Height - 1)
            {
                return null;
            }
            boxed = lit >= 2f / 9 * (((2 * box) + 1) * ((2 * box) + 1));
            box -= boxed ? 0 : box > 4 ? 2 : 1;
            if (lit <= 1)
            {
                return null;
            }
        } while (!boxed && box > 1);
        box += 2;

        var (rings, peak) = (new int[box + 1], 0f);
        for (var i = -box; i <= box; i++)
        {
            for (var j = -box; j <= box; j++)
            {
                var ring = (int)MathF.Round(MathF.Sqrt((i * i) + (j * j)));
                if (ring <= box && Sample(i, j) - bg is var over && over > 3.0 * sd)
                {
                    rings[ring]++;
                    peak = MathF.Max(peak, over);
                }
            }
        }
        var (aperture, most, started, litRings) = (-1, 0, false, 0);
        do
        {
            aperture++;
            litRings += rings[aperture];
            started |= rings[aperture] > 0;
            most = Math.Max(most, rings[aperture]);
        } while (aperture < box && (!started || rings[aperture] > 0.1f * most));
        if (aperture >= box || (aperture > 2 && litRings < 0.35f * (((2 * aperture) - 2) * ((2 * aperture) - 2))))
        {
            return null;
        }

        var (flux, fluxR) = (0f, 0f);
        double positive = 0, xx = 0, yy = 0, xy = 0;
        var (profile, weights) = (new float[aperture + 2], new float[aperture + 2]);
        for (var i = -aperture; i <= aperture; i++)
        {
            for (var j = -aperture; j <= aperture; j++)
            {
                var (over, r) = (Sample(i, j) - bg, MathF.Sqrt((i * i) + (j * j)));
                flux += over;
                fluxR += over * r;
                if ((int)r is var inner && inner <= aperture)
                {
                    var part = r - inner;
                    profile[inner] += over * (1f - part);
                    weights[inner] += 1f - part;
                    profile[inner + 1] += over * part;
                    weights[inner + 1] += part;
                }
                if (over > 0f)
                {
                    positive += over;
                    xx += (double)over * i * i;
                    yy += (double)over * j * j;
                    xy += (double)over * i * j;
                }
            }
        }
        flux = MathF.Max(flux, 0.00001f);
        var ellipticity = 0f;
        if (positive > 0)
        {
            (xx, yy, xy) = (xx / positive, yy / positive, xy / positive);
            var (half, apart) = ((xx + yy) * 0.5, (xx - yy) * 0.5);
            var root = Math.Sqrt((apart * apart) + (xy * xy));
            ellipticity = half + root > 1e-10 ? (float)Math.Sqrt(Math.Max(0.0, 1.0 - Math.Max(0.0, (half - root) / (half + root)))) : 0f;
        }
        var scale = image.IsUnitReferred ? ushort.MaxValue : 1f;
        var snr = flux * scale / MathF.Sqrt((flux * scale) + (aperture * aperture * MathF.PI * (sd * scale) * (sd * scale)));
        return (new ImagedStar(MathF.Max(0.7f, 2 * fluxR / flux), Image.HalfMaxDiameter(profile, weights, peak * 0.5f, aperture), snr, flux, xc, yc, ellipticity, bg), new StarMeasurementContext(bg, sd, aperture));

        float Sample(int i, int j) => Image.SubpixelValue(System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref plane[0, 0], plane.Length), Width, Height, xc + i, yc + j);

        static float Middle(List<float> values)
        {
            values.Sort();
            return values.Count % 2 == 1 ? values[values.Count / 2] : (values[(values.Count / 2) - 1] + values[values.Count / 2]) * 0.5f;
        }
    }
}

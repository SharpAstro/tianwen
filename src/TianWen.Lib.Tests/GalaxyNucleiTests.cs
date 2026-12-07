using System;
using System.IO;
using System.Linq;
using Shouldly;
using TianWen.AI.Imaging;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// #1658's training half on real data (<see cref="GalaxyNuclei"/>): a catalogued nucleus is told from a star on its
/// position, and the light a truth lacks at it is put back as the ring medians say, never a star beside it, never less
/// light, and nowhere past its radius.
/// </summary>
public sealed class GalaxyNucleiTests
{
    private const int Size = 240;
    private const float Sky = 100f;

    // A nucleus twice a star's width (the training masters' nuclei and NGC 1365's read about twice their stars' half-light
    // radius), a star of FWHM 2 px, both Gaussian.
    private const double StarSigma = 2.0 / 2.3548;
    private const double NucleusSigma = 2.0 * StarSigma;

    private static double Gaussian(Random rng) => Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());

    private static void AddSource(float[,] plane, double cx, double cy, double sigma, double peak)
    {
        for (var y = 0; y < plane.GetLength(0); y++)
        {
            for (var x = 0; x < plane.GetLength(1); x++)
            {
                var d2 = ((x - cx) * (x - cx)) + ((y - cy) * (y - cy));
                plane[y, x] += (float)(peak * Math.Exp(-d2 / (2 * sigma * sigma)));
            }
        }
    }

    // A frame of `channels` planes: the sky, what `add` draws (scaled per channel by `colour`), and unit white noise from `seed`
    // (none for a negative seed).
    private static Image Frame(int seed, Action<float[,]> add, int channels = 1, double[]? colour = null)
    {
        var planes = new float[channels][,];
        var rng = seed >= 0 ? new Random(seed) : null;
        for (var c = 0; c < channels; c++)
        {
            var drawn = new float[Size, Size];
            add(drawn);
            var plane = new float[Size, Size];
            var scale = colour?[c] ?? 1.0;
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    plane[y, x] = Sky + (float)(drawn[y, x] * scale) + (rng is null ? 0f : (float)Gaussian(rng));
                }
            }
            planes[c] = plane;
        }
        return new Image(planes, BitDepth.Float32, 1000f, 0f, 0f, new ImageMeta());
    }

    [Fact]
    public void ANucleusOnItsCataloguePositionIsListedAndAStarOrAFaintGalaxyThereIsNot()
    {
        var frame = Frame(3, p =>
        {
            AddSource(p, 80, 80, NucleusSigma, 500);
            AddSource(p, 160, 160, StarSigma, 500);
            AddSource(p, 80, 160, NucleusSigma, 40);
        });
        var lum = GalaxyNuclei.Luminance(frame);
        var sigma = GalaxyNuclei.PixelSigma(lum, Size, Size);
        sigma.ShouldBe(1.0, 0.1, "unit white noise");

        // The catalogue's positions are a few pixels off, as a WCS puts them.
        var found = GalaxyNuclei.Measure(lum, Size, Size, sigma, fwhm: 2.0,
            [new("NGC 1", 82.4, 78.6), new("NGC 2", 158.0, 161.0), new("NGC 3", 81.0, 161.0)]);

        var nucleus = found.ShouldHaveSingleItem("the star and the 40 sigma galaxy are no nuclei at 100 sigma");
        nucleus.Name.ShouldBe("NGC 1");
        (nucleus.X, nucleus.Y).ShouldBe((80, 80));
        nucleus.PeakSigma.ShouldBe(500, 40);
        nucleus.ExtendedShare.ShouldBeGreaterThan(0.4, "a Gaussian twice the star's width holds half its peak 2 px out");

        // The star alone, read the same way, holds far under the bar one FWHM out.
        var asNucleus = GalaxyNuclei.Measure(lum, Size, Size, sigma, 2.0, [new("star", 160, 160)], minPeakSigma: 0);
        asNucleus.ShouldBeEmpty();
    }

    [Fact]
    public void TwoCatalogueEntriesOnOnePeakAreOneNucleusAndAPositionByTheEdgeIsNone()
    {
        var frame = Frame(4, p => AddSource(p, 120, 120, NucleusSigma, 400));
        var lum = GalaxyNuclei.Luminance(frame);
        var sigma = GalaxyNuclei.PixelSigma(lum, Size, Size);

        var found = GalaxyNuclei.Measure(lum, Size, Size, sigma, 2.0,
            [new("NGC 10", 121, 119), new("M 99", 119, 121), new("NGC 11", 20, 120)]);

        found.ShouldHaveSingleItem().Name.ShouldBe("NGC 10", "the first entry names the peak; one 20 px from the edge has no annulus");
    }

    [Fact]
    public void TheProfilePutsTheNucleusBackAndLeavesAStarBesideItTaken()
    {
        // The reference holds a nucleus and a star 7 px from it; the truth took both, as the plate builder and the teacher do.
        var reference = Frame(-1, p =>
        {
            AddSource(p, 100, 100, NucleusSigma, 300);
            AddSource(p, 107, 100, StarSigma, 800);
        }, channels: 3, colour: [1.0, 0.8, 0.6]);
        var truth = Frame(-1, static _ => { }, channels: 3);

        var profile = GalaxyNuclei.MeasureProfile(reference, truth, 100, 100, pixelSigma: 1.0);
        var kept = GalaxyNuclei.WithNucleiPutBack(truth, [profile], reference);

        profile.RadiusPx.ShouldBeInRange(GalaxyNuclei.MinRadiusPx, GalaxyNuclei.MaxRadiusPx);
        double[] colour = [1.0, 0.8, 0.6];
        for (var c = 0; c < 3; c++)
        {
            var k = kept.GetChannelSpan(c);
            var r = reference.GetChannelSpan(c);
            var t = truth.GetChannelSpan(c);
            var centre = (100 * Size) + 100;
            (k[centre] - t[centre]).ShouldBe(r[centre] - t[centre], 0.01 * 300 * colour[c], $"channel {c}: the nucleus's peak is put back whole");
            var star = (100 * Size) + 107;
            var nucleusThere = 300 * colour[c] * Math.Exp(-49 / (2 * NucleusSigma * NucleusSigma));
            (k[star] - t[star]).ShouldBeLessThan((float)(nucleusThere + 1.0), $"channel {c}: the star 7 px out stays taken, only the nucleus's wing is there");
            (r[star] - t[star]).ShouldBeGreaterThan(700f * (float)colour[c], "the reference does hold the star");
        }
    }

    [Fact]
    public void ATruthNeverHoldsMoreThanTheMasterWhereTwoNucleiShareAnEnvelope()
    {
        // An interacting pair 8 px apart in a common envelope, all of it taken by the truth. Each round profile holds some of
        // the envelope and of the other nucleus, so their sum stands over the master at the pair (NGC 7174 and NGC 7176 came
        // back at 1.15 times the master on 2026-12-07 before the cap); put back, it is held to the master's own light.
        var reference = Frame(-1, p =>
        {
            AddSource(p, 100, 100, NucleusSigma, 300);
            AddSource(p, 108, 100, NucleusSigma, 200);
            AddSource(p, 104, 100, 8.0, 150);
        });
        var truth = Frame(-1, static _ => { });
        GalaxyNuclei.Nucleus[] pair = [new("NGC 7174", 108, 100, 300, 0.5), new("NGC 7176", 100, 100, 400, 0.5)];

        var measured = GalaxyNuclei.MeasureProfiles(pair, (n, done) => GalaxyNuclei.MeasureProfile(reference, truth, n.X, n.Y, 1.0, done));
        var alone = pair.Select(n => GalaxyNuclei.MeasureProfile(reference, truth, n.X, n.Y, 1.0)).ToArray();

        measured.Select(static m => m.Nucleus.Name).ShouldBe(["NGC 7176", "NGC 7174"], "the brightest is measured first");
        var r = reference.GetChannelSpan(0);
        var t = truth.GetChannelSpan(0);
        var uncapped = 0.0;
        foreach (var (x, y) in new[] { (100, 100), (108, 100) })
        {
            var sum = alone.Sum(p => p.ValueAt(0, Math.Sqrt(((x - p.X) * (x - p.X)) + ((y - p.Y) * (y - p.Y)))));
            uncapped = Math.Max(uncapped, sum / (r[(y * Size) + x] - t[(y * Size) + x]));
        }
        uncapped.ShouldBeGreaterThan(1.1, "the round profiles' sum alone stands over the master at the pair");

        foreach (var profiles in new[] { alone, measured.Select(static m => m.Profile).ToArray() })
        {
            var kept = GalaxyNuclei.WithNucleiPutBack(truth, profiles, reference).GetChannelSpan(0);
            for (var i = 0; i < kept.Length; i++)
            {
                kept[i].ShouldBeLessThanOrEqualTo(r[i] + 1e-3f, $"x{i % Size} y{i / Size}: never more than the master holds");
            }
            foreach (var (x, y) in new[] { (100, 100), (108, 100) })
            {
                var i = (y * Size) + x;
                (kept[i] - t[i]).ShouldBe(r[i] - t[i], 0.01 * (r[i] - t[i]), $"x{x} y{y}: the pair's peaks at the master's own height");
            }
        }
    }

    [Fact]
    public void AProfileNeverTakesLightFromTheTruth()
    {
        var reference = Frame(-1, p => AddSource(p, 100, 100, NucleusSigma, 300));
        var truth = Frame(-1, p =>
        {
            AddSource(p, 100, 100, NucleusSigma, 300);
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    p[y, x] += 5f;
                }
            }
        });

        var profile = GalaxyNuclei.MeasureProfile(reference, truth, 100, 100, pixelSigma: 1.0);

        profile.Rings[0].ShouldAllBe(static v => v == 0f, "the truth holds more than the reference everywhere");
        var kept = GalaxyNuclei.WithNucleiPutBack(truth, [profile], reference);
        kept.GetChannelSpan(0).ToArray().ShouldBe(truth.GetChannelSpan(0).ToArray());
    }

    [Fact]
    public void ThePutBackLightEndsInsideItsRadiusAndACellGetsWhatTheFrameGets()
    {
        var reference = Frame(5, p => AddSource(p, 100, 110, NucleusSigma * 1.5, 600), channels: 2, colour: [1.0, 0.5]);
        var truth = Frame(6, static _ => { }, channels: 2);
        var profile = GalaxyNuclei.MeasureProfile(reference, truth, 100, 110, pixelSigma: 1.0);
        profile.Rings.ShouldAllBe(r => r.Length == profile.RadiusPx + 1 && r[profile.RadiusPx] == 0f);
        profile.ValueAt(0, profile.RadiusPx - 0.01).ShouldBeLessThan(0.01f * profile.Rings[0][0], "the taper ends at the radius with no step");

        var kept = GalaxyNuclei.WithNucleiPutBack(truth, [profile], reference);
        var changedFar = 0;
        for (var c = 0; c < 2; c++)
        {
            var k = kept.GetChannelSpan(c);
            var t = truth.GetChannelSpan(c);
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    if (Math.Sqrt(((x - 100) * (x - 100)) + ((y - 110) * (y - 110))) >= profile.RadiusPx && k[(y * Size) + x] != t[(y * Size) + x])
                    {
                        changedFar++;
                    }
                }
            }
        }
        changedFar.ShouldBe(0, "no pixel at or past the radius is touched");

        // A 64 px cell over the nucleus's edge gets, pixel for pixel, the frame's put-back light.
        const int cell = 64, x0 = 70, y0 = 120;
        var planes = new float[2][];
        for (var c = 0; c < 2; c++)
        {
            var t = truth.GetChannelSpan(c);
            planes[c] = new float[cell * cell];
            for (var y = 0; y < cell; y++)
            {
                for (var x = 0; x < cell; x++)
                {
                    planes[c][(y * cell) + x] = t[((y0 + y) * Size) + x0 + x];
                }
            }
        }
        GalaxyNuclei.AddTo([profile], planes, cell, x0, y0,
            (c, x, y) => reference.GetChannelSpan(c)[(y * Size) + x] - truth.GetChannelSpan(c)[(y * Size) + x]);
        for (var c = 0; c < 2; c++)
        {
            var k = kept.GetChannelSpan(c);
            for (var y = 0; y < cell; y++)
            {
                for (var x = 0; x < cell; x++)
                {
                    planes[c][(y * cell) + x].ShouldBe(k[((y0 + y) * Size) + x0 + x], $"channel {c} at x{x0 + x} y{y0 + y}");
                }
            }
        }
    }

    [Fact]
    public void ANucleusListReadsBackWhatWasWritten()
    {
        using var folders = new TempFolders();
        var path = Path.Combine(folders.Create("nuclei-").FullName, "nuclei.tsv");
        const string session = "Cam/Filter/M83/2025-03-07|Cam|M83 OSC|IDAS D3 LPS";
        GalaxyNucleusList.Write(path, ["tianwen dataset galaxy-nuclei --bake x"],
            [(session, new GalaxyNuclei.Nucleus("NGC 5236", 2092, 1392, 3131.0, 0.512)),
             (session, new GalaxyNuclei.Nucleus("NGC 5253", 10, 20, 637.4, 0.25)),
             ("other|session", new GalaxyNuclei.Nucleus("IC 4329", 1, 2, 180.0, 0.3))]);

        var read = GalaxyNucleusList.Read(path);

        read.Keys.Order(StringComparer.Ordinal).ShouldBe([session, "other|session"]);
        read[session].Select(static n => (n.Name, n.X, n.Y)).ShouldBe([("NGC 5236", 2092, 1392), ("NGC 5253", 10, 20)]);
        read[session][0].PeakSigma.ShouldBe(3131.0, 0.05);
        read[session][0].ExtendedShare.ShouldBe(0.512, 0.0005);
        File.ReadLines(path).First().ShouldStartWith("# ");
    }
}

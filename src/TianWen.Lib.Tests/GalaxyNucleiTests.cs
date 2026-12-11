using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.AI.Imaging;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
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

    /// <summary>
    /// R14's teacher mask: a galaxy's ellipse is its catalogue extent carried through the solution. On a frame of one arcsec a
    /// pixel, north towards +y and east towards -x, a 2 by 1 arcmin galaxy is 60 by 30 px in semi-axes, its major axis along y
    /// at a position angle of 0 and along x at 90; a shape with no angle is a circle of its semi-major axis and one with no
    /// size the unshaped 16 px.
    /// </summary>
    [Fact]
    public void AGalaxysEllipseIsItsCatalogueExtentThroughTheSolution()
    {
        const int size = 1001;
        var scale = 1.0 / 3600.0;
        var wcs = new WCS(2.0, 30.0) { CRPix1 = (size - 1) / 2.0, CRPix2 = (size - 1) / 2.0, CD1_1 = -scale, CD1_2 = 0, CD2_1 = 0, CD2_2 = scale };
        var (cx, cy) = wcs.SkyToPixel(2.0, 30.0) ?? throw new InvalidOperationException("the centre projects");

        var north = GalaxyNuclei.EllipseFor("N", new CelestialObjectShape((Half)2.0, (Half)1.0, (Half)0.0), 2.0, 30.0, cx, cy, wcs);
        north.Shaped.ShouldBeTrue();
        north.SemiMajorPx.ShouldBe(60.0, 0.5);
        north.SemiMinorPx.ShouldBe(30.0, 0.5);
        Math.Abs(Math.Sin(north.AngleRad)).ShouldBe(1.0, 1e-3, "north is along y");
        GalaxyNuclei.Inside(north, cx, cy + 55).ShouldBeTrue();
        GalaxyNuclei.Inside(north, cx + 35, cy).ShouldBeFalse("30 px across its minor axis");
        GalaxyNuclei.Inside(north, cx + 35, cy, scale: 1.25).ShouldBeTrue("grown a quarter, 37.5 px across");

        var east = GalaxyNuclei.EllipseFor("E", new CelestialObjectShape((Half)2.0, (Half)1.0, (Half)90.0), 2.0, 30.0, cx, cy, wcs);
        Math.Abs(Math.Cos(east.AngleRad)).ShouldBe(1.0, 1e-3, "east is along x");
        GalaxyNuclei.Inside(east, cx - 55, cy).ShouldBeTrue();
        GalaxyNuclei.Inside(east, cx, cy + 35).ShouldBeFalse();

        var noAngle = GalaxyNuclei.EllipseFor("A", new CelestialObjectShape((Half)2.0, (Half)1.0, Half.NaN), 2.0, 30.0, cx, cy, wcs);
        (noAngle.SemiMajorPx, noAngle.SemiMinorPx).ShouldBe((noAngle.SemiMajorPx, noAngle.SemiMajorPx));
        noAngle.SemiMajorPx.ShouldBe(60.0, 0.5);

        var noSize = GalaxyNuclei.EllipseFor("S", new CelestialObjectShape((Half)0.0, (Half)0.0, Half.NaN), 2.0, 30.0, cx, cy, wcs);
        noSize.Shaped.ShouldBeFalse();
        (noSize.SemiMajorPx, noSize.SemiMinorPx).ShouldBe((GalaxyNuclei.UnshapedSemiAxisPx, GalaxyNuclei.UnshapedSemiAxisPx));
    }

    /// <summary>
    /// PR #2700's review: a galaxy centred off the master whose body reaches into it is listed, by its extent's box against the
    /// frame, and one whose box stays outside is not, whichever way its major axis lies.
    /// </summary>
    [Fact]
    public void AnEllipseReachesTheFrameByItsAxisAlignedExtent()
    {
        const int size = 1000;
        GalaxyNuclei.Reaches(new GalaxyNuclei.Ellipse("in", 500, 500, 30, 20, 0, true), size, size).ShouldBeTrue();
        GalaxyNuclei.Reaches(new GalaxyNuclei.Ellipse("left, along x", -100, 500, 300, 50, 0, true), size, size).ShouldBeTrue("300 px along x reaches 200 px in");
        GalaxyNuclei.Reaches(new GalaxyNuclei.Ellipse("left, along y", -100, 500, 300, 50, Math.PI / 2, true), size, size).ShouldBeFalse("50 px across x stops short");
        GalaxyNuclei.Reaches(new GalaxyNuclei.Ellipse("far left", -400, 500, 300, 50, 0, true), size, size).ShouldBeFalse();
        GalaxyNuclei.Reaches(new GalaxyNuclei.Ellipse("below", 500, size + 150, 300, 200, Math.PI / 2, true), size, size).ShouldBeTrue("300 px along y reaches 150 px in");
    }

    /// <summary>
    /// PR #2700's review, through the real catalogue: a frame beside M83 (NGC 5236) whose edge is short of the galaxy's centre
    /// lists the galaxy's extent (the walk's radius and pixel filter are widened by the reach) though
    /// <see cref="GalaxyNuclei.InFrame"/> does not, and a frame far from it lists nothing.
    /// </summary>
    [Fact]
    public async Task AGalaxyCentredOffTheFrameIsListedByItsExtentAndNotAsAnInFrameCandidate()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        const int size = 1000;
        const double scale = 1.5 / 3600.0;
        // M83 at 13h37m00.9s -29d51'57": the frame's centre is 15' north of it, so the frame's south edge is 2.5' north of M83.
        static WCS Wcs(double ra, double dec) => new WCS(ra, dec)
        {
            CRPix1 = (size - 1) / 2.0, CRPix2 = (size - 1) / 2.0, CD1_1 = -scale, CD1_2 = 0, CD2_1 = 0, CD2_2 = scale
        };
        var beside = Wcs(13.6169, -29.8658 + 0.25);

        GalaxyNuclei.InFrame(db, beside, size, size).Select(static c => c.Name).ShouldNotContain(n => n.Contains("5236"));
        var listed = GalaxyNuclei.EllipsesInFrame(db, beside, size, size).ToList();
        var m83 = listed.FirstOrDefault(static e => e.Name.Contains("5236"));
        m83.ShouldNotBeNull();
        m83.Y.ShouldBeLessThan(0.0, "its centre is off the frame");
        GalaxyNuclei.Reaches(m83, size, size).ShouldBeTrue();

        GalaxyNuclei.EllipsesInFrame(db, Wcs(13.6169 + 5.0, -29.8658), size, size).Select(static e => e.Name)
            .ShouldNotContain(n => n.Contains("5236"), "a frame 75 degrees away");
    }

    /// <summary>
    /// PR #2700's review (R3.3, R4.1, R4.2): the walk's radius widened by its reach, through the real catalogue. The catalogue's
    /// grid bins declination by whole degrees, so a galaxy is missed only from a cell the walk never visits. A 100 px frame of
    /// 2 arcsec centred at +31.16 degrees walks down to +31.02 unwidened (its circumscribed circle plus 0.1 degree), never
    /// visiting the +30 cell; M33 (NGC 598 at +30.66, its catalogued extent reaching 0.49 degree north of its centre) sits
    /// there, and its extent's box reaches about 34 px over the frame's south edge. Widened by the reach (1000 px, 0.56
    /// degree) the walk visits that cell and lists it.
    /// </summary>
    [Fact]
    public async Task AGalaxyInACellTheFramesOwnWalkNeverVisitsIsFoundByTheWalksReach()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        const int size = 100;
        const double scale = 2.0 / 3600.0;
        // M33 at 01h33m50.9s +30d39'37": the frame at its right ascension, 0.5 degree north of it.
        var wcs = new WCS(1.5641, 31.16)
        {
            CRPix1 = (size - 1) / 2.0, CRPix2 = (size - 1) / 2.0, CD1_1 = -scale, CD1_2 = 0, CD2_1 = 0, CD2_2 = scale
        };
        var corner = wcs.PixelToSky(0, 0).ShouldNotBeNull();
        (corner.Dec - 0.1).ShouldBeGreaterThan(31.0, "the unwidened walk starts in the +31 cell");

        var listed = GalaxyNuclei.EllipsesInFrame(db, wcs, size, size).ToList();
        var m33 = listed.FirstOrDefault(static e => e.Name == "NGC 598");
        m33.ShouldNotBeNull($"its extent reaches the frame from the +30 cell; listed: {string.Join(", ", listed.Select(static e => e.Name))}");
        m33.Y.ShouldBeLessThan(-500.0, "its centre is far below the frame");
        GalaxyNuclei.Reaches(m33, size, size).ShouldBeTrue();
    }

    /// <summary>
    /// PR #2700's review (R2.2, R2.3): the exporter's listing path. A session whose solved master has M83 beside it, centred
    /// off the frame, lists the galaxy's extent in <c>Ellipses</c> though <c>Nuclei</c> is empty (no candidate is centred on
    /// the frame); the extents loop sitting under the no-candidates check would fail this. M83 lies in a catalogue cell the
    /// frame's own walk visits, so this pins the pixel filter's widening, not the radius's
    /// (<see cref="AGalaxyInACellTheFramesOwnWalkNeverVisitsIsFoundByTheWalksReach"/> pins that).
    /// </summary>
    [Fact]
    public async Task TheListingHoldsAnExtentForAGalaxyBesideTheFrameWithNoNucleusOnIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var db = await SharedCatalogDB.InitAsync(ct);
        using var folders = new TempFolders();
        var root = folders.Create("nuclei-listing-").FullName;
        const string session = "TestCam/None/M83/2026-01-05|TestCam|M83|None";
        const int size = 200;
        const double scale = 1.5 / 3600.0;
        var wcs = new WCS(13.6169, -29.8658 + 0.12)
        {
            CRPix1 = (size - 1) / 2.0, CRPix2 = (size - 1) / 2.0, CD1_1 = -scale, CD1_2 = 0, CD2_1 = 0, CD2_2 = scale
        };
        GalaxyNuclei.InFrame(db, wcs, size, size).ShouldBeEmpty("no galaxy is centred on this frame");

        var planes = new float[3][,];
        for (var c = 0; c < 3; c++)
        {
            planes[c] = new float[size, size];
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    planes[c][y, x] = 100f;
                }
            }
        }
        var master = new Image(planes, BitDepth.Float32, maxValue: 65535f, minValue: 0f, pedestal: 0f,
            new ImageMeta { SensorType = SensorType.Color, Gain = 100, ExposureDuration = TimeSpan.FromSeconds(120) });
        var bake = Path.Combine(root, "bake");
        Directory.CreateDirectory(bake);
        RetainedMasterStore.Write(bake, session, master, frameCount: 8, wcs: wcs);
        var row = new DatasetTileExporter.TileManifestRow(
            $"tiles/{DatasetTileExporter.Sanitize(session)}/x0_y0_master.f16", session, "TestCam", DatasetTileExporter.FrameMaster, "",
            0, 0, 128, 3, 100, 120.0, 0.01);
        File.WriteAllLines(Path.Combine(bake, DatasetTileExporter.ManifestFileName), [System.Text.Json.JsonSerializer.Serialize(row)]);
        var platesDir = Path.Combine(root, "plates", "plates");
        Directory.CreateDirectory(platesDir);
        var channel = new FieldChannelProfile(MoffatPsf.AlphaFor(2.5, 2.7), 2.7, 1.5, [.. Enumerable.Range(0, 24).Select(static b => (float)(0.01 * Math.Exp(-b / 8.0)))]);
        await StarlessFieldProfile.WriteAsync(StarlessFieldProfile.PathFor(platesDir, DatasetTileExporter.Sanitize(session)),
            new StarlessFieldProfile([channel, channel, channel], channel), ct);

        var listing = await DatasetDegradationExporter.ListGalaxyNucleiAsync(bake, Path.Combine(root, "plates"), db, [session], cancellationToken: ct);

        listing.Sessions.ShouldBe(1);
        listing.Unsolved.ShouldBeEmpty();
        listing.Nuclei.ShouldBeEmpty("no galaxy is centred on the frame");
        listing.Ellipses.ShouldContain(e => e.SessionId == session && e.Ellipse.Name.Contains("5236"));
    }

    [Fact]
    public void AnEllipseListReadsBackWhatWasWritten()
    {
        using var folders = new TempFolders();
        var path = Path.Combine(folders.Create("ellipses-").FullName, "ellipses.tsv");
        const string session = "Cam/Filter/M83/2025-03-07|Cam|M83 OSC|IDAS D3 LPS";
        GalaxyEllipseList.Write(path, ["tianwen dataset galaxy-nuclei --ellipses-out x"],
            [(session, new GalaxyNuclei.Ellipse("NGC 5236", 2092.25, 1392.5, 180.0, 160.5, double.DegreesToRadians(-35.0), true)),
             ("other|session", new GalaxyNuclei.Ellipse("IC 4329", 1, 2, 16, 16, 0, false))]);

        var read = GalaxyEllipseList.Read(path);

        read.Keys.Order(StringComparer.Ordinal).ShouldBe([session, "other|session"]);
        var m83 = read[session].ShouldHaveSingleItem();
        (m83.Name, m83.X, m83.Y, m83.SemiMajorPx, m83.SemiMinorPx, m83.Shaped).ShouldBe(("NGC 5236", 2092.25, 1392.5, 180.0, 160.5, true));
        double.RadiansToDegrees(m83.AngleRad).ShouldBe(-35.0, 0.005);
        read["other|session"].ShouldHaveSingleItem().Shaped.ShouldBeFalse();
        File.ReadLines(path).First().ShouldStartWith("# ");
    }
}

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The committed real frame solves from nothing but its own header, and this says so -- the premise
/// <see cref="T:TianWen.UI.Benchmarks.PlateSolveBenchmarks"/> rests on. A harness whose frame stopped
/// solving would measure the FAILURE path at a completely different cost and look like a win, so the
/// premise is asserted here rather than assumed there.
///
/// <para>It also reports the stage split, including the catalog COLD START that BenchmarkDotNet
/// structurally cannot measure: it happens once per process and is cached after, so a second BDN
/// iteration of it is a warm start. That stage is 51% of the plan's budget and all of phase B, which
/// is why it is worth having a number for it somewhere.</para>
///
/// <para>The frame: NGC 3576 (Statue of Liberty Nebula), SVBONY SV605CC / IMX533 3008x3008, SH61
/// EDPH 270 mm f/4.5, 60 s, N.I.N.A. It is a raw GRBG mosaic -- <c>SensorType.RGGB</c> means only
/// "this is a CFA mosaic", the pattern itself riding in the Bayer offsets -- and is deliberately
/// solved as one, because <see cref="Image.FindStarsAsync"/> debayers to mono internally and that is
/// the path a session actually takes.</para>
/// </summary>
[Collection("Astrometry")]
public class RealFrameSolveTests(ITestOutputHelper output)
{
    private const string FixtureName = "2026-02-15_00-56-23__-5.00_60.00s_0058";

    [Fact(Timeout = 600_000)]
    public async Task TheRealFrameSolvesFromItsOwnHeaderAndRecoversItsScale()
    {
        var ct = TestContext.Current.CancellationToken;

        var sw = Stopwatch.StartNew();
        var image = await SharedTestData.ExtractGZippedFitsImageAsync(FixtureName, isReadOnly: false, cancellationToken: ct);
        output.WriteLine($"load          {sw.ElapsedMilliseconds} ms  {image.Width}x{image.Height} {image.ImageMeta.SensorType} bayer=({image.ImageMeta.BayerOffsetX},{image.ImageMeta.BayerOffsetY}) channels={image.ChannelCount}");

        var dim = image.GetImageDim();
        output.WriteLine($"implied dim   {(dim is { } d ? $"{d.PixelScale:F4}\"/px {d.Width}x{d.Height} -> {d.Width * d.PixelScale / 3600.0:F2} deg" : "NONE")}");
        output.WriteLine($"header hint   RA={image.ImageMeta.TargetRA:F5}h Dec={image.ImageMeta.TargetDec:F4} (focallen={image.ImageMeta.FocalLength}mm pix={image.ImageMeta.PixelSizeX}um)");

        Assert.NotNull(dim);

        sw.Restart();
        var db = new CelestialObjectDB();
        await db.InitDBAsync(waitForTycho2BulkLoad: true, cancellationToken: ct);
        output.WriteLine($"catalog init  {sw.ElapsedMilliseconds} ms  <- phase B targets this");
        foreach (var (phase, elapsed) in db.LastInitPhaseTimings)
        {
            output.WriteLine($"   phase       {elapsed.TotalMilliseconds,8:F1} ms  {phase}");
        }
        output.WriteLine($"   tycho2      {db.Tycho2BulkLoadState}");

        sw.Restart();
        var stars = await image.FindStarsAsync(channel: 0, snrMin: 10f, cancellationToken: ct);
        output.WriteLine($"detect        {sw.ElapsedMilliseconds} ms  {stars.Count} stars at snrMin=10");

        var solver = new CatalogPlateSolver(db, NullLogger<CatalogPlateSolver>.Instance);
        var hint = double.IsNaN(image.ImageMeta.TargetRA)
            ? null
            : (Astrometry.WCS?)new Astrometry.WCS(image.ImageMeta.TargetRA, image.ImageMeta.TargetDec);

        foreach (var (label, origin) in new[] { ("hinted", hint), ("blind", null) })
        {
            sw.Restart();
            var result = await solver.SolveImageAsync(image, dim.Value, searchOrigin: origin, cancellationToken: ct);
            sw.Stop();
            if (result.Solution is { } s)
            {
                var prior = solver.LastScalePrior is { } sp
                    ? $"ratio {sp.Ratio:F5} ({sp.Candidates} cands, spread {sp.RelativeSpread:F4}) -> {dim.Value.PixelScale / sp.Ratio:F4}\"/px"
                    : "declined";
                output.WriteLine($"{label,-8} SOLVED {sw.ElapsedMilliseconds,6} ms  centre=({s.CenterRA:F5}h, {s.CenterDec:F4}) rot={s.RotationDeg:F2} scale={s.PixelScaleArcsec:F4}\"/px  CD=[{s.CD1_1:E3} {s.CD1_2:E3}; {s.CD2_1:E3} {s.CD2_2:E3}] det={(s.CD1_1 * s.CD2_2 - s.CD1_2 * s.CD2_1):E3}  race: abandoned={solver.LastParityRace.AbandonedAParity} winnerIsStd={solver.LastParityRace.WinnerIsStd} reRan={solver.LastParityRace.ReRanAbandonedParity}  quad scale: {prior}");
            }
            else
            {
                output.WriteLine($"{label,-8} NO SOLUTION after {sw.ElapsedMilliseconds} ms");
            }
        }

        // Assertions, not just output: this is the benchmark's premise and a solver regression guard.
        var solved = await _AssertSolves(solver, image, dim.Value, hint, ct);
        Shouldly.ShouldBeTestExtensions.ShouldBeLessThan(
            Math.Abs(solved.PixelScaleArcsec - dim.Value.PixelScale) / dim.Value.PixelScale, 0.01,
            $"the scale recovered from the stars ({solved.PixelScaleArcsec:F4}) must agree with the one FOCALLEN implies "
            + $"({dim.Value.PixelScale:F4}) to within 1% -- FOCALLEN is a hint, but not a wrong one");
        Shouldly.ShouldBeTestExtensions.ShouldBeLessThan(
            Math.Abs(solved.CenterDec - image.ImageMeta.TargetDec), 0.2,
            "the solved centre must be the field the header says it is");

        image.Release();
    }

    /// <summary>
    /// The same photo solves whatever its header says of where it points and at what scale: with neither stated, with only one of them, and with a wrong one. Its stars alone say how it lies
    /// (<see cref="StarPatternFinder"/>). Before, a photo that states no place was refused without a look at it, and one whose place was off by more than about a frame had no solution.
    /// </summary>
    /// <remarks>
    /// Each solution is held to that of the same photo with its own header, by a solver of its own: a solver remembers what a light path answered, and this photo names its telescope and camera, so with
    /// one for all of them the later solves would have the first one's answers.
    /// </remarks>
    [Fact(Timeout = 600_000)]
    public async Task TheRealFrameSolvesWhateverItsHeaderSays()
    {
        var ct = TestContext.Current.CancellationToken;
        var (image, silent, stated, pointed) = await WithoutAScaleAsync(ct);
        var db = await SharedCatalogDB.InitAsync(ct);
        var truth = await _AssertSolves(new CatalogPlateSolver(db, NullLogger<CatalogPlateSolver>.Instance), image, stated, pointed, ct);

        // As far off as from one side of the sky to somewhere else entirely.
        var elsewhere = new Astrometry.WCS((pointed.CenterRA + 5.0) % 24.0, pointed.CenterDec + 40.0);
        foreach (var (says, origin, scale) in ((string, Astrometry.WCS?, double?)[])
        [
            ("neither a place nor a scale", null, null), ("no place", null, 1.0), ("no scale", pointed, null),
            ("a wrong place", elsewhere, 1.0), ("a wrong place and no scale", elsewhere, null), ("a wrong place and a wrong scale", elsewhere, 1.6),
            // A focal length in the wrong unit: next to the pole the catalogue has fewer stars about so small a frame than a solve needs.
            ("a place with hardly a star and a hundredth of the scale", new Astrometry.WCS(12.86, 88.0), 0.01),
        ])
        {
            var solver = new CatalogPlateSolver(db, NullLogger<CatalogPlateSolver>.Instance);
            var sw = Stopwatch.StartNew();
            var result = await solver.SolveImageAsync(silent, scale is { } times ? new ImageDim(stated.PixelScale * times, silent.Width, silent.Height) : null, searchOrigin: origin, cancellationToken: ct);
            output.WriteLine($"{says}: {(result.Solution is { } s ? $"({s.CenterRA:F5}h, {s.CenterDec:F4}) at {s.PixelScaleArcsec:F4} arcsec/px by {result.MatchedStars} stars" : "NO SOLUTION")} in {sw.ElapsedMilliseconds} ms");

            var solution = result.Solution.ShouldNotBeNull($"the header states {says}");
            (Astrometry.CoordinateUtils.AngularSeparationDeg(solution.CenterRA, solution.CenterDec, truth.CenterRA, truth.CenterDec) * 3600.0 / truth.PixelScaleArcsec).ShouldBeLessThan(0.5, says);
            (solution.PixelScaleArcsec / truth.PixelScaleArcsec).ShouldBe(1.0, 0.0002, says);
            solver.LastOriginSource.ShouldBe(CatalogPlateSolver.OriginSource.StarPatterns, says);
        }

        image.Release();
    }

    /// <summary>A photo that shows the sky the wrong way round, as one through a star diagonal does or one whose rows were written from the bottom up, is found by its stars alone as well.</summary>
    [Fact(Timeout = 600_000)]
    public async Task APhotoThatShowsTheSkyTheWrongWayRoundSolvesToo()
    {
        var ct = TestContext.Current.CancellationToken;
        var (image, silent, _, _) = await WithoutAScaleAsync(ct);
        var (height, width) = (silent.Height, silent.Width);
        var (rows, turned) = (silent.GetChannelArray(0), new float[height, width]);
        for (var y = 0; y < height; y++)
        {
            MemoryMarshal.CreateReadOnlySpan(ref rows[height - 1 - y, 0], width).CopyTo(MemoryMarshal.CreateSpan(ref turned[y, 0], width));
        }
        var upsideDown = new Image([turned], silent.BitDepth, silent.MaxValue, silent.MinValue, silent.Pedestal, silent.ImageMeta, silent.SamplesAreUnitReferred);

        var solver = new CatalogPlateSolver(await SharedCatalogDB.InitAsync(ct), NullLogger<CatalogPlateSolver>.Instance);
        var asItIs = (await solver.SolveImageAsync(silent, cancellationToken: ct)).Solution.ShouldNotBeNull();
        var way = solver.LastStarPattern.ShouldNotBeNull().Mirrored;
        var solution = (await solver.SolveImageAsync(upsideDown, cancellationToken: ct)).Solution.ShouldNotBeNull();

        solver.LastStarPattern.ShouldNotBeNull().Mirrored.ShouldBe(!way);
        foreach (var (x, y) in ((int, int)[])[(width / 2, height / 2), (100, 100), (width - 100, 100), (100, height - 100), (width - 100, height - 100)])
        {
            var (here, there) = (asItIs.PixelToSky(x, y).ShouldNotBeNull(), solution.PixelToSky(x, height - 1 - y).ShouldNotBeNull());
            (Astrometry.CoordinateUtils.AngularSeparationDeg(here.RA, here.Dec, there.RA, there.Dec) * 3600.0 / asItIs.PixelScaleArcsec).ShouldBeLessThan(1.0, $"what stands at ({x}, {y})");
        }

        image.Release();
    }

    /// <summary>A caller's radius says that the frame lies within it: whatever the stars would say of a place outside, it is not an answer to that question.</summary>
    [Fact(Timeout = 600_000)]
    public async Task NothingIsAnsweredOutsideTheCallersRadius()
    {
        var ct = TestContext.Current.CancellationToken;
        var (image, _, stated, pointed) = await WithoutAScaleAsync(ct);
        var solver = new CatalogPlateSolver(await SharedCatalogDB.InitAsync(ct), NullLogger<CatalogPlateSolver>.Instance);
        var tenDegreesOff = new Astrometry.WCS(pointed.CenterRA, pointed.CenterDec + 10.0);

        var outside = await solver.SolveImageAsync(image, stated, searchOrigin: tenDegreesOff, searchRadius: 8.0, cancellationToken: ct);
        outside.Solution.ShouldBeNull();
        outside.DetectedStars.ShouldBe((await solver.DetectStarsAsync(image, ct)).Count, "what a failed solve says of the photo is how many stars it can be measured by, not every one that it was asked for");
        solver.LastStarPattern.ShouldBeNull();
        solver.LastRaceRanToItsEnd.ShouldBeTrue("no photo is given up before the race has tried every pair, and not only those of its short first go");

        // Off by more than the radius and by less than a frame, where the race from the hint still locks.
        var lessThanAFrameOff = new Astrometry.WCS(pointed.CenterRA, pointed.CenterDec + 0.6);
        (await solver.SolveImageAsync(image, stated, searchOrigin: lessThanAFrameOff, searchRadius: 0.36, cancellationToken: ct)).Solution.ShouldBeNull();
        (await solver.SolveImageAsync(image, stated, searchOrigin: lessThanAFrameOff, searchRadius: 0.8, cancellationToken: ct)).Solution.ShouldNotBeNull();

        // Off by a hair more than the radius: the stars name a place, and the fit from there ends outside. What the failed solve says of the catalogue is what it read about the hint.
        // The stars name a place to within a hair of the fit's, so the hint is set 0.6 degrees from the fit on the side of that place, and the radius between the two.
        var fit = (await solver.SolveImageAsync(image, stated, searchOrigin: tenDegreesOff, cancellationToken: ct)).Solution.ShouldNotBeNull();
        var named = solver.LastStarPattern.ShouldNotBeNull();
        var cosDec = Math.Cos(double.DegreesToRadians(fit.CenterDec));
        var (east, north) = ((named.RaHours - fit.CenterRA) * 15.0 * cosDec, named.DecDeg - fit.CenterDec);
        var toHint = 0.6 / Math.Sqrt((east * east) + (north * north));
        var besideTheFit = new Astrometry.WCS(fit.CenterRA + (toHint * east / (15.0 * cosDec)), fit.CenterDec + (toHint * north));
        var namedOff = CoordinateUtils.AngularSeparationDeg(besideTheFit.CenterRA, besideTheFit.CenterDec, named.RaHours, named.DecDeg);
        var fitOff = CoordinateUtils.AngularSeparationDeg(besideTheFit.CenterRA, besideTheFit.CenterDec, fit.CenterRA, fit.CenterDec);
        namedOff.ShouldBeLessThan(fitOff, "premise: the place that the stars name is nearer to the hint than the fit's middle");
        var between = (namedOff + fitOff) / 2.0;

        var justOutside = await solver.SolveImageAsync(image, stated, searchOrigin: besideTheFit, searchRadius: between, cancellationToken: ct);
        justOutside.Solution.ShouldBeNull();
        solver.LastStarPattern.ShouldNotBeNull("premise: the stars named a place, so a second solve read the catalogue about it");
        var across = Math.Max(stated.FieldOfView.width, stated.FieldOfView.height);
        var readAboutHint = solver.QueryCatalogStarsInRegion(besideTheFit, Math.Min(between + (0.75 * across), 1.5 * across), image.ImageMeta.ExposureStartTime.JulianYearsSinceJ2000());
        justOutside.CatalogStars.ShouldBe(readAboutHint.Count);

        var within = (await solver.SolveImageAsync(image, stated, searchOrigin: tenDegreesOff, searchRadius: 12.0, cancellationToken: ct)).Solution.ShouldNotBeNull();
        within.CenterDec.ShouldBe(pointed.CenterDec, 0.2);

        var blank = await solver.SolveImageAsync(new Image([new float[64, 64]], image.BitDepth, 1f, 0f, 0f, image.ImageMeta, true), cancellationToken: ct);
        blank.Solution.ShouldBeNull();
        blank.CatalogStars.ShouldBe(0, "no catalogue stars were asked for, whatever the solve before this one asked");

        image.Release();
    }

    /// <summary>
    /// A radius says how far off the answer may lie, and not which of the frame's stars there are: a narrow one hides none of them, and a wide one brings no more of the sky than the solve reads.
    /// </summary>
    [Fact(Timeout = 600_000)]
    public async Task ANarrowRadiusHidesNoStarOfThePhotoAndAWideOneBringsNoMoreThanTheSolveReads()
    {
        var ct = TestContext.Current.CancellationToken;
        var (image, _, stated, pointed) = await WithoutAScaleAsync(ct);
        var db = await SharedCatalogDB.InitAsync(ct);
        var results = new System.Collections.Generic.Dictionary<double, PlateSolveResult>();
        foreach (var radius in (double[])[0.1, 10.0, 60.0])
        {
            var result = results[radius] = await new CatalogPlateSolver(db, NullLogger<CatalogPlateSolver>.Instance)
                .SolveImageAsync(image, stated, searchOrigin: pointed, searchRadius: radius, cancellationToken: ct);
            output.WriteLine($"within {radius} degrees: {result.MatchedStars} of {result.DetectedStars} stars, {result.CatalogStars} of the catalogue, in {result.Elapsed.TotalMilliseconds:F0} ms");
            result.Solution.ShouldNotBeNull($"within {radius} degrees");
        }

        results[0.1].MatchedStars.ShouldBe(results[10.0].MatchedStars);
        results[60.0].CatalogStars.ShouldBe(results[10.0].CatalogStars);

        image.Release();
    }

    /// <summary>
    /// A wrong place where the sky is full of stars is given up soon. The race tries every pair of stars that there is about it: nine million in the Carina Nebula, 12 seconds and more, where the
    /// photo's own stars say where it lies in less than a tenth of one.
    /// </summary>
    [Fact(Timeout = 600_000)]
    public async Task AWrongPlaceAmongManyStarsIsGivenUpSoon()
    {
        var ct = TestContext.Current.CancellationToken;
        var image = await SharedTestData.ExtractGZippedFitsImageAsync("eta-Carinae-2022-12-24-hole-sweep-crop", isReadOnly: false, cancellationToken: ct);
        var solver = new CatalogPlateSolver(await SharedCatalogDB.InitAsync(ct), NullLogger<CatalogPlateSolver>.Instance);

        var result = await solver.SolveImageAsync(image, new ImageDim(5.976, image.Width, image.Height), searchOrigin: new Astrometry.WCS(10.7327, -56.55), cancellationToken: ct);

        output.WriteLine($"{solver.LastSeedHypotheses:N0} pairs tried");
        var solution = result.Solution.ShouldNotBeNull();
        (Astrometry.CoordinateUtils.AngularSeparationDeg(solution.CenterRA, solution.CenterDec, 10.7327, -59.548) * 3600.0).ShouldBeLessThan(6.0, "arc seconds, so a pixel");
        solver.LastOriginSource.ShouldBe(CatalogPlateSolver.OriginSource.StarPatterns);
        // Two parities with three pools of pairs each, and each at the end of what it has.
        solver.LastSeedHypotheses.ShouldBeInRange(6 * CatalogPlateSolver.QuickRaceHypothesisBudget, 7 * CatalogPlateSolver.QuickRaceHypothesisBudget);
        solver.LastRaceRanToItsEnd.ShouldBeFalse();

        image.Release();
    }

    /// <summary>
    /// What a light path remembers is how wrong its TYPED focal length is. A solve whose scale the stars gave has none behind it: it does not take the remembered error for its own, and it teaches nothing,
    /// for its ratio of about one would be read by the next frame that does carry a focal length as that frame's error (#2279).
    /// </summary>
    [Fact(Timeout = 600_000)]
    public async Task ASolveByTheStarsAloneNeitherReadsNorTeachesWhatALightPathRemembers()
    {
        var ct = TestContext.Current.CancellationToken;
        var (image, silent, stated, pointed) = await WithoutAScaleAsync(ct);
        var db = await SharedCatalogDB.InitAsync(ct);

        var taught = new CatalogPlateSolver(db, NullLogger<CatalogPlateSolver>.Instance);
        taught.Hints.Store(silent.ImageMeta, scaleRatio: 1.0375f, winnerIsStd: true);
        (await taught.SolveImageAsync(silent, searchOrigin: pointed, cancellationToken: ct)).Solution.ShouldNotBeNull().PixelScaleArcsec.ShouldBe(stated.PixelScale, stated.PixelScale * 0.01);
        taught.Hints.TryGet(silent.ImageMeta).ShouldNotBeNull().ScaleRatio.ShouldBe(1.0375f);

        var fresh = new CatalogPlateSolver(db, NullLogger<CatalogPlateSolver>.Instance);
        (await fresh.SolveImageAsync(silent, searchOrigin: pointed, cancellationToken: ct)).Solution.ShouldNotBeNull();
        fresh.Hints.Count.ShouldBe(0);
        (await fresh.SolveImageAsync(image, stated, searchOrigin: pointed, cancellationToken: ct)).Solution.ShouldNotBeNull();
        fresh.Hints.Count.ShouldBe(1, "premise: a solve from a stated scale is what teaches the light path");

        image.Release();
    }

    /// <summary>The photo, the same pixels under a header that names no focal length, so that nothing derives a scale from it, and what the photo's own header says of its scale and its place.</summary>
    private static async Task<(Image Photo, Image Silent, ImageDim Stated, Astrometry.WCS Pointed)> WithoutAScaleAsync(System.Threading.CancellationToken ct)
    {
        var image = await SharedTestData.ExtractGZippedFitsImageAsync(FixtureName, isReadOnly: false, cancellationToken: ct);
        var planes = new float[image.ChannelCount][,];
        for (var c = 0; c < planes.Length; c++)
        {
            planes[c] = image.GetChannelArray(c);
        }

        var silent = new Image(planes, image.BitDepth, image.MaxValue, image.MinValue, image.Pedestal, image.ImageMeta with { FocalLength = -1 }, image.SamplesAreUnitReferred);
        var pointed = new Astrometry.WCS(image.ImageMeta.TargetRA, image.ImageMeta.TargetDec);
        silent.GetImageDim(pointed).ShouldBeNull("premise: nothing in the header says how large the photo is drawn");
        return (image, silent, image.GetImageDim().ShouldNotBeNull(), pointed);
    }

    /// <summary>
    /// A frame whose header points somewhere else entirely still solves. The Vela panel 10 crop
    /// carries its PARENT panel's pointing -- <c>OBJECT = HD 72800</c> is accurate to 0.4 arcmin, but
    /// the pixels are 93 arcmin from it, on a 2.17 deg field -- so the anchor pool the seed projects
    /// from the hint lands 74% outside the frame and starves. Before the solver looked for a frame away
    /// from its hint, this returned no solution at ANY radius out to 12 deg and any scale from 0.5x to 2x;
    /// ASTAP solved it in 0.7 s, which is what said the gap was ours.
    /// </summary>
    /// <remarks>
    /// <para>The two assertions are deliberately opposed. "It solves" alone would pass on a solver that
    /// simply trusted the hint if the hint were ever fixed; "the answer is far from the hint" alone
    /// would pass on garbage. Together they say the solver went looking and came back with the right
    /// field -- and the second one is what fails if every relocation path is removed.</para>
    /// <para>The third says WHICH path: the quad seed, ahead of the parity race, not the search by the
    /// stars alone behind it. A search there answered this frame in 48 ms; the seconds were the two
    /// parities failing at the header's pointing before it ran, so a relocation that happens after them
    /// saves nothing by construction (phase C3, attempt 1). A solve that still reaches the search here is
    /// correct and slow, and this is what says so.</para>
    /// </remarks>
    [Fact(Timeout = 600_000)]
    public async Task TheCropWhoseHeaderPointsElsewhereStillSolves()
    {
        var ct = TestContext.Current.CancellationToken;

        var image = await SharedTestData.ExtractGZippedFitsImageAsync(
            "Vela_SNR_Panel_10-Multi-NB-color-Hydrogen-alpha-Oxygen_III-crop", isReadOnly: false, cancellationToken: ct);
        var dim = image.GetImageDim();
        Assert.NotNull(dim);

        var db = await SharedCatalogDB.InitAsync(ct);
        var solver = new CatalogPlateSolver(db, NullLogger<CatalogPlateSolver>.Instance);

        var hint = new Astrometry.WCS(image.ImageMeta.TargetRA, image.ImageMeta.TargetDec);
        var sw = Stopwatch.StartNew();
        var result = await solver.SolveImageAsync(image, dim.Value, searchOrigin: hint, cancellationToken: ct);
        sw.Stop();

        Assert.NotNull(result.Solution);
        var solved = result.Solution.Value;
        var offArcmin = 60.0 * Astrometry.CoordinateUtils.AngularSeparationDeg(
            hint.CenterRA, hint.CenterDec, solved.CenterRA, solved.CenterDec);
        output.WriteLine($"solved {sw.ElapsedMilliseconds} ms at ({solved.CenterRA:F5}h, {solved.CenterDec:F4}) " +
            $"{offArcmin:F0} arcmin off the header hint, {solved.PixelScaleArcsec:F4}\"/px, {result.MatchedStars} matched");

        // ASTAP puts this field at 08:41:47.5 -48:02:24 with 71 of 72 quads matched; agreeing with an
        // independent solver is the only oracle this fixture has, since its own header does not know.
        Shouldly.ShouldBeTestExtensions.ShouldBeLessThan(
            Astrometry.CoordinateUtils.AngularSeparationDeg(8.69653, -48.0400, solved.CenterRA, solved.CenterDec), 0.1,
            "the relocated solve must land where an independent solver puts this field");
        Shouldly.ShouldBeTestExtensions.ShouldBeGreaterThan(offArcmin, 60.0,
            "the whole point is that the answer is NOT near the header hint -- if this drops below an "
            + "arcminute the test has stopped exercising relocation at all");

        Assert.NotNull(solver.LastQuadSeed);
        var quadSeed = solver.LastQuadSeed.Value;
        output.WriteLine($"quad seed {quadSeed.Inliers}/{quadSeed.RawPairs} moved the origin {60.0 * quadSeed.RelocationDeg:F1} arcmin, "
            + $"scale ratio {quadSeed.ScaleRatio:F5}, {(quadSeed.IsStd ? "standard" : "mirror")} parity; origin source {solver.LastOriginSource}");
        Shouldly.ShouldBeTestExtensions.ShouldBe(solver.LastOriginSource, CatalogPlateSolver.OriginSource.QuadSeed,
            "the relocation must come from the quad seed AHEAD of the parity race; reaching the search by the stars alone means the race ran and failed at the hint first");
        Shouldly.ShouldBeTestExtensions.ShouldBeGreaterThan(60.0 * quadSeed.RelocationDeg, 60.0,
            "the seed must have moved the origin by the header error, not merely locked where the hint already was");
        Shouldly.ShouldBeTestExtensions.ShouldBe(quadSeed.IsStd, solver.LastParityRace.WinnerIsStd,
            "the parity read off the seed's determinant must be the parity that actually won the race, or the belief caps the wrong half");

        // And now the SAME rig twice more, on one solver, which is what a session does all night. The two parities run one after the
        // other here, the winner first: raced, how far the abandoned half gets before the winner's claim is up to the scheduler, and on
        // a starved runner it reached its own cap first (108,193 hypotheses against a cap of 100,000, #2417).
        //
        // Before the quad seed this was the cache's end-to-end pin: the second solve spent 1.6x fewer
        // hypotheses (9,165,717 -> 5,813,171) because the remembered PARITY capped the doubted half.
        // The quad seed measures parity and scale on the frame itself, ahead of the race, so the first
        // solve already knows everything the cache could tell the second. What is pinned now is that no
        // material saving is LEFT, and it is pinned on the half that ANSWERS: that scan is deterministic
        // for a given input, so the two solves must spend exactly the same on it, and a second solve
        // markedly cheaper there would mean the seed had stopped supplying parity or scale and the cache
        // was covering for it. The abandoned half is compared too, now that the two run in a fixed order:
        // raced, its count is quantised to the 4,096-hypothesis cancellation check and lands one quantum
        // either way depending on where the winner's claim caught it, which is how the total read 8,381
        // on one CI run and 12,477 on the next for this very frame (2026-09-01) and broke a +/-25% band
        // on the total. And the claim must have stopped it long before the per-pool budget the cache
        // would cap it at, which is the operational meaning of "nothing left to add". The cache's own
        // behaviour is pinned in SolveHintCacheTests; its end-to-end win survives only on a frame where
        // the quad seed declines, which no committed fixture reproduces.
        var (racedWinner, _) = solver.LastSeedHypothesesByOutcome;
        var inOrder = new CatalogPlateSolver(db, NullLogger<CatalogPlateSolver>.Instance) { ParityOrderForTest = quadSeed.IsStd };
        Assert.NotNull((await inOrder.SolveImageAsync(image, dim.Value, searchOrigin: hint, cancellationToken: ct)).Solution);
        var firstTotal = inOrder.LastSeedHypotheses;
        var (firstWinner, firstAbandoned) = inOrder.LastSeedHypothesesByOutcome;
        var swSecond = Stopwatch.StartNew();
        var again = await inOrder.SolveImageAsync(image, dim.Value, searchOrigin: hint, cancellationToken: ct);
        swSecond.Stop();
        var secondTotal = inOrder.LastSeedHypotheses;
        var (secondWinner, secondAbandoned) = inOrder.LastSeedHypothesesByOutcome;
        output.WriteLine($"second solve {swSecond.ElapsedMilliseconds} ms, seed hypotheses {firstTotal:N0} -> {secondTotal:N0}; "
            + $"winning parity {firstWinner:N0} -> {secondWinner:N0}, abandoned parity {firstAbandoned:N0} -> {secondAbandoned:N0}");

        Assert.NotNull(again.Solution);
        var solvedAgain = again.Solution.Value;
        Shouldly.ShouldBeTestExtensions.ShouldBeLessThan(
            Astrometry.CoordinateUtils.AngularSeparationDeg(
                solved.CenterRA, solved.CenterDec, solvedAgain.CenterRA, solvedAgain.CenterDec),
            1.0 / 3600.0,
            "a remembered scale and parity may make the solve cheaper, never different");
        Shouldly.ShouldBeTestExtensions.ShouldBe(inOrder.LastOriginSource, CatalogPlateSolver.OriginSource.QuadSeed,
            "the second solve must relocate through the quad seed as the first did");
        Shouldly.ShouldBeTestExtensions.ShouldBe(firstWinner, racedWinner,
            "the half that answers spends the same raced or run first: its scan depends on the frame alone");
        Shouldly.ShouldBeTestExtensions.ShouldBe(secondWinner, firstWinner,
            "the winning parity's scan is deterministic for a given input, and the quad seed already told the FIRST solve "
            + "its parity and scale, so a remembered light path has nothing to change on the half that answers");
        Shouldly.ShouldBeTestExtensions.ShouldBeLessThan(firstAbandoned, CatalogPlateSolver.DoubtedParityHypothesisBudget,
            "the winner's claim must stop the abandoned half within a few 4,096-hypothesis cancellation quanta on the FIRST "
            + "solve, long before the per-pool budget a remembered parity would cap it at; otherwise the cache had a saving left");
        Shouldly.ShouldBeTestExtensions.ShouldBe(secondAbandoned, firstAbandoned,
            "and on the second solve, where the cache does cap it, the claim still comes first, at the same place");

        image.Release();
    }

    private static async Task<Astrometry.WCS> _AssertSolves(
        CatalogPlateSolver solver, Image image, ImageDim dim,
        Astrometry.WCS? hint, System.Threading.CancellationToken ct)
    {
        var result = await solver.SolveImageAsync(image, dim, searchOrigin: hint, cancellationToken: ct);
        Assert.NotNull(result.Solution);
        return result.Solution.Value;
    }
}

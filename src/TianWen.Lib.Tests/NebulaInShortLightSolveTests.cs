using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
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
/// A bright nebula in short light: its glow counts as noise for the finder that a photo is measured by, which sees a few bright stars and no more. The photo is then asked of every star that it shows
/// (<see cref="FrameStarFinder"/>, made for the star remover), and they say where it lies.
/// </summary>
/// <remarks>
/// After two 60 s lights of M42 in H-alpha (2026-12-31), made fainter on purpose: with an eighth of their light the solver's own finder sees 11 and 12 stars, which do not say where the photo lies, and
/// this one 366 and 294, which do.
/// </remarks>
public class NebulaInShortLightSolveTests(ITestOutputHelper output)
{
    /// <param name="scaleArcsec">Arc seconds a pixel.</param>
    /// <param name="size">The photo's side in pixels.</param>
    /// <param name="sigma">How wide its stars are drawn, in pixels.</param>
    /// <param name="binned">How many pixels a side the solve reads as one: more than one where a pixel is under 1.5 arc seconds and the stars are wide enough.</param>
    /// <param name="sensor">With a colour sensor each photosite has its colour's share of the light.</param>
    [Theory(Timeout = 120_000)]
    [InlineData(3.6, 1000, 1.4f, 1, SensorType.Monochrome)]
    [InlineData(1.4, 2300, 1.4f, 1, SensorType.Monochrome)]
    [InlineData(0.9, 2800, 2.8f, 2, SensorType.Monochrome)]
    [InlineData(3.6, 1000, 1.4f, 1, SensorType.RGGB)]
    [InlineData(0.9, 2800, 2.8f, 2, SensorType.RGGB)]
    public async Task ANebulaInShortLightIsFoundByEveryStarThatItShows(double scaleArcsec, int size, float sigma, int binned, SensorType sensor)
    {
        var (_, frame, truth, inside) = await DrawnAsync(scaleArcsec, size, bright: 7, sigma, sensor);
        var said = new RecordingLogger();
        var solver = new CatalogPlateSolver(await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken), said);
        var outside = await SolveAsync(solver, frame, truth, scaleArcsec, within: 1.0);
        outside.Solution.ShouldBeNull("it lies three degrees off");
        outside.DetectedStars.ShouldBe(7, "premise: enough for a solve, and fewer than the eight that the search asks for");
        solver.LastDetectionBinning.Used.ShouldBe(binned, "premise: how the solve reads it, and so every star is looked for");

        var result = await SolveAsync(solver, frame, truth, scaleArcsec);

        var solution = result.Solution.ShouldNotBeNull();
        output.WriteLine($"{inside} stars of the catalogue in the photo, {result.DetectedStars} found, {result.MatchedStars} of them the catalogue's, at {solution.PixelScaleArcsec:F4} arcsec/px");
        solver.LastOriginSource.ShouldBe(CatalogPlateSolver.OriginSource.StarPatterns);
        said.Messages.Count(message => message.Contains("FrameStarFinder found") && message.Contains($"({size / binned}x{size / binned})")).ShouldBe(2, "both solves look for every star in the picture as the solve reads it, at a quarter of the work where that is binned");
        result.MatchedStars.ShouldBeGreaterThan(inside / 2, "the solution stands on the faint stars too, and not on the few bright ones alone");
        foreach (var (x, y) in ((double, double)[])[(size / 2.0, size / 2.0), (0.1 * size, 0.1 * size), (0.9 * size, 0.1 * size), (0.1 * size, 0.9 * size), (0.9 * size, 0.9 * size)])
        {
            var (here, there) = (solution.PixelToSky(x, y).ShouldNotBeNull(), truth.PixelToSky(x, y).ShouldNotBeNull());
            (CoordinateUtils.AngularSeparationDeg(here.RA, here.Dec, there.RA, there.Dec) * 3600.0 / scaleArcsec).ShouldBeLessThan(1.0, $"what stands at ({x}, {y})");
        }
    }

    /// <summary>
    /// The same photo with fewer bright stars than a solve needs is given up at once: it is under-exposed, and the ramp of a polar alignment, which times out a step that takes long, is to go on to its
    /// next exposure and not to end at one that nothing can be measured by.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task APhotoWithHardlyAStarToMeasureItByIsLeftToALongerExposure()
    {
        const double ScaleArcsec = 1.4;
        var ct = TestContext.Current.CancellationToken;
        var db = await SharedCatalogDB.InitAsync(ct);
        var (solver, frame, truth, _) = await DrawnAsync(ScaleArcsec, 2300, bright: 4);
        var marks = FrameStarFinder.FindStandingOut(frame, float.NaN, ct).Select(static mark => new Vector2(mark.X, mark.Y)).ToArray();
        StarPatternFinder.TryFind(marks, frame.Width, frame.Height, db, ScaleArcsec, cancellationToken: ct).ShouldNotBeNull("premise: every star that it shows would say where it lies");

        var toldAPlace = await SolveAsync(solver, frame, truth, ScaleArcsec);
        toldAPlace.Solution.ShouldBeNull();
        toldAPlace.DetectedStars.ShouldBe(4);

        // Told its scale alone, and by a solver that has seen no photo before.
        solver = new CatalogPlateSolver(db, NullLogger<CatalogPlateSolver>.Instance);
        var toldNone = await solver.SolveImageAsync(frame, new ImageDim(ScaleArcsec, frame.Width, frame.Height), cancellationToken: ct);
        toldNone.Solution.ShouldBeNull();
        toldNone.DetectedStars.ShouldBe(4);
    }

    // Three degrees off, and with a limit, so that no search goes over the whole sky.
    private static Task<PlateSolveResult> SolveAsync(CatalogPlateSolver solver, Image frame, WCS truth, double scaleArcsec, double within = 8.0)
        => solver.SolveImageAsync(frame, new ImageDim(scaleArcsec, frame.Width, frame.Height), searchOrigin: new WCS(truth.CenterRA, truth.CenterDec + 3.0), searchRadius: within,
            cancellationToken: TestContext.Current.CancellationToken);

    /// <summary>The photo, a solver for it, how it lies, and how many stars of the catalogue lie in it.</summary>
    private static async Task<(CatalogPlateSolver Solver, Image Frame, WCS Truth, int Inside)> DrawnAsync(double scaleArcsec, int size, int bright, float sigma = 1.4f,
        SensorType sensor = SensorType.Monochrome)
    {
        const float Sky = 1000f, Noise = 10f;
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var perPixel = scaleArcsec / 3600.0;
        var truth = new WCS(5.588, -5.39) { CRPix1 = size / 2.0, CRPix2 = size / 2.0, CD1_1 = -perPixel, CD1_2 = 0.0, CD2_1 = 0.0, CD2_2 = -perPixel };

        // The nebula: a glow over the middle, twice as bright as the sky, whose light brings noise of its own.
        var light = new float[size, size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var (dx, dy) = ((x - (0.5f * size)) / (0.25f * size), (y - (0.45f * size)) / (0.2f * size));
                light[y, x] = Sky * (1f + (2f * MathF.Exp(-0.5f * ((dx * dx) + (dy * dy)))));
            }
        }

        // Its stars. The brightest few that stand apart are bright here too (three beside the Trapezium run into one at a coarse scale). Each other one stands four times the noise over its place, or
        // twice where it is twice as wide: too little for one pixel to tell, and plenty for a star's pixels together.
        var stars = StarsIn(db, truth, size);
        var apart = new List<(double X, double Y)>();
        foreach (var (_, atX, atY) in stars)
        {
            var isBright = apart.Count < bright && apart.TrueForAll(other => Math.Abs(other.X - atX) + Math.Abs(other.Y - atY) > 30.0);
            if (isBright)
            {
                apart.Add((atX, atY));
            }
            var peak = isBright ? 250f * Noise : 5.9f / sigma * Noise * MathF.Sqrt(light[(int)atY, (int)atX] / Sky);
            var reach = (int)(4.5f * sigma);
            for (var y = (int)atY - reach; y <= (int)atY + reach + 1; y++)
            {
                for (var x = (int)atX - reach; x <= (int)atX + reach + 1; x++)
                {
                    light[y, x] += peak * (float)Math.Exp(-(((x - atX) * (x - atX)) + ((y - atY) * (y - atY))) / (2.0 * sigma * sigma));
                }
            }
        }

        var random = new Random(7);
        ReadOnlySpan<float> shares = sensor is SensorType.RGGB ? [0.6f, 1f, 1f, 0.8f] : [1f, 1f, 1f, 1f];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                light[y, x] *= shares[((y & 1) << 1) | (x & 1)];
                light[y, x] += Noise * MathF.Sqrt(light[y, x] / Sky) * (float)(Math.Sqrt(-2.0 * Math.Log(1.0 - random.NextDouble())) * Math.Cos(2.0 * Math.PI * random.NextDouble()));
            }
        }
        var frame = new Image([light], BitDepth.Int16, 65535f, 0f, 0f, new ImageMeta { SensorType = sensor, ExposureDuration = TimeSpan.FromSeconds(8), TargetRA = double.NaN, TargetDec = double.NaN });
        return (new CatalogPlateSolver(db, NullLogger<CatalogPlateSolver>.Instance), frame, truth, stars.Length);
    }

    /// <summary>The catalogue's stars in a photo, the brightest first, none so near its edge that it is cut.</summary>
    private static (float VMag, double X, double Y)[] StarsIn(ICelestialObjectDB db, WCS lies, int size)
    {
        var stars = new List<(float VMag, double X, double Y)>();
        using var some = ScratchMemory.Rent<Tycho2StarLite>(1 << 16);
        for (var at = 0; at < db.Tycho2StarCount; at += 1 << 16)
        {
            foreach (ref readonly var star in some.AsSpan()[..db.CopyTycho2Stars(some.AsSpan(), at)])
            {
                if (star.VMag <= 11.8f && Math.Abs(star.DecDeg - lies.CenterDec) < 2.0 && Math.Abs(star.RaHours - lies.CenterRA) < 0.2
                    && lies.SkyToPixel(star.RaHours, star.DecDeg) is { } place && place.X > 20 && place.Y > 20 && place.X < size - 20 && place.Y < size - 20)
                {
                    stars.Add((star.VMag, place.X, place.Y));
                }
            }
        }
        return [.. stars.OrderBy(static star => star.VMag)];
    }
}

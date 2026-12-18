using System;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="PointSourceFinder.FindAgainstGrain"/>, the starless builder's grain pass (#2203, 2026-12-19), against fields
/// whose truth is known: its grain is the noise through the finder's filter, read away from the known sources so the bumps a
/// subtraction left there do not lift it; it finds faint stars at its threshold of that grain and no noise peaks; and the
/// builder takes what it finds on smooth sky only.
/// </summary>
public sealed class PointSourceFinderNoiseTests(ITestOutputHelper output)
{
    private const int Size = 768;
    private const double Fwhm = 2.3548;

    // White noise of unit sigma through the finder's Gaussian (sigma 1 px): 1 / (2 sqrt(pi)).
    private static readonly double FilteredNoise = 1.0 / (2.0 * Math.Sqrt(Math.PI));

    private static float[] WhiteNoise(Random rng, int n)
    {
        var plane = new float[n];
        for (var i = 0; i < n; i++)
        {
            plane[i] = 100f + (float)(Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble()));
        }
        return plane;
    }

    // A round Gaussian star of unit sigma (the finder's FWHM), point-sampled: the test judges detection, not photometry.
    private static void Star(float[] plane, double cx, double cy, double peak)
    {
        for (var y = (int)cy - 6; y <= (int)cy + 6; y++)
        {
            for (var x = (int)cx - 6; x <= (int)cx + 6; x++)
            {
                if (x >= 0 && y >= 0 && x < Size && y < Size)
                {
                    var dx = x - cx;
                    var dy = y - cy;
                    plane[y * Size + x] += (float)(peak * Math.Exp(-0.5 * (dx * dx + dy * dy)));
                }
            }
        }
    }

    private static bool Near(PointSource f, (float X, float Y) s, double within)
        => (f.X - s.X) * (f.X - s.X) + (f.Y - s.Y) * (f.Y - s.Y) <= within * within;

    [Fact]
    public void OnNoiseAloneTheGrainIsTheFilteredNoiseAndNothingIsFound()
    {
        var plane = WhiteNoise(new Random(11), Size * Size);

        var (found, grain) = PointSourceFinder.FindAgainstGrain(plane, Size, Size, null, Fwhm, 6f, [], 33);

        output.WriteLine($"noise alone: grain {grain:F4} against {FilteredNoise:F4}, found {found.Length}");
        grain.ShouldBe((float)FilteredNoise, FilteredNoise * 0.05, "the grain is the noise through the finder's filter");
        found.Length.ShouldBe(0, "no noise peak stands at 6 sigma of the grain on 0.6 Mpx");
    }

    [Fact]
    public void TheBumpsASubtractionLeftAtTheKnownSourcesDoNotLiftTheGrainAndTheFaintStarsAreFound()
    {
        var rng = new Random(5);
        var plane = WhiteNoise(rng, Size * Size);
        // 3,000 known sources whose subtraction left a bump of twice the noise each: what a residual looks like.
        var known = new (float X, float Y)[3000];
        for (var i = 0; i < known.Length; i++)
        {
            known[i] = ((float)(8 + rng.NextDouble() * (Size - 16)), (float)(8 + rng.NextDouble() * (Size - 16)));
            Star(plane, known[i].X, known[i].Y, 2.0);
        }
        // Faint stars on a grid, away from every known source, each 5.5 times the noise at its peak. Through the filter a
        // star keeps half its peak, and on a half-pixel centre 0.88 of that: about 8.5 sigma of the grain, so one in 200
        // falls under 6 by its noise. (At 4.5 it was about 7, and one in six did, 2026-12-19.)
        var faint = (from gy in Enumerable.Range(0, 14) from gx in Enumerable.Range(0, 14) select ((float)(30.5 + gx * 51.0), (float)(30.5 + gy * 51.0)))
            .Where(s => known.All(k => (k.X - s.Item1) * (k.X - s.Item1) + (k.Y - s.Item2) * (k.Y - s.Item2) > 64.0)).ToArray();
        foreach (var (x, y) in faint)
        {
            Star(plane, x, y, 5.5);
        }

        var (found, grain) = PointSourceFinder.FindAgainstGrain(plane, Size, Size, null, Fwhm, 6f, known, 33);
        var (unmasked, liftedGrain) = PointSourceFinder.FindAgainstGrain(plane, Size, Size, null, Fwhm, 6f, [], 33);
        var faintFound = faint.Count(s => found.Any(f => Near(f, s, 1.5)));
        var stray = found.Count(f => !faint.Any(s => Near(f, s, 3)) && !known.Any(k => Near(f, k, 3)));

        foreach (var s in faint.Where(s => !found.Any(f => Near(f, s, 1.5))))
        {
            var nearest = found.Length > 0 ? found.Min(f => Math.Sqrt((f.X - s.Item1) * (f.X - s.Item1) + (f.Y - s.Item2) * (f.Y - s.Item2))) : double.NaN;
            var nearestKnown = known.Min(k => Math.Sqrt((k.X - s.Item1) * (k.X - s.Item1) + (k.Y - s.Item2) * (k.Y - s.Item2)));
            output.WriteLine($"  missed ({s.Item1}, {s.Item2}): nearest found {nearest:F1} px, nearest known {nearestKnown:F1} px");
        }
        output.WriteLine($"residual: grain {grain:F4} (unmasked {liftedGrain:F4}) against {FilteredNoise:F4}; faint found {faintFound} of {faint.Length}; " +
            $"{found.Length} sources, {stray} near nothing placed");
        grain.ShouldBe((float)FilteredNoise, FilteredNoise * 0.08, "the known sources' bumps are masked out of the grain");
        liftedGrain.ShouldBeGreaterThan(grain, "unmasked, the bumps lift it");
        faintFound.ShouldBeGreaterThanOrEqualTo((int)(0.95 * faint.Length), "the faint stars at 8.5 sigma of the grain are found");
        stray.ShouldBe(0, "and no noise peak with them");
    }

    [Fact]
    public void AnAbsentBorderIsNotReadAsAStepInTheSky()
    {
        var plane = WhiteNoise(new Random(3), Size * Size);
        var absent = new BitMatrix(Size, Size);
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < 40; x++)
            {
                absent[y, x] = true;
                plane[y * Size + x] = 0f;
            }
        }

        var (found, _) = PointSourceFinder.FindAgainstGrain(plane, Size, Size, absent, Fwhm, 6f, [], 33);

        found.Length.ShouldBe(0, "the sky beside an absent border is weighted from present pixels only");
    }

    [Fact]
    public void TheBuilderTakesAGrainPassSourceOnlyOnSmoothSkyAndOutsideEverySubtractedStarsReach()
    {
        const int w = 40;
        var spread = new float[w * w];
        var noise = new float[w * w];
        Array.Fill(spread, 1f);
        Array.Fill(noise, 1f);
        // Texture 1.5 at (30, 30): a nebula's, over the smooth class's edge of 1.2.
        spread[30 * w + 30] = 1.5f;
        var texture = new TextureField(spread, noise, w);
        // A bright star at (10, 30) whose light reaches 6 px.
        var reached = ClassicalStarRemover.Footprints([(10.0, 30.0, 6)], w, w);
        PointSource[] sources =
        [
            new(20, 20, 20, 20, 7f, 1f), // smooth sky, nothing reaches it: taken
            new(30, 30, 30, 30, 7f, 1f), // texture: left
            new(14, 30, 14, 30, 2000f, 1f), // inside the bright star's reach (its own core found again): left
            new(17, 30, 17, 30, 7f, 1f), // smooth sky just past its reach: taken
        ];

        var kept = ClassicalStarRemover.GrainPassTakes(sources, texture, reached);

        kept.Select(static s => (s.PeakX, s.PeakY)).ShouldBe([(20, 20), (17, 30)]);
    }

    [Fact]
    public void TheGrainPassKeepsAMarginFromTheFramesEdgeAndFromAbsentPixels()
    {
        const int w = 60;
        var absent = new BitMatrix(w, w);
        absent[30, 45] = true;
        var mask = new BitMatrix(w, w);

        ClassicalStarRemover.AddEdges(mask, absent, 5);

        mask[2, 30].ShouldBeTrue("near the top edge");
        mask[30, 57].ShouldBeTrue("near the right edge");
        mask[30, 41].ShouldBeTrue("within the margin of the absent pixel");
        mask[34, 49].ShouldBeTrue("its box, not a disc");
        mask[30, 30].ShouldBeFalse("the middle is clear");
        mask[30, 39].ShouldBeFalse("past the margin of the absent pixel");
    }

    [Fact]
    public void ASmoothFillDoesNotLowerTheNoiseTheSweepReadsAtIt()
    {
        const int w = 256;
        const float sigma = 0.01f;
        var rng = new Random(7);
        var plane = new float[w * w];
        for (var i = 0; i < plane.Length; i++)
        {
            plane[i] = 0.1f + sigma * (float)Gaussian(rng);
        }
        // A refill 18 px in radius drawn with a third of the grain, as the eta Carinae refills were.
        var filled = new BitMatrix(w, w);
        for (var y = 0; y < w; y++)
        {
            for (var x = 0; x < w; x++)
            {
                if ((x - 128) * (x - 128) + (y - 128) * (y - 128) <= 18 * 18)
                {
                    filled[y, x] = true;
                    plane[y * w + x] = 0.1f + sigma / 3f * (float)Gaussian(rng);
                }
            }
        }
        var block = PointSourceFinder.SkyBlockFor(2.5);

        var counted = ClassicalStarRemover.SweepNoise(plane, w, w, null, new BitMatrix(w, w), block)[128 * w + 128];
        var skipped = ClassicalStarRemover.SweepNoise(plane, w, w, null, filled, block)[128 * w + 128];
        TestContext.Current.TestOutputHelper?.WriteLine($"noise at the fill's centre: counting it {counted:G4}, skipping it {skipped:G4}, true {sigma}");

        counted.ShouldBeLessThan(0.75f * sigma, "the trap this guards: the fill counted lowers the noise read at it");
        skipped.ShouldBeInRange(0.9f * sigma, 1.1f * sigma);
    }

    private static double Gaussian(Random rng) => Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble());
}

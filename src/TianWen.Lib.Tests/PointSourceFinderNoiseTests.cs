using System;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="PointSourceFinder.FindMeasuringNoise"/> against fields whose truth is known (#2203, 2026-12-19): on noise alone
/// it reads the noise as <see cref="PointSourceFinder.Find"/> does and finds what it finds; in a field crowded with stars,
/// where the finder's noise is counted with the stars in, it reads a lower noise and finds the faint stars the finder missed,
/// without a flood of noise peaks. And the builder keeps a source under the threshold only on smooth sky.
/// </summary>
public sealed class PointSourceFinderNoiseTests(ITestOutputHelper output)
{
    private const int Size = 768;
    private const double Fwhm = 2.3548;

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

    private static int FoundNear(PointSource[] sources, (double X, double Y)[] stars, double within)
        => stars.Count(s => sources.Any(f => (f.X - s.X) * (f.X - s.X) + (f.Y - s.Y) * (f.Y - s.Y) <= within * within));

    [Fact]
    public void OnNoiseAloneTheNoiseMeasuredAwayFromTheSourcesIsTheFindersAndSoAreTheSources()
    {
        var plane = WhiteNoise(new Random(11), Size * Size);

        var (plain, _) = PointSourceFinder.Find(plane, Size, Size, null, Fwhm, 5f);
        var (measured, _, scale) = PointSourceFinder.FindMeasuringNoise(plane, Size, Size, null, Fwhm, 5f);

        output.WriteLine($"noise alone: scale {scale:F3}, found {plain.Length} plain, {measured.Length} measuring");
        scale.ShouldBeGreaterThan(0.95f, "on noise alone the finder's noise is the noise");
        scale.ShouldBeLessThanOrEqualTo(1f, "the noise is never read higher than the finder reads it");
        measured.Length.ShouldBeLessThanOrEqualTo(plain.Length + 2, "no flood of noise peaks where the finder was right");
    }

    [Fact]
    public void InACrowdedFieldTheNoiseMeasuredAwayFromTheStarsIsLowerAndTheFaintStarsTheFinderMissedAreFound()
    {
        var rng = new Random(5);
        var plane = WhiteNoise(rng, Size * Size);
        // A crowd that lifts the filtered plane's spread over its noise: 9,000 stars from a third of the noise to 40 times it.
        var crowd = new (double X, double Y)[9000];
        for (var i = 0; i < crowd.Length; i++)
        {
            crowd[i] = (8 + rng.NextDouble() * (Size - 16), 8 + rng.NextDouble() * (Size - 16));
            Star(plane, crowd[i].X, crowd[i].Y, Math.Exp(Math.Log(0.33) + rng.NextDouble() * (Math.Log(40) - Math.Log(0.33))));
        }
        // Faint stars on a grid, each 3.2 times the noise at its peak: about 5.6 sigma through the finder's filter on
        // white noise (half the peak over the filtered noise, 1 / (2 sqrt(pi)) of the pixel's).
        var faint = (from gy in Enumerable.Range(0, 14) from gx in Enumerable.Range(0, 14) select (X: 30.5 + gx * 51.0, Y: 30.5 + gy * 51.0)).ToArray();
        foreach (var (x, y) in faint)
        {
            Star(plane, x, y, 3.2);
        }

        var (plain, _) = PointSourceFinder.Find(plane, Size, Size, null, Fwhm, 5f);
        var (measured, _, scale) = PointSourceFinder.FindMeasuringNoise(plane, Size, Size, null, Fwhm, 5f);
        var plainFaint = FoundNear(plain, faint, 1.5);
        var measuredFaint = FoundNear(measured, faint, 1.5);
        // A source near no star at all, the crowd's or the grid's, is a noise peak taken for a star.
        var stars = crowd.Concat(faint).ToArray();
        var falseFound = measured.Count(f => !stars.Any(s => (f.X - s.X) * (f.X - s.X) + (f.Y - s.Y) * (f.Y - s.Y) <= 9.0));

        output.WriteLine($"crowded: scale {scale:F3}; faint found {plainFaint} plain, {measuredFaint} measuring of {faint.Length}; " +
            $"sources {plain.Length} plain, {measured.Length} measuring; measuring found {falseFound} near no star");
        scale.ShouldBeLessThan(0.9f, "the crowd lifts the finder's noise over what is measured away from the stars");
        // Measured 2026-12-19: scale 0.687, 13 of the 196 found by the finder and 49 by this, none near no star. The local rms
        // map is the crowd's too, so most stay hidden; what is asked is that the gain is clear, not that it is all of them.
        measuredFaint.ShouldBeGreaterThanOrEqualTo(2 * plainFaint, "the faint stars the crowd's noise hid are found");
        (measuredFaint - plainFaint).ShouldBeGreaterThanOrEqualTo(faint.Length / 8, "a clear share of them");
        falseFound.ShouldBeLessThanOrEqualTo(measured.Length / 100, "and not at the price of noise peaks");
    }

    [Fact]
    public void TheBuilderKeepsASourceUnderTheThresholdOnlyOnSmoothSky()
    {
        const int w = 40;
        var spread = new float[w * w];
        var noise = new float[w * w];
        Array.Fill(spread, 1f);
        Array.Fill(noise, 1f);
        // Texture 1.5 at (30, 30): a nebula's, over the smooth class's edge of 1.2.
        spread[30 * w + 30] = 1.5f;
        var texture = new TextureField(spread, noise, w);
        PointSource[] sources =
        [
            new(10, 10, 10, 10, 6f, 1f), // above the threshold: kept wherever it is
            new(20, 20, 20, 20, 4f, 1f), // under it on smooth sky: kept
            new(30, 30, 30, 30, 4f, 1f), // under it on texture: dropped
        ];

        var kept = ClassicalStarRemover.SmoothOrAboveThreshold(sources, texture, 5f);

        kept.Select(static s => (s.PeakX, s.PeakY)).ShouldBe([(10, 10), (20, 20)]);
    }
}

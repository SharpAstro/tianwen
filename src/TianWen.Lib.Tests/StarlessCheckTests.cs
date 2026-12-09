using Shouldly;
using System;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval.Scoring;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The scorecard's measures in our own code (#2693, <c>tianwen dataset starless-check</c>). The arithmetic is pinned to
/// values numpy 2.5.2 and scipy 1.18.0 printed themselves, as bit patterns, on inputs every language computes alike
/// (k / 3 times a power of two); the measures then on frames built here with known answers. Parity on the real masters
/// is the PR's table, not a test: the masters are not in the repo.
/// </summary>
[Collection("Imaging")]
public class StarlessCheckTests
{
    private static double[] Values(int n)
    {
        var values = new double[n];
        for (var i = 0; i < n; i++)
        {
            values[i] = ((((long)i * 7919) % 2003) - 1001) / 3.0 * Math.Pow(2.0, (i % 13) - 6);
        }
        return values;
    }

    [Theory]
    [InlineData(1, -4605816092350567765L)]
    [InlineData(5, 4637010336742200661L)]
    [InlineData(8, 4648272313654618795L)]
    [InlineData(9, 4651298169654258347L)]
    [InlineData(113, -4557812920783732725L)]
    [InlineData(128, -4563174889668389552L)]
    [InlineData(129, -4554950316491014142L)]
    [InlineData(317, -4561228736907356840L)]
    [InlineData(1000, -4549658367026528266L)]
    [InlineData(16384, 4667388769275827472L)]
    public void ASumIsNumpysPairwiseSumToTheBit(int n, long numpyBits)
    {
        BitConverter.DoubleToInt64Bits(NumpyParity.Sum(Values(n))).ShouldBe(numpyBits);
    }

    [Theory]
    [InlineData(5, 10, 4604114341553871264L)]
    [InlineData(5, 50, 4625478292286210048L)]
    [InlineData(5, 90, 4631325934927373927L)]
    [InlineData(113, 10, -4568260293582948491L)]
    [InlineData(113, 50, 4605587393931990357L)]
    [InlineData(113, 90, 4653565976524724626L)]
    [InlineData(1000, 10, -4566993656187750538L)]
    [InlineData(1000, 50, 4593671619917905920L)]
    [InlineData(1000, 90, 4656629362521258945L)]
    public void APercentileIsNumpysLinearOneToTheBit(int n, double q, long numpyBits)
    {
        BitConverter.DoubleToInt64Bits(NumpyParity.Percentile(Values(n), q)).ShouldBe(numpyBits);
    }

    [Fact]
    public void APercentileWithANaNIsNaN()
    {
        double[] values = [3.0, double.NaN, 1.0, 2.0];
        double.IsNaN(NumpyParity.Percentile(values, 50)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(4, 4623639908844568576L)]
    [InlineData(113, 4605587393931990357L)]
    [InlineData(1000, 4593671619917905920L)]
    public void AMedianIsNumpysToTheBit(int n, long numpyBits)
    {
        BitConverter.DoubleToInt64Bits(NumpyParity.Median(Values(n))).ShouldBe(numpyBits);
    }

    [Fact]
    public void AMedianWithANaNIsNaNAndTheNanMedianLeavesItOut()
    {
        double[] values = [3.0, double.NaN, 1.0, 2.0];
        double.IsNaN(NumpyParity.Median(values)).ShouldBeTrue();
        NumpyParity.NanMedian(values).ShouldBe(2.0);
    }

    [Theory]
    [InlineData(0, 0, 4656257165618460901L, 4650682030825843371L)]
    [InlineData(0, 22, 4651415690140140128L, 4628750438890471424L)]
    [InlineData(8, 11, 4660646426217205912L, 4638942178672203093L)]
    [InlineData(16, 3, 4654772214081170089L, 4651749290112537941L)]
    [InlineData(16, 22, 4661312674269990457L, 4616295171171024896L)]
    public void TheFiltersAreScipysUniformAndMedianFiltersMirroredAtTheBorder(int y, int x, long uniformBits, long medianBits)
    {
        const int width = 23, height = 17;
        var plane = Values(width * height);
        var uniform = NumpyParity.UniformFilter(plane, width, height, 3);
        var median = NumpyParity.MedianFilter(plane, width, height, 5, workers: 2);
        BitConverter.DoubleToInt64Bits(uniform[(y * width) + x]).ShouldBe(uniformBits);
        BitConverter.DoubleToInt64Bits(median[(y * width) + x]).ShouldBe(medianBits);
        // Every pixel, through numpy's sum of each whole output.
        BitConverter.DoubleToInt64Bits(NumpyParity.Sum(uniform)).ShouldBe(4667884712012808198L);
        BitConverter.DoubleToInt64Bits(NumpyParity.Sum(median)).ShouldBe(4659655924040859651L);
    }

    [Theory]
    [InlineData(12.25, 1, 5, false, " 12.2")]
    [InlineData(12.35, 1, 0, false, "12.3")]
    [InlineData(-0.001, 2, 0, true, "-0.00")]
    [InlineData(0.004, 2, 0, true, "+0.00")]
    [InlineData(double.NaN, 2, 0, true, "+nan")]
    [InlineData(double.NaN, 1, 5, false, "  nan")]
    [InlineData(0.5, 0, 0, false, "0")]
    [InlineData(2.5, 0, 0, false, "2")]
    public void FixedFormatsAsPythonDoes(double value, int decimals, int width, bool plus, string python)
    {
        PythonFormat.Fixed(value, decimals, width, plus).ShouldBe(python);
    }

    [Theory]
    [InlineData(0.0123456, "0.01235")]
    [InlineData(1.23456e-5, "1.235e-05")]
    [InlineData(123456.0, "1.235e+05")]
    [InlineData(0.25, "0.25")]
    [InlineData(1234.0, "1234")]
    public void GeneralFormatsAsPythonDoes(double value, string python)
    {
        PythonFormat.General(value, 4).ShouldBe(python);
    }

    // A frame of flat sky with one round star per 160 px, Gaussian, as a master; its plate is the sky alone.
    private static (Image Master, Image Plate) StarField(int size, float sky, float noise, float peak)
    {
        const int reach = 12;
        var master = new float[3][,];
        var plate = new float[3][,];
        var random = new Random(7);
        for (var c = 0; c < 3; c++)
        {
            master[c] = new float[size, size];
            plate[c] = new float[size, size];
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var n = (float)((random.NextDouble() - 0.5) * noise * 3.4641);
                    plate[c][y, x] = sky + n;
                    master[c][y, x] = sky + n;
                }
            }
            for (var cy = 80; cy < size - 60; cy += 160)
            {
                for (var cx = 80; cx < size - 60; cx += 160)
                {
                    for (var y = cy - reach; y <= cy + reach; y++)
                    {
                        for (var x = cx - reach; x <= cx + reach; x++)
                        {
                            var r2 = ((x - cx) * (x - cx)) + ((y - cy) * (y - cy));
                            master[c][y, x] += peak * MathF.Exp(-r2 / (2f * 1.6f * 1.6f));
                        }
                    }
                }
            }
        }
        return (new Image(master, BitDepth.Float32, 1f, 0f, 0f, default), new Image(plate, BitDepth.Float32, 1f, 0f, 0f, default));
    }

    [Fact]
    public void APlateThatTookEveryStarAndNoSkyReadsFlatOnDarkSkyAndLeftWhereTheStarsStay()
    {
        var (master, clean) = StarField(800, 0.1f, 0.002f, 0.5f);
        var input = StarCheckInput.Detect(master, "field.fits");
        input.Stars.Length.ShouldBeGreaterThanOrEqualTo(9);
        StarlessStarCheck.Header(input).ShouldStartWith($"field.fits: {input.Stars.Length} stars (compact, 5 sigma, green), frame sky 0.1");

        var taken = StarlessStarCheck.Lines(input, "m", clean, workers: 2);
        taken[0].ShouldBe(string.Empty);
        taken[1].ShouldBe("  m");
        var dark = Array.Find([.. taken], static l => l.StartsWith("    dark sky", StringComparison.Ordinal));
        dark.ShouldNotBeNull();
        dark.ShouldContain("flat 100.0 %, dug   0.0 %, left   0.0 %");

        // The input as its own plate leaves every star: none flat, all left.
        var kept = StarlessStarCheck.Lines(input, "m", master, workers: 2);
        Array.Find([.. kept], static l => l.StartsWith("    dark sky", StringComparison.Ordinal)).ShouldNotBeNull().ShouldContain("left 100.0 %");
    }

    // glow_ring.py's tests (test_glow_ring.py, retired with it), on its frames: three channels of noisy sky with a Moffat
    // (alpha 3, beta 2.5) at each (y, x, peak), clipped to [0, 1], so a peak over 1 is the master's maximum.
    private const int GlowSize = 500;
    private const float GlowSky = 0.02f;

    private static float[][,] GlowPlanes(params (int Y, int X, double Peak)[] stars)
    {
        var random = new Random(1);
        var planes = new float[3][,];
        for (var c = 0; c < 3; c++)
        {
            planes[c] = new float[GlowSize, GlowSize];
            for (var y = 0; y < GlowSize; y++)
            {
                for (var x = 0; x < GlowSize; x++)
                {
                    // Box-Muller: the sky's noise, 0.002 a pixel.
                    var gauss = Math.Sqrt(-2.0 * Math.Log(1.0 - random.NextDouble())) * Math.Cos(2.0 * Math.PI * random.NextDouble());
                    var v = GlowSky + (0.002 * gauss);
                    foreach (var (sy, sx, peak) in stars)
                    {
                        v += peak * Math.Pow(1 + ((((y - sy) * (y - sy)) + ((x - sx) * (x - sx))) / 9.0), -2.5);
                    }
                    planes[c][y, x] = (float)Math.Clamp(v, 0.0, 1.0);
                }
            }
        }
        return planes;
    }

    private static Image AsImage(float[][,] planes) => new(planes, BitDepth.Float32, 1f, 0f, 0f, default);

    // A plate of the master's flat sky with a step over the 10-30 px annulus round (y, x) and another over the 45-60 px ring.
    private static Image FlatPlate(int cy, int cx, float annulus, float ring, double from = GlowRing.Inner, double to = GlowRing.Outer)
    {
        var planes = new float[3][,];
        for (var c = 0; c < 3; c++)
        {
            planes[c] = new float[GlowSize, GlowSize];
            for (var y = 0; y < GlowSize; y++)
            {
                for (var x = 0; x < GlowSize; x++)
                {
                    var r = Math.Sqrt(((y - cy) * (y - cy)) + ((x - cx) * (x - cx)));
                    planes[c][y, x] = GlowSky + (r >= from && r < to ? annulus : 0f) + (r >= GlowRing.SkyInner && r < GlowRing.SkyOuter ? ring : 0f);
                }
            }
        }
        return AsImage(planes);
    }

    [Fact]
    public void AGlowStarIsClippedIsolatedAndClearOfTheEdge()
    {
        // Clipped and isolated: kept; unclipped (peak 0.7): not; two within 60 px: both not; near the edge: not.
        var master = AsImage(GlowPlanes((150, 150, 3.0), (150, 350, 0.7), (350, 150, 3.0), (350, 190, 3.0), (30, 300, 3.0), (350, 400, 3.0)));
        GlowRing.Parameters(master).Divisor.ShouldBe(1.0);
        GlowRing.Measure(master, master).Stars.Sort().ShouldBe([(150, 150), (350, 400)]);
    }

    [Fact]
    public void AZeroCanvasRingIsNotCoveredAndAnInteriorZeroIs()
    {
        var planes = GlowPlanes((250, 250, 3.0));
        for (var c = 0; c < 3; c++)
        {
            for (var y = 0; y < 20; y++)
            {
                for (var x = 0; x < GlowSize; x++)
                {
                    planes[c][y, x] = 0f;
                }
            }
            planes[c][100, 100] = 0f;
        }
        var stretching = GlowRing.Parameters(AsImage(planes));
        stretching.Covered[0][5, 5].ShouldBeFalse();
        stretching.Covered[0][100, 100].ShouldBeTrue();
        stretching.Mins[0].ShouldBe(0.0, "the interior zero is the covered minimum");
    }

    [Theory]
    [InlineData(0.005f)]
    [InlineData(0.02f)]
    public void AKnownHaloGivesItsKnownExcess(float delta)
    {
        var master = AsImage(GlowPlanes((250, 250, 3.0)));
        var s = GlowRing.Parameters(master);
        var measured = GlowRing.Measure(master, FlatPlate(250, 250, delta, 0f));
        measured.Stars.ShouldBe([(250, 250)]);
        var n = GlowRing.AnnulusPixels();
        for (var c = 0; c < 3; c++)
        {
            var want = n * (s.Apply(c, GlowSky + delta) - s.Apply(c, GlowSky)) / s.Sigma[c];
            measured.PlateExcess[0][c].ShouldBe(want, Math.Abs(want) * 1e-6);
            measured.PlateExcess[0][c].ShouldBeGreaterThan(100);
        }
    }

    [Fact]
    public void TheSkyIsTheFortyFiveToSixtyPixelRingOnly()
    {
        var master = AsImage(GlowPlanes((250, 250, 3.0)));
        var s = GlowRing.Parameters(master);
        var n = GlowRing.AnnulusPixels();
        // A level step on the 45-60 px ring moves the excess down by the step...
        var onRing = GlowRing.Measure(master, FlatPlate(250, 250, 0f, 0.01f));
        for (var c = 0; c < 3; c++)
        {
            var want = n * (s.Apply(c, GlowSky) - s.Apply(c, GlowSky + 0.01f)) / s.Sigma[c];
            onRing.PlateExcess[0][c].ShouldBe(want, Math.Abs(want) * 1e-6);
            onRing.PlateExcess[0][c].ShouldBeLessThan(0);
        }
        // ...and the same at 32-44 px, between the annulus and the ring, does not move it.
        var between = GlowRing.Measure(master, FlatPlate(250, 250, 0.05f, 0f, from: 32, to: 44));
        for (var c = 0; c < 3; c++)
        {
            between.PlateExcess[0][c].ShouldBe(0.0, 1e-6);
        }
    }

    [Fact]
    public void APerfectlyCleanedPlateHasNoShareAndTheThresholdIsATenthOfTheInputsHalo()
    {
        var master = AsImage(GlowPlanes((150, 150, 3.0), (350, 350, 3.0), (150, 350, 3.0)));
        var own = GlowRing.Measure(master, master);
        var (thresholds, lines) = GlowRing.DeriveThreshold(own);
        lines[0].ShouldStartWith("3 stars; input halo median ");
        lines[1].ShouldStartWith("glow threshold ");
        for (var c = 0; c < 3; c++)
        {
            thresholds[c].ShouldBeGreaterThan(0);
            // A plate that keeps the whole halo is all above it.
            GlowRing.Channel(own, c, thresholds[c]).AbovePercent.ShouldBe(100);
        }
        // A flat, noise-free sky plate: the excess is exactly zero, so no star is above a positive threshold.
        var clean = GlowRing.Measure(master, FlatPlate(250, 250, 0f, 0f));
        clean.Stars.Length.ShouldBe(3);
        foreach (var row in clean.PlateExcess)
        {
            foreach (var v in row)
            {
                v.ShouldBe(0.0, 1e-9);
            }
        }
        // The ring's mean of one repeated value is that value to within the pairwise sum's last bit, so the printed median
        // may carry a minus sign (-0.000), as the Python's did; the share is what the row reads.
        GlowRing.Lines(clean, thresholds)[1].ShouldStartWith("glow G n 3 median ");
        GlowRing.Lines(clean, thresholds)[1].ShouldContain(" above 0.0 % (threshold ");
    }
}

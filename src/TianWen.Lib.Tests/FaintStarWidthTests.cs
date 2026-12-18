using System;
using System.Collections.Immutable;
using System.Linq;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// #2824: a night's field profile drawn alone against its own faint stars, both read with one fitter, the stars on the master
/// minus its plate (<see cref="FaintStarWidth"/>).
/// </summary>
public class FaintStarWidthTests
{
    private const int Size = 640;
    private const int Pitch = 20;
    private const double Beta = 3.0;

    [Theory]
    [InlineData(2.0, 1.0)]
    [InlineData(3.0, 1.5)]
    public void TheDrawnWidthIsReadAgainstTheFaintStarsAlone(double fieldFwhm, double expectedRatio)
    {
        // The bright stars are twice as wide as the faint ones: only the faint ones may be read.
        var (master, plate, catalogue) = Night(faintFwhm: 2.0, brightFwhm: 4.0, stars: int.MaxValue);

        var reading = FaintStarWidth.Measure(catalogue, master, plate, Field(fieldFwhm)).ShouldNotBeNull();

        reading.FaintFwhm[0].ShouldBe(2.0, tolerance: 0.15);
        reading.DrawnFwhm[0].ShouldBe(fieldFwhm, tolerance: 0.15);
        reading.Ratio(0).ShouldBe(expectedRatio, tolerance: 0.08);
        reading.Swelling.ShouldBe(reading.Ratio(0));
        reading.FaintFits[0].ShouldBeGreaterThanOrEqualTo(FaintStarWidth.MinFits);
    }

    [Fact]
    public void ANightWithTooFewFaintStarsIsNotMeasured()
    {
        var (master, plate, catalogue) = Night(faintFwhm: 2.0, brightFwhm: 2.0, stars: 2 * (FaintStarWidth.MinFits - 1));

        FaintStarWidth.Measure(catalogue, master, plate, Field(2.0)).ShouldBeNull();
    }

    [Fact]
    public void ASaturatedFaintStarIsLeftOut()
    {
        var (master, plate, catalogue) = Night(faintFwhm: 2.0, brightFwhm: 2.0, stars: int.MaxValue);
        var saturated = catalogue.Select(static s => s.Significance < FaintStarWidth.FaintMax ? s with { Saturated = true } : s);

        FaintStarWidth.Measure([.. saturated], master, plate, Field(2.0)).ShouldBeNull();
    }

    /// <summary>A one-channel field profile: a Moffat of <paramref name="fwhm"/> and beta 3 with no halo table.</summary>
    private static StarlessFieldProfile Field(double fwhm)
    {
        var alpha = fwhm / (2 * Math.Sqrt(Math.Pow(2, 1.0 / Beta) - 1));
        var channel = new FieldChannelProfile(alpha, Beta, alpha, ImmutableArray<float>.Empty);
        return new StarlessFieldProfile([channel], channel);
    }

    /// <summary>A grid of pixel-integrated Moffat stars (beta 3) on a zero sky with a little noise, every other one faint (significance 10) at
    /// <paramref name="faintFwhm"/> and the rest bright (200) at <paramref name="brightFwhm"/>; the plate is the sky alone.</summary>
    private static (Image Master, Image Plate, ImmutableArray<FittedStar> Catalogue) Night(double faintFwhm, double brightFwhm, int stars)
    {
        var data = new float[Size, Size];
        var rng = new Random(5);
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                data[y, x] = (float)((rng.NextDouble() - 0.5) * 0.002);
            }
        }
        var catalogue = ImmutableArray.CreateBuilder<FittedStar>();
        var k = 0;
        for (var gy = 30; gy < Size - 30 && catalogue.Count < stars; gy += Pitch)
        {
            for (var gx = 30; gx < Size - 30 && catalogue.Count < stars; gx += Pitch, k++)
            {
                var faint = k % 2 == 0;
                var fwhm = faint ? faintFwhm : brightFwhm;
                var amp = faint ? 0.02 : 0.4;
                var alpha = fwhm / (2 * Math.Sqrt(Math.Pow(2, 1.0 / Beta) - 1));
                var cx = gx + (rng.NextDouble() - 0.5);
                var cy = gy + (rng.NextDouble() - 0.5);
                for (var dy = -9; dy <= 9; dy++)
                {
                    for (var dx = -9; dx <= 9; dx++)
                    {
                        var x = (int)Math.Round(cx) + dx;
                        var y = (int)Math.Round(cy) + dy;
                        // The light over the whole pixel (5 x 5 samples), as a sensor collects it and the fitter models it.
                        var sum = 0.0;
                        for (var sy = 0; sy < 5; sy++)
                        {
                            for (var sx = 0; sx < 5; sx++)
                            {
                                var px = x - 0.4 + (0.2 * sx) - cx;
                                var py = y - 0.4 + (0.2 * sy) - cy;
                                sum += Math.Pow(1 + (((px * px) + (py * py)) / (alpha * alpha)), -Beta);
                            }
                        }
                        data[y, x] += (float)(amp * sum / 25.0);
                    }
                }
                catalogue.Add(new FittedStar((float)cx, (float)cy, faint ? 10f : 200f, (float)amp, 1f, 0f, 0.001f,
                    StarFitOutcome.Subtracted, Saturated: false, Inpainted: false, CoreResidual: float.NaN, CoreBias: float.NaN,
                    SecondPass: false, HoleDepth: float.NaN));
            }
        }
        var meta = new ImageMeta("synth", DateTime.UtcNow, TimeSpan.FromSeconds(60), FrameType.Light, "", 3.76f, 3.76f, 100,
            FocuserPositions.None, Filter.Luminance, 1, 1, float.NaN, SensorType.Monochrome, 0, 0, RowOrder.TopDown, float.NaN, float.NaN);
        var master = new Image([data], BitDepth.Float32, 1f, 0f, 0, meta);
        var plate = new Image([new float[Size, Size]], BitDepth.Float32, 1f, 0f, 0, meta);
        return (master, plate, catalogue.ToImmutable());
    }
}

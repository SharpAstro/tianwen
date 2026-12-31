using System;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Dataset;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="GreenBalance"/>: a camera whose two greens stand at two levels has them brought to one as the light is calibrated, so that the
/// demosaic does not carry the step into green row by row (#2922).
/// </summary>
public class GreenBalanceTests(ITestOutputHelper output)
{
    private const int Width = 420;
    private const int Height = 320;
    private const float Sky = 20000f;
    private const float Noise = 100f;

    /// <summary>What the ASI462MC's greens stood apart on the night of 2024-08-18, in noises, and the most that another camera's did.</summary>
    private const float Seen = 0.22f, Others = 0.04f;

    /// <summary>A light with the greens of blue's rows <paramref name="apart"/> noises over those of red's, for each of the four Bayer patterns.</summary>
    private static Image Light(float apart, int offsetX = 0, int offsetY = 0, int seed = 1, float slope = 0f, int stars = 0, int width = Width, int height = Height, float noise = Noise)
    {
        var rnd = new Random(seed);
        var pattern = SensorType.RGGB.GetBayerPatternMatrix(offsetX, offsetY);
        var plane = new float[height, width];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var colour = pattern[y & 1, x & 1];
                var redRow = pattern[y & 1, 0] == 0 || pattern[y & 1, 1] == 0;
                var level = colour switch { 0 => 0.6f * Sky, 2 => 0.8f * Sky, _ => Sky + (redRow ? 0f : apart * Noise) };
                var deviate = Math.Sqrt(-2d * Math.Log(1d - rnd.NextDouble())) * Math.Cos(2d * Math.PI * rnd.NextDouble());
                plane[y, x] = level + (slope * (x + y)) + (float)(noise * deviate);
            }
        }
        for (var s = 0; s < stars; s++)
        {
            var (sx, sy, height2) = (rnd.NextDouble() * width, rnd.NextDouble() * height, 200f * Noise * (float)rnd.NextDouble());
            for (var y = Math.Max(0, (int)sy - 8); y < Math.Min(height, sy + 9); y++)
            {
                for (var x = Math.Max(0, (int)sx - 8); x < Math.Min(width, sx + 9); x++)
                {
                    plane[y, x] += height2 * (float)Math.Exp(-(((x - sx) * (x - sx)) + ((y - sy) * (y - sy))) / 4.5);
                }
            }
        }
        var meta = new ImageMeta { Instrument = "synth-cfa", SensorType = SensorType.RGGB, BayerOffsetX = offsetX, BayerOffsetY = offsetY };
        return new Image([plane], BitDepth.Float32, 65535f, 0f, 0f, meta);
    }

    /// <summary>The mean of every green photosite in blue's rows less that of every one in red's, over a frame without stars.</summary>
    private static double GreensApart(Image light)
    {
        var pattern = SensorType.RGGB.GetBayerPatternMatrix(light.ImageMeta.BayerOffsetX, light.ImageMeta.BayerOffsetY);
        var plane = light.GetChannelArray(0);
        var (sum, count) = (new double[2], new int[2]);
        for (var y = 0; y < light.Height; y++)
        {
            for (var x = 0; x < light.Width; x++)
            {
                if (pattern[y & 1, x & 1] == 1 && !float.IsNaN(plane[y, x]))
                {
                    var blueRow = pattern[y & 1, 0] == 2 || pattern[y & 1, 1] == 2 ? 1 : 0;
                    sum[blueRow] += plane[y, x];
                    count[blueRow]++;
                }
            }
        }
        return (sum[1] / count[1]) - (sum[0] / count[0]);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    public void TwoGreensAreBroughtToOneLevelInEveryBayerPattern(int offsetX, int offsetY)
    {
        var light = Light(Seen, offsetX, offsetY);
        var plane = light.GetChannelArray(0);
        var pattern = SensorType.RGGB.GetBayerPatternMatrix(offsetX, offsetY);

        var levelled = new Calibrator().Apply(light, out var apart);

        var after = levelled.GetChannelArray(0);
        output.WriteLine($"apart {apart:0.000} of the noise; the greens stood {GreensApart(light):+0.0;-0.0} apart, now {GreensApart(levelled):+0.0;-0.0}");
        apart.ShouldBe(Seen, 0.03f);
        // The mean over 33,600 photosites of each green is good to 0.8.
        Math.Abs(GreensApart(levelled)).ShouldBeLessThan(3d);
        var (greens, was) = (0d, 0d);
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                if (pattern[y & 1, x & 1] == 1)
                {
                    greens += after[y, x];
                    was += plane[y, x];
                }
                else
                {
                    after[y, x].ShouldBe(plane[y, x], "red and blue are not touched");
                }
            }
        }
        (greens / was).ShouldBe(1d, 1e-6, "green keeps its level as a whole");
    }

    /// <summary>
    /// A calibration works on in the picture that its first step has made. What comes out is what each step gives in a picture of its own, and the light and the masters stay as they came.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WorkingOnInOnePictureGivesWhatAPictureForEachStepDoes(bool withDark)
    {
        var (light, flat) = (Light(Seen), Light(Others, seed: 3, noise: 10f).Multiply(1f / Sky));
        var dark = withDark ? Light(0f, seed: 2).Multiply(0.05f) : null;
        flat.GetChannelArray(0)[40, 41] = 0f;
        // Something that takes most of the light away lies on the sensor here.
        var place = new SensorPlace(200, 120, 14);
        for (var y = 110; y <= 130; y++)
        {
            for (var x = 190; x <= 210; x++)
            {
                light.GetChannelArray(0)[y, x] *= 0.3f;
            }
        }
        var (lightWas, flatWas, darkWas) = (light.GetChannelArray(0).Copy(), flat.GetChannelArray(0).Copy(), dark?.GetChannelArray(0).Copy());
        var calibrator = new Calibrator(Dark: dark, Flat: flat, Pedestal: 50f) { Covered = [place] };
        var divided = (dark is null ? light : light.Subtract(dark, addedPedestal: 50f)).Divide(flat, calibrator.FlatEpsilon);
        var (step, expectedApart) = GreenBalance.StepOf(divided);
        var stepByStep = GreenBalance.Level(divided, step);
        stepByStep = SensorDroplets.Without(stepByStep, [place]);

        var calibrated = calibrator.Apply(light, out var apart);

        apart.ShouldBe(expectedApart);
        apart.ShouldBeGreaterThan(0f, "the greens are levelled, or this proves nothing of that step");
        float.IsNaN(calibrated[0, 120, 200]).ShouldBeTrue("the photosites under the place lose their data, or this proves nothing of that step");
        float.IsNaN(calibrated[0, 40, 41]).ShouldBeTrue("where the flat has no light there is no value");
        Different(calibrated.GetChannelArray(0), stepByStep.GetChannelArray(0)).ShouldBe(0);
        (calibrated.MaxValue, calibrated.MinValue, calibrated.Pedestal, calibrated.IsUnitReferred).ShouldBe((stepByStep.MaxValue, stepByStep.MinValue, stepByStep.Pedestal, stepByStep.IsUnitReferred));
        Different(light.GetChannelArray(0), lightWas).ShouldBe(0, "who gave the light may still read it");
        Different(flat.GetChannelArray(0), flatWas).ShouldBe(0);
        if (dark is not null && darkWas is not null)
        {
            Different(dark.GetChannelArray(0), darkWas).ShouldBe(0);
        }

        static int Different(float[,] one, float[,] other)
        {
            var count = 0;
            for (var y = 0; y < one.GetLength(0); y++)
            {
                for (var x = 0; x < one.GetLength(1); x++)
                {
                    count += one[y, x].Equals(other[y, x]) ? 0 : 1;
                }
            }
            return count;
        }
    }

    [Fact]
    public async Task ADemosaicedGreenHasNoRowPattern()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var raw = await Light(Seen).DebayerAsync(DebayerAlgorithm.VNG, cancellationToken: cancellationToken);
        var calibrated = await new Calibrator().Apply(Light(Seen)).DebayerAsync(DebayerAlgorithm.VNG, cancellationToken: cancellationToken);

        var (before, after) = (RowsApart(raw), RowsApart(calibrated));
        output.WriteLine($"neighbouring rows of green apart: {before:0.00} as the camera gives it, {after:0.00} calibrated, a pixel's noise being {Noise}");
        before.ShouldBeGreaterThan(0.05 * Noise);
        after.ShouldBeLessThan(0.1 * before);

        static double RowsApart(Image demosaiced)
        {
            var green = demosaiced.GetChannelArray(1);
            var sum = new double[2];
            for (var y = 4; y < Height - 4; y++)
            {
                for (var x = 4; x < Width - 4; x++)
                {
                    sum[y & 1] += green[y, x];
                }
            }
            return Math.Abs(sum[1] - sum[0]) / ((Height - 8) / 2 * (Width - 8));
        }
    }

    /// <summary>A session with no dark and no flat, or whose lights arrive calibrated, has no calibrator, and its greens are levelled all the same.</summary>
    [Fact]
    public async Task ADatasetSubWithoutACalibratorHasNoRowPatternEither()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var folders = new TempFolders();
        var folder = folders.Create("green-balance");
        var path = Path.Combine(folder.FullName, "light.fits");
        Light(Seen).WriteToFitsFile(path);
        var source = new FrameInfo(path, Width, Height, 1, BitDepth.Float32, Light(Seen).ImageMeta);
        var subs = new WarpedSubSource(null, DebayerAlgorithm.VNG, WarpInterpolation.Bilinear, Width, Height, knownBad: null);

        var sub = await subs.LoadAsync(new SessionRegistrar.RegisteredSub(source, null, Matrix3x2.Identity, default), cancellationToken);

        var green = sub.GetChannelArray(1);
        var sum = new double[2];
        for (var y = 6; y < Height - 6; y++)
        {
            for (var x = 6; x < Width - 6; x++)
            {
                sum[y & 1] += green[y, x];
            }
        }
        var apart = Math.Abs(sum[1] - sum[0]) / ((Height - 12) / 2 * (Width - 12));
        output.WriteLine($"neighbouring rows of green apart: {apart:0.00}, a pixel's noise being {Noise}");
        // Left as it came the rows stand some 0.1 of the noise apart or more.
        apart.ShouldBeLessThan(0.02 * Noise);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(Others)]
    [InlineData(-Others)]
    public void ACameraWhoseGreensStandTogetherIsLeftAsItIs(float apart)
    {
        var light = Light(apart, seed: 3);

        var calibrated = new Calibrator().Apply(light, out var levelled);

        calibrated.ShouldBeSameAs(light);
        levelled.ShouldBe(0f);
    }

    /// <summary>
    /// A sky that slopes 3 counts a pixel both ways puts the greens of one kind 3 counts off the other's beside them on one side and
    /// as much on the other. Stars, here on a sixth of the frame, put them thousands off, and read off one kind alone they were a step of 0.19 of the
    /// noise. Neither is one.
    /// </summary>
    [Fact]
    public void NeitherASlopingSkyNorStarsAreAStep()
    {
        var (step, noise, count) = GreenBalance.Read(Light(0f, slope: 3f, stars: 400));
        output.WriteLine($"step {step:0.00}, noise {noise:0.0} off {count} photosites");
        Math.Abs(step).ShouldBeLessThan(0.03f * noise);
        noise.ShouldBeInRange(0.9f * Noise, 1.4f * Noise, "stars add to it");

        var (seen, _, _) = GreenBalance.Read(Light(Seen, slope: 3f, stars: 400));
        Math.Abs(seen).ShouldBe(Seen * Noise, 0.03f * Noise);
    }

    [Fact]
    public void WhatIsAbsentStaysAbsent()
    {
        var light = Light(Seen, seed: 5);
        var plane = light.GetChannelArray(0);
        for (var x = 100; x < 140; x++)
        {
            for (var y = 0; y < Height; y++)
            {
                plane[y, x] = float.NaN;
            }
        }

        var levelled = new Calibrator().Apply(light, out var apart).GetChannelArray(0);

        apart.ShouldBe(Seen, 0.03f);
        for (var y = 0; y < Height; y++)
        {
            for (var x = 98; x < 142; x++)
            {
                float.IsNaN(levelled[y, x]).ShouldBe(x is >= 100 and < 140, $"at {x}, {y}");
            }
        }
    }

    /// <summary>On a frame of 64 x 48 the step is good to 0.05 of the noise only, so chance alone puts one in 17 of them past 0.1.</summary>
    [Fact]
    public void ASmallFrameIsNotLevelledByChance()
    {
        for (var seed = 0; seed < 400; seed++)
        {
            var light = Light(0f, seed: seed, width: 64, height: 48);
            new Calibrator().Apply(light, out var apart).ShouldBeSameAs(light, $"seed {seed}, {apart:0.000} apart");
        }
    }

    [Fact]
    public void AFrameWithoutNoiseAndOneWithoutAMosaicAreLeftAsTheyAre()
    {
        var still = Light(Seen, noise: 0f);
        new Calibrator().Apply(still).ShouldBeSameAs(still);

        var mono = new Image([Light(Seen).GetChannelArray(0)], BitDepth.Float32, 65535f, 0f, 0f, new ImageMeta { SensorType = SensorType.Monochrome });
        new Calibrator().Apply(mono).ShouldBeSameAs(mono);
    }
}

using System;
using System.Numerics;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>#2444: the clamped Lanczos-3 digs below the sky beside a star under 2 px wide; on the square root, held, it does not, and the peak
/// is nearer the truth.</summary>
[Collection("Imaging")]
public sealed class WarpRootedTests
{
    private const int Size = 161, Centre = Size / 2;
    // A sky as bright as a real OSC frame's, where the clamp never acts, with a little noise for the root's scale.
    private const float Sky = 8400f, Peak = 30000f, Noise = 40f;

    [Theory]
    [InlineData(0.5f, 0.5f)]
    [InlineData(0.5f, 0f)]
    [InlineData(0.3f, 0.4f)]
    public async Task ASharpStarHasNoDarkEdgeAndItsPeakIsNearerTheTruth(float dx, float dy)
    {
        var plane = NoisySky(Size);
        var sigma = 1.5 / (2.0 * Math.Sqrt(2.0 * Math.Log(2.0)));
        for (var y = Centre - 10; y <= Centre + 10; y++)
        {
            for (var x = Centre - 10; x <= Centre + 10; x++)
            {
                var (u, v) = (x - Centre, y - Centre);
                plane[y, x] += (float)(Peak * Math.Exp(-((u * u) + (v * v)) / (2.0 * sigma * sigma)));
            }
        }

        var clamped = Extremes(await Shifted(plane, dx, dy, WarpInterpolation.Lanczos3Clamped));
        var rooted = Extremes(await Shifted(plane, dx, dy, WarpInterpolation.Lanczos3Rooted));
        clamped.Lowest.ShouldBeLessThan(Sky - (0.008f * Peak), "the clamp digs here, or the fixture shows nothing");
        rooted.Lowest.ShouldBeGreaterThan(Sky - (5f * Noise), "no pixel under the sky's own noise");
        // The star stood on a pixel's middle, so shifted its brightest pixel lies this far from it: the kernel overshoots there.
        var truth = Sky + (Peak * Math.Exp(-((dx * dx) + (dy * dy)) / (2.0 * sigma * sigma)));
        Math.Abs(rooted.Highest - truth).ShouldBeLessThan(0.01 * Peak);
        Math.Abs(rooted.Highest - truth).ShouldBeLessThan(Math.Abs(clamped.Highest - truth));
    }

    /// <summary>An empty sky keeps its level to a hundredth of its noise and its noise to 3 percent.</summary>
    [Fact]
    public async Task AnEmptySkyKeepsItsLevelAndItsNoise()
    {
        var plane = NoisySky(400);
        var clamped = Moments(await Shifted(plane, 0.4f, 0.6f, WarpInterpolation.Lanczos3Clamped));
        var rooted = Moments(await Shifted(plane, 0.4f, 0.6f, WarpInterpolation.Lanczos3Rooted));
        Math.Abs(rooted.Mean - clamped.Mean).ShouldBeLessThan(0.015 * Noise);
        rooted.Deviation.ShouldBe(clamped.Deviation, 0.03 * clamped.Deviation);
    }

    /// <summary>A whole-pixel shift is the pixel itself, to the bit, and a hole in the frame stays where the kernel alone leaves one.</summary>
    [Fact]
    public async Task AWholePixelShiftIsExactAndAHoleDoesNotSpread()
    {
        var plane = NoisySky(200);
        plane[100, 100] = float.NaN;
        var whole = await Shifted(plane, 3f, -2f, WarpInterpolation.Lanczos3Rooted);
        for (var y = 10; y < 180; y++)
        {
            for (var x = 10; x < 190; x++)
            {
                whole[y, x].ShouldBe(plane[y + 2, x - 3]);
            }
        }

        var between = await Shifted(plane, 0.4f, 0.6f, WarpInterpolation.Lanczos3Rooted);
        for (var y = 95; y < 106; y++)
        {
            for (var x = 95; x < 106; x++)
            {
                between[y, x].ShouldBeInRange(Sky - (8f * Noise), Sky + (8f * Noise));
            }
        }
    }

    /// <summary>The root and its inverse undo each other above and below the sky.</summary>
    [Theory]
    [InlineData(0f)]
    [InlineData(3f)]
    [InlineData(-250f)]
    [InlineData(56000f)]
    public void TheRootComesBack(float x)
        => RootedPlane.Unroot(RootedPlane.Root(x, 600f), 600f).ShouldBe(x, Math.Abs(x) * 1e-5f);

    /// <summary>A frame with no noise to set the scale by is shifted by the plain kernel.</summary>
    [Fact]
    public async Task AFlatFrameTakesThePlainKernel()
    {
        var plane = new float[70, 70];
        plane[35, 35] = 100f;
        var plain = await Shifted(plane, 0.5f, 0f, WarpInterpolation.Lanczos3);
        (await Shifted(plane, 0.5f, 0f, WarpInterpolation.Lanczos3Rooted)).ShouldBe(plain);
    }

    /// <summary>A strip would set its own sky and scale, and leave a seam.</summary>
    [Fact]
    public async Task AStripIsRefused()
        => await Should.ThrowAsync<ArgumentOutOfRangeException>(async () => await Mono(NoisySky(80)).WarpRegionAsync(
            Matrix3x2.CreateTranslation(0.5f, 0f), new PixelRect(0, 0, 80, 20), 80, 80, WarpInterpolation.Lanczos3Rooted, TestContext.Current.CancellationToken));

    [Fact]
    public void ThePlanetaryFoldRefusesIt()
    {
        var image = Mono(new float[8, 8]);
        Should.Throw<ArgumentOutOfRangeException>(() => image.AccumulateTranslatedInto([new float[8, 8]], new float[8, 8], 0.5f, 0.5f, 1f, WarpInterpolation.Lanczos3Rooted));
    }

    private static float[,] NoisySky(int size)
    {
        var random = new Random(2444);
        var plane = new float[size, size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                plane[y, x] = (float)(Sky + (Noise * Math.Sqrt(-2.0 * Math.Log(1.0 - random.NextDouble())) * Math.Cos(2.0 * Math.PI * random.NextDouble())));
            }
        }

        return plane;
    }

    private static async Task<float[,]> Shifted(float[,] plane, float dx, float dy, WarpInterpolation interpolation)
    {
        var (height, width) = (plane.GetLength(0), plane.GetLength(1));
        var warped = await Mono(plane).WarpToReferenceGridAsync(Matrix3x2.CreateTranslation(dx, dy), width, height, interpolation, TestContext.Current.CancellationToken);
        return warped.GetChannel(0).Data;
    }

    private static Image Mono(float[,] plane)
        => new([plane], BitDepth.Float32, ushort.MaxValue, 0f, 0f, new ImageMeta { SensorType = SensorType.Monochrome });

    private static (float Lowest, float Highest) Extremes(float[,] plane)
    {
        var (lowest, highest) = (float.MaxValue, float.MinValue);
        for (var y = 4; y < plane.GetLength(0) - 4; y++)
        {
            for (var x = 4; x < plane.GetLength(1) - 4; x++)
            {
                (lowest, highest) = (Math.Min(lowest, plane[y, x]), Math.Max(highest, plane[y, x]));
            }
        }

        return (lowest, highest);
    }

    private static (double Mean, double Deviation) Moments(float[,] plane)
    {
        var (sum, squares, n) = (0.0, 0.0, 0);
        for (var y = 4; y < plane.GetLength(0) - 4; y++)
        {
            for (var x = 4; x < plane.GetLength(1) - 4; x++, n++)
            {
                sum += plane[y, x];
                squares += (double)plane[y, x] * plane[y, x];
            }
        }

        var mean = sum / n;
        return (mean, Math.Sqrt((squares / n) - (mean * mean)));
    }
}

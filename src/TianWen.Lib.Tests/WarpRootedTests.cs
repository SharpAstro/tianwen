using System;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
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

    /// <summary>Away from a star nothing changes: an empty sky and a nebula's slope are today's kernel to the bit.</summary>
    [Fact]
    public async Task SkyAndASmoothSlopeAreTodaysKernelToTheBit()
    {
        var plane = NoisySky(300);
        for (var y = 0; y < 300; y++)
        {
            for (var x = 0; x < 300; x++)
            {
                plane[y, x] += 20f * Math.Max(0, 60 - Math.Abs(x - 150));
            }
        }

        var clamped = await Shifted(plane, 0.4f, 0.6f, WarpInterpolation.Lanczos3Clamped);
        (await Shifted(plane, 0.4f, 0.6f, WarpInterpolation.Lanczos3Rooted)).ShouldBe(clamped);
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

    /// <summary>A frame with no noise to set the scale by is shifted by the clamped kernel, today's.</summary>
    [Fact]
    public async Task AFlatFrameTakesTheClampedKernel()
    {
        var plane = new float[70, 70];
        plane[35, 35] = 100f;
        var clamped = await Shifted(plane, 0.5f, 0f, WarpInterpolation.Lanczos3Clamped);
        (await Shifted(plane, 0.5f, 0f, WarpInterpolation.Lanczos3Rooted)).ShouldBe(clamped);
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

    /// <summary>Every fold of the planetary stacker refuses it, the mesh folds as the translation does, never a quiet other kernel.</summary>
    [Fact]
    public void TheMeshFoldsRefuseIt()
    {
        var image = Mono(new float[8, 8]);
        var mesh = TianWen.Lib.Imaging.Planetary.DisplacementMesh.Build(8, 8, 0.5f, 0.5f, [], nodeSpacing: 4, influence: 4);
        Should.Throw<ArgumentOutOfRangeException>(() => image.AccumulateByMeshInto([new float[8, 8]], new float[8, 8], mesh, 1f, WarpInterpolation.Lanczos3Rooted));
    }

    /// <summary>The selector never picks the strip strategy for a kernel it refuses, so the default run does not fail after the frames are read.</summary>
    [Fact]
    public void TheSelectorSkipsTheTilePipelinedStrategyForIt()
    {
        var probe = IntegrationProbe.Snapshot(40, 1000, 1000, 3, 1100, 1100, Path.GetTempPath(), SensorType.RGGB, DiskKind.Ssd, interpolation: WarpInterpolation.Lanczos3Rooted).ToNominalHost();
        new TilePipelinedStrategy().Evaluate(probe, new ResourceBudget()).CanRun.ShouldBeFalse();
        IntegrationStrategySelector.Pick(probe).Chosen.Kind.ShouldNotBe(IntegrationStrategyKind.TilePipelined);
        new TilePipelinedStrategy().Evaluate(probe with { Interpolation = WarpInterpolation.Lanczos3Clamped }, new ResourceBudget()).CanRun.ShouldBeTrue();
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
}

using System;
using System.Linq;
using Shouldly;
using TianWen.AI.Imaging.Onnx;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Degradation;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// #1708: the denoiser's output is held within <see cref="N2nLinearRunner.MaxMoveInSigmas"/> times each pixel's own noise,
/// so a stretched-domain overshoot at the top of the range can no longer come back as the ceiling.
/// </summary>
public class N2nNoiseBoundTests
{
    // One sub's noise 0.001 at a background of 0.01: the noise at level L is 0.001 * sqrt(L / 0.01), floored at a quarter of
    // the background's variance.
    private static readonly LinearDegradation.NoiseCalibration Calibration = new(0.0, 0.01, 0.001, 1);

    private static float Limit(float level) => (float)(N2nLinearRunner.MaxMoveInSigmas * Calibration.SigmaAt(level, N2nLinearRunner.MasterPlaneDepth));

    [Fact]
    public void AMoveWithinTheBoundIsLeftAlone()
    {
        float[] source = [0.01f, 0.2f];
        float[] denoised = [0.0105f, 0.19f];

        N2nLinearRunner.BoundToNoise(source, denoised, Calibration).ShouldBe(0);

        denoised.ShouldBe([0.0105f, 0.19f]);
    }

    [Fact]
    public void APixelThrownToTheCeilingIsHeldAtTheBound()
    {
        // The shape #1708 measured: a core's remains at 0.132 that came back as 1.0.
        float[] source = [0.132f];
        float[] denoised = [1.0f];

        N2nLinearRunner.BoundToNoise(source, denoised, Calibration).ShouldBe(1);

        denoised[0].ShouldBe(0.132f + Limit(0.132f), 1e-6f);
        denoised[0].ShouldBeLessThan(0.3f);
    }

    [Fact]
    public void APixelCutFarBelowItsNoiseIsHeldTooEitherWay()
    {
        float[] source = [0.5f];
        float[] denoised = [0.1f];

        N2nLinearRunner.BoundToNoise(source, denoised, Calibration).ShouldBe(1);

        denoised[0].ShouldBe(0.5f - Limit(0.5f), 1e-6f);
    }

    [Fact]
    public void ANonFiniteSourceOrOutputIsNotTouched()
    {
        float[] source = [float.NaN, 0.1f];
        float[] denoised = [0.9f, float.NaN];

        N2nLinearRunner.BoundToNoise(source, denoised, Calibration).ShouldBe(0);

        denoised[0].ShouldBe(0.9f);
        float.IsNaN(denoised[1]).ShouldBeTrue();
    }

    [Fact]
    public void AZeroNoiseCalibrationLeavesTheOutputAlone()
    {
        // A flat or noise-free frame calibrates to zero sigma: no noise to measure a move by, so nothing is held.
        var flat = new LinearDegradation.NoiseCalibration(0.0, 0.01, 0.0, 1);
        float[] source = [0.1f, 0.2f];
        float[] denoised = [0.3f, 0.1f];

        N2nLinearRunner.BoundToNoise(source, denoised, flat).ShouldBe(0);

        denoised.ShouldBe([0.3f, 0.1f]);
    }

    [Fact]
    public void ANoiseScaleLoosensTheBoundByItsFactorAndNoMore()
    {
        // #2652: a pixel two frames of 57 reached carries sqrt(57 / 2) times the noise the frame's calibration states.
        var scale = MathF.Sqrt(57f / 2f);
        float[] source = [0.05f, 0.05f, 0.05f];
        float[] denoised = [0.05f + 3f * Limit(0.05f), 0.05f + 3f * Limit(0.05f), 0.05f + 3f * Limit(0.05f)];
        float[] scales = [scale, 1f, float.NaN];

        N2nLinearRunner.BoundToNoise(source, denoised, Calibration, noiseScale: scales).ShouldBe(2);

        denoised[0].ShouldBe(0.05f + 3f * Limit(0.05f), 1e-6f, "three times the plain bound is inside 5.3 times it");
        denoised[1].ShouldBe(0.05f + Limit(0.05f), 1e-6f, "a scale of 1 is the plain bound");
        denoised[2].ShouldBe(0.05f + Limit(0.05f), 1e-6f, "a scale that is not a number counts as 1");
    }

    [Fact]
    public void ANoiseScaleOfAnotherLengthIsRefused()
    {
        float[] source = [0.05f, 0.05f];
        float[] denoised = [0.05f, 0.05f];
        float[] scales = [1f];

        Should.Throw<ArgumentException>(() => N2nLinearRunner.BoundToNoise(source, denoised, Calibration, noiseScale: scales));
    }

    [Fact]
    public void AThinCornerOfTheCoverageGetsTheSquareRootOfTheDepthItLacks()
    {
        // The Horsehead's shape: 57 frames over most of the frame, a corner two reached, and the canvas ring none.
        const int size = 16;
        var coverage = Coverage(size, 1, (c, x, y) => x < 2 ? 0f : x >= 12 && y >= 12 ? 2f : 57f);

        var scales = N2nLinearRunner.CoverageNoiseScales(coverage, channels: 3, size, size);

        scales.Length.ShouldBe(3);
        scales[1].ShouldBeSameAs(scales[0], "one coverage channel serves every channel");
        scales[0][13 * size + 13].ShouldBe(MathF.Sqrt(57f / 2f), 1e-5f);
        scales[0][5 * size + 5].ShouldBe(1f);
        scales[0][5 * size + 0].ShouldBe(1f, "the ring has no coverage and keeps the frame's own noise");
    }

    [Fact]
    public void CoverageAboveTheReferenceNeverTightensTheBound()
    {
        // A drizzle weight's pixel-to-pixel spread: 0.9 to 1.1 of 60 everywhere. The reference is the upper quartile, so the
        // deeper pixels keep the frame's own noise and the shallower ones loosen by at most sqrt(1.1 / 0.9).
        const int size = 32;
        var coverage = Coverage(size, 1, (c, x, y) => 60f * (0.9f + 0.2f * (((x * 7) + (y * 13)) % 11) / 10f));

        var scales = N2nLinearRunner.CoverageNoiseScales(coverage, channels: 3, size, size)[0];

        scales.Min().ShouldBe(1f);
        scales.Max().ShouldBeLessThanOrEqualTo(MathF.Sqrt(1.1f / 0.9f) + 1e-5f);
    }

    [Fact]
    public void EachChannelOfAPerChannelCoverageScalesItsOwnChannel()
    {
        // A drizzle's red and blue integrate a quarter of the photosites and green half: per-channel weights.
        const int size = 8;
        var coverage = Coverage(size, 3, (c, x, y) => (c == 1 ? 40f : 20f) * (x == 0 && y == 0 ? 0.25f : 1f));

        var scales = N2nLinearRunner.CoverageNoiseScales(coverage, channels: 3, size, size);

        scales[0].ShouldNotBeSameAs(scales[1]);
        for (var c = 0; c < 3; c++)
        {
            scales[c][0].ShouldBe(2f, 1e-5f, $"channel {c} at a quarter of its own depth");
            scales[c][1].ShouldBe(1f);
        }
    }

    [Fact]
    public void ACoveragePlaneWithNothingCoveredKeepsTheFramesOwnNoise()
    {
        const int size = 8;
        var coverage = Coverage(size, 1, (c, x, y) => x == 3 ? float.NaN : 0f);

        N2nLinearRunner.CoverageNoiseScales(coverage, channels: 3, size, size)[0].ShouldAllBe(s => s == 1f);
    }

    [Theory]
    [InlineData(16, 15, 1)]
    [InlineData(15, 16, 1)]
    [InlineData(16, 16, 2)]
    public void ACoveragePlaneOffTheFramesGridIsRefused(int width, int height, int channels)
    {
        var coverage = new Image(
            Enumerable.Range(0, channels).Select(_ => new float[height, width]).ToArray(),
            BitDepth.Float32, 57f, 0f, 0f, default);

        Should.Throw<ArgumentException>(() => N2nLinearRunner.CoverageNoiseScales(coverage, channels: 3, 16, 16));
    }

    private static Image Coverage(int size, int channels, Func<int, int, int, float> value)
    {
        var data = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            data[c] = new float[size, size];
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    data[c][y, x] = value(c, x, y);
                }
            }
        }
        return new Image(data, BitDepth.Float32, 57f, 0f, 0f, default);
    }
}

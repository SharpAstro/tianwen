using System;
using Shouldly;
using TianWen.AI.Imaging.Onnx;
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
}

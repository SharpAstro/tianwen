using System;

namespace TianWen.Lib.Imaging;

/// <summary>
/// The result of an <see cref="ATrousWaveletTransform.Decompose"/>: <see cref="ScaleCount"/> detail layers
/// (finest first) plus a smooth <see cref="Residual"/>. Each layer is a flat row-major plane of
/// <see cref="Width"/> x <see cref="Height"/>. <see cref="Reconstruct"/> recomposes the plane, applying a
/// per-layer gain (and an optional per-layer soft-threshold denoise) -- the multi-scale sharpener.
/// </summary>
public sealed class WaveletDecomposition
{
    private readonly float[][] _detail;
    private readonly float[] _residual;

    internal WaveletDecomposition(float[][] detail, float[] residual, int width, int height)
    {
        _detail = detail;
        _residual = residual;
        Width = width;
        Height = height;
    }

    /// <summary>Number of detail layers.</summary>
    public int ScaleCount => _detail.Length;

    public int Width { get; }

    public int Height { get; }

    /// <summary>The detail (wavelet) plane at <paramref name="scale"/> (0 = finest).</summary>
    public ReadOnlySpan<float> Detail(int scale) => _detail[scale];

    /// <summary>The smoothest approximation left after every detail layer was peeled off.</summary>
    public ReadOnlySpan<float> Residual => _residual;

    /// <summary>
    /// Recomposes the plane as <c>residual + sum_j gain[j] * softThreshold(detail[j], threshold[j])</c>.
    /// Identity gains (all 1) with no thresholds return the original plane to float precision -- the
    /// exact-reconstruction property of the a-trous transform.
    /// </summary>
    /// <param name="gains">Per-layer gains, finest first. Must have length <see cref="ScaleCount"/>.</param>
    /// <param name="thresholds">
    /// Optional per-layer soft-threshold (same units as the pixel values); coefficients with magnitude below
    /// the threshold are zeroed and the rest shrunk toward zero, suppressing per-scale noise. Empty = none;
    /// otherwise must have length <see cref="ScaleCount"/>.
    /// </param>
    public float[] Reconstruct(ReadOnlySpan<float> gains, ReadOnlySpan<float> thresholds = default)
    {
        Validate(ScaleCount, gains, thresholds);
        float[] result = [.. _residual];
        for (var j = 0; j < _detail.Length; j++)
        {
            AddLayer(result, _detail[j], gains[j], thresholds.IsEmpty ? 0f : thresholds[j]);
        }

        return result;
    }

    internal static void Validate(int scaleCount, ReadOnlySpan<float> gains, ReadOnlySpan<float> thresholds)
    {
        if (gains.Length != scaleCount)
        {
            throw new ArgumentException($"Expected {scaleCount} gains, got {gains.Length}.", nameof(gains));
        }

        if (!thresholds.IsEmpty && thresholds.Length != scaleCount)
        {
            throw new ArgumentException($"Expected 0 or {scaleCount} thresholds, got {thresholds.Length}.", nameof(thresholds));
        }
    }

    // One layer put back into the plane being recomposed: the one place for kept layers, rented ones and the sharpener's own planes.
    internal static void AddLayer(Span<float> result, ReadOnlySpan<float> detail, float gain, float threshold)
    {
        if (threshold > 0f)
        {
            for (var i = 0; i < result.Length; i++)
            {
                result[i] += gain * SoftThreshold(detail[i], threshold);
            }
        }
        else if (gain != 0f)
        {
            for (var i = 0; i < result.Length; i++)
            {
                result[i] += gain * detail[i];
            }
        }
    }

    // Soft threshold: zero below t, shrink the remainder toward zero by t (continuous, no step artefacts).
    // Internal so ATrousWaveletTransform.DecomposeAndReconstructInto applies the very same function.
    internal static float SoftThreshold(float v, float t)
    {
        var a = MathF.Abs(v);
        return a <= t ? 0f : MathF.CopySign(a - t, v);
    }
}

/// <summary>
/// The layers of an <see cref="ATrousWaveletTransform.RentLayers"/>, one after another in a block of <see cref="ScratchMemory"/>, the residual
/// last: a <see cref="WaveletDecomposition"/> for a caller that is done with it when it returns. Nothing read off it may be kept past
/// <see cref="Dispose"/>.
/// </summary>
internal readonly struct RentedWaveletLayers(ScratchMemory<float> block, int cells, int scaleCount) : IDisposable
{
    /// <summary>As <see cref="WaveletDecomposition.Detail"/>.</summary>
    public ReadOnlySpan<float> Detail(int scale)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)scale, (uint)scaleCount);
        return block.AsSpan().Slice(scale * cells, cells);
    }

    /// <summary>As <see cref="WaveletDecomposition.Residual"/>.</summary>
    public ReadOnlySpan<float> Residual => block.AsSpan().Slice(scaleCount * cells, cells);

    /// <summary>As <see cref="WaveletDecomposition.Reconstruct"/>: a new plane, the caller's.</summary>
    public float[] Reconstruct(ReadOnlySpan<float> gains, ReadOnlySpan<float> thresholds = default)
    {
        WaveletDecomposition.Validate(scaleCount, gains, thresholds);
        float[] result = [.. Residual];
        for (var j = 0; j < scaleCount; j++)
        {
            WaveletDecomposition.AddLayer(result, Detail(j), gains[j], thresholds.IsEmpty ? 0f : thresholds[j]);
        }

        return result;
    }

    public void Dispose() => ((IDisposable)block).Dispose();
}

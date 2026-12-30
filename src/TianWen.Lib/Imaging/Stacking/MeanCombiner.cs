using System;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Plain mean of kept entries. The default combiner for kappa-sigma stacking:
/// reject outliers, average the rest. Mean is unbiased + optimal for Gaussian
/// noise, which is what we have after rejection has trimmed the non-Gaussian
/// tail.
/// </summary>
/// <remarks>
/// The keep mask is a weight. NaN is treated as rejected: the effective count is that of the values that are there, so a frame with
/// NaN borders (post-warp) doesn't inflate the divisor. After a clip that <see cref="ColumnLanes"/> knows, that takes the same mean of many columns at once.
/// </remarks>
public sealed class MeanCombiner : IPixelCombiner
{
    /// <inheritdoc/>
    public float Combine(ReadOnlySpan<float> column, ReadOnlySpan<float> keepMask)
    {
        if (column.Length != keepMask.Length)
        {
            throw new ArgumentException(
                $"column / keepMask length mismatch: {column.Length} vs {keepMask.Length}.",
                nameof(keepMask));
        }

        // In double and one after the other: in float the last digits went by how many values the processor adds at once.
        var (sum, weight) = (0.0, 0.0);
        for (var i = 0; i < column.Length; i++)
        {
            if (!float.IsNaN(column[i]))
            {
                sum += (double)column[i] * keepMask[i];
                weight += keepMask[i];
            }
        }
        return weight > 0.0 ? (float)(sum / weight) : 0f;
    }
}

using System;
using System.Globalization;
using System.Threading.Tasks;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval.Scoring;

/// <summary>
/// The arithmetic the scorecard's Python measures did, to the last bit (#2693), so a measure moved into our own code
/// prints the figures the guards' bars were set against. Each primitive was pinned against numpy 2.5.2 and scipy 1.18.0
/// on random inputs before it was written down here; <c>NumpyParityTests</c> holds values numpy itself printed.
/// </summary>
/// <remarks>
/// <para><b>A sum</b> is numpy's pairwise summation (<c>pairwise_sum</c> in <c>loops_utils.h.src</c>): under 8 values a
/// plain loop from zero, up to 128 eight running sums combined in pairs and then the rest, past that the two halves
/// (the first a multiple of 8) summed apart and added. A contiguous array, a masked selection (a copy) and a 128 x 128
/// cell of a plane all reduce that way, as one flat array (measured: a 2-D slice of other shapes does not, and none is
/// summed here). A mean is that sum over the count.</para>
/// <para><b>A median</b> is the middle value, or the two middle values added and halved, and NaN when any value is NaN
/// (numpy's <c>median</c>); <see cref="NanMedian"/> drops the NaN first. <b>A percentile</b> is numpy's default linear
/// one: the virtual index <c>(n - 1) q / 100</c>, and the interpolation taken from the upper value where the fraction is
/// a half or more (<c>_lerp</c>).</para>
/// </remarks>
internal static class NumpyParity
{
    private const int PairwiseBlock = 128;

    /// <summary>numpy's <c>sum</c> of a contiguous float64 array (pairwise).</summary>
    public static double Sum(ReadOnlySpan<double> values)
    {
        var n = values.Length;
        if (n < 8)
        {
            var res = 0.0;
            for (var i = 0; i < n; i++)
            {
                res += values[i];
            }
            return res;
        }
        if (n <= PairwiseBlock)
        {
            double r0 = values[0], r1 = values[1], r2 = values[2], r3 = values[3];
            double r4 = values[4], r5 = values[5], r6 = values[6], r7 = values[7];
            var i = 8;
            for (; i < n - (n % 8); i += 8)
            {
                r0 += values[i];
                r1 += values[i + 1];
                r2 += values[i + 2];
                r3 += values[i + 3];
                r4 += values[i + 4];
                r5 += values[i + 5];
                r6 += values[i + 6];
                r7 += values[i + 7];
            }
            var res = ((r0 + r1) + (r2 + r3)) + ((r4 + r5) + (r6 + r7));
            for (; i < n; i++)
            {
                res += values[i];
            }
            return res;
        }
        var half = n / 2;
        half -= half % 8;
        return Sum(values[..half]) + Sum(values[half..]);
    }

    /// <summary>numpy's <c>sum</c> of a contiguous float32 array: <see cref="Sum(ReadOnlySpan{double})"/>'s order, every running sum a float32.</summary>
    public static float Sum(ReadOnlySpan<float> values)
    {
        var n = values.Length;
        if (n < 8)
        {
            var res = 0f;
            for (var i = 0; i < n; i++)
            {
                res += values[i];
            }
            return res;
        }
        if (n <= PairwiseBlock)
        {
            float r0 = values[0], r1 = values[1], r2 = values[2], r3 = values[3];
            float r4 = values[4], r5 = values[5], r6 = values[6], r7 = values[7];
            var i = 8;
            for (; i < n - (n % 8); i += 8)
            {
                r0 += values[i];
                r1 += values[i + 1];
                r2 += values[i + 2];
                r3 += values[i + 3];
                r4 += values[i + 4];
                r5 += values[i + 5];
                r6 += values[i + 6];
                r7 += values[i + 7];
            }
            var res = ((r0 + r1) + (r2 + r3)) + ((r4 + r5) + (r6 + r7));
            for (; i < n; i++)
            {
                res += values[i];
            }
            return res;
        }
        var half = n / 2;
        half -= half % 8;
        return Sum(values[..half]) + Sum(values[half..]);
    }

    /// <summary>
    /// numpy's <c>median</c> of a float32 array, reordered: NaN when there are none or any is NaN, the middle value of an odd
    /// count, and of an even one the two middle values added and halved in float32 (numpy's mean of them keeps the dtype).
    /// </summary>
    public static float MedianInPlace(Span<float> values)
    {
        if (values.Length == 0)
        {
            return float.NaN;
        }
        foreach (var v in values)
        {
            if (float.IsNaN(v))
            {
                return float.NaN;
            }
        }
        return StatisticsHelper.MedianFast(values);
    }

    /// <summary>numpy's <c>mean</c>: the pairwise sum over the count; NaN for none.</summary>
    public static double Mean(ReadOnlySpan<double> values) => values.Length == 0 ? double.NaN : Sum(values) / values.Length;

    /// <summary>numpy's <c>nansum</c>: the NaN read as zero, then the pairwise sum.</summary>
    public static double NanSum(ReadOnlySpan<double> values)
    {
        var copy = new double[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            copy[i] = double.IsNaN(values[i]) ? 0.0 : values[i];
        }
        return Sum(copy);
    }

    /// <summary>
    /// numpy's <c>median</c> of <paramref name="values"/>, which are reordered: NaN when there are none or any is NaN, the
    /// middle value of an odd count, the two middle ones added and halved of an even one.
    /// </summary>
    public static double MedianInPlace(Span<double> values)
    {
        if (values.Length == 0)
        {
            return double.NaN;
        }
        foreach (var v in values)
        {
            if (double.IsNaN(v))
            {
                return double.NaN;
            }
        }
        return StatisticsHelper.MedianFast(values);
    }

    /// <summary>numpy's <c>median</c> of a copy of <paramref name="values"/>.</summary>
    public static double Median(ReadOnlySpan<double> values) => MedianInPlace(values.ToArray());

    /// <summary>numpy's <c>nanmedian</c>: the median of the values that are not NaN (NaN when none is).</summary>
    public static double NanMedian(ReadOnlySpan<double> values)
    {
        var kept = new double[values.Length];
        var n = 0;
        foreach (var v in values)
        {
            if (!double.IsNaN(v))
            {
                kept[n++] = v;
            }
        }
        return n == 0 ? double.NaN : StatisticsHelper.MedianFast(kept.AsSpan(0, n));
    }

    /// <summary>
    /// numpy's <c>percentile(values, q)</c>, linear: the virtual index <c>(n - 1) * (q / 100)</c>, then <c>a + (b - a) g</c>
    /// below a half and <c>b - (b - a)(1 - g)</c> from a half up. <paramref name="values"/> is sorted in place; NaN for none,
    /// and NaN when any value is NaN (numpy's rule, as <see cref="MedianInPlace"/> follows it).
    /// </summary>
    public static double PercentileInPlace(Span<double> values, double q) => QuantileInPlace(values, q / 100.0);

    /// <summary>
    /// numpy's <c>quantile(values, q)</c>, linear, q in [0, 1]: the virtual index <c>(n - 1) * q</c> and the same lerp as
    /// <see cref="PercentileInPlace"/> (which is this with <c>q / 100</c>, as <c>np.percentile</c> is). <paramref name="values"/> is sorted in place.
    /// </summary>
    public static double QuantileInPlace(Span<double> values, double q)
    {
        var n = values.Length;
        if (n == 0)
        {
            return double.NaN;
        }
        foreach (var v in values)
        {
            if (double.IsNaN(v))
            {
                return double.NaN;
            }
        }
        values.Sort();
        var virtualIndex = (n - 1) * q;
        var previous = Math.Floor(virtualIndex);
        var lower = (int)previous;
        var upper = Math.Min(lower + 1, n - 1);
        var gamma = virtualIndex - previous;
        var a = values[lower];
        var b = values[upper];
        var difference = b - a;
        return gamma >= 0.5 ? b - (difference * (1 - gamma)) : a + (difference * gamma);
    }

    /// <summary>numpy's <c>quantile</c> of a copy of <paramref name="values"/>.</summary>
    public static double Quantile(ReadOnlySpan<double> values, double q) => QuantileInPlace(values.ToArray(), q);

    /// <summary>numpy's <c>percentile</c> of a copy of <paramref name="values"/>.</summary>
    public static double Percentile(ReadOnlySpan<double> values, double q) => PercentileInPlace(values.ToArray(), q);

    /// <summary>
    /// scipy 1.18's <c>gaussian_filter(plane, sigma)</c> (mode reflect, truncate 4): the kernel of radius <c>int(4 sigma + 0.5)</c>,
    /// <c>exp(-0.5 / sigma^2 * x^2)</c> over its numpy pairwise sum, run along the columns (axis 0) and then along the rows of
    /// that. Each output is the symmetric <c>correlate1d</c> order: the centre times its weight, then (left + right) times the
    /// weight added from the farthest pair in to the nearest.
    /// </summary>
    public static double[] GaussianFilter(double[] plane, int width, int height, double sigma)
    {
        var radius = (int)((4.0 * sigma) + 0.5);
        var weights = new double[(2 * radius) + 1];
        var sigma2 = sigma * sigma;
        for (var i = 0; i < weights.Length; i++)
        {
            double x = i - radius;
            weights[i] = Math.Exp(-0.5 / sigma2 * (x * x));
        }
        var total = Sum(weights);
        for (var i = 0; i < weights.Length; i++)
        {
            weights[i] /= total;
        }
        var down = new double[plane.Length];
        Parallel.For(0, width, x =>
        {
            var line = new double[height];
            var result = new double[height];
            for (var y = 0; y < height; y++)
            {
                line[y] = plane[(y * width) + x];
            }
            GaussianLine(line, result, weights, radius);
            for (var y = 0; y < height; y++)
            {
                down[(y * width) + x] = result[y];
            }
        });
        var output = new double[plane.Length];
        Parallel.For(0, height, y => GaussianLine(down.AsSpan(y * width, width), output.AsSpan(y * width, width), weights, radius));
        return output;
    }

    private static void GaussianLine(ReadOnlySpan<double> line, Span<double> result, double[] weights, int radius)
    {
        var n = line.Length;
        for (var k = 0; k < n; k++)
        {
            var tmp = line[k] * weights[radius];
            for (var j = -radius; j < 0; j++)
            {
                tmp += (line[DigFill.Mirror(k + j, n)] + line[DigFill.Mirror(k - j, n)]) * weights[radius + j];
            }
            result[k] = tmp;
        }
    }

    /// <summary>
    /// scipy's <c>uniform_filter(plane, size)</c> (scipy 1.18, mode reflect): <c>uniform_filter1d</c> along the columns, then
    /// along the rows of that, each a running SUM over the mirrored line divided by the size at every output.
    /// </summary>
    public static double[] UniformFilter(double[] plane, int width, int height, int size)
    {
        var down = new double[plane.Length];
        Parallel.For(0, width, x =>
        {
            var line = new double[height];
            var result = new double[height];
            for (var y = 0; y < height; y++)
            {
                line[y] = plane[(y * width) + x];
            }
            UniformLine(line, result, size);
            for (var y = 0; y < height; y++)
            {
                down[(y * width) + x] = result[y];
            }
        });
        var output = new double[plane.Length];
        Parallel.For(0, height, y =>
        {
            UniformLine(down.AsSpan(y * width, width), output.AsSpan(y * width, width), size);
        });
        return output;
    }

    /// <summary>
    /// scipy's <c>uniform_filter</c> of a float32 plane: each line is read into double, filtered as
    /// <see cref="UniformFilter(double[], int, int, int)"/> filters it, and written back as float32, the columns first and then
    /// the rows of that float32 result (scipy filters each axis into the output array, of the input's dtype).
    /// </summary>
    public static float[] UniformFilter(float[] plane, int width, int height, int size)
    {
        var down = new float[plane.Length];
        Parallel.For(0, width, x =>
        {
            var line = new double[height];
            var result = new double[height];
            for (var y = 0; y < height; y++)
            {
                line[y] = plane[(y * width) + x];
            }
            UniformLine(line, result, size);
            for (var y = 0; y < height; y++)
            {
                down[(y * width) + x] = (float)result[y];
            }
        });
        var output = new float[plane.Length];
        Parallel.For(0, height, () => (Line: new double[width], Result: new double[width]), (y, _, scratch) =>
        {
            for (var x = 0; x < width; x++)
            {
                scratch.Line[x] = down[(y * width) + x];
            }
            UniformLine(scratch.Line, scratch.Result, size);
            for (var x = 0; x < width; x++)
            {
                output[(y * width) + x] = (float)scratch.Result[x];
            }
            return scratch;
        }, static _ => { });
        return output;
    }

    /// <summary>
    /// scipy's <c>maximum_filter(plane, size)</c> (mode reflect, an odd size): the largest value of the mirrored size x size
    /// window, along the columns and then the rows. A maximum is exact, so neither the order nor the method can change a value;
    /// each line runs van Herk and Gil-Werman's block maxima, three comparisons a sample whatever the size.
    /// </summary>
    public static float[] MaximumFilter(float[] plane, int width, int height, int size)
    {
        if (size % 2 != 1)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "an odd size, so the window is centred as scipy centres it");
        }
        var down = new float[plane.Length];
        Parallel.For(0, width, () => MaxScratch(height, size), (x, _, scratch) =>
        {
            for (var y = 0; y < height; y++)
            {
                scratch.Line[y] = plane[(y * width) + x];
            }
            MaximumLine(scratch, height, size);
            for (var y = 0; y < height; y++)
            {
                down[(y * width) + x] = scratch.Result[y];
            }
            return scratch;
        }, static _ => { });
        var output = new float[plane.Length];
        Parallel.For(0, height, () => MaxScratch(width, size), (y, _, scratch) =>
        {
            down.AsSpan(y * width, width).CopyTo(scratch.Line);
            MaximumLine(scratch, width, size);
            scratch.Result.AsSpan(0, width).CopyTo(output.AsSpan(y * width, width));
            return scratch;
        }, static _ => { });
        return output;
    }

    private sealed record MaxBuffers(float[] Line, float[] Extended, float[] Ahead, float[] Behind, float[] Result);

    private static MaxBuffers MaxScratch(int n, int size)
    {
        var m = n + size - 1;
        return new MaxBuffers(new float[n], new float[m], new float[m], new float[m], new float[n]);
    }

    // The line mirrored by size/2 samples at each end, cut into blocks of the size: Ahead holds each sample's maximum from
    // its block's start, Behind from it to its block's end, so a window, which spans at most two blocks, is the larger of
    // Behind at its first sample and Ahead at its last.
    private static void MaximumLine(MaxBuffers b, int n, int size)
    {
        var half = size / 2;
        var m = n + size - 1;
        for (var j = 0; j < m; j++)
        {
            b.Extended[j] = b.Line[DigFill.Mirror(j - half, n)];
        }
        for (var j = 0; j < m; j++)
        {
            b.Ahead[j] = j % size == 0 ? b.Extended[j] : Math.Max(b.Ahead[j - 1], b.Extended[j]);
        }
        for (var j = m - 1; j >= 0; j--)
        {
            b.Behind[j] = j == m - 1 || (j + 1) % size == 0 ? b.Extended[j] : Math.Max(b.Behind[j + 1], b.Extended[j]);
        }
        for (var i = 0; i < n; i++)
        {
            b.Result[i] = Math.Max(b.Behind[i], b.Ahead[i + size - 1]);
        }
    }

    // NI_UniformFilter1D: the line extended by size/2 mirrored samples before and size - size/2 - 1 after, the first
    // window summed, then the sum moved one sample at a time (add the sample entering, less the one leaving).
    private static void UniformLine(ReadOnlySpan<double> line, Span<double> result, int size)
    {
        var n = line.Length;
        var before = size / 2;
        var tmp = 0.0;
        for (var k = 0; k < size; k++)
        {
            tmp += line[DigFill.Mirror(k - before, n)];
        }
        result[0] = tmp / size;
        for (var k = 1; k < n; k++)
        {
            tmp += line[DigFill.Mirror(k + size - 1 - before, n)] - line[DigFill.Mirror(k - 1 - before, n)];
            result[k] = tmp / size;
        }
    }

    /// <summary>
    /// scipy's <c>median_filter(plane, size)</c> (mode reflect): at every pixel the middle of the <c>size x size</c>
    /// mirrored window, a selection, so it is the same value whatever order the window is read in. Rows run on up to
    /// <paramref name="workers"/> threads (all the cores when 0).
    /// </summary>
    public static double[] MedianFilter(double[] plane, int width, int height, int size, int workers = 0)
    {
        if (size % 2 != 1)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "an odd size, so the window is centred as scipy centres it");
        }
        var half = size / 2;
        var rank = (size * size) / 2;
        var output = new double[plane.Length];
        var options = new ParallelOptions { MaxDegreeOfParallelism = workers > 0 ? workers : -1 };
        Parallel.For(0, height, options, () => (Window: new double[size * size], Columns: new int[width + size - 1]), (y, _, scratch) =>
        {
            var window = scratch.Window;
            var columns = scratch.Columns;
            for (var i = 0; i < columns.Length; i++)
            {
                columns[i] = DigFill.Mirror(i - half, width);
            }
            for (var x = 0; x < width; x++)
            {
                var k = 0;
                for (var dy = -half; dy <= half; dy++)
                {
                    var row = DigFill.Mirror(y + dy, height) * width;
                    for (var dx = 0; dx < size; dx++)
                    {
                        window[k++] = plane[row + columns[x + dx]];
                    }
                }
                output[(y * width) + x] = StatisticsHelper.NthSmallest(window.AsSpan(), rank);
            }
            return scratch;
        }, static _ => { });
        return output;
    }
}

/// <summary>
/// Python's float formatting, which the scorecard's lines were printed with and its parsers read (#2693): the value
/// rounded half to even on its exact binary value (as .NET's own fixed format does since .NET Core 3.0), a minus sign on
/// every negative value including a negative zero, <c>nan</c> and <c>inf</c> in lower case, and the width padded on the left.
/// </summary>
internal static class PythonFormat
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary><c>f'{value:{width}.{decimals}f}'</c>, or with <paramref name="plus"/> <c>f'{value:+{width}.{decimals}f}'</c>.</summary>
    public static string Fixed(double value, int decimals, int width = 0, bool plus = false)
    {
        string body;
        var negative = double.IsNegative(value) && !double.IsNaN(value);
        if (double.IsNaN(value))
        {
            body = "nan";
        }
        else if (double.IsInfinity(value))
        {
            body = "inf";
        }
        else
        {
            body = Math.Abs(value).ToString("F" + decimals.ToString(Invariant), Invariant);
        }
        var text = (negative ? "-" : plus ? "+" : string.Empty) + body;
        return text.PadLeft(width);
    }

    /// <summary><c>f'{value:.{decimals}e}'</c>: one digit, the decimals, then <c>e</c>, the exponent's sign and at least two digits.</summary>
    public static string Scientific(double value, int decimals)
    {
        if (double.IsNaN(value))
        {
            return "nan";
        }
        if (double.IsInfinity(value))
        {
            return value < 0 ? "-inf" : "inf";
        }
        var text = value.ToString("E" + decimals.ToString(Invariant), Invariant);
        var at = text.IndexOf('E');
        var exponent = int.Parse(text[(at + 1)..], Invariant);
        return $"{text[..at]}e{(exponent < 0 ? "-" : "+")}{Math.Abs(exponent).ToString("00", Invariant)}";
    }

    /// <summary><c>f'{value:.{precision}g}'</c>: fixed between exponents -4 and precision - 1, else scientific with a two-digit exponent, trailing zeros dropped.</summary>
    public static string General(double value, int precision)
    {
        if (double.IsNaN(value))
        {
            return "nan";
        }
        if (double.IsInfinity(value))
        {
            return value < 0 ? "-inf" : "inf";
        }
        if (value == 0)
        {
            return double.IsNegative(value) ? "-0" : "0";
        }
        // The exponent of the value as rounded to the precision, as Python decides it.
        var scientific = value.ToString("E" + (precision - 1).ToString(Invariant), Invariant);
        var exponent = int.Parse(scientific[(scientific.IndexOf('E') + 1)..], Invariant);
        if (exponent < -4 || exponent >= precision)
        {
            var mantissa = scientific[..scientific.IndexOf('E')];
            if (mantissa.Contains('.'))
            {
                mantissa = mantissa.TrimEnd('0').TrimEnd('.');
            }
            return $"{mantissa}e{(exponent < 0 ? "-" : "+")}{Math.Abs(exponent).ToString("00", Invariant)}";
        }
        var fixedText = value.ToString("F" + Math.Max(0, precision - 1 - exponent).ToString(Invariant), Invariant);
        if (fixedText.Contains('.'))
        {
            fixedText = fixedText.TrimEnd('0').TrimEnd('.');
        }
        return fixedText;
    }
}

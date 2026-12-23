using System;
using System.Collections.Generic;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>Medians, tables and robust fits the giant-star step is made of.</summary>
internal static class GiantMath
{
    /// <summary>The median absolute deviation of a Gaussian is this fraction of its sigma, inverted.</summary>
    public const double MadToSigma = 1.4826;

    /// <summary>The scatter of <paramref name="values"/> about their median, as a Gaussian's sigma; the span is reordered.</summary>
    public static double Scatter(Span<float> values) => MadToSigma * StatisticsHelper.MedianAndMad(values).Mad;

    /// <summary>The median of what a list holds; the list is reordered. NaN for none.</summary>
    public static double Median(List<float> values) => StatisticsHelper.MedianFast(CollectionsMarshal.AsSpan(values));

    /// <inheritdoc cref="Median(List{float})"/>
    public static double Median(List<double> values) => StatisticsHelper.MedianFast(CollectionsMarshal.AsSpan(values));

    /// <summary>The table's value at <paramref name="x"/>, straight between its points and flat past its ends; <paramref name="xs"/> rises.</summary>
    public static double Read(ReadOnlySpan<double> xs, ReadOnlySpan<double> ys, double x)
    {
        if (x <= xs[0])
        {
            return ys[0];
        }
        if (x >= xs[^1])
        {
            return ys[^1];
        }
        var (low, high) = (0, xs.Length - 1);
        while (high - low > 1)
        {
            var middle = (low + high) / 2;
            if (xs[middle] <= x)
            {
                low = middle;
            }
            else
            {
                high = middle;
            }
        }
        return ys[low] + ((ys[high] - ys[low]) * (x - xs[low]) / (xs[high] - xs[low]));
    }

    /// <summary>
    /// The value that this share of all the say lies under, straight between two of them; the middle one at a half. Both spans are
    /// reordered, the least value first.
    /// </summary>
    public static double ByWeight(Span<double> values, Span<double> says, double share)
    {
        const int mostOnTheStack = 512;
        values.Sort(says);
        Span<double> places = values.Length <= mostOnTheStack ? stackalloc double[values.Length] : new double[values.Length];
        var sum = 0.0;
        for (var i = 0; i < places.Length; i++)
        {
            places[i] = sum + (says[i] / 2);
            sum += says[i];
        }
        return Read(places, values, share * sum);
    }

    /// <summary>The line's missing samples (NaN) filled straight between the ones it has; all zero for a line with none.</summary>
    public static double[] FillGaps(double[] line)
    {
        var last = -1;
        for (var i = 0; i < line.Length; i++)
        {
            if (!double.IsFinite(line[i]))
            {
                continue;
            }
            for (var k = last + 1; k < i; k++)
            {
                line[k] = last < 0 ? line[i] : line[last] + ((line[i] - line[last]) * (k - last) / (i - last));
            }
            last = i;
        }
        for (var k = last + 1; k < line.Length; k++)
        {
            line[k] = last < 0 ? 0 : line[last];
        }
        return line;
    }

    /// <summary>
    /// Weighted least squares over <paramref name="columns"/> (one array per unknown, a value per sample). Null where the samples
    /// do not settle the unknowns.
    /// </summary>
    public static double[]? Solve(double[][] columns, ReadOnlySpan<double> values, ReadOnlySpan<double> weights)
    {
        var n = columns.Length;
        var normal = new double[n, n];
        var right = new double[n];
        var weighted = new double[values.Length];
        for (var i = 0; i < n; i++)
        {
            TensorPrimitives.Multiply(columns[i], weights, weighted);
            right[i] = TensorPrimitives.Dot(weighted, values);
            for (var j = 0; j <= i; j++)
            {
                normal[i, j] = normal[j, i] = TensorPrimitives.Dot<double>(weighted, columns[j]);
            }
            // Two columns alike to a double's last digits would have no answer; this gives them the shared one.
            normal[i, i] *= 1 + 1e-12;
        }
        return PolynomialLeastSquares.SolveNormalEquations(normal, right);
    }

    /// <summary>
    /// <see cref="Solve"/> <paramref name="rounds"/> times, a sample further off than one and a half scatters of the last round
    /// counting less the further off it is. Also how far off each sample is in the end, in units of its own error
    /// (<paramref name="inverseError"/>).
    /// </summary>
    public static (double[] Unknowns, double[] Misfit)? SolveRobust(double[][] columns, double[] values, double[] inverseError, int rounds = 6)
    {
        var count = values.Length;
        var trust = new double[count];
        var weights = new double[count];
        var model = new double[count];
        var misfit = new double[count];
        var sorted = new double[count];
        Array.Fill(trust, 1.0);
        double[]? unknowns = null;
        for (var round = 0; round < rounds; round++)
        {
            for (var i = 0; i < count; i++)
            {
                weights[i] = inverseError[i] * inverseError[i] * trust[i];
            }
            if (Solve(columns, values, weights) is not { } solved)
            {
                return null;
            }
            unknowns = solved;
            Array.Clear(model);
            for (var k = 0; k < columns.Length; k++)
            {
                TensorPrimitives.MultiplyAdd(columns[k], solved[k], model, model);
            }
            for (var i = 0; i < count; i++)
            {
                misfit[i] = sorted[i] = Math.Abs(values[i] - model[i]) * inverseError[i];
            }
            var knee = (1.5 * MadToSigma * StatisticsHelper.MedianFast(sorted.AsSpan())) + 1e-12;
            for (var i = 0; i < count; i++)
            {
                trust[i] = 1 / Math.Max(1, misfit[i] / knee);
            }
        }
        return unknowns is null ? null : (unknowns, misfit);
    }

    /// <summary>The products x^i y^j of a surface of the given degree, i first: how many there are.</summary>
    public static int SurfaceTerms(int degree) => (degree + 1) * (degree + 2) / 2;

    /// <summary>The products x^i y^j with i + j up to <paramref name="degree"/>, into <paramref name="terms"/>.</summary>
    public static void Surface(double x, double y, int degree, Span<double> terms)
    {
        var k = 0;
        var px = 1.0;
        for (var i = 0; i <= degree; i++)
        {
            var term = px;
            for (var j = 0; j <= degree - i; j++)
            {
                terms[k++] = term;
                term *= y;
            }
            px *= x;
        }
    }

    /// <summary>A surface's height at a place (<see cref="Surface(double, double, int, Span{double})"/>'s order).</summary>
    public static double SurfaceAt(ReadOnlySpan<double> unknowns, double x, double y, int degree)
    {
        Span<double> terms = stackalloc double[SurfaceTerms(degree)];
        Surface(x, y, degree, terms);
        return TensorPrimitives.Dot(unknowns, terms);
    }
}

/// <summary>
/// The pixels of a window by their whole-pixel distance from its star, the ones to leave out left out: what is read ring by ring.
/// </summary>
internal sealed class Rings
{
    // A ring of this many pixels or fewer says nothing.
    private const int TooFew = 5;

    private readonly int[] _order;
    private readonly int[] _start;

    /// <param name="distance">Each pixel's distance from the star.</param>
    /// <param name="leftOut">The pixels to leave out; null for none.</param>
    /// <param name="count">How many rings: 0 to 1 px, 1 to 2 px and so on.</param>
    /// <param name="lastHoldsTheRest">Whether pixels further out than the last ring are put in it; otherwise they are left out.</param>
    public Rings(float[] distance, bool[]? leftOut, int count, bool lastHoldsTheRest = false)
    {
        Count = count;
        _start = new int[count + 1];
        int RingOf(int i)
        {
            var ring = (int)distance[i];
            return leftOut is not null && leftOut[i] ? -1 : ring < count ? ring : lastHoldsTheRest ? count - 1 : -1;
        }
        for (var i = 0; i < distance.Length; i++)
        {
            if (RingOf(i) is >= 0 and var ring)
            {
                _start[ring + 1]++;
            }
        }
        for (var k = 0; k < count; k++)
        {
            _start[k + 1] += _start[k];
        }
        _order = new int[_start[count]];
        var next = _start.AsSpan(0, count).ToArray();
        for (var i = 0; i < distance.Length; i++)
        {
            if (RingOf(i) is >= 0 and var ring)
            {
                _order[next[ring]++] = i;
            }
        }
    }

    /// <summary>How many rings.</summary>
    public int Count { get; }

    /// <summary>The pixels of one ring.</summary>
    public ReadOnlySpan<int> this[int ring] => _order.AsSpan(_start[ring], _start[ring + 1] - _start[ring]);

    /// <summary>Each ring's median, NaN where it has too few pixels to say.</summary>
    public double[] Medians(float[] plane) => Each(plane, static values => StatisticsHelper.MedianFast(values));

    /// <summary>Each ring's mean, NaN where it has too few pixels to say.</summary>
    public double[] Means(float[] plane) => Each(plane, static values => StatisticsHelper.Average(values));

    /// <summary>Each ring's scatter about its median, as a Gaussian's sigma, NaN where it has too few pixels to say.</summary>
    public double[] Scatters(float[] plane) => Each(plane, static values => GiantMath.Scatter(values));

    private delegate double RingRead(Span<float> values);

    private double[] Each(float[] plane, RingRead read)
    {
        var result = new double[Count];
        var widest = 0;
        for (var k = 0; k < Count; k++)
        {
            widest = Math.Max(widest, _start[k + 1] - _start[k]);
        }
        var values = new float[widest];
        for (var k = 0; k < Count; k++)
        {
            var ring = this[k];
            for (var i = 0; i < ring.Length; i++)
            {
                values[i] = plane[ring[i]];
            }
            result[k] = ring.Length > TooFew ? read(values.AsSpan(0, ring.Length)) : double.NaN;
        }
        return result;
    }
}

/// <summary>Cubic B-splines on given places, the first and the last repeated so the curve ends there.</summary>
internal sealed class CubicSplines
{
    private readonly double[] _knots;

    public CubicSplines(ReadOnlySpan<double> places)
    {
        _knots = new double[places.Length + 6];
        places.CopyTo(_knots.AsSpan(3));
        _knots.AsSpan(0, 3).Fill(places[0]);
        _knots.AsSpan(places.Length + 3).Fill(places[^1]);
        Count = places.Length + 2;
    }

    /// <summary>How many splines, so how many numbers a curve is.</summary>
    public int Count { get; }

    // The interval a place lies in, a place past either end taken as the end itself.
    private int IntervalOf(ref double x)
    {
        x = Math.Clamp(x, _knots[0], _knots[^1] - 1e-6);
        var (low, high) = (3, Count);
        while (high - low > 1)
        {
            var middle = (low + high) / 2;
            if (_knots[middle] <= x)
            {
                low = middle;
            }
            else
            {
                high = middle;
            }
        }
        return low;
    }

    /// <summary>The four splines that are not zero at <paramref name="x"/>, and which the first of them is.</summary>
    public int At(double x, Span<double> four)
    {
        var interval = IntervalOf(ref x);
        four[0] = 1;
        for (var degree = 1; degree <= 3; degree++)
        {
            Raise(four, interval, degree, x);
        }
        return interval - 3;
    }

    /// <summary>The slopes of the four splines that are not zero at <paramref name="x"/>, and which the first of them is.</summary>
    public int SlopesAt(double x, Span<double> four)
    {
        var interval = IntervalOf(ref x);
        Span<double> square = stackalloc double[4];
        square[0] = 1;
        Raise(square, interval, 1, x);
        Raise(square, interval, 2, x);
        // A cubic spline's slope is the difference of the two square ones under it, each over its own width.
        var before = 0.0;
        for (var k = 0; k < 4; k++)
        {
            var after = 0.0;
            if (k < 3)
            {
                var width = _knots[interval + k + 1] - _knots[interval + k - 2];
                after = width > 0 ? 3 * square[k] / width : 0;
            }
            four[k] = before - after;
            before = after;
        }
        return interval - 3;
    }

    // The splines of one degree more, from those of the degree under it (Cox and de Boor).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Raise(Span<double> values, int interval, int degree, double x)
    {
        var carry = 0.0;
        for (var k = 0; k < degree; k++)
        {
            var (from, to) = (_knots[interval + k + 1 - degree], _knots[interval + k + 1]);
            var share = to > from ? values[k] / (to - from) : 0;
            values[k] = carry + ((to - x) * share);
            carry = (x - from) * share;
        }
        values[degree] = carry;
    }

    /// <summary>The curve these numbers make, at <paramref name="x"/>.</summary>
    public double Curve(ReadOnlySpan<double> numbers, double x)
    {
        Span<double> four = stackalloc double[4];
        var first = At(x, four);
        return (numbers[first] * four[0]) + (numbers[first + 1] * four[1]) + (numbers[first + 2] * four[2]) + (numbers[first + 3] * four[3]);
    }

    /// <summary>The products of second differences: what a curve's bends cost when they are held down.</summary>
    public double[,] Bends()
    {
        var bends = new double[Count, Count];
        ReadOnlySpan<double> second = [1, -2, 1];
        for (var k = 0; k + 2 < Count; k++)
        {
            for (var i = 0; i < 3; i++)
            {
                for (var j = 0; j < 3; j++)
                {
                    bends[k + i, k + j] += second[i] * second[j];
                }
            }
        }
        return bends;
    }
}

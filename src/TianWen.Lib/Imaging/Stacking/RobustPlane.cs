using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// The plane through the photosites of one block that a few of them, a star's, do not move: each value weighted by its share times Tukey's biweight of how far it stands off the plane, in
/// five steps from a level at the median. One worker's, for it holds the buffers.
/// </summary>
/// <remarks>
/// <para><b>A frame has some 36,000 of these fits with about 290 values each, and every step of one asks for two medians</b>, which was most of the time that reading a frame's sky took. Where a
/// median lies is known about from the step before, or from the block before, so <see cref="StatisticsHelper.MedianNear"/> looks there. What is remembered changes how soon a fit is done and
/// never what it comes to.</para>
/// <para><b>Every sum is formed in the values' own order</b>, three of the nine at a time instead of several values at a time, so they round as they would one by one, and the fit is the plain
/// loop's to the bit (<c>RobustPlaneTests</c> holds that loop).</para>
/// </remarks>
internal sealed class RobustPlane
{
    /// <summary>How far from the last block's median a block's first is looked for, in robust sigmas.</summary>
    private const float FromBlockToBlock = 0.3f;

    /// <summary>How far from the median before it each step's is, the plane moving less and less. Two in a hundred are not there, and twice as far would find nearly all of them, but
    /// then half as many values again are sorted every time, which takes longer than to look again for those.</summary>
    private static ReadOnlySpan<float> FromStepToStep => [0.3f, 0.12f, 0.08f, 0.06f, 0.06f];

    // What the last fit of each kind (LocalSky: of each place in the pattern) had for its values' median and deviation.
    private readonly (float Median, float Mad)[] _last;

    private float[] _off = [], _near = [];
    private double[] _value = [], _weight = [], _x = [], _y = [], _residual = [], _share = [];
    private double[] _once = [];  // for each value: 1, dx, dy, nothing
    private double[] _twice = []; // for each value: dx, dy, dy, nothing

    /// <param name="kinds">How many kinds of blocks take turns, each with a level of its own.</param>
    public RobustPlane(int kinds)
    {
        _last = new (float, float)[kinds];
        Array.Fill(_last, (float.NaN, float.NaN));
    }

    /// <summary>
    /// The height at <paramref name="middle"/> of the plane through the <paramref name="values"/> that lie <paramref name="at"/> their places, each counting by its
    /// <paramref name="weights"/>, and how far the values spread about it (a robust sigma). After the first step the plane has the slope and the spread is no longer the slope's.
    /// </summary>
    public (float Height, float Spread) At(Vector2 middle, ReadOnlySpan<float> values, ReadOnlySpan<float> weights, ReadOnlySpan<Vector2> at, int kind)
    {
        var n = values.Length;
        Room(n);
        var off = _off.AsSpan(0, n);
        values.CopyTo(off);
        var (median, mad, sigma) = StatisticsHelper.RobustSigmaNear(off, _last[kind].Median, _last[kind].Mad, FromBlockToBlock, _near);
        _last[kind] = (median, mad);
        var (height, slopeX, slopeY) = ((double)median, 0d, 0d);
        if (!(sigma > 0))
        {
            return ((float)height, (float)sigma);
        }

        var once = Fours(_once, 4 * n);
        var twice = Fours(_twice, 4 * n);
        for (var i = 0; i < n; i++)
        {
            double dx = at[i].X - middle.X, dy = at[i].Y - middle.Y;
            (_x[i], _y[i], _value[i], _weight[i]) = (dx, dy, values[i], weights[i]);
            once[i] = Vector256.Create(1, dx, dy, 0);
            twice[i] = Vector256.Create(dx, dy, dy, 0);
        }
        Residuals(n, height, slopeX, slopeY);

        var near = 0f; // of the residuals, which the plane goes through the middle of
        for (var step = 0; step < FromStepToStep.Length && sigma > 0; step++)
        {
            Shares(n, 1.0 / (StatisticsHelper.BiweightReach * sigma));
            // Three sums in each: the shares by 1, dx, dy; the same by the residual; and by dx dx, dx dy, dy dy.
            var (plain, byResidual, bySquare) = (Vector256<double>.Zero, Vector256<double>.Zero, Vector256<double>.Zero);
            for (var i = 0; i < n; i++)
            {
                var part = Vector256.Create(_share[i]) * once[i];
                plain += part;
                byResidual += part * Vector256.Create(_residual[i]);
                bySquare += Vector256.Shuffle(part, Vector256.Create(1L, 1, 2, 3)) * twice[i];
            }
            var (w, x, y) = (plain[0], plain[1], plain[2]);
            var (v, xv, yv) = (byResidual[0], byResidual[1], byResidual[2]);
            var (xx, xy, yy) = (bySquare[0], bySquare[1], bySquare[2]);
            if (!(w > 0))
            {
                break;
            }
            // What is left of the values, fitted: 3 by 3 and symmetric, solved about their own middle.
            var (cxx, cxy, cyy) = (xx - (x * x / w), xy - (x * y / w), yy - (y * y / w));
            var (cxv, cyv) = (xv - (x * v / w), yv - (y * v / w));
            var determinant = (cxx * cyy) - (cxy * cxy);
            // Photosites on one line say nothing across it.
            var (bx, by) = determinant > 1e-6 * w * w ? (((cxv * cyy) - (cyv * cxy)) / determinant, ((cyv * cxx) - (cxv * cxy)) / determinant) : (0d, 0d);
            height += (v - (bx * x) - (by * y)) / w;
            slopeX += bx;
            slopeY += by;

            Residuals(n, height, slopeX, slopeY);
            (near, mad, sigma) = StatisticsHelper.RobustSigmaNear(off, near, mad, FromStepToStep[step], _near);
        }
        return ((float)height, (float)sigma);
    }

    /// <summary>How far each value stands off the plane: in double for the sums, and in float for the medians.</summary>
    private void Residuals(int n, double height, double slopeX, double slopeY)
    {
        var (h, sx, sy) = (Vector256.Create(height), Vector256.Create(slopeX), Vector256.Create(slopeY));
        var (values, xs, ys, residuals) = (_value, _x, _y, _residual);
        var i = 0;
        for (; i <= n - 8; i += 8)
        {
            var first = Vector256.Create(values, i) - h - (sx * Vector256.Create(xs, i)) - (sy * Vector256.Create(ys, i));
            var second = Vector256.Create(values, i + 4) - h - (sx * Vector256.Create(xs, i + 4)) - (sy * Vector256.Create(ys, i + 4));
            first.CopyTo(residuals, i);
            second.CopyTo(residuals, i + 4);
            Vector256.Narrow(first, second).CopyTo(_off, i);
        }
        for (; i < n; i++)
        {
            residuals[i] = values[i] - height - (slopeX * xs[i]) - (slopeY * ys[i]);
            _off[i] = (float)residuals[i];
        }
    }

    /// <summary>What each value counts: its weight times Tukey's biweight, and 0 where it stands too far off, which changes no sum.</summary>
    private void Shares(int n, double perReach)
    {
        var (one, per) = (Vector256.Create(1.0), Vector256.Create(perReach));
        // Past the last value the buffers hold what an earlier block left there, and nobody reads the shares made of it.
        for (var i = 0; i < n; i += 4)
        {
            var u = Vector256.Create(_residual, i) * per;
            var inside = Vector256.Max(one - (u * u), Vector256<double>.Zero);
            (inside * inside * Vector256.Create(_weight, i)).CopyTo(_share, i);
        }
    }

    private void Room(int n)
    {
        if (_off.Length >= n + 8)
        {
            return;
        }
        // Whole vectors past the last value, for the loops that take four or eight at a time.
        var most = n + 8;
        (_off, _near) = (new float[most], new float[most]);
        (_value, _weight, _x, _y, _residual, _share) = (new double[most], new double[most], new double[most], new double[most], new double[most], new double[most]);
        (_once, _twice) = (new double[4 * most], new double[4 * most]);
    }

    private static Span<Vector256<double>> Fours(double[] numbers, int count) => MemoryMarshal.Cast<double, Vector256<double>>(numbers.AsSpan(0, count));
}

using System;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// The plane through the photosites of one block that a few of them, a star's, do not move: each value weighted by its share times Tukey's biweight of how far it stands off the plane, in
/// five steps from a level at the median. One worker's, for it holds the buffers.
/// </summary>
/// <remarks>
/// <para><b>A frame has some 36,000 of these fits with about 290 values each</b>, so they are made eight values at a time and in single precision. Nothing is lost by that: each step fits what
/// the plane before it leaves of the values, so what one step rounds off the next one finds. On a drawn frame of 9 megapixels the skies lie two hundred-thousandths of their own noise from those
/// in double precision, and under a hundredth in the worst of 9112 (2026-12-30).</para>
/// <para><b>Each sum is eight partial sums</b>, a value going to the one of its number modulo eight, and those are added up in one order (<see cref="PlaneSamples.Sum"/>), so the fit is the same
/// on every processor (<c>RobustPlaneTests</c> holds it as a plain loop).</para>
/// <para><b>Every step asks for two medians</b>, and about where a median lies is known from the step before, or from the block before, so <see cref="StatisticsHelper.MedianNear"/> looks
/// there. What is remembered changes how soon a fit is done and never what it comes to.</para>
/// </remarks>
internal sealed class RobustPlane
{
    /// <summary>How far from the last block's median a block's first is looked for, in robust sigmas.</summary>
    private const float FromBlockToBlock = 0.3f;

    /// <summary>How far from the median before it each step's is, the plane moving less and less. Two in a hundred are not there, and twice as far would find nearly all of them, but
    /// then half as many values again are looked through every time, which takes longer than to look again for those.</summary>
    private static ReadOnlySpan<float> FromStepToStep => [0.3f, 0.12f, 0.08f, 0.06f, 0.06f];

    // What the last fit of each kind (LocalSky: of each place in the pattern) had for its values' median and deviation.
    private readonly (float Median, float Mad)[] _last;

    private float[] _off = [], _near = [];

    /// <param name="kinds">How many kinds of blocks take turns, each with a level of its own.</param>
    public RobustPlane(int kinds)
    {
        _last = new (float, float)[kinds];
        Array.Fill(_last, (float.NaN, float.NaN));
    }

    /// <summary>
    /// The height of the plane through the <paramref name="samples"/> at the middle that they share, and how far they spread about it (a robust sigma). After the first step the plane has the
    /// slope and the spread is no longer the slope's.
    /// </summary>
    /// <param name="samples">The photosites, about their own middle (<see cref="PlaneSamples.Centre"/>).</param>
    /// <param name="kind">Which kind of block it is.</param>
    public (float Height, float Spread) At(PlaneSamples samples, int kind)
    {
        var room = samples.Values.Length;
        if (_off.Length < room)
        {
            (_off, _near) = (new float[room], new float[room]);
        }
        var off = _off.AsSpan(0, samples.Count);
        samples.Values.AsSpan(0, samples.Count).CopyTo(off);
        var (median, mad, sigma) = StatisticsHelper.RobustSigmaNear(off, _last[kind].Median, _last[kind].Mad, FromBlockToBlock, _near);
        _last[kind] = (median, mad);

        var plane = new Plane(median, 0f, 0f);
        var near = 0f; // of what is left of the values, which the plane goes through the middle of
        for (var step = 0; step < FromStepToStep.Length && sigma > 0; step++)
        {
            if (Fitted(samples, plane, 1f / ((float)StatisticsHelper.BiweightReach * (float)sigma)) is not { } fitted)
            {
                break;
            }
            plane = fitted;
            Left(samples, plane);
            (near, mad, sigma) = StatisticsHelper.RobustSigmaNear(off, near, mad, FromStepToStep[step], _near);
        }
        return (plane.Height, (float)sigma);
    }

    // The plane's height at the middle that the photosites share, and how much it rises for a pixel across and down.
    private readonly record struct Plane(float Height, float SlopeX, float SlopeY)
    {
        /// <summary>What it leaves of <paramref name="values"/>.</summary>
        public Vector256<float> TakenOff(Vector256<float> values, Vector256<float> x, Vector256<float> y)
            => values - Vector256.Create(Height) - (x * SlopeX) - (y * SlopeY);
    }

    // The plane plus the one through what it leaves of the values; null where none of them counts.
    private static Plane? Fitted(PlaneSamples samples, Plane plane, float perReach)
    {
        var values = samples.Eights(samples.Values);
        var weights = samples.Eights(samples.Weights);
        var xs = samples.Eights(samples.X);
        var ys = samples.Eights(samples.Y);
        // The sums of what each value counts, times nothing else, x, y, what is left of it (v), and the products of two of those.
        Vector256<float> one = default, byX = default, byY = default, byV = default, byXx = default, byXy = default, byYy = default, byXv = default, byYv = default;
        for (var i = 0; i < values.Length; i++)
        {
            var (x, y) = (xs[i], ys[i]);
            var left = plane.TakenOff(values[i], x, y);
            // Tukey's biweight, and 0 where a value stands too far off.
            var u = left * perReach;
            var inside = Vector256.MaxNative(Vector256<float>.One - (u * u), Vector256<float>.Zero);
            var share = inside * inside * weights[i];
            var (shareX, shareY) = (share * x, share * y);
            one += share;
            byX += shareX;
            byY += shareY;
            byV += share * left;
            byXx += shareX * x;
            byXy += shareX * y;
            byYy += shareY * y;
            byXv += shareX * left;
            byYv += shareY * left;
        }
        var w = PlaneSamples.Sum(one);
        if (!(w > 0f))
        {
            return null;
        }
        // 3 by 3 and symmetric, solved about their own middle.
        var (sumX, sumY, sumV) = (PlaneSamples.Sum(byX), PlaneSamples.Sum(byY), PlaneSamples.Sum(byV));
        var (xx, xy, yy) = (PlaneSamples.Sum(byXx) - (sumX * sumX / w), PlaneSamples.Sum(byXy) - (sumX * sumY / w), PlaneSamples.Sum(byYy) - (sumY * sumY / w));
        var (xv, yv) = (PlaneSamples.Sum(byXv) - (sumX * sumV / w), PlaneSamples.Sum(byYv) - (sumY * sumV / w));
        var determinant = (xx * yy) - (xy * xy);
        // Photosites on one line say nothing across it, whether it goes along the rows, where they lie a rounding apart, or slanting, where the two products are each a rounding off.
        var (slopeX, slopeY) = determinant > MathF.Max(1e-6f * w * w, 1e-4f * xx * yy) ? (((xv * yy) - (yv * xy)) / determinant, ((yv * xx) - (xv * xy)) / determinant) : (0f, 0f);
        return new Plane(plane.Height + ((sumV - (slopeX * sumX) - (slopeY * sumY)) / w), plane.SlopeX + slopeX, plane.SlopeY + slopeY);
    }

    // What the plane leaves of each value, for the medians.
    private void Left(PlaneSamples samples, Plane plane)
    {
        var values = samples.Eights(samples.Values);
        var xs = samples.Eights(samples.X);
        var ys = samples.Eights(samples.Y);
        var left = MemoryMarshal.Cast<float, Vector256<float>>(_off.AsSpan());
        for (var i = 0; i < values.Length; i++)
        {
            left[i] = plane.TakenOff(values[i], xs[i], ys[i]);
        }
    }
}

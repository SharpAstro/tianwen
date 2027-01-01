using System;
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TianWen.Lib.Stat;

public static partial class StatisticsHelper
{
    // Conversion from MAD to SD for a normal distribution. See https://en.wikipedia.org/wiki/Median_absolute_deviation */
    internal const float MAD_TO_SD = 1.4826f;

    /// <summary>
    /// Sorts the array in place and returns the median value. Use this only
    /// when the caller needs the sorted side-effect (e.g. to derive
    /// percentiles afterwards). For pure median computation, prefer
    /// <see cref="MedianFast(Span{float})"/> -- it's O(n) vs O(n log n) and
    /// won't waste cycles fully sorting the array.
    /// returns <see cref="float.NaN" /> if array is empty or null.
    /// </summary>
    /// <param name="values">values</param>
    /// <returns>median value if any or NaN</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static float MedianSorted(Span<float> values)
    {
        if (values.Length == 0)
        {
            return float.NaN;
        }
        else if (values.Length == 1)
        {
            return values[0];
        }

        values.Sort();

        int mid = values.Length / 2;
        return values.Length % 2 != 0 ? values[mid] : (values[mid] + values[mid - 1]) / 2;
    }

    /// <summary>
    /// The weighted median: the smallest value whose weight, with every smaller value's, reaches half the total. It is the
    /// <c>k</c> minimising <c>sum w |v - k|</c>, which is how an L1 fit through a single scale is solved exactly
    /// (<see cref="Imaging.ContinuumSubtractor.FlattestResidualScale"/>). A three-way quickselect that carries the weights
    /// with the values, expected <c>O(n)</c>; both spans are permuted in place. NaN for no values or no positive weight.
    /// Weights must be finite and non-negative.
    /// </summary>
    public static float WeightedMedian(Span<float> values, Span<float> weights)
    {
        if (values.Length != weights.Length)
        {
            throw new ArgumentException($"{values.Length} values against {weights.Length} weights", nameof(weights));
        }
        double total = 0;
        foreach (var w in weights)
        {
            total += w;
        }
        if (values.Length == 0 || total <= 0)
        {
            return float.NaN;
        }

        var half = total / 2;
        double below = 0;
        int lo = 0, hi = values.Length - 1;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) / 2);
            var pivot = MedianOfThree(values[lo], values[mid], values[hi]);
            // [lo, lt) under the pivot, [lt, gt] equal to it, (gt, hi] over it.
            int lt = lo, i = lo, gt = hi;
            while (i <= gt)
            {
                if (values[i] < pivot)
                {
                    (values[lt], values[i]) = (values[i], values[lt]);
                    (weights[lt], weights[i]) = (weights[i], weights[lt]);
                    lt++;
                    i++;
                }
                else if (values[i] > pivot)
                {
                    (values[gt], values[i]) = (values[i], values[gt]);
                    (weights[gt], weights[i]) = (weights[i], weights[gt]);
                    gt--;
                }
                else
                {
                    i++;
                }
            }
            double under = 0, equal = 0;
            for (var k = lo; k < lt; k++)
            {
                under += weights[k];
            }
            for (var k = lt; k <= gt; k++)
            {
                equal += weights[k];
            }
            if (below + under >= half && lt > lo)
            {
                hi = lt - 1;
            }
            else if (below + under + equal >= half)
            {
                return pivot;
            }
            else
            {
                below += under + equal;
                lo = gt + 1;
            }
        }
        return values[lo];

        static float MedianOfThree(float a, float b, float c)
        {
            if (a > b)
            {
                (a, b) = (b, a);
            }
            if (b > c)
            {
                b = c;
            }
            return Math.Max(a, b);
        }
    }

    /// <summary>
    /// Returns the median without producing a fully-sorted span. Uses
    /// quickselect (nth_element style) with median-of-three pivoting: expected
    /// <c>O(n)</c> vs the <c>O(n log n)</c> of <see cref="MedianSorted(Span{float})"/>.
    /// The span may come back in another order, never sorted; callers that need a sorted
    /// span afterwards must use <see cref="MedianSorted(Span{float})"/> instead.
    /// <para>Used in <see cref="Image.AnalyseStar"/> where the median is wanted
    /// twice per call (background + MAD) on annulus buffers up to ~328 floats,
    /// without callers caring about the post-call order. Around 8x faster per
    /// median at that size based on trace samples.</para>
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static float MedianFast(Span<float> values)
    {
        var n = values.Length;
        if (n == 0) return float.NaN;
        if (n == 1) return values[0];

        var mid = n / 2;
        if (TryOfMany(values, mid, out var before, out var at))
        {
            return (n & 1) == 1 ? at : (before + at) * 0.5f;
        }
        QuickSelect(values, mid);

        // After QuickSelect(mid): values[mid] is the kth smallest (the upper
        // median for even n). For odd n that's the answer directly. For even n
        // we need the lower median too -- the max of values[0..mid), which is
        // *now* guaranteed to be <= values[mid] but unordered among themselves,
        // so a single linear scan picks the max.
        var upper = values[mid];
        if ((n & 1) == 1) return upper;

        var lower = values[0];
        for (var i = 1; i < mid; i++)
        {
            if (values[i] > lower) lower = values[i];
        }
        return (lower + upper) * 0.5f;
    }

    /// <summary>
    /// Returns the value at fractional rank <paramref name="p"/> (0..1) via
    /// quickselect -- expected <c>O(n)</c>, no full sort. The span is at most permuted
    /// in place (not sorted), so successive calls for different percentiles on
    /// the same buffer are fine. <paramref name="p"/> is clamped to [0, 1];
    /// the rank index is <c>(int)(p * (n - 1))</c> (truncated, matching a
    /// <c>sorted[(int)(p * (len - 1))]</c> lookup). Returns NaN for an empty
    /// span.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static float PercentileFast(Span<float> values, double p)
    {
        var n = values.Length;
        if (n == 0) return float.NaN;
        if (n == 1) return values[0];

        return NthSmallest(values, (int)Math.Clamp(p * (n - 1), 0, n - 1));
    }

    /// <summary>
    /// Returns the <paramref name="k"/>-th smallest value (0-based) via quickselect -- expected
    /// <c>O(n)</c>, no full sort. Exactly equivalent to <c>sorted[k]</c>: the k-th order statistic
    /// is a property of the multiset, so this is BIT-IDENTICAL to sorting and indexing, which is
    /// what makes it a safe replacement for an <see cref="System.Array.Sort(System.Array)"/>-then-index
    /// pair rather than merely a close one.
    /// <para>Prefer <see cref="MedianFast(Span{float})"/> for a median. This overload exists for
    /// callers that must preserve an existing <c>sorted[n / 2]</c> convention: for even <c>n</c> that
    /// is the UPPER median, whereas <c>MedianFast</c> averages the two middle values, so the two are
    /// not interchangeable. <see cref="Image.GetStarMaskedMedianAndMADScaledToUnit"/> is such a
    /// caller -- its median and MAD feed the stretch, so changing the convention would move every
    /// rendered pixel slightly for no stated reason.</para>
    /// <para>The span may come back in another order, but not sorted.</para>
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static float NthSmallest(Span<float> values, int k)
    {
        var n = values.Length;
        if (n == 0) return float.NaN;
        if (n == 1) return values[0];

        k = Math.Clamp(k, 0, n - 1);
        if (TryOfMany(values, k, out _, out var at))
        {
            return at;
        }
        QuickSelect(values, k);
        return values[k];
    }

    /// <summary>
    /// Median and median absolute deviation over ONE buffer, in place: selects the median,
    /// overwrites each element with its absolute deviation from it, then selects again.
    /// </summary>
    /// <remarks>
    /// <para>This shape was written out longhand in four places, and the thing worth
    /// centralising is not the six lines -- it is the CONTRACT that makes them correct. A
    /// selection permutes the buffer but loses no values, and an absolute deviation is computed
    /// per element independently of order, so the second selection sees the right multiset
    /// without a second buffer. Two of the four call sites carried a comment explaining that,
    /// which is a good sign it is not obvious; a third
    /// (<see cref="Image.GetStarMaskedMedianAndMADScaledToUnit"/>) had missed it and allocated a
    /// second 6 MB array per channel, and a fourth (the plate solver's residual clip) had missed
    /// it differently and recomputed every residual from source in a second pass.</para>
    /// <para>The deviation pass is vectorised here, so sharing it is faster than the scalar
    /// copies it replaces rather than merely tidier. <c>Vector.Abs</c> clears a sign bit and
    /// rounds nothing, so the result is bit-identical to the scalar form.</para>
    /// <para>The buffer is left holding deviations, not the input values.</para>
    /// </remarks>
    public static (float Median, float Mad) MedianAndMad(Span<float> values)
    {
        var median = MedianFast(values);
        AbsoluteDeviationsInPlace(values, median);
        return (median, MedianFast(values));
    }

    /// <summary>
    /// Tukey's biweight mean: the mean of the values, each counting less the further it stands from their median and not at all from 4.685
    /// robust sigmas on. Nearly the plain mean's where the values are only noise (95 percent of its efficiency on Gaussian samples, where a median has
    /// 64), as good as blind to a few that are not, and without a step where one of them crosses a threshold, which a clip has. Where over half of them
    /// agree to the last bit it is what they say. NaN for no values.
    /// </summary>
    /// <remarks>
    /// The median and the deviation only say where to start and how wide to reach. Four steps from there leave a thousandth of what the start was off
    /// by, each keeping a sixth of it.
    /// </remarks>
    /// <param name="values">The values, all finite; left as they are.</param>
    /// <param name="scratch">At least as long as <paramref name="values"/>; overwritten.</param>
    public static float BiweightMean(ReadOnlySpan<float> values, Span<float> scratch)
    {
        if (values.IsEmpty)
        {
            return float.NaN;
        }

        var copy = scratch[..values.Length];
        values.CopyTo(copy);
        var (median, mad) = MedianAndMad(copy);
        if (!(mad > 0))
        {
            return median;
        }

        var perReach = 1.0 / (BiweightReach * (1.4826 * mad));
        double centre = median;
        for (var step = 0; step < 4; step++)
        {
            double sum = 0, total = 0;
            for (var i = 0; i < values.Length; i++)
            {
                var deviation = values[i] - centre;
                var u = deviation * perReach;
                var inside = 1.0 - (u * u);
                if (inside > 0)
                {
                    var weight = inside * inside;
                    sum += weight * deviation;
                    total += weight;
                }
            }
            if (!(total > 0))
            {
                break;
            }
            centre += sum / total;
        }
        return (float)centre;
    }

    /// <summary>How many robust sigmas from the centre a biweight stops counting a value: 95 percent of the plain mean's efficiency on Gaussian
    /// samples.</summary>
    internal const double BiweightReach = 4.685;

    /// <summary>
    /// The median of <paramref name="values"/> (overwritten) and their robust sigma, 1.4826 times the median absolute deviation. Where that is 0,
    /// over half of them being one value, they are the counts of a sensor quieter than its own step: the nearest other value is a step away, and
    /// noise that leaves over half of them on one count is under 0.74 of a step. 0 where all of them are one value.
    /// </summary>
    internal static (float Median, double Sigma) RobustSigma(Span<float> values)
    {
        var (median, mad) = MedianAndMad(values);
        return (median, SigmaOf(values, mad));
    }

    /// <summary>
    /// <see cref="RobustSigma"/> to the bit, sooner where it is known about what it comes to: the median is looked for near <paramref name="median"/> and the deviation near
    /// <paramref name="mad"/> (<see cref="MedianNear"/>), <paramref name="reach"/> robust sigmas to either side. NaN for either, where nobody knows.
    /// </summary>
    /// <param name="values">The values, none of them NaN; overwritten.</param>
    /// <param name="median">About where their median lies.</param>
    /// <param name="mad">About how far from it half of them lie.</param>
    /// <param name="reach">How far from there to look.</param>
    /// <param name="scratch">At least as long as <paramref name="values"/>; overwritten.</param>
    internal static (float Median, float Mad, double Sigma) RobustSigmaNear(Span<float> values, float median, float mad, float reach, Span<float> scratch)
    {
        median = MedianNear(values, median, reach * 1.4826f * mad, scratch);
        AbsoluteDeviationsInPlace(values, median);
        (mad, var sigma) = SigmaNear(values, mad, reach, scratch);
        return (median, mad, sigma);
    }

    /// <summary>
    /// The robust sigma (<see cref="RobustSigma"/>) of values that lie so far from where they belong, and the middle one of <paramref name="deviations"/>, which is looked for near
    /// <paramref name="mad"/> (<see cref="MedianNear"/>), <paramref name="reach"/> robust sigmas to either side.
    /// </summary>
    /// <param name="deviations">How far each value lies from there, to either side, none of them NaN; may come back in another order.</param>
    /// <param name="mad">About how far half of them lie; NaN where nobody knows.</param>
    /// <param name="reach">How far from there to look.</param>
    /// <param name="scratch">At least as long as <paramref name="deviations"/>; overwritten.</param>
    internal static (float Mad, double Sigma) SigmaNear(Span<float> deviations, float mad, float reach, Span<float> scratch)
    {
        // The deviations lie closer together than the values do, two of them for each one.
        mad = MedianNear(deviations, mad, 0.6f * reach * mad, scratch);
        return (mad, SigmaOf(deviations, mad));
    }

    /// <summary>
    /// <see cref="MedianFast(Span{float})"/> to the bit, sooner where the median lies within <paramref name="reach"/> of <paramref name="near"/>: one way through the values counts those
    /// below that and picks out those in it, a tenth of them say, and the middle one is looked for among these only. Where it proves to lie elsewhere, their numbers say about where, and it is
    /// looked for there once more. Where it is not there either, or one of the two numbers is NaN, it is <see cref="MedianFast(Span{float})"/> itself, so what the caller expects never decides what comes out.
    /// </summary>
    /// <remarks>No branch depends on a value but the last of each round: a processor that guesses which of a few hundred values lie near the median is wrong for nearly all of those that
    /// do, and that was most of the time. The picked ones are put together four at a time by a table, and the middle one is found by counting (<see cref="OfRank"/>).</remarks>
    /// <param name="values">The values, none of them NaN; may come back in another order.</param>
    /// <param name="near">About where the median lies.</param>
    /// <param name="reach">How far from there to look.</param>
    /// <param name="scratch">At least as long as <paramref name="values"/>; overwritten.</param>
    internal static float MedianNear(Span<float> values, float near, float reach, Span<float> scratch)
        => !TryNear(values, values.Length / 2, near, reach, scratch, out var before, out var at) ? MedianFast(values) : (values.Length & 1) == 0 ? (before + at) * 0.5f : at;

    /// <summary>The same for the value of any one rank, which <see cref="NthSmallest(Span{float}, int)"/> gives.</summary>
    /// <param name="values">The values, none of them NaN; may come back in another order.</param>
    /// <param name="k">Which one, from 0 for the smallest.</param>
    /// <param name="near">About where it lies.</param>
    /// <param name="reach">How far from there to look.</param>
    /// <param name="scratch">At least as long as <paramref name="values"/>; overwritten.</param>
    internal static float NthNear(Span<float> values, int k, float near, float reach, Span<float> scratch)
        => TryNear(values, k, near, reach, scratch, out _, out var at) ? at : NthSmallest(values, k);

    // The one of a rank and the one before it, where both of them lie within reach, or where the first look says that they do.
    internal static bool TryNear(ReadOnlySpan<float> values, int k, float near, float reach, Span<float> scratch, out float before, out float at)
    {
        // From so few values between the limits nobody can tell how close they lie, and from so far off it is another matter how they lie there.
        const int Few = 16;
        const float Far = 6f;
        for (var look = 0; look < 2; look++)
        {
            var (from, to) = (near - reach, near + reach);
            var inside = PickBetween(values, from, to, scratch, out var below);
            var rank = k - below;
            if (rank >= 1 && rank < inside)
            {
                (before, at) = OfRank(scratch[..inside], rank, from, to);
                return true;
            }
            // So many lie between it and the nearer limit, and if they lie there as close as within the limits, it is so far off. They do not quite, so the second look is a third as wide as that.
            var off = 2f * reach * (rank < 1 ? 1 - rank : 1 + rank - inside) / inside;
            if (inside < Few || !(off <= Far * reach))
            {
                break;
            }
            near = rank < 1 ? from - off : to + off;
            reach = (off / 3f) + (Few * reach / inside);
        }
        (before, at) = (float.NaN, float.NaN);
        return false;
    }

    // Puts the values from the one limit to the other side by side; how many they are, and how many lie below.
    private static int PickBetween(ReadOnlySpan<float> values, float from, float to, Span<float> scratch, out int below)
    {
        var (low, high) = (Vector128.Create(from), Vector128.Create(to));
        ref var picked = ref MemoryMarshal.GetReference(scratch[..values.Length]);
        ref var together = ref MemoryMarshal.GetReference(Together);
        var under = Vector128<int>.Zero;
        int inside = 0, i = 0;
        for (; i <= values.Length - Vector128<float>.Count; i += Vector128<float>.Count)
        {
            var four = Vector128.Create(values[i..]);
            under -= Vector128.LessThan(four, low).AsInt32();
            var hits = (Vector128.GreaterThanOrEqual(four, low) & Vector128.LessThanOrEqual(four, high)).ExtractMostSignificantBits();
            // All four are written, and the next four over those that were not picked.
            Vector128.ShuffleNative(four.AsByte(), Vector128.LoadUnsafe(ref together, hits * 16)).AsSingle().StoreUnsafe(ref picked, (nuint)inside);
            inside += BitOperations.PopCount(hits);
        }
        below = Vector128.Sum(under);
        for (; i < values.Length; i++)
        {
            if (values[i] < from)
            {
                below++;
            }
            else if (values[i] <= to)
            {
                scratch[inside++] = values[i];
            }
        }
        return inside;
    }

    /// <summary>
    /// The value that so many of <paramref name="some"/> lie under, and the one before it: a limit is moved until <paramref name="rank"/> of them lie under it, each time to
    /// where that many would if they lay evenly. Two or three rounds do for the few that are left of a block's photosites.
    /// </summary>
    /// <param name="some">The values, none of them NaN.</param>
    /// <param name="rank">How many lie under the one that is asked for; 1 at the least.</param>
    /// <param name="from">No value lies under this.</param>
    /// <param name="to">And none over this.</param>
    internal static (float Before, float At) OfRank(ReadOnlySpan<float> some, int rank, float from, float to)
    {
        var (lowest, highest) = (Vector256.Create(float.NegativeInfinity), Vector256.Create(float.PositiveInfinity));
        // The last few with nothing beside them, over every limit.
        Span<float> last = stackalloc float[Vector256<float>.Count];
        last.Fill(float.PositiveInfinity);
        var eights = MemoryMarshal.Cast<float, Vector256<float>>(some);
        some[(eights.Length * Vector256<float>.Count)..].CopyTo(last);
        var rest = Vector256.Create<float>(last);

        // The limit lies from the one to the other, about so many values lie under each, and with every round they come closer together.
        var (lowAt, highAt, lowCount, highCount) = (from, to, 0, some.Length);
        while (true)
        {
            var limit = Math.Clamp(lowAt + ((highAt - lowAt) * (rank - lowCount + 0.5f) / (highCount - lowCount + 1)), lowAt, highAt);
            var bar = Vector256.Create(limit);
            var isUnder = Vector256.LessThan(rest, bar);
            var count = -isUnder.AsInt32();
            var under = Vector256.ConditionalSelect(isUnder, rest, lowest);
            var over = Vector256.ConditionalSelect(isUnder, highest, rest);
            foreach (var eight in eights)
            {
                isUnder = Vector256.LessThan(eight, bar);
                count -= isUnder.AsInt32();
                under = Vector256.MaxNative(under, Vector256.ConditionalSelect(isUnder, eight, lowest));
                over = Vector256.MinNative(over, Vector256.ConditionalSelect(isUnder, highest, eight));
            }
            var number = Vector256.Sum(count);
            if (number == rank)
            {
                return (Most(under), Least(over));
            }
            // One more under it at the least, with all that are like that one; or one fewer.
            var next = number < rank ? Least(over) : Most(under);
            if (number < rank)
            {
                (lowAt, lowCount) = (MathF.BitIncrement(next), number + 1);
            }
            else
            {
                (highAt, highCount) = (next, number - 1);
            }
            if (lowAt > highAt)
            {
                // Those between the two are all alike, and both ranks are among them.
                return (next, next);
            }
        }

        static float Most(Vector256<float> eight)
        {
            var four = Vector128.MaxNative(eight.GetLower(), eight.GetUpper());
            return MathF.Max(MathF.Max(four[0], four[1]), MathF.Max(four[2], four[3]));
        }

        static float Least(Vector256<float> eight)
        {
            var four = Vector128.MinNative(eight.GetLower(), eight.GetUpper());
            return MathF.Min(MathF.Min(four[0], four[1]), MathF.Min(four[2], four[3]));
        }
    }

    // For each of the 16 ways that four values can be asked for or not, where the bytes of those that are come from, one value after the other; what follows them is not read.
    internal static ReadOnlySpan<byte> Together =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 1, 2, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        4, 5, 6, 7, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 1, 2, 3, 4, 5, 6, 7, 0, 0, 0, 0, 0, 0, 0, 0,
        8, 9, 10, 11, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 1, 2, 3, 8, 9, 10, 11, 0, 0, 0, 0, 0, 0, 0, 0,
        4, 5, 6, 7, 8, 9, 10, 11, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 0, 0, 0, 0,
        12, 13, 14, 15, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 1, 2, 3, 12, 13, 14, 15, 0, 0, 0, 0, 0, 0, 0, 0,
        4, 5, 6, 7, 12, 13, 14, 15, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 1, 2, 3, 4, 5, 6, 7, 12, 13, 14, 15, 0, 0, 0, 0,
        8, 9, 10, 11, 12, 13, 14, 15, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 1, 2, 3, 8, 9, 10, 11, 12, 13, 14, 15, 0, 0, 0, 0,
        4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 0, 0, 0, 0,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
    ];

    /// <summary>
    /// <see cref="MedianAndMad(Span{float})"/> to the bit, and the values are still there after it: looked for near <paramref name="median"/> and <paramref name="mad"/>
    /// (<see cref="MedianNear"/>), <paramref name="reach"/> robust sigmas to either side. NaN for either, where nobody knows.
    /// </summary>
    /// <param name="values">The values, none of them NaN; may come back in another order.</param>
    /// <param name="median">About where their median lies.</param>
    /// <param name="mad">About how far from it half of them lie.</param>
    /// <param name="reach">How far from there to look.</param>
    /// <param name="scratch">At least twice as long as <paramref name="values"/>; overwritten.</param>
    internal static (float Median, float Mad) MedianAndMadNear(Span<float> values, float median, float mad, float reach, Span<float> scratch)
    {
        median = MedianNear(values, median, reach * MAD_TO_SD * mad, scratch);
        return (median, MadNear(values, median, mad, reach, scratch));
    }

    /// <summary>The second of the two alone, for values whose median is known.</summary>
    internal static float MadNear(ReadOnlySpan<float> values, float median, float mad, float reach, Span<float> scratch)
    {
        var deviations = scratch[..values.Length];
        Deviations(values, median, deviations);
        // The deviations lie closer together than the values do, two of them for each one.
        return MedianNear(deviations, mad, 0.6f * reach * mad, scratch.Slice(values.Length, values.Length));
    }

    /// <summary>The robust sigma of values that lie <paramref name="deviations"/> from their median, half of them within <paramref name="mad"/> (<see cref="RobustSigma"/>).</summary>
    private static double SigmaOf(ReadOnlySpan<float> deviations, float mad)
    {
        if (mad > 0)
        {
            return 1.4826 * mad;
        }
        var step = float.PositiveInfinity;
        foreach (var deviation in deviations)
        {
            if (deviation > 0 && deviation < step)
            {
                step = deviation;
            }
        }
        return float.IsPositiveInfinity(step) ? 0 : 0.74 * step;
    }

    /// <summary>
    /// As <see cref="MedianAndMad(Span{float})"/> but using the <c>sorted[n / 2]</c> convention
    /// for both selections -- the UPPER of the two middle values when <paramref name="values"/>
    /// has an even length, where <see cref="MedianFast(Span{float})"/> averages them.
    /// </summary>
    /// <remarks>
    /// Exists because <see cref="Image.GetStarMaskedMedianAndMADScaledToUnit"/> feeds the stretch
    /// and must not silently change convention. The two are a named pair rather than one method
    /// with a flag because the difference is a statistical definition, not a mode: it is exactly
    /// the distinction that no real image can reveal (a quantised background ties the two middle
    /// samples, so swapping them leaves every fixture assertion green -- measured, see
    /// <c>NthSmallestTests</c>), which is why it has to be legible at the call site.
    /// </remarks>
    public static (float Median, float Mad) UpperMedianAndMad(Span<float> values)
    {
        var k = values.Length / 2;
        var median = NthSmallest(values, k);
        AbsoluteDeviationsInPlace(values, median);
        return (median, NthSmallest(values, k));
    }

    /// <summary>
    /// Double-precision counterpart to <see cref="NthSmallest(Span{float}, int)"/>: the
    /// <paramref name="k"/>-th smallest value (0-based), bit-identical to <c>sorted[k]</c>.
    /// <para>Exists for the same reason the float overload does. A caller that reads ONE rank off a
    /// <c>double[]</c> otherwise has only <see cref="MedianFast(Span{double})"/>, which averages
    /// the two middle values on an even count, so it cannot preserve an existing
    /// <c>sorted[n / 2]</c> convention.</para>
    /// <para>The span is permuted in place but not sorted.</para>
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static double NthSmallest(Span<double> values, int k)
    {
        var n = values.Length;
        if (n == 0) return double.NaN;
        if (n == 1) return values[0];

        k = Math.Clamp(k, 0, n - 1);
        QuickSelect(values, k);
        return values[k];
    }

    /// <summary>
    /// Spearman's rank correlation of two series of equal length: Pearson's correlation of their ranks, a tie taking the mean of
    /// the ranks it spans. NaN for fewer than three pairs, or a series that does not vary.
    /// </summary>
    public static double Spearman(ReadOnlySpan<double> a, ReadOnlySpan<double> b)
    {
        if (a.Length != b.Length)
        {
            throw new ArgumentException("The two series must be of equal length.", nameof(b));
        }
        if (a.Length < 3)
        {
            return double.NaN;
        }
        var (ra, rb) = (Ranks(a), Ranks(b));
        var mean = (a.Length - 1) / 2.0;
        double ab = 0, aa = 0, bb = 0;
        for (var i = 0; i < ra.Length; i++)
        {
            ab += (ra[i] - mean) * (rb[i] - mean);
            aa += (ra[i] - mean) * (ra[i] - mean);
            bb += (rb[i] - mean) * (rb[i] - mean);
        }
        return aa > 0 && bb > 0 ? ab / Math.Sqrt(aa * bb) : double.NaN;
    }

    // Each value's rank from zero, a tie the mean of the ranks it spans.
    private static double[] Ranks(ReadOnlySpan<double> values)
    {
        var order = new int[values.Length];
        for (var i = 0; i < order.Length; i++)
        {
            order[i] = i;
        }
        var keys = values.ToArray();
        Array.Sort(keys, order);
        var ranks = new double[values.Length];
        for (var i = 0; i < order.Length;)
        {
            var j = i;
            while (j + 1 < order.Length && keys[j + 1] == keys[i])
            {
                j++;
            }
            for (var k = i; k <= j; k++)
            {
                ranks[order[k]] = (i + j) / 2.0;
            }
            i = j + 1;
        }
        return ranks;
    }

    /// <summary>Double-precision counterpart to <see cref="MedianAndMad(Span{float})"/>.</summary>
    public static (double Median, double Mad) MedianAndMad(Span<double> values)
    {
        var median = MedianFast(values);
        AbsoluteDeviationsInPlace(values, median);
        return (median, MedianFast(values));
    }


    /// <summary>
    /// Copies the non-NaN values of <paramref name="source"/> into <paramref name="destination"/>,
    /// packed from index 0, and returns how many were written.
    /// </summary>
    /// <remarks>
    /// <para><b>"Finite" in the name is not what it does: infinities are KEPT.</b> Only NaN has to go
    /// (see below); a median ranks an infinity like any other bright outlier, such as the 1e9 spike a
    /// flat's epsilon floor makes. The name has misled a review into claiming a finite-only filter, so
    /// read this before changing either this or a traversal that is meant to agree with it
    /// (<c>Normalizer.ComputeCfaStats</c>, pinned by <c>NormalizerCfaTests</c>).</para>
    /// <para>Compacting before a selection is not optional, it is a precondition: quickselect
    /// partitions with <c>&lt;</c> and <c>&gt;</c>, both of which are FALSE against NaN, so a NaN
    /// left in the buffer lands in an unpredictable partition position and the answer depends on
    /// the input permutation. Warped frames carry large NaN edge regions by construction, so this
    /// is the normal case on the stacking path rather than a defensive check.</para>
    /// <para>Scalar on purpose. <c>Vector&lt;float&gt;.Min</c> returns NaN-poisoned results if any
    /// lane is NaN, and a vectorised COMPACTION needs a compress/shuffle per block, which is more
    /// machinery than the surrounding selection cost justifies.</para>
    /// </remarks>
    public static int CompactFinite(ReadOnlySpan<float> source, Span<float> destination)
    {
        var n = 0;
        for (var i = 0; i < source.Length; i++)
        {
            var v = source[i];
            if (!float.IsNaN(v))
            {
                destination[n++] = v;
            }
        }
        return n;
    }

    /// <summary>
    /// As <see cref="CompactFinite(ReadOnlySpan{float}, Span{float})"/>, and additionally reports
    /// the smallest value written. <paramref name="min"/> is
    /// <see cref="float.PositiveInfinity"/> when nothing was -- the caller chooses what an
    /// all-NaN input should mean, rather than having a sentinel baked in here.
    /// </summary>
    /// <remarks>
    /// The pairing is the point: a min and a compaction each need one <c>IsNaN</c> test per
    /// element, so taking them together halves the traversals. <c>Normalizer.ComputeStats</c> ran
    /// them as separate passes over the same pixels, once per channel per warped frame.
    /// </remarks>
    public static int CompactFinite(ReadOnlySpan<float> source, Span<float> destination, out float min)
    {
        var m = float.PositiveInfinity;
        var n = 0;
        for (var i = 0; i < source.Length; i++)
        {
            var v = source[i];
            if (!float.IsNaN(v))
            {
                destination[n++] = v;
                if (v < m) { m = v; }
            }
        }
        min = m;
        return n;
    }

    /// <summary>
    /// Overwrites each element with its absolute deviation from <paramref name="centre"/>. One
    /// pass, vectorised in the same shape as <c>Normalizer.NormalizeVec</c>.
    /// </summary>
    private static void AbsoluteDeviationsInPlace(Span<float> values, float centre) => Deviations(values, centre, values);

    /// <summary>How far each value lies from <paramref name="centre"/>, into <paramref name="deviations"/>, which may be the values' own span.</summary>
    internal static void Deviations(ReadOnlySpan<float> values, float centre, Span<float> deviations)
    {
        var width = Vector<float>.Count;
        var centreVec = new Vector<float>(centre);
        var i = 0;
        for (; i <= values.Length - width; i += width)
        {
            Vector.Abs(new Vector<float>(values[i..]) - centreVec).CopyTo(deviations[i..]);
        }
        for (; i < values.Length; i++)
        {
            deviations[i] = MathF.Abs(values[i] - centre);
        }
    }

    /// <summary>Double-precision counterpart to the above.</summary>
    private static void AbsoluteDeviationsInPlace(Span<double> values, double centre)
    {
        var width = Vector<double>.Count;
        var centreVec = new Vector<double>(centre);
        var i = 0;
        for (; i <= values.Length - width; i += width)
        {
            Vector.Abs(new Vector<double>(values[i..]) - centreVec).CopyTo(values[i..]);
        }
        for (; i < values.Length; i++)
        {
            values[i] = Math.Abs(values[i] - centre);
        }
    }

    /// <summary>
    /// Double-precision counterpart to <see cref="MedianFast(Span{float})"/>.
    /// Same algorithm, same trade-offs.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static double MedianFast(Span<double> values)
    {
        var n = values.Length;
        if (n == 0) return double.NaN;
        if (n == 1) return values[0];

        var mid = n / 2;
        QuickSelect(values, mid);

        var upper = values[mid];
        if ((n & 1) == 1) return upper;

        var lower = values[0];
        for (var i = 1; i < mid; i++)
        {
            if (values[i] > lower) lower = values[i];
        }
        return (lower + upper) * 0.5;
    }

    /// <summary>
    /// In-place partial sort: after this call, <c>values[k]</c> holds the
    /// (k+1)-th smallest element and all elements at indices &lt; k are &lt;=
    /// it (in arbitrary order), all at indices &gt; k are &gt;= it.
    /// Median-of-three pivot keeps the expected-case bound tight; the
    /// iterative shape avoids stack growth on adversarial inputs.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void QuickSelect(Span<float> v, int k)
    {
        int lo = 0, hi = v.Length - 1;
        while (lo < hi)
        {
            // Median-of-three pivot: sort lo/mid/hi, then use mid as pivot.
            // Robust against already-sorted / reverse-sorted / many-equal
            // inputs that would otherwise give O(n^2) with a fixed pivot.
            int m = lo + ((hi - lo) >> 1);
            if (v[lo] > v[hi]) (v[lo], v[hi]) = (v[hi], v[lo]);
            if (v[m] > v[hi]) (v[m], v[hi]) = (v[hi], v[m]);
            if (v[lo] > v[m]) (v[lo], v[m]) = (v[m], v[lo]);
            var pivot = v[m];

            // Hoare partition. Sentinel guards: v[lo] <= pivot <= v[hi] after
            // median-of-three so the inner while loops can't run off either end.
            int i = lo - 1, j = hi + 1;
            while (true)
            {
                while (v[++i] < pivot) { }
                while (v[--j] > pivot) { }
                if (i >= j) break;
                (v[i], v[j]) = (v[j], v[i]);
            }
            // After partition: v[lo..j] <= pivot, v[j+1..hi] >= pivot.
            if (k <= j) hi = j;
            else lo = j + 1;
        }
    }

    /// <summary>Double-precision partial sort; see <see cref="QuickSelect(Span{float}, int)"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void QuickSelect(Span<double> v, int k)
    {
        int lo = 0, hi = v.Length - 1;
        while (lo < hi)
        {
            int m = lo + ((hi - lo) >> 1);
            if (v[lo] > v[hi]) (v[lo], v[hi]) = (v[hi], v[lo]);
            if (v[m] > v[hi]) (v[m], v[hi]) = (v[hi], v[m]);
            if (v[lo] > v[m]) (v[lo], v[m]) = (v[m], v[lo]);
            var pivot = v[m];

            int i = lo - 1, j = hi + 1;
            while (true)
            {
                while (v[++i] < pivot) { }
                while (v[--j] > pivot) { }
                if (i >= j) break;
                (v[i], v[j]) = (v[j], v[i]);
            }
            if (k <= j) hi = j;
            else lo = j + 1;
        }
    }

    /// <summary>
    /// Double-precision <see cref="MedianSorted(Span{float})"/>. Sorts in place;
    /// returns <see cref="double.NaN"/> for an empty span. Used where samples
    /// are radians and float quantisation would coarsen the readout below an
    /// arcmin target. Pure median callers should prefer
    /// <see cref="MedianFast(Span{double})"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static double MedianSorted(Span<double> values)
    {
        if (values.Length == 0)
        {
            return double.NaN;
        }
        else if (values.Length == 1)
        {
            return values[0];
        }

        values.Sort();

        int mid = values.Length / 2;
        return (values.Length & 1) != 0 ? values[mid] : 0.5 * (values[mid] + values[mid - 1]);
    }

    /// <summary>
    /// Calculates the average of <paramref name="values"/>, using <see cref="SumD(Span{float})"/> for summation.
    /// returns <see cref="float.NaN" /> if array is empty or null.
    /// </summary>
    /// <param name="values">values</param>
    /// <returns>average value if any or NaN</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static float Average(ReadOnlySpan<float> values) => (float)(SumD(values) / values.Length);

    /// <summary>
    /// Calculates the sum of <paramref name="values"/>, using <see langword="double"/> to preserve precision.
    /// returns <see cref="float.NaN" /> if array is empty or null.
    /// </summary>
    /// <param name="values">values</param>
    /// <returns>average value if any or NaN</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static double SumD(ReadOnlySpan<float> values)
    {
        if (values.Length == 0)
        {
            return float.NaN;
        }

        return TensorPrimitives.Sum(values);
    }

    /// <summary>
    /// Calculates the GCD of the concatenated list first + rest (rest is copied).
    /// </summary>
    /// <param name="first">first item</param>
    /// <param name="rest">rest items</param>
    /// <returns>GCD of all values</returns>
    public static uint GCD(int first, params int[] rest) => GCDNoCopy([first, .. rest]);

    /// <summary>
    /// Makes a copy of values and calculates the GCD.
    /// </summary>
    /// <param name="values">Values to calculate GCD from.</param>
    /// <returns>GCD</returns>
    /// <exception cref="ArgumentException">if <paramref name="values"/> span is empty</exception>
    public static uint GCD(in ReadOnlySpan<int> values)
    {
        var len = values.Length;
        Span<int> copy = len < 128 ? stackalloc int[len] : new int[len];
        values.CopyTo(copy);

        return GCDNoCopy(copy);
    }

    /// <summary>
    /// Warning: Overwrites values so input values are lost on exit.
    /// </summary>
    /// <param name="values">Values to calculate GCD from.</param>
    /// <returns>GCD</returns>
    /// <exception cref="ArgumentException">if <paramref name="values"/> span is empty</exception>
    internal static uint GCDNoCopy(Span<int> values)
    {
        if (values.Length > 1)
        {
            do
            {
                values.Sort((a, b) => Math.Abs(b).CompareTo(Math.Abs(a)));

                if (values[1] != 0)
                {
                    values[0] %= values[1];
                }
                else
                {
                    return (uint)Math.Abs(values[0]);
                }
            }
            while (true);
        }
        else if (values.Length == 1)
        {
            return (uint)Math.Abs(values[0]);
        }
        else
        {
            throw new ArgumentException("Must provide at least one value", nameof(values));
        }
    }

    public static ulong LCM(int first, params int[] rest) => LCM([first, .. rest]);

    public static ulong LCM(Span<int> values) => LCM(GCD(values), values);

    internal static ulong LCM(uint gcd, in Span<int> values)
    {
        if (gcd == 0)
        {
            foreach (var value in values)
            {
                if (value == 0)
                {
                    return 0;
                }
            }
            throw new ArgumentException("A GCD of 0 was provided but no value 0", nameof(gcd));
        }
        else if (values.Length >= 1)
        {
            // TODO: there must be a faster way to multiply all values in an array/span?
            var prod = 1L;
            for (var i = 0; i < values.Length; i++)
            {
                prod *= values[i];
            }
            return (ulong)Math.Abs(prod) / gcd;
        }
        else
        {
            throw new ArgumentException("Must provide at least one value", nameof(values));
        }
    }
}
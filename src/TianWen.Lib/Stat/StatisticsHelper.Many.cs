using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TianWen.Lib.Stat;

public static partial class StatisticsHelper
{
    // From so many values on it is worth asking a sample of them first; and they are looked through in blocks of so many, before each of which there has to be room for all of it.
    internal const int FewestToSample = 1024;
    private const int PickBlock = 512;

    /// <summary>
    /// The value of rank <paramref name="k"/> among many, and the one before it, without moving any of them: a small sample in its order says between which two it lies, one way through them all
    /// counts those below and picks out those between, a sixth of them or so, and among these it is found by counting (<see cref="OfRank"/>). It is what a selection finds, for the k-th of a set
    /// is one value however it is looked for; the sample says only where to look.
    /// </summary>
    /// <remarks>
    /// A selection moves values to either side of a pivot, and a processor guesses wrong for half of them: 7 us for 1,024 values, 28 for 4,096 and 6.7 ms for a million, where this takes 3.3, 5.6
    /// and 0.6 (one core of a laptop, Snapdragon X, 2026-12-31).
    /// </remarks>
    /// <param name="values">The values.</param>
    /// <param name="k">Which one, from 0 for the smallest.</param>
    /// <param name="before">The one of rank <paramref name="k"/> - 1.</param>
    /// <param name="at">The one of rank <paramref name="k"/>.</param>
    /// <returns>False where they are few, one of them is no number, or the sample misled: then it has to be looked for otherwise.</returns>
    internal static bool TryOfMany(ReadOnlySpan<float> values, int k, out float before, out float at)
    {
        (before, at) = (float.NaN, float.NaN);
        var n = values.Length;
        if (n < FewestToSample || k < 1 || k >= n || !Vector128.IsHardwareAccelerated)
        {
            return false;
        }

        // Evenly from all over them.
        Span<float> sample = stackalloc float[n < 1 << 14 ? 128 : n < 1 << 18 ? 512 : 1024];
        for (var i = 0; i < sample.Length; i++)
        {
            sample[i] = values[(int)((long)i * n / sample.Length)];
        }
        sample.Sort();

        // About which rank it has in the sample, and four times as far to either side as that is off by chance.
        var share = (k + 0.5) / n;
        var reach = 1.0 + (4.0 * Math.Sqrt(sample.Length * share * (1.0 - share)));
        var (first, last) = ((int)Math.Floor((share * sample.Length) - reach), (int)Math.Ceiling((share * sample.Length) + reach));
        var (from, to) = (first < 0 ? float.NegativeInfinity : sample[first], last >= sample.Length ? float.PositiveInfinity : sample[last]);

        // Room for half as many again as lie between those two if the sample is right.
        using var rented = ArrayPoolHelper.Rent<float>((int)Math.Min(n, 3.0 * reach / sample.Length * n) + PickBlock + Vector128<float>.Count);
        if (!TryPick(values, from, to, rented.AsSpan(), out var below, out var inside) || k - below < 1 || k - below >= inside)
        {
            return false;
        }
        var picked = rented.AsSpan()[..inside];
        if (first < 0 || last >= sample.Length)
        {
            // Of what has no limit on one side, the picked ones themselves say where it ends.
            (from, to) = (float.PositiveInfinity, float.NegativeInfinity);
            foreach (var value in picked)
            {
                (from, to) = (MathF.Min(from, value), MathF.Max(to, value));
            }
        }
        if (!float.IsFinite(from) || !float.IsFinite(to))
        {
            return false;
        }
        (before, at) = OfRank(picked, k - below, from, to);
        return true;
    }

    /// <summary>Picks out the values from the one limit to the other, and counts those below. False where there is no room for them, or one of the values is no number.</summary>
    private static bool TryPick(ReadOnlySpan<float> values, float from, float to, Span<float> picked, out int below, out int inside)
    {
        (below, inside) = (0, 0);
        var (low, high) = (Vector128.Create(from), Vector128.Create(to));
        ref var room = ref MemoryMarshal.GetReference(picked);
        ref var together = ref MemoryMarshal.GetReference(Together);
        var under = Vector128<int>.Zero;
        var i = 0;
        while (i + Vector128<float>.Count <= values.Length)
        {
            if (inside + PickBlock + Vector128<float>.Count > picked.Length)
            {
                return false;
            }
            for (var end = Math.Min(i + PickBlock, values.Length - Vector128<float>.Count + 1); i < end; i += Vector128<float>.Count)
            {
                var four = Vector128.Create(values[i..]);
                var isUnder = Vector128.LessThan(four, low);
                under -= isUnder.AsInt32();
                // What is no number is on neither side of a limit, and is picked too.
                var hits = (~(isUnder | Vector128.GreaterThan(four, high))).ExtractMostSignificantBits();
                Vector128.ShuffleNative(four.AsByte(), Vector128.LoadUnsafe(ref together, hits * 16)).AsSingle().StoreUnsafe(ref room, (nuint)inside);
                inside += BitOperations.PopCount(hits);
            }
        }
        below = Vector128.Sum(under);
        for (; i < values.Length; i++)
        {
            if (values[i] < from)
            {
                below++;
            }
            else if (!(values[i] > to))
            {
                picked[inside++] = values[i];
            }
        }
        foreach (var value in picked[..inside])
        {
            if (float.IsNaN(value))
            {
                return false;
            }
        }
        return true;
    }
}

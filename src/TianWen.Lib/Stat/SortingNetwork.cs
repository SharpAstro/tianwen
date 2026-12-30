using System;
using System.Collections.Generic;
using System.Numerics;

namespace TianWen.Lib.Stat;

/// <summary>
/// Which places of a list are to be compared, and exchanged where they stand the wrong way round, so that any so many values come out sorted: always the same pairs, whatever the values are. So a processor
/// takes each pair for as many lists at once as it has lanes, by one minimum and one maximum and without a guess, where a sort guesses at every comparison.
/// </summary>
/// <remarks>Batcher's merge exchange (Knuth, The Art of Computer Programming 3, algorithm 5.2.2 M).</remarks>
internal static class SortingNetwork
{
    /// <summary>The pairs that sort <paramref name="count"/> values, in the order in which they are taken.</summary>
    public static (int Low, int High)[] Whole(int count) => [.. MergeExchange(count)];

    /// <summary>Those of them that the values at the <paramref name="places"/> depend on: these come out as sorting puts them, the others somehow.</summary>
    public static (int Low, int High)[] For(int count, params ReadOnlySpan<int> places)
    {
        var asked = new bool[count];
        foreach (var place in places)
        {
            asked[place] = true;
        }

        // From the last pair back to the first: one counts if a pair after it asks for either of its two, or a place does.
        var pairs = MergeExchange(count);
        var kept = new Stack<(int Low, int High)>();
        for (var i = pairs.Count - 1; i >= 0; i--)
        {
            var (low, high) = pairs[i];
            if (asked[low] || asked[high])
            {
                (asked[low], asked[high]) = (true, true);
                kept.Push(pairs[i]);
            }
        }
        return [.. kept];
    }

    private static List<(int Low, int High)> MergeExchange(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        var pairs = new List<(int Low, int High)>();
        var top = (int)(BitOperations.RoundUpToPowerOf2((uint)count) / 2);
        for (var p = top; p > 0; p /= 2)
        {
            for (var (q, r, d) = (top, 0, p); ; (d, q, r) = (q - p, q / 2, p))
            {
                for (var i = 0; i < count - d; i++)
                {
                    if ((i & p) == r)
                    {
                        pairs.Add((i, i + d));
                    }
                }
                if (q == p)
                {
                    break;
                }
            }
        }
        return pairs;
    }
}

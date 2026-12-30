using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.Intrinsics;

namespace TianWen.Lib.Stat;

/// <summary>
/// The middle one of so many values, for eight places side by side: what sorting each place's values gives, to the bit, by a list of comparisons that is the same whatever the values are.
/// </summary>
/// <remarks>
/// Batcher's merge exchange (Knuth, The Art of Computer Programming 3, algorithm 5.2.2 M) sorts any number of values by comparing given pairs and exchanging those that stand the wrong way
/// round. Each such pair is one minimum and one maximum, which a processor takes of eight places at once and without a guess, where a sort guesses at every comparison. Of the pairs only those
/// are kept that a middle value depends on, about two thirds.
/// </remarks>
internal sealed class MedianNetwork
{
    private readonly int _count;
    private readonly (int Low, int High)[] _pairs;

    /// <param name="count">How many values each place has, 1 or more.</param>
    public MedianNetwork(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        _count = count;
        _pairs = ThoseTheMiddleDependsOn(MergeExchange(count), count);
    }

    /// <summary>
    /// The middle one of each of the eight places, or halfway between its two middle ones where their number is even.
    /// </summary>
    /// <param name="values">The first value of each place, the second of each, and so on; none of them NaN. They come back in another order.</param>
    public Vector256<float> Of(Span<Vector256<float>> values)
    {
        foreach (var (low, high) in _pairs)
        {
            var (one, other) = (values[low], values[high]);
            values[low] = Vector256.MinNative(one, other);
            values[high] = Vector256.MaxNative(one, other);
        }
        var upper = values[_count / 2];
        return (_count & 1) == 1 ? upper : Vector256.Create(0.5f) * (values[(_count / 2) - 1] + upper);
    }

    private static List<(int Low, int High)> MergeExchange(int count)
    {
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

    // From the last pair back to the first: one counts if a pair after it asks for either of its two, or the middle does.
    private static (int Low, int High)[] ThoseTheMiddleDependsOn(List<(int Low, int High)> pairs, int count)
    {
        var asked = new bool[count];
        asked[count / 2] = true;
        asked[(count - 1) / 2] = true;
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
}

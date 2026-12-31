using System;
using System.Runtime.Intrinsics;

namespace TianWen.Lib.Stat;

/// <summary>
/// The middle one of so many values, for eight places side by side: what sorting each place's values gives, to the bit, by a list of comparisons that is the same whatever the values are.
/// </summary>
/// <remarks>
/// Of the pairs that sort a list (<see cref="SortingNetwork"/>) only those are kept that a middle value depends on, about two thirds.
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
        _pairs = SortingNetwork.For(count, count / 2, (count - 1) / 2);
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
}

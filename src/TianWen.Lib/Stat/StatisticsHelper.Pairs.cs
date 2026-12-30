using System;

namespace TianWen.Lib.Stat;

public static partial class StatisticsHelper
{
    // So many bits of a key decide where a pair goes at a time: three times are enough for all 32 of them, and the counts of all three lie side by side in the nearest cache.
    private const int DigitBits = 11, Digits = 3;

    /// <summary>
    /// Keys in their order, each with the value that belongs to it: <c>keys.Sort(values)</c> for tens of thousands of pairs, which does not compare them but counts how many have which bits, and
    /// goes through them three times instead of some fifteen. Equal keys stay in the order they came in; that sort does not say which of them it puts first.
    /// </summary>
    /// <param name="keys">The keys, none of them NaN; left as they are.</param>
    /// <param name="values">One for each key; left as they are.</param>
    /// <param name="sortedKeys">Takes the keys, 0 for one of -0.</param>
    /// <param name="sortedValues">Takes the values.</param>
    internal static void InOrder(ReadOnlySpan<float> keys, ReadOnlySpan<float> values, Span<float> sortedKeys, Span<float> sortedValues)
    {
        var n = keys.Length;
        using var rented = ArrayPoolHelper.Rent<ulong>(2 * n);
        var from = rented.AsSpan(0, n);
        var to = rented.AsSpan(n, n);
        Span<int> places = stackalloc int[Digits << DigitBits];
        places.Clear();
        for (var i = 0; i < n; i++)
        {
            // The bits of a float are in the order of its values once the sign is turned over, and with it all the others of a negative one.
            var bits = BitConverter.SingleToInt32Bits(keys[i] + 0f);
            var key = (uint)(bits ^ ((bits >> 31) | int.MinValue));
            from[i] = ((ulong)key << 32) | BitConverter.SingleToUInt32Bits(values[i]);
            for (var digit = 0; digit < Digits; digit++)
            {
                places[(digit << DigitBits) + (int)((key >> (digit * DigitBits)) & ((1 << DigitBits) - 1))]++;
            }
        }
        for (var digit = 0; digit < Digits; digit++)
        {
            var place = places.Slice(digit << DigitBits, 1 << DigitBits);
            var next = 0;
            foreach (ref var its in place)
            {
                (its, next) = (next, next + its);
            }
            foreach (var pair in from)
            {
                to[place[(int)(pair >> (32 + (digit * DigitBits))) & ((1 << DigitBits) - 1)]++] = pair;
            }
            var gone = from;
            from = to;
            to = gone;
        }
        for (var i = 0; i < n; i++)
        {
            var key = (int)(from[i] >> 32);
            sortedKeys[i] = BitConverter.Int32BitsToSingle(key ^ ((~key >> 31) | int.MinValue));
            sortedValues[i] = BitConverter.UInt32BitsToSingle((uint)from[i]);
        }
    }
}

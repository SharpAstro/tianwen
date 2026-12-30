using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TianWen.Lib.Stat;

/// <summary>
/// The exact medians of a mosaic's three colours, found by counting.
/// </summary>
/// <remarks>
/// <para>A float's bits, turned round below zero, are a whole number in the order of the floats. One way through the photosites counts them by the first
/// <see cref="FirstBits"/> of it, which says in how narrow a range of values each colour's middle lies: a five hundredth of the value. A second way counts the few in that range by the
/// rest of their bits, which says what it is. Nothing is copied, sorted or guessed, and the answer is <see cref="StatisticsHelper.MedianFast(Span{float})"/>'s of the
/// same samples.</para>
/// <para>That one gathers each colour's samples first and goes about three times through what it gathered, so on 9 megapixels three threads took 39 ms for what one does in 9 here
/// (Snapdragon X, 2026-12-30).</para>
/// </remarks>
internal static class MosaicMedians
{
    private const int FirstBits = 18;
    private const int RestBits = 32 - FirstBits;
    private const int Bins = 1 << FirstBits;
    private const int Rest = 1 << RestBits;

    /// <summary>The whole numbers of working memory that <see cref="Of"/> asks for: a count for each of the four photosites of a cell, and two for each colour.</summary>
    public const int Workspace = (4 * Bins) + (6 * Rest);

    /// <summary>
    /// Finds the three medians, every sample but NaN taken, infinities among them.
    /// </summary>
    /// <param name="mosaic">The photosites, row by row.</param>
    /// <param name="width">How many a row has.</param>
    /// <param name="colourOf">The colour, 0 to 2, of the photosites on the even and the odd columns of an even row, then of an odd one.</param>
    /// <param name="work"><see cref="Workspace"/> whole numbers to work in, whatever they hold.</param>
    /// <param name="medians">Takes each colour's median; NaN for a colour without a sample.</param>
    public static void Of(ReadOnlySpan<float> mosaic, int width, ReadOnlySpan<int> colourOf, Span<int> work, Span<float> medians)
    {
        work[..Workspace].Clear();
        var first = work[..(4 * Bins)];
        var rest = work.Slice(4 * Bins, 6 * Rest);
        for (var (row, start) = (0, 0); start < mosaic.Length; row++, start += width)
        {
            CountRow(mosaic.Slice(start, width), first.Slice((row & 1) * 2 * Bins, 2 * Bins));
        }

        Span<Middle> middles = stackalloc Middle[3];
        for (var colour = 0; colour < 3; colour++)
        {
            middles[colour] = Middle.Find(first, colourOf, colour);
        }
        for (var (row, start) = (0, 0); start < mosaic.Length; row++, start += width)
        {
            var phase = (row & 1) * 2;
            LookThroughRow(mosaic.Slice(start, width), colourOf[phase], colourOf[phase + 1], middles, rest);
        }
        for (var colour = 0; colour < 3; colour++)
        {
            medians[colour] = middles[colour].Value(rest.Slice(colour * 2 * Rest, 2 * Rest));
        }
    }

    /// <summary>A float's place among all floats.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint PlaceOf(float value)
    {
        var bits = BitConverter.SingleToInt32Bits(value);
        return (uint)(bits ^ ((bits >> 31) & int.MaxValue)) ^ 0x80000000u;
    }

    /// <summary>The float at a place.</summary>
    private static float At(uint place)
    {
        var bits = (int)(place ^ 0x80000000u);
        return BitConverter.Int32BitsToSingle(bits ^ ((bits >> 31) & int.MaxValue));
    }

    private static void CountRow(ReadOnlySpan<float> row, Span<int> counts)
    {
        ref var even = ref MemoryMarshal.GetReference(counts);
        ref var odd = ref Unsafe.Add(ref even, Bins);
        var x = 0;
        for (; x + 1 < row.Length; x += 2)
        {
            var a = row[x];
            var b = row[x + 1];
            if (!float.IsNaN(a))
            {
                Unsafe.Add(ref even, PlaceOf(a) >> RestBits)++;
            }
            if (!float.IsNaN(b))
            {
                Unsafe.Add(ref odd, PlaceOf(b) >> RestBits)++;
            }
        }
        if (x < row.Length && !float.IsNaN(row[x]))
        {
            Unsafe.Add(ref even, PlaceOf(row[x]) >> RestBits)++;
        }
    }

    private static void LookThroughRow(ReadOnlySpan<float> row, int evenColour, int oddColour, ReadOnlySpan<Middle> middles, Span<int> rest)
    {
        var even = middles[evenColour];
        var odd = middles[oddColour];
        var x = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            // Of a sky one sample in 150 lies in the narrow range, so most of them are passed eight at a time.
            var from = Vector256.Create(even.From, odd.From, even.From, odd.From, even.From, odd.From, even.From, odd.From);
            var to = Vector256.Create(even.To, odd.To, even.To, odd.To, even.To, odd.To, even.To, odd.To);
            ref var start = ref MemoryMarshal.GetReference(row);
            for (; x + Vector256<float>.Count <= row.Length; x += Vector256<float>.Count)
            {
                var samples = Vector256.LoadUnsafe(ref start, (nuint)x);
                var inside = Vector256.GreaterThanOrEqual(samples, from) & Vector256.LessThanOrEqual(samples, to);
                if (inside == Vector256<float>.Zero)
                {
                    continue;
                }
                for (var hits = inside.ExtractMostSignificantBits(); hits != 0; hits &= hits - 1)
                {
                    var i = x + BitOperations.TrailingZeroCount(hits);
                    CountRest(row[i], (i & 1) == 0 ? evenColour : oddColour, (i & 1) == 0 ? even : odd, rest);
                }
            }
        }
        for (; x < row.Length; x++)
        {
            CountRest(row[x], (x & 1) == 0 ? evenColour : oddColour, (x & 1) == 0 ? even : odd, rest);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CountRest(float sample, int colour, in Middle middle, Span<int> rest)
    {
        if (float.IsNaN(sample))
        {
            return;
        }
        var place = PlaceOf(sample);
        var bin = (int)(place >> RestBits);
        if (bin == middle.Lower)
        {
            rest[(colour * 2 * Rest) + (int)(place & (Rest - 1))]++;
        }
        else if (bin == middle.Upper)
        {
            rest[(((colour * 2) + 1) * Rest) + (int)(place & (Rest - 1))]++;
        }
    }

    /// <summary>
    /// The two samples in a colour's middle, the one at n / 2 and, of an even number, the one before it: in which bins they lie (one, nearly always) and how many of their bin come before them.
    /// </summary>
    /// <param name="Lower">The bin of the lower one; -1 for a colour without a sample.</param>
    /// <param name="Upper">The bin of the upper one.</param>
    /// <param name="BeforeLower">How many of the lower one's bin are smaller.</param>
    /// <param name="BeforeUpper">How many of the upper one's bin are smaller.</param>
    /// <param name="IsOne">Whether the number is odd and the two are one.</param>
    /// <param name="From">The smallest float of the lower bin.</param>
    /// <param name="To">The largest one of the upper bin.</param>
    private readonly record struct Middle(int Lower, int Upper, int BeforeLower, int BeforeUpper, bool IsOne, float From, float To)
    {
        public static Middle Find(ReadOnlySpan<int> counts, ReadOnlySpan<int> colourOf, int colour)
        {
            Span<int> own = stackalloc int[4];
            var phases = 0;
            var samples = 0;
            for (var phase = 0; phase < 4; phase++)
            {
                if (colourOf[phase] == colour)
                {
                    own[phases++] = phase * Bins;
                    foreach (var here in counts.Slice(phase * Bins, Bins))
                    {
                        samples += here;
                    }
                }
            }
            if (samples == 0)
            {
                return new(-1, -1, 0, 0, IsOne: true, float.NaN, float.NaN);
            }

            var upper = samples / 2;
            var isOne = (samples & 1) == 1;
            var lower = isOne ? upper : upper - 1;
            var (lowerBin, beforeLower, before) = (-1, 0, 0);
            for (var bin = 0; ; bin++)
            {
                var here = 0;
                foreach (var phase in own[..phases])
                {
                    here += counts[phase + bin];
                }
                if (lowerBin < 0 && before + here > lower)
                {
                    (lowerBin, beforeLower) = (bin, lower - before);
                }
                if (before + here > upper)
                {
                    // Beside an infinity in its bin lie NaNs alone, so the bin of -inf begins at one and that of +inf ends at one. No sample is told
                    // to lie beyond a NaN, so the infinity stands for that end.
                    var from = At((uint)lowerBin << RestBits);
                    var to = At(((uint)bin << RestBits) | (Rest - 1));
                    return new(lowerBin, bin, beforeLower, upper - before, isOne,
                        float.IsNaN(from) ? float.NegativeInfinity : from, float.IsNaN(to) ? float.PositiveInfinity : to);
                }
                before += here;
            }
        }

        /// <summary>The median, from how often each float of the two bins occurs.</summary>
        public float Value(ReadOnlySpan<int> rest)
        {
            if (Lower < 0)
            {
                return float.NaN;
            }
            var upper = Nth(rest.Slice(Upper == Lower ? 0 : Rest, Rest), Upper, BeforeUpper);
            return IsOne ? upper : (Nth(rest[..Rest], Lower, BeforeLower) + upper) * 0.5f;
        }

        private static float Nth(ReadOnlySpan<int> counts, int bin, int before)
        {
            var i = 0;
            for (var passed = counts[0]; passed <= before; passed += counts[i])
            {
                i++;
            }
            return At(((uint)bin << RestBits) | (uint)i);
        }
    }
}

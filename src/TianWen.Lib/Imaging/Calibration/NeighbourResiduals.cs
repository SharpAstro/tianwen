using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TianWen.Lib.Imaging.Calibration;

/// <summary>
/// How far the photosites of a frame stand from the middle of their 8 neighbours of the same subplane, in the subplane's own bar (<see cref="SubplaneGrain"/>), and which of them stand out alone: the
/// two ways of <see cref="BadPixelAccumulator.VotesOf"/> through a light, a row at a time.
/// </summary>
/// <remarks>
/// Every photosite of every light is asked both, and one by one (<see cref="Of"/>, <see cref="BadPixelAccumulator.Beside"/>) that was the largest part of measuring a stack. Eight side by side they
/// give the same residuals and votes to the bit: a sorting network finds the same two in the middle of eight as sorting does, and where a number is missing the plain way is taken.
/// </remarks>
internal static class NeighbourResiduals
{
    /// <summary>
    /// Writes a row's residuals, from <paramref name="step"/> in from either end; a photosite whose value is no finite number has none, and its place is left as it is.
    /// </summary>
    /// <param name="above">The row <paramref name="step"/> rows above.</param>
    /// <param name="here">The row itself.</param>
    /// <param name="below">The row <paramref name="step"/> rows below.</param>
    /// <param name="step">How far apart photosites of one subplane lie: 2 on a mosaic, else 1.</param>
    /// <param name="even">The grain of the photosites in the row's even columns.</param>
    /// <param name="odd">The grain of those in its odd columns.</param>
    /// <param name="residuals">Takes the residuals.</param>
    /// <returns>Whether one of the photosites is no finite number.</returns>
    public static bool OfRow(ReadOnlySpan<float> above, ReadOnlySpan<float> here, ReadOnlySpan<float> below, int step, in SubplaneGrain even, in SubplaneGrain odd, Span<float> residuals)
    {
        var end = here.Length - step;
        var x = step;
        var hasNotFinite = false;
        if (Vector128.IsHardwareAccelerated)
        {
            ref var a = ref MemoryMarshal.GetReference(above);
            ref var h = ref MemoryMarshal.GetReference(here);
            ref var b = ref MemoryMarshal.GetReference(below);
            ref var z = ref MemoryMarshal.GetReference(residuals);
            // The first column taken is step, and so its grain is the first of each pair.
            var (first, second) = (step & 1) == 0 ? (even, odd) : (odd, even);
            var bar = InTurn(first.Bar, second.Bar);
            var darkLevel = InTurn(first.DarkLevel, second.DarkLevel);
            var perLevel = InTurn(first.PerLevel, second.PerLevel);
            for (; x + Vector256<float>.Count <= end; x += Vector256<float>.Count)
            {
                var (left, at, right) = ((nuint)(x - step), (nuint)x, (nuint)(x + step));
                var v = Vector256.LoadUnsafe(ref h, at);
                var n0 = Vector256.LoadUnsafe(ref a, left);
                var n1 = Vector256.LoadUnsafe(ref a, at);
                var n2 = Vector256.LoadUnsafe(ref a, right);
                var n3 = Vector256.LoadUnsafe(ref h, left);
                var n4 = Vector256.LoadUnsafe(ref h, right);
                var n5 = Vector256.LoadUnsafe(ref b, left);
                var n6 = Vector256.LoadUnsafe(ref b, at);
                var n7 = Vector256.LoadUnsafe(ref b, right);
                var median = MiddleOf(n0, n1, n2, n3, n4, n5, n6, n7);
                // SubplaneGrain.BarAt, of eight.
                var grown = bar * Vector256.Sqrt(Vector256<float>.One + (perLevel * (median - darkLevel)));
                var residual = (v - median) / Vector256.ConditionalSelect(Vector256.GreaterThan(median, darkLevel), grown, bar);
                // The sum of the nine is a finite number unless one of them is not (or they are past what a float holds), and less itself it is 0 then.
                var sum = v + n0 + n1 + n2 + n3 + n4 + n5 + n6 + n7;
                var plain = (~Vector256.Equals(sum - sum, Vector256<float>.Zero)).ExtractMostSignificantBits();
                if (plain == 0)
                {
                    residual.StoreUnsafe(ref z, at);
                    continue;
                }
                for (var i = 0; i < Vector256<float>.Count; i++)
                {
                    if (((plain >> i) & 1) == 0)
                    {
                        residuals[x + i] = residual[i];
                    }
                    else if (Of(above, here, below, step, x + i, ((x + i) & 1) == 0 ? even : odd) is { } one)
                    {
                        residuals[x + i] = one;
                    }
                    else
                    {
                        hasNotFinite = true;
                    }
                }
            }
        }
        for (; x < end; x++)
        {
            if (Of(above, here, below, step, x, (x & 1) == 0 ? even : odd) is { } one)
            {
                residuals[x] = one;
            }
            else
            {
                hasNotFinite = true;
            }
        }
        return hasNotFinite;
    }

    /// <summary>One photosite's residual, by sorting its neighbours; null where its value is no finite number.</summary>
    internal static float? Of(ReadOnlySpan<float> above, ReadOnlySpan<float> here, ReadOnlySpan<float> below, int step, int x, in SubplaneGrain grain)
    {
        var v = here[x];
        if (!float.IsFinite(v))
        {
            return null;
        }
        Span<float> n =
        [
            above[x - step], above[x], above[x + step],
            here[x - step], here[x + step],
            below[x - step], below[x], below[x + step],
        ];
        for (var i = 1; i < 8; i++)
        {
            var key = n[i];
            var j = i - 1;
            while (j >= 0 && n[j] > key)
            {
                n[j + 1] = n[j];
                j--;
            }
            n[j + 1] = key;
        }
        // A NEIGHBOUR that is no number makes the median none, and every comparison with it false, so photosites that border on absent ones never vote.
        var median = 0.5f * (n[3] + n[4]);
        return (v - median) / grain.BarAt(median);
    }

    /// <summary>
    /// The votes of a row's photosites, from <paramref name="step"/> in from either end: for an outlier that stands ALONE among the residuals beside it (<see cref="BadPixelAccumulator.Beside"/>).
    /// </summary>
    /// <param name="above">The residuals of the row above.</param>
    /// <param name="here">Those of the row itself.</param>
    /// <param name="below">Those of the row below.</param>
    /// <param name="step">How far apart photosites of one subplane lie.</param>
    /// <param name="bars">The bar of each block of <see cref="BadPixelAccumulator.GrainBlock"/> columns.</param>
    /// <param name="even">Of the photosites in even columns, the grain's own bar and what a strong outlier lies off at the least.</param>
    /// <param name="odd">The same of those in odd columns.</param>
    /// <param name="strong">Takes the strong votes, a bit a photosite.</param>
    /// <param name="weak">Takes the weak ones.</param>
    public static void VotesOfRow(
        ReadOnlySpan<float> above, ReadOnlySpan<float> here, ReadOnlySpan<float> below, int step, ReadOnlySpan<float> bars, (float Bar, float Delta) even, (float Bar, float Delta) odd, Span<ulong> strong, Span<ulong> weak)
    {
        var end = here.Length - step;
        var x = step;
        if (Vector128.IsHardwareAccelerated)
        {
            // Eight from a multiple of eight on, for so they are of one block, and of one word of the votes.
            for (; x < end && x % Vector256<float>.Count != 0; x++)
            {
                VoteOf(above, here, below, x, bars[x / BadPixelAccumulator.GrainBlock], (x & 1) == 0 ? even : odd, strong, weak);
            }
            var ownBar = InTurn(even.Bar, odd.Bar);
            var delta = InTurn(even.Delta, odd.Delta);
            ref var a = ref MemoryMarshal.GetReference(above);
            ref var h = ref MemoryMarshal.GetReference(here);
            ref var b = ref MemoryMarshal.GetReference(below);
            for (; x + Vector256<float>.Count <= end; x += Vector256<float>.Count)
            {
                var at = (nuint)x;
                var bar = Vector256.Create(bars[x / BadPixelAccumulator.GrainBlock]);
                var off = Vector256.Abs(Vector256.LoadUnsafe(ref h, at));
                var standsOut = Vector256.GreaterThan(off, bar);
                if (standsOut == Vector256<float>.Zero)
                {
                    continue;
                }
                var missing = Vector256<float>.Zero;
                var n0 = Number(Vector256.LoadUnsafe(ref a, at - 1), ref missing);
                var n1 = Number(Vector256.LoadUnsafe(ref a, at), ref missing);
                var n2 = Number(Vector256.LoadUnsafe(ref a, at + 1), ref missing);
                var n3 = Number(Vector256.LoadUnsafe(ref h, at - 1), ref missing);
                var n4 = Number(Vector256.LoadUnsafe(ref h, at + 1), ref missing);
                var n5 = Number(Vector256.LoadUnsafe(ref b, at - 1), ref missing);
                var n6 = Number(Vector256.LoadUnsafe(ref b, at), ref missing);
                var n7 = Number(Vector256.LoadUnsafe(ref b, at + 1), ref missing);
                var besideOff = MiddleOf(Vector256.Abs(n0), Vector256.Abs(n1), Vector256.Abs(n2), Vector256.Abs(n3), Vector256.Abs(n4), Vector256.Abs(n5), Vector256.Abs(n6), Vector256.Abs(n7));
                var alone = standsOut & Vector256.LessThanOrEqual(besideOff, Vector256.MaxNative(bar, Vector256.Create(BadPixelAccumulator.LitShare) * off));
                if (alone == Vector256<float>.Zero)
                {
                    continue;
                }
                var isStrong = alone & Vector256.GreaterThan(off * ownBar, delta * bar);
                var middle = MiddleOf(n0, n1, n2, n3, n4, n5, n6, n7);
                var isWeak = Vector256.AndNot(alone & Vector256.LessThanOrEqual(middle, Vector256.Create(BadPixelAccumulator.BlobShare) * bar), missing);
                strong[x / 64] |= (ulong)isStrong.ExtractMostSignificantBits() << (x % 64);
                weak[x / 64] |= (ulong)isWeak.ExtractMostSignificantBits() << (x % 64);
            }
        }
        for (; x < end; x++)
        {
            VoteOf(above, here, below, x, bars[x / BadPixelAccumulator.GrainBlock], (x & 1) == 0 ? even : odd, strong, weak);
        }

        // A neighbour that has no residual counts as one of 0, and is remembered.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<float> Number(Vector256<float> residual, ref Vector256<float> missing)
        {
            var isOne = Vector256.LessThan(Vector256.Abs(residual), Vector256.Create(float.PositiveInfinity));
            missing |= ~isOne;
            return residual & isOne;
        }
    }

    /// <summary>One photosite's votes, by sorting what stands beside it.</summary>
    internal static void VoteOf(
        ReadOnlySpan<float> above, ReadOnlySpan<float> here, ReadOnlySpan<float> below, int x, float bar, (float Bar, float Delta) own, Span<ulong> strong, Span<ulong> weak)
    {
        var off = MathF.Abs(here[x]);
        if (!(off > bar))
        {
            return;
        }
        var beside = BadPixelAccumulator.Beside(above, here, below, x, stackalloc float[8]);
        if (beside.Off > MathF.Max(bar, BadPixelAccumulator.LitShare * off))
        {
            return;
        }
        if (off * own.Bar > own.Delta * bar)
        {
            strong[x / 64] |= 1UL << (x % 64);
        }
        if (beside.Middle <= BadPixelAccumulator.BlobShare * bar)
        {
            weak[x / 64] |= 1UL << (x % 64);
        }
    }

    /// <summary>The mean of the fourth and the fifth of eight: a network that sorts eight, without the steps that these two do not need.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<float> MiddleOf(
        Vector256<float> a, Vector256<float> b, Vector256<float> c, Vector256<float> d, Vector256<float> e, Vector256<float> f, Vector256<float> g, Vector256<float> h)
    {
        Order(ref a, ref c);
        Order(ref b, ref d);
        Order(ref e, ref g);
        Order(ref f, ref h);
        Order(ref a, ref e);
        Order(ref b, ref f);
        Order(ref c, ref g);
        Order(ref d, ref h);
        b = Vector256.MaxNative(a, b);
        Order(ref c, ref d);
        Order(ref e, ref f);
        g = Vector256.MinNative(g, h);
        e = Vector256.MaxNative(b, Vector256.MaxNative(c, e));
        d = Vector256.MinNative(Vector256.MinNative(d, f), g);
        return Vector256.Create(0.5f) * (d + e);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Order(ref Vector256<float> low, ref Vector256<float> high)
        {
            var least = Vector256.MinNative(low, high);
            high = Vector256.MaxNative(low, high);
            low = least;
        }
    }

    private static Vector256<float> InTurn(float first, float second) => Vector256.Create(first, second, first, second, first, second, first, second);
}

/// <summary>A subplane's weak bar on dark sky, and how it grows with the light round a photosite (<c>BadPixelAccumulator.SubplaneStridedGrain</c>).</summary>
/// <param name="Bar">The frame's own weak bar.</param>
/// <param name="DarkLevel">The light it is read at, the middle one of the frame's darker half.</param>
/// <param name="PerLevel">By how much of its square on dark sky the bar's square grows per unit of light above that.</param>
internal readonly record struct SubplaneGrain(float Bar, float DarkLevel, float PerLevel)
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float BarAt(float light) => light > DarkLevel ? Bar * MathF.Sqrt(1f + (PerLevel * (light - DarkLevel))) : Bar;
}

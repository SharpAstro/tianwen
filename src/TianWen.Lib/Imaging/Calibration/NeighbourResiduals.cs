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
    /// <param name="areNumbers">Whether the caller knows that all of the three rows' values are finite numbers (<see cref="AreNumbers"/>): then nobody asks each eight of them again.</param>
    /// <returns>Whether one of the photosites is no finite number.</returns>
    public static bool OfRow(
        ReadOnlySpan<float> above, ReadOnlySpan<float> here, ReadOnlySpan<float> below, int step, in SubplaneGrain even, in SubplaneGrain odd, Span<float> residuals, bool areNumbers = false)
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
                if (areNumbers)
                {
                    residual.StoreUnsafe(ref z, at);
                    continue;
                }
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

    /// <summary>Whether all values of a row are finite numbers, and so is their sum.</summary>
    public static bool AreNumbers(ReadOnlySpan<float> row)
    {
        var sum = Vector256<float>.Zero;
        var x = 0;
        for (; Vector128.IsHardwareAccelerated && x + Vector256<float>.Count <= row.Length; x += Vector256<float>.Count)
        {
            sum += Vector256.Create(row[x..]);
        }
        var all = Vector256.Sum(sum);
        for (; x < row.Length; x++)
        {
            all += row[x];
        }
        return float.IsFinite(all);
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
    /// <remarks>
    /// One photosite in eight lies further off than a weak bar by chance, so nearly every eight of them have one whose neighbours have to be asked. Whether the middle one of eight neighbours lies over a bar is
    /// known from how many of them do, and that is counted for 64 photosites at a time in the marks of the three rows (<see cref="ResidualRow"/>): three or fewer over it and the middle one is not, five or more and it is.
    /// Only with four it lies between two values, and only where the grain round a photosite raises its bar are the marks of another bar: there they are looked at themselves, eight at a time.
    /// </remarks>
    /// <param name="above">The row above.</param>
    /// <param name="here">The row itself.</param>
    /// <param name="below">The row below.</param>
    /// <param name="step">How far apart photosites of one subplane lie.</param>
    /// <param name="bars">The bar of each block of <see cref="BadPixelAccumulator.GrainBlock"/> columns, 1 or over it.</param>
    /// <param name="even">Of the photosites in even columns, the grain's own bar and what a strong outlier lies off at the least.</param>
    /// <param name="odd">The same of those in odd columns.</param>
    /// <param name="strong">Takes the strong votes, a bit a photosite.</param>
    /// <param name="weak">Takes the weak ones.</param>
    public static void VotesOfRow(
        ResidualRow above, ResidualRow here, ResidualRow below, int step, ReadOnlySpan<float> bars, (float Bar, float Delta) even, (float Bar, float Delta) odd, Span<ulong> strong, Span<ulong> weak)
    {
        // Under this no photosite is a strong outlier, or so far off that its neighbours may lie off too: a little less than either, for the exact comparison comes after it.
        var least = 0.999f * MathF.Min(1f / BadPixelAccumulator.LitShare, MathF.Min(even.Delta / even.Bar, odd.Delta / odd.Bar));
        var end = here.Residuals.Length - step;
        for (var word = 0; word < here.Over.Length; word++)
        {
            var standsOut = here.Over[word] | (here.None[word] == 0 ? 0UL : Infinite(here.Residuals, word));
            if (standsOut == 0)
            {
                continue;
            }
            var over = CountBeside(Round(above.Over, word), Round(here.Over, word), Round(below.Over, word));
            var lit = CountBeside(Round(above.Lit, word), Round(here.Lit, word), Round(below.Lit, word));
            var (noneAbove, noneHere, noneBelow) = (Round(above.None, word), Round(here.None, word), Round(below.None, word));
            var missing = noneAbove.Left | noneAbove.Own | noneAbove.Right | noneHere.Left | noneHere.Right | noneBelow.Left | noneBelow.Own | noneBelow.Right;
            var (isStrong, isFar) = here.Peaks[word] <= least ? default : Far(here.Residuals, word, even, odd);

            var alone = standsOut & ~over.FourOrMore;
            var (strongs, weaks) = (alone & isStrong, alone & ~(lit.FourOrMore | missing));
            var unsure = (standsOut & over.FourOrMore & (over.Four | isFar)) | (alone & ~missing & lit.Four) | (standsOut & LoudIn(bars, word));
            while (unsure != 0)
            {
                // Eight from a multiple of eight on, for so they are of one block.
                var first = BitOperations.TrailingZeroCount(unsure) & ~7;
                var (x, eight) = ((64 * word) + first, 0xFFUL << first);
                (unsure, strongs, weaks) = (unsure & ~eight, strongs & ~eight, weaks & ~eight);
                if (Vector128.IsHardwareAccelerated && x > 0 && x + Vector256<float>.Count <= end)
                {
                    var its = VotesOfEight(above.Residuals, here.Residuals, below.Residuals, x, bars[x / BadPixelAccumulator.GrainBlock], even, odd);
                    (strongs, weaks) = (strongs | ((ulong)its.Strong << first), weaks | ((ulong)its.Weak << first));
                    continue;
                }
                for (var column = Math.Max(x, step); column < Math.Min(x + 8, end); column++)
                {
                    VoteOf(above.Residuals, here.Residuals, below.Residuals, column, bars[column / BadPixelAccumulator.GrainBlock], (column & 1) == 0 ? even : odd, strong, weak);
                }
            }
            strong[word] |= strongs;
            weak[word] |= weaks;
        }

        // Which of a word's residuals are infinite: those stand out, though they do not count beside another.
        static ulong Infinite(ReadOnlySpan<float> residuals, int word)
        {
            var infinite = 0UL;
            for (var x = 64 * word; x < Math.Min(residuals.Length, 64 * (word + 1)); x++)
            {
                infinite |= float.IsInfinity(residuals[x]) ? 1UL << (x % 64) : 0UL;
            }
            return infinite;
        }

        // The photosites of a word whose bar is raised.
        static ulong LoudIn(ReadOnlySpan<float> bars, int word)
        {
            const int perWord = 64 / BadPixelAccumulator.GrainBlock;
            var loud = 0UL;
            for (var block = word * perWord; block < Math.Min(bars.Length, (word + 1) * perWord); block++)
            {
                loud |= bars[block] > 1f ? ((1UL << BadPixelAccumulator.GrainBlock) - 1) << (block % perWord * BadPixelAccumulator.GrainBlock) : 0UL;
            }
            return loud;
        }

        // Which of a word's photosites are strong outliers by a bar of 1, and which are so far off that a neighbour may lie off by more than that bar.
        static (ulong Strong, ulong Far) Far(ReadOnlySpan<float> residuals, int word, (float Bar, float Delta) even, (float Bar, float Delta) odd)
        {
            var some = residuals.Slice(64 * word, Math.Min(64, residuals.Length - (64 * word)));
            var (strong, far) = (0UL, 0UL);
            var x = 0;
            for (; Vector128.IsHardwareAccelerated && x + Vector256<float>.Count <= some.Length; x += Vector256<float>.Count)
            {
                var off = Vector256.Abs(Vector256.Create(some[x..]));
                strong |= (ulong)Vector256.GreaterThan(off * InTurn(even.Bar, odd.Bar), InTurn(even.Delta, odd.Delta)).ExtractMostSignificantBits() << x;
                far |= (ulong)Vector256.GreaterThan(Vector256.Create(BadPixelAccumulator.LitShare) * off, Vector256<float>.One).ExtractMostSignificantBits() << x;
            }
            for (; x < some.Length; x++)
            {
                var (off, own) = (MathF.Abs(some[x]), (x & 1) == 0 ? even : odd);
                strong |= off * own.Bar > own.Delta ? 1UL << x : 0UL;
                far |= BadPixelAccumulator.LitShare * off > 1f ? 1UL << x : 0UL;
            }
            return (strong, far);
        }
    }

    /// <summary>The marks of a word of a row, and those of the photosites to the left and to the right of them, each at its neighbour's place.</summary>
    private readonly record struct Marks(ulong Left, ulong Own, ulong Right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Marks Round(ReadOnlySpan<ulong> row, int word)
        => new((row[word] << 1) | (word > 0 ? row[word - 1] >> 63 : 0UL), row[word], (row[word] >> 1) | (word + 1 < row.Length ? row[word + 1] << 63 : 0UL));

    /// <summary>Of 64 photosites those with four or more of the eight neighbours marked, and those with just four.</summary>
    private readonly record struct Beside(ulong FourOrMore, ulong Four);

    // The marks of the eight neighbours of each photosite of a word, added up in columns of bits: ones, twos, fours, and eight is two fours.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Beside CountBeside(Marks above, Marks here, Marks below)
    {
        var (ones0, twos0) = Add(above.Left, above.Own, above.Right);
        var (ones1, twos1) = Add(below.Left, below.Own, below.Right);
        var (ones2, twos2) = Add(here.Left, here.Right, 0UL);
        var (ones, twos3) = Add(ones0, ones1, ones2);
        var (twos4, fours0) = Add(twos0, twos1, twos2);
        var (twos, fours1) = Add(twos4, twos3, 0UL);
        return new Beside(fours0 | fours1, (fours0 ^ fours1) & ~twos & ~ones);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static (ulong Sum, ulong Carry) Add(ulong a, ulong b, ulong c) => (a ^ b ^ c, (a & b) | (c & (a ^ b)));
    }

    /// <summary>The votes of eight photosites in a row from <paramref name="x"/> on, all of one block, a bit each: as <see cref="VoteOf"/> has them, whatever the bar.</summary>
    private static (uint Strong, uint Weak) VotesOfEight(
        ReadOnlySpan<float> above, ReadOnlySpan<float> here, ReadOnlySpan<float> below, int x, float blocksBar, (float Bar, float Delta) even, (float Bar, float Delta) odd)
    {
        var missing = Vector256<float>.Zero;
        var bar = Vector256.Create(blocksBar);
        var off = Vector256.Abs(Vector256.Create(here[x..]));
        var n0 = Number(above[(x - 1)..], ref missing);
        var n1 = Number(above[x..], ref missing);
        var n2 = Number(above[(x + 1)..], ref missing);
        var n3 = Number(here[(x - 1)..], ref missing);
        var n4 = Number(here[(x + 1)..], ref missing);
        var n5 = Number(below[(x - 1)..], ref missing);
        var n6 = Number(below[x..], ref missing);
        var n7 = Number(below[(x + 1)..], ref missing);
        var besideOff = MiddleOf(Vector256.Abs(n0), Vector256.Abs(n1), Vector256.Abs(n2), Vector256.Abs(n3), Vector256.Abs(n4), Vector256.Abs(n5), Vector256.Abs(n6), Vector256.Abs(n7));
        var alone = Vector256.GreaterThan(off, bar) & Vector256.LessThanOrEqual(besideOff, Vector256.MaxNative(bar, Vector256.Create(BadPixelAccumulator.LitShare) * off));
        var isStrong = alone & Vector256.GreaterThan(off * InTurn(even.Bar, odd.Bar), InTurn(even.Delta, odd.Delta) * bar);
        var middle = MiddleOf(n0, n1, n2, n3, n4, n5, n6, n7);
        var isWeak = Vector256.AndNot(alone & Vector256.LessThanOrEqual(middle, Vector256.Create(BadPixelAccumulator.BlobShare) * bar), missing);
        return (isStrong.ExtractMostSignificantBits(), isWeak.ExtractMostSignificantBits());

        // A neighbour that has no residual counts as one of 0, and is remembered.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<float> Number(ReadOnlySpan<float> residuals, ref Vector256<float> missing)
        {
            var eight = Vector256.Create(residuals);
            var isOne = Vector256.LessThan(Vector256.Abs(eight), Vector256.Create(float.PositiveInfinity));
            missing |= ~isOne;
            return eight & isOne;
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

/// <summary>A row's residuals, and what the votes of the rows beside it ask of each of them: a bit a photosite, 64 to a word.</summary>
internal readonly ref struct ResidualRow
{
    /// <summary>How many bits a photosite takes, and with them its part of a word's <see cref="Peaks"/>.</summary>
    public const int Marks = 3;

    /// <summary>A row over the room it is given.</summary>
    /// <param name="residuals">The residuals, NaN for a photosite that has none.</param>
    /// <param name="marks">Room for the marks: <see cref="Marks"/> times <see cref="WordsOf"/>.</param>
    /// <param name="peaks">Room for a number a word.</param>
    public ResidualRow(Span<float> residuals, Span<ulong> marks, Span<float> peaks)
    {
        var words = WordsOf(residuals.Length);
        Residuals = residuals;
        Over = marks[..words];
        Lit = marks.Slice(words, words);
        None = marks.Slice(2 * words, words);
        Peaks = peaks[..words];
    }

    /// <summary>How many words the marks of a row take.</summary>
    public static int WordsOf(int width) => (width + 63) / 64;

    /// <summary>The residuals themselves, in weak bars.</summary>
    public Span<float> Residuals { get; }

    /// <summary>Which lie off by more than a weak bar, either way. One without a residual, or with an infinite one, is not marked, here nor in the next.</summary>
    public Span<ulong> Over { get; }

    /// <summary>Which stand over the bar of a blob (<see cref="BadPixelAccumulator.BlobShare"/>).</summary>
    public Span<ulong> Lit { get; }

    /// <summary>Which are no finite number.</summary>
    public Span<ulong> None { get; }

    /// <summary>How far off the furthest of each word is; infinite where one is no finite number, for what the greatest of some values and a NaN is depends on the processor.</summary>
    public Span<float> Peaks { get; }

    /// <summary>Puts the marks and the peaks to the residuals, once those are there.</summary>
    public void Mark()
    {
        for (var word = 0; word < Over.Length; word++)
        {
            var some = Residuals.Slice(64 * word, Math.Min(64, Residuals.Length - (64 * word)));
            var (over, lit, none, peak) = (0UL, 0UL, 0UL, 0f);
            var x = 0;
            if (Vector128.IsHardwareAccelerated)
            {
                var (most, sum) = (Vector256<float>.Zero, Vector256<float>.Zero);
                for (; x + Vector256<float>.Count <= some.Length; x += Vector256<float>.Count)
                {
                    var eight = Vector256.Create<float>(some[x..]);
                    var off = Vector256.Abs(eight);
                    over |= (ulong)Vector256.GreaterThan(off, Vector256<float>.One).ExtractMostSignificantBits() << x;
                    lit |= (ulong)Vector256.GreaterThan(eight, Vector256.Create(BadPixelAccumulator.BlobShare)).ExtractMostSignificantBits() << x;
                    most = Vector256.MaxNative(most, off);
                    sum += off;
                }
                for (var lane = 0; lane < Vector256<float>.Count; lane++)
                {
                    peak = MathF.Max(peak, most[lane]);
                }
                if (sum - sum != Vector256<float>.Zero)
                {
                    for (var i = 0; i < x; i++)
                    {
                        none |= float.IsFinite(some[i]) ? 0UL : 1UL << i;
                    }
                    (over, lit) = (over & ~none, lit & ~none);
                }
            }
            for (; x < some.Length; x++)
            {
                var off = MathF.Abs(some[x]);
                var isOne = off < float.PositiveInfinity;
                over |= isOne && off > 1f ? 1UL << x : 0UL;
                lit |= isOne && some[x] > BadPixelAccumulator.BlobShare ? 1UL << x : 0UL;
                none |= isOne ? 0UL : 1UL << x;
                peak = MathF.Max(peak, off);
            }
            Over[word] = over;
            Lit[word] = lit;
            None[word] = none;
            Peaks[word] = none == 0 ? peak : float.PositiveInfinity;
        }
    }
}

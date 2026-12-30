using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TianWen.Lib.Imaging;

/// <summary>
/// A row of a picture that is read through a transform with the Lanczos-3 kernel, four or eight pixels at a time: to the bit what <see cref="Image.Lanczos3Value(ReadOnlySpan{float}, int, int, float, float, float)"/>
/// gives for each of them.
/// </summary>
/// <remarks>
/// <para>
/// <b>The weights are looked up, and they are the very ones.</b> A place is a float, so past pixel 256 what it lies past a whole pixel is a multiple of 1/32768, and there are no more than that many
/// answers to <see cref="Image.Lanczos3Weights"/>. Three sines for each axis of each pixel took a quarter of a warp. A finer fraction, near the frame's left or upper edge, is worked out as before.
/// </para>
/// <para>
/// <b>Neighbours read neighbours.</b> Frames of one night are turned against each other by little or by half a turn, so pixels side by side in the row are read from pixels side by side in the frame, and
/// one load serves four of them. Where the row steps from one line of the frame to the next, each pixel's are gathered one by one.
/// </para>
/// <para>
/// <b>Which side of the sum a pixel counts on is known beforehand</b> where the picture is above zero: the sign of its weight. A sky near zero, whose noise goes below it, is summed by the sign of each product.
/// A pixel that reads one without data, or that lies near the frame's edge, is left to the one-by-one kernel.
/// </para>
/// </remarks>
internal static class LanczosRow
{
    private const int Taps = 6;

    /// <summary>What a place lies past a whole pixel is looked up where it is a multiple of one over two to this.</summary>
    private const int FractionBits = 15;

    // Eight values for each fraction, so that one is found by a shift: its six weights and two zeros.
    private const int EntryBits = 3;

    private static class Table
    {
        public static readonly float[] Weights = Made();

        private static float[] Made()
        {
            var weights = new float[1 << (FractionBits + EntryBits)];
            for (var i = 0; i < 1 << FractionBits; i++)
            {
                Image.Lanczos3Weights((float)i / (1 << FractionBits), weights.AsSpan(i << EntryBits, Taps));
            }
            return weights;
        }
    }

    /// <param name="plane">The picture that is read.</param>
    /// <param name="width">Its width.</param>
    /// <param name="height">Its height.</param>
    /// <param name="back">Where a place of the row lies in it.</param>
    /// <param name="x">The column of the row's first pixel.</param>
    /// <param name="y">The row's own number.</param>
    /// <param name="row">Takes the pixels, not a number where a place lies outside of the picture.</param>
    /// <param name="clampThreshold">As for <see cref="Image.Lanczos3Value(ReadOnlySpan{float}, int, int, float, float, float)"/>.</param>
    public static void Fill(ReadOnlySpan<float> plane, int width, int height, Matrix3x2 back, int x, int y, Span<float> row, float clampThreshold)
    {
        var lanes = Vector<float>.Count;
        var done = 0;
        if (Vector128.IsHardwareAccelerated && lanes is 4 or 8)
        {
            done = FillMany(plane, width, height, back, x, y, row, clampThreshold);
        }
        for (; done < row.Length; done++)
        {
            row[done] = One(plane, width, height, back, x + done, y, clampThreshold);
        }
    }

    private static float One(ReadOnlySpan<float> plane, int width, int height, Matrix3x2 back, int x, int y, float clampThreshold)
    {
        var at = Vector2.Transform(new Vector2(x, y), back);
        return at.X >= 0 && at.X < width && at.Y >= 0 && at.Y < height ? Image.Lanczos3Value(plane, width, height, at.X, at.Y, clampThreshold) : float.NaN;
    }

    private static int FillMany(ReadOnlySpan<float> plane, int width, int height, Matrix3x2 back, int x, int y, Span<float> row, float clampThreshold)
    {
        var lanes = Vector<float>.Count;
        // A frame that is turned round is read from right to left, so that its pixels lie in the order of the lanes too.
        var isTurned = back.M11 < 0f;
        var order = isTurned ? new Vector<int>(lanes - 1) - Vector<int>.Indices : Vector<int>.Indices;
        var (m11, m12, m21, m22) = (new Vector<float>(back.M11), new Vector<float>(back.M12), new Vector<float>(back.M21), new Vector<float>(back.M22));
        var (m31, m32) = (new Vector<float>(back.M31), new Vector<float>(back.M32));
        var line = new Vector<float>(y);
        var two = new Vector<int>(2);
        var (lastX, lastY) = (new Vector<int>(width - 4), new Vector<int>(height - 4));

        ref var source = ref MemoryMarshal.GetReference(plane);
        ref var target = ref MemoryMarshal.GetReference(row);
        Span<Vector<float>> across = stackalloc Vector<float>[Taps];
        Span<Vector<float>> down = stackalloc Vector<float>[Taps];
        Span<int> starts = stackalloc int[lanes];
        var isAboveZero = true;
        var done = 0;
        for (; done <= row.Length - lanes; done += lanes)
        {
            // As Vector2.Transform has them, whose sum of a product is made in one step where the processor can.
            var column = Vector.ConvertToSingle(new Vector<int>(x + done) + order);
            var placeX = Vector.MultiplyAddEstimate(m21, line, m11 * column) + m31;
            var placeY = Vector.MultiplyAddEstimate(m22, line, m12 * column) + m32;
            var (floorX, floorY) = (Vector.Floor(placeX), Vector.Floor(placeY));
            var (wholeX, wholeY) = (Vector.ConvertToInt32(floorX), Vector.ConvertToInt32(floorY));
            // All six pixels either way lie in the picture where none of these is below zero.
            if (Vector.LessThanAny((wholeX - two) | (lastX - wholeX) | (wholeY - two) | (lastY - wholeY), Vector<int>.Zero))
            {
                for (var k = 0; k < lanes; k++)
                {
                    Unsafe.Add(ref target, done + k) = One(plane, width, height, back, x + done + k, y, clampThreshold);
                }
                continue;
            }

            WeightsOf(placeX - floorX, across);
            WeightsOf(placeY - floorY, down);
            var first = ((wholeY[0] - 2) * width) + wholeX[0] - 2;
            var areBeside = Vector.EqualsAll(wholeX, new Vector<int>(wholeX[0]) + Vector<int>.Indices) && Vector.EqualsAll(wholeY, new Vector<int>(wholeY[0]));
            if (!areBeside)
            {
                (((wholeY - two) * new Vector<int>(width)) + wholeX - two).CopyTo(starts);
            }

            Sums sums;
            if (isAboveZero)
            {
                sums = areBeside ? SumAboveZero(new Beside(ref Unsafe.Add(ref source, first)), width, across, down) : SumAboveZero(new Gathered(ref source, starts), width, across, down);
                isAboveZero = sums.Holds;
            }
            else
            {
                sums = default;
            }
            if (!sums.Holds)
            {
                sums = areBeside ? SumAny(new Beside(ref Unsafe.Add(ref source, first)), width, across, down) : SumAny(new Gathered(ref source, starts), width, across, down);
                isAboveZero = sums.AreAboveZero;
                if (!sums.Holds)
                {
                    for (var k = 0; k < lanes; k++)
                    {
                        Unsafe.Add(ref target, done + k) = One(plane, width, height, back, x + done + k, y, clampThreshold);
                    }
                    continue;
                }
            }
            var values = Finish(sums, clampThreshold);
            (isTurned ? EverySecond.Backwards(values) : values).StoreUnsafe(ref target, (nuint)done);
        }
        return done;
    }

    /// <summary>The six weights of an axis for each of the lanes, the first of them all, then the second and so on.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WeightsOf(Vector<float> fractions, Span<Vector<float>> weights)
    {
        var many = fractions * new Vector<float>(1 << FractionBits);
        var whole = Vector.ConvertToInt32(many);
        if (Vector.EqualsAll(Vector.ConvertToSingle(whole), many))
        {
            Span<int> entries = stackalloc int[Vector<int>.Count];
            (whole << EntryBits).CopyTo(entries);
            InLanes(ref MemoryMarshal.GetArrayDataReference(Table.Weights), entries, weights);
        }
        else
        {
            WorkOut(fractions, weights);
        }
    }

    // Finer than the table, which only a place near the picture's left edge or its upper one is.
    private static void WorkOut(Vector<float> fractions, Span<Vector<float>> weights)
    {
        Span<float> own = stackalloc float[Vector<float>.Count << EntryBits];
        Span<int> entries = stackalloc int[Vector<float>.Count];
        own.Clear();
        for (var k = 0; k < entries.Length; k++)
        {
            entries[k] = k << EntryBits;
            Image.Lanczos3Weights(fractions[k], own.Slice(entries[k], Taps));
        }
        InLanes(ref MemoryMarshal.GetReference(own), entries, weights);
    }

    // Each lane's eight values stand in a row of the table, and are wanted the first of all lanes side by side, then the second.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InLanes(ref float table, ReadOnlySpan<int> entries, Span<Vector<float>> weights)
    {
        if (Vector<float>.Count == 4)
        {
            var (a, b) = (Vector.LoadUnsafe(ref table, (nuint)entries[0]), Vector.LoadUnsafe(ref table, (nuint)entries[1]));
            var (c, d) = (Vector.LoadUnsafe(ref table, (nuint)entries[2]), Vector.LoadUnsafe(ref table, (nuint)entries[3]));
            var (ac, ac2) = EverySecond.InTurn(a, c);
            var (bd, bd2) = EverySecond.InTurn(b, d);
            (weights[0], weights[1]) = EverySecond.InTurn(ac, bd);
            (weights[2], weights[3]) = EverySecond.InTurn(ac2, bd2);
            (a, b) = (Vector.LoadUnsafe(ref table, (nuint)entries[0] + 4), Vector.LoadUnsafe(ref table, (nuint)entries[1] + 4));
            (c, d) = (Vector.LoadUnsafe(ref table, (nuint)entries[2] + 4), Vector.LoadUnsafe(ref table, (nuint)entries[3] + 4));
            (weights[4], weights[5]) = EverySecond.InTurn(EverySecond.InTurn(a, c).First, EverySecond.InTurn(b, d).First);
            return;
        }

        var (e0, e4) = (Vector.LoadUnsafe(ref table, (nuint)entries[0]), Vector.LoadUnsafe(ref table, (nuint)entries[4]));
        var (e1, e5) = (Vector.LoadUnsafe(ref table, (nuint)entries[1]), Vector.LoadUnsafe(ref table, (nuint)entries[5]));
        var (e2, e6) = (Vector.LoadUnsafe(ref table, (nuint)entries[2]), Vector.LoadUnsafe(ref table, (nuint)entries[6]));
        var (e3, e7) = (Vector.LoadUnsafe(ref table, (nuint)entries[3]), Vector.LoadUnsafe(ref table, (nuint)entries[7]));
        var (e04, f04) = EverySecond.InTurn(e0, e4);
        var (e15, f15) = EverySecond.InTurn(e1, e5);
        var (e26, f26) = EverySecond.InTurn(e2, e6);
        var (e37, f37) = EverySecond.InTurn(e3, e7);
        var (even01, even23) = EverySecond.InTurn(e04, e26);
        var (odd01, odd23) = EverySecond.InTurn(e15, e37);
        (weights[0], weights[1]) = EverySecond.InTurn(even01, odd01);
        (weights[2], weights[3]) = EverySecond.InTurn(even23, odd23);
        (weights[4], weights[5]) = EverySecond.InTurn(EverySecond.InTurn(f04, f26).First, EverySecond.InTurn(f15, f37).First);
    }

    /// <summary>What a kernel's six by six pixels give, those that count for it and those that count against it apart.</summary>
    private readonly struct Sums
    {
        public Vector<float> For { get; init; }

        public Vector<float> WeightFor { get; init; }

        public Vector<float> Against { get; init; }

        public Vector<float> WeightAgainst { get; init; }

        /// <summary>Set for each lane that has read a pixel below zero.</summary>
        public Vector<int> AreNegative { get; init; }

        /// <summary>Whether these are the sums: where a pixel was not above zero, or no number, another way has to be gone.</summary>
        public bool Holds { get; init; }

        /// <summary>Whether every pixel was above zero.</summary>
        public bool AreAboveZero { get; init; }
    }

    // How the pixels of a tap are come by: one load where the lanes read neighbours, else one by one.
    private interface ISource
    {
        Vector<float> At(int offset);
    }

    private readonly ref struct Beside(ref float first) : ISource
    {
        private readonly ref float _first = ref first;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector<float> At(int offset) => Vector.LoadUnsafe(ref Unsafe.Add(ref _first, offset));
    }

    private readonly ref struct Gathered(ref float plane, ReadOnlySpan<int> starts) : ISource
    {
        private readonly ref float _plane = ref plane;
        private readonly ref int _starts = ref MemoryMarshal.GetReference(starts);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector<float> At(int offset)
        {
            ref var from = ref Unsafe.Add(ref _plane, offset);
            var low = Vector128.Create(
                Unsafe.Add(ref from, _starts), Unsafe.Add(ref from, Unsafe.Add(ref _starts, 1)), Unsafe.Add(ref from, Unsafe.Add(ref _starts, 2)), Unsafe.Add(ref from, Unsafe.Add(ref _starts, 3)));
            return Vector<float>.Count == 4
                ? low.AsVector()
                : Vector256.Create(low, Vector128.Create(
                    Unsafe.Add(ref from, Unsafe.Add(ref _starts, 4)), Unsafe.Add(ref from, Unsafe.Add(ref _starts, 5)), Unsafe.Add(ref from, Unsafe.Add(ref _starts, 6)), Unsafe.Add(ref from, Unsafe.Add(ref _starts, 7)))).AsVector();
        }
    }

    // Of a picture above zero: a pixel counts for the sum where its weight is above zero. Along an axis the second weight and the fifth are below, and the product of two that are below is above.
    private static Sums SumAboveZero<TSource>(TSource source, int width, ReadOnlySpan<Vector<float>> across, ReadOnlySpan<Vector<float>> down) where TSource : ISource, allows ref struct
    {
        var (a, wa, b, wb) = (Vector<float>.Zero, Vector<float>.Zero, Vector<float>.Zero, Vector<float>.Zero);
        var holds = Vector<int>.AllBitsSet;
        AddLine(source, 0, across, down[0], ref a, ref wa, ref b, ref wb, ref holds);
        AddLine(source, width, across, -down[1], ref b, ref wb, ref a, ref wa, ref holds);
        AddLine(source, 2 * width, across, down[2], ref a, ref wa, ref b, ref wb, ref holds);
        AddLine(source, 3 * width, across, down[3], ref a, ref wa, ref b, ref wb, ref holds);
        AddLine(source, 4 * width, across, -down[4], ref b, ref wb, ref a, ref wa, ref holds);
        AddLine(source, 5 * width, across, down[5], ref a, ref wa, ref b, ref wb, ref holds);
        var allHold = Vector.EqualsAll(holds, Vector<int>.AllBitsSet);
        return new Sums { For = a, WeightFor = wa, Against = b, WeightAgainst = wb, Holds = allHold, AreAboveZero = allHold };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddLine<TSource>(TSource source, int offset, ReadOnlySpan<Vector<float>> across, Vector<float> down,
        ref Vector<float> a, ref Vector<float> wa, ref Vector<float> b, ref Vector<float> wb, ref Vector<int> holds) where TSource : ISource, allows ref struct
    {
        Add(source.At(offset), across[0] * down, ref a, ref wa, ref holds);
        Take(source.At(offset + 1), across[1] * down, ref b, ref wb, ref holds);
        Add(source.At(offset + 2), across[2] * down, ref a, ref wa, ref holds);
        Add(source.At(offset + 3), across[3] * down, ref a, ref wa, ref holds);
        Take(source.At(offset + 4), across[4] * down, ref b, ref wb, ref holds);
        Add(source.At(offset + 5), across[5] * down, ref a, ref wa, ref holds);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add(Vector<float> value, Vector<float> weight, ref Vector<float> sum, ref Vector<float> weights, ref Vector<int> holds)
    {
        sum += weight * value;
        weights += weight;
        holds &= Vector.GreaterThan(value, Vector<float>.Zero);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Take(Vector<float> value, Vector<float> weight, ref Vector<float> sum, ref Vector<float> weights, ref Vector<int> holds)
    {
        sum -= weight * value;
        weights -= weight;
        holds &= Vector.GreaterThan(value, Vector<float>.Zero);
    }

    // Of any picture without gaps: a pixel counts against the sum where its product with the weight is below zero.
    private static Sums SumAny<TSource>(TSource source, int width, ReadOnlySpan<Vector<float>> across, ReadOnlySpan<Vector<float>> down) where TSource : ISource, allows ref struct
    {
        var (sum, weights, against, weightsAgainst) = (Vector<float>.Zero, Vector<float>.Zero, Vector<float>.Zero, Vector<float>.Zero);
        var (areNumbers, areNegative, areAboveZero) = (Vector<int>.AllBitsSet, Vector<int>.Zero, Vector<int>.AllBitsSet);
        for (var j = 0; j < Taps; j++)
        {
            for (var i = 0; i < Taps; i++)
            {
                var value = source.At((j * width) + i);
                var weight = across[i] * down[j];
                var product = weight * value;
                var isBelow = Vector.LessThan(product, Vector<float>.Zero);
                sum += Vector.AndNot(product, Vector.AsVectorSingle(isBelow));
                weights += Vector.AndNot(weight, Vector.AsVectorSingle(isBelow));
                against -= Vector.BitwiseAnd(product, Vector.AsVectorSingle(isBelow));
                weightsAgainst -= Vector.BitwiseAnd(weight, Vector.AsVectorSingle(isBelow));
                areNumbers &= Vector.Equals(value, value);
                areAboveZero &= Vector.GreaterThan(value, Vector<float>.Zero);
                // One with no weight at all is not read, one by one either.
                areNegative |= Vector.AndNot(Vector.LessThan(value, Vector<float>.Zero), Vector.Equals(weight, Vector<float>.Zero));
            }
        }
        return new Sums
        {
            For = sum,
            WeightFor = weights,
            Against = against,
            WeightAgainst = weightsAgainst,
            AreNegative = areNegative,
            Holds = Vector.EqualsAll(areNumbers, Vector<int>.AllBitsSet),
            AreAboveZero = Vector.EqualsAll(areAboveZero, Vector<int>.AllBitsSet),
        };
    }

    // Image.Lanczos3Finish for each lane. Something was read in every one: all of the kernel lies in the picture and none of it is without data.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> Finish(in Sums sums, float clampThreshold)
    {
        var (sum, weights, against, weightsAgainst) = (sums.For, sums.WeightFor, sums.Against, sums.WeightAgainst);
        var (one, nothing) = (Vector<float>.One, new Vector<float>(float.NaN));
        if (clampThreshold >= 1f)
        {
            return Quotient(sum, weights, against, weightsAgainst);
        }

        var isClamped = Vector.AndNot(Vector.GreaterThan(against, Vector<float>.Zero), sums.AreNegative);
        var threshold = new Vector<float>(clampThreshold);
        var ratio = against / sum;
        var isAll = isClamped & Vector.GreaterThanOrEqual(ratio, one);
        var past = (ratio - threshold) / new Vector<float>(1f - clampThreshold);
        var part = Vector.ConditionalSelect(isClamped & Vector.GreaterThan(ratio, threshold), one - (past * past), one);
        var values = Quotient(sum, weights, against * part, weightsAgainst * part);
        // Where what counts against it is as much as what counts for it, it is what counts for it alone, and nothing where nothing does.
        var alone = Vector.ConditionalSelect(Vector.GreaterThan(weights, Vector<float>.Zero), sum / weights, nothing);
        values = Vector.ConditionalSelect(isAll, alone, values);
        return Vector.ConditionalSelect(isClamped & Vector.Equals(sum, Vector<float>.Zero), Vector<float>.Zero, values);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> Quotient(Vector<float> sum, Vector<float> weights, Vector<float> against, Vector<float> weightsAgainst)
    {
        var weight = weights - weightsAgainst;
        return Vector.ConditionalSelect(Vector.GreaterThan(Vector.Abs(weight), new Vector<float>(1e-6f)), (sum - against) / weight, new Vector<float>(float.NaN));
    }
}

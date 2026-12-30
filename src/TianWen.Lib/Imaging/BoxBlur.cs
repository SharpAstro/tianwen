using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TianWen.Lib.Imaging;

/// <summary>A separable box blur, each window normalised by the pixels it covers (no padding).</summary>
/// <remarks>
/// A window runs along its row, or down its column, as one sum in double precision that gains a pixel in front and loses one behind. Each pixel therefore waits for the one before it, and that wait is
/// nearly all a plain loop does. Four rows go side by side instead, and all columns of a row at once, each with the operations of the plain loop in its order: every value is the plain loop's to the bit.
/// </remarks>
internal static class BoxBlur
{
    /// <summary>Three passes of the given radius, in place; approximately Gaussian.</summary>
    /// <param name="data">The picture, row by row.</param>
    /// <param name="width">Its width.</param>
    /// <param name="height">Its height.</param>
    /// <param name="radius">How many pixels a window reaches to either side.</param>
    /// <param name="scratch">Room for as many values as <paramref name="data"/> has.</param>
    public static void Thrice(Span<float> data, int width, int height, int radius, Span<float> scratch)
    {
        for (var pass = 0; pass < 3; pass++)
        {
            Rows(data, scratch, width, height, radius);
            Columns(scratch, data, width, height, radius);
        }
    }

    private static void Rows(ReadOnlySpan<float> src, Span<float> dst, int width, int height, int radius)
    {
        var y = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            // Four rows turned on their side: the four pixels of a column stand next to each other.
            using var turned = ArrayPoolHelper.Rent<float>(8 * width);
            var from = MemoryMarshal.Cast<float, Vector128<float>>(turned.AsSpan(0, 4 * width));
            var to = MemoryMarshal.Cast<float, Vector128<float>>(turned.AsSpan(4 * width, 4 * width));
            for (; y + 4 <= height; y += 4)
            {
                Turn(src.Slice(y * width, 4 * width), from, width);
                FourRows(from, to, radius);
                TurnBack(to, dst.Slice(y * width, 4 * width), width);
            }
        }
        for (; y < height; y++)
        {
            var row = y * width;
            var window = Math.Min(radius, width - 1);
            var sum = 0.0;
            for (var x = 0; x <= window; x++)
            {
                sum += src[row + x];
            }
            var count = window + 1;
            for (var x = 0; x < width; x++)
            {
                dst[row + x] = (float)(sum / count);
                var addX = x + radius + 1;
                var removeX = x - radius;
                if (addX < width)
                {
                    sum += src[row + addX];
                    count++;
                }
                if (removeX >= 0)
                {
                    sum -= src[row + removeX];
                    count--;
                }
            }
        }
    }

    private static void FourRows(ReadOnlySpan<Vector128<float>> src, Span<Vector128<float>> dst, int radius)
    {
        var width = src.Length;
        var window = Math.Min(radius, width - 1);
        var sum = Vector256<double>.Zero;
        for (var x = 0; x <= window; x++)
        {
            sum += Wide(src[x]);
        }
        var count = window + 1;
        for (var x = 0; x < width; x++)
        {
            dst[x] = Narrow(sum / Vector256.Create((double)count));
            var addX = x + radius + 1;
            var removeX = x - radius;
            if (addX < width)
            {
                sum += Wide(src[addX]);
                count++;
            }
            if (removeX >= 0)
            {
                sum -= Wide(src[removeX]);
                count--;
            }
        }
    }

    private static void Columns(ReadOnlySpan<float> src, Span<float> dst, int width, int height, int radius)
    {
        var window = Math.Min(radius, height - 1);
        using var rented = ArrayPoolHelper.Rent<double>(width);
        var sums = rented.AsSpan(0, width);
        sums.Clear();
        var count = window + 1;
        for (var y = 0; y <= window; y++)
        {
            NextRow(sums, 0.0, default, src.Slice(y * width, width), default);
        }
        for (var y = 0; y < height; y++)
        {
            var inverse = 1.0 / count;
            var added = y + radius + 1 < height ? src.Slice((y + radius + 1) * width, width) : default;
            var removed = y - radius >= 0 ? src.Slice((y - radius) * width, width) : default;
            NextRow(sums, inverse, dst.Slice(y * width, width), added, removed);
            count += (added.IsEmpty ? 0 : 1) - (removed.IsEmpty ? 0 : 1);
        }
    }

    // A row's values out of its columns' sums, and the sums on to the next row; each of the three only where it is given.
    private static void NextRow(Span<double> sums, double inverse, Span<float> dst, ReadOnlySpan<float> added, ReadOnlySpan<float> removed)
    {
        var x = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            for (; x + Vector256<double>.Count <= sums.Length; x += Vector256<double>.Count)
            {
                var sum = Vector256.Create<double>(sums[x..]);
                if (!dst.IsEmpty)
                {
                    Narrow(sum * inverse).CopyTo(dst[x..]);
                }
                if (!added.IsEmpty)
                {
                    sum += Wide(Vector128.Create(added[x..]));
                }
                if (!removed.IsEmpty)
                {
                    sum -= Wide(Vector128.Create(removed[x..]));
                }
                sum.CopyTo(sums[x..]);
            }
        }
        for (; x < sums.Length; x++)
        {
            if (!dst.IsEmpty)
            {
                dst[x] = (float)(sums[x] * inverse);
            }
            if (!added.IsEmpty)
            {
                sums[x] += added[x];
            }
            if (!removed.IsEmpty)
            {
                sums[x] -= removed[x];
            }
        }
    }

    private static void Turn(ReadOnlySpan<float> rows, Span<Vector128<float>> columns, int width)
    {
        var x = 0;
        for (; x + 4 <= width; x += 4)
        {
            Turned(Vector128.Create(rows[x..]), Vector128.Create(rows[(width + x)..]), Vector128.Create(rows[((2 * width) + x)..]), Vector128.Create(rows[((3 * width) + x)..]),
                out columns[x], out columns[x + 1], out columns[x + 2], out columns[x + 3]);
        }
        for (; x < width; x++)
        {
            columns[x] = Vector128.Create(rows[x], rows[width + x], rows[(2 * width) + x], rows[(3 * width) + x]);
        }
    }

    private static void TurnBack(ReadOnlySpan<Vector128<float>> columns, Span<float> rows, int width)
    {
        var x = 0;
        for (; x + 4 <= width; x += 4)
        {
            Turned(columns[x], columns[x + 1], columns[x + 2], columns[x + 3], out var first, out var second, out var third, out var fourth);
            first.CopyTo(rows[x..]);
            second.CopyTo(rows[(width + x)..]);
            third.CopyTo(rows[((2 * width) + x)..]);
            fourth.CopyTo(rows[((3 * width) + x)..]);
        }
        for (; x < width; x++)
        {
            for (var row = 0; row < 4; row++)
            {
                rows[(row * width) + x] = columns[x][row];
            }
        }
    }

    // Four by four values, rows for columns.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Turned(
        Vector128<float> a, Vector128<float> b, Vector128<float> c, Vector128<float> d,
        out Vector128<float> first, out Vector128<float> second, out Vector128<float> third, out Vector128<float> fourth)
    {
        var evenAb = EverySecond.Even(a, b);
        var evenCd = EverySecond.Even(c, d);
        var oddAb = EverySecond.Odd(a, b);
        var oddCd = EverySecond.Odd(c, d);
        first = EverySecond.Even(evenAb, evenCd);
        second = EverySecond.Even(oddAb, oddCd);
        third = EverySecond.Odd(evenAb, evenCd);
        fourth = EverySecond.Odd(oddAb, oddCd);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Wide(Vector128<float> four) => Vector256.Create(Vector128.WidenLower(four), Vector128.WidenUpper(four));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Narrow(Vector256<double> four) => Vector128.Narrow(four.GetLower(), four.GetUpper());
}

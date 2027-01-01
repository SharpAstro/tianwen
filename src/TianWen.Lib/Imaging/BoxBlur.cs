using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TianWen.Lib.Imaging;

/// <summary>A separable box blur, each window normalised by the pixels it covers (no padding).</summary>
/// <remarks>
/// <para>A window runs along its row, or down its column, as one sum in double precision that gains a pixel in front and loses one behind. Each pixel therefore waits for the one before it, and that wait is
/// nearly all a plain loop does. Four rows go side by side instead, and all columns of a row at once, each with the operations of the plain loop in its order: every value is the plain loop's to the bit.</para>
/// <para>The three passes follow each other down the picture: a row goes through all of them as soon as the rows under it that it needs have, and of each pass only the rows that a window still covers are
/// kept. A picture of nine megabytes went to memory and back six times, one pass after the other over all of it; now it is read once and written once.</para>
/// </remarks>
internal static class BoxBlur
{
    private const int Passes = 3, Together = 4;

    /// <summary>What takes a row of the blurred picture, from the first to the last; the row is the taker's until it returns.</summary>
    internal delegate void RowTaker(int y, ReadOnlySpan<float> row);

    /// <summary>Three passes of the given radius, in place; approximately Gaussian.</summary>
    /// <param name="data">The picture, row by row.</param>
    /// <param name="width">Its width.</param>
    /// <param name="height">Its height.</param>
    /// <param name="radius">How many pixels a window reaches to either side.</param>
    public static void Thrice(Span<float> data, int width, int height, int radius) => Thrice(data, data, null, width, height, radius);

    /// <summary>The same of a picture that stays as it is: each blurred row is handed to <paramref name="take"/> and kept nowhere.</summary>
    public static void Thrice(ReadOnlySpan<float> data, int width, int height, int radius, RowTaker take) => Thrice(data, default, take, width, height, radius);

    // Where the result goes into the picture itself, a row of it is written only once all rows that its windows cover have been read, and those lie below it.
    private static void Thrice(ReadOnlySpan<float> data, Span<float> result, RowTaker? take, int width, int height, int radius)
    {
        // Of a pass the rows a window covers, the next one, and the four that came last; and four of what it gives, for the next pass to take together.
        var held = Math.Min(height + Together - 1, (2 * radius) + 5 + Together - 1) / Together * Together;
        using var rows = ScratchMemory.Rent<float>(Passes * (held + Together) * width);
        using var sums = ArrayPoolHelper.Rent<double>(Passes * width);
        sums.AsSpan(0, Passes * width).Clear();
        var passes = new Follow(rows.AsSpan(), sums.AsSpan(0, Passes * width), stackalloc int[Passes], stackalloc int[Passes], result, take, width, height, radius, held);
        for (var y = 0; y < height; y += Together)
        {
            passes.Take(0, data.Slice(y * width, Math.Min(Together, height - y) * width));
        }
    }

    /// <summary>The three passes on their way down the picture.</summary>
    private readonly ref struct Follow(
        Span<float> rows, Span<double> sums, Span<int> taken, Span<int> given, Span<float> result, RowTaker? take, int width, int height, int radius, int held)
    {
        private readonly Span<float> _rows = rows;
        private readonly Span<double> _sums = sums;
        private readonly Span<int> _taken = taken;
        private readonly Span<int> _given = given;
        private readonly Span<float> _result = result;
        private readonly RowTaker? _take = take;
        private readonly int _width = width;
        private readonly int _height = height;
        private readonly int _radius = radius;
        private readonly int _held = held;

        /// <summary>Hands a pass its next rows, four or what is left; it gives on every row whose window they complete.</summary>
        public void Take(int pass, ReadOnlySpan<float> next)
        {
            var count = next.Length / _width;
            var first = _taken[pass];
            Rows(next, Held(pass, first, count), _width, count, _radius);
            var sums = _sums.Slice(pass * _width, _width);
            for (var y = first; y < first + count && y <= Math.Min(_radius, _height - 1); y++)
            {
                NextRow(sums, 0.0, default, Held(pass, y, 1), default);
            }
            _taken[pass] = first + count;
            for (var y = _given[pass]; y < _height && (y + _radius + 1 < _taken[pass] || _taken[pass] == _height); y = _given[pass])
            {
                var covered = Math.Min(_height - 1, y + _radius) - Math.Max(0, y - _radius) + 1;
                var place = y % Together;
                var isLast = pass == Passes - 1;
                var row = isLast && !_result.IsEmpty ? _result.Slice(y * _width, _width) : Given(pass, place, 1);
                NextRow(sums, 1.0 / covered, row, y + _radius + 1 < _height ? Held(pass, y + _radius + 1, 1) : default, y - _radius >= 0 ? Held(pass, y - _radius, 1) : default);
                _given[pass] = y + 1;
                if (isLast)
                {
                    _take?.Invoke(y, row);
                }
                else if (place == Together - 1 || y == _height - 1)
                {
                    Take(pass + 1, Given(pass, 0, place + 1));
                }
            }
        }

        // Rows of a pass that a window still covers: each keeps its place until another takes it, and four that come together lie side by side.
        private Span<float> Held(int pass, int y, int count) => _rows.Slice(((pass * (_held + Together)) + (y % _held)) * _width, count * _width);

        private Span<float> Given(int pass, int place, int count) => _rows.Slice(((pass * (_held + Together)) + _held + place) * _width, count * _width);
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

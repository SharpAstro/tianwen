using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>What a filter reads past the end of a line.</summary>
internal enum LineEdge
{
    /// <summary>The end sample again.</summary>
    Nearest,

    /// <summary>The line's other end: a circle.</summary>
    Wrap,
}

/// <summary>
/// The small filters the giant-star step reads its planes with. Its constants were chosen through scipy.ndimage, so these give
/// scipy's answers (<c>median_filter</c>, <c>gaussian_filter1d</c>, <c>map_coordinates</c> at order 1); the plane Gaussian is
/// <see cref="DigFill"/>'s, which already does.
/// </summary>
internal static class GiantFilters
{
    /// <summary>0 at or under <paramref name="from"/>, 1 from <paramref name="to"/> up, smooth between.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Step(double from, double to, double x)
    {
        var t = Math.Clamp((x - from) / (to - from), 0.0, 1.0);
        return t * t * (3 - (2 * t));
    }

    /// <summary>
    /// The middle value of the <paramref name="size"/> square about every pixel, the plane mirrored past its border. Read tile by
    /// tile: a tile's pixels are put in order once, and the square then moves over it a line at a time as a set of ranks, whose
    /// middle one is never far from the last pixel's.
    /// </summary>
    public static float[] Median(float[] src, int width, int height, int size)
    {
        const int tilePx = 96;
        var half = size / 2;
        var (across, down) = ((width + tilePx - 1) / tilePx, (height + tilePx - 1) / tilePx);
        var result = new float[src.Length];
        Parallel.For(0, across * down, () => new RankedTile(tilePx + (2 * half), size), (tile, _, ranks) =>
        {
            var (x0, y0) = (tile % across * tilePx, tile / across * tilePx);
            var (w, h) = (Math.Min(tilePx, width - x0), Math.Min(tilePx, height - y0));
            ranks.Take(src, width, height, x0 - half, y0 - half, w + (2 * half), h + (2 * half));
            // To the right, one down, to the left, one down.
            var x = 0;
            for (var y = 0; y < h; y++)
            {
                if (y > 0)
                {
                    ranks.Exchange(x, y - 1, x, y - 1 + size, alongX: true);
                }
                var step = (y & 1) == 0 ? 1 : -1;
                result[((y0 + y) * width) + x0 + x] = ranks.Middle();
                for (var k = 1; k < w; k++, x += step)
                {
                    ranks.Exchange(step > 0 ? x : x + size - 1, y, step > 0 ? x + size : x - 1, y, alongX: false);
                    result[((y0 + y) * width) + x0 + x + step] = ranks.Middle();
                }
            }
            return ranks;
        }, static _ => { });
        return result;
    }

    // A tile's pixels in order, and the square that moves over it: which ranks lie in it, 64 to a word.
    private sealed class RankedTile(int mostSide, int size)
    {
        private readonly float[] _values = new float[mostSide * mostSide];
        private readonly uint[] _keys = new uint[mostSide * mostSide];
        private readonly int[] _rank = new int[mostSide * mostSide];
        private readonly ulong[] _in = new ulong[((mostSide * mostSide) + 63) / 64];
        private readonly int _middle = size * size / 2;

        // Which pixel each rank is, and the same before the last pass of the sort.
        private int[] _order = new int[mostSide * mostSide], _before = new int[mostSide * mostSide];
        private int _side;

        // The word the middle one was last found in, and how many of the square's ranks lie in the words under it.
        private int _word, _under;

        /// <summary>Takes a tile of the plane and puts the square on its first pixels.</summary>
        public void Take(float[] src, int width, int height, int x0, int y0, int wide, int high)
        {
            _side = wide;
            var count = wide * high;
            for (var y = 0; y < high; y++)
            {
                var row = DigFill.Mirror(y0 + y, height) * width;
                for (var x = 0; x < wide; x++)
                {
                    var at = (y * wide) + x;
                    var value = src[row + DigFill.Mirror(x0 + x, width)];
                    // The bits of a float, taken as a whole number, are in the floats' order once the negative ones are turned over.
                    var bits = BitConverter.SingleToUInt32Bits(value);
                    (_values[at], _order[at], _keys[at]) = (value, at, (bits >> 31) != 0 ? ~bits : bits | 0x8000_0000u);
                }
            }
            Sort(count);
            for (var k = 0; k < count; k++)
            {
                _rank[_order[k]] = k;
            }
            Array.Clear(_in);
            (_word, _under) = (0, 0);
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var rank = _rank[(y * wide) + x];
                    _in[rank >> 6] |= 1ul << (rank & 63);
                }
            }
        }

        // By eleven bits of the key at a time, the lowest first.
        private void Sort(int count)
        {
            const int bits = 11, buckets = 1 << bits;
            Span<int> start = stackalloc int[buckets];
            for (var shift = 0; shift < 32; shift += bits)
            {
                start.Clear();
                foreach (var key in _keys.AsSpan(0, count))
                {
                    start[(int)(key >> shift) & (buckets - 1)]++;
                }
                var sum = 0;
                for (var b = 0; b < buckets; b++)
                {
                    (start[b], sum) = (sum, sum + start[b]);
                }
                (_order, _before) = (_before, _order);
                foreach (var at in _before.AsSpan(0, count))
                {
                    _order[start[(int)(_keys[at] >> shift) & (buckets - 1)]++] = at;
                }
            }
        }

        /// <summary>One line of the square's pixels leaves and another comes in: a row where <paramref name="alongX"/>, else a column.</summary>
        public void Exchange(int leavesX, int leavesY, int entersX, int entersY, bool alongX)
        {
            var (rank, set, word, under) = (_rank, _in, _word, _under);
            var step = alongX ? 1 : _side;
            var (leaves, enters) = ((leavesY * _side) + leavesX, (entersY * _side) + entersX);
            for (var k = 0; k < size; k++, leaves += step, enters += step)
            {
                var (gone, come) = (rank[leaves], rank[enters]);
                set[gone >> 6] &= ~(1ul << (gone & 63));
                set[come >> 6] |= 1ul << (come & 63);
                // The top bit of the difference: whether each lies in a word under the middle one's.
                under += (((come >> 6) - word) >>> 31) - (((gone >> 6) - word) >>> 31);
            }
            _under = under;
        }

        /// <summary>The square's middle value.</summary>
        public float Middle()
        {
            while (_under > _middle)
            {
                _under -= BitOperations.PopCount(_in[--_word]);
            }
            var inWord = BitOperations.PopCount(_in[_word]);
            while (_under + inWord <= _middle)
            {
                _under += inWord;
                inWord = BitOperations.PopCount(_in[++_word]);
            }
            var word = _in[_word];
            for (var skip = _middle - _under; skip > 0; skip--)
            {
                word &= word - 1;
            }
            return _values[_order[(_word << 6) + BitOperations.TrailingZeroCount(word)]];
        }
    }

    /// <summary>The plane less its <paramref name="size"/> square median: what is smaller than the square.</summary>
    public static float[] HighPass(float[] src, int width, int height, int size)
    {
        var result = Median(src, width, height, size);
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = src[i] - result[i];
        }
        return result;
    }

    /// <summary>The running median of a line over an odd <paramref name="size"/>.</summary>
    public static void RunningMedian(ReadOnlySpan<float> line, Span<float> result, int size, LineEdge edge)
    {
        var half = size / 2;
        var window = new float[size];
        for (var k = 0; k < size; k++)
        {
            window[k] = line[At(k - half, line.Length, edge)];
        }
        Array.Sort(window);
        result[0] = window[half];
        for (var i = 1; i < line.Length; i++)
        {
            var leaves = line[At(i - 1 - half, line.Length, edge)];
            var enters = line[At(i + half, line.Length, edge)];
            if (leaves != enters)
            {
                Replace(window, leaves, enters);
            }
            result[i] = window[half];
        }
    }

    private static void Replace(float[] sorted, float leaves, float enters)
    {
        var at = Array.BinarySearch(sorted, leaves);
        if (enters > leaves)
        {
            while (at + 1 < sorted.Length && sorted[at + 1] < enters)
            {
                sorted[at] = sorted[at + 1];
                at++;
            }
        }
        else
        {
            while (at > 0 && sorted[at - 1] > enters)
            {
                sorted[at] = sorted[at - 1];
                at--;
            }
        }
        sorted[at] = enters;
    }

    /// <summary>A line under a Gaussian of <paramref name="sigma"/> samples, cut at four sigmas.</summary>
    public static double[] Smooth(ReadOnlySpan<double> line, double sigma, LineEdge edge)
    {
        var kernel = DigFill.GaussianKernel(sigma);
        var radius = kernel.Length / 2;
        var result = new double[line.Length];
        for (var i = 0; i < line.Length; i++)
        {
            var sum = line[i] * kernel[radius];
            for (var j = radius; j >= 1; j--)
            {
                sum += (line[At(i - j, line.Length, edge)] + line[At(i + j, line.Length, edge)]) * kernel[radius - j];
            }
            result[i] = sum;
        }
        return result;
    }

    /// <summary>How fast a plane rises along x or along y, per pixel, under a Gaussian of <paramref name="sigma"/> pixels.</summary>
    public static float[] Slope(float[] src, int width, int height, double sigma, bool alongX)
    {
        var kernel = DigFill.GaussianKernel(sigma);
        var radius = kernel.Length / 2;
        var rise = new double[kernel.Length];
        for (var k = 0; k < rise.Length; k++)
        {
            rise[k] = (k - radius) / (sigma * sigma) * kernel[k];
        }
        var (across, down) = alongX ? (rise, kernel) : (kernel, rise);
        var between = new double[src.Length];
        var result = new float[src.Length];
        Parallel.For(0, height, y =>
        {
            for (var x = 0; x < width; x++)
            {
                var sum = 0.0;
                for (var k = 0; k < down.Length; k++)
                {
                    sum += down[k] * src[(DigFill.Mirror(y + k - radius, height) * width) + x];
                }
                between[(y * width) + x] = sum;
            }
        });
        Parallel.For(0, height, y =>
        {
            for (var x = 0; x < width; x++)
            {
                var sum = 0.0;
                for (var k = 0; k < across.Length; k++)
                {
                    sum += across[k] * between[(y * width) + DigFill.Mirror(x + k - radius, width)];
                }
                result[(y * width) + x] = (float)sum;
            }
        });
        return result;
    }

    /// <summary>The sample a line reads at <paramref name="i"/>, which may lie past either end.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int At(int i, int count, LineEdge edge)
        => (uint)i < (uint)count ? i
            : edge == LineEdge.Wrap ? ((i % count) + count) % count
            : i < 0 ? 0 : count - 1;

    /// <summary>The plane between its pixels, its border repeated past the edge.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Between(float[] plane, int width, int height, double x, double y)
    {
        x = Math.Clamp(x, 0, width - 1);
        y = Math.Clamp(y, 0, height - 1);
        var (left, up) = ((int)x, (int)y);
        var right = left + 1 < width ? 1 : 0;
        var down = up + 1 < height ? width : 0;
        var (fx, fy) = (x - left, y - up);
        var at = (up * width) + left;
        return (((plane[at] * (1 - fx)) + (plane[at + right] * fx)) * (1 - fy))
            + (((plane[at + down] * (1 - fx)) + (plane[at + down + right] * fx)) * fy);
    }

    /// <summary>The set grown by its four neighbours, <paramref name="times"/> times.</summary>
    public static bool[] Grow(bool[] set, int width, int height, int times)
    {
        for (var k = 0; k < times; k++)
        {
            set = DigFill.Dilate(set, width, height);
        }
        return set;
    }

    /// <summary>What of <paramref name="within"/> touches <paramref name="seeds"/>, across sides and corners, the seeds with it.</summary>
    public static bool[] Spread(bool[] seeds, bool[] within, int width, int height)
    {
        var reached = new bool[seeds.Length];
        var open = new System.Collections.Generic.Stack<int>();
        for (var i = 0; i < seeds.Length; i++)
        {
            if (seeds[i])
            {
                reached[i] = true;
                open.Push(i);
            }
        }
        while (open.TryPop(out var at))
        {
            var (x, y) = (at % width, at / width);
            for (var ny = Math.Max(0, y - 1); ny <= Math.Min(height - 1, y + 1); ny++)
            {
                for (var nx = Math.Max(0, x - 1); nx <= Math.Min(width - 1, x + 1); nx++)
                {
                    var next = (ny * width) + nx;
                    if (within[next] && !reached[next])
                    {
                        reached[next] = true;
                        open.Push(next);
                    }
                }
            }
        }
        return reached;
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging;

/// <summary>
/// The stripe a colour camera's stack can carry from one pixel to the next: every second row of a colour above the rows between, every
/// second column, or every second field of a checkerboard (#2815). Where the frames that fed them differ, so do their levels.
/// </summary>
/// <remarks>
/// <para><b>Block by block, because it turns over.</b> The rows that stand high on the left of a photo can stand low on its right, so one
/// reading of the whole photo, or of its middle, finds nothing. Each <see cref="BlockSize"/> px block is read by itself and the photo's
/// reading is their root mean square, in the grain's size.</para>
/// <para><b>Stars and slopes do not count.</b> A pixel is held against the mean of its two neighbours across the pattern, and a block's
/// reading is the median of that. The grain is taken between pixels two apart, which stand on the same side of every pattern.</para>
/// </remarks>
public static class PixelStripes
{
    /// <summary>At or over this share of the grain a stack is striped. A clean one reads 0.01 to 0.02, so one over the bar has a cause, long
    /// before a person can see it: enlarged four times, a stripe of 0.4 did not show and one of 0.9 did.</summary>
    public const double Bar = 0.1;

    /// <summary>A block's side, pixels: its own noise reads 0.008.</summary>
    public const int BlockSize = 256;

    /// <summary>The least share of a block's pixels that must be numbers for it to be read.</summary>
    private const double LeastCovered = 0.95;

    /// <summary>The patterns, in the order a <see cref="Block"/> reads them.</summary>
    public static IReadOnlyList<string> Patterns { get; } = ["rows", "columns", "checkerboard"];

    /// <summary>The strongest pattern of a photo: its size in the grain's, and the colour and pattern it is in.</summary>
    public readonly record struct Reading(double Size, int Channel, int Pattern)
    {
        /// <summary>Whether the photo is striped (<see cref="Bar"/>). A photo too small or too empty to read is not.</summary>
        public bool IsStriped => Size >= Bar;

        /// <summary>For a person: <c>45 % of the grain (red rows)</c>.</summary>
        public override string ToString() => double.IsNaN(Size) ? "not read"
            : string.Create(CultureInfo.InvariantCulture, $"{Size * 100:F1} % of the grain ({(Channel switch { 0 => "red", 1 => "green", _ => "blue" })} {Patterns[Pattern]})");
    }

    /// <summary>
    /// One block's three patterns, each the level of its even rows, columns or fields over the odd ones' in the size of the block's grain;
    /// null where too little of it are numbers, or it has no grain (a canvas ring). The block lies inside the plane.
    /// </summary>
    public static (float Rows, float Columns, float Checkerboard)? Block(ReadOnlySpan<float> plane, int width, int x0, int y0, int size)
        => new Reader(size).Read(plane, width, x0, y0);

    /// <summary>The photo's reading, from every whole block of <paramref name="blockSize"/> pixels, or from the photo as one block where it is
    /// smaller; a photo of one colour has none, its rows being fed alike.</summary>
    public static Reading Measure(Image image, int blockSize = BlockSize)
    {
        if (image.ChannelCount < 3)
        {
            return new Reading(double.NaN, 0, 0);
        }
        var size = Math.Min(blockSize, Math.Min(image.Width, image.Height));
        var (across, down) = (image.Width / size, image.Height / size);
        var blocks = new (float, float, float)?[3][];
        for (var c = 0; c < blocks.Length; c++)
        {
            var read = blocks[c] = new (float, float, float)?[across * down];
            var channel = c;
            Parallel.For(0, read.Length, () => new Reader(size), (i, _, reader) =>
            {
                read[i] = reader.Read(image.GetChannelSpan(channel), image.Width, i % across * size, i / across * size);
                return reader;
            }, static _ => { });
        }
        return OfBlocks(blocks);
    }

    /// <summary>One reading from each colour's blocks: the pattern whose root mean square over the blocks is the largest.</summary>
    public static Reading OfBlocks(IEnumerable<IEnumerable<(float Rows, float Columns, float Checkerboard)?>> byChannel)
    {
        var worst = new Reading(double.NaN, 0, 0);
        foreach (var (channel, blocks) in byChannel.Index())
        {
            Span<double> squares = [0, 0, 0];
            var n = 0;
            foreach (var block in blocks)
            {
                if (block is var (rows, columns, checkerboard))
                {
                    squares[0] += (double)rows * rows;
                    squares[1] += (double)columns * columns;
                    squares[2] += (double)checkerboard * checkerboard;
                    n++;
                }
            }
            for (var p = 0; n > 0 && p < squares.Length; p++)
            {
                var size = Math.Sqrt(squares[p] / n);
                if (!(worst.Size >= size))
                {
                    worst = new Reading(size, channel, p);
                }
            }
        }
        return worst;
    }

    /// <summary>Reads blocks one after another in buffers of its own.</summary>
    private sealed class Reader(int size)
    {
        private readonly float[] _values = new float[size * size];

        public (float Rows, float Columns, float Checkerboard)? Read(ReadOnlySpan<float> plane, int width, int x0, int y0)
        {
            var origin = (y0 * width) + x0;
            var finite = 0;
            var n = 0;
            for (var y = 0; y < size; y++)
            {
                var row = plane.Slice(origin + (y * width), size);
                for (var x = 0; x < size; x++)
                {
                    finite += float.IsFinite(row[x]) ? 1 : 0;
                    if (x + 2 < size && MathF.Abs(row[x + 2] - row[x]) is var d && float.IsFinite(d))
                    {
                        _values[n++] = d;
                    }
                }
            }
            if (finite < LeastCovered * size * size || n == 0)
            {
                return null;
            }
            // A difference of two pixels spreads by root two of one's.
            var grain = StatisticsHelper.MedianFast(_values.AsSpan(0, n)) * 1.4826f / MathF.Sqrt(2f);
            return grain > 0f
                ? (Contrast(plane, width, origin, width, 0, 1) / grain, Contrast(plane, width, origin, 1, 1, 0) / grain,
                    Contrast(plane, width, origin, 1, 1, 1) / grain)
                : null;
        }

        // The median of each pixel less the mean of its neighbours one step before and after, counted the other way round on the odd side of
        // the pattern: a pixel is on it where (column times x + row times y) is odd.
        private float Contrast(ReadOnlySpan<float> plane, int width, int origin, int step, int column, int row)
        {
            var n = 0;
            var (left, top) = step == 1 ? (1, 0) : (0, 1);
            for (var y = top; y < size - top; y++)
            {
                for (var x = left; x < size - left; x++)
                {
                    var at = origin + (y * width) + x;
                    var d = plane[at] - (0.5f * (plane[at - step] + plane[at + step]));
                    if (float.IsFinite(d))
                    {
                        _values[n++] = (((column * x) + (row * y)) & 1) == 0 ? d : -d;
                    }
                }
            }
            return StatisticsHelper.MedianFast(_values.AsSpan(0, n));
        }
    }
}

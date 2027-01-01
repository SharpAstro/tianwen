using System;
using System.Numerics;

namespace TianWen.Lib.Imaging;

/// <summary>A plane's dark places filled up, or its bright ones cut down, as far as a disc of a given radius does not fit into them: a closing and an opening.</summary>
/// <remarks>
/// <para>The closing of a place is the least, over all discs that hold it, of the greatest value in the disc. A dark lane narrower than the disc comes out as bright as what lies on both sides of it. Beside a
/// bright thing there is always a disc that holds the place and not the thing, so the place keeps its value. A blurred copy cannot do that: it is brighter than the place on any side of a bright thing.</para>
/// <para>The disc is an octagon, a run along the rows, one down the columns and one along each diagonal, and a run doubles what it has seen with every pass: a radius of 64 takes some fifty passes over the
/// plane, whole vectors at a time, where every pixel of the disc would take twelve thousand.</para>
/// <para>Beyond the plane, and where it is NaN, there is nothing. A dark strip along the edge is open to that side and stays as it is; a lane that runs out of the picture is filled up to the edge.</para>
/// </remarks>
internal static class GreyMorphology
{
    /// <summary>Fills up what is darker than its surroundings and narrower than the disc.</summary>
    /// <param name="plane">The plane, row by row; NaN where it holds nothing, and there the answer is NaN too.</param>
    /// <param name="width">Its width.</param>
    /// <param name="height">Its height.</param>
    /// <param name="radius">The disc's radius; 1 and up. One of 2 reaches 3, for an octagon has no less with both of its slanted runs.</param>
    /// <param name="closed">Takes the answer; it may be <paramref name="plane"/> itself.</param>
    public static void Close(ReadOnlySpan<float> plane, int width, int height, int radius, Span<float> closed) => Filter<Greatest, Least>(plane, width, height, radius, closed);

    /// <summary>Cuts down what is brighter than its surroundings and narrower than the disc, as <see cref="Close"/> fills up what is darker.</summary>
    public static void Open(ReadOnlySpan<float> plane, int width, int height, int radius, Span<float> opened) => Filter<Least, Greatest>(plane, width, height, radius, opened);

    /// <summary>How far the straight and the slanted runs of the octagon for <paramref name="radius"/> reach to either side.</summary>
    internal static (int Straight, int Slanted) OctagonOf(int radius) => (Math.Max(1, (int)MathF.Round(radius * 0.414f)), Math.Max(1, (int)MathF.Round(radius * 0.293f)));

    private static void Filter<TFirst, TThen>(ReadOnlySpan<float> plane, int width, int height, int radius, Span<float> result)
        where TFirst : struct, IExtreme where TThen : struct, IExtreme
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(radius, 1);
        var (straight, slanted) = OctagonOf(radius);
        // The first runs look back and the second ones ahead by as much, so the answer stands where the plane stood, and only what lies ahead of the plane needs room: below it, to its right, and to
        // its left by the run that slants that way.
        var left = 2 * slanted;
        var stride = left + width + (2 * (straight + slanted));
        var rows = height + (2 * straight) + (4 * slanted);
        using var block = ScratchMemory.Rent<float>(stride * rows);
        using var spare = ScratchMemory.Rent<float>(stride);
        var work = new Plane(block.AsSpan(), spare.AsSpan(), stride, rows);
        block.AsSpan().Fill(TFirst.Nothing);
        for (var y = 0; y < height; y++)
        {
            var from = plane.Slice(y * width, width);
            var to = work.Row(y).Slice(left, width);
            for (var x = 0; x < width; x++)
            {
                if (!float.IsNaN(from[x]))
                {
                    to[x] = from[x];
                }
            }
        }

        work.LookBack<TFirst>(down: 0, across: 1, straight);
        work.LookBack<TFirst>(down: 1, across: 0, straight);
        work.LookBack<TFirst>(down: 1, across: 1, slanted);
        work.LookBack<TFirst>(down: 1, across: -1, slanted);
        work.LookAhead<TThen>(down: 0, across: 1, straight);
        work.LookAhead<TThen>(down: 1, across: 0, straight);
        work.LookAhead<TThen>(down: 1, across: 1, slanted);
        work.LookAhead<TThen>(down: 1, across: -1, slanted);

        for (var y = 0; y < height; y++)
        {
            var was = plane.Slice(y * width, width);
            var from = work.Row(y).Slice(left, width);
            var to = result.Slice(y * width, width);
            for (var x = 0; x < width; x++)
            {
                to[x] = float.IsNaN(was[x]) ? float.NaN : from[x];
            }
        }
    }

    /// <summary>The plane with the room round it that the runs need.</summary>
    private readonly ref struct Plane(Span<float> values, Span<float> spare, int stride, int rows)
    {
        private readonly Span<float> _values = values;
        private readonly Span<float> _spare = spare;
        private readonly int _stride = stride;
        private readonly int _rows = rows;

        public Span<float> Row(int y) => _values.Slice(y * _stride, _stride);

        /// <summary>Gives each place the extreme of itself and of the <c>2 * reach</c> places before it in the run's direction.</summary>
        public void LookBack<T>(int down, int across, int reach) where T : struct, IExtreme
        {
            for (int seen = 0, want = 2 * reach; seen < want;)
            {
                var step = Math.Min(seen + 1, want - seen);
                // From below, so the row that is read has not been written yet.
                for (var y = _rows - 1; y >= step * down; y--)
                {
                    Take<T>(y, y - (step * down), -step * across);
                }

                seen += step;
            }
        }

        /// <summary>The same with the places after it.</summary>
        public void LookAhead<T>(int down, int across, int reach) where T : struct, IExtreme
        {
            for (int seen = 0, want = 2 * reach; seen < want;)
            {
                var step = Math.Min(seen + 1, want - seen);
                for (var y = 0; y < _rows - (step * down); y++)
                {
                    Take<T>(y, y + (step * down), step * across);
                }

                seen += step;
            }
        }

        // Each place of a row takes the one of another row, or of its own, that lies `offset` to its right.
        private void Take<T>(int y, int from, int offset) where T : struct, IExtreme
        {
            var source = Row(from);
            if (from == y)
            {
                source.CopyTo(_spare);
                source = _spare;
            }

            var count = _stride - Math.Abs(offset);
            if (count > 0)
            {
                Extreme<T>(Row(y).Slice(Math.Max(0, -offset), count), source.Slice(Math.Max(0, offset), count));
            }
        }
    }

    private static void Extreme<T>(Span<float> values, ReadOnlySpan<float> others) where T : struct, IExtreme
    {
        var i = 0;
        for (; i <= values.Length - Vector<float>.Count; i += Vector<float>.Count)
        {
            T.Of(new Vector<float>(values[i..]), new Vector<float>(others[i..])).CopyTo(values[i..]);
        }

        for (; i < values.Length; i++)
        {
            values[i] = T.Of(values[i], others[i]);
        }
    }

    private interface IExtreme
    {
        /// <summary>What a place without a value counts as: it never is the extreme.</summary>
        static abstract float Nothing { get; }

        static abstract float Of(float a, float b);

        static abstract Vector<float> Of(Vector<float> a, Vector<float> b);
    }

    private readonly struct Greatest : IExtreme
    {
        public static float Nothing => float.NegativeInfinity;

        public static float Of(float a, float b) => a > b ? a : b;

        public static Vector<float> Of(Vector<float> a, Vector<float> b) => Vector.MaxNative(a, b);
    }

    private readonly struct Least : IExtreme
    {
        public static float Nothing => float.PositiveInfinity;

        public static float Of(float a, float b) => a < b ? a : b;

        public static Vector<float> Of(Vector<float> a, Vector<float> b) => Vector.MinNative(a, b);
    }
}

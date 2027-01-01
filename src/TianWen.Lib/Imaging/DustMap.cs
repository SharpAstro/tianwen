using System;
using System.Runtime.Intrinsics;

namespace TianWen.Lib.Imaging;

/// <summary>
/// Where the dark structures of a picture lie, dust before a nebula and dark clouds before a field of stars: for each square of four by four pixels how much darker it is than the light round it, and how
/// bright that light is (<see cref="DustLanes"/>). They are drawn darker by it, in a picture that is written (<see cref="Image.DarkenDust"/>) and in one that is only shown
/// (<see cref="StretchUniforms.Dust"/>).
/// </summary>
/// <remarks>It holds two numbers for sixteen pixels, a twenty-fourth of what a picture in three colours takes.</remarks>
public sealed class DustMap
{
    /// <summary>
    /// What the depth of a place is multiplied by at an amount of 1, at which a lane comes out about twice as deep as it is. That is more than once, for the depth is found with care: what may be chance is left
    /// out of it, and the light round a place is that of its darker side.
    /// </summary>
    internal const float DepthsPerAmount = 2f;

    private readonly ReadOnlyMemory<float> _cells;
    private readonly int _left;
    private readonly int _top;

    /// <param name="cells">What <see cref="DustLanes.Find"/> wrote.</param>
    /// <param name="columns">How many squares lie beside each other.</param>
    /// <param name="rows">How many lie below each other.</param>
    /// <param name="left">Where the picture that is drawn begins in the one the map was made of, px across.</param>
    /// <param name="top">The same, px down.</param>
    internal DustMap(ReadOnlyMemory<float> cells, int columns, int rows, int left = 0, int top = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cells.Length, 2 * columns * rows);
        (_cells, Columns, Rows, _left, _top) = (cells, columns, rows, left, top);
    }

    /// <summary>How many squares lie beside each other.</summary>
    public int Columns { get; }

    /// <summary>How many squares lie below each other.</summary>
    public int Rows { get; }

    /// <summary>
    /// The squares, row after row, two numbers for each: the natural logarithm of its light over the light round it (0 where it is not darker), and how bright the light round it is.
    /// </summary>
    public ReadOnlySpan<float> Cells => _cells.Span[..(2 * Columns * Rows)];

    /// <summary>
    /// Looks for the dark structures of a picture as a stretch shows it, up to a sixth of its shorter side wide. No second picture is made for that: a few rows at a time are stretched, read and forgotten.
    /// </summary>
    /// <param name="picture">The picture that the stretch is given.</param>
    /// <param name="stars">Stars that are in <paramref name="picture"/> and are taken off it before the stretch, a star split's; or null.</param>
    /// <param name="stretch">What shows it. Of its stages only those before the dust count (<see cref="StretchUniforms.BeforeTheDust"/>).</param>
    /// <param name="background">The stretched sky, as the render is given it: the background reduce goes by it.</param>
    internal static DustMap Of(Image picture, Image? stars, StretchUniforms stretch, float background)
    {
        var (columns, rows) = DustLanes.GridOf(picture.Width, picture.Height);
        var cells = new float[2 * columns * rows];
        var shown = stretch.BeforeTheDust;
        DustLanes.Find(picture.Width, picture.Height, picture.AbsentPixels(), (from, count, light) => picture.StretchedLight(stars, shown, background, from, count, light),
            DustLanes.WidestOf(picture.Width, picture.Height), cells);
        return new DustMap(cells, columns, rows);
    }

    /// <summary>The same map for a part of the picture that is drawn by itself, whose first pixel is the picture's at (<paramref name="left"/>, <paramref name="top"/>).</summary>
    internal DustMap CutTo(int left, int top) => new(_cells, Columns, Rows, _left + left, _top + top);

    /// <summary>How many numbers <see cref="Row"/> needs to work in.</summary>
    internal int ScratchLength => 2 * ((DustLanes.Cell * Columns) + Columns + (2 * CellSpline.Reach));

    /// <summary>What the dark structures leave the pixels of a row, made darker by <paramref name="amount"/>. It lives in <paramref name="scratch"/> until the next row is asked for.</summary>
    internal DustRow Row(int y, float amount, Span<float> scratch)
    {
        var pixels = DustLanes.Cell * Columns;
        var kept = scratch[..pixels];
        var round = scratch.Slice(pixels, pixels);
        var cells = scratch.Slice(2 * pixels, 2 * (Columns + (2 * CellSpline.Reach)));
        CellSpline.Row(Cells, Columns, Rows, _top + y, cells);

        var strength = DepthsPerAmount * amount;
        for (var column = 0; column < Columns; column++)
        {
            // The exponential of 0 comes out a digit off 1 on some processors. What is not dark keeps its light to the last bit, and nothing gets brighter.
            var depth = CellSpline.Four(cells, column, 0) * strength;
            Vector128.ConditionalSelect(Vector128.LessThan(depth, Vector128<float>.Zero), Vector128.Min(Vector128.Exp(depth), Vector128<float>.One), Vector128<float>.One)
                .CopyTo(kept.Slice(column * DustLanes.Cell, DustLanes.Cell));
            CellSpline.Four(cells, column, 1).CopyTo(round.Slice(column * DustLanes.Cell, DustLanes.Cell));
        }

        return new DustRow(kept[_left..], round[_left..]);
    }

    /// <summary>A map of cells of <see cref="DustLanes.Cell"/> pixels, two numbers each, read at the middles of the pixels, as a cubic B-spline over the cells' middles: it has no edges where one cell ends and the
    /// next begins. Beyond the map its outermost cells go on. The shader's <c>dustKept</c> reads the same spline.</summary>
    private static class CellSpline
    {
        /// <summary>How many cells to either side of its own a pixel's value takes from.</summary>
        public const int Reach = 2;

        // For each of the five cells round a pixel's own, what it counts for the four pixels of a cell.
        private static readonly Vector128<float>[] Counts = CountsOf();

        /// <summary>The map at the height of a row of pixels, with <see cref="Reach"/> cells more at either end.</summary>
        public static void Row(ReadOnlySpan<float> map, int columns, int rows, int y, Span<float> row)
        {
            var (own, phase) = (y / DustLanes.Cell, y % DustLanes.Cell);
            var middle = row.Slice(2 * Reach, 2 * columns);
            middle.Clear();
            for (var k = -Reach; k <= Reach; k++)
            {
                var cells = map.Slice(Math.Clamp(own + k, 0, rows - 1) * 2 * columns, 2 * columns);
                var count = Counts[k + Reach][phase];
                for (var i = 0; i < middle.Length; i++)
                {
                    middle[i] += count * cells[i];
                }
            }

            for (var beyond = 0; beyond < Reach; beyond++)
            {
                middle[..2].CopyTo(row.Slice(2 * beyond, 2));
                middle[^2..].CopyTo(row.Slice(row.Length - 2 - (2 * beyond), 2));
            }
        }

        /// <summary>One of the two numbers at the four pixels of a cell of a row that <see cref="Row"/> made.</summary>
        public static Vector128<float> Four(ReadOnlySpan<float> row, int column, int which)
        {
            var sum = Vector128<float>.Zero;
            for (var k = 0; k <= 2 * Reach; k++)
            {
                sum += Counts[k] * row[(2 * (column + k)) + which];
            }

            return sum;
        }

        private static Vector128<float>[] CountsOf()
        {
            var counts = new float[(2 * Reach) + 1, DustLanes.Cell];
            for (var phase = 0; phase < DustLanes.Cell; phase++)
            {
                // Where the pixel lies between the middles of two cells, and the first of the four cells it takes from.
                var place = ((phase + 0.5f) / DustLanes.Cell) - 0.5f;
                var first = place < 0 ? 0 : 1;
                var u = place < 0 ? place + 1 : place;
                ReadOnlySpan<float> shares = [(1 - u) * (1 - u) * (1 - u) / 6, ((3 * u * u * u) - (6 * u * u) + 4) / 6, ((-3 * u * u * u) + (3 * u * u) + (3 * u) + 1) / 6, u * u * u / 6];
                for (var k = 0; k < shares.Length; k++)
                {
                    counts[first + k, phase] = shares[k];
                }
            }

            var vectors = new Vector128<float>[(2 * Reach) + 1];
            for (var k = 0; k < vectors.Length; k++)
            {
                vectors[k] = Vector128.Create(counts[k, 0], counts[k, 1], counts[k, 2], counts[k, 3]);
            }

            return vectors;
        }
    }
}

/// <summary>What the dark structures of a picture leave the pixels of one row (<see cref="DustMap.Row"/>). Its default leaves them as they are.</summary>
internal readonly ref struct DustRow(ReadOnlySpan<float> kept, ReadOnlySpan<float> round)
{
    private readonly ReadOnlySpan<float> _kept = kept;
    private readonly ReadOnlySpan<float> _round = round;

    /// <summary>Whether no pixel is made darker.</summary>
    public bool IsNone => _kept.IsEmpty;

    /// <summary>
    /// The share of its light that a pixel keeps which is <paramref name="own"/> bright, the mean of its colours. One that is brighter than what lies round the structure, a star in front of it, loses only what
    /// the dark behind it loses. The shader's <c>dustKept</c> must agree.
    /// </summary>
    public float Of(int x, float own) => own > _round[x] ? 1f - ((1f - _kept[x]) * _round[x] / own) : _kept[x];
}

using System;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TianWen.Lib.Imaging;

public partial class Image
{
    // At an amount of 1 a lane comes out about twice as deep as it is. Its depth is taken twice for that, for it is found with care: what may be chance is left out of it, and the light round a place is that of its
    // darker side.
    private const float DepthsPerAmount = 2f;

    /// <summary>
    /// This picture, a stretched one, with its dark structures made darker: dust before a nebula, dark clouds before a field of stars. Sky beside something bright is no dark structure and stays as it is
    /// (<see cref="DustLanes"/>).
    /// </summary>
    /// <remarks>
    /// Every colour of a pixel is multiplied by the same factor, so its hue stays and its noise shrinks with its light. A pixel that is brighter than what lies round the structure, a star in front of it, loses
    /// only what the dark behind it loses. Where there is no dark structure the picture stays as it is to the last bit.
    /// </remarks>
    /// <param name="amount">How much deeper: at 1 a lane comes out about twice as deep, one at 70 % of the light beside it at about half of it. 0 and up.</param>
    /// <param name="widest">The widest structure that is made darker, px, of which one a quarter as wide or less counts in full; null for a sixth of the picture's shorter side. One past
    /// <see cref="DustLanes.MostWidthOf"/> counts as that.</param>
    /// <param name="done">How much of the picture became darker, and by how much at most.</param>
    public Image DarkenDust(float amount, int? widest, out DarkenedDust done)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(amount);
        var (columns, rows) = DustLanes.GridOf(Width, Height);
        using var depthBlock = ScratchMemory.Rent<float>(columns * rows);
        using var aroundBlock = ScratchMemory.Rent<float>(columns * rows);
        var (depths, around) = (depthBlock.AsMemory(), aroundBlock.AsMemory());
        var absent = DustLanes.Find(this, widest ?? DustLanes.WidestOf(Width, Height), depths, around);

        var strength = DepthsPerAmount * amount;
        // Counted row by row over the pixels: the spline draws a narrow structure shallower than its cells say.
        var (held, lost, least) = (new int[Height], new int[Height], new float[Height]);
        var darker = CreateChannelData(ChannelCount, Height, Width);
        ParallelFor.RunBands(Height, (from, to) =>
        {
            using var factorBlock = ScratchMemory.Rent<float>(columns * DustLanes.Cell);
            using var rowBlock = ScratchMemory.Rent<float>(2 * (columns + (2 * CellSpline.Reach)));
            var factors = factorBlock.AsSpan();
            var cellRows = rowBlock.AsSpan();
            for (var y = from; y < to; y++)
            {
                DustFactors(y, depths.Span, around.Span, columns, rows, strength, factors, cellRows);
                (held[y], lost[y], least[y]) = CountDarkened(y, factors[..Width], absent);
                for (var c = 0; c < ChannelCount; c++)
                {
                    TensorPrimitives.Multiply(GetChannelSpan(c).Slice(y * Width, Width), factors[..Width], MemoryMarshal.CreateSpan(ref darker[c][y, 0], Width));
                }
            }
        });

        var (picture, darkened, deepest) = (0L, 0L, 1f);
        for (var y = 0; y < Height; y++)
        {
            picture += held[y];
            darkened += lost[y];
            deepest = MathF.Min(deepest, least[y]);
        }

        done = new DarkenedDust(picture == 0 ? 0 : darkened / (float)picture, deepest);
        return new Image(darker, BitDepth.Float32, MaxValue, MinValue, pedestal, imageMeta);
    }

    // What each pixel of a row keeps of its light. The cells lie on a cubic B-spline, which has no edges where one cell ends and the next begins.
    private void DustFactors(int y, ReadOnlySpan<float> depths, ReadOnlySpan<float> around, int columns, int rows, float strength, Span<float> factors, Span<float> cellRows)
    {
        var depthRow = cellRows[..(cellRows.Length / 2)];
        var aroundRow = cellRows[(cellRows.Length / 2)..];
        CellSpline.Row(depths, columns, rows, y, depthRow);
        CellSpline.Row(around, columns, rows, y, aroundRow);

        // The pixels' own brightness first, in the place of the factors.
        var isColour = ChannelCount >= 3;
        var red = GetChannelSpan(0).Slice(y * Width, Width);
        var green = isColour ? GetChannelSpan(1).Slice(y * Width, Width) : default;
        var blue = isColour ? GetChannelSpan(2).Slice(y * Width, Width) : default;
        factors.Clear();
        for (var x = 0; x < Width; x++)
        {
            factors[x] = isColour ? (red[x] + green[x] + blue[x]) / 3 : red[x];
        }

        for (var column = 0; column < columns; column++)
        {
            var four = factors.Slice(column * DustLanes.Cell, DustLanes.Cell);
            var own = Vector128.Create<float>(four);
            var round = CellSpline.Four(aroundRow, column);
            // The exponential of 0 comes out a digit off 1 on some processors. What is not dark keeps its light to the last bit, and nothing gets brighter.
            var depth = CellSpline.Four(depthRow, column) * strength;
            var kept = Vector128.ConditionalSelect(Vector128.LessThan(depth, Vector128<float>.Zero), Vector128.Min(Vector128.Exp(depth), Vector128<float>.One), Vector128<float>.One);
            var aboveItAll = Vector128<float>.One - ((Vector128<float>.One - kept) * round / own);
            Vector128.ConditionalSelect(Vector128.GreaterThan(own, round), aboveItAll, kept).CopyTo(four);
        }
    }

    // The pixels of a row that hold a picture, those of them that lose more than a twentieth of their light, and the least that one of them keeps. A pixel without light has none to lose.
    private (int Held, int Lost, float Least) CountDarkened(int y, ReadOnlySpan<float> factors, BitMatrix? absent)
    {
        var isColour = ChannelCount >= 3;
        var red = GetChannelSpan(0).Slice(y * Width, Width);
        var green = isColour ? GetChannelSpan(1).Slice(y * Width, Width) : default;
        var blue = isColour ? GetChannelSpan(2).Slice(y * Width, Width) : default;
        var (held, lost, least) = (0, 0, 1f);
        for (var x = 0; x < Width; x++)
        {
            var light = isColour ? red[x] + green[x] + blue[x] : red[x];
            if (!float.IsFinite(light) || (absent is { } ring && ring[y, x]))
            {
                continue;
            }

            held++;
            if (light > 0)
            {
                lost += factors[x] < 0.95f ? 1 : 0;
                least = MathF.Min(least, factors[x]);
            }
        }

        return (held, lost, least);
    }

    /// <summary>A map of cells of <see cref="DustLanes.Cell"/> pixels read at the middles of the pixels, as a cubic B-spline over the cells' middles. Beyond the map its outermost cells go on.</summary>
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
            var middle = row.Slice(Reach, columns);
            middle.Clear();
            for (var k = -Reach; k <= Reach; k++)
            {
                var cells = map.Slice(Math.Clamp(own + k, 0, rows - 1) * columns, columns);
                var count = Counts[k + Reach][phase];
                for (var i = 0; i < columns; i++)
                {
                    middle[i] += count * cells[i];
                }
            }

            row[..Reach].Fill(middle[0]);
            row[^Reach..].Fill(middle[^1]);
        }

        /// <summary>The values at the four pixels of a cell of a row that <see cref="Row"/> made.</summary>
        public static Vector128<float> Four(ReadOnlySpan<float> row, int column)
        {
            var sum = Vector128<float>.Zero;
            for (var k = 0; k <= 2 * Reach; k++)
            {
                sum += Counts[k] * row[column + k];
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

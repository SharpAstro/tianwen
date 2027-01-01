using System;
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Where each cell's light comes from: per cell and colour, how far beside the cell's middle the drops that stayed in it have theirs, each counted by its area. A drizzle puts every photosite down where
/// it belongs, but a cell is the mean of those that reach it, and of few frames, or frames that were moved little, that mean lies beside the cell's middle: in red and blue by a third of a cell for five
/// frames of an ordinary night, a fifth for ten and an eighth for thirty. The cell then shows how bright it is there, not here.
/// </summary>
/// <remarks>
/// <para><b>What came of it.</b> The places repeat from cell to cell with the sensor's pattern, so where the brightness is steep they make a fixed grid of dots, and as each colour has places of its own, the
/// edges of a star take on other colours: the error there was 13 % of the star's peak for each pixel beside the middle, and is 6 % since the light is put back.</para>
/// <para><b>Put back by the slope there</b> (<see cref="CellMiddles"/>). The place of every photosite is known, so the brightness at the cell's middle is the cell's, less the slope times the way.
/// It is the same linear sum of five cells whatever they hold, so what is noise stays noise, and hardly any is added or taken: a fiftieth of its variance where the way is a quarter of a cell. The
/// master's standard error stays as it is for that.</para>
/// </remarks>
internal sealed class DrizzlePlaces(int channels, int height, int width)
{
    /// <summary>Canvas planes per channel that the places add to a drizzle.</summary>
    internal const int PlanesPerChannel = 2;

    /// <summary>How far right of the cell's middle a drop's lies, times its area, summed.</summary>
    public float[][,] Across { get; } = Image.CreateChannelData(channels, height, width);

    /// <summary>How far beneath it, likewise.</summary>
    public float[][,] Down { get; } = Image.CreateChannelData(channels, height, width);

    /// <summary>Puts the light of every cell of <paramref name="master"/>, which is divided by its <paramref name="weight"/> already, back to the cell's middle, in place.</summary>
    public void PutBack(float[][,] master, float[][,] weight)
        => Parallel.For(0, master.Length, c =>
        {
            var (plane, height, width) = (master[c], master[c].GetLength(0), master[c].GetLength(1));
            var middles = new CellMiddles(width);
            for (var y = 0; y < height; y++)
            {
                middles.Next(plane, y, Row(weight[c], y), Row(Across[c], y), Row(Down[c], y));
            }
            middles.End(plane, height);
        });

    /// <summary>One row of a plane.</summary>
    internal static ReadOnlySpan<float> Row(float[,] plane, int y) => MemoryMarshal.CreateReadOnlySpan(ref plane[y, 0], plane.GetLength(1));
}

/// <summary>
/// Puts the light of one colour's cells back to their middles (<see cref="DrizzlePlaces"/>), row after row from the top of the canvas and in place: a row is finished as soon as the one beneath it has come,
/// so that a canvas may come in strips.
/// </summary>
/// <remarks>
/// <para>The slope is that of the plane which fits the cell and the four beside it best, each value standing where its own light comes from. With those at the corners too it is gentler than a star's: on 72 drawn stacks
/// with the places of 29 real nights red was off by 1.32 % of a star's peak so, and by 1.23 % without them, at no more noise (2027-01-01).</para>
/// <para>A cell beside the canvas's edge or a hole has fewer, and a slope that is known less well: its light is put back only while that adds no more than <see cref="MostAdded"/> to its variance, and stays where it
/// is otherwise.</para>
/// </remarks>
internal sealed class CellMiddles
{
    /// <summary>The most that putting a cell's light back may add to its variance, as a share of it. With all four cells beside it nothing is added; at an edge, 0.18 for light that has to go half a cell outwards.</summary>
    internal const float MostAdded = 0.2f;

    /// <summary>The least that the cells' places have to reach over both axes (the determinant of their scatter: 4 for all five, a third for the three of a corner). Two cells lie in one line and say nothing across it, but by the
    /// rounding they can seem to, and one came out 0.0016 off. Of twelve million drawn cells that lacked some beside them none was off by its rounding from a thousandth on. What a plane that is known badly does to the noise is
    /// <see cref="MostAdded"/>'s to say.</summary>
    private const float LeastSpread = 0.01f;

    private readonly int _width;
    private readonly float[] _done;
    // As they were: the row above the one that is finished next, that one, and the one beneath.
    private Cells _above, _here, _beneath;

    public CellMiddles(int width)
    {
        _width = width;
        // A column more at either side in which nothing lies, and as many as there are lanes, so that every cell is worked out alike.
        var length = width + 2 + Vector<float>.Count;
        _done = new float[length];
        (_above, _here, _beneath) = (Nothing(), Nothing(), Nothing());

        Cells Nothing()
        {
            var cells = new Cells(new float[length], new float[length], new float[length]);
            cells.Value.AsSpan().Fill(float.NaN);
            return cells;
        }
    }

    /// <summary>A row's values (NaN where there is none) and how far across and down from each cell's middle they come from, from the second number on.</summary>
    private readonly record struct Cells(float[] Value, float[] Across, float[] Down);

    /// <summary>Takes row <paramref name="y"/> of <paramref name="master"/>, and finishes the one above it there. The rows come from the top, none left out.</summary>
    /// <param name="weight">The row's area in all.</param>
    /// <param name="across">Its <see cref="DrizzlePlaces.Across"/>.</param>
    /// <param name="down">Its <see cref="DrizzlePlaces.Down"/>.</param>
    public void Next(float[,] master, int y, ReadOnlySpan<float> weight, ReadOnlySpan<float> across, ReadOnlySpan<float> down)
    {
        (_above, _here, _beneath) = (_here, _beneath, _above);
        DrizzlePlaces.Row(master, y).CopyTo(_beneath.Value.AsSpan(1));
        TensorPrimitives.Divide(across, weight, _beneath.Across.AsSpan(1));
        TensorPrimitives.Divide(down, weight, _beneath.Down.AsSpan(1));
        if (y > 0)
        {
            Finish(master, y - 1);
        }
    }

    /// <summary>After the last of <paramref name="rows"/> rows: finishes it.</summary>
    public void End(float[,] master, int rows)
    {
        (_above, _here, _beneath) = (_here, _beneath, _above);
        _beneath.Value.AsSpan().Fill(float.NaN);
        if (rows > 0)
        {
            Finish(master, rows - 1);
        }
    }

    private void Finish(float[,] master, int y)
    {
        var one = Vector<float>.One;
        for (var x = 0; x < _width; x += Vector<float>.Count)
        {
            var value = At(_here.Value, x + 1);
            var (n, sx, sy, sv) = (Vector<float>.Zero, Vector<float>.Zero, Vector<float>.Zero, Vector<float>.Zero);
            var (sxx, sxy, syy, sxv, syv) = (Vector<float>.Zero, Vector<float>.Zero, Vector<float>.Zero, Vector<float>.Zero, Vector<float>.Zero);
            for (var i = 0; i < 5; i++)
            {
                var (cells, right, beneath) = i switch { 0 => (_above, 0, -1), 1 => (_here, -1, 0), 2 => (_here, 0, 0), 3 => (_here, 1, 0), _ => (_beneath, 0, 1) };
                var v = At(cells.Value, x + 1 + right);
                // A cell without a value takes no part: NaN is not itself.
                var there = Vector.AsVectorSingle(Vector.Equals(v, v));
                var px = (At(cells.Across, x + 1 + right) + new Vector<float>(right)) & there;
                var py = (At(cells.Down, x + 1 + right) + new Vector<float>(beneath)) & there;
                v = (v - value) & there;
                (n, sx, sy, sv) = (n + (one & there), sx + px, sy + py, sv + v);
                (sxx, sxy, syy, sxv, syv) = (sxx + (px * px), sxy + (px * py), syy + (py * py), sxv + (px * v), syv + (py * v));
            }

            // From here on from their mean place and their mean value.
            (sxx, sxy, syy) = (sxx - (sx * sx / n), sxy - (sx * sy / n), syy - (sy * sy / n));
            (sxv, syv) = (sxv - (sx * sv / n), syv - (sy * sv / n));
            var spread = (sxx * syy) - (sxy * sxy);
            var (across, down) = (At(_here.Across, x + 1), At(_here.Down, x + 1));
            // Its way, by the scatter of the places: each of the five takes part by this times its own place. The squares of those parts, and its own among them, are what the variance becomes.
            var (byX, byY) = (((syy * across) - (sxy * down)) / spread, ((sxx * down) - (sxy * across)) / spread);
            var added = (byX * ((sx / n * 2f) - across)) + (byY * ((sy / n * 2f) - down));
            var sure = Vector.GreaterThanOrEqual(spread, new Vector<float>(LeastSpread)) & Vector.LessThanOrEqual(added, new Vector<float>(MostAdded));
            Vector.ConditionalSelect(sure, value - ((byX * sxv) + (byY * syv)), value).CopyTo(_done, x);
        }
        _done.AsSpan(0, _width).CopyTo(MemoryMarshal.CreateSpan(ref master[y, 0], _width));
    }

    private static Vector<float> At(float[] numbers, int from) => new(numbers, from);
}

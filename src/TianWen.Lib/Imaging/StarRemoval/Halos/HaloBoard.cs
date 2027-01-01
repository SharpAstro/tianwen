using System;
using System.Collections.Generic;
using System.Linq;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval.Halos;

/// <summary>
/// The fields a place's surroundings are read in, as on a dart board: rings about it, each cut into twelve directions. The middle value of a field is hardly changed by a
/// small star in it, or by a speckle that the star removal left. The pixels come as a window with the star in its middle; the board may be laid a little beside it.
/// </summary>
internal static class HaloBoard
{
    /// <summary>How many directions a ring has. An even number: two opposite ones are a pair, in which a slope of the sky cancels.</summary>
    public const int Directions = 12;

    /// <summary>How far out the board goes, pixels: a halo with its edge up to some 40 px out, and the sky about it.</summary>
    public const int ReachPx = 64;

    /// <summary>How far beside its star the middle of a halo can lie, pixels.</summary>
    public const int AsidePx = 7;

    /// <summary>The place of the star in a window, across and down: it holds the board wherever that is laid, and a pixel more.</summary>
    public const int Half = ReachPx + AsidePx + 1;

    /// <summary>The width and height of a window.</summary>
    public const int Side = (2 * Half) + 1;

    /// <summary>The rings' borders, pixels: two wide where a halo's edge lies, three further out.</summary>
    private static readonly int[] Borders = BordersOf();

    /// <summary>How many rings there are.</summary>
    public static readonly int Rings = Borders.Length - 1;

    /// <summary>How many fields there are in one colour.</summary>
    public static readonly int FieldsEach = Rings * Directions;

    /// <summary>How far the middle of each ring is from the place, pixels.</summary>
    public static readonly double[] MiddlePx = [.. Enumerable.Range(0, Rings).Select(static ring => (Borders[ring] + Borders[ring + 1]) / 2.0)];

    /// <summary>The area of each ring, square pixels.</summary>
    public static readonly double[] Area = [.. Enumerable.Range(0, Rings).Select(static ring => Math.PI * ((Borders[ring + 1] * Borders[ring + 1]) - (Borders[ring] * Borders[ring])))];

    // The pixels of a window, field after field, for a board in its middle, and where each field begins among them.
    private static readonly (int[] Pixels, int[] Begins) Fields = FieldsOf();

    /// <summary>The border on the far side of a ring, pixels.</summary>
    public static int OuterPx(int ring) => Borders[ring + 1];

    /// <summary>The direction a field lies in, radians from right over down.</summary>
    public static double AngleOf(int direction) => (direction + 0.5) * 2 * Math.PI / Directions;

    /// <summary>
    /// The middle value of every field of <paramref name="window"/>, into <paramref name="fields"/> (ring after ring), with the board laid so many pixels beside the window's
    /// middle, at most <see cref="AsidePx"/>; not a number for a field that fewer than half of its pixels have a value in.
    /// </summary>
    public static void Read(ReadOnlySpan<float> window, int dx, int dy, Span<double> fields)
    {
        var (pixels, begins) = Fields;
        var beside = (dy * Side) + dx;
        Span<float> own = stackalloc float[256];
        for (var field = 0; field < fields.Length; field++)
        {
            var of = pixels.AsSpan(begins[field]..begins[field + 1]);
            var count = 0;
            foreach (var pixel in of)
            {
                var value = window[pixel + beside];
                if (float.IsFinite(value))
                {
                    own[count++] = value;
                }
            }

            fields[field] = 2 * count >= of.Length && count >= 3 ? StatisticsHelper.MedianFast(own[..count]) : double.NaN;
        }
    }

    /// <summary>The fields of all colours added up, in noises of all of them together.</summary>
    /// <param name="fields">Each colour's fields, colour after colour.</param>
    /// <param name="colours">How many colours there are.</param>
    /// <param name="together">Where the sums go, <see cref="FieldsEach"/> of them.</param>
    public static void Together(ReadOnlySpan<double> fields, int colours, Span<double> together)
    {
        together.Clear();
        for (var i = 0; i < fields.Length; i++)
        {
            together[i % together.Length] += fields[i] / Math.Sqrt(colours);
        }
    }

    /// <summary>
    /// What a ring shows on all sides: the second weakest of its six pairs of opposite directions, in which a slope cancels; the weakest where one or two pairs are not whole, and
    /// not a number where more are missing.
    /// </summary>
    public static double OnAllSides(ReadOnlySpan<double> fields, int ring)
    {
        const int pairs = Directions / 2;
        var of = fields.Slice(ring * Directions, Directions);
        Span<double> own = stackalloc double[pairs];
        var count = 0;
        for (var pair = 0; pair < pairs; pair++)
        {
            var both = (of[pair] + of[pair + pairs]) / 2;
            if (double.IsFinite(both))
            {
                own[count++] = both;
            }
        }

        if (count < pairs - 2)
        {
            return double.NaN;
        }

        own = own[..count];
        own.Sort();
        return own[count == pairs ? 1 : 0];
    }

    /// <summary>The mean of what some rings show on all sides, of those that can be read; not a number where none can.</summary>
    public static double OnAllSides(ReadOnlySpan<double> fields, int from, int to)
    {
        var (sum, count) = (0.0, 0);
        for (var ring = from; ring < to; ring++)
        {
            var value = OnAllSides(fields, ring);
            if (double.IsFinite(value))
            {
                (sum, count) = (sum + value, count + 1);
            }
        }

        return count == 0 ? double.NaN : sum / count;
    }

    /// <summary>The middle one of up to <see cref="Directions"/> values, of those that are numbers; not a number where none is.</summary>
    public static double MiddleOf(ReadOnlySpan<double> values)
    {
        Span<double> own = stackalloc double[Directions];
        var count = 0;
        foreach (var value in values)
        {
            if (double.IsFinite(value))
            {
                own[count++] = value;
            }
        }

        return count == 0 ? double.NaN : StatisticsHelper.MedianFast(own[..count]);
    }

    private static int[] BordersOf()
    {
        List<int> borders = [0, 4, 6, 8];
        for (var r = 10; r < 40; r += 2)
        {
            borders.Add(r);
        }

        for (var r = 40; r <= ReachPx; r += 3)
        {
            borders.Add(r);
        }

        return [.. borders];
    }

    private static (int[] Pixels, int[] Begins) FieldsOf()
    {
        var own = new List<int>[Rings * Directions];
        for (var field = 0; field < own.Length; field++)
        {
            own[field] = [];
        }

        for (var y = 0; y < Side; y++)
        {
            for (var x = 0; x < Side; x++)
            {
                var (dx, dy) = (x - Half, y - Half);
                var ring = Array.FindLastIndex(Borders, border => border * border <= (dx * dx) + (dy * dy));
                if (ring < Rings)
                {
                    var turn = Math.Atan2(dy, dx) / (2 * Math.PI);
                    own[(ring * Directions) + Math.Min((int)((turn < 0 ? turn + 1 : turn) * Directions), Directions - 1)].Add((y * Side) + x);
                }
            }
        }

        var begins = new int[own.Length + 1];
        for (var field = 0; field < own.Length; field++)
        {
            begins[field + 1] = begins[field] + own[field].Count;
        }

        return ([.. own.SelectMany(static pixels => pixels)], begins);
    }
}

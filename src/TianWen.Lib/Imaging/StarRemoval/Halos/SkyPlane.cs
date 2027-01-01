using System;
using TianWen.Lib.Imaging.StarRemoval.Giants;

namespace TianWen.Lib.Imaging.StarRemoval.Halos;

/// <summary>The sky under a halo: a plane laid through the fields beyond it, in noises.</summary>
/// <param name="Middle">How high it lies at the board's middle.</param>
/// <param name="Across">How much it rises for each pixel to the right.</param>
/// <param name="Down">How much it rises for each pixel down.</param>
internal readonly record struct SkyPlane(double Middle, double Across, double Down)
{
    /// <summary>How many rings it is laid through.</summary>
    public const int Rings = 8;

    /// <summary>The plane through the fields of <see cref="Rings"/> rings from one on; null where too few of them have a value.</summary>
    public static SkyPlane? Through(ReadOnlySpan<double> fields, int first)
    {
        const int fewest = 30;
        var last = Math.Min(HaloBoard.Rings, first + Rings);
        Span<int> there = stackalloc int[Rings * HaloBoard.Directions];
        var count = 0;
        for (var field = first * HaloBoard.Directions; field < last * HaloBoard.Directions; field++)
        {
            if (double.IsFinite(fields[field]))
            {
                there[count++] = field;
            }
        }

        if (count < fewest)
        {
            return null;
        }

        var (one, across, down, values, alike) = (new double[count], new double[count], new double[count], new double[count], new double[count]);
        for (var i = 0; i < count; i++)
        {
            var (sin, cos) = Math.SinCos(HaloBoard.AngleOf(there[i] % HaloBoard.Directions));
            var r = HaloBoard.MiddlePx[there[i] / HaloBoard.Directions];
            (one[i], across[i], down[i], values[i], alike[i]) = (1, r * cos, r * sin, fields[there[i]], 1);
        }

        return GiantMath.SolveRobust([one, across, down], values, alike)?.Unknowns is [var middle, var right, var below] ? new SkyPlane(middle, right, below) : null;
    }

    /// <summary>How high it lies at an offset from the middle, pixels.</summary>
    public double At(double dx, double dy) => Middle + (Across * dx) + (Down * dy);

    /// <summary>How high it lies under a field.</summary>
    public double Under(int ring, int direction)
    {
        var (sin, cos) = Math.SinCos(HaloBoard.AngleOf(direction));
        return At(HaloBoard.MiddlePx[ring] * cos, HaloBoard.MiddlePx[ring] * sin);
    }

    /// <summary>One direction's mean over some rings, over the plane; not a number where none of them has a value.</summary>
    public double MeanOver(ReadOnlySpan<double> fields, int direction, int from, int to)
    {
        var (sum, count) = (0.0, 0);
        for (var ring = from; ring < to; ring++)
        {
            var value = fields[(ring * HaloBoard.Directions) + direction];
            if (double.IsFinite(value))
            {
                (sum, count) = (sum + value - Under(ring, direction), count + 1);
            }
        }

        return count == 0 ? double.NaN : sum / count;
    }
}

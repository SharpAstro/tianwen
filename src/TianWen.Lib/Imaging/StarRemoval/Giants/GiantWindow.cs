using System;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>A square cut out about a giant star, and where the star stands on it.</summary>
internal sealed class GiantWindow
{
    /// <param name="side">The square's side, pixels.</param>
    /// <param name="x">The star's place on it.</param>
    /// <param name="y">The star's place on it.</param>
    public GiantWindow(int side, double x, double y)
    {
        (Side, X, Y) = (side, x, y);
        Distance = new float[side * side];
        for (var i = 0; i < Distance.Length; i++)
        {
            var (dx, dy) = ((i % side) - x, (i / side) - y);
            Distance[i] = (float)Math.Sqrt((dx * dx) + (dy * dy));
        }
    }

    /// <summary>The square's side, pixels.</summary>
    public int Side { get; }

    /// <summary>The star's column.</summary>
    public double X { get; }

    /// <summary>The star's row.</summary>
    public double Y { get; }

    /// <summary>Each pixel's distance from the star.</summary>
    public float[] Distance { get; }
}

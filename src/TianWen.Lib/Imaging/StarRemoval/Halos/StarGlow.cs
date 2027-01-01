using System;

namespace TianWen.Lib.Imaging.StarRemoval.Halos;

/// <summary>
/// The glow a star has of its own, for each colour, in noises: as high as it is found on all sides of the star next to its core, and falling with a power of the distance. The
/// halo of a filter lies on top of it, and stands out only once it is taken away.
/// </summary>
internal sealed class StarGlow
{
    // The ring of the board it is read on, 6 to 8 px from the star, and how steeply it falls. Of the three discs among the 6,500 brightest stars of eight stacks a power of 2.3
    // finds two, 2.7 and 3.1 all three, and none of them takes anything else for one.
    private const int ReadOn = 2;
    private const double Power = 2.7;

    // Nearer to the star than this all the light is its own, burnt out or not.
    private const int CorePx = 10;

    // For each pixel of a window with the star in its middle: how much is left of what stands on the ring, and whether it is the star's core.
    private static readonly float[] Fall = FallOf();
    private static readonly bool[] Core = Array.ConvertAll(DistancesPx(), static r => r < CorePx);

    private readonly double[] _heights;

    private StarGlow(double[] heights) => _heights = heights;

    /// <summary>The glow of the star that a board lies about; null where not every colour has enough data next to the star.</summary>
    /// <param name="fields">The board's fields (<see cref="HaloBoard.Read"/>), colour after colour.</param>
    /// <param name="notItsOwn">For each colour what of it is not the star's, the sky and what a halo adds there, or nothing at all.</param>
    public static StarGlow? About(ReadOnlySpan<double> fields, ReadOnlySpan<double> notItsOwn)
    {
        var heights = new double[fields.Length / HaloBoard.FieldsEach];
        for (var c = 0; c < heights.Length; c++)
        {
            var height = HaloBoard.OnAllSides(fields.Slice(c * HaloBoard.FieldsEach, HaloBoard.FieldsEach), ReadOn);
            if (!double.IsFinite(height))
            {
                return null;
            }

            heights[c] = Math.Max(height - (notItsOwn.IsEmpty ? 0 : notItsOwn[c]), 0);
        }

        return new StarGlow(heights);
    }

    /// <summary>Whether a pixel of a window belongs to the star's core.</summary>
    public static bool IsCore(int pixel) => Core[pixel];

    /// <summary>How high it stands in one colour at a pixel of a window.</summary>
    public double At(int colour, int pixel) => _heights[colour] * Fall[pixel];

    /// <summary>How high it stands at a pixel of a window in all colours together.</summary>
    public double Together(int pixel)
    {
        var sum = 0.0;
        foreach (var height in _heights)
        {
            sum += height;
        }

        return sum * Fall[pixel] / Math.Sqrt(_heights.Length);
    }

    private static float[] FallOf() => Array.ConvertAll(DistancesPx(), static r => (float)Math.Pow(HaloBoard.MiddlePx[ReadOn] / Math.Max(r, 1), Power));

    private static double[] DistancesPx()
    {
        var distances = new double[HaloBoard.Side * HaloBoard.Side];
        for (var pixel = 0; pixel < distances.Length; pixel++)
        {
            var (dx, dy) = ((pixel % HaloBoard.Side) - HaloBoard.Half, (pixel / HaloBoard.Side) - HaloBoard.Half);
            distances[pixel] = Math.Sqrt((dx * dx) + (dy * dy));
        }

        return distances;
    }
}

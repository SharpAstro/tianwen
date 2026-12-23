using System;
using System.Threading.Tasks;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>
/// Where a small star stands in a giant's glare, told before any star is fitted: a spot that is short both along the ray it
/// lies on and across it. A ray is long, so it is none.
/// </summary>
internal static class GlareSpots
{
    private const int FromPx = 8, ToPx = 200, Directions = 1256;
    private const double FirstPx = 14;

    /// <summary>The spots of one colour, on the inner window.</summary>
    /// <param name="plane">The photo less what is known already.</param>
    /// <param name="window">The inner window.</param>
    /// <param name="sigma">The sky's noise.</param>
    /// <param name="spikeDoubt">What the photo less the spikes is off by; null for no spikes.</param>
    public static bool[] Find(float[] plane, GiantWindow window, double sigma, float[]? spikeDoubt)
    {
        const int rows = ToPx - FromPx, alongPx = 19;
        const double acrossPx = 9, standsOut = 5;
        var side = window.Side;
        var (x, y) = (new double[rows * Directions], new double[rows * Directions]);
        for (var i = 0; i < x.Length; i++)
        {
            var (sin, cos) = Math.SinCos((i % Directions * 2 * Math.PI / Directions) - Math.PI);
            var r = FromPx + (i / Directions);
            (x[i], y[i]) = (window.X + (r * cos), window.Y + (r * sin));
        }

        // Every ring over its own middle value, so near and far are read alike.
        var over = new float[rows * Directions];
        var level = new double[rows];
        Parallel.For(0, rows, row =>
        {
            var ring = over.AsSpan(row * Directions, Directions);
            for (var t = 0; t < Directions; t++)
            {
                ring[t] = (float)GiantFilters.Between(plane, side, side, x[(row * Directions) + t], y[(row * Directions) + t]);
            }
            level[row] = Math.Max(StatisticsHelper.MedianFast(ring.ToArray().AsSpan()), sigma);
            for (var t = 0; t < Directions; t++)
            {
                ring[t] = (float)(ring[t] / level[row]);
            }
        });

        // What stands over the middle value along the ray and over the one along the ring: the lesser of both.
        var stands = new float[over.Length];
        Parallel.For(0, Directions, t =>
        {
            var line = new float[rows];
            var middle = new float[rows];
            for (var row = 0; row < rows; row++)
            {
                line[row] = over[(row * Directions) + t];
            }
            GiantFilters.RunningMedian(line, middle, alongPx, LineEdge.Nearest);
            for (var row = 0; row < rows; row++)
            {
                stands[(row * Directions) + t] = line[row] - middle[row];
            }
        });
        var noise = new double[rows];
        Parallel.For(0, rows, row =>
        {
            var middle = new float[Directions];
            var reach = (int)Math.Clamp(acrossPx / (FromPx + row) * Directions / 2 / Math.PI, 4, Directions / 12);
            var ring = over.AsSpan(row * Directions, Directions);
            GiantFilters.RunningMedian(ring, middle, (2 * reach) + 1, LineEdge.Wrap);
            var own = stands.AsSpan(row * Directions, Directions);
            for (var t = 0; t < Directions; t++)
            {
                own[t] = (float)(Math.Min(own[t], ring[t] - middle[t]) * level[row]);
            }
            noise[row] = GiantMath.Scatter(own.ToArray());
        });
        noise = GiantFilters.Smooth(noise, 2, LineEdge.Nearest);

        var hit = new bool[over.Length];
        for (var i = 0; i < hit.Length; i++)
        {
            var own = Math.Max(noise[i / Directions], .7 * sigma);
            if (spikeDoubt is not null)
            {
                own = Math.Max(own, GiantFilters.Between(spikeDoubt, side, side, x[i], y[i]));
            }
            hit[i] = stands[i] > standsOut * own;
        }
        var result = new bool[plane.Length];
        for (var i = 0; i < result.Length; i++)
        {
            var r = window.Distance[i];
            if (r > FirstPx && r < ToPx - 1)
            {
                var angle = (Math.Atan2((i / side) - window.Y, (i % side) - window.X) + Math.PI) / (2 * Math.PI) * Directions;
                result[i] = hit[(Math.Clamp((int)Math.Round((double)r - FromPx), 0, rows - 1) * Directions) + ((int)Math.Round(angle) % Directions)];
            }
        }
        return result;
    }
}

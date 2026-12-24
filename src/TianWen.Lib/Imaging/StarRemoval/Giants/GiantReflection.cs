using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>
/// The reflection a giant throws beside itself: light that went back and forth between the sensor and the glass before it, and
/// lands as a faint disc with a sharp edge whose middle is not the star. Where it lies depends on the telescope and on where the
/// star stands, so it is looked for on the photo, by its edge.
/// </summary>
/// <param name="RadiusPx">The disc's radius.</param>
/// <param name="X">Its middle, right of the star.</param>
/// <param name="Y">Its middle, below the star.</param>
internal readonly record struct GiantReflection(int RadiusPx, int X, int Y)
{
    // The circles looked at: their radii, how far off the star their middle is at most and at least, and the steps of that search.
    private const int LeastRadiusPx = 28, MostRadiusPx = 99, ReachPx = 44, LeastOffPx = 3, SearchStepPx = 2;

    // A circle is seen at this many places round it.
    private const int Places = 90;

    // The window's half the edge is looked for on, and how near the star nothing is asked.
    private const int EdgeHalf = 175;
    private const double NearestPx = 22;

    // The best few circles are measured properly; a real one's light falls by 14 of its own errors, a false one's by less than 6.
    private const int Candidates = 4, Sectors = 12;
    private const double LeastFall = 8, LeastShare = .6, LeastHeight = 1, MostOffPx = 40;

    /// <summary>
    /// The one circle the light falls across all the way round. Null where there is none.
    /// </summary>
    /// <param name="light">The photo less the ground, the round light and the fine rays, a plane per colour.</param>
    /// <param name="scatter">The noise there, a plane per colour.</param>
    /// <param name="window">The inner window.</param>
    /// <param name="leftOut">What is a star's or has no data.</param>
    /// <param name="sigma">The sky's noise, per colour.</param>
    public static GiantReflection? Find(float[][] light, float[][] scatter, GiantWindow window, bool[] leftOut, double[] sigma)
    {
        GiantReflection? best = null;
        var clearest = double.NegativeInfinity;
        foreach (var circle in Circles(light, scatter, window, leftOut))
        {
            var (fall, share, height) = circle.FallAcross(light, scatter, window, leftOut, sigma);
            if (fall > clearest)
            {
                clearest = fall;
                best = fall > LeastFall && share >= LeastShare && height > LeastHeight && Math.Sqrt((circle.X * circle.X) + (circle.Y * circle.Y)) < MostOffPx
                    ? circle : null;
            }
        }
        return best;
    }

    // The circles round which the light steps down the most evenly: the middle value of many places, so that neither a ray nor one
    // bright spot, which only a few of them see, can make a circle.
    private static List<GiantReflection> Circles(float[][] light, float[][] scatter, GiantWindow window, bool[] leftOut)
    {
        var (slopeX, slopeY) = Edges(light, scatter, window, leftOut);
        const int side = (2 * EdgeHalf) + 1;
        var (cosines, sines) = (new double[Places], new double[Places]);
        for (var p = 0; p < Places; p++)
        {
            (sines[p], cosines[p]) = Math.SinCos(p * 2 * Math.PI / Places);
        }
        var (partX, partY) = (window.X - Math.Round(window.X), window.Y - Math.Round(window.Y));

        // How far the light steps down across a circle, and at how many of its places that can be seen.
        (double Step, int Seen) StepAt(int radius, int x, int y, Span<double> steps)
        {
            var seen = 0;
            for (var p = 0; p < Places; p++)
            {
                var column = x + (int)Math.Round(partX + (radius * cosines[p])) + EdgeHalf;
                var row = y + (int)Math.Round(partY + (radius * sines[p])) + EdgeHalf;
                var at = (row * side) + column;
                if (float.IsFinite(slopeX[at]))
                {
                    steps[seen++] = -((slopeX[at] * cosines[p]) + (slopeY[at] * sines[p]));
                }
            }
            return (seen > 0 ? StatisticsHelper.MedianFast(steps[..seen]) : double.NegativeInfinity, seen);
        }

        var middles = new List<(int X, int Y)>();
        for (var y = -ReachPx; y <= ReachPx; y += SearchStepPx)
        {
            for (var x = -ReachPx; x <= ReachPx; x += SearchStepPx)
            {
                if ((x * x) + (y * y) >= LeastOffPx * LeastOffPx)
                {
                    middles.Add((x, y));
                }
            }
        }

        // Every radius judged among its own circles: how far one stands out of the others.
        var clear = new double[MostRadiusPx - LeastRadiusPx + 1][];
        Parallel.For(0, clear.Length, k =>
        {
            Span<double> steps = stackalloc double[Places];
            var row = new double[middles.Count];
            for (var i = 0; i < row.Length; i++)
            {
                var (step, seen) = StepAt(LeastRadiusPx + k, middles[i].X, middles[i].Y, steps);
                row[i] = seen > Places / 2 ? step : 0;
            }
            var (middle, spread) = StatisticsHelper.MedianAndMad(row.AsSpan().ToArray().AsSpan());
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = (row[i] - middle) / (GiantMath.MadToSigma * Math.Max(spread, 1e-12));
            }
            clear[k] = row;
        });

        var found = new List<GiantReflection>();
        Span<double> few = stackalloc double[Places];
        for (var n = 0; n < Candidates; n++)
        {
            var (bestK, bestI) = (0, 0);
            for (var k = 0; k < clear.Length; k++)
            {
                for (var i = 0; i < clear[k].Length; i++)
                {
                    if (clear[k][i] > clear[bestK][bestI])
                    {
                        (bestK, bestI) = (k, i);
                    }
                }
            }
            var (x0, y0) = middles[bestI];
            var (most, circle) = (double.NegativeInfinity, default(GiantReflection));
            for (var radius = LeastRadiusPx + bestK - 2; radius <= LeastRadiusPx + bestK + 2; radius++)
            {
                for (var y = y0 - 2; y <= y0 + 2; y++)
                {
                    for (var x = x0 - 2; x <= x0 + 2; x++)
                    {
                        if (StepAt(radius, x, y, few).Step is var step && step > most)
                        {
                            (most, circle) = (step, new GiantReflection(radius, x, y));
                        }
                    }
                }
            }
            if (double.IsFinite(most))
            {
                found.Add(circle);
            }
            for (var k = Math.Max(0, bestK - 5); k <= Math.Min(clear.Length - 1, bestK + 5); k++)
            {
                for (var i = 0; i < middles.Count; i++)
                {
                    if (Math.Abs(middles[i].X - x0) < 7 && Math.Abs(middles[i].Y - y0) < 7)
                    {
                        clear[k][i] = 0;
                    }
                }
            }
        }
        return found;
    }

    // How steeply the light changes along x and y, each ring's own unrest taken as the unit. NaN where nothing can be said.
    private static (float[] X, float[] Y) Edges(float[][] light, float[][] scatter, GiantWindow window, bool[] leftOut)
    {
        const int side = (2 * EdgeHalf) + 1;
        const int smooth = 9;
        const double blurPx = 1.8;
        var (x0, y0) = ((int)Math.Round(window.X) - EdgeHalf, (int)Math.Round(window.Y) - EdgeHalf);
        var sum = new float[side * side];
        var away = new float[sum.Length];
        var hidden = new float[sum.Length];
        for (var i = 0; i < sum.Length; i++)
        {
            var at = ((y0 + (i / side)) * window.Side) + x0 + (i % side);
            away[i] = window.Distance[at];
            hidden[i] = leftOut[at] ? 1 : 0;
        }
        for (var c = 0; c < light.Length; c++)
        {
            var clear = new float[sum.Length];
            for (var i = 0; i < clear.Length; i++)
            {
                var at = ((y0 + (i / side)) * window.Side) + x0 + (i % side);
                clear[i] = Math.Clamp(light[c][at] / scatter[c][at], -8, 8);
            }
            var middle = GiantFilters.Median(clear, side, side, smooth);
            for (var i = 0; i < sum.Length; i++)
            {
                sum[i] += hidden[i] > 0 ? middle[i] : clear[i];
            }
        }
        var slopeX = GiantFilters.Slope(sum, side, side, blurPx, alongX: true);
        var slopeY = GiantFilters.Slope(sum, side, side, blurPx, alongX: false);
        var steep = new float[sum.Length];
        for (var i = 0; i < steep.Length; i++)
        {
            steep[i] = MathF.Sqrt((slopeX[i] * slopeX[i]) + (slopeY[i] * slopeY[i]));
        }
        var unrest = new Rings(away, null, (int)(EdgeHalf * 1.5)).Medians(steep);
        var near = DigFill.Gaussian(hidden, side, side, 1.5);
        for (var i = 0; i < steep.Length; i++)
        {
            if (away[i] < NearestPx || near[i] > .35f)
            {
                slopeX[i] = float.NaN;
                continue;
            }
            var unit = (float)(double.IsNaN(unrest[(int)away[i]]) ? 1 : unrest[(int)away[i]] + 1e-6);
            slopeX[i] = Math.Clamp(slopeX[i] / unit, -3, 3);
            slopeY[i] = Math.Clamp(slopeY[i] / unit, -3, 3);
        }
        return (slopeX, slopeY);
    }

    // How the light falls from inside the circle to outside it, sector by sector, less the slope it has on either side anyway:
    // the middle sector's fall in units of its own error, the share of sectors that fall, and the fall in units of the sky's noise.
    private (double Fall, double Share, double Height) FallAcross(float[][] light, float[][] scatter, GiantWindow window, bool[] leftOut, double[] sigma)
    {
        const int bands = 4;
        const double bandPx = 4, edgePx = 2;
        const int fewest = 13;
        var pixels = new List<int>[Sectors * bands];
        for (var i = 0; i < pixels.Length; i++)
        {
            pixels[i] = [];
        }
        for (var i = 0; i < leftOut.Length; i++)
        {
            if (leftOut[i] || !(window.Distance[i] > NearestPx))
            {
                continue;
            }
            var (dx, dy) = ((i % window.Side) - window.X - X, (i / window.Side) - window.Y - Y);
            var off = Math.Sqrt((dx * dx) + (dy * dy)) - RadiusPx;
            var band = off switch
            {
                >= -edgePx - (2 * bandPx) and < -edgePx - bandPx => 0,
                >= -edgePx - bandPx and < -edgePx => 1,
                >= edgePx and < edgePx + bandPx => 2,
                >= edgePx + bandPx and < edgePx + (2 * bandPx) => 3,
                _ => -1,
            };
            if (band >= 0)
            {
                pixels[((int)((Math.Atan2(dy, dx) + Math.PI) / (2 * Math.PI) * Sectors) % Sectors * bands) + band].Add(i);
            }
        }

        var clear = new double[Sectors];
        var known = new int[Sectors];
        var height = double.NegativeInfinity;
        Span<double> level = stackalloc double[bands];
        Span<double> variance = stackalloc double[bands];
        for (var c = 0; c < light.Length; c++)
        {
            var falls = new List<double>(Sectors);
            for (var s = 0; s < Sectors; s++)
            {
                var seen = true;
                for (var b = 0; b < bands && seen; b++)
                {
                    var own = pixels[(s * bands) + b];
                    seen = own.Count >= fewest;
                    if (seen)
                    {
                        level[b] = StatisticsHelper.MedianFast(own.ConvertAll(i => light[c][i]).ToArray().AsSpan());
                        // A median's error is a quarter more than a mean's.
                        var error = 1.2533 * StatisticsHelper.MedianFast(own.ConvertAll(i => scatter[c][i]).ToArray().AsSpan());
                        variance[b] = error * error / own.Count;
                    }
                }
                if (seen)
                {
                    var fall = (1.5 * (level[1] - level[2])) - (.5 * (level[0] - level[3]));
                    clear[s] += fall / Math.Sqrt((2.25 * (variance[1] + variance[2])) + (.25 * (variance[0] + variance[3])));
                    known[s]++;
                    falls.Add(fall);
                }
            }
            if (falls.Count > 0)
            {
                height = Math.Max(height, GiantMath.Median(falls) / sigma[c]);
            }
        }
        var sectors = new List<double>(Sectors);
        for (var s = 0; s < Sectors; s++)
        {
            if (known[s] > 0)
            {
                sectors.Add(clear[s] / Math.Sqrt(known[s]));
            }
        }
        return sectors.Count == 0 ? (0, 0, height)
            : (sectors.Count >= 8 ? GiantMath.Median([.. sectors]) : 0, sectors.FindAll(static fall => fall > 1.5).Count / (double)sectors.Count, height);
    }

    /// <summary>
    /// The reflection's light in one colour: read by the distance from its own middle, a little uneven round it. What is round
    /// about the star itself stays the star's.
    /// </summary>
    /// <param name="light">The photo less the ground, the round light and the fine rays.</param>
    /// <param name="scatter">The noise there.</param>
    /// <param name="window">The inner window.</param>
    /// <param name="leftOut">What is a star's or has no data.</param>
    public float[] Light(float[] light, float[] scatter, GiantWindow window, bool[] leftOut)
    {
        const double fromPx = 16, toPx = 150;
        const int beyondPx = 34, rounds = 60;
        var pixels = new List<int>();
        for (var i = 0; i < leftOut.Length; i++)
        {
            if (!leftOut[i] && window.Distance[i] > fromPx && window.Distance[i] < toPx && FromMiddle(window, i).R < RadiusPx + beyondPx)
            {
                pixels.Add(i);
            }
        }
        var count = pixels.Count;
        var (round, own) = (new int[count], new int[count]);
        var (values, limit, weights) = (new double[count], new double[count], new double[count]);
        var starRings = new double[(int)(toPx / 2) + 1];
        var rings = new double[RadiusPx + beyondPx];
        var (starWeight, weight) = (new double[starRings.Length], new double[rings.Length]);
        for (var k = 0; k < count; k++)
        {
            var i = pixels[k];
            (round[k], own[k]) = ((int)(window.Distance[i] / 2), Math.Min((int)FromMiddle(window, i).R, rings.Length - 1));
            (values[k], limit[k], weights[k]) = (light[i], 3 * (double)scatter[i], 1 / ((double)scatter[i] * scatter[i]));
            starWeight[round[k]] += weights[k];
            weight[own[k]] += weights[k];
        }

        // The star's rings and the disc's take turns, each on what the other leaves.
        var (starSum, sum) = (new double[starRings.Length], new double[rings.Length]);
        for (var n = 0; n < rounds; n++)
        {
            Array.Clear(starSum);
            Array.Clear(sum);
            for (var k = 0; k < count; k++)
            {
                starSum[round[k]] += weights[k] * Math.Clamp(values[k] - rings[own[k]] - starRings[round[k]], -limit[k], limit[k]);
            }
            for (var r = 0; r < starRings.Length; r++)
            {
                starRings[r] += starSum[r] / (starWeight[r] + 1e-12);
            }
            for (var k = 0; k < count; k++)
            {
                sum[own[k]] += weights[k] * Math.Clamp(values[k] - rings[own[k]] - starRings[round[k]], -limit[k], limit[k]);
            }
            for (var r = 0; r < rings.Length; r++)
            {
                rings[r] += sum[r] / (weight[r] + 1e-12);
            }
            rings = GiantFilters.Smooth(rings, .8, LineEdge.Nearest);
            // The disc ends at its edge, and it is light: it takes none away. Where it lies nearly about the star the photo shows only the two
            // together. A disc below zero then held the star's own light as much too high, pass after pass.
            rings.AsSpan(RadiusPx + 12).Clear();
            for (var r = 0; r < rings.Length; r++)
            {
                rings[r] = Math.Max(rings[r], 0);
            }
        }

        // How uneven it is: once and twice round.
        const double evenShare = .35;
        var columns = new double[4][];
        for (var j = 0; j < columns.Length; j++)
        {
            columns[j] = new double[count];
        }
        var left = new double[count];
        for (var k = 0; k < count; k++)
        {
            var (r, angle) = FromMiddle(window, pixels[k]);
            var height = rings[own[k]];
            left[k] = Math.Clamp(values[k] - height - starRings[round[k]], -limit[k], limit[k]);
            for (var j = 0; j < columns.Length; j++)
            {
                columns[j][k] = Turn(j, angle) * height;
            }
            if (!(r < RadiusPx + 8 && r > RadiusPx * evenShare))
            {
                weights[k] = 0;
            }
        }
        var uneven = GiantMath.Solve(columns, left, weights) ?? new double[columns.Length];

        var places = new double[rings.Length];
        for (var r = 0; r < places.Length; r++)
        {
            places[r] = r + .5;
        }
        var result = new float[light.Length];
        for (var i = 0; i < result.Length; i++)
        {
            var (r, angle) = FromMiddle(window, i);
            if (r > places[^1])
            {
                continue;
            }
            var tilt = 0.0;
            for (var j = 0; j < uneven.Length; j++)
            {
                tilt += Math.Clamp(uneven[j], -.6, .6) * Turn(j, angle);
            }
            result[i] = (float)(GiantMath.Read(places, rings, r) * Math.Max(1 + (tilt * Math.Min(r / (RadiusPx * evenShare), 1)), 0));
        }
        return result;

        static double Turn(int j, double angle) => j switch
        {
            0 => Math.Cos(angle),
            1 => Math.Sin(angle),
            2 => Math.Cos(2 * angle),
            _ => Math.Sin(2 * angle),
        };
    }

    private (double R, double Angle) FromMiddle(GiantWindow window, int pixel)
    {
        var (dx, dy) = ((pixel % window.Side) - window.X - X, (pixel / window.Side) - window.Y - Y);
        return (Math.Sqrt((dx * dx) + (dy * dy)), Math.Atan2(dy, dx));
    }
}

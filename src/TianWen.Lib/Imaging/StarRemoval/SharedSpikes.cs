using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>A bright star as the photo's others see it: where it stands, how high it is in each colour and altogether, and the noise there.</summary>
internal readonly record struct BrightStar(double X, double Y, double[] Heights, double Height, double Noise);

/// <summary>
/// The spikes of a photo's stars: where they point, and how much light they have along and across for a star's height. Its bright stars say it together.
/// </summary>
/// <remarks>
/// <para>
/// A telescope's spider gives every star the same spikes, as bright as the star is high. One star's stand among its neighbours and on whatever nebula there is,
/// so a single star says little of them, and what was left of a spike was found as a row of small stars, or not found and left standing. The middle over all of
/// the photo's bright stars has neither neighbour nor nebula in it: on the Running Chicken photo of 2026-02-20 254 stars put its four spikes 12 to 13 times the
/// scatter over all directions, and on four photos through telescopes without a spider no direction came to 4 of them together with the one opposite.
/// </para>
/// <para>
/// A spike is the light bent at a vane, so every colour has its own dark places along it, the further out the redder it is: there blue 31 px from a star,
/// green 34 and red 42, and each comes back past that. So each colour's light is taken as it was read. Held to fall all the way out, it dug green and blue out of
/// those places, and red spots stood there.
/// </para>
/// <para>
/// The highest stars count for the most, so a few of them can say it alone. On a photo of the Sculptor galaxy four by its lower edge did, where an off-axis guider's
/// prism stands: they have a line up and down, one of them five times as much of it as the next, and the others lost what they never had. So the stars are asked one
/// by one whether they share it, and each counts for as much as it can tell. There half of them did, and on photos whose stars do share one more than two in three,
/// from 69 to 88 in 100 by colour on a photo of LDN 1622. What only some have is each one's own (<see cref="EdgeSpikes"/>).
/// </para>
/// </remarks>
internal sealed class SharedSpikes
{
    /// <summary>With fewer bright stars nothing is said.</summary>
    internal const int LeastStars = 5;

    // The highest of them are enough.
    private const int MostStars = 400;

    // Read from here on, px from a star's middle, in so many steps of so many px: nearer in is its burnt top, and further out not even the highest has any.
    private const int FromPx = 8;
    private const int StepPx = 2;
    private const int Steps = 32;

    private const int Directions = 360;

    // The steps that tell the directions, 12 to 24 px out: past the burnt tops, and where all of them have light over the noise.
    private const int TellFrom = 2;
    private const int TellTo = 8;

    // A spike stands so many times over the scatter of all directions, and so does the one opposite, which an edge gives with it.
    private const double LeastTimes = 4.0;

    // At least this share of the stars has it, or this share of it. A star tells for sure where it is so many times over its own scatter.
    private const double LeastSharing = 2.0 / 3.0;
    private const double LeastShare = 0.5;
    private const double ShowsTimes = 4.0;

    // Two of them are at least so many degrees apart.
    private const int ApartDegrees = 7;

    // Along it, light counts from so many times the scatter on.
    private const double LeastAlong = 3.0;

    // How far to either side of its middle a spike is read, px, and under which share of its middle's light it ends.
    private const int AcrossPx = 9;
    private const double LeastAcross = 0.05;

    private readonly ImmutableArray<(double Cos, double Sin)> _directions;
    private readonly float[][] _along;
    private readonly float[] _across;

    private SharedSpikes(ImmutableArray<double> degrees, float[][] along, float[] across)
    {
        Degrees = degrees;
        _directions = [.. degrees.Select(static d => (Math.Cos(double.DegreesToRadians(d)), Math.Sin(double.DegreesToRadians(d))))];
        _along = along;
        _across = across;
        var last = Enumerable.Range(0, Steps).Where(s => along.Any(a => a[s] > 0)).DefaultIfEmpty(-1).Max();
        ReachPx = last < 0 ? 0 : FromPx + ((last + 1) * StepPx);
    }

    /// <summary>Where they point, in degrees from the row's direction towards the column's.</summary>
    public ImmutableArray<double> Degrees { get; }

    /// <summary>How far from a star's middle they have light, px.</summary>
    public int ReachPx { get; }

    /// <summary>The light of a star of height one at an offset from its middle.</summary>
    public double At(int channel, double dx, double dy)
    {
        var most = 0.0;
        foreach (var (cos, sin) in _directions)
        {
            var along = (dx * cos) + (dy * sin);
            var across = Math.Abs((dy * cos) - (dx * sin));
            if (along > 0 && along < ReachPx && across < AcrossPx)
            {
                most = Math.Max(most, Along(_along[channel], along) * Across(across));
            }
        }
        return most;
    }

    private static double Along(float[] light, double r)
    {
        var place = Math.Max(0.0, ((r - FromPx) / StepPx) - 0.5);
        var i = (int)place;
        var next = i + 1 < Steps ? light[i + 1] : 0f;
        return i >= Steps ? 0.0 : light[i] + ((place - i) * (next - light[i]));
    }

    private double Across(double t) => Across(_across, t);

    private static double Across(float[] share, double t)
    {
        var i = (int)t;
        return i >= AcrossPx ? 0.0 : share[i] + ((t - i) * ((i + 1 < AcrossPx ? share[i + 1] : 0f) - share[i]));
    }

    /// <summary>Reads them off a photo; null where its stars have none, or are too few to say.</summary>
    /// <param name="planes">The photo's colours, row by row.</param>
    /// <param name="absent">The pixels without data.</param>
    /// <param name="stars">Its bright stars.</param>
    /// <param name="logger">Is told what only some of the stars have.</param>
    public static SharedSpikes? Read(float[][] planes, int width, int height, BitMatrix? absent, IReadOnlyCollection<BrightStar> stars, CancellationToken ct, ILogger? logger = null)
    {
        var bright = stars.Where(static s => s.Noise > 0 && s.Height > 0).OrderByDescending(static s => s.Height / s.Noise).Take(MostStars).ToArray();
        if (bright.Length < LeastStars)
        {
            return null;
        }
        var channels = planes.Length;
        const int Cells = Steps * Directions;
        // Every star's light by step and direction, over the middle of its ring and for a height of one.
        using var read = ScratchMemory.Rent<float>(bright.Length * channels * Cells);
        var memory = read.Memory;
        ParallelFor.Run(bright.Length, i =>
        {
            for (var c = 0; c < channels; c++)
            {
                ReadRays(planes[c], width, height, absent, bright[i], (float)bright[i].Heights[c], memory.Span.Slice(((i * channels) + c) * Cells, Cells));
            }
        });
        ct.ThrowIfCancellationRequested();

        // Their middle, each star counting for as much as it is high: far out only the highest have light over the noise.
        var together = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            together[c] = new float[Cells];
        }
        ParallelFor.Run(channels * Steps, k =>
        {
            var (c, step) = (k / Steps, k % Steps);
            var values = new float[bright.Length];
            var weights = new float[bright.Length];
            for (var d = 0; d < Directions; d++)
            {
                var n = 0;
                for (var i = 0; i < bright.Length; i++)
                {
                    var v = memory.Span[(((i * channels) + c) * Cells) + (step * Directions) + d];
                    if (float.IsFinite(v))
                    {
                        (values[n], weights[n]) = (v, (float)(bright[i].Height / bright[i].Noise));
                        n++;
                    }
                }
                together[c][(step * Directions) + d] = n < LeastStars ? 0f : StatisticsHelper.WeightedMedian(values.AsSpan(0, n), weights.AsSpan(0, n));
            }
        });
        ct.ThrowIfCancellationRequested();

        var tell = new float[Directions];
        for (var d = 0; d < Directions; d++)
        {
            var sum = 0.0;
            for (var c = 0; c < channels; c++)
            {
                for (var step = TellFrom; step < TellTo; step++)
                {
                    sum += together[c][(step * Directions) + Turned(d, -1)] + together[c][(step * Directions) + d] + together[c][(step * Directions) + Turned(d, 1)];
                }
            }
            tell[d] = (float)sum;
        }
        var (level, scatter) = MiddleAndScatter(tell);
        var degrees = DirectionsOf(tell, level, scatter, (direction, light) =>
        {
            var share = ShareThatHasIt(memory.Span, bright.Length, channels, direction, light);
            logger?.LogInformation("SharedSpikes: the bright stars have a spike at {Degrees} degrees together, and {Share:P0} of them each for itself.", direction, share);
            return share >= LeastSharing;
        });
        if (degrees.IsEmpty)
        {
            return null;
        }
        var across = AcrossThem(together, degrees);
        var along = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            along[c] = AlongThem(together[c], degrees, across);
        }
        return new SharedSpikes(degrees, along, across);
    }

    private static int Turned(int direction, int by) => (direction + by + Directions) % Directions;

    // One star's light in one colour by step and direction, over the middle of its ring; NaN where there is no data.
    private static void ReadRays(float[] plane, int width, int height, BitMatrix? absent, in BrightStar star, float starHeight, Span<float> cells)
    {
        Span<float> ring = stackalloc float[Directions];
        Span<float> sorted = stackalloc float[Directions];
        Span<int> counts = stackalloc int[Directions];
        for (var step = 0; step < Steps; step++)
        {
            var cell = cells.Slice(step * Directions, Directions);
            cell.Clear();
            counts.Clear();
            for (var r = FromPx + (step * StepPx); r < FromPx + ((step + 1) * StepPx); r++)
            {
                var n = 0;
                for (var d = 0; d < Directions; d++)
                {
                    var (sin, cos) = Math.SinCos(d * Math.PI / 180.0);
                    ring[d] = Between(plane, width, height, absent, star.X + (r * cos), star.Y + (r * sin));
                    if (float.IsFinite(ring[d]))
                    {
                        sorted[n++] = ring[d];
                    }
                }
                if (n == 0)
                {
                    continue;
                }
                var middle = StatisticsHelper.NthSmallest(sorted[..n], n / 2);
                for (var d = 0; d < Directions; d++)
                {
                    if (float.IsFinite(ring[d]))
                    {
                        cell[d] += ring[d] - middle;
                        counts[d]++;
                    }
                }
            }
            for (var d = 0; d < Directions; d++)
            {
                cell[d] = counts[d] > 0 && starHeight > 0 ? cell[d] / counts[d] / starHeight : float.NaN;
            }
        }
    }

    // Between four pixels; NaN where one of them is not in the photo or has no data.
    private static float Between(float[] plane, int width, int height, BitMatrix? absent, double x, double y)
    {
        var (x0, y0) = ((int)Math.Floor(x), (int)Math.Floor(y));
        if (x0 < 0 || y0 < 0 || x0 + 1 >= width || y0 + 1 >= height
            || (absent is { } without && (without[y0, x0] || without[y0, x0 + 1] || without[y0 + 1, x0] || without[y0 + 1, x0 + 1])))
        {
            return float.NaN;
        }
        var (tx, ty) = ((float)(x - x0), (float)(y - y0));
        var i = (y0 * width) + x0;
        return ((1f - ty) * (((1f - tx) * plane[i]) + (tx * plane[i + 1]))) + (ty * (((1f - tx) * plane[i + width]) + (tx * plane[i + width + 1])));
    }

    // Over the directions that have data: a star by the photo's edge has none in some.
    private static (double Middle, double Scatter) MiddleAndScatter(ReadOnlySpan<float> values)
    {
        Span<float> copy = stackalloc float[Directions];
        var n = 0;
        foreach (var value in values)
        {
            if (float.IsFinite(value))
            {
                copy[n++] = value;
            }
        }
        if (n == 0)
        {
            return (double.NaN, double.NaN);
        }
        var middle = StatisticsHelper.NthSmallest(copy[..n], n / 2);
        n = 0;
        foreach (var value in values)
        {
            if (float.IsFinite(value))
            {
                copy[n++] = Math.Abs(value - middle);
            }
        }
        return (middle, 1.4826 * StatisticsHelper.NthSmallest(copy[..n], n / 2));
    }

    // Which share of the stars has the light, or half of it at least, that the middle over all of them has in a direction and the one opposite. Each counts for as
    // much as it can tell: fully where that light is ShowsTimes its own scatter over all directions, and less with the square of that where it is not.
    private static double ShareThatHasIt(ReadOnlySpan<float> read, int stars, int channels, int direction, double light)
    {
        const int Cells = Steps * Directions;
        Span<float> own = stackalloc float[Directions];
        var (have, all) = (0.0, 0.0);
        for (var i = 0; i < stars; i++)
        {
            own.Clear();
            for (var c = 0; c < channels; c++)
            {
                for (var step = TellFrom; step < TellTo; step++)
                {
                    var ring = read.Slice((((i * channels) + c) * Cells) + (step * Directions), Directions);
                    for (var d = 0; d < Directions; d++)
                    {
                        own[d] += ring[Turned(d, -1)] + ring[d] + ring[Turned(d, 1)];
                    }
                }
            }
            var (middle, scatter) = MiddleAndScatter(own);
            var least = Math.Min(own[direction], own[Turned(direction, Directions / 2)]) - middle;
            if (double.IsFinite(least) && scatter > 0)
            {
                var weight = Math.Pow(Math.Min(1.0, light / (ShowsTimes * scatter)), 2);
                all += weight;
                have += least >= LeastShare * light ? weight : 0.0;
            }
        }
        return all > 0 ? have / all : 0.0;
    }

    // The directions in which there is a spike and one opposite that the stars share, each at the middle of its light.
    private static ImmutableArray<double> DirectionsOf(float[] tell, double level, double scatter, Func<int, double, bool> areShared)
    {
        const int Half = Directions / 2;
        if (!(scatter > 0))
        {
            return [];
        }
        var both = new double[Half];
        for (var d = 0; d < Half; d++)
        {
            both[d] = (Math.Min(tell[d], tell[d + Half]) - level) / scatter;
        }
        var found = ImmutableArray.CreateBuilder<double>();
        for (var d = 0; d < Half; d++)
        {
            var isHighest = both[d] > LeastTimes;
            for (var k = 1; isHighest && k < ApartDegrees; k++)
            {
                isHighest = both[d] >= both[(d + k) % Half] && both[d] > both[(d - k + Half) % Half];
            }
            if (isHighest && areShared(d, both[d] * scatter))
            {
                found.Add(MiddleOf(tell, d, level));
                found.Add(MiddleOf(tell, d + Half, level));
            }
        }
        return found.ToImmutable();

        static double MiddleOf(float[] tell, int direction, double level)
        {
            var (sum, weights) = (0.0, 0.0);
            for (var k = -ApartDegrees / 2; k <= ApartDegrees / 2; k++)
            {
                var weight = Math.Max(0.0, tell[Turned(direction, k)] - level);
                (sum, weights) = (sum + (weight * k), weights + weight);
            }
            return direction + (weights > 0 ? sum / weights : 0.0);
        }
    }

    // A colour's light along a spike, step by step: the middle of all of them, out to the last step at which that is over the scatter. Each is read with the
    // form it has across, by least squares: in the middle over 3 degrees, 2.6 px at 50, a third of a drawn spike's light there was missing.
    private static float[] AlongThem(float[] together, ImmutableArray<double> degrees, float[] across)
    {
        var along = new float[Steps];
        Span<float> of = stackalloc float[degrees.Length];
        var end = 0;
        for (var step = 0; step < Steps; step++)
        {
            var ring = together.AsSpan(step * Directions, Directions);
            var r = FromPx + ((step + 0.5) * StepPx);
            var weights = 0.0;
            for (var i = 0; i < degrees.Length; i++)
            {
                var (light, own) = (0.0, 0.0);
                for (var d = 0; d < Directions; d++)
                {
                    var turn = Math.IEEERemainder(d - degrees[i], Directions) * Math.PI / 180.0;
                    var share = Math.Abs(turn) < Math.PI / 2.0 ? Across(across, r * Math.Abs(Math.Sin(turn))) : 0.0;
                    (light, own) = (light + (share * ring[d]), own + (share * share));
                }
                of[i] = own > 0 ? (float)(light / own) : 0f;
                weights += own;
            }
            var middle = StatisticsHelper.MedianFast(of);
            along[step] = Math.Max(0f, middle);
            // So many directions told it, all spikes together.
            if (middle * Math.Sqrt(weights) > LeastAlong * MiddleAndScatter(ring).Scatter)
            {
                end = step + 1;
            }
        }
        along.AsSpan(end).Clear();
        return along;
    }

    // The share of a spike's light so many px beside its middle, all colours and all spikes together, where the directions were told.
    private static float[] AcrossThem(float[][] together, ImmutableArray<double> degrees)
    {
        var across = new float[AcrossPx];
        var middle = 0.0;
        for (var t = 0; t < AcrossPx; t++)
        {
            var sum = 0.0;
            for (var step = TellFrom; step < TellTo; step++)
            {
                var beside = Math.Atan2(t, FromPx + ((step + 0.5) * StepPx)) * 180.0 / Math.PI;
                foreach (var ring in together)
                {
                    foreach (var direction in degrees)
                    {
                        sum += At(ring, step, direction + beside) + At(ring, step, direction - beside);
                    }
                }
            }
            if (t == 0)
            {
                middle = sum;
            }
            var share = middle > 0 ? sum / middle : 0.0;
            across[t] = share < LeastAcross ? 0f : (float)Math.Min(t == 0 ? 1.0 : across[t - 1], share);
        }
        return across;

        static double At(float[] together, int step, double degrees)
        {
            var place = ((degrees % Directions) + Directions) % Directions;
            var d = (int)place;
            var (here, next) = (together[(step * Directions) + (d % Directions)], together[(step * Directions) + Turned(d, 1)]);
            return here + ((place - d) * (next - here));
        }
    }
}

using System;
using TianWen.Lib.Imaging.StarRemoval.Giants;

namespace TianWen.Lib.Imaging.StarRemoval.Halos;

/// <summary>
/// The halo about one place: a disc, flat or hollow, up to an edge beyond which there is nothing (<see cref="HaloEdge"/>). Everything is in units of each colour's noise.
/// </summary>
/// <remarks>
/// A halo is not quite round, and a very bright star's is uneven. What the directions show beside the round part is told by <see cref="Waves"/> turns about the place, and belongs
/// to the halo as far as the sky beyond the edge shows less of the same.
/// </remarks>
internal sealed class Halo
{
    /// <summary>How many turns the uneven part is told by: beside the place, stretched, three-cornered.</summary>
    private const int Waves = 3;

    // The first ring that counts where unevenness is compared: nearer the place lies what the star removal filled in.
    private const int First = 1;

    // A field that stands higher over the round part than the disc is high, and so much more, holds a star.
    private const double HoldsAStar = 2;

    private readonly int _end;
    private readonly double[] _round, _level, _waves;
    private readonly double _unevenShare;

    private Halo(HaloEdge edge, int end, double[] round, double[] level, double[] waves, double unevenShare)
        => (Edge, RadiusPx, _end, _round, _level, _waves, _unevenShare) = (edge, RadiusOf(round, edge.Ring, end), end, round, level, waves, unevenShare);

    /// <summary>Its edge.</summary>
    public HaloEdge Edge { get; }

    /// <summary>How far out its light has fallen to half of what it is inside its edge.</summary>
    public double RadiusPx { get; }

    /// <summary>How far out something of it is found.</summary>
    public double ReachPx => HaloBoard.OuterPx(_end);

    /// <summary>The first ring that has nothing of it.</summary>
    public int FirstBeyond => _end + 1;

    /// <summary>All its light, the colours added up.</summary>
    public double Light
    {
        get
        {
            var light = 0.0;
            for (var i = 0; i < _round.Length; i++)
            {
                light += _round[i] * HaloBoard.Area[i % HaloBoard.Rings];
            }

            return light;
        }
    }

    /// <summary>The halo with that edge; null where the sky beyond is not to be read.</summary>
    /// <param name="fields">The board's fields (<see cref="HaloBoard.Read"/>), colour after colour.</param>
    /// <param name="together">The same, all colours together.</param>
    /// <param name="edge">Its edge.</param>
    public static Halo? Measure(ReadOnlySpan<double> fields, ReadOnlySpan<double> together, HaloEdge edge)
    {
        const int directions = HaloBoard.Directions;
        var (rings, colours, end) = (HaloBoard.Rings, fields.Length / HaloBoard.FieldsEach, EndOf(together, edge.Ring));
        var (round, level, waves) = (new double[colours * rings], new double[colours * rings], new double[colours * rings * 2 * Waves]);
        var last = Math.Min(rings, end + 1 + SkyPlane.Rings);
        Span<double> own = stackalloc double[directions];
        for (var c = 0; c < colours; c++)
        {
            var colour = fields.Slice(c * HaloBoard.FieldsEach, HaloBoard.FieldsEach);
            if (SkyPlane.Through(colour, end + 1) is not { } sky)
            {
                return null;
            }

            for (var ring = 0; ring <= end; ring++)
            {
                OverTheSky(colour, sky, ring, own);
                round[(c * rings) + ring] = Math.Max(HaloBoard.OnAllSides(own, 0), 0);
            }

            // A ring that shows nothing takes what its neighbours show.
            GiantMath.FillGaps(round[(c * rings)..((c * rings) + end + 1)]).CopyTo(round, c * rings);
            var most = HoldsAStar;
            for (var ring = 0; ring <= end; ring++)
            {
                most = Math.Max(most, round[(c * rings) + ring] + HoldsAStar);
            }

            for (var ring = 0; ring < last; ring++)
            {
                OverTheSky(colour, sky, ring, own);
                var at = (c * rings) + ring;
                for (var d = 0; d < directions; d++)
                {
                    var over = own[d] - round[at];
                    // Also passes over one that is not a number.
                    if (!(over <= most))
                    {
                        continue;
                    }

                    level[at] += over / directions;
                    for (var turn = 0; turn < Waves; turn++)
                    {
                        var (sin, cos) = Math.SinCos((turn + 1) * HaloBoard.AngleOf(d));
                        waves[(at * 2 * Waves) + (2 * turn)] += cos * over * 2 / directions;
                        waves[(at * 2 * Waves) + (2 * turn) + 1] += sin * over * 2 / directions;
                    }
                }
            }
        }

        // What is uneven inside is the halo's as far as the sky beyond shows less of it.
        var (inside, beyond) = (Unevenness(waves, colours, First, end + 1), Unevenness(waves, colours, end + 1, last));
        return new Halo(edge, end, round, level, waves, inside > 0 ? Math.Max(0, 1 - (beyond / inside)) : 0);
    }

    /// <summary>What of one colour the halo adds to the sky at an offset from its middle, never less than nothing.</summary>
    public double At(int colour, double dx, double dy)
    {
        var r = Math.Sqrt((dx * dx) + (dy * dy));
        var (ring, part) = PlaceOf(r);
        if (ring > _end)
        {
            return 0;
        }

        // Straight between the middles of two rings, and down to nothing beyond the last.
        var at = (colour * HaloBoard.Rings) + ring;
        var more = ring < _end;
        var amount = Between(_round, at, 1, 0) + (_unevenShare * Between(_level, at, 1, 0));
        var (cos, sin) = r > 0 ? (dx / r, dy / r) : (0.0, 0.0);
        var (c, s) = (cos, sin);
        for (var turn = 0; turn < Waves; turn++)
        {
            amount += _unevenShare * ((c * Between(_waves, at, 2 * Waves, 2 * turn)) + (s * Between(_waves, at, 2 * Waves, (2 * turn) + 1)));
            (c, s) = ((c * cos) - (s * sin), (s * cos) + (c * sin));
        }

        return Math.Max(amount, 0);

        double Between(double[] values, int first, int each, int of) => (values[(first * each) + of] * (1 - part)) + (more ? values[((first + 1) * each) + of] * part : 0);
    }

    // The ring that an edge is found in is where the step is clearest, which may be three rings inside of where the light falls.
    private static double RadiusOf(ReadOnlySpan<double> round, int edge, int end)
    {
        Span<double> light = stackalloc double[HaloBoard.Rings];
        light.Clear();
        for (var i = 0; i < round.Length; i++)
        {
            light[i % light.Length] += round[i];
        }

        var half = 0.0;
        for (var i = edge - HaloEdge.RimRings; i < edge; i++)
        {
            half += light[i] / (2 * HaloEdge.RimRings);
        }

        var ring = edge;
        while (ring <= end && light[ring] > half)
        {
            ring++;
        }

        // Straight between the middles of the two rings.
        var (inner, outer, from, to) = (light[ring - 1], light[ring], HaloBoard.MiddlePx[ring - 1], HaloBoard.MiddlePx[ring]);
        return inner > half ? from + ((to - from) * (inner - half) / (inner - outer)) : from;
    }

    // Something of it may be found a little beyond its edge: on to the ring from which the light no longer falls.
    private static int EndOf(ReadOnlySpan<double> together, int edge)
    {
        const double fall = 0.35;
        const int next = 4;
        Span<double> after = stackalloc double[next];
        var end = edge;
        while (end < HaloBoard.Rings - next - 2)
        {
            for (var i = 0; i < next; i++)
            {
                after[i] = HaloBoard.OnAllSides(together, end + 1 + i);
            }

            if (!(HaloBoard.OnAllSides(together, end) - HaloBoard.MiddleOf(after) > fall))
            {
                break;
            }

            end++;
        }

        return end;
    }

    // The square of what the waves show, the average over the area of these rings.
    private static double Unevenness(ReadOnlySpan<double> waves, int colours, int from, int to)
    {
        var (sum, area) = (0.0, 0.0);
        for (var ring = from; ring < to; ring++)
        {
            area += HaloBoard.Area[ring];
            for (var c = 0; c < colours; c++)
            {
                foreach (var wave in waves.Slice(((c * HaloBoard.Rings) + ring) * 2 * Waves, 2 * Waves))
                {
                    sum += HaloBoard.Area[ring] * wave * wave;
                }
            }
        }

        return sum / area;
    }

    // One ring's fields over the sky's plane.
    private static void OverTheSky(ReadOnlySpan<double> fields, SkyPlane sky, int ring, Span<double> over)
    {
        for (var d = 0; d < over.Length; d++)
        {
            over[d] = fields[(ring * over.Length) + d] - sky.Under(ring, d);
        }
    }

    // The ring whose middle lies next below a distance, and how far on to the next one's it is.
    private static (int Ring, double Part) PlaceOf(double r)
    {
        var middles = HaloBoard.MiddlePx;
        if (r <= middles[0])
        {
            return (0, 0);
        }

        var ring = 0;
        while (ring + 1 < middles.Length && middles[ring + 1] <= r)
        {
            ring++;
        }

        return ring + 1 < middles.Length ? (ring, (r - middles[ring]) / (middles[ring + 1] - middles[ring])) : (int.MaxValue, 0);
    }
}

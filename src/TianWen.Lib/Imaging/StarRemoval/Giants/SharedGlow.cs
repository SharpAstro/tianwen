using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>One giant's glow as it was measured, for <see cref="SharedGlow"/>.</summary>
/// <param name="X">The giant's place on the photo.</param>
/// <param name="Y">The giant's place on the photo.</param>
/// <param name="FromPx">Nearer the giant than this nothing could be measured.</param>
/// <param name="Sigma">The sky's noise, per colour.</param>
/// <param name="Round">Its round light, per colour, at each of <see cref="SharedGlow.Distances"/> distances.</param>
/// <param name="Rays">How much more or less than that each direction holds, as a share of it, per colour, on <see cref="GiantRays"/>'
/// grid; no number where another star or the photo's edge hides it.</param>
/// <param name="Spikes">The lines a spider draws through it.</param>
internal sealed record GiantGlow(double X, double Y, double FromPx, double[] Sigma, double[][] Round, float[][] Rays, (double One, double Other)[] Spikes);

/// <summary>
/// The light a photo's telescope gives every bright star alike, per colour: how it falls off with the distance, and how it changes
/// with the direction. It is read off the giants that have no nebula of their own, the middle of them at every distance and direction,
/// so that what is only one star's (a nebula, a neighbour, a faulty reading) is not in it. Both change a little over the photo, so it
/// is read for one place of it, and the giants near that say more. A star with a nebula is held against it: what it holds more is the
/// nebula's.
/// </summary>
internal sealed class SharedGlow
{
    /// <summary>How many distances the round light is given at: <see cref="GiantRays"/>' own, and on past them.</summary>
    public const int Distances = 246;

    // One giant is no measure of what the others have, and past two dozen the weakest say nothing new.
    private const int Fewest = 2, Most = 24;

    // Two stars side by side are alike to about the first share of their light, and two that are half the photo's diagonal apart to the
    // second: their patterns change over the field. Of the 25 giants on a photo of the Pleiades each was off from the others by 7 % of its
    // light next to its burnt middle where the near ones said more, and by 12 % where all said the same.
    private const double Alike = .02, AlikeAcross = .35;

    // A spider's line is in every bright star of a photo. The strongest so many are asked, and half of them must have it, their
    // directions within this many degrees: one star alone may have a wisp of its nebula or a neighbour's glow for one.
    private const int AskedForSpikes = 4;
    private const double SameLineDegrees = 2;

    // The giants are scaled to each other from where both can be read out to here.
    private const double ScaledToPx = 60;

    // A star's middle, read off its burnt top, may lie a pixel or so beside the middle of its glow. How far, the glow says next to the
    // burnt middle: out to this many times where the star can be read from.
    private const double CentredTo = 1.6;

    // The middle of the giants is smoothed over so many steps of the distance. The first few have nothing before them to be smoothed with,
    // and there the light comes out up to 7 % too weak.
    private const double SmoothSteps = 1.5;
    private const int TooWeakSteps = 3;

    private readonly double[][] _round;
    private readonly float[][] _rays;

    private SharedGlow(double[][] round, float[][] rays, (double One, double Other)[] spikes, double fromPx)
        => (_round, _rays, Spikes, FromPx) = (round, rays, spikes, fromPx);

    /// <summary>Nearer a star than this none of the giants could be read, and the light is given as it was last seen, which is too weak.</summary>
    public double FromPx { get; }

    /// <summary>The lines the telescope's spider draws through every star; empty for a telescope without one.</summary>
    public (double One, double Other)[] Spikes { get; }

    /// <summary>What these giants, the strongest first, have in common at a place of the photo. Null where there are too few to say.</summary>
    /// <param name="giants">The photo's giants without a nebula.</param>
    /// <param name="x">The place it is for.</param>
    /// <param name="y">The place it is for.</param>
    /// <param name="halfDiagonalPx">Half the photo's diagonal.</param>
    public static SharedGlow? From(IReadOnlyList<GiantGlow> giants, double x, double y, double halfDiagonalPx)
    {
        if (giants.Count < Fewest)
        {
            return null;
        }
        var count = Math.Min(giants.Count, Most);
        // By how much each differs from a star here, as a share of its light, squared.
        var differs = new double[count];
        for (var k = 0; k < count; k++)
        {
            var (dx, dy) = ((giants[k].X - x) / halfDiagonalPx, (giants[k].Y - y) / halfDiagonalPx);
            differs[k] = (Alike * Alike) + (AlikeAcross * AlikeAcross * ((dx * dx) + (dy * dy)));
        }
        var channels = giants[0].Sigma.Length;
        var (round, rays, fromPx) = (new double[channels][], new float[channels][], 0.0);
        for (var c = 0; c < channels; c++)
        {
            (round[c], var nearest) = RoundOf(giants, differs, c);
            rays[c] = RaysOf(giants, differs, c, round[c]);
            fromPx = Math.Max(fromPx, GiantRays.DistanceOf(nearest + TooWeakSteps));
        }
        return new SharedGlow(round, rays, SpikesOf(giants), fromPx);
    }

    // The lines the strongest giants have, as the strongest that has each has it.
    private static (double One, double Other)[] SpikesOf(IReadOnlyList<GiantGlow> giants)
    {
        var asked = Math.Min(giants.Count, AskedForSpikes);
        var shared = new List<(double One, double Other)>();
        static bool Same((double One, double Other) line, (double One, double Other) other)
            => Math.Abs(Math.IEEERemainder(line.One - other.One, Math.PI)) < double.DegreesToRadians(SameLineDegrees);
        for (var k = 0; k < asked; k++)
        {
            foreach (var line in giants[k].Spikes)
            {
                var have = 0;
                for (var j = 0; j < asked; j++)
                {
                    have += Array.Exists(giants[j].Spikes, other => Same(line, other)) ? 1 : 0;
                }
                if (have >= Math.Max(2, (asked + 1) / 2) && !shared.Exists(other => Same(line, other)))
                {
                    shared.Add(line);
                }
            }
        }
        return [.. shared];
    }

    // How sure a giant's light at one distance is, as a share of itself: 1 over the error squared, 0 where it cannot be read.
    private static double SayOf(GiantGlow giant, double differs, int c, int step)
    {
        var noise = giant.Sigma[c] / Math.Max(giant.Round[c][step], 1e-3 * giant.Sigma[c]);
        return GiantRays.DistanceOf(step) < giant.FromPx ? 0 : 1 / (differs + (noise * noise));
    }

    // The logarithm of the round light by the distance, as strong as the strongest giant's, and the first step any giant could be read at.
    private static (double[] Shape, int Nearest) RoundOf(IReadOnlyList<GiantGlow> giants, double[] differs, int c)
    {
        const int rounds = 4;
        var count = differs.Length;
        var logs = new double[count][];
        for (var k = 0; k < count; k++)
        {
            var least = 1e-3 * giants[k].Sigma[c];
            logs[k] = Array.ConvertAll(giants[k].Round[c], light => Math.Log(Math.Max(light, least)));
        }
        var shape = logs[0];
        var known = GiantRays.StepAt(giants[0].FromPx);
        var (values, says) = (new double[count], new double[count]);
        for (var round = 0; round < rounds; round++)
        {
            var scale = new double[count];
            for (var k = 0; k < count; k++)
            {
                var (sum, weight) = (0.0, 0.0);
                for (var step = known; GiantRays.DistanceOf(step) <= ScaledToPx; step++)
                {
                    var say = SayOf(giants[k], differs[k], c, step);
                    (sum, weight) = (sum + (say * (logs[k][step] - shape[step])), weight + say);
                }
                scale[k] = weight > 0 ? sum / weight : double.NaN;
            }
            var next = new double[Distances];
            var nearest = Distances;
            for (var step = Distances - 1; step >= 0; step--)
            {
                var n = 0;
                for (var k = 0; k < count; k++)
                {
                    if (SayOf(giants[k], differs[k], c, step) is > 0 and var say && double.IsFinite(scale[k]))
                    {
                        (values[n], says[n]) = (logs[k][step] - scale[k], say);
                        n++;
                    }
                }
                // Nearer than any giant can be read the light is as high as it was last seen; the plate is filled there.
                next[step] = n > 0 ? GiantMath.ByWeight(values.AsSpan(0, n), says.AsSpan(0, n), .5) : next[step + 1];
                nearest = n > 0 ? step : nearest;
            }
            // Where a giant joins or leaves the others the middle of them may jump a little.
            var smooth = GiantFilters.Smooth(next.AsSpan(nearest), SmoothSteps, LineEdge.Nearest);
            smooth.CopyTo(next.AsSpan(nearest));
            (shape, known) = (next, nearest);
        }
        return (shape, known);
    }

    private static float[] RaysOf(IReadOnlyList<GiantGlow> giants, double[] differs, int c, double[] round)
    {
        var count = differs.Length;
        var shifts = new (double X, double Y)[count];
        for (var k = 0; k < count; k++)
        {
            shifts[k] = ShiftOf(giants[k], c, round);
        }
        const int directions = GiantRays.Directions;
        var rays = new float[GiantRays.Steps * directions];
        Parallel.For(0, GiantRays.Steps, step =>
        {
            Span<double> values = stackalloc double[Most];
            Span<double> says = stackalloc double[Most];
            var steep = SteepnessAt(round, step);
            var ring = rays.AsSpan(step * directions, directions);
            for (var t = 0; t < directions; t++)
            {
                var (sin, cos) = Math.SinCos(GiantRays.AngleOf(t));
                var n = 0;
                for (var k = 0; k < count; k++)
                {
                    if (SayOf(giants[k], differs[k], c, step) is > 0 and var say && giants[k].Rays[c][(step * directions) + t] is var ray && float.IsFinite(ray))
                    {
                        (values[n], says[n]) = (ray - (steep * ((shifts[k].X * cos) + (shifts[k].Y * sin))), say);
                        n++;
                    }
                }
                ring[t] = n > 0 ? (float)GiantMath.ByWeight(values[..n], says[..n], .5) : 0;
            }
            var middle = StatisticsHelper.MedianFast(ring.ToArray().AsSpan());
            foreach (ref var ray in ring)
            {
                ray -= middle;
            }
        });
        return rays;
    }

    // How far beside its burnt top the middle of a giant's glow lies: a glow off centre is brighter to one side, by as much as it is steep.
    private static (double X, double Y) ShiftOf(GiantGlow giant, int c, double[] round)
    {
        const int directions = GiantRays.Directions;
        double xx = 0, xy = 0, yy = 0, x = 0, y = 0;
        for (var step = GiantRays.StepAt(giant.FromPx); GiantRays.DistanceOf(step) < CentredTo * giant.FromPx; step++)
        {
            var steep = SteepnessAt(round, step);
            for (var t = 0; t < directions; t++)
            {
                if (giant.Rays[c][(step * directions) + t] is var ray && float.IsFinite(ray))
                {
                    var (sin, cos) = Math.SinCos(GiantRays.AngleOf(t));
                    var (dx, dy) = (steep * cos, steep * sin);
                    (xx, xy, yy, x, y) = (xx + (dx * dx), xy + (dx * dy), yy + (dy * dy), x + (dx * ray), y + (dy * ray));
                }
            }
        }
        var whole = (xx * yy) - (xy * xy);
        return whole > 1e-9 * xx * yy ? (((x * yy) - (y * xy)) / whole, ((y * xx) - (x * xy)) / whole) : (0, 0);
    }

    // How much of its light a glow loses with every pixel further out, as a share of it.
    private static double SteepnessAt(double[] round, int step)
    {
        var (before, after) = (Math.Max(step - 1, 0), Math.Min(step + 1, Distances - 1));
        return (round[before] - round[after]) / (GiantRays.DistanceOf(after) - GiantRays.DistanceOf(before));
    }

    /// <summary>The round light at <paramref name="r"/> px, as strong as the strongest giant's.</summary>
    public double RoundAt(int channel, double r)
    {
        var place = Math.Clamp(GiantRays.PlaceOf(r), 0, Distances - 1);
        var step = Math.Min((int)place, Distances - 2);
        return Math.Exp(_round[channel][step] + ((_round[channel][step + 1] - _round[channel][step]) * (place - step)));
    }

    /// <summary>How much of its light the glow loses with every pixel further out at <paramref name="r"/> px, as a share of it.</summary>
    public double SteepnessAt(int channel, double r) => SteepnessAt(_round[channel], (int)Math.Clamp(Math.Round(GiantRays.PlaceOf(r)), 0, Distances - 1));

    /// <summary>The light at a place, by how far across and down from the star it is.</summary>
    public double LightAt(int channel, double dx, double dy)
    {
        var r = Math.Sqrt((dx * dx) + (dy * dy));
        return RoundAt(channel, r) * Math.Max(1 + GiantRays.At(_rays[channel], r, Math.Atan2(dy, dx)), 0);
    }
}

using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>How much more or less light than its round glow each side of a giant holds, as it was measured by itself.</summary>
/// <param name="X">The giant's place on the photo.</param>
/// <param name="Y">The giant's place on the photo.</param>
/// <param name="Round">Its round light in the sky's noises, per colour, at each of <see cref="GiantRays.Steps"/> distances.</param>
/// <param name="Sides">What a side holds more, as a share of that: per colour, for each of <see cref="Directions"/> directions, distance after distance; no
/// number where it cannot be seen.</param>
internal sealed record GiantSides(double X, double Y, double[][] Round, float[][] Sides)
{
    /// <summary>For how many directions: a side turns five times round the star at the most, so that is plenty.</summary>
    public const int Directions = GiantRays.Directions / Every;

    private const int Every = 10;

    /// <summary>Of the sides on <see cref="GiantRays"/>' grid.</summary>
    public static float[] Of(float[] sides)
    {
        var some = new float[GiantRays.Steps * Directions];
        for (var i = 0; i < some.Length; i++)
        {
            some[i] = sides[i * Every];
        }
        return some;
    }

    /// <summary>Back on <see cref="GiantRays"/>' grid, straight between two directions.</summary>
    public static float[] OnTheGrid(float[] some)
    {
        var sides = new float[GiantRays.Steps * GiantRays.Directions];
        for (var i = 0; i < sides.Length; i++)
        {
            var (step, direction) = (i / GiantRays.Directions, i % GiantRays.Directions);
            var (left, part) = (direction / Every, (direction % Every) / (float)Every);
            sides[i] = ((1 - part) * some[(step * Directions) + left]) + (part * some[(step * Directions) + ((left + 1) % Directions)]);
        }
        return sides;
    }
}

/// <summary>
/// The light round a giant that only the photo's giants together show to be the telescope's: a spot at the same place beside several of them
/// (<see cref="SharedSpots"/>), and what the same side of all of them holds more than the round glow.
/// </summary>
/// <remarks>
/// More light on one side of a star may be a nebula's, so past some way out it stays (<see cref="GiantRays"/>), and beside the brightest giants of two
/// photos of the Pleiades two faint patches did, opposite each other, 45 to 105 px out: up to four noises of light like wisps of the nebula. They are the
/// same share of the star's light beside all of that telescope's giants, on the same sides, turning a little over the photo.
/// </remarks>
/// <param name="Spots">The places at which the telescope draws a spot; null for none.</param>
/// <param name="Sides">How much more than the round glow the photo's other giants hold, as a share of it: per colour, on <see cref="GiantRays"/>' grid.
/// Null where they are too few to say.</param>
internal sealed record TelescopeLight(SharedSpots? Spots, float[][]? Sides)
{
    // It takes so many giants to say what a side of all of them holds, and past two dozen the weakest say nothing new.
    private const int FewestGiants = 8, MostGiants = 24;

    // Two giants side by side are alike to about the first share of their light, and two that are half the photo's diagonal apart to the second, as in
    // SharedGlow; and what a nebula adds to a side is so many noises, whatever the star.
    private const double Alike = .02, AlikeAcross = .35, UnevenNoises = 1;

    // What is asked for matters where a side holds at least so many noises, over all directions, so far out or further.
    private const double LeastNoises = .25, FromPx = 45;

    /// <summary>What there is to know for each of a photo's giants, after they were measured one by one. Null where nothing of it was left standing.</summary>
    /// <param name="spots">The spots beside each giant.</param>
    /// <param name="sides">The sides of the giants without a nebula of their own, the strongest first.</param>
    /// <param name="halfDiagonalPx">Half the photo's diagonal.</param>
    public static Func<GiantCandidate, TelescopeLight>? From(IReadOnlyList<ImmutableArray<WeighedSpot>> spots, IReadOnlyList<GiantSides> sides, double halfDiagonalPx)
    {
        var shared = SharedSpots.From(spots);
        var known = sides.Count >= FewestGiants && Array.Exists([.. sides], giant => Matters(giant, OfTheOthers(sides, giant.X, giant.Y, halfDiagonalPx)));
        if (shared is null && !known)
        {
            return null;
        }
        return giant => new TelescopeLight(shared,
            known ? Array.ConvertAll(OfTheOthers(sides, giant.X, giant.Y, halfDiagonalPx), GiantSides.OnTheGrid) : null);
    }

    private static bool Matters(GiantSides giant, float[][] shared)
    {
        for (var c = 0; c < shared.Length; c++)
        {
            for (var step = GiantRays.StepAt(FromPx); step < GiantRays.Steps; step++)
            {
                var sum = 0.0;
                foreach (var side in shared[c].AsSpan(step * GiantSides.Directions, GiantSides.Directions))
                {
                    sum += side;
                }
                if (sum / GiantSides.Directions * giant.Round[c][step] > LeastNoises)
                {
                    return true;
                }
            }
        }
        return false;
    }

    // What each side of the giants holds more than their round glow at a place of the photo: the middle of them, the one that stands there left out, less of it the
    // less they agree on it, and 0 where it is less light and not more.
    internal static float[][] OfTheOthers(IReadOnlyList<GiantSides> giants, double x, double y, double halfDiagonalPx)
    {
        const double itselfPx = 3;
        var others = new List<(GiantSides Giant, double Differs)>();
        foreach (var giant in giants)
        {
            var (dx, dy) = (giant.X - x, giant.Y - y);
            if ((dx * dx) + (dy * dy) > itselfPx * itselfPx && others.Count < MostGiants)
            {
                others.Add((giant, (Alike * Alike) + (AlikeAcross * AlikeAcross * ((dx * dx) + (dy * dy)) / (halfDiagonalPx * halfDiagonalPx))));
            }
        }
        var shared = new float[giants.Count == 0 ? 0 : giants[0].Sides.Length][];
        Span<double> values = stackalloc double[MostGiants];
        Span<double> says = stackalloc double[MostGiants];
        for (var c = 0; c < shared.Length; c++)
        {
            shared[c] = new float[GiantRays.Steps * GiantSides.Directions];
            for (var i = 0; i < shared[c].Length; i++)
            {
                var n = 0;
                foreach (var (giant, differs) in others)
                {
                    var light = giant.Round[c][i / GiantSides.Directions];
                    if (giant.Sides[c][i] is var side && float.IsFinite(side) && light > UnevenNoises)
                    {
                        (values[n], says[n]) = (side, 1 / (differs + (UnevenNoises * UnevenNoises / (light * light))));
                        n++;
                    }
                }
                shared[c][i] = n >= FewestGiants - 1 ? (float)AgreedOn(values[..n], says[..n]) : 0;
            }
        }
        return shared;

        static double AgreedOn(Span<double> values, Span<double> says)
        {
            var middle = GiantMath.ByWeight(values, says, .5);
            if (middle <= 0)
            {
                return 0;
            }
            var (all, squares) = (0.0, 0.0);
            for (var k = 0; k < values.Length; k++)
            {
                values[k] = Math.Abs(values[k] - middle);
                (all, squares) = (all + says[k], squares + (says[k] * says[k]));
            }
            // How far off the middle of so many may be: of as many as they weigh, not of as many as they are.
            var doubt = 1.25 * 1.4826 * GiantMath.ByWeight(values, says, .5) * Math.Sqrt(squares) / all;
            return middle * middle * middle / ((middle * middle) + (doubt * doubt));
        }
    }
}

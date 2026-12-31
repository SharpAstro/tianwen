using System;

namespace TianWen.Lib.Imaging.StarRemoval.Halos;

/// <summary>The edge of a disc of light about a place, read off the fields of a <see cref="HaloBoard"/> with all colours together.</summary>
/// <remarks>
/// A nebula round a star has no such edge. It rises towards the star, or differs from side to side, or goes on. So an edge counts where the light steps down on the weaker sides
/// too, by several times what the step differs from side to side; where the light is no higher in the middle than at the rim; and where little is left beyond.
/// </remarks>
/// <param name="Ring">The ring of the board it lies in.</param>
/// <param name="Height">How high the light stands inside it, in noises.</param>
/// <param name="Clear">The step down on the weaker sides, against its scatter from side to side.</param>
internal readonly record struct HaloEdge(int Ring, double Height, double Clear)
{
    /// <summary>The least step that counts, on the weaker sides, in noises of all colours together. A lower one would hardly be seen.</summary>
    public const double LeastStep = 1;

    // The first ring that counts: nearer the place lies what the star removal filled in. And the first ring an edge is looked for in.
    private const int First = 1, FirstEdge = 7;

    /// <summary>How many rings inside an edge show how high the light stands there.</summary>
    public const int RimRings = 4;

    // What they are compared with: a gap for the edge's own width, and so many rings beyond.
    private const int GapRings = 2, BeyondRings = 4;

    // The step against its scatter from side to side, and what of that is luck; and what may be left beyond, against the rim.
    private const double LeastClear = 2.5, Luck = 0.3, MostBeyond = 0.3;

    // The two sides with the highest steps have no say in the scatter, for a neighbouring star stands there; so much more is the scatter of all twelve where they are alike.
    private const int NoSay = 2;
    private const double AllOverMost = 1.3;

    // The rings where a disc has long ended, counted from its edge, some 12 pixels on; the outermost ones, which show the sky; and how much of a disc may still be there.
    private const int EndedFrom = 5, EndedTo = 8, SkyRings = 3;
    private const double MostStillThere = 0.1;

    /// <summary>The clearest edge about a place of those that look like a disc's, or null where there is none.</summary>
    /// <param name="together">The board's fields, all colours together (<see cref="HaloBoard.Together"/>).</param>
    /// <param name="mostInTheMiddle">How much higher than at the rim the light may stand in the middle.</param>
    public static HaloEdge? Clearest(ReadOnlySpan<double> together, double mostInTheMiddle)
    {
        HaloEdge? clearest = null;
        for (var ring = FirstEdge; ring < HaloBoard.Rings - SkyPlane.Rings + 1; ring++)
        {
            if (At(together, ring, mostInTheMiddle) is { } edge && !(edge.Clear <= clearest?.Clear))
            {
                clearest = edge;
            }
        }

        return clearest;
    }

    /// <summary>
    /// Whether the light is gone some 12 pixels beyond the edge, as a filter's disc is, of which 1 to 5 % was still there in the stacks it was measured in. A nebula that is flat
    /// round its star, and so has an edge, fades: of the one in the Horsehead's field 15 to 28 % was.
    /// </summary>
    public bool Ends(ReadOnlySpan<double> together)
    {
        var sky = HaloBoard.OnAllSides(together, HaloBoard.Rings - SkyRings, HaloBoard.Rings);
        return HaloBoard.OnAllSides(together, Ring + EndedFrom, Ring + EndedTo) - sky < MostStillThere * (HaloBoard.OnAllSides(together, Ring - RimRings, Ring) - sky);
    }

    /// <summary>What a disc with this edge adds to one colour just inside it, on all sides; not a number where that is not to be read.</summary>
    /// <param name="fields">The board's fields of that colour.</param>
    public double InsideOf(ReadOnlySpan<double> fields) => HaloBoard.OnAllSides(fields, Ring - RimRings, Ring);

    // How a disc's edge looks in a ring, or null where the light there does not look like one.
    private static HaloEdge? At(ReadOnlySpan<double> together, int ring, double mostInTheMiddle)
    {
        if (SkyPlane.Through(together, ring + GapRings) is not { } sky)
        {
            return null;
        }

        Span<double> rim = stackalloc double[HaloBoard.Directions], beyond = stackalloc double[HaloBoard.Directions], middle = stackalloc double[HaloBoard.Directions];
        Span<double> step = stackalloc double[HaloBoard.Directions];
        var count = 0;
        for (var d = 0; d < HaloBoard.Directions; d++)
        {
            rim[d] = sky.MeanOver(together, d, ring - RimRings, ring);
            beyond[d] = sky.MeanOver(together, d, ring + GapRings, ring + GapRings + BeyondRings);
            middle[d] = sky.MeanOver(together, d, First, Math.Max(First + 1, ring - RimRings));
            if (double.IsFinite(rim[d] - beyond[d]))
            {
                step[count++] = rim[d] - beyond[d];
            }
        }

        if (count < HaloBoard.Directions - 2)
        {
            return null;
        }

        step = step[..count];
        step.Sort();
        // The weaker sides: the least of all may be a dark cloud or luck, the three after it are not.
        var weak = (step[1] + step[2] + step[3]) / 3;
        var (height, clear) = (HaloBoard.MiddleOf(rim), weak / ((AllOverMost * ScatterOf(step[..^NoSay])) + Luck));
        return weak >= LeastStep && clear >= LeastClear && HaloBoard.MiddleOf(middle) <= mostInTheMiddle * height && HaloBoard.MiddleOf(beyond) <= MostBeyond * height
            ? new HaloEdge(ring, height, clear)
            : null;
    }

    private static double ScatterOf(ReadOnlySpan<double> values)
    {
        var (sum, squares) = (0.0, 0.0);
        foreach (var value in values)
        {
            sum += value;
        }

        foreach (var value in values)
        {
            squares += Math.Pow(value - (sum / values.Length), 2);
        }

        return Math.Sqrt(squares / values.Length);
    }
}

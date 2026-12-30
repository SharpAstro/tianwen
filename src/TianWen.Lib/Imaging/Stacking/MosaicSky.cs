using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using TianWen.Lib.Astrometry;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Where the lights of a mosaic lie on the sky, and so on its canvas (docs/plans/wcs-reprojection.md, "The exact place needs the sky"). One plate solution serves for all that touch each other: the
/// sky is a sphere, and one lens drew them all, so a light's own solution follows from the stars that it has in common with one whose solution is known.
/// </summary>
internal static class MosaicSky
{
    /// <summary>A light whose place on the sky is known.</summary>
    /// <param name="Stars">Its stars.</param>
    /// <param name="Solution">Its plate solution, with what the lens does to the picture (SIP).</param>
    public readonly record struct Known(SortedStarList Stars, WCS Solution);

    /// <summary>A light's own plate solution, by how many stars it was found, and how far the middle one of them lies off, px.</summary>
    public readonly record struct Found(WCS Solution, int Stars, float OffPx);

    // Four numbers place a light, and a few stars that say the same are no proof.
    private const int LeastStars = 8;

    // In the first round a star is looked for where a normal registration has it, which leaves the sky's bend and the lens's out.
    private const float FirstWithin = 3f, Within = 1f;

    /// <summary>
    /// The plate solution of the light of <paramref name="stars"/>, from the stars that it has in common with <paramref name="others"/>, each with where a normal registration puts the light's pixels
    /// on its own. Null where they are too few.
    /// </summary>
    /// <param name="stars">The light's stars.</param>
    /// <param name="others">Lights of the same camera and lens that show a part of its sky.</param>
    /// <param name="showsTheSame">
    /// Whether they show most of what it does. Then the stars also say how the air squeezed one light more than the other, which is a third of a pixel at the edge between 45 degrees up and the
    /// zenith. Of a strip where two panels meet they would say it badly, and it would be carried over the whole width: there the light is only turned and scaled.
    /// </param>
    public static Found? Solve(SortedStarList stars, IReadOnlyList<(Known Light, Matrix3x2 Place)> others, bool showsTheSame)
    {
        if (others.Count == 0)
        {
            return null;
        }
        var lens = others[0].Light.Solution;
        var known = others.Select(static other => (other.Light.Solution, other.Place, X: Column(other.Light.Stars, static star => star.XCentroid), Y: Column(other.Light.Stars, static star => star.YCentroid)))
            .ToArray();
        var pairs = new List<Pair>(stars.Count);
        Found? found = null;
        for (var round = 0; round < 4; round++)
        {
            pairs.Clear();
            foreach (var (solution, place, x, y) in known)
            {
                foreach (var star in stars)
                {
                    var at = new Vector2(star.XCentroid, star.YCentroid);
                    if ((found is { } mine ? OnTheOther(mine.Solution, solution, at) : Vector2.Transform(at, place)) is not { } there)
                    {
                        continue;
                    }
                    var hit = RegistrationRefiner.NearestWithin(x, y, there, found is null ? FirstWithin : Within);
                    // What stays on its photosite while the sky moves is no star (RegistrationRefiner).
                    if (hit < 0 || (Vector2.Distance(at, new Vector2(x[hit], y[hit])) <= RegistrationRefiner.UnmovedTolerancePx && Vector2.Distance(at, there) > 2 * RegistrationRefiner.UnmovedTolerancePx))
                    {
                        continue;
                    }
                    if (solution.PixelToSky(x[hit], y[hit]) is { } sky)
                    {
                        pairs.Add(new Pair(at.X, at.Y, sky.RA, sky.Dec));
                    }
                }
            }
            if (Fit(pairs, lens, showsTheSame) is not { } next)
            {
                return null;
            }
            found = next;
        }
        return found;

        static float[] Column(SortedStarList stars, Func<ImagedStar, float> of) => [.. stars.Select(of)];

        static Vector2? OnTheOther(WCS mine, WCS other, Vector2 at)
            => mine.PixelToSky(at.X, at.Y) is { } sky && other.SkyToPixel(sky.RA, sky.Dec) is { } there ? new Vector2((float)there.X, (float)there.Y) : null;
    }

    /// <summary>
    /// The plate solutions of a mosaic's panels, each its first light's: <paramref name="solved"/> where one is given, for the middle panel or one that stands alone, and else from the panels that it
    /// touches. Null where neither says.
    /// </summary>
    /// <remarks>
    /// Panel after panel outwards, each from those that lie nearer to the middle. A little of what each step is off adds up on the way, and where two ways meet they disagree. So each panel is then
    /// placed on all that it touches, over and over, until all of them agree as well as they can.
    /// </remarks>
    /// <param name="panels">Each panel's first light, and the panels that it touches: which one, and where its pixels lie on that one's.</param>
    /// <param name="solved">The plate solution of a panel, by its number.</param>
    public static ImmutableArray<WCS?> OfPanels(IReadOnlyList<(SortedStarList Stars, ImmutableArray<(int Panel, Matrix3x2 Place)> Touching)> panels, IReadOnlyDictionary<int, WCS> solved)
    {
        var solutions = new WCS?[panels.Count];
        foreach (var (panel, solution) in solved)
        {
            solutions[panel] = solution;
        }
        for (var any = true; any;)
        {
            any = false;
            // Those that border on what is known already, by what was known before this round.
            var next = new List<(int Panel, WCS Solution)>();
            for (var p = 0; p < panels.Count; p++)
            {
                if (solutions[p] is null && Solve(panels[p].Stars, Around(p), showsTheSame: false) is { } found)
                {
                    next.Add((p, found.Solution));
                }
            }
            foreach (var (panel, solution) in next)
            {
                (solutions[panel], any) = (solution, true);
            }
        }
        for (var round = 0; round < Rounds; round++)
        {
            for (var p = 0; p < panels.Count; p++)
            {
                if (!solved.ContainsKey(p) && Solve(panels[p].Stars, Around(p), showsTheSame: false) is { } found)
                {
                    solutions[p] = found.Solution;
                }
            }
        }
        return [.. solutions];

        IReadOnlyList<(Known, Matrix3x2)> Around(int panel)
            => [.. panels[panel].Touching.Where(other => solutions[other.Panel] is not null).Select(other => (new Known(panels[other.Panel].Stars, solutions[other.Panel] ?? default), other.Place))];
    }

    // Eight times round a grid of twenty panels leaves a hundredth of a pixel.
    private const int Rounds = 8;

    /// <summary>A star of the light and where the sky has it, RA in hours and Dec in degrees.</summary>
    private readonly record struct Pair(double X, double Y, double Ra, double Dec);

    // Turns, scales and moves the known light's solution until the stars lie on their places on the sky: least squares in the plane that touches the sky where the lens's middle points. Those that lie
    // off by more than three times what is usual are something else, and are left out.
    private static Found? Fit(List<Pair> pairs, WCS lens, bool withShear)
    {
        var taken = pairs;
        Found? found = null;
        for (var round = 0; round < 4; round++)
        {
            if (taken.Count < LeastStars)
            {
                return null;
            }
            var solution = found?.Solution ?? lens with { CenterRA = taken[taken.Count / 2].Ra, CenterDec = taken[taken.Count / 2].Dec };
            // Where the lens's middle points is known better with each turn, and the plane with it.
            for (var turn = 0; turn < 4; turn++)
            {
                solution = Placed(taken, solution, lens, withShear);
            }
            var off = pairs.ConvertAll(pair => Off(pair, solution));
            var middle = off.Order().ElementAt(off.Count / 2);
            found = new Found(solution, taken.Count, (float)middle);
            var most = Math.Max(3.0 * middle, 0.05);
            taken = [.. pairs.Where((_, i) => off[i] <= most)];
        }
        return found;

        static double Off(Pair pair, WCS solution)
        {
            var (across, down) = solution.PixelToSky(pair.X, pair.Y) is { } sky && Touching(pair.Ra, pair.Dec).SkyToPixel(sky.RA, sky.Dec) is { } off ? off : (double.MaxValue, 0.0);
            return Math.Sqrt((across * across) + (down * down)) * 3600.0 / solution.PixelScaleArcsec;
        }
    }

    /// <summary>The plane that touches the sky at a place, in degrees east and north of it.</summary>
    private static WCS Touching(double ra, double dec) => new(ra, dec) { CD1_1 = 1, CD1_2 = 0, CD2_1 = 0, CD2_2 = 1, CRPix1 = 0, CRPix2 = 0 };

    private static WCS Placed(List<Pair> pairs, WCS about, WCS lens, bool withShear)
    {
        var plane = Touching(about.CenterRA, about.CenterDec);
        // Where the known light's solution would have each star, from the lens's middle, and where it is.
        var (from, to) = (new List<(double X, double Y)>(pairs.Count), new List<(double X, double Y)>(pairs.Count));
        foreach (var pair in pairs)
        {
            if (plane.SkyToPixel(pair.Ra, pair.Dec) is { } at)
            {
                var (dx, dy) = (pair.X - lens.CRPix1, pair.Y - lens.CRPix2);
                if (lens.HasSip)
                {
                    (dx, dy) = (dx + SipPolynomial.Apply(dx, dy, lens.SipA), dy + SipPolynomial.Apply(dx, dy, lens.SipB));
                }
                from.Add(((lens.CD1_1 * dx) + (lens.CD1_2 * dy), (lens.CD2_1 * dx) + (lens.CD2_2 * dy)));
                to.Add(at);
            }
        }
        var (fromX, fromY) = (from.Average(static at => at.X), from.Average(static at => at.Y));
        var (toX, toY) = (to.Average(static at => at.X), to.Average(static at => at.Y));
        double xx = 0, xy = 0, yy = 0, xu = 0, xv = 0, yu = 0, yv = 0;
        for (var i = 0; i < from.Count; i++)
        {
            var (x, y) = (from[i].X - fromX, from[i].Y - fromY);
            var (u, v) = (to[i].X - toX, to[i].Y - toY);
            (xx, xy, yy) = (xx + (x * x), xy + (x * y), yy + (y * y));
            (xu, xv, yu, yv) = (xu + (x * u), xv + (x * v), yu + (y * u), yv + (y * v));
        }
        // u = a x + b y and v = c x + d y.
        double a, b, c, d;
        if (withShear)
        {
            var determinant = (xx * yy) - (xy * xy);
            (a, b, c, d) = (((xu * yy) - (yu * xy)) / determinant, ((yu * xx) - (xu * xy)) / determinant, ((xv * yy) - (yv * xy)) / determinant, ((yv * xx) - (xv * xy)) / determinant);
        }
        else
        {
            var (along, across) = ((xu + yv) / (xx + yy), (xv - yu) / (xx + yy));
            (a, b, c, d) = (along, -across, across, along);
        }
        // Where the lens's middle points: it lies at 0, 0 before.
        var middle = plane.PixelToSky(toX - (a * fromX) - (b * fromY), toY - (c * fromX) - (d * fromY)) ?? (about.CenterRA, about.CenterDec);
        return lens with
        {
            CenterRA = middle.RA, CenterDec = middle.Dec,
            CD1_1 = (a * lens.CD1_1) + (b * lens.CD2_1), CD1_2 = (a * lens.CD1_2) + (b * lens.CD2_2),
            CD2_1 = (c * lens.CD1_1) + (d * lens.CD2_1), CD2_2 = (c * lens.CD1_2) + (d * lens.CD2_2),
        };
    }

    /// <summary>
    /// The canvas that holds all of <paramref name="lights"/>, each <paramref name="width"/> by <paramref name="height"/> pixels: flat about the middle of the one that <paramref name="middle"/> solves,
    /// with that light's scale and turn there, and square pixels.
    /// </summary>
    /// <returns>The canvas's plate solution and its size; null where a light has a part that lies a quarter of the sky or more from that middle.</returns>
    public static (WCS Solution, int Width, int Height)? Canvas(WCS middle, IEnumerable<WCS> lights, int width, int height)
    {
        var (x, y) = ((width - 1) / 2.0, (height - 1) / 2.0);
        if (middle.PixelToSky(x, y) is not { } centre)
        {
            return null;
        }
        // What a step along a row and one down a column are on the sky, in the light's middle.
        var plane = Touching(centre.RA, centre.Dec);
        if (Step(1, 0) is not { } row || Step(0, 1) is not { } column)
        {
            return null;
        }
        var mirrored = (row.X * column.Y) - (row.Y * column.X) < 0 ? -1.0 : 1.0;
        // The turn that lies nearest to both, and the scale that keeps the area.
        var angle = Math.Atan2(row.Y - (mirrored * column.X), row.X + (mirrored * column.Y));
        var scale = Math.Sqrt(Math.Abs((row.X * column.Y) - (row.Y * column.X)));
        var (sin, cos) = Math.SinCos(angle);
        var canvas = new WCS(centre.RA, centre.Dec)
        {
            CD1_1 = scale * cos, CD2_1 = scale * sin, CD1_2 = -mirrored * scale * sin, CD2_2 = mirrored * scale * cos, CRPix1 = 0, CRPix2 = 0,
        };

        var (left, top, right, bottom) = (double.MaxValue, double.MaxValue, double.MinValue, double.MinValue);
        foreach (var light in lights)
        {
            // A straight edge of a light is a bent line on the canvas.
            const int Points = 16;
            for (var i = 0; i <= Points; i++)
            {
                var (along, down) = (((width * i) / (double)Points) - 0.5, ((height * i) / (double)Points) - 0.5);
                foreach (var (edgeX, edgeY) in (ReadOnlySpan<(double, double)>)[(along, -0.5), (along, height - 0.5), (-0.5, down), (width - 0.5, down)])
                {
                    if (light.PixelToSky(edgeX, edgeY) is not { } sky || canvas.SkyToPixel(sky.RA, sky.Dec) is not { } at)
                    {
                        return null;
                    }
                    (left, top, right, bottom) = (Math.Min(left, at.X), Math.Min(top, at.Y), Math.Max(right, at.X), Math.Max(bottom, at.Y));
                }
            }
        }
        // Whole pixels, so that a panel's own window on the canvas has the same ones.
        var (firstX, firstY) = (Math.Floor(left), Math.Floor(top));
        return (canvas.TranslatedBy(firstX, firstY), (int)(Math.Ceiling(right) - firstX) + 1, (int)(Math.Ceiling(bottom) - firstY) + 1);

        (double X, double Y)? Step(int across, int down)
            => middle.PixelToSky(x + across, y + down) is { } next && plane.SkyToPixel(next.RA, next.Dec) is { } there && middle.PixelToSky(x - across, y - down) is { } before
                && plane.SkyToPixel(before.RA, before.Dec) is { } behind ? ((there.X - behind.X) / 2, (there.Y - behind.Y) / 2) : null;
    }

    /// <summary>Where a light of <paramref name="width"/> by <paramref name="height"/> pixels lies on <paramref name="canvas"/>, patch by patch; null where a part of it has no place there.</summary>
    public static LightPatches? On(WCS canvas, WCS light, int width, int height)
        => LightPatches.Bent(width, height, (x, y) => light.PixelToSky(x, y) is { } sky ? canvas.SkyToPixel(sky.RA, sky.Dec) : null);
}

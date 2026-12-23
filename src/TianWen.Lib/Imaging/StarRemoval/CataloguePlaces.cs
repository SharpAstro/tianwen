using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Astrometry;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// Puts the star catalogue's stars where a photo shows them. A plate solution without distortion terms is right in the photo's middle
/// and off towards its corners by what the lens bends the sky there: 6 pixels on the Large Magellanic Cloud photo of 2021-12-11, where a
/// star is looked for within 3. So the catalogue had none for seven in eight of the real stars in that corner, and those that are not
/// quite round stayed in the plate.
/// </summary>
/// <remarks>
/// The photo's bright sources and the catalogue's bright stars are paired by place, a cubic in both directions is fitted to how far apart
/// the pairs lie (a lens bends by the cube of the distance from its axis), and the pairs are looked for again round where it puts them,
/// nearer each time. The stars are moved only where that gives more of the bright sources a star of their own brightness close by, so a
/// solution that is right, or one that is wrong altogether, is left as it is. Of their own brightness, for in a crowded field a faint one is
/// close to any place: counted with those, the 24 mm photo of the Carina Nebula of 2025-01-14 (2.9 million stars) had nothing to gain, and
/// two of its brightest corner stars, 3.4 and 3.9 px off, stayed in the plate.
/// </remarks>
internal static class CataloguePlaces
{
    // Only the brightest of either side are paired, one source to this many square pixels: then a star further off than FirstReachPx
    // is met by chance for one in twenty.
    private const double AreaPerSource = 6000.0;
    private const float LeastSignificance = 30f;
    private const double CatalogueOverSources = 1.5;

    // How far from its place a star is looked for, round by round.
    private const double FirstReachPx = 10.0, SecondReachPx = 6.0, LastReachPx = 3.0;
    private const int LastRounds = 3;

    // The fit is of the third order where it has so many pairs for each of its coefficients, else of a lower one.
    private const int PairsPerTerm = 8, MostOrder = 3;

    // A pair this many scatters off the fit, and this many pixels, is two different stars.
    private const double OutlierScatters = 3.0, OutlierFloorPx = 0.5;
    private const int ClipRounds = 3;

    /// <summary>
    /// <paramref name="stars"/>, each at the place the photo has it; the same list where the photo gives no reason to move them.
    /// </summary>
    /// <param name="stars">The catalogue's stars, where the plate solution puts them.</param>
    /// <param name="found">The point sources of the photo.</param>
    /// <param name="matchPx">How far from its star's place a source may lie to be that star.</param>
    /// <param name="logger">Told how far the stars were moved.</param>
    public static IReadOnlyList<FrameStar> OnThePhoto(IReadOnlyList<FrameStar> stars, PointSource[] found, double matchPx, ILogger? logger = null)
    {
        if (stars.Count == 0 || found.Length == 0)
        {
            return stars;
        }
        var (left, right, top, bottom) = (found.Min(static s => s.X), found.Max(static s => s.X), found.Min(static s => s.Y), found.Max(static s => s.Y));
        var most = (int)((right - left) * (double)(bottom - top) / AreaPerSource);
        PointSource[] bright = [.. found.Where(static s => s.Significance >= LeastSignificance).OrderByDescending(static s => s.Significance).Take(most)];
        FrameStar[] catalogued = [.. stars.Where(static s => float.IsFinite(s.Magnitude)).OrderBy(static s => s.Magnitude).Take((int)(CatalogueOverSources * bright.Length))];
        var sources = new CatalogueWitness.CellList(bright.Length, k => (bright[k].X, bright[k].Y));

        var field = new Field((left + right) / 2.0, (top + bottom) / 2.0, Math.Max(1.0, Math.Max(right - left, bottom - top) / 2.0));
        for (var round = 0; round < 2 + LastRounds; round++)
        {
            var pairs = Pairs(catalogued, bright, sources, field, round switch { 0 => FirstReachPx, 1 => SecondReachPx, _ => Math.Max(LastReachPx, matchPx) });
            if (!field.Fit(pairs))
            {
                return stars;
            }
        }

        // Within half of what a star is looked for in: a star at the end of that is found, but brings its source next to no light.
        var close = matchPx / 2.0;
        var asSolved = Matched(catalogued, bright, sources, null, close);
        var asMoved = Matched(catalogued, bright, sources, field, close);
        if (asMoved <= asSolved)
        {
            return stars;
        }
        var furthest = 0.0;
        var moved = new FrameStar[stars.Count];
        for (var k = 0; k < moved.Length; k++)
        {
            var (dx, dy) = field.At(stars[k].X, stars[k].Y);
            furthest = Math.Max(furthest, Math.Sqrt(dx * dx + dy * dy));
            moved[k] = stars[k] with { X = (float)(stars[k].X + dx), Y = (float)(stars[k].Y + dy) };
        }
        logger?.LogInformation("CataloguePlaces: the catalogue's stars are moved by up to {Furthest:F1} px: {Moved} of the photo's {Count} brightest sources have one within {Match:F1} px, {Solved} had where the plate solution puts them.",
            furthest, asMoved, bright.Length, close, asSolved);
        return moved;
    }

    // Each source with the catalogued star nearest to it, where the star's present place has the source as its own nearest.
    private static List<(double X, double Y, double OffX, double OffY)> Pairs(FrameStar[] stars, PointSource[] bright, CatalogueWitness.CellList sources, Field field, double reach)
    {
        var nearest = new Dictionary<int, (double Far, int Star)>();
        for (var k = 0; k < stars.Length; k++)
        {
            var (dx, dy) = field.At(stars[k].X, stars[k].Y);
            if (Nearest(stars[k].X + dx, stars[k].Y + dy, bright, sources, reach) is ( >= 0 and var i, var far) && (!nearest.TryGetValue(i, out var other) || far < other.Far))
            {
                nearest[i] = (far, k);
            }
        }
        return [.. nearest.Select(p => stars[p.Value.Star] is var star ? ((double)star.X, (double)star.Y, bright[p.Key].X - (double)star.X, bright[p.Key].Y - (double)star.Y) : default)];
    }

    // How many of the bright sources have a star within reach of them.
    private static int Matched(IReadOnlyList<FrameStar> stars, PointSource[] bright, CatalogueWitness.CellList sources, Field? field, double reach)
    {
        var matched = new HashSet<int>();
        foreach (var star in stars)
        {
            var (dx, dy) = field?.At(star.X, star.Y) ?? (0.0, 0.0);
            if (Nearest(star.X + dx, star.Y + dy, bright, sources, reach) is ( >= 0 and var i, _))
            {
                matched.Add(i);
            }
        }
        return matched.Count;
    }

    private static (int Index, double Far) Nearest(double x, double y, PointSource[] bright, CatalogueWitness.CellList sources, double reach)
    {
        var (best, least) = (-1, double.PositiveInfinity);
        foreach (var i in sources.Within(x, y, reach))
        {
            var (dx, dy) = (bright[i].X - x, bright[i].Y - y);
            if (dx * dx + dy * dy < least)
            {
                (best, least) = (i, dx * dx + dy * dy);
            }
        }
        return (best, least);
    }

    /// <summary>How far the photo has a star from where the plate solution puts it, by place: a polynomial for each direction.</summary>
    private sealed class Field(double centreX, double centreY, double scale)
    {
        private double[] _x = [], _y = [];
        // Where the pairs lie: past them the polynomial would run away.
        private double _left, _right, _top, _bottom;

        public (double X, double Y) At(double x, double y)
        {
            if (_x.Length == 0)
            {
                return (0.0, 0.0);
            }
            Span<double> terms = stackalloc double[Terms(MostOrder)];
            Fill(terms, Math.Clamp(x, _left, _right), Math.Clamp(y, _top, _bottom));
            var (dx, dy) = (0.0, 0.0);
            for (var t = 0; t < _x.Length; t++)
            {
                dx += _x[t] * terms[t];
                dy += _y[t] * terms[t];
            }
            return (dx, dy);
        }

        // Fits the pairs, without those that are two different stars; false where they are too few.
        public bool Fit(List<(double X, double Y, double OffX, double OffY)> pairs)
        {
            Span<double> terms = stackalloc double[Terms(MostOrder)];
            for (var round = 0; round <= ClipRounds; round++)
            {
                var order = MostOrder;
                while (order > 0 && pairs.Count < PairsPerTerm * Terms(order))
                {
                    order--;
                }
                if (order == 0)
                {
                    return false;
                }
                var design = new double[pairs.Count, Terms(order)];
                var (offX, offY) = (new double[pairs.Count], new double[pairs.Count]);
                for (var p = 0; p < pairs.Count; p++)
                {
                    Fill(terms, pairs[p].X, pairs[p].Y);
                    for (var t = 0; t < design.GetLength(1); t++)
                    {
                        design[p, t] = terms[t];
                    }
                    (offX[p], offY[p]) = (pairs[p].OffX, pairs[p].OffY);
                }
                if (PolynomialLeastSquares.Solve(design, offX) is not { } x || PolynomialLeastSquares.Solve(design, offY) is not { } y)
                {
                    return false;
                }
                (_x, _y) = (x, y);
                (_left, _right, _top, _bottom) = (pairs.Min(static p => p.X), pairs.Max(static p => p.X), pairs.Min(static p => p.Y), pairs.Max(static p => p.Y));
                double[] rest = [.. pairs.Select(p => At(p.X, p.Y) is var at ? Math.Sqrt((p.OffX - at.X) * (p.OffX - at.X) + (p.OffY - at.Y) * (p.OffY - at.Y)) : 0.0)];
                double[] sorted = [.. rest.Order()];
                var limit = Math.Max(OutlierFloorPx, OutlierScatters * sorted[sorted.Length / 2]);
                List<(double X, double Y, double OffX, double OffY)> kept = [.. pairs.Where((_, p) => rest[p] <= limit)];
                if (kept.Count == pairs.Count)
                {
                    break;
                }
                pairs = kept;
            }
            return true;
        }

        private static int Terms(int order) => (order + 1) * (order + 2) / 2;

        // 1, u, v, u2, uv, v2, u3, u2v, uv2, v3: a lower order's terms come first.
        private void Fill(Span<double> terms, double x, double y)
        {
            var (u, v) = ((x - centreX) / scale, (y - centreY) / scale);
            var t = 0;
            for (var order = 0; order <= MostOrder; order++)
            {
                for (var q = 0; q <= order; q++)
                {
                    terms[t++] = Math.Pow(u, order - q) * Math.Pow(v, q);
                }
            }
        }
    }
}

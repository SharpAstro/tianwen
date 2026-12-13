using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// #2739: the V a real star of a given clipped top size has on one session. A drawn giant is listed in its draw's catalogue at
/// <see cref="Relation.VAt"/> of its top, from <c>V = a + b log10(top)</c> fitted per session over the master's own catalogued
/// saturated stars, never from its unclipped virtual flux (a giant's light, integrated out to infinity, gives a median V of -1.3
/// where real stars with a top that size are V 1 to 5: the flat top is where a star clips, and a real star's is far smaller than
/// its unclipped light would suggest).
/// </summary>
/// <remarks>
/// <para><b>One top measure</b> (<see cref="TopRadiusPx"/>): the radius, <c>sqrt(area / pi)</c>, of the connected set of pixels
/// round a star's brightest pixel that stand within <see cref="PlateauFraction"/> of its core above the sky, in the channel whose
/// core is highest. It reads a real star's top off a master and a drawn giant's off its rendered tile, so the two are one
/// definition; it is <see cref="InjectionMeasure.SaturatedShape"/>'s plateau without that measure's 30 px cap, which a 24 px
/// giant (a plateau of 1800 px) would bite.</para>
/// <para><b>The fit</b> (<see cref="Fit"/>): the plate catalogue's saturated, subtracted stars matched
/// (<see cref="Match"/>) to the master scene's Tycho-2 stars within <see cref="MatchRadiusPx"/> (the brighter V where two lie
/// near), then a Theil-Sen line of V against log10 of the top, the median of the pairwise slopes, which one mismatched star or a
/// blended top does not move. Its star count and scatter (1.4826 times the median absolute deviation of the residuals) are
/// logged per session.</para>
/// <para><b>The fallback</b> (<see cref="Fallback"/>), where fewer than <see cref="MinStars"/> stars matched, their tops span
/// less than <see cref="MinLogSpan"/> in log10, or the slope is not negative: the physical slope <c>-5 beta</c> (a Moffat's top
/// radius grows as its light to the power 1 / (2 beta), so V falls by 5 beta a decade of top) from the session's own Moffat
/// beta, with the intercept the median over the few matched stars, or with none the pooled <see cref="DefaultVAt12Px"/>. The
/// fallback is logged as such per session; it is never the virtual flux and never a dropped listing, since an unlisted big top is
/// what a burnt core looks like, the very confusion this fixes.</para>
/// <para><b>On real masters</b> (read through short exports of the Running Chicken 2026-02-20, an Antares lens session and a
/// refractor session; the constants below come from those): see <see cref="DefaultVAt12Px"/>.</para>
/// </remarks>
public static class ClippedTopMagnitude
{
    /// <summary>A star's window: its top is read inside this radius (a 24 px giant's wing is well inside), and its sky from
    /// <see cref="SkyOuterPx"/> out.</summary>
    public const int WindowPx = 48, SkyOuterPx = 60;

    /// <summary>A pixel is on a star's top when it stands within this share of the core's height above the sky.</summary>
    public const double PlateauFraction = 0.02;

    /// <summary>A star within this many pixels of a catalogued one is that star.</summary>
    public const double MatchRadiusPx = 6.0;

    /// <summary>The fewest matched stars a session's own line is fitted on, and the least spread of log10 top they must have.</summary>
    public const int MinStars = 8;

    /// <summary>The least log10 spread of the matched tops (a factor of 1.4) the slope is read over.</summary>
    public const double MinLogSpan = 0.15;

    /// <summary>The smallest top a star enters the fit with: under it the plateau is a pixel or two and its radius is the pixel
    /// grid's.</summary>
    public const double MinTopPx = 1.5;

    /// <summary>The Moffat beta the physical slope is taken at where the session has none, and its allowed range.</summary>
    public const double DefaultBeta = 2.5, MinBeta = 1.5, MaxBeta = 4.0;

    /// <summary>The pooled V of a 12 px top, the fallback's intercept for a session with no matched star at all. Read as the median
    /// of the sessions' fits at 12 px: see the doc comment of <see cref="Fit"/>'s result in the leg's report.</summary>
    public const double DefaultVAt12Px = 2.5;

    /// <summary>At most this many stars enter the line fit (Theil-Sen is quadratic); the brightest are kept.</summary>
    public const int MaxFitStars = 400;

    /// <summary>One session's relation: <c>V = A + B log10(top)</c>.</summary>
    /// <param name="A">The intercept: V of a 1 px top.</param>
    /// <param name="B">The slope, negative: a bigger top is a brighter star.</param>
    /// <param name="Stars">The stars it was read on (matched, or the few the fallback's intercept came from).</param>
    /// <param name="Scatter">1.4826 times the median absolute deviation of the stars' V about the line; NaN with no star.</param>
    /// <param name="FromFallback">Whether this is <see cref="Fallback"/>'s line and not the session's own fit.</param>
    /// <param name="Why">Why the fallback was taken; empty for a fit.</param>
    public sealed record Relation(double A, double B, int Stars, double Scatter, bool FromFallback, string Why)
    {
        /// <summary>The V a real star with a clipped top of <paramref name="topPx"/> has on this session.</summary>
        public double VAt(double topPx) => A + (B * Math.Log10(Math.Max(topPx, 0.5)));

        /// <summary>One log line's worth: the line, its stars and scatter, and the V at 8, 12, 17 and 24 px.</summary>
        public string Describe()
            => string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{(FromFallback ? "fallback (" + Why + ")" : "fit")}: V = {A:F2} {(B < 0 ? "-" : "+")} {Math.Abs(B):F2} log10(top), {Stars} stars, scatter {Scatter:F2} mag; V {VAt(8):F1} at 8 px, {VAt(12):F1} at 12, {VAt(17):F1} at 17, {VAt(24):F1} at 24");
    }

    /// <summary>One matched star: the top read off the master and the catalogue's V.</summary>
    public readonly record struct Pair(double X, double Y, double TopPx, double V);

    /// <summary>
    /// The clipped top of the star at (<paramref name="cx"/>, <paramref name="cy"/>) on <paramref name="planes"/> (one
    /// row-major plane per channel): see the type's remarks. Null within <see cref="WindowPx"/> of the edge, with too little sky
    /// to read (fewer than 200 pixels in the sky ring), or where the core does not stand over its sky.
    /// </summary>
    public static double? TopRadiusPx(IReadOnlyList<float[]> planes, int width, int height, double cx, double cy)
    {
        var x0 = (int)Math.Round(cx);
        var y0 = (int)Math.Round(cy);
        if (x0 < WindowPx || y0 < WindowPx || x0 >= width - WindowPx || y0 >= height - WindowPx)
        {
            return null;
        }
        // The channel whose core is highest above its sky.
        double bestSpan = 0.0, bestSky = 0.0, bestMax = double.NegativeInfinity;
        float[]? plane = null;
        foreach (var candidate in planes)
        {
            var max = double.NegativeInfinity;
            for (var y = y0 - 4; y <= y0 + 4; y++)
            {
                for (var x = x0 - 4; x <= x0 + 4; x++)
                {
                    var v = candidate[(y * width) + x];
                    if (float.IsFinite(v) && v > max && ((x - cx) * (x - cx)) + ((y - cy) * (y - cy)) < 16.0)
                    {
                        max = v;
                    }
                }
            }
            if (!double.IsFinite(max))
            {
                continue;
            }
            var sky = SkyLevel(candidate, width, height, x0, y0);
            if (sky is null)
            {
                continue;
            }
            if (max - sky.Value > bestSpan)
            {
                (bestSpan, bestSky, bestMax, plane) = (max - sky.Value, sky.Value, max, candidate);
            }
        }
        if (plane is null || !(bestSpan > 0.0))
        {
            return null;
        }
        var floor = (float)(bestMax - (PlateauFraction * bestSpan));
        // The connected set of pixels at the top, grown from the brightest pixel near the centre.
        var side = (2 * WindowPx) + 1;
        var seen = new bool[side * side];
        var queue = new Stack<(int X, int Y)>();
        var (sx, sy) = (x0, y0);
        var seedValue = double.NegativeInfinity;
        for (var y = y0 - 4; y <= y0 + 4; y++)
        {
            for (var x = x0 - 4; x <= x0 + 4; x++)
            {
                var v = plane[(y * width) + x];
                if (float.IsFinite(v) && v > seedValue)
                {
                    (seedValue, sx, sy) = (v, x, y);
                }
            }
        }
        queue.Push((sx, sy));
        seen[((sy - y0 + WindowPx) * side) + (sx - x0 + WindowPx)] = true;
        var area = 0;
        while (queue.Count > 0)
        {
            var (px, py) = queue.Pop();
            area++;
            for (var k = 0; k < 4; k++)
            {
                var nx = px + (k == 0 ? 1 : k == 1 ? -1 : 0);
                var ny = py + (k == 2 ? 1 : k == 3 ? -1 : 0);
                if (nx < x0 - WindowPx || nx > x0 + WindowPx || ny < y0 - WindowPx || ny > y0 + WindowPx)
                {
                    continue;
                }
                var index = ((ny - y0 + WindowPx) * side) + (nx - x0 + WindowPx);
                if (seen[index])
                {
                    continue;
                }
                seen[index] = true;
                var v = plane[(ny * width) + nx];
                if (float.IsFinite(v) && v >= floor)
                {
                    queue.Push((nx, ny));
                }
            }
        }
        return Math.Sqrt(area / Math.PI);
    }

    // The median of the plane in the ring from SkyOuterPx - 12 to SkyOuterPx round (x0, y0); the ring may run off the frame
    // where the star is near it, and is read where it lands.
    private static double? SkyLevel(float[] plane, int width, int height, int x0, int y0)
    {
        var values = new List<float>();
        const int Inner = SkyOuterPx - 12;
        for (var y = Math.Max(0, y0 - SkyOuterPx); y <= Math.Min(height - 1, y0 + SkyOuterPx); y++)
        {
            for (var x = Math.Max(0, x0 - SkyOuterPx); x <= Math.Min(width - 1, x0 + SkyOuterPx); x++)
            {
                var d2 = ((x - x0) * (x - x0)) + ((y - y0) * (y - y0));
                if (d2 >= Inner * Inner && d2 <= SkyOuterPx * SkyOuterPx && float.IsFinite(plane[(y * width) + x]))
                {
                    values.Add(plane[(y * width) + x]);
                }
            }
        }
        if (values.Count < 200)
        {
            return null;
        }
        var array = values.ToArray();
        return StatisticsHelper.NthSmallest(array, array.Length / 2);
    }

    /// <summary>
    /// The plate catalogue's saturated, subtracted stars (<paramref name="plateStars"/>) matched to the master scene's stars
    /// (<paramref name="scene"/>) within <see cref="MatchRadiusPx"/>, the brighter V where two lie near, each with its top read
    /// off <paramref name="planes"/>. A saturated star with no scene star near it, or with no readable top, is left out.
    /// </summary>
    public static ImmutableArray<Pair> Match(IReadOnlyList<float[]> planes, int width, int height, ImmutableArray<FittedStar> plateStars,
        ImmutableArray<FrameStar> scene)
    {
        var pairs = ImmutableArray.CreateBuilder<Pair>();
        if (plateStars.IsDefaultOrEmpty || scene.IsDefaultOrEmpty)
        {
            return pairs.ToImmutable();
        }
        foreach (var star in plateStars)
        {
            if (star.Outcome != StarFitOutcome.Subtracted || !star.Saturated || !float.IsFinite(star.X) || !float.IsFinite(star.Y))
            {
                continue;
            }
            var v = double.PositiveInfinity;
            foreach (var entry in scene)
            {
                var dx = entry.X - star.X;
                var dy = entry.Y - star.Y;
                if ((dx * dx) + (dy * dy) <= MatchRadiusPx * MatchRadiusPx && entry.Magnitude < v)
                {
                    v = entry.Magnitude;
                }
            }
            if (!double.IsFinite(v) || TopRadiusPx(planes, width, height, star.X, star.Y) is not { } top || top < MinTopPx)
            {
                continue;
            }
            pairs.Add(new Pair(star.X, star.Y, top, v));
        }
        return pairs.ToImmutable();
    }

    /// <summary>
    /// A session's relation from its matched <paramref name="pairs"/>: its own Theil-Sen line where there are at least
    /// <see cref="MinStars"/> of them spanning <see cref="MinLogSpan"/> and the slope is negative, else
    /// <see cref="Fallback"/> with <paramref name="beta"/>.
    /// </summary>
    public static Relation Fit(ImmutableArray<Pair> pairs, double beta = DefaultBeta)
    {
        if (pairs.IsDefaultOrEmpty)
        {
            return Fallback(pairs, beta, "no saturated star matched a catalogued one");
        }
        Pair[] use = pairs.Length > MaxFitStars ? [.. pairs.OrderBy(static p => p.V).Take(MaxFitStars)] : [.. pairs];
        var x = use.Select(static p => Math.Log10(p.TopPx)).ToArray();
        var v = use.Select(static p => p.V).ToArray();
        var span = x.Max() - x.Min();
        if (use.Length < MinStars)
        {
            return Fallback(pairs, beta, $"{use.Length} matched stars, under the {MinStars} a line is fitted on");
        }
        if (span < MinLogSpan)
        {
            return Fallback(pairs, beta, $"their tops span only {span:F2} in log10, under {MinLogSpan:F2}");
        }
        var slopes = new List<double>(use.Length * (use.Length - 1) / 2);
        for (var i = 0; i < use.Length; i++)
        {
            for (var j = i + 1; j < use.Length; j++)
            {
                var dx = x[j] - x[i];
                if (Math.Abs(dx) > 1e-9)
                {
                    slopes.Add((v[j] - v[i]) / dx);
                }
            }
        }
        var slopeArray = slopes.ToArray();
        var b = slopeArray.Length > 0 ? Median(slopeArray) : double.NaN;
        if (!(b < 0.0))
        {
            return Fallback(pairs, beta, $"the fitted slope {b:F2} is not negative");
        }
        var a = Median([.. v.Select((value, k) => value - (b * x[k]))]);
        return new Relation(a, b, use.Length, ScatterAbout(x, v, a, b), false, "");
    }

    /// <summary>
    /// The fallback relation: slope <c>-5 beta</c> (<paramref name="beta"/> clamped to [<see cref="MinBeta"/>,
    /// <see cref="MaxBeta"/>]), intercept the median of <c>V + 5 beta log10(top)</c> over <paramref name="pairs"/>, or with none
    /// the line through <see cref="DefaultVAt12Px"/> at 12 px. <paramref name="why"/> is logged with it.
    /// </summary>
    public static Relation Fallback(ImmutableArray<Pair> pairs, double beta, string why)
    {
        var b = -5.0 * Math.Clamp(double.IsFinite(beta) ? beta : DefaultBeta, MinBeta, MaxBeta);
        if (pairs.IsDefaultOrEmpty)
        {
            return new Relation(DefaultVAt12Px - (b * Math.Log10(12.0)), b, 0, double.NaN, true, why);
        }
        var a = Median([.. pairs.Select(p => p.V - (b * Math.Log10(p.TopPx)))]);
        return new Relation(a, b, pairs.Length, ScatterAbout([.. pairs.Select(static p => Math.Log10(p.TopPx))], [.. pairs.Select(static p => p.V)], a, b), true, why);
    }

    private static double ScatterAbout(double[] x, double[] v, double a, double b)
    {
        var residuals = new double[v.Length];
        for (var i = 0; i < v.Length; i++)
        {
            residuals[i] = v[i] - (a + (b * x[i]));
        }
        var median = Median(residuals);
        return 1.4826 * Median([.. residuals.Select(r => Math.Abs(r - median))]);
    }

    private static double Median(double[] values)
    {
        var sorted = values.ToArray();
        Array.Sort(sorted);
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : 0.5 * (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]);
    }
}

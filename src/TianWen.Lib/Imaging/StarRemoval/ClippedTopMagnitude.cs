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
/// less than <see cref="MinLogSpan"/> in log10, or the slope is not negative: the pooled slope <see cref="PooledSlope"/>, with the
/// intercept the median over the few matched stars (or with none the pooled <see cref="DefaultVAt12Px"/>). It is logged as such per
/// session; it is never the virtual flux and never a dropped listing, since an unlisted big top is what a burnt core looks like,
/// the very confusion this fixes. A session has few such stars because a master's saturated stars mostly have plateaus of 1 to 4
/// px (a top under <see cref="MinTopPx"/>) and only a handful reach 2 px or more.</para>
/// <para><b>Read on real masters</b> (short exports, 4 cells of 1 draw, of the Running Chicken 2026-02-20, the Ophiuchus
/// 2024-05-28 lens session that holds Antares and the Horsehead 2025-10-28 SV605CC session): 4 to 6 stars matched a session (of
/// 159 to 993 saturated), with tops from 1.6 to 10.7 px, so each took the fallback. Pooled over the three, V falls by about 6 a
/// decade of top (2 px: V 5 to 7; 7 px: V 1 to 4; 10 px: V 2 to 3), which is <see cref="PooledSlope"/>; the intercept differs by
/// session with its depth (V of a 12 px top: Oph 0.5, Chicken 2.4, Horsehead 2.2). Antares (V 1.0) read a 7.1 px top and lambda
/// Cen (V 3.1) a 9.3 px one on this measure, both on their session's line (the intercept is read from them); a stack's soft edge
/// gives a smaller top than a single frame's, and the drawn giants are read back the same way. The exact per-session lines and the
/// V at 8, 12, 17 and 24 px are in the export's log.</para>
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

    /// <summary>The fallback's slope, V per decade of top: the three real masters' matched stars pooled (see the remarks). A Moffat's
    /// physical -5 beta (about -12) is twice as steep, since a stack's top is not a single frame's.</summary>
    public const double PooledSlope = -6.0;

    /// <summary>A scene star fainter than this is not matched to a saturated one: a star with a top of 1.5 px or more is brighter,
    /// and a fainter entry beside it is a neighbour.</summary>
    public const double MaxMatchV = 9.0;

    /// <summary>The pooled V of a 12 px top, the fallback's intercept for a session with no matched star at all: the real
    /// sessions' lines give 0.5 to 2.4 there.</summary>
    public const double DefaultVAt12Px = 2.0;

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

    /// <summary>
    /// The largest clipped top among a session's catalogued saturated stars (the first-pass rows the builder subtracted as stars and
    /// flagged saturated, as <see cref="Match"/> takes them), each read as <see cref="TopRadiusPx"/> reads one; null where none has
    /// a top. What a giant drawn on that session may reach (<see cref="GiantStarDraw.WithinSession"/>). A Knot row is left out: a
    /// burnt nebula core is wider than the field's stars and reads its whole plateau as a top (up to the 48 px window), which would
    /// raise the giants above the default range, the opposite of what the option is for. On the board set's six sessions every
    /// largest top is a Subtracted star's (Antares, lambda Cen and four of 1.6 to 3.9 px), so the rule changes none of them.
    /// </summary>
    public static double? LargestTopPx(IReadOnlyList<float[]> planes, int width, int height, ImmutableArray<FittedStar> stars)
    {
        double? largest = null;
        foreach (var star in stars)
        {
            if (star.Outcome == StarFitOutcome.Subtracted && star.Saturated && !star.SecondPass && TopRadiusPx(planes, width, height, star.X, star.Y) is { } top && (largest is null || top > largest))
            {
                largest = top;
            }
        }
        return largest;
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
        // Each channel's top is the plateau round its own brightest pixel, within PlateauFraction of its own core above its own sky;
        // the star's is the widest of them, the channel that clips furthest out (a blue core with a higher clip than green's reaches
        // it sooner, and green's top is the star's).
        var best = 0;
        foreach (var candidate in planes)
        {
            best = Math.Max(best, PlateauArea(candidate, width, height, cx, cy, x0, y0));
        }
        return best > 0 ? Math.Sqrt(best / Math.PI) : null;
    }

    // The area, in pixels, of the connected set round the brightest pixel near (cx, cy) that stands within PlateauFraction of the
    // core above the sky; 0 where there is no sky to read or the core does not stand over it.
    private static int PlateauArea(float[] plane, int width, int height, double cx, double cy, int x0, int y0)
    {
        var max = double.NegativeInfinity;
        var (sx, sy) = (x0, y0);
        for (var y = y0 - 4; y <= y0 + 4; y++)
        {
            for (var x = x0 - 4; x <= x0 + 4; x++)
            {
                var v = plane[(y * width) + x];
                if (float.IsFinite(v) && v > max && ((x - cx) * (x - cx)) + ((y - cy) * (y - cy)) < 16.0)
                {
                    (max, sx, sy) = (v, x, y);
                }
            }
        }
        if (!double.IsFinite(max) || SkyLevel(plane, width, height, x0, y0) is not { } sky || !(max - sky > 0.0))
        {
            return 0;
        }
        var floor = (float)(max - (PlateauFraction * (max - sky)));
        var side = (2 * WindowPx) + 1;
        var seen = new bool[side * side];
        var queue = new Stack<(int X, int Y)>();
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
        return area;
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
                if ((dx * dx) + (dy * dy) <= MatchRadiusPx * MatchRadiusPx && entry.Magnitude < v && entry.Magnitude <= MaxMatchV)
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
    /// <see cref="Fallback"/>.
    /// </summary>
    public static Relation Fit(ImmutableArray<Pair> pairs)
    {
        if (pairs.IsDefaultOrEmpty)
        {
            return Fallback(pairs, "no saturated star matched a catalogued one");
        }
        Pair[] use = pairs.Length > MaxFitStars ? [.. pairs.OrderBy(static p => p.V).Take(MaxFitStars)] : [.. pairs];
        var x = use.Select(static p => Math.Log10(p.TopPx)).ToArray();
        var v = use.Select(static p => p.V).ToArray();
        var span = x.Max() - x.Min();
        if (use.Length < MinStars)
        {
            return Fallback(pairs, $"{use.Length} matched stars, under the {MinStars} a line is fitted on");
        }
        if (span < MinLogSpan)
        {
            return Fallback(pairs, $"their tops span only {span:F2} in log10, under {MinLogSpan:F2}");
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
            return Fallback(pairs, $"the fitted slope {b:F2} is not negative");
        }
        var a = Median([.. v.Select((value, k) => value - (b * x[k]))]);
        return new Relation(a, b, use.Length, ScatterAbout(x, v, a, b), false, "");
    }

    /// <summary>
    /// The fallback relation: slope <see cref="PooledSlope"/>, intercept the median of <c>V - slope log10(top)</c> over
    /// <paramref name="pairs"/>, or with none the line through <see cref="DefaultVAt12Px"/> at 12 px. <paramref name="why"/> is
    /// logged with it.
    /// </summary>
    public static Relation Fallback(ImmutableArray<Pair> pairs, string why)
    {
        const double b = PooledSlope;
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
        var mid = values.Length / 2;
        var upper = StatisticsHelper.NthSmallest(values.ToArray(), mid);
        return values.Length % 2 == 1 ? upper : 0.5 * (StatisticsHelper.NthSmallest(values.ToArray(), mid - 1) + upper);
    }
}

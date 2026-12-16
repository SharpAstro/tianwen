using System;
using System.Collections.Generic;
using System.Linq;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>What <see cref="StarSpikeDraw.Measure"/> read off a master's own bright stars: the spikes' angle (the first line's, in
/// [0, pi/2)), how well the stars agree on it (the mean of their unit phasors at four times the angle, 1 when every star points
/// the same way), how many stars showed spikes, and the median of their significance.</summary>
public sealed record SpikeAngleReading(double AngleRad, double Coherence, int Stars, double MedianSignificance)
{
    /// <summary>The fold the reading was made at: the number of rays (4 for a four-vane spider, 18 for a nine-blade iris), so the
    /// angle is in [0, 2 pi / Fold).</summary>
    public int Fold { get; init; } = StarSpikeDraw.DefaultFold;

    /// <summary>Enough stars (<see cref="StarSpikeDraw.MinStars"/>) agreeing well enough (<see cref="StarSpikeDraw.MinCoherence"/>)
    /// for the session to have spikes.</summary>
    public bool ShowsSpikes => Stars >= StarSpikeDraw.MinStars && Coherence >= StarSpikeDraw.MinCoherence;
}

/// <summary>
/// R14 (docs/plans/star-remover-training.md, "R14: bright stars as they look"): a session's diffraction spikes, drawn on its
/// giants (<see cref="GiantStarDraw"/>) and its drawn saturated stars at the angle its own bright stars show
/// (<see cref="Measure"/>), so the model sees a star's spikes and the truth without them. The investigators found no training
/// row with a spike removed: no drawn star had any, and the few real ones the targets show are kept (2026-12-09). A spike's
/// light three top radii out is <see cref="MinAt3Top"/> to <see cref="MaxAt3Top"/> of the clip, for a top to about 39 px under a
/// 128 px taper (a wider one's is the share times the taper over <see cref="MinTaperToSolve"/>) (on Running Chicken 2026-02-20,
/// a training session, lambda Cen's spikes stand 26 to 45 noise to 80 px and 12 at 80 to 150 px over a master of 7,238 noise
/// at 0 to 8 px: 0.004 to 0.006 of it near three top radii), falling as u^-gamma with gamma <see cref="MinGamma"/> to
/// <see cref="MaxGamma"/> (lambda Cen's falls about as u^-1.3 from 50 to 115 px), <see cref="MinWidthFwhm"/> to
/// <see cref="MaxWidthFwhm"/> of the session's PSF FWHM across. Four spikes (two lines), as a four-vane spider gives.
/// </summary>
/// <param name="AngleRad">The session's spike angle, the first line's from +x.</param>
/// <param name="PsfFwhmPx">The session's PSF FWHM, pixels: the spikes' width is drawn against it.</param>
public sealed record StarSpikeDraw(double AngleRad, double PsfFwhmPx)
{
    /// <summary>Lines through the centre: two, four spikes.</summary>
    public const int Lines = 2;

    /// <summary>The fold <see cref="Read"/> measures at unless told otherwise: four spikes, a four-vane spider.</summary>
    public const int DefaultFold = 4;

    /// <summary>Lines through the centre this draw's stars carry: <see cref="Lines"/> (a four-vane spider) unless an iris's rays are
    /// drawn (<see cref="SpikesByOptics.LinesForBlades"/>).</summary>
    public int LineCount { get; init; } = Lines;

    /// <summary>The chance a star that can carry spikes does (<see cref="SpikesByOptics"/>), each star deciding it from the
    /// spikes' own stream and taking <see cref="NumbersWithShare"/> numbers whether or not it does. Null, every star does and takes
    /// <see cref="Numbers"/>: R14's draw, to the bit.</summary>
    public double? Share { get; init; }

    /// <summary>The numbers one star takes from the spikes' stream when <see cref="Share"/> is given: its chance, then
    /// <see cref="Numbers"/>.</summary>
    public const int NumbersWithShare = 1 + Numbers;

    /// <summary>Whether a star whose chance number is <paramref name="u"/> carries spikes.</summary>
    public bool Carries(double u) => Share is not { } share || u < share;

    /// <summary>A spike's light at three top radii over the clip, drawn log-uniform, unless <see cref="LightAt3Top"/> says otherwise.</summary>
    public const double MinAt3Top = 0.002, MaxAt3Top = 0.02;

    /// <summary>The range this draw takes a spike's light at three top radii from, over the clip
    /// (<see cref="SpikesByOptics.AsMeasured"/> where the optics' own is asked for).</summary>
    public (double Min, double Max) LightAt3Top { get; init; } = (MinAt3Top, MaxAt3Top);

    /// <summary>A spike's fall-off along its line, drawn uniform, unless <see cref="Fall"/> says otherwise.</summary>
    public const double MinGamma = 0.8, MaxGamma = 2.0;

    /// <summary>The range this draw takes the fall-off from.</summary>
    public (double Min, double Max) Fall { get; init; } = (MinGamma, MaxGamma);

    /// <summary>The range, degrees of FWHM, this draw takes a ray's opening from (<see cref="DiffractionSpikes.FanRad"/>), by the number
    /// that draws its width; null, a spider's spike of one width all along.</summary>
    public (double Min, double Max)? FanDeg { get; init; }

    /// <summary>A spike's FWHM across its line, in the session's PSF FWHM, drawn uniform; never under a pixel.</summary>
    public const double MinWidthFwhm = 0.6, MaxWidthFwhm = 1.4;

    /// <summary>The uniform numbers one star's spikes take.</summary>
    public const int Numbers = 3;

    /// <summary>
    /// One star's spikes, from three uniform numbers: a star whose brightest channel meets its clip <paramref name="topPx"/>
    /// out, the clip being <paramref name="clipOverPeak"/> of its peak. The line's scale is the top's radius, and its light
    /// three top radii out is the drawn share of the clip, in the star's own peak units, so the same <c>Fraction</c> on every
    /// channel draws the spikes in the star's colour.
    /// </summary>
    public DiffractionSpikes For(double topPx, double clipOverPeak, double u0, double u1, double u2, double taperPx = 0.0)
    {
        var at3 = Math.Exp(Math.Log(LightAt3Top.Min) + ((Math.Log(LightAt3Top.Max) - Math.Log(LightAt3Top.Min)) * u0));
        var gamma = Fall.Min + ((Fall.Max - Fall.Min) * u1);
        var width = Math.Max(1.0, PsfFwhmPx * (MinWidthFwhm + ((MaxWidthFwhm - MinWidthFwhm) * u2)));
        var alpha = Math.Max(1.0, topPx);
        // AlongAt(3 alpha) = Fraction (1 + 9)^(-gamma / 2) = at3 * clipOverPeak.
        var fraction = at3 * clipOverPeak * Math.Pow(10.0, 0.5 * gamma);
        var fan = FanDeg is { } open ? (open.Min + ((open.Max - open.Min) * u2)) * Math.PI / 180.0 : 0.0;
        var spikes = new DiffractionSpikes(AngleRad, LineCount, fraction, alpha, gamma, width, taperPx, fan);
        // With a taper the light three top radii out is the untapered one times the taper there, so the fraction is raised to
        // meet the drawn share, where the taper has left at least MinTaperToSolve of it (a top of about 39 px at the 128 px
        // taper). Under that the divisor stays at MinTaperToSolve, so the raise is at most fourfold and the light there is the
        // share times the taper over it: a ramp to nothing, not a step. Inside three top radii the taper is above its value
        // there, so the spike nearer the star is brighter than the share by up to that same factor (to four times the
        // untapered line, where the taper is 1): intended, a very wide star's spike is strong near the star and falls to the share.
        var taper = spikes.Taper(3.0 * alpha);
        return taper is >= 0.0 and < 1.0 ? spikes with { Fraction = fraction / Math.Max(taper, MinTaperToSolve) } : spikes;
    }

    /// <summary>The least taper at three top radii out that <see cref="For"/> divides its fraction by; the raise is never over
    /// fourfold, and under it the light there is the share times the taper over this.</summary>
    public const double MinTaperToSolve = 0.25;

    /// <summary>One star's spikes from <see cref="Numbers"/> numbers of <paramref name="rng"/>.</summary>
    public DiffractionSpikes For(double topPx, double clipOverPeak, Random rng)
        => For(topPx, clipOverPeak, rng.NextDouble(), rng.NextDouble(), rng.NextDouble());

    /// <summary>The most stars <see cref="Measure"/> reads, of the first <see cref="MaxCandidates"/> it is given whose top is
    /// <see cref="MinTopPx"/> or wider.</summary>
    public const int MaxStars = 25;

    /// <summary>The stars <see cref="Measure"/> looks through for ones wide enough.</summary>
    public const int MaxCandidates = 400;

    /// <summary>A candidate this close to a star already read, pixels, is that star listed again and is not read twice.</summary>
    public const double SameStarPx = 32.0;

    /// <summary>The narrowest top a star read for spikes has, pixels. A catalogue's "brightest" saturated stars by amplitude are
    /// mostly 2 to 3 px tops (a clipped star's amplitude is a wing fit the clip inflates), and at 6 to 38 px they show the
    /// PSF's and the demosaic's own four-fold texture at scattered angles: on Running Chicken 2026-02-20 the first 25 by
    /// amplitude voted 0.65, the stars with a top of 4 px or more 0.82 (that with lambda Cen voting three times; read once,
    /// 0.59, and the session draws none: docs/plans/star-remover-training.md, "R14: bright stars as they look").</summary>
    public const int MinTopPx = 4;

    /// <summary>A star shows spikes when its four-fold residual stands this many times the noise's own.</summary>
    public const double MinSignificance = 4.0;

    /// <summary>The fewest stars that must show spikes, and how well they must agree, for a session to have them.</summary>
    public const int MinStars = 3;

    /// <inheritdoc cref="MinStars"/>
    public const double MinCoherence = 0.7;

    /// <summary>
    /// The spikes' angle on a master, from its own saturated stars <paramref name="stars"/> (brightest first; of the first
    /// <see cref="MaxCandidates"/>, the first <see cref="MaxStars"/> whose top is <see cref="MinTopPx"/> or wider, none within
    /// <see cref="SameStarPx"/> of one already read), on the sum of
    /// its channels <paramref name="planes"/> (row-major, <paramref name="width"/> by <paramref name="height"/>), or null where
    /// the stars show none or disagree. Each star's top is where its ring median falls under a quarter of its core; over an
    /// annulus from twice that (at least 6 px) to three times as far again (at most
    /// 128 px), each pixel's excess over the 1 px rings' median interpolated at its own radius, in their median absolute
    /// deviation likewise (clamped at 10, so a
    /// neighbour is one pixel's worth), is summed against <c>e^(4 i theta)</c>: four spikes at right angles add up there, and
    /// a round halo, a ring or a two-fold elongation do not. The sum's size over its noise's (the root of the summed squares)
    /// is the star's significance; the stars that pass <see cref="MinSignificance"/> vote with their phasors, each weighed by
    /// its significance squared, and the weighted mean's length is the coherence.
    /// </summary>
    public static SpikeAngleReading? Measure(IReadOnlyList<float[]> planes, int width, int height, BitMatrix? absent, IEnumerable<(double X, double Y)> stars, int fold = DefaultFold)
        => Read(planes, width, height, absent, stars, fold) is { ShowsSpikes: true } reading ? reading : null;

    /// <summary>The fold an iris can give, the number of rays its blades make: an odd blade count N gives 2N rays, an even one N
    /// (<see cref="SpikesByOptics.IrisFolds"/>). Reads at each and returns the reading that shows spikes with the best coherence
    /// (the first of equals), or null where none does.</summary>
    public static SpikeAngleReading? MeasureBestFold(IReadOnlyList<float[]> planes, int width, int height, BitMatrix? absent, IReadOnlyList<(double X, double Y)> stars,
        IReadOnlyList<int> folds)
    {
        SpikeAngleReading? best = null;
        foreach (var fold in folds)
        {
            if (Measure(planes, width, height, absent, stars, fold) is { } reading && (best is null || reading.Coherence > best.Coherence))
            {
                best = reading;
            }
        }
        return best;
    }

    /// <summary><see cref="Measure"/>'s reading whether or not it shows spikes (<see cref="SpikeAngleReading.ShowsSpikes"/>), so
    /// a session that draws none can say how near it came; null where no star passed <see cref="MinSignificance"/>.</summary>
    public static SpikeAngleReading? Read(IReadOnlyList<float[]> planes, int width, int height, BitMatrix? absent, IEnumerable<(double X, double Y)> stars, int fold = DefaultFold)
    {
        if (fold < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(fold), fold, "a fold is the number of rays, two or more");
        }
        var lum = new float[width * height];
        foreach (var plane in planes)
        {
            for (var i = 0; i < lum.Length; i++)
            {
                lum[i] += plane[i];
            }
        }
        var phasors = new List<(double Re, double Im, double Z)>();
        var read = new List<(double X, double Y)>();
        foreach (var (sx, sy) in stars.Take(MaxCandidates))
        {
            // A catalogue lists one bright star more than once (lambda Cen has several rows on Running Chicken 2026-02-20), and
            // each would read the same spikes again, so a star within SameStarPx of one already read is passed over.
            if (read.Exists(q => ((q.X - sx) * (q.X - sx)) + ((q.Y - sy) * (q.Y - sy)) < SameStarPx * SameStarPx))
            {
                continue;
            }
            if (StarPhasor(lum, width, height, absent, sx, sy, fold) is { } p)
            {
                phasors.Add(p);
                read.Add((sx, sy));
                if (phasors.Count == MaxStars)
                {
                    break;
                }
            }
        }
        var voting = phasors.Where(static p => p.Z >= MinSignificance).ToList();
        if (voting.Count == 0)
        {
            return null;
        }
        // Each vote weighs its significance squared: spikes show on the bright stars, and a faint star whose annulus is mostly
        // nebula or a neighbour votes near at random (Running Chicken 2026-02-20: lambda Cen at significance 13 and 1.6 degrees,
        // read once of its seven rows, the other bright stars from 0.7 to 7 or 75 to 88 degrees, a dozen faint ones scattered).
        var (re, im, weight) = (voting.Sum(static p => p.Z * p.Z * p.Re), voting.Sum(static p => p.Z * p.Z * p.Im), voting.Sum(static p => p.Z * p.Z));
        var coherence = Math.Sqrt((re * re) + (im * im)) / weight;
        var angle = Math.Atan2(im, re) / fold;
        var period = 2.0 * Math.PI / fold;
        angle = ((angle % period) + period) % period;
        var z = voting.Select(static p => p.Z).Order().ToArray();
        return new SpikeAngleReading(angle, coherence, voting.Count, z[z.Length / 2]) { Fold = fold };
    }

    // One star's unit phasor at four times its spikes' angle and its significance, or null where it cannot be read.
    private static (double Re, double Im, double Z)? StarPhasor(float[] lum, int width, int height, BitMatrix? absent, double cx, double cy, int fold)
    {
        var ix = (int)Math.Round(cx);
        var iy = (int)Math.Round(cy);
        if (ix < 2 || iy < 2 || ix >= width - 2 || iy >= height - 2)
        {
            return null;
        }
        var core = float.NegativeInfinity;
        for (var y = iy - 2; y <= iy + 2; y++)
        {
            for (var x = ix - 2; x <= ix + 2; x++)
            {
                core = Math.Max(core, lum[(y * width) + x]);
            }
        }
        if (!float.IsFinite(core) || core <= 0)
        {
            return null;
        }
        // The top: the first 1 px ring whose median is under a quarter of the core.
        var top = 0;
        for (var r = 1; r <= 60 && top == 0; r++)
        {
            if (RingValues(lum, width, height, absent, cx, cy, r, r + 1) is not { Count: > 4 } ring)
            {
                return null;
            }
            if (Median(ring) < 0.25 * core)
            {
                top = r;
            }
        }
        if (top < MinTopPx)
        {
            return null;
        }
        var inner = Math.Max(6, 2 * top);
        var outer = Math.Min(128, (3 * inner) + 20);
        if (cx - outer < 0 || cy - outer < 0 || cx + outer >= width || cy + outer >= height)
        {
            return null;
        }
        // The radial profile: each 1 px ring's median and median absolute deviation, a pixel's excess taken over the median
        // interpolated at its own radius. Over a whole 2 px ring the median leaves the light's fall across the ring in the
        // excess, and the square grid samples a ring's radii four-fold, which pulled the angle toward the axes (20 degrees read
        // as 18.2 on the test field).
        var rings = new List<(double R, double Median, double Mad)>();
        for (var r0 = inner - 1; r0 <= outer; r0++)
        {
            var values = RingPixels(lum, width, absent, cx, cy, r0, r0 + 1).Select(static p => (double)p.V).ToArray();
            if (values.Length < 8)
            {
                continue;
            }
            var med = Median(values);
            rings.Add((r0 + 0.5, med, Median(values.Select(v => Math.Abs(v - med)).ToArray())));
        }
        if (rings.Count < 4)
        {
            return null;
        }
        double re = 0, im = 0, sq = 0;
        foreach (var (dx, dy, v) in RingPixels(lum, width, absent, cx, cy, inner, outer))
        {
            var r = Math.Sqrt((dx * dx) + (dy * dy));
            var k = 0;
            while (k < rings.Count - 2 && rings[k + 1].R < r)
            {
                k++;
            }
            var (lo, hi) = (rings[k], rings[k + 1]);
            var f = Math.Clamp((r - lo.R) / (hi.R - lo.R), 0.0, 1.0);
            var model = lo.Median + (f * (hi.Median - lo.Median));
            var mad = lo.Mad + (f * (hi.Mad - lo.Mad));
            if (!(mad > 0))
            {
                continue;
            }
            var x = Math.Clamp((v - model) / mad, -10.0, 10.0);
            var a = fold * Math.Atan2(dy, dx);
            re += x * Math.Cos(a);
            im += x * Math.Sin(a);
            sq += x * x;
        }
        if (!(sq > 0))
        {
            return null;
        }
        var size = Math.Sqrt((re * re) + (im * im));
        return size > 0 ? (re / size, im / size, size / Math.Sqrt(sq)) : null;
    }

    private static List<double>? RingValues(float[] lum, int width, int height, BitMatrix? absent, double cx, double cy, double r0, double r1)
    {
        if (cx - r1 < 0 || cy - r1 < 0 || cx + r1 >= width || cy + r1 >= height)
        {
            return null;
        }
        return [.. RingPixels(lum, width, absent, cx, cy, r0, r1).Select(static p => (double)p.V)];
    }

    private static List<(double Dx, double Dy, float V)> RingPixels(float[] lum, int width, BitMatrix? absent, double cx, double cy, double r0, double r1)
    {
        var list = new List<(double, double, float)>();
        var reach = (int)Math.Ceiling(r1);
        var ix = (int)Math.Round(cx);
        var iy = (int)Math.Round(cy);
        var height = lum.Length / width;
        // A pixel off the frame is no pixel of the ring: the callers' reach checks hold the ring's radius inside the frame, but
        // the rounded centre and the ring one pixel past the outer radius can still step one pixel over an edge (R14's export of
        // HD 70414 2026-02-20 threw here).
        for (var y = Math.Max(0, iy - reach); y <= Math.Min(height - 1, iy + reach); y++)
        {
            for (var x = Math.Max(0, ix - reach); x <= Math.Min(width - 1, ix + reach); x++)
            {
                var (dx, dy) = (x - cx, y - cy);
                var r = Math.Sqrt((dx * dx) + (dy * dy));
                if (r < r0 || r >= r1 || (absent is { } a && a[y, x]))
                {
                    continue;
                }
                var v = lum[(y * width) + x];
                if (float.IsFinite(v))
                {
                    list.Add((dx, dy, v));
                }
            }
        }
        return list;
    }

    private static double Median(IReadOnlyList<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? double.NaN : sorted[sorted.Length / 2];
    }
}

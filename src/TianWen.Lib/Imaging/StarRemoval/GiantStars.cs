using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// One giant saturated star's radial shape (#2292): a wide steep Moffat that makes the shoulder past the flat top and a faint
/// shallow Moffat, the aureole, that carries the far wing, both rolled off to nothing between <see cref="TaperFromPx"/> and
/// <see cref="ReachPx"/>, inside the render's reach (<see cref="StarInjection.MaxRadiusPx"/>): cut there instead, a bright
/// aureole stood as a hard-edged disc 128 px round (the first proof export, 2026-12-07). <see cref="TopPx"/> is where the light
/// falls to the clip once the star's amplitude is set by it (<see cref="GiantStarDraw.Draw"/>); inside it every channel the
/// star clips is flat.
/// </summary>
/// <param name="TopPx">The flat top's radius, pixels: where the brightest channel meets its clip.</param>
/// <param name="CoreScale">The shoulder Moffat's alpha over <paramref name="TopPx"/>: the smaller, the sharper the edge.</param>
/// <param name="CoreBeta">The shoulder Moffat's exponent.</param>
/// <param name="AureoleBeta">The aureole's exponent (its alpha is <paramref name="TopPx"/>); far out the light falls as r^(-2 beta).</param>
/// <param name="AureoleAt3Top">The aureole's light at three times <paramref name="TopPx"/> over the whole star's at
/// <paramref name="TopPx"/>, that is over the clip: how bright the far wing is.</param>
public readonly record struct GiantShape(double TopPx, double CoreScale, double CoreBeta, double AureoleBeta, double AureoleAt3Top)
{
    /// <summary>The shoulder Moffat's alpha, pixels.</summary>
    public double CoreAlphaPx => CoreScale * TopPx;

    /// <summary>The aureole's alpha, pixels: the top's radius.</summary>
    public double AureoleAlphaPx => TopPx;

    private double Core(double r) => Math.Pow(1.0 + ((r * r) / (CoreAlphaPx * CoreAlphaPx)), -CoreBeta);

    private double Aureole(double r) => Math.Pow(1.0 + ((r * r) / (AureoleAlphaPx * AureoleAlphaPx)), -AureoleBeta);

    /// <summary>Where the roll-off starts, pixels: three quarters of the render's reach.</summary>
    public const double TaperFromPx = 96.0;

    /// <summary>Where the light is nothing, pixels.</summary>
    public const int ReachPx = StarInjection.MaxRadiusPx - 1;

    /// <summary>The halo table's entries (<see cref="Profile"/>): past the farthest pixel a saturated star's render can reach
    /// (<see cref="StarInjection.MaxRadiusPx"/> and one), so no drawn pixel lies past the table, where the shoulder would stand
    /// alone.</summary>
    public const int TableLength = StarInjection.MaxRadiusPx + 3;

    /// <summary>The aureole's level at the centre, a fraction of the shoulder's peak, solved so that its light at three top
    /// radii is <see cref="AureoleAt3Top"/> of the star's at the top's edge.</summary>
    public double AureoleFraction
        => AureoleAt3Top * Core(TopPx) / (Aureole(3.0 * TopPx) - (AureoleAt3Top * Aureole(TopPx)));

    /// <summary>The aureole's own light at radius <paramref name="r"/>, before the roll-off.</summary>
    public double AureoleAt(double r) => AureoleFraction * Aureole(r);

    /// <summary>1 inside <see cref="TaperFromPx"/>, 0 from <see cref="ReachPx"/> on, a smoothstep between.</summary>
    public static double Taper(double r)
    {
        var t = Math.Clamp((r - TaperFromPx) / (ReachPx - TaperFromPx), 0.0, 1.0);
        return 1.0 - (t * t * (3.0 - (2.0 * t)));
    }

    /// <summary>The star's light at radius <paramref name="r"/> before any clip, in units of the shoulder's peak.</summary>
    public double LightAt(double r) => (Core(r) + AureoleAt(r)) * Taper(r);

    /// <summary>
    /// The profile the injector draws it with, round: the shoulder as the profile's Moffat, exact, and under it a halo table
    /// (<see cref="OuterHalo.Table"/>, a pixel a step, read linearly between) holding the aureole times the roll-off less the
    /// shoulder's share the roll-off takes, so the two sum to <see cref="LightAt"/>. Inside <see cref="TaperFromPx"/> the
    /// table is the aureole alone; the shoulder is never carried by the table, whose linear reading could not follow it near a
    /// top where the amplitude is many orders of magnitude over the clip.
    /// </summary>
    public StarProfile Profile
    {
        get
        {
            var table = new float[TableLength];
            for (var k = 0; k < table.Length; k++)
            {
                var keep = Taper(k);
                table[k] = (float)((AureoleAt(k) * keep) - (Core(k) * (1.0 - keep)));
            }
            return new StarProfile(
                StarProfileFamily.Moffat, 2.0 * CoreAlphaPx * Math.Sqrt(Math.Pow(2.0, 1.0 / CoreBeta) - 1.0), CoreBeta, 1.0, 0.0,
                Outer: new OuterHalo(0.0, 0.0, 0.0, [.. table], GiantStarDraw.Source));
        }
    }
}

/// <summary>
/// #2292: a <see cref="Share"/> of the draws gains ONE giant saturated star, its flat top <see cref="MinTopPx"/> to
/// <see cref="MaxTopPx"/> px in radius (log-uniform), with a shoulder and a far wing rolled off inside the render's reach
/// (<see cref="GiantShape.TaperFromPx"/> to <see cref="GiantShape.ReachPx"/>), drawn on the cell's own background, so the clean tile, the truth, is that background
/// whole. Measured 2026-12-07 (docs/plans/star-remover-training.md, "Giant stars"): the cores our remover leaves at master level,
/// Maia, Merope, Alcyone, Electra and Atlas of the Pleiades, have flat tops of 19 to 24 px in the stretched tile (13 to 16 px
/// linear), where R8's training cache holds none over 13.4 px and only one over 10 px on a training session, and the teacher's
/// real tiles none over 10.6 px: the model never saw such a star and its answer to one is the seed's (R4h's seed 0 leaves
/// Maia's core at 13,846 sigma, seed 1 at 666). The shape ranges bracket the ring profiles of the 22 bright stars of
/// <c>bright_star_list.tsv</c> from 22 to 170 px (each star's own percentile 14 to 92 within the drawn spread at its own top),
/// the two that train among them. No spikes are drawn. Off by default; the giant and its numbers come from a stream of their
/// own, so every other star, the background and the noise of a draw are the ones it has without the option.
/// </summary>
public sealed record GiantStarDraw
{
    /// <summary>What a giant's outer halo says it was drawn from, for the record.</summary>
    public const string Source = "a giant star's aureole (#2292)";

    /// <summary>The default top radii, pixels: from about Antares' (7 to 8 px linear on three sessions) past Alcyone's (15.7).</summary>
    public const double DefaultMinTopPx = 6.0, DefaultMaxTopPx = 24.0;

    /// <summary>The shoulder's alpha over the top's radius, drawn uniform.</summary>
    public const double MinCoreScale = 0.15, MaxCoreScale = 0.6;

    /// <summary>The shoulder's Moffat exponent, drawn uniform.</summary>
    public const double MinCoreBeta = 2.0, MaxCoreBeta = 5.0;

    /// <summary>The aureole's Moffat exponent, drawn uniform: a far wing falling as r^-1 to r^-2.6.</summary>
    public const double MinAureoleBeta = 0.5, MaxAureoleBeta = 1.3;

    /// <summary>The aureole's light at three top radii over the clip, drawn log-uniform.</summary>
    public const double MinAureoleAt3Top = 0.001, MaxAureoleAt3Top = 0.08;

    /// <summary>The nearest a giant's centre lies to the tile's edge, pixels: the trainer's rim (n2n_smoke.py's BORDER), so the
    /// top lies where the loss is taken.</summary>
    public const int EdgeMarginPx = 16;

    /// <summary>The places tried for a giant's centre, each two numbers of the stream whatever came of the earlier ones.</summary>
    public const int PlaceTries = 8;

    /// <param name="share">The share of draws that gain a giant, in (0, 1].</param>
    /// <param name="minTopPx">The smallest top radius, in [2, 64] px.</param>
    /// <param name="maxTopPx">The largest, in [<paramref name="minTopPx"/>, 64] px.</param>
    public GiantStarDraw(double share, double minTopPx = DefaultMinTopPx, double maxTopPx = DefaultMaxTopPx)
    {
        if (!IsDraw(share, minTopPx, maxTopPx))
        {
            throw new ArgumentOutOfRangeException(nameof(share), (share, minTopPx, maxTopPx),
                "a giant star draw is a share in (0, 1] and top radii min <= max in [2, 64] px");
        }
        (Share, MinTopPx, MaxTopPx) = (share, minTopPx, maxTopPx);
    }

    /// <summary>The share of draws that gain a giant.</summary>
    public double Share { get; }

    /// <summary>The smallest top radius drawn, pixels.</summary>
    public double MinTopPx { get; }

    /// <summary>The largest top radius drawn, pixels.</summary>
    public double MaxTopPx { get; }

    /// <summary>Whether the three are a draw.</summary>
    public static bool IsDraw(double share, double minTopPx, double maxTopPx)
        => share > 0.0 && share <= 1.0 && minTopPx >= 2.0 && maxTopPx <= 64.0 && minTopPx <= maxTopPx;

    /// <summary>Reads <c>share[,minTop,maxTop]</c>; null for text that is not one.</summary>
    public static GiantStarDraw? TryParse(string text)
    {
        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length is not (1 or 3))
        {
            return null;
        }
        var values = new double[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]))
            {
                return null;
            }
        }
        var (share, min, max) = parts.Length == 3 ? (values[0], values[1], values[2]) : (values[0], DefaultMinTopPx, DefaultMaxTopPx);
        return IsDraw(share, min, max) ? new GiantStarDraw(share, min, max) : null;
    }

    /// <summary>One giant's shape, five numbers of <paramref name="rng"/>.</summary>
    public GiantShape DrawShape(Random rng)
    {
        var top = Math.Exp(Math.Log(MinTopPx) + ((Math.Log(MaxTopPx) - Math.Log(MinTopPx)) * rng.NextDouble()));
        var coreScale = MinCoreScale + ((MaxCoreScale - MinCoreScale) * rng.NextDouble());
        var coreBeta = MinCoreBeta + ((MaxCoreBeta - MinCoreBeta) * rng.NextDouble());
        var aureoleBeta = MinAureoleBeta + ((MaxAureoleBeta - MinAureoleBeta) * rng.NextDouble());
        var at3 = Math.Exp(Math.Log(MinAureoleAt3Top) + ((Math.Log(MaxAureoleAt3Top) - Math.Log(MinAureoleAt3Top)) * rng.NextDouble()));
        return new GiantShape(top, coreScale, coreBeta, aureoleBeta, at3);
    }

    /// <summary>
    /// One draw's giant, or null where the draw gains none, in the coordinates of a <paramref name="size"/>-pixel tile whose
    /// noise-free background is <paramref name="below"/> (row-major, one plane per channel). It takes the same
    /// <c>2 + 4 + 2 * </c><see cref="PlaceTries"/> numbers of <paramref name="rng"/> whatever the outcome: whether it is held,
    /// its shape and its places. Its centre is the first place at least <see cref="EdgeMarginPx"/> from every edge that is not
    /// <paramref name="absent"/>. <paramref name="colour"/> is a star's light per channel (the brightest channel sets the top;
    /// the others are drawn in proportion, so a red star's blue top is smaller) and <paramref name="clips"/> each channel's clip
    /// level in the background's units; a channel whose clip does not stand above the background at the centre draws no giant.
    /// </summary>
    public InjectedStar? Draw(Random rng, int size, IReadOnlyList<float[]> below, BitMatrix? absent, ImmutableArray<double> colour, ImmutableArray<double> clips)
    {
        var channels = below.Count;
        if (colour.Length != channels || clips.Length != channels)
        {
            throw new ArgumentException($"a giant of {colour.Length} colours and {clips.Length} clips on {channels} channels", nameof(colour));
        }
        var held = rng.NextDouble() < Share;
        var shape = DrawShape(rng);
        (double X, double Y)? at = null;
        var span = size - (2 * EdgeMarginPx) - 1;
        for (var t = 0; t < PlaceTries; t++)
        {
            var x = EdgeMarginPx + (span * rng.NextDouble());
            var y = EdgeMarginPx + (span * rng.NextDouble());
            if (at is null && span > 0 && !(absent is { } a && a[(int)Math.Round(y), (int)Math.Round(x)]))
            {
                at = (x, y);
            }
        }
        if (!held || at is not { } centre)
        {
            return null;
        }
        var brightest = 0.0;
        var m = -1;
        for (var c = 0; c < channels; c++)
        {
            if (double.IsFinite(colour[c]) && colour[c] > brightest)
            {
                (brightest, m) = (colour[c], c);
            }
        }
        if (m < 0)
        {
            return null;
        }
        var pixel = ((int)Math.Round(centre.Y) * size) + (int)Math.Round(centre.X);
        var headroom = clips[m] - below[m][pixel];
        if (!(headroom > 0.0) || !clips.All(double.IsFinite))
        {
            return null;
        }
        var amplitude = headroom / shape.LightAt(shape.TopPx);
        var profile = shape.Profile;
        return new InjectedStar(centre.X, centre.Y,
            [.. colour.Select(k => double.IsFinite(k) && k > 0.0 ? amplitude * k / brightest : 0.0)],
            [.. Enumerable.Repeat(profile, channels)], Saturated: true, clips);
    }
}

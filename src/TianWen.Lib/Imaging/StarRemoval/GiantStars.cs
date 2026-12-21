using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// One giant saturated star's radial shape, peak 1 (#2292): a wide steep Moffat that makes the shoulder past the flat top and a
/// faint shallow Moffat, the aureole, that carries the far wing, unbroken to the tile's farthest pixel (the giant's own render
/// reach, <see cref="GiantStarDraw.ReachFor"/>): a wing ended at the render's 128 px, cut or rolled off, stood as a disc with an
/// edge no real star has (the proof exports of 2026-12-07). <see cref="TopPx"/> is where the light falls to the clip once the
/// star's amplitude is set by it (<see cref="GiantStarDraw.Draw"/>); inside it every channel the star clips is flat.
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

    /// <summary>The aureole's level at the centre, a fraction of the shoulder's peak, solved so that its light at three top
    /// radii is <see cref="AureoleAt3Top"/> of the star's at the top's edge.</summary>
    public double AureoleFraction
        => AureoleAt3Top * Core(TopPx) / (Aureole(3.0 * TopPx) - (AureoleAt3Top * Aureole(TopPx)));

    /// <summary>The aureole's own light at radius <paramref name="r"/>.</summary>
    public double AureoleAt(double r) => AureoleFraction * Aureole(r);

    /// <summary>The star's light at radius <paramref name="r"/> before any clip, in units of the shoulder's peak.</summary>
    public double LightAt(double r) => Core(r) + AureoleAt(r);

    /// <summary>The profile the injector draws it with, round: the shoulder as the profile's Moffat and the aureole as its outer
    /// halo's, both exact at every radius.</summary>
    public StarProfile Profile => new StarProfile(
        StarProfileFamily.Moffat, 2.0 * CoreAlphaPx * Math.Sqrt(Math.Pow(2.0, 1.0 / CoreBeta) - 1.0), CoreBeta, 1.0, 0.0,
        Outer: new OuterHalo(AureoleFraction, AureoleAlphaPx, AureoleBeta, default, GiantStarDraw.Source));
}

/// <summary>
/// #2292: a <see cref="Share"/> of the draws gains ONE giant saturated star, its flat top <see cref="MinTopPx"/> to
/// <see cref="MaxTopPx"/> px in radius (log-uniform), with a shoulder and a far wing rendered to the tile's farthest pixel
/// (<see cref="ReachFor"/>, past the 128 px every other star stops at), drawn on the cell's own background, so the clean tile,
/// the truth, is that background whole. Measured 2026-12-07 (docs/plans/star-remover-training.md, "Giant stars"): the cores our remover leaves at master level,
/// Maia, Merope, Alcyone, Electra and Atlas of the Pleiades, have flat tops of 19 to 24 px in the stretched tile (13 to 16 px
/// linear), where R8's training cache holds none over 13.4 px and only one over 10 px on a training session, and the teacher's
/// real tiles none over 10.6 px: the model never saw such a star and its answer to one is the seed's (R4h's seed 0 leaves
/// Maia's core at 13,846 sigma, seed 1 at 666). The shape ranges bracket the ring profiles of the 22 bright stars of
/// <c>bright_star_list.tsv</c> from 22 to 170 px (each star's own percentile 14 to 92 within the drawn spread at its own top),
/// the two that train among them. No spikes are drawn unless R14's <see cref="StarSpikeDraw"/> is given (<see cref="Draw"/>).
/// Off by default; the giant and its numbers come from a stream of their own, so every other star, the background and the
/// noise of a draw are the ones it has without the option.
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

    /// <summary>With <see cref="OnBrightestBackground"/>, the brightest ground a giant may stand on, as a share of its top
    /// channel's clip: the giant stands at least as high again above it, and a burnt core or clipped knot the truth keeps
    /// is never its place. A draw with no try under it gains no giant (the stream is still read in full).</summary>
    public const double MaxGroundShareOfClip = 0.5;

    /// <summary>A giant's render reach in a <paramref name="size"/>-pixel tile (<see cref="InjectedStar.ReachPx"/>): past the
    /// tile's farthest pixel from any centre <see cref="EdgeMarginPx"/> inside it, so its wing never ends inside the tile (the
    /// render stops only where the light falls under the noise floor, as every star's does).</summary>
    public static int ReachFor(int size) => (int)Math.Ceiling(Math.Sqrt(2.0) * (size - EdgeMarginPx)) + 2;

    /// <param name="share">The share of draws that gain a giant, in [0, 1]: 0 draws a giant only where a reflection nebula
    /// stands it at its centre (<see cref="Draw"/>'s <c>standAt</c>).</param>
    /// <param name="minTopPx">The smallest top radius, in [2, 64] px.</param>
    /// <param name="maxTopPx">The largest, in [<paramref name="minTopPx"/>, 64] px.</param>
    public GiantStarDraw(double share, double minTopPx = DefaultMinTopPx, double maxTopPx = DefaultMaxTopPx)
    {
        if (!IsDraw(share, minTopPx, maxTopPx))
        {
            throw new ArgumentOutOfRangeException(nameof(share), (share, minTopPx, maxTopPx),
                "a giant star draw is a share in [0, 1] and top radii min <= max in [2, 64] px");
        }
        (Share, MinTopPx, MaxTopPx) = (share, minTopPx, maxTopPx);
    }

    /// <summary>The share of draws that gain a giant.</summary>
    public double Share { get; }

    /// <summary>The smallest top radius drawn, pixels.</summary>
    public double MinTopPx { get; }

    /// <summary>The largest top radius drawn, pixels.</summary>
    public double MaxTopPx { get; }

    /// <summary>The aureole's Moffat exponent range, drawn uniform; <see cref="MinAureoleBeta"/> to <see cref="MaxAureoleBeta"/>
    /// unless set. R11 draws 1.0 to 1.8 (a far wing falling as r^-2 to r^-3.6): R10's 0.5 to 1.3 was bracketed on the listed
    /// stars' ring medians, and on the Pleiades those rings hold Merope's reflection nebula, so R10 drew giants whose glow was
    /// the nebula's and learned to take a nebula round a bright star (M45, 2026-12-08).</summary>
    public (double Min, double Max) AureoleBetaRange { get; init; } = (MinAureoleBeta, MaxAureoleBeta);

    /// <summary>The aureole's light at three top radii over the clip, its range, drawn log-uniform;
    /// <see cref="MinAureoleAt3Top"/> to <see cref="MaxAureoleAt3Top"/> unless set (R11: 0.001 to 0.02).</summary>
    public (double Min, double Max) AureoleAt3TopRange { get; init; } = (MinAureoleAt3Top, MaxAureoleAt3Top);

    /// <summary>Whether a giant's centre is the place of brightest background among its tries (the sum of the channels of
    /// the noise-free background there) rather than the first: R11's giants stand in a cell's nebula where it has one, so
    /// the truth, which keeps the background whole, shows the model a bright star's light taken and the nebula round it kept.
    /// The tries take the stream's numbers as before either way.</summary>
    public bool OnBrightestBackground { get; init; }

    /// <summary>Whether a giant's centre is the place of FAINTEST background among its tries (R14, <c>--giant-on-plain</c>): a
    /// giant on plain ground, its whole halo taken with nothing round it to keep, so the halo is seen removed on its own as
    /// well as inside a reflection nebula. Not with <see cref="OnBrightestBackground"/>. The tries take the stream's numbers as
    /// before.</summary>
    public bool OnFaintestBackground { get; init; }

    /// <summary>#2739, the star beside a burnt core: this draw's star is held whatever the placement option, keeps off every
    /// <c>keepOut</c> disc and off ground over <see cref="MaxGroundShareOfClip"/> of its clip, and carries the session's spikes
    /// always (never the share's chance). Its numbers are read as before.</summary>
    public bool BesideBurnt { get; init; }

    /// <summary>
    /// A giant carries the session's spikes only where its top is <see cref="StarSpikeDraw.MinTopPx"/> or wider, as a drawn
    /// saturated star carries them only from that top, the narrowest on which real stars' spikes were read: set by
    /// <see cref="WithinSession"/>. Held to a session of small stars (HD 76358 2026-01-05: tops 2.0 to 2.4 px) a giant kept the
    /// rays its default 6 to 24 px top was drawn for, and threw 18-ray starbursts 3 to 14 times the real target star's (#2879).
    /// The spikes' numbers are taken all the same, so every other look is as it was.
    /// </summary>
    public bool SpikesFromTheirTop { get; init; }

    /// <summary>The draw of the star beside a burnt core (#2739): this shape's ranges and looks, held in every draw
    /// (<see cref="BesideBurnt"/>), whatever <see cref="Share"/> and placement the giants have.</summary>
    public GiantStarDraw ForBurntCore() => new(1.0, MinTopPx, MaxTopPx)
    {
        AureoleBetaRange = AureoleBetaRange,
        AureoleAt3TopRange = AureoleAt3TopRange,
        Chromatic = Chromatic,
        Pedestal = Pedestal,
        BesideBurnt = true,
        SpikesFromTheirTop = SpikesFromTheirTop,
    };

    /// <summary>How far past its session's largest real top a giant's top reaches by default with <see cref="WithinSession"/>.</summary>
    public const double DefaultSessionTopFactor = 1.5;

    /// <summary>
    /// This draw with its tops held to what its own session's stars reach: log-uniform from the session's largest real top,
    /// <paramref name="sessionTopPx"/> (<see cref="ClippedTopMagnitude.TopRadiusPx"/> over its catalogued saturated stars), to
    /// <paramref name="factor"/> times it, each kept in [2, 64] px; every other setting as this draw's. The default 6 to 24 px
    /// (<see cref="DefaultMinTopPx"/>) is the Pleiades' and Antares' range, drawn on every session alike. On four of the board
    /// set's six sessions the master's largest top is 1.6 to 3.9 px (<see cref="ClippedTopMagnitude.LargestTopPx"/>; HD 76358
    /// through a 3 nm dual-band filter 1.6), so a giant was up to 15 times wider than anything its frame holds, and the owner,
    /// looking at them beside the photo (2026-12-21): "row 2 and 4 look like supernovas". A session that really holds a big star
    /// still draws giants that big: Antares' 7.1 px on the Ophiuchus lens session, lambda Cen's 9.1 px on Running Chicken
    /// 2026-02-20 (its drizzled master).
    /// </summary>
    public GiantStarDraw WithinSession(double sessionTopPx, double factor = DefaultSessionTopFactor)
    {
        if (!(double.IsFinite(sessionTopPx) && sessionTopPx > 0) || !(factor >= 1.0))
        {
            throw new ArgumentOutOfRangeException(nameof(sessionTopPx), (sessionTopPx, factor), "a session's top is a positive radius and the factor at least 1");
        }
        var min = Math.Clamp(sessionTopPx, 2.0, 64.0);
        var max = Math.Clamp(sessionTopPx * factor, min, 64.0);
        return new GiantStarDraw(Share, min, max)
        {
            AureoleBetaRange = AureoleBetaRange,
            AureoleAt3TopRange = AureoleAt3TopRange,
            OnBrightestBackground = OnBrightestBackground,
            OnFaintestBackground = OnFaintestBackground,
            BesideBurnt = BesideBurnt,
            Chromatic = Chromatic,
            Pedestal = Pedestal,
            SpikesFromTheirTop = true,
        };
    }

    /// <summary>R14: each channel's aureole falls at its own exponent, the blue and green ones slower than the red, so the far
    /// wing grows bluer outward as a real star's does (<see cref="MaxGreenBetaShift"/>). From the looks' stream.</summary>
    public bool Chromatic { get; init; }

    /// <summary>R14: a pedestal under the aureole, a wide flat skirt of <see cref="MinPedestalAtClip"/> to
    /// <see cref="MaxPedestalAtClip"/> of the clip out to <see cref="MinPedestalTops"/> to <see cref="MaxPedestalTops"/> top
    /// radii, as the plate builder leaves round a real bright star and the truth must not. From the looks' stream.</summary>
    public bool Pedestal { get; init; }

    /// <summary>
    /// The chromatic aureole's exponent shifts, beta_red less beta_channel, measured on the two listed saturated stars of the
    /// TRAINING sessions (Antares 2024-05-28 and lambda Cen 2026-02-20; the master's own ring medians from 22 to 100 px over
    /// their 8-22 px colour, the far rings as the sky, no StarXTerminator plate): green +0.0 to +0.09 (median +0.06), blue
    /// +0.025 to +0.10 (median +0.08). One number t of the looks' stream draws both, green <c>t * </c><see cref="MaxGreenBetaShift"/>
    /// and blue <see cref="MinBlueBetaShift"/> <c>+ t * (</c><see cref="MaxBlueBetaShift"/> <c>- </c><see cref="MinBlueBetaShift"/><c>)</c>,
    /// taken against the channel that sets the top, so that channel's top is where it was.
    /// </summary>
    public const double MaxGreenBetaShift = 0.09, MinBlueBetaShift = 0.02, MaxBlueBetaShift = 0.11;

    /// <summary>A shifted aureole's exponent is never drawn under this, or under the shape's own where that is lower; a channel
    /// not shifted keeps the shape's.</summary>
    public const double MinChannelAureoleBeta = 0.3;

    /// <summary>The pedestal's flat level over the clip, drawn log-uniform: on Running Chicken 2026-02-20 (a training session) the
    /// plate keeps about 20 noise from 0 to 40 px round a star whose master stands 7,238 noise at 0-8 px, about 0.003.</summary>
    public const double MinPedestalAtClip = 0.001, MaxPedestalAtClip = 0.006;

    /// <summary>The pedestal's radius in top radii, drawn uniform: it is flat inside, falling as r^-8 past it.</summary>
    public const double MinPedestalTops = 2.0, MaxPedestalTops = 5.0;

    /// <summary>The numbers of the looks' stream a giant takes, whatever it draws (<see cref="Draw"/>).</summary>
    public const int LookNumbers = 3 + StarSpikeDraw.Numbers + 1;

    /// <summary>Whether a giant draws anything from the looks' stream.</summary>
    public bool HasLooks => Chromatic || Pedestal;

    /// <summary>The pedestal as an outer halo's table, in units of the star's peak: <paramref name="atPeak"/> flat to
    /// <paramref name="radiusPx"/>, then falling as r^-8, carried to where it is a thousandth of that.</summary>
    public static ImmutableArray<float> PedestalTable(double atPeak, double radiusPx)
    {
        var n = (int)Math.Ceiling(2.4 * radiusPx / OuterHalo.TableStepPx) + 1;
        var table = new float[n];
        for (var k = 0; k < n; k++)
        {
            var q = k * OuterHalo.TableStepPx / radiusPx;
            table[k] = (float)(atPeak / (1.0 + Math.Pow(q, 8.0)));
        }
        return [.. table];
    }

    /// <summary>Whether the two aureole ranges are ranges a draw can take: exponents min &lt;= max in (0, 10], and the light at
    /// three top radii min &lt;= max in (0, 1).</summary>
    public static bool IsAureole((double Min, double Max) beta, (double Min, double Max) at3)
        => beta.Min > 0.0 && beta.Max <= 10.0 && beta.Min <= beta.Max && at3.Min > 0.0 && at3.Max < 1.0 && at3.Min <= at3.Max;

    /// <summary>Reads <c>betaMin,betaMax,at3Min,at3Max</c> (the CLI's --giant-aureole); null for text that is not one.</summary>
    public static ((double Min, double Max) Beta, (double Min, double Max) At3)? TryParseAureole(string text)
    {
        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 4)
        {
            return null;
        }
        var values = new double[4];
        for (var i = 0; i < 4; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]))
            {
                return null;
            }
        }
        (double, double) beta = (values[0], values[1]), at3 = (values[2], values[3]);
        return IsAureole(beta, at3) ? (beta, at3) : null;
    }

    /// <summary>Whether the three are a draw.</summary>
    public static bool IsDraw(double share, double minTopPx, double maxTopPx)
        => share >= 0.0 && share <= 1.0 && minTopPx >= 2.0 && maxTopPx <= 64.0 && minTopPx <= maxTopPx;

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
        var (betaMin, betaMax) = AureoleBetaRange;
        var (at3Min, at3Max) = AureoleAt3TopRange;
        var aureoleBeta = betaMin + ((betaMax - betaMin) * rng.NextDouble());
        var at3 = Math.Exp(Math.Log(at3Min) + ((Math.Log(at3Max) - Math.Log(at3Min)) * rng.NextDouble()));
        return new GiantShape(top, coreScale, coreBeta, aureoleBeta, at3);
    }

    private static bool InAnyDisc(IReadOnlyList<(double X, double Y, double RadiusPx)>? discs, double x, double y)
    {
        if (discs is null)
        {
            return false;
        }
        foreach (var k in discs)
        {
            if (Math.Sqrt(((x - k.X) * (x - k.X)) + ((y - k.Y) * (y - k.Y))) < k.RadiusPx)
            {
                return true;
            }
        }
        return false;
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
    /// <param name="keepOut">With <see cref="OnBrightestBackground"/>, discs no try may take: the draw's burnt core (#2642),
    /// whose plateau sits at the session's own clip, often under half the giant's, so <see cref="MaxGroundShareOfClip"/> does
    /// not keep the giant off it (R11's second proof, 2026-12-08), and a kept core or a listed nucleus. Unread without the option.</param>
    /// <param name="standAt">The centre of the cell's reflection nebula (<see cref="ReflectionNebulae"/>), where the giant stands in
    /// every draw, whatever the share: the nebula is the star's. The stream is read as without it; the ground rule
    /// (<see cref="MaxGroundShareOfClip"/>) and the canvas ring still hold, so a nebula too bright at its centre has no giant.</param>
    /// <param name="spikes">R14: the session's diffraction spikes (<see cref="StarSpikeDraw"/>, its angle measured on the master's
    /// own bright stars), drawn on the giant; null draws none.</param>
    /// <param name="looks">R14: the stream the giant's looks are drawn from (<see cref="Chromatic"/>, <see cref="Pedestal"/>,
    /// <paramref name="spikes"/>), always <see cref="LookNumbers"/> numbers of it whatever is drawn, so the giant's own stream
    /// is read as without them; needed when any of them is asked.</param>
    /// <param name="tile">R15's context: <paramref name="below"/> and <paramref name="absent"/> are a wider square of
    /// <paramref name="size"/> round the cell's tile. The giant is placed in the tile, in its coordinates (as
    /// <paramref name="keepOut"/> and <paramref name="standAt"/> are), by the rule and the numbers of a cell drawn alone,
    /// reads its ground at its place in the square, and reaches over the whole square, its halo, pedestal and spikes with it.</param>
    public InjectedStar? Draw(Random rng, int size, IReadOnlyList<float[]> below, BitMatrix? absent, ImmutableArray<double> colour, ImmutableArray<double> clips,
        IReadOnlyList<(double X, double Y, double RadiusPx)>? keepOut = null, (double X, double Y)? standAt = null,
        StarSpikeDraw? spikes = null, Random? looks = null, TileInDraw? tile = null)
    {
        if ((HasLooks || spikes is not null) && looks is null)
        {
            throw new ArgumentNullException(nameof(looks), "a giant's chromatic aureole, pedestal or spikes are drawn from a stream of their own; give it");
        }
        if (OnBrightestBackground && OnFaintestBackground)
        {
            throw new InvalidOperationException("a giant stands on the brightest ground or on the faintest, not both");
        }
        var on = tile ?? TileInDraw.Whole(size);
        var channels = below.Count;
        if (colour.Length != channels || clips.Length != channels)
        {
            throw new ArgumentException($"a giant of {colour.Length} colours and {clips.Length} clips on {channels} channels", nameof(colour));
        }
        var held = rng.NextDouble() < Share;
        var shape = DrawShape(rng);
        // The channel that sets the top; read before the places (it takes no number of the stream), so the brightest-ground
        // placement can leave the giant room to stand above its ground.
        var brightest = 0.0;
        var m = -1;
        for (var c = 0; c < channels; c++)
        {
            if (double.IsFinite(colour[c]) && colour[c] > brightest)
            {
                (brightest, m) = (colour[c], c);
            }
        }
        (double X, double Y)? at = null;
        (double X, double Y)? first = null;
        var atLight = double.NegativeInfinity;
        var span = on.TileSize - (2 * EdgeMarginPx) - 1;
        for (var t = 0; t < PlaceTries; t++)
        {
            var x = EdgeMarginPx + (span * rng.NextDouble());
            var y = EdgeMarginPx + (span * rng.NextDouble());
            if (span <= 0 || (absent is { } a && a[(int)Math.Round(y) + on.OffsetY, (int)Math.Round(x) + on.OffsetX]))
            {
                continue;
            }
            if ((OnBrightestBackground || OnFaintestBackground || BesideBurnt) && InAnyDisc(keepOut, x, y))
            {
                continue;
            }
            if (BesideBurnt && m >= 0
                && !(below[m][on.Index((int)Math.Round(x), (int)Math.Round(y), size)] <= MaxGroundShareOfClip * clips[m]))
            {
                continue;
            }
            first ??= (x, y);
            if (OnFaintestBackground)
            {
                // R14: the faintest ground among the tries, plain sky where the cell has any.
                var plain = on.Index((int)Math.Round(x), (int)Math.Round(y), size);
                var glow = 0.0;
                for (var c = 0; c < channels; c++)
                {
                    glow += below[c][plain];
                }
                if (double.IsFinite(glow) && -glow > atLight)
                {
                    (at, atLight) = ((x, y), -glow);
                }
                continue;
            }
            if (!OnBrightestBackground)
            {
                continue;
            }
            var place = on.Index((int)Math.Round(x), (int)Math.Round(y), size);
            // Ground at more than half the clip (a burnt core the truth keeps, a clipped knot) is no place for a giant: its
            // top would merge with the kept plateau and the truth would keep a clipped top with a halo round it, the
            // opposite of what the giant teaches (R11's proof, 2026-12-08).
            if (m >= 0 && !(below[m][place] <= MaxGroundShareOfClip * clips[m]))
            {
                continue;
            }
            var light = 0.0;
            for (var c = 0; c < channels; c++)
            {
                light += below[c][place];
            }
            if (double.IsFinite(light) && light > atLight)
            {
                (at, atLight) = ((x, y), light);
            }
        }
        // On the brightest ground a try none of which is a valid place draws no giant (the stream was read in full above), so
        // the ground is never over half its clip; the plain draw stands at its first valid try, the faintest-ground one at its
        // faintest.
        if (!OnBrightestBackground && !OnFaintestBackground)
        {
            at = first;
        }
        if (standAt is { } nebula)
        {
            // The reflection nebula's star: held in every draw, at its centre, unless the ring or the ground rule refuses it.
            var p = on.Index((int)Math.Round(nebula.X), (int)Math.Round(nebula.Y), size);
            var onRing = absent is { } ring && ring[(int)Math.Round(nebula.Y) + on.OffsetY, (int)Math.Round(nebula.X) + on.OffsetX];
            held = !onRing && m >= 0 && below[m][p] <= MaxGroundShareOfClip * clips[m];
            at = nebula;
        }
        // R14's looks, always the same count of their own stream's numbers, drawn before anything can end the draw, so a draw
        // that holds no giant reads them as one that does.
        Span<double> u = stackalloc double[LookNumbers];
        if (looks is { } lookStream && (HasLooks || spikes is not null))
        {
            for (var k = 0; k < u.Length; k++)
            {
                u[k] = lookStream.NextDouble();
            }
        }
        if (!held || at is not { } centre || m < 0)
        {
            return null;
        }
        var pixel = on.Index((int)Math.Round(centre.X), (int)Math.Round(centre.Y), size);
        var headroom = clips[m] - below[m][pixel];
        if (!(headroom > 0.0) || !clips.All(double.IsFinite))
        {
            return null;
        }
        var lightAtTop = shape.LightAt(shape.TopPx);
        var amplitude = headroom / lightAtTop;
        var profiles = HasLooks || spikes is not null
            ? LookedProfiles(shape, channels, m, lightAtTop, spikes, u)
            : [.. Enumerable.Repeat(shape.Profile, channels)];
        return new InjectedStar(centre.X, centre.Y,
            [.. colour.Select(k => double.IsFinite(k) && k > 0.0 ? amplitude * k / brightest : 0.0)],
            profiles, Saturated: true, clips, ReachPx: ReachFor(size), TopPx: shape.TopPx);
    }

    /// <summary>
    /// R14: a giant's profile per channel with its looks, from the <see cref="LookNumbers"/> uniform numbers <paramref name="u"/>:
    /// u[0] the chromatic shift's size, u[1] and u[2] the pedestal's level and radius, u[3] to u[5] the spikes', u[6] the chance of carrying them (<see cref="StarSpikeDraw.Share"/>). The channel
    /// <paramref name="top"/> sets the top; its aureole is the shape's, the others' are shifted against it
    /// (<see cref="MaxGreenBetaShift"/>, red, green, blue in that order). <paramref name="lightAtTop"/> is the shape's light at its
    /// top over its peak: the clip over the star's peak, which the pedestal and the spikes are scaled by.
    /// </summary>
    internal ImmutableArray<StarProfile> LookedProfiles(GiantShape shape, int channels, int top, double lightAtTop, StarSpikeDraw? spikes, ReadOnlySpan<double> u)
    {
        var t = u[0];
        Span<double> shift = stackalloc double[Math.Max(3, channels)];
        if (Chromatic && channels == 3)
        {
            (shift[0], shift[1], shift[2]) = (0.0, t * MaxGreenBetaShift, MinBlueBetaShift + (t * (MaxBlueBetaShift - MinBlueBetaShift)));
        }
        var pedestal = Pedestal
            ? PedestalTable(lightAtTop * Math.Exp(Math.Log(MinPedestalAtClip) + ((Math.Log(MaxPedestalAtClip) - Math.Log(MinPedestalAtClip)) * u[1])),
                shape.TopPx * (MinPedestalTops + ((MaxPedestalTops - MinPedestalTops) * u[2])))
            : default;
        // u[6] is the giant's chance of carrying them where the session gives a share (#2739); the last number, so every other one is as it was.
        var spikeSet = spikes is null || (!BesideBurnt && !spikes.Carries(u[3 + StarSpikeDraw.Numbers])) || (SpikesFromTheirTop && shape.TopPx < StarSpikeDraw.MinTopPx)
            ? default
            : spikes.For(shape.TopPx, lightAtTop, u[3], u[4], u[5]);
        var profiles = new StarProfile[channels];
        for (var c = 0; c < channels; c++)
        {
            // A channel not shifted against the top (the top itself, and every channel without Chromatic) keeps the shape's
            // exponent as drawn, so its top meets the clip where lightAtTop set the amplitude. A shifted one is floored at
            // MinChannelAureoleBeta, or at the shape's own exponent where that is lower, so the floor never makes a channel
            // bluer than the top steeper than the top (a redder one is steeper by its shift, as it should be).
            var delta = shift[c] - shift[top];
            var beta = delta == 0.0
                ? shape.AureoleBeta
                : Math.Max(Math.Min(MinChannelAureoleBeta, shape.AureoleBeta), shape.AureoleBeta - delta);
            var profile = (beta == shape.AureoleBeta ? shape : shape with { AureoleBeta = beta }).Profile;
            if (!pedestal.IsDefault)
            {
                profile = profile with { Outer = profile.Outer with { Table = pedestal } };
            }
            profiles[c] = profile with { Spikes = spikeSet };
        }
        return [.. profiles];
    }
}

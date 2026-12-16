using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TianWen.Lib.Imaging.Dataset;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>What a session's optics draw as diffraction spikes (#2739): the spider of a reflector, the iris of a camera lens, or
/// nothing.</summary>
public enum SpikeOptics
{
    /// <summary>No spikes: a refractor has no vanes, and an unclassified telescope is not guessed at. The zero value.</summary>
    None = 0,

    /// <summary>A reflector: four-vane spikes, two lines through the star (<see cref="StarSpikeDraw.Lines"/>).</summary>
    Reflector,

    /// <summary>A camera lens: iris rays, more lines through the star (<see cref="SpikesByOptics.LinesForBlades"/>).</summary>
    Lens,
}

/// <summary>A per-session override of the optics kind, from <c>--optics session-filter=reflector|lens[blades]|none[@angleDeg]</c>: the
/// session whose id holds <paramref name="Filter"/> (matched as <c>--session</c> is) draws spikes of <paramref name="Kind"/>, at
/// <paramref name="AngleDeg"/> where one is given.</summary>
public sealed record SpikeOpticsOverride(string Filter, SpikeOptics Kind, double? AngleDeg)
{
    /// <summary>The lens's aperture blades, from <c>lens8</c>; null where the text gives none
    /// (<see cref="SpikesByOptics.DefaultBlades"/>, or the fold the session's stars read).</summary>
    public int? Blades { get; init; }

    /// <summary>Parses <c>filter=kind[@deg]</c>; false with <paramref name="error"/> saying what is wrong.</summary>
    public static bool TryParse(string text, out SpikeOpticsOverride? result, out string? error)
    {
        result = null;
        var eq = text.LastIndexOf('=');
        if (eq <= 0 || eq == text.Length - 1)
        {
            error = $"'{text}' is not session-filter=reflector|lens[blades]|none[@angleDeg]";
            return false;
        }
        var filter = text[..eq].Trim();
        var rest = text[(eq + 1)..].Trim();
        double? angle = null;
        var at = rest.IndexOf('@');
        if (at >= 0)
        {
            if (!double.TryParse(rest[(at + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var deg) || !double.IsFinite(deg))
            {
                error = $"'{text}': the angle after @ is a finite number of degrees";
                return false;
            }
            angle = deg;
            rest = rest[..at].Trim();
        }
        int? blades = null;
        if (rest.Length > 4 && rest.StartsWith("lens", StringComparison.OrdinalIgnoreCase))
        {
            if (!int.TryParse(rest[4..], NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count is < SpikesByOptics.MinBlades or > SpikesByOptics.MaxBlades)
            {
                error = $"'{text}': a lens has {SpikesByOptics.MinBlades} to {SpikesByOptics.MaxBlades} blades, as in lens8";
                return false;
            }
            blades = count;
            rest = rest[..4];
        }
        // The names alone: Enum.TryParse takes a number too.
        if (!rest.All(char.IsLetter) || !Enum.TryParse<SpikeOptics>(rest, ignoreCase: true, out var kind) || !Enum.IsDefined(kind))
        {
            error = $"'{text}': the kind is reflector, lens or none";
            return false;
        }
        if (angle is not null && kind == SpikeOptics.None)
        {
            error = $"'{text}': a session that draws none has no angle";
            return false;
        }
        if (filter.Length < 3)
        {
            error = $"'{text}': the session filter is at least 3 characters, as --session's is";
            return false;
        }
        result = new SpikeOpticsOverride(filter, kind, angle) { Blades = blades };
        error = null;
        return true;
    }

    /// <summary>Whether this override names <paramref name="sessionId"/>: its filter is a case-insensitive substring of it.</summary>
    public bool Matches(string sessionId) => sessionId.Contains(Filter, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// #2739: a session's diffraction spikes follow its optics. A reflector (<see cref="OpticalSystem.Newtonian"/>, the owner's SW
/// Quattro 8) draws four-vane spikes; a camera lens (<see cref="OpticalSystem.CameraLens"/>, no TELESCOP at all or the Samyang
/// 135) draws an iris's rays; a refractor or an unclassified telescope draws none (a refractor has no vane and an unknown name is
/// not guessed at). The kind is the master's <c>ImageMeta.Telescope</c> through <see cref="OpticalSystems.Classify"/>, or a
/// <see cref="SpikeOpticsOverride"/>, and never the four-fold reading's say alone: R16's export drew vanes on three Samyang 135
/// sessions because that reading accepted an angle there.
///
/// <para>One angle a session, for every draw of every cell: the reading's where the session's stars show spikes at the fold the
/// kind draws, else the override's, else one uniform angle in [0, 2 pi / fold) drawn once from the session's own stream
/// (<see cref="SessionStream"/>), never a cell's or a draw's. The share of saturated stars with a top of
/// <see cref="StarSpikeDraw.MinTopPx"/> or more, and of giants, that carry them is drawn once a session from the same stream, uniform in
/// <see cref="DefaultShare"/>; each star then decides from the spikes' own per-draw stream, taking the same count of numbers
/// whether or not it is spiked (<see cref="StarSpikeDraw.NumbersWithShare"/>), so no other number of a draw moves.</para>
///
/// <para>The iris: <see cref="DefaultBlades"/> blades (nine, the Samyang 135's: 18 rays) unless the session's own bright stars read
/// at a fold an iris can give (<see cref="IrisFolds"/>); the lens training sessions' stars read at no fold the coherence and the
/// star count accept without a given angle on the data read for this leg, so the default is what they draw. Its rays take the
/// four-vane spikes' light and fall-off (<see cref="StarSpikeDraw"/>).</para>
/// </summary>
public static class SpikesByOptics
{
    /// <summary>The share a session carries, drawn once uniform between these, as fractions of its stars.</summary>
    public static readonly (double Min, double Max) DefaultShare = (0.10, 0.20);

    /// <summary>The Samyang 135 f/2 ED's aperture blades: nine, so 18 rays. Where a session's stars read no iris fold this is the
    /// blade count drawn; a lens whose blades differ gives its fold by the session's own override or its stars' reading.</summary>
    public const int DefaultBlades = 9;

    /// <summary>The kind of spikes <paramref name="system"/> draws.</summary>
    public static SpikeOptics KindOf(OpticalSystem system) => system switch
    {
        OpticalSystem.Newtonian => SpikeOptics.Reflector,
        OpticalSystem.CameraLens => SpikeOptics.Lens,
        _ => SpikeOptics.None,
    };

    /// <summary>The lines through the star an iris of <paramref name="blades"/> blades draws: an odd count gives twice as many
    /// rays as blades (a line a blade), an even one as many rays as blades (half as many lines), as straight blade edges diffract.</summary>
    public static int LinesForBlades(int blades)
    {
        if (blades < 3)
        {
            throw new ArgumentOutOfRangeException(nameof(blades), blades, "an iris has at least three blades");
        }
        return blades % 2 == 1 ? blades : blades / 2;
    }

    /// <summary>The rays <paramref name="blades"/> blades make: <c>2 * LinesForBlades</c>.</summary>
    public static int RaysForBlades(int blades) => 2 * LinesForBlades(blades);

    /// <summary>The folds (ray counts) the irises of 5 to 12 blades give: 10, 6, 14, 8, 18, 10, 22, 12, listed once, ascending.</summary>
    public static readonly IReadOnlyList<int> IrisFolds = [6, 8, 10, 12, 14, 18, 22];

    /// <summary>The longest focal length, mm, at which a master that names no telescope is a camera lens. The archive's unnamed masters
    /// at 138 mm and over (two small refractors' 138 to 181, a 250, the ZS61's 289 and 369) show no ray at any fold; those at 24, 25 and
    /// 36 mm show a lens's (#1241, #2761).</summary>
    public const int LongestUnnamedLensMm = 135;

    /// <summary>The longest focal length at which a lens has eight blades, as the archive's 24 and 35 mm ones show; a longer one has
    /// <see cref="DefaultBlades"/>.</summary>
    public const int LongestEightBladeMm = 50;

    /// <summary>The archive's 35 mm lens as its masters name it. It is asked for here and not entered in <see cref="OpticalSystems"/>,
    /// which every export reads: those masters would start to draw rays in the recipes of the rounds before.</summary>
    private const string NamedWideLens = "SAMYANG 35mm";

    /// <summary>Whether a lens of <paramref name="blades"/> blades was measured (<see cref="AsMeasured"/>): eight or nine.</summary>
    public static bool IsMeasured(int blades) => blades is 8 or DefaultBlades;

    /// <summary>The optics a master's own cards say, by what the archive's stars show: <see cref="KindOf"/>, but a master that names no
    /// telescope is a lens only at a known focal length of <see cref="LongestUnnamedLensMm"/> or less, and a lens's blades
    /// follow its focal length.</summary>
    public static (SpikeOptics Kind, int Blades) Measured(string telescope, int focalLengthMm)
    {
        var wide = telescope.Trim().Equals(NamedWideLens, StringComparison.OrdinalIgnoreCase);
        var kind = wide ? SpikeOptics.Lens : KindOf(OpticalSystems.Classify(telescope));
        if (string.IsNullOrWhiteSpace(telescope) && focalLengthMm is <= 0 or > LongestUnnamedLensMm)
        {
            kind = SpikeOptics.None;
        }
        // The named 35 mm lens has eight blades whether or not its master states a focal length.
        return (kind, kind == SpikeOptics.Lens && (wide || focalLengthMm is > 0 and <= LongestEightBladeMm) ? 8 : DefaultBlades);
    }

    /// <summary>The blade counts an override may give, those <see cref="IrisFolds"/> covers.</summary>
    public const int MinBlades = 5, MaxBlades = 12;

    /// <summary>
    /// <paramref name="draw"/> with the rays the archive's bright stars show for its fold (#1241, #2761; 2026-12-16): the light three top radii
    /// out over the clip, how it falls along the ray, and whether the ray opens. Read on the 123 colour masters of the 2026-10-12 store,
    /// each ring's pattern summed over a master's stars with its phase (vanes and blades keep their angle through a night), the ray's
    /// width from the pattern at twice the fold, the light on the stars with a top of 3.5 px or more.
    /// <list type="bullet">
    /// <item>The SW Quattro 8's four spikes: one width all along, near the star's own; 0.008 to 0.021 of the clip (10th to 90th
    /// percentile of 18 stars, 3 of 3 masters show the fold), 1.7 times that at 1.8 top radii and a seventeenth at 7. The fall-off is one
    /// power law, <see cref="StarSpikeDraw.Fall"/> 1.3 to 3.0, so between 3 and 7 top radii the light falls 2.8 to 11 fold: it brackets the
    /// photos' fade approximately, and no single exponent meets both ends.</item>
    /// <item>The 24 to 36 mm lenses' eight rays open by 15 to 24 degrees; 0.002 to 0.02 (the 24 and 25 mm's middle half 0.0022 to 0.0068
    /// on 26 stars, the 35 mm's 0.011 to 0.023 on 2; 11 of 13 masters show the fold).</item>
    /// <item>The 135 mm lens's eighteen open by about 8 degrees, so they fill near half the turn; 0.0005 to 0.015 (middle half 0.0005 to 0.007 of
    /// 37 stars; 36 of 66 masters show the fold, 7, 11, 13 and 17 on 9 of 264 readings).</item>
    /// </list>
    /// </summary>
    public static StarSpikeDraw AsMeasured(StarSpikeDraw draw) => (2 * draw.LineCount) switch
    {
        StarSpikeDraw.DefaultFold => draw with { LightAt3Top = (0.008, 0.021), Fall = (1.3, 3.0) },
        8 => draw with { LightAt3Top = (0.002, 0.02), Fall = (1.9, 3.0), FanDeg = (15.0, 24.0) },
        18 => draw with { LightAt3Top = (0.0005, 0.015), FanDeg = (6.5, 10.0) },
        _ => throw new ArgumentOutOfRangeException(nameof(draw), draw.LineCount, "no star of the archive shows this many rays"),
    };

    /// <summary>The lines for a reading at <paramref name="fold"/> rays.</summary>
    public static int LinesForFold(int fold) => Math.Max(1, fold / 2);

    /// <summary>The stream a session's share and angle are drawn from, seeded by the export seed and the session
    /// (<paramref name="sessionSeed"/>, the exporter's hash of the two); the share is its first number and the angle its second,
    /// both taken whatever the kind, so a session's angle never depends on which other options are given.</summary>
    public static Random SessionStream(int sessionSeed) => new(sessionSeed);

    /// <summary>The session's share, uniform in <paramref name="range"/>, from one number of <paramref name="session"/>.</summary>
    public static double DrawShare(Random session, (double Min, double Max) range)
        => range.Min + ((range.Max - range.Min) * session.NextDouble());

    /// <summary>The session's angle, uniform in [0, 2 pi / <paramref name="fold"/>), from one number of <paramref name="session"/>
    /// (for four rays: [0, 90) degrees).</summary>
    public static double DrawAngleRad(Random session, int fold)
        => 2.0 * Math.PI / fold * session.NextDouble();

    /// <summary>Whether <paramref name="range"/> is a share range: 0 &lt; min &lt;= max &lt;= 1.</summary>
    public static bool IsShareRange((double Min, double Max) range)
        => double.IsFinite(range.Min) && double.IsFinite(range.Max) && range.Min > 0.0 && range.Min <= range.Max && range.Max <= 1.0;
}

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// One reflection nebula a cell's synthetic background holds (<see cref="ReflectionNebulae"/>), in the cell's coordinates: the
/// star's place at its centre, the illumination's scale radius, the nebula's level <see cref="ReflectionNebulae.ReferenceRadiusPx"/>
/// from the centre in the bluest channel's noise sigma, the texture's log-normal width, the streaks' angle and how much longer
/// they are along it than across, the colour per channel in noise sigma (bluest 1), and, with R14's offset
/// (<see cref="ReflectionNebulae.OffsetScales"/>), the place the illumination falls from; null, the star's.
/// </summary>
public sealed record ReflectionNebula(double X, double Y, double ScalePx, double LevelSigma, double Contrast, double StreakAngleRad,
    double StreakRatio, ImmutableArray<double> Colour, double? LightX = null, double? LightY = null);

/// <summary>
/// M45 (2026-12-09, docs/plans/star-remover-training.md, "Reflection nebulae"): in a <see cref="Share"/> of the synthetic
/// background's cells, a nebula lit by a star is added round a centre, to the noise-free level, so the TARGET keeps it; every
/// draw of the cell then gains a giant saturated star at that centre (<see cref="GiantStarDraw.Draw"/>'s place), so the input
/// is the same nebula with the star and its glow on it. Before this no training cell held a bright star inside a nebula the
/// star lights: the giants stood on whatever ground a tile had, and on the Pleiades every model either left the stars' whole
/// glow (R9c and R11's arm b, the master's light 40 to 60 px from Merope) or took the glow and the nebula with it and dug
/// under the sky (R11's arm a, -3 / -6 / -8 sigma there), where StarXTerminator leaves the nebula (20 / 40 / 58 sigma) flat
/// from 40 to 140 px while the glow falls away. So the nebula is drawn to be as bright as the glow near the star, and only
/// the shape tells them apart: the glow smooth and falling steeply, the nebula textured and nearly flat.
/// <para>The nebula is a log-normal texture of the synthetic background's own index (<see cref="SyntheticBackground.TextureIndex"/>)
/// drawn longer along one angle than across it, as M45's striations are, times an illumination
/// <c>(1 + (40 / scale)^2) / (1 + (r / scale)^2)</c> (<see cref="Illumination"/>, 1 at <see cref="ReferenceRadiusPx"/>) with a scale of
/// <see cref="MinScalePx"/> to <see cref="MaxScalePx"/> (flat inside the scale, falling as r^-2 outside it), at
/// <see cref="MinLevelSigma"/> to <see cref="MaxLevelSigma"/> noise sigma <see cref="ReferenceRadiusPx"/> out in its bluest
/// channel, in a colour of red and green over blue drawn about the Pleiades' (StarXTerminator's light round Merope, Maia,
/// Electra and Alcyone: 0.34 to 0.44 and 0.60 to 0.74), never raising a pixel past <see cref="MaxShareOfClip"/> of its
/// channel's clip (a nebula that would is drawn fainter, and its row says the level drawn). Its centre keeps off the given discs (a burnt core, a kept core, a
/// listed nucleus) and the canvas ring. Every number comes from the caller's stream, a stream of its own, so with the nebulae
/// off every other draw of the export is the one it was, and a cell without one is the cell.</para>
/// </summary>
public sealed class ReflectionNebulae
{
    /// <summary>The illumination's scale radius, pixels, drawn log-uniform: inside it the nebula is nearly flat.</summary>
    public const double MinScalePx = 60.0, MaxScalePx = 400.0;

    /// <summary>The nebula's level <see cref="ReferenceRadiusPx"/> from the star in its bluest channel, noise sigma, drawn
    /// log-uniform: round the Pleiads on 2022-01-05 StarXTerminator leaves 12 (Electra) to 78 (Maia) in blue there.</summary>
    public const double MinLevelSigma = 5.0, MaxLevelSigma = 150.0;

    /// <summary>Where the level is read, pixels from the centre.</summary>
    public const double ReferenceRadiusPx = 40.0;

    /// <summary>The texture's log-normal width, drawn uniform.</summary>
    public const double MinContrast = 0.3, MaxContrast = 0.9;

    /// <summary>The longest the texture's streaks are drawn along their angle over across it, drawn log-uniform from 1.</summary>
    public const double MaxStreakRatio = 4.0;

    /// <summary>Red over blue and green over blue in noise sigma, drawn uniform about the Pleiades' (0.34 to 0.44, 0.60 to 0.74).</summary>
    public const double MinRedOverBlue = 0.25, MaxRedOverBlue = 0.9, MinGreenOverBlue = 0.5, MaxGreenOverBlue = 0.95;

    /// <summary>The places tried for a centre, each two numbers of the stream whatever came of the earlier ones.</summary>
    public const int PlaceTries = 8;

    /// <summary>The most a nebula may raise a pixel to, as a share of its channel's clip: the giant's own ground rule
    /// (<see cref="GiantStarDraw.MaxGroundShareOfClip"/>), so the star at the centre can stand on it, and no nebula reaches
    /// the clip a burnt core does.</summary>
    public const double MaxShareOfClip = GiantStarDraw.MaxGroundShareOfClip;

    /// <param name="share">The share of cells with a reflection nebula, in (0, 1].</param>
    /// <param name="clips">Each channel's clip on the level's scale: a nebula that would raise a pixel past
    /// <see cref="MaxShareOfClip"/> of it is drawn fainter as a whole (its recorded level says how bright).</param>
    public ReflectionNebulae(double share, ImmutableArray<double> clips)
    {
        if (!IsShare(share))
        {
            throw new ArgumentOutOfRangeException(nameof(share), share, "the share of cells with a reflection nebula is in (0, 1]");
        }
        (Share, Clips) = (share, clips);
    }

    /// <summary>The share of cells with a reflection nebula.</summary>
    public double Share { get; }

    /// <summary>Each channel's clip on the level's scale.</summary>
    public ImmutableArray<double> Clips { get; }

    /// <summary>Whether <paramref name="share"/> is a share a draw can take.</summary>
    public static bool IsShare(double share) => share > 0.0 && share <= 1.0;

    /// <summary>
    /// R14 (docs/plans/star-remover-training.md, "R14: bright stars as they look"): the illumination's centre drawn this many of
    /// its scales from the star, (min, max) drawn uniform with a direction uniform; (0, 0), the default, lights it from the
    /// star, as R12 and R13 drew it. Lit from the star, the nebula falls from the giant's own centre as r^-2 past its scale
    /// while the giant's halo falls as r^-2 to r^-3.6 from the same centre, so the model cannot tell the glow to take from the
    /// glow to keep and took about 0.4 of M45's halo at 40 to 80 px (investigator 2, 2026-12-09). Lit from elsewhere, a glow that
    /// falls from the star's own centre is always the star's. The level is still the one drawn on the ring
    /// <see cref="ReferenceRadiusPx"/> from the star: the illumination is taken over its mean there. Two more numbers of the
    /// nebula's stream, read only when set.
    /// </summary>
    public (double Min, double Max) OffsetScales { get; init; }

    /// <summary>Whether <paramref name="offset"/> is a range the offset can take: 0 &lt;= min &lt;= max &lt;= 4.</summary>
    public static bool IsOffset((double Min, double Max) offset) => offset.Min >= 0.0 && offset.Max <= 4.0 && offset.Min <= offset.Max;

    /// <summary>R14: red over blue and green over blue drawn over <see cref="WideRedOverBlue"/> and <see cref="WideGreenOverBlue"/>
    /// in place of the Pleiades' blue (<see cref="MinRedOverBlue"/>), so a blue glow round a star does not mean "keep it": the
    /// halo of a real star grows bluer outward too (G/R and B/R from about 1.2 at 14-25 px to 2.1 at 60-80 px round M45's
    /// stars), and with the nebula always blue the model kept the blue of the halo (investigator 2). The same two numbers of
    /// the stream either way.</summary>
    public bool WideColour { get; init; }

    /// <summary>
    /// The width of a star in the photo the cell comes from (FWHM, pixels): the nebula's texture is then blurred by it, as the
    /// telescope and the air blur everything in a photo. Null, the default, draws it unblurred, as every export before did: its
    /// detail then goes down to single pixels, finer than any photo's (#2794: the Lagoon's log brightness has this texture's index, 3.1,
    /// over 23 to 64 px and 4.0 under that, where the blur takes it). The same numbers of the stream, the same place and level.
    /// </summary>
    public double? PsfFwhmPx { get; init; }

    /// <summary>The wide colour's ranges, red and green over blue: from the Pleiades' blue through neutral to a dust-reddened
    /// brown.</summary>
    public static readonly (double Min, double Max) WideRedOverBlue = (0.25, 1.6), WideGreenOverBlue = (0.5, 1.3);

    /// <summary>The illumination at <paramref name="r"/> pixels over its value at <see cref="ReferenceRadiusPx"/>.</summary>
    public static double Illumination(double r, double scalePx)
        => (1.0 + (ReferenceRadiusPx * ReferenceRadiusPx / (scalePx * scalePx))) / (1.0 + (r * r / (scalePx * scalePx)));

    /// <summary>
    /// Adds a reflection nebula to <paramref name="level"/> (one plane per channel, each <paramref name="size"/> squared,
    /// row-major, the cell's noise-free level) in place, or nothing where the cell draws none, and returns it.
    /// <paramref name="noiseSigma"/> is the cell's noise per channel in the level's units; <paramref name="absent"/> the
    /// cell's canvas ring and <paramref name="keepOut"/> discs no centre may take. The centre is
    /// <see cref="GiantStarDraw.EdgeMarginPx"/> or more inside every edge, where a giant may stand. Takes
    /// <c>8 + 2 * </c><see cref="PlaceTries"/> numbers of <paramref name="rng"/>, two more between them where an offset is
    /// set (<see cref="OffsetScales"/>, R14: <c>10 + 2 * </c><see cref="PlaceTries"/>), then the texture's own, only for a
    /// cell that holds a nebula. With <paramref name="tile"/> (R15's context) the level and <paramref name="absent"/> are a
    /// wider square round the cell's tile: the centre and the place its light falls from are placed in the tile, in its
    /// coordinates (as <paramref name="keepOut"/> is), and the nebula's texture, its ring and its fit are the tile's, as a cell
    /// drawn alone has them; its light is laid into the whole square (the texture's field repeating past the tile at its
    /// period), each pixel past the tile held under the ceiling on its own.
    /// </summary>
    public ReflectionNebula? AddTo(float[][] level, int size, ReadOnlySpan<double> noiseSigma, BitMatrix? absent,
        IReadOnlyList<(double X, double Y, double RadiusPx)>? keepOut, Random rng, TileInDraw? tile = null)
    {
        var at = tile ?? TileInDraw.Whole(size);
        var channels = level.Length;
        var held = rng.NextDouble() < Share;
        var scale = LogUniform(rng, MinScalePx, MaxScalePx);
        var levelSigma = LogUniform(rng, MinLevelSigma, MaxLevelSigma);
        var contrast = MinContrast + ((MaxContrast - MinContrast) * rng.NextDouble());
        var angle = Math.PI * rng.NextDouble();
        var ratio = LogUniform(rng, 1.0, MaxStreakRatio);
        var ((rMin, rMax), (gMin, gMax)) = WideColour
            ? (WideRedOverBlue, WideGreenOverBlue)
            : ((MinRedOverBlue, MaxRedOverBlue), (MinGreenOverBlue, MaxGreenOverBlue));
        var redOverBlue = rMin + ((rMax - rMin) * rng.NextDouble());
        var greenOverBlue = gMin + ((gMax - gMin) * rng.NextDouble());
        // R14's offset: two more numbers, only when it is set, so a nebula lit from its star reads the stream as before.
        (double Distance, double Angle)? offset = null;
        if (OffsetScales.Max > 0.0)
        {
            var distance = scale * (OffsetScales.Min + ((OffsetScales.Max - OffsetScales.Min) * rng.NextDouble()));
            offset = (distance, 2.0 * Math.PI * rng.NextDouble());
        }
        (double X, double Y)? place = null;
        var span = at.TileSize - (2 * GiantStarDraw.EdgeMarginPx) - 1;
        for (var t = 0; t < PlaceTries; t++)
        {
            var x = GiantStarDraw.EdgeMarginPx + (span * rng.NextDouble());
            var y = GiantStarDraw.EdgeMarginPx + (span * rng.NextDouble());
            if (place is not null || span <= 0 || (absent is { } a && a[(int)Math.Round(y) + at.OffsetY, (int)Math.Round(x) + at.OffsetX]) || InAnyDisc(keepOut, x, y))
            {
                continue;
            }
            place = (x, y);
        }
        if (!held || place is not { } centre)
        {
            return null;
        }
        ImmutableArray<double> colour = channels == 3 ? [redOverBlue, greenOverBlue, 1.0] : [.. Enumerable.Repeat(1.0, channels)];
        var texture = Texture(size, centre, contrast, angle, ratio, rng, at, PsfFwhmPx);
        // Where the light falls from: the star, or with R14's offset a place that far from it, the illumination then taken over
        // its mean on the star's reference ring, so the ring still holds the drawn level. In the tile's coordinates, as the star.
        var light = offset is { } o ? (X: centre.X + (o.Distance * Math.Cos(o.Angle)), Y: centre.Y + (o.Distance * Math.Sin(o.Angle))) : centre;
        var ringLight = offset is null ? 1.0 : RingIllumination(centre, light, scale);
        // The nebula at its drawn level, then drawn fainter as a whole where it would raise a pixel the level holds under
        // MaxShareOfClip of its clip past it (a pixel already over it, a burnt core or a bright knot, is left to the level).
        // The fit is read over the tile; with R15's context a pixel past it is held under the ceiling on its own.
        var nebula = new float[channels][];
        var fit = 1.0;
        var beyondTile = at.TileSize != size;
        for (var c = 0; c < channels; c++)
        {
            var sigma = c < noiseSigma.Length ? noiseSigma[c] : noiseSigma[^1];
            var amplitude = levelSigma * colour[c] * sigma;
            var ceiling = c < Clips.Length && double.IsFinite(Clips[c]) ? MaxShareOfClip * Clips[c] : double.PositiveInfinity;
            var plane = new float[size * size];
            for (var y = 0; y < size; y++)
            {
                var dy = y - at.OffsetY - light.Y;
                for (var x = 0; x < size; x++)
                {
                    var dx = x - at.OffsetX - light.X;
                    var i = (y * size) + x;
                    var illumination = Illumination(Math.Sqrt((dx * dx) + (dy * dy)), scale);
                    var add = amplitude * (offset is null ? illumination : illumination / ringLight) * texture[i];
                    plane[i] = (float)add;
                    var room = ceiling - level[c][i];
                    if (add > 0 && room > 0 && add > room && at.Holds(x, y))
                    {
                        fit = Math.Min(fit, room / add);
                    }
                }
            }
            nebula[c] = plane;
        }
        for (var c = 0; c < channels; c++)
        {
            var plane = level[c];
            var ceiling = c < Clips.Length && double.IsFinite(Clips[c]) ? MaxShareOfClip * Clips[c] : double.PositiveInfinity;
            for (var i = 0; i < plane.Length; i++)
            {
                if (beyondTile && !at.Holds(i % size, i / size))
                {
                    var value = fit * nebula[c][i];
                    var room = ceiling - plane[i];
                    plane[i] += (float)(room > 0 ? Math.Min(value, room) : value);
                    continue;
                }
                plane[i] += (float)(fit * nebula[c][i]);
            }
        }
        return offset is null
            ? new ReflectionNebula(centre.X, centre.Y, scale, levelSigma * fit, contrast, angle, ratio, colour)
            : new ReflectionNebula(centre.X, centre.Y, scale, levelSigma * fit, contrast, angle, ratio, colour, light.X, light.Y);
    }

    /// <summary>The illumination of a nebula lit from <paramref name="light"/>, its mean over the ring
    /// <see cref="ReferenceRadiusPx"/> (plus or less <see cref="ReferenceRingHalfWidthPx"/>) round <paramref name="star"/>, read at
    /// 64 angles and 5 radii across the ring.</summary>
    internal static double RingIllumination((double X, double Y) star, (double X, double Y) light, double scalePx)
    {
        var (sum, n) = (0.0, 0);
        for (var k = 0; k < 64; k++)
        {
            var a = 2.0 * Math.PI * k / 64;
            for (var j = -2; j <= 2; j++)
            {
                var r = ReferenceRadiusPx + (j * ReferenceRingHalfWidthPx / 2.0);
                var (x, y) = (star.X + (r * Math.Cos(a)), star.Y + (r * Math.Sin(a)));
                var (dx, dy) = (x - light.X, y - light.Y);
                (sum, n) = (sum + Illumination(Math.Sqrt((dx * dx) + (dy * dy)), scalePx), n + 1);
            }
        }
        return sum / n;
    }

    /// <summary>The ring the level is read over, pixels from the centre: <see cref="ReferenceRadiusPx"/> less and plus this.</summary>
    public const double ReferenceRingHalfWidthPx = 4.0;

    /// <summary>
    /// The nebula's texture over the cell: a Gaussian field of the synthetic background's index on its texture grid, read
    /// along <paramref name="angleRad"/> <paramref name="ratio"/> times slower than across it (bilinear, the grid periodic), as
    /// a log-normal of width <paramref name="contrast"/>, scaled so its mean over the ring <see cref="ReferenceRadiusPx"/>
    /// from the centre (the part inside the cell) is 1: the field's coarse scales move a cell's local mean by a factor of
    /// three either way, and the drawn level is then the level the ring holds. With <paramref name="tile"/> (R15's context) the
    /// square of <paramref name="size"/> is wider than the cell's tile and the centre is in the tile's coordinates: the field is
    /// the tile's own grid's (so the tile holds the texture a cell drawn alone holds, and past it the field repeats at its period)
    /// and the ring is read over the tile. With <paramref name="psfFwhmPx"/> the light is blurred by a Gaussian of that width
    /// (<see cref="PsfFwhmPx"/>), the texture going on past the cell so its edge is blurred as its middle is.
    /// </summary>
    internal static float[] Texture(int size, (double X, double Y) centre, double contrast, double angleRad, double ratio, Random rng,
        TileInDraw? tile = null, double? psfFwhmPx = null)
    {
        var at = tile ?? TileInDraw.Whole(size);
        var n = SyntheticBackground.TextureGridFor(at.TileSize);
        var field = SyntheticBackground.UnitSpread(SyntheticBackground.PowerLawField(n, SyntheticBackground.TextureIndex, rng, SyntheticBackground.TextureGridPx));
        var (cos, sin) = (Math.Cos(angleRad), Math.Sin(angleRad));
        var texture = new float[size * size];
        var (ringSum, ringCount) = (0.0, 0);
        double Light(double dx, double dy)
        {
            var u = (((cos * dx) + (sin * dy)) / ratio) + (n / 2.0);
            var v = (-(sin * dx) + (cos * dy)) + (n / 2.0);
            return Math.Exp(contrast * Bilinear(field, n, u, v));
        }
        // The blurred texture, drawn this much wider than the cell on every side, so no edge of the blur reaches it.
        var margin = 0;
        float[]? blurred = null;
        // A width that is not a positive number (a star whose FWHM was never measured) leaves the light unblurred: the
        // Gaussian of sigma 0 or NaN would put NaN through the plane, the ring mean and the recorded nebula.
        if (psfFwhmPx is { } fwhm && double.IsFinite(fwhm) && fwhm > 0)
        {
            var sigma = fwhm * FwhmToSigma;
            margin = (int)Math.Ceiling(4.0 * sigma) + 1;
            var wide = size + (2 * margin);
            var sharp = new float[wide * wide];
            for (var y = 0; y < wide; y++)
            {
                for (var x = 0; x < wide; x++)
                {
                    sharp[(y * wide) + x] = (float)Light(x - margin - at.OffsetX - centre.X, y - margin - at.OffsetY - centre.Y);
                }
            }
            blurred = Image.SeparableGaussianBlur(sharp, wide, wide, (float)sigma);
        }
        for (var y = 0; y < size; y++)
        {
            var dy = y - at.OffsetY - centre.Y;
            for (var x = 0; x < size; x++)
            {
                var dx = x - at.OffsetX - centre.X;
                var t = blurred is null ? Light(dx, dy) : blurred[((y + margin) * (size + (2 * margin))) + x + margin];
                texture[(y * size) + x] = (float)t;
                if (Math.Abs(Math.Sqrt((dx * dx) + (dy * dy)) - ReferenceRadiusPx) < ReferenceRingHalfWidthPx && at.Holds(x, y))
                {
                    (ringSum, ringCount) = (ringSum + t, ringCount + 1);
                }
            }
        }
        var scale = ringCount > 0 && ringSum > 0 ? ringCount / ringSum : 1.0;
        for (var i = 0; i < texture.Length; i++)
        {
            texture[i] = (float)(texture[i] * scale);
        }
        return texture;
    }

    // A Gaussian's sigma over its full width at half maximum.
    private const double FwhmToSigma = 0.42466090014400953;

    private static double Bilinear(double[] field, int n, double u, double v)
    {
        var u0 = (int)Math.Floor(u);
        var v0 = (int)Math.Floor(v);
        var (fu, fv) = (u - u0, v - v0);
        double At(int a, int b) => field[(Mod(b, n) * n) + Mod(a, n)];
        return ((1 - fv) * (((1 - fu) * At(u0, v0)) + (fu * At(u0 + 1, v0)))) + (fv * (((1 - fu) * At(u0, v0 + 1)) + (fu * At(u0 + 1, v0 + 1))));
    }

    private static int Mod(int a, int n) => ((a % n) + n) % n;

    private static double LogUniform(Random rng, double min, double max)
        => Math.Exp(Math.Log(min) + ((Math.Log(max) - Math.Log(min)) * rng.NextDouble()));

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
}

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// One star-forming knot of a <see cref="SyntheticGalaxy"/>, in the cell's coordinates: its centre, its FWHM in pixels and its
/// peak in the galaxy's profile units (the galaxy's centre is 1).
/// </summary>
public sealed record SyntheticGalaxyKnot(double X, double Y, double FwhmPx, double Level);

/// <summary>
/// One structured galaxy a cell's synthetic background holds (<see cref="SyntheticGalaxies"/>), in the cell's coordinates. The
/// shape is in profile units, 1 at the centre: a nucleus (<see cref="NucleusShare"/> of the centre), a Sersic bulge
/// (<see cref="BulgeShare"/>), an exponential disc (<see cref="DiscLevel"/> at the centre) with <see cref="Arms"/> logarithmic
/// spiral arms raising it by up to <see cref="ArmContrast"/> and a dust lane on each arm's inner edge darkening it by up to
/// <see cref="LaneDepth"/>, an optional bar (<see cref="BarLengthPx"/> 0 for none) and knots along the arms only. The peak per
/// channel is on the master's unit scale, after <see cref="Capped"/> held the galaxy under the ceiling as a whole.
/// </summary>
public sealed record SyntheticGalaxy(
    double X, double Y, double DiameterPx, double AxisRatio, double AngleRad,
    double NucleusFwhmPx, double NucleusShare, double BulgeReffPx, double BulgeIndex, double BulgeShare,
    double DiscScalePx, double DiscLevel,
    double BarLengthPx, double BarAxisRatio, double BarAngleRad, double BarLevel,
    int Arms, double PitchRad, double ArmPhaseRad, double ArmStartPx, double ArmContrast, double ArmSharpness,
    double LaneDepth, double LaneOffsetRad,
    ImmutableArray<SyntheticGalaxyKnot> Knots,
    double DrawnSigma, ImmutableArray<double> BodyColour, ImmutableArray<double> KnotColour, ImmutableArray<double> Peak, bool Capped);

/// <summary>
/// R14 (the four investigators' reports of 2026-12-09, docs/plans/star-remover-training.md "R14: synthetic galaxies"): a galaxy
/// with structure, kept whole in the synthetic truth, in a share of the synthetic background's cells, so a remover learns that a
/// structured source wider than a star is not a star. The investigators found that no cell of the training data keeps a galaxy's
/// arms, bar or knots: the teacher's targets and the store's plates take them, and R13's kept cores are round. NGC 1365's box
/// is what that teaches (R12 takes 0.388 to 0.416 of it where the judge takes 0.297).
/// <para>
/// Sized from the investigators' measurements, never from a held-out master's pixels: NGC 1365's nucleus stands 414 sigma, its
/// core 2.3 star widths across (3.5 with its inner bulge), its profile 0.34 / 0.09 / 0.035 / 0.02 of the peak at 2 / 6 / 12 /
/// 24 px and its half-light radius 29 px; M31's nucleus stands 6,127 sigma. A galaxy is <see cref="MinDiameterPx"/> to
/// <see cref="MaxDiameterPx"/> across (log-uniform; the disc's scale length is a ninth of it, so its light fades by
/// <see cref="TaperFromScales"/> scale lengths and is gone by <see cref="TaperToScales"/>), at an axis ratio of
/// <see cref="MinAxisRatio"/> to 1 and any angle. Its nucleus is <see cref="MinNucleusWidths"/> to
/// <see cref="MaxNucleusWidths"/> PSF widths across, always on its bulge and disc, never alone. Its knots, 1.5 to 4 PSF widths
/// across, stand only on an arm's ridge: R2d taught that compact knots alone teach keeping stars' cores
/// (<see cref="SyntheticBackground.BrightKnotsWide"/>), so a knot here always has its arm and disc round it.
/// </para>
/// <para>
/// The peak is log-uniform from <see cref="MinPeakSigma"/> to <see cref="PeakSigmaTop"/> (by default <see cref="MaxPeakSigma"/>)
/// noise sigma in the channel the body stands highest in; the body in one of the master's redder stars' colours (<see cref="KeptCores.RedderColours"/>), the knots
/// in one of its bluer stars' (<see cref="BluerColours"/>) and the arms between the two. The whole galaxy is drawn fainter as a
/// whole where it would raise a pixel the level holds under <see cref="CeilingShare"/> of its ceiling past it (a pixel the level already holds at or over the share gets nothing), as
/// <see cref="KeptCores"/> holds its top. Every number comes from the caller's stream, a stream of its own, so with the galaxies
/// off every other draw of the export is the one it was.
/// </para>
/// </summary>
public sealed class SyntheticGalaxies
{
    /// <summary>The smallest and largest galaxy across, in pixels.</summary>
    public const double MinDiameterPx = 40.0, MaxDiameterPx = 300.0;

    /// <summary>The disc's scale length as a share of the diameter.</summary>
    public const double ScaleOfDiameter = 1.0 / 9.0;

    /// <summary>The galaxy is tapered to zero from <see cref="TaperFromScales"/> to <see cref="TaperToScales"/> disc scale
    /// lengths in its own plane, so it reaches no further than that.</summary>
    public const double TaperFromScales = 4.5, TaperToScales = 5.5;

    /// <summary>The narrowest axis ratio (minor over major): edge-on galaxies such as NGC 7172 are drawn.</summary>
    public const double MinAxisRatio = 0.2;

    /// <summary>The nucleus's FWHM across, in PSF widths (NGC 1365's core is 2.3, with its inner bulge 3.5).</summary>
    public const double MinNucleusWidths = 2.0, MaxNucleusWidths = 4.0;

    /// <summary>The nucleus's share of the centre.</summary>
    public const double MinNucleusShare = 0.25, MaxNucleusShare = 0.6;

    /// <summary>The bulge's effective radius in disc scale lengths, and its Sersic index.</summary>
    public const double MinBulgeReff = 0.2, MaxBulgeReff = 0.8, MinBulgeIndex = 1.5, MaxBulgeIndex = 4.0;

    /// <summary>The disc's level at the centre, as a share of the centre.</summary>
    public const double MinDiscLevel = 0.02, MaxDiscLevel = 0.12;

    /// <summary>The share of galaxies with a bar, its length in disc scale lengths, its axis ratio and its level.</summary>
    public const double BarShare = 0.5, MinBarLength = 1.0, MaxBarLength = 2.5, MinBarAxisRatio = 0.2, MaxBarAxisRatio = 0.4,
        MinBarLevel = 0.03, MaxBarLevel = 0.15;

    /// <summary>The arms' pitch angle in degrees, their contrast over the disc, and how sharp a ridge they make (the exponent of
    /// the raised cosine).</summary>
    public const double MinPitchDeg = 10.0, MaxPitchDeg = 30.0, MinArmContrast = 0.5, MaxArmContrast = 2.5, MinArmSharpness = 2.0,
        MaxArmSharpness = 6.0;

    /// <summary>The dust lane's depth and its offset onto the arm's inner edge, in radians of the arm's phase.</summary>
    public const double MinLaneDepth = 0.2, MaxLaneDepth = 0.6, MinLaneOffset = 0.3, MaxLaneOffset = 0.7;

    /// <summary>A knot's FWHM in PSF widths, and its peak over the arm's own surface brightness at its place.</summary>
    public const double MinKnotWidths = 1.5, MaxKnotWidths = 4.0, MinKnotOverArm = 1.0, MaxKnotOverArm = 4.0;

    /// <summary>How strongly a knot's place stands on its arm's ridge: the arm's modulation there is at least this.</summary>
    public const double KnotOnRidge = 0.9;

    /// <summary>A knot is at most this share of the disc's scale length across, so it stays its arm's.</summary>
    public const double MaxKnotOfScale = 0.6;

    /// <summary>The faintest and brightest galaxy's centre, in noise sigma (NGC 1365's nucleus stands 414, M31's 6,127).</summary>
    public const double MinPeakSigma = 50.0, MaxPeakSigma = 2000.0;

    /// <summary>The galaxy stays under this share of each channel's ceiling, as a kept core's top does.</summary>
    public const double CeilingShare = KeptCores.CeilingShare;

    /// <summary>A galaxy's centre keeps this far from the cell's edges.</summary>
    public const int RimPx = 32;

    /// <param name="share">The share of cells that hold a galaxy, in (0, 1].</param>
    /// <param name="psfFwhm">The master's PSF width in pixels.</param>
    /// <param name="bodyColours">The colours a galaxy's body draws from, each normalised to its brightest channel
    /// (<see cref="KeptCores.RedderColours"/>).</param>
    /// <param name="knotColours">The colours its knots draw from (<see cref="BluerColours"/>).</param>
    /// <param name="ceilings">Per channel the level the galaxy stays under a share of, on the master's unit scale (the
    /// population's fallback clip, as a kept core's); empty for none.</param>
    /// <param name="peakSigmaTop">The brightest centre, in noise sigma, over <see cref="MinPeakSigma"/> (#2207: up to a kept
    /// core's <see cref="KeptCores.MaxPeakSigma"/>, so a core as bright as M31's nucleus is drawn inside a galaxy, never alone).
    /// The default, <see cref="MaxPeakSigma"/>, draws every galaxy as before.</param>
    public SyntheticGalaxies(double share, double psfFwhm, ImmutableArray<ImmutableArray<double>> bodyColours,
        ImmutableArray<ImmutableArray<double>> knotColours, ImmutableArray<double> ceilings, double peakSigmaTop = MaxPeakSigma)
    {
        if (!IsShare(share))
        {
            throw new ArgumentOutOfRangeException(nameof(share), share, "the share of cells with a galaxy is in (0, 1]");
        }
        if (!(psfFwhm > 0))
        {
            throw new ArgumentOutOfRangeException(nameof(psfFwhm), psfFwhm, "a PSF width is positive");
        }
        if (!IsPeakSigmaTop(peakSigmaTop))
        {
            throw new ArgumentOutOfRangeException(nameof(peakSigmaTop), peakSigmaTop,
                $"the brightest centre is finite and over the faintest, {MinPeakSigma} sigma");
        }
        Share = share;
        PsfFwhm = psfFwhm;
        PeakSigmaTop = peakSigmaTop;
        BodyColours = bodyColours.IsDefault ? [] : bodyColours;
        KnotColours = knotColours.IsDefault ? [] : knotColours;
        Ceilings = ceilings.IsDefault ? [] : ceilings;
    }

    /// <summary>Whether <paramref name="share"/> is a share of cells this draws at: in (0, 1].</summary>
    public static bool IsShare(double share) => share > 0.0 && share <= 1.0;

    /// <summary>Whether <paramref name="sigma"/> can be the brightest centre: finite and over <see cref="MinPeakSigma"/>.</summary>
    public static bool IsPeakSigmaTop(double sigma) => double.IsFinite(sigma) && sigma > MinPeakSigma;

    /// <summary>The share of cells that hold a galaxy.</summary>
    public double Share { get; }

    /// <summary>The brightest centre a galaxy draws, in noise sigma: the centre is log-uniform from <see cref="MinPeakSigma"/>
    /// to this.</summary>
    public double PeakSigmaTop { get; }

    /// <summary>The master's PSF width in pixels.</summary>
    public double PsfFwhm { get; }

    /// <summary>The colours a galaxy's body draws from.</summary>
    public ImmutableArray<ImmutableArray<double>> BodyColours { get; }

    /// <summary>The colours a galaxy's knots draw from.</summary>
    public ImmutableArray<ImmutableArray<double>> KnotColours { get; }

    /// <summary>Per channel the ceiling a galaxy stays under <see cref="CeilingShare"/> of; empty for none.</summary>
    public ImmutableArray<double> Ceilings { get; }

    /// <summary>
    /// The bluer half of a pool of star colours: those whose first channel over their last stands at or under the pool's
    /// median, each normalised to its brightest channel (<see cref="KeptCores.RedderColours"/>'s other half). A colour with a
    /// channel at or under zero is left out. A mono pool is one colour, its own.
    /// </summary>
    public static ImmutableArray<ImmutableArray<double>> BluerColours(IEnumerable<ImmutableArray<double>> colours, int channels)
    {
        if (channels < 2)
        {
            return [[1.0]];
        }
        var usable = colours.Where(a => a.Length == channels && a.All(static v => v > 0 && double.IsFinite(v))).ToArray();
        if (usable.Length == 0)
        {
            return [[.. Enumerable.Repeat(1.0, channels)]];
        }
        var ratios = usable.Select(static a => a[0] / a[^1]).Order().ToArray();
        var median = ratios[ratios.Length / 2];
        return [.. usable.Where(a => a[0] / a[^1] <= median).Select(static a =>
        {
            var max = a.Max();
            return a.Select(v => v / max).ToImmutableArray();
        })];
    }

    /// <summary>
    /// Draws a galaxy into <see cref="Share"/> of the cells from <paramref name="random"/>, adding it to <paramref name="planes"/>
    /// (one <paramref name="size"/> px cell per channel, the level it is held under its ceiling against), its peak in
    /// <paramref name="noiseSigma"/> per channel. Returns the galaxy, or null for a cell without one. With <paramref name="tile"/>
    /// (R15's context) the planes are a wider square round the cell's tile: the galaxy is placed in the tile, in its coordinates,
    /// and held under its ceiling over the tile, as a cell drawn alone has it; its light is laid into the whole square, each pixel
    /// past the tile held under the ceiling on its own.
    /// </summary>
    public SyntheticGalaxy? AddTo(float[][] planes, int size, ReadOnlySpan<double> noiseSigma, Random random, TileInDraw? tile = null)
    {
        if (random.NextDouble() >= Share)
        {
            return null;
        }
        var at = tile ?? TileInDraw.Whole(size);
        var channels = planes.Length;
        var x = RimPx + (random.NextDouble() * Math.Max(0, at.TileSize - (2 * RimPx)));
        var y = RimPx + (random.NextDouble() * Math.Max(0, at.TileSize - (2 * RimPx)));
        var diameter = MinDiameterPx * Math.Pow(MaxDiameterPx / MinDiameterPx, random.NextDouble());
        var h = diameter * ScaleOfDiameter;
        var q = MinAxisRatio + ((1 - MinAxisRatio) * random.NextDouble());
        var angle = random.NextDouble() * Math.PI;
        var nucleusFwhm = PsfFwhm * MinNucleusWidths * Math.Pow(MaxNucleusWidths / MinNucleusWidths, random.NextDouble());
        var bulgeReff = h * (MinBulgeReff + ((MaxBulgeReff - MinBulgeReff) * random.NextDouble()));
        var bulgeIndex = MinBulgeIndex + ((MaxBulgeIndex - MinBulgeIndex) * random.NextDouble());
        var discLevel = MinDiscLevel + ((MaxDiscLevel - MinDiscLevel) * random.NextDouble());
        var hasBar = random.NextDouble() < BarShare;
        var barLength = h * (MinBarLength + ((MaxBarLength - MinBarLength) * random.NextDouble()));
        var barAxis = MinBarAxisRatio + ((MaxBarAxisRatio - MinBarAxisRatio) * random.NextDouble());
        var barAngle = random.NextDouble() * Math.PI;
        var barLevel = MinBarLevel + ((MaxBarLevel - MinBarLevel) * random.NextDouble());
        var armDraw = random.NextDouble();
        var arms = armDraw < 0.7 ? 2 : armDraw < 0.9 ? 3 : 4;
        var pitch = (MinPitchDeg + ((MaxPitchDeg - MinPitchDeg) * random.NextDouble())) * Math.PI / 180.0;
        var armPhase = random.NextDouble() * 2 * Math.PI;
        var armContrast = MinArmContrast + ((MaxArmContrast - MinArmContrast) * random.NextDouble());
        var armSharpness = MinArmSharpness + ((MaxArmSharpness - MinArmSharpness) * random.NextDouble());
        var laneDepth = MinLaneDepth + ((MaxLaneDepth - MinLaneDepth) * random.NextDouble());
        var laneOffset = MinLaneOffset + ((MaxLaneOffset - MinLaneOffset) * random.NextDouble());
        var nucleusShare = MinNucleusShare + ((MaxNucleusShare - MinNucleusShare) * random.NextDouble());
        var drawnSigma = MinPeakSigma * Math.Pow(PeakSigmaTop / MinPeakSigma, random.NextDouble());
        var bodyColour = BodyColours.Length > 0 ? BodyColours[random.Next(BodyColours.Length)] : [];
        var knotColour = KnotColours.Length > 0 ? KnotColours[random.Next(KnotColours.Length)] : [];
        if (!hasBar)
        {
            barLength = 0;
            barLevel = 0;
        }
        // The arms start past the bar, or past the bulge where there is none.
        var armStart = Math.Max(hasBar ? barLength : 0.0, Math.Max(1.5 * bulgeReff, 0.8 * h));
        // The centre is 1: the nucleus, the bulge, the disc and the bar share it (the arms and lanes fade in from armStart).
        var bulgeShare = Math.Max(0.05, 1.0 - nucleusShare - discLevel - barLevel);
        nucleusShare = 1.0 - bulgeShare - discLevel - barLevel;

        // The knots, on the arms' ridges only: at a radius from the arms' start to 3.5 scale lengths, on one arm. A knot is at
        // most MaxKnotOfScale of a scale length across, so it stays a knot of its arm and never reaches the nucleus; a galaxy
        // too small for a knot of MinKnotWidths draws none (its numbers are drawn all the same).
        var knotCount = Math.Clamp((int)Math.Round(arms * 2.0 * (diameter / 60.0) * (0.5 + random.NextDouble())), 3, 40);
        var knotRoom = MaxKnotOfScale * h;
        var drawKnots = knotRoom >= PsfFwhm * MinKnotWidths;
        var knots = ImmutableArray.CreateBuilder<SyntheticGalaxyKnot>();
        var shape = new SyntheticGalaxy(x, y, diameter, q, angle, nucleusFwhm, nucleusShare, bulgeReff, bulgeIndex, bulgeShare, h,
            discLevel, barLength, barAxis, barAngle, barLevel, arms, pitch, armPhase, armStart, armContrast, armSharpness, laneDepth,
            laneOffset, [], drawnSigma, [.. bodyColour], [.. knotColour], [], false);
        var outer = Math.Max(armStart * 1.2, 3.5 * h);
        for (var k = 0; k < knotCount; k++)
        {
            var arm = random.Next(arms);
            var r = armStart + ((outer - armStart) * random.NextDouble());
            var fwhm = Math.Min(knotRoom, PsfFwhm * MinKnotWidths * Math.Pow(MaxKnotWidths / MinKnotWidths, random.NextDouble()));
            var over = MinKnotOverArm + ((MaxKnotOverArm - MinKnotOverArm) * random.NextDouble());
            if (!drawKnots)
            {
                continue;
            }
            // The ridge of arm `arm`: m (phi - ln(r / r0) / tan(pitch)) - phase = 2 pi arm.
            var phi = (((2 * Math.PI * arm) + armPhase) / arms) + (Math.Log(r / armStart) / Math.Tan(pitch));
            var (kx, ky) = ToImage(shape, r * Math.Cos(phi), r * Math.Sin(phi));
            var armLight = discLevel * Math.Exp(-r / h) * (1.0 + armContrast) * Taper(shape, r);
            knots.Add(new SyntheticGalaxyKnot(kx, ky, fwhm, over * armLight));
        }
        shape = shape with { Knots = knots.ToImmutable() };

        // The peak in the channel the body stands brightest in against its noise is the drawn sigma; the others follow the colour.
        var body = new double[channels];
        var knot = new double[channels];
        var standing = 0.0;
        for (var c = 0; c < channels; c++)
        {
            body[c] = c < bodyColour.Length ? bodyColour[c] : 1.0;
            knot[c] = c < knotColour.Length ? knotColour[c] : body[c];
            var noise = c < noiseSigma.Length ? noiseSigma[c] : noiseSigma[^1];
            standing = Math.Max(standing, noise > 0 ? body[c] / noise : 0);
        }
        var amplitude = standing > 0 ? drawnSigma / standing : 0;
        var galaxy = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            galaxy[c] = new float[size * size];
        }
        var fit = 1.0;
        var reach = ReachPx(shape);
        // The galaxy is in the tile's coordinates; px and py walk the square round it.
        var x0 = Math.Max(0, (int)Math.Floor(x - reach) + at.OffsetX);
        var x1 = Math.Min(size - 1, (int)Math.Ceiling(x + reach) + at.OffsetX);
        var y0 = Math.Max(0, (int)Math.Floor(y - reach) + at.OffsetY);
        var y1 = Math.Min(size - 1, (int)Math.Ceiling(y + reach) + at.OffsetY);
        var beyondTile = false;
        for (var py = y0; py <= y1; py++)
        {
            for (var px = x0; px <= x1; px++)
            {
                var (bodyLight, armLight, knotLight) = Parts(shape, px - at.OffsetX, py - at.OffsetY);
                if (bodyLight <= 0 && armLight <= 0 && knotLight <= 0)
                {
                    continue;
                }
                var i = (py * size) + px;
                var onTile = at.Holds(px, py);
                beyondTile |= !onTile;
                for (var c = 0; c < channels; c++)
                {
                    // The arms are between the body's colour and the knots'.
                    var add = amplitude * ((body[c] * bodyLight) + (0.5 * (body[c] + knot[c]) * armLight) + (knot[c] * knotLight));
                    galaxy[c][i] = (float)add;
                    if (c < Ceilings.Length && double.IsFinite(Ceilings[c]) && add > 0)
                    {
                        // A pixel the level already holds at or over the share (a knot of the background) gets nothing.
                        var room = (CeilingShare * Ceilings[c]) - planes[c][i];
                        if (room <= 0)
                        {
                            galaxy[c][i] = 0f;
                        }
                        else if (add > room && onTile)
                        {
                            fit = Math.Min(fit, room / add);
                        }
                    }
                }
            }
        }
        for (var c = 0; c < channels; c++)
        {
            var plane = planes[c];
            var add = galaxy[c];
            var ceiling = beyondTile && c < Ceilings.Length && double.IsFinite(Ceilings[c]) ? CeilingShare * Ceilings[c] : double.PositiveInfinity;
            for (var i = 0; i < plane.Length; i++)
            {
                if (add[i] != 0)
                {
                    // Past the tile (R15's context) the fit is the tile's, and a pixel is held under the ceiling on its own.
                    var value = fit * add[i];
                    if (beyondTile && !at.Holds(i % size, i / size))
                    {
                        value = Math.Min(value, ceiling - plane[i]);
                    }
                    plane[i] += (float)value;
                }
            }
        }
        return shape with { Peak = [.. body.Select(b => fit * amplitude * b)], Capped = fit < 1.0 };
    }

    /// <summary>How far a galaxy reaches from its centre, in pixels: <see cref="TaperToScales"/> disc scale lengths along its
    /// major axis (its knots stand inside that).</summary>
    public static double ReachPx(SyntheticGalaxy galaxy) => TaperToScales * galaxy.DiscScalePx;

    /// <summary>A galaxy's whole profile at a cell pixel in its profile units (the centre 1): its body, arms and knots.</summary>
    public static double Profile(SyntheticGalaxy galaxy, double x, double y)
    {
        var (body, arms, knots) = Parts(galaxy, x, y);
        return body + arms + knots;
    }

    /// <summary>How strongly a cell pixel stands on one of the galaxy's arms, from 0 between them to 1 on a ridge, before the
    /// arms fade in from their start and out with the taper.</summary>
    public static double ArmStrength(SyntheticGalaxy galaxy, double x, double y)
    {
        var (r, phi) = ToPlane(galaxy, x, y);
        return r <= 0 ? 0 : ArmModulation(galaxy, r, phi, 0.0);
    }

    /// <summary>A pixel's light, in profile units: the body (nucleus, bulge, bar and the disc, darkened by its dust lanes), what the
    /// arms raise the disc by (in the arms' colour), and the knots (in theirs).</summary>
    internal static (double Body, double Arms, double Knots) Parts(SyntheticGalaxy galaxy, double x, double y)
    {
        var (r, phi) = ToPlane(galaxy, x, y);
        var taper = Taper(galaxy, r);
        var knots = 0.0;
        foreach (var k in galaxy.Knots)
        {
            var dx = x - k.X;
            var dy = y - k.Y;
            var d2 = ((dx * dx) + (dy * dy)) / (k.FwhmPx * k.FwhmPx);
            if (d2 < 16)
            {
                knots += k.Level * Math.Exp(-4.0 * Math.Log(2.0) * d2);
            }
        }
        if (taper <= 0)
        {
            return (0, 0, knots);
        }
        var (sin, cos) = Math.SinCos(galaxy.AngleRad);
        var dxi = x - galaxy.X;
        var dyi = y - galaxy.Y;
        var u = (dxi * cos) + (dyi * sin);
        var v = (-dxi * sin) + (dyi * cos);
        // The nucleus: rounder than the disc.
        var qn = Math.Max(galaxy.AxisRatio, 0.75);
        var rn2 = ((u * u) + (v * v / (qn * qn))) / (galaxy.NucleusFwhmPx * galaxy.NucleusFwhmPx);
        var nucleus = galaxy.NucleusShare * Math.Exp(-4.0 * Math.Log(2.0) * rn2);
        // The bulge: a Sersic profile, 1 at its centre, halfway between the disc's flattening and round.
        var qb = galaxy.AxisRatio + (0.5 * (1 - galaxy.AxisRatio));
        var rb = Math.Sqrt((u * u) + (v * v / (qb * qb)));
        var n = galaxy.BulgeIndex;
        var bn = (2 * n) - (1.0 / 3.0) + (0.009876 / n);
        var bulge = galaxy.BulgeShare * Math.Exp(-bn * Math.Pow(rb / galaxy.BulgeReffPx, 1.0 / n));
        // The bar, in the galaxy's plane: a Ferrers ellipsoid.
        var bar = 0.0;
        if (galaxy.BarLengthPx > 0)
        {
            var (bs, bc) = Math.SinCos(phi - galaxy.BarAngleRad);
            var ub = r * bc / galaxy.BarLengthPx;
            var vb = r * bs / (galaxy.BarLengthPx * galaxy.BarAxisRatio);
            var rho2 = (ub * ub) + (vb * vb);
            bar = rho2 < 1 ? galaxy.BarLevel * (1 - rho2) * (1 - rho2) : 0;
        }
        // The disc, its arms fading in from their start, and the dust lane on each arm's inner edge.
        var ramp = SmoothStep(0.6 * galaxy.ArmStartPx, galaxy.ArmStartPx, r);
        var disc = galaxy.DiscLevel * Math.Exp(-r / galaxy.DiscScalePx);
        var armMod = ramp * ArmModulation(galaxy, r, phi, 0.0);
        var laneMod = ramp * LaneStrength(galaxy, r, phi);
        var dark = 1.0 - (galaxy.LaneDepth * laneMod);
        // An edge-on disc's mid-plane lane, along the major axis, over the bulge and the disc.
        if (galaxy.AxisRatio < 0.4)
        {
            var w = Math.Max(1.0, 0.25 * galaxy.DiscScalePx * galaxy.AxisRatio);
            // From the bulge outward along the major axis, so the centre itself is never darkened.
            dark *= 1.0 - (galaxy.LaneDepth * Math.Exp(-(v * v) / (w * w)) * SmoothStep(0.5 * galaxy.BulgeReffPx, 2.0 * galaxy.BulgeReffPx, Math.Abs(u)));
        }
        var bodyLight = taper * (nucleus + ((bulge + bar + disc) * dark));
        var armLight = taper * disc * galaxy.ArmContrast * armMod * dark;
        return (bodyLight, armLight, knots);
    }

    /// <summary>The dust lane's raised cosine squared at a point of the galaxy's plane: the arm's, moved onto its inner edge. The
    /// arms wind outward against increasing phi, so the inner edge, at a fixed azimuth, is the smaller radius, the phase shifted
    /// by minus <see cref="SyntheticGalaxy.LaneOffsetRad"/>.</summary>
    private static double LaneStrength(SyntheticGalaxy galaxy, double r, double phi)
        => Math.Pow(ArmModulation(galaxy, r, phi, -galaxy.LaneOffsetRad), 2);

    /// <summary>A cell pixel's dust lane strength, 1 on a lane's ridge, 0 between lanes, before the fade-in.</summary>
    internal static double LaneStrengthAt(SyntheticGalaxy galaxy, double x, double y)
    {
        var (r, phi) = ToPlane(galaxy, x, y);
        return r <= 0 ? 0 : LaneStrength(galaxy, r, phi);
    }

    /// <summary>The arms' raised cosine at a point of the galaxy's plane, 1 on a ridge, <paramref name="offset"/> radians of the
    /// arms' phase along (the dust lane's ridge is the arm's, moved onto its inner edge).</summary>
    private static double ArmModulation(SyntheticGalaxy galaxy, double r, double phi, double offset)
    {
        var psi = (galaxy.Arms * (phi - (Math.Log(Math.Max(r, 1e-6) / galaxy.ArmStartPx) / Math.Tan(galaxy.PitchRad)))) - galaxy.ArmPhaseRad + offset;
        return Math.Pow(0.5 * (1 + Math.Cos(psi)), galaxy.ArmSharpness);
    }

    /// <summary>The galaxy's taper at a radius of its plane: 1 to <see cref="TaperFromScales"/> scale lengths, falling to 0 at
    /// <see cref="TaperToScales"/>.</summary>
    private static double Taper(SyntheticGalaxy galaxy, double r)
    {
        var s = r / galaxy.DiscScalePx;
        return s <= TaperFromScales ? 1.0
            : s >= TaperToScales ? 0.0
            : Math.Pow(Math.Cos(0.5 * Math.PI * (s - TaperFromScales) / (TaperToScales - TaperFromScales)), 2);
    }

    private static double SmoothStep(double from, double to, double t)
    {
        if (t <= from) return 0;
        if (t >= to) return 1;
        var s = (t - from) / (to - from);
        return s * s * (3 - (2 * s));
    }

    /// <summary>A cell pixel's radius and angle in the galaxy's own plane (the minor axis stretched by the axis ratio).</summary>
    private static (double R, double Phi) ToPlane(SyntheticGalaxy galaxy, double x, double y)
    {
        var (sin, cos) = Math.SinCos(galaxy.AngleRad);
        var dx = x - galaxy.X;
        var dy = y - galaxy.Y;
        var u = (dx * cos) + (dy * sin);
        var w = ((-dx * sin) + (dy * cos)) / galaxy.AxisRatio;
        return (Math.Sqrt((u * u) + (w * w)), Math.Atan2(w, u));
    }

    /// <summary>A point of the galaxy's plane, back in the cell's coordinates.</summary>
    private static (double X, double Y) ToImage(SyntheticGalaxy galaxy, double u, double w)
    {
        var (sin, cos) = Math.SinCos(galaxy.AngleRad);
        var v = w * galaxy.AxisRatio;
        return (galaxy.X + (u * cos) - (v * sin), galaxy.Y + (u * sin) + (v * cos));
    }
}

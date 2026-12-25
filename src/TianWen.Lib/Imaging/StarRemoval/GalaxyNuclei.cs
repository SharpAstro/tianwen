using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.InteropServices;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// #1658's training half on real data (docs/plans/star-remover-training.md, "Galaxy nuclei kept in the truth"): a catalogued
/// galaxy's nucleus as a training master shows it, and the light a truth plate lacks there, put back so the truth keeps it.
/// </summary>
/// <remarks>
/// <para><b>Why.</b> Measured on R9c's training data on 2026-12-07, every truth a remover was taught on takes a galaxy's
/// nucleus. The plate builder fits it as a star (on 50 of the 57 nuclei standing 100 sigma or more in the training masters it
/// keeps 0 to 7 % of the peak, M83's 0 to 4 %), the teacher's plates take it (all 22 read: 0 to 11 % kept), and the synthetic
/// background redraws the scales a nucleus lives at, so a synthetic cell holds a median 4 % (1.5 to 17 %) of the height the
/// same cell's real tile shows, in its input and its target alike. The nuclei are no stars: their half-light radius is about twice the field's stars' in every master read, NGC 1365's
/// and M31's among them, so the cue is in the data; the truth never kept one.</para>
/// <para><b>What is put back.</b> Around a listed nucleus, out to its <see cref="Profile.RadiusPx"/>, the MEDIAN over each one
/// pixel ring of the reference (the master) less the truth, per channel, never negative and tapered to zero at the radius
/// (<see cref="MeasureProfile(Image, Image, int, int, double)"/>). The median over a ring leaves out a star that sits
/// off-centre in it (the truth took that star and keeps it taken) and the noise; what it keeps is the round light the truth
/// lacks, which at a nucleus is the nucleus. A bar or an arm covering less than half a ring is left as the truth has it.
/// Where it is put back (<see cref="AddTo"/>, <see cref="WithNucleiPutBack"/>), the profiles' sum is held to the light the
/// truth lacks at that pixel, so the truth never holds more than the master: a round profile over an elongated nucleus, or
/// an interacting pair sharing an envelope, comes back at the master's own height and no higher.</para>
/// <para><b>Which nuclei.</b> A catalogued galaxy (<see cref="GalaxyTypes"/>) whose position, through the master's WCS, lands
/// within <see cref="SearchPx"/> of a luminance peak standing <see cref="DefaultMinPeakSigma"/> pixel sigma or more over its
/// <see cref="AnnulusInnerPx"/> to <see cref="AnnulusOuterPx"/> px annulus, and whose ring at the field FWHM rounded up (the
/// pixels whose distance rounds to it) still holds <see cref="MinExtendedShare"/> of that peak (<see cref="Measure"/>). The
/// catalogue does the choosing; this only keeps a foreground star that happens to sit on a galaxy's position out. Read on
/// 2026-12-07 over 200 to 3,000 sigma stars of four masters, a star's ring there holds a median of 0.01 to 0.04 and a 95th
/// percentile of 0.02 to 0.07 of its peak where the FWHM rounds up past it (M83 at 600 mm, NGC 1365) and 0.04 to 0.09 and 0.07
/// to 0.14 where it rounds up to 2 px (135 mm); M83's nucleus at 135 mm holds 0.18, NGC 5253's 0.25.</para>
/// </remarks>
public static class GalaxyNuclei
{
    /// <summary>A nucleus is listed when it stands at least this many pixel sigma over its annulus.</summary>
    public const double DefaultMinPeakSigma = 100.0;

    /// <summary>How far from the catalogued position the peak may lie, in pixels.</summary>
    public const int SearchPx = 4;

    /// <summary>The annulus the peak's height is read over, in pixels: past a nucleus's reach at the training scales.</summary>
    public const int AnnulusInnerPx = 30, AnnulusOuterPx = 50;

    /// <summary>The share of the peak the ring at the field FWHM rounded up must still hold (a star's holds 0.01 to 0.09 at
    /// the median).</summary>
    public const double MinExtendedShare = 0.12;

    /// <summary>The smallest and largest radius a profile is put back out to, in pixels.</summary>
    public const int MinRadiusPx = 8, MaxRadiusPx = 48;

    /// <summary>A cell is listed for a nucleus it holds at least this many pixels inside its edge. A bake keeps a sample of
    /// its 128 px grid (300 cells a master), so a margin of a whole profile's reach found no cell for 4 of 11 nuclei on two
    /// 135 mm masters.</summary>
    public const int DefaultCellMarginPx = 24;

    /// <summary>A profile ends two rings past the first whose luminance falls under this many pixel sigma.</summary>
    public const double RadiusFloorSigma = 2.0;

    /// <summary>The catalogue types whose centre is a nucleus: a galaxy, and the kinds of one an active or starburst centre
    /// is catalogued as. A pair's, a group's or a cluster's position is no nucleus, nor is a QSO, which is a point source.</summary>
    public static readonly IReadOnlySet<ObjectType> GalaxyTypes = new HashSet<ObjectType>
    {
        ObjectType.Galaxy, ObjectType.Seyfert, ObjectType.Seyfert1, ObjectType.Seyfert2, ObjectType.LINER, ObjectType.AGN,
        ObjectType.StarburstG, ObjectType.HIIG, ObjectType.EmissionG, ObjectType.RadioG, ObjectType.BrightestCG,
        ObjectType.LowSurfBrghtG, ObjectType.InteractingG, ObjectType.GinPair, ObjectType.GtowardsGroup, ObjectType.GtowardsCl,
        ObjectType.BlueCompactG,
    };

    /// <summary>A catalogued galaxy's position on a frame, in pixels (0-based, the WCS's frame).</summary>
    public readonly record struct Candidate(string Name, double X, double Y);

    /// <summary>A nucleus as its master shows it: the luminance peak, its height in pixel sigma over the annulus, and the share
    /// of that height the ring at the field FWHM rounded up holds.</summary>
    public sealed record Nucleus(string Name, int X, int Y, double PeakSigma, double ExtendedShare);

    /// <summary>
    /// The light put back about a nucleus at (<paramref name="X"/>, <paramref name="Y"/>), frame pixels: per channel, ring
    /// <c>k</c> (the pixels <c>k - 0.5</c> to <c>k + 0.5</c> px from the centre) holds <c>Rings[c][k]</c>, the last ring
    /// (<paramref name="RadiusPx"/>) zero; between two rings it is linear in the distance.
    /// </summary>
    public sealed record Profile(int X, int Y, int RadiusPx, float[][] Rings)
    {
        /// <summary>The light added in <paramref name="channel"/> at <paramref name="distance"/> px from the centre.</summary>
        public float ValueAt(int channel, double distance)
        {
            if (distance >= RadiusPx)
            {
                return 0f;
            }
            var k = (int)distance;
            var t = (float)(distance - k);
            var rings = Rings[channel];
            return (rings[k] * (1f - t)) + (rings[k + 1] * t);
        }
    }

    /// <summary>
    /// The catalogued galaxies (<see cref="GalaxyTypes"/>) whose position falls on a <paramref name="width"/> by
    /// <paramref name="height"/> frame through <paramref name="wcs"/>, each once, named by its catalogue designation. The deep
    /// sky grid is walked over the frame's circumscribed circle, as <see cref="CatalogStarCounter"/> walks it.
    /// </summary>
    public static IEnumerable<Candidate> InFrame(ICelestialObjectDB db, WCS wcs, int width, int height)
        => GalaxiesInFrame(db, wcs, width, height, 0.0).Select(static g => new Candidate(g.Index.ToCanonical(), g.X, g.Y));

    // How near a galaxy's catalogued centre a star's place is the galaxy's own core: the catalogue's error, and at least a pixel and a half.
    private const double NucleusReachArcsec = 4.0, NucleusReachPx = 1.5;

    /// <summary>
    /// The catalogue's <paramref name="stars"/> less those that are a catalogued galaxy's core. A survey of point sources lists the
    /// bright middle of many a galaxy as a star of its own, and a remover that believed it would cut the core out of the galaxy.
    /// </summary>
    public static IReadOnlyList<FrameStar> WithoutNuclei(IReadOnlyList<FrameStar> stars, ICelestialObjectDB db, WCS wcs, int width, int height)
    {
        var reach = Math.Max(NucleusReachPx, NucleusReachArcsec / wcs.PixelScaleArcsec);
        var galaxies = InFrame(db, wcs, width, height).ToList();
        return galaxies.Count == 0 ? stars
            : [.. stars.Where(s => !galaxies.Exists(g => (g.X - s.X) * (g.X - s.X) + (g.Y - s.Y) * (g.Y - s.Y) <= reach * reach))];
    }

    /// <summary>
    /// A catalogued galaxy's extent on a frame (<see cref="EllipsesInFrame"/>): its centre, its semi-axes and the angle of its
    /// major axis from the frame's +x axis towards +y, all in frame pixels. <paramref name="Shaped"/> is false where the
    /// catalogue gives no size, and the ellipse is then a circle of <see cref="UnshapedSemiAxisPx"/>.
    /// </summary>
    public sealed record Ellipse(string Name, double X, double Y, double SemiMajorPx, double SemiMinorPx, double AngleRad, bool Shaped);

    /// <summary>The semi-axis of a catalogued galaxy the catalogue gives no size for, in pixels.</summary>
    public const double UnshapedSemiAxisPx = 16.0;

    /// <summary>
    /// R14 (docs/plans/star-remover-training.md, "R14: the teacher's galaxies masked"): the catalogued galaxies
    /// (<see cref="GalaxyTypes"/>) whose position or extent falls on the frame, each with its extent at the catalogue's 25 B-mag/arcsec^2
    /// isophote (OpenNGC's major and minor axes and position angle) carried through <paramref name="wcs"/>
    /// (<see cref="EllipseFor"/>). A trainer's mask leaves a real pair's target out of the loss inside it, where the target
    /// took the galaxy's arms, bar and knots as stars.
    /// </summary>
    public static IEnumerable<Ellipse> EllipsesInFrame(ICelestialObjectDB db, WCS wcs, int width, int height)
        => EllipsesInFrame(db, wcs, width, height, GalaxyTypes);

    /// <summary>The same of the catalogued objects of the <paramref name="types"/>.</summary>
    internal static IEnumerable<Ellipse> EllipsesInFrame(ICelestialObjectDB db, WCS wcs, int width, int height, IReadOnlySet<ObjectType> types)
    {
        foreach (var (index, _, ra, dec, x, y) in CataloguedInFrame(db, wcs, width, height, MaxSemiMajorPx, types))
        {
            var ellipse = db.TryGetShape(index, out var shape)
                ? EllipseFor(index.ToCanonical(), shape, ra, dec, x, y, wcs)
                : new Ellipse(index.ToCanonical(), x, y, UnshapedSemiAxisPx, UnshapedSemiAxisPx, 0.0, false);
            if (Reaches(ellipse, width, height))
            {
                yield return ellipse;
            }
        }
    }

    /// <summary>How far off the frame, in pixels, a galaxy's centre may be and still be looked for by <see cref="EllipsesInFrame"/>
    /// (the walk's reach). It caps nothing about the listed ellipse; the cut on size is <c>tianwen dataset teacher-mask</c>'s <c>--max-semi-px</c>,
    /// whose default is the same figure.</summary>
    public const double MaxSemiMajorPx = 1000.0;

    /// <summary>Whether <paramref name="ellipse"/>'s bounding box meets the frame (a box of its axis-aligned extent, so a corner
    /// it just misses can be listed, never one it covers dropped).</summary>
    public static bool Reaches(Ellipse ellipse, int width, int height)
    {
        var (sin, cos) = Math.SinCos(ellipse.AngleRad);
        var a = ellipse.SemiMajorPx;
        var b = ellipse.SemiMinorPx;
        var halfW = Math.Sqrt((a * a * cos * cos) + (b * b * sin * sin));
        var halfH = Math.Sqrt((a * a * sin * sin) + (b * b * cos * cos));
        return ellipse.X + halfW >= 0 && ellipse.X - halfW < width && ellipse.Y + halfH >= 0 && ellipse.Y - halfH < height;
    }

    /// <summary>
    /// A galaxy's ellipse on the frame from its catalogue <paramref name="shape"/> at (<paramref name="ra"/> hours,
    /// <paramref name="dec"/> degrees), placed at (<paramref name="x"/>, <paramref name="y"/>): the major axis's tip is the sky
    /// point half the major axis from the centre along the position angle (north through east), carried through
    /// <paramref name="wcs"/>, so the frame's rotation, flip and scale come from the solution alone. A shape with no major
    /// axis, or a tip off the projection, is <see cref="UnshapedSemiAxisPx"/> round; a shape with no position angle is a
    /// circle of the semi-major axis, since its orientation is unknown.
    /// </summary>
    public static Ellipse EllipseFor(string name, CelestialObjectShape shape, double ra, double dec, double x, double y, WCS wcs)
    {
        var major = (double)shape.MajorAxis;
        var minor = (double)shape.MinorAxis;
        var pa = (double)shape.PositionAngle;
        if (!(major > 0) || !double.IsFinite(major))
        {
            return new Ellipse(name, x, y, UnshapedSemiAxisPx, UnshapedSemiAxisPx, 0.0, false);
        }
        var semiMajorDeg = major / 120.0;
        var paRad = double.DegreesToRadians(double.IsFinite(pa) ? pa : 0.0);
        var dDec = semiMajorDeg * Math.Cos(paRad);
        var dRaDeg = semiMajorDeg * Math.Sin(paRad) / Math.Max(Math.Cos(double.DegreesToRadians(dec)), 1e-6);
        if (wcs.SkyToPixel(((ra + (dRaDeg / 15.0)) % 24.0 + 24.0) % 24.0, Math.Clamp(dec + dDec, -90.0, 90.0)) is not { } tip)
        {
            return new Ellipse(name, x, y, UnshapedSemiAxisPx, UnshapedSemiAxisPx, 0.0, false);
        }
        var semiMajorPx = Math.Sqrt(((tip.X - x) * (tip.X - x)) + ((tip.Y - y) * (tip.Y - y)));
        if (!double.IsFinite(pa))
        {
            return new Ellipse(name, x, y, semiMajorPx, semiMajorPx, 0.0, true);
        }
        var ratio = minor > 0 && double.IsFinite(minor) ? Math.Min(1.0, minor / major) : 1.0;
        return new Ellipse(name, x, y, semiMajorPx, semiMajorPx * ratio, Math.Atan2(tip.Y - y, tip.X - x), true);
    }

    /// <summary>Whether frame pixel (<paramref name="px"/>, <paramref name="py"/>) lies inside <paramref name="ellipse"/> grown
    /// <paramref name="scale"/> times about its centre.</summary>
    public static bool Inside(Ellipse ellipse, double px, double py, double scale = 1.0)
    {
        var (sin, cos) = Math.SinCos(ellipse.AngleRad);
        var dx = px - ellipse.X;
        var dy = py - ellipse.Y;
        var u = ((dx * cos) + (dy * sin)) / (ellipse.SemiMajorPx * scale);
        var v = ((-dx * sin) + (dy * cos)) / (ellipse.SemiMinorPx * scale);
        return (u * u) + (v * v) <= 1.0;
    }

    // The catalogued galaxies on the frame: each one's index, its sky position (RA hours, Dec degrees) and its frame pixel.
    private static IEnumerable<(CatalogIndex Index, double RA, double Dec, double X, double Y)> GalaxiesInFrame(ICelestialObjectDB db, WCS wcs, int width, int height, double reachPx)
        => CataloguedInFrame(db, wcs, width, height, reachPx, GalaxyTypes).Select(static o => (o.Index, o.RA, o.Dec, o.X, o.Y));

    /// <summary>
    /// The catalogued deep-sky objects of the <paramref name="types"/> whose position falls on the frame or within
    /// <paramref name="reachPx"/> of it, each once, with its type, its sky position (RA hours, Dec degrees) and its frame
    /// pixel: the deep sky grid walked over the frame's circumscribed circle widened by the reach, as
    /// <see cref="EllipsesInFrame"/> walks it for the galaxies and the catalogue planes (<see cref="CatalogueScene"/>) for the
    /// nebulae.
    /// </summary>
    internal static IEnumerable<(CatalogIndex Index, ObjectType Type, double RA, double Dec, double X, double Y)> CataloguedInFrame(
        ICelestialObjectDB db, WCS wcs, int width, int height, double reachPx, IReadOnlySet<ObjectType> types)
    {
        if (!wcs.HasCDMatrix || wcs.PixelToSky(width / 2.0, height / 2.0) is not { } centre)
        {
            yield break;
        }
        var radiusDeg = 0.0;
        foreach (var (cx, cy) in new[] { (0.0, 0.0), (width, 0.0), (0.0, height), (width, (double)height) })
        {
            if (wcs.PixelToSky(cx, cy) is { } corner)
            {
                radiusDeg = Math.Max(radiusDeg, CoordinateUtils.AngularSeparationDeg(centre.RA, centre.Dec, corner.RA, corner.Dec));
            }
        }
        radiusDeg += 0.1;
        if (reachPx > 0 && wcs.PixelToSky((width / 2.0) + 1.0, height / 2.0) is { } next)
        {
            radiusDeg += reachPx * CoordinateUtils.AngularSeparationDeg(centre.RA, centre.Dec, next.RA, next.Dec);
        }
        var raRadiusHours = radiusDeg / (15.0 * Math.Max(Math.Cos(double.DegreesToRadians(centre.Dec)), 0.01));
        const double raStepH = 1.0 / 15.0;
        const double decStep = 1.0;
        var grid = db.DeepSkyCoordinateGrid;
        var seen = new HashSet<CatalogIndex>();
        for (var dec = centre.Dec - radiusDeg; dec <= centre.Dec + radiusDeg + decStep; dec += decStep)
        {
            var queryDec = Math.Clamp(dec, -90.0, 90.0);
            for (var ra = centre.RA - raRadiusHours; ra <= centre.RA + raRadiusHours + raStepH; ra += raStepH)
            {
                var queryRa = ((ra % 24.0) + 24.0) % 24.0;
                foreach (var index in grid.EnumerateCell(queryRa, queryDec))
                {
                    if (!seen.Add(index)
                        || !db.TryLookupByIndex(index, out var obj)
                        || !types.Contains(obj.ObjectType)
                        || double.IsNaN(obj.RA) || double.IsNaN(obj.Dec)
                        || wcs.SkyToPixel(obj.RA, obj.Dec) is not { } pixel
                        || pixel.X < -reachPx || pixel.Y < -reachPx || pixel.X >= width + reachPx || pixel.Y >= height + reachPx)
                    {
                        continue;
                    }
                    yield return (index, obj.ObjectType, obj.RA, obj.Dec, pixel.X, pixel.Y);
                }
            }
        }
    }

    /// <summary>An image's luminance, the mean of its channels (all of them for a mono or a two-channel frame, the first three
    /// otherwise), row-major.</summary>
    public static float[] Luminance(Image image)
    {
        var count = Math.Min(3, image.ChannelCount);
        var lum = new float[image.Width * image.Height];
        for (var c = 0; c < count; c++)
        {
            var plane = image.GetChannelSpan(c);
            for (var i = 0; i < lum.Length; i++)
            {
                lum[i] += plane[i] / count;
            }
        }
        return lum;
    }

    /// <summary>
    /// A frame's pixel sigma: the MAD of neighbouring pixels' differences along every fourth row, over root two, scaled to a
    /// Gaussian's sigma. A pixel that is not finite or is exactly zero (a canvas ring) takes no part. Zero for a frame with
    /// no such pair.
    /// </summary>
    public static double PixelSigma(ReadOnlySpan<float> plane, int width, int height)
    {
        var diffs = new List<float>(((height / 4) + 1) * width);
        for (var y = 0; y < height; y += 4)
        {
            var row = plane.Slice(y * width, width);
            for (var x = 1; x < width; x++)
            {
                var a = row[x];
                var b = row[x - 1];
                if (float.IsFinite(a) && float.IsFinite(b) && a != 0f && b != 0f)
                {
                    diffs.Add(Math.Abs(a - b));
                }
            }
        }
        if (diffs.Count == 0)
        {
            return 0.0;
        }
        return 1.4826 * StatisticsHelper.NthSmallest(CollectionsMarshal.AsSpan(diffs), diffs.Count / 2) / Math.Sqrt(2.0);
    }

    /// <summary>
    /// The candidates that are nuclei on a frame's luminance <paramref name="lum"/>: the highest pixel within
    /// <see cref="SearchPx"/> of each, standing <paramref name="minPeakSigma"/> times <paramref name="pixelSigma"/> or more over
    /// the median of its annulus, whose ring at <paramref name="fwhm"/> rounded up holds <see cref="MinExtendedShare"/> of that
    /// height or more (a star does not). A candidate whose annulus leaves the frame or whose search box holds a pixel that is
    /// not finite is left out; two candidates on one peak (a galaxy catalogued twice) give one nucleus, the first's.
    /// </summary>
    public static ImmutableArray<Nucleus> Measure(ReadOnlySpan<float> lum, int width, int height, double pixelSigma, double fwhm,
        IEnumerable<Candidate> candidates, double minPeakSigma = DefaultMinPeakSigma)
    {
        var found = ImmutableArray.CreateBuilder<Nucleus>();
        if (pixelSigma <= 0)
        {
            return found.ToImmutable();
        }
        var peaks = new HashSet<(int X, int Y)>();
        var fwhmRing = Math.Clamp((int)Math.Ceiling(fwhm), 1, AnnulusInnerPx - 1);
        foreach (var candidate in candidates)
        {
            var xi = (int)Math.Round(candidate.X);
            var yi = (int)Math.Round(candidate.Y);
            if (xi - SearchPx - AnnulusOuterPx < 0 || yi - SearchPx - AnnulusOuterPx < 0
                || xi + SearchPx + AnnulusOuterPx >= width || yi + SearchPx + AnnulusOuterPx >= height)
            {
                continue;
            }
            var px = -1;
            var py = -1;
            var best = float.NegativeInfinity;
            var finite = true;
            for (var y = yi - SearchPx; y <= yi + SearchPx && finite; y++)
            {
                for (var x = xi - SearchPx; x <= xi + SearchPx; x++)
                {
                    var v = lum[(y * width) + x];
                    if (!float.IsFinite(v))
                    {
                        finite = false;
                        break;
                    }
                    if (v > best)
                    {
                        best = v;
                        px = x;
                        py = y;
                    }
                }
            }
            if (!finite || !peaks.Add((px, py)))
            {
                continue;
            }
            var rings = RingMedians(lum, lum, width, height, px, py, AnnulusOuterPx, subtract: false);
            var background = AnnulusMedian(lum, width, px, py);
            var peakHeight = best - background;
            if (peakHeight < minPeakSigma * pixelSigma)
            {
                peaks.Remove((px, py));
                continue;
            }
            var share = (rings[fwhmRing] - background) / peakHeight;
            if (share < MinExtendedShare)
            {
                peaks.Remove((px, py));
                continue;
            }
            found.Add(new Nucleus(candidate.Name, px, py, peakHeight / pixelSigma, share));
        }
        return found.ToImmutable();
    }

    /// <summary>
    /// The light <paramref name="truth"/> lacks at the nucleus at (<paramref name="x"/>, <paramref name="y"/>) against
    /// <paramref name="reference"/> (two frames of one shape, on one scale), as a <see cref="Profile"/>: per channel the
    /// median over each one pixel ring of the reference less the truth, never negative. The radius is two rings past the
    /// first whose luminance falls under <see cref="RadiusFloorSigma"/> times <paramref name="pixelSigma"/> (the reference
    /// luminance's), held to <see cref="MinRadiusPx"/> to <see cref="MaxRadiusPx"/>; the rings are tapered from half the
    /// radius to zero at it (a raised cosine), so the light put back ends inside a known radius with no step.
    /// <paramref name="putBack"/>, the profiles of the frame's nuclei already measured, are read as part of the truth: two
    /// nuclei within each other's reach (an interacting pair) would otherwise each put back the light of both, which
    /// stood 1.15 times the master's at NGC 7174 and NGC 7176 on 2026-12-07. Measure the brightest first
    /// (<see cref="MeasureProfiles"/>).
    /// </summary>
    public static Profile MeasureProfile(Image reference, Image truth, int x, int y, double pixelSigma, IReadOnlyList<Profile>? putBack = null)
    {
        if (reference.Shape != truth.Shape)
        {
            throw new ArgumentException($"the truth is {truth.Shape}, its reference {reference.Shape}", nameof(truth));
        }
        var planes = new float[truth.ChannelCount][];
        for (var c = 0; c < planes.Length; c++)
        {
            planes[c] = RingMedians(reference.GetChannelSpan(c), truth.GetChannelSpan(c), reference.Width, reference.Height, x, y, MaxRadiusPx, subtract: true,
                c, putBack);
        }
        return Tapered(x, y, planes, pixelSigma);
    }

    /// <summary>
    /// <see cref="MeasureProfile(Image, Image, int, int, double, IReadOnlyList{Profile})"/> against a truth given as
    /// row-major planes of the reference's size (a synthetic background's coarse part, <see cref="SyntheticBackground.CoarsePlane"/>).
    /// </summary>
    public static Profile MeasureProfile(Image reference, IReadOnlyList<ReadOnlyMemory<float>> truthPlanes, int x, int y, double pixelSigma,
        IReadOnlyList<Profile>? putBack = null)
    {
        if (truthPlanes.Count != reference.ChannelCount || truthPlanes.Any(p => p.Length != reference.Width * reference.Height))
        {
            throw new ArgumentException($"the truth's planes are not the reference's {reference.Shape}", nameof(truthPlanes));
        }
        var planes = new float[truthPlanes.Count][];
        for (var c = 0; c < planes.Length; c++)
        {
            planes[c] = RingMedians(reference.GetChannelSpan(c), truthPlanes[c].Span, reference.Width, reference.Height, x, y, MaxRadiusPx, subtract: true,
                c, putBack);
        }
        return Tapered(x, y, planes, pixelSigma);
    }

    /// <summary>
    /// The profiles of a frame's <paramref name="nuclei"/>, the brightest first, each measured by
    /// <paramref name="measure"/> (a <c>MeasureProfile</c> call) with the ones before it read as put back, so light two
    /// nuclei share is put back once. In the brightest-first order, each nucleus with the profile it was given.
    /// </summary>
    public static ImmutableArray<(Nucleus Nucleus, Profile Profile)> MeasureProfiles(IEnumerable<Nucleus> nuclei,
        Func<Nucleus, IReadOnlyList<Profile>, Profile> measure)
    {
        var done = new List<Profile>();
        var built = ImmutableArray.CreateBuilder<(Nucleus, Profile)>();
        foreach (var nucleus in nuclei.OrderByDescending(static n => n.PeakSigma))
        {
            var profile = measure(nucleus, done);
            done.Add(profile);
            built.Add((nucleus, profile));
        }
        return built.ToImmutable();
    }

    /// <summary>
    /// Adds the light of <paramref name="profiles"/> to the <paramref name="size"/> px cell at (<paramref name="x0"/>,
    /// <paramref name="y0"/>) whose row-major planes are <paramref name="planes"/>. At a pixel inside any profile's radius
    /// the profiles' sum there is added, held to <paramref name="deficit"/> (channel, frame x, frame y): the light the truth
    /// lacks there against the master (taken as zero where it is negative or not finite), so a truth never holds more than
    /// the master does: a round profile over a galaxy that is not round, or two profiles sharing an envelope, is cut to the
    /// master's own light. A pixel past every radius is not touched.
    /// </summary>
    public static void AddTo(IReadOnlyList<Profile> profiles, float[][] planes, int size, int x0, int y0, Func<int, int, int, float> deficit)
        => PutBack(profiles, planes.Length, x0, y0, size, size, deficit, (c, x, y, v) => planes[c][(y * size) + x] += v);

    /// <summary>
    /// A new frame: <paramref name="truth"/> with the light of <paramref name="profiles"/> put back as
    /// <see cref="AddTo"/> puts it, held to what <paramref name="reference"/> (the master, on the truth's scale) holds over
    /// the truth; a pixel that is not finite keeps its value; its channels' filters, pedestal and metadata kept. Neither
    /// frame is changed.
    /// </summary>
    public static Image WithNucleiPutBack(Image truth, IReadOnlyList<Profile> profiles, Image reference)
    {
        if (reference.Shape != truth.Shape)
        {
            throw new ArgumentException($"the truth is {truth.Shape}, its reference {reference.Shape}", nameof(reference));
        }
        var (channels, width, height) = truth.Shape;
        var planes = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            var src = truth.GetChannelSpan(c);
            var plane = new float[height, width];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    plane[y, x] = src[(y * width) + x];
                }
            }
            planes[c] = plane;
        }
        PutBack(profiles, channels, 0, 0, width, height,
            (c, x, y) => reference.GetChannelSpan(c)[(y * width) + x] - truth.GetChannelSpan(c)[(y * width) + x],
            (c, x, y, v) =>
            {
                if (float.IsFinite(planes[c][y, x]))
                {
                    planes[c][y, x] += v;
                }
            });
        var built = ImmutableArray.CreateBuilder<Channel>(channels);
        for (var c = 0; c < channels; c++)
        {
            var plane = planes[c];
            var min = float.PositiveInfinity;
            var max = float.NegativeInfinity;
            foreach (var v in plane)
            {
                if (!float.IsNaN(v))
                {
                    min = Math.Min(min, v);
                    max = Math.Max(max, v);
                }
            }
            if (float.IsPositiveInfinity(min))
            {
                min = max = 0f;
            }
            var source = truth.GetChannel(c);
            built.Add(new Channel(plane, source.Filter, min, max, source.Index));
        }
        return new Image(built.MoveToImmutable(), BitDepth.Float32, truth.Pedestal, truth.ImageMeta);
    }

    // Every pixel of the region (x0, y0, width by height, frame coordinates) inside any profile's radius, once: the profiles'
    // sum there per channel, held to the deficit, handed to add with region coordinates.
    private static void PutBack(IReadOnlyList<Profile> profiles, int channels, int x0, int y0, int width, int height,
        Func<int, int, int, float> deficit, Action<int, int, int, float> add)
    {
        var seen = new HashSet<long>();
        foreach (var p in profiles)
        {
            var r = p.RadiusPx;
            for (var y = Math.Max(y0, p.Y - r); y <= Math.Min(y0 + height - 1, p.Y + r); y++)
            {
                for (var x = Math.Max(x0, p.X - r); x <= Math.Min(x0 + width - 1, p.X + r); x++)
                {
                    if (((x - p.X) * (x - p.X)) + ((y - p.Y) * (y - p.Y)) >= r * r || !seen.Add(((long)y << 32) | (uint)x))
                    {
                        continue;
                    }
                    for (var c = 0; c < channels; c++)
                    {
                        var sum = 0f;
                        foreach (var q in profiles)
                        {
                            sum += q.ValueAt(c, Math.Sqrt(((x - q.X) * (x - q.X)) + ((y - q.Y) * (y - q.Y))));
                        }
                        var lacks = deficit(c, x, y);
                        add(c, x - x0, y - y0, Math.Min(sum, float.IsFinite(lacks) ? Math.Max(0f, lacks) : 0f));
                    }
                }
            }
        }
    }

    // The median over each one pixel ring about (cx, cy), out to maxRadius, of a (less b where subtract, b holding the
    // channel's share of every putBack profile too), over the finite pixels in the frame; a ring with none reads 0.
    private static float[] RingMedians(ReadOnlySpan<float> a, ReadOnlySpan<float> b, int width, int height, int cx, int cy, int maxRadius, bool subtract,
        int channel = 0, IReadOnlyList<Profile>? putBack = null)
    {
        var rings = new List<float>[maxRadius + 1];
        for (var k = 0; k <= maxRadius; k++)
        {
            rings[k] = [];
        }
        for (var y = Math.Max(0, cy - maxRadius); y <= Math.Min(height - 1, cy + maxRadius); y++)
        {
            for (var x = Math.Max(0, cx - maxRadius); x <= Math.Min(width - 1, cx + maxRadius); x++)
            {
                var k = (int)Math.Round(Math.Sqrt(((x - cx) * (x - cx)) + ((y - cy) * (y - cy))), MidpointRounding.AwayFromZero);
                if (k > maxRadius)
                {
                    continue;
                }
                var i = (y * width) + x;
                var v = subtract ? a[i] - b[i] : a[i];
                if (subtract && putBack is { Count: > 0 })
                {
                    foreach (var p in putBack)
                    {
                        v -= p.ValueAt(channel, Math.Sqrt(((x - p.X) * (x - p.X)) + ((y - p.Y) * (y - p.Y))));
                    }
                }
                if (float.IsFinite(v))
                {
                    rings[k].Add(v);
                }
            }
        }
        var medians = new float[maxRadius + 1];
        for (var k = 0; k <= maxRadius; k++)
        {
            if (rings[k].Count == 0)
            {
                continue;
            }
            medians[k] = StatisticsHelper.MedianFast(CollectionsMarshal.AsSpan(rings[k]));
        }
        return medians;
    }

    // The median of the luminance over the annulus about a peak.
    private static float AnnulusMedian(ReadOnlySpan<float> lum, int width, int cx, int cy)
    {
        var values = new List<float>();
        for (var y = cy - AnnulusOuterPx; y <= cy + AnnulusOuterPx; y++)
        {
            for (var x = cx - AnnulusOuterPx; x <= cx + AnnulusOuterPx; x++)
            {
                var d2 = ((x - cx) * (x - cx)) + ((y - cy) * (y - cy));
                if (d2 >= AnnulusInnerPx * AnnulusInnerPx && d2 <= AnnulusOuterPx * AnnulusOuterPx && float.IsFinite(lum[(y * width) + x]))
                {
                    values.Add(lum[(y * width) + x]);
                }
            }
        }
        if (values.Count == 0)
        {
            return 0f;
        }
        return StatisticsHelper.NthSmallest(CollectionsMarshal.AsSpan(values), values.Count / 2);
    }

    // The deficit's rings clipped at zero, the radius read off their luminance, and the taper applied.
    private static Profile Tapered(int x, int y, float[][] planes, double pixelSigma)
    {
        var channels = planes.Length;
        var lumCount = Math.Min(3, channels);
        var radius = MaxRadiusPx;
        for (var k = 1; k <= MaxRadiusPx; k++)
        {
            var lum = 0.0;
            for (var c = 0; c < lumCount; c++)
            {
                lum += Math.Max(0f, planes[c][k]) / lumCount;
            }
            if (lum < RadiusFloorSigma * pixelSigma)
            {
                radius = Math.Clamp(k + 2, MinRadiusPx, MaxRadiusPx);
                break;
            }
        }
        var rings = new float[channels][];
        var half = radius / 2.0;
        for (var c = 0; c < channels; c++)
        {
            var ring = new float[radius + 1];
            for (var k = 0; k < radius; k++)
            {
                var taper = k <= half ? 1.0 : 0.5 * (1.0 + Math.Cos(Math.PI * (k - half) / (radius - half)));
                ring[k] = (float)(Math.Max(0f, planes[c][k]) * taper);
            }
            rings[c] = ring;
        }
        return new Profile(x, y, radius, rings);
    }
}

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;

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
/// lacks, which at a nucleus is the nucleus. A bar or an arm covering less than half a ring is left as the truth has it.</para>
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
                        || !GalaxyTypes.Contains(obj.ObjectType)
                        || double.IsNaN(obj.RA) || double.IsNaN(obj.Dec)
                        || wcs.SkyToPixel(obj.RA, obj.Dec) is not { } pixel
                        || pixel.X < 0 || pixel.Y < 0 || pixel.X >= width || pixel.Y >= height)
                    {
                        continue;
                    }
                    yield return new Candidate(index.ToCanonical(), pixel.X, pixel.Y);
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
        var arr = diffs.ToArray();
        Array.Sort(arr);
        return 1.4826 * arr[arr.Length / 2] / Math.Sqrt(2.0);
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
    /// </summary>
    public static Profile MeasureProfile(Image reference, Image truth, int x, int y, double pixelSigma)
    {
        if (reference.Shape != truth.Shape)
        {
            throw new ArgumentException($"the truth is {truth.Shape}, its reference {reference.Shape}", nameof(truth));
        }
        var planes = new float[truth.ChannelCount][];
        for (var c = 0; c < planes.Length; c++)
        {
            planes[c] = RingMedians(reference.GetChannelSpan(c), truth.GetChannelSpan(c), reference.Width, reference.Height, x, y, MaxRadiusPx, subtract: true);
        }
        return Tapered(x, y, planes, pixelSigma);
    }

    /// <summary>
    /// <see cref="MeasureProfile(Image, Image, int, int, double)"/> against a truth given as row-major planes of the
    /// reference's size (a synthetic background's coarse part, <see cref="SyntheticBackground.CoarsePlane"/>).
    /// </summary>
    public static Profile MeasureProfile(Image reference, IReadOnlyList<ReadOnlyMemory<float>> truthPlanes, int x, int y, double pixelSigma)
    {
        if (truthPlanes.Count != reference.ChannelCount || truthPlanes.Any(p => p.Length != reference.Width * reference.Height))
        {
            throw new ArgumentException($"the truth's planes are not the reference's {reference.Shape}", nameof(truthPlanes));
        }
        var planes = new float[truthPlanes.Count][];
        for (var c = 0; c < planes.Length; c++)
        {
            planes[c] = RingMedians(reference.GetChannelSpan(c), truthPlanes[c].Span, reference.Width, reference.Height, x, y, MaxRadiusPx, subtract: true);
        }
        return Tapered(x, y, planes, pixelSigma);
    }

    /// <summary>
    /// Adds <paramref name="profile"/> to the <paramref name="size"/> px cell at (<paramref name="x0"/>, <paramref name="y0"/>)
    /// whose row-major planes are <paramref name="planes"/>; a pixel at or past the profile's radius is not touched.
    /// </summary>
    public static void AddTo(Profile profile, float[][] planes, int size, int x0, int y0)
    {
        var r = profile.RadiusPx;
        for (var y = Math.Max(0, profile.Y - r - y0); y <= Math.Min(size - 1, profile.Y + r - y0); y++)
        {
            for (var x = Math.Max(0, profile.X - r - x0); x <= Math.Min(size - 1, profile.X + r - x0); x++)
            {
                var d = Math.Sqrt(Math.Pow(x + x0 - profile.X, 2) + Math.Pow(y + y0 - profile.Y, 2));
                if (d >= r)
                {
                    continue;
                }
                for (var c = 0; c < planes.Length; c++)
                {
                    planes[c][(y * size) + x] += profile.ValueAt(c, d);
                }
            }
        }
    }

    /// <summary>
    /// A new frame: <paramref name="truth"/> with every profile of <paramref name="profiles"/> added (a pixel that is not
    /// finite keeps its value), its channels' filters, pedestal and metadata kept. The truth itself is not changed.
    /// </summary>
    public static Image WithNucleiPutBack(Image truth, IReadOnlyList<Profile> profiles)
    {
        var (channels, width, height) = truth.Shape;
        var built = ImmutableArray.CreateBuilder<Channel>(channels);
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
            foreach (var profile in profiles)
            {
                var r = profile.RadiusPx;
                for (var y = Math.Max(0, profile.Y - r); y <= Math.Min(height - 1, profile.Y + r); y++)
                {
                    for (var x = Math.Max(0, profile.X - r); x <= Math.Min(width - 1, profile.X + r); x++)
                    {
                        var d = Math.Sqrt(Math.Pow(x - profile.X, 2) + Math.Pow(y - profile.Y, 2));
                        if (d < r && float.IsFinite(plane[y, x]))
                        {
                            plane[y, x] += profile.ValueAt(c, d);
                        }
                    }
                }
            }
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

    // The median over each one pixel ring about (cx, cy), out to maxRadius, of a (less b where subtract), over the finite
    // pixels in the frame; a ring with none reads 0.
    private static float[] RingMedians(ReadOnlySpan<float> a, ReadOnlySpan<float> b, int width, int height, int cx, int cy, int maxRadius, bool subtract)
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
            var arr = rings[k].ToArray();
            Array.Sort(arr);
            medians[k] = (arr.Length & 1) == 1 ? arr[arr.Length / 2] : 0.5f * (arr[(arr.Length / 2) - 1] + arr[arr.Length / 2]);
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
        var arr = values.ToArray();
        Array.Sort(arr);
        return arr[arr.Length / 2];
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

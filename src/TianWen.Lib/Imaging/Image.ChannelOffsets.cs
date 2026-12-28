using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging;

/// <summary>
/// Where one colour sat against the reference colour, measured on a frame's stars: the star's light in this colour lies at
/// (reference x + <see cref="Dx"/>, reference y + <see cref="Dy"/>), in the pixels of the frame that was measured (the mosaic's
/// for a CFA mosaic, the plane's for a debayered image). NaN on both axes where the colour could not be read
/// (<see cref="IsMeasured"/> false), never zero: nothing measured is not the same fact as no offset.
/// </summary>
/// <param name="Dx">The offset along x, px.</param>
/// <param name="Dy">The offset along y, px.</param>
/// <param name="StarCount">The stars this is read off.</param>
/// <param name="SpreadX">How far ONE star alone is off <paramref name="Dx"/>, px, as a sigma: on a mosaic half a pixel for stars under 2 px wide,
/// whose light falls on one photosite or the next. What all of them together are off by is <see cref="ErrorX"/>.</param>
/// <param name="SpreadY">As <paramref name="SpreadX"/>, along y.</param>
/// <param name="Larger">By what share this colour is drawn larger than the reference (0.0012 is 0.12 %, #2916): a star that far from the frame's middle lies
/// that much further out in it. With one, the offset is the one at the middle of the stars (<see cref="ChannelOffsetsResult.StarsAt"/>).
/// 0 over fewer than <see cref="ColourMagnification.MinStars"/> stars.</param>
/// <param name="LargerError">What <paramref name="Larger"/> is off by; NaN where it was not read.</param>
/// <remarks>
/// The sign convention is <c>PlanetaryChannelShift</c>'s (its content sits at (x + Dx, y + Dy) against green), so a reading of
/// either is the other's. The two types stay apart on purpose: the planetary one is a limb fit's answer to a disk, with a
/// refusal and a reading mode of its own, and folding it into this one would change what a planetary stack reports for nothing
/// it needs.
/// </remarks>
public readonly record struct ChannelOffset(double Dx, double Dy, int StarCount, double SpreadX, double SpreadY, double Larger = 0d, double LargerError = double.NaN)
{
    /// <summary>A colour no reading could be made of, over <paramref name="starCount"/> stars.</summary>
    public static ChannelOffset Unmeasured(int starCount) => new(double.NaN, double.NaN, starCount, double.NaN, double.NaN);

    /// <summary>Whether this is a reading at all.</summary>
    public bool IsMeasured => double.IsFinite(Dx) && double.IsFinite(Dy);

    /// <summary>How far from the reference, px; NaN when not measured.</summary>
    public double Length => Math.Sqrt((Dx * Dx) + (Dy * Dy));

    /// <summary>The standard error along x, px: the spread over the square root of the stars.</summary>
    public double ErrorX => SpreadX / Math.Sqrt(Math.Max(StarCount, 1));

    /// <summary>The standard error along y, px.</summary>
    public double ErrorY => SpreadY / Math.Sqrt(Math.Max(StarCount, 1));
}

/// <summary>
/// What <see cref="Image.ChannelOffsets"/> read: each colour against <see cref="Reference"/>. The reference's own entry is
/// exactly zero over the stars that were used. A colour reads only when <see cref="Image.ChannelOffsets"/> found enough stars
/// (<see cref="ChannelOffsetOptions.MinStars"/>), and then ALL three read together; otherwise all three are
/// <see cref="ChannelOffset.Unmeasured"/>, whatever the cause (no stars, too few survived the gates, a mono image).
/// </summary>
/// <param name="Reference">The colour the others are read against.</param>
/// <param name="Red">Red's offset from the reference.</param>
/// <param name="Green">Green's offset from the reference.</param>
/// <param name="Blue">Blue's offset from the reference.</param>
/// <param name="StarsOffered">How many stars the caller's list held.</param>
/// <param name="StarsAt">The middle of the stars that were used, px: where the offsets hold when a colour is drawn larger.</param>
/// <param name="Middle">The frame's middle, px.</param>
public sealed record ChannelOffsetsResult(
    CfaChannel Reference, ChannelOffset Red, ChannelOffset Green, ChannelOffset Blue, int StarsOffered, Vector2 StarsAt = default, Vector2 Middle = default)
{
    /// <summary>The stars every colour was read on.</summary>
    public int StarsUsed => Green.StarCount;

    /// <summary>Whether the colours were read at all.</summary>
    public bool IsMeasured => Red.IsMeasured && Green.IsMeasured && Blue.IsMeasured;

    /// <summary>One colour's offset.</summary>
    public ChannelOffset this[CfaChannel channel] => channel switch
    {
        CfaChannel.Red => Red,
        CfaChannel.Green => Green,
        _ => Blue,
    };

    /// <summary>Nothing could be read, for <paramref name="starsOffered"/> offered stars on a frame with this <paramref name="middle"/>.</summary>
    public static ChannelOffsetsResult Unmeasured(CfaChannel reference, int starsOffered, Vector2 middle = default)
        => new(reference, ChannelOffset.Unmeasured(0), ChannelOffset.Unmeasured(0), ChannelOffset.Unmeasured(0), starsOffered, middle, middle);
}

/// <summary>The gates of <see cref="Image.ChannelOffsets"/>.</summary>
public sealed record ChannelOffsetOptions
{
    /// <summary>The defaults.</summary>
    public static ChannelOffsetOptions Default { get; } = new();

    /// <summary>The most stars read, the brightest first. Stars narrower than 2 px are half a pixel off each, so that it takes this many for 0.02 px.</summary>
    public int MaxStars { get; init; } = 600;

    /// <summary>Fewer stars than this read nothing: a reading off three stars is a guess.</summary>
    public int MinStars { get; init; } = 5;

    /// <summary>A star under this SNR (the detector's) is not read: in the thinner colour it is all noise.</summary>
    public float MinSnr { get; init; } = 20f;

    /// <summary>A star with a neighbour this fraction of its flux (or more) inside reach of its window is crowded, and skipped.</summary>
    public float CrowdingFluxFraction { get; init; } = 0.1f;

    /// <summary>A colour whose light lies further than this, px, off the reference at the frame's middle along an axis reads nothing. It is asked of the
    /// colour, never of a star: stars left out for what their own colour said took the reading with them (#2916). What a lens adds toward the corners is
    /// <see cref="MaxLarger"/>'s to bound, since in pixels it grows with the frame.</summary>
    public float MaxOffsetPx { get; init; } = 5f;

    /// <summary>A colour drawn larger (or smaller) than the reference by more than this share reads nothing. 0.02 is 2 %, over ten times what the widest
    /// lens measured draws red larger by (0.12 %).</summary>
    public float MaxLarger { get; init; } = 0.02f;
}

public partial class Image
{
    // The reference's centroid window: Gaussian weights of the star's own sigma, 3 sigma plus a pixel out; the background ring is the four pixels beyond.
    private const float ChannelOffsetMinSigma = 1f;
    private const float ChannelOffsetMaxSigma = 3.5f;
    private const int ChannelOffsetRingWidth = 4;
    private const int ChannelOffsetMaxRingPixels = 1024; // pi * (12 + 4 + 0.5)^2 = 855, the widest window
    private const int ChannelOffsetMaxIterations = 12;
    private const float ChannelOffsetConvergedPx = 1e-3f;
    private const float ChannelOffsetSignalSigmas = 8f;
    private const float ChannelOffsetMaxReferenceMove = 1.5f;
    private const float SaturationFraction = 0.98f;

    /// <summary>
    /// Each colour's offset from <paramref name="reference"/> (green by default) over <paramref name="stars"/>, read off the light of all of them
    /// together (<see cref="ColourSums"/>), with their count and what one of them alone is off by. Answers a single-channel Bayer
    /// mosaic (<see cref="IsCfaMosaic"/>) and a three-plane debayered image alike; any other image reads nothing. A colour is
    /// fitted by a translation and by how much larger the lens draws it (<see cref="ChannelOffset.Larger"/>): no rotation and no distortion.
    /// </summary>
    /// <param name="stars">The frame's stars, in the coordinates of THIS image (a mosaic detection's centroids are the mosaic's,
    /// as <see cref="FindStarsAsync"/> returns them; a debayered image's are the plane's).</param>
    /// <param name="reference">The colour the others are measured against.</param>
    /// <param name="options">The gates; <see cref="ChannelOffsetOptions.Default"/> when null.</param>
    /// <remarks>
    /// <para><b>On a mosaic each colour is read on its own photosites and nothing else, at their TRUE positions.</b> A red
    /// photosite sits at (even column, even row) of the cell and a blue one at (odd, odd), so a centroid taken on a sub-plane
    /// by its index carries the cell position as a half-pixel offset of its own. Here the coordinate of every sample is its
    /// position in the mosaic, so that term is never there, whatever the Bayer phase (the pattern comes from
    /// <see cref="ImageMeta.BayerOffsetX"/> / <see cref="ImageMeta.BayerOffsetY"/>, as <see cref="SplitBayerChannels"/> reads it).
    /// Green is its two diagonal phases together.</para>
    /// <para><b>The reference is read star by star, the other two over all stars at once.</b> A star's place is its centroid in the reference,
    /// Gaussian-weighted and iterated about its own answer over that colour's own background, on green's photosites in every row. Red and blue have one
    /// in every second row and column, too few for a narrow star to say where it lies; all the stars together say it. The reference is then read that way
    /// too, through each colour's own window, and it is those two that are compared: a lens draws a corner star lopsided, so its middle depends on how
    /// wide one looks, and against the star's own centroid every colour read 0.007 % smaller than it is on two real nights.</para>
    /// <para><b>A star is skipped, never repaired,</b> when it is too faint (<see cref="ChannelOffsetOptions.MinSnr"/>), too near
    /// the edge, crowded (a neighbour of <see cref="ChannelOffsetOptions.CrowdingFluxFraction"/> of its flux within reach), saturated in any colour, or
    /// has no centroid in the reference: always for what it is in the reference, <b>never for where its red or blue reads</b>. That gate, a pixel once,
    /// passed the stars whose red photosite stood on the side red leans to, and took the other colour off its place with it (#2916).</para>
    /// <para><b>A debayered image reads the offsets its demosaic LEFT, which are not the sky's.</b> Every colour demosaic here
    /// (AHD, VNG, MHC) rebuilds red and blue from green's structure (AHD as green plus a median of the colour difference), so a
    /// colour's shift is pulled toward green: a 0.28 px red shift reads about 0.22 px on an AHD frame (0.18 before its CFA gain
    /// equalisation, #1991), where the same mosaic demosaicked per colour reads 0.28. A frame's colours are therefore measured on
    /// its MOSAIC, before the demosaic;
    /// the debayered read is exact only for a demosaic that keeps the colours apart (bilinear per colour).</para>
    /// <para>Too few stars (<see cref="ChannelOffsetOptions.MinStars"/>) reads as <see cref="ChannelOffset.Unmeasured"/>:
    /// NaN, never a guess and never zero.</para>
    /// </remarks>
    public ChannelOffsetsResult ChannelOffsets(StarList stars, CfaChannel reference = CfaChannel.Green, ChannelOffsetOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stars);
        options ??= ChannelOffsetOptions.Default;
        return ChannelOffsets(stars.Count, OffsetCandidates(stars, options), reference, options, ground: null);
    }

    /// <summary>The stars a reading may take, the brightest first: bright enough, and with no other one on their ground. Nothing is asked of the pixels.</summary>
    private static List<ImagedStar> OffsetCandidates(StarList stars, ChannelOffsetOptions options)
    {
        // Every star, by x, for the crowding test; the candidates, brightest first, for the read.
        var all = stars.ToArray();
        Array.Sort(all, static (a, b) => a.XCentroid.CompareTo(b.XCentroid));
        var candidates = new List<ImagedStar>(all.Length);
        foreach (var star in all)
        {
            if (star.SNR >= options.MinSnr && float.IsFinite(star.XCentroid) && float.IsFinite(star.YCentroid) && star.Flux > 0f
                && !IsCrowded(all, star, Math.Max((2 * OffsetWindowOf(star).Radius) + ChannelOffsetRingWidth, ColourSums.Ground), options.CrowdingFluxFraction))
            {
                candidates.Add(star);
            }
        }
        candidates.Sort(static (a, b) => b.Flux.CompareTo(a.Flux));
        return candidates;
    }

    /// <summary>A star's own sigma, and the window its centroid in the reference is taken through.</summary>
    private static (float Sigma, float Window, int Radius) OffsetWindowOf(in ImagedStar star)
    {
        var sigma = (0.5f * (star.HFD + star.StarFWHM)) / 2.355f;
        var window = Math.Clamp(sigma, ChannelOffsetMinSigma, ChannelOffsetMaxSigma);
        return (sigma, window, (int)MathF.Ceiling(3f * window) + 1);
    }

    /// <summary><see cref="ChannelOffsets(StarList, CfaChannel, ChannelOffsetOptions?)"/> over the <paramref name="candidates"/> chosen for it.</summary>
    /// <param name="starsOffered">How many stars the caller's list held.</param>
    /// <param name="candidates">Of <see cref="OffsetCandidates"/>.</param>
    /// <param name="reference">The colour the others are measured against.</param>
    /// <param name="options">The gates.</param>
    /// <param name="ground">Where this image holds data round its stars only, what it holds; it says afterwards whether the reading went off it, and the answer is
    /// then none. Null for a whole frame.</param>
    private ChannelOffsetsResult ChannelOffsets(
        int starsOffered, List<ImagedStar> candidates, CfaChannel reference, ChannelOffsetOptions options, StarGround? ground)
    {
        var cfa = IsCfaMosaic;
        if (!cfa && ChannelCount != 3)
        {
            return ChannelOffsetsResult.Unmeasured(reference, starsOffered);
        }

        float[][,] planes = cfa ? [GetChannelArray(0)] : [GetChannelArray(0), GetChannelArray(1), GetChannelArray(2)];
        var pattern = cfa
            ? imageMeta.SensorType.GetBayerPatternMatrix(imageMeta.BayerOffsetX & 1, imageMeta.BayerOffsetY & 1)
            : null;
        var width = Width;
        var height = Height;
        var middle = new Vector2((width - 1) / 2f, (height - 1) / 2f);

        var (saturationLevel, saturatedPixelsAllowed) = SaturationOfStars;

        // The brightest first, over EVERY candidate until MaxStars have a place: a saturated one is skipped, not counted.
        var sites = new List<ColourSite>(Math.Min(candidates.Count, options.MaxStars));
        var (sigmas, atX, atY) = (0.0, 0.0, 0.0);
        var own = (int)reference;
        for (var i = 0; i < candidates.Count && sites.Count < options.MaxStars; i++)
        {
            if (ground is not null && !ground.HasStar(i, wanted: options.MaxStars - sites.Count))
            {
                return ChannelOffsetsResult.Unmeasured(reference, starsOffered, middle);
            }
            var star = candidates[i];
            var (sigma, window, radius) = OffsetWindowOf(star);
            if (TryCentroid(planes[cfa ? 0 : own], pattern, width, height, own, star.XCentroid, star.YCentroid, window, radius,
                    saturationLevel, saturatedPixelsAllowed, out var x, out var y)
                && !IsSaturatedInAnyColour((float)x, (float)y))
            {
                sites.Add(new ColourSite((float)x, (float)y, star.Flux));
                (sigmas, atX, atY) = (sigmas + sigma, atX + x, atY + y);
            }
        }
        if (sites.Count < options.MinStars)
        {
            return ChannelOffsetsResult.Unmeasured(reference, starsOffered, middle);
        }

        var starsAt = new Vector2((float)(atX / sites.Count), (float)(atY / sites.Count));
        var weight = ColourSums.WeightFor(sigmas / sites.Count);
        var others = OthersThan(reference);
        if (ReadColour(others[0]) is not { } first || ReadColour(others[1]) is not { } second)
        {
            return ChannelOffsetsResult.Unmeasured(reference, starsOffered, middle);
        }
        var zero = new ChannelOffset(0d, 0d, sites.Count, 0d, 0d, 0d, 0d);
        return reference switch
        {
            CfaChannel.Red => new ChannelOffsetsResult(reference, zero, first, second, starsOffered, starsAt, middle),
            CfaChannel.Green => new ChannelOffsetsResult(reference, first, zero, second, starsOffered, starsAt, middle),
            _ => new ChannelOffsetsResult(reference, first, second, zero, starsOffered, starsAt, middle),
        };

        ChannelOffset? ReadColour(CfaChannel channel)
        {
            // The reference through the very same window: its own centroid, a narrower one, finds the middle of a lopsided star elsewhere.
            if (Through(channel, weight, held: false) is not { } law || Through(reference, law.Weight, held: true) is not { } same)
            {
                return null;
            }
            var larger = law.Larger - same.Larger;
            return new ChannelOffset(law.Dx - same.Dx + (larger * (starsAt.X - middle.X)), law.Dy - same.Dy + (larger * (starsAt.Y - middle.Y)),
                Math.Min(law.Stars, same.Stars), Both(law.SpreadX, same.SpreadX), Both(law.SpreadY, same.SpreadY), larger, Both(law.LargerError, same.LargerError));

            ColourSums.Law? Through(CfaChannel colour, double weight, bool held)
                => ColourSums.Read(planes[cfa ? 0 : (int)colour], pattern, (int)colour, CollectionsMarshal.AsSpan(sites), middle, weight, held,
                    sized: sites.Count >= ColourMagnification.MinStars, options.MaxOffsetPx, options.MaxLarger, options.MinStars, ground);

            static double Both(double one, double other) => Math.Sqrt((one * one) + (other * other));
        }

        bool IsSaturatedInAnyColour(float x, float y)
        {
            for (var plane = 0; plane < planes.Length; plane++)
            {
                if (IsSaturatedAt(plane, x, y))
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// The level from which a sample of a star counts as saturated, and how many of a star's samples may reach it. A known full scale
    /// (<see cref="ImageMeta.SensorFullScaleAdu"/>) rejects one saturated photosite; without it the data's own peak stands in, and a single
    /// photosite at the peak is the brightest star, so only a flat top of two counts.
    /// </summary>
    private (float Level, int SamplesAllowed) SaturationOfStars
    {
        get
        {
            var declared = imageMeta.SensorFullScaleAdu is > 0f;
            var level = (imageMeta.SensorFullScaleAdu is { } fullScale && declared ? fullScale : MaxValue) * SaturationFraction;
            return (float.IsNaN(level) ? float.PositiveInfinity : level, declared ? 0 : 1);
        }
    }

    /// <summary>Whether a star centred at (<paramref name="x"/>, <paramref name="y"/>) is saturated, so that its light is cut off: the samples within two pixels of its centre are asked.</summary>
    internal bool IsSaturatedAt(int channel, float x, float y)
    {
        const int reach = 2;
        var (level, allowed) = SaturationOfStars;
        var plane = GetChannelSpan(channel);
        var (cx, cy) = ((int)MathF.Round(x), (int)MathF.Round(y));
        var reached = 0;
        for (var row = Math.Max(0, cy - reach); row <= Math.Min(Height - 1, cy + reach); row++)
        {
            for (var column = Math.Max(0, cx - reach); column <= Math.Min(Width - 1, cx + reach); column++)
            {
                if (plane[row * Width + column] >= level && ++reached > allowed)
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>The two colours that are not <paramref name="reference"/>, in the order red, green, blue.</summary>
    private static CfaChannel[] OthersThan(CfaChannel reference) => reference switch
    {
        CfaChannel.Red => [CfaChannel.Green, CfaChannel.Blue],
        CfaChannel.Green => [CfaChannel.Red, CfaChannel.Blue],
        _ => [CfaChannel.Red, CfaChannel.Green],
    };

    /// <summary>
    /// Whether a star at least <paramref name="fluxFraction"/> as bright as <paramref name="star"/> lies within
    /// <paramref name="reach"/> of it. <paramref name="byX"/> is sorted by x, so only the strip of x is walked.
    /// </summary>
    private static bool IsCrowded(ImagedStar[] byX, in ImagedStar star, float reach, float fluxFraction)
    {
        var lo = 0;
        var hi = byX.Length;
        var from = star.XCentroid - reach;
        while (lo < hi)
        {
            var mid = (lo + hi) >> 1;
            if (byX[mid].XCentroid < from)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        var reachSquared = reach * reach;
        for (var i = lo; i < byX.Length && byX[i].XCentroid <= star.XCentroid + reach; i++)
        {
            var other = byX[i];
            var dx = other.XCentroid - star.XCentroid;
            var dy = other.YCentroid - star.YCentroid;
            var distanceSquared = (dx * dx) + (dy * dy);
            if (distanceSquared > 1e-4f && distanceSquared <= reachSquared && other.Flux >= fluxFraction * star.Flux)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The reference colour's Gaussian-weighted centroid of the star near (<paramref name="startX"/>, <paramref name="startY"/>), on the
    /// photosites of <paramref name="colour"/> (every pixel without a <paramref name="pattern"/>), each at its position in the frame. Reads
    /// zero-based array positions. False where the star is too near the edge for its background ring, saturated, without signal above the noise,
    /// or the centroid goes further than <see cref="ChannelOffsetMaxReferenceMove"/> from the start.
    /// </summary>
    private static bool TryCentroid(float[,] plane, int[,]? pattern, int width, int height, int colour,
        float startX, float startY, float sigma, int radius, float saturationLevel, int saturatedPixelsAllowed,
        out double x, out double y)
    {
        x = double.NaN;
        y = double.NaN;
        var ringOuter = radius + ChannelOffsetRingWidth;
        var ix = (int)MathF.Round(startX);
        var iy = (int)MathF.Round(startY);
        if (ix - ringOuter < 0 || iy - ringOuter < 0 || ix + ringOuter >= width || iy + ringOuter >= height)
        {
            return false;
        }

        bool Sampled(int px, int py) => pattern is null || pattern[py & 1, px & 1] == colour;

        // The colour's own background: the median of its photosites in the ring outside the window, and the noise from the MAD.
        Span<float> ring = stackalloc float[ChannelOffsetMaxRingPixels];
        var ringCount = 0;
        var inner = (radius + 1) * (radius + 1);
        var outer = ringOuter * ringOuter;
        for (var py = iy - ringOuter; py <= iy + ringOuter; py++)
        {
            for (var px = ix - ringOuter; px <= ix + ringOuter; px++)
            {
                var d2 = ((px - ix) * (px - ix)) + ((py - iy) * (py - iy));
                if (d2 >= inner && d2 <= outer && Sampled(px, py) && !float.IsNaN(plane[py, px]) && ringCount < ChannelOffsetMaxRingPixels)
                {
                    ring[ringCount++] = plane[py, px];
                }
            }
        }

        if (ringCount < 8)
        {
            return false;
        }

        var (background, mad) = StatisticsHelper.MedianAndMad(ring[..ringCount]);
        var noise = MathF.Max(StatisticsHelper.MAD_TO_SD * mad, 1e-6f * MathF.Max(1f, MathF.Abs(background)));

        var cx = (double)startX;
        var cy = (double)startY;
        var inverseTwoSigmaSquared = 1d / (2d * sigma * sigma);
        var radiusSquared = (double)radius * radius;
        var converged = false;
        double weightSquared = 0d;
        double weightedFlux = 0d;
        for (var iteration = 0; iteration < ChannelOffsetMaxIterations; iteration++)
        {
            double sf = 0d, sx = 0d, sy = 0d, sw2 = 0d;
            var yLo = (int)Math.Floor(cy - radius);
            var yHi = (int)Math.Ceiling(cy + radius);
            var xLo = (int)Math.Floor(cx - radius);
            var xHi = (int)Math.Ceiling(cx + radius);
            for (var py = yLo; py <= yHi; py++)
            {
                for (var px = xLo; px <= xHi; px++)
                {
                    var ddx = px - cx;
                    var ddy = py - cy;
                    var d2 = (ddx * ddx) + (ddy * ddy);
                    if (d2 > radiusSquared || !Sampled(px, py))
                    {
                        continue;
                    }

                    var value = plane[py, px];
                    if (float.IsNaN(value))
                    {
                        return false;
                    }

                    var w = Math.Exp(-d2 * inverseTwoSigmaSquared);
                    var f = value - background;
                    sf += w * f;
                    sx += w * f * px;
                    sy += w * f * py;
                    sw2 += w * w;
                }
            }

            if (sf <= 0d)
            {
                return false;
            }

            var nx = sx / sf;
            var ny = sy / sf;
            var moved = Math.Sqrt(((nx - cx) * (nx - cx)) + ((ny - cy) * (ny - cy)));
            cx = nx;
            cy = ny;
            weightedFlux = sf;
            weightSquared = sw2;
            if (Math.Abs(cx - startX) > ChannelOffsetMaxReferenceMove || Math.Abs(cy - startY) > ChannelOffsetMaxReferenceMove)
            {
                return false;
            }

            if (moved < ChannelOffsetConvergedPx)
            {
                converged = true;
                break;
            }
        }

        // A centroid still walking after the budget is not a fixed point; a window with no signal over its own noise has none.
        if (!converged || weightedFlux < ChannelOffsetSignalSigmas * noise * Math.Sqrt(weightSquared))
        {
            return false;
        }

        // Saturation: a flat top has no centroid. Looked for over the window about the answer, in this colour's photosites.
        var saturated = 0;
        var sxLo = (int)Math.Floor(cx - radius);
        var sxHi = (int)Math.Ceiling(cx + radius);
        var syLo = (int)Math.Floor(cy - radius);
        var syHi = (int)Math.Ceiling(cy + radius);
        for (var py = syLo; py <= syHi; py++)
        {
            for (var px = sxLo; px <= sxHi; px++)
            {
                if (Sampled(px, py) && plane[py, px] >= saturationLevel && ++saturated > saturatedPixelsAllowed)
                {
                    return false;
                }
            }
        }

        x = cx;
        y = cy;
        return true;
    }
}

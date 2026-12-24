using System;
using System.Collections.Generic;
using System.Numerics;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging;

/// <summary>
/// Where one colour sat against the reference colour, measured on a frame's stars: the star's light in this colour lies at
/// (reference x + <see cref="Dx"/>, reference y + <see cref="Dy"/>), in the pixels of the frame that was measured (the mosaic's
/// for a CFA mosaic, the plane's for a debayered image). NaN on both axes where the colour could not be read
/// (<see cref="IsMeasured"/> false), never zero: nothing measured is not the same fact as no offset.
/// </summary>
/// <param name="Dx">Median offset along x, px.</param>
/// <param name="Dy">Median offset along y, px.</param>
/// <param name="StarCount">The stars this median is over.</param>
/// <param name="SpreadX">The stars' own scatter about <paramref name="Dx"/>, px: the MAD scaled to a Gaussian sigma. It is the
/// scatter of ONE star, not the error of the median (<see cref="ErrorX"/>).</param>
/// <param name="SpreadY">As <paramref name="SpreadX"/>, along y.</param>
/// <param name="Larger">By what share this colour is drawn larger than the reference (0.0012 is 0.12 %, #2916): a star that far from the frame's middle lies
/// that much further out in it. With one, the offset is the one at the middle of the stars (<see cref="ChannelOffsetsResult.StarsAt"/>) and the spread is about both.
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

    /// <summary>The standard error of the median along x, px: the spread over the square root of the stars, 1.2533 for a median.</summary>
    public double ErrorX => 1.2533 * SpreadX / Math.Sqrt(Math.Max(StarCount, 1));

    /// <summary>The standard error of the median along y, px.</summary>
    public double ErrorY => 1.2533 * SpreadY / Math.Sqrt(Math.Max(StarCount, 1));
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

    /// <summary>The most stars read, the brightest first: a median over a few hundred is as good as one over thousands.</summary>
    public int MaxStars { get; init; } = 300;

    /// <summary>Fewer stars than this read nothing: a median over three stars is a guess.</summary>
    public int MinStars { get; init; } = 5;

    /// <summary>A star under this SNR (the detector's) is not read: its centroid noise in the thinner colour is no use.</summary>
    public float MinSnr { get; init; } = 20f;

    /// <summary>A star with a neighbour this fraction of its flux (or more) inside reach of its window is crowded, and skipped.</summary>
    public float CrowdingFluxFraction { get; init; } = 0.1f;

    /// <summary>A colour more than this far, px, from where it is looked for is a wrong star, and the star is skipped. That is at the reference first, and
    /// where the lens draws the colour larger (#2916) beside it by what the stars nearer the middle say.</summary>
    public float MaxOffsetPx { get; init; } = 1f;
}

public partial class Image
{
    // The centroid window: Gaussian weights of the star's own sigma, 3 sigma plus a pixel out; the background ring is the four pixels beyond.
    private const float ChannelOffsetMinSigma = 1f;
    private const float ChannelOffsetMaxSigma = 3.5f;
    private const int ChannelOffsetRingWidth = 4;
    private const int ChannelOffsetMaxRingPixels = 1024; // pi * (12 + 4 + 0.5)^2 = 855, the widest window
    private const int ChannelOffsetMaxIterations = 12;
    private const float ChannelOffsetConvergedPx = 1e-3f;
    private const float ChannelOffsetSignalSigmas = 8f;
    private const float SaturationFraction = 0.98f;
    // A colour drawn larger is read again where the reading so far puts it, until that moves by less than this in the corner, px.
    private const int ChannelOffsetRounds = 4;
    private const double ChannelOffsetSettledPx = 0.05;

    /// <summary>
    /// Each colour's centroid offset from <paramref name="reference"/> (green by default) over <paramref name="stars"/>:
    /// the median over the stars that survive the gates, with their count and their scatter. Answers a single-channel Bayer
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
    /// <para><b>The centroid is Gaussian-weighted and iterated</b> about its own answer, the weight's sigma the star's (from its
    /// HFD and FWHM), after the colour's own background (the median of a ring of that colour's photosites outside the window) is
    /// subtracted. Nothing is thresholded, which would bias a thin colour toward its brightest photosite, and for a symmetric star
    /// the fixed point of the weighting is the star's centre, so a window cut off-centre does not pull the answer. A star
    /// narrower than about 2.5 px HFD is sampled too coarsely on a mosaic's stride-two photosites for that to hold.</para>
    /// <para><b>A star is skipped, never repaired,</b> when it is too faint (<see cref="ChannelOffsetOptions.MinSnr"/>), too near
    /// the edge for its ring, crowded (a neighbour of
    /// <see cref="ChannelOffsetOptions.CrowdingFluxFraction"/> of its flux within reach), saturated in any colour (a flat top
    /// has no centroid), without signal above the noise in any colour, or when a colour lands more than
    /// <see cref="ChannelOffsetOptions.MaxOffsetPx"/> from where it is looked for. All three colours must read on a star for it to count,
    /// so the three colours' counts are one number.</para>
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

        var cfa = IsCfaMosaic;
        if (!cfa && ChannelCount != 3)
        {
            return ChannelOffsetsResult.Unmeasured(reference, stars.Count);
        }

        float[][,] planes = cfa ? [GetChannelArray(0)] : [GetChannelArray(0), GetChannelArray(1), GetChannelArray(2)];
        var pattern = cfa
            ? imageMeta.SensorType.GetBayerPatternMatrix(imageMeta.BayerOffsetX & 1, imageMeta.BayerOffsetY & 1)
            : null;
        var width = Width;
        var height = Height;
        var middle = new Vector2((width - 1) / 2f, (height - 1) / 2f);

        var (saturationLevel, saturatedPixelsAllowed) = SaturationOfStars;

        // Every star, by x, for the crowding test; the candidates, brightest first, for the read.
        var all = stars.ToArray();
        Array.Sort(all, static (a, b) => a.XCentroid.CompareTo(b.XCentroid));
        var candidates = new List<ImagedStar>(all.Length);
        foreach (var star in all)
        {
            if (star.SNR >= options.MinSnr && float.IsFinite(star.XCentroid) && float.IsFinite(star.YCentroid) && star.Flux > 0f)
            {
                candidates.Add(star);
            }
        }
        candidates.Sort(static (a, b) => b.Flux.CompareTo(a.Flux));

        var wanted = Math.Min(candidates.Count, options.MaxStars);
        using var firstDx = ArrayPoolHelper.Rent<float>(Math.Max(wanted, 1));
        using var firstDy = ArrayPoolHelper.Rent<float>(Math.Max(wanted, 1));
        using var secondDx = ArrayPoolHelper.Rent<float>(Math.Max(wanted, 1));
        using var secondDy = ArrayPoolHelper.Rent<float>(Math.Max(wanted, 1));
        using var atX = ArrayPoolHelper.Rent<float>(Math.Max(wanted, 1));
        using var atY = ArrayPoolHelper.Rent<float>(Math.Max(wanted, 1));
        var others = OthersThan(reference);
        var (first, second, starsAt, used) = (default(ChannelOffset), default(ChannelOffset), middle, 0);
        for (var round = 0; round < ChannelOffsetRounds; round++)
        {
            used = Read(first, second, starsAt);
            if (used < options.MinStars)
            {
                return ChannelOffsetsResult.Unmeasured(reference, stars.Count, middle);
            }
            var before = (First: first.Larger, Second: second.Larger);
            ReadOnlySpan<float> x = atX.AsSpan(0, used);
            ReadOnlySpan<float> y = atY.AsSpan(0, used);
            starsAt = new Vector2(Mean(x), Mean(y));
            first = Summarise(x, y, starsAt, firstDx.AsSpan(0, used), firstDy.AsSpan(0, used));
            second = Summarise(x, y, starsAt, secondDx.AsSpan(0, used), secondDy.AsSpan(0, used));
            // Stars near the edge were looked for in the wrong place only where a colour goes far there, and surely.
            var goesFar = GoesFar(first) || GoesFar(second);
            if (!goesFar || Math.Max(Math.Abs(first.Larger - before.First), Math.Abs(second.Larger - before.Second)) * middle.Length() < ChannelOffsetSettledPx)
            {
                break;
            }
        }

        var zero = new ChannelOffset(0d, 0d, used, 0d, 0d, 0d, 0d);
        return reference switch
        {
            CfaChannel.Red => new ChannelOffsetsResult(reference, zero, first, second, stars.Count, starsAt, middle),
            CfaChannel.Green => new ChannelOffsetsResult(reference, first, zero, second, stars.Count, starsAt, middle),
            _ => new ChannelOffsetsResult(reference, first, second, zero, stars.Count, starsAt, middle),
        };

        bool GoesFar(ChannelOffset offset)
            => Math.Abs(offset.Larger) > 3 * offset.LargerError && offset.Length + (Math.Abs(offset.Larger) * middle.Length()) > 0.5 * options.MaxOffsetPx;

        // Reads the stars into the buffers, each colour looked for where the reading so far puts it, and says how many.
        int Read(ChannelOffset firstSoFar, ChannelOffset secondSoFar, Vector2 at)
        {
            var used = 0;
            // Hoisted out of the star loop (CA2014: a stackalloc in a loop grows the stack every pass).
            Span<double> dx = stackalloc double[2];
            Span<double> dy = stackalloc double[2];

            // The brightest first, over EVERY candidate until MaxStars have read: a crowded or saturated one is skipped, not counted.
            foreach (var star in candidates)
            {
                if (used >= options.MaxStars)
                {
                    break;
                }

                var sigma = Math.Clamp((0.5f * (star.HFD + star.StarFWHM)) / 2.355f, ChannelOffsetMinSigma, ChannelOffsetMaxSigma);
                var radius = (int)MathF.Ceiling(3f * sigma) + 1;
                if (IsCrowded(all, star, 2 * radius + ChannelOffsetRingWidth, options.CrowdingFluxFraction))
                {
                    continue;
                }

                var refChannel = (int)reference;
                if (!TryCentroid(planes, pattern, width, height, cfa ? 0 : refChannel, cfa ? refChannel : -1, star.XCentroid, star.YCentroid, sigma, radius,
                        maxExcursion: 1.5f, saturationLevel, saturatedPixelsAllowed, out var refX, out var refY))
                {
                    continue;
                }

                var ok = true;
                for (var i = 0; i < 2 && ok; i++)
                {
                    var channel = (int)others[i];
                    var soFar = i == 0 ? firstSoFar : secondSoFar;
                    var (startX, startY) = (refX + soFar.Dx + (soFar.Larger * (refX - at.X)), refY + soFar.Dy + (soFar.Larger * (refY - at.Y)));
                    ok = TryCentroid(planes, pattern, width, height, cfa ? 0 : channel, cfa ? channel : -1, (float)startX, (float)startY, sigma, radius,
                        maxExcursion: options.MaxOffsetPx, saturationLevel, saturatedPixelsAllowed, out var x, out var y);
                    dx[i] = x - refX;
                    dy[i] = y - refY;
                }

                if (!ok)
                {
                    continue;
                }

                firstDx[used] = (float)dx[0];
                firstDy[used] = (float)dy[0];
                secondDx[used] = (float)dx[1];
                secondDy[used] = (float)dy[1];
                atX[used] = (float)refX;
                atY[used] = (float)refY;
                used++;
            }
            return used;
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

    // The middle offset of a colour's stars, and by what share it is drawn larger, which is taken off them first. The offsets are used up.
    private static ChannelOffset Summarise(ReadOnlySpan<float> x, ReadOnlySpan<float> y, Vector2 at, Span<float> dx, Span<float> dy)
    {
        var count = dx.Length;
        var larger = ColourMagnification.Fit(x, y, dx, dy);
        if (larger != 0f)
        {
            for (var i = 0; i < count; i++)
            {
                dx[i] -= larger * (x[i] - at.X);
                dy[i] -= larger * (y[i] - at.Y);
            }
        }
        var (mx, madX) = StatisticsHelper.MedianAndMad(dx);
        var (my, madY) = StatisticsHelper.MedianAndMad(dy);
        var (spreadX, spreadY) = (StatisticsHelper.MAD_TO_SD * madX, StatisticsHelper.MAD_TO_SD * madY);
        return new ChannelOffset(mx, my, count, spreadX, spreadY, larger, ColourMagnification.ErrorOf(x, y, at, spreadX, spreadY));
    }

    private static float Mean(ReadOnlySpan<float> values)
    {
        var sum = 0.0;
        foreach (var value in values)
        {
            sum += value;
        }
        return (float)(sum / values.Length);
    }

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
    /// One colour's Gaussian-weighted centroid of the star near (<paramref name="startX"/>, <paramref name="startY"/>), on the
    /// photosites of <paramref name="colour"/> (every pixel when it is -1), each at its position in the frame. Reads zero-based array
    /// positions. False where the star is too near the edge for its background ring, saturated, without signal above the noise,
    /// or the centroid leaves <paramref name="maxExcursion"/> from the start.
    /// </summary>
    private static bool TryCentroid(float[][,] planes, int[,]? pattern, int width, int height, int planeIndex, int colour,
        float startX, float startY, float sigma, int radius, float maxExcursion, float saturationLevel, int saturatedPixelsAllowed,
        out double x, out double y)
    {
        x = double.NaN;
        y = double.NaN;
        var plane = planes[planeIndex];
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
            if (Math.Abs(cx - startX) > maxExcursion || Math.Abs(cy - startY) > maxExcursion)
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

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging;

/// <summary>
/// The continuum taken out of a narrowband master: a line filter passes a slice of every star's broadband light, so an
/// "Ha" master is the line PLUS that continuum, and added to a colour image as it is it doubles the stars and adds no
/// emission. Subtracting a scaled broadband master on the same grid (<see cref="MasterAlignment"/>) leaves the line:
/// <c>line - k (continuum - median continuum)</c>, which keeps the line's own background (docs/plans/narrowband-colour.md,
/// phase 0, technique E; #874).
/// </summary>
/// <remarks>
/// <para><b>The scale is the flattest residual, solved exactly.</b> Siril's <c>ContinuumSubtraction.py</c> sweeps
/// <c>k</c> and fits a smooth V to the mean absolute deviation of the residual, because the right <c>k</c> cancels every
/// star and so leaves the flattest image. That objective is an L1 fit through one scale, <c>sum |c_i - k d_i|</c> over
/// the two planes taken about their backgrounds, whose minimiser is the weighted median of <c>c_i / d_i</c> by
/// <c>|d_i|</c> (<see cref="StatisticsHelper.WeightedMedian"/>). Line emission the continuum lacks is an outlier to an L1
/// fit, which is why the flattest residual is not pulled by the nebula it is meant to keep. It is read only where the
/// continuum stands out of its noise, with an offset fitted rather than assumed (<see cref="FlattestResidualScale"/> says
/// why each), so it is solved as a least-absolute-deviation line rather than read as one weighted median.</para>
/// <para><b>The stars give a second opinion</b> (<see cref="PhotometricScale"/>, PixInsight's method): the median ratio
/// of each star's flux in the line to its flux in the continuum. It needs both masters' stars at one width, since a star's
/// flux is a fixed-aperture sum that falls as its PSF widens; if the two disagree materially, the pairing or the PSFs
/// are the suspect, not the subtraction.</para>
/// <para><b>Every colour has a scale of its own, against the colour that holds its light</b> (<see cref="ContinuumChannel"/>). Through a colour
/// camera's line filter hydrogen's window lies in red and oxygen's in green and blue, and what part of each broadband colour passes such a window
/// differs from colour to colour.</para>
/// </remarks>
public static class ContinuumSubtractor
{
    /// <summary>The flattest residual's scale; the pixels it was read over (where the continuum stands out); the residual's
    /// and the line's own mean absolute deviation about their medians over those pixels.</summary>
    public readonly record struct Scale(double K, long Pixels, double ResidualAad, double LineAad);

    /// <summary>How far above its background, in its own noise, a continuum pixel must stand to carry the fit.</summary>
    public const double DefaultSignificance = 5.0;

    /// <summary>
    /// The channel of <paramref name="continuum"/> that holds the light of <paramref name="line"/>'s channel <paramref name="lineChannel"/>: the one
    /// plane of a mono continuum, the same colour of a colour line picture, and for a mono line the colour its filter's line falls into, red for
    /// H-alpha and SII, green for OIII, blue for H-beta. The line is the filter's own, else the one named in the text of a filter nothing else
    /// recognises ("Antlia 3nm Ha"). -1 for a mono line whose filter names no such line, or lines of different colours: which colour of a colour
    /// continuum it is read from is then not to be known.
    /// </summary>
    public static int ContinuumChannel(Image line, int lineChannel, Image continuum)
    {
        if (continuum.ChannelCount == 1)
        {
            return 0;
        }
        if (line.ChannelCount > 1)
        {
            return Math.Min(lineChannel, continuum.ChannelCount - 1);
        }
        var filter = line.ImageMeta.Filter;
        if (ColourOf(filter.Bandpass) is var known and >= 0)
        {
            return known;
        }
        return filter.IsUnknown && filter.RawName is { } text ? ColourNamedIn(text) : -1;
    }

    private static int ColourOf(Bandpass bandpass) => bandpass switch
    {
        Bandpass.Ha or Bandpass.SII => 0,
        Bandpass.OIII => 1,
        Bandpass.Hb => 2,
        _ => -1,
    };

    private static readonly char[] s_wordSeparators = [' ', '\t', '_', '-', ',', ';', '/', '(', ')', '[', ']', '+', '&', '|'];

    // The one colour every line named in a descriptive filter name falls into, else -1. Each word is asked of Filter.FromName, and so is
    // each pair of neighbours ("H alpha", "O III"); a hyphen parts words as a space does ("Ha-3nm"), and a width ("3nm", also glued as in "Ha3nm") is no part of a name.
    private static int ColourNamedIn(string text)
    {
        var words = Regex.Replace(text, @"\d+(?:[.,]\d+)?\s*nm", " ", RegexOptions.IgnoreCase)
            .Split(s_wordSeparators, StringSplitOptions.RemoveEmptyEntries);
        var colour = -1;
        for (var i = 0; i < words.Length; i++)
        {
            var found = ColourOf(Filter.FromName(words[i]).Bandpass);
            if (found < 0 && i + 1 < words.Length)
            {
                found = ColourOf(Filter.FromName(words[i] + " " + words[i + 1]).Bandpass);
            }
            if (found < 0)
            {
                continue;
            }
            if (colour >= 0 && colour != found)
            {
                return -1;
            }
            colour = found;
        }
        return colour;
    }

    /// <summary>What is said of a mono line whose colour <see cref="ContinuumChannel"/> cannot tell, with the filter's text as the file states it, or a recognised filter's display name.</summary>
    public static string UnknownColourRefusal(Image line)
    {
        var filter = line.ImageMeta.Filter;
        // A recognised filter keeps no text of its own, and its identity key is a code name ("HydrogenAlphaOxygenIII").
        var named = filter.IsUnknown || filter.IdentityKey.Length == 0 ? filter.IdentityKey : filter.DisplayName;
        named = named.Length > 0 ? named : "none";
        return $"the continuum is a colour picture, and the line master's filter ('{named}') does not say in which of its colours the line lies. "
            + "Name the filter on the line master (Ha, SII, OIII or Hb), or give that one colour as a mono picture.";
    }

    /// <summary>
    /// The <c>k</c> leaving <c>line - k continuum</c> flattest (least absolute deviation, with an offset of its own), over
    /// the pixels where the continuum stands <paramref name="significance"/> of its noise above its median: its stars and
    /// its continuum nebulosity. The two must be on one grid.
    /// </summary>
    /// <remarks>
    /// <para><b>Only where the continuum is signal, or the background's noise pulls the scale to zero.</b> Over every pixel,
    /// as Siril takes it, most pixels are background, where both planes are noise alone and their ratio is centred on zero:
    /// an errors-in-variables fit, attenuated. On a fixture whose true scale was 0.08 the whole frame read 0.0724 while the
    /// stars read 0.0799.</para>
    /// <para><b>With an offset of its own, never one assumed.</b> Taken about each plane's median instead, the scale read
    /// 0.0669: a nebula that fills much of the frame lifts the median it is measured from. So the fit is
    /// <c>min over k and b of sum |line - k continuum - b|</c>. For a given <c>k</c> the best <c>b</c> is the residual's
    /// median, and what remains is convex in <c>k</c>, so a bracket and a golden-section search find it exactly.</para>
    /// <para>The noise is read from neighbouring pixels' differences, which a smooth nebula does not reach.</para>
    /// </remarks>
    public static Scale FlattestResidualScale(
        Image line, Image continuum, int lineChannel = 0, int continuumChannel = 0, double significance = DefaultSignificance)
    {
        RequireOneGrid(line, continuum);
        var x = line.GetChannelSpan(lineChannel);
        var y = continuum.GetChannelSpan(continuumChannel);
        var continuumMedian = PixelNoise.FiniteMedian(y);
        var threshold = significance * PixelNoise.FromNeighbours(y, line.Width);
        if (!double.IsFinite(continuumMedian) || !double.IsFinite(threshold))
        {
            return new Scale(double.NaN, 0, double.NaN, double.NaN);
        }

        var lines = new List<float>();
        var continua = new List<float>();
        for (var i = 0; i < x.Length; i++)
        {
            if (float.IsFinite(x[i]) && float.IsFinite(y[i]) && y[i] - continuumMedian > threshold)
            {
                lines.Add(x[i]);
                continua.Add(y[i]);
            }
        }
        if (lines.Count < 3)
        {
            return new Scale(double.NaN, lines.Count, double.NaN, double.NaN);
        }
        var xs = lines.ToArray();
        var ys = continua.ToArray();

        // A start from the ratios about the medians; the search itself is the shared least-absolute-deviation line.
        var lineMedian = PixelNoise.FiniteMedian(x);
        var ratios = new float[xs.Length];
        var weights = new float[xs.Length];
        for (var i = 0; i < xs.Length; i++)
        {
            var d = ys[i] - continuumMedian;
            ratios[i] = (float)((xs[i] - lineMedian) / d);
            weights[i] = (float)d;
        }
        var start = (double)StatisticsHelper.WeightedMedian(ratios, weights);
        var fit = LeastAbsoluteDeviation.Fit(ys, xs, double.IsFinite(start) ? start : 0);

        var scratch = new float[xs.Length];
        for (var i = 0; i < xs.Length; i++)
        {
            scratch[i] = xs[i];
        }
        var xMedian = StatisticsHelper.MedianFast(scratch);
        double lineAad = 0;
        foreach (var v in xs)
        {
            lineAad += Math.Abs(v - xMedian);
        }
        return new Scale(fit.Slope, xs.Length, fit.MeanAbsoluteDeviation, lineAad / xs.Length);
    }

    /// <summary>
    /// The median of each star's line flux over its continuum flux, for stars found in both within
    /// <paramref name="matchRadiusPx"/> of each other (the masters on one grid), and the spread of those ratios (their
    /// interquartile range over the median). NaN with fewer than three matched stars.
    /// </summary>
    public static (double K, int Stars, double Spread) PhotometricScale(StarList line, StarList continuum, float matchRadiusPx = 1.5f)
    {
        var reference = new List<ImagedStar>(continuum.Count);
        foreach (var star in continuum)
        {
            if (star.Flux > 0)
            {
                reference.Add(star);
            }
        }
        var ratios = new List<float>();
        var radiusSquared = matchRadiusPx * matchRadiusPx;
        foreach (var star in line)
        {
            if (star.Flux <= 0)
            {
                continue;
            }
            var best = -1;
            var bestDistance = radiusSquared;
            for (var j = 0; j < reference.Count; j++)
            {
                var dx = reference[j].XCentroid - star.XCentroid;
                var dy = reference[j].YCentroid - star.YCentroid;
                var distance = (dx * dx) + (dy * dy);
                if (distance <= bestDistance)
                {
                    bestDistance = distance;
                    best = j;
                }
            }
            if (best >= 0)
            {
                ratios.Add(star.Flux / reference[best].Flux);
            }
        }
        if (ratios.Count < 3)
        {
            return (double.NaN, ratios.Count, double.NaN);
        }
        var values = ratios.ToArray();
        var median = StatisticsHelper.NthSmallest(values.AsSpan(), values.Length / 2);
        var lower = StatisticsHelper.NthSmallest(values.AsSpan(), values.Length / 4);
        var upper = StatisticsHelper.NthSmallest(values.AsSpan(), (3 * values.Length) / 4);
        return (median, ratios.Count, (upper - lower) / median);
    }

    /// <summary>
    /// <c>line - k (continuum - median continuum)</c> with one <paramref name="k"/> for every channel of <paramref name="line"/>, as
    /// <see cref="Subtract(Image, Image, ReadOnlySpan{double})"/> does it with one for each.
    /// </summary>
    public static Image Subtract(Image line, Image continuum, double k)
    {
        Span<double> scales = stackalloc double[line.ChannelCount];
        scales.Fill(k);
        return Subtract(line, continuum, scales);
    }

    /// <summary>
    /// <c>line - k (continuum - median continuum)</c> per channel, NaN where either is absent: the line with its own
    /// background, on <paramref name="line"/>'s scale and metadata. Which channel of the continuum serves which of the line:
    /// <see cref="ContinuumChannel"/>.
    /// </summary>
    /// <param name="line">The line picture.</param>
    /// <param name="continuum">The broadband picture, on the same grid.</param>
    /// <param name="scales">A <c>k</c> for each channel of <paramref name="line"/>.</param>
    public static Image Subtract(Image line, Image continuum, ReadOnlySpan<double> scales)
    {
        RequireOneGrid(line, continuum);
        var (channels, width, height) = line.Shape;
        if (scales.Length != channels)
        {
            throw new ArgumentException($"the line picture has {channels} channel(s) and {scales.Length} scale(s) were given", nameof(scales));
        }
        var planes = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            if (ContinuumChannel(line, c, continuum) is not (>= 0 and var held))
            {
                throw new ArgumentException(UnknownColourRefusal(line), nameof(line));
            }
            var k = scales[c];
            var x = line.GetChannelSpan(c);
            var y = continuum.GetChannelSpan(held);
            var finite = new float[y.Length];
            var n = 0;
            foreach (var v in y)
            {
                if (float.IsFinite(v))
                {
                    finite[n++] = v;
                }
            }
            var median = n > 0 ? StatisticsHelper.MedianFast(finite.AsSpan(0, n)) : 0f;
            var plane = new float[height, width];
            for (var py = 0; py < height; py++)
            {
                var row = py * width;
                for (var px = 0; px < width; px++)
                {
                    var a = x[row + px];
                    var b = y[row + px];
                    plane[py, px] = float.IsFinite(a) && float.IsFinite(b) ? (float)(a - (k * (b - median))) : float.NaN;
                }
            }
            planes[c] = plane;
        }
        return new Image(planes, BitDepth.Float32, line.MaxValue, line.MinValue, line.Pedestal, line.ImageMeta with { StackSection = null }); // two stacks, two areas
    }

    private static void RequireOneGrid(Image line, Image continuum)
    {
        if (line.Width != continuum.Width || line.Height != continuum.Height)
        {
            throw new ArgumentException(
                $"the line master is {line.Width}x{line.Height} and the continuum {continuum.Width}x{continuum.Height}: "
                + "put them on one grid first (MasterAlignment, tianwen image align)", nameof(continuum));
        }
    }
}

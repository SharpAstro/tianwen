using System;
using System.Collections.Generic;
using System.Linq;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// R16 (#2713, docs/plans/star-remover-training.md, "R16: the catalogue as input planes"): a master's photometric zero point
/// against the embedded catalogue, so a star the exporter draws gets the magnitude a catalogue would carry it at
/// (<see cref="CatalogueEntries"/>). <c>V = ZeroPoint - 2.5 log10(F)</c>, with <c>F</c> a star's luminance flux on the
/// master's unit scale inside <see cref="ApertureFwhm"/> FWHM, read the same way for the master's catalogued stars
/// (<see cref="Measure"/>) and for a drawn star's profile (<see cref="ApertureFlux"/>).
/// </summary>
public static class CatalogueZeroPoint
{
    /// <summary>The catalogued stars a zero point is read over, in V: bright enough to stand well over the noise, faint
    /// enough to be unsaturated on most masters.</summary>
    public const double MinMagnitude = 6.0, MaxMagnitude = 10.5;

    /// <summary>Under this many calibration stars a master has no zero point, and its synthetic cells get the blank scene.</summary>
    public const int MinStars = 20;

    /// <summary>The aperture's radius, and the sky annulus's inner and outer radii, in FWHM.</summary>
    public const double ApertureFwhm = 2.5, AnnulusInnerFwhm = 4.0, AnnulusOuterFwhm = 6.0;

    /// <summary>A calibration star has no other catalogued star within this many FWHM.</summary>
    public const double IsolationFwhm = 4.0;

    /// <summary>A calibration star's brightest pixel in every channel stays under this share of the channel's brightest
    /// pixel on the frame (the frame's clip, where its stars saturate).</summary>
    public const double UnsaturatedShare = 0.9;

    /// <summary>A master's zero point: the median over <paramref name="Stars"/> calibration stars, and their scatter (1.4826
    /// times the median absolute deviation), in magnitudes.</summary>
    public sealed record Result(double ZeroPoint, int Stars, double Scatter);

    /// <summary>
    /// The zero point of <paramref name="image"/> (its pixels times <paramref name="unitScale"/> are the unit scale its drawn
    /// stars' amplitudes are on) against the catalogued <paramref name="stars"/> placed on it: the median of
    /// <c>V + 2.5 log10(F)</c> over the stars of <see cref="MinMagnitude"/> to <see cref="MaxMagnitude"/> that are isolated,
    /// unsaturated and wholly on the frame, <c>F</c> the luminance (<see cref="GalaxyNuclei.Luminance"/>) summed inside
    /// <see cref="ApertureFwhm"/> FWHM less the median sky of the <see cref="AnnulusInnerFwhm"/> to <see cref="AnnulusOuterFwhm"/>
    /// FWHM annulus. Null under <see cref="MinStars"/> such stars.
    /// </summary>
    public static Result? Measure(Image image, double unitScale, IReadOnlyList<FrameStar> stars, double fwhmPx, BitMatrix? absent = null)
    {
        var (channels, width, height) = image.Shape;
        if (!(fwhmPx > 0) || !(unitScale > 0) || stars.Count == 0)
        {
            return null;
        }
        var lum = GalaxyNuclei.Luminance(image);
        var clips = new float[Math.Min(3, channels)];
        for (var c = 0; c < clips.Length; c++)
        {
            var max = float.MinValue;
            foreach (var v in image.GetChannelSpan(c))
            {
                if (float.IsFinite(v) && v > max)
                {
                    max = v;
                }
            }
            clips[c] = max;
        }
        var aperture = ApertureFwhm * fwhmPx;
        var inner = AnnulusInnerFwhm * fwhmPx;
        var outer = AnnulusOuterFwhm * fwhmPx;
        var isolation = IsolationFwhm * fwhmPx;
        var reach = (int)Math.Ceiling(outer) + 1;
        var readings = new List<double>();
        var sky = new List<float>();
        for (var k = 0; k < stars.Count; k++)
        {
            var star = stars[k];
            if (!(star.Magnitude >= MinMagnitude && star.Magnitude <= MaxMagnitude))
            {
                continue;
            }
            var cx = (int)Math.Round(star.X);
            var cy = (int)Math.Round(star.Y);
            if (cx - reach < 0 || cy - reach < 0 || cx + reach >= width || cy + reach >= height)
            {
                continue;
            }
            var isolated = true;
            for (var o = 0; o < stars.Count && isolated; o++)
            {
                if (o != k && Math.Abs(stars[o].X - star.X) < isolation && Math.Abs(stars[o].Y - star.Y) < isolation
                    && Math.Pow(stars[o].X - star.X, 2) + Math.Pow(stars[o].Y - star.Y, 2) < isolation * isolation)
                {
                    isolated = false;
                }
            }
            if (!isolated)
            {
                continue;
            }
            sky.Clear();
            double sum = 0;
            var count = 0;
            var usable = true;
            for (var y = cy - reach; y <= cy + reach && usable; y++)
            {
                for (var x = cx - reach; x <= cx + reach; x++)
                {
                    var r = Math.Sqrt(Math.Pow(x - star.X, 2) + Math.Pow(y - star.Y, 2));
                    if (r >= outer)
                    {
                        continue;
                    }
                    var i = (y * width) + x;
                    if ((absent is { } ring && ring[y, x]) || !float.IsFinite(lum[i]))
                    {
                        usable = false;
                        break;
                    }
                    if (r < aperture)
                    {
                        sum += lum[i];
                        count++;
                        for (var c = 0; c < clips.Length; c++)
                        {
                            if (image.GetChannelSpan(c)[i] >= UnsaturatedShare * clips[c])
                            {
                                usable = false;
                            }
                        }
                    }
                    else if (r >= inner)
                    {
                        sky.Add(lum[i]);
                    }
                }
            }
            if (!usable || count == 0 || sky.Count == 0)
            {
                continue;
            }
            sky.Sort();
            var flux = (sum - (count * (double)sky[sky.Count / 2])) * unitScale;
            if (flux > 0)
            {
                readings.Add(star.Magnitude + (2.5 * Math.Log10(flux)));
            }
        }
        if (readings.Count < MinStars)
        {
            return null;
        }
        readings.Sort();
        var median = readings[readings.Count / 2];
        var deviations = readings.Select(r => Math.Abs(r - median)).Order().ToList();
        return new Result(median, readings.Count, 1.4826 * deviations[deviations.Count / 2]);
    }

    /// <summary>
    /// A drawn star's luminance flux on the unit scale inside <paramref name="apertureRadiusPx"/>, as <see cref="Measure"/>
    /// reads a real one: per channel its amplitude times its round profile's integral to the aperture (the core with its wing
    /// gain, a radial Simpson's rule over 256 steps), the mean over the first three channels. A saturated star's is its
    /// unclipped profile's. A profile's halo table and outer halo are left out: inside the aperture they hold a few percent
    /// of the light, under the zero point's own scatter.
    /// </summary>
    public static double ApertureFlux(InjectedStar star, double apertureRadiusPx)
    {
        var channels = Math.Min(3, Math.Min(star.Amplitudes.Length, star.Profiles.Length));
        if (channels == 0 || !(apertureRadiusPx > 0))
        {
            return 0;
        }
        double sum = 0;
        for (var c = 0; c < channels; c++)
        {
            var profile = star.Profiles[c] with { AxisRatio = 1.0 };
            const int steps = 256;
            var h = apertureRadiusPx / steps;
            double integral = 0;
            for (var s = 0; s <= steps; s++)
            {
                var r = s * h;
                var weight = s == 0 || s == steps ? 1 : (s % 2 == 1 ? 4 : 2);
                integral += weight * 2.0 * Math.PI * r * profile.At(r, 0);
            }
            sum += star.Amplitudes[c] * integral * h / 3.0;
        }
        return sum / channels;
    }
}

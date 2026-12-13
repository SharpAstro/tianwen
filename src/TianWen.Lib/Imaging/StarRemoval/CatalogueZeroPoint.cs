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

    /// <summary>A clipped star's wing fit (<see cref="WingFlux"/>): the Moffat beta of the profile fitted, the inner radius of
    /// the pixels fitted in FWHM, and the fewest unclipped pixels a fit is made on.</summary>
    public const double WingBeta = 2.7, WingInnerFwhm = 1.0;

    /// <summary>The fewest unclipped wing pixels a clipped star's flux is fitted on.</summary>
    public const int MinWingPixels = 24;

    /// <summary>The most a wing fit may leave unexplained: the root mean square of its residual over the root mean square of the
    /// fitted profile on the same pixels. A neighbour, a nebula knot or a ragged halo breaks the round profile and is refused;
    /// measured on the five ZS61 / ASI585 masters, 1.0 keeps 41 of 50 Tarantula stars and brings its scatter from 0.377 to 0.228.</summary>
    public const double WingMaxMisfit = 1.0;

    /// <summary>A master's zero point: the median over <paramref name="Stars"/> calibration stars, and their scatter (1.4826
    /// times the median absolute deviation), in magnitudes. The scatter is the spread among the stars read; it does not show a
    /// bias they share. A zero point read from clipped stars' wings (<see cref="Tally.FromWings"/>) is only as right as the
    /// assumed profile (<see cref="WingBeta"/>): a field whose true wings are heavier or lighter reads every star the same
    /// amount off, with an unchanged scatter (the test <c>AWingReadIsAsRightAsItsAssumedProfileAndItsScatterDoesNotShowIt</c>
    /// measures the size of it).</summary>
    public sealed record Result(double ZeroPoint, int Stars, double Scatter);

    /// <summary>
    /// What each of <see cref="Measure"/>'s tests removed, each listed star counted once by the first test that removes it,
    /// in the order <see cref="MeasureWithTally"/> tests them. <paramref name="Listed"/> is every star handed in; the rest
    /// are the stars removed by that test, and <paramref name="Read"/> the stars read (the median's sample).
    /// <paramref name="NoAperture"/> is the empty aperture or annulus, which a frame wholly on the image never has.
    /// </summary>
    public sealed record Tally(int Listed, int OutsideMagnitude, int NearEdge, int Crowded, int AbsentOrNonFinite, int Saturated, int NoAperture, int FluxNotPositive, int Read, int FromWings = 0)
    {
        /// <summary>The tally of a read that never got to the stars (no FWHM, no unit scale, no stars listed).</summary>
        public static Tally Empty(int listed) => new(listed, 0, 0, 0, 0, 0, 0, 0, 0);

        /// <summary>One line: the listed stars and what each test removed.</summary>
        public override string ToString() => FormattableString.Invariant(
            $"listed {Listed}: outside V {MinMagnitude:0.#} to {MaxMagnitude:0.#} {OutsideMagnitude}, near edge {NearEdge}, crowded {Crowded}, absent or non-finite {AbsentOrNonFinite}, saturated {Saturated}, no aperture {NoAperture}, flux not positive {FluxNotPositive}, read {Read}{(FromWings > 0 ? $" (of them {FromWings} clipped stars, from their wings)" : "")}");
    }

    /// <summary>
    /// The zero point of <paramref name="image"/> (its pixels times <paramref name="unitScale"/> are the unit scale its drawn
    /// stars' amplitudes are on) against the catalogued <paramref name="stars"/> placed on it: the median of
    /// <c>V + 2.5 log10(F)</c> over the stars of <see cref="MinMagnitude"/> to <see cref="MaxMagnitude"/> that are isolated,
    /// unsaturated and wholly on the frame, <c>F</c> the luminance (<see cref="GalaxyNuclei.Luminance"/>) summed inside
    /// <see cref="ApertureFwhm"/> FWHM less the median sky of the <see cref="AnnulusInnerFwhm"/> to <see cref="AnnulusOuterFwhm"/>
    /// FWHM annulus. Null under <see cref="MinStars"/> such stars.
    /// </summary>
    public static Result? Measure(Image image, double unitScale, IReadOnlyList<FrameStar> stars, double fwhmPx, BitMatrix? absent = null)
        => MeasureWithTally(image, unitScale, stars, fwhmPx, absent).Result;

    /// <summary><see cref="Measure"/>, with the <see cref="Tally"/> of what each of its tests removed. The same stars are read
    /// and the same value returned; the tally only counts.</summary>
    public static (Result? Result, Tally Tally) MeasureWithTally(Image image, double unitScale, IReadOnlyList<FrameStar> stars, double fwhmPx, BitMatrix? absent = null)
    {
        if (!(fwhmPx > 0) || !(unitScale > 0) || stars.Count == 0)
        {
            return (null, Tally.Empty(stars.Count));
        }
        var lum = GalaxyNuclei.Luminance(image);
        var clips = ChannelMaxima(image);
        // The calibration stars that stay under the clip are the rule; only a frame whose whole window clips (a long exposure
        // through a large aperture, #2740) reads the clipped ones as well, each from its unclipped wings.
        var first = Pass(image, lum, clips, unitScale, stars, fwhmPx, absent, recoverClipped: false);
        if (first.Readings.Count >= MinStars)
        {
            return (Summarise(first.Readings), first.Tally);
        }
        var second = Pass(image, lum, clips, unitScale, stars, fwhmPx, absent, recoverClipped: true);
        return second.Readings.Count >= MinStars ? (Summarise(second.Readings), second.Tally) : (null, first.Tally);
    }

    private static Result Summarise(List<double> readings)
    {
        readings.Sort();
        var median = readings[readings.Count / 2];
        var deviations = readings.Select(r => Math.Abs(r - median)).Order().ToList();
        return new Result(median, readings.Count, 1.4826 * deviations[deviations.Count / 2]);
    }

    private static (List<double> Readings, Tally Tally) Pass(Image image, float[] lum, float[] clips, double unitScale, IReadOnlyList<FrameStar> stars,
        double fwhmPx, BitMatrix? absent, bool recoverClipped)
    {
        var (channels, width, height) = image.Shape;
        int recovered = 0;
        int outsideMagnitude = 0, nearEdge = 0, crowdedCount = 0, absentCount = 0, saturatedCount = 0, noAperture = 0, fluxNotPositive = 0;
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
                outsideMagnitude++;
                continue;
            }
            var cx = (int)Math.Round(star.X);
            var cy = (int)Math.Round(star.Y);
            if (cx - reach < 0 || cy - reach < 0 || cx + reach >= width || cy + reach >= height)
            {
                nearEdge++;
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
                crowdedCount++;
                continue;
            }
            sky.Clear();
            double sum = 0;
            var count = 0;
            var usable = true;
            var saturated = false;
            var onAbsent = false;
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
                        onAbsent = !saturated;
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
                                saturated = !onAbsent;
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
                if (onAbsent)
                {
                    absentCount++;
                }
                else if (saturated)
                {
                    // WingFlux answers null unless its amplitude is positive (a non-positive one has an infinite misfit), so a
                    // flux it does give is always positive.
                    if (recoverClipped && WingFlux(image, lum, clips, star, fwhmPx, absent) is { } wing)
                    {
                        readings.Add(star.Magnitude + (2.5 * Math.Log10(wing * unitScale)));
                        recovered++;
                        continue;
                    }
                    saturatedCount++;
                }
                else
                {
                    noAperture++;
                }
                continue;
            }
            sky.Sort();
            var flux = (sum - (count * (double)sky[sky.Count / 2])) * unitScale;
            if (flux > 0)
            {
                readings.Add(star.Magnitude + (2.5 * Math.Log10(flux)));
            }
            else
            {
                fluxNotPositive++;
            }
        }
        return (readings, new Tally(stars.Count, outsideMagnitude, nearEdge, crowdedCount, absentCount, saturatedCount, noAperture, fluxNotPositive, readings.Count, recovered));
    }

    /// <summary>
    /// A clipped star's flux inside <see cref="ApertureFwhm"/> FWHM from its wings: the amplitude of a round Moffat profile of
    /// the field's FWHM (<see cref="WingBeta"/>) fitted by least squares to the star's sky-subtracted luminance between
    /// <see cref="WingInnerFwhm"/> and <see cref="AnnulusInnerFwhm"/> FWHM, over the pixels that stand under the clip in every
    /// channel, times the profile's integral to the aperture (what <see cref="ApertureFlux"/> gives a drawn star). Null for a
    /// star with too few such pixels, or one on the absent ring or a non-finite pixel.
    /// </summary>
    private static double? WingFlux(Image image, float[] lum, float[] clips, FrameStar star, double fwhmPx, BitMatrix? absent)
    {
        var (_, width, height) = image.Shape;
        var inner = WingInnerFwhm * fwhmPx;
        var wingOuter = AnnulusInnerFwhm * fwhmPx;
        var outer = AnnulusOuterFwhm * fwhmPx;
        var reach = (int)Math.Ceiling(outer) + 1;
        var cx = (int)Math.Round(star.X);
        var cy = (int)Math.Round(star.Y);
        if (cx - reach < 0 || cy - reach < 0 || cx + reach >= width || cy + reach >= height)
        {
            return null;
        }
        var profile = StarProfile.Round(StarProfileFamily.Moffat, fwhmPx, WingBeta);
        var sky = new List<float>();
        var wing = new List<(double P, float V)>();
        for (var y = cy - reach; y <= cy + reach; y++)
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
                    return null;
                }
                if (r >= wingOuter)
                {
                    sky.Add(lum[i]);
                }
                else if (r >= inner)
                {
                    var clipped = false;
                    for (var c = 0; c < clips.Length && !clipped; c++)
                    {
                        clipped = image.GetChannelSpan(c)[i] >= UnsaturatedShare * clips[c];
                    }
                    if (!clipped)
                    {
                        wing.Add((profile.At(x - star.X, y - star.Y), lum[i]));
                    }
                }
            }
        }
        if (wing.Count < MinWingPixels || sky.Count == 0)
        {
            return null;
        }
        sky.Sort();
        var level = sky[sky.Count / 2];
        double pv = 0, pp = 0;
        foreach (var (p, v) in wing)
        {
            pv += p * (v - level);
            pp += p * p;
        }
        if (pp <= 0)
        {
            return null;
        }
        var a = pv / pp;
        double res = 0;
        foreach (var (p, v) in wing)
        {
            var d = v - level - (a * p);
            res += d * d;
        }
        var misfit = a > 0 ? Math.Sqrt(res / (a * a * pp)) : double.PositiveInfinity;
        return misfit <= WingMaxMisfit ? a * ProfileIntegral(profile, ApertureFwhm * fwhmPx) : null;
    }

    /// <summary>Each of the first three channels' brightest finite pixel on the frame, the clip the saturation test compares
    /// a star's pixels with (<see cref="UnsaturatedShare"/>).</summary>
    public static float[] ChannelMaxima(Image image)
    {
        var clips = new float[Math.Min(3, image.Shape.ChannelCount)];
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
        return clips;
    }

    /// <summary>
    /// A frame's FWHM read off its catalogued stars, for a zero point where no field profile is at hand (a scoring read's
    /// <c>--catalogue-extra</c>): over the stars of <see cref="MinMagnitude"/> to <see cref="MaxMagnitude"/> with no other
    /// catalogued star within 24 px, unsaturated and on the frame, the radius where each one's luminance, less the median of
    /// its 16 to 24 px annulus, falls to half its peak (by 0.25 px rings, linear between them), doubled; the median of them.
    /// Null under <see cref="MinStars"/> such stars.
    /// </summary>
    public static double? FieldFwhm(Image image, IReadOnlyList<FrameStar> stars, BitMatrix? absent = null)
    {
        const int reach = 24;
        const int skyInner = 16;
        const double ring = 0.25;
        var (_, width, height) = image.Shape;
        var lum = GalaxyNuclei.Luminance(image);
        var max = float.MinValue;
        foreach (var v in lum)
        {
            if (float.IsFinite(v) && v > max)
            {
                max = v;
            }
        }
        var widths = new List<double>();
        var sky = new List<float>();
        var sums = new double[(int)(skyInner / ring) + 1];
        var counts = new int[sums.Length];
        for (var k = 0; k < stars.Count; k++)
        {
            var star = stars[k];
            var cx = (int)Math.Round(star.X);
            var cy = (int)Math.Round(star.Y);
            if (!(star.Magnitude >= MinMagnitude && star.Magnitude <= MaxMagnitude) || cx - reach < 0 || cy - reach < 0 || cx + reach >= width || cy + reach >= height)
            {
                continue;
            }
            var isolated = true;
            for (var o = 0; o < stars.Count && isolated; o++)
            {
                isolated = o == k || Math.Pow(stars[o].X - star.X, 2) + Math.Pow(stars[o].Y - star.Y, 2) >= reach * reach;
            }
            if (!isolated)
            {
                continue;
            }
            sky.Clear();
            Array.Clear(sums);
            Array.Clear(counts);
            var peak = float.MinValue;
            var usable = true;
            for (var y = cy - reach; y <= cy + reach && usable; y++)
            {
                for (var x = cx - reach; x <= cx + reach; x++)
                {
                    var i = (y * width) + x;
                    if ((absent is { } a && a[y, x]) || !float.IsFinite(lum[i]))
                    {
                        usable = false;
                        break;
                    }
                    var r = Math.Sqrt(Math.Pow(x - star.X, 2) + Math.Pow(y - star.Y, 2));
                    if (r >= skyInner && r < reach)
                    {
                        sky.Add(lum[i]);
                    }
                    else if (r < skyInner)
                    {
                        var bin = (int)(r / ring);
                        sums[bin] += lum[i];
                        counts[bin]++;
                        if (r < 1.5)
                        {
                            peak = Math.Max(peak, lum[i]);
                        }
                    }
                }
            }
            if (!usable || sky.Count == 0 || !(peak < UnsaturatedShare * max))
            {
                continue;
            }
            sky.Sort();
            var level = sky[sky.Count / 2];
            var half = (peak - level) / 2.0;
            if (!(half > 0))
            {
                continue;
            }
            double? previous = null;
            for (var b = 0; b < sums.Length; b++)
            {
                if (counts[b] == 0)
                {
                    continue;
                }
                var value = (sums[b] / counts[b]) - level;
                var r = (b + 0.5) * ring;
                if (value <= half)
                {
                    var hwhm = previous is { } p && p > value ? r - (ring * (half - value) / (p - value)) : r;
                    widths.Add(2.0 * hwhm);
                    break;
                }
                previous = value;
            }
        }
        if (widths.Count < MinStars)
        {
            return null;
        }
        widths.Sort();
        return widths[widths.Count / 2];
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
            sum += star.Amplitudes[c] * ProfileIntegral(star.Profiles[c], apertureRadiusPx);
        }
        return sum / channels;
    }

    /// <summary>A round profile's integral to <paramref name="apertureRadiusPx"/> (a radial Simpson's rule over 256 steps).</summary>
    private static double ProfileIntegral(StarProfile source, double apertureRadiusPx)
    {
        var profile = source with { AxisRatio = 1.0 };
        const int steps = 256;
        var h = apertureRadiusPx / steps;
        double integral = 0;
        for (var s = 0; s <= steps; s++)
        {
            var r = s * h;
            var weight = s == 0 || s == steps ? 1 : (s % 2 == 1 ? 4 : 2);
            integral += weight * 2.0 * Math.PI * r * profile.At(r, 0);
        }
        return integral * h / 3.0;
    }
}

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// How wide a night's drawn stars come out against its own faint stars (#2824). The plate builder fits the field's profile on
/// its brightest unsaturated, isolated stars (<c>ClassicalStarRemover.CalibratePlane</c>) and the exporter draws every star
/// with it, so on a night whose brightest stars are swollen every drawn star comes out as wide as those. Both sides are read
/// with one fitter (<see cref="InjectionMeasure.FitMoffat"/>): the night's faint stars on the master minus its plate (the
/// real stars alone), and the field profile drawn alone (<see cref="InjectionMeasure.ReferenceFit"/>), so the ratio carries
/// no difference between two fitters, nor between a Moffat and the halo table the profile carries.
/// </summary>
public static class FaintStarWidth
{
    /// <summary>The faint band's lower edge in the catalogue's significance: where most drawn stars are.</summary>
    public const float FaintMin = 5f;

    /// <summary>The faint band's upper edge: below the stars the field profile is fitted on.</summary>
    public const float FaintMax = 30f;

    /// <summary>How many of the faint band's isolated stars are fitted at most, spread evenly over the catalogue.</summary>
    public const int FaintStars = 600;

    /// <summary>Fewer converged fits than this in a channel, and the night is not measured.</summary>
    public const int MinFits = 40;

    /// <summary>One night's reading, per channel.</summary>
    /// <param name="DrawnFwhm">What the fitter reads off the field profile drawn alone, px.</param>
    /// <param name="FaintFwhm">The median fitted FWHM of the night's faint stars, px.</param>
    /// <param name="FaintFits">Converged fits among them.</param>
    public sealed record Reading(ImmutableArray<double> DrawnFwhm, ImmutableArray<double> FaintFwhm, ImmutableArray<int> FaintFits)
    {
        /// <summary>The drawn width over the faint stars' in <paramref name="channel"/>: over 1, drawn stars come out wider
        /// than the night's own.</summary>
        public double Ratio(int channel) => DrawnFwhm[channel] / FaintFwhm[channel];

        /// <summary>The largest <see cref="Ratio"/> over the channels.</summary>
        public double Swelling => Enumerable.Range(0, FaintFwhm.Length).Max(Ratio);
    }

    /// <summary>
    /// The night's reading from its plate catalogue (<paramref name="catalogue"/>), its master and its plate (both in the same
    /// units) and the field profile its stars are drawn with. Only subtracted, unsaturated, first-pass stars of significance
    /// <see cref="FaintMin"/> to <see cref="FaintMax"/> with no other catalogued source within four field widths are fitted,
    /// each from the channel's field width times 1.2 (the exporter's own start). <see langword="null"/> where a channel has
    /// fewer than <see cref="MinFits"/> converged fits, or its drawn profile does not fit.
    /// </summary>
    public static Reading? Measure(ImmutableArray<FittedStar> catalogue, Image master, Image plate, StarlessFieldProfile field)
    {
        ArgumentNullException.ThrowIfNull(master);
        ArgumentNullException.ThrowIfNull(plate);
        ArgumentNullException.ThrowIfNull(field);
        var (channels, width, height) = master.Shape;
        if (plate.Shape != master.Shape)
        {
            throw new ArgumentException($"the plate is {plate.Shape} and the master {master.Shape}", nameof(plate));
        }
        if (field.Channels.Length != channels)
        {
            throw new ArgumentException($"the field profile has {field.Channels.Length} channels and the master {channels}", nameof(field));
        }
        var widest = field.Channels.Max(static c => c.Fwhm);
        var clear = Math.Max(8.0, 4.0 * widest);
        var margin = (int)Math.Ceiling(Math.Max(4.0, 2.5 * 1.2 * widest)) + 2;
        var neighbours = new Dictionary<(int, int), List<int>>();
        (int, int) CellOf(double x, double y) => ((int)Math.Floor(x / clear), (int)Math.Floor(y / clear));
        for (var i = 0; i < catalogue.Length; i++)
        {
            var key = CellOf(catalogue[i].X, catalogue[i].Y);
            if (!neighbours.TryGetValue(key, out var list))
            {
                neighbours[key] = list = [];
            }
            list.Add(i);
        }
        bool Isolated(int i)
        {
            var s = catalogue[i];
            var (cx, cy) = CellOf(s.X, s.Y);
            for (var dy = -1; dy <= 1; dy++)
            {
                for (var dx = -1; dx <= 1; dx++)
                {
                    if (!neighbours.TryGetValue((cx + dx, cy + dy), out var list))
                    {
                        continue;
                    }
                    foreach (var j in list)
                    {
                        var o = catalogue[j];
                        if (j != i && ((o.X - s.X) * (o.X - s.X)) + ((o.Y - s.Y) * (o.Y - s.Y)) < clear * clear)
                        {
                            return false;
                        }
                    }
                }
            }
            return true;
        }
        var faintAll = Enumerable.Range(0, catalogue.Length).Where(i =>
        {
            var s = catalogue[i];
            return s.Outcome == StarFitOutcome.Subtracted && !s.Saturated && !s.SecondPass
                && s.Significance >= FaintMin && s.Significance < FaintMax
                && s.X >= margin && s.Y >= margin && s.X <= width - 1 - margin && s.Y <= height - 1 - margin;
        }).Where(Isolated).ToArray();
        var step = Math.Max(1, faintAll.Length / FaintStars);
        var faint = faintAll.Where((_, k) => k % step == 0).Take(FaintStars).ToArray();

        var drawn = new double[channels];
        var faintWidths = new double[channels];
        var faintFits = new int[channels];
        var diff = new float[width * height];
        for (var c = 0; c < channels; c++)
        {
            var ch = field.Channels[c];
            if (InjectionMeasure.ReferenceFit(new StarProfile(StarProfileFamily.Field, ch.Fwhm, ch.Beta, 1.0, 0.0, ch.Table, ch.TableAlpha)) is not { } reference)
            {
                return null;
            }
            drawn[c] = reference.FwhmPx;
            ReadOnlySpan<float> m = master.GetChannelSpan(c), p = plate.GetChannelSpan(c);
            for (var k = 0; k < diff.Length; k++)
            {
                diff[k] = m[k] - p[k];
            }
            (faintWidths[c], faintFits[c]) = MedianFwhm(diff, width, height, catalogue, faint, ch.Fwhm);
            if (faintFits[c] < MinFits)
            {
                return null;
            }
        }
        return new Reading([.. drawn], [.. faintWidths], [.. faintFits]);
    }

    private static (double Median, int Fits) MedianFwhm(float[] plane, int width, int height, ImmutableArray<FittedStar> catalogue,
        int[] picks, double fieldFwhm)
    {
        var widths = new List<double>(picks.Length);
        foreach (var i in picks)
        {
            if (InjectionMeasure.FitMoffat(plane, width, height, catalogue[i].X, catalogue[i].Y, fieldFwhm * 1.2) is { Converged: true } fit
                && double.IsFinite(fit.FwhmPx) && fit.FwhmPx > 0)
            {
                widths.Add(fit.FwhmPx);
            }
        }
        if (widths.Count == 0)
        {
            return (double.NaN, 0);
        }
        widths.Sort();
        return (widths[widths.Count / 2], widths.Count);
    }
}

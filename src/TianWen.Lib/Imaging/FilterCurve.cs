using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace TianWen.Lib.Imaging;

/// <summary>
/// A named spectral transmission or quantum efficiency curve loaded from the
/// SASP_data.fits filter/SED/sensor dataset.
/// </summary>
public readonly record struct FilterCurve(
    string Name,               // EXTNAME, e.g. "BAADER_R"
    string OriginFilename,     // source CSV, e.g. "Baader-R.csv"
    ImmutableArray<double> Wavelengths, // Angstroms, monotonic increasing
    ImmutableArray<double> Throughputs  // 0-1, same length as Wavelengths
)
{
    /// <summary>Number of data points in this curve.</summary>
    public int Count => Wavelengths.Length;

    /// <summary>
    /// Total width in NANOMETRES of everything this curve passes at half its peak transmission or
    /// better, summed over separated bands. Zero for an empty or dead curve.
    /// </summary>
    /// <remarks>
    /// Summed rather than measured as one FWHM because a dual- or tri-band filter has no single peak to
    /// take a width around: an Ha + OIII filter is two bands 160 nm apart, and the gap between them is
    /// the part it deliberately blocks. What this answers is "how much of the spectrum reaches the
    /// sensor", which is the question a photometric calibration cares about.
    /// </remarks>
    public double PassbandWidthNm()
    {
        // IsDefaultOrEmpty, not Length: a default(FilterCurve) holds an uninitialised ImmutableArray whose
        // Length throws rather than answering zero, and a struct with no curve in it is exactly what a
        // caller with nothing to measure hands over.
        if (Wavelengths.IsDefaultOrEmpty || Throughputs.IsDefaultOrEmpty || Wavelengths.Length < 2)
        {
            return 0;
        }

        var peak = 0.0;
        foreach (var t in Throughputs)
        {
            if (t > peak) { peak = t; }
        }

        if (peak <= 0)
        {
            return 0;
        }

        var half = peak * 0.5;
        var sum = 0.0;
        for (var i = 1; i < Wavelengths.Length; i++)
        {
            if (Throughputs[i] >= half)
            {
                sum += (Wavelengths[i] - Wavelengths[i - 1]) / 10.0;
            }
        }

        return sum;
    }

    /// <summary>
    /// Wavelength in Angstroms at index <paramref name="i"/>.
    /// </summary>
    public double WavelengthAt(int i) => Wavelengths[i];

    /// <summary>Throughput at index <paramref name="i"/>.</summary>
    public double ThroughputAt(int i) => Throughputs[i];

    /// <summary>
    /// Interpolates throughput at a given wavelength via linear interpolation.
    /// Returns 0 for wavelengths outside the curve's range.
    /// </summary>
    public double Interpolate(double wavelengthAngstrom)
    {
        var wl = Wavelengths;
        var tp = Throughputs;
        if (wl.Length == 0 || wavelengthAngstrom < wl[0] || wavelengthAngstrom > wl[^1])
            return 0;

        // Binary search for the lower bound
        var lo = 0;
        var hi = wl.Length - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (wl[mid] <= wavelengthAngstrom) lo = mid;
            else hi = mid - 1;
        }

        return Between(wl.AsSpan(), tp.AsSpan(), lo, wavelengthAngstrom);
    }

    // The throughput at a wavelength of which the point before it is known.
    private static double Between(ReadOnlySpan<double> wl, ReadOnlySpan<double> tp, int lo, double wavelengthAngstrom)
    {
        if (lo >= wl.Length - 1) return tp[^1];

        var t = (wavelengthAngstrom - wl[lo]) / (wl[lo + 1] - wl[lo]);
        return tp[lo] + t * (tp[lo + 1] - tp[lo]);
    }

    /// <summary>
    /// A curve read at one wavelength after another: each search begins where the last one ended, which for the next Angstrom is the same point or
    /// the one after it. The answers are <see cref="Interpolate"/>'s.
    /// </summary>
    private ref struct Walk(FilterCurve curve)
    {
        private readonly ReadOnlySpan<double> _wl = curve.Wavelengths.AsSpan();
        private readonly ReadOnlySpan<double> _tp = curve.Throughputs.AsSpan();
        private int _lo;

        public double At(double wavelengthAngstrom)
        {
            if (_wl.Length == 0 || wavelengthAngstrom < _wl[0] || wavelengthAngstrom > _wl[^1])
                return 0;

            // The last point at or before it, as the search in Interpolate finds.
            while (_lo + 1 < _wl.Length && _wl[_lo + 1] <= wavelengthAngstrom) _lo++;
            while (_lo > 0 && _wl[_lo] > wavelengthAngstrom) _lo--;
            return Between(_wl, _tp, _lo, wavelengthAngstrom);
        }
    }

    /// <summary>
    /// Multiplies multiple spectral curves onto a common wavelength grid (1 Å step)
    /// covering the intersection of all curves' ranges. Returns a new combined curve.
    /// Useful for computing system throughput: T_sys(λ) = QE(λ) × filter(λ) × CFA(λ).
    /// </summary>
    public static FilterCurve Combine(string combinedName, ReadOnlySpan<FilterCurve> curves)
    {
        if (curves.Length == 0)
            throw new ArgumentException("At least one curve required", nameof(curves));
        if (curves.Length == 1)
            return curves[0];

        // Find the overlapping wavelength range
        var wlMin = double.MinValue;
        var wlMax = double.MaxValue;
        foreach (ref readonly var c in curves)
        {
            wlMin = Math.Max(wlMin, c.WavelengthAt(0));
            wlMax = Math.Min(wlMax, c.WavelengthAt(c.Count - 1));
        }

        if (wlMin >= wlMax)
            throw new ArgumentException("Curves have no overlapping wavelength range");

        // Build a common grid at 1 Å resolution
        var nPoints = (int)(wlMax - wlMin) + 1;
        var wavelengths = new double[nPoints];
        var throughputs = new double[nPoints];

        for (var i = 0; i < nPoints; i++)
        {
            var wl = wlMin + i;
            wavelengths[i] = wl;
            var tp = 1.0;
            foreach (ref readonly var c in curves)
                tp *= c.Interpolate(wl);
            throughputs[i] = tp;
        }

        return new FilterCurve(combinedName, OriginFilename: "",
            Wavelengths: ImmutableArray.Create(wavelengths),
            Throughputs: ImmutableArray.Create(throughputs));
    }

    /// <summary>
    /// Integrates SED(λ) × T_sys(λ) over the overlapping wavelength range
    /// using 1 Å trapezoidal steps. Returns the total flux detected through
    /// the system. The SED contains physical flux values (not throughput);
    /// T_sys is a combined throughput curve (e.g. from <see cref="Combine"/>).
    /// </summary>
    public static double IntegrateSedThroughput(FilterCurve sed, FilterCurve tsys)
    {
        var wlMin = Math.Max(sed.WavelengthAt(0), tsys.WavelengthAt(0));
        var wlMax = Math.Min(sed.WavelengthAt(sed.Count - 1), tsys.WavelengthAt(tsys.Count - 1));
        if (wlMin >= wlMax) return 0;

        var flux = 0.0;
        var nSteps = (int)(wlMax - wlMin);
        // A step begins where the one before it ended, so its first product is there already; where rounding put the two a hair apart, it is read.
        var sedWalk = new Walk(sed);
        var tsysWalk = new Walk(tsys);
        var (reached, there) = (double.NaN, 0.0);
        for (var i = 0; i < nSteps; i++)
        {
            var wl1 = wlMin + i;
            var wl2 = wl1 + 1;
            // Trapezoidal: average of endpoints × step width (1 Å)
            var here = wl1 == reached ? there : sedWalk.At(wl1) * tsysWalk.At(wl1);
            there = sedWalk.At(wl2) * tsysWalk.At(wl2);
            reached = wl2;
            flux += (here + there) * 0.5;
        }
        return flux;
    }
}

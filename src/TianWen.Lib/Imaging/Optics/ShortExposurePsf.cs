using System;
using System.Numerics;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Optics;

/// <summary>
/// The image of a point through a pupil and a phase screen: <c>|FT(pupil exp(i phase))|^2</c>, normalised to a unit sum and
/// centred on sample (n/2, n/2). With pupil samples <c>spacing</c> apart, one PSF sample subtends <c>wavelength / (n spacing)</c>
/// radians, so a render picks the spacing for the image scale it wants (<see cref="PupilSpacingFor"/>). The pupil must fit in
/// half the grid for the PSF to be sampled at Nyquist, and its transfer function is then exactly zero past
/// <c>D / (n spacing)</c> cycles a sample, the aperture's cutoff.
/// </summary>
public static class ShortExposurePsf
{
    /// <summary>Radians in an arcsecond's reciprocal: 180 * 3600 / pi.</summary>
    public const double ArcsecPerRadian = 206264.80624709636;

    /// <summary>The pupil sample spacing that makes an <paramref name="n"/>-sample PSF grid's sample subtend <paramref name="arcsecPerSample"/>.</summary>
    public static double PupilSpacingFor(double wavelengthM, double arcsecPerSample, int n)
        => wavelengthM / (n * (arcsecPerSample / ArcsecPerRadian));

    /// <summary>
    /// Writes the PSF of <paramref name="pupil"/> (transmission) under <paramref name="phase"/> (radians, or empty for none) into
    /// <paramref name="psf"/>, all <paramref name="n"/> by <paramref name="n"/> row-major, n a power of two.
    /// </summary>
    public static void Compute(ReadOnlySpan<float> pupil, ReadOnlySpan<double> phase, int n, Span<double> psf, Complex[]? scratch = null)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(pupil.Length, n * n);
        ArgumentOutOfRangeException.ThrowIfNotEqual(psf.Length, n * n);
        if (!phase.IsEmpty)
        {
            ArgumentOutOfRangeException.ThrowIfNotEqual(phase.Length, n * n);
        }

        var field = scratch is { } s && s.Length == n * n ? s : new Complex[n * n];
        for (var i = 0; i < field.Length; i++)
        {
            field[i] = phase.IsEmpty ? new Complex(pupil[i], 0) : Complex.FromPolarCoordinates(pupil[i], phase[i]);
        }
        Fft2D.Forward(field, n, n);

        // Shift the zero frequency to the grid's centre, so the PSF's peak sits on sample (n/2, n/2).
        var half = n / 2;
        var sum = 0.0;
        for (var y = 0; y < n; y++)
        {
            var sy = (y + half) % n;
            for (var x = 0; x < n; x++)
            {
                var sx = (x + half) % n;
                var value = field[(y * n) + x];
                var power = (value.Real * value.Real) + (value.Imaginary * value.Imaginary);
                psf[(sy * n) + sx] = power;
                sum += power;
            }
        }
        if (sum > 0)
        {
            for (var i = 0; i < psf.Length; i++)
            {
                psf[i] /= sum;
            }
        }
    }

    /// <summary>
    /// <see cref="Compute"/> for a pupil under no phase screen, in one <paramref name="n"/> by <paramref name="n"/> grid: the pupil, its field and
    /// the PSF, as the real part, follow one another in <paramref name="grid"/>. The same values to the bit. A curve's PSF can be 4096 wide, where
    /// the pupil and the PSF in planes of their own took 192 MB beside the field's 256 (#2895), and the rows are spread over every core.
    /// </summary>
    /// <param name="pupil">The aperture.</param>
    /// <param name="spacingM">The pupil samples' spacing (<see cref="PupilSpacingFor"/>).</param>
    /// <param name="grid">The grid, written over in full.</param>
    /// <param name="n">The grid's side, a power of two.</param>
    /// <param name="centred">Whether the PSF's peak is put on sample (n/2, n/2), as <see cref="Compute"/> puts it, or left on (0, 0), where a
    /// convolution wants it.</param>
    internal static void ComputeInPlace(in Pupil pupil, double spacingM, Memory<Complex> grid, int n, bool centred = true)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(grid.Length, n * n);
        var aperture = pupil;
        ParallelFor.RunBands(n, (from, to) =>
        {
            using var open = ScratchMemory.Rent<float>(n);
            var row = open.AsSpan();
            var samples = grid.Span;
            for (var y = from; y < to; y++)
            {
                aperture.RasteriseRow(row, y, spacingM);
                for (var x = 0; x < n; x++)
                {
                    samples[(y * n) + x] = new Complex(row[x], 0);
                }
            }
        });
        Fft2D.ForwardBySize(grid, n, n);

        // Summed in the order Compute sums it, so the sum is the same number.
        var field = grid.Span;
        var sum = 0.0;
        for (var i = 0; i < field.Length; i++)
        {
            var value = field[i];
            var power = (value.Real * value.Real) + (value.Imaginary * value.Imaginary);
            field[i] = power;
            sum += power;
        }

        var over = sum > 0 ? sum : 1;
        if (!centred)
        {
            for (var i = 0; i < field.Length; i++)
            {
                field[i] = field[i].Real / over;
            }
            return;
        }

        // Compute's shift by half the grid both ways puts every sample where another one stood and that one here: the two change places.
        var half = n / 2;
        for (var y = 0; y < half; y++)
        {
            var row = field.Slice(y * n, n);
            var opposite = field.Slice((y + half) * n, n);
            for (var x = 0; x < n; x++)
            {
                var across = x < half ? x + half : x - half;
                (row[x], opposite[across]) = (opposite[across].Real / over, row[x].Real / over);
            }
        }
    }
}

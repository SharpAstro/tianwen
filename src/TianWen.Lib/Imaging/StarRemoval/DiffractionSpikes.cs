using System;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>
/// A bright star's diffraction spikes (R14, docs/plans/star-remover-training.md, "R14: bright stars as they look"): <see cref="Lines"/>
/// straight lines through the star's centre, evenly spaced over half a turn from <see cref="AngleRad"/> (two lines, four spikes,
/// for a four-vane spider), each <c>Fraction * (1 + u^2 / alpha^2)^(-gamma / 2)</c> along it (u the distance along the line, so
/// far out it falls as u^-gamma) times a Gaussian of FWHM <see cref="WidthPx"/> across it, in units of the star's peak, so it
/// scales with the star's amplitude as the profile does. Part of a <see cref="StarProfile"/> (its <c>Spikes</c>), so every way a
/// star is drawn, a saturated star's virtual subs and their clip among them, draws its spikes too, and the truth, the cell's
/// background alone, holds none of them: the model is shown a star's spikes taken. <c>default</c> is none, so a profile drawn
/// without spikes is unchanged to the bit.
/// </summary>
/// <param name="AngleRad">The first line's angle from +x, radians.</param>
/// <param name="Lines">How many lines run through the centre (2: four spikes).</param>
/// <param name="Fraction">A line's value at the centre, a fraction of the star's peak.</param>
/// <param name="AlphaPx">The scale along the line, pixels: inside it the spike is about flat.</param>
/// <param name="Gamma">The fall-off along the line: far out a spike falls as u^-gamma.</param>
/// <param name="WidthPx">The FWHM across the line, pixels.</param>
/// <param name="TaperPx">Where a spike ends, pixels along its line: it fades as a squared cosine from
/// <see cref="TaperStart"/> of this to nothing at it, so a star drawn no farther than this (a drawn saturated star stops at
/// <see cref="StarInjection.MaxRadiusPx"/>) does not cut its spikes off with an edge. 0, the default, never ends them.</param>
/// <param name="FanRad">How a ray opens with distance, radians of FWHM: a camera lens's blades give fans (#2761), whose width at
/// <c>u</c> is this times <c>u</c>, added in quadrature to <see cref="WidthPx"/>. 0, the default, is a spider's spike: the same width all along.</param>
public readonly record struct DiffractionSpikes(double AngleRad, int Lines, double Fraction, double AlphaPx, double Gamma, double WidthPx, double TaperPx = 0.0, double FanRad = 0.0) : IPointProfile
{
    /// <summary>How far across a line, in its widths, a pixel can lie and still get light from it.</summary>
    private const double AcrossReachWidths = 2.5;

    /// <summary>Where the fade to <see cref="TaperPx"/> begins, as a share of it.</summary>
    public const double TaperStart = 0.75;

    /// <summary>True for <c>default</c> and for any set of spikes that draws nothing.</summary>
    public bool IsNone => !(Fraction > 0.0 && Lines > 0 && AlphaPx > 0.0 && Gamma > 0.0 && WidthPx > 0.0);

    /// <summary>The fade at distance <paramref name="u"/> along a line: 1 inside <see cref="TaperStart"/> of
    /// <see cref="TaperPx"/>, a squared cosine to 0 at it, 0 past it; 1 everywhere without a taper.</summary>
    public double Taper(double u)
    {
        if (!(TaperPx > 0.0))
        {
            return 1.0;
        }
        var a = Math.Abs(u);
        if (a >= TaperPx)
        {
            return 0.0;
        }
        var from = TaperStart * TaperPx;
        if (a <= from)
        {
            return 1.0;
        }
        var c = Math.Cos(0.5 * Math.PI * (a - from) / (TaperPx - from));
        return c * c;
    }

    /// <summary>A line's light at distance <paramref name="u"/> along it, at its centre line.</summary>
    public double AlongAt(double u) => Fraction * Math.Pow(1.0 + (u * u / (AlphaPx * AlphaPx)), -0.5 * Gamma) * Taper(u);

    /// <summary>The point value at offset (<paramref name="dx"/>, <paramref name="dy"/>) from the star's centre; 0 for none.</summary>
    public double At(double dx, double dy) => IsNone ? 0.0 : new Prepared(this).At(dx, dy);

    /// <summary>
    /// The mean over the pixel whose centre lies at (<paramref name="dx"/>, <paramref name="dy"/>) from the star's: nothing for a
    /// pixel farther than <see cref="AcrossReachWidths"/> widths (and a pixel) across every line, where a Gaussian of the width
    /// is under 1e-7 of its centre; else the pixel quadrature at three points an axis, as a narrow line wants.
    /// </summary>
    public double PixelMean(double dx, double dy) => IsNone ? 0.0 : new Prepared(this).PixelMean(dx, dy);

    /// <summary>How far along a line its light stays at or above <paramref name="fraction"/> of the peak, pixels; 0 for none
    /// or a fraction it never reaches; never past <see cref="TaperPx"/> where it has one.</summary>
    public double RadiusAtFraction(double fraction)
    {
        if (IsNone || !(fraction > 0.0) || fraction >= Fraction)
        {
            return 0.0;
        }
        var reach = AlphaPx * Math.Sqrt(Math.Pow(fraction / Fraction, -2.0 / Gamma) - 1.0);
        return TaperPx > 0.0 ? Math.Min(reach, TaperPx) : reach;
    }

    /// <summary>These spikes with what does not change from pixel to pixel worked out once: each line's sine and cosine and the
    /// across-Gaussian's constant. <see cref="StarProfile"/>'s prepared form holds one, so a star's spikes pay no sine per pixel
    /// (the cost #2688 took out of the profile); <see cref="At"/> and <see cref="PixelMean"/> are its own, so they agree to the bit.</summary>
    internal Prepared Prepare() => new(this);

    /// <inheritdoc cref="Prepare"/>
    internal readonly struct Prepared : IPointProfile
    {
        private readonly DiffractionSpikes _spikes;
        private readonly double[] _sin;
        private readonly double[] _cos;
        private readonly double _k;
        private readonly double _near;

        public Prepared(DiffractionSpikes spikes)
        {
            _spikes = spikes;
            _sin = new double[Math.Max(0, spikes.Lines)];
            _cos = new double[_sin.Length];
            for (var line = 0; line < _sin.Length; line++)
            {
                (_sin[line], _cos[line]) = Math.SinCos(spikes.AngleRad + (line * Math.PI / spikes.Lines));
            }
            _k = FourLn2 / (spikes.WidthPx * spikes.WidthPx);
            _near = (AcrossReachWidths * spikes.WidthPx) + 1.0;
        }

        private static readonly double FourLn2 = 4.0 * Math.Log(2.0);

        // A fan's FWHM at u along it, squared.
        private double AcrossSquared(double u) => (_spikes.WidthPx * _spikes.WidthPx) + (_spikes.FanRad * _spikes.FanRad * u * u);

        /// <inheritdoc cref="DiffractionSpikes.At"/>
        public double At(double dx, double dy)
        {
            var sum = 0.0;
            for (var line = 0; line < _sin.Length; line++)
            {
                var u = (dx * _cos[line]) + (dy * _sin[line]);
                var v = (-dx * _sin[line]) + (dy * _cos[line]);
                sum += _spikes.AlongAt(u) * Math.Exp(-(_spikes.FanRad > 0.0 ? FourLn2 / AcrossSquared(u) : _k) * v * v);
            }
            return sum;
        }

        /// <inheritdoc cref="DiffractionSpikes.PixelMean"/>
        public double PixelMean(double dx, double dy)
        {
            for (var line = 0; line < _sin.Length; line++)
            {
                var near = _spikes.FanRad > 0.0 ? (AcrossReachWidths * Math.Sqrt(AcrossSquared((dx * _cos[line]) + (dy * _sin[line])))) + 1.0 : _near;
                if (Math.Abs((-dx * _sin[line]) + (dy * _cos[line])) <= near)
                {
                    return PixelQuadrature.Mean(this, dx, dy, threePoints: true);
                }
            }
            return 0.0;
        }
    }
}

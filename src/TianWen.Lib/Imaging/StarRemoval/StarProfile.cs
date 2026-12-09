using System;
using System.Collections.Immutable;

namespace TianWen.Lib.Imaging.StarRemoval;

/// <summary>The radial family of an injected star (docs/plans/star-remover-training.md, H2's arms).</summary>
public enum StarProfileFamily
{
    /// <summary>A Moffat at the master's measured FWHM and beta: the default.</summary>
    Moffat = 0,

    /// <summary>A Gaussian at the same FWHM: the arm that asks whether the wings matter.</summary>
    Gaussian = 1,

    /// <summary>
    /// The plate builder's own profile (<see cref="StarlessFieldProfile"/>): the Moffat it subtracted every star with and
    /// its residual table, the profile each catalogued amplitude was fitted with and the one that holds a real star's halo.
    /// </summary>
    Field = 2,
}

/// <summary>
/// One star's profile, peak 1, possibly elongated, evaluated as the mean over a pixel. The radius is the elliptical one,
/// r^2 = q u^2 + v^2 / q with u along the major axis at <see cref="PositionAngleRad"/> from +x and q the axis ratio, so
/// the area of a contour, and with it the FWHM's geometric mean, is the round profile's: <see cref="FwhmPx"/> is the
/// round FWHM the master's profile fit reports, and the elongation changes the shape, not the size.
/// </summary>
/// <param name="Family">Moffat or Gaussian.</param>
/// <param name="FwhmPx">Full width at half maximum, the geometric mean of the two axes', in pixels.</param>
/// <param name="Beta">The Moffat exponent (unused for a Gaussian).</param>
/// <param name="AxisRatio">Minor over major axis, in (0, 1]; 1 is round.</param>
/// <param name="PositionAngleRad">The major axis's angle from +x, radians.</param>
/// <param name="Halo">A <see cref="StarProfileFamily.Field"/> profile's residual table, a fraction of the peak per
/// <see cref="RadialCorrection.BinWidth"/> pixels at <paramref name="HaloAlpha"/> (read at the elliptical radius times
/// <paramref name="HaloAlpha"/> over the profile's own alpha, so it scales with the width); empty for none.</param>
/// <param name="HaloAlpha">The alpha the halo table was measured at.</param>
/// <param name="HaloLogGain">The natural log of the factor the profile's wings are drawn at (<see cref="WingFactor"/>):
/// 0, the default, draws the profile as measured; ln 2 draws every wing past 1.5 FWHM twice as bright with the core
/// untouched (<see cref="ChannelVariation"/>). A log, so that <c>default(StarProfile)</c> means no change.</param>
/// <param name="Outer">The rig's outer halo (<see cref="OuterHalo"/>, #1870), added under everything above and scaled with the
/// star's amplitude as the profile is; <c>default</c> draws none.</param>
/// <param name="Spikes">The star's diffraction spikes (<see cref="DiffractionSpikes"/>, R14), added on top and scaled with the
/// star's amplitude as the profile is, not with its width; <c>default</c> draws none.</param>
public readonly record struct StarProfile(
    StarProfileFamily Family, double FwhmPx, double Beta, double AxisRatio, double PositionAngleRad,
    ImmutableArray<float> Halo = default, double HaloAlpha = 0.0, double HaloLogGain = 0.0, OuterHalo Outer = default,
    DiffractionSpikes Spikes = default) : IPointProfile
{
    /// <summary>Where the wing gain starts and where it is whole, in FWHM along the elliptical radius.</summary>
    public const double WingStartFwhm = 0.75, WingFullFwhm = 1.5;

    /// <summary>A round profile.</summary>
    public static StarProfile Round(StarProfileFamily family, double fwhmPx, double beta) => new StarProfile(family, fwhmPx, beta, 1.0, 0.0);

    private double Alpha => FwhmPx / (2.0 * Math.Sqrt(Math.Pow(2.0, 1.0 / Beta) - 1.0));

    private double GaussSigma => FwhmPx / (2.0 * Math.Sqrt(2.0 * Math.Log(2.0)));

    /// <summary>The factor the wings are drawn at, <c>exp(HaloLogGain)</c>.</summary>
    public double HaloGain => Math.Exp(HaloLogGain);

    /// <summary>The same profile with its FWHM scaled by <paramref name="scale"/>.</summary>
    public StarProfile Scaled(double scale) => this with { FwhmPx = FwhmPx * scale };

    /// <summary>The point value at offset (<paramref name="dx"/>, <paramref name="dy"/>) from the centre.</summary>
    public double At(double dx, double dy)
    {
        var r2 = EllipticalR2(dx, dy);
        double value;
        if (Family == StarProfileFamily.Gaussian)
        {
            var s = GaussSigma;
            value = Math.Exp(-r2 / (2.0 * s * s));
        }
        else
        {
            var a = Alpha;
            value = Math.Pow(1.0 + r2 / (a * a), -Beta);
        }
        return HaloLogGain == 0.0 ? value : value * WingFactor(Math.Sqrt(r2));
    }

    /// <summary>
    /// What the profile is multiplied by at elliptical radius <paramref name="r"/>: 1 inside <see cref="WingStartFwhm"/> FWHM,
    /// <see cref="HaloGain"/> past <see cref="WingFullFwhm"/>, a smoothstep between, so the peak and the core stay the
    /// measured ones and the wing, the residual table's halo with it, is scaled as one.
    /// </summary>
    public double WingFactor(double r)
    {
        if (HaloLogGain == 0.0)
        {
            return 1.0;
        }
        var t = Math.Clamp((r / FwhmPx - WingStartFwhm) / (WingFullFwhm - WingStartFwhm), 0.0, 1.0);
        return 1.0 + (HaloGain - 1.0) * t * t * (3.0 - 2.0 * t);
    }

    private double EllipticalR2(double dx, double dy)
    {
        var q = Math.Clamp(AxisRatio, 1e-3, 1.0);
        if (q >= 1.0)
        {
            return dx * dx + dy * dy;
        }
        var (sin, cos) = Math.SinCos(PositionAngleRad);
        var u = dx * cos + dy * sin;
        var v = -dx * sin + dy * cos;
        return q * u * u + v * v / q;
    }

    /// <summary>
    /// How far along the major axis the profile stays at or above <paramref name="fraction"/> of its peak, in pixels; 0
    /// for a fraction of 1 or more. A halo reaches as far as its table stands at the fraction or more.
    /// </summary>
    public double RadiusAtFraction(double fraction)
    {
        if (!(fraction < 1.0) || !(fraction > 0.0))
        {
            return fraction >= 1.0 ? 0.0 : double.PositiveInfinity;
        }
        // A brighter wing reaches the fraction farther out; read at fraction over the gain, which is exact past the ramp and
        // only generous inside it. A dimmer wing keeps the measured profile's reach, never less.
        var requested = fraction;
        if (HaloLogGain > 0.0)
        {
            fraction /= HaloGain;
        }
        var reff = Family == StarProfileFamily.Gaussian
            ? GaussSigma * Math.Sqrt(-2.0 * Math.Log(fraction))
            : Alpha * Math.Sqrt(Math.Pow(fraction, -1.0 / Beta) - 1.0);
        if (HasHalo)
        {
            var halo = Halo.AsSpan();
            for (var b = halo.Length - 1; b >= 0; b--)
            {
                if (halo[b] >= fraction)
                {
                    reff = Math.Max(reff, (b + 1) * RadialCorrection.BinWidth * Alpha / HaloAlpha);
                    break;
                }
            }
        }
        var reach = reff / Math.Sqrt(Math.Clamp(AxisRatio, 1e-3, 1.0));
        // The outer halo is round and not under the wing gain; the profile is drawn out as far as either reaches. Where the
        // profile and the halo together pass the fraction is farther than either alone, which this does not chase: the halo's
        // own reach at the fraction is generous enough (its tail is the one that is long).
        var withOuter = Outer.IsNone ? reach : Math.Max(reach, Outer.RadiusAtFraction(requested));
        // A spike reaches along its line, as far as its own light stays at the fraction.
        return Spikes.IsNone ? withOuter : Math.Max(withOuter, Spikes.RadiusAtFraction(requested));
    }

    private bool HasHalo => !Halo.IsDefaultOrEmpty && HaloAlpha > 0;

    /// <summary>
    /// The profile at elliptical radius <paramref name="r"/> before its wing gain, its halo table added, never below zero:
    /// what <see cref="PixelMean"/> draws at a pixel's centre far out, over <see cref="WingFactor"/>. The one radial reading
    /// a channel's shape is measured with (<see cref="ChannelRelation"/>).
    /// </summary>
    public double UngainedAt(double r)
    {
        var r2 = r * r;
        double value;
        if (Family == StarProfileFamily.Gaussian)
        {
            var s = GaussSigma;
            value = Math.Exp(-r2 / (2.0 * s * s));
        }
        else
        {
            var a = Alpha;
            value = Math.Pow(1.0 + r2 / (a * a), -Beta);
        }
        return Math.Max(0.0, HasHalo ? value + RadialCorrection.Interpolate(Halo.AsSpan(), r * HaloAlpha / Alpha) : value);
    }

    /// <summary>
    /// The mean of the profile over pixel (<paramref name="px"/>, <paramref name="py"/>) for a star centred at
    /// (<paramref name="cx"/>, <paramref name="cy"/>), pixel (i, j) covering [i - 1/2, i + 1/2]: the builder's own quadrature
    /// (<see cref="PixelQuadrature"/>, which <see cref="MoffatPsf.PixelMean"/> integrates with) at three points an axis within
    /// two FWHM of the centre (and never under 4 px), two within four (8 px), the centre beyond, so an injected star and a
    /// subtracted one are integrated alike. A halo is added at the pixel's centre, as the builder's residual table is
    /// (<see cref="RadialCorrection.Model"/>), at the pixel centre's <see cref="WingFactor"/>, and the sum never goes below
    /// zero.
    /// </summary>
    public double PixelMean(int px, int py, double cx, double cy) => Prepare().PixelMean(px, py, cx, cy);

    /// <summary>This profile with its constants worked out once (<see cref="Prepared"/>), for drawing many pixels of one star.</summary>
    internal Prepared Prepare() => new(this);

    /// <summary>
    /// A <see cref="StarProfile"/> with what does not change from pixel to pixel worked out once: the Moffat's alpha (a power),
    /// the axis ratio's clamp and the position angle's sine and cosine, the wing gain. <see cref="At"/> and
    /// <see cref="PixelMean"/> are the profile's own, the same operations in the same order on the same values, so they
    /// return what it does to the bit; they only stop paying a power and a sine at each of a pixel's nine quadrature points.
    /// The star injector draws every pixel of every star through this (the export's cell loop spent most of its time on
    /// those transcendentals, #2688).
    /// </summary>
    internal readonly struct Prepared : IPointProfile
    {
        private readonly StarProfile _profile;
        private readonly bool _gaussian;
        private readonly bool _round;
        private readonly double _q;
        private readonly double _sin;
        private readonly double _cos;
        private readonly double _alpha;
        // a * a for a Moffat, 2 s s for a Gaussian: the divisor of r^2 in At, as the profile forms it.
        private readonly double _scale2;
        private readonly double _negBeta;
        private readonly bool _gained;
        private readonly double _gainLessOne;
        private readonly double _near2;
        private readonly double _far2;
        private readonly bool _hasHalo;
        private readonly bool _outerNone;
        private readonly bool _spikesNone;
        private readonly DiffractionSpikes.Prepared _spikes;

        public Prepared(StarProfile profile)
        {
            _profile = profile;
            _gaussian = profile.Family == StarProfileFamily.Gaussian;
            _q = Math.Clamp(profile.AxisRatio, 1e-3, 1.0);
            _round = _q >= 1.0;
            (_sin, _cos) = _round ? (0.0, 1.0) : Math.SinCos(profile.PositionAngleRad);
            _alpha = profile.Alpha;
            if (_gaussian)
            {
                var s = profile.GaussSigma;
                _scale2 = 2.0 * s * s;
            }
            else
            {
                _scale2 = _alpha * _alpha;
            }
            _negBeta = -profile.Beta;
            _gained = profile.HaloLogGain != 0.0;
            _gainLessOne = profile.HaloGain - 1.0;
            var near = Math.Max(4.0, 2.0 * profile.FwhmPx);
            var far = Math.Max(8.0, 4.0 * profile.FwhmPx);
            _near2 = near * near;
            _far2 = far * far;
            _hasHalo = profile.HasHalo;
            _outerNone = profile.Outer.IsNone;
            _spikesNone = profile.Spikes.IsNone;
            _spikes = _spikesNone ? default : profile.Spikes.Prepare();
        }

        /// <inheritdoc cref="StarProfile.At"/>
        public double At(double dx, double dy)
        {
            var r2 = EllipticalR2(dx, dy);
            var value = _gaussian ? Math.Exp(-r2 / _scale2) : Math.Pow(1.0 + r2 / _scale2, _negBeta);
            return _gained ? value * WingFactor(Math.Sqrt(r2)) : value;
        }

        private double WingFactor(double r)
        {
            if (!_gained)
            {
                return 1.0;
            }
            var t = Math.Clamp((r / _profile.FwhmPx - WingStartFwhm) / (WingFullFwhm - WingStartFwhm), 0.0, 1.0);
            return 1.0 + _gainLessOne * t * t * (3.0 - 2.0 * t);
        }

        private double EllipticalR2(double dx, double dy)
        {
            if (_round)
            {
                return dx * dx + dy * dy;
            }
            var u = dx * _cos + dy * _sin;
            var v = -dx * _sin + dy * _cos;
            return _q * u * u + v * v / _q;
        }

        /// <inheritdoc cref="StarProfile.PixelMean"/>
        public double PixelMean(int px, int py, double cx, double cy)
        {
            var dx = px - cx;
            var dy = py - cy;
            var d2 = dx * dx + dy * dy;
            var sum = d2 >= _far2 ? At(dx, dy) : PixelQuadrature.Mean(this, dx, dy, threePoints: d2 < _near2);
            if (_hasHalo)
            {
                var r = Math.Sqrt(EllipticalR2(dx, dy));
                sum = Math.Max(0.0, sum + WingFactor(r) * RadialCorrection.Interpolate(_profile.Halo.AsSpan(), r * _profile.HaloAlpha / _alpha));
            }
            // A measured halo may be negative where the drawn profile is brighter than the star; the light never is.
            var value = _outerNone ? sum : Math.Max(0.0, sum + _profile.Outer.PixelMean(dx, dy));
            // The spikes on top (R14): never negative, and nothing is added where a star has none.
            return _spikesNone ? value : value + _spikes.PixelMean(dx, dy);
        }
    }
}

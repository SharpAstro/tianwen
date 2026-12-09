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
public readonly record struct DiffractionSpikes(double AngleRad, int Lines, double Fraction, double AlphaPx, double Gamma, double WidthPx) : IPointProfile
{
    /// <summary>How far across a line, in its widths, a pixel can lie and still get light from it.</summary>
    private const double AcrossReachWidths = 2.5;

    /// <summary>True for <c>default</c> and for any set of spikes that draws nothing.</summary>
    public bool IsNone => !(Fraction > 0.0 && Lines > 0 && AlphaPx > 0.0 && Gamma > 0.0 && WidthPx > 0.0);

    /// <summary>A line's light at distance <paramref name="u"/> along it, at its centre line.</summary>
    public double AlongAt(double u) => Fraction * Math.Pow(1.0 + (u * u / (AlphaPx * AlphaPx)), -0.5 * Gamma);

    /// <summary>The point value at offset (<paramref name="dx"/>, <paramref name="dy"/>) from the star's centre; 0 for none.</summary>
    public double At(double dx, double dy)
    {
        if (IsNone)
        {
            return 0.0;
        }
        var k = 4.0 * Math.Log(2.0) / (WidthPx * WidthPx);
        var sum = 0.0;
        for (var line = 0; line < Lines; line++)
        {
            var (sin, cos) = Math.SinCos(AngleRad + (line * Math.PI / Lines));
            var u = (dx * cos) + (dy * sin);
            var v = (-dx * sin) + (dy * cos);
            sum += AlongAt(u) * Math.Exp(-k * v * v);
        }
        return sum;
    }

    /// <summary>
    /// The mean over the pixel whose centre lies at (<paramref name="dx"/>, <paramref name="dy"/>) from the star's: nothing for a
    /// pixel farther than <see cref="AcrossReachWidths"/> widths (and a pixel) across every line, where a Gaussian of the width
    /// is under 1e-7 of its centre; else the pixel quadrature at three points an axis, as a narrow line wants.
    /// </summary>
    public double PixelMean(double dx, double dy)
    {
        if (IsNone)
        {
            return 0.0;
        }
        var near = (AcrossReachWidths * WidthPx) + 1.0;
        var onAny = false;
        for (var line = 0; line < Lines && !onAny; line++)
        {
            var (sin, cos) = Math.SinCos(AngleRad + (line * Math.PI / Lines));
            onAny = Math.Abs((-dx * sin) + (dy * cos)) <= near;
        }
        return onAny ? PixelQuadrature.Mean(this, dx, dy, threePoints: true) : 0.0;
    }

    /// <summary>How far along a line its light stays at or above <paramref name="fraction"/> of the peak, pixels; 0 for none
    /// or a fraction it never reaches.</summary>
    public double RadiusAtFraction(double fraction)
    {
        if (IsNone || !(fraction > 0.0) || fraction >= Fraction)
        {
            return 0.0;
        }
        return AlphaPx * Math.Sqrt(Math.Pow(fraction / Fraction, -2.0 / Gamma) - 1.0);
    }
}

using System;

namespace TianWen.Lib.Astrometry;

/// <summary>
/// How bright the Moon makes a clear sky: the scattered moonlight of Krisciunas and Schaefer 1991 (PASP 103, 1033), V band, in
/// nanolamberts. The air the Moon's own light crosses is Kasten and Young's (1989), since the paper's airmass stops at 5 and a Moon on the
/// horizon would then light the sky about as one at 10 degrees does. Read by the cloud grade, which has to tell a sky the Moon lit from
/// one a cloud lit (<see cref="Imaging.Grading.LightGrading.MoonlitSkyCloudFrom"/>), and by <c>tools/sky-trend-probe</c>.
/// </summary>
public static class Moonlight
{
    /// <summary>The extinction of a clean night's air in magnitudes per airmass, V band: the paper's own site.</summary>
    public const double CleanAir = 0.172;

    /// <summary>
    /// A hazy night's, about twice the clean one's. More air in the way dims a low Moon and then scatters more of a high one, so the
    /// light climbs more steeply as the Moon rises: what a clean night's shape cannot explain at a dark site, a hazy night's can.
    /// </summary>
    public const double HazyAir = 0.35;

    /// <summary>The darkest natural sky, 22 magnitudes per square arcsecond, in nanolamberts.</summary>
    public const double DarkestSkyNl = 54;

    /// <summary>The least angle from the Moon the scattering law holds for; nearer than that it is read at this angle.</summary>
    private const double NearestMoonDeg = 10;

    /// <summary>The altitude a target is read at where the frame does not say.</summary>
    private const double UnknownAltitudeDeg = 50;

    /// <summary>
    /// The scattered moonlight in nanolamberts at a point of a clear sky. 0 with the Moon at or below the horizon, and where the Moon's
    /// altitude, its lit fraction or its angle from the point is not known (NaN).
    /// </summary>
    /// <param name="moonAltitudeDeg">The Moon's altitude.</param>
    /// <param name="moonIllumination">The Moon's lit fraction, 0 to 1.</param>
    /// <param name="moonSeparationDeg">The angle between the Moon and the point.</param>
    /// <param name="altitudeDeg">The point's altitude, NaN where unknown.</param>
    /// <param name="extinction">The air, in magnitudes per airmass (<see cref="CleanAir"/>, <see cref="HazyAir"/>).</param>
    public static double SkyNl(double moonAltitudeDeg, double moonIllumination, double moonSeparationDeg, double altitudeDeg, double extinction = CleanAir)
    {
        if (!(moonAltitudeDeg > 0) || !double.IsFinite(moonIllumination) || !double.IsFinite(moonSeparationDeg))
        {
            return 0;
        }
        var phase = Math.Acos(Math.Clamp(2 * moonIllumination - 1, -1, 1)) * (180 / Math.PI);
        var moon = Dimmed(3.84 + 0.026 * phase + 4e-9 * Math.Pow(phase, 4));
        var separation = Math.Max(moonSeparationDeg, NearestMoonDeg);
        var cos = Math.Cos(separation * (Math.PI / 180));
        // Off the air's molecules, then off its dust, which throws the light forward.
        var scattered = Math.Pow(10, 5.36) * (1.06 + cos * cos) + Math.Pow(10, 6.15 - separation / 40);
        return scattered * moon * Dimmed(extinction * AirOfMoon(moonAltitudeDeg))
            * (1 - Dimmed(extinction * AirOfSky(double.IsFinite(altitudeDeg) ? altitudeDeg : UnknownAltitudeDeg)));
    }

    private static double Dimmed(double magnitudes) => Math.Pow(10, -0.4 * magnitudes);

    /// <summary>The airmasses the Moon's light crosses (Kasten and Young 1989), 38 at the horizon.</summary>
    private static double AirOfMoon(double altitudeDeg)
        => 1 / (Math.Sin(altitudeDeg * (Math.PI / 180)) + 0.50572 * Math.Pow(altitudeDeg + 6.07995, -1.6364));

    /// <summary>The airmasses of sky seen towards a point, as the paper has it: 5 at the horizon.</summary>
    private static double AirOfSky(double altitudeDeg)
    {
        var sin = Math.Cos(Math.Clamp(altitudeDeg, 0, 90) * (Math.PI / 180));
        return 1 / Math.Sqrt(1 - 0.96 * sin * sin);
    }
}

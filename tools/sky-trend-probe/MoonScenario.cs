using TianWen.Lib.Astrometry;

namespace SkyTrendProbe;

/// <summary>A Moon that rises during a series, for a folder that has none. Its light is the grade's own model (<see cref="Moonlight"/>).</summary>
public sealed record MoonScenario(string Name, double Illumination, double RiseAtFraction, double RiseRateDegPerHour = 12, double MaxAltDeg = 40)
{
    /// <summary>The modelled Moon altitude at <paramref name="t"/> in a series that runs from <paramref name="start"/> to <paramref name="end"/>.</summary>
    public double AltitudeAt(DateTimeOffset t, DateTimeOffset start, DateTimeOffset end)
    {
        var rise = start + (end - start) * RiseAtFraction;
        return t < rise ? -5 : Math.Min(MaxAltDeg, (t - rise).TotalHours * RiseRateDegPerHour);
    }

    /// <summary>The factor a sky of <paramref name="darkNl"/> nanolamberts is brightened by (1 with the Moon down).</summary>
    public double SkyFactor(double moonAltDeg, double separationDeg, double objAltDeg, double darkNl)
        => 1 + Moonlight.SkyNl(moonAltDeg, Illumination, separationDeg, objAltDeg) / darkNl;

    /// <summary>A 25 % crescent and a quarter Moon, each rising mid-run and rising three quarters of the way through (before dawn).</summary>
    public static readonly IReadOnlyList<MoonScenario> All =
    [
        new("crescent-rises-mid-run", 0.25, 0.5),
        new("crescent-rises-before-dawn", 0.25, 0.75),
        new("quarter-rises-mid-run", 0.5, 0.5),
        new("quarter-rises-before-dawn", 0.5, 0.75),
    ];
}

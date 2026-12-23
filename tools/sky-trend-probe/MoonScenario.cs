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

    /// <summary>
    /// The frames under this Moon: their skies brightened by it and saying that it was there. It rises a fraction of the way through each series,
    /// so a series is one run. The Moon the night really had is not said any more, its light stays in the sky.
    /// </summary>
    public IReadOnlyList<Graded> Light(IReadOnlyList<Graded> frames, double separationDeg, double darkNl)
    {
        var span = frames.Where(f => f.Meta.ExposureStartTime != default).GroupBy(f => f.Series)
            .ToDictionary(g => g.Key, g => (Start: g.Min(f => f.Meta.ExposureStartTime), End: g.Max(f => f.Meta.ExposureStartTime)));
        return [.. frames.Select(f =>
        {
            if (f.Meta.ExposureStartTime == default || !span.TryGetValue(f.Series, out var s))
            {
                return f;
            }
            var alt = AltitudeAt(f.Meta.ExposureStartTime, s.Start, s.End);
            var factor = (float)SkyFactor(alt, separationDeg, f.Astro.ObjAltDeg, darkNl);
            var astro = f.Astro with { MoonAltDeg = alt, MoonIllum = Illumination, MoonSepDeg = separationDeg };
            return f with
            {
                Viewer = f.Viewer is { } v ? v with { SkyLevel = v.SkyLevel * factor, Covariates = Replay.CovariatesOf(astro) } : null,
                Live = f.Live is { } l ? l with { SkyLevel = l.SkyLevel * factor, Covariates = Replay.CovariatesOf(astro) } : null,
                Astro = astro,
            };
        })];
    }

    /// <summary>A 25 % crescent and a quarter Moon, each rising mid-run and rising three quarters of the way through (before dawn).</summary>
    public static readonly IReadOnlyList<MoonScenario> All =
    [
        new("crescent-rises-mid-run", 0.25, 0.5),
        new("crescent-rises-before-dawn", 0.25, 0.75),
        new("quarter-rises-mid-run", 0.5, 0.5),
        new("quarter-rises-before-dawn", 0.5, 0.75),
    ];
}

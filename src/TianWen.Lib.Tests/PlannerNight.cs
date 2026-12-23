using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Weather;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;

namespace TianWen.Lib.Tests;

/// <summary>
/// A planner with a night on it as the app computes one: Melbourne's 15th of December, targets pinned with their altitudes from civil dusk to civil dawn,
/// the handoffs between them, and an hourly forecast with an hour just after the chart's first minute.
/// </summary>
/// <remarks>
/// The sky makes the chart's hard cases by itself: NGC 253 has culminated before dusk and the Carina Nebula does after dawn, so they stand highest at either
/// end of the chart, and M42 and the Tarantula Nebula culminate at one time and one height.
/// </remarks>
internal static class PlannerNight
{
    private const double Latitude = -37.8, Longitude = 145.0;

    /// <summary>The local sidereal time at <see cref="CivilDusk"/>, in hours.</summary>
    private const double SiderealAtDusk = 1.44;

    public static readonly DateTimeOffset CivilDusk = new DateTimeOffset(2025, 12, 15, 21, 10, 0, TimeSpan.FromHours(11));

    /// <summary>When the scene is looked at: a while into the night.</summary>
    public static readonly DateTimeOffset Now = CivilDusk.AddMinutes(110);

    private static readonly (string Name, double Ra, double Dec)[] Sky =
    [
        ("NGC 253, the Sculptor Galaxy", 0.79, -25.29), ("NGC 1365", 3.56, -36.14), ("M42, the Orion Nebula", 5.59, -5.39),
        ("NGC 2070, the Tarantula Nebula", 5.64, -69.1), ("NGC 3372, the Carina Nebula", 10.75, -59.87), ("NGC 5139, Omega Centauri", 13.45, -47.48),
        ("NGC 2997, a spiral in Antlia", 9.76, -31.19), ("NGC 2264, the Cone Nebula", 6.68, 9.89), ("M83, the Southern Pinwheel Galaxy", 13.62, -29.87),
    ];

    /// <summary>The names of the targets of <see cref="Build"/>, in the order they are pinned.</summary>
    public static ImmutableArray<string> Names { get; } = [.. Sky.Select(static o => o.Name)];

    public static PlannerState Build(int targets = 5, bool weather = true)
    {
        var (dark, dawn, civilDawn) = (CivilDusk.AddMinutes(78), CivilDusk.AddMinutes(412), CivilDusk.AddMinutes(490));
        var profiles = Sky[..targets].Select(o => (o.Name, o.Ra, o.Dec, Profile: Enumerable.Range(0, 50).Select(i => CivilDusk.AddMinutes(10 * i))
            .Select(t => (Time: t, Alt: AltitudeAt(o.Ra, o.Dec, t))).ToList())).ToArray();
        var scored = profiles.Select((o, i) => new ScoredTarget(new Target(o.Ra, o.Dec, o.Name, null), (Half)1.0, (Half)1.0,
            new Dictionary<RaDecEventTime, RaDecEventInfo>(), dark.AddMinutes(60 * i), TimeSpan.FromMinutes(60), o.Profile.Max(static p => p.Alt))).ToArray();
        HourlyWeatherForecast[] hours = [.. Enumerable.Range(-2, 13).Select(static h => new HourlyWeatherForecast(CivilDusk.AddMinutes(-10).AddHours(h), CloudCover: 20,
            Precipitation: 0, Temperature: 14, Humidity: 62 + 3 * h, DewPoint: 9, WindSpeed: 3, WindGust: 5, WindDirection: 270, Visibility: 20000, WeatherCode: 1,
            WindSpeed250hPa: 20))];
        var state = new PlannerState
        {
            AstroDark = dark, AstroTwilight = dawn,
            CivilSet = CivilDusk, NauticalSet = CivilDusk.AddMinutes(37), NauticalRise = civilDawn.AddMinutes(-37), CivilRise = civilDawn,
            SiteLatitude = Latitude, SiteLongitude = Longitude, SiteTimeZone = CivilDusk.Offset, MinHeightAboveHorizon = 20,
            // M42, which the handoffs leave a quarter of an hour: its details warn of the short window.
            SelectedTargetIndex = 2,
            TonightsBest = [.. scored],
            ScoredTargets = scored.ToImmutableDictionary(static s => s.Target),
            Proposals = [.. scored.Select(static s => new ProposedObservation(s.Target))],
            AltitudeProfiles = scored.Zip(profiles).ToImmutableDictionary(static p => p.First.Target, static p => p.Second.Profile),
            WeatherForecast = weather ? hours : null,
            WeatherForecastOrigin = weather ? new ExtendedForecast(hours, "Open-Meteo", null, null, IncludesOpenMeteo: true) : null,
        };
        PlannerActions.RecomputeHandoffSliders(state);
        return state;
    }

    /// <summary>How high a place in the sky stands at a time of this night, in degrees.</summary>
    public static double AltitudeAt(double ra, double dec, DateTimeOffset time)
    {
        var hourAngle = (SiderealAtDusk + (time - CivilDusk).TotalHours * 1.0027379 - ra) * Math.PI / 12.0;
        var (latitude, declination) = (Latitude * Math.PI / 180.0, dec * Math.PI / 180.0);
        return Math.Asin(Math.Sin(latitude) * Math.Sin(declination) + Math.Cos(latitude) * Math.Cos(declination) * Math.Cos(hourAngle)) * 180.0 / Math.PI;
    }
}

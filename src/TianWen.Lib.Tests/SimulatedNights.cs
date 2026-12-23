using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Tests;

/// <summary>
/// The lights of whole nights as one camera grades them from one site, for any day of a lunation: nine dark hours, one to three targets, a
/// town's glow towards the horizon, the camera's offset and that day's Moon. What the grading says of a clear night under a Moon can be
/// counted on them, which the recorded nights are too few for.
/// </summary>
/// <remarks>
/// The moonlight is drawn with OTHER air than <see cref="Astrometry.Moonlight"/> holds: an extinction of its own, dust that throws half to three times
/// as much light forward, molecules of another depth. A rule that only takes its own model back out would pass on skies drawn by that model and
/// fail here, as it would under a real sky. The level's noise from frame to frame is what the recorded nights show (0.08 to 0.21 %,
/// docs/measurements/moonlit-sky-2026-12.md).
/// </remarks>
internal static class SimulatedNights
{
    private const double DarkHours = 9;
    private const double LunationDays = 29.53;
    private const double DarkZenithCounts = 1500;
    private const double LevelNoise = 0.0015;
    private static readonly int[] TargetsOfANight = [1, 1, 2, 3];

    /// <summary>The evening of a night that is asked for without one.</summary>
    public static readonly DateOnly Evening = new(2026, 7, 6);

    /// <summary>Where the nights are taken: the dark zenith in magnitudes per square arcsecond, and what the camera's offset and the town's glow at two airmasses are of its counts.</summary>
    public readonly record struct Site(double Magnitude, double Offset, double TownGlow)
    {
        public static Site Of(double magnitude, int seed)
        {
            var random = new Random(seed);
            return new Site(magnitude, Between(random, 0, 0.5), Between(random, 0.25, 0.9));
        }
    }

    /// <summary>When a cloud lit from below is over the night.</summary>
    public enum CloudOver { APassingBank, TheRestOfTheNight, SinceMoonrise }

    /// <summary>A clear night, its lights in the order they were taken.</summary>
    public static LightGrade[] Clear(Random random, in Site site, double lunationDay, double subMinutes, DateOnly evening)
    {
        var illumination = (1 - Math.Cos(2 * Math.PI * lunationDay / LunationDays)) / 2;
        // In hours from local midnight: a new Moon is highest at noon, a full one at midnight.
        var transit = lunationDay / LunationDays * 24 - 12;
        var highest = Between(random, 35, 75);
        var air = (Extinction: Between(random, 0.12, 0.35), Dust: Between(random, 0.5, 3), Molecules: Between(random, 0.85, 1.2));
        var targets = new (double FromMoonDeg, double HighestDeg, double OffHours)[TargetsOfANight[random.Next(TargetsOfANight.Length)]];
        for (var t = 0; t < targets.Length; t++)
        {
            targets[t] = (Between(random, 25, 140), Between(random, 45, 88), Between(random, -2.5, 2.5));
        }
        var dark = Nanolamberts(site.Magnitude);
        var lights = new LightGrade[(int)(DarkHours * 60 / subMinutes)];
        var dusk = new DateTimeOffset(evening, new TimeOnly(10, 0), TimeSpan.Zero);
        for (var i = 0; i < lights.Length; i++)
        {
            var hour = DarkHours * i / lights.Length - DarkHours / 2;
            var fromTransit = ((hour - transit + 12) % 24 + 24) % 24 - 12;
            var moonAltitude = Math.Asin(Math.Clamp(Math.Sin(Radians(highest)) * Math.Cos(Radians(fromTransit * 15)) - 0.12, -1, 1)) * (180 / Math.PI);
            var target = i * targets.Length / lights.Length;
            var (fromMoon, targetHighest, off) = targets[target];
            var middle = DarkHours * (target + 0.5) / targets.Length - DarkHours / 2;
            var altitude = Math.Max(25, targetHighest - 9 * Math.Abs(hour - middle + off));
            var sky = dark * (1 + site.TownGlow * (AirOfSky(altitude) - 1)) + Moon(moonAltitude, illumination, fromMoon, altitude, air);
            var counts = DarkZenithCounts * (site.Offset + sky / dark) * (1 + LevelNoise * Normal(random));
            lights[i] = new LightGrade(
                new LightGradeKey(4, 4, SensorType.Monochrome, "", $"T{target}", (long)(subMinutes * 60_000), 1), new FrameMetrics(2f, 2.2f, 0.1f, 1000), 10f,
                Patchiness: 1f, SkyLevel: (float)counts, Night: evening, Taken: dusk.AddMinutes(i * subMinutes),
                SiteLatitude: LightGradingTests.SiteLat, SiteLongitude: LightGradingTests.SiteLon,
                Covariates: Pointing(altitude, moonAltitude, illumination, fromMoon));
        }
        return lights;
    }

    /// <summary>Clear nights spread over one lunation, each from a site of its own of that darkness: the same nights for the same arguments.</summary>
    public static IEnumerable<LightGrade[]> Lunation(double magnitude, double subMinutes, int nights = 30)
    {
        for (var n = 0; n < nights; n++)
        {
            yield return Clear(new Random(5000 + n), Site.Of(magnitude, 300 + n), n * LunationDays / nights, subMinutes, Evening);
        }
    }

    /// <summary>
    /// <paramref name="night"/> under a cloud lit from below, 1.9 to 3.5 times as bright as the clear sky and uneven by 15 %, and which of its lights that
    /// covers. Null for <see cref="CloudOver.SinceMoonrise"/> on a night with no Moon.
    /// </summary>
    public static (LightGrade[] Lights, bool[] Cloudy)? Clouded(Random random, LightGrade[] night, CloudOver when)
    {
        var from = when is CloudOver.SinceMoonrise
            ? Array.FindIndex(night, static g => g.Covariates.MoonUp)
            : random.Next(night.Length / 4, 3 * night.Length / 4);
        if (from < 0)
        {
            return null;
        }
        var to = when is CloudOver.APassingBank ? Math.Min(night.Length, from + random.Next(night.Length / 9, night.Length / 4)) : night.Length;
        var brighter = Between(random, 1.9, 3.5);
        var lights = new LightGrade[night.Length];
        var cloudy = new bool[night.Length];
        for (var i = 0; i < night.Length; i++)
        {
            cloudy[i] = i >= from && i < to;
            lights[i] = cloudy[i] ? night[i] with { SkyLevel = (float)(night[i].SkyLevel * brighter * Between(random, 0.85, 1.15)) } : night[i];
        }
        return (lights, cloudy);
    }

    /// <summary>
    /// <paramref name="night"/> with a haze that brightens its sky by 15 to 100 % over 10 to 60 minutes and stays, and the light it begins with. Two times in
    /// three it begins as the Moon rises where an hour of the night went before, which is when the two are hardest to tell apart.
    /// </summary>
    public static (LightGrade[] Lights, int From) Hazed(Random random, LightGrade[] night, double subMinutes)
    {
        var moonrise = Array.FindIndex(night, static g => g.Covariates.MoonUp);
        var from = moonrise * subMinutes > 70 && random.NextDouble() < 0.67 ? moonrise : random.Next(night.Length / 5, 4 * night.Length / 5);
        var over = Between(random, 10, 60) / subMinutes;
        var most = Between(random, 0.15, 1);
        return ([.. night.Select((g, i) => g with { SkyLevel = (float)(g.SkyLevel * (1 + most * Math.Clamp((i - from) / over, 0, 1))) })], from);
    }

    /// <summary>The same lights saying nothing of where they pointed: the Moon is then no part of what is read, as it was before 2026-12-22.</summary>
    public static LightGrade[] WithoutItsMoon(LightGrade[] night) => [.. night.Select(static g => g with { Covariates = default })];

    /// <summary>Each light's verdict as it landed, against the lights before it (<see cref="LiveCloudJudge"/>).</summary>
    public static LightGradeVerdict[] AsTheyLand(LightGrade[] night, ImmutableArray<LightGradeReference> references = default)
    {
        var judge = new LiveCloudJudge(references);
        return [.. night.Select((g, i) => judge.Add($"f{i}", g) ?? throw new InvalidOperationException("a graded light has a verdict"))];
    }

    /// <summary>Each light's verdict with the whole night graded, as the viewer and the stacker read it.</summary>
    public static LightGradeVerdict[] AllAtOnce(LightGrade[] night, ImmutableArray<LightGradeReference> references = default)
    {
        var grades = Table(night);
        return [.. night.Select(g => LightGrading.Verdict(grades, g, references, selfFit: false))];
    }

    /// <summary>A night's lights as the grade table holds them.</summary>
    public static ImmutableDictionary<string, LightGrade> Table(LightGrade[] night)
        => night.Select(static (g, i) => KeyValuePair.Create($"f{i}", g)).ToImmutableDictionary(StringComparer.Ordinal);

    /// <summary>The rig's clear nights on file after <paramref name="count"/> clear nights before <see cref="Evening"/>, each graded against the ones before it.</summary>
    public static ImmutableArray<LightGradeReference> OnFile(int seed, in Site site, double subMinutes, int count = LightGrading.MaxReferenceNightsPerRig)
    {
        var random = new Random(seed);
        ImmutableArray<LightGradeReference> onFile = [];
        for (var n = count; n > 0; n--)
        {
            var night = Clear(random, site, random.Next(30), subMinutes, Evening.AddDays(-7 * n));
            onFile = LightGrading.MergeReferences(onFile, LightGrading.ClearNights(Table(night), onFile));
        }
        return onFile;
    }

    /// <summary>How long the longest run of <paramref name="cloud"/> lasts, in minutes: what a session leaves a target for.</summary>
    public static double LongestSpell(IEnumerable<bool> cloud, double subMinutes)
    {
        var (run, longest) = (0, 0);
        foreach (var isCloud in cloud)
        {
            run = isCloud ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        return longest * subMinutes;
    }

    /// <summary>Where a light pointed and what the Moon did, with nothing else known.</summary>
    public static SkyCovariates Pointing(double altitudeDeg, double moonAltitudeDeg, double moonIllumination, double moonSeparationDeg)
        => new(double.NaN, double.NaN, double.NaN, altitudeDeg, double.NaN, double.NaN, false, double.NaN,
            moonAltitudeDeg, moonIllumination, moonSeparationDeg, double.NaN, double.NaN, double.NaN);

    /// <summary>A sky's brightness in nanolamberts from its magnitudes per square arcsecond (Garstang 1989).</summary>
    public static double Nanolamberts(double magnitude) => 34.08 * Math.Exp(20.7233 - 0.92104 * magnitude);

    private static double Moon(double moonAltitude, double illumination, double separation, double altitude, (double Extinction, double Dust, double Molecules) air)
    {
        if (moonAltitude <= 0)
        {
            return 0;
        }
        var phase = Math.Acos(Math.Clamp(2 * illumination - 1, -1, 1)) * (180 / Math.PI);
        var light = Dimmed(3.84 + 0.026 * phase + 4e-9 * Math.Pow(phase, 4));
        var cos = Math.Cos(Radians(separation));
        var scattered = air.Molecules * Math.Pow(10, 5.36) * (1.06 + cos * cos) + air.Dust * Math.Pow(10, 6.15 - separation / 40);
        var airOfMoon = 1 / (Math.Sin(Radians(moonAltitude)) + 0.50572 * Math.Pow(moonAltitude + 6.07995, -1.6364));
        return scattered * light * Dimmed(air.Extinction * airOfMoon) * (1 - Dimmed(air.Extinction * AirOfSky(altitude)));
    }

    private static double AirOfSky(double altitude)
    {
        var sin = Math.Cos(Radians(altitude));
        return 1 / Math.Sqrt(1 - 0.96 * sin * sin);
    }

    private static double Dimmed(double magnitudes) => Math.Pow(10, -0.4 * magnitudes);

    private static double Radians(double degrees) => degrees * (Math.PI / 180);

    private static double Between(Random random, double from, double to) => from + random.NextDouble() * (to - from);

    private static double Normal(Random random) => Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
}

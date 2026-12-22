using System;
using System.Collections.Immutable;
using System.Linq;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Imaging.Stacking;
using Xunit;
using static TianWen.Lib.Tests.SimulatedNights;

namespace TianWen.Lib.Tests;

/// <summary>
/// The Moon's light is told from a cloud's. A sky is read against its night's darkest tenth, taken with the Moon down where it is down for part of the
/// night, so under a dark sky a clear light with a bright Moon up stands two to twenty times over it: read by that alone, a session left clear targets
/// for cloud and the stacker threw their lights away.
/// </summary>
public class MoonlitSkyGradingTests
{
    private const float DarkSky = 1000f;
    private const double CountsPerNl = 5;
    private const double Illumination = 0.9;
    private const double Separation = 60;
    private const double Altitude = 60;
    private static readonly DateOnly EarlierNight = new(2026, 6, 1);
    private static readonly DateOnly LaterNight = new(2026, 6, 20);
    private static readonly LightGradeKey Rig = new(4, 4, SensorType.Monochrome, "", "", 300_000, 1);

    /// <summary>The clear sky's counts with the Moon at <paramref name="moonAltitude"/>.</summary>
    private static float ClearSky(double moonAltitude) => (float)(DarkSky + CountsPerNl * Moonlight.SkyNl(moonAltitude, Illumination, Separation, Altitude));

    /// <summary>A light <paramref name="minute"/> minutes into the night, its sky <paramref name="brighter"/> times the clear one under that Moon.</summary>
    private static LightGrade Light(int minute, double moonAltitude, double brighter = 1)
        => new(Rig with { ObjectKey = "T" }, new FrameMetrics(2f, 2.2f, 0.1f, 1000), 10f, Patchiness: 1f, SkyLevel: (float)(ClearSky(moonAltitude) * brighter),
            Night: Evening, Taken: new DateTimeOffset(Evening, new TimeOnly(10, 0), TimeSpan.Zero).AddMinutes(minute),
            SiteLatitude: LightGradingTests.SiteLat, SiteLongitude: LightGradingTests.SiteLon,
            Covariates: Pointing(Altitude, moonAltitude, Illumination, Separation));

    /// <summary>100 minutes of dark sky, then a Moon that climbs to 60 degrees in 4 hours, in 5 minute lights.</summary>
    private static LightGrade[] ANightTheMoonRisesOn(double brighterSinceMoonrise = 1)
        => [.. Enumerable.Range(0, 20).Select(i => Light(5 * i, -10)), .. Enumerable.Range(1, 48).Select(i => Light(95 + 5 * i, 1.25 * i, brighterSinceMoonrise))];

    /// <summary>20 lights all taken under the one Moon.</summary>
    private static LightGrade[] ANightUnderOneMoon(double moonAltitude, double brighter = 1)
        => [.. Enumerable.Range(0, 20).Select(i => Light(5 * i, moonAltitude, brighter))];

    private static LightGradeReference OnFile(DateOnly night, double moonAltitude, bool knowsItsMoon = true)
        => new(Rig, "", LightGradingTests.SiteLat, LightGradingTests.SiteLon, night, [], ClearSky(moonAltitude),
            knowsItsMoon ? (float)Moonlight.SkyNl(moonAltitude, Illumination, Separation, Altitude) : float.NaN, knowsItsMoon ? (float)CountsPerNl : float.NaN);

    /// <summary>
    /// What a session does with it: over a lunation of clear nights no light reads as cloud as it lands, at any site. The same lights read without the Moon,
    /// as they were, leave the target (15 minutes of cloud) on many of them, and the darker the site the more.
    /// </summary>
    [Theory]
    [InlineData(19.5, 4)]
    [InlineData(20.5, 8)]
    [InlineData(21.5, 10)]
    [InlineData(22.0, 10)]
    public void NoClearNightOfALunationIsLeftForCloud(double magnitude, int leftWithoutIt)
    {
        var (left, bright, before) = (0, 0, 0);
        foreach (var night in Lunation(magnitude, subMinutes: 10))
        {
            var verdicts = AsTheyLand(night);
            bright += verdicts.Count(static v => v.BrightSky);
            left += LongestSpell(verdicts.Select(static v => LiveCloudJudge.IsCloud(v)), 10) >= 15 ? 1 : 0;
            before += LongestSpell(AsTheyLand(WithoutItsMoon(night)).Select(static v => v.BrightSky), 10) >= 15 ? 1 : 0;
        }

        bright.ShouldBe(0, "no light of a clear night is too bright for its Moon");
        left.ShouldBe(0, "no clear night has 15 minutes of cloud in it, by any measure");
        before.ShouldBeGreaterThanOrEqualTo(leftWithoutIt, "the same nights with the Moon left out of it");
    }

    /// <summary>
    /// The cloud itself is still seen: of the lights the plain measure called on a cloudy night, nearly all of a passing bank's, and most of a cloud's that
    /// stays, whose own frames are then the most of what the night has to read its Moon from.
    /// </summary>
    [Theory]
    [InlineData(false, 0.95)]
    [InlineData(true, 0.75)]
    public void ACloudOverAMoonlitNightIsStillCalled(bool stays, double share)
    {
        var when = stays ? CloudOver.TheRestOfTheNight : CloudOver.APassingBank;
        var (called, before) = (0, 0);
        foreach (var magnitude in new[] { 19.5, 21.5 })
        {
            var n = 0;
            foreach (var night in Lunation(magnitude, subMinutes: 10))
            {
                if (Clouded(new Random(9000 + n++), night, when) is not var (lights, cloudy))
                {
                    continue;
                }
                called += AsTheyLand(lights).Where((v, i) => cloudy[i] && v.BrightSky).Count();
                before += AsTheyLand(WithoutItsMoon(lights)).Where((v, i) => cloudy[i] && v.BrightSky).Count();
            }
        }

        before.ShouldBeGreaterThan(400);
        called.ShouldBeGreaterThanOrEqualTo((int)(share * before));
    }

    /// <summary>
    /// The sky's trend reads a rise a haze would make, and a Moon that rises or sets makes one too. On clear nights it alarms for the Moon no more, and on
    /// the same nights a haze that comes on is still seen.
    /// </summary>
    [Theory]
    [InlineData(5, 0.35)]
    [InlineData(10, 0.25)]
    public void TheMoonIsNoRiseOfTheSkyAndAHazeStillIs(int subMinutes, double share)
    {
        var (alarms, before, seen, hazy) = (0, 0, 0, 0);
        foreach (var magnitude in new[] { 20.5, 21.5 })
        {
            var n = 0;
            foreach (var night in Lunation(magnitude, subMinutes))
            {
                alarms += AsTheyLand(night).Count(static v => v.SkyRising);
                before += AsTheyLand(WithoutItsMoon(night)).Count(static v => v.SkyRising);
                var (lights, from) = Hazed(new Random(9000 + n++), night, subMinutes);
                var firstHour = AsTheyLand(lights)[from..Math.Min(lights.Length, from + 60 / subMinutes)];
                hazy += firstHour.Length;
                seen += firstHour.Count(static v => v.SkyRising);
            }
        }

        alarms.ShouldBeLessThanOrEqualTo(1);
        before.ShouldBeGreaterThan(20, "the same nights with the Moon left out of it");
        ((double)seen / hazy).ShouldBeGreaterThan(share, "of the lights in a haze's first hour");
    }

    /// <summary>
    /// A setting Moon takes its light with it and then leaves the sky where it is, which is over the line the sky had been falling along. With the Moon's part
    /// allowed for only while it was up, the lights after moonset were a rise of the sky, up to eight in a row, on 9 of 120 simulated clear nights at 21.5 mag.
    /// </summary>
    [Fact]
    public void TheSkyThatStopsFallingWhenTheMoonHasSetIsNoRise()
    {
        LightGrade[] night = [.. Enumerable.Range(0, 60).Select(i => Light(5 * i, 40 - i))];
        var set = Array.FindIndex(night, static g => !g.Covariates.MoonUp);
        night[set - 12].SkyLevel.ShouldBeGreaterThan(2f * night[set].SkyLevel, "the sky fell with the Moon");

        var landed = AsTheyLand(night);

        landed.ShouldAllBe(static v => v.Causes == GradeCause.None);
        landed.ShouldAllBe(static v => !v.SkyRising);
        landed[set + 2].SkyOverTrend.ShouldBeGreaterThan(1 + LightGrading.SkyRiseFrom, "over its line it does stand");
        AsTheyLand(WithoutItsMoon(night)).Count(static v => v.SkyRising).ShouldBeGreaterThanOrEqualTo(2, "the same lights with the Moon left out of it");
    }

    /// <summary>A clear light under a bright Moon is several times its night's darkest and about what its Moon makes it; one as far over that again is cloud, and says both.</summary>
    [Fact]
    public void ALightIsReadAgainstWhatItsOwnMoonlightAddsToTheNight()
    {
        var night = ANightTheMoonRisesOn();
        var cloud = Light(342, 60, brighter: 2);
        var grades = Table([.. night, cloud]);

        foreach (var light in night)
        {
            LightGrading.Verdict(grades, light).Causes.ShouldBe(GradeCause.None, $"clear, the Moon at {light.Covariates.MoonAltitudeDeg} degrees");
        }
        var highest = LightGrading.Verdict(grades, night[^1]);
        highest.NightSky.ShouldBeGreaterThan(3f);
        highest.OverMoonlight.ShouldBeInRange(0.8f, 1.05f);
        LightGrading.Verdict(grades, night[0]).OverMoonlight.ShouldBe(float.NaN, "with the Moon down the night's darkest is all there is to read against");

        var verdict = LightGrading.Verdict(grades, cloud);
        verdict.Causes.ShouldBe(GradeCause.Cloud);
        verdict.OverMoonlight.ShouldBeInRange(1.6f, 2.1f);
        LightGrading.CloudInWords(verdict).ShouldBe(FormattableString.Invariant(
            $"Cloud: the sky is {verdict.NightSky:0.0}x as bright as the night's darkest, {verdict.OverMoonlight:0.0}x what the Moon explains"));
    }

    /// <summary>A light that does not say where it pointed has no moonlight to be read against, and is judged by its night's darkest alone, as before.</summary>
    [Fact]
    public void ALightThatDoesNotSayWhereItPointedIsReadByTheNightsDarkestAlone()
    {
        var night = ANightTheMoonRisesOn();
        var lost = night[^1] with { Covariates = Pointing(double.NaN, 60, Illumination, double.NaN) };
        var grades = Table([.. night[..^1], lost]);

        var verdict = LightGrading.Verdict(grades, lost);

        verdict.OverMoonlight.ShouldBe(float.NaN);
        verdict.BrightSky.ShouldBeTrue();
        LightGrading.CloudInWords(verdict).ShouldNotContain("Moon");
    }

    /// <summary>
    /// A night cloudy since its Moon rose has only cloud to read its moonlight from, so by itself it explains the cloud by the Moon (docs/plans/stacking.md
    /// names it as what the night alone cannot tell). A clear night of the rig on file knows what a nanolambert adds, and then it is called.
    /// </summary>
    [Fact]
    public void ACloudSinceMoonriseIsToldByWhatTheRigsClearNightsSayMoonlightAdds()
    {
        var night = ANightTheMoonRisesOn(brighterSinceMoonrise: 2.5);
        var grades = Table(night);
        ImmutableArray<LightGradeReference> onFile = [OnFile(EarlierNight, -10)];
        var underAHighMoon = night[^20..];

        underAHighMoon.ShouldAllBe(g => !LightGrading.Verdict(grades, g).BrightSky, "by itself the night takes its cloud for moonlight");
        foreach (var light in underAHighMoon)
        {
            var verdict = LightGrading.Verdict(grades, light, onFile);
            verdict.Causes.ShouldBe(GradeCause.Cloud);
            verdict.ReferenceNight.ShouldBe(default, "the night's own dark hours are its baseline; only what the Moon adds comes from the file");
        }
        var clear = ANightTheMoonRisesOn();
        var clearGrades = Table(clear);
        clear.ShouldAllBe(g => LightGrading.Verdict(clearGrades, g, onFile).Causes == GradeCause.None, "clear, it is not called with the file either");
    }

    /// <summary>
    /// A night moonlit from its first light, against a clear night of the rig taken in the dark: four times as bright and clear, for the reference knows what
    /// this Moon adds. Twice that again is cloud, judged against that night.
    /// </summary>
    [Fact]
    public void AMoonlitNightIsComparedWithADarkNightOnFileByWhatItsMoonAdds()
    {
        ImmutableArray<LightGradeReference> onFile = [OnFile(EarlierNight, -10)];
        var clear = ANightUnderOneMoon(60);
        clear[0].SkyLevel.ShouldBeGreaterThan(LightGrading.NightSkyCloudFrom * DarkSky);

        var verdict = LightGrading.Verdict(Table(clear), clear[0], onFile);
        verdict.Causes.ShouldBe(GradeCause.None);
        verdict.CloudUnjudged.ShouldBeFalse("a night that knows what the Moon adds can say this one is clear");

        var cloudy = ANightUnderOneMoon(60, brighter: 2);
        var called = LightGrading.Verdict(Table(cloudy), cloudy[0], onFile);
        called.Causes.ShouldBe(GradeCause.Cloud);
        called.ReferenceNight.ShouldBe(EarlierNight);
        called.OverMoonlight.ShouldBe(2f, 0.01f);
        LightGrading.CloudInWords(called).ShouldEndWith("2.0x what the Moon explains; no clear frame in this run: judged against 2026-06-01");
    }

    /// <summary>
    /// A night written before the moonlight was kept with it says nothing of a night under another Moon: it cannot call one clear, and the verdict says that
    /// cloud was judged on that night alone. What no Moon could make of its sky is still called against it.
    /// </summary>
    [Fact]
    public void ANightOnFileThatDoesNotKnowItsMoonCannotCallAMoonlitNightClear()
    {
        ImmutableArray<LightGradeReference> onFile = [OnFile(EarlierNight, -10, knowsItsMoon: false)];
        var clear = ANightUnderOneMoon(60);

        var verdict = LightGrading.Verdict(Table(clear), clear[0], onFile);
        verdict.Causes.ShouldBe(GradeCause.None);
        verdict.CloudUnjudged.ShouldBeTrue();

        var beyondAnyMoon = ANightUnderOneMoon(60, brighter: 8);
        LightGrading.Verdict(Table(beyondAnyMoon), beyondAnyMoon[0], onFile).ReferenceNight.ShouldBe(EarlierNight);
        var dark = ANightUnderOneMoon(-10);
        LightGrading.Verdict(Table(dark), dark[0], onFile).CloudUnjudged.ShouldBeFalse("a dark night is read against it as it always was");
    }

    /// <summary>A dark night in cloud is darker than a clear one under the Moon, so the moonlight of a night on file is taken out of what the dark one is read against.</summary>
    [Fact]
    public void ADarkCloudyNightIsCalledAgainstAMoonlitNightOnFile()
    {
        ImmutableArray<LightGradeReference> onFile = [OnFile(EarlierNight, 60)];
        var cloudy = ANightUnderOneMoon(-10, brighter: 2.5);
        cloudy[0].SkyLevel.ShouldBeLessThan(onFile[0].NightDarkestSky, "it is the darker of the two");

        var verdict = LightGrading.Verdict(Table(cloudy), cloudy[0], onFile);
        verdict.Causes.ShouldBe(GradeCause.Cloud);
        verdict.ReferenceNight.ShouldBe(EarlierNight);

        var clear = ANightUnderOneMoon(-10);
        LightGrading.Verdict(Table(clear), clear[0], onFile).Causes.ShouldBe(GradeCause.None);
    }

    /// <summary>Of several nights on file the newest under about the same Moon is asked, and one under another Moon only where there is none.</summary>
    [Fact]
    public void TheNightOnFileUnderTheSameMoonIsAskedFirst()
    {
        var dark = ANightUnderOneMoon(-10, brighter: 2.5);
        var moonlit = ANightUnderOneMoon(60, brighter: 2.5);
        DateOnly Asked(LightGrade[] night, params ImmutableArray<LightGradeReference> onFile) => LightGrading.Verdict(Table(night), night[0], onFile).ReferenceNight;

        Asked(dark, OnFile(EarlierNight, -10), OnFile(LaterNight, 60)).ShouldBe(EarlierNight);
        Asked(moonlit, OnFile(LaterNight, -10), OnFile(EarlierNight, 60)).ShouldBe(EarlierNight);
        Asked(dark, OnFile(EarlierNight, -10), OnFile(LaterNight, -10)).ShouldBe(LaterNight, "the newest of two alike");
        Asked(moonlit, OnFile(EarlierNight, -10), OnFile(LaterNight, -10, knowsItsMoon: false)).ShouldBe(EarlierNight, "the one that knows what the Moon adds");
    }

    /// <summary>
    /// A clear night the Moon rises on is recorded, with the moonlight its darkest sky held and what a nanolambert added. Read without the Moon most of its lights
    /// were cloud, so a rig used only on such nights never got a clear night on file.
    /// </summary>
    [Fact]
    public void AClearNightTheMoonRisesOnIsRecordedWithWhatItsMoonAdded()
    {
        var night = ANightTheMoonRisesOn();

        var made = LightGrading.ClearNights(Table(night)).ShouldHaveSingleItem();

        made.Night.ShouldBe(Evening);
        made.NightDarkestSky.ShouldBe(DarkSky);
        made.Moonlight.ShouldBe(0f);
        made.MoonResponse.ShouldBe((float)CountsPerNl, 0.01f);
        LightGrading.ClearNights(Table(WithoutItsMoon(night))).ShouldBeEmpty("the same lights with the Moon left out of it");

        var underOneMoon = LightGrading.ClearNights(Table(ANightUnderOneMoon(60))).ShouldHaveSingleItem();
        underOneMoon.Moonlight.ShouldBe((float)Moonlight.SkyNl(60, Illumination, Separation, Altitude), 0.01f);
        underOneMoon.MoonResponse.ShouldBe(float.NaN, "every light held the same moonlight, so none says what more of it adds");
    }

    /// <summary>The same rig under two skies is no comparison, and a night that does not say where it was taken is under neither.</summary>
    [Fact]
    public void ANightOfAnUnknownSiteIsNotRecordedAndNothingIsReadAgainstOne()
    {
        LightGrade[] nowhere = [.. ANightUnderOneMoon(-10, brighter: 2.5).Select(static g => g with { SiteLatitude = double.NaN, SiteLongitude = double.NaN })];
        var unknown = OnFile(EarlierNight, -10) with { SiteLatitude = double.NaN, SiteLongitude = double.NaN };

        var verdict = LightGrading.Verdict(Table(nowhere), nowhere[0], [unknown]);
        verdict.ReferenceNight.ShouldBe(default);
        verdict.CloudUnjudged.ShouldBeTrue();
        LightGrading.ClearNights(Table(nowhere)).ShouldBeEmpty();
        LightGrading.MergeReferences([unknown], [OnFile(LaterNight, -10)]).Select(static r => r.Night).ShouldBe([LaterNight], "one an older program wrote is dropped");
    }
}

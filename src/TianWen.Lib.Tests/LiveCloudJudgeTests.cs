using System;
using System.Collections.Immutable;
using System.Linq;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>The session's per-frame cloud question (#1977), answered by the viewer grade's own measures.</summary>
public class LiveCloudJudgeTests
{
    private static Image Frame()
        => new([new float[4, 4]], BitDepth.Int16, 65535f, 0f, 0f,
            new ImageMeta("FLI", DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(300), FrameType.Light, "",
                9f, 9f, 530, FocuserPositions.None, Filter.Luminance, 1, 1, -25f, SensorType.Monochrome, 0, 0,
                RowOrder.TopDown, float.NaN, float.NaN));

    private static LightGrade Graded(float patchiness)
        => new(LightGradeKey.Of(Frame()), new FrameMetrics(2f, 2.2f, 0.1f, 1000), 10f, patchiness);

    [Fact]
    public void AClearRunReadsClearThenAPatchyFrameReadsCloudAndTheNextClearOneClearAgain()
    {
        var judge = new LiveCloudJudge();
        for (var i = 0; i < 10; i++)
        {
            LiveCloudJudge.IsCloud(judge.Add($"c{i}", Graded(1f + i * 0.01f))).ShouldBeFalse();
        }

        var cloudy = judge.Add("cloudy", Graded(9f));
        cloudy.ShouldNotBeNull();
        LiveCloudJudge.IsCloud(cloudy).ShouldBeTrue();

        LiveCloudJudge.IsCloud(judge.Add("after", Graded(1.02f))).ShouldBeFalse();
        judge.Grades.Count.ShouldBe(12);
    }

    /// <summary>
    /// The judge holds no night to fit: without a stored model it reads no veil term (the viewer's self-fit is the viewer's),
    /// so a thin veil over a night's last frames is not called cloud here.
    /// </summary>
    [Fact]
    public void AThinVeilIsNotReadWithoutAStoredModel()
    {
        var judge = new LiveCloudJudge();
        var night = LightGradingTests.SyntheticSkyNight(300, veilFrom: 266);
        for (var i = 0; i < night.Length; i++)
        {
            LiveCloudJudge.IsCloud(judge.Add($"f{i}", night[i])).ShouldBeFalse($"frame {i}");
        }
    }

    /// <summary>
    /// Given the site's stored expected sky for the rig (as the session loads it from <c>ExpectedSkyStore</c>), the judge reads the
    /// same veil as the viewer does: the veiled frames are cloud, the clear ones are not.
    /// </summary>
    [Fact]
    public void AThinVeilIsCloudAgainstTheStoredModel()
    {
        var clearSamples = new System.Collections.Generic.List<SkySample>();
        foreach (var g in LightGradingTests.SyntheticSkyNight(300, seed: 3))
        {
            clearSamples.Add(new SkySample(g.Covariates, g.Surface.Level, g.Surface.GradientStrength));
        }
        foreach (var g in LightGradingTests.SyntheticSkyNight(300, seed: 5))
        {
            clearSamples.Add(new SkySample(g.Covariates, g.Surface.Level, g.Surface.GradientStrength));
        }
        var model = ExpectedSkyModel.Fit(clearSamples) ?? throw new InvalidOperationException("the clear nights fit");
        var night = LightGradingTests.SyntheticSkyNight(300, veilFrom: 266);
        var sample = night[0];
        var key = new ExpectedSkyKey(LightGradingTests.SiteLat, LightGradingTests.SiteLon, sample.Rig, sample.Key.SensorType,
            sample.Key.FilterKey, sample.Key.ExposureMs, sample.Key.Bin);
        var judge = new LiveCloudJudge(expectedSky: [new ExpectedSkyEntry(key, model, 2)]);

        var clearCloud = 0;
        var veiledCloud = 0;
        for (var i = 0; i < night.Length; i++)
        {
            if (LiveCloudJudge.IsCloud(judge.Add($"f{i}", night[i])))
            {
                if (i < 266) { clearCloud++; } else { veiledCloud++; }
            }
        }

        veiledCloud.ShouldBeGreaterThanOrEqualTo(27, "the veiled frames are caught");
        clearCloud.ShouldBeLessThanOrEqualTo(3, "the clear ones are not");
    }

    /// <summary>
    /// The session judges each light against the frames BEFORE it, and the sky's trend is read from those alone, so a sky that
    /// turns against its own line is cloud live as in the viewer (2026-09-12's end-of-night rise), from its first risen frame.
    /// A sustained rise reads cloud for a while (<see cref="LightGrading.SkyOverTrend"/>): at 1 minute subs a +6 % step held reads
    /// cloud for its first 51 minutes (the 60 minute window less the ten frames the fit needs), then the frame is not read. The
    /// reach depends on the cadence, so it is pinned at 1 minute here and at 5 minutes below. The bracket fill needs the cloud
    /// frame AFTER a frame, so a live verdict never carries it.
    /// </summary>
    [Fact]
    public void ASkyTurningAgainstItsTrendReadsCloudLiveFromItsFirstRisenFrame()
    {
        var judge = new LiveCloudJudge();
        var start = new DateTimeOffset(2026, 9, 12, 17, 0, 0, TimeSpan.Zero);
        var random = new Random(5);
        var risen = 0;
        for (var m = 0; m < 200; m++)
        {
            var jitter = 1f + 0.002f * (random.NextSingle() + random.NextSingle() - 1f);
            var sky = (1400f - 1.4f * m) * (m >= 80 ? 1.06f : 1f) * jitter;
            var verdict = judge.Add($"f{m}", Graded(1f) with { Taken = start.AddMinutes(m), SkyLevel = sky });
            if (m < 80)
            {
                LiveCloudJudge.IsCloud(verdict).ShouldBeFalse($"minute {m} is on its trend");
            }
            else if (m < 80 + 51)
            {
                LiveCloudJudge.IsCloud(verdict).ShouldBeTrue($"minute {m} is within the rise's reach");
                verdict.ShouldNotBeNull().SkyRising.ShouldBeTrue();
                risen++;
            }
            else
            {
                LiveCloudJudge.IsCloud(verdict).ShouldBeFalse($"minute {m}: too few clear frames left in the window to read");
            }
        }
        risen.ShouldBe(51, "the first 51 minutes of the rise");
    }

    /// <summary>
    /// The same rise at 5 minute subs: ten frames would span 45 minutes of a 60 minute window, so the fit also accepts
    /// <see cref="LightGrading.SkyTrendMinFramesOverSpan"/> frames spanning <see cref="LightGrading.SkyTrendMinSpan"/>, and the
    /// rule still reads at long subs (a count alone read 3 frames at 5 minutes and none from 6).
    /// </summary>
    [Fact]
    public void ASkyTurningAgainstItsTrendIsStillReadAtFiveMinuteSubs()
    {
        var judge = new LiveCloudJudge();
        var start = new DateTimeOffset(2026, 9, 12, 17, 0, 0, TimeSpan.Zero);
        var random = new Random(5);
        var risen = 0;
        for (var i = 0; i < 80; i++)
        {
            var jitter = 1f + 0.002f * (random.NextSingle() + random.NextSingle() - 1f);
            var sky = (1400f - 7f * i) * (i >= 40 ? 1.06f : 1f) * jitter;
            var verdict = judge.Add($"f{i}", Graded(1f) with { Taken = start.AddMinutes(5 * i), SkyLevel = sky });
            if (i < 40)
            {
                LiveCloudJudge.IsCloud(verdict).ShouldBeFalse($"frame {i} is on its trend");
            }
            else if (LiveCloudJudge.IsCloud(verdict))
            {
                risen++;
            }
        }
        // The window holds 12 earlier frames; each risen frame leaves the later lines, so a read lasts while four or more clear
        // frames spanning 20 minutes or more remain: 8 frames (40 minutes), against the 3 a count of ten allowed.
        risen.ShouldBe(8, "the span path's reach at 5 minute subs");
    }

    /// <summary>
    /// A target cloudy from its first light is its own darkest sky and reads clear against itself; given a clear night of the
    /// same rig (#1976, the viewer's <c>clear-sky.json</c>) the judge calls it cloud from that first light on.
    /// </summary>
    [Fact]
    public void ARunCloudyFromItsFirstLightIsCaughtAgainstTheRigsClearNight()
    {
        var night = new DateOnly(2026, 7, 6);
        var key = new LightGradeKey(4, 4, SensorType.Monochrome, "", "LMC", 30_000, 1);
        // An even overcast: patchiness as steady as the clear night's best and twice its sky, the whole run through.
        LightGrade Cloudy(int i) => new(key, new FrameMetrics(2f, 2.2f, 0.1f, 1000), 10f,
            Patchiness: 1f, SkyLevel: 2200f + i * 20, Night: night, SiteLatitude: LightGradingTests.SiteLat, SiteLongitude: LightGradingTests.SiteLon);
        ImmutableArray<LightGradeReference> clearNight =
            [new LightGradeReference(key, "", LightGradingTests.SiteLat, LightGradingTests.SiteLon, new DateOnly(2026, 6, 1), [new LightGradeObjectClearest("LMC", 0.5f)], 1000f)];

        var alone = new LiveCloudJudge();
        var withReference = new LiveCloudJudge(clearNight);
        for (var i = 0; i < 10; i++)
        {
            LiveCloudJudge.IsCloud(alone.Add($"lmc{i}", Cloudy(i))).ShouldBeFalse("against itself the run is its own clear sky");
            LiveCloudJudge.IsCloud(withReference.Add($"lmc{i}", Cloudy(i))).ShouldBeTrue("against the rig's clear night it is cloud");
        }
    }

    [Fact]
    public void AStarlessLightIsNotJudgedAndNotClear()
    {
        var judge = new LiveCloudJudge();
        var verdict = judge.Add("dark", Frame(), StarList.Empty);

        verdict.ShouldBeNull();
        LiveCloudJudge.IsCloud(verdict).ShouldBeFalse();
        judge.Grades.ShouldBeEmpty();
    }

    private static StarList Stars(int count)
        => new([.. Enumerable.Range(0, count).Select(static i => new ImagedStar(2f, 2.2f, 50f, 1000f, 1f, 1f, 0.1f))]);

    /// <summary>Gives <paramref name="judge"/> a run of lights like <see cref="Frame"/>, each of which showed <paramref name="stars"/> stars.</summary>
    private static LiveCloudJudge After(LiveCloudJudge judge, int lights, int stars, Func<LightGrade, LightGrade>? of = null)
    {
        for (var i = 0; i < lights; i++)
        {
            var light = Graded(1f) with { Metrics = new FrameMetrics(2f, 2.2f, 0.1f, stars), Rig = LightGrading.RigOf(Frame().ImageMeta) };
            judge.Add($"{stars}_{i}", of is null ? light : of(light)).ShouldNotBeNull();
        }
        return judge;
    }

    /// <summary>
    /// An overcast that closes within one exposure leaves a light with nothing to grade it by, which read as "not judged" for as long as it lasted:
    /// 41 lights without one star were saved as good ones and the run never paused.
    /// </summary>
    [Theory]
    [InlineData(0, "Cloud: 0 stars, where this run's lights had 312")]
    [InlineData(1, "Cloud: 1 star, where this run's lights had 312")]
    [InlineData(3, "Cloud: 3 stars, where this run's lights had 312")]
    public void ALightThatLostItsStarsIsCloudAndSaysHowManyThereWere(int left, string words)
    {
        var judge = After(new LiveCloudJudge(), lights: 5, stars: 312);

        var verdict = judge.Add("overcast", Frame(), Stars(left)).ShouldNotBeNull();

        LiveCloudJudge.IsCloud(verdict).ShouldBeTrue();
        LightGrading.CloudInWords(verdict).ShouldBe(words);
        judge.Grades.Count.ShouldBe(5, "it is no light the next one is held against");
    }

    [Fact]
    public void ALightWithAFewStarsMoreIsJudgedByThemAsBefore()
    {
        var judge = After(new LiveCloudJudge(), lights: 5, stars: 312);

        var verdict = judge.Add("few", Frame(), Stars(4)).ShouldNotBeNull();

        LiveCloudJudge.IsCloud(verdict).ShouldBeFalse();
        judge.Grades.Count.ShouldBe(6);
    }

    /// <summary>A narrow filter on a sparse field shows a handful of stars under the clearest sky: one light without any has lost nothing.</summary>
    [Fact]
    public void AFieldThatNeverShowedManyStarsHasLostNone()
        => After(new LiveCloudJudge(), lights: 20, stars: 12).Add("none", Frame(), StarList.Empty).ShouldBeNull();

    [Fact]
    public void TwoLightsAreNotYetARunToHaveLostStarsFrom()
        => After(new LiveCloudJudge(), lights: 2, stars: 312).Add("none", Frame(), StarList.Empty).ShouldBeNull();

    /// <summary>A cloud that thins the stars for hours before it closes does not make its own lights the standard: those that had stars are counted, not averaged.</summary>
    [Fact]
    public void ALongCloudDoesNotMakeItsOwnThinLightsTheStandard()
    {
        var judge = After(After(new LiveCloudJudge(), lights: 3, stars: 300), lights: 60, stars: 5);

        LiveCloudJudge.IsCloud(judge.Add("closed", Frame(), StarList.Empty)).ShouldBeTrue();
    }

    /// <summary>Another exposure, filter or camera shows other stars, so a light is only held against its own kind.</summary>
    [Fact]
    public void StarsOfAnotherSettingAreNotMissed()
    {
        var otherExposure = After(new LiveCloudJudge(), 10, 300, static light => light with { Key = light.Key with { ExposureMs = 1_000 } });
        var otherFilter = After(new LiveCloudJudge(), 10, 300, static light => light with { Key = light.Key with { FilterKey = "HA" } });
        var otherRig = After(new LiveCloudJudge(), 10, 300, static light => light with { Rig = "another camera" });

        otherExposure.Add("none", Frame(), StarList.Empty).ShouldBeNull();
        otherFilter.Add("none", Frame(), StarList.Empty).ShouldBeNull();
        otherRig.Add("none", Frame(), StarList.Empty).ShouldBeNull();
    }

    /// <summary>At dawn it is the Sun that takes the stars, and the light carries that cause, not cloud.</summary>
    [Fact]
    public void ALightThatLostItsStarsToTheDawnIsNotCloud()
    {
        // Melbourne, 2026-05-15 06:55 local: past astronomical dark, the Sun rising.
        var dawn = new Image([new float[4, 4]], BitDepth.Int16, 65535f, 0f, 0f,
            Frame().ImageMeta with { ExposureStartTime = new DateTimeOffset(2026, 5, 15, 6, 55, 0, TimeSpan.FromHours(10)), Latitude = -37.876f, Longitude = 145.178f });
        var judge = After(new LiveCloudJudge(), lights: 5, stars: 312);

        var verdict = judge.Add("dawn", dawn, StarList.Empty).ShouldNotBeNull();

        verdict.Causes.ShouldBe(GradeCause.Sunrise);
    }
}

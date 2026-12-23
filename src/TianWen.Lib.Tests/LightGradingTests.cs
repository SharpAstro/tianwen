using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using TwilightPeriod = TianWen.Lib.Sequencing.TwilightPeriod;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The blink's grading: each frame scored as the stacker scores a reference candidate, relative to the best of ITS group
/// seen so far, and shown as a tint on its file-list row and in the info strip's Grade section.
/// </summary>
[Collection("UI")]
public class LightGradingTests
{
    private static Image Frame(Filter filter, double exposureSeconds = 300, string objectName = "")
        => new Image([new float[4, 4]], BitDepth.Int16, 65535f, 0f, 0f,
            new ImageMeta("FLI", DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(exposureSeconds), FrameType.Light, "",
                9f, 9f, 530, FocuserPositions.None, filter, 1, 1, -25f, SensorType.Monochrome, 0, 0,
                RowOrder.TopDown, float.NaN, float.NaN) { ObjectName = objectName });

    private static LightGrade Graded(Filter filter, float score, double exposureSeconds = 300)
        => new(LightGradeKey.Of(Frame(filter, exposureSeconds)), new FrameMetrics(2f, 2.2f, 0.1f, 1000), score);

    private static ImmutableDictionary<string, LightGrade> Grades(params (string Path, LightGrade Grade)[] entries)
        => entries.ToImmutableDictionary(e => e.Path, e => e.Grade, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A camera records what an exposure lasted, so one 30 s set reads 30.000, 30.006, 30.064 s. Grouped to the millisecond
    /// each such frame was alone, with nothing to be graded against, and read as clear under cloud (#2151). Exposures a star
    /// count is not comparable across still part.
    /// </summary>
    [Theory]
    [InlineData(30.0, 30_000)]
    [InlineData(30.0055577, 30_000)]
    [InlineData(30.063714, 30_000)]
    [InlineData(29.98, 30_000)]
    [InlineData(60.0, 60_000)]
    [InlineData(120.004, 120_000)]
    [InlineData(1.4, 1_400)]
    [InlineData(1.5, 1_500)]
    [InlineData(0.0102, 10)]
    [InlineData(0.0004, 0)]
    public void AFrameIsGroupedByItsExposureToTwoFigures(double seconds, long expectedMs)
        => LightGradeKey.ExposureKeyMs(TimeSpan.FromSeconds(seconds)).ShouldBe(expectedMs);

    /// <summary>Pins the wiring: the key a frame is grouped by goes through the two-figure rounding, so one set is one group.</summary>
    [Fact]
    public void FramesOfOneSetWithRecordedJitterShareAGradeKey()
    {
        LightGradeKey.Of(Frame(Filter.Luminance, 30.006)).ShouldBe(LightGradeKey.Of(Frame(Filter.Luminance, 30.0)));
        LightGradeKey.Of(Frame(Filter.Luminance, 30.064)).ShouldBe(LightGradeKey.Of(Frame(Filter.Luminance, 30.0)));

        var best = Graded(Filter.Luminance, 10f, 30.0);
        var jittered = Graded(Filter.Luminance, 5f, 30.006);
        var grades = Grades(("a", best), ("b", jittered));
        LightGrading.Relative(grades, best).ShouldBe(1f);
        LightGrading.Relative(grades, jittered).ShouldBe(0.5f);
    }

    /// <summary>
    /// #2213: a nominal exposure with three figures ending in 5 used to sit exactly on a bucket boundary, so its set
    /// split in two under a few ms of recorded jitter. Both sides of 12.5, 125 and 1.25 s share a key now, and so do
    /// both sides of a decade (9.998 and 10.002 s).
    /// </summary>
    [Theory]
    [InlineData(12.494, 12.506)]
    [InlineData(124.996, 125.004)]
    [InlineData(1.2496, 1.2504)]
    [InlineData(9.998, 10.002)]
    [InlineData(29.998, 30.064)]
    public void ASetWithRecordedJitterIsOneBucketOnEitherSideOfItsNominalExposure(double below, double above)
        => LightGradeKey.ExposureKeyMs(TimeSpan.FromSeconds(below)).ShouldBe(LightGradeKey.ExposureKeyMs(TimeSpan.FromSeconds(above)));

    /// <summary>Where the boundaries are now: a quarter step under each two-figure value, which no camera offers as an exposure.</summary>
    [Theory]
    [InlineData(29.74, 29_000)]
    [InlineData(29.76, 30_000)]
    [InlineData(30.74, 30_000)]
    [InlineData(30.76, 31_000)]
    public void TheBucketEdgesSitAQuarterStepUnderEachTwoFigureValue(double seconds, long expectedMs)
        => LightGradeKey.ExposureKeyMs(TimeSpan.FromSeconds(seconds)).ShouldBe(expectedMs);

    [Fact]
    public void AGradeIsTheScoreAsAShareOfItsGroupsBest()
    {
        var best = Graded(Filter.Luminance, 10f);
        var half = Graded(Filter.Luminance, 5f);
        var grades = Grades(("a", best), ("b", half));

        LightGrading.Relative(grades, best).ShouldBe(1f);
        LightGrading.Relative(grades, half).ShouldBe(0.5f);
    }

    private static LightGrade Patchy(float score, float patchiness, TwilightPeriod? twilight = null)
        => Graded(Filter.Luminance, score) with { Patchiness = patchiness, Twilight = twilight };

    /// <summary>
    /// A frame is scored on its stars over <see cref="LightGrading.ScoredSnrFloor"/>, so how deep the detection ladder read it does
    /// not move its score: on 2026-09-10 a frame that retried ended with 4,346 stars and its neighbour that did not with 1,737, and
    /// the few that retried were the night's best by 2.5x. The same bright stars with 3,000 faint ones added score the same.
    /// </summary>
    [Fact]
    public void HowDeepTheDetectionReadDoesNotMoveTheScore()
    {
        static ImagedStar Star(int i, float snr) => new(HFD: 2.5f, StarFWHM: 2.2f, SNR: snr, Flux: snr * 100f, XCentroid: i, YCentroid: i, Ellipticity: 0.4f);
        var bright = Enumerable.Range(0, 1300).Select(i => Star(i, 40f + i % 200)).ToArray();
        var shallow = new StarList(new System.Collections.Concurrent.ConcurrentBag<ImagedStar>([.. bright, .. Enumerable.Range(0, 400).Select(i => Star(i, 15f))]));
        var deep = new StarList(new System.Collections.Concurrent.ConcurrentBag<ImagedStar>([.. bright, .. Enumerable.Range(0, 3000).Select(i => Star(i, 12f))]));

        LightGrading.ScoredStars(shallow).Count.ShouldBe(1300);
        LightGrading.ScoredStars(deep).Count.ShouldBe(1300);

        // Through Grade itself, the one line that changed what a frame is scored on.
        var image = Frame(Filter.Luminance);
        var a = LightGrading.Grade(image, shallow).ShouldNotBeNull();
        var b = LightGrading.Grade(image, deep).ShouldNotBeNull();
        a.Metrics.StarCount.ShouldBe(1300);
        b.Metrics.StarCount.ShouldBe(a.Metrics.StarCount);
        b.Score.ShouldBe(a.Score);

        var sparse = new StarList(new System.Collections.Concurrent.ConcurrentBag<ImagedStar>([.. Enumerable.Range(0, 5).Select(i => Star(i, 50f)), Star(9, 12f)]));
        LightGrading.ScoredStars(sparse).Count.ShouldBe(6, "a field with fewer stars than the minimum is scored on all of them");
    }

    /// <summary>
    /// Near the minimum the score stays continuous: under <see cref="LightGrading.MinScoredStars"/> strong stars a frame is scored on
    /// that many of its brightest, never on every faint one, so 19 strong stars beside 280 faint ones score about as 21 strong ones.
    /// </summary>
    [Fact]
    public void AFrameJustUnderTheMinimumIsScoredOnItsBrightestNotOnEveryStar()
    {
        static ImagedStar Star(int i, float snr) => new(HFD: 2.5f, StarFWHM: 2.2f, SNR: snr, Flux: snr * 100f, XCentroid: i, YCentroid: i, Ellipticity: 0.4f);
        var under = new StarList(new System.Collections.Concurrent.ConcurrentBag<ImagedStar>([.. Enumerable.Range(0, 19).Select(i => Star(i, 60f)), .. Enumerable.Range(0, 280).Select(i => Star(i, 12f))]));
        var over = new StarList(new System.Collections.Concurrent.ConcurrentBag<ImagedStar>([.. Enumerable.Range(0, 21).Select(i => Star(i, 60f))]));

        LightGrading.ScoredStars(under).Count.ShouldBe(LightGrading.MinScoredStars);
        LightGrading.ScoredStars(under).Count(st => st.SNR >= LightGrading.ScoredSnrFloor).ShouldBe(19, "the brightest are taken first");
        LightGrading.ScoredStars(over).Count.ShouldBe(21);
    }

    /// <summary>
    /// The yardstick is the best CLEAR frame: on 2026-09-10 the best score was a cloud frame (thin cloud took the faint, broad
    /// stars and left a tighter median), and every clear frame read as a share of it. With no clear frame the plain best stands.
    /// </summary>
    [Fact]
    public void ACloudFrameWithTheBestScoreIsNotTheYardstick()
    {
        var clear = Enumerable.Range(0, 10).Select(i => ($"c{i}", Patchy(8f, 1f + i * 0.01f))).ToArray();
        var cloud = Patchy(10f, 3f);
        var grades = Grades([.. clear, ("cloud", cloud)]);

        (LightGrading.Verdict(grades, cloud).Causes & GradeCause.Cloud).ShouldNotBe(GradeCause.None, "the outlier must read as cloud");
        LightGrading.Relative(grades, clear[0].Item2).ShouldBe(1f, "the best clear frame is the yardstick");
        LightGrading.Relative(grades, cloud).ShouldBe(1f, "a share is capped at 1");

        var allCloud = Grades(("a", Patchy(10f, 3f)), ("b", Patchy(5f, 3f)));
        LightGrading.Relative(allCloud, allCloud["b"]).ShouldBe(0.5f, "with no clear frame the plain best stands");
    }

    /// <summary>
    /// #1951: a frame through cloud scored as well as a clear one (its stars are as many, as sharp and as round), so a sharp
    /// cloudy frame read green. Its patchy sky now holds the colour at warn, at poor when heavy, and says why.
    /// </summary>
    [Fact]
    public void ASharpFrameThroughCloudCannotReadGood()
    {
        var clear = Enumerable.Range(0, 10).Select(i => ($"c{i}", Patchy(10f, 1f + i * 0.01f))).ToArray();
        var thin = Patchy(10f, 2.5f);
        var heavy = Patchy(10f, 9f);
        var grades = Grades([.. clear, ("thin", thin), ("heavy", heavy)]);

        var thinVerdict = LightGrading.Verdict(grades, thin);
        thinVerdict.Relative.ShouldBe(1f, "its stars are as good as the best's");
        thinVerdict.Causes.ShouldBe(GradeCause.Cloud);
        thinVerdict.Shown.ShouldBeLessThan(LightGrading.GoodFrom);
        thinVerdict.Shown.ShouldBeGreaterThan(LightGrading.PoorBelow);

        var heavyVerdict = LightGrading.Verdict(grades, heavy);
        heavyVerdict.Shown.ShouldBe(LightGrading.PoorBelow);
        heavyVerdict.Patchiness.ShouldBe(9f, 0.1f);
        LightGrading.Verdict(grades, clear[0].Item2).Causes.ShouldBe(GradeCause.None);
    }

    /// <summary>
    /// 2026-09-10: the Helix rose from 47 to 64 degrees and its sky's patchiness fell smoothly from 1.73 to 1.29 times its
    /// clearest over 90 minutes, which the clearest-tenth test alone read as cloud on 72 of 176 clear frames. A frame as patchy
    /// as the frames either side of it is its altitude; one patchier than they are, in the middle of the same climb, is cloud.
    /// </summary>
    [Fact]
    public void ARisingTargetsSkyIsNotCloudButAPassingCloudStillIs()
    {
        var start = new DateTimeOffset(2026, 9, 10, 10, 30, 0, TimeSpan.Zero);
        // Five hours of one frame a minute, as measured: 1.73 falling to 1.29 over the first 90 minutes, on to 1.0 over the
        // next 90, then level.
        static float Climb(int i) => i < 90 ? 1.73f - 0.44f * i / 90f : i < 180 ? 1.29f - 0.29f * (i - 90) / 90f : 1f;
        var frames = Enumerable.Range(0, 300)
            .Select(i => ($"f{i}", Patchy(10f, Climb(i)) with { Taken = start.AddMinutes(i) }))
            .ToArray();
        var passing = Patchy(10f, 2f) with { Taken = start.AddMinutes(200.5) };
        var grades = Grades([.. frames, ("passing", passing)]);

        var first = LightGrading.Verdict(grades, frames[0].Item2);
        first.Patchiness.ShouldBeGreaterThan(LightGrading.CloudFrom, "against the night's clearest it is patchy");
        first.LocalPatchiness.ShouldBeLessThan(LightGrading.LocalCloudFrom, "against its neighbours it is not");
        first.Causes.ShouldBe(GradeCause.None);
        frames.Count(f => LightGrading.Verdict(grades, f.Item2).Causes.HasFlag(GradeCause.Cloud)).ShouldBe(0);

        var verdict = LightGrading.Verdict(grades, passing);
        verdict.Causes.ShouldBe(GradeCause.Cloud);
        verdict.LocalPatchiness.ShouldBe(2f, 0.01f);
    }

    /// <summary>
    /// A frame past astronomical dark reads poor however good its stars, says which twilight, and is left out of the
    /// patchiness baseline: a bright sky's gradient is not the dark sky the group is read against.
    /// </summary>
    [Fact]
    public void ATwilightFrameReadsPoorAndStaysOutOfTheBaseline()
    {
        var dark = Patchy(10f, 1f);
        var dawn = Patchy(10f, 0.2f, TwilightPeriod.Dawn);
        var dusk = Patchy(10f, 1f, TwilightPeriod.Dusk);
        var grades = Grades(("dark", dark), ("dawn", dawn), ("dusk", dusk));

        LightGrading.Verdict(grades, dawn).Causes.ShouldBe(GradeCause.Sunrise);
        LightGrading.Verdict(grades, dusk).Causes.ShouldBe(GradeCause.Sunset);
        LightGrading.Verdict(grades, dawn).Shown.ShouldBe(LightGrading.PoorBelow);
        LightGrading.RelativePatchiness(grades, dark).ShouldBe(1f, "the dawn frame's 0.2 is not the baseline");
    }

    [Fact]
    public void AFrameWithoutAPatchinessReadIsJudgedByItsStarsAlone()
    {
        var unread = Graded(Filter.Luminance, 5f);
        var grades = Grades(("best", Graded(Filter.Luminance, 10f)), ("unread", unread));

        var verdict = LightGrading.Verdict(grades, unread);
        verdict.Patchiness.ShouldBe(float.NaN);
        verdict.Causes.ShouldBe(GradeCause.None);
        verdict.Shown.ShouldBe(0.5f);
    }

    /// <summary>
    /// A blue sub of a field shows a fraction of the luminance sub's stars, so a set graded as one group would read every
    /// blue frame as poor: a group is one filter at one exposure.
    /// </summary>
    [Fact]
    public void FramesThroughAnotherFilterOrExposureAreGradedApart()
    {
        var luminance = Graded(Filter.Luminance, 10f);
        var blue = Graded(Filter.Blue, 2f);
        var shortLuminance = Graded(Filter.Luminance, 3f, exposureSeconds: 60);
        var grades = Grades(("l", luminance), ("b", blue), ("s", shortLuminance));

        LightGrading.Relative(grades, blue).ShouldBe(1f, "the best blue frame is its group's best");
        LightGrading.Relative(grades, shortLuminance).ShouldBe(1f, "a 60 s frame is not held to a 300 s one");
        blue.Key.Describe().ShouldBe("Blue, 300 s");
    }

    /// <summary>
    /// A target cloudy from first frame to last cannot be seen against its own group, whose clearest frames are cloud too, and
    /// is plain against the night: the 2026-07-06 LMC run sat at 1.89 to 3.17 times the night's darkest sky across targets.
    /// </summary>
    [Fact]
    public void AWholeTargetUnderCloudReadsAgainstTheNightsDarkestSky()
    {
        var night = new DateOnly(2026, 7, 6);
        LightGrade On(string target, float sky) => new(
            new LightGradeKey(4, 4, SensorType.Monochrome, "", target, 30_000, 1), new FrameMetrics(2f, 2.2f, 0.1f, 1000), 10f,
            Patchiness: 1f, SkyLevel: sky, Night: night);
        var clear = Enumerable.Range(0, 20).Select(i => ($"lagoon{i}", On("LAGOON", 900f + i * 10))).ToArray();
        var lmc = Enumerable.Range(0, 10).Select(i => ($"lmc{i}", On("LMC", 2200f + i * 20))).ToArray();
        var grades = Grades([.. clear, .. lmc]);

        var cloudy = LightGrading.Verdict(grades, lmc[0].Item2);
        cloudy.NightSky.ShouldBeGreaterThan(LightGrading.NightSkyCloudFrom);
        cloudy.Causes.ShouldBe(GradeCause.Cloud);
        cloudy.Shown.ShouldBe(LightGrading.PoorBelow);
        LightGrading.CloudInWords(cloudy).ShouldStartWith("Cloud: the sky is 2.4x as bright as the night's darkest");
        LightGrading.Relative(grades, lmc[0].Item2).ShouldBe(1f, "against its own group the LMC frame is as good as any");
        LightGrading.Verdict(grades, clear[19].Item2).Causes.ShouldBe(GradeCause.None);

        // Another night is another baseline: the same bright sky alone on its night is its own darkest.
        var otherNight = lmc[0].Item2 with { Night = night.AddDays(1) };
        LightGrading.RelativeNightSky(Grades(("other", otherNight)), otherNight).ShouldBe(1f);
    }

    /// <summary>The Sun is a twilight frame's only cause: a bright sky and a gradient are what twilight looks like, never also cloud.</summary>
    [Fact]
    public void ATwilightFrameWithABrightSkyIsNotAlsoCloud()
    {
        var night = new DateOnly(2026, 7, 6);
        LightGrade On(float sky, TwilightPeriod? twilight = null) => new(
            new LightGradeKey(4, 4, SensorType.Monochrome, "", "T", 30_000, 1), new FrameMetrics(2f, 2.2f, 0.1f, 1000), 10f,
            Patchiness: twilight is null ? 1f : 9f, Twilight: twilight, SkyLevel: sky, Night: night);
        var dark = Enumerable.Range(0, 20).Select(i => ($"d{i}", On(1000f + i * 5))).ToArray();
        var dawn = On(2600f, TwilightPeriod.Dawn);
        var grades = Grades([.. dark, ("dawn", dawn)]);

        var verdict = LightGrading.Verdict(grades, dawn);
        verdict.Causes.ShouldBe(GradeCause.Sunrise);
        verdict.Shown.ShouldBe(LightGrading.PoorBelow);
    }

    /// <summary>A sky level in counts scales with gain, offset and telescope: a rig's frames are read against that rig's own night.</summary>
    [Fact]
    public void TwoRigsOfOneNightAreNotReadAgainstEachOther()
    {
        var night = new DateOnly(2026, 7, 6);
        LightGrade On(float sky, string rig) => new(
            new LightGradeKey(4, 4, SensorType.Monochrome, "", "T", 30_000, 1), new FrameMetrics(2f, 2.2f, 0.1f, 1000), 10f,
            Patchiness: 1f, SkyLevel: sky, Night: night, Rig: rig);
        var low = Enumerable.Range(0, 20).Select(i => ($"a{i}", On(1000f + i, "100|50|ASI533|A"))).ToArray();
        var high = Enumerable.Range(0, 20).Select(i => ($"b{i}", On(2000f + i, "200|50|ASI533|B"))).ToArray();
        var grades = Grades([.. low, .. high]);

        LightGrading.Verdict(grades, high[0].Item2).Causes.ShouldBe(GradeCause.None, "its own rig's darkest is its own");
        LightGrading.RelativeNightSky(grades, high[0].Item2).ShouldBeLessThan(1.1f);
    }

    /// <summary>A Canon raw has no gain or offset, only an ISO: two ISOs of one night are two rigs, in the night's sky and in the patchiness baselines.</summary>
    [Fact]
    public void TwoIsosOfOneNightAreTwoRigs()
    {
        var t = new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);
        var meta = new ImageMeta("Canon EOS R", t, TimeSpan.FromSeconds(30), FrameType.Light, "", 3.76f, 3.76f, 135,
            FocuserPositions.None, Filter.None, 1, 1, -5f, SensorType.RGGB, 0, 0, RowOrder.TopDown, -37.876f, 145.178f);
        var rig800 = LightGrading.RigOf(meta with { Iso = 800 });
        var rig3200 = LightGrading.RigOf(meta with { Iso = 3200 });
        rig800.ShouldNotBe(rig3200);

        var night = new DateOnly(2026, 7, 6);
        LightGrade On(float sky, float patchiness, string rig) => new(
            new LightGradeKey(4, 4, SensorType.RGGB, "", "T", 30_000, 1), new FrameMetrics(2f, 2.2f, 0.1f, 1000), 10f,
            Patchiness: patchiness, SkyLevel: sky, Night: night, Rig: rig);
        var low = Enumerable.Range(0, 20).Select(i => ($"a{i}", On(1000f + i, 1f, rig800))).ToArray();
        var high = Enumerable.Range(0, 20).Select(i => ($"b{i}", On(4000f + i, 4f, rig3200))).ToArray();
        var grades = Grades([.. low, .. high]);

        LightGrading.Verdict(grades, high[0].Item2).Causes.ShouldBe(GradeCause.None, "ISO 3200 is read against ISO 3200's own night and patchiness");
        LightGrading.RelativePatchiness(grades, high[0].Item2).ShouldBeLessThan(1.1f);
    }

    [Fact]
    public void AFramesNightIsItsLocalEveningEitherSideOfMidnight()
    {
        static ImageMeta At(DateTimeOffset t) => new("ASI533", t, TimeSpan.FromSeconds(30), FrameType.Light, "", 3.76f, 3.76f, 135,
            FocuserPositions.None, Filter.None, 1, 1, -5f, SensorType.Monochrome, 0, 0, RowOrder.TopDown, -37.876f, 145.178f);

        // Melbourne (UTC+10 by its longitude): 22:00 and 02:00 local are the evening of the 6th, 13:00 the next day is the 7th.
        LightGrading.NightOf(At(new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero))).ShouldBe(new DateOnly(2026, 7, 6));
        LightGrading.NightOf(At(new DateTimeOffset(2026, 7, 6, 16, 0, 0, TimeSpan.Zero))).ShouldBe(new DateOnly(2026, 7, 6));
        LightGrading.NightOf(At(new DateTimeOffset(2026, 7, 7, 3, 0, 0, TimeSpan.Zero))).ShouldBe(new DateOnly(2026, 7, 7));
        LightGrading.NightOf(At(default)).ShouldBe(default(DateOnly));
    }

    private static LightGrade Run(string target, float sky, float patchiness, DateOnly night, DateTimeOffset taken = default)
        => new(new LightGradeKey(4, 4, SensorType.Monochrome, "", target, 30_000, 1), new FrameMetrics(2f, 2.2f, 0.1f, 1000), 10f,
            Patchiness: patchiness, SkyLevel: sky, Night: night, Taken: taken, SiteLatitude: SiteLat, SiteLongitude: SiteLon);

    private static ImmutableArray<LightGradeReference> ClearReference(string target, DateOnly night, float sky, float clearest, string rig = "")
        => [new LightGradeReference(new LightGradeKey(4, 4, SensorType.Monochrome, "", target, 30_000, 1), rig, SiteLat, SiteLon, night,
            [new LightGradeObjectClearest(target, clearest)], sky)];

    /// <summary>
    /// #1976: the 2026-07-06 LMC run alone in the table (the folder on show) is its own darkest tenth and reads clear. Given a clear
    /// reference of the same rig from another night it is Cloud, and the verdict names the night it was judged against.
    /// </summary>
    [Fact]
    public void ACloudyRunAloneIsJudgedAgainstTheRigsClearReference()
    {
        var night = new DateOnly(2026, 7, 6);
        var referenceNight = new DateOnly(2026, 6, 1);
        var lmc = Enumerable.Range(0, 10).Select(i => ($"lmc{i}", Run("LMC", 2200f + i * 20, 1.9f + i * 0.14f, night))).ToArray();
        var grades = Grades(lmc);
        var references = ClearReference("LMC", referenceNight, 1000f, 1f);

        LightGrading.Verdict(grades, lmc[0].Item2).NightSky.ShouldBeInRange(0.9f, 1.1f, "against itself it is its own darkest");
        foreach (var (_, frame) in lmc)
        {
            var verdict = LightGrading.Verdict(grades, frame, references);
            verdict.Causes.ShouldBe(GradeCause.Cloud);
            verdict.ReferenceNight.ShouldBe(referenceNight);
            verdict.NightSky.ShouldBeGreaterThanOrEqualTo(LightGrading.NightSkyCloudFrom);
            LightGrading.CloudInWords(verdict).ShouldContain("judged against 2026-06-01");
        }
    }

    /// <summary>
    /// #2005: the stacker grades a CALIBRATED light, whose patchiness a flat roughly halves (2026-09-10: 2.64 against 5.40 raw at the
    /// clearest), while a clear-night reference is recorded from raw frames. Compared on the calibrated scale a cloudy run's
    /// clearest looked like the reference's and the run judged itself; with the raw light's patchiness carried for the reference
    /// (<see cref="LightGrade.ReferencePatchiness"/>) it is judged against the reference, and within the run nothing changes.
    /// </summary>
    [Fact]
    public void AReferenceIsComparedOnTheRawScaleWhileTheRunKeepsItsCalibratedOne()
    {
        var night = new DateOnly(2026, 7, 6);
        var referenceNight = new DateOnly(2026, 6, 1);
        var references = ClearReference("LMC", referenceNight, 1000f, 2f);
        // Raw patchiness 2.6-3.5 (1.3x the reference's 2.0 and more), calibrated half that.
        var calibratedOnly = Enumerable.Range(0, 10)
            .Select(i => ($"lmc{i}", Run("LMC", 2200f + i * 20, 1.3f + i * 0.05f, night))).ToArray();
        var withRaw = calibratedOnly.Select(e => (e.Item1, e.Item2 with { ReferencePatchiness = e.Item2.Patchiness * 2f })).ToArray();
        var before = Grades(calibratedOnly);
        var after = Grades(withRaw);

        foreach (var (name, _) in calibratedOnly)
        {
            LightGrading.Verdict(before, before[name], references).ReferenceNight.ShouldBe(default, "calibrated, its clearest reads as the reference's");
            var verdict = LightGrading.Verdict(after, after[name], references);
            verdict.ReferenceNight.ShouldBe(referenceNight, "on the raw scale its clearest is 1.3x the reference's");
            (verdict.Causes & GradeCause.Cloud).ShouldBe(GradeCause.Cloud);
            LightGrading.RelativePatchiness(after, after[name]).ShouldBe(LightGrading.RelativePatchiness(before, before[name]), "the run's own scale is untouched");
        }
    }

    /// <summary>
    /// A reference read from a hand-edited <c>clear-sky.json</c> may carry no objects at all (a default array): it still grades,
    /// the sky ratio alone deciding.
    /// </summary>
    [Fact]
    public void AReferenceWithNoObjectsStillJudgesTheSky()
    {
        var night = new DateOnly(2026, 7, 6);
        var referenceNight = new DateOnly(2026, 6, 1);
        var lmc = Enumerable.Range(0, 10).Select(i => ($"lmc{i}", Run("LMC", 2200f + i * 20, 1f, night))).ToArray();
        var grades = Grades(lmc);
        ImmutableArray<LightGradeReference> references =
            [new LightGradeReference(new LightGradeKey(4, 4, SensorType.Monochrome, "", "LMC", 30_000, 1), "", SiteLat, SiteLon,
                referenceNight, default, 1000f)];

        var verdict = LightGrading.Verdict(grades, lmc[0].Item2, references);

        verdict.Causes.ShouldBe(GradeCause.Cloud);
        verdict.ReferenceNight.ShouldBe(referenceNight);
    }

    /// <summary>
    /// With no clear night of the rig on file, a run is judged for cloud on its own baselines alone: the verdict says so and its
    /// colour is exactly the run-relative one, so a run cloudy throughout is not called clear without a warning.
    /// </summary>
    [Fact]
    public void ARunWithNoReferenceForItsRigSaysItIsJudgedOnThatNightAlone()
    {
        var night = new DateOnly(2026, 7, 6);
        var lmc = Enumerable.Range(0, 10).Select(i => ($"lmc{i}", Run("LMC", 2200f + i * 20, 1f, night))).ToArray();
        var grades = Grades(lmc);
        var otherRig = ClearReference("LMC", new DateOnly(2026, 6, 1), 1000f, 1f, rig: "200|50|OTHER|X");

        var plain = LightGrading.Verdict(grades, lmc[0].Item2);
        var verdict = LightGrading.Verdict(grades, lmc[0].Item2, otherRig);
        verdict.CloudUnjudged.ShouldBeTrue();
        verdict.ReferenceNight.ShouldBe(default);
        verdict.Shown.ShouldBe(plain.Shown);
        verdict.Causes.ShouldBe(plain.Causes);
        plain.CloudUnjudged.ShouldBeFalse("references not asked");
        LightGrading.CloudUnjudgedInWords.ShouldContain("judged on this night alone");
    }

    /// <summary>A night whose own darkest tenth is plausible keeps today's numbers to the bit when a reference is supplied.</summary>
    [Fact]
    public void AMixedNightKeepsItsNumbersWhenAReferenceIsSupplied()
    {
        var night = new DateOnly(2026, 7, 6);
        var clear = Enumerable.Range(0, 20).Select(i => ($"lagoon{i}", Run("LAGOON", 900f + i * 10, 1f, night))).ToArray();
        var lmc = Enumerable.Range(0, 10).Select(i => ($"lmc{i}", Run("LMC", 2200f + i * 20, 1f, night))).ToArray();
        var grades = Grades([.. clear, .. lmc]);
        var references = ClearReference("LMC", new DateOnly(2026, 6, 1), 1000f, 1f);

        foreach (var (_, frame) in clear.Concat(lmc))
        {
            var with = LightGrading.Verdict(grades, frame, references);
            with.ReferenceNight.ShouldBe(default);
            with.CloudUnjudged.ShouldBeFalse();
            with.ShouldBe(LightGrading.Verdict(grades, frame));
        }
    }

    /// <summary>
    /// A run that turns cloudy for 3 hours (one frame a minute, patchiness 1 to 3, sky 1.5x, under the night-sky threshold so only
    /// the local rule can see it): the middle of the stretch is its own local floor, which the plateau rule refuses, so every cloudy
    /// frame is flagged and none of the clear hours.
    /// </summary>
    [Fact]
    public void ALongCloudyStretchCannotSetItsOwnLocalFloor()
    {
        var night = new DateOnly(2026, 7, 6);
        var start = new DateTimeOffset(2026, 7, 6, 10, 0, 0, TimeSpan.Zero);
        bool Cloudy(int i) => i is >= 300 and < 480;
        var frames = Enumerable.Range(0, 600)
            .Select(i => ($"f{i}", Run("T", Cloudy(i) ? 1500f : 1000f, Cloudy(i) ? 3f : 1f, night, start.AddMinutes(i))))
            .ToArray();
        var grades = Grades(frames);

        var wrong = Enumerable.Range(0, 600)
            .Where(i => LightGrading.Verdict(grades, frames[i].Item2).Causes.HasFlag(GradeCause.Cloud) != Cloudy(i))
            .ToArray();
        wrong.ShouldBeEmpty();
        LightGrading.LocalPatchiness(grades, frames[390].Item2).ShouldBe(3f, 0.01f, "the middle is read against the clear part, not itself");
    }

    internal const double SiteLat = -37.9;
    internal const double SiteLon = 145.2;
    private static readonly DateOnly SyntheticNight = new(2026, 7, 6);

    /// <summary>
    /// A synthetic night of <paramref name="count"/> frames of one rig and object crossing the meridian: airmass 1 + t^2 for t from -1 to 1
    /// (east, then west), a log sky level and gradient on the known law the model carries (X, X^2, west * (X - 1), hours from midnight)
    /// plus seeded clear scatter (1.2 % of level, 12 % of gradient). Frames from <paramref name="veilFrom"/> on carry a thin smooth
    /// veil: <paramref name="veilLevel"/> times the level and <paramref name="veilGradient"/> times the gradient.
    /// </summary>
    internal static LightGrade[] SyntheticSkyNight(int count, int veilFrom = int.MaxValue, double veilLevel = 1.07, double veilGradient = 1.86,
        int seed = 7, string objectName = "T")
    {
        var random = new Random(seed);
        double Gauss() => Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
        var start = new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);
        var frames = new LightGrade[count];
        for (var i = 0; i < count; i++)
        {
            var t = count == 1 ? 0 : -1 + 2.0 * i / (count - 1);
            var x = 1 + t * t;
            var west = t > 0;
            var logLevel = Math.Log(1000) + 0.30 * (x - 1) + 0.10 * (x - 1) * (x - 1) + (west ? 0.05 * (x - 1) : 0) + 0.02 * 3 * t + 0.012 * Gauss();
            var logGradient = Math.Log(50) + 0.5 * (x - 1) + 0.12 * Gauss();
            var level = Math.Exp(logLevel) * (i >= veilFrom ? veilLevel : 1);
            var gradient = Math.Exp(logGradient) * (i >= veilFrom ? veilGradient : 1);
            var covariates = new SkyCovariates(0, -30, 3 * t, 90 - 60 * t * t, 180, x, west, 0, -30, 0, 90, 0, 0, 3 * t);
            frames[i] = new LightGrade(new LightGradeKey(4, 4, SensorType.Monochrome, "", objectName, 30_000, 1), new FrameMetrics(2f, 2.2f, 0.1f, 1000), 10f,
                Night: SyntheticNight, Taken: start.AddMinutes(i), SiteLatitude: SiteLat, SiteLongitude: SiteLon,
                Surface: new SkySurface((float)level, (float)gradient, 0f, 1f), Covariates: covariates);
        }
        return frames;
    }

    private static int CloudCount(ImmutableDictionary<string, LightGrade> grades, IEnumerable<string> names,
        ImmutableArray<ExpectedSkyEntry> stored = default)
        => names.Count(n => LightGrading.Verdict(grades, grades[n], expectedSky: stored).Causes.HasFlag(GradeCause.Cloud));

    /// <summary>
    /// Asks the first frame's verdict, which starts the night's self-fit on the pool (#2069), and waits until the fit has landed, so the
    /// verdicts after it read the veil term. <paramref name="objectName"/> is the night's object: a test that reads a self-fit gives its
    /// night an object of its own, since the fits are shared through a static memo keyed on the object-night.
    /// </summary>
    internal static async Task AwaitSelfFitAsync(ImmutableDictionary<string, LightGrade> grades, string objectName, CancellationToken ct)
    {
        _ = LightGrading.Verdict(grades, grades.Values.First());
        await LightGrading.SelfFitsLandedFor(objectName).WaitAsync(ct);
    }

    internal static ImmutableDictionary<string, LightGrade> Table(LightGrade[] frames)
        => frames.Select((g, i) => ($"f{i:000}", g)).ToImmutableDictionary(e => e.Item1, e => e.g, StringComparer.OrdinalIgnoreCase);

    /// <summary>#1974: a veil of +7 % level and +86 % gradient over the night's last 34 of 300 frames, found against the night's own sky.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AThinVeilIsCloudAgainstTheNightsOwnExpectedSky()
    {
        var grades = Table(SyntheticSkyNight(300, veilFrom: 266, objectName: "veil-own"));
        await AwaitSelfFitAsync(grades, "veil-own", TestContext.Current.CancellationToken);
        var clear = Enumerable.Range(0, 266).Select(i => $"f{i:000}");
        var veiled = Enumerable.Range(266, 34).Select(i => $"f{i:000}").ToArray();

        CloudCount(grades, veiled).ShouldBeGreaterThanOrEqualTo(27, "the veiled frames are caught");
        CloudCount(grades, clear).ShouldBeLessThanOrEqualTo(2, "the clear ones are not");

        var verdict = LightGrading.Verdict(grades, grades[veiled[^1]]);
        verdict.LevelSigma.ShouldBeGreaterThan(0f);
        verdict.GradientSigma.ShouldBeGreaterThan(0f);
        verdict.ExpectedFromStore.ShouldBeFalse();
        verdict.Shown.ShouldBe(LightGrading.PoorBelow);
        var words = LightGrading.CloudInWords(verdict);
        words.ShouldContain("sigma brighter");
        words.ShouldContain("sigma more graded");
        words.ShouldContain("this night's own frames");
    }

    /// <summary>A night with no veil keeps the verdicts it has without the term, exactly, and none of its frames is Cloud.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AClearNightKeepsItsVerdictsExactly()
    {
        var frames = SyntheticSkyNight(300, objectName: "clear-exact");
        var grades = Table(frames);
        await AwaitSelfFitAsync(grades, "clear-exact", TestContext.Current.CancellationToken);
        var withoutSurface = Table([.. frames.Select(static g => g with { Surface = default })]);

        foreach (var name in grades.Keys)
        {
            var verdict = LightGrading.Verdict(grades, grades[name]);
            verdict.Causes.ShouldBe(GradeCause.None, name);
            (verdict with { LevelSigma = float.NaN, GradientSigma = float.NaN }).ShouldBe(LightGrading.Verdict(withoutSurface, withoutSurface[name]));
        }
    }

    /// <summary>A night that is veiled from end to end is its own expected sky; the site's stored model, fitted from clear nights, is not fooled.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AStoredModelBeatsTheNightsSelfFit()
    {
        var veiledNight = SyntheticSkyNight(300, veilFrom: 0, seed: 11, objectName: "veiled-whole");
        var grades = Table(veiledNight);
        await AwaitSelfFitAsync(grades, "veiled-whole", TestContext.Current.CancellationToken);
        var names = grades.Keys.ToArray();
        CloudCount(grades, names).ShouldBeLessThan(30, "against itself a whole veiled night reads clear");

        var clearSamples = SyntheticSkyNight(300, seed: 3).Concat(SyntheticSkyNight(300, seed: 5))
            .Select(static g => new SkySample(g.Covariates, g.Surface.Level, g.Surface.GradientStrength)).ToList();
        var model = ExpectedSkyModel.Fit(clearSamples) ?? throw new InvalidOperationException("the clear nights fit");
        var sample = veiledNight[0];
        var key = new ExpectedSkyKey(SiteLat, SiteLon, sample.Rig, sample.Key.SensorType, sample.Key.FilterKey, sample.Key.ExposureMs, sample.Key.Bin);
        ImmutableArray<ExpectedSkyEntry> stored = [new ExpectedSkyEntry(key, model, 2)];

        CloudCount(grades, names, stored).ShouldBeGreaterThanOrEqualTo(290, "the stored model sees the whole night as veiled");
        var verdict = LightGrading.Verdict(grades, grades[names[100]], expectedSky: stored);
        verdict.ExpectedFromStore.ShouldBeTrue();
        LightGrading.CloudInWords(verdict).ShouldContain("stored model");
    }

    /// <summary>Too few frames of a night to fit is no expected-sky term at all, never a guess: the verdict is the one without it.</summary>
    [Fact]
    public void TooFewFramesGiveNoExpectedSkyTerm()
    {
        var grades = Table(SyntheticSkyNight(LightGrading.SelfFitMinFrames - 1, veilFrom: 10));
        foreach (var grade in grades.Values)
        {
            var verdict = LightGrading.Verdict(grades, grade);
            verdict.LevelSigma.ShouldBe(float.NaN);
            verdict.GradientSigma.ShouldBe(float.NaN);
            verdict.Causes.ShouldBe(GradeCause.None);
        }
    }

    /// <summary>
    /// #2069: a verdict never fits on the calling thread. With the fit held pending it returns at once and reads no veil term (NaN, as
    /// with too few frames, never a guess); once the fit lands the same frame reads the veil, and the landing is counted for the viewer's poll.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task APendingSelfFitReadsNoTermAndTheVeilOnceItLands()
    {
        const string obj = "pending-fit";
        var ct = TestContext.Current.CancellationToken;
        var grades = Table(SyntheticSkyNight(300, veilFrom: 266, objectName: obj));
        var release = new TaskCompletionSource();
        LightGrading.HoldSelfFitsFor(obj, release.Task);
        var generation = LightGrading.SelfFitGeneration;

        var pending = LightGrading.Verdict(grades, grades["f299"]);

        pending.LevelSigma.ShouldBe(float.NaN);
        pending.GradientSigma.ShouldBe(float.NaN);
        pending.Causes.ShouldBe(GradeCause.None);
        LightGrading.SelfFitsStartedFor(obj).ShouldBe(1, "the first verdict asked for the fit and did not run it");
        _ = LightGrading.Verdict(grades, grades["f290"]);
        LightGrading.SelfFitsStartedFor(obj).ShouldBe(1, "a second row while the fit is pending starts none");

        release.SetResult();
        await LightGrading.SelfFitsLandedFor(obj).WaitAsync(ct);

        LightGrading.SelfFitGeneration.ShouldBeGreaterThan(generation, "the landing is counted, for the viewer to repaint on");
        var landed = LightGrading.Verdict(grades, grades["f299"]);
        landed.LevelSigma.ShouldBeGreaterThan(0f);
        landed.Causes.HasFlag(GradeCause.Cloud).ShouldBeTrue();
        LightGrading.SelfFitsStartedFor(obj).ShouldBe(1);
    }

    /// <summary>#2069: every grade is a new snapshot, but a snapshot whose samples for the object-night are unchanged reuses the fit.</summary>
    [Fact(Timeout = 60_000)]
    public async Task TwentySnapshotsOfTheSameNightStartOneFit()
    {
        const string obj = "twenty-snapshots";
        var ct = TestContext.Current.CancellationToken;
        var frames = SyntheticSkyNight(300, veilFrom: 266, objectName: obj);
        var first = Table(frames);
        await AwaitSelfFitAsync(first, obj, ct);

        for (var i = 0; i < 20; i++)
        {
            var snapshot = Table(frames);
            ReferenceEquals(snapshot, first).ShouldBeFalse();
            LightGrading.Verdict(snapshot, snapshot["f299"]).LevelSigma.ShouldBeGreaterThan(0f, $"snapshot {i} reads the landed fit");
        }

        LightGrading.SelfFitsStartedFor(obj).ShouldBe(1);
    }

    /// <summary>#2069: a grade landing in another object-night is a new snapshot and does not refit this one; it fits its own.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AGradeInAnotherObjectNightDoesNotRefitThisOne()
    {
        const string a = "night-a";
        const string b = "night-b";
        var ct = TestContext.Current.CancellationToken;
        var framesA = SyntheticSkyNight(300, objectName: a);
        await AwaitSelfFitAsync(Table(framesA), a, ct);
        LightGrading.SelfFitsStartedFor(a).ShouldBe(1);

        var both = Table([.. framesA, .. SyntheticSkyNight(300, seed: 9, objectName: b)]);
        _ = LightGrading.Verdict(both, both["f000"]);
        _ = LightGrading.Verdict(both, both["f300"]);
        await LightGrading.SelfFitsLandedFor(b).WaitAsync(ct);

        LightGrading.SelfFitsStartedFor(a).ShouldBe(1, "the other object's grades left this object-night's samples alone");
        LightGrading.SelfFitsStartedFor(b).ShouldBe(1);
    }

    /// <summary>
    /// #2069: a changed set refits only once the fit in flight has landed, so a folder load, whose snapshots change at every grade,
    /// cannot stack fits; the next snapshot after the landing picks the changed set up.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AChangedSetWaitsForTheFitInFlightAndThenRefits()
    {
        const string obj = "changed-set";
        var ct = TestContext.Current.CancellationToken;
        var frames = SyntheticSkyNight(300, veilFrom: 266, objectName: obj);
        var early = Table(frames[..250]);
        var full = Table(frames);
        var release = new TaskCompletionSource();
        LightGrading.HoldSelfFitsFor(obj, release.Task);

        _ = LightGrading.Verdict(early, early["f249"]);
        _ = LightGrading.Verdict(full, full["f299"]);
        _ = LightGrading.Verdict(full, full["f290"]);
        LightGrading.SelfFitsStartedFor(obj).ShouldBe(1, "snapshots that change while a fit is in flight queue no fit");

        release.SetResult();
        await LightGrading.SelfFitsLandedFor(obj).WaitAsync(ct);
        _ = LightGrading.Verdict(full, full["f299"]);
        LightGrading.SelfFitsStartedFor(obj).ShouldBe(2, "the changed set is fitted once the first has landed");
        await LightGrading.SelfFitsLandedFor(obj).WaitAsync(ct);

        LightGrading.Verdict(full, full["f299"]).LevelSigma.ShouldBeGreaterThan(0f);
        LightGrading.SelfFitsStartedFor(obj).ShouldBe(2);
    }

    /// <summary>#2069: the stacker and the session's judge pass <c>selfFit: false</c>, and never start a fit.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AVerdictWithoutSelfFitStartsNoFit()
    {
        const string obj = "no-self-fit";
        var ct = TestContext.Current.CancellationToken;
        var grades = Table(SyntheticSkyNight(300, veilFrom: 266, objectName: obj));

        foreach (var grade in grades.Values)
        {
            var verdict = LightGrading.Verdict(grades, grade, selfFit: false);
            verdict.LevelSigma.ShouldBe(float.NaN);
        }
        await LightGrading.SelfFitsLandedFor(obj).WaitAsync(ct);

        LightGrading.SelfFitsStartedFor(obj).ShouldBe(0);
    }

    /// <summary>
    /// A large group (20,000 frames, one a minute) builds its baselines without scanning the group per frame, plateau test
    /// included. The bound is a COUNT of the frames the plateau test's two side windows looked at, never a time: each window
    /// is two hours wide, so a binary search reads about 121 frames and 15 probes per window, under 300 a frame, while a scan
    /// of the group reads 40,000 a frame. The bound used to be the test's 20 s timeout over 100,000 frames, which a loaded
    /// arm runner ran out of with the binary search in place (a failed check on #2099).
    /// </summary>
    [Fact]
    public void ALargeGroupBuildsItsBaselinesWithoutScanningTheGroupPerFrame()
    {
        const int count = 20_000;
        var night = new DateOnly(2026, 7, 6);
        var start = new DateTimeOffset(2026, 7, 6, 10, 0, 0, TimeSpan.Zero);
        var frames = Enumerable.Range(0, count)
            .Select(i => ($"f{i}", Run("T", 1000f, 1f, night, start.AddMinutes(i))))
            .ToArray();
        var grades = Grades(frames);

        var local = LightGrading.LocalPatchiness(grades, frames[count / 2].Item2);

        local.ShouldBe(1f, 0.01f);
        var read = LightGrading.SideWindowFramesRead(grades);
        read.ShouldBeGreaterThan(count, "the plateau test's side windows were read, so the bound below is not passing on nothing");
        read.ShouldBeLessThan(400L * count, "a side window reads its own frames, not the group's");
    }

    [Fact]
    public void AFrameWithNoStarsIsNotGraded()
        => LightGrading.Grade(Frame(Filter.Luminance), StarList.Empty).ShouldBeNull();

    /// <summary>
    /// A light taken in daylight has no stars because the sky is bright, and is graded at zero with its twilight, so it reads
    /// poor and carries the sun mark: the last dawn frames of 2026-05-14, rejected by hand, were otherwise left as nothing.
    /// A flat has no stars by design and stays ungraded whatever the Sun does.
    /// </summary>
    [Fact]
    public void ADaylightLightWithNoStarsIsGradedPoorWithItsTwilight()
    {
        // Melbourne, 2026-05-15 06:55 local: past astronomical dark, the Sun rising.
        var dawn = new DateTimeOffset(2026, 5, 15, 6, 55, 0, TimeSpan.FromHours(10));
        Image At(FrameType type) => new([new float[4, 4]], BitDepth.Int16, 65535f, 0f, 0f,
            new ImageMeta("ASI533", dawn, TimeSpan.FromSeconds(30), type, "", 3.76f, 3.76f, 135, FocuserPositions.None,
                Filter.None, 1, 1, -5f, SensorType.Monochrome, 0, 0, RowOrder.TopDown, -37.876f, 145.178f));

        var grade = LightGrading.Grade(At(FrameType.Light), StarList.Empty) ?? throw new InvalidOperationException("a daylight light is graded");
        grade.Twilight.ShouldBe(TwilightPeriod.Dawn);
        var verdict = LightGrading.Verdict(Grades(("dawn", grade)), grade);
        verdict.Causes.ShouldBe(GradeCause.Sunrise);
        verdict.Shown.ShouldBeLessThanOrEqualTo(LightGrading.PoorBelow);

        LightGrading.Grade(At(FrameType.Flat), StarList.Empty).ShouldBeNull("a sky flat at dawn is not a bad light");
    }

    [Fact]
    public void TheColourRunsFromErrorThroughWarnToSuccess()
    {
        var palette = GuiTheme.DarkPalette;

        LightGradeColours.Colour(palette, 0.2f).ShouldBe(palette.Error);
        LightGradeColours.Colour(palette, LightGrading.PoorBelow).ShouldBe(palette.Error);
        LightGradeColours.Colour(palette, (LightGrading.PoorBelow + LightGrading.GoodFrom) / 2f).ShouldBe(palette.Warn);
        LightGradeColours.Colour(palette, LightGrading.GoodFrom).ShouldBe(palette.Success);
        LightGradeColours.Colour(palette, 1f).ShouldBe(palette.Success);
    }

    [Fact]
    public void AFileListEntryFindsItsGradeThroughTheFolderOnShow()
    {
        var folder = Path.Combine(Path.GetTempPath(), "graded");
        var state = new ViewerState { CurrentFolder = folder };
        var grade = Graded(Filter.Red, 4f);

        state.RecordFrameGrade(Path.Combine(folder, "light_001.fits"), grade);

        state.GradeOf("LIGHT_001.FITS").ShouldBe(grade, "a path is matched as the file system matches it on Windows");
        state.GradeOf("light_002.fits").ShouldBeNull();
    }

    [Fact]
    public async Task TheGradeSectionSaysTheShareTheMetricsAndTheBest()
    {
        var ct = TestContext.Current.CancellationToken;
        var document = await ViewerInfoPanelCollapseTests.NewColourDocumentAsync(ct);
        var state = new ViewerState();

        InfoPanelData.GetGradeReadout(state, document)?.Relative.ShouldBeNull("not graded until its stars are in");

        var key = LightGradeKey.Of(document.UnstretchedImage);
        state.RecordFrameGrade(document.FilePath, new LightGrade(key, new FrameMetrics(2.5f, 2.8f, 0.12f, 800), 4f));
        state.RecordFrameGrade(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(document.FilePath))!, "best.fits"),
            new LightGrade(key, new FrameMetrics(2f, 2.2f, 0.1f, 1000), 8f));

        var readout = InfoPanelData.GetGradeReadout(state, document) ?? throw new InvalidOperationException("a file has a grade section");
        readout.Relative.ShouldBe(0.5f);
        readout.Lines[0].ShouldBe("Quality: 50% of the best of 2 (0 s)");
        readout.Lines[1].ShouldBe("Scored stars: 800, HFD 2.50, FWHM 2.80, ecc 0.12");
        readout.BestName.ShouldBe("best.fits");
    }

    // One frame a minute with an even patchiness (the 1.5 % jitter 2026-09-10 measured, seeded) and the given sky level.
    private static LightGrade Timed(DateTimeOffset start, int minute, float sky, float patchiness, Random random)
        => Patchy(10f, patchiness * (1f + 0.015f * (random.NextSingle() + random.NextSingle() - 1f))) with
        {
            Taken = start.AddMinutes(minute),
            SkyLevel = sky * (1f + 0.002f * (random.NextSingle() + random.NextSingle() - 1f)),
        };

    /// <summary>
    /// A sky that turns against its own trend is cloud, even with an even patchiness and every star kept: on 2026-09-12 the second
    /// target's sky fell from 1.39 to 1.12 times the night's darkest for three hours, then climbed 4 to 8 % above that line from
    /// 03:55, the owner's end-of-night marks. A sky that climbs or falls smoothly all night (a target setting, rising) is not.
    /// </summary>
    [Fact]
    public void ASkyThatTurnsAgainstItsOwnTrendIsCloud()
    {
        var start = new DateTimeOffset(2026, 9, 12, 14, 0, 0, TimeSpan.Zero);
        var random = new Random(11);
        // Falling 1400 -> 1120 over 200 minutes; from minute 170 the sky stands 6 % above where that line would be.
        var turning = Enumerable.Range(0, 200)
            .Select(m => ($"t{m}", Timed(start, m, (1400f - 1.4f * m) * (m >= 170 ? 1.06f : 1f), 1f, random))).ToArray();
        var grades = Grades(turning);
        bool Cloud(string name) => (LightGrading.Verdict(grades, grades[name]).Causes & GradeCause.Cloud) != 0;

        Enumerable.Range(0, 170).Count(m => Cloud($"t{m}")).ShouldBe(0, "on its own trend");
        Enumerable.Range(170, 30).Count(m => Cloud($"t{m}")).ShouldBe(30, "6 % over the line it followed");
        var risen = LightGrading.Verdict(grades, grades["t185"]);
        risen.SkyRising.ShouldBeTrue();
        risen.SkyOverTrend.ShouldBeGreaterThan(1f + LightGrading.SkyRiseFrom);
        LightGrading.CloudInWords(risen).ShouldContain("brighter than its trend");

        // The same night climbing smoothly the whole way (a target setting into the glow) reads clear throughout.
        var climbing = Enumerable.Range(0, 200).Select(m => ($"c{m}", Timed(start, m, 1120f + 1.4f * m, 1f, random))).ToArray();
        var smooth = Grades(climbing);
        smooth.Values.Count(g => (LightGrading.Verdict(smooth, g).Causes & GradeCause.Cloud) != 0).ShouldBe(0);

        // And curving ever faster, which no line fits exactly: 1000 + 0.012 m^2 over 300 minutes (2.08x by the end).
        var curving = Enumerable.Range(0, 300).Select(m => ($"q{m}", Timed(start, m, 1000f + 0.012f * m * m, 1f, random))).ToArray();
        var convex = Grades(curving);
        convex.Values.Count(g => (LightGrading.Verdict(convex, g).Causes & GradeCause.Cloud) != 0).ShouldBe(0);
    }

    /// <summary>
    /// Every frame between two cloud frames no more than <see cref="LightGrading.CloudBracketSpan"/> apart is cloud (the owner's
    /// backtracking): on 2026-09-12 the owner marked 04:06 to 04:37 whole while its patchiness flickered between 1.0 and 1.76. Two
    /// cloud frames further apart leave the frames between them as measured.
    /// </summary>
    [Fact]
    public void FramesBetweenTwoCloudFramesWithinTheBracketSpanAreCloud()
    {
        var start = new DateTimeOffset(2026, 9, 12, 14, 0, 0, TimeSpan.Zero);
        var random = new Random(13);
        var frames = Enumerable.Range(0, 240).Select(m => ($"f{m}", Timed(start, m, 1000f, 1f, random))).ToArray();
        foreach (var m in new[] { 100, 112, 150, 170 })
        {
            frames[m] = ($"f{m}", Timed(start, m, 1000f, 2.2f, random));
        }
        var grades = Grades(frames);
        bool Cloud(int m) => (LightGrading.Verdict(grades, grades[$"f{m}"]).Causes & GradeCause.Cloud) != 0;

        Enumerable.Range(100, 13).All(Cloud).ShouldBeTrue("12 minutes apart: everything between is cloud");
        var filled = LightGrading.Verdict(grades, grades["f105"]);
        filled.InCloudRun.ShouldBeTrue();
        LightGrading.CloudInWords(filled).ShouldContain("between cloud frames", customMessage: "worded by the cloud around it, not its clear patchiness");
        LightGrading.CloudInWords(filled).ShouldNotContain("patchy");
        Cloud(150).ShouldBeTrue();
        Cloud(170).ShouldBeTrue();
        Enumerable.Range(151, 19).Count(Cloud).ShouldBe(0, "20 minutes apart: the frames between keep their own verdict");
        Cloud(99).ShouldBeFalse();
        Cloud(113).ShouldBeFalse();
    }

    /// <summary>
    /// Past the 1.20 local bar by no more than its neighbours' jitter, a frame needs a second sign: on 2026-09-10 nine clear frames
    /// sat 1.20 to 1.24 against their floor with their stars at 0.995 of their neighbours'. The same frame losing a third of its stars
    /// is cloud, and a marginal frame inside a cloud run joins it (the owner's backtracking): cloud creeps in and fades out.
    /// </summary>
    [Fact]
    public void AMarginalFrameIsCloudOnlyWithASecondSignOrBesideConfirmedCloud()
    {
        var start = new DateTimeOffset(2026, 9, 10, 11, 0, 0, TimeSpan.Zero);
        // An evening of steady frames at 1.10 (a rising target's sky, 1.4x the night's clearest) with the 1.5 % random jitter
        // 2026-09-10 measured (seeded: a periodic pattern's successive differences are nearly all equal, a jitter of zero), then a
        // clear stretch at 0.80 that sets the clearest.
        LightGrade At(int minute, float patchiness, int stars = 1000)
            => Patchy(10f, patchiness) with { Taken = start.AddMinutes(minute), Metrics = new FrameMetrics(2f, 2.2f, 0.1f, stars) };
        var random = new Random(7);
        var frames = new System.Collections.Generic.List<(string, LightGrade)>();
        for (var m = 0; m < 240; m++)
        {
            var jitter = 0.015f * (random.NextSingle() + random.NextSingle() + random.NextSingle() - 1.5f) * 2f;
            frames.Add(($"f{m}", At(m, m < 160 ? 1.10f * (1f + jitter) : 0.80f)));
        }
        frames[30] = ("flicker", At(30, 1.10f * 1.22f));
        frames[60] = ("dimmed", At(60, 1.10f * 1.22f, stars: 650));
        frames[100] = ("bank0", At(100, 1.10f * 2.2f));
        frames[101] = ("inside", At(101, 1.10f * 1.22f));
        frames[102] = ("bank1", At(102, 1.10f * 2.2f));
        var grades = Grades([.. frames]);
        bool Cloud(string name) => (LightGrading.Verdict(grades, grades[name]).Causes & GradeCause.Cloud) != 0;

        LightGrading.Verdict(grades, grades["flicker"]).LocalPatchiness.ShouldBeGreaterThan(LightGrading.LocalCloudFrom, "past the plain bar");
        var fv = LightGrading.Verdict(grades, grades["flicker"]);
        Cloud("flicker").ShouldBeFalse($"within its neighbours' jitter and no star lost: patch {fv.Patchiness} local {fv.LocalPatchiness} noise {fv.LocalNoise} stars {fv.StarRatio} run {fv.InCloudRun} sky {fv.NightSky}");
        Cloud("dimmed").ShouldBeTrue("the same patchiness with a third of its stars gone");
        Cloud("bank0").ShouldBeTrue();
        Cloud("inside").ShouldBeTrue("marginal, but between two confirmed cloud frames");
        LightGrading.InCloudRun(grades, grades["inside"]).ShouldBeTrue();
        LightGrading.InCloudRun(grades, grades["flicker"]).ShouldBeFalse();
    }

    /// <summary>
    /// The yardstick's cloud test reads both of Verdict's terms: a top-scoring frame that is cloud by its sky LEVEL alone (the
    /// 2026-07-06 LMC case, a flat patchiness) is not the yardstick, and a rising target's early frame, patchy against the night's
    /// clearest but not against its neighbours (the local floor), stays eligible. Every frame Verdict calls cloud is left out.
    /// </summary>
    [Fact]
    public void TheYardstickLeavesOutEveryFrameVerdictCallsCloudAndNoOther()
    {
        var night = new DateOnly(2026, 7, 6);
        var start = new DateTimeOffset(2026, 7, 6, 10, 0, 0, TimeSpan.Zero);
        var clear = Enumerable.Range(0, 12).Select(i => ($"c{i}", Run("LMC", 1000f + i, 1f, night, start.AddMinutes(i)) with { Score = 8f })).ToArray();
        var bright = Run("LMC", 2500f, 1f, night, start.AddMinutes(13)) with { Score = 10f };
        var sky = Grades([.. clear, ("bright", bright)]);
        (LightGrading.Verdict(sky, bright).Causes & GradeCause.Cloud).ShouldNotBe(GradeCause.None, "cloud by the sky term alone");
        LightGrading.BestScore(sky, bright.Key).ShouldBe(8f);

        // A rising target: patchiness falling 1.73 -> 1.0 over three hours, as on 2026-09-10; its first frame scores best.
        static float Climb(int i) => i < 90 ? 1.73f - 0.44f * i / 90f : i < 180 ? 1.29f - 0.29f * (i - 90) / 90f : 1f;
        var rising = Enumerable.Range(0, 300)
            .Select(i => ($"f{i}", Patchy(i == 0 ? 12f : 10f, Climb(i)) with { Taken = start.AddMinutes(i) })).ToArray();
        var grades = Grades(rising);
        LightGrading.Verdict(grades, rising[0].Item2).Patchiness.ShouldBeGreaterThan(LightGrading.CloudFrom, "patchy against the clearest");
        LightGrading.BestScore(grades, rising[0].Item2.Key).ShouldBe(12f, "not cloud against its neighbours, so it stays the yardstick");

        foreach (var table in new[] { sky, grades })
        {
            var best = LightGrading.BestScore(table, table.Values.First().Key);
            var clearMax = table.Values.Where(g => (LightGrading.Verdict(table, g).Causes & GradeCause.Cloud) == 0).Max(g => g.Score);
            best.ShouldBe(clearMax, "the yardstick is exactly the best frame Verdict calls clear");
        }
    }

    /// <summary>The Best the Grade line names is the frame the share is of: the best CLEAR frame, not a cloud frame scoring higher.</summary>
    [Fact]
    public async Task TheBestNamedIsTheYardstickNotACloudFrameScoringHigher()
    {
        var ct = TestContext.Current.CancellationToken;
        var document = await ViewerInfoPanelCollapseTests.NewColourDocumentAsync(ct);
        var state = new ViewerState();
        var key = LightGradeKey.Of(document.UnstretchedImage);
        var folder = Path.GetDirectoryName(Path.GetFullPath(document.FilePath))!;
        state.RecordFrameGrade(document.FilePath, new LightGrade(key, new FrameMetrics(2.5f, 2.8f, 0.12f, 800), 4f, Patchiness: 1f));
        for (var i = 0; i < 10; i++)
        {
            state.RecordFrameGrade(Path.Combine(folder, i == 0 ? "clear-best.fits" : $"clear{i}.fits"),
                new LightGrade(key, new FrameMetrics(2f, 2.2f, 0.1f, 1000), i == 0 ? 8f : 6f, Patchiness: 1f + i * 0.01f));
        }
        state.RecordFrameGrade(Path.Combine(folder, "BAD_cloud.fits"), new LightGrade(key, new FrameMetrics(1.8f, 2f, 0.1f, 1000), 10f, Patchiness: 3f));

        var readout = InfoPanelData.GetGradeReadout(state, document) ?? throw new InvalidOperationException("a file has a grade section");
        readout.Relative.ShouldBe(0.5f, "a share of the best clear frame, 8");
        readout.BestName.ShouldBe("clear-best.fits");
    }

    [Fact]
    public async Task AGradedFramesStarsAreSaidUnderGradeAndNotAgainInTheStatusLine()
    {
        var ct = TestContext.Current.CancellationToken;
        var document = await ViewerInfoPanelCollapseTests.NewColourDocumentAsync(ct);
        var state = new ViewerState();
        var findings = new FrameFindings(null, new StarList(
        [
            new ImagedStar(HFD: 2.5f, StarFWHM: 2.8f, SNR: 100f, Flux: 1000f, XCentroid: 8f, YCentroid: 8f, Ellipticity: 0.1f),
        ]), 2.5f, 2.8f);

        // Before a grade, the status line is the only place the stars are said.
        InfoPanelData.StarsStatus(document, state, findings).ShouldBe("Stars: 1  HFD: 2.50  FWHM: 2.80");

        // A single frame's grade, "the best of 1", says them under Grade, FWHM included, and the status line no longer does.
        state.RecordFrameGrade(document.FilePath,
            new LightGrade(LightGradeKey.Of(document.UnstretchedImage), new FrameMetrics(2.5f, 2.8f, 0.1f, 1), 4f));
        InfoPanelData.StarsStatus(document, state, findings).ShouldBeNull();
        var readout = InfoPanelData.GetGradeReadout(state, document) ?? throw new InvalidOperationException("a file has a grade section");
        readout.Lines[1].ShouldBe("Scored stars: 1, HFD 2.50, FWHM 2.80, ecc 0.10");
    }

    /// <summary>
    /// A graded row is tinted by its grade, an ungraded one keeps the list's ground, and the selected row keeps the
    /// selection colour, which says which frame is on show.
    /// </summary>
    [Fact]
    public void TheFileListTintsAGradedRowByItsGrade()
    {
        using var renderer = new RgbaImageRenderer(900, 700);
        var viewer = new ListViewer(renderer);
        viewer.UploadChannelTexture(ReadOnlySpan<float>.Empty, 0, 400, 300);
        var folder = Path.Combine(Path.GetTempPath(), "graded-list");
        var state = new ViewerState
        {
            ShowFileList = true,
            ShowInfoPanel = false,
            ShowHistogram = false,
            StretchMode = StretchMode.None,
            CurrentFolder = folder,
            ImageFileNames = ["a.fits", "b.fits", "c.fits", "d.fits"],
            SelectedFileIndex = 0,
        };
        state.RecordFrameGrade(Path.Combine(folder, "a.fits"), Graded(Filter.Luminance, 10f));
        state.RecordFrameGrade(Path.Combine(folder, "b.fits"), Graded(Filter.Luminance, 10f));
        state.RecordFrameGrade(Path.Combine(folder, "c.fits"), Graded(Filter.Luminance, 3f));

        viewer.Render(null, state);

        var palette = ViewerTheme.Palette;
        RowColour(viewer, renderer, 0).ShouldBe(palette.Selection);
        RowColour(viewer, renderer, 1).ShouldBe(LightGradeColours.RowTint(palette, 1f));
        RowColour(viewer, renderer, 2).ShouldBe(LightGradeColours.RowTint(palette, 0.3f));
        RowColour(viewer, renderer, 3).ShouldNotBe(LightGradeColours.RowTint(palette, 1f), "an ungraded row is not tinted");
    }

    // A row's highlight colour, read just inside its left edge where the name is not drawn.
    private static RGBAColor32 RowColour(ListViewer viewer, RgbaImageRenderer renderer, int row)
    {
        var region = viewer.GetRegisteredRegions().First(r => r.Result is HitResult.ListItemHit { Index: var i } && i == row);
        var x = (int)(region.X + 3);
        var y = (int)(region.Y + region.Height / 2);
        var offset = ((y * renderer.Surface.Width) + x) * 4;
        var p = renderer.Surface.Pixels;
        return new RGBAColor32(p[offset], p[offset + 1], p[offset + 2], p[offset + 3]);
    }

    private sealed class ListViewer : ImageRendererBase<RgbaImage>
    {
        public ListViewer(RgbaImageRenderer renderer) : base(renderer)
        {
            Width = renderer.Width;
            Height = renderer.Height;
            DpiScale = 1f;
            FontPath = AppFace.Text;
        }

        protected override void RenderImageQuad(IPreviewSource? source, ViewerState state,
            in DisplayRendition rendition, WCS? wcs,
            float left, float top, float right, float bottom, uint projW, uint projH,
            RenditionSlot slot, bool sampleBeforeChannels) { }

        protected override void RenderHistogramQuad(StretchUniforms stretch, HistogramDisplay histogram,
            ViewerState state, float left, float top, float right, float bottom, uint projW, uint projH) { }

        protected override void DrawEllipseOverlay(float cx, float cy, float semiMajor, float semiMinor,
            float rotationRad, RGBAColor32 color, float thickness) { }

        protected override void DrawCrossOverlay(float cx, float cy, float armLength, RGBAColor32 color) { }

        protected override void DrawLineOverlay(float x0, float y0, float x1, float y1,
            RGBAColor32 color, float thickness) { }

        protected override void OnResize(uint width, uint height) { }

        public override void UploadImageTexture(ReadOnlySpan<float> data, int channel,
            int width, int height) { }

        public override void UploadHistogramData(IPreviewSource source) { }

        protected override HistogramDisplay? GetHistogramDisplay() => null;
    }
}

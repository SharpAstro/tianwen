using System;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Coverage for <see cref="FrameQualityFilter"/>: MAD-based outlier
/// rejection on HFD, ellipticity and star count with a keep floor. Tests are
/// pure-function and run in &lt; 5 ms each (no images, no I/O).
/// </summary>
public class FrameQualityFilterTests(ITestOutputHelper output)
{
    /// <summary>
    /// Shared helper -- repeats a baseline metric N times and optionally
    /// appends a list of outliers. Cleaner than literal arrays for the
    /// "20 normal frames + 4 outliers" patterns used below.
    /// </summary>
    private static FrameMetrics[] Frames(int normalCount, float baseHfd, float baseEcc, params (float Hfd, float Ecc)[] outliers)
    {
        var arr = new FrameMetrics[normalCount + outliers.Length];
        for (var i = 0; i < normalCount; i++)
        {
            arr[i] = new FrameMetrics(baseHfd, baseHfd, baseEcc, StarCount: 1000);
        }
        for (var i = 0; i < outliers.Length; i++)
        {
            arr[normalCount + i] = new FrameMetrics(outliers[i].Hfd, outliers[i].Hfd, outliers[i].Ecc, StarCount: 1000);
        }
        return arr;
    }

    [Fact]
    public void Filter_Empty_KeepsAll()
    {
        var result = FrameQualityFilter.Filter(System.ReadOnlySpan<FrameMetrics>.Empty, sigma: 3f);
        result.KeptCount.ShouldBe(0);
        result.FloorTriggered.ShouldBeFalse();
        result.Reasons.Length.ShouldBe(0);
    }

    [Fact]
    public void Filter_FewerThan4_KeepsAllEvenWithObviousOutlier()
    {
        // MAD on 3 samples is statistical noise; the documented minimum
        // is 4. A 3-frame "session" with one obvious bloated frame still
        // returns all kept rather than gambling on a tiny-sample MAD.
        var metrics = Frames(2, baseHfd: 2.5f, baseEcc: 0.4f, (Hfd: 10f, Ecc: 0.9f));
        var result = FrameQualityFilter.Filter(metrics, sigma: 3f);
        result.KeptCount.ShouldBe(3);
        result.FloorTriggered.ShouldBeFalse();
        result.Reasons.ShouldAllBe(r => r == FrameRejectReason.Kept);
    }

    [Fact]
    public void Filter_AllIdentical_KeepsAll()
    {
        // MAD = 0, so the lines are drawn by the least spreads; no frame is
        // off the median at all, so nothing is rejected.
        var metrics = Frames(10, baseHfd: 2.8f, baseEcc: 0.45f);
        var result = FrameQualityFilter.Filter(metrics, sigma: 3f);
        result.KeptCount.ShouldBe(10);
        result.FloorTriggered.ShouldBeFalse();
    }

    [Fact]
    public void Filter_OneHfdOutlier_DropsIt()
    {
        // 10 frames at HFD 2.5 (ecc 0.5) plus one bloated at HFD 5.0.
        // The bloated frame is the only one above the threshold.
        var metrics = Frames(10, baseHfd: 2.5f, baseEcc: 0.5f, (Hfd: 5f, Ecc: 0.5f));
        var result = FrameQualityFilter.Filter(metrics, sigma: 3f);

        result.KeptCount.ShouldBe(10);
        result.FloorTriggered.ShouldBeFalse();
        result.Reasons[10].ShouldBe(FrameRejectReason.HfdTooBroad);
        // First 10 frames remain Kept.
        for (var i = 0; i < 10; i++)
        {
            result.Reasons[i].ShouldBe(FrameRejectReason.Kept);
        }
    }

    [Fact]
    public void Filter_OneEccOutlier_DropsIt()
    {
        // 10 frames at HFD 2.5, ecc 0.45; one outlier with HFD identical
        // but ecc 0.85 (badly elongated). HfdTooBroad must NOT fire --
        // HFD is fine; only EllipticityTooHigh is the right reason.
        var metrics = Frames(10, baseHfd: 2.5f, baseEcc: 0.45f, (Hfd: 2.5f, Ecc: 0.85f));
        var result = FrameQualityFilter.Filter(metrics, sigma: 3f);

        result.KeptCount.ShouldBe(10);
        result.FloorTriggered.ShouldBeFalse();
        result.Reasons[10].ShouldBe(FrameRejectReason.EllipticityTooHigh);
    }

    [Fact]
    public void Filter_BothHfdAndEccOutOfBounds_ReportsBothFlags()
    {
        // Single outlier fails HFD and ecc simultaneously. With flags
        // both bits are set; the enum literal `HfdTooBroad |
        // EllipticityTooHigh` is the combined reason.
        var metrics = Frames(10, baseHfd: 2.5f, baseEcc: 0.45f, (Hfd: 5f, Ecc: 0.85f));
        var result = FrameQualityFilter.Filter(metrics, sigma: 3f);

        result.KeptCount.ShouldBe(10);
        result.Reasons[10].ShouldBe(FrameRejectReason.HfdTooBroad | FrameRejectReason.EllipticityTooHigh);
    }

    [Fact]
    public void Filter_StarCountOutlier_DropsIt()
    {
        // 10 frames at ~1000 stars (small jitter so MAD > 0), one at
        // 100 stars (cloud / haze). Triggers StarCountTooLow.
        var arr = new FrameMetrics[11];
        for (var i = 0; i < 10; i++)
        {
            arr[i] = new FrameMetrics(MedianHfd: 2.5f, MedianFwhm: 2.5f,
                MedianEllipticity: 0.45f, StarCount: 1000 + i);
        }
        arr[10] = new FrameMetrics(MedianHfd: 2.5f, MedianFwhm: 2.5f,
            MedianEllipticity: 0.45f, StarCount: 100);

        var result = FrameQualityFilter.Filter(arr, sigma: 3f);

        result.KeptCount.ShouldBe(10);
        result.Reasons[10].ShouldBe(FrameRejectReason.StarCountTooLow);
    }

    [Fact]
    public void Filter_ReportsTheLinesItDrew()
    {
        // The limits a caller logs to say WHY a frame went: median + sigma x 1.4826 x MAD on the right-tail
        // metrics, median - the same on the star count. The ten frames' star counts are 1000, 1050 .. 1450 and the
        // eleventh 100: over all eleven the median is 1200 and the MAD 150.
        var arr = new FrameMetrics[11];
        for (var i = 0; i < 10; i++)
        {
            arr[i] = new FrameMetrics(MedianHfd: 2.5f, MedianFwhm: 2.5f, MedianEllipticity: 0.45f, StarCount: 1000 + (50 * i));
        }
        arr[10] = new FrameMetrics(MedianHfd: 2.5f, MedianFwhm: 2.5f, MedianEllipticity: 0.45f, StarCount: 100);

        var result = FrameQualityFilter.Filter(arr, sigma: 3f);

        result.Limits.Drawn.ShouldBeTrue();
        result.Limits.StarsBelow.ShouldBe(1200f - 3f * 1.4826f * 150f, 0.01f);
        result.Limits.HfdAbove.ShouldBe(2.75f, 1e-5f, "a metric with no spread draws its line a tenth off the median");
        result.Limits.EllipticityAbove.ShouldBe(0.5839f, 1e-4f, "stars 1.12 times as long as wide, then 1.23 times");
        arr[10].StarCount.ShouldBeLessThan((int)result.Limits.StarsBelow, "the dropped frame sits under the line it was dropped by");
    }

    /// <summary>Twenty lights of a night that hardly changed, and one that is off: its stars that much wider, or longer for their width.</summary>
    private static FrameMetrics[] SteadyNight(float wider, float longer = 1f)
    {
        var lights = new FrameMetrics[21];
        for (var i = 0; i < 20; i++)
        {
            lights[i] = new FrameMetrics(2.5f + (0.002f * (i % 5)), 2.2f, 0.45f + (0.002f * (i % 5)), 1000 + (i % 5));
        }
        var usual = lights[2];
        lights[20] = usual with { MedianHfd = usual.MedianHfd * wider, MedianEllipticity = FrameQualityFilter.EllipticityOfLonger(usual.MedianEllipticity, longer - 1f) };
        return lights;
    }

    /// <summary>
    /// On a night whose lights are all alike three spreads are next to nothing. A light goes there for stars a tenth wider than usual, or a tenth longer for their width, and not for being the least
    /// good of many good ones.
    /// </summary>
    [Theory]
    [InlineData(1.09f, 1f, FrameRejectReason.Kept)]
    [InlineData(1.11f, 1f, FrameRejectReason.HfdTooBroad)]
    [InlineData(1f, 1.09f, FrameRejectReason.Kept)]
    [InlineData(1f, 1.11f, FrameRejectReason.EllipticityTooHigh)]
    public void OnASteadyNightALightGoesWhereItsStarsAreATenthWorse(float wider, float longer, FrameRejectReason expected)
    {
        var result = FrameQualityFilter.Filter(SteadyNight(wider, longer), FrameQualityFilter.DefaultSigma);

        result.Reasons[20].ShouldBe(expected);
        result.Reasons[..20].ShouldAllBe(static reason => reason == FrameRejectReason.Kept);
    }

    /// <summary>The cut stays the caller's: at half of it a light goes that is half as far off.</summary>
    [Theory]
    [InlineData(1.04f, 1.5f, FrameRejectReason.Kept)]
    [InlineData(1.06f, 1.5f, FrameRejectReason.HfdTooBroad)]
    [InlineData(1.06f, 3f, FrameRejectReason.Kept)]
    public void AFinerCutIsFinerOnASteadyNightToo(float wider, float sigma, FrameRejectReason expected)
        => FrameQualityFilter.Filter(SteadyNight(wider), sigma).Reasons[20].ShouldBe(expected);

    /// <summary>Where the night itself changed, its own spread draws the line, as ever: here three times a tenth and a half.</summary>
    [Theory]
    [InlineData(1.3f, FrameRejectReason.Kept)]
    [InlineData(1.5f, FrameRejectReason.HfdTooBroad)]
    public void OnARestlessNightItsOwnSpreadDrawsTheLine(float wider, FrameRejectReason expected)
    {
        var lights = Enumerable.Range(0, 21).Select(static i => new FrameMetrics(2.5f * (1f + (0.1f * ((i % 5) - 2))), 2.2f, 0.45f, 1000)).ToArray();
        lights[20] = lights[20] with { MedianHfd = 2.5f * wider };

        FrameQualityFilter.Filter(lights, sigma: 3f).Reasons[20].ShouldBe(expected);
    }

    /// <summary>
    /// A count of stars is not forgiven a tenth. On a steady night 4 in 100 are not missing by chance: something lies before them, as a power line did on six lights of the archive, and it leaves a
    /// stripe in the stack. But the faintest stars come and go by the noise alone, and of 43 stars one is no sign of anything.
    /// </summary>
    [Theory]
    [InlineData(4100, 4070, FrameRejectReason.Kept)]
    [InlineData(4100, 3936, FrameRejectReason.StarCountTooLow)]
    [InlineData(43, 42, FrameRejectReason.Kept)]
    [InlineData(43, 39, FrameRejectReason.Kept)]
    [InlineData(43, 34, FrameRejectReason.StarCountTooLow)]
    public void OnASteadyNightALightGoesForStarsThatAreMissingAndNotForTheFaintestFew(int usual, int stars, FrameRejectReason expected)
    {
        var lights = Enumerable.Range(0, 21).Select(i => new FrameMetrics(2.5f, 2.2f, 0.45f, i < 20 ? usual : stars)).ToArray();

        FrameQualityFilter.Filter(lights, sigma: 3f).Reasons[20].ShouldBe(expected);
    }

    /// <summary>
    /// Where the cap spares some of the lights past a line, the worst go first, whatever they are worst in. Half the stars are gone from one of these and the other's are an eighth wider, which is
    /// many more of the night's spreads, for its stars were all as wide.
    /// </summary>
    [Fact]
    public void TheLightThatIsWorstGoesFirstWhateverItIsWorstIn()
    {
        var lights = Enumerable.Range(0, 22).Select(static i => new FrameMetrics(2.5f + (0.001f * (i % 5)), 2.2f, 0.45f, 960 + (20 * (i % 5)))).ToArray();
        lights[20] = lights[20] with { MedianHfd = 2.82f };
        lights[21] = lights[21] with { StarCount = 500 };
        FrameQualityFilter.Filter(lights, sigma: 3f).Reasons[20..].ShouldBe([FrameRejectReason.HfdTooBroad, FrameRejectReason.StarCountTooLow], "premise: both are past a line");

        var result = FrameQualityFilter.Filter(lights, sigma: 3f, maxRejectFraction: 0.05f);

        result.FloorTriggered.ShouldBeTrue("premise: one of the two may go");
        result.Reasons[20..].ShouldBe([FrameRejectReason.Kept, FrameRejectReason.StarCountTooLow]);
    }

    [Fact]
    public void Filter_DrawsNoLinesBelowFourFrames()
    {
        var result = FrameQualityFilter.Filter(Frames(2, baseHfd: 2.5f, baseEcc: 0.4f, (Hfd: 10f, Ecc: 0.9f)), sigma: 3f);

        result.Limits.Drawn.ShouldBeFalse("with too few frames to estimate a spread the gate keeps all and draws nothing");
    }

    [Fact]
    public void Filter_WouldRejectMoreThanTheCap_CapsBySeverity()
    {
        // 20 frames where 5 are clear HFD outliers. The cap is passed EXPLICITLY, because this
        // test is about the floor MECHANISM and not about which fraction is configured: the shared
        // default moved from 0.20 to the dataset bake's 0.50 when `tianwen stack` and the bake were
        // unified on one admission rule, and a mechanism test that silently re-tunes itself from a
        // default is a test of the default.
        //
        // At 0.20 the MAD threshold flags all 5 and the floor caps rejection at
        // floor(0.20 * 20) = 4 by severity, so the 5th (least-severe) outlier gets a reprieve.
        //
        // Baseline body has small HFD jitter (0.01 px) so MAD > 0 --
        // a degenerate MAD = 0 distribution can't rank rejects by
        // severity. Outliers are graduated 4.5, 4.8, 5.0, 5.2, 5.5 so
        // the floor reprieves the 4.5 one (smallest deviation from
        // median) and rejects the other four.
        //
        // Note: when >50% of frames are "outliers", the median itself
        // moves into the outliers and the MAD-based detector flips its
        // notion of "what's normal". That's a known limitation of
        // median-based filters and not what this test exercises -- the
        // 20% floor is a guard rail for sessions with a long right
        // tail (typical drift case), not for sessions where the
        // majority of frames are bad.
        var baseline = Enumerable.Range(0, 15)
            .Select(i => (Hfd: 2.50f + 0.005f * (i - 7), Ecc: 0.45f))
            .ToArray();
        var outliers = new[]
        {
            (Hfd: 4.5f, Ecc: 0.45f), (Hfd: 5.0f, Ecc: 0.45f),
            (Hfd: 5.5f, Ecc: 0.45f), (Hfd: 4.8f, Ecc: 0.45f),
            (Hfd: 5.2f, Ecc: 0.45f),
        };
        var metrics = baseline.Concat(outliers)
            .Select(t => new FrameMetrics(t.Hfd, t.Hfd, t.Ecc, 1000))
            .ToArray();
        var result = FrameQualityFilter.Filter(metrics, sigma: 3f, maxRejectFraction: 0.20f);

        result.KeptCount.ShouldBe(16); // 20 - floor(0.20 * 20) = 16
        result.FloorTriggered.ShouldBeTrue();

        // 4 of the 5 outliers should be rejected, baselines all kept.
        for (var i = 0; i < 15; i++)
        {
            result.Reasons[i].ShouldBe(FrameRejectReason.Kept);
        }
        var outlierReasons = result.Reasons.Skip(15).ToArray();
        outlierReasons.Count(r => r != FrameRejectReason.Kept).ShouldBe(4);
        // The reprieved frame must be the lowest-HFD outlier (4.5).
        outlierReasons[0].ShouldBe(FrameRejectReason.Kept);
    }

    /// <summary>
    /// A frame with no detected stars is rejected whatever the gate is set to, including on the
    /// documented "off" path. It cannot be registered and cannot contribute, so this is a validity
    /// check and not a tuning choice.
    ///
    /// <para>The rule used to live in the dataset bake's own analyzer, so `tianwen stack` kept such
    /// frames unconditionally. That is the divergence this pins shut.</para>
    /// </summary>
    [Theory]
    [InlineData(3f)]
    [InlineData(0f)]     // the gate explicitly off
    [InlineData(-1f)]
    public void AFrameWithNoStarsIsRejectedAtAnySigma(float sigma)
    {
        var metrics = Enumerable.Range(0, 10)
            .Select(i => new FrameMetrics(2.5f, 2.5f, 0.45f, i == 4 ? 0 : 1000))
            .ToArray();

        var result = FrameQualityFilter.Filter(metrics, sigma);

        result.Reasons[4].ShouldBe(FrameRejectReason.StarCountTooLow);
        result.KeptCount.ShouldBe(9);
    }

    /// <summary>
    /// A zero-star frame takes no part in the statistics. With one zero among a tight body, a
    /// two-sided MAD that counted it would be inflated by the whole distance to zero, widening the
    /// tolerance for everything else.
    /// </summary>
    [Fact]
    public void AZeroStarFrameDoesNotWidenTheThresholdForTheRest()
    {
        // 19 frames at 1000 stars with one genuine left-tail outlier at 400, plus one zero.
        var metrics = Enumerable.Range(0, 21)
            .Select(i => new FrameMetrics(2.5f + 0.005f * (i % 7), 2.5f, 0.45f,
                i == 0 ? 0 : i == 1 ? 400 : 1000 + (i % 5)))
            .ToArray();

        var result = FrameQualityFilter.Filter(metrics, sigma: 3f);

        result.Reasons[0].ShouldBe(FrameRejectReason.StarCountTooLow);
        result.Reasons[1].ShouldBe(FrameRejectReason.StarCountTooLow);
    }

    /// <summary>
    /// A cap that works out to zero rejected frames reprieves every flagged frame. It used to index
    /// one past the end of a sorted severity copy: `sevSorted[n - maxReject]` with `maxReject == 0`
    /// is `sevSorted[n]`. Reachable on the old 0.20 default at exactly the minimum session length,
    /// since floor(0.20 * 4) is 0.
    /// </summary>
    [Fact]
    public void ACapOfZeroReprievesEveryFlaggedFrameInsteadOfThrowing()
    {
        var metrics = new[]
        {
            new FrameMetrics(2.50f, 2.50f, 0.45f, 1000),
            new FrameMetrics(2.51f, 2.51f, 0.45f, 1000),
            new FrameMetrics(2.49f, 2.49f, 0.45f, 1000),
            new FrameMetrics(9.00f, 9.00f, 0.45f, 1000),   // an unmistakable outlier
        };

        var result = FrameQualityFilter.Filter(metrics, sigma: 3f, maxRejectFraction: 0f);

        result.KeptCount.ShouldBe(4);
        result.FloorTriggered.ShouldBeTrue();
    }

    /// <summary>
    /// The cap is a BOUND, including when severities tie. The previous form took a cutoff VALUE off
    /// a sorted copy and reprieved `severity &lt; cutoff`, which reprieves nobody sitting exactly on
    /// it, so a tie at the cutoff left more than the cap rejected.
    /// </summary>
    [Fact]
    public void TiedSeveritiesCannotPushRejectionPastTheCap()
    {
        // 12 frames: 8 tight, 4 outliers at the IDENTICAL HFD so their severities tie exactly.
        var metrics = Enumerable.Range(0, 12)
            .Select(i => i < 8
                ? new FrameMetrics(2.50f + 0.005f * (i - 4), 2.5f, 0.45f, 1000)
                : new FrameMetrics(6.0f, 6.0f, 0.45f, 1000))
            .ToArray();

        var result = FrameQualityFilter.Filter(metrics, sigma: 3f, maxRejectFraction: 0.25f);

        // floor(0.25 * 12) = 3, so exactly three of the four tied outliers may be rejected.
        (metrics.Length - result.KeptCount).ShouldBe(3);
        result.FloorTriggered.ShouldBeTrue();
    }

    [Fact]
    public void Filter_SigmaZero_NoOp()
    {
        // sigma=0 is the documented "off" path for the field-level
        // option. The filter should keep everything regardless of how
        // bad the outlier looks.
        var metrics = Frames(10, baseHfd: 2.5f, baseEcc: 0.45f, (Hfd: 50f, Ecc: 0.99f));
        var result = FrameQualityFilter.Filter(metrics, sigma: 0f);

        result.KeptCount.ShouldBe(11);
        result.FloorTriggered.ShouldBeFalse();
        result.Reasons.ShouldAllBe(r => r == FrameRejectReason.Kept);
    }

    [Fact]
    public void Filter_SoLPierWLikeDistribution_DropsEarlyBloatedFrames()
    {
        // Mimic the SoL pierW observation: 28 frames at "good" PSF
        // quality (HFD 2.85, ecc 0.55 -- matches the per-frame medians
        // we logged for late pierW), plus 4 "early bloated" frames at
        // HFD ~3.7 (early pierW). Sigma=3.0 should catch all 4 as
        // outliers without triggering the 80% floor (4/32 = 12.5% which
        // is below the 20% cap).
        var bloated = new[]
        {
            (Hfd: 3.67f, Ecc: 0.527f),
            (Hfd: 3.71f, Ecc: 0.522f),
            (Hfd: 3.73f, Ecc: 0.520f),
            (Hfd: 3.65f, Ecc: 0.530f),
        };
        var metrics = Frames(28, baseHfd: 2.85f, baseEcc: 0.55f, bloated);
        var result = FrameQualityFilter.Filter(metrics, sigma: 3f);

        result.KeptCount.ShouldBe(28); // 4 bloated rejected
        result.FloorTriggered.ShouldBeFalse();

        // The 4 bloated frames (indices 28..31) are the rejects. The
        // 28 good frames stay.
        for (var i = 0; i < 28; i++)
        {
            result.Reasons[i].ShouldBe(FrameRejectReason.Kept);
        }
        for (var i = 28; i < 32; i++)
        {
            result.Reasons[i].ShouldBe(FrameRejectReason.HfdTooBroad);
        }
    }

    /// <summary>
    /// Mosaics of seven panels with five lights each: every second panel lies in a crowded part of the sky, the last was taken on a night of bad air, and in one of the crowded ones a light went soft
    /// and another through a cloud. By the way, each number of a good light is off by a twelfth.
    /// </summary>
    private static (FrameMetrics[] Metrics, int[] Panels) Mosaic(int seed)
    {
        var random = new Random(seed);
        var metrics = new FrameMetrics[7 * 5];
        var panels = new int[metrics.Length];
        for (var i = 0; i < metrics.Length; i++)
        {
            var panel = panels[i] = i / 5;
            var hfd = (panel == 6 ? 3.1f : 2.4f) * About() * (i == Soft ? 1.9f : 1f);
            var stars = (panel % 2 == 0 ? 600 : 3200) * About() * (i == Clouded ? 0.2f : 1f);
            metrics[i] = new FrameMetrics(hfd, hfd, 0.4f * About(), (int)stars);
        }
        return (metrics, panels);

        // A bell curve of a twelfth, so that the night's own spread draws the lines.
        float About() => 1f + (0.08f * MathF.Sqrt(-2f * MathF.Log(1f - random.NextSingle())) * MathF.Cos(MathF.Tau * random.NextSingle()));
    }

    private const int Soft = 6, Clouded = 18;

    /// <summary>
    /// A light of a mosaic is held against the others of its panel, by what those and all panels together say is usual. As one sky the clouded light passes, for a crowded panel has many stars left, and
    /// each panel by itself loses one good light in twenty, for five cannot say what is usual.
    /// </summary>
    [Fact]
    public void ALightOfAMosaicIsHeldAgainstItsPanel()
    {
        const int Mosaics = 60;
        var (together, asOneSky, byThemselves) = (new Tally(), new Tally(), new Tally());
        for (var seed = 1; seed <= Mosaics; seed++)
        {
            var (metrics, panels) = Mosaic(seed);

            together.Count(FrameQualityFilter.Filter(metrics, sigma: 3f, panels: panels).Reasons);
            asOneSky.Count(FrameQualityFilter.Filter(metrics, sigma: 3f).Reasons);
            byThemselves.Count([.. metrics.Chunk(5).SelectMany(static panel => FrameQualityFilter.Filter(panel, sigma: 3f).Reasons)]);
        }

        output.WriteLine($"of {33 * Mosaics} good lights {together.GoodOnesLost} go, {asOneSky.GoodOnesLost} as one sky, {byThemselves.GoodOnesLost} by themselves; found "
            + $"{together.Soft}, {asOneSky.Soft}, {byThemselves.Soft} soft ones and {together.Clouded}, {asOneSky.Clouded}, {byThemselves.Clouded} clouded ones of {Mosaics}");
        together.Soft.ShouldBe(Mosaics);
        together.Clouded.ShouldBe(Mosaics);
        together.GoodOnesLost.ShouldBeLessThan(33 * Mosaics / 50);
        asOneSky.Clouded.ShouldBe(0);
        byThemselves.GoodOnesLost.ShouldBeGreaterThan(33 * Mosaics / 30);
    }

    private sealed class Tally
    {
        public int Soft { get; private set; }

        public int Clouded { get; private set; }

        public int GoodOnesLost { get; private set; }

        public void Count(FrameRejectReason[] reasons)
        {
            Soft += reasons[FrameQualityFilterTests.Soft].HasFlag(FrameRejectReason.HfdTooBroad) ? 1 : 0;
            Clouded += reasons[FrameQualityFilterTests.Clouded].HasFlag(FrameRejectReason.StarCountTooLow) ? 1 : 0;
            GoodOnesLost += reasons.Where(static (reason, i) => reason != FrameRejectReason.Kept && i is not (FrameQualityFilterTests.Soft or FrameQualityFilterTests.Clouded)).Count();
        }
    }

    /// <summary>
    /// A panel is judged by its own night, however even the night of the panel beside it was. Here its stars grow wider, longer and two fifths fewer from its first light to its last, and none of these
    /// lights is one to leave out. The one that went soft goes in either panel: in the even one it is a seventh wider than the others, as some good lights of the restless one are. And each panel's lines
    /// are told in its own numbers.
    /// </summary>
    [Theory]
    [InlineData(60)]
    [InlineData(20)]
    [InlineData(8)]
    public void APanelIsJudgedByItsOwnNight(int lights)
    {
        const int Even = 60;
        var metrics = new FrameMetrics[Even + lights];
        for (var i = 0; i < Even; i++)
        {
            var off = (i % 5) - 2;
            metrics[i] = new FrameMetrics(2.4f * (1f + (0.002f * off)), 2.4f, 0.42f + (0.002f * off), 3500 + (20 * off));
        }
        for (var i = 0; i < lights; i++)
        {
            // From -1 at the panel's first light to 1 at its last.
            var hour = (2f * i / (lights - 1)) - 1f;
            metrics[Even + i] = new FrameMetrics(2.7f * (1f + (0.16f * hour)), 2.7f, 0.46f * (1f + (0.36f * hour)), (int)(1500f * (1f - (0.25f * hour))));
        }
        var (soft, softer) = (30, Even + (lights / 2));
        metrics[soft] = metrics[soft] with { MedianHfd = 1.15f * metrics[soft].MedianHfd };
        metrics[softer] = metrics[softer] with { MedianHfd = 1.8f * metrics[softer].MedianHfd };
        int[] panels = [.. Enumerable.Range(0, metrics.Length).Select(static i => i < Even ? 4 : 9)];

        var result = FrameQualityFilter.Filter(metrics, sigma: 3f, panels: panels);

        result.Reasons.Index().Where(static each => each.Item != FrameRejectReason.Kept).ShouldBe([(soft, FrameRejectReason.HfdTooBroad), (softer, FrameRejectReason.HfdTooBroad)]);
        var limits = result.LimitsOfPanels.ShouldNotBeNull();
        limits.Keys.ShouldBe([4, 9], ignoreOrder: true);
        metrics.Index().Where(each => IsPast(each.Item, limits[panels[each.Index]])).Select(static each => each.Index).ShouldBe([soft, softer], "the lines are in the numbers of the panel");

        static bool IsPast(FrameMetrics light, FrameGateLimits lines)
            => light.MedianHfd > lines.HfdAbove || light.MedianEllipticity > lines.EllipticityAbove || light.StarCount < lines.StarsBelow;
    }

    /// <summary>A panel of three lights says nothing of what is usual, so it is kept whole, as a session of three is; a light without a star is no light in any panel.</summary>
    [Fact]
    public void APanelOfThreeLightsIsNotJudged()
    {
        var (metrics, panels) = Mosaic(seed: 1);
        FrameMetrics[] few = [new(2.4f, 2.4f, 0.4f, 600), new(9f, 9f, 0.9f, 40), new(2.4f, 2.4f, 0.4f, 0), new(2.5f, 2.5f, 0.4f, 610)];

        var result = FrameQualityFilter.Filter([.. metrics, .. few], sigma: 3f, panels: [.. panels, 7, 7, 7, 7]);

        result.Reasons[^4..].ShouldBe([FrameRejectReason.Kept, FrameRejectReason.Kept, FrameRejectReason.StarCountTooLow, FrameRejectReason.Kept]);
        result.Reasons[..^4].ShouldBe(FrameQualityFilter.Filter(metrics, sigma: 3f, panels: panels).Reasons, "and it moves no line for the others");
        result.KeptCount.ShouldBe(result.Reasons.Count(static reason => reason == FrameRejectReason.Kept));
    }

    /// <summary>
    /// A least spread is that of the panel's own numbers, however unlike the panel beside it is: of two steady panels whose stars differ in length or in number, each has the lines it would have by
    /// itself, and one light of the first that is a little off is judged by them.
    /// </summary>
    [Theory]
    [InlineData(30, 0.35f, 1000, 30, 0.50f, 1000, 1.05f, 1000, FrameRejectReason.Kept)]
    [InlineData(30, 0.35f, 1000, 30, 0.50f, 1000, 1.11f, 1000, FrameRejectReason.EllipticityTooHigh)]
    [InlineData(30, 0.30f, 1000, 30, 0.60f, 1000, 1.02f, 1000, FrameRejectReason.Kept)]
    [InlineData(20, 0.60f, 1000, 40, 0.35f, 1000, 1.3f, 1000, FrameRejectReason.EllipticityTooHigh)]
    [InlineData(30, 0.4f, 43, 30, 0.4f, 4100, 1f, 42, FrameRejectReason.Kept)]
    [InlineData(30, 0.4f, 100, 30, 0.4f, 3000, 1f, 97, FrameRejectReason.Kept)]
    [InlineData(30, 0.4f, 600, 30, 0.4f, 3200, 1f, 584, FrameRejectReason.Kept)]
    [InlineData(20, 0.4f, 3000, 40, 0.4f, 100, 1f, 2750, FrameRejectReason.StarCountTooLow)]
    public void ALeastSpreadOfAMosaicIsThatOfThePanel(int lights, float ecc, int stars, int others, float otherEcc, int otherStars, float longer, int offStars, FrameRejectReason expected)
    {
        FrameMetrics[] first = [.. Enumerable.Repeat(new FrameMetrics(2.5f, 2.2f, ecc, stars), lights)];
        first[0] = first[0] with { MedianEllipticity = FrameQualityFilter.EllipticityOfLonger(ecc, longer - 1f), StarCount = offStars };
        FrameMetrics[] second = [.. Enumerable.Repeat(new FrameMetrics(2.5f, 2.2f, otherEcc, otherStars), others)];
        int[] panels = [.. Enumerable.Range(0, lights + others).Select(i => i < lights ? 0 : 1)];

        var result = FrameQualityFilter.Filter([.. first, .. second], sigma: 3f, panels: panels);

        result.Reasons[0].ShouldBe(expected);
        result.Reasons[1..].ShouldAllBe(static reason => reason == FrameRejectReason.Kept);
        var limits = result.LimitsOfPanels.ShouldNotBeNull();
        foreach (var (panel, alone) in new[] { (0, first), (1, second) })
        {
            var byItself = FrameQualityFilter.Filter(alone, sigma: 3f).Limits;
            limits[panel].EllipticityAbove.ShouldBe(byItself.EllipticityAbove, 1e-4f);
            limits[panel].StarsBelow.ShouldBe(byItself.StarsBelow, 0.01f);
        }
    }

    /// <summary>One panel is a session, and is judged as one.</summary>
    [Fact]
    public void OnePanelIsJudgedAsASession()
    {
        var metrics = Mosaic(seed: 2).Metrics[..5];

        var (alone, session) = (FrameQualityFilter.Filter(metrics, sigma: 2f, panels: new int[5]), FrameQualityFilter.Filter(metrics, sigma: 2f));

        alone.Reasons.ShouldBe(session.Reasons);
        alone.Limits.ShouldBe(session.Limits);
        alone.LimitsOfPanels.ShouldBeNull("one sky has one set of lines");
    }
}

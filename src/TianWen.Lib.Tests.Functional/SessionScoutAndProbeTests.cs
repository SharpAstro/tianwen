using Shouldly;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing;
using TianWen.Lib.Tests;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// Integration tests for the FOV obstruction scout flow. Pure-function classifier tests
/// live in <c>SessionScoutClassifierTests</c> in the unit-test project.
/// </summary>
[Collection("Session")]
public class SessionScoutAndProbeTests(ITestOutputHelper output)
{
    private const int TrueBestFocusPosition = 1000;

    /// <summary>
    /// Vienna winter night, 2025-12-15 22:00 UTC. M13 is below horizon (alt ~−40°),
    /// so we use M45 (high) and Seagull (rising) for tests where altitude matters.
    /// </summary>
    private static readonly DateTimeOffset WinterNightStart = new(2025, 12, 15, 22, 0, 0, TimeSpan.Zero);

    private async Task<SessionTestContext> CreateScoutSessionAsync(
        ScheduledObservation[] observations,
        SessionConfiguration? configuration = null,
        CancellationToken cancellationToken = default)
    {
        var config = configuration ?? SessionTestHelper.DefaultConfiguration with
        {
            // Short scout exposure so test loops finish quickly under fake time
            ScoutExposure = TimeSpan.FromSeconds(2)
        };

        var ctx = await SessionTestHelper.CreateSessionAsync(
            output, config, observations, now: WinterNightStart, focalLength: 480, cancellationToken: cancellationToken);

        ctx.Camera.TrueBestFocus = TrueBestFocusPosition;
        ctx.Camera.FocusPosition = TrueBestFocusPosition;

        // Move focuser to best focus
        await ctx.Focuser.BeginMoveAsync(TrueBestFocusPosition, cancellationToken);
        while (await ctx.Focuser.GetIsMovingAsync(cancellationToken))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
        }

        return ctx;
    }

    // The fake camera lazily sizes its readout window on the first exposure; the oracle / gauge FOV
    // computation reads NumX/NumY/BinX up front, so set a full-frame readout explicitly for the
    // tests that call those helpers without first taking a frame.
    private static void InitCameraReadout(SessionTestContext ctx)
    {
        ctx.Camera.BinX = 1;
        ctx.Camera.NumX = ctx.Camera.CameraXSize;
        ctx.Camera.NumY = ctx.Camera.CameraYSize;
    }

    private static ScheduledObservation Obs(double ra, double dec, string name)
        => new(
            new Target(ra, dec, name, null),
            WinterNightStart,
            TimeSpan.FromMinutes(60),
            AcrossMeridian: false,
            FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(TimeSpan.FromSeconds(60)),
            Gain: 0,
            Offset: 0);

    [Fact(Timeout = 60_000)]
    public async Task GivenFirstObservationNoBaselineAndOracleDisabledWhenScoutThenHealthy()
    {
        // Oracle OFF: first observation, no baseline → fall back to the original "trust and proceed"
        // (conservative Healthy). With the oracle ON (default) this path is exercised by
        // GivenFirstObservationOracleClearSky / HeavyCloud below instead.
        var ct = TestContext.Current.CancellationToken;
        var observations = new[] { Obs(3.79, 24.1, "M45") };
        var config = SessionTestHelper.DefaultConfiguration with
        {
            ScoutExposure = TimeSpan.FromSeconds(2),
            FirstScoutOracleEnabled = false,
        };
        await using var ctx = await CreateScoutSessionAsync(observations, configuration: config, cancellationToken: ct);
        ctx.Session.AdvanceObservationForTest(); // index 0; prev = -1 → no baseline

        // Slew to target so scout has a sky position
        var target = ctx.Session.ActiveObservation!.Target;
        await ctx.Mount.BeginSlewRaDecAsync(target.RA, target.Dec, ct);
        while (await ctx.Mount.IsSlewingAsync(ct))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(50), ct);
        }

        await RunScoutWithTimePumpAsync(ctx, async ct2 =>
        {
            var result = (await ctx.Session.ScoutAndProbeAsync(ctx.Session.ActiveObservation!, ct2)).ShouldNotBeNull();
            result.Classification.ShouldBe(ScoutClassification.Healthy);
            result.EstimatedClearIn.ShouldBeNull();
        }, ct);
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenFirstObservationOracleClearSkyWhenScoutThenProceeds()
    {
        // Oracle ON, first observation (no baseline), clear sky. The catalog is wired to BOTH the fake
        // render and the oracle, so detected ≈ catalog-predicted; the zenith-anchored oracle
        // (catalog-floor fallback, no gauge) waves the field through. Asserted via the outcome
        // (Proceed) -- robust whether the oracle returns Healthy directly or the nudge confirms
        // Transparency (both proceed on a clear sky).
        var ct = TestContext.Current.CancellationToken;
        var db = await SharedCatalogDB.InitAsync(ct);
        var observations = new[] { Obs(3.79, 24.1, "M45") };
        await using var ctx = await CreateScoutSessionAsync(observations, cancellationToken: ct);
        ctx.External.CelestialObjectDB = db; // oracle catalog
        ctx.Camera.CelestialObjectDB = db;   // render from the same catalog
        ctx.Camera.CloudCoverage = 0;        // clear
        ctx.Session.AdvanceObservationForTest();

        var target = ctx.Session.ActiveObservation!.Target;
        await ctx.Mount.BeginSlewRaDecAsync(target.RA, target.Dec, ct);
        while (await ctx.Mount.IsSlewingAsync(ct))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(50), ct);
        }

        await RunScoutWithTimePumpAsync(ctx, async ct2 =>
        {
            var outcome = await ctx.Session.RunObstructionScoutAsync(ctx.Session.ActiveObservation!, ct2);
            outcome.ShouldBe(ScoutOutcome.Proceed);
        }, ct);
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenFirstScoutZeroStarsAgainstDenseCatalogWhenClassifyAgainstZenithThenObstruction()
    {
        // The zenith-anchored oracle, exercised directly with controlled scout metrics against the real
        // catalog (no dependence on the fake render / cloud model). A first scout that took a real 2s
        // exposure but detected zero stars, over M45's dense field (catalog expectation well above
        // MinOracleStarCount), is flagged as a (tentative) Obstruction so ScoutAndProbeAsync runs the
        // nudge. A scout swimming in stars is Healthy. This is the discriminator the old unconditional
        // "first observation -> Healthy" lacked.
        var ct = TestContext.Current.CancellationToken;
        var db = await SharedCatalogDB.InitAsync(ct);
        var observations = new[] { Obs(3.79, 24.1, "M45") };
        await using var ctx = await CreateScoutSessionAsync(observations, cancellationToken: ct);
        ctx.External.CelestialObjectDB = db;
        InitCameraReadout(ctx);
        var observation = observations[0];
        var twoSec = TimeSpan.FromSeconds(2);

        var zeroStars = new[] { new FrameMetrics(StarCount: 0, MedianHfd: 0, MedianFwhm: 0, Exposure: twoSec, Gain: 0, FilterPosition: -1) };
        var obstruction = await ctx.Session.ClassifyFirstScoutAgainstZenithAsync(observation, zeroStars, twoSec, ct);
        obstruction.ShouldBe(ScoutClassification.Obstruction);

        var manyStars = new[] { new FrameMetrics(StarCount: 100_000, MedianHfd: 2.5f, MedianFwhm: 3.0f, Exposure: twoSec, Gain: 0, FilterPosition: -1) };
        var healthy = await ctx.Session.ClassifyFirstScoutAgainstZenithAsync(observation, manyStars, twoSec, ct);
        healthy.ShouldBe(ScoutClassification.Healthy);
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenDetectedCountAndRealCatalogWhenComputeSkyGaugeThenValidGauge_AndGateNoOpsAboveFloor()
    {
        // ComputeSkyGaugeAsync turns a detected count + the real catalog into a NightSkyGauge (bridges
        // CatalogStarCounter and the NightSkyGauge inversion against the live DB), and WaitForCloudGateAsync
        // is a fast no-op once a valid gauge reads at or above the cloud-gate floor. The hold and the
        // re-gauges that end it are driven in SessionCloudGateTests.
        var ct = TestContext.Current.CancellationToken;
        var db = await SharedCatalogDB.InitAsync(ct);
        var observations = new[] { Obs(3.79, 24.1, "M45") };
        await using var ctx = await CreateScoutSessionAsync(observations, cancellationToken: ct);
        ctx.External.CelestialObjectDB = db;
        InitCameraReadout(ctx);

        var gauge = await ctx.Session.ComputeSkyGaugeAsync(
            otaIndex: 0, detectedStars: 40, exposureSeconds: 2.0, snrThreshold: 10.0,
            raHours: 3.79, decDeg: 24.1, ct);
        gauge.Valid.ShouldBeTrue();
        gauge.CatalogPredictedAtZenith.ShouldBeGreaterThan(0);
        gauge.Efficiency.ShouldBeInRange(0.0, 1.0);
        output.WriteLine($"Computed gauge: detected={gauge.DetectedAtZenith} predicted={gauge.CatalogPredictedAtZenith} eff={gauge.Efficiency:P0} effLimit=V<={gauge.EffectiveLimitMag:F1}");

        // A valid gauge above the floor -> WaitForCloudGateAsync returns immediately (no hold, no pump).
        ctx.Session.SetZenithGaugeForTest(0, gauge with { Efficiency = 0.9 });
        await ctx.Session.WaitForCloudGateAsync(ct);
        ctx.Session.GetZenithGaugeForTest(0).Efficiency.ShouldBe(0.9);
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenHealthyScoutMatchingBaselineWhenScoutAndProbeThenHealthy()
    {
        // Clear sky on both pre- and post-scout, baseline matches observed star count.
        var ct = TestContext.Current.CancellationToken;
        var observations = new[] { Obs(3.79, 24.1, "M45 prev"), Obs(3.79, 24.1, "M45 next") };
        await using var ctx = await CreateScoutSessionAsync(observations, cancellationToken: ct);

        ctx.Camera.CloudCoverage = 0; // clear

        // Set baseline for index 0 with a believable star count for a 2s scout in this field
        ctx.Session.SetBaselineForObservationForTest(0,
        [
            new FrameMetrics(StarCount: 30, MedianHfd: 2.5f, MedianFwhm: 3.0f,
                Exposure: TimeSpan.FromSeconds(2), Gain: 0, FilterPosition: -1)
        ]);

        // Move to index 1: scout will compare against baseline at index 0
        ctx.Session.AdvanceObservationForTest();
        ctx.Session.AdvanceObservationForTest();

        var target = ctx.Session.ActiveObservation!.Target;
        await ctx.Mount.BeginSlewRaDecAsync(target.RA, target.Dec, ct);
        while (await ctx.Mount.IsSlewingAsync(ct))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(50), ct);
        }

        await RunScoutWithTimePumpAsync(ctx, async ct2 =>
        {
            var result = (await ctx.Session.ScoutAndProbeAsync(ctx.Session.ActiveObservation!, ct2)).ShouldNotBeNull();
            output.WriteLine($"Result: {result.Classification}, scout stars: {result.Metrics[0].StarCount}");
            result.Classification.ShouldBe(ScoutClassification.Healthy);
        }, ct);
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenAllScoutsLowStarsWhenScoutAndProbeThenTransparency()
    {
        // Heavy cloud cover throughout: pre-scout fails, nudge does not recover.
        // Classifier flags as Obstruction tentatively, nudge confirms Transparency.
        var ct = TestContext.Current.CancellationToken;
        var observations = new[] { Obs(3.79, 24.1, "M45 prev"), Obs(3.79, 24.1, "M45 next") };
        await using var ctx = await CreateScoutSessionAsync(observations, cancellationToken: ct);

        ctx.Camera.CloudCoverage = 0.98; // near-total cloud → almost no detectable stars

        ctx.Session.SetBaselineForObservationForTest(0,
        [
            new FrameMetrics(StarCount: 50, MedianHfd: 2.5f, MedianFwhm: 3.0f,
                Exposure: TimeSpan.FromSeconds(2), Gain: 0, FilterPosition: -1)
        ]);

        ctx.Session.AdvanceObservationForTest();
        ctx.Session.AdvanceObservationForTest();

        var target = ctx.Session.ActiveObservation!.Target;
        await ctx.Mount.BeginSlewRaDecAsync(target.RA, target.Dec, ct);
        while (await ctx.Mount.IsSlewingAsync(ct))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(50), ct);
        }

        await RunScoutWithTimePumpAsync(ctx, async ct2 =>
        {
            var result = (await ctx.Session.ScoutAndProbeAsync(ctx.Session.ActiveObservation!, ct2)).ShouldNotBeNull();
            output.WriteLine($"Result: {result.Classification}, stars: {result.Metrics[0].StarCount}");
            result.Classification.ShouldBe(ScoutClassification.Transparency);
            result.EstimatedClearIn.ShouldBeNull();
        }, ct);
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenZeroStarScoutAfterRealExposureWhenClassifyThenObstruction()
    {
        // Bug fix regression: a frame without stars keeps its exposure (FrameMetrics.FromStarList), which the
        // classifier would silently skip otherwise. With the fix, a fully-blocked target produces a metric with
        // Exposure > 0 and StarCount = 0, which the classifier flags as Obstruction (worst
        // ratio = 0). Without the fix, this would have been Healthy. The test exercises the
        // direct classifier path because driving the full ScoutAndProbeAsync to a 0-star
        // result requires a CloudCoverage that varies between scout and nudge.
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateScoutSessionAsync(SessionTestHelper.DefaultScheduledObservations, cancellationToken: ct);

        // Scout: legitimately took a 2s exposure, found 0 stars (target behind tree)
        var scout = new[]
        {
            new FrameMetrics(StarCount: 0, MedianHfd: 0, MedianFwhm: 0,
                Exposure: TimeSpan.FromSeconds(2), Gain: 0, FilterPosition: -1),
        };
        var baseline = new[]
        {
            new FrameMetrics(StarCount: 100, MedianHfd: 2.5f, MedianFwhm: 3.0f,
                Exposure: TimeSpan.FromSeconds(2), Gain: 0, FilterPosition: -1),
        };

        var (classification, ratio) = ctx.Session.ClassifyAgainstBaseline(scout, baseline);

        classification.ShouldBe(ScoutClassification.Obstruction);
        ratio.ShouldBe(0f, tolerance: 0.001f);
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenFailedScoutExposureWhenClassifyThenSkippedNotObstruction()
    {
        // Inverse of the above: when the scout exposure didn't actually run (default
        // FrameMetrics with Exposure = 0), the classifier should treat it as inconclusive
        //, NOT as 0 stars / obstruction. Otherwise a single transient driver fault would
        // skip a healthy target.
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateScoutSessionAsync(SessionTestHelper.DefaultScheduledObservations, cancellationToken: ct);

        var scout = new[] { default(FrameMetrics) }; // exposure never ran
        var baseline = new[]
        {
            new FrameMetrics(StarCount: 100, MedianHfd: 2.5f, MedianFwhm: 3.0f,
                Exposure: TimeSpan.FromSeconds(2), Gain: 0, FilterPosition: -1),
        };

        var (classification, _) = ctx.Session.ClassifyAgainstBaseline(scout, baseline);

        classification.ShouldBe(ScoutClassification.Healthy); // inconclusive → benefit of the doubt
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenFirstScoutAttemptThrowsThenSecondSucceedsWhenScoutAndProbeThenHealthy()
    {
        // Layer 2 recovery path: TakeScoutFrameAsync's 2-attempt retry loop catches a
        // transient IOException on attempt 1, retries, and the second attempt produces
        // a valid metric. Without the retry, this would have bubbled past
        // ResilientCall's NonIdempotentAction (1 attempt only) and either crashed or
        // returned default metrics.
        var ct = TestContext.Current.CancellationToken;
        var observations = new[] { Obs(3.79, 24.1, "M45 prev"), Obs(3.79, 24.1, "M45 next") };
        await using var ctx = await CreateScoutSessionAsync(observations, cancellationToken: ct);

        ctx.Camera.CloudCoverage = 0; // clear sky on the successful attempt

        ctx.Session.SetBaselineForObservationForTest(0,
        [
            new FrameMetrics(StarCount: 30, MedianHfd: 2.5f, MedianFwhm: 3.0f,
                Exposure: TimeSpan.FromSeconds(2), Gain: 0, FilterPosition: -1),
        ]);

        ctx.Session.AdvanceObservationForTest();
        ctx.Session.AdvanceObservationForTest();

        var target = ctx.Session.ActiveObservation!.Target;
        await ctx.Mount.BeginSlewRaDecAsync(target.RA, target.Dec, ct);
        while (await ctx.Mount.IsSlewingAsync(ct))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(50), ct);
        }

        // Script: first StartExposureAsync throws IOException (transient), second succeeds
        ctx.Camera.TransientStartExposureFailures = 1;

        await RunScoutWithTimePumpAsync(ctx, async ct2 =>
        {
            var result = (await ctx.Session.ScoutAndProbeAsync(ctx.Session.ActiveObservation!, ct2)).ShouldNotBeNull();
            output.WriteLine($"Result: {result.Classification}, scout stars: {result.Metrics[0].StarCount}");
            result.Classification.ShouldBe(ScoutClassification.Healthy);
            ctx.Camera.TransientStartExposureFailures.ShouldBe(0); // counter exhausted exactly once
        }, ct);
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenScoutCompletesWhenRunObstructionScoutThenScoutCompletedEventFires()
    {
        // The scout writes to the log but the GUI / hosting / WebSocket clients all consume
        // the ScoutCompleted event. Without it, the user sees a 30-90s opaque pause between
        // centering and guider start with no explanation. Assert the event fires with the
        // correct outcome + classification + payload.
        var ct = TestContext.Current.CancellationToken;
        var observations = new[] { Obs(3.79, 24.1, "M45 prev"), Obs(3.79, 24.1, "M45 next") };
        await using var ctx = await CreateScoutSessionAsync(observations, cancellationToken: ct);

        ctx.Camera.CloudCoverage = 0; // healthy field

        ctx.Session.SetBaselineForObservationForTest(0,
        [
            new FrameMetrics(StarCount: 30, MedianHfd: 2.5f, MedianFwhm: 3.0f,
                Exposure: TimeSpan.FromSeconds(2), Gain: 0, FilterPosition: -1),
        ]);
        ctx.Session.AdvanceObservationForTest();
        ctx.Session.AdvanceObservationForTest();

        var target = ctx.Session.ActiveObservation!.Target;
        await ctx.Mount.BeginSlewRaDecAsync(target.RA, target.Dec, ct);
        while (await ctx.Mount.IsSlewingAsync(ct))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(50), ct);
        }

        ScoutCompletedEventArgs? captured = null;
        ctx.Session.ScoutCompleted += (_, e) => captured = e;

        await RunScoutWithTimePumpAsync(ctx, async ct2 =>
        {
            var outcome = await ctx.Session.RunObstructionScoutAsync(ctx.Session.ActiveObservation!, ct2);
            outcome.ShouldBe(ScoutOutcome.Proceed);
        }, ct);

        captured.ShouldNotBeNull();
        captured!.Target.Name.ShouldBe(target.Name);
        captured.Classification.ShouldBe(ScoutClassification.Healthy);
        captured.Outcome.ShouldBe(ScoutOutcome.Proceed);
        captured.StarCountsPerOTA.Length.ShouldBe(1); // single OTA test setup
        captured.EstimatedClearIn.ShouldBeNull(); // healthy → no trajectory estimate
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenScoutThrowsWhenRunObstructionScoutThenProceeds()
    {
        // Defence-in-depth: if ScoutAndProbeAsync itself throws (driver fault that all
        // retries failed, ephemeris transform unavailable, anything unexpected),
        // RunObstructionScoutAsync must default to Proceed, not bubble the exception
        // up to Session.RunAsync's outer catch and end the night.
        // Simulate by disconnecting the camera before running the scout: GetCameraStateAsync
        // throws on a disconnected fake camera, ResilientCall's NonIdempotent retry budget
        // is 1, and the retry inside TakeScoutFrameAsync also exhausts its single retry.
        var ct = TestContext.Current.CancellationToken;
        var observations = new[] { Obs(3.79, 24.1, "M45 prev"), Obs(3.79, 24.1, "M45 next") };
        await using var ctx = await CreateScoutSessionAsync(observations, cancellationToken: ct);

        ctx.Session.SetBaselineForObservationForTest(0,
        [
            new FrameMetrics(StarCount: 50, MedianHfd: 2.5f, MedianFwhm: 3.0f,
                Exposure: TimeSpan.FromSeconds(2), Gain: 0, FilterPosition: -1),
        ]);
        ctx.Session.AdvanceObservationForTest();
        ctx.Session.AdvanceObservationForTest();

        // Disconnect the camera so subsequent driver calls throw
        await ctx.Camera.DisconnectAsync(ct);

        await RunScoutWithTimePumpAsync(ctx, async ct2 =>
        {
            var outcome = await ctx.Session.RunObstructionScoutAsync(ctx.Session.ActiveObservation!, ct2);
            outcome.ShouldBe(ScoutOutcome.Proceed); // session lives; imaging loop will catch real issues
        }, ct);
    }

    /// <summary>
    /// The mount is watched while a target clears a tree. It stops by itself here, as at a limit of its own: the wait slept through that, and the scout after it
    /// sent the mount on its way again.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatStopsWhileATreeIsWaitedOutEndsTheRunThere()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ctx, _, dec) = await CreateOnAHiddenTargetAsync(TimeSpan.FromSeconds(2), ct);
        await using var context = ctx;
        var tree = new Tree(ctx, dec);

        DateTimeOffset? stoppedAt = null;
        ctx.TimeProvider.ExternalTimePump = true;
        var observing = ctx.Track(Task.Run(async () => await ctx.Session.ObservationLoopAsync(ctx.Token), ctx.Token));
        await ctx.TimeProvider.PumpUntilCompletedAsync(observing, TimeSpan.FromHours(3), onIteration: async _ =>
        {
            if (await tree.IsWaitedOutAsync(ct) && stoppedAt is null)
            {
                await ctx.Mount.SetTrackingAsync(false, ct);
                stoppedAt = ctx.TimeProvider.GetUtcNow();
            }
        }, progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);
        await observing;

        var theStop = stoppedAt.ShouldNotBeNull("premise: the target was found behind the tree, and waited for");
        ctx.Camera.LastExposureStartTime.ShouldNotBeNull().ShouldBeLessThanOrEqualTo(theStop, "the wait saw it, and not the scout after it");
        ctx.Session.MountLimitVerdict.Kind.ShouldBe(MountLimitKind.DriverEnforced);
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse();
        ctx.Session.Setup.Guider.Driver.ShouldBeOfType<FakeGuider>().GuideStartAttempts.ShouldBe(0);
        ctx.Session.CurrentObservationIndex.ShouldBe(1);
    }

    /// <summary>A camera that fails as the scout looks again after the wait does not end the run, as it does not at the scout's first look.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ACameraThatFailsAfterATreeWasWaitedOutDoesNotEndTheRun()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ctx, seagull, dec) = await CreateOnAHiddenTargetAsync(TimeSpan.FromSeconds(2), ct);
        await using var context = ctx;
        var tree = new Tree(ctx, dec);

        const int Failures = 100;
        ctx.TimeProvider.ExternalTimePump = true;
        var scouting = ctx.Track(Task.Run(async () => await ctx.Session.RunObstructionScoutAsync(seagull, ctx.Token), ctx.Token));
        var isWaitedOut = false;
        await ctx.TimeProvider.PumpUntilCompletedAsync(scouting, TimeSpan.FromHours(3), onIteration: async _ =>
        {
            if (await tree.IsWaitedOutAsync(ct) && !isWaitedOut)
            {
                isWaitedOut = true;
                ctx.Camera.TransientStartExposureFailures = Failures;
            }
        }, cancellationToken: ct);

        (await scouting).ShouldBe(ScoutOutcome.Proceed);
        isWaitedOut.ShouldBeTrue("premise: the target was found behind the tree, and waited for");
        ctx.Camera.TransientStartExposureFailures.ShouldBeLessThan(Failures, "premise: the scout looked again");
    }

    /// <summary>A mount that stops while the scout looks beside the target, as at a limit, stays where it stopped: the way back is a goto like any other.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatStopsBesideTheTargetIsNotSentBack()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ctx, seagull, dec) = await CreateOnAHiddenTargetAsync(TimeSpan.FromSeconds(30), ct);
        await using var context = ctx;

        double? stoppedAt = null;
        ctx.TimeProvider.ExternalTimePump = true;
        var scouting = ctx.Track(Task.Run(async () => await ctx.Session.ScoutAndProbeAsync(seagull, ctx.Token), ctx.Token));
        await ctx.TimeProvider.PumpUntilCompletedAsync(scouting, TimeSpan.FromMinutes(20), onIteration: async _ =>
        {
            if (stoppedAt is null && await StandsBesideAsync(ctx, dec, ct))
            {
                await ctx.Mount.SetTrackingAsync(false, ct);
                stoppedAt = await ctx.Mount.GetDeclinationAsync(ct);
            }
        }, cancellationToken: ct);
        await scouting;

        var besideIt = stoppedAt.ShouldNotBeNull("premise: the scout looked beside the target");
        ctx.Session.MountLimitVerdict.Kind.ShouldBe(MountLimitKind.DriverEnforced);
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse();
        (await ctx.Mount.GetDeclinationAsync(ct)).ShouldBe(besideIt, 0.001);
    }

    /// <summary>
    /// A mount that stops while the scout exposes on the target, as at a limit, is not sent to look beside it. That takes two telescopes: the few stars of the
    /// first ask for that look, and the mount stops while the second exposes. An exposure that the stop ends shows nothing, so one telescope asks for no look.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatStopsWhileTheScoutExposesIsNotNudged()
    {
        var ct = TestContext.Current.CancellationToken;
        var seagull = Obs(7.06, -10.7, "Seagull");
        await using var ctx = await SessionTestHelper.CreateDualOTASessionAsync(output,
            SessionTestHelper.DefaultConfiguration with { ScoutExposure = TimeSpan.FromSeconds(30) }, [Obs(3.79, 24.1, "M45 prev"), seagull], WinterNightStart, ct);
        ctx.OSCCamera.CloudCoverage = 0.98;
        await StandOnTheSecondTargetAsync(ctx.Session, ctx.Mount, ct);

        double? stoppedAt = null;
        ctx.TimeProvider.ExternalTimePump = true;
        var scouting = ctx.Track(Task.Run(async () => await ctx.Session.ScoutAndProbeAsync(seagull, ctx.Token), ctx.Token));
        await ctx.TimeProvider.PumpUntilCompletedAsync(scouting, TimeSpan.FromMinutes(20), onIteration: async _ =>
        {
            if (stoppedAt is null && ctx.MonoCamera.LastExposureStartTime is not null)
            {
                await ctx.Mount.SetTrackingAsync(false, ct);
                stoppedAt = await ctx.Mount.GetDeclinationAsync(ct);
            }
        }, cancellationToken: ct);

        (await scouting).ShouldBeNull("premise: the first telescope's stars asked for the look beside the target; without that the target is found healthy");
        var whereItStopped = stoppedAt.ShouldNotBeNull("premise: the second telescope exposed");
        ctx.Session.MountLimitVerdict.Kind.ShouldBe(MountLimitKind.DriverEnforced);
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse();
        (await ctx.Mount.GetDeclinationAsync(ct)).ShouldBe(whereItStopped, 0.001);
    }

    /// <summary>
    /// The guider starts on the target, whatever goes wrong beside it: the goto back gets lost, once or each time that the scout sends it, or the camera fails up
    /// there. After a lost goto the run went on from where the mount stood, about half a field beside the target, for as long as the target was due.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(1, 0)]
    [InlineData(Session.MaxSlewAttemptsPerObservation, 0)]
    [InlineData(0, 5)]
    public async Task TheMountComesBackToTheTargetFromTheLookBesideIt(int lostGotos, int failedExposures)
    {
        var ct = TestContext.Current.CancellationToken;
        var (ctx, _, dec) = await CreateOnAHiddenTargetAsync(TimeSpan.FromSeconds(30), ct);
        await using var context = ctx;
        var guider = ctx.Session.Setup.Guider.Driver.ShouldBeOfType<FakeGuider>();
        guider.StartFault = "no star"; // passes the target over, which is the last one: the mount stays where the guider was started
        var mount = ctx.Mount.ShouldBeOfType<FakeMountDriver>();

        var isBeside = false;
        ctx.TimeProvider.ExternalTimePump = true;
        var observing = ctx.Track(Task.Run(async () => await ctx.Session.ObservationLoopAsync(ctx.Token), ctx.Token));
        await ctx.TimeProvider.PumpUntilCompletedAsync(observing, TimeSpan.FromHours(1), onIteration: async _ =>
        {
            if (!isBeside && await StandsBesideAsync(ctx, dec, ct))
            {
                isBeside = true;
                mount.LostGotos = lostGotos;
                ctx.Camera.TransientStartExposureFailures = failedExposures;
            }
        }, progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);
        await observing;

        isBeside.ShouldBeTrue("premise: the scout looked beside the target");
        mount.RefusedSlewCount.ShouldBe(lostGotos, "premise: the way back got lost");
        guider.GuideStartAttempts.ShouldBeGreaterThan(0);
        (await mount.GetDeclinationAsync(ct)).ShouldBe(dec, 0.01);
        ctx.Camera.TransientStartExposureFailures.ShouldBeLessThan(Math.Max(failedExposures, 1), "premise: the camera failed");
    }

    /// <summary>A goto up that gets lost is a look not taken and no more: the mount stands on the target still, and the run goes on there.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AGotoUpThatGetsLostLeavesTheRunOnItsTarget()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ctx, seagull, dec) = await CreateOnAHiddenTargetAsync(TimeSpan.FromSeconds(2), ct);
        await using var context = ctx;
        var mount = ctx.Mount.ShouldBeOfType<FakeMountDriver>();
        mount.LostGotos = 1;

        await RunScoutWithTimePumpAsync(ctx, async ct2 =>
            (await ctx.Session.ScoutAndProbeAsync(seagull, ct2)).ShouldNotBeNull().Classification.ShouldBe(ScoutClassification.Transparency), ct);

        mount.RefusedSlewCount.ShouldBe(1, "premise: the goto up got lost");
        (await mount.GetDeclinationAsync(ct)).ShouldBe(dec, 0.01);
    }

    /// <summary>A target that the mount never comes back to is passed over after as many tries as one whose goto fails, and not imaged from beside it.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ATargetTheMountNeverComesBackToIsPassedOver()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ctx, _, dec) = await CreateOnAHiddenTargetAsync(TimeSpan.FromSeconds(30), ct);
        await using var context = ctx;
        var mount = ctx.Mount.ShouldBeOfType<FakeMountDriver>();

        ctx.TimeProvider.ExternalTimePump = true;
        var observing = ctx.Track(Task.Run(async () => await ctx.Session.ObservationLoopAsync(ctx.Token), ctx.Token));
        var wasBeside = false;
        await ctx.TimeProvider.PumpUntilCompletedAsync(observing, TimeSpan.FromHours(1), onIteration: async _ =>
        {
            var isBeside = await StandsBesideAsync(ctx, dec, ct);
            if (isBeside && !wasBeside)
            {
                // The scout's own tries, once for each look: after the last of them the mount stands there still, and the goto that points the target again arrives.
                mount.LostGotos = Session.MaxSlewAttemptsPerObservation;
            }
            wasBeside = isBeside;
        }, progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);
        await observing;

        ctx.Session.CurrentObservationIndex.ShouldBe(2, "it was the last one");
        ctx.Session.Setup.Guider.Driver.ShouldBeOfType<FakeGuider>().GuideStartAttempts.ShouldBe(0);
        mount.RefusedSlewCount.ShouldBe(Session.MaxSlewAttemptsPerObservation * Session.MaxSlewAttemptsPerObservation);
    }

    /// <summary>A run whose mount stands on the second target, the Seagull, where the scout sees next to no stars. <c>Dec</c> is where that is for the mount.</summary>
    private async Task<(SessionTestContext Ctx, ScheduledObservation Seagull, double Dec)> CreateOnAHiddenTargetAsync(
        TimeSpan scoutExposure, CancellationToken cancellationToken)
    {
        var seagull = Obs(7.06, -10.7, "Seagull");
        var ctx = await CreateScoutSessionAsync([Obs(3.79, 24.1, "M45 prev"), seagull],
            SessionTestHelper.DefaultConfiguration with { ScoutExposure = scoutExposure }, cancellationToken);
        ctx.Camera.CloudCoverage = 0.98;
        return (ctx, seagull, await StandOnTheSecondTargetAsync(ctx.Session, ctx.Mount, cancellationToken));
    }

    /// <summary>Puts the mount on the run's second target, with fifty stars seen at the first. Returns the declination that is for the mount.</summary>
    private static async Task<double> StandOnTheSecondTargetAsync(Session session, IMountDriver mount, CancellationToken cancellationToken)
    {
        session.SetBaselineForObservationForTest(0,
        [
            .. session.Setup.Telescopes.Select(_ => new FrameMetrics(StarCount: 50, MedianHfd: 2.5f, MedianFwhm: 3.0f,
                Exposure: TimeSpan.FromSeconds(2), Gain: 0, FilterPosition: -1)),
        ]);
        session.AdvanceObservationForTest();
        session.AdvanceObservationForTest();
        var target = session.ActiveObservation.ShouldNotBeNull().Target;
        var transform = (await mount.TryGetTransformAsync(cancellationToken)).ShouldNotBeNull();
        var (ra, dec, _, _) = (await mount.TryTransformJ2000ToMountNativeAsync(transform, target.RA, target.Dec, updateTime: true, cancellationToken)).ShouldNotBeNull();
        await mount.SyncRaDecAsync(ra, dec, cancellationToken);
        await mount.SetTrackingAsync(true, cancellationToken);
        return dec;
    }

    /// <summary>How far above the target the nudge is certain to have the mount, in degrees: it goes about twice as far.</summary>
    private const double Beside = 0.03;

    private static async ValueTask<bool> StandsBesideAsync(SessionTestContext ctx, double targetDec, CancellationToken cancellationToken)
        => await ctx.Mount.GetDeclinationAsync(cancellationToken) > targetDec + Beside && !await ctx.Mount.IsSlewingAsync(cancellationToken);

    /// <summary>A tree in front of the target: the sky is clear above it alone, where the nudge looks.</summary>
    private sealed class Tree(SessionTestContext ctx, double targetDec)
    {
        private bool _wasLookedOver;

        /// <summary>Whether the scout has looked over the tree and the mount stands on the target again, which is waited for. Sets the sky for where the mount points now.</summary>
        public async ValueTask<bool> IsWaitedOutAsync(CancellationToken cancellationToken)
        {
            var isAbove = await ctx.Mount.GetDeclinationAsync(cancellationToken) > targetDec + Beside;
            ctx.Camera.CloudCoverage = isAbove ? 0 : 0.98;
            _wasLookedOver |= isAbove;
            return _wasLookedOver && !isAbove && !await ctx.Mount.IsSlewingAsync(cancellationToken);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task GivenRisingTargetWhenEstimateObstructionClearTimeThenReturnsPositive()
    {
        // Seagull from Vienna at 22:00 UTC Dec 15: alt ~23° rising. With a small nudge of
        // ~0.07° (matches default fake camera FOV), the target should reach clear-alt within
        // a few minutes.
        var ct = TestContext.Current.CancellationToken;
        var observations = new[] { Obs(7.06, -10.7, "Seagull") };
        await using var ctx = await CreateScoutSessionAsync(observations, cancellationToken: ct);
        ctx.Session.AdvanceObservationForTest();

        var clearIn = await ctx.Session.EstimateObstructionClearTimeAsync(
            ctx.Session.ActiveObservation!, ct);

        clearIn.ShouldNotBeNull();
        clearIn!.Value.ShouldBeGreaterThan(TimeSpan.Zero);
        clearIn.Value.ShouldBeLessThan(TimeSpan.FromMinutes(30));
        output.WriteLine($"Seagull rising, estimated clear in {clearIn}.");
    }

    [Fact(Timeout = 30_000)]
    public async Task GivenSettingTargetWhenEstimateObstructionClearTimeThenNull()
    {
        // M45 from Vienna at 22:00 UTC Dec 15: alt ~58°, near transit/descending. After a tiny
        // forward step the altitude should not exceed +nudge → null clear time.
        // (Use a noon-time observation 4h after to ensure it's setting.)
        var ct = TestContext.Current.CancellationToken;
        var lateNight = new DateTimeOffset(2025, 12, 16, 4, 0, 0, TimeSpan.Zero);
        var observations = new[]
        {
            new ScheduledObservation(
                new Target(3.79, 24.1, "M45 setting", null),
                lateNight,
                TimeSpan.FromMinutes(60),
                AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(TimeSpan.FromSeconds(60)),
                Gain: 0,
                Offset: 0)
        };
        var config = SessionTestHelper.DefaultConfiguration with { ScoutExposure = TimeSpan.FromSeconds(2) };
        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, config, observations, now: lateNight, focalLength: 480, cancellationToken: ct);
        ctx.Session.AdvanceObservationForTest();

        var clearIn = await ctx.Session.EstimateObstructionClearTimeAsync(
            ctx.Session.ActiveObservation!, ct);

        clearIn.ShouldBeNull();
    }

    /// <summary>
    /// <c>SaveIntermediates</c> keeps the scout frames, and they are <see cref="FrameType.Scout"/> --
    /// never <see cref="FrameType.Light"/>. A scout differs from a light only in exposure length, so
    /// nothing about the pixels would stop a scan ingesting it; the card is the whole defence, and it
    /// would form a plausible-looking short-exposure group rather than anything obviously wrong.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task GivenSaveIntermediatesWhenScoutThenFramesAreKeptAsScoutNotLight()
    {
        var ct = TestContext.Current.CancellationToken;
        var observations = new[] { Obs(3.79, 24.1, "M45") };
        var config = SessionTestHelper.DefaultConfiguration with
        {
            ScoutExposure = TimeSpan.FromSeconds(2),
            FirstScoutOracleEnabled = false,
            SaveIntermediates = true,
        };
        await using var ctx = await CreateScoutSessionAsync(observations, configuration: config, cancellationToken: ct);
        ctx.Session.AdvanceObservationForTest();

        // FakeExternal persists only the first frame by default.
        ctx.External.MaxFitsWrites = 100;

        // The fake output root is keyed by the shared helper's caller name, so this subtree can carry
        // over from a sibling test; clear it or the count is not this run's.
        var root = Path.Combine(ctx.External.ImageOutputFolder.FullName, "Intermediates");
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }

        var target = ctx.Session.ActiveObservation!.Target;
        await ctx.Mount.BeginSlewRaDecAsync(target.RA, target.Dec, ct);
        while (await ctx.Mount.IsSlewingAsync(ct))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(50), ct);
        }

        await RunScoutWithTimePumpAsync(ctx, async ct2 =>
        {
            await ctx.Session.ScoutAndProbeAsync(ctx.Session.ActiveObservation!, ct2);
        }, ct);

        Directory.Exists(root).ShouldBeTrue("the scout frame should have been kept");
        var files = Directory.GetFiles(root, "*.fits", SearchOption.AllDirectories);
        files.Length.ShouldBeGreaterThan(0);

        // Standalone frames take no group folder, so the frame-type leaf IS the parent directory.
        files.ShouldAllBe(f => Path.GetFileName(Path.GetDirectoryName(f)!) == nameof(FrameType.Scout));

        foreach (var file in files)
        {
            Image.TryReadFitsHeader(file, out var info).ShouldBeTrue($"{file} should be a readable FITS");
            info.FrameType.ShouldBe(FrameType.Scout, $"{file} must never read back as a light");
        }
    }

    /// <summary>
    /// Pumps fake time on the test thread while <paramref name="action"/> runs on the thread pool.
    /// Required because the scout uses <c>SleepAsync</c> for the exposure dwell, and
    /// <c>FakeTimeProvider</c> needs external advancement to fire those timers.
    /// </summary>
    private static async Task RunScoutWithTimePumpAsync(
        SessionTestContext ctx, Func<CancellationToken, Task> action, CancellationToken ct)
    {
        ctx.TimeProvider.ExternalTimePump = true;
        var task = ctx.Track(Task.Run(async () => await action(ctx.Token), ctx.Token));

        await ctx.TimeProvider.PumpUntilCompletedAsync(task, TimeSpan.FromMinutes(20), cancellationToken: ct);

        task.IsCompleted.ShouldBeTrue("scout action should have completed within fake time");
        await task;
    }
}

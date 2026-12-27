using Shouldly;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Devices.Guider;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// The session grades each light as it lands (<c>LiveCloudJudge</c>): a light judged cloud triggers no refocus, feeds no
/// focus history, lets no plate solve run and is saved as <c>MAYBE_CLOUD_</c>; a clear light resumes all of it; cloud that
/// lasts past <see cref="SessionConfiguration.CloudWaitTimeout"/> takes the condition-deterioration path (#1977): the run pauses until
/// test frames show the starlight of a clear light again (<see cref="Starlight"/>), or gives the target up.
/// </summary>
[Collection("Session")]
public class SessionCloudTests(ITestOutputHelper output)
{
    private const int TrueBestFocusPosition = 1000;
    private static readonly TimeSpan SubExposure = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A site where 22:00 UTC on 2025-06-15 is astronomical dark, with the helper's longitude (so M13 still transits then): at the
    /// helper's 48.2 N the Sun is at about -17 degrees, a dusk twilight light the expected sky never reads (the Sun is its own cause).
    /// </summary>
    private const double DarkSiteLatitude = 30.0;

    /// <summary>
    /// The filter the stored-sky test's camera sits behind: a one-shot-colour camera with a light-pollution filter, named, so it keys the
    /// same live as read back from a file. A camera that names none (every driver's default, <c>Filter.Unknown</c> with no text) keys as
    /// empty live but as "Unknown" from its file, so a model fitted from files is never found during a run: see "A stored expected sky is
    /// never found during a run for a rig whose camera names no filter" in <c>docs/known-limitations.md</c>.
    /// </summary>
    private static readonly Filter RigFilter = Filter.FromName("Optolong L-Pro");

    private async Task<SessionTestContext> CreateAsync(SessionConfiguration config, TimeSpan duration, System.Threading.CancellationToken ct,
        double latitude = 48.2, ImmutableArray<FilterExposure>? ladder = null, MountLimitConfiguration? mountLimits = null, TimeSpan? subExposure = null)
    {
        var observations = new[]
        {
            new ScheduledObservation(
                new Target(16.695, 36.46, "M13", null),
                new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero),
                duration,
                AcrossMeridian: false,
                FilterPlan: ladder ?? FilterPlanBuilder.BuildSingleFilterPlan(subExposure ?? SubExposure),
                Gain: 0,
                Offset: 0)
        };

        var ctx = await SessionTestHelper.CreateSessionAsync(output, config, observations, latitude: latitude,
            withFilterWheel: ladder is not null, mountLimits: mountLimits, cancellationToken: ct);
        // The helper's latitude goes on the mount's URI, which the LX200 and SkyWatcher drivers read and the default fake mount does
        // not: it starts at Vienna (48.2) and takes another site only through SetSiteLatitudeAsync, which a run's initialisation makes
        // and this harness skips. So without this the run is at 48.2 whatever was asked for, in dusk twilight, where the expected sky
        // reads nothing. Set before the slew, so the mount's own transform and the cameras' stamped site agree.
        IMountDriver siteMount = ctx.Mount;
        await siteMount.SetSiteLatitudeAsync(latitude, ct);
        (await siteMount.GetSiteLatitudeAsync(ct)).ShouldBe(latitude);
        ctx.Camera.TrueBestFocus = TrueBestFocusPosition;
        ctx.Camera.FocusPosition = TrueBestFocusPosition;
        await ctx.Focuser.BeginMoveAsync(TrueBestFocusPosition, ct);
        while (await ctx.Focuser.GetIsMovingAsync(ct))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), ct);
        }
        ctx.Session.AdvanceObservationForTest();

        var target = ctx.Session.ActiveObservation!.Target;
        IMountDriver mount = ctx.Mount;
        await mount.BeginSlewRaDecAsync(target.RA, target.Dec, ct);
        while (await mount.IsSlewingAsync(ct))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), ct);
        }
        // The fake's clear sky holds a fixed patchiness floor by default (FakeCameraDriver.SkyMottle), as a real one does.
        ctx.Camera.SkyMottle.ShouldBe(FakeCameraDriver.DefaultSkyMottle);
        ctx.External.MaxFitsWrites = 200;
        foreach (var stale in FramesOf(ctx))
        {
            File.Delete(stale);
        }
        return ctx;
    }

    /// <summary>
    /// The harness builds a session and runs its imaging loop without <c>InitialisationAsync</c>, which is where a real run gives each
    /// camera the run's site (<c>ConnectTelescopeAsync</c>), so a frame made here records no site and the expected sky, which is keyed
    /// on one, could never be read. This does what the init does, from the mount's own site.
    /// </summary>
    private static async ValueTask StampSiteAsync(SessionTestContext ctx, System.Threading.CancellationToken ct)
    {
        IMountDriver mount = ctx.Mount;
        ctx.Camera.Latitude ??= await mount.GetSiteLatitudeAsync(ct);
        ctx.Camera.Longitude ??= await mount.GetSiteLongitudeAsync(ct);
    }

    private static SessionConfiguration Config(TimeSpan? cloudWait = null) => SessionTestHelper.DefaultConfiguration with
    {
        ConditionDeteriorationThreshold = 0.6f,
        ConditionRecoveryTimeout = TimeSpan.FromMinutes(3),
        BaselineHfdFrameCount = 2,
        DitherEveryNthFrame = 0,
        CloudWaitTimeout = cloudWait,
    };

    /// <summary>Runs the imaging loop for the active observation, or for the spare that stands in for it. A second call is what the run does when it repeats one.</summary>
    private async Task<ImageLoopNextAction> RunAsync(SessionTestContext ctx, Func<int, ValueTask> onIteration, System.Threading.CancellationToken ct,
        ScheduledObservation? spare = null)
    {
        // Nothing pumps the clock until the loop runs, so the waits below turn it themselves, after an earlier run too.
        ctx.TimeProvider.ExternalTimePump = false;
        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);

        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        await guider.GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(4), ct);

        var observation = spare ?? ctx.Session.ActiveObservation.ShouldNotBeNull();
        var hourAngle = await mount.GetHourAngleAsync(ct);

        ctx.TimeProvider.ExternalTimePump = true;
        var imagingTask = ctx.Track(Task.Run(async () => await ctx.Session.ImagingLoopAsync(observation, hourAngle, cancellationToken: ctx.Token), ctx.Token));
        await ctx.TimeProvider.PumpUntilCompletedAsync(imagingTask, TimeSpan.FromHours(4),
            onIteration: onIteration,
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);
        imagingTask.IsCompleted.ShouldBeTrue("imaging loop should have completed within timeout");
        return await imagingTask;
    }

    private static string[] FramesOf(SessionTestContext ctx)
        => Directory.GetFiles(ctx.External.ImageOutputFolder.FullName, "*frame_*.fits", SearchOption.AllDirectories);

    private static int MaybeCloudAmong(string[] files)
        => files.Count(static f => Path.GetFileName(f).StartsWith("MAYBE_CLOUD_frame_", StringComparison.Ordinal));

    /// <summary>Puts <paramref name="coverage"/> of cloud over the camera once eight lights are written, and takes it away once the run has paused for it.</summary>
    private static Func<int, ValueTask> CloudUntilThePause(SessionTestContext ctx, double coverage)
    {
        var (closed, opened) = (false, false);
        return _ =>
        {
            if (!closed && ctx.Session.TotalFramesWritten >= 8)
            {
                ctx.Camera.CloudCoverage = coverage;
                closed = true;
            }
            else if (closed && !opened && ctx.Session.ConditionDeteriorationCount > 0)
            {
                ctx.Camera.CloudCoverage = 0;
                opened = true;
            }
            return ValueTask.CompletedTask;
        };
    }

    /// <summary>
    /// #1989: a run loads its clear-sky references and its expected-sky models from its external's app data, and the rig
    /// every session test builds has to keep both under the tests' own root, never in the machine's app data: read from
    /// there, a test's cloud verdict would depend on the nights somebody looked at on that machine. Asked of the helper
    /// itself, so a root given to it later is held to the same.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ASessionTestsRigKeepsItsCloudFilesUnderTheTestsRoot()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(Config(), TimeSpan.FromMinutes(5), ct);
        var root = Path.GetFullPath(TestRunTemp.Root) + Path.DirectorySeparatorChar;

        Path.GetFullPath(LightGradeReferenceStore.PathFor(ctx.External)).ShouldStartWith(root, Case.Insensitive);
        Path.GetFullPath(ExpectedSkyStore.PathFor(ctx.External)).ShouldStartWith(root, Case.Insensitive);
    }

    [Fact(Timeout = 180_000)]
    public async Task ACloudyLightAfterClearOnesIsSavedAsMaybeCloudAndKeptOutOfFocusAndTheNextClearOneResumes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(Config(), TimeSpan.FromMinutes(25), ct);

        var injected = false;
        var cleared = false;
        var historyAtInjection = 0;
        var historyAtCloud = -1;
        var framesAtClear = 0;

        await RunAsync(ctx, iteration =>
        {
            var written = ctx.Session.TotalFramesWritten;
            if (!injected && written >= 8)
            {
                historyAtInjection = ctx.Session.FrameMetricsHistoryCount(0);
                ctx.Camera.CloudCoverage = 0.5;
                injected = true;
            }
            else if (injected && !cleared && ctx.Session.CloudFrameCount >= 2)
            {
                historyAtCloud = ctx.Session.FrameMetricsHistoryCount(0);
                ctx.Camera.CloudCoverage = 0;
                framesAtClear = written;
                cleared = true;
            }
            return ValueTask.CompletedTask;
        }, ct);

        injected.ShouldBeTrue();
        cleared.ShouldBeTrue("the judge must have found cloud, with the sky cloudy from frame 8");
        ctx.Session.CloudFrameCount.ShouldBeGreaterThanOrEqualTo(2);

        // No refocus, and the cloud lights are not in the drift history: the history held at most the frames that were
        // taken before cloud plus the one that landed before the judge saw it. This loop runs no plate solve, cloud or not, so
        // the solve half (the flip's recentre, which the cloud gates) is tested where a flip happens:
        // MeridianFlipVerificationSessionTests.AFlipUnderCloudRunsNoPlateSolveAndOnceClearTheSolvesResume.
        ctx.Session.DriftRefocusCount.ShouldBe(0);
        ctx.Session.ConditionDeteriorationCount.ShouldBe(0, "cloud that clears inside CloudWaitTimeout is no deterioration");
        output.WriteLine($"history at injection {historyAtInjection}, when the second cloud light landed {historyAtCloud}");
        historyAtCloud.ShouldBeLessThanOrEqualTo(historyAtInjection + 1,
            "at most the one frame the judge could not yet call cloud may join the history; cloud lights add none");

        // Files: the cloud lights are MAYBE_CLOUD_, the rest plain, and a clear light after the cloud is plain.
        var files = FramesOf(ctx);
        var maybe = files.Where(f => Path.GetFileName(f).StartsWith("MAYBE_CLOUD_frame_", StringComparison.Ordinal)).ToArray();
        maybe.Length.ShouldBe(ctx.Session.CloudFrameCount);
        files.Length.ShouldBe(ctx.Session.TotalFramesWritten);
        var plainAfter = files.Except(maybe)
            .Count(f => string.CompareOrdinal(Path.GetFileName(f), Path.GetFileName(maybe.Max()!).Replace("MAYBE_CLOUD_", "", StringComparison.Ordinal)) > 0);
        output.WriteLine($"cloud {maybe.Length} of {files.Length}; plain files after the last cloud one: {plainAfter}; cleared at frame {framesAtClear}");
        plainAfter.ShouldBeGreaterThan(0, "the clear lights after the cloud are written plainly");

        // Both resume: the history grows again once the sky is clear.
        ctx.Session.FrameMetricsHistoryCount(0).ShouldBeGreaterThan(historyAtCloud);
    }

    [Fact(Timeout = 180_000)]
    public async Task CloudPastTheTimeoutReachesTheDeteriorationPath()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(Config(cloudWait: TimeSpan.FromMinutes(2)), TimeSpan.FromMinutes(30), ct);

        var injected = false;
        var cleared = false;

        await RunAsync(ctx, iteration =>
        {
            if (!injected && ctx.Session.TotalFramesWritten >= 8)
            {
                ctx.Camera.CloudCoverage = 0.5;
                injected = true;
            }
            else if (injected && !cleared && ctx.Session.ConditionDeteriorationCount > 0)
            {
                // Let the recovery wait succeed.
                ctx.Camera.CloudCoverage = 0;
                cleared = true;
            }
            return ValueTask.CompletedTask;
        }, ct);

        injected.ShouldBeTrue();
        ctx.Session.CloudFrameCount.ShouldBeGreaterThan(0);
        ctx.Session.ConditionDeteriorationCount.ShouldBeGreaterThan(0, "cloud past CloudWaitTimeout routes to the deterioration path");
        cleared.ShouldBeTrue();
        ctx.Session.ConditionRecoveryCount.ShouldBeGreaterThan(0);
    }

    [Fact(Timeout = 180_000)]
    public async Task WithDetectionOffCloudLightsAreWrittenPlainly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(Config() with { DetectCloudWhileImaging = false }, TimeSpan.FromMinutes(12), ct);

        var injected = false;
        await RunAsync(ctx, iteration =>
        {
            if (!injected && ctx.Session.TotalFramesWritten >= 6)
            {
                ctx.Camera.CloudCoverage = 0.5;
                injected = true;
            }
            else if (injected && ctx.Session.ConditionDeteriorationCount > 0)
            {
                ctx.Camera.CloudCoverage = 0;
            }
            return ValueTask.CompletedTask;
        }, ct);

        ctx.Session.CloudFrameCount.ShouldBe(0);
        FramesOf(ctx).Count(f => Path.GetFileName(f).StartsWith("MAYBE_CLOUD_", StringComparison.Ordinal)).ShouldBe(0);
    }

    /// <summary>
    /// An overcast that closes within one exposure leaves lights with no star at all. There was nothing to grade them by, so they were "not judged" for as
    /// long as it lasted: 41 of them were saved as good lights, and the run never paused.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task AnOvercastThatClosesAtOnceIsCloudAndTheRunGoesOnOnceItHasPassed()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(Config(cloudWait: TimeSpan.FromMinutes(2)), TimeSpan.FromMinutes(20), ct);
        var untilThePause = CloudUntilThePause(ctx, coverage: 1.0);
        var saidWhatItWaitsFor = false;

        await RunAsync(ctx, step =>
        {
            saidWhatItWaitsFor |= ctx.Session is { CurrentActivity: Session.WaitingForSky, CameraStates: [{ State: CameraState.Idle }] };
            return untilThePause(step);
        }, ct);

        var files = FramesOf(ctx);
        output.WriteLine($"{ctx.Session.CloudFrameCount} cloud lights, {MaybeCloudAmong(files)} saved as MAYBE_CLOUD_, of {files.Length}");
        saidWhatItWaitsFor.ShouldBeTrue("the status line said \"Imaging\" and the camera \"Downloading\" for the whole wait");
        ctx.Session.CurrentActivity.ShouldBeNull("and the wait is over");
        // Not a number of them: the two minutes the overcast is waited out hold fewer lights when a busy machine is late with the loop.
        var starsWhenClear = ctx.Session.ExposureLog[0].StarCount;
        ctx.Session.CloudFrameCount.ShouldBeGreaterThan(0);
        ctx.Session.CloudFrameCount.ShouldBe(ctx.Session.ExposureLog.Count(entry => entry.StarCount < starsWhenClear / 3), "each light of the overcast");
        MaybeCloudAmong(files).ShouldBe(ctx.Session.CloudFrameCount);
        files.Length.ShouldBe(ctx.Session.TotalFramesWritten);
        ctx.Session.DriftRefocusCount.ShouldBe(0, "a light without stars says nothing about the focus");
        ctx.Session.ConditionDeteriorationCount.ShouldBe(1);
        ctx.Session.ConditionRecoveryCount.ShouldBe(1);
        files.Length.ShouldBeGreaterThan(8 + ctx.Session.CloudFrameCount + 5, "the run went on under the clear sky");
    }

    /// <summary>
    /// A guider that was closed when the run paused it for cloud, or when it was to go on, ended the night as an unexpected error. The sky is waited for without
    /// it, and the loop starts it again.
    /// </summary>
    [Theory(Timeout = 180_000)]
    [InlineData(nameof(IGuider.PauseAsync))]
    [InlineData(nameof(IGuider.UnpauseAsync))]
    public async Task AGuiderThatIsGoneInACloudPauseIsStartedAgainAfterIt(string command)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(Config(cloudWait: TimeSpan.FromMinutes(2)), TimeSpan.FromMinutes(20), ct);
        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        guider.IsGoneWhenAskedTo(command, startedAgainAtOnce: true);

        await RunAsync(ctx, CloudUntilThePause(ctx, coverage: 1.0), ct);

        ctx.Session.CloudFrameCount.ShouldBeGreaterThan(0);
        ctx.Session.ConditionRecoveryCount.ShouldBe(1);
        guider.GuideStartAttempts.ShouldBe(2, "it went, and the loop started it again");
        ctx.Session.ExposureLog[^1].StarCount.ShouldBeGreaterThan(ctx.Session.ExposureLog[0].StarCount / 3, "the last light is one from after the cloud");
    }

    /// <summary>
    /// With the cloud judge off the missing stars alone say it. A light with next to none was left out before its stars were counted, so the darkest
    /// sky of all was the one that did not pause the run.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task WithDetectionOffAnOvercastPausesTheRunByItsMissingStars()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(Config() with { DetectCloudWhileImaging = false }, TimeSpan.FromMinutes(15), ct);

        await RunAsync(ctx, CloudUntilThePause(ctx, coverage: 1.0), ct);

        ctx.Session.CloudFrameCount.ShouldBe(0);
        ctx.Session.DriftRefocusCount.ShouldBe(0, "a light without stars says nothing about the focus");
        ctx.Session.ConditionDeteriorationCount.ShouldBe(1);
        ctx.Session.ConditionRecoveryCount.ShouldBe(1);
    }

    /// <summary>
    /// Fewer stars are not less light: under a rising Moon or towards dawn the faint ones drown in a brighter sky and the bright ones are as bright as
    /// before. Nothing has closed, so the run does not pause; waiting would not bring them back either.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task ABrighterSkyThatHidesAThirdOfTheStarsPausesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        // The fake's faintest star is a bright one, so the lights are short here, and the run is one that pauses early by the number of its stars.
        await using var ctx = await CreateAsync(Config() with { DetectCloudWhileImaging = false, ConditionDeteriorationThreshold = 0.8f },
            TimeSpan.FromMinutes(9), ct, subExposure: TimeSpan.FromSeconds(8));

        await RunAsync(ctx, _ =>
        {
            if (ctx.Session.ExposureLog.Length >= 6)
            {
                ctx.Camera.SkyBrightness = 50; // from 80 on it saturates a light of eight seconds, and there is no starlight left to measure
            }
            return ValueTask.CompletedTask;
        }, ct);

        int[] stars = [.. ctx.Session.ExposureLog.Select(static entry => entry.StarCount)];
        var pausesBelow = stars[0] * ctx.Session.Configuration.ConditionDeteriorationThreshold;
        output.WriteLine($"stars: {string.Join(", ", stars)}; by their number alone the run pauses below {pausesBelow:0.0}; {ctx.Session.DriftRefocusCount} refocuses");
        stars.Count(count => count > 3 && count < pausesBelow).ShouldBeGreaterThanOrEqualTo(4, "premise: the count alone is under the threshold");
        ctx.Session.ConditionDeteriorationCount.ShouldBe(0);
        var first = Array.FindIndex(stars, count => count < pausesBelow);
        (stars.Length - first).ShouldBeGreaterThan(4, "the run went on after the first light under it");
    }

    /// <summary>
    /// A guider that would not restart, a flip that did not finish and a mount put back where it was all have the loop start again for the same target. It had
    /// then forgotten every clear light it took of it, so cloud over its first light gave the target up without a look at the sky.
    /// </summary>
    [Theory(Timeout = 240_000)]
    [InlineData(0.5)]
    [InlineData(1.0)]
    public async Task CloudOverTheFirstLightOfARepeatedObservationIsWaitedOut(double coverage)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(Config(cloudWait: TimeSpan.FromMinutes(2)), TimeSpan.FromMinutes(8), ct);
        await RunAsync(ctx, static _ => ValueTask.CompletedTask, ct);
        var clear = ctx.Session.ExposureLog.Length;
        (ctx.Session.CloudFrameCount, ctx.Session.ConditionDeteriorationCount).ShouldBe((0, 0), "premise: the sky was clear until the repeat");

        ctx.Camera.CloudCoverage = coverage;
        var landedAtThePause = 0;
        await RunAsync(ctx, _ =>
        {
            if (landedAtThePause == 0 && ctx.Session.ConditionDeteriorationCount > 0)
            {
                landedAtThePause = ctx.Session.ExposureLog.Length;
                ctx.Camera.CloudCoverage = 0;
            }
            return ValueTask.CompletedTask;
        }, ct);

        var (cloud, all) = (ctx.Session.CloudFrameCount, ctx.Session.ExposureLog.Length);
        var judged = ctx.Session.Sky.ShouldNotBeNull().Judges[0].Grades.Count;
        output.WriteLine($"{clear} clear lights, {landedAtThePause - clear} until the pause, {cloud} of cloud, {all} in all; the judge goes by {judged}");
        cloud.ShouldBeGreaterThan(0);
        cloud.ShouldBe(landedAtThePause - clear, "each light until the pause is known for cloud by the clear ones before the repeat");
        ctx.Session.ConditionDeteriorationCount.ShouldBe(1);
        ctx.Session.ConditionRecoveryCount.ShouldBe(1);
        all.ShouldBeGreaterThan(clear + cloud + 4, "the run went on once the sky had cleared");
        judged.ShouldBeGreaterThan(clear + 4, "a light of the repeat stands beside those before it, though its number has been used");
    }

    /// <summary>
    /// A spare stands in under the index of the target that is not up yet, and a repeat asks for that target again. Its first light was then compared with the
    /// stars of the spare's field, and a poorer one looked as if the sky had closed.
    /// </summary>
    [Fact(Timeout = 240_000)]
    public async Task ATargetIsNotComparedWithTheFieldOfTheSpareThatStoodInForIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(Config() with { DetectCloudWhileImaging = false }, TimeSpan.FromMinutes(3), ct, subExposure: TimeSpan.FromSeconds(8));
        var target = ctx.Session.ActiveObservation.ShouldNotBeNull();
        await RunAsync(ctx, static _ => ValueTask.CompletedTask, ct, spare: target with { Target = target.Target with { Name = "a richer field" } });
        int[] rich = [.. ctx.Session.ExposureLog.Select(static entry => entry.StarCount)];

        ctx.Camera.FieldStarCount = 20;
        await RunAsync(ctx, static _ => ValueTask.CompletedTask, ct);

        int[] poor = [.. ctx.Session.ExposureLog.Skip(rich.Length).Select(static entry => entry.StarCount)];
        output.WriteLine($"the spare's field: {string.Join(", ", rich)}; the target's: {string.Join(", ", poor)}");
        rich.Length.ShouldBeGreaterThan(5);
        ((float)poor[0]).ShouldBeInRange(4, rich.Min() * ctx.Session.Configuration.ConditionDeteriorationThreshold, "premise: against the spare's field the target's looks closed");
        ctx.Session.ConditionDeteriorationCount.ShouldBe(0);
        poor.Length.ShouldBeGreaterThan(5, "the target was imaged");
    }

    /// <summary>
    /// A camera that takes half a minute to hand its picture over is asked until it does. The check used to ask once, two seconds after the exposure, so
    /// with such a camera no sky ever cleared and every pause gave the target up.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task ACameraThatReadsOutSlowlyIsWaitedForByTheRecoveryCheck()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(Config(cloudWait: TimeSpan.FromMinutes(2)), TimeSpan.FromMinutes(20), ct);
        var toldToWait = 0;
        ctx.Camera.ReadingOut = () =>
        {
            // Test frames only: how a slow camera's lights are waited for is GivenASlowReadoutThenEveryFrameIsFetchedBeforeTheNextExposure.
            if (ctx.Camera.LastExposureFrameType is not FrameType.Scout || ctx.Camera.LastExposureStartTime is not { } started)
            {
                return false;
            }
            var readingOut = ctx.TimeProvider.GetUtcNow() < started + TimeSpan.FromSeconds(40);
            toldToWait += readingOut ? 1 : 0;
            return readingOut;
        };

        await RunAsync(ctx, CloudUntilThePause(ctx, coverage: 0.8), ct);

        toldToWait.ShouldBeGreaterThan(0, "premise: the test frames were being read out when they were asked for");
        ctx.Session.ConditionDeteriorationCount.ShouldBe(1);
        ctx.Session.ConditionRecoveryCount.ShouldBe(1);
    }

    /// <summary>
    /// The mount tracks on while a run waits for the sky, and nothing else watches its limits during a run: the wait only slept, so a long one carried
    /// the mount past them. M13 has just crossed the meridian here and comes down to the limit an hour on, long after the pause however late a busy
    /// machine is with the first lights.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task AMountLimitReachedWhileWaitingForTheSkyStopsTheMountAndEndsTheRun()
    {
        var ct = TestContext.Current.CancellationToken;
        var limits = new MountLimitConfiguration(Enabled: true, MeridianWarnMinutes: 600, HorizonActionDeg: 74, HorizonWarnExtraDeg: 0);
        await using var ctx = await CreateAsync(
            // The limit is one of altitude, which takes the site a run's initialisation settles and this harness skips.
            Config(cloudWait: TimeSpan.FromMinutes(2)) with { ConditionRecoveryTimeout = TimeSpan.FromHours(3), SiteLatitude = 48.2, SiteLongitude = 16.3 },
            TimeSpan.FromHours(2), ct, mountLimits: limits);
        IMountDriver mount = ctx.Mount;
        var pausedAt = default(DateTimeOffset?);

        var ended = await RunAsync(ctx, _ =>
        {
            if (ctx.Session.TotalFramesWritten >= 4)
            {
                ctx.Camera.CloudCoverage = 1.0;
            }
            if (ctx.Session.ConditionDeteriorationCount > 0)
            {
                pausedAt ??= ctx.TimeProvider.GetUtcNow();
            }
            return ValueTask.CompletedTask;
        }, ct);

        var hourAngle = await mount.GetHourAngleAsync(ct);
        output.WriteLine($"paused {pausedAt}, ended {ctx.TimeProvider.GetUtcNow()} at hour angle {hourAngle:0.00} h: {ctx.Session.MountLimitVerdict.Describe()}");
        pausedAt.ShouldNotBeNull("premise: the run was waiting for the sky");
        ended.ShouldBe(ImageLoopNextAction.LimitReached);
        ctx.Session.MountLimitVerdict.Kind.ShouldBe(MountLimitKind.Horizon);
        (await mount.IsTrackingAsync(ct)).ShouldBeFalse("the limit stops the mount");
        (ctx.TimeProvider.GetUtcNow() - pausedAt.Value).ShouldBeGreaterThan(TimeSpan.FromMinutes(2), "premise: the limit was not there yet when the wait began");
        hourAngle.ShouldBeLessThan(2, "and where it stands, not after the three hours it would have waited");
        ctx.Session.ConditionRecoveryCount.ShouldBe(0, "the sky did not clear");
    }

    /// <summary>
    /// Two telescopes seldom land their frames together: one camera reads out for longer, and from then on they are out of step. The pause for cloud, the
    /// refocus and the dither all waited for a moment at which every telescope had just landed one, so such a rig got none of them any more.
    /// </summary>
    [Fact(Timeout = 240_000)]
    public async Task TwoTelescopesOutOfStepAreStillDitheredRefocusedAndPausedForCloud()
    {
        var ct = TestContext.Current.CancellationToken;
        var night = new DateTimeOffset(2025, 12, 15, 22, 0, 0, TimeSpan.Zero);
        var observations = new[]
        {
            new ScheduledObservation(new Target(5.6, -3.0, "M42", null), night, TimeSpan.FromMinutes(26), AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(SubExposure), Gain: 0, Offset: 0)
        };
        var config = Config(cloudWait: TimeSpan.FromMinutes(2)) with { DitherEveryNthFrame = 3, MinHeightAboveHorizon = 10 };
        await using var ctx = await SessionTestHelper.CreateDualOTASessionAsync(output, config, observations, night, ct);
        (FakeCameraDriver Camera, FakeFocuserDriver Focuser)[] telescopes = [(ctx.OSCCamera, ctx.OSCFocuser), (ctx.MonoCamera, ctx.MonoFocuser)];
        foreach (var (camera, focuser) in telescopes)
        {
            camera.TrueBestFocus = TrueBestFocusPosition;
            camera.FocusPosition = TrueBestFocusPosition;
            await focuser.BeginMoveAsync(TrueBestFocusPosition, ct);
            while (await focuser.GetIsMovingAsync(ct))
            {
                await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), ct);
            }
        }
        // The second camera hands its lights over seven seconds late, which is more than a tick of the loop.
        ctx.MonoCamera.ReadingOut = () => ctx.MonoCamera.LastExposureFrameType is FrameType.Light && ctx.MonoCamera.LastExposureStartTime is { } started
            && ctx.TimeProvider.GetUtcNow() < started + SubExposure + TimeSpan.FromSeconds(7);
        ctx.Session.AdvanceObservationForTest();
        var observation = ctx.Session.ActiveObservation.ShouldNotBeNull();
        IMountDriver mount = ctx.Mount;
        await mount.BeginSlewRaDecAsync(observation.Target.RA, observation.Target.Dec, ct);
        while (await mount.IsSlewingAsync(ct))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), ct);
        }
        await mount.EnsureTrackingAsync(cancellationToken: ct);
        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        await guider.GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(4), ct);
        var hourAngle = await mount.GetHourAngleAsync(ct);

        var dithers = 0;
        var spoilt = new List<string>();
        var (closed, opened, landedWhenOpened) = (false, false, 0);
        ctx.TimeProvider.ExternalTimePump = true;
        var loop = ctx.Track(Task.Run(async () => await ctx.Session.ImagingLoopAsync(observation, hourAngle, cancellationToken: ctx.Token), ctx.Token));
        await ctx.TimeProvider.PumpUntilCompletedAsync(loop, TimeSpan.FromHours(4),
            onIteration: async _ =>
            {
                if (guider.DitherCount > dithers)
                {
                    dithers = guider.DitherCount;
                    foreach (var (camera, _) in telescopes)
                    {
                        if (await camera.GetCameraStateAsync(ct) is CameraState.Exposing)
                        {
                            spoilt.Add($"dither {dithers}: {camera.Name} was exposing");
                        }
                    }
                }
                if (!closed && ctx.Session.TotalFramesWritten >= 16)
                {
                    (ctx.OSCCamera.CloudCoverage, ctx.MonoCamera.CloudCoverage) = (1.0, 1.0);
                    closed = true;
                }
                else if (closed && !opened && ctx.Session.ConditionDeteriorationCount > 0)
                {
                    (ctx.OSCCamera.CloudCoverage, ctx.MonoCamera.CloudCoverage) = (0, 0);
                    opened = true;
                    landedWhenOpened = ctx.Session.ExposureLog.Length;
                    // And one of them has gone out of focus, which its next lights show.
                    ctx.MonoCamera.TrueBestFocus = TrueBestFocusPosition + 60;
                }
            },
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);
        await loop;

        output.WriteLine($"{dithers} dithers, {ctx.Session.ConditionDeteriorationCount} pauses, {ctx.Session.DriftRefocusCount} refocuses, {ctx.Session.ExposureLog.Length} lights");
        dithers.ShouldBeGreaterThanOrEqualTo(4);
        spoilt.ShouldBeEmpty("a dither moves the mount, so it waits for the frames under way");
        opened.ShouldBeTrue("the cloud over both paused the run");
        ctx.Session.ConditionDeteriorationCount.ShouldBe(1, "one sky, one pause");
        ctx.Session.ConditionRecoveryCount.ShouldBe(1);
        ctx.Session.DriftRefocusCount.ShouldBeGreaterThanOrEqualTo(1);
        ctx.Session.ExposureLog.Length.ShouldBeGreaterThan(landedWhenOpened + 10, "the run went on");
    }

    /// <summary>
    /// With a dither after every light, a light that is about to land is waited for. A camera used to start one more just before the other's landed,
    /// so the dither fell due over a frame under way and the late camera sat idle for that whole sub, every time.
    /// </summary>
    /// <remarks>
    /// Held to what the other's light had left when the camera's last one closed, by the lights' own times. How soon the loop notices a landed light,
    /// and with it whether it starts another, is the machine's speed; <c>DitherDecisionTests</c> has the limit itself.
    /// </remarks>
    /// <param name="subSec">The sub of the camera that hands over at once, and of the first light of the one that reads out 7 s late.</param>
    /// <param name="lateSubsSec">The subs of the late camera's next lights, the last of them for the rest of the run.</param>
    /// <param name="another">Whether that last one is so long that another light is started beside it on any machine.</param>
    [Theory(Timeout = 240_000)]
    [InlineData(30, new[] { 30 }, false)]
    [InlineData(60, new[] { 135 }, false)]
    [InlineData(60, new[] { 600 }, true)]
    [InlineData(120, new[] { 60, 300 }, false)] // the ladder's step from 60 s to 300 s waits for the other's 120 s
    public async Task ADitherAfterEveryLightWaitsForALightThatIsAboutToLand(int subSec, int[] lateSubsSec, bool another)
    {
        var ct = TestContext.Current.CancellationToken;
        var night = new DateTimeOffset(2025, 12, 15, 22, 0, 0, TimeSpan.Zero);
        // The telescope without a filter wheel takes the plan's first sub throughout, the one with a wheel walks the plan.
        int[] subsSec = [subSec, .. lateSubsSec];
        var observations = new[]
        {
            new ScheduledObservation(new Target(5.6, -3.0, "M42", null), night, TimeSpan.FromMinutes(12), AcrossMeridian: false,
                FilterPlan: [.. subsSec.Select((sec, i) => new FilterExposure(0, TimeSpan.FromSeconds(sec), Count: i == subsSec.Length - 1 ? 1000 : 1))],
                Gain: 0, Offset: 0)
        };
        var config = Config() with { DitherEveryNthFrame = 1, MinHeightAboveHorizon = 10 };
        await using var ctx = await SessionTestHelper.CreateDualOTASessionAsync(output, config, observations, night, ct);
        ctx.MonoCamera.ReadingOut = () => ctx.MonoCamera.LastExposureFrameType is FrameType.Light && ctx.MonoCamera.LastExposureStartTime is { } started
            && ctx.MonoCamera.LastExposureIntended is { } sub && ctx.TimeProvider.GetUtcNow() < started + sub + TimeSpan.FromSeconds(7);
        ctx.Session.AdvanceObservationForTest();
        var observation = ctx.Session.ActiveObservation.ShouldNotBeNull();
        IMountDriver mount = ctx.Mount;
        await mount.BeginSlewRaDecAsync(observation.Target.RA, observation.Target.Dec, ct);
        while (await mount.IsSlewingAsync(ct))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), ct);
        }
        await mount.EnsureTrackingAsync(cancellationToken: ct);
        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        await guider.GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(4), ct);
        var hourAngle = await mount.GetHourAngleAsync(ct);

        // Each camera's lights: when one started, its sub, and the dithers made before it.
        var cameras = new[] { ctx.OSCCamera, ctx.MonoCamera };
        var lights = new[] { new List<(DateTimeOffset Start, TimeSpan Sub, int Dithers)>(), new List<(DateTimeOffset Start, TimeSpan Sub, int Dithers)>() };
        ctx.TimeProvider.ExternalTimePump = true;
        var loop = ctx.Track(Task.Run(async () => await ctx.Session.ImagingLoopAsync(observation, hourAngle, cancellationToken: ctx.Token), ctx.Token));
        await ctx.TimeProvider.PumpUntilCompletedAsync(loop, TimeSpan.FromHours(1),
            onIteration: _ =>
            {
                for (var i = 0; i < cameras.Length; i++)
                {
                    // The start is asked first and once more at the end, as the run can begin the next light between two questions.
                    if (cameras[i].LastExposureStartTime is { } start && cameras[i].LastExposureFrameType is FrameType.Light
                        && cameras[i].LastExposureIntended is { } sub && cameras[i].LastExposureStartTime == start
                        && (lights[i] is not [.., var last] || last.Start != start))
                    {
                        lights[i].Add((start, sub, guider.DitherCount));
                    }
                }
                return ValueTask.CompletedTask;
            },
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);
        await loop;

        output.WriteLine($"{lights[0].Count} lights on the camera that hands over at once, {lights[1].Count} on the late one, {guider.DitherCount} dithers");
        guider.DitherCount.ShouldBeGreaterThan(0);
        for (var i = 0; i < cameras.Length; i++)
        {
            foreach (var between in lights[i].GroupBy(static light => light.Dithers))
            {
                foreach (var (closed, next) in between.Zip(between.Skip(1)))
                {
                    // A second light between two dithers stands beside the other camera's first: had that landed too, the dither would have come.
                    var underWay = lights[1 - i].First(light => light.Dithers == between.Key);
                    (underWay.Start + underWay.Sub - (closed.Start + closed.Sub)).ShouldBeGreaterThanOrEqualTo(next.Sub / 3,
                        $"camera {i + 1} started {next.Sub.TotalSeconds:0} s beside a light that was about to land");
                }
            }
        }
        if (another)
        {
            lights[0].GroupBy(static light => light.Dithers).ShouldContain(static between => between.Count() > 1, "a camera sat idle beside a long light");
        }
    }

    /// <summary>
    /// A ladder can stand on a filter through which this target never showed a clear sky. The sky is then tested through one that did, and the wheel goes
    /// back for the next light: with nothing to compare its own filter with, the run would have given the target up at once.
    /// </summary>
    [Fact(Timeout = 240_000)]
    public async Task AFilterThatNeverSawAClearSkyIsTestedThroughOneThatDid()
    {
        var ct = TestContext.Current.CancellationToken;
        ImmutableArray<FilterExposure> ladder = [new FilterExposure(1, SubExposure, Count: 100), new FilterExposure(0, SubExposure, Count: 5)];
        var clear = await ClearRunOfTheRigAsync(TimeSpan.FromMinutes(4), ct, ladder);
        await using var ctx = await CreateAsync(Config(cloudWait: TimeSpan.FromMinutes(2)), TimeSpan.FromMinutes(12), ct, DarkSiteLatitude, ladder);
        var wheel = ctx.FilterWheel.ShouldNotBeNull();
        await StampSiteAsync(ctx, ct);
        // The sky the second filter should show is stored an e-fold darker than what it does show, so each of its lights is a veil.
        await StoreADarkerSkyAsync(ctx, clear with { Key = clear.Key with { FilterKey = wheel.Filters[1].Filter.IdentityKey } }, ct);
        var testedThrough = new HashSet<int>();

        await RunAsync(ctx, async _ =>
        {
            // The start first: of a light that begins after it was read, the kind is no test's or the start is another one below.
            if (ctx.Camera.LastExposureStartTime is { } start && ctx.Camera.LastExposureFrameType is FrameType.Scout
                && await ctx.Camera.GetCameraStateAsync(ct) is CameraState.Exposing && await wheel.GetPositionAsync(ct) is var slot
                // Asked twice, as the run can turn the wheel back and begin the next light between two questions: that one has another start.
                && await ctx.Camera.GetCameraStateAsync(ct) is CameraState.Exposing && ctx.Camera.LastExposureStartTime == start)
            {
                testedThrough.Add(slot);
            }
        }, ct);

        string[] through = [.. ctx.Session.ExposureLog.Select(static entry => entry.FilterName)];
        output.WriteLine($"lights through {string.Join(", ", through)}; tested through slot {string.Join(", ", testedThrough)}");
        ctx.Session.ConditionDeteriorationCount.ShouldBeGreaterThan(0, "premise: the second filter's lights were cloud for as long as is waited");
        testedThrough.ToArray().ShouldBe([0]);
        ctx.Session.ConditionRecoveryCount.ShouldBe(ctx.Session.ConditionDeteriorationCount);
        through[..5].ShouldAllBe(static name => name == "Luminance");
        through[5..].ShouldAllBe(static name => name == "Red", "the wheel is back for the next light");
        through.Length.ShouldBeGreaterThan(12, "the run went on");
    }

    /// <summary>
    /// #1974, the wiring a unit test of <c>LiveCloudJudge</c> cannot see: <c>Session</c> loads the rig's stored expected sky from
    /// <c>ExpectedSkyStore</c> at the start of an observation and hands it to each OTA's judge, so a light the viewer would call a veil
    /// against that sky is saved as <c>MAYBE_CLOUD_</c>. The control is the same clear fake sky with nothing stored (judged clear, by
    /// the unchanged patchiness terms), which also writes the lights the stored model is keyed from: read back from their FITS headers
    /// as <c>ExpectedSkyFitter</c> keys them, so a key the fitter writes but the live judge never matches fails here, not at the telescope.
    /// The stored model expects a sky an e-fold darker than the fake's, which is the veil, with no patchiness in it.
    /// </summary>
    [Fact(Timeout = 300_000)]
    public async Task ARunReadsTheRigsStoredExpectedSkyAndSavesAVeiledLightAsMaybeCloud()
    {
        var ct = TestContext.Current.CancellationToken;
        var clear = await ClearRunOfTheRigAsync(TimeSpan.FromMinutes(10), ct);

        await using var veiled = await CreateAsync(Config(cloudWait: TimeSpan.FromHours(2)), TimeSpan.FromMinutes(10), ct, DarkSiteLatitude);
        await StampSiteAsync(veiled, ct);
        veiled.Camera.Filter = RigFilter;
        await StoreADarkerSkyAsync(veiled, clear, ct);

        await RunAsync(veiled, _ => ValueTask.CompletedTask, ct);

        var files = FramesOf(veiled);
        var maybe = files.Where(f => Path.GetFileName(f).StartsWith("MAYBE_CLOUD_frame_", StringComparison.Ordinal)).ToArray();
        output.WriteLine($"{maybe.Length} of {files.Length} lights saved as MAYBE_CLOUD_, {veiled.Session.CloudFrameCount} judged cloud");
        veiled.Session.CloudFrameCount.ShouldBeGreaterThanOrEqualTo(files.Length / 2,
            "against the stored sky the clear fake's lights are a veil, and the judge read that sky from the store");
        maybe.Length.ShouldBe(veiled.Session.CloudFrameCount);
    }

    /// <summary>
    /// A target cloudy from its first light has no clear light to wait for, so it is given up once the cloud has lasted. The lights it did take were still
    /// waiting to be written, and the last of them never reached the disk.
    /// </summary>
    [Fact(Timeout = 240_000)]
    public async Task ATargetGivenUpInCloudHasItsLightsOnDisk()
    {
        var ct = TestContext.Current.CancellationToken;
        var clear = await ClearRunOfTheRigAsync(TimeSpan.FromMinutes(2), ct);
        await using var ctx = await CreateAsync(Config(cloudWait: TimeSpan.FromMinutes(1)), TimeSpan.FromMinutes(20), ct, DarkSiteLatitude);
        await StampSiteAsync(ctx, ct);
        ctx.Camera.Filter = RigFilter;
        await StoreADarkerSkyAsync(ctx, clear, ct);

        var ended = await RunAsync(ctx, _ => ValueTask.CompletedTask, ct);

        var files = FramesOf(ctx);
        output.WriteLine($"{ctx.Session.CloudFrameCount} cloud lights of {ctx.Session.ExposureLog.Length} landed, {files.Length} on disk");
        ended.ShouldBe(ImageLoopNextAction.AdvanceToNextObservation);
        ctx.Session.ConditionDeteriorationCount.ShouldBe(1);
        // Cloud from its first light, so every light it took is one. The minute of cloud lies between two of them at the least, and its twenty minutes hold forty.
        ctx.Session.CloudFrameCount.ShouldBe(ctx.Session.ExposureLog.Length);
        ctx.Session.ExposureLog.Length.ShouldBeInRange(2, 10, "given up once a minute of cloud was waited out, not at the end of its time");
        files.Length.ShouldBe(ctx.Session.ExposureLog.Length);
        MaybeCloudAmong(files).ShouldBe(ctx.Session.CloudFrameCount);
    }

    /// <summary>What a clear run of the rig writes: the key its lights are judged under, and the level and the gradient of its sky.</summary>
    private readonly record struct ClearRun(ExpectedSkyKey Key, float Level, float Gradient);

    /// <summary>
    /// Images a clear sky with nothing stored, and reads the first light back from its file: keyed as <c>ExpectedSkyFitter</c> keys it, from its header.
    /// </summary>
    private async Task<ClearRun> ClearRunOfTheRigAsync(TimeSpan duration, System.Threading.CancellationToken ct, ImmutableArray<FilterExposure>? ladder = null)
    {
        await using var control = await CreateAsync(Config(), duration, ct, DarkSiteLatitude, ladder);
        await StampSiteAsync(control, ct);
        control.Camera.Latitude.ShouldBe(DarkSiteLatitude, "the frames are made at the dark site, not at the helper's Vienna");
        if (ladder is null)
        {
            control.Camera.Filter = RigFilter;
        }
        await RunAsync(control, _ => ValueTask.CompletedTask, ct);

        control.Session.CloudFrameCount.ShouldBe(0, "a clear sky with nothing stored is judged clear");
        var written = FramesOf(control);
        written.ShouldNotBeEmpty();
        Array.Sort(written, StringComparer.Ordinal);
        Image.TryReadFitsHeader(written[0], out var info).ShouldBeTrue();
        var meta = info.Meta;
        var key = new ExpectedSkyKey(LightGrading.RoundSite(meta.Latitude), LightGrading.RoundSite(meta.Longitude), LightGrading.RigOf(meta),
            meta.SensorType, meta.Filter.Name is null ? string.Empty : meta.Filter.IdentityKey,
            LightGradeKey.ExposureKeyMs(meta.ExposureDuration), meta.BinX);
        Image.TryReadFitsFile(written[0], out var image, out _).ShouldBeTrue();
        image.ShouldNotBeNull();
        try
        {
            var surface = image.SkySurface(image.ReferenceStarChannel);
            output.WriteLine($"stored key: {key.Describe()}; the fake's sky level {surface.Level:0.#}, gradient {surface.GradientStrength:0.###}");
            surface.Level.ShouldBeGreaterThan(0f, "the fake's frames carry a sky the model can be set below");
            surface.GradientStrength.ShouldBeGreaterThan(0f, "the fake's frames carry a gradient the model can be set below");
            return new ClearRun(key, surface.Level, surface.GradientStrength);
        }
        finally
        {
            image.Release();
        }
    }

    /// <summary>Stores, for the key of <paramref name="clear"/>, a sky an e-fold darker than the one it showed: against it that same clear sky is a veil, with no patchiness in it.</summary>
    private static async Task StoreADarkerSkyAsync(SessionTestContext ctx, ClearRun clear, System.Threading.CancellationToken ct)
    {
        var model = new ExpectedSkyModel
        {
            Terms = ["1"],
            LevelCoefficients = [Math.Log(clear.Level) - 1.0],
            GradientCoefficients = [Math.Log(clear.Gradient) - 1.0],
            LevelScatter = 0.05,
            GradientScatter = 0.2,
            FrameCount = 100,
            OfferedCount = 100,
        };
        (await ExpectedSkyStore.SaveAsync(ctx.External, [new ExpectedSkyEntry(clear.Key, model, 2)], ct)).Length.ShouldBe(1);
    }
}

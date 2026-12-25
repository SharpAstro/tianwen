using Shouldly;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Devices.Guider;
using TianWen.Lib.Sequencing;
using TianWen.Lib.Tests;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// A run whose guider is gone for a while, or for good: PHD2 is a program of its own, which a person can close and which can hang. Whatever the run asked of it
/// then ended the night with "Unexpected error" (<c>docs/architecture/driver-resilience.md</c>, "A guider that is gone"). The cloud pause's are in
/// <see cref="SessionCloudTests"/>, whose sky it takes.
/// </summary>
[Collection("Session")]
public class SessionGuiderLossTests(ITestOutputHelper output)
{
    private const int TrueBestFocusPosition = 1000;
    private static readonly DateTimeOffset WinterNightStart = new(2025, 12, 15, 22, 0, 0, TimeSpan.Zero);

    /// <summary>High in the south-west at the start, for hours.</summary>
    private static readonly Target M45 = new(3.79, 24.1, "M45", null);

    /// <summary>Crosses the meridian nine minutes after the start, and is flipped six minutes later.</summary>
    private static readonly Target FlipTarget = new(4.89, 20.0, "FlipTarget", null);

    /// <summary>How long a device that comes back was away.</summary>
    private static readonly TimeSpan Away = TimeSpan.FromMinutes(2);

    private const string WaitingForTheGuider = "Waiting for the guider to answer\u2026";

    private const string GuiderGone = "Fake Guider 1 takes no connection. Start it.";

    private async Task<SessionTestContext> CreateAsync(CancellationToken ct, SessionConfiguration? configuration = null, Target? target = null, int minutes = 10)
    {
        ScheduledObservation[] observations =
        [
            new ScheduledObservation(target ?? M45, WinterNightStart, TimeSpan.FromMinutes(minutes), AcrossMeridian: target is not null,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(TimeSpan.FromSeconds(30)), Gain: 0, Offset: 0),
        ];
        var ctx = await SessionTestHelper.CreateSessionAsync(output, configuration, observations, now: WinterNightStart, focalLength: 480, mountPort: null, withRunClock: true, cancellationToken: ct);
        ctx.Camera.TrueBestFocus = TrueBestFocusPosition;
        ctx.Camera.FocusPosition = TrueBestFocusPosition;
        await MoveFocuserAsync(ctx, TrueBestFocusPosition, ct);
        return ctx;
    }

    private static async Task MoveFocuserAsync(SessionTestContext ctx, int position, CancellationToken ct)
    {
        await ctx.Focuser.BeginMoveAsync(position, ct);
        while (await ctx.Focuser.GetIsMovingAsync(ct))
        {
            ctx.TimeProvider.Advance(TimeSpan.FromMilliseconds(100));
        }
    }

    private static FakeGuider GuiderOf(SessionTestContext ctx) => (FakeGuider)ctx.Session.Setup.Guider.Driver;

    private static FakeMountDriver MountOf(SessionTestContext ctx) => (FakeMountDriver)ctx.Mount;

    /// <summary>What went and came back while a stage of the run was under way.</summary>
    private sealed class Log
    {
        /// <summary>The lights on disk when the guider was found gone the first time, or null while it never was.</summary>
        public int? LightsWhenGone { get; set; }

        /// <summary>Whether the graph was to mark a dither while the run waited for the guider.</summary>
        public bool MarksADitherWhileItWaits { get; set; }

        /// <summary>
        /// At each sleep in which the run said that it waits for the guider: the hour angle it had last read of the mount, and how long it was to sleep.
        /// </summary>
        public ConcurrentQueue<(double HourAngle, TimeSpan Duration)> Waits { get; } = [];
    }

    /// <summary>
    /// Runs <paramref name="stage"/> to its end, and throws what it throws, with somebody at the computer who starts a guider that is gone <see cref="Away"/>
    /// after the run began to wait for it (<paramref name="comesBack"/>), or <paramref name="guiderAway"/> after it went, where that is given, and a mount that
    /// goes silent (<paramref name="mountGoesSilent"/>) and answers again <see cref="Away"/> after the run first asked it in vain. <paramref name="onWait"/> is called as the run goes to sleep to wait for the guider.
    /// </summary>
    private static async Task<Log> RunAsync(SessionTestContext ctx, Func<CancellationToken, Task> stage, CancellationToken ct,
        bool comesBack = true, Func<ValueTask<bool>>? mountGoesSilent = null, Func<ValueTask>? onIteration = null, TimeSpan? guiderAway = null, Func<ValueTask>? onWait = null)
    {
        var guider = GuiderOf(ctx);
        var mount = MountOf(ctx);
        var clock = ctx.RunClock.ShouldNotBeNull();
        var log = new Log();
        var silenced = false;
        var (goneSince, awaitedSince, mountAwaitedSince) = (0L, 0L, 0L);

        // Timed as the guider's time away is, from the ask of the run. Asked before the silence is looked at, so no ask that late goes unanswered.
        mount.ReadAsked = _ =>
        {
            if (!comesBack || !mount.AnswersNothing)
            {
                return;
            }
            var now = ctx.TimeProvider.GetUtcNow().UtcTicks;
            Interlocked.CompareExchange(ref mountAwaitedSince, now, 0L);
            if (now >= Interlocked.Read(ref mountAwaitedSince) + Away.Ticks)
            {
                mount.AnswersNothing = false;
            }
        };

        // The time away begins with the ask that the run then waits for. Begun when the guider went, it was over before the run had asked at all: a few ms in which
        // the run is at work are minutes of this clock (on CI, 2026-12-24, #2927).
        void StartTheGuiderWhenItIsTime()
        {
            var now = ctx.TimeProvider.GetUtcNow().UtcTicks;
            Interlocked.CompareExchange(ref goneSince, now, 0L);
            var isBack = guiderAway is { } away ? now >= Interlocked.Read(ref goneSince) + away.Ticks
                : Interlocked.Read(ref awaitedSince) is > 0L and var since && now >= since + Away.Ticks;
            if (comesBack && isBack)
            {
                guider.IsGone = false;
            }
        }

        // What the run says is noted on its own thread, as it goes to sleep with it. The looks below come between two steps of the clock, and a short wait can begin
        // and end between two of them: nobody saw the run say so (on CI, 2026-12-24, #2927).
        clock.OnSleep = async duration =>
        {
            // The guide poll of a calibration sleeps on this clock too, on a thread of its own: only the run's sleeps are its waits.
            if (duration == Session.GuideStatsPollInterval || ctx.Session.CurrentActivity is not WaitingForTheGuider)
            {
                return;
            }
            log.Waits.Enqueue((ctx.Session.MountState.HourAngle, duration));
            log.MarksADitherWhileItWaits |= ctx.Session.IsDitherPending;
            if (guider is { IsGone: true, AskedInVain: { } asked })
            {
                Interlocked.CompareExchange(ref awaitedSince, asked.UtcTicks, 0L);
                StartTheGuiderWhenItIsTime();
            }
            if (onWait is not null)
            {
                await onWait();
            }
        };

        ctx.TimeProvider.ExternalTimePump = true;
        var work = ctx.Track(Task.Run(async () => await stage(ctx.Token), ctx.Token));
        await ctx.TimeProvider.PumpUntilCompletedAsync(work, TimeSpan.FromHours(24),
            onIteration: async _ =>
            {
                if (guider.IsGone)
                {
                    log.LightsWhenGone ??= ctx.Session.TotalFramesWritten;
                    StartTheGuiderWhenItIsTime();
                }

                if (!silenced && mountGoesSilent is not null && await mountGoesSilent())
                {
                    silenced = true;
                    mount.AnswersNothing = true;
                }

                if (onIteration is not null)
                {
                    await onIteration();
                }
            },
            progress: () => ctx.Session.ImagingLoopTicks,
            // Between two of its asks for a guider that is gone the clock moves only while the run sleeps, or a busy machine takes it past the five minutes after
            // which it gives a silent one up. Not held for longer: with its guider back the run waits for devices that sleep on this clock themselves. The guide
            // poll of a calibration is not the run's sleep, or the clock would run on under a run that is at work.
            clockHeld: () => comesBack && guider.IsGone && ctx.Session.CurrentActivity is WaitingForTheGuider
                && clock.AsleepButFor(Session.GuideStatsPollInterval) is 0, cancellationToken: ct);
        work.IsCompleted.ShouldBeTrue("the stage ends");
        await work;
        return log;
    }

    private static Func<CancellationToken, Task> Observing(SessionTestContext ctx)
    {
        ctx.Session.AdvanceObservationForTest();
        return async token => await ctx.Session.ObservationLoopAsync(token);
    }

    [Fact(Timeout = 120_000)]
    public async Task AGuiderThatIsGoneBeforeATargetIsWaitedFor()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(ct);
        var guider = GuiderOf(ctx);
        guider.IsGone = true;

        var log = await RunAsync(ctx, Observing(ctx), ct);

        ctx.Session.TotalFramesWritten.ShouldBeGreaterThan(0);
        guider.GuideStartAttempts.ShouldBe(1);
        log.Waits.ShouldNotBeEmpty("it says that it waits");
        log.Waits.Select(wait => wait.HourAngle).Distinct().Count().ShouldBe(log.Waits.Count, "the mount is looked at before each new wait: that is what keeps its limits");
        log.Waits.ShouldAllBe(wait => wait.Duration <= TimeSpan.FromSeconds(5), "and no wait is so long that it is looked at seldom");
    }

    /// <summary>
    /// The guider built in here looks through a camera of the rig, which nobody but the guider asks for anything. One whose cable was out for a moment between two
    /// targets stayed gone, and every target after that was skipped, as the guiding did not start.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AGuideCameraThatWasGoneForAMomentIsOpenedAgainBeforeTheGuidingStarts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(ct);
        var guideCamera = ctx.Session.Setup.GuiderSetup.Camera.ShouldNotBeNull().Driver.ShouldBeOfType<FakeCameraDriver>();
        guideCamera.Unplug();
        guideCamera.PlugIn();

        await RunAsync(ctx, Observing(ctx), ct);

        guideCamera.Openings.ShouldBe((1, 1));
        ctx.Session.TotalFramesWritten.ShouldBeGreaterThan(0);
    }

    /// <summary>
    /// The mount stops at a limit of its own while the run waits for the guider to stop before a target. The limit has acted once, so the slew that followed the
    /// wait sent the mount on its way, tracking again.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AMountThatStopsAtItsLimitWhileTheGuiderIsWaitedForIsNotSlewed()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(ct);
        var guider = GuiderOf(ctx);
        guider.IsGone = true;
        double? stoppedAt = null;

        await RunAsync(ctx, Observing(ctx), ct, onWait: async () =>
        {
            // Once the run has seen it track: a mount that it has only ever seen stopped did not stop on its own.
            if (stoppedAt is null && ctx.Session.MountState.IsTracking)
            {
                await ctx.Mount.SetTrackingAsync(false, ct);
                stoppedAt = await ctx.Mount.GetDeclinationAsync(ct);
            }
        });

        var whereItStopped = stoppedAt.ShouldNotBeNull("premise: the guider was waited for");
        ctx.Session.MountLimitVerdict.Kind.ShouldBe(MountLimitKind.DriverEnforced);
        (await ctx.Mount.GetDeclinationAsync(ct)).ShouldBe(whereItStopped, 0.001, "no slew to the target");
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse("nobody switched it on again");
        ctx.Session.TotalFramesWritten.ShouldBe(0);
        guider.GuideStartAttempts.ShouldBe(0);
        ctx.Session.ActiveObservation.ShouldNotBeNull("no target is passed over for it");
    }

    /// <summary>
    /// Each command a run gives while it observes, to a guider that was closed a moment before. The run takes lights again once somebody has started it, and
    /// passes over no target for it.
    /// </summary>
    /// <param name="command">What the guider is asked for when it goes.</param>
    /// <param name="time">The how manieth time from the start of the observing.</param>
    [Theory(Timeout = 120_000)]
    [InlineData(nameof(IGuider.StopCaptureAsync), 1)] // before the slew to the target
    [InlineData(nameof(IGuider.GuideAsync), 1)] // on the target
    [InlineData(nameof(IGuider.StopCaptureAsync), 2)] // for the refocus on it
    [InlineData(nameof(IGuider.GuideAsync), 2)] // after the refocus
    [InlineData(nameof(IGuider.DitherAsync), 1)]
    [InlineData(nameof(IGuider.IsGuidingAsync), 40)] // between two lights
    public async Task AGuiderThatIsClosedWhileTheRunObservesCostsNoTarget(string command, int time)
    {
        var ct = TestContext.Current.CancellationToken;
        var configuration = SessionTestHelper.DefaultConfiguration with { AlwaysRefocusOnNewTarget = true, DitherEveryNthFrame = 3 };
        await using var ctx = await CreateAsync(ct, configuration, minutes: 15);
        GuiderOf(ctx).IsGoneWhenAskedTo(command, time);

        var log = await RunAsync(ctx, Observing(ctx), ct);

        output.WriteLine($"{log.LightsWhenGone} lights when the guider went, {ctx.Session.TotalFramesWritten} in the end");
        log.LightsWhenGone.ShouldNotBeNull("premise: it went");
        ctx.Session.TotalFramesWritten.ShouldBeGreaterThan(log.LightsWhenGone.Value);
        (await GuiderOf(ctx).IsGuidingAsync(ct)).ShouldBeTrue("the last lights were guided");
        log.Waits.ShouldNotBeEmpty("it says that it waits");
        log.MarksADitherWhileItWaits.ShouldBeFalse("the graph marks no dither that was refused");
    }

    [Fact(Timeout = 300_000)]
    public async Task AGuiderThatIsGoneAtADriftRefocusIsWaitedForAfterIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var configuration = SessionTestHelper.DefaultConfiguration with { FocusDriftThreshold = 1.05f, BaselineHfdFrameCount = 2, DitherEveryNthFrame = 0 };
        await using var ctx = await CreateAsync(ct, configuration, minutes: 30);
        var defocused = false;

        var log = await RunAsync(ctx, Observing(ctx), ct, onIteration: async () =>
        {
            if (!defocused && ctx.Session.TotalFramesWritten >= 4)
            {
                defocused = true;
                GuiderOf(ctx).IsGoneWhenAskedTo(nameof(IGuider.StopCaptureAsync));
                await MoveFocuserAsync(ctx, TrueBestFocusPosition + 80, ct);
            }
        });

        log.LightsWhenGone.ShouldNotBeNull("premise: it went");
        ctx.Session.DriftRefocusCount.ShouldBeGreaterThan(0, "the focus is put right without it");
        ctx.Session.TotalFramesWritten.ShouldBeGreaterThan(log.LightsWhenGone.Value);
    }

    /// <summary>
    /// Only the connection is lost, as to a PHD2 on another computer: it guides on while the mount goes over the meridian. The flip is made, and the guider is told
    /// to stop before it starts: it says "guiding", which would pass for a start that is done, with the calibration and the star of the other side.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AGuiderThatIsGoneAtTheMeridianFlipStartsAnewAfterIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(ct, target: FlipTarget, minutes: 30);
        var guider = GuiderOf(ctx);
        guider.GuidesOnWhileGone = true;
        guider.IsGoneWhenAskedTo(nameof(IGuider.StopCaptureAsync), 2); // the first is before the slew to the target

        var log = await RunAsync(ctx, Observing(ctx), ct, guiderAway: TimeSpan.Zero); // the network is back at once

        log.LightsWhenGone.ShouldNotBeNull("premise: it went");
        ctx.Session.MeridianFlipCount.ShouldBe(1);
        guider.GuideStartAttempts.ShouldBe(2);
        ctx.Session.TotalFramesWritten.ShouldBeGreaterThan(log.LightsWhenGone.Value);
    }

    /// <summary>A mount that went silent while it slewed over the meridian ended the night. It is waited for, and pointed at the target from the other side.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AMountThatGoesSilentWhileItFlipsIsWaitedFor()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(ct, target: FlipTarget, minutes: 40);
        var lightsBefore = 0;

        await RunAsync(ctx, Observing(ctx), ct, mountGoesSilent: async () =>
        {
            lightsBefore = ctx.Session.TotalFramesWritten;
            return lightsBefore > 0 && await ctx.Mount.IsSlewingAsync(ct);
        });

        lightsBefore.ShouldBeGreaterThan(0, "premise: it slewed again after the first lights");
        ctx.Session.TotalFramesWritten.ShouldBeGreaterThan(lightsBefore);
        (await MountOf(ctx).GetMechanicalPointingStateAsync(ct)).ShouldBe(PointingState.Normal, "past the meridian");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(nameof(IGuider.StopCaptureAsync))]
    [InlineData(nameof(IGuider.GuideAsync))]
    public async Task AGuiderThatIsGoneWhenItIsToCalibrateIsWaitedFor(string command)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(ct);
        GuiderOf(ctx).IsGoneWhenAskedTo(command);

        var log = await RunAsync(ctx, async token => await ctx.Session.CalibrateGuiderAsync(token), ct);

        log.LightsWhenGone.ShouldNotBeNull("premise: it went");
        (await GuiderOf(ctx).IsGuidingAsync(ct)).ShouldBeTrue();
        log.Waits.ShouldNotBeEmpty("it says that it waits");
        ctx.Session.CurrentActivity.ShouldBeNull("and no longer once it is there: the phase says what the run does");
    }

    /// <summary>
    /// More than the five minutes can pass during the first ask that fails (a computer that slept in the middle of it, or a test's clock under a busy machine,
    /// #2958). The five minutes count from that failure, so the guider is waited for all the same, and given up only five minutes after it.
    /// </summary>
    /// <param name="comesBack">Whether the guider is there again after that ask, or stays away.</param>
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AGuiderIsWaitedForHoweverLongTheFirstAskTook(bool comesBack)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(ct);
        var guider = GuiderOf(ctx);
        var clock = ctx.RunClock.ShouldNotBeNull();
        guider.IsGone = true;

        // No pump: the run's sleeps move the clock themselves, and one thread uses it.
        DateTimeOffset? firstFailed = null;
        guider.OnAskedInVain = () =>
        {
            if (firstFailed is null)
            {
                ctx.TimeProvider.Advance(Session.MaxDeviceSilence + TimeSpan.FromMinutes(1));
                firstFailed = ctx.TimeProvider.GetUtcNow();
                guider.IsGone = !comesBack;
            }
        };
        var waits = 0;
        clock.OnSleep = _ =>
        {
            if (ctx.Session.CurrentActivity is WaitingForTheGuider)
            {
                waits++;
            }
            return ValueTask.CompletedTask;
        };

        var refusal = await ctx.Session.EnsureGuidingStoppedAsync(ct);

        var sinceTheFailure = ctx.TimeProvider.GetUtcNow() - firstFailed.ShouldNotBeNull("premise: it was asked in vain");
        if (comesBack)
        {
            refusal.ShouldBeNull();
            ctx.Session.CurrentActivity.ShouldBeNull();
        }
        else
        {
            refusal.ShouldBe($"The guider is gone and did not come back: {GuiderGone}");
            sinceTheFailure.ShouldBeGreaterThanOrEqualTo(Session.MaxDeviceSilence);
            sinceTheFailure.ShouldBeLessThan(Session.MaxDeviceSilence + TimeSpan.FromSeconds(10), "five minutes, and no more than one more wait");
        }
        waits.ShouldBeGreaterThan(0, "it waited before it took the guider for back, or for gone");
    }

    [Fact(Timeout = 120_000)]
    public async Task AGuiderThatDoesNotStartEndsTheRunWithWhatToCheck()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(ct);
        GuiderOf(ctx).BeginSimulatedInPlaceRecovery(TimeSpan.FromDays(1)); // refuses each start

        var failure = await Should.ThrowAsync<SessionFailedException>(async () =>
            await RunAsync(ctx, async token => await ctx.Session.CalibrateGuiderAsync(token), ct));

        failure.Message.ShouldBe("The guider did not start guiding (Fake Guider 1). Check that its camera is in focus and sees stars, then start again.");
    }

    /// <summary>It said "check that its camera sees stars" of a mount that does not follow the guider, though the guider had told what it was.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AGuiderThatSaysWhyItDoesNotStartEndsTheRunWithThat()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(ct);
        GuiderOf(ctx).StartFault = "PHD2 on localhost: RA Calibration Failed: star did not move enough";

        await RunAsync(ctx, ctx.Session.RunAsync, ct); // the whole of it, since that is what listens to the guider

        ctx.Session.Phase.ShouldBe(SessionPhase.Failed);
        ctx.Session.FailureReason.ShouldBe(
            "The guider did not start guiding. PHD2 on localhost: RA Calibration Failed: star did not move enough. Check it, then start again.");
        GuiderOf(ctx).GuideStartAttempts.ShouldBe(ctx.Session.Configuration.GuidingTries);
    }

    /// <summary>What the guider said earlier in the night is no reason why it does not start now.</summary>
    [Fact(Timeout = 120_000)]
    public async Task WhatAGuiderSaidEarlierIsNotWhyItDoesNotStart()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(ct);
        var guider = GuiderOf(ctx);
        guider.BeginSimulatedInPlaceRecovery(TimeSpan.FromDays(1)); // refuses each start, and says no more than that
        var told = false;

        await RunAsync(ctx, ctx.Session.RunAsync, ct, onIteration: () =>
        {
            if (!told && guider.HasErrorListener)
            {
                guider.Say("PHD2 on localhost: star lost");
                told = true;
            }
            return ValueTask.CompletedTask;
        });

        told.ShouldBeTrue("premise: the run listens to its guider from the start");
        ctx.Session.FailureReason.ShouldBe(
            "The guider did not start guiding (Fake Guider 1). Check that its camera is in focus and sees stars, then start again.");
    }

    /// <summary>
    /// A start that fails takes minutes, and the rig was not looked at meanwhile. The mount stops here at a limit of its own: the run ends, where it went on to the
    /// next target and switched the tracking on again.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AMountThatStopsAtItsLimitWhileTheGuiderStartsEndsTheRun()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(ct);
        var guider = GuiderOf(ctx);
        guider.StartFault = "no star";
        DateTimeOffset? stopped = null;
        var ended = DateTimeOffset.MaxValue;
        var observing = Observing(ctx);

        await RunAsync(ctx, async token =>
        {
            await observing(token);
            ended = ctx.TimeProvider.GetUtcNow();
        }, ct, onIteration: async () =>
        {
            if (stopped is null && guider.GuideStartAttempts > 0)
            {
                stopped = ctx.TimeProvider.GetUtcNow();
                await ctx.Mount.SetTrackingAsync(false, ct);
            }
        });

        (ended - stopped.ShouldNotBeNull("premise: the guider was to start")).ShouldBeLessThan(TimeSpan.FromMinutes(1));
        guider.GuideStartAttempts.ShouldBe(1);
        ctx.Session.MountLimitVerdict.Kind.ShouldBe(MountLimitKind.DriverEnforced);
        ctx.Session.ActiveObservation.ShouldNotBeNull("no target is passed over for it");
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse("nobody switched it on again");
    }

    [Fact(Timeout = 120_000)]
    public async Task AMountThatStopsAtItsLimitWhileTheGuiderCalibratesIsWhatTheRunEndsWith()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(ct);
        var guider = GuiderOf(ctx);
        guider.StartFault = "no star";

        var failure = await Should.ThrowAsync<SessionFailedException>(async () => await RunAsync(ctx,
            async token => await ctx.Session.CalibrateGuiderAsync(token), ct, onIteration: async () =>
            {
                if (guider.GuideStartAttempts > 0)
                {
                    await ctx.Mount.SetTrackingAsync(false, ct);
                }
            }));

        failure.Message.ShouldBe(ctx.Session.MountLimitVerdict.Describe());
        failure.Message.ShouldStartWith("The mount stopped tracking on its own");
        guider.GuideStartAttempts.ShouldBe(1);
    }

    /// <summary>One that is there but does not stop: the mount cannot be moved under it, and the run says so in place of "Unexpected error".</summary>
    [Fact(Timeout = 120_000)]
    public async Task AGuiderThatDoesNotStopEndsTheRunWithWords()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(ct);
        GuiderOf(ctx).RefusesToStop = true;

        var failure = await Should.ThrowAsync<SessionFailedException>(async () =>
            await RunAsync(ctx, async token => await ctx.Session.CalibrateGuiderAsync(token), ct));

        failure.Message.ShouldBe("The guider did not stop, so the mount could not be moved: Fake Guider 1 did not stop within 15 s");
    }

    /// <summary>The slews before the first target, to where the run focuses and to where the guider calibrates, ended the night at the first silence of the mount.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMountThatGoesSilentOnItsWayBeforeTheFirstTargetIsWaitedFor(bool toFocus)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(ct);
        var found = false;
        var wentSilent = false;

        await RunAsync(ctx, async token =>
        {
            if (toFocus)
            {
                found = await ctx.Session.InitialRoughFocusAsync(token);
            }
            else
            {
                await ctx.Session.CalibrateGuiderAsync(token);
                found = true;
            }
        }, ct, mountGoesSilent: async () => wentSilent = await ctx.Mount.IsSlewingAsync(ct));

        wentSilent.ShouldBeTrue("premise");
        found.ShouldBeTrue();
        ctx.Session.FailureReason.ShouldBeNull();
    }

    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMountThatStaysSilentOnItsWayBeforeTheFirstTargetIsNamed(bool toFocus)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(ct);
        string? reason = null;

        await RunAsync(ctx, async token =>
        {
            if (toFocus)
            {
                (await ctx.Session.InitialRoughFocusAsync(token)).ShouldBeFalse();
                reason = ctx.Session.FailureReason;
            }
            else
            {
                reason = (await Should.ThrowAsync<SessionFailedException>(async () => await ctx.Session.CalibrateGuiderAsync(token))).Message;
            }
        }, ct, comesBack: false, mountGoesSilent: async () => await ctx.Mount.IsSlewingAsync(ct));

        reason.ShouldBe($"{ctx.Mount.Name} does not answer any more. Check its power and its connection, then start again.");
    }

    /// <summary>The whole of a night whose guider was closed and not started again: it ends with that, and lets go of the guider's driver, which outlives it.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ANightWhoseGuiderStaysAwaySaysSo()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(ct, minutes: 60);
        var guider = GuiderOf(ctx);
        var listened = false;

        await RunAsync(ctx, ctx.Session.RunAsync, ct, comesBack: false, onIteration: () =>
        {
            listened |= guider.HasErrorListener;
            guider.IsGone |= ctx.Session.ImagingLoopTicks >= 3;
            return ValueTask.CompletedTask;
        });

        output.WriteLine($"The run ended {ctx.Session.Phase} with {ctx.Session.TotalFramesWritten} lights: {ctx.Session.FailureReason}");
        ctx.Session.Phase.ShouldBe(SessionPhase.Failed);
        ctx.Session.FailureReason.ShouldBe($"The guider is gone and did not come back: {GuiderGone}");
        listened.ShouldBeTrue("premise");
        guider.HasErrorListener.ShouldBeFalse();
    }

    /// <summary>A program is not "plugged in and powered": the run passes on what the guider itself says to do.</summary>
    /// <param name="command">What the guider is asked for when it goes, or null for one that is not there from the start.</param>
    [Theory(Timeout = 120_000)]
    [InlineData(null, $"Could not connect to the guider 'Fake Guider 1'. {GuiderGone}")]
    [InlineData(nameof(IGuider.ConnectEquipmentAsync), "The guider 'Fake Guider 1' is not ready to guide. Fake Guider 1 is not connected")]
    public async Task ARunThatDoesNotGetItsGuiderSaysWhatTheGuiderSays(string? command, string words)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(ct);
        if (command is null)
        {
            GuiderOf(ctx).IsGone = true;
        }
        else
        {
            GuiderOf(ctx).IsGoneWhenAskedTo(command);
        }

        await RunAsync(ctx, ctx.Session.RunAsync, ct, comesBack: false);

        ctx.Session.Phase.ShouldBe(SessionPhase.Failed);
        ctx.Session.FailureReason.ShouldBe(words);
    }
}

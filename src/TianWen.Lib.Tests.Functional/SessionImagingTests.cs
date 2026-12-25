using Microsoft.Extensions.Logging;
using Shouldly;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Devices.Usb;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

[Collection("Session")]
public partial class SessionImagingTests(ITestOutputHelper output)
{
    private const int TrueBestFocusPosition = 1000;

    /// <summary>
    /// Creates a session configured for imaging loop tests:
    /// synthetic star generation enabled, focuser at best focus, observation index advanced.
    /// </summary>
    private async Task<SessionTestContext> CreateImagingSessionAsync(
        SessionConfiguration? configuration = null,
        ScheduledObservation[]? observations = null,
        DateTimeOffset? now = null,
        bool withFilterWheel = false,
        ILoggerProvider? logsTo = null,
        IUsbHistory? usbHistory = null,
        CancellationToken cancellationToken = default)
    {
        var config = configuration ?? SessionTestHelper.DefaultConfiguration;
        var obs = observations ?? SessionTestHelper.DefaultScheduledObservations;

        // Use a date/time that allows astronomical observations from Vienna (48.2N, 16.3E)
        // June 15, 22:00 UTC = ~midnight local = well into astronomical night
        // NOT 'await using': this is a FACTORY and it hands ownership to the caller, whose own
        // 'await using' disposes it. Disposing here would cancel the context's token and return a
        // dead context. That was already true before teardown did anything, the no-op Dispose just
        // hid it.
        var ctx = await SessionTestHelper.CreateSessionAsync(output, config, obs, now: now, withFilterWheel: withFilterWheel, logsTo: logsTo, usbHistory: usbHistory, cancellationToken: cancellationToken);

        ctx.Camera.TrueBestFocus = TrueBestFocusPosition;
        ctx.Camera.FocusPosition = TrueBestFocusPosition; // at perfect focus

        // Move focuser to best focus
        await ctx.Focuser.BeginMoveAsync(TrueBestFocusPosition, cancellationToken);
        while (await ctx.Focuser.GetIsMovingAsync(cancellationToken))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
        }

        // Advance observation index so ActiveObservation is set
        ctx.Session.AdvanceObservationForTest();

        // Slew mount from home position to the target
        var target = ctx.Session.ActiveObservation!.Target;
        IMountDriver mount = ctx.Mount;
        await mount.BeginSlewRaDecAsync(target.RA, target.Dec, cancellationToken);
        while (await mount.IsSlewingAsync(cancellationToken))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
        }

        return ctx;
    }

    private static ScheduledObservation[] M13For(TimeSpan duration) =>
    [
        new ScheduledObservation(
            new Target(16.695, 36.46, "M13", null),
            new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero),
            duration,
            AcrossMeridian: false,
            FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(TimeSpan.FromSeconds(30)),
            Gain: 0,
            Offset: 0)
    ];

    /// <summary>Guides and images the active observation until its loop ends, with <paramref name="onStep"/> run between the steps of the clock.</summary>
    private static async Task<ImageLoopNextAction> ImageUntilTheLoopEndsAsync(SessionTestContext ctx, Action onStep, CancellationToken ct)
    {
        await ctx.Mount.EnsureTrackingAsync(cancellationToken: ct);
        await ((FakeGuider)ctx.Session.Setup.Guider.Driver).GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(4), ct);
        var observation = ctx.Session.ActiveObservation.ShouldNotBeNull();
        var hourAngle = await ctx.Mount.GetHourAngleAsync(ct);

        ctx.TimeProvider.ExternalTimePump = true;
        var imagingTask = ctx.Track(Task.Run(
            async () => await ctx.Session.ImagingLoopAsync(observation, hourAngle, cancellationToken: ctx.Token), ctx.Token));
        await ctx.TimeProvider.PumpUntilCompletedAsync(imagingTask, TimeSpan.FromHours(4),
            onIteration: _ =>
            {
                onStep();
                return ValueTask.CompletedTask;
            },
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);
        return await imagingTask;
    }

    /// <summary>
    /// The first lost reply to whether the mount tracks read as "it stopped", and the loop left the target.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task LostRepliesToWhetherTheMountTracksDoNotEndTheTarget()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateImagingSessionAsync(observations: M13For(TimeSpan.FromMinutes(10)), cancellationToken: ct);
        ctx.External.MaxFitsWrites = 100;
        var lost = ((FakeMountDriver)ctx.Mount).UnansweredReads;
        var after = 0L;

        await ImageUntilTheLoopEndsAsync(ctx, () =>
        {
            // The loop's own read and the state poll take turns, so of five both lose some.
            if (after == 0 && ctx.Session.ImagingLoopTicks >= 3)
            {
                after = ctx.Session.ImagingLoopTicks;
                lost[nameof(IMountDriver.IsTrackingAsync)] = 5;
            }
        }, ct);

        output.WriteLine($"replies lost from tick {after} on; the loop ran to tick {ctx.Session.ImagingLoopTicks}");
        after.ShouldBeGreaterThan(0, "premise");
        lost[nameof(IMountDriver.IsTrackingAsync)].ShouldBe(0, "the loop went on over every one of them");
    }

    /// <summary>
    /// A mount that is gone while its driver goes on saying it is connected, as an ASCOM or an Alpaca one does: the run waits a while for it to come back, and
    /// then ends as unrecoverable, rather than go on to the next target with a mount nobody can command.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AMountThatStaysSilentEndsTheRunAsUnrecoverableOnceItWasSilentForLong()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateImagingSessionAsync(observations: M13For(TimeSpan.FromMinutes(30)), cancellationToken: ct);
        ctx.External.MaxFitsWrites = 100;
        var mount = (FakeMountDriver)ctx.Mount;
        var silentFrom = default(DateTimeOffset?);

        var next = await ImageUntilTheLoopEndsAsync(ctx, () =>
        {
            if (silentFrom is null && ctx.Session.ImagingLoopTicks >= 3)
            {
                (mount.AnswersNothing, silentFrom) = (true, ctx.TimeProvider.GetUtcNow());
            }
        }, ct);

        var silence = ctx.TimeProvider.GetUtcNow() - silentFrom.ShouldNotBeNull();
        output.WriteLine($"{next} after {silence.TotalMinutes:F1} minutes of silence, {ctx.Session.GetFaultCount(mount)} fault(s) counted");
        next.ShouldBe(ImageLoopNextAction.DeviceUnrecoverable);
        // Nothing longer is asked: the clock runs on while a busy machine is late with the loop.
        silence.ShouldBeGreaterThanOrEqualTo(Session.MaxDeviceSilence);
    }

    /// <summary>
    /// A camera that does not say what it does, or whether its picture is ready, for a few asks: the read was thrown out of the loop, which ended the night.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ACameraThatLosesAFewRepliesLosesNoFrame()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateImagingSessionAsync(observations: M13For(TimeSpan.FromMinutes(10)), cancellationToken: ct);
        ctx.External.MaxFitsWrites = 100;
        var lostAt = new List<int>();

        await ImageUntilTheLoopEndsAsync(ctx, () =>
        {
            // While the second and the fourth frame are exposed, so their ends are where the replies are lost.
            if (ctx.Session.CameraStates is [{ FrameNumber: var frame }] && frame is 2 or 4 && !lostAt.Contains(frame))
            {
                lostAt.Add(frame);
                ctx.Camera.UnansweredReads[nameof(ICameraDriver.GetCameraStateAsync)] = 3;
                ctx.Camera.UnansweredReads[nameof(ICameraDriver.GetImageReadyAsync)] = 2;
            }
        }, ct);

        var fetched = ctx.Session.ExposureLog.Select(static entry => entry.FrameNumber).ToArray();
        output.WriteLine($"replies lost at frames {string.Join(", ", lostAt)}; fetched {string.Join(", ", fetched)}");
        lostAt.ShouldBe([2, 4], "premise");
        ctx.Camera.UnansweredReads.Values.ShouldAllBe(static left => left == 0, "every lost reply was asked for");
        fetched.ShouldBe(Enumerable.Range(1, fetched.Length), "a number left out is a frame that was exposed and thrown away");
    }

    /// <summary>
    /// A written light carries the guiding statistics for ITS OWN exposure
    /// (<see cref="GuideStatistics.OverExposure"/>), end to end through a real guided imaging loop.
    /// </summary>
    /// <remarks>
    /// The unit tests pin the arithmetic and the FITS round-trip; what they cannot catch is the wiring
    /// silently producing nothing, which is the likely failure here and an invisible one. The window is
    /// built from the exposure start the CAMERA reports and the samples are stamped by the GUIDER loop,
    /// so if those two ever read different clocks -- or the stamp moves after the frame is fetched --
    /// every window is empty, every card is absent, and the session still writes perfectly good frames.
    /// Hence asserting a positive sample count on a real loop rather than trusting the plumbing.
    /// </remarks>
    [Fact(Timeout = 120_000)]
    public async Task GivenGuidedImagingLoopWhenFrameWrittenThenItCarriesItsOwnGuideRms()
    {
        var ct = TestContext.Current.CancellationToken;
        var subExposure = TimeSpan.FromSeconds(30);
        var observations = new[]
        {
            new ScheduledObservation(
                new Target(16.695, 36.46, "M13", null),
                new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero),
                TimeSpan.FromMinutes(10),
                AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(subExposure),
                Gain: 0,
                Offset: 0)
        };

        await using var ctx = await CreateImagingSessionAsync(observations: observations, cancellationToken: ct);
        ctx.External.MaxFitsWrites = 100;

        var lightsRoot = ctx.External.ImageOutputFolder.FullName;
        foreach (var stale in Directory.GetFiles(lightsRoot, "frame_*.fits", SearchOption.AllDirectories))
        {
            File.Delete(stale);
        }

        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);

        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        await guider.GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(4), ct);

        var observation = ctx.Session.ActiveObservation.ShouldNotBeNull();
        var hourAngle = await mount.GetHourAngleAsync(ct);

        ctx.TimeProvider.ExternalTimePump = true;
        var imagingTask = ctx.Track(Task.Run(
            async () => await ctx.Session.ImagingLoopAsync(observation, hourAngle, cancellationToken: ctx.Token), ctx.Token));
        await ctx.TimeProvider.PumpUntilCompletedAsync(imagingTask, TimeSpan.FromHours(4),
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);
        imagingTask.IsCompleted.ShouldBeTrue("imaging loop should have completed within timeout");
        await imagingTask;

        var frames = Directory.GetFiles(lightsRoot, "frame_*.fits", SearchOption.AllDirectories);
        frames.Length.ShouldBeGreaterThan(0, "the loop should have written at least one light");

        var guided = 0;
        foreach (var frame in frames)
        {
            Image.TryReadFitsHeader(frame, out var info).ShouldBeTrue($"{frame} should be a readable FITS");
            if (info.Meta.Guiding is not { } g)
            {
                continue;
            }

            guided++;
            g.SampleCount.ShouldBeGreaterThan(0, "a stamped frame must be backed by real samples");
            float.IsFinite(g.RmsTotal).ShouldBeTrue();
            g.RmsTotal.ShouldBeGreaterThanOrEqualTo(0f);
            g.Peak.ShouldBeGreaterThanOrEqualTo(g.RmsTotal, "the largest excursion cannot be under the RMS");
        }

        output.WriteLine($"Frames: {frames.Length}, carrying guide stats: {guided}");
        guided.ShouldBeGreaterThan(0, "a guided loop must stamp guide statistics on at least one light");
    }

    /// <summary>
    /// The loop comes back late, after a shutter has closed and before its countdown has run out: the finished frame is fetched, and no
    /// exposure is started over it. The ticker drops the ticks a late pass missed, so the countdown said "not yet" of a camera that read
    /// idle, and a new exposure cleared the frame (#2706).
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenALoopHeldPastAShutterCloseThenTheFinishedFrameIsFetchedBeforeTheNextExposure()
    {
        var ct = TestContext.Current.CancellationToken;
        var observations = new[]
        {
            new ScheduledObservation(
                new Target(16.695, 36.46, "M13", null),
                new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero),
                TimeSpan.FromMinutes(10),
                AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(TimeSpan.FromSeconds(30)),
                Gain: 0,
                Offset: 0)
        };
        await using var ctx = await CreateImagingSessionAsync(observations: observations, cancellationToken: ct);
        ctx.External.MaxFitsWrites = 100;
        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);
        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        await guider.GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(4), ct);
        var observation = ctx.Session.ActiveObservation.ShouldNotBeNull();
        var hourAngle = await mount.GetHourAngleAsync(ct);

        ctx.TimeProvider.ExternalTimePump = true;
        var imagingTask = ctx.Track(Task.Run(
            async () => await ctx.Session.ImagingLoopAsync(observation, hourAngle, cancellationToken: ctx.Token), ctx.Token));
        var heldFrom = -1;
        await ctx.TimeProvider.PumpUntilCompletedAsync(imagingTask, TimeSpan.FromHours(4),
            onIteration: _ =>
            {
                // Every third frame the clock runs past the close at once, as it does while the loop is held up elsewhere.
                // None yet until the loop has set its cameras up, which a slow machine reaches after the first step.
                if (ctx.Session.CameraStates is [{ FrameNumber: var frame }] && frame % 3 == 2 && frame != heldFrom)
                {
                    heldFrom = frame;
                    ctx.TimeProvider.Advance(TimeSpan.FromSeconds(40));
                }
                return ValueTask.CompletedTask;
            },
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);
        await imagingTask;

        var fetched = ctx.Session.ExposureLog.Select(static entry => entry.FrameNumber).ToArray();
        output.WriteLine($"frames fetched: {string.Join(", ", fetched)}; started: {ctx.Session.CameraStates[0].FrameNumber}");
        heldFrom.ShouldBeGreaterThan(4, "premise: the loop was held past a close more than once");
        fetched.ShouldBe(Enumerable.Range(1, fetched.Length), "a number left out is a frame that was exposed and thrown away");
        (ctx.Session.CameraStates[0].FrameNumber - fetched.Length).ShouldBeLessThanOrEqualTo(1, "at most the exposure the observation ended in");
    }

    /// <summary>
    /// A camera that reads its sensor out for longer than one fetch waits, its picture in place just after the fetch is given up: it is
    /// fetched on the next tick, and no exposure starts over it (#2706).
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenASlowReadoutThenEveryFrameIsFetchedBeforeTheNextExposure()
    {
        var ct = TestContext.Current.CancellationToken;
        var observations = new[]
        {
            new ScheduledObservation(
                new Target(16.695, 36.46, "M13", null),
                new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero),
                TimeSpan.FromMinutes(10),
                AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(TimeSpan.FromSeconds(30)),
                Gain: 0,
                Offset: 0)
        };
        await using var ctx = await CreateImagingSessionAsync(observations: observations, cancellationToken: ct);
        // Each frame reads out until the session has given its first fetch up, and not a moment longer.
        ctx.Camera.ReadingOut = () => ctx.Session.CameraStates is [{ FrameNumber: var frame }] && ctx.Session.FetchesGivenUp < frame;
        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);
        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        await guider.GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(4), ct);
        var observation = ctx.Session.ActiveObservation.ShouldNotBeNull();
        var hourAngle = await mount.GetHourAngleAsync(ct);

        ctx.TimeProvider.ExternalTimePump = true;
        var imagingTask = ctx.Track(Task.Run(
            async () => await ctx.Session.ImagingLoopAsync(observation, hourAngle, cancellationToken: ctx.Token), ctx.Token));
        await ctx.TimeProvider.PumpUntilCompletedAsync(imagingTask, TimeSpan.FromHours(4),
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);
        await imagingTask;

        var fetched = ctx.Session.ExposureLog.Select(static entry => entry.FrameNumber).ToArray();
        output.WriteLine($"frames fetched: {string.Join(", ", fetched)}; started: {ctx.Session.CameraStates[0].FrameNumber}; fetches given up: {ctx.Session.FetchesGivenUp}");
        ctx.Session.FetchesGivenUp.ShouldBeGreaterThanOrEqualTo(fetched.Length, "premise: each frame's first fetch was given up");
        fetched.Length.ShouldBeGreaterThan(5);
        fetched.ShouldBe(Enumerable.Range(1, fetched.Length), "a number left out is a frame that was exposed and thrown away");
    }

    /// <summary>
    /// A camera that says its picture is ready and never gives it: the frame is given up after <see cref="Session.MaxFailedFetches"/>
    /// fetches and the next exposure starts, so the loop does not hold at frame 1 for the rest of the observation (#2706).
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenAPictureThatCannotBeFetchedThenTheFrameIsGivenUpAndTheNextExposureStarts()
    {
        var ct = TestContext.Current.CancellationToken;
        var observations = new[]
        {
            new ScheduledObservation(
                new Target(16.695, 36.46, "M13", null),
                new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero),
                TimeSpan.FromMinutes(10),
                AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(TimeSpan.FromSeconds(30)),
                Gain: 0,
                Offset: 0)
        };
        await using var ctx = await CreateImagingSessionAsync(observations: observations, cancellationToken: ct);
        ctx.Camera.WithholdsPicture = true;
        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);
        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        await guider.GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(4), ct);
        var observation = ctx.Session.ActiveObservation.ShouldNotBeNull();
        var hourAngle = await mount.GetHourAngleAsync(ct);

        ctx.TimeProvider.ExternalTimePump = true;
        var imagingTask = ctx.Track(Task.Run(
            async () => await ctx.Session.ImagingLoopAsync(observation, hourAngle, cancellationToken: ctx.Token), ctx.Token));
        await ctx.TimeProvider.PumpUntilCompletedAsync(imagingTask, TimeSpan.FromHours(4),
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);
        await imagingTask;

        var started = ctx.Session.CameraStates[0].FrameNumber;
        output.WriteLine($"frames started: {started}; fetches given up: {ctx.Session.FetchesGivenUp}");
        started.ShouldBeGreaterThan(2, "each frame is given up after a few fetches, so later exposures start");
        ctx.Session.ExposureLog.Length.ShouldBe(0, "no picture was ever given");
        ctx.Session.FetchesGivenUp.ShouldBeGreaterThanOrEqualTo((started - 1) * Session.MaxFailedFetches,
            "a frame is given up only after MaxFailedFetches fetches, never after the first failed one");
    }

    /// <summary>
    /// "Frame #7 is lost" sent a person to the camera. Beside it stands what USB did to it while it exposed that frame (#1745): what happened before the frame
    /// began did not lose it.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ALostFrameIsSaidWithWhatUsbDidSinceItBegan()
    {
        var ct = TestContext.Current.CancellationToken;
        var log = new RecordingLogger();
        var usb = new ScriptedUsbHistory(DeviceType.Camera, new UsbTrouble("Its USB hub reset 2 s earlier.", IsItsHub: true));
        await using var ctx = await CreateImagingSessionAsync(observations: M13For(TimeSpan.FromMinutes(5)), logsTo: log, usbHistory: usb, cancellationToken: ct);
        ctx.Camera.WithholdsPicture = true;
        var began = new List<DateTimeOffset>();

        await ImageUntilTheLoopEndsAsync(ctx, () =>
        {
            if (ctx.Camera.LastExposureStartTime is { } started && !began.Contains(started))
            {
                began.Add(started);
            }
        }, ct);

        output.WriteLine($"exposures from {string.Join(", ", began.Select(static at => $"{at:HH:mm:ss}"))}; asked since {string.Join(", ", usb.AskedSince.Select(static at => $"{at:HH:mm:ss}"))}");
        log.At(LogLevel.Error).ShouldContain(static line => line.EndsWith("frame #1 is lost and the next exposure starts. Its USB hub reset 2 s earlier.", StringComparison.Ordinal));
        began.Count.ShouldBeGreaterThan(2, "premise: each lost frame is followed by the next exposure");
        usb.AskedSince.ShouldNotBeEmpty();
        usb.AskedSince.ShouldBeSubsetOf(began, "since the exposure of the frame that is lost, and of no other");
    }

    /// <summary>
    /// A guider that reports an RMS but no last per-frame error has measured nothing the session can
    /// record, so a light written meanwhile carries NO guide cards: null is not zero. The loop used to
    /// stand the RMS times a random number in for the missing error (a zero before the first
    /// measurement), which <see cref="GuideStatistics.OverExposure"/> read as real guiding and stamped
    /// as <c>GUIDERMS</c> (#821).
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenGuiderWithNoLastErrorWhenFrameWrittenThenItCarriesNoGuideCards()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateImagingSessionAsync(
            observations: GuidedObservation(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5)), cancellationToken: ct);

        var (frames, corrections, _) = await RunGuidedImagingLoopAsync(ctx, reportsNoLastError: true, ct);

        frames.Length.ShouldBeGreaterThan(0, "the loop should have written at least one light");
        corrections.Count.ShouldBeGreaterThan(0, "the guider should have corrected, only without a measured error");

        ctx.Session.GuideSamples.Length.ShouldBe(0, "no measured error, so no guide sample");
        foreach (var frame in frames)
        {
            Image.TryReadFitsHeader(frame, out var info).ShouldBeTrue($"{frame} should be a readable FITS");
            info.Meta.Guiding.ShouldBeNull($"{frame} must not carry guide cards built from invented samples");
        }
    }

    /// <summary>
    /// A light's <c>GUIDEN</c> counts the guide corrections made while its shutter was open, whatever the
    /// imaging tick is. The session used to poll the guider once per tick, so every light carried about
    /// six samples (sub / tick), however many guide frames its exposure held: GUIDEN counted polls (#821).
    /// Under the external pump the fake guider corrects every 5 to 15 s of fake time, fewer than six times a
    /// sub, so a polled count is out of range on every guided light.
    /// <para>A guide frame is stamped with the middle of its exposure, so the one straddling the light's
    /// close is reported after the light was stamped: GUIDEN may be one short of the count, never over.</para>
    /// </summary>
    [Theory(Timeout = 180_000)]
    [InlineData(30, 5, true)]
    // A 6 s sub (a 1 s tick) is shorter than the pumped guide cadence, so its one correction is usually
    // reported after the light was stamped; it still pins that no light is stamped with a polled count.
    [InlineData(6, 2, false)]
    public async Task GivenAGuiderCorrectingNTimesInAnExposureWhenTheLightIsWrittenThenItsGuidenIsN(int subSeconds, int minutes, bool expectCards)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateImagingSessionAsync(
            observations: GuidedObservation(TimeSpan.FromSeconds(subSeconds), TimeSpan.FromMinutes(minutes)), cancellationToken: ct);

        // Every sample of the run, not the session's ring of the latest ones, which a long run has turned over
        // by now (#1680).
        var (frames, corrections, samples) = await RunGuidedImagingLoopAsync(ctx, reportsNoLastError: false, ct);
        frames.Length.ShouldBeGreaterThan(0, "the loop should have written at least one light");
        output.WriteLine($"Guide corrections: {corrections.Count}, recorded by the session: {samples.Length}, still in its ring: {ctx.Session.GuideSamples.Length}");

        var checkedLights = 0;
        var exactLights = 0;
        var lastRecorded = samples.Select(s => s.Timestamp).DefaultIfEmpty().Max();
        foreach (var frame in frames)
        {
            Image.TryReadFitsHeader(frame, out var info).ShouldBeTrue($"{frame} should be a readable FITS");
            // The session's own window: the exposure's start for the configured sub. The header's EXPTIME
            // is the fake camera's elapsed time, which is not the window the session reduces over.
            var start = info.Meta.ExposureStartTime;
            var end = start + TimeSpan.FromSeconds(subSeconds);
            var n = corrections.Count(c => c.FrameTime >= start && c.FrameTime <= end);
            var guiden = info.Meta.Guiding?.SampleCount ?? 0;
            var recorded = GuideStatistics.OverExposure(samples, start, TimeSpan.FromSeconds(subSeconds))?.SampleCount ?? 0;
            output.WriteLine($"{Path.GetFileName(frame)}: [{start:O}, {end:O}] corrections={n} recorded={recorded} GUIDEN={guiden}");

            // Exact: the session holds one sample per correction in the exposure, no more, no fewer -- for
            // every light the session saw a LATER correction after. The guider reports in order on one
            // thread, so that later one proves every correction in the exposure reached the session before
            // it stopped listening at the loop's end.
            if (lastRecorded > end)
            {
                recorded.ShouldBe(n, $"{frame}: the session must record each of the {n} guide corrections in its exposure once");
                exactLights++;
            }
            else
            {
                recorded.ShouldBeLessThanOrEqualTo(n, $"{frame}: the session must never record a guide correction twice");
            }
            // The header was stamped as the shutter closed, so a correction reported after that (its guide
            // frame still being read, or the guider's thread behind the pump) is missing from it, but a
            // polled count, ~sub / tick, was over on nearly every light.
            guiden.ShouldBeLessThanOrEqualTo(n,
                $"{frame}: GUIDEN must count the {n} guide corrections in its exposure, not the imaging loop's polls");
            if (guiden >= 1)
            {
                checkedLights++;
            }
        }

        if (expectCards)
        {
            checkedLights.ShouldBeGreaterThan(0, "at least one light should carry the guide corrections made while its shutter was open");
        }
        exactLights.ShouldBeGreaterThan(0, "at least one light should be checked for its exact correction count");
    }

    /// <summary>
    /// A guide sample is stamped with its guide frame's time, never with the time the session read it, and
    /// no guide frame is recorded twice (#821).
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenAGuidedImagingLoopWhenSamplesAreRecordedThenEachIsStampedWithItsGuideFramesTime()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateImagingSessionAsync(
            observations: GuidedObservation(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(3)), cancellationToken: ct);

        var (_, corrections, samples) = await RunGuidedImagingLoopAsync(ctx, reportsNoLastError: false, ct);

        samples.Length.ShouldBeGreaterThan(0, "a guided loop records guide samples");

        var frameTimes = corrections.Select(c => c.FrameTime).ToHashSet();
        foreach (var sample in samples)
        {
            frameTimes.ShouldContain(sample.Timestamp, "a sample's time is its guide frame's, not a poll's");
        }
        samples.Select(s => s.Timestamp).Distinct().Count().ShouldBe(samples.Length, "no guide frame is recorded twice");
    }

    private static ScheduledObservation[] GuidedObservation(TimeSpan subExposure, TimeSpan duration) =>
    [
        new ScheduledObservation(
            new Target(16.695, 36.46, "M13", null),
            new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero),
            duration,
            AcrossMeridian: false,
            FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(subExposure),
            Gain: 0,
            Offset: 0)
    ];

    /// <summary>
    /// Starts the fake guider, runs one imaging loop under the external time pump and returns the lights it
    /// wrote with every correction the guider reported (recorded on the guider's thread) and every guide
    /// sample the session recorded.
    /// <para>The samples are collected AS THE RUN GOES, from the ring's count of appends, as a mirror reads
    /// it: <c>Session.GuideSamples</c> holds only the latest <see cref="ISessionTelemetry.GuideSampleCapacity"/>,
    /// and how many the guider adds before the loop ends depends on how much fake time the pump gets through
    /// while the loop does real work. An idle machine ends near 260 and a loaded one past 400, which evicted
    /// the first light's samples before a test read them (#1680).</para>
    /// </summary>
    private static async Task<(string[] Frames, IReadOnlyCollection<Devices.Guider.GuideCorrectionEventArgs> Corrections, ImmutableArray<GuideErrorSample> Recorded)> RunGuidedImagingLoopAsync(
        SessionTestContext ctx, bool reportsNoLastError, CancellationToken ct)
    {
        ctx.External.MaxFitsWrites = 100;

        var lightsRoot = ctx.External.ImageOutputFolder.FullName;
        foreach (var stale in Directory.GetFiles(lightsRoot, "frame_*.fits", SearchOption.AllDirectories))
        {
            File.Delete(stale);
        }

        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);

        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        guider.ReportsNoLastError = reportsNoLastError;
        var corrections = new ConcurrentQueue<Devices.Guider.GuideCorrectionEventArgs>();
        guider.GuideCorrectionEvent += (_, e) => corrections.Enqueue(e);
        await guider.GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(4), ct);

        var observation = ctx.Session.ActiveObservation.ShouldNotBeNull();
        var hourAngle = await mount.GetHourAngleAsync(ct);

        ctx.TimeProvider.ExternalTimePump = true;
        var imagingTask = ctx.Track(Task.Run(
            async () => await ctx.Session.ImagingLoopAsync(observation, hourAngle, cancellationToken: ctx.Token), ctx.Token));
        // Read on the pump's thread after each advance, and once more when the loop has ended. An advance is
        // five seconds of fake time at most, a few guide frames, so a read never falls a whole ring behind;
        // one that did would have lost samples, and says so instead of returning a short record.
        var recorded = ImmutableArray.CreateBuilder<GuideErrorSample>();
        var taken = 0L;
        void TakeNewSamples()
        {
            var (ring, appended) = ctx.Session.GuideSampleWindow;
            var fresh = appended - taken;
            fresh.ShouldBeLessThanOrEqualTo(ring.Length, "the ring was read too seldom to see every guide sample");
            for (var i = ring.Length - (int)fresh; i < ring.Length; i++)
            {
                recorded.Add(ring[i]);
            }
            taken = appended;
        }

        await ctx.TimeProvider.PumpUntilCompletedAsync(imagingTask, TimeSpan.FromHours(4),
            onIteration: _ =>
            {
                TakeNewSamples();
                return ValueTask.CompletedTask;
            },
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);
        imagingTask.IsCompleted.ShouldBeTrue("imaging loop should have completed within timeout");
        await imagingTask;
        TakeNewSamples();

        return (Directory.GetFiles(lightsRoot, "frame_*.fits", SearchOption.AllDirectories), corrections.ToArray(), recorded.ToImmutable());
    }

    /// <summary>
    /// The frame a session publishes for previews stays readable until the next one replaces it, which is
    /// the guider's contract too. The imaging loop used to release it once its FITS write was done and
    /// leave the slot pointing at the released frame for the rest of the exposure, so everything that
    /// leased it properly (a remote preview, a client attaching mid-sub) had nothing to show for all but
    /// the second or so between the frame landing and its write (P0b item 15 of
    /// docs/plans/hardware-in-the-server.md, #752).
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenAWrittenFrameWhenTheLoopMovesOnThenThePreviewSlotStillLeasesIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var observations = new[]
        {
            new ScheduledObservation(
                new Target(16.695, 36.46, "M13", null),
                new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero),
                TimeSpan.FromMinutes(5),
                AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(TimeSpan.FromSeconds(30)),
                Gain: 0,
                Offset: 0)
        };

        await using var ctx = await CreateImagingSessionAsync(observations: observations, cancellationToken: ct);

        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);

        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        await guider.GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(4), ct);

        var observation = ctx.Session.ActiveObservation.ShouldNotBeNull();
        var hourAngle = await mount.GetHourAngleAsync(ct);

        ctx.TimeProvider.ExternalTimePump = true;
        var imagingTask = ctx.Track(Task.Run(
            async () => await ctx.Session.ImagingLoopAsync(observation, hourAngle, cancellationToken: ctx.Token), ctx.Token));
        await ctx.TimeProvider.PumpUntilCompletedAsync(imagingTask, TimeSpan.FromHours(4),
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);
        imagingTask.IsCompleted.ShouldBeTrue("imaging loop should have completed within timeout");
        await imagingTask;

        // The loop drains its write queue as it ends, so every frame has been written and the session's
        // own hold on each one released. What the slot shows must still be there to read.
        ctx.Session.TotalFramesWritten.ShouldBeGreaterThan(0, "the loop should have written at least one light");
        var shown = ctx.Session.LastCapturedImages.ShouldHaveSingleItem().ShouldNotBeNull("the slot keeps the last frame");
        shown.TryLease(out var lease).ShouldBeTrue(
            "the last frame is readable until the next one replaces it, not only until its FITS write is done");
        using (lease)
        {
            lease.Image.Width.ShouldBeGreaterThan(0);
        }
    }

    [Theory(Timeout = 120_000)]
    [InlineData(30, 0.75)]
    [InlineData(20, 0.75)]
    public async Task GivenHighAltitudeTargetWhenImagingLoopThenHighUtilization(int subSeconds, double leastUtilization)
    {
        // given: M13 (RA=16.695h, Dec=+36.46) near zenith from Vienna in June
        var ct = TestContext.Current.CancellationToken;
        var subExposure = TimeSpan.FromSeconds(subSeconds);
        var scheduledDuration = TimeSpan.FromMinutes(30);

        var observations = new[]
        {
            new ScheduledObservation(
                new Target(16.695, 36.46, "M13", null),
                new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero),
                scheduledDuration,
                AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(subExposure),
                Gain: 0,
                Offset: 0
            )
        };

        await using var ctx = await CreateImagingSessionAsync(observations: observations, cancellationToken: ct);

        // Enable tracking on mount
        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);

        // Start guiding
        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        await guider.GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(4), ct); // settle

        var observation = ctx.Session.ActiveObservation;
        observation.ShouldNotBeNull();

        // Get hour angle for pier side tracking
        var hourAngle = await ctx.Mount.GetHourAngleAsync(ct);

        // when: run imaging loop on thread pool, pump fake time cooperatively
        ctx.TimeProvider.ExternalTimePump = true;
        var imagingTask = ctx.Track(Task.Run(async () => await ctx.Session.ImagingLoopAsync(observation, hourAngle, cancellationToken: ctx.Token), ctx.Token));

        await ctx.TimeProvider.PumpUntilCompletedAsync(imagingTask, TimeSpan.FromHours(4),
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);

        imagingTask.IsCompleted.ShouldBeTrue("imaging loop should have completed within timeout");
        var result = await imagingTask;

        // then
        result.ShouldBe(ImageLoopNextAction.AdvanceToNextObservation);
        ctx.Session.TotalFramesWritten.ShouldBeGreaterThan(0, "should have written at least one frame");
        ctx.Session.TotalExposureTime.ShouldBeGreaterThan(TimeSpan.Zero);

        var utilization = ctx.Session.TotalExposureTime / scheduledDuration;
        output.WriteLine($"Frames written: {ctx.Session.TotalFramesWritten}");
        output.WriteLine($"Total exposure time: {ctx.Session.TotalExposureTime}");
        output.WriteLine($"Scheduled duration: {scheduledDuration}");
        output.WriteLine($"Utilization: {utilization:P1}");

        // A frame was fetched on the tick its countdown reached, which comes before its shutter closes (the ticker's phase is not the
        // exposure's), so the fetch was given up and tried again a tick later: 87.8 % at 20 s and 86.7 % at 30 s. The loop waits out
        // the rest of the exposure instead (#1414), or looks again next tick when the shutter is more than a tick from closing (the
        // countdown can count ticks the ticker dropped before the shutter opened: 14 and 7 give-ups without it), and no fetch is
        // given up. That is the check; utilization is not, since it moves
        // with the runner: the loop's PeriodicTimer drops a tick whose continuation was late (ImagingLoopTicks), so the frames written
        // follow the runner's load (#1414). At 20 s an idle box writes 82 or 83 (79 before the fix) and busy CI runners 74 to 76
        // (82.2 to 84.4 %); at 30 s every core busy here wrote 56 or 57 (52 before the fix) and CI runners 53 (88.3 %, 2026-10-14);
        // all with no fetch given up. No bound on utilization tells the fix from what came before it under that load, so BOTH rows
        // hold only a floor against a loop that stalls (the owner set 20 s so on 2026-10-12, 30 s followed): 0.75, which is 68 frames
        // at 20 s and 45 at 30 s.
        ctx.Session.FetchesGivenUp.ShouldBe(0, "a frame is fetched once its shutter has closed, never given up and asked for a tick later");
        utilization.ShouldBeGreaterThanOrEqualTo(leastUtilization, $"imaging utilization should be at least {leastUtilization:P0}");
    }

    [Fact(Timeout = 120_000)]
    public async Task GivenHighMinAltitudeWhenTargetDropsBelowThenImagingStopsEarly()
    {
        // given: M13 max altitude from Vienna ~78°, set min to 70° so it drops below quickly
        var ct = TestContext.Current.CancellationToken;
        var subExposure = TimeSpan.FromSeconds(30);
        var scheduledDuration = TimeSpan.FromHours(4);

        var config = SessionTestHelper.DefaultConfiguration with
        {
            MinHeightAboveHorizon = 70
        };

        var observations = new[]
        {
            new ScheduledObservation(
                new Target(16.695, 36.46, "M13", null),
                new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero),
                scheduledDuration,
                AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(subExposure),
                Gain: 0,
                Offset: 0
            )
        };

        await using var ctx = await CreateImagingSessionAsync(configuration: config, observations: observations, cancellationToken: ct);

        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);

        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        await guider.GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(4), ct);

        var observation = ctx.Session.ActiveObservation;
        observation.ShouldNotBeNull();

        var hourAngle = await ctx.Mount.GetHourAngleAsync(ct);

        // when: run imaging loop on thread pool, pump fake time cooperatively
        ctx.TimeProvider.ExternalTimePump = true;
        var imagingTask = ctx.Track(Task.Run(async () => await ctx.Session.ImagingLoopAsync(observation, hourAngle, cancellationToken: ctx.Token), ctx.Token));

        await ctx.TimeProvider.PumpUntilCompletedAsync(imagingTask, TimeSpan.FromHours(4),
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);

        imagingTask.IsCompleted.ShouldBeTrue("imaging loop should have completed within timeout");
        var result = await imagingTask;

        // then: should have stopped early due to altitude check
        result.ShouldBe(ImageLoopNextAction.AdvanceToNextObservation);

        output.WriteLine($"Frames written: {ctx.Session.TotalFramesWritten}");
        output.WriteLine($"Total exposure time: {ctx.Session.TotalExposureTime}");
        output.WriteLine($"Scheduled duration: {scheduledDuration}");

        // With 70° min altitude, imaging should stop well before the full 4 hours
        ctx.Session.TotalExposureTime.ShouldBeLessThan(scheduledDuration * 0.5,
            "imaging should stop early when target drops below minimum altitude");
    }

    [Fact(Timeout = 120_000)]
    public async Task GivenObservationLoopWhenSingleTargetThenFramesWrittenAndAdvanced()
    {
        // given
        var ct = TestContext.Current.CancellationToken;
        var subExposure = TimeSpan.FromSeconds(30);
        var scheduledDuration = TimeSpan.FromMinutes(15);

        var observations = new[]
        {
            new ScheduledObservation(
                new Target(16.695, 36.46, "M13", null),
                new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero),
                scheduledDuration,
                AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(subExposure),
                Gain: 0,
                Offset: 0
            )
        };

        await using var ctx = await CreateImagingSessionAsync(observations: observations, cancellationToken: ct);

        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);

        // when: run observation loop on thread pool, pump fake time cooperatively
        ctx.TimeProvider.ExternalTimePump = true;
        var loopTask = ctx.Track(Task.Run(async () => await ctx.Session.ObservationLoopAsync(ctx.Token), ctx.Token));

        await ctx.TimeProvider.PumpUntilCompletedAsync(loopTask, TimeSpan.FromHours(4),
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);

        loopTask.IsCompleted.ShouldBeTrue("observation loop should have completed within timeout");
        await loopTask;

        // then
        ctx.Session.TotalFramesWritten.ShouldBeGreaterThan(0, "should have written frames");
        ctx.Session.TotalExposureTime.ShouldBeGreaterThan(TimeSpan.Zero);

        // Observation should have advanced past the single target
        ctx.Session.CurrentObservationIndex.ShouldBeGreaterThanOrEqualTo(1,
            "observation index should have advanced after completing target");

        output.WriteLine($"Frames written: {ctx.Session.TotalFramesWritten}");
        output.WriteLine($"Total exposure time: {ctx.Session.TotalExposureTime}");
        output.WriteLine($"Final observation index: {ctx.Session.CurrentObservationIndex}");
    }

    [Fact(Timeout = 120_000)]
    public async Task GivenFocusDriftWhenHFDExceedsThresholdThenAutoRefocusTriggered()
    {
        // given: start at best focus, then defocus mid-session to trigger drift detection
        var ct = TestContext.Current.CancellationToken;
        var subExposure = TimeSpan.FromSeconds(30);
        var scheduledDuration = TimeSpan.FromMinutes(10);

        // Use a low drift threshold to make it easier to trigger
        var config = SessionTestHelper.DefaultConfiguration with
        {
            FocusDriftThreshold = 1.05f, // 5% HFD increase triggers refocus
            BaselineHfdFrameCount = 2,   // establish baseline quickly
            DitherEveryNthFrame = 0      // disable dithering for this test
        };

        var observations = new[]
        {
            new ScheduledObservation(
                new Target(16.695, 36.46, "M13", null),
                new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero),
                scheduledDuration,
                AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(subExposure),
                Gain: 0,
                Offset: 0
            )
        };

        await using var ctx = await CreateImagingSessionAsync(configuration: config, observations: observations, cancellationToken: ct);

        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);

        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        await guider.GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(4), ct);

        var observation = ctx.Session.ActiveObservation;
        observation.ShouldNotBeNull();
        var hourAngle = await ctx.Mount.GetHourAngleAsync(ct);

        // when: run imaging loop, defocus after baseline is established
        var defocused = false;
        ctx.TimeProvider.ExternalTimePump = true;
        var imagingTask = ctx.Track(Task.Run(async () => await ctx.Session.ImagingLoopAsync(observation, hourAngle, cancellationToken: ctx.Token), ctx.Token));

        await ctx.TimeProvider.PumpUntilCompletedAsync(imagingTask, TimeSpan.FromHours(4),
            onIteration: async iteration =>
            {
                // After baseline is established (2 frames), defocus by moving focuser away
                if (!defocused && ctx.Session.BaselineByObservation.ContainsKey(0))
                {
                    output.WriteLine($"Baseline established after pump {iteration}, defocusing by 80 steps");
                    var currentPos = await ctx.Focuser.GetPositionAsync(ct);
                    await ctx.Focuser.BeginMoveAsync(currentPos + 80, ct);
                    while (await ctx.Focuser.GetIsMovingAsync(ct))
                    {
                        ctx.TimeProvider.Advance(TimeSpan.FromMilliseconds(100));
                    }
                    defocused = true;
                }
            },
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);

        imagingTask.IsCompleted.ShouldBeTrue("imaging loop should have completed within timeout");
        await imagingTask;

        // then
        defocused.ShouldBeTrue("should have defocused during the test");
        ctx.Session.TotalFramesWritten.ShouldBeGreaterThan(0);

        output.WriteLine($"Frames written: {ctx.Session.TotalFramesWritten}");
        output.WriteLine($"Total exposure time: {ctx.Session.TotalExposureTime}");

        // The baseline should have been updated after refocus (AutoFocusAsync stores new baseline)
        ctx.Session.BaselineByObservation.ShouldContainKey(0);
        var baselines = ctx.Session.BaselineByObservation[0];
        baselines[0].IsValid.ShouldBeTrue("baseline should be valid after auto-refocus");

        output.WriteLine($"Final baseline HFD: {baselines[0].MedianHfd:F2}");
    }

    /// <summary>
    /// #820: drift refocus must fire after an AutoFocus, both on the first target (the start-of-night
    /// AutoFocus files its baseline before the loop starts) and after a drift refocus (which files a
    /// fresh one). Both store the 2 s AutoFocus verification frame, which a 30 s science sub is never
    /// <see cref="FrameMetrics.IsComparableTo"/>; the loop used to skip every such frame and never
    /// re-baseline, so the trigger was off for the rest of the target.
    /// </summary>
    /// <remarks>
    /// The defocus is keyed on frames WRITTEN, never on a science baseline existing, so the test runs
    /// the same way with the bug present and fails on the refocus count rather than on a missing
    /// precondition.
    /// </remarks>
    [Fact(Timeout = 300_000)]
    public async Task GivenStartOfNightAutoFocusWhenFocusDriftsAtALongerExposureThenRefocusFiresAndFiresAgain()
    {
        // given: a start-of-night AutoFocus, then 30 s science subs
        var ct = TestContext.Current.CancellationToken;
        var subExposure = TimeSpan.FromSeconds(30);
        var scheduledDuration = TimeSpan.FromMinutes(40);
        const int FramesBeforeDefocus = 4;

        var config = SessionTestHelper.DefaultConfiguration with
        {
            FocusDriftThreshold = 1.05f,
            BaselineHfdFrameCount = 2,
            DitherEveryNthFrame = 0
        };

        var observations = new[]
        {
            new ScheduledObservation(
                new Target(16.695, 36.46, "M13", null),
                new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero),
                scheduledDuration,
                AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(subExposure),
                Gain: 0,
                Offset: 0
            )
        };

        await using var ctx = await CreateImagingSessionAsync(configuration: config, observations: observations, cancellationToken: ct);

        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);

        (await ctx.Session.AutoFocusAllTelescopesAsync(ct)).ShouldBeTrue("the start-of-night AutoFocus should converge");
        var autoFocusBaseline = ctx.Session.BaselineByObservation[0][0];
        autoFocusBaseline.IsValid.ShouldBeTrue();
        autoFocusBaseline.Exposure.ShouldNotBe(subExposure, "the premise: the AutoFocus baseline is not at the science exposure");

        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        await guider.GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(4), ct);

        var observation = ctx.Session.ActiveObservation;
        observation.ShouldNotBeNull();
        var hourAngle = await ctx.Mount.GetHourAngleAsync(ct);

        // when: defocus after a few science frames, and again a few frames after the first refocus
        var defocusCount = 0;
        var framesAtFirstRefocus = -1;
        ctx.TimeProvider.ExternalTimePump = true;
        var imagingTask = ctx.Track(Task.Run(async () => await ctx.Session.ImagingLoopAsync(observation, hourAngle, cancellationToken: ctx.Token), ctx.Token));

        await ctx.TimeProvider.PumpUntilCompletedAsync(imagingTask, TimeSpan.FromHours(4),
            onIteration: async iteration =>
            {
                var written = ctx.Session.TotalFramesWritten;
                if (framesAtFirstRefocus < 0 && ctx.Session.DriftRefocusCount >= 1)
                {
                    framesAtFirstRefocus = written;
                }

                var due = defocusCount switch
                {
                    0 => written >= FramesBeforeDefocus,
                    1 => framesAtFirstRefocus >= 0 && written >= framesAtFirstRefocus + FramesBeforeDefocus,
                    _ => false
                };
                if (due)
                {
                    output.WriteLine($"Defocus #{defocusCount + 1} after pump {iteration} ({written} frames written), by 80 steps");
                    var currentPos = await ctx.Focuser.GetPositionAsync(ct);
                    await ctx.Focuser.BeginMoveAsync(currentPos + 80, ct);
                    while (await ctx.Focuser.GetIsMovingAsync(ct))
                    {
                        ctx.TimeProvider.Advance(TimeSpan.FromMilliseconds(100));
                    }
                    defocusCount++;
                }
            },
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);

        imagingTask.IsCompleted.ShouldBeTrue("imaging loop should have completed within timeout");
        await imagingTask;

        // then
        output.WriteLine($"Frames written: {ctx.Session.TotalFramesWritten}, drift refocuses: {ctx.Session.DriftRefocusCount}");
        defocusCount.ShouldBeGreaterThanOrEqualTo(1, "the first defocus should have happened");
        ctx.Session.DriftRefocusCount.ShouldBeGreaterThanOrEqualTo(1,
            "drift after the start-of-night AutoFocus must trigger a refocus on the first target");
        defocusCount.ShouldBe(2, "the second defocus should have happened after the first refocus");
        ctx.Session.DriftRefocusCount.ShouldBeGreaterThanOrEqualTo(2,
            "drift after a drift refocus must trigger another refocus");

        var finalBaseline = ctx.Session.BaselineByObservation[0][0];
        finalBaseline.IsValid.ShouldBeTrue();
        finalBaseline.Exposure.ShouldBe(subExposure, "the baseline in use should be one taken from science frames");
    }

    /// <summary>
    /// A filter ladder that changes slot every frame must still see focus drift. A frame is compared
    /// against the baseline of ITS OWN acquisition setting (filter slot, exposure, gain), and each setting
    /// collects that baseline from its own first <see cref="SessionConfiguration.BaselineHfdFrameCount"/>
    /// frames without disturbing the other's. With one baseline per telescope, the refocus filed its 2 s
    /// AutoFocus baseline, every science frame then went to a collection the other slot restarted, none
    /// ever finished, and the trigger was off for the rest of the target: one refocus, never a second.
    /// </summary>
    /// <remarks>
    /// Slots 0 (Luminance) and 2 (Green) of the fake LRGB wheel both carry a zero focus offset, so a
    /// slot change never moves the focuser and the only focus change is the drift the test applies: a
    /// few steps per frame written, before AND after the refocus, well under what one frame's noise
    /// could flag on its own.
    /// </remarks>
    [Fact(Timeout = 300_000)]
    public async Task GivenFilterLadderAlternatingEveryFrameWhenFocusDriftsSlowlyThenRefocusFires()
    {
        // given: two slots alternating every frame, 30 s subs, no AutoFocus baseline
        var ct = TestContext.Current.CancellationToken;
        var subExposure = TimeSpan.FromSeconds(30);
        var scheduledDuration = TimeSpan.FromMinutes(40);
        const int FramesBeforeDrift = 6;
        const int DriftStepsPerFrame = 8;

        var ladder = ImmutableArray.CreateBuilder<FilterExposure>();
        for (var k = 0; k < 120; k++)
        {
            ladder.Add(new FilterExposure(FilterPosition: k % 2 == 0 ? 0 : 2, subExposure, Count: 1));
        }

        var config = SessionTestHelper.DefaultConfiguration with
        {
            FocusDriftThreshold = 1.05f,
            BaselineHfdFrameCount = 2,
            DitherEveryNthFrame = 0
        };

        var observations = new[]
        {
            new ScheduledObservation(
                new Target(16.695, 36.46, "M13", null),
                new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero),
                scheduledDuration,
                AcrossMeridian: false,
                FilterPlan: ladder.ToImmutable(),
                Gain: 0,
                Offset: 0
            )
        };

        await using var ctx = await CreateImagingSessionAsync(configuration: config, observations: observations, withFilterWheel: true, cancellationToken: ct);
        ctx.FilterWheel.ShouldNotBeNull();
        ctx.FilterWheel.Filters[0].Position.ShouldBe(0, "the premise: slot 0 carries no focus offset");
        ctx.FilterWheel.Filters[2].Position.ShouldBe(0, "the premise: slot 2 carries no focus offset");

        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);

        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        await guider.GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(4), ct);

        var observation = ctx.Session.ActiveObservation;
        observation.ShouldNotBeNull();
        var hourAngle = await ctx.Mount.GetHourAngleAsync(ct);

        // when: after a few frames of each slot, focus creeps outward a little with every frame written
        var driftedThrough = FramesBeforeDrift;
        var totalDrift = 0;
        ctx.TimeProvider.ExternalTimePump = true;
        var imagingTask = ctx.Track(Task.Run(async () => await ctx.Session.ImagingLoopAsync(observation, hourAngle, cancellationToken: ctx.Token), ctx.Token));

        await ctx.TimeProvider.PumpUntilCompletedAsync(imagingTask, TimeSpan.FromHours(4),
            onIteration: async iteration =>
            {
                var written = ctx.Session.TotalFramesWritten;
                if (written <= driftedThrough)
                {
                    return;
                }

                var steps = (written - driftedThrough) * DriftStepsPerFrame;
                driftedThrough = written;
                totalDrift += steps;
                var currentPos = await ctx.Focuser.GetPositionAsync(ct);
                await ctx.Focuser.BeginMoveAsync(currentPos + steps, ct);
                while (await ctx.Focuser.GetIsMovingAsync(ct))
                {
                    ctx.TimeProvider.Advance(TimeSpan.FromMilliseconds(100));
                }
            },
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);

        imagingTask.IsCompleted.ShouldBeTrue("imaging loop should have completed within timeout");
        await imagingTask;

        // then: every refocus came while the drift was still small. A refocus count alone is not enough:
        // with one baseline per telescope a slot repeating by chance (a refocus's restart) could finish a
        // baseline, but only long after focus had gone, so the loop refocused against a baseline already
        // twice the best HFD and then imaged on out of focus.
        var hfds = ctx.Session.ExposureLog.Select(e => e.MedianHfd).Where(h => h > 0 && !float.IsNaN(h)).ToArray();
        hfds.ShouldNotBeEmpty();
        var bestHfd = hfds.Min();
        var worstHfd = hfds.Max();
        output.WriteLine($"Frames written: {ctx.Session.TotalFramesWritten}, drift applied: {totalDrift} steps, drift refocuses: {ctx.Session.DriftRefocusCount}, HFD best {bestHfd:F2} worst {worstHfd:F2}");
        totalDrift.ShouldBeGreaterThan(0, "the drift should have started");
        ctx.Session.DriftRefocusCount.ShouldBeGreaterThanOrEqualTo(2,
            "the drift goes on after the refocus, so it must trigger again: the refocus files a 2 s AutoFocus " +
            "baseline, and each slot must collect its own science baseline beside it");
        (worstHfd / bestHfd).ShouldBeLessThan(1.6f,
            "slow drift under a ladder that changes slot every frame must be caught before focus is lost");
    }

    [Fact(Timeout = 120_000)]
    public async Task GivenDitherEveryNthFrameWhenEnoughFramesCapturedThenDitheringTriggered()
    {
        // given: DitherEveryNthFrame=5 (default config), 30s subs, 10 min observation
        // With GCD=30s, tickSec=5, ditherEveryNTicks = 5 * (30/5) = 30 ticks (= 150s)
        // 10 min = 600s = 120 ticks → dithering fires at tick 30, 60, 90
        var ct = TestContext.Current.CancellationToken;
        var subExposure = TimeSpan.FromSeconds(30);
        var scheduledDuration = TimeSpan.FromMinutes(10);

        var observations = new[]
        {
            new ScheduledObservation(
                new Target(16.695, 36.46, "M13", null),
                new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero),
                scheduledDuration,
                AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(subExposure),
                Gain: 0,
                Offset: 0
            )
        };

        await using var ctx = await CreateImagingSessionAsync(observations: observations, cancellationToken: ct);

        // Enable tracking on mount
        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);

        // Start guiding
        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        await guider.GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(4), ct); // settle

        var observation = ctx.Session.ActiveObservation;
        observation.ShouldNotBeNull();

        var hourAngle = await ctx.Mount.GetHourAngleAsync(ct);

        // when: run imaging loop, pump fake time cooperatively
        ctx.TimeProvider.ExternalTimePump = true;
        var imagingTask = ctx.Track(Task.Run(async () => await ctx.Session.ImagingLoopAsync(observation, hourAngle, cancellationToken: ctx.Token), ctx.Token));

        await ctx.TimeProvider.PumpUntilCompletedAsync(imagingTask, TimeSpan.FromHours(4),
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);

        imagingTask.IsCompleted.ShouldBeTrue("imaging loop should have completed within timeout");
        var result = await imagingTask;

        // then: should have captured frames and dithered
        result.ShouldBe(ImageLoopNextAction.AdvanceToNextObservation);
        ctx.Session.TotalFramesWritten.ShouldBeGreaterThan(0);

        // With 10 min and 30s subs, we expect ~20 frames and at least 2 dithers
        output.WriteLine($"Frames written: {ctx.Session.TotalFramesWritten}");
        output.WriteLine($"Total exposure time: {ctx.Session.TotalExposureTime}");

        // The guider's DitherCount tracks how many times DitherAsync was called
        guider.DitherCount.ShouldBeGreaterThan(0, "dithering should have been triggered at least once");
    }

    [Fact(Timeout = 120_000)]
    public async Task GivenCloudsRollingInWhenStarCountDropsThenConditionDetected()
    {
        // given: clear sky initially, clouds roll in after baseline is established,
        // then clear again to test recovery
        var ct = TestContext.Current.CancellationToken;
        var subExposure = TimeSpan.FromSeconds(30);
        var scheduledDuration = TimeSpan.FromMinutes(30);

        var config = SessionTestHelper.DefaultConfiguration with
        {
            ConditionDeteriorationThreshold = 0.6f, // 60% star count drop triggers
            ConditionRecoveryTimeout = TimeSpan.FromMinutes(3), // short timeout for test
            BaselineHfdFrameCount = 2,
            DitherEveryNthFrame = 0, // disable dithering for this test
            // The live cloud judge (#1977) would take these cloud lights out of the star-count test and route them through
            // CloudWaitTimeout instead; off, this keeps covering the star-count path it names. SessionCloudTests covers the other.
            DetectCloudWhileImaging = false
        };

        var observations = new[]
        {
            new ScheduledObservation(
                new Target(16.695, 36.46, "M13", null),
                new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero),
                scheduledDuration,
                AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(subExposure),
                Gain: 0,
                Offset: 0
            )
        };

        await using var ctx = await CreateImagingSessionAsync(configuration: config, observations: observations, cancellationToken: ct);

        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);

        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        await guider.GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(4), ct);

        var observation = ctx.Session.ActiveObservation;
        observation.ShouldNotBeNull();
        var hourAngle = await ctx.Mount.GetHourAngleAsync(ct);

        // when: run imaging loop, inject clouds after baseline established, clear after a bit
        var cloudsInjected = false;
        var cloudsCleared = false;
        ctx.TimeProvider.ExternalTimePump = true;
        var imagingTask = ctx.Track(Task.Run(async () => await ctx.Session.ImagingLoopAsync(observation, hourAngle, cancellationToken: ctx.Token), ctx.Token));

        await ctx.TimeProvider.PumpUntilCompletedAsync(imagingTask, TimeSpan.FromHours(4),
            onIteration: iteration =>
            {
                // After baseline established, inject heavy clouds
                if (!cloudsInjected && ctx.Session.BaselineByObservation.ContainsKey(0))
                {
                    output.WriteLine($"Baseline established at pump {iteration}, injecting clouds (coverage=0.8)");
                    ctx.Camera.CloudCoverage = 0.8;
                    cloudsInjected = true;
                }
                // Clear the sky once the loop has actually NOTICED, so recovery can succeed. Keyed on
                // the detection rather than on a pump-iteration number: the baseline lands anywhere
                // between pump 9 and 39 depending on the runner, so the old `iteration > 10` was
                // already true when the clouds went in and cleared them one iteration later -- 5
                // seconds of fake time, never a whole sub. This test detected nothing at all for
                // months while asserting only that it had SET a property.
                else if (cloudsInjected && !cloudsCleared && ctx.Session.ConditionDeteriorationCount > 0)
                {
                    output.WriteLine($"Deterioration detected by pump {iteration}; clearing clouds so recovery can succeed");
                    ctx.Camera.CloudCoverage = 0;
                    cloudsCleared = true;
                }
                return ValueTask.CompletedTask;
            },
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);

        imagingTask.IsCompleted.ShouldBeTrue("imaging loop should have completed within timeout");
        var result = await imagingTask;

        // then
        cloudsInjected.ShouldBeTrue("clouds should have been injected during the test");
        ctx.Session.TotalFramesWritten.ShouldBeGreaterThan(0, "should have written frames before clouds");

        // The name of this test. Nothing here asserted it before, so it passed while the star count
        // never moved: CloudCoverage was not monotonic and everything from 0.6 up sat on a plateau at
        // ~0.63 of the clear-sky count, comfortably above the 0.6 gate.
        ctx.Session.ConditionDeteriorationCount.ShouldBeGreaterThan(0,
            "clouds at coverage 0.8 must drop the star count through ConditionDeteriorationThreshold");
        cloudsCleared.ShouldBeTrue("the detection must have happened while the test could still clear the sky");
        ctx.Session.ConditionRecoveryCount.ShouldBeGreaterThan(0,
            "with the sky cleared, WaitForConditionRecoveryAsync must recover rather than abandon the target");

        // ONE cloud event is EXACTLY ONE detection, and that count -- not its presence -- is the
        // half that bites. A `> 0` assertion passes just as happily on 297, which is what this run
        // actually produced while `fetchImagesSuccessAll` was a constant true: the metrics block ran
        // every 5 s tick against the last frame's stale metrics instead of once per completed 30 s
        // frame, so a single cloudy frame re-fired the branch until the sky cleared, pausing the
        // guider and burning a recovery poll each time. Frames written collapsed from 59 to 4 and
        // nothing was red. One is not a tolerance picked to pass: the detection hands the cloudy
        // period to WaitForConditionRecoveryAsync, which owns it until the ratio comes back, and the
        // pump clears the sky inside that wait -- so imaging only ever resumes under a clear sky and
        // there is no second event left to detect.
        ctx.Session.ConditionDeteriorationCount.ShouldBe(1,
            "one cloud event is one detection; a per-tick re-trigger shows up here as a larger count");
        ctx.Session.TotalFramesWritten.ShouldBeGreaterThan(40,
            "imaging must resume and use the rest of the window, not be starved by repeated recoveries");
        result.ShouldBe(ImageLoopNextAction.AdvanceToNextObservation);

        output.WriteLine($"Frames written: {ctx.Session.TotalFramesWritten}");
        output.WriteLine($"Total exposure time: {ctx.Session.TotalExposureTime}");
        output.WriteLine($"Result: {result}");
    }

    /// <summary>
    /// Regression for the #4-vs-#3 race: when the guider recovers a lock IN PLACE (re-acquire after
    /// a star loss, recalibrate after a divergence) it leaves the "Guiding" state for "Calibrating"
    /// while the driver bounds and finishes the recovery itself. The imaging loop must DEFER to that
    /// recovery, not fight it. The old code, seeing <c>!IsGuiding</c> each tick, called
    /// <see cref="FakeGuider.GuideAsync"/> mid-recovery (which the driver rejects with "cannot start
    /// in state Calibrating"), backed off, and could reschedule a target whose guider was recovering
    /// fine. Here we drive the real imaging loop, simulate a short in-place recovery once imaging is
    /// underway, and assert the session never tries to (re)start guiding during it and resumes
    /// imaging afterward.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenGuiderRecoversInPlaceWhenImagingThenSessionDefersAndDoesNotRestartGuiding()
    {
        // given: M13 near zenith from Vienna in June, a generous window so imaging runs well past
        // the simulated recovery.
        var ct = TestContext.Current.CancellationToken;
        var subExposure = TimeSpan.FromSeconds(30);
        var scheduledDuration = TimeSpan.FromMinutes(30);

        var observations = new[]
        {
            new ScheduledObservation(
                new Target(16.695, 36.46, "M13", null),
                new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero),
                scheduledDuration,
                AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(subExposure),
                Gain: 0,
                Offset: 0
            )
        };

        await using var ctx = await CreateImagingSessionAsync(observations: observations, cancellationToken: ct);

        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);

        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        await guider.GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(4), ct); // settle to Guiding

        var observation = ctx.Session.ActiveObservation;
        observation.ShouldNotBeNull();
        var hourAngle = await ctx.Mount.GetHourAngleAsync(ct);

        // when: run imaging loop; once a frame is written (imaging confirmed), simulate a short
        // in-place recovery (90s of fake time, well under the session's recovery grace).
        var recoveryStarted = false;
        var attemptsAtRecoveryStart = -1;
        var framesAtRecoveryStart = -1;
        ctx.TimeProvider.ExternalTimePump = true;
        var imagingTask = ctx.Track(Task.Run(async () => await ctx.Session.ImagingLoopAsync(observation, hourAngle, cancellationToken: ctx.Token), ctx.Token));

        await ctx.TimeProvider.PumpUntilCompletedAsync(imagingTask, TimeSpan.FromHours(4),
            onIteration: iteration =>
            {
                if (!recoveryStarted && ctx.Session.TotalFramesWritten >= 1)
                {
                    attemptsAtRecoveryStart = guider.GuideStartAttempts;
                    framesAtRecoveryStart = ctx.Session.TotalFramesWritten;
                    guider.BeginSimulatedInPlaceRecovery(TimeSpan.FromSeconds(90));
                    recoveryStarted = true;
                    var pumped = TimeSpan.FromSeconds(5) * iteration;
                    output.WriteLine($"Injected in-place recovery at pump {pumped}: GuideStartAttempts={attemptsAtRecoveryStart}, frames={framesAtRecoveryStart}");
                }
                return ValueTask.CompletedTask;
            },
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);

        imagingTask.IsCompleted.ShouldBeTrue("imaging loop should have completed within timeout");
        var result = await imagingTask;

        // then
        recoveryStarted.ShouldBeTrue("imaging must have produced a frame so the recovery could be injected");

        // The session must NOT have called GuideAsync while the guider was recovering in place --
        // doing so fights the driver's own bounded recovery (the #4-vs-#3 race).
        guider.GuideStartAttempts.ShouldBe(attemptsAtRecoveryStart,
            "session must defer to the guider's in-place recovery, not (re)start guiding mid-recovery");

        // And it must have resumed imaging once the guider recovered -- not abandoned the target.
        result.ShouldBe(ImageLoopNextAction.AdvanceToNextObservation);
        ctx.Session.TotalFramesWritten.ShouldBeGreaterThan(framesAtRecoveryStart,
            "imaging must resume after the in-place recovery completes");

        output.WriteLine($"Final GuideStartAttempts={guider.GuideStartAttempts}, frames={ctx.Session.TotalFramesWritten}, result={result}");
    }
}

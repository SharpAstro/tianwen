using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Hosting.Api;
using TianWen.Hosting.Dto;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Guider;
using TianWen.Lib.Sequencing;
using TianWen.RemoteClient;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Pins <see cref="RemoteSessionMirror"/> and <see cref="TianWenNodeClient"/> against a scripted
/// <see cref="HttpMessageHandler"/> -- no server, no sockets, no wall-clock waits.
/// <para>
/// Two properties matter most and are each pinned directly: a mirror must be a <b>faithful</b>
/// <see cref="ISessionTelemetry"/> (so the Live Session tab renders a rig unchanged), and it must
/// distinguish <b>"node idle"</b> from <b>"node unreachable"</b> -- conflating those would report a
/// powered-off rig as idle all night, or blank the tab on a one-poll network blip.
/// </para>
/// </summary>
public class RemoteSessionMirrorTests
{
    // -------------------------------------------------------------------------------------------
    // Scripted transport
    // -------------------------------------------------------------------------------------------

    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            LastRequest = request;
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json<T>(ResponseEnvelope<T> envelope, HttpStatusCode status = HttpStatusCode.OK)
    {
        // Serialize through the SHARED source-generated context, which is the point of the contracts
        // split: if a DTO shape drifts, this round-trip breaks rather than the client silently reading
        // nulls off a hand-copied type.
        var json = JsonSerializer.Serialize(envelope, typeof(ResponseEnvelope<T>), HostingJsonContext.Default);
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private static (RemoteSessionMirror Mirror, ScriptedHandler Handler) BuildMirror(
        Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var (mirror, handler, _) = BuildMirrorWithClock(respond);
        return (mirror, handler);
    }

    /// <summary>As <see cref="BuildMirror"/>, but hands back the fake clock for the last-contact tests,
    /// which have to advance time and assert on the instant that was stamped.</summary>
    private static (RemoteSessionMirror Mirror, ScriptedHandler Handler, FakeTimeProviderWrapper Clock) BuildMirrorWithClock(
        Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new ScriptedHandler(respond);
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://rig.local:1888/") };
        var client = new TianWenNodeClient(http);
        var timeProvider = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 7, 26, 20, 0, 0, TimeSpan.Zero));
        var events = new TianWenEventStream(http.BaseAddress, timeProvider, NullLogger.Instance);
        return (new RemoteSessionMirror(client, events, timeProvider, NullLogger.Instance), handler, timeProvider);
    }

    // -------------------------------------------------------------------------------------------
    // Sample state
    // -------------------------------------------------------------------------------------------

    /// <summary>One OTA's camera state per index. Extracted so <paramref name="count"/> can vary without
    /// a second hand-written DTO going stale the next time a required member is added.</summary>
    private static ImmutableArray<OtaCameraStateDto> SampleCameras(int count)
    {
        var builder = ImmutableArray.CreateBuilder<OtaCameraStateDto>(count);
        for (var i = 0; i < count; i++)
        {
            builder.Add(new OtaCameraStateDto
            {
                OtaIndex = i,
                CameraName = $"Fake Camera {i + 1} (IMX294C)",
                HasFocuser = true,
                HasFilterWheel = false,
                State = nameof(CameraState.Exposing),
                ExposureStart = new DateTimeOffset(2026, 7, 26, 20, 0, 0, TimeSpan.Zero),
                SubExposureSeconds = 120,
                FrameNumber = 7,
                FilterName = "L",
                FocusPosition = 980,
                FocuserTemperature = 15.0,
                FocuserIsMoving = false,
                StarCount = 412,
                MedianHfd = 3.1f,
                MedianFwhm = 2.4f,
                SensorTemperatureC = -9.8,
                SetpointTemperatureC = -10.0,
                CoolerPowerPercent = 41.5,
            });
        }
        return builder.MoveToImmutable();
    }

    /// <summary>Shared with <see cref="RemoteSessionMirrorDriveTests"/> so one sample shape serves both
    /// suites and a newly-required DTO member breaks in exactly one place.</summary>
    internal static SessionStateDto RunningState(
        SessionPhase phase = SessionPhase.Observing,
        string? guiderState = "Guiding",
        int otaCount = 1,
        PendingPromptDto? pendingPrompt = null,
        string? lastFramePath = @"C:\Data\2026-07-26\M42\Light\frame7.fits",
        NodeRunKind? run = null,
        FrameAvailableDto[]? frames = null) => new SessionStateDto
        {
            Run = run,
            Frames = frames,
            Phase = phase,
            CurrentActivity = "Imaging M42 (3/12)",
            FailureReason = null,
            TotalFramesWritten = 7,
            TotalExposureTimeSeconds = 840,
            CurrentObservationIndex = 0,
            ActiveTargetName = "M42",
            LastFramePath = lastFramePath,
            Mount = new MountStateDto
            {
                RightAscension = 5.588,
                Declination = -5.39,
                HourAngle = -0.75,
                PierSide = nameof(PointingState.ThroughThePole),
                IsSlewing = false,
                IsTracking = true,
            },
            MountDisplayName = "Fake Mount (SkyWatcher)",
            Guider = new GuiderStateDto
            {
                State = guiderState,
                TotalRMS = 0.42,
                RaRMS = 0.31,
                DecRMS = 0.28,
                PeakRa = 0.9,
                PeakDec = 0.7,
                GuideExposureSeconds = 2.5,
                GuideStarX = 128.5,
                GuideStarY = 96.25,
                GuideStarSNR = 31.5,
                GuideFrameNumber = 17,
                RecentSteps =
                [
                    new GuideStepDto
                    {
                        Timestamp = new DateTimeOffset(2026, 7, 26, 20, 0, 1, TimeSpan.Zero),
                        RaError = 0.2, DecError = -0.1, RaCorrectionMs = 120, DecCorrectionMs = -80,
                        IsDither = false, IsSettling = false,
                    },
                ],
            },
            Cameras = SampleCameras(otaCount),
            PendingPrompt = pendingPrompt,
            Observations =
            [
                new ObservationDto
                {
                    TargetName = "M42", TargetRA = 5.588, TargetDec = -5.39,
                    Start = new DateTimeOffset(2026, 7, 26, 19, 45, 0, TimeSpan.Zero),
                    DurationMinutes = 60, AcrossMeridian = false,
                },
            ],
            PhaseTimeline =
            [
                new PhaseTimestampDto { Phase = SessionPhase.Cooling, StartTime = new DateTimeOffset(2026, 7, 26, 19, 30, 0, TimeSpan.Zero) },
                new PhaseTimestampDto { Phase = SessionPhase.Observing, StartTime = new DateTimeOffset(2026, 7, 26, 19, 45, 0, TimeSpan.Zero) },
            ],
            CoolingSamples =
            [
                new CoolingSampleDto
                {
                    Timestamp = new DateTimeOffset(2026, 7, 26, 19, 35, 0, TimeSpan.Zero),
                    CameraIndex = 0, TemperatureC = -9.8, SetpointTemperatureC = -10.0, CoolerPowerPercent = 41.5,
                },
            ],
            FocusHistory =
            [
                new FocusRunDto
                {
                    Timestamp = new DateTimeOffset(2026, 7, 26, 19, 40, 0, TimeSpan.Zero),
                    OtaName = "OTA 1", FilterName = "L", BestPosition = 980, BestHfd = 2.9f,
                    Curve =
                    [
                        new FocusSampleDto { Position = 940, Hfd = 4.1f },
                        new FocusSampleDto { Position = 980, Hfd = 2.9f },
                        new FocusSampleDto { Position = 1020, Hfd = 4.3f },
                    ],
                    FitA = 1.5, FitB = 40.0,
                },
            ],
            ActiveFocusSamples = [],
            ExposureLog =
            [
                new ExposureLogDto
                {
                    Timestamp = new DateTimeOffset(2026, 7, 26, 19, 47, 0, TimeSpan.Zero),
                    TargetName = "M42", FilterName = "L", ExposureSeconds = 120,
                    FrameNumber = 1, MedianHfd = 3.2f, StarCount = 400,
                },
            ],
        };

    // -------------------------------------------------------------------------------------------
    // Faithful projection
    // -------------------------------------------------------------------------------------------

    [Fact]
    public async Task PollProjectsTheWholeStateOntoISessionTelemetry()
    {
        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(RunningState())));
        await using var _mirror = mirror;

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        mirror.LastError.ShouldBeNull();
        mirror.IsNodeReachable.ShouldBeTrue();
        ISessionTelemetry telemetry = mirror;

        telemetry.Phase.ShouldBe(SessionPhase.Observing);
        telemetry.CurrentActivity.ShouldBe("Imaging M42 (3/12)");
        telemetry.FailureReason.ShouldBeNull();
        telemetry.TotalFramesWritten.ShouldBe(7);
        telemetry.TotalExposureTime.ShouldBe(TimeSpan.FromMinutes(14));
        telemetry.CurrentObservationIndex.ShouldBe(0);
        telemetry.LastFramePath.ShouldNotBeNull();

        // Mount, including the pier side that crosses the wire as a string.
        telemetry.MountDisplayName.ShouldBe("Fake Mount (SkyWatcher)");
        var mount = telemetry.MountState;
        mount.RightAscension.ShouldBe(5.588, 1e-9);
        mount.Declination.ShouldBe(-5.39, 1e-9);
        mount.HourAngle.ShouldBe(-0.75, 1e-9);
        mount.PierSide.ShouldBe(PointingState.ThroughThePole);
        mount.IsTracking.ShouldBeTrue();
        mount.IsSlewing.ShouldBeFalse();

        // The display facts that let the OTA column render (P3.1's TelescopeDisplayInfo, now on the wire).
        telemetry.TelescopeDisplays.Length.ShouldBe(1);
        telemetry.TelescopeDisplays[0].CameraName.ShouldBe("Fake Camera 1 (IMX294C)");
        telemetry.TelescopeDisplays[0].HasFocuser.ShouldBeTrue();
        telemetry.TelescopeDisplays[0].HasFilterWheel.ShouldBeFalse();

        telemetry.CameraStates.Length.ShouldBe(1);
        var camera = telemetry.CameraStates[0];
        camera.State.ShouldBe(CameraState.Exposing);
        camera.SubExposure.ShouldBe(TimeSpan.FromSeconds(120));
        camera.FrameNumber.ShouldBe(7);
        camera.FilterName.ShouldBe("L");
        camera.FocusPosition.ShouldBe(980);
        camera.FocuserTemperature.ShouldBe(15.0, 1e-9);

        telemetry.LastFrameMetrics.Length.ShouldBe(1);
        telemetry.LastFrameMetrics[0].StarCount.ShouldBe(412);
        telemetry.LastFrameMetrics[0].MedianHfd.ShouldBe(3.1f, 1e-5f);

        telemetry.LastGuideStats.ShouldNotBeNull().TotalRMS.ShouldBe(0.42, 1e-9);
        telemetry.GuideExposure.ShouldBe(TimeSpan.FromSeconds(2.5));
        telemetry.GuiderState.ShouldBe("Guiding");
        telemetry.GuideSamples.Length.ShouldBe(1);
        telemetry.GuideSamples[0].RaError.ShouldBe(0.2, 1e-9);
        telemetry.GuideSamples[0].RaCorrectionMs.ShouldBe(120, 1e-9);

        // The crosshair and SNR readout: without these the guide preview is a picture with no indication
        // of which star the node is actually tracking.
        telemetry.GuideStarPosition.ShouldNotBeNull();
        telemetry.GuideStarPosition.Value.X.ShouldBe(128.5, 1e-9);
        telemetry.GuideStarPosition.Value.Y.ShouldBe(96.25, 1e-9);
        telemetry.GuideStarSNR.ShouldNotBeNull().ShouldBe(31.5, 1e-9);
        telemetry.LastGuideFrameNumber.ShouldBe(17);

        telemetry.Observations.Count.ShouldBe(1);
        telemetry.Observations[0].Target.Name.ShouldBe("M42");
        telemetry.Observations[0].Duration.ShouldBe(TimeSpan.FromHours(1));
        telemetry.ActiveObservation.ShouldNotBeNull().Target.Name.ShouldBe("M42");

        telemetry.PhaseTimeline.Length.ShouldBe(2);
        telemetry.PhaseTimeline[1].Phase.ShouldBe(SessionPhase.Observing);
    }

    [Fact]
    public async Task GuideStatsAreNullBeforeTheGuiderHasProducedAny()
    {
        // A guider with no stats yet sends none (null), which is "no stats", not a flawless 0.00" RMS. Before wire 2 it sent
        // zeros and the mirror had to guess that five zeros meant none.
        var state = RunningState();
        var zeroed = new SessionStateDto
        {
            Phase = state.Phase, CurrentActivity = state.CurrentActivity, FailureReason = null,
            TotalFramesWritten = 0, TotalExposureTimeSeconds = 0, CurrentObservationIndex = -1,
            ActiveTargetName = null, LastFramePath = null,
            Mount = state.Mount, MountDisplayName = state.MountDisplayName,
            Guider = new GuiderStateDto
            {
                State = "Looping", GuideExposureSeconds = 2, RecentSteps = [], GuideFrameNumber = 0,
            },
            Cameras = [], Observations = [], PhaseTimeline = [],
            CoolingSamples = [], FocusHistory = [], ActiveFocusSamples = [], ExposureLog = [],
        };

        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(zeroed)));
        await using var _mirror = mirror;

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        mirror.LastGuideStats.ShouldBeNull();
        mirror.GuiderState.ShouldBe("Looping");
    }

    [Fact]
    public async Task WithNoSnapshotEveryFieldReadsAsAnUnstartedSession()
    {
        // Nothing polled yet: the tabs must see exactly what a fresh local session looks like, so no
        // consumer needs a null check the local path does not need.
        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(RunningState())));
        await using var _mirror = mirror;

        ISessionTelemetry telemetry = mirror;
        telemetry.Phase.ShouldBe(SessionPhase.NotStarted);
        telemetry.CurrentObservationIndex.ShouldBe(-1);
        telemetry.ActiveObservation.ShouldBeNull();
        telemetry.TelescopeDisplays.ShouldBeEmpty();
        telemetry.CameraStates.ShouldBeEmpty();
        telemetry.Observations.Count.ShouldBe(0);
        telemetry.MountDisplayName.ShouldBeEmpty();
        double.IsNaN(telemetry.MountState.RightAscension).ShouldBeTrue();
        telemetry.MountState.PierSide.ShouldBe(PointingState.Unknown);
    }

    // -------------------------------------------------------------------------------------------
    // Idle vs unreachable
    // -------------------------------------------------------------------------------------------

    [Fact]
    public async Task A404DropsTheSnapshotButKeepsTheNodeReachable()
    {
        var running = true;
        var (mirror, _) = BuildMirror(_ => running
            ? Json(ResponseEnvelope<SessionStateDto>.Ok(RunningState()))
            : Json(ResponseEnvelope<string>.Fail("No active session", 404)));
        await using var _mirror = mirror;

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);
        mirror.HasSession.ShouldBeTrue();

        running = false;
        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        // The run ended: stop rendering it, but the rig is still there and healthy.
        mirror.HasSession.ShouldBeFalse();
        mirror.IsNodeReachable.ShouldBeTrue();
        mirror.LastError.ShouldBeNull();
        mirror.Phase.ShouldBe(SessionPhase.NotStarted);
    }

    [Fact]
    public async Task AnUnreachableNodeKeepsTheLastSnapshotAndFlagsItself()
    {
        var reachable = true;
        var (mirror, _) = BuildMirror(_ => reachable
            ? Json(ResponseEnvelope<SessionStateDto>.Ok(RunningState()))
            : throw new HttpRequestException("No such host is known"));
        await using var _mirror = mirror;

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        reachable = false;
        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        // A network blip must leave the last known state on screen, flagged stale -- not blank the tab
        // and not claim the session ended.
        mirror.HasSession.ShouldBeTrue();
        mirror.Phase.ShouldBe(SessionPhase.Observing);
        mirror.IsNodeReachable.ShouldBeFalse();
        mirror.LastError.ShouldNotBeNull();
    }

    [Fact]
    public async Task ADarkRigIsPolledLessOftenUntilItAnswersAgain()
    {
        var reachable = false;
        var (mirror, _) = BuildMirror(_ => reachable
            ? Json(ResponseEnvelope<SessionStateDto>.Ok(RunningState()))
            : throw new HttpRequestException("No such host is known"));
        await using var _mirror = mirror;

        var idle = mirror.NextPollInterval();

        // Each unanswered poll doubles the wait. A dark rig retried at the live cadence forever is not a
        // stall -- each mirror owns its own loop -- but on a board of powered-off rigs it is steady
        // pointless traffic, which is what backing off fixes.
        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);
        var afterOne = mirror.NextPollInterval();
        afterOne.ShouldBeGreaterThan(idle);

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);
        mirror.NextPollInterval().ShouldBeGreaterThan(afterOne);

        // Capped, so a rig that comes back is noticed within half a minute rather than never.
        for (var i = 0; i < 40; i++)
        {
            await mirror.PollOnceAsync(TestContext.Current.CancellationToken);
        }
        mirror.NextPollInterval().ShouldBe(RemoteSessionMirror.MaxUnreachablePollInterval);

        // One answer is the whole reset: the interval is derived from the failure count, so recovery needs
        // no separate step and cannot be forgotten.
        reachable = true;
        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);
        mirror.NextPollInterval().ShouldBeLessThan(afterOne);
    }

    [Fact]
    public async Task AnIdleNodeIsNotTreatedAsADarkOne()
    {
        // A 404 is the node answering -- it is up, just not running a session. Backing off on that would
        // make an idle rig slower and slower to notice the moment it starts a run.
        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.NotFound("No active session")));
        await using var _mirror = mirror;

        var before = mirror.NextPollInterval();
        for (var i = 0; i < 5; i++)
        {
            await mirror.PollOnceAsync(TestContext.Current.CancellationToken);
        }

        mirror.NextPollInterval().ShouldBe(before);
    }

    // -------------------------------------------------------------------------------------------
    // Events
    // -------------------------------------------------------------------------------------------

    [Fact]
    public async Task PhaseChangeIsRaisedOncePerTransition()
    {
        var phase = SessionPhase.Cooling;
        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(RunningState(phase))));
        await using var _mirror = mirror;

        var transitions = new List<(SessionPhase From, SessionPhase To)>();
        mirror.PhaseChanged += (_, e) => transitions.Add((e.OldPhase, e.NewPhase));

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);
        await mirror.PollOnceAsync(TestContext.Current.CancellationToken); // same phase: no event
        phase = SessionPhase.Observing;
        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        transitions.ShouldBe([(SessionPhase.NotStarted, SessionPhase.Cooling), (SessionPhase.Cooling, SessionPhase.Observing)]);
    }

    [Fact]
    public async Task GuiderStateChangeIsDerivedFromConsecutivePolls()
    {
        // The node has no GUIDER-STATE-CHANGED broadcast yet, so the mirror diffs it rather than
        // leaving star-loss invisible to a remote watcher.
        var guiderState = "Guiding";
        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(
            RunningState(guiderState: guiderState))));
        await using var _mirror = mirror;

        var changes = new List<(string? From, string To)>();
        mirror.GuiderStateChanged += (_, e) => changes.Add((e.OldState, e.NewState ?? ""));

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);
        guiderState = "LostLock";
        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);
        await mirror.PollOnceAsync(TestContext.Current.CancellationToken); // unchanged: no event

        changes.ShouldBe([(null, "Guiding"), ("Guiding", "LostLock")]);
    }

    [Fact]
    public async Task FrameWrittenEventFeedsBothTheEventAndTheExposureLog()
    {
        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(RunningState())));
        await using var _mirror = mirror;

        var written = new List<ExposureLogEntry>();
        mirror.FrameWritten += (_, e) => written.Add(e.Entry);

        mirror.OnNodeEvent(this, new WebSocketEventDto
        {
            Event = "FRAME-WRITTEN",
            Data = new Dictionary<string, object?>
            {
                ["TargetName"] = "M42",
                ["FilterName"] = "L",
                ["ExposureSeconds"] = 120.0,
                ["FrameNumber"] = 8,
                ["MedianHfd"] = 3.05,
                ["StarCount"] = 420,
            },
        });

        written.Count.ShouldBe(1);
        written[0].TargetName.ShouldBe("M42");
        written[0].FilterName.ShouldBe("L");
        written[0].Exposure.ShouldBe(TimeSpan.FromSeconds(120));
        written[0].FrameNumber.ShouldBe(8);
        written[0].StarCount.ShouldBe(420);

        // The broadcast fires the notification ONLY. The collection is not event-sourced: it comes from
        // the polled snapshot, so a frame announced but not yet polled is absent here by design.
        mirror.ExposureLog.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheExposureLogComesFromTheSnapshotSoItCoversFramesWrittenBeforeAttaching()
    {
        // The point of sourcing it from the poll rather than from FRAME-WRITTEN: a client attaching
        // mid-night must see the frames it was never broadcast, instead of an empty list beside a
        // non-zero TotalFramesWritten.
        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(RunningState())));
        await using var _mirror = mirror;

        mirror.ExposureLog.ShouldBeEmpty();

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        mirror.ExposureLog.Length.ShouldBe(1);
        mirror.ExposureLog[0].TargetName.ShouldBe("M42");
        mirror.ExposureLog[0].FrameNumber.ShouldBe(1);
        mirror.ExposureLog[0].Exposure.ShouldBe(TimeSpan.FromSeconds(120));
        mirror.ExposureLog[0].StarCount.ShouldBe(400);
    }

    [Fact]
    public async Task PollProjectsTheDeepTelemetryAddedForARemoteVCurveAndCoolingChart()
    {
        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(RunningState())));
        await using var _mirror = mirror;

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);
        ISessionTelemetry telemetry = mirror;

        telemetry.CoolingSamples.Length.ShouldBe(1);
        telemetry.CoolingSamples[0].CameraIndex.ShouldBe(0);
        telemetry.CoolingSamples[0].TemperatureC.ShouldBe(-9.8);
        telemetry.CoolingSamples[0].SetpointTempC.ShouldBe(-10.0);
        telemetry.CoolingSamples[0].CoolerPowerPercent.ShouldBe(41.5);

        telemetry.FocusHistory.Length.ShouldBe(1);
        var run = telemetry.FocusHistory[0];
        run.OtaName.ShouldBe("OTA 1");
        run.BestPosition.ShouldBe(980);
        run.BestHfd.ShouldBe(2.9f);
        // The whole V-curve travels, not just the best point -- otherwise a remote focus chart has
        // nothing to draw.
        run.Curve.Length.ShouldBe(3);
        run.Curve[1].Position.ShouldBe(980);
        run.Curve[1].Hfd.ShouldBe(2.9f);
        run.FitA.ShouldBe(1.5);
        run.FitB.ShouldBe(40.0);

        telemetry.ActiveFocusSamples.ShouldBeEmpty();
    }

    [Fact]
    public async Task PlateSolveEventFeedsTheHistory()
    {
        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(RunningState())));
        await using var _mirror = mirror;

        var solves = new List<PlateSolveRecord>();
        mirror.PlateSolveCompleted += (_, e) => solves.Add(e.Record);

        mirror.OnNodeEvent(this, new WebSocketEventDto
        {
            Event = "PLATE-SOLVE-COMPLETED",
            Data = new Dictionary<string, object?>
            {
                ["Context"] = nameof(PlateSolveContext.Centering),
                ["OtaName"] = "OTA 1",
                ["Succeeded"] = true,
                ["ElapsedMs"] = 1234.5,
                ["DetectedStars"] = 500,
                ["MatchedStars"] = 44,
            },
        });

        solves.Count.ShouldBe(1);
        solves[0].Context.ShouldBe(PlateSolveContext.Centering);
        solves[0].OtaName.ShouldBe("OTA 1");
        solves[0].Succeeded.ShouldBeTrue();
        solves[0].Elapsed.ShouldBe(TimeSpan.FromMilliseconds(1234.5));
        solves[0].MatchedStars.ShouldBe(44);
        // No WCS crosses the wire, so the solution stays null rather than being half-invented.
        solves[0].Solution.ShouldBeNull();

        mirror.PlateSolveHistory.Length.ShouldBe(1);
    }

    [Fact]
    public async Task AnUnparseableEventBagIsIgnoredRatherThanCrashingTheStream()
    {
        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(RunningState())));
        await using var _mirror = mirror;

        // Missing Data, and an unknown event name: both are ordinary forward-compatibility cases (an
        // older client against a newer node), so neither may throw.
        mirror.OnNodeEvent(this, new WebSocketEventDto { Event = "FRAME-WRITTEN", Data = null });
        mirror.OnNodeEvent(this, new WebSocketEventDto { Event = "SOMETHING-NEW", Data = null });

        mirror.ExposureLog.ShouldBeEmpty();
        mirror.PlateSolveHistory.ShouldBeEmpty();
    }

    // -------------------------------------------------------------------------------------------
    // Client transport
    // -------------------------------------------------------------------------------------------

    [Fact]
    public async Task ClientSurfacesTheGatesOwn409WordingVerbatim()
    {
        // The node applies ProfileSwitchGate and answers 409 with its own explanation; a client that
        // invented its own message would drift from the GUI and TUI wording.
        const string gateMessage = "Cannot switch profile: 2 devices are connected (Mount, Camera)";
        var handler = new ScriptedHandler(_ => Json(ResponseEnvelope<string>.Fail(gateMessage, 409)));
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://rig.local:1888/") };
        var client = new TianWenNodeClient(http);

        var result = await client.SetActiveProfileAsync(Guid.NewGuid(), TestContext.Current.CancellationToken);

        result.IsSuccess.ShouldBeFalse();
        result.StatusCode.ShouldBe(409);
        result.Error.ShouldBe(gateMessage);
        handler.LastRequest.ShouldNotBeNull().Method.ShouldBe(HttpMethod.Put);
    }

    [Fact]
    public async Task ClientSeparatesNotFoundFromUnreachable()
    {
        var handler404 = new ScriptedHandler(_ => Json(ResponseEnvelope<string>.Fail("No active session", 404)));
        var client404 = new TianWenNodeClient(new HttpClient(handler404) { BaseAddress = new Uri("http://rig.local:1888/") });
        var notFound = await client404.GetSessionStateAsync(TestContext.Current.CancellationToken);
        notFound.IsSuccess.ShouldBeFalse();
        notFound.IsNotFound.ShouldBeTrue();

        var handlerDown = new ScriptedHandler(_ => throw new HttpRequestException("Connection refused"));
        var clientDown = new TianWenNodeClient(new HttpClient(handlerDown) { BaseAddress = new Uri("http://rig.local:1888/") });
        var down = await clientDown.GetSessionStateAsync(TestContext.Current.CancellationToken);
        down.IsSuccess.ShouldBeFalse();
        down.IsNotFound.ShouldBeFalse();
        down.StatusCode.ShouldBe(503);
    }

    [Fact]
    public async Task ClientPostsTargetsThroughTheSharedContract()
    {
        var handler = new ScriptedHandler(_ => Json(ResponseEnvelope<string>.Ok("Target 'M42' added (1 pending)")));
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://rig.local:1888/") };
        var client = new TianWenNodeClient(http);

        var result = await client.AddTargetAsync(new PendingTarget("M42", 5.588, -5.39, 30),
            TestContext.Current.CancellationToken);

        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldNotBeNull().ShouldContain("M42");
        var request = handler.LastRequest.ShouldNotBeNull();
        request.Method.ShouldBe(HttpMethod.Post);
        request.RequestUri.ShouldNotBeNull().AbsolutePath.ShouldBe("/api/v1/session/targets");
    }

    [Fact]
    public async Task ABodilessErrorResponseReportsTheHttpStatusInsteadOfThrowing()
    {
        // Kestrel's shape when an endpoint throws (exactly what the nina camera-info NaN bug produces).
        var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("", Encoding.UTF8, "application/json")
        });
        var client = new TianWenNodeClient(new HttpClient(handler) { BaseAddress = new Uri("http://rig.local:1888/") });

        var result = await client.GetSessionStateAsync(TestContext.Current.CancellationToken);

        result.IsSuccess.ShouldBeFalse();
        result.StatusCode.ShouldBe(500);
        result.Error.ShouldNotBeNull();
    }

    // -------------------------------------------------------------------------------------------
    // Server projection round-trip
    // -------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheServersOwnProjectionRoundTripsBackIntoAMirror()
    {
        // The tests above hand-build the DTO, which cannot catch a projection that serializes into
        // something no client can read -- exactly the failure mode of a `required` nullable under
        // WhenWritingNull (a healthy session with FailureReason = null produced JSON that threw on
        // read). So drive the REAL server-side projection over a session, push it through the wire
        // format, and require it to arrive intact.
        var session = Observing(Substitute.For<ISessionTelemetry>());

        var projected = SessionStateDto.FromSession(session);

        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(projected)));
        await using var _mirror = mirror;

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        mirror.LastError.ShouldBeNull();
        mirror.Phase.ShouldBe(SessionPhase.Observing);
        mirror.CurrentActivity.ShouldBe("Imaging M42");
        mirror.FailureReason.ShouldBeNull();
        mirror.TotalFramesWritten.ShouldBe(7);
        mirror.MountDisplayName.ShouldBe("Fake Mount (SkyWatcher)");
        mirror.MountState.RightAscension.ShouldBe(5.588, 1e-9);
        mirror.TelescopeDisplays.ShouldBe(session.TelescopeDisplays);
        mirror.CameraStates.Length.ShouldBe(1);
        mirror.CameraStates[0].FilterName.ShouldBe("L");
        mirror.Observations.Count.ShouldBe(1);
        mirror.ActiveObservation.ShouldNotBeNull().Target.Name.ShouldBe("M42");
    }

    [Fact(Timeout = 10_000)]
    public async Task ARigsPromptShowsOnItsViewAndItsAnswerReachesItsNode()
    {
        // The node holds a rig's prompt for the GUI that beats to it as present; nothing subscribed the mirror's, so it
        // was never shown and held the night (P5b part 5). Through the ONE wiring, it waits on the rig's view, and its
        // answer goes to the rig's node.
        var ct = TestContext.Current.CancellationToken;
        var prompt = new PendingPromptDto
        {
            Title = "Manual flat panel", Message = "Switch the panel on, then Continue.",
            ContinueLabel = "Continue", CancelLabel = "Cancel", RequiresPhysicalPresence = true,
        };
        var answered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (mirror, _) = BuildMirror(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                answered.TrySetResult(request.RequestUri?.PathAndQuery ?? "");
                return Json(ResponseEnvelope<string>.Ok("ok"));
            }
            return Json(ResponseEnvelope<SessionStateDto>.Ok(RunningState(pendingPrompt: prompt)));
        });
        await using var _mirror = mirror;
        var view = new LiveSessionState { ActiveSession = mirror };
        using var _prompts = LiveSessionPrompts.ShowOn(mirror, view, app: null);

        await mirror.PollOnceAsync(ct);

        var shown = view.PendingPrompt.ShouldNotBeNull();
        shown.Title.ShouldBe("Manual flat panel");
        shown.Respond(true);
        (await answered.Task.WaitAsync(ct)).ShouldBe("/api/v1/session/prompt/respond?proceed=true");
    }

    [Fact]
    public async Task ARigsViewFollowsTheRunItsNodeReports()
    {
        // Nothing on a rig's side sets the live view's running flag or its mode: they come from the node's run (P5b part
        // 4). A session's run is running; a flat run is not (a local one leaves the flag false too) but puts the view in
        // its mode; and the mode stays once the flat run has ended, until the panel is closed, as a local one does.
        var run = (NodeRunKind?)NodeRunKind.Session;
        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(RunningState(run: run))));
        await using var _mirror = mirror;
        var view = new LiveSessionState { ActiveSession = mirror };

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);
        view.PollSession();
        (view.IsRunning, view.Mode).ShouldBe((true, LiveSessionMode.Preview));

        run = NodeRunKind.Flats;
        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);
        view.PollSession();
        (view.IsRunning, view.Mode).ShouldBe((false, LiveSessionMode.Flats));

        run = null;
        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);
        view.PollSession();
        (view.IsRunning, view.Mode).ShouldBe((false, LiveSessionMode.Flats));
    }

    [Fact]
    public void AnInProcessSessionReportsNoRunSoItsHostKeepsTheFlags()
    {
        // An in-process session's bootstrapper owns the running flag (it raises it before the session exists, to refuse a
        // second start); a poll must never lower it underneath.
        var session = Observing(Substitute.For<ISessionTelemetry>());
        session.Run.Returns((ReportedRun?)null);
        var view = new LiveSessionState { ActiveSession = session, IsRunning = true };

        view.PollSession();

        view.IsRunning.ShouldBeTrue();
    }

    [Fact]
    public async Task EveryFieldATabReadsCrossesWhole()
    {
        // What the mirror used to lose (P5b part 3): the observation rebuilt from its name with a guessed one-filter plan,
        // the mount without its J2000 position, altitude and axis angle, frame metrics without what they were measured at,
        // guide stats without the last step, and the settle, the star profile and the calibration as constant nulls.
        var session = Observing(Substitute.For<ISessionTelemetry>());
        var observation = new ScheduledObservation(new Target(5.588, -5.391, "M42", CatalogIndex.M042),
            new DateTimeOffset(2026, 7, 26, 19, 45, 0, TimeSpan.Zero), TimeSpan.FromHours(1), AcrossMeridian: false,
            FilterPlan: [new FilterExposure(0, TimeSpan.FromSeconds(20), 2), new FilterExposure(1, TimeSpan.FromSeconds(30), 3)],
            Gain: 120, Offset: 10, Priority: ObservationPriority.High);
        session.Observations.Returns(new ScheduledObservationTree([observation]));
        session.MountState.Returns(new MountState(5.6, -5.4, -0.75, PointingState.Normal, false, true,
            RaJ2000: 5.588, DecJ2000: -5.391, Altitude: 41.5, PrimaryAxisAngleDeg: 101.25));
        session.LastFrameMetrics.Returns([new FrameMetrics(412, 3.1f, 2.4f, TimeSpan.FromSeconds(30), 120, FilterPosition: 1)]);
        session.LastGuideStats.Returns(GuideStats.FromRms(0.8, 0.5, 0.6, 1.9, 2.1,
            lastRaErr: 0.25, lastDecErr: -0.125, lastRaPulseMs: 140, lastDecPulseMs: -60));
        session.GuiderSettleProgress.Returns(SettleProgress.Of(done: false, distance: 0.75, settlePx: 0.5, time: 3, settleTime: 10,
            status: 0, error: null, starLocked: true));
        session.GuideStarProfile.Returns(([0.1f, 0.9f, 0.2f], [0.15f, 0.85f, 0.25f]));
        var overlay = new CalibrationOverlayData(new CalibrationStep(100, 200), new CalibrationStep(110, 190),
            [new CalibrationStep(120, 200), new CalibrationStep(140, 201)], [new CalibrationStep(110, 170)],
            PixelScaleArcsec: 2.4, CameraAngleRad: 0.5, RaRateArcsecPerSec: 7.5, DecRateArcsecPerSec: 7.4,
            BacklashClearingStepsRa: 0, BacklashClearingStepsDec: 3);
        session.CalibrationOverlay.Returns(overlay);

        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(SessionStateDto.FromSession(session))));
        await using var _mirror = mirror;
        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        mirror.LastError.ShouldBeNull();
        var active = mirror.ActiveObservation.ShouldNotBeNull();
        active.Target.CatalogIndex.ShouldBe(CatalogIndex.M042);
        (active.Gain, active.Offset, active.Priority).ShouldBe(((int?)120, (int?)10, ObservationPriority.High));
        active.FilterPlan.ShouldBe(observation.FilterPlan);
        var mount = mirror.MountState;
        (mount.RaJ2000, mount.DecJ2000, mount.Altitude, mount.PrimaryAxisAngleDeg).ShouldBe((5.588, -5.391, 41.5, 101.25));
        mirror.LastFrameMetrics.ShouldHaveSingleItem().ShouldBe(new FrameMetrics(412, 3.1f, 2.4f, TimeSpan.FromSeconds(30), 120, 1));
        var stats = mirror.LastGuideStats.ShouldNotBeNull();
        (stats.LastRaErr, stats.LastDecErr, stats.LastRaPulseMs, stats.LastDecPulseMs).ShouldBe(((double?)0.25, (double?)-0.125, (double?)140, (double?)-60));
        var settle = mirror.GuiderSettleProgress.ShouldNotBeNull();
        (settle.Done, settle.Distance, settle.SettlePx, settle.Time, settle.SettleTime, settle.StarLocked).ShouldBe((false, 0.75, 0.5, 3.0, 10.0, true));
        var profile = mirror.GuideStarProfile.ShouldNotBeNull();
        profile.H.ShouldBe([0.1f, 0.9f, 0.2f]);
        profile.V.ShouldBe([0.15f, 0.85f, 0.25f]);
        var calibration = mirror.CalibrationOverlay.ShouldNotBeNull();
        calibration.RaSteps.ShouldBe(overlay.RaSteps);
        calibration.DecSteps.ShouldBe(overlay.DecSteps);
        (calibration.RaOrigin, calibration.DecOrigin, calibration.PixelScaleArcsec, calibration.CameraAngleRad, calibration.BacklashClearingStepsDec)
            .ShouldBe((overlay.RaOrigin, overlay.DecOrigin, 2.4, 0.5, 3));
    }

    [Fact]
    public async Task AnExposureStartIsMeasuredOnTheNodesClock()
    {
        // A countdown subtracts the exposure's start from the viewer's clock, but the start is on the node's. A node ten
        // minutes behind this computer reports an exposure it started a minute ago by its own clock: the mirror shows it
        // started a minute ago by this one's (the fake clock BuildMirror gives it reads 20:00).
        var nodeNow = new DateTimeOffset(2026, 7, 26, 19, 50, 0, TimeSpan.Zero);
        var session = Observing(Substitute.For<ISessionTelemetry>());
        session.CameraStates.Returns([new CameraExposureState(0, nodeNow - TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(120), 7, "L", 980,
            CameraState.Exposing, 15.0, false)]);

        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(SessionStateDto.FromSession(session, nodeNow: nodeNow))));
        await using var _mirror = mirror;
        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        mirror.CameraStates.ShouldHaveSingleItem().ExposureStart.ShouldBe(new DateTimeOffset(2026, 7, 26, 19, 59, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task ANodeOnThisComputersClockIsNotMovedByARoundTripThatWasSlowOneWay()
    {
        // #1569. The offset is NTP's: the node's stamp against the middle of the round trip. A request that waited (a busy
        // machine's thread pool) and an answer that did not put the stamp after the middle, so a node on this very clock
        // read as 300 ms ahead and its exposure's start was moved 300 ms back: across a second's edge in the parity
        // test, whose node and mirror share the system clock. Half the round trip is the most that sample can be wrong
        // by, so an offset no larger than that is not told from zero, and is not applied.
        var started = new DateTimeOffset(2026, 7, 26, 19, 59, 30, TimeSpan.Zero);
        var session = Observing(Substitute.For<ISessionTelemetry>());
        session.CameraStates.Returns([new CameraExposureState(0, started, TimeSpan.FromSeconds(120), 7, "L", 980,
            CameraState.Exposing, 15.0, false)]);
        FakeTimeProviderWrapper? clock = null;
        var (mirror, _, mirrorsClock) = BuildMirrorWithClock(_ =>
        {
            // The request's leg takes 600 ms; the node, on the same clock, stamps its answer, which arrives at once.
            var shared = clock.ShouldNotBeNull();
            shared.Advance(TimeSpan.FromMilliseconds(600));
            return Json(ResponseEnvelope<SessionStateDto>.Ok(SessionStateDto.FromSession(session, nodeNow: shared.GetUtcNow())));
        });
        clock = mirrorsClock;
        await using var _mirror = mirror;

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        mirror.CameraStates.ShouldHaveSingleItem().ExposureStart.ShouldBe(started);
    }

    [Theory]
    [InlineData(1)]      // just past half the round trip
    [InlineData(-1000)]  // a node a second behind at the middle
    public async Task AnOffsetLargerThanHalfItsRoundTripIsStillApplied(int nodeAheadOfTheHalfMs)
    {
        // The other side of the same edge: past half the round trip the two clocks do differ, and the start is moved by
        // what was measured, the sample's error with it (which is the estimate's, and was always there).
        var started = new DateTimeOffset(2026, 7, 26, 19, 59, 30, TimeSpan.Zero);
        var session = Observing(Substitute.For<ISessionTelemetry>());
        session.CameraStates.Returns([new CameraExposureState(0, started, TimeSpan.FromSeconds(120), 7, "L", 980,
            CameraState.Exposing, 15.0, false)]);
        FakeTimeProviderWrapper? clock = null;
        var (mirror, _, mirrorsClock) = BuildMirrorWithClock(_ =>
        {
            // A round trip of 600 ms, all of it the request's leg, and a node whose clock reads the given amount past
            // (or short of) what a clock on the same time would: so it reads 300 ms more than that ahead of the middle.
            var shared = clock.ShouldNotBeNull();
            shared.Advance(TimeSpan.FromMilliseconds(600));
            var nodeNow = shared.GetUtcNow() + TimeSpan.FromMilliseconds(nodeAheadOfTheHalfMs);
            return Json(ResponseEnvelope<SessionStateDto>.Ok(SessionStateDto.FromSession(session, nodeNow: nodeNow)));
        });
        clock = mirrorsClock;
        await using var _mirror = mirror;

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        var measured = TimeSpan.FromMilliseconds(300 + nodeAheadOfTheHalfMs);
        mirror.CameraStates.ShouldHaveSingleItem().ExposureStart.ShouldBe(started - measured);
    }

    [Fact]
    public async Task ACameraThatHasNotStartedAnExposureIsNotShiftedByTheClockSkew()
    {
        // A camera reports DateTimeOffset.MinValue until its first exposure (the whole of Cooling and rough focus). A node
        // ten minutes AHEAD of this computer makes the skew negative, and MinValue plus a negative span throws, on the
        // render thread of every window that attaches to a running session: the successor P7 starts died the same way
        // (found live, 2026-09-29). An exposure that never started has no start to move.
        var nodeNow = new DateTimeOffset(2026, 7, 26, 20, 10, 0, TimeSpan.Zero);
        var session = Observing(Substitute.For<ISessionTelemetry>());
        session.CameraStates.Returns([new CameraExposureState(0, default, TimeSpan.FromSeconds(120), 0, "L", 980,
            CameraState.Idle, 15.0, false)]);

        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(SessionStateDto.FromSession(session, nodeNow: nodeNow))));
        await using var _mirror = mirror;
        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        mirror.CameraStates.ShouldHaveSingleItem().ExposureStart.ShouldBe(default);
    }

    [Fact]
    public async Task AnUnknownNumberCrossesAsNullAndReadsBackAsNaN()
    {
        // NaN is "not known" throughout the domain. On the native wire it is null, never 0: as 0, a pre-poll mount read
        // as RA 0, Dec 0 and a mirror snapped its reticle there, and a focuser with no thermometer read 0.0 C (P5b part 2).
        var session = Observing(Substitute.For<ISessionTelemetry>());
        session.MountState.Returns(new MountState(double.NaN, double.NaN, double.NaN, PointingState.Unknown, false, false));
        session.CameraStates.Returns([new CameraExposureState(0, DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(60), 0, "L", 0,
            CameraState.Idle, FocuserTemperature: double.NaN)]);
        session.LastFrameMetrics.Returns([new FrameMetrics(0, float.NaN, float.NaN, TimeSpan.Zero, 0, FilterPosition: -1)]);

        var projected = SessionStateDto.FromSession(session);
        var mount = projected.Mount.ShouldNotBeNull();
        (mount.RightAscension, mount.Declination, mount.HourAngle).ShouldBe(((double?)null, (double?)null, (double?)null));
        projected.Cameras.ShouldHaveSingleItem().FocuserTemperature.ShouldBeNull();

        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(projected)));
        await using var _mirror = mirror;
        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        mirror.LastError.ShouldBeNull();
        double.IsNaN(mirror.MountState.RightAscension).ShouldBeTrue("an unpolled mount is not at RA 0");
        double.IsNaN(mirror.MountState.Declination).ShouldBeTrue();
        double.IsNaN(mirror.CameraStates.ShouldHaveSingleItem().FocuserTemperature).ShouldBeTrue("no thermometer is not 0 C");
        float.IsNaN(mirror.LastFrameMetrics.ShouldHaveSingleItem().MedianHfd).ShouldBeTrue("an unmeasured frame has no HFD");
    }

    [Fact]
    public async Task ASessionBeforeItsFirstFrameRoundTripsBackIntoAMirror()
    {
        // A session publishes a DEFAULT camera state for every camera from the start of its run until each
        // camera's first frame, and again once it leaves Observing, so its filter name is null all through
        // initialisation, cooling and focus. A required filter name failed the whole read for all of that: no
        // client could read a session's state before its first frame.
        var session = Observing(Substitute.For<ISessionTelemetry>());
        session.Phase.Returns(SessionPhase.Cooling);
        session.CameraStates.Returns([default(CameraExposureState)]);

        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(SessionStateDto.FromSession(session))));
        await using var _mirror = mirror;

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        mirror.LastError.ShouldBeNull();
        mirror.Phase.ShouldBe(SessionPhase.Cooling);
        mirror.CameraStates.ShouldHaveSingleItem().FilterName.ShouldBeNull();
    }

    /// <summary>
    /// Makes <paramref name="session"/> an observing session with one OTA that the node's state projection
    /// (<see cref="SessionStateDto.FromSession"/>) serves as it would a real one: every member it reads is
    /// answered, the optional ones left unset. Shared with the functional tests, whose node serves a substitute.
    /// </summary>
    internal static T Observing<T>(T session) where T : ISessionTelemetry
    {
        session.Phase.Returns(SessionPhase.Observing);
        session.CurrentActivity.Returns("Imaging M42");
        session.FailureReason.Returns((string?)null);        // the field that broke it
        session.TotalFramesWritten.Returns(7);
        session.TotalExposureTime.Returns(TimeSpan.FromMinutes(14));
        session.CurrentObservationIndex.Returns(0);
        session.LastFramePath.Returns((string?)null);        // another optional left unset
        session.MountDisplayName.Returns("Fake Mount (SkyWatcher)");
        session.MountState.Returns(new MountState(5.588, -5.39, -0.75, PointingState.Normal, false, true));
        session.TelescopeDisplays.Returns(
            [new TelescopeDisplayInfo("Fake Camera 1 (IMX294C)", HasFocuser: true, HasFilterWheel: false)]);
        session.CameraStates.Returns(
            [new CameraExposureState(0, new DateTimeOffset(2026, 7, 26, 20, 0, 0, TimeSpan.Zero),
                TimeSpan.FromSeconds(120), 7, "L", 980, CameraState.Exposing, 15.0, false)]);
        session.LastFrameMetrics.Returns([new FrameMetrics(412, 3.1f, 2.4f, TimeSpan.FromSeconds(120), 100, FilterPosition: -1)]);
        session.Observations.Returns(new ScheduledObservationTree(
            [new ScheduledObservation(new Target(5.588, -5.39, "M42", null),
                new DateTimeOffset(2026, 7, 26, 19, 45, 0, TimeSpan.Zero), TimeSpan.FromHours(1),
                AcrossMeridian: false, FilterPlan: [], Gain: null, Offset: null)]));
        session.PhaseTimeline.Returns(
            [new PhaseTimestamp(SessionPhase.Observing, new DateTimeOffset(2026, 7, 26, 19, 45, 0, TimeSpan.Zero))]);
        session.GuideSamples.Returns([]);
        session.GuiderState.Returns("Guiding");
        session.GuideExposure.Returns(TimeSpan.FromSeconds(2.5));
        return session;
    }

    [Fact]
    public async Task TheMountLimitVerdictSurvivesTheRoundTripAndAnOlderNodeReadsAsClear()
    {
        var verdict = new MountLimitVerdict(MountLimitKind.Meridian, MountLimitResponse.Park, 12.5, MountLimitBasis.HourAngle);
        var session = Substitute.For<ISessionTelemetry>();
        session.Phase.Returns(SessionPhase.Observing);
        session.MountDisplayName.Returns("Fake Mount");
        session.MountLimitVerdict.Returns(verdict);
        session.MountState.Returns(new MountState(5.5, -5.0, 0.75, PointingState.ThroughThePole, false, false));
        session.TelescopeDisplays.Returns([]);
        session.CameraStates.Returns([]);
        session.LastFrameMetrics.Returns([]);
        session.Observations.Returns(new ScheduledObservationTree([]));
        session.PhaseTimeline.Returns([]);
        session.GuideSamples.Returns([]);

        var projected = SessionStateDto.FromSession(session, pendingPrompt: null, lastNotification: null);
        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(projected)));
        await using var _mirror = mirror;
        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        mirror.MountLimitVerdict.ShouldBe(verdict, "the Home board renders a remote rig's limit from this");

        // A node that predates the field sends no MountLimit at all -- the same as no snapshot yet: Clear,
        // not an error, so an older server and a newer GUI keep talking.
        var (fresh, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(projected)));
        await using var _fresh = fresh;
        fresh.MountLimitVerdict.ShouldBe(MountLimitVerdict.Clear);
    }

    [Fact]
    public void AnUnknownExceededByCrossesAsNullAndReadsBackAsNaN()
    {
        // Wire-safe (a NaN reaching the writer is a bodiless 500) and never a real-looking 0 margin.
        var dto = MountLimitDto.FromVerdict(new MountLimitVerdict(MountLimitKind.Horizon, MountLimitResponse.Warn, double.NaN));

        dto.ExceededBy.ShouldBeNull();
        double.IsNaN(dto.ToVerdict().ExceededBy).ShouldBeTrue();
    }

    [Fact]
    public void AMountThatCannotBeStoppedSaysSoOnTheOtherSideOfTheWireToo()
    {
        // #1483: a window watching another node's rig builds its sentence from this verdict, so the flag has to cross.
        var verdict = new MountLimitVerdict(MountLimitKind.Meridian, MountLimitResponse.Warn, 3.0, Latched: true) { MountCannotBeStopped = true };

        var back = MountLimitDto.FromVerdict(verdict).ToVerdict();

        back.ShouldBe(verdict);
        back.Describe().ShouldContain("still turning");
        MountLimitDto.FromVerdict(MountLimitVerdict.Clear).MountCannotBeStopped.ShouldBeFalse();
    }

    [Fact]
    public void AMountAtRestPastItsLimitReadsAsThatOnTheOtherSideOfTheWireToo()
    {
        var verdict = new MountLimitVerdict(MountLimitKind.Meridian, MountLimitResponse.Warn, 3.0, Latched: true) { MountDoesNotTrack = true };

        MountLimitDto.FromVerdict(verdict).ToVerdict().ShouldBe(verdict);
        MountLimitDto.FromVerdict(MountLimitVerdict.Clear).MountDoesNotTrack.ShouldBeFalse();
    }

    [Fact]
    public async Task TheFlipInstantAndTheLastNoteSurviveTheRoundTrip()
    {
        var flipDue = new DateTimeOffset(2026, 7, 26, 23, 12, 0, TimeSpan.Zero);
        var session = Substitute.For<ISessionTelemetry>();
        session.Phase.Returns(SessionPhase.Observing);
        session.MountDisplayName.Returns("Fake Mount");
        session.MeridianFlipUtc.Returns(flipDue);
        session.MountState.Returns(new MountState(5.5, -5.0, -0.75, PointingState.Normal, false, true));
        session.TelescopeDisplays.Returns([]);
        session.CameraStates.Returns([]);
        session.LastFrameMetrics.Returns([]);
        session.Observations.Returns(new ScheduledObservationTree([]));
        session.PhaseTimeline.Returns([]);
        session.GuideSamples.Returns([]);

        var note = new NotificationDto
        {
            Severity = "Warning",
            Message = "Guide star lost, recovering",
            TimestampUtc = new DateTimeOffset(2026, 7, 26, 22, 55, 0, TimeSpan.Zero),
        };

        var projected = SessionStateDto.FromSession(session, pendingPrompt: null, lastNotification: note);

        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(projected)));
        await using var _mirror = mirror;

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        // An INSTANT, unchanged by however long the poll took to arrive -- which is the whole reason a
        // countdown is not what crosses the wire.
        mirror.MeridianFlipUtc.ShouldBe(flipDue);

        // The note rides on the state poll, so a board of six rigs costs no extra request per rig.
        mirror.LastNotification.ShouldNotBeNull().Message.ShouldBe("Guide star lost, recovering");
        mirror.LastNotification.ShouldNotBeNull().Severity.ShouldBe("Warning");
    }

    [Fact]
    public async Task TheFrameEstimateCrossesSoProgressHasOnePathLocallyAndRemotely()
    {
        var session = Substitute.For<ISessionTelemetry>();
        session.Phase.Returns(SessionPhase.Observing);
        session.MountDisplayName.Returns("Fake Mount");
        session.CurrentObservationIndex.Returns(0);
        session.MountState.Returns(new MountState(5.5, -5.0, -0.75, PointingState.Normal, false, true));
        session.TelescopeDisplays.Returns([]);
        session.CameraStates.Returns([]);
        session.LastFrameMetrics.Returns([]);
        session.PhaseTimeline.Returns([]);
        session.GuideSamples.Returns([]);
        // A ladder with UNEQUAL sub-exposures, so the estimate depends on weighting each entry by its
        // frame count and not on a plain average: one cycle is 3 x (50 + 10) + 1 x (110 + 10) = 300 s for
        // 4 frames, i.e. 75 s a frame, so a 1 h slot holds 48. An unweighted mean of the two entries
        // would give 90 s a frame and 40 -- a different number, which is what makes this worth asserting.
        session.Observations.Returns(new ScheduledObservationTree(
            [new ScheduledObservation(new Target(5.588, -5.39, "M42", null),
                new DateTimeOffset(2026, 7, 26, 19, 45, 0, TimeSpan.Zero), TimeSpan.FromHours(1),
                AcrossMeridian: false,
                FilterPlan:
                [
                    new FilterExposure(0, TimeSpan.FromSeconds(50), 3),
                    new FilterExposure(1, TimeSpan.FromSeconds(110), 1),
                ],
                Gain: null, Offset: null)]));

        var projected = SessionStateDto.FromSession(session);
        projected.Observations[0].PlannedFrameCount.ShouldBe(48);

        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(projected)));
        await using var _mirror = mirror;

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        // PlannedFrameCount answers the same on the mirror as on the session, which is what lets the home
        // card's progress row read one property instead of branching on local-vs-remote. The per-filter
        // breakdown does not cross, so the mirror rebuilds a single entry by INVERTING the estimate --
        // collapsing the ladder to its first entry's 50 s subs instead would answer 60, not 48.
        mirror.ActiveObservation.ShouldNotBeNull().PlannedFrameCount.ShouldBe(48);
    }

    // -------------------------------------------------------------------------------------------
    // Event-stream URI derivation
    // -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("http://rig.local:1888/", "ws://rig.local:1888/api/v1/events")]
    [InlineData("http://192.168.1.50:1888", "ws://192.168.1.50:1888/api/v1/events")]
    [InlineData("https://rig.local:1888/", "wss://rig.local:1888/api/v1/events")]
    public void EventUriIsDerivedFromTheNodeRoot(string baseAddress, string expected) =>
        TianWenEventStream.BuildEventUri(new Uri(baseAddress)).ToString().ShouldBe(expected);

    // -------------------------------------------------------------------------------------------
    // Last contact -- the live source for "offline, last seen ..."
    // -------------------------------------------------------------------------------------------

    [Fact]
    public async Task ANodeThatHasNeverAnsweredHasNoLastContact()
    {
        var (mirror, _) = BuildMirror(_ => throw new HttpRequestException("Connection refused"));
        await using var _mirror = mirror;

        mirror.LastContactUtc.ShouldBeNull("nothing has been asked yet");

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        mirror.IsNodeReachable.ShouldBeFalse();
        mirror.LastContactUtc.ShouldBeNull("a refused connection is not a sighting");
    }

    [Fact]
    public async Task AnAnsweredPollStampsLastContact()
    {
        var (mirror, _, clock) = BuildMirrorWithClock(
            _ => Json(ResponseEnvelope<SessionStateDto>.Ok(RunningState())));
        await using var _mirror = mirror;

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        mirror.LastContactUtc.ShouldBe(clock.GetUtcNow());
    }

    [Fact]
    public async Task AnIdleNodeStillCountsAsSeen()
    {
        // 404 = "no active session", which is the node answering. Treating it as unseen would make an
        // idle rig look progressively more dead the longer it sat there waiting for dark.
        var (mirror, _, clock) = BuildMirrorWithClock(
            _ => Json(ResponseEnvelope<SessionStateDto>.Fail("No active session", 404), HttpStatusCode.NotFound));
        await using var _mirror = mirror;

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        mirror.IsNodeReachable.ShouldBeTrue();
        mirror.HasSession.ShouldBeFalse();
        mirror.LastContactUtc.ShouldBe(clock.GetUtcNow());
    }

    // -------------------------------------------------------------------------------------------
    // Request budgets
    // -------------------------------------------------------------------------------------------

    /// <summary>A node that accepts the request and then never answers -- the powered-off-rig case, which
    /// black-holes packets rather than refusing the connection, so the caller waits out its budget.</summary>
    private sealed class StallingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable: the delay above only ends by cancellation");
        }
    }

    [Fact]
    public async Task ARequestThatRunsOutOfBudgetIsReportedRatherThanThrown()
    {
        // The budget genuinely elapses here rather than being simulated by throwing an
        // OperationCanceledException: only a real expiry leaves the LINKED token cancelled while the
        // caller's is not, and that difference is the whole point. Guard the catch on the linked token
        // instead of the caller's and this rethrows -- whereupon the poll loop's own OCE handler breaks
        // the loop, so one quiet tick would stop the mirror for the rest of the night. (Verified by
        // making exactly that change and watching this test go red; the simulated version did not
        // notice.) Budgets are shortened so the wait is milliseconds.
        var timeouts = NodeTimeouts.Default with { StatePoll = TimeSpan.FromMilliseconds(80) };
        using var http = new HttpClient(new StallingHandler()) { BaseAddress = new Uri("http://rig.local:1888/") };
        var client = new TianWenNodeClient(http, timeouts);
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 7, 26, 20, 0, 0, TimeSpan.Zero));
        var events = new TianWenEventStream(http.BaseAddress, clock, NullLogger.Instance);
        await using var mirror = new RemoteSessionMirror(client, events, clock, NullLogger.Instance);

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        mirror.IsNodeReachable.ShouldBeFalse();
        mirror.LastContactUtc.ShouldBeNull();
        mirror.LastError.ShouldNotBeNull()
            .ShouldBe("No answer within 0.1s", "the budget, named -- OperationCanceledException's own " +
                "message is 'The operation was canceled', which tells a user nothing surfaced verbatim");
    }

    [Fact]
    public async Task CallerCancellationStillUnwindsInsteadOfLookingLikeADeadRig()
    {
        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(RunningState())));
        await using var _mirror = mirror;

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => mirror.PollOnceAsync(cancelled.Token));
        mirror.IsNodeReachable.ShouldBeFalse("shutting down is not evidence about the rig");
    }

    [Fact]
    public async Task APreviewThatRunsOutOfBudgetFailsThatFrameOnly()
    {
        // The preview path carries its own copy of the caller-vs-budget guard, and a copied guard is
        // where drift happens. Its budget is the generous one: previews are opt-in and non-critical, so
        // a missed frame is a skipped update, not an offline rig.
        var handler = new ScriptedHandler(_ => throw new OperationCanceledException());
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://rig.local:1888/") };
        var client = new TianWenNodeClient(http);

        var result = await client.GetPreviewAsync(
            otaIndex: 0, quality: null, scale: null, ifNotFrameNumber: null, TestContext.Current.CancellationToken);

        result.HasImage.ShouldBeFalse();
        result.Error.ShouldBe("No answer within 30s");
    }

    [Fact]
    public async Task AnUnreachableNodeLeavesTheEarlierSightingStanding()
    {
        // The point of the whole field: a rig that dies mid-watch must report when it was last alive,
        // not "just now" (which a naive stamp-every-poll would give) and not "never".
        var reachable = true;
        var (mirror, _, clock) = BuildMirrorWithClock(_ => reachable
            ? Json(ResponseEnvelope<SessionStateDto>.Ok(RunningState()))
            : throw new HttpRequestException("Connection refused"));
        await using var _mirror = mirror;

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);
        var seenAt = mirror.LastContactUtc.ShouldNotBeNull();

        reachable = false;
        clock.Advance(TimeSpan.FromHours(3));
        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        mirror.IsNodeReachable.ShouldBeFalse();
        mirror.LastContactUtc.ShouldBe(seenAt, "the sighting is when it last answered, not when we last asked");
    }

    // -------------------------------------------------------------------------------------------
    // What a mirror keeps of a node has a length, whatever the node goes on sending
    // -------------------------------------------------------------------------------------------

    [Fact]
    public async Task ALongNoteIsCutAndIsOneNoteHoweverOftenItIsRead()
    {
        var (mirror, _) = BuildMirror(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        await using var _mirror = mirror;
        NotificationDto Note() => new NotificationDto
        {
            Severity = "Info",
            Message = new string('n', 100_000),
            TimestampUtc = new DateTimeOffset(2026, 7, 26, 20, 0, 0, TimeSpan.Zero),
        };

        mirror.MergeNotes([Note()]).ShouldBeTrue();
        mirror.MergeNotes([Note()]).ShouldBeFalse("the same note, read again");

        mirror.Notes.ShouldHaveSingleItem().Message.Length.ShouldBe(RemoteSessionMirror.MaxNoteLength);
    }

    [Fact]
    public void AHistoryIsContinuedUpToALength()
    {
        var session = Guid.NewGuid();
        var sample = new CoolingSample(new DateTimeOffset(2026, 7, 26, 20, 0, 0, TimeSpan.Zero), 0, 20, -10, 50);
        SessionStateDto After(int held) => SessionStateDto.FromSession(HoldingCooling(held + 1), sessionId: session,
            cursor: new SessionStateCursor(session, ExposureLog: 0, FocusHistory: 0, CoolingSamples: held, PhaseTimeline: 0, GuideSteps: 0));
        ISessionTelemetry HoldingCooling(int count)
        {
            var telemetry = Observing(Substitute.For<ISessionTelemetry>());
            telemetry.CoolingSamples.Returns([.. Enumerable.Repeat(sample, count)]);
            return telemetry;
        }
        RemoteSessionMirror.Histories Held(int count) => RemoteSessionMirror.Histories.None with
        {
            SessionId = session,
            CoolingSamples = [.. Enumerable.Repeat(sample, count)],
        };

        var continued = RemoteSessionMirror.Histories.Continue(Held(3), After(3));
        continued.CoolingSamples.Length.ShouldBe(4);
        continued.SessionId.ShouldBe(session);

        // One entry more than a history is continued to: the part sent is kept, and the next poll asks for everything.
        const int most = RemoteSessionMirror.Histories.MostEntries;
        var beyond = RemoteSessionMirror.Histories.Continue(Held(most), After(most));
        beyond.CoolingSamples.Length.ShouldBe(1);
        beyond.Cursor.ShouldBeNull();
    }

    [Fact]
    public async Task ANodesFrameTokensAreKeptForSoManySources()
    {
        // Another name each time, as no rig has telescopes.
        var polls = 0;
        var (mirror, _) = BuildMirror(_ => Json(ResponseEnvelope<SessionStateDto>.Ok(RunningState(
            frames: [.. Enumerable.Range(1000 * polls++, 1000).Select(static i => new FrameAvailableDto { Source = $"ota/{i}", Number = 1 })]))));
        await using var _mirror = mirror;

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);
        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        mirror.SourcesKnown.ShouldBe(RemoteSessionMirror.MostSources);
    }

    /// <summary>
    /// The frames of a node's telescopes together are held up to a length: the first two here, whose samples are that many, and
    /// none of the third. The two go on being asked for, wherever the one that is left out stands among them.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(0)]
    public async Task TheFramesOfANodesTelescopesAreHeldUpToALength(int leftOut)
    {
        var asked = new List<string>();
        var first = true;
        var frame = FrameWireBytes.Saying(static _ => { });
        HttpResponseMessage Answer(HttpRequestMessage request)
        {
            var path = request.RequestUri.ShouldNotBeNull().AbsolutePath;
            if (!path.Contains("/frames/"))
            {
                return Json(ResponseEnvelope<SessionStateDto>.Ok(RunningState(otaCount: 3)));
            }
            asked.Add(path);
            // The one left out has no frame yet when the others have.
            return first && path == Latest(leftOut)
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(frame) };
        }
        var http = new HttpClient(new ScriptedHandler(Answer)) { BaseAddress = new Uri("http://rig.local:1888/") };
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 7, 26, 20, 0, 0, TimeSpan.Zero));
        await using var mirror = new RemoteSessionMirror(new TianWenNodeClient(http), new TianWenEventStream(http.BaseAddress, clock, NullLogger.Instance), clock, NullLogger.Instance)
        {
            Previews = new PreviewOptions(IncludeOtas: true, IncludeGuider: false),
            MostPreviewSamples = 2 * 8 * 8,
        };

        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);
        first = false;
        asked.Clear();
        await mirror.PollOnceAsync(TestContext.Current.CancellationToken);

        int[] others = [.. Enumerable.Range(0, 3).Where(i => i != leftOut)];
        asked.ShouldBe(others.Select(Latest));
        mirror.LastCapturedImages.Select(static image => image is not null).ShouldBe(Enumerable.Range(0, 3).Select(i => i != leftOut));

        static string Latest(int telescope) => $"/api/v1/frames/ota/{telescope}/latest";
    }
}

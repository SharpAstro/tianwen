using NSubstitute;
using Shouldly;
using System;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// How a run opens a device again whose connection is gone (<c>Session.Connections.cs</c>), and what it looks at before it goes on with it. In the imaging loop:
/// <c>SessionImagingTests</c>, "LostConnection".
/// </summary>
[Collection("Session")]
public class SessionLostConnectionTests(ITestOutputHelper output)
{
    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);

    /// <summary>The device's cable was out, and is in again by the time anybody asks: what it <paramref name="forgets"/> shows as it is opened.</summary>
    private static void UnplugForAMoment(FakeDeviceDriverBase device, Func<CancellationToken, ValueTask>? forgets = null)
    {
        device.Unplug();
        device.OpenedAgain = forgets;
        device.PlugIn();
    }

    /// <summary>
    /// A try to open a device can take half a minute, and the loops ask a camera ten times a second. Each try used to count a fault, so that one cable that was out
    /// for a minute ended the night.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ADeviceThatStaysAwayIsTriedEveryTenSecondsAndIsOneFault()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct);
        var mount = (FakeMountDriver)ctx.Mount;
        mount.Unplug();

        for (var second = 0; second < 60; second++)
        {
            (await ctx.Session.PollDriverReadOrNullAsync(mount, mount.IsTrackingAsync, ct)).ShouldBeNull();
            await ctx.TimeProvider.SleepAsync(OneSecond, ct);
        }
        mount.Openings.ShouldBe((6, 0));
        ctx.Session.GetFaultCount(mount).ShouldBe(1);

        mount.PlugIn();
        (await ctx.Session.PollDriverReadOrNullAsync(mount, mount.IsTrackingAsync, ct)).ShouldNotBeNull("the poll that opens it is answered at once");
        mount.Openings.ShouldBe((7, 1));

        mount.Unplug();
        (await ctx.Session.PollDriverReadOrNullAsync(mount, mount.IsTrackingAsync, ct)).ShouldBeNull();
        ctx.Session.GetFaultCount(mount).ShouldBe(2, "another loss is another fault: a cable that keeps falling out ends the run");
    }

    /// <summary>Between two tries somebody else may open a device: the hub for a person, or the run itself, which waits for its guider in a way of its own.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ADeviceThatSomebodyElseOpenedIsUsedAtOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct);
        ctx.Camera.Unplug();
        await ctx.Session.OpenAgainAsync(ctx.Camera, ct);
        ctx.Camera.PlugIn();
        await ctx.Camera.ConnectAsync(ct);

        await Should.NotThrowAsync(async () => await ctx.Session.ResilientInvokeAsync(
            ctx.Camera, c => ctx.Camera.SetCoolerOnAsync(true, c), ResilientCallOptions.NonIdempotentAction, ct));
        ctx.Camera.Openings.ShouldBe((2, 1));
    }

    /// <summary>A resilient call has the device opened before it asks, as a poll has, and what it asks is answered.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ACallOfTheRunOpensTheDeviceItIsMadeOn()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct);
        UnplugForAMoment(ctx.Camera);

        await ctx.Session.ResilientInvokeAsync(ctx.Camera, c => ctx.Camera.SetCoolerOnAsync(true, c), ResilientCallOptions.NonIdempotentAction, ct);

        ctx.Camera.Openings.ShouldBe((1, 1));
        (await ctx.Camera.GetCoolerOnAsync(ct)).ShouldBeTrue();
    }

    /// <summary>A camera that lost its power reads out as it does by itself, and lights in two modes need two sets of darks.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ACameraThatIsBackReadsOutInTheModeOfTheProfile()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output,
            cameraQuery: new NameValueCollection { [DeviceQueryKey.ReadoutMode.Key] = "Low noise" }, cancellationToken: ct);
        ctx.Camera.ReadoutModes = ["Normal", "Low noise"];
        await ctx.Camera.SetReadoutModeAsync("Low noise", ct);
        UnplugForAMoment(ctx.Camera, c => ctx.Camera.SetReadoutModeAsync("Normal", c));

        await ctx.Session.OpenAgainAsync(ctx.Camera, ct);

        ctx.Camera.Openings.ShouldBe((1, 1));
        (await ctx.Camera.GetReadoutModeAsync(ct)).ShouldBe("Low noise");
    }

    #region The mount

    // Well away from the pole, where a mount that was started again stands for all it knows.
    private const double Dec = 20.0;

    private static async Task<(FakeMountDriver Mount, double Ra)> PointAsync(SessionTestContext ctx, CancellationToken ct)
    {
        var mount = (FakeMountDriver)ctx.Mount;
        var ra = CoordinateUtils.ConditionRA(await mount.GetSiderealTimeAsync(ct) + 1.0);
        await mount.SetPositionAsync(ra, Dec, ct);
        await mount.SetTrackingAsync(true, ct);
        await ctx.Session.PollDeviceStatesAsync(ct);
        return (mount, ra);
    }

    [Fact(Timeout = 60_000)]
    public async Task AMountThatIsBackWhereItWasIsGoneOnWith()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct);
        var (mount, ra) = await PointAsync(ctx, ct);
        UnplugForAMoment(mount);

        await ctx.Session.OpenAgainAsync(mount, ct);

        mount.Openings.ShouldBe((1, 1));
        (ctx.Session.PositionLostEndsRun, ctx.Session.RepointAfterPositionRestorePending).ShouldBe((false, false));
        (await ctx.Session.EnsureMountTracksAsync(ct)).ShouldBeNull();
        (await mount.GetRightAscensionAsync(ct)).ShouldBe(ra, 0.001);
    }

    /// <summary>
    /// A controller that was started again stands at its home, for all it knows, with the telescope where it was. A goto from there goes as far wrong as the two
    /// differ, into the pier if it must, and so does a park.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatIsBackAndPointsSomewhereElseIsStoppedAndEndsTheRun()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct);
        var (mount, ra) = await PointAsync(ctx, ct);
        UnplugForAMoment(mount, c => mount.SetPositionAsync(ra, 90, c));

        var refusal = await Should.ThrowAsync<SessionFailedException>(async () => await ctx.Session.ResilientInvokeAsync(
            mount, c => mount.BeginSlewRaDecAsync(ra, Dec, c), ResilientCallOptions.NonIdempotentAction, ct));

        output.WriteLine(refusal.Message);
        refusal.Message.ShouldContain("does not point where it did");
        ctx.Session.FailureReason.ShouldBe(refusal.Message);
        ctx.Session.PositionLostEndsRun.ShouldBeTrue();
        double.IsNaN(mount.LastCommandedHourAngle).ShouldBeTrue("the goto it was opened for was not sent");
        (await mount.IsTrackingAsync(ct)).ShouldBeFalse();

        // It is there, and is moved by nobody any more.
        (await ctx.Session.EnsureMountTracksAsync(ct)).ShouldBe(refusal.Message);
        (await mount.IsTrackingAsync(ct)).ShouldBeFalse();
    }

    /// <summary>The poll finds it as well as a call does, and does not throw: the loop it is part of looks whether the mount has ended the run.</summary>
    [Fact(Timeout = 60_000)]
    public async Task APollThatFindsItSomewhereElseEndsTheRunToo()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct, mountLimits: ParkAtALimit);
        var (mount, ra) = await PointAsync(ctx, ct);
        mount.LostStops = 1;
        // Five hours past the meridian and below the horizon, where both limits would park it.
        UnplugForAMoment(mount, c => mount.SetPositionAsync(CoordinateUtils.ConditionRA(ra - 6), -30, c));

        await Should.NotThrowAsync(async () => await ctx.Session.PollDeviceStatesAsync(ct));

        ctx.Session.PositionLostEndsRun.ShouldBeTrue();
        ctx.Session.FailureReason.ShouldNotBeNull().ShouldContain("stop it at the mount");
        (await mount.IsTrackingAsync(ct)).ShouldBeTrue("premise: the stop got lost, and a limit is for a mount that tracks");
        (await mount.AtParkAsync(ct)).ShouldBeFalse("what it says of itself is past its limits, which would park it from where it is not");
    }

    private static readonly MountLimitConfiguration ParkAtALimit
        = new(Enabled: true, MeridianResponse: MountLimitResponse.Park, HorizonResponse: MountLimitResponse.Park);

    /// <summary>Has the mount track past its limits, below the horizon and five hours past the meridian; its right ascension.</summary>
    private static async Task<double> SetsAsync(FakeMountDriver mount, CancellationToken ct)
    {
        var ra = CoordinateUtils.ConditionRA(await mount.GetSiderealTimeAsync(ct) - 5.0);
        await mount.SetPositionAsync(ra, -30, ct);
        await mount.SetTrackingAsync(true, ct);
        return ra;
    }

    /// <summary>
    /// A limit that parks the mount sends it somewhere too. A connection that drops on the way there, and is back once the mount is parked, is no lost position.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatALimitParkedHasNotLostItsPosition()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct, mountLimits: ParkAtALimit);
        var mount = (FakeMountDriver)ctx.Mount;
        var ra = await SetsAsync(mount, ct);
        mount.Parked = () => UnplugForAMoment(mount, c => mount.SetPositionAsync(ra, 90, c));

        await ctx.Session.PollDeviceStatesAsync(ct);
        await ctx.Session.PollDeviceStatesAsync(ct);

        mount.Openings.Opened.ShouldBe(1, "premise: the limit parked it, and it was opened again");
        ctx.Session.PositionLostEndsRun.ShouldBeFalse();
    }

    /// <summary>
    /// A flat run parks its mount as it ends, but not one that does not know where it points. It takes no flats with it either, be it lost before the run sends it
    /// near the zenith or on its way there.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFlatRunThatFindsItSomewhereElseDoesNotParkIt(bool isOnItsWay)
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct,
            configuration: SessionTestHelper.DefaultConfiguration with
            {
                FlatSource = FlatIlluminationSource.TwilightSky,
                SetpointCCDTemperature = new SetpointTemp(20, SetpointTempKind.Normal),
                WarmCamerasOnSessionEnd = false,
                FlatSkySunAltitudeBrightDeg = 90,
                FlatSkySunAltitudeDarkDeg = -90,
            });
        var (mount, ra) = await PointAsync(ctx, ct);
        using var pulled = ctx.TimeProvider.CreateTimer(_ => StartItAgain(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        ctx.Session.PhaseChanged += (_, e) =>
        {
            // After the run's first look at where the mount stands, before it sends it near the zenith.
            if (e.NewPhase is SessionPhase.Cooling && !isOnItsWay)
            {
                StartItAgain();
            }
            else if (e.NewPhase is SessionPhase.Flats && isOnItsWay)
            {
                pulled.Change(TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
            }
        };

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, ct);

        ctx.Session.PositionLostEndsRun.ShouldBeTrue("premise");
        ctx.Camera.LastExposureStartTime.ShouldBeNull("where it stands, the telescope may look at the ground");
        ctx.Session.Phase.ShouldBe(SessionPhase.Failed, "a run that ends as complete does not say why there are no flats");
        ctx.Session.FailureReason.ShouldNotBeNull().Split("not parked").Length.ShouldBe(2, $"it is said, and once: {ctx.Session.FailureReason}");
        mount.OpenedAgain = null;
        await mount.ConnectAsync(ct);
        (await mount.AtParkAsync(ct)).ShouldBeFalse();

        void StartItAgain() => UnplugForAMoment(mount, async ValueTask (c) =>
        {
            await mount.AbortSlewAsync(c);
            await mount.SetPositionAsync(ra, 90, c);
        });
    }

    private static readonly SessionConfiguration SkyFlats = SessionTestHelper.DefaultConfiguration with
    {
        FlatSource = FlatIlluminationSource.TwilightSky,
        SetpointCCDTemperature = new SetpointTemp(20, SetpointTempKind.Normal),
        WarmCamerasOnSessionEnd = false,
        FlatSkySunAltitudeBrightDeg = 90,
        FlatSkySunAltitudeDarkDeg = -90,
        // The first frame is a flat whatever it shows: a run that takes none has failed.
        FlatAduTolerance = 1.0,
        FlatsPerFilter = 1,
    };

    /// <summary>
    /// A mount that drops while a flat is exposing is asked nothing until the run ends. It is opened for its park there, and parked only where it points where it did.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AMountThatDropsWhileAFlatIsExposingIsOpenedForItsPark(bool isWhereItWas, bool hasTrackingSwitch)
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct, configuration: SkyFlats);
        var (mount, ra) = await PointAsync(ctx, ct);
        mount.CanSetTracking = hasTrackingSwitch;
        var isPulled = false;
        ctx.Camera.ExposureStarted = _ =>
        {
            if (!isPulled)
            {
                isPulled = true;
                UnplugForAMoment(mount, isWhereItWas ? null : c => mount.SetPositionAsync(ra, 90, c));
            }
        };

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, ct);

        isPulled.ShouldBeTrue("premise: a flat was exposed");
        ctx.Session.PositionLostEndsRun.ShouldBe(!isWhereItWas);
        ctx.Session.Phase.ShouldBe(isWhereItWas ? SessionPhase.Complete : SessionPhase.Failed);
        if (!isWhereItWas)
        {
            ctx.Session.FailureReason.ShouldNotBeNull().ShouldEndWith("Sync it to a plate solve, then start again.");
        }
        mount.OpenedAgain = null;
        await mount.ConnectAsync(ct);
        (await mount.AtParkAsync(ct)).ShouldBe(isWhereItWas);
    }

    /// <summary>
    /// A mount that is gone while a flat is exposing and stays away is neither stopped nor parked: it may track on into its pier. One that is back and does not say
    /// where it points, or whether it has got to its park, stands somewhere. Only the log knew. The run says so however it ends.
    /// </summary>
    /// <param name="unanswered">What the mount does not say, once it is back; null where it stays away.</param>
    /// <param name="isCancelled">Whether somebody cancels the flats.</param>
    /// <param name="said">What the person is told, with the mount for {0}.</param>
    [Theory(Timeout = 60_000)]
    [InlineData(null, false, "The run could neither stop nor park {0}. It may track on: stop it at the mount.")]
    [InlineData(null, true, "The run could neither stop nor park {0}. It may track on: stop it at the mount.")]
    [InlineData(nameof(IMountDriver.GetRightAscensionAsync), false, "The run stopped {0} and did not see it parked, since it does not answer. Check where it stands.")]
    [InlineData(nameof(IMountDriver.AtParkAsync), false, "The run stopped {0} and did not see it parked, since it does not answer. Check where it stands.")]
    public async Task AFlatRunThatDoesNotSeeItsMountParkedSaysSo(string? unanswered, bool isCancelled, string said)
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct, configuration: SkyFlats);
        var (mount, _) = await PointAsync(ctx, ct);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ctx.Camera.ExposureStarted = _ =>
        {
            mount.Unplug();
            if (unanswered is not null)
            {
                mount.PlugIn();
                mount.UnansweredReads[unanswered] = int.MaxValue;
            }
            if (isCancelled)
            {
                cancelled.Cancel();
            }
        };

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, cancelled.Token);

        ctx.Session.FailureReason.ShouldBe(said.Replace("{0}", mount.Name, StringComparison.Ordinal));
        ctx.Session.Phase.ShouldBe(isCancelled ? SessionPhase.Aborted : SessionPhase.Failed);
    }

    /// <summary>
    /// A park command that fails is no refusal where the mount stopped answering, as one behind a dead link does: the run did not see it parked, and says so. One that
    /// answers and says that it is not parked refused it, and it stands, since it was stopped.
    /// </summary>
    /// <param name="isSilent">Whether it answers nothing from the park on.</param>
    [Theory(Timeout = 60_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AParkThatGetsNoAnswerIsSaid(bool isSilent)
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct, configuration: SkyFlats);
        var (mount, _) = await PointAsync(ctx, ct);
        mount.ParkFault = () =>
        {
            mount.AnswersNothing = isSilent;
            return new IOException("no answer (test)");
        };

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, ct);

        ctx.Session.FailureReason.ShouldBe(isSilent
            ? $"The run stopped {mount.Name} and did not see it parked, since it does not answer. Check where it stands."
            : null);
        ctx.Session.Phase.ShouldBe(isSilent ? SessionPhase.Failed : SessionPhase.Complete);
    }

    /// <summary>
    /// A park command that fails is no refusal yet. It is lost with its reply, or with the connection, which a driver can find out only then: a night's cameras warm
    /// up between the stop and the park. The mount stood there unparked, and is told once more where it is back and stands.
    /// </summary>
    /// <param name="secondsAway">How long the connection is gone from the command on; null where only the reply is lost.</param>
    [Theory(Timeout = 60_000)]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(30)]
    public async Task AParkCommandThatIsLostIsGivenAgain(int? secondsAway)
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct, configuration: SkyFlats);
        var (mount, _) = await PointAsync(ctx, ct);
        ITimer? isBack = null;
        mount.ParkFault = () =>
        {
            mount.ParkFault = null;
            if (secondsAway is { } seconds)
            {
                mount.Unplug();
                isBack = ctx.TimeProvider.CreateTimer(_ => mount.PlugIn(), null, TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);
            }
            return new IOException("no answer (test)");
        };

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, ct);
        isBack?.Dispose();

        mount.ParkFault.ShouldBeNull("premise: the first command was lost");
        ctx.Session.FailureReason.ShouldBeNull();
        ctx.Session.Phase.ShouldBe(SessionPhase.Complete);
        await mount.ConnectAsync(ct);
        (await mount.AtParkAsync(ct)).ShouldBeTrue();
    }

    /// <summary>
    /// OnStep's driver waits for the park, so its command fails over a reply that is lost on the way, and the mount refuses another one while it moves. The run took
    /// that for a mount that does not park, and disconnected it on its way.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountOnItsWayToItsParkIsWaitedForThoughItsCommandFailed()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct, configuration: SkyFlats);
        var (mount, _) = await PointAsync(ctx, ct);
        mount.ParkFault = () =>
        {
            mount.ParkFault = null;
            var setsOut = mount.ParkAsync(ct);
            setsOut.IsCompletedSuccessfully.ShouldBeTrue("premise");
            mount.ParkTakesPolls = 5;
            mount.ParkFault = () => new InvalidOperationException("refused, it moves (test)");
            return new IOException("no answer on the way (test)");
        };

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, ct);

        mount.ParkTakesPolls.ShouldBe(0, "it was asked until it said it was parked");
        ctx.Session.FailureReason.ShouldBeNull();
        ctx.Session.Phase.ShouldBe(SessionPhase.Complete);
    }

    /// <summary>A new connection can stop the mount on its way to its park, as it can a goto (a SkyWatcher's does): it is sent there once more.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AParkThatANewConnectionStoppedIsGivenAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct, configuration: SkyFlats);
        var (mount, _) = await PointAsync(ctx, ct);
        mount.ParkTakesPolls = 5;
        mount.Parked = () =>
        {
            mount.Parked = null;
            UnplugForAMoment(mount, async c =>
            {
                // As it had just set out, so where it stood.
                var (ra, dec) = (await mount.GetRightAscensionAsync(c), await mount.GetDeclinationAsync(c));
                await mount.UnparkAsync(c);
                await mount.SetPositionAsync(ra, dec, c);
            });
        };

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, ct);

        mount.Openings.Opened.ShouldBe(1, "premise: it was opened again");
        ctx.Session.FailureReason.ShouldBeNull();
        await mount.ConnectAsync(ct);
        (await mount.AtParkAsync(ct)).ShouldBeTrue();
    }

    /// <summary>
    /// That it is not parked, a SkyWatcher's driver says from memory. One whose board gives no answer read as one that answers and refused to park, and nobody was
    /// told.
    /// </summary>
    /// <param name="axis">The axis that does not say what it does any more. The first one is the one that tracks.</param>
    /// <param name="said">What the person is told, with the mount for {0}.</param>
    [Theory(Timeout = 60_000)]
    [InlineData('2', "The run stopped {0} and did not see it parked, since it does not answer. Check where it stands.")]
    [InlineData('1', "The run could neither stop nor park {0}. It may track on: stop it at the mount.")]
    public async Task ASkyWatcherThatDoesNotAnswerItsParkIsTold(char axis, string said)
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct, configuration: SkyFlats,
            mountPort: "SkyWatcher", profileSite: new SiteCoordinates(48.2, 16.3, 200));
        var board = ctx.Mount.ShouldBeOfType<FakeSkywatcherMountDriver>().SerialConnection.ShouldBeOfType<FakeSkywatcherSerialDevice>();
        ctx.Camera.ExposureStarted = _ => board.InjectCommandFault('f', axis, occurrences: int.MaxValue, response: null);

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, ct);

        board.Steps.ShouldNotBe((0, 0), "premise: it is not at home, where it parks");
        ctx.Session.FailureReason.ShouldBe(said.Replace("{0}", ctx.Mount.Name, StringComparison.Ordinal));
        ctx.Session.Phase.ShouldBe(SessionPhase.Failed);
    }

    /// <summary>
    /// An LX200's driver says that the mount is not parked whatever became of it, and hears nothing back when it tells it to. One that had long been silent read as one
    /// on its way. One that says nothing any more once it is parked is no such case.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnLX200HasToAnswerAfterItIsToldToPark(bool isSilentBefore)
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct, configuration: SkyFlats, mountPort: "LX200");
        var port = ctx.Mount.ShouldBeOfType<FakeMeadeLX200ProtocolMountDriver>().SerialDevice.ShouldNotBeNull();
        if (isSilentBefore)
        {
            ctx.Camera.ExposureStarted = _ => port.RepliesToLose = int.MaxValue;
        }
        using var watch = ctx.TimeProvider.CreateTimer(_ =>
        {
            var toldAt = port.Commands.IndexOf(":hP#");
            if (toldAt >= 0 && port.Commands.LastIndexOf(":D#") > toldAt)
            {
                port.RepliesToLose = int.MaxValue;
            }
        }, null, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50));

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, ct);

        port.RepliesToLose.ShouldBeGreaterThan(0, "premise: it fell silent");
        ctx.Session.FailureReason.ShouldBe(isSilentBefore ? $"The run could neither stop nor park {ctx.Mount.Name}. It may track on: stop it at the mount." : null);
        ctx.Session.Phase.ShouldBe(isSilentBefore ? SessionPhase.Failed : SessionPhase.Complete);
    }

    /// <summary>
    /// More than the five minutes can pass during the first ask about its tracking that fails (#2958). They count from that failure, so the mount is waited for
    /// all the same, and given up only five minutes after it.
    /// </summary>
    /// <param name="comesBack">Whether the mount answers again after that ask, or stays silent.</param>
    [Theory(Timeout = 60_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMountIsWaitedForHoweverLongTheFirstAskAboutItsTrackingTook(bool comesBack)
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct, withRunClock: true);
        var (mount, _) = await PointAsync(ctx, ct);
        mount.AnswersNothing = true;

        DateTimeOffset? slept = null;
        mount.ReadAsked = _ =>
        {
            if (slept is null)
            {
                ctx.TimeProvider.Advance(Session.MaxDeviceSilence + TimeSpan.FromMinutes(1));
                slept = ctx.TimeProvider.GetUtcNow();
            }
        };
        DateTimeOffset? firstWait = null;
        ctx.RunClock.ShouldNotBeNull().OnSleep = _ =>
        {
            if (ctx.Session.CurrentActivity is not null)
            {
                firstWait ??= ctx.TimeProvider.GetUtcNow();
                mount.AnswersNothing = !comesBack;
            }
            return ValueTask.CompletedTask;
        };

        var refusal = await ctx.Session.EnsureMountTracksAsync(ct);

        var firstFailed = firstWait.ShouldNotBeNull("it waited before it took the mount for back, or for gone");
        if (comesBack)
        {
            refusal.ShouldBeNull();
        }
        else
        {
            refusal.ShouldNotBeNull().ShouldContain("does not answer");
            var sinceTheFailure = ctx.TimeProvider.GetUtcNow() - firstFailed;
            sinceTheFailure.ShouldBeGreaterThanOrEqualTo(Session.MaxDeviceSilence);
            sinceTheFailure.ShouldBeLessThan(Session.MaxDeviceSilence + TimeSpan.FromSeconds(10), "five minutes, and no more than one more wait");
        }
    }

    /// <summary>
    /// A mount that is gone can take its driver's whole timeout to say so each time it is asked, as one behind a server that is not there any more does. Counted in
    /// looks alone, the end of a run waited for it for hours.
    /// </summary>
    /// <param name="isNotParkedFromMemory">Whether its driver goes on saying that it is not parked, as a SkyWatcher's does.</param>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMountThatGoesSilentOnItsWayToItsParkIsGivenUp(bool isNotParkedFromMemory)
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct, configuration: SkyFlats);
        var (mount, _) = await PointAsync(ctx, ct);
        mount.ParkTakesPolls = int.MaxValue;
        DateTimeOffset? silentSince = null;
        mount.Parked = () =>
        {
            silentSince = ctx.TimeProvider.GetUtcNow();
            mount.AnswersNothing = !isNotParkedFromMemory;
            mount.UnansweredReads[nameof(IMountDriver.IsSlewingAsync)] = int.MaxValue;
        };
        mount.ReadAsked = read =>
        {
            if (silentSince is not null && read is nameof(IMountDriver.IsSlewingAsync))
            {
                ctx.TimeProvider.Advance(TimeSpan.FromSeconds(20));
            }
        };

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, ct);

        (ctx.TimeProvider.GetUtcNow() - silentSince.ShouldNotBeNull()).ShouldBeLessThan(Session.MaxDeviceSilence * 2);
        ctx.Session.FailureReason.ShouldBe($"The run stopped {mount.Name} and did not see it parked, since it does not answer. Check where it stands.");
    }

    /// <summary>
    /// A link that drops while the mount slews to its park, and is back once it got there, leaves a mount that says it is parked and does not point where it stood.
    /// That is where the run sent it.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ALinkThatDropsOnTheWayToTheParkLeavesAParkedMount()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct, configuration: SkyFlats);
        var (mount, ra) = await PointAsync(ctx, ct);
        mount.Parked = () => UnplugForAMoment(mount, c => mount.SetPositionAsync(ra, 90, c));

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, ct);

        mount.Openings.Opened.ShouldBe(1, "premise: it was opened again");
        ctx.Session.PositionLostEndsRun.ShouldBeFalse();
        ctx.Session.FailureReason.ShouldBeNull();
        ctx.Session.Phase.ShouldBe(SessionPhase.Complete);
    }

    /// <summary>
    /// A SkyWatcher that lost its power while a flat was exposing is found out by its driver as the run ends, when nobody is asked any more whether to restore its
    /// position. It refuses the park, and the run says why.
    /// </summary>
    /// <param name="isLinkLostToo">Whether its connection was gone as well; else nothing but the park shows it.</param>
    [Theory(Timeout = 60_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFlatRunWhoseMountLostItsPowerSaysThatItIsNotParked(bool isLinkLostToo)
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct, configuration: SkyFlats,
            mountPort: "SkyWatcher", profileSite: new SiteCoordinates(48.2, 16.3, 200));
        var board = ctx.Mount.ShouldBeOfType<FakeSkywatcherMountDriver>().SerialConnection.ShouldBeOfType<FakeSkywatcherSerialDevice>();
        (int Ra, int Dec)? stoodAt = null;
        ctx.Camera.ExposureStarted = _ =>
        {
            if (stoodAt is null)
            {
                stoodAt = board.Steps;
                board.IsUnplugged = isLinkLostToo;
                board.PowerCycle();
            }
        };

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, ct);

        stoodAt.ShouldNotBeNull("premise: a flat was exposed").ShouldNotBe((0, 0), "premise: the mount was sent away from home");
        var reason = ctx.Session.FailureReason.ShouldNotBeNull();
        reason.ShouldContain("lost power");
        reason.ShouldEndWith("It was not parked.");
        ctx.Session.Phase.ShouldBe(SessionPhase.Failed);
        board.Steps.ShouldBe((0, 0), "nothing moved it");
    }

    /// <summary>Flats that are cancelled while the mount is on its way parked it at their end and did nothing else, so one that cannot park tracked on.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AFlatRunThatIsCancelledStopsAMountThatCannotPark()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct, configuration: SkyFlats);
        var (mount, _) = await PointAsync(ctx, ct);
        mount.CanPark = false;
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ValueTask<bool>? isOnItsWay = null;
        using var cancel = ctx.TimeProvider.CreateTimer(_ =>
        {
            isOnItsWay ??= mount.IsSlewingAsync(ct);
            cancelled.Cancel();
        }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        CancelFiveSecondsIntoTheFlats(ctx, cancel);

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, cancelled.Token);

        ctx.Session.Phase.ShouldBe(SessionPhase.Aborted);
        ctx.Session.FailureReason.ShouldBeNull();
        ctx.Camera.LastExposureStartTime.ShouldBeNull("premise: it was cancelled before the flats switch the tracking off themselves");
        (await isOnItsWay.ShouldNotBeNull()).ShouldBeTrue("premise: that was on the way to them");
        await mount.ConnectAsync(ct);
        (await mount.IsTrackingAsync(ct)).ShouldBeFalse();
        (await mount.IsSlewingAsync(ct)).ShouldBeFalse("it went on to where it was sent");
    }

    private static void CancelFiveSecondsIntoTheFlats(SessionTestContext ctx, ITimer cancel)
        => ctx.Session.PhaseChanged += (_, e) =>
        {
            if (e.NewPhase is SessionPhase.Flats)
            {
                cancel.Change(TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
            }
        };

    /// <summary>
    /// An OnStep takes neither a stop nor a park while it slews. A run that was cancelled on the way left it slewing: it went on to its target and tracked on from
    /// there, into its pier. The goto is ended first.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AFlatRunThatIsCancelledOnTheWayEndsTheGotoFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct, configuration: SkyFlats, mountPort: "OnStep");
        var port = ctx.Mount.ShouldBeOfType<FakeOnStepMountDriver>().SerialDevice.ShouldNotBeNull();
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var cancel = ctx.TimeProvider.CreateTimer(_ => cancelled.Cancel(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        CancelFiveSecondsIntoTheFlats(ctx, cancel);

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, cancelled.Token);

        ctx.Session.Phase.ShouldBe(SessionPhase.Aborted);
        ctx.Session.FailureReason.ShouldBeNull();
        string.Join(' ', port.Commands.Where(command => command is ":MS#" or ":Q#" or ":Td#" or ":hP#")).ShouldBe(":MS# :Q# :Td# :hP#");
    }

    /// <summary>A limit sends the mount to its park, and the run ends over it. That way is no goto of the run's, and is not ended.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatALimitSentToItsParkIsNotStoppedOnItsWay()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct,
            configuration: SessionTestHelper.DefaultConfiguration with { WarmCamerasOnSessionEnd = false }, mountLimits: ParkAtALimit);
        var mount = (FakeMountDriver)ctx.Mount;
        await SetsAsync(mount, ct);
        mount.ParkTakesPolls = 50;
        await ctx.Session.PollDeviceStatesAsync(ct);
        (await mount.IsSlewingAsync(ct)).ShouldBeTrue("premise: the limit sent it to its park");
        int? pollsLeft = null;
        mount.Parked = () => pollsLeft ??= mount.ParkTakesPolls;

        await ctx.Session.Finalise(ct);

        pollsLeft.ShouldNotBeNull("premise: it is told to park as the run ends too").ShouldBeGreaterThan(0, "it was stopped on its way");
        ctx.Session.MountLeft.ShouldBeNull();
    }

    /// <summary>
    /// Nobody has to look after a mount that does as it always does: one with neither a switch for its tracking nor a park tracks on after every run, and one that is
    /// sent to its park and answers is on its way there, however long it takes.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFlatRunSaysNothingOfAMountThatDoesAsItAlwaysDoes(bool isSlowToPark)
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct, configuration: SkyFlats);
        var (mount, _) = await PointAsync(ctx, ct);
        mount.CanSetTracking = false;
        mount.CanPark = isSlowToPark;
        mount.ParkTakesPolls = int.MaxValue;

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, ct);

        ctx.Session.FailureReason.ShouldBeNull();
        ctx.Session.Phase.ShouldBe(SessionPhase.Complete);
        await mount.ConnectAsync(ct);
        (await mount.AtParkAsync(ct)).ShouldBeFalse("premise: it cannot park, or is on its way");
    }

    /// <summary>
    /// A mount that is parked already can refuse to be told to stop and to park, as OnStep does, where a run failed before it moved anything. It says that it does not
    /// track, and that is what counts.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task NobodyHasToLookAfterAMountThatStandsAndRefusesToBeToldSo()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct,
            configuration: SessionTestHelper.DefaultConfiguration with { WarmCamerasOnSessionEnd = false });
        var mount = (FakeMountDriver)ctx.Mount;
        (await mount.IsTrackingAsync(ct)).ShouldBeFalse("premise");
        mount.LostStops = int.MaxValue;
        mount.CanPark = false;

        await ctx.Session.Finalise(ct);

        ctx.Session.MountLeft.ShouldBeNull();
    }

    /// <summary>A mount without goto takes no sky flats and is sent nowhere. It is left as it is: stopped, it would lose what somebody aimed it at.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AFlatRunLeavesAMountTrackingThatWasAimedByHand()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct, configuration: SkyFlats);
        var (mount, _) = await PointAsync(ctx, ct);
        mount.CanSlewAsync = false;
        ctx.Session.MountPointsWithoutGoto.ShouldBeTrue("premise");

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, ct);

        ctx.Session.FailureReason.ShouldBe("No flats were taken. The mount cannot slew to the zenith by itself for sky flats. Take them with a flat panel.", "and not a word of the mount");
        ctx.Session.Phase.ShouldBe(SessionPhase.Failed);
        await mount.ConnectAsync(ct);
        (await mount.IsTrackingAsync(ct)).ShouldBeTrue();
    }

    /// <summary>A new connection can stop the goto to the sky flats on its way: it is sent once more.</summary>
    [Fact(Timeout = 60_000)]
    public async Task TheGotoToTheSkyFlatsThatANewConnectionStoppedIsSentAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct, configuration: SkyFlats);
        var (mount, _) = await PointAsync(ctx, ct);
        var isPulled = false;
        ITimer? watch = null;
        ctx.Session.PhaseChanged += (_, e) =>
        {
            if (e.NewPhase is SessionPhase.Flats)
            {
                watch = ctx.TimeProvider.CreateTimer(_ =>
                {
                    var isSlewing = mount.IsSlewingAsync(ct);
                    if (!isPulled && isSlewing.IsCompletedSuccessfully && isSlewing.Result)
                    {
                        isPulled = true;
                        UnplugForAMoment(mount, c => mount.AbortSlewAsync(c));
                    }
                }, null, OneSecond, OneSecond);
            }
        };
        ValueTask<double>? decAtFirstFlat = null;
        ctx.Camera.ExposureStarted = _ => decAtFirstFlat ??= mount.GetDeclinationAsync(ct);

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, ct);
        watch?.Dispose();

        isPulled.ShouldBeTrue("premise: the cable was out while the mount was on its way");
        var zenithDec = ctx.Session.Site.ShouldNotBeNull().Latitude;
        (await decAtFirstFlat.ShouldNotBeNull()).ShouldBe(zenithDec, 0.5);
    }

    /// <summary>
    /// A mount that is back as the run ends and does not say where it points has been looked at by nobody: a park would set out from anywhere. To stop it is right
    /// wherever it points.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatDoesNotSayWhereItPointsAsTheRunEndsIsNotParked()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct,
            configuration: SessionTestHelper.DefaultConfiguration with { WarmCamerasOnSessionEnd = false });
        ctx.Session.AllocateObservableState();
        var (mount, _) = await PointAsync(ctx, ct);
        UnplugForAMoment(mount);
        mount.UnansweredReads[nameof(IMountDriver.GetRightAscensionAsync)] = int.MaxValue;

        await ctx.Session.Finalise(ct);

        await mount.ConnectAsync(ct);
        (await mount.AtParkAsync(ct)).ShouldBeFalse();
        (await mount.IsTrackingAsync(ct)).ShouldBeFalse();
    }

    /// <summary>Two hours east of a place, which a fake mount takes 20 s to get to.</summary>
    private static double FarFrom(double ra) => CoordinateUtils.ConditionRA(ra + 2.0);

    /// <summary>One that still slews is on the way that this run sent it, and nowhere that it was seen before.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatIsBackAndStillOnItsWayIsGoneOnWith()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct);
        var (mount, ra) = await PointAsync(ctx, ct);
        await mount.BeginSlewRaDecAsync(FarFrom(ra), Dec, ct);
        UnplugForAMoment(mount);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(10), ct);

        await ctx.Session.OpenAgainAsync(mount, ct);

        (await mount.IsSlewingAsync(ct)).ShouldBeTrue("premise");
        ctx.Session.PositionLostEndsRun.ShouldBeFalse();
    }

    /// <summary>A goto needs no computer to get there: a mount that is back stands where the run sent it, and was never seen there.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatArrivedWhileItWasGoneIsGoneOnWith()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct);
        var (mount, ra) = await PointAsync(ctx, ct);
        using var pulled = ctx.TimeProvider.CreateTimer(_ => mount.Unplug(), null, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);

        await Should.ThrowAsync<IOException>(async () => await ctx.Session.GotoTargetAsync(new Target(FarFrom(ra), Dec, "Far away", null), ct));
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromMinutes(1), ct);
        mount.PlugIn();

        (await ctx.Session.EnsureMountTracksAsync(ct)).ShouldBeNull();
        ctx.Session.PositionLostEndsRun.ShouldBeFalse();
        (await mount.GetRightAscensionAsync(ct)).ShouldBe(FarFrom(ra), 0.1, "premise: it got there");
    }

    /// <summary>Some drivers stop a goto that they find under way as they connect. The mount stands still then, as one that has arrived does.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AGotoThatTheNewConnectionStoppedHasNotArrived()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct);
        var (mount, ra) = await PointAsync(ctx, ct);
        using var pulled = ctx.TimeProvider.CreateTimer(_ => UnplugForAMoment(mount, c => mount.AbortSlewAsync(c)), null, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);

        var outcome = await ctx.Session.GotoTargetAsync(new Target(FarFrom(ra), Dec, "Far away", null), ct);

        mount.Openings.ShouldBe((1, 1), "premise");
        ctx.Session.FailureReason.ShouldBeNull();
        outcome.ShouldBe(Session.GotoOutcome.NotFinished);
    }

    /// <summary>A plate solver that finds the telescope <paramref name="offsetDeg"/> further north than the mount says.</summary>
    private sealed class SolverThatFindsItOff(double offsetDeg) : IPlateSolver
    {
        public string Name => "Off";

        public float Priority => 1f;

        public ValueTask<bool> CheckSupportAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(true);

        public Task<PlateSolveResult> SolveFileAsync(string fitsFile, ImageDim? imageDim = null, float range = IPlateSolver.DefaultRange,
            WCS? searchOrigin = null, double? searchRadius = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new PlateSolveResult(searchOrigin is { } at ? new WCS(at.CenterRA, at.CenterDec + offsetDeg) : null as WCS?, TimeSpan.Zero));
    }

    /// <summary>A sync changes what the mount says of where it points by as much as it was off. What it said before is no measure of that any more.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatWasSyncedAndNotAskedSinceStandsWhereItWasSyncedTo()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, plateSolverOverride: new SolverThatFindsItOff(3), cancellationToken: ct);
        var (mount, _) = await PointAsync(ctx, ct);
        (await ctx.Session.PlateSolveAndSyncAsync(0, TimeSpan.FromSeconds(5), ct)).ShouldBeTrue("premise");
        (await mount.GetDeclinationAsync(ct)).ShouldBe(Dec + 3, 0.2, "premise");
        UnplugForAMoment(mount);

        await Should.NotThrowAsync(async () => await ctx.Session.OpenAgainAsync(mount, ct));

        mount.Openings.ShouldBe((1, 1));
        ctx.Session.PositionLostEndsRun.ShouldBeFalse();
    }

    /// <summary>One whose driver's program was started again knows where it points and tracks no more. No limit of its own stopped it: the target is pointed at again.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatIsBackAndDoesNotTrackIsPointedAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct);
        var (mount, _) = await PointAsync(ctx, ct);
        UnplugForAMoment(mount, c => mount.SetTrackingAsync(false, c));

        for (var poll = 0; poll < 5; poll++)
        {
            await ctx.Session.PollDeviceStatesAsync(ct);
        }

        ctx.Session.RepointAfterPositionRestorePending.ShouldBeTrue();
        ctx.Session.PositionLostEndsRun.ShouldBeFalse();
        (await ctx.Session.EnsureMountTracksAsync(ct)).ShouldBeNull("it is no limit that it stands still for");
    }

    /// <summary>Nothing is asked of a mount that is back before it has said where it points: the look is taken again until it has.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatDoesNotSayWhereItPointsIsNotUsedYet()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct);
        var (mount, ra) = await PointAsync(ctx, ct);
        UnplugForAMoment(mount);
        mount.UnansweredReads[nameof(IMountDriver.GetRightAscensionAsync)] = 3;

        await Should.ThrowAsync<IOException>(async () => await ctx.Session.OpenAgainAsync(mount, ct));
        (mount.Connected, mount.ConnectionLost).ShouldBe((true, false), "premise: it is there");
        (await Should.ThrowAsync<IOException>(async () => await ctx.Session.ResilientInvokeAsync(
            mount, c => mount.BeginSlewRaDecAsync(ra, Dec, c), ResilientCallOptions.NonIdempotentAction, ct)))
            .Message.ShouldContain("not said yet");
        double.IsNaN(mount.LastCommandedHourAngle).ShouldBeTrue();

        await ctx.TimeProvider.SleepAsync(Session.OpenAgainInterval, ct);
        await ctx.Session.OpenAgainAsync(mount, ct);
        mount.Openings.ShouldBe((1, 1));
        (await ctx.Session.EnsureMountTracksAsync(ct)).ShouldBeNull();
    }

    /// <summary>The driver of a SkyWatcher finds out by itself that its mount lost its position, refuses every move, and the run asks what to do (#1954).</summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountWhoseDriverNoticesALostPositionIsLeftToIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await SessionTestHelper.CreateSessionAsync(output, mountPort: "SkyWatcher", cancellationToken: ct);
        var mount = ctx.Mount;
        var ra = CoordinateUtils.ConditionRA(await mount.GetSiderealTimeAsync(ct) + 1.0);
        await mount.BeginSlewRaDecAsync(ra, Dec, ct);
        while (await mount.IsSlewingAsync(ct))
        {
            await ctx.TimeProvider.SleepAsync(OneSecond, ct);
        }
        await ctx.Session.PollDeviceStatesAsync(ct);

        var board = ((FakeSkywatcherMountDriver)mount).SerialConnection.ShouldBeOfType<FakeSkywatcherSerialDevice>();
        board.IsUnplugged = true;
        board.PowerCycle();
        await Should.NotThrowAsync(async () => await ctx.Session.OpenAgainAsync(mount, ct));

        mount.PositionLoss.ShouldNotBeNull();
        ctx.Session.PositionLostEndsRun.ShouldBeFalse("nobody has declined to restore it");
    }

    // Standing at RA 5 h, Dec 20: what it may say of itself after a while, and what it may not.
    [Theory]
    [InlineData(5.0, 20.0, 0, true)]
    [InlineData(5.0, 20.0, 60, true)]
    [InlineData(5.5, 20.0, 60, true)]
    [InlineData(6.0, 20.0, 60, true)]
    [InlineData(6.2, 20.0, 60, false)]
    [InlineData(4.8, 20.0, 60, false)]
    [InlineData(5.0, 20.9, 0, true)]
    [InlineData(5.0, 21.1, 0, false)]
    [InlineData(17.0, 20.0, 60, false)]
    [InlineData(5.0, 90.0, 60, false)]
    public void AMountCanBeWhereItTracksToOrWhereItStoodStill(double ra, double dec, int minutes, bool canBe)
        => new Session.MountPlace(5.0, 20.0, 0).CanBe(ra, dec, TimeSpan.FromMinutes(minutes)).ShouldBe(canBe);

    /// <summary>Across midnight of right ascension, and beside the pole, where a small way is many hours.</summary>
    [Theory]
    [InlineData(23.9, 10.0, 0.1, 10.0, 30, true)]
    [InlineData(23.9, 10.0, 23.0, 10.0, 30, false)]
    [InlineData(3.0, 89.0, 3.9, 89.2, 0, true)]
    [InlineData(3.0, 89.0, 9.0, 89.0, 0, false)]
    public void ThePlaceIsMeasuredOnTheSphere(double stoodRa, double stoodDec, double ra, double dec, int minutes, bool canBe)
        => new Session.MountPlace(stoodRa, stoodDec, 0).CanBe(ra, dec, TimeSpan.FromMinutes(minutes)).ShouldBe(canBe);

    #endregion

    #region What starts no light

    /// <summary>
    /// A wheel or a camera that starts no light ends the run after <see cref="Session.MaxDeviceSilence"/> of trying. One failure before the lights are held back
    /// for long (a flip, a dither) is no such silence.
    /// </summary>
    [Theory]
    [InlineData(1, 600, false)]
    [InlineData(2, 600, false)]
    [InlineData(31, 10, true)]
    [InlineData(30, 10, false)]
    public void OnlyTheTimeItWasTriedCountsAsSilence(int failures, int secondsBetween, bool isGivenUp)
    {
        var between = TimeSpan.FromSeconds(secondsBetween);
        var failing = new Session.StartFailure(Substitute.For<IDeviceDriver>(), 0, TimeSpan.Zero);
        for (var failure = 1; failure < failures; failure++)
        {
            failing = failing.Again(failure, between);
        }

        (failing.TriedFor >= Session.MaxDeviceSilence).ShouldBe(isGivenUp);
    }

    #endregion

    #region The focuser

    /// <summary>A run that last saw its focuser standing at 1000.</summary>
    private async Task<SessionTestContext> FocuserAtAThousandAsync(CancellationToken ct)
    {
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct);
        ctx.Session.AllocateObservableState();
        ctx.Focuser.CountsFrom(1000);
        await ctx.Session.PollDeviceStatesAsync(ct);
        ctx.Session.CameraStates[0].FocusPosition.ShouldBe(1000, "premise");
        return ctx;
    }

    /// <summary>
    /// A move is told again where the call failed, since it goes to an absolute position. To a focuser that was started again and counts from zero that position is
    /// somewhere else: this one stood at 1000 and would have been driven 1100 steps out.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AFocuserThatCountsDifferentlyIsNotToldToGoOn()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await FocuserAtAThousandAsync(ct);
        UnplugForAMoment(ctx.Focuser, _ =>
        {
            ctx.Focuser.CountsFrom(0);
            return ValueTask.CompletedTask;
        });

        var refusal = await Should.ThrowAsync<InvalidOperationException>(async () => await ctx.Session.MoveFocuserAsync(ctx.Focuser, 1100, ct));

        refusal.Message.ShouldContain("counts differently");
        await Should.ThrowAsync<InvalidOperationException>(async () => await ctx.Session.MoveFocuserAsync(ctx.Focuser, 1000, ct), "an autofocus that failed goes back to where it began");
        (await ctx.Focuser.GetIsMovingAsync(ct), await ctx.Focuser.GetPositionAsync(ct)).ShouldBe((false, 0));

        // The next one asks it where it stands before it reckons.
        ctx.Session.ReckonFromWhereItSaysItStands(ctx.Focuser);
        await ctx.Session.MoveFocuserAsync(ctx.Focuser, 50, ct);
        (await ctx.Focuser.GetIsMovingAsync(ct)).ShouldBeTrue();
    }

    /// <summary>The run looks after its devices while the focuser moves, so a poll may be what finds it, and a poll that fails tells nobody.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AFocuserThatAPollFindsToCountDifferentlyIsNotToldToGoOnEither()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await FocuserAtAThousandAsync(ct);
        UnplugForAMoment(ctx.Focuser, _ =>
        {
            ctx.Focuser.CountsFrom(0);
            return ValueTask.CompletedTask;
        });
        await ctx.Session.PollDeviceStatesAsync(ct);
        ctx.Focuser.Openings.ShouldBe((1, 1), "premise: the poll opened it");

        await Should.ThrowAsync<InvalidOperationException>(async () => await ctx.Session.MoveFocuserAsync(ctx.Focuser, 1100, ct));

        (await ctx.Focuser.GetIsMovingAsync(ct)).ShouldBeFalse();
    }

    /// <summary>One that stopped on its way, as a focuser does that lives on its USB cable, still counts as it did and is told to go on.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AFocuserThatStoppedOnItsWayIsToldAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await FocuserAtAThousandAsync(ct);
        await ctx.Session.MoveFocuserAsync(ctx.Focuser, 1100, ct);
        UnplugForAMoment(ctx.Focuser, async c =>
        {
            await ctx.Focuser.BeginHaltAsync(c);
            ctx.Focuser.CountsFrom(1040);
        });

        await ctx.Session.MoveFocuserAsync(ctx.Focuser, 1100, ct);
        ctx.Focuser.Openings.ShouldBe((1, 1), "premise");
        while (await ctx.Focuser.GetIsMovingAsync(ct))
        {
            await ctx.TimeProvider.SleepAsync(OneSecond, ct);
        }

        (await ctx.Focuser.GetPositionAsync(ct)).ShouldBe(1100);
    }

    #endregion
}

using Shouldly;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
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
        var ctx = await SessionTestHelper.CreateSessionAsync(output, cancellationToken: ct,
            mountLimits: new MountLimitConfiguration(Enabled: true, HorizonResponse: MountLimitResponse.Park));
        var (mount, ra) = await PointAsync(ctx, ct);
        UnplugForAMoment(mount, c => mount.SetPositionAsync(ra, -80, c));

        await Should.NotThrowAsync(async () => await ctx.Session.PollDeviceStatesAsync(ct));

        ctx.Session.PositionLostEndsRun.ShouldBeTrue();
        (await mount.AtParkAsync(ct)).ShouldBeFalse("what it says of itself is below the horizon limit, which would park it from where it is not");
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
        UnplugForAMoment(ctx.Focuser, _ =>
        {
            ctx.Focuser.CountsFrom(1040);
            return ValueTask.CompletedTask;
        });

        await ctx.Session.MoveFocuserAsync(ctx.Focuser, 1100, ct);
        while (await ctx.Focuser.GetIsMovingAsync(ct))
        {
            await ctx.TimeProvider.SleepAsync(OneSecond, ct);
        }

        (await ctx.Focuser.GetPositionAsync(ct)).ShouldBe(1100);
    }

    #endregion
}

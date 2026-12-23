using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Pins <see cref="MountLimitWatcher"/> -- P3 of <c>docs/plans/mount-safety-limits.md</c>, the half
/// that protects a mount with no session running. <see cref="SessionMountLimitTests"/> pins the
/// session-scoped half (P2); this is deliberately a separate, session-free suite, since the whole
/// point of this class is that it works when there is no <see cref="Session"/> to drive.
/// </summary>
public class MountLimitWatcherTests
{
    private static readonly Uri MountUri = new Uri("Mount://FakeDevice/FakeMount1");

    /// <summary>Warn at 5 min past the meridian, act at 10 by stopping tracking.</summary>
    private static MountLimitConfiguration StopTrackingPastTheMeridian => new MountLimitConfiguration(
        Enabled: true,
        MeridianWarnMinutes: 5.0,
        MeridianActionExtraMinutes: 5.0,
        MeridianResponse: MountLimitResponse.StopTracking);

    private static IMountDriver MountAt(
        double hourAngleHours, bool isTracking = true, bool canPark = false,
        PointingState pointingState = PointingState.ThroughThePole, double? axisAngleDeg = null, bool canSetTracking = true)
    {
        var mount = Substitute.For<IMountDriver>();
        // Stated, as the pointing state is below: an unconfigured mock answers false, a mount that cannot stop tracking.
        mount.CanSetTracking.Returns(canSetTracking);
        mount.Name.Returns("FakeMount1");
        mount.Connected.Returns(true);
        mount.Logger.Returns(NullLogger.Instance);
        mount.GetHourAngleAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(hourAngleHours));
        // Configured explicitly, always. An unconfigured NSubstitute ValueTask<PointingState> returns
        // default, and default(PointingState) is Normal -- the FLIPPED state, in which the meridian limit
        // is silent -- so left to the default every "it stops the mount" case here would go green with
        // enforcement deleted. Through-the-pole (counterweight down, looking east, not yet flipped) is
        // the state in which tracking west carries the tube toward the pier.
        mount.GetSideOfPierAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(pointingState));
        // Measured, or the watcher rightly refuses to trust the state above (a computed one reads as
        // post-flip west of the meridian). An unconfigured mock returns default = None, which is also
        // untrusted -- so the flipped-mount test would go red on a missing line here, never green.
        mount.PointingStateSource.Returns(PointingStateSource.Measured);
        // Null is the interface default and the safe one here (no axis model -> hour-angle tier), unlike
        // the pointing state above, so a test that wants the mechanical tier opts in explicitly.
        mount.GetAxisAngleAsync(TelescopeAxis.Primary, Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(axisAngleDeg));
        mount.GetDeclinationAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(45.0));
        mount.IsTrackingAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(isTracking));
        mount.SetTrackingAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);
        mount.CanPark.Returns(canPark);
        mount.ParkAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);
        return mount;
    }

    private static (IDeviceHub Hub, IDeviceDiscovery Discovery) HubAndDiscoveryFor(
        IMountDriver mount, MountLimitConfiguration? limits, bool leased = false, double? siteLatitude = 45.0,
        Uri? profileMount = null)
    {
        var hub = Substitute.For<IDeviceHub>();
        hub.ConnectedDevices.Returns(new List<(Uri DeviceUri, IDeviceDriver Driver)> { (MountUri, mount) });
        hub.TryGetLease(MountUri, out Arg.Any<DeviceLease>()).Returns(leased);

        var discovery = Substitute.For<IDeviceDiscovery>();
        var profileData = new ProfileData(
            Mount: profileMount ?? MountUri,
            Guider: NoneDevice.Instance.DeviceUri,
            OTAs: [],
            SiteLatitude: siteLatitude,
            MountLimits: limits);
        var profile = new Profile(Guid.NewGuid(), "Test profile", profileData);
        discovery.RegisteredDevices(DeviceType.Profile).Returns(new DeviceBase[] { profile });

        return (hub, discovery);
    }

    private static MountLimitWatcher WatcherFor(IDeviceHub hub, IDeviceDiscovery discovery)
        => new MountLimitWatcher(hub, discovery, Substitute.For<ITimeProvider>(), NullLogger<MountLimitWatcher>.Instance);

    [Fact]
    public async Task AMountWithinItsLimitsIsLeftAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        // 1 min east of the meridian: approaching, but not even at the warn threshold.
        var mount = MountAt(hourAngleHours: -1.0 / 60.0);
        var (hub, discovery) = HubAndDiscoveryFor(mount, StopTrackingPastTheMeridian);

        await WatcherFor(hub, discovery).TickAsync(ct);

        await mount.DidNotReceive().SetTrackingAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AMountThatHasFlippedIsLeftAloneHoweverFarPastTheMeridianItTracks()
    {
        var ct = TestContext.Current.CancellationToken;
        // Normal = counterweight down while looking west = AFTER the flip. Tracking west from there moves
        // the tube away from the pier; the hour-angle-only first cut stopped this rig 30 min post-flip.
        var mount = MountAt(hourAngleHours: 1.0, pointingState: PointingState.Normal);
        var (hub, discovery) = HubAndDiscoveryFor(mount, StopTrackingPastTheMeridian);

        await WatcherFor(hub, discovery).TickAsync(ct);

        await mount.DidNotReceive().SetTrackingAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnAxisAngleWinsOverTheHourAngleInEitherDirection()
    {
        var ct = TestContext.Current.CancellationToken;

        // Sky says 60 min past and not flipped; the axis says counterweight down. Left alone.
        var safeAxis = MountAt(hourAngleHours: 1.0, axisAngleDeg: 45.0);
        var (hub1, discovery1) = HubAndDiscoveryFor(safeAxis, StopTrackingPastTheMeridian);
        await WatcherFor(hub1, discovery1).TickAsync(ct);
        await safeAxis.DidNotReceive().SetTrackingAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());

        // Sky says 1 min east of the meridian (clear); the axis says counterweight 15 deg up. Stopped.
        var upAxis = MountAt(hourAngleHours: -1.0 / 60.0, axisAngleDeg: 105.0);
        var (hub2, discovery2) = HubAndDiscoveryFor(upAxis, StopTrackingPastTheMeridian);
        await WatcherFor(hub2, discovery2).TickAsync(ct);
        await upAxis.Received(1).SetTrackingAsync(false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AComputedPointingStateIsNotTrustedSoAComputedNormalStillStops()
    {
        var ct = TestContext.Current.CancellationToken;
        // The LX200-base shape: Normal derived from HA >= 0, a prediction that the firmware flipped. The
        // watcher must fall back to the hour angle and stop, not read "post-flip" and stay silent.
        var mount = MountAt(hourAngleHours: 1.0, pointingState: PointingState.Normal);
        mount.PointingStateSource.Returns(PointingStateSource.Computed);
        var (hub, discovery) = HubAndDiscoveryFor(mount, StopTrackingPastTheMeridian);

        await WatcherFor(hub, discovery).TickAsync(ct);

        await mount.Received(1).SetTrackingAsync(false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AProfileWhoseMountUriDiffersOnlyInItsQueryIsStillThisMountsProfile()
    {
        var ct = TestContext.Current.CancellationToken;
        // The hub keys a connected device by scheme + host + path; re-discovery and reconciliation rewrite
        // the query. Whole-URI equality here skipped the profile -- and the limit -- silently.
        var mount = MountAt(hourAngleHours: 1.0);
        var (hub, discovery) = HubAndDiscoveryFor(
            mount, StopTrackingPastTheMeridian, profileMount: new Uri("Mount://FakeDevice/FakeMount1?latitude=48.2&port=SkyWatcher"));

        await WatcherFor(hub, discovery).TickAsync(ct);

        await mount.Received(1).SetTrackingAsync(false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PastTheWarnThresholdItWarnsAndDoesNotTouchTheMount()
    {
        var ct = TestContext.Current.CancellationToken;
        // 7 min past the meridian: over the 5 min warn threshold, under the 10 min action one.
        var mount = MountAt(hourAngleHours: 7.0 / 60.0);
        var (hub, discovery) = HubAndDiscoveryFor(mount, StopTrackingPastTheMeridian);

        await WatcherFor(hub, discovery).TickAsync(ct);

        await mount.DidNotReceive().SetTrackingAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// #1483: a tracker with no tracking-off (the SkyGuider Pro) is not asked for a stop it cannot make, and the log says
    /// it is still turning, not that tracking was stopped. Its driver used to take the call and do nothing.
    /// </summary>
    [Fact]
    public async Task AMountThatCannotStopTrackingIsNotAskedToAndIsNotSaidToHaveStopped()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = MountAt(hourAngleHours: 1.0, canSetTracking: false);
        var parkAtTheLimit = StopTrackingPastTheMeridian with { MeridianResponse = MountLimitResponse.Park };
        var (hub, discovery) = HubAndDiscoveryFor(mount, parkAtTheLimit);
        var log = new RecordingWatcherLogger();
        var watcher = new MountLimitWatcher(hub, discovery, Substitute.For<ITimeProvider>(), log);

        await watcher.TickAsync(ct);

        await mount.DidNotReceive().SetTrackingAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
        // One line, read by the words of the line that acts and not only by the verdict's, which an earlier line of the
        // log already held: deleting the last line then left this test green (#2333).
        log.Inner.Messages.ShouldContain(static m => m.Contains("cannot be stopped on command")
            && m.Contains("No command is sent: the configured response is Park, which this mount cannot carry out."));
        log.Inner.Messages.Count(static m => m.Contains("cannot be stopped on command")).ShouldBe(1, "said once");
        log.Inner.Messages.ShouldNotContain(static m => m.Contains("Responding with"));
        log.Inner.Messages.ShouldNotContain(static m => m.Contains("tracking was stopped"));
        // What the Home card and the toast show is the verdict's own sentence, on the tick that acts and once latched.
        var acted = watcher.VerdictFor(MountUri);
        acted.MountCannotBeStopped.ShouldBeTrue();
        acted.Describe().ShouldStartWith("Stop the mount by hand.");

        await watcher.TickAsync(ct);

        var latched = watcher.VerdictFor(MountUri);
        latched.Latched.ShouldBeTrue("premise: still in the limit, already acted");
        latched.Describe().ShouldContain("still turning");
        latched.Describe().ShouldNotContain("tracking is stopped");
    }

    /// <summary>
    /// A mount that cannot switch its tracking but can park, with the limit set to park: it is parked, so it is not
    /// turning, and nothing says it has to be stopped by hand.
    /// </summary>
    [Fact]
    public async Task AMountThatCannotStopTrackingButIsParkedByTheLimitIsNotSaidToBeTurning()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = MountAt(hourAngleHours: 1.0, canPark: true, canSetTracking: false);
        var (hub, discovery) = HubAndDiscoveryFor(mount, StopTrackingPastTheMeridian with { MeridianResponse = MountLimitResponse.Park });
        var log = new RecordingWatcherLogger();
        var watcher = new MountLimitWatcher(hub, discovery, Substitute.For<ITimeProvider>(), log);

        await watcher.TickAsync(ct);

        await mount.DidNotReceive().SetTrackingAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await mount.Received(1).ParkAsync(Arg.Any<CancellationToken>());
        watcher.VerdictFor(MountUri).MountCannotBeStopped.ShouldBeFalse();
        log.Inner.Messages.ShouldNotContain(static m => m.Contains("still turning"));
        log.Inner.Messages.ShouldContain(static m => m.Contains("Responding with Park."));
    }

    private sealed class RecordingWatcherLogger : Microsoft.Extensions.Logging.ILogger<MountLimitWatcher>
    {
        public RecordingLogger Inner { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Inner.Log(logLevel, eventId, state, exception, formatter);
    }

    [Fact]
    public async Task PastTheActionThresholdTheMountIsStopped()
    {
        var ct = TestContext.Current.CancellationToken;
        // 15 min past the meridian, comfortably beyond the 10 min action threshold.
        var mount = MountAt(hourAngleHours: 1.0);
        var (hub, discovery) = HubAndDiscoveryFor(mount, StopTrackingPastTheMeridian);

        await WatcherFor(hub, discovery).TickAsync(ct);

        await mount.Received(1).SetTrackingAsync(false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheActionFiresOnceAndThenLatchesUntilClear()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = MountAt(hourAngleHours: 1.0);
        var (hub, discovery) = HubAndDiscoveryFor(mount, StopTrackingPastTheMeridian);
        var watcher = WatcherFor(hub, discovery);

        await watcher.TickAsync(ct);
        await mount.Received(1).SetTrackingAsync(false, Arg.Any<CancellationToken>());

        // The mount is still past the limit (tracking is a fake stub, not a real state machine), and
        // the poll runs continuously. Without the latch this re-issues the stop (and, for Park,
        // re-commands the park slew) every tick forever. Exactly one call must have happened by now.
        await watcher.TickAsync(ct);
        await mount.Received(1).SetTrackingAsync(false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheLatestVerdictIsPublishedPerMountAndForgottenOnceTheMountIsNoLongerWatched()
    {
        // The surfacing seam (VerdictFor): the first live run stopped a manually slewed mount and the GUI
        // showed nothing -- the verdict lived only in the log. A host with no session reads it from here.
        var ct = TestContext.Current.CancellationToken;
        var mount = MountAt(hourAngleHours: 1.0);
        var (hub, discovery) = HubAndDiscoveryFor(mount, StopTrackingPastTheMeridian);
        var watcher = WatcherFor(hub, discovery);
        watcher.VerdictFor(MountUri).ShouldBe(MountLimitVerdict.Clear, "nothing evaluated yet");

        await watcher.TickAsync(ct);
        var acted = watcher.VerdictFor(MountUri);
        acted.Kind.ShouldBe(MountLimitKind.Meridian);
        acted.Response.ShouldBe(MountLimitResponse.StopTracking);
        acted.Latched.ShouldBeFalse("the tick that acts reports the action it took");

        await watcher.TickAsync(ct);
        var latched = watcher.VerdictFor(MountUri);
        latched.Latched.ShouldBeTrue("still in the limit, already acted");
        latched.Describe().ShouldContain("already acted");
        watcher.VerdictFor(new Uri(MountUri + "?port=COM9")).Latched.ShouldBeTrue("the query is not part of a mount's identity");

        // A session takes the lease: the watcher steps back and stops answering for the mount at once.
        hub.TryGetLease(MountUri, out Arg.Any<DeviceLease>()).Returns(true);
        await watcher.TickAsync(ct);
        watcher.VerdictFor(MountUri).ShouldBe(MountLimitVerdict.Clear, "a verdict must not outlive the tick that produced it");
    }

    /// <summary>
    /// A mount that cannot be read has not left its limit. A tick without an answer cleared the verdict and the latch with it, so the operator read that all was
    /// well, and the next tick that got through commanded the same stop, or the same park, again.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATickThatCannotReadTheMountLeavesTheVerdictAndTheLatchStanding(bool onlyWhereItPoints)
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = MountAt(hourAngleHours: 1.0);
        var (hub, discovery) = HubAndDiscoveryFor(mount, StopTrackingPastTheMeridian);
        var watcher = WatcherFor(hub, discovery);
        await watcher.TickAsync(ct);
        await watcher.TickAsync(ct);
        var standing = watcher.VerdictFor(MountUri);
        (standing.Kind, standing.Latched).ShouldBe((MountLimitKind.Meridian, true), "premise: in the limit, and already stopped");

        mount.GetHourAngleAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromException<double>(new IOException("no answer")));
        mount.GetDeclinationAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromException<double>(new IOException("no answer")));
        if (!onlyWhereItPoints)
        {
            mount.IsTrackingAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromException<bool>(new IOException("no answer")));
        }
        await watcher.TickAsync(ct);
        watcher.VerdictFor(MountUri).ShouldBe(standing);

        mount.GetHourAngleAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(1.0));
        mount.GetDeclinationAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(45.0));
        mount.IsTrackingAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(true));
        await watcher.TickAsync(ct);
        await mount.Received(1).SetTrackingAsync(false, Arg.Any<CancellationToken>());
    }

    /// <summary>"Not tracking" switches the horizon limit off, so a mount that does not say whether it tracks is taken to do what it did when it last said so.</summary>
    [Fact]
    public async Task AMountThatDoesNotSayWhetherItTracksIsTakenToGoOnAsItWas()
    {
        var ct = TestContext.Current.CancellationToken;
        // East of the meridian and clear of its limit: the horizon alone is what this mount can meet.
        var mount = MountAt(hourAngleHours: -1.0);
        var (hub, discovery) = HubAndDiscoveryFor(mount, new MountLimitConfiguration(Enabled: true));
        var watcher = WatcherFor(hub, discovery);
        await watcher.TickAsync(ct);
        watcher.VerdictFor(MountUri).IsBreached.ShouldBeFalse("premise: high up, and tracking");

        // West and sinking, and from now on the mount does not say whether it tracks.
        mount.GetHourAngleAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(9.0));
        mount.GetSideOfPierAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(PointingState.Normal));
        mount.IsTrackingAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromException<bool>(new IOException("no answer")));
        await watcher.TickAsync(ct);

        watcher.VerdictFor(MountUri).Kind.ShouldBe(MountLimitKind.Horizon);
    }

    /// <summary>A mount that stands past its limit goes no further: it is reported, and stopped once it tracks there.</summary>
    [Fact]
    public async Task AMountAtRestPastItsLimitIsLeftAloneUntilItTracks()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = MountAt(hourAngleHours: 1.0, isTracking: false);
        var (hub, discovery) = HubAndDiscoveryFor(mount, StopTrackingPastTheMeridian);
        var watcher = WatcherFor(hub, discovery);

        await watcher.TickAsync(ct);
        await mount.DidNotReceive().SetTrackingAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
        watcher.VerdictFor(MountUri).MountDoesNotTrack.ShouldBeTrue();

        mount.IsTrackingAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(true));
        await watcher.TickAsync(ct);
        await mount.Received(1).SetTrackingAsync(false, Arg.Any<CancellationToken>());
        watcher.VerdictFor(MountUri).MountDoesNotTrack.ShouldBeFalse();
    }

    /// <summary>The goto that takes a mount out of its limit is left alone, and ended where it comes to the limit on the other side.</summary>
    [Fact]
    public async Task AGotoIsEndedWhereItComesToTheLimitAndNotWhereItLeavesIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = MountAt(hourAngleHours: 1.0, isTracking: false, axisAngleDeg: 105.0);
        var slewing = false;
        var axis = 105.0;
        mount.IsSlewingAsync(Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(slewing));
        mount.GetAxisAngleAsync(TelescopeAxis.Primary, Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult<double?>(axis));
        mount.When(m => m.AbortSlewAsync(Arg.Any<CancellationToken>())).Do(_ => slewing = false);
        var (hub, discovery) = HubAndDiscoveryFor(mount, StopTrackingPastTheMeridian);
        var watcher = WatcherFor(hub, discovery);
        await watcher.TickAsync(ct);

        slewing = true;
        foreach (var onItsWay in (double[])[104.0, 95.0, 45.0, -45.0])
        {
            axis = onItsWay;
            await watcher.TickAsync(ct);
        }
        await mount.DidNotReceive().AbortSlewAsync(Arg.Any<CancellationToken>());
        await mount.DidNotReceive().SetTrackingAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());

        axis = -95.0;
        await watcher.TickAsync(ct);
        await mount.Received(1).AbortSlewAsync(Arg.Any<CancellationToken>());
        await mount.Received(1).SetTrackingAsync(false, Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Without an axis to read, a goto is judged where it lands: on its way the hour angle and the pier side do not belong together. A mount that does not say
    /// whether it slews has not landed.
    /// </summary>
    [Fact]
    public async Task WithoutAnAxisAGotoIsJudgedWhereItLands()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = MountAt(hourAngleHours: 1.0);
        var (hub, discovery) = HubAndDiscoveryFor(mount, StopTrackingPastTheMeridian);
        var watcher = WatcherFor(hub, discovery);

        mount.IsSlewingAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(true));
        await watcher.TickAsync(ct);
        mount.IsSlewingAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromException<bool>(new IOException("no answer")));
        await watcher.TickAsync(ct);
        await mount.DidNotReceive().SetTrackingAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());

        mount.IsSlewingAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(false));
        await watcher.TickAsync(ct);
        await mount.Received(1).SetTrackingAsync(false, Arg.Any<CancellationToken>());
    }

    /// <summary>A goto that lands while the mount is being read: the hour angle is still of the west, the pier side is of the east already.</summary>
    [Fact]
    public async Task AGotoThatLandsWhileTheMountIsReadIsJudgedAtTheNextTick()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = MountAt(hourAngleHours: 1.0, pointingState: PointingState.Normal);
        var slewing = true;
        mount.IsSlewingAsync(Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(slewing));
        mount.GetHourAngleAsync(Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult(slewing ? 1.0 : -1.0));
        mount.GetSideOfPierAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            slewing = false;
            return ValueTask.FromResult(PointingState.ThroughThePole);
        });
        var (hub, discovery) = HubAndDiscoveryFor(mount, StopTrackingPastTheMeridian);
        var watcher = WatcherFor(hub, discovery);

        await watcher.TickAsync(ct);
        slewing.ShouldBeFalse("premise: it landed as the pier side was asked for");
        await watcher.TickAsync(ct);

        await mount.DidNotReceive().SetTrackingAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
        watcher.VerdictFor(MountUri).ShouldBe(MountLimitVerdict.Clear);
    }

    /// <summary>A goto leaves a low place through low places, which is not what the horizon limit is for.</summary>
    [Fact]
    public async Task AGotoPastALowPlaceIsLeftAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        // 8 degrees up in the north west, on a mount that says it tracks on its way too.
        var mount = MountAt(hourAngleHours: 9.0, pointingState: PointingState.Normal, axisAngleDeg: 45.0);
        var (hub, discovery) = HubAndDiscoveryFor(mount, new MountLimitConfiguration(Enabled: true));
        var watcher = WatcherFor(hub, discovery);

        mount.IsSlewingAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(true));
        await watcher.TickAsync(ct);
        watcher.VerdictFor(MountUri).ShouldBe(MountLimitVerdict.Clear);

        mount.IsSlewingAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(false));
        await watcher.TickAsync(ct);
        watcher.VerdictFor(MountUri).Kind.ShouldBe(MountLimitKind.Horizon);
    }

    /// <summary>A stop that gets lost is told again at the next tick, and latched once it got there.</summary>
    [Fact]
    public async Task AStopThatGetsLostIsToldAgainAtTheNextTick()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = MountAt(hourAngleHours: 1.0);
        var getsLost = true;
        mount.SetTrackingAsync(false, Arg.Any<CancellationToken>())
            .Returns(_ => getsLost ? ValueTask.FromException(new IOException("no answer")) : ValueTask.CompletedTask);
        var (hub, discovery) = HubAndDiscoveryFor(mount, StopTrackingPastTheMeridian);
        var watcher = WatcherFor(hub, discovery);
        await watcher.TickAsync(ct);

        getsLost = false;
        mount.ClearReceivedCalls();
        await watcher.TickAsync(ct);
        await watcher.TickAsync(ct);

        await mount.Received(1).SetTrackingAsync(false, Arg.Any<CancellationToken>());
        watcher.VerdictFor(MountUri).Latched.ShouldBeTrue();
    }

    /// <summary>What the limit did about a mount before a run says nothing of how the run left it.</summary>
    [Fact]
    public async Task AMountThatComesBackFromARunPastItsLimitIsStoppedAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = MountAt(hourAngleHours: 1.0);
        var (hub, discovery) = HubAndDiscoveryFor(mount, StopTrackingPastTheMeridian);
        var watcher = WatcherFor(hub, discovery);
        await watcher.TickAsync(ct);

        hub.TryGetLease(MountUri, out Arg.Any<DeviceLease>()).Returns(true);
        await watcher.TickAsync(ct);
        hub.TryGetLease(MountUri, out Arg.Any<DeviceLease>()).Returns(false);
        mount.ClearReceivedCalls();
        await watcher.TickAsync(ct);

        await mount.Received(1).SetTrackingAsync(false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LimitsThatAreNotConfiguredDoNothingAtAll()
    {
        var ct = TestContext.Current.CancellationToken;
        // A profile that never configured limits deserialises to null. Well past where the limit
        // above would have acted, and nothing happens -- opt-in is the point.
        var mount = MountAt(hourAngleHours: 1.0);
        var (hub, discovery) = HubAndDiscoveryFor(mount, limits: null);

        await WatcherFor(hub, discovery).TickAsync(ct);

        await mount.DidNotReceive().SetTrackingAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ADisabledConfigurationIsAlsoInert()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = MountAt(hourAngleHours: 1.0);
        var (hub, discovery) = HubAndDiscoveryFor(mount, StopTrackingPastTheMeridian with { Enabled = false });

        await WatcherFor(hub, discovery).TickAsync(ct);

        await mount.DidNotReceive().SetTrackingAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ALeasedMountIsNeverActedOnEvenPastTheLimit()
    {
        var ct = TestContext.Current.CancellationToken;
        // A session owns this mount and is already enforcing the same limit on its own poll; the
        // watcher acting too would be two actors racing the same axis. Deep past the action
        // threshold, and still nothing happens here.
        var mount = MountAt(hourAngleHours: 1.0);
        var (hub, discovery) = HubAndDiscoveryFor(mount, StopTrackingPastTheMeridian, leased: true);

        await WatcherFor(hub, discovery).TickAsync(ct);

        await mount.DidNotReceive().SetTrackingAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AMountWithNoMatchingProfileIsIgnored()
    {
        var ct = TestContext.Current.CancellationToken;
        var mount = MountAt(hourAngleHours: 1.0);
        var (hub, discovery) = HubAndDiscoveryFor(mount, StopTrackingPastTheMeridian);
        // Rewire the hub to a connected mount whose URI matches no profile at all.
        var otherUri = new Uri("Mount://FakeDevice/FakeMount2");
        hub.ConnectedDevices.Returns(new List<(Uri DeviceUri, IDeviceDriver Driver)> { (otherUri, mount) });
        hub.TryGetLease(otherUri, out Arg.Any<DeviceLease>()).Returns(false);

        await WatcherFor(hub, discovery).TickAsync(ct);

        await mount.DidNotReceive().SetTrackingAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ParkResponseParksAMountThatCanAndStopsOneThatCannot()
    {
        var ct = TestContext.Current.CancellationToken;
        var parkConfig = StopTrackingPastTheMeridian with { MeridianResponse = MountLimitResponse.Park };

        var parkableMount = MountAt(hourAngleHours: 1.0, canPark: true);
        var (parkHub, parkDiscovery) = HubAndDiscoveryFor(parkableMount, parkConfig);
        await WatcherFor(parkHub, parkDiscovery).TickAsync(ct);
        await parkableMount.Received(1).SetTrackingAsync(false, Arg.Any<CancellationToken>());
        await parkableMount.Received(1).ParkAsync(Arg.Any<CancellationToken>());

        var unparkableMount = MountAt(hourAngleHours: 1.0, canPark: false);
        var (noParkHub, noParkDiscovery) = HubAndDiscoveryFor(unparkableMount, parkConfig);
        await WatcherFor(noParkHub, noParkDiscovery).TickAsync(ct);
        await unparkableMount.Received(1).SetTrackingAsync(false, Arg.Any<CancellationToken>());
        await unparkableMount.DidNotReceive().ParkAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ANonMountDriverConnectedToTheHubIsIgnored()
    {
        var ct = TestContext.Current.CancellationToken;
        var camera = Substitute.For<IDeviceDriver>();
        camera.DriverType.Returns(DeviceType.Camera);

        var hub = Substitute.For<IDeviceHub>();
        hub.ConnectedDevices.Returns(new List<(Uri DeviceUri, IDeviceDriver Driver)> { (MountUri, camera) });
        var discovery = Substitute.For<IDeviceDiscovery>();
        discovery.RegisteredDevices(DeviceType.Profile).Returns(Array.Empty<DeviceBase>());

        // Must not throw casting the camera to IMountDriver, and must not call DiscoverOnlyDeviceType
        // pointlessly for every non-mount driver (it's only called once per tick regardless).
        await WatcherFor(hub, discovery).TickAsync(ct);

        await discovery.Received(1).DiscoverOnlyDeviceType(DeviceType.Profile, Arg.Any<CancellationToken>());
    }
}

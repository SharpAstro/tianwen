using Shouldly;
using System;
using System.Collections.Immutable;
using System.Collections.Specialized;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Focus;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Tests for WaitUntilTenMinutesBeforeAmateurAstroTwilightEndsAsync.
/// The method now waits until 10 minutes before the first scheduled observation
/// start time, rather than recomputing twilight from SOFA.
/// </summary>
[Collection("Scheduling")]
public class WaitForDarkTests(ITestOutputHelper output)
{
    [Fact(Timeout = 60_000)]
    public async Task GivenObservationAlreadyStartedWhenWaitForDarkThenSkipsImmediately()
    {
        // given: observation start was 30 min ago
        var now = new DateTimeOffset(2025, 12, 15, 20, 0, 0, TimeSpan.Zero);
        var obsStart = now - TimeSpan.FromMinutes(30);
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateSessionAsync(obsStart, now, ct);

        var before = ctx.TimeProvider.GetUtcNow();

        // when
        await ctx.Session.WaitUntilTenMinutesBeforeAmateurAstroTwilightEndsAsync(ct);

        // then
        var waited = ctx.TimeProvider.GetUtcNow() - before;
        output.WriteLine($"Waited: {waited}");
        waited.TotalMinutes.ShouldBeLessThan(1, "should skip when observation already started");
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenObservationIn2HoursWhenWaitForDarkThenWaitsCorrectDuration()
    {
        // given: observation starts in 2 hours
        var now = new DateTimeOffset(2025, 12, 15, 18, 0, 0, TimeSpan.Zero);
        var obsStart = now + TimeSpan.FromHours(2);
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateSessionAsync(obsStart, now, ct);

        var before = ctx.TimeProvider.GetUtcNow();

        // when
        await ctx.Session.WaitUntilTenMinutesBeforeAmateurAstroTwilightEndsAsync(ct);

        // then: should wait ~1h50m (2h - 10min)
        var waited = ctx.TimeProvider.GetUtcNow() - before;
        output.WriteLine($"Waited: {waited}");
        waited.TotalMinutes.ShouldBeGreaterThan(100, "should wait until 10min before start");
        waited.TotalMinutes.ShouldBeLessThan(120, "should not wait past observation start");
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenObservationIn5MinutesWhenWaitForDarkThenSkips()
    {
        // given: observation starts in 5 minutes (within the 10-min window)
        var now = new DateTimeOffset(2025, 12, 15, 20, 0, 0, TimeSpan.Zero);
        var obsStart = now + TimeSpan.FromMinutes(5);
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateSessionAsync(obsStart, now, ct);

        var before = ctx.TimeProvider.GetUtcNow();

        // when
        await ctx.Session.WaitUntilTenMinutesBeforeAmateurAstroTwilightEndsAsync(ct);

        // then: 5 min < 10 min buffer, diff is negative, should skip
        var waited = ctx.TimeProvider.GetUtcNow() - before;
        output.WriteLine($"Waited: {waited}");
        waited.TotalMinutes.ShouldBeLessThan(1, "should skip when within 10-min buffer");
    }

    /// <summary>A mount that was left tracking comes to its limits, and to the pier, in the hours a run waits for dark.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData(120)]
    [InlineData(-30)]
    public async Task AMountLeftTrackingRestsUntilTheRunNeedsIt(int minutesToTheFirstObservation)
    {
        var ct = TestContext.Current.CancellationToken;
        var now = new DateTimeOffset(2025, 12, 15, 18, 0, 0, TimeSpan.Zero);
        await using var ctx = await CreateSessionAsync(now.AddMinutes(minutesToTheFirstObservation), now, ct);
        await ctx.Mount.SetTrackingAsync(true, ct);
        await ctx.Session.PollDeviceStatesAsync(ct); // as the run does before it waits

        await ctx.Session.WaitUntilTenMinutesBeforeAmateurAstroTwilightEndsAsync(ct);

        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse();
        await ctx.Session.PollDeviceStatesAsync(ct);
        await ctx.Session.PollDeviceStatesAsync(ct);
        ctx.Session.MountState.IsTracking.ShouldBeFalse();
        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse("the run stopped it, not a limit of its own");
    }

    /// <summary>A mount that stands past its limit, where the node stopped it in the evening, goes no further, and is no reason not to wait for dark.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatStandsPastItsLimitWaitsForDark()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = new DateTimeOffset(2025, 12, 15, 18, 0, 0, TimeSpan.Zero);
        await using var ctx = await CreateSessionAsync(now.AddHours(2), now, ct, new MountLimitConfiguration(Enabled: true));
        await ctx.Mount.SyncRaDecAsync(CoordinateUtils.ConditionRA(await ctx.Mount.GetSiderealTimeAsync(ct) - 1), 20.0, ct);
        await ctx.Mount.SetSideOfPierAsync(PointingState.ThroughThePole, ct);

        await ctx.Session.WaitUntilTenMinutesBeforeAmateurAstroTwilightEndsAsync(ct);

        ctx.Session.MountLimitVerdict.MountDoesNotTrack.ShouldBeTrue("premise: past its limit, and at rest");
        (ctx.TimeProvider.GetUtcNow() - now).TotalMinutes.ShouldBe(110, 2);
    }

    /// <summary>A mount that was aimed by hand would lose what it is aimed at, and there is no goto to find it again: it tracks on, though it could be stopped.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatWasAimedByHandTracksOn()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = new DateTimeOffset(2025, 12, 15, 18, 0, 0, TimeSpan.Zero);
        await using var ctx = await CreateSessionAsync(now.AddHours(2), now, ct);
        ctx.Mount.ShouldBeOfType<FakeMountDriver>().CanSlewAsync = false;
        ctx.Session.MountPointsWithoutGoto.ShouldBeTrue("premise");
        ctx.Mount.CanSetTracking.ShouldBeTrue("premise: it could be stopped");
        await ctx.Mount.SetTrackingAsync(true, ct);

        await ctx.Session.WaitUntilTenMinutesBeforeAmateurAstroTwilightEndsAsync(ct);

        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeTrue();
    }

    /// <summary>A mount with no tracking-off tracks on through the wait: its limits are kept there, and the run ends with what it came to.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatCannotBeStoppedEndsTheRunWhereItComesToItsLimit()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = new DateTimeOffset(2025, 12, 15, 14, 0, 0, TimeSpan.Zero);
        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output,
            observations: [new ScheduledObservation(
                new Target(6.75, 16.7, "M42", null),
                now.AddHours(6),
                TimeSpan.FromMinutes(30),
                AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(TimeSpan.FromSeconds(120)),
                Gain: 0,
                Offset: 0)],
            now: now,
            mountLimits: new MountLimitConfiguration(Enabled: true),
            cancellationToken: ct);
        ctx.Mount.ShouldBeOfType<FakeMountDriver>().CanSetTracking = false;
        // On the meridian: 40 minutes from the limit.
        await ctx.Mount.SyncRaDecAsync(await ctx.Mount.GetSiderealTimeAsync(ct), 20.0, ct);
        await ctx.Mount.SetTrackingAsync(true, ct);

        var ended = await Should.ThrowAsync<SessionFailedException>(
            async () => await ctx.Session.WaitUntilTenMinutesBeforeAmateurAstroTwilightEndsAsync(ct));

        ended.Message.ShouldStartWith("Stop the mount by hand. Meridian limit reached");
        (ctx.TimeProvider.GetUtcNow() - now).ShouldBeLessThan(TimeSpan.FromHours(1), "said as it comes there, not once it is dark");
    }

    private static async Task<SessionTestContext> CreateSessionAsync(
        DateTimeOffset observationStart, DateTimeOffset now, CancellationToken ct, MountLimitConfiguration? mountLimits = null)
    {
        var timeProvider = new FakeTimeProviderWrapper(now);
        var external = new FakeExternal(null!, timeProvider);
        var sp = external.BuildServiceProvider();

        var cameraDevice = new FakeDevice(DeviceType.Camera, 1);
        var focuserDevice = new FakeDevice(DeviceType.Focuser, 1);
        var camera = new Camera(cameraDevice, sp);
        var focuser = new Focuser(focuserDevice, sp);

        await camera.Driver.ConnectAsync(ct);
        await focuser.Driver.ConnectAsync(ct);

        var cameraDriver = (FakeCameraDriver)camera.Driver;
        cameraDriver.BinX = 1;
        cameraDriver.NumX = 512;
        cameraDriver.NumY = 512;

        var ota = new OTA("Test Telescope", 1000, camera, Cover: null, focuser,
            new FocusDirection(PreferOutward: true, OutwardIsPositive: true),
            FilterWheel: null, Switches: null);

        var mountDevice = new FakeDevice(DeviceType.Mount, 1,
            new NameValueCollection { { "latitude", "48.2" }, { "longitude", "16.3" } });
        var guiderDevice = new FakeDevice(DeviceType.Guider, 1);
        var mount = new Mount(mountDevice, sp);
        var guider = new Guider(guiderDevice, sp);

        await mount.Driver.ConnectAsync(ct);
        await mount.Driver.SetUTCDateAsync(now.UtcDateTime, ct);

        var setup = new Setup(mount, guider, new GuiderSetup(), [ota], MountLimits: mountLimits);
        var plateSolver = new FakePlateSolver();
        var config = SessionTestHelper.DefaultConfiguration;

        var observations = new[]
        {
            new ScheduledObservation(
                new Target(6.75, 16.7, "M42", null),
                observationStart,
                TimeSpan.FromMinutes(30),
                AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(TimeSpan.FromSeconds(120)),
                Gain: 0,
                Offset: 0
            )
        };

        var session = new Session(setup, config, plateSolver, external, sp, new ScheduledObservationTree(observations));

        return new SessionTestContext(session, external, timeProvider, cameraDriver, (FakeFocuserDriver)focuser.Driver, mount.Driver);
    }
}

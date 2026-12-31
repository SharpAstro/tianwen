using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry.Focus;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Devices.Usb;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing;
using TianWen.Lib.Tests;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// Bottom-up tests for Session lifecycle, timing, and calibration methods.
/// All tests use the standard fake devices with Cover=null (no cover driver needed).
/// Site: Vienna 48.2°N, 16.3°E.
/// Winter tests use Dec 15 22:00 UTC (long, unambiguous astronomical night).
/// </summary>
[Collection("Session")]
public class SessionLifecycleTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset WinterNight = new(2025, 12, 15, 22, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Starts <paramref name="start"/>'s work and moves the fake clock until it is done, this pump being the only thread that does;
    /// gives back the finished task, for its result or its exception.
    /// </summary>
    /// <remarks>
    /// These tests used to sleep on the clock in a loop of their own beside the session, which then moved it as well. Only one thread at a
    /// time fires a fake clock's timers, and an advance made meanwhile on another returns without firing any: held up in the middle of one,
    /// the test let the session run through all 1,000 of its waits for a cover in 7 ms, before the timer that opens it had fired (#2462).
    /// </remarks>
    private static async Task<TTask> PumpedAsync<TTask>(FakeTimeProviderWrapper clock, Func<TTask> start, CancellationToken ct, Func<bool>? clockHeld = null)
        where TTask : Task
    {
        clock.ExternalTimePump = true;
        try
        {
            var work = start();
            await clock.PumpUntilCompletedAsync(work, TimeSpan.FromHours(4), clockHeld: clockHeld, cancellationToken: ct);
            return work;
        }
        finally
        {
            clock.ExternalTimePump = false;
        }
    }

    // --- SessionEndTimeAsync ---

    [Fact(Timeout = 120_000)]
    public async Task GivenWinterNightWhenSessionEndTimeThenReturnsNextMorningTwilight()
    {
        // Dec 15, 22:00 UTC from Vienna; astronomical twilight rise on Dec 16 ~05:00–06:00 UTC
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);

        var startTime = ctx.TimeProvider.GetUtcNow().UtcDateTime;
        var endTime = await ctx.Session.SessionEndTimeAsync(startTime, ct);

        endTime.ShouldBeGreaterThan(startTime);
        var duration = endTime - startTime;
        duration.TotalHours.ShouldBeGreaterThan(5, "winter night should be longer than 5 hours");
        duration.TotalHours.ShouldBeLessThan(12, "but shorter than 12 hours");

        output.WriteLine($"Start: {startTime:u}, End: {endTime:u}, Duration: {duration}");
    }

    [Fact(Timeout = 120_000)]
    public async Task GivenHighLatitudeSummerNoAstroDarkWhenSessionEndTimeThenFallsBackInsteadOfThrowing()
    {
        // 50.9N / 8.2E (the user's German test site) on the June solstice: the sun bottoms at
        // ~-15.7 deg, so astronomical twilight (-18) is NEVER reached. A bare
        // EventTimes(AstronomicalTwilight) call returns zero rise events -> the old code threw
        // "Failed to retrieve astro event time". CalculateNightWindow falls back to
        // amateur-astronomical/nautical twilight, so the session gets a real (short) night window
        // and runs instead of crashing.
        var ct = TestContext.Current.CancellationToken;
        var solsticeEvening = new DateTimeOffset(2026, 6, 20, 22, 0, 0, TimeSpan.FromHours(2)); // 22:00 CEST
        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, now: solsticeEvening, latitude: 50.9, longitude: 8.2, cancellationToken: ct);

        var startTime = ctx.TimeProvider.GetUtcNow().UtcDateTime;
        var endTime = await ctx.Session.SessionEndTimeAsync(startTime, ct); // must not throw

        endTime.ShouldBeGreaterThan(startTime);
        var duration = endTime - startTime;
        duration.TotalHours.ShouldBeGreaterThan(0.5, "a high-latitude summer night via the twilight fallback is still a real (if short) window");
        duration.TotalHours.ShouldBeLessThan(12, "and never a full astronomical night this far north at the solstice");

        output.WriteLine($"Start: {startTime:u}, End: {endTime:u}, Duration: {duration}");
    }

    // --- WaitUntilTenMinutesBeforeAmateurAstroTwilightEndsAsync ---

    [Fact(Timeout = 120_000)]
    public async Task GivenObservationAlreadyStartedWhenWaitForDarkThenReturnsImmediately()
    {
        // Observation started 30 minutes before the session's "now"; should skip immediately
        var ct = TestContext.Current.CancellationToken;
        var observations = new[]
        {
            new ScheduledObservation(
                new Target(3.7886, 24.1167, "M45", null),
                WinterNight - TimeSpan.FromMinutes(30), // started 30 min ago
                TimeSpan.FromMinutes(60),
                AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(TimeSpan.FromSeconds(120)),
                Gain: 0,
                Offset: 0
            )
        };
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, observations: observations, cancellationToken: ct);

        var timeBefore = ctx.TimeProvider.GetUtcNow();

        await ctx.Session.WaitUntilTenMinutesBeforeAmateurAstroTwilightEndsAsync(ct);

        var timeAfter = ctx.TimeProvider.GetUtcNow();
        var elapsed = timeAfter - timeBefore;
        elapsed.TotalSeconds.ShouldBeLessThan(1, "should return immediately when observation already started");
    }

    // --- CoolCamerasToAmbientAsync ---

    [Fact(Timeout = 120_000)]
    public async Task GivenCooledCameraWhenCoolToAmbientThenReturnsSuccess()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);

        // Cool camera down first using thresPower=80 (same as RunAsync) to fully ramp
        await ctx.Session.CoolCamerasToSetpointAsync(
            new SetpointTemp(-10, SetpointTempKind.Normal),
            CameraCoolingRamp.DefaultCoolingMaxRateCPerMinute * 2, 80, SetupointDirection.Down, ct);

        var tempAfterCooldown = await ctx.Camera.GetCCDTemperatureAsync(ct);
        tempAfterCooldown.ShouldBeLessThan(0, "camera should be cooled below 0°C");

        // CoolCamerasToAmbientAsync warms back to heatsink temp (20°C)
        var result = await ctx.Session.CoolCamerasToAmbientAsync(CameraCoolingRamp.DefaultWarmingMaxRateCPerMinute * 2);

        result.ShouldBeTrue("ambient warmup should report success");

        var ambientTemp = await ctx.Camera.GetHeatSinkTemperatureAsync(ct);
        output.WriteLine($"After cooldown: {tempAfterCooldown:F1}°C, ambient={ambientTemp}°C");
    }

    // A camera with no heat sink (a QHY or ZWO body) used to answer NaN to an ambient setpoint, so a session never warmed it.
    [Theory(Timeout = 120_000)]
    [InlineData(true, 15.0)]   // the OTA's focuser (FakeFocuserDriver base temperature)
    [InlineData(false, 12.5)]  // no focuser: the profile's weather device (FakeWeatherDriver)
    public async Task GivenCameraWithoutHeatSinkWhenWarmUpThenItWarmsTowardTheRigAmbient(bool withFocuser, double expectedTargetC)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);
        ctx.Camera.HasHeatsink = false;

        var session = ctx.Session;
        if (!withFocuser)
        {
            var ota = session.Setup.Telescopes[0] with { Focuser = null };
            session = session with { Setup = session.Setup with { Telescopes = [ota] } };
        }

        (await session.ReadRigAmbientAsync(session.Setup.Telescopes[0], ct)).ShouldBe(expectedTargetC, 0.01);

        await session.CoolCamerasToSetpointAsync(
            new SetpointTemp(-10, SetpointTempKind.Normal),
            CameraCoolingRamp.DefaultWarmingMaxRateCPerMinute * 2, 80, SetupointDirection.Down, ct);
        (await ctx.Camera.GetCCDTemperatureAsync(ct)).ShouldBeLessThan(0);

        var result = await session.CoolCamerasToAmbientAsync(CameraCoolingRamp.DefaultWarmingMaxRateCPerMinute * 2);

        result.ShouldBeTrue();
        var warmed = await ctx.Camera.GetCCDTemperatureAsync(ct);
        output.WriteLine($"Warmed to {warmed:F1} C, rig ambient {expectedTargetC} C");
        warmed.ShouldBe(expectedTargetC, 1.5, "the warm-up aims for the rig's ambient, not NaN (nothing) and not +25 C");
    }

    // --- CalibrateGuiderAsync ---

    // Both hemispheres: Vienna (northern) and Melbourne (southern). The calibration must slew
    // EAST of the meridian (before crossing) in BOTH, so the GEM stays on its pre-flip pier side
    // for the whole calibration. "East/before crossing" is HA < 0 in either hemisphere (the
    // convention is absolute); only the apparent left/right motion mirrors south of the equator.
    [Theory(Timeout = 120_000)]
    [InlineData(48.2, 16.3)]                  // Vienna, northern
    [InlineData(-37.8743502, 145.1668205)]    // Melbourne, southern
    public async Task GivenConnectedMountWhenCalibrateGuiderThenSlewsEastOfMeridianAndStartsGuiding(double latitude, double longitude)
    {
        // Use winter night when dec=0 near meridian is well above horizon. dec=0 culminates at a
        // fixed altitude (90 - |lat|) regardless of season, so it is well clear of the horizon from
        // both sites, and CalibrateGuiderAsync does not gate on darkness.
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, now: WinterNight, latitude: latitude, longitude: longitude, cancellationToken: ct);

        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);

        // Run calibration: slews 30 min east of meridian at dec=0, then starts guiding
        var calibrateTask = await PumpedAsync(ctx.TimeProvider, () => ctx.Track(Task.Run(async () => await ctx.Session.CalibrateGuiderAsync(ctx.Token), ctx.Token)), ct);

        calibrateTask.IsCompleted.ShouldBeTrue("CalibrateGuiderAsync should complete within timeout");
        await calibrateTask; // propagate any exceptions

        // The calibration target must sit EAST of the meridian (HA < 0): it is approaching the
        // meridian but has not crossed it, so the mount stays on its pre-flip pier side. Assert the
        // COMMANDED hour angle the fake mount captured at slew time -- NOT the live HA read back
        // after calibration. The live read is clock-drift-exposed: HA = LST - RA grows with fake
        // time. While the clock still advanced itself here, the concurrent GuideStatsPoller
        // free-spun as the guider settle task waited for thread-pool scheduling, advancing fake
        // time 2s per iteration bounded only by CI load -- a loaded runner measured +0.94h (1.44h
        // of drift, ~2600 poller iterations) on a slew that correctly targeted -0.5h. The commanded
        // value is drift-immune and still pins the exact regression: the old bug commanded +0.5h,
        // WEST -- past the meridian on the opposite pier side -- failing this in BOTH hemispheres.
        var commandedHa = ((FakeMountDriver)ctx.Mount).LastCommandedHourAngle;
        output.WriteLine($"Commanded calibration hour angle: {commandedHa:F3}h ({(commandedHa < 0 ? "EAST, before crossing" : "WEST, after crossing")}) at lat={latitude}");
        commandedHa.ShouldBeLessThan(0.0, $"calibration must slew EAST of the meridian (HA < 0, before crossing), but commanded HA={commandedHa:F3}h");
        commandedHa.ShouldBe(-0.5, 0.1, $"calibration target should be ~30 min east of the meridian, but commanded HA={commandedHa:F3}h");

        // After calibration, guider should be guiding
        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        (await guider.IsGuidingAsync(ct)).ShouldBeTrue("guider should be guiding after calibration");

        output.WriteLine("Guider calibration completed successfully");
    }

    // --- InitialisationAsync ---

    [Fact(Timeout = 120_000)]
    public async Task GivenFreshSessionWhenInitialisationThenAllDevicesConnected()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);

        // Run initialisation: connects, unparks (no-op), sets UTC, cools to sensor temp, opens covers (null=ok)
        var initTask = await PumpedAsync(ctx.TimeProvider, () => ctx.Track(Task.Run(async () => await ctx.Session.InitialisationAsync(ctx.Token), ctx.Token)), ct);

        initTask.IsCompleted.ShouldBeTrue("InitialisationAsync should complete within timeout");
        var result = await initTask;

        result.ShouldBeTrue("initialisation should succeed");

        // Verify denormalized properties were set
        ctx.Camera.Telescope.ShouldBe("Test Telescope");
        ctx.Camera.FocalLength.ShouldBe(1000);
        ctx.Camera.Latitude.ShouldNotBeNull();
        ctx.Camera.Longitude.ShouldNotBeNull();

        output.WriteLine($"Camera: telescope={ctx.Camera.Telescope}, FL={ctx.Camera.FocalLength}, lat={ctx.Camera.Latitude}, lon={ctx.Camera.Longitude}");
    }

    // --- A parked mount: unparked by the run once the wait for dark is over, never during it, and only with UnparkMount on ---

    private static async Task<bool> InitialisationResultAsync(SessionTestContext ctx, CancellationToken ct)
    {
        var initTask = await PumpedAsync(ctx.TimeProvider, () => ctx.Track(Task.Run(async () => await ctx.Session.InitialisationAsync(ctx.Token), ctx.Token)), ct);
        return await initTask;
    }

    [Fact(Timeout = 120_000)]
    public async Task AParkedMountStaysParkedThroughInitialisationAndTheRunUnparksItWhenItFirstMovesIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);
        await ctx.Mount.ParkAsync(ct);

        (await InitialisationResultAsync(ctx, ct)).ShouldBeTrue();
        (await ctx.Mount.AtParkAsync(ct)).ShouldBeTrue("the evening wait keeps a parked mount parked (a small dome)");

        (await ctx.Session.UnparkForRunAsync(ct)).ShouldBeTrue();
        (await ctx.Mount.AtParkAsync(ct)).ShouldBeFalse("the run unparks it once it first moves it, as N.I.N.A. does on a sequence start");
    }

    [Fact(Timeout = 120_000)]
    public async Task AParkedMountWithUnparkMountOffEndsTheRunAtItsStartSayingWhy()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, now: WinterNight, configuration: SessionTestHelper.DefaultConfiguration with { UnparkMount = false }, cancellationToken: ct);
        await ctx.Mount.ParkAsync(ct);

        (await InitialisationResultAsync(ctx, ct)).ShouldBeFalse("a run that may not unpark fails at once, not after hours of waiting for dark");
        ctx.Session.FailureReason.ShouldNotBeNull().ShouldContain("Unpark Mount is off");
        (await ctx.Mount.AtParkAsync(ct)).ShouldBeTrue();
    }

    /// <summary>
    /// A mount that does not say whether it is parked was taken for one that is not, by an ASCOM driver, and moved; any other driver's failed read ended the
    /// run as an unexpected error.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AMountThatDoesNotSayWhetherItIsParkedEndsTheRunAtItsStartSayingSo()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);
        ((FakeMountDriver)ctx.Mount).UnansweredReads[nameof(IMountDriver.AtParkAsync)] = int.MaxValue;

        (await InitialisationResultAsync(ctx, ct)).ShouldBeFalse();
        ctx.Session.FailureReason.ShouldNotBeNull().ShouldContain("does not say whether it is parked");
    }

    /// <summary>A mount that can neither park nor unpark is not parked, as a goto takes it too, so a driver that fails on the question ends no run.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AMountThatCannotParkAndFailsOnWhetherItIsParkedStartsTheRun()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);
        var mount = (FakeMountDriver)ctx.Mount;
        (mount.CanPark, mount.CanUnpark) = (false, false);
        mount.UnansweredReads[nameof(IMountDriver.AtParkAsync)] = int.MaxValue;

        (await InitialisationResultAsync(ctx, ct)).ShouldBeTrue();
    }

    [Fact(Timeout = 120_000)]
    public async Task DuskFlatsWithTheWindowAlreadyPastLeaveAParkedMountParked()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, now: WinterNight, configuration: SessionTestHelper.DefaultConfiguration with { TakeSkyFlatsAtDusk = true }, cancellationToken: ct);
        await ctx.Mount.ParkAsync(ct);

        // WinterNight is after dusk, so the window is past: the block skips before it moves the mount.
        (await ctx.Session.TakeSkyFlatsAsync(TwilightPeriod.Dusk, ct)).ShouldBeTrue();

        (await ctx.Mount.AtParkAsync(ct)).ShouldBeTrue("a skipped dusk block never moves, so never unparks, the mount");
    }

    /// <summary>
    /// A mount that refuses the goto to the zenith, or cannot say whether it slews there, costs the sky flats their pointing, not the flats: they are taken where
    /// it stands (#2912).
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SkyFlatsGoOnWhereTheMountDoesNotGetToTheZenith(bool refuses)
    {
        var ct = TestContext.Current.CancellationToken;
        // No time for a single frame: what is asked is that the block gets past its slew.
        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, now: WinterNight, configuration: SessionTestHelper.DefaultConfiguration with { FlatSkyMaxDuration = TimeSpan.Zero }, cancellationToken: ct);
        var mount = (FakeMountDriver)ctx.Mount;
        await mount.SetTrackingAsync(true, ct);
        if (refuses)
        {
            mount.SlewFault = new InvalidOperationException("the mount refuses the goto");
        }
        else
        {
            mount.UnansweredReads[nameof(IMountDriver.IsSlewingAsync)] = int.MaxValue;
        }

        // Dawn: a winter night is not past that window.
        (await ctx.Session.TakeSkyFlatsAsync(TwilightPeriod.Dawn, ct)).ShouldBeTrue();

        (await mount.IsTrackingAsync(ct)).ShouldBeFalse("the flats went on: their tracking is off");
    }

    /// <summary>
    /// A run's devices connect THROUGH the hub, so a node holds one driver per device (P0b item 11 of
    /// docs/plans/hardware-in-the-server.md, #752). The session connected drivers of its own unless the hub
    /// already held them connected, so on a server, where nothing pre-connects, the session and the hub were
    /// two driver worlds: /devices said the session's devices were disconnected, the Alpaca plane could not see
    /// them, and an Alpaca Connected=true opened a second driver on a device the session was driving.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenNothingPreConnectedWhenInitialisationThenTheHubHoldsTheSessionsOwnDrivers()
    {
        var ct = TestContext.Current.CancellationToken;
        // Uncoupled, so the helper puts nothing in the hub: the server's shape, where nothing pre-connects.
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, coupleCameraToMount: false, cancellationToken: ct);
        var hub = ctx.Session.ServiceProvider.GetRequiredService<IDeviceHub>();

        await InitialiseAsync(ctx, ct);

        var setup = ctx.Session.Setup;
        var telescope = setup.Telescopes[0];
        HeldByTheHub(hub, setup.Mount.Device, setup.Mount.Driver);
        HeldByTheHub(hub, setup.Guider.Device, setup.Guider.Driver);
        HeldByTheHub(hub, telescope.Camera.Device, telescope.Camera.Driver);
        HeldByTheHub(hub, telescope.Focuser.ShouldNotBeNull().Device, telescope.Focuser.Driver);

        // What an Alpaca Connected=true does: it asks the hub, which answers with the session's own driver.
        (await hub.ConnectAsync(telescope.Camera.Device, ct)).ShouldBeSameAs(telescope.Camera.Driver);

        // And the helper's "uncoupled" still holds with the mount in the hub now: the opt-out sits on each
        // camera's own driver, the instance the hub adopted, which is what the loop tests that opt out rely on.
        ((FakeCameraDriver)telescope.Camera.Driver).ResolveCoupledMount().ShouldBeNull();
        ((FakeCameraDriver)setup.GuiderSetup.Camera.ShouldNotBeNull().Driver).ResolveCoupledMount().ShouldBeNull();
    }

    private static void HeldByTheHub(IDeviceHub hub, DeviceBase device, IDeviceDriver driver)
    {
        hub.TryGetConnectedDriver<IDeviceDriver>(device.DeviceUri, out var held).ShouldBeTrue($"{device.DisplayName} is in the hub");
        held.ShouldBeSameAs(driver, $"the hub holds the session's own {device.DisplayName} driver, not a second one");
    }

    // --- Which site a run is on (#798) ---

    // The fake mount is in Vienna until something gives it another site, and the profile's is Melbourne, so
    // the two can never be mistaken for each other.
    private static readonly SiteCoordinates Vienna = new(48.2, 16.3, 200);
    private static readonly SiteCoordinates Melbourne = new(-37.8136, 144.9631, 31);

    /// <summary>
    /// A run whose request names no site still evaluates its HORIZON limit, on the site its mount is on. The
    /// limit poll computed the altitude from the configured site alone, so with none the altitude was NaN,
    /// which <c>MountLimits.Evaluate</c> reads as "skip the horizon test". Since #799 that is every server run
    /// started without a site under the mount-wins default: the meridian limit working, the horizon limit off.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenNoConfiguredSiteWhenInitialisedThenTheHorizonLimitIsEvaluatedOnTheMountsSite()
    {
        var ct = TestContext.Current.CancellationToken;
        // The meridian limit out of the way: 5 h past the meridian would trip it too, and it wins a tie.
        var limits = new MountLimitConfiguration(Enabled: true, MeridianWarnMinutes: 600);
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, mountLimits: limits, cancellationToken: ct);
        double.IsNaN(ctx.Session.Configuration.SiteLatitude).ShouldBeTrue("premise: the request names no site");

        await InitialiseAsync(ctx, ct);

        // Low in the west, placed by SYNC: 5 h past the meridian at dec -10 is 2.3 deg up from Vienna, under
        // the 10 deg floor, and descending, which is when the horizon test applies.
        await ctx.Mount.SetTrackingAsync(true, ct);
        var lst = await ctx.Mount.GetSiderealTimeAsync(ct);
        await ctx.Mount.SyncRaDecAsync(((lst - 5.0) % 24.0 + 24.0) % 24.0, -10.0, ct);
        await ctx.Session.PollDeviceStatesAsync(ct);

        ctx.Session.MountState.Altitude.ShouldBe(2.3, 1.0, "the altitude on the mount's site");
        ctx.Session.MountLimitVerdict.Kind.ShouldBe(MountLimitKind.Horizon, ctx.Session.MountLimitVerdict.Describe());
    }

    /// <summary>
    /// A run whose request names no site gives a mount with no site of its own the profile's, whatever the
    /// tie-breaker says: the rule the GUI applied when a mount connected, which a run on the server never did.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenNoConfiguredSiteAndAMountWithNoneWhenInitialisedThenTheMountTakesTheProfilesSite()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, profileSite: Melbourne, cancellationToken: ct);
        // What a mount never given a site reports (SkyWatcher, iOptron).
        await ctx.Mount.SetSiteLatitudeAsync(double.NaN, ct);
        await ctx.Mount.SetSiteLongitudeAsync(double.NaN, ct);

        await InitialiseAsync(ctx, ct);

        (await ctx.Mount.GetSiteAsync(ct)).ShouldBe(Melbourne);
    }

    /// <summary>The same with the profile as the site's authority: the mount's own site gives way to it.</summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenNoConfiguredSiteAndTheProfileAsTheAuthorityWhenInitialisedThenTheMountTakesTheProfilesSite()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight,
            profileSite: Melbourne, siteTieBreaker: SiteTieBreaker.Profile, cancellationToken: ct);
        (await ctx.Mount.GetSiteAsync(ct)).ShouldBe(Vienna, "premise: the mount has a site of its own");

        await InitialiseAsync(ctx, ct);

        (await ctx.Mount.GetSiteAsync(ct)).ShouldBe(Melbourne);
    }

    /// <summary>Under the mount-wins default, a mount with a site of its own keeps it.</summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenNoConfiguredSiteAndTheMountAsTheAuthorityWhenInitialisedThenTheMountKeepsItsOwnSite()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, profileSite: Melbourne, cancellationToken: ct);

        await InitialiseAsync(ctx, ct);

        (await ctx.Mount.GetSiteAsync(ct)).ShouldBe(Vienna);
    }

    /// <summary>A site the request names is the run's, over the profile's and the mount's alike.</summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenAConfiguredSiteWhenInitialisedThenTheMountTakesItWhateverTheProfileSays()
    {
        var ct = TestContext.Current.CancellationToken;
        var configuration = SessionTestHelper.DefaultConfiguration with { SiteLatitude = 51.4779, SiteLongitude = -0.0015 };
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, configuration: configuration, now: WinterNight,
            profileSite: Melbourne, siteTieBreaker: SiteTieBreaker.Profile, cancellationToken: ct);

        await InitialiseAsync(ctx, ct);

        var site = (await ctx.Mount.GetSiteAsync(ct)).ShouldNotBeNull();
        (site.Latitude, site.Longitude).ShouldBe((51.4779, -0.0015));
    }

    /// <summary>
    /// With no site anywhere a run cannot slew or plan its night, and initialisation refuses it saying what to do
    /// about it (#994). It used to fail deep in SOFA with "Site longitude has not been set", from a transform built
    /// on the mount's NaN site, and later at the rough-focus slew to Dec NaN.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenNoSiteAnywhereWhenInitialisingThenTheRunFailsSayingToSetOne()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);
        await ctx.Mount.SetSiteLatitudeAsync(double.NaN, ct);
        await ctx.Mount.SetSiteLongitudeAsync(double.NaN, ct);

        var initTask = await PumpedAsync(ctx.TimeProvider, () => ctx.Track(Task.Run(async () => await ctx.Session.InitialisationAsync(ctx.Token), ctx.Token)), ct);

        var failure = await Should.ThrowAsync<SessionFailedException>(initTask);
        failure.Message.ShouldBe(Session.NoSiteReason);
        ctx.Session.Site.ShouldBeNull("premise: the request, the mount and the profile name none");

        // The night planner keeps its own refusal, for a caller that reaches it without initialising.
        var planning = await Should.ThrowAsync<SessionFailedException>(ctx.Session.SessionEndTimeAsync(WinterNight.UtcDateTime, ct).AsTask());
        planning.Message.ShouldBe(Session.NoSiteReason);
    }

    private static async Task InitialiseAsync(SessionTestContext ctx, CancellationToken ct)
    {
        var initTask = await PumpedAsync(ctx.TimeProvider, () => ctx.Track(Task.Run(async () => await ctx.Session.InitialisationAsync(ctx.Token), ctx.Token)), ct);

        (await initTask).ShouldBeTrue("initialisation should succeed");
    }

    // --- Finalise ---

    /// <summary>
    /// Finalise must COMMAND the mount to stop tracking, not merely observe that it has.
    /// </summary>
    /// <remarks>
    /// The step logged "Finalise: stopping tracking..." and then only read <c>IsTracking</c>;
    /// <c>SetTrackingAsync(false)</c> was called nowhere in the shutdown path. It was invisible on any
    /// mount that can park, because ASCOM's <c>Park</c> stops tracking by definition and the SkyWatcher
    /// driver halts both axes on the way home -- so the motor did stop and the report's line happened to
    /// come out true. On a mount with <c>CanPark == false</c> (the iOptron SkyGuider Pro) nothing in the
    /// finaliser ever stopped it, and a finished session left the mount tracking until the battery died
    /// or the payload met the tripod.
    /// <para>Hence <c>CanPark = false</c> here: with park available the fake's own <c>ParkAsync</c> clears
    /// the flag and this test passes with the bug still in place.</para>
    /// </remarks>
    [Fact(Timeout = 120_000)]
    public async Task GivenAMountThatCannotParkWhenFinaliseThenTrackingIsStillStopped()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);

        var mount = (FakeMountDriver)ctx.Mount;
        mount.CanPark = false;
        mount.CanSetTracking.ShouldBeTrue("the mount must be able to stop tracking for this to be its job");

        await ((IMountDriver)mount).EnsureTrackingAsync(cancellationToken: ct);
        (await mount.IsTrackingAsync(ct)).ShouldBeTrue("mount should be tracking before finalise");

        var finaliseTask = await PumpedAsync(ctx.TimeProvider, () => ctx.Track(Task.Run(async () => await ctx.Session.Finalise(ctx.Token), ctx.Token)), ct);

        finaliseTask.IsCompleted.ShouldBeTrue("Finalise should complete within timeout");
        await finaliseTask;

        (await mount.AtParkAsync(ct)).ShouldBeFalse("precondition: this mount cannot park, so park cannot be what stopped it");
        (await mount.IsTrackingAsync(ct)).ShouldBeFalse("Finalise must stop tracking on a mount that cannot be parked");
    }

    /// <summary>What a run ends without, of its mount.</summary>
    public enum MountLacks
    {
        /// <summary>It is unplugged, and its driver knows.</summary>
        ItsCable,

        /// <summary>It is there again, and does not say where it points.</summary>
        WhereItPoints,

        /// <summary>Its driver says that it is connected, and it answers nothing.</summary>
        AnyAnswer,
    }

    /// <summary>
    /// The last chance to stop a mount and to park it is not lost to the pause between two tries to open it again, nor is it over before the cameras are warm: it would
    /// track on into its pier.
    /// </summary>
    /// <param name="lacks">What the run ends without.</param>
    /// <param name="onlyDuringTheWarmUp">Whether that is there again only then; else it is as the run ends.</param>
    /// <param name="canPark">Whether the mount can park; one that cannot has its tracking stopped, and at once.</param>
    [Theory(Timeout = 120_000)]
    [InlineData(MountLacks.ItsCable, false, true)]
    [InlineData(MountLacks.ItsCable, false, false)]
    [InlineData(MountLacks.ItsCable, true, true)]
    [InlineData(MountLacks.WhereItPoints, true, true)]
    [InlineData(MountLacks.AnyAnswer, true, true)]
    public async Task AMountThatIsBackAsTheRunEndsIsStoppedAndParked(MountLacks lacks, bool onlyDuringTheWarmUp, bool canPark)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);
        var mount = (FakeMountDriver)ctx.Mount;
        await ((IMountDriver)mount).EnsureTrackingAsync(cancellationToken: ct);
        ctx.Session.AllocateObservableState();
        await ctx.Session.PollDeviceStatesAsync(ct);
        mount.CanPark = canPark;
        if (lacks is MountLacks.AnyAnswer)
        {
            mount.AnswersNothing = true;
        }
        else
        {
            mount.Unplug();
            await ctx.Session.OpenAgainAsync(mount, ct);
            mount.Openings.ShouldBe((1, 0), "premise: it was tried a moment ago");
        }
        if (lacks is MountLacks.WhereItPoints)
        {
            mount.PlugIn();
            mount.UnansweredReads[nameof(IMountDriver.GetRightAscensionAsync)] = int.MaxValue;
        }
        ValueTask<bool>? tracksInTheWarmUp = null;
        ctx.Camera.ReadAsked = read =>
        {
            if (read is not nameof(ICameraDriver.GetCoolerOnAsync))
            {
                return;
            }
            if (onlyDuringTheWarmUp)
            {
                mount.PlugIn();
                mount.UnansweredReads.Clear();
                mount.AnswersNothing = false;
            }
            else
            {
                tracksInTheWarmUp ??= mount.IsTrackingAsync(ct);
            }
        };
        if (!onlyDuringTheWarmUp)
        {
            mount.PlugIn();
        }

        var finaliseTask = await PumpedAsync(ctx.TimeProvider, () => ctx.Track(Task.Run(async () => await ctx.Session.Finalise(ctx.Token), ctx.Token)), ct);
        await finaliseTask;

        mount.Openings.Opened.ShouldBe(lacks is MountLacks.AnyAnswer ? 0 : 1);
        (await mount.IsTrackingAsync(ct)).ShouldBeFalse();
        (await mount.AtParkAsync(ct)).ShouldBe(canPark);
        ctx.Session.MountLeft.ShouldBeNull("nobody has to look after it");
        if (!onlyDuringTheWarmUp)
        {
            (await tracksInTheWarmUp.ShouldNotBeNull("premise: the cameras warmed up")).ShouldBeFalse("it was stopped at once, not when the cameras were warm");
        }
    }

    /// <summary>The wait for the park ended at the first reply that was lost, and the mount was disconnected on its way.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TheEndOfARunWaitsForTheParkOverLostReplies()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);
        var mount = (FakeMountDriver)ctx.Mount;
        mount.ParkTakesPolls = 5;
        mount.UnansweredReads[nameof(IMountDriver.AtParkAsync)] = 2;

        var finaliseTask = await PumpedAsync(ctx.TimeProvider, () => ctx.Track(Task.Run(async () => await ctx.Session.Finalise(ctx.Token), ctx.Token)), ct);
        await finaliseTask;

        mount.ParkTakesPolls.ShouldBe(0, "it was asked until it said it was parked");
    }

    [Fact(Timeout = 120_000)]
    public async Task ACoolerThatDoesNotSayWhetherItIsOnIsSwitchedOffAtTheEndOfARun()
    {
        var ct = TestContext.Current.CancellationToken;
        // No warm-up, which would switch the cooler off itself.
        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, now: WinterNight, configuration: SessionTestHelper.DefaultConfiguration with { WarmCamerasOnSessionEnd = false }, cancellationToken: ct);
        await ctx.Camera.SetCoolerOnAsync(true, ct);
        ctx.Camera.UnansweredReads[nameof(ICameraDriver.GetCoolerOnAsync)] = 1;

        var finaliseTask = await PumpedAsync(ctx.TimeProvider, () => ctx.Track(Task.Run(async () => await ctx.Session.Finalise(ctx.Token), ctx.Token)), ct);
        await finaliseTask;

        ctx.Camera.UnansweredReads[nameof(ICameraDriver.GetCoolerOnAsync)].ShouldBe(0, "premise: the reply was lost");
        (await ctx.Camera.GetCoolerOnAsync(ct)).ShouldBeFalse();
    }

    [Fact(Timeout = 120_000)]
    public async Task GivenActiveSessionWhenFinaliseThenShutdownCompletes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);

        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);

        // Start guiding so Finalise has something to stop
        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        await guider.GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(25), ct); // let guider settle

        (await guider.IsGuidingAsync(ct)).ShouldBeTrue("guider should be guiding before finalise");
        (await mount.IsTrackingAsync(ct)).ShouldBeTrue("mount should be tracking before finalise");

        // Run finalise with time pump
        var finaliseTask = await PumpedAsync(ctx.TimeProvider, () => ctx.Track(Task.Run(async () => await ctx.Session.Finalise(ctx.Token), ctx.Token)), ct);

        finaliseTask.IsCompleted.ShouldBeTrue("Finalise should complete within timeout");
        await finaliseTask; // propagate any exceptions

        // After finalise, guider should be stopped. It answers only while it is connected, and one that was merely disconnected guides on.
        guider.Connected.ShouldBeFalse("guider should be disconnected after finalise");
        await guider.ConnectAsync(ct);
        (await guider.IsGuidingAsync(ct)).ShouldBeFalse("guider should not be guiding after finalise");

        // Mount should be disconnected
        mount.Connected.ShouldBeFalse("mount should be disconnected after finalise");

        output.WriteLine("Finalise shutdown completed");
    }

    // --- MoveTelescopeCoversToStateAsync ---

    /// <summary>
    /// Creates a Session whose OTA has a FakeCoverDriver attached.
    /// </summary>
    private async Task<(Session Session, FakeTimeProviderWrapper TimeProvider, FakeExternal External, FakeCoverDriver Cover)> CreateSessionWithCoverAsync(CancellationToken ct)
    {
        var timeProvider = new FakeTimeProviderWrapper(WinterNight);
        var external = new FakeExternal(output, timeProvider);
        var sp = external.BuildServiceProvider();
        var cameraDevice = new FakeDevice(DeviceType.Camera, 1);
        var focuserDevice = new FakeDevice(DeviceType.Focuser, 1);
        var coverDevice = new FakeDevice(DeviceType.CoverCalibrator, 1);

        var camera = new Camera(cameraDevice, sp);
        var focuser = new Focuser(focuserDevice, sp);
        var cover = new Cover(coverDevice, sp);

        await camera.Driver.ConnectAsync(ct);
        await focuser.Driver.ConnectAsync(ct);

        var cameraDriver = (FakeCameraDriver)camera.Driver;
        cameraDriver.BinX = 1;
        cameraDriver.NumX = 512;
        cameraDriver.NumY = 512;

        var ota = new OTA("Test Telescope", 1000, camera, cover, focuser,
            new FocusDirection(PreferOutward: true, OutwardIsPositive: true),
            FilterWheel: null, Switches: null);

        var mountDevice = new FakeDevice(DeviceType.Mount, 1,
            new System.Collections.Specialized.NameValueCollection
            {
                { "port", "LX200" },
                { "latitude", "48.2" },
                { "longitude", "16.3" }
            });
        var guiderDevice = new FakeDevice(DeviceType.Guider, 1);
        var mount = new Mount(mountDevice, sp);
        var guider = new Guider(guiderDevice, sp);

        await mount.Driver.ConnectAsync(ct);
        await guider.Driver.ConnectAsync(ct);
        await ((FakeGuider)guider.Driver).ConnectEquipmentAsync(ct);
        await mount.Driver.SetUTCDateAsync(timeProvider.GetUtcNow().UtcDateTime, ct);

        var setup = new Setup(mount, guider, new GuiderSetup(), [ota]);
        var config = SessionTestHelper.DefaultConfiguration;
        var session = new Session(setup, config, new FakePlateSolver(), external, sp, new ScheduledObservationTree(SessionTestHelper.DefaultScheduledObservations));

        var coverDriver = (FakeCoverDriver)cover.Driver;
        return (session, timeProvider, external, coverDriver);
    }

    [Fact(Timeout = 120_000)]
    public async Task GivenClosedCoverWhenOpenThenCoverOpens()
    {
        var ct = TestContext.Current.CancellationToken;
        var (session, timeProvider, external, coverDriver) = await CreateSessionWithCoverAsync(ct);

        // Cover starts Closed
        (await coverDriver.GetCoverStateAsync(ct)).ShouldBe(CoverStatus.Closed);

        // Open covers: needs time pump for the Moving → Open transition and calibrator check
        // No SessionTestContext here (this test builds its own session), so own the background
        // task directly: teardown cancels work.Token and awaits it, which keeps the loop from
        // logging into a finished test.
        await using var work = new BackgroundWork(ct);
        var openTask = await PumpedAsync(timeProvider, () => work.Track(Task.Run(async () => await session.MoveTelescopeCoversToStateAsync(CoverStatus.Open, work.Token), work.Token)), ct);

        openTask.IsCompleted.ShouldBeTrue("MoveTelescopeCoversToStateAsync should complete within timeout");
        var result = await openTask;

        result.ShouldBeTrue("opening covers should succeed");
        (await coverDriver.GetCoverStateAsync(ct)).ShouldBe(CoverStatus.Open);

        output.WriteLine("Cover opened successfully");
    }

    [Fact(Timeout = 120_000)]
    public async Task GivenOpenCoverWhenCloseThenCoverCloses()
    {
        var ct = TestContext.Current.CancellationToken;
        var (session, timeProvider, external, coverDriver) = await CreateSessionWithCoverAsync(ct);

        // Open the cover first
        await coverDriver.BeginOpen(ct);
        await timeProvider.SleepAsync(TimeSpan.FromSeconds(10), ct); // let timer fire
        (await coverDriver.GetCoverStateAsync(ct)).ShouldBe(CoverStatus.Open);

        // Close covers
        // No SessionTestContext here (this test builds its own session), so own the background
        // task directly: teardown cancels work.Token and awaits it, which keeps the loop from
        // logging into a finished test.
        await using var work = new BackgroundWork(ct);
        var closeTask = await PumpedAsync(timeProvider, () => work.Track(Task.Run(async () => await session.MoveTelescopeCoversToStateAsync(CoverStatus.Closed, work.Token), work.Token)), ct);

        closeTask.IsCompleted.ShouldBeTrue("MoveTelescopeCoversToStateAsync should complete within timeout");
        var result = await closeTask;

        result.ShouldBeTrue("closing covers should succeed");
        (await coverDriver.GetCoverStateAsync(ct)).ShouldBe(CoverStatus.Closed);

        output.WriteLine("Cover closed successfully");
    }

    [Fact(Timeout = 120_000)]
    public async Task ACoverThatLosesAFewRepliesStillCloses()
    {
        var ct = TestContext.Current.CancellationToken;
        var (session, timeProvider, _, coverDriver) = await CreateSessionWithCoverAsync(ct);
        await coverDriver.BeginOpen(ct);
        await timeProvider.SleepAsync(TimeSpan.FromSeconds(10), ct);
        (await coverDriver.GetCoverStateAsync(ct)).ShouldBe(CoverStatus.Open, "premise");
        coverDriver.UnansweredReads[nameof(ICoverDriver.GetCoverStateAsync)] = 3;

        await using var work = new BackgroundWork(ct);
        var closeTask = await PumpedAsync(timeProvider, () => work.Track(Task.Run(async () => await session.MoveTelescopeCoversToStateAsync(CoverStatus.Closed, work.Token), work.Token)), ct);

        (await closeTask).ShouldBeTrue();
        (await coverDriver.GetCoverStateAsync(ct)).ShouldBe(CoverStatus.Closed);
    }

    /// <summary>
    /// A cover that is gone is asked for a minute and not for the longest a cover may take: the parking and the warming up of a run that ends wait on it.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ACoverThatAnswersNothingIsGivenUpAfterAMinute()
    {
        var ct = TestContext.Current.CancellationToken;
        var (session, timeProvider, _, coverDriver) = await CreateSessionWithCoverAsync(ct);
        coverDriver.AnswersNothing = true;
        var from = timeProvider.GetUtcNow();

        await using var work = new BackgroundWork(ct);
        var closeTask = await PumpedAsync(timeProvider, () => work.Track(Task.Run(async () => await session.MoveTelescopeCoversToStateAsync(CoverStatus.Closed, work.Token), work.Token)), ct);

        (await closeTask).ShouldBeFalse();
        (timeProvider.GetUtcNow() - from).ShouldBeLessThan(TimeSpan.FromMinutes(10), "the longest a moving cover is waited for is the better part of an hour");
    }

    [Fact(Timeout = 120_000)]
    public async Task GivenCalibratorOnWhenOpenCoverThenCalibratorTurnedOffFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        var (session, timeProvider, external, coverDriver) = await CreateSessionWithCoverAsync(ct);

        // Turn calibrator on
        await coverDriver.BeginCalibratorOn(128, ct);
        (await coverDriver.GetCalibratorStateAsync(ct)).ShouldBe(CalibratorStatus.Ready);
        (await coverDriver.GetBrightnessAsync(ct)).ShouldBe(128);

        // Open cover: should turn off calibrator first, then open
        // No SessionTestContext here (this test builds its own session), so own the background
        // task directly: teardown cancels work.Token and awaits it, which keeps the loop from
        // logging into a finished test.
        await using var work = new BackgroundWork(ct);
        var openTask = await PumpedAsync(timeProvider, () => work.Track(Task.Run(async () => await session.MoveTelescopeCoversToStateAsync(CoverStatus.Open, work.Token), work.Token)), ct);

        openTask.IsCompleted.ShouldBeTrue("should complete within timeout");
        var result = await openTask;

        result.ShouldBeTrue("opening should succeed");
        (await coverDriver.GetCalibratorStateAsync(ct)).ShouldBe(CalibratorStatus.Off, "calibrator should be off after opening");
        (await coverDriver.GetCoverStateAsync(ct)).ShouldBe(CoverStatus.Open);

        output.WriteLine("Calibrator turned off and cover opened");
    }

    // --- GuiderFocusLoopAsync ---

    [Fact(Timeout = 120_000)]
    public async Task GivenConnectedGuiderWhenGuiderFocusLoopThenPlateSolveSucceeds()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);

        // Set guider pointing so SaveImageAsync writes WCS headers
        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        var mountRa = await ctx.Mount.GetRightAscensionAsync(ct);
        var mountDec = await ctx.Mount.GetDeclinationAsync(ct);
        guider.PointingRA = mountRa;
        guider.PointingDec = mountDec;

        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);

        // GuiderFocusLoopAsync: LoopAsync → SaveImageAsync (FITS with WCS + stars) → SolveFileAsync
        var result = await ctx.Session.GuiderFocusLoopAsync(TimeSpan.FromMinutes(1), ct);

        result.ShouldBeTrue("guider focus loop should succeed (FITS with WCS → plate solve)");

        output.WriteLine($"Guider focus loop succeeded, plate solved at RA={mountRa:F4}h, Dec={mountDec:F2}°");
    }

    /// <summary>
    /// A stage before the first target whose goto comes to the mount's limit ends the run with that. Taken to have arrived, it went on from where the mount
    /// stood, and the rough focus then told a person to check the covers.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStageWhoseGotoComesToTheLimitEndsTheRunWithThat(bool toFocus)
    {
        var ct = TestContext.Current.CancellationToken;
        // The limit is an hour before the meridian here, at 75 degrees of the RA axis. Both stages go to half an hour from it.
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, mountPort: "SkyWatcher",
            mountLimits: new MountLimitConfiguration(Enabled: true, MeridianWarnMinutes: -60, MeridianActionExtraMinutes: 0), withRunClock: true, cancellationToken: ct);
        await ctx.Mount.SetSiteLatitudeAsync(48.2, ct);
        await ctx.Mount.SetSiteLongitudeAsync(16.3, ct);
        string? reason = null;

        await await PumpedAsync(ctx.TimeProvider, () => ctx.Track(Task.Run(async () =>
        {
            if (toFocus)
            {
                (await ctx.Session.InitialRoughFocusAsync(ctx.Token)).ShouldBeFalse();
                reason = ctx.Session.FailureReason;
            }
            else
            {
                reason = (await Should.ThrowAsync<SessionFailedException>(async () => await ctx.Session.CalibrateGuiderAsync(ctx.Token))).Message;
            }
        }, ctx.Token)), ct,
        // The run looks at the limit four times a second of the clock, which waits for each look. On a busy machine the goto went on past the limit to its own
        // end, at 82.5 degrees, between two of them (once on CI, 2026-12-24).
        clockHeld: () => ctx.RunClock is { Asleep: 0 });

        reason.ShouldNotBeNull().ShouldStartWith("Meridian limit reached");
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse();
        Math.Abs((await ctx.Mount.GetAxisAngleAsync(TelescopeAxis.Primary, ct)).ShouldNotBeNull()).ShouldBeInRange(75, 81);
    }

    // --- InitialRoughFocusAsync ---

    [Fact(Timeout = 120_000)]
    public async Task GivenSyntheticStarsWhenInitialRoughFocusThenDetectsStars()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await ReadyForRoughFocusAsync(WinterNight, ct);

        // InitialRoughFocusAsync: slews to zenith, guider plate solve, then takes
        // short exposures looking for ≥15 stars. With synthetic star field at best
        // focus (1000mm FL, 512×512 sensor), we should detect enough stars.
        var roughFocusTask = await PumpedAsync(ctx.TimeProvider, () => ctx.Track(Task.Run(async () => await ctx.Session.InitialRoughFocusAsync(ctx.Token), ctx.Token)), ct);

        roughFocusTask.IsCompleted.ShouldBeTrue("InitialRoughFocusAsync should complete within timeout");
        var result = await roughFocusTask;

        result.ShouldBeTrue("rough focus should succeed with synthetic star field at best focus");

        output.WriteLine("Initial rough focus completed, enough stars detected");
    }

    /// <summary>A rig in focus and tracking, as rough focus finds it.</summary>
    private async Task<SessionTestContext> ReadyForRoughFocusAsync(DateTimeOffset now, CancellationToken ct)
    {
        // LX200 mount needed: InitialRoughFocusAsync slews internally via WaitForSlewCompleteAsync
        // which requires the serial protocol's timer-based slew to interleave with SleepAsync pumping.
        var ctx = await SessionTestHelper.CreateSessionAsync(output, now: now, mountPort: "LX200", withRunClock: true, cancellationToken: ct);

        // Enable synthetic star field rendering at best focus
        ctx.Camera.TrueBestFocus = 1000;
        ctx.Camera.FocusPosition = 1000;

        await ctx.Focuser.BeginMoveAsync(1000, ct);
        while (await ctx.Focuser.GetIsMovingAsync(ct))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), ct);
        }

        IMountDriver mount = ctx.Mount;
        await mount.EnsureTrackingAsync(cancellationToken: ct);
        return ctx;
    }

    /// <summary>
    /// Whether rough focus saw its stars, <paramref name="onStep"/> run after each step of the clock; false also when <paramref name="stop"/> ended it. It looks
    /// at its cameras ten times a second for as long as it lasts, which is minutes here, so the clock takes longer steps, each still short enough that
    /// one ends inside the shortest exposure. The clock stands still while <paramref name="clockHeld"/> says so.
    /// </summary>
    private static async Task<bool> RoughFocusAsync(SessionTestContext ctx, Func<ValueTask> onStep, CancellationToken stop, CancellationToken ct, Func<bool>? clockHeld = null)
    {
        ctx.TimeProvider.ExternalTimePump = true;
        var work = ctx.Track(Task.Run(async () => await ctx.Session.InitialRoughFocusAsync(stop), stop));
        await ctx.TimeProvider.PumpUntilCompletedAsync(work, TimeSpan.FromHours(2), onIteration: _ => onStep(), finestStep: TimeSpan.FromMilliseconds(500), clockHeld: clockHeld, cancellationToken: ct);
        ctx.TimeProvider.ExternalTimePump = false;
        return !work.IsCanceled && await work;
    }

    /// <summary>
    /// Rough focus looks for stars at a high gain and gives the camera its own back, whether it saw any or was stopped while it looked. The high gain was worked
    /// out from the lowest one twice over, so on a camera whose gain starts at 0 it was 0; and a run that ended here left it for the next run's lights.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RoughFocusLooksAtAHighGainAndGivesTheCameraItsOwnBack(bool clear)
    {
        const short Own = 100;
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await ReadyForRoughFocusAsync(WinterNight, ct);
        await ctx.Camera.SetGainAsync(Own, ct);
        ctx.Camera.CloudCoverage = clear ? 0 : 1.0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ctx.Token);
        var began = ctx.TimeProvider.GetUtcNow();
        var gains = new HashSet<short>();

        var found = await RoughFocusAsync(ctx, async () =>
        {
            gains.Add(await ctx.Camera.GetGainAsync(ct));
            if (!clear && ctx.TimeProvider.GetUtcNow() > began + TimeSpan.FromMinutes(5))
            {
                await stop.CancelAsync();
            }
        }, stop.Token, ct);

        found.ShouldBe(clear, "premise");
        gains.Max().ShouldBeGreaterThan((short)(ctx.Camera.GainMax / 2), "what the frames were taken at");
        (await ctx.Camera.GetGainAsync(ct)).ShouldBe(Own);
    }

    /// <summary>
    /// The run begins under cloud. After a quarter of an hour without stars no exposure was started any more: the last frame had been handed over, which a native
    /// camera does once, so the run sat there for good however clear the sky became.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task RoughFocusLooksOnUntilTheSkyHasCleared()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await ReadyForRoughFocusAsync(WinterNight, ct);
        ctx.Camera.CloudCoverage = 1.0;
        var began = ctx.TimeProvider.GetUtcNow();
        var exposures = new List<(TimeSpan At, TimeSpan Asked, double Ra)>();
        var cleared = default(TimeSpan?);

        var found = await RoughFocusAsync(ctx, () =>
        {
            var at = ctx.TimeProvider.GetUtcNow() - began;
            if (cleared is null && at >= TimeSpan.FromMinutes(20))
            {
                (ctx.Camera.CloudCoverage, cleared) = (0, at);
            }
            if (ctx.Camera.LastExposureStartTime is { } started && ctx.Camera.LastExposureIntended is { } asked
                && (exposures.Count == 0 || exposures[^1].At != started - began))
            {
                exposures.Add((started - began, asked, ctx.Camera.Target?.RA ?? double.NaN));
            }
            return ValueTask.CompletedTask;
        }, ctx.Token, ct);

        output.WriteLine($"{(found ? "stars" : "none")} after {ctx.TimeProvider.GetUtcNow() - began}, exposures: "
            + string.Join(", ", exposures.Select(static e => $"{e.At:mm\\:ss} {e.Asked.TotalSeconds:0} s")));
        found.ShouldBeTrue();
        exposures.Count(e => e.At > cleared).ShouldBeLessThanOrEqualTo(1, "seen as soon as the sky had cleared");
        // How many frames the quarter of an hour holds is not asked: the clock runs on while a busy machine is late with the run.
        var again = exposures.FindIndex(1, static e => e.Asked == TimeSpan.FromSeconds(1));
        again.ShouldBeGreaterThan(1, "it begins again, with a short one");
        exposures[again].At.ShouldBeGreaterThan(TimeSpan.FromMinutes(15));
        exposures.Take(again - 1).Zip(exposures.Skip(1)).ShouldAllBe(static pair => pair.First.Asked < pair.Second.Asked, "longer and longer ones until then");
        // The gauge taken here asks the catalogue what the zenith should show, and the zenith has moved on by the quarter of an hour since the first frame.
        (exposures[again].Ra - exposures[0].Ra).ShouldBeGreaterThan(0.2);
    }

    /// <summary>
    /// A camera that answers its state and never gives its picture: the picture is taken again once it is overdue, as the imaging loop does (#2706). Rough focus
    /// waited for it a quarter of an hour, until it pointed anew.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task RoughFocusTakesAPictureThatNeverComesAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await ReadyForRoughFocusAsync(WinterNight, ct);
        ctx.Camera.WithholdsPicture = true;
        var exposures = new List<(DateTimeOffset At, TimeSpan Asked, double Ra)>();

        var found = await RoughFocusAsync(ctx, () =>
        {
            if (ctx.Camera.LastExposureStartTime is { } started && ctx.Camera.LastExposureIntended is { } asked && (exposures.Count == 0 || exposures[^1].At != started))
            {
                exposures.Add((started, asked, ctx.Camera.Target?.RA ?? double.NaN));
            }
            if (exposures.Count > 1)
            {
                ctx.Camera.WithholdsPicture = false;
            }
            return ValueTask.CompletedTask;
        }, ctx.Token, ct,
        // Once it looks at its camera the clock moves only while the run sleeps between two looks. On a busy machine it went through the whole quarter of an
        // hour in the middle of one, and the run rightly pointed anew (once on CI, 2026-12-24; 9 times in 10 with a look that takes three seconds).
        clockHeld: () => exposures.Count > 0 && ctx.RunClock is { Asleep: 0 });

        found.ShouldBeTrue();
        exposures[1].Asked.ShouldBe(exposures[0].Asked, "the same picture again: a longer one says nothing about a picture that never came");
        exposures[1].Ra.ShouldBe(exposures[0].Ra, 1e-6, "of the same field: a quarter of an hour later the zenith has moved on");
    }

    /// <summary>The run ended with words about covers and the sky, whatever had happened.</summary>
    /// <param name="unanswered">The read the mount does not answer; with none it answers all, and does not track when it is told to.</param>
    [Theory(Timeout = 120_000)]
    [InlineData(nameof(IMountDriver.IsTrackingAsync), "does not answer any more")]
    [InlineData(nameof(IMountDriver.GetTrackingSpeedAsync), "could not be set to track: ")]
    [InlineData(null, "did not start when it was told to")]
    public async Task RoughFocusOverAMountThatDoesNotTrackSaysWhy(string? unanswered, string why)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);
        var mount = (FakeMountDriver)ctx.Mount;
        await mount.SetTrackingAsync(false, ct);
        if (unanswered is null)
        {
            mount.RefusesTracking = true;
        }
        else
        {
            mount.UnansweredReads[unanswered] = int.MaxValue;
        }

        (await ctx.Session.InitialRoughFocusAsync(ct)).ShouldBeFalse();
        ctx.Session.FailureReason.ShouldNotBeNull().ShouldContain(why);
    }

    /// <summary>
    /// A camera past its fault threshold ended this wait at the first lost reply of the mount, saying that the mount does not answer.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AnEscalatedCameraDoesNotMakeTheMountOneThatDoesNotAnswer()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);
        var mount = (FakeMountDriver)ctx.Mount;
        await mount.SetTrackingAsync(false, ct);
        for (var fault = 0; fault < ctx.Session.Configuration.DeviceFaultEscalationThreshold; fault++)
        {
            ctx.Session.OnDriverReconnect(ctx.Camera);
        }
        // Three tries of the call, each three tries of its read, and then the one look for a sign of life.
        mount.UnansweredReads[nameof(IMountDriver.IsTrackingAsync)] = 10;

        (await ctx.Session.EnsureMountTracksAsync(ct)).ShouldBeNull();

        ctx.Session.TryFindEscalatedDriver().ShouldBe(ctx.Camera, "premise");
        mount.UnansweredReads[nameof(IMountDriver.IsTrackingAsync)].ShouldBe(0, "premise: every one of them was asked");
        (await mount.IsTrackingAsync(ct)).ShouldBeTrue();
    }

    /// <summary>A read of the pointing that faulted ended the night from a cloud hold, and from the recentring after a meridian flip.</summary>
    [Fact(Timeout = 120_000)]
    public async Task APointingThatDoesNotAnswerIsNoReadingAndNoSolve()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);
        var mount = (FakeMountDriver)ctx.Mount;
        // The pointing in J2000 takes the mount's clock, and a gauge and a solve read nothing else of the mount that does not answer here.
        mount.UnansweredReads[nameof(IMountDriver.TryGetUTCDateFromMountAsync)] = int.MaxValue;

        (await ctx.Session.ReGaugeSkyAsync(0, ct)).ShouldBe(NightSkyGauge.None);
        (await ctx.Session.PlateSolveAndSyncAsync(0, TimeSpan.FromSeconds(5), ct)).ShouldBeFalse();

        mount.UnansweredReads[nameof(IMountDriver.TryGetUTCDateFromMountAsync)].ShouldBeLessThan(int.MaxValue, "premise: it was asked");
    }

    /// <summary>A pointing that did not answer after the slew to the zenith ended the run with words about covers and the sky.</summary>
    [Fact(Timeout = 120_000)]
    public async Task RoughFocusOverAMountThatDoesNotSayWhereItPointsSaysSo()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);
        var mount = (FakeMountDriver)ctx.Mount;
        mount.UnansweredReads[nameof(IMountDriver.GetRightAscensionAsync)] = int.MaxValue;

        var roughFocus = await PumpedAsync(ctx.TimeProvider, () => ctx.Track(Task.Run(async () => await ctx.Session.InitialRoughFocusAsync(ctx.Token), ctx.Token)), ct);

        roughFocus.IsCompleted.ShouldBeTrue();
        (await roughFocus).ShouldBeFalse();
        ctx.Session.FailureReason.ShouldNotBeNull().ShouldContain("does not say where it points");
    }

    /// <summary>A camera that faulted on its state ended a cloud hold, from the scout frame the re-gauge takes.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ACameraThatDoesNotSayItsStateIsNoReading()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);
        ctx.Camera.UnansweredReads[nameof(ICameraDriver.GetCameraStateAsync)] = int.MaxValue;

        var reGauge = await PumpedAsync(ctx.TimeProvider, () => ctx.Track(Task.Run(async () => await ctx.Session.ReGaugeSkyAsync(0, ctx.Token), ctx.Token)), ct);

        reGauge.IsCompleted.ShouldBeTrue();
        (await reGauge).ShouldBe(NightSkyGauge.None);
        ctx.Camera.UnansweredReads[nameof(ICameraDriver.GetCameraStateAsync)].ShouldBeLessThan(int.MaxValue, "premise: it was asked");
    }

    /// <summary>A sky that never clears ends the look with the night. Nothing did, and the rig stood open under the day's sky until somebody came.</summary>
    [Fact(Timeout = 120_000)]
    public async Task RoughFocusGivesUpWhenTheNightIsOver()
    {
        var ct = TestContext.Current.CancellationToken;
        DateTimeOffset dawn;
        await using (var evening = await ReadyForRoughFocusAsync(WinterNight, ct))
        {
            dawn = await evening.Session.SessionEndTimeAsync(WinterNight.UtcDateTime, ct);
        }
        await using var ctx = await ReadyForRoughFocusAsync(dawn - TimeSpan.FromMinutes(5), ct);
        ctx.Camera.CloudCoverage = 1.0;

        var found = await RoughFocusAsync(ctx, () => ValueTask.CompletedTask, ctx.Token, ct);

        found.ShouldBeFalse();
        ctx.TimeProvider.GetUtcNow().ShouldBeGreaterThanOrEqualTo(dawn, "with the night, and not before it");
    }

    // --- RunAsync (full end-to-end) ---

    [Fact(Timeout = 120_000)]
    public async Task GivenWinterNightWithSingleTargetWhenRunAsyncThenFullSessionCompletes()
    {
        var ct = TestContext.Current.CancellationToken;
        var subExposure = TimeSpan.FromSeconds(30);
        var observations = new[]
        {
            new ScheduledObservation(
                new Target(3.7886, 24.1167, "M45", null),
                WinterNight,
                TimeSpan.FromMinutes(5),
                AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(subExposure),
                Gain: 0,
                Offset: 0
            )
        };

        // Use fresh session: RunAsync handles all setup internally
        var timeProvider = new FakeTimeProviderWrapper(WinterNight);
        var external = new FakeExternal(output, timeProvider);
        // The session's own account of the run goes beside a failed assertion (#2663 failed twice with nothing to read).
        var sp = external.BuildServiceProvider(output);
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
        cameraDriver.TrueBestFocus = 1000;
        cameraDriver.FocusPosition = 1000;

        var ota = new OTA("Test Telescope", 1000, camera, Cover: null, focuser,
            new FocusDirection(PreferOutward: true, OutwardIsPositive: true),
            FilterWheel: null, Switches: null);

        var mountDevice = new FakeDevice(DeviceType.Mount, 1,
            new System.Collections.Specialized.NameValueCollection
            {
                { "port", "LX200" },
                { "latitude", "48.2" },
                { "longitude", "16.3" }
            });
        var guiderDevice = new FakeDevice(DeviceType.Guider, 1);
        var mount = new Mount(mountDevice, sp);
        var guider = new Guider(guiderDevice, sp);

        var setup = new Setup(mount, guider, new GuiderSetup(), [ota]);
        var plateSolver = new FakePlateSolver();
        var config = SessionTestHelper.DefaultConfiguration;

        var session = new Session(setup, config, plateSolver, external, sp, new ScheduledObservationTree(observations));

        // Move focuser to best focus before RunAsync
        var focuserDriver = (FakeFocuserDriver)focuser.Driver;
        await focuserDriver.BeginMoveAsync(1000, ct);

        // RunAsync on background thread, pump time from test thread
        // No SessionTestContext here (this test builds its own session), so own the background
        // task directly: teardown cancels work.Token and awaits it, which keeps the loop from
        // logging into a finished test.
        await using var work = new BackgroundWork(ct);
        timeProvider.ExternalTimePump = true; // after the setup above, which sleeps on the self-advancing clock
        var runTask = work.Track(Task.Run(async () => await session.RunAsync(work.Token), work.Token));

        // Paced to the loop (PumpUntilCompletedAsync with the imaging tick probe), so fake time advances only while the
        // session is parked on a sleep and a fake-time deadline cannot fire during real work on a loaded runner.
        await timeProvider.PumpUntilCompletedAsync(runTask, TimeSpan.FromHours(24),
            progress: () => session.ImagingLoopTicks, cancellationToken: ct);

        runTask.IsCompleted.ShouldBeTrue("RunAsync should complete within timeout");
        await runTask; // propagate any exceptions

        // How the run ended, before what it wrote: a run that failed (init, rough focus) writes no frame either, and #2663's
        // two sightings could not tell the two apart.
        output.WriteLine($"Run ended {session.Phase} ({session.FailureReason ?? "no failure reason"}): {session.TotalFramesWritten} frames, "
            + $"{timeProvider.GetUtcNow() - WinterNight} of fake time");
        session.Phase.ShouldBe(SessionPhase.Complete, $"the run ended {session.Phase}: {session.FailureReason}");

        // Verify the session produced frames
        session.TotalFramesWritten.ShouldBeGreaterThan(0, "session should have written at least one frame");

        // Mount should be disconnected after Finalise
        mount.Driver.Connected.ShouldBeFalse("mount should be disconnected after session");

        output.WriteLine($"Full session completed: {session.TotalFramesWritten} frames, {session.TotalExposureTime} exposure time");

        // Cleanup
        var outputDir = external.AppDataFolder;
        if (outputDir.Exists)
        {
            foreach (var file in outputDir.GetFiles("*", System.IO.SearchOption.AllDirectories))
            {
                file.Delete();
            }
        }
    }

    /// <summary>
    /// A night that ended because a device was gone read as complete, and only the log said otherwise. Where the node knows that USB lost the device
    /// (#1745), the words say that, and send the person to the hub and not to a mount that has nothing wrong with it.
    /// </summary>
    /// <param name="isSilent">Whether the mount goes silent; else it comes back each time it is asked and is lost again, until its reconnects are used up.</param>
    /// <param name="usb">What the node knows of its USB; null on a host that does not watch it.</param>
    /// <param name="why">What the person is told.</param>
    [Theory(Timeout = 120_000)]
    [InlineData(true, null, "does not answer any more. Check its power and its connection, then start again.")]
    [InlineData(true, "Its USB hub dropped off 3 min earlier and is not back.",
        "does not answer any more. Its USB hub dropped off 3 min earlier and is not back. Check the hub's power and its cable, then start again.")]
    [InlineData(false, null, "keeps losing its connection. Check its power and its cable, then start again.")]
    [InlineData(false, "Its USB hub reset 5 times, the last 2 s earlier.",
        "keeps losing its connection. Its USB hub reset 5 times, the last 2 s earlier. Check the hub's power and its cable, then start again.")]
    public async Task ANightThatALostMountEndedIsToldAsOne(bool isSilent, string? usb, string why)
    {
        var ct = TestContext.Current.CancellationToken;
        var observations = new[]
        {
            new ScheduledObservation(
                new Target(3.7886, 24.1167, "M45", null), WinterNight, TimeSpan.FromMinutes(30), AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(TimeSpan.FromSeconds(30)), Gain: 0, Offset: 0),
        };
        var history = usb is null ? null : new ScriptedUsbHistory(DeviceType.Mount, new UsbTrouble(usb, IsItsHub: true));
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, observations: observations, now: WinterNight, usbHistory: history, cancellationToken: ct);
        ctx.Camera.TrueBestFocus = 1000;
        ctx.Camera.FocusPosition = 1000;
        await ctx.Focuser.BeginMoveAsync(1000, ct);
        var mount = (FakeMountDriver)ctx.Mount;
        var isLost = false;

        ctx.TimeProvider.ExternalTimePump = true;
        var run = ctx.Track(Task.Run(async () => await ctx.Session.RunAsync(ctx.Token), ctx.Token));
        await ctx.TimeProvider.PumpUntilCompletedAsync(run, TimeSpan.FromHours(24),
            onIteration: _ =>
            {
                if (!isLost && ctx.Session.ImagingLoopTicks >= 3)
                {
                    isLost = true;
                    mount.AnswersNothing = isSilent;
                    for (var reconnect = 0; !isSilent && reconnect < 5; reconnect++)
                    {
                        ctx.Session.OnDriverReconnect(mount);
                    }
                }
                return ValueTask.CompletedTask;
            },
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);
        await run;

        output.WriteLine($"The run ended {ctx.Session.Phase} with {ctx.Session.TotalFramesWritten} frames: {ctx.Session.FailureReason}");
        isLost.ShouldBeTrue("premise: the mount was lost while the run imaged");
        ctx.Session.Phase.ShouldBe(SessionPhase.Failed);
        // One that is there again by then is stopped and parked. Of one that is not, somebody has to know that it may track on, beside why the night ended.
        ctx.Session.FailureReason.ShouldBe(isSilent
            ? $"{mount.Name} {why} The run could neither stop nor park {mount.Name}. It may track on: stop it at the mount."
            : $"{mount.Name} {why}");
        if (history is not null)
        {
            history.AskedSince[^1].ShouldBe(WinterNight, TimeSpan.FromMinutes(1), "all that USB did in this night counts, not only the last minutes");
        }
    }

    /// <summary>
    /// Flats that fail at the end of a night cost it nothing, so it is complete. Not where the mount is back from a lost connection by then and points somewhere
    /// else: it was stopped and is not parked, and a night that ends as complete does not say so. Nor where it stays away, neither stopped nor parked.
    /// </summary>
    /// <param name="pulledAt">When the mount's cable is pulled: as the flats begin, or as the finaliser does.</param>
    /// <param name="isDuringExposure">Whether it is pulled as the first flat is exposing instead, when nothing asks the mount anything until the finaliser.</param>
    /// <param name="comesBack">Whether the mount is back at once, and points somewhere else.</param>
    /// <param name="isCameraLost">Whether a camera that kept losing its connection has ended the observing by then: that stays the reason, and the mount's is said beside it.</param>
    [Theory(Timeout = 120_000)]
    [InlineData(SessionPhase.Flats, false, true, false)]
    [InlineData(SessionPhase.Flats, true, true, false)]
    [InlineData(SessionPhase.Flats, true, false, false)]
    [InlineData(SessionPhase.Flats, false, true, true)]
    [InlineData(SessionPhase.Finalising, false, true, true)]
    public async Task ANightWhoseMountIsLostAtItsEndIsToldAsOne(SessionPhase pulledAt, bool isDuringExposure, bool comesBack, bool isCameraLost)
    {
        var ct = TestContext.Current.CancellationToken;
        var observations = new[]
        {
            new ScheduledObservation(
                new Target(3.7886, 24.1167, "M45", null), WinterNight, TimeSpan.FromMinutes(5), AcrossMeridian: false,
                FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(TimeSpan.FromSeconds(30)), Gain: 0, Offset: 0),
        };
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, observations: observations, now: WinterNight,
            configuration: SessionTestHelper.DefaultConfiguration with
            {
                TakeFlatsOnSessionEnd = true,
                FlatSource = FlatIlluminationSource.TwilightSky,
                FlatSkySunAltitudeBrightDeg = 90,
                FlatSkySunAltitudeDarkDeg = -90,
            }, cancellationToken: ct);
        ctx.Camera.TrueBestFocus = 1000;
        ctx.Camera.FocusPosition = 1000;
        await ctx.Focuser.BeginMoveAsync(1000, ct);
        var mount = (FakeMountDriver)ctx.Mount;
        var isPulled = false;
        void Pull()
        {
            if (!isPulled)
            {
                isPulled = true;
                mount.Unplug();
                if (comesBack)
                {
                    // Started again, it takes the pole for where it stands.
                    mount.OpenedAgain = c => mount.SetPositionAsync(0, 90, c);
                    mount.PlugIn();
                }
            }
        }
        ctx.Session.PhaseChanged += (_, e) =>
        {
            if (e.NewPhase == pulledAt)
            {
                if (isDuringExposure)
                {
                    ctx.Camera.ExposureStarted = _ => Pull();
                }
                else
                {
                    Pull();
                }
            }
        };

        ctx.TimeProvider.ExternalTimePump = true;
        var run = ctx.Track(Task.Run(async () => await ctx.Session.RunAsync(ctx.Token), ctx.Token));
        var hasLostItsCamera = false;
        await ctx.TimeProvider.PumpUntilCompletedAsync(run, TimeSpan.FromHours(24),
            onIteration: _ =>
            {
                if (isCameraLost && !hasLostItsCamera && ctx.Session.TotalFramesWritten > 0)
                {
                    hasLostItsCamera = true;
                    for (var reconnect = 0; reconnect < 5; reconnect++)
                    {
                        ctx.Session.OnDriverReconnect(ctx.Camera);
                    }
                }
                return ValueTask.CompletedTask;
            },
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);
        await run;

        output.WriteLine($"The run ended {ctx.Session.Phase} with {ctx.Session.TotalFramesWritten} frames: {ctx.Session.FailureReason}");
        (isPulled, hasLostItsCamera).ShouldBe((true, isCameraLost), "premise");
        ctx.Session.TotalFramesWritten.ShouldBeGreaterThan(0, "premise: the night had its lights");
        ctx.Session.Phase.ShouldBe(SessionPhase.Failed);
        var reason = ctx.Session.FailureReason.ShouldNotBeNull();
        reason.ShouldContain(comesBack ? "not parked" : $"could neither stop nor park {mount.Name}");
        if (isCameraLost)
        {
            reason.ShouldStartWith($"{ctx.Camera.Name} keeps losing its connection.");
        }
    }

    /// <summary>
    /// A night that the mount's limit ended is a complete one: the mount stands where it may, and nothing is broken. Here it has no tracking-off and comes to its
    /// limit in the gap between two targets, where the imaging loop, which ends a run at a limit itself, does not look.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ANightThatAMountLimitEndedIsComplete()
    {
        static ScheduledObservation FiveMinutesOf(string name, double ra, double dec, TimeSpan after) => new(
            new Target(ra, dec, name, null), WinterNight + after, TimeSpan.FromMinutes(5), AcrossMeridian: false,
            FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(TimeSpan.FromSeconds(30)), Gain: 0, Offset: 0);

        var ct = TestContext.Current.CancellationToken;
        // At WinterNight (22:00 UTC, Vienna 16.3°E) LST is ~4.65 h, so RA 6.5 h starts nearly two
        // hours east of the meridian (altitude ~54°) and lands on the east side even if a busy
        // runner advances the clock well past the first hour before the goto, then crosses and
        // trips the 40-minute meridian limit well before "Late" at +4 h (#3021).
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight,
            observations: [FiveMinutesOf("Early", 6.5, 20.0, TimeSpan.Zero), FiveMinutesOf("Late", 9.0, 20.0, TimeSpan.FromHours(4))],
            mountLimits: new MountLimitConfiguration(Enabled: true), coupleCameraToMount: false, cancellationToken: ct);
        ctx.Camera.TrueBestFocus = 1000;
        ctx.Camera.FocusPosition = 1000;
        await ctx.Focuser.BeginMoveAsync(1000, ct);
        await ctx.Mount.SetTrackingAsync(true, ct);
        ctx.Mount.ShouldBeOfType<FakeMountDriver>().CanSetTracking = false;

        ctx.TimeProvider.ExternalTimePump = true;
        var run = ctx.Track(Task.Run(async () => await ctx.Session.RunAsync(ctx.Token), ctx.Token));
        await ctx.TimeProvider.PumpUntilCompletedAsync(run, TimeSpan.FromHours(24), progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);
        await run;

        output.WriteLine($"The run ended {ctx.Session.Phase} with {ctx.Session.TotalFramesWritten} frames: {ctx.Session.FailureReason ?? "no failure"}; {ctx.Session.MountLimitVerdict.Describe()}");
        ctx.Session.MountLimitVerdict.Kind.ShouldBe(MountLimitKind.Meridian, "premise: the limit ended it");
        ctx.Session.CurrentObservationIndex.ShouldBe(1, "premise: before the second target");
        ctx.Session.TotalFramesWritten.ShouldBeGreaterThan(0, "the first target was imaged");
        ctx.Session.Phase.ShouldBe(SessionPhase.Complete, ctx.Session.FailureReason);
        ctx.Session.FailureReason.ShouldBeNull();
    }

    // --- GetMountUtcNowAsync ---

    [Fact(Timeout = 120_000)]
    public async Task GivenConnectedMountWhenGetMountUtcNowThenReturnsTimeProviderTime()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);

        var mountTime = await ctx.Session.GetMountUtcNowAsync(ct);
        var providerTime = ctx.TimeProvider.GetUtcNow().UtcDateTime;

        // Mount time should be close to the time provider's time (may differ by serial round-trip)
        Math.Abs((mountTime - providerTime).TotalSeconds).ShouldBeLessThan(5);

        // Advance time and verify mount time follows
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromMinutes(10), ct);
        var mountTimeAfter = await ctx.Session.GetMountUtcNowAsync(ct);
        mountTimeAfter.ShouldBeGreaterThan(mountTime);

        output.WriteLine($"Mount time: {mountTime:u} → {mountTimeAfter:u}");
    }

    /// <summary>The run looks at the mount's clock many times a minute, all night, and one lost reply used to be thrown out of it.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AMountClockThatDoesNotAnswerIsReckonedFromThisComputers()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);
        var mount = (FakeMountDriver)ctx.Mount;
        await ctx.Session.GetMountUtcNowAsync(ct);

        mount.UnansweredReads[nameof(IMountDriver.TryGetUTCDateFromMountAsync)] = 3;
        for (var look = 0; look < 3; look++)
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMinutes(1), ct);
            (await ctx.Session.GetMountUtcNowAsync(ct)).ShouldBe(ctx.TimeProvider.GetUtcNow().UtcDateTime, TimeSpan.FromSeconds(1));
        }

        mount.UnansweredReads[nameof(IMountDriver.TryGetUTCDateFromMountAsync)].ShouldBe(0, "premise");
    }

    // --- WriteImageToFitsFileAsync ---

    [Fact(Timeout = 120_000)]
    public async Task GivenImageWhenWriteToFitsThenFileCreatedOnDisk()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);

        // Create a small synthetic image with valid metadata (Filter.Name must not be empty)
        var array = SyntheticStarFieldRenderer.Render(64, 64, defocusSteps: 0, exposureSeconds: 1, noiseSeed: 42);
        var meta = new ImageMeta("FakeCamera", WinterNight, TimeSpan.FromSeconds(30), FrameType.Light,
            "TestTelescope", 3.8f, 3.8f, 1000, 1000, Filter.Unknown, 1, 1, -10f, SensorType.Monochrome, 0, 0, RowOrder.TopDown, 48.2f, 16.3f);
        var image = new Image([array], BitDepth.Float32, 1f, 0f, 0f, meta);

        var observation = new ScheduledObservation(
            new Target(5.0, 20.0, "TestTarget", null),
            WinterNight, TimeSpan.FromMinutes(5),
            AcrossMeridian: false, FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(TimeSpan.FromSeconds(30)), Gain: 0, Offset: 0);

        var imageWrite = new QueuedImageWrite(image, observation, WinterNight, 1, TimeSpan.FromSeconds(30), CameraIndex: 0);
        await ctx.Session.WriteImageToFitsFileAsync(imageWrite);

        // Verify the FITS file was created
        var outputDir = ctx.External.ImageOutputFolder;
        var fitsFiles = outputDir.GetFiles("*.fits", System.IO.SearchOption.AllDirectories);
        fitsFiles.Length.ShouldBeGreaterThan(0, "should have written at least one FITS file");

        output.WriteLine($"FITS written: {fitsFiles[0].FullName} ({fitsFiles[0].Length} bytes)");
    }

    // --- EstimateTimeUntilTargetRisesAsync ---

    [Fact(Timeout = 120_000)]
    public async Task GivenRisingTargetWhenEstimateRiseTimeThenReturnsPositiveTimeSpan()
    {
        // At Dec 15 22:00 UTC from Vienna, Seagull Nebula (RA=7.06, Dec=-10.45) is low and rising.
        // It should clear 30° within a few hours.
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);

        var target = new Target(7.06, -10.45, "SeagullNebula", null);
        var result = await ctx.Session.EstimateTimeUntilTargetRisesAsync(target, 30, TimeSpan.FromHours(4), ct);

        result.ShouldNotBeNull("rising target should have an estimated rise time");
        result.Value.TotalMinutes.ShouldBeGreaterThan(0, "should need some time to rise above 30°");
        result.Value.TotalHours.ShouldBeLessThan(4, "should rise within the 4-hour lookahead");

        output.WriteLine($"Seagull Nebula rises above 20° in {result.Value.TotalMinutes:F0} minutes");
    }

    [Fact(Timeout = 120_000)]
    public async Task GivenSettingTargetWhenEstimateRiseTimeThenReturnsNull()
    {
        // At Dec 15 22:00 UTC from Vienna, M45 (RA=3.79, Dec=24.12) is at alt ~64° and setting.
        // It won't rise: it's past the meridian and descending.
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output, now: WinterNight, cancellationToken: ct);

        var target = new Target(3.79, 24.12, "M45", null);
        var result = await ctx.Session.EstimateTimeUntilTargetRisesAsync(target, 70, TimeSpan.FromHours(2), ct);

        result.ShouldBeNull("setting target should return null (not rising)");

        output.WriteLine("M45 is setting, correctly returned null");
    }
}

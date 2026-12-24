using Meziantou.Extensions.Logging.Xunit.v3;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Devices.Guider;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// Part 2 of the fake-mount misalignment work: the guide camera couples its
/// rendered star field to the connected mount's misalignment drift. The camera
/// self-resolves the mount from the device hub (mirroring how it self-resolves
/// the catalog DB), so the session / shared layer stays unaware of the coupling.
/// These tests exercise the real <see cref="DeviceHub"/> resolution path.
/// </summary>
public class FakeCameraMountCouplingTests(ITestOutputHelper output)
{
    private const double TestAzMisalignArcmin = 30.0;
    private const double TestAltMisalignArcmin = -10.0;

    /// <summary>
    /// Builds a service provider that registers a real <see cref="DeviceHub"/> so a
    /// camera connected through it can self-resolve the connected mount. The hub is
    /// constructed by DI with this same provider, so the camera's
    /// <see cref="FakeDeviceDriverBase.ServiceProvider"/> resolves the very same hub.
    /// </summary>
    private ServiceProvider BuildHubServiceProvider(FakeExternal external)
    {
        var services = new ServiceCollection();

        // The camera takes the catalogue from its service provider (IExternal no longer serves it),
        // so a test that set one on the FakeExternal registers it here, and one that did not has none.
        if (external.CelestialObjectDB is { } db)
        {
            services.AddSingleton<ICelestialObjectDB>(db);
        }

        return services
            .AddSingleton<IExternal>(external)
            .AddSingleton<ITimeProvider>(external.TimeProvider)
            // Route driver logs to the test output so the new GuideLoop telemetry is visible
            // when running this scenario headlessly. Keep the per-frame FakeCamera "rendering
            // N stars" Debug spam out of the way (Information) so the guide telemetry reads cleanly.
            .AddLogging(b => b
                .SetMinimumLevel(LogLevel.Debug)
                .AddFilter("FakeDevice", LogLevel.Information)
                .AddProvider(new XUnitLoggerProvider(output, false)))
            .AddSingleton<IDeviceHub>(provider => ClockPerDevice.Hub(provider, external.TimeProvider))
            .BuildServiceProvider();
    }

    private static async Task<IMountDriver> ConnectMisalignedMountAsync(IDeviceHub hub, CancellationToken ct,
        double azArcmin = TestAzMisalignArcmin, double altArcmin = TestAltMisalignArcmin)
    {
        var mountDevice = new FakeDevice(DeviceType.Mount, 1, new NameValueCollection
        {
            { "port", "SkyWatcher" },
            { "latitude", "48.2" },
            { "longitude", "16.3" },
            { "polarMisalignmentAzArcmin", azArcmin.ToString() },
            { "polarMisalignmentAltArcmin", altArcmin.ToString() }
        });
        var mount = (IMountDriver)await hub.ConnectAsync(mountDevice, ct);
        await mount.SetSiteLatitudeAsync(48.2, ct);
        await mount.SetSiteLongitudeAsync(16.3, ct);
        return mount;
    }

    /// <summary>
    /// Drives fake time through the cooperative pump (<see cref="FakeTimeProviderWrapper.PumpUntilAsync"/>), which
    /// advances only once the guide loop is parked at a <c>SleepAsync</c> waiter and has had its turn, never a
    /// fixed 250 ms step per real-time yield (#1910: that hand pump let a starved runner skip the loop's frames
    /// and the settle then read a spiky Dec). The guide loop never completes, so the pump runs until
    /// <paramref name="done"/> holds; <paramref name="onIteration"/> runs after each advance, where async driver
    /// reads belong. Prints what the pump's re-park waits cost, since a run-out pays the whole bound in wall time.
    /// </summary>
    private static async Task<TimeSpan> PumpGuiderAsync(FakeTimeProviderWrapper timeProvider, BuiltInGuiderDriver guider,
        Func<bool> done, TimeSpan maxFakeTime, CancellationToken ct, Func<int, ValueTask>? onIteration = null,
        TimeSpan? settleBound = null)
    {
        var wall = global::System.Diagnostics.Stopwatch.StartNew();
        var runOutBefore = timeProvider.ReParkWaitsRunOut;
        var waitedBefore = timeProvider.ReParkWaited;
        var bound = settleBound ?? GuideSettleBound;
        var pumped = await timeProvider.PumpUntilAsync(done, maxFakeTime, onIteration,
            progress: () => guider.GuideFrameCount, cancellationToken: ct, settleBound: bound, clockHeld: PulsesOf(guider));
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Pump: {pumped.TotalSeconds:F1} s fake in {wall.Elapsed.TotalSeconds:F1} s wall, re-park bound {bound.TotalMilliseconds} ms, " +
            $"{timeProvider.ReParkWaitsRunOut - runOutBefore} run out, {(timeProvider.ReParkWaited - waitedBefore).TotalSeconds:F1} s in re-park waits");
        return pumped;
    }

    /// <summary>Stops the guider and moves the clock on for it: a stop waits for the pulse the mount is in.</summary>
    private static async Task StopGuiderAsync(FakeTimeProviderWrapper timeProvider, BuiltInGuiderDriver guider, CancellationToken ct)
    {
        var stop = guider.StopCaptureAsync(TimeSpan.FromSeconds(5), ct).AsTask();
        await timeProvider.PumpUntilCompletedAsync(stop, TimeSpan.FromMinutes(1), clockHeld: PulsesOf(guider), cancellationToken: ct);
        await stop;
    }

    /// <summary>The clock waits for the guided mount's pulses: what a pump of these tests passes as <c>clockHeld</c> (#2330).</summary>
    private static Func<bool> PulsesOf(BuiltInGuiderDriver guider)
        => guider.MountDriver.ShouldNotBeNull("the guider is linked to its mount before its clock is pumped").HasAPulseToAttendTo;

    /// <summary>
    /// How long, in real time, each advance waits for the guide loop to park at its next <c>SleepAsync</c> (#1910).
    /// Measured on win-x64 over about 2,000 re-parks of these tests, unloaded: p99 under 50 ms, the longest 437 ms
    /// (calibration's first frames), so the 2 ms default cut real re-parks short. 500 ms is above every one measured.
    /// It is NOT a backstop that never fires: an advance that releases both pulse axes' waits, one of which ends without
    /// parking again, runs it out every few seconds of fake time (80 to 100 times in the misaligned-Skywatcher test), so
    /// each test pays about bound x run-outs of wall time. At 1 s the target test took 85 to 92 s of its 120 s
    /// <c>Timeout</c>; at 500 ms it takes about 50 s. Measurements in docs/architecture/session-test-harness.md.
    /// </summary>
    private static readonly TimeSpan GuideSettleBound = TimeSpan.FromMilliseconds(500);

    /// <summary>Pumps until the guider reports Guiding or raises an error (the calibrate-and-settle wait).</summary>
    private static async Task<TimeSpan> PumpUntilGuidingAsync(FakeTimeProviderWrapper timeProvider, BuiltInGuiderDriver guider,
        Func<string?> guidingError, CancellationToken ct, Func<TimeSpan, ValueTask>? onTick = null)
    {
        var guiding = false;
        var start = timeProvider.GetUtcNow();
        return await PumpGuiderAsync(timeProvider, guider, () => guiding || guidingError() is not null, TimeSpan.FromMinutes(10), ct,
            async _ =>
            {
                if (onTick is not null)
                {
                    await onTick(timeProvider.GetUtcNow() - start);
                }
                guiding = await guider.IsGuidingAsync(ct);
            });
    }

    /// <summary>Pumps a fixed span of fake time (or until the guider errors), paced to the loop.</summary>
    private static Task<TimeSpan> PumpForAsync(FakeTimeProviderWrapper timeProvider, BuiltInGuiderDriver guider,
        TimeSpan span, Func<string?> guidingError, CancellationToken ct, TimeSpan? settleBound = null)
    {
        var until = timeProvider.GetUtcNow() + span;
        return PumpGuiderAsync(timeProvider, guider, () => timeProvider.GetUtcNow() >= until || guidingError() is not null,
            span + TimeSpan.FromMinutes(10), ct, settleBound: settleBound);
    }

    /// <summary>
    /// Arm-and-abort an exposure: this triggers the async mount-pointing snapshot in
    /// <see cref="FakeCameraDriver.StartExposureAsync"/> without paying for a rendered
    /// frame (the drift offset is what we assert on, not the pixels).
    /// </summary>
    private static async Task SnapshotPointingAsync(FakeCameraDriver camera, CancellationToken ct)
    {
        await camera.StartExposureAsync(TimeSpan.FromSeconds(2), FrameType.Light, ct);
        await camera.AbortExposureAsync(ct);
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenGuideCameraCoupledToMisalignedMountWhenTrackingThenStarFieldDriftsWithMount()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output, now: new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero));
        await using var sp = BuildHubServiceProvider(external);
        var hub = sp.GetRequiredService<IDeviceHub>();

        var mount = await ConnectMisalignedMountAsync(hub, ct);

        // Guide camera: the URI names it "GuideCam" so the driver both picks the
        // IMX178M preset and couples to the mount. FL=130mm @ 2.4um -> ~3.8"/px.
        var guideCamUri = new Uri("camera://FakeDevice/FakeGuideCam1#Fake Guide Cam");
        var guideCam = (FakeCameraDriver)await hub.ConnectAsync(new FakeDevice(guideCamUri), ct);
        guideCam.FocalLength = 130;

        // Track + plate-solve sync away from the pole: static offset learned, drift armed.
        // Tracking must be ON: with the axis parked, the believed pointing sweeps at
        // sidereal rate (15"/s) and the 5-minute jump below would read as a GOTO.
        await mount.SetTrackingAsync(true, ct);
        await mount.SyncRaDecAsync(6.0, 45.0, ct);

        // First guide exposure captures the zero-drift reference -> star centred.
        await SnapshotPointingAsync(guideCam, ct);
        var atRef = guideCam.CurrentMountDriftPixels;
        Math.Abs(atRef.X).ShouldBeLessThan(0.05, "the guide star starts centred at acquisition");
        Math.Abs(atRef.Y).ShouldBeLessThan(0.05);

        // Track 5 sidereal minutes -> the misaligned mount drifts (mostly Dec); the
        // next snapshot reflects it on the guide sensor.
        external.TimeProvider.Advance(TimeSpan.FromMinutes(5));
        await SnapshotPointingAsync(guideCam, ct);
        var at5 = guideCam.CurrentMountDriftPixels;
        var mag5 = Math.Sqrt(at5.X * at5.X + at5.Y * at5.Y);
        output.WriteLine($"5min guide-star drift: X={at5.X:F2}px Y={at5.Y:F2}px mag={mag5:F2}px");

        // ~28" Dec / 3.8"/px ~ 7.5px after 5 min: a real, mostly-Dec, non-runaway drift.
        mag5.ShouldBeGreaterThan(1.0, "the guide star must drift as the mount does");
        mag5.ShouldBeLessThan(60.0, "drift must stay realistic, not run away");
        Math.Abs(at5.Y).ShouldBeGreaterThan(Math.Abs(at5.X), "polar-misalignment drift is predominantly in Dec");

        // Drift accumulates with tracking time.
        external.TimeProvider.Advance(TimeSpan.FromMinutes(5));
        await SnapshotPointingAsync(guideCam, ct);
        var at10 = guideCam.CurrentMountDriftPixels;
        var mag10 = Math.Sqrt(at10.X * at10.X + at10.Y * at10.Y);
        output.WriteLine($"10min guide-star drift: mag={mag10:F2}px");
        mag10.ShouldBeGreaterThan(mag5, "guide-star drift grows with tracking time");
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenMainImagingCameraWhenTrackingMisalignedMountThenNoCouplingDrift()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output, now: new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero));
        await using var sp = BuildHubServiceProvider(external);
        var hub = sp.GetRequiredService<IDeviceHub>();

        var mount = await ConnectMisalignedMountAsync(hub, ct);

        // A main imaging camera (URI does NOT name it GuideCam). It renders at its
        // stamped Target and must not double-count the mount drift, or the session's
        // plate-solve centering loop would fight a phantom offset.
        var mainCam = (FakeCameraDriver)await hub.ConnectAsync(new FakeDevice(DeviceType.Camera, 1), ct);
        mainCam.FocalLength = 600;

        await mount.SetTrackingAsync(true, ct);
        await mount.SyncRaDecAsync(6.0, 45.0, ct);

        await SnapshotPointingAsync(mainCam, ct);
        external.TimeProvider.Advance(TimeSpan.FromMinutes(10));
        await SnapshotPointingAsync(mainCam, ct);

        var drift = mainCam.CurrentMountDriftPixels;
        drift.X.ShouldBe(0.0, "the main imaging camera does not couple to the mount drift");
        drift.Y.ShouldBe(0.0);
    }

    /// <summary>
    /// The end-to-end scenario the user hit in the GUI: the built-in guider calibrating
    /// and guiding against the misaligned <see cref="FakeSkywatcherMountDriver"/> through
    /// a coupled <see cref="FakeCameraDriver"/> guide camera, with ST-4 pulses routed to
    /// the camera (<c>pulseGuideSource=Camera</c> -- the Test profile's setting). Asserts
    /// the loop calibrates, reaches Guiding, and then STAYS locked with bounded RMS for
    /// minutes while the mount keeps drifting -- the corrections null the misalignment drift.
    /// <para>
    /// Requires <see cref="FakeTimeProviderWrapper.ExternalTimePump"/> so this pump is the
    /// SOLE clock: otherwise the guide loop's own <c>SleepAsync</c> calls advance fake time
    /// too, and the two competing clocks scramble the exposure/correction cadence into a
    /// spurious limit cycle (a test artifact, not a real guiding fault).
    /// </para>
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenBuiltInGuiderWithMisalignedSkywatcherAndCameraPulseWhenCalibrateAndGuideThenStaysLockedWhileMountDrifts()
    {
        var ct = TestContext.Current.CancellationToken;
        var timeProvider = new FakeTimeProviderWrapper(new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero));
        var external = new FakeExternal(output, timeProvider);
        await using var sp = BuildHubServiceProvider(external);
        var hub = sp.GetRequiredService<IDeviceHub>();

        // Misaligned SkyWatcher, tracking, centred away from the pole (alignment learned
        // -> the residual polar-axis drift is now what the guider must chase).
        var mount = await ConnectMisalignedMountAsync(hub, ct);
        await mount.SetTrackingAsync(true, ct);
        await mount.SyncRaDecAsync(6.0, 45.0, ct);

        // Guide camera: URI names it GuideCam (couples to the mount drift); shrink the
        // readout so the per-frame render stays cheap across the long calibrate+guide loop.
        var guideCam = (FakeCameraDriver)await hub.ConnectAsync(
            new FakeDevice(new Uri("camera://FakeDevice/FakeGuideCam1#Fake Guide Cam")), ct);
        guideCam.FocalLength = 130;
        guideCam.BinX = 1;
        guideCam.NumX = 800;
        guideCam.NumY = 600;

        // Built-in guider with ST-4 routed to the camera -- exactly the Test profile.
        var guiderDevice = new BuiltInGuiderDevice(
            new Uri("guider://BuiltInGuiderDevice/builtin?pulseGuideSource=Camera#Built-in Guider"));
        var guider = new BuiltInGuiderDriver(guiderDevice, sp);
        await guider.ConnectAsync(ct);
        guider.LinkDevices(mount, guideCam);

        string? guidingError = null;
        guider.GuidingErrorEvent += (_, e) => guidingError = e.Message;

        // Drive time SOLELY from this pump now -- otherwise the guide loop's own
        // SleepAsync calls would also advance fake time, racing the pump and
        // scrambling the exposure<->correction timing.
        timeProvider.ExternalTimePump = true;

        // Kick off calibration + guiding (runs as a background task).
        await guider.GuideAsync(settlePixels: 1.5, settleTime: 3.0, settleTimeout: 90.0, ct);

        // Cooperative time pump: advance fake time so exposures complete and the loop
        // iterates, yielding to the background task between steps. Never SleepAsync here.
        await PumpUntilGuidingAsync(timeProvider, guider, () => guidingError, ct);

        // Calibration must have acquired a star, measured rates/angle, and settled --
        // i.e. the built-in guider calibrates cleanly against the misaligned SkyWatcher
        // + coupled guide cam with ST-4 on the camera (the exact Test-profile scenario).
        guidingError.ShouldBeNull("calibration must not raise an error (acquire star + measure displacement)");
        (await guider.IsGuidingAsync(ct)).ShouldBeTrue(
            "the guider must reach the Guiding state after calibrating + settling against the misaligned mount");

        // At settle the lifetime RMS is tiny -- both axes converged cleanly.
        var settleStats = await guider.GetStatsAsync(ct);
        settleStats.ShouldNotBeNull();
        output.WriteLine(
            $"At-settle: TotalRMS={settleStats.TotalRMS:F2}\" RaRMS={settleStats.RaRMS:F2}\" DecRMS={settleStats.DecRMS:F2}\"");
        settleStats.TotalRMS.ShouldBeLessThan(3.0, "calibration + settle must converge cleanly (sub-3\" RMS)");

        // Guide for ~2 more minutes of fake time: the misaligned mount keeps drifting
        // (mostly Dec) the whole time, but the guider's camera ST-4 corrections null it,
        // so guiding stays locked. (Earlier this looked unstable -- that was a test bug:
        // without ExternalTimePump the guide loop's own SleepAsync calls advanced fake
        // time AND so did the pump, two clocks racing. With a single clock the loop is
        // rock-solid; the GuideLoop itself was never at fault.)
        await PumpForAsync(timeProvider, guider, TimeSpan.FromSeconds(175), () => guidingError, ct);
        guidingError.ShouldBeNull("guiding must stay healthy while the mount drifts");
        (await guider.IsGuidingAsync(ct)).ShouldBeTrue("guiding must stay locked, not fall out");

        var sustainedStats = await guider.GetStatsAsync(ct);
        sustainedStats.ShouldNotBeNull();
        output.WriteLine(
            $"Sustained: TotalRMS={sustainedStats.TotalRMS:F2}\" RaRMS={sustainedStats.RaRMS:F2}\" " +
            $"DecRMS={sustainedStats.DecRMS:F2}\" PeakRa={sustainedStats.PeakRa:F2}\" PeakDec={sustainedStats.PeakDec:F2}\"");
        // The corrections track the drift -> bounded RMS, NOT the runaway we saw with the
        // broken two-clock harness. Generous bound: the mount drift + PE residual + centroid
        // noise should stay well under a few arcsec on this coarse (~3.8"/px) guide scope.
        sustainedStats.TotalRMS.ShouldBeLessThan(5.0, "sustained guiding must stay locked against the drift");

        // Instrumentation: an occasional re-lock onto another star is normal (a star can leave the
        // frame, a satellite can pass), but REPEATED swapping is the instability the user reported --
        // each swap resets the guide reference and jumps the error graph ("the selected guide star
        // keeps changing" + the Dec flip-flop). Over a ~2-minute locked run with bounded RMS the lock
        // should hold steady, so swaps should be rare; a storm of them would fail this.
        output.WriteLine(
            $"Instrumentation: starLost={guider.GuideStarLostEvents} reacq={guider.GuideReacquisitionEvents} differentStar={guider.GuideDifferentStarReacquisitions}");
        guider.GuideDifferentStarReacquisitions.ShouldBeLessThanOrEqualTo(2,
            "an isolated re-lock is acceptable, but repeatedly swapping the guide star while supposedly locked is the reported instability");

        await StopGuiderAsync(timeProvider, guider, ct);
    }

    /// <summary>
    /// Regression: a dither must SETTLE (not time out) when the only thing polling settle status is
    /// <see cref="IGuider.GetSettleProgressAsync"/> -- which is exactly what the dither-wait loop in
    /// <c>IGuider.DitherAsync</c> uses. The settle state machine (Settling -> Guiding) is advanced by
    /// <c>TryCompleteSettle</c>; it used to be driven only by IsGuidingAsync/IsSettlingAsync, so during
    /// a dither the error settled instantly yet Done never flipped and every dither aborted at the
    /// settle timeout. This test reaches Guiding, dithers, then polls ONLY GetSettleProgressAsync and
    /// asserts Done flips true well within the timeout.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenGuidingWhenDitherThenSettleCompletesViaGetSettleProgressAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        var timeProvider = new FakeTimeProviderWrapper(new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero));
        var external = new FakeExternal(output, timeProvider);
        await using var sp = BuildHubServiceProvider(external);
        var hub = sp.GetRequiredService<IDeviceHub>();

        var mount = await ConnectMisalignedMountAsync(hub, ct);
        await mount.SetTrackingAsync(true, ct);
        await mount.SyncRaDecAsync(6.0, 45.0, ct);

        var guideCam = (FakeCameraDriver)await hub.ConnectAsync(
            new FakeDevice(new Uri("camera://FakeDevice/FakeGuideCam1#Fake Guide Cam")), ct);
        guideCam.FocalLength = 130;
        guideCam.BinX = 1;
        guideCam.NumX = 800;
        guideCam.NumY = 600;

        var guiderDevice = new BuiltInGuiderDevice(
            new Uri("guider://BuiltInGuiderDevice/builtin?pulseGuideSource=Camera#Built-in Guider"));
        var guider = new BuiltInGuiderDriver(guiderDevice, sp);
        await guider.ConnectAsync(ct);
        guider.LinkDevices(mount, guideCam);

        string? guidingError = null;
        guider.GuidingErrorEvent += (_, e) => guidingError = e.Message;

        timeProvider.ExternalTimePump = true;
        await guider.GuideAsync(settlePixels: 1.5, settleTime: 3.0, settleTimeout: 90.0, ct);

        await PumpUntilGuidingAsync(timeProvider, guider, () => guidingError, ct);
        guidingError.ShouldBeNull("calibration must not error");
        (await guider.IsGuidingAsync(ct)).ShouldBeTrue("must reach Guiding before dithering");

        // Dither, then poll ONLY GetSettleProgressAsync (the dither-wait loop's sole poll) -- never
        // IsGuiding/IsSettling, which would mask the bug by driving the transition themselves.
        const double settleTimeoutSec = 60.0;
        await guider.DitherAsync(ditherPixels: 3.0, settlePixels: 1.5, settleTime: 3.0, settleTimeout: settleTimeoutSec, cancellationToken: ct);

        var settled = false;
        SettleProgress? settleProgress = null;
        var pumpedDuringSettle = await PumpGuiderAsync(timeProvider, guider, () => settled || guidingError is not null,
            TimeSpan.FromSeconds(settleTimeoutSec + 30), ct, async i =>
            {
                if (await guider.GetSettleProgressAsync(ct) is { Done: true } progress)
                {
                    settleProgress = progress;
                    settled = true;
                }
            });
        output.WriteLine($"Settled={settled} after {pumpedDuringSettle.TotalSeconds:F1}s (dist={settleProgress?.Distance:F2}px, settlePx={settleProgress?.SettlePx}).");

        guidingError.ShouldBeNull("dither settle must not raise an error");
        settled.ShouldBeTrue("the dither must settle (Done=true) via GetSettleProgressAsync alone, not time out");
        pumpedDuringSettle.TotalSeconds.ShouldBeLessThan(settleTimeoutSec,
            "settle must complete well within the timeout, not ride it out");

        await StopGuiderAsync(timeProvider, guider, ct);
    }

    /// <summary>
    /// Recovery validation via a simulated cloud: a cloud sits over the guide star during the first
    /// calibration attempt so it cannot acquire; the driver RETRIES rather than abandoning the
    /// session, and once the cloud clears the retry calibrates cleanly and guiding starts. Daytime is
    /// irrelevant here -- fake devices, controllable cloud coverage, fake time. The companion to the
    /// divergence-recovery path: this exercises calibration-retry-on-transient-failure.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenCloudDuringFirstCalibrationWhenItClearsThenRetrySucceedsAndGuides()
    {
        var ct = TestContext.Current.CancellationToken;
        var timeProvider = new FakeTimeProviderWrapper(new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero));
        var external = new FakeExternal(output, timeProvider);
        await using var sp = BuildHubServiceProvider(external);
        var hub = sp.GetRequiredService<IDeviceHub>();

        var mount = await ConnectMisalignedMountAsync(hub, ct);
        await mount.SetTrackingAsync(true, ct);
        await mount.SyncRaDecAsync(6.0, 45.0, ct);

        var guideCam = (FakeCameraDriver)await hub.ConnectAsync(
            new FakeDevice(new Uri("camera://FakeDevice/FakeGuideCam1#Fake Guide Cam")), ct);
        guideCam.FocalLength = 130;
        guideCam.BinX = 1;
        guideCam.NumX = 800;
        guideCam.NumY = 600;
        guideCam.CloudCoverage = 0.99; // overcast -> the first calibration attempt cannot acquire a star

        var guiderDevice = new BuiltInGuiderDevice(
            new Uri("guider://BuiltInGuiderDevice/builtin?pulseGuideSource=Camera#Built-in Guider"));
        var guider = new BuiltInGuiderDriver(guiderDevice, sp);
        await guider.ConnectAsync(ct);
        guider.LinkDevices(mount, guideCam);

        string? guidingError = null;
        guider.GuidingErrorEvent += (_, e) => guidingError = e.Message;

        timeProvider.ExternalTimePump = true;
        await guider.GuideAsync(settlePixels: 1.5, settleTime: 3.0, settleTimeout: 90.0, ct);

        var cleared = false;
        var pumped = await PumpUntilGuidingAsync(timeProvider, guider, () => guidingError, ct, onTick: elapsed =>
        {
            // The cloud clears a few seconds in -- after the first attempt has failed, during the
            // retry wait -- so the second calibration attempt finds the star.
            if (!cleared && elapsed > TimeSpan.FromSeconds(3))
            {
                guideCam.CloudCoverage = 0.0;
                cleared = true;
            }
            return ValueTask.CompletedTask;
        });

        output.WriteLine($"clearedCloud={cleared} reachedGuiding={await guider.IsGuidingAsync(ct)} guidingError={guidingError ?? "(none)"} pumped={pumped.TotalSeconds:F0}s");
        cleared.ShouldBeTrue("the first attempt must have stayed cloudy long enough that the cloud-clear path was exercised (else the cloud was too weak to block acquisition)");
        guidingError.ShouldBeNull("a transient cloud during the first calibration must not abort the session -- the retry recovers");
        (await guider.IsGuidingAsync(ct)).ShouldBeTrue("once the cloud clears, the calibration retry must succeed and guiding must start");

        await StopGuiderAsync(timeProvider, guider, ct);
    }

    /// <summary>
    /// User-requested ("delete the model and get a new sample"). Trains a FRESH neural model from
    /// scratch in the misaligned-Skywatcher sim (empty profile -> InitializeRandom + online learning)
    /// over a long run so the blend ramps in and the model learns. Asserts a fresh .ngm is saved (the
    /// new sample) and that guiding never suffers the catastrophic Dec divergence the CORRUPT loaded
    /// model caused (568" / kill-switch in HarmfulLoadedNeuralModelIsHardDisabledBySafetyNet) -- i.e.
    /// the corrupt model was the problem, not neural guiding in general.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task FreshNeuralModelTrainsStablyAndSavesNewSample()
    {
        var ct = TestContext.Current.CancellationToken;
        var timeProvider = new FakeTimeProviderWrapper(new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero));
        var external = new FakeExternal(output, timeProvider);
        await using var sp = BuildHubServiceProvider(external);
        var hub = sp.GetRequiredService<IDeviceHub>();

        var mount = await ConnectMisalignedMountAsync(hub, ct);
        await mount.SetTrackingAsync(true, ct);
        await mount.SyncRaDecAsync(6.0, 45.0, ct);

        var guideCam = (FakeCameraDriver)await hub.ConnectAsync(
            new FakeDevice(new Uri("camera://FakeDevice/FakeGuideCam1#Fake Guide Cam")), ct);
        guideCam.FocalLength = 130;
        guideCam.BinX = 1;
        guideCam.NumX = 800;
        guideCam.NumY = 600;

        // Empty profile -> no .ngm on disk -> the driver initialises a FRESH model and trains it
        // online. Neural forced ON to exercise training (it's opt-in/default-off now).
        var guiderDevice = new BuiltInGuiderDevice(
            new Uri("guider://BuiltInGuiderDevice/builtin?pulseGuideSource=Camera&useNeuralGuider=true#Built-in Guider"));
        var guider = new BuiltInGuiderDriver(guiderDevice, sp);
        await guider.ConnectAsync(ct);
        guider.LinkDevices(mount, guideCam);

        string? guidingError = null;
        guider.GuidingErrorEvent += (_, e) => guidingError = e.Message;

        timeProvider.ExternalTimePump = true;
        await guider.GuideAsync(settlePixels: 1.5, settleTime: 3.0, settleTimeout: 90.0, ct);

        await PumpUntilGuidingAsync(timeProvider, guider, () => guidingError, ct);
        (await guider.IsGuidingAsync(ct)).ShouldBeTrue("must reach Guiding before the training pump");

        // Pump ~1050s so the blend ramp completes and the fresh model trains + saves online.
        // The long pump takes the pump's own 2 ms re-park wait, not the 1 s backstop: it asserts no tight bound, and
        // 525 frames each paying a backstop that a timer-woken wake never answers ran past its 180 s timeout.
        await PumpForAsync(timeProvider, guider, TimeSpan.FromSeconds(1050), () => guidingError, ct, settleBound: TimeSpan.FromMilliseconds(2));

        var stats = await guider.GetStatsAsync(ct);
        stats.ShouldNotBeNull();

        await StopGuiderAsync(timeProvider, guider, ct);

        var ngDir = new System.IO.DirectoryInfo(System.IO.Path.Combine(external.ProfileFolder.FullName, "NeuralGuider"));
        var savedSamples = ngDir.Exists ? ngDir.GetFiles("*.ngm") : System.Array.Empty<System.IO.FileInfo>();

        output.WriteLine(
            $"Fresh model: NeuralActive={guider.GuideNeuralActive} DecRMS={stats.DecRMS:F2}\" PeakDec={stats.PeakDec:F2}\" " +
            $"savedSamples={savedSamples.Length} starLost={guider.GuideStarLostEvents}");

        guidingError.ShouldBeNull("fresh-model guiding must not raise a fatal error");
        savedSamples.Length.ShouldBeGreaterThan(0, "online learning must save a fresh model sample (the 'new sample')");
        stats.DecRMS.ShouldBeLessThan(60.0,
            "a fresh model must not reproduce the corrupt model's catastrophic Dec divergence (568\")");
    }

    /// <summary>
    /// Regression for the "guider flatlines after slewing to the target" session bug: the
    /// zero-drift reference was captured once per driver lifetime, so after a GOTO the random
    /// star field rendered with an offset equal to the whole slew (tens of thousands of pixels)
    /// and every post-slew guide frame was starless. A pointing jump far beyond anything drift
    /// can produce must re-baseline the reference so the drift term restarts near zero, while
    /// ordinary tracking drift (the signal the guider nulls) must survive untouched.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task GivenGuideCameraWhenMountGotosToNewTargetThenDriftReferenceRebaselines()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output, now: new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero));
        await using var sp = BuildHubServiceProvider(external);
        var hub = sp.GetRequiredService<IDeviceHub>();

        var mount = await ConnectMisalignedMountAsync(hub, ct);
        await mount.SetTrackingAsync(true, ct);

        var guideCam = (FakeCameraDriver)await hub.ConnectAsync(
            new FakeDevice(new Uri("camera://FakeDevice/FakeGuideCam1#Fake Guide Cam")), ct);
        guideCam.FocalLength = 130;

        await mount.SyncRaDecAsync(6.0, 45.0, ct);
        await SnapshotPointingAsync(guideCam, ct); // zero-drift reference at the calibration spot

        // Track 5 minutes: genuine misalignment drift accumulates and must NOT re-baseline.
        external.TimeProvider.Advance(TimeSpan.FromMinutes(5));
        await SnapshotPointingAsync(guideCam, ct);
        var beforeSlew = guideCam.CurrentMountDriftPixels;
        Math.Sqrt(beforeSlew.X * beforeSlew.X + beforeSlew.Y * beforeSlew.Y)
            .ShouldBeGreaterThan(1.0, "ordinary tracking drift must survive (no spurious re-baseline)");

        // GOTO to the actual target (the user's failing scenario: calibrate near one pointing,
        // then slew away). 2° is far beyond the 10' slew-detection threshold.
        await mount.BeginSlewRaDecAsync(6.2, 43.0, ct);
        for (var i = 0; i < 600 && await mount.IsSlewingAsync(ct); i++)
        {
            external.TimeProvider.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(1, ct);
        }
        (await mount.IsSlewingAsync(ct)).ShouldBeFalse("slew must complete within the pumped window");

        await SnapshotPointingAsync(guideCam, ct);
        var afterSlew = guideCam.CurrentMountDriftPixels;
        var magAfter = Math.Sqrt(afterSlew.X * afterSlew.X + afterSlew.Y * afterSlew.Y);
        output.WriteLine($"drift after GOTO: X={afterSlew.X:F2}px Y={afterSlew.Y:F2}px (thousands of px before the fix)");
        magAfter.ShouldBeLessThan(1.0,
            "the GOTO must re-baseline the zero-drift reference so the field starts fresh at the new target");
    }

    /// <summary>
    /// Regression for "guiding starts on a starless field and flatlines silently": with a
    /// reusable in-memory calibration, the guide-start path skipped any acquisition check and
    /// called SetLockPosition on nothing: the loop then reported healthy Guiding/Settling with
    /// an empty graph forever. Acquisition is now gated: bounded retries, then a loud
    /// GuidingErrorEvent and a return to Idle.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenCloudWhenGuidingRestartsWithReusedCalibrationThenAcquisitionFailsLoudly()
    {
        var ct = TestContext.Current.CancellationToken;
        var timeProvider = new FakeTimeProviderWrapper(new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero));
        var external = new FakeExternal(output, timeProvider);
        await using var sp = BuildHubServiceProvider(external);
        var hub = sp.GetRequiredService<IDeviceHub>();

        var mount = await ConnectMisalignedMountAsync(hub, ct);
        await mount.SetTrackingAsync(true, ct);
        await mount.SyncRaDecAsync(6.0, 45.0, ct);

        var guideCam = (FakeCameraDriver)await hub.ConnectAsync(
            new FakeDevice(new Uri("camera://FakeDevice/FakeGuideCam1#Fake Guide Cam")), ct);
        guideCam.FocalLength = 130;
        guideCam.BinX = 1;
        guideCam.NumX = 800;
        guideCam.NumY = 600;

        // 2 attempts, 1s retry delay: keep the deliberately-failing path fast (advanced knobs).
        var guiderDevice = new BuiltInGuiderDevice(new Uri(
            "guider://BuiltInGuiderDevice/builtin?pulseGuideSource=Camera&maxCalibrationAttempts=2&calibrationRetryDelaySeconds=1#Built-in Guider"));
        var guider = new BuiltInGuiderDriver(guiderDevice, sp);
        await guider.ConnectAsync(ct);
        guider.LinkDevices(mount, guideCam);

        string? guidingError = null;
        guider.GuidingErrorEvent += (_, e) => guidingError = e.Message;

        timeProvider.ExternalTimePump = true;
        await guider.GuideAsync(settlePixels: 1.5, settleTime: 3.0, settleTimeout: 90.0, ct);

        await PumpUntilGuidingAsync(timeProvider, guider, () => guidingError, ct);
        guidingError.ShouldBeNull("the clean first calibration must succeed");
        (await guider.IsGuidingAsync(ct)).ShouldBeTrue("must reach Guiding so a calibration is cached for reuse");

        // Stop (slew-to-target in a real session), cloud over, restart with the cached calibration.
        await StopGuiderAsync(timeProvider, guider, ct);

        // Drain the loop's in-flight exposure before restarting; a real session slews for a
        // minute between stop and restart, so the camera is never still Exposing at re-start.
        await PumpForAsync(timeProvider, guider, TimeSpan.FromSeconds(10), () => guidingError, ct);

        // Full overcast: CloudCoverage >= 1.0 renders genuinely starless frames (partial
        // cloud attenuation caps at 90% and lets the brightest star through; ST-4
        // mega-pulses are no longer usable as a stand-in; they now physically move the
        // mount, and the camera's slew detection would just re-baseline to a fresh field).
        guideCam.CloudCoverage = 1.0;
        await guider.GuideAsync(settlePixels: 1.5, settleTime: 3.0, settleTimeout: 90.0, ct);

        // Pump fake time until the background acquisition loop actually completes (it exhausts its
        // bounded retries on the starless field, fires the error, and returns to Idle in its finally),
        // NOT until a fixed fake-time budget elapses. The old budget-bounded pump flaked under CI load:
        // the test thread blasts through all iterations (burning the whole fake-time budget) before
        // the thread-pool-starved loop finishes its exposures + retry sleeps, so guidingError was still
        // null at the assert. Awaiting the task also closes the race where GuidingErrorEvent fires
        // before the finally runs ForceState(Idle). The [Fact(Timeout)] is the hard backstop.
        var failTask = guider.GuideLoopTask.ShouldNotBeNull("the second GuideAsync must start a background acquisition loop");
        await timeProvider.PumpUntilCompletedAsync(failTask, TimeSpan.FromMinutes(10),
            progress: () => guider.GuideFrameCount, clockHeld: PulsesOf(guider), cancellationToken: ct);
        await failTask; // surface any unexpected exception and guarantee the finally (state -> Idle) has run

        guidingError.ShouldNotBeNull("starting to guide on a starless field must fail loudly, not flatline");
        guidingError.ShouldContain("no usable guide star");
        (await guider.IsGuidingAsync(ct)).ShouldBeFalse("the driver must return to Idle after giving up");
    }

    /// <summary>
    /// Star loss during guiding must surface as the PHD2-style "LostLock" app state (red label +
    /// notification upstream) instead of a healthy-looking Guiding/Settling with a flat graph; 
    /// and must clear back to Guiding once the tracker re-acquires.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenCloudDuringGuidingThenStatusReportsLostLockAndRecoversOnClear()
    {
        var ct = TestContext.Current.CancellationToken;
        var timeProvider = new FakeTimeProviderWrapper(new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero));
        var external = new FakeExternal(output, timeProvider);
        await using var sp = BuildHubServiceProvider(external);
        var hub = sp.GetRequiredService<IDeviceHub>();

        var mount = await ConnectMisalignedMountAsync(hub, ct);
        await mount.SetTrackingAsync(true, ct);
        await mount.SyncRaDecAsync(6.0, 45.0, ct);

        var guideCam = (FakeCameraDriver)await hub.ConnectAsync(
            new FakeDevice(new Uri("camera://FakeDevice/FakeGuideCam1#Fake Guide Cam")), ct);
        guideCam.FocalLength = 130;
        guideCam.BinX = 1;
        guideCam.NumX = 800;
        guideCam.NumY = 600;

        var guiderDevice = new BuiltInGuiderDevice(
            new Uri("guider://BuiltInGuiderDevice/builtin?pulseGuideSource=Camera#Built-in Guider"));
        var guider = new BuiltInGuiderDriver(guiderDevice, sp);
        await guider.ConnectAsync(ct);
        guider.LinkDevices(mount, guideCam);

        string? guidingError = null;
        guider.GuidingErrorEvent += (_, e) => guidingError = e.Message;

        timeProvider.ExternalTimePump = true;
        await guider.GuideAsync(settlePixels: 1.5, settleTime: 3.0, settleTimeout: 90.0, ct);

        await PumpUntilGuidingAsync(timeProvider, guider, () => guidingError, ct);
        guidingError.ShouldBeNull();
        (await guider.IsGuidingAsync(ct)).ShouldBeTrue("must reach Guiding before the cloud rolls in");
        (await guider.GetStatusAsync(ct)).AppState.ShouldBe("Guiding");

        // Full overcast: CloudCoverage >= 1.0 renders genuinely starless frames, so the
        // tracker loses the star persistently. (Partial cloud attenuation caps at 90%,
        // which a bright locked star survives; the previous ST-4 mega-pulse stand-in now
        // physically moves the mount and would read as a GOTO instead.)
        guideCam.CloudCoverage = 1.0;
        string? appState = null;
        async ValueTask PumpUntilStateAsync(string wanted)
        {
            var until = timeProvider.GetUtcNow() + TimeSpan.FromMinutes(3);
            await PumpGuiderAsync(timeProvider, guider, () => appState == wanted || timeProvider.GetUtcNow() >= until,
                TimeSpan.FromMinutes(10), ct, async i => (appState, _) = await guider.GetStatusAsync(ct));
        }
        await PumpUntilStateAsync("LostLock");
        appState.ShouldBe("LostLock", "a starless guide frame must surface as LostLock, not a healthy-looking flatline");

        // The cloud clears: the tracker re-acquires and the state returns to Guiding.
        guideCam.CloudCoverage = 0.0;
        await PumpUntilStateAsync("Guiding");
        appState.ShouldBe("Guiding", "once the cloud clears the tracker re-acquires and the lost-lock flag clears");

        await StopGuiderAsync(timeProvider, guider, ct);
    }

    /// <summary>
    /// The coupled guide star is ACQUIRABLE, and the lock survives drift far beyond one search
    /// radius. Both halves were once believed broken -- a session test opted out of coupling on the
    /// stated grounds that "TryAcquire fails on every guide frame" -- and neither is: the tracker
    /// locks on the first frame and is still holding the same star after it has drifted the better
    /// part of a hundred pixels.
    /// <para>
    /// Drift beyond the search radius is the interesting half, because losing the lock is SILENT
    /// rather than loud. Re-acquisition re-locks on wherever the star now is, so the reported delta
    /// is ZERO: the guider learns a new lock position instead of an error and issues no correction,
    /// while the drift that broke the lock carries on. A guider that has quietly stopped guiding
    /// looks exactly like one with nothing to correct, so assert on the DELTA, never merely on
    /// <see cref="GuiderCentroidTracker.IsAcquired"/>, which a re-lock keeps true.
    /// </para>
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenACoupledGuideStarThenItIsAcquiredAndTheLockSurvivesLargeDrift()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output, now: new DateTimeOffset(2025, 12, 15, 22, 0, 0, TimeSpan.Zero));
        await using var sp = BuildHubServiceProvider(external);
        var hub = sp.GetRequiredService<IDeviceHub>();

        var mount = await ConnectMisalignedMountAsync(hub, ct);
        await mount.SetTrackingAsync(true, ct);
        await mount.SyncRaDecAsync(6.0, 45.0, ct);

        // Same shape the session helper builds: a guide scope at 130 mm, subframed.
        var guideCam = (FakeCameraDriver)await hub.ConnectAsync(
            new FakeDevice(new Uri("camera://FakeDevice/FakeGuideCam1#Fake Guide Cam")), ct);
        guideCam.FocalLength = 130;
        guideCam.NumX = 512;
        guideCam.NumY = 512;

        IExternal ext = external;
        var tracker = new GuiderCentroidTracker(maxStars: 4);

        async Task<double> ProcessOneFrameAsync()
        {
            var frame = await BuiltInGuiderDriver.CaptureGuideFrameAsync(
                guideCam, TimeSpan.FromSeconds(2), external.TimeProvider, ext.ImageReadyPollInterval, ct);
            var result = tracker.ProcessFrame(frame.GetChannelArray(0));
            frame.Release();
            return result?.DeltaY ?? double.NaN;
        }

        await ProcessOneFrameAsync();
        tracker.IsAcquired.ShouldBeTrue("the coupled guide star must be acquirable on the first frame");

        // Drift the field past the search radius BETWEEN CONSECUTIVE FRAMES, which is the case the
        // recovery exists for. Small steps are not a weaker version of this test, they are a
        // different one that cannot fail: the tracker re-centres on each frame, so drift accumulated
        // 0.8 px at a time never presents a single step it cannot follow, and this test passed with
        // the recovery deleted until the gap was widened. 15 minutes of this misalignment is ~24 px,
        // comfortably outside the 16 px radius and inside the 48 px recovery bound.
        var deltaY = double.NaN;
        for (var i = 0; i < 6; i++)
        {
            external.TimeProvider.Advance(TimeSpan.FromMinutes(15));
            deltaY = await ProcessOneFrameAsync();
        }

        var drift = Math.Abs(guideCam.CurrentMountDriftPixels.Y);
        drift.ShouldBeGreaterThan(40.0, "premise: the field must actually drift much further than one search radius");
        tracker.IsAcquired.ShouldBeTrue("the tracker must not have given the star up");
        Math.Abs(deltaY).ShouldBeGreaterThan(drift * 0.5,
            $"the reported delta must still measure the drift ({drift:F1} px); a delta near zero is the "
            + "signature of a re-lock, where the guider silently adopts the drifted position as its new reference");
    }

    /// <summary>
    /// With a catalog DB wired, the guide camera projects REAL catalog stars at the coupled
    /// mount's live pointing (guide-scope cone error + camera roll applied), so it produces an
    /// acquirable star field at ANY pointing, including immediately after a GOTO, which was the
    /// random-field fallback's failure mode.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenCatalogDbThenGuideCamRendersAcquirableStarsAtAnyMountPointing()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output, now: new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero));
        external.CelestialObjectDB = await SharedCatalogDB.InitAsync(ct);

        await using var sp = BuildHubServiceProvider(external);
        var hub = sp.GetRequiredService<IDeviceHub>();

        var mount = await ConnectMisalignedMountAsync(hub, ct);
        await mount.SetTrackingAsync(true, ct);
        await mount.SyncRaDecAsync(6.0, 45.0, ct);

        var guideCam = (FakeCameraDriver)await hub.ConnectAsync(
            new FakeDevice(new Uri("camera://FakeDevice/FakeGuideCam1#Fake Guide Cam")), ct);
        guideCam.FocalLength = 130;
        guideCam.BinX = 1;
        guideCam.NumX = 800;
        guideCam.NumY = 600;

        IExternal externalItf = external; // ImageReadyPollInterval is a default interface member
        var frame = await BuiltInGuiderDriver.CaptureGuideFrameAsync(
            guideCam, TimeSpan.FromSeconds(2), external.TimeProvider, externalItf.ImageReadyPollInterval, ct);
        var tracker = new GuiderCentroidTracker(maxStars: 1);
        tracker.ProcessFrame(frame.GetChannelArray(0));
        frame.Release();
        tracker.IsAcquired.ShouldBeTrue("catalog stars must render at the initial pointing");

        // GOTO elsewhere and capture again: the field must follow the mount.
        await mount.BeginSlewRaDecAsync(6.2, 43.0, ct);
        for (var i = 0; i < 600 && await mount.IsSlewingAsync(ct); i++)
        {
            external.TimeProvider.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(1, ct);
        }
        (await mount.IsSlewingAsync(ct)).ShouldBeFalse("slew must complete within the pumped window");

        var frame2 = await BuiltInGuiderDriver.CaptureGuideFrameAsync(
            guideCam, TimeSpan.FromSeconds(2), external.TimeProvider, externalItf.ImageReadyPollInterval, ct);
        var tracker2 = new GuiderCentroidTracker(maxStars: 1);
        tracker2.ProcessFrame(frame2.GetChannelArray(0));
        frame2.Release();
        tracker2.IsAcquired.ShouldBeTrue(
            "the star field must follow the mount to the new pointing; this was the starless-after-slew bug");
    }

    /// <summary>
    /// Frame-correctness regression (the "centering stuck at 22 arcmin" bug): the SkyWatcher
    /// protocol reports TOPOCENTRIC (JNOW) coordinates, but the synthetic sky is the J2000
    /// catalog. The guide camera must therefore frame-convert the coupled mount's pointing
    /// before projecting catalog stars; treating the native read as J2000 shifts the rendered
    /// sky by ~25 years of precession.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task GivenTopocentricSkywatcherThenGuideCamProjectsAtJ2000ConvertedPointing()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output, now: new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero));
        external.CelestialObjectDB = await SharedCatalogDB.InitAsync(ct);

        await using var sp = BuildHubServiceProvider(external);
        var hub = sp.GetRequiredService<IDeviceHub>();

        var mount = await ConnectMisalignedMountAsync(hub, ct);
        await mount.SetTrackingAsync(true, ct);
        await mount.SyncRaDecAsync(6.0, 45.0, ct); // native (JNOW) coordinates

        var guideCam = (FakeCameraDriver)await hub.ConnectAsync(
            new FakeDevice(new Uri("camera://FakeDevice/FakeGuideCam1#Fake Guide Cam")), ct);
        guideCam.FocalLength = 130;
        guideCam.BinX = 1;
        guideCam.NumX = 800;
        guideCam.NumY = 600;
        // Zero the realism offsets so the projection centre is the converted pointing exactly.
        guideCam.GuideOffsetArcmin = 0;
        guideCam.CameraRollDeg = 0;

        // Expected J2000 centre computed through the same SOFA path the driver helper uses.
        var transform = await mount.TryGetTransformAsync(ct);
        transform.ShouldNotBeNull();
        transform.SetTopocentric(6.0, 45.0);
        transform.Refresh();
        var expectedRa = transform.RAJ2000;
        var expectedDec = transform.DecJ2000;

        IExternal externalItf = external;
        var frame = await BuiltInGuiderDriver.CaptureGuideFrameAsync(
            guideCam, TimeSpan.FromSeconds(2), external.TimeProvider, externalItf.ImageReadyPollInterval, ct);
        frame.Release();

        var centre = guideCam.LastCatalogRenderCentre;
        centre.HasValue.ShouldBeTrue("the catalog branch must have rendered (DB + coupled mount + focal length present)");
        output.WriteLine($"render centre: RA={centre!.Value.RaJ2000:F5}h Dec={centre.Value.DecJ2000:F4}° (native 6.00000h/45.0000°, expected J2000 {expectedRa:F5}h/{expectedDec:F4}°)");
        centre.Value.RaJ2000.ShouldBe(expectedRa, 5e-4);
        centre.Value.DecJ2000.ShouldBe(expectedDec, 5e-3);
        // The conversion must be material: ~25 years of precession, not a native pass-through.
        Math.Abs(centre.Value.RaJ2000 - 6.0).ShouldBeGreaterThan(0.01,
            "rendering the J2000 sky at the raw JNOW pointing is the bug this guards against");
    }

    /// <summary>
    /// Round-trip consistency that plate-solve centering depends on: slewing to a J2000 target
    /// (session-style, J2000 → mount-native conversion) and reading the pointing back through
    /// <see cref="IMountDriver.GetRaDecJ2000Async(CancellationToken)"/> must agree to well under
    /// the ~22' precession error that previously wedged the sync/re-slew loop.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task GivenTopocentricSkywatcherWhenSlewingToJ2000TargetThenJ2000ReadbackMatches()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output, now: new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero));
        await using var sp = BuildHubServiceProvider(external);
        var hub = sp.GetRequiredService<IDeviceHub>();

        var mount = await ConnectMisalignedMountAsync(hub, ct);
        await mount.SetTrackingAsync(true, ct);
        await mount.SyncRaDecAsync(6.0, 45.0, ct); // learn alignment away from the pole

        // High-altitude target (close to the LST meridian at this site/time) so the
        // refraction-model asymmetry between slew and readback stays negligible.
        var target = new Target(16.5, 45.0, "RoundTrip", null);
        var slew = await mount.BeginSlewToTargetAsync(target, minAboveHorizonDegrees: 5, ct);
        slew.PostCondition.ShouldBe(SlewPostCondition.Slewing);
        for (var i = 0; i < 600 && await mount.IsSlewingAsync(ct); i++)
        {
            external.TimeProvider.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(1, ct);
        }
        (await mount.IsSlewingAsync(ct)).ShouldBeFalse("slew must complete within the pumped window");

        var readback = await mount.GetRaDecJ2000Async(ct);
        readback.ShouldNotBeNull();
        var (raJ2000, decJ2000) = readback.Value;

        var cosDec = Math.Cos(target.Dec * Math.PI / 180.0);
        var raErrArcmin = Math.Abs(raJ2000 - target.RA) * 15.0 * 60.0 * cosDec;
        var decErrArcmin = Math.Abs(decJ2000 - target.Dec) * 60.0;
        output.WriteLine($"J2000 readback: RA={raJ2000:F5}h Dec={decJ2000:F4}° err=({raErrArcmin:F2}', {decErrArcmin:F2}')");
        raErrArcmin.ShouldBeLessThan(3.0, "J2000 slew → J2000 readback must agree (the old native-as-J2000 path was ~22' off)");
        decErrArcmin.ShouldBeLessThan(3.0);

        // And the native reading genuinely differs (the mount really is topocentric).
        var nativeRa = await mount.GetRightAscensionAsync(ct);
        (Math.Abs(nativeRa - raJ2000) * 15.0 * 60.0 * cosDec).ShouldBeGreaterThan(5.0,
            "native (JNOW) and J2000 must differ by ~25 years of precession (~8' at this pointing), if not, this test lost its teeth");
    }

    /// <summary>
    /// Counts how many of <paramref name="from"/>'s stars have a counterpart in <paramref name="to"/>
    /// at the position <paramref name="map"/> predicts, within <paramref name="tolPx"/>. Used to test a
    /// candidate field transform against the two frames that bracket a meridian flip.
    /// </summary>
    private static int MatchCount(
        IReadOnlyList<ImagedStar> from,
        IReadOnlyList<ImagedStar> to,
        Func<ImagedStar, (double X, double Y)> map,
        double tolPx)
    {
        var matched = 0;
        foreach (var star in from)
        {
            var (mx, my) = map(star);
            foreach (var candidate in to)
            {
                var dx = candidate.XCentroid - mx;
                var dy = candidate.YCentroid - my;
                if (dx * dx + dy * dy <= tolPx * tolPx)
                {
                    matched++;
                    break;
                }
            }
        }
        return matched;
    }

    /// <summary>
    /// P0 of the meridian-flip verification plan (docs/plans/meridian-flip-verification.md): the
    /// rendered field must ROLL 180 degrees when the OTA changes sides of the pier. A German flip is
    /// a PURE 180 degree field rotation (parity is fixed by the optical train and a flip does not
    /// change it), and the image is the only witness to a flip that does not go through the mount's
    /// own reads -- so a fake that renders the same field on both pier sides can neither prove a flip
    /// happened nor catch one that did not, and both defects the plan is about were untestable while
    /// that was true.
    /// <para>
    /// Driven against <c>FakeSkywatcherMountDriver</c>, whose pointing state is MEASURED (read off
    /// the Dec encoder half), so the flip here is real on both the report and the tube. Asserts the
    /// detected star pattern maps under (x, y) -&gt; (W - x, H - y) -- the renderer rotates the
    /// tangent-plane coordinates about the sensor centre -- and, so the measurement is known to have
    /// SEEN the change, that the identity map does NOT explain the same pair of frames.
    /// </para>
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task GivenSkywatcherWhenTheTubeChangesPierSideThenTheRenderedFieldRolls180Degrees()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output, now: new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero));
        external.CelestialObjectDB = await SharedCatalogDB.InitAsync(ct);

        await using var sp = BuildHubServiceProvider(external);
        var hub = sp.GetRequiredService<IDeviceHub>();

        // A well-aligned mount: the roll is the subject here, and polar-misalignment drift between
        // the two frames would blur the very displacement being measured.
        var mount = await ConnectMisalignedMountAsync(hub, ct, azArcmin: 0.0, altArcmin: 0.0);
        await mount.SetTrackingAsync(true, ct);
        await mount.SyncRaDecAsync(6.0, 45.0, ct);

        var guideCam = (FakeCameraDriver)await hub.ConnectAsync(
            new FakeDevice(new Uri("camera://FakeDevice/FakeGuideCam1#Fake Guide Cam")), ct);
        guideCam.FocalLength = 130;
        guideCam.BinX = 1;
        guideCam.NumX = 800;
        guideCam.NumY = 600;
        // Zero the per-camera realism offsets: the projection centre and the baseline roll must be
        // identical across the two frames so the only thing left between them is the flip's 180.
        guideCam.GuideOffsetArcmin = 0;
        guideCam.CameraRollDeg = 0;
        guideCam.PePeakTopeakArcsec = 0;

        IExternal externalItf = external;

        var before = await BuiltInGuiderDriver.CaptureGuideFrameAsync(
            guideCam, TimeSpan.FromSeconds(2), external.TimeProvider, externalItf.ImageReadyPollInterval, ct);
        var starsBefore = (await before.FindStarsAsync(0, snrMin: 10, cancellationToken: ct)).ToList();
        var centreBefore = guideCam.LastCatalogRenderCentre;
        var rollBefore = guideCam.LastRenderRotationDeg;
        before.Release();
        starsBefore.Count.ShouldBeGreaterThan(5, "the pre-flip frame must carry a field to compare against");

        // Flip the tube: the same pointing reached through the other axis solution, which is exactly
        // what a goto does when the destination's pier side differs from the current one.
        var sideBefore = await mount.GetSideOfPierAsync(ct);
        sideBefore.ShouldNotBe(PointingState.Unknown, "a GEM must report a pier side to flip from");
        var flipTo = sideBefore is PointingState.Normal ? PointingState.ThroughThePole : PointingState.Normal;
        await mount.SetSideOfPierAsync(flipTo, ct);
        for (var i = 0; i < 1200 && await mount.IsSlewingAsync(ct); i++)
        {
            external.TimeProvider.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(1, ct);
        }
        (await mount.IsSlewingAsync(ct)).ShouldBeFalse("the flip slew must complete within the pumped window");
        (await mount.GetSideOfPierAsync(ct)).ShouldBe(flipTo, "the mount must actually be on the other side now");

        var after = await BuiltInGuiderDriver.CaptureGuideFrameAsync(
            guideCam, TimeSpan.FromSeconds(2), external.TimeProvider, externalItf.ImageReadyPollInterval, ct);
        var starsAfter = (await after.FindStarsAsync(0, snrMin: 10, cancellationToken: ct)).ToList();
        var centreAfter = guideCam.LastCatalogRenderCentre;
        var rollAfter = guideCam.LastRenderRotationDeg;
        after.Release();
        starsAfter.Count.ShouldBeGreaterThan(5, "the post-flip frame must still carry a field");

        output.WriteLine(
            $"pier {sideBefore} -> {flipTo}; roll {rollBefore:F1} -> {rollAfter:F1} deg; " +
            $"stars {starsBefore.Count} -> {starsAfter.Count}; " +
            $"centre {centreBefore?.RaJ2000:F5}h/{centreBefore?.DecJ2000:F4} -> {centreAfter?.RaJ2000:F5}h/{centreAfter?.DecJ2000:F4}");

        // The two frames must be of the SAME sky, or a rotation is not the transform between them.
        centreBefore.HasValue.ShouldBeTrue();
        centreAfter.HasValue.ShouldBeTrue();
        Math.Abs(centreAfter!.Value.DecJ2000 - centreBefore!.Value.DecJ2000).ShouldBeLessThan(0.05,
            "the flip returns the tube to the same pointing; only the roll may change");

        const double tolPx = 6.0;
        var width = guideCam.NumX;
        var height = guideCam.NumY;
        var rotated = MatchCount(starsBefore, starsAfter, s => (width - s.XCentroid, height - s.YCentroid), tolPx);
        var identity = MatchCount(starsBefore, starsAfter, s => ((double)s.XCentroid, (double)s.YCentroid), tolPx);
        output.WriteLine($"of {starsBefore.Count} pre-flip stars: {rotated} match under a 180 deg roll, {identity} under the identity");

        rotated.ShouldBeGreaterThan(starsBefore.Count / 2,
            "a meridian flip rotates the field 180 degrees on the sensor; most stars must land at (W - x, H - y)");
        // Proof the measurement saw the change: a field that had NOT rolled would match the identity
        // just as well, and this assertion is what fails if the fake goes back to rendering both pier
        // sides the same way.
        identity.ShouldBeLessThan(rotated,
            "the identity must NOT explain the pair, or the frames are indistinguishable and the test proves nothing");
        Math.Abs(rollAfter - rollBefore).ShouldBe(180.0, tolerance: 1e-9,
            "the mount's contribution to the field rotation is a half turn, whichever way the tube went");
    }


    /// <summary>
    /// The other half of P0, and the failure the whole plan is about: a mount whose pointing state is
    /// COMPUTED reports a flip it never performed. <c>FakeMountDriver</c> derives
    /// <c>GetSideOfPierAsync</c> from the hour angle, so the moment the POINTING crosses the meridian
    /// it starts answering "counterweight-down, west" -- while the tube sits where its last goto left
    /// it, because tracking does not move it across the pier. The rendered field must follow the TUBE:
    /// it stays exactly where it was, which is what makes a missed flip observable at all. Were the
    /// camera keyed to the mount's report instead, it would roll here and corroborate the lie.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task GivenComputedPierSideWhenTrackingPastTheMeridianThenTheFieldDoesNotRoll()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output, now: new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero));
        external.CelestialObjectDB = await SharedCatalogDB.InitAsync(ct);

        await using var sp = BuildHubServiceProvider(external);
        var hub = sp.GetRequiredService<IDeviceHub>();

        // The plain fake mount: a GEM that computes its pointing state, the family the LX200 base
        // driver and SGP belong to.
        var mountDevice = new FakeDevice(DeviceType.Mount, 1, new NameValueCollection
        {
            { "latitude", "48.2" },
            { "longitude", "16.3" }
        });
        var mount = (IMountDriver)await hub.ConnectAsync(mountDevice, ct);
        await mount.SetSiteLatitudeAsync(48.2, ct);
        await mount.SetSiteLongitudeAsync(16.3, ct);
        mount.PointingStateSource.ShouldBe(PointingStateSource.Computed,
            "this test is about the family of mounts that GUESS their pointing state");

        // Place the mount an hour EAST of the meridian by sync -- a slew only begins, and these frames
        // are captured with no clock pump to finish one.
        var lst = await mount.GetSiderealTimeAsync(ct);
        var targetRa = (lst + 1.0) % 24.0;   // HA = -1h
        const double targetDec = 45.0;
        await mount.SetTrackingAsync(true, ct);
        await mount.SyncRaDecAsync(targetRa, targetDec, ct);
        (await mount.GetSideOfPierAsync(ct)).ShouldBe(PointingState.ThroughThePole,
            "east of the meridian a GEM looks through the pole");

        // The guide camera renders at the mount's live pointing, which tracking holds fixed for the
        // whole test, so the only thing that can move the stars is the instrument turning over. Its
        // own roll and its scope's offset are zeroed so the frame is the bare field.
        var camera = (FakeCameraDriver)await hub.ConnectAsync(
            new FakeDevice(new Uri("camera://FakeDevice/FakeGuideCam1#Fake Guide Cam")), ct);
        camera.FocalLength = 130;
        camera.BinX = 1;
        camera.NumX = 800;
        camera.NumY = 600;
        camera.GuideOffsetArcmin = 0;
        camera.CameraRollDeg = 0;

        IExternal externalItf = external;
        var before = await BuiltInGuiderDriver.CaptureGuideFrameAsync(
            camera, TimeSpan.FromSeconds(2), external.TimeProvider, externalItf.ImageReadyPollInterval, ct);
        var starsBefore = (await before.FindStarsAsync(0, snrMin: 10, cancellationToken: ct)).ToList();
        var rollBefore = camera.LastRenderRotationDeg;
        before.Release();
        starsBefore.Count.ShouldBeGreaterThan(5, "the pre-meridian frame must carry a field to compare against");

        // Track for two hours. Nothing is commanded: no goto, no flip, no hand-box press.
        external.TimeProvider.Advance(TimeSpan.FromHours(2));

        var hourAngle = await mount.GetHourAngleAsync(ct);
        hourAngle.ShouldBeGreaterThan(0.0, "the pointing must have crossed the meridian for the mount to mis-report");
        (await mount.GetSideOfPierAsync(ct)).ShouldBe(PointingState.Normal,
            "and here is the lie: the mount now reports the flipped state, having flipped nothing");

        var after = await BuiltInGuiderDriver.CaptureGuideFrameAsync(
            camera, TimeSpan.FromSeconds(2), external.TimeProvider, externalItf.ImageReadyPollInterval, ct);
        var starsAfter = (await after.FindStarsAsync(0, snrMin: 10, cancellationToken: ct)).ToList();
        var rollAfter = camera.LastRenderRotationDeg;
        after.Release();
        starsAfter.Count.ShouldBeGreaterThan(5, "the post-meridian frame must still carry a field");

        output.WriteLine(
            $"HA {hourAngle:F2}h; reported side ThroughThePole -> Normal; roll {rollBefore:F1} -> {rollAfter:F1} deg; " +
            $"stars {starsBefore.Count} -> {starsAfter.Count}");

        const double tolPx = 6.0;
        var width = camera.NumX;
        var height = camera.NumY;
        var identity = MatchCount(starsBefore, starsAfter, s => ((double)s.XCentroid, (double)s.YCentroid), tolPx);
        var rotated = MatchCount(starsBefore, starsAfter, s => (width - s.XCentroid, height - s.YCentroid), tolPx);
        output.WriteLine($"of {starsBefore.Count} pre-meridian stars: {identity} match under the identity, {rotated} under a 180 deg roll");

        identity.ShouldBeGreaterThan(starsBefore.Count / 2,
            "nothing moved the tube, so the field must be where it was");
        rotated.ShouldBeLessThan(identity,
            "a 180 degree roll must NOT explain the pair -- that would be the camera corroborating a flip that never happened");
        rollAfter.ShouldBe(rollBefore, tolerance: 1e-9);
    }

}

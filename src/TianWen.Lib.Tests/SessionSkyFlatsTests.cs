using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Orchestration tests for twilight sky-flats (<c>Session.TakeSkyFlatsAsync</c>). The per-frame
/// convergence + wait/stop logic is pinned separately by <see cref="SkyFlatExposureSolverTests"/>; here
/// the acceptance band is opened wide (tolerance 1.0) and the coarse solar-altitude gate is disabled
/// (band [-90, +90]) so every frame captures regardless of the fake clock's sun, and we assert the
/// orchestration: covers open, slew near zenith, tracking off, and N <c>Flat</c> frames per installed
/// filter written into <c>Flat</c> frame-type folders.
/// </summary>
/// <remarks>
/// Shares <c>[Collection("Flats")]</c> with <see cref="SessionFlatsTests"/> so the flat-writing tests run
/// sequentially: they all write into one shared fake output subtree (keyed by the test helper name) and
/// clear it on entry, so running them concurrently would clobber each other's file counts.
/// </remarks>
[Collection("Flats")]
public class SessionSkyFlatsTests(ITestOutputHelper output)
{
    private static SessionConfiguration SkyFlatConfig => SessionTestHelper.DefaultConfiguration with
    {
        FlatSource = FlatIlluminationSource.TwilightSky,
        FlatAduTolerance = 1.0,                   // any metering frame is "in tolerance" -> Capture
        FlatsPerFilter = 2,
        FlatInitialExposure = TimeSpan.FromSeconds(0.1),
        FlatMinExposure = TimeSpan.FromSeconds(0.05),
        FlatMaxExposure = TimeSpan.FromSeconds(0.3),
        FlatSkyMaxDuration = TimeSpan.FromMinutes(10),
        FlatSkySettleInterval = TimeSpan.FromSeconds(1),
        FlatSkySunAltitudeBrightDeg = 90,         // never "past" the window at either edge, so the run
        FlatSkySunAltitudeDarkDeg = -90,          // proceeds regardless of the fake clock's sun altitude
    };

    [Theory(Timeout = 60_000)]
    [InlineData(TwilightPeriod.Dawn)]
    [InlineData(TwilightPeriod.Dusk)]
    public async Task TakeSkyFlatsAsync_WritesFlatFramesPerInstalledFilter_TrackingOff(TwilightPeriod period)
    {
        var ct = TestContext.Current.CancellationToken;

        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, configuration: SkyFlatConfig, withFilterWheel: true, cancellationToken: ct);

        // Persist every flat (FakeExternal only writes the first frame by default).
        ctx.External.MaxFitsWrites = 100;

        // The fake output folder is keyed by the (shared) helper's caller name, so the Flats subtree
        // can carry over from a prior run / sibling test. Clear it so the count is this run's only.
        var flatsRoot = Path.Combine(ctx.External.ImageOutputFolder.FullName, "Flats");
        if (Directory.Exists(flatsRoot)) Directory.Delete(flatsRoot, recursive: true);

        await ctx.Session.TakeSkyFlatsAsync(period, ct);

        var fw = ctx.FilterWheel.ShouldNotBeNull();
        var filterCount = fw.Filters.Count;
        filterCount.ShouldBeGreaterThan(1); // fake LRGB wheel = 4

        Directory.Exists(flatsRoot).ShouldBeTrue();
        var files = Directory.GetFiles(flatsRoot, "*.fits", SearchOption.AllDirectories);

        // N frames per filter, one folder per filter.
        files.Length.ShouldBe(filterCount * SkyFlatConfig.FlatsPerFilter);

        // Frame-type leaf folder must be "Flat" -> proves ImageMeta.FrameType == Flat propagated.
        files.ShouldAllBe(f => Directory.GetParent(f)!.Name == "Flat");

        // One distinct filter folder per installed filter.
        files.Select(f => Directory.GetParent(f)!.Parent!.Name).Distinct().Count().ShouldBe(filterCount);

        // Sky-flat signature: tracking is turned off so the field drifts and stars average out.
        if (ctx.Mount.CanSetTracking)
        {
            (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse();
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task TakeSkyFlatsAsync_DuskWithTheWindowOpen_UnparksAParkedMountAtItsSlew()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, configuration: SkyFlatConfig with { TakeSkyFlatsAtDusk = true }, withFilterWheel: true, cancellationToken: ct);
        await ctx.Mount.ParkAsync(ct);
        (await ctx.Mount.AtParkAsync(ct)).ShouldBeTrue();

        // Nothing before the block unparks (Session.RunAsync no longer does it ahead of cooling and the Flats phase);
        // the block itself does, as the first step of its zenith slew.
        (await ctx.Session.TakeSkyFlatsAsync(TwilightPeriod.Dusk, ct)).ShouldBeTrue();

        (await ctx.Mount.AtParkAsync(ct)).ShouldBeFalse("the dusk block unparks at its slew, as the run's first move of the mount");
    }

    /// <summary>A mount limit that ended the run does not cost it its flats: the goto near the zenith leads away from the limit, and the tracking is off there.</summary>
    [Fact(Timeout = 60_000)]
    public async Task TakeSkyFlatsAsync_DawnAfterAMountLimit_StillSlewsNearTheZenith()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, configuration: SkyFlatConfig with { FlatsPerFilter = 1 },
            mountLimits: new MountLimitConfiguration(Enabled: true, MeridianWarnMinutes: 5.0, MeridianActionExtraMinutes: 5.0), cancellationToken: ct);
        // An hour past the meridian, on the side it came from.
        await ctx.Mount.SyncRaDecAsync(CoordinateUtils.ConditionRA(await ctx.Mount.GetSiderealTimeAsync(ct) - 1.0), 20.0, ct);
        await ctx.Mount.SetSideOfPierAsync(PointingState.ThroughThePole, ct);
        await ctx.Mount.SetTrackingAsync(true, ct);
        await ctx.Session.PollDeviceStatesAsync(ct);
        ctx.Session.MountLimitVerdict.Kind.ShouldBe(MountLimitKind.Meridian, "premise: the limit has acted");

        (await ctx.Session.TakeSkyFlatsAsync(TwilightPeriod.Dawn, ct)).ShouldBeTrue();

        (await ctx.Mount.GetDeclinationAsync(ct)).ShouldBe(await ctx.Mount.GetSiteLatitudeAsync(ct), 0.1);
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse();
    }

    [Fact(Timeout = 60_000)]
    public async Task TakeSkyFlatsAsync_DuskWhenTheRunMayNotUnpark_ReturnsFalseNamingWhyAndLeavesTheMountParked()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, configuration: SkyFlatConfig with { TakeSkyFlatsAtDusk = true, UnparkMount = false }, withFilterWheel: true, cancellationToken: ct);
        await ctx.Mount.ParkAsync(ct);

        (await ctx.Session.TakeSkyFlatsAsync(TwilightPeriod.Dusk, ct)).ShouldBeFalse("a refused unpark fails the block, which Session.RunAsync turns into SessionPhase.Failed");

        ctx.Session.FailureReason.ShouldNotBeNull().ShouldContain("Unpark Mount is off");
        (await ctx.Mount.AtParkAsync(ct)).ShouldBeTrue();
    }

    /// <summary>Flats asked for by hand that this refusal ended said that a device had failed to connect, and sent the person to the log for it.</summary>
    [Fact(Timeout = 60_000)]
    public async Task RunFlatsOnlyAsync_WhenTheRunMayNotUnpark_EndsFailedAndSaysWhy()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, configuration: SkyFlatConfig with { UnparkMount = false, WarmCamerasOnSessionEnd = false }, withFilterWheel: true, cancellationToken: ct);
        await ctx.Mount.ParkAsync(ct);

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, ct);

        ctx.Session.Phase.ShouldBe(SessionPhase.Failed);
        ctx.Session.FailureReason.ShouldNotBeNull().ShouldContain("Unpark Mount is off");
    }

    /// <summary>
    /// Flats started by hand that took none said "Flats complete": the twilight was over, or not there yet, or the camera gave nothing. The person found out at the next stack.
    /// </summary>
    /// <param name="period">The twilight that was asked for.</param>
    /// <param name="sunEdgeDeg">Where the Sun ends it. The fake night's Sun stands about 17 degrees below the horizon.</param>
    /// <param name="why">What the person is told.</param>
    [Theory(Timeout = 60_000)]
    [InlineData(TwilightPeriod.Dusk, -14.0, "No flats were taken. It is too late for evening sky flats. They are taken until the Sun is 14\u00b0 below the horizon, and it is ")]
    [InlineData(TwilightPeriod.Dawn, -40.0, "No flats were taken. It is too late for morning sky flats. They are taken until the Sun is 40\u00b0 below the horizon, and it is ")]
    [InlineData(TwilightPeriod.Dusk, -90.0, "No flats were taken. The sky was too dark already for Luminance, Red, Green, Blue. Start them earlier.")]
    [InlineData(TwilightPeriod.Dawn, 90.0, "No flats were taken. The sky was still too dark after 10 minutes for Luminance, Red, Green, Blue. Start them later.")]
    public async Task RunFlatsOnlyAsync_WhenTheTwilightGaveNone_EndsFailedAndSaysWhy(TwilightPeriod period, double sunEdgeDeg, string why)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, configuration: SkyFlatConfig with
            {
                // Nothing the fake sky gives in 0.3 s comes near half the sensor's range.
                FlatAduTolerance = 0.01,
                FlatSkySunAltitudeBrightDeg = sunEdgeDeg,
                FlatSkySunAltitudeDarkDeg = sunEdgeDeg,
                WarmCamerasOnSessionEnd = false,
                SetpointCCDTemperature = new SetpointTemp(20, SetpointTempKind.Normal),
            }, withFilterWheel: true, cancellationToken: ct);

        await ctx.Session.RunFlatsOnlyAsync(period, ct);

        ctx.Session.FailureReason.ShouldNotBeNull().ShouldStartWith(why);
        ctx.Session.Phase.ShouldBe(SessionPhase.Failed);
    }

    [Fact(Timeout = 60_000)]
    public async Task RunFlatsOnlyAsync_WithAMountThatCannotSlew_EndsFailedAndSaysWhy()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, configuration: SkyFlatConfig with { WarmCamerasOnSessionEnd = false, SetpointCCDTemperature = new SetpointTemp(20, SetpointTempKind.Normal) },
            mountPort: "SGP", cancellationToken: ct);

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, ct);

        ctx.Session.FailureReason.ShouldBe("No flats were taken. The mount cannot slew to the zenith by itself for sky flats. Take them with a flat panel.");
        ctx.Session.Phase.ShouldBe(SessionPhase.Failed);
    }

    /// <summary>Some filters got theirs, and the others are named: neither "complete" alone nor a failure.</summary>
    [Fact(Timeout = 60_000)]
    public async Task RunFlatsOnlyAsync_WhenSomeFiltersGotNone_IsCompleteAndNamesThem()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, configuration: SkyFlatConfig with { WarmCamerasOnSessionEnd = false, SetpointCCDTemperature = new SetpointTemp(20, SetpointTempKind.Normal) },
            withFilterWheel: true, cancellationToken: ct);
        ctx.External.MaxFitsWrites = 100;
        var camera = ctx.Camera;
        // The camera's picture is lost from the third filter on.
        var exposures = 0;
        camera.ExposureStarted = _ => camera.WithholdsPicture = ++exposures > 2 * SkyFlatConfig.FlatsPerFilter;

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, ct);

        ctx.Session.FailureReason.ShouldBe("4 flats were taken. The camera gave no image for Green, Blue.");
        ctx.Session.Phase.ShouldBe(SessionPhase.Complete);
    }

    [Fact(Timeout = 60_000)]
    public async Task RunFlatsOnlyAsync_WhenEveryFilterGotItsFlats_IsCompleteAndSaysNothingElse()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, configuration: SkyFlatConfig with { WarmCamerasOnSessionEnd = false, SetpointCCDTemperature = new SetpointTemp(20, SetpointTempKind.Normal) },
            withFilterWheel: true, cancellationToken: ct);
        ctx.External.MaxFitsWrites = 100;

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, ct);

        ctx.Session.FailureReason.ShouldBeNull();
        ctx.Session.Phase.ShouldBe(SessionPhase.Complete);
    }

    [Fact(Timeout = 30_000)]
    public async Task TakeSkyFlatsAsync_WindowAlreadyPast_SkipsWithoutWritingFlats()
    {
        var ct = TestContext.Current.CancellationToken;

        // Dawn window counts as "past" whenever the sun is above the bright edge; setting the bright edge
        // to -90 makes any sun altitude "past" -> the run is skipped without slewing or writing frames.
        var config = SkyFlatConfig with { FlatSkySunAltitudeBrightDeg = -90 };

        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, configuration: config, withFilterWheel: true, cancellationToken: ct);
        ctx.External.MaxFitsWrites = 100;

        var flatsRoot = Path.Combine(ctx.External.ImageOutputFolder.FullName, "Flats");
        if (Directory.Exists(flatsRoot)) Directory.Delete(flatsRoot, recursive: true);

        await ctx.Session.TakeSkyFlatsAsync(TwilightPeriod.Dawn, ct);

        if (Directory.Exists(flatsRoot))
        {
            Directory.GetFiles(flatsRoot, "*.fits", SearchOption.AllDirectories).Length.ShouldBe(0);
        }
    }
}

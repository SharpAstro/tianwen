using Shouldly;
using System;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>What ends the hold a run begins with when even its zenith showed next to no stars (<see cref="Session.WaitForCloudGateAsync"/>).</summary>
[Collection("Session")]
public class SessionCloudGateTests(ITestOutputHelper output)
{
    private const int TrueBestFocusPosition = 1000;

    /// <summary>A zenith that showed 3 stars of 100.</summary>
    private static readonly NightSkyGauge Clouded = new(3, 100, 12, 8, 0.03, Valid: true);

    /// <summary>
    /// The telescopes that could be gauged are asked again. Only the first one was, and a field too small for a gauge never says that the sky has cleared, so
    /// such a rig waited the whole time out under a clear sky.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ATelescopeThatCanBeGaugedEndsTheHoldForOneThatCannot()
    {
        var ct = TestContext.Current.CancellationToken;
        var pleiades = new Target(3.79, 24.1, "M45", null);
        // A clear sky over the fake shows about a tenth of the stars the catalogue has for this field, so the floor lies under that and over the clouded gauge.
        await using var ctx = await SessionTestHelper.CreateDualOTASessionAsync(output,
            SessionTestHelper.DefaultConfiguration with
            {
                ScoutExposure = TimeSpan.FromSeconds(5), CloudGateEfficiencyFloor = 0.06f, ConditionRecoveryTimeout = TimeSpan.FromMinutes(90),
            },
            now: new DateTimeOffset(2025, 12, 15, 22, 0, 0, TimeSpan.Zero), cancellationToken: ct);
        ctx.External.CelestialObjectDB = await SharedCatalogDB.InitAsync(ct);
        foreach (var (camera, focuser, pixels) in new[] { (ctx.OSCCamera, ctx.OSCFocuser, 48), (ctx.MonoCamera, ctx.MonoFocuser, 1536) })
        {
            await FocusAsync(ctx.TimeProvider, camera, focuser, ct);
            (camera.NumX, camera.NumY, camera.Target) = (pixels, pixels, pleiades);
        }
        await PointAtAsync(ctx.TimeProvider, ctx.Mount, pleiades, ct);
        ctx.Session.SetZenithGaugeForTest(0, NightSkyGauge.None);
        ctx.Session.SetZenithGaugeForTest(1, Clouded);

        var held = await HoldAsync(ctx.TimeProvider, () => ctx.Track(Task.Run(async () => await ctx.Session.WaitForCloudGateAsync(ctx.Token), ctx.Token)), ct);

        var gauge = ctx.Session.GetZenithGaugeForTest(1);
        output.WriteLine($"held {held}; the second telescope then showed {gauge.DetectedAtZenith} of {gauge.CatalogPredictedAtZenith} stars");
        gauge.Efficiency.ShouldBeGreaterThan(ctx.Session.Configuration.CloudGateEfficiencyFloor);
        held.ShouldBeInRange(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(30), "the sky was clear at the first look, a minute on: not the hour and a half it would have waited");
        ctx.OSCCamera.LastExposureStartTime.ShouldBeNull("the telescope that cannot say is not asked");
    }

    /// <summary>
    /// The mount tracks on during the hold, and nothing else watches its limits while a run is on: M13 has just crossed the meridian here and comes down to the
    /// limit twenty minutes on, well before the hold would end.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AMountLimitReachedDuringTheHoldStopsTheMountAndEndsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(output,
            // The limit is one of altitude, which takes the site a run's initialisation settles and this harness skips.
            SessionTestHelper.DefaultConfiguration with
            {
                ScoutExposure = TimeSpan.FromSeconds(5), ConditionRecoveryTimeout = TimeSpan.FromMinutes(90), SiteLatitude = 48.2, SiteLongitude = 16.3,
            },
            mountLimits: new MountLimitConfiguration(Enabled: true, MeridianWarnMinutes: 600, HorizonActionDeg: 77.6, HorizonWarnExtraDeg: 0), cancellationToken: ct);
        await FocusAsync(ctx.TimeProvider, ctx.Camera, ctx.Focuser, ct);
        IMountDriver mount = ctx.Mount;
        await PointAtAsync(ctx.TimeProvider, mount, new Target(16.695, 36.46, "M13", null), ct);
        ctx.Camera.CloudCoverage = 1.0;
        ctx.Session.SetZenithGaugeForTest(0, Clouded);

        var held = await HoldAsync(ctx.TimeProvider, () => ctx.Track(Task.Run(async () => await ctx.Session.WaitForCloudGateAsync(ctx.Token), ctx.Token)), ct);

        output.WriteLine($"held {held}: {ctx.Session.MountLimitVerdict.Describe()}");
        ctx.Session.MountLimitVerdict.Kind.ShouldBe(MountLimitKind.Horizon);
        (await mount.IsTrackingAsync(ct)).ShouldBeFalse("the limit stops the mount");
        held.ShouldBeInRange(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(60), "where the limit is, not after the hour and a half it would have waited");
    }

    private static async Task FocusAsync(FakeTimeProviderWrapper clock, FakeCameraDriver camera, FakeFocuserDriver focuser, CancellationToken ct)
    {
        (camera.TrueBestFocus, camera.FocusPosition) = (TrueBestFocusPosition, TrueBestFocusPosition);
        await focuser.BeginMoveAsync(TrueBestFocusPosition, ct);
        while (await focuser.GetIsMovingAsync(ct))
        {
            await clock.SleepAsync(TimeSpan.FromMilliseconds(100), ct);
        }
    }

    private static async Task PointAtAsync(FakeTimeProviderWrapper clock, IMountDriver mount, Target target, CancellationToken ct)
    {
        await mount.BeginSlewRaDecAsync(target.RA, target.Dec, ct);
        while (await mount.IsSlewingAsync(ct))
        {
            await clock.SleepAsync(TimeSpan.FromMilliseconds(100), ct);
        }
        await mount.EnsureTrackingAsync(cancellationToken: ct);
    }

    /// <summary>
    /// How long the hold lasted. The clock is the pump's before the hold <paramref name="begin"/>s: one begun first slept through part of its minute on a clock
    /// that still moved by itself, and the time read after that came out short.
    /// </summary>
    private static async Task<TimeSpan> HoldAsync(FakeTimeProviderWrapper clock, Func<Task> begin, CancellationToken ct)
    {
        clock.ExternalTimePump = true;
        var began = clock.GetUtcNow();
        var hold = begin();
        await clock.PumpUntilCompletedAsync(hold, TimeSpan.FromHours(4), cancellationToken: ct);
        await hold;
        return clock.GetUtcNow() - began;
    }
}

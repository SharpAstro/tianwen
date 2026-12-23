using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// A run keeps each camera at one gain, one offset and one setpoint (<c>docs/architecture/session-invariants.md</c>, "One gain and one offset
/// through the night"): what the Session tab, the profile or a target asks for, else what the camera stood at when the run began. The gain and
/// the offset the tab showed went to no camera at all, and the first telescope's setpoint went to every one.
/// </summary>
[Collection("Session")]
public class SessionCameraSettingsTests(ITestOutputHelper output)
{
    private const int TrueBestFocusPosition = 1000;
    private static readonly DateTimeOffset WinterNight = new DateTimeOffset(2025, 12, 15, 22, 0, 0, TimeSpan.Zero);
    private static readonly Target M42 = new Target(5.588, -5.391, "M42", null);
    private static readonly Target M45 = new Target(3.791, 24.105, "M45", null);

    /// <summary>At 23.8 degrees as the winter night begins, and at 24.3 five minutes on.</summary>
    private static readonly Target Seagull = new Target(7.063, -10.45, "Seagull", null);

    /// <summary>Under the horizon all night.</summary>
    private static readonly Target Lagoon = new Target(18.06, -24.38, "Lagoon", null);

    private static ScheduledObservation Observe(Target target, int minutes, int? gain = null, int? offset = null)
        => new ScheduledObservation(target, WinterNight, TimeSpan.FromMinutes(minutes), AcrossMeridian: false,
            FilterPlan: FilterPlanBuilder.BuildSingleFilterPlan(TimeSpan.FromSeconds(30)), Gain: gain, Offset: offset);

    private static SessionConfiguration Config(params ImmutableArray<TelescopeCameraSettings> cameras)
        => SessionTestHelper.DefaultConfiguration with { MinHeightAboveHorizon = 10, CameraSettings = cameras };

    /// <summary>An exposure of the main camera: the target it was told of, and whether the mount was still on its way as it began.</summary>
    private readonly record struct Shot(string? Target, ExposureData Exposure, Task<bool> OnItsWay)
    {
        public (int Gain, int Offset) Settings => (Exposure.Gain, Exposure.Offset);
    }

    /// <summary>Notes every exposure the main camera starts, and calls <paramref name="then"/> with each.</summary>
    private static ConcurrentQueue<Shot> Watch(SessionTestContext ctx, Action<Shot>? then = null)
    {
        var shots = new ConcurrentQueue<Shot>();
        ctx.Camera.ExposureStarted = exposure =>
        {
            var shot = new Shot(ctx.Camera.Target?.Name, exposure, ctx.Mount.IsSlewingAsync(CancellationToken.None).AsTask());
            shots.Enqueue(shot);
            then?.Invoke(shot);
        };
        return shots;
    }

    private async Task<SessionTestContext> CreateAsync(SessionConfiguration config, ScheduledObservation[] observations, CancellationToken ct,
        NameValueCollection? cameraQuery = null, ScheduledObservation? spare = null, bool withCoverCalibrator = false)
    {
        var ctx = await SessionTestHelper.CreateSessionAsync(output, config, observations, WinterNight, focalLength: 480, withCoverCalibrator: withCoverCalibrator,
            cameraQuery: cameraQuery, spares: spare is null ? null : ImmutableDictionary<int, ImmutableArray<ScheduledObservation>>.Empty.Add(0, [spare]),
            cancellationToken: ct);
        ctx.Camera.TrueBestFocus = TrueBestFocusPosition;
        ctx.Camera.FocusPosition = TrueBestFocusPosition;
        await ctx.Focuser.BeginMoveAsync(TrueBestFocusPosition, ct);
        while (await ctx.Focuser.GetIsMovingAsync(ct))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), ct);
        }
        return ctx;
    }

    private static async Task<T> PumpedAsync<T>(SessionTestContext ctx, Func<CancellationToken, ValueTask<T>> run, CancellationToken ct)
    {
        ctx.TimeProvider.ExternalTimePump = true;
        try
        {
            var work = ctx.Track(Task.Run(async () => await run(ctx.Token), ctx.Token));
            await ctx.TimeProvider.PumpUntilCompletedAsync(work, TimeSpan.FromHours(4), progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);
            return await work;
        }
        finally
        {
            ctx.TimeProvider.ExternalTimePump = false;
        }
    }

    private static async Task InitialiseAsync(SessionTestContext ctx, CancellationToken ct)
        => (await PumpedAsync(ctx, ctx.Session.InitialisationAsync, ct)).ShouldBeTrue(ctx.Session.FailureReason);

    /// <summary>Takes the frames of every observation, as a run does once it has focused and calibrated its guider.</summary>
    private static async Task ObserveAsync(SessionTestContext ctx, CancellationToken ct)
    {
        await ctx.Mount.EnsureTrackingAsync(cancellationToken: ct);
        ctx.Session.AdvanceObservationForTest();
        await PumpedAsync(ctx, async token =>
        {
            await ctx.Session.ObservationLoopAsync(token);
            return true;
        }, ct);
    }

    /// <summary>Leaves the camera as a native one stands when it comes back from a dropped connection: at 40 % of its gain's range, and no offset.</summary>
    private static void Forget(FakeCameraDriver camera)
    {
        camera.SetGainAsync(228, CancellationToken.None).IsCompletedSuccessfully.ShouldBeTrue();
        camera.SetOffsetAsync(0, CancellationToken.None).IsCompletedSuccessfully.ShouldBeTrue();
    }

    private static NameValueCollection Address(int gain, int offset) => new NameValueCollection
    {
        { "gain", gain.ToString(CultureInfo.InvariantCulture) },
        { "offset", offset.ToString(CultureInfo.InvariantCulture) },
    };

    /// <summary>
    /// The run's own settings come before the profile's, and the profile's before what the camera stands at, which nobody asked for: nothing is
    /// sent to the camera then, so a gain the reader set by hand, and has darks for, is left alone.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(true, true, 120, 30, new[] { 120 })]
    [InlineData(true, false, 120, 30, new[] { 120 })]
    [InlineData(false, true, 150, 25, new[] { 150 })]
    [InlineData(false, false, 77, 11, new int[0])]
    public async Task TheRunsSettingComesBeforeTheProfilesAndTheProfilesBeforeTheCamerasOwn(bool ofRun, bool ofProfile, int gain, int offset, int[] given)
    {
        var ct = TestContext.Current.CancellationToken;
        var config = ofRun ? Config(new TelescopeCameraSettings(0, Gain: 120, Offset: 30)) : Config();
        await using var ctx = await CreateAsync(config, [Observe(M42, 5)], ct, ofProfile ? Address(150, 25) : null);
        await ctx.Camera.SetGainAsync(77, ct);
        await ctx.Camera.SetOffsetAsync(11, ct);
        var before = ctx.Camera.GainsGiven.Count;

        await InitialiseAsync(ctx, ct);

        ((int)await ctx.Camera.GetGainAsync(ct), await ctx.Camera.GetOffsetAsync(ct)).ShouldBe((gain, offset));
        ctx.Camera.GainsGiven.Skip(before).Select(static g => (int)g).ShouldBe(given);
    }

    /// <summary>
    /// A native camera that drops out and comes back stands at 40 % of its gain's range. The lights after it would need darks of their own, so
    /// the camera is put back before the next one, to what was asked for and to what nobody asked for alike.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true, 120, 30)]
    [InlineData(false, 77, 11)]
    public async Task ACameraThatComesBackWithOtherSettingsIsPutBackBeforeTheNextLight(bool asked, int gain, int offset)
    {
        var ct = TestContext.Current.CancellationToken;
        var config = asked ? Config(new TelescopeCameraSettings(0, Gain: 120, Offset: 30)) : Config();
        await using var ctx = await CreateAsync(config, [Observe(M42, 5)], ct);
        await ctx.Camera.SetGainAsync(77, ct);
        await ctx.Camera.SetOffsetAsync(11, ct);
        await InitialiseAsync(ctx, ct);

        var lights = new ConcurrentQueue<(int Gain, int Offset)>();
        Watch(ctx, shot =>
        {
            if (shot.Exposure.FrameType is FrameType.Light)
            {
                lights.Enqueue(shot.Settings);
                if (lights.Count % 3 == 0)
                {
                    Forget(ctx.Camera);
                }
            }
        });
        await ObserveAsync(ctx, ct);

        output.WriteLine(string.Join(", ", lights));
        lights.Count.ShouldBeGreaterThan(3, "premise: lights were taken after the camera had come back");
        lights.Distinct().ShouldBe([(gain, offset)]);
    }

    /// <summary>
    /// A target may ask for a gain and an offset of its own, and keeps them for every frame taken of it; the next target is taken at the run's
    /// again. What a target asked for was written in the plan and went nowhere.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task ATargetsOwnGainIsForItsOwnFramesAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(Config(new TelescopeCameraSettings(0, Gain: 120, Offset: 30)), [Observe(M42, 3, gain: 56, offset: 5), Observe(M45, 3)], ct);
        await InitialiseAsync(ctx, ct);

        var shots = Watch(ctx);
        await ObserveAsync(ctx, ct);

        var byTarget = shots.ToLookup(static shot => shot.Target, static shot => shot);
        foreach (var (target, settings) in new[] { (M42, (56, 5)), (M45, (120, 30)) })
        {
            var taken = byTarget[target.Name].ToArray();
            output.WriteLine($"{target.Name}: {string.Join(", ", taken.Select(static shot => $"{shot.Exposure.FrameType} at {shot.Settings}"))}");
            taken.Count(static shot => shot.Exposure.FrameType is FrameType.Light).ShouldBeGreaterThan(2, target.Name);
            taken.Select(static shot => shot.Settings).Distinct().ShouldBe([settings], target.Name);
        }
    }

    /// <summary>
    /// A value the camera does not take ends the run at its start, in words that say who asked for it: in its first minute, and not with a night
    /// of lights at another gain than the darks'. A target's is found then too, not when its turn comes at three in the morning.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("run", "The session's settings ask")]
    [InlineData("profile", "The profile asks")]
    [InlineData("target", "Target M45 asks")]
    [InlineData("spare", "Target M45 asks")]
    public async Task AGainTheCameraDoesNotTakeEndsTheRunAtItsStart(string asks, string who)
    {
        var ct = TestContext.Current.CancellationToken;
        ScheduledObservation[] targets = asks is "target" ? [Observe(M42, 5), Observe(M45, 5, gain: 700)] : [Observe(M42, 5)];
        await using var ctx = await CreateAsync(asks is "run" ? Config(new TelescopeCameraSettings(0, Gain: 700)) : Config(), targets, ct,
            asks is "profile" ? Address(700, 25) : null, asks is "spare" ? Observe(M45, 5, gain: 700) : null);
        var phases = new List<SessionPhase>();
        ctx.Session.PhaseChanged += (_, e) => phases.Add(e.NewPhase);

        await ctx.Session.RunAsync(ct);

        ctx.Session.Phase.ShouldBe(SessionPhase.Failed);
        ctx.Session.FailureReason.ShouldBe($"{who} for gain 700 on telescope 'Test Telescope', but {ctx.Camera.Name} takes a gain between 0 and {ctx.Camera.GainMax}.");
        phases.ShouldNotContain(SessionPhase.Cooling, "found before the camera was cooled");
        ctx.Camera.GainsGiven.ShouldBeEmpty();
    }

    /// <summary>A driver can take a gain without a word and stay at the old one. What it reads afterwards is what counts, as for a dark run.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ACameraThatDoesNotKeepTheGainItWasGivenEndsTheRunAtItsStart()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(Config(new TelescopeCameraSettings(0, Gain: 120)), [Observe(M42, 5)], ct);
        await ctx.Camera.SetGainAsync(77, ct);
        ctx.Camera.DropsGains = true;

        await ctx.Session.RunAsync(ct);

        ctx.Session.Phase.ShouldBe(SessionPhase.Failed);
        ctx.Session.FailureReason.ShouldBe($"The session's settings ask for gain 120 on telescope 'Test Telescope', but {ctx.Camera.Name} reads 77 after it was set.");
    }

    /// <summary>A camera without a gain takes its frames in the one state it has: that is worth a line in the log, and not the night.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ACameraWithoutAGainTakesItsFramesAsItStands()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(Config(new TelescopeCameraSettings(0, Gain: 120, Offset: 30)), [Observe(M42, 5, gain: 56)], ct);
        ctx.Camera.MakeWithoutGainAndOffset();

        await InitialiseAsync(ctx, ct);

        ctx.Camera.GainsGiven.ShouldBeEmpty();
    }

    /// <summary>
    /// The whole run, with a camera that stands at another gain and offset after each of its exposures. What is taken of a target is at what the
    /// target asks for, its centring and its scout frame included; the focus before it and the flats after it are at the run's. Only the rough
    /// focus looks at a high gain of its own.
    /// </summary>
    [Fact(Timeout = 240_000)]
    public async Task EveryExposureOfARunIsTakenAtItsGainThoughTheCameraForgetsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var config = Config(new TelescopeCameraSettings(0, new SetpointTemp(20, SetpointTempKind.Normal), Gain: 120, Offset: 30)) with
        {
            WarmCamerasOnSessionEnd = false,
            TakeFlatsOnSessionEnd = true,
            FlatSource = FlatIlluminationSource.Calibrator,
            FlatAduTolerance = 1.0,
            FlatsPerFilter = 3,
            FlatMaxBrackets = 2,
            FlatInitialExposure = TimeSpan.FromSeconds(1),
        };
        await using var ctx = await CreateAsync(config, [Observe(M42, 3, gain: 56, offset: 5)], ct, withCoverCalibrator: true);

        var shots = Watch(ctx, _ => Forget(ctx.Camera));
        await PumpedAsync(ctx, async token =>
        {
            await ctx.Session.RunAsync(token);
            return true;
        }, ct);

        ctx.Session.Phase.ShouldBe(SessionPhase.Complete, ctx.Session.FailureReason);
        var byType = shots.ToLookup(static shot => shot.Exposure.FrameType, static shot => shot);
        foreach (var type in byType)
        {
            output.WriteLine($"{type.Key}: {string.Join(", ", type.Select(static shot => $"{shot.Target} {shot.Exposure.IntendedDuration.TotalSeconds} s at {shot.Settings}").Distinct())}");
        }
        foreach (var (type, least, settings) in new[] { (FrameType.Focus, 2, (120, 30)), (FrameType.Scout, 1, (56, 5)), (FrameType.Flat, 3, (120, 30)) })
        {
            byType[type].Count().ShouldBeGreaterThanOrEqualTo(least, $"premise: the run took {type} frames");
            byType[type].Select(static shot => shot.Settings).Distinct().ShouldBe([settings], $"{type}");
        }
        var ofTheTarget = byType[FrameType.Light].Where(static shot => shot.Target == M42.Name).ToArray();
        ofTheTarget.Count(static shot => shot.Exposure.IntendedDuration == TimeSpan.FromSeconds(30)).ShouldBeGreaterThan(2, "premise: it was imaged");
        ofTheTarget.Select(static shot => shot.Settings).Distinct().ShouldBe([(56, 5)]);
    }

    /// <summary>Each telescope's camera is cooled to its own setpoint, and a node that comes back after a crash cools it to that one again.</summary>
    [Fact(Timeout = 60_000)]
    public async Task EachTelescopesCameraIsCooledToItsOwnSetpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateDualOTASessionAsync(output,
            Config(new TelescopeCameraSettings(1, new SetpointTemp(5, SetpointTempKind.Normal))), cancellationToken: ct);

        (await ctx.Session.CoolCamerasForImagingAsync(ct)).ShouldBeTrue();

        (await ctx.OSCCamera.GetCCDTemperatureAsync(ct)).ShouldBe(-10, 1.0, "the run's, where the telescope has none of its own");
        (await ctx.MonoCamera.GetCCDTemperatureAsync(ct)).ShouldBe(5, 1.0);
        CoolerIntents(ctx).ShouldBe([CoolerIntent.CoolTo(-10), CoolerIntent.CoolTo(5)]);

        // On the way up each has a target of its own too (this one its focuser's ambient), but that is only how it gets warm: wanted is that it is.
        ctx.MonoCamera.HasHeatsink = false;
        (await ctx.Session.CoolCamerasToAmbientAsync(4)).ShouldBeTrue();
        CoolerIntents(ctx).ShouldBe([CoolerIntent.Warm, CoolerIntent.Warm]);
    }

    /// <summary>A flat has to match the lights it is for, so a run of flats alone cools each camera to its own setpoint as well.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ARunOfFlatsCoolsEachTelescopesCameraToItsOwnSetpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateDualOTASessionAsync(output,
            Config(new TelescopeCameraSettings(1, new SetpointTemp(5, SetpointTempKind.Normal))), cancellationToken: ct);
        CoolerIntent[] asTheFlatsBegan = [];
        ctx.Session.PhaseChanged += (_, e) =>
        {
            if (e.NewPhase is SessionPhase.Flats)
            {
                asTheFlatsBegan = CoolerIntents(ctx);
            }
        };

        await ctx.Session.RunFlatsOnlyAsync(TwilightPeriod.Dusk, ct);

        asTheFlatsBegan.ShouldBe([CoolerIntent.CoolTo(-10), CoolerIntent.CoolTo(5)], ctx.Session.FailureReason);
    }

    /// <summary>What the hub keeps as wanted of each telescope's cooler, in the rig's order: what a node that comes back after a crash does again.</summary>
    private static CoolerIntent[] CoolerIntents(DualOTATestContext ctx)
    {
        var hub = ctx.Session.ServiceProvider.GetRequiredService<IDeviceHub>();
        return [.. ctx.Session.Setup.Telescopes.Select(telescope =>
        {
            hub.TryGetCoolerIntent(telescope.Camera.Device.DeviceUri, out var intent).ShouldBeTrue(telescope.Name);
            return intent;
        })];
    }

    /// <summary>
    /// A target that is not up yet is waited for, then slewed to like any other. After that wait the slew was not waited for, nor was the target
    /// centred: the scout and the guider started on a mount still on its way.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ATargetWaitedForToRiseIsReachedAndCentredBeforeItsFirstFrame()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(Config() with { MinHeightAboveHorizon = 24 }, [Observe(Seagull, 4)], ct);
        var began = ctx.TimeProvider.GetUtcNow();

        var shots = Watch(ctx);
        await ObserveAsync(ctx, ct);

        shots.TryPeek(out var first).ShouldBeTrue("the target was imaged once it had risen");
        (first.Exposure.StartTime - began).ShouldBeGreaterThan(TimeSpan.FromMinutes(4), "premise: it was waited for");
        await ShouldHaveBeenReachedAndCentredAsync(ctx, shots, Seagull);
    }

    /// <summary>A spare that stands in for a target that cannot be seen is slewed to and centred like the target, and taken at its own gain.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ASpareIsReachedAndCentredBeforeItsFirstFrame()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(Config(), [Observe(Lagoon, 4)], ct, spare: Observe(M42, 4, gain: 56, offset: 5));

        var shots = Watch(ctx);
        await ObserveAsync(ctx, ct);

        await ShouldHaveBeenReachedAndCentredAsync(ctx, shots, M42);
        shots.Select(static shot => shot.Settings).Distinct().ShouldBe([(56, 5)]);
    }

    private static async Task ShouldHaveBeenReachedAndCentredAsync(SessionTestContext ctx, ConcurrentQueue<Shot> shots, Target target)
    {
        shots.Count(static shot => shot.Exposure.FrameType is FrameType.Light).ShouldBeGreaterThan(2, "premise: it was imaged");
        shots.ShouldAllBe(shot => shot.Target == target.Name);
        (await Task.WhenAll(shots.Select(static shot => shot.OnItsWay))).ShouldAllBe(static onItsWay => !onItsWay, "no exposure begins while the mount is on its way");
        ctx.Session.PlateSolveHistory.ShouldContain(static solve => solve.Context == PlateSolveContext.Centering && solve.Succeeded);
    }

    /// <summary>
    /// A camera that will not say its gain, as one behind a lost network will not, is taken to stand where the run keeps it: a sky test keyed on
    /// an unknown gain found no clear light and gave the target up.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AGainTheCameraWillNotSayIsTheOneTheRunKeeps()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(Config(new TelescopeCameraSettings(0, Gain: 120, Offset: 30)), [Observe(M42, 5)], ct);
        await InitialiseAsync(ctx, ct);
        ctx.Camera.FailsGainReads = true;

        (await PumpedAsync(ctx, token => ctx.Session.GainOfFramesAsync(0, token), ct)).ShouldBe((short)120);
    }

    /// <summary>As <see cref="AGainTheCameraWillNotSayIsTheOneTheRunKeeps"/>, for a camera that answers unknown instead of throwing.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AGainTheCameraAnswersAsUnknownIsTheOneTheRunKeeps()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateAsync(Config(new TelescopeCameraSettings(0, Gain: 120, Offset: 30)), [Observe(M42, 5)], ct);
        await InitialiseAsync(ctx, ct);
        ctx.Camera.AnswersGainUnknown = true;

        (await PumpedAsync(ctx, token => ctx.Session.GainOfFramesAsync(0, token), ct)).ShouldBe((short)120);
    }
}

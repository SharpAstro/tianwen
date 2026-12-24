using Shouldly;
using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// A device that drops out while the run images and is back a minute later: the run opens it again, puts back what it forgot, and goes on
/// (<c>docs/architecture/driver-resilience.md</c>, "A connection that is gone"). It opened nothing: a mount or a camera whose cable was out for a moment was silent
/// for the rest of the night, which ended after five minutes, and a wheel ended it at once.
/// </summary>
public partial class SessionImagingTests
{
    /// <summary>
    /// A cable that is out from a moment of the run on, and in again <paramref name="away"/> after the run first tried to open the device, or never. Not that long
    /// after it went: the clock goes on while a busy machine is late with the run, for which the device had then never been away.
    /// </summary>
    private sealed class Outage(SessionTestContext ctx, FakeDeviceDriverBase device, TimeSpan? away, Func<bool> begins)
    {
        private DateTimeOffset? _noticed;

        public DateTimeOffset? From { get; private set; }

        public DateTimeOffset? Until { get; private set; }

        public void Step()
        {
            var now = ctx.TimeProvider.GetUtcNow();
            if (From is null)
            {
                if (begins())
                {
                    From = now;
                    device.Unplug();
                }
            }
            else if (Until is null)
            {
                _noticed ??= device.Openings.Tried > 0 ? now : null;
                if (now - _noticed >= away)
                {
                    Until = now;
                    device.PlugIn();
                }
            }
        }
    }

    // No fault is forgiven while a test counts them.
    private static SessionConfiguration EveryFaultCounts => SessionTestHelper.DefaultConfiguration with { DeviceFaultDecayFrames = 0 };

    private static bool TakesFrame(SessionTestContext ctx, int number) => ctx.Session.CameraStates is [{ FrameNumber: var frame }] && frame == number;

    [Fact(Timeout = 120_000)]
    public async Task AMountThatDropsOutForAMinuteIsOpenedAgainAndTheTargetGoesOn()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateImagingSessionAsync(EveryFaultCounts, M13For(TimeSpan.FromMinutes(12)), cancellationToken: ct);
        ctx.External.MaxFitsWrites = 100;
        var mount = (FakeMountDriver)ctx.Mount;
        var outage = new Outage(ctx, mount, TimeSpan.FromMinutes(1), () => TakesFrame(ctx, 2));

        var next = await ImageUntilTheLoopEndsAsync(ctx, outage.Step, ct);

        var back = outage.Until.ShouldNotBeNull("premise");
        output.WriteLine($"{next}; away from {outage.From:T} to {back:T}, tried {mount.Openings.Tried} times");
        next.ShouldBe(ImageLoopNextAction.AdvanceToNextObservation);
        mount.Openings.Opened.ShouldBe(1);
        mount.Openings.Tried.ShouldBeGreaterThan(1, "it was tried while it was away");
        ctx.Session.GetFaultCount(mount).ShouldBe(1, "one cable that is out is one fault, however often it is tried");
        ctx.Session.ExposureLog.ShouldContain(entry => entry.Timestamp > back);
    }

    [Fact(Timeout = 120_000)]
    public async Task AMountThatIsBackAndPointsSomewhereElseEndsTheRun()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateImagingSessionAsync(EveryFaultCounts, M13For(TimeSpan.FromMinutes(12)), cancellationToken: ct);
        ctx.External.MaxFitsWrites = 100;
        var mount = (FakeMountDriver)ctx.Mount;
        var target = mount.LastCommandedHourAngle;
        // Its controller lost its power with the cable, and takes where it stands for its home.
        mount.OpenedAgain = c => mount.SetPositionAsync(5.0, 90.0, c);
        var outage = new Outage(ctx, mount, TimeSpan.FromMinutes(1), () => TakesFrame(ctx, 2));

        var next = await ImageUntilTheLoopEndsAsync(ctx, outage.Step, ct);

        output.WriteLine($"{next}: {ctx.Session.FailureReason}");
        next.ShouldBe(ImageLoopNextAction.DeviceUnrecoverable);
        ctx.Session.PositionLostEndsRun.ShouldBeTrue();
        ctx.Session.FailureReason.ShouldNotBeNull().ShouldContain("does not point where it did");
        (await mount.IsTrackingAsync(ct)).ShouldBeFalse();
        mount.LastCommandedHourAngle.ShouldBe(target, "it was sent nowhere");
    }

    /// <summary>
    /// One whose driver's program was started again knows where it points, and tracks no more. It has reached no limit and the target is not over: it is pointed there
    /// again.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AMountThatIsBackAndTracksNoMoreIsPointedAtTheTargetAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateImagingSessionAsync(EveryFaultCounts, M13For(TimeSpan.FromMinutes(12)), cancellationToken: ct);
        ctx.External.MaxFitsWrites = 100;
        var mount = (FakeMountDriver)ctx.Mount;
        mount.OpenedAgain = c => mount.SetTrackingAsync(false, c);
        var outage = new Outage(ctx, mount, TimeSpan.FromMinutes(1), () => TakesFrame(ctx, 2));

        var next = await ImageUntilTheLoopEndsAsync(ctx, outage.Step, ct);

        mount.Openings.Opened.ShouldBe(1, "premise");
        next.ShouldBe(ImageLoopNextAction.RepeatCurrentObservation);
        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse();
    }

    /// <summary>
    /// A camera that lost its power stands at its own gain, with its cooler off. Every light after it is taken at the run's gain and cooled, or they would need darks of
    /// their own.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ACameraThatDropsOutForAMinuteGoesOnAtTheRunsGainAndCooled()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateImagingSessionAsync(EveryFaultCounts, M13For(TimeSpan.FromMinutes(12)), cancellationToken: ct);
        ctx.External.MaxFitsWrites = 100;
        (await ctx.Session.CoolCamerasForImagingAsync(ct)).ShouldBeTrue();
        var setpoint = await ctx.Camera.GetSetCCDTemperatureAsync(ct);
        setpoint.ShouldBeLessThan(0, "premise: it was cooled down");
        ctx.Camera.OpenedAgain = async c =>
        {
            await ctx.Camera.SetGainAsync((short)(ctx.Camera.GainMax / 2), c);
            await ctx.Camera.SetSetCCDTemperatureAsync(20, c);
            await ctx.Camera.SetCoolerOnAsync(false, c);
        };
        var gains = ImmutableArray<int>.Empty;
        ctx.Camera.ExposureStarted = exposure => ImmutableInterlocked.Update(ref gains, static (all, gain) => all.Add(gain), exposure.Gain);
        var outage = new Outage(ctx, ctx.Camera, TimeSpan.FromMinutes(1), () => TakesFrame(ctx, 2));

        var next = await ImageUntilTheLoopEndsAsync(ctx, outage.Step, ct);

        var back = outage.Until.ShouldNotBeNull("premise");
        output.WriteLine($"{next}; away from {outage.From:T} to {back:T}, tried {ctx.Camera.Openings.Tried} times; gains {string.Join(", ", gains)}");
        next.ShouldBe(ImageLoopNextAction.AdvanceToNextObservation);
        ctx.Camera.Openings.Opened.ShouldBe(1);
        ctx.Session.GetFaultCount(ctx.Camera).ShouldBe(1);
        ctx.Session.ExposureLog.ShouldContain(entry => entry.Timestamp > back);
        gains.ShouldAllBe(static gain => gain == 0);
        (await ctx.Camera.GetCoolerOnAsync(ct), await ctx.Camera.GetSetCCDTemperatureAsync(ct)).ShouldBe((true, setpoint));
    }

    private const int Red = 1, Green = 2;

    private static ScheduledObservation[] M13Through(TimeSpan duration, params FilterExposure[] plan) =>
    [
        M13For(duration)[0] with { FilterPlan = [.. plan] }
    ];

    /// <summary>
    /// A wheel that starts turns to its first slot (QHY's CFW3 does). The lights wait for it, and go on through the filter they were taken through: the plan's, or
    /// the one the wheel held where the plan names none.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWheelThatDropsOutForAMinuteHoldsTheLightsBackAndNoLongerTheNight(bool isPlanned)
    {
        var ct = TestContext.Current.CancellationToken;
        var plan = new FilterExposure(isPlanned ? Red : -1, TimeSpan.FromSeconds(30));
        await using var ctx = await CreateImagingSessionAsync(EveryFaultCounts, M13Through(TimeSpan.FromMinutes(12), plan), withFilterWheel: true, cancellationToken: ct);
        ctx.External.MaxFitsWrites = 100;
        var wheel = ctx.FilterWheel.ShouldBeOfType<FakeFilterWheelDriver>();
        var slot = isPlanned ? Red : Green;
        wheel.CountsFrom(slot);
        wheel.OpenedAgain = _ =>
        {
            wheel.CountsFrom(0);
            return ValueTask.CompletedTask;
        };
        var outage = new Outage(ctx, wheel, TimeSpan.FromMinutes(1), () => TakesFrame(ctx, 2));

        var next = await ImageUntilTheLoopEndsAsync(ctx, outage.Step, ct);

        var back = outage.Until.ShouldNotBeNull("premise");
        output.WriteLine($"{next}; away from {outage.From:T} to {back:T}: {string.Join(", ", ctx.Session.ExposureLog.Select(static e => $"{e.Timestamp:T} {e.FilterName}"))}");
        next.ShouldBe(ImageLoopNextAction.AdvanceToNextObservation);
        wheel.Openings.Opened.ShouldBe(1);
        ctx.Session.ExposureLog.ShouldContain(entry => entry.Timestamp > back);
        ctx.Session.ExposureLog.Select(static entry => entry.FilterName).Distinct().ShouldBe([wheel.Filters[slot].Filter.DisplayName]);
    }

    /// <summary>The focuser moves by as much as two filters differ. A light that is that far out of focus is worth more than none.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AFocuserThatStaysAwayKeepsNoFilterFromItsLights()
    {
        var ct = TestContext.Current.CancellationToken;
        FilterExposure[] plan = [new(Red, TimeSpan.FromSeconds(30)), new(Green, TimeSpan.FromSeconds(30))];
        await using var ctx = await CreateImagingSessionAsync(EveryFaultCounts, M13Through(TimeSpan.FromMinutes(12), plan), withFilterWheel: true, cancellationToken: ct);
        ctx.External.MaxFitsWrites = 100;
        var wheel = ctx.FilterWheel.ShouldBeOfType<FakeFilterWheelDriver>();
        wheel.Filters[Red].Position.ShouldNotBe(wheel.Filters[Green].Position, "premise: the focuser is wanted for the change");
        var outage = new Outage(ctx, ctx.Focuser, away: null, () => TakesFrame(ctx, 1));

        var next = await ImageUntilTheLoopEndsAsync(ctx, outage.Step, ct);

        var gone = outage.From.ShouldNotBeNull("premise");
        output.WriteLine($"{next}; gone from {gone:T}: {string.Join(", ", ctx.Session.ExposureLog.Select(static e => $"{e.Timestamp:T} {e.FilterName}"))}");
        next.ShouldBe(ImageLoopNextAction.AdvanceToNextObservation);
        ctx.Session.ExposureLog.Select(static entry => entry.FilterName).Distinct()
            .ShouldBe([wheel.Filters[Red].Filter.DisplayName, wheel.Filters[Green].Filter.DisplayName], ignoreOrder: true);
        ctx.Session.ExposureLog[1].Timestamp.ShouldBeGreaterThan(gone, "premise: it was gone before the change, which is after the first light");
    }

    /// <summary>One that does not come back ends the run like a camera that does not: nobody knows what the lights would be taken through.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AWheelThatStaysAwayEndsTheRunOnceItWasWaitedForLong()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await CreateImagingSessionAsync(EveryFaultCounts, M13Through(TimeSpan.FromMinutes(30), new FilterExposure(Red, TimeSpan.FromSeconds(30))),
            withFilterWheel: true, cancellationToken: ct);
        ctx.External.MaxFitsWrites = 100;
        var wheel = ctx.FilterWheel.ShouldBeOfType<FakeFilterWheelDriver>();
        wheel.CountsFrom(Red);
        var outage = new Outage(ctx, wheel, away: null, () => TakesFrame(ctx, 2));

        var next = await ImageUntilTheLoopEndsAsync(ctx, outage.Step, ct);

        next.ShouldBe(ImageLoopNextAction.DeviceUnrecoverable);
        (ctx.TimeProvider.GetUtcNow() - outage.From.ShouldNotBeNull()).ShouldBeGreaterThanOrEqualTo(Session.MaxDeviceSilence);
        wheel.Openings.Opened.ShouldBe(0);
    }
}

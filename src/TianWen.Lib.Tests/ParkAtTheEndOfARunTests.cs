using Shouldly;
using System;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Devices.Skywatcher;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A run parks its mount and lets go of it once it is there. It let go of a SkyWatcher as that set out, whose driver then had it last seen on its way: it reads home the next
/// evening, which is how a board looks that lost its power, and the run asked where it points or, with nobody there, ended.
/// </summary>
[Collection("Session")]
public class ParkAtTheEndOfARunTests(ITestOutputHelper output)
{
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMountThatARunParkedIsNotLostTheNextEvening(bool isSwitchedOffInTheMorning)
    {
        var ct = TestContext.Current.CancellationToken;
        var (ctx, board) = await TrackingRigAsync(ct);
        board.StopsAtTheEndOfAGoto = true;

        await ctx.Session.Finalise(ct);

        output.WriteLine($"as the run let go of it: parked {await ctx.Mount.AtParkAsync(ct)}, {board.Steps} steps from home");
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromHours(18), ct);
        if (isSwitchedOffInTheMorning)
        {
            board.PowerCycle();
        }
        await ctx.Mount.ConnectAsync(ct);
        output.WriteLine($"the next evening: {board.Steps} steps from home; {ctx.Mount.PositionLoss?.Describe("the mount") ?? "not lost"}");
        await ctx.Session.PollDeviceStatesAsync(ct);
        output.WriteLine($"a run with nobody there: ends {ctx.Session.PositionLostEndsRun}, {ctx.Session.FailureReason ?? "no reason"}");

        board.Steps.ShouldBe((0, 0), "premise: it got home");
        ctx.Mount.PositionLoss.ShouldBeNull();
        ctx.Session.PositionLostEndsRun.ShouldBeFalse();
    }

    /// <summary>A board that goes on tracking after a goto (#638) is parked, and stands still.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatARunParkedStandsStill()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ctx, board) = await TrackingRigAsync(ct);

        await ctx.Session.Finalise(ct);
        var parkedAt = board.Steps;
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromHours(1), ct);
        await ctx.Mount.ConnectAsync(ct);

        board.Steps.ShouldBe(parkedAt);
        board.RaMotion.Running.ShouldBeFalse();
        (await ctx.Mount.AtParkAsync(ct)).ShouldBeTrue();
        (await ctx.Mount.AtHomeAsync(ct)).ShouldBeTrue();
    }

    /// <summary>A driver may say "parked" as its mount sets out. Disconnected on that word, it can stop on the way.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatSaysItIsParkedWhileItSlewsIsWaitedFor()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, SessionTestHelper.DefaultConfiguration with { WarmCamerasOnSessionEnd = false }, cancellationToken: ct);
        var mount = ctx.Mount.ShouldBeOfType<FakeMountDriver>();
        mount.SaysParkedAsItSetsOut = true;
        mount.ParkTakesPolls = 20;

        await ctx.Session.Finalise(ct);

        mount.ParkTakesPolls.ShouldBe(0, "it was asked until it no longer slewed");
        ctx.Session.FailureReason.ShouldBeNull();
    }

    /// <summary>A driver that gives a park up says that its mount is not parked and does not slew, as a SkyWatcher's does after its last try. The run was complete and said nothing.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatStoppedShortOfItsParkIsTold()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, SessionTestHelper.DefaultConfiguration with { WarmCamerasOnSessionEnd = false }, cancellationToken: ct);
        var mount = ctx.Mount.ShouldBeOfType<FakeMountDriver>();
        mount.ParkTakesPolls = int.MaxValue;
        ITimer? stopper = null;
        mount.Parked = () => stopper = ctx.TimeProvider.CreateTimer(_ => _ = mount.AbortSlewAsync(ct).AsTask(), null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);

        await ctx.Session.Finalise(ct);
        stopper?.Dispose();

        ctx.Session.MountLeft.ShouldBe($"{mount.Name} has stopped and does not say that it is parked. Check where it stands.");
    }

    /// <summary>"Parked" from a driver that then does not say whether its mount still slews is not yet parked.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AMountThatSaysItIsParkedAndThenDoesNotSayWhetherItSlewsIsTold()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var ctx = await SessionTestHelper.CreateSessionAsync(
            output, SessionTestHelper.DefaultConfiguration with { WarmCamerasOnSessionEnd = false }, cancellationToken: ct);
        var mount = ctx.Mount.ShouldBeOfType<FakeMountDriver>();
        mount.SaysParkedAsItSetsOut = true;
        mount.ParkTakesPolls = int.MaxValue;
        mount.Parked = () => mount.UnansweredReads[nameof(IMountDriver.IsSlewingAsync)] = int.MaxValue;

        await ctx.Session.Finalise(ct);

        ctx.Session.MountLeft.ShouldBe($"The run stopped {mount.Name} and did not see it parked, since it does not answer. Check where it stands.");
    }

    private async Task<(SessionTestContext Ctx, FakeSkywatcherSerialDevice Board)> TrackingRigAsync(CancellationToken ct)
    {
        var ctx = await SessionTestHelper.CreateSessionAsync(output, SessionTestHelper.DefaultConfiguration with { WarmCamerasOnSessionEnd = false }, mountPort: "SkyWatcher", cancellationToken: ct);
        await ctx.Mount.SetSiteLatitudeAsync(48.2, ct);
        await ctx.Mount.SetSiteLongitudeAsync(16.3, ct);
        var lst = await ctx.Mount.GetSiderealTimeAsync(ct);
        await ctx.Mount.SyncRaDecAsync(((lst - 1.0) % 24.0 + 24.0) % 24.0, 45.0, ct);
        await ctx.Mount.SetTrackingAsync(true, ct);
        await ctx.Session.PollDeviceStatesAsync(ct);
        ctx.Mount.PositionLoss.ShouldBeNull("premise");
        var board = ((SkywatcherMountDriverBase<FakeDevice>)ctx.Mount).SerialConnection.ShouldBeOfType<FakeSkywatcherSerialDevice>();
        output.WriteLine($"during the night: {board.Steps} steps from home");
        return (ctx, board);
    }
}

using Shouldly;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Devices.Skywatcher;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A run whose mount loses its power (#1954): the poll finds it, and the run asks rather than guesses. A yes syncs the mount
/// from its last known position and points the target again; nobody to ask, the unattended answer (decline) ends the run
/// with the loss as its reason. Neither reads the power loss's stop as a mount limit.
/// </summary>
[Collection("Session")]
public class SessionPositionLossTests(ITestOutputHelper output)
{
    private async Task<(SessionTestContext Ctx, FakeSkywatcherSerialDevice Board, (int Ra, int Dec) Before)> TrackingRigThatLosesPowerAsync(
        CancellationToken ct, SessionConfiguration? configuration = null)
    {
        var ctx = await SessionTestHelper.CreateSessionAsync(output, configuration, mountPort: "SkyWatcher", cancellationToken: ct);
        await ctx.Mount.SetSiteLatitudeAsync(48.2, ct);
        await ctx.Mount.SetSiteLongitudeAsync(16.3, ct);
        var lst = await ctx.Mount.GetSiderealTimeAsync(ct);
        // A sync west of the meridian, away from home, which the driver writes down as the last known position.
        await ctx.Mount.SyncRaDecAsync(((lst - 1.0) % 24.0 + 24.0) % 24.0, 45.0, ct);
        await ctx.Mount.SetTrackingAsync(true, ct);
        await ctx.Session.PollDeviceStatesAsync(ct);
        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse("premise: tracking, nothing wrong");

        var board = ((SkywatcherMountDriverBase<FakeDevice>)ctx.Mount).SerialConnection.ShouldBeOfType<FakeSkywatcherSerialDevice>();
        // The sync wrote the position down; tracking has turned RA a little since, which the next restore does not chase.
        var lastKnown = ((SkywatcherMountDriverBase<FakeDevice>)ctx.Mount).PositionLoss;
        lastKnown.ShouldBeNull("premise");
        var before = board.Steps;
        board.PowerCycle();
        return (ctx, board, before);
    }

    [Fact(Timeout = 60_000)]
    public async Task APowerLossMidRunAsksAndAYesRestoresTheMountAndPointsTheTargetAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ctx, board, before) = await TrackingRigThatLosesPowerAsync(ct);
        string? asked = null;
        ctx.Session.PromptRequested += (_, e) =>
        {
            asked = e.ContinueLabel;
            e.Respond(true);
        };

        await ctx.Session.PollDeviceStatesAsync(ct);

        asked.ShouldBe("Sync from last known position");
        ctx.Mount.PositionLoss.ShouldBeNull("restored");
        (board.Steps.Dec / 9024000.0 * 360.0).ShouldBe(before.Dec / 9024000.0 * 360.0, 0.001, "the Dec axis back where it was");
        ctx.Session.RepointAfterPositionRestorePending.ShouldBeTrue("the power loss stopped tracking: the target is pointed again");
        ctx.Session.PositionLostEndsRun.ShouldBeFalse();

        // Not tracking until the repoint's goto, and that is no limit the mount enforced.
        for (var i = 0; i < 3; i++)
        {
            await ctx.Session.PollDeviceStatesAsync(ct);
        }
        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse();
    }

    [Fact(Timeout = 60_000)]
    public async Task ARestoreAPlateSolveSyncedGoesOn()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ctx, _, _) = await TrackingRigThatLosesPowerAsync(ct);
        ctx.Session.PromptRequested += (_, e) => e.Respond(true);
        await ctx.Session.PollDeviceStatesAsync(ct);

        // The centring's solve synced the mount, whether or not it then converged.
        ctx.Session.NoteMountSyncedBySolve();
        (await ctx.Session.ConfirmRestoredPositionAsync(ctx.Mount, ct)).ShouldBeTrue();
        ctx.Session.PositionLostEndsRun.ShouldBeFalse();
        (await ctx.Session.ConfirmRestoredPositionAsync(ctx.Mount, ct)).ShouldBeTrue("confirmed once: a later centring without a solve is the ordinary warning");
    }

    [Fact(Timeout = 60_000)]
    public async Task ARestoreNoPlateSolveSyncedStopsTrackingAndEndsTheRunWithoutParking()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ctx, board, _) = await TrackingRigThatLosesPowerAsync(ct);
        ctx.Session.PromptRequested += (_, e) => e.Respond(true);
        await ctx.Session.PollDeviceStatesAsync(ct);
        await ctx.Mount.SetTrackingAsync(true, ct);

        (await ctx.Session.ConfirmRestoredPositionAsync(ctx.Mount, ct)).ShouldBeFalse();

        ctx.Session.PositionLostEndsRun.ShouldBeTrue();
        ctx.Session.FailureReason.ShouldNotBeNull().ShouldContain("could not confirm");
        (await ctx.Mount.IsTrackingAsync(ct)).ShouldBeFalse("tracking stopped");

        var restored = board.Steps;
        await ctx.Session.Finalise(ct);
        (await ctx.Mount.AtParkAsync(ct)).ShouldBeFalse("never parked from a position nothing confirmed");
        board.Steps.ShouldBe(restored, "and it did not move");
    }

    [Fact(Timeout = 60_000)]
    public async Task APowerLossMidRunWithNobodyToAskEndsTheRunWithTheLossAsItsReason()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ctx, board, _) = await TrackingRigThatLosesPowerAsync(ct);

        await ctx.Session.PollDeviceStatesAsync(ct);
        await ctx.Session.PollDeviceStatesAsync(ct);

        ctx.Session.PositionLostEndsRun.ShouldBeTrue();
        ctx.Session.FailureReason.ShouldNotBeNull().ShouldContain("lost power");
        ctx.Mount.PositionLoss.ShouldNotBeNull("nothing restored it");
        board.Steps.ShouldBe((0, 0), "and nothing moved it");
        ctx.Session.MountLimitVerdict.IsBreached.ShouldBeFalse("a power loss, not a limit");
    }

    /// <summary>A night's end finds a power loss too that no poll has seen, as in the flats at dawn: its driver refuses the park.</summary>
    [Fact(Timeout = 60_000)]
    public async Task APowerLossThatOnlyTheParkFindsIsTheRunsReasonToo()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ctx, board, _) = await TrackingRigThatLosesPowerAsync(ct);

        await ctx.Session.Finalise(ct);

        ctx.Session.PositionLostEndsRun.ShouldBeTrue();
        ctx.Session.FailureReason.ShouldNotBeNull().ShouldContain("lost power");
        board.Steps.ShouldBe((0, 0), "and it did not move");
    }

    /// <summary>A stage that comes to move the mount after that ends with the loss, and not with a mount that would not be set to track.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AStageAfterAPowerLossEndsWithTheLossAsItsReason()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ctx, board, _) = await TrackingRigThatLosesPowerAsync(ct);
        await ctx.Session.PollDeviceStatesAsync(ct);
        ctx.Session.PositionLostEndsRun.ShouldBeTrue("premise: nobody was there to restore it");

        var failure = await Should.ThrowAsync<SessionFailedException>(async () => await ctx.Session.CalibrateGuiderAsync(ct));

        failure.Message.ShouldBe(ctx.Session.FailureReason.ShouldNotBeNull());
        board.Steps.ShouldBe((0, 0));
    }

    /// <summary>Nor do the flats at dawn send it near the zenith, as they do after a mount limit: where it would go from here is not known.</summary>
    [Fact(Timeout = 60_000)]
    public async Task TheSkyFlatsAfterAPowerLossLeaveTheMountWhereItIs()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ctx, board, _) = await TrackingRigThatLosesPowerAsync(ct,
            SessionTestHelper.DefaultConfiguration with { FlatSkySunAltitudeBrightDeg = 90, FlatSkySunAltitudeDarkDeg = -90 }); // the window is never past
        await ctx.Session.PollDeviceStatesAsync(ct);
        ctx.Session.PositionLostEndsRun.ShouldBeTrue("premise: nobody was there to restore it");

        (await ctx.Session.TakeSkyFlatsAsync(TwilightPeriod.Dawn, ct)).ShouldBeFalse();

        board.Steps.ShouldBe((0, 0));
    }
}

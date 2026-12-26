using Shouldly;
using System;
using System.Collections.Specialized;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Devices.Skywatcher;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A SkyWatcher that loses power comes back reading home while it still stands where it was (#1954). It connects, but comes up
/// POSITION LOST: no goto, Home, park, flip, held move or tracking, and no mechanical axis angle, until the operator restores
/// the position from the last one the driver wrote down, from a plate solve, or by saying it was put back at home. In both
/// hemispheres, so no hemisphere assumption passes for a fact.
/// </summary>
[Collection("Skywatcher")]
public sealed class SkywatcherPositionLossTests(ITestOutputHelper output) : IDisposable
{
    private const double Melbourne = -37.8769444;
    private const double Vienna = 48.2;

    // Each test its own app data, where the driver writes the mount's last known position down.
    private readonly TempFolders _temp = new TempFolders();

    public void Dispose() => _temp.Dispose();

    private sealed record Rig(IMountDriver Driver, FakeSkywatcherSerialDevice Board, FakeTimeProviderWrapper Clock);

    private async Task<Rig> ConnectAsync(double latitude, double longitude, CancellationToken ct)
    {
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero));
        var sp = new FakeExternal(output, clock, _temp.Create("position-loss")).BuildServiceProvider();
        var device = new FakeDevice(DeviceType.Mount, 1, new NameValueCollection
        {
            { "latitude", latitude.ToString(CultureInfo.InvariantCulture) },
            { "longitude", longitude.ToString(CultureInfo.InvariantCulture) },
            { "port", "SkyWatcher" },
        });
        var driver = new Mount(device, sp).Driver;
        await driver.ConnectAsync(ct);
        var board = ((SkywatcherMountDriverBase<FakeDevice>)driver).SerialConnection.ShouldBeOfType<FakeSkywatcherSerialDevice>();
        return new Rig(driver, board, clock);
    }

    /// <summary>1.1 h east of the meridian on the equator: through the pole, well away from home on both axes.</summary>
    private static async Task<(double Ra, double Dec)> GotoEastAsync(Rig rig, CancellationToken ct)
    {
        var target = (CoordinateUtils.ConditionRA(await rig.Driver.GetSiderealTimeAsync(ct) + 1.1), 0.0);
        await rig.Driver.BeginSlewRaDecAsync(target.Item1, target.Item2, ct);
        for (var i = 0; i < 60 && await rig.Driver.IsSlewingAsync(ct); i++)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(5));
        }
        (await rig.Driver.IsSlewingAsync(ct)).ShouldBeFalse();
        return target;
    }

    /// <summary>Slews away, disconnects, cuts and restores the power, connects again; returns where the encoders stood.</summary>
    private static async Task<(int Ra, int Dec)> LosePowerWhileDisconnectedAsync(Rig rig, CancellationToken ct)
    {
        await GotoEastAsync(rig, ct);
        await rig.Driver.SetTrackingAsync(false, ct);
        await rig.Driver.DisconnectAsync(ct);
        var before = rig.Board.Steps;
        rig.Board.PowerCycle();
        await rig.Driver.ConnectAsync(ct);
        return before;
    }

    [Theory(Timeout = 30_000)]
    [InlineData(Melbourne, 145.1775)]
    [InlineData(Vienna, 16.3)]
    public async Task AMountThatLostPowerConnectsPositionLostAndRefusesEveryMove(double latitude, double longitude)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(latitude, longitude, ct);
        var before = await LosePowerWhileDisconnectedAsync(rig, ct);

        rig.Driver.Connected.ShouldBeTrue("an alert, not a refusal: the mount connects");
        var loss = rig.Driver.PositionLoss.ShouldNotBeNull();
        (loss.LastKnown.RaSteps, loss.LastKnown.DecSteps).ShouldBe(before);
        rig.Board.Steps.ShouldBe((0, 0), "the board reads home");

        var lst = await rig.Driver.GetSiderealTimeAsync(ct);
        (await Should.ThrowAsync<InvalidOperationException>(async () => await rig.Driver.BeginSlewRaDecAsync(lst, 0.0, ct)))
            .Message.ShouldContain("lost power");
        await Should.ThrowAsync<InvalidOperationException>(async () => await rig.Driver.FindHomeAsync(ct));
        await Should.ThrowAsync<InvalidOperationException>(async () => await rig.Driver.ParkAsync(ct));
        await Should.ThrowAsync<InvalidOperationException>(async () => await rig.Driver.MoveAxisAsync(TelescopeAxis.Primary, 3.0, ct));
        await Should.ThrowAsync<InvalidOperationException>(async () => await rig.Driver.SetTrackingAsync(true, ct));
        rig.Board.Steps.ShouldBe((0, 0), "nothing moved");

        // Stopping stays allowed, and nothing claims the mount is home or gives its mechanical angle.
        await rig.Driver.MoveAxisAsync(TelescopeAxis.Primary, 0.0, ct);
        await rig.Driver.SetTrackingAsync(false, ct);
        (await rig.Driver.AtHomeAsync(ct)).ShouldBeFalse();
        (await rig.Driver.GetAxisAngleAsync(TelescopeAxis.Primary, ct)).ShouldBeNull();
        (await rig.Driver.GetSideOfPierAsync(ct)).ShouldBe(PointingState.ThroughThePole, "where it last knew itself, not the home half");
    }

    [Theory(Timeout = 30_000)]
    [InlineData(Melbourne, 145.1775)]
    [InlineData(Vienna, 16.3)]
    public async Task ASyncFromTheLastKnownPositionPutsTheEncodersBackAndTheMountMovesAgain(double latitude, double longitude)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(latitude, longitude, ct);
        var before = await LosePowerWhileDisconnectedAsync(rig, ct);

        await rig.Driver.RestorePositionAsync(MountPositionRestore.LastKnown, ct);

        rig.Driver.PositionLoss.ShouldBeNull();
        rig.Board.Steps.ShouldBe(before);
        (await rig.Driver.GetAxisAngleAsync(TelescopeAxis.Primary, ct)).ShouldNotBeNull();
        await GotoEastAsync(rig, ct);
    }

    [Fact(Timeout = 30_000)]
    public async Task AMountPutBackAtHomeByHandKeepsTheHomeItReads()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(Melbourne, 145.1775, ct);
        await LosePowerWhileDisconnectedAsync(rig, ct);

        await rig.Driver.RestorePositionAsync(MountPositionRestore.AtHome, ct);

        rig.Driver.PositionLoss.ShouldBeNull();
        rig.Board.Steps.ShouldBe((0, 0));
        (await rig.Driver.AtHomeAsync(ct)).ShouldBeTrue();
    }

    [Theory(Timeout = 30_000)]
    [InlineData(Melbourne, 145.1775)]
    [InlineData(Vienna, 16.3)]
    public async Task APlateSolveSyncWhileLostKeepsThePierSideTheMountLastKnew(double latitude, double longitude)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(latitude, longitude, ct);
        var target = await GotoEastAsync(rig, ct);
        await rig.Driver.SetTrackingAsync(false, ct);
        await rig.Driver.DisconnectAsync(ct);
        var before = rig.Board.Steps;
        rig.Board.PowerCycle();
        await rig.Driver.ConnectAsync(ct);

        await ShouldKeepItsHalfInASyncAsync(rig, target.Dec, before, ct);
    }

    /// <summary>
    /// The sync itself is the first to find the power gone. A read of the position does not, and leaves the driver with the home that the board reads now.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData(Melbourne, 145.1775)]
    [InlineData(Vienna, 16.3)]
    public async Task ASyncThatFindsThePowerGoneKeepsThePierSideTheMountLastKnew(double latitude, double longitude)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(latitude, longitude, ct);
        var target = await GotoEastAsync(rig, ct);
        await rig.Driver.SetTrackingAsync(false, ct);
        await rig.Driver.GetDeclinationAsync(ct);
        var before = rig.Board.Steps;
        rig.Board.PowerCycle();
        await rig.Driver.GetDeclinationAsync(ct);
        rig.Driver.PositionLoss.ShouldBeNull("premise: nobody has found it yet");

        await ShouldKeepItsHalfInASyncAsync(rig, target.Dec, before, ct);
    }

    private static async Task ShouldKeepItsHalfInASyncAsync(Rig rig, double dec, (int Ra, int Dec) before, CancellationToken ct)
    {
        // The solve finds the mount half an hour WEST of the meridian, through the pole: an unflipped rig that tracked past the
        // meridian. There the counterweight-down guess is the other half, so only the half the mount last knew is right.
        var lst = await rig.Driver.GetSiderealTimeAsync(ct);
        await rig.Driver.SyncRaDecAsync(CoordinateUtils.ConditionRA(lst - 0.5), dec, ct);

        rig.Driver.PositionLoss.ShouldBeNull("a sync says where the mount is");
        (rig.Board.Steps.Dec / 9024000.0 * 360.0).ShouldBe(before.Dec / 9024000.0 * 360.0, 0.01,
            "the Dec axis in the half it was in, never the counterweight-down guess from the home it read");
    }

    [Fact(Timeout = 30_000)]
    public async Task AMountThatLostPowerWhileConnectedRefusesTheNextGoto()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(Melbourne, 145.1775, ct);
        await GotoEastAsync(rig, ct);
        await rig.Driver.SetTrackingAsync(false, ct);
        await rig.Driver.GetRightAscensionAsync(ct);
        var before = rig.Board.Steps;

        rig.Board.PowerCycle();

        var lst = await rig.Driver.GetSiderealTimeAsync(ct);
        (await Should.ThrowAsync<InvalidOperationException>(async () => await rig.Driver.BeginSlewRaDecAsync(lst, -60.0, ct)))
            .Message.ShouldContain("lost power");
        rig.Board.Steps.ShouldBe((0, 0), "nothing moved off the home it reads");
        var loss = rig.Driver.PositionLoss.ShouldNotBeNull();
        (loss.LastKnown.RaSteps, loss.LastKnown.DecSteps).ShouldBe(before);
    }

    /// <summary>
    /// The driver keeps a goto's target to refine it. A board that was started again reads home, so sending it again would move
    /// the mount by as much as it was off (#2322), with the link dropped or not. Before the first goto of a night only home was written
    /// down, so there is no position that the mount could be said to have lost.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task AGotoUnderWayWhenTheMountLostPowerIsNotSentAgain(bool isLinkLostToo, bool isTheFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(Vienna, 16.3, ct);
        if (!isTheFirst)
        {
            await GotoEastAsync(rig, ct);
        }

        var lst = await rig.Driver.GetSiderealTimeAsync(ct);
        await rig.Driver.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(lst - 3.0), 40.0, ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(3));
        (await rig.Driver.IsSlewingAsync(ct)).ShouldBeTrue("premise: the goto is under way");

        rig.Board.IsUnplugged = isLinkLostToo;
        rig.Board.PowerCycle();
        if (isLinkLostToo)
        {
            await rig.Driver.ConnectAsync(ct);
        }

        (await rig.Driver.IsSlewingAsync(ct)).ShouldBeFalse();
        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        (await rig.Driver.IsSlewingAsync(ct)).ShouldBeFalse();

        (rig.Driver.PositionLoss is null).ShouldBe(isTheFirst);
        var board = ((SkywatcherMountDriverBase<FakeDevice>)rig.Driver).SerialConnection.ShouldBeOfType<FakeSkywatcherSerialDevice>();
        board.Steps.ShouldBe((0, 0), "nothing moved off the home it reads");
    }

    /// <summary>
    /// A goto that was under way when only the connection went is stopped by the next connect. The driver kept its target, and sent the mount there again as soon as
    /// it was asked whether it slews: a person who connects the next evening would see it move off, to where the target was the night before.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AConnectDoesNotGoOnWithAGoto()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(Vienna, 16.3, ct);
        var lst = await rig.Driver.GetSiderealTimeAsync(ct);
        await rig.Driver.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(lst + 1.1), 0.0, ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(3));
        (await rig.Driver.IsSlewingAsync(ct)).ShouldBeTrue("premise: the goto is under way");

        rig.Board.IsUnplugged = true;
        await rig.Driver.ConnectAsync(ct);
        var stoppedAt = rig.Board.Steps;

        (await rig.Driver.IsSlewingAsync(ct)).ShouldBeFalse();
        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        (await rig.Driver.IsSlewingAsync(ct)).ShouldBeFalse();
        rig.Board.Steps.ShouldBe(stoppedAt);
        stoppedAt.ShouldNotBe((0, 0), "premise: it was on its way");
    }

    /// <summary>
    /// A park is a goto to the board's home. One that a new connection or a power loss cut short is no park: a roof that closes on that word would close on the
    /// telescope.
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task AParkThatWasCutShortIsNoPark(bool gotThere, bool isLinkLost, bool isPowerLost)
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(Vienna, 16.3, ct);
        rig.Board.StopsAtTheEndOfAGoto = true;
        await GotoEastAsync(rig, ct);
        await rig.Driver.ParkAsync(ct);
        rig.Clock.Advance(gotThere ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(3));
        // As the node asks it every few seconds. One that was seen elsewhere last and reads home may have lost its power instead, and is asked about.
        (await rig.Driver.IsSlewingAsync(ct)).ShouldBe(!gotThere, "premise");
        await rig.Driver.GetRightAscensionAsync(ct);
        await rig.Driver.GetDeclinationAsync(ct);

        if (isPowerLost)
        {
            rig.Board.PowerCycle();
        }
        rig.Board.IsUnplugged = isLinkLost;
        if (isLinkLost)
        {
            await rig.Driver.ConnectAsync(ct);
        }
        else
        {
            await rig.Driver.GetRightAscensionAsync(ct);
            await rig.Driver.GetDeclinationAsync(ct);
        }

        (rig.Driver.PositionLoss is not null).ShouldBe(isPowerLost, "premise");
        (await rig.Driver.AtParkAsync(ct)).ShouldBe(gotThere);
    }

    [Fact(Timeout = 30_000)]
    public async Task APollAfterAPowerLossWhileConnectedNeverWritesTheHomeItReadsDown()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(Vienna, 16.3, ct);
        await GotoEastAsync(rig, ct);
        await rig.Driver.SetTrackingAsync(false, ct);
        await rig.Driver.GetRightAscensionAsync(ct);
        var before = rig.Board.Steps;

        rig.Board.PowerCycle();
        await rig.Driver.GetRightAscensionAsync(ct);
        await rig.Driver.GetDeclinationAsync(ct);
        await rig.Driver.DisconnectAsync(ct);
        await rig.Driver.ConnectAsync(ct);

        var loss = rig.Driver.PositionLoss.ShouldNotBeNull();
        (loss.LastKnown.RaSteps, loss.LastKnown.DecSteps).ShouldBe(before, "the position from before the cut, not the home after it");
    }

    [Fact(Timeout = 30_000)]
    public async Task AReconnectWithoutAPowerLossIsNotLost()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(Melbourne, 145.1775, ct);
        await GotoEastAsync(rig, ct);
        await rig.Driver.DisconnectAsync(ct);
        await rig.Driver.ConnectAsync(ct);

        rig.Driver.PositionLoss.ShouldBeNull();
    }

    [Fact(Timeout = 30_000)]
    public async Task AMountAtHomeThatLostPowerWhileConnectedIsInitialisedBeforeItsNextGoto()
    {
        // Nothing written down away from home: the board's home is all there is, but no move goes to an axis the board has
        // not initialised (PR #1963 review).
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(Melbourne, 145.1775, ct);
        rig.Board.PowerCycle();
        var before = rig.Board.CommandLogSnapshot.Length;

        await GotoEastAsync(rig, ct);

        rig.Driver.PositionLoss.ShouldBeNull("home is home");
        var sent = rig.Board.CommandLogSnapshot[before..];
        Array.IndexOf(sent, ":F1").ShouldBeGreaterThanOrEqualTo(0);
        Array.IndexOf(sent, ":F1").ShouldBeLessThan(Array.IndexOf(sent, ":J1"), "initialised before the goto started the axis");
        Array.IndexOf(sent, ":F2").ShouldBeLessThan(Array.IndexOf(sent, ":J2"));
    }

    [Fact(Timeout = 30_000)]
    public async Task AMountLeftAtHomeThatLostPowerIsNotLost()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = await ConnectAsync(Melbourne, 145.1775, ct);
        await rig.Driver.DisconnectAsync(ct);
        rig.Board.PowerCycle();
        await rig.Driver.ConnectAsync(ct);

        rig.Driver.PositionLoss.ShouldBeNull("home is home: the encoders reading it are right");
    }
}

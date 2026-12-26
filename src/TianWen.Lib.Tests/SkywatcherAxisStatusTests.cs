using Shouldly;
using System;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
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
/// The axis status (<c>:f</c>) at connect and while connected.
/// <list type="bullet">
/// <item>A connect initialises each axis whose init bit is clear with <c>:F1</c> / <c>:F2</c>, one axis at a time, as
/// GSServer does. It used to send <c>:F3</c>, which a real AZ-GTi (firmware 3.40) answers <c>!0</c>, unknown command, so every
/// connect left both axes uninitialised and logged a warning (#1953). The fake board answers <c>:F3</c> as that mount does.</item>
/// <item>A connected board that gives no status is a fault, never "stopped" (#1956, the SkyWatcher case of #810): the made-up
/// "stopped" ended a slew-wait mid-slew and read a tracking mount as stopped.</item>
/// <item>Nor is one that does not say where an axis stands (<c>:j</c>) where it was last seen (#810): a goto counted from there ends somewhere else.</item>
/// </list>
/// </summary>
[Collection("Skywatcher")]
public class SkywatcherAxisStatusTests(ITestOutputHelper output)
{
    private async Task<(IMountDriver Driver, FakeSkywatcherSerialDevice Board)> ConnectAsync(CancellationToken ct)
    {
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero));
        var sp = new FakeExternal(output, clock).BuildServiceProvider();
        var device = new FakeDevice(DeviceType.Mount, 1, new NameValueCollection
        {
            { "latitude", "-37.8769444" },
            { "longitude", "145.1775" },
            { "port", "SkyWatcher" },
        });
        var driver = new Mount(device, sp).Driver;
        await driver.ConnectAsync(ct);
        var board = ((SkywatcherMountDriverBase<FakeDevice>)driver).SerialConnection.ShouldBeOfType<FakeSkywatcherSerialDevice>();
        return (driver, board);
    }

    [Fact(Timeout = 30_000)]
    public async Task AConnectInitialisesEachAxisOnItsOwnAndNeverAddressesBoth()
    {
        var (_, board) = await ConnectAsync(TestContext.Current.CancellationToken);

        var log = board.CommandLogSnapshot;
        log.ShouldNotContain(":F3");
        log.Count(c => c == ":F1").ShouldBe(1);
        log.Count(c => c == ":F2").ShouldBe(1);

        // Each :F is sent only after :f has said the axis is not initialised.
        Array.IndexOf(log, ":f1").ShouldBeLessThan(Array.IndexOf(log, ":F1"));
        Array.IndexOf(log, ":f2").ShouldBeLessThan(Array.IndexOf(log, ":F2"));
    }

    [Fact(Timeout = 30_000)]
    public async Task ASlewWhoseStatusGetsNoReplyThrowsInsteadOfReadingStopped()
    {
        var ct = TestContext.Current.CancellationToken;
        var (driver, board) = await ConnectAsync(ct);
        var lst = await driver.GetSiderealTimeAsync(ct);
        await driver.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(lst + 1.0), -60.0, ct);
        (await driver.IsSlewingAsync(ct)).ShouldBeTrue();

        board.InjectCommandFault('f', '1', occurrences: 3, response: null);

        await Should.ThrowAsync<IOException>(async () => await driver.IsSlewingAsync(ct));
        (await driver.IsSlewingAsync(ct)).ShouldBeTrue("the slew goes on, and the next answered read says so");
    }

    [Fact(Timeout = 30_000)]
    public async Task ATrackingMountWhoseStatusGetsAnUnparseableReplyThrowsInsteadOfReadingStopped()
    {
        var ct = TestContext.Current.CancellationToken;
        var (driver, board) = await ConnectAsync(ct);
        await driver.SetTrackingAsync(true, ct);
        (await driver.IsTrackingAsync(ct)).ShouldBeTrue();

        board.InjectCommandFault('f', '1', occurrences: 1, response: "!0\r");

        await Should.ThrowAsync<IOException>(async () => await driver.IsTrackingAsync(ct));
        (await driver.IsTrackingAsync(ct)).ShouldBeTrue();
    }

    /// <param name="times">How often: a question that is not answered is asked three times, and one that is refused once.</param>
    [Theory(Timeout = 30_000)]
    [InlineData(null, 3)]
    [InlineData("!0\r", 1)]
    public async Task AMountThatDoesNotSayWhereItStandsThrowsInsteadOfReadingWhereItWas(string? reply, int times)
    {
        var ct = TestContext.Current.CancellationToken;
        var (driver, board) = await ConnectAsync(ct);
        board.InjectCommandFault('j', '1', occurrences: times, response: reply);

        await Should.ThrowAsync<IOException>(async () => await driver.GetRightAscensionAsync(ct));

        double.IsFinite(await driver.GetRightAscensionAsync(ct)).ShouldBeTrue("asked again, it answers");
    }

    /// <summary>
    /// The driver asks where the axes stand all through a goto, and a last time at its end, before it has the mount track. With that last reply lost the goto was over
    /// all the same, and a board that does not track by itself stood still from then on. So each of the replies is lost once here, and for good.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AGotoEndsWithTheMountTrackingWhicheverReplyIsLost()
    {
        var ct = TestContext.Current.CancellationToken;

        var replies = await GotoAsync(lost: null);
        replies.ShouldBeGreaterThan(2, "premise");
        for (var lost = 0; lost < replies; lost++)
        {
            await GotoAsync(lost);
        }

        async Task<int> GotoAsync(int? lost)
        {
            var (driver, board) = await ConnectAsync(ct);
            board.StopsAtTheEndOfAGoto = true;
            var lst = await driver.GetSiderealTimeAsync(ct);
            await driver.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(lst + 1.0), -60.0, ct);
            var before = board.CommandLogSnapshot.Length;
            if (lost is { } nth)
            {
                board.InjectCommandFault('j', '1', occurrences: 3, response: null, skipFirstMatches: nth);
            }

            (await driver.WaitForSlewCompleteAsync(ct)).ShouldBeTrue();

            (await driver.IsTrackingAsync(ct)).ShouldBeTrue($"with reply {lost} lost");
            return board.CommandLogSnapshot[before..].Count(static command => command == ":j1");
        }
    }

    /// <summary>
    /// A park whose goto the board does not take, however often it is sent, read as parked, and whoever asked was never told: the mount stood where it was. It is given
    /// again, from wherever the first one got the axes to.
    /// </summary>
    /// <param name="command">The command of the goto that is not answered.</param>
    /// <param name="axis">The axis it is for. With the second one, the first is on its way by then.</param>
    [Theory(Timeout = 60_000)]
    [InlineData('G', '1')]
    [InlineData('H', '1')]
    [InlineData('M', '1')]
    [InlineData('J', '1')]
    [InlineData('J', '2')]
    public async Task AParkWhoseGotoIsNotTakenThrowsAndCanBeGivenAgain(char command, char axis)
    {
        var ct = TestContext.Current.CancellationToken;
        var (driver, board) = await ConnectAsync(ct);
        board.StopsAtTheEndOfAGoto = true;
        var lst = await driver.GetSiderealTimeAsync(ct);
        await driver.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(lst + 3.0), -30.0, ct);
        (await driver.WaitForSlewCompleteAsync(ct)).ShouldBeTrue();
        board.InjectCommandFault(command, axis, occurrences: 3, response: null);

        await Should.ThrowAsync<SkywatcherDriverException>(async () => await driver.ParkAsync(ct));

        (await driver.AtParkAsync(ct)).ShouldBeFalse();
        // Time for an axis that did set off to get part of the way.
        await driver.TimeProvider.SleepAsync(TimeSpan.FromSeconds(2), ct);

        await driver.ParkAsync(ct);

        (await driver.WaitForSlewCompleteAsync(ct)).ShouldBeTrue();
        (await driver.AtParkAsync(ct)).ShouldBeTrue();
        board.Steps.ShouldBe((0, 0));
    }

    [Fact(Timeout = 30_000)]
    public async Task AReconnectStopsAGotoStillRunningBeforeItReadsThePosition()
    {
        var ct = TestContext.Current.CancellationToken;
        var (driver, board) = await ConnectAsync(ct);
        var lst = await driver.GetSiderealTimeAsync(ct);
        await driver.BeginSlewRaDecAsync(CoordinateUtils.ConditionRA(lst + 1.0), -60.0, ct);
        board.RaMotion.Running.ShouldBeTrue();

        await driver.DisconnectAsync(ct);
        board.RaMotion.Running.ShouldBeTrue("a disconnect leaves the mount where it is, still slewing");
        var before = board.CommandLogSnapshot.Length;

        await driver.ConnectAsync(ct);

        board.RaMotion.Running.ShouldBeFalse();
        var sent = board.CommandLogSnapshot[before..];
        Array.IndexOf(sent, ":K1").ShouldBeGreaterThanOrEqualTo(0);
        Array.IndexOf(sent, ":K1").ShouldBeLessThan(Array.IndexOf(sent, ":j1"), "stopped before its position is read");
    }

    [Fact(Timeout = 30_000)]
    public async Task AReconnectLeavesATrackingMountTracking()
    {
        var ct = TestContext.Current.CancellationToken;
        var (driver, board) = await ConnectAsync(ct);
        await driver.SetTrackingAsync(true, ct);

        await driver.DisconnectAsync(ct);
        var before = board.CommandLogSnapshot.Length;
        await driver.ConnectAsync(ct);

        var sent = board.CommandLogSnapshot[before..];
        sent.ShouldNotContain(":K1");
        sent.ShouldNotContain(":F1", "the axes were initialised by the first connect");
        (await driver.IsTrackingAsync(ct)).ShouldBeTrue();
    }

    [Fact(Timeout = 30_000)]
    public async Task ADeviceConnectedOnAnotherClockGetsAFreshBoard()
    {
        // A test class that keeps its device in a static field connects it once per test, each on a clock of its own. The
        // board must not carry over: on the previous test's stopped clock its motors never move again (NodeGuidingTests).
        var ct = TestContext.Current.CancellationToken;
        var device = new FakeDevice(DeviceType.Mount, 1, new NameValueCollection
        {
            { "latitude", "-37.8769444" },
            { "longitude", "145.1775" },
            { "port", "SkyWatcher" },
        });

        async Task<FakeSkywatcherSerialDevice> ConnectOnItsOwnClockAsync()
        {
            var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero));
            var driver = new Mount(device, new FakeExternal(output, clock).BuildServiceProvider()).Driver;
            await driver.ConnectAsync(ct);
            var board = ((SkywatcherMountDriverBase<FakeDevice>)driver).SerialConnection.ShouldBeOfType<FakeSkywatcherSerialDevice>();
            await driver.DisconnectAsync(ct);
            return board;
        }

        var first = await ConnectOnItsOwnClockAsync();
        var second = await ConnectOnItsOwnClockAsync();

        second.ShouldNotBeSameAs(first);
    }
}

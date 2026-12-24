using Microsoft.Extensions.Logging;
using Shouldly;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.QHYCCD;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="QHYSerialControlledFilterWheelDriver"/> and its probe against an in-memory QHYCFW3 (<see cref="FakeCfw3SerialDevice"/>), which names its
/// slots in one hexadecimal character, answers a turn only on arrival, and hears nothing while it looks for its first slot.
/// </summary>
[Collection("Device")]
public class QHYSerialFilterWheelDriverTests(ITestOutputHelper output)
{
    /// <summary>A QHYDevice that connects to an in-memory fake instead of a real COM port.</summary>
    private sealed record TestCfw3Device(Uri DeviceUri, ISerialConnection Conn) : QHYDevice(DeviceUri)
    {
        public override ValueTask<ISerialConnection?> ConnectSerialDeviceAsync(
            IExternal external, ILogger logger, ITimeProvider timeProvider,
            int baud = 9600, Encoding? encoding = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<ISerialConnection?>(Conn);
    }

    private static readonly Uri DeviceUri = new("filterwheel://QHYDevice/QHYCFW3_COM9?port=serial:COM9&filter1=L&filter2=R&offset2=20#QHYCFW3 on COM9");

    private QHYSerialControlledFilterWheelDriver CreateDriver(ISerialConnection conn)
    {
        var sp = new FakeExternal(output).BuildServiceProvider();
        new TestCfw3Device(DeviceUri, conn).TryInstantiateDriver<IFilterWheelDriver>(sp, out var driver).ShouldBeTrue();
        return driver.ShouldBeOfType<QHYSerialControlledFilterWheelDriver>();
    }

    private async Task<QHYSerialControlledFilterWheelDriver> ConnectAsync(ISerialConnection conn, CancellationToken cancellationToken)
    {
        var driver = CreateDriver(conn);
        await driver.ConnectAsync(cancellationToken);
        driver.Connected.ShouldBeTrue();
        return driver;
    }

    [Theory(Timeout = 30_000)]
    [InlineData("5", 5)]
    [InlineData("7", 7)]
    [InlineData("A", 10)]
    [InlineData("F", 16)]
    public async Task AWheelHasTheSlotsItSaysItHas(string answered, int slots)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var driver = await ConnectAsync(new FakeCfw3SerialDevice { SlotCount = answered }, ct);

        driver.Filters.Count.ShouldBe(slots);
        driver.Filters[1].ShouldBe(new InstalledFilter("R", 20));
    }

    [Fact(Timeout = 30_000)]
    public async Task EveryOfSixteenSlotsIsOneCharacterOnTheWire()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeCfw3SerialDevice(slots: 16) { Slot = 15 };
        await using var driver = await ConnectAsync(conn, ct);
        (await driver.GetPositionAsync(ct)).ShouldBe(15);
        conn.Written.Clear();

        foreach (var slot in Enumerable.Range(0, 16))
        {
            await driver.BeginMoveAsync(slot, ct);
            conn.Arrive();
            await driver.Turn;
            (await driver.GetPositionAsync(ct)).ShouldBe(slot);
        }

        string.Concat(conn.Written.Where(w => w != "NOW")).ShouldBe("0123456789ABCDEF");
    }

    [Fact(Timeout = 30_000)]
    public async Task AWheelThatTurnsSaysSoAndIsNotAskedUntilItHasArrived()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeCfw3SerialDevice();
        await using var driver = await ConnectAsync(conn, ct);
        conn.Written.Clear();

        await driver.BeginMoveAsync(3, ct);

        (await driver.GetPositionAsync(ct)).ShouldBe(-1);
        (await driver.GetPositionAsync(ct)).ShouldBe(-1);
        conn.Written.ShouldBe(["3"]);

        conn.Arrive();
        await driver.Turn;
        (await driver.GetPositionAsync(ct)).ShouldBe(3);
        conn.Written.ShouldBe(["3", "NOW"]);
    }

    [Fact(Timeout = 30_000)]
    public async Task AWheelWhoseArrivalGotLostIsAskedWhereItStands()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeCfw3SerialDevice();
        await using var driver = await ConnectAsync(conn, ct);

        await driver.BeginMoveAsync(4, ct);
        conn.LoseTheArrival();
        await driver.Turn;

        (await driver.GetPositionAsync(ct)).ShouldBe(4);
    }

    [Fact(Timeout = 30_000)]
    public async Task AnEarlierTurnsArrivalDoesNotEndThisOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeCfw3SerialDevice();
        await using var driver = await ConnectAsync(conn, ct);

        await driver.BeginMoveAsync(5, ct);
        conn.NameAnEarlierSlot(2);

        driver.Turn.IsCompleted.ShouldBeFalse();
        (await driver.GetPositionAsync(ct)).ShouldBe(-1);

        conn.Arrive();
        await driver.Turn;
        (await driver.GetPositionAsync(ct)).ShouldBe(5);
    }

    [Fact(Timeout = 30_000)]
    public async Task ASecondTurnWaitsForTheFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeCfw3SerialDevice();
        await using var driver = await ConnectAsync(conn, ct);
        conn.Written.Clear();

        await driver.BeginMoveAsync(1, ct);
        var second = driver.BeginMoveAsync(2, ct);

        second.IsCompleted.ShouldBeFalse();
        conn.Written.ShouldBe(["1"]);
        (await driver.GetPositionAsync(ct)).ShouldBe(-1, "and nobody waits for the port meanwhile");

        conn.Arrive();
        await second;
        conn.Written.ShouldBe(["1", "2"]);
        conn.Arrive();
        await driver.Turn;
        (await driver.GetPositionAsync(ct)).ShouldBe(2);
    }

    [Fact(Timeout = 30_000)]
    public async Task AWheelThatDoesNotAnswerFaultsTheReadAndIsNotTurning()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeCfw3SerialDevice();
        await using var driver = await ConnectAsync(conn, ct);

        conn.Silent = true;
        (await Should.ThrowAsync<IOException>(async () => await driver.GetPositionAsync(ct))).Message.ShouldContain("no valid reply");

        (conn.Silent, conn.TakesNoWrites) = (false, true);
        await Should.ThrowAsync<IOException>(async () => await driver.GetPositionAsync(ct));
        await Should.ThrowAsync<IOException>(async () => await driver.BeginMoveAsync(1, ct));

        conn.TakesNoWrites = false;
        (await driver.GetPositionAsync(ct)).ShouldBe(0, "a turn that was not taken is not under way");
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWheelJustSwitchedOnIsConnectedOnceItListens(bool namesItsSlotLate)
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeCfw3SerialDevice { UnheardWrites = 9, NamesItsSlotLate = namesItsSlotLate };

        await using var driver = await ConnectAsync(conn, ct);

        driver.Filters.Count.ShouldBe(7, "the slot it names once it has found it is not taken for the count");
        (await driver.GetPositionAsync(ct)).ShouldBe(0);
    }

    [Theory(Timeout = 30_000)]
    [InlineData("0")]
    [InlineData("?")]
    public async Task AWheelThatDoesNotSayHowManySlotsItHasIsNotConnected(string answered)
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeCfw3SerialDevice { SlotCount = answered };
        await using var driver = CreateDriver(conn);

        (await Should.ThrowAsync<InvalidOperationException>(async () => await driver.ConnectAsync(ct))).Message.ShouldContain("how many slots it has");

        driver.Connected.ShouldBeFalse();
        conn.IsOpen.ShouldBeFalse();
    }

    [Fact(Timeout = 30_000)]
    public async Task AWheelInItsOtherModeSaysWhereTheButtonIs()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeCfw3SerialDevice { Silent = true };
        await using var driver = CreateDriver(conn);

        (await Should.ThrowAsync<InvalidOperationException>(async () => await driver.ConnectAsync(ct))).Message.ShouldContain("the button inside its case");

        conn.Written.Count.ShouldBe(QHYSerialControlledFilterWheelDriver.FirmwareAsks);
        conn.IsOpen.ShouldBeFalse();
    }

    [Theory(Timeout = 30_000)]
    [InlineData(-1)]
    [InlineData(7)]
    public async Task ASlotTheWheelDoesNotHaveIsRefusedAndNotSent(int slot)
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeCfw3SerialDevice();
        await using var driver = await ConnectAsync(conn, ct);
        conn.Written.Clear();

        await Should.ThrowAsync<ArgumentOutOfRangeException>(async () => await driver.BeginMoveAsync(slot, ct));

        conn.Written.ShouldBeEmpty();
    }

    /// <summary>The port answers a cancel as it does a reply that did not come, so the driver has to tell the two apart.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancelledCallIsCancelledAndNotAFault(bool inTheWrite)
    {
        var conn = new FakeCfw3SerialDevice();
        await using var driver = await ConnectAsync(conn, TestContext.Current.CancellationToken);
        using var cancelled = new CancellationTokenSource();
        if (inTheWrite)
        {
            conn.Writing = cancelled.Cancel;
        }
        else
        {
            conn.Reading = cancelled.Cancel;
        }

        await Should.ThrowAsync<OperationCanceledException>(async () => await driver.GetPositionAsync(cancelled.Token));
    }

    [Fact(Timeout = 30_000)]
    public async Task ATurnCancelledInItsWriteIsCancelledAndNotAFault()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeCfw3SerialDevice();
        await using var driver = await ConnectAsync(conn, ct);
        using var cancelled = new CancellationTokenSource();
        conn.Writing = cancelled.Cancel;

        await Should.ThrowAsync<OperationCanceledException>(async () => await driver.BeginMoveAsync(1, cancelled.Token));

        (await driver.GetPositionAsync(ct)).ShouldBe(0, "a turn that was not sent is not under way");
    }

    [Fact(Timeout = 30_000)]
    public async Task ADisconnectEndsTheWaitForAnArrival()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeCfw3SerialDevice();
        await using var driver = await ConnectAsync(conn, ct);
        await driver.BeginMoveAsync(3, ct);
        var turn = driver.Turn;

        await driver.DisconnectAsync(ct);

        await turn;
        conn.IsOpen.ShouldBeFalse();
        (await driver.GetPositionAsync(ct)).ShouldBe(-1);
        await Should.ThrowAsync<QHYDriverException>(async () => await driver.BeginMoveAsync(1, ct));
    }

    [Fact(Timeout = 30_000)]
    public async Task TheProbeFindsAWheelAndLeavesThePortAsItWas()
    {
        var conn = new FakeCfw3SerialDevice(slots: 9);

        var match = await new QhyCfw3SerialProbe().ProbeAsync("serial:COM5", conn, TestContext.Current.CancellationToken);

        var uri = match.ShouldNotBeNull().DeviceUri;
        uri.QueryValue(DeviceQueryKey.Port).ShouldBe("serial:COM5");
        new QHYDevice(uri).DisplayName.ShouldBe("QHYCFW3 9-Slot (FW 20181114) on COM5");
        conn.ReplyTimeout.ShouldBe(ISerialConnection.DefaultReplyTimeout, "the other probes read over the same connection");
    }

    [Theory(Timeout = 30_000)]
    [InlineData("OnStep!!")]
    [InlineData("20130512")]
    public async Task TheProbeTakesNothingElseForAWheel(string answered)
        => (await new QhyCfw3SerialProbe().ProbeAsync("serial:COM5", new FakeCfw3SerialDevice { Firmware = answered }, TestContext.Current.CancellationToken)).ShouldBeNull();
}

using Microsoft.Extensions.Logging;
using Shouldly;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.QHYCCD;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="QHYFocuserDriver"/> and its probe against an in-memory QFOC (<see cref="FakeQfocSerialDevice"/>) that has the traits a real one was
/// seen to have: a handshake with numbers in it, replies that come one command late, a garbled second telemetry reply, and ten seconds without
/// telemetry after a move.
/// </summary>
[Collection("Device")]
public class QHYFocuserDriverTests(ITestOutputHelper output)
{
    /// <summary>A QHYDevice that connects to an in-memory fake instead of a real COM port.</summary>
    private sealed record TestQfocDevice(Uri DeviceUri, ISerialConnection Conn) : QHYDevice(DeviceUri)
    {
        public override ValueTask<ISerialConnection?> ConnectSerialDeviceAsync(
            IExternal external, ILogger logger, ITimeProvider timeProvider,
            int baud = 9600, Encoding? encoding = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<ISerialConnection?>(Conn);
    }

    /// <summary>Keeps every line of <see cref="LogLevel.Warning"/> and above.</summary>
    private sealed class Warnings : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Lines.Enqueue(formatter(state, exception));
            }
        }
    }

    private static readonly Uri DeviceUri = new("focuser://QHYDevice/QFOC_COM9?port=serial:COM9#QFOC (FW 20231207, Board 208) on COM9");

    private readonly Warnings _warnings = new();
    private readonly FakeTimeProviderWrapper _clock = new();

    private IFocuserDriver CreateDriver(ISerialConnection conn)
    {
        var sp = new FakeExternal(output, _clock).BuildServiceProvider(_warnings, LogLevel.Warning);
        new TestQfocDevice(DeviceUri, conn).TryInstantiateDriver<IFocuserDriver>(sp, out var driver).ShouldBeTrue();
        return driver.ShouldNotBeNull();
    }

    private async Task<IFocuserDriver> ConnectAsync(ISerialConnection conn, CancellationToken cancellationToken)
    {
        var driver = CreateDriver(conn);
        await driver.ConnectAsync(cancellationToken);
        driver.Connected.ShouldBeTrue();
        return driver;
    }

    public static TheoryData<QfocLink> Links => [.. Enum.GetValues<QfocLink>()];

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Links))]
    public async Task TheHandshakeOfARealFocuserIsRead(QfocLink link)
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeQfocSerialDevice(link);
        await using var driver = await ConnectAsync(conn, ct);

        driver.DriverInfo.ShouldBe("QHY QFOC Focuser Driver (FW 20231207, Board 208)");
        (await driver.GetPositionAsync(ct)).ShouldBe(-559);
        conn.Commands.ShouldBe(["""{"cmd_id":1}""", """{"cmd_id":13,"speed":0}""", """{"cmd_id":5}""", """{"cmd_id":4}""", """{"cmd_id":5}"""],
            "each asked once: nothing the focuser said was missed");
        _warnings.Lines.ShouldBeEmpty();
    }

    /// <summary>The chip's id is raw bytes, so in about one focuser of a hundred it holds the brace that ends a reply; and what a firmware writes as a text is as good.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData("""{"idx":1,"id":"@\u0019S}8HP\u0006TH2A","version":20231207,"bv":108}""", "FW 20231207, Board 108")]
    [InlineData("""{"idx":1,"id":"}}","version":20231207,"bv":108}""", "FW 20231207, Board 108")]
    [InlineData("""{"idx":1,"version":"20240828","bv":"2.0"}""", "FW 20240828, Board 2.0")]
    [InlineData("""{"idx":1,"version":20231207}""", "FW 20231207, Board ???")]
    public async Task AnyHandshakeWithAFirmwareInItIsRead(string identity, string said)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var driver = await ConnectAsync(new FakeQfocSerialDevice(QfocLink.Lags) { Identity = identity }, ct);

        driver.DriverInfo.ShouldNotBeNull().ShouldContain(said);
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Links))]
    public async Task EveryReadIsOfNowAndNotOfTheOneBefore(QfocLink link)
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeQfocSerialDevice(link) { GarblesTelemetry = true };
        await using var driver = await ConnectAsync(conn, ct);

        foreach (var position in new[] { 0, 441, 1_441, 1_440 })
        {
            conn.Position = position;
            (await driver.GetPositionAsync(ct)).ShouldBe(position);
        }

        // A position that changed is a movement, after which the last temperature stands for a while.
        _clock.Advance(QHYFocuserDriver.TelemetryRests);
        foreach (var milliC in new[] { 4_500, -11_300, 0 })
        {
            // The second and third are asked while the focuser is still quiet after the one before, and so is the position.
            conn.ProbeMilliC = milliC;
            (await driver.GetTemperatureAsync(ct)).ShouldBe(milliC / 1000.0);
            _clock.Advance(QHYFocuserDriver.TelemetryStands);
        }

        conn.Position = -20;
        (await driver.GetPositionAsync(ct)).ShouldBe(-20);
        conn.Position = -21;
        (await driver.GetPositionAsync(ct)).ShouldBe(-21);
        conn.ReplyTimeout.ShouldBe(ISerialConnection.DefaultReplyTimeout, "an exchange's own wait is not left on the port");
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Links))]
    public async Task AMoveIsUnderWayUntilTheFocuserIsThere(QfocLink link)
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeQfocSerialDevice(link);
        await using var driver = await ConnectAsync(conn, ct);
        (await driver.GetIsMovingAsync(ct)).ShouldBeFalse();

        await driver.BeginMoveAsync(-2_000, ct);

        conn.Target.ShouldBe(-2_000);
        conn.Commands[^1].ShouldBe("""{"cmd_id":6,"tar":-2000}""");
        (await driver.GetIsMovingAsync(ct)).ShouldBeTrue("not yet a step on the way is under way all the same");

        // Slower than ten seconds a look, and each look further on.
        foreach (var position in new[] { -900, -1_400, -1_999 })
        {
            conn.Position = position;
            _clock.Advance(TimeSpan.FromSeconds(15));
            (await driver.GetIsMovingAsync(ct)).ShouldBeTrue();
        }

        conn.Position = -2_000;
        (await driver.GetIsMovingAsync(ct)).ShouldBeFalse();
        (await driver.GetPositionAsync(ct)).ShouldBe(-2_000);
        _warnings.Lines.ShouldBeEmpty();
    }

    [Fact(Timeout = 30_000)]
    public async Task AMoveThatStopsShortIsOverOnceTheFocuserStandsStillAndTheLogSaysWhere()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeQfocSerialDevice();
        await using var driver = await ConnectAsync(conn, ct);

        await driver.BeginMoveAsync(1_000, ct);
        conn.Position = 995;
        (await driver.GetIsMovingAsync(ct)).ShouldBeTrue();
        _clock.Advance(QHYFocuserDriver.StandsStillAfter - TimeSpan.FromSeconds(1));
        (await driver.GetIsMovingAsync(ct)).ShouldBeTrue();
        _clock.Advance(TimeSpan.FromSeconds(1));

        (await driver.GetIsMovingAsync(ct)).ShouldBeFalse();
        (await driver.GetPositionAsync(ct)).ShouldBe(995);
        _warnings.Lines.ShouldHaveSingleItem().ShouldContain("stands at 995 and was sent to 1000");
    }

    [Fact(Timeout = 30_000)]
    public async Task AFocuserThatDoesNotAnswerFaultsTheReadAndIsNotAtRest()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeQfocSerialDevice();
        await using var driver = await ConnectAsync(conn, ct);
        await driver.BeginMoveAsync(1_000, ct);

        conn.Silent = true;
        (await Should.ThrowAsync<IOException>(async () => await driver.GetIsMovingAsync(ct))).Message.ShouldContain("no valid reply");
        await Should.ThrowAsync<IOException>(async () => await driver.GetPositionAsync(ct));
        await Should.ThrowAsync<IOException>(async () => await driver.BeginMoveAsync(1_100, ct));
        await Should.ThrowAsync<IOException>(async () => await driver.BeginHaltAsync(ct));

        (conn.Silent, conn.TakesNoWrites) = (false, true);
        await Should.ThrowAsync<IOException>(async () => await driver.GetIsMovingAsync(ct));
        await Should.ThrowAsync<IOException>(async () => await driver.GetPositionAsync(ct));
    }

    [Fact(Timeout = 30_000)]
    public async Task AFocuserThatNeverMovedStillFaultsATemperatureItDoesNotAnswer()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeQfocSerialDevice();
        await using var driver = await ConnectAsync(conn, ct);
        (await driver.GetTemperatureAsync(ct)).ShouldBe(8.2);

        conn.TelemetryMuted = true;
        _clock.Advance(QHYFocuserDriver.TelemetryStands);

        await Should.ThrowAsync<IOException>(async () => await driver.GetTemperatureAsync(ct));
        (await driver.GetPositionAsync(ct)).ShouldBe(-559, "and the next question is answered");
    }

    [Fact(Timeout = 30_000)]
    public async Task ADisconnectedFocuserHasNoPositionDoesNotMoveAndHasNoTemperature()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeQfocSerialDevice();
        await using var driver = await ConnectAsync(conn, ct);
        await driver.BeginMoveAsync(1_000, ct);
        await driver.DisconnectAsync(ct);

        conn.IsOpen.ShouldBeFalse();
        (await driver.GetPositionAsync(ct)).ShouldBe(FocuserPositions.None);
        (await driver.GetIsMovingAsync(ct)).ShouldBeFalse();
        (await driver.GetTemperatureAsync(ct)).ShouldBe(double.NaN);
        await Should.ThrowAsync<QHYDriverException>(async () => await driver.BeginMoveAsync(0, ct));
    }

    [Fact(Timeout = 30_000)]
    public async Task ALostReplyIsAskedAgainByTheResilienceLayer()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeQfocSerialDevice();
        await using var driver = await ConnectAsync(conn, ct);
        await driver.BeginMoveAsync(1_000, ct);
        conn.Commands.Clear();

        conn.RepliesToLose = 1;
        var moving = await ResilientCall.InvokeAsync(driver, driver.GetIsMovingAsync, ResilientCallOptions.IdempotentRead, ct);

        moving.ShouldBeTrue("the one lost reply was asked for again, and the focuser is still under way");
        conn.Commands.ShouldBe(["""{"cmd_id":5}""", """{"cmd_id":5}"""]);
    }

    [Fact(Timeout = 30_000)]
    public async Task AMoveWhoseAcknowledgementWasLostIsFollowedAllTheSame()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeQfocSerialDevice();
        await using var driver = await ConnectAsync(conn, ct);

        conn.RepliesToLose = 1;
        await Should.ThrowAsync<IOException>(async () => await driver.BeginMoveAsync(1_000, ct));

        conn.Target.ShouldBe(1_000, "the focuser took the move");
        (await driver.GetIsMovingAsync(ct)).ShouldBeTrue();
        conn.Position = 1_000;
        (await driver.GetIsMovingAsync(ct)).ShouldBeFalse();
    }

    [Fact(Timeout = 30_000)]
    public async Task AHaltEndsTheMoveOnlyOnceTheFocuserHasSaidSo()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeQfocSerialDevice();
        await using var driver = await ConnectAsync(conn, ct);
        await driver.BeginMoveAsync(1_000, ct);

        conn.RepliesToLose = 1;
        await Should.ThrowAsync<IOException>(async () => await driver.BeginHaltAsync(ct));
        (await driver.GetIsMovingAsync(ct)).ShouldBeTrue();

        await driver.BeginHaltAsync(ct);

        conn.Commands[^1].ShouldBe("""{"cmd_id":3}""");
        (await driver.GetIsMovingAsync(ct)).ShouldBeFalse();
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Links))]
    public async Task AHaltAnsweredWithAPositionIsAnswered(QfocLink link)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var driver = await ConnectAsync(new FakeQfocSerialDevice(link) { AnswersAStopWithAPosition = true }, ct);
        await driver.BeginMoveAsync(1_000, ct);
        (await driver.GetIsMovingAsync(ct)).ShouldBeTrue();

        await driver.BeginHaltAsync(ct);

        (await driver.GetIsMovingAsync(ct)).ShouldBeFalse();
    }

    [Fact(Timeout = 30_000)]
    public async Task WithNoProbeThereIsNoTemperatureAndTheChipsIsNotTakenForIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeQfocSerialDevice { ProbeMilliC = -105_846 };
        await using var driver = await ConnectAsync(conn, ct);

        (await driver.GetTemperatureAsync(ct)).ShouldBe(double.NaN);

        conn.ProbeMilliC = -20_340;
        _clock.Advance(QHYFocuserDriver.TelemetryStands);
        (await driver.GetTemperatureAsync(ct)).ShouldBe(-20.3, "one that is plugged in later is read");
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Links))]
    public async Task TheGarbledTelemetryIsNoReadingEvenWhereItCanBeRead(QfocLink link)
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeQfocSerialDevice(link) { GarblesTelemetry = true, Garbled = FakeQfocSerialDevice.GarbledYetReadable };
        await using var driver = await ConnectAsync(conn, ct);

        _clock.Advance(QHYFocuserDriver.TelemetryStands);
        conn.ProbeMilliC = 7_000;
        (await driver.GetTemperatureAsync(ct)).ShouldBe(7.0);
        (await driver.GetPositionAsync(ct)).ShouldBe(-559);
    }

    [Fact(Timeout = 30_000)]
    public async Task ATemperatureAskedTwiceWithinASecondIsReadOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeQfocSerialDevice();
        await using var driver = await ConnectAsync(conn, ct);
        _clock.Advance(QHYFocuserDriver.TelemetryStands);
        conn.Commands.Clear();

        (await driver.GetTemperatureAsync(ct)).ShouldBe(8.2);
        conn.ProbeMilliC = 7_000;
        (await driver.GetTemperatureAsync(ct)).ShouldBe(8.2);
        conn.Commands.ShouldBe(["""{"cmd_id":4}"""]);

        _clock.Advance(QHYFocuserDriver.TelemetryStands);
        (await driver.GetTemperatureAsync(ct)).ShouldBe(7.0);
    }

    [Fact(Timeout = 30_000)]
    public async Task TheLastTemperatureStandsWhileTheFocuserKeepsQuietAfterAMove()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeQfocSerialDevice();
        await using var driver = await ConnectAsync(conn, ct);

        await driver.BeginMoveAsync(1_000, ct);
        (conn.TelemetryMuted, conn.ProbeMilliC) = (true, 7_000);
        (await driver.GetTemperatureAsync(ct)).ShouldBe(8.2);

        _clock.Advance(TimeSpan.FromSeconds(8));
        conn.Position = 1_000;
        (await driver.GetIsMovingAsync(ct)).ShouldBeFalse();
        _clock.Advance(QHYFocuserDriver.TelemetryRests - TimeSpan.FromSeconds(1));
        (await driver.GetTemperatureAsync(ct)).ShouldBe(8.2);

        conn.TelemetryMuted = false;
        _clock.Advance(TimeSpan.FromSeconds(1));
        (await driver.GetTemperatureAsync(ct)).ShouldBe(7.0);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(1_000_001)]
    [InlineData(-1_000_001)]
    public async Task AMovePastTheCountersRangeIsRefusedAndNotSent(int position)
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeQfocSerialDevice();
        await using var driver = await ConnectAsync(conn, ct);

        await Should.ThrowAsync<ArgumentOutOfRangeException>(async () => await driver.BeginMoveAsync(position, ct));

        conn.Target.ShouldBeNull();
        (await driver.GetIsMovingAsync(ct)).ShouldBeFalse();
    }

    [Fact(Timeout = 30_000)]
    public async Task APositionThatChangedWithNoMoveIsSaidOnceInTheLog()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeQfocSerialDevice();
        await using var driver = await ConnectAsync(conn, ct);
        _clock.Advance(TimeSpan.FromMinutes(1));

        conn.Position = 0;
        (await driver.GetPositionAsync(ct)).ShouldBe(0);
        _clock.Advance(TimeSpan.FromSeconds(2));
        conn.Position = 50;
        (await driver.GetPositionAsync(ct)).ShouldBe(50);

        _warnings.Lines.ShouldHaveSingleItem().ShouldContain("reads 0 and read -559 before");
    }

    [Fact(Timeout = 30_000)]
    public async Task AConnectWithNoAnswerFailsAndClosesThePort()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new FakeQfocSerialDevice { Silent = true };
        await using var driver = CreateDriver(conn);

        (await Should.ThrowAsync<InvalidOperationException>(async () => await driver.ConnectAsync(ct))).Message.ShouldContain("the handshake of a QFOC");

        driver.Connected.ShouldBeFalse();
        conn.IsOpen.ShouldBeFalse();
    }

    /// <summary>The port answers a cancel as it does a reply that did not come, so the driver has to tell the two apart.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData("before it began")]
    [InlineData("in its write")]
    [InlineData("in its read")]
    public async Task ACancelledCallIsCancelledAndNotAFault(string when)
    {
        var conn = new FakeQfocSerialDevice();
        await using var driver = await ConnectAsync(conn, TestContext.Current.CancellationToken);
        using var cancelled = new CancellationTokenSource();
        switch (when)
        {
            case "in its write":
                conn.Writing = cancelled.Cancel;
                break;
            case "in its read":
                conn.Reading = cancelled.Cancel;
                break;
            default:
                cancelled.Cancel();
                break;
        }

        await Should.ThrowAsync<OperationCanceledException>(async () => await driver.GetPositionAsync(cancelled.Token));
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(Links))]
    public async Task TheProbeFindsAFocuserAndLeavesThePortAsItWas(QfocLink link)
    {
        var conn = new FakeQfocSerialDevice(link);

        var match = await new QfocSerialProbe().ProbeAsync("serial:COM5", conn, TestContext.Current.CancellationToken);

        var uri = match.ShouldNotBeNull().DeviceUri;
        uri.QueryValue(DeviceQueryKey.Port).ShouldBe("serial:COM5");
        uri.QueryValue(DeviceQueryKey.Firmware).ShouldBe("20231207");
        new QHYDevice(uri).DisplayName.ShouldBe("QFOC (FW 20231207, Board 208) on COM5");
        conn.ReplyTimeout.ShouldBe(ISerialConnection.DefaultReplyTimeout, "the other probes read over the same connection");
    }

    [Fact(Timeout = 30_000)]
    public async Task TheProbeAsksTwiceAndThenLetsThePortGo()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new QfocSerialProbe();
        var lostOnce = new FakeQfocSerialDevice { RepliesToLose = 1 };
        var silent = new FakeQfocSerialDevice { Silent = true };

        (await probe.ProbeAsync("serial:COM5", lostOnce, ct)).ShouldNotBeNull();
        (await probe.ProbeAsync("serial:COM6", silent, ct)).ShouldBeNull();

        silent.Commands.ShouldBe(["""{"cmd_id":1}""", """{"cmd_id":1}"""]);
    }
}

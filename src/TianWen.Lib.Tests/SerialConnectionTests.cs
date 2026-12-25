using SharpAstro.Serial;
using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Connections;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="SerialConnection"/>, the adapter from Serial.Lib to <see cref="ISerialConnection"/>, driven over the
/// library's own loopback pair: two real ports wired to each other in memory, so every exchange here goes through
/// the same library code (framing, carry-over, deadlines) a COM port does.
/// </summary>
[Collection("Device")]
public class SerialConnectionTests(ITestOutputHelper testOutputHelper)
{
    private (SerialConnection C1, SerialConnection C2) CreatePair()
    {
        var logger = FakeExternal.CreateLogger(testOutputHelper);
        var (first, second) = SerialLoopback.CreatePair(new SerialSettings(9600) { ReadTimeout = Timeout.InfiniteTimeSpan });
        return (new SerialConnection(first, Encoding.Latin1, logger), new SerialConnection(second, Encoding.Latin1, logger));
    }

    [Fact]
    public async ValueTask TestRoundtripTerminatedMessage()
    {
        var terminators = "#\0"u8.ToArray();

        var cancellationToken = TestContext.Current.CancellationToken;
        var (ssc1, ssc2) = CreatePair();

        (await ssc1.TryWriteAsync(":test1#"u8.ToArray(), cancellationToken)).ShouldBe(true);

        // terminator is not part of the response
        (await ssc2.TryReadTerminatedAsync(terminators, cancellationToken)).ShouldBe(":test1");
    }

    [Fact]
    public async ValueTask TestRoundtripReadExactlyMessage()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (ssc1, ssc2) = CreatePair();

        (await ssc1.TryWriteAsync("1234567890abcdef#"u8.ToArray(), cancellationToken)).ShouldBe(true);

        (await ssc2.TryReadExactlyAsync(4, cancellationToken)).ShouldBe("1234");
        (await ssc2.TryReadExactlyAsync(4, cancellationToken)).ShouldBe("5678");
        (await ssc2.TryReadExactlyAsync(2, cancellationToken)).ShouldBe("90");
        (await ssc2.TryReadTerminatedAsync("#\0"u8.ToArray(), cancellationToken)).ShouldBe("abcdef");
    }

    // The window is a stated constant because it used to be an accident of ArrayPool's rounding:
    // the read asked for 100 bytes, got the 128-byte bucket and scanned all of it, until the
    // ArrayPoolHelper migration handed on exactly 100. The 100 and 127 bodies (101 and 128 bytes
    // with the terminator) are the replies that cut took away, and both fail against a 100-byte window.
    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(SerialConnection.MaxTerminatedResponseBytes - 1)]
    public async ValueTask ATerminatedReplyThatFitsTheWindowIsRead(int bodyLength)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (ssc1, ssc2) = CreatePair();
        var body = new string('x', bodyLength);

        (await ssc1.TryWriteAsync(Encoding.Latin1.GetBytes(body + "#"), cancellationToken)).ShouldBe(true);

        (await ssc2.TryReadTerminatedAsync("#"u8.ToArray(), cancellationToken)).ShouldBe(body);
    }

    [Fact]
    public async ValueTask ATerminatedReplyLongerThanTheWindowIsRefusedNotTruncated()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (ssc1, ssc2) = CreatePair();
        var body = new string('x', SerialConnection.MaxTerminatedResponseBytes);

        (await ssc1.TryWriteAsync(Encoding.Latin1.GetBytes(body + "#"), cancellationToken)).ShouldBe(true);

        (await ssc2.TryReadTerminatedAsync("#"u8.ToArray(), cancellationToken)).ShouldBeNull();
    }

    [Fact(Timeout = 10_000)]
    public async ValueTask ACancelledReadIsNullAndTheNextReadGetsItsReply()
    {
        // The CH34x trap, through the adapter: after a read the caller's budget ended, nothing may still be waiting
        // to eat the next reply.
        var cancellationToken = TestContext.Current.CancellationToken;
        var (ssc1, ssc2) = CreatePair();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromMilliseconds(150));

        (await ssc2.TryReadTerminatedAsync("#"u8.ToArray(), budget.Token)).ShouldBeNull();

        (await ssc1.TryWriteAsync("EOK#"u8.ToArray(), cancellationToken)).ShouldBe(true);
        (await ssc2.TryReadTerminatedAsync("#"u8.ToArray(), cancellationToken)).ShouldBe("EOK");
    }

    [Fact]
    public async ValueTask BytesAfterATerminatorWaitForTheNextRead()
    {
        // Two replies in one arrival: the old transport kept only the first and dropped what followed its terminator.
        var cancellationToken = TestContext.Current.CancellationToken;
        var (ssc1, ssc2) = CreatePair();

        (await ssc1.TryWriteAsync("P7820#Z17.06#"u8.ToArray(), cancellationToken)).ShouldBe(true);

        (await ssc2.TryReadTerminatedAsync("#"u8.ToArray(), cancellationToken)).ShouldBe("P7820");
        (await ssc2.TryReadTerminatedAsync("#"u8.ToArray(), cancellationToken)).ShouldBe("Z17.06");
    }

    [Fact]
    public async ValueTask AClosedConnectionRefusesAWrite()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (ssc1, _) = CreatePair();

        (await ssc1.TryCloseAsync()).ShouldBeTrue();

        ssc1.IsOpen.ShouldBeFalse();
        (await ssc1.TryWriteAsync(":00#"u8.ToArray(), cancellationToken)).ShouldBeFalse();
    }

    /// <summary>A port whose reads and writes end as the test says: only a real device could be pulled out under one.</summary>
    private sealed class ScriptedPort : ISerialPort
    {
        /// <summary>What every read and write ends with; null for one that goes through.</summary>
        public Exception? Fault { get; set; }

        public bool IsOpen { get; set; } = true;

        public bool HasAbandonedIo { get; set; }

        public string PortName => "COM9";

        public SerialSettings Settings { get; } = new(9600);

        public DateTimeOffset OpenedAt => default;

        public bool Dtr { get; set; }

        public bool Rts { get; set; }

        public ValueTask<int> ReadTerminatedAsync(Memory<byte> buffer, ReadOnlyMemory<byte> terminators, TimeSpan timeout, CancellationToken cancellationToken = default)
            => Fault is { } fault ? ValueTask.FromException<int>(fault) : ValueTask.FromResult(0);

        public ValueTask ReadExactlyAsync(Memory<byte> buffer, TimeSpan timeout, CancellationToken cancellationToken = default)
            => Fault is { } fault ? ValueTask.FromException(fault) : ValueTask.CompletedTask;

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
            => Fault is { } fault ? ValueTask.FromException(fault) : ValueTask.CompletedTask;

        public int DiscardInput(Span<byte> drained) => Fault is { } fault ? throw fault : 0;

        public ValueTask<bool> CloseAsync()
        {
            IsOpen = false;
            return ValueTask.FromResult(true);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private (SerialConnection Connection, ScriptedPort Port) OnAScriptedPort()
    {
        var port = new ScriptedPort();
        return (new SerialConnection(port, Encoding.Latin1, FakeExternal.CreateLogger(testOutputHelper)), port);
    }

    public static TheoryData<Exception, bool> Faults() => new()
    {
        { new SerialPortRemovedException("COM9"), true },
        { new SerialException("COM9", "A device attached to the system is not functioning."), true },
        // A device that says nothing, or something else than was asked, has a connection as good as ever.
        { new SerialTimeoutException("COM9", "No reply within 5 s", TimeSpan.FromSeconds(5)), false },
        { new SerialFramingException("COM9", "No terminator", "xyz"u8.ToArray()), false },
        { new OperationCanceledException(), false },
    };

    /// <summary>
    /// What a failed exchange says of the port. A device that is there again under its old name has another handle, so nothing but a new connection reaches it, and
    /// nobody opened one: the driver went on asking the dead one, all night.
    /// </summary>
    [Theory]
    [MemberData(nameof(Faults), DisableDiscoveryEnumeration = true)]
    public async Task APortIsLostWhereItsDeviceIsAndNotWhereItOnlyKeepsQuiet(Exception fault, bool isLost)
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var exchangeAsync in (Func<SerialConnection, Task>[])
        [
            async c => (await c.TryWriteAsync(":00#"u8.ToArray(), ct)).ShouldBeFalse(),
            async c => (await c.TryReadTerminatedAsync("#"u8.ToArray(), ct)).ShouldBeNull(),
            async c => (await c.TryReadExactlyAsync(1, ct)).ShouldBeNull(),
        ])
        {
            var (connection, port) = OnAScriptedPort();
            ISerialConnection asSeen = connection;
            (asSeen.IsLost, asSeen.CanExchange).ShouldBe((false, true));

            port.Fault = fault;
            await exchangeAsync(connection);
            (asSeen.IsLost, asSeen.CanExchange).ShouldBe((isLost, !isLost));

            // A device that answers is there, whatever its port said before.
            port.Fault = null;
            (await connection.TryReadTerminatedAsync("#"u8.ToArray(), ct)).ShouldNotBeNull();
            (asSeen.IsLost, asSeen.CanExchange).ShouldBe((false, true));
        }
    }

    [Fact]
    public async Task APortThatWentDownByItselfIsLostAndOneThatWasClosedIsNot()
    {
        var ct = TestContext.Current.CancellationToken;
        var (wentDown, port) = OnAScriptedPort();
        port.IsOpen = false;
        wentDown.IsLost.ShouldBeTrue();

        var (abandoned, stuck) = OnAScriptedPort();
        stuck.HasAbandonedIo = true;
        abandoned.IsLost.ShouldBeTrue("a port that completes no I/O takes nothing more");

        var (closed, _) = OnAScriptedPort();
        (await closed.TryCloseAsync()).ShouldBeTrue();
        closed.IsLost.ShouldBeFalse();
        (await closed.TryWriteAsync(":00#"u8.ToArray(), ct)).ShouldBeTrue("premise: this port says nothing of a write after its close");
        closed.IsLost.ShouldBeFalse();
    }

    /// <summary>
    /// The close disposed the lock its callers wait for, which wakes nobody: a poll that waited for the port as it was closed never came back (#2322), and one that
    /// held it failed as it gave it back.
    /// </summary>
    [Fact(Timeout = 10_000)]
    public async Task WhoWaitsForAPortIsToldThatItWasClosed()
    {
        var ct = TestContext.Current.CancellationToken;
        var (connection, _) = OnAScriptedPort();
        var held = await connection.WaitAsync(ct);
        var waiting = connection.WaitAsync(ct).AsTask();
        waiting.IsCompleted.ShouldBeFalse("premise");

        (await connection.TryCloseAsync()).ShouldBeTrue();

        await Should.ThrowAsync<ObjectDisposedException>(waiting);
        await Should.ThrowAsync<ObjectDisposedException>(async () => await connection.WaitAsync(ct));
        Should.NotThrow(held.Dispose);
    }

    /// <summary>
    /// A disconnect waits for the exchange under way, so that no command is cut in half, and for nothing where the connection is gone: whoever holds it may never
    /// get its reply. One that is closed already is closed.
    /// </summary>
    [Fact(Timeout = 10_000)]
    public async Task ADriversCloseWaitsForAnExchangeUnderWayAndNotForAConnectionThatIsGone()
    {
        var ct = TestContext.Current.CancellationToken;
        var (connection, port) = OnAScriptedPort();
        var exchange = await connection.WaitAsync(ct);
        var closing = connection.CloseAfterExchangeAsync(ct).AsTask();
        (closing.IsCompleted, port.IsOpen).ShouldBe((false, true));
        exchange.Dispose();
        (await closing).ShouldBeTrue();
        port.IsOpen.ShouldBeFalse();
        (await connection.CloseAfterExchangeAsync(ct)).ShouldBeTrue();

        var (gone, dead) = OnAScriptedPort();
        using var stuck = await gone.WaitAsync(ct);
        dead.Fault = new SerialPortRemovedException("COM9");
        (await gone.TryWriteAsync(":00#"u8.ToArray(), ct)).ShouldBeFalse();
        (await gone.CloseAfterExchangeAsync(ct)).ShouldBeTrue();
        dead.IsOpen.ShouldBeFalse();
    }
}

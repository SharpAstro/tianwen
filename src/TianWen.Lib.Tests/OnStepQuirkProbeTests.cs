using Meziantou.Extensions.Logging.Xunit.v3;
using Microsoft.Extensions.Logging;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Discovery;
using TianWen.Lib.Devices.Meade;
using TianWen.Lib.Devices.OnStep;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// End-to-end probe test for the OnStep first-query quirk documented in INDI's
/// <c>lx200_OnStep.cpp</c>: the very first LX200 "get product" query returns a bare
/// <c>'0'</c> with no <c>'#'</c> terminator. Both probes in the 9600-baud group
/// send <c>:GVP#</c>, and framed-protocols-first sort ordering puts Meade ahead
/// of OnStep, so Meade is the probe that receives the quirky <c>'0'</c>. Meade's
/// <c>TryReadTerminatedAsync</c> never sees a <c>'#'</c>, times out, its local
/// message buffer is discarded on the way out, and, crucially, the stream is
/// now clean for the OnStep probe which runs next on the same shared handle and
/// sends its own <c>:GVP#</c>. That second query gets the proper <c>"On-Step#"</c>
/// response, so OnStep matches without ever needing to "know" about the quirk.
///
/// This models the pure synchronous case (device responds to :GVP# with "0"
/// immediately, then goes silent until the next query). The post-probe
/// <see cref="ISerialConnection.DiscardInBuffer"/> in <c>RunSingleProbeAsync</c>
/// runs too, but in this scenario it has nothing to drain. Meade already
/// consumed the stray byte. The drain only pays off in the orthogonal case of
/// late-arriving bytes, which this test does not cover.
///
/// Deterministic time: the <see cref="FakeTimeProviderWrapper"/> is plumbed into
/// <see cref="SerialProbeService"/>, so the per-probe budget CTS fires only when
/// the test pump advances fake time, and the pump advances only while a read waits for
/// a device that says nothing (<c>clockHeld</c>). A budget runs from before the probe takes
/// the port, so on a busy runner the clock once spent all of it before the first query was
/// sent: the probe was cancelled unsent and the count was 1 (#2807's CI, 2026-12-17). It also ran on past the end of
/// the budget, while the read that this had cancelled waited for a thread to go on with: through the second a probe has
/// to answer its cancellation, so the port was given up and the count was 1 again (#2816; #2912's CI, 2026-12-24).
/// </summary>
public class OnStepQuirkProbeTests(ITestOutputHelper output)
{
    private const int AsksBeforeItIsLetOn = 4;

    /// <summary>What of the first probe a busy runner is late with.</summary>
    public enum Late
    {
        Nothing,

        /// <summary>Its turn on the port: the budget runs already, and nothing has been sent.</summary>
        ThePort,

        /// <summary>What goes on after its read, which the end of the budget has cancelled.</summary>
        TheEndOfTheRead,
    }

    /// <param name="late">What comes only after the pump has asked <c>clockHeld</c> four times for it, as on a runner too busy to run it: it is parked on a
    /// <see cref="TaskCompletionSource"/>, never a wait of its own, so no pacing bound of the pump decides the case.</param>
    [Theory(Timeout = 30_000)]
    [InlineData(Late.Nothing)]
    [InlineData(Late.ThePort)]
    [InlineData(Late.TheEndOfTheRead)]
    public async Task FirstGvpReturnsUnterminatedZero_MeadeAbsorbsIt_OnStepMatchesOnSecondQuery(Late late)
    {
        var timeProvider = new FakeTimeProviderWrapper { ExternalTimePump = true };
        var stub = new QuirkyOnStepStubConnection(Encoding.ASCII, late);
        var external = new SingleStubExternal(timeProvider, "serial:COM5", stub);

        var factory = LoggerFactory.Create(b => b.AddProvider(new XUnitLoggerProvider(output, false)));
        var logger = factory.CreateLogger<SerialProbeService>();

        var service = new SerialProbeService(
            timeProvider,
            external,
            logger,
            [new MeadeSerialProbe(), new OnStepSerialProbe()],
            pinnedPortsProvider: null,
            // pass 1 only: the test is about the single-pass handoff from
            // Meade (absorbs the quirk) to OnStep (clean :GVP#).
            passBudgetMultipliers: [1.0]);

        // Meade needs its full 500 ms budget to time out (the read hangs after consuming the '0'); OnStep finishes
        // synchronously from its enqueued response. The bound covers both with slack.
        var ct = TestContext.Current.CancellationToken;
        var probeTask = service.ProbeAllAsync(ct).AsTask();
        var asked = 0;
        await timeProvider.PumpUntilCompletedAsync(probeTask, TimeSpan.FromSeconds(5), coarsestStep: TimeSpan.FromMilliseconds(500),
            clockHeld: () =>
            {
                var held = !stub.AReadIsWaiting;
                // What is late is let on once the pump has asked a few times with the clock held, so the clock would have
                // moved on for the whole budget, or for the whole second after it, but for the hold.
                if (held && stub.SomethingIsLate && ++asked == AsksBeforeItIsLetOn)
                {
                    stub.LetItOn();
                }
                return held;
            }, cancellationToken: ct);
        await probeTask;

        if (late is not Late.Nothing)
        {
            asked.ShouldBeGreaterThanOrEqualTo(AsksBeforeItIsLetOn, "the pump held the clock for what was late");
        }

        stub.GvpWriteCount.ShouldBe(2,
            "both Meade and OnStep send :GVP# on the shared handle; exactly once each");

        service.ResultsFor("Meade").ShouldBeEmpty(
            "Meade's :GVP# got a bare '0' with no '#' → read times out, no match (as designed)");

        var onStep = service.ResultsFor("OnStep").ShouldHaveSingleItem(
            "OnStep's :GVP# ran after Meade on the same clean stream, got 'On-Step#' → match");
        onStep.DeviceUri.Host.ShouldBe("onstepdevice");
        onStep.DeviceUri.QueryValue(DeviceQueryKey.Firmware).ShouldBe("5.8", ":GVN# is evidence in the query, never in the id (#2040)");
        onStep.DeviceUri.AbsolutePath.ShouldNotContain("5.8");
    }

    // ---- Stub wiring -------------------------------------------------------

    /// <summary>
    /// <see cref="FakeExternal"/> subclass that hands out a single pre-built
    /// <see cref="ISerialConnection"/> stub, so the test controls exactly what the
    /// probes see on the wire.
    /// </summary>
    private sealed class SingleStubExternal : FakeExternal
    {
        private readonly string _port;
        private readonly ISerialConnection _conn;

        public SingleStubExternal(FakeTimeProviderWrapper timeProvider, string port, ISerialConnection conn)
            : base(NullTestOutputHelper.Instance, timeProvider)
        {
            _port = port;
            _conn = conn;
        }

        public override IReadOnlyList<string> EnumerateAvailableSerialPorts(ResourceLock _) => [_port];

        public override ValueTask<ISerialConnection> OpenSerialDeviceAsync(
            string address, int baud, Encoding encoding, bool assertControlLines = false, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_conn);
    }

    private sealed class NullTestOutputHelper : ITestOutputHelper
    {
        public static readonly NullTestOutputHelper Instance = new();
        public string Output => string.Empty;
        public void Write(string message) { }
        public void Write(string format, params object[] args) { }
        public void WriteLine(string message) { }
        public void WriteLine(string format, params object[] args) { }
    }

    /// <summary>
    /// Simulates an OnStep-like LX200 device with the INDI-documented first-query
    /// quirk. The stub answers <c>:GVP#</c>, <c>:GVN#</c>, and the four site-slot
    /// queries (<c>:GM#</c>..<c>:GO#</c>) well enough to satisfy
    /// <see cref="OnStepDeviceSource.TryGetMountInfo"/>.
    /// <para>
    /// Quirk model: on the FIRST <c>:GVP#</c> the device responds synchronously
    /// with the single byte <c>'0'</c> and no <c>'#'</c> terminator. The caller
    /// reads the <c>'0'</c>, finds no terminator, blocks for more bytes, and
    /// eventually times out. On the SECOND <c>:GVP#</c> (OnStep's own query on
    /// the same handle) the device responds normally with <c>"On-Step#"</c>.
    /// </para>
    /// </summary>
    private sealed class QuirkyOnStepStubConnection(Encoding encoding, Late late) : ISerialConnection
    {
        public TimeSpan ReplyTimeout { get; set; } = ISerialConnection.DefaultReplyTimeout;

        private readonly Encoding _encoding = encoding;
        private readonly Queue<byte> _rxBuffer = new();
        private readonly SemaphoreSlim _sem = new(1, 1);
        // Guards _rxBuffer between the scripted reply writer and the probe's reads. A Lock and not a
        // ConcurrentQueue because DiscardInBuffer must record the drained count and clear in one step,
        // and a reply must be enqueued whole; test code, never on a render thread.
        private readonly Lock _rxLock = new();
        // Completed when what is late is let on.
        private readonly TaskCompletionSource _letOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _gvpWriteCount;
        private int _readsWaiting;
        private int _somethingIsLate;

        /// <summary>Whether the probe has come to what is late, and is held up there.</summary>
        public bool SomethingIsLate => Volatile.Read(ref _somethingIsLate) != 0;

        /// <summary>Lets on what is late (a no-op once it has been).</summary>
        public void LetItOn() => _letOn.TrySetResult();

        private Task HoldUpAsync(Late what)
        {
            if (what != late)
            {
                return Task.CompletedTask;
            }

            Volatile.Write(ref _somethingIsLate, 1);
            return _letOn.Task;
        }

        /// <summary>Whether a read waits for a byte the device is not sending: the only thing here that time can end.</summary>
        public bool AReadIsWaiting => Volatile.Read(ref _readsWaiting) > 0;

        public int GvpWriteCount => Volatile.Read(ref _gvpWriteCount);
        public int DiscardCalls { get; private set; }
        public List<int> DrainedByteCounts { get; } = [];

        public bool IsOpen { get; private set; } = true;
        public Encoding Encoding => _encoding;
        public bool LogVerbose { get; set; }
        public string? VerboseTag { get; set; }

        public async ValueTask<ResourceLock> WaitAsync(CancellationToken cancellationToken)
        {
            await HoldUpAsync(Late.ThePort).WaitAsync(cancellationToken);
            return await _sem.AcquireLockAsync(cancellationToken);
        }

        /// <summary>Waits for the budget alone: every byte is enqueued by its write before the read starts and no other thread
        /// enqueues, so no byte can arrive meanwhile. The cancellation on the fake clock fires through the linked token.</summary>
        /// <remarks>
        /// The cancellation counts the read off itself, inside the step of the clock that ends the budget, and only then lets the read go on. If the thread that goes on
        /// did it, the clock could be some steps further by then.
        /// </remarks>
        private async Task WaitForAByteAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _readsWaiting);
            var silence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var end = cancellationToken.Register(() =>
            {
                Interlocked.Decrement(ref _readsWaiting);
                silence.TrySetCanceled(cancellationToken);
            });
            try
            {
                await silence.Task;
            }
            finally
            {
                await HoldUpAsync(Late.TheEndOfTheRead);
            }
        }

        public ValueTask<bool> TryCloseAsync() => ValueTask.FromResult(Close());

        private bool Close()
        {
            IsOpen = false;
            return true;
        }

        public ValueTask DisposeAsync()
        {
            _ = Close();
            return ValueTask.CompletedTask;
        }

        public ValueTask<bool> TryWriteAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
        {
            var cmd = _encoding.GetString(message.Span);

            if (cmd == ":GVP#")
            {
                var n = Interlocked.Increment(ref _gvpWriteCount);
                if (n == 1)
                {
                    // Quirk: first query returns a bare '0' with no '#'.
                    // The caller will read the '0', fail to find a terminator,
                    // and eventually time out on the subsequent ReadAtLeast call.
                    EnqueueAscii("0");
                }
                else
                {
                    // Subsequent queries behave normally.
                    EnqueueAscii("On-Step#");
                }
            }
            else if (cmd == ":GVN#")
            {
                EnqueueAscii("5.8#");
            }
            else if (cmd is ":GM#" or ":GL#" or ":GN#" or ":GO#")
            {
                // Every site slot reports "unused": exercises the branch where
                // TryGetMountInfo writes a fresh UUID into the first empty slot.
                EnqueueAscii("<AN UNUSED SITE>#");
            }
            else if (cmd.StartsWith(":S", StringComparison.Ordinal) && cmd.EndsWith("#"))
            {
                // Set-site ack: one byte '1' for success.
                EnqueueAscii("1");
            }
            // Unknown commands are silently dropped, if a probe adds a new
            // exchange the test will time out on that read and fail loudly.

            return ValueTask.FromResult(true);
        }

        public async ValueTask<int> TryReadTerminatedRawAsync(
            Memory<byte> message, ReadOnlyMemory<byte> terminators, CancellationToken cancellationToken)
        {
            try
            {
                var read = 0;
                while (read < message.Length)
                {
                    if (TryDequeue() is byte b)
                    {
                        if (terminators.Span.IndexOf(b) >= 0)
                        {
                            // Match SerialConnection semantics: terminator is
                            // logically "in" the buffer but the returned length
                            // excludes it. Callers read [0..read) for the payload.
                            return read;
                        }
                        message.Span[read++] = b;
                        continue;
                    }
                    await WaitForAByteAsync(cancellationToken);
                }
                return -1;
            }
            catch (OperationCanceledException)
            {
                return -1;
            }
        }

        public async ValueTask<bool> TryReadExactlyRawAsync(Memory<byte> message, CancellationToken cancellationToken)
        {
            try
            {
                var read = 0;
                while (read < message.Length)
                {
                    if (TryDequeue() is byte b)
                    {
                        message.Span[read++] = b;
                        continue;
                    }
                    await WaitForAByteAsync(cancellationToken);
                }
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        public async ValueTask<string?> TryReadTerminatedAsync(ReadOnlyMemory<byte> terminators, CancellationToken cancellationToken)
        {
            var buf = new byte[256];
            var len = await TryReadTerminatedRawAsync(buf.AsMemory(), terminators, cancellationToken);
            return len >= 0 ? _encoding.GetString(buf.AsSpan(0, len)) : null;
        }

        public async ValueTask<string?> TryReadExactlyAsync(int count, CancellationToken cancellationToken)
        {
            var buf = new byte[count];
            return await TryReadExactlyRawAsync(buf.AsMemory(), cancellationToken)
                ? _encoding.GetString(buf)
                : null;
        }

        public void DiscardInBuffer()
        {
            DiscardCalls++;
            lock (_rxLock)
            {
                DrainedByteCounts.Add(_rxBuffer.Count);
                _rxBuffer.Clear();
            }
        }

        private void EnqueueAscii(string s)
        {
            lock (_rxLock)
            {
                foreach (var ch in s)
                {
                    _rxBuffer.Enqueue((byte)ch);
                }
            }
        }

        private byte? TryDequeue()
        {
            lock (_rxLock)
            {
                return _rxBuffer.Count > 0 ? _rxBuffer.Dequeue() : null;
            }
        }
    }
}

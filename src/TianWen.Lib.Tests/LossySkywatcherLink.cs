using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Devices.Skywatcher;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>What happens to one command on its way to the board.</summary>
public enum LinkFault
{
    None,

    /// <summary>The command never gets there: the board does nothing and says nothing.</summary>
    CommandLost,

    /// <summary>The board does as it is told, and its answer never gets back.</summary>
    ReplyLost,

    /// <summary>The board does as it is told, and its answer comes when the first try has given up on it: ahead of the next one, unless it is thrown away.</summary>
    ReplyLate,

    /// <summary>The board was switched off and on just before the command, which it then answers from home, its axes not initialised.</summary>
    PowerCut,
}

/// <summary>
/// The link to a simulated board that loses what a test tells it to, one chosen exchange at a time. The board's own
/// <see cref="FakeSkywatcherSerialDevice.InjectCommandFault"/> cannot say <see cref="LinkFault.ReplyLost"/> apart from
/// <see cref="LinkFault.CommandLost"/>: a command it faults is one it never took. To the driver the two look the same, and what the mount does
/// differs. Over WiFi, where each goes in a datagram of its own, one is as likely as the other.
/// </summary>
internal sealed class LossySkywatcherLink(FakeSkywatcherSerialDevice board, ITimeProvider clock) : ISerialConnection
{
    /// <summary>How much longer than the others a <see cref="LinkFault.ReplyLate"/> is on its way.</summary>
    private static readonly TimeSpan LateBy = SkywatcherMountDriverBase<LossySkywatcherDevice>.FirstTryReplyTimeout + TimeSpan.FromMilliseconds(200);

    private readonly List<string> _sent = [];
    // What the board has answered and nobody has read, in the order it comes: a late one holds up those behind it.
    private readonly Queue<(string Reply, DateTimeOffset ThereAt)> _input = new();
    private DateTimeOffset _lastThereAt;
    private Func<int, string, LinkFault>? _faultAt;
    private Func<Task>? _between;
    private bool _wasOpened;

    public FakeSkywatcherSerialDevice Board => board;

    /// <summary>How long an answer is on its way.</summary>
    public TimeSpan Latency { get; set; }

    /// <summary>What comes ahead of the next answer, in half its time, and is none.</summary>
    public string? NoiseAhead { get; set; }

    /// <summary>The commands sent since the last <see cref="Watch"/>, without their terminator.</summary>
    public IReadOnlyList<string> Sent => _sent;

    /// <summary>Where the board stood when its power was cut, or null.</summary>
    public (int Ra, int Dec)? CutAt { get; private set; }

    /// <summary>Counts the exchanges from here on, and asks <paramref name="faultAt"/> what happens to each; null for a link that loses nothing.</summary>
    public void Watch(Func<int, LinkFault>? faultAt = null) => StartOver(faultAt is null ? null : (exchange, _) => faultAt(exchange));

    /// <summary>Asks <paramref name="faultOf"/> by the command, without its terminator, and not by the number of its exchange.</summary>
    public void WatchCommands(Func<string, LinkFault> faultOf) => StartOver((_, command) => faultOf(command));

    private void StartOver(Func<int, string, LinkFault>? faultAt)
    {
        _sent.Clear();
        _faultAt = faultAt;
        CutAt = null;
    }

    /// <summary>A new connection to the same board, as a mount keeps what it was doing while nobody is connected.</summary>
    public LossySkywatcherLink Opened()
    {
        if (_wasOpened)
        {
            board.Reopen();
        }
        _wasOpened = true;
        _input.Clear();
        return this;
    }

    /// <summary>What one axis says of itself, asked behind the driver's back.</summary>
    public async ValueTask<bool> IsRunningAsync(char axis, CancellationToken cancellationToken)
    {
        await board.TryWriteAsync(SkywatcherProtocol.BuildCommand('f', axis), cancellationToken);
        var status = await board.TryReadTerminatedAsync("\r"u8.ToArray(), cancellationToken)
            ?? throw new InvalidOperationException("The simulated board did not answer.");
        return (SkywatcherProtocol.ParseHexNibble(status[2]) & 1) != 0;
    }

    public bool IsOpen => board.IsOpen;

    public bool IsLost => board.IsLost;

    public TimeSpan ReplyTimeout { get; set; } = ISerialConnection.DefaultReplyTimeout;

    public Encoding Encoding => board.Encoding;

    public async ValueTask<ResourceLock> WaitAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _between, null) is { } between)
        {
            await between();
        }
        return await board.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Has <paramref name="other"/> done, exchanges of its own included, before the next exchange of the operation under way: what somebody else asks of the mount meanwhile, at
    /// a point that a test chooses and no thread's luck.
    /// </summary>
    public void DoBeforeTheNext(Func<Task> other) => Volatile.Write(ref _between, other);

    public ValueTask<bool> TryCloseAsync() => board.TryCloseAsync();

    public async ValueTask DisposeAsync() => await board.TryCloseAsync();

    public async ValueTask<bool> TryWriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var command = Encoding.GetString(data.Span).TrimEnd('\r');
        var fault = _faultAt?.Invoke(_sent.Count, command) ?? LinkFault.None;
        _sent.Add(command);
        if (fault is LinkFault.CommandLost)
        {
            return true; // a sender does not hear that nobody got it
        }
        if (fault is LinkFault.PowerCut)
        {
            CutAt = board.Steps;
            board.PowerCycle();
        }
        if (!await board.TryWriteAsync(data, cancellationToken))
        {
            return false;
        }
        if (await board.TryReadTerminatedAsync("\r"u8.ToArray(), cancellationToken) is { } reply && fault is not LinkFault.ReplyLost)
        {
            if (NoiseAhead is { } noise)
            {
                NoiseAhead = null;
                _input.Enqueue((noise, clock.GetUtcNow() + Latency / 2));
            }
            var thereAt = clock.GetUtcNow() + Latency + (fault is LinkFault.ReplyLate ? LateBy : TimeSpan.Zero);
            _lastThereAt = thereAt > _lastThereAt ? thereAt : _lastThereAt;
            _input.Enqueue((reply, _lastThereAt));
        }
        return true;
    }

    /// <summary>
    /// The next answer once it is there, or null where none comes within <see cref="ReplyTimeout"/>, or before the wait is cancelled. Which command it answers it does not say.
    /// The axes turn on meanwhile.
    /// </summary>
    public async ValueTask<string?> TryReadTerminatedAsync(ReadOnlyMemory<byte> terminators, CancellationToken cancellationToken)
    {
        var until = _input.TryPeek(out var first) ? first.ThereAt - clock.GetUtcNow() : TimeSpan.MaxValue;
        if (until > TimeSpan.Zero)
        {
            try
            {
                await clock.SleepAsync(until < ReplyTimeout ? until : ReplyTimeout, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
        return until <= ReplyTimeout ? _input.Dequeue().Reply : null;
    }

    public void DiscardInBuffer()
    {
        while (_input.TryPeek(out var first) && first.ThereAt <= clock.GetUtcNow())
        {
            _input.Dequeue();
        }
    }

    // The Skywatcher driver reads only up to a terminator, as text.
    public ValueTask<string?> TryReadExactlyAsync(int count, CancellationToken cancellationToken) => throw new NotSupportedException();

    public ValueTask<int> TryReadTerminatedRawAsync(Memory<byte> message, ReadOnlyMemory<byte> terminators, CancellationToken cancellationToken) => throw new NotSupportedException();

    public ValueTask<bool> TryReadExactlyRawAsync(Memory<byte> message, CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>A Skywatcher mount, driven by the driver of a real one, over a link that a test holds in its hand.</summary>
internal sealed record LossySkywatcherDevice(Uri DeviceUri, LossySkywatcherLink Link) : SkywatcherDevice(DeviceUri)
{
    public override ValueTask<ISerialConnection?> ConnectSerialDeviceAsync(IExternal external, ILogger logger, ITimeProvider timeProvider, int baud = 9600, Encoding? encoding = null, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<ISerialConnection?>(Link.Opened());
}

/// <summary>
/// Keeps in memory what a mount writes down of its position, several times per operation. On disk that was nearly all the time the tests of a
/// <see cref="LossySkywatcherLink"/> took, which build a mount for each exchange; and what comes back at once keeps the order of two callers the same each time.
/// </summary>
internal sealed class ExternalInMemory(ITestOutputHelper output, FakeTimeProviderWrapper clock, DirectoryInfo folder) : FakeExternal(output, clock, folder), IExternal
{
    private readonly ConcurrentDictionary<string, byte[]> _files = new();

    async Task IExternal.AtomicWriteAsync(string filePath, Func<Stream, CancellationToken, Task> writeAction, CancellationToken ct)
    {
        using var content = new MemoryStream();
        await writeAction(content, ct);
        _files[filePath] = content.ToArray();
    }

    Task<T?> IExternal.TryReadJsonAsync<T>(string filePath, JsonTypeInfo<T> jsonTypeInfo, ILogger? logger, CancellationToken ct) where T : class
        => Task.FromResult(_files.TryGetValue(filePath, out var content) ? JsonSerializer.Deserialize(content, jsonTypeInfo) : null);
}

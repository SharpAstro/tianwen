using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Devices.Skywatcher;
using TianWen.Lib.Sequencing;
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

    /// <summary>
    /// How many looks at an axis (<c>:f</c>) behind a <c>:K</c> say of it what they said before. That only starts the axis' deceleration, and a board says that it runs until it
    /// stands, where the simulated one stands at once.
    /// </summary>
    public int LooksUntilItStands { get; set; }

    // What the axis said as it was told to stop, and for how many more looks it says so.
    private readonly (string? Status, int Looks)[] _stopping = new (string?, int)[3];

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
        => (SkywatcherProtocol.ParseHexNibble((await StatusOfAsync(axis, cancellationToken))[2]) & 1) != 0;

    private async ValueTask<string> StatusOfAsync(char axis, CancellationToken cancellationToken)
    {
        await board.TryWriteAsync(SkywatcherProtocol.BuildCommand('f', axis), cancellationToken);
        return await board.TryReadTerminatedAsync("\r"u8.ToArray(), cancellationToken)
            ?? throw new InvalidOperationException("The simulated board did not answer.");
    }

    public bool IsOpen => board.IsOpen;

    public bool IsLost => board.IsLost;

    public TimeSpan ReplyTimeout { get; set; } = ISerialConnection.DefaultReplyTimeout;

    public Encoding Encoding => board.Encoding;

    /// <summary>Awaited before each exchange, for a test that says who has the next one.</summary>
    public Func<Task>? BeforeEach { get; set; }

    /// <summary>Awaited once a command is out, before the answer to it is read.</summary>
    public Func<Task>? BeforeEachAnswer { get; set; }

    public async ValueTask<ResourceLock> WaitAsync(CancellationToken cancellationToken)
    {
        if (BeforeEach is { } before)
        {
            await before();
        }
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
        var axis = command[2] - '0';
        if (command[1] is 'K' && LooksUntilItStands > 0 && await StatusOfAsync(command[2], cancellationToken) is [_, _, '1', ..] running)
        {
            _stopping[axis] = (running, LooksUntilItStands);
        }
        else if (command[1] is 'L' or 'J')
        {
            _stopping[axis] = default;
        }
        if (!await board.TryWriteAsync(data, cancellationToken))
        {
            return false;
        }
        if (await board.TryReadTerminatedAsync("\r"u8.ToArray(), cancellationToken) is { } reply && fault is not LinkFault.ReplyLost)
        {
            if (command[1] is 'f' && _stopping[axis] is ({ } asBefore, > 0 and var looks))
            {
                reply = asBefore;
                _stopping[axis] = (asBefore, looks - 1);
            }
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
        if (BeforeEachAnswer is { } before)
        {
            await before();
        }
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
/// The clock of a mount, on which one wait can be made to last until something else is over: where an order waits for another, a test has the other go on meanwhile, at a point that
/// it chooses and no thread's luck.
/// </summary>
internal sealed class HeldClock(FakeTimeProviderWrapper clock) : ITimeProvider
{
    private Task? _nextWaitLastsUntil;

    /// <summary>Has the next wait last until <paramref name="over"/> is over, or none any more.</summary>
    public void HoldTheNextWait(Task? over) => Volatile.Write(ref _nextWaitLastsUntil, over);

    /// <summary>Awaited before each wait, for a test that says who goes on.</summary>
    public Func<Task>? BeforeEach { get; set; }

    public async ValueTask SleepAsync(TimeSpan duration, CancellationToken cancellationToken = default)
    {
        if (BeforeEach is { } before)
        {
            await before();
        }
        if (Interlocked.Exchange(ref _nextWaitLastsUntil, null) is { } over)
        {
            await over.WaitAsync(cancellationToken);
        }
        await clock.SleepAsync(duration, cancellationToken);
    }

    public DateTimeOffset GetUtcNow() => clock.GetUtcNow();

    public long GetTimestamp() => clock.GetTimestamp();

    public long TimestampFrequency => clock.TimestampFrequency;

    public ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => clock.CreateTimer(callback, state, dueTime, period);

    public TimeProvider System => clock.System;
}

/// <summary>The services of a test, but for the clock.</summary>
internal sealed class ServicesOnClock(IServiceProvider services, ITimeProvider clock) : IServiceProvider
{
    public object? GetService(Type serviceType) => serviceType == typeof(ITimeProvider) ? clock : services.GetService(serviceType);
}

/// <summary>A mount over a link that a test holds in its hand, on a clock that only the mount's own waits and the test advance.</summary>
internal sealed record LossySkywatcherRig(LossySkywatcherDevice Device, IServiceProvider Services, FakeTimeProviderWrapper Clock, HeldClock Waits)
{
    public const double SiderealDegPerSec = 360.0 / 86164.0905;

    /// <summary>What the simulated board, an EQ6, answers to :a.</summary>
    private const double StepsPerTurn = 9_024_000;

    public IMountDriver Mount { get; } = new Mount(Device, Services).Driver;

    public LossySkywatcherLink Link => Device.Link;

    public FakeSkywatcherSerialDevice Board => Link.Board;

    public bool IsTrackingAtSidereal
        => Board.RaMotion is (true, true, false, var rate) && Math.Abs(rate - SiderealDegPerSec) < 0.01 * SiderealDegPerSec;

    /// <param name="folder">One for all the mounts of a test: nothing is written there, and making one took longer than all else about a mount.</param>
    /// <param name="settings">More of the mount's URI.</param>
    public static LossySkywatcherRig Create(ITestOutputHelper output, DirectoryInfo folder, string settings = "")
    {
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 11, 1, 20, 0, 0, TimeSpan.Zero));
        var sp = new ExternalInMemory(output, clock, folder).BuildServiceProvider();
        var board = new FakeSkywatcherSerialDevice(NullLogger.Instance, Encoding.ASCII, clock, isOpen: true) { StopsAtTheEndOfAGoto = true };
        var link = new LossySkywatcherLink(board, clock);
        var device = new LossySkywatcherDevice(new Uri($"Mount://SkywatcherDevice/lossy-link?port=test&latitude=48.2&longitude=16.3{settings}#Lossy link"), link);
        var waits = new HeldClock(clock);
        return new LossySkywatcherRig(device, new ServicesOnClock(sp, waits), clock, waits);
    }

    /// <summary>A connected mount, away from home, that tracks where it is asked to.</summary>
    public static async Task<LossySkywatcherRig> ConnectAsync(ITestOutputHelper output, DirectoryInfo folder, bool isTracking, CancellationToken cancellationToken, string settings = "")
    {
        var rig = Create(output, folder, settings);
        await rig.Mount.ConnectAsync(cancellationToken);
        var ra = CoordinateUtils.ConditionRA(await rig.Mount.GetSiderealTimeAsync(cancellationToken) - 3);
        await rig.Mount.SyncRaDecAsync(ra, 40, cancellationToken);
        if (isTracking)
        {
            await rig.Mount.SetTrackingAsync(true, cancellationToken);
        }
        rig.IsTrackingAtSidereal.ShouldBe(isTracking, "premise");
        return rig;
    }

    /// <summary>No guide pulse is in flight. The board answers at once, so a pulse is over with its wait, and there is nothing to wait for.</summary>
    public async Task PulseShouldBeOverAsync(CancellationToken cancellationToken) => (await Mount.IsPulseGuidingAsync(cancellationToken)).ShouldBeFalse("the pulse is over with its wait");

    public async Task ShouldStandAsync(string when, CancellationToken cancellationToken)
    {
        (await Link.IsRunningAsync('1', cancellationToken)).ShouldBeFalse($"RA stands {when}");
        (await Link.IsRunningAsync('2', cancellationToken)).ShouldBeFalse($"Dec stands {when}");
    }

    /// <summary>How fast the board turns its axes, forward positive, by where they are a second later.</summary>
    public async Task<(double Ra, double Dec)> DegPerSecAsync(CancellationToken cancellationToken)
    {
        await Link.IsRunningAsync('1', cancellationToken); // the board moves its axes up to now as it is asked
        var (ra, dec) = Board.Steps;
        Clock.Advance(TimeSpan.FromSeconds(1));
        await Link.IsRunningAsync('1', cancellationToken);
        return ((Board.Steps.Ra - ra) * 360.0 / StepsPerTurn, (Board.Steps.Dec - dec) * 360.0 / StepsPerTurn);
    }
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

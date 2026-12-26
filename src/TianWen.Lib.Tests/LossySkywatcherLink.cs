using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Devices.Skywatcher;

namespace TianWen.Lib.Tests;

/// <summary>What happens to one command on its way to the board.</summary>
public enum LinkFault
{
    None,

    /// <summary>The command never gets there: the board does nothing and says nothing.</summary>
    CommandLost,

    /// <summary>The board does as it is told, and its answer never gets back.</summary>
    ReplyLost,

    /// <summary>The board was switched off and on just before the command, which it then answers from home, its axes not initialised.</summary>
    PowerCut,
}

/// <summary>
/// The link to a simulated board that loses what a test tells it to, one chosen exchange at a time. The board's own
/// <see cref="FakeSkywatcherSerialDevice.InjectCommandFault"/> cannot say <see cref="LinkFault.ReplyLost"/> apart from
/// <see cref="LinkFault.CommandLost"/>: a command it faults is one it never took. To the driver the two look the same, and what the mount does
/// differs. Over WiFi, where each goes in a datagram of its own, one is as likely as the other.
/// </summary>
internal sealed class LossySkywatcherLink(FakeSkywatcherSerialDevice board) : ISerialConnection
{
    private readonly List<string> _sent = [];
    private Func<int, LinkFault>? _faultAt;
    private string? _reply;
    private bool _wasOpened;

    public FakeSkywatcherSerialDevice Board => board;

    /// <summary>The commands sent since the last <see cref="Watch"/>, without their terminator.</summary>
    public IReadOnlyList<string> Sent => _sent;

    /// <summary>Where the board stood when its power was cut, or null.</summary>
    public (int Ra, int Dec)? CutAt { get; private set; }

    /// <summary>Counts the exchanges from here on, and asks <paramref name="faultAt"/> what happens to each; null for a link that loses nothing.</summary>
    public void Watch(Func<int, LinkFault>? faultAt = null)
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

    public ValueTask<ResourceLock> WaitAsync(CancellationToken cancellationToken) => board.WaitAsync(cancellationToken);

    public ValueTask<bool> TryCloseAsync() => board.TryCloseAsync();

    public async ValueTask DisposeAsync() => await board.TryCloseAsync();

    public async ValueTask<bool> TryWriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var fault = _faultAt?.Invoke(_sent.Count) ?? LinkFault.None;
        _sent.Add(Encoding.GetString(data.Span).TrimEnd('\r'));
        _reply = null;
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
        var reply = await board.TryReadTerminatedAsync("\r"u8.ToArray(), cancellationToken);
        _reply = fault is LinkFault.ReplyLost ? null : reply;
        return true;
    }

    public ValueTask<string?> TryReadTerminatedAsync(ReadOnlyMemory<byte> terminators, CancellationToken cancellationToken)
    {
        var reply = _reply;
        _reply = null;
        return ValueTask.FromResult(reply);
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

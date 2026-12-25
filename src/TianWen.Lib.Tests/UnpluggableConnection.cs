using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;

namespace TianWen.Lib.Tests;

/// <summary>
/// A connection to a device that a test can unplug: nothing goes through it from then on, and it says that it is gone, as a real port does once an I/O has
/// failed. It stays open until somebody closes it, and keeps its port's name for as long.
/// </summary>
internal sealed class UnpluggableConnection(ISerialConnection device) : ISerialConnection
{
    private volatile bool _unplugged;
    private int _closes;

    public void Unplug() => _unplugged = true;

    /// <summary>How often it was closed.</summary>
    public int Closes => Volatile.Read(ref _closes);

    public bool IsOpen => Closes == 0;

    public bool IsLost => IsOpen && _unplugged;

    public TimeSpan ReplyTimeout { get => device.ReplyTimeout; set => device.ReplyTimeout = value; }

    public Encoding Encoding => device.Encoding;

    private bool Goes => IsOpen && !_unplugged;

    public ValueTask<bool> TryCloseAsync()
    {
        Interlocked.Increment(ref _closes);
        return device.TryCloseAsync();
    }

    public async ValueTask DisposeAsync() => await TryCloseAsync();

    public void DiscardInBuffer()
    {
        if (Goes)
        {
            device.DiscardInBuffer();
        }
    }

    public ValueTask<ResourceLock> WaitAsync(CancellationToken cancellationToken) => device.WaitAsync(cancellationToken);

    public ValueTask<bool> TryWriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        => Goes ? device.TryWriteAsync(data, cancellationToken) : ValueTask.FromResult(false);

    public ValueTask<string?> TryReadTerminatedAsync(ReadOnlyMemory<byte> terminators, CancellationToken cancellationToken)
        => Goes ? device.TryReadTerminatedAsync(terminators, cancellationToken) : ValueTask.FromResult<string?>(null);

    public ValueTask<string?> TryReadExactlyAsync(int count, CancellationToken cancellationToken)
        => Goes ? device.TryReadExactlyAsync(count, cancellationToken) : ValueTask.FromResult<string?>(null);

    public ValueTask<int> TryReadTerminatedRawAsync(Memory<byte> message, ReadOnlyMemory<byte> terminators, CancellationToken cancellationToken)
        => Goes ? device.TryReadTerminatedRawAsync(message, terminators, cancellationToken) : ValueTask.FromResult(-1);

    public ValueTask<bool> TryReadExactlyRawAsync(Memory<byte> message, CancellationToken cancellationToken)
        => Goes ? device.TryReadExactlyRawAsync(message, cancellationToken) : ValueTask.FromResult(false);
}

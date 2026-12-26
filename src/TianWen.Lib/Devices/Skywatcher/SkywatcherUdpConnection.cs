using Microsoft.Extensions.Logging;
using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;

namespace TianWen.Lib.Devices.Skywatcher;

/// <summary>
/// ISerialConnection wrapping a UdpClient for Skywatcher WiFi mounts (UDP port 11880).
/// One datagram per command, one datagram per response.
/// </summary>
internal sealed class SkywatcherUdpConnection : ISerialConnection
{
    private readonly UdpClient _client;
    private readonly IPEndPoint _remoteEndPoint;
    private readonly ITimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly ExchangeLock _lock = new();

    public SkywatcherUdpConnection(string host, int port, Encoding encoding, ITimeProvider timeProvider, ILogger logger)
    {
        Encoding = encoding;
        _timeProvider = timeProvider;
        _logger = logger;
        _remoteEndPoint = new IPEndPoint(IPAddress.Parse(host), port);
        _client = new UdpClient();
        _client.Connect(_remoteEndPoint);
        IsOpen = true;
    }

    public bool IsOpen { get; private set; }

    /// <inheritdoc />
    public TimeSpan ReplyTimeout { get; set; } = ISerialConnection.DefaultReplyTimeout;

    public Encoding Encoding { get; }

    public ValueTask<bool> TryCloseAsync() => ValueTask.FromResult(Close());

    private bool Close()
    {
        IsOpen = false;
        _lock.Close();
        _client.Dispose();
        return true;
    }

    public ValueTask DisposeAsync()
    {
        _ = Close();
        return ValueTask.CompletedTask;
    }

    public ValueTask<ResourceLock> WaitAsync(CancellationToken cancellationToken) => _lock.WaitAsync($"The connection to {_remoteEndPoint}", cancellationToken);

    /// <summary>Test seam: 0 where nothing has come that nobody has read, otherwise its bytes (of all of it on Windows, of the next datagram on Linux).</summary>
    internal int Available => _client.Available;

    /// <summary>The most datagrams one drain throws away, so that a sender that never stops does not hold it.</summary>
    private const int MaxDrained = 64;

    /// <inheritdoc/>
    /// <remarks>A datagram that came too late for its read stays in the socket's queue, and the next read would take it for its own.</remarks>
    public void DiscardInBuffer()
    {
        if (!IsOpen) return;
        try
        {
            var from = new IPEndPoint(IPAddress.Any, 0);
            for (var drained = 0; drained < MaxDrained && _client.Available > 0; drained++)
            {
                var late = _client.Receive(ref from);
                _logger.LogDebug("UDP: dropped a late reply of {Length} bytes from {EndPoint}", late.Length, _remoteEndPoint);
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // What an earlier send ran into (a port that nobody listened on) is told to the next receive. The exchange that follows finds out for itself.
            _logger.LogDebug(ex, "UDP: could not drop late replies from {EndPoint}", _remoteEndPoint);
        }
    }

    public async ValueTask<bool> TryWriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (!IsOpen) return false;
        try
        {
            await _client.SendAsync(data, cancellationToken);
            return true;
        }
        catch (SocketException ex)
        {
            _logger.LogWarning(ex, "UDP write failed to {EndPoint}", _remoteEndPoint);
            return false;
        }
    }

    public async ValueTask<string?> TryReadTerminatedAsync(ReadOnlyMemory<byte> terminators, CancellationToken cancellationToken)
    {
        if (!IsOpen) return null;
        try
        {
            // A mount that stops answering ends the read at ReplyTimeout; the cancel below reads as no reply.
            using var deadline = _timeProvider.CancelAfter(ReplyTimeout);
            using var reply = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            var result = await _client.ReceiveAsync(reply.Token);
            var response = Encoding.GetString(result.Buffer);
            // Strip terminator if present
            var terminatorChars = Encoding.GetString(terminators.Span);
            var endIdx = response.IndexOfAny(terminatorChars.ToCharArray());
            return endIdx >= 0 ? response[..endIdx] : response;
        }
        catch (SocketException ex)
        {
            _logger.LogWarning(ex, "UDP read failed from {EndPoint}", _remoteEndPoint);
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public async ValueTask<string?> TryReadExactlyAsync(int count, CancellationToken cancellationToken)
    {
        if (!IsOpen) return null;
        try
        {
            // A mount that stops answering ends the read at ReplyTimeout; the cancel below reads as no reply.
            using var deadline = _timeProvider.CancelAfter(ReplyTimeout);
            using var reply = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            var result = await _client.ReceiveAsync(reply.Token);
            var response = Encoding.GetString(result.Buffer);
            if (response.Length < count)
            {
                _logger.LogWarning("UDP read: expected {Expected} chars, got {Actual} from {EndPoint}", count, response.Length, _remoteEndPoint);
                return null;
            }
            return response[..count];
        }
        catch (SocketException ex)
        {
            _logger.LogWarning(ex, "UDP read failed from {EndPoint}", _remoteEndPoint);
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public async ValueTask<int> TryReadTerminatedRawAsync(Memory<byte> message, ReadOnlyMemory<byte> terminators, CancellationToken cancellationToken)
    {
        var str = await TryReadTerminatedAsync(terminators, cancellationToken);
        if (str is null) return -1;
        return Encoding.GetBytes(str, message.Span);
    }

    public async ValueTask<bool> TryReadExactlyRawAsync(Memory<byte> message, CancellationToken cancellationToken)
    {
        var str = await TryReadExactlyAsync(message.Length, cancellationToken);
        if (str is null) return false;
        return Encoding.GetBytes(str, message.Span) == message.Length;
    }
}

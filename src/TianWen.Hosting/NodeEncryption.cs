using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using LAN.Lib;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Devices;

namespace TianWen.Hosting;

/// <summary>
/// The machine at the other end of an encrypted connection, by the key it proved: a feature of the connection, so of
/// every request and socket that comes over it (<see cref="NodeAccess"/> looks it up in the grants).
/// </summary>
internal sealed record EncryptedPeer(LanPeerKey Key);

/// <summary>The open encrypted connections and the key each proved, so that a revoke can end them (#2995).</summary>
internal sealed class PeerConnections
{
    private readonly ConcurrentDictionary<ConnectionContext, string> _open = new ConcurrentDictionary<ConnectionContext, string>();

    public void Add(ConnectionContext connection, LanPeerKey key) => _open[connection] = key.ToString();

    public void Remove(ConnectionContext connection) => _open.TryRemove(connection, out _);

    /// <summary>
    /// Asks each open connection of a key in <paramref name="keys"/> (its text) to close: once the request on it now is
    /// answered, so a command that has begun goes on, and an event or frame socket ends with it.
    /// </summary>
    public void End(IReadOnlySet<string> keys)
    {
        foreach (var (connection, key) in _open)
        {
            if (keys.Contains(key))
            {
                connection.Features.Get<IConnectionLifetimeNotificationFeature>()?.RequestClose();
            }
        }
    }
}

/// <summary>
/// The encrypted connections of the node's TCP port (#2981): the first byte of a connection says whether it is one, and one
/// that is not goes on as it always did. An encrypted one is opened here, below HTTP, so every route, the event stream and
/// a frame stream run over it unchanged, and <see cref="EncryptedPeer"/> says which machine it is from.
/// <para>A key without a grant gets a connection all the same, on which it is treated as a caller over plain HTTP is, so
/// the connection tells nobody who is paired.</para>
/// </summary>
internal sealed class EncryptedConnections(LanDeviceKeys keys, PeerConnections open, ILogger<EncryptedConnections> logger)
{
    // A connection's limits run on the machine's clock, as Kestrel's own do, never the host's injected one: a clock that is
    // simulated or stepped (a test's, which jumps ahead) would end every connection before its first byte.
    private static readonly TimeProvider WallClock = TimeProvider.System;

    /// <summary>How often a closed connection is worth a line in the log: whoever opens them decides how many there are.</summary>
    private static readonly TimeSpan SayEvery = TimeSpan.FromMinutes(1);

    private long _saidAt;

    /// <summary>Serves one connection: finds out what it is, opens it when it is an encrypted one, and hands it on to HTTP.</summary>
    /// <param name="silent">How long it may be there and say nothing: as long as Kestrel waits for the headers of a request.</param>
    public async Task RunAsync(ConnectionContext connection, ConnectionDelegate next, TimeSpan silent)
    {
        // A node that stops does not wait for a connection that has said nothing.
        var closing = connection.Features.Get<IConnectionLifetimeNotificationFeature>()?.ConnectionClosedRequested ?? CancellationToken.None;
        using var ends = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed, closing);
        byte first;
        using (var late = WallClock.CancelAfter(silent))
        using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(ends.Token, late.Token))
        {
            if (await FirstByteAsync(connection.Transport.Input, waiting.Token).ConfigureAwait(false) is not { } read)
            {
                return;
            }
            first = read;
        }
        if (first != LanSessionStream.FirstByte)
        {
            await next(connection).ConfigureAwait(false);
            return;
        }

        if (await AnswerAsync(connection.Transport, ends.Token).ConfigureAwait(false) is not { } stream)
        {
            return;
        }
        await using (stream.ConfigureAwait(false))
        {
            var plain = connection.Transport;
            var opened = new Opened(
                PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true, useZeroByteReads: true)),
                PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true, minimumBufferSize: 16 * 1024)));
            connection.Features.Set(new EncryptedPeer(stream.Peer));
            connection.Transport = opened;
            open.Add(connection, stream.Peer);
            try
            {
                await next(connection).ConfigureAwait(false);
            }
            finally
            {
                open.Remove(connection);
                connection.Transport = plain;
                await EndAsync(opened).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The first byte of a connection, left there for whoever reads next; null when none came.</summary>
    private static async Task<byte?> FirstByteAsync(PipeReader input, CancellationToken cancellationToken)
    {
        try
        {
            var read = await input.ReadAsync(cancellationToken).ConfigureAwait(false);
            byte? first = read.Buffer.IsEmpty ? null : read.Buffer.FirstSpan[0];
            input.AdvanceTo(read.Buffer.Start);
            return first;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            return null;
        }
    }

    private async Task<LanSessionStream?> AnswerAsync(IDuplexPipe transport, CancellationToken cancellationToken)
    {
        try
        {
            // Null for a node that was never paired: the library answers its hello with an empty frame, so a window that
            // holds the key this machine had before it was set up anew is told so rather than left unanswered.
            var own = keys.Read();
            var stream = await LanSessionStream.AnswerAsync(transport.Input.AsStream(leaveOpen: true), transport.Output.AsStream(leaveOpen: true),
                own, cancellationToken).ConfigureAwait(false);
            if (stream is null)
            {
                Say(LogLevel.Information, own is null
                    ? "it was never paired, so it has no key to answer with"
                    : "it was meant for another key than this node's, or was none", null);
            }
            return stream;
        }
        catch (LanDeviceKeyException ex)
        {
            Say(LogLevel.Warning, ex.Message, ex);
            return null;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The other end went away in the middle, or was too slow.
            return null;
        }
    }

    private void Say(LogLevel level, string why, Exception? exception)
    {
        var now = WallClock.GetTimestamp();
        var last = Interlocked.Read(ref _saidAt);
        if ((last == 0 || WallClock.GetElapsedTime(last, now) >= SayEvery) && Interlocked.CompareExchange(ref _saidAt, now, last) == last)
        {
            logger.Log(level, exception, "Closed an encrypted connection: {Why} (said once a minute at most)", why);
        }
    }

    /// <summary>What is still to be written goes out, when there is somebody to take it.</summary>
    private static async Task EndAsync(Opened opened)
    {
        try
        {
            await opened.Input.CompleteAsync().ConfigureAwait(false);
            await opened.Output.CompleteAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            // The connection was cut: there is nobody left.
        }
    }

    private sealed record Opened(PipeReader Input, PipeWriter Output) : IDuplexPipe;
}

/// <summary>Has a TCP endpoint of the node take encrypted connections beside plain ones.</summary>
public static class NodeEncryptionExtensions
{
    /// <summary>
    /// Puts the encryption below HTTP on this endpoint. The node's TCP endpoint only, never its socket, which is this
    /// machine's own and needs none. Needs the services of <c>AddHostedSession</c>.
    /// </summary>
    public static ListenOptions UseNodeEncryption(this ListenOptions listen)
    {
        var kestrel = listen.KestrelServerOptions;
        listen.Use(next => connection => kestrel.ApplicationServices.GetRequiredService<EncryptedConnections>()
            .RunAsync(connection, next, kestrel.Limits.RequestHeadersTimeout));
        return listen;
    }
}

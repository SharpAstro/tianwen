using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using LAN.Lib;
using Microsoft.Extensions.Logging;
using TianWen.Hosting.Api;
using TianWen.Lib.Devices;

namespace TianWen.RemoteClient
{
    /// <summary>
    /// How a client reaches a node: TCP for a remote rig, the machine's socket for the local node
    /// (docs/plans/hardware-in-the-server.md, "Transport"). Everything above it, <see cref="TianWenNodeClient"/>,
    /// <see cref="TianWenEventStream"/> and <see cref="RemoteSessionMirror"/>, is the same either way: one API, one
    /// client and one test surface.
    /// </summary>
    public sealed class NodeTransport
    {
        // How long a TCP connection to a rig may take, before the encrypted start's own limit (LanSessionStream.StartLimit).
        private static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(10);

        // This machine's key and the rig's: both or neither. With them every connection to the node is encrypted.
        private readonly LanDeviceKey? _own;
        private readonly LanPeerKey? _rig;

        // Where else a rig with a key may be, asked when a connection to the current address did not prove it.
        private readonly Func<IEnumerable<Uri>>? _others;
        private Uri _address;
        private Uri? _proven;
        // The other place last tried (MoveOn), so the next one is the one after it.
        private Uri? _lastOther;

        private NodeTransport(Uri baseAddress, string? socketPath, LanDeviceKey? own = null, LanPeerKey? rig = null,
            Func<IEnumerable<Uri>>? others = null, bool withheld = false)
        {
            BaseAddress = baseAddress;
            _address = baseAddress;
            SocketPath = socketPath;
            _own = own;
            _rig = rig;
            _others = others;
            IsWithheld = withheld;
        }

        /// <summary>
        /// A node on the network, at <paramref name="address"/> (its HTTP root), over plain HTTP: this client sees it and
        /// commands nothing, since a command needs an encrypted connection from a key the node granted (#2981).
        /// </summary>
        public static NodeTransport OverTcp(Uri address) => new NodeTransport(address, socketPath: null);

        /// <summary>
        /// A rig whose key this client holds (#2981), at <paramref name="address"/>: every connection is encrypted to that
        /// key, proving <paramref name="own"/>, and there is no other way to it. A machine at that address that does not
        /// prove the key gets no request (<see cref="LanConnectRefusedException"/>, found in what a failed request or socket
        /// throws). <paramref name="own"/> is the caller's, and outlives the transport.
        /// </summary>
        /// <param name="others">Where else the rig may be, or null. A connection to the current address that does not prove the
        /// key, or gets no answer, moves on at the pace of the caller's reconnects, and stays with the address that proves it.
        /// The one that proved it last (until one has, the address it started at) is tried every second time, these and the
        /// starting address in turn between.</param>
        public static NodeTransport OverTcp(Uri address, LanDeviceKey own, LanPeerKey rig, Func<IEnumerable<Uri>>? others = null) =>
            new NodeTransport(address, socketPath: null, own, rig, others);

        /// <summary>
        /// A rig this computer is paired with whose key cannot be read (#2981): no connection to it is opened, so nothing is
        /// sent to it and nothing is read from it. Only a pairing, which a person asks for, goes to it.
        /// </summary>
        public static NodeTransport Withheld(Uri address) => new NodeTransport(address, socketPath: null, withheld: true);

        /// <summary>The node listening on <paramref name="socketPath"/>, this machine's own, which needs no grant.</summary>
        public static NodeTransport OverSocket(string socketPath) => new NodeTransport(NodeSocket.BaseAddress, socketPath);

        /// <summary>Whether every connection to the node is encrypted to a key this client holds for it.</summary>
        public bool IsEncrypted => _rig is not null;

        /// <summary>Whether no connection is opened to the node, because its key cannot be read.</summary>
        public bool IsWithheld { get; }

        /// <summary>Where the next connection goes: the address this began with, until it moved to another.</summary>
        public Uri Address => Volatile.Read(ref _address);

        /// <summary>The last address that proved the rig's key, or null until one has.</summary>
        public Uri? ProvenAddress => Volatile.Read(ref _proven);

        /// <summary>
        /// The client a pairing talks to this node through (<see cref="PairingClient"/>), the caller's to dispose: no
        /// redirect, no proxy, and no more of an answer than <see cref="PairingClient.MostOfAnAnswer"/>. It goes encrypted
        /// when this transport does, except with <paramref name="overPlain"/>: only for a rig that answered with another
        /// key, and only because a person asked to pair with it again.
        /// </summary>
        public PairingClient CreatePairingClient(ITimeProvider timeProvider, bool overPlain = false)
        {
            if (SocketPath is not null)
            {
                throw new InvalidOperationException("A client on this machine needs no pairing");
            }
            SocketsHttpHandler? handler = _rig is not null && !overPlain
                ? CreateEncryptedHandler(DecompressionMethods.None)
                : CreatePlainHandler(DecompressionMethods.None);
            try
            {
                var client = new PairingClient(handler, Address, timeProvider);
                handler = null;
                return client;
            }
            finally
            {
                handler?.Dispose();
            }
        }

        /// <summary>The root every request is made against. For a socket, only its host reaches the node.</summary>
        public Uri BaseAddress { get; }

        /// <summary>The socket the node listens on, or null for a node reached over TCP.</summary>
        public string? SocketPath { get; }

        /// <summary>
        /// An HTTP client for <see cref="TianWenNodeClient"/>, the caller's to dispose. Its timeout is only the
        /// backstop; the per-request budgets in <see cref="NodeTimeouts"/> are what bite.
        /// </summary>
        public HttpClient CreateHttpClient()
        {
            // Handed to the client, which disposes it. Nulled once it is, the form CA2000 can follow.
            // Over TCP a client takes a linear frame compressed (P4 part 3 of docs/plans/hardware-in-the-server.md):
            // on WiFi or 100 Mbit that roughly halves a frame's transfer. The socket never asks, since there a copy is
            // cheaper than any codec, and the node never compresses a frame there anyway.
            SocketsHttpHandler? handler = CreateOwnHandler(DecompressionMethods.Brotli | DecompressionMethods.GZip);
            try
            {
                var client = new HttpClient(handler) { BaseAddress = BaseAddress, Timeout = NodeTimeouts.ClientBackstop };
                handler = null;
                return client;
            }
            finally
            {
                handler?.Dispose();
            }
        }

        /// <summary>The handler that carries this transport's connections; the caller's to dispose.</summary>
        private SocketsHttpHandler CreateOwnHandler(DecompressionMethods decompression = DecompressionMethods.None)
        {
            if (SocketPath is { } path)
            {
                return NodeSocket.CreateHandler(path);
            }
            if (IsWithheld)
            {
                return CreateWithheldHandler();
            }
            return _rig is not null ? CreateEncryptedHandler(decompression) : CreatePlainHandler(decompression);
        }

        // No request to a rig follows a redirect or asks a proxy: either would take it, with what it carries, somewhere else.
        private static SocketsHttpHandler CreatePlainHandler(DecompressionMethods decompression) => new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = decompression,
            ConnectTimeout = ConnectLimit,
        };

        private static SocketsHttpHandler CreateWithheldHandler() => new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = static (_, _) => throw new System.IO.IOException("This rig's key cannot be read, so nothing is sent to it"),
        };

        /// <summary>
        /// A handler whose every connection is encrypted to the rig's key: none goes out before the rig has proved it, and no
        /// proxy is asked, since it would be connected to in the rig's place. The caller's to dispose.
        /// </summary>
        private SocketsHttpHandler CreateEncryptedHandler(DecompressionMethods decompression)
        {
            var own = _own ?? throw new InvalidOperationException("No key of this machine to prove");
            var rig = _rig ?? throw new InvalidOperationException("No key of the rig to ask for");
            return new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = decompression,
                ConnectTimeout = ConnectLimit + LanSessionStream.StartLimit + TimeSpan.FromSeconds(1),
                ConnectCallback = async (context, cancellationToken) =>
                {
                    var at = Address;
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(new DnsEndPoint(at.IdnHost, at.Port), cancellationToken).ConfigureAwait(false);
                        var stream = await LanSessionStream.AskAsync(new NetworkStream(socket, ownsSocket: true), own, rig, cancellationToken).ConfigureAwait(false);
                        Volatile.Write(ref _proven, at);
                        return stream;
                    }
                    catch
                    {
                        socket.Dispose();
                        MoveOn(at);
                        throw;
                    }
                },
            };
        }

        // The next place the rig may be, after <paramref name="failed"/>. Back to the one that last proved its key after
        // every other one, so however many addresses are announced it is never more than one attempt away; the others in
        // turn between. Another attempt that moved on already is left as it is.
        private void MoveOn(Uri failed)
        {
            if (_others is null)
            {
                return;
            }
            var anchor = ProvenAddress ?? BaseAddress;
            var next = anchor;
            if (failed == anchor)
            {
                var others = _others().Append(BaseAddress).Where(at => at != anchor).Distinct().ToArray();
                if (others.Length == 0)
                {
                    return;
                }
                var after = Volatile.Read(ref _lastOther) is { } last ? Array.IndexOf(others, last) : -1;
                next = others[(after + 1) % others.Length];
            }
            if (Interlocked.CompareExchange(ref _address, next, failed) == failed && next != anchor)
            {
                Volatile.Write(ref _lastOther, next);
            }
        }

        /// <summary>The node's event stream over the same transport, the caller's to dispose.</summary>
        public TianWenEventStream CreateEventStream(ITimeProvider timeProvider, ILogger logger)
        {
            // The handler is handed to the invoker, and the invoker to the stream, which disposes it with itself.
            SocketsHttpHandler? handler = CreateOwnHandler();
            HttpMessageInvoker? invoker = null;
            try
            {
                invoker = new HttpMessageInvoker(handler);
                handler = null;
                var stream = new TianWenEventStream(BaseAddress, timeProvider, logger, invoker: invoker);
                invoker = null;
                return stream;
            }
            finally
            {
                invoker?.Dispose();
                handler?.Dispose();
            }
        }

        /// <summary>
        /// Opens <paramref name="source"/> (a <see cref="Hosting.Dto.FrameSources"/> name the node streams) as a
        /// <see cref="NodeFrameStream"/>, over the same transport; the caller's to dispose. Over this machine's socket it asks
        /// for the frames in shared memory (P4b of docs/plans/hardware-in-the-server.md, #932), which the node may decline.
        /// The stream closes within a budget on <paramref name="timeProvider"/>.
        /// </summary>
        public Task<NodeFrameStream> OpenFrameStreamAsync(string source, ITimeProvider timeProvider, CancellationToken cancellationToken)
            => OpenFrameStreamAsync(source, sharedMemory: SocketPath is not null, timeProvider, cancellationToken);

        /// <summary>
        /// Opens <paramref name="source"/> as <see cref="OpenFrameStreamAsync(string, ITimeProvider, CancellationToken)"/> does, asking for
        /// shared memory only when <paramref name="sharedMemory"/> says so (a measurement of either carrier). A node reached
        /// over TCP never offers it.
        /// </summary>
        public async Task<NodeFrameStream> OpenFrameStreamAsync(string source, bool sharedMemory, ITimeProvider timeProvider, CancellationToken cancellationToken)
        {
            var endpoint = WebSocketUri(BaseAddress, FrameStreamWire.PathOf(source),
                sharedMemory && SocketPath is not null ? $"{FrameStreamWire.CarrierQuery}={FrameStreamWire.SharedMemory}" : null);
            // The handler is handed to the invoker, which disposes it, and the invoker and the socket to the stream: each nulled
            // once handed on, the form CA2000 can follow.
            SocketsHttpHandler? handler = CreateOwnHandler();
            HttpMessageInvoker? invoker = null;
            ClientWebSocket? socket = null;
            try
            {
                invoker = new HttpMessageInvoker(handler);
                handler = null;
                socket = new ClientWebSocket();
                await socket.ConnectAsync(endpoint, invoker, cancellationToken).ConfigureAwait(false);
                var stream = new NodeFrameStream(socket, invoker, timeProvider, sharedMemory && SocketPath is not null);
                socket = null;
                invoker = null;
                return stream;
            }
            finally
            {
                socket?.Dispose();
                invoker?.Dispose();
                handler?.Dispose();
            }
        }

        /// <summary>The <c>ws://</c> (or <c>wss://</c>) form of <paramref name="path"/> on the node at <paramref name="baseAddress"/>.</summary>
        internal static Uri WebSocketUri(Uri baseAddress, string path, string? query = null)
            => new UriBuilder(baseAddress)
            {
                Scheme = baseAddress.Scheme is "https" or "wss" ? "wss" : "ws",
                Path = path,
                Query = query ?? string.Empty,
                Fragment = string.Empty,
            }.Uri;

        /// <summary>Where the node is, for a log line or a message: the socket's path, or the address.</summary>
        public override string ToString() => SocketPath ?? BaseAddress.ToString();
    }
}

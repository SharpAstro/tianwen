using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using LAN.Lib;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TianWen.Hosting;
using TianWen.Hosting.Api;
using TianWen.Hosting.Dto;
using TianWen.Hosting.WebSocket;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing;
using TianWen.RemoteClient;
using TianWen.UI.Abstractions;
using Xunit;
using static TianWen.Lib.Tests.Functional.NodeWait;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// The encrypted connections of the node's TCP port (#2981): a client with a granted key commands and hears over one, a
/// key without a grant is as a caller over plain HTTP, and a client that holds a rig's key sends nothing to a machine that
/// does not prove it.
/// </summary>
[Collection("Hosting")]
public sealed class EncryptedConnectionTests(ITestOutputHelper outputHelper) : IDisposable
{
    private static readonly FakeDevice Camera = new FakeDevice(DeviceType.Camera, 1);

    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static NodeAccess Access(NodeHarness node) => node.App.Services.GetRequiredService<NodeAccess>();

    private static EventHub Hub(NodeHarness node) => node.App.Services.GetRequiredService<EventHub>();

    private static LanPeerKey RigKey(NodeHarness node) => node.App.Services.GetRequiredService<LanDeviceKeys>().Read().ShouldNotBeNull().Public;

    /// <summary>The transport of a client that holds <paramref name="own"/> and the node's key, granted or not.</summary>
    private static NodeTransport As(NodeHarness node, LanDeviceKey own) => NodeTransport.OverTcp(node.Transport.BaseAddress, own, RigKey(node));

    [Fact(Timeout = 60_000)]
    public async Task AGrantedKeyCommandsReadsFramesAndHoldsItsEventSocket()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        await node.ActivateRigAsync(Camera, mount: null, ct);
        // The harness's own transport: a granted key, talking to the node's key only.
        await using var window = await NodeWindow.OpenAsync(node, outputHelper, ct);
        var client = NodeTestClients.ClientOf(node.Client);

        (await client.GetNodeAsync(ct)).Value.ShouldNotBeNull().CallerMayCommand.ShouldBeTrue();
        var started = await client.StartPlanetaryAsync(new PlanetaryRequestDto(), ct);
        started.IsSuccess.ShouldBeTrue(started.Error);
        await using var stream = await node.Transport.OpenFrameStreamAsync(FrameSources.PlanetaryLive, SystemTimeProvider.Instance, ct);
        var (_, frame) = (await stream.ReadAsync(new FrameReader(), ct)).ShouldNotBeNull("the stream is open while the capture runs");
        (frame.Width, frame.Height).ShouldBe((640, 320));
        frame.Release();

        Hub(node).CommandingClientCount.ShouldBe(1, "the event socket counts as one that may command");
    }

    [Fact(Timeout = 60_000)]
    public async Task AKeyWithoutAGrantReadsAndCommandsNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        using var stranger = LanDeviceKey.Create();
        using var http = As(node, stranger).CreateHttpClient();
        var client = NodeTestClients.ClientOf(http);

        (await client.GetNodeAsync(ct)).Value.ShouldNotBeNull().CallerMayCommand.ShouldBeFalse("a read needs nothing, a command a grant");
        using var abort = await http.PostAsync("api/v1/session/abort", content: null, ct);
        abort.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact(Timeout = 60_000)]
    public async Task APlainAndAnEncryptedConnectionWorkSideBySideOnOnePort()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        using var plain = NodeTransport.OverTcp(node.Transport.BaseAddress).CreateHttpClient();

        var both = await Task.WhenAll(
            NodeTestClients.ClientOf(plain).GetNodeAsync(ct),
            NodeTestClients.ClientOf(node.Client).GetNodeAsync(ct));

        both[0].Value.ShouldNotBeNull().CallerMayCommand.ShouldBeFalse();
        both[1].Value.ShouldNotBeNull().CallerMayCommand.ShouldBeTrue();
        using var refused = await plain.PostAsync("api/v1/session/abort", content: null, ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact(Timeout = 60_000)]
    public async Task ARevokeCountsFromTheNextRequestAndEndsAnOpenEventSocket()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        using var laptopKey = LanDeviceKey.Create();
        var granted = await Access(node).GrantAsync("Laptop", laptopKey.Public, ct);
        var transport = As(node, laptopKey);
        using var http = transport.CreateHttpClient();
        var laptop = NodeTestClients.ClientOf(http);
        await using var events = await AttachedAsync(node, transport, ct);
        (await laptop.AbortSessionAsync(ct)).StatusCode.ShouldNotBe(401);

        // Pairing again replaces the grant of the key: the socket goes on counting, since it is the key that is asked.
        var again = await Access(node).GrantAsync("Laptop again", laptopKey.Public, ct);
        again.Id.ShouldNotBe(granted.Id);
        Hub(node).CommandingClientCount.ShouldBe(1);

        // The stream connects again afterwards, as a caller over plain HTTP, so the end is heard as it happens.
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        events.ConnectedChanged += (_, connected) =>
        {
            if (!connected)
            {
                ended.TrySetResult();
            }
        };

        (await Access(node).RevokeAsync(again.Id, ct)).ShouldNotBeNull();

        Hub(node).CommandingClientCount.ShouldBe(0, "its socket's key is no longer granted");
        await ended.Task.WaitAsync(ct);

        // Over a connection made after the revoke. The one from before is being closed just now, and a request sent into it
        // is lost and answered by nobody (a 503): one of 300 was, on Windows, and the leg of release run 6674.
        using var httpAfter = transport.CreateHttpClient();
        var laptopAfter = NodeTestClients.ClientOf(httpAfter);
        (await laptopAfter.AbortSessionAsync(ct)).StatusCode.ShouldBe(401);
        (await laptopAfter.GetNodeAsync(ct)).Value.ShouldNotBeNull().CallerMayCommand.ShouldBeFalse();
    }

    [Fact(Timeout = 60_000)]
    public async Task ARevokeEndsAnOpenFrameSocket()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        await node.ActivateRigAsync(Camera, mount: null, ct);
        using var laptopKey = LanDeviceKey.Create();
        var grant = await Access(node).GrantAsync("Laptop", laptopKey.Public, ct);
        var transport = As(node, laptopKey);
        using var http = transport.CreateHttpClient();
        var started = await NodeTestClients.ClientOf(http).StartPlanetaryAsync(new PlanetaryRequestDto(), ct);
        started.IsSuccess.ShouldBeTrue(started.Error);
        await using var stream = await transport.OpenFrameStreamAsync(FrameSources.PlanetaryLive, SystemTimeProvider.Instance, ct);
        var reader = new FrameReader();
        var (_, first) = (await stream.ReadAsync(reader, ct)).ShouldNotBeNull("the stream is open while the capture runs");
        first.Release();

        (await Access(node).RevokeAsync(grant.Id, ct)).ShouldNotBeNull();

        // The capture goes on, so only the socket's end ends the frames: what was already on the way is read first.
        try
        {
            while (await stream.ReadAsync(reader, ct) is { } next)
            {
                next.Frame.Release();
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException)
        {
            // Cut rather than closed, which is an end too.
        }
    }

    /// <summary>A started event stream over <paramref name="transport"/>, once both sides say it is attached.</summary>
    private async Task<TianWenEventStream> AttachedAsync(NodeHarness node, NodeTransport transport, CancellationToken ct)
    {
        var events = transport.CreateEventStream(SystemTimeProvider.Instance, NullLogger.Instance);
        events.Start(ct);
        await UntilAsync("the laptop attached", _ => ValueTask.FromResult((Hub(node).CommandingClientCount == 1 && events.IsConnected,
            $"{Hub(node).CommandingClientCount} commanding, connected {events.IsConnected}")), ct);
        return events;
    }

    [Fact(Timeout = 60_000)]
    public async Task AHostWithAnotherKeyGetsNoRequestAndTheClientSaysWhich()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var other = await CountingHost.StartAsync(this, encrypted: true, hasKey: true, ct);

        await RefusedAsync(other, LanConnectRefusal.AnotherKey, NodeContactRefusal.AnotherKey, "does not hold the key", ct);
    }

    [Fact(Timeout = 60_000)]
    public async Task ARigThatWasNeverPairedIsSaidToHoldAnotherKey()
    {
        // A rig set up anew has no key yet: the window that holds its old one is told so, not left unanswered.
        var ct = TestContext.Current.CancellationToken;
        await using var fresh = await CountingHost.StartAsync(this, encrypted: true, hasKey: false, ct);

        await RefusedAsync(fresh, LanConnectRefusal.AnotherKey, NodeContactRefusal.AnotherKey, "does not hold the key", ct);
    }

    [Fact(Timeout = 60_000)]
    public async Task AHostThatAnswersPlainHttpGetsNoRequestAndTheClientSaysSo()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var older = await CountingHost.StartAsync(this, encrypted: false, hasKey: false, ct);

        await RefusedAsync(older, LanConnectRefusal.NotEncrypted, NodeContactRefusal.NotEncrypted, "older than the pairing", ct);
    }

    /// <summary>
    /// Asks <paramref name="host"/> with a client that holds another machine's key as the rig's: each way in is refused
    /// with <paramref name="why"/>, the rig's view says so, and no request reached the host.
    /// </summary>
    private async Task RefusedAsync(CountingHost host, LanConnectRefusal why, NodeContactRefusal said, string words, CancellationToken ct)
    {
        using var own = LanDeviceKey.Create();
        using var theRigs = LanDeviceKey.Create();
        var transport = NodeTransport.OverTcp(host.Address, own, theRigs.Public);
        using var http = transport.CreateHttpClient();
        var client = NodeTestClients.ClientOf(http);

        var asked = await client.GetNodeAsync(ct);
        asked.StatusCode.ShouldBe(503);
        asked.Refusal.ShouldBe(why, asked.Error);

        var command = await client.AbortSessionAsync(ct);
        command.Refusal.ShouldBe(why, command.Error);

        var frames = await Should.ThrowAsync<Exception>(() => transport.OpenFrameStreamAsync(FrameSources.PlanetaryLive, SystemTimeProvider.Instance, ct));
        LanConnectRefusedException.In(frames).ShouldNotBeNull(frames.ToString()).Why.ShouldBe(why);

        await using var events = transport.CreateEventStream(SystemTimeProvider.Instance, NullLogger.Instance);
        await using var mirror = new RemoteSessionMirror(client, events, SystemTimeProvider.Instance, FakeExternal.CreateLogger(outputHelper));
        await mirror.PollOnceAsync(ct);
        mirror.Contact.State.ShouldBe(NodeContactState.NotAnswering);
        mirror.Contact.Refusal.ShouldBe(said);
        RemoteRigActions.DescribeContact(mirror.Contact, binding: null, DateTimeOffset.UtcNow).ShouldNotBeNull().ShouldContain(words);

        // The event socket goes over the same handler: two tries of it have had their answer once a third begins.
        var before = host.Connections;
        events.Start(ct);
        await UntilAsync("the event stream to have tried twice", _ => ValueTask.FromResult((host.Connections >= before + 2,
            $"{host.Connections - before} connections")), ct);
        events.IsConnected.ShouldBeFalse();

        host.Requests.ShouldBe(0, "a machine that does not prove the rig's key gets no request");
    }

    [Fact(Timeout = 20_000)]
    public async Task AConnectionThatSaysNothingEndsAfterTheHeadersLimit()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await CountingHost.StartAsync(this, encrypted: true, hasKey: true, ct, headersTimeout: TimeSpan.FromSeconds(1));
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, host.Address.Port, ct);

        var read = await socket.ReceiveAsync(new byte[1], ct);

        read.ShouldBe(0, "the node closed it");
        host.Requests.ShouldBe(0);
    }

    [Fact(Timeout = 20_000)]
    public async Task AStoppingNodeDoesNotWaitForAConnectionThatSaysNothing()
    {
        // The headers limit is 30 s by default, past this test's own: a node that waited for the connection would time out.
        var ct = TestContext.Current.CancellationToken;
        await using var host = await CountingHost.StartAsync(this, encrypted: true, hasKey: true, ct);
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, host.Address.Port, ct);
        await UntilAsync("the connection to be accepted", _ => ValueTask.FromResult((host.Connections >= 1, $"{host.Connections}")), ct);

        await host.StopAsync(ct);

        (await socket.ReceiveAsync(new byte[1], ct)).ShouldBe(0);
    }

    /// <summary>A bare host on a loopback port that counts the connections it took and the requests that reached its pipeline.</summary>
    private sealed class CountingHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private int _connections;
        private int _requests;

        private CountingHost(WebApplication app) => _app = app;

        public int Connections => Volatile.Read(ref _connections);

        public int Requests => Volatile.Read(ref _requests);

        public Uri Address => new Uri(_app.Urls.First());

        /// <param name="encrypted">Takes encrypted connections as a node does; false answers plain HTTP only.</param>
        /// <param name="hasKey">Has a key of its own, one the client does not hold.</param>
        public static async Task<CountingHost> StartAsync(EncryptedConnectionTests test, bool encrypted, bool hasKey, CancellationToken ct,
            TimeSpan? headersTimeout = null)
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            var external = new FakeExternal(test.OutputHelper, test._folders.Create("twec_"));
            builder.Services.AddSingleton<IExternal>(external);
            builder.Services.AddSingleton<SharpAstro.AppShell.ICredentialStore>(new SharpAstro.AppShell.FileCredentialStore(
                Path.Combine(external.AppDataFolder.FullName, "Secrets")));
            builder.Services.AddDeviceKeys();
            builder.Services.AddSingleton<PeerConnections>();
            builder.Services.AddSingleton<EncryptedConnections>();

            CountingHost? host = null;
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                // A short one, so a plain server answers a hello that holds no line end well within the asker's patience.
                kestrel.Limits.RequestHeadersTimeout = headersTimeout ?? (encrypted ? kestrel.Limits.RequestHeadersTimeout : TimeSpan.FromSeconds(2));
                kestrel.Listen(IPAddress.Loopback, 0, listen =>
                {
                    listen.Use(next => connection =>
                    {
                        Interlocked.Increment(ref host!._connections);
                        return next(connection);
                    });
                    if (encrypted)
                    {
                        listen.UseNodeEncryption();
                    }
                });
            });

            var app = builder.Build();
            host = new CountingHost(app);
            app.Use(async (context, next) =>
            {
                Interlocked.Increment(ref host._requests);
                await next(context);
            });
            if (hasKey)
            {
                await app.Services.GetRequiredService<LanDeviceKeys>().ReadOrMakeAsync(ct);
            }
            await app.StartAsync(ct);
            return host;
        }

        public Task StopAsync(CancellationToken ct) => _app.StopAsync(ct);

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }

    private ITestOutputHelper OutputHelper => outputHelper;
}

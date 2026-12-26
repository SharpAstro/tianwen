using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LAN.Lib;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SharpAstro.AppShell;
using Shouldly;
using TianWen.Hosting.Api;
using TianWen.Hosting.Dto;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;
using TianWen.RemoteClient;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// What a window takes for a rig it is paired with is the rig that proves its key, and nothing else (#2981): what answers
/// over plain HTTP is only watched, a rig is chosen by its binding or its node id and never by its name, a paired rig
/// whose key cannot be read is sent nothing, no redirect is followed, and the rig is looked for at each address it may have.
/// </summary>
[Collection("Hosting")]
public sealed class PairedRigByKeyTests(ITestOutputHelper outputHelper) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    [Fact(Timeout = 60_000)]
    public async Task AHostThatSaysOverPlainHttpThatTheCallerMayCommandIsOnlyWatchedAndGetsNoCommand()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = await GuiNodeHarness.StartAsync(outputHelper, ct);
        await using var host = await FakeHost.StartAsync(context => AnswerAsNodeAsync(context, "liar-node", StatusCodes.Status200OK), ct);
        var binding = new RemoteRigBinding { BindingId = Guid.NewGuid(), NodeId = "liar-node", Alias = "Liar", LastAddress = host.Address.ToString() };
        await using var rig = Connect(binding, Keys(), h.Contexts, ct);
        h.Handler.Rigs.Upsert(binding);
        h.Handler.Rigs.Attach(rig);
        h.Contexts.Activate(rig.Context);

        await rig.RefreshAccessNowAsync(ct);
        h.Post(new SkyMapSlewToObjectSignal("Near the pole", 0, 85, Index: null, ObjectType.Unknown));
        await h.UntilSettledAsync(ct);

        rig.MayCommand.ShouldBeFalse();
        RigSharing.Of(rig).Offer(isOnline: true).ShouldBe("Ask to control");
        h.ShouldHaveRefused("needs control of it: ask its owner for it");
        host.Requests.ShouldContain("GET /api/v1/node", "it is watched");
        host.Requests.ShouldAllBe(request => request.StartsWith("GET ", StringComparison.Ordinal) && !request.EndsWith("/node/access", StringComparison.Ordinal));
    }

    [Fact(Timeout = 90_000)]
    public async Task ASecondHostUnderThePairedRigsNameHasACardOfItsOwnAndWhatIsOnShowStaysWithThePairedOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var peers = new Peers();
        await using var h = await GuiNodeHarness.StartAsync(outputHelper, ct, peers: peers);
        var (_, paired, _) = await h.ConnectRigAsync(outputHelper, ct);
        var address = paired.Address;
        await using var second = await NodeHarness.StartAsync(outputHelper, ct);
        var secondId = await NodeIdOfAsync(second, ct);
        peers.Announce(secondId, "Observatory", second.Transport.BaseAddress);

        h.Contexts.Active.ShouldBeSameAs(paired.Context, "an announcement moves nothing");
        h.Post(new SelectRemoteRigSignal(NodeId: secondId));
        await h.UntilAsync("the second host to be bound", () => h.Handler.Rigs.Bindings.Length == 2 && h.Handler.Rigs.Connections.Count == 2, ct);

        var other = h.Handler.Rigs.Bindings.Single(b => b.NodeId == secondId);
        other.Paired.ShouldBeFalse();
        var cards = HomeBoard.BuildCards(h.Contexts, h.Handler.Rigs, h.AppState, DateTimeOffset.UtcNow);
        var titles = cards.Select(static c => c.Title).ToArray();
        titles.Distinct(StringComparer.OrdinalIgnoreCase).Count().ShouldBe(titles.Length, "no two rigs under one title");
        cards.Single(c => c.BindingId == paired.Binding.BindingId).Title.ShouldBe("Observatory");
        h.Handler.Rigs.Find(paired.Binding.BindingId).ShouldBeSameAs(paired);
        paired.Address.ShouldBe(address);

        h.Post(new SelectRemoteRigSignal(paired.Binding.BindingId));
        await h.UntilAsync("the paired rig to be on show again", () => ReferenceEquals(h.Contexts.Active, paired.Context), ct);
        h.Handler.Rigs.Find(paired.Binding.BindingId).ShouldBeSameAs(paired);
    }

    [Fact(Timeout = 60_000)]
    public async Task APairedRigWhoseKeyCannotBeReadIsSentNothingAndOffersToPairAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var binding = new RemoteRigBinding
        {
            BindingId = Guid.NewGuid(),
            NodeId = "paired-node",
            Alias = "Observatory",
            LastAddress = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/",
            Paired = true,
        };
        await using var rig = Connect(binding, Keys(), new ViewContexts(), ct);

        await rig.RefreshAccessNowAsync(ct);
        (await rig.Client.AbortSessionAsync(ct)).IsSuccess.ShouldBeFalse();

        listener.Pending().ShouldBeFalse("no connection is opened, not even to watch");
        rig.MayCommand.ShouldBeFalse();
        rig.Mirror.Contact.Refusal.ShouldBe(NodeContactRefusal.NoKey);
        RemoteRigActions.DescribeContact(rig.Mirror.Contact, binding, DateTimeOffset.UtcNow).ShouldNotBeNull().ShouldContain("pair again");
        RigSharing.Of(rig).Offer(isOnline: false).ShouldBe("Pair again");

        // Only the press goes over a plain connection.
        using var end = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var asking = rig.AskForControlAsync("laptop", end.Token);
        using (var reached = await listener.AcceptTcpClientAsync(ct))
        {
            reached.Connected.ShouldBeTrue();
        }
        await end.CancelAsync();
        try
        {
            (await asking).ShouldBeFalse();
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task AnAnswerThatRedirectsIsNotFollowed()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await FakeHost.StartAsync(context =>
        {
            if (context.Request.Path == "/api/v1/node")
            {
                context.Response.Headers.Location = "/elsewhere";
                return AnswerAsNodeAsync(context, "moved-node", StatusCodes.Status307TemporaryRedirect);
            }
            return AnswerAsNodeAsync(context, "elsewhere-node", StatusCodes.Status200OK);
        }, ct);
        using var http = NodeTransport.OverTcp(host.Address).CreateHttpClient();

        var answer = await NodeTestClients.ClientOf(http).GetNodeAsync(ct);

        answer.IsSuccess.ShouldBeFalse("whatever the answer that redirects says beside it");
        answer.StatusCode.ShouldBe(StatusCodes.Status307TemporaryRedirect);
        host.Requests.ShouldBe(["GET /api/v1/node"]);
    }

    [Fact(Timeout = 90_000)]
    public async Task APairedRigIsLookedForAtEachAddressItMayHaveAndTheOneThatProvesTheKeyIsTaken()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        // Another node at the address the binding has: it answers, with a key of its own.
        await using var other = await NodeHarness.StartAsync(outputHelper, ct);
        var nodeId = await NodeIdOfAsync(node, ct);
        var keys = Keys();
        await keys.OwnForPairingAsync(ct);
        keys.Keep(nodeId, (await node.App.Services.GetRequiredService<LanDeviceKeys>().ReadOrMakeAsync(ct)).Public);
        var binding = new RemoteRigBinding
        {
            BindingId = Guid.NewGuid(),
            NodeId = nodeId,
            Alias = "Observatory",
            LastAddress = other.Transport.BaseAddress.ToString(),
            Paired = true,
        };
        var peers = new Peers();
        peers.Announce(nodeId, "Observatory", node.Transport.BaseAddress);
        await using var rig = RemoteRigConnection.TryConnect(binding, new ViewContexts(), peers, keys, SystemTimeProvider.Instance,
            NullLogger.Instance, ct).ShouldNotBeNull();
        rig.Address.ShouldBe(other.Transport.BaseAddress, "an announcement alone moves nothing");

        await NodeWait.UntilAsync("the rig to be found where its key is proven", _ => ValueTask.FromResult((
            rig.Mirror.Contact.State == NodeContactState.Answering,
            $"{rig.Mirror.Contact.State} {rig.Mirror.Contact.Refusal} at {rig.Address}")), ct);

        rig.Address.Port.ShouldBe(node.Transport.BaseAddress.Port);
        rig.BindingAsReached().LastAddress.ShouldBe(rig.Address.ToString());
    }

    private RigKeys Keys()
    {
        var folder = _folders.Create("window");
        return new RigKeys(new FileCredentialStore(folder.CreateSubdirectory("Secrets").FullName), folder, SystemTimeProvider.Instance, NullLogger.Instance);
    }

    private static RemoteRigConnection Connect(RemoteRigBinding binding, RigKeys keys, ViewContexts contexts, CancellationToken ct) =>
        RemoteRigConnection.TryConnect(binding, contexts, peers: null, keys, SystemTimeProvider.Instance, NullLogger.Instance, ct).ShouldNotBeNull();

    private static async Task<string> NodeIdOfAsync(NodeHarness node, CancellationToken ct) =>
        (await NodeTestClients.ClientOf(node.Client).GetNodeAsync(ct)).Value.ShouldNotBeNull().NodeId;

    // A node's answer to GET /api/v1/node, saying the caller may command, under whatever status it is given.
    private static Task AnswerAsNodeAsync(HttpContext context, string nodeId, int status)
    {
        var info = new NodeInfoDto { NodeId = nodeId, Version = "1", WireVersion = NodeWire.Version, CallerMayCommand = true };
        context.Response.StatusCode = context.Request.Path == "/api/v1/node" ? status : StatusCodes.Status404NotFound;
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(JsonSerializer.Serialize(ResponseEnvelope<NodeInfoDto>.Ok(info),
            HostingJsonContext.Default.ResponseEnvelopeNodeInfoDto), context.RequestAborted);
    }

    /// <summary>A plain HTTP host on loopback that writes down every request.</summary>
    private sealed class FakeHost : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private FakeHost(WebApplication app) => _app = app;

        public Uri Address => new Uri(_app.Urls.First());

        public ConcurrentQueue<string> Requests { get; } = new ConcurrentQueue<string>();

        public static async Task<FakeHost> StartAsync(RequestDelegate answer, CancellationToken ct)
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            var host = new FakeHost(app);
            app.Run(context =>
            {
                host.Requests.Enqueue($"{context.Request.Method} {context.Request.Path}");
                return answer(context);
            });
            await app.StartAsync(ct);
            return host;
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    /// <summary>A peer table a test announces into.</summary>
    private sealed class Peers : IPeerTable
    {
        private ImmutableArray<LanPeer> _peers = [];

        public string NodeId => "this-window";

        IReadOnlyList<LanPeer> IPeerTable.Peers => _peers;

        public IReadOnlyList<LanPeer> PeersOf(string service) =>
            [.. _peers.Where(p => string.Equals(p.Service, service, StringComparison.OrdinalIgnoreCase))];

        public event Action? Changed;

        public void Announce(string nodeId, string name, Uri at)
        {
            ImmutableInterlocked.Update(ref _peers, static (peers, peer) => peers.Add(peer),
                new LanPeer(nodeId, RemoteRigConnection.NodeServiceName, name, new IPEndPoint(IPAddress.Parse(at.Host), at.Port), nodeId,
                    "SHED-PC", 1, new Dictionary<string, string>(), DateTimeOffset.UtcNow));
            Changed?.Invoke();
        }
    }
}

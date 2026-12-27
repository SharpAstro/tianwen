using DIR.Lib;
using LAN.Lib;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SharpAstro.AppShell;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Hosting;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;
using TianWen.RemoteClient;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// This computer's view is its node (P6 part 2 of docs/plans/hardware-in-the-server.md, #936): the GUI and the TUI find or
/// start the machine's node and read it as they read a rig, its active profile being the app's. Over a real node on its own
/// socket, which is what a client of this machine reaches.
/// </summary>
[Collection("NodeProcesses")]
public class LocalNodeConnectionTests(ITestOutputHelper outputHelper) : IDisposable
{
    /// <summary>The temporary folders this test made, deleted after it (#1197).</summary>
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private string NewSocketPath() => Path.Combine(_folders.Create("tws").FullName, "node.sock");

    private sealed class Client : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();

        public Client(ITestOutputHelper output, IPeerTable? peers = null)
        {
            var catalog = Substitute.For<ICelestialObjectDB>();
            catalog.DeepSkyCoordinateGrid.Returns(new RaDecIndex());
            catalog.AllObjectIndices.Returns(new HashSet<CatalogIndex>());
            _services = new ServiceCollection()
                .AddSingleton<IExternal>(new FakeExternal(output))
                .AddSingleton<ITimeProvider>(SystemTimeProvider.Instance)
                .AddLogging()
                .AddSingleton<ViewerState>()
                .AddSingleton<PlanetaryCaptureController>()
                .AddSingleton<LiveViewController>()
                .AddSingleton<GuideLoopController>()
                .AddSingleton(catalog)
                .BuildServiceProvider();
            AppState = new GuiAppState { PeerTable = peers };
            Handler = new AppSignalHandler(_services, AppState, new PlannerState(), new SessionTabState(), new EquipmentTabState(),
                Contexts, new SkyMapState(), Bus, Tracker, _cts, _cts.Token, _services.GetRequiredService<IExternal>());
        }

        public GuiAppState AppState { get; }
        public ViewContexts Contexts { get; } = new ViewContexts();
        public BackgroundTaskTracker Tracker { get; } = new BackgroundTaskTracker();
        public SignalBus Bus { get; } = new SignalBus();
        public AppSignalHandler Handler { get; }

        /// <summary>
        /// Connects to the node on <paramref name="socketPath"/>, and only connects: a named socket starts no node. In the mode
        /// of the harness's node (not local-only) unless told otherwise, whatever the test process's environment says.
        /// </summary>
        public Task ConnectAsync(string socketPath, string? requestedProfile, CancellationToken ct, LocalOnlyMode? localOnly = null) =>
            Handler.ConnectLocalNodeAsync(new LocalNodeOptions { NamedSocket = socketPath, AnotherAccountProbe = null, LocalOnly = localOnly ?? LocalOnlyMode.Off },
                requestedProfile, includeFake: false, ct);

        /// <summary>Connects with no node on the socket, so to the one under another account that answers at <paramref name="address"/>.</summary>
        public Task ConnectOverTcpAsync(string socketPath, Uri address, string? requestedProfile, CancellationToken ct) =>
            Handler.ConnectLocalNodeAsync(new LocalNodeOptions { SocketPath = socketPath, AnotherAccountProbe = address, LocalOnly = LocalOnlyMode.Off },
                requestedProfile, includeFake: false, ct);

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            if (AppState.LocalNode is { } local)
            {
                await local.DisposeAsync();
            }
            await _services.DisposeAsync();
            _cts.Dispose();
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task ANodeOfAnotherAccountIsOnlyWatchedUntilPairedAndOneWithAnotherIdIsSaidToBeAnother()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var service = await NodeHarness.StartAsync(outputHelper, ct);
        var folder = _folders.Create("twk");
        var keys = new RigKeys(new FileCredentialStore(folder.FullName), folder, SystemTimeProvider.Instance, NullLogger.Instance);
        var options = new LocalNodeOptions
        {
            SocketPath = NewSocketPath(), AnotherAccountProbe = service.Transport.BaseAddress, LocalOnly = LocalOnlyMode.Off,
        };

        var (unpaired, _) = await LocalNodeConnection.FindOrStartAsync(new ViewContexts(), new GuiAppState(), options, keys,
            SystemTimeProvider.Instance, NullLogger.Instance, ct);
        await using (var connection = unpaired.ShouldNotBeNull())
        {
            connection.MayCommand.ShouldBeFalse("plain HTTP to a node of another account");
            connection.AnotherNodeNote.ShouldBeNull("nothing was paired");
        }

        keys.KeepPairedLocalNode("a-node-that-is-not-there-any-more");
        var (replaced, _) = await LocalNodeConnection.FindOrStartAsync(new ViewContexts(), new GuiAppState(), options, keys,
            SystemTimeProvider.Instance, NullLogger.Instance, ct);
        await using (var connection = replaced.ShouldNotBeNull())
        {
            connection.AnotherNodeNote.ShouldNotBeNull().ShouldContain("it is another");
            connection.MayCommand.ShouldBeFalse();
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task AWindowSendsNothingToANodeOfAnotherAccountBeforeItIsPaired()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct, onItsSocket: true, lanAsWell: true);
        var running = new Profile(Guid.NewGuid(), "Refractor", Siteless);
        var other = new Profile(Guid.NewGuid(), "Newtonian", Siteless);
        await running.SaveAsync(node.External, ct);
        await other.SaveAsync(node.External, ct);
        var owner = NodeTestClients.ClientOf(node.Client);
        (await owner.SetActiveProfileAsync(running.ProfileId, ct)).IsSuccess.ShouldBeTrue();
        await using var client = new Client(outputHelper);

        await client.ConnectOverTcpAsync(NewSocketPath(), node.LanAddress.ShouldNotBeNull(), requestedProfile: "newtonian", ct);
        client.Bus.ProcessPending(client.Tracker);

        var local = client.AppState.LocalNode.ShouldNotBeNull(client.AppState.LocalNodeProblem);
        local.MayCommand.ShouldBeFalse();
        client.AppState.ActiveProfile.ShouldNotBeNull().ProfileId.ShouldBe(running.ProfileId, "it is watched as it is");
        client.AppState.Notifications.ShouldNotContain(n => n.Message.Contains("pairs with it"),
            "nothing was asked of it at the start, a discovery included");

        client.Bus.Post(new AddOtaSignal());
        client.Bus.ProcessPending(client.Tracker);

        client.AppState.Notifications.ShouldContain(n => n.Severity == NotificationSeverity.Warning && n.Message.Contains("pairs with it"));
        client.AppState.ActiveProfile.ShouldNotBeNull().Data.ShouldNotBeNull().OTAs.ShouldBeEmpty("no edit is shown as made");
    }

    private static ProfileData Siteless => new ProfileData(NoneDevice.Instance.DeviceUri, NoneDevice.Instance.DeviceUri, []);

    [Fact(Timeout = 30_000)]
    public async Task TheLocalViewReadsItsNodeAndRunsTheOnlyProfileThere()
    {
        var ct = TestContext.Current.CancellationToken;
        var socketPath = NewSocketPath();
        await using var node = await NodeHarness.StartAsync(outputHelper, ct, socketPath: socketPath);
        var only = new Profile(Guid.NewGuid(), "The only rig", Siteless);
        await only.SaveAsync(node.External, ct);
        await using var client = new Client(outputHelper);

        await client.ConnectAsync(socketPath, requestedProfile: null, ct);

        var local = client.AppState.LocalNode.ShouldNotBeNull(client.AppState.LocalNodeProblem);
        client.AppState.LocalNodeProblem.ShouldBeNull();
        var nodeInfo = (await local.Client.GetNodeAsync(ct)).Value.ShouldNotBeNull();
        client.Contexts.Local.NodeId.ShouldBe(nodeInfo.NodeId, "this computer's view takes its node's id");
        client.Contexts.Local.Mirror.ShouldBeSameAs(local.Mirror, "the local view reads its node as a rig's is read");
        client.Contexts.Local.LiveSession.ActiveSession.ShouldBeSameAs(local.Mirror);

        client.AppState.ActiveProfile.ShouldNotBeNull().ProfileId.ShouldBe(only.ProfileId, "the node ran none, so the only profile it has");
        (await local.Client.GetActiveProfileAsync(ct)).Value.ShouldNotBeNull().ProfileId.ShouldBe(only.ProfileId, "and the node runs it now");
        local.ProfileRevision.ShouldNotBeNull("an edit names the revision the profile was read at");
    }

    [Fact(Timeout = 60_000)]
    public async Task AWindowWhoseNodeWentFindsItsNodeAgain()
    {
        // 2026-10-31: the node exited across a hibernate, and the window polled a socket nobody answered until it was closed.
        var ct = TestContext.Current.CancellationToken;
        var socketPath = NewSocketPath();
        var rig = new Profile(Guid.NewGuid(), "The rig", Siteless);
        await using var client = new Client(outputHelper);

        string firstNodeId;
        await using (var first = await NodeHarness.StartAsync(outputHelper, ct, socketPath: socketPath))
        {
            await rig.SaveAsync(first.External, ct);
            await client.ConnectAsync(socketPath, requestedProfile: null, ct);
            firstNodeId = client.AppState.LocalNode.ShouldNotBeNull(client.AppState.LocalNodeProblem).Node.NodeId;
        }

        // Nothing answers: the window lets the lost node go and, finding none on a named socket (which starts no node), says why.
        while (client.AppState.LocalNodeProblem is null)
        {
            client.Handler.PollPreviewTelemetry();
            await Task.Delay(50, ct);
        }
        client.AppState.LocalNode.ShouldBeNull();

        // A node comes back, as a launcher starts one: the retry finds it.
        await using var second = await NodeHarness.StartAsync(outputHelper, ct, socketPath: socketPath);
        await rig.SaveAsync(second.External, ct);
        while (client.AppState.LocalNode is null)
        {
            client.Handler.PollPreviewTelemetry();
            await Task.Delay(50, ct);
        }

        var local = client.AppState.LocalNode.ShouldNotBeNull();
        local.Node.NodeId.ShouldNotBe(firstNodeId);
        client.AppState.LocalNodeProblem.ShouldBeNull();
        client.Contexts.Local.Mirror.ShouldBeSameAs(local.Mirror, "the new connection took over the local view");
        client.AppState.ActiveProfile.ShouldNotBeNull().ProfileId.ShouldBe(rig.ProfileId);
        (await local.Client.GetActiveProfileAsync(ct)).Value.ShouldNotBeNull().ProfileId
            .ShouldBe(rig.ProfileId, "the profile on show is made the new node's");
        client.AppState.Notifications.ShouldContain(n => n.Message.Contains("stopped answering"));
    }

    [Fact(Timeout = 30_000)]
    public async Task AWindowOnANodeOfTheOtherModeIsToldSo()
    {
        // An ordinary window on a local-only node (an agent's, still running the rig) would otherwise miss its WiFi devices
        // and its LAN with nothing on screen to say why: the launcher used the node as it is, and said so only in its log.
        var ct = TestContext.Current.CancellationToken;
        var socketPath = NewSocketPath();
        await using var node = await NodeHarness.StartAsync(outputHelper, ct,
            services => services.AddSingleton(new NodeListening(socketPath, LanPort: null, LocalOnly: true)), socketPath: socketPath);
        await using var client = new Client(outputHelper);

        await client.ConnectAsync(socketPath, requestedProfile: null, ct, LocalOnlyMode.Off);

        client.AppState.LocalNode.ShouldNotBeNull(client.AppState.LocalNodeProblem);
        client.AppState.Notifications.ShouldContain(n => n.Severity == NotificationSeverity.Warning && n.Message.Contains("is local-only"),
            "a node used in the other mode is said where the user looks");
    }

    [Fact(Timeout = 30_000)]
    public async Task AWindowOnANodeOfItsOwnModeIsToldNothingOfIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var socketPath = NewSocketPath();
        await using var node = await NodeHarness.StartAsync(outputHelper, ct,
            services => services.AddSingleton(new NodeListening(socketPath, LanPort: null, LocalOnly: true)), socketPath: socketPath);
        await using var client = new Client(outputHelper);

        await client.ConnectAsync(socketPath, requestedProfile: null, ct, LocalOnlyMode.On);

        client.AppState.LocalNode.ShouldNotBeNull(client.AppState.LocalNodeProblem);
        client.AppState.Notifications.ShouldNotContain(n => n.Message.Contains("local-only"));
    }

    [Fact(Timeout = 30_000)]
    public async Task AProfileAskedForByNameIsMadeTheNodes()
    {
        var ct = TestContext.Current.CancellationToken;
        var socketPath = NewSocketPath();
        await using var node = await NodeHarness.StartAsync(outputHelper, ct, socketPath: socketPath);
        var first = new Profile(Guid.NewGuid(), "Refractor", Siteless);
        var second = new Profile(Guid.NewGuid(), "Newtonian", Siteless);
        await first.SaveAsync(node.External, ct);
        await second.SaveAsync(node.External, ct);
        (await NodeTestClients.ClientOf(node.Client).SetActiveProfileAsync(first.ProfileId, ct)).IsSuccess.ShouldBeTrue();
        await using var client = new Client(outputHelper);

        await client.ConnectAsync(socketPath, requestedProfile: "newtonian", ct);

        client.AppState.ActiveProfile.ShouldNotBeNull().ProfileId.ShouldBe(second.ProfileId);
        (await NodeTestClients.ClientOf(node.Client).GetActiveProfileAsync(ct)).Value.ShouldNotBeNull().ProfileId.ShouldBe(second.ProfileId);
    }

    [Fact(Timeout = 30_000)]
    public async Task ANodeRunningAProfileKeepsItWhenNoneIsAskedFor()
    {
        var ct = TestContext.Current.CancellationToken;
        var socketPath = NewSocketPath();
        await using var node = await NodeHarness.StartAsync(outputHelper, ct, socketPath: socketPath);
        var first = new Profile(Guid.NewGuid(), "Refractor", Siteless);
        var second = new Profile(Guid.NewGuid(), "Newtonian", Siteless);
        await first.SaveAsync(node.External, ct);
        await second.SaveAsync(node.External, ct);
        (await NodeTestClients.ClientOf(node.Client).SetActiveProfileAsync(second.ProfileId, ct)).IsSuccess.ShouldBeTrue();
        await using var client = new Client(outputHelper);

        await client.ConnectAsync(socketPath, requestedProfile: null, ct);

        client.AppState.ActiveProfile.ShouldNotBeNull().ProfileId.ShouldBe(second.ProfileId, "the node's own, which another client may have chosen");
    }

    [Fact(Timeout = 30_000)]
    public async Task NoNodeToReachIsSaidPlainly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = new Client(outputHelper);

        await client.ConnectAsync(NewSocketPath(), requestedProfile: null, ct);

        client.AppState.LocalNode.ShouldBeNull();
        var problem = client.AppState.LocalNodeProblem.ShouldNotBeNull();
        problem.ShouldContain("No node answers");
        client.AppState.Notifications.ShouldContain(n => n.Severity == NotificationSeverity.Error && n.Message.Contains(problem));
    }

    [Fact(Timeout = 30_000)]
    public async Task ThisComputersNodeIsNoRigOfItsOwn()
    {
        var ct = TestContext.Current.CancellationToken;
        var socketPath = NewSocketPath();
        await using var node = await NodeHarness.StartAsync(outputHelper, ct, socketPath: socketPath);
        var nodeId = (await NodeTestClients.ClientOf(node.Client).GetNodeAsync(ct)).Value.ShouldNotBeNull().NodeId;
        // The node announcing itself on the LAN (its rig shared), beside another rig.
        var peers = Substitute.For<IPeerTable>();
        peers.PeersOf(RemoteRigConnection.NodeServiceName).Returns(
        [
            Peer(nodeId, "This computer"),
            Peer("observatory-node", "Observatory"),
        ]);
        await using var client = new Client(outputHelper, peers);

        await client.ConnectAsync(socketPath, requestedProfile: null, ct);

        RemoteRigActions.RigPeers(client.AppState).Select(static p => p.NodeId).ShouldBe(["observatory-node"],
            "the picker lists the other rig and never this computer's node");

        // Bound as a rig before its view became the local one: no card of its own, and no second connection.
        var ownBinding = new RemoteRigBinding { BindingId = Guid.NewGuid(), NodeId = nodeId, Alias = "This computer as a rig" };
        client.Handler.Rigs.SetBindings([ownBinding]);
        var cards = HomeBoard.BuildCards(client.Contexts, client.Handler.Rigs, client.AppState, DateTimeOffset.UtcNow);
        cards.ShouldHaveSingleItem().IsLocal.ShouldBeTrue();
        var sweep = await RemoteRigActions.ConnectAllAsync(client.Handler.Rigs, client.Contexts, client.AppState,
            new FakeExternal(outputHelper), SystemTimeProvider.Instance, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, ct);
        sweep.DidAnything.ShouldBeFalse();
        client.Handler.Rigs.IsConnected(ownBinding.BindingId).ShouldBeFalse();
    }

    private static LanPeer Peer(string nodeId, string name) =>
        new LanPeer(Guid.NewGuid().ToString("N"), RemoteRigConnection.NodeServiceName, name, new IPEndPoint(IPAddress.Loopback, 1888),
            nodeId, Environment.MachineName, 1, new Dictionary<string, string>(), DateTimeOffset.UtcNow);
}

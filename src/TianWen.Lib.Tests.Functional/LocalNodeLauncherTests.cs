using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Hosting;
using TianWen.Hosting.Api;
using TianWen.Lib.Devices;
using TianWen.Lib.IO;
using TianWen.RemoteClient;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// How a client comes to the machine's node (P1 of docs/plans/hardware-in-the-server.md, #917, "Spawn and lifetime"):
/// it finds the node on the socket, or starts one from its own directory and waits for it; replaces an idle node of
/// another wire and leaves a busy one alone; uses a node under another account on TCP; never starts one on a socket
/// it was pointed at; and says plainly why it has no node. The nodes it starts are the real server built beside the
/// tests, on a socket and a data root of the test's own, with the fake devices only.
/// </summary>
[Collection("NodeProcesses")]
public class LocalNodeLauncherTests : IDisposable
{
    /// <summary>The temporary folders this test made, deleted after it (#1197).</summary>
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private (LocalNodeOptions Options, string Folder) Isolated(Action<Dictionary<string, string?>>? clock = null)
    {
        var folder = _folders.Create("twl").FullName;
        var clockEnvironment = new Dictionary<string, string?>();
        clock?.Invoke(clockEnvironment);
        return (new LocalNodeOptions
        {
            SocketPath = Path.Combine(folder, "node.sock"),
            AnotherAccountProbe = null,
            ClockEnvironment = clockEnvironment,
            Environment = new Dictionary<string, string?> { [TianWenDataRoot.EnvironmentVariable] = Path.Combine(folder, "data") },
            NodeArguments = ["--local-only", "--fake-devices"],
        }, folder);
    }

    private static LocalNodeLauncher Launcher(LocalNodeOptions options) => new LocalNodeLauncher(options, SystemTimeProvider.Instance, NullLogger.Instance);

    /// <summary>
    /// Stops whatever node answers on each socket when the test ends, pass or fail: a node the launcher starts
    /// outlives its client by design, so a test that failed before stopping it would leave it running.
    /// </summary>
    private sealed class StopsNodes(params string[] socketPaths) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            foreach (var socketPath in socketPaths)
            {
                await StopAsync(socketPath);
            }
        }
    }

    /// <summary>Stops a node a test started, over its socket, and waits until it no longer answers.</summary>
    private static async Task StopAsync(string socketPath)
    {
        using var http = NodeTestClients.Create(NodeTransport.OverSocket(socketPath));
        try
        {
            using var answer = await http.PostAsync("api/v1/node/shutdown", content: null);
        }
        catch (HttpRequestException)
        {
            return;
        }

        var client = NodeTestClients.ClientOf(http);
        for (var i = 0; i < 300 && (await client.GetNodeAsync(CancellationToken.None)).IsSuccess; i++)
        {
            await Task.Delay(100);
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task AClientWithNoNodeStartsOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var (options, folder) = Isolated();
        await using var stop = new StopsNodes(options.SocketPath);
        var node = await Launcher(options).FindOrStartAsync(ct);

        node.Outcome.ShouldBeOneOf(LocalNodeOutcome.Started, LocalNodeOutcome.StartedWithTheClient);
        node.Node.ShouldNotBeNull().WireVersion.ShouldBe(NodeWire.Version);
        node.Transport.ShouldNotBeNull().SocketPath.ShouldBe(options.SocketPath);
        node.Node.ProcessId.ShouldNotBe(Environment.ProcessId, "the node is a process of its own");
        File.Exists(Path.Combine(folder, "data", NodeIdentity.IdFileName)).ShouldBeTrue("under the data root it was given");
    }

    [Fact(Timeout = 120_000)]
    public async Task AClientFindsTheRunningNodeRatherThanStartingAnother()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var kept = await KeptNode.StartAsync(ct);
        var running = await kept.WaitForNodeAsync(static _ => true, ct);

        var node = await Launcher(Isolated().Options with { SocketPath = kept.SocketPath }).FindOrStartAsync(ct);

        node.Outcome.ShouldBe(LocalNodeOutcome.Found);
        node.Node.ShouldNotBeNull().ProcessId.ShouldBe(running.ProcessId);
    }

    [Fact(Timeout = 120_000)]
    public async Task AStartedNodeRunsOnItsClientsClock()
    {
        // A GUI on a simulated night (TIANWEN_NOW) starts a node that must run on the same night, not re-anchor the
        // simulated instant at its own, later, start.
        var ct = TestContext.Current.CancellationToken;
        var ahead = TimeSpan.FromDays(3);
        var (options, _) = Isolated(clock =>
        {
            clock[StartupTimeOverride.OffsetEnvVarName] = ahead.ToString("c", CultureInfo.InvariantCulture);
            clock[StartupTimeOverride.EnvVarName] = null;
        });
        await using var stop = new StopsNodes(options.SocketPath);
        var node = await Launcher(options).FindOrStartAsync(ct);

        var drift = node.Node.ShouldNotBeNull().NowUtc - (DateTimeOffset.UtcNow + ahead);
        drift.Duration().ShouldBeLessThan(TimeSpan.FromMinutes(1));
    }

    [Fact(Timeout = 60_000)]
    public async Task ANamedSocketWithNoNodeIsReportedAndNoNodeIsStartedThere()
    {
        var ct = TestContext.Current.CancellationToken;
        var (options, folder) = Isolated();
        var named = Path.Combine(folder, "named.sock");
        await using var stop = new StopsNodes(named, options.SocketPath);

        var node = await Launcher(options with { NamedSocket = named }).FindOrStartAsync(ct);

        node.Outcome.ShouldBe(LocalNodeOutcome.NamedNodeUnreachable);
        node.Transport.ShouldBeNull();
        node.Message.ShouldContain(named);
        await Task.Delay(TimeSpan.FromSeconds(2), ct);
        File.Exists(named).ShouldBeFalse("a client pointed at a socket starts no node there");
        File.Exists(options.SocketPath).ShouldBeFalse("nor anywhere else");
    }

    /// <summary>
    /// A node on a named socket that is up but slow to answer its first ask, as a loaded machine makes one, is waited for
    /// rather than reported gone. #1070: a test's own node, serving, was reported as "No node answers" after one 2 s ask.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ANamedNodeSlowToAnswerItsFirstAskIsWaitedFor()
    {
        var ct = TestContext.Current.CancellationToken;
        var (options, folder) = Isolated();
        var named = Path.Combine(folder, "named.sock");
        await using var node = await ImpostorNode.StartAsync(named, NodeWire.Version, holdsHardware: false, ct,
            firstAnswerDelay: TimeSpan.FromSeconds(3));

        var found = await Launcher(options with { NamedSocket = named }).FindOrStartAsync(ct);

        found.Outcome.ShouldBe(LocalNodeOutcome.Found, found.Message);
        found.Node.ShouldNotBeNull().NodeId.ShouldBe("impostor");
        node.Answers.ShouldBeGreaterThan(1, "the first ask outran its budget, and a later one found the node");
    }

    /// <summary>
    /// A named socket whose path is too long to be a socket address at all (a deep data root, a long <c>--node-socket</c>)
    /// is reported unreachable, as it always was: the wait for a slow node asks whether anything listens there, and the
    /// address it builds to ask throws for such a path (#1079 review).
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ANamedSocketTooLongToBeAnAddressIsReportedNotThrown()
    {
        var ct = TestContext.Current.CancellationToken;
        var (options, folder) = Isolated();
        var named = Path.Combine(folder, new string('n', 120) + ".sock");

        var node = await Launcher(options with { NamedSocket = named }).FindOrStartAsync(ct);

        node.Outcome.ShouldBe(LocalNodeOutcome.NamedNodeUnreachable, node.Message);
        node.Message.ShouldContain(named);
    }

    [Fact(Timeout = 60_000)]
    public async Task AMissingServerIsReportedWithWhereItWasLookedFor()
    {
        var ct = TestContext.Current.CancellationToken;
        var (options, folder) = Isolated();
        var empty = Directory.CreateDirectory(Path.Combine(folder, "no-server")).FullName;
        await using var stop = new StopsNodes(options.SocketPath);

        var node = await Launcher(options with { ServerDirectory = empty }).FindOrStartAsync(ct);

        node.Outcome.ShouldBe(LocalNodeOutcome.ServerMissing);
        node.Message.ShouldContain(Path.Combine(empty, LocalNodeLauncher.ServerFileName));
    }

    [Fact(Timeout = 60_000)]
    public async Task ASharedNodeOfAnotherWireIsNotTakenOffTheLanByALocalOnlyClient()
    {
        // The other-wire path replaces an idle node too, and a local-only client's replacement would be off the LAN: a
        // shared node of the other mode is left running there as one holding hardware is, and the client says why.
        var ct = TestContext.Current.CancellationToken;
        var (options, _) = Isolated();
        await using var stop = new StopsNodes(options.SocketPath);
        await using var shared = await ImpostorNode.StartAsync(options.SocketPath, NodeWire.Version - 1, holdsHardware: false, ct,
            localOnly: false, isShared: true);

        var node = await Launcher(options).FindOrStartAsync(ct);

        shared.ShutdownRequests.ShouldBe(0);
        node.Outcome.ShouldBe(LocalNodeOutcome.BusyWithAnotherWire, node.Message);
        node.Node.ShouldNotBeNull().NodeId.ShouldBe("impostor", "no local-only node was started in its place");
        node.ModeNote.ShouldNotBeNull().ShouldContain("shares the rig on the LAN");
    }

    [Fact(Timeout = 120_000)]
    public async Task AnIdleNodeOfAnotherWireIsStoppedAndReplaced()
    {
        var ct = TestContext.Current.CancellationToken;
        var (options, _) = Isolated();
        await using var stop = new StopsNodes(options.SocketPath);
        await using var old = await ImpostorNode.StartAsync(options.SocketPath, NodeWire.Version - 1, holdsHardware: false, ct);
        var node = await Launcher(options).FindOrStartAsync(ct);

        old.ShutdownRequests.ShouldBe(1);
        node.Outcome.ShouldBeOneOf(LocalNodeOutcome.Started, LocalNodeOutcome.StartedWithTheClient);
        node.Node.ShouldNotBeNull().WireVersion.ShouldBe(NodeWire.Version);
        node.Node.NodeId.ShouldNotBe("impostor");
    }

    [Fact(Timeout = 60_000)]
    public async Task ASharedNodeOfAnotherBuildIsNotTakenOffTheLanByALocalOnlyClient()
    {
        // An agent's worktree build is always another build: replacing a shared node with a local-only one would take the
        // rig off the LAN without a word. It is used as it is, and the client says why.
        var ct = TestContext.Current.CancellationToken;
        var (options, folder) = Isolated();
        await using var stop = new StopsNodes(options.SocketPath);
        await using var shared = await ImpostorNode.StartAsync(options.SocketPath, NodeWire.Version, holdsHardware: false, ct,
            installFolder: Path.Combine(folder, "another-install"), buildWrittenUtc: DateTimeOffset.UtcNow, localOnly: false, isShared: true);

        var node = await Launcher(options).FindOrStartAsync(ct);

        shared.ShutdownRequests.ShouldBe(0);
        node.Outcome.ShouldBe(LocalNodeOutcome.Found);
        node.ModeNote.ShouldNotBeNull().ShouldContain("shares the rig on the LAN");
    }

    [Fact(Timeout = 120_000)]
    public async Task ALostShutdownRequestIsAskedAgainRatherThanTheNodeTakenAsStopped()
    {
        // #2561: under load the first shutdown request was lost and the launcher counted the node as gone or unstoppable.
        var ct = TestContext.Current.CancellationToken;
        var (options, folder) = Isolated();
        await using var stop = new StopsNodes(options.SocketPath);
        await using var other = await ImpostorNode.StartAsync(options.SocketPath, NodeWire.Version, holdsHardware: false, ct,
            installFolder: Path.Combine(folder, "another-install"), buildWrittenUtc: DateTimeOffset.UtcNow, refusedShutdowns: 1);

        var node = await Launcher(options).FindOrStartAsync(ct);

        node.Outcome.ShouldBeOneOf([LocalNodeOutcome.Started, LocalNodeOutcome.StartedWithTheClient], node.Message);
        other.ShutdownRequests.ShouldBe(2);
    }

    [Fact(Timeout = 120_000)]
    public async Task AnIdleNodeOfAnotherBuildIsStoppedAndReplaced()
    {
        // The same wire, from another folder (the GUI's node, found by a CLI): a client of the same wire used to attach
        // without a word and run the other build's code.
        var ct = TestContext.Current.CancellationToken;
        var (options, folder) = Isolated();
        await using var stop = new StopsNodes(options.SocketPath);
        await using var other = await ImpostorNode.StartAsync(options.SocketPath, NodeWire.Version, holdsHardware: false, ct,
            installFolder: Path.Combine(folder, "another-install"), buildWrittenUtc: DateTimeOffset.UtcNow);

        var node = await Launcher(options).FindOrStartAsync(ct);

        node.Outcome.ShouldBeOneOf([LocalNodeOutcome.Started, LocalNodeOutcome.StartedWithTheClient], node.Message);
        other.ShutdownRequests.ShouldBe(1);
        var started = node.Node.ShouldNotBeNull();
        started.NodeId.ShouldNotBe("impostor");
        Path.TrimEndingDirectorySeparator(started.InstallFolder.ShouldNotBeNull())
            .ShouldBe(Path.TrimEndingDirectorySeparator(options.ServerDirectory), "the node started is this client's build");
    }

    /// <summary>
    /// The same node, up but slow to answer its first ask, as a loaded machine makes one. The client gave up after that ask and started a node, which ended
    /// again, for the slow one holds the lock; and the slow one was then taken for the one started (#3024). Told to stop, it still has that first answer to give, and
    /// its lock with it: the node that follows waits for that (<see cref="NodeHolder.TakeLockAsync"/>).
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AnIdleNodeOfAnotherBuildThatIsSlowToAnswerIsReplacedAllTheSame()
    {
        var ct = TestContext.Current.CancellationToken;
        var (options, folder) = Isolated();
        await using var stop = new StopsNodes(options.SocketPath);
        await using var other = await ImpostorNode.StartAsync(options.SocketPath, NodeWire.Version, holdsHardware: false, ct,
            firstAnswerDelay: TimeSpan.FromSeconds(6), installFolder: Path.Combine(folder, "another-install"), buildWrittenUtc: DateTimeOffset.UtcNow);

        var node = await Launcher(options).FindOrStartAsync(ct);

        node.Outcome.ShouldBeOneOf([LocalNodeOutcome.Started, LocalNodeOutcome.StartedWithTheClient], node.Message);
        other.ShutdownRequests.ShouldBe(1);
        node.Node.ShouldNotBeNull().NodeId.ShouldNotBe("impostor");
    }

    /// <summary>What listens on the socket and never answers holds its lock, so no node could be started there: the client says what it met, and starts none.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ANodeThatListensAndNeverAnswersIsReportedAsThat()
    {
        var ct = TestContext.Current.CancellationToken;
        var (options, _) = Isolated();
        Directory.CreateDirectory(Path.GetDirectoryName(options.SocketPath).ShouldNotBeNull());
        using var silent = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        silent.Bind(new UnixDomainSocketEndPoint(options.SocketPath));
        silent.Listen();

        var node = await Launcher(options with { ReadyBudget = TimeSpan.FromSeconds(1) }).FindOrStartAsync(ct);

        node.Outcome.ShouldBe(LocalNodeOutcome.CouldNotStart, node.Message);
        node.Message.ShouldContain($"listens on {options.SocketPath} but did not answer");
    }

    [Fact(Timeout = 120_000)]
    public async Task AnIdleNodeOfTheOtherModeIsStoppedAndReplacedByOneInTheClients()
    {
        // This build, but not local-only, found by a client that starts its nodes local-only (an agent's launch, which must
        // bind nothing but loopback): used as it was, its network discovery would bind the LAN from this build's path.
        var ct = TestContext.Current.CancellationToken;
        var (options, _) = Isolated();
        await using var stop = new StopsNodes(options.SocketPath);
        await using var open = await ImpostorNode.StartAsync(options.SocketPath, NodeWire.Version, holdsHardware: false, ct,
            installFolder: options.ServerDirectory, buildWrittenUtc: DateTimeOffset.UtcNow.AddDays(1), localOnly: false);

        var node = await Launcher(options).FindOrStartAsync(ct);

        open.ShutdownRequests.ShouldBe(1);
        node.Outcome.ShouldBeOneOf(LocalNodeOutcome.Started, LocalNodeOutcome.StartedWithTheClient);
        var started = node.Node.ShouldNotBeNull();
        started.NodeId.ShouldNotBe("impostor");
        started.LocalOnly.ShouldBeTrue("the node started is in the client's mode");
        started.IsShared.ShouldBeFalse();
    }

    [Fact(Timeout = 60_000)]
    public async Task ANodeOfTheOtherModeThatAClientIsUsingIsUsedAndTheClientSaysSo()
    {
        var ct = TestContext.Current.CancellationToken;
        var (options, _) = Isolated();
        await using var open = await ImpostorNode.StartAsync(options.SocketPath, NodeWire.Version, holdsHardware: false, ct,
            installFolder: options.ServerDirectory, buildWrittenUtc: DateTimeOffset.UtcNow.AddDays(1), clientsAttached: 1, localOnly: false);
        await using var stop = new StopsNodes(options.SocketPath);

        var node = await Launcher(options).FindOrStartAsync(ct);

        node.Outcome.ShouldBe(LocalNodeOutcome.Found);
        open.ShutdownRequests.ShouldBe(0);
        node.Message.ShouldContain("not local-only", customMessage: "a node used in the other mode is never used silently");
    }

    [Fact(Timeout = 60_000)]
    public async Task ANodeOfAnotherBuildThatAClientIsUsingIsUsedAsItIs()
    {
        // Another window's node: stopping it would pull it out from under that window.
        var ct = TestContext.Current.CancellationToken;
        var (options, folder) = Isolated();
        await using var other = await ImpostorNode.StartAsync(options.SocketPath, NodeWire.Version, holdsHardware: false, ct,
            installFolder: Path.Combine(folder, "another-install"), buildWrittenUtc: DateTimeOffset.UtcNow, clientsAttached: 1);
        await using var stop = new StopsNodes(options.SocketPath);

        var node = await Launcher(options).FindOrStartAsync(ct);

        node.Outcome.ShouldBe(LocalNodeOutcome.Found);
        other.ShutdownRequests.ShouldBe(0);
    }

    [Fact(Timeout = 60_000)]
    public async Task ANodeOfThisBuildIsUsedAsItIs()
    {
        var ct = TestContext.Current.CancellationToken;
        var (options, _) = Isolated();
        await using var same = await ImpostorNode.StartAsync(options.SocketPath, NodeWire.Version, holdsHardware: false, ct,
            installFolder: options.ServerDirectory, buildWrittenUtc: DateTimeOffset.UtcNow.AddDays(1));
        await using var stop = new StopsNodes(options.SocketPath);

        var node = await Launcher(options).FindOrStartAsync(ct);

        node.Outcome.ShouldBe(LocalNodeOutcome.Found);
        same.ShutdownRequests.ShouldBe(0);
    }

    [Fact(Timeout = 60_000)]
    public async Task ABusyNodeOfAnotherWireIsLeftRunning()
    {
        // An older node still running a night after an update: stopping it would end the night.
        var ct = TestContext.Current.CancellationToken;
        var (options, _) = Isolated();
        await using var old = await ImpostorNode.StartAsync(options.SocketPath, NodeWire.Version - 1, holdsHardware: true, ct);
        await using var stop = new StopsNodes(options.SocketPath);

        var node = await Launcher(options).FindOrStartAsync(ct);

        node.Outcome.ShouldBe(LocalNodeOutcome.BusyWithAnotherWire);
        old.ShutdownRequests.ShouldBe(0);
        node.Transport.ShouldNotBeNull("the client can still watch it");
        using var http = NodeTestClients.Create(node.Transport);
        (await NodeTestClients.ClientOf(http).GetNodeAsync(ct)).Value.ShouldNotBeNull().NodeId.ShouldBe("impostor");
    }

    [Fact(Timeout = 60_000)]
    public async Task ANodeUnderAnotherAccountIsUsedOverTcp()
    {
        // A service on the machine runs the node under its own account, invisible to this user's socket and lock. It is
        // reached on TCP 1888, so it is never local-only: a local-only client (this test's) uses it, and says so.
        var ct = TestContext.Current.CancellationToken;
        await using var service = await ImpostorNode.StartAsync(socketPath: null, NodeWire.Version, holdsHardware: false, ct, localOnly: false);
        var (options, _) = Isolated();
        await using var stop = new StopsNodes(options.SocketPath);

        var node = await Launcher(options with { AnotherAccountProbe = service.TcpAddress }).FindOrStartAsync(ct);

        node.Outcome.ShouldBe(LocalNodeOutcome.AnotherAccount);
        node.Transport.ShouldNotBeNull().SocketPath.ShouldBeNull();
        File.Exists(options.SocketPath).ShouldBeFalse("nothing was started");
        node.ModeNote.ShouldNotBeNull().ShouldContain("it runs under another account");
    }

    [Fact(Timeout = 120_000)]
    public async Task ANodeThatCannotStartIsReported()
    {
        var ct = TestContext.Current.CancellationToken;
        var (options, _) = Isolated();
        await using var stop = new StopsNodes(options.SocketPath);

        var node = await Launcher(options with { NodeArguments = ["--port", "0"] }).FindOrStartAsync(ct);

        node.Outcome.ShouldBe(LocalNodeOutcome.CouldNotStart);
        node.Message.ShouldContain($"ended with {NodeExitCodes.InvalidArguments}");
        node.Message.ShouldContain("it said:", customMessage: "the keeper's own reason reaches the user, not a pointer to a log it never wrote");
        node.Message.ShouldContain(NodeArguments.Usage);
        node.Message.ShouldNotContain("wrote no log");
    }

    [Fact(Timeout = 120_000)]
    public async Task ASocketPathTooLongForTheSystemIsNamedNotLeftAsAnExitCode()
    {
        // Found live (#1077): a data root under a deep folder made the keeper end with 2 and the window say only "ended with
        // 2 ... it wrote no log", the log being a thing a refusal before any logging cannot leave.
        var ct = TestContext.Current.CancellationToken;
        var (options, folder) = Isolated();
        var deep = Directory.CreateDirectory(Path.Combine(folder, new string('d', 120))).FullName;
        var socket = Path.Combine(deep, "node.sock");

        var node = await Launcher(options with { SocketPath = socket }).FindOrStartAsync(ct);

        node.Outcome.ShouldBe(LocalNodeOutcome.CouldNotStart);
        node.Message.ShouldContain($"ended with {NodeExitCodes.InvalidArguments}");
        node.Message.ShouldContain("The node socket path is");
        node.Message.ShouldContain("longer than the");
        node.Message.ShouldContain(socket, customMessage: "it names the path, which is the thing to shorten");
    }

    [Fact]
    public void ARefusalFromAnEarlierStartIsNotReadAsThisOnes()
    {
        var folder = _folders.Create("twr").FullName;
        NodeStartRefusal.TryRead(folder).ShouldBeNull("nothing refused yet");

        NodeStartRefusal.Write(folder, "first" + Environment.NewLine + "second" + Environment.NewLine);
        NodeStartRefusal.TryRead(folder).ShouldBe("first second", "one line, however many the reason took");

        NodeStartRefusal.Clear(folder);
        NodeStartRefusal.TryRead(folder).ShouldBeNull("cleared before a new start");
        NodeStartRefusal.Clear(folder);
    }
}

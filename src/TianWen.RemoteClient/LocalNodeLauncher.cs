using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Node.Lib;
using Node.Lib.Processes;
using TianWen.Hosting.Api;
using TianWen.Hosting.Dto;
using TianWen.Lib;
using TianWen.Lib.Devices;
using TianWen.Lib.IO;

namespace TianWen.RemoteClient
{
    /// <summary>How <see cref="LocalNodeLauncher.FindOrStartAsync"/> came to its node, or why it has none.</summary>
    public enum LocalNodeOutcome
    {
        /// <summary>A node of this wire was already running on the socket.</summary>
        Found,

        /// <summary>No node was running, so this client started one, which outlives it.</summary>
        Started,

        /// <summary>
        /// Started, but the client's job would not let it break away, so it ends when that job does: a launcher or a
        /// debugger. The rig will not outlive the window, and the client says so.
        /// </summary>
        StartedWithTheClient,

        /// <summary>A node under another account (a service on the machine) answered on <c>localhost:1888</c>.</summary>
        AnotherAccount,

        /// <summary>
        /// A node of another wire version holds hardware (an older one still running a night after an update), or shares
        /// the rig on the LAN and is of the other mode (local-only or not), so it was left alone; the latter carries the
        /// mode note. The client can mirror it read-only and offer to restart it once the run ends.
        /// </summary>
        BusyWithAnotherWire,

        /// <summary>A node of another wire version answers on a socket the client was pointed at, which it never replaces.</summary>
        AnotherWire,

        /// <summary>The client was pointed at a socket (<c>--node-socket</c>) where no node answers; it starts none there.</summary>
        NamedNodeUnreachable,

        /// <summary><c>tianwen-server</c> is not beside the client: a broken install, or one project built alone.</summary>
        ServerMissing,

        /// <summary>The node was started and did not come up; the message names its log.</summary>
        CouldNotStart,
    }

    /// <summary>
    /// The node a client ended up with. <see cref="Transport"/> is null only when there is none to reach; with one, the
    /// node's own answer is <see cref="Node"/>. <see cref="Message"/> says what happened in words a user can act on.
    /// <see cref="ModeNote"/> is set when the node is used in the other mode than the client would start one in
    /// (<see cref="LocalOnlyMode"/>): what a client SAYS where its user looks, a GUI's or TUI's warning, the CLI's stderr.
    /// </summary>
    public sealed record LocalNode(LocalNodeOutcome Outcome, NodeTransport? Transport, NodeInfoDto? Node, string Message, string? ModeNote = null);

    /// <summary>Where and how a client looks for the machine's node, and starts one.</summary>
    public sealed record LocalNodeOptions
    {
        /// <summary>A socket the client was pointed at (<c>--node-socket</c>); null reads <see cref="NodeSocket.EnvironmentVariable"/>.
        /// Either way a NAMED socket is only ever connected to: the client starts no node there.</summary>
        public string? NamedSocket { get; init; }

        /// <summary>Where the machine's node listens, and where a node this client starts will.</summary>
        public string SocketPath { get; init; } = NodeSocket.DefaultPath;

        /// <summary>Where <c>tianwen-server</c> is: the client's own directory, never <c>PATH</c>, so it gets its own build.</summary>
        public string ServerDirectory { get; init; } = AppContext.BaseDirectory;

        /// <summary>A node under another account answers here, if anywhere. Null skips the look.</summary>
        public Uri? AnotherAccountProbe { get; init; } = new Uri($"http://localhost:{NodeWire.LanPort}/");

        /// <summary>How long a started node has to answer.</summary>
        public TimeSpan ReadyBudget { get; init; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// The clock the node runs on, as an offset from the real one: this process's by default
        /// (<see cref="StartupTimeOverride"/>), so a simulated night is the same night in the client and the node.
        /// </summary>
        public IReadOnlyDictionary<string, string?> ClockEnvironment { get; init; } = StartupTimeOverride.ForAChildProcess();

        /// <summary>More environment for the node (a test's data root). A null value removes a variable.</summary>
        public IReadOnlyDictionary<string, string?> Environment { get; init; } = new Dictionary<string, string?>();

        /// <summary>More arguments for the node (a test's <c>--fake-devices</c>).</summary>
        public IReadOnlyList<string> NodeArguments { get; init; } = [];

        /// <summary>
        /// The client's own mode (<see cref="LocalOnlyMode"/>): this process's by default. A node it starts is started
        /// <c>--local-only</c> when it is on, and a node it finds of the other mode is replaced while idle and unattended.
        /// </summary>
        public LocalOnlyMode LocalOnly { get; init; } = LocalOnlyMode.OfThisProcess();

        /// <summary>Whether a node this client starts is local-only: its mode, or a <c>--local-only</c> among <see cref="NodeArguments"/>.</summary>
        internal bool StartsLocalOnly => LocalOnly.IsOn || NodeArguments.Contains(LocalOnlyMode.Argument);

        /// <summary>The keeper's command line for <paramref name="socketPath"/>: <c>--local-only</c> said once, whichever way it was asked for.</summary>
        internal IReadOnlyList<string> KeeperArguments(string socketPath)
        {
            List<string> arguments = ["--keeper", "--socket", socketPath];
            if (LocalOnly.IsOn && !NodeArguments.Contains(LocalOnlyMode.Argument))
            {
                arguments.Add(LocalOnlyMode.Argument);
            }
            arguments.AddRange(NodeArguments);
            return arguments;
        }
    }

    /// <summary>
    /// Finds the machine's node, or starts one (docs/plans/hardware-in-the-server.md, "Spawn and lifetime"): a client
    /// never asks the user to start, stop or configure a server. It asks the socket first; a node there of this wire is
    /// the one. One of another wire is replaced if it is idle and left alone if it holds hardware. With nothing on the
    /// socket, a node under another account on <c>localhost:1888</c> is used as it is. Otherwise the client starts
    /// <c>tianwen-server --keeper</c> from its own directory, broken away from its job, and waits for the node to
    /// answer.
    /// </summary>
    public sealed class LocalNodeLauncher(LocalNodeOptions options, ITimeProvider timeProvider, ILogger logger)
    {
        private static readonly TimeSpan AskBudget = TimeSpan.FromSeconds(2);

        /// <summary>How often a wait for the node asks again; waited on the client's clock, as the budget is read off it (#2021).</summary>
        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

        public static string ServerFileName => OperatingSystem.IsWindows() ? "tianwen-server.exe" : "tianwen-server";

        public async Task<LocalNode> FindOrStartAsync(CancellationToken cancellationToken)
        {
            var named = NodeSocket.TryGetNamed(options.NamedSocket, out var socketPath);
            if (!named)
            {
                socketPath = options.SocketPath;
            }
            var transport = NodeTransport.OverSocket(socketPath);

            var asked = await AskWithReasonAsync(transport, cancellationToken);
            if (asked.Value is null)
            {
                asked = await WaitForListeningNodeAsync(transport, socketPath, asked, cancellationToken);
            }

            if (asked.Value is { } running)
            {
                if (running.WireVersion == NodeWire.Version)
                {
                    // The same wire, but maybe another build: another install, or this one rebuilt since the node started (a
                    // rebuild of uncommitted changes keeps the version string). Or another mode: local-only where this client
                    // is not, or the reverse. An idle node no client is attached to is replaced, so this client runs the code
                    // it was built with, in its own mode; one in use is used as it is, and a mode that differs is SAID.
                    var newestHere = BuildInfo.NewestCodeFileUtc(options.ServerDirectory, Path.Combine(options.ServerDirectory, ServerFileName));
                    var anotherBuild = IsAnotherBuild(running, options.ServerDirectory, newestHere);
                    var modeNote = ModeNote(running, options.StartsLocalOnly);
                    if (Replaces(running, named, anotherBuild, options.StartsLocalOnly))
                    {
                        if (await StopAsync(transport, running, cancellationToken))
                        {
                            logger.LogInformation("Stopped an idle node of another {What} (from {Folder}, written {Written}, {Mode}) to start this client's",
                                anotherBuild ? "build" : "mode", running.InstallFolder ?? "an older node", running.BuildWrittenUtc,
                                running.LocalOnly ? "local-only" : "not local-only");
                            return await StartAsync(transport, socketPath, cancellationToken);
                        }
                        logger.LogWarning("An idle node of another {What} (pid {Pid}) would not stop; it is used as it is", anotherBuild ? "build" : "mode", running.ProcessId);
                    }
                    if (modeNote is not null)
                    {
                        logger.LogWarning("The node on {Socket} (pid {Pid}) is used in the other mode: {Note}", socketPath, running.ProcessId, modeNote);
                        return new LocalNode(LocalNodeOutcome.Found, transport, running, $"Connected to the node on {socketPath}; {modeNote}", modeNote);
                    }
                    return new LocalNode(LocalNodeOutcome.Found, transport, running, $"Connected to the node on {socketPath}");
                }
                if (named)
                {
                    return new LocalNode(LocalNodeOutcome.AnotherWire, transport, running,
                        $"The node on {socketPath} speaks wire {running.WireVersion}, this client {NodeWire.Version}");
                }
                if (running.HoldsHardware)
                {
                    return new LocalNode(LocalNodeOutcome.BusyWithAnotherWire, transport, running,
                        $"A node of another version (build {running.Version}) is running the rig; it is left running, and can be restarted once its run ends");
                }
                // A shared node of the other mode is a rig someone shares, and this client's replacement would be off the LAN
                // (as in Replaces): left running as one holding hardware is, and said.
                if (running.IsShared && running.LocalOnly != options.StartsLocalOnly)
                {
                    var sharedNote = ModeNote(running, options.StartsLocalOnly);
                    return new LocalNode(LocalNodeOutcome.BusyWithAnotherWire, transport, running,
                        $"A node of another version (build {running.Version}) shares the rig on the LAN; it is left running; {sharedNote}", sharedNote);
                }
                if (!await StopAsync(transport, running, cancellationToken))
                {
                    return new LocalNode(LocalNodeOutcome.CouldNotStart, null, null,
                        $"An idle node of another version (pid {running.ProcessId}) would not stop, so no node of this version could start");
                }
                logger.LogInformation("Stopped an idle node of wire {Wire} (build {Build}) to start one of wire {Ours}", running.WireVersion, running.Version, NodeWire.Version);
            }
            else if (named)
            {
                return new LocalNode(LocalNodeOutcome.NamedNodeUnreachable, null, null, $"No node answers on {socketPath}: {asked.Error}");
            }
            else if (await NodeSocket.IsListeningAsync(socketPath, cancellationToken).ConfigureAwait(false))
            {
                // Its lock keeps every other node off this socket: one started now would only end again.
                return new LocalNode(LocalNodeOutcome.CouldNotStart, null, null,
                    $"A node listens on {socketPath} but did not answer within {options.ReadyBudget.TotalSeconds:0} s: {asked.Error}");
            }
            else if (options.AnotherAccountProbe is { } probe && await AskAsync(NodeTransport.OverTcp(probe), cancellationToken) is { } service)
            {
                // Reached on TCP 1888, so never local-only: a local-only client uses it as it is and says so.
                var accountNote = ModeNote(service, options.StartsLocalOnly, "it runs under another account");
                return new LocalNode(LocalNodeOutcome.AnotherAccount, NodeTransport.OverTcp(probe), service,
                    $"Using the node already running on this machine under another account, at {probe}"
                    + (accountNote is null ? "" : $"; {accountNote}"), accountNote);
            }

            return await StartAsync(transport, socketPath, cancellationToken);
        }

        /// <summary>
        /// Whether <paramref name="node"/> runs another build than the one a client would start from
        /// <paramref name="serverDirectory"/>, whose newest code was written at <paramref name="newestHere"/>: it runs from
        /// another folder, or that folder has newer code than it had when the node started, or the node does not say (it
        /// predates saying, so it is older).
        /// </summary>
        internal static bool IsAnotherBuild(NodeInfoDto node, string serverDirectory, DateTime? newestHere)
        {
            if (node.InstallFolder is not { Length: > 0 } folder || node.BuildWrittenUtc is not { } written)
            {
                return true;
            }
            if (!string.Equals(Normalized(folder), Normalized(serverDirectory), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                return true;
            }
            return newestHere is { } here && here > written.UtcDateTime;

            static string Normalized(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }

        /// <summary>
        /// Whether a client replaces <paramref name="running"/>, a node of its own wire, with one it starts: one of another
        /// build (<paramref name="anotherBuild"/>) or of another mode than the client would start (<paramref name="clientLocalOnly"/>,
        /// <see cref="LocalOnlyMode"/>), and only while it is idle and no client is attached; never on a named socket. A
        /// node shared on the LAN is never replaced by a client of the other mode, whatever its build: it is a rig someone
        /// shares, and the replacement would be local-only, off the LAN (an agent's worktree build is always another
        /// build). It is used as it is and the client says so (<see cref="ModeNote"/>).
        /// </summary>
        internal static bool Replaces(NodeInfoDto running, bool named, bool anotherBuild, bool clientLocalOnly) =>
            !named && running is { HoldsHardware: false, ClientsAttached: 0 }
            && !(running.IsShared && running.LocalOnly != clientLocalOnly)
            && (anotherBuild || running.LocalOnly != clientLocalOnly);

        /// <summary>
        /// What a client says about <paramref name="node"/> when it is not in the mode the client would start one in
        /// (<paramref name="clientLocalOnly"/>, <see cref="LocalOnlyMode"/>), or null when it is. A node of the other mode is
        /// replaced while idle and unattended; otherwise it is used, and this is how the client says so, never silently.
        /// </summary>
        internal static string? ModeNote(NodeInfoDto node, bool clientLocalOnly, string? reason = null)
        {
            if (node.LocalOnly == clientLocalOnly)
            {
                return null;
            }

            var why = reason ?? (node.HoldsHardware ? "it is holding the rig"
                : node.ClientsAttached > 0 ? "another client is attached to it"
                : node.IsShared ? "it shares the rig on the LAN"
                : "it was not replaced");
            return node.LocalOnly
                ? $"it is local-only (no LAN, no network discovery of devices) and this client is not; {why}, so it stays so until it restarts"
                : $"it is not local-only and this client is ({LocalOnlyMode.EnvironmentVariable}), so it may bind the network; {why}";
        }

        private async Task<LocalNode> StartAsync(NodeTransport transport, string socketPath, CancellationToken cancellationToken)
        {
            var server = Path.Combine(options.ServerDirectory, ServerFileName);
            if (!File.Exists(server))
            {
                return new LocalNode(LocalNodeOutcome.ServerMissing, null, null,
                    $"tianwen-server is not beside this program, where it was looked for: {server}");
            }

            var environment = new Dictionary<string, string?>(options.ClockEnvironment);
            foreach (var (name, value) in options.Environment)
            {
                environment[name] = value;
            }
            var dataRoot = environment.GetValueOrDefault(TianWenDataRoot.EnvironmentVariable) is { Length: > 0 } root
                ? Path.GetFullPath(root)
                : TianWenDataRoot.Directory.FullName;
            Directory.CreateDirectory(dataRoot);
            // A refusal is read only after it was written by THIS start (#1077).
            NodeStartRefusal.Clear(dataRoot);

            using var keeper = DetachedProcess.Start(server, options.KeeperArguments(socketPath), dataRoot, environment);
            logger.LogInformation("Started the node's keeper {Server}, pid {Pid}{Breakaway}", server, keeper.Id,
                keeper.OutlivesClient ? "" : ", which could not break away from this program's job");

            var started = timeProvider.GetTimestamp();
            while (timeProvider.GetElapsedTime(started) < options.ReadyBudget)
            {
                if (await AskAsync(transport, cancellationToken) is { } node)
                {
                    return keeper.OutlivesClient
                        ? new LocalNode(LocalNodeOutcome.Started, transport, node, $"Started the node on {socketPath}")
                        : new LocalNode(LocalNodeOutcome.StartedWithTheClient, transport, node,
                            "Started the node, but it will not outlive this window: the program that started this one does not let it break away");
                }

                // Another client's node won the socket first: its keeper ended with AlreadyRunning, and that node is the one.
                if (keeper.TryGetExitCode(out var exit) && exit != NodeExitCodes.AlreadyRunning)
                {
                    return new LocalNode(LocalNodeOutcome.CouldNotStart, null, null,
                        $"The node's keeper ended with {exit} before the node answered; {WhyItDidNotStart(dataRoot)}");
                }

                await timeProvider.SleepAsync(PollInterval, cancellationToken).ConfigureAwait(false);
            }

            return new LocalNode(LocalNodeOutcome.CouldNotStart, null, null,
                $"The node did not answer on {socketPath} within {options.ReadyBudget.TotalSeconds:0} s; {WhyItDidNotStart(dataRoot)}");
        }

        /// <summary>Asks the node to stop, then waits until it no longer answers.</summary>
        private async Task<bool> StopAsync(NodeTransport transport, NodeInfoDto running, CancellationToken cancellationToken)
        {
            var started = timeProvider.GetTimestamp();
            var accepted = false;
            while (timeProvider.GetElapsedTime(started) < options.ReadyBudget)
            {
                // A shutdown request lost to a loaded machine (a refused or reset connect) is asked again while the node
                // still answers, and a node is gone only when nothing listens on its socket: one lost ASK is not a stopped
                // node (#2561, the request failed in 1 ms and the next ask, timing out, was taken as the node having gone).
                if (!accepted)
                {
                    using var http = transport.CreateHttpClient();
                    var asked = await new TianWenNodeClient(http, new NodeTimeouts(AskBudget, AskBudget, AskBudget))
                        .ShutdownNodeAsync(cancellationToken).ConfigureAwait(false);
                    accepted = asked.IsSuccess;
                    if (!accepted)
                    {
                        logger.LogWarning("Asking node pid {Pid} to stop failed: {Error}", running.ProcessId, asked.Error);
                    }
                }

                if (await AskAsync(transport, cancellationToken) is null && !(transport.SocketPath is { } path && await NodeSocket.IsListeningAsync(path, cancellationToken).ConfigureAwait(false)))
                {
                    return true;
                }
                await timeProvider.SleepAsync(PollInterval, cancellationToken).ConfigureAwait(false);
            }
            return false;
        }

        /// <summary>
        /// Waits for a node that did not answer the first ask, for as long as a node this client starts is given
        /// (<see cref="LocalNodeOptions.ReadyBudget"/>), but only while something listens on the socket. A node that is up and
        /// slow to answer its first request, as one on a loaded machine is, is waited for rather than reported gone (#1070:
        /// a test's own node, serving, was "No node answers" after one 2 s ask); a socket nothing listens on is answered at
        /// once. A named socket is only ever connected to, so this wait is the only recovery it has. On the client's own socket
        /// a start went ahead instead: the node started ended again, for the slow one holds the lock, and the slow one was then
        /// taken for it, whatever build it was, whichever mode it was in and whatever wire it spoke (#3024).
        /// </summary>
        private async Task<NodeResult<NodeInfoDto>> WaitForListeningNodeAsync(NodeTransport transport, string socketPath,
            NodeResult<NodeInfoDto> first, CancellationToken cancellationToken)
        {
            var last = first;
            var started = timeProvider.GetTimestamp();
            var said = false;
            while (timeProvider.GetElapsedTime(started) < options.ReadyBudget && await NodeSocket.IsListeningAsync(socketPath, cancellationToken).ConfigureAwait(false))
            {
                if (!said)
                {
                    logger.LogInformation("The node on {Socket} is listening but did not answer ({Error}); asking again", socketPath, first.Error);
                    said = true;
                }
                await timeProvider.SleepAsync(PollInterval, cancellationToken).ConfigureAwait(false);
                last = await AskWithReasonAsync(transport, cancellationToken);
                if (last.Value is not null)
                {
                    return last;
                }
            }
            return last;
        }

        /// <summary>The node's answer, or null when nothing answers there within a short budget.</summary>
        private static async Task<NodeInfoDto?> AskAsync(NodeTransport transport, CancellationToken cancellationToken)
            => (await AskWithReasonAsync(transport, cancellationToken)).Value;

        /// <summary>As <see cref="AskAsync"/>, with why nothing answered: a timeout and a refused connection are different facts.</summary>
        private static async Task<NodeResult<NodeInfoDto>> AskWithReasonAsync(NodeTransport transport, CancellationToken cancellationToken)
        {
            using var http = transport.CreateHttpClient();
            var client = new TianWenNodeClient(http, new NodeTimeouts(AskBudget, AskBudget, AskBudget));
            return await client.GetNodeAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// What a node that failed to come up said, in its own words when it left them (<see cref="NodeStartRefusal"/>: a
        /// refusal comes before any log does, and its stderr reaches no one), else where it wrote what happened.
        /// </summary>
        private static string WhyItDidNotStart(string dataRoot)
            => NodeStartRefusal.TryRead(dataRoot) is { } reason ? $"it said: {reason}" : DescribeLogs(dataRoot);

        /// <summary>Where a node that failed to come up wrote what happened: the newest server and keeper logs.</summary>
        private static string DescribeLogs(string dataRoot)
        {
            var logs = Path.Combine(dataRoot, "Logs");
            if (!Directory.Exists(logs))
            {
                return $"it wrote no log under {logs}";
            }

            var newest = FileEnumeration.EnumerateFiles(logs, ".log", recursive: true)
                .Select(static path => new FileInfo(path))
                .Where(static file => file.Name.StartsWith("Server_", StringComparison.Ordinal) || file.Name.StartsWith("Keeper_", StringComparison.Ordinal))
                .GroupBy(static file => file.Name.StartsWith("Server_", StringComparison.Ordinal))
                .Select(static group => group.MaxBy(static file => file.LastWriteTimeUtc))
                .OfType<FileInfo>()
                .Select(static file => file.FullName)
                .ToArray();
            return newest.Length > 0 ? $"see {string.Join(" and ", newest)}" : $"it wrote no log under {logs}";
        }
    }
}

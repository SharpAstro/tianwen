using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Hosting.Dto;
using TianWen.Lib.Devices;
using TianWen.RemoteClient;

namespace TianWen.UI.Abstractions;

/// <summary>
/// This computer's own node, over its socket (P6 of docs/plans/hardware-in-the-server.md, #936): the node the GUI or the TUI
/// found or started (<see cref="LocalNodeLauncher"/>), which holds this computer's devices and runs its sessions, so a
/// window that dies or wedges takes none of them with it. The local view reads it as it reads any rig
/// (<see cref="NodeConnection"/>); what differs is that its profile is the app's own active profile and that its prompts are
/// brought to the front, as a session run in this process always was.
/// </summary>
public sealed class LocalNodeConnection : NodeConnection
{
    private readonly GuiAppState _app;
    private readonly RigKeys? _keys;
    private readonly ITimeProvider _timeProvider;

    private LocalNodeConnection(ViewContext local, NodeTransport transport, NodeInfoDto node, LocalNodeOutcome outcome, string? modeNote,
        GuiAppState app, RigKeys? keys, ITimeProvider timeProvider, ILogger logger, CancellationToken cancellationToken)
        : base(local, transport, promptsApp: app, keys, timeProvider, logger, cancellationToken)
    {
        _app = app;
        _keys = keys;
        _timeProvider = timeProvider;
        Node = node;
        Outcome = outcome;
        ModeNote = modeNote;
    }

    /// <summary>The node's answer when it was found or started: its stable id, its version, whether it is shared.</summary>
    public NodeInfoDto Node { get; }

    /// <summary>
    /// How this client came to the node: found running, started (and outliving this client), or started with this client
    /// because its job would not let the node break away, which the app says, since the rig then ends with the window.
    /// </summary>
    public LocalNodeOutcome Outcome { get; }

    /// <summary>
    /// Set when the node is used in the other mode than this client would start one in (<see cref="Node.Lib.LocalOnlyMode"/>,
    /// <see cref="LocalNode.ModeNote"/>): an ordinary window on a local-only node misses its WiFi devices and its LAN, so the app says so.
    /// </summary>
    public string? ModeNote { get; }

    /// <summary>
    /// Set when the node reached on loopback is not the one this computer paired with there (#2981), so the app says it:
    /// it is a rig like any other until paired.
    /// </summary>
    public string? AnotherNodeNote { get; private init; }

    /// <summary>
    /// Whether what is typed as a secret may go to the node: over its socket, or over an encrypted connection to the key
    /// this window paired with (#2981), never over plain HTTP.
    /// </summary>
    public bool CarriesSecrets => Transport.SocketPath is not null || Transport.IsEncrypted;

    private protected override void OnKeyKept()
    {
        if (Transport.SocketPath is null)
        {
            _keys?.KeepPairedLocalNode(Node.NodeId);
        }
    }

    private protected override string Name => "this computer's node";

    internal override string PairingName => "this computer's node";

    /// <summary>
    /// The node, under another account on loopback, connected to anew once this client paired with it: this connection is
    /// let go first, since the new one takes over the local view, and the node is found again by its node id, encrypted to
    /// the key kept for it.
    /// </summary>
    public async Task<LocalNodeConnection> ReconnectPairedAsync(ViewContexts contexts, CancellationToken cancellationToken)
    {
        var address = Transport.BaseAddress;
        await DisposeAsync().ConfigureAwait(false);
        var transport = _keys?.TransportFor(Node.NodeId, address) ?? NodeTransport.OverTcp(address);
        return new LocalNodeConnection(contexts.Local, transport, Node, Outcome, ModeNote, _app, _keys, _timeProvider, Logger, cancellationToken);
    }

    private protected override void OnProfileRead(Profile profile) => _app.ActiveProfile = profile;

    private protected override Profile? ProfileOnView => _app.ActiveProfile;

    /// <summary>
    /// Finds the machine's node, or starts one, and connects this computer's view to it. The view takes the node's stable id,
    /// so the rig picker and the Home board leave it out: this computer's node is never a rig of its own. Returns null and
    /// the launcher's reason, in words a user can act on, when there is no node to reach (a broken install, a node that
    /// did not come up).
    /// </summary>
    /// <param name="keys">The keys of the nodes this client paired with, for one it reaches over TCP: a node under another
    /// account, on loopback, which is the LAN to it (P6b). Null keeps none.</param>
    public static async Task<(LocalNodeConnection? Connection, string Message)> FindOrStartAsync(
        ViewContexts contexts, GuiAppState app, LocalNodeOptions options, RigKeys? keys, ITimeProvider timeProvider,
        ILogger logger, CancellationToken cancellationToken)
    {
        var found = await new LocalNodeLauncher(options, timeProvider, logger).FindOrStartAsync(cancellationToken).ConfigureAwait(false);
        if (found is not { Transport: { } transport, Node: { } node })
        {
            logger.LogWarning("No node to hold this computer's rig ({Outcome}): {Message}", found.Outcome, found.Message);
            return (null, found.Message);
        }

        contexts.Local.NodeId = node.NodeId;
        string? another = null;
        if (transport.SocketPath is null && keys is not null)
        {
            // Over TCP the node is a rig like any other: what says it is this computer's is a pairing with it (#2981).
            // Where that cannot be read, this may be the paired node, so nothing goes to it over plain HTTP.
            var read = keys.TryReadPairedLocalNode(out var paired);
            if (paired is not null && !string.Equals(paired, node.NodeId, StringComparison.Ordinal))
            {
                another = $"The node answering at {transport.BaseAddress} is not the one this computer paired with: it is another";
                logger.LogWarning("{Note} (node {NodeId}, paired with {Paired})", another, node.NodeId, paired);
            }
            transport = (!read || string.Equals(paired, node.NodeId, StringComparison.Ordinal)) && keys.KeyOf(node.NodeId) is null
                ? NodeTransport.Withheld(transport.BaseAddress)
                : keys.TransportFor(node.NodeId, transport.BaseAddress);
        }
        logger.LogInformation("This computer's node {NodeId} ({Outcome}): {Message}", node.NodeId, found.Outcome, found.Message);
        return (new LocalNodeConnection(contexts.Local, transport, node, found.Outcome, found.ModeNote, app, keys, timeProvider, logger, cancellationToken)
        {
            AnotherNodeNote = another,
        }, found.Message);
    }
}

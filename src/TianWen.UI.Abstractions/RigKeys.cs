using LAN.Lib;
using Microsoft.Extensions.Logging;
using SharpAstro.AppShell;
using System;
using System.IO;
using TianWen.Hosting.Api;
using TianWen.Lib.Devices;
using TianWen.RemoteClient;

namespace TianWen.UI.Abstractions;

/// <summary>
/// What this client holds of its pairings (#2981): the key of each rig it paired with, by the node's stable id, in the
/// credential store (where the token from before pairing was, which is dropped), and this computer's own key, made at the
/// first pairing. A rig's key held means every connection to that rig is encrypted to it, and no other way goes to it.
/// Also this window's one <see cref="Limit"/> of pairing codes, counted in a file in the data root since the GUI and the
/// TUI share it. With no store (a test's host) nothing is kept past the process.
/// </summary>
public sealed class RigKeys
{
    private const string LimitFile = "pairing-codes.txt";

    private readonly ICredentialStore? _store;
    private readonly LanDeviceKeys? _own;
    private readonly ILogger _logger;

    public RigKeys(ICredentialStore? store, DirectoryInfo dataFolder, ITimeProvider timeProvider, ILogger logger)
    {
        _store = store;
        _logger = logger;
        _own = store is null ? null : new LanDeviceKeys(dataFolder.FullName, DeviceKeyStore.For(store, dataFolder));
        Limit = new LanPairingLimit(timeProvider.System, Path.Combine(dataFolder.FullName, LimitFile));
    }

    /// <summary>How many codes this computer gives out, across the programs that share the data root.</summary>
    public LanPairingLimit Limit { get; }

    /// <summary>This computer's key, made now if it has none: for a pairing, the only reason to have one.</summary>
    /// <exception cref="LanDeviceKeyException">There is one and it cannot be read, or a new one cannot be kept.</exception>
    public async System.Threading.Tasks.Task<LanDeviceKey> OwnForPairingAsync(System.Threading.CancellationToken cancellationToken) =>
        _own is { } own
            ? await own.ReadOrMakeAsync(cancellationToken).ConfigureAwait(false)
            : throw new LanDeviceKeyException("This computer has nowhere to keep a key, so it cannot pair");

    /// <summary>The key kept for the node <paramref name="nodeId"/>, or null. A token kept from before pairing is dropped.</summary>
    public LanPeerKey? KeyOf(string nodeId)
    {
        if (_store is null)
        {
            return null;
        }
        try
        {
            var kept = _store.Get(NameOf(nodeId));
            if (kept is null)
            {
                return null;
            }
            if (LanPeerKey.TryParse(kept, out var key))
            {
                return key;
            }
            _store.Set(NameOf(nodeId), null);
            _logger.LogInformation("Dropped the control kept for node {NodeId} from before pairing: pair with it again", nodeId);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the key kept for node {NodeId}", nodeId);
            return null;
        }
    }

    /// <summary>Keeps the rig's <paramref name="key"/> for the node <paramref name="nodeId"/>. A failure keeps it for this process only, and says so.</summary>
    public void Keep(string nodeId, LanPeerKey key)
    {
        if (_store is null)
        {
            return;
        }
        try
        {
            _store.Set(NameOf(nodeId), key.ToString());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not keep the key of node {NodeId}: it lasts until this program exits", nodeId);
        }
    }

    /// <summary>
    /// How to reach the node <paramref name="nodeId"/> at <paramref name="address"/>: encrypted to its key when this
    /// client holds one, from the first request on; else plain HTTP, with nothing of this client's in it. A rig whose key is
    /// held is never reached without it: with this computer's own key not to be read, it is asked with one of this run
    /// only, which no rig has granted.
    /// </summary>
    public NodeTransport TransportFor(string nodeId, Uri address)
    {
        if (KeyOf(nodeId) is not { } rig)
        {
            return NodeTransport.OverTcp(address);
        }
        LanDeviceKey? own = null;
        try
        {
            own = _own?.Read();
        }
        catch (LanDeviceKeyException ex)
        {
            _logger.LogWarning(ex, "This computer's key cannot be read, so node {NodeId} is only watched", nodeId);
        }
        return NodeTransport.OverTcp(address, own ?? LanDeviceKey.Create(), rig);
    }

    // Beside a device's secrets, under a name no device id takes.
    private static string NameOf(string nodeId) => ICredentialStore.KeyFor($"tianwen-node-{nodeId}", "grant");
}

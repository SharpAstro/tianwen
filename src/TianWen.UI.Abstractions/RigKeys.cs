using LAN.Lib;
using Microsoft.Extensions.Logging;
using SharpAstro.AppShell;
using System;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Collections.Generic;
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

    // The node id of the node under another account that this computer paired with, where the store would not take it.
    private string? _unstoredLocalNode;

    // A key the store would not take, kept for as long as this program runs.
    private readonly ConcurrentDictionary<string, LanPeerKey> _unstored = new ConcurrentDictionary<string, LanPeerKey>(StringComparer.Ordinal);

    private readonly ICredentialStore? _store;
    private readonly LanDeviceKeys? _own;
    private readonly ILogger _logger;
    private readonly Lazy<LanPairingLimit> _limit;

    public RigKeys(ICredentialStore? store, DirectoryInfo dataFolder, ITimeProvider timeProvider, ILogger logger)
    {
        _store = store;
        _logger = logger;
        _own = store is null ? null : new LanDeviceKeys(dataFolder.FullName, DeviceKeyStore.For(store, dataFolder));
        // The folder is read at the first pairing: a host that never pairs need not have one.
        _limit = new Lazy<LanPairingLimit>(() => new LanPairingLimit(timeProvider.System, Path.Combine(dataFolder.FullName, LimitFile)));
    }

    /// <summary>How many codes this computer gives out, across the programs that share the data root.</summary>
    public LanPairingLimit Limit => _limit.Value;

    /// <summary>This computer's key, made now if it has none: for a pairing, the only reason to have one.</summary>
    /// <exception cref="LanDeviceKeyException">There is one and it cannot be read, or a new one cannot be kept.</exception>
    public async System.Threading.Tasks.Task<LanDeviceKey> OwnForPairingAsync(System.Threading.CancellationToken cancellationToken) =>
        _own is { } own
            ? await own.ReadOrMakeAsync(cancellationToken).ConfigureAwait(false)
            : throw new LanDeviceKeyException("This computer has nowhere to keep a key, so it cannot pair");

    /// <summary>
    /// The key kept for the node <paramref name="nodeId"/>, or null when there is none or it cannot be read. A token kept
    /// from before pairing is dropped; an entry in another form, which a newer version may have written, stays.
    /// </summary>
    public LanPeerKey? KeyOf(string nodeId)
    {
        if (_unstored.TryGetValue(nodeId, out var held))
        {
            return held;
        }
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
            if (IsTokenFromBeforePairing(kept))
            {
                _store.Set(NameOf(nodeId), null);
                _logger.LogInformation("Dropped the control kept for node {NodeId} from before pairing: pair with it again", nodeId);
            }
            else
            {
                _logger.LogWarning("What is kept for node {NodeId} is no key this version reads", nodeId);
            }
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the key kept for node {NodeId}", nodeId);
            return null;
        }
    }

    // LAN.Lib's bearer token, as it was kept before pairing: 32 random bytes in base64url.
    private static bool IsTokenFromBeforePairing(string kept) => kept.Length == 43 && Base64Url.IsValid(kept);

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
            _unstored.TryRemove(nodeId, out _);
        }
        catch (Exception ex)
        {
            _unstored[nodeId] = key;
            _logger.LogWarning(ex, "Could not keep the key of node {NodeId}: it lasts until this program exits", nodeId);
        }
    }

    /// <summary>
    /// The node id of the node under another account, reached on loopback, that this computer paired with (#2981), or null
    /// for none: one that answers there with another id is another. False when it cannot be read, which is not "none".
    /// </summary>
    public bool TryReadPairedLocalNode(out string? nodeId)
    {
        nodeId = _unstoredLocalNode;
        if (nodeId is not null)
        {
            return true;
        }
        try
        {
            nodeId = _store?.Get(LocalNodeName);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read which node on this computer was paired with");
            return false;
        }
    }

    /// <summary>Keeps <paramref name="nodeId"/> as what <see cref="TryReadPairedLocalNode"/> reads.</summary>
    public void KeepPairedLocalNode(string nodeId)
    {
        if (_store is null)
        {
            return;
        }
        try
        {
            _store.Set(LocalNodeName, nodeId);
            _unstoredLocalNode = null;
        }
        catch (Exception ex)
        {
            _unstoredLocalNode = nodeId;
            _logger.LogWarning(ex, "Could not keep which node on this computer was paired with: it lasts until this program exits");
        }
    }

    private static string LocalNodeName => ICredentialStore.KeyFor("tianwen-local-node", "id");

    /// <summary>
    /// How to reach the node <paramref name="nodeId"/> at <paramref name="address"/>: encrypted to its key when this
    /// client holds one, from the first request on; else plain HTTP, with nothing of this client's in it. A rig whose key is
    /// held is never reached without it: with this computer's own key not to be read, it is asked with one of this run
    /// only, which no rig has granted.
    /// </summary>
    /// <param name="others">Where else the rig may be (<see cref="NodeTransport.OverTcp(Uri, LanDeviceKey, LanPeerKey, Func{IEnumerable{Uri}})"/>).</param>
    public NodeTransport TransportFor(string nodeId, Uri address, Func<IEnumerable<Uri>>? others = null)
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
        return NodeTransport.OverTcp(address, own ?? LanDeviceKey.Create(), rig, others);
    }

    // Beside a device's secrets, under a name no device id takes.
    private static string NameOf(string nodeId) => ICredentialStore.KeyFor($"tianwen-node-{nodeId}", "grant");
}

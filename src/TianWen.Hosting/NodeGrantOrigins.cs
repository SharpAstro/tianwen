using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;

namespace TianWen.Hosting;

/// <summary>What is kept of a grant beside it: the key that made it (null: the rig itself), and where its request came from.</summary>
internal sealed record GrantOrigin(string? By, string? Address);

/// <summary>
/// Who allowed what (#2981), which <see cref="LAN.Lib.LanGrant"/> has no place for: each grant's <see cref="GrantOrigin"/>
/// by its key, and each always allowed host name's maker key. What the rig itself allowed, over the node's socket, has no
/// maker and so no host entry. A maker is its KEY and never its grant's id (#2995): a second pairing of a key replaces the
/// grant and its id, and what that key made stays with it without anything being moved. Kept beside the grants in the data
/// root, through the same atomic writer. Never changed in place: <see cref="NodeAccess"/> replaces it whole, under its one
/// write gate.
/// </summary>
internal sealed record NodeGrantOrigins(Dictionary<string, GrantOrigin> Grants, Dictionary<string, string> Hosts)
{
    public const string FileName = "node-grant-origins.json";

    public static NodeGrantOrigins Empty => new NodeGrantOrigins(new Dictionary<string, GrantOrigin>(StringComparer.Ordinal),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    /// <summary>A copy to change, which then takes this one's place.</summary>
    public NodeGrantOrigins Copy() => new NodeGrantOrigins(new Dictionary<string, GrantOrigin>(Grants, StringComparer.Ordinal),
        new Dictionary<string, string>(Hosts, StringComparer.OrdinalIgnoreCase));

    public string? MakerOf(string key) => Grants.TryGetValue(key, out var origin) ? origin.By : null;

    /// <summary><paramref name="key"/> and every key it gave a grant to, and those gave one to, down the line.</summary>
    public HashSet<string> MadeBy(string key)
    {
        var all = new HashSet<string>(StringComparer.Ordinal) { key };
        bool grew;
        do
        {
            grew = false;
            foreach (var (made, origin) in Grants)
            {
                if (origin.By is { } by && all.Contains(by))
                {
                    grew |= all.Add(made);
                }
            }
        }
        while (grew);
        return all;
    }

    /// <summary>
    /// What a load does with what <paramref name="held"/>, the keys that hold a grant, do not bear out (#2995): an origin
    /// without a grant goes; a grant whose maker holds none any more is ended with it (<paramref name="endedKeys"/>), and
    /// those it made; so is a host name such a maker allowed (<paramref name="endedHosts"/>). Nothing made by a maker that
    /// is gone becomes the rig's own. Returns whether anything changed.
    /// </summary>
    public bool Prune(IReadOnlySet<string> held, out List<string> endedKeys, out List<string> endedHosts)
    {
        var holding = new HashSet<string>(held, StringComparer.Ordinal);
        var ended = new List<string>();
        bool shrank;
        do
        {
            shrank = false;
            foreach (var (key, origin) in Grants)
            {
                if (origin.By is { } by && !holding.Contains(by) && holding.Remove(key))
                {
                    ended.Add(key);
                    shrank = true;
                }
            }
        }
        while (shrank);

        var changed = false;
        foreach (var key in Grants.Keys.Where(key => !holding.Contains(key)).ToArray())
        {
            changed |= Grants.Remove(key);
        }
        endedKeys = ended;
        endedHosts = [.. Hosts.Where(host => !holding.Contains(host.Value)).Select(static host => host.Key)];
        foreach (var host in endedHosts)
        {
            changed |= Hosts.Remove(host);
        }
        return changed || ended.Count > 0;
    }

    public static async Task<NodeGrantOrigins> LoadAsync(IExternal external, CancellationToken cancellationToken)
    {
        var read = await external.TryReadJsonAsync(PathOf(external), NodeGrantOriginsJsonContext.Default.NodeGrantOrigins, ct: cancellationToken).ConfigureAwait(false);
        // What was read compares ordinally; host names do not.
        return read is null ? Empty : new NodeGrantOrigins(new Dictionary<string, GrantOrigin>(read.Grants, StringComparer.Ordinal),
            new Dictionary<string, string>(read.Hosts, StringComparer.OrdinalIgnoreCase));
    }

    public Task SaveAsync(IExternal external, CancellationToken cancellationToken) =>
        external.AtomicWriteJsonAsync(PathOf(external), this, NodeGrantOriginsJsonContext.Default.NodeGrantOrigins, cancellationToken);

    private static string PathOf(IExternal external) => Path.Combine(external.AppDataFolder.FullName, FileName);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(NodeGrantOrigins))]
internal partial class NodeGrantOriginsJsonContext : JsonSerializerContext;

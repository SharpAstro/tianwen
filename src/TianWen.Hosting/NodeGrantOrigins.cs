using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;

namespace TianWen.Hosting;

/// <summary>What is kept of a grant beside it: the grant that made it (null: the rig itself), and where its request came from.</summary>
internal sealed record GrantOrigin(string? By, string? Address);

/// <summary>
/// Who allowed what (#2981), which <see cref="LAN.Lib.LanGrant"/> has no place for: each grant's <see cref="GrantOrigin"/>
/// by its id, and each always allowed host name's maker grant. What the rig itself allowed, over the node's socket, has no
/// maker and so no host entry. Kept beside the grants in the data root, through the same atomic writer. Never changed in
/// place: <see cref="NodeAccess"/> replaces it whole, under its one write gate.
/// </summary>
internal sealed record NodeGrantOrigins(Dictionary<string, GrantOrigin> Grants, Dictionary<string, string> Hosts)
{
    public const string FileName = "node-grant-origins.json";

    public static NodeGrantOrigins Empty => new NodeGrantOrigins(new Dictionary<string, GrantOrigin>(StringComparer.Ordinal),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    /// <summary>A copy to change, which then takes this one's place.</summary>
    public NodeGrantOrigins Copy() => new NodeGrantOrigins(new Dictionary<string, GrantOrigin>(Grants, StringComparer.Ordinal),
        new Dictionary<string, string>(Hosts, StringComparer.OrdinalIgnoreCase));

    public string? MakerOf(string grantId) => Grants.TryGetValue(grantId, out var origin) ? origin.By : null;

    /// <summary><paramref name="id"/> and every grant it made, and those made, down the line.</summary>
    public HashSet<string> MadeBy(string id)
    {
        var all = new HashSet<string>(StringComparer.Ordinal) { id };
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

    /// <summary>Whether this leaves out anything it says of a grant that is not among <paramref name="held"/>.</summary>
    public bool Prune(IReadOnlySet<string> held)
    {
        var changed = false;
        foreach (var id in Grants.Keys.Where(id => !held.Contains(id)).ToArray())
        {
            changed |= Grants.Remove(id);
        }
        foreach (var (id, origin) in Grants.ToArray())
        {
            if (origin.By is { } by && !held.Contains(by))
            {
                Grants[id] = origin with { By = null };
                changed = true;
            }
        }
        foreach (var host in Hosts.Where(host => !held.Contains(host.Value)).Select(static host => host.Key).ToArray())
        {
            changed |= Hosts.Remove(host);
        }
        return changed;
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

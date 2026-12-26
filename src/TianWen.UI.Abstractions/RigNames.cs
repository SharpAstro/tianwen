using LAN.Lib;
using System;
using System.Collections.Generic;
using System.Linq;
using TianWen.Hosting.Api;

namespace TianWen.UI.Abstractions;

/// <summary>
/// A rig's name as it is shown, which comes from the network (#2981): one line of <see cref="Longest"/> characters at most
/// with fewer than six digits, so no rig can put a sentence or a code on this screen. A name that is anything else gives way
/// to its computer's name, else to its address.
/// </summary>
public static class RigNames
{
    /// <summary>The longest a shown name is.</summary>
    public const int Longest = 40;

    /// <summary><paramref name="name"/> where it may be shown, else null.</summary>
    public static string? Shown(string? name) =>
        name is { Length: > 0 and <= Longest }
        && !name.Any(char.IsControl)
        && name.Count(char.IsAsciiDigit) < PairingCode.Digits
            ? name
            : null;

    /// <summary>The labels of <paramref name="peers"/> (<see cref="LanPeer.ResolveLabels"/>) as they are shown, in the same order.</summary>
    public static string[] Labels(IReadOnlyList<LanPeer> peers)
    {
        var labels = LanPeer.ResolveLabels(peers);
        for (var i = 0; i < labels.Length; i++)
        {
            labels[i] = Shown(labels[i]) ?? MachineNames.Shown(peers[i].MachineName) ?? peers[i].EndPoint.Address.ToString();
        }
        // Two rigs that gave way to one name are told apart by where they are.
        foreach (var same in Enumerable.Range(0, labels.Length).GroupBy(i => labels[i]).Where(g => g.Count() > 1).Select(g => g.ToArray()).ToArray())
        {
            foreach (var i in same)
            {
                labels[i] = peers[i].EndPoint.ToString();
            }
        }
        return labels;
    }

    /// <summary>
    /// The titles of every rig a view can list, no two the same (#2981): each binding's, and each announcement's in
    /// <paramref name="peers"/>, in its order (a bound node's announcement takes its binding's title). A binding is titled
    /// by its alias; where another has the title, its computer's name (<see cref="MachineNames.Shown"/>), else its address,
    /// stands beside it. A paired binding keeps the plain alias before an unpaired one. An announcement with no binding
    /// yet gives way to every binding.
    /// </summary>
    /// <param name="reserved">Titles already standing, such as this computer's own card's.</param>
    public static (IReadOnlyDictionary<Guid, string> Bound, string[] Peers) Titles(
        IReadOnlyList<RemoteRigBinding> bindings, IReadOnlyList<LanPeer> peers, params IReadOnlyList<string> reserved)
    {
        var taken = new HashSet<string>(reserved, StringComparer.CurrentCultureIgnoreCase);
        var bound = new Dictionary<Guid, string>();
        foreach (var binding in bindings.OrderByDescending(static b => b.Paired).ThenBy(static b => b.NodeId, StringComparer.Ordinal).ThenBy(static b => b.BindingId))
        {
            var peer = peers.FirstOrDefault(p => string.Equals(p.NodeId, binding.NodeId, StringComparison.OrdinalIgnoreCase));
            var address = peer?.EndPoint.Address.ToString()
                ?? (Uri.TryCreate(binding.LastAddress, UriKind.Absolute, out var at) ? at.Host : null);
            bound[binding.BindingId] = Untaken(taken, binding.Alias, MachineNames.Shown(peer?.MachineName), address);
        }

        var labels = Labels(peers);
        for (var i = 0; i < peers.Count; i++)
        {
            var binding = bindings.FirstOrDefault(b => string.Equals(b.NodeId, peers[i].NodeId, StringComparison.OrdinalIgnoreCase));
            labels[i] = binding is not null
                ? bound[binding.BindingId]
                : Untaken(taken, labels[i], MachineNames.Shown(peers[i].MachineName), peers[i].EndPoint.Address.ToString());
        }
        return (bound, labels);
    }

    // <paramref name="title"/>, or it with what tells it apart, taken from here on.
    private static string Untaken(HashSet<string> taken, string title, string? machine, string? address)
    {
        if (taken.Add(title))
        {
            return title;
        }
        foreach (var beside in (ReadOnlySpan<string?>)[machine, address])
        {
            if (beside is not null && $"{title} ({beside})" is var told && taken.Add(told))
            {
                return told;
            }
        }
        for (var n = 2; ; n++)
        {
            if ($"{title} #{n}" is var numbered && taken.Add(numbered))
            {
                return numbered;
            }
        }
    }
}

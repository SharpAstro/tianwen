using LAN.Lib;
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
}

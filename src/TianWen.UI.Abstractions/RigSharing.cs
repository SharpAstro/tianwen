using System.Collections.Generic;
using TianWen.Hosting.Api;
using TianWen.Hosting.Dto;

namespace TianWen.UI.Abstractions;

/// <summary>
/// Who may command a rig, as its Home card shows it (P6b of docs/plans/hardware-in-the-server.md, decision 13, #1021):
/// whether this client may (its own node always; a rig once it granted this client control), where this client's own
/// request for control stands, and, when this client may manage the rig, who else may: the Sharing panel's read.
/// </summary>
public sealed record RigSharing(bool MayCommand, ControlAsk Ask, NodeAccessDto? Access, bool PairAgain = false,
    ControlReply? Reply = null, PairingCodeField? RequestCode = null, PairingCodeField? SecondCode = null, string? PairingName = null)
{
    /// <summary>A node, as its connection knows it now.</summary>
    public static RigSharing Of(NodeConnection node) => new RigSharing(node.MayCommand, node.Ask, node.Access,
        node.Mirror.Contact.Refusal is TianWen.Lib.Sequencing.NodeContactRefusal.AnotherKey or TianWen.Lib.Sequencing.NodeContactRefusal.NoKey, node.Reply, node.RequestCode, node.SecondCode, node.PairingName);

    /// <summary>
    /// The second code this rig shows for a window whose code was typed right here, or null once that window has connected
    /// or the code was put away (#2981).
    /// </summary>
    public string? ShownSecondCode => Reply is { SecondCode: { } code } reply && !reply.HasConnected(Access) ? code : null;

    /// <summary>
    /// The machine's share setting against what the node does now, in ONE wording for the Sharing panel and
    /// <c>tianwen node grants</c>. Only the present is stated: when a change takes effect depends on how the node
    /// was started (a node a client started follows the setting from its next start, one run by hand listens as its
    /// command line says), which the node does not report.
    /// </summary>
    public static string DescribeLan(NodeAccessDto access) => (access.Shared, access.Listening) switch
    {
        (true, true) => "Shared on the LAN",
        (true, false) => "Shared, but not listening on the LAN now",
        (false, true) => "Not shared, but listening on the LAN now",
        (false, false) => "Not shared on the LAN",
    };

    /// <summary>Whether this client is asking for control now, so the card offers to stop in place of asking.</summary>
    public bool IsAsking => Ask.IsOpen;

    /// <summary>
    /// What the card's button says, or null for none: a rig this client only watches is asked for control; one that answers
    /// with another key than it was paired with, or whose key cannot be read, is paired again only because a person says so.
    /// </summary>
    public string? Offer(bool isOnline) =>
        IsAsking ? "Stop asking"
        : PairAgain ? "Pair again"
        : !MayCommand && isOnline ? "Ask to control"
        : null;

    /// <summary>What a card that is asking says to do, with the first code, or that it asks.</summary>
    public string AskInstruction() => Ask is { Code: { } code, RigName: var rig }
        ? $"Type {code} on {rig}: in its window, or with 'tianwen node allow {PairingCode.Bare(code)}' there"
        : "Asking its owner for control";

    /// <summary>Where an open pairing stands, under the field of the second code.</summary>
    public string AskStatus() => Ask switch
    {
        { State: ControlAskState.AwaitingSecondCode, TriesLeft: { } left and < LAN.Lib.LanCodeEntry.DefaultTries } =>
            $"That is not the code on the rig's screen: {left} {(left == 1 ? "try" : "tries")} left",
        { State: ControlAskState.AwaitingSecondCode } => "The code was right there: now type the code the rig shows",
        _ => "Waiting for the code to be typed on the rig",
    };

    /// <summary>The card's one line: who may command the rig, or, for a rig this client only watches, where its request stands.</summary>
    public string Describe(bool isLocal)
    {
        if (!MayCommand)
        {
            return Ask switch
            {
                { IsOpen: true } => AskStatus(),
                { State: ControlAskState.Declined } => "Watching: its owner declined control",
                { State: ControlAskState.Failed, Message: { } why } => $"Watching: {why}",
                _ when PairAgain => "",
                _ => "Watching: this computer may not command it",
            };
        }

        var parts = new List<string>(4)
        {
            isLocal ? Access is { Shared: true } ? "Shared on the LAN" : "Not shared on the LAN" : "This computer controls it",
        };
        if (Access is { } access)
        {
            if (access.Grants.Length > 0)
            {
                parts.Add(access.Grants.Length == 1 ? "1 client granted control" : $"{access.Grants.Length} clients granted control");
            }
            if (access.Pending is { } pending)
            {
                parts.Add($"{MachineNames.Shown(pending.Label) ?? MachineNames.Unnamed} asks for control");
            }
            if (access.Refused.Length > 0)
            {
                parts.Add(access.Refused.Length == 1 ? "1 application refused" : $"{access.Refused.Length} applications refused");
            }
        }
        return string.Join(", ", parts);
    }
}

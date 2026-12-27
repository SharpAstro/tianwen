using System.Linq;
using TianWen.Hosting.Dto;

namespace TianWen.UI.Abstractions;

/// <summary>Where this client's own pairing with a node stands (#2981).</summary>
public enum ControlAskState
{
    /// <summary>Not asking: never asked, paired, or stopped.</summary>
    None,

    /// <summary>Asked: this client shows the first code, which is typed on the rig.</summary>
    Asking,

    /// <summary>The first code was right on the rig, which shows the second; that one is typed here.</summary>
    AwaitingSecondCode,

    /// <summary>The rig's machine declined, or the first code was typed wrong there too often.</summary>
    Declined,

    /// <summary>The pairing went nowhere. <see cref="ControlAsk.Message"/> says why, in this client's own words.</summary>
    Failed,
}

/// <summary>
/// A pairing as the view shows it: its state; while <see cref="ControlAskState.Asking"/> the first <see cref="Code"/>
/// with the other side's name; while it waits for the second code, the tries left; once it ended, why.
/// </summary>
public sealed record ControlAsk(ControlAskState State, string? Message, string? Code = null, int? TriesLeft = null, string? RigName = null)
{
    /// <summary>Nothing asked.</summary>
    public static readonly ControlAsk None = new ControlAsk(ControlAskState.None, null);

    /// <summary>Whether a pairing is under way.</summary>
    public bool IsOpen => State is ControlAskState.Asking or ControlAskState.AwaitingSecondCode;
}

/// <summary>
/// What this client's answer to a request for control of a node came to: the second code to be typed on the asking window
/// (this side's own, so it may be shown here), or the tries left after a wrong one.
/// </summary>
public sealed record ControlReply(string RequestId, string Asker, string? SecondCode, string? GrantId, int TriesLeft)
{
    /// <summary>
    /// Whether the window that was granted has since come over an encrypted connection, which the node's grant says: the
    /// second code has been typed there, so the screen that shows it is done with it.
    /// </summary>
    public bool HasConnected(NodeAccessDto? access) =>
        GrantId is { } granted && access is { } read && read.Grants.Any(grant => grant.Id == granted && grant.ConnectedAt is not null);
}

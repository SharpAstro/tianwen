using System;

namespace TianWen.Hosting.Dto;

// Control over the LAN by grant (P6b of docs/plans/hardware-in-the-server.md, decision 13, #1021): over TCP a client
// sees, and commands only once the rig's machine has granted it control; another application (Alpaca, ninaAPI), which
// cannot ask, is allowed by its address or its host name.

/// <summary>
/// <c>POST /api/v1/node/control/requests</c>: a window over TCP asks the rig's machine to pair (#2981). The rig takes
/// <see cref="Label"/> only in the form of a computer's name (<see cref="Api.MachineNames.Shown"/>).
/// </summary>
public sealed class ControlRequestDto
{
    /// <summary>Who is asking: the name of its computer.</summary>
    public string Label { get; set; } = "";

    /// <summary>The wire the asker speaks (<see cref="Api.NodeWire.Version"/>); 0 for one that does not say, which is older.</summary>
    public int WireVersion { get; set; }
}

/// <summary>The request made: its id, the secret its asker polls with, which nobody else is told, and the rig's first message of the pairing.</summary>
public sealed class ControlRequestTicketDto
{
    public required string Id { get; init; }

    public required string Secret { get; init; }

    /// <summary>The answerer's commitment (LAN.Lib): what holds it to the key it reveals next.</summary>
    public byte[] Commitment { get; set; } = [];
}

/// <summary><c>POST /api/v1/node/control/requests/{id}/key</c>: the asker's key, with the secret of its ticket.</summary>
public sealed class ControlKeyDto
{
    public string Secret { get; set; } = "";

    public byte[] Key { get; set; } = [];
}

/// <summary>The rig's answer to the asker's key: what it committed to.</summary>
public sealed class ControlRevealDto
{
    public byte[] Reveal { get; set; } = [];
}

/// <summary>
/// <c>POST /api/v1/node/control/requests/{id}/poll</c>: the asker is still there, and wants to know where its request
/// stands. A request whose asker stops polling is withdrawn (<see cref="Api.NodeWire.ControlRequestLapse"/>).
/// </summary>
public sealed class ControlRequestPollDto
{
    public string Secret { get; set; } = "";
}

/// <summary>Where a request for control stands. Numeric on the wire, as every enum there is.</summary>
public enum ControlRequestState
{
    /// <summary>Nothing is known under that id, or not with that secret.</summary>
    Unknown = 0,

    /// <summary>Waiting for the first code to be typed on the rig.</summary>
    Pending = 1,

    /// <summary>The first code was right: the rig has granted the asker's key control, and shows the second code.</summary>
    Granted = 2,

    /// <summary>Declined, or the code was typed wrong there three times.</summary>
    Declined = 3,

    /// <summary>It ended unanswered: its asker stopped polling, or nobody typed the code in time.</summary>
    Withdrawn = 4,
}

/// <summary>A request's state. It carries no code and no secret.</summary>
public sealed class ControlRequestOutcomeDto
{
    public ControlRequestState State { get; init; }
}

/// <summary>
/// <c>POST /api/v1/node/control/requests/{id}/answer</c>, from the rig's machine or a client granted control: the code
/// that the asking window shows, or, with no <see cref="Code"/>, a decline.
/// </summary>
public sealed class ControlAnswerDto
{
    public string? Code { get; set; }
}

/// <summary>
/// What came of an answer: with the right code, the second code to be typed on the asking window and the grant that was
/// made; with a wrong one, how many tries are left (0: the request is over); with a decline, neither.
/// </summary>
public sealed class ControlAnswerReplyDto
{
    public string? SecondCode { get; set; }

    public string? GrantId { get; set; }

    public int TriesLeft { get; set; }
}

/// <summary>A request waiting for its first code. It is shown only once its asker has shown its key.</summary>
public sealed class PendingControlRequestDto
{
    public required string Id { get; init; }

    /// <summary>The asker's computer name, or <see cref="Api.MachineNames.Unnamed"/>.</summary>
    public required string Label { get; init; }

    /// <summary>Where the request came from.</summary>
    public string? Address { get; init; }

    public DateTimeOffset At { get; init; }
}

/// <summary>A client granted control, until revoked.</summary>
public sealed class GrantDto
{
    public required string Id { get; init; }

    public required string Label { get; init; }

    public DateTimeOffset GrantedAt { get; init; }

    /// <summary>When its key first came over an encrypted connection since the node started; null while it has not.</summary>
    public DateTimeOffset? ConnectedAt { get; init; }

    /// <summary>
    /// Where the request for it came from, only where another grant has the same label: a name is the asker's own word, so
    /// the address is what tells the two apart. Null otherwise, and for a grant made without a request.
    /// </summary>
    public string? Address { get; init; }

    /// <summary>The name of the grant that made this one, as <see cref="Named"/> gives it; null when the rig itself did.</summary>
    public string? AllowedBy { get; init; }

    /// <summary>A grant as it is named in a list: its label, with the address it was made from where one is given.</summary>
    public static string Named(string label, string? address) => address is { } from ? $"{label} ({from})" : label;
}

/// <summary>Which protocol another application commands the rig through. Numeric on the wire.</summary>
public enum AppProtocol
{
    Alpaca = 0,

    NinaV2 = 1,
}

/// <summary>An address another application is allowed to command from, until the node restarts.</summary>
public sealed class AllowedAppDto
{
    public required string Address { get; init; }

    /// <summary>The address's forward-confirmed host name, when it has one: what Always allow would remember.</summary>
    public string? Host { get; init; }

    /// <summary>The grant that allowed it, as <see cref="GrantDto.Named"/> gives it; null when the rig itself did.</summary>
    public string? AllowedBy { get; init; }
}

/// <summary>A host name whose applications may always command the node.</summary>
public sealed class AllowedHostDto
{
    public required string Host { get; init; }

    /// <summary>The grant that allowed it, as <see cref="GrantDto.Named"/> gives it; null when the rig itself did.</summary>
    public string? AllowedBy { get; init; }
}

/// <summary>
/// Another application's command refused, one record per address, a retry updating it: the refusal is its request, since
/// it cannot ask. Allow lets it in until the node restarts; Always allow remembers its <see cref="Host"/>.
/// </summary>
public sealed class RefusedAppDto
{
    public required string Address { get; init; }

    /// <summary>The address's forward-confirmed host name, once the lookup has answered; null when it has none.</summary>
    public string? Host { get; init; }

    /// <summary>What the application says it is (its <c>User-Agent</c>).</summary>
    public string? UserAgent { get; init; }

    /// <summary>The Alpaca <c>ClientID</c> it sent, when it sent one.</summary>
    public string? ClientId { get; init; }

    public AppProtocol Protocol { get; init; }

    /// <summary>What it tried, the last time: a method and a path.</summary>
    public required string What { get; init; }

    public DateTimeOffset FirstAt { get; init; }

    public DateTimeOffset LastAt { get; init; }

    public int Attempts { get; init; }
}

/// <summary><c>POST /api/v1/node/access/apps</c>: lets a refused application in.</summary>
public sealed class AppAllowDto
{
    public string Address { get; set; } = "";

    /// <summary>
    /// Remember the address's host name, so it is let in after a restart and a DHCP renewal too; refused for an address
    /// with no forward-confirmed name, which can only be allowed until the node restarts.
    /// </summary>
    public bool Always { get; set; }
}

/// <summary>
/// <c>GET /api/v1/node/access</c>: who may command the node and who was refused, for the Sharing panel; from the rig's
/// machine or a client granted control.
/// </summary>
public sealed class NodeAccessDto
{
    /// <summary>The machine's "Share this rig on the LAN" setting.</summary>
    public bool Shared { get; init; }

    /// <summary>Whether the node listens on the LAN now.</summary>
    public bool Listening { get; init; }

    /// <summary>The request for control waiting for its answer, if one is.</summary>
    public PendingControlRequestDto? Pending { get; init; }

    public GrantDto[] Grants { get; set; } = [];

    public AllowedAppDto[] AppsAllowed { get; set; } = [];

    public AllowedHostDto[] HostsAlwaysAllowed { get; set; } = [];

    public RefusedAppDto[] Refused { get; set; } = [];
}

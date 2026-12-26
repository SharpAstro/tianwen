using System.CommandLine;
using System.Globalization;
using System.Net;
using TianWen.Hosting.Api;
using TianWen.Hosting.Dto;
using TianWen.RemoteClient;
using TianWen.UI.Abstractions;

namespace TianWen.Cli;

/// <summary>
/// Who may command this computer's rig over the LAN (P6b of docs/plans/hardware-in-the-server.md, decision 13, #1021),
/// from a terminal: how a headless rig's owner, over SSH, answers a laptop that asks for control, and manages the grants
/// and the other applications the rig's Sharing panel shows. Every verb goes to this computer's node over its socket,
/// which needs no grant, and to no other: a node under another account, on TCP, is managed from that account (#2981).
/// </summary>
internal class NodeSubCommand(IConsoleHost consoleHost)
{
    public Command Build()
    {
        var requests = new Command("requests", "Show the request for control waiting, and the other applications this rig refused");
        requests.SetAction((_, ct) => RequestsAsync(ct));

        var grants = new Command("grants", "Show who may command this rig: the clients granted control and the applications allowed");
        grants.SetAction((_, ct) => GrantsAsync(ct));

        var allowWho = new Argument<string[]>("code or address")
        {
            Description = "The six digit code the asking window shows, or an application's address to allow. Leave it out to see who asks.",
            Arity = ArgumentArity.ZeroOrMore,
        };
        var always = new Option<bool>("--always")
        {
            Description = "Allow the application's host name from now on, rather than its address until the node restarts",
        };
        var allow = new Command("allow", "Allow the request for control waiting by its code, or another application at an address")
        {
            Arguments = { allowWho },
            Options = { always },
        };
        allow.SetAction((parseResult, ct) => AllowAsync(parseResult.GetValue(allowWho) ?? [], parseResult.GetValue(always), ct));

        var decline = new Command("decline", "Decline the request for control waiting");
        decline.SetAction((_, ct) => DeclineAsync(ct));

        var revokeWho = new Argument<string>("who")
        {
            Description = "A grant (its id or its label), an application's address, or a host name always allowed",
        };
        var revoke = new Command("revoke", "Take away a grant, an application's address, or a host name always allowed")
        {
            Arguments = { revokeWho },
        };
        revoke.SetAction((parseResult, ct) => RevokeAsync(parseResult.GetRequiredValue(revokeWho), ct));

        var ignoreAddress = new Argument<string>("address") { Description = "The address of an application this rig refused" };
        var ignore = new Command("ignore", "Forget an application's refused command; its next refusal is recorded again")
        {
            Arguments = { ignoreAddress },
        };
        ignore.SetAction((parseResult, ct) => IgnoreAsync(parseResult.GetRequiredValue(ignoreAddress), ct));

        var shareState = new Argument<string>("state") { Description = "on or off" };
        shareState.AcceptOnlyFromAmong("on", "off");
        var share = new Command("share", "Share this rig on the LAN, or stop sharing it") { Arguments = { shareState } };
        share.SetAction((parseResult, ct) => ShareAsync(parseResult.GetRequiredValue(shareState) is "on", ct));

        return new Command("node", "Who may command this computer's rig over the LAN")
        {
            Subcommands = { requests, grants, allow, decline, revoke, ignore, share },
        };
    }

    private async Task<int> RequestsAsync(CancellationToken cancellationToken)
    {
        if (await AccessAsync(cancellationToken) is not { } access)
        {
            return 1;
        }

        consoleHost.WriteScrollable(access.Pending is { } pending
            ? $"{Describe(pending)} asks to control this rig: 'tianwen node allow <code>' with the code its screen shows, or 'tianwen node decline'"
            : "No request for control is waiting.");
        if (access.Refused.Length == 0)
        {
            consoleHost.WriteScrollable("No other application has been refused.");
            return 0;
        }
        consoleHost.WriteScrollable("Refused, until allowed ('tianwen node allow <address> [--always]', or 'ignore'):");
        foreach (var refused in access.Refused)
        {
            consoleHost.WriteScrollable($"  {Describe(refused)}");
        }
        return 0;
    }

    private async Task<int> GrantsAsync(CancellationToken cancellationToken)
    {
        if (await AccessAsync(cancellationToken) is not { } access)
        {
            return 1;
        }

        consoleHost.WriteScrollable($"{RigSharing.DescribeLan(access)}.");
        if (access.Grants.Length == 0 && access.AppsAllowed.Length == 0 && access.HostsAlwaysAllowed.Length == 0)
        {
            consoleHost.WriteScrollable("Only this computer may command the rig.");
            return 0;
        }
        foreach (var grant in access.Grants)
        {
            consoleHost.WriteScrollable($"  {GrantDto.Named(grant.Label, grant.Address)}: granted control {When(grant.GrantedAt)} (grant {grant.Id}){AllowedBy(grant.AllowedBy)}");
        }
        foreach (var app in access.AppsAllowed)
        {
            consoleHost.WriteScrollable($"  Applications at {AddressAndHost(app.Address, app.Host)}: allowed until the node restarts{AllowedBy(app.AllowedBy)}");
        }
        foreach (var host in access.HostsAlwaysAllowed)
        {
            consoleHost.WriteScrollable($"  Applications on {host.Host}: always allowed{AllowedBy(host.AllowedBy)}");
        }
        return 0;
    }

    /// <summary>
    /// <paramref name="typed"/> as a pairing code, or null when it is none: six digits, typed as one word or with blanks or
    /// hyphens between. Looked for BEFORE an address, since <see cref="IPAddress.TryParse(string?, out IPAddress?)"/> takes
    /// 123456 for 0.1.226.64.
    /// </summary>
    internal static string? CodeIn(IReadOnlyList<string> typed)
    {
        var joined = PairingCode.Bare(string.Concat(typed));
        return PairingCode.IsWhole(joined) ? joined : null;
    }

    private async Task<int> AllowAsync(string[] typed, bool always, CancellationToken cancellationToken)
    {
        var code = CodeIn(typed);
        if (always && (code is not null || typed.Length == 0))
        {
            consoleHost.WriteError("--always is for another application's address: a grant is kept until it is revoked anyway");
            return 1;
        }
        if (code is null && typed.Length > 1)
        {
            consoleHost.WriteError("A code is six digits, and an address one word");
            return 1;
        }
        if (await consoleHost.SocketNodeAsync(cancellationToken) is not { } node)
        {
            return 1;
        }

        if (code is not null)
        {
            return await AnswerAsync(node, code, cancellationToken);
        }

        if (typed is not [var address])
        {
            if (await PendingAsync(node, cancellationToken) is not { } pending)
            {
                return 1;
            }
            consoleHost.WriteScrollable($"{Describe(pending)} asks to control this rig. Type the code its screen shows: 'tianwen node allow <code>'.");
            return 0;
        }

        if (!IPAddress.TryParse(address, out _))
        {
            consoleHost.WriteError($"'{address}' is neither a six digit code nor an address; 'tianwen node requests' lists the applications refused");
            return 1;
        }
        var allowed = await node.AllowAppAsync(address, always, cancellationToken);
        if (!allowed.IsSuccess)
        {
            consoleHost.WriteError(allowed.Error ?? $"{address} was not allowed");
            return 1;
        }
        consoleHost.WriteScrollable(always
            ? $"Applications at {address} are allowed to command this rig, and so is their host name from now on."
            : $"Applications at {address} are allowed to command this rig until its node restarts.");
        return 0;
    }

    private async Task<int> DeclineAsync(CancellationToken cancellationToken) =>
        await consoleHost.SocketNodeAsync(cancellationToken) is { } node ? await AnswerAsync(node, code: null, cancellationToken) : 1;

    /// <summary>The request waiting, or null with the reason said.</summary>
    private async Task<PendingControlRequestDto?> PendingAsync(TianWenNodeClient node, CancellationToken cancellationToken)
    {
        var access = await node.GetAccessAsync(cancellationToken);
        if (access is not { IsSuccess: true, Value: { } read })
        {
            consoleHost.WriteError(access.Error ?? "The node did not say who asks to control it");
            return null;
        }
        if (read.Pending is not { } pending)
        {
            consoleHost.WriteError("No request for control is waiting.");
            return null;
        }
        return pending;
    }

    /// <summary>Answers the request waiting, which is the only one, with its code, or declines it (null).</summary>
    private async Task<int> AnswerAsync(TianWenNodeClient node, string? code, CancellationToken cancellationToken)
    {
        if (await PendingAsync(node, cancellationToken) is not { } pending)
        {
            return 1;
        }
        var answered = await node.AnswerControlRequestAsync(pending.Id, code, cancellationToken);
        if (answered is not { IsSuccess: true, Value: { } reply })
        {
            consoleHost.WriteError(answered.Error ?? "The request was not answered");
            return 1;
        }
        if (code is null)
        {
            consoleHost.WriteScrollable($"{Describe(pending)} was declined.");
            return 0;
        }
        if (reply.SecondCode is { } second)
        {
            consoleHost.WriteScrollable($"That code is right. Now type {PairingCode.Spaced(second)} on {Describe(pending)}.");
            return 0;
        }
        consoleHost.WriteError(reply.TriesLeft > 0
            ? $"That is not the code {Describe(pending)} shows: {reply.TriesLeft} {(reply.TriesLeft == 1 ? "try" : "tries")} left."
            : "That was the third wrong code, so the request is over.");
        return 1;
    }

    private async Task<int> RevokeAsync(string who, CancellationToken cancellationToken)
    {
        if (await consoleHost.SocketNodeAsync(cancellationToken) is not { } node)
        {
            return 1;
        }

        if (IPAddress.TryParse(who, out _))
        {
            return Said(await node.RevokeAppAsync(who, cancellationToken));
        }

        var access = await node.GetAccessAsync(cancellationToken);
        if (access is not { IsSuccess: true, Value: { } read })
        {
            consoleHost.WriteError(access.Error ?? "The node did not say who may command it");
            return 1;
        }

        // A grant by its id first, then by its label, which is what a person reads off 'tianwen node grants'.
        var grants = read.Grants.Where(grant => string.Equals(grant.Id, who, StringComparison.Ordinal)).ToArray();
        if (grants.Length == 0)
        {
            grants = [.. read.Grants.Where(grant => string.Equals(grant.Label, who, StringComparison.OrdinalIgnoreCase))];
        }
        if (grants.Length > 1)
        {
            consoleHost.WriteError($"{grants.Length} grants are labelled '{who}': revoke one by its id ({string.Join(", ", grants.Select(
                static grant => grant.Address is { } from ? $"{grant.Id} from {from}" : grant.Id))})");
            return 1;
        }
        if (grants is [var only])
        {
            return Said(await node.RevokeGrantAsync(only.Id, cancellationToken));
        }

        if (read.HostsAlwaysAllowed.FirstOrDefault(host => string.Equals(host.Host, who, StringComparison.OrdinalIgnoreCase)) is { } named)
        {
            return Said(await node.RevokeHostAsync(named.Host, cancellationToken));
        }

        consoleHost.WriteError($"Nothing called '{who}' may command this rig; 'tianwen node grants' lists who may");
        return 1;
    }

    private async Task<int> IgnoreAsync(string address, CancellationToken cancellationToken) =>
        await consoleHost.SocketNodeAsync(cancellationToken) is { } node
            ? Said(await node.IgnoreRefusedAppAsync(address, cancellationToken), $"The refusal of {address} is forgotten.")
            : 1;

    private async Task<int> ShareAsync(bool shared, CancellationToken cancellationToken)
    {
        if (await consoleHost.SocketNodeAsync(cancellationToken) is not { } node)
        {
            return 1;
        }
        var set = await node.SetShareAsync(shared, cancellationToken);
        if (set is not { IsSuccess: true, Value: { } share })
        {
            consoleHost.WriteError(set.Error ?? "Sharing was not changed");
            return 1;
        }
        // The node says what it did in its own words: shared now, at its next start, or restarting to apply it.
        consoleHost.WriteScrollable(share.Message);
        return 0;
    }

    private async Task<NodeAccessDto?> AccessAsync(CancellationToken cancellationToken)
    {
        if (await consoleHost.SocketNodeAsync(cancellationToken) is not { } node)
        {
            return null;
        }
        var access = await node.GetAccessAsync(cancellationToken);
        if (access is { IsSuccess: true, Value: { } read })
        {
            return read;
        }
        consoleHost.WriteError(access.Error ?? "The node did not say who may command it");
        return null;
    }

    /// <summary>What the node did, in <paramref name="done"/>'s words, or in its own where none are given.</summary>
    private int Said(NodeResult<string> result, string? done = null)
    {
        if (!result.IsSuccess)
        {
            consoleHost.WriteError(result.Error ?? "The node did not do it");
            return 1;
        }
        consoleHost.WriteScrollable(done ?? result.Value ?? "Done");
        return 0;
    }

    private static string Describe(PendingControlRequestDto pending) => ControlRequestQuestion.Who(pending);

    private static string Describe(RefusedAppDto refused)
    {
        var who = refused.UserAgent ?? (refused.Protocol is AppProtocol.Alpaca ? "An Alpaca client" : "A ninaAPI client");
        var id = refused.ClientId is { } clientId ? $", client {clientId}" : "";
        var times = refused.Attempts == 1 ? "once" : $"{refused.Attempts} times";
        return $"{who} at {AddressAndHost(refused.Address, refused.Host)}{id}: {refused.What}, {times}, last {When(refused.LastAt)}";
    }

    private static string AddressAndHost(string address, string? host) => host is { } name ? $"{address} ({name})" : address;

    private static string AllowedBy(string? by) => by is null ? "" : $", allowed by {by}";

    private static string When(DateTimeOffset at) => at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}

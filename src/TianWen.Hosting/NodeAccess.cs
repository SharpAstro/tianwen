using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using LAN.Lib;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using TianWen.Hosting.Api;
using TianWen.Hosting.Dto;
using TianWen.Hosting.WebSocket;
using TianWen.Lib.Devices;

namespace TianWen.Hosting;

/// <summary>
/// What the node keeps of a request for control while it waits: who asked, from where, the hash of the secret its asker
/// polls with, and the pairing's answering half.
/// </summary>
internal sealed class ControlAsker(string label, string? address, string secretHash, LanPairingAnswerer answerer)
{
    public string Label => label;

    public string? Address => address;

    public string SecretHash => secretHash;

    public LanPairingAnswerer Answerer => answerer;

    /// <summary>Set once the asker has shown its key, which is when the request is shown as waiting.</summary>
    public volatile ShownKey? Shown;

    // Claimed by the one answer that types the right code, so the grant is made once.
    private int _granting;

    public bool TryClaimGrant() => Interlocked.CompareExchange(ref _granting, 1, 0) == 0;

    public void ReleaseGrant() => Volatile.Write(ref _granting, 0);
}

/// <summary>
/// The asker's key and the two codes of it. ONE <see cref="LanCodeEntry"/> for as long as the request waits, with its
/// three tries. Not a record: what it holds is not to be printed by accident.
/// </summary>
internal sealed class ShownKey(LanPairingCandidate candidate)
{
    public LanPeerKey Peer => candidate.Peer;

    public string SecondCode => candidate.Reply;

    public LanCodeEntry Entry { get; } = new LanCodeEntry(candidate.Code);
}

/// <summary>
/// Who may command this node (P6b of docs/plans/hardware-in-the-server.md, decision 13, #1021). Over TCP a client sees,
/// and commands only with a grant the rig's machine gave it, to the key an encrypted connection proved (#2981); another application, which cannot ask, only from an address
/// allowed until the node restarts or a host name always allowed. A client of this machine, over the node's socket, may
/// always command it. <see cref="NodeAccessGate"/> asks this before every command.
/// </summary>
/// <remarks>
/// <para><b>A TianWen window asks and pairs</b> (#2981, LAN.Lib's pairing): one request waits at a time
/// (<see cref="LanInvites{T}"/>), it lives only while its asker polls, and for five minutes at most. The asker shows its
/// key, and both ends work out two codes of six digits. The person at the rig types the asker's first code here; only
/// when it is right is the grant made for the asker's key, and only that answer carries the second code, for the person
/// to type on the asking window. Three wrong codes end the request.</para>
/// <para><b>A grant is remembered until revoked</b> (<see cref="LanGrants"/>, <see cref="GrantsFileName"/>): it is to a
/// public key, so a copy of the file grants nothing.</para>
/// <para><b>A revoke ends what the grant made</b> (#2981). Each grant and each application allowed says which key made
/// it, or none for the rig itself (<see cref="NodeGrantOrigins"/>); a revoke ends the grant, what it allowed and what those
/// allowed, and names each. It is final for what is under way too (#2995): the open connections of every key it ended are
/// closed once their requests in progress are answered (<see cref="PeerConnections"/>), and a command is judged when it
/// takes effect (<see cref="NodeAccessGate"/>).</para>
/// <para><b>Who may command is a short list, read at once</b> (#2995): <see cref="MostAllowed"/> addresses and as many
/// host names, and nothing that reads or ends them asks a resolver; an address keeps the name it was confirmed by when it
/// was allowed.</para>
/// <para><b>Another application's refused command is its request.</b> One record per address, a retry updating it, with
/// its forward-confirmed host name (<see cref="LanHostNames"/>) looked up once, after the refusal, so the refusal itself
/// never waits on a resolver.</para>
/// </remarks>
internal sealed class NodeAccess
{
    /// <summary>What a host name allowed or an application allowed until the restart is kept with: the key that allowed
    /// it (null: the rig itself), and, for an address, the host name it was confirmed by when it was allowed.</summary>
    private sealed record AppAllowance(string? By, string? Host);

    /// <summary>The most addresses allowed until the restart, and the most host names always allowed.</summary>
    internal const int MostAllowed = 32;

    /// <summary>Where the node keeps its grants, beside its settings in the data root.</summary>
    public const string GrantsFileName = "node-grants.json";

    private readonly NodeSettingsStore _settings;
    private readonly EventHub _events;
    private readonly ITimeProvider _timeProvider;
    private readonly ILogger<NodeAccess> _logger;
    private readonly LanGrants _grants;
    private readonly LanInvites<ControlAsker> _requests;
    private readonly LanHostNames _hostNames;
    private readonly Lazy<Task> _loaded;

    // The host name each address was last let in by, while names are always allowed: what a revoke of the address takes
    // away, without asking a resolver again. At most MostLetInKept, the addresses past it being told of in the revoke's words.
    private readonly ConcurrentDictionary<IPAddress, string> _letInByName = new ConcurrentDictionary<IPAddress, string>();

    private const int MostLetInKept = 256;

    // The addresses another application may command from, until the node restarts.
    private readonly ConcurrentDictionary<IPAddress, AppAllowance> _appsAllowed = new ConcurrentDictionary<IPAddress, AppAllowance>();

    // Who allowed what, replaced whole under _changing and read without it.
    private NodeGrantOrigins _origins = NodeGrantOrigins.Empty;

    // Every change of who may command the node, one at a time: a grant, an allowance and a revoke each read who allowed
    // what and write it back, and a revoke must not miss what its grant is allowing at that moment. Never a render thread's.
    private readonly SemaphoreSlim _changing = new SemaphoreSlim(1, 1);
    private readonly IExternal _external;

    // Another application's refused commands, one record per address.
    private readonly ConcurrentDictionary<IPAddress, RefusedAppDto> _refused = new ConcurrentDictionary<IPAddress, RefusedAppDto>();

    // The secret of each request made, by its id, kept past its answer so its asker can still collect the outcome.
    private readonly ConcurrentDictionary<string, ControlAsker> _tickets = new ConcurrentDictionary<string, ControlAsker>();

    // When each grant's key first came over an encrypted connection since the node started.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _connectedAt = new ConcurrentDictionary<string, DateTimeOffset>();

    private readonly LanDeviceKeys _keys;
    private readonly PeerConnections _connections;

    // One for as long as the node runs: somebody between two machines has to be kept from trying codes until two match.
    private readonly LanPairingLimit _codesGiven;

    public NodeAccess(IExternal external, NodeSettingsStore settings, EventHub events, ITimeProvider timeProvider,
        IHostNameResolver hostNameResolver, LanDeviceKeys keys, PeerConnections connections, ILogger<NodeAccess> logger)
    {
        _keys = keys;
        _connections = connections;
        _external = external;
        _codesGiven = new LanPairingLimit(timeProvider.System);
        _settings = settings;
        _events = events;
        _timeProvider = timeProvider;
        _logger = logger;
        _grants = new LanGrants(new GrantFile(external, logger), timeProvider.System);
        _requests = new LanInvites<ControlAsker>(timeProvider.System, NodeWire.ControlRequestLapse);
        _hostNames = new LanHostNames(hostNameResolver, timeProvider.System);
        _loaded = new Lazy<Task>(ReadAsync);
    }

    private async Task ReadAsync()
    {
        await _grants.LoadAsync(CancellationToken.None).ConfigureAwait(false);
        var origins = await NodeGrantOrigins.LoadAsync(_external, CancellationToken.None).ConfigureAwait(false);
        if (origins.Prune(_grants.All.Select(KeyTextOf).ToHashSet(StringComparer.Ordinal), out var endedKeys, out var endedHosts))
        {
            // The grants and the hosts go before their origins are forgotten, so a start cut short does it again.
            foreach (var grant in _grants.All.Where(grant => endedKeys.Contains(KeyTextOf(grant))).ToArray())
            {
                await _grants.RevokeAsync(grant.Id, CancellationToken.None).ConfigureAwait(false);
                _logger.LogWarning("Ended the grant of {Label}: whoever made it holds none any more", grant.Label);
            }
            if (endedHosts.Count > 0)
            {
                await ForgetHostsAsync([.. endedHosts], CancellationToken.None).ConfigureAwait(false);
                _logger.LogWarning("Ended the always allowed {Hosts}: whoever allowed them holds no grant any more", string.Join(", ", endedHosts));
            }
            await origins.SaveAsync(_external, CancellationToken.None).ConfigureAwait(false);
        }
        Volatile.Write(ref _origins, origins);
    }

    /// <summary>A grant's key as text, what <see cref="NodeGrantOrigins"/> knows it by. Every grant kept is to a key (<see cref="GrantFile"/>).</summary>
    internal static string KeyTextOf(LanGrant grant) =>
        grant.PeerKey?.ToString() ?? throw new InvalidOperationException($"Grant {grant.Id} is to no key");

    private bool Holds(string makerKey) => _grants.All.Any(grant => KeyTextOf(grant) == makerKey);

    // A grant as the lists and the replies name it: with the address it was asked from where another has its label.
    private string NameOf(LanGrant grant, NodeGrantOrigins origins) =>
        GrantDto.Named(grant.Label, AddressToShow(grant, origins));

    private string? AddressToShow(LanGrant grant, NodeGrantOrigins origins) =>
        _grants.All.Any(other => other.Id != grant.Id && string.Equals(other.Label, grant.Label, StringComparison.OrdinalIgnoreCase))
        && origins.Grants.TryGetValue(KeyTextOf(grant), out var origin) ? origin.Address : null;

    private string? MakerName(string? makerKey, NodeGrantOrigins origins) =>
        makerKey is not null && _grants.All.FirstOrDefault(grant => KeyTextOf(grant) == makerKey) is { } maker ? NameOf(maker, origins) : null;

    /// <summary>The address a request came from, an IPv4 address seen through an IPv6 socket as the IPv4 address; null over the node's socket.</summary>
    public static IPAddress? AddressOf(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } address ? (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address) : null;

    /// <summary>Reads the grants, which ends any that is not to a key (<see cref="GrantFile"/>). Every use loads them first.</summary>
    public Task LoadAsync(CancellationToken cancellationToken) => _loaded.Value.WaitAsync(cancellationToken);

    /// <summary>The key the request's connection proved, or null for a plain one.</summary>
    private static LanPeerKey? KeyOf(HttpContext context) => context.Features.Get<EncryptedPeer>()?.Key;

    /// <summary>
    /// The grant of the key the request's encrypted connection proved, or null: a plain connection, or a key the node does
    /// not hold (never granted, or revoked), which is then as a caller over plain HTTP. Asked on every request, so a
    /// revoke counts from the next one on. The first time a key comes in since the node started is pushed, which is how
    /// the rig's screen learns that the other side has the second code.
    /// </summary>
    public async ValueTask<LanGrant?> GrantOfAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (KeyOf(context) is not { } key)
        {
            return null;
        }
        await LoadAsync(cancellationToken).ConfigureAwait(false);
        if (!_grants.TryFind(key, out var grant))
        {
            return null;
        }
        if (_connectedAt.TryAdd(grant.Id, _timeProvider.GetUtcNow()))
        {
            PushAccessChanged();
        }
        return grant;
    }

    /// <summary>
    /// Whether the request may command the node and manage who else may: it came over the node's socket, or presented a
    /// grant the node holds.
    /// </summary>
    public async ValueTask<bool> MayCommandAsync(HttpContext context, CancellationToken cancellationToken) =>
        NodeEndpoints.CameOverTheSocket(context) || await GrantOfAsync(context, cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>
    /// For an event socket being opened: whether its client may command the node, asked again at every look, so a grant
    /// revoked while the socket is open stops counting at once.
    /// </summary>
    public async ValueTask<Func<bool>> MayCommandOverTimeAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (NodeEndpoints.CameOverTheSocket(context))
        {
            return static () => true;
        }
        if (await GrantOfAsync(context, cancellationToken).ConfigureAwait(false) is null && KeyOf(context) is null)
        {
            return static () => false;
        }
        // A key is asked about at every look, never the grant's id: pairing again replaces the grant of a key.
        var key = KeyOf(context);
        return () => key is not null && _grants.TryFind(key, out _);
    }

    // -----------------------------------------------------------------------------------------------------------------
    // A TianWen window asks for control, and pairs
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>Why a step of a pairing is refused: one HTTP status for each reason, and this node's words for its own log and terminal.</summary>
    public readonly record struct Refusal(int Status, string Words);

    private static readonly Refusal NotWaiting = new Refusal(StatusCodes.Status410Gone, "That ask is not waiting any more: ask again");

    /// <summary>
    /// Offers a request for control from the computer <paramref name="label"/> at <paramref name="address"/>: its ticket
    /// with the pairing's first message, or why not. It is not shown as waiting until the asker has shown its key.
    /// </summary>
    public async Task<(ControlRequestTicketDto? Ticket, Refusal Refused)> RequestAsync(string label, int wireVersion, IPAddress? address,
        CancellationToken cancellationToken)
    {
        if (wireVersion < NodeWire.Version)
        {
            return (null, new Refusal(StatusCodes.Status426UpgradeRequired,
                "TianWen on your computer needs the update: it asks for control in a way this rig no longer takes"));
        }

        LanDeviceKey own;
        try
        {
            own = await _keys.ReadOrMakeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (LanDeviceKeyException ex)
        {
            _logger.LogWarning(ex, "A request for control was refused: this rig's key cannot be used");
            return (null, new Refusal(StatusCodes.Status500InternalServerError, $"This rig cannot be paired with now. {ex.Message}"));
        }

        EndLapsed();
        // Forget the tickets whose outcomes are no longer kept, so an asker that never came back leaves nothing behind.
        foreach (var known in _tickets.Keys)
        {
            if (_requests.OutcomeOf(known) is LanInviteOutcome.Unknown)
            {
                _tickets.TryRemove(known, out _);
            }
        }

        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var asker = new ControlAsker(MachineNames.Shown(label) ?? MachineNames.Unnamed, address?.ToString(), HashOf(secret),
            new LanPairingAnswerer(own, _codesGiven));
        if (!_requests.TryOffer(asker.Label, asker, out var invite))
        {
            return (null, new Refusal(StatusCodes.Status409Conflict, "The rig's owner is answering another request for control: ask again in a moment"));
        }
        _tickets[invite.Id] = asker;
        _logger.LogInformation("{Label} ({Address}) asks to control this node: request {Id}", asker.Label, asker.Address ?? "?", invite.Id);
        return (new ControlRequestTicketDto { Id = invite.Id, Secret = secret, Commitment = asker.Answerer.Commitment }, default);
    }

    /// <summary>The asker's key for request <paramref name="id"/>: the rig's comes back, and the request is now waiting for its code.</summary>
    public (ControlRevealDto? Reveal, Refusal Refused) ShowKey(string id, string secret, byte[] key)
    {
        EndLapsed();
        if (TicketOf(id, secret) is not { } asker || !_requests.Seen(id))
        {
            return (null, NotWaiting);
        }
        if (!asker.Answerer.TryReveal(key, out var candidate, out var reveal, out var why))
        {
            // The ask stands all the same: whoever sees it go by can send a key for it too, and must not end it by that.
            return why == LanRefusal.TooOften
                ? (null, new Refusal(StatusCodes.Status429TooManyRequests, "This rig has given out as many pairing codes as it may for now: try again in a minute"))
                : (null, new Refusal(StatusCodes.Status400BadRequest, $"That is no key this rig can pair with ({why})"));
        }
        asker.Shown = new ShownKey(candidate);
        PushAccessChanged();
        return (new ControlRevealDto { Reveal = reveal }, default);
    }

    /// <summary>Where request <paramref name="id"/> stands, for its asker, whose poll keeps it alive.</summary>
    public ControlRequestOutcomeDto Poll(string id, string secret)
    {
        EndLapsed();
        if (TicketOf(id, secret) is null)
        {
            return new ControlRequestOutcomeDto { State = ControlRequestState.Unknown };
        }

        var waiting = _requests.Seen(id);
        var state = _requests.OutcomeOf(id) switch
        {
            LanInviteOutcome.Pending when waiting => ControlRequestState.Pending,
            LanInviteOutcome.Declined => ControlRequestState.Declined,
            LanInviteOutcome.Accepted => ControlRequestState.Granted,
            LanInviteOutcome.Withdrawn => ControlRequestState.Withdrawn,
            // Forgotten (its outcome kept past its time, or it lapsed unanswered).
            _ => ControlRequestState.Unknown,
        };
        return new ControlRequestOutcomeDto { State = state };
    }

    /// <summary>
    /// The person at the rig typed <paramref name="code"/>, the asker's screen's, for request <paramref name="id"/>, or
    /// declined it (null). Null when no request waits under that id. With the right code the grant is made then and there for
    /// the asker's key, and only this answer carries the second code.
    /// </summary>
    /// <param name="by">The key of the client that answers (<see cref="KeyTextOf"/>), or null for the rig itself (the node's
    /// socket): the grant made is kept as made by it (#2981).</param>
    public async Task<ControlAnswerReplyDto?> AnswerAsync(string id, string? code, string? by, CancellationToken cancellationToken)
    {
        EndLapsed();
        if (_requests.Pending is not { } pending || pending.Id != id)
        {
            return null;
        }
        var asker = pending.Payload;

        if (code is null)
        {
            if (_requests.Answer(id, false) is null)
            {
                return null;
            }
            _logger.LogInformation("The request {Id} from {Label} to control this node was declined", id, asker.Label);
            PushAccessChanged();
            return new ControlAnswerReplyDto();
        }

        if (asker.Shown is not { } shown)
        {
            return null;
        }
        if (!shown.Entry.TryEnter(code, out var left))
        {
            if (left == 0 && _requests.Answer(id, false) is not null)
            {
                _logger.LogWarning("The request {Id} from {Label} to control this node ended: the code was typed wrong three times", id, asker.Label);
                PushAccessChanged();
            }
            return new ControlAnswerReplyDto { TriesLeft = left };
        }

        if (!asker.TryClaimGrant())
        {
            return null;
        }
        LanGrant? grant;
        try
        {
            grant = await MakeGrantAsync(asker.Label, shown.Peer, by, asker.Address, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Not granted after all: the code can be typed again.
            asker.ReleaseGrant();
            throw;
        }
        if (grant is null)
        {
            // The client that answered lost its own grant while it did: it makes none.
            asker.ReleaseGrant();
            return null;
        }
        if (_requests.Answer(id, true) is null)
        {
            // It lapsed while the grant was written: nothing is left behind.
            await RevokeAsync(grant.Id, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        _logger.LogInformation("{Label} ({Address}) was granted control of this node (grant {Grant})", asker.Label, asker.Address ?? "?", grant.Id);
        PushAccessChanged();
        return new ControlAnswerReplyDto { SecondCode = shown.SecondCode, GrantId = grant.Id };
    }

    /// <summary>A request that has waited as long as a pairing may is over, whoever is still polling it.</summary>
    private void EndLapsed()
    {
        // An ask whose key has not come is one nobody at the rig can see, so it does not keep the one place.
        if (_requests.Pending is { Payload.Shown: null } silent && _timeProvider.GetUtcNow() - silent.OfferedAt >= NodeWire.ControlKeyWait
            && _requests.Withdraw(silent.Id))
        {
            _logger.LogInformation("The request {Id} from {Label} to control this node ended: its key never came", silent.Id, silent.Label);
        }

        if (_requests.Pending is { } pending && _timeProvider.GetUtcNow() - pending.OfferedAt >= NodeWire.PairingLifetime && _requests.Withdraw(pending.Id))
        {
            _logger.LogInformation("The request {Id} from {Label} to control this node ended: nobody typed its code in time", pending.Id, pending.Label);
            PushAccessChanged();
        }
    }

    private ControlAsker? TicketOf(string id, string secret) =>
        _tickets.TryGetValue(id, out var asker)
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(asker.SecretHash), Encoding.ASCII.GetBytes(HashOf(secret)))
            ? asker
            : null;

    /// <summary>
    /// Gives <paramref name="peer"/> a grant made by the key <paramref name="by"/> (null: the rig), or null when
    /// <paramref name="by"/> holds none any more. A grant the key had is replaced, and what the key made stays with it. A key
    /// paired again by itself, or by one it made, stays as made by whoever made it first.
    /// </summary>
    /// <remarks>
    /// The origin is written first and the grant after it (#2995), so a grant is never there without its maker: an origin
    /// whose grant never came goes at the next start. Neither write is on the asking request's token, which may go while
    /// they run.
    /// </remarks>
    private async Task<LanGrant?> MakeGrantAsync(string label, LanPeerKey peer, string? by, string? address, CancellationToken cancellationToken)
    {
        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await _changing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (by is not null && !Holds(by))
            {
                return null;
            }
            var key = peer.ToString();
            var origins = _origins.Copy();
            var replaced = _grants.TryFind(peer, out var old) ? old : null;
            var maker = by;
            if (replaced is not null && by is not null && origins.MadeBy(key).Contains(by))
            {
                maker = origins.MakerOf(key);
            }
            origins.Grants[key] = new GrantOrigin(maker, address);
            await origins.SaveAsync(_external, CancellationToken.None).ConfigureAwait(false);
            LanGrant grant;
            try
            {
                grant = await _grants.GrantAsync(label, peer, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // The file says of the grant that is still there what it said before, as near as it can be.
                try
                {
                    await _origins.SaveAsync(_external, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Could not put who allowed what back as it was after a grant that was not kept");
                }
                throw;
            }
            if (replaced is not null)
            {
                _connectedAt.TryRemove(replaced.Id, out _);
            }
            Volatile.Write(ref _origins, origins);
            return grant;
        }
        finally
        {
            _changing.Release();
        }
    }

    /// <summary>
    /// Revokes grant <paramref name="id"/> and all it made, and what those made: what was ended, in words that name each,
    /// or null when there was no such grant. A revoked key is refused from the next request on, and its open connections
    /// close once their requests in progress are answered.
    /// </summary>
    public async Task<string?> RevokeAsync(string id, CancellationToken cancellationToken)
    {
        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await _changing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_grants.All.FirstOrDefault(grant => grant.Id == id) is not { } root)
            {
                return null;
            }
            var rootKey = KeyTextOf(root);
            var origins = _origins.Copy();
            var ended = origins.MadeBy(rootKey);
            var rootName = NameOf(root, origins);
            var theirs = _grants.All.Where(grant => ended.Contains(KeyTextOf(grant))).ToArray();
            var named = new List<string>(theirs.Where(grant => grant.Id != id).Select(grant => NameOf(grant, origins)));

            foreach (var (app, allowance) in _appsAllowed)
            {
                if (allowance.By is { } appBy && ended.Contains(appBy) && _appsAllowed.TryRemove(app, out _))
                {
                    named.Add($"applications at {app}");
                }
            }
            var hosts = origins.Hosts.Where(host => ended.Contains(host.Value)).Select(static host => host.Key).ToArray();
            if (hosts.Length > 0)
            {
                await ForgetHostsAsync(hosts, CancellationToken.None).ConfigureAwait(false);
                foreach (var host in hosts)
                {
                    origins.Hosts.Remove(host);
                    named.Add($"applications on {host}");
                }
            }

            // What it made goes first and it goes last: a revoke cut short leaves the grant a person can revoke again.
            foreach (var grant in theirs.OrderBy(grant => grant.Id == id))
            {
                await _grants.RevokeAsync(grant.Id, CancellationToken.None).ConfigureAwait(false);
                _connectedAt.TryRemove(grant.Id, out _);
                origins.Grants.Remove(KeyTextOf(grant));
            }
            await origins.SaveAsync(_external, CancellationToken.None).ConfigureAwait(false);
            Volatile.Write(ref _origins, origins);
            var words = named.Count == 0
                ? $"{rootName} may no longer command this rig."
                : $"{rootName} may no longer command this rig. With it went: {string.Join(", ", named)}.";
            _logger.LogInformation("Grant {Id} was revoked: {Words}", id, words);
            PushAccessChanged();
            // A window of a revoked key learns of it when it connects again: its connection is cut here, the push with it.
            _connections.End(ended);
            return words;
        }
        finally
        {
            _changing.Release();
        }
    }

    /// <summary>A grant to a key made without pairing, for a host that composes its own client (a test's), made by the rig.</summary>
    internal async Task<LanGrant> GrantAsync(string label, LanPeerKey peer, CancellationToken cancellationToken) =>
        await MakeGrantAsync(label, peer, by: null, address: null, cancellationToken).ConfigureAwait(false)
        ?? throw new InvalidOperationException("The rig itself can always grant");

    // -----------------------------------------------------------------------------------------------------------------
    // Another application
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether another application at <paramref name="address"/> may command: its address is allowed until the node
    /// restarts, or its forward-confirmed host name is always allowed.
    /// </summary>
    public async ValueTask<bool> AppMayCommandAsync(IPAddress address, CancellationToken cancellationToken)
    {
        if (_appsAllowed.ContainsKey(address))
        {
            return true;
        }
        var hosts = _settings.Current.AlwaysAllowedHosts;
        if (hosts is not { Count: > 0 })
        {
            return false;
        }
        if (await _hostNames.ConfirmedNameOfAsync(address, cancellationToken).ConfigureAwait(false) is not { } name
            || !hosts.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }
        if (_letInByName.Count < MostLetInKept || _letInByName.ContainsKey(address))
        {
            _letInByName[address] = name;
        }
        return true;
    }

    /// <summary>
    /// Records another application's refused command: its request. The first refusal from an address pushes
    /// <see cref="NodeWire.AccessChangedEvent"/> and looks its host name up, and pushes again once it has.
    /// </summary>
    public void RecordRefusal(IPAddress address, AppProtocol protocol, string? userAgent, string? clientId, string what)
    {
        // What another application calls itself and asks is its own to choose: kept short and in one line.
        userAgent = Kept(userAgent);
        clientId = Kept(clientId);
        what = what.IndexOf(' ') is var space and >= 0 ? $"{what[..space]} {Kept(what[(space + 1)..])}" : Kept(what) ?? "";
        var now = _timeProvider.GetUtcNow();
        var first = false;
        _refused.AddOrUpdate(address,
            _ =>
            {
                first = true;
                return new RefusedAppDto
                {
                    Address = address.ToString(), UserAgent = userAgent, ClientId = clientId, Protocol = protocol, What = what,
                    FirstAt = now, LastAt = now, Attempts = 1,
                };
            },
            (_, known) => new RefusedAppDto
            {
                Address = known.Address, Host = known.Host, UserAgent = userAgent ?? known.UserAgent, ClientId = clientId ?? known.ClientId,
                Protocol = protocol, What = what, FirstAt = known.FirstAt, LastAt = now, Attempts = known.Attempts + 1,
            });
        if (!first)
        {
            return;
        }
        // An address costs a sender nothing, so only the newest are kept.
        while (_refused.Count > RefusedKept && _refused.MinBy(static entry => entry.Value.LastAt) is var (oldest, _))
        {
            _refused.TryRemove(oldest, out _);
        }
        _logger.LogInformation("{Protocol} client at {Address} ({UserAgent}) was refused {What}: this rig has not allowed it", protocol, address, userAgent ?? "?", what);
        PushAccessChanged();
        _ = NameRefusedAsync(address);
    }

    /// <summary>The refused applications kept, one per address, and the longest of each thing one says of itself.</summary>
    private const int RefusedKept = 256;
    private const int RefusedTextKept = 64;

    private static string? Kept(string? said)
    {
        if (said is null)
        {
            return null;
        }
        var kept = string.Concat(said.Where(static c => !char.IsControl(c)).Take(RefusedTextKept));
        return kept.Length > 0 ? kept : null;
    }

    private async Task NameRefusedAsync(IPAddress address)
    {
        // Bounded by the lookup's own budget; never the refusal's, which has been answered already.
        if (await _hostNames.ConfirmedNameOfAsync(address, CancellationToken.None).ConfigureAwait(false) is not { } host)
        {
            return;
        }
        while (_refused.TryGetValue(address, out var known) && known.Host is null)
        {
            var named = new RefusedAppDto
            {
                Address = known.Address, Host = host, UserAgent = known.UserAgent, ClientId = known.ClientId, Protocol = known.Protocol,
                What = known.What, FirstAt = known.FirstAt, LastAt = known.LastAt, Attempts = known.Attempts,
            };
            if (_refused.TryUpdate(address, named, known))
            {
                PushAccessChanged();
                return;
            }
        }
    }

    /// <summary>What <see cref="AllowAppAsync"/> did.</summary>
    public enum AppAllowOutcome
    {
        Allowed,

        /// <summary>Always allow was asked for an address with no forward-confirmed host name to remember.</summary>
        NoConfirmedName,

        /// <summary>The client that asked lost its own grant while it did.</summary>
        NotGranted,

        /// <summary><see cref="MostAllowed"/> addresses are allowed already.</summary>
        TooManyAddresses,

        /// <summary><see cref="MostAllowed"/> host names are always allowed already.</summary>
        TooManyHosts,
    }

    /// <summary>What a refused allowance says, to whoever asked for it.</summary>
    internal static string WhyNotAllowed(AppAllowOutcome outcome, IPAddress address) => outcome switch
    {
        AppAllowOutcome.NoConfirmedName => $"{address} has no host name that resolves back to it, so it can be allowed only until the node restarts",
        AppAllowOutcome.TooManyAddresses => $"This rig allows {MostAllowed} applications' addresses at most: revoke one first",
        AppAllowOutcome.TooManyHosts => $"This rig always allows {MostAllowed} host names at most: revoke one first",
        _ => $"{address} was not allowed",
    };

    /// <summary>
    /// Lets another application at <paramref name="address"/> command: until the node restarts, and with
    /// <paramref name="always"/> by its forward-confirmed host name from then on too. Kept as allowed by the key
    /// <paramref name="by"/>, or by the rig (null); what the rig allowed stays the rig's, and what one key allowed stays
    /// that key's when another allows it again (#2981). The address's name is looked up here, before anything is changed,
    /// and kept with it (#2995).
    /// </summary>
    public async Task<AppAllowOutcome> AllowAppAsync(IPAddress address, bool always, string? by, CancellationToken cancellationToken)
    {
        var host = await _hostNames.ConfirmedNameOfAsync(address, cancellationToken).ConfigureAwait(false);
        if (always && host is null)
        {
            return AppAllowOutcome.NoConfirmedName;
        }
        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await _changing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (by is not null && !Holds(by))
            {
                return AppAllowOutcome.NotGranted;
            }
            var names = _settings.Current.AlwaysAllowedHosts ?? [];
            var held = host is not null && names.Contains(host, StringComparer.OrdinalIgnoreCase);
            if (always && !held && names.Count >= MostAllowed)
            {
                return AppAllowOutcome.TooManyHosts;
            }
            if (!_appsAllowed.ContainsKey(address) && _appsAllowed.Count >= MostAllowed)
            {
                return AppAllowOutcome.TooManyAddresses;
            }
            if (always && host is not null)
            {
                var origins = _origins.Copy();
                if (by is null)
                {
                    origins.Hosts.Remove(host);
                }
                else if (!held)
                {
                    origins.Hosts[host] = by;
                }
                await origins.SaveAsync(_external, CancellationToken.None).ConfigureAwait(false);
                Volatile.Write(ref _origins, origins);
                await _settings.UpdateAsync(settings => settings with
                {
                    AlwaysAllowedHosts = [.. (settings.AlwaysAllowedHosts ?? []).Where(known => !string.Equals(known, host, StringComparison.OrdinalIgnoreCase)), host],
                }, CancellationToken.None).ConfigureAwait(false);
                _logger.LogInformation("Other applications on {Host} are always allowed to command this node", host);
            }
            _appsAllowed.AddOrUpdate(address, new AppAllowance(by, host),
                (_, known) => new AppAllowance(by is null || known.By is null ? null : known.By, host ?? known.Host));
        }
        finally
        {
            _changing.Release();
        }
        _refused.TryRemove(address, out _);
        _logger.LogInformation("Other applications at {Address} may command this node until it restarts", address);
        PushAccessChanged();
        return AppAllowOutcome.Allowed;
    }

    /// <summary>
    /// Takes <paramref name="address"/>'s allowance away, and the host names it is or was let in by with it, since those
    /// would let it in again (#2981): what was ended, in words. Where no name is kept for it and host names are always
    /// allowed, the words say that one of them may still let it in; null only when nothing could.
    /// </summary>
    public async Task<string?> RevokeAppAsync(IPAddress address, CancellationToken cancellationToken)
    {
        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await _changing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var allowed = _appsAllowed.TryGetValue(address, out var allowance);
            var always = _settings.Current.AlwaysAllowedHosts ?? [];
            _letInByName.TryRemove(address, out var letInBy);
            string[] hosts = [.. new[] { allowance?.Host, letInBy }.OfType<string>()
                .Where(name => always.Contains(name, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase)];
            var mayStill = allowance?.Host is null && letInBy is null && always.Count > 0
                ? $" No host name is kept for {address}, so it may still be let in by one of those always allowed ({string.Join(", ", always)}): revoke that host name to keep it out."
                : "";
            if (!allowed && hosts.Length == 0 && mayStill.Length == 0)
            {
                return null;
            }
            _appsAllowed.TryRemove(address, out _);
            var words = mayStill.Length == 0 ? $"Applications at {address} may no longer command this rig."
                : allowed ? $"Applications at {address} are no longer allowed by their address.{mayStill}"
                : mayStill.TrimStart();
            if (hosts.Length > 0)
            {
                var others = await ForgetHostsAndAddressesAsync(hosts).ConfigureAwait(false);
                words += $" Nor are those on {string.Join(", ", hosts)} always allowed any more.";
                if (others.Count > 0)
                {
                    words += $" Nor may those at {string.Join(", ", others)}.";
                }
            }
            PushAccessChanged();
            return words;
        }
        finally
        {
            _changing.Release();
        }
    }

    /// <summary>
    /// Forgets <paramref name="host"/> as always allowed, and the addresses it keeps until the restart (#2981): what was
    /// ended, in words, or null when it was not allowed.
    /// </summary>
    public async Task<string?> RevokeHostAsync(string host, CancellationToken cancellationToken)
    {
        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await _changing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if ((_settings.Current.AlwaysAllowedHosts ?? []).FirstOrDefault(known => string.Equals(known, host, StringComparison.OrdinalIgnoreCase)) is not { } held)
            {
                return null;
            }
            var addresses = await ForgetHostsAndAddressesAsync([held]).ConfigureAwait(false);
            PushAccessChanged();
            return addresses.Count == 0
                ? $"Applications on {held} are no longer always allowed."
                : $"Applications on {held} are no longer always allowed. Nor may those at {string.Join(", ", addresses)}.";
        }
        finally
        {
            _changing.Release();
        }
    }

    // Under _changing. Forgets the host names and every address kept as confirmed by one of them.
    private async Task<List<IPAddress>> ForgetHostsAndAddressesAsync(string[] hosts)
    {
        await ForgetHostsAsync(hosts, CancellationToken.None).ConfigureAwait(false);
        var origins = _origins.Copy();
        foreach (var host in hosts)
        {
            origins.Hosts.Remove(host);
        }
        await origins.SaveAsync(_external, CancellationToken.None).ConfigureAwait(false);
        Volatile.Write(ref _origins, origins);

        var gone = new List<IPAddress>();
        foreach (var (address, allowance) in _appsAllowed)
        {
            if (allowance.Host is { } name && hosts.Contains(name, StringComparer.OrdinalIgnoreCase) && _appsAllowed.TryRemove(address, out _))
            {
                gone.Add(address);
            }
        }
        return gone;
    }

    private Task ForgetHostsAsync(string[] hosts, CancellationToken cancellationToken) =>
        _settings.UpdateAsync(settings => settings with
        {
            AlwaysAllowedHosts = [.. (settings.AlwaysAllowedHosts ?? []).Where(known => !hosts.Contains(known, StringComparer.OrdinalIgnoreCase))],
        }, cancellationToken);

    /// <summary>Drops the refusal record of <paramref name="address"/> (Ignore): true when there was one. Its next refusal records it again.</summary>
    public bool IgnoreRefusal(IPAddress address)
    {
        if (!_refused.TryRemove(address, out _))
        {
            return false;
        }
        PushAccessChanged();
        return true;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // The Sharing panel's read
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>Everything about who may command the node, for the Sharing panel.</summary>
    public async Task<NodeAccessDto> DescribeAsync(NodeListening listening, CancellationToken cancellationToken)
    {
        await LoadAsync(cancellationToken).ConfigureAwait(false);
        EndLapsed();
        var pending = _requests.Pending is { Payload.Shown: not null } waiting ? waiting : null;
        var origins = Volatile.Read(ref _origins);
        var allowed = _appsAllowed.Select(app => new AllowedAppDto
        {
            Address = app.Key.ToString(), Host = app.Value.Host, AllowedBy = MakerName(app.Value.By, origins),
        }).ToList();
        return new NodeAccessDto
        {
            Shared = _settings.Current.ShareOnLan,
            Listening = listening.LanPort is not null,
            Pending = pending is null ? null : new PendingControlRequestDto
            {
                Id = pending.Id, Label = pending.Label, Address = pending.Payload.Address, At = pending.OfferedAt,
            },
            Grants = [.. _grants.All.Select(grant => new GrantDto
            {
                Id = grant.Id, Label = grant.Label, GrantedAt = grant.GrantedAt,
                ConnectedAt = _connectedAt.TryGetValue(grant.Id, out var connected) ? connected : null,
                Address = AddressToShow(grant, origins), AllowedBy = MakerName(origins.MakerOf(KeyTextOf(grant)), origins),
            })],
            AppsAllowed = [.. allowed.OrderBy(app => app.Address, StringComparer.Ordinal)],
            HostsAlwaysAllowed = [.. (_settings.Current.AlwaysAllowedHosts ?? []).Select(host => new AllowedHostDto
            {
                Host = host, AllowedBy = MakerName(origins.Hosts.GetValueOrDefault(host), origins),
            })],
            Refused = [.. _refused.Values.OrderByDescending(refused => refused.LastAt)],
        };
    }

    private void PushAccessChanged() => _events.Broadcast(BroadcastEvents.AccessChanged());

    private static string HashOf(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <summary>The grants, kept in the data root through the atomic writer, since every file there has more than one process on it.</summary>
    private sealed class GrantFile(IExternal external, ILogger logger) : ILanGrantStore
    {
        private string PathOf => Path.Combine(external.AppDataFolder.FullName, GrantsFileName);

        /// <summary>
        /// The grants, without those that are not to a key: a grant to a bearer token, from before pairing (#2981), ends at
        /// the first start with this, said once in the log, and the file is written without it.
        /// </summary>
        public async ValueTask<IReadOnlyList<LanGrant>> LoadAsync(CancellationToken cancellationToken)
        {
            var grants = await external.TryReadJsonAsync(PathOf, NodeAccessJsonContext.Default.LanGrantArray, ct: cancellationToken).ConfigureAwait(false) ?? [];
            LanGrant[] keyed = [.. grants.Where(static grant => grant.PeerKey is not null)];
            if (keyed.Length != grants.Length)
            {
                logger.LogWarning("Ended {Count} grant(s) to a token from before pairing: each window pairs with this rig once again", grants.Length - keyed.Length);
                await SaveAsync(keyed, cancellationToken).ConfigureAwait(false);
            }
            return keyed;
        }

        public async ValueTask SaveAsync(IReadOnlyList<LanGrant> grants, CancellationToken cancellationToken) =>
            await external.AtomicWriteJsonAsync(PathOf, grants.ToArray(), NodeAccessJsonContext.Default.LanGrantArray, cancellationToken).ConfigureAwait(false);
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(LanGrant[]))]
internal partial class NodeAccessJsonContext : JsonSerializerContext;

using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using LAN.Lib;
using Shouldly;
using TianWen.Hosting;
using TianWen.Hosting.Api;
using TianWen.Hosting.Dto;
using TianWen.Lib.Devices;
using TianWen.RemoteClient;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// The window's half of a pairing (#2981) as a test drives it step by step, with a key and a limit of its own: it asks,
/// shows its key and works out the two codes, so a test can type them, or wrong ones, wherever and whenever it likes. It
/// asks a node over TCP as a window does, or its <see cref="NodeAccess"/> directly, from an address the test chooses.
/// </summary>
internal sealed class AskingWindow : IDisposable
{
    private readonly PairingClient? _client;

    private AskingWindow(PairingClient? client) => _client = client;

    public LanDeviceKey Key { get; } = LanDeviceKey.Create();

    public ControlRequestTicketDto Ticket { get; private set; } = new ControlRequestTicketDto { Id = "", Secret = "" };

    /// <summary>The first code, which the asking window shows and the rig takes.</summary>
    public string Code { get; private set; } = "";

    /// <summary>The second code, which the rig shows once the first was right and the asking window takes.</summary>
    public string SecondCode { get; private set; } = "";

    /// <summary>The key the rig showed.</summary>
    public LanPeerKey? Rig { get; private set; }

    /// <summary>A code that is not the first one.</summary>
    public string WrongCode => Code == "000000" ? "000001" : "000000";

    /// <summary>Asks the node at <paramref name="address"/> and shows it the key, as a window does.</summary>
    public static async Task<AskingWindow> AskAsync(Uri address, string label, CancellationToken cancellationToken)
    {
        var window = new AskingWindow(NodeTransport.OverTcp(address).CreatePairingClient(SystemTimeProvider.Instance));
        var requested = await window._client!.RequestControlAsync(label, cancellationToken);
        window.Ticket = requested.Value.ShouldNotBeNull($"refused: {requested.Status} {requested.Failure}");
        var asker = window.Asker();
        asker.TryShowKey(window.Ticket.Commitment, out var key, out var why).ShouldBeTrue(why.ToString());
        var shown = await window._client.ShowKeyAsync(window.Ticket, key, cancellationToken);
        window.Finish(asker, shown.Value.ShouldNotBeNull($"refused: {shown.Status} {shown.Failure}").Reveal);
        return window;
    }

    /// <summary>Asks <paramref name="access"/> directly, as a window at <paramref name="address"/> would.</summary>
    public static async Task<AskingWindow> AskAsync(NodeAccess access, string label, IPAddress address, CancellationToken cancellationToken)
    {
        var window = new AskingWindow(client: null);
        var (ticket, refused) = await access.RequestAsync(label, NodeWire.Version, address, cancellationToken);
        window.Ticket = ticket.ShouldNotBeNull(refused.Words);
        var asker = window.Asker();
        asker.TryShowKey(window.Ticket.Commitment, out var key, out var why).ShouldBeTrue(why.ToString());
        var (reveal, notShown) = access.ShowKey(window.Ticket.Id, window.Ticket.Secret, key);
        window.Finish(asker, reveal.ShouldNotBeNull(notShown.Words).Reveal);
        return window;
    }

    /// <summary>Where the request stands, over TCP.</summary>
    public async Task<ControlRequestState> PollAsync(CancellationToken cancellationToken)
    {
        var polled = await _client.ShouldNotBeNull("asked directly, so poll the node's access").PollAsync(Ticket, cancellationToken);
        return polled.Value.ShouldNotBeNull($"refused: {polled.Status} {polled.Failure}").State;
    }

    private LanPairingAsker Asker() => new LanPairingAsker(Key, new LanPairingLimit(TimeProvider.System));

    private void Finish(LanPairingAsker asker, byte[] reveal)
    {
        asker.TryFinish(reveal, out var candidate, out var why).ShouldBeTrue(why.ToString());
        Rig = candidate.Peer;
        Code = candidate.Code;
        SecondCode = candidate.Reply;
    }

    public void Dispose()
    {
        _client?.Dispose();
        Key.Dispose();
    }
}

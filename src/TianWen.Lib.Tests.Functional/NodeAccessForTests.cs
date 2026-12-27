using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using LAN.Lib;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using TianWen.Hosting;
using TianWen.RemoteClient;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// A test host's own client over loopback TCP, which a node treats as the LAN (P6b of docs/plans/hardware-in-the-server.md,
/// #1021): it holds a real grant to a key of its own, as a window that paired would, and talks encrypted (#2981), and another application on loopback (an Alpaca
/// or ninaAPI test's client) is allowed until the node restarts. The rule under test is the node's own, never a bypass; a
/// test of the gate itself uses a client without these.
/// </summary>
internal static class NodeAccessForTests
{
    /// <summary>
    /// A resolver that names nothing, registered by every test's node in place of DNS: a refusal from a LAN address looks its
    /// host name up, and a test sends nothing onto the LAN. A test that needs a name registers a resolver of its own.
    /// </summary>
    public sealed class NoHostNames : IHostNameResolver
    {
        public static readonly NoHostNames Instance = new NoHostNames();

        public Task<string?> ReverseAsync(IPAddress address, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<IReadOnlyList<IPAddress>> ForwardAsync(string hostName, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IPAddress>>([]);
    }

    /// <summary>
    /// Listens on a free loopback port as the node's TCP port does: encrypted connections beside plain ones. What a test's
    /// host takes in place of <c>UseUrls</c>.
    /// </summary>
    public static IWebHostBuilder ListenOnLoopbackAsANode(this IWebHostBuilder host) =>
        host.ConfigureKestrel(static kestrel => kestrel.Listen(IPAddress.Loopback, 0, static listen => listen.UseNodeEncryption()));

    /// <summary>
    /// The transport of the test's client to a started host: it holds a key the node granted control to, and talks to the
    /// node's key only. Loopback is also allowed for other applications, which talk plain HTTP.
    /// </summary>
    public static async Task<NodeTransport> TrustTheTestAsync(WebApplication app, CancellationToken cancellationToken)
    {
        var access = app.Services.GetRequiredService<NodeAccess>();
        await access.AllowAppAsync(IPAddress.Loopback, always: false, by: null, cancellationToken);
        await access.AllowAppAsync(IPAddress.IPv6Loopback, always: false, by: null, cancellationToken);
        // What a pairing hands each end: the node's own key, made now, and a grant to the client's.
        var rig = await app.Services.GetRequiredService<LanDeviceKeys>().ReadOrMakeAsync(cancellationToken);
        var own = LanDeviceKey.Create();
        await access.GrantAsync("The test's client", own.Public, cancellationToken);
        return NodeTransport.OverTcp(new Uri(app.Urls.First()), own, rig.Public);
    }
}

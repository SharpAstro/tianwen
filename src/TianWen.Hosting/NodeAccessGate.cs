using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using TianWen.Hosting.Api;
using TianWen.Hosting.Api.Alpaca;
using TianWen.Hosting.Api.NinaV2;
using TianWen.Hosting.Dto;
using TianWen.Lib.Devices;

namespace TianWen.Hosting;

/// <summary>Which of the node's three surfaces a route belongs to, which decides what counts as a command on it.</summary>
internal enum NodeProtocol
{
    /// <summary>The native API (<c>/api/v1</c>): anything but a read (GET, HEAD, OPTIONS) is a command.</summary>
    Native,

    /// <summary>The Alpaca device plane: a PUT is a command, <c>Connected = true</c> included, since it connects the hardware.</summary>
    Alpaca,

    /// <summary>The ninaAPI shim, whose commands are GETs: every route is a command unless it says it only reads.</summary>
    NinaV2,
}

/// <summary>The surface a route belongs to, put on each protocol's routes where they are mapped (<c>MapHostingApi</c>).</summary>
internal sealed record NodeProtocolMetadata(NodeProtocol Protocol);

/// <summary>A ninaAPI route that only reads, and so needs no control. A route without it is a command: deny by default.</summary>
internal sealed class ReadsOnlyMetadata
{
    public static readonly ReadsOnlyMetadata Instance = new ReadsOnlyMetadata();
}

/// <summary>A native route a client without control may use, because it is how control is asked for.</summary>
internal sealed class OpenToAskMetadata
{
    public static readonly OpenToAskMetadata Instance = new OpenToAskMetadata();
}

internal static class NodeAccessConventions
{
    /// <summary>A ninaAPI route that only reads, and needs no control.</summary>
    public static TBuilder ReadsOnly<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(ReadsOnlyMetadata.Instance);

    /// <summary>A native route by which control is asked for, which a client without it may use.</summary>
    public static TBuilder OpenToAsk<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(OpenToAskMetadata.Instance);
}

/// <summary>
/// The one place a command over TCP is let through or refused (P6b of docs/plans/hardware-in-the-server.md, decision
/// 13, #1021). Seeing is free; a command needs a client of this machine (the node's socket), a grant the node holds to
/// the key of the request's encrypted connection (#2981), or,
/// for another application, an address or a host name the rig's owner allowed. A middleware, not a check in each route,
/// so a route added later is gated without remembering to be: a native route that is not a read, an Alpaca PUT and a
/// ninaAPI route that does not say it reads are commands by what they are.
/// </summary>
/// <remarks>
/// The gate itself (the socket passes; open, command or refused) is Node.Lib's, shared with pilot's node; this is
/// tianwen's <see cref="Node.Lib.Hosting.NodeAccessPolicy"/> for it: which route is a command, who may command (a grant,
/// or an application the owner allowed), and the refusal in each protocol's own shape.
/// </remarks>
internal static class NodeAccessGate
{
    private static readonly Node.Lib.Hosting.NodeAccessPolicy Policy = new Node.Lib.Hosting.NodeAccessPolicy
    {
        Classify = context => ProtocolOf(context) is { } protocol && IsCommand(context.Request.Method, context.GetEndpoint()!.Metadata, protocol)
            ? Node.Lib.Hosting.NodeRouteAccess.Command
            : Node.Lib.Hosting.NodeRouteAccess.Open,
        MayCommand = MayCommandAsync,
        RefuseAsync = (context, _) => RefuseAsync(context),
    };

    public static Task GateAsync(HttpContext context, RequestDelegate next) =>
        Node.Lib.Hosting.NodeAccessGate.GateAsync(context, passed => JudgedAsync(passed, next), Policy);

    /// <summary>
    /// A command is judged when it takes effect (#2995): its body is read whole, and only then is it asked once more
    /// whether its sender may command, so a grant revoked or an application's address taken away while the body came has
    /// its say. One place for the three surfaces, so a route added later has it too. A command that has begun goes on.
    /// </summary>
    private static async Task JudgedAsync(HttpContext context, RequestDelegate next)
    {
        if (NodeEndpoints.CameOverTheSocket(context) || Policy.Classify(context) is not Node.Lib.Hosting.NodeRouteAccess.Command)
        {
            await next(context).ConfigureAwait(false);
            return;
        }
        if (!await ReadBodyWholeAsync(context).ConfigureAwait(false))
        {
            return;
        }
        if (!await MayCommandAsync(context).ConfigureAwait(false))
        {
            await RefuseAsync(context).ConfigureAwait(false);
            return;
        }
        await next(context).ConfigureAwait(false);
    }

    // The limits of a connection run on the machine's clock, as Kestrel's own do, never the host's injected one.
    private static readonly TimeProvider WallClock = TimeProvider.System;

    /// <summary>
    /// Reads the request's body whole, within the size limit its route has (Kestrel refuses a longer one with a 413) and
    /// <see cref="NodeWire.CommandBodyTime"/>, and hands the route the copy. False when it did not come in time, which is
    /// answered with a 408.
    /// </summary>
    private static async Task<bool> ReadBodyWholeAsync(HttpContext context)
    {
        if (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody is false)
        {
            return true;
        }
        var whole = new MemoryStream();
        context.Response.RegisterForDispose(whole);
        using var late = WallClock.CancelAfter(NodeWire.CommandBodyTime);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, late.Token);
        try
        {
            await context.Request.Body.CopyToAsync(whole, waiting.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (late.IsCancellationRequested && !context.RequestAborted.IsCancellationRequested)
        {
            context.Response.StatusCode = StatusCodes.Status408RequestTimeout;
            return false;
        }
        whole.Position = 0;
        context.Request.Body = whole;
        return true;
    }

    /// <summary>The surface a request's route belongs to, or null for a route on none (which is not gated).</summary>
    private static NodeProtocol? ProtocolOf(HttpContext context) =>
        context.GetEndpoint()?.Metadata.GetMetadata<NodeProtocolMetadata>()?.Protocol;

    /// <summary>A grant the node holds; or, for another application's protocol, an address or host its owner allowed.</summary>
    private static async ValueTask<bool> MayCommandAsync(HttpContext context)
    {
        var access = context.RequestServices.GetRequiredService<NodeAccess>();
        var cancellationToken = context.RequestAborted;
        if (await access.GrantOfAsync(context, cancellationToken).ConfigureAwait(false) is not null)
        {
            return true;
        }
        return ProtocolOf(context) is not NodeProtocol.Native
            && !NodeHostRule.ComesFromAPageOutside(context)
            && NodeAccess.AddressOf(context) is { } address
            && await access.AppMayCommandAsync(address, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The scheme a 401 names: a command needs a connection from a key this rig was paired with (#2981).</summary>
    internal const string PairingScheme = "TianWen-Pairing realm=\"tianwen\"";

    private static async Task RefuseAsync(HttpContext context)
    {
        var access = context.RequestServices.GetRequiredService<NodeAccess>();
        var protocol = ProtocolOf(context);
        if (protocol is NodeProtocol.Native)
        {
            context.Response.Headers.WWWAuthenticate = PairingScheme;
            await EnvelopeResults.Json(
                ResponseEnvelope<string>.Fail("Commanding this rig needs control: ask its owner for it, and pair", StatusCodes.Status401Unauthorized),
                HostingJsonContext.Default.ResponseEnvelopeString).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        // A page outside the network is no application asking: nothing is recorded for its browser's address.
        var fromOutside = NodeHostRule.ComesFromAPageOutside(context);
        var address = fromOutside ? null : NodeAccess.AddressOf(context);
        var appProtocol = protocol is NodeProtocol.Alpaca ? AppProtocol.Alpaca : AppProtocol.NinaV2;
        if (address is not null)
        {
            access.RecordRefusal(address, appProtocol, UserAgentOf(context), await AlpacaClientIdOfAsync(context).ConfigureAwait(false),
                $"{context.Request.Method} {context.Request.Path}");
        }
        var message = fromOutside
            ? "This rig takes no command from a page outside its network"
            : $"This rig has not allowed {address?.ToString() ?? "this client"} to command it: its owner can allow it in the rig's Sharing panel";
        var refusal = appProtocol is AppProtocol.Alpaca
            ? AlpacaEndpoints.Fault(AlpacaError.InvalidOperation, message, context)
            : NinaEquipmentEndpoints.NinaFail(message, StatusCodes.Status403Forbidden);
        await refusal.ExecuteAsync(context).ConfigureAwait(false);
    }

    /// <summary>Whether a request by <paramref name="method"/> to a route of <paramref name="protocol"/> is a command.</summary>
    internal static bool IsCommand(string method, EndpointMetadataCollection metadata, NodeProtocol protocol) => protocol switch
    {
        NodeProtocol.Native => !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method))
            && metadata.GetMetadata<OpenToAskMetadata>() is null,
        NodeProtocol.Alpaca => HttpMethods.IsPut(method),
        NodeProtocol.NinaV2 => metadata.GetMetadata<ReadsOnlyMetadata>() is null,
        _ => true,
    };

    private static string? UserAgentOf(HttpContext context) =>
        context.Request.Headers.UserAgent.ToString() is { Length: > 0 } agent ? agent : null;

    /// <summary>The Alpaca <c>ClientID</c> a request carries, in its query or its form, for the refusal's record.</summary>
    private static async Task<string?> AlpacaClientIdOfAsync(HttpContext context)
    {
        if (context.Request.Query.TryGetValue("ClientID", out var inQuery) && inQuery.ToString() is { Length: > 0 } fromQuery)
        {
            return fromQuery;
        }
        if (!context.Request.HasFormContentType)
        {
            return null;
        }
        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        return form.TryGetValue("ClientID", out var inForm) && inForm.ToString() is { Length: > 0 } fromForm ? fromForm : null;
    }
}

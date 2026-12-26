using System.Net;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using TianWen.Hosting.Dto;

namespace TianWen.Hosting.Api;

/// <summary>
/// Who may command the node (P6b of docs/plans/hardware-in-the-server.md, decision 13, #1021): a client over TCP asks
/// and polls; the rig's machine, or a client granted control, answers, revokes, allows another application and reads it
/// all for the Sharing panel. Every route here that is not a read goes through <see cref="NodeAccessGate"/> like any
/// command, except asking and polling, which a client without control must be able to do.
/// </summary>
internal static class AccessEndpoints
{
    public static void MapAccessApi(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/v1/node/control/requests", async (ControlRequestDto request, HttpContext context, NodeAccess access, CancellationToken ct) =>
        {
            if (NodeEndpoints.CameOverTheSocket(context))
            {
                return Refused<ControlRequestTicketDto>(new NodeAccess.Refusal(400, "A client on this machine may command the node without a grant"),
                    HostingJsonContext.Default.ResponseEnvelopeControlRequestTicketDto);
            }
            var (ticket, refused) = await access.RequestAsync(request.Label, request.WireVersion, NodeAccess.AddressOf(context), ct);
            return ticket is not null
                ? EnvelopeResults.Json(ResponseEnvelope<ControlRequestTicketDto>.Accepted(ticket), HostingJsonContext.Default.ResponseEnvelopeControlRequestTicketDto)
                : Refused(refused, HostingJsonContext.Default.ResponseEnvelopeControlRequestTicketDto);
        }).OpenToAsk().ReadsLittle();

        routes.MapPost("/api/v1/node/control/requests/{id}/key", (string id, ControlKeyDto key, NodeAccess access) =>
        {
            var (reveal, refused) = access.ShowKey(id, key.Secret, key.Key);
            return reveal is not null
                ? EnvelopeResults.Json(ResponseEnvelope<ControlRevealDto>.Ok(reveal), HostingJsonContext.Default.ResponseEnvelopeControlRevealDto)
                : Refused(refused, HostingJsonContext.Default.ResponseEnvelopeControlRevealDto);
        }).OpenToAsk().ReadsLittle();

        routes.MapPost("/api/v1/node/control/requests/{id}/poll", (string id, ControlRequestPollDto poll, NodeAccess access) =>
            EnvelopeResults.Json(
                ResponseEnvelope<ControlRequestOutcomeDto>.Ok(access.Poll(id, poll.Secret)),
                HostingJsonContext.Default.ResponseEnvelopeControlRequestOutcomeDto)).OpenToAsk().ReadsLittle();

        routes.MapPost("/api/v1/node/control/requests/{id}/answer", async (string id, ControlAnswerDto answer, HttpContext context, NodeAccess access, CancellationToken ct) =>
        {
            if (await ActorAsync(context, access, ct) is not (true, var by))
            {
                return Refused(NoGrant, HostingJsonContext.Default.ResponseEnvelopeControlAnswerReplyDto);
            }
            return await access.AnswerAsync(id, answer.Code, by, ct) is { } reply
                ? EnvelopeResults.Json(ResponseEnvelope<ControlAnswerReplyDto>.Ok(reply), HostingJsonContext.Default.ResponseEnvelopeControlAnswerReplyDto)
                : Refused(new NodeAccess.Refusal(404, "No request for control waits under that id: it was answered, or its asker has gone"),
                    HostingJsonContext.Default.ResponseEnvelopeControlAnswerReplyDto);
        });

        // A read, so the gate lets it through: who may command the rig is for those who may manage it, so it asks itself.
        routes.MapGet("/api/v1/node/access", async (HttpContext context, NodeAccess access, NodeListening listening, CancellationToken ct) =>
            await access.MayCommandAsync(context, ct)
                ? EnvelopeResults.Json(ResponseEnvelope<NodeAccessDto>.Ok(await access.DescribeAsync(listening, ct)), HostingJsonContext.Default.ResponseEnvelopeNodeAccessDto)
                : EnvelopeResults.Json(ResponseEnvelope<NodeAccessDto>.Fail("Who may command this rig is for its owner, or a client granted control", 401),
                    HostingJsonContext.Default.ResponseEnvelopeNodeAccessDto));

        routes.MapDelete("/api/v1/node/access/grants/{id}", async (string id, NodeAccess access, CancellationToken ct) =>
            await access.RevokeAsync(id, ct) is { } ended
                ? EnvelopeResults.Json(ResponseEnvelope<string>.Ok(ended), HostingJsonContext.Default.ResponseEnvelopeString)
                : EnvelopeResults.Json(ResponseEnvelope<string>.NotFound("No such grant"), HostingJsonContext.Default.ResponseEnvelopeString));

        routes.MapPost("/api/v1/node/access/apps", async (AppAllowDto allow, HttpContext context, NodeAccess access, CancellationToken ct) =>
        {
            if (!IPAddress.TryParse(allow.Address, out var address))
            {
                return EnvelopeResults.Json(ResponseEnvelope<string>.Fail($"'{allow.Address}' is not an address", 400), HostingJsonContext.Default.ResponseEnvelopeString);
            }
            var outcome = await ActorAsync(context, access, ct) is (true, var by)
                ? await access.AllowAppAsync(address, allow.Always, by, ct)
                : NodeAccess.AppAllowOutcome.NotGranted;
            return outcome switch
            {
                NodeAccess.AppAllowOutcome.Allowed => EnvelopeResults.Json(
                    ResponseEnvelope<string>.Ok(allow.Always ? "Always allowed" : "Allowed until the node restarts"), HostingJsonContext.Default.ResponseEnvelopeString),
                NodeAccess.AppAllowOutcome.NotGranted => Refused(NoGrant, HostingJsonContext.Default.ResponseEnvelopeString),
                _ => EnvelopeResults.Json(
                    ResponseEnvelope<string>.Fail($"{address} has no host name that resolves back to it, so it can be allowed only until the node restarts", 409),
                    HostingJsonContext.Default.ResponseEnvelopeString),
            };
        });

        routes.MapDelete("/api/v1/node/access/apps/{address}", async (string address, NodeAccess access, CancellationToken ct) =>
            IPAddress.TryParse(address, out var parsed) && await access.RevokeAppAsync(parsed, ct) is { } ended
                ? EnvelopeResults.Json(ResponseEnvelope<string>.Ok(ended), HostingJsonContext.Default.ResponseEnvelopeString)
                : EnvelopeResults.Json(ResponseEnvelope<string>.NotFound("That address is not allowed"), HostingJsonContext.Default.ResponseEnvelopeString));

        routes.MapDelete("/api/v1/node/access/hosts/{host}", async (string host, NodeAccess access, CancellationToken ct) =>
            await access.RevokeHostAsync(host, ct) is { } ended
                ? EnvelopeResults.Json(ResponseEnvelope<string>.Ok(ended), HostingJsonContext.Default.ResponseEnvelopeString)
                : EnvelopeResults.Json(ResponseEnvelope<string>.NotFound("That host is not always allowed"), HostingJsonContext.Default.ResponseEnvelopeString));

        routes.MapDelete("/api/v1/node/access/refused/{address}", (string address, NodeAccess access) =>
            IPAddress.TryParse(address, out var parsed) && access.IgnoreRefusal(parsed)
                ? EnvelopeResults.Json(ResponseEnvelope<string>.Ok("Ignored"), HostingJsonContext.Default.ResponseEnvelopeString)
                : EnvelopeResults.Json(ResponseEnvelope<string>.NotFound("Nothing from that address was refused"), HostingJsonContext.Default.ResponseEnvelopeString));
    }

    private static readonly NodeAccess.Refusal NoGrant = new NodeAccess.Refusal(401, "This computer was not granted control of the rig");

    // Who a change is made by: the rig itself over the node's socket (null), else the grant of the connection's key, which
    // the gate asked for already and which can have been revoked since.
    private static async ValueTask<(bool May, string? By)> ActorAsync(HttpContext context, NodeAccess access, CancellationToken ct)
    {
        if (NodeEndpoints.CameOverTheSocket(context))
        {
            return (true, null);
        }
        return await access.GrantOfAsync(context, ct) is { } grant ? (true, grant.Id) : (false, null);
    }

    /// <summary>A route anybody may ask of reads <see cref="NodeWire.ControlRequestBodyLimit"/> of a request at most.</summary>
    private static TBuilder ReadsLittle<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(LittleBody.Instance);

    private sealed class LittleBody : IRequestSizeLimitMetadata
    {
        public static readonly LittleBody Instance = new LittleBody();

        public long? MaxRequestBodySize => NodeWire.ControlRequestBodyLimit;
    }

    private static IResult Refused<T>(NodeAccess.Refusal refused, JsonTypeInfo<ResponseEnvelope<T>> typeInfo) =>
        EnvelopeResults.Json(ResponseEnvelope<T>.Fail(refused.Words, refused.Status), typeInfo);
}

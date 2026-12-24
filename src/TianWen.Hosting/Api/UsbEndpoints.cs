using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using TianWen.Hosting.Dto;

namespace TianWen.Hosting.Api;

/// <summary>What has come and gone on the USB of the node's computer (<see cref="NodeUsbWatch"/>, #1745).</summary>
internal static class UsbEndpoints
{
    public static void MapUsbApi(this IEndpointRouteBuilder routes)
    {
        // The newest last. Authoritative; the USB-CHANGED push is only the latency hint. A node that does not watch says so: an empty
        // list would say that nothing has moved.
        routes.MapGet("/api/v1/usb/changes", (HttpContext context) =>
            EnvelopeResults.Json(
                context.RequestServices.GetService<NodeUsbWatch>() is { IsWatching: true } watch
                    ? ResponseEnvelope<UsbChangeDto[]>.Ok(watch.Changes)
                    : ResponseEnvelope<UsbChangeDto[]>.Fail("This node does not watch USB: it runs on fake devices only, or its system does not tell.", 501),
                HostingJsonContext.Default.ResponseEnvelopeUsbChangeDtoArray));
    }
}

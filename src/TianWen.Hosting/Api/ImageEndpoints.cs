using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using TianWen.Hosting.Dto;
using TianWen.Lib.Imaging.Enhancement;

namespace TianWen.Hosting.Api;

/// <summary>
/// Native v1 image endpoints: AI enhance of a server-side FITS file.
/// </summary>
internal static class ImageEndpoints
{
    public static RouteGroupBuilder MapImageApi(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/v1/image");

        // POST /api/v1/image/enhance -- kick a single-flight enhance of a FITS already on the
        // server's disk. Returns immediately; follow progress via the ENHANCE-PROGRESS /
        // ENHANCE-COMPLETED WebSocket events or GET /api/v1/image/enhance/status.
        // Only over the socket: the request names the files by their paths, and those are this machine's own.
        group.MapPost("/enhance", (EnhanceRequestDto request, HttpContext context, HostedImageEnhancer enhancer, IHostApplicationLifetime lifetime) =>
        {
            if (string.IsNullOrWhiteSpace(request.InputPath))
            {
                return EnvelopeResults.Json(
                    ResponseEnvelope<string>.Fail("InputPath is required"),
                    HostingJsonContext.Default.ResponseEnvelopeString);
            }

            // The request first: a malformed one is a 400 whatever this server holds (#1401). Same parsers the CLI uses
            // (single source of truth for auto/rc/tianwen, the tuning and the kernel).
            if (!DeconvolutionKernel.TryParse(request.DeconvKernel, request.DeconvBeta, request.DeconvResample, out var kernel, out var error)
                || !EnhanceOptions.TryParse(
                    request.Backend, request.DeblurSharpen, request.DenoiseStrength, request.DenoiseIterations, kernel,
                    out var options, out error))
            {
                return EnvelopeResults.Json(
                    ResponseEnvelope<string>.Fail(error),
                    HostingJsonContext.Default.ResponseEnvelopeString);
            }

            // Presence gate: AddRcAstroAi()/AddTianWenAi() registers the pipeline; a host without it
            // (no AI models) can't enhance anything, so reject with 503 -- mirrors the viewer hiding
            // its Enhance button when no pipeline is wired (the host's ToolbarOffer leaves it out).
            if (!enhancer.IsAvailable)
            {
                return EnvelopeResults.Json(
                    ResponseEnvelope<string>.Fail("AI enhance is not available on this server (no enhancement pipeline registered)", 503),
                    HostingJsonContext.Default.ResponseEnvelopeString);
            }

            if (!NodeEndpoints.CameOverTheSocket(context))
            {
                return EnvelopeResults.Json(
                    ResponseEnvelope<string>.Fail("Only a client on this machine's node socket may name a file to enhance", 403),
                    HostingJsonContext.Default.ResponseEnvelopeString);
            }

            if (!File.Exists(request.InputPath))
            {
                return EnvelopeResults.Json(
                    ResponseEnvelope<string>.Fail($"Input not found: {request.InputPath}", 404),
                    HostingJsonContext.Default.ResponseEnvelopeString);
            }

            // The work is tied to the host lifetime (ApplicationStopping), NOT the request, so it
            // outlives this POST returning and is cancelled only on server shutdown.
            if (!enhancer.TryStart(request, options, lifetime.ApplicationStopping))
            {
                return EnvelopeResults.Json(
                    ResponseEnvelope<string>.Fail("An enhance is already running", 409),
                    HostingJsonContext.Default.ResponseEnvelopeString);
            }

            return EnvelopeResults.Json(
                ResponseEnvelope<string>.Ok("Enhance started"),
                HostingJsonContext.Default.ResponseEnvelopeString);
        });

        // GET /api/v1/image/enhance/status -- poll the current/last enhance job (concrete
        // EnhanceStatusDto, not ResponseEnvelope<object>, so the source-gen context resolves it under AOT).
        group.MapGet("/enhance/status", (HostedImageEnhancer enhancer) =>
            EnvelopeResults.Json(
                ResponseEnvelope<EnhanceStatusDto>.Ok(enhancer.Status),
                HostingJsonContext.Default.ResponseEnvelopeEnhanceStatusDto));

        return group;
    }
}

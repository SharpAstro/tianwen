using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TianWen.Hosting.Dto;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing;

namespace TianWen.Hosting.Api;

/// <summary>
/// How long a frame stream's close waits for the client's answer before the socket is dropped. Nothing registers it on a
/// node, which takes <see cref="Default"/>; a test registers its own to hold the budget far past anything but the clock.
/// </summary>
/// <param name="CloseBudget">The wait, on the node's injected clock.</param>
internal sealed record FrameStreamOptions(TimeSpan CloseBudget)
{
    public static readonly FrameStreamOptions Default = new FrameStreamOptions(TimeSpan.FromSeconds(2));
}

/// <summary>
/// Linear frames over the socket (P4 part 2 of docs/plans/hardware-in-the-server.md, #931): the frame a source shows
/// now, in <see cref="FrameWire"/>'s binary shape, for a client that needs it linear (the viewer's stretch, statistics,
/// star profile, plate solve and snapshot save), which the preview JPEG is not.
/// </summary>
/// <remarks>
/// <para><b>The number comes first, and it answers before the frame is touched.</b> A request names the number of the
/// frame it holds (<c>after</c>); when the source still shows that one the answer is a 204 with the number, and nothing is
/// leased. The number is the node's token for the source (<see cref="NodeFrames"/>), which names exactly the frame it came
/// with, whoever produced it: a session's sub, or a preview the node took outside one (P5 part 2). Compare for
/// difference, not order.</para>
/// <para><b>The frame is LEASED for the write</b> and released once it is on the wire: the slot keeps it for whoever asks
/// next. A refused lease means it was replaced mid-read, so the source is read again (<see cref="LeaseLatest"/>) and the
/// successor is leased; only <see cref="LeaseTries"/> refusals in a row answer 404, with the reason in the envelope.</para>
/// <para><b>Over this machine's socket a client may take the frame through shared memory</b> (P4b, #932): asked with
/// <c>?carrier=</c><see cref="FrameStreamWire.SharedMemory"/>, the node writes it into one of the source's two slots
/// (<see cref="NodeFrameSlots"/>) and answers with the slot (<see cref="FrameSlotDto"/>, JSON) instead of its bytes. A node
/// that cannot make the section answers with the bytes, and a client reads either.</para>
/// <para><b>Compressed over TCP only, and only when the client asks</b> (P4 part 3; <c>Accept-Encoding</c>: Brotli at its
/// fastest, else gzip at its fastest). A sky frame's noise floor does not compress much (about 2x at best, measured in the
/// plan), so the local socket, where a copy moves a whole frame in about 40 ms, never compresses: a codec would cost more
/// than the bytes it saves. On WiFi or 100 Mbit it roughly halves a frame's transfer.</para>
/// </remarks>
internal static class FrameEndpoints
{
    public static RouteGroupBuilder MapFrameApi(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/v1/frames");

        group.MapGet("/ota/{index:int}/latest", (int index, int? after, NodeFrames frames, HttpContext context) =>
            Serve(() => frames.Ota(index), after, $"OTA {index}", FrameSources.Ota(index), context));

        // One guider serves the whole rig, at guiding cadence, so it is its own source rather than an OTA index.
        group.MapGet("/guider/latest", (int? after, NodeFrames frames, HttpContext context) =>
            Serve(frames.Guider, after, "The guider", FrameSources.Guider, context));

        // A planetary capture's own (P5 part 5, #934): the live frame as the camera gave it, and the rolling master.
        group.MapGet("/planetary/live/latest", (int? after, NodeFrames frames, HttpContext context) =>
            Serve(() => frames.Named(FrameSources.PlanetaryLive), after, "The planetary live view", FrameSources.PlanetaryLive, context));

        group.MapGet("/planetary/master/latest", (int? after, NodeFrames frames, HttpContext context) =>
            Serve(() => frames.Named(FrameSources.PlanetaryMaster), after, "The planetary stack", FrameSources.PlanetaryMaster, context));

        // A planetary capture's full-sensor still (#1033), taken on asking, which the operator reframes on.
        group.MapGet("/planetary/fullframe/latest", (int? after, NodeFrames frames, HttpContext context) =>
            Serve(() => frames.Named(FrameSources.PlanetaryFullFrame), after, "The planetary full frame", FrameSources.PlanetaryFullFrame, context));

        // A live view's (#1111): the camera's frame as it gave it.
        group.MapGet("/live/latest", (int? after, NodeFrames frames, HttpContext context) =>
            Serve(() => frames.Named(FrameSources.LiveView), after, "The live view", FrameSources.LiveView, context));

        // The same two as streams (P5 part 5c): drop-to-latest over a WebSocket, a live view at the rate its client takes.
        routes.Map(FrameStreamWire.PathOf(FrameSources.PlanetaryLive), (HttpContext context, NodeFrames frames, IHostApplicationLifetime lifetime, ITimeProvider timeProvider) =>
            StreamAsync(context, frames, lifetime, timeProvider, FrameSources.PlanetaryLive));
        routes.Map(FrameStreamWire.PathOf(FrameSources.PlanetaryMaster), (HttpContext context, NodeFrames frames, IHostApplicationLifetime lifetime, ITimeProvider timeProvider) =>
            StreamAsync(context, frames, lifetime, timeProvider, FrameSources.PlanetaryMaster));
        routes.Map(FrameStreamWire.PathOf(FrameSources.LiveView), (HttpContext context, NodeFrames frames, IHostApplicationLifetime lifetime, ITimeProvider timeProvider) =>
            StreamAsync(context, frames, lifetime, timeProvider, FrameSources.LiveView));

        return group;
    }

    /// <summary>
    /// A run's own source as a stream (<see cref="FrameStreamWire"/>): for each ask the client makes, the newest frame, or
    /// the first newer than the last one sent, so a client that falls behind skips frames rather than queueing them. It
    /// ends when the client closes it, and as the host starts stopping: the host waits for its open requests out of its
    /// whole shutdown budget (#985), so the node closes it then and gives the client a moment to answer.
    /// </summary>
    /// <remarks>
    /// A client on this machine's socket that asks for the shared-memory carrier (P4b, #932) gets each frame in a slot of
    /// the stream's own section instead, and the slot's name (<see cref="FrameSlotDto"/>). The section is the stream's and
    /// goes with it. A node that cannot make one (no <see cref="NodeSharedMemory"/>, or the system refused the memory) says
    /// so once and sends that stream's frames as bytes: a live view is never refused for its carrier.
    /// </remarks>
    internal static async Task StreamAsync(HttpContext context, NodeFrames frames, IHostApplicationLifetime lifetime, ITimeProvider timeProvider, string source)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("WebSocket connections only");
            return;
        }

        var closeBudget = (context.RequestServices.GetService<FrameStreamOptions>() ?? FrameStreamOptions.Default).CloseBudget;

        var slots = WantsSharedMemory(context) ? context.RequestServices.GetService<NodeSharedMemory>()?.CreateWriter() : null;
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        // Ends the sends: the client closing the stream, the request aborted, the host stopping, or a revoke of the client's
        // key, which asks its connection to close (#2995).
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping,
            context.Features.Get<IConnectionLifetimeNotificationFeature>()?.ConnectionClosedRequested ?? CancellationToken.None);
        // Ends the reads, and only after the node's own close, so the client's answer to it can still arrive.
        using var reading = new CancellationTokenSource();
        using var asks = new SemaphoreSlim(0, 1);
        var receiving = ReceiveAsksAsync(socket, asks, ending, reading.Token);
        var sent = 0;
        try
        {
            while (true)
            {
                await asks.WaitAsync(ending.Token);
                while (true)
                {
                    // Taken before the source is read, so a frame published in between wakes this rather than being waited past.
                    var next = frames.NextPublish;
                    var shown = frames.Named(source);
                    if (shown.Number == sent || shown.Frame is not { } frame)
                    {
                        await next.WaitAsync(ending.Token);
                        continue;
                    }
                    if (!frame.TryLease(out var lease))
                    {
                        // Replaced while it was read: its successor is already out, and the next look finds it.
                        await Task.Yield();
                        continue;
                    }
                    using (lease)
                    {
                        var image = lease.Image;
                        var number = shown.Number;
                        if (slots is { } writer && TrySlot(() => writer.Write(number, image), source, context) is { } slot)
                        {
                            await FrameStreamWire.WriteSlotAsync(socket, FrameSlotDto.Of(shown.Number, slot), ending.Token);
                        }
                        else
                        {
                            if (slots is not null)
                            {
                                slots.Dispose();
                                slots = null;
                            }
                            await FrameStreamWire.WriteAsync(socket, shown.Number, lease.Image, ending.Token);
                        }
                    }
                    sent = shown.Number;
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (ending.IsCancellationRequested)
        {
            // The client closed it, or the host is stopping.
        }
        catch (WebSocketException)
        {
            // The client went away mid-frame.
        }
        finally
        {
            // The node's close: its answer to the client's, or its own as the host stops.
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    using var budget = timeProvider.CancelAfter(closeBudget);
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Stream ended", budget.Token);
                }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
                {
                    // Best effort: the client may already be gone.
                }
            }
            // The client's answer to the close is waited for out of the same budget, on the same clock. `reading` is a plain
            // source whose own CancelAfter would run on the wall clock, so the budget's source is what cancels it.
            using var answerBudget = timeProvider.CancelAfter(closeBudget);
            using var cancelsReading = answerBudget.Token.Register(reading.Cancel);
            await receiving;
            slots?.Dispose();
        }
    }

    // A client on this machine's socket asking for shared memory (P4b); over TCP the ask is ignored.
    private static bool WantsSharedMemory(HttpContext context)
        => context.Request.Query[FrameStreamWire.CarrierQuery] == FrameStreamWire.SharedMemory && NodeEndpoints.CameOverTheSocket(context);

    // The frame in a slot, or null when the system would not give the section its memory: the frame goes as bytes.
    private static FrameSlot? TrySlot(Func<FrameSlot> write, string source, HttpContext context)
    {
        try
        {
            return write();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(FrameEndpoints))
                .LogWarning(ex, "The {Source} stream could not use shared memory, and sends its frames over the socket", source);
            return null;
        }
    }

    // Reads the client's asks, holding one at a time, until it closes the stream, which ends the sends with it.
    private static async Task ReceiveAsksAsync(System.Net.WebSockets.WebSocket socket, SemaphoreSlim asks, CancellationTokenSource ending,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[16];
        try
        {
            while (socket.State is WebSocketState.Open or WebSocketState.CloseSent)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken);
                if (result.MessageType is WebSocketMessageType.Close)
                {
                    break;
                }
                if (FrameStreamWire.IsAsk(result, buffer.AsSpan(0, result.Count)) && asks.CurrentCount == 0)
                {
                    asks.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The client never answered the node's close within the budget: the socket is dropped.
        }
        catch (WebSocketException)
        {
            // The client went away without a close.
        }
        finally
        {
            await ending.CancelAsync();
        }
    }

    /// <summary>How many times <see cref="LeaseLatest"/> reads a source whose frame was replaced between the read and the lease.</summary>
    internal const int LeaseTries = 4;

    /// <summary>What <see cref="LeaseLatest"/> found.</summary>
    internal enum LeaseOutcome
    {
        /// <summary>The source's frame, leased.</summary>
        Leased,

        /// <summary>The client already holds the frame the source shows.</summary>
        Held,

        /// <summary>The source shows no frame.</summary>
        NoFrame,

        /// <summary>Every read's frame was released before it could be leased.</summary>
        Replaced,
    }

    /// <summary>
    /// Reads the source and leases the frame it shows. A publisher swaps its pointer before it releases the frame it replaces
    /// (<see cref="Image.TryLease"/>), so a lease refused because the frame was released after the read is answered by reading
    /// the source again, where the newer frame already is, up to <see cref="LeaseTries"/> reads. A single read used to answer
    /// 404 there, which a client reads as "no frame", so a frame asked for once was missed (#2864, NodeGuidingTests).
    /// </summary>
    internal static LeaseOutcome LeaseLatest(Func<NodeFrames.Shown> read, int? after, out NodeFrames.Shown shown, out ImageLease lease)
    {
        lease = default;
        for (var attempt = 1; ; attempt++)
        {
            shown = read();
            if (after == shown.Number && shown.Number != 0)
            {
                return LeaseOutcome.Held;
            }
            if (shown.Frame is not { } published)
            {
                return LeaseOutcome.NoFrame;
            }
            if (published.TryLease(out lease))
            {
                return LeaseOutcome.Leased;
            }
            if (attempt == LeaseTries)
            {
                return LeaseOutcome.Replaced;
            }
        }
    }

    private static IResult Serve(Func<NodeFrames.Shown> read, int? after, string what, string source, HttpContext context)
    {
        switch (LeaseLatest(read, after, out var shown, out var lease))
        {
            case LeaseOutcome.Held:
                return new FrameResult(shown.Number, null);
            case LeaseOutcome.NoFrame:
                return Missing($"{what} has no frame to show yet", 404);
            case LeaseOutcome.Replaced:
                return Missing($"{what}'s frame was replaced {LeaseTries} times while it was read; ask again", 404);
        }
        if (WantsSharedMemory(context) && context.RequestServices.GetService<NodeFrameSlots>() is { } slots)
        {
            // The copy into the slot is the lease's last use; the bytes' answer, should the section fail, takes it on.
            var handedOn = false;
            try
            {
                var image = lease.Image;
                if (TrySlot(() => slots.Write(source, shown.Number, image), source, context) is { } slot)
                {
                    return new SlotResult(shown.Number, FrameSlotDto.Of(shown.Number, slot));
                }
                handedOn = true;
                return new FrameResult(shown.Number, lease);
            }
            finally
            {
                if (!handedOn)
                {
                    lease.Dispose();
                }
            }
        }
        return new FrameResult(shown.Number, lease);
    }

    /// <summary>A frame waiting in shared memory: its slot as JSON, with the frame's number in <see cref="PreviewHeaders.FrameNumber"/>.</summary>
    private sealed class SlotResult(int number, FrameSlotDto slot) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            var response = httpContext.Response;
            response.StatusCode = StatusCodes.Status200OK;
            response.Headers[PreviewHeaders.FrameNumber] = number.ToString(CultureInfo.InvariantCulture);
            response.Headers.CacheControl = "no-store";
            response.ContentType = FrameStreamWire.SlotContentType;
            return response.Body.WriteAsync(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(slot, HostingJsonContext.Default.FrameSlotDto),
                httpContext.RequestAborted).AsTask();
        }
    }

    private static IResult Missing(string error, int status) => EnvelopeResults.Json(
        ResponseEnvelope<string>.Fail(error, status),
        HostingJsonContext.Default.ResponseEnvelopeString);

    /// <summary>
    /// A frame on the wire with its number in <see cref="PreviewHeaders.FrameNumber"/>, or, with no lease, the 204 that
    /// says the client already holds the frame the source shows. The lease is released once the frame is written, or its
    /// write has failed (the client gone mid-frame).
    /// </summary>
    private sealed class FrameResult(int number, ImageLease? lease) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            try
            {
                var response = httpContext.Response;
                response.Headers[PreviewHeaders.FrameNumber] = number.ToString(CultureInfo.InvariantCulture);
                response.Headers.CacheControl = "no-store";
                if (lease is not { } held)
                {
                    response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                }

                response.StatusCode = StatusCodes.Status200OK;
                response.ContentType = FrameWire.ContentType;
                response.Headers.Vary = "Accept-Encoding";
                var encoding = NodeEndpoints.CameOverTheSocket(httpContext) ? null : Encoding(httpContext.Request);
                if (encoding is null)
                {
                    await FrameWire.WriteAsync(held.Image, response.Body, httpContext.RequestAborted);
                    return;
                }

                response.Headers.ContentEncoding = encoding;
                await using Stream compressing = encoding == "br"
                    ? new BrotliStream(response.Body, CompressionLevel.Fastest, leaveOpen: true)
                    : new GZipStream(response.Body, CompressionLevel.Fastest, leaveOpen: true);
                await FrameWire.WriteAsync(held.Image, compressing, httpContext.RequestAborted);
            }
            finally
            {
                lease?.Dispose();
            }
        }

        /// <summary>
        /// The encoding a TCP client asked for, preferring Brotli; null when it asked for neither, or refused both with
        /// <c>q=0</c>.
        /// </summary>
        private static string? Encoding(HttpRequest request)
        {
            var accepted = request.GetTypedHeaders().AcceptEncoding;
            bool Accepts(string coding) => accepted.Any(a => a.Value.Equals(coding, StringComparison.OrdinalIgnoreCase) && a.Quality is not 0);
            return Accepts("br") ? "br" : Accepts("gzip") ? "gzip" : null;
        }
    }
}

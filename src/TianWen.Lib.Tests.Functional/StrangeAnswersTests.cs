using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Shouldly;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Hosting.Api;
using TianWen.Hosting.Dto;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.RemoteClient;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// A machine on the network whose answers are no node's: the client reads each up to a length, and opens nothing one names.
/// </summary>
[Collection("Hosting")]
public class StrangeAnswersTests
{
    private const int Megabyte = 1024 * 1024;

    private static async Task<WebApplication> AnsweringAsync(RequestDelegate answer, CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.UseWebSockets();
        app.Run(answer);
        await app.StartAsync(cancellationToken);
        return app;
    }

    private static NodeTransport TransportTo(WebApplication app) => NodeTransport.OverTcp(new Uri(app.Urls.First()));

    /// <summary>An answer that is a node's in all but its length, which is counted as it comes out of its compression.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData(8, true)]
    [InlineData(200, false)]
    public async Task AnAnswerIsReadUpToALength(int megabytes, bool read)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = await AnsweringAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            context.Response.Headers.ContentEncoding = "gzip";
            await using var body = new GZipStream(context.Response.Body, CompressionLevel.Fastest);
            await body.WriteAsync(Encoding.UTF8.GetBytes("""{"response":[],"statusCode":200,"success":true,"type":"API","error":" """.TrimEnd()), context.RequestAborted);
            var text = new byte[Megabyte];
            text.AsSpan().Fill((byte)'a');
            for (var i = 0; i < megabytes; i++)
            {
                await body.WriteAsync(text, context.RequestAborted);
            }
            await body.WriteAsync("\"}"u8.ToArray(), context.RequestAborted);
        }, ct);
        using var http = TransportTo(app).CreateHttpClient();

        var answer = await NodeTestClients.ClientOf(http).GetNotificationsAsync(ct);

        answer.IsSuccess.ShouldBe(read, answer.Error);
        if (!read)
        {
            answer.Error.ShouldNotBeNull().Length.ShouldBeLessThanOrEqualTo(NodeAnswer.MostWords);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task ASlotIsNoAnswerToAStreamOverTheNetwork()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = await AnsweringAsync(async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await FrameStreamWire.WriteSlotAsync(socket, new FrameSlotDto { Number = 1, Map = "a-section", Capacity = Megabyte, Slot = 0, Generation = 1, Length = 100 }, context.RequestAborted);
            await UntilClosedAsync(socket, context.RequestAborted);
        }, ct);
        await using var stream = await TransportTo(app).OpenFrameStreamAsync(FrameSources.LiveView, SystemTimeProvider.Instance, ct);

        // The words are the wire's own: the section, which nobody made, was not looked for.
        (await Should.ThrowAsync<InvalidDataException>(() => stream.ReadAsync(new FrameReader(), ct))).Message.ShouldContain("did not ask for");
    }

    [Fact(Timeout = 60_000)]
    public async Task ATextMessageOfAStreamIsReadUpToASlotsLength()
    {
        var ct = TestContext.Current.CancellationToken;
        var sent = 0L;
        await using var app = await AnsweringAsync(async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var blanks = new byte[Megabyte];
            blanks.AsSpan().Fill((byte)' ');
            try
            {
                while (true)
                {
                    await socket.SendAsync(blanks, WebSocketMessageType.Text, endOfMessage: false, context.RequestAborted);
                    Interlocked.Add(ref sent, blanks.Length);
                }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
            {
                // The client has had enough.
            }
        }, ct);

        await using (var stream = await TransportTo(app).OpenFrameStreamAsync(FrameSources.LiveView, SystemTimeProvider.Instance, ct))
        {
            await Should.ThrowAsync<InvalidDataException>(() => stream.ReadAsync(new FrameReader(), ct));
        }

        // What the sockets' buffers took, and no more of a message that has no end.
        Interlocked.Read(ref sent).ShouldBeLessThan(64L * Megabyte);
    }

    [Fact(Timeout = 60_000)]
    public async Task AFrameThatNoneIsFailsAndMakesNoPlane()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = await AnsweringAsync(async context =>
        {
            context.Response.ContentType = FrameWire.ContentType;
            await context.Response.Body.WriteAsync(FrameWireBytes.Saying(static header => (header["width"], header["height"]) = (100_000, 100_000)), context.RequestAborted);
        }, ct);
        using var http = TransportTo(app).CreateHttpClient();

        var answer = await NodeTestClients.ClientOf(http).GetLatestFrameAsync(FrameSources.LiveView, after: null, new FrameReader(), ct);

        answer.HasImage.ShouldBeFalse();
        answer.Error.ShouldNotBeNull().ShouldContain("100000 x 100000");
    }

    private static async Task UntilClosedAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[256];
        while (socket.State is WebSocketState.Open && await socket.ReceiveAsync(buffer, cancellationToken) is { MessageType: not WebSocketMessageType.Close })
        {
            // The client's asks.
        }
    }
}

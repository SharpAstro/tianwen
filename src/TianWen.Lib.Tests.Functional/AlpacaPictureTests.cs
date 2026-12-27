using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using System;
using System.Buffers.Binary;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Hosting;
using TianWen.Hosting.Api.Alpaca;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Alpaca;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// A picture over Alpaca (#2995): reading it takes nothing from whoever holds the camera, and a client that exposed by itself
/// reads its picture as often as it likes until the next exposure.
/// </summary>
[Collection("Hosting")]
public sealed class AlpacaPictureTests(ITestOutputHelper output)
{
    private static readonly FakeDevice Camera = new FakeDevice(DeviceType.Camera, 1);

    private const string Route = "api/v1/camera/0/imagearray";

    private static async Task<NodeHarness> StartAsync(ITestOutputHelper output, CancellationToken ct)
    {
        var node = await NodeHarness.StartAsync(output, ct);
        await node.ActivateRigAsync(Camera, mount: null, ct);
        await node.App.Services.GetRequiredService<IDeviceDiscovery>().DiscoverOnlyDeviceType(DeviceType.Profile, ct);
        return node;
    }

    private static ICameraDriver CameraOf(NodeHarness node)
    {
        node.App.Services.GetRequiredService<IDeviceHub>().TryGetConnectedDriver<ICameraDriver>(Camera.DeviceUri, out var camera).ShouldBeTrue();
        return camera!;
    }

    private static Task UntilReadyAsync(ICameraDriver camera, CancellationToken ct)
        => NodeWait.UntilAsync("the camera's picture", async token =>
        {
            var ready = await camera.GetImageReadyAsync(token);
            return (ready, ready ? "ready" : "exposing");
        }, ct);

    private static int ErrorOf(byte[] payload) => BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(4));

    [Fact(Timeout = 120_000)]
    public async Task BesideAReaderARunGetsEveryPictureAndTheReaderGetsTheLastShown()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await StartAsync(output, ct);
        var camera = CameraOf(node);
        var frames = node.App.Services.GetRequiredService<NodeFrames>();
        node.App.Services.GetRequiredService<IDeviceHub>().TryAcquireLease(Camera.DeviceUri, "the imaging session", out var lease).ShouldBeTrue();
        using var held = lease;
        using var reader = new HttpClient { BaseAddress = node.Transport.BaseAddress };

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reads = 0;
        var reading = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    await reader.GetByteArrayAsync(Route, stop.Token);
                    reads++;
                    await Task.Delay(TimeSpan.FromMilliseconds(5), stop.Token);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
        }, ct);

        byte[] last = [];
        for (var n = 0; n < 5; n++)
        {
            await camera.StartExposureAsync(TimeSpan.FromMilliseconds(100), FrameType.Light, ct);
            await UntilReadyAsync(camera, ct);
            var image = (await camera.GetImageAsync(ct)).ShouldNotBeNull($"picture {n + 1} is the run's");
            last = AlpacaImageBytesWriter.Encode(image);
            frames.PublishPreview(0, image);
        }
        await stop.CancelAsync();
        await reading;

        reads.ShouldBeGreaterThan(0);
        ErrorOf(last).ShouldBe(0);
        (await reader.GetByteArrayAsync(Route, ct)).ShouldBe(last);
    }

    [Fact(Timeout = 120_000)]
    public async Task AClientThatExposedByItselfReadsItsPictureTwice()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await StartAsync(output, ct);
        var alpaca = new AlpacaClient(node.Client, SystemTimeProvider.Instance);
        var baseUrl = node.Transport.BaseAddress.ToString().TrimEnd('/');

        (await alpaca.GetBoolAsync(baseUrl, "camera", 0, "imageready", ct)).ShouldBeFalse();
        await alpaca.PutAsync(baseUrl, "camera", 0, "startexposure", [new("Duration", "0.1"), new("Light", "true")], ct);
        await NodeWait.UntilAsync("the client's picture", async token =>
        {
            var ready = await alpaca.GetBoolAsync(baseUrl, "camera", 0, "imageready", token);
            return (ready, ready ? "ready" : "exposing");
        }, ct);

        var first = await node.Client.GetByteArrayAsync(Route, ct);
        var second = await node.Client.GetByteArrayAsync(Route, ct);

        ErrorOf(first).ShouldBe(0);
        second.ShouldBe(first);
        (await alpaca.GetBoolAsync(baseUrl, "camera", 0, "imageready", ct)).ShouldBeTrue();
    }
}

using Microsoft.Extensions.DependencyInjection;
using SharpAstro.Usb;
using Shouldly;
using System;
using System.Threading.Tasks;
using TianWen.Hosting.Dto;
using TianWen.Hosting.Extensions;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Usb;
using TianWen.RemoteClient;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>What a client learns of the USB of a node's computer (#1745): from a real node, over its real API, on a scripted bus.</summary>
[Collection("Hosting")]
public class NodeUsbChangesTests(ITestOutputHelper output)
{
    [Fact(Timeout = 30_000)]
    public async Task AChangeReachesAListeningClientAndIsThereForOneThatAsks()
    {
        var ct = TestContext.Current.CancellationToken;
        var bus = new ScriptedUsbBus();
        var usb = new FakeUsbTree(SystemTimeProvider.Instance);
        var hub = FakeUsbTree.Hub(2);
        var camera = FakeUsbTree.In(hub, 1, 0x03C3, 0x294A, "ASI294MC Pro");
        await using var node = await NodeHarness.StartAsync(output, ct, services =>
        {
            services.AddSingleton<IUsbBus>(bus);
            services.AddNodeUsbWatch();
        });
        var client = NodeTestClients.ClientOf(node.Client);
        var received = new TaskCompletionSource<UsbChangeDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var stream = node.Transport.CreateEventStream(SystemTimeProvider.Instance, FakeExternal.CreateLogger(output));
        stream.EventReceived += (_, e) =>
        {
            if (UsbChangeDto.TryFromEvent(e, out var change))
            {
                received.TrySetResult(change);
            }
        };
        stream.Start(ct);

        bus.Report(0, usb.Present(FakeUsbTree.Root, hub));
        (await client.GetUsbChangesAsync(ct)).Value.ShouldNotBeNull().ShouldBeEmpty("what is attached at the start is no change");
        // The socket connects on its own time, so the camera comes and goes until one of the changes lands.
        for (var i = 0; i < 100 && !received.Task.IsCompleted; i++)
        {
            bus.Report(0, i % 2 == 0 ? usb.Arrive(camera) : usb.Leave(camera));
            await Task.WhenAny(received.Task, Task.Delay(100, ct));
        }

        var heard = await received.Task.WaitAsync(ct);
        (heard.Product, heard.VendorId, heard.Location, heard.Hub?.Product).ShouldBe(("ASI294MC Pro", "03c3", camera.LocationPath, "USB2.0 Hub"));
        (await client.GetUsbChangesAsync(ct)).Value.ShouldNotBeNull().ShouldContain(heard);
    }
}

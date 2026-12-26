using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Hosting.Dto;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging.Enhancement;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// What a client on another machine may name on a node: a device the node has, which is connected as the node has it, and no
/// file. A client on the node's own machine says how a device is reached, and names its files.
/// </summary>
[Collection("Hosting")]
public class NamedFromElsewhereTests(ITestOutputHelper outputHelper) : IDisposable
{
    private readonly TempFolders _folders = new TempFolders();

    public void Dispose() => _folders.Dispose();

    private static readonly Uri Listed = new FakeDevice(DeviceType.Focuser, 1).DeviceUri;

    private static Uri Saying(Uri device, string query) => new UriBuilder(device) { Query = query }.Uri;

    private static async Task<Uri> ConnectedAsync(NodeHarness node, Uri named, CancellationToken ct)
    {
        var started = await NodeTestClients.ClientOf(node.Client).ConnectDeviceAsync(named, ct);
        started.IsSuccess.ShouldBeTrue(started.Error);
        await NodeWait.UntilTheJobSucceedsAsync(NodeTestClients.ClientOf(node.Client), started, ct);
        var hub = node.App.Services.GetRequiredService<IDeviceHub>();
        return hub.ConnectedDevices.Select(static device => device.DeviceUri).Single(uri => DeviceBase.SameDevice(uri, named));
    }

    [Fact(Timeout = 60_000)]
    public async Task OverTheNetworkADeviceIsConnectedAsTheNodesSourcesListIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        await node.App.Services.GetRequiredService<IDeviceDiscovery>().DiscoverAsync(ct);

        (await ConnectedAsync(node, Saying(Listed, "port=elsewhere"), ct)).ShouldBe(Listed);
    }

    [Fact(Timeout = 60_000)]
    public async Task OverTheNetworkAProfilesDeviceIsConnectedAsTheProfileHasIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        var configured = Saying(Listed, "port=profile");
        var none = NoneDevice.Instance.DeviceUri;
        var profile = new Profile(Guid.NewGuid(), "Test rig",
            new ProfileData(none, none, [new OTAData("Test OTA", 400, none, null, configured, null, null, null)]));
        await profile.SaveAsync(node.External, ct);
        await node.Node.SetActiveProfileAsync(profile.ProfileId, ct);

        (await ConnectedAsync(node, Saying(Listed, "port=elsewhere"), ct)).ShouldBe(configured);
    }

    [Fact(Timeout = 60_000)]
    public async Task OverTheNetworkADeviceTheNodeDoesNotHaveIsNotFound()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        await node.App.Services.GetRequiredService<IDeviceDiscovery>().DiscoverAsync(ct);
        var client = NodeTestClients.ClientOf(node.Client);

        var answer = await client.ConnectDeviceAsync(new Uri($"Focuser://{nameof(FakeDevice)}/another"), ct);

        answer.IsNotFound.ShouldBeTrue();
        answer.Error.ShouldNotBeNull().ShouldContain("This node has no device");
        (await client.GetJobsAsync(ct)).Value.ShouldNotBeNull().ShouldBeEmpty();
    }

    [Fact(Timeout = 60_000)]
    public async Task OnTheNodesOwnMachineTheUriSaysHowTheDeviceIsReached()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct, onItsSocket: true);
        var said = Saying(Listed, "port=here");

        (await ConnectedAsync(node, said, ct)).ShouldBe(said);
    }

    [Theory(Timeout = 60_000)]
    [InlineData(false, 403)]
    [InlineData(true, 404)]
    public async Task AFileToEnhanceIsNamedOnTheNodesOwnMachineOnly(bool onItsSocket, int status)
    {
        var ct = TestContext.Current.CancellationToken;
        // With a pipeline: a node without one answers 503 before it looks at whose file it is.
        await using var node = await NodeHarness.StartAsync(outputHelper, ct,
            static services => services.AddSingleton(new SharpenPipeline()), onItsSocket: onItsSocket);
        var folder = _folders.Create("tw-named-").FullName;

        // There is no such file, which only the client on the node's own machine is told.
        (await NodeHarness.EnvelopeStatusAsync(node.Client.PostAsJsonAsync("/api/v1/image/enhance",
            new EnhanceRequestDto { InputPath = Path.Combine(folder, "none.fits"), OutputPath = Path.Combine(folder, "out.fits") },
            HostingJsonContext.Default.EnhanceRequestDto, ct), ct)).ShouldBe(status);

        Directory.EnumerateFileSystemEntries(folder).ShouldBeEmpty();
    }
}

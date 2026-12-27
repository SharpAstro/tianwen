using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Hosting;
using TianWen.Hosting.Dto;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

/// <summary>
/// What a client asks of a mount of this node, and whose token goes with it. One that asks for a stop and is gone by then has asked for it all the same. The driver got the token of
/// its request, and one that hung up in the middle of an abort had RA stopped and Dec slewing on.
/// </summary>
[Collection("Hosting")]
public class MountStopTests(ITestOutputHelper outputHelper)
{
    private static readonly CancellationToken Gone = new CancellationToken(canceled: true);

    private static readonly CancellationToken Anyway = CancellationToken.None;

    /// <summary>Only the form says that it is a stop, so that is read as well.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AStopOverAlpacaIsNotGivenUpOnWithItsRequest()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        var mount = AMount();
        await HoldTheMountOfTheActiveProfileAsync(node, mount, ct);

        await AskAsync("abortslew");
        await AskAsync("tracking", ("Tracking", "False"));
        await AskAsync("moveaxis", ("Axis", "0"), ("Rate", "0"));
        await AskAsync("moveaxis", ("Axis", "1"), ("Rate", "0.5"));

        await mount.Received(1).AbortSlewAsync(Anyway);
        await mount.Received(1).SetTrackingAsync(false, Anyway);
        await mount.Received(1).MoveAxisAsync(TelescopeAxis.Primary, 0, Anyway);
        await mount.Received(1).MoveAxisAsync(TelescopeAxis.Seconary, 0.5, Gone); // a start is

        Task AskAsync(string member, params (string Name, string Value)[] form)
            => AskAndHangUpAsync(node, HttpMethods.Put, static route => route.EndsWith("/{deviceNumber:int}/{member}", StringComparison.Ordinal), request =>
            {
                request.RouteValues = new RouteValueDictionary { ["deviceType"] = "telescope", ["deviceNumber"] = "0", ["member"] = member };
                var content = new FormUrlEncodedContent([KeyValuePair.Create("ClientID", "1"), .. form.Select(static field => KeyValuePair.Create(field.Name, field.Value))]);
                request.ContentType = content.Headers.ContentType?.ToString();
                request.Body = content.ReadAsStream(ct);
            });
    }

    /// <summary>With no session running, the mount that this route means is read from the active profile first.</summary>
    [Fact(Timeout = 60_000)]
    public async Task TrackingOfTheRigsMountIsTurnedOffThoughTheClientIsGone()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        var mount = AMount();
        await HoldTheMountOfTheActiveProfileAsync(node, mount, ct);

        await AskAndHangUpAsync(node, HttpMethods.Post, static route => route is "/api/v1/mount/tracking", static request => request.QueryString = new QueryString("?on=false"));

        await mount.Received(1).SetTrackingAsync(false, Anyway);
    }

    [Fact(Timeout = 60_000)]
    public async Task AStopOverNinasApiIsNotGivenUpOnWithItsRequest()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct);
        var services = node.App.Services;
        node.Factory.Initialised.SetResult();
        var run = await node.StartSessionAsync(ct);
        var mount = AMount();
        var setup = new Setup(new Mount(new GivenMount(mount), services), new Guider(new FakeDevice(DeviceType.Guider, 1), services), new GuiderSetup(), []);
        run.Session.Setup.Returns(setup);

        await AskAsync("slew/stop");
        await AskAsync("tracking", "?mode=4");
        await AskAsync("move-axis/stop");
        await AskAsync("move-axis", "?direction=N&rate=0");

        await mount.Received(1).AbortSlewAsync(Anyway);
        await mount.Received(1).SetTrackingAsync(false, Anyway);
        await mount.Received(1).MoveAxisAsync(TelescopeAxis.Primary, 0, Anyway);
        await mount.Received(1).MoveAxisAsync(TelescopeAxis.Seconary, 0, Anyway);
        await mount.Received(1).MoveAxisAsync(TelescopeAxis.Seconary, 0.5, Gone); // a start is

        Task AskAsync(string path, string query = "")
            => AskAndHangUpAsync(node, HttpMethods.Get, route => route == $"/v2/api/equipment/mount/{path}", request => request.QueryString = new QueryString(query));
    }

    /// <summary>The node's own API renews a move, and an axis that is let go of while the other is held is stopped by such a renewal.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AnAxisLetGoOfWhileTheOtherIsHeldIsStoppedThoughTheClientIsGone()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(outputHelper, ct, configure: static services => services.AddSingleton<ITimeProvider>(new NoLeaseRunsOut()));
        var mount = AMount();
        var device = new GivenMount(mount);
        await node.App.Services.GetRequiredService<IDeviceHub>().ConnectAsync(device, ct);
        var devices = node.App.Services.GetRequiredService<DeviceOperations>();

        await MoveAsync(TelescopeAxis.Primary, 0.5, ct);
        await MoveAsync(TelescopeAxis.Seconary, 0.5, ct);
        await MoveAsync(TelescopeAxis.Primary, 0, Gone);

        await mount.Received(1).MoveAxisAsync(TelescopeAxis.Primary, 0, Anyway);

        async Task MoveAsync(TelescopeAxis axis, double rate, CancellationToken client)
        {
            var answer = await devices.MoveAxisAsync(new MoveAxisRequestDto { DeviceUri = device.DeviceUri.ToString(), Axis = axis, Rate = rate }, client);
            answer.Success.ShouldBeTrue(answer.Error);
        }
    }

    /// <summary>Asks as a request that comes over HTTP from a client that hangs up before it is read.</summary>
    private static async Task AskAndHangUpAsync(NodeHarness node, string method, Func<string, bool> isRoute, Action<HttpRequest> write)
    {
        var services = node.App.Services;
        var endpoint = services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().Single(endpoint
            => endpoint.RoutePattern.RawText is { } route && isRoute(route) && endpoint.Metadata.GetMetadata<HttpMethodMetadata>() is { } methods && methods.HttpMethods.Contains(method));
        await using var scope = services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider, RequestAborted = Gone };
        context.Request.Method = method;
        write(context.Request);
        await endpoint.RequestDelegate.ShouldNotBeNull()(context);
    }

    private static async Task HoldTheMountOfTheActiveProfileAsync(NodeHarness node, IMountDriver mount, CancellationToken ct)
    {
        var device = new GivenMount(mount);
        var profile = new Profile(Guid.NewGuid(), "A rig", new ProfileData(device.DeviceUri, NoneDevice.Instance.DeviceUri, []));
        await profile.SaveAsync(node.External, ct);
        await node.App.Services.GetRequiredService<IDeviceDiscovery>().DiscoverOnlyDeviceType(DeviceType.Profile, ct);
        await node.Node.SetActiveProfileAsync(profile.ProfileId, ct);
        await node.App.Services.GetRequiredService<IDeviceHub>().ConnectAsync(device, ct);
    }

    private static IMountDriver AMount()
    {
        var mount = Substitute.For<IMountDriver>();
        mount.Connected.Returns(true);
        mount.CanSetTracking.Returns(true);
        mount.IsTrackingAsync(Arg.Any<CancellationToken>()).Returns(true);
        mount.CanMoveAxis(Arg.Any<TelescopeAxis>()).Returns(true);
        mount.AxisRates(Arg.Any<TelescopeAxis>()).Returns([new AxisRate(0.5)]);
        return mount;
    }

    private sealed record GivenMount(IMountDriver Driver) : DeviceBase(new Uri("Mount://GivenDevice/1#Given Mount"))
    {
        protected override IDeviceDriver? NewInstanceFromDevice(IServiceProvider sp) => Driver;
    }

    /// <summary>The real clock, but for what a lease goes by, so that none runs out on a machine that is slow. A sleep lasts as long as ever.</summary>
    private sealed class NoLeaseRunsOut : ITimeProvider
    {
        private readonly ITimeProvider _real = SystemTimeProvider.Instance;

        public long GetTimestamp() => 1;
        public long TimestampFrequency => _real.TimestampFrequency;
        public DateTimeOffset GetUtcNow() => _real.GetUtcNow();
        public ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => _real.CreateTimer(callback, state, dueTime, period);
        public TimeProvider System => _real.System;
        public ValueTask SleepAsync(TimeSpan duration, CancellationToken cancellationToken = default) => _real.SleepAsync(duration, cancellationToken);
    }
}

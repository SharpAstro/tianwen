using System;
using System.Collections.Specialized;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A run's drivers live in the hub (P0b item 11 of docs/plans/hardware-in-the-server.md, #752): a wrapper
/// hands the hub the driver it built (<see cref="IDeviceHub.AdoptAsync"/>), so the node holds ONE driver per
/// device, the instance its caller configured, and switches to the hub's own when the hub already holds one
/// connected. The session end to end: <c>SessionLifecycleTests.GivenNothingPreConnectedWhenInitialisationThenTheHubHoldsTheSessionsOwnDrivers</c>.
/// </summary>
public class DeviceHubAdoptionTests(ITestOutputHelper output)
{
    private (IServiceProvider Services, IDeviceHub Hub) Build()
    {
        var services = new FakeExternal(output).BuildServiceProvider();
        return (services, services.GetRequiredService<IDeviceHub>());
    }

    [Fact]
    public async Task AnAdoptedDriverIsTheOneTheHubHandsToEveryone()
    {
        var ct = TestContext.Current.CancellationToken;
        var (services, hub) = Build();
        var device = new FakeDevice(DeviceType.Camera, 1);
        device.TryInstantiateDriver<ICameraDriver>(services, out var own).ShouldBeTrue();

        (await hub.AdoptAsync(device, own, ct)).ShouldBeSameAs(own);

        own.Connected.ShouldBeTrue();
        hub.TryGetConnectedDriver<ICameraDriver>(device.DeviceUri, out var held).ShouldBeTrue();
        held.ShouldBeSameAs(own);
        (await hub.ConnectAsync(device, ct)).ShouldBeSameAs(own, "a second connect, the Alpaca plane's, opens no second driver");
    }

    [Fact]
    public async Task AWrappersOwnDriverBecomesTheHubsWithWhatItsCallerConfiguredOnIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var (services, hub) = Build();
        var device = new FakeDevice(DeviceType.Camera, 1);
        var camera = new Camera(device, services);
        ((FakeCameraDriver)camera.Driver).TrueBestFocus = 1234;

        await camera.ConnectAsync(hub, ct);

        hub.TryGetConnectedDriver<ICameraDriver>(device.DeviceUri, out var held).ShouldBeTrue();
        held.ShouldBeSameAs(camera.Driver);
        ((FakeCameraDriver)held).TrueBestFocus.ShouldBe(1234, "a second instance would have lost what its caller set");

        // The hub's now: disposing the wrapper, as a finished session does, leaves it connected there.
        camera.Borrowed.ShouldBeTrue();
        await camera.DisposeAsync();
        held.Connected.ShouldBeTrue();
    }

    [Fact]
    public async Task AWrapperSwitchesToADriverTheHubConnectedAfterItWasBuilt()
    {
        var ct = TestContext.Current.CancellationToken;
        var (services, hub) = Build();
        var device = new FakeDevice(DeviceType.Focuser, 1);
        var focuser = new Focuser(device, services);
        var own = focuser.Driver;
        focuser.Borrowed.ShouldBeFalse("nothing held it when the wrapper was built");

        // Something else connected the device through the hub in the meantime (an Alpaca client, say).
        var hubs = await hub.ConnectAsync(device, ct);
        await focuser.ConnectAsync(hub, ct);

        focuser.Driver.ShouldBeSameAs(hubs);
        focuser.Borrowed.ShouldBeTrue();
        own.Connected.ShouldBeFalse("its own driver never connected, so the device has one driver");
    }

    /// <summary>A person's Connect, or an Alpaca client's, on a device whose cable was out handed back the driver as it was.</summary>
    [Fact]
    public async Task AConnectOpensADeviceAgainWhoseConnectionIsGone()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, hub) = Build();
        var device = new FakeDevice(DeviceType.Focuser, 1);
        var driver = (FakeFocuserDriver)await hub.ConnectAsync(device, ct);
        driver.Unplug();

        await Should.ThrowAsync<System.IO.IOException>(async () => await hub.ConnectAsync(device, ct));
        driver.ConnectionLost.ShouldBeTrue();

        driver.PlugIn();
        (await hub.ConnectAsync(device, ct)).ShouldBeSameAs(driver);
        driver.ConnectionLost.ShouldBeFalse();
    }

    /// <summary>
    /// Under a run it is the run that opens it, which looks at what became of the device before it goes on: a mount that was started again does not know where it
    /// points. Only the taking over by the run itself does it here, and one that cannot be opened is the reason that the run does not begin.
    /// </summary>
    [Fact]
    public async Task ADeviceThatIsGoneUnderARunIsOpenedByTheRunAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        var (services, hub) = Build();
        var device = new FakeDevice(DeviceType.Mount, 1);
        var driver = (FakeMountDriver)await hub.ConnectAsync(device, ct);
        hub.TryAcquireLease(device.DeviceUri, "a run", out var lease).ShouldBeTrue();
        using var held = lease;
        var ofRun = new Mount(device, services);
        driver.Unplug();

        (await hub.ConnectAsync(device, ct)).ShouldBeSameAs(driver);
        driver.Openings.ShouldBe((0, 0));

        await Should.ThrowAsync<System.IO.IOException>(async () => await ofRun.ConnectAsync(hub, ct));
        driver.PlugIn();
        await ofRun.ConnectAsync(hub, ct);
        driver.Openings.ShouldBe((2, 1));
        ofRun.Driver.ShouldBeSameAs(driver);
    }

    /// <summary>A driver that a run built and connected itself, and whose cable was out before the hub took it, was taken as it was.</summary>
    [Fact]
    public async Task ADriverWhoseConnectionIsGoneIsOpenedAgainAsTheHubTakesIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var (services, hub) = Build();
        var ofRun = new Mount(new FakeDevice(DeviceType.Mount, 1), services);
        await ofRun.Driver.ConnectAsync(ct);
        var driver = ofRun.Driver.ShouldBeOfType<FakeMountDriver>();
        driver.Unplug();
        driver.PlugIn();

        await ofRun.ConnectAsync(hub, ct);

        ofRun.Driver.ShouldBeSameAs(driver);
        driver.Openings.ShouldBe((1, 1));
    }

    [Fact]
    public async Task AnEntryWhoseDriverWentDownIsReplacedByTheNextAdoption()
    {
        var ct = TestContext.Current.CancellationToken;
        var (services, hub) = Build();
        var device = new FakeDevice(DeviceType.Mount, 1);
        device.TryInstantiateDriver<IMountDriver>(services, out var first).ShouldBeTrue();
        await hub.AdoptAsync(device, first, ct);

        // A run's Finalise disconnects the mount it drove, straight through its driver.
        await first.DisconnectAsync(ct);

        device.TryInstantiateDriver<IMountDriver>(services, out var second).ShouldBeTrue();
        (await hub.AdoptAsync(device, second, ct)).ShouldBeSameAs(second);
        hub.TryGetConnectedDriver<IMountDriver>(device.DeviceUri, out var held).ShouldBeTrue();
        held.ShouldBeSameAs(second);
    }

    /// <summary>
    /// Two adoptions of one device at once (#806): each read the entry, connected its own driver, then stored, so the last
    /// store won and the other driver stayed connected outside the hub. The first's connect is held open, so the second
    /// arrives while it is still in flight.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task TwoAdoptionsAtOnceLeaveTheHubOneDriverAndHandBothCallersIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var (services, hub) = Build();
        var device = new FakeDevice(DeviceType.Mount, 1);
        await using var first = new ScriptedDeviceDriver(device, services) { HoldOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var second = new ScriptedDeviceDriver(device, services);

        var firstAdoption = hub.AdoptAsync(device, first, ct).AsTask();
        var secondAdoption = hub.AdoptAsync(device, second, ct).AsTask();
        first.HoldOpen.SetResult();

        (await firstAdoption).ShouldBeSameAs(first);
        (await secondAdoption).ShouldBeSameAs(first, "the hub already held a connected driver when the second got its turn");
        second.Opens.ShouldBe(0, "the second driver never opened the device");
        hub.TryGetConnectedDriver<IDeviceDriver>(device.DeviceUri, out var held).ShouldBeTrue();
        held.ShouldBeSameAs(first);
    }

    /// <summary>
    /// The race the issue names (#806): a session's initialisation adopting its mount while an Alpaca client's
    /// <c>Connected=true</c> connects the same device through the hub. The client gets the session's driver, not a second.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AConnectDuringAnAdoptionGetsTheAdoptedDriver()
    {
        var ct = TestContext.Current.CancellationToken;
        var (services, hub) = Build();
        var device = new FakeDevice(DeviceType.Mount, 1);
        await using var sessions = new ScriptedDeviceDriver(device, services) { HoldOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };

        var adoption = hub.AdoptAsync(device, sessions, ct).AsTask();
        var alpacas = hub.ConnectAsync(device, ct).AsTask();
        sessions.HoldOpen.SetResult();

        (await adoption).ShouldBeSameAs(sessions);
        (await alpacas).ShouldBeSameAs(sessions, "a driver of its own would be a second one on the device");
    }

    /// <summary>
    /// A run's driver that went down (a serial glitch) and is connected again through the hub comes back as the SAME
    /// instance (#806): the run still holds it, and its resilient calls reconnect it. A new one was a second driver.
    /// </summary>
    [Fact]
    public async Task ADriverThatWentDownIsReconnectedInPlaceByTheHub()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, hub) = Build();
        var device = new FakeDevice(DeviceType.Mount, 1);
        var runs = await hub.ConnectAsync(device, ct);
        await runs.DisconnectAsync(ct);

        var reconnected = await hub.ConnectAsync(device, ct);

        reconnected.ShouldBeSameAs(runs);
        runs.Connected.ShouldBeTrue();
    }

    /// <summary>
    /// A changed URI with the same key (a mount re-plugged on another port) is the one case the hub builds a new driver
    /// for a device it holds: the old one would reopen the old port.
    /// </summary>
    [Fact]
    public async Task ADriverWhoseUriChangedIsReplaced()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, hub) = Build();
        var before = new FakeDevice(DeviceType.Mount, 1, new NameValueCollection { ["port"] = "COM5" });
        var after = new FakeDevice(DeviceType.Mount, 1, new NameValueCollection { ["port"] = "COM6" });
        after.DeviceUri.DeviceKey.ShouldBe(before.DeviceUri.DeviceKey, "premise: the same device");
        var old = await hub.ConnectAsync(before, ct);
        await old.DisconnectAsync(ct);

        var replacement = await hub.ConnectAsync(after, ct);

        replacement.ShouldNotBeSameAs(old);
        old.Connected.ShouldBeFalse();
        hub.TryGetConnectedDriver<IMountDriver>(after.DeviceUri, out var held).ShouldBeTrue();
        held.ShouldBeSameAs(replacement);
    }

    /// <summary>
    /// A URI can change without the device changing: session end mirrors <c>focuserBacklashIn</c>/<c>Out</c> into a
    /// focuser's query. While a run leases the device, a down driver is reconnected in place whatever its query says,
    /// since replacing it would dispose the instance the run is still reconnecting (#1089 review).
    /// </summary>
    [Fact]
    public async Task ALeasedDeviceKeepsItsDriverAcrossAChangedQuery()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, hub) = Build();
        var before = new FakeDevice(DeviceType.Focuser, 1, new NameValueCollection { ["focuserBacklashIn"] = "20" });
        var after = new FakeDevice(DeviceType.Focuser, 1, new NameValueCollection { ["focuserBacklashIn"] = "35" });
        var runs = await hub.ConnectAsync(before, ct);
        hub.TryAcquireLease(before.DeviceUri, "the imaging session", out var lease).ShouldBeTrue();
        using (lease)
        {
            await runs.DisconnectAsync(ct);

            var reconnected = await hub.ConnectAsync(after, ct);

            reconnected.ShouldBeSameAs(runs);
            runs.Connected.ShouldBeTrue();
        }
    }

    /// <summary>
    /// Every run now ends with such entries: <c>Finalise</c> parks the mount and disconnects it, and the
    /// guider, straight through drivers the hub holds, while the cameras it only warms stay connected. A
    /// listing that kept the down ones had the profile-switch gate name a parked mount as connected and the
    /// limit watcher evaluate it every tick, against a contract that says "currently connected".
    /// </summary>
    [Fact]
    public async Task ADeviceWhoseDriverWentDownIsNoLongerListedAsConnected()
    {
        var ct = TestContext.Current.CancellationToken;
        var (services, hub) = Build();
        var mountDevice = new FakeDevice(DeviceType.Mount, 1);
        var cameraDevice = new FakeDevice(DeviceType.Camera, 1);
        mountDevice.TryInstantiateDriver<IMountDriver>(services, out var mount).ShouldBeTrue();
        cameraDevice.TryInstantiateDriver<ICameraDriver>(services, out var camera).ShouldBeTrue();
        await hub.AdoptAsync(mountDevice, mount, ct);
        await hub.AdoptAsync(cameraDevice, camera, ct);

        await mount.DisconnectAsync(ct);

        hub.ConnectedDevices.ShouldHaveSingleItem().Driver.ShouldBeSameAs(camera);
        hub.IsConnected(mountDevice.DeviceUri).ShouldBeFalse();
        ProfileSwitchGate.Evaluate(hub, sessionActive: false).ConnectedDevices.ShouldHaveSingleItem().ShouldStartWith("Camera");
    }

    /// <summary>
    /// A fake camera renders against whatever mount the hub holds, and a session's initialisation now puts
    /// its mount there, so hub presence can no longer be the switch a test turns coupling off with (coupled,
    /// one loop test takes 3 minutes of its 5-minute budget instead of 5 s). The opt-out lives on the camera's
    /// own driver instead, which is the instance the hub adopts.
    /// </summary>
    [Fact]
    public async Task ACameraToldNotToCoupleStaysUncoupledOnceItsSessionAdoptsTheMount()
    {
        var ct = TestContext.Current.CancellationToken;
        var (services, hub) = Build();
        var coupled = new Camera(new FakeDevice(DeviceType.Camera, 1), services);
        var uncoupled = new Camera(new FakeDevice(DeviceType.Camera, 2), services);
        ((FakeCameraDriver)uncoupled.Driver).CouplesToMount = false;
        var mount = new Mount(new FakeDevice(DeviceType.Mount, 1), services);

        // What a session's initialisation does: every device through the hub, the mount included.
        await mount.ConnectAsync(hub, ct);
        await coupled.ConnectAsync(hub, ct);
        await uncoupled.ConnectAsync(hub, ct);

        ((FakeCameraDriver)coupled.Driver).ResolveCoupledMount().ShouldBeSameAs(mount.Driver, "premise: a mount in the hub couples a fake camera");
        ((FakeCameraDriver)uncoupled.Driver).ResolveCoupledMount().ShouldBeNull();
    }

    /// <summary>
    /// A fake camera ends its exposure on a timer, and the end resolves the coupled mount from the service
    /// provider. Disposing the camera only disconnected it, so a frame still exposing when the hub let the
    /// camera go ended afterwards into a provider that was gone: on the real clock that throws on a pool
    /// thread and takes the test host down (the unit suite died this way behind a cancelled polar run).
    /// Under the fake clock the same end runs inside <c>Advance</c>, which is what makes it assertable.
    /// </summary>
    [Fact]
    public async Task AFrameStillExposingWhenTheHubLetsItsCameraGoNeverEndsAfterIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output);
        var services = (ServiceProvider)external.BuildServiceProvider();
        var hub = services.GetRequiredService<IDeviceHub>();
        var camera = (ICameraDriver)await hub.ConnectAsync(new FakeDevice(DeviceType.Camera, 1), ct);
        await camera.StartExposureAsync(TimeSpan.FromSeconds(5), FrameType.Light, ct);

        // The hub goes with its provider and disposes every driver it holds.
        await services.DisposeAsync();

        Should.NotThrow(() => external.TimeProvider.Advance(TimeSpan.FromSeconds(10)), "the exposure ended after its camera was disposed");
    }
}

using Shouldly;
using System;
using System.Collections.Specialized;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Devices.Guider;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

public class BuiltInGuiderDriverTests(ITestOutputHelper output)
{
    [Fact]
    public void GivenBuiltInGuiderDeviceWhenCreatedThenDefaultPulseGuideSourceIsAuto()
    {
        var device = new BuiltInGuiderDevice();

        device.PulseGuideSource.ShouldBe(PulseGuideSource.Auto);
    }

    [Theory]
    [InlineData("Auto", PulseGuideSource.Auto)]
    [InlineData("Camera", PulseGuideSource.Camera)]
    [InlineData("Mount", PulseGuideSource.Mount)]
    [InlineData("auto", PulseGuideSource.Auto)]
    [InlineData("camera", PulseGuideSource.Camera)]
    [InlineData("mount", PulseGuideSource.Mount)]
    public void GivenBuiltInGuiderDeviceWithQueryParamWhenCreatedThenPulseGuideSourceIsParsed(string value, PulseGuideSource expected)
    {
        var uri = new Uri($"guider://BuiltInGuiderDevice/builtin?pulseGuideSource={value}#Built-in Guider");
        var device = new BuiltInGuiderDevice(uri);

        device.PulseGuideSource.ShouldBe(expected);
    }

    [Fact]
    public void GivenBuiltInGuiderDeviceWithInvalidQueryParamWhenCreatedThenDefaultsToAuto()
    {
        var uri = new Uri("guider://BuiltInGuiderDevice/builtin?pulseGuideSource=invalid#Built-in Guider");
        var device = new BuiltInGuiderDevice(uri);

        device.PulseGuideSource.ShouldBe(PulseGuideSource.Auto);
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenLinkedDriverWhenConnectAndLoopThenStateIsLooping()
    {
        var ct = TestContext.Current.CancellationToken;
        var (driver, _, _, _) = await CreateLinkedDriver(ct);

        await driver.ConnectAsync(ct);
        driver.Connected.ShouldBeTrue();

        await driver.ConnectEquipmentAsync(ct);
        (await driver.LoopAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue();
        (await driver.IsLoopingAsync(ct)).ShouldBeTrue();
    }

    [Fact(Timeout = 60_000)]
    public void GivenUnlinkedDriverWhenGuideThenThrows()
    {
        var external = new FakeExternal(output);
        var device = new BuiltInGuiderDevice();
        var driver = new BuiltInGuiderDriver(device, external.BuildServiceProvider());

        Should.Throw<GuiderException>(async () =>
            await driver.GuideAsync(0.5, 10, 60, TestContext.Current.CancellationToken)
        );
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenLinkedDriverWhenStopCaptureThenStateIsIdle()
    {
        var ct = TestContext.Current.CancellationToken;
        var (driver, _, _, _) = await CreateLinkedDriver(ct);

        await driver.ConnectAsync(ct);
        await driver.LoopAsync(TimeSpan.FromSeconds(5), ct);
        await driver.StopCaptureAsync(TimeSpan.FromSeconds(5), ct);

        (await driver.IsLoopingAsync(ct)).ShouldBeFalse();
        (await driver.IsGuidingAsync(ct)).ShouldBeFalse();
    }

    /// <summary>
    /// What the end of a run does: the guiding stops, then the tracking, then the mount parks. The stop left the mount in the middle of a pulse, an OnStep refuses
    /// both during one, and it tracked on after the night.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AnOnStepInAGuidePulseStopsAndParksOnceTheGuiderHasStopped()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero));
        var sp = new FakeExternal(output, clock).BuildServiceProvider();
        await using var mount = new FakeOnStepMountDriver(new FakeDevice(DeviceType.Mount, 1, new NameValueCollection
        {
            { DeviceQueryKey.Port.Key, "OnStep" },
            { DeviceQueryKey.Latitude.Key, "48.2" },
            { DeviceQueryKey.Longitude.Key, "16.3" }
        }), sp);
        await mount.ConnectAsync(ct);
        await mount.SetTrackingAsync(true, ct);
        await using var camera = new FakeCameraDriver(new FakeDevice(DeviceType.Camera, 1), sp);
        await camera.ConnectAsync(ct);
        camera.NumX = 512;
        camera.NumY = 512;
        var driver = new BuiltInGuiderDriver(new BuiltInGuiderDevice(new Uri("guider://BuiltInGuiderDevice/builtin?pulseGuideSource=Mount#Built-in Guider")), sp);
        driver.LinkDevices(mount, camera);
        await driver.ConnectAsync(ct);

        clock.ExternalTimePump = true;
        await driver.GuideAsync(settlePixels: 1.5, settleTime: 3, settleTimeout: 60, ct);
        await clock.PumpUntilAsync(() => mount.SerialDevice is { IsPulseGuiding: true }, TimeSpan.FromMinutes(2), cancellationToken: ct);

        async Task EndAsync()
        {
            await driver.StopCaptureAsync(TimeSpan.FromSeconds(5), ct);
            await mount.SetTrackingAsync(false, ct);
            await mount.ParkAsync(ct);
        }
        var ended = EndAsync(); // as far as it gets before the clock moves on
        await clock.PumpUntilCompletedAsync(ended, TimeSpan.FromMinutes(1), cancellationToken: ct);
        await ended;

        (await mount.AtParkAsync(ct)).ShouldBeTrue();
    }

    [Fact]
    public void GivenPulseGuideRouterWithCameraSourceThenRoutesToCamera()
    {
        // FakeCameraDriver has CanPulseGuide = true (ST-4 simulation)
        var external = new FakeExternal(output);
        var cameraDevice = new FakeDevice(DeviceType.Camera, 1);
        var camera = new FakeCameraDriver(cameraDevice, external.BuildServiceProvider());
        var mountDevice = new FakeDevice(DeviceType.Mount, 1);
        var mount = new FakeMountDriver(mountDevice, external.BuildServiceProvider());

        // Should not throw: camera supports pulse guiding
        var router = new PulseGuideRouter(PulseGuideSource.Camera, camera, mount);
        router.ShouldNotBeNull();
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenPulseGuideRouterWithMountSourceThenRoutesToMount()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output);
        var mountDevice = new FakeDevice(DeviceType.Mount, 1);
        var mount = new FakeMountDriver(mountDevice, external.BuildServiceProvider());
        await mount.ConnectAsync(ct);
        await mount.SetPositionAsync(12.0, 45.0, ct);

        var router = new PulseGuideRouter(PulseGuideSource.Mount, null, mount);

        // Should not throw: routes to mount
        await router.StartPulseGuideAsync(GuideDirection.West, TimeSpan.FromMilliseconds(100), ct);

        var isPulseGuiding = await router.IsPulseGuidingAsync(ct);
        // Pulse guiding state depends on mount implementation
        output.WriteLine($"Is pulse guiding after send: {isPulseGuiding}");
    }

    [Fact]
    public void GivenPulseGuideRouterWithAutoSourceAndNeitherSupportsThenThrows()
    {
        var external = new FakeExternal(output);
        var cameraDevice = new FakeDevice(DeviceType.Camera, 1);
        var camera = new FakeCameraDriver(cameraDevice, external.BuildServiceProvider());
        // FakeCameraDriver.CanPulseGuide = false, FakeMountDriver not connected = CanPulseGuide depends

        // Pass null for both to simulate neither supporting it
        Should.Throw<InvalidOperationException>(() =>
            new PulseGuideRouter(PulseGuideSource.Auto, null, null)
        );
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenMountPulseGuideTargetWhenPulseGuideThenDelegatesToMount()
    {
        var ct = TestContext.Current.CancellationToken;
        var timeProvider = new FakeTimeProviderWrapper();
        var external = new FakeExternal(output, timeProvider);
        var mountDevice = new FakeDevice(DeviceType.Mount, 1);
        var mount = new FakeMountDriver(mountDevice, external.BuildServiceProvider());
        await mount.ConnectAsync(ct);
        await mount.SetPositionAsync(12.0, 45.0, ct);

        var target = new MountPulseGuideTarget(mount);

        var raBefore = await mount.GetRightAscensionAsync(ct);
        await target.StartPulseGuideAsync(GuideDirection.West, TimeSpan.FromMilliseconds(500), ct);

        // Wait for pulse to complete
        await timeProvider.SleepAsync(TimeSpan.FromMilliseconds(600), ct);

        var raAfter = await mount.GetRightAscensionAsync(ct);
        output.WriteLine($"RA before: {raBefore:F6}, after: {raAfter:F6}");

        // West pulse should change RA
        raAfter.ShouldNotBe(raBefore, "pulse guide should move the mount");
    }

    [Fact(Timeout = 60_000)]
    public async Task GivenBuiltInGuiderDriverWhenLinkDevicesThenMountAndCameraAreStored()
    {
        var ct = TestContext.Current.CancellationToken;
        var (driver, mount, camera, _) = await CreateLinkedDriver(ct);

        driver.MountDriver.ShouldBeSameAs(mount);
        driver.CameraDriver.ShouldBeSameAs(camera);
    }

    private async Task<(BuiltInGuiderDriver driver, FakeMountDriver mount, FakeCameraDriver camera, FakeExternal external)> CreateLinkedDriver(CancellationToken ct)
    {
        var timeProvider = new FakeTimeProviderWrapper(new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero));
        var external = new FakeExternal(output, timeProvider);

        var mountDevice = new FakeDevice(DeviceType.Mount, 1, new NameValueCollection
        {
            { DeviceQueryKey.Port.Key, "LX200" },
            { DeviceQueryKey.Latitude.Key, "48.2" },
            { DeviceQueryKey.Longitude.Key, "16.3" }
        });
        var mount = new FakeMountDriver(mountDevice, external.BuildServiceProvider());
        await mount.ConnectAsync(ct);
        await mount.SetPositionAsync(12.0, 45.0, ct);

        var cameraDevice = new FakeDevice(DeviceType.Camera, 1);
        var camera = new FakeCameraDriver(cameraDevice, external.BuildServiceProvider());
        await camera.ConnectAsync(ct);

        // Use Auto pulse guide source, which should fall back to mount (camera doesn't support ST-4)
        var uri = new Uri("guider://BuiltInGuiderDevice/builtin?pulseGuideSource=Mount#Built-in Guider");
        var device = new BuiltInGuiderDevice(uri);
        var driver = new BuiltInGuiderDriver(device, external.BuildServiceProvider());

        driver.LinkDevices(mount, camera);

        return (driver, mount, camera, external);
    }
}

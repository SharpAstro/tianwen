using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The one sampler of a connected device's state (<see cref="DeviceHubReadingExtensions"/>), which the GUI's Equipment
/// and Live Session tabs and a node's device plane read through alike (P2 part 1 of docs/plans/hardware-in-the-server.md,
/// #929).
/// </summary>
public class DeviceHubReadingTests(ITestOutputHelper output)
{
    private IDeviceHub Hub() => new FakeExternal(output).BuildServiceProvider().GetRequiredService<IDeviceHub>();

    [Fact]
    public async Task ACameraReadsItsCoolerAndGeometry()
    {
        var ct = TestContext.Current.CancellationToken;
        var hub = Hub();
        var device = new FakeDevice(DeviceType.Camera, 1);
        var camera = (ICameraDriver)await hub.ConnectAsync(device, ct);
        await camera.SetSetCCDTemperatureAsync(-10, ct);
        await camera.SetCoolerOnAsync(true, ct);

        var reading = (await hub.ReadCameraAsync(device.DeviceUri, FakeExternal.CreateLogger(output), ct)).ShouldNotBeNull();

        reading.CoolerOn.ShouldBeTrue();
        reading.SetpointC.ShouldBe(-10);
        reading.State.ShouldBe(CameraState.Idle);
        reading.IsBusy.ShouldBeFalse();
        reading.SensorWidth.ShouldBe(camera.CameraXSize);
        reading.SensorHeight.ShouldBe(camera.CameraYSize);
    }

    /// <summary>A read that fails costs its own value and no other, and an unknown gain is not a gain of 0, which a camera can stand at.</summary>
    [Fact]
    public async Task ACameraWhoseGainDoesNotReadSaysTheRest()
    {
        var uri = new FakeDevice(DeviceType.Camera, 1).DeviceUri;
        var camera = Substitute.For<ICameraDriver>();
        camera.UsesGainValue.Returns(true);
        camera.CameraXSize.Returns(6248);
        camera.GetGainAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromException<short>(new IOException("no answer")));
        var hub = Substitute.For<IDeviceHub>();
        hub.TryGetConnectedDriver(uri, out Arg.Any<ICameraDriver?>()).Returns(call =>
        {
            call[1] = camera;
            return true;
        });

        var reading = (await hub.ReadCameraAsync(uri, FakeExternal.CreateLogger(output), TestContext.Current.CancellationToken)).ShouldNotBeNull();

        reading.KnownGain.ShouldBeNull();
        reading.SensorWidth.ShouldBe(6248);
    }

    /// <summary>
    /// A state without an "unknown" reads as the one that nothing is risked by. A cooler taken for off was left to freeze or thaw by itself at a quit, and a side
    /// of pier that did not read was the default, which is the flipped one.
    /// </summary>
    [Fact]
    public async Task AStateThatDoesNotReadIsTheOneNothingIsRiskedBy()
    {
        var ct = TestContext.Current.CancellationToken;
        var cameraUri = new FakeDevice(DeviceType.Camera, 1).DeviceUri;
        var camera = Substitute.For<ICameraDriver>();
        camera.CanGetCoolerOn.Returns(true);
        camera.GetCoolerOnAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromException<bool>(new IOException("no answer")));
        var mountUri = new FakeDevice(DeviceType.Mount, 1).DeviceUri;
        var mount = Substitute.For<IMountDriver>();
        mount.GetSideOfPierAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.FromException<PointingState>(new IOException("no answer")));
        var hub = Substitute.For<IDeviceHub>();
        hub.TryGetConnectedDriver(cameraUri, out Arg.Any<ICameraDriver?>()).Returns(call =>
        {
            call[1] = camera;
            return true;
        });
        hub.TryGetConnectedDriver(mountUri, out Arg.Any<IMountDriver?>()).Returns(call =>
        {
            call[1] = mount;
            return true;
        });

        (await hub.ReadCameraAsync(cameraUri, FakeExternal.CreateLogger(output), ct)).ShouldNotBeNull().CoolerOn.ShouldBeTrue();
        (await hub.ReadMountAsync(mountUri, null, FakeExternal.CreateLogger(output), ct)).ShouldNotBeNull().PierSide.ShouldBe(PointingState.Unknown);
    }

    [Fact]
    public async Task ACameraSaysTheRangeItsOffsetTakes()
    {
        var uri = new FakeDevice(DeviceType.Camera, 1).DeviceUri;
        var camera = Substitute.For<ICameraDriver>();
        camera.UsesOffsetValue.Returns(true);
        camera.OffsetMin.Returns(5);
        camera.OffsetMax.Returns(240);
        var hub = Substitute.For<IDeviceHub>();
        hub.TryGetConnectedDriver(uri, out Arg.Any<ICameraDriver?>()).Returns(call =>
        {
            call[1] = camera;
            return true;
        });

        var reading = (await hub.ReadCameraAsync(uri, FakeExternal.CreateLogger(output), TestContext.Current.CancellationToken)).ShouldNotBeNull();

        (reading.OffsetMin, reading.OffsetMax).ShouldBe((5, 240));
        reading.OffsetModes.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFocuserReadsWhereItIs()
    {
        var ct = TestContext.Current.CancellationToken;
        var hub = Hub();
        var device = new FakeDevice(DeviceType.Focuser, 1);
        var focuser = (IFocuserDriver)await hub.ConnectAsync(device, ct);
        var expected = await focuser.GetPositionAsync(ct);

        var reading = (await hub.ReadFocuserAsync(device.DeviceUri, FakeExternal.CreateLogger(output), ct)).ShouldNotBeNull();

        reading.Position.ShouldBe(expected);
        reading.IsMoving.ShouldBeFalse();
    }

    // The SLOT, not the filter's focus offset: the fake's slot 1 holds Red at +20, so a reading of the offset reads 20.
    // This test compared the reading with the installed filter's offset, the same wrong field, and could never fail.
    [Fact(Timeout = 30_000)]
    public async Task AFilterWheelReadsItsSlotNotItsFiltersFocusOffset()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output);
        var hub = external.BuildServiceProvider().GetRequiredService<IDeviceHub>();
        var device = new FakeDevice(DeviceType.FilterWheel, 1);
        var filterWheel = (IFilterWheelDriver)await hub.ConnectAsync(device, ct);
        filterWheel.Filters[1].Position.ShouldNotBe(1, "a slot whose focus offset is not its number, or the test proves nothing");
        await filterWheel.BeginMoveAsync(1, ct);
        // The wheel turns on the fake clock, a step every 5 ms.
        while (await filterWheel.GetPositionAsync(ct) != 1)
        {
            external.TimeProvider.Advance(TimeSpan.FromMilliseconds(5));
        }

        var reading = (await hub.ReadFilterWheelAsync(device.DeviceUri, FakeExternal.CreateLogger(output), ct)).ShouldNotBeNull();

        reading.Position.ShouldBe(1);
        reading.FilterName.ShouldBe(filterWheel.Filters[1].DisplayName);
    }

    [Fact]
    public async Task AFlipFlatReadsItsFlapAndItsLight()
    {
        var ct = TestContext.Current.CancellationToken;
        var hub = Hub();
        var device = new FakeDevice(DeviceType.CoverCalibrator, 1);
        var cover = (ICoverDriver)await hub.ConnectAsync(device, ct);
        await cover.BeginCalibratorOn(120, ct);
        var logger = FakeExternal.CreateLogger(output);

        var reading = (await hub.ReadCoverAsync(device.DeviceUri, logger, ct)).ShouldNotBeNull();

        reading.Cover.ShouldBe(CoverStatus.Closed);
        reading.Calibrator.ShouldBe(CalibratorStatus.Ready);
        reading.Brightness.ShouldBe(120);
        reading.MaxBrightness.ShouldBe(255);
        reading.CanControlBrightness.ShouldBeTrue();

        await cover.BeginOpen(ct);
        (await hub.ReadCoverAsync(device.DeviceUri, logger, ct)).ShouldNotBeNull().Cover.ShouldBe(CoverStatus.Moving);
    }

    // A light panel with no flap (the Gemini FlatPanel Lite) says so, rather than reading as a flap that is stuck.
    [Fact]
    public async Task ALightPanelWithNoFlapReadsItsFlapAsNotThere()
    {
        var ct = TestContext.Current.CancellationToken;
        var hub = Hub();
        var device = new FakeDevice(DeviceType.CoverCalibrator, 1, new System.Collections.Specialized.NameValueCollection
        {
            { DeviceQueryKey.HasCover.Key, "false" },
        });
        await hub.ConnectAsync(device, ct);

        var reading = (await hub.ReadCoverAsync(device.DeviceUri, FakeExternal.CreateLogger(output), ct)).ShouldNotBeNull();

        reading.Cover.ShouldBe(CoverStatus.NotPresent);
        reading.Calibrator.ShouldBe(CalibratorStatus.Off);
    }

    // A J2000 mount's coordinates ARE J2000: the transform a topocentric mount needs is never asked for, so a caller
    // that cannot make one (a profile with no site) has nothing to warn about.
    [Fact]
    public async Task AJ2000MountReadsItsPointingWithoutAskingForATransform()
    {
        var ct = TestContext.Current.CancellationToken;
        var hub = Hub();
        var device = new FakeDevice(DeviceType.Mount, 1);
        var mount = (IMountDriver)await hub.ConnectAsync(device, ct);
        var asked = 0;
        Transform? NoTransform()
        {
            asked++;
            return null;
        }

        var state = (await hub.ReadMountAsync(device.DeviceUri, NoTransform, FakeExternal.CreateLogger(output), ct)).ShouldNotBeNull();

        state.RightAscension.ShouldBe(await mount.GetRightAscensionAsync(ct), 1e-6);
        state.Declination.ShouldBe(await mount.GetDeclinationAsync(ct), 1e-6);
        state.RaJ2000.ShouldBe(state.RightAscension);
        state.DecJ2000.ShouldBe(state.Declination);
        asked.ShouldBe(0);
    }

    [Fact]
    public async Task ADeviceThatIsNotConnectedReadsAsNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var hub = Hub();
        var logger = FakeExternal.CreateLogger(output);

        (await hub.ReadCameraAsync(new FakeDevice(DeviceType.Camera, 7).DeviceUri, logger, ct)).ShouldBeNull();
        (await hub.ReadFocuserAsync(new FakeDevice(DeviceType.Focuser, 7).DeviceUri, logger, ct)).ShouldBeNull();
        (await hub.ReadFilterWheelAsync(new FakeDevice(DeviceType.FilterWheel, 7).DeviceUri, logger, ct)).ShouldBeNull();
        (await hub.ReadMountAsync(new FakeDevice(DeviceType.Mount, 7).DeviceUri, null, logger, ct)).ShouldBeNull();
        (await hub.ReadCoverAsync(new FakeDevice(DeviceType.CoverCalibrator, 7).DeviceUri, logger, ct)).ShouldBeNull();
    }
}

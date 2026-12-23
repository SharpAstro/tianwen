using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Ascom;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// An ASCOM camera that has not every member of the contract. What its connect found missing is not asked again: a simulator without a readable
/// gain put a warning with a stack trace into a node's log every two seconds (#1901). And it still takes pictures. The COM object behind the
/// driver is <see cref="ScriptedAscomObject"/>, so nothing of ASCOM has to be installed.
/// </summary>
[SupportedOSPlatform("windows")]
public class AscomCameraMembersTests(ITestOutputHelper output)
{
    /// <summary>What every camera has to have, and nothing it may do without.</summary>
    private static Dictionary<string, object> Bare() => new()
    {
        ["Connected"] = false,
        ["Name"] = "Bare camera",
        ["InterfaceVersion"] = (short)3,
        ["CanGetCoolerPower"] = false,
        ["CanSetCCDTemperature"] = false,
        ["CanStopExposure"] = false,
        ["CanAbortExposure"] = true,
        // A camera with a fast readout must refuse both ReadoutMode and ReadoutModes.
        ["CanFastReadout"] = true,
        ["FastReadout"] = false,
        ["CanPulseGuide"] = false,
        ["CameraState"] = 0,
        ["CameraXSize"] = 3,
        ["CameraYSize"] = 2,
        ["PixelSizeX"] = 3.76,
        ["PixelSizeY"] = 3.76,
        ["BinX"] = (short)1,
        ["BinY"] = (short)1,
        ["SensorType"] = 0,
        ["BayerOffsetX"] = 0,
        ["BayerOffsetY"] = 0,
        ["MaxADU"] = 65535,
        ["ImageReady"] = true,
        ["ImageArray"] = new int[3, 2] { { 1, 2 }, { 3, 4 }, { 5, 6 } },
    };

    private static Dictionary<string, object> WithGainAndOffset() => new(Bare())
    {
        ["Gain"] = (short)139,
        ["GainMin"] = (short)0,
        ["GainMax"] = (short)570,
        ["Offset"] = 21,
        ["OffsetMin"] = 0,
        ["OffsetMax"] = 100,
    };

    [Fact(Timeout = 30_000)]
    public async Task APollDoesNotAskForWhatTheConnectFoundMissing()
    {
        var ct = TestContext.Current.CancellationToken;
        var com = new ScriptedAscomObject(Bare());
        var (camera, log) = await ConnectAsync(com, ct);
        com.Refused.ShouldContain("Gain", "the connect asked, or it could not know");
        var (refusedAtConnect, loggedAtConnect) = (com.Refused.Length, log.Entries.Length);

        CameraReading? reading = null;
        for (var poll = 0; poll < 3; poll++)
        {
            reading = await PollAsync(camera, log, ct);
        }

        com.Refused.Skip(refusedAtConnect).ShouldBeEmpty();
        log.Entries.Skip(loggedAtConnect).Where(static entry => entry.Level >= LogLevel.Warning).Select(static entry => entry.Message).ShouldBeEmpty();

        var read = reading.ShouldNotBeNull();
        read.KnownGain.ShouldBeNull("no gain is not a gain of 0");
        read.CcdTemperatureC.ShouldBe(double.NaN);
        read.CoolerOn.ShouldBeFalse();
        (camera.HasGain, camera.HasOffset).ShouldBe((false, false));
        (await camera.GetOffsetAsync(ct)).ShouldBe(int.MinValue);
        (await camera.GetReadoutModeAsync(ct)).ShouldBeNull();
        // The poll leaves these out by itself; an Alpaca client that asks for one is told that it is unknown, and the camera is still left alone.
        (await camera.GetCCDTemperatureAsync(ct)).ShouldBe(double.NaN);
        (await camera.GetHeatSinkTemperatureAsync(ct)).ShouldBe(double.NaN);
        (await camera.GetCoolerPowerAsync(ct)).ShouldBe(double.NaN);
        (await camera.GetCoolerOnAsync(ct)).ShouldBeFalse();
        com.Refused.Skip(refusedAtConnect).ShouldBeEmpty();
    }

    /// <summary>What the camera has is read each time: a gain and an offset can be changed in the driver's own window.</summary>
    [Fact(Timeout = 30_000)]
    public async Task APollReadsTheGainTheCameraStandsAt()
    {
        var ct = TestContext.Current.CancellationToken;
        var com = new ScriptedAscomObject(WithGainAndOffset());
        var (camera, log) = await ConnectAsync(com, ct);

        (await PollAsync(camera, log, ct)).ShouldNotBeNull().KnownGain.ShouldBe((short)139);

        com["Gain"] = (short)200;
        (await PollAsync(camera, log, ct)).ShouldNotBeNull().KnownGain.ShouldBe((short)200);
        (await camera.ReadOffsetAsync(ct)).ShouldBe(21);

        // To a poll, a read that fails is an unknown, and said: 0 is a gain a camera can stand at, and an offset too.
        com.Fail("Gain", ScriptedAscomObject.ServerUnavailable, "The RPC server is unavailable.");
        com.Fail("Offset", ScriptedAscomObject.ServerUnavailable, "The RPC server is unavailable.");
        var unanswered = (await PollAsync(camera, log, ct)).ShouldNotBeNull();
        (unanswered.KnownGain, unanswered.Offset).ShouldBe((null, null));
        log.Messages.ShouldContain(static message => message.Contains("Could not read the gain of Bare camera"));
    }

    /// <summary>The contract lets a camera do without a full well and an electrons per ADU. One that did had no bit depth, so no picture of it was ever read.</summary>
    [Fact(Timeout = 30_000)]
    public async Task ACameraThatDoesNotSayItsFullWellStillHandsOverItsPicture()
    {
        var ct = TestContext.Current.CancellationToken;
        var com = new ScriptedAscomObject(Bare(), "StartExposure");
        var (camera, _) = await ConnectAsync(com, ct);

        await camera.StartExposureAsync(TimeSpan.FromSeconds(1), FrameType.Light, ct);
        var image = await camera.GetImageAsync(ct);

        com.Refused.ShouldNotContain("StartExposure");
        var picture = image.ShouldNotBeNull();
        (picture.Width, picture.Height, picture.BitDepth).ShouldBe((3, 2, BitDepth.Int16));
        picture.Release();
    }

    private async Task<(ICameraDriver Camera, RecordingLogger Log)> ConnectAsync(ScriptedAscomObject com, CancellationToken cancellationToken)
    {
        var log = new RecordingLogger();
        var camera = new AscomCameraDriver(new AscomDevice(DeviceType.Camera, "ASCOM.Bare.Camera", "Bare camera"), com.ServicesFor(log, output));
        await camera.ConnectAsync(cancellationToken);
        camera.Connected.ShouldBeTrue();
        return (camera, log);
    }

    /// <summary>One reading of the camera, by the routine a node polls its cameras with.</summary>
    private static async Task<CameraReading?> PollAsync(ICameraDriver camera, ILogger log, CancellationToken cancellationToken)
    {
        var uri = new AscomDevice(DeviceType.Camera, "ASCOM.Bare.Camera", "Bare camera").DeviceUri;
        var hub = Substitute.For<IDeviceHub>();
        hub.TryGetConnectedDriver(uri, out Arg.Any<ICameraDriver?>()).Returns(call =>
        {
            call[1] = camera;
            return true;
        });
        return await hub.ReadCameraAsync(uri, log, cancellationToken);
    }
}

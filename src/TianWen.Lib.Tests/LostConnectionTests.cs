using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Alpaca;
using TianWen.Lib.Devices.Ascom;
using TianWen.Lib.Devices.Ascom.ComInterop;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Devices.Gemini;
using TianWen.Lib.Devices.QHYCCD;
using TianWen.Lib.Extensions;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A driver finds out that the connection to its device is gone (<see cref="IDeviceDriver.ConnectionLost"/>), stays connected, and fails what it is asked until a
/// connect opens the device again (<c>docs/architecture/driver-resilience.md</c>, "A connection that is gone"). A connect of a connected driver returned at once
/// whatever had become of the device, and until then some of them answered from memory: a slew had ended, a mount pointed where it was last seen.
/// </summary>
[Collection("Device")]
public class LostConnectionTests(ITestOutputHelper output)
{
    #region Mounts on a port

    private IMountDriver MountOn(string port)
        => new Mount(new FakeDevice(DeviceType.Mount, 1, new NameValueCollection { { "latitude", "48.2" }, { "longitude", "16.3" }, { "port", port } }),
            new FakeExternal(output, new FakeTimeProviderWrapper()).BuildServiceProvider()).Driver;

    private static void Unplug(IMountDriver mount)
    {
        switch (mount)
        {
            case FakeOnStepMountDriver { SerialDevice: { } port }:
                port.IsUnplugged = true;
                break;
            case FakeMeadeLX200ProtocolMountDriver { SerialDevice: { } port }:
                port.IsUnplugged = true;
                break;
            case FakeSkywatcherMountDriver { SerialConnection: FakeSkywatcherSerialDevice port }:
                port.IsUnplugged = true;
                break;
            case FakeSgpMountDriver { SerialDevice: { } port }:
                port.IsUnplugged = true;
                break;
            default:
                throw new ArgumentException($"{mount.GetType().Name} is not connected to a fake that can be unplugged", nameof(mount));
        }
    }

    /// <summary>What a run asks a mount all the time. Where a SkyGuider Pro points is its driver's own reckoning, which it is not asked for.</summary>
    private static (string What, Func<CancellationToken, ValueTask> AskAsync)[] ReadsOf(IMountDriver mount)
    {
        (string, Func<CancellationToken, ValueTask>)[] always =
        [
            ("whether it slews", async ct => await mount.IsSlewingAsync(ct)),
            ("whether it tracks", async ct => await mount.IsTrackingAsync(ct)),
        ];
        return mount is FakeSgpMountDriver ? always :
        [
            .. always,
            ("right ascension", async ct => await mount.GetRightAscensionAsync(ct)),
            ("declination", async ct => await mount.GetDeclinationAsync(ct)),
            ("hour angle", async ct => await mount.GetHourAngleAsync(ct)),
            ("side of pier", async ct => await mount.GetSideOfPierAsync(ct)),
        ];
    }

    [Theory(Timeout = 30_000)]
    [InlineData("LX200")]
    [InlineData("OnStep")]
    [InlineData("SkyWatcher")]
    [InlineData("SGP")]
    public async Task AMountThatIsUnpluggedAnswersNothingUntilItIsOpenedAgain(string port)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var mount = MountOn(port);
        await mount.ConnectAsync(ct);
        foreach (var (what, askAsync) in ReadsOf(mount))
        {
            await Should.NotThrowAsync(async () => await askAsync(ct), $"premise: a mount that is there says {what}");
        }

        Unplug(mount);

        foreach (var (what, askAsync) in ReadsOf(mount))
        {
            await Should.ThrowAsync<IOException>(async () => await askAsync(ct), what);
        }
        (mount.Connected, mount.ConnectionLost).ShouldBe((true, true));

        await mount.ConnectAsync(ct);

        (mount.Connected, mount.ConnectionLost).ShouldBe((true, false));
        foreach (var (what, askAsync) in ReadsOf(mount))
        {
            await Should.NotThrowAsync(async () => await askAsync(ct), what);
        }
    }

    [Theory(Timeout = 30_000)]
    [InlineData("LX200")]
    [InlineData("OnStep")]
    [InlineData("SkyWatcher")]
    [InlineData("SGP")]
    public async Task AMountThatIsGoneCanStillBeDisconnected(string port)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var mount = MountOn(port);
        await mount.ConnectAsync(ct);
        Unplug(mount);

        await Should.NotThrowAsync(async () => await mount.DisconnectAsync(ct));

        (mount.Connected, mount.ConnectionLost).ShouldBe((false, false));
    }

    /// <summary>
    /// One lost reply says nothing about the connection, and nothing about the slew either: a wait for its end used to take it for that, with the mount
    /// still on its way (#810).
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AnLX200ThatDoesNotSayWhetherItSlewsHasNotStopped()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var mount = MountOn("LX200");
        await mount.ConnectAsync(ct);
        var port = ((FakeMeadeLX200ProtocolMountDriver)mount).SerialDevice.ShouldNotBeNull();
        port.RepliesToLose = 1;

        await Should.ThrowAsync<IOException>(async () => await mount.IsSlewingAsync(ct));

        mount.ConnectionLost.ShouldBeFalse();
        (await mount.IsSlewingAsync(ct)).ShouldBeFalse("premise: asked again, it answers");
    }

    /// <summary>Where a SkyGuider Pro points, only its driver knows: a new connection used to send it back to the pole.</summary>
    [Fact(Timeout = 30_000)]
    public async Task ASkyGuiderProThatIsOpenedAgainPointsWhereItDid()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var mount = MountOn("SGP");
        await mount.ConnectAsync(ct);
        await mount.SyncRaDecAsync(5.5, 20.0, ct);
        Unplug(mount);

        await mount.ConnectAsync(ct);

        (await mount.GetDeclinationAsync(ct)).ShouldBe(20.0, 0.01);

        // One that somebody disconnected may have been turned to anywhere since.
        await mount.DisconnectAsync(ct);
        await mount.ConnectAsync(ct);
        (await mount.GetDeclinationAsync(ct)).ShouldBe(90.0, 0.01);
    }

    #endregion

    #region Focusers, wheels and panels on a port

    /// <summary>
    /// The cable between a computer and a device: every connect opens a connection of its own while it is plugged in, and none while it is not, nor while an
    /// earlier one is still open, which keeps the port's name.
    /// </summary>
    private sealed class Cable(Func<ISerialConnection> device)
    {
        private bool _pluggedIn = true;

        public List<UnpluggableConnection> Connections { get; } = [];

        public ValueTask<ISerialConnection?> OpenAsync()
        {
            if (!_pluggedIn)
            {
                return ValueTask.FromException<ISerialConnection?>(new IOException("There is no serial port COM9."));
            }
            if (Connections.Exists(static earlier => earlier.IsOpen))
            {
                return ValueTask.FromException<ISerialConnection?>(new IOException("COM9 is in use."));
            }
            var connection = new UnpluggableConnection(device());
            Connections.Add(connection);
            return ValueTask.FromResult<ISerialConnection?>(connection);
        }

        public void Pull()
        {
            _pluggedIn = false;
            Connections[^1].Unplug();
        }

        public void PlugIn() => _pluggedIn = true;
    }

    private sealed record QhyOnACable(Uri DeviceUri, Cable Cable) : QHYDevice(DeviceUri)
    {
        public override ValueTask<ISerialConnection?> ConnectSerialDeviceAsync(
            IExternal external, ILogger logger, ITimeProvider timeProvider, int baud = 9600, Encoding? encoding = null, CancellationToken cancellationToken = default)
            => Cable.OpenAsync();
    }

    private sealed record GeminiFocuserOnACable(Uri DeviceUri, Cable Cable) : GeminiFocuserDevice(DeviceUri)
    {
        public override ValueTask<ISerialConnection?> ConnectSerialDeviceAsync(
            IExternal external, ILogger logger, ITimeProvider timeProvider, int baud = GeminiFocuserProtocol.Baud, Encoding? encoding = null, CancellationToken cancellationToken = default)
            => Cable.OpenAsync();
    }

    private sealed record GeminiPanelOnACable(Uri DeviceUri, Cable Cable) : GeminiDevice(DeviceUri)
    {
        public override ValueTask<ISerialConnection?> ConnectSerialDeviceAsync(
            IExternal external, ILogger logger, ITimeProvider timeProvider, int baud = GeminiFlatPanelProtocol.Baud, Encoding? encoding = null, CancellationToken cancellationToken = default)
            => Cable.OpenAsync();
    }

    private (IDeviceDriver Driver, Cable Cable, Func<CancellationToken, ValueTask> AskAsync) OnACable(string which)
    {
        var cable = new Cable(which switch
        {
            "QHY focuser" => static () => new FakeQfocSerialDevice(),
            "QHY wheel" => static () => new FakeCfw3SerialDevice(),
            "Gemini focuser" => static () => new FakeGeminiFocuserSerialDevice(),
            "Gemini panel" => static () => new FakeGeminiFlatPanelSerialDevice(),
            _ => throw new ArgumentOutOfRangeException(nameof(which), which, "No such device here"),
        });
        DeviceBase device = which switch
        {
            "QHY focuser" => new QhyOnACable(new("focuser://QHYDevice/QFOC_COM9?port=serial:COM9#QFOC"), cable),
            "QHY wheel" => new QhyOnACable(new("filterwheel://QHYDevice/QHYCFW3_COM9?port=serial:COM9#QHYCFW3"), cable),
            "Gemini focuser" => new GeminiFocuserOnACable(new("focuser://GeminiFocuserDevice/GeminiFocuser_COM9?port=serial:COM9#Gemini Focuser Pro"), cable),
            _ => new GeminiPanelOnACable(new("covercalibrator://GeminiDevice/Gemini_COM9?port=serial:COM9#Gemini FlatPanel Lite"), cable),
        };
        var services = new FakeExternal(output, new FakeTimeProviderWrapper()).BuildServiceProvider();
        device.TryInstantiateDriver<IDeviceDriver>(services, out var driver).ShouldBeTrue();
        return driver switch
        {
            IFocuserDriver focuser => (driver, cable, async ct => await focuser.GetIsMovingAsync(ct)),
            IFilterWheelDriver wheel => (driver, cable, async ct => await wheel.GetPositionAsync(ct)),
            ICoverDriver panel => (driver, cable, async ct => await panel.GetBrightnessAsync(ct)),
            _ => throw new ArgumentOutOfRangeException(nameof(which), which, "Nothing to ask it"),
        };
    }

    [Theory(Timeout = 30_000)]
    [InlineData("QHY focuser")]
    [InlineData("QHY wheel")]
    [InlineData("Gemini focuser")]
    [InlineData("Gemini panel")]
    public async Task ADeviceThatIsUnpluggedIsOpenedOnceItIsBack(string which)
    {
        var ct = TestContext.Current.CancellationToken;
        var (driver, cable, askAsync) = OnACable(which);
        await using var disposal = driver;
        await driver.ConnectAsync(ct);
        await askAsync(ct);

        cable.Pull();
        await Should.ThrowAsync<IOException>(async () => await askAsync(ct));
        (driver.Connected, driver.ConnectionLost).ShouldBe((true, true));

        // Still away: the try fails, and what is asked goes on failing. It used to answer from nothing: "not moving", no light.
        await Should.ThrowAsync<Exception>(async () => await driver.ConnectAsync(ct));
        (driver.Connected, driver.ConnectionLost).ShouldBe((true, true));
        await Should.ThrowAsync<IOException>(async () => await askAsync(ct));

        cable.PlugIn();
        await driver.ConnectAsync(ct);

        (driver.Connected, driver.ConnectionLost).ShouldBe((true, false));
        await askAsync(ct);
        cable.Connections.Select(static connection => connection.Closes > 0)
            .ShouldBe([true, false], "the dead connection keeps the port's name until it is closed");
    }

    [Theory(Timeout = 30_000)]
    [InlineData("QHY focuser")]
    [InlineData("QHY wheel")]
    [InlineData("Gemini focuser")]
    [InlineData("Gemini panel")]
    public async Task ADeviceThatIsGoneCanStillBeDisconnected(string which)
    {
        var ct = TestContext.Current.CancellationToken;
        var (driver, cable, askAsync) = OnACable(which);
        await using var disposal = driver;
        await driver.ConnectAsync(ct);
        cable.Pull();

        await Should.NotThrowAsync(async () => await driver.DisconnectAsync(ct));

        (driver.Connected, driver.ConnectionLost).ShouldBe((false, false));
        await Should.NotThrowAsync(async () => await askAsync(ct), "one that is not connected answers as such");
        cable.Connections[0].Closes.ShouldBeGreaterThan(0);
    }

    /// <summary>
    /// A port that is open here is handed out again, since it opens only once. One whose device is gone was handed out like any other, and nothing went through it.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task APortWhoseDeviceIsGoneIsOpenedAnewAndNotHandedOutAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var services = new ServiceCollection().AddLogging().AddExternal().BuildServiceProvider();
        var external = services.GetRequiredService<IExternal>().ShouldBeOfType<External>();
        var cable = new Cable(static () => new FakeQfocSerialDevice());
        ValueTask<ISerialConnection> OpenAsync() => external.HandOutOrOpenAsync("serial:COM9", async _ => (await cable.OpenAsync()).ShouldNotBeNull(), ct);

        var first = await OpenAsync();
        (await OpenAsync()).ShouldBeSameAs(first);
        cable.Pull();
        cable.PlugIn();

        var second = await OpenAsync();

        second.ShouldNotBeSameAs(first);
        second.CanExchange.ShouldBeTrue();
        cable.Connections.Count.ShouldBe(2);
    }

    /// <summary>
    /// A device that is back on another port has another address, and the hub builds it a new driver. The old one is let go of first: what it still holds, the port
    /// here or an SDK's one handle, is in the new one's way.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task ADeviceThatIsBackAtAnotherAddressIsLetGoOfBeforeItIsOpenedThere()
    {
        var ct = TestContext.Current.CancellationToken;
        var cable = new Cable(static () => new FakeQfocSerialDevice());
        var hub = new FakeExternal(output, new FakeTimeProviderWrapper()).BuildServiceProvider().GetRequiredService<IDeviceHub>();
        var gone = await hub.ConnectAsync(new QhyOnACable(new("focuser://QHYDevice/QFOC_COM9?port=serial:COM9#QFOC"), cable), ct);
        cable.Pull();
        cable.PlugIn();
        gone.ConnectionLost.ShouldBeTrue("premise");

        var back = await hub.ConnectAsync(new QhyOnACable(new("focuser://QHYDevice/QFOC_COM9?port=serial:COM10#QFOC"), cable), ct);

        back.ShouldNotBeSameAs(gone);
        (back.Connected, back.ConnectionLost).ShouldBe((true, false));
        gone.Connected.ShouldBeFalse();
    }

    #endregion

    #region Native cameras

    [Fact(Timeout = 30_000)]
    public async Task ANativeCameraThatWasUnpluggedIsOpenedAgainWithTheSettingsItsOwnerLeftItAt()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output);
        await using var disposal = camera;
        (camera.BinX, camera.NumX, camera.NumY) = (2, 40, 30);
        await camera.StartExposureAsync(TimeSpan.FromSeconds(1), cancellationToken: ct);
        (await camera.GetCameraStateAsync(ct)).ShouldBe(CameraState.Idle, "premise: the picture is there, and nobody has fetched it");
        (await camera.GetImageReadyAsync(ct)).ShouldBeTrue();

        state.IsUnplugged = true;
        await Should.ThrowAsync<IOException>(async () => await camera.GetCCDTemperatureAsync(ct));
        (camera.Connected, camera.ConnectionLost).ShouldBe((true, true));
        await Should.ThrowAsync<IOException>(async () => await camera.GetCameraStateAsync(ct), "the state it was last in is no sign of life");
        await Should.ThrowAsync<IOException>(async () => await camera.GetImageReadyAsync(ct));

        await Should.ThrowAsync<InvalidOperationException>(async () => await camera.ConnectAsync(ct));
        (camera.Connected, camera.ConnectionLost).ShouldBe((true, true));
        await Should.ThrowAsync<IOException>(async () => await camera.GetGainAsync(ct), "no gain is what a camera answers that nobody connected");

        state.IsUnplugged = false;
        state.ForgetSettings();
        await camera.ConnectAsync(ct);

        (camera.Connected, camera.ConnectionLost).ShouldBe((true, false));
        (camera.BinX, camera.NumX, camera.NumY).ShouldBe((2, 40, 30), "its owner knows nothing of the new start");
        (await camera.GetImageReadyAsync(ct)).ShouldBeFalse("the picture went with the old handle");
        await camera.StartExposureAsync(TimeSpan.FromSeconds(1), cancellationToken: ct);
        (state.Width, state.Height, state.Bin).ShouldBe((40, 30, 2));
        state.OpenHandles.ShouldBe(1);
        (state.CallsWhileClosed, state.CallsOnAStaleHandle).ShouldBe((0, 0));
    }

    /// <summary>
    /// A native camera is asked for its state only while it exposes, so one that goes in between says that it is idle, from memory. Its next exposure finds it out.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AnIdleNativeCameraThatIsGoneIsFoundOutAtItsNextExposure()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output);
        await using var disposal = camera;
        state.IsUnplugged = true;
        (await camera.GetCameraStateAsync(ct)).ShouldBe(CameraState.Idle, "premise");

        await Should.ThrowAsync<InvalidOperationException>(async () => await camera.StartExposureAsync(TimeSpan.FromSeconds(1), cancellationToken: ct));

        camera.ConnectionLost.ShouldBeTrue();
        await Should.ThrowAsync<IOException>(async () => await camera.GetCameraStateAsync(ct));

        state.IsUnplugged = false;
        await camera.ConnectAsync(ct);
        (await camera.GetCameraStateAsync(ct)).ShouldBe(CameraState.Idle, "an exposure that failed to start left it in error, for good");
    }

    /// <summary>One SDK answers whatever it is asked with what became of the camera; another only refuses, and says it of the exposure.</summary>
    [Theory(Timeout = 30_000)]
    [InlineData(CMOSErrorCode.CameraRemoved)]
    [InlineData(CMOSErrorCode.GeneralError)]
    public async Task ANativeCameraThatIsGoneIsFoundOutHoweverItsSdkRefuses(CMOSErrorCode answer)
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output);
        await using var disposal = camera;
        (state.IsUnplugged, state.AnswerWhenUnplugged) = (true, answer);

        await Should.ThrowAsync<IOException>(async () => await camera.GetCCDTemperatureAsync(ct));

        camera.ConnectionLost.ShouldBeTrue();
    }

    /// <summary>A refusal with any other reason says nothing about the connection.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AControlThatIsRefusedLeavesTheCameraWhereItIs()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output);
        await using var disposal = camera;
        state.Controls.TryRemove(CMOSControlType.TemperatureDeci, out _).ShouldBeTrue();

        await Should.ThrowAsync<IOException>(async () => await camera.GetCCDTemperatureAsync(ct));

        camera.ConnectionLost.ShouldBeFalse();
        await camera.ConnectAsync(ct);
        state.Opens.ShouldBe(1, "a connect of a camera that is there does nothing");
    }

    #endregion

    #region Alpaca

    private const int AlpacaNotConnected = 0x407;

    [Fact(Timeout = 30_000)]
    public async Task AnAlpacaDeviceWhoseServerWasStartedAgainIsConnectedAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = new StubAlpacaServer { ["ismoving"] = "false" };
        server.DeviceOf(DeviceType.Focuser).TryInstantiateDriver<IFocuserDriver>(new FakeExternal(output).BuildServiceProvider(), out var focuser).ShouldBeTrue();
        await using var driver = focuser.ShouldNotBeNull();
        await driver.ConnectAsync(ct);
        (await driver.GetIsMovingAsync(ct)).ShouldBeFalse();

        server.Refuse("ismoving", AlpacaNotConnected, "The focuser is not connected");
        await Should.ThrowAsync<AlpacaException>(async () => await driver.GetIsMovingAsync(ct));
        (driver.Connected, driver.ConnectionLost).ShouldBe((true, true));

        server.Accept("ismoving");
        await driver.ConnectAsync(ct);

        driver.ConnectionLost.ShouldBeFalse();
        server.SentTo("connected").Select(static form => form.Split('&')[^1]).ShouldBe(["Connected=true", "Connected=true"],
            "a device that says so by mistake is not stopped in what it does by a disconnect");
    }

    /// <summary>A server that cannot be reached may be there again in a moment, and its device was never lost.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AnAlpacaServerThatDoesNotAnswerHasNotLostItsDevice()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = new StubAlpacaServer { ["ismoving"] = "false" };
        server.DeviceOf(DeviceType.Focuser).TryInstantiateDriver<IFocuserDriver>(new FakeExternal(output).BuildServiceProvider(), out var focuser).ShouldBeTrue();
        await using var driver = focuser.ShouldNotBeNull();
        await driver.ConnectAsync(ct);

        server.Unreachable = true;
        await Should.ThrowAsync<System.Net.Http.HttpRequestException>(async () => await driver.GetIsMovingAsync(ct));

        driver.ConnectionLost.ShouldBeFalse();
        server.Unreachable = false;
    }

    #endregion

    #region ASCOM

    private const int AscomNotConnected = unchecked((int)0x80040407);

    [SupportedOSPlatform("windows")]
    private static ScriptedAscomObject AscomFocuser() => new ScriptedAscomObject(new Dictionary<string, object>
    {
        ["Connected"] = false,
        ["Name"] = "Scripted focuser",
        ["InterfaceVersion"] = (short)3,
        ["Absolute"] = true,
        ["TempCompAvailable"] = false,
        ["MaxIncrement"] = 10_000,
        ["MaxStep"] = 50_000,
        ["StepSize"] = 1.2,
        ["IsMoving"] = false,
        ["Position"] = 25_000,
        ["TempComp"] = false,
        ["Temperature"] = 7.5,
    });

    /// <summary>A driver over the COM objects handed out, one after the other: each is made by one start of the driver's program.</summary>
    [SupportedOSPlatform("windows")]
    private IFocuserDriver AscomFocuserOver(params ScriptedAscomObject[] objects)
    {
        var next = 0;
        var external = new FakeExternal(output);
        var services = new ServiceCollection()
            .AddSingleton<IExternal>(external)
            .AddSingleton<ITimeProvider>(external.TimeProvider)
            .AddSingleton<DispatchTransportStandIn>(_ => objects[next++])
            .AddLogging()
            .BuildServiceProvider();
        return new AscomFocuserDriver(new AscomDevice(DeviceType.Focuser, "Scripted.Focuser", "Scripted focuser"), services);
    }

    [Fact(Timeout = 30_000)]
    [SupportedOSPlatform("windows")]
    public async Task AnAscomDriverThatSaysItIsNotConnectedIsConnectedAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var com = AscomFocuser();
        await using var driver = AscomFocuserOver(com);
        await driver.ConnectAsync(ct);
        (await driver.GetPositionAsync(ct)).ShouldBe(25_000);

        com["Connected"] = false;
        com.Fail("Position", AscomNotConnected, "The focuser is not connected");
        await Should.ThrowAsync<IOException>(async () => await driver.GetPositionAsync(ct));
        (driver.Connected, driver.ConnectionLost).ShouldBe((true, true));

        com.Recover("Position");
        await driver.ConnectAsync(ct);

        driver.ConnectionLost.ShouldBeFalse();
        ((bool)com["Connected"]).ShouldBeTrue();
        (await driver.GetPositionAsync(ct)).ShouldBe(25_000);
    }

    /// <summary>One that failed and says that it is connected is: whatever its error, it is not closed and opened under what it does.</summary>
    [Fact(Timeout = 30_000)]
    [SupportedOSPlatform("windows")]
    public async Task AnAscomDriverThatFailsAndSaysItIsConnectedIsLeftAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        var com = AscomFocuser();
        await using var driver = AscomFocuserOver(com);
        await driver.ConnectAsync(ct);

        com.Fail("Position", AscomNotConnected, "The focuser is not connected");
        await Should.ThrowAsync<IOException>(async () => await driver.GetPositionAsync(ct));

        driver.ConnectionLost.ShouldBeFalse();
    }

    /// <summary>
    /// An ASCOM driver is often a program of its own. Once that has ended, every call on the object it made fails, a new Connected=true no less, and only a new
    /// object starts it again.
    /// </summary>
    [Fact(Timeout = 30_000)]
    [SupportedOSPlatform("windows")]
    public async Task AnAscomDriverWhoseProgramHasEndedIsStartedAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ended, started) = (AscomFocuser(), AscomFocuser());
        started["Position"] = 24_000;
        await using var driver = AscomFocuserOver(ended, started);
        await driver.ConnectAsync(ct);

        ended.ProgramEnded = true;
        await Should.ThrowAsync<IOException>(async () => await driver.GetPositionAsync(ct));
        (driver.Connected, driver.ConnectionLost).ShouldBe((true, true));

        await driver.ConnectAsync(ct);

        driver.ConnectionLost.ShouldBeFalse();
        (await driver.GetPositionAsync(ct)).ShouldBe(24_000);
    }

    #endregion
}

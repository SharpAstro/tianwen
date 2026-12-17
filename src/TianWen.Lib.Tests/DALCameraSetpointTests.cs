using System;
using System.Threading.Tasks;
using Shouldly;
using TianWen.DAL;
using TianWen.Lib.Devices;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A native camera's cooling setpoint (#426): taken to the nearest whole degree, or refused with the reason. A setpoint the camera
/// could not take was dropped without a word, so its caller believed the camera was cooling.
/// </summary>
[Collection("Devices")]
public class DALCameraSetpointTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(-10, -10)]
    [InlineData(-9.5, -10)]
    [InlineData(-9.4, -9)]
    [InlineData(-9.9, -10)]
    [InlineData(0.6, 1)]
    [InlineData(-0.6, -1)]
    [InlineData(12.5, 13)]
    [InlineData(30, 30)]
    [InlineData(-40, -40)]
    public async Task ASetpointIsTakenToTheNearestDegree(double asked, int taken)
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output);

        await camera.SetSetCCDTemperatureAsync(asked, ct);

        state.Controls[CMOSControlType.TargetTemperature].ShouldBe(taken);
        (await camera.GetSetCCDTemperatureAsync(ct)).ShouldBe(taken);
    }

    [Theory]
    [InlineData(31, "takes a setpoint from -40 to 30 °C, not 31 °C")]
    [InlineData(30.2, "takes a setpoint from -40 to 30 °C, not 30.2 °C")]
    [InlineData(-41, "takes a setpoint from -40 to 30 °C, not -41 °C")]
    [InlineData(double.NaN, "A setpoint must be a temperature")]
    public async Task ASetpointTheCameraDoesNotTakeIsRefusedAndTheOldOneStays(double asked, string reason)
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output);
        camera.SetpointRangeC.ShouldBe((-40d, 30d));
        await camera.SetSetCCDTemperatureAsync(-10, ct);

        Should.Throw<ArgumentOutOfRangeException>(() => camera.SetSetCCDTemperatureAsync(asked, ct)).Message.ShouldContain(reason);

        state.Controls[CMOSControlType.TargetTemperature].ShouldBe(-10);
    }

    [Fact]
    public async Task ASetThatTheSdkFailsIsThrownWithItsCode()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output);
        state.TargetTemperatureAnswer = CMOSErrorCode.CameraRemoved;

        Should.Throw<Exception>(() => camera.SetSetCCDTemperatureAsync(-10, ct)).Message.ShouldContain(nameof(CMOSErrorCode.CameraRemoved));
    }

    /// <summary>An SDK that names no range has the last word itself: the setpoint is given to it, where it used to be dropped.</summary>
    [Fact]
    public async Task WithNoRangeNamedTheSetpointIsTheSdksToJudge()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output, beforeConnect: static s => s.TargetTemperatureRange = null);
        camera.SetpointRangeC.ShouldBeNull();

        await camera.SetSetCCDTemperatureAsync(-10, ct);

        state.Controls[CMOSControlType.TargetTemperature].ShouldBe(-10);
    }

    [Fact]
    public async Task ADisconnectedCameraSaysSo()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, _, _) = await ScriptedDalCamera.ConnectAsync(output);
        await camera.DisconnectAsync(ct);

        Should.Throw<Exception>(() => camera.SetSetCCDTemperatureAsync(-10, ct)).ShouldNotBeOfType<ArgumentOutOfRangeException>();
    }
}

using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Extensions;

namespace TianWen.Hosting.Dto.NinaV2;

/// <summary>
/// Camera info DTO matching ninaAPI v2 <c>/v2/api/equipment/camera/info</c> response shape.
/// </summary>
public sealed class NinaCameraInfoDto
{
    public required bool Connected { get; init; }
    public required string Name { get; init; }
    public required double Temperature { get; init; }
    public required double TargetTemperature { get; init; }
    public required double CoolerPower { get; init; }
    public required bool CoolerOn { get; init; }
    public required bool IsExposing { get; init; }
    public required bool CanSetTemperature { get; init; }
    public required int BinX { get; init; }
    public required int BinY { get; init; }
    public required short Gain { get; init; }
    public required int Offset { get; init; }

    /// <summary>What the camera says of itself. A read it does not answer is shown as unknown and logged, so it costs its field and not the whole answer.</summary>
    public static async Task<NinaCameraInfoDto> FromDriverAsync(ICameraDriver driver, CancellationToken ct)
    {
        var logger = driver.Logger;
        var state = await logger.CatchAsync(driver.GetCameraStateAsync, ct, CameraState.Error);
        return new NinaCameraInfoDto
        {
            Connected = driver.Connected,
            Name = driver.Name,
            // A driver that cannot report a value (or reports it as unknown) yields NaN, which JSON
            // cannot express -- see JsonNumber. This 500'd /v2/api/equipment/camera/info for any
            // camera without a temperature sensor, and for every disconnected camera.
            Temperature = JsonNumber.ForWire(await logger.CatchAsyncIf(driver.CanGetCCDTemperature, driver.GetCCDTemperatureAsync, ct, double.NaN)),
            TargetTemperature = JsonNumber.ForWire(await logger.CatchAsyncIf(driver.CanSetCCDTemperature, driver.GetSetCCDTemperatureAsync, ct, double.NaN)),
            CoolerPower = JsonNumber.ForWire(await logger.CatchAsyncIf(driver.CanGetCoolerPower, driver.GetCoolerPowerAsync, ct)),
            CoolerOn = await logger.CatchAsyncIf(driver.CanGetCoolerOn, driver.GetCoolerOnAsync, ct),
            IsExposing = state == CameraState.Exposing,
            CanSetTemperature = driver.CanSetCCDTemperature,
            BinX = driver.BinX,
            BinY = driver.BinY,
            // -1 is N.I.N.A.'s own answer for a camera that has none, or cannot say.
            Gain = (short)(await driver.TryReadGainAsync(ct) ?? -1),
            Offset = await driver.TryReadOffsetAsync(ct) ?? -1,
        };
    }

    public static NinaCameraInfoDto Disconnected { get; } = new NinaCameraInfoDto
    {
        // "unknown", encoded per the wire policy (0 today, NaN if the contract ever carries it).
        Connected = false, Name = "", Temperature = JsonNumber.Unknown, TargetTemperature = JsonNumber.Unknown,
        CoolerPower = 0, CoolerOn = false, IsExposing = false, CanSetTemperature = false,
        BinX = 1, BinY = 1, Gain = 0, Offset = 0,
    };
}

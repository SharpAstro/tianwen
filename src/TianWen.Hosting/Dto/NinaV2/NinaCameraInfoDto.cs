using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;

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

    public static async Task<NinaCameraInfoDto> FromDriverAsync(ICameraDriver driver, CancellationToken ct)
    {
        var state = await driver.GetCameraStateAsync(ct);
        return new NinaCameraInfoDto
        {
            Connected = driver.Connected,
            Name = driver.Name,
            // A driver that cannot report a value (or reports it as unknown) yields NaN, which JSON
            // cannot express -- see JsonNumber. This 500'd /v2/api/equipment/camera/info for any
            // camera without a temperature sensor, and for every disconnected camera.
            Temperature = JsonNumber.ForWire(driver.CanGetCCDTemperature ? await driver.GetCCDTemperatureAsync(ct) : double.NaN),
            TargetTemperature = JsonNumber.ForWire(driver.CanSetCCDTemperature ? await driver.GetSetCCDTemperatureAsync(ct) : double.NaN),
            CoolerPower = JsonNumber.ForWire(driver.CanGetCoolerPower ? await driver.GetCoolerPowerAsync(ct) : 0),
            CoolerOn = driver.CanGetCoolerOn && await driver.GetCoolerOnAsync(ct),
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

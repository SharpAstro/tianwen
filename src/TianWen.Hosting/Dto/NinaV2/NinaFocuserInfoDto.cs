using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Extensions;

namespace TianWen.Hosting.Dto.NinaV2;

/// <summary>
/// Focuser info DTO matching ninaAPI v2 <c>/v2/api/equipment/focuser/info</c> response shape.
/// </summary>
public sealed class NinaFocuserInfoDto
{
    public required bool Connected { get; init; }
    public required string Name { get; init; }
    public required int Position { get; init; }
    public required bool IsMoving { get; init; }
    public required double Temperature { get; init; }
    public required bool TempCompAvailable { get; init; }

    /// <summary>What the focuser says of itself. A read it does not answer is logged and costs its field, not the whole answer: it is shown as unknown (a position as -1), and a focuser that does not say is taken to be moving.</summary>
    public static async Task<NinaFocuserInfoDto> FromDriverAsync(IFocuserDriver driver, CancellationToken ct)
    {
        return new NinaFocuserInfoDto
        {
            Connected = driver.Connected,
            Name = driver.Name,
            Position = await driver.Logger.CatchAsync(driver.GetPositionAsync, ct, -1),
            IsMoving = await driver.Logger.CatchAsync(driver.GetIsMovingAsync, ct, true),
            // NaN on a focuser with no temperature probe (see JsonNumber).
            Temperature = JsonNumber.ForWire(await driver.Logger.CatchAsync(driver.GetTemperatureAsync, ct, double.NaN)),
            TempCompAvailable = driver.TempCompAvailable,
        };
    }

    public static NinaFocuserInfoDto Disconnected { get; } = new NinaFocuserInfoDto
    {
        Connected = false, Name = "", Position = 0, IsMoving = false,
        Temperature = JsonNumber.Unknown, TempCompAvailable = false,
    };
}

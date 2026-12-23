using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Extensions;
using TianWen.Lib.Sequencing;

namespace TianWen.Hosting.Dto.NinaV2;

/// <summary>
/// Mount info DTO matching ninaAPI v2 <c>/v2/api/equipment/mount/info</c> response shape.
/// </summary>
public sealed class NinaMountInfoDto
{
    public required bool Connected { get; init; }
    public required string Name { get; init; }
    public required double RightAscension { get; init; }
    public required double Declination { get; init; }
    public required string SideOfPier { get; init; }
    public required bool Tracking { get; init; }
    public required string TrackingMode { get; init; }
    public required bool Slewing { get; init; }
    public required bool AtPark { get; init; }
    public required bool AtHome { get; init; }

    /// <summary>What the mount says of itself. A read it does not answer is logged and costs its field, not the whole answer: it is shown as unknown, and a mount that does not say is never reported as parked or at home.</summary>
    public static async Task<NinaMountInfoDto> FromDriverAsync(IMountDriver driver, MountState polledState, CancellationToken ct)
    {
        return new NinaMountInfoDto
        {
            Connected = driver.Connected,
            Name = driver.Name,
            // All-NaN before the first poll (see JsonNumber).
            RightAscension = JsonNumber.ForWire(polledState.RightAscension),
            Declination = JsonNumber.ForWire(polledState.Declination),
            SideOfPier = polledState.PierSide.ToString(),
            Tracking = polledState.IsTracking,
            TrackingMode = (await driver.Logger.CatchAsync(driver.GetTrackingSpeedAsync, ct, TrackingSpeed.None)).ToString(),
            Slewing = polledState.IsSlewing,
            AtPark = await driver.Logger.CatchAsync(driver.AtParkAsync, ct),
            AtHome = await driver.Logger.CatchAsync(driver.AtHomeAsync, ct),
        };
    }

    public static NinaMountInfoDto Disconnected { get; } = new NinaMountInfoDto
    {
        Connected = false, Name = "", RightAscension = 0, Declination = 0,
        SideOfPier = "Unknown", Tracking = false, TrackingMode = "None",
        Slewing = false, AtPark = false, AtHome = false,
    };
}

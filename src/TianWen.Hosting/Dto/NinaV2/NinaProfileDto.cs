using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Extensions;
using TianWen.Lib.Sequencing;

namespace TianWen.Hosting.Dto.NinaV2;

/// <summary>
/// Active profile DTO matching ninaAPI v2 <c>/v2/api/profile/show?active=true</c>.
/// Only includes fields that TNS actually reads.
/// </summary>
public sealed class NinaProfileDto
{
    public required NinaAstrometrySettingsDto AstrometrySettings { get; init; }

    public static async Task<NinaProfileDto> FromSessionAsync(ISession session, CancellationToken ct)
    {
        var mount = session.Setup.Mount.Driver;
        double latitude = 0, longitude = 0, elevation = 0;
        if (mount.Connected)
        {
            // NaN from a mount that keeps no site or does not answer for it, which JSON cannot express (see JsonNumber).
            latitude = JsonNumber.ForWire(await mount.Logger.CatchAsync(mount.GetSiteLatitudeAsync, ct, double.NaN));
            longitude = JsonNumber.ForWire(await mount.Logger.CatchAsync(mount.GetSiteLongitudeAsync, ct, double.NaN));
            elevation = JsonNumber.ForWire(await mount.Logger.CatchAsync(mount.GetSiteElevationAsync, ct, double.NaN));
        }

        return new NinaProfileDto
        {
            AstrometrySettings = new NinaAstrometrySettingsDto
            {
                Latitude = latitude,
                Longitude = longitude,
                Elevation = elevation,
            },
        };
    }
}

public sealed class NinaAstrometrySettingsDto
{
    public required double Latitude { get; init; }
    public required double Longitude { get; init; }
    public required double Elevation { get; init; }
}

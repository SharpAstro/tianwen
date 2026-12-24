using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry.Focus;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Sequencing;

public record OTA(
    string Name,
    int FocalLength,
    Camera Camera,
    Cover? Cover,
    Focuser? Focuser,
    FocusDirection FocusDirection,
    FilterWheel? FilterWheel,
    Switch? Switches,
    int? Aperture = null,
    OpticalDesign OpticalDesign = OpticalDesign.Unknown
    ) : IAsyncDisposable
{
    /// <summary>
    /// Every device URI on this OTA. Walks the same slots as <see cref="DisposeAsync"/> -- see
    /// <see cref="Setup.DeviceUris"/> for why the two are kept adjacent.
    /// </summary>
    public IEnumerable<Uri> DeviceUris() => Devices().Select(static it => it.Device.DeviceUri);

    /// <summary>Every device on this telescope, and the driver that drives it, as <see cref="DeviceUris"/> walks them.</summary>
    internal IEnumerable<(DeviceBase Device, IDeviceDriver Driver)> Devices()
    {
        yield return (Camera.Device, Camera.Driver);

        if (Cover is { } cover)
        {
            yield return (cover.Device, cover.Driver);
        }

        if (Focuser is { } focuser)
        {
            yield return (focuser.Device, focuser.Driver);
        }

        if (FilterWheel is { } filterWheel)
        {
            yield return (filterWheel.Device, filterWheel.Driver);
        }

        if (Switches is { } switches)
        {
            yield return (switches.Device, switches.Driver);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Camera.DisposeAsync();
        if (Cover is { } cover)
        {
            await cover.DisposeAsync();
        }

        if (Focuser is { } focuser)
        {
            await focuser.DisposeAsync();
        }

        if (FilterWheel is { } filterWheel)
        {
            await filterWheel.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }
}
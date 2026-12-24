using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Sequencing;

/// <summary>
/// Equipment bundle bound to a <see cref="Session"/>: one mount, one guider, one or more
/// OTAs, and optional weather.
///
/// <para><b>Single-mount / multi-OTA invariant.</b> <see cref="Telescopes"/> is plural
/// for dual- / triple-saddle rigs (e.g. a side-by-side + piggyback setup). All OTAs
/// ride the same <see cref="Mount"/> at all times, so they share pointing and therefore
/// share the current target. The session never images two OTAs on two different targets
/// simultaneously: it can't, there is only one mount. What multi-OTA does give us is
/// parallel capture (each OTA has its own camera, filter wheel, and focuser) and
/// per-OTA focus / filter / baseline state. Any future "branch" or "re-order" logic in
/// the observation loop must operate on the whole OTA set as a unit.</para>
/// </summary>
public record Setup(
    Mount Mount,
    Guider Guider,
    GuiderSetup GuiderSetup,
    ImmutableArray<OTA> Telescopes,
    Weather? Weather = null,

    /// <summary>
    /// This rig's mechanical limits, projected from the profile by <c>SessionFactory</c>. Null means
    /// never configured, which <see cref="MountLimitConfiguration"/>'s defaults answer as disabled.
    /// </summary>
    /// <remarks>
    /// The profile stays the source of truth (see <see cref="TianWen.Lib.Devices.ProfileData"/>);
    /// this is the run's projection of it, which is why it rides on <see cref="Setup"/> -- the
    /// record that already answers "what hardware am I driving" -- rather than on the per-run
    /// <see cref="SessionConfiguration"/>.
    /// </remarks>
    MountLimitConfiguration? MountLimits = null,

    /// <summary>
    /// The profile's site, projected by <c>SessionFactory</c> like <see cref="MountLimits"/>; null when the
    /// profile stores none. A run whose request names no site reconciles its mount with this at
    /// initialisation, under <see cref="SiteTieBreaker"/> (#798).
    /// </summary>
    SiteCoordinates? ProfileSite = null,

    /// <summary>Which side wins when the mount and <see cref="ProfileSite"/> both have a site and differ.</summary>
    SiteTieBreaker SiteTieBreaker = SiteTieBreaker.Mount
) : IAsyncDisposable
{
    /// <summary>
    /// Every device URI this setup drives, in no particular order and possibly with duplicates (the same
    /// physical camera can fill both an OTA slot and the OAG guide-camera slot).
    /// <para>
    /// This is what a run claims from <see cref="TianWen.Lib.Devices.IDeviceHub"/> so nothing else can
    /// disconnect or command its hardware mid-night -- see
    /// <see cref="TianWen.Lib.Devices.DeviceLeaseSet.Acquire"/>, which de-duplicates. Kept beside
    /// <see cref="DisposeAsync"/> deliberately: the two must walk the same set, so a device added to one
    /// and forgotten in the other is visible in a single screenful.
    /// </para>
    /// </summary>
    public IEnumerable<Uri> DeviceUris() => Devices().Select(static it => it.Device.DeviceUri);

    /// <summary>Every device this setup drives, and the driver that drives it, as <see cref="DeviceUris"/> walks them.</summary>
    internal IEnumerable<(DeviceBase Device, IDeviceDriver Driver)> Devices()
    {
        yield return (Mount.Device, Mount.Driver);
        yield return (Guider.Device, Guider.Driver);

        if (GuiderSetup.Camera is { } guideCamera)
        {
            yield return (guideCamera.Device, guideCamera.Driver);
        }

        if (GuiderSetup.Focuser is { } guideFocuser)
        {
            yield return (guideFocuser.Device, guideFocuser.Driver);
        }

        foreach (var telescope in Telescopes)
        {
            foreach (var device in telescope.Devices())
            {
                yield return device;
            }
        }

        if (Weather is { } weather)
        {
            yield return (weather.Device, weather.Driver);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Mount.DisposeAsync();
        await Guider.DisposeAsync();
        if (GuiderSetup.Camera is { } camera)
        {
            await camera.DisposeAsync();
        }
        if (GuiderSetup.Focuser is { } focuser)
        {
            await focuser.DisposeAsync();
        }

        foreach (var telescope in Telescopes)
        {
            await telescope.DisposeAsync();
        }

        if (Weather is { } weather)
        {
            await weather.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }
}

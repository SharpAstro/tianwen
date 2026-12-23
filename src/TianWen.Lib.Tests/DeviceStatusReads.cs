using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Tests;

/// <summary>A status read: the member it asks for, what its fault calls that, and what it answers for a driver without the member.</summary>
/// <param name="WhereNotConnected">What it answers while the device is not connected; an exception's type where it refuses.</param>
internal sealed record DeviceStatusRead(string Member, string What, object? WhereMissing, object? WhereNotConnected, Func<IDeviceDriver, CancellationToken, Task> Start,
    Func<Task, Task<object?>> AnswerOf)
{
    public async Task<object?> AskAsync(IDeviceDriver driver, CancellationToken cancellationToken) => await AnswerOf(Start(driver, cancellationToken));
}

/// <summary>
/// Every status read of a mount, a focuser, a filter wheel, a cover and a camera, by the name its member has in the ASCOM contract. The unit tests ask a stand-in for
/// each (<see cref="AscomUnansweredReadTests"/>), and <c>TianWen.Lib.Tests.Simulators</c> asks the ASCOM and the Alpaca simulators.
/// </summary>
internal static class DeviceStatusReads
{
    private static DeviceStatusRead Read<TDriver, T>(string member, string what, T whereMissing, Func<TDriver, CancellationToken, ValueTask<T>> ask, object? whereNotConnected = null)
        where TDriver : IDeviceDriver
        => new(member, what, whereMissing, whereNotConnected ?? whereMissing, (driver, ct) => ask((TDriver)driver, ct).AsTask(), static async task => await (Task<T>)task);

    private static readonly Type Refuses = typeof(InvalidOperationException);

    public static readonly Dictionary<DeviceType, DeviceStatusRead[]> ByType = new()
    {
        [DeviceType.Telescope] =
        [
            Read<IMountDriver, bool>("AtHome", "home state", false, static (mount, ct) => mount.AtHomeAsync(ct)),
            Read<IMountDriver, bool>("AtPark", "park state", false, static (mount, ct) => mount.AtParkAsync(ct)),
            Read<IMountDriver, bool>("Slewing", "slewing state", false, static (mount, ct) => mount.IsSlewingAsync(ct)),
            Read<IMountDriver, bool>("Tracking", "tracking state", false, static (mount, ct) => mount.IsTrackingAsync(ct)),
            Read<IMountDriver, bool>("IsPulseGuiding", "pulse guiding state", false, static (mount, ct) => mount.IsPulseGuidingAsync(ct)),
            Read<IMountDriver, TrackingSpeed>("TrackingRate", "tracking rate", TrackingSpeed.Sidereal, static (mount, ct) => mount.GetTrackingSpeedAsync(ct), Refuses),
            Read<IMountDriver, PointingState>("SideOfPier", "side of pier", PointingState.Unknown, static (mount, ct) => mount.GetSideOfPierAsync(ct)),
            Read<IMountDriver, AlignmentMode>("AlignmentMode", "alignment mode", AlignmentMode.GermanPolar, static (mount, ct) => mount.GetAlignmentAsync(ct)),
            Read<IMountDriver, DateTime?>("UTCDate", "clock", null, static (mount, ct) => mount.TryGetUTCDateFromMountAsync(ct)),
            Read<IMountDriver, double>("SiderealTime", "sidereal time", double.NaN, static (mount, ct) => mount.GetSiderealTimeAsync(ct)),
            Read<IMountDriver, double>("RightAscension", "right ascension", double.NaN, static (mount, ct) => mount.GetRightAscensionAsync(ct)),
            Read<IMountDriver, double>("Declination", "declination", double.NaN, static (mount, ct) => mount.GetDeclinationAsync(ct)),
            Read<IMountDriver, double>("RightAscensionRate", "right ascension rate", 0.0, static (mount, ct) => mount.GetRightAscensionRateAsync(ct)),
            Read<IMountDriver, double>("DeclinationRate", "declination rate", 0.0, static (mount, ct) => mount.GetDeclinationRateAsync(ct)),
            Read<IMountDriver, double>("GuideRateRightAscension", "guide rate in right ascension", double.NaN, static (mount, ct) => mount.GetGuideRateRightAscensionAsync(ct)),
            Read<IMountDriver, double>("GuideRateDeclination", "guide rate in declination", double.NaN, static (mount, ct) => mount.GetGuideRateDeclinationAsync(ct)),
            Read<IMountDriver, double>("SiteElevation", "site elevation", double.NaN, static (mount, ct) => mount.GetSiteElevationAsync(ct)),
            Read<IMountDriver, double>("SiteLatitude", "site latitude", double.NaN, static (mount, ct) => mount.GetSiteLatitudeAsync(ct)),
            Read<IMountDriver, double>("SiteLongitude", "site longitude", double.NaN, static (mount, ct) => mount.GetSiteLongitudeAsync(ct)),
        ],
        [DeviceType.Focuser] =
        [
            Read<IFocuserDriver, bool>("IsMoving", "moving state", false, static (focuser, ct) => focuser.GetIsMovingAsync(ct)),
            Read<IFocuserDriver, int>("Position", "position", int.MinValue, static (focuser, ct) => focuser.GetPositionAsync(ct)),
            Read<IFocuserDriver, bool>("TempComp", "temperature compensation", false, static (focuser, ct) => focuser.GetTempCompAsync(ct)),
            Read<IFocuserDriver, double>("Temperature", "temperature", double.NaN, static (focuser, ct) => focuser.GetTemperatureAsync(ct)),
        ],
        [DeviceType.FilterWheel] = [Read<IFilterWheelDriver, int>("Position", "position", -1, static (wheel, ct) => wheel.GetPositionAsync(ct))],
        [DeviceType.CoverCalibrator] =
        [
            Read<ICoverDriver, CoverStatus>("CoverState", "cover state", CoverStatus.Unknown, static (cover, ct) => cover.GetCoverStateAsync(ct)),
            Read<ICoverDriver, CalibratorStatus>("CalibratorState", "calibrator state", CalibratorStatus.Unknown, static (cover, ct) => cover.GetCalibratorStateAsync(ct)),
            Read<ICoverDriver, int>("Brightness", "brightness", 0, static (cover, ct) => cover.GetBrightnessAsync(ct)),
        ],
        [DeviceType.Camera] =
        [
            Read<ICameraDriver, short>("Gain", "gain", short.MinValue, static (camera, ct) => camera.GetGainAsync(ct)),
            Read<ICameraDriver, int>("Offset", "offset", int.MinValue, static (camera, ct) => camera.GetOffsetAsync(ct)),
            Read<ICameraDriver, bool>("FastReadout", "fast readout", false, static (camera, ct) => camera.GetFastReadoutAsync(ct), Refuses),
            Read<ICameraDriver, string?>("ReadoutMode", "readout mode", null, static (camera, ct) => camera.GetReadoutModeAsync(ct)),
            Read<ICameraDriver, bool>("ImageReady", "image ready state", false, static (camera, ct) => camera.GetImageReadyAsync(ct), Refuses),
            Read<ICameraDriver, CameraState>("CameraState", "camera state", CameraState.Error, static (camera, ct) => camera.GetCameraStateAsync(ct), CameraState.NotConnected),
            Read<ICameraDriver, double>("CCDTemperature", "sensor temperature", double.NaN, static (camera, ct) => camera.GetCCDTemperatureAsync(ct)),
            Read<ICameraDriver, double>("HeatSinkTemperature", "heat sink temperature", double.NaN, static (camera, ct) => camera.GetHeatSinkTemperatureAsync(ct)),
            Read<ICameraDriver, double>("CoolerPower", "cooler power", double.NaN, static (camera, ct) => camera.GetCoolerPowerAsync(ct), Refuses),
            Read<ICameraDriver, bool>("CoolerOn", "cooler state", false, static (camera, ct) => camera.GetCoolerOnAsync(ct)),
            Read<ICameraDriver, double>("SetCCDTemperature", "temperature setpoint", double.NaN, static (camera, ct) => camera.GetSetCCDTemperatureAsync(ct), Refuses),
            Read<ICameraDriver, bool>("IsPulseGuiding", "pulse guiding state", false, static (camera, ct) => camera.GetIsPulseGuidingAsync(ct), Refuses),
        ],
    };
}

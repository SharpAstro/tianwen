using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shouldly;
using TianWen.DAL;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Ascom;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A connected ASCOM device that does not answer faults the read, and no value stands in for the answer (<c>docs/architecture/driver-resilience.md</c>). "Not
/// moving", "not slewing", "not parked" and "not tracking" were taken for what the device had said. A driver that says it has no such member has answered.
/// </summary>
[SupportedOSPlatform("windows")]
public class AscomUnansweredReadTests(ITestOutputHelper output)
{
    private const string Name = "Scripted device";
    private const string Words = "The RPC server is unavailable.";

    /// <summary>A status read: the member it asks for, what its fault calls that, and what it answers for a driver without the member.</summary>
    /// <param name="WhereNotConnected">What it answers while the device is not connected; an exception's type where it refuses.</param>
    private sealed record StatusRead(string Member, string What, object? WhereMissing, object? WhereNotConnected, Func<IDeviceDriver, CancellationToken, Task> Start,
        Func<Task, Task<object?>> AnswerOf)
    {
        public async Task<object?> AskAsync(IDeviceDriver driver, CancellationToken cancellationToken) => await AnswerOf(Start(driver, cancellationToken));
    }

    private static StatusRead Read<TDriver, T>(string member, string what, T whereMissing, Func<TDriver, CancellationToken, ValueTask<T>> ask, object? whereNotConnected = null)
        where TDriver : IDeviceDriver
        => new(member, what, whereMissing, whereNotConnected ?? whereMissing, (driver, ct) => ask((TDriver)driver, ct).AsTask(), static async task => await (Task<T>)task);

    private static readonly Type Refuses = typeof(InvalidOperationException);

    private static readonly Dictionary<DeviceType, StatusRead[]> Reads = new()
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

    /// <summary>A device with every member of its contract that a status read asks for, each at a value that none of them falls back to.</summary>
    private static Dictionary<string, object> WholeDevice(DeviceType type)
    {
        var members = new Dictionary<string, object> { ["Connected"] = false, ["Name"] = Name, ["InterfaceVersion"] = (short)3 };
        foreach (var (name, value) in type switch
        {
            DeviceType.Telescope => new Dictionary<string, object>
            {
                ["CanSetTracking"] = true,
                ["CanSetPierSide"] = false,
                ["CanPark"] = true,
                ["CanUnpark"] = true,
                ["CanSetPark"] = false,
                ["CanSlew"] = true,
                ["CanSlewAsync"] = true,
                ["CanSync"] = true,
                ["CanPulseGuide"] = true,
                ["CanSetRightAscensionRate"] = true,
                ["CanSetDeclinationRate"] = true,
                ["CanSetGuideRates"] = true,
                ["EquatorialSystem"] = 1,
                ["AtHome"] = true,
                ["AtPark"] = true,
                ["Slewing"] = true,
                ["Tracking"] = true,
                ["IsPulseGuiding"] = true,
                ["TrackingRate"] = 1,
                ["SideOfPier"] = 1,
                ["DestinationSideOfPier"] = 1,
                ["AlignmentMode"] = 0,
                ["UTCDate"] = new DateTime(2025, 12, 15, 22, 0, 0, DateTimeKind.Utc),
                ["SiderealTime"] = 6.5,
                ["RightAscension"] = 5.5,
                ["Declination"] = 20.0,
                ["RightAscensionRate"] = 0.1,
                ["DeclinationRate"] = 0.2,
                ["GuideRateRightAscension"] = 0.002,
                ["GuideRateDeclination"] = 0.002,
                ["SiteElevation"] = 200.0,
                ["SiteLatitude"] = 48.2,
                ["SiteLongitude"] = 16.3,
            },
            DeviceType.Focuser => new Dictionary<string, object>
            {
                ["Absolute"] = true,
                ["TempCompAvailable"] = true,
                ["MaxIncrement"] = 10_000,
                ["MaxStep"] = 50_000,
                ["StepSize"] = 1.2,
                ["IsMoving"] = true,
                ["Position"] = 25_000,
                ["TempComp"] = true,
                ["Temperature"] = 7.5,
            },
            DeviceType.FilterWheel => new Dictionary<string, object>
            {
                ["Names"] = new[] { "L", "R", "G" },
                ["FocusOffsets"] = new[] { 0, 10, 20 },
                ["Position"] = (short)2,
            },
            DeviceType.CoverCalibrator => new Dictionary<string, object>
            {
                ["MaxBrightness"] = 255,
                ["Brightness"] = 80,
                ["CoverState"] = (int)CoverStatus.Closed,
                ["CalibratorState"] = (int)CalibratorStatus.Ready,
            },
            DeviceType.Camera => new Dictionary<string, object>
            {
                ["CanGetCoolerPower"] = true,
                ["CanSetCCDTemperature"] = true,
                ["CanStopExposure"] = false,
                ["CanAbortExposure"] = true,
                ["CanFastReadout"] = true,
                ["CanPulseGuide"] = true,
                ["Gain"] = (short)139,
                ["GainMin"] = (short)0,
                ["GainMax"] = (short)570,
                ["Offset"] = 21,
                ["OffsetMin"] = 0,
                ["OffsetMax"] = 100,
                ["FastReadout"] = true,
                ["ReadoutMode"] = (short)1,
                ["ReadoutModes"] = new[] { "Slow", "Fast" },
                ["ImageReady"] = true,
                ["CameraState"] = 0,
                ["CCDTemperature"] = -10.0,
                ["HeatSinkTemperature"] = 12.0,
                ["CoolerPower"] = 35.0,
                ["CoolerOn"] = true,
                ["SetCCDTemperature"] = -10.0,
                ["IsPulseGuiding"] = true,
            },
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, "No such device here"),
        })
        {
            members[name] = value;
        }
        return members;
    }

    public static TheoryData<DeviceType, string> EveryRead()
    {
        var reads = new TheoryData<DeviceType, string>();
        foreach (var (type, ofType) in Reads)
        {
            foreach (var read in ofType)
            {
                reads.Add(type, read.Member);
            }
        }
        return reads;
    }

    public static TheoryData<DeviceType> EveryDevice() => [.. Reads.Keys];

    private static StatusRead TheRead(DeviceType type, string member) => Reads[type].Single(read => read.Member == member);

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(EveryRead))]
    public async Task AConnectedDeviceThatDoesNotAnswerFaultsTheRead(DeviceType type, string member)
    {
        var ct = TestContext.Current.CancellationToken;
        var com = new ScriptedAscomObject(WholeDevice(type));
        var (driver, log) = await ConnectAsync(type, com, ct);
        var read = TheRead(type, member);
        var answer = await read.AskAsync(driver, ct);
        answer.ShouldNotBe(read.WhereMissing, "premise: the device answers something else than the neutral value");
        var saidBefore = log.Entries.Length;

        com.Fail(member, ScriptedAscomObject.ServerUnavailable, Words);
        // The call itself throws nothing, where a caller has not awaited yet: its task faults.
        var asked = read.Start(driver, ct);
        (await Should.ThrowAsync<IOException>(async () => await asked)).Message.ShouldBe($"Could not read the {read.What} of {Name}: {Words}");

        com.Recover(member);
        (await read.AskAsync(driver, ct)).ShouldBe(answer, "one failed read is no reason to stop asking");
        log.Entries.Skip(saidBefore).Where(static entry => entry.Level >= LogLevel.Warning).Select(static entry => entry.Message)
            .ShouldBeEmpty("the caller knows whether it tries again, so what is logged is its to say");
    }

    /// <summary>A driver written before the member was in the interface does not know the name, and one that does not keep to the contract says it is not implemented.</summary>
    [Theory(Timeout = 30_000)]
    [MemberData(nameof(EveryRead))]
    public async Task ADriverThatSaysItHasNoSuchMemberHasAnswered(DeviceType type, string member)
    {
        var ct = TestContext.Current.CancellationToken;
        var com = new ScriptedAscomObject(WholeDevice(type));
        var (driver, _) = await ConnectAsync(type, com, ct);
        var read = TheRead(type, member);

        com.Fail(member, ScriptedAscomObject.NotImplemented, $"Property read {member} is not implemented in this driver.");
        (await read.AskAsync(driver, ct)).ShouldBe(read.WhereMissing);

        com.Recover(member);
        com.Forget(member);
        (await read.AskAsync(driver, ct)).ShouldBe(read.WhereMissing);
    }

    [Theory(Timeout = 30_000)]
    [MemberData(nameof(EveryDevice))]
    public async Task ADeviceThatIsNotConnectedIsNotAsked(DeviceType type)
    {
        var ct = TestContext.Current.CancellationToken;
        var com = new ScriptedAscomObject(WholeDevice(type));
        var (driver, _) = await ConnectAsync(type, com, ct);
        await driver.DisconnectAsync(ct);
        driver.Connected.ShouldBeFalse();
        var askedBefore = com.Asked.Length;

        foreach (var read in Reads[type])
        {
            if (read.WhereNotConnected is Type refusal)
            {
                (await Should.ThrowAsync<Exception>(() => read.AskAsync(driver, ct), read.Member)).ShouldBeOfType(refusal, read.Member);
            }
            else
            {
                (await read.AskAsync(driver, ct)).ShouldBe(read.WhereNotConnected, read.Member);
            }
        }

        com.Asked.Skip(askedBefore).ShouldBeEmpty();
    }

    /// <summary>
    /// What the contract lets a device do without is found out at the connect and left alone after it: a driver without the member throws on every read, and a
    /// poll every two seconds logged each (#1901).
    /// </summary>
    [Theory(Timeout = 30_000)]
    [InlineData(DeviceType.Telescope, "SideOfPier", "AlignmentMode", "UTCDate", "GuideRateRightAscension", "GuideRateDeclination", "SiteElevation", "SiteLatitude", "SiteLongitude")]
    [InlineData(DeviceType.Focuser, "Temperature")]
    [InlineData(DeviceType.CoverCalibrator, "Brightness")]
    [InlineData(DeviceType.Camera, "Gain", "Offset", "ReadoutModes", "HeatSinkTemperature", "CCDTemperature", "CoolerOn")]
    public async Task WhatTheConnectFoundMissingIsNotAskedForAgain(DeviceType type, params string[] missing)
    {
        var ct = TestContext.Current.CancellationToken;
        var com = new ScriptedAscomObject(WholeDevice(type));
        foreach (var member in missing)
        {
            com.Fail(member, ScriptedAscomObject.NotImplemented, "Not implemented");
        }
        var (driver, log) = await ConnectAsync(type, com, ct);
        missing.Except(com.Asked).ShouldBeEmpty("the connect asked for each, or it could not know");
        var askedBefore = com.Asked.Length;
        var saidBefore = log.Entries.Length;

        foreach (var read in Reads[type].Where(read => missing.Contains(read.Member)))
        {
            (await read.AskAsync(driver, ct)).ShouldBe(read.WhereMissing, read.Member);
        }

        com.Asked.Skip(askedBefore).Intersect(missing).ShouldBeEmpty();
        log.Entries.Skip(saidBefore).ShouldBeEmpty("a member a device may do without is no fault, and a poll says nothing of it");
    }

    /// <summary>A mount that cannot slew, or take a guide pulse, may refuse to say whether it does.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AMountThatCannotSlewOrTakeAPulseIsNotAskedWhetherItDoes()
    {
        var ct = TestContext.Current.CancellationToken;
        var com = new ScriptedAscomObject(new(WholeDevice(DeviceType.Telescope)) { ["CanSlew"] = false, ["CanSlewAsync"] = false, ["CanPulseGuide"] = false });
        com.Fail("Slewing", ScriptedAscomObject.NotImplemented, "Not implemented");
        com.Fail("IsPulseGuiding", ScriptedAscomObject.NotImplemented, "Not implemented");
        var (driver, _) = await ConnectAsync(DeviceType.Telescope, com, ct);
        var mount = (IMountDriver)driver;
        var askedBefore = com.Asked.Length;

        (await mount.IsSlewingAsync(ct), await mount.IsPulseGuidingAsync(ct)).ShouldBe((false, false));
        com.Asked.Skip(askedBefore).ShouldBeEmpty();
    }

    /// <summary>A mount refuses to read a clock and a site that nobody has set, so the connect finds none. Setting one is having it.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AClockAndASiteThatAreSetAreReadFromThenOn()
    {
        var ct = TestContext.Current.CancellationToken;
        var com = new ScriptedAscomObject(WholeDevice(DeviceType.Telescope));
        foreach (var member in new[] { "UTCDate", "SiteElevation", "SiteLatitude", "SiteLongitude" })
        {
            com.Fail(member, ScriptedAscomObject.ValueNotSet, "No value has been set");
        }
        var (driver, _) = await ConnectAsync(DeviceType.Telescope, com, ct);
        var mount = (IMountDriver)driver;
        (await mount.TryGetUTCDateFromMountAsync(ct)).ShouldBeNull();
        (await mount.GetSiteLatitudeAsync(ct)).ShouldBe(double.NaN);

        var clock = new DateTime(2025, 12, 16, 1, 0, 0, DateTimeKind.Utc);
        await mount.SetUTCDateAsync(clock, ct);
        await mount.SetSiteElevationAsync(350, ct);
        await mount.SetSiteLatitudeAsync(-37.8, ct);
        await mount.SetSiteLongitudeAsync(145.0, ct);

        (await mount.TryGetUTCDateFromMountAsync(ct)).ShouldBe(clock);
        (await mount.GetSiteElevationAsync(ct), await mount.GetSiteLatitudeAsync(ct), await mount.GetSiteLongitudeAsync(ct)).ShouldBe((350, -37.8, 145.0));
    }

    /// <summary>A focuser that does not say whether it moves may well be moving: it is halted, and a halt it refuses is told.</summary>
    [Fact(Timeout = 30_000)]
    public async Task AFocuserThatDoesNotSayWhetherItMovesIsHalted()
    {
        var ct = TestContext.Current.CancellationToken;
        var com = new ScriptedAscomObject(WholeDevice(DeviceType.Focuser), "Halt");
        var (driver, _) = await ConnectAsync(DeviceType.Focuser, com, ct);
        var focuser = (IFocuserDriver)driver;

        com.Fail("IsMoving", ScriptedAscomObject.ServerUnavailable, Words);
        await focuser.BeginHaltAsync(ct);
        com.Called.ShouldBe(["Halt"]);

        com.Fail("Halt", ScriptedAscomObject.ServerUnavailable, Words);
        (await Should.ThrowAsync<Exception>(() => focuser.BeginHaltAsync(ct))).Message.ShouldBe(Words);
    }

    [Fact(Timeout = 30_000)]
    public async Task ALightThatDoesNotComeOnIsTold()
    {
        var ct = TestContext.Current.CancellationToken;
        var com = new ScriptedAscomObject(WholeDevice(DeviceType.CoverCalibrator), "CalibratorOn");
        var (driver, _) = await ConnectAsync(DeviceType.CoverCalibrator, com, ct);
        var cover = (ICoverDriver)driver;

        await cover.BeginCalibratorOn(100, ct);
        com.Called.ShouldBe(["CalibratorOn"]);

        com.Fail("CalibratorOn", ScriptedAscomObject.ServerUnavailable, Words);
        (await Should.ThrowAsync<Exception>(() => cover.BeginCalibratorOn(100, ct))).Message.ShouldBe(Words);
    }

    /// <summary>Taken for done, a sync the mount refused had the next slew corrected by an offset the mount never got.</summary>
    [Fact(Timeout = 30_000)]
    public async Task ASyncTheMountRefusesIsTold()
    {
        var ct = TestContext.Current.CancellationToken;
        var com = new ScriptedAscomObject(new(WholeDevice(DeviceType.Telescope)) { ["AtPark"] = false }, "SyncToCoordinates");
        var (driver, _) = await ConnectAsync(DeviceType.Telescope, com, ct);
        var mount = (IMountDriver)driver;

        await mount.SyncRaDecAsync(5.5, 20, ct);
        com.Called.ShouldBe(["SyncToCoordinates"]);

        com.Fail("SyncToCoordinates", ScriptedAscomObject.ServerUnavailable, Words);
        (await Should.ThrowAsync<Exception>(async () => await mount.SyncRaDecAsync(5.5, 20, ct))).Message.ShouldBe(Words);
    }

    private async Task<(IDeviceDriver Driver, RecordingLogger Log)> ConnectAsync(DeviceType type, ScriptedAscomObject com, CancellationToken cancellationToken)
    {
        var log = new RecordingLogger();
        var device = new AscomDevice(type, "ASCOM.Scripted.Device", Name);
        var services = com.ServicesFor(log, output);
        IDeviceDriver driver = type switch
        {
            DeviceType.Telescope => new AscomTelescopeDriver(device, services),
            DeviceType.Focuser => new AscomFocuserDriver(device, services),
            DeviceType.FilterWheel => new AscomFilterWheelDriver(device, services),
            DeviceType.CoverCalibrator => new AscomCoverCalibratorDriver(device, services),
            DeviceType.Camera => new AscomCameraDriver(device, services),
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, "No such device here"),
        };
        await driver.ConnectAsync(cancellationToken);
        driver.Connected.ShouldBeTrue();
        return (driver, log);
    }
}

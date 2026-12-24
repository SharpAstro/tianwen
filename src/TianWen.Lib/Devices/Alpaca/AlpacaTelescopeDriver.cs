using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Lib.Astrometry;
using static TianWen.Lib.Astrometry.CoordinateUtils;

namespace TianWen.Lib.Devices.Alpaca;

internal class AlpacaTelescopeDriver(AlpacaDevice device, IServiceProvider serviceProvider)
    : AlpacaDeviceDriverBase(device, serviceProvider), IMountDriver
{
    private List<TrackingSpeed> _trackingSpeeds = [];
    private bool _hasGuideRateRightAscension;
    private bool _hasGuideRateDeclination;
    private bool _hasClock;

    protected override async ValueTask<bool> InitDeviceAsync(CancellationToken cancellationToken)
    {
        CanSetTracking = await CanAsync("cansettracking", cancellationToken);
        CanSetSideOfPier = await CanAsync("cansetpierside", cancellationToken);
        CanPark = await CanAsync("canpark", cancellationToken);
        CanUnpark = await CanAsync("canunpark", cancellationToken);
        CanSetPark = await CanAsync("cansetpark", cancellationToken);
        CanSlew = await CanAsync("canslew", cancellationToken);
        CanSlewAsync = await CanAsync("canslewasync", cancellationToken);
        CanSync = await CanAsync("cansync", cancellationToken);
        CanPulseGuide = await CanAsync("canpulseguide", cancellationToken);
        CanSetRightAscensionRate = await CanAsync("cansetrightascensionrate", cancellationToken);
        CanSetDeclinationRate = await CanAsync("cansetdeclinationrate", cancellationToken);
        CanSetGuideRates = await CanAsync("cansetguiderates", cancellationToken);

        _equatorialSystem = (EquatorialCoordinateType)await Client.GetIntAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "equatorialsystem", cancellationToken);

        // Cache CanMoveAxis and the axis rates for all 3 axes; an axis that cannot move has no rates.
        for (int axis = 0; axis < 3; axis++)
        {
            _canMoveAxis[axis] = await CanAsync($"canmoveaxis?Axis={axis}", cancellationToken);
            _axisRates[axis] = _canMoveAxis[axis] ? await TryGetAxisRatesAsync(axis, cancellationToken) : [];
        }

        _trackingSpeeds = await TryGetTrackingSpeedsAsync(cancellationToken);
        _hasGuideRateRightAscension = await AnswersAsync(ReadGuideRateRightAscensionAsync, "guide rate in right ascension", cancellationToken);
        _hasGuideRateDeclination = await AnswersAsync(ReadGuideRateDeclinationAsync, "guide rate in declination", cancellationToken);
        _hasClock = await AnswersAsync(ReadUTCDateAsync, "clock", cancellationToken);

        return true;
    }

    private async Task<IReadOnlyList<AxisRate>> TryGetAxisRatesAsync(int axis, CancellationToken cancellationToken)
    {
        try
        {
            var rates = await Client.GetAxisRatesAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, $"axisrates?Axis={axis}", cancellationToken);
            if (rates is null)
            {
                return [];
            }

            var result = new AxisRate[rates.Length];
            for (var i = 0; i < rates.Length; i++)
            {
                result[i] = new AxisRate(rates[i].Minimum, rates[i].Maximum);
            }
            return result;
        }
        catch (Exception ex) when (!GotNoAnswer(ex))
        {
            Logger.LogWarning(ex, "Alpaca {DeviceId} axisrates for axis {Axis} could not be read: {Message}", _device.DeviceId, axis, ex.Message);
            return [];
        }
    }

    /// <summary>
    /// <c>trackingrates</c> is an array of ASCOM DriveRates integers, mapped through <see cref="DriveRates"/>.
    /// A value the mapping does not know is skipped rather than guessed at.
    /// </summary>
    private async Task<List<TrackingSpeed>> TryGetTrackingSpeedsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var driveRates = await Client.GetIntArrayAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "trackingrates", cancellationToken);
            var speeds = new List<TrackingSpeed>(driveRates?.Length ?? 0);
            foreach (var driveRate in driveRates ?? [])
            {
                if (DriveRates.TryFromDriveRate(driveRate, out var speed))
                {
                    speeds.Add(speed);
                }
                else
                {
                    Logger.LogWarning("Alpaca {DeviceId} reports tracking rate {DriveRate}, which is not an ASCOM DriveRates value; ignored", _device.DeviceId, driveRate);
                }
            }
            return speeds;
        }
        catch (Exception ex) when (!GotNoAnswer(ex))
        {
            Logger.LogWarning(ex, "Alpaca {DeviceId} trackingrates could not be read: {Message}", _device.DeviceId, ex.Message);
            return [];
        }
    }

    public bool CanSetTracking { get; private set; }

    public bool CanSetSideOfPier { get; private set; }

    public bool CanPark { get; private set; }

    public bool CanUnpark { get; private set; }

    public bool CanSetPark { get; private set; }

    public bool CanSlew { get; private set; }

    public bool CanSlewAsync { get; private set; }

    public bool CanSync { get; private set; }

    public bool CanPulseGuide { get; private set; }

    /// <summary>
    /// False. ASCOM exposes no capability for simultaneity, so an arbitrary driver behind this one
    /// may refuse or mishandle a second axis while the first is running, and we have no way to ask.
    /// Being wrong this way costs one guide frame `raMs + decMs` instead of `max(raMs, decMs)`;
    /// being wrong the other way throws mid-guide.
    /// </summary>
    public bool CanPulseGuideSimultaneously => false;

    public bool CanSetRightAscensionRate { get; private set; }

    public bool CanSetDeclinationRate { get; private set; }

    public bool CanSetGuideRates { get; private set; }

    public IReadOnlyList<TrackingSpeed> TrackingSpeeds => _trackingSpeeds;

    // Cached static properties
    private EquatorialCoordinateType _equatorialSystem;
    private bool[] _canMoveAxis = [false, false, false];
    private IReadOnlyList<AxisRate>[] _axisRates = [[], [], []];

    public EquatorialCoordinateType EquatorialSystem => _equatorialSystem;

    public bool TimeIsSetByUs { get; private set; }

    // The four rates are asked of the mount each time: another client, or its hand controller, can change them.
    public ValueTask<double> GetRightAscensionRateAsync(CancellationToken cancellationToken)
        => Connected
            ? ReadOrAsync(Client.GetDoubleAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "rightascensionrate", cancellationToken), whereMissing: 0.0)
            : ValueTask.FromResult(0.0);

    public async ValueTask SetRightAscensionRateAsync(double value, CancellationToken cancellationToken)
        => await PutMethodAsync("rightascensionrate", [new("RightAscensionRate", value.ToString(CultureInfo.InvariantCulture))], cancellationToken);

    public ValueTask<double> GetDeclinationRateAsync(CancellationToken cancellationToken)
        => Connected
            ? ReadOrAsync(Client.GetDoubleAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "declinationrate", cancellationToken), whereMissing: 0.0)
            : ValueTask.FromResult(0.0);

    public async ValueTask SetDeclinationRateAsync(double value, CancellationToken cancellationToken)
        => await PutMethodAsync("declinationrate", [new("DeclinationRate", value.ToString(CultureInfo.InvariantCulture))], cancellationToken);

    /// <summary>NaN where the mount has none to give, as from an ASCOM mount: a nudge is not sent then. It was 0, also after one lost reply at the connect.</summary>
    public async ValueTask<double> GetGuideRateRightAscensionAsync(CancellationToken cancellationToken)
        => Connected && _hasGuideRateRightAscension ? await ReadGuideRateRightAscensionAsync(cancellationToken) : double.NaN;

    private Task<double> ReadGuideRateRightAscensionAsync(CancellationToken cancellationToken)
        => Client.GetDoubleAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "guideraterightascension", cancellationToken);

    public async ValueTask SetGuideRateRightAscensionAsync(double value, CancellationToken cancellationToken)
        => await PutMethodAsync("guideraterightascension", [new("GuideRateRightAscension", value.ToString(CultureInfo.InvariantCulture))], cancellationToken);

    /// <inheritdoc cref="GetGuideRateRightAscensionAsync"/>
    public async ValueTask<double> GetGuideRateDeclinationAsync(CancellationToken cancellationToken)
        => Connected && _hasGuideRateDeclination ? await ReadGuideRateDeclinationAsync(cancellationToken) : double.NaN;

    private Task<double> ReadGuideRateDeclinationAsync(CancellationToken cancellationToken)
        => Client.GetDoubleAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "guideratedeclination", cancellationToken);

    public async ValueTask SetGuideRateDeclinationAsync(double value, CancellationToken cancellationToken)
        => await PutMethodAsync("guideratedeclination", [new("GuideRateDeclination", value.ToString(CultureInfo.InvariantCulture))], cancellationToken);

    public async ValueTask<TrackingSpeed> GetTrackingSpeedAsync(CancellationToken cancellationToken)
    {
        var rate = await Client.GetIntAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "trackingrate", cancellationToken);
        return DriveRates.FromDriveRate(rate);
    }

    public async ValueTask SetTrackingSpeedAsync(TrackingSpeed value, CancellationToken cancellationToken)
    {
        var driveRate = DriveRates.ToDriveRate(value);
        await PutMethodAsync("trackingrate", [new("TrackingRate", driveRate.ToString(CultureInfo.InvariantCulture))], cancellationToken);
    }

    // A mount without a home or a park says it has no such member, and is at neither: a goto asks whether it is parked, and refuses where no answer comes.
    public ValueTask<bool> AtHomeAsync(CancellationToken cancellationToken)
        => ReadOrAsync(Client.GetBoolAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "athome", cancellationToken), whereMissing: false);

    public ValueTask<bool> AtParkAsync(CancellationToken cancellationToken)
        => ReadOrAsync(Client.GetBoolAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "atpark", cancellationToken), whereMissing: false);

    public async ValueTask<bool> IsSlewingAsync(CancellationToken cancellationToken)
    {
        return await Client.GetBoolAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "slewing", cancellationToken);
    }

    public async ValueTask<double> GetSiderealTimeAsync(CancellationToken cancellationToken)
    {
        return await Client.GetDoubleAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "siderealtime", cancellationToken);
    }

    public async ValueTask<double> GetHourAngleAsync(CancellationToken cancellationToken)
    {
        var lst = await GetSiderealTimeAsync(cancellationToken);
        var ra = await GetRightAscensionAsync(cancellationToken);
        return ConditionHA(lst - ra);
    }

    /// <summary>The mount's clock; null where it has none, nobody has set it, or the mount is not connected. A clock that does not answer throws.</summary>
    public async ValueTask<DateTime?> TryGetUTCDateFromMountAsync(CancellationToken cancellationToken)
        => Connected && _hasClock
            && await ReadUTCDateAsync(cancellationToken) is { } dateStr
            && DateTime.TryParse(dateStr, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var dt)
                ? dt
                : null;

    private Task<string?> ReadUTCDateAsync(CancellationToken cancellationToken)
        => Client.GetStringAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "utcdate", cancellationToken);

    public async ValueTask SetUTCDateAsync(DateTime value, CancellationToken cancellationToken)
    {
        try
        {
            await PutMethodAsync("utcdate", [new("UTCDate", value.ToString("o", CultureInfo.InvariantCulture))], cancellationToken);
            TimeIsSetByUs = true;
            // A clock nobody had set refuses to be read, and was taken for none at the connect.
            _hasClock = true;
        }
        catch
        {
            TimeIsSetByUs = false;
        }
    }

    public async ValueTask<bool> IsTrackingAsync(CancellationToken cancellationToken)
    {
        return await Client.GetBoolAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "tracking", cancellationToken);
    }

    public async ValueTask SetTrackingAsync(bool value, CancellationToken cancellationToken)
    {
        await PutMethodAsync("tracking", [new("Tracking", value.ToString())], cancellationToken);
    }

    /// <summary>The device's own sideofpier, which the Alpaca specification defines as the pointing state.</summary>
    public PointingStateSource PointingStateSource => PointingStateSource.Measured;

    public async ValueTask<PointingState> GetSideOfPierAsync(CancellationToken cancellationToken)
    {
        var val = await Client.GetIntAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "sideofpier", cancellationToken);
        return (PointingState)val;
    }

    public async ValueTask SetSideOfPierAsync(PointingState value, CancellationToken cancellationToken)
    {
        await PutMethodAsync("sideofpier", [new("SideOfPier", ((int)value).ToString(CultureInfo.InvariantCulture))], cancellationToken);
    }

    public async ValueTask<PointingState> DestinationSideOfPierAsync(double ra, double dec, CancellationToken cancellationToken)
    {
        // Alpaca destinationsideofpier is a GET with query parameters for RA and Dec
        var val = await Client.GetIntAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber,
            $"destinationsideofpier?RightAscension={ra.ToString(CultureInfo.InvariantCulture)}&Declination={dec.ToString(CultureInfo.InvariantCulture)}",
            cancellationToken);
        return (PointingState)val;
    }

    public async ValueTask<AlignmentMode> GetAlignmentAsync(CancellationToken cancellationToken)
    {
        var val = await Client.GetIntAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "alignmentmode", cancellationToken);
        return (AlignmentMode)val;
    }

    public async ValueTask<double> GetRightAscensionAsync(CancellationToken cancellationToken)
    {
        return await Client.GetDoubleAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "rightascension", cancellationToken);
    }

    public async ValueTask<double> GetDeclinationAsync(CancellationToken cancellationToken)
    {
        return await Client.GetDoubleAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "declination", cancellationToken);
    }

    public async ValueTask<double> GetSiteElevationAsync(CancellationToken cancellationToken)
    {
        return await Client.GetDoubleAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "siteelevation", cancellationToken);
    }

    public async ValueTask SetSiteElevationAsync(double value, CancellationToken cancellationToken)
    {
        await PutMethodAsync("siteelevation", [new("SiteElevation", value.ToString(CultureInfo.InvariantCulture))], cancellationToken);
    }

    public async ValueTask<double> GetSiteLatitudeAsync(CancellationToken cancellationToken)
    {
        return await Client.GetDoubleAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "sitelatitude", cancellationToken);
    }

    public async ValueTask SetSiteLatitudeAsync(double value, CancellationToken cancellationToken)
    {
        await PutMethodAsync("sitelatitude", [new("SiteLatitude", value.ToString(CultureInfo.InvariantCulture))], cancellationToken);
    }

    public async ValueTask<double> GetSiteLongitudeAsync(CancellationToken cancellationToken)
    {
        return await Client.GetDoubleAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "sitelongitude", cancellationToken);
    }

    public async ValueTask SetSiteLongitudeAsync(double value, CancellationToken cancellationToken)
    {
        await PutMethodAsync("sitelongitude", [new("SiteLongitude", value.ToString(CultureInfo.InvariantCulture))], cancellationToken);
    }

    public async ValueTask<bool> IsPulseGuidingAsync(CancellationToken cancellationToken)
    {
        return await Client.GetBoolAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "ispulseguiding", cancellationToken);
    }

    public async ValueTask ParkAsync(CancellationToken cancellationToken)
    {
        await PutMethodAsync("park", cancellationToken: cancellationToken);
    }

    /// <summary>Alpaca's <c>setpark</c>: where the mount points now becomes its park position (the Preview's Set park).</summary>
    public async ValueTask SetParkAsync(CancellationToken cancellationToken)
    {
        await PutMethodAsync("setpark", cancellationToken: cancellationToken);
    }

    public async ValueTask UnparkAsync(CancellationToken cancellationToken)
    {
        await PutMethodAsync("unpark", cancellationToken: cancellationToken);
    }

    public async ValueTask StartPulseGuideAsync(GuideDirection direction, TimeSpan duration, CancellationToken cancellationToken)
    {
        await PutMethodAsync("pulseguide",
        [
            new("Direction", ((int)direction).ToString(CultureInfo.InvariantCulture)),
            new("Duration", ((int)duration.TotalMilliseconds).ToString(CultureInfo.InvariantCulture))
        ], cancellationToken);
    }

    public async ValueTask BeginSlewRaDecAsync(double ra, double dec, CancellationToken cancellationToken)
    {
        await PutMethodAsync("slewtocoordinatesasync",
        [
            new("RightAscension", ra.ToString(CultureInfo.InvariantCulture)),
            new("Declination", dec.ToString(CultureInfo.InvariantCulture))
        ], cancellationToken);
    }

    public async ValueTask SyncRaDecAsync(double ra, double dec, CancellationToken cancellationToken)
    {
        await PutMethodAsync("synctocoordinates",
        [
            new("RightAscension", ra.ToString(CultureInfo.InvariantCulture)),
            new("Declination", dec.ToString(CultureInfo.InvariantCulture))
        ], cancellationToken);
    }

    public async ValueTask AbortSlewAsync(CancellationToken cancellationToken)
    {
        await PutMethodAsync("abortslew", cancellationToken: cancellationToken);
    }

    public bool CanMoveAxis(TelescopeAxis axis) => (int)axis >= 0 && (int)axis < _canMoveAxis.Length && _canMoveAxis[(int)axis];

    public IReadOnlyList<AxisRate> AxisRates(TelescopeAxis axis) => (int)axis >= 0 && (int)axis < _axisRates.Length ? _axisRates[(int)axis] : [];

    public async ValueTask MoveAxisAsync(TelescopeAxis axis, double rate, CancellationToken cancellationToken)
    {
        await PutMethodAsync("moveaxis",
        [
            new("Axis", ((int)axis).ToString(CultureInfo.InvariantCulture)),
            new("Rate", rate.ToString(CultureInfo.InvariantCulture))
        ], cancellationToken);
    }

    public async ValueTask<double> GetTargetRightAscensionAsync(CancellationToken cancellationToken)
    {
        return await Client.GetDoubleAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "targetrightascension", cancellationToken);
    }

    public async ValueTask<double> GetTargetDeclinationAsync(CancellationToken cancellationToken)
    {
        return await Client.GetDoubleAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "targetdeclination", cancellationToken);
    }
}

using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Devices.Ascom.ComInterop;
using static TianWen.Lib.Astrometry.CoordinateUtils;

namespace TianWen.Lib.Devices.Ascom;

[SupportedOSPlatform("windows")]
internal class AscomTelescopeDriver : AscomDeviceDriverBase, IMountDriver
{
    private readonly AscomDispatchTelescope _telescope;
    private List<TrackingSpeed> _trackingSpeeds = [];

    internal AscomTelescopeDriver(AscomDevice device, IServiceProvider sp) : base(device, sp)
    {
        _telescope = new AscomDispatchTelescope(_dispatchDevice.Dispatch);
    }

    protected override ValueTask<bool> InitDeviceAsync(CancellationToken cancellationToken)
    {
        // Query tracking rates via IDispatch (TrackingRates returns a collection)
        // For now we support the standard rates
        _trackingSpeeds = [TrackingSpeed.Sidereal, TrackingSpeed.Lunar, TrackingSpeed.Solar, TrackingSpeed.King];

        CanSetTracking = SafeGet(() => _telescope.CanSetTracking, false);
        CanSetSideOfPier = SafeGet(() => _telescope.CanSetPierSide, false);
        CanPark = SafeGet(() => _telescope.CanPark, false);
        CanUnpark = SafeGet(() => _telescope.CanUnpark, false);
        CanSetPark = SafeGet(() => _telescope.CanSetPark, false);
        CanSlew = SafeGet(() => _telescope.CanSlew, false);
        CanSlewAsync = SafeGet(() => _telescope.CanSlewAsync, false);
        CanSync = SafeGet(() => _telescope.CanSync, false);
        CanPulseGuide = SafeGet(() => _telescope.CanPulseGuide, false);
        CanSetRightAscensionRate = SafeGet(() => _telescope.CanSetRightAscensionRate, false);
        CanSetDeclinationRate = SafeGet(() => _telescope.CanSetDeclinationRate, false);
        CanSetGuideRates = SafeGet(() => _telescope.CanSetGuideRates, false);

        EquatorialSystem = SafeGet(() => (EquatorialCoordinateType)_telescope.EquatorialSystem, EquatorialCoordinateType.Topocentric);

        _hasSlewing = CanSlew || CanSlewAsync || Answers(() => _telescope.Slewing, "slewing state");
        _hasSideOfPier = Answers(() => _telescope.SideOfPier, "side of pier");
        _hasAlignment = Answers(() => _telescope.AlignmentMode, "alignment mode");
        _hasGuideRateRightAscension = Answers(() => _telescope.GuideRateRightAscension, "guide rate in right ascension");
        _hasGuideRateDeclination = Answers(() => _telescope.GuideRateDeclination, "guide rate in declination");
        _hasClock = Answers(() => _telescope.UTCDate, "clock");
        _hasSiteElevation = Answers(() => _telescope.SiteElevation, "site elevation");
        _hasSiteLatitude = Answers(() => _telescope.SiteLatitude, "site latitude");
        _hasSiteLongitude = Answers(() => _telescope.SiteLongitude, "site longitude");

        return ValueTask.FromResult(true);
    }

    // What the ASCOM contract lets a mount do without, as the connect found it; every other status it has to answer for. A mount with no clock or no site of
    // its own refuses them until they are set, so setting one is having it. A read that a connected mount does not answer faults (ReadOrFaultAsync): "not
    // slewing", "not parked" or "not tracking" in its place let a run take a mount on its way for one that had arrived, and a parked one for a free one.
    private bool _hasSlewing;
    private bool _hasSideOfPier;
    private bool _hasAlignment;
    private bool _hasGuideRateRightAscension;
    private bool _hasGuideRateDeclination;
    private bool _hasClock;
    private bool _hasSiteElevation;
    private bool _hasSiteLatitude;
    private bool _hasSiteLongitude;

    public ValueTask BeginSlewRaDecAsync(double ra, double dec, CancellationToken cancellationToken = default)
    {
        if (CanSlewAsync)
        {
            return SafeValueTask(() => _telescope.SlewToCoordinatesAsync(ra, dec));
        }
        else
        {
            throw new InvalidOperationException($"Failed to execute {nameof(BeginSlewRaDecAsync)} connected={Connected} initialized={_telescope is not null}");
        }
    }

    public IReadOnlyList<TrackingSpeed> TrackingSpeeds => _trackingSpeeds;

    public async ValueTask<TrackingSpeed> GetTrackingSpeedAsync(CancellationToken cancellationToken)
    {
        if (Connected)
        {
            // A driver without the member tracks at the sidereal rate; a value the mapping does not know throws
            // from FromDriveRate rather than being guessed at.
            var driveRate = await ReadOrFaultAsync(() => _telescope.TrackingRate, "tracking rate", DriveRates.ToDriveRate(TrackingSpeed.Sidereal));
            return DriveRates.FromDriveRate(driveRate);
        }
        else
        {
            throw new InvalidOperationException($"Failed to execute {nameof(GetTrackingSpeedAsync)} connected={Connected}");
        }
    }

    public ValueTask SetTrackingSpeedAsync(TrackingSpeed value, CancellationToken cancellationToken)
    {
        // Mapped outside the lambda: an unmappable speed is the caller's error, not an ASCOM fault to log as one.
        var driveRate = DriveRates.ToDriveRate(value);
        return SafeValueTask(() => _telescope.TrackingRate = driveRate);
    }

    public ValueTask<bool> AtHomeAsync(CancellationToken cancellationToken)
        => Connected ? ReadOrFaultAsync(() => _telescope.AtHome, "home state", false) : ValueTask.FromResult(false);

    public ValueTask<bool> AtParkAsync(CancellationToken cancellationToken)
        => Connected ? ReadOrFaultAsync(() => _telescope.AtPark, "park state", false) : ValueTask.FromResult(false);

    public ValueTask<bool> IsSlewingAsync(CancellationToken cancellationToken)
        => Connected && _hasSlewing ? ReadOrFaultAsync(() => _telescope.Slewing, "slewing state", false) : ValueTask.FromResult(false);

    public ValueTask<double> GetSiderealTimeAsync(CancellationToken cancellationToken)
        => Connected ? ReadOrFaultAsync(() => _telescope.SiderealTime, "sidereal time", double.NaN) : ValueTask.FromResult(double.NaN);

    public async ValueTask<double> GetHourAngleAsync(CancellationToken cancellationToken)
    {
        var lst = await GetSiderealTimeAsync(cancellationToken);
        var ra = await GetRightAscensionAsync(cancellationToken);
        return ConditionHA(lst - ra);
    }

    public bool TimeIsSetByUs { get; private set; }

    public ValueTask<DateTime?> TryGetUTCDateFromMountAsync(CancellationToken cancellationToken)
        => Connected && _hasClock
            // Over COM a date does not say that it is UTC. The ASCOM contract does.
            ? ReadOrFaultAsync(() => (DateTime?)DateTime.SpecifyKind(_telescope.UTCDate, DateTimeKind.Utc), "clock", null)
            : ValueTask.FromResult<DateTime?>(null);

    public ValueTask SetUTCDateAsync(DateTime value, CancellationToken cancellationToken)
    {
        if (!Connected)
        {
            throw new InvalidOperationException("Mount is not connected");
        }
        try
        {
            _telescope.UTCDate = value;
            _hasClock = true;
            TimeIsSetByUs = true;
        }
        catch
        {
            TimeIsSetByUs = false;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> IsTrackingAsync(CancellationToken cancellationToken)
        => Connected ? ReadOrFaultAsync(() => _telescope.Tracking, "tracking state", false) : ValueTask.FromResult(false);

    public ValueTask SetTrackingAsync(bool value, CancellationToken cancellationToken)
    {
        if (Connected)
        {
            if (!CanSetTracking)
            {
                throw new InvalidOperationException("Driver does not support setting tracking");
            }
            return SafeValueTask(() => _telescope.Tracking = value);
        }
        else
        {
            throw new InvalidOperationException($"Failed to set tracking to {value} connected={Connected}");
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

    /// <summary>The device's own SideOfPier, which the ASCOM specification defines as the pointing state.</summary>
    public PointingStateSource PointingStateSource => PointingStateSource.Measured;

    public ValueTask<PointingState> GetSideOfPierAsync(CancellationToken cancellationToken)
        => Connected && _hasSideOfPier
            ? ReadOrFaultAsync(() => (PointingState)_telescope.SideOfPier, "side of pier", PointingState.Unknown)
            : ValueTask.FromResult(PointingState.Unknown);

    public ValueTask SetSideOfPierAsync(PointingState value, CancellationToken cancellationToken)
    {
        if (CanSetSideOfPier)
        {
            return SafeValueTask(() => _telescope.SideOfPier = (int)value);
        }
        else
        {
            throw new InvalidOperationException("Cannot set side of pier to: " + value);
        }
    }

    public ValueTask<PointingState> DestinationSideOfPierAsync(double ra, double dec, CancellationToken cancellationToken)
        => ValueTask.FromResult(SafeGet(() => (PointingState)_telescope.DestinationSideOfPier(ra, dec), PointingState.Unknown));

    public EquatorialCoordinateType EquatorialSystem { get; private set; } = EquatorialCoordinateType.Topocentric;

    public ValueTask<AlignmentMode> GetAlignmentAsync(CancellationToken cancellationToken)
        => Connected && _hasAlignment
            ? ReadOrFaultAsync(() => (AlignmentMode)_telescope.AlignmentMode, "alignment mode", AlignmentMode.GermanPolar)
            : ValueTask.FromResult(AlignmentMode.GermanPolar);

    public ValueTask<double> GetRightAscensionAsync(CancellationToken cancellationToken)
        => Connected ? ReadOrFaultAsync(() => _telescope.RightAscension, "right ascension", double.NaN) : ValueTask.FromResult(double.NaN);

    public ValueTask<double> GetDeclinationAsync(CancellationToken cancellationToken)
        => Connected ? ReadOrFaultAsync(() => _telescope.Declination, "declination", double.NaN) : ValueTask.FromResult(double.NaN);

    public ValueTask<double> GetSiteElevationAsync(CancellationToken cancellationToken)
        => Connected && _hasSiteElevation ? ReadOrFaultAsync(() => _telescope.SiteElevation, "site elevation", double.NaN) : ValueTask.FromResult(double.NaN);

    public ValueTask SetSiteElevationAsync(double value, CancellationToken cancellationToken)
        => SafeValueTask(() =>
        {
            _telescope.SiteElevation = value;
            _hasSiteElevation = true;
        });

    public ValueTask<double> GetSiteLatitudeAsync(CancellationToken cancellationToken)
        => Connected && _hasSiteLatitude ? ReadOrFaultAsync(() => _telescope.SiteLatitude, "site latitude", double.NaN) : ValueTask.FromResult(double.NaN);

    public ValueTask SetSiteLatitudeAsync(double value, CancellationToken cancellationToken)
        => SafeValueTask(() =>
        {
            _telescope.SiteLatitude = value;
            _hasSiteLatitude = true;
        });

    public ValueTask<double> GetSiteLongitudeAsync(CancellationToken cancellationToken)
        => Connected && _hasSiteLongitude ? ReadOrFaultAsync(() => _telescope.SiteLongitude, "site longitude", double.NaN) : ValueTask.FromResult(double.NaN);

    public ValueTask SetSiteLongitudeAsync(double value, CancellationToken cancellationToken)
        => SafeValueTask(() =>
        {
            _telescope.SiteLongitude = value;
            _hasSiteLongitude = true;
        });

    // The contract has a mount without guide pulses refuse this one.
    public ValueTask<bool> IsPulseGuidingAsync(CancellationToken cancellationToken)
        => Connected && CanPulseGuide ? ReadOrFaultAsync(() => _telescope.IsPulseGuiding, "pulse guiding state", false) : ValueTask.FromResult(false);

    public ValueTask<double> GetRightAscensionRateAsync(CancellationToken cancellationToken)
        => Connected ? ReadOrFaultAsync(() => _telescope.RightAscensionRate, "right ascension rate", 0.0) : ValueTask.FromResult(0.0);

    public ValueTask SetRightAscensionRateAsync(double value, CancellationToken cancellationToken)
        => SafeValueTask(() => _telescope.RightAscensionRate = value);

    public ValueTask<double> GetDeclinationRateAsync(CancellationToken cancellationToken)
        => Connected ? ReadOrFaultAsync(() => _telescope.DeclinationRate, "declination rate", 0.0) : ValueTask.FromResult(0.0);

    public ValueTask SetDeclinationRateAsync(double value, CancellationToken cancellationToken)
        => SafeValueTask(() => _telescope.DeclinationRate = value);

    public ValueTask<double> GetGuideRateRightAscensionAsync(CancellationToken cancellationToken)
        => Connected && _hasGuideRateRightAscension
            ? ReadOrFaultAsync(() => _telescope.GuideRateRightAscension, "guide rate in right ascension", double.NaN)
            : ValueTask.FromResult(double.NaN);

    public ValueTask SetGuideRateRightAscensionAsync(double value, CancellationToken cancellationToken)
        => SafeValueTask(() => _telescope.GuideRateRightAscension = value);

    public ValueTask<double> GetGuideRateDeclinationAsync(CancellationToken cancellationToken)
        => Connected && _hasGuideRateDeclination
            ? ReadOrFaultAsync(() => _telescope.GuideRateDeclination, "guide rate in declination", double.NaN)
            : ValueTask.FromResult(double.NaN);

    public ValueTask SetGuideRateDeclinationAsync(double value, CancellationToken cancellationToken)
        => SafeValueTask(() => _telescope.GuideRateDeclination = value);

    public ValueTask ParkAsync(CancellationToken cancellationToken)
    {
        if (Connected && CanPark)
        {
            return SafeValueTask(() => _telescope.Park());
        }
        else
        {
            throw new InvalidOperationException($"Failed to execute {nameof(ParkAsync)} connected={Connected}");
        }
    }

    /// <summary>ASCOM's <c>SetPark</c>: where the mount points now becomes its park position (the Preview's Set park).</summary>
    public ValueTask SetParkAsync(CancellationToken cancellationToken)
    {
        if (Connected && CanSetPark)
        {
            return SafeValueTask(() => _telescope.SetPark());
        }
        else
        {
            throw new InvalidOperationException($"Failed to execute {nameof(SetParkAsync)} connected={Connected}");
        }
    }

    public ValueTask UnparkAsync(CancellationToken cancellationToken)
    {
        if (Connected && CanUnpark)
        {
            return SafeValueTask(() => _telescope.Unpark());
        }
        else
        {
            throw new InvalidOperationException($"Failed to execute {nameof(UnparkAsync)} connected={Connected}");
        }
    }

    public ValueTask StartPulseGuideAsync(GuideDirection direction, TimeSpan duration, CancellationToken cancellationToken)
    {
        if (Connected && CanPulseGuide)
        {
            return SafeValueTask(() => _telescope.PulseGuide((int)direction, (int)duration.TotalMilliseconds));
        }
        else
        {
            throw new InvalidOperationException($"Failed to execute {nameof(StartPulseGuideAsync)} connected={Connected}");
        }
    }

    public async ValueTask SyncRaDecAsync(double ra, double dec, CancellationToken cancellationToken)
    {
        // prevent syncs on other side of meridian (most mounts do not support that).
        if (Connected
            && CanSync
            && await IsTrackingAsync(cancellationToken)
            && !await AtParkAsync(cancellationToken)
            && await DestinationSideOfPierAsync(ra, dec, cancellationToken) == await GetSideOfPierAsync(cancellationToken))
        {
            // A sync the mount refused is told: taken for done, the next slew was corrected by an offset the mount never got.
            await SafeValueTask(() => _telescope.SyncToCoordinates(ra, dec));
        }
        else
        {
            throw new InvalidOperationException($"Failed to execute {nameof(SyncRaDecAsync)} connected={Connected}");
        }
    }

    public ValueTask AbortSlewAsync(CancellationToken cancellationToken)
    {
        if (Connected)
        {
            return SafeValueTask(() => _telescope.AbortSlew());
        }
        else
        {
            throw new InvalidOperationException($"Failed to execute {nameof(AbortSlewAsync)} connected={Connected}");
        }
    }

    public bool CanMoveAxis(TelescopeAxis axis) => SafeGet(() => _telescope.CanMoveAxis((int)axis), false);

    public IReadOnlyList<AxisRate> AxisRates(TelescopeAxis axis)
        => SafeGet(() => ReadAxisRates(axis), Array.Empty<AxisRate>());

    private IReadOnlyList<AxisRate> ReadAxisRates(TelescopeAxis axis)
    {
        // ASCOM ITelescope.AxisRates(axis) returns an IAxisRates collection:
        //   Count: int
        //   Item(i)  (1-indexed): IRate { Minimum, Maximum }
        using var rates = _telescope.AxisRates((int)axis);
        var count = rates.GetInt("Count");
        if (count <= 0)
        {
            return [];
        }

        var result = new AxisRate[count];
        for (int i = 1; i <= count; i++)
        {
            using var rate = rates.GetPropertyDispatch("Item", i);
            result[i - 1] = new AxisRate(rate.GetDouble("Minimum"), rate.GetDouble("Maximum"));
        }
        return result;
    }

    public ValueTask MoveAxisAsync(TelescopeAxis axis, double rate, CancellationToken cancellationToken)
    {
        if (!Connected)
        {
            throw new InvalidOperationException($"Failed to execute {nameof(MoveAxisAsync)} connected={Connected}");
        }
        // Rate == 0 means "stop the axis" and is always permitted; any non-zero rate requires CanMoveAxis.
        if (rate != 0.0 && !CanMoveAxis(axis))
        {
            throw new InvalidOperationException($"Driver does not support MoveAxis on {axis}");
        }
        return SafeValueTask(() => _telescope.MoveAxis((int)axis, rate));
    }

    // The COM TargetRightAscension/TargetDeclination properties throw an ASCOM
    // ValueNotSet exception until a target has actually been assigned (e.g. by a
    // SlewToCoordinates call). SafeGet swallows that and returns NaN, so callers see
    // "no target set" as NaN rather than an exception.
    public ValueTask<double> GetTargetRightAscensionAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult(SafeGet(() => _telescope.TargetRightAscension, double.NaN));

    public ValueTask<double> GetTargetDeclinationAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult(SafeGet(() => _telescope.TargetDeclination, double.NaN));
}

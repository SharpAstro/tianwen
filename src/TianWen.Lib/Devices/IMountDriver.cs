using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.SOFA;
using static TianWen.Lib.Astrometry.CoordinateUtils;
using TianWen.Lib.Extensions;
using TianWen.Lib.Sequencing;

namespace TianWen.Lib.Devices;

public interface IMountDriver : IDeviceDriver
{
    bool CanSetTracking { get; }

    bool CanSetSideOfPier { get; }

    bool CanSetRightAscensionRate { get; }

    bool CanSetDeclinationRate { get; }

    bool CanSetGuideRates { get; }

    bool CanPulseGuide { get; }

    /// <summary>
    /// True when an RA pulse and a Dec pulse may be in flight at the same time.
    /// </summary>
    /// <remarks>
    /// <para><b>ASCOM has no word for this</b>, which is why it is ours. There is
    /// <see cref="CanPulseGuide"/> and nothing about simultaneity, so an arbitrary ASCOM or Alpaca
    /// driver may legally throw on the second axis while the first is still running. Anything we
    /// cannot verify answers <see langword="false"/>: the cost of being wrong that way is one guide
    /// frame taking `raMs + decMs` instead of `max(raMs, decMs)`, while the cost of being wrong the
    /// other way is a thrown pulse mid-guide.</para>
    ///
    /// <para>Hardware that CAN generally has independent motors or independent signal lines -- Synta
    /// boards address RA and Dec as separate axes, LX200 <c>:Mgd</c> pulses overlap by design, and
    /// an ST-4 port is four separate relay lines.</para>
    ///
    /// <para>Only the two-axis overload of the guider's <c>PulseGuideAsync</c> reads this, and it is
    /// the only thing that should: the fallback belongs in one place next to the decision, not in
    /// every caller that might pulse two axes.</para>
    /// </remarks>
    bool CanPulseGuideSimultaneously { get; }

    bool CanPark { get; }

    bool CanSetPark { get; }

    bool CanUnpark { get; }

    /// <summary>
    /// Whether the mount can go to its home position by itself: counterweight down, pointing at the celestial pole. A goto
    /// to the pole is that move (<see cref="MountGoto.IsSitesCelestialPole"/>), since a pole has no right ascension.
    /// </summary>
    bool CanFindHome => false;

    /// <summary>Goes to the home position and returns once the mount reports itself there.</summary>
    ValueTask FindHomeAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("This mount cannot go home by itself");

    /// <summary>Makes where the mount points now its park position, where <see cref="CanSetPark"/>.</summary>
    ValueTask SetParkAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("This mount cannot set its park position");

    bool CanSlew { get; }

    bool CanSlewAsync { get; }

    bool CanSync { get; }

    bool CanMoveAxis(TelescopeAxis axis);

    /// <summary>
    /// Whether the mount supports triggering a camera shutter release port.
    /// </summary>
    bool CanCameraSnap => false;

    /// <summary>
    /// Determine the rates at which the telescope may be moved about the specified axis by the <see cref="MoveAxisAsync(TelescopeAxis, double, CancellationToken)"> method.
    /// </summary>
    /// <param name="axis"></param>
    /// <returns>axis rates in degrees per second</returns>
    IReadOnlyList<AxisRate> AxisRates(TelescopeAxis axis);

    /// <summary>
    /// Start or stop motion of the mount about the given mechanical axis at the given angular rate.
    /// </summary>
    /// <param name="axis">Which axis to move</param>
    /// <param name="rate">One of <see cref="AxisRates(TelescopeAxis)"/> or 0 to stop/></param>
    ValueTask MoveAxisAsync(TelescopeAxis axis, double rate, CancellationToken cancellationToken);

    ValueTask<TrackingSpeed> GetTrackingSpeedAsync(CancellationToken cancellationToken);

    ValueTask SetTrackingSpeedAsync(TrackingSpeed value, CancellationToken cancellationToken);

    IReadOnlyList<TrackingSpeed> TrackingSpeeds { get; }

    EquatorialCoordinateType EquatorialSystem { get; }

    ValueTask<AlignmentMode> GetAlignmentAsync(CancellationToken cancellationToken);

    ValueTask<bool> IsTrackingAsync(CancellationToken cancellationToken);

    ValueTask SetTrackingAsync(bool tracking, CancellationToken cancellationToken);

    ValueTask<bool> AtHomeAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Whether the mount stands at its park position. False while it is on its way there; true from before <see cref="IsSlewingAsync(CancellationToken)"/> turns false, as
    /// ASCOM has it. A driver that cannot tell answers false.
    /// </summary>
    ValueTask<bool> AtParkAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Whether <see cref="AtParkAsync"/> can ever say that the mount is parked. The LX200 command set has no word for it, so for such a mount "not parked" says nothing of
    /// where it stands.
    /// </summary>
    bool CanSayItIsParked => true;

    /// <summary>
    /// Async parking of the mount, will cause <see cref="IsSlewingAsync(CancellationToken)"/> to be  <see langword="true"/>. Some drivers return once it is parked (OnStep's),
    /// others at once: <see cref="MountPark"/> waits for either.
    /// </summary>
    ValueTask ParkAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Async unparking of the mount, will cause <see cref="IsSlewingAsync(CancellationToken)"/> to be  <see langword="true"/>.
    /// Will throw an exception if <see cref="CanUnpark"/> is <see langword="false"/>.
    /// </summary>
    ValueTask UnparkAsync(CancellationToken cancellationToken);

    /// <summary>
    /// STARTS moving the mount in the specified angular direction for the specified time
    /// (<paramref name="duration"/>), and returns once the hardware has been commanded -- NOT once
    /// the pulse has finished.
    /// The directions are in the Equatorial coordinate system only, regardless of the mount’s <see cref="GetAlignmentAsync(CancellationToken)"/>. The distance moved depends on the <see cref="GetGuideRateDeclinationAsync(CancellationToken)"/> and <see cref="GetGuideRateRightAscensionAsync(CancellationToken)"/>,
    /// as well as <paramref name="duration"/>.
    /// </summary>
    /// <remarks>
    /// <para><b>The contract, which the name exists to state:</b> the pulse continues after this
    /// returns, and <see cref="IsPulseGuidingAsync(CancellationToken)"/> reports whether one is
    /// still running. <b>It must already answer <see langword="true"/> when this returns</b> -- a
    /// flag raised after the starter returns leaves a window in which a caller sees "no pulse in
    /// flight" for a pulse that has been issued, which is the whole of GSServer's #109. A caller
    /// that needs the pulse to have FINISHED waits on that property; a caller that does not is free
    /// to start the other axis meanwhile.</para>
    ///
    /// <para><b>Why this is not called <c>PulseGuideAsync</c> any more.</b> That name says nothing
    /// about when it returns, and the implementations quietly disagreed: ASCOM, Alpaca, the ST-4
    /// relay path and the fakes returned once commanded, while
    /// <c>SkywatcherMountDriverBase</c> blocked for the whole duration -- so RA and Dec guide
    /// corrections serialised on exactly one mount family and nowhere else. A name that describes
    /// the moment of return makes a blocking implementation obviously wrong at the point somebody
    /// writes one, which no amount of documentation on the old name achieved.</para>
    ///
    /// <para>Blocking is not a silly choice a driver author made: Synta motor boards have no
    /// "pulse for N ms" primitive, so the driver must send the <c>:I</c> restore or the <c>:K</c>
    /// itself and SOMETHING has to hold the duration. Under this contract that something is the
    /// driver's own background task, never the caller's await.</para>
    ///
    /// <para>Simultaneous RA+Dec pulsing is a separate question this contract does not answer.
    /// ASCOM has <c>CanPulseGuide</c> and no vocabulary for simultaneity, so a driver may legally
    /// refuse a second axis while the first is running; callers that overlap must ask first.</para>
    /// </remarks>
    /// <param name="direction">equatorial direction</param>
    /// <param name="duration">Duration (will be rounded to nearest millisecond internally)</param>
    ValueTask StartPulseGuideAsync(GuideDirection direction, TimeSpan duration, CancellationToken cancellationToken);

    /// <summary>
    /// True if slewing as a result of <see cref="BeginSlewRaDecAsync(double, double, CancellationToken)"/> or <see cref="BeginSlewHourAngleDecAsync(double, double, CancellationToken)"/>.
    /// </summary>
    ValueTask<bool> IsSlewingAsync(CancellationToken cancellationToken);

    /// <summary>
    /// True when a pulse guide command is still on-going (<see cref="StartPulseGuideAsync(GuideDirection, TimeSpan, CancellationToken)"/>
    /// </summary>
    ValueTask<bool> IsPulseGuidingAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Read a secular rate of change to the mount's <see cref="GetRightAscensionAsync(CancellationToken)"/> (seconds of RA per sidereal second).
    /// https://ascom-standards.org/newdocs/trkoffset-faq.html#trkoffset-faq
    /// </summary>
    ValueTask<double> GetRightAscensionRateAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Set a secular rate of change to the mount's <see cref="GetRightAscensionAsync(CancellationToken)"/> (seconds of RA per sidereal second).
    /// https://ascom-standards.org/newdocs/trkoffset-faq.html#trkoffset-faq
    /// </summary>
    ValueTask SetRightAscensionRateAsync(double value, CancellationToken cancellationToken);

    /// <summary>
    /// Read a secular rate of change to the mount's <see cref="GetDeclinationAsync(CancellationToken)"/> in arc seconds per UTC (SI) second.
    /// https://ascom-standards.org/newdocs/trkoffset-faq.html#trkoffset-faq
    /// </summary>
    ValueTask<double> GetDeclinationRateAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Set a secular rate of change to the mount's <see cref="GetDeclinationAsync(CancellationToken)"/> in arc seconds per UTC (SI) second.
    /// https://ascom-standards.org/newdocs/trkoffset-faq.html#trkoffset-faq
    /// </summary>
    ValueTask SetDeclinationRateAsync(double value, CancellationToken cancellationToken);

    /// <summary>
    /// Get the current rate of change of <see cref="GetRightAscensionAsync(CancellationToken)"/> (deg/sec) for guiding, typically via <see cref="StartPulseGuideAsync(GuideDirection, TimeSpan, CancellationToken)"/>.
    /// <list type="bullet">
    /// <item>This is the rate for both hardware/relay guiding and for <see cref="StartPulseGuideAsync(GuideDirection, TimeSpan, CancellationToken)"/></item>
    /// <item>The mount may not support separate right ascension and declination guide rates. If so, setting either rate must set the other to the same value.</item>
    /// <item>This value must be set to a default upon startup.</item>
    /// </list>
    /// </summary>
    ValueTask<double> GetGuideRateRightAscensionAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Set the current rate of change of <see cref="GetRightAscensionAsync(CancellationToken)"/> (deg/sec) for guiding, typically via <see cref="StartPulseGuideAsync(GuideDirection, TimeSpan, CancellationToken)"/>.
    /// </summary>
    ValueTask SetGuideRateRightAscensionAsync(double value, CancellationToken cancellationToken);

    /// <summary>
    /// Get the current rate of change of <see cref="GetDeclinationAsync(CancellationToken)"/> (deg/sec) for guiding, typically via <see cref="StartPulseGuideAsync(GuideDirection, TimeSpan, CancellationToken)"/>.
    /// <list type="bullet">
    /// <item>This is the rate for both hardware/relay guiding and for <see cref="StartPulseGuideAsync(GuideDirection, TimeSpan, CancellationToken)"/></item>
    /// <item>The mount may not support separate right ascension and declination guide rates. If so, setting either rate must set the other to the same value.</item>
    /// <item>This value must be set to a default upon startup.</item>
    /// </list>
    /// </summary>
    ValueTask<double> GetGuideRateDeclinationAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Set the current rate of change of <see cref="GetDeclinationAsync(CancellationToken)"/> (deg/sec) for guiding, typically via <see cref="StartPulseGuideAsync(GuideDirection, TimeSpan, CancellationToken)"/>.
    /// </summary>
    ValueTask SetGuideRateDeclinationAsync(double value, CancellationToken cancellationToken);

    /// <summary>
    /// Stops all movement due to slew (might revert to previous tracking mode).
    /// </summary>
    ValueTask AbortSlewAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Slews to given equatorial coordinates (RA, Dec) in the mounts native epoch, <see cref="EquatorialSystem"/>.
    /// </summary>
    /// <param name="ra">RA in hours (0..24)</param>
    /// <param name="dec">Declination in degrees (-90..90)</param>
    ValueTask BeginSlewRaDecAsync(double ra, double dec, CancellationToken cancellationToken);

    /// <summary>
    /// Slews to given equatorial coordinates (HA, Dec) in the mounts native epoch, <see cref="EquatorialSystem"/>.
    /// Uses current <see cref="GetSiderealTimeAsync(CancellationToken)"/> to convert to RA.
    /// Succeeds if <see cref="Connected"/> and <see cref="BeginSlewRaDecAsync(double, double, CancellationToken)"/> succeeds.
    /// </summary>
    /// <param name="ha">HA in hours (-12..12), as returned by <see cref="GetHourAngleAsync(CancellationToken)"/></param>
    /// <param name="dec">Declination in degrees (-90..90)</param>
    /// <returns>Completed task if slewing was started successfully</returns>
    async ValueTask BeginSlewHourAngleDecAsync(double ha, double dec, CancellationToken cancellationToken)
    {
        if (!Connected)
        {
            throw new InvalidOperationException("Device is not connected");
        }

        if (double.IsNaN(ha) || ha is < -12 or > 12)
        {
            throw new ArgumentException("Hour angle must be in [-12..12]", nameof(ha));
        }

        if (double.IsNaN(dec) || dec is < -90 or > 90)
        {
            throw new ArgumentException("Declination must be in [-90..90]", nameof(dec));
        }

        await BeginSlewRaDecAsync(ConditionRA(await this.ReadStatusAsync(GetSiderealTimeAsync, cancellationToken) - ha), dec, cancellationToken);
    }

    /// <summary>
    /// Syncs to given equatorial coordinates (RA, Dec) in the mounts native epoch, <see cref="EquatorialSystem"/>.
    /// Can still throw exceptions when underlying implementation prohibits syncing.
    /// </summary>
    /// <param name="ra">RA in hours (0..24)</param>
    /// <param name="dec">Declination in degrees (-90..90)</param>
    ValueTask SyncRaDecAsync(double ra, double dec, CancellationToken cancellationToken);

    /// <summary>
    /// Calls <see cref="SyncRaDecAsync(double, double, CancellationToken)"/> by first transforming J2000 coordinates to native ones using <see cref="TryTransformJ2000ToMountNativeAsync(Transform, double, double, bool, CancellationToken)"/>.
    /// </summary>
    /// <param name="ra">RA in hours (0..24)</param>
    /// <param name="dec">Declination in degrees (-90..90)</param>
    async ValueTask SyncRaDecJ2000Async(double ra, double dec, CancellationToken cancellationToken)
    {
        if (!Connected)
        {
            throw new InvalidOperationException("Device is not connected");
        }

        if (!CanSync)
        {
            throw new InvalidOperationException("Device does not support syncing");
        }

        if (await this.ReadStatusAsync(TryGetTransformAsync, cancellationToken) is not { } transform)
        {
            throw new InvalidOperationException("Failed intialize coordinate transform function");
        }

        if (await TryTransformJ2000ToMountNativeAsync(transform, ra, dec, updateTime: false, cancellationToken) is { } nativeCoords)
        {
            await SyncRaDecAsync(nativeCoords.RaMount, nativeCoords.DecMount, cancellationToken);
        }
        else
        {
            throw new InvalidOperationException($"Failed to transform {HoursToHMS(ra)}, {DegreesToDMS(dec)} to device native coordinate system");
        }
    }

    /// <summary>
    /// The UTC date/time of the telescope's internal clock.
    /// Must be initalised via <see cref="SetUTCDateAsync(DateTime, CancellationToken)"/> from system time if no internal clock is supported.
    /// <see cref="ITimeProvider"/>.
    /// </summary>
    ValueTask<DateTime?> TryGetUTCDateFromMountAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The UTC date/time of the telescope's internal clock.
    /// Must be initalised from system time if no internal clock is supported.
    /// <see cref="ITimeProvider"/>.
    /// </summary>
    ValueTask SetUTCDateAsync(DateTime dateTime, CancellationToken cancellationToken);

    /// <summary>
    /// Returns true iff time was updated via <see cref="SetUTCDateAsync(DateTime, CancellationToken)"/>.
    /// Will be equal to <see cref="ITimeProvider"/> if true.
    /// </summary>
    bool TimeIsSetByUs { get; }

    /// <summary>
    /// Get side of pier as an indicator of pointing state/meridian flip indicator.
    /// </summary>
    ValueTask<PointingState> GetSideOfPierAsync(CancellationToken cancellationToken);

    /// <summary>
    /// How <see cref="GetSideOfPierAsync"/> knows its answer. Defaults to
    /// <see cref="PointingStateSource.Computed"/> so that a driver which has not said reports the WEAKER
    /// claim: the mount safety limit then ignores the state and falls back to its hour-angle tier, which
    /// can stop a flipped rig too early but can never be silenced. Override with
    /// <see cref="PointingStateSource.Measured"/> only when the state comes from the mount itself.
    /// The flip logic keeps reading <see cref="GetSideOfPierAsync"/> either way: a computed state IS
    /// the right input for "would a slew to here flip".
    /// </summary>
    PointingStateSource PointingStateSource => PointingStateSource.Computed;


    /// <summary>
    /// Force a flip of the mount, if <see cref="CanSetSideOfPier"></see> is supported.
    /// </summary>
    ValueTask SetSideOfPierAsync(PointingState pointingState, CancellationToken cancellationToken);

    /// <summary>
    /// Predict side of pier for German equatorial mounts.
    /// </summary>
    /// <param name="ra">The destination right ascension(hours)</param>
    /// <param name="dec">The destination declination (degrees, positive North)</param>
    /// <returns></returns>
    ValueTask<PointingState> DestinationSideOfPierAsync(double ra, double dec, CancellationToken cancellationToken);

    /// <summary>
    /// Uses <see cref="DestinationSideOfPierAsync(double, double, CancellationToken)"/> and equatorial coordinates as of now (<see cref="GetRightAscensionAsync(CancellationToken)"/>, <see cref="GetDeclinationAsync(CancellationToken)"/>)
    /// To calculate the <see cref="GetSideOfPierAsync(CancellationToken)"/> that the telescope should be on if one where to slew there now.
    /// </summary>
    async ValueTask<PointingState> GetExpectedSideOfPierAsync(CancellationToken cancellationToken)
    {
        if (Connected)
        {
            return await DestinationSideOfPierAsync(await GetRightAscensionAsync(cancellationToken), await GetDeclinationAsync(cancellationToken), cancellationToken);
        }
        else
        {
            return PointingState.Unknown;
        }
    }

    /// <summary>
    /// The current hour angle, using <see cref="GetRightAscensionAsync(CancellationToken)"/> and <see cref="GetSiderealTimeAsync(CancellationToken)"/>, (-12,12).
    /// </summary>
    ValueTask<double> GetHourAngleAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The local apparent sidereal time from the telescope's internal clock (hours, sidereal).
    /// </summary>
    ValueTask<double> GetSiderealTimeAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Gets the right ascension (hours) of the telescope's current equatorial coordinates, in the coordinate system given by the <see cref="EquatorialSystem"/> property.
    /// </summary>
    ValueTask<double> GetRightAscensionAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The declination (degrees) of the telescope's current equatorial coordinates, in the coordinate system given by the <see cref="EquatorialSystem"/> property.
    /// </summary>
    ValueTask<double> GetDeclinationAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Gets the raw encoder position for the specified axis, if supported by the mount.
    /// Encoder ticks are hardware-specific integers; useful for training ML models
    /// that need repeatable mechanical state rather than computed sky coordinates.
    /// </summary>
    /// <param name="axis">Which mechanical axis to query.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Encoder position in ticks, or null if the mount does not expose encoder data.</returns>
    ValueTask<long?> GetAxisPositionAsync(TelescopeAxis axis, CancellationToken cancellationToken)
        => ValueTask.FromResult<long?>(null);

    /// <summary>
    /// The MECHANICAL angle of an axis, in degrees from the mount's home position, folded into
    /// (-180, 180]; <see langword="null"/> when the driver cannot model the axis (no encoders, an
    /// alt-az mode, a protocol that only speaks sky coordinates).
    /// </summary>
    /// <remarks>
    /// <para><b>Angle, not steps, and the driver owns the convention.</b> Home is the counterweight-down,
    /// tube-at-the-pole position of a German equatorial (GSServer <c>HomeAxisX/Y = 90</c>). The
    /// <see cref="TelescopeAxis.Primary"/> angle is hemisphere-corrected so that positive means "turned in
    /// the tracking direction from home" in both hemispheres: in the Normal pointing state it equals
    /// <c>(HA - 6 h) x 15</c>, through the pole <c>(HA + 6 h) x 15</c>. The <see cref="TelescopeAxis.Seconary"/>
    /// angle is positive in the straight (Normal) half and negative through the pole. A caller therefore
    /// never sees steps, CPR or the southern mirroring -- the re-derivation <c>StepsToRa</c> exists to
    /// prevent, which <see cref="GetAxisPositionAsync"/>'s raw ticks would force on every consumer.</para>
    ///
    /// <para><b>The one consumer contract:</b> <c>|primary| - 90</c> is how far the counterweight is above
    /// horizontal, in degrees, whatever the pointing state. That is the quantity the meridian safety limit
    /// is about, and it is read here with no dependence on the clock, the site or the pointing state a
    /// sync believed -- a wrong longitude shifts the hour angle by hours while the axis has not moved.
    /// It IS relative to the encoders' home, so a mount powered on off home, or synced to a wrong
    /// solution, reports an angle wrong by exactly that much; no software can see that.</para>
    /// </remarks>
    ValueTask<double?> GetAxisAngleAsync(TelescopeAxis axis, CancellationToken cancellationToken)
        => ValueTask.FromResult<double?>(null);

    /// <summary>
    /// The mount lost its position (its power, on a SkyWatcher: the encoders read home while it still stands where it was),
    /// with the position it last knew; <see langword="null"/> while the position is known, and always for a driver that cannot
    /// tell. While it is set the driver refuses a goto, Home, park and a move, keeps stop and tracking off, and gives no
    /// <see cref="GetAxisAngleAsync"/>, until <see cref="RestorePositionAsync"/> or a sync to a plate solve restores it (#1954).
    /// </summary>
    MountPositionLoss? PositionLoss => null;

    /// <summary>
    /// Whether the driver finds out itself that the mount lost its position (<see cref="PositionLoss"/>). A run looks where any other mount points once its
    /// connection was opened again, before it sends it anywhere.
    /// </summary>
    bool NoticesPositionLoss => false;

    /// <summary>
    /// Restores the position of a mount that lost it (<see cref="PositionLoss"/>): the operator's word for where the mount is.
    /// A sync to a plate solve (<see cref="SyncRaDecAsync"/>) restores it as well.
    /// </summary>
    ValueTask RestorePositionAsync(MountPositionRestore how, CancellationToken cancellationToken)
        => throw new InvalidOperationException($"{Name} has not lost its position");

    /// <summary>
    /// Gets the number of encoder steps per single worm gear rotation for the specified axis.
    /// This is the PE period in encoder ticks: <c>CPR / wormTeeth</c>.
    /// Used together with <see cref="GetAxisPositionAsync"/> to compute worm gear PE phase
    /// for predictive periodic error correction in the neural guider.
    /// </summary>
    /// <param name="axis">Which mechanical axis to query.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Steps per worm rotation, or 0 if unknown (mount doesn't expose encoder data or worm teeth count is unknown).</returns>
    ValueTask<uint> GetWormPeriodStepsAsync(TelescopeAxis axis, CancellationToken cancellationToken)
        => ValueTask.FromResult(0u);

    /// <summary>
    /// Gets the right ascension (hours) of the telescope's intended right ascension, in the coordinate system given by the <see cref="EquatorialSystem"/> property.
    /// </summary>
    ValueTask<double> GetTargetRightAscensionAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Gets declination (degrees) of the telescope's intended declination, in the coordinate system given by the <see cref="EquatorialSystem"/> property.
    /// </summary>
    ValueTask<double> GetTargetDeclinationAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The elevation above mean sea level (meters) of the site at which the telescope is located.
    /// </summary>
    ValueTask<double> GetSiteElevationAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Set elevation 
    /// </summary>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    ValueTask SetSiteElevationAsync(double elevation, CancellationToken cancellationToken);

    /// <summary>
    /// The geodetic(map) latitude (degrees, positive North, WGS84) of the site at which the telescope is located.
    /// </summary>
    ValueTask<double> GetSiteLatitudeAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Sets the latitude for the site.
    /// </summary>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <returns></returns>
    ValueTask SetSiteLatitudeAsync(double latitude, CancellationToken cancellationToken);

    /// <summary>
    /// The longitude (degrees, positive East, WGS84) of the site at which the telescope is located.
    /// </summary>
    ValueTask<double> GetSiteLongitudeAsync(CancellationToken cancellationToken);
    
    ValueTask SetSiteLongitudeAsync(double longitude, CancellationToken cancellationToken);

    /// <summary>
    /// Initialises a <see cref="Transform"/> using the standard-atmosphere refraction inputs
    /// (<see cref="SiteConditions.Standard"/>). Pressure is left unset so the transform derives it
    /// barometrically from the site elevation -- more accurate at altitude than a flat 1010 hPa.
    /// Prefer the <see cref="TryGetTransformAsync(SiteConditions, CancellationToken)"/> overload
    /// when live weather conditions are available.
    /// </summary>
    /// <returns>Initialized transform or null if not connected/date time could not be established.</returns>
    ValueTask<Transform?> TryGetTransformAsync(CancellationToken cancellationToken)
        => TryGetTransformAsync(SiteConditions.Standard, cancellationToken);

    /// <summary>
    /// Initialises a <see cref="Transform"/> applying the resolved <paramref name="conditions"/>
    /// (live weather / standard atmosphere) for refraction. See <see cref="SiteConditions.ApplyTo"/>.
    /// </summary>
    /// <returns>Initialized transform, or null if the mount is not connected, or its date and time or its site
    /// could not be established.</returns>
    async ValueTask<Transform?> TryGetTransformAsync(SiteConditions conditions, CancellationToken cancellationToken)
    {
        if (!Connected || await TryGetUTCDateFromMountAsync(cancellationToken) is not { } utc)
        {
            return null;
        }

        // No site, no transform. One built on a NaN site throws the first time anything asks it for sidereal
        // time, which is later and further from the cause: a mount never given a site, part-way through being
        // given one (#798).
        var latitude = await GetSiteLatitudeAsync(cancellationToken);
        var longitude = await GetSiteLongitudeAsync(cancellationToken);
        if (double.IsNaN(latitude) || double.IsNaN(longitude))
        {
            return null;
        }

        var transform = new Transform(TimeProvider)
        {
            SiteElevation = await GetSiteElevationAsync(cancellationToken) is var elev && !double.IsNaN(elev) ? elev : 0,
            SiteLatitude = latitude,
            SiteLongitude = longitude,
            DateTime = utc,
            Refraction = true // TODO assumes that driver does not support/do refraction
        };
        conditions.ApplyTo(transform);
        return transform;
    }

    /// <summary>
    /// Not reentrant if using a shared <paramref name="transform"/>.
    /// </summary>
    /// <param name="transform"></param>
    /// <param name="raMount"></param>
    /// <param name="decMount"></param>
    /// <returns>transformed coordinates on success</returns>
    async ValueTask<(double RaMount, double DecMount, double Az, double Alt)?> TryTransformJ2000ToMountNativeAsync(Transform transform, double raJ2000, double decJ2000, bool updateTime, CancellationToken cancellationToken)
    {
        if (Connected && updateTime && await TryGetUTCDateFromMountAsync(cancellationToken) is { } utc)
        {
            transform.DateTime = utc;
        }
        else if (updateTime || !Connected)
        {
            return null;
        }

        transform.SetJ2000(raJ2000, decJ2000);
        transform.Refresh();

        var (raMount, decMount) = EquatorialSystem switch
        {
            EquatorialCoordinateType.J2000 => (transform.RAJ2000, transform.DecJ2000),
            EquatorialCoordinateType.Topocentric => (transform.RAApparent, transform.DECApparent),
            _ => (double.NaN, double.NaN)
        };
        var az = transform.AzimuthTopocentric;
        var alt = transform.ElevationTopocentric;

        if (!double.IsNaN(raMount) && !double.IsNaN(decMount) && !double.IsNaN(az) && !double.IsNaN(alt))
        {
            return (raMount, decMount, az, alt);
        }
        else
        {
            return null;
        }
    }

    /// <summary>
    /// Returns the mount's current pointing in J2000 equatorial coordinates.
    /// For mounts reporting in J2000 natively (<see cref="EquatorialSystem"/> == <see cref="EquatorialCoordinateType.J2000"/>)
    /// the native values are returned directly with no <paramref name="transform"/> usage.
    /// For topocentric mounts (LX200, OnStep, SkyWatcher, most ASCOM) the caller-supplied
    /// <see cref="Transform"/> is used to convert via SOFA; see <see cref="Transform.SetTopocentric"/>
    /// and <see cref="Transform.RAJ2000"/> / <see cref="Transform.DecJ2000"/>.
    /// </summary>
    /// <param name="transform">Caller-owned transform; reusing the same instance across calls
    /// avoids re-reading site coordinates and atmospheric parameters. Not re-entrant if shared.</param>
    /// <param name="updateTime">If true, refresh <see cref="Transform.DateTime"/> from the mount's
    /// UTC clock before converting (one extra hardware read). Pass false when the caller already
    /// keeps the transform's time fresh in-band.</param>
    /// <returns>(RaJ2000 hours, DecJ2000 degrees) or null if unavailable (not connected, native
    /// read failed, unsupported <see cref="EquatorialSystem"/>).</returns>
    async ValueTask<(double RaJ2000, double DecJ2000)?> GetRaDecJ2000Async(Transform transform, bool updateTime, CancellationToken cancellationToken)
    {
        if (!Connected)
        {
            return null;
        }

        var raNative = await GetRightAscensionAsync(cancellationToken);
        var decNative = await GetDeclinationAsync(cancellationToken);

        if (double.IsNaN(raNative) || double.IsNaN(decNative))
        {
            return null;
        }

        // Mount already reports J2000: no conversion needed, skip the Transform entirely.
        if (EquatorialSystem == EquatorialCoordinateType.J2000)
        {
            return (raNative, decNative);
        }

        if (EquatorialSystem != EquatorialCoordinateType.Topocentric)
        {
            return null;
        }

        if (updateTime)
        {
            if (await TryGetUTCDateFromMountAsync(cancellationToken) is not { } utc)
            {
                return null;
            }
            transform.DateTime = utc;
        }

        return EquatorialFrameConversion.TopocentricToJ2000(transform, raNative, decNative);
    }

    /// <summary>
    /// One-shot convenience over <see cref="GetRaDecJ2000Async(Transform, bool, CancellationToken)"/>:
    /// builds a fresh <see cref="Transform"/> (site + mount UTC) per call. Use this anywhere the
    /// mount's pointing feeds a J2000 quantity: a <see cref="Target"/> stamp, a plate-solve
    /// search origin, a catalog projection centre. Treating the NATIVE read as J2000 is off by
    /// precession (~22' in 2026 for topocentric mounts); enough to wedge plate-solve centering
    /// in a sync/re-slew loop that never converges. Prefer the Transform-reusing overload on
    /// per-frame hot paths.
    /// </summary>
    async ValueTask<(double RaJ2000, double DecJ2000)?> GetRaDecJ2000Async(CancellationToken cancellationToken)
        => await TryGetTransformAsync(cancellationToken) is { } transform
            ? await GetRaDecJ2000Async(transform, updateTime: false, cancellationToken)
            : null;

    /// <summary>
    /// Checks whether the mount is still on the same side of the meridian as when the slew started.
    /// Uses hour angle comparison with a deadband to detect clear meridian crossings, which works
    /// reliably across all mount types (including LX200 mounts that cannot report physical pier side).
    /// A crossing is only detected when the slew-time HA was clearly on one side (&gt; 6 min from meridian)
    /// and the current HA is clearly on the opposite side. A mount that does not say its hour angle has not been seen to
    /// cross, so the answer is yes: a caller takes no for a flip to command.
    /// </summary>
    public async Task<bool> IsOnSamePierSideAsync(double hourAngleAtSlewTime, CancellationToken cancellationToken)
    {
        var currentHourAngle = await Logger.CatchAsync(GetHourAngleAsync, cancellationToken, double.NaN);
        if (double.IsNaN(currentHourAngle))
        {
            return true;
        }

        // Only detect a meridian crossing when both the slew-time and current HA
        // are clearly on opposite sides of the meridian (beyond the deadband).
        // This avoids false positives for targets near the meridian where HA naturally drifts across zero.
        const double meridianDeadband = 0.1; // hours (~6 minutes)
        var crossedFromWestToEast = hourAngleAtSlewTime > meridianDeadband && currentHourAngle < -meridianDeadband;
        var crossedFromEastToWest = hourAngleAtSlewTime < -meridianDeadband && currentHourAngle > meridianDeadband;

        return !crossedFromWestToEast && !crossedFromEastToWest;
    }

    public async ValueTask BeginSlewToZenithAsync(TimeSpan distMeridian, CancellationToken cancellationToken)
    {
        if (!Connected)
        {
            throw new InvalidOperationException("Device is not connected");
        }

        if (!CanSlewAsync)
        {
            throw new InvalidOperationException("Device does not support slewing");
        }

        await BeginSlewHourAngleDecAsync(distMeridian.TotalHours, await this.ReadStatusAsync(GetSiteLatitudeAsync, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Begins slewing to the specified target asynchronously.
    /// </summary>
    /// <param name="target">The target to slew to, containing RA and Dec coordinates.</param>
    /// <param name="minAboveHorizonDegrees">The minimum altitude above the horizon in degrees. Default is 10 degrees.</param>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>A task that represents the asynchronous operation. The task result contains a <see cref="SlewResult"/> indicating the post-condition and hour angle at slew time.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the device is not connected or if the target cannot be transformed to mount native coordinates.</exception>
    public async Task<SlewResult> BeginSlewToTargetAsync(Target target, int minAboveHorizonDegrees = 10, CancellationToken cancellationToken = default)
    {
        var (refusal, nativeCoords) = await ResolveTargetAsync(target, minAboveHorizonDegrees, cancellationToken);
        if (refusal is { } refused)
        {
            return new SlewResult(refused, double.NaN);
        }

        var dsop = await DestinationSideOfPierAsync(nativeCoords.RaMount, nativeCoords.DecMount, cancellationToken);
        if (dsop == PointingState.Unknown)
        {
            Logger.LogError("Failed to slew {MountName} to target {TargetName} az={AZ:0.00} alt={Alt:0.00} dsop={DestinationSoP}, skipping.",
                Name, target.Name, nativeCoords.Az, nativeCoords.Alt, dsop);
            return new SlewResult(SlewPostCondition.SlewNotPossible, double.NaN);
        }

        var hourAngle = await this.ReadStatusAsync(GetHourAngleAsync, cancellationToken);
        await BeginSlewRaDecAsync(nativeCoords.RaMount, nativeCoords.DecMount, cancellationToken);

        return new SlewResult(SlewPostCondition.Slewing, hourAngle);
    }

    /// <summary>
    /// Why <paramref name="target"/> cannot be pointed at now, or <c>null</c> when it can: the coordinate transform is
    /// unavailable (<see cref="SlewPostCondition.SlewNotPossible"/>), or the target is below
    /// <paramref name="minAboveHorizonDegrees"/> (<see cref="SlewPostCondition.TargetBelowHorizonLimit"/>). The one check
    /// every pointing makes, a goto (<see cref="BeginSlewToTargetAsync"/>) and a mount that cannot goto alike
    /// (<c>Session.SlewLess.cs</c>).
    /// </summary>
    public async ValueTask<SlewPostCondition?> RefuseTargetAsync(Target target, int minAboveHorizonDegrees = 10, CancellationToken cancellationToken = default)
        => (await ResolveTargetAsync(target, minAboveHorizonDegrees, cancellationToken)).Refusal;

    private async ValueTask<(SlewPostCondition? Refusal, (double RaMount, double DecMount, double Az, double Alt) Native)> ResolveTargetAsync(
        Target target, int minAboveHorizonDegrees, CancellationToken cancellationToken)
    {
        if (await this.ReadStatusAsync(TryGetTransformAsync, cancellationToken) is not { } transform
            || await TryTransformJ2000ToMountNativeAsync(transform, target.RA, target.Dec, updateTime: false, cancellationToken) is not { } nativeCoords)
        {
            Logger.LogError("Failed to slew {MountName} to target {TargetName}, coordinate transform unavailable.", Name, target.Name);
            return (SlewPostCondition.SlewNotPossible, default);
        }

        if (nativeCoords.Alt < minAboveHorizonDegrees)
        {
            Logger.LogWarning("Target {TargetName} is below minimum altitude of {MinAlt} degrees (alt={Alt:0.00}°).",
                target.Name, minAboveHorizonDegrees, nativeCoords.Alt);
            return (SlewPostCondition.TargetBelowHorizonLimit, nativeCoords);
        }

        return (null, nativeCoords);
    }

    public ValueTask<bool> WaitForSlewCompleteAsync(CancellationToken cancellationToken)
        => WaitForSlewCompleteAsync(null, cancellationToken);

    /// <summary>
    /// Waits until the mount says that it has stopped slewing: true then, false when it is not connected, is still slewing
    /// after <see cref="IDeviceDriver.MAX_FAILSAFE"/> seconds, or was cancelled, which aborts the slew. One lost reply is asked
    /// again, never taken for the end of the slew; a mount that does not answer any more throws.
    /// </summary>
    public async ValueTask<bool> WaitForSlewCompleteAsync(Func<CancellationToken, ValueTask>? onPoll, CancellationToken cancellationToken)
    {
        var period = TimeSpan.FromMilliseconds(251);
        var maxSlewTime = TimeSpan.FromSeconds(MAX_FAILSAFE);

        if (!Connected)
        {
            return false;
        }

        // Measured on this computer's clock: a mount whose own clock does not answer can still say whether it slews.
        var started = TimeProvider.GetTimestamp();
        try
        {
            while (await this.ReadStatusAsync(IsSlewingAsync, cancellationToken)
                && TimeProvider.GetElapsedTime(started) < maxSlewTime
            )
            {
                if (onPoll is not null)
                {
                    await onPoll(cancellationToken);
                }
                await TimeProvider.SleepAsync(period, cancellationToken);
            }

            return !await this.ReadStatusAsync(IsSlewingAsync, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Not with the token that ended the wait: whatever is given that one throws before it does anything, and the mount slewed on to where nobody
            // wanted it any more.
            var mayStillSlew = true;
            try
            {
                mayStillSlew = await this.ReadStatusAsync(IsSlewingAsync, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // A read that failed is an unknown, never "it stands": the stop is sent all the same.
                Logger.LogWarning(ex, "{Mount} does not say whether it still slews after the wait was cancelled, and is told to stop: {Message}", Name, ex.Message);
            }

            if (mayStillSlew)
            {
                // Asked again like a read, as at a mount's limit (MountLimitAction): a stop may be sent as often as it takes.
                await ResilientCall.InvokeAsync(this, AbortSlewAsync, ResilientCallOptions.IdempotentRead with { OperationName = "stop" }, CancellationToken.None);
            }

            return false;
        }
    }

    /// <summary>
    /// Triggers the mount's built-in camera shutter release port.
    /// </summary>
    ValueTask CameraSnapAsync(CameraSnapSettings settings, CancellationToken cancellationToken)
        => throw new NotSupportedException("Camera snap not supported by this mount");

    /// <summary>
    /// Gets the current camera snap settings from the mount.
    /// </summary>
    ValueTask<CameraSnapSettings?> GetCameraSnapSettingsAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult<CameraSnapSettings?>(null);

    private bool OffersSpeed(TrackingSpeed speed)
    {
        foreach (var offered in TrackingSpeeds)
        {
            if (offered == speed)
            {
                return true;
            }
        }

        return false;
    }

    public async ValueTask<bool> EnsureTrackingAsync(TrackingSpeed speed = TrackingSpeed.Sidereal, CancellationToken cancellationToken = default)
    {
        if (speed is TrackingSpeed.None)
        {
            throw new ArgumentException("Tracking speed cannot be None", nameof(speed));
        }

        if (!Connected)
        {
            return false;
        }

        if (CanSetTracking
            && (await this.ReadStatusAsync(GetTrackingSpeedAsync, cancellationToken) != speed || !await this.ReadStatusAsync(IsTrackingAsync, cancellationToken)))
        {
            await SetTrackingSpeedAsync(speed, cancellationToken);
            await SetTrackingAsync(true, cancellationToken);
        }
        else if (!CanSetTracking && await this.ReadStatusAsync(GetTrackingSpeedAsync, cancellationToken) != speed && OffersSpeed(speed))
        {
            // A mount whose tracking cannot be switched may still take a rate: the SkyGuider Pro tracks whenever it is
            // powered, at the rate it is set to. Left as it was found, a run on one set to lunar or half-sidereal imaged
            // at that rate, since everything that sets a speed asked CanSetTracking first (#1483).
            await SetTrackingSpeedAsync(speed, cancellationToken);
        }

        return await this.ReadStatusAsync(IsTrackingAsync, cancellationToken);
    }
}

public enum SlewPostCondition
{
    Slewing = 1,
    SlewNotPossible = 2,
    TargetBelowHorizonLimit = 3
}

public record struct SlewResult(SlewPostCondition PostCondition, double HourAngleAtSlewTime);

public record struct AxisRate(double Mininum, double Maximum)
{
    public AxisRate(double Rate) : this(Rate, Rate)
    {
        // empty
    }

    public static implicit operator AxisRate(double rate) => new AxisRate(rate);
}

public enum AlignmentMode
{
    /// <summary>
    /// Altitude-Azimuth alignment.
    /// </summary>
    AltAz = 0,

    /// <summary>
    /// Polar (equatorial) mount other than German equatorial.
    /// </summary>
    Polar = 1,

    /// <summary>
    /// German equatorial mount.
    /// </summary>
    GermanPolar = 2
}

/// <remarks>
/// The numbering is TianWen's own and is NOT the wire's: ASCOM and Alpaca <c>DriveRates</c> start at
/// <c>Sidereal = 0</c>. Crossing that boundary goes through <see cref="DriveRates"/> and never a cast, or
/// a request for sidereal tracking puts the mount on lunar.
/// </remarks>
public enum TrackingSpeed
{
    None = 0,
    Sidereal = 1,
    Lunar = 2,
    Solar = 3,
    King = 4,
}

/// <summary>
/// The one mapping between <see cref="TrackingSpeed"/> and the ASCOM / Alpaca <c>DriveRates</c> integer
/// (<c>Sidereal = 0, Lunar = 1, Solar = 2, King = 3</c>), used by the ASCOM and Alpaca drivers and by
/// the hosted Alpaca plane.
/// <list type="bullet">
/// <item><see cref="TrackingSpeed.None"/> has no DriveRates value (not tracking is <c>Tracking = false</c>
/// on the wire, not a rate), so it does not map: <see cref="TryToDriveRate"/> answers false and
/// <see cref="ToDriveRate"/> throws.</item>
/// <item>A wire value outside 0..3 does not map either: <see cref="TryFromDriveRate"/> answers false and
/// <see cref="FromDriveRate"/> throws. It never becomes None or Sidereal, since either would let a
/// caller act on a rate the mount is not running.</item>
/// </list>
/// </summary>
public static class DriveRates
{
    public static bool TryToDriveRate(TrackingSpeed speed, out int driveRate)
    {
        driveRate = speed switch
        {
            TrackingSpeed.Sidereal => 0,
            TrackingSpeed.Lunar => 1,
            TrackingSpeed.Solar => 2,
            TrackingSpeed.King => 3,
            _ => -1
        };
        return driveRate >= 0;
    }

    /// <exception cref="ArgumentOutOfRangeException"><paramref name="speed"/> is None or not a defined speed.</exception>
    public static int ToDriveRate(TrackingSpeed speed)
        => TryToDriveRate(speed, out var driveRate)
            ? driveRate
            : throw new ArgumentOutOfRangeException(nameof(speed), speed, $"Tracking speed {speed} has no ASCOM DriveRates value");

    public static bool TryFromDriveRate(int driveRate, out TrackingSpeed speed)
    {
        speed = driveRate switch
        {
            0 => TrackingSpeed.Sidereal,
            1 => TrackingSpeed.Lunar,
            2 => TrackingSpeed.Solar,
            3 => TrackingSpeed.King,
            _ => TrackingSpeed.None
        };
        return speed is not TrackingSpeed.None;
    }

    /// <exception cref="ArgumentOutOfRangeException"><paramref name="driveRate"/> is not an ASCOM DriveRates value.</exception>
    public static TrackingSpeed FromDriveRate(int driveRate)
        => TryFromDriveRate(driveRate, out var speed)
            ? speed
            : throw new ArgumentOutOfRangeException(nameof(driveRate), driveRate, $"{driveRate} is not an ASCOM DriveRates value (Sidereal 0, Lunar 1, Solar 2, King 3)");
}

public enum TelescopeAxis
{
    Primary = 0,
    Seconary = 1,
    Tertiary = 2
}

public record struct CameraSnapSettings(TimeSpan ShutterTime, TimeSpan Interval, int ShotCount);
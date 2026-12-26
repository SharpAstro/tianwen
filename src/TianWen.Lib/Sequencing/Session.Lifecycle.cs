using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Guider;
using static TianWen.Lib.Astrometry.CoordinateUtils;
using TianWen.Lib.Extensions;

namespace TianWen.Lib.Sequencing;

internal partial record Session
{
    internal async ValueTask CalibrateGuiderAsync(CancellationToken cancellationToken)
    {
        // TODO: maybe slew slightly above/below 0 declination to avoid trees, etc.
        // Slew to 30 min of hour-angle EAST of the meridian (HA = -0.5h) at the celestial
        // equator: the target is approaching the meridian but has not yet crossed it, so the GEM
        // stays on its pre-flip pier side for the whole (short) calibration and the Dec guide
        // sense matches the side imaging begins on. The previous value (+0.5h) slewed WEST of the
        // meridian, already past the flip boundary onto the opposite pier side, which inverts the
        // Dec calibration sense and sits right on the ambiguous flip edge -> Dec runaway. HA is
        // LST - RA, so HA < 0 means east, i.e. before crossing (see BeginSlewHourAngleDecAsync).
        var dec = 0;
        if (MountPointsWithoutGoto)
        {
            // No goto, so the guider calibrates where the operator aimed the rig at setup; the mount guides RA only, and
            // a slew-less run never images past a flip unasked (docs/plans/slew-less-mount.md).
            _logger.LogInformation("Guider calibration: the mount cannot goto, calibrating where the rig points.");
        }
        else if (await GotoForStageAsync(
            $"where the guider calibrates (near the meridian, {DegreesToDMS(dec)} declination)",
            ct => GotoHourAngleDecAsync(-TimeSpan.FromMinutes(30).TotalHours, dec, ct),
            cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            throw new SessionFailedException(refusal);
        }

        // Plate solve and sync for accurate calibration position
        if (!await PlateSolveAndSyncAsync(0, TimeSpan.FromSeconds(5), cancellationToken))
        {
            _logger.LogWarning("Plate solve after calibration slew failed, proceeding with uncorrected pointing.");
        }

        var guider = Setup.Guider;

        // Poll guide stats in background while calibration + settle runs,
        // so the UI can show the guide graph and settle progress during this phase
        await using var statsPoller = new GuideStatsPoller(this, guider.Driver, _timeProvider, cancellationToken);

        for (var attempt = 1; ; attempt++)
        {
            // Ensure guider is in Idle state before calibration; it may still be in Looping
            // state from GuiderFocusLoopAsync during InitialRoughFocusAsync
            if (await EnsureGuidingStoppedAsync(cancellationToken).ConfigureAwait(false) is { } guiderRefusal)
            {
                throw new SessionFailedException(guiderRefusal);
            }

            if (await StartGuidingAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (MountEndsTheRun is { } reason)
            {
                throw new SessionFailedException(reason);
            }
            if (guider.Driver.Connected || attempt >= MaxSlewAttemptsPerObservation)
            {
                throw new SessionFailedException(_guidingErrors.LastOrDefault() is { } error
                    ? $"The guider did not start guiding. {error.Message.TrimEnd('.')}. Check it, then start again."
                    : $"The guider did not start guiding ({guider.Device.DisplayName}). Check that its camera is in focus and sees stars, then start again.");
            }
            _logger.LogError("Guider \"{GuiderName}\" was lost while it calibrated (attempt {Attempt} of {Max}).", guider.Driver, attempt, MaxSlewAttemptsPerObservation);
        }
    }

    /// <summary>
    /// Claims every device in <see cref="Setup"/> from the hub for the duration of a run, so nothing else
    /// can disconnect or command this rig's hardware while the run owns it.
    /// <para>
    /// <b>Why the run claims rather than the UI guarding.</b> Before this, the guards lived at five UI
    /// call sites keyed on <c>LiveSessionState.IsRunning</c> -- which is false during a flat run, invisible
    /// to the hosted API, and invisible to the Alpaca device plane. Ownership belongs to the hub because
    /// the hub is the one thing every surface shares. See
    /// <see cref="TianWen.Lib.Devices.DeviceOwnershipGate"/>.
    /// </para>
    /// <para>
    /// A host with no <see cref="IDeviceHub"/> composed (several unit-test hosts) gets an empty set and
    /// behaves exactly as before.
    /// </para>
    /// </summary>
    /// <exception cref="DeviceLeasedException">Another run already owns one of these devices; nothing is
    /// left claimed.</exception>
    private DeviceLeaseSet AcquireEquipment(string ownerLabel)
        => DeviceLeaseSet.Acquire(DeviceHub, Setup.DeviceUris(), ownerLabel);

    /// <summary>
    /// The hub this run's devices connect through (<see cref="ControllableDeviceBase{TDriver}.ConnectAsync"/>),
    /// so the node holds one driver per device; null in a host that composes none (several unit-test hosts),
    /// which then connects each wrapper's own driver as before.
    /// </summary>
    private IDeviceHub? DeviceHub => ServiceProvider.GetService<IDeviceHub>();

    /// <summary>
    /// The one site this run is on: settled once its mount is connected (<see cref="SettleSiteAsync"/>), and
    /// until then the site the request named, if any. The limit poll's altitude, the sky-flat window and the
    /// frames' site cards all read it, so nothing in a run computes on a second site.
    /// </summary>
    internal SiteCoordinates? Site => _settledSite ?? SiteCoordinates.From(Configuration.SiteLatitude, Configuration.SiteLongitude, null);

    private volatile SiteCoordinates? _settledSite;

    /// <summary>The <see cref="FailureReason"/> of a run that has no <see cref="Site"/>.</summary>
    internal const string NoSiteReason =
        "No site is known: neither the request, the mount nor the profile names one. Set the site's latitude and longitude in the profile's Equipment settings, or on the mount.";

    /// <summary>
    /// Settles <see cref="Site"/> and gives the mount that site. A site the request names is the run's,
    /// whoever else has one. Otherwise the mount's own is reconciled with the profile's under the profile's
    /// tie-breaker, the rule the GUI applies when a mount connects: a mount with no site takes the profile's,
    /// and where both have one the tie-breaker decides. Only the mount-side half is applied here; the
    /// profile's is its writer's (#798).
    /// </summary>
    /// <returns>Whether the mount was given a site.</returns>
    /// <remarks>
    /// The limit poll used to take its altitude from the configured site alone, so a run whose request named
    /// no site computed a NaN altitude all night, which <see cref="MountLimits.Evaluate"/> reads as "skip the
    /// horizon test": since #799 that was every such run on a server under the mount-wins default.
    /// </remarks>
    private async ValueTask<bool> SettleSiteAsync(IMountDriver mount, CancellationToken cancellationToken)
    {
        if (SiteCoordinates.From(Configuration.SiteLatitude, Configuration.SiteLongitude, null) is { } asked)
        {
            await mount.SetSiteAsync(asked, cancellationToken).ConfigureAwait(false);
            _settledSite = asked;
            _logger.LogInformation("Mount site synced to the requested lat={Latitude:F4}, lon={Longitude:F4}", asked.Latitude, asked.Longitude);
            return true;
        }

        var decision = await mount.ReconcileSiteAsync(Setup.ProfileSite, Setup.SiteTieBreaker, _logger, cancellationToken).ConfigureAwait(false);
        _settledSite = decision.Site;
        if (decision.Site is null)
        {
            _logger.LogWarning("No site: the request, the mount and the profile name none, so nothing that needs one can be computed, the horizon limit included.");
        }

        return decision.PushToMount;
    }

    /// <summary>
    /// <see cref="AcquireEquipment"/> with the run-entry failure protocol both callers were repeating:
    /// a conflict is a plain failure (log + <see cref="FailureReason"/> + <see cref="SessionPhase.Failed"/>),
    /// reported as <see langword="null"/> so the caller's <c>using var</c> takes the lease set straight
    /// from creation -- which is also what lets CA2000 prove the lease is disposed on every path.
    /// </summary>
    private DeviceLeaseSet? TryAcquireEquipmentForRun(string ownerLabel)
    {
        try
        {
            return AcquireEquipment(ownerLabel);
        }
        catch (DeviceLeasedException ex)
        {
            _logger.LogError(ex, "Cannot start {OwnerLabel}: equipment already owned.", ownerLabel);
            _failureReason = ex.Message;
            SetPhase(SessionPhase.Failed);
            return null;
        }
    }

    internal async ValueTask Finalise(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Executing session run finaliser: Stop guiding, stop tracking, disconnect guider, close covers, cool to ambient temp, turn off cooler, park scope.");

        var mount = Setup.Mount;
        var guider = Setup.Guider;

        // Abort any in-progress exposures immediately
        _currentActivity = "Aborting exposures\u2026";
        for (var i = 0; i < Setup.Telescopes.Length; i++)
        {
            var cam = Setup.Telescopes[i].Camera.Driver;
            // A camera that does not say what it does is told to stop as well: an exposure must not outlast the run.
            if (await CatchAsync(cam.GetCameraStateAsync, cancellationToken, CameraState.Exposing) is CameraState.Exposing)
            {
                _logger.LogInformation("Finalise: aborting exposure on camera #{CameraNumber} {CameraName}", i + 1, cam.Name);
                if (cam.CanAbortExposure)
                {
                    await CatchAsync(cam.AbortExposureAsync, cancellationToken).ConfigureAwait(false);
                }
                else if (cam.CanStopExposure)
                {
                    await CatchAsync(cam.StopExposureAsync, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        var maybeCoversClosed = null as bool?;
        var maybeCooledCamerasToAmbient = null as bool?;

        _currentActivity = "Stopping guider\u2026";
        _logger.LogInformation("Finalise: stopping guider...");
        var guiderStopped = await CatchAsync(async cancellationToken =>
        {
            await guider.Driver.StopCaptureAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
            return !await guider.Driver.IsGuidingAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        _currentActivity = "Stopping tracking\u2026";
        _logger.LogInformation("Finalise: stopping tracking...");
        // ACTUALLY stop it. This step read the tracking state and never commanded it for a long time,
        // which was invisible on any mount that can park: ASCOM's Park stops tracking by definition and
        // the SkyWatcher driver halts both axes on its way home, so the motor did come to rest and the
        // report's "Tracking stopped" line happened to be true by the end. On a mount with
        // CanPark == false -- the iOptron SkyGuider Pro is the one in the device list -- nothing in the
        // whole finaliser ever stopped the motor, so a finished session left it tracking until the
        // battery died or the payload reached the tripod.
        //
        // Reported honestly either way: command the stop when the mount has a tracking switch, then
        // report what the mount SAYS, so a tracker that cannot be commanded is not credited with a stop
        // it never made.
        var trackingStopped = await StopTrackingAtEndAsync(cancellationToken).ConfigureAwait(false);

        if (!trackingStopped)
        {
            _logger.LogWarning(
                "Finalise: {MountName} is still tracking (CanSetTracking={CanSetTracking}). A mount that "
                + "cannot be parked or commanded to stop will keep running; stop it at the hand controller.",
                mount.Driver.Name, Catch(() => mount.Driver.CanSetTracking));
        }

        if (trackingStopped)
        {
            maybeCoversClosed ??= await CatchAsync(CloseCoversAsync, cancellationToken).ConfigureAwait(false);
            maybeCooledCamerasToAmbient ??= await CatchAsync(TurnOffCameraCoolingAsync, cancellationToken).ConfigureAwait(false);
        }

        _currentActivity = "Disconnecting guider\u2026";
        _logger.LogInformation("Finalise: disconnecting guider...");
        // The node keeps the driver for the next run, and the driver kept every run that ever listened to it.
        guider.Driver.GuidingErrorEvent -= OnGuidingError;
        var guiderDisconnected = await CatchAsync(guider.Driver.DisconnectAsync, cancellationToken).ConfigureAwait(false);

        _currentActivity = "Parking mount\u2026";
        _logger.LogInformation("Finalise: parking mount...");
        var park = await ParkAtEndAsync(cancellationToken).ConfigureAwait(false);

        if (park is ParkAtEnd.Parked)
        {
            maybeCoversClosed ??= await CatchAsync(CloseCoversAsync, cancellationToken).ConfigureAwait(false);
            maybeCooledCamerasToAmbient ??= await CatchAsync(TurnOffCameraCoolingAsync, cancellationToken).ConfigureAwait(false);
        }

        _currentActivity = "Closing covers + warming cameras\u2026";
        _logger.LogInformation("Finalise: closing covers and warming cameras...");
        var coversClosed = maybeCoversClosed ??= await CatchAsync(CloseCoversAsync, cancellationToken).ConfigureAwait(false);
        var cooledCamerasToAmbient = maybeCooledCamerasToAmbient ??= await CatchAsync(TurnOffCameraCoolingAsync, cancellationToken).ConfigureAwait(false);

        if (!trackingStopped)
        {
            // The warm-up took its time, and a mount that was gone as the run ended, or gave no answer, may be back.
            trackingStopped = await StopTrackingAtEndAsync(cancellationToken).ConfigureAwait(false);
            if (trackingStopped)
            {
                _logger.LogInformation("Finalise: {MountName} is stopped now.", mount.Driver.Name);
            }
            if (park is ParkAtEnd.NotKnownWhereItPoints or ParkAtEnd.SentAndSilent)
            {
                park = await ParkAtEndAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        NoteHowTheMountIsLeft(trackingStopped, park);

        _currentActivity = "Disconnecting mount\u2026";
        _logger.LogInformation("Finalise: disconnecting mount...");
        var mountDisconnected = await CatchAsync(mount.Driver.DisconnectAsync, cancellationToken).ConfigureAwait(false);

        var shutdownReport = new Dictionary<string, bool>
        {
            ["Covers closed"] = coversClosed,
            ["Tracking stopped"] = trackingStopped,
            ["Guider stopped"] = guiderStopped,
            ["Park initiated"] = park is ParkAtEnd.SentAndSilent or ParkAtEnd.OnItsWay or ParkAtEnd.StoppedShort or ParkAtEnd.Parked,
            ["Park completed"] = park is ParkAtEnd.Parked,
            ["Camera cooler at ambient"] = cooledCamerasToAmbient,
            ["Guider disconnected"] = guiderDisconnected,
            ["Mount disconnected"] = mountDisconnected
        };

        for (var i = 0; i < Setup.Telescopes.Length; i++)
        {
            var camDriver = Setup.Telescopes[i].Camera.Driver;
            if (Catch(() => camDriver.CanGetCoolerOn))
            {
                shutdownReport[$"Camera #{(i + 1)} Cooler Off"] = await CatchAsync(async ct =>
                {
                    // Switched off unless it says it is off already.
                    if (await CatchAsync(camDriver.GetCoolerOnAsync, ct, true))
                    {
                        await camDriver.SetCoolerOnAsync(false, ct);
                    }
                    return !await camDriver.ReadStatusAsync(camDriver.GetCoolerOnAsync, ct);
                }, cancellationToken);
            }
            if (Catch(() => camDriver.CanGetCoolerPower))
            {
                shutdownReport[$"Camera #{(i + 1)} Cooler Power <= 0.1"] = await CatchAsync(async ct => await camDriver.GetCoolerPowerAsync(ct) is <= 0.1, cancellationToken);
            }
            if (Catch(() => camDriver.CanGetHeatsinkTemperature))
            {
                shutdownReport[$"Camera #{(i + 1)} Temp near ambient"] = await CatchAsync(async ct => Math.Abs(await camDriver.GetCCDTemperatureAsync(ct) - await camDriver.GetHeatSinkTemperatureAsync(ct)) < 1d, cancellationToken);
            }
        }

        if (shutdownReport.Values.Any(v => !v))
        {
            _logger.LogError("Partially failed shut-down of session: {@ShutdownReport}", shutdownReport.Select(p => p.Key + ": " + (p.Value ? "success" : "fail")));
        }
        else
        {
            _logger.LogInformation("Shutdown complete, session ended. Please turn off mount and camera cooler power.");
        }

        // Last, so the final frame stayed on show through the park and the warm-up. A preview slot holds
        // its own lease, so until here the cameras could not recycle these buffers.
        ReleaseCapturedImages();

        ValueTask<bool> CloseCoversAsync(CancellationToken cancellationToken) => MoveTelescopeCoversToStateAsync(CoverStatus.Closed, cancellationToken);

        ValueTask<bool> TurnOffCameraCoolingAsync(CancellationToken cancellationToken) =>
            Configuration.WarmCamerasOnSessionEnd
                ? CoolCamerasToAmbientAsync(Configuration.WarmupMaxRate)
                : ValueTask.FromResult(true);
    }

    #region The mount as a run ends, a night's and one of flats alike

    /// <summary>What became of the park.</summary>
    private enum ParkAtEnd
    {
        /// <summary>The mount was not sent: it cannot park, or it answers and stands, told twice.</summary>
        NotSent,

        /// <summary>The mount was not sent, since nobody knows where it points: it lost its position, or is gone, or is back and does not say.</summary>
        NotKnownWhereItPoints,

        /// <summary>The mount was sent, or was told to and gave no answer, and has not said since whether it is parked.</summary>
        SentAndSilent,

        /// <summary>The mount was sent, and said a long time later that it is not parked yet.</summary>
        OnItsWay,

        /// <summary>The mount was sent, stands, and does not say that it is parked though its driver can (<see cref="IMountDriver.CanSayItIsParked"/>).</summary>
        StoppedShort,

        /// <summary>The mount says that it is parked.</summary>
        Parked,
    }

    // The run has told the mount to park: one that says it is parked then stands where it was sent (LookWhereTheMountPointsAsync).
    private volatile bool _mountSentToPark;

    // What a person has to know of the mount as the finaliser left it. Null where nobody has to look after it.
    private volatile string? _mountLeft;

    /// <summary>For tests: how the finaliser says that it left the mount.</summary>
    internal string? MountLeft => _mountLeft;

    /// <summary>
    /// Opens the mount again whose connection is gone, or looks again where one points that did not say, for the run's last words to it: at once, however short ago the
    /// last try was.
    /// </summary>
    private async ValueTask OpenAtEndAsync(IMountDriver mount, CancellationToken cancellationToken)
    {
        if (mount.Connected)
        {
            TryAtOnce(mount);
            await CatchAsync(ct => OpenAgainAsync(mount, ct), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Ends a goto under way and stops the tracking, or the mount would go on into its pier; true where it says that it stands.</summary>
    private async ValueTask<bool> StopTrackingAtEndAsync(CancellationToken cancellationToken)
    {
        var mount = Setup.Mount.Driver;
        // Ours, so the poll must not read the stop as the driver enforcing a limit of its own.
        _mountStopCommanded = true;
        await OpenAtEndAsync(mount, cancellationToken).ConfigureAwait(false);
        // A run that is cancelled on the way leaves its goto under way. It ends in tracking, and some mounts take neither a stop nor a park before (OnStep). The way
        // to a park, which a limit can have sent the mount on, is let be.
        if (mount.Connected && !_mountSentToPark
            && await CatchAsync(ct => mount.ReadStatusAsync(mount.IsSlewingAsync, ct), cancellationToken).ConfigureAwait(false))
        {
            await CatchAsync(ct => MountLimitAction.EndGotoAsync(mount, ct), cancellationToken).ConfigureAwait(false);
        }
        if (Catch(() => mount.CanSetTracking))
        {
            // One that is back and does not say where it points is told all the same, which a resilient call would not do: to stop is right wherever it points.
            await CatchAsync(
                ct => mount.Connected && IsLookedAt(mount)
                    ? ResilientInvokeAsync(mount, stop => mount.SetTrackingAsync(false, stop), ResilientCallOptions.IdempotentRead, ct)
                    : mount.SetTrackingAsync(false, ct),
                cancellationToken).ConfigureAwait(false);
        }
        // What it says is what counts, not whether it took the command: a parked OnStep refuses it, and stands.
        return mount.Connected && await CatchAsync(
            async ct => !await mount.ReadStatusAsync(mount.IsTrackingAsync, ct).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Parks the mount, where it may be: never one whose position is unknown or unconfirmed after a power loss, since a park from there goes wherever that position
    /// is not (#1954), nor one that is gone, or is back and has not said yet where it points: nobody has looked at it (<see cref="OpenAgainAsync"/>). One that stands
    /// and is not parked is told once more: a command is lost with its reply, or with the connection, and a new connection can stop the mount on its way.
    /// </summary>
    private async ValueTask<ParkAtEnd> ParkAtEndAsync(CancellationToken cancellationToken)
    {
        var mount = Setup.Mount.Driver;
        var park = ParkAtEnd.NotSent;
        for (var attempt = 1; attempt <= 2 && park is ParkAtEnd.NotSent; attempt++)
        {
            // It may have been gone, or silent, as it was told to stop: a night's cameras warm up in between.
            await OpenAtEndAsync(mount, cancellationToken).ConfigureAwait(false);
            if (PositionLostEndsRun || !IsLookedAt(mount))
            {
                _logger.LogWarning("Finalise: not parking {Mount}: where it points is not known.", mount.Name);
                return ParkAtEnd.NotKnownWhereItPoints;
            }
            if (!Catch(() => mount.CanPark))
            {
                return ParkAtEnd.NotSent;
            }
            park = await SendToParkAsync(mount, cancellationToken).ConfigureAwait(false);
        }
        return park;
    }

    /// <summary>
    /// Tells the mount to park, and waits until it says that it is parked and no longer slews (<see cref="MountPark"/> says why both). <see cref="ParkAtEnd.NotSent"/> where it
    /// says that it stands and is not parked, and the command failed or the mount was opened again since.
    /// </summary>
    private async ValueTask<ParkAtEnd> SendToParkAsync(IMountDriver mount, CancellationToken cancellationToken)
    {
        _mountSentToPark = true;
        var openings = Volatile.Read(ref _mountOpenings);
        var isTaken = await CatchAsync(mount.ParkAsync, cancellationToken).ConfigureAwait(false);

        var park = ParkAtEnd.SentAndSilent;
        await CatchAsync(async ValueTask (CancellationToken ct) =>
        {
            bool? isMoving = null;
            long? standsSince = null;
            // A mount that does not say whether it is parked is on its way still: over one lost reply it was disconnected while it moved.
            for (var i = 0; i <= IDeviceDriver.MAX_FAILSAFE; i++)
            {
                var isParked = await PollDriverReadOrNullAsync(mount, mount.AtParkAsync, ct);
                // A command that failed is no refusal while the mount moves: OnStep's waits for the park, so a reply lost on the way fails it, and it is refused then.
                var mayStand = !isTaken || Volatile.Read(ref _mountOpenings) != openings;
                // That it is not parked, an LX200's driver says without asking the mount, and a SkyWatcher's where its park was cut short. So the mount itself has to have
                // answered since it was told. Once will do: an LX200 that is parked may say nothing any more, and its driver never knows that it is.
                // One whose driver can say that it is parked is asked every time whether it moves: it can stop short of its park, a SkyWatcher's gives that up.
                if (isParked is true || mayStand || isMoving is null || mount.CanSayItIsParked)
                {
                    isMoving = await PollDriverReadOrNullAsync(mount, mount.IsSlewingAsync, ct);
                }
                NoteSignOfLife(mount, isParked is not null && isMoving is not null);
                park = (isParked, isMoving) switch
                {
                    (true, false) => ParkAtEnd.Parked,
                    (null, _) or (_, null) => ParkAtEnd.SentAndSilent,
                    (false, false) when mayStand => ParkAtEnd.NotSent,
                    _ => ParkAtEnd.OnItsWay,
                };
                // Stood for as long as MountPark waits: it may not have set off yet, and a driver may say that it stands before it says that it is parked.
                if ((isParked, isMoving) is (false, false) && !mayStand && mount.CanSayItIsParked)
                {
                    standsSince ??= _timeProvider.GetTimestamp();
                    if (_timeProvider.GetElapsedTime(standsSince.Value) >= MountPark.LongestPause)
                    {
                        park = ParkAtEnd.StoppedShort;
                    }
                }
                else
                {
                    standsSince = null;
                }
                // One that is gone can take its driver's whole timeout to say so, each time it is asked: given up as during the night.
                if (park is ParkAtEnd.NotSent or ParkAtEnd.StoppedShort or ParkAtEnd.Parked || SilentFor(mount) >= MaxDeviceSilence)
                {
                    return;
                }
                await _timeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), ct);
            }
        }, cancellationToken).ConfigureAwait(false);
        return park;
    }

    /// <summary>
    /// Asked before the mount is disconnected: one that is not parked for want of an answer, or lost its position, needs somebody to look after it, and one that was
    /// not seen to stop may track on into its pier. Nothing is said of one that is there and has neither a switch for its tracking nor a park, which tracks on after
    /// every run, nor of one that the run never had.
    /// </summary>
    private void NoteHowTheMountIsLeft(bool isStopped, ParkAtEnd park)
    {
        var mount = Setup.Mount.Driver;
        if (mount.PositionLoss is { } loss)
        {
            // Its driver found that as the mount was opened, or was told to park. During a run somebody is asked whether to restore it
            // (ResolveMountPositionLossAsync). This one is over.
            _ = EndRunOnLostPosition($"{loss.Describe(mount.Name)} It was not parked.");
        }

        _mountLeft = _positionLostReason ?? park switch
        {
            _ when !mount.Connected => null,
            ParkAtEnd.OnItsWay or ParkAtEnd.Parked => null,
            ParkAtEnd.NotSent when isStopped || (!mount.CanSetTracking && !mount.CanPark) => null,
            ParkAtEnd.StoppedShort when isStopped => $"{mount.Name} has stopped and does not say that it is parked. Check where it stands.",
            _ when isStopped => $"The run stopped {mount.Name} and did not see it parked, since it does not answer. Check where it stands.",
            _ => $"The run could neither stop nor park {mount.Name}. It may track on: stop it at the mount.",
        };
        if (_mountLeft is { } left)
        {
            _logger.LogError("Finalise: {Left}", left);
        }
    }

    /// <summary>
    /// The phase a run ends in, once its finaliser is done. That is the last to ask the mount: one that dropped during the flats is asked nothing before, and is found
    /// there to point somewhere else, or to be gone still. A run that leaves a mount for a person to look after did not complete, and says so beside whatever else
    /// ended it.
    /// </summary>
    private void EndIn(SessionPhase phase)
    {
        if (_mountLeft is not { } left)
        {
            SetPhase(phase);
            return;
        }

        if (_failureReason is not { } why)
        {
            _failureReason = left;
        }
        else if (!why.Contains(left, StringComparison.Ordinal))
        {
            _failureReason = $"{why} {left}";
        }
        SetPhase(phase is SessionPhase.Complete ? SessionPhase.Failed : phase);
    }

    #endregion

    /// <summary>
    /// Why this run may not unpark <paramref name="mount"/>, or null when it may: only a run is ever allowed to, and only with
    /// <see cref="SessionConfiguration.UnparkMount"/> on. A goto or Home never unparks (<c>MountGoto.IsParkedAsync</c>).
    /// </summary>
    private string? ParkedMountRefusal(IMountDriver mount)
        => !Configuration.UnparkMount
            ? "The mount is parked, and this session is set not to unpark it (Unpark Mount is off). Unpark it, or turn the setting on."
            : !mount.CanUnpark
                ? "The mount is parked and cannot be unparked from here. Unpark it at the mount."
                : null;

    /// <summary>
    /// Whether the mount is parked, or null, with <see cref="FailureReason"/> set, when it does not say: a run moves no mount that may be parked.
    /// </summary>
    private async ValueTask<bool?> IsMountParkedAsync(CancellationToken cancellationToken)
    {
        var mount = Setup.Mount.Driver;
        try
        {
            return await ResilientInvokeAsync(mount, mount.AtParkAsync, ResilientCallOptions.IdempotentRead, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The look at a mount that is back ended the run, and has said why (LookWhereTheMountPointsAsync).
            if (PositionLostEndsRun)
            {
                return null;
            }
            // A mount that can neither park nor unpark is not parked, and a goto does not even ask it (MountGoto.IsParkedAsync): a driver that fails on the
            // question there must not end a run that works.
            if (!mount.CanPark && !mount.CanUnpark)
            {
                _logger.LogWarning(ex, "Mount {Mount} cannot park, and fails on whether it is parked; taken for not parked: {Message}", Setup.Mount, ex.Message);
                return false;
            }
            _logger.LogError(ex, "Mount {Mount} does not say whether it is parked: {Message}", Setup.Mount, ex.Message);
            _failureReason = "The mount does not say whether it is parked. Check its connection, then start again.";
            return null;
        }
    }

    /// <summary>
    /// Stops the guiding and the tracking for a wait in which the run looks at nothing. A mount that tracks on through one comes to its limits, and in hours to
    /// the pier, and the node leaves it to the run that holds it (<see cref="MountLimitWatcher"/>). <see cref="EnsureMountTracksAsync"/> starts it again.
    /// One that was aimed by hand tracks on, as it would lose what it is aimed at, and so does one that cannot be stopped.
    /// </summary>
    private async ValueTask RestMountAsync(CancellationToken cancellationToken)
    {
        var mount = Setup.Mount.Driver;
        if (MountPointsWithoutGoto || !mount.CanSetTracking
            || await PollDriverReadOrNullAsync(mount, mount.IsTrackingAsync, cancellationToken) is false)
        {
            return;
        }

        await StopGuidingAsync(cancellationToken);
        _logger.LogInformation("Stop tracking of {Mount} while the run waits.", Setup.Mount);
        _mountStopCommanded = true; // ours, as in Finalise
        await CatchAsync(
            ct => ResilientInvokeAsync(mount, stop => mount.SetTrackingAsync(false, stop), ResilientCallOptions.IdempotentRead, ct), cancellationToken);
    }

    /// <summary>
    /// Unparks a parked mount at the moment the run first moves it: after the wait for dark, or before the dusk sky flats
    /// (<see cref="SessionConfiguration.UnparkMount"/>). False, with <see cref="FailureReason"/> set, when the run may not
    /// or the mount would not, or does not say whether it is parked. A mount that is not parked is left as it is.
    /// </summary>
    internal async ValueTask<bool> UnparkForRunAsync(CancellationToken cancellationToken)
    {
        var mount = Setup.Mount.Driver;
        if (await IsMountParkedAsync(cancellationToken).ConfigureAwait(false) is not { } parked)
        {
            return false;
        }
        if (!parked)
        {
            return true;
        }
        if (ParkedMountRefusal(mount) is { } refusal)
        {
            _logger.LogError("Mount {Mount}: {Refusal}", Setup.Mount, refusal);
            _failureReason = refusal;
            return false;
        }

        _currentActivity = "Unparking mount…";
        _logger.LogInformation("Unparking mount {Mount} for the run", Setup.Mount);
        if (!await CatchAsync(mount.UnparkAsync, cancellationToken).ConfigureAwait(false))
        {
            _failureReason = "The mount is parked and did not unpark. Check it, then start again.";
            return false;
        }
        return true;
    }

    /// <summary>
    /// Does one-time (per session) initialisation: connecting, the site, the cameras. A parked mount is only CHECKED here
    /// (<see cref="ParkedMountRefusal"/>); <see cref="UnparkForRunAsync"/> unparks it at the run's first move.
    /// </summary>
    /// <param name="cancellationToken"></param>
    /// <returns>True if initialisation was successful.</returns>
    internal async ValueTask<bool> InitialisationAsync(CancellationToken cancellationToken)
    {
        var mount = Setup.Mount;
        var guider = Setup.Guider;

        _currentActivity = "Connecting mount\u2026";
        _logger.LogDebug("Init: connecting mount {Mount}", mount);
        await ConnectOrFailAsync(mount, $"mount '{mount.Device.DisplayName}'", null, cancellationToken).ConfigureAwait(false);

        // Diagnostic snapshot: site + believed pointing right after the (borrowed, already-connected)
        // mount is reused. If site is NaN here the manual connect never pushed it; if RA/Dec are
        // already 0,0 the reset happened before the session even touched the mount.
        _logger.LogDebug(
            "Init mount snapshot (post-connect): site lat={Lat:F3} lon={Lon:F3}; believed RA={Ra:F4}h Dec={Dec:F3}deg; atPark={Park}",
            await _logger.CatchAsync(mount.Driver.GetSiteLatitudeAsync, cancellationToken, double.NaN),
            await _logger.CatchAsync(mount.Driver.GetSiteLongitudeAsync, cancellationToken, double.NaN),
            await _logger.CatchAsync(mount.Driver.GetRightAscensionAsync, cancellationToken, double.NaN),
            await _logger.CatchAsync(mount.Driver.GetDeclinationAsync, cancellationToken, double.NaN),
            await PollDriverReadOrNullAsync(mount.Driver, mount.Driver.AtParkAsync, cancellationToken));

        _currentActivity = "Connecting guider\u2026";
        _logger.LogDebug("Init: connecting guider {Guider}", guider);
        await ConnectOrFailAsync(guider, $"guider '{guider.Device.DisplayName}'", null, cancellationToken).ConfigureAwait(false);

        // Set after the connect, which can switch the wrapper to a driver the hub already held. From here
        // the session is the authority on which side of the pier the tube is on, so the built-in guider
        // asks IT rather than the mount. On a mount that only computes its pointing state the driver's
        // report turns over as the POINTING crosses the meridian, and a guider believing that reverses its
        // calibration for a flip that never happened -- inverting the very sense that keeps the loop
        // converging. See Session.GetSideOfPierAsync.
        if (guider.Driver is Devices.Guider.BuiltInGuiderDriver builtIn)
        {
            builtIn.PointingStateOracle = GetSideOfPierAsync;
        }

        // Only CHECKED here: a parked mount is unparked later, once the run first moves it (UnparkForRunAsync, after the wait
        // for dark), so a mount parked in a small dome stays parked through the evening. A run that will not be allowed to
        // unpark it fails now, not hours later.
        _logger.LogDebug("Init: checking park state");
        if (await IsMountParkedAsync(cancellationToken).ConfigureAwait(false) is not { } parked)
        {
            return false;
        }
        if (parked && ParkedMountRefusal(mount.Driver) is { } refusal)
        {
            _logger.LogError("Mount {Mount}: {Refusal}. Aborting.", mount, refusal);
            _failureReason = refusal;
            return false;
        }

        // try set the time to our time if supported
        await mount.Driver.SetUTCDateAsync(_timeProvider.GetUtcNow().UtcDateTime, cancellationToken);

        // The one site this run is on, which the mount is given when it has another.
        _logger.LogDebug("Init: site config lat={Latitude}, lon={Longitude}", Configuration.SiteLatitude, Configuration.SiteLongitude);
        if (await SettleSiteAsync(mount.Driver, cancellationToken).ConfigureAwait(false))
        {
            // Diagnostic snapshot: did setting the site (which re-runs MaybeSyncToPoleAfterSiteSet on
            // the SkyWatcher) shift/zero the believed pointing? Compare RA/Dec to the post-connect line.
            _logger.LogDebug(
                "Init mount snapshot (post-SetSite): site lat={Lat:F3} lon={Lon:F3}; believed RA={Ra:F4}h Dec={Dec:F3}deg",
                await _logger.CatchAsync(mount.Driver.GetSiteLatitudeAsync, cancellationToken, double.NaN),
                await _logger.CatchAsync(mount.Driver.GetSiteLongitudeAsync, cancellationToken, double.NaN),
                await _logger.CatchAsync(mount.Driver.GetRightAscensionAsync, cancellationToken, double.NaN),
                await _logger.CatchAsync(mount.Driver.GetDeclinationAsync, cancellationToken, double.NaN));
        }

        // Refuse a run with no site here, before any camera cools: every slew, the night window and the
        // horizon limit need one, and without it the first slew (rough focus at the zenith) went to Dec NaN
        // and failed as an "unexpected error" naming none of the cause (#994).
        if (Site is null)
        {
            throw new SessionFailedException(NoSiteReason);
        }

        // The run's site for the per-camera denorm stamp (fixed for the session).
        var siteLatitude = Site?.Latitude ?? double.NaN;
        var siteLongitude = Site?.Longitude ?? double.NaN;
        for (var i = 0; i < Setup.Telescopes.Length; i++)
        {
            await ConnectTelescopeAsync(Setup.Telescopes[i], i, siteLatitude, siteLongitude, cancellationToken).ConfigureAwait(false);
        }

        _currentActivity = "Checking cooler sensor temp\u2026";
        _logger.LogDebug("Init: checking cooler sensor temp");
        // Confirming the camera is at its sensor temp, not a full ramp; the default warming rate is the ceiling should one step.
        if (!await CoolCamerasToSensorTempAsync(CameraCoolingRamp.DefaultWarmingMaxRateCPerMinute, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogError("Failed to set camera cooler setpoint to current CCD temperature, aborting session.");
            return false;
        }

        _currentActivity = "Opening telescope covers\u2026";
        _logger.LogDebug("Init: opening covers ({CoverCount} OTAs, covers present: {HasCovers})",
            Setup.Telescopes.Length,
            string.Join(", ", Setup.Telescopes.Select((t, i) => $"OTA#{i}={t.Cover is not null}")));
        // Cancellable: if aborted, Finalise will close covers. The hardware continues its
        // physical motion regardless: we just stop polling.
        if (await MoveTelescopeCoversToStateAsync(CoverStatus.Open, cancellationToken))
        {
            _logger.LogDebug("Init: all covers opened");
        }
        else
        {
            _logger.LogError("Opening telescope covers failed, aborting session.");
            return false;
        }

        // Connect guider camera + focuser if present
        if (Setup.GuiderSetup.Camera is { } guiderCam)
        {
            _currentActivity = "Connecting guider camera\u2026";
            _logger.LogDebug("Init: connecting guider camera {GuiderCam}", guiderCam);
            await ConnectOrFailAsync(guiderCam, $"guide camera '{guiderCam.Device.DisplayName}'", null, cancellationToken).ConfigureAwait(false);

            // Guide scope focal length: explicit profile setting wins (covers OAG-before-reducer
            // and dedicated guide scopes), then OAG parent OTA as fallback
            if (Setup.GuiderSetup.FocalLength is > 0)
            {
                guiderCam.Driver.FocalLength = Setup.GuiderSetup.FocalLength.Value;
            }
            else if (Setup.GuiderSetup.OAG is { FocalLength: > 0 } oag)
            {
                guiderCam.Driver.FocalLength = oag.FocalLength;
            }

            var guidePixelScale = PixelScaleArcsec(guiderCam.Driver.PixelSizeX, guiderCam.Driver.FocalLength);
            _logger.LogInformation("Guider camera: {Name}, FL={FL}mm, pixel={PixelSize}\u00b5m, scale={PixelScale:F2}\"/px",
                guiderCam.Driver.Name, guiderCam.Driver.FocalLength, guiderCam.Driver.PixelSizeX, guidePixelScale);
        }
        if (Setup.GuiderSetup.Focuser is { } guiderFocuser)
        {
            _logger.LogDebug("Init: connecting guider focuser {GuiderFocuser}", guiderFocuser);
            await ConnectOrFailAsync(guiderFocuser, $"guide scope's focuser '{guiderFocuser.Device.DisplayName}'", null, cancellationToken).ConfigureAwait(false);
        }

        _currentActivity = "Connecting guider equipment\u2026";
        _logger.LogDebug("Init: connecting guider equipment via {Guider}", guider.Driver);
        guider.Driver.GuidingErrorEvent += OnGuidingError;
        try
        {
            await guider.Driver.ConnectEquipmentAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SessionFailedException($"The guider '{guider.Device.DisplayName}' is not ready to guide. {ex.Message}", ex);
        }

        _logger.LogDebug("Init: complete");

        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Connects a device during initialisation, converting a driver failure into a session abort with a
    /// user-facing reason (<see cref="SessionFailedException"/>): the observer needs to know WHICH device
    /// to check and what to do, not a stack trace. Deliberately fail-fast: a device that cannot even
    /// connect makes the night pointless (e.g. a flip-flat we cannot open leaves the OTA blind), so fail
    /// now rather than discover it at dawn. Contrast the END-of-session flat block, which is best-effort.
    /// </summary>
    private async ValueTask ConnectOrFailAsync<TDriver>(ControllableDeviceBase<TDriver> device, string deviceDescription, string? extraHint, CancellationToken cancellationToken)
        where TDriver : class, IDeviceDriver
    {
        try
        {
            // Through the hub, so the node holds this run's driver and every surface sees the one instance.
            await device.ConnectAsync(DeviceHub, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A guider that is a program of its own is not plugged in or powered, and says itself what to do about it.
            var whatToDo = ex is GuiderException ? ex.Message : "Check that it is plugged in and powered, and that no other program is using it.";
            throw new SessionFailedException($"Could not connect to the {deviceDescription}. {whatToDo}{(extraHint is null ? "" : $" {extraHint}")}", ex);
        }
    }

    /// <summary>The profile's readout mode, where the camera has several: the run's frames are taken in it.</summary>
    private async ValueTask SetReadoutModeOfProfileAsync(Camera camera, CancellationToken cancellationToken)
    {
        if (camera.Device.DeviceUri.QueryValue(DeviceQueryKey.ReadoutMode) is { Length: > 0 } readoutMode
            && camera.Driver.ReadoutModes.Count > 1)
        {
            try
            {
                await camera.Driver.SetReadoutModeAsync(readoutMode, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Camera {Camera} keeps its readout mode, not the profile's {Mode}", camera.Device.DisplayName, readoutMode);
            }
        }
    }

    /// <summary>
    /// Connects one OTA's devices (camera, focuser, filter wheel, cover), settles the gain and offset the run keeps the camera at, and stamps
    /// the camera's denormalised properties (telescope name, focal length, aperture, site lat/lon). Shared by the
    /// full-session <see cref="InitialisationAsync"/> and the on-demand <see cref="ConnectForFlatsAsync"/>,
    /// so both connect an OTA identically.
    /// </summary>
    private async ValueTask ConnectTelescopeAsync(OTA telescope, int index, double siteLatitude, double siteLongitude, CancellationToken cancellationToken)
    {
        var camera = telescope.Camera;
        _currentActivity = $"Connecting {telescope.Name}…";
        _logger.LogDebug("Init: connecting OTA #{OtaIndex} camera {Camera}", index, camera);
        await ConnectOrFailAsync(camera, $"camera '{camera.Device.DisplayName}' on telescope '{telescope.Name}'", null, cancellationToken).ConfigureAwait(false);

        // For a camera that was already connected: its connect set it then, but a dark run or a client may have switched it since.
        await SetReadoutModeOfProfileAsync(camera, cancellationToken).ConfigureAwait(false);

        // After the readout mode, which a camera's gain range can depend on.
        await SettleCameraSettingsAsync(telescope, index, cancellationToken).ConfigureAwait(false);

        if (telescope.Focuser is { } focuser)
        {
            _logger.LogDebug("Init: connecting OTA #{OtaIndex} focuser {Focuser}", index, focuser);
            await ConnectOrFailAsync(focuser, $"focuser '{focuser.Device.DisplayName}' on telescope '{telescope.Name}'", null, cancellationToken).ConfigureAwait(false);
        }

        if (telescope.FilterWheel is { } filterWheel)
        {
            _logger.LogDebug("Init: connecting OTA #{OtaIndex} filter wheel {FilterWheel}", index, filterWheel);
            await ConnectOrFailAsync(filterWheel, $"filter wheel '{filterWheel.Device.DisplayName}' on telescope '{telescope.Name}'", null, cancellationToken).ConfigureAwait(false);
        }

        if (telescope.Cover is { } cover)
        {
            _logger.LogDebug("Init: connecting OTA #{OtaIndex} cover {Cover}", index, cover);
            // Fail-fast: the scope typically sits with a flip-flat CLOSED -- if we cannot talk to it we
            // cannot open it, and a night behind a closed cover is worthless.
            await ConnectOrFailAsync(cover, $"cover/flat panel '{cover.Device.DisplayName}' on telescope '{telescope.Name}'",
                "The session was stopped because the telescope may still be covered.", cancellationToken).ConfigureAwait(false);
        }

        // copy over denormalised properties if required
        camera.Driver.Telescope ??= telescope.Name;
        if (camera.Driver.FocalLength is <= 0)
        {
            camera.Driver.FocalLength = telescope.FocalLength;
        }
        if (camera.Driver.Aperture is null or <= 0 && telescope.Aperture is int apertureMm and > 0)
        {
            camera.Driver.Aperture = apertureMm;
        }
        camera.Driver.Latitude ??= siteLatitude;
        camera.Driver.Longitude ??= siteLongitude;
    }

}

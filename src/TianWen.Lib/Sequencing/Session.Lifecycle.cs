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
        var mount = Setup.Mount;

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
        else if (await SlewForRunAsync(
            $"where the guider calibrates (near the meridian, {DegreesToDMS(dec)} declination)",
            ct => mount.Driver.BeginSlewHourAngleDecAsync(-TimeSpan.FromMinutes(30).TotalHours, dec, ct),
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
    /// Slews for a stage of the run that cannot go on without it, and waits for the end of the slew. Null once the mount is there; else, logged, what to tell the
    /// person. A mount that goes silent on the way is waited for as before a target (<see cref="EnsureMountTracksAsync"/>), and told again; one that its limit
    /// stopped on the way is not (<see cref="MountEndsTheRun"/>).
    /// </summary>
    /// <param name="where">Where to, in the words of a sentence: "the mount did not get to ...".</param>
    private async ValueTask<string?> SlewForRunAsync(string where, Func<CancellationToken, ValueTask> begin, CancellationToken cancellationToken)
    {
        var mount = Setup.Mount.Driver;
        for (var attempt = 1; ; attempt++)
        {
            // A limit that acted in an earlier stage, or in the wait below for the mount to track, would not stop this goto.
            if (MountEndsTheRun is { } ended)
            {
                return ended;
            }

            Exception? failure = null;
            try
            {
                await ResilientInvokeAsync(mount, begin,ResilientCallOptions.AbsoluteMove, cancellationToken).ConfigureAwait(false);

                _currentActivity = "Waiting for slew to complete\u2026";
                if (await ResilientInvokeAsync(
                        mount,
                        ct => mount.WaitForSlewCompleteAsync(PollDeviceStatesAsync, ct),
                        ResilientCallOptions.IdempotentRead, cancellationToken).ConfigureAwait(false))
                {
                    _currentActivity = null;
                    return MountEndsTheRun;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                failure = ex;
            }

            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogError(failure, "Mount {Mount} did not get to {Where} (attempt {Attempt} of {Max}).", Setup.Mount, where, attempt, MaxSlewAttemptsPerObservation);
            if (MountEndsTheRun is { } reason)
            {
                return reason;
            }
            if (attempt >= MaxSlewAttemptsPerObservation)
            {
                return failure is null
                    ? $"The mount did not get to {where}. Check it, then start again."
                    : $"The mount did not get to {where}: {failure.Message}";
            }
            if (await EnsureMountTracksAsync(cancellationToken).ConfigureAwait(false) is { } refusal)
            {
                return refusal;
            }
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
        // Ours, so the poll must not read the stop as the driver enforcing a limit of its own.
        _mountStopCommanded = true;
        var trackingStopped = await CatchAsync(async cancellationToken =>
        {
            if (mount.Driver.CanSetTracking)
            {
                await mount.Driver.SetTrackingAsync(false, cancellationToken).ConfigureAwait(false);
            }

            return !await mount.Driver.ReadStatusAsync(mount.Driver.IsTrackingAsync, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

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
        // Never a mount whose position is unknown or unconfirmed after a power loss: a park from there goes wherever that
        // position is not (#1954).
        var parkPositionKnown = !Volatile.Read(ref _positionLostEndsRun);
        if (!parkPositionKnown)
        {
            _logger.LogWarning("Finalise: not parking {Mount}: its position after the power loss is not confirmed.", mount.Driver.Name);
        }
        bool parkInitiated = parkPositionKnown && Catch(() => mount.Driver.CanPark) && await CatchAsync(mount.Driver.ParkAsync, cancellationToken).ConfigureAwait(false);

        var parkCompleted = parkInitiated && await CatchAsync(async cancellationToken =>
        {
            // A mount that does not say whether it is parked is on its way still: over one lost reply it was disconnected while it moved.
            int i = 0;
            while (!await PollDriverReadAsync(mount.Driver, mount.Driver.AtParkAsync, false, cancellationToken) && i++ < IDeviceDriver.MAX_FAILSAFE)
            {
                await _timeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
            }

            return await PollDriverReadAsync(mount.Driver, mount.Driver.AtParkAsync, false, cancellationToken);
        }, cancellationToken);

        if (parkCompleted)
        {
            maybeCoversClosed ??= await CatchAsync(CloseCoversAsync, cancellationToken).ConfigureAwait(false);
            maybeCooledCamerasToAmbient ??= await CatchAsync(TurnOffCameraCoolingAsync, cancellationToken).ConfigureAwait(false);
        }

        _currentActivity = "Closing covers + warming cameras\u2026";
        _logger.LogInformation("Finalise: closing covers and warming cameras...");
        var coversClosed = maybeCoversClosed ??= await CatchAsync(CloseCoversAsync, cancellationToken).ConfigureAwait(false);
        var cooledCamerasToAmbient = maybeCooledCamerasToAmbient ??= await CatchAsync(TurnOffCameraCoolingAsync, cancellationToken).ConfigureAwait(false);

        _currentActivity = "Disconnecting mount\u2026";
        _logger.LogInformation("Finalise: disconnecting mount...");
        var mountDisconnected = await CatchAsync(mount.Driver.DisconnectAsync, cancellationToken).ConfigureAwait(false);

        var shutdownReport = new Dictionary<string, bool>
        {
            ["Covers closed"] = coversClosed,
            ["Tracking stopped"] = trackingStopped,
            ["Guider stopped"] = guiderStopped,
            ["Park initiated"] = parkInitiated,
            ["Park completed"] = parkCompleted,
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
    /// Null when the mount tracks, set to if it did not; else, logged, what to tell the person. A mount that does not answer is asked for as long as the imaging
    /// loop goes on without it (<see cref="MaxDeviceSilence"/>): it stops the guiding within seconds, which brings the run back here, before the next slew.
    /// A mount that its limit stopped, or that lost its position, is not set to track (<see cref="MountEndsTheRun"/>).
    /// </summary>
    internal async ValueTask<string?> EnsureMountTracksAsync(CancellationToken cancellationToken)
    {
        var mount = Setup.Mount.Driver;
        var askedSince = _timeProvider.GetTimestamp();
        var refusals = 0;
        while (true)
        {
            if (MountEndsTheRun is { } ended)
            {
                return ended;
            }

            Exception? failure = null;
            try
            {
                if (await ResilientInvokeAsync(mount, ct => mount.EnsureTrackingAsync(cancellationToken: ct), ResilientCallOptions.IdempotentRead, cancellationToken)
                    .ConfigureAwait(false))
                {
                    return null;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                failure = ex;
            }

            if (await PollSignOfLifeAsync(mount, mount.IsTrackingAsync, cancellationToken) is not null && mount.Connected)
            {
                // It is there, and does not do as it is told. Where the call failed, that may have been one lost reply: it is told once more.
                if (failure is null || ++refusals > 1)
                {
                    _logger.LogError(failure, "Failed to enable tracking of {Mount}.", Setup.Mount);
                    return failure is null
                        ? "The mount does not track, and did not start when it was told to. Check it, then start again."
                        : $"The mount could not be set to track: {failure.Message}";
                }
            }
            else if (SilentFor(mount) >= MaxDeviceSilence || _timeProvider.GetElapsedTime(askedSince) >= MaxDeviceSilence
                // The mount's own count: a camera or a focuser past its threshold says nothing about the mount.
                || GetFaultCount(mount) >= Configuration.DeviceFaultEscalationThreshold)
            {
                _logger.LogError(failure, "Mount {Mount} does not answer about its tracking, and has been asked long enough.", Setup.Mount);
                return DoesNotAnswer(mount);
            }

            // Not SleepWatchingTheRigAsync, which returns at once while a device needs attention: this would spin. The poll below keeps the mount's limits.
            _currentActivity = "Waiting for the mount to answer\u2026";
            await _timeProvider.SleepAsync(TimeSpan.FromSeconds(5), cancellationToken);
            await PollDeviceStatesAsync(cancellationToken);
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

    /// <summary>What a person is told of a device the run has given up waiting for.</summary>
    private static string DoesNotAnswer(IDeviceDriver device) => $"{device.Name} does not answer any more. Check its power and its connection, then start again.";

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

        // The profile's readout mode, for a camera that was already connected: its connect set it then, but a dark run or a
        // client may have switched it since, and the run's frames are taken in the profile's.
        if (camera.Device.DeviceUri.QueryValue(DeviceQueryKey.ReadoutMode) is { Length: > 0 } readoutMode
            && camera.Driver.ReadoutModes.Count > 1)
        {
            try
            {
                await camera.Driver.SetReadoutModeAsync(readoutMode, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Init: camera {Camera} keeps its readout mode, not the profile's {Mode}", camera.Device.DisplayName, readoutMode);
            }
        }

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

using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Extensions;

namespace TianWen.Lib.Sequencing;

internal partial record Session
{
    /// <summary>
    /// On-demand flat-frame run (see <see cref="ISession.RunFlatsOnlyAsync"/>). Runs a self-contained
    /// connect -> cool -> capture -> finalise cycle against the flat-relevant device subset, without the
    /// wait-for-dark / focus / guider-calibration / observation-loop stages of <see cref="RunAsync"/>.
    /// Dispatches capture on <see cref="SessionConfiguration.FlatSource"/> exactly like the end-of-session
    /// hook (a cover/calibrator device, flip-flat, lightbox, Gemini panel, or manual panel, or the twilight
    /// sky), so the output contract is identical.
    /// </summary>
    public async Task RunFlatsOnlyAsync(TwilightPeriod skyFlatPeriod, CancellationToken cancellationToken)
    {
        // Sky-flats need the mount (slew to the anti-solar zenith, tracking off). Cover/calibrator flats
        // (incl. a manual panel) do not touch the mount and never connect the guider.
        var needMount = Configuration.FlatSource is FlatIlluminationSource.TwilightSky;
        var mountConnected = false;

        _failureReason = null;

        // A flat run owns the hardware exactly as completely as a full session -- which is the case the old
        // UI-flag guards all missed, because FlatsBootstrapper deliberately leaves LiveSessionState.IsRunning
        // false. Claiming from the hub is what makes the two indistinguishable to everything else.
        using var _equipment = TryAcquireEquipmentForRun("the flat run");
        if (_equipment is null)
        {
            return;
        }

        try
        {
            AllocateObservableState();

            SetPhase(SessionPhase.Initialising);
            if (!await ConnectForFlatsAsync(needMount, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogError("On-demand flat run: device connect failed, aborting.");
                // The mount that may not be unparked is no device that failed, and has said so.
                _failureReason ??= "Could not connect the devices needed for flats. Check the log for the device that failed.";
                SetPhase(SessionPhase.Failed);
                return;
            }
            mountConnected = needMount;

            await PollDeviceStatesAsync(cancellationToken).ConfigureAwait(false);

            // Cool to the imaging setpoint so on-demand flats match the light-frame temperature (a no-op on
            // cameras without a cooler). The finaliser warms back to ambient afterwards.
            SetPhase(SessionPhase.Cooling);
            await CoolCamerasForImagingAsync(cancellationToken).ConfigureAwait(false);

            SetPhase(SessionPhase.Flats);
            if (Configuration.FlatSource is FlatIlluminationSource.TwilightSky)
            {
                // Direct call so the caller-chosen period is honoured (TakeFlatsAsync would default to Dawn).
                if (!await TakeSkyFlatsAsync(skyFlatPeriod, cancellationToken).ConfigureAwait(false))
                {
                    _logger.LogWarning("Sky flats skipped: {Reason}", _failureReason);
                    SetPhase(SessionPhase.Failed);
                    return;
                }
            }
            else
            {
                // Any cover/calibrator device (flip-flat, lightbox, Gemini panel, manual panel) flows through
                // TakeFlatsAsync's single calibrator path.
                await TakeFlatsAsync(cancellationToken).ConfigureAwait(false);
            }

            SetPhase(SessionPhase.Complete);
        }
        catch (OperationCanceledException)
        {
            SetPhase(SessionPhase.Aborted);
        }
        catch (SessionFailedException sfe)
        {
            _logger.LogError(sfe.InnerException ?? sfe, "On-demand flat run failed: {Reason}", sfe.Message);
            _failureReason = sfe.Message;
            SetPhase(SessionPhase.Failed);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Exception during on-demand flat run, aborting.");
            _failureReason = $"Unexpected error: {e.Message}";
            SetPhase(SessionPhase.Failed);
        }
        finally
        {
            // Finalise must complete even on abort -- CancellationToken.None so warming/closing isn't cut short.
            var terminalPhase = _phase;
            SetPhase(SessionPhase.Finalising);
            await FinaliseFlatsAsync(mountConnected, CancellationToken.None).ConfigureAwait(false);
            SetPhase(PhaseAtEnd(terminalPhase));
        }
    }

    /// <summary>
    /// Connects only the devices an on-demand flat run needs: every OTA's camera / focuser / filter wheel /
    /// cover (via the shared <see cref="ConnectTelescopeAsync"/>), plus the mount when
    /// <paramref name="needMount"/> (sky-flats). The guider is never connected. Confirms the cameras are at
    /// their sensor temperature before the caller ramps to setpoint. Returns false if a required device
    /// cannot be brought up.
    /// </summary>
    private async ValueTask<bool> ConnectForFlatsAsync(bool needMount, CancellationToken cancellationToken)
    {
        if (needMount)
        {
            var mount = Setup.Mount;
            _currentActivity = "Connecting mount\u2026";
            _logger.LogDebug("Flats: connecting mount {Mount}", mount);
            await mount.ConnectAsync(DeviceHub, cancellationToken).ConfigureAwait(false);
            await mount.Driver.SetUTCDateAsync(_timeProvider.GetUtcNow().UtcDateTime, cancellationToken).ConfigureAwait(false);

            // The run's one site, settled as initialisation settles it. Best-effort, like the rest of a flat
            // run: without one, the sky-flat gate proceeds without its solar check.
            await CatchAsync(ct => SettleSiteAsync(mount.Driver, ct), cancellationToken).ConfigureAwait(false);

            // A flat run moves the mount at once, so its start is where it unparks (SessionConfiguration.UnparkMount).
            if (!await UnparkForRunAsync(cancellationToken).ConfigureAwait(false))
            {
                _logger.LogError("Mount is parked and was not unparked; cannot take sky-flats.");
                return false;
            }
        }

        // The run's site for the per-camera denorm stamp: the settled one, or without a mount the requested one.
        var siteLatitude = Site?.Latitude ?? double.NaN;
        var siteLongitude = Site?.Longitude ?? double.NaN;
        for (var i = 0; i < Setup.Telescopes.Length; i++)
        {
            await ConnectTelescopeAsync(Setup.Telescopes[i], i, siteLatitude, siteLongitude, cancellationToken).ConfigureAwait(false);
        }

        _currentActivity = "Checking cooler sensor temp\u2026";
        _logger.LogDebug("Flats: confirming camera cooler sensor temp");
        if (!await CoolCamerasToSensorTempAsync(CameraCoolingRamp.DefaultWarmingMaxRateCPerMinute, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogError("Failed to confirm camera cooler sensor temperature; aborting flat run.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Finaliser for the on-demand flat run: aborts any in-progress exposure, closes covers, warms the
    /// cameras back to ambient (when <see cref="SessionConfiguration.WarmCamerasOnSessionEnd"/>), parks +
    /// disconnects the mount when it was connected, and disconnects the OTA devices. A focused counterpart
    /// to <see cref="Finalise"/> -- it does not touch the guider (never connected on this path), so it
    /// avoids the full finaliser's spurious "partial shutdown" report for the devices a flat run never used.
    /// </summary>
    private async ValueTask FinaliseFlatsAsync(bool mountConnected, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Finalising flat run: abort exposures, close covers, warm cameras{Mount}, disconnect.",
            mountConnected ? ", park mount" : "");

        // Release any frames still held in the GUI preview slots (published by PublishFlatPreview) so their
        // ChannelBuffer refs drop back to the camera pool before we disconnect the cameras below.
        ReleaseCapturedImages();

        _currentActivity = "Aborting exposures\u2026";
        for (var i = 0; i < Setup.Telescopes.Length; i++)
        {
            var cam = Setup.Telescopes[i].Camera.Driver;
            // A camera that does not say what it does is told to stop as well: an exposure must not outlast the run.
            if (await CatchAsync(cam.GetCameraStateAsync, cancellationToken, CameraState.Exposing) is CameraState.Exposing)
            {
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

        _currentActivity = "Closing covers\u2026";
        await CatchAsync(ct => MoveTelescopeCoversToStateAsync(CoverStatus.Closed, ct), cancellationToken, false).ConfigureAwait(false);

        if (Configuration.WarmCamerasOnSessionEnd)
        {
            _currentActivity = "Warming cameras\u2026";
            await CatchAsync(_ => CoolCamerasToAmbientAsync(Configuration.WarmupMaxRate), cancellationToken, false).ConfigureAwait(false);
        }

        if (mountConnected)
        {
            var mount = Setup.Mount;
            _currentActivity = "Parking mount\u2026";
            // As Finalise's last stop: opened again where its connection is gone, however short ago the last try was, and looked at before it is moved.
            TryAtOnce(mount.Driver);
            var isThere = await CatchAsync(ct => IsThereAsync(mount.Driver, ct), cancellationToken, false).ConfigureAwait(false);
            // As Finalise: never a mount that does not know where it points, since a park from there goes wherever that is not.
            var parkPositionKnown = isThere && !PositionLostEndsRun;
            if (!parkPositionKnown)
            {
                _logger.LogWarning("Finalise: not parking {Mount}: where it points is not known.", mount.Driver.Name);
            }
            if (parkPositionKnown && Catch(() => mount.Driver.CanPark) && await CatchAsync(mount.Driver.ParkAsync, cancellationToken).ConfigureAwait(false))
            {
                var guard = 0;
                while (!await PollDriverReadAsync(mount.Driver, mount.Driver.AtParkAsync, false, cancellationToken).ConfigureAwait(false) && guard++ < IDeviceDriver.MAX_FAILSAFE)
                {
                    await _timeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
                }
            }
            await CatchAsync(mount.Driver.DisconnectAsync, cancellationToken).ConfigureAwait(false);
        }

        _currentActivity = "Disconnecting devices\u2026";
        for (var i = 0; i < Setup.Telescopes.Length; i++)
        {
            var telescope = Setup.Telescopes[i];
            await CatchAsync(telescope.Camera.Driver.DisconnectAsync, cancellationToken).ConfigureAwait(false);
            if (telescope.Cover?.Driver is { } cover)
            {
                await CatchAsync(cover.DisconnectAsync, cancellationToken).ConfigureAwait(false);
            }
            if (telescope.FilterWheel?.Driver is { } filterWheel)
            {
                await CatchAsync(filterWheel.DisconnectAsync, cancellationToken).ConfigureAwait(false);
            }
            if (telescope.Focuser?.Driver is { } focuser)
            {
                await CatchAsync(focuser.DisconnectAsync, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}

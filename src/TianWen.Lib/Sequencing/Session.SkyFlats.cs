using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;

namespace TianWen.Lib.Sequencing;

internal partial record Session
{
    /// <summary>Why a per-filter sky-flat capture loop returned.</summary>
    private enum SkyFlatFilterOutcome
    {
        /// <summary>Captured the requested number of frames for the filter.</summary>
        Completed,
        /// <summary>The twilight window closed for this filter (pinned at an exposure bound, sky ramping away); other filters may still be usable.</summary>
        FilterWindowClosed,
        /// <summary>A metering exposure returned no image.</summary>
        NoImage,
        /// <summary>The whole run's wall-clock deadline was reached.</summary>
        RunExpired,
        /// <summary>The whole run's wall-clock deadline was reached, and the sky was still on its way to a brightness that can be exposed for: the run began too early.</summary>
        SkyNotReady,
        /// <summary>Cancellation was requested.</summary>
        Cancelled
    }

    /// <summary>
    /// Automated <em>twilight sky-flat</em> acquisition. Points near the anti-solar zenith with tracking
    /// off (so the field drifts and stars average out of the flat master), then per OTA / installed filter
    /// re-meters the exposure every frame as the sky brightness ramps (via the pure
    /// <see cref="SkyFlatExposureSolver"/>) and keeps the in-tolerance frames as <see cref="FrameType.Flat"/>.
    /// Frames carry the same denormalised FITS metadata the lights do, so the stacker's
    /// <c>MasterFrameBuilder</c> groups + matches them with no extra wiring (identical output contract to the
    /// panel path in <see cref="Session.TakeFlatsAsync"/>).
    /// </summary>
    /// <param name="period">
    /// <see cref="TwilightPeriod.Dawn"/> (morning, sky brightening -> exposures shorten -> stop when too
    /// bright at min) or <see cref="TwilightPeriod.Dusk"/> (evening, sky darkening -> exposures lengthen ->
    /// stop when too dim at max). Dawn runs at the end-of-session flat hook; dusk runs at session start.
    /// </param>
    /// <remarks>
    /// Covers are opened (opposite of the panel path). A coarse solar-altitude gate skips the run outright
    /// when the window has clearly already passed in the terminal direction; the per-frame solver does the
    /// fine convergence and waits (bounded by <see cref="SessionConfiguration.FlatSkyMaxDuration"/>) while the
    /// sky ramps into band. Tracking is left off; <c>Finalise</c> (dawn) or the subsequent slew (dusk) handles
    /// the mount afterwards.
    /// </remarks>
    internal async ValueTask<bool> TakeSkyFlatsAsync(TwilightPeriod period, CancellationToken cancellationToken)
    {
        var cfg = Configuration;
        var target = cfg.FlatTargetAduFraction;
        var tolerance = cfg.FlatAduTolerance;
        var flatsPerFilter = Math.Max(1, cfg.FlatsPerFilter);
        var initialExposure = cfg.FlatInitialExposure ?? SessionConfiguration.DefaultFlatInitialExposure;
        var minExposure = cfg.FlatMinExposure ?? SessionConfiguration.DefaultFlatMinExposure;
        var maxExposure = cfg.FlatMaxExposure ?? SessionConfiguration.DefaultFlatMaxExposure;
        var tilt = cfg.FlatSkyMeridianTilt ?? SessionConfiguration.DefaultFlatSkyMeridianTilt;
        var maxDuration = cfg.FlatSkyMaxDuration ?? SessionConfiguration.DefaultFlatSkyMaxDuration;
        var settleInterval = cfg.FlatSkySettleInterval ?? SessionConfiguration.DefaultFlatSkySettleInterval;

        _currentActivity = $"Taking {period} sky flats\u2026";
        _logger.LogInformation(
            "Sky-flat acquisition starting ({Period}): target {Target:P0} +/- {Tolerance:P0}, {Count} frame(s)/filter, exposure [{Min:F3}s, {Max:F3}s], window <= {Duration}.",
            period, target, tolerance, flatsPerFilter, minExposure.TotalSeconds, maxExposure.TotalSeconds, maxDuration);

        var mount = Setup.Mount;

        // Sky flats image the open sky -> covers OPEN (opposite of the panel path).
        await MoveTelescopeCoversToStateAsync(CoverStatus.Open, cancellationToken).ConfigureAwait(false);

        // Coarse window gate: skip immediately if the sun has already passed the usable band in the
        // terminal direction (dawn already past the bright edge / dusk already past the dark edge).
        if (await SunPastSkyFlatWindowAsync(period, cfg.FlatSkySunAltitudeBrightDeg, cfg.FlatSkySunAltitudeDarkDeg, cancellationToken).ConfigureAwait(false) is { } sunAltDeg)
        {
            _logger.LogWarning("Sky-flat window for {Period} has already passed; skipping sky flats.", period);
            _missingFlats.Add(new MissingFlats("It is too late", period is TwilightPeriod.Dawn ? "morning sky flats" : "evening sky flats",
                $"They are taken until the Sun is {SunInWords(period is TwilightPeriod.Dawn ? cfg.FlatSkySunAltitudeBrightDeg : cfg.FlatSkySunAltitudeDarkDeg)}, and it is {SunInWords(sunAltDeg)} now."));
            return true;
        }

        // A mount that cannot goto cannot reach the patch of sky a twilight flat needs; the calibrator path is unaffected
        // (docs/plans/slew-less-mount.md).
        if (MountPointsWithoutGoto)
        {
            _logger.LogWarning("The mount cannot goto, so it cannot point near the zenith for {Period} sky flats; skipping them.", period);
            _missingFlats.Add(new MissingFlats("The mount cannot slew to the zenith by itself", "sky flats", "Take them with a flat panel."));
            return true;
        }

        // The slew is the run's first move of the mount (idempotent: dawn and the on-demand run have unparked already).
        if (!await UnparkForRunAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        // Point near the zenith, tilted toward the anti-solar sky (west at dawn, east at dusk) to minimise
        // the twilight gradient across the frame.
        var haTilt = period == TwilightPeriod.Dawn ? tilt : tilt.Negate();
        _logger.LogInformation("Slewing near zenith (HA {Ha:F2}h, Dec = site latitude) for {Period} sky flats.", haTilt.TotalHours, period);
        // A mount that does not get there, or cannot say so, costs the flats their pointing, not the flats. It is sent once more: a new connection on the way can
        // have stopped the goto, or made the mount forget it.
        var there = GotoOutcome.NotFinished;
        for (var attempt = 1; attempt <= 2 && there is GotoOutcome.NotFinished && !PositionLostEndsRun; attempt++)
        {
            there = await CatchAsync(ct => GotoZenithAsync(haTilt, leavesTheLimits: true, ct), cancellationToken, GotoOutcome.NotFinished).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        // Found before it was sent, or on its way, which throws: it was stopped there, and the telescope may look at the ground.
        if (PositionLostEndsRun)
        {
            _logger.LogWarning("The mount lost its position, so no {Period} sky flats are taken with it.", period);
            return false;
        }
        if (there is not GotoOutcome.Arrived)
        {
            _logger.LogWarning("Slew to the sky-flat zenith position did not complete cleanly; proceeding with current pointing.");
        }

        // Tracking OFF: the field drifts between frames so stars smear/move and the flat master's rejection
        // averages them out (no dither slews needed).
        if (mount.Driver.CanSetTracking)
        {
            _mountStopCommanded = true; // ours, not a driver-enforced limit stop
            await mount.Driver.SetTrackingAsync(false, cancellationToken).ConfigureAwait(false);
        }

        var deadlineUtc = _timeProvider.GetUtcNow().UtcDateTime + maxDuration;

        // Once the deadline has passed, how: what is left gets no flats, and no filter is changed for it.
        SkyFlatFilterOutcome? expired = null;
        for (var i = 0; i < Setup.Telescopes.Length && !cancellationToken.IsCancellationRequested; i++)
        {
            var telescope = Setup.Telescopes[i];
            var camDriver = telescope.Camera.Driver;
            var (filterWheel, positions) = ResolveFilterPositions(telescope);

            // Warm-start the exposure at the initial value; carry the converged value across filters since
            // adjacent filters usually land close (and the sky keeps drifting between them).
            var exposure = Clamp(initialExposure, minExposure, maxExposure);

            foreach (var position in positions)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var flatSet = FlatSetInWords(telescope, filterWheel, position);
                if (expired is { } how)
                {
                    _missingFlats.Add(MissingSkyFlats(how, period, flatSet, maxDuration));
                    continue;
                }

                var writtenBefore = _flatsWritten;
                var filterName = await PrepareFilterForFlatsAsync(i, telescope, camDriver, filterWheel, position, cancellationToken).ConfigureAwait(false);
                var (nextExposure, outcome) = await CaptureSkyFlatsForFilterAsync(
                    period, i, filterName, target, tolerance, minExposure, maxExposure,
                    exposure, flatsPerFilter, settleInterval, deadlineUtc, cancellationToken).ConfigureAwait(false);

                exposure = Clamp(nextExposure, minExposure, maxExposure);

                if (outcome is SkyFlatFilterOutcome.RunExpired or SkyFlatFilterOutcome.SkyNotReady)
                {
                    expired = outcome;
                }
                if (_flatsWritten == writtenBefore)
                {
                    _missingFlats.Add(MissingSkyFlats(outcome, period, flatSet, maxDuration));
                }
            }
        }

        _logger.LogInformation("Sky-flat acquisition complete ({Period}).", period);
        return true;
    }

    /// <summary>Why the twilight gave no flats for <paramref name="flatSet"/>.</summary>
    private static MissingFlats MissingSkyFlats(SkyFlatFilterOutcome outcome, TwilightPeriod period, string flatSet, TimeSpan maxDuration) => outcome switch
    {
        SkyFlatFilterOutcome.FilterWindowClosed =>
            new MissingFlats($"The sky was too {(period is TwilightPeriod.Dawn ? "bright" : "dark")} already", flatSet, "Start them earlier."),
        SkyFlatFilterOutcome.SkyNotReady =>
            new MissingFlats($"The sky was still too {(period is TwilightPeriod.Dawn ? "dark" : "bright")} after {maxDuration.TotalMinutes:F0} minutes", flatSet, "Start them later."),
        SkyFlatFilterOutcome.RunExpired =>
            new MissingFlats($"The {maxDuration.TotalMinutes:F0} minutes that sky flats may take were not enough", flatSet, "Take fewer for each filter."),
        _ => new MissingFlats(NoFlatImage, flatSet),
    };

    /// <summary>The Sun's altitude as it is said: "14° below the horizon".</summary>
    private static string SunInWords(double altitudeDeg)
        => altitudeDeg < 0 ? $"{-altitudeDeg:F0}° below the horizon" : $"{altitudeDeg:F0}° above the horizon";

    /// <summary>
    /// Captures twilight sky-flats for a single filter: meter -> keep-if-in-tolerance / adjust / wait / stop,
    /// re-centring the exposure against the drifting sky after each kept frame. Returns the exposure to
    /// warm-start the next filter with and why the loop ended.
    /// </summary>
    private async ValueTask<(TimeSpan Exposure, SkyFlatFilterOutcome Outcome)> CaptureSkyFlatsForFilterAsync(
        TwilightPeriod period,
        int otaIndex,
        string filterName,
        double target,
        double tolerance,
        TimeSpan minExposure,
        TimeSpan maxExposure,
        TimeSpan exposure,
        int flatsPerFilter,
        TimeSpan settleInterval,
        DateTime deadlineUtc,
        CancellationToken cancellationToken)
    {
        var kept = 0;
        var isWaiting = false;
        while (kept < flatsPerFilter)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return (exposure, SkyFlatFilterOutcome.Cancelled);
            }

            if (_timeProvider.GetUtcNow().UtcDateTime >= deadlineUtc)
            {
                _logger.LogWarning("Telescope #{TelescopeNumber} filter '{Filter}': sky-flat window deadline reached after {Kept}/{Total} frame(s).",
                    otaIndex + 1, filterName, kept, flatsPerFilter);
                return (exposure, isWaiting ? SkyFlatFilterOutcome.SkyNotReady : SkyFlatFilterOutcome.RunExpired);
            }

            var frame = await CaptureFlatFrameAsync(otaIndex, exposure, cancellationToken).ConfigureAwait(false);
            if (frame is null)
            {
                _logger.LogWarning("Telescope #{TelescopeNumber} filter '{Filter}': sky metering exposure returned no image; stopping this filter.", otaIndex + 1, filterName);
                return (exposure, SkyFlatFilterOutcome.NoImage);
            }

            SkyFlatDecision decision;
            try
            {
                var level = MeasureFlatLevel(frame);
                decision = SkyFlatExposureSolver.Decide(period, level, exposure, target, tolerance, minExposure, maxExposure);
                _logger.LogInformation(
                    "Telescope #{TelescopeNumber} filter '{Filter}': sky level {Level:P1} at {Exposure:F3}s -> {Action}.",
                    otaIndex + 1, filterName, level, exposure.TotalSeconds, decision.Action);

                if (decision.Action is SkyFlatAction.Capture)
                {
                    await WriteFlatToFitsFileAsync(frame, otaIndex, frame.ImageMeta.ExposureStartTime, kept + 1).ConfigureAwait(false);
                }
            }
            finally
            {
                frame.Release();
            }

            isWaiting = decision.Action is SkyFlatAction.Wait;
            switch (decision.Action)
            {
                case SkyFlatAction.Capture:
                    kept++;
                    exposure = decision.NextExposure; // re-centre against the drifting sky
                    break;

                case SkyFlatAction.Adjust:
                    exposure = decision.NextExposure;
                    break;

                case SkyFlatAction.Wait:
                    _logger.LogInformation("Telescope #{TelescopeNumber} filter '{Filter}': {Reason} Waiting {Settle} for the sky.", otaIndex + 1, filterName, decision.Reason, settleInterval);
                    await _timeProvider.SleepAsync(settleInterval, cancellationToken).ConfigureAwait(false);
                    break;

                case SkyFlatAction.Stop:
                    _logger.LogInformation("Telescope #{TelescopeNumber} filter '{Filter}': {Reason} No more sky flats for this filter ({Kept} captured).", otaIndex + 1, filterName, decision.Reason, kept);
                    return (exposure, SkyFlatFilterOutcome.FilterWindowClosed);
            }
        }

        _logger.LogInformation("Telescope #{TelescopeNumber} filter '{Filter}': captured {Kept} sky flat(s).", otaIndex + 1, filterName, kept);
        return (exposure, SkyFlatFilterOutcome.Completed);
    }

    /// <summary>
    /// Coarse solar-altitude gate for a sky-flat run. Returns the sun's altitude when the twilight window has clearly
    /// already passed in the terminal ramp direction (dawn: sun risen above the bright edge; dusk: sun sunk
    /// below the dark edge) so the run should be skipped rather than wait out the whole deadline. When the sun
    /// altitude cannot be computed (site unknown, ephemeris failure) it returns null, as inside the window (proceed). The site
    /// is the run's one (<see cref="Site"/>), settled with the mount when it connected; with none settled, when
    /// the routine is entered on its own, the mount's own.
    /// </summary>
    private async ValueTask<double?> SunPastSkyFlatWindowAsync(TwilightPeriod period, double brightDeg, double darkDeg, CancellationToken cancellationToken)
    {
        var site = Site ?? await Setup.Mount.Driver.GetSiteAsync(cancellationToken).ConfigureAwait(false);
        var sunAltDeg = site is null ? double.NaN : SolarAltitude.Degrees(_timeProvider.GetUtcNow(), site.Latitude, site.Longitude);
        if (!double.IsFinite(sunAltDeg))
        {
            _logger.LogWarning("Could not compute solar altitude for the sky-flat window gate; proceeding without it.");
            return null;
        }

        _logger.LogInformation("Sky-flat window gate ({Period}): sun altitude {Alt:F1} deg (usable band [{Dark:F1}, {Bright:F1}] deg).", period, sunAltDeg, darkDeg, brightDeg);
        var isPast = period switch
        {
            TwilightPeriod.Dawn => sunAltDeg > brightDeg, // already daylight -> missed the morning window
            TwilightPeriod.Dusk => sunAltDeg < darkDeg,   // already dark -> missed the evening window
            _ => false
        };
        return isPast ? sunAltDeg : null;
    }
}

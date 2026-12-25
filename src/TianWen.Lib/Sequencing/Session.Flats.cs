using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;

namespace TianWen.Lib.Sequencing;

internal partial record Session
{
    /// <summary>
    /// Flats the run was asked for and has none of. It goes on with the next telescope or filter, and whoever started it by hand is told at its end
    /// (<see cref="RunFlatsOnlyAsync"/>). A night is not failed for its flats, and does not ask.
    /// </summary>
    /// <param name="Cause">Why there are none, as a sentence that goes on with "for" and what they are for.</param>
    /// <param name="For">What they are for: a filter, a telescope.</param>
    /// <param name="Remedy">What a person can do about it, where there is something.</param>
    private readonly record struct MissingFlats(string Cause, string For, string? Remedy = null);

    private readonly List<MissingFlats> _missingFlats = [];
    private int _flatsWritten;

    /// <summary>The flats that are missing, a sentence for each cause: "The sky was too dark already for Ha, OIII. Start them earlier."</summary>
    private string MissingFlatsInWords()
        => string.Join(' ', _missingFlats
            .GroupBy(static missing => (missing.Cause, missing.Remedy), static missing => missing.For)
            .Select(static group => $"{group.Key.Cause} for {string.Join(", ", group.Distinct())}.{(group.Key.Remedy is { } remedy ? $" {remedy}" : "")}"));

    /// <summary>What a set of flats is for, in words: the filter, with its telescope where there are several; the telescope where it has no filter wheel.</summary>
    private string FlatSetInWords(OTA telescope, IFilterWheelDriver? filterWheel, int position)
        => position < 0 || filterWheel is null ? telescope.Name
            : Setup.Telescopes.Length > 1 ? $"{filterWheel.Filters[position].DisplayName} of {telescope.Name}"
            : filterWheel.Filters[position].DisplayName;

    private const string NoFlatPanel = "There is no flat panel";
    private const string NoFlatPanelRemedy = "Assign one to it in the equipment, or take sky flats.";
    private const string NoFlatImage = "The camera gave no image";

    /// <summary>
    /// Automated flat acquisition (end-of-session or on-demand). Dispatches on
    /// <see cref="SessionConfiguration.FlatSource"/>: <see cref="FlatIlluminationSource.TwilightSky"/> runs
    /// <em>dawn</em> sky-flats (<see cref="TakeSkyFlatsAsync"/>); <see cref="FlatIlluminationSource.Calibrator"/>
    /// (the default) runs cover/calibrator flats against any <see cref="Devices.ICoverDriver"/>; a flip-flat,
    /// a standalone lightbox / driver panel (e.g. Gemini FlatPanel Lite), or a hand-switched
    /// <see cref="Devices.ManualCoverDevice"/>, all handled by the SAME path with no device-kind branching.
    /// Per OTA it closes the cover (flip-flat panels illuminate the closed cover, a <c>NotPresent</c> cover
    /// is skipped), turns the calibrator on at a coarse brightness, then for every installed filter auto-exposes
    /// to <see cref="SessionConfiguration.FlatTargetAduFraction"/> (via the pure <see cref="FlatExposureSolver"/>)
    /// and writes <see cref="FrameType.Flat"/> frames. The frames carry the same denormalised FITS metadata
    /// (filter, temperature, gain, binning, sensor) the lights do, so the stacker's <c>MasterFrameBuilder</c>
    /// groups + matches them with no extra wiring. Runs at the imaging setpoint temperature (before
    /// <c>Finalise</c> warms the cameras).
    /// </summary>
    /// <remarks>
    /// OTAs without a calibrator panel are skipped with a warning. A manual panel is a <c>ManualCoverDevice</c>
    /// whose driver reports the calibrator Ready on demand and cannot control the analog brightness, so the
    /// exposure solver does the levelling. The mount sign and pointing are untouched; the cover is left closed
    /// for <c>Finalise</c> to handle.
    /// </remarks>
    internal async ValueTask TakeFlatsAsync(CancellationToken cancellationToken)
    {
        if (Configuration.FlatSource is FlatIlluminationSource.TwilightSky)
        {
            // A refused unpark is logged and recorded in FailureReason by UnparkForRunAsync; the flats are then skipped.
            if (!await TakeSkyFlatsAsync(TwilightPeriod.Dawn, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogWarning("Dawn sky flats skipped: {Reason}", _failureReason);
            }
            return;
        }

        var cfg = Configuration;
        var target = cfg.FlatTargetAduFraction;
        var tolerance = cfg.FlatAduTolerance;
        var maxBrackets = Math.Max(1, cfg.FlatMaxBrackets);
        var flatsPerFilter = Math.Max(1, cfg.FlatsPerFilter);
        var initialExposure = cfg.FlatInitialExposure ?? SessionConfiguration.DefaultFlatInitialExposure;
        var minExposure = cfg.FlatMinExposure ?? SessionConfiguration.DefaultFlatMinExposure;
        var maxExposure = cfg.FlatMaxExposure ?? SessionConfiguration.DefaultFlatMaxExposure;

        _logger.LogInformation(
            "Flat acquisition starting (calibrator): target {Target:P0} +/- {Tolerance:P0}, {Count} frame(s)/filter, up to {Brackets} bracket(s), exposure [{Min:F3}s, {Max:F3}s].",
            target, tolerance, flatsPerFilter, maxBrackets, minExposure.TotalSeconds, maxExposure.TotalSeconds);

        // Close any covers up-front (flip-flat panels illuminate the closed cover). A NotPresent cover -- a
        // standalone lightbox, a Gemini-style driver panel, or a manual hand-switched panel -- is skipped
        // gracefully.
        await MoveTelescopeCoversToStateAsync(CoverStatus.Closed, cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < Setup.Telescopes.Length && !cancellationToken.IsCancellationRequested; i++)
        {
            var telescope = Setup.Telescopes[i];
            var camDriver = telescope.Camera.Driver;

            if (telescope.Cover is not { } cover)
            {
                _logger.LogWarning("Telescope #{TelescopeNumber} '{Name}': no cover/calibrator device; skipping flats (assign a cover/calibrator or a Manual Light Panel to the OTA, or use FlatSource=TwilightSky for sky-flats).",
                    i + 1, telescope.Name);
                _missingFlats.Add(new MissingFlats(NoFlatPanel, telescope.Name, NoFlatPanelRemedy));
                continue;
            }

            // A failing cover connect (port unplugged/busy, identity mismatch) must skip this OTA like the
            // sibling precondition checks -- not abort the whole flat run (and, from RunAsync, fail a night
            // whose observation loop already completed).
            if (!await CatchAsync(ct => cover.ConnectAsync(DeviceHub, ct), cancellationToken).ConfigureAwait(false))
            {
                _logger.LogWarning("Telescope #{TelescopeNumber} '{Name}': could not connect cover/calibrator; skipping flats for this OTA.", i + 1, telescope.Name);
                _missingFlats.Add(new MissingFlats("The flat panel did not connect", telescope.Name));
                continue;
            }

            // Read after the connect, which can switch the wrapper to a driver the hub already held.
            var coverDriver = cover.Driver;

            if (await PollDriverReadAsync(coverDriver, coverDriver.GetCalibratorStateAsync, CalibratorStatus.Unknown, cancellationToken) is CalibratorStatus.NotPresent)
            {
                _logger.LogWarning("Telescope #{TelescopeNumber} '{Name}': cover has no calibrator panel; skipping flats.", i + 1, telescope.Name);
                _missingFlats.Add(new MissingFlats(NoFlatPanel, telescope.Name, NoFlatPanelRemedy));
                continue;
            }

            // A calibrator the driver can't dim (a hand-switched manual panel) needs the human to switch it
            // on and set a comfortable level first -- the solver then meters whatever light is present. Pause
            // for a user prompt; declining skips this OTA, and so does a run with nobody to ask (unless the
            // caller opted into UnattendedPromptResponse.Proceed, which only an operator-invoked flat run
            // should do). Driver-controlled panels (flip-flat / Gemini / ASCOM) set their own brightness
            // below and never prompt.
            if (!coverDriver.CanControlBrightness)
            {
                var proceed = await RequestUserConfirmationAsync(
                    "Manual flat panel",
                    $"Switch on the flat panel for telescope #{i + 1} ({telescope.Name}) and set a comfortable brightness, then Continue.",
                    cancellationToken,
                    // Only somebody standing at the scope can do this, which a remote observer must be told.
                    requiresPhysicalPresence: true).ConfigureAwait(false);
                if (!proceed)
                {
                    _logger.LogInformation("Telescope #{TelescopeNumber} '{Name}': user skipped manual-panel flats.", i + 1, telescope.Name);
                    _missingFlats.Add(new MissingFlats("Nobody said that the flat panel is on", telescope.Name));
                    continue;
                }
            }

            var brightness = ResolveCalibratorBrightness(coverDriver.MaxBrightness, cfg.FlatCalibratorBrightnessPercent);
            if (!await TurnCalibratorOnAndWaitAsync(coverDriver, brightness, i, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogError("Telescope #{TelescopeNumber} '{Name}': calibrator did not become ready; skipping flats for this OTA.", i + 1, telescope.Name);
                _missingFlats.Add(new MissingFlats("The flat panel did not come on", telescope.Name));
                continue;
            }

            try
            {
                await TakeFlatsForOtaAsync(i, telescope, camDriver, target, tolerance, maxBrackets, flatsPerFilter,
                    initialExposure, minExposure, maxExposure, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // Always turn the panel off, even if a filter failed mid-way.
                await CatchAsync(coverDriver.TurnOffCalibratorAndWaitAsync, cancellationToken, false).ConfigureAwait(false);
            }
        }

        _logger.LogInformation("Flat acquisition complete.");
    }

    /// <summary>Captures flats for every installed filter on one OTA (or a single no-filter pass).</summary>
    private async ValueTask TakeFlatsForOtaAsync(
        int otaIndex,
        OTA telescope,
        ICameraDriver camDriver,
        double target,
        double tolerance,
        int maxBrackets,
        int flatsPerFilter,
        TimeSpan initialExposure,
        TimeSpan minExposure,
        TimeSpan maxExposure,
        CancellationToken cancellationToken)
    {
        var (filterWheel, positions) = ResolveFilterPositions(telescope);

        foreach (var position in positions)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var filterName = await PrepareFilterForFlatsAsync(otaIndex, telescope, camDriver, filterWheel, position, cancellationToken).ConfigureAwait(false);
            _currentActivity = $"OTA {otaIndex + 1} · {filterName} · metering…";

            // Auto-exposure: bracket toward the target level, discarding the metering frames.
            var exposure = Clamp(initialExposure, minExposure, maxExposure);
            TimeSpan? convergedExposure = null;
            var (cause, remedy) = (NoFlatImage, default(string));
            for (var attempt = 0; attempt < maxBrackets && !cancellationToken.IsCancellationRequested; attempt++)
            {
                var meteringFrame = await CaptureFlatFrameAsync(otaIndex, exposure, cancellationToken).ConfigureAwait(false);
                if (meteringFrame is null)
                {
                    _logger.LogWarning("Telescope #{TelescopeNumber} filter '{Filter}': metering exposure returned no image; skipping filter.", otaIndex + 1, filterName);
                    break;
                }

                double level;
                try
                {
                    level = MeasureFlatLevel(meteringFrame);
                }
                catch
                {
                    meteringFrame.Release();
                    throw;
                }

                // Surface the metering frame in the GUI live preview. Ownership transfers to the
                // observable slot (the previously-published frame is released) -- the same low-risk
                // hand-off polar-align uses. Flat exposures are seconds apart, so at most one frame per
                // OTA is in flight and the camera pool is never starved.
                PublishFlatPreview(otaIndex, meteringFrame);

                var decision = FlatExposureSolver.Solve(level, exposure, target, tolerance, minExposure, maxExposure, attempt, maxBrackets);
                _logger.LogInformation(
                    "Telescope #{TelescopeNumber} filter '{Filter}': metering {Attempt}/{Max}: level {Level:P1} at {Exposure:F3}s -> {Action}{Next}.",
                    otaIndex + 1, filterName, attempt + 1, maxBrackets, level, exposure.TotalSeconds, decision.Action,
                    decision.Action is FlatExposureAction.Adjust ? $" (next {decision.NextExposure.TotalSeconds:F3}s)" : "");

                if (decision.Action is FlatExposureAction.Capture)
                {
                    convergedExposure = decision.NextExposure;
                    break;
                }

                if (decision.Action is FlatExposureAction.Fail)
                {
                    _logger.LogWarning("Telescope #{TelescopeNumber} filter '{Filter}': {Reason}", otaIndex + 1, filterName, decision.Reason);
                    (cause, remedy) = level > target ? ("The flat panel was too bright", "Lower its brightness.") : ("The flat panel was too dim", "Raise its brightness.");
                    break;
                }

                exposure = decision.NextExposure;
            }

            if (convergedExposure is not { } converged)
            {
                _logger.LogWarning("Telescope #{TelescopeNumber} filter '{Filter}': no converged flat exposure; no flats written for this filter.", otaIndex + 1, filterName);
                _missingFlats.Add(new MissingFlats(cause, FlatSetInWords(telescope, filterWheel, position), remedy));
                continue;
            }

            _logger.LogInformation("Telescope #{TelescopeNumber} filter '{Filter}': converged at {Exposure:F3}s; capturing {Count} flat(s).",
                otaIndex + 1, filterName, converged.TotalSeconds, flatsPerFilter);

            var writtenBefore = _flatsWritten;
            for (var frame = 0; frame < flatsPerFilter && !cancellationToken.IsCancellationRequested; frame++)
            {
                _currentActivity = $"OTA {otaIndex + 1} · {filterName} · flat {frame + 1}/{flatsPerFilter}";
                var flat = await CaptureFlatFrameAsync(otaIndex, converged, cancellationToken).ConfigureAwait(false);
                if (flat is null)
                {
                    _logger.LogWarning("Telescope #{TelescopeNumber} filter '{Filter}': flat frame #{Frame} returned no image.", otaIndex + 1, filterName, frame + 1);
                    continue;
                }

                try
                {
                    await WriteFlatToFitsFileAsync(flat, otaIndex, flat.ImageMeta.ExposureStartTime, frame + 1).ConfigureAwait(false);
                }
                catch
                {
                    flat.Release();
                    throw;
                }

                // Publish the kept flat to the GUI live preview (ownership transfer, previous released).
                PublishFlatPreview(otaIndex, flat);
            }

            if (_flatsWritten == writtenBefore)
            {
                _missingFlats.Add(new MissingFlats(NoFlatImage, FlatSetInWords(telescope, filterWheel, position)));
            }
        }
    }

    /// <summary>Starts a <see cref="FrameType.Flat"/> exposure, waits it out, and polls for the frame.</summary>
    private async ValueTask<Image?> CaptureFlatFrameAsync(int otaIndex, TimeSpan exposure, CancellationToken cancellationToken)
    {
        var camera = Setup.Telescopes[otaIndex].Camera.Driver;

        // Wait for the camera to be idle before arming the next exposure. One that does not say is not known to be.
        var idleGuard = 0;
        while (await PollSignOfLifeAsync(camera, camera.GetCameraStateAsync, cancellationToken) is not (CameraState.Idle or CameraState.Error or CameraState.NotConnected)
            && ++idleGuard < IDeviceDriver.MAX_FAILSAFE
            && !cancellationToken.IsCancellationRequested)
        {
            await _timeProvider.SleepAsync(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
        }

        await StartRunExposureAsync(otaIndex, exposure, FrameType.Flat, cancellationToken).ConfigureAwait(false);

        // Sleep the exposure, then poll until the frame is ready (with a generous download margin).
        await _timeProvider.SleepAsync(exposure, cancellationToken).ConfigureAwait(false);

        var polled = TimeSpan.Zero;
        var pollTimeout = exposure + TimeSpan.FromSeconds(10);
        do
        {
            if (await TryGetImageAsync(camera, cancellationToken).ConfigureAwait(false) is { Width: > 0, Height: > 0 } image)
            {
                return image;
            }

            await _timeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
            polled += TimeSpan.FromMilliseconds(100);
        }
        while (polled < pollTimeout
            && await PollSignOfLifeAsync(camera, camera.GetCameraStateAsync, cancellationToken) is not (CameraState.Error or CameraState.NotConnected)
            && !cancellationToken.IsCancellationRequested);

        return null;
    }

    /// <summary>
    /// Publishes a captured metering / flat frame to the observable preview slot
    /// (<see cref="LastCapturedImages"/>) the GUI live preview reads via <c>PollSession</c>, and CONSUMES
    /// it: a flat is written before it is published and a metering frame is measured before, so the caller
    /// is done with it and its hold ends here, while the slot's own lease keeps it on show until the next
    /// frame replaces it (<see cref="PublishCapturedImage"/>). Flat exposures are seconds apart, so the
    /// camera's recycle pool is never starved. An out-of-range OTA index has no slot, so the frame just goes
    /// back to its camera.
    /// </summary>
    private void PublishFlatPreview(int otaIndex, Image image)
    {
        // The slot's lease is its own, so republishing the frame already on show is safe: it holds a
        // fresh lease before the old one is released. That used to need a reference check here.
        PublishCapturedImage(otaIndex, image);
        image.Release();
    }

    /// <summary>Robust flat level as a fraction of the sensor ceiling (whole-frame median ADU / max ADU).</summary>
    private static double MeasureFlatLevel(Image image)
    {
        var stats = image.Statistics(0);
        var level = stats.Median ?? stats.Mean;
        var ceiling = stats.RescaledMaxValue ?? image.MaxValue;
        return ceiling > 0f ? level / ceiling : 0.0;
    }

    /// <summary>Maps a brightness percentage onto the driver's <c>MaxBrightness</c> (or passes it through when unknown).</summary>
    private static int ResolveCalibratorBrightness(int maxBrightness, int percent)
    {
        var pct = Math.Clamp(percent, 0, 100);
        return maxBrightness > 0
            ? Math.Max(1, (int)Math.Round(maxBrightness * (pct / 100.0)))
            : Math.Max(1, pct);
    }

    /// <summary>Turns the calibrator on and polls until it reports <see cref="CalibratorStatus.Ready"/>.</summary>
    private async ValueTask<bool> TurnCalibratorOnAndWaitAsync(ICoverDriver cover, int brightness, int otaIndex, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Telescope #{TelescopeNumber}: turning calibrator on at brightness {Brightness}.", otaIndex + 1, brightness);
        // A light that does not come on costs this OTA its flats, not the others theirs.
        if (!await CatchAsync(ct => cover.BeginCalibratorOn(brightness, ct), cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var guard = 0;
        while (!cancellationToken.IsCancellationRequested && SilentFor(cover) < MaxCoverSilence && ++guard < IDeviceDriver.MAX_FAILSAFE)
        {
            var state = await PollSignOfLifeAsync(cover, cover.GetCalibratorStateAsync, cancellationToken).ConfigureAwait(false);
            if (state is CalibratorStatus.Ready)
            {
                return true;
            }

            if (state is CalibratorStatus.Error or CalibratorStatus.NotPresent)
            {
                return false;
            }

            await _timeProvider.SleepAsync(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>
    /// Writes a flat frame under <c>&lt;output&gt;/Flats/&lt;date&gt;/&lt;filter&gt;/Flat/</c>. The
    /// path is cosmetic -- the stacker groups by FITS headers (IMAGETYP/FILTER/temperature/geometry),
    /// not folder layout -- so the frames are discovered and matched wherever they live under DataRoot.
    /// </summary>
    internal async ValueTask<string> WriteFlatToFitsFileAsync(Image image, int otaIndex, DateTimeOffset expStart, int frameNumber)
    {
        var meta = image.ImageMeta;
        var dateFolderUtc = expStart.ToString("yyyy-MM-dd", DateTimeFormatInfo.InvariantInfo);
        var frameFolder = Path.Combine(
            External.ImageOutputFolder.FullName,
            "Flats",
            dateFolderUtc,
            External.GetSafeFileName(meta.Filter.Name),
            meta.FrameType.ToString());
        Directory.CreateDirectory(frameFolder);

        var fitsFileName = External.GetSafeFileName($"flat_ota{otaIndex + 1}_{expStart:yyyy-MM-ddTHH_mm_ss}_{frameNumber:0000}.fits");
        var fitsFilePath = Path.Combine(frameFolder, fitsFileName);

        _logger.LogInformation("Writing flat FITS file {FitsFilePath}", fitsFilePath);
        await External.WriteFitsFileAsync(image, fitsFilePath);

        _flatsWritten++;
        _lastFramePath = fitsFilePath;
        return fitsFilePath;
    }

    /// <summary>
    /// Resolves the connected filter wheel (if any) and the list of filter positions to iterate for flats.
    /// Returns a single <c>-1</c> "no filter" pass when there is no connected wheel. Shared by the panel and
    /// twilight-sky flat paths.
    /// </summary>
    private static (IFilterWheelDriver? FilterWheel, int[] Positions) ResolveFilterPositions(OTA telescope)
    {
        var filterWheel = telescope.FilterWheel?.Driver is { Connected: true } fw ? fw : null;
        var filterCount = filterWheel?.Filters.Count ?? 0;
        return (filterWheel, filterCount > 0 ? Enumerable.Range(0, filterCount).ToArray() : [-1]);
    }

    /// <summary>
    /// Switches to <paramref name="position"/> (when a wheel is present) and stamps the filter / focuser
    /// denorm onto the camera so the FITS headers + output folder are correct -- the same helper the imaging
    /// loop, polar alignment and the preview button use. Returns the resulting filter name. Shared by the
    /// panel and twilight-sky flat paths.
    /// </summary>
    private async ValueTask<string> PrepareFilterForFlatsAsync(int otaIndex, OTA telescope, ICameraDriver camDriver, IFilterWheelDriver? filterWheel, int position, CancellationToken cancellationToken)
    {
        if (position >= 0 && filterWheel is not null)
        {
            await SwitchFilterIfNeededAsync(otaIndex, filterWheel, position, cancellationToken).ConfigureAwait(false);
        }

        await CameraExposureActions.StampDenormAsync(
            camDriver,
            otaName: telescope.Name,
            focalLengthMm: telescope.FocalLength,
            apertureMm: telescope.Aperture,
            focuser: telescope.Focuser?.Driver,
            filterWheel: filterWheel,
            logger: _logger,
            ct: cancellationToken).ConfigureAwait(false);

        return camDriver.Filter.Name;
    }

    private static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max)
        => value < min ? min : value > max ? max : value;
}

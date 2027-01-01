using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.Focus;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Guider;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.ColorCalibration;
using TianWen.Lib.Imaging.Grading;
using static TianWen.Lib.Stat.StatisticsHelper;

namespace TianWen.Lib.Sequencing;

internal partial record Session
{
    /// <summary>How many times the observation loop tries a slew that throws before it moves on to the next observation.</summary>
    internal const int MaxSlewAttemptsPerObservation = 3;

    internal async ValueTask ObservationLoopAsync(CancellationToken cancellationToken)
    {
        var guider = Setup.Guider;
        var mount = Setup.Mount;
        var sessionStartTime = await GetMountUtcNowAsync(cancellationToken);
        var sessionEndTime = await SessionEndTimeAsync(sessionStartTime, cancellationToken);

        // A slew that throws is retried, but not for ever: it used to `continue` on the same observation with no count,
        // so a mount whose goto always throws (one that cannot slew, the SkyGuider Pro) spun here until the session ended
        // (docs/plans/slew-less-mount.md). A guider that is lost each time it starts is repeated on the same count.
        var failedAttempts = 0;
        var failedAttemptsIndex = -1;
        bool MayTryAgain()
        {
            if (failedAttemptsIndex != ActiveObservationIndex)
            {
                failedAttemptsIndex = ActiveObservationIndex;
                failedAttempts = 0;
            }
            return ++failedAttempts < MaxSlewAttemptsPerObservation;
        }

        // The observation whose target was waited for until it had risen. Once: one that is too low even then gives way to a spare.
        var waitedToRiseIndex = -1;

        ScheduledObservation? observation;
        while ((observation = ActiveObservation) is not null
            && await GetMountUtcNowAsync(cancellationToken) < sessionEndTime
            && !cancellationToken.IsCancellationRequested
        )
        {
            // Honor the scheduler's allocated start: wait until (Start - lead) before committing
            // to the slew, so the altitude-optimised slot allocation actually happens at the
            // allocated time. Waiting BEFORE the slew (not after) avoids running the RA worm toward
            // the meridian and going stale on an early centering/refocus/guider start. Same-Start
            // and past-Start schedules (hosted API, legacy, existing tests) short-circuit instantly,
            // preserving the linear-advance behaviour.
            var startOutcome = await WaitForScheduledStartAsync(observation, sessionEndTime, cancellationToken);
            if (startOutcome == ScheduledStartOutcome.SessionEnded)
            {
                _logger.LogInformation(
                    "Scheduled start of {Observation} is beyond session end; ending observation loop.", observation);
                break;
            }

            // The mount first: one that is gone keeps the guiding from stopping too, and is what the person has to be told of.
            var refusal = await EnsureMountTracksAsync(cancellationToken);
            if (refusal is null)
            {
                _logger.LogInformation("Stop guiding to start slewing mount to target {Observation}.", observation);
                refusal = await EnsureGuidingStoppedAsync(cancellationToken);
            }

            // Found outside the imaging loop, which ends the run itself: as the guider started, on the way back from a flip, or in one of the waits above. A clean
            // end, whatever else those came to: every further target is reached from the same mount.
            if (MountEndsTheRun is { } reason)
            {
                _logger.LogError("The mount ends the run before {Observation} ({Reason}); ending observation loop cleanly.", observation, reason);
                await StopGuidingAsync(cancellationToken);
                break;
            }
            if (refusal is not null)
            {
                _observingEndedBy = refusal;
                return;
            }

            _currentActivity = $"Slewing to {observation.Target.Name}\u2026";

            // Set camera target early so centering plate-solve has correct metadata
            TakeFramesOf(observation);

            var hourAngleAtSlewTime = double.NaN;
            var pierSideAtSlewTime = PointingState.Unknown;
            try
            {
                var outcome = await GotoForObservationAsync(observation, observation.Target, cancellationToken).ConfigureAwait(false);
                if (outcome is GotoOutcome.NotPossible or GotoOutcome.BelowHorizonLimit)
                {
                    var maxWait = Configuration.MaxWaitForRisingTarget ?? SessionConfiguration.DefaultMaxWaitForRisingTarget;

                    // If target is rising and will clear the horizon soon, wait for it
                    if (outcome is GotoOutcome.BelowHorizonLimit
                        && waitedToRiseIndex != ActiveObservationIndex
                        && await EstimateTimeUntilTargetRisesAsync(observation.Target, Configuration.MinHeightAboveHorizon, maxWait, cancellationToken) is { } waitTime
                        && waitTime > TimeSpan.Zero)
                    {
                        _logger.LogInformation(
                            "Target {Target} is rising, waiting {WaitMinutes:F0} min until it clears {MinAlt}°.",
                            observation.Target, waitTime.TotalMinutes, Configuration.MinHeightAboveHorizon);
                        waitedToRiseIndex = ActiveObservationIndex;
                        await WaitAtRestAsync(await GetMountUtcNowAsync(cancellationToken) + waitTime, GetMountUtcNowAsync, cancellationToken);
                        continue; // the next pass goes there
                    }

                    // Still not available: try spare targets, then advance
                    if (Observations.TryGetNextSpare(_activeObservation, ref _spareIndex) is { } spare)
                    {
                        _logger.LogInformation("Primary target {Target} not available ({Outcome}), trying spare target {SpareTarget}.",
                            observation.Target, outcome, spare.Target);
                        observation = spare;
                        TakeFramesOf(spare);

                        outcome = await GotoForObservationAsync(spare, spare.Target, cancellationToken).ConfigureAwait(false);
                    }
                    if (outcome is GotoOutcome.NotPossible or GotoOutcome.BelowHorizonLimit)
                    {
                        _ = AdvanceObservation();
                        continue;
                    }
                }

                if (outcome is GotoOutcome.NotFinished)
                {
                    _logger.LogError("Failed to complete slewing of mount {Mount}", mount);

                    throw new InvalidOperationException($"Failed to complete slewing of mount {mount} while slewing to {observation.Target}");
                }

                // Every slew is waited for and centred: the target's own, the one after a wait for it to rise, and a spare's. The last two
                // were not, so the scout and the guider started on a mount still on its way.
                if (outcome is GotoOutcome.Arrived)
                {
                    // Read now that the mount is pointing at the target
                    // (BeginSlewToTargetAsync returns the pre-slew HA, which may be on a different pier side)
                    hourAngleAtSlewTime = await ResilientInvokeAsync(
                        mount.Driver, mount.Driver.GetHourAngleAsync,
                        ResilientCallOptions.IdempotentRead, cancellationToken);

                    // Capture pier side baseline so the imaging-loop flip state machine can later
                    // detect an out-of-band flip (firmware auto-flip past limit, handbox, :MNe/:MNw).
                    pierSideAtSlewTime = await CatchAsync(mount.Driver.GetSideOfPierAsync, cancellationToken, PointingState.Unknown);

                    // Iterative plate-solve + sync + reslew centering
                    if (!await CenterOnTargetAsync(observation.Target, 0, thresholdArcmin: 1.0, maxAttempts: 3, cancellationToken))
                    {
                        _logger.LogWarning("Centering on {Target} did not converge, continuing with current pointing.", observation.Target);
                    }

                    // After a power loss the restored position stands only once a plate solve has synced the mount (#1954).
                    if (!await ConfirmRestoredPositionAsync(mount.Driver, cancellationToken))
                    {
                        break;
                    }
                }

                if (MountEndsTheRun is not null)
                {
                    continue; // the next pass ends the loop
                }
            }
            catch (Exception ex)
            {
                if (MayTryAgain())
                {
                    _logger.LogError(ex, "Error while slewing to {Observation} (attempt {Attempt} of {Max}), retrying",
                        observation, failedAttempts, MaxSlewAttemptsPerObservation);
                }
                else
                {
                    _logger.LogError(ex, "Slewing to {Observation} failed {Max} times, moving on to the next observation",
                        observation, MaxSlewAttemptsPerObservation);
                    _ = AdvanceObservation();
                }

                continue;
            }

            // FOV obstruction probe: predictive scout + altitude nudge BEFORE guider/exposure
            // commitment. Catches "behind a tree" cases that would otherwise burn through
            // auto-focus + several full-length exposures before the deterioration check trips.
            // First observation has no previous baseline → ScoutAndProbeAsync returns Healthy.
            var scoutDecision = await RunObstructionScoutAsync(observation, cancellationToken);
            if (MountEndsTheRun is not null)
            {
                continue; // the next pass ends the loop
            }
            if (scoutDecision is null)
            {
                // The mount stands beside the target. The next pass points it there again, as often as one whose slew throws.
                if (!MayTryAgain())
                {
                    _logger.LogError("Skipping target {Observation} as the mount did not come back to it from the scout's nudge {Max} times.",
                        observation, MaxSlewAttemptsPerObservation);
                    _ = AdvanceObservation();
                }
                continue;
            }
            if (scoutDecision == ScoutOutcome.Advance)
            {
                _ = AdvanceObservation();
                continue;
            }
            // ScoutOutcome.Proceed → fall through to guider start

            _currentActivity = $"Starting guider on {observation.Target.Name}\u2026";
            var guidingSuccess = await StartGuidingAsync(cancellationToken).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("Cancellation requested, abort setting up guider \"{GuiderName}\" and quit observation loop.", guider.Driver);
                break;
            }
            else if (!guidingSuccess && !guider.Driver.Connected && MayTryAgain())
            {
                // The guider is gone, which says nothing against the target: the next pass waits for it, and ends the run where it does not come back.
                _logger.LogError("Guider \"{GuiderName}\" was lost as it started on {Observation} (attempt {Attempt} of {Max}).",
                    guider.Driver, observation, failedAttempts, MaxSlewAttemptsPerObservation);
                continue;
            }
            else if (!guidingSuccess && MountEndsTheRun is not null)
            {
                continue; // the next pass ends the loop
            }
            else if (!guidingSuccess)
            {
                _logger.LogError("Skipping target {Observation} as starting guider \"{GuiderName}\" failed after trying {GuiderTries} times.", observation, guider.Driver, Configuration.GuidingTries);
                _ = AdvanceObservation();
                continue;
            }

            // Optionally refocus when switching to a new target
            if (Configuration.AlwaysRefocusOnNewTarget && !_baselineByObservation.ContainsKey(ActiveObservationIndex))
            {
                _logger.LogInformation("Refocusing for new target {Target}.", observation.Target);
                await StopGuidingAsync(cancellationToken).ConfigureAwait(false);

                if (!await AutoFocusAllTelescopesAsync(cancellationToken))
                {
                    _logger.LogWarning("Auto-focus did not converge for all telescopes on new target, proceeding.");
                }

                // Where it does not start, the imaging loop's first pass sees that nothing guides.
                await StartGuidingAsync(cancellationToken).ConfigureAwait(false);
            }

            var imageLoopStart = await GetMountUtcNowAsync(cancellationToken);
            var imageLoopResult = await ImagingLoopAsync(observation, hourAngleAtSlewTime, pierSideAtSlewTime, cancellationToken).ConfigureAwait(false);
            if (imageLoopResult is ImageLoopNextAction.AdvanceToNextObservation)
            {
                _ = AdvanceObservation();
                continue;
            }
            else if (imageLoopResult is ImageLoopNextAction.RepeatCurrentObservation)
            {
                // TODO: increase test coverage for condition recovery, add more signals (mean background, etc.)
                continue;
            }
            else if (imageLoopResult is ImageLoopNextAction.DeviceUnrecoverable)
            {
                _logger.LogError("Driver escalation tripped during {Observation} after {Runtime:c}; ending observation loop cleanly.",
                    observation, await GetMountUtcNowAsync(cancellationToken) - imageLoopStart);
                break;
            }
            else if (imageLoopResult is ImageLoopNextAction.LimitReached)
            {
                // Not an error in the rig, so it does not advance to the next target either: every
                // remaining target is reached from the same mount, and the mount is now stopped or
                // parked at its limit.
                _logger.LogError("Mount safety limit reached during {Observation} after {Runtime:c} ({Verdict}); ending observation loop cleanly.",
                    observation, await GetMountUtcNowAsync(cancellationToken) - imageLoopStart, _limitVerdict.Describe());
                // The guider is still correcting a star that no longer moves, and on a stopped mount every
                // RA correction is a real axis move. Finalise stops it too, but flats may run first.
                await StopGuidingAsync(cancellationToken);
                break;
            }
            else
            {
                _logger.LogError("Imaging loop for {Observation} did not complete successfully, total runtime: {TotalRuntime:c}", observation, await GetMountUtcNowAsync(cancellationToken) - imageLoopStart);
                break;
            }
        } // end observation loop
    }

    /// <summary>
    /// Imaging loop for one observation, handles exposing frames + dithering, handles meridian flip.
    /// </summary>
    /// <param name="observation">Observation to image.</param>
    /// <param name="hourAngleAtSlewTime">provide hour angle current as of start of session, used to calculate meridian flip.</param>
    /// <param name="pierSideAtSlewTime">Pier side reported by the mount at slew completion. Defaults to <see cref="PointingState.Unknown"/>
    /// which disables out-of-band-flip detection: direct test callers without a real mount can omit this.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>loop result</returns>
    /// <exception cref="InvalidOperationException"></exception>
    /// <summary>
    /// Backstop for how long the imaging loop defers to the guider recovering a lock in place
    /// before forcing a clean restart. Tunable via
    /// <see cref="SessionConfiguration.GuiderRecoveryGrace"/>; see that doc for the rationale.
    /// </summary>
    private TimeSpan GuiderRecoveryGrace =>
        Configuration.GuiderRecoveryGrace ?? SessionConfiguration.DefaultGuiderRecoveryGrace;

    /// <summary>
    /// The wheel or the camera on which an OTA's next light has failed to start, and for how long it has been tried. Only the time from one failure to the next
    /// counts, and no more of it than <see cref="MaxCountedBetweenTries"/>: while exposures are held back (a flip, a dither, a pause) nothing is tried, so one
    /// failure before a long hold is not a silence that long.
    /// </summary>
    internal readonly record struct StartFailure(IDeviceDriver Device, long LastFailed, TimeSpan TriedFor)
    {
        /// <summary>Above the time between two ticks and a try to open the device, which can take half a minute.</summary>
        internal static readonly TimeSpan MaxCountedBetweenTries = TimeSpan.FromMinutes(1);

        /// <summary>It failed again, at <paramref name="now"/>, <paramref name="sinceLast"/> after the last time.</summary>
        internal StartFailure Again(long now, TimeSpan sinceLast)
            => this with { LastFailed = now, TriedFor = TriedFor + (sinceLast < MaxCountedBetweenTries ? sinceLast : MaxCountedBetweenTries) };
    }

    /// <summary>How <see cref="ImagingLoopAsync"/> should react to the guider's reported health.
    /// See <see cref="DecideGuiderIntervention"/>.</summary>
    internal enum GuiderInterventionAction
    {
        /// <summary>Guiding -- proceed with imaging.</summary>
        Proceed,
        /// <summary>Recovering a lock in place (Calibrating/Settling) within the grace budget --
        /// defer the next frame and let the driver finish; do NOT restart (that fights it).</summary>
        DeferForRecovery,
        /// <summary>Stopped, or "recovering" past the grace budget (a stuck settle) -- the session
        /// must (re)start guiding, and reschedule the target if that fails.</summary>
        Restart,
    }

    /// <summary>
    /// Decides how <see cref="ImagingLoopAsync"/> reacts to the guider's reported state. The
    /// built-in guider drops out of "Guiding" while it recovers a lock in place -- re-acquiring a
    /// star after a loss, or recalibrating after a divergence (states "Calibrating"/"Settling") --
    /// and bounds that recovery itself. Restarting from the session during that window fights the
    /// driver: GuideAsync throws "cannot start guiding in state Calibrating", the retry backs off,
    /// and the target is rescheduled even though guiding was recovering. So defer while it recovers
    /// in place, and only (re)start once it has genuinely stopped -- or, as a backstop, if a
    /// never-completing settle drags on past <paramref name="recoveryGrace"/>.
    /// </summary>
    internal static GuiderInterventionAction DecideGuiderIntervention(
        bool isGuiding, string? guiderState, TimeSpan recoveringFor, TimeSpan recoveryGrace)
    {
        if (isGuiding)
        {
            return GuiderInterventionAction.Proceed;
        }

        // "Calibrating"/"Settling" => the driver is recovering a lock in place (see the GetStatusAsync
        // state mappings in BuiltInGuiderDriver / FakeGuider / OpenPHD2). Give it room to the backstop.
        var recoveringInPlace = guiderState is "Calibrating" or "Settling";
        return recoveringInPlace && recoveringFor < recoveryGrace
            ? GuiderInterventionAction.DeferForRecovery
            : GuiderInterventionAction.Restart;
    }

    /// <summary>
    /// The picture of an exposure whose shutter has closed, or null when the camera gave none. A camera reads
    /// <see cref="CameraState.Download"/> until its picture is in place, so asking once can come too early (#2706).
    /// </summary>
    /// <param name="patience">How long to ask a camera that is not reading out.</param>
    /// <param name="downloadPatience">How long to ask one that is.</param>
    /// <param name="isLight">Whether the frame is a light of the OTA, which carries how well it was guided; a test frame does not.</param>
    private async ValueTask<Image?> FetchFrameAsync(
        ICameraDriver camDriver, int otaIndex, TimeSpan patience, TimeSpan downloadPatience, bool isLight, CancellationToken cancellationToken)
    {
        var spinDuration = TimeSpan.FromMilliseconds(100);
        for (var polled = TimeSpan.Zero; !cancellationToken.IsCancellationRequested; polled += spinDuration)
        {
            // Read before the picture is asked for: a readout that ends in between is asked for at once, not given up as idle.
            // A camera that does not say is asked for as long as an idle one.
            var state = await PollSignOfLifeAsync(camDriver, camDriver.GetCameraStateAsync, cancellationToken);

            // How well THIS sub was guided, for its header: stamped before each try, since GetImageAsync is the
            // one place an ImageMeta is built, so the try that takes the frame carries every guide sample
            // recorded by then. One whose guide frame straddles the close may be reported later and missed
            // (#1414). Null on an unguided rig, which writes no cards.
            camDriver.GuideStats = isLight ? ExposureGuideStats(otaIndex) : null;
            if (await TryGetImageAsync(camDriver, cancellationToken) is { Width: > 0, Height: > 0 } image)
            {
                return image;
            }

            if (state is CameraState.Error or CameraState.NotConnected
                || polled >= (state is CameraState.Reading or CameraState.Download ? downloadPatience : patience))
            {
                return null;
            }

            await _timeProvider.SleepAsync(spinDuration, cancellationToken);
        }

        return null;
    }

    /// <summary>Failed fetches of an idle camera's ready picture after which its frame is given up as lost (#2706).</summary>
    internal const int MaxFailedFetches = 3;

    /// <summary>The countdown of a camera with no frame to fetch: one held back from its next exposure is asked for no picture meanwhile.</summary>
    private const int NothingToFetch = int.MaxValue;

    /// <summary>What <see cref="CurrentActivity"/> says while no exposure starts until the meridian flip.</summary>
    internal const string WaitingForFlip = "Paused: waiting for the meridian flip…";

    /// <summary>What <see cref="CurrentActivity"/> says while imaging waits for the sky.</summary>
    internal const string WaitingForSky = "Paused: waiting for the sky to clear…";

    /// <summary>
    /// What the run knows of the sky over <paramref name="observation"/>: one cloud judge per OTA (#1977) and the light each took through the clearest sky.
    /// A new target starts with none. The loop starts again for the same one when a guider would not restart, a flip did not finish or the mount was
    /// put back where it was, and goes on with what it knew. With no clear light left to wait for, cloud over its first light would give the target up
    /// without a look at the sky.
    /// </summary>
    private async ValueTask<ObservationSky> SkyOfAsync(ScheduledObservation observation, CancellationToken cancellationToken)
    {
        if (Sky is { } known)
        {
            if (known.Observation == observation)
            {
                return known;
            }
            if (known.Index == ActiveObservationIndex)
            {
                // A spare stood in for this target, or this one does. The stars of the one field are no measure of the other's.
                for (var i = 0; i < Setup.Telescopes.Length; i++)
                {
                    ForgetDriftBaselines(i);
                    _frameMetricsHistory[i].Clear();
                }
            }
        }

        // The rig's clear nights the viewer recorded (#1976) let a target cloudy from its first light be judged against one;
        // an absent or unreadable file is none, and the run's own frames decide.
        var clearNights = Configuration.DetectCloudWhileImaging
            ? await LightGradeReferenceStore.LoadAsync(External, cancellationToken)
            : [];
        var storedSky = Configuration.DetectCloudWhileImaging
            ? await ExpectedSkyStore.LoadAsync(External, cancellationToken)
            : [];
        _cloudySince = new DateTimeOffset?[Setup.Telescopes.Length];
        return Sky = new ObservationSky(observation, ActiveObservationIndex,
            [.. Setup.Telescopes.Select(_ => new LiveCloudJudge(clearNights, storedSky))],
            [.. Setup.Telescopes.Select(static _ => new ClearSky())]);
    }

    internal async ValueTask<ImageLoopNextAction> ImagingLoopAsync(ScheduledObservation observation, double hourAngleAtSlewTime, PointingState pierSideAtSlewTime = PointingState.Unknown, CancellationToken cancellationToken = default)
    {
        var guider = Setup.Guider;
        var mount = Setup.Mount;
        var scopes = Setup.Telescopes.Length;

        // Ensure arrays are initialized (tests may call ImagingLoopAsync directly)
        if (_cameraStates.Length != scopes)
        {
            _cameraStates = CameraExposureState.UnsetFor(scopes);
        }
        if (_lastCapturedImages.Length != scopes)
        {
            EnsureCapturedImageSlots();
            _viewerChannels = new Imaging.Channel[]?[scopes];
        }
        if (_lastFrameMetrics.Length != scopes)
        {
            _lastFrameMetrics = new FrameMetrics[scopes];
            _frameMetricsHistory = CreateFrameMetricsHistory(scopes);
        }
        var frameNumbers = new int[scopes];

        // Live cloud judgement (#1977): one judge per OTA for this observation, and the light each OTA took through the clearest sky, which is what a
        // pause for cloud waits to see again.
        var (_, _, cloudJudges, clearSky) = await SkyOfAsync(observation, cancellationToken);

        // Per-telescope filter plan state
        // The plan is an altitude ladder: narrowband first (index 0), broadband last.
        // Ascending = true: traverse forward (0 → N-1), target is rising toward transit.
        // Ascending = false: traverse backward (N-1 → 0), target is descending after transit.
        var filterPlans = new FilterExposure[scopes][];
        var filterCursors = new int[scopes];
        var filterFrameCounters = new int[scopes];
        var filterAscending = hourAngleAtSlewTime < 0; // HA < 0 means east of meridian (rising)
        // A GEM flips at most once per target. Set after a successful (or detected) flip so the HA-window
        // decision can never re-fire for this observation; the backstop behind the destination-side gate.
        var hasFlipped = false;

        // A pending flip belongs to the target that is crossing, so the countdown starts unknown for each
        // observation and is only stamped once this loop actually reads HA below.
        MeridianFlipUtc = null;

        // The meridian flip + pre-meridian obstruction pause are a GERMAN-equatorial concern ONLY: the GEM's
        // counterweight bar would collide with the pier if it tracked past the meridian on the same side.
        // Fork/equatorial (AlignmentMode.Polar, OTA rides between the fork arms) and Alt-Az mounts track
        // straight across the meridian and never flip, so the entire detection block below is skipped for
        // them. Read once (cheap, effectively constant per session); default to GermanPolar on a read failure
        // so a transient glitch can never stop a real GEM from flipping.
        var isGermanEquatorial =
            await CatchAsync(mount.Driver.GetAlignmentAsync, cancellationToken, AlignmentMode.GermanPolar) == AlignmentMode.GermanPolar;
        var currentSubExposuresSec = new int[scopes];
        // The wheel slot each OTA's current frame is exposing through, read once the ladder's switch
        // has landed, so the frame's FrameMetrics names the filter it was actually taken through.
        var frameFilterPositions = new int[scopes];

        TakeFramesOf(observation);
        for (var i = 0; i < scopes; i++)
        {
            // Each telescope gets its own copy of the filter plan.
            // Single-position filter wheels (manual holders) get a single-entry plan
            // using the observation's first sub-exposure: they can't switch filters.
            var hasMultiFilterWheel = Setup.Telescopes[i].FilterWheel?.Driver is { Connected: true, Filters.Count: > 1 };
            filterPlans[i] = observation.FilterPlan.IsDefaultOrEmpty || !hasMultiFilterWheel
                ? [new FilterExposure(-1, observation.SubExposure)]
                : [.. observation.FilterPlan];

            // Start at beginning (ascending/rising) or end (descending/setting) of plan
            filterCursors[i] = filterAscending ? 0 : filterPlans[i].Length - 1;

            // Initialize with the starting filter entry's exposure
            currentSubExposuresSec[i] = (int)Math.Ceiling(filterPlans[i][filterCursors[i]].SubExposure.TotalSeconds);
        }

        // Tick = GCD/6, clamped to [1s, 5s]. Fast enough for responsive monitoring
        // (guiding, pier side, altitude) while keeping timer callback counts manageable.
        // The dither cadence counts FRAMES, not ticks, so no LCM is needed for it.
        var allSubExposuresSec = new HashSet<int>();
        for (var i = 0; i < scopes; i++)
        {
            foreach (var entry in filterPlans[i])
            {
                allSubExposuresSec.Add((int)Math.Ceiling(entry.SubExposure.TotalSeconds));
            }
        }

        var allExposuresArray = allSubExposuresSec.ToArray();
        var gcdSec = (int)GCD(allExposuresArray);
        var tickSec = Math.Clamp(gcdSec / 6, 1, 5);
        var tickDuration = TimeSpan.FromSeconds(tickSec);
        var framesSinceDither = new int[scopes];
        var expStartTimes = new DateTimeOffset[scopes];
        // Ticks to the fetch of each camera's frame, NothingToFetch from when it is in or lost to the next exposure.
        var expTicks = new int[scopes];
        // An exposure started whose frame is neither fetched, saved nor given up: the next one would clear it in the camera (#2706).
        var framePending = new bool[scopes];
        // Fetches in a row (a tick that finds the camera not idle starts the count again) that found the camera idle with a picture it said was ready but could not give: past MaxFailedFetches the
        // frame is lost, so a bad frame costs one frame and not the night.
        var failedFetches = new int[scopes];
        // The wheel or the camera on which an OTA's next light has failed to start, and for how long it has been tried (StartsAsync); null while its lights start.
        var startFailsOn = new StartFailure?[scopes];
        // The slot the wheel holds where the plan names none. A wheel that is started again turns to its first slot (QHY's CFW3), and the rest of the lights
        // would be taken through another filter.
        var heldSlots = new int[scopes];
        Array.Fill(heldSlots, -1);
        // The starlight of each OTA's newest light, and whether that light is still to be looked at (the looks at the end of a tick).
        var newestLight = new Starlight?[scopes];
        var toLookAt = new bool[scopes];
        // A pause for cloud, a refocus or a dither is due, and waits for the frames still under way; or the run waits for the flip. No exposure starts
        // meanwhile.
        var holdExposures = false;
        // The run is in the pause the user asked for before the meridian (MeridianFlipObstructionZoneMinutesBefore), which lasts to the flip.
        var pausedForFlip = false;
        var tickCount = 0;

        var imageWriteQueue = new Queue<QueuedImageWrite>();
        ImageLoopNextAction? next = null;
        var maxTicks = (int)(observation.Duration.TotalSeconds / tickSec);

        _currentActivity = null; // clear; PhaseStatusText takes over for imaging
        _logger.LogInformation(
            "ImagingLoop starting for {Target}: {FilterCount} filters, direction={Direction}, tick={TickSec}s, duration={Duration}, GCD={GCD}s.",
            observation.Target, observation.FilterPlan.Length,
            filterAscending ? "ascending" : "descending",
            tickSec, observation.Duration, gcdSec);
        _logger.LogInformation(
            "Memory at ImagingLoop start: working={WorkingMB:F0}MB, managed={ManagedMB:F0}MB",
            Environment.WorkingSet / (1024.0 * 1024),
            GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024));

        using var ticker = new PeriodicTimer(tickDuration, _timeProvider.System);

        // Every guide correction while this loop runs is a guide sample (#821).
        using var guideCorrections = ListenForGuideCorrections(guider.Driver);

        // When the guider is not guiding, this stamps when it first dropped out so we can tell a
        // brief in-place recovery (defer to it) from a stuck/stopped guider (restart). Reset
        // whenever guiding is healthy or after a successful restart. See DecideGuiderIntervention.
        long? guiderRecoveryStartedTicks = null;

        // A mount that does not answer has not said that it stopped: imaging goes on, and ends when it stays silent (TryFindSilentDriver below). One lost
        // reply used to end the target here. The catch is for a read that is cancelled, so that the frames in the queue are still written.
        while (!cancellationToken.IsCancellationRequested
            && mount.Driver.Connected
            && await CatchAsync(async ct => await PollSignOfLifeAsync(mount.Driver, mount.Driver.IsTrackingAsync, ct) ?? true, cancellationToken)
        )
        {
            tickCount++;
            Interlocked.Increment(ref _imagingLoopTicks);

            // Poll all device states (focuser temp/pos/moving, mount RA/Dec/HA/pier)
            await PollDeviceStatesAsync(cancellationToken);

            var isGuiding = await CatchAsync(guider.Driver.IsGuidingAsync, cancellationToken).ConfigureAwait(false);

            // Poll guider state, settle progress, and exposure each tick
            try
            {
                var (appState, _) = await guider.Driver.GetStatusAsync(cancellationToken);
                UpdateGuiderState(appState);
            }
            catch { /* ignore */ }

            try { _guiderSettleProgress = await guider.Driver.GetSettleProgressAsync(cancellationToken); } catch { /* ignore */ }
            try { _guideExposure = await guider.Driver.ExposureTimeAsync(cancellationToken); } catch { /* ignore */ }

            // Poll the guide stats each tick for the guider panel's RMS (also during settling, the guide
            // loop still corrects). The guide SAMPLES are not polled: they come from the guider's own
            // corrections (guideCorrections above), one per guide frame at the frame's time (#821).
            var isSettlingOrGuiding = isGuiding || _guiderState is "Settling";
            if (isSettlingOrGuiding)
            {
                try
                {
                    if (await guider.Driver.GetStatsAsync(cancellationToken) is { } gs)
                    {
                        UpdateGuideStats(gs);
                    }
                }
                catch { /* ignore */ }
            }

            if (isGuiding)
            {
                guiderRecoveryStartedTicks = null; // healthy -> reset the recovery clock
            }
            else
            {
                guiderRecoveryStartedTicks ??= _timeProvider.GetTimestamp();
                var recoveringFor = _timeProvider.GetElapsedTime(guiderRecoveryStartedTicks.Value);

                if (DecideGuiderIntervention(isGuiding, _guiderState, recoveringFor, GuiderRecoveryGrace)
                    is GuiderInterventionAction.DeferForRecovery)
                {
                    // The guider is recovering a lock in place (re-acquire after a star loss,
                    // recalibrate after a divergence). It bounds that itself; restarting here would
                    // fight it (see DecideGuiderIntervention). Defer the next frame and let it finish.
                    _logger.LogDebug(
                        "Guider recovering in place ({GuiderState}) on {Target} for {Elapsed:F0}s; deferring next frame instead of restarting.",
                        _guiderState, observation.Target.Name, recoveringFor.TotalSeconds);
                    await ticker.WaitForNextTickAsync(cancellationToken);
                    continue;
                }

                // Restart: genuinely stopped, or a stuck settle past the grace backstop. Surface why
                // it stopped, force-stop any stuck recovery so the (re)start isn't rejected, then
                // restart -- rescheduling the target only if that fails.
                while (_guidingErrors.TryDequeue(out var guidingError))
                {
                    _logger.LogWarning("Guider reported an error before stopping on {Target}: {Message}",
                        observation.Target.Name, guidingError.Message);
                }

                if (_guiderState is "Calibrating" or "Settling")
                {
                    _logger.LogWarning(
                        "Guider stuck recovering ({GuiderState}) for {Elapsed:F0}s on {Target}; forcing a clean restart.",
                        _guiderState, recoveringFor.TotalSeconds, observation.Target.Name);
                    await StopGuidingAsync(cancellationToken).ConfigureAwait(false);
                }

                var guiderRestartedSuccess =
                    await CatchAsync(guider.Driver.ConnectAsync, cancellationToken) &&
                    await StartGuidingAsync(cancellationToken);

                if (cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning("Cancellation requested, abort setting up guider \"{GuiderName}\" and quit imaging loop for observation {Observation}.", guider.Driver, observation);
                    next = ImageLoopNextAction.BreakObservationLoop;
                    break;
                }
                else if (!guiderRestartedSuccess)
                {
                    _logger.LogError("Reschedule target {Observation} as starting guider \"{GuiderName}\" failed after trying {GuiderTries} times.", observation, guider.Driver, Configuration.GuidingTries);
                    next = ImageLoopNextAction.RepeatCurrentObservation;
                    break;
                }

                guiderRecoveryStartedTicks = null; // restarted OK -> reset the recovery clock
            }

            for (var i = 0; i < scopes; i++)
            {
                var telescope = Setup.Telescopes[i];
                var camerDriver = telescope.Camera.Driver;
                // One that does not say it is idle starts nothing on this tick.
                if (await PollSignOfLifeAsync(camerDriver, camerDriver.GetCameraStateAsync, cancellationToken) is CameraState.Idle)
                {
                    // Its shutter closed while the loop was held up (a settle, a guider recovery), and the ticks the ticker dropped
                    // meanwhile left the countdown behind: fetch on the next tick, and start nothing over the finished frame. A camera
                    // idle more than a tick before its close has lost that exposure, and starts again below.
                    if (framePending[i]
                        && expStartTimes[i] + TimeSpan.FromSeconds(currentSubExposuresSec[i]) - _timeProvider.GetUtcNow() <= tickDuration)
                    {
                        expTicks[i] = Math.Min(expTicks[i], 1);
                        continue;
                    }

                    if (holdExposures)
                    {
                        ShowIdle(i);
                        continue;
                    }

                    // Advance filter cursor if the current batch is complete
                    var plan = filterPlans[i];
                    var cursor = filterCursors[i];
                    var currentEntry = plan[cursor];

                    if (filterFrameCounters[i] >= currentEntry.Count && plan.Length > 1)
                    {
                        var prevCursor = cursor;
                        filterFrameCounters[i] = 0;
                        cursor = AdvanceFilterCursor(ref filterCursors[i], plan.Length, filterAscending);
                        currentEntry = plan[cursor];

                        _logger.LogInformation(
                            "Telescope #{TelescopeNumber}: filter ladder step {PrevCursor} → {Cursor} ({Direction}), next filter position {FilterPosition}.",
                            i + 1, prevCursor, cursor, filterAscending ? "ascending" : "descending", currentEntry.FilterPosition);
                    }

                    // Switch filter if needed
                    var slot = currentEntry.FilterPosition >= 0 ? currentEntry.FilterPosition : heldSlots[i];
                    if (slot >= 0 && telescope.FilterWheel?.Driver is { Connected: true } filterWheelDriver
                        && !await StartsAsync(i, filterWheelDriver, ct => SwitchFilterIfNeededAsync(i, filterWheelDriver, slot, ct)))
                    {
                        continue;
                    }

                    // Stamp per-exposure FITS denorm fields (focuser position, filter)
                    // via the shared helper -- same path used by polar alignment and the
                    // live preview button so the three never drift on FITS metadata.
                    // Target/site/optics are managed separately by Session.Lifecycle and
                    // the scheduled-observation logic, so we skip those args here.
                    await CameraExposureActions.StampDenormAsync(
                        camerDriver,
                        otaName: telescope.Name,
                        focalLengthMm: telescope.FocalLength,
                        apertureMm: telescope.Aperture,
                        focuser: telescope.Focuser?.Driver,
                        filterWheel: telescope.FilterWheel?.Driver,
                        logger: _logger,
                        ct: cancellationToken).ConfigureAwait(false);

                    frameFilterPositions[i] = await GetCurrentFilterPositionAsync(i, cancellationToken);
                    if (slot < 0)
                    {
                        heldSlots[i] = frameFilterPositions[i];
                    }

                    var subExposureSec = (int)Math.Ceiling(currentEntry.SubExposure.TotalSeconds);
                    currentSubExposuresSec[i] = subExposureSec;
                    var frameExpTime = TimeSpan.FromSeconds(subExposureSec);
                    if (!await StartsAsync(i, camerDriver,
                        async ct => expStartTimes[i] = await StartRunExposureAsync(i, frameExpTime, FrameType.Light, ct)))
                    {
                        continue;
                    }
                    framePending[i] = true;
                    // This exposure's guide tally: every correction from here to the close is counted, not the ring's last 300 (#2100)
                    OpenExposureGuideWindow(i, expStartTimes[i], frameExpTime);
                    // Rounded UP, so the tick a frame is fetched on comes less than one tick before its shutter closes (the
                    // ticker's phase is not the exposure's): rounded down, a 20 s sub on 3 s ticks was fetched at 15 to 18 s
                    expTicks[i] = (subExposureSec + tickSec - 1) / tickSec;
                    filterFrameCounters[i]++;
                    var frameNo = ++frameNumbers[i];

                    var focuserTemp = await CatchAsync(async ct => telescope.Focuser?.Driver is { Connected: true } f ? await f.GetTemperatureAsync(ct) : double.NaN, cancellationToken, double.NaN);
                    var focuserMoving = await CatchAsync(async ct => telescope.Focuser?.Driver is { Connected: true } f && await f.GetIsMovingAsync(ct), cancellationToken, false);
                    _cameraStates[i] = new CameraExposureState(i, expStartTimes[i], frameExpTime, frameNo,
                        camerDriver.Filter.DisplayName, camerDriver.FocusPosition, Devices.CameraState.Exposing,
                        focuserTemp, focuserMoving);

                    _logger.LogInformation("Camera #{CameraNumber} {CamerName} starting {ExposureStartTime} exposure of frame #{FrameNo} (filter: {Filter}).",
                        i + 1, camerDriver.Name, frameExpTime, frameNo, camerDriver.Filter);
                }
            }

            await WriteQueuedImagesToFitsFilesAsync().ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("Cancellation requested, all images in queue written to disk, abort image acquisition and quit imaging loop");
                next = ImageLoopNextAction.BreakObservationLoop;
                break;
            }

            // The mount lost its position and the run was told to end (#1954): drain the writes and stop, under the reason the
            // prompt's answer left in FailureReason.
            if (PositionLostEndsRun)
            {
                _logger.LogError("The mount lost its position and it was not restored; ending the observation.");
                await WriteQueuedImagesToFitsFilesAsync();
                next = ImageLoopNextAction.DeviceUnrecoverable;
                break;
            }

            // It lost its position and it was restored: the power loss stopped tracking, so point the target again.
            if (Interlocked.Exchange(ref _repointAfterPositionRestore, 0) == 1)
            {
                _logger.LogWarning("The mount's position was restored; pointing {Observation} again.", observation);
                await WriteQueuedImagesToFitsFilesAsync();
                next = ImageLoopNextAction.RepeatCurrentObservation;
                break;
            }

            // A mechanical limit was hit and acted on by the poll. Nothing is broken -- the rig
            // reached the edge of where it may point -- so drain writes and end the night the same
            // way an unrecoverable driver does, but under its own name.
            if (Volatile.Read(ref _limitReached))
            {
                _logger.LogError("Mount safety limit reached ({Verdict}); ending the observation.", _limitVerdict.Describe());
                await WriteQueuedImagesToFitsFilesAsync();
                next = ImageLoopNextAction.LimitReached;
                break;
            }

            // Driver-fault escalation: if any driver has burned through the allowed
            // reconnect budget, drain pending writes and bail out cleanly.
            if (TryFindEscalatedDriver() is { } escalated)
            {
                _logger.LogError(
                    "Driver {Device} crossed fault threshold ({Count}/{Threshold}); aborting observation as DeviceUnrecoverable.",
                    escalated.Name, GetFaultCount(escalated), Configuration.DeviceFaultEscalationThreshold);
                _observingEndedBy = KeepsLosingItsConnection(escalated);
                await WriteQueuedImagesToFitsFilesAsync();
                next = ImageLoopNextAction.DeviceUnrecoverable;
                break;
            }

            if ((TryFindSilentDriver() ?? TryFindWhatStartsNoLight()) is { } silent)
            {
                _logger.LogError("{Device} has answered nothing for {Silence}, or started no light; aborting observation as DeviceUnrecoverable.", silent.Name, MaxDeviceSilence);
                _observingEndedBy = DoesNotAnswer(silent);
                await WriteQueuedImagesToFitsFilesAsync();
                next = ImageLoopNextAction.DeviceUnrecoverable;
                break;
            }

            await ticker.WaitForNextTickAsync(cancellationToken);

            var anyLanded = false;
            for (var i = 0; i < scopes && !cancellationToken.IsCancellationRequested; i++)
            {
                var tick = --expTicks[i];

                var camDriver = Setup.Telescopes[i].Camera.Driver;
                if (tick <= 0)
                {
                    var frameExpTime = TimeSpan.FromSeconds(currentSubExposuresSec[i]);
                    var frameNo = frameNumbers[i];

                    // That tick can still come before the shutter closes: wait out the rest, under a tick, rather than
                    // fail a fetch, log it as an error and try again a tick later (#1414). And it can come more than a tick
                    // before: the ticker drops the ticks a late continuation missed and delivers one at once, so after a wait
                    // ahead of an exposure (a settle) the countdown counts ticks that came before the shutter opened, and ran
                    // out 5 to 10 s early on 30 s subs. Then there is nothing to fetch yet: look again next tick, as while
                    // the countdown runs.
                    var untilClosed = expStartTimes[i] + frameExpTime - _timeProvider.GetUtcNow();
                    if (untilClosed > tickDuration)
                    {
                        continue;
                    }
                    if (untilClosed > TimeSpan.Zero)
                    {
                        await _timeProvider.SleepAsync(untilClosed, cancellationToken);
                    }
                    if (await FetchFrameAsync(camDriver, i, tickDuration / 5, tickDuration / 5, isLight: true, cancellationToken) is { } image)
                    {
                        anyLanded = true;
                        toLookAt[i] = true;
                        framesSinceDither[i]++;
                        framePending[i] = false;
                        expTicks[i] = NothingToFetch;
                        failedFetches[i] = 0;
                        _cameraStates[i] = _cameraStates[i] with { State = Devices.CameraState.Download };

                        _logger.LogInformation("Camera #{CameraNumber} {CameraName} finished {ExposureStartTime} exposure of frame #{FrameNo}",
                            i + 1, camDriver.Name, frameExpTime, frameNo);

                        // 1. Enqueue raw image for FITS write: image holds its own ChannelBuffer ref via AddRef in GetImageAsync
                        var queuedWrite = new QueuedImageWrite(image, observation, expStartTimes[i], frameNo, frameExpTime, i);
                        imageWriteQueue.Enqueue(queuedWrite);

                        // Drop camera's ref: the Image's ChannelBuffer ref keeps the float[,] alive until Release()

                        // 2. Pass raw image to GPU: shader does debayer + normalize + stretch.
                        //    Star detection runs on raw channel 0 (works for both mono and Bayer).
                        FrameMetrics metrics = default;
                        if (i < _lastCapturedImages.Length)
                        {
                            // On show until the next frame replaces it. The slot holds its own lease,
                            // so the write queue's release after the FITS write ends only the session's
                            // hold, not what a preview can read.
                            PublishCapturedImage(i, image);

                            var stars = await image.FindStarsAsync(image.ReferenceStarChannel, snrMin: 10, maxStars: 1000, cancellationToken: cancellationToken);
                            var currentGain = await GainOfFramesAsync(i, cancellationToken);
                            metrics = FrameMetrics.FromStarList(stars, frameExpTime, currentGain, frameFilterPositions[i], image.Width, image.Height);
                            _lastFrameMetrics[i] = metrics;
                            newestLight[i] = Starlight.Of(image, stars, frameExpTime);

                            // Is this light cloud? A cloud light is kept out of the focus trend and baselines, since its
                            // HFD and star count describe the sky, not the focus (#1977).
                            JudgeCloud(i, frameNo, image, stars, queuedWrite);

                            // So is one with next to no stars, judged or not.
                            if (!IsCloudy(i) && metrics.IsValid)
                            {
                                _frameMetricsHistory[i].Add(metrics);
                            }
                        }

                        // 3. Add to exposure log + frame history with metrics
                        var newTotal = Interlocked.Increment(ref _totalFramesWritten);
                        Interlocked.Add(ref _totalExposureTimeTicks, frameExpTime.Ticks);
                        // Sustained healthy frames decay the per-driver fault counters so a
                        // bad hour doesn't poison the rest of the session.
                        DecayFaultCountersOnFrameSuccess();
                        _logger.LogInformation("Frame #{FrameNo} fetched for camera #{CameraNum}, total frames: {Total}",
                            frameNo, i + 1, newTotal);
                        var logEntry = new ExposureLogEntry(
                            Timestamp: expStartTimes[i],
                            TargetName: observation.Target.Name,
                            FilterName: camDriver.Filter.DisplayName,
                            Exposure: frameExpTime,
                            FrameNumber: frameNo,
                            MedianHfd: metrics.MedianHfd,
                            StarCount: metrics.StarCount);
                        _exposureLog.Enqueue(logEntry);
                        FrameWritten?.Invoke(this, new FrameWrittenEventArgs(logEntry));
                    }
                    else
                    {
                        Interlocked.Increment(ref _fetchesGivenUp);
                        // Still reading out, or in place since the last try: the next tick asks again. Idle without a picture: it is lost.
                        // A camera that does not say what it does, or whether it has the picture, may well have it: asked again too.
                        var state = await PollSignOfLifeAsync(camDriver, camDriver.GetCameraStateAsync, cancellationToken);
                        framePending[i] = state is null or CameraState.Exposing or CameraState.Reading or CameraState.Download
                            || await PollDriverReadAsync(camDriver, camDriver.GetImageReadyAsync, true, cancellationToken);
                        if (framePending[i] && state is CameraState.Idle && ++failedFetches[i] >= MaxFailedFetches)
                        {
                            _logger.LogError("Camera #{CameraNumber} {CameraName} is idle with a picture it cannot give after {Fetches} fetches: frame #{FrameNo} is lost and the next exposure starts.{Usb}",
                                i + 1, camDriver.Name, failedFetches[i], frameNo, UsbTroubleBeside(camDriver, expStartTimes[i]));
                            framePending[i] = false;
                        }
                        if (!framePending[i] || state is not (null or CameraState.Idle))
                        {
                            failedFetches[i] = 0;
                        }
                        if (!framePending[i] && state is CameraState.Idle)
                        {
                            expTicks[i] = NothingToFetch;
                        }
                        _logger.LogError("Failed fetching camera #{CameraNumber)} {CameraName} {ExposureStartTime} exposure of frame #{FrameNo}, camera state: {CameraState}.{Usb}",
                            i + 1, camDriver.Name, frameExpTime, frameNo, state, UsbTroubleBeside(camDriver, expStartTimes[i]));
                    }
                }
            }

            // Check if scheduled observation duration has elapsed (tick-based to avoid clock drift)
            if (tickCount >= maxTicks)
            {
                _logger.LogInformation(
                    "Observation duration {Duration} for target {Target} has elapsed ({TickCount}/{MaxTicks} ticks), advancing.",
                    observation.Duration, observation.Target, tickCount, maxTicks);
                await WriteQueuedImagesToFitsFilesAsync();
                break; // falls through to return AdvanceToNextObservation
            }

            // Check if target has dropped below minimum altitude
            if (await TryGetTransformAsync(cancellationToken) is { } altTransform
                && await mount.Driver.TryTransformJ2000ToMountNativeAsync(
                    altTransform, observation.Target.RA, observation.Target.Dec,
                    updateTime: false, cancellationToken) is { } altCoords
                && altCoords.Alt < Configuration.MinHeightAboveHorizon)
            {
                _logger.LogInformation(
                    "Target {Target} dropped below minimum altitude ({Alt:F1}° < {Min}°), advancing.",
                    observation.Target, altCoords.Alt, Configuration.MinHeightAboveHorizon);
                await WriteQueuedImagesToFitsFilesAsync();
                break; // falls through to return AdvanceToNextObservation
            }

            // Observe + decide flip action.
            // For AcrossMeridian targets: composite check (obstruction zone + HA window + pier change); 
            //   trust observed state so a firmware auto-flip / handbox / track-past-meridian all work.
            // For non-AcrossMeridian targets: keep the legacy HA-jump detection, if the pier side
            //   changes unexpectedly, abort the target.
            // A tick that cannot tell (the hour angle does not read, the mount is slewing or does not say) leaves the pause before the flip as it is.
            var flipAction = pausedForFlip ? FlipAction.WaitForObstructionClear : FlipAction.Continue;
            if (isGermanEquatorial && !await CatchAsync(mount.Driver.IsSlewingAsync, cancellationToken, true))
            {
                if (observation.AcrossMeridian)
                {
                    var currentHA = await CatchAsync(mount.Driver.GetHourAngleAsync, cancellationToken, double.NaN);
                    var currentPier = await GetSideOfPierAsync(cancellationToken);
                    var pierSideChanged = pierSideAtSlewTime != PointingState.Unknown
                        && currentPier != PointingState.Unknown
                        && currentPier != pierSideAtSlewTime;

                    // Is the mount already on the destination side for where it points? If so, no flip is
                    // needed even though HA is past the meridian: we slewed straight to a target that had
                    // already crossed (joined an in-progress AcrossMeridian observation), or we are already
                    // re-acquired on the new side. Without this, a mount whose reported pier side never
                    // changes (SkyWatcher: Dec-encoder Normal throughout a west track) flips forever.
                    var destinationPier = await CatchAsync(
                        ct => mount.Driver.DestinationSideOfPierAsync(observation.Target.RA, observation.Target.Dec, ct),
                        cancellationToken, PointingState.Unknown);
                    var alreadyOnCorrectSide = currentPier != PointingState.Unknown
                        && destinationPier != PointingState.Unknown
                        && currentPier == destinationPier;

                    if (!double.IsNaN(currentHA))
                    {
                        // Setup.MountLimits clamps the flip window: the rig's mechanical bound caps how
                        // late a flip may be scheduled, so the limit can never stop the mount at the
                        // moment it was about to flip.
                        flipAction = MeridianFlipDecision.DecideFlipAction(
                            currentHA, pierSideChanged, alreadyOnCorrectSide, hasFlipped, Configuration,
                            Setup.MountLimits);

                        // Published from the same HA reading the decision was taken on, so the countdown a
                        // dashboard shows and the flip the loop performs can never disagree. Null once we
                        // have flipped (or are already on the destination side): the countdown would
                        // otherwise point at a flip that is never coming.
                        MeridianFlipUtc = !hasFlipped && !alreadyOnCorrectSide
                            && MeridianFlipDecision.TimeUntilFlip(currentHA, Configuration) is { } untilFlip
                            ? _timeProvider.GetUtcNow() + untilFlip
                            : null;
                    }
                }
                else if (!await mount.Driver.IsOnSamePierSideAsync(hourAngleAtSlewTime, cancellationToken))
                {
                    // Out-of-band pier-side change for a target that wasn't supposed to cross; abort.
                    flipAction = FlipAction.CommandFlip;
                }
            }

            if (flipAction is FlipAction.WaitForObstructionClear)
            {
                if (!pausedForFlip)
                {
                    pausedForFlip = true;
                    _currentActivity = WaitingForFlip;
                    _logger.LogInformation(
                        "{Target} is within {ObsMin:F1} min of the meridian: no exposure starts until the flip.",
                        observation.Target, Configuration.MeridianFlipObstructionZoneMinutesBefore);
                }
                // Exposures start at the top of the loop, so skipping the rest of this tick holds none of them back: the hold does. A frame under way
                // is fetched and saved as ever.
                ForgetLooks();
                holdExposures = true;
                continue;
            }
            if (pausedForFlip)
            {
                pausedForFlip = false;
                _currentActivity = null;
            }

            if (flipAction is FlipAction.CommandFlip or FlipAction.AlreadyFlipped)
            {
                ForgetLooks();

                // write all images before stopping
                await WriteQueuedImagesToFitsFilesAsync();

                // Let nearly-complete exposures finish; only abort if mostly remaining
                var longestWait = TimeSpan.FromSeconds(30);
                for (var i = 0; i < scopes; i++)
                {
                    var camDriver = Setup.Telescopes[i].Camera.Driver;
                    var total = TimeSpan.FromSeconds(currentSubExposuresSec[i]);
                    var remaining = total - (_timeProvider.GetUtcNow() - expStartTimes[i]);
                    // A frame whose shutter has closed and that no tick has fetched yet is saved like one about to close (#2706).
                    var closedUnfetched = framePending[i] && remaining <= TimeSpan.Zero;
                    // A camera that does not say what it does is taken to be at the exposure it was given.
                    var stateIfSilent = framePending[i] ? CameraState.Exposing : CameraState.Idle;
                    framePending[i] = false;
                    failedFetches[i] = 0;
                    if (closedUnfetched || (await PollSignOfLifeAsync(camDriver, camDriver.GetCameraStateAsync, cancellationToken) ?? stateIfSilent) is CameraState.Exposing)
                    {
                        if (remaining > longestWait)
                        {
                            // >30s remaining, abort to flip promptly; ≤30s, wait and save the frame to avoid wasting integration time
                            _logger.LogInformation("Aborting exposure on camera #{CameraNumber} ({Remaining:F0}s remaining of {Total}s).",
                                i + 1, remaining.TotalSeconds, total.TotalSeconds);
                            // One that is not ended ends by itself, after the flip.
                            if (camDriver.CanAbortExposure)
                            {
                                await CatchAsync(camDriver.AbortExposureAsync, cancellationToken);
                            }
                            else if (camDriver.CanStopExposure)
                            {
                                await CatchAsync(camDriver.StopExposureAsync, cancellationToken);
                            }
                        }
                        else
                        {
                            // Nearly done: wait for it to finish and save the frame
                            _logger.LogInformation("Waiting for exposure on camera #{CameraNumber} to finish ({Remaining:F0}s remaining).", i + 1, remaining.TotalSeconds);
                            await _timeProvider.SleepAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, cancellationToken);
                            if (await FetchFrameAsync(camDriver, i, tickDuration / 5, longestWait, isLight: true, cancellationToken) is { } image)
                            {
                                var lastWrite = new QueuedImageWrite(image, observation, expStartTimes[i], frameNumbers[i], total, i);
                                imageWriteQueue.Enqueue(lastWrite);
                                // Judged like every other light (#1977): saved MAYBE_CLOUD_ when cloud, and the newest light the
                                // flip below asks about before it plate-solves.
                                if (Configuration.DetectCloudWhileImaging)
                                {
                                    var lastStars = await image.FindStarsAsync(image.ReferenceStarChannel, snrMin: 10, maxStars: 1000, cancellationToken: cancellationToken);
                                    JudgeCloud(i, frameNumbers[i], image, lastStars, lastWrite);
                                }
                            }
                            else
                            {
                                _logger.LogError("Camera #{CameraNumber} gave no picture for frame #{FrameNo} before the flip, camera state: {CameraState}.{Usb}",
                                    i + 1, frameNumbers[i], await PollSignOfLifeAsync(camDriver, camDriver.GetCameraStateAsync, cancellationToken),
                                    UsbTroubleBeside(camDriver, expStartTimes[i]));
                            }
                            await WriteQueuedImagesToFitsFilesAsync();
                        }
                    }
                }

                if (observation.AcrossMeridian)
                {
                    var flipResult = await PerformMeridianFlipAsync(
                        observation,
                        alreadyFlipped: flipAction is FlipAction.AlreadyFlipped,
                        cancellationToken);
                    if (flipResult.Success)
                    {
                        hourAngleAtSlewTime = flipResult.HourAngle;
                        // A flip happened (commanded or detected), never flip again for this target.
                        hasFlipped = true;
                        MeridianFlipCount++;
                        // Update the pier-side baseline so the next out-of-band-flip detection
                        // compares against where we are now, not where we were three flips ago.
                        if (flipResult.PierSide != PointingState.Unknown)
                        {
                            pierSideAtSlewTime = flipResult.PierSide;
                        }

                        // Reverse the altitude ladder: target is now descending
                        filterAscending = false;
                        _logger.LogInformation(
                            "Meridian flip complete: reversing filter ladder direction to descending for {Target}.",
                            observation.Target);

                        continue; // resume imaging loop on the new pier side
                    }

                    // A slew-less flip that did not finish leaves RA turned a half turn: repeating the target would
                    // turn it back, toward the tripod legs, so move on instead.
                    next = MountPointsWithoutGoto
                        ? ImageLoopNextAction.AdvanceToNextObservation
                        : ImageLoopNextAction.RepeatCurrentObservation;
                    break;
                }
                else
                {
                    // finished this target
                    break;
                }
            }
            else
            {
                // Each OTA's newest light is looked at once it has landed, whatever the others are doing. Looked at only on a tick on which every
                // OTA landed one, two cameras that fell out of step (a slower readout, another sub length) got no pause for cloud, no refocus
                // and no dither any more for as long as they stayed on the target. All three stop the guiding, though, so they wait for the
                // frames still under way (WaitsForFramesUnderWay), and the look is taken again once those are in.
                holdExposures = false;
                var paused = false;
                // Check for focus drift using pre-computed frame results (no duplicate star detection)
                {
                    for (var i = 0; i < scopes && i < _lastFrameMetrics.Length; i++)
                    {
                        if (!toLookAt[i])
                        {
                            continue;
                        }
                        toLookAt[i] = false;
                        var currentMetrics = _lastFrameMetrics[i];

                        // A cloud light says nothing about focus: no drift check, no baseline sample, no star-count test of
                        // its own. Cloud that lasts past CloudWaitTimeout is a condition deterioration all the same, so it
                        // takes the existing pause, wait and advance path; parking stays with the safety and weather paths (#1977).
                        if (_cloudySince[i] is { } cloudySince)
                        {
                            var cloudWait = Configuration.CloudWaitTimeout ?? SessionConfiguration.DefaultCloudWaitTimeout;
                            if (_timeProvider.GetUtcNow() - cloudySince < cloudWait || WaitsForFramesUnderWay(i))
                            {
                                continue;
                            }

                            _logger.LogWarning("Cloud on telescope #{TelescopeNumber} has lasted {Duration}, past {Timeout}: treating it as a condition deterioration.",
                                i + 1, _timeProvider.GetUtcNow() - cloudySince, cloudWait);
                            if (!await PauseForConditionRecoveryAsync(i))
                            {
                                return ImageLoopNextAction.AdvanceToNextObservation;
                            }
                            paused = true;
                            break; // what the other OTAs' lights show is from before the pause too
                        }

                        // A frame is compared with the baseline of ITS OWN acquisition setting (filter slot,
                        // exposure, gain); a setting with none yet collects one from its first frames without
                        // disturbing the others. AutoFocus files its 2 s verification frame, which a long
                        // science sub is never comparable to, so one baseline per telescope switched drift
                        // detection off after every AutoFocus, and a ladder changing slot every frame never
                        // finished collecting one (#820).
                        // A light with next to no stars makes no baseline and says nothing about focus. Against the baseline of its
                        // setting it says that the sky has gone, so it skips the drift check and meets the star count below.
                        var readsFocus = currentMetrics.StarCount > 3;
                        if (!TryGetDriftBaseline(i, currentMetrics, out var baseline))
                        {
                            if (readsFocus)
                            {
                                AccumulateBaselineSample(i, currentMetrics);
                                RecordClearLight(i, currentMetrics);
                            }
                            continue;
                        }

                        // Trend-based drift detection: least-squares fit over the recent comparable
                        // frames (FocusDriftDetector) instead of a single-frame comparison, so one
                        // bloated frame (wind, passing haze) does not trigger a spurious refocus.
                        var trendHfd = readsFocus
                            ? FocusDriftDetector.EstimateTrendHfd(
                                _frameMetricsHistory[i].Snapshot.AsSpan(), baseline,
                                fallbackHfd: currentMetrics.MedianHfd, Configuration.FocusDriftMinSamples)
                            : float.NaN;

                        var ratio = trendHfd / baseline.MedianHfd;

                        if (ratio > Configuration.FocusDriftThreshold)
                        {
                            if (WaitsForFramesUnderWay(i))
                            {
                                continue;
                            }

                            _logger.LogWarning("Focus drift detected on telescope #{TelescopeNumber}: trend HFD={TrendHFD:F2} (current={CurrentHFD:F2}) vs baseline={BaselineHFD:F2} (ratio={Ratio:F2}), triggering auto-refocus.",
                                i + 1, trendHfd, currentMetrics.MedianHfd, baseline.MedianHfd, ratio);
                            DriftRefocusCount++;

                            // The focuser is about to move: pre-refocus samples no longer describe
                            // the new focus position, and a stale high-HFD window fitted against the
                            // fresh baseline would re-trigger immediately (refocus oscillation). The
                            // same goes for every setting's baseline, and any collection in progress.
                            _frameMetricsHistory[i].Clear();
                            ForgetDriftBaselines(i);

                            // Write pending images before refocusing
                            await WriteQueuedImagesToFitsFilesAsync();

                            // Stop guiding, refocus, restart guiding
                            await StopGuidingAsync(cancellationToken).ConfigureAwait(false);

                            var (converged, newBaseline) = await AutoFocusAsync(i, cancellationToken);
                            if (converged && newBaseline.IsValid)
                            {
                                StoreBaseline(i, newBaseline);
                            }

                            await StartGuidingAsync(cancellationToken).ConfigureAwait(false);
                            continue; // this OTA's next light is looked at with the new focus
                        }

                        // Check for condition deterioration (clouds, fog, dew):
                        // star count drop relative to baseline indicates sky transparency loss
                        var starCountRatio = (float)currentMetrics.StarCount / baseline.StarCount;
                        if (starCountRatio >= Configuration.ConditionDeteriorationThreshold)
                        {
                            RecordClearLight(i, currentMetrics);
                            continue;
                        }

                        // The number of stars falls under a bright Moon or towards dawn as well, with every star as bright as before. That is no loss
                        // of transparency: the check that ends a pause would find the sky clear, and each light after it would pause again.
                        var starlight = newestLight[i] is { } light ? clearSky[i].ShareOf(currentMetrics, light) : null;
                        if (starlight >= Configuration.ConditionDeteriorationThreshold)
                        {
                            _logger.LogInformation(
                                "Telescope #{TelescopeNumber}: {CurrentStars} stars vs baseline {BaselineStars} (ratio={Ratio:F2}), but {Starlight:P0} of their light: a brighter sky, not a less transparent one. Imaging goes on.",
                                i + 1, currentMetrics.StarCount, baseline.StarCount, starCountRatio, starlight);
                            continue;
                        }

                        if (WaitsForFramesUnderWay(i))
                        {
                            continue;
                        }

                        _logger.LogWarning(
                            "Condition deterioration detected on telescope #{TelescopeNumber}: {CurrentStars} stars vs baseline {BaselineStars} (ratio={Ratio:F2}), pausing guiding.",
                            i + 1, currentMetrics.StarCount, baseline.StarCount, starCountRatio);
                        if (!await PauseForConditionRecoveryAsync(i))
                        {
                            return ImageLoopNextAction.AdvanceToNextObservation;
                        }
                        paused = true;
                        break; // what the other OTAs' lights show is from before the pause too
                    }
                }

                if (paused)
                {
                    continue;
                }

                // Counted in FRAMES, which is what the setting is named for. It used to be
                // `tickCount % ditherEveryNTicks == 0` against a frames-to-ticks conversion, and that
                // only ever fired because the gate above was a constant true: this block runs on the
                // ticks where a frame completed, and those land on one phase mod (subExposure/tick)
                // -- 1, 7, 13, ... for a 30 s sub on a 5 s tick -- so a modulus keyed to multiples of
                // 6 coincides with them only when the phase happens to be 0, and otherwise never
                // dithers at all. Counting the frames this block actually sees needs no phase to line
                // up and no conversion to be right.
                // Per OTA, since each lands its own: DitherIsDue says when their counts together ask for one.
                if (Configuration.DitherEveryNthFrame > 0)
                {
                    var shouldDither = DitherIsDue();
                    if (shouldDither && AnyFrameUnderWay())
                    {
                        holdExposures = true;
                    }
                    else if (shouldDither)
                    {
                        Array.Clear(framesSinceDither);
                        _ditherPending = true;
                        // A guider that refuses, or is gone, throws: a dither the less, and the next pass sees whether it still guides.
                        var settled = false;
                        if (!await TryGuiderAsync(
                                "dither",
                                async token => settled = await ResilientInvokeAsync(
                                    guider.Driver,
                                    ct => guider.Driver.DitherWaitAsync(Configuration.DitherPixel, Configuration.SettlePixel, Configuration.SettleTime, WriteQueuedImagesToFitsFilesAsync, ct),
                                    ResilientCallOptions.NonIdempotentAction, token),
                                cancellationToken).ConfigureAwait(false))
                        {
                            _ditherPending = false; // or the graph marks a dither at the next guide sample
                        }

                        if (settled)
                        {
                            _logger.LogInformation("Dithering using \"{GuiderName}\" succeeded.", guider.Driver);
                        }
                        else
                        {
                            _logger.LogWarning("Dithering using \"{GuiderName}\" failed.", guider.Driver);
                        }
                    }
                    else if (anyLanded)
                    {
                        _logger.LogInformation("Skipping dithering ({DitheringRound}/{DitherEveryNthFrame} frames)",
                            framesSinceDither.Max(), Configuration.DitherEveryNthFrame);
                    }
                }
            }
        } // end imaging loop

        // The while condition above leaves on the FIRST "not tracking" read -- before the poll's
        // driver-stop detector has had its second look (DetectDriverEnforcedStop debounces over two
        // polls, and the condition's read is not a poll at all). Left like that, a mount that stopped
        // itself is answered with AdvanceToNextObservation and the next observation's
        // EnsureTrackingAsync switches tracking straight back on against the driver's own limit -- the
        // fight P5 exists to prevent. So an undecided exit asks the detector again, at the tick cadence,
        // until it has had its full look; a stop that turns out to be ours, or a goto-completion race,
        // still leaves the way it always did.
        //
        // One that is back from a lost connection and does not track (LookWhereTheMountPointsAsync) can be found by that condition as well: it is pointed at the
        // target again.
        if (next is null && Interlocked.Exchange(ref _repointAfterPositionRestore, 0) == 1)
        {
            next = ImageLoopNextAction.RepeatCurrentObservation;
        }

        if (next is null && !cancellationToken.IsCancellationRequested && mount.Driver.Connected)
        {
            for (var look = 0; look < DriverStopDebouncePolls && !Volatile.Read(ref _limitReached); look++)
            {
                if (look > 0)
                {
                    await _timeProvider.SleepAsync(tickDuration, cancellationToken);
                }
                await PollDeviceStatesAsync(cancellationToken);
            }
            if (Volatile.Read(ref _limitReached))
            {
                _logger.LogError("Mount safety limit reached as the imaging loop ended ({Verdict}); ending the observation.", _limitVerdict.Describe());
                next = ImageLoopNextAction.LimitReached;
            }
        }

        if (imageWriteQueue.TryPeek(out _))
        {
            // write all images as the loop is ending here
            await WriteQueuedImagesToFitsFilesAsync();
        }

        _logger.LogInformation("ImagingLoop ended. Frames written: {Total}, total exposure: {Exposure}",
            TotalFramesWritten, TotalExposureTime);
        return next ?? ImageLoopNextAction.AdvanceToNextObservation;

        // Whether an OTA's frame is still to come. One that is more than SlowReadoutPatience late is waited for no longer: a camera that
        // hangs must not stop the others.
        bool IsUnderWay(int telescopeIndex)
            => framePending[telescopeIndex]
                && _timeProvider.GetUtcNow() < expStartTimes[telescopeIndex] + TimeSpan.FromSeconds(currentSubExposuresSec[telescopeIndex]) + SlowReadoutPatience;

        bool AnyFrameUnderWay()
        {
            for (var i = 0; i < scopes; i++)
            {
                if (IsUnderWay(i))
                {
                    return true;
                }
            }
            return false;
        }

        // Has the wheel or the camera of an OTA do its part for the next light. False where it does not answer: the OTA takes no light then and is tried again at
        // every tick, and the others go on. One that drops out for a minute ended the night here.
        async ValueTask<bool> StartsAsync(int telescopeIndex, IDeviceDriver device, Func<CancellationToken, ValueTask> start)
        {
            var known = startFailsOn[telescopeIndex] is { } failure && ReferenceEquals(failure.Device, device) ? failure : (StartFailure?)null;
            var failsAlready = known is not null;
            try
            {
                await start(cancellationToken);
                if (failsAlready)
                {
                    startFailsOn[telescopeIndex] = null;
                }
                return true;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && (device.ConnectionLost || ResilientCall.IsTransient(ex)))
            {
                var now = _timeProvider.GetTimestamp();
                startFailsOn[telescopeIndex] = known is { } before
                    ? before.Again(now, _timeProvider.GetElapsedTime(before.LastFailed, now))
                    : new StartFailure(device, now, TimeSpan.Zero);
                _logger.Log(failsAlready ? LogLevel.Debug : LogLevel.Error, ex,
                    "Telescope #{TelescopeNumber} starts no light, since {Device} does not answer: {Message}. It is tried again for {Patience}.",
                    telescopeIndex + 1, device.Name, ex.Message, MaxDeviceSilence);
                ShowIdle(telescopeIndex);
                return false;
            }
        }

        // The device on which an OTA's lights have failed to start for as long as a silent one is waited for.
        IDeviceDriver? TryFindWhatStartsNoLight()
        {
            foreach (var failing in startFailsOn)
            {
                if (failing is { } failure && failure.TriedFor >= MaxDeviceSilence)
                {
                    return failure.Device;
                }
            }
            return null;
        }

        // What an OTA's newest light asks for stops the guiding, which would spoil a frame another OTA is exposing. So while one is under way
        // no exposure starts, and the look at this light is taken again.
        bool WaitsForFramesUnderWay(int telescopeIndex)
        {
            if (!AnyFrameUnderWay())
            {
                return false;
            }
            toLookAt[telescopeIndex] = true;
            holdExposures = true;
            return true;
        }

        void ForgetLooks()
        {
            holdExposures = false;
            Array.Clear(toLookAt);
        }

        // A landed frame leaves its camera shown as downloading until the next exposure starts, which is at once unless something holds it back.
        void ShowIdle(int telescopeIndex)
        {
            if (_cameraStates[telescopeIndex] is { State: not CameraState.Idle } shown)
            {
                _cameraStates[telescopeIndex] = shown with { State = CameraState.Idle };
            }
        }

        // Whether a dither is due, by what each OTA has landed and has under way (DitherDecision).
        bool DitherIsDue()
        {
            var telescopes = new DitherDecision.Telescope[scopes];
            for (var i = 0; i < scopes; i++)
            {
                telescopes[i] = new(framesSinceDither[i],
                    IsUnderWay(i) ? expStartTimes[i] + TimeSpan.FromSeconds(currentSubExposuresSec[i]) - _timeProvider.GetUtcNow() : null as TimeSpan?,
                    NextSubExposure(i));
            }
            return DitherDecision.IsDue(telescopes, Configuration.DitherEveryNthFrame);
        }

        // The sub of the light an OTA would start next: the next filter's where the batch of this one is complete.
        TimeSpan NextSubExposure(int telescopeIndex)
        {
            var plan = filterPlans[telescopeIndex];
            var cursor = filterCursors[telescopeIndex];
            return filterFrameCounters[telescopeIndex] >= plan[cursor].Count && plan.Length > 1
                ? plan[AdvanceFilterCursor(ref cursor, plan.Length, filterAscending)].SubExposure
                : plan[cursor].SubExposure;
        }

        // A light that was not judged cloud and shows the stars it should is one a pause may wait to see again.
        void RecordClearLight(int telescopeIndex, in FrameMetrics metrics)
        {
            if (newestLight[telescopeIndex] is { } light)
            {
                clearSky[telescopeIndex].Add(metrics, light);
            }
        }

        // The one condition-deterioration path (star-count loss and, past CloudWaitTimeout, cloud): pause guiding, wait for the
        // sky to recover, resume or give the observation up. True when imaging may resume.
        async ValueTask<bool> PauseForConditionRecoveryAsync(int telescopeIndex)
        {
            ConditionDeteriorationCount++;
            // All OTAs look through the one sky: a pause ends the run of cloud of each, and what the others' newest lights show is from before it.
            Array.Clear(_cloudySince);
            ForgetLooks();

            // The newest lights are still in memory alone.
            await WriteQueuedImagesToFitsFilesAsync();

            var camera = Setup.Telescopes[telescopeIndex].Camera.Driver;
            var gain = await GainOfFramesAsync(telescopeIndex, cancellationToken);
            var filterPosition = await GetCurrentFilterPositionAsync(telescopeIndex, cancellationToken);
            if (!clearSky[telescopeIndex].TryGetForTest(filterPosition, gain, out var testThrough, out var clear))
            {
                _logger.LogWarning("Telescope #{TelescopeNumber} has taken no clear light of {Target} to compare the sky with, advancing to next observation.",
                    telescopeIndex + 1, observation.Target);
                return false;
            }

            for (var i = 0; i < scopes; i++)
            {
                ShowIdle(i);
            }
            _currentActivity = WaitingForSky;
            await TryGuiderAsync("pause", guider.Driver.PauseAsync, cancellationToken).ConfigureAwait(false);
            try
            {
                if (testThrough != filterPosition && Setup.Telescopes[telescopeIndex].FilterWheel?.Driver is { Connected: true } filterWheelDriver)
                {
                    // The ladder stands on a filter that no clear light was taken through. The next exposure turns the wheel back.
                    await SwitchFilterIfNeededAsync(telescopeIndex, filterWheelDriver, testThrough, cancellationToken);
                }

                var recoveryTimeout = Configuration.ConditionRecoveryTimeout ?? SessionConfiguration.DefaultConditionRecoveryTimeout;
                switch (await WaitForConditionRecoveryAsync(telescopeIndex, clear, recoveryTimeout, cancellationToken))
                {
                    case ConditionWaitOutcome.Recovered:
                        _logger.LogInformation("Conditions recovered on telescope #{TelescopeNumber}, resuming imaging.", telescopeIndex + 1);
                        ConditionRecoveryCount++;
                        return true;

                    case ConditionWaitOutcome.RunNeedsAttention:
                        _logger.LogWarning("The wait for telescope #{TelescopeNumber}'s sky to clear ended early: the rig needs the run's attention.", telescopeIndex + 1);
                        return true; // the loop's next pass ends or repeats the observation, and says why

                    default:
                        _logger.LogWarning("Conditions did not recover within {Timeout} on telescope #{TelescopeNumber}, advancing to next observation.",
                            recoveryTimeout, telescopeIndex + 1);
                        return false;
                }
            }
            finally
            {
                _currentActivity = null;
                // One that did not say it goes on may stand paused for good. The loop's next pass finds it not guiding, and it is stopped before it starts.
                if (!await CatchAsync(guider.Driver.UnpauseAsync, cancellationToken).ConfigureAwait(false))
                {
                    _guiderOwesAStop = true;
                }
            }
        }

        // The live cloud judgement of one light (#1977), on the stars already found on it, by the viewer's own measures: a cloud
        // light is written MAYBE_CLOUD_ and starts (or continues) the OTA's run of cloud, a clear one ends it. A light that cannot
        // be judged leaves the state as it was.
        void JudgeCloud(int telescopeIndex, int frameNo, Image image, StarList stars, QueuedImageWrite write)
        {
            // Named by when it began: a loop that starts again for the same target counts its frames from one again.
            if (!Configuration.DetectCloudWhileImaging
                || cloudJudges[telescopeIndex].Add($"ota{telescopeIndex + 1}_{write.ExpStartTime:O}", image, stars) is not { } verdict)
            {
                return;
            }
            var cloud = LiveCloudJudge.IsCloud(verdict);
            if (cloud)
            {
                write.SuspectedCloud = true;
                Interlocked.Increment(ref _cloudFrameCount);
                _logger.LogWarning("Frame #{FrameNo} on camera #{CameraNum} is suspected cloud, saved as MAYBE_CLOUD_: {Cause}",
                    frameNo, telescopeIndex + 1, LightGrading.CloudInWords(verdict));
            }
            else if (IsCloudy(telescopeIndex))
            {
                _logger.LogInformation("Camera #{CameraNum}: the sky is clear again at frame #{FrameNo}, resuming focus tracking and plate solves.",
                    telescopeIndex + 1, frameNo);
            }
            RecordLatestLightCloud(telescopeIndex, cloud);
        }

        async ValueTask WriteQueuedImagesToFitsFilesAsync()
        {
            while (imageWriteQueue.TryDequeue(out var imageWrite))
            {
                try
                {
                    await WriteImageToFitsFileAsync(imageWrite);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Exception while saving frame #{FrameNumber} taken at {ExposureStartTime:o} by {Instrument}",
                        imageWrite.FrameNumber, imageWrite.ExpStartTime, imageWrite.Image.ImageMeta.Instrument);
                }
                finally
                {
                    // Release consumer's ref on the channel buffer.
                    // Camera's ref was already dropped by ReleaseImageData() after enqueue.
                    // When both refs are gone, onRelease fires → camera gets float[,] back.
                    imageWrite.Image.Release();
                    // No forced collection here any more. A blocking gen2 (plus WaitForPendingFinalizers)
                    // ran after every write to keep the working set bounded, because each sub left about
                    // 210 MB of frame-sized garbage (the DAL short[] read copy, the FITS quantise plane,
                    // a colour frame's mono debayer) that piled up to 2-3 GB between natural collections.
                    // All three are gone (read in place, rented, rented), and it suspended every thread,
                    // the GUI's render thread included, once per sub. Measured 2026-09-24 over 20
                    // simulated 26 MP colour subs: 302 -> 335 MB and ONE natural gen2 without it, flat at
                    // ~308 MB with 21 forced ones. The line below keeps a night's memory visible.
                    var gcInfo = GC.GetGCMemoryInfo();
                    _logger.LogInformation(
                        "Memory after FITS write: working={WorkingMB:F0}MB, managed={ManagedMB:F0}MB, " +
                        "gen0={Gen0}KB, gen1={Gen1}KB, gen2={Gen2}KB, LOH={LOH}KB, POH={POH}KB, " +
                        "committed={CommittedMB:F0}MB, promoted={PromotedMB:F0}MB",
                        Environment.WorkingSet / (1024.0 * 1024),
                        GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024),
                        gcInfo.GenerationInfo[0].SizeAfterBytes / 1024,
                        gcInfo.GenerationInfo[1].SizeAfterBytes / 1024,
                        gcInfo.GenerationInfo[2].SizeAfterBytes / 1024,
                        gcInfo.GenerationInfo[3].SizeAfterBytes / 1024, // LOH
                        gcInfo.GenerationInfo[4].SizeAfterBytes / 1024, // POH
                        gcInfo.TotalCommittedBytes / (1024.0 * 1024),
                        gcInfo.PromotedBytes / (1024.0 * 1024));
                }
            }
        }
    }

    /// <summary>
    /// Advances the filter cursor forward (ascending) or backward (descending) through
    /// the altitude ladder. Clamps at the ends, once the ladder is fully traversed,
    /// stays on the last filter (narrowband at low alt, or luminance at peak).
    /// </summary>
    private static int AdvanceFilterCursor(ref int cursor, int planLength, bool ascending)
    {
        if (ascending)
        {
            if (cursor < planLength - 1)
            {
                cursor++;
            }
        }
        else
        {
            if (cursor > 0)
            {
                cursor--;
            }
        }

        return cursor;
    }

    /// <summary>
    /// The wheel slot the OTA's light path goes through right now, recorded on its <see cref="FrameMetrics"/>
    /// so focus drift only compares frames taken through the same filter (chromatic focus shift).
    /// -1 when the OTA has no connected wheel or the wheel cannot say (moving, or the read failed);
    /// an unknown slot only ever matches another unknown one, so it can never fake a comparison.
    /// </summary>
    private ValueTask<int> GetCurrentFilterPositionAsync(int telescopeIndex, CancellationToken cancellationToken)
        => Setup.Telescopes[telescopeIndex].FilterWheel?.Driver is { Connected: true } filterWheelDriver
            ? CatchAsync(
                ct => ResilientInvokeAsync(filterWheelDriver, filterWheelDriver.GetPositionAsync, ResilientCallOptions.IdempotentRead, ct),
                cancellationToken, -1)
            : ValueTask.FromResult(-1);

    /// <summary>
    /// Turns the OTA's wheel to <paramref name="targetFilterPosition"/> through the one filter change
    /// (<see cref="FilterChange.ChangeAsync"/>: the wheel's arrival awaited, the focuser moved by the offset of the filter
    /// arrived at less the one left), with the session's resilient calls and its backlash estimate.
    /// </summary>
    private async ValueTask SwitchFilterIfNeededAsync(
        int telescopeIndex,
        IFilterWheelDriver filterWheelDriver,
        int targetFilterPosition,
        CancellationToken cancellationToken)
    {
        var telescope = Setup.Telescopes[telescopeIndex];
        FilterFocuser? focuser = null;
        // The wheel does without a focuser that is gone: a light a few steps out of focus is worth more than none.
        if (telescope.Focuser?.Driver is { Connected: true } focuserDriver && await IsThereAsync(focuserDriver, cancellationToken))
        {
            ReckonFromWhereItSaysItStands(focuserDriver);
            var (backlashIn, backlashOut) = GetEffectiveBacklash(focuserDriver);
            focuser = new FilterFocuser(
                focuserDriver,
                ct => ResilientInvokeAsync(focuserDriver, focuserDriver.GetPositionAsync, ResilientCallOptions.IdempotentRead, ct),
                ResilientMotion(focuserDriver), backlashIn, backlashOut, telescope.FocusDirection);
        }

        var wheelMotion = new FilterWheelMotion(
            ct => ResilientInvokeAsync(filterWheelDriver, filterWheelDriver.GetPositionAsync, ResilientCallOptions.IdempotentRead, ct),
            (position, ct) => ResilientInvokeAsync(filterWheelDriver, c => filterWheelDriver.BeginMoveAsync(position, c), ResilientCallOptions.AbsoluteMove, ct));

        await FilterChange.ChangeAsync(filterWheelDriver, wheelMotion, targetFilterPosition, focuser, _timeProvider, _logger,
            $"Telescope #{telescopeIndex + 1}", cancellationToken);
    }

    /// <summary>
    /// Performs a meridian flip: stops guiding, re-slews to the target with a small westward
    /// RA offset to ensure the mount lands on the west side of the meridian, verifies the HA
    /// has flipped (retries if needed), then restarts guiding.
    /// After a GEM flip the DEC guide axis is reversed; the guider is responsible for detecting
    /// the flip and adjusting its calibration accordingly (e.g., PHD2's "reverse Dec after flip").
    /// When <paramref name="alreadyFlipped"/> is <c>true</c> the re-slew is skipped; the mount
    /// has already physically flipped (firmware auto-flip past limit, handbox press, or a prior
    /// <c>:MNe</c>/<c>:MNw</c>) and we just need to plate-solve recenter and restart the guider.
    /// </summary>
    /// <returns>A <see cref="MeridianFlipResult"/> indicating success, the post-flip hour angle, and observed pier side.</returns>
    internal async ValueTask<MeridianFlipResult> PerformMeridianFlipAsync(
        ScheduledObservation observation,
        bool alreadyFlipped,
        CancellationToken cancellationToken)
    {
        const int maxFlipAttempts = 3;
        const double raOffsetHours = 0.05; // ~3 min westward to ensure mount lands past meridian

        var mount = Setup.Mount;
        var guider = Setup.Guider;

        // The field as it lies BEFORE the flip: the last solve this OTA produced, which is the
        // centering that put us on this target (every observation is centred on arrival, and nothing
        // between then and now can roll the field -- an equatorial mount's field rotation is a
        // function of the pier side alone, not of where it points). Taken before anything moves,
        // because the recenter inside CompleteMeridianFlipAsync will append the solve it is compared
        // against.
        var preFlipSolution = LastFieldOrientationSolve(Setup.Telescopes[0].Name);

        // Whose word is final on whether the flip happened. A mount that MEASURES its pointing state
        // knows something the image cannot improve on, so there the frame is only a cross-check. A
        // mount that COMPUTES it from the hour angle is, at the meridian, asserting exactly the thing
        // under test -- it reports the flipped state whether or not the tube moved -- so there the
        // image wins. Never let this become an hour-angle test again: that IS the bug.
        var imageHasTheLastWord = mount.Driver.PointingStateSource is PointingStateSource.Computed;

        _logger.LogInformation("Meridian flip: stopping guider for {Target} (alreadyFlipped={AlreadyFlipped}).", observation.Target, alreadyFlipped);
        // The mount has to go over whether the guider answers or not.
        await StopGuidingAsync(cancellationToken).ConfigureAwait(false);

        if (alreadyFlipped)
        {
            // Mount already on the new pier side: skip the re-slew; just centre + restart guider.
            var detected = await CompleteMeridianFlipAsync(observation, preFlipSolution, cancellationToken);
            if (!detected.Success || !imageHasTheLastWord || detected.Verdict.Evidence is not FlipEvidence.NotFlipped)
            {
                return detected;
            }

            // The pier side changed and the field did not: on a computed-state mount that is not an
            // auto-flip at all, it is the reported state turning over as the POINTING crossed the
            // meridian. Command the flip after all rather than image on from the side we are still on.
            _logger.LogWarning(
                "Meridian flip: {Target} reported an auto-flip but the field did not rotate ({Delta:F1} deg); "
                + "the mount computes its pointing state, so commanding the flip instead.",
                observation.Target, detected.Verdict.RotationDeltaDeg);
            await StopGuidingAsync(cancellationToken).ConfigureAwait(false);
        }

        // A mount that cannot goto flips with its RA motor and the operator's Dec over the pole (Session.SlewLess.cs).
        if (MountPointsWithoutGoto)
        {
            return await FlipWithoutGotoAsync(observation, preFlipSolution, cancellationToken);
        }

        for (var attempt = 1; attempt <= maxFlipAttempts; attempt++)
        {
            // Offset RA slightly westward (lower RA = more positive HA) to ensure
            // the mount doesn't land right on the meridian and flip back
            var offsetRA = observation.Target.RA - raOffsetHours * attempt;
            if (offsetRA < 0) offsetRA += 24;
            var slewTarget = observation.Target with { RA = offsetRA };

            _logger.LogInformation("Meridian flip: slewing to {Target} (attempt {Attempt}/{MaxAttempts}, RA offset {Offset:F3}h).",
                observation.Target, attempt, maxFlipAttempts, raOffsetHours * attempt);

            try
            {
                // Ensure no slew is in progress before starting the flip slew. A mount that does not say is waited for like one that says so.
                if (await CatchAsync(mount.Driver.IsSlewingAsync, cancellationToken, true))
                {
                    await WaitForSlewAsync(cancellationToken).ConfigureAwait(false);
                }

                var outcome = await GotoTargetAsync(slewTarget, cancellationToken).ConfigureAwait(false);
                if (outcome is GotoOutcome.MountEndsTheRun)
                {
                    _logger.LogError("Meridian flip: given up for {Target}: {Reason}", observation.Target, MountEndsTheRun);
                    return MeridianFlipResult.Failed;
                }
                if (outcome is not GotoOutcome.Arrived)
                {
                    _logger.LogError("Meridian flip: slew failed with {Outcome} on attempt {Attempt}.", outcome, attempt);
                    continue;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // A mount that went silent on the way ended the night here. The target is repeated instead, which waits for the mount as before any target
                // (EnsureMountTracksAsync) and slews to it: past the meridian, so on the new side.
                _logger.LogError(ex, "Meridian flip: the mount failed on attempt {Attempt}: {Message}", attempt, ex.Message);
                return MeridianFlipResult.Failed;
            }

            var newHourAngle = await ReadHourAngleOrNaNAsync(cancellationToken);
            _logger.LogInformation("Meridian flip: slew complete, HA={NewHA:F4}h (attempt {Attempt}).", newHourAngle, attempt);

            // HA positive means the POINTING is west of the meridian. On a mount that measures its
            // pointing state that is the end of it; on one that computes it, it is true the moment
            // the target crosses and says nothing about the tube, so the recentre's own plate solve
            // is asked whether the field turned over.
            if (newHourAngle > 0)
            {
                var flipped = await CompleteMeridianFlipAsync(observation, preFlipSolution, cancellationToken);
                if (!flipped.Success || !imageHasTheLastWord || flipped.Verdict.Evidence is not FlipEvidence.NotFlipped)
                {
                    return flipped;
                }

                _logger.LogWarning(
                    "Meridian flip: HA={NewHA:F4}h says the flip took on attempt {Attempt}, but the field did not "
                    + "rotate ({Delta:F1} deg) -- the mount did not move the tube. Retrying with a larger offset.",
                    newHourAngle, attempt, flipped.Verdict.RotationDeltaDeg);
                await StopGuidingAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            _logger.LogWarning("Meridian flip: HA={NewHA:F4}h still east of meridian after attempt {Attempt}, retrying with larger offset.",
                newHourAngle, attempt);
        }

        _logger.LogError("Meridian flip: failed after {MaxAttempts} attempts for {Target}.", maxFlipAttempts, observation.Target);
        return MeridianFlipResult.Failed;
    }

    /// <summary>
    /// Post-flip work shared between the commanded-flip and already-flipped paths:
    /// observe HA + pier side, plate-solve recenter, restart guiding.
    /// </summary>
    private async ValueTask<MeridianFlipResult> CompleteMeridianFlipAsync(
        ScheduledObservation observation,
        WCS? preFlipSolution,
        CancellationToken cancellationToken)
    {
        var mount = Setup.Mount;
        var guider = Setup.Guider;

        var newHourAngle = await ReadHourAngleOrNaNAsync(cancellationToken);
        var newPierSide = await GetSideOfPierAsync(cancellationToken);

        // Iterative plate-solve centering after flip
        // A plate solve through cloud finds no field, or a wrong one: while the OTA's latest light is cloud the recentre and the
        // image-based flip check are skipped, and the flip is read off the mount's own report (#1977).
        // OTA 0's judge alone is asked, as everything else here is OTA 0's (its solve, its recentre). A flip that
        // recentres on every OTA has to ask each one's own (#1989).
        var cloudy = IsCloudy(0);
        if (cloudy)
        {
            _logger.LogWarning("Meridian flip: the latest light is cloud, skipping the recentre and the field-rotation check; going on the mount's own report.");
        }
        else
        {
            _currentActivity = $"Centering on {observation.Target.Name} after flip\u2026";
            if (!await CenterOnTargetAsync(observation.Target, 0, thresholdArcmin: 1.0, maxAttempts: 5, cancellationToken))
            {
                _logger.LogWarning("Meridian flip: centering did not converge, proceeding with current pointing.");
            }
        }

        // The recentre has just solved this OTA's field; comparing its orientation against the
        // pre-flip one is the only check here that does not go through the mount.
        var verdict = cloudy
            ? FlipVerdict.Inconclusive
            : MeridianFlipVerification.FromSolves(
                preFlipSolution, LastFieldOrientationSolve(Setup.Telescopes[0].Name));
        switch (verdict.Evidence)
        {
            case FlipEvidence.Flipped:
                _logger.LogInformation("Meridian flip: the field rotated {Delta:F1} deg, so the tube went over.",
                    verdict.RotationDeltaDeg);
                break;
            case FlipEvidence.NotFlipped:
                _logger.LogWarning(
                    "Meridian flip: the field did NOT rotate ({Delta:F1} deg) -- whatever the mount reports, "
                    + "the tube is still on the side it started on.", verdict.RotationDeltaDeg);
                break;
            default:
                _logger.LogDebug(
                    "Meridian flip: no usable pair of solves to read the field rotation from (delta={Delta}); "
                    + "going on the mount's own report.", verdict.RotationDeltaDeg);
                break;
        }

        // Move the latch on evidence only. After a flip that the image confirmed, what the mount reports is right, as where a goto lands, so it is taken here,
        // before the guider asks for it. The side held is not turned over: where the flip's own goto landed, or a poll saw the mount slew, it is the new one
        // already (#3021).
        if (verdict.Evidence is FlipEvidence.Flipped && _verifiedPointingState is not PointingState.Unknown)
        {
            _pierSideMayHaveMoved = true;
            await PollDeviceStatesAsync(cancellationToken);
        }

        _logger.LogInformation("Meridian flip: restarting guiding for {Target}.", observation.Target);
        if (!await StartGuidingAsync(cancellationToken).ConfigureAwait(false))
        {
            _logger.LogError("Meridian flip: failed to restart guider after flip for {Target}.", observation.Target);
            return MeridianFlipResult.Failed;
        }

        _logger.LogInformation("Meridian flip: completed successfully for {Target}, HA={NewHA:F4}h, PierSide={PierSide}, Field={Evidence}.",
            observation.Target, newHourAngle, newPierSide, verdict.Evidence);
        return new MeridianFlipResult(true, newHourAngle, newPierSide, verdict);
    }

    /// <summary>
    /// The pier side the session has EVIDENCE for, as opposed to the one the mount reports. Latched by
    /// <c>PollDeviceStatesAsync</c> on the slewing-to-idle edge -- a goto is the only thing in ordinary
    /// operation that moves a tube across the pier, and the driver's report IS right the moment one
    /// lands, on any mount -- and thereafter moved only by a flip the image confirmed.
    /// <see cref="PointingState.Unknown"/> until the first slew completes.
    /// </summary>
    private PointingState _verifiedPointingState = PointingState.Unknown;

    /// <summary>
    /// True once a goto was sent, a slew has been observed or the image confirmed a flip, until the next idle poll accepts the pier side that the mount reports.
    /// </summary>
    private bool _pierSideMayHaveMoved;

    /// <summary>
    /// **The canonical pier side. Prefer this over <see cref="IMountDriver.GetSideOfPierAsync"/>
    /// anywhere a decision depends on where the TUBE is.**
    /// <para>
    /// A mount that MEASURES its pointing state is believed verbatim -- it reads its own mechanics and
    /// the session cannot improve on that. A mount that COMPUTES it from the hour angle is believed
    /// only until the session knows better: that report is correct when a goto lands and then DRIFTS,
    /// turning over the moment the pointing crosses the meridian while the tube stays where the goto
    /// left it. Everything downstream of that drift is a bug -- the imaging loop reading an auto-flip
    /// that never happened, the guider reversing a calibration and inverting the sense that keeps it
    /// converging.
    /// </para>
    /// <para>
    /// So the answer here is the latched <see cref="_verifiedPointingState"/> once there is one, and
    /// the driver's report before that. It is handed to the built-in guider through
    /// <c>PointingStateOracle</c> rather than the guider reaching for the mount itself.
    /// </para>
    /// </summary>
    internal async ValueTask<PointingState> GetSideOfPierAsync(CancellationToken cancellationToken)
    {
        var reported = await CatchAsync(Setup.Mount.Driver.GetSideOfPierAsync, cancellationToken, PointingState.Unknown);
        return Setup.Mount.Driver.PointingStateSource is PointingStateSource.Computed
            && _verifiedPointingState is not PointingState.Unknown
                ? _verifiedPointingState
                : reported;
    }

    /// <summary>
    /// The most recent solve that can speak for how <paramref name="otaName"/>'s field is oriented:
    /// successful, carrying a CD matrix, and from that OTA's own camera.
    /// <para>
    /// The OTA filter is load-bearing on a multi-OTA rig, where the sensors sit at different rolls in
    /// their focusers -- a pair drawn from two of them differs by that constant and says nothing about
    /// the pier. It also excludes <see cref="PlateSolveContext.GuiderFocus"/> for the same reason:
    /// the guide camera is a different sensor at a different roll.
    /// </para>
    /// </summary>
    private WCS? LastFieldOrientationSolve(string otaName)
    {
        WCS? newest = null;
        // The queue is in solve order, so the last match wins; it is short (one session's solves) and
        // this runs once per flip.
        foreach (var record in _plateSolveHistory)
        {
            if (record is { Succeeded: true, Context: not PlateSolveContext.GuiderFocus, Solution: { HasCDMatrix: true } wcs }
                && string.Equals(record.OtaName, otaName, StringComparison.Ordinal))
            {
                newest = wcs;
            }
        }
        return newest;
    }

    /// <summary>
    /// Estimates how long until a target rises above <paramref name="minAlt"/> degrees,
    /// by sampling altitude at 5-minute intervals. Returns <c>null</c> if the target is
    /// setting (altitude decreasing) or won't rise within <paramref name="maxLookahead"/>.
    /// </summary>
    internal async ValueTask<TimeSpan?> EstimateTimeUntilTargetRisesAsync(
        Target target, byte minAlt, TimeSpan maxLookahead, CancellationToken cancellationToken)
    {
        if (await TryGetTransformAsync(cancellationToken) is not { } transform)
        {
            return null;
        }

        var now = await GetMountUtcNowAsync(cancellationToken);
        var step = TimeSpan.FromMinutes(5);

        // Sample current altitude
        transform.DateTime = now;
        transform.SetJ2000(target.RA, target.Dec);
        transform.Refresh();
        var altNow = transform.ElevationTopocentric;

        // Check if already above threshold (shouldn't normally be called in this case)
        if (altNow >= minAlt)
        {
            return TimeSpan.Zero;
        }

        // Sample one step ahead to check if rising
        transform.DateTime = now.Add(step);
        transform.Refresh();
        var altNext = transform.ElevationTopocentric;

        if (altNext <= altNow)
        {
            // Target is setting, not rising
            return null;
        }

        // Target is rising: scan forward to find when it clears the threshold
        var elapsed = step;
        var prevAlt = altNext;
        while (elapsed < maxLookahead)
        {
            if (prevAlt >= minAlt)
            {
                return elapsed;
            }

            elapsed += step;
            transform.DateTime = now.Add(elapsed);
            transform.Refresh();
            prevAlt = transform.ElevationTopocentric;
        }

        // Won't rise within maxLookahead
        return null;
    }

    /// <summary>
    /// Waits up to <paramref name="timeout"/> for the sky to let the starlight through again: once a minute a short test frame is compared with the
    /// light this telescope took through the clearest sky (<see cref="Starlight"/>), and at <see cref="SessionConfiguration.ConditionDeteriorationThreshold"/>
    /// of its starlight the sky has recovered.
    /// </summary>
    /// <remarks>
    /// The stars used to be counted, on 5 s frames. A clear sky failed that on five of nine real fields, since so short a frame shows few of the stars of a
    /// light of minutes; and a camera that had not delivered its picture 2 s after the exposure was never read at all.
    /// </remarks>
    private async ValueTask<ConditionWaitOutcome> WaitForConditionRecoveryAsync(
        int telescopeIndex, Starlight clear, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var pollInterval = TimeSpan.FromMinutes(1);
        var testExposure = clear.TestExposure;
        var startedAt = _timeProvider.GetTimestamp();
        TimeSpan elapsed;

        do
        {
            await SleepWatchingTheRigAsync(pollInterval, cancellationToken);
            var image = RunNeedsAttention ? null : await TryTakeTestFrameAsync(telescopeIndex, testExposure, cancellationToken);
            elapsed = _timeProvider.GetElapsedTime(startedAt);
            if (image is null)
            {
                if (RunNeedsAttention)
                {
                    return ConditionWaitOutcome.RunNeedsAttention;
                }

                _logger.LogWarning("Condition check: no test frame from camera #{CameraNumber} ({Elapsed}/{Timeout}).", telescopeIndex + 1, elapsed, timeout);
                continue;
            }

            float share;
            int starCount;
            try
            {
                var stars = await image.FindStarsAsync(image.ReferenceStarChannel, snrMin: Starlight.DetectionSnr, maxStars: 1000, cancellationToken: cancellationToken);
                starCount = stars.Count;
                share = Starlight.Of(image, stars, testExposure).ShareOf(clear) ?? 0f;
            }
            finally
            {
                image.Release();
            }

            _logger.LogInformation("Condition check: {Share:P0} of the starlight of a clear sky, {Needed:P0} needed ({Stars} stars in {Exposure}, {Elapsed}/{Timeout}).",
                share, Configuration.ConditionDeteriorationThreshold, starCount, testExposure, elapsed, timeout);
            if (share >= Configuration.ConditionDeteriorationThreshold)
            {
                return ConditionWaitOutcome.Recovered;
            }
        }
        while (elapsed < timeout);

        return ConditionWaitOutcome.TimedOut;
    }

    /// <summary>How <see cref="WaitForConditionRecoveryAsync"/> ended.</summary>
    private enum ConditionWaitOutcome
    {
        /// <summary>The sky let enough starlight through again.</summary>
        Recovered,
        /// <summary>It did not within the time given.</summary>
        TimedOut,
        /// <summary>The rig needs the run before the sky does (<see cref="RunNeedsAttention"/>).</summary>
        RunNeedsAttention,
    }

    /// <summary>
    /// How long a frame may take to arrive once its shutter has closed before the run goes on without it: an old or a large camera reads out for
    /// tens of seconds.
    /// </summary>
    private static readonly TimeSpan SlowReadoutPatience = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Whether the poll of the rig found something that ends or repeats the observation, which the imaging loop acts on at its next pass: a
    /// mechanical limit reached, a mount that lost its position, a driver given up.
    /// </summary>
    private bool RunNeedsAttention
        => MountEndsTheRun is not null || RepointAfterPositionRestorePending || TryFindEscalatedDriver() is not null;

    /// <summary>
    /// Sleeps for <paramref name="duration"/> while the mount tracks, polling the rig as often as the imaging loop does: the poll alone checks the
    /// mount's limits, and a wait of minutes without it let the mount track past them. Ends early when the poll finds something the run has to act
    /// on (<see cref="RunNeedsAttention"/>).
    /// </summary>
    private async ValueTask SleepWatchingTheRigAsync(TimeSpan duration, CancellationToken cancellationToken)
    {
        var step = TimeSpan.FromSeconds(5);
        for (var left = duration; left > TimeSpan.Zero && !RunNeedsAttention; left -= step)
        {
            await _timeProvider.SleepAsync(left < step ? left : step, cancellationToken);
            await PollDeviceStatesAsync(cancellationToken);
        }
    }

    /// <summary>A <see cref="TakeTestFrameAsync"/> whose failure is a missing frame and no more: the next one is a minute away.</summary>
    private async ValueTask<Image?> TryTakeTestFrameAsync(int telescopeIndex, TimeSpan exposure, CancellationToken cancellationToken)
    {
        try
        {
            return await TakeTestFrameAsync(telescopeIndex, exposure, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Condition check: the test frame of camera #{CameraNumber} failed.", telescopeIndex + 1);
            return null;
        }
    }

    /// <summary>
    /// A short frame to look at the sky with and not to keep (<see cref="FrameType.Scout"/>), which the caller releases; null when the camera gave none.
    /// Whatever the camera is exposing is ended first.
    /// </summary>
    private async ValueTask<Image?> TakeTestFrameAsync(int telescopeIndex, TimeSpan exposure, CancellationToken cancellationToken)
    {
        var camera = Setup.Telescopes[telescopeIndex].Camera.Driver;

        // Cancel any in-progress exposure left over from prior phases
        if (await ResilientInvokeAsync(camera, camera.GetCameraStateAsync, ResilientCallOptions.IdempotentRead, cancellationToken) is CameraState.Exposing)
        {
            if (camera.CanAbortExposure)
            {
                await ResilientInvokeAsync(camera, camera.AbortExposureAsync, ResilientCallOptions.NonIdempotentAction, cancellationToken);
            }
            else if (camera.CanStopExposure)
            {
                await ResilientInvokeAsync(camera, camera.StopExposureAsync, ResilientCallOptions.NonIdempotentAction, cancellationToken);
            }
            await _timeProvider.SleepAsync(TimeSpan.FromSeconds(1), cancellationToken);
        }

        await StartRunExposureAsync(telescopeIndex, exposure, FrameType.Scout, cancellationToken);
        await SleepWatchingTheRigAsync(exposure, cancellationToken);

        return RunNeedsAttention
            ? null
            : await FetchFrameAsync(camera, telescopeIndex, TimeSpan.FromSeconds(2), SlowReadoutPatience, isLight: false, cancellationToken);
    }

    /// <summary>
    /// Computes spectrophotometric white balance for an image using its metadata
    /// to build per-channel system throughput curves (sensor QE + CFA + filters),
    /// then logs the resulting channel multipliers. Requires a plate-solved WCS
    /// for star-to-catalog matching.
    /// </summary>
    /// <remarks>
    /// Results are cached per (sensor, filter, sensorType) across frames; the
    /// system throughput and WCS don't change when imaging the same target with
    /// the same camera and filter.
    /// </remarks>
    internal async ValueTask LogSpectrophotometricCalibrationAsync(
        Image image, StarList stars, WCS wcs, CancellationToken ct)
    {
        try
        {
            if (!FilterCurveDatabase.IsLoaded)
                await FilterCurveDatabase.LoadAsync(ct);

            // No catalogue registered: SPCC cannot match stars, the same as a catalogue that failed to load.
            if (ServiceProvider.GetService<ICelestialObjectDB>() is not { } db)
            {
                _logger.LogDebug("SPCC: no catalogue registered; skipping spectrophotometric calibration");
                return;
            }
            await db.InitDBAsync(cancellationToken: ct);

            // T_sys keyed on (sensorModel | filterRawName | sensorType)
            var meta = image.ImageMeta;
            var tsysKey = $"{meta.SensorModel}|{meta.Filter.FilterNameForFits}|{(int)meta.SensorType}";

            if (_cachedTsys is not { } cached || _cachedTsysKey != tsysKey)
            {
                var channels = FilterCurveDatabase.BuildChannelThroughputs(meta);
                if (channels is null)
                {
                    _logger.LogDebug("SPCC: could not build channel throughputs for {Instrument} / {Sensor} / {Filter}",
                        meta.Instrument, meta.SensorModel, meta.Filter.FilterNameForFits);
                    return;
                }
                _cachedTsys = channels;
                _cachedTsysKey = tsysKey;
            }

            var (tsysR, tsysG, tsysB) = _cachedTsys.Value;

            var result = Tycho2ColorCalibration.ComputeSpectrophotometricWhiteBalance(
                image, stars, wcs, db, tsysR, tsysG, tsysB,
                minStars: 3);

            if (result.HasValue)
            {
                var r = result.Value;
                _logger.LogInformation(
                    "SPCC: {Final}/{Initial} stars in {Iters} iter(s), WB=(R:{R:F3} G:{G:F3} B:{B:F3}) for {Instrument} sensor={Sensor} filter={Filter}",
                    r.FinalMatches, r.InitialMatches, r.Iterations, r.R, r.G, r.B,
                    meta.Instrument,
                    meta.SensorModel is { Length: > 0 } s ? s : "?",
                    meta.Filter.FilterNameForFits);
            }
            else
            {
                _logger.LogDebug("SPCC: insufficient matches for {Instrument}", meta.Instrument);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "SPCC: diagnostic failed for {Instrument}", image.ImageMeta.Instrument);
        }
    }
}
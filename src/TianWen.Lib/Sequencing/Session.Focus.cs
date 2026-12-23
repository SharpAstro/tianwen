using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Focus;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Stat;
using TianWen.Lib.Extensions;

namespace TianWen.Lib.Sequencing;

internal partial record Session
{
    /// <summary>
    /// Returns the per-direction backlash to use for the next BacklashCompensation move.
    /// Prefers the per-focuser EWMA (sized by <see cref="BACKLASH_OVERSHOOT_SAFETY"/>) once
    /// we have at least one inferred sample; otherwise falls back to whatever the driver
    /// reports (URI seed). Negative driver values fall through to a generous default
    /// derived from AutoFocusRange so day-one moves still overshoot enough.
    /// </summary>
    private (int In, int Out) GetEffectiveBacklash(IFocuserDriver focuser)
    {
        // Default seed if neither EWMA nor URI provides a usable value: 2 V-curve step-sizes,
        // generous enough to mask typical SCT mirror flop on the first run.
        var defaultSeed = Math.Max(20, 2 * Configuration.AutoFocusRange / Math.Max(2, Configuration.AutoFocusStepCount - 1));

        var hasEwma = _focuserBacklashEstimates.TryGetValue(focuser, out var ewma);

        int Apply(int driverValue, int ewmaValue)
        {
            if (hasEwma && ewmaValue > 0)
            {
                return (int)Math.Round(ewmaValue * BACKLASH_OVERSHOOT_SAFETY);
            }
            return driverValue >= 0 ? driverValue : defaultSeed;
        }

        return (Apply(focuser.BacklashStepsIn, ewma?.EwmaIn ?? 0),
                Apply(focuser.BacklashStepsOut, ewma?.EwmaOut ?? 0));
    }

    /// <summary>
    /// The moves and is-moving polls of a <see cref="BacklashCompensation"/> move, through the resilience
    /// layer like every other hot-path driver call (#781): an absolute move may be re-issued, a read retried.
    /// </summary>
    private FocuserMotion ResilientMotion(IFocuserDriver focuser) => new(
        (position, ct) => ResilientInvokeAsync(focuser, c => focuser.BeginMoveAsync(position, c), ResilientCallOptions.AbsoluteMove, ct),
        ct => ResilientInvokeAsync(focuser, focuser.GetIsMovingAsync, ResilientCallOptions.IdempotentRead, ct));

    /// <summary>
    /// Loads the persisted backlash EWMA for <paramref name="focuser"/> from the sidecar
    /// JSON if we haven't already this session. Idempotent and cheap on the hot path; 
    /// guarded by <see cref="_focuserBacklashLoaded"/>.
    /// </summary>
    private async ValueTask LoadBacklashHistoryIfNeededAsync(IFocuserDriver focuser, DeviceBase focuserDevice, CancellationToken cancellationToken)
    {
        if (!_focuserBacklashLoaded.TryAdd(focuser, true))
        {
            return;
        }

        var loaded = await BacklashHistoryPersistence.TryLoadAsync(External, focuserDevice.DeviceId, cancellationToken);
        if (loaded is not null)
        {
            _focuserBacklashEstimates[focuser] = loaded;
            _logger.LogInformation(
                "Backlash history loaded for focuser {FocuserId}: ewma in={EwmaIn} out={EwmaOut}, samples={Samples}, last updated {LastUpdated:O}.",
                focuserDevice.DeviceId, loaded.EwmaIn, loaded.EwmaOut, loaded.Samples, loaded.LastUpdatedUtc);
        }
    }

    /// <summary>
    /// Returns the overshoot magnitude (one direction) that <see cref="BacklashCompensation.MoveWithCompensationAsync"/>
    /// would apply for a move from <paramref name="currentPos"/> to <paramref name="targetPos"/>.
    /// Returns 0 when the move is in the preferred direction (no overshoot performed).
    /// </summary>
    private static int ComputeOvershootForMove(int currentPos, int targetPos, int backlashIn, int backlashOut, FocusDirection focusDir)
    {
        if (targetPos == currentPos)
        {
            return 0;
        }
        var movingPositive = targetPos > currentPos;
        var approachingFromPreferred = movingPositive == focusDir.PreferredDirectionIsPositive;
        if (approachingFromPreferred)
        {
            return 0;
        }
        return movingPositive ? backlashOut : backlashIn;
    }

    /// <summary>
    /// Runs <see cref="BacklashEstimator.InferFromVerification"/> against the verification
    /// exposure HFD and folds the result into the per-focuser EWMA. Skips low-confidence
    /// samples (HFD too close to predicted minimum) so a clean focus run doesn't drift the
    /// estimate. Persists the updated EWMA to the sidecar JSON so the next session bootstraps
    /// from the same value.
    /// </summary>
    private async ValueTask UpdateBacklashEstimateFromVerificationAsync(
        IFocuserDriver focuser,
        DeviceBase focuserDevice,
        FocusSolution solution,
        int bestPos,
        int currentPosBeforeMove,
        double verifyHfd,
        int overshootUsed,
        FocusDirection focusDir,
        int telescopeIndex,
        CancellationToken cancellationToken)
    {
        // Minimum confidence below which we treat the inference as noise and skip the EWMA update.
        const float MinConfidence = 0.3f;

        var (bInferred, confidence, mechanicalPos) = BacklashEstimator.InferFromVerification(
            solution, bestPos, verifyHfd, overshootUsed, focusDir);

        if (bInferred is null)
        {
            // Either no overshoot was performed (final move was direct) or verification was at the
            // hyperbola minimum (overshoot was sufficient, no usable signal but a healthy outcome).
            return;
        }

        if (confidence < MinConfidence)
        {
            _logger.LogDebug("Auto-focus telescope #{TelescopeNumber}: backlash inference {B} steps with low confidence {Confidence:F2}, skipping EWMA update.",
                telescopeIndex + 1, bInferred.Value, confidence);
            return;
        }

        // Determine which direction this measurement applies to. The overshoot only ran on
        // the non-preferred-direction move; whether that move was "in" or "out" is what
        // tells us which of the two backlash values we just measured. The other direction's
        // EWMA is preserved.
        var movingPositive = bestPos > currentPosBeforeMove;
        var measuredIn = !movingPositive;

        var prior = _focuserBacklashEstimates.GetValueOrDefault(focuser);
        var samples = prior?.Samples ?? 0;

        var updatedIn = measuredIn
            ? BacklashEstimator.UpdateEwma(prior?.EwmaIn ?? 0, bInferred.Value, samples)
            : prior?.EwmaIn ?? 0;
        var updatedOut = !measuredIn
            ? BacklashEstimator.UpdateEwma(prior?.EwmaOut ?? 0, bInferred.Value, samples)
            : prior?.EwmaOut ?? 0;

        var record = new BacklashEstimateRecord(
            EwmaIn: updatedIn,
            EwmaOut: updatedOut,
            Samples: samples + 1,
            LastUpdatedUtc: _timeProvider.GetUtcNow());

        _focuserBacklashEstimates[focuser] = record;

        _logger.LogInformation(
            "Auto-focus telescope #{TelescopeNumber}: backlash inferred={Inferred} steps {Direction} (mechanical pos={Mech:F0}, overshoot used={Overshoot}, confidence={Confidence:F2}); EWMA in={EwmaIn} out={EwmaOut} after {Samples} samples; next overshoot in={NextIn} out={NextOut}.",
            telescopeIndex + 1, bInferred.Value, measuredIn ? "in" : "out", mechanicalPos, overshootUsed, confidence,
            updatedIn, updatedOut, record.Samples,
            (int)Math.Round(updatedIn * BACKLASH_OVERSHOOT_SAFETY),
            (int)Math.Round(updatedOut * BACKLASH_OVERSHOOT_SAFETY));

        // Persist async: don't fail the focus run if the disk write blows up.
        try
        {
            await BacklashHistoryPersistence.SaveAsync(External, focuserDevice.DeviceId, record, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to persist backlash history for focuser {FocuserId}; in-memory EWMA still updated.", focuserDevice.DeviceId);
        }
    }

    /// <summary>
    /// Rough focus in this context is defined as: at least 15 stars can be detected by plate-solving when doing a short, high-gain exposure.
    /// Assumes that zenith is visible, which should hopefully be the default for most setups.
    /// </summary>
    /// <param name="cancellationToken"></param>
    /// <returns>true iff all cameras have at least rough focus.</returns>
    internal async ValueTask<bool> InitialRoughFocusAsync(CancellationToken cancellationToken)
    {
        var mount = Setup.Mount;
        var distMeridian = TimeSpan.FromMinutes(15);

        // The run would otherwise end with words about covers and the sky, over a mount that does not track.
        if (await EnsureMountTracksAsync(cancellationToken) is { } refusal)
        {
            _failureReason = refusal;
            return false;
        }

        // A mount that cannot goto focuses wherever the operator aimed it at setup: its zenith slew threw and failed the
        // whole run (docs/plans/slew-less-mount.md).
        var pointsWithoutGoto = MountPointsWithoutGoto;
        if (pointsWithoutGoto)
        {
            _logger.LogInformation("RoughFocus: the mount {Mount} cannot goto, focusing where the rig points.", mount);
        }
        else
        {
            _logger.LogInformation("Slew mount {Mount} near zenith to verify that we have rough focus.", mount);
        }

        if (await PointNearZenithAsync(distMeridian, pointsWithoutGoto, cancellationToken) is not { } pointed)
        {
            return false;
        }

        _currentActivity = "Guider plate-solve (60s timeout)\u2026";
        _logger.LogInformation("RoughFocus: slew complete, starting guider plate-solve loop (1 min timeout)...");
        if (!await GuiderFocusLoopAsync(TimeSpan.FromMinutes(1), cancellationToken))
        {
            _logger.LogWarning("RoughFocus: guider focus loop timed out or failed, continuing with rough focus detection.");
        }

        var count = Setup.Telescopes.Length;

        // Move filter wheels to the focus filter before rough focus
        for (var i = 0; i < count; i++)
        {
            var telescope = Setup.Telescopes[i];
            if (telescope.FilterWheel?.Driver is { Connected: true, Filters.Count: > 0 } fwDriver)
            {
                var refFilter = FilterPlanBuilder.GetReferenceFilter(fwDriver.Filters, telescope.OpticalDesign);
                if (refFilter >= 0)
                {
                    await SwitchFilterIfNeededAsync(i, fwDriver, refFilter, cancellationToken);
                }
            }
        }

        // What each camera's gain is put back to, null once it is or where it was never changed.
        var gainBefore = new short?[count];
        try
        {
            return await LookForStarsAtZenithAsync(gainBefore, pointed, distMeridian, pointsWithoutGoto, cancellationToken);
        }
        finally
        {
            // A rough focus that fails or is stopped leaves no camera at the gain it looked for stars with: the next run would take its lights at it.
            for (var i = 0; i < count; i++)
            {
                if (gainBefore[i] is { } gain)
                {
                    var camera = Setup.Telescopes[i].Camera.Driver;
                    await CatchAsync(ct => camera.SetGainAsync(gain, ct), CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// The gain rough focus looks for stars at: three quarters of the way up the camera's range, or its present one where that is higher. Null where
    /// the camera does not say its range or its present gain, since a gain that cannot be put back is not changed.
    /// </summary>
    internal static short? RoughFocusGain(short present, short lowest, short highest)
        => present >= 0 && lowest > short.MinValue && highest > lowest
            ? Math.Max(present, (short)(lowest + (highest - lowest) * 3 / 4))
            : null;

    /// <summary>Where the rig points for the rough focus (J2000), and since when.</summary>
    private readonly record struct ZenithPointing(double RaHours, double DecDeg, DateTime Since);

    /// <summary>
    /// Slews near the zenith, or stays where it is on a mount that cannot goto, and tells the cameras where that is. Null, and logged, when the mount
    /// does not get there or cannot say where it points.
    /// </summary>
    private async ValueTask<ZenithPointing?> PointNearZenithAsync(TimeSpan distMeridian, bool pointsWithoutGoto, CancellationToken cancellationToken)
    {
        var mount = Setup.Mount;
        var slewTime = await GetMountUtcNowAsync(cancellationToken);
        if (!pointsWithoutGoto)
        {
            // coordinates not quite accurate at this point (we have not plate-solved yet) but good enough for this purpose.
            await ResilientInvokeAsync(
                mount.Driver, ct => mount.Driver.BeginSlewToZenithAsync(distMeridian, ct),
                ResilientCallOptions.AbsoluteMove, cancellationToken).ConfigureAwait(false);
            slewTime = await GetMountUtcNowAsync(cancellationToken);

            _currentActivity = "Waiting for slew to complete\u2026";
            _logger.LogInformation("RoughFocus: waiting for slew to complete...");
            if (!await ResilientInvokeAsync(
                    mount.Driver,
                    ct => mount.Driver.WaitForSlewCompleteAsync(PollDeviceStatesAsync, ct),
                    ResilientCallOptions.IdempotentRead, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogError("Failed to complete slewing of mount {Mount}", mount);

                return null;
            }
        }

        // Update camera targets with current mount position for FITS headers and synthetic star
        // rendering. Target is a J2000 quantity, so convert from the mount's native frame.
        if (await ResilientInvokeAsync(
                mount.Driver, ct => mount.Driver.GetRaDecJ2000Async(ct),
                ResilientCallOptions.IdempotentRead, cancellationToken) is not { } zenithJ2000)
        {
            _logger.LogError("RoughFocus: could not read mount pointing in J2000 (transform unavailable).");
            return null;
        }
        var zenithTarget = new Target(zenithJ2000.RaJ2000, zenithJ2000.DecJ2000, pointsWithoutGoto ? "Where the rig points" : "Zenith", null);
        for (var i = 0; i < Setup.Telescopes.Length; i++)
        {
            var cam = Setup.Telescopes[i].Camera.Driver;
            cam.Target = zenithTarget;

            // Sync camera's FocusPosition from the focuser so defocus-dependent rendering is correct
            if (Setup.Telescopes[i].Focuser?.Driver is { Connected: true } foc)
            {
                cam.FocusPosition = await PollDriverReadAsync(foc, foc.GetPositionAsync, cam.FocusPosition, cancellationToken);
            }
        }
        return new ZenithPointing(zenithJ2000.RaJ2000, zenithJ2000.DecJ2000, slewTime);
    }

    /// <summary>
    /// How long after the end of its exposure an idle camera may still keep rough focus waiting for its picture. Past that the picture is lost and the next one
    /// is taken, as the imaging loop does (<see cref="MaxFailedFetches"/>); until then the frame to come held up the whole quarter of an hour.
    /// </summary>
    private static readonly TimeSpan RoughFocusPicturePatience = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The part of <see cref="InitialRoughFocusAsync"/> that takes frames: longer and longer ones at a high gain, until every telescope shows 15 stars.
    /// A quarter of an hour without them slews back to the zenith and begins again with short ones, for as long as the night lasts. Each camera's own
    /// gain is kept in <paramref name="gainBefore"/> until it has it back.
    /// </summary>
    private async ValueTask<bool> LookForStarsAtZenithAsync(short?[] gainBefore, ZenithPointing pointed, TimeSpan distMeridian,
        bool pointsWithoutGoto, CancellationToken cancellationToken)
    {
        var count = Setup.Telescopes.Length;
        // Nothing else ends a run that never sees a star: it stood under the day's sky with its covers open until somebody stopped it.
        var nightEnds = await SessionEndTimeAsync(pointed.Since, cancellationToken);

        var expTimesSec = new int[count];
        var hasRoughFocus = new bool[count];
        // Whether a telescope's frame is still to be read. One that has been is not asked for again: a native driver hands a frame over once, and
        // through ASCOM or Alpaca the whole of it would be read out again every time round, each time as one more without stars.
        var frameToCome = new bool[count];
        // When each telescope's exposure is over, by this computer's clock.
        var exposureEnds = new DateTimeOffset[count];

        async ValueTask ExposeAsync(int telescopeIndex)
        {
            frameToCome[telescopeIndex] = true;
            exposureEnds[telescopeIndex] = _timeProvider.GetUtcNow() + TimeSpan.FromSeconds(expTimesSec[telescopeIndex]);
            await Setup.Telescopes[telescopeIndex].Camera.Driver.StartExposureAsync(
                TimeSpan.FromSeconds(expTimesSec[telescopeIndex]), cancellationToken: cancellationToken);
        }

        for (var i = 0; i < count; i++)
        {
            var camDriver = Setup.Telescopes[i].Camera.Driver;

            if (camDriver.UsesGainValue
                // A gain the camera will not say is left alone: there would be nothing to put back.
                && await camDriver.TryReadGainAsync(cancellationToken) is { } read
                && (short)read is var present
                && RoughFocusGain(present, camDriver.GainMin, camDriver.GainMax) is { } high)
            {
                gainBefore[i] = present;
                await camDriver.SetGainAsync(high, cancellationToken);
            }

            expTimesSec[i] = 1;
            await ExposeAsync(i);
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            for (var i = 0; i < count && !cancellationToken.IsCancellationRequested; i++)
            {
                var camDriver = Setup.Telescopes[i].Camera.Driver;

                if (cancellationToken.IsCancellationRequested) break;

                await PollDeviceStatesAsync(cancellationToken);

                if (frameToCome[i] && await TryGetImageAsync(camDriver, cancellationToken) is { Width: > 0, Height: > 0 } image)
                {
                    frameToCome[i] = false;
                    PublishCapturedImage(i, image);

                    // The star count is all rough focus reads from the frame, so its own hold ends there;
                    // the slot keeps the frame on show. This loop used to publish its frames and never
                    // release them, so not one rough-focus frame went back to its camera.
                    StarList stars;
                    try
                    {
                        stars = await image.FindStarsAsync(image.ReferenceStarChannel, snrMin: 15, cancellationToken: cancellationToken);
                    }
                    finally
                    {
                        image.Release();
                    }

                    _currentActivity = $"Stars: {stars.Count}/15 (exposure {expTimesSec[i]}s)";
                    _logger.LogInformation("RoughFocus: telescope #{TelescopeNumber} exposure {ExpTime}s focPos={FocusPosition} → {StarCount} stars detected (need ≥15)",
                        i + 1, expTimesSec[i], camDriver.FocusPosition, stars.Count);

                    if (stars.Count < 15)
                    {
                        expTimesSec[i]++;

                        if (await GetMountUtcNowAsync(cancellationToken) - pointed.Since + TimeSpan.FromSeconds(count * 5 + expTimesSec[i]) < distMeridian)
                        {
                            await ExposeAsync(i);
                        }
                    }
                    else
                    {
                        if (gainBefore[i] is { } gain)
                        {
                            await camDriver.SetGainAsync(gain, cancellationToken);
                            gainBefore[i] = null;
                        }

                        // Capture the zenith night-sky gauge from this rough-focus frame (detected vs
                        // catalog-predicted at the unobstructed zenith) to anchor the first-scout
                        // obstruction oracle + cloud gate. Best-effort; never fails rough focus.
                        // Not on a mount that cannot goto: its frame is wherever the operator aimed, not the unobstructed
                        // zenith the gauge is anchored to.
                        if (!hasRoughFocus[i] && !pointsWithoutGoto)
                        {
                            await CaptureZenithGaugeAsync(i, stars.Count, expTimesSec[i], pointed.RaHours, pointed.DecDeg, cancellationToken);
                        }

                        hasRoughFocus[i] = true;
                    }
                }
                // A camera that answers its state, and gives no picture though it is idle long after its exposure: the picture is lost.
                else if (frameToCome[i] && _timeProvider.GetUtcNow() > exposureEnds[i] + RoughFocusPicturePatience
                    && await PollSignOfLifeAsync(camDriver, camDriver.GetCameraStateAsync, cancellationToken) is CameraState.Idle or CameraState.Error)
                {
                    _logger.LogWarning("RoughFocus: telescope #{TelescopeNumber} is idle and has not given its {ExpTime}s picture; taking it again.", i + 1, expTimesSec[i]);
                    await ExposeAsync(i);
                }
            }

            if (cancellationToken.IsCancellationRequested) break;

            if (hasRoughFocus.All(v => v))
            {
                return true;
            }

            if (TryFindSilentDriver() is { } silent)
            {
                _logger.LogError("RoughFocus: {Device} has answered nothing for {Silence}.", silent.Name, SilentFor(silent));
                _failureReason = $"{silent.Name} does not answer any more. Check its power and its connection, then start again.";
                return false;
            }

            var now = await GetMountUtcNowAsync(cancellationToken);
            if (now >= nightEnds)
            {
                _logger.LogError("RoughFocus: the night is over and {Without} of {Count} telescopes never showed 15 stars.",
                    hasRoughFocus.Count(static v => !v), count);
                return false;
            }

            // slew back to start position (a mount that cannot goto stays where it points, so its window just restarts)
            if (now - pointed.Since > distMeridian)
            {
                if (await PointNearZenithAsync(distMeridian, pointsWithoutGoto, cancellationToken) is not { } again)
                {
                    return false;
                }
                pointed = again;

                // The last frame before this had none after it, so without a new one here nobody would look at the sky again, however clear it got.
                // Short ones first: a long one under a sky that has cleared may show nothing but its own glow.
                for (var i = 0; i < count; i++)
                {
                    var camera = Setup.Telescopes[i].Camera.Driver;
                    if (!hasRoughFocus[i] && await ResilientInvokeAsync(camera, camera.GetCameraStateAsync, ResilientCallOptions.IdempotentRead, cancellationToken) is CameraState.Idle)
                    {
                        expTimesSec[i] = 1;
                        await ExposeAsync(i);
                    }
                }
            }

            await _timeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
        }

        return false;
    }

    /// <summary>
    /// Runs V-curve auto-focus for all telescopes that have a focuser attached.
    /// Stores the resulting baseline metrics per telescope for drift detection.
    /// </summary>
    internal async ValueTask<bool> AutoFocusAllTelescopesAsync(CancellationToken cancellationToken)
    {
        var scopes = Setup.Telescopes.Length;
        var baselines = new FrameMetrics[scopes];
        var allConverged = true;

        for (var i = 0; i < scopes; i++)
        {
            var (converged, baseline) = await AutoFocusAsync(i, cancellationToken);
            baselines[i] = baseline;
            if (!converged)
            {
                allConverged = false;
            }
        }

        // Every telescope was just refocused, so every baseline it had describes a focus position that is gone.
        for (var i = 0; i < scopes; i++)
        {
            ForgetDriftBaselines(i);
            if (baselines[i].IsValid)
            {
                _driftBaselines[DriftBaselineKey.For(ActiveObservationIndex, i, baselines[i])] = baselines[i];
            }
        }
        _baselineByObservation[ActiveObservationIndex] = baselines;
        return allConverged;
    }

    private int ActiveObservationIndex => _activeObservation is >= 0 ? _activeObservation : 0;

    /// <summary>
    /// A focus-drift baseline's key: the telescope, the observation, and the acquisition setting its frames
    /// were taken with (<see cref="AcquisitionSetting"/>, what <see cref="FrameMetrics.IsComparableTo"/>
    /// compares). A filter ladder keeps a baseline per slot side by side; AutoFocus files its short
    /// verification frame under a key no science frame reaches (#820).
    /// </summary>
    private readonly record struct DriftBaselineKey(int Observation, int Telescope, AcquisitionSetting Setting)
    {
        public static DriftBaselineKey For(int observation, int telescope, in FrameMetrics metrics)
            => new DriftBaselineKey(observation, telescope, AcquisitionSetting.Of(metrics));
    }

    /// <summary>
    /// The baseline <paramref name="metrics"/> is compared with for focus drift: the one established for the
    /// same telescope, observation and acquisition setting. False while that setting has none yet.
    /// </summary>
    private bool TryGetDriftBaseline(int telescopeIndex, in FrameMetrics metrics, out FrameMetrics baseline)
        => _driftBaselines.TryGetValue(DriftBaselineKey.For(ActiveObservationIndex, telescopeIndex, metrics), out baseline)
            && baseline.IsValid;

    /// <summary>
    /// Files <paramref name="baseline"/> under its own setting, and as the telescope's most recent baseline
    /// in <see cref="BaselineByObservation"/>.
    /// </summary>
    private void StoreBaseline(int telescopeIndex, FrameMetrics baseline)
    {
        var obsIndex = ActiveObservationIndex;
        _driftBaselines[DriftBaselineKey.For(obsIndex, telescopeIndex, baseline)] = baseline;

        // Copied, never written in place: a reader may hold the array this replaces.
        FrameMetrics[] baselines = _baselineByObservation.TryGetValue(obsIndex, out var existing)
            ? [.. existing]
            : new FrameMetrics[Setup.Telescopes.Length];
        baselines[telescopeIndex] = baseline;
        _baselineByObservation[obsIndex] = baselines;
    }

    /// <summary>
    /// Drops every drift baseline of <paramref name="telescopeIndex"/>, and every collection in progress:
    /// after its focuser moves, none of them describes the focus position any more.
    /// </summary>
    private void ForgetDriftBaselines(int telescopeIndex)
    {
        foreach (var key in _driftBaselines.Keys)
        {
            if (key.Telescope == telescopeIndex)
            {
                _driftBaselines.TryRemove(key, out _);
            }
        }
        foreach (var key in _baselineSamples.Keys)
        {
            if (key.Telescope == telescopeIndex)
            {
                _baselineSamples.TryRemove(key, out _);
            }
        }
    }

    /// <summary>
    /// A target change: drift baselines are per target, so only <paramref name="observation"/>'s survive
    /// (a start-of-night AutoFocus files under the first observation before it becomes active).
    /// </summary>
    private void ForgetDriftBaselinesOfOtherObservations(int observation)
    {
        foreach (var key in _driftBaselines.Keys)
        {
            if (key.Observation != observation)
            {
                _driftBaselines.TryRemove(key, out _);
            }
        }
        foreach (var key in _baselineSamples.Keys)
        {
            if (key.Observation != observation)
            {
                _baselineSamples.TryRemove(key, out _);
            }
        }
    }

    /// <summary>
    /// Accumulates frame metrics towards the baseline of the frame's own acquisition setting. Once
    /// <see cref="SessionConfiguration.BaselineHfdFrameCount"/> samples of that setting are collected, their
    /// median is its baseline for focus drift detection. Each setting collects on its own, so a filter
    /// ladder changing slot every frame finishes a baseline per slot rather than restarting one forever.
    /// </summary>
    private void AccumulateBaselineSample(int telescopeIndex, FrameMetrics metrics)
    {
        var obsIndex = ActiveObservationIndex;
        var key = DriftBaselineKey.For(obsIndex, telescopeIndex, metrics);
        var frameSamples = _baselineSamples.GetOrAdd(key, _ => new List<FrameMetrics>());
        frameSamples.Add(metrics);

        if (frameSamples.Count >= Configuration.BaselineHfdFrameCount)
        {
            frameSamples.Sort((a, b) => a.MedianHfd.CompareTo(b.MedianHfd));
            var medianMetrics = frameSamples[frameSamples.Count / 2];
            _baselineSamples.TryRemove(key, out _);
            StoreBaseline(telescopeIndex, medianMetrics);

            _logger.LogInformation(
                "Established baseline for telescope #{TelescopeNumber} on observation #{ObservationIndex} ({Exposure}, gain {Gain}, filter position {FilterPosition}): HFD={BaselineHFD:F2}, FWHM={BaselineFWHM:F2}, stars={StarCount} (from {FrameCount} frames).",
                telescopeIndex + 1, obsIndex + 1, medianMetrics.Exposure, medianMetrics.Gain, medianMetrics.FilterPosition,
                medianMetrics.MedianHfd, medianMetrics.MedianFwhm, medianMetrics.StarCount, Configuration.BaselineHfdFrameCount);
        }
    }

    private void AppendFocusRunRecord(
        int telescopeIndex, OTA telescope, IFilterWheelDriver? filterWheelDriver,
        int filterPosition, int bestPos, float bestHfd, MetricSampleMap sampleMap,
        double fitA = double.NaN, double fitB = double.NaN)
    {
        var filterName = filterPosition >= 0 && filterWheelDriver?.Filters is { } filters && filterPosition < filters.Count
            ? filters[filterPosition].DisplayName
            : "?";

        // Build curve from sample map
        var curveBuilder = System.Collections.Immutable.ImmutableArray.CreateBuilder<(int Position, float Hfd)>();
        foreach (var sample in sampleMap.Keys())
        {
            var aggregated = sampleMap.Aggregate(sample);
            if (aggregated.HasValue)
            {
                curveBuilder.Add((sample, aggregated.Value));
            }
        }
        curveBuilder.Sort((a, b) => a.Position.CompareTo(b.Position));

        _focusHistory.Enqueue(new FocusRunRecord(
            Timestamp: _timeProvider.GetUtcNow(),
            OtaName: telescope.Name,
            FilterName: filterName,
            BestPosition: bestPos,
            BestHfd: bestHfd,
            Curve: curveBuilder.ToImmutable(),
            FitA: fitA,
            FitB: fitB));
        _activeFocusSamples = [];
    }

    /// <summary>
    /// Performs V-curve auto-focus for a single telescope: scans focuser positions,
    /// takes short exposures, measures median HFD, fits hyperbola, moves to best focus.
    /// </summary>
    /// <returns>Whether the fit converged, and the baseline metrics at best focus.</returns>
    /// <remarks>
    /// A device that stops answering in the middle of it costs this focus run and not the night: it has not converged, and the focuser goes back to where it
    /// stood. Whether a silent device ends the run is the imaging loop's to say (<see cref="TryFindSilentDriver"/>).
    /// </remarks>
    internal async ValueTask<(bool Converged, FrameMetrics Baseline)> AutoFocusAsync(int telescopeIndex, CancellationToken cancellationToken)
    {
        int? stoodAt = null;
        try
        {
            return await RunAutoFocusAsync(telescopeIndex, position => stoodAt = position, cancellationToken);
        }
        catch (Exception ex) when (ex is not SessionFailedException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Auto-focus telescope #{TelescopeNumber}: given up, and the run goes on without it: {Message}", telescopeIndex + 1, ex.Message);
        }

        // What it leaves half done: the curve and the camera's state are shown as those of a run in progress.
        _activeFocusSamples = [];
        ClearCapturedImage(telescopeIndex);
        if (telescopeIndex < _cameraStates.Length)
        {
            _cameraStates[telescopeIndex] = CameraExposureState.Unset;
        }

        // And the focuser stands wherever the sweep had got to, up to half its range from the focus the night would go on with.
        if (stoodAt is { } start && Setup.Telescopes[telescopeIndex] is { Focuser.Driver: { Connected: true } focuser } telescope)
        {
            var (backlashIn, backlashOut) = GetEffectiveBacklash(focuser);
            if (!await CatchAsync(
                    async ValueTask (CancellationToken token) =>
                    {
                        var position = await ResilientInvokeAsync(focuser, focuser.GetPositionAsync, ResilientCallOptions.IdempotentRead, token);
                        await BacklashCompensation.MoveWithCompensationAsync(
                            focuser, ResilientMotion(focuser), start, position, backlashIn, backlashOut, telescope.FocusDirection, _timeProvider, token);
                    },
                    cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                _logger.LogError("Auto-focus telescope #{TelescopeNumber}: the focuser could not be put back to {Position}, where it stood before.",
                    telescopeIndex + 1, start);
            }
        }

        return (false, default);
    }

    // The focus run itself. sweepsFrom is told where the focuser stands before the sweep moves it, with the filter the run focuses on in place.
    private async ValueTask<(bool Converged, FrameMetrics Baseline)> RunAutoFocusAsync(int telescopeIndex, Action<int> sweepsFrom, CancellationToken cancellationToken)
    {
        var telescope = Setup.Telescopes[telescopeIndex];
        var focuser = telescope.Focuser?.Driver;
        var camera = telescope.Camera.Driver;

        if (focuser is not { Connected: true })
        {
            _logger.LogWarning("Telescope #{TelescopeNumber} has no connected focuser, skipping auto-focus.", telescopeIndex + 1);
            return (false, default);
        }

        // Determine which filter to focus on based on the strategy
        var preFocusFilterPosition = -1;
        var filterWheelDriver = telescope.FilterWheel?.Driver is { Connected: true } fwd ? fwd : null;
        if (filterWheelDriver is { Filters.Count: > 0 })
        {
            var strategy = Configuration.FocusFilterStrategy;
            if (strategy is FocusFilterStrategy.UseLuminance)
            {
                preFocusFilterPosition = FilterPlanBuilder.GetReferenceFilter(filterWheelDriver.Filters, telescope.OpticalDesign);
                if (preFocusFilterPosition < 0)
                {
                    preFocusFilterPosition = 0; // fallback to first filter
                }
            }
            else if (strategy is FocusFilterStrategy.Auto)
            {
                var refFilter = FilterPlanBuilder.GetReferenceFilter(filterWheelDriver.Filters, telescope.OpticalDesign);
                if (refFilter >= 0)
                {
                    // Mirror-based or has offsets: focus on luminance
                    preFocusFilterPosition = refFilter;
                }
                // else: refFilter == -1 means refractive + no offsets → focus on current (scheduled) filter
            }
            // UseScheduledFilter: keep preFocusFilterPosition = -1 (don't switch)

            if (preFocusFilterPosition >= 0)
            {
                await SwitchFilterIfNeededAsync(telescopeIndex, filterWheelDriver, preFocusFilterPosition, cancellationToken);
            }
        }

        var autoFocusExposure = TimeSpan.FromSeconds(2);
        var currentGain = await GainOfFramesAsync(telescopeIndex, cancellationToken);
        // The slot actually in the light path once any switch above has landed: under UseScheduledFilter
        // (or Auto on a refractor) that is whatever the ladder left there, not preFocusFilterPosition.
        var focusFilterPosition = await GetCurrentFilterPositionAsync(telescopeIndex, cancellationToken);

        // Bootstrap per-focuser EWMA from disk on first encounter so the very first move
        // of the session uses last-night's overshoot estimate, not the URI seed.
        // A focuser DRIVER implies a focuser device on the telescope; said as a named failure
        // rather than asserted, so a contract change surfaces here instead of as an NRE.
        var focuserDevice = telescope.Focuser?.Device
            ?? throw new InvalidOperationException(
                $"Telescope #{telescopeIndex + 1} has a focuser driver but no focuser device.");
        await LoadBacklashHistoryIfNeededAsync(focuser, focuserDevice, cancellationToken);

        var currentPos = await ResilientInvokeAsync(
            focuser, focuser.GetPositionAsync,
            ResilientCallOptions.IdempotentRead, cancellationToken);
        sweepsFrom(currentPos);
        var range = Configuration.AutoFocusRange;
        var stepCount = Configuration.AutoFocusStepCount;
        var stepSize = range / (stepCount - 1);
        var startPos = focuser.ClampToTravel(currentPos - range / 2);

        _logger.LogInformation("Auto-focus telescope #{TelescopeNumber}: scanning {StepCount} positions from {StartPos} with step size {StepSize}.",
            telescopeIndex + 1, stepCount, startPos, stepSize);

        var sampleMap = new MetricSampleMap(SampleKind.HFD, AggregationMethod.Median);
        _activeFocusSamples = [];

        // Names the ladder's folder when SaveIntermediates is on, so every rung and the verification
        // frame land together. Read ONCE here rather than per rung, or a single sweep scatters itself
        // across nine one-frame directories.
        var afRunStartUtc = _timeProvider.GetUtcNow();

        // Move to start position with backlash compensation
        var focusDir = telescope.FocusDirection;
        var (backlashIn, backlashOut) = GetEffectiveBacklash(focuser);
        await BacklashCompensation.MoveWithCompensationAsync(
            focuser, ResilientMotion(focuser), startPos, currentPos, backlashIn, backlashOut, focusDir, _timeProvider, cancellationToken);

        // Scan from start to end (always moving outward, no backlash needed)
        for (var i = 0; i < stepCount && !cancellationToken.IsCancellationRequested; i++)
        {
            var targetPos = startPos + i * stepSize;
            _currentActivity = $"#{telescopeIndex + 1} V-curve {i + 1}/{stepCount} pos={targetPos}";
            // Move may have been started during previous iteration's download overlap
            if (!await ResilientInvokeAsync(focuser, focuser.GetIsMovingAsync, ResilientCallOptions.IdempotentRead, cancellationToken))
            {
                await ResilientInvokeAsync(
                    focuser,
                    ct => focuser.BeginMoveAsync(targetPos, ct),
                    ResilientCallOptions.AbsoluteMove, cancellationToken);
            }
            while (await ResilientInvokeAsync(focuser, focuser.GetIsMovingAsync, ResilientCallOptions.IdempotentRead, cancellationToken) && !cancellationToken.IsCancellationRequested)
            {
                await PollDeviceStatesAsync(cancellationToken);
                await _timeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
            }

            camera.FocusPosition = targetPos;
            await PollDeviceStatesAsync(cancellationToken);

            // Update camera state for the UI
            if (telescopeIndex < _cameraStates.Length)
            {
                var focTemp = await CatchAsync(focuser.GetTemperatureAsync, cancellationToken, double.NaN);
                _cameraStates[telescopeIndex] = new CameraExposureState(
                    telescopeIndex, _timeProvider.GetUtcNow(), autoFocusExposure,
                    i + 1, $"Focus {i + 1}/{stepCount}", targetPos, Devices.CameraState.Exposing,
                    focTemp, FocuserIsMoving: false);
            }

            await StartRunExposureAsync(telescopeIndex, autoFocusExposure, FrameType.Focus, cancellationToken);

            // Pipeline optimization: start moving focuser to next position while camera downloads
            var nextPos = (i + 1 < stepCount) ? startPos + (i + 1) * stepSize : -1;
            Image? image = null;
            var retries = 0;
            var moveStarted = false;
            while (image is null && retries++ < 100 && !cancellationToken.IsCancellationRequested)
            {
                image = await TryGetImageAsync(camera, cancellationToken);
                if (image is null)
                {
                    // Start moving to next position during download (overlap)
                    if (!moveStarted && nextPos >= 0 && retries > 5)
                    {
                        await ResilientInvokeAsync(
                            focuser,
                            ct => focuser.BeginMoveAsync(nextPos, ct),
                            ResilientCallOptions.AbsoluteMove, cancellationToken);
                        moveStarted = true;
                    }
                    await _timeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
                }
            }

            if (image is { Width: > 0, Height: > 0 })
            {
                // Update state: downloading / processing
                if (telescopeIndex < _cameraStates.Length)
                {
                    _cameraStates[telescopeIndex] = _cameraStates[telescopeIndex] with { State = Devices.CameraState.Download };
                }
                // Push raw image to mini viewer (GPU handles debayer). The slot holds its own lease, so
                // the release once the stars are counted below does not take the rung off the screen.
                PublishCapturedImage(telescopeIndex, image);

                // Star detection on the raw image
                var stars = await image.FindStarsAsync(image.ReferenceStarChannel, snrMin: 10, cancellationToken: cancellationToken);
                if (stars.Count > 3)
                {
                    var hfd = stars.MapReduceStarProperty(SampleKind.HFD, AggregationMethod.Median);
                    sampleMap.AddSampleAtFocusPosition(targetPos, hfd);
                    _activeFocusSamples = _activeFocusSamples.Add((targetPos, hfd));
                    _logger.LogInformation("Auto-focus pos={Position} stars={StarCount} HFD={HFD:F2}", targetPos, stars.Count, hfd);
                }
                else
                {
                    _logger.LogInformation("Auto-focus pos={Position} too few stars ({StarCount})", targetPos, stars.Count);
                }

                // Written whatever the star count: a rung too defocused to detect stars in is still a
                // rung, and it is the deep end of the ladder that a deconvolver has the least of.
                // Best-effort -- a failed write must never cost the night its focus run.
                if (Configuration.SaveIntermediates)
                {
                    var rung = $"{i:00}";
                    var captured = image;
                    await CatchAsync(
                        async ValueTask (CancellationToken _) => await WriteIntermediateFrameToFitsFileAsync(
                            captured, afRunStartUtc, AutoFocusRunGroup(telescopeIndex, afRunStartUtc), $"{rung}_pos{targetPos}"),
                        cancellationToken).ConfigureAwait(false);
                }

                _logger.LogInformation(
                    "Memory after AF pos={Position}: working={WorkingMB:F0}MB, managed={ManagedMB:F0}MB | pool: {Pooled} pooled, {Hits}h/{Misses}m/{Returns}r, {FinalizerReturns} finalizer",
                    targetPos,
                    Environment.WorkingSet / (1024.0 * 1024),
                    GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024),
                    Array2DPool<float>.TotalPooled,
                    Array2DPool<float>.HitCount,
                    Array2DPool<float>.MissCount,
                    Array2DPool<float>.ReturnCount,
                    0);

                // Release raw image's ChannelBuffer after star detection
                {
                    image.Release();
                    image = null;
                }
            }
        }

        // Return last captured viewer image and reclaim V-curve intermediates
        ClearCapturedImage(telescopeIndex);
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true);
        GC.WaitForPendingFinalizers();
        _logger.LogInformation(
            "Memory after AF cleanup: working={WorkingMB:F0}MB, managed={ManagedMB:F0}MB | pool: {Pooled} pooled, {FinalizerReturns} finalizer",
            Environment.WorkingSet / (1024.0 * 1024),
            GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024),
            Array2DPool<float>.TotalPooled,
            0);

        // Reset camera state after V-curve loop
        if (telescopeIndex < _cameraStates.Length)
        {
            _cameraStates[telescopeIndex] = CameraExposureState.Unset;
        }

        // Fit hyperbola
        _currentActivity = $"#{telescopeIndex + 1} Fitting hyperbola\u2026";
        if (sampleMap.TryGetBestFocusSolution(out var solution, out _, out _))
        {
            var bestPos = focuser.ClampToTravel((int)Math.Round(solution.Value.BestFocus));
            var currentPosNow = await ResilientInvokeAsync(
                focuser, focuser.GetPositionAsync,
                ResilientCallOptions.IdempotentRead, cancellationToken);

            _currentActivity = $"#{telescopeIndex + 1} Moving to best focus ({bestPos})";
            _logger.LogInformation("Auto-focus telescope #{TelescopeNumber}: best focus at position {BestFocus} (A={A:F2}, B={B:F2}, error={Error:F4}).",
                telescopeIndex + 1, bestPos, solution.Value.A, solution.Value.B, solution.Value.Error);

            var (effBacklashIn, effBacklashOut) = GetEffectiveBacklash(focuser);
            var overshootUsed = ComputeOvershootForMove(currentPosNow, bestPos, effBacklashIn, effBacklashOut, focusDir);
            await BacklashCompensation.MoveWithCompensationAsync(
                focuser, ResilientMotion(focuser), bestPos, currentPosNow, effBacklashIn, effBacklashOut, focusDir, _timeProvider, cancellationToken);

            // Take a verification exposure at best focus to get baseline HFD
            camera.FocusPosition = bestPos;
            await StartRunExposureAsync(telescopeIndex, TimeSpan.FromSeconds(2), FrameType.Focus, cancellationToken);

            Image? verifyImage = null;
            var retries = 0;
            while (verifyImage is null && retries++ < 100 && !cancellationToken.IsCancellationRequested)
            {
                verifyImage = await TryGetImageAsync(camera, cancellationToken);
                if (verifyImage is null)
                {
                    await _timeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
                }
            }

            if (verifyImage is { Width: > 0, Height: > 0 } verified)
            {
                var verifyStars = await verified.FindStarsAsync(verified.ReferenceStarChannel, snrMin: 10, cancellationToken: cancellationToken);

                // The in-focus anchor: written BEFORE the release, and the one rung of the ladder that
                // is actually sharp, so it is what every other rung pairs against.
                if (Configuration.SaveIntermediates)
                {
                    await CatchAsync(
                        async ValueTask (CancellationToken _) => await WriteIntermediateFrameToFitsFileAsync(
                            verified, afRunStartUtc, AutoFocusRunGroup(telescopeIndex, afRunStartUtc), $"verify_pos{bestPos}"),
                        cancellationToken).ConfigureAwait(false);
                }

                verified.Release();
                if (verifyStars.Count > 3)
                {
                    var baseline = FrameMetrics.FromStarList(verifyStars, autoFocusExposure, currentGain, focusFilterPosition);
                    var expectedHfd = solution.Value.A;
                    var hfdRatio = baseline.MedianHfd / expectedHfd;

                    _logger.LogInformation("Auto-focus telescope #{TelescopeNumber}: baseline HFD={BaselineHFD:F2} (expected={Expected:F2}, ratio={Ratio:F2}), FWHM={BaselineFWHM:F2}, stars={StarCount}.",
                        telescopeIndex + 1, baseline.MedianHfd, expectedHfd, hfdRatio, baseline.MedianFwhm, baseline.StarCount);

                    if (hfdRatio > 1.5)
                    {
                        _logger.LogWarning("Auto-focus telescope #{TelescopeNumber}: verification HFD is {Ratio:F0}% worse than expected, focus result may be unreliable.",
                            telescopeIndex + 1, (hfdRatio - 1) * 100);
                    }

                    await UpdateBacklashEstimateFromVerificationAsync(
                        focuser, telescope.Focuser?.Device
                            ?? throw new InvalidOperationException(
                                $"Telescope #{telescopeIndex + 1} has a focuser driver but no focuser device."),
                        solution.Value,
                        bestPos, currentPosNow, baseline.MedianHfd, overshootUsed, focusDir, telescopeIndex,
                        cancellationToken);

                    AppendFocusRunRecord(telescopeIndex, telescope, filterWheelDriver, preFocusFilterPosition, bestPos, baseline.MedianHfd, sampleMap, solution.Value.A, solution.Value.B);
                    return (true, baseline);
                }
            }
            else
            {
                verifyImage?.Release();
            }

            // Fit converged but we couldn't measure baseline; use the hyperbola minimum as HFD estimate
            AppendFocusRunRecord(telescopeIndex, telescope, filterWheelDriver, preFocusFilterPosition, bestPos, (float)solution.Value.A, sampleMap, solution.Value.A, solution.Value.B);
            return (true, new FrameMetrics(0, (float)solution.Value.A, float.NaN, autoFocusExposure, currentGain, focusFilterPosition));
        }

        _logger.LogWarning("Auto-focus telescope #{TelescopeNumber}: hyperbola fit did not converge.", telescopeIndex + 1);
        // This run is over too, and what is left here is shown as the run in progress.
        _activeFocusSamples = [];
        return (false, default);
    }

    /// <summary>
    /// Takes a short exposure on the main imaging camera, plate solves the image,
    /// and syncs the mount to the solved J2000 coordinates for accurate pointing.
    /// </summary>
    /// <param name="telescopeIndex">Which telescope/camera to use (default 0).</param>
    /// <param name="exposureTime">Exposure duration for the plate solve frame.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>true</c> if plate solve succeeded and mount was synced.</returns>
    internal async ValueTask<bool> PlateSolveAndSyncAsync(int telescopeIndex, TimeSpan exposureTime, CancellationToken cancellationToken)
        => (await PlateSolveAndSyncCoreAsync(telescopeIndex, exposureTime, PlateSolveContext.MountSync, cancellationToken)).Solved;

    internal async ValueTask<(bool Solved, double RaJ2000, double DecJ2000)> PlateSolveAndSyncCoreAsync(int telescopeIndex, TimeSpan exposureTime, PlateSolveContext context, CancellationToken cancellationToken)
    {
        var mount = Setup.Mount;
        var telescope = Setup.Telescopes[telescopeIndex];
        var camDriver = telescope.Camera.Driver;

        // Read the mount's CURRENT pointing before exposing. This drives two
        // things: (1) the camera's render-centre for THIS exposure, so the frame
        // reflects where the scope ACTUALLY points -- including any polar
        // misalignment the mount hasn't been synced out yet -- which is what
        // makes plate-solve centering able to measure and correct the offset;
        // and (2) the plate-solve search hint below (re-used, no second read).
        // Both consumers are J2000 quantities, so the native (typically JNOW)
        // pointing must be frame-converted: comparing a raw topocentric read
        // against the solver's J2000 result bakes ~22' of precession (epoch
        // 2026) into the centering loop, which then syncs/re-slews forever
        // without converging.
        if (await ResilientInvokeAsync(
                mount.Driver, ct => mount.Driver.GetRaDecJ2000Async(ct),
                ResilientCallOptions.IdempotentRead, cancellationToken) is not { } mountJ2000)
        {
            _logger.LogWarning("Plate solve: could not read mount pointing in J2000 (transform unavailable), skipping.");
            RecordPlateSolve(context, telescope.Name, succeeded: false, solution: null, elapsed: TimeSpan.Zero);
            return (false, double.NaN, double.NaN);
        }
        var (mountRa, mountDec) = mountJ2000;

        // The mount-pointing stamp below is only needed so the (fake) camera
        // renders THIS centering frame at the actual pointing; on a real camera
        // Target is just FITS metadata. It must NOT leak into later science-frame
        // headers -- e.g. after a mid-observation meridian flip, where no
        // per-observation Target reset runs afterward -- so we snapshot the
        // caller's Target and restore it in the finally below.
        var originalTarget = camDriver.Target;
        if (camDriver.Target is { } currentTarget)
        {
            camDriver.Target = currentTarget with { RA = mountRa, Dec = mountDec };
        }

        try
        {
            // A plate-solve / centering frame must start from Idle. Unlike the imaging loop
            // (which only starts an exposure when the camera reads Idle) and the condition-
            // recovery / obstruction-scout paths (which abort first), this path can be entered
            // straight off a meridian flip while a science sub-exposure is still in flight, so
            // abort any in-progress exposure and let the Download->Idle transition settle before
            // the short solve exposure. Without this the driver -- real ASCOM/Alpaca and the
            // FakeCameraDriver alike -- rejects StartExposure while CameraState is Exposing.
            if (await ResilientInvokeAsync(camDriver, camDriver.GetCameraStateAsync, ResilientCallOptions.IdempotentRead, cancellationToken) is Devices.CameraState.Exposing)
            {
                await ResilientInvokeAsync(camDriver, camDriver.AbortExposureAsync, ResilientCallOptions.NonIdempotentAction, cancellationToken);
                await _timeProvider.SleepAsync(TimeSpan.FromSeconds(1), cancellationToken);
            }

            // Take a short exposure
            await StartRunExposureAsync(telescopeIndex, exposureTime, FrameType.Light, cancellationToken);

            // Wait for exposure to complete
            Image? image = null;
            var polled = TimeSpan.Zero;
            var maxPoll = exposureTime + exposureTime; // wait up to 2x exposure time
            while (polled < maxPoll && !cancellationToken.IsCancellationRequested)
            {
                if (await TryGetImageAsync(camDriver, cancellationToken) is { Width: > 0, Height: > 0 } img)
                {
                    image = img;
                    break;
                }

                var spinDuration = TimeSpan.FromMilliseconds(250);
                polled += spinDuration;
                await _timeProvider.SleepAsync(spinDuration, cancellationToken);
            }

            if (image is null)
            {
                _logger.LogWarning("Plate solve: failed to capture image from camera #{CameraNumber}.", telescopeIndex + 1);
                RecordPlateSolve(context, telescope.Name, succeeded: false, solution: null, elapsed: TimeSpan.Zero);
                return (false, double.NaN, double.NaN);
            }

            // Plate solve using the mount position read before the exposure as the
            // search origin (re-used -- no second driver round-trip).
            var searchOrigin = new WCS(mountRa, mountDec);

            var result = await PlateSolver.SolveImageAsync(image, searchOrigin: searchOrigin, searchRadius: 10, cancellationToken: cancellationToken);
            image.Release();

            if (result.Solution is not { } wcs)
            {
                _logger.LogWarning("Plate solve: failed to solve image from camera #{CameraNumber}.", telescopeIndex + 1);
                RecordPlateSolve(context, telescope.Name, succeeded: false, solution: null, result);
                return (false, double.NaN, double.NaN);
            }

            _logger.LogInformation(
                "Plate solve: solved at ({SolvedRA}, {SolvedDec}), mount was at ({MountRA}, {MountDec}), offset=({DeltaRA:F4}h, {DeltaDec:F2}°).",
                Astrometry.CoordinateUtils.HoursToHMS(wcs.CenterRA), Astrometry.CoordinateUtils.DegreesToDMS(wcs.CenterDec),
                Astrometry.CoordinateUtils.HoursToHMS(mountRa), Astrometry.CoordinateUtils.DegreesToDMS(mountDec),
                wcs.CenterRA - mountRa, wcs.CenterDec - mountDec);

            // Sync mount to solved J2000 coordinates. A mount that does not take it stays where it believes it is, which a caller hears as a failed attempt.
            if (!await CatchAsync(
                    ct => ResilientInvokeAsync(mount.Driver, c => mount.Driver.SyncRaDecJ2000Async(wcs.CenterRA, wcs.CenterDec, c), ResilientCallOptions.AbsoluteMove, ct),
                    cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                _logger.LogWarning("Plate solve: the mount did not take the sync to the solved position.");
                RecordPlateSolve(context, telescope.Name, succeeded: true, solution: wcs, result);
                return (false, double.NaN, double.NaN);
            }

            _logger.LogInformation("Plate solve: mount synced to solved position.");
            NoteMountSyncedBySolve();
            RecordPlateSolve(context, telescope.Name, succeeded: true, solution: wcs, result);
            return (true, wcs.CenterRA, wcs.CenterDec);
        }
        finally
        {
            // Restore the caller's Target so the transient mount-pointing stamp
            // does not bleed into subsequent science-frame FITS metadata.
            camDriver.Target = originalTarget;
        }
    }

    /// <summary>
    /// Iterative plate-solve + sync + reslew centering loop.
    /// Converges on the target until the offset is below <paramref name="thresholdArcmin"/>
    /// or <paramref name="maxAttempts"/> is reached.
    /// </summary>
    internal async ValueTask<bool> CenterOnTargetAsync(Target target, int telescopeIndex, double thresholdArcmin = 1.0, int maxAttempts = 5, CancellationToken cancellationToken = default)
    {
        var mount = Setup.Mount;

        // On a mount that cannot goto, centring is the slew-less routine: its correction is an RA move and a Dec wait.
        if (MountPointsWithoutGoto)
        {
            var giveUpAt = await GetMountUtcNowAsync(cancellationToken) + SlewLessCenteringDecWait;
            return await PointWithoutGotoAsync(target, telescopeIndex, thresholdArcmin, giveUpAt, cancellationToken) is SlewLessArrival.Arrived;
        }

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            _currentActivity = $"Centering {target.Name} (attempt {attempt}/{maxAttempts})\u2026";

            var (solved, solvedRa, solvedDec) = await PlateSolveAndSyncCoreAsync(telescopeIndex, TimeSpan.FromSeconds(5), PlateSolveContext.Centering, cancellationToken);
            if (!solved)
            {
                _logger.LogWarning("Centering: plate solve failed on attempt {Attempt}/{Max}", attempt, maxAttempts);
                continue;
            }

            // Compare plate solve result (J2000) directly against target (J2000); no coordinate system mismatch
            var cosDec = Math.Cos(double.DegreesToRadians(target.Dec));
            var deltaRaArcmin = Math.Abs(solvedRa - target.RA) * 15.0 * cosDec * 60.0;
            var deltaDecArcmin = Math.Abs(solvedDec - target.Dec) * 60.0;
            var totalOffsetArcmin = Math.Sqrt(deltaRaArcmin * deltaRaArcmin + deltaDecArcmin * deltaDecArcmin);

            _logger.LogInformation("Centering: offset={Offset:F2}' (RA={DeltaRA:F2}' Dec={DeltaDec:F2}') attempt {Attempt}/{Max}",
                totalOffsetArcmin, deltaRaArcmin, deltaDecArcmin, attempt, maxAttempts);

            if (totalOffsetArcmin <= thresholdArcmin)
            {
                _logger.LogInformation("Centering: converged within {Threshold}' after {Attempt} attempt(s)", thresholdArcmin, attempt);
                // Clear the transient centering/re-slewing status so the live UI falls
                // through to the phase text once centering finishes; otherwise the last
                // "Re-slewing to ..." string lingers on screen through the exposure.
                _currentActivity = null;
                return true;
            }

            // Re-slew to the target (mount model is now corrected by sync). A mount that does not take it, or does not say that it arrived, costs this
            // attempt: the next one solves where it stands.
            _currentActivity = $"Re-slewing to {target.Name}\u2026";
            if (!await CatchAsync(
                    async ValueTask (CancellationToken token) =>
                    {
                        var (postCondition, _) = await ResilientInvokeAsync(
                            mount.Driver,
                            ct => mount.Driver.BeginSlewToTargetAsync(target, Configuration.MinHeightAboveHorizon, ct),
                            ResilientCallOptions.NonIdempotentAction, token).ConfigureAwait(false);
                        if (postCondition is SlewPostCondition.Slewing)
                        {
                            await ResilientInvokeAsync(
                                mount.Driver,
                                ct => mount.Driver.WaitForSlewCompleteAsync(PollDeviceStatesAsync, ct),
                                ResilientCallOptions.IdempotentRead, token).ConfigureAwait(false);
                        }
                    },
                    cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        _logger.LogWarning("Centering: did not converge within {Max} attempts for {Target}", maxAttempts, target.Name);
        // Even on non-convergence, drop the transient status so the UI doesn't keep
        // showing "Re-slewing to ..." into the subsequent exposure.
        _currentActivity = null;
        return false;
    }

    internal async ValueTask<bool> GuiderFocusLoopAsync(TimeSpan timeoutAfter, CancellationToken cancellationToken)
    {
        var mount = Setup.Mount;
        var guider = Setup.Guider;

        var plateSolveTimeout = timeoutAfter > TimeSpan.FromSeconds(5) ? timeoutAfter - TimeSpan.FromSeconds(3) : timeoutAfter;

        Astrometry.PlateSolve.PlateSolveResult result;
        try
        {
            var mountRa = await ResilientInvokeAsync(
                mount.Driver, mount.Driver.GetRightAscensionAsync,
                ResilientCallOptions.IdempotentRead, cancellationToken);
            var mountDec = await ResilientInvokeAsync(
                mount.Driver, mount.Driver.GetDeclinationAsync,
                ResilientCallOptions.IdempotentRead, cancellationToken);
            result = await guider.Driver.PlateSolveGuiderImageAsync(PlateSolver,
                mountRa,
                mountDec,
                plateSolveTimeout,
                10d,
                cancellationToken
            );
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Guider plate-solve failed");
            RecordPlateSolve(PlateSolveContext.GuiderFocus, guider.Device.DisplayName, succeeded: false, solution: null, elapsed: TimeSpan.Zero);
            return false;
        }

        var guiderName = guider.Device.DisplayName;

        if (result.Solution is { } wcs)
        {
            _logger.LogInformation("Guider \"{GuiderName}\" is in focus and camera image plate solve succeeded with ({SolvedRa}, {SolvedDec})",
                guiderName, wcs.CenterRA, wcs.CenterDec);
            RecordPlateSolve(PlateSolveContext.GuiderFocus, guiderName, succeeded: true, solution: wcs, result);
            return true;
        }
        else
        {
            _logger.LogWarning("Failed to plate solve guider \"{GuiderName}\" without a specific reason (probably not enough stars detected)",
                guiderName);
            RecordPlateSolve(PlateSolveContext.GuiderFocus, guiderName, succeeded: false, solution: null, result);
        }

        return false;
    }

    private void RecordPlateSolve(PlateSolveContext context, string otaName, bool succeeded, WCS? solution, Astrometry.PlateSolve.PlateSolveResult result)
    {
        RecordPlateSolve(context, otaName, succeeded, solution, result.Elapsed, result.DetectedStars, result.MatchedStars);
    }

    private void RecordPlateSolve(PlateSolveContext context, string otaName, bool succeeded, WCS? solution, TimeSpan elapsed, int detectedStars = 0, int matchedStars = 0)
    {
        var record = new PlateSolveRecord(
            Timestamp: _timeProvider.GetUtcNow(),
            Context: context,
            OtaName: otaName,
            Succeeded: succeeded,
            Solution: solution,
            Elapsed: elapsed,
            DetectedStars: detectedStars,
            MatchedStars: matchedStars);

        _plateSolveHistory.Enqueue(record);
        PlateSolveCompleted?.Invoke(this, new PlateSolveCompletedEventArgs(record));
    }
}

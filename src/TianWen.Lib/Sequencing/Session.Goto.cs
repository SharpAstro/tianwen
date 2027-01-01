using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Sequencing;

/// <summary>
/// The one place that sends a run's mount out and switches its tracking on: every goto is sent by <see cref="GotoAsync"/>, and <see cref="EnsureMountTracksAsync"/> alone switches the
/// tracking on. Neither does once the mount has ended the run (<see cref="MountEndsTheRun"/>), and both look last thing before they tell the mount: a limit acts
/// once, so nothing would stop a mount that is set going after it, and any wait of a run can be the one it acts in. Held by
/// <c>OnePlaceSetsTheMountGoingTests</c>; <c>docs/plans/mount-safety-limits.md</c>, "One place sets a run's mount going". The timed moves of a mount without goto
/// (<c>Session.SlewLess.cs</c>) come through here only as the observation loop's pointing; centring and the meridian flip start theirs themselves.
/// </summary>
internal partial record Session
{
    /// <summary>How a goto of the run ended.</summary>
    internal enum GotoOutcome
    {
        /// <summary>The mount went there and has stopped slewing.</summary>
        Arrived,

        /// <summary>The target is lower than the run observes, so the mount was not sent.</summary>
        BelowHorizonLimit,

        /// <summary>The mount cannot go there, and was not sent.</summary>
        NotPossible,

        /// <summary>
        /// The mount was sent, and did not come to an end in its time, is not connected any more, or stands somewhere else since its connection was lost on the way.
        /// </summary>
        NotFinished,

        /// <summary>The mount has ended the run (<see cref="Session.MountEndsTheRun"/>): it was not sent, or a limit stopped it on its way.</summary>
        MountEndsTheRun,
    }

    /// <summary>Why nothing is to move the mount any more: it lost its position and nobody restored it, or it reached a limit. Null where neither is so.</summary>
    private string? MountEndsTheRun
        => _positionLostReason ?? (Volatile.Read(ref _limitReached) ? _limitVerdict.Describe() : null);

    /// <summary>
    /// Sends the mount and waits until it stands, with the rig polled all the way, which is what keeps the limits. A mount that a limit stopped stands still like
    /// one that has arrived, so it is looked at again then. What the driver throws is the caller's.
    /// </summary>
    /// <param name="begin">Sends the mount, and says whether it goes.</param>
    /// <param name="leavesTheLimits">
    /// Whether the goto leads away from every limit, so that one that has acted does not hinder it: to the zenith for the sky flats at dawn, where the tracking is
    /// switched off. A lost position hinders that too. (The park at the end of a run is no goto of this kind, and is always commanded.)
    /// </param>
    /// <param name="cancellationToken"></param>
    private async ValueTask<GotoOutcome> GotoAsync(
        Func<CancellationToken, ValueTask<SlewPostCondition>> begin, bool leavesTheLimits, CancellationToken cancellationToken)
    {
        if (IsNotToBeSent())
        {
            return GotoOutcome.MountEndsTheRun;
        }

        var openings = Volatile.Read(ref _mountOpenings);
        var begun = await begin(cancellationToken).ConfigureAwait(false);
        if (begun is not SlewPostCondition.Slewing)
        {
            return begun is SlewPostCondition.TargetBelowHorizonLimit ? GotoOutcome.BelowHorizonLimit : GotoOutcome.NotPossible;
        }

        // Arm the pier-side latch once the slew is under way so even a very short goto that
        // finishes before the first slewing poll is latched when WaitWhileSlewingAsync polls at
        // the landing (#3021). Not on a mount that cannot goto: its motor has turned RA alone, so the tube
        // is on the side it was on, whatever the mount works out from the hour angle.
        if (!MountPointsWithoutGoto)
        {
            _pierSideMayHaveMoved = true;
        }

        var stands = await WaitForSlewAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (stands && Volatile.Read(ref _mountOpenings) != openings)
        {
            stands = await StandsWhereItWasSentAsync(cancellationToken).ConfigureAwait(false);
        }
        return IsNotToBeSent() ? GotoOutcome.MountEndsTheRun
            : stands ? GotoOutcome.Arrived
            : GotoOutcome.NotFinished;

        bool IsNotToBeSent() => leavesTheLimits ? PositionLostEndsRun : MountEndsTheRun is not null;
    }

    /// <summary>
    /// Waits until the mount has stopped slewing, with the rig polled meanwhile. False when it did not in its time, or is not connected. A cancel is thrown
    /// and the mount is sent nothing: the run's end stops a goto, and lets be a park that a safety limit has sent from within this wait.
    /// </summary>
    private ValueTask<bool> WaitForSlewAsync(CancellationToken cancellationToken)
    {
        var mount = Setup.Mount.Driver;
        return ResilientInvokeAsync(
            mount, ct => mount.WaitWhileSlewingAsync(PollDeviceStatesAsync, ct), ResilientCallOptions.IdempotentRead, cancellationToken);
    }

    /// <summary>To <paramref name="target"/>, where it stands no lower than the run observes.</summary>
    internal ValueTask<GotoOutcome> GotoTargetAsync(Target target, CancellationToken cancellationToken)
        => GotoAsync(ct => BeginGotoAsync(target, ct), leavesTheLimits: false, cancellationToken);

    /// <summary>
    /// To <paramref name="target"/> for <paramref name="observation"/>: a goto on a mount that has one, else the slew-less routine, which has arrived by the time
    /// it answers (<see cref="PointForObservationAsync"/>).
    /// </summary>
    internal ValueTask<GotoOutcome> GotoForObservationAsync(ScheduledObservation observation, Target target, CancellationToken cancellationToken)
        => GotoAsync(
            ct => MountPointsWithoutGoto ? PointForObservationAsync(observation, target, ct) : BeginGotoAsync(target, ct),
            leavesTheLimits: false, cancellationToken);

    /// <summary>To the zenith, <paramref name="distMeridian"/> of hour angle west of the meridian (east where negative).</summary>
    /// <param name="distMeridian"></param>
    /// <param name="leavesTheLimits">See <see cref="GotoAsync"/>.</param>
    /// <param name="cancellationToken"></param>
    private ValueTask<GotoOutcome> GotoZenithAsync(TimeSpan distMeridian, bool leavesTheLimits, CancellationToken cancellationToken)
        => GotoAsync(
            ct =>
            {
                NoteMountSentTo(distMeridian.TotalHours, Site?.Latitude ?? double.NaN);
                return BeginGotoAsync((mount, c) => mount.BeginSlewToZenithAsync(distMeridian, c), ct);
            },
            leavesTheLimits, cancellationToken);

    /// <summary>To an hour angle and a declination, in the mount's own epoch.</summary>
    private ValueTask<GotoOutcome> GotoHourAngleDecAsync(double hourAngle, double dec, CancellationToken cancellationToken)
        => GotoAsync(
            ct =>
            {
                NoteMountSentTo(hourAngle, dec);
                return BeginGotoAsync((mount, c) => mount.BeginSlewHourAngleDecAsync(hourAngle, dec, c), ct);
            },
            leavesTheLimits: false, cancellationToken);

    private async ValueTask<SlewPostCondition> BeginGotoAsync(Target target, CancellationToken cancellationToken)
    {
        var mount = Setup.Mount.Driver;
        _mountSentTo = await MountPlaceOfAsync(target.RA, target.Dec, cancellationToken).ConfigureAwait(false);
        var (postCondition, _) = await ResilientInvokeAsync(
            mount, ct => mount.BeginSlewToTargetAsync(target, Configuration.MinHeightAboveHorizon, ct),
            ResilientCallOptions.NonIdempotentAction, cancellationToken).ConfigureAwait(false);
        return postCondition;
    }

    private async ValueTask<SlewPostCondition> BeginGotoAsync(Func<IMountDriver, CancellationToken, ValueTask> begin, CancellationToken cancellationToken)
    {
        var mount = Setup.Mount.Driver;
        await ResilientInvokeAsync(mount, ct => begin(mount, ct), ResilientCallOptions.AbsoluteMove, cancellationToken).ConfigureAwait(false);
        return SlewPostCondition.Slewing;
    }

    /// <summary>
    /// A goto for a stage of the run that cannot go on without it. Null once the mount is there; else, logged, what to tell the person. A mount that goes silent on
    /// the way is waited for as before a target (<see cref="EnsureMountTracksAsync"/>), and sent again.
    /// </summary>
    /// <param name="where">Where to, in the words of a sentence: "the mount did not get to ...".</param>
    /// <param name="goThere">Sends the mount and waits for it.</param>
    /// <param name="cancellationToken"></param>
    private async ValueTask<string?> GotoForStageAsync(
        string where, Func<CancellationToken, ValueTask<GotoOutcome>> goThere, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var outcome = GotoOutcome.NotFinished;
            Exception? failure = null;
            try
            {
                _currentActivity = "Waiting for slew to complete\u2026";
                outcome = await goThere(cancellationToken).ConfigureAwait(false);
                if (outcome is GotoOutcome.Arrived)
                {
                    _currentActivity = null;
                    return null;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                failure = ex;
            }

            _logger.LogError(failure, "Mount {Mount} did not get to {Where} ({Outcome}, attempt {Attempt} of {Max}).",
                Setup.Mount, where, outcome, attempt, MaxSlewAttemptsPerObservation);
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
    /// Null when the mount tracks, set to if it did not; else, logged, what to tell the person: at once, where the mount has ended the run, and it is left as it
    /// stands. A mount that does not answer is asked for as long as the imaging loop goes on without it (<see cref="MaxDeviceSilence"/>): it stops the guiding within
    /// seconds, which brings the run back here, before the next slew. The wait counts from the first ask that failed, as for a guider
    /// (<see cref="EnsureGuidingStoppedAsync"/>): more than that long can pass during one ask (#2958).
    /// </summary>
    internal async ValueTask<string?> EnsureMountTracksAsync(CancellationToken cancellationToken)
    {
        var mount = Setup.Mount.Driver;
        long? failedSince = null;
        var refusals = 0;
        while (true)
        {
            // Each time round: the wait for a silent mount polls the rig, and a limit may act in it.
            if (MountEndsTheRun is { } reason)
            {
                return reason;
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

            var isThere = await PollSignOfLifeAsync(mount, mount.IsTrackingAsync, cancellationToken) is not null && mount.Connected;

            // One reading for both, taken once the whole of the first ask is over, so it has waited exactly nothing.
            var now = _timeProvider.GetTimestamp();
            failedSince ??= now;
            if (isThere)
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
            else if (SilentFor(mount) >= MaxDeviceSilence || _timeProvider.GetElapsedTime(failedSince.Value, now) >= MaxDeviceSilence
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
}

using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Extensions;

namespace TianWen.Lib.Sequencing;

internal partial record Session
{
    // How far the mount's clock was ahead of this computer's when it last answered, and whether it did not answer since.
    private long _mountClockAheadTicks;
    private volatile bool _mountClockSilent;

    /// <summary>
    /// What the mount's clock says, or this computer's where the mount has none. A clock that does not answer is taken to have gone on as it was: it is looked
    /// at many times a minute, all night, and one lost reply must not end the run, nor make the time jump.
    /// </summary>
    internal async ValueTask<DateTime> GetMountUtcNowAsync(CancellationToken cancellationToken)
    {
        try
        {
            var mountNow = await Setup.Mount.Driver.TryGetUTCDateFromMountAsync(cancellationToken);
            var ahead = mountNow is { } answered ? answered - _timeProvider.GetUtcNow().UtcDateTime : TimeSpan.Zero;
            Interlocked.Exchange(ref _mountClockAheadTicks, ahead.Ticks);
            _mountClockSilent = false;
            return mountNow ?? _timeProvider.GetUtcNow().UtcDateTime;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Said once, not on every look at the clock.
            _logger.Log(_mountClockSilent ? LogLevel.Debug : LogLevel.Warning, ex,
                "The mount does not say what time it is, so its clock is reckoned from this computer's: {Message}", ex.Message);
            _mountClockSilent = true;
            return _timeProvider.GetUtcNow().UtcDateTime + TimeSpan.FromTicks(Interlocked.Read(ref _mountClockAheadTicks));
        }
    }

    /// <summary>
    /// A transform for where and when the run is: the mount's own, or, where the mount gives none or does not answer, one for the run's <see cref="Site"/>,
    /// which the mount was given. Null only with no site at all.
    /// </summary>
    private async ValueTask<Transform?> TryGetTransformAsync(CancellationToken cancellationToken)
    {
        var conditions = ResolveSiteConditions();
        try
        {
            if (await Setup.Mount.Driver.TryGetTransformAsync(conditions, cancellationToken) is { } ofMount)
            {
                return ofMount;
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "The mount gives no transform, taking the run's own site: {Message}", ex.Message);
        }

        if (Site is not { } site)
        {
            return null;
        }

        var ofRun = new Transform(_timeProvider)
        {
            SiteElevation = site.Elevation ?? 0,
            SiteLatitude = site.Latitude,
            SiteLongitude = site.Longitude,
            DateTime = await GetMountUtcNowAsync(cancellationToken),
            Refraction = true
        };
        conditions.ApplyTo(ofRun);
        return ofRun;
    }

    /// <summary>
    /// Where the mount points, in J2000; null, logged, when it gives no transform or does not answer. A read of an ASCOM or an Alpaca mount that does not
    /// answer throws, and every caller has a way to go on without the pointing.
    /// </summary>
    private async ValueTask<(double RaJ2000, double DecJ2000)?> ReadPointingJ2000OrNullAsync(CancellationToken cancellationToken)
    {
        var mount = Setup.Mount.Driver;
        try
        {
            return await ResilientInvokeAsync(mount, ct => mount.GetRaDecJ2000Async(ct), ResilientCallOptions.IdempotentRead, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "The pointing of {Mount} could not be read: {Message}", Setup.Mount, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// The mount's hour angle in hours; NaN, logged, when it does not answer. NaN is not "west of the meridian" to any comparison, so a
    /// meridian flip that cannot read it is tried again rather than ending the run.
    /// </summary>
    private async ValueTask<double> ReadHourAngleOrNaNAsync(CancellationToken cancellationToken)
    {
        var mount = Setup.Mount.Driver;
        try
        {
            return await ResilientInvokeAsync(mount, mount.GetHourAngleAsync, ResilientCallOptions.IdempotentRead, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "The hour angle of {Mount} could not be read: {Message}", Setup.Mount, ex.Message);
            return double.NaN;
        }
    }

    /// <summary>
    /// Resolves refraction inputs (site pressure + temperature) for transforms built on the
    /// session hot path: a connected weather device supplies the live values, else the standard
    /// atmosphere (pressure auto-derived from the site's static elevation). These are varying
    /// environmental values, so they are read live here rather than stored. Passed to
    /// <see cref="Devices.IMountDriver.TryGetTransformAsync(SiteConditions, CancellationToken)"/>.
    /// </summary>
    private SiteConditions ResolveSiteConditions()
        => SiteConditions.Resolve(Setup.Weather?.Driver is { Connected: true } weather ? weather : null);

    /// <summary>
    /// The wait for dark. A mount that was left tracking rests from here on, whether there is something to wait for or not: the rough focus starts it again
    /// (<see cref="InitialRoughFocusAsync"/>), once the cameras are cold.
    /// </summary>
    /// <exception cref="SessionFailedException">The mount cannot be stopped and tracked to its limit meanwhile, or it lost its position.</exception>
    internal async ValueTask WaitUntilTenMinutesBeforeAmateurAstroTwilightEndsAsync(CancellationToken cancellationToken)
    {
        // Wait until 10 minutes before the first scheduled observation starts.
        // The schedule already encodes the correct start times computed by the planner
        // using CalculateNightWindow, so we don't need to recompute twilight here.
        if (Observations.Count == 0)
        {
            return;
        }

        var firstStart = Observations[0].Start;
        var waitUntil = firstStart - TimeSpan.FromMinutes(10);
        var utcNow = _timeProvider.GetUtcNow();
        var diff = waitUntil - utcNow;

        _logger.LogInformation("WaitForDark: utcNow={UtcNow}, firstObservationStart={FirstStart}, waitUntil={WaitUntil}, diff={Diff}",
            utcNow, firstStart, waitUntil, diff);

        if (diff > TimeSpan.Zero)
        {
            _logger.LogInformation("Waiting {Diff} until 10 minutes before first observation at {FirstStart}",
                diff, firstStart);
            if (await WaitAtRestAsync(waitUntil.UtcDateTime, _ => ValueTask.FromResult(_timeProvider.GetUtcNow().UtcDateTime), cancellationToken).ConfigureAwait(false) is { } ended)
            {
                throw new SessionFailedException(ended);
            }
        }
        else
        {
            _logger.LogInformation("First observation at {FirstStart} already started or starting soon (diff={Diff})",
                firstStart, diff);
            await RestMountAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Outcome of <see cref="WaitForScheduledStartAsync"/>.
    /// </summary>
    internal enum ScheduledStartOutcome
    {
        /// <summary>The scheduled start (minus lead) was reached normally; proceed with the slew.</summary>
        Proceed,
        /// <summary>The observation is already behind schedule (start in the past); proceeding immediately.</summary>
        StartedLate,
        /// <summary>The lead-adjusted start lies beyond the session end; the observation should be skipped.</summary>
        SessionEnded
    }

    /// <summary>
    /// Waits until <c>observation.Start - lead</c> before returning, so the scheduler's
    /// altitude-optimised slot allocation actually begins slewing at the allocated time
    /// instead of the loop advancing linearly. The lead (<see cref="SessionConfiguration.ScheduledStartLeadTime"/>,
    /// default 3 min) covers slew + centering + guider settle so the first light frame lands near
    /// <see cref="ScheduledObservation.Start"/>.
    /// </summary>
    /// <remarks>
    /// Same-Start / past-Start schedules (hosted API stamping <c>Start = now</c>, legacy callers,
    /// and every existing test) short-circuit at the first branch, so current behaviour is
    /// preserved exactly for those paths. Uses <see cref="GetMountUtcNowAsync"/> -- the same clock
    /// the observation-loop condition uses -- not <c>_timeProvider.GetUtcNow()</c>, so the two never
    /// disagree. The mount rests meanwhile (<see cref="WaitAtRestAsync"/>).
    /// </remarks>
    internal async ValueTask<ScheduledStartOutcome> WaitForScheduledStartAsync(
        ScheduledObservation observation, DateTime sessionEndTime, CancellationToken cancellationToken)
    {
        var lead = Configuration.ScheduledStartLeadTime ?? SessionConfiguration.DefaultScheduledStartLeadTime;
        var startUtc = observation.Start.UtcDateTime;
        var waitUntil = startUtc - lead;
        var now = await GetMountUtcNowAsync(cancellationToken);

        // Start already reached (or in the past): preserves the linear-advance behaviour exactly
        // for same-Start / hosted-API / legacy schedules, which all hit this branch.
        if (now >= waitUntil)
        {
            if (now > startUtc)
            {
                _logger.LogInformation(
                    "Observation {Target} scheduled start {Start:o} is {Late} in the past; proceeding immediately (running behind schedule).",
                    observation.Target, observation.Start, now - startUtc);
                return ScheduledStartOutcome.StartedLate;
            }

            return ScheduledStartOutcome.Proceed;
        }

        // The lead-adjusted start lies beyond the session end -> nothing to image for this slot.
        if (waitUntil >= sessionEndTime)
        {
            _logger.LogWarning(
                "Observation {Target} scheduled start {Start:o} (lead {Lead}) is at or beyond session end {SessionEnd:o}; skipping.",
                observation.Target, observation.Start, lead, sessionEndTime);
            return ScheduledStartOutcome.SessionEnded;
        }

        _logger.LogInformation(
            "Waiting {Wait} until scheduled start {Start:o} (lead {Lead}) of {Target}.",
            waitUntil - now, observation.Start, lead, observation.Target);

        await WaitAtRestAsync(waitUntil, GetMountUtcNowAsync, cancellationToken).ConfigureAwait(false);

        // Pathological overshoot: only reachable with a clock that jumps a whole slot in one chunk.
        var startOfImaging = await GetMountUtcNowAsync(cancellationToken);
        if (startOfImaging > startUtc + observation.Duration)
        {
            _logger.LogWarning(
                "Overslept the scheduled slot of {Target}: woke at {Now:o}, slot ended {SlotEnd:o}; proceeding late.",
                observation.Target, startOfImaging, observation.Start + observation.Duration);
            return ScheduledStartOutcome.StartedLate;
        }

        return ScheduledStartOutcome.Proceed;
    }

    /// <summary>
    /// Waits until <paramref name="until"/> on <paramref name="clock"/> for a sky or a target that cannot be taken yet, with the mount at rest
    /// (<see cref="RestMountAsync"/>) and looked at every minute: what is shown of it stays true, and one that cannot rest keeps its limits. Whoever waits
    /// switches the tracking on again (<see cref="EnsureMountTracksAsync"/>).
    /// </summary>
    /// <returns>Null once the time has come; else what ended the wait, and ends the run (<see cref="MountEndsTheRun"/>).</returns>
    private async ValueTask<string?> WaitAtRestAsync(DateTime until, Func<CancellationToken, ValueTask<DateTime>> clock, CancellationToken cancellationToken)
    {
        await RestMountAsync(cancellationToken).ConfigureAwait(false);
        while (MountEndsTheRun is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = until - await clock(cancellationToken).ConfigureAwait(false);
            if (remaining <= TimeSpan.Zero)
            {
                return null;
            }

            var chunk = remaining < TimeSpan.FromMinutes(1) ? remaining : TimeSpan.FromMinutes(1);
            await _timeProvider.SleepAsync(chunk, cancellationToken).ConfigureAwait(false);
            await PollDeviceStatesAsync(cancellationToken).ConfigureAwait(false);
        }

        return MountEndsTheRun;
    }

    internal async ValueTask<DateTime> SessionEndTimeAsync(DateTime startTime, CancellationToken cancellationToken)
    {
        if (await TryGetTransformAsync(cancellationToken) is not { } transform)
        {
            // Without a site there is no night to plan by.
            throw new SessionFailedException(NoSiteReason);
        }

        // The session runs until the night's morning twilight (when it gets too light). Delegate to
        // the planner's CalculateNightWindow, which falls back through nautical twilight -- and a
        // full 24h window for polar night -- at high-latitude sites where astronomical dark is never
        // reached. This is the same window the schedule was built against, and it means the session
        // no longer throws at a no-astronomical-dark site (e.g. 50N midsummer) the way a bare
        // EventTimes(AstronomicalTwilight) call did.
        transform.DateTime = startTime;
        var (_, astroTwilight) = ObservationScheduler.CalculateNightWindow(transform);
        return astroTwilight.UtcDateTime;
    }


}

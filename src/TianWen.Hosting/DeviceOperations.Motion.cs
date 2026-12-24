using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Hosting.Api;
using TianWen.Hosting.Dto;
using TianWen.Lib.Astrometry.Focus;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging.Planetary;

namespace TianWen.Hosting;

/// <summary>
/// Moving a focuser, a filter wheel or a mount with no session running, the device plane's fourth part (P2 of
/// docs/plans/hardware-in-the-server.md, #929). A move is a job that ends when the device has settled, and cancelling it
/// halts the device; a stop ends the job it stops, so it is the one command a running job does not refuse. What only the
/// device can answer (a goto below the horizon, a pier side it cannot reach) fails the job with the device's reason.
/// </summary>
internal sealed partial class DeviceOperations
{
    internal const string MoveJob = "move";
    internal const string FilterJob = "filter";
    internal const string SlewJob = "slew";
    internal const string ParkJob = "park";
    internal const string UnparkJob = "unpark";
    internal const string HomeJob = "home";
    internal const string NudgeJob = "nudge";
    internal const string RestorePositionJob = "restore-position";

    /// <summary>How often a job asks a moving device whether it has settled.</summary>
    private static readonly TimeSpan SettlePoll = TimeSpan.FromMilliseconds(250);

    /// <summary>The longest a park may take before the job gives it up (a filter wheel's is <see cref="FilterChange.ArrivalTimeout"/>).</summary>
    private static readonly TimeSpan ParkTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Moves the focuser to a position, or by a number of steps from where it is, as a job that ends when it has stopped.
    /// A second move while one runs is refused rather than joined: a move to another position is not the same move.
    /// </summary>
    public async Task<ResponseEnvelope<JobDto>> MoveFocuserAsync(FocuserMoveRequestDto request, CancellationToken cancellationToken)
    {
        if (!TryIdle<IFocuserDriver>(request.DeviceUri, "focuser", out var uri, out var focuser, out var refused))
        {
            return refused.Value.As<JobDto>();
        }
        var name = NameOf(uri);
        int target;
        if (request is { Position: { } position, Steps: null })
        {
            target = position;
        }
        else if (request is { Position: null, Steps: { } steps })
        {
            try
            {
                target = await focuser.ReadStatusAsync(focuser.GetPositionAsync, cancellationToken) + steps;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "{Focuser} was not moved by {Steps} steps: its position could not be read", name, steps);
                return ResponseEnvelope<JobDto>.Fail($"{name} does not say where it is, so it cannot be moved by a number of steps: {ex.Message}");
            }
        }
        else
        {
            return ResponseEnvelope<JobDto>.Fail("A move names a position or a number of steps, one of the two");
        }
        if (!focuser.IsWithinTravel(target))
        {
            return ResponseEnvelope<JobDto>.Fail($"{name} moves {focuser.TravelInWords}");
        }

        return Start(MoveJob, uri, name, $"Moving {name} to {target}", async (step, ct) =>
        {
            try
            {
                await focuser.BeginMoveAsync(target, ct);
                while (await focuser.ReadStatusAsync(focuser.GetIsMovingAsync, ct))
                {
                    await timeProvider.SleepAsync(SettlePoll, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await focuser.BeginHaltAsync(CancellationToken.None);
                throw;
            }
            return $"{name} at {await focuser.ReadStatusAsync(focuser.GetPositionAsync, ct)}";
        });
    }

    /// <summary>Halts the focuser, ending the move job that drives it, if one does.</summary>
    public async Task<ResponseEnvelope<string>> StopFocuserAsync(string deviceUri, CancellationToken cancellationToken)
    {
        if (!TryDriver<IFocuserDriver>(deviceUri, "focuser", out var uri, out var focuser, out var refused))
        {
            return refused.Value.As<string>();
        }

        CancelTheJobOn(uri);
        var name = NameOf(uri);
        try
        {
            await focuser.BeginHaltAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // A focuser that did not take the halt still moves: the operator is told so in words, never by a bare 500.
            logger.LogWarning(ex, "Halting {Focuser} failed", name);
            return ResponseEnvelope<string>.Fail($"{name} did not stop: {ex.Message}");
        }
        return ResponseEnvelope<string>.Ok($"{name}: stopped");
    }

    /// <summary>What a filter change is called in its claim on the wheel and the focuser, and in a capture's refusal.</summary>
    internal const string FilterChangeOwner = "a filter change";

    /// <summary>
    /// Turns the filter wheel to a position, counted from 0, through the one filter change the session makes
    /// (<see cref="FilterChange.ChangeAsync"/>), as a job that ends when the wheel is there and the focuser of the OTA the active
    /// profile puts the wheel on, when one is connected, has moved by the focus offset of the filter arrived at less the one
    /// left. The job claims the wheel and that focuser while it moves them.
    /// <para>While a capture streams through the wheel, a planetary capture's or a Preview live view's (the node's run, whichever
    /// kind, <see cref="INodeStreamingRun"/>, never a UI flag), the change is that capture's
    /// interlude (<see cref="PlanetaryCapture.InterludeAsync"/>): its stream stops, the wheel and the focuser move, and it
    /// streams again at the settings it had, the first frames after dropped; the capture keeps claiming only the camera.
    /// A recording going on refuses it in words (409) and the wheel does not move, rather than one file holding two filters.</para>
    /// </summary>
    public async Task<ResponseEnvelope<JobDto>> ChangeFilterAsync(FilterChangeRequestDto request, CancellationToken cancellationToken)
    {
        if (!TryIdle<IFilterWheelDriver>(request.DeviceUri, "filter wheel", out var uri, out var wheel, out var refused))
        {
            return refused.Value.As<JobDto>();
        }
        var name = NameOf(uri);
        var filters = wheel.Filters;
        var position = request.Position;
        if (position < 0 || position >= filters.Count)
        {
            return ResponseEnvelope<JobDto>.Fail(filters.Count == 0 ? $"{name} names no filters" : $"{name} has positions 0 to {filters.Count - 1}");
        }

        // The focuser the offset moves: the one on the OTA the active profile puts this wheel on, when it is connected, as the
        // session moves only a connected one. It is asked as the wheel was: a run holding it, or a job moving it, refuses.
        FilterFocuser? focuser = null;
        Uri? focuserUri = null;
        if (await ActiveProfileAsync(cancellationToken) is { Data.OTAs: var otas }
            && OtaWithWheel(otas, uri) is { Focuser: { Scheme: not "none" } focusing } ota
            && hub.TryGetConnectedDriver<IFocuserDriver>(focusing, out var focuserDriver))
        {
            if (DeviceOwnershipGate.Evaluate(hub, focusing, DeviceAction.Actuate) is { Allowed: false } held)
            {
                return ResponseEnvelope<JobDto>.Fail($"{name} cannot take its filter's focus offset: {held.Describe()}", 409);
            }
            if (jobs.TryGetRunningOn(focusing, out var moving))
            {
                return Busy(NameOf(focusing), moving).As<JobDto>();
            }
            focuser = FilterFocuser.Direct(focuserDriver, FocusDirection.Of(ota));
            focuserUri = focusing;
        }

        // A capture streaming through the wheel (a planetary capture's or a Preview live view's) has its stream stopped for the
        // change; a recording refuses it now.
        var capture = hosted.CurrentRun is INodeStreamingRun run && run.StreamsThrough(uri) ? run.Capture : null;
        if (capture?.InterludeRefusal(FilterChangeOwner) is { } streaming)
        {
            return ResponseEnvelope<JobDto>.Fail(streaming, 409);
        }

        var filter = FilterChange.NameOf(filters, position);
        Uri[] moved = focuserUri is { } f ? [uri, f] : [uri];
        return Start(FilterJob, uri, name, capture is null ? $"Turning {name} to {filter}" : $"Stopping the planetary capture's stream and turning {name} to {filter}", async (step, ct) =>
        {
            if (!DeviceLeaseSet.TryAcquire(hub, moved, FilterChangeOwner, out var claim, out var verdict))
            {
                throw new InvalidOperationException(verdict.Describe());
            }
            using (claim)
            {
                var outcome = default(FilterChangeOutcome);
                async ValueTask ChangeAsync(CancellationToken token)
                    => outcome = await FilterChange.ChangeAsync(wheel, FilterWheelMotion.Direct(wheel), position, focuser, timeProvider, logger, name, token);

                if (capture is null)
                {
                    await ChangeAsync(ct);
                }
                else if (await capture.InterludeAsync(new PlanetaryInterlude(FilterChangeOwner, ChangeAsync), ct) is { } refusal)
                {
                    throw new InvalidOperationException(refusal);
                }

                var done = outcome.FocuserPosition is { } at
                    ? $"{name} at {filter}; the focuser moved {outcome.FocusOffsetSteps:+0;-0} steps to {at} for its focus offset"
                    : $"{name} at {filter}";
                return capture is null ? done : $"{done}; the planetary capture streams again";
            }
        });
    }

    // The OTA a profile puts a wheel on; none when no OTA names it.
    private static OTAData? OtaWithWheel(System.Collections.Immutable.ImmutableArray<OTAData> otas, Uri wheel)
    {
        foreach (var ota in otas)
        {
            if (ota.FilterWheel is { } named && DeviceUriExtensions.DeviceKeyComparer.Equals(named.DeviceKey, wheel.DeviceKey))
            {
                return ota;
            }
        }
        return null;
    }

    /// <summary>
    /// Slews the mount to a J2000 position through the one goto every host uses (<see cref="MountGoto"/>: a parked mount
    /// refused, the horizon limit, the destination pier side, the tracking rate), as a job that ends when the mount has
    /// landed. A goto to the site's pole goes home instead (<see cref="GoHomeAsync"/>). The
    /// site comes from the active profile, as the GUI's goto takes it from its own; with none there is no goto.
    /// </summary>
    public async Task<ResponseEnvelope<JobDto>> GotoAsync(MountGotoRequestDto request, CancellationToken cancellationToken)
    {
        if (!TryIdle<IMountDriver>(request.DeviceUri, "mount", out var uri, out var mount, out var refused))
        {
            return refused.Value.As<JobDto>();
        }
        var (ra, dec) = (request.RaJ2000, request.DecJ2000);
        if (!(ra >= 0 && ra < 24) || !(dec >= -90 && dec <= 90))
        {
            return ResponseEnvelope<JobDto>.Fail("A goto names a J2000 right ascension from 0 to 24 hours and a declination from -90 to 90 degrees");
        }
        if (await ActiveProfileAsync(cancellationToken) is not { } profile)
        {
            return ResponseEnvelope<JobDto>.Fail("A goto needs the site, which comes from the active profile, and the node has none", 409);
        }

        var name = NameOf(uri);
        var target = request.Name ?? $"RA {ra:F3} h, Dec {dec:F2} deg";
        var minAltitude = request.MinAltitudeDegrees ?? 10;
        return Start(SlewJob, uri, name, $"Slewing to {target}", async (step, ct) =>
        {
            try
            {
                // The pole of the mount's own hemisphere has no right ascension, so a goto there landed on whatever RA the
                // mount chose. The move that means "point at the pole" is going home, where the mount can.
                if (mount.CanFindHome && Math.Abs(dec) >= 90 - MountGoto.PoleToleranceDegrees && MountGoto.IsSitesCelestialPole(dec, await mount.ReadStatusAsync(mount.GetSiteLatitudeAsync, ct)))
                {
                    step.Report($"Going home ({target} is the pole)");
                    await GoHomeAsync(mount, name, target, ct);
                    return $"{name} is at home, pointing at the pole";
                }

                step.Report($"Slewing to {target}");
                var (post, message) = await MountGoto.SlewToJ2000Async(mount, target, ra, dec, request.Index, profile, timeProvider, minAltitude, logger, ct);
                if (post is not SlewPostCondition.Slewing)
                {
                    throw new InvalidOperationException(message);
                }
                step.Report(message);

                var (landed, how) = await MountGoto.AwaitSlewCompletionAsync(mount, target, timeProvider, logger: logger, cancellationToken: ct);
                return landed is MountGoto.SlewCompletion.Reached ? how : throw new InvalidOperationException(how);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await mount.AbortSlewAsync(CancellationToken.None);
                throw;
            }
        });
    }

    /// <summary>Parks the mount, as a job that ends when it reports itself parked.</summary>
    public ResponseEnvelope<JobDto> Park(string deviceUri)
    {
        if (!TryIdle<IMountDriver>(deviceUri, "mount", out var uri, out var mount, out var refused))
        {
            return refused.Value.As<JobDto>();
        }
        var name = NameOf(uri);
        if (!mount.CanPark)
        {
            return ResponseEnvelope<JobDto>.Fail($"{name} cannot park");
        }
        if (mount.PositionLoss is { } lost)
        {
            return ResponseEnvelope<JobDto>.Fail(lost.Refuse(name, "Parking"), 409);
        }

        return Start(ParkJob, uri, name, $"Parking {name}", async (step, ct) =>
        {
            try
            {
                await mount.ParkAsync(ct);
                var deadline = timeProvider.GetUtcNow() + ParkTimeout;
                while (!await mount.ReadStatusAsync(mount.AtParkAsync, ct))
                {
                    if (timeProvider.GetUtcNow() > deadline)
                    {
                        throw new TimeoutException($"{name} did not report itself parked within {ParkTimeout.TotalMinutes:F0} minutes");
                    }
                    await timeProvider.SleepAsync(SettlePoll, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await mount.AbortSlewAsync(CancellationToken.None);
                throw;
            }
            return $"{name} parked";
        });
    }

    /// <summary>Unparks the mount, as a job.</summary>
    public ResponseEnvelope<JobDto> Unpark(string deviceUri)
    {
        if (!TryIdle<IMountDriver>(deviceUri, "mount", out var uri, out var mount, out var refused))
        {
            return refused.Value.As<JobDto>();
        }
        var name = NameOf(uri);
        if (!mount.CanUnpark)
        {
            return ResponseEnvelope<JobDto>.Fail($"{name} cannot unpark");
        }

        return Start(UnparkJob, uri, name, $"Unparking {name}", async (step, ct) =>
        {
            await mount.UnparkAsync(ct);
            return $"{name} unparked";
        });
    }

    /// <summary>Sends the mount to its home position (counterweight down, at the pole), as a job that ends when it reports itself there.</summary>
    public ResponseEnvelope<JobDto> Home(string deviceUri)
    {
        if (!TryIdle<IMountDriver>(deviceUri, "mount", out var uri, out var mount, out var refused))
        {
            return refused.Value.As<JobDto>();
        }
        var name = NameOf(uri);
        if (!mount.CanFindHome)
        {
            return ResponseEnvelope<JobDto>.Fail($"{name} cannot go home by itself");
        }
        if (mount.PositionLoss is { } lost)
        {
            return ResponseEnvelope<JobDto>.Fail(lost.Refuse(name, "Going home"), 409);
        }

        return Start(HomeJob, uri, name, "Going home", async (step, ct) =>
        {
            try
            {
                await GoHomeAsync(mount, name, "home", ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await mount.AbortSlewAsync(CancellationToken.None);
                throw;
            }
            return $"{name} is at home";
        });
    }

    /// <summary>
    /// The one way home, for the Home button and a goto to the pole. A parked mount is refused, never unparked (the
    /// operator unparks). No software horizon limit is asked: home is not an observing position, and near the equator the
    /// pole sits at or under any limit. Home is a rest position, so tracking stops once the mount is there.
    /// </summary>
    private Task GoHomeAsync(IMountDriver mount, string name, string target, CancellationToken ct) => GoHomeAsync(mount, target, logger, ct);

    /// <inheritdoc cref="GoHomeAsync(IMountDriver, string, string, CancellationToken)"/>
    internal static async Task GoHomeAsync(IMountDriver mount, string target, ILogger? logger, CancellationToken ct)
    {
        if (await MountGoto.IsParkedAsync(mount, target, logger, ct) is { } parked)
        {
            throw new InvalidOperationException(parked);
        }
        await mount.FindHomeAsync(ct);
        if (mount.CanSetTracking)
        {
            await mount.SetTrackingAsync(false, ct);
        }
    }

    /// <summary>
    /// Restores the position of a mount that lost it (#1954), as a job: the operator's word for where it is, from the position
    /// it last knew or from home (a sync to a plate solve restores it too). Refused when the position is not lost.
    /// </summary>
    public ResponseEnvelope<JobDto> RestorePosition(MountRestorePositionRequestDto request)
    {
        if (!TryIdle<IMountDriver>(request.DeviceUri, "mount", out var uri, out var mount, out var refused))
        {
            return refused.Value.As<JobDto>();
        }
        var name = NameOf(uri);
        if (mount.PositionLoss is null)
        {
            return ResponseEnvelope<JobDto>.Fail($"{name} has not lost its position", 409);
        }

        var how = request.How;
        return Start(RestorePositionJob, uri, name, $"Restoring the position of {name}", async (step, ct) =>
        {
            await mount.RestorePositionAsync(how, ct);
            return how is MountPositionRestore.AtHome
                ? $"{name} is at home"
                : $"{name} is back at the position it last knew";
        });
    }

    /// <summary>Makes where the mount points now its park position, at once.</summary>
    public async Task<ResponseEnvelope<string>> SetParkAsync(string deviceUri, CancellationToken cancellationToken)
    {
        if (!TryIdle<IMountDriver>(deviceUri, "mount", out var uri, out var mount, out var refused))
        {
            return refused.Value.As<string>();
        }
        var name = NameOf(uri);
        if (!mount.CanSetPark)
        {
            return ResponseEnvelope<string>.Fail($"{name} cannot set its park position");
        }

        try
        {
            await mount.SetParkAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // A driver that says CanSetPark and then fails answers in words, never a bare 500.
            logger.LogWarning(ex, "SetPark failed on {Mount}", name);
            return ResponseEnvelope<string>.Fail($"{name} did not set its park position: {ex.Message}");
        }
        return ResponseEnvelope<string>.Ok($"{name}: park position set to where it points now");
    }

    /// <summary>
    /// Nudges the mount by an angle with one guide-rate pulse (<see cref="MountNudge"/>, the one the GUI's buttons and the
    /// planetary recentre use), as a job that ends when the mount reports the pulse done (P6 part 1). A mount whose guide rate
    /// is unknown cannot have its pulse sized, and the job fails saying so rather than reporting a nudge it never made.
    /// </summary>
    public ResponseEnvelope<JobDto> NudgeMount(MountNudgeRequestDto request)
    {
        if (!TryIdle<IMountDriver>(request.DeviceUri, "mount", out var uri, out var mount, out var refused))
        {
            return refused.Value.As<JobDto>();
        }
        var name = NameOf(uri);
        if (!mount.CanPulseGuide)
        {
            return ResponseEnvelope<JobDto>.Fail($"{name} cannot pulse-guide, so it cannot be nudged");
        }
        if (!(request.Arcsec > 0))
        {
            return ResponseEnvelope<JobDto>.Fail("A nudge names a distance above 0 arcseconds");
        }

        var (direction, arcsec) = (request.Direction, request.Arcsec);
        return Start(NudgeJob, uri, name, $"Nudging {name} {direction} by {arcsec:F0} arcsec", async (step, ct) =>
        {
            if (await MountNudge.PulseArcsecAsync(mount, direction, arcsec, logger: logger, cancellationToken: ct) is not { } pulse)
            {
                throw new InvalidOperationException($"{name} reports no {direction} guide rate, so no pulse could be sized");
            }
            // The pulse runs on after its start returns: the nudge is done when the mount says so, or a generous while after.
            var deadline = timeProvider.GetUtcNow() + pulse + TimeSpan.FromSeconds(5);
            while (await mount.ReadStatusAsync(mount.IsPulseGuidingAsync, ct))
            {
                if (timeProvider.GetUtcNow() > deadline)
                {
                    throw new TimeoutException($"{name} still reports a pulse {pulse.TotalSeconds + 5:F0} s after a {pulse.TotalMilliseconds:F0} ms nudge");
                }
                await timeProvider.SleepAsync(SettlePoll, ct);
            }
            return $"{name} nudged {direction} by {arcsec:F0} arcsec ({pulse.TotalMilliseconds:F0} ms)";
        });
    }

    /// <summary>Switches the mount's tracking on or off, at once; refused while a job is moving the mount.</summary>
    public async Task<ResponseEnvelope<string>> SetTrackingAsync(MountTrackingRequestDto request, CancellationToken cancellationToken)
    {
        if (!TryIdle<IMountDriver>(request.DeviceUri, "mount", out var uri, out var mount, out var refused))
        {
            return refused.Value.As<string>();
        }
        var name = NameOf(uri);
        if (!mount.CanSetTracking)
        {
            return ResponseEnvelope<string>.Fail($"{name} cannot switch its tracking");
        }

        if (request.On && request.Speed is { } speed)
        {
            if (!mount.TrackingSpeeds.Contains(speed))
            {
                return ResponseEnvelope<string>.Fail($"{name} does not track at the {speed} rate");
            }
            await mount.SetTrackingSpeedAsync(speed, cancellationToken);
        }
        await mount.SetTrackingAsync(request.On, cancellationToken);
        return ResponseEnvelope<string>.Ok(request.On
            ? $"{name}: tracking{(request.Speed is { } at ? $" at the {at} rate" : "")}"
            : $"{name}: tracking stopped");
    }

    /// <summary>Stops the mount where it is, ending the goto or park job that drives it, if one does.</summary>
    public async Task<ResponseEnvelope<string>> StopMountAsync(string deviceUri, CancellationToken cancellationToken)
    {
        if (!TryDriver<IMountDriver>(deviceUri, "mount", out var uri, out var mount, out var refused))
        {
            return refused.Value.As<string>();
        }

        CancelTheJobOn(uri);
        await mount.AbortSlewAsync(cancellationToken);
        return ResponseEnvelope<string>.Ok($"{NameOf(uri)}: stopped");
    }

    /// <summary>A stop ends the job it stops: whatever job is moving the device is cancelled, and halts it on its way out.</summary>
    private void CancelTheJobOn(Uri uri)
    {
        if (jobs.TryGetRunningOn(uri, out var job))
        {
            jobs.TryCancel(job.Id, out _);
        }
    }

    /// <summary>
    /// The mount a session-scoped route means (<c>/api/v1/mount/*</c>, from before the device plane): the running
    /// session's, else the active profile's. Null when neither names one.
    /// </summary>
    public async Task<string?> RigMountAsync(CancellationToken cancellationToken)
    {
        if (hosted.CurrentSession is { } session)
        {
            return session.Setup.Mount.Device.DeviceUri.ToString();
        }
        return await ActiveProfileAsync(cancellationToken) is { Data: { Mount: { Scheme: not "none" } mount } } ? mount.ToString() : null;
    }

    /// <summary>
    /// The focuser and filter wheel of the OTA at <paramref name="index"/> that a session-scoped route means
    /// (<c>/api/v1/ota/{index}/*</c>): the running session's, else the active profile's. Null when there is no such OTA.
    /// </summary>
    public async Task<(string? Focuser, string? FilterWheel)?> RigOtaAsync(int index, CancellationToken cancellationToken)
    {
        if (hosted.CurrentSession is { } session)
        {
            return index >= 0 && index < session.Setup.Telescopes.Length && session.Setup.Telescopes[index] is var ota
                ? (ota.Focuser?.Device.DeviceUri.ToString(), ota.FilterWheel?.Device.DeviceUri.ToString())
                : null;
        }
        return await ActiveProfileAsync(cancellationToken) is { Data: { OTAs: var otas } } && index >= 0 && index < otas.Length
            ? (otas[index].Focuser?.ToString(), otas[index].FilterWheel?.ToString())
            : null;
    }

    /// <summary>The node's active profile, read as it is now; null when there is none.</summary>
    private async Task<Profile?> ActiveProfileAsync(CancellationToken cancellationToken)
        => hosted.ActiveProfileId is { } id && await Profile.TryReadDataAsync(external, id, cancellationToken) is { } data
            ? new Profile(id, "active", data)
            : null;
}

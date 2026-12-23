using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Hosting.Api;
using TianWen.Hosting.Dto;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.Focus;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Planetary;

namespace TianWen.Hosting;

/// <summary>
/// A live planetary capture as the node's run (P5 part 5 of docs/plans/hardware-in-the-server.md, #934): the GUI's own
/// capture loop, <see cref="PlanetaryCapture"/>, through the node's camera, and the rolling stack the GUI draws from, run
/// here instead (decision 5: only the master and a live frame cross). A client watches both through <c>/frames</c>
/// (<see cref="FrameSources.PlanetaryLive"/>, <see cref="FrameSources.PlanetaryMaster"/>) and turns the knobs through
/// <c>PUT /api/v1/planetary/controls</c>.
/// </summary>
/// <remarks>
/// <para>The refusals come in the device plane's order: what is asked for first, a run going on, the profile, a job
/// working on the camera, then what the capture itself refuses (the OTA, the camera, and the claim, which names whoever
/// holds it).</para>
/// <para>It ends by itself once no client has watched it for the detach grace (<see cref="NodeRunWatch"/>): a live view
/// nobody sees holds a camera for nobody.</para>
/// </remarks>
internal sealed class NodePlanetary(IDeviceHub hub, NodeJobs jobs, IHostedSession hosted, NodeFrames frames, IExternal external,
    ITimeProvider timeProvider, ILogger<NodePlanetary> logger, TianWen.Lib.Astrometry.PlateSolve.IPlateSolverFactory? solvers = null)
{
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = NodeRuns.HandedToTheNode)]
    public async Task<ResponseEnvelope<PlanetaryStateDto>> StartAsync(PlanetaryRequestDto request, CancellationToken cancellationToken)
    {
        if (Invalid(request.ExposureMs, request.Gain, request.RoiWidth, request.RoiHeight) is { } invalid)
        {
            return ResponseEnvelope<PlanetaryStateDto>.Fail(invalid);
        }
        if (hosted.RunningKind is { } running)
        {
            return ResponseEnvelope<PlanetaryStateDto>.Fail(NodeRuns.AlreadyGoingOn(running), 409);
        }
        if (hosted.ActiveProfileId is not { } profileId || await Profile.TryReadDataAsync(external, profileId, cancellationToken) is not { } data)
        {
            return ResponseEnvelope<PlanetaryStateDto>.Fail("The node has no active profile to capture with", 409);
        }
        if (request.OtaIndex >= 0 && request.OtaIndex < data.OTAs.Length && jobs.TryGetRunningOn(data.OTAs[request.OtaIndex].Camera, out var job))
        {
            return ResponseEnvelope<PlanetaryStateDto>.Fail(NodeJobs.Busy("The camera", job), 409);
        }

        // The run, and the camera it claims as it prepares, are this start's until the node owns them, and go back on every
        // other way out, a throw included. Nulled once handed on, the form CA2000 can follow.
        NodePlanetaryRun? run = new NodePlanetaryRun(frames, timeProvider, logger,
            onFault: failure => NodeRuns.NoteFault(hosted, timeProvider, "The planetary capture", failure));
        try
        {
            var capture = new PlanetaryCaptureRequest(request.OtaIndex, TimeSpan.FromMilliseconds(request.ExposureMs), request.Gain,
                request.RoiWidth, request.RoiHeight, request.BitDepth, request.HighSpeed);
            if (!run.TryPrepare(capture, data, hub, out var refusal))
            {
                return ResponseEnvelope<PlanetaryStateDto>.Fail(refusal, 409);
            }
            run.Configure(request.Recenter ?? new PlanetaryRecenterDto());

            if (!await hosted.TryStartAsync(run, profileId))
            {
                // Another run won the node between the check above and the start: the claim goes back with this one.
                return ResponseEnvelope<PlanetaryStateDto>.Fail(NodeRuns.AlreadyGoingOn(hosted.RunningKind), 409);
            }

            // The node's from here: it disposes the run when the next one replaces it, or as the host stops.
            var started = run;
            run = null;
            logger.LogInformation("Planetary capture with {Camera} at {Exposure} ms", started.State.Camera, request.ExposureMs);
            return ResponseEnvelope<PlanetaryStateDto>.Accepted(started.State);
        }
        finally
        {
            if (run is not null)
            {
                await run.DisposeAsync();
            }
        }
    }

    /// <summary>The planetary capture going on, or the last one to end until the node's next run replaces it.</summary>
    public ResponseEnvelope<PlanetaryStateDto> State()
        => hosted.CurrentRun is NodePlanetaryRun run
            ? ResponseEnvelope<PlanetaryStateDto>.Ok(run.State)
            : ResponseEnvelope<PlanetaryStateDto>.NotFound("The node has run no planetary capture since its last run");

    /// <summary>Stages a change to the capture going on, which it takes after its next frame.</summary>
    public ResponseEnvelope<PlanetaryStateDto> Controls(PlanetaryControlsDto controls)
    {
        if ((controls.RoiWidth is null) != (controls.RoiHeight is null))
        {
            return ResponseEnvelope<PlanetaryStateDto>.Fail("A readout window is resized by its width and its height together");
        }
        if (Invalid(controls.ExposureMs ?? 1, controls.Gain, controls.RoiWidth ?? 1, controls.RoiHeight ?? 1) is { } invalid)
        {
            return ResponseEnvelope<PlanetaryStateDto>.Fail(invalid);
        }
        if (hosted.CurrentRun is not NodePlanetaryRun { IsRunning: true } run)
        {
            return ResponseEnvelope<PlanetaryStateDto>.NotFound("No planetary capture is running");
        }
        // A step's settings hold for its whole file; a pan and the recenter move no setting a file records.
        if (run.IsSequencing && controls is { ExposureMs: not null } or { Gain: not null } or { BitDepth: not null } or { HighSpeed: not null }
            or { RoiWidth: not null })
        {
            return ResponseEnvelope<PlanetaryStateDto>.Fail(SequenceSetsTheStream, 409);
        }

        run.Apply(controls);
        return ResponseEnvelope<PlanetaryStateDto>.Ok(run.State);
    }

    /// <summary>What a control that would change a sequence's stream is told.</summary>
    internal const string SequenceSetsTheStream = "A sequence is running: each step sets the exposure, gain, depth and window it records at. "
        + "Pan and recenter as it runs, or stop the sequence first";

    /// <summary>What a sequence's claim on the filter wheel and the focuser is called, which a refusal names.</summary>
    internal const string SequenceOwner = "a planetary sequence";

    /// <summary>
    /// Starts a mono filter-wheel sequence on the capture going on (#1340, <see cref="PlanetarySequenceRunner"/>): each step's filter
    /// turned in by the one filter change, its exposure, gain and depth set as the stream starts again, and one file recorded per
    /// step, all of a run in one folder, named for the planet the mount points at and the step's filter. It claims the OTA's
    /// wheel and connected focuser until it ends; the capture goes on streaming after it.
    /// </summary>
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The claim is the sequence's, given back as it ends")]
    public async Task<ResponseEnvelope<PlanetaryStateDto>> SequenceAsync(PlanetarySequenceRequestDto request, CancellationToken cancellationToken)
    {
        var steps = System.Collections.Immutable.ImmutableArray.CreateBuilder<PlanetarySequenceStep>(request.Steps.Length);
        for (var i = 0; i < request.Steps.Length; i++)
        {
            if (!request.Steps[i].TryToStep(out var step, out var why))
            {
                return ResponseEnvelope<PlanetaryStateDto>.Fail($"Step {i + 1} {why}");
            }
            steps.Add(step);
        }
        if (!double.IsFinite(request.PauseSeconds))
        {
            return ResponseEnvelope<PlanetaryStateDto>.Fail("A pause between sets needs a finite length");
        }
        var sequence = new PlanetarySequence(steps.MoveToImmutable(), request.Sets, TimeSpan.FromSeconds(request.PauseSeconds), request.UntilUtc);

        if (hosted.CurrentRun is not NodePlanetaryRun { IsRunning: true } run)
        {
            return ResponseEnvelope<PlanetaryStateDto>.NotFound("No planetary capture is running to take a sequence");
        }
        if (run.IsSequencing)
        {
            return ResponseEnvelope<PlanetaryStateDto>.Fail("A sequence is already running on the planetary capture", 409);
        }
        if (hosted.ActiveProfileId is not { } profileId || await Profile.TryReadDataAsync(external, profileId, cancellationToken) is not { } data
            || run.OtaIndex >= data.OTAs.Length)
        {
            return ResponseEnvelope<PlanetaryStateDto>.Fail("The node has no active profile naming the capture's telescope", 409);
        }

        // The OTA's wheel and focuser, each only when connected, as a filter change takes them.
        var ota = data.OTAs[run.OtaIndex];
        IFilterWheelDriver? wheel = null;
        Uri? wheelUri = null;
        if (ota.FilterWheel is { Scheme: not "none" } named && hub.TryGetConnectedDriver<IFilterWheelDriver>(named, out var wheelDriver))
        {
            (wheel, wheelUri) = (wheelDriver, named);
        }
        if (sequence.Invalid(wheel?.Filters) is { } invalid)
        {
            return ResponseEnvelope<PlanetaryStateDto>.Fail(ota.FilterWheel is { Scheme: not "none" } && wheel is null
                ? $"{invalid}: its wheel is not connected"
                : invalid);
        }
        FilterFocuser? focuser = null;
        Uri? focuserUri = null;
        if (wheel is not null && ota.Focuser is { Scheme: not "none" } focusing && hub.TryGetConnectedDriver<IFocuserDriver>(focusing, out var focuserDriver))
        {
            (focuser, focuserUri) = (FilterFocuser.Direct(focuserDriver, FocusDirection.Of(ota)), focusing);
        }

        // The wheel and the focuser are the sequence's until it ends: a job moving one, or a run holding it, refuses it now.
        Uri[] claimed = [.. new[] { wheelUri, focuserUri }.OfType<Uri>()];
        foreach (var device in claimed)
        {
            if (jobs.TryGetRunningOn(device, out var job))
            {
                return ResponseEnvelope<PlanetaryStateDto>.Fail($"The sequence needs it, but {NodeJobs.Busy(hub.TryGetDeviceFromUri(device, out var busyDevice) ? busyDevice.DisplayName : device.ToString(), job)}", 409);
            }
        }
        DeviceLeaseSet? claim = null;
        if (claimed.Length > 0 && !DeviceLeaseSet.TryAcquire(hub, claimed, SequenceOwner, out claim, out var verdict))
        {
            return ResponseEnvelope<PlanetaryStateDto>.Fail($"The sequence cannot have its devices: {verdict.Describe()}", 409);
        }

        // Named for the planet the mount points at as it starts, and kept in the folder of the day it starts.
        var started = timeProvider.GetUtcNow();
        var (planet, _) = await run.IdentifyAsync(hub, logger, started, cancellationToken);
        string PathFor(string? filter, DateTimeOffset utcNow)
            => PlanetaryCapture.RecordingPath(external, run.OtaIndex, utcNow, planet, filter, folderDate: started);

        if (!run.TryStartSequence(sequence, wheel, focuser, claim, PathFor, out var refusal))
        {
            claim?.Dispose();
            return ResponseEnvelope<PlanetaryStateDto>.Fail(refusal, 409);
        }
        logger.LogInformation("Planetary sequence: {Sets} sets of {Steps} steps on {Camera}", sequence.Sets, sequence.Steps.Length, run.State.Camera);
        return ResponseEnvelope<PlanetaryStateDto>.Accepted(run.State);
    }

    /// <summary>Stops the sequence going on, and answers once it has: the step's recording ends with the frames it has.</summary>
    public async Task<ResponseEnvelope<PlanetaryStateDto>> StopSequenceAsync(CancellationToken cancellationToken)
    {
        if (hosted.CurrentRun is not NodePlanetaryRun run || !run.IsSequencing)
        {
            return ResponseEnvelope<PlanetaryStateDto>.NotFound("No sequence is running");
        }
        await run.StopSequenceAsync(cancellationToken);
        return ResponseEnvelope<PlanetaryStateDto>.Ok(run.State);
    }

    /// <summary>Ends the planetary capture going on, and answers once it has: a capture drains within a frame or two.</summary>
    public async Task<ResponseEnvelope<PlanetaryStateDto>> StopAsync(CancellationToken cancellationToken)
    {
        // Only a planetary capture: a stop meant for one must never abort a run that replaced it.
        if (hosted.CurrentRun is not NodePlanetaryRun { IsRunning: true } run || hosted.TryAbort(run) is not { } ended)
        {
            return ResponseEnvelope<PlanetaryStateDto>.NotFound("No planetary capture is running");
        }

        await ended.WaitAsync(cancellationToken);
        return ResponseEnvelope<PlanetaryStateDto>.Ok(run.State);
    }

    /// <summary>
    /// Starts recording the capture going on to a SER file under the node's image folder
    /// (<see cref="PlanetaryCapture.RecordingPath"/>), named for the planet the profile's mount points at and the filter in the
    /// OTA's wheel, its header naming the camera and the telescope (#1179); it finishes its duration whether or not anyone watches.
    /// </summary>
    public async Task<ResponseEnvelope<PlanetaryStateDto>> RecordAsync(PlanetaryRecordRequestDto request, CancellationToken cancellationToken)
    {
        if (!double.IsFinite(request.DurationSeconds) || request.DurationSeconds <= 0)
        {
            return ResponseEnvelope<PlanetaryStateDto>.Fail("A recording needs a positive duration");
        }
        if (hosted.CurrentRun is not NodePlanetaryRun { IsRunning: true } run)
        {
            return ResponseEnvelope<PlanetaryStateDto>.NotFound("No planetary capture is running to record");
        }
        if (run.IsSequencing)
        {
            return ResponseEnvelope<PlanetaryStateDto>.Fail("A sequence is running: it records each of its steps itself", 409);
        }

        var now = timeProvider.GetUtcNow();
        var (planet, filter) = await run.IdentifyAsync(hub, logger, now, cancellationToken);
        var path = PlanetaryCapture.RecordingPath(external, run.OtaIndex, now, planet, filter);
        if (!run.TryStartRecording(path, TimeSpan.FromSeconds(request.DurationSeconds), out var refusal))
        {
            return ResponseEnvelope<PlanetaryStateDto>.Fail(refusal, 409);
        }
        return ResponseEnvelope<PlanetaryStateDto>.Ok(run.State);
    }

    /// <summary>What a full-frame still's job is called.</summary>
    internal const string FullFrameJob = "planetary full frame";

    /// <summary>What a reframe's job is called.</summary>
    internal const string ReframeJob = "planetary reframe";

    /// <summary>
    /// Takes one full-sensor still on the capture going on (#1033), as a job: the stream stopped for it and started again at its
    /// window, and the still served as <see cref="FrameSources.PlanetaryFullFrame"/>. A recording going on refuses it in words.
    /// </summary>
    public ResponseEnvelope<JobDto> TakeFullFrame()
    {
        if (hosted.CurrentRun is not NodePlanetaryRun { IsRunning: true } run)
        {
            return ResponseEnvelope<JobDto>.NotFound("No planetary capture is running to take a full frame of");
        }
        if (run.Capture.InterludeRefusal(PlanetaryCapture.FullFrameOwner) is { } refusal)
        {
            return ResponseEnvelope<JobDto>.Fail(refusal, 409);
        }
        return ResponseEnvelope<JobDto>.Accepted(jobs.StartOrJoin(FullFrameJob, async (step, ct) =>
        {
            step.Report("Stopping the stream for a full-sensor frame");
            var (frame, refused) = await run.Capture.TakeFullFrameAsync(ct);
            if (frame is null)
            {
                throw new InvalidOperationException(refused ?? "The camera gave no full frame");
            }
            var (width, height) = (frame.Width, frame.Height);
            frames.Publish(FrameSources.PlanetaryFullFrame, frame);
            return $"A full frame of {width}x{height}; the stream is back at its window";
        }));
    }

    /// <summary>
    /// Moves the capture's window to the one asked for (#1033), as a job: a pan of the running window at the same size, else the
    /// stream started again at the new size with the window placed there.
    /// </summary>
    public ResponseEnvelope<JobDto> Reframe(PlanetaryReframeRequestDto request)
    {
        if (request.Width < 1 || request.Height < 1 || request.X < 0 || request.Y < 0)
        {
            return ResponseEnvelope<JobDto>.Fail("A window is at least one pixel each way, from a corner on the sensor");
        }
        if (hosted.CurrentRun is not NodePlanetaryRun { IsRunning: true } run)
        {
            return ResponseEnvelope<JobDto>.NotFound("No planetary capture is running to reframe");
        }
        if (run.IsSequencing)
        {
            return ResponseEnvelope<JobDto>.Fail(SequenceSetsTheStream, 409);
        }
        if (run.Capture.InterludeRefusal(PlanetaryCapture.ReframeOwner) is { } refusal)
        {
            return ResponseEnvelope<JobDto>.Fail(refusal, 409);
        }
        var target = new RoiRect(request.X, request.Y, request.Width, request.Height);
        return ResponseEnvelope<JobDto>.Accepted(jobs.StartOrJoin(ReframeJob, async (step, ct) =>
        {
            step.Report($"Moving the window to {target.Width}x{target.Height} at ({target.X}, {target.Y})");
            if (await run.Capture.ReframeAsync(target, ct) is { } refused)
            {
                throw new InvalidOperationException(refused);
            }
            return $"The window is {target.Width}x{target.Height} at ({target.X}, {target.Y})";
        }));
    }

    /// <summary>What a find's job is called.</summary>
    internal const string FindJob = "planetary find";

    /// <summary>What a find's go is called, which its claim on the mount names.</summary>
    internal const string FindGoOwner = "a planetary find";

    /// <summary>
    /// Finds where the mount really points (#1684), as a job: one full-sensor still at the request's exposure (a star field wants
    /// seconds), solved BLIND through the solver factory, so the blind solve of last resort
    /// answers where nothing local can; the still is served as planetary/fullframe and the result is the capture's state's.
    /// It moves nothing: the sync and the goto wait for the operator (<see cref="FindGoAsync"/>), and a focal length off the profile's
    /// is OFFERED, never written.
    /// </summary>
    public async Task<ResponseEnvelope<JobDto>> FindAsync(PlanetaryFindRequestDto request, CancellationToken cancellationToken)
    {
        if (!double.IsFinite(request.ExposureSeconds) || request.ExposureSeconds <= 0)
        {
            return ResponseEnvelope<JobDto>.Fail("A find needs a positive exposure");
        }
        if (hosted.CurrentRun is not NodePlanetaryRun { IsRunning: true } run)
        {
            return ResponseEnvelope<JobDto>.NotFound("No planetary capture is running to find the planet with");
        }
        if (solvers is null)
        {
            return ResponseEnvelope<JobDto>.Fail("The node has no plate solver", 409);
        }
        if (run.Capture.InterludeRefusal(PlanetaryCapture.FullFrameOwner) is { } refusal)
        {
            return ResponseEnvelope<JobDto>.Fail(refusal, 409);
        }
        if (hosted.ActiveProfileId is not { } profileId || await Profile.TryReadDataAsync(external, profileId, cancellationToken) is not { } data
            || run.OtaIndex >= data.OTAs.Length)
        {
            return ResponseEnvelope<JobDto>.Fail("The node has no active profile naming the capture's telescope", 409);
        }
        var profile = new Profile(profileId, "", data);
        var ota = data.OTAs[run.OtaIndex];
        var exposure = TimeSpan.FromSeconds(request.ExposureSeconds);

        return ResponseEnvelope<JobDto>.Accepted(jobs.StartOrJoin(FindJob, async (step, ct) =>
        {
            // Where the mount believes it points: the baseline its error is measured from, never a hint. A read only, and a mount that does not answer it
            // costs the baseline and not the find.
            var (believedRa, believedDec) = (double.NaN, double.NaN);
            if (data.Mount is { Scheme: not "none" } mountUri && hub.TryGetConnectedDriver<IMountDriver>(mountUri, out var mount)
                && TransformFactory.FromProfile(profile, timeProvider, out _) is { } transform)
            {
                try
                {
                    if (await mount.ReadStatusAsync(token => mount.GetRaDecJ2000Async(transform, updateTime: false, token), ct) is { } believed)
                    {
                        (believedRa, believedDec) = believed;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "{Mount} does not say where it points, so the find measures no error of it", mount.Name);
                }
            }

            step.Report($"Taking a {exposure.TotalSeconds:0.#} s full frame");
            var (still, refused) = await run.Capture.TakeFullFrameAsync(exposure, ct);
            if (still is null)
            {
                throw new InvalidOperationException(refused ?? "The camera gave no full frame");
            }
            var (width, height) = (still.Width, still.Height);
            var pixelUm = ota.CameraPixelSizeUm ?? still.ImageMeta.PixelSizeX;

            // Blind (the owner: "we have to blind solve it first"): neither the mount's position nor the profile's scale is handed
            // to the solver. On 2026-10-07 the mount was 8.7 degrees off and the profile's focal length 35 % long, both past any
            // search a hint would bound; what the mount said is only the baseline its error is measured from.
            step.Report("Solving the frame blind");
            TianWen.Lib.Astrometry.PlateSolve.PlateSolveResult solved;
            try
            {
                solved = await solvers.SolveImageAsync(still, imageDim: null, searchOrigin: null, cancellationToken: ct);
            }
            finally
            {
                frames.Publish(FrameSources.PlanetaryFullFrame, still);
            }
            if (solved.Solution is not { } solution)
            {
                run.Found = null;
                throw new InvalidOperationException("No solver could solve the frame: a longer exposure shows more stars");
            }

            var found = PlanetaryFindResult.From(solution, believedRa, believedDec, pixelUm, ota.FocalLength > 0 ? ota.FocalLength : null,
                request.Planet ?? run.PlanetAtStart, timeProvider.GetUtcNow());
            run.Found = PlanetaryFindDto.From(found, width, height);
            return found.InWords();
        }));
    }

    /// <summary>
    /// Syncs the mount to the last find and goes to the planet (#1684), as a job, the mount claimed while it does: what the operator
    /// confirmed on the find's card. Refused in words with no find, no planet, or a mount a run or a job holds.
    /// </summary>
    public async Task<ResponseEnvelope<JobDto>> FindGoAsync(PlanetaryFindGoRequestDto request, CancellationToken cancellationToken)
    {
        if (hosted.CurrentRun is not NodePlanetaryRun { IsRunning: true, Found: { } found } run)
        {
            return ResponseEnvelope<JobDto>.NotFound("No find to go from: find the planet first");
        }
        var planet = request.Planet ?? found.Planet;
        if (planet is null && !request.SyncOnly)
        {
            return ResponseEnvelope<JobDto>.Fail("Name the planet to go to", 409);
        }
        if (hosted.ActiveProfileId is not { } profileId || await Profile.TryReadDataAsync(external, profileId, cancellationToken) is not { } data
            || data.Mount is not { Scheme: not "none" } mountUri || !hub.TryGetConnectedDriver<IMountDriver>(mountUri, out var mount))
        {
            return ResponseEnvelope<JobDto>.Fail("The profile's mount is not connected", 409);
        }
        if (DeviceOwnershipGate.Evaluate(hub, mountUri, DeviceAction.Actuate) is { Allowed: false } held)
        {
            return ResponseEnvelope<JobDto>.Fail($"The mount cannot be synced: {held.Describe()}", 409);
        }
        if (jobs.TryGetRunningOn(mountUri, out var moving))
        {
            return ResponseEnvelope<JobDto>.Fail(NodeJobs.Busy("The mount", moving), 409);
        }
        var profile = new Profile(profileId, "", data);
        var solution = new TianWen.Lib.Astrometry.WCS(found.RaJ2000, found.DecJ2000);

        return ResponseEnvelope<JobDto>.Accepted(jobs.StartOrJoin(FindGoJob, async (step, ct) =>
        {
            if (!DeviceLeaseSet.TryAcquire(hub, [mountUri], FindGoOwner, out var claim, out var verdict))
            {
                throw new InvalidOperationException(verdict.Describe());
            }
            using (claim)
            {
                var transform = TransformFactory.FromProfile(profile, timeProvider, out var noTransform)
                    ?? throw new InvalidOperationException(noTransform ?? "The profile has no site to sync and slew by");
                step.Report("Syncing the mount to where the frame was solved");
                if (await MountSolveSync.SyncToAsync(mount, transform, solution, logger, ct) is { } failed)
                {
                    throw new InvalidOperationException(failed);
                }
                if (request.SyncOnly || planet is not { } body)
                {
                    run.Found = null;
                    return "Synced; the mount was left where it points";
                }
                if (!TianWen.Lib.Astrometry.VSOP87.VSOP87a.ReduceJ2000(body, timeProvider.GetUtcNow(), out var ra, out var dec, out _))
                {
                    throw new InvalidOperationException($"{body}'s position could not be worked out");
                }
                step.Report($"Slewing to {body}");
                var (post, message) = await MountGoto.SlewToJ2000Async(mount, body.ToString(), ra, dec, body, profile, timeProvider, 10, logger, ct);
                if (post is not SlewPostCondition.Slewing)
                {
                    throw new InvalidOperationException(message);
                }
                var (landed, how) = await MountGoto.AwaitSlewCompletionAsync(mount, body.ToString(), timeProvider, logger: logger, cancellationToken: ct);
                if (landed is not MountGoto.SlewCompletion.Reached)
                {
                    throw new InvalidOperationException(how);
                }
                run.Found = null;
                return $"Synced, and at {body}: {how}";
            }
        }));
    }

    /// <summary>What a find's go is called as a job.</summary>
    internal const string FindGoJob = "planetary find go";

    /// <summary>Ends the recording going on sooner than its duration; the capture goes on.</summary>
    public ResponseEnvelope<PlanetaryStateDto> StopRecording()
    {
        if (hosted.CurrentRun is not NodePlanetaryRun { IsRunning: true } run || run.Capture.Recording is not { IsRecording: true })
        {
            return ResponseEnvelope<PlanetaryStateDto>.NotFound("No recording is being made");
        }
        if (run.IsSequencing)
        {
            return ResponseEnvelope<PlanetaryStateDto>.Fail("The recording is a sequence's step: stop the sequence, which keeps the step's frames", 409);
        }

        run.Capture.StopRecording();
        return ResponseEnvelope<PlanetaryStateDto>.Ok(run.State);
    }

    // What the capture is asked to stream at, checked before anything is touched: the camera would take none of these.
    private static string? Invalid(double exposureMs, short? gain, int roiWidth, int roiHeight)
        => !double.IsFinite(exposureMs) || exposureMs <= 0 ? "A planetary capture needs a positive exposure"
            : gain is < 0 ? "A gain is 0 or more"
            : roiWidth < 1 || roiHeight < 1 ? "A readout window is at least one pixel each way"
            : null;
}

/// <summary>
/// One live planetary capture, as the node runs it: the capture loop, the rolling stack over what it streams, and the
/// frames a client watches. The stack runs on the run's own task, one master at a time, so the stacker has its single
/// writer and nothing reads the capture's stream once the run is done.
/// </summary>
internal sealed class NodePlanetaryRun : INodeStreamingRun
{
    /// <summary>
    /// How often the live frame is shown at most: a display's rate, not the camera's. A client streaming it asks for each
    /// frame (P5 part 5c), so a slower view simply takes fewer, and the copy is into planes the sampler recycles.
    /// </summary>
    internal static readonly TimeSpan LiveFrameInterval = TimeSpan.FromMilliseconds(33);

    private readonly NodeFrames _frames;
    private readonly ITimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly RollingWindowOptions _stackOptions;
    private readonly FrameSampler _live;
    private int _otaIndex;
    private string _camera = "";
    // What a recording is named for (#1179): the profile's mount, the OTA's filter wheel and the site, from the prepare.
    private Uri? _mountUri;
    private Uri? _filterWheelUri;
    private (double Latitude, double Longitude) _site;
    private IDeviceHub? _hub;
    private CatalogIndex? _planet;
    private PlanetaryFindDto? _found;

    /// <summary>The planet the mount pointed at as the capture started, which a find is for unless another is named.</summary>
    internal CatalogIndex? PlanetAtStart => _planet;

    /// <summary>The last find's result, until it is gone to or another replaces it (#1684); one reference, replaced whole.</summary>
    internal PlanetaryFindDto? Found
    {
        get => Volatile.Read(ref _found);
        set => Volatile.Write(ref _found, value);
    }
    private int _roiWidth;
    private int _roiHeight;
    private int _masters;
    private int _stackedFrames;
    private int _ended;

    private readonly Action<string?>? _onFault;

    /// <param name="onFault">Told how the run ended once it has, with the capture's failure, or null when it ended on a stop.</param>
    public NodePlanetaryRun(NodeFrames frames, ITimeProvider timeProvider, ILogger logger, RollingWindowOptions? stackOptions = null,
        Action<string?>? onFault = null)
    {
        _onFault = onFault;
        _frames = frames;
        _timeProvider = timeProvider;
        _logger = logger;
        _stackOptions = stackOptions ?? new RollingWindowOptions();
        _live = new FrameSampler(timeProvider, LiveFrameInterval, nameof(NodePlanetaryRun) + ".Live");
        Capture = new PlanetaryCapture(timeProvider, logger, _stackOptions, onFrame: Show);
    }

    /// <summary>The capture loop, which the tests step frame by frame.</summary>
    public PlanetaryCapture Capture { get; }

    /// <inheritdoc/>
    public Uri? FilterWheel => _filterWheelUri;

    public NodeRunKind Kind => NodeRunKind.Planetary;

    /// <summary>
    /// A live view: nobody watching is a camera held for nobody. Not while it RECORDS (P5 part 5d) or runs a sequence (#1340):
    /// a recording finishes its duration unwatched, a sequence its sets, and the live view left after either has a whole grace
    /// of its own (<see cref="NodeRunWatch"/> starts one when the run becomes interactive again).
    /// </summary>
    public bool EndsUnwatched => Capture.Recording is not { IsRecording: true } && !IsSequencing;

    // The sequence going on, or the last to end; one reference, replaced whole as the next starts.
    private sealed record SequenceRun(PlanetarySequenceRunner Runner, CancellationTokenSource Stop, Task Done);

    private SequenceRun? _sequence;
    private int _sequencing;                       // 0/1: one sequence at a time, taken before one is made
    private CancellationToken _runToken;

    /// <summary>Whether a sequence runs on the capture now.</summary>
    public bool IsSequencing => Volatile.Read(ref _sequencing) != 0;

    /// <summary>
    /// Starts <paramref name="sequence"/> on the capture (<see cref="PlanetarySequenceRunner"/>), its files where
    /// <paramref name="pathFor"/> puts them; <paramref name="claim"/>, on the wheel and the focuser, is given back as it ends. Refused
    /// in words while another runs or the capture does not.
    /// </summary>
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The token source lives with the sequence it stops")]
    public bool TryStartSequence(PlanetarySequence sequence, IFilterWheelDriver? wheel, FilterFocuser? focuser, DeviceLeaseSet? claim,
        Func<string?, DateTimeOffset, string> pathFor, [NotNullWhen(false)] out string? refusal)
    {
        if (!IsRunning || !Capture.IsCapturing)
        {
            refusal = "No planetary capture is streaming to take a sequence";
            return false;
        }
        if (Interlocked.CompareExchange(ref _sequencing, 1, 0) != 0)
        {
            refusal = "A sequence is already running on the planetary capture";
            return false;
        }

        // Linked to the run, so a run that ends stops its sequence. Never disposed: a later stop may still cancel it, and the
        // link it holds goes with the run.
        var stop = CancellationTokenSource.CreateLinkedTokenSource(_runToken);
        var runner = new PlanetarySequenceRunner(Capture, wheel, focuser, _timeProvider, _logger);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _sequence, new SequenceRun(runner, stop, done.Task));
        // Given back once, and before the sequence's progress reads as ended (the runner calls it there): a client that sees
        // Done and changes the filter or starts the next sequence at once is not refused (#2160). The finally below is for an
        // end the runner never reached.
        var givenBack = 0;
        void GiveBack()
        {
            if (Interlocked.Exchange(ref givenBack, 1) == 0)
            {
                claim?.Dispose();
                Volatile.Write(ref _sequencing, 0);
            }
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await runner.RunAsync(sequence, pathFor, GiveBack, stop.Token);
            }
            catch (OperationCanceledException ex) when (stop.IsCancellationRequested)
            {
                _logger.LogInformation(ex, "The planetary sequence was stopped");
            }
            catch (Exception ex)
            {
                // Its progress says why; the capture goes on.
                _logger.LogWarning(ex, "The planetary sequence failed");
            }
            finally
            {
                GiveBack();
                done.TrySetResult();
            }
        }, CancellationToken.None);
        refusal = null;
        return true;
    }

    /// <summary>Stops the sequence going on and waits for it to have ended, its step's file closed.</summary>
    public async Task StopSequenceAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _sequence) is { } sequence)
        {
            await sequence.Stop.CancelAsync();
            await sequence.Done.WaitAsync(cancellationToken);
        }
    }

    /// <summary>The OTA whose camera streams.</summary>
    internal int OtaIndex => _otaIndex;

    // The newest master's window, its first frame in the high half and its last in the low; -1 before any.
    private long _lastWindow = -1;

    /// <summary>The ring indices of the newest master's window, first and last; null before any master. Test seam.</summary>
    internal (int Start, int End)? LastWindow
        => Interlocked.Read(ref _lastWindow) is >= 0 and var packed ? ((int)(packed >> 32), (int)packed) : null;

    /// <summary>
    /// What a recording made at <paramref name="utc"/> is named for (#1179): the body the profile's mount points at
    /// (<see cref="PlanetaryCaptureName.PointedAt"/>) and the filter the OTA's wheel holds in the beam, each null where there is no such
    /// device, it does not answer, or the mount points at no planet. Reads only: the capture claims the camera alone.
    /// </summary>
    public async ValueTask<(CatalogIndex? Planet, string? Filter)> IdentifyAsync(IDeviceHub hub, ILogger logger, DateTimeOffset utc, CancellationToken cancellationToken)
    {
        CatalogIndex? planet = null;
        if (_mountUri is { } mountUri && await hub.ReadMountAsync(mountUri, toJ2000: null, logger, cancellationToken) is { } mount)
        {
            planet = PlanetaryCaptureName.PointedAt(mount.RightAscension, mount.Declination, utc, _site.Latitude, _site.Longitude);
        }
        string? filter = null;
        if (_filterWheelUri is { } wheelUri && await hub.ReadFilterWheelAsync(wheelUri, logger, cancellationToken) is { FilterName: { Length: > 0 } name })
        {
            filter = name;
        }
        return (planet, filter);
    }

    /// <summary>Starts recording what the capture streams (<see cref="PlanetaryCapture.TryStartRecording(string, TimeSpan, out SerRecording?, out string?)"/>).</summary>
    public bool TryStartRecording(string path, TimeSpan duration, [NotNullWhen(false)] out string? refusal)
        => Capture.TryStartRecording(path, duration, out _, out refusal);

    /// <summary>Until its body has ended, whether or not it has begun: the node releases it at once.</summary>
    public bool IsRunning => Volatile.Read(ref _ended) == 0;

    public PlanetaryStateDto State
    {
        get
        {
            var (offsetX, offsetY) = Capture.LastComOffset;
            return new PlanetaryStateDto
            {
                OtaIndex = _otaIndex,
                Camera = _camera,
                RoiWidth = Volatile.Read(ref _roiWidth),
                RoiHeight = Volatile.Read(ref _roiHeight),
                Running = IsRunning,
                FramesReceived = Capture.FramesReceived,
                DroppedFrames = Capture.DroppedFrames,
                FramesPerSecond = JsonNumber.OrNull(Capture.MeasuredFps),
                CurrentFramesPerSecond = Capture.CurrentFps is > 0 and var current ? current : null,
                ExposureMs = Capture.AppliedOptions?.Exposure.TotalMilliseconds,
                Gain = Capture.AppliedOptions?.Gain,
                Planet = _planet,
                Find = Found,
                MountConnected = _mountUri is { } connected && _hub is { } devices && devices.TryGetConnectedDriver<IMountDriver>(connected, out _),
                RoiX = Capture.Window?.X,
                RoiY = Capture.Window?.Y,
                BitDepth = Capture.FrameBitDepth,
                Masters = Volatile.Read(ref _masters),
                StackedFrames = Volatile.Read(ref _stackedFrames),
                OffsetX = JsonNumber.OrNull(offsetX),
                OffsetY = JsonNumber.OrNull(offsetY),
                RecenterActuator = Capture.LastRecenterActuator,
                FailureReason = Capture.FailureReason,
                Recording = Capture.Recording is { } recording ? PlanetaryRecordingDto.From(recording) : null,
                Sequence = Volatile.Read(ref _sequence) is { } sequence ? PlanetarySequenceDto.From(sequence.Runner.Progress) : null,
            };
        }
    }

    /// <summary>Makes the capture ready on the profile's devices, holding the camera from here (<see cref="PlanetaryCapture.TryPrepare"/>).</summary>
    public bool TryPrepare(in PlanetaryCaptureRequest request, ProfileData profile, IDeviceHub hub, [NotNullWhen(false)] out string? refusal)
    {
        if (!Capture.TryPrepare(request, profile, hub, out var roi, out refusal))
        {
            return false;
        }
        _otaIndex = request.OtaIndex;
        _camera = Capture.Camera?.Name ?? "";
        var ota = profile.OTAs[request.OtaIndex];
        _mountUri = profile.Mount is { Scheme: not "none" } mount ? mount : null;
        _filterWheelUri = ota.FilterWheel is { Scheme: not "none" } wheel ? wheel : null;
        _site = (profile.SiteLatitude ?? 0, profile.SiteLongitude ?? 0);
        _hub = hub;
        (_roiWidth, _roiHeight) = roi;
        return true;
    }

    /// <summary>The recenter's settings, given whole.</summary>
    public void Configure(PlanetaryRecenterDto recenter)
        => Capture.ConfigureRecenter(recenter.Auto, recenter.MountJog, recenter.DeadbandPixels, recenter.Gain, recenter.FlipRa, recenter.FlipDec,
            recenter.Roi);

    /// <summary>Stages each control the client gave, for the capture to take after its next frame.</summary>
    public void Apply(PlanetaryControlsDto controls)
    {
        if (controls.ExposureMs is { } exposureMs)
        {
            Capture.SetExposure(TimeSpan.FromMilliseconds(exposureMs));
        }
        if (controls.Gain is { } gain)
        {
            Capture.SetGain(gain);
        }
        if (controls is { RoiWidth: { } width, RoiHeight: { } height })
        {
            Capture.SetRoiSize(width, height);
        }
        if (controls.JogX is not null || controls.JogY is not null)
        {
            Capture.JogRoi(controls.JogX ?? 0, controls.JogY ?? 0);
        }
        if (controls.Recenter is { } recenter)
        {
            Configure(recenter);
        }
        if (controls.BitDepth is { } bitDepth)
        {
            Capture.SetBitDepth(bitDepth);
        }
        if (controls.HighSpeed is { } highSpeed)
        {
            Capture.SetHighSpeed(highSpeed);
        }
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _runToken = cancellationToken;
        try
        {
            if (!Capture.StartPrepared(cancellationToken))
            {
                throw new InvalidOperationException("The planetary capture was not made ready before its run");
            }
            // Where the mount points as the capture starts, for a sequence's light (#1340): a read, never a claim.
            if (_hub is { } hub)
            {
                try
                {
                    _planet = (await IdentifyAsync(hub, _logger, _timeProvider.GetUtcNow(), cancellationToken)).Planet;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Best effort: a mount that does not answer leaves the light to the planet the operator names.
                    _logger.LogInformation(ex, "Could not read where the mount points as the planetary capture started");
                }
            }
            await StackAsync(cancellationToken);
        }
        finally
        {
            // A sequence ends before the capture under it, its step's file closed and its claim on the wheel given back.
            if (Volatile.Read(ref _sequence) is { } sequence)
            {
                await sequence.Stop.CancelAsync();
                await sequence.Done;
            }
            // The stack has stopped reading the stream, so the capture may stop and let it go: the camera and its claim
            // are given back as the body ends.
            await Capture.DisposeAsync();
            Volatile.Write(ref _ended, 1);
            _onFault?.Invoke(Capture.FailureReason);
        }
    }

    /// <summary>Gives the camera back for a run whose body never ran; the body does its own.</summary>
    public ValueTask DisposeAsync() => Capture.DisposeAsync();

    // On the capture loop, with each frame BORROWED: the live frame is a copy at display rate, and the window it came at
    // is what the state reports, a live resize included.
    private void Show(Image frame)
    {
        Volatile.Write(ref _roiWidth, frame.Width);
        Volatile.Write(ref _roiHeight, frame.Height);
        if (_live.TrySample(frame, _timeProvider.GetUtcNow(), out var sample))
        {
            _frames.Publish(FrameSources.PlanetaryLive, sample);
        }
    }

    // The master is published BEFORE it is counted: a state read between the two must never answer Masters = 1 with
    // nothing to fetch (#2531). NodeLiveView.Show follows the same rule (#2000).
    internal void ShowMaster(Image master, int windowStart, int windowEnd, int windowFrames)
    {
        Interlocked.Exchange(ref _lastWindow, ((long)windowStart << 32) | (uint)windowEnd);
        Volatile.Write(ref _stackedFrames, windowFrames);
        _frames.Publish(FrameSources.PlanetaryMaster, master);
        Interlocked.Increment(ref _masters);
    }

    // Stacks the window ending at the newest frame, again and again, until the run is stopped or the capture ends by
    // itself; each master becomes the planetary master. The loop is Lib's, one with the probe that measures it.
    private Task StackAsync(CancellationToken cancellationToken)
    {
        return LiveStackLoop.RunAsync(() => Capture.IsCapturing, () => Capture.Stream, _stackOptions, _timeProvider,
            (master, stacker, _) => ShowMaster(master, stacker.WindowStart, stacker.WindowEnd, stacker.WindowFrameCount),
            // Dropped, and the next stack starts clean, as the GUI's does: the capture goes on.
            ex => _logger.LogWarning(ex, "A planetary stack failed; the next one starts again"),
            cancellationToken);
    }
}

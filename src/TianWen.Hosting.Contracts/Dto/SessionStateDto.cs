using System;
using System.Collections.Immutable;
using System.Linq;
using TianWen.Lib.Sequencing;

namespace TianWen.Hosting.Dto;

/// <summary>
/// JSON-serializable projection of the live session state.
/// Excludes binary data (images) and device handles; those are served via separate endpoints.
/// <para>
/// <b>Never mark a nullable wire property <c>required</c>.</b> <see cref="HostingJsonContext"/>
/// serializes with <c>DefaultIgnoreCondition = WhenWritingNull</c>, so a null field is <i>omitted</i>
/// from the JSON -- while C# <c>required</c> makes System.Text.Json <i>demand</i> the property on read.
/// The two together make the server's own output undeserializable: the moment anything actually reads a
/// response (a mirroring client, a round-trip test) every payload with an unset optional throws
/// "missing required properties". This bit exactly once, on <c>FailureReason</c> of an ordinary healthy
/// session, and stayed invisible for as long as the server only ever wrote. <c>required</c> is right for
/// non-nullable fields (it keeps the projection below honest); optional means optional on the wire too.
/// </para>
/// </summary>
public sealed class SessionStateDto
{
    /// <summary>
    /// The node's clock as it answered (P5b part 3). A camera's <see cref="OtaCameraStateDto.ExposureStart"/> is on that
    /// clock, and a countdown subtracts it from the viewer's own, so a mirror measures how far the two differ and moves
    /// the start by it. Null from a node too old to send it.
    /// </summary>
    public DateTimeOffset? NodeNowUtc { get; init; }

    /// <summary>
    /// The node's run on this session, null when none is going on (P5b part 4): a session's or a flat run's. The phase
    /// cannot say it, since a run goes on through Finalise after its last phase, and nothing else on a mirror's side
    /// sets the live view's running flag.
    /// </summary>
    public NodeRunKind? Run { get; init; }

    /// <summary>
    /// The node's token for every frame source the session's views read, each OTA and the guide camera (P5b part 6):
    /// what a client compares with the frame it holds before it asks for one, so it fetches a frame only once there is
    /// a new one. <c>FRAME-AVAILABLE</c> says the same sooner; this is what makes a missed event cost one poll rather
    /// than a frame never fetched. Null from a node too old to send it, whose client asks every poll as it did.
    /// </summary>
    public FrameAvailableDto[]? Frames { get; init; }

    /// <summary>
    /// The session this state is of, as the node names it for as long as it is the one on show (P5b part 7): what a
    /// client's <see cref="SessionStateCursor"/> names, so the histories of one session are never continued with another's.
    /// Null from a node too old to send histories in part.
    /// </summary>
    public Guid? SessionId { get; init; }

    /// <summary>
    /// Where each history here starts in the session's whole history (P5b part 7): from the client's cursor when it named
    /// this session, else from the start. Null from a node too old to send histories in part, whose histories are whole.
    /// </summary>
    public HistoryFromDto? HistoryFrom { get; init; }

    public required SessionPhase Phase { get; init; }
    public string? CurrentActivity { get; init; }
    /// <summary>
    /// User-facing reason when <see cref="Phase"/> is Failed (which device / what to check), or what is missing of a flat run that is Complete; null otherwise.
    /// </summary>
    public string? FailureReason { get; init; }
    public required int TotalFramesWritten { get; init; }
    public required double TotalExposureTimeSeconds { get; init; }
    public required int CurrentObservationIndex { get; init; }
    public string? ActiveTargetName { get; init; }
    public string? LastFramePath { get; init; }

    public MountStateDto? Mount { get; init; }

    /// <summary>
    /// When the current observation's meridian flip is due, or null when none is pending.
    /// <para>
    /// The <b>instant</b> crosses the wire rather than a remaining duration, for the same reason
    /// <see cref="PendingPromptDto.RaisedUtc"/> does: a duration is only true when it is computed, so it
    /// would be stale by the poll interval on arrival and would visibly stall between polls. The client
    /// subtracts against its own clock.
    /// </para>
    /// <para>
    /// Nullable and NOT <c>required</c>: it is legitimately absent (no flip pending), and it is also what a
    /// node too old to send it produces.
    /// </para>
    /// </summary>
    public DateTimeOffset? MeridianFlipUtc { get; init; }

    /// <summary>
    /// The node's mount safety-limit verdict. Nullable and not required, so a client reading an older node
    /// (or an older client reading this one) sees "no verdict" rather than an undeserializable payload;
    /// the mirror reads null as <see cref="MountLimitVerdict.Clear"/>.
    /// </summary>
    public MountLimitDto? MountLimit { get; init; }

    /// <summary>
    /// The newest entry of the node's notification feed, or null when it has recorded nothing.
    /// <para>
    /// Carried on the polled state rather than left to <c>GET /session/notifications</c> so a client
    /// watching several rigs pays no extra request per rig per tick -- the whole ring is still on its own
    /// endpoint for anything that wants the history. Same reasoning that put
    /// <see cref="PendingPrompt"/> here.
    /// </para>
    /// <para>
    /// This is the one field on the state that outlives <see cref="CurrentActivity"/>: the activity string
    /// is overwritten by every sub-step, so a warning raised between two polls leaves no trace, while the
    /// ring keeps it.
    /// </para>
    /// </summary>
    public NotificationDto? LastNotification { get; init; }

    /// <summary>Mount display label (<see cref="ISessionTelemetry.MountDisplayName"/>). Travels with the
    /// pointing it describes, so a mirror's mount panel reads the same as a local one.</summary>
    public required string MountDisplayName { get; init; }

    public GuiderStateDto? Guider { get; init; }
    public required ImmutableArray<OtaCameraStateDto> Cameras { get; init; }
    public required ImmutableArray<ObservationDto> Observations { get; init; }
    public required ImmutableArray<PhaseTimestampDto> PhaseTimeline { get; init; }

    /// <summary>
    /// The session's outstanding user prompt, or null.
    /// <para>
    /// It rides on the polled state, not only on the <c>PROMPT-REQUESTED</c> push, because polling is
    /// the authoritative channel: a client that attaches after the prompt fired -- or whose socket
    /// dropped while it was open -- would otherwise have no way to learn a prompt is blocking the run,
    /// and no way to answer it.
    /// </para>
    /// </summary>
    public PendingPromptDto? PendingPrompt { get; init; }

    /// <summary>Cooling ramp, all cameras interleaved (each sample carries its <c>CameraIndex</c>).</summary>
    public required ImmutableArray<CoolingSampleDto> CoolingSamples { get; init; }

    /// <summary>Completed auto-focus runs, each with its full V-curve.</summary>
    public required ImmutableArray<FocusRunDto> FocusHistory { get; init; }

    /// <summary>
    /// In-progress V-curve samples, empty when not focusing. Separate from <see cref="FocusHistory"/>
    /// because a run only lands there once it completes -- without this a client watching an autofocus
    /// sees nothing until it finishes.
    /// </summary>
    public required ImmutableArray<FocusSampleDto> ActiveFocusSamples { get; init; }

    /// <summary>
    /// Every frame written this session.
    /// <para>
    /// This is the <b>backfill</b> for <c>FRAME-WRITTEN</c>, which by nature only announces frames
    /// written while the client was listening. A client attaching mid-night would otherwise show an
    /// empty frame list beside a non-zero <see cref="TotalFramesWritten"/>.
    /// </para>
    /// </summary>
    public required ImmutableArray<ExposureLogDto> ExposureLog { get; init; }

    /// <summary>
    /// Projects a session onto the wire. Takes <see cref="ISessionTelemetry"/>, not
    /// <see cref="ISession"/>: this reads observation state only, and typing it at the narrower
    /// interface is what lets the same projection run over a mirrored (remote) session, which in turn
    /// makes a DTO -> mirror -> DTO round-trip testable without a real run.
    /// </summary>
    /// <param name="pendingPrompt">Outstanding prompt, held by the host rather than the session itself
    /// (the session hands it out as an event and then awaits the answer), so the caller supplies it.</param>
    /// <param name="lastNotification">Newest entry of the node's notification ring, which likewise lives on
    /// the host and not on the session -- the session raises events, the host records them.</param>
    /// <param name="nodeNow">The node's clock now (<see cref="NodeNowUtc"/>).</param>
    /// <param name="nodeRun">The node's run on this session (<see cref="Run"/>).</param>
    /// <param name="frames">The node's token for each frame source (<see cref="Frames"/>).</param>
    /// <param name="sessionId">The session's id on the node (<see cref="SessionId"/>); without one every history is sent
    /// whole and no <see cref="HistoryFrom"/> is given, as a node before part 7 did.</param>
    /// <param name="cursor">How far into each history the asking client has got; honoured only when it names
    /// <paramref name="sessionId"/>.</param>
    public static SessionStateDto FromSession(
        ISessionTelemetry session,
        PendingPromptDto? pendingPrompt = null,
        NotificationDto? lastNotification = null,
        DateTimeOffset? nodeNow = null,
        NodeRunKind? nodeRun = null,
        FrameAvailableDto[]? frames = null,
        Guid? sessionId = null,
        SessionStateCursor? cursor = null)
    {
        // The client's cursor, when it is of this session; else every history from its start.
        var from = sessionId is { } id && cursor is { } c && c.SessionId == id ? c : default;

        var displays = session.TelescopeDisplays;
        var coolingSamples = session.CoolingSamples;
        var cameraStates = ImmutableArray.CreateBuilder<OtaCameraStateDto>(session.CameraStates.Length);
        for (var i = 0; i < session.CameraStates.Length; i++)
        {
            cameraStates.Add(OtaCameraStateDto.FromState(i, session.CameraStates[i],
                i < session.LastFrameMetrics.Length ? session.LastFrameMetrics[i] : default,
                // TelescopeDisplays is per-telescope and CameraStates is per-camera, one each, so the
                // indices line up -- but tolerate a short/default array rather than throwing on the
                // wire path (a session polled before its first display build would take the whole
                // response down).
                !displays.IsDefaultOrEmpty && i < displays.Length ? displays[i] : default,
                NewestCoolingFor(coolingSamples, i)));
        }

        var observations = ImmutableArray.CreateBuilder<ObservationDto>();
        if (session.Observations is { } obs)
        {
            for (var i = 0; i < obs.Count; i++)
            {
                observations.Add(ObservationDto.FromScheduled(obs[i]));
            }
        }

        var phases = session.PhaseTimeline;
        var phasesFrom = Skip(phases, from.PhaseTimeline);
        var timeline = ImmutableArray.CreateBuilder<PhaseTimestampDto>(Remaining(phases, phasesFrom));
        for (var i = phasesFrom; i < Length(phases); i++)
        {
            var pt = phases[i];
            timeline.Add(new PhaseTimestampDto { Phase = pt.Phase, StartTime = pt.StartTime });
        }

        var coolingFrom = Skip(coolingSamples, from.CoolingSamples);
        var cooling = ImmutableArray.CreateBuilder<CoolingSampleDto>(Remaining(coolingSamples, coolingFrom));
        for (var i = coolingFrom; i < Length(coolingSamples); i++)
        {
            var cs = coolingSamples[i];
            cooling.Add(new CoolingSampleDto
            {
                Timestamp = cs.Timestamp,
                CameraIndex = cs.CameraIndex,
                TemperatureC = JsonNumber.OrNull(cs.TemperatureC),
                SetpointTemperatureC = JsonNumber.OrNull(cs.SetpointTempC),
                CoolerPowerPercent = JsonNumber.OrNull(cs.CoolerPowerPercent),
            });
        }

        var focusHistory = session.FocusHistory;
        var focusFrom = Skip(focusHistory, from.FocusHistory);
        var focusRuns = ImmutableArray.CreateBuilder<FocusRunDto>(Remaining(focusHistory, focusFrom));
        for (var i = focusFrom; i < Length(focusHistory); i++)
        {
            focusRuns.Add(FocusRunDto.FromRecord(focusHistory[i]));
        }

        var activeSamples = session.ActiveFocusSamples;
        var active = ImmutableArray.CreateBuilder<FocusSampleDto>(activeSamples.IsDefaultOrEmpty ? 0 : activeSamples.Length);
        if (!activeSamples.IsDefaultOrEmpty)
        {
            foreach (var (position, hfd) in activeSamples)
            {
                active.Add(new FocusSampleDto { Position = position, Hfd = JsonNumber.OrNull(hfd) });
            }
        }

        var log = session.ExposureLog;
        var logFrom = Skip(log, from.ExposureLog);
        var exposures = ImmutableArray.CreateBuilder<ExposureLogDto>(Remaining(log, logFrom));
        for (var i = logFrom; i < Length(log); i++)
        {
            var entry = log[i];
            exposures.Add(new ExposureLogDto
            {
                Timestamp = entry.Timestamp,
                TargetName = entry.TargetName,
                FilterName = entry.FilterName,
                ExposureSeconds = entry.Exposure.TotalSeconds,
                FrameNumber = entry.FrameNumber,
                MedianHfd = JsonNumber.OrNull(entry.MedianHfd),
                StarCount = entry.StarCount,
            });
        }

        return new SessionStateDto
        {
            Phase = session.Phase,
            CurrentActivity = session.CurrentActivity,
            FailureReason = session.FailureReason,
            TotalFramesWritten = session.TotalFramesWritten,
            TotalExposureTimeSeconds = session.TotalExposureTime.TotalSeconds,
            CurrentObservationIndex = session.CurrentObservationIndex,
            ActiveTargetName = session.ActiveObservation?.Target.Name,
            LastFramePath = session.LastFramePath,
            Mount = MountStateDto.FromState(session.MountState),
            MeridianFlipUtc = session.MeridianFlipUtc,
            MountLimit = MountLimitDto.FromVerdict(session.MountLimitVerdict),
            LastNotification = lastNotification,
            NodeNowUtc = nodeNow,
            Run = nodeRun,
            Frames = frames,
            MountDisplayName = session.MountDisplayName,
            Guider = GuiderStateDto.FromSession(session, from.GuideSteps, out var guideFrom),
            SessionId = sessionId,
            HistoryFrom = sessionId is null ? null : new HistoryFromDto
            {
                ExposureLog = logFrom,
                FocusHistory = focusFrom,
                CoolingSamples = coolingFrom,
                PhaseTimeline = phasesFrom,
                GuideSteps = guideFrom,
            },
            Cameras = cameraStates.MoveToImmutable(),
            Observations = observations.ToImmutable(),
            PhaseTimeline = timeline.MoveToImmutable(),
            PendingPrompt = pendingPrompt,
            CoolingSamples = cooling.MoveToImmutable(),
            FocusHistory = focusRuns.MoveToImmutable(),
            ActiveFocusSamples = active.MoveToImmutable(),
            ExposureLog = exposures.MoveToImmutable(),
        };
    }

    /// <summary>
    /// Newest cooling sample for a camera, or null. The ramp is append-ordered and interleaves cameras,
    /// so this walks backwards to the first matching index rather than filtering the whole array.
    /// </summary>
    /// <summary>A history's length, a default array's included.</summary>
    private static int Length<T>(ImmutableArray<T> history) => history.IsDefault ? 0 : history.Length;

    /// <summary>
    /// Where to start a history for a client that holds <paramref name="held"/> of it: there, unless it holds more than the
    /// history has, which is not this history, so from the start.
    /// </summary>
    private static int Skip<T>(ImmutableArray<T> history, int held) => held >= 0 && held <= Length(history) ? held : 0;

    private static int Remaining<T>(ImmutableArray<T> history, int from) => Length(history) - from;

    private static CoolingSample? NewestCoolingFor(ImmutableArray<CoolingSample> samples, int cameraIndex)
    {
        if (samples.IsDefaultOrEmpty)
        {
            return null;
        }

        for (var i = samples.Length - 1; i >= 0; i--)
        {
            if (samples[i].CameraIndex == cameraIndex)
            {
                return samples[i];
            }
        }

        return null;
    }
}

public sealed class CoolingSampleDto
{
    public required DateTimeOffset Timestamp { get; init; }
    public required int CameraIndex { get; init; }
    public double? TemperatureC { get; init; }
    public double? SetpointTemperatureC { get; init; }
    public double? CoolerPowerPercent { get; init; }
}

/// <summary>One completed auto-focus run, including the V-curve it fitted.</summary>
public sealed class FocusRunDto
{
    public required DateTimeOffset Timestamp { get; init; }
    public required string OtaName { get; init; }
    public required string FilterName { get; init; }
    public required int BestPosition { get; init; }
    public float? BestHfd { get; init; }
    public required ImmutableArray<FocusSampleDto> Curve { get; init; }

    /// <summary>Hyperbola fit coefficients; NaN when the run recorded no fit.</summary>
    public double? FitA { get; init; }

    /// <inheritdoc cref="FitA"/>
    public double? FitB { get; init; }

    public static FocusRunDto FromRecord(FocusRunRecord record)
    {
        var curve = ImmutableArray.CreateBuilder<FocusSampleDto>(record.Curve.IsDefaultOrEmpty ? 0 : record.Curve.Length);
        if (!record.Curve.IsDefaultOrEmpty)
        {
            foreach (var (position, hfd) in record.Curve)
            {
                curve.Add(new FocusSampleDto { Position = position, Hfd = JsonNumber.OrNull(hfd) });
            }
        }

        return new FocusRunDto
        {
            Timestamp = record.Timestamp,
            OtaName = record.OtaName,
            FilterName = record.FilterName,
            BestPosition = record.BestPosition,
            BestHfd = JsonNumber.OrNull(record.BestHfd),
            Curve = curve.MoveToImmutable(),
            FitA = JsonNumber.OrNull(record.FitA),
            FitB = JsonNumber.OrNull(record.FitB),
        };
    }
}

public sealed class FocusSampleDto
{
    public required int Position { get; init; }
    public float? Hfd { get; init; }
}

public sealed class ExposureLogDto
{
    public required DateTimeOffset Timestamp { get; init; }
    public required string TargetName { get; init; }
    public required string FilterName { get; init; }
    public required double ExposureSeconds { get; init; }
    public required int FrameNumber { get; init; }
    public float? MedianHfd { get; init; }
    public required int StarCount { get; init; }
}

/// <summary>
/// A user prompt the session is blocked on (e.g. "switch on the manual flat panel"), with the labels
/// the node wants shown on the two answers.
/// </summary>
public sealed class PendingPromptDto
{
    public required string Title { get; init; }
    public required string Message { get; init; }
    public required string ContinueLabel { get; init; }
    public required string CancelLabel { get; init; }

    /// <summary>
    /// <c>true</c> when answering requires somebody <b>at the rig</b> (switching on a hand-switched
    /// panel, capping the scope).
    /// <para>
    /// This matters far more remotely than locally, which is why it crosses the wire. A client mirroring
    /// an observatory from somewhere else cannot perform the action, so offering a bare "Continue" invites
    /// the operator to assert a physical fact they cannot see -- the same fabrication as the node
    /// answering by itself, merely performed by a human. A remote UI should warn plainly, and it must not
    /// have to pattern-match the message text to know when. Answering is still permitted: the operator may
    /// be on the phone with someone at the scope, or the panel may be on a smart plug they just toggled.
    /// </para>
    /// </summary>
    public required bool RequiresPhysicalPresence { get; init; }

    /// <summary>
    /// When the node raised this prompt, or <see langword="null"/> from a node too old to send it.
    /// <para>
    /// A prompt holds the run open indefinitely with no timer, so its <i>age</i> is the fact a client
    /// needs -- an unanswered prompt is only visibly a problem once you can see it has been waiting 40
    /// minutes. A client cannot derive this: the moment it first polled says when the client started, not
    /// when the rig stopped.
    /// </para>
    /// <para>
    /// Deliberately not <c>required</c>: it is nullable, and a nullable wire property that is also
    /// required cannot round-trip (the serializer omits it when null, and deserialization then fails on
    /// the missing member).
    /// </para>
    /// </summary>
    public DateTimeOffset? RaisedUtc { get; init; }
}

public sealed class PhaseTimestampDto
{
    public required SessionPhase Phase { get; init; }
    public required DateTimeOffset StartTime { get; init; }
}

public sealed class ObservationDto
{
    public required string TargetName { get; init; }
    public double? TargetRA { get; init; }
    public double? TargetDec { get; init; }
    public required DateTimeOffset Start { get; init; }
    public required double DurationMinutes { get; init; }
    public required bool AcrossMeridian { get; init; }

    /// <summary>
    /// Frames this slot is expected to yield, per OTA -- the denominator for "frame 23/100". Null when
    /// the observation carries no filter plan, which is what a bare target queued through <c>/targets</c>
    /// looks like, and also what a node too old to send this produces.
    /// <para>
    /// An <b>estimate</b>, derived from <see cref="DurationMinutes"/> and the plan's sub-exposures;
    /// clients should present it as approximate, because a run can leave a slot early or overrun it. It
    /// is <b>per OTA</b>, because each OTA works the same plan in parallel -- a client comparing it
    /// against a session-wide frame count has to multiply by the camera count.
    /// </para>
    /// <para>
    /// This used to be summed from the filter plan's frame counts, on the stated grounds that "the plan
    /// is what the imaging loop actually works through". That is not true of a single-filter plan: the
    /// loop only advances on <c>Count</c> when the plan has more than one entry, so it shoots until the
    /// slot's time runs out and the duration is what it works through. The sum reported 1 for every rig
    /// without a filter wheel.
    /// </para>
    /// </summary>
    public int? PlannedFrameCount { get; init; }

    /// <summary>
    /// The rest of the observation as it was scheduled (P5b part 3): the target's catalogue identity, the plan filter by
    /// filter, the gain and offset, and the priority. A mirror used to rebuild the target from its name and guess a
    /// one-filter plan from <see cref="PlannedFrameCount"/>; two filters of 20 s and 30 s came back as one of 26 s.
    /// </summary>
    public ulong? CatalogIndex { get; init; }

    /// <inheritdoc cref="CatalogIndex"/>
    public ImmutableArray<FilterExposureDto> FilterPlan { get; set; } = [];

    /// <inheritdoc cref="CatalogIndex"/>
    public int? Gain { get; init; }

    /// <inheritdoc cref="CatalogIndex"/>
    public int? Offset { get; init; }

    /// <inheritdoc cref="CatalogIndex"/>
    public ObservationPriority Priority { get; set; } = ObservationPriority.Normal;

    public static ObservationDto FromScheduled(ScheduledObservation obs) => new()
    {
        TargetName = obs.Target.Name,
        CatalogIndex = obs.Target.CatalogIndex is { } index ? (ulong)index : null,
        FilterPlan = [.. obs.FilterPlan.Select(fe => new FilterExposureDto
        {
            FilterPosition = fe.FilterPosition,
            SubExposureSeconds = fe.SubExposure.TotalSeconds,
            Count = fe.Count,
        })],
        Gain = obs.Gain,
        Offset = obs.Offset,
        Priority = obs.Priority,
        // A synthesized target (name known, coordinates not) carries NaN.
        TargetRA = JsonNumber.OrNull(obs.Target.RA),
        TargetDec = JsonNumber.OrNull(obs.Target.Dec),
        Start = obs.Start,
        DurationMinutes = obs.Duration.TotalMinutes,
        AcrossMeridian = obs.AcrossMeridian,
        // Null rather than 0 for "no plan", so a client can tell "not stated" from "stated as none" -- the
        // estimate itself comes from the observation, which is where it is defined.
        PlannedFrameCount = obs.PlannedFrameCount is var planned and > 0 ? planned : null,
    };
}

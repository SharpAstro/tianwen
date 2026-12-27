namespace TianWen.Lib.Sequencing;

/// <summary>How much a note asks of the person reading it.</summary>
public enum NotificationSeverity
{
    Info,
    Warning,
    Error
}

/// <summary>
/// What kind of event a note is about, so a consumer (a desktop alert's allowlist, a grouping) keys on this and never on a
/// message's wording. <see cref="None"/> is the default: a note nobody classified, and what an older node's note reads as.
/// Travels on the wire by name; add new values at the end of a group, never rename one.
/// </summary>
public enum NoteKind
{
    None,
    RunStarted,
    Phase,
    SessionComplete,
    SessionAborted,
    SessionFailed,
    FlatsComplete,
    FlatRunCancelled,
    FlatsFailed,
    FlatRunFinished,
    ScoutTransparency,
    ScoutCleared,
    ScoutAdvanced,
    GuideStarLost,
    GuideStarReacquired,
    PlateSolveFailed,
    EnhanceFailed,
    PromptWaiting,
    PromptAnsweredUnattended,
    MountLimit,
    MountLimitCleared,
    /// <summary>The node stopped a run because no client had watched it for the grace period (a node-worded note).</summary>
    RunStoppedUnwatched,
    /// <summary>A run ended on a fault (a node-worded note).</summary>
    RunFaulted,
    /// <summary>The node reconciled the profiles on disk with what it held (a node-worded note).</summary>
    ProfilesReconciled,
    /// <summary>Devices the node was using left USB, alone or with their hub, and came back (a node-worded note, #1745).</summary>
    UsbDeviceDropped,
    /// <summary>Devices the node was using left USB, and not all of them came back (a node-worded note, #1745).</summary>
    UsbDeviceGone,
    /// <summary>A device that <see cref="UsbDeviceGone"/> was said of is back on USB (a node-worded note, #1745).</summary>
    UsbDeviceBack,
    /// <summary>The first search for devices ran out its time, and a start did not wait for the rest (a node-worded note, #2995).</summary>
    DeviceSearchCut,
}

/// <summary>A note about a run, as a person reads it, and the kind of event it is about.</summary>
public readonly record struct SessionNote(NotificationSeverity Severity, string Message, NoteKind Kind = NoteKind.None);

/// <summary>
/// The ONE mapping from a run's events to the notes a person reads, for every host that shows them: the GUI's and the
/// TUI's bootstrappers for a run in-process, and a node's feed for its clients (P5b part 4 of
/// docs/plans/hardware-in-the-server.md). There used to be two, and a remote rig's feed read "Initialising -> WaitingForDark"
/// where the same run in-process read "Waiting for astronomical dark...". Null is "nothing worth a note": healthy outcomes
/// stay quiet, so the feed carries what changes what a person does.
/// </summary>
public static class SessionNotes
{
    /// <summary>A run starting: a session's, or a flat run on its own.</summary>
    public static SessionNote ForRunStart(bool flatRun) => Info(NoteKind.RunStarted, flatRun ? "Flat run started" : "Session started");

    /// <summary>A session run entering <paramref name="phase"/>; the terminal phases are <see cref="ForRunEnd"/>'s, once the
    /// run (its Finalise included) has ended.</summary>
    public static SessionNote? ForPhase(SessionPhase phase) => phase switch
    {
        SessionPhase.Initialising => Info(NoteKind.Phase, "Initialising session…"),
        SessionPhase.WaitingForDark => Info(NoteKind.Phase, "Waiting for astronomical dark…"),
        SessionPhase.Cooling => Info(NoteKind.Phase, "Cooling cameras to setpoint…"),
        SessionPhase.RoughFocus => Info(NoteKind.Phase, "Initial rough focus…"),
        SessionPhase.AutoFocus => Info(NoteKind.Phase, "Auto-focusing…"),
        SessionPhase.CalibratingGuider => Info(NoteKind.Phase, "Calibrating guider…"),
        SessionPhase.Observing => Info(NoteKind.Phase, "Observation loop started"),
        SessionPhase.Finalising => Info(NoteKind.Phase, "Finalising session…"),
        _ => null,
    };

    /// <summary>
    /// A session run that has ended in <paramref name="phase"/>, its failure named in the words it gave. One that was aborted gives some too where it left something
    /// behind that a person has to look after, such as a mount that may track on.
    /// </summary>
    public static SessionNote? ForRunEnd(SessionPhase phase, string? failureReason) => phase switch
    {
        SessionPhase.Complete => Info(NoteKind.SessionComplete, "Session complete"),
        SessionPhase.Aborted => new SessionNote(NotificationSeverity.Warning, failureReason is { Length: > 0 } left ? $"Session aborted. {left}" : "Session aborted", NoteKind.SessionAborted),
        SessionPhase.Failed => new SessionNote(NotificationSeverity.Error, failureReason is { Length: > 0 } why ? $"Session failed: {why}" : "Session failed", NoteKind.SessionFailed),
        _ => null,
    };

    /// <summary>The status line a flat run shows entering <paramref name="phase"/> (a status, not a note).</summary>
    public static string? FlatStatusForPhase(SessionPhase phase) => phase switch
    {
        SessionPhase.Initialising => "Connecting devices…",
        SessionPhase.Cooling => "Cooling cameras to setpoint…",
        SessionPhase.Flats => "Capturing flats…",
        SessionPhase.Finalising => "Finalising flat run…",
        _ => null,
    };

    /// <summary>A flat run that has ended in <paramref name="phase"/>. One that is complete gives a reason too where some of the flats it was asked for are missing.</summary>
    public static SessionNote ForFlatRunEnd(SessionPhase phase, string? failureReason) => phase switch
    {
        SessionPhase.Complete when failureReason is { Length: > 0 } missing => new SessionNote(NotificationSeverity.Warning, $"Some flats are missing. {missing}", NoteKind.FlatsComplete),
        SessionPhase.Complete => Info(NoteKind.FlatsComplete, "Flats complete"),
        SessionPhase.Aborted => new SessionNote(NotificationSeverity.Warning, failureReason is { Length: > 0 } left ? $"Flat run cancelled. {left}" : "Flat run cancelled", NoteKind.FlatRunCancelled),
        SessionPhase.Failed => new SessionNote(NotificationSeverity.Error, failureReason is { Length: > 0 } why ? $"Flats failed: {why}" : "Flats failed", NoteKind.FlatsFailed),
        _ => Info(NoteKind.FlatRunFinished, "Flat run finished"),
    };

    /// <summary>
    /// A scout's verdict (the opaque pause between centring and guiding): quiet when healthy, a note when the field is
    /// thin or obstructed, a warning when the run moves on without the target.
    /// </summary>
    public static SessionNote? ForScout(ScoutCompletedEventArgs e) => (e.Classification, e.Outcome) switch
    {
        (ScoutClassification.Healthy, _) => null,
        (ScoutClassification.Transparency, _) =>
            Info(NoteKind.ScoutTransparency, $"Scout on {e.Target.Name}: low transparency; proceeding, and the recovery loop engages if it persists."),
        (ScoutClassification.Obstruction, ScoutOutcome.Proceed) =>
            Info(NoteKind.ScoutCleared, $"Scout on {e.Target.Name}: the obstruction cleared during the wait; imaging now."),
        (ScoutClassification.Obstruction, ScoutOutcome.Advance) => new SessionNote(NotificationSeverity.Warning,
            $"Scout on {e.Target.Name}: field obstructed (~{string.Join("/", e.StarCountsPerOTA)} stars against the baseline)"
            + (e.EstimatedClearIn is { } c
                ? $", clearing in {c.TotalMinutes:F0} min; advancing to the next target."
                : " with no usable clear time; advancing to the next target."), NoteKind.ScoutAdvanced),
        _ => null,
    };

    /// <summary>The guider losing its star and finding it again; quiet for ordinary state churn.</summary>
    public static SessionNote? ForGuiderTransition(string? oldState, string? newState) => (oldState, newState) switch
    {
        (_, "LostLock") => new SessionNote(NotificationSeverity.Warning, "Guide star lost, guider is re-acquiring.", NoteKind.GuideStarLost),
        ("LostLock", "Guiding" or "Settling") => Info(NoteKind.GuideStarReacquired, "Guide star re-acquired."),
        _ => null,
    };

    private static SessionNote Info(NoteKind kind, string message) => new SessionNote(NotificationSeverity.Info, message, kind);
}

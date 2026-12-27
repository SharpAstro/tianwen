using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using DIR.Lib;
using TianWen.Hosting.Dto;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Guider;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing;
using TianWen.Lib.Sequencing.PolarAlignment;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// Mutable snapshot of a running session, polled each frame by the live session tab.
    /// </summary>
    public class LiveSessionState
    {
        /// <summary>
        /// The session being observed, or null if none. Typed as <see cref="ISessionTelemetry"/> rather
        /// than <see cref="ISession"/> so a session running on a remote node is interchangeable with a
        /// local one here (docs/plans/remote-profile.md P3) -- every consumer on this path only reads.
        /// The two bootstrappers that actually launch a run hold the concrete <see cref="ISession"/>
        /// themselves and assign it here.
        /// </summary>
        public ISessionTelemetry? ActiveSession { get; set; }

        /// <summary>Whether a session is currently running.</summary>
        public bool IsRunning { get; set; }

        /// <summary>
        /// True while any session-like run owns the equipment: a full session
        /// (<see cref="IsRunning"/>) <i>or</i> an out-of-session run that sets
        /// <see cref="ActiveSession"/> without it -- a flat run
        /// deliberately leaves <see cref="IsRunning"/> false so the tab keeps the preview layout.
        /// The single predicate for "is a run holding the hardware", fed to
        /// <see cref="TianWen.Lib.Devices.ProfileSwitchGate.Evaluate"/> by both the GUI and the TUI.
        /// (Polar-align and planetary capture don't set <see cref="ActiveSession"/> at all; they are
        /// caught by the gate's connected-devices check, which is the real backstop.)
        /// <para>
        /// A rig's view always holds its mirror, so holding it is not having a session: a node that serves none
        /// (<see cref="ReportedRun.NoSession"/>) is idle, and its Home card says so as this computer's does (P5b part 9). A
        /// session that has ended is still held on both sides, since both still show how the night went.
        /// </para>
        /// </summary>
        public bool HasActiveRun => IsRunning || ActiveSession is { } session && session.Run is not ReportedRun.NoSession;

        /// <summary>
        /// Which mode the live view is in: <see cref="LiveSessionMode.Preview"/>,
        /// <see cref="LiveSessionMode.Session"/>, or <see cref="LiveSessionMode.PolarAlign"/>.
        /// Mutually exclusive: Session and PolarAlign can't both be active. Drives panel
        /// visibility, polling cadences, and the toolbar button states.
        /// </summary>
        public LiveSessionMode Mode { get; set; } = LiveSessionMode.Preview;

        /// <summary>
        /// Completes once the polar-alignment run this view watches has ENDED on the node, its mount restore (reverse the
        /// axis, park or leave in place) included, and is complete already while none has been started.
        /// </summary>
        public System.Threading.Tasks.Task PolarRunEnded { get; private set; } = System.Threading.Tasks.Task.CompletedTask;

        /// <summary>
        /// Called by the polar watcher's starter before anything of the run can fail: the returned source MUST then be
        /// completed on every path the watching can end by. Continuations run asynchronously, so completing it from inside
        /// the watcher's own <c>finally</c> never runs a waiter inline there.
        /// </summary>
        internal System.Threading.Tasks.TaskCompletionSource BeginPolarRun()
        {
            var ended = NewRunEnded();
            PolarRunEnded = ended.Task;
            return ended;
        }

        private static System.Threading.Tasks.TaskCompletionSource NewRunEnded()
            => new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Cancels a run's source that the run itself may be disposing on its way out. The flat and polar
        /// runs clear their field and THEN dispose the source, so a canceller on another thread can hold a
        /// source that is gone by the time it cancels, and <see cref="CancellationTokenSource.Cancel()"/>
        /// throws on a disposed one. A disposed source means that run has already ended, which is all the
        /// cancel was for, so it is not an error.
        /// </summary>
        internal static void CancelRun(CancellationTokenSource? source)
        {
            if (source is null)
            {
                return;
            }

            try
            {
                source.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The run ended and disposed its source between the caller's read and this cancel.
            }
        }



        // --- Cached from ISession (cheap volatile reads, polled each frame) ---

        /// <summary>Current session phase.</summary>
        public SessionPhase Phase { get; set; }

        /// <summary>
        /// Whether the node running the session on show is answering (P5b part 6): always for this computer's own, and a
        /// rig's word from its mirror. The Live Session and Guider tabs say so when it is not, since all they show is then
        /// the last thing the node said. A record struct wider than a pointer, so written and read under the poll's
        /// thread only (<see cref="PollSession"/>, on the render loop).
        /// </summary>
        public NodeContact Contact { get; set; }

        /// <summary>Total FITS frames written so far.</summary>
        public int TotalFramesWritten { get; set; }

        /// <summary>Total accumulated exposure time.</summary>
        public TimeSpan TotalExposureTime { get; set; }

        /// <summary>Current observation index (-1 = not started).</summary>
        public int CurrentObservationIndex { get; set; } = -1;

        /// <summary>
        /// How many observations the run is working through, so <see cref="CurrentObservationIndex"/> can be
        /// presented as "2 of 3". Zero when the run has no schedule (a single ad-hoc target).
        /// <para>
        /// Mirrored here rather than read from <c>ActiveSession.Observations</c> at the point of use, because
        /// <see cref="PollSession"/> is the only place that should touch the live session -- a consumer
        /// reaching through it is reading a collection that may be replaced underneath the frame.
        /// </para>
        /// </summary>
        public int ObservationCount { get; set; }

        /// <summary>Currently active observation, if any.</summary>
        public ScheduledObservation? ActiveObservation { get; set; }

        /// <summary>Recent guide error samples for the guide graph.</summary>
        public ImmutableArray<GuideErrorSample> GuideSamples { get; set; } = [];

        /// <summary>Most recent guide RMS stats.</summary>
        public GuideStats? LastGuideStats { get; set; }

        /// <summary>Completed auto-focus run snapshots.</summary>
        public ImmutableArray<FocusRunRecord> FocusHistory { get; set; } = [];

        /// <summary>In-progress V-curve samples during auto-focus. Empty when not focusing.</summary>
        public ImmutableArray<(int Position, float Hfd)> ActiveFocusSamples { get; set; } = [];

        /// <summary>All frames written during this session.</summary>
        public ImmutableArray<ExposureLogEntry> ExposureLog { get; set; } = [];

        /// <summary>Cooling ramp samples for the cooling graph.</summary>
        public ImmutableArray<CoolingSample> CoolingSamples { get; set; } = [];

        /// <summary>Phase start timestamps for timeline rendering.</summary>
        public ImmutableArray<PhaseTimestamp> PhaseTimeline { get; set; } = [];

        /// <summary>Per-camera exposure state for countdown display.</summary>
        public ImmutableArray<CameraExposureState> CameraStates { get; set; } = [];

        /// <summary>Fine-grained activity description within the current phase.</summary>
        public string? CurrentActivity { get; set; }

        /// <summary>Path to the most recently written FITS frame for mini viewer.</summary>
        public string? LastFramePath { get; set; }

        /// <summary>The most recently captured images per camera for live preview. Null entries until first frame per camera.</summary>
        public Image?[] LastCapturedImages { get; set; } = [];

        /// <summary>Per-camera latest frame analysis result (star count, HFD, frame number).</summary>
        public FrameMetrics[] LastFrameMetrics { get; set; } = [];

        /// <summary>Current guider state string ("Guiding", "Calibrating", etc.).</summary>
        public string? GuiderState { get; set; }

        /// <summary>Current settle progress, or null if not settling.</summary>
        public SettleProgress? GuiderSettleProgress { get; set; }

        /// <summary>Guide exposure duration per frame.</summary>
        public TimeSpan GuideExposure { get; set; }

        /// <summary>Last guide camera frame (mono Image), or null.</summary>
        public Image? LastGuideFrame { get; set; }

        /// <summary>Guide star position in frame pixels, or null.</summary>
        public (double X, double Y)? GuideStarPosition { get; set; }

        /// <summary>Guide star SNR, or null.</summary>
        public double? GuideStarSNR { get; set; }

        /// <summary>Star profile: H and V intensity cross-sections, or null.</summary>
        public (float[] H, float[] V)? GuideStarProfile { get; set; }

        /// <summary>Calibration overlay data for guide camera L-overlay.</summary>
        public CalibrationOverlayData? CalibrationOverlay { get; set; }

        // Site timezone reads through to the single app-wide GuiAppState.SiteTimeZone
        // (wired via AttachAppState in the AppSignalHandler ctor) instead of being an
        // independently-set copy that could drift from the planner's value.
        private GuiAppState? _appState;

        /// <summary>Site timezone offset for displaying times in local site time. Sourced
        /// from the single app-wide <see cref="GuiAppState.SiteTimeZone"/>.</summary>
        public TimeSpan SiteTimeZone => _appState?.SiteTimeZone ?? TimeSpan.Zero;

        /// <summary>Attach the app-wide state so <see cref="SiteTimeZone"/> reflects the
        /// single shared value. Called once during app composition (AppSignalHandler ctor).</summary>
        internal void AttachAppState(GuiAppState appState) => _appState = appState;

        // --- Preview mode telemetry (populated when !IsRunning, from hub-connected drivers) ---

        /// <summary>
        /// Per-OTA live telemetry snapshot for preview mode.
        /// Index matches ActiveProfile.Data.OTAs. Length 0 when profile has no OTAs.
        /// </summary>
        public ImmutableArray<PreviewOTATelemetry> PreviewOTATelemetry { get; set; } = [];

        /// <summary>
        /// The single canonical mount-pointing snapshot (RA, Dec, HA, pier side, slewing, tracking).
        /// Fed by whichever poller currently owns the mount: <c>AppSignalHandler.PollPreviewTelemetry</c>
        /// when no session is running, and <see cref="PollSession"/> (copying <c>ISession.MountState</c>)
        /// while a session is running. The two are mutually exclusive in time; the preview poll bails
        /// when <see cref="IsRunning"/>, and the session poll only exists during a session, so this one
        /// field is always the current pointing regardless of which path produced it. Every reticle /
        /// status reader uses this field; there is deliberately no second copy to drift out of sync.
        /// <para>
        /// <b>Thread safety:</b> <see cref="Sequencing.MountState"/> is a record struct of ~50 bytes;
        /// an unsynchronised cross-thread write/read can tear (mix fields from two consecutive values).
        /// The preview poll continuation runs on a thread pool thread (the session poll runs on the
        /// render thread); the render thread reads per frame. We box the value in a small reference
        /// holder so the publish is a single atomic reference write via
        /// <see cref="Interlocked.Exchange{T}(ref T, T)"/>; readers see one consistent snapshot, no
        /// lock on the render hot path.
        /// </para>
        /// </summary>
        private sealed record MountStateHolder(MountState Value);
        private MountStateHolder _mountStateHolder = new(MountState.Unknown);
        public MountState MountState
        {
            get => Volatile.Read(ref _mountStateHolder).Value;
            set => Interlocked.Exchange(ref _mountStateHolder, new MountStateHolder(value));
        }

        /// <summary>
        /// The mount's safety-limit verdict (P4 of mount-safety-limits.md): a session's, copied by <see cref="PollSession"/>
        /// with the pointing it was judged on, else the idle mount's (this computer's limit watcher, or a rig's node's,
        /// <see cref="RigDevices"/>); Clear while nothing is wrong. Boxed in a holder for
        /// the same reason <see cref="MountState"/> is: a 24-byte record struct written by the poll and read
        /// by the render thread would tear.
        /// </summary>
        private sealed record MountLimitVerdictHolder(MountLimitVerdict Value);
        private MountLimitVerdictHolder _mountLimitVerdictHolder = new(MountLimitVerdict.Clear);
        public MountLimitVerdict MountLimitVerdict
        {
            get => Volatile.Read(ref _mountLimitVerdictHolder).Value;
            set => Interlocked.Exchange(ref _mountLimitVerdictHolder, new MountLimitVerdictHolder(value));
        }

        /// <summary>Resolved mount display name for the current <see cref="MountState"/> source
        /// (preview poll when idle, the running session's mount otherwise).</summary>
        public string? MountDisplayName { get; set; }

        /// <summary>
        /// When the current observation's meridian flip is due, or null when none is pending. An instant, so
        /// a display subtracts against the clock and the value does not go stale between polls -- see
        /// <see cref="ISessionTelemetry.MeridianFlipUtc"/>.
        /// <para>
        /// Held as UTC ticks rather than the nullable struct itself, because the poll writes it and the
        /// render thread reads it. <c>DateTimeOffset?</c> is well over pointer-size, so an auto-property
        /// would tear -- the hazard <see cref="MountState"/> pays a holder record for. A <c>long</c> is
        /// atomic under <see cref="Volatile"/> on every platform, so this costs no allocation, and zero is
        /// an unambiguous "none" (the value is a real observing instant, never the epoch).
        /// </para>
        /// </summary>
        public DateTimeOffset? MeridianFlipUtc
        {
            get => Volatile.Read(ref _meridianFlipUtcTicks) is var ticks and not 0
                ? new DateTimeOffset(ticks, TimeSpan.Zero)
                : null;
            // UtcTicks, so whatever offset the source carried is normalised to what the name promises.
            set => Volatile.Write(ref _meridianFlipUtcTicks, value?.UtcTicks ?? 0);
        }

        private long _meridianFlipUtcTicks;

        /// <summary>Whether a preview exposure is currently in progress (per OTA index).</summary>
        public bool[] PreviewCapturing { get; set; } = [];

        /// <summary>Whether a preview plate-solve is currently running for this OTA.
        /// Used to disable the [Solve] button (rendered as "Solving…") so the user
        /// can't queue duplicate solves while one is grinding through ASTAP.</summary>
        public bool[] PreviewPlateSolving { get; set; } = [];

        /// <summary>Preview capture start time per OTA, used for progress computation.</summary>
        public DateTimeOffset[] PreviewCaptureStart { get; set; } = [];

        /// <summary>Requested preview exposure per OTA (for progress bar).</summary>
        public TimeSpan[] PreviewExposureDuration { get; set; } = [];

        /// <summary>Per-OTA requested exposure time in seconds for next preview.</summary>
        public double[] PreviewExposureSeconds { get; set; } = [];

        /// <summary>Per-OTA requested gain value for next preview exposure (null = camera default).</summary>
        public int?[] PreviewGain { get; set; } = [];

        /// <summary>Per-OTA requested binning for next preview exposure.</summary>
        public short[] PreviewBinning { get; set; } = [];

        /// <summary>Twilight data from PlannerState for preview timeline rendering.</summary>
        public DateTimeOffset AstroDark { get; set; }

        /// <summary>End of astronomical twilight (dawn).</summary>
        public DateTimeOffset AstroTwilight { get; set; }

        /// <summary>Civil sunset time.</summary>
        public DateTimeOffset? CivilSet { get; set; }

        /// <summary>Civil sunrise time.</summary>
        public DateTimeOffset? CivilRise { get; set; }

        /// <summary>Nautical sunset time.</summary>
        public DateTimeOffset? NauticalSet { get; set; }

        /// <summary>Nautical sunrise time.</summary>
        public DateTimeOffset? NauticalRise { get; set; }

        /// <summary>Last preview plate solve result, or null.</summary>
        public PlateSolveResult? PreviewPlateSolveResult { get; set; }

        // --- Polar alignment mode telemetry (populated when Mode == PolarAlign) ---

        /// <summary>Current phase of the polar-alignment routine. Drives the side-panel status line.</summary>
        public PolarAlignmentPhase PolarPhase { get; set; }

        /// <summary>
        /// Phase A two-frame solve result (axis recovery + chord-angle sanity).
        /// Null until Phase A completes; remains set throughout Phase B for the
        /// locked-exposure indicator and the chord-angle verification readout.
        /// </summary>
        public TwoFrameSolveResult? PolarPhaseAResult { get; set; }

        /// <summary>
        /// Latest live refinement tick. Atomic reference replacement so the render thread
        /// always sees a consistent snapshot: the orchestrator runs on a thread pool task.
        /// </summary>
        public LiveSolveResult? LastPolarSolve { get; set; }

        /// <summary>
        /// Free-form status message shown in the side panel ("Press Next before rotating
        /// the RA axis", "Refining (1.2 Hz)", "Aligned within 1'; click Done", or the
        /// failure reason from <see cref="TwoFrameSolveResult.FailureReason"/>).
        /// </summary>
        public string? PolarStatusMessage { get; set; }

        /// <summary>CTS for cancelling an in-flight polar-alignment routine.</summary>
        public CancellationTokenSource? PolarAlignmentCts { get; set; }

        /// <summary>
        /// Source preference for the next polar-alignment run started from the toolbar:
        /// false = main camera at <see cref="ViewerState.SelectedCameraIndex"/>,
        /// true = the connected guider (PHD2 or built-in). Toggled by the small "G"
        /// button next to the "PA" toolbar button. Persists across runs within a
        /// session so a user with a guide-cam-only setup doesn't have to re-toggle
        /// every time. Authoritatively re-validated by the signal handler.
        /// </summary>
        public bool PolarAlignUseGuider { get; set; }

        /// <summary>
        /// Working copy of the polar-alignment configuration the user is editing
        /// in the setup panel (visible when <see cref="LiveSessionMode.PolarAlign"/>
        /// is active and <see cref="PolarPhase"/> is <c>Idle</c>). The Start
        /// button posts a snapshot of this through
        /// <c>StartPolarAlignmentSignal.Configuration</c>; the signal handler
        /// uses that value verbatim. Persists across mode switches within a
        /// session, so a user iterating on settings doesn't have to re-enter
        /// them on each Cancel + restart.
        /// </summary>
        public PolarAlignmentConfiguration PolarSetupConfig { get; set; } = PolarAlignmentConfiguration.Default;

        // --- Flats mode (LiveSessionMode.Flats) ---

        /// <summary>
        /// Working copy of the illumination-source choice the user is editing in the
        /// Flats setup panel (visible when <see cref="LiveSessionMode.Flats"/> is active
        /// and no flat run is in flight). The Start button posts it through
        /// <c>StartFlatsSignal.Source</c>. Persists across mode switches within a session.
        /// </summary>
        public FlatIlluminationChoice FlatSetupSource { get; set; } = FlatIlluminationChoice.Calibrator;

        /// <summary>
        /// Working copy of the flats-per-filter count the user is editing in the Flats
        /// setup panel. Seeded from <c>SessionConfiguration.FlatsPerFilter</c> (default 15);
        /// posted through <c>StartFlatsSignal.FlatsPerFilter</c>.
        /// </summary>
        public int FlatSetupPerFilter { get; set; } = 15;

        /// <summary>Latest status line for the Flats side panel (phase transitions, errors, per-filter progress).</summary>
        public string? FlatStatusMessage { get; set; }

        /// <summary>
        /// Whether the view's node runs a flat run now, as its mirror reports it (P6 of docs/plans/hardware-in-the-server.md,
        /// #936): this computer's view and a rig's alike, since a flat run is the node's. The Flats panel shows its progress and
        /// its Cancel while it does.
        /// </summary>
        public bool IsFlatRunGoingOn => ActiveSession?.Run is ReportedRun.Flats;

        /// <summary>
        /// The view asked its node to cancel the flat run, which has not ended yet: the panel's Cancel reads "Cancelling..."
        /// meanwhile. Cleared once the run is no longer going on.
        /// </summary>
        public bool FlatCancelRequested { get; set; }

        /// <summary>
        /// A pending session-driven user prompt ("switch on the panel, then Continue"), or null when none is
        /// open. Set from the session's <c>PromptRequested</c> event (via the bootstrapper); the render loop
        /// draws a confirm overlay while it is non-null, and <c>RespondSessionPromptSignal</c> calls
        /// <see cref="TianWen.Lib.Sequencing.SessionPromptEventArgs.Respond"/> and clears it. Generic across
        /// session flows (flats now; dark-frame cover-close later), not flats-specific.
        /// </summary>
        public TianWen.Lib.Sequencing.SessionPromptEventArgs? PendingPrompt
        {
            get => Volatile.Read(ref _pendingPrompt);
            set => Volatile.Write(ref _pendingPrompt, value);
        }
        private TianWen.Lib.Sequencing.SessionPromptEventArgs? _pendingPrompt;

        /// <summary>
        /// Takes <paramref name="prompt"/> off the bar if it is still the one shown, and leaves a newer prompt
        /// alone. For a prompt that settled by another route (the session withdrew it when its run was
        /// cancelled, <see cref="TianWen.Lib.Sequencing.SessionPromptEventArgs.Settled"/>), from whatever
        /// thread that happened on.
        /// </summary>
        public bool TryClearPendingPrompt(TianWen.Lib.Sequencing.SessionPromptEventArgs prompt)
            => ReferenceEquals(Interlocked.CompareExchange(ref _pendingPrompt, null, prompt), prompt);

        /// <summary>
        /// The quit's question (decision 1 of docs/plans/hardware-in-the-server.md, #936), or null when none is asked. Only
        /// ever set on this computer's view, by <see cref="AppQuit"/>, and drawn over everything by the Live Session tab.
        /// </summary>
        public QuitDialog? QuitDialog
        {
            get => Volatile.Read(ref _quitDialog);
            set => Volatile.Write(ref _quitDialog, value);
        }
        private QuitDialog? _quitDialog;

        /// <summary>
        /// A request for control of this computer's rig, put to whoever is at it (P6b of docs/plans/hardware-in-the-server.md,
        /// #1021), or null. Only ever set on this computer's view, by the handler's access poll, and drawn over everything by
        /// the Live Session tab, as the quit question is. The node keeps the request while its asker polls; this is the question.
        /// Once its code was typed right it stays, with the second code (<see cref="ControlReply"/>), until that is closed or
        /// the window that asked has connected (#2981).
        /// </summary>
        public PendingControlRequestDto? ControlRequest
        {
            get => Volatile.Read(ref _controlRequest);
            set
            {
                // Digits typed for one request are no start of the next one's code.
                if (value?.Id != _controlRequest?.Id)
                {
                    ControlCode.Clear();
                }
                Volatile.Write(ref _controlRequest, value);
                NeedsRedraw = true;
            }
        }
        private PendingControlRequestDto? _controlRequest;

        /// <summary>What the last code typed for <see cref="ControlRequest"/> came to, or null while none was.</summary>
        public ControlReply? ControlReply
        {
            get => Volatile.Read(ref _controlReply);
            set
            {
                if (!Equals(_controlReply, value))
                {
                    Volatile.Write(ref _controlReply, value);
                    NeedsRedraw = true;
                }
            }
        }
        private ControlReply? _controlReply;

        /// <summary>Where the code of the asking window is typed, for <see cref="ControlRequest"/>.</summary>
        public PairingCodeField ControlCode { get; } = new PairingCodeField();

        /// <summary>
        /// OTA index currently targeted by keyboard shortcuts and mouse clicks in
        /// preview mode. The GPU tab doesn't need this (each row registers its own
        /// clickable regions), but TUI keyboard shortcuts (Enter = capture, [/] = step
        /// exposure, etc.) act on whichever OTA is selected. Clamped against
        /// <see cref="OtaCount"/> where it's read, so stale values don't crash.
        /// </summary>
        public int SelectedPreviewOtaIndex { get; set; }

        // --- Derived ---

        /// <summary>
        /// Unified OTA count for layout, toolbar, and capture controls.
        /// Session mode: from setup telescopes. Preview mode: from profile OTAs.
        /// </summary>
        public int OtaCount => IsRunning
            ? (ActiveSession is { } s && !s.TelescopeDisplays.IsDefaultOrEmpty ? s.TelescopeDisplays.Length : 1)
            : Math.Max(1, PreviewOTATelemetry.Length);

        // --- UI state ---

        /// <summary>
        /// Dropdown attached to the top-strip mode pill (Preview / Polar Align).
        /// Drives mode switching when no session is running -- selecting Polar Align
        /// posts <c>StartPolarAlignmentSignal</c>, selecting Preview while polar is
        /// active posts <c>CancelPolarAlignmentSignal</c>. Hidden during sessions
        /// (the pill becomes the read-only phase indicator).
        /// </summary>
        public DropdownMenuState<LiveSessionMode> ModeDropdown { get; } = new();

        /// <summary>Needs redraw flag, set from thread-pool callbacks and consumed by the render loop. A
        /// <see cref="RedrawFlag"/>: the host's clear after a frame (the setter's false) does not take a raise that a
        /// callback landed while that frame was being drawn. An interlocked exchange stood here for that purpose and
        /// could not serve it: the clear's exchange overwrote such a raise as surely as a plain write.</summary>
        public bool NeedsRedraw
        {
            get => _redraw.IsRaised;
            set
            {
                if (value)
                {
                    _redraw.Raise();
                }
                else
                {
                    _redraw.ClearAfterFrame();
                }
            }
        }

        private readonly RedrawFlag _redraw = new RedrawFlag(raised: true);

        /// <summary>Called as a frame starts to draw, on the thread that draws it (<see cref="RedrawFlag.BeginDraw"/>).</summary>
        public void BeginDraw() => _redraw.BeginDraw();

        /// <summary>The host's clear after a frame that repainted everything; true when a raise the draw itself made was
        /// dropped by it (<see cref="RedrawFlag.ClearAfterFrame"/>).</summary>
        public bool ClearRedrawAfterFrame() => _redraw.ClearAfterFrame();

        /// <summary>Whether the abort confirmation strip is showing.</summary>
        public bool ShowAbortConfirm { get; set; }

        // Exposure-log scroll now lives on LiveSessionTab's ListScrollController (bottom-anchored
        // tail-follow); the focus-history list clips to the remaining space and never scrolled, so
        // both former *ScrollOffset fields are gone.

        /// <summary>
        /// Ensures all per-OTA preview arrays match the given OTA count.
        /// Call before rendering preview mode to avoid index-out-of-range.
        /// </summary>
        public void ResizePreviewArrays(int otaCount)
        {
            if (PreviewCapturing.Length == otaCount)
            {
                return;
            }

            PreviewCapturing = new bool[otaCount];
            PreviewPlateSolving = new bool[otaCount];
            PreviewCaptureStart = new DateTimeOffset[otaCount];
            PreviewExposureDuration = new TimeSpan[otaCount];
            PreviewExposureSeconds = Enumerable.Repeat(5.0, otaCount).ToArray();
            PreviewGain = new int?[otaCount];
            PreviewBinning = Enumerable.Repeat((short)1, otaCount).ToArray();

            if (PreviewOTATelemetry.Length != otaCount)
            {
                PreviewOTATelemetry = [.. Enumerable.Repeat(
                    new PreviewOTATelemetry("", "", double.NaN, double.NaN, double.NaN, false, 0, double.NaN, false, "--", false, false, false),
                    otaCount)];
            }

            if (LastCapturedImages.Length != otaCount)
            {
                LastCapturedImages = new Image?[otaCount];
            }

            if (FocuserGotoInputs.Length != otaCount)
            {
                FocuserGotoInputs = [.. Enumerable.Range(0, otaCount).Select(_ =>
                    new TextInputState { Placeholder = "step" })];
            }
        }

        /// <summary>
        /// Per-OTA "goto position" input fields for the focuser. Pre-populated
        /// with the current focuser step on first render so the user can edit
        /// instead of typing the whole number.
        /// </summary>
        public ImmutableArray<TextInputState> FocuserGotoInputs { get; set; } = ImmutableArray<TextInputState>.Empty;

        /// <summary>
        /// What the profile's guide focuser reads (#1915); null when none is assigned or it is not connected, which is what the
        /// Guider tab shows its focuser controls on. Laid out from the node's device states (<see cref="RigDevices"/>).
        /// </summary>
        public FocuserReading? GuideFocuser { get; set; }

        /// <summary>The guide focuser's goto field, kept across frames like an OTA's in <see cref="FocuserGotoInputs"/>.</summary>
        public TextInputState GuideFocuserGotoInput { get; } = new TextInputState { Placeholder = "step" };

        /// <summary>
        /// Polls the active session and updates cached fields. Call once per frame.
        /// Designed to be cheap: reads volatile fields, no allocations on steady state.
        /// </summary>
        // Poll-only state: written only here, on the loop that polls, so it needs no guard (CLAUDE.md, background-task state).
        private ReportedRun? _reportedRun;

        /// <inheritdoc cref="PollSession()"/>
        public void PollSession()
        {
            if (ActiveSession is not { } session)
            {
                // Nothing on show has a node to go quiet: a rig let go must not leave its last word on the view.
                Contact = NodeContact.InProcess;
                return;
            }

            // A mirror reports its node's run, which is how a rig's view knows one is going on; an in-process session
            // reports none, since the bootstrapper that runs it owns these flags (P5b part 4). A flat run is not a
            // session run (IsRunning stays false, as a local one leaves it) and puts the view in its mode as it begins;
            // the mode stays once it ends, until the panel is closed, as a local one does.
            if (session.Run is { } run)
            {
                IsRunning = run is ReportedRun.Session;
                if (run is ReportedRun.Flats && _reportedRun is not ReportedRun.Flats)
                {
                    Mode = LiveSessionMode.Flats;
                }
                if (run is not ReportedRun.Flats)
                {
                    FlatCancelRequested = false;
                }
                _reportedRun = run;
            }

            Phase = session.Phase;
            Contact = session.Contact;
            TotalFramesWritten = session.TotalFramesWritten;
            TotalExposureTime = session.TotalExposureTime;
            CurrentObservationIndex = session.CurrentObservationIndex;
            ObservationCount = session.Observations?.Count ?? 0;
            ActiveObservation = session.ActiveObservation;
            GuideSamples = session.GuideSamples;
            LastGuideStats = session.LastGuideStats;
            FocusHistory = session.FocusHistory;
            ActiveFocusSamples = session.ActiveFocusSamples;
            ExposureLog = session.ExposureLog;
            CoolingSamples = session.CoolingSamples;
            PhaseTimeline = session.PhaseTimeline;
            CameraStates = session.CameraStates;
            // Only adopt the session's mount snapshot once it holds a real (polled) pointing.
            // ActiveSession is assigned the instant the session is created -- several seconds
            // before RunAsync's first PollDeviceStatesAsync -- so until then session.MountState
            // is all-NaN ("unknown"). Copying that would snap the reticle to RA0/Dec0; a NaN RA
            // mid-session likewise means a transient failed read. In both cases keep the last
            // good value (the prior preview poll's, or the previous session sample) rather than
            // overwriting it. The session is the authority on the mount's display name and its limit
            // verdict, so both move in lock-step with the pointing they describe; a rig whose node runs
            // nothing therefore keeps what its node's device plane reads (RigDevices, P5b part 9).
            var sessionMount = session.MountState;
            if (!double.IsNaN(sessionMount.RightAscension))
            {
                MountState = sessionMount;
                MountDisplayName = session.MountDisplayName;
                MountLimitVerdict = session.MountLimitVerdict;
            }
            MeridianFlipUtc = session.MeridianFlipUtc;
            CurrentActivity = session.CurrentActivity;
            LastFramePath = session.LastFramePath;
            LastCapturedImages = session.LastCapturedImages;
            LastFrameMetrics = session.LastFrameMetrics;
            GuiderState = session.GuiderState;
            GuiderSettleProgress = session.GuiderSettleProgress;
            GuideExposure = session.GuideExposure;
            LastGuideFrame = session.LastGuideFrame;
            GuideStarPosition = session.GuideStarPosition;
            GuideStarSNR = session.GuideStarSNR;
            GuideStarProfile = session.GuideStarProfile;
            CalibrationOverlay = session.CalibrationOverlay;
        }
    }
}

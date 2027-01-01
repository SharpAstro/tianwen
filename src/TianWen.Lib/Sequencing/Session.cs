using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Focus;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Guider;
using TianWen.Lib.Devices.Usb;
using TianWen.Lib.Extensions;
using TianWen.Lib.Imaging;

namespace TianWen.Lib.Sequencing;

internal partial record Session(
    Setup Setup,
    in SessionConfiguration Configuration,
    IPlateSolver PlateSolver,
    IExternal External,
    IServiceProvider ServiceProvider,
    ScheduledObservationTree Observations
) : ISession
{
    private readonly ILogger _logger = ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(Session));
    private readonly ITimeProvider _timeProvider = ServiceProvider.GetRequiredService<ITimeProvider>();
    // Only a node that watches this computer's USB has one (#1745).
    private readonly IUsbHistory? _usbHistory = ServiceProvider.GetService<IUsbHistory>();

    const int UNINITIALIZED_OBSERVATION_INDEX = -1;

    private readonly ConcurrentQueue<GuidingErrorEventArgs> _guidingErrors = [];
    private readonly ConcurrentDictionary<int, FrameMetrics[]> _baselineByObservation = [];
    // Focus-drift baselines, and the samples collecting them, one per acquisition setting (#820).
    private readonly ConcurrentDictionary<DriftBaselineKey, FrameMetrics> _driftBaselines = [];
    private readonly ConcurrentDictionary<DriftBaselineKey, List<FrameMetrics>> _baselineSamples = [];
    private int _activeObservation = UNINITIALIZED_OBSERVATION_INDEX;
    private int _spareIndex;
    private int _totalFramesWritten;
    private long _imagingLoopTicks;
    private long _fetchesGivenUp;
    private long _totalExposureTimeTicks;

    // Per-driver fault accumulator. Incremented once for every connection that
    // is lost (OpenAgainAsync); decremented in the imaging loop after every
    // DeviceFaultDecayFrames successful frames. When any driver crosses
    // Configuration.DeviceFaultEscalationThreshold, the observation loop
    // trips DeviceUnrecoverable and finalises cleanly.
    private readonly ConcurrentDictionary<IDeviceDriver, int> _driverFaultCounts = new();
    private int _framesSinceLastFaultDecay;

    // Consecutive failed telemetry polls per driver. Reset on success. After
    // PROACTIVE_RECONNECT_THRESHOLD failures in a row, PollDriverReadAsync
    // kicks off a ConnectAsync so reconnect is already in flight by the time
    // the next exposure/slew is issued.
    private readonly ConcurrentDictionary<IDeviceDriver, int> _consecutivePollFailures = new();
    private const int PROACTIVE_RECONNECT_THRESHOLD = 3;

    // Per-focuser EWMA of inferred backlash (in steps), measured opportunistically
    // from the verification exposure that AutoFocus already takes. Updated by
    // BacklashEstimator after each successful AutoFocus run; consumed by
    // GetEffectiveBacklash to size overshoot on the next BacklashCompensation move.
    // Sample count gates over-confidence on the first noisy night.
    // Bootstrapped from BacklashHistoryPersistence on first encounter; persisted back
    // to the sidecar JSON after every EWMA update. The actual values also flow back to
    // the focuser URI at session end via the snapshot exposed on ISession.
    private readonly ConcurrentDictionary<IFocuserDriver, BacklashEstimateRecord> _focuserBacklashEstimates = new();
    private readonly ConcurrentDictionary<IFocuserDriver, bool> _focuserBacklashLoaded = new();

    // Safety multiplier on the EWMA to size the overshoot; stay comfortably above
    // the estimate so a slightly-noisy sample doesn't produce a wing on the next run.
    private const double BACKLASH_OVERSHOOT_SAFETY = 1.5;

    // --- Observable session surface ---
    private volatile SessionPhase _phase;
    private volatile string? _currentActivity;
    private volatile string? _failureReason;
    // What ended the observing before the night did, in words for a person: a device that went silent, a mount that does not track. The flats are still
    // taken, and then the run ends as failed, with this for its reason, where it read as complete.
    private string? _observingEndedBy;
    private readonly ConcurrentQueue<FocusRunRecord> _focusHistory = [];
    private ImmutableArray<(int Position, float Hfd)> _activeFocusSamples = [];
    private readonly CircularBuffer<GuideErrorSample> _guideSamples = new CircularBuffer<GuideErrorSample>(ISessionTelemetry.GuideSampleCapacity);
    private volatile GuideStats? _lastGuideStats;
    private volatile string? _guiderState;
    private volatile SettleProgress? _guiderSettleProgress;
    private volatile bool _ditherPending;
    /// <summary>Whether the next guide sample is marked as a dither's on the graph.</summary>
    internal bool IsDitherPending => _ditherPending;
    /// <summary>One open per-exposure guide tally per OTA (#2100); null while no window is open.</summary>
    private ExposureGuideTally?[] _exposureTallies = [];
    private TimeSpan _guideExposure;
    private readonly ConcurrentQueue<ExposureLogEntry> _exposureLog = [];
    private readonly ConcurrentQueue<PlateSolveRecord> _plateSolveHistory = [];
    private readonly ConcurrentQueue<CoolingSample> _coolingSamples = [];
    private readonly ConcurrentQueue<PhaseTimestamp> _phaseTimeline = [];
    private volatile CameraExposureState[] _cameraStates = [];

    public SessionPhase Phase => _phase;
    public string? CurrentActivity => _currentActivity;
    public string? FailureReason => _failureReason;
    public MountState MountState => _mountState;

    /// <summary>
    /// Stamped only where the imaging loop already reads HA for its flip decision (Session.Imaging.cs), so it
    /// costs no extra device I/O and cannot disagree with the decision taken on the same reading. Cleared on
    /// every new observation, since a pending flip belongs to the target that is crossing.
    /// <para>
    /// Held as UTC ticks because the imaging loop writes it and the UI/wire projections read it from another
    /// thread: <c>DateTimeOffset?</c> is well over pointer-size, so a plain field would tear and could
    /// briefly report a nonsense instant. A <c>long</c> is atomic under <see cref="Volatile"/>.
    /// </para>
    /// </summary>
    public DateTimeOffset? MeridianFlipUtc
    {
        get => Volatile.Read(ref _meridianFlipUtcTicks) is var ticks and not 0
            ? new DateTimeOffset(ticks, TimeSpan.Zero)
            : null;
        private set => Volatile.Write(ref _meridianFlipUtcTicks, value?.UtcTicks ?? 0);
    }

    private long _meridianFlipUtcTicks;

    // Mount safety limits. _limitActed is the once-per-entry latch (see EnforceMountLimitsAsync);
    // _limitReached is the one-way flag the imaging loop reads to finish the run. Both are written
    // by PollDeviceStatesAsync, which runs on slew waits and focus routines as well as the imaging
    // tick, and read from the loop -- hence Volatile rather than plain fields.
    private bool _limitActed;
    private bool _limitReached;
    private MountLimitVerdict _limitVerdict = MountLimitVerdict.Clear;

    // The mount is at rest, or in a goto that began at rest and has not been clear of the limits since. True until it was first looked at. See
    // EnforceMountLimitsAsync.
    private bool _stoodStill = true;

    // P5 (mount-safety-limits.md): a mount that stops tracking WITHOUT being asked is reporting its own
    // limit (or a stall), and must be read as a limit stop rather than a fault -- or fought, since the
    // next observation would switch tracking straight back on. _mountStopCommanded is raised by every
    // place this session itself stops tracking (the limit, sky flats, Finalise) and cleared the next
    // time tracking is observed ON; _sawTracking guards the start of a run, where tracking is off
    // legitimately; _untrackedPolls debounces, because a driver that has just finished a goto can be
    // read "not slewing, not yet tracking" for one poll.
    private bool _mountStopCommanded;
    private bool _sawTracking;
    private int _untrackedPolls;
    private const int DriverStopDebouncePolls = 2;

    /// <summary>
    /// The most recent mount-limit verdict, for telemetry and the notification feed.
    /// </summary>
    public MountLimitVerdict MountLimitVerdict => _limitVerdict;

    // Start "unknown" (all-NaN coords), not default(MountState) which would read as a real RA0/Dec0.
    // The first PollDeviceStatesAsync (RunAsync, right after InitialisationAsync) fills it in. UI
    // consumers treat NaN RA as "no pointing yet" and keep the last known value rather than snapping
    // the reticle to the celestial-equator origin during the seconds-long init window.
    private MountState _mountState = new(double.NaN, double.NaN, double.NaN, default, false, false);
    // Reused SOFA transform for converting the mount's native (JNOW) pointing to J2000 for the
    // sky-map reticle. Built once from site conditions (fixed for the session) with only its
    // DateTime refreshed per poll; dropped + rebuilt if a conversion ever returns NaN (e.g. it
    // was built before the site sync). Mirrors AppSignalHandler's preview-poll conversion.
    private Transform? _mountStateTransform;

    public string? LastFramePath => _lastFramePath;
    private volatile string? _lastFramePath;

    // Persistent viewer channels: allocated once per telescope, reused across frames.
    // Debayer writes directly into these. The viewer reads them for GPU upload.
    private Channel[]?[] _viewerChannels = [];

    // SPCC caching: per-channel system throughput only recomputed on filter/camera change
    private (FilterCurve R, FilterCurve G, FilterCurve B)? _cachedTsys;
    private string? _cachedTsysKey; // composite key: sensorModel|filterName|sensorType

    public FrameMetrics[] LastFrameMetrics => _lastFrameMetrics;
    private FrameMetrics[] _lastFrameMetrics = [];

    public ImmutableDictionary<Uri, BacklashEstimateRecord> FocuserBacklashEstimates
    {
        get
        {
            // Build a URI-keyed snapshot from the driver-keyed dictionary by walking the Setup.
            // Setup is small (≤ a few telescopes); this is only called at session-end so the
            // O(N) walk is fine vs. carrying a parallel URI-keyed dictionary on every update.
            var builder = ImmutableDictionary.CreateBuilder<Uri, BacklashEstimateRecord>();
            foreach (var telescope in Setup.Telescopes)
            {
                if (telescope.Focuser is { Driver: { } driver, Device: { } device }
                    && _focuserBacklashEstimates.TryGetValue(driver, out var record))
                {
                    builder[device.DeviceUri] = record;
                }
            }
            return builder.ToImmutable();
        }
    }

    /// <summary>Per-camera frame metrics history for drift detection regression. Last N results per OTA.</summary>
    private CircularBuffer<FrameMetrics>[] _frameMetricsHistory = [];
    public int TotalFramesWritten => Volatile.Read(ref _totalFramesWritten);
    public TimeSpan TotalExposureTime => TimeSpan.FromTicks(Interlocked.Read(ref _totalExposureTimeTicks));
    public int CurrentObservationIndex => _activeObservation;

    /// <summary>
    /// Monotonic count of <see cref="ImagingLoopAsync"/> iterations across the whole session (never
    /// reset per observation). Test seam: it is the loop's OWN progress, which is what a fake-clock
    /// pump has to pace against. Fake time alone cannot serve, because the loop's tick is a
    /// <see cref="System.Threading.PeriodicTimer"/> and a periodic timer COALESCES: a tick that
    /// fires while the loop's continuation has not been scheduled yet is dropped, so an advance the
    /// loop never observed is fake time spent for nothing. How often that happens is a property of
    /// the thread pool, not of the session -- which is exactly why a pump that bounds a run by fake
    /// time measures the runner rather than the loop.
    /// </summary>
    internal long ImagingLoopTicks => Interlocked.Read(ref _imagingLoopTicks);
    /// <summary>
    /// Fetches the imaging loop gave up on: a frame not delivered within a fifth of a tick of being asked for, logged as an
    /// error and asked for again a tick later. Test seam for #1414: the loop asked on the tick its countdown reached, which
    /// can come before the shutter closes, and does no longer; unlike utilization it does not move with how many ticks the
    /// runner drops (<see cref="ImagingLoopTicks"/>).
    /// </summary>
    internal long FetchesGivenUp => Interlocked.Read(ref _fetchesGivenUp);
    /// <summary>Number of meridian flips actually performed or detected this session. Test seam used to
    /// assert that a non-German mount (fork / Alt-Az) images across the meridian without ever flipping.</summary>
    internal int MeridianFlipCount { get; private set; }

    /// <summary>
    /// Times the imaging loop paused for cloud: the star count and the starlight fell through
    /// <see cref="SessionConfiguration.ConditionDeteriorationThreshold"/>, or the lights were judged cloud past
    /// <see cref="SessionConfiguration.CloudWaitTimeout"/>. Test
    /// seam: a cloud test that only sets <c>CloudCoverage</c> and counts frames cannot tell "the
    /// deterioration branch ran" from "the sky never dimmed enough to notice", and the session-level
    /// outcome is the same either way -- which is how a test named for detecting a condition ran for
    /// months detecting none.
    /// </summary>
    internal int ConditionDeteriorationCount { get; private set; }

    /// <summary>
    /// Times <see cref="WaitForConditionRecoveryAsync"/> answered that conditions came back, so
    /// imaging resumed rather than the target being abandoned. A wait that the rig ended early counts as none. Paired with
    /// <see cref="ConditionDeteriorationCount"/> it pins the whole arc; on its own, neither half
    /// distinguishes a recovery from a give-up (both advance to the next observation).
    /// </summary>
    internal int ConditionRecoveryCount { get; private set; }

    /// <summary>
    /// Times the imaging loop judged focus to have drifted past
    /// <see cref="SessionConfiguration.FocusDriftThreshold"/> and started a refocus. Test seam: a
    /// baseline existing after the run says nothing about whether the trigger ever fired, which is
    /// how drift detection stayed off after every AutoFocus without a test noticing (#820).
    /// </summary>
    internal int DriftRefocusCount { get; private set; }

    private int _cloudFrameCount;

    /// <summary>
    /// Lights the live cloud judge found cloud this session and had saved as <c>MAYBE_CLOUD_</c> (#1977). Test seam, like
    /// <see cref="DriftRefocusCount"/>: a file on disk says a frame was suspect, not that the judge ran on it.
    /// </summary>
    internal int CloudFrameCount => Volatile.Read(ref _cloudFrameCount);

    /// <summary>Frames in an OTA's focus-drift history window. Test seam: a cloud light must add none (#1977).</summary>
    internal int FrameMetricsHistoryCount(int telescopeIndex)
        => (uint)telescopeIndex < (uint)_frameMetricsHistory.Length ? _frameMetricsHistory[telescopeIndex].Snapshot.Length : 0;

    /// <summary>
    /// Per OTA, when the run of cloud lights that is going on began, or null while its latest judged light was clear (#1977).
    /// Set and read on the imaging loop's thread only; replaced for each observation, and kept when the loop starts again for the same one.
    /// </summary>
    private DateTimeOffset?[] _cloudySince = [];

    /// <summary>
    /// What the run knows of the sky over the observation its imaging loop last ran for (<see cref="SkyOfAsync"/>). Set and read on that loop's thread;
    /// internal so a test can see what the judge went by.
    /// </summary>
    internal ObservationSky? Sky { get; private set; }

    /// <summary>Whether the latest judged light of an OTA was cloud: what a plate solve outside the loop's own frames asks first.</summary>
    private bool IsCloudy(int telescopeIndex) => (uint)telescopeIndex < (uint)_cloudySince.Length && _cloudySince[telescopeIndex] is not null;

    /// <summary>
    /// Records the live judge's answer on an OTA's latest light (#1977): a cloud light starts a run of cloud (or continues
    /// the one going on, keeping when it began, which <see cref="SessionConfiguration.CloudWaitTimeout"/> is measured from), a
    /// clear one ends it, which is what lets the drift check, the focus history and the plate solves resume. The imaging loop
    /// calls it on each judged light; internal so a test can put a flip under cloud without a loop running.
    /// </summary>
    internal void RecordLatestLightCloud(int telescopeIndex, bool cloud)
    {
        if ((uint)telescopeIndex >= (uint)_cloudySince.Length)
        {
            Array.Resize(ref _cloudySince, Math.Max(telescopeIndex + 1, Setup.Telescopes.Length));
        }
        if (cloud)
        {
            _cloudySince[telescopeIndex] ??= _timeProvider.GetUtcNow();
        }
        else
        {
            _cloudySince[telescopeIndex] = null;
        }
    }
    public ImmutableArray<FocusRunRecord> FocusHistory => [.. _focusHistory];
    public ImmutableArray<(int Position, float Hfd)> ActiveFocusSamples => _activeFocusSamples;
    public ImmutableArray<GuideErrorSample> GuideSamples => _guideSamples.Snapshot;

    /// <inheritdoc/>
    public (ImmutableArray<GuideErrorSample> Samples, long Appended) GuideSampleWindow => _guideSamples.Window;
    public GuideStats? LastGuideStats => _lastGuideStats;
    public string? GuiderState => _guiderState;
    public SettleProgress? GuiderSettleProgress => _guiderSettleProgress;
    public TimeSpan GuideExposure => _guideExposure;
    public Image? LastGuideFrame => Setup.Guider?.Driver?.LastGuideFrame;

    /// <inheritdoc/>
    public int LastGuideFrameNumber => Setup.Guider?.Driver?.LastGuideFrameNumber ?? 0;
    public (double X, double Y)? GuideStarPosition => Setup.Guider?.Driver?.GuideStarPosition;
    public double? GuideStarSNR => Setup.Guider?.Driver?.GuideStarSNR;
    public (float[] H, float[] V)? GuideStarProfile => Setup.Guider?.Driver?.GuideStarProfile;
    public CalibrationOverlayData? CalibrationOverlay => Setup.Guider?.Driver?.CalibrationOverlay;
    public ImmutableArray<ExposureLogEntry> ExposureLog => [.. _exposureLog];
    public ImmutableArray<PlateSolveRecord> PlateSolveHistory => [.. _plateSolveHistory];
    public ImmutableArray<CoolingSample> CoolingSamples => [.. _coolingSamples];
    public ImmutableArray<PhaseTimestamp> PhaseTimeline => [.. _phaseTimeline];
    public ImmutableArray<CameraExposureState> CameraStates => [.. _cameraStates];

    // Display facts lifted off Setup so observers never need the driver graph (see ISessionTelemetry).
    // Built once: Setup's device set is fixed for the life of a session, and the UI polls this per frame.
    private ImmutableArray<TelescopeDisplayInfo> _telescopeDisplays;

    public ImmutableArray<TelescopeDisplayInfo> TelescopeDisplays
    {
        get
        {
            if (_telescopeDisplays.IsDefault)
            {
                var telescopes = Setup.Telescopes;
                var displays = ImmutableArray.CreateBuilder<TelescopeDisplayInfo>(telescopes.Length);
                foreach (var telescope in telescopes)
                {
                    displays.Add(new TelescopeDisplayInfo(
                        telescope.Camera.Device.DisplayName,
                        telescope.Focuser is not null,
                        telescope.FilterWheel is not null));
                }
                _telescopeDisplays = displays.MoveToImmutable();
            }
            return _telescopeDisplays;
        }
    }

    public string MountDisplayName => Setup.Mount.Device.DisplayName;

    public event EventHandler<SessionPhaseChangedEventArgs>? PhaseChanged;
    public event EventHandler<FrameWrittenEventArgs>? FrameWritten;
    public event EventHandler<PlateSolveCompletedEventArgs>? PlateSolveCompleted;
    public event EventHandler<ScoutCompletedEventArgs>? ScoutCompleted;
    public event EventHandler<GuiderStateChangedEventArgs>? GuiderStateChanged;
    public event EventHandler<SessionPromptEventArgs>? PromptRequested;

    /// <summary>
    /// Asks the user to perform a physical step and confirm, via <see cref="PromptRequested"/>. Returns
    /// <c>true</c> to proceed, <c>false</c> to decline (the caller then skips the gated step). When a
    /// handler is present it raises the prompt and awaits the response, bounded by
    /// <paramref name="cancellationToken"/>: a session cancel while the prompt is open resolves to
    /// <c>false</c>.
    /// <para>
    /// With <b>no</b> interactive handler subscribed (CLI / server / tests) it logs the instruction and
    /// answers <see cref="SessionConfiguration.UnattendedPromptResponse"/>, which defaults to
    /// <see cref="UnattendedPromptResponse.Decline"/>, i.e. skip the gated step. It deliberately does
    /// <b>not</b> hardcode "proceed": these prompts gate physical prerequisites, so proceeding asserts an
    /// act that nobody performed. See <see cref="UnattendedPromptResponse"/> for the full reasoning and
    /// for why blocking forever is equally unsafe.
    /// </para>
    /// </summary>
    /// <param name="requiresPhysicalPresence">Whether answering needs somebody at the rig. Travels to the
    /// UI on <see cref="SessionPromptEventArgs.RequiresPhysicalPresence"/> so a remote observer is warned
    /// that confirming from elsewhere asserts something they cannot see.</param>
    /// <summary>
    /// Raises a prompt on <see cref="PromptRequested"/> and returns the completion its answer lands in, or <c>null</c>
    /// when nobody is subscribed. The one place a prompt is born: <see cref="RequestUserConfirmationAsync"/> waits on
    /// it as a gate, and the slew-less Dec wait (<c>Session.SlewLess.cs</c>) keeps solving while it is open and
    /// withdraws it (<see cref="TaskCompletionSource{TResult}.TrySetCanceled()"/>) once a solve finds the target.
    /// </summary>
    private TaskCompletionSource<bool>? RaisePrompt(
        string title, string message, string continueLabel, string cancelLabel,
        bool requiresPhysicalPresence, bool defaultIfUnanswerable)
    {
        if (PromptRequested is not { } handler)
        {
            return null;
        }

        // RunContinuationsAsynchronously: the UI thread calls Respond(); without this the session's
        // await-continuation would resume inline on that UI thread.
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _logger.LogInformation("Waiting for user: {Title}, {Message}", title, message);
        handler.Invoke(this, new SessionPromptEventArgs(
            title, message, continueLabel, cancelLabel, completion, requiresPhysicalPresence,
            defaultIfUnanswerable: defaultIfUnanswerable,
            // Stamped here, at the one place a prompt is born, so every observer -- this node's UI and a
            // remote board alike -- ages it from the same instant.
            raisedUtc: _timeProvider.GetUtcNow()));
        return completion;
    }

    private async ValueTask<bool> RequestUserConfirmationAsync(
        string title, string message, CancellationToken cancellationToken,
        string continueLabel = "Continue", string cancelLabel = "Cancel",
        bool requiresPhysicalPresence = false)
    {
        var completion = RaisePrompt(title, message, continueLabel, cancelLabel, requiresPhysicalPresence,
            // Carry the unattended policy to the handler: a hosted broadcaster may have subscribed for
            // remote clients and find none attached, and it must then answer exactly as the session
            // would have with no handler at all.
            defaultIfUnanswerable: Configuration.UnattendedPromptResponse is UnattendedPromptResponse.Proceed);
        if (completion is null)
        {
            var unattended = Configuration.UnattendedPromptResponse;
            var proceed = unattended is UnattendedPromptResponse.Proceed;
            _logger.LogInformation(
                "User step, nobody to ask ({Response}): {Title}; {Message}",
                proceed ? "proceeding" : "skipping", title, message);
            return proceed;
        }

        try
        {
            return await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled while the prompt was open: treat as "do not proceed", and WITHDRAW it, so whoever is
            // offering it (a node's /session/state, a mirror, a prompt bar) stops asking a question this run
            // no longer waits on (SessionPromptEventArgs.Settled). A late answer then changes nothing.
            completion.TrySetCanceled(cancellationToken);
            return false;
        }
    }

    /// <summary>
    /// Single write path for the polled guider app-state: raises <see cref="GuiderStateChanged"/>
    /// on transitions (e.g. "Guiding" → "LostLock") so UIs can surface star-loss / recovery as
    /// notifications instead of relying on the user to spot a flatlined guide graph. Called from
    /// both pollers (the calibration-phase <see cref="GuideStatsPoller"/> and the imaging-loop
    /// tick), so transition detection lives here, not at the poll sites.
    /// </summary>
    private void UpdateGuiderState(string? appState)
    {
        var previous = _guiderState;
        if (previous == appState)
        {
            return;
        }

        _guiderState = appState;
        GuiderStateChanged?.Invoke(this, new GuiderStateChangedEventArgs(previous, appState));
    }

    /// <summary>
    /// Per-observation, per-telescope baseline metrics: the one each telescope established MOST RECENTLY,
    /// whatever its acquisition setting. The scout compares a new target's star counts with the previous
    /// target's through it. Focus drift does not read it: a frame is compared with the baseline of its own
    /// setting, kept in <see cref="_driftBaselines"/>.
    /// Keyed by observation index because metrics vary with sky area, altitude, and guiding quality.
    /// </summary>
    internal IReadOnlyDictionary<int, FrameMetrics[]> BaselineByObservation => _baselineByObservation;

    public ScheduledObservation? ActiveObservation => _activeObservation is int active and >= 0 && active < Observations.Count ? Observations[active] : null;

    private int AdvanceObservation()
    {
        _spareIndex = 0;
        // Reset frame history on target change: drift baseline is per-target
        for (var i = 0; i < _frameMetricsHistory.Length; i++)
        {
            _frameMetricsHistory[i].Clear();
        }
        var next = Interlocked.Increment(ref _activeObservation);
        ForgetDriftBaselinesOfOtherObservations(next);
        return next;
    }

    /// <summary>
    /// Advances the observation index for test purposes, allowing tests to set up
    /// the session state before calling ObservationLoopAsync or ImagingLoopAsync directly.
    /// </summary>
    internal int AdvanceObservationForTest() => AdvanceObservation();

    /// <summary>
    /// Seeds a baseline for a specific observation index. Used by FOV obstruction tests
    /// to set up the "previous target's baseline" referenced by <c>ScoutAndProbeAsync</c>
    /// without running the full prior observation through the imaging loop.
    /// </summary>
    internal void SetBaselineForObservationForTest(int obsIndex, FrameMetrics[] baseline)
        => _baselineByObservation[obsIndex] = baseline;

    private void SetPhase(SessionPhase newPhase)
    {
        var old = _phase;
        _phase = newPhase;
        _currentActivity = null; // reset on phase change

        // Reset camera states when leaving Observing (abort/complete/fail)
        if (old is SessionPhase.Observing && newPhase is not SessionPhase.Observing)
        {
            _cameraStates = CameraExposureState.UnsetFor(_cameraStates.Length);
        }
        _phaseTimeline.Enqueue(new PhaseTimestamp(newPhase, _timeProvider.GetUtcNow()));
        _logger.LogInformation("Session phase: {OldPhase} → {NewPhase}", old, newPhase);
        PhaseChanged?.Invoke(this, new SessionPhaseChangedEventArgs(old, newPhase));
    }

    /// <summary>
    /// Polls focuser position, temperature, and moving state for all OTAs.
    /// Updates <see cref="_cameraStates"/> in place. Called each imaging tick.
    /// </summary>
    internal async ValueTask PollDeviceStatesAsync(CancellationToken cancellationToken)
    {
        // Poll focuser state per OTA
        for (var i = 0; i < Setup.Telescopes.Length && i < _cameraStates.Length; i++)
        {
            var telescope = Setup.Telescopes[i];
            var current = _cameraStates[i];

            var focPos = current.FocusPosition;
            var focTemp = current.FocuserTemperature;
            var focMoving = current.FocuserIsMoving;

            if (telescope.Focuser?.Driver is { Connected: true } focuser)
            {
                // Whether it moves is asked first, as of the mount below: where it says no, the position is the one it stands at.
                var isMoving = await PollDriverReadOrNullAsync(focuser, focuser.GetIsMovingAsync, cancellationToken);
                var position = await PollDriverReadOrNullAsync(focuser, focuser.GetPositionAsync, cancellationToken);
                if (isMoving is false && position is { } stands)
                {
                    NoteFocuserStands(focuser, stands);
                }
                (focMoving, focPos) = (isMoving ?? focMoving, position ?? focPos);
                focTemp = await PollDriverReadAsync(focuser, focuser.GetTemperatureAsync, focTemp, cancellationToken);
            }

            if (focPos != current.FocusPosition || focTemp != current.FocuserTemperature || focMoving != current.FocuserIsMoving)
            {
                _cameraStates[i] = current with
                {
                    FocusPosition = focPos,
                    FocuserTemperature = focTemp,
                    FocuserIsMoving = focMoving
                };
            }
        }

        // Poll mount state
        var mount = Setup.Mount.Driver;
        if (mount.Connected)
        {
            // Whether it slews is asked first: all that is read after a "no" is of one pose. Asked after the hour angle, a flip that ended in between gave the
            // hour angle of the one side with the pier side of the other, which is hours past the meridian limit.
            // Slewing BEFORE tracking: on the SkyWatcher driver IsSlewingAsync is the goto-completion hook
            // that resumes tracking, so read the other way round a poll can see "not slewing, not
            // tracking" for a mount that is fine -- exactly the signature the driver-stop detector below
            // looks for.
            var isSlewing = await PollDriverReadAsync(mount, mount.IsSlewingAsync, _mountState.IsSlewing, cancellationToken);
            var raRead = await PollDriverReadOrNullAsync(mount, mount.GetRightAscensionAsync, cancellationToken);
            var decRead = await PollDriverReadOrNullAsync(mount, mount.GetDeclinationAsync, cancellationToken);
            if (raRead is { } atRa && decRead is { } atDec)
            {
                NoteMountStood(atRa, atDec);
            }
            var (ra, dec) = (raRead ?? _mountState.RightAscension, decRead ?? _mountState.Declination);

            // Derive J2000 coords so the sky-map reticle renders in the same frame as catalog
            // stars/objects. Treating the native topocentric (JNOW) read as J2000 is off by ~22'
            // of precession in 2026 -- enough to look like a real pointing error on the map. Mirrors
            // AppSignalHandler.SamplePreviewMountAsync's idle-path conversion (same shared
            // EquatorialFrameConversion helper) so the reticle is identical whether or not a session
            // is running. J2000-native mounts pass the native values through unchanged.
            var (raJ2000, decJ2000) = (double.NaN, double.NaN);
            if (!double.IsNaN(ra) && !double.IsNaN(dec))
            {
                if (mount.EquatorialSystem == EquatorialCoordinateType.J2000)
                {
                    (raJ2000, decJ2000) = (ra, dec);
                }
                else if (mount.EquatorialSystem == EquatorialCoordinateType.Topocentric)
                {
                    _mountStateTransform ??= await TryGetTransformAsync(cancellationToken);
                    if (_mountStateTransform is { } transform)
                    {
                        transform.DateTime = _timeProvider.GetUtcNow().UtcDateTime;
                        if (EquatorialFrameConversion.TopocentricToJ2000(transform, ra, dec) is { } j2000)
                        {
                            (raJ2000, decJ2000) = j2000;
                        }
                        else
                        {
                            // Transform not fully initialised (e.g. built before the site sync) ->
                            // drop it so the next poll rebuilds from the now-valid site. J2000 stays
                            // NaN this tick and the overlay falls back to the native read.
                            _mountStateTransform = null;
                        }
                    }
                }
            }

            var hourAngle = await PollDriverReadAsync(mount, mount.GetHourAngleAsync, _mountState.HourAngle, cancellationToken);
            var isTracking = await PollSignOfLifeAsync(mount, mount.IsTrackingAsync, cancellationToken) ?? _mountState.IsTracking;
            // The rate the mount really tracks at, whoever set it (the Preview's Track row shows it).
            var trackingRate = isTracking
                ? (await PollDriverReadAsync(mount, mount.GetTrackingSpeedAsync, _mountState.TrackingRate ?? TrackingSpeed.None, cancellationToken)).OrUnknown()
                : null;
            // Null on every driver that cannot model its axis (the interface default), carried as NaN like
            // the other unknowns in MountState; the limit falls back to the hour angle for it.
            var primaryAxisAngleDeg = await PollDriverReadAsync(
                mount, async ct => await mount.GetAxisAngleAsync(TelescopeAxis.Primary, ct) ?? double.NaN,
                _mountState.PrimaryAxisAngleDeg, cancellationToken);

            // Null where this poll got no answer: the last known side is shown on, and the latch below waits for a poll that got one.
            var pierSide = await PollDriverReadOrNullAsync(mount, mount.GetSideOfPierAsync, cancellationToken);

            _mountState = new MountState(
                RightAscension: ra,
                Declination: dec,
                HourAngle: hourAngle,
                PierSide: pierSide ?? _mountState.PierSide,
                IsSlewing: isSlewing,
                IsTracking: isTracking,
                RaJ2000: raJ2000,
                DecJ2000: decJ2000,
                // On the run's one site. The configured site alone left a run that named none at NaN all
                // night, which switches the horizon test off (#798).
                Altitude: SiteContext.AltitudeDegrees(Site?.Latitude ?? double.NaN, hourAngle, dec),
                PrimaryAxisAngleDeg: primaryAxisAngleDeg,
                TrackingRate: trackingRate,
                PositionLost: mount.PositionLoss?.Describe(mount.Name));

            // A mount that lost its position reads a home it is not at: no pier side to latch, no stop to read as a limit
            // (the power loss stopped it) and no limit on encoders that lie. The run asks what to do instead (#1954).
            if (mount.PositionLoss is not null)
            {
                await ResolveMountPositionLossAsync(mount, cancellationToken);
                return;
            }

            // Nor of one that came back from a lost connection pointing somewhere else (LookWhereTheMountPointsAsync): it was stopped, and a park for its
            // limit would set out from where it is not.
            if (PositionLostEndsRun)
            {
                return;
            }

            // Accept the reported pier side ONLY on the edge where a slew has just finished. A goto is
            // the only thing in ordinary operation that carries a tube across the pier, so that is the
            // one moment the report is certainly right -- on a mount that merely COMPUTES the state it
            // drifts from then on, turning over as the POINTING crosses the meridian while the tube
            // stays put. Holding the landed value is what makes Session.GetSideOfPierAsync canonical.
            // A flip that the image confirmed is taken like such a landing (CompleteMeridianFlipAsync).
            //
            // Deliberately NOT seeded from the first poll. A seed looks harmless and is not: with no
            // goto behind it, it is just the driver's own answer wearing the word "verified", and the
            // safety limit -- which asked for a verified state precisely so it could refuse a computed
            // one -- would then be silenced by the very report it refused. Before the first goto there
            // is no evidence, and Unknown is the honest answer.
            if (isSlewing)
            {
                _pierSideMayHaveMoved = true;
            }
            else if (_pierSideMayHaveMoved && pierSide is { } landed)
            {
                _verifiedPointingState = landed;
                _pierSideMayHaveMoved = false;
            }

            DetectDriverEnforcedStop(isTracking, isSlewing);
            await EnforceMountLimitsAsync(mount, cancellationToken);
        }
    }

    /// <summary>
    /// P5: a mount that stopped tracking while nothing here asked it to has enforced a limit of its own
    /// (or stalled). Latches <see cref="MountLimitVerdict.DriverEnforcedStop"/> and ends the run the way a
    /// configured limit does -- and, unlike a configured limit, does so whether or not
    /// <see cref="Setup.MountLimits"/> is set, because the driver's limit exists whether or not ours does.
    /// </summary>
    private void DetectDriverEnforcedStop(bool isTracking, bool isSlewing)
    {
        if (isTracking)
        {
            _sawTracking = true;
            _mountStopCommanded = false;
            _untrackedPolls = 0;
            return;
        }

        if (!_sawTracking || isSlewing || _mountStopCommanded || _limitReached)
        {
            _untrackedPolls = 0;
            return;
        }

        if (++_untrackedPolls < DriverStopDebouncePolls)
        {
            return;
        }

        _limitVerdict = MountLimitVerdict.DriverEnforcedStop;
        _limitReached = true;
        _logger.LogWarning("Mount safety limit: {Verdict}", _limitVerdict.Describe());
    }

    /// <summary>
    /// Evaluates this rig's configured mechanical limits against the state just polled, and acts on
    /// the verdict once per entry into the limit; again only where the mount did not stop.
    /// </summary>
    /// <remarks>
    /// <para>Lives on the poll rather than the imaging tick because the poll is what every slew
    /// wait and focus routine already calls -- a limit that only fired between exposures would
    /// watch a mount drive into a pier during a goto and say nothing.</para>
    ///
    /// <para><b>The latch is the whole reason this is not just an <c>if</c>.</b> The poll runs
    /// continuously, so acting per-poll would re-command a park every tick and restart the park slew
    /// forever, never arriving -- GSS's <c>SlewState != SlewType.SlewPark</c> guard, ported as
    /// <see cref="MountLimits"/>' <c>alreadyActed</c>. It downgrades to Warn rather than clearing,
    /// so the user keeps being told they are still in the limit.</para>
    ///
    /// <para>Acting is deliberately best-effort and does NOT gate the run's exit: whether the stop
    /// succeeded or not, the imaging loop is told to finish. A limit we could not act on is a
    /// stronger reason to end the night, not a weaker one.</para>
    /// </remarks>
    private async ValueTask EnforceMountLimitsAsync(IMountDriver mount, CancellationToken cancellationToken)
    {
        // A driver-enforced stop is latched for the rest of the run; a configured limit evaluating Clear
        // afterwards must not overwrite the verdict the run is ending on.
        if (Setup.MountLimits is not { Enabled: true } limits || _limitVerdict.Kind is MountLimitKind.DriverEnforced)
        {
            return;
        }

        // Not clear, and not past anything: what was last found of it stands. (A mount that never said its pier side is judged without one.)
        var pierSideIsOwed = _pierSideMayHaveMoved && _mountState.PierSide is not PointingState.Unknown;
        if (!MountLimits.CanBeJudged(_mountState.IsSlewing || pierSideIsOwed, _mountState.PrimaryAxisAngleDeg))
        {
            return;
        }

        // The limit answers a mount that tracks past it, and a goto that goes there. One that stands past it was stopped there, by the node in the evening or
        // by the limit last night, or is parked there: it goes no further, and the goto that follows takes it out. Told to stop for where it stood, a run ended
        // at its first target.
        if (!_mountState.IsSlewing)
        {
            _stoodStill = !_mountState.IsTracking;
        }

        // The pointing state is what tells the decider which way the hour angle counts: a rig that has
        // flipped is safe however far west it tracks, and the first cut of this stopped every such rig
        // ~30 min after its flip. The axis angle, where the driver has one, makes even that moot -- it
        // is the mechanical fact the hour angle only estimates. See MountLimits.Evaluate's remarks.
        // The VERIFIED state, not the raw report: on a computed-pier driver the report reads as
        // post-flip west of the meridian whatever the tube did, and the two-argument overload rightly
        // refuses it -- but this session has better than Unknown to offer. _verifiedPointingState is
        // latched where the goto landed and moved only by a flip the image confirmed, so it is the
        // same answer GetSideOfPierAsync hands the guider. Fresh here: PollDeviceStatesAsync updates
        // the latch immediately before calling this. MountLimitWatcher has no session and no latch,
        // so it keeps the two-argument overload.
        var verdict = MountLimits.Evaluate(
            _mountState.HourAngle,
            MountLimits.TrustedPointingState(
                mount.PointingStateSource, _mountState.PierSide, _verifiedPointingState),
            _mountState.PrimaryAxisAngleDeg,
            _mountState.Altitude, _mountState.IsTracking && !_mountState.IsSlewing, _limitActed || _stoodStill, limits, _mountState.Declination);
        if (verdict.IsBreached)
        {
            // What the operator reads says what THIS mount will do: a tracker that cannot be stopped is not said to be
            // about to stop, or to have stopped (#1483).
            verdict = verdict with
            {
                MountCannotBeStopped = MountLimits.CannotBeStopped(mount.CanSetTracking, mount.CanPark, verdict.Kind, limits),
                MountDoesNotTrack = verdict.Latched && !_limitActed,
            };
        }

        if (!verdict.IsBreached)
        {
            _stoodStill = false;
            if (Volatile.Read(ref _limitActed))
            {
                _logger.LogInformation("Mount is clear of its safety limits again.");
                Volatile.Write(ref _limitActed, false);
            }
            // The limit's own park takes the mount out of it. The run still ends on what it reached, and says so.
            if (!_limitReached)
            {
                _limitVerdict = verdict;
            }
            return;
        }

        _limitVerdict = verdict;

        if (verdict.IsWarningOnly || verdict.Response is MountLimitResponse.Warn)
        {
            _logger.LogWarning("Mount safety limit: {Verdict}", verdict.Describe());
            return;
        }

        // Describe() is a full sentence already, and ActingNote() says what is done about it: the response, or for a
        // mount nothing here can stop, that no command is sent. It said "Responding with StopTracking" of such a mount,
        // and a second line then repeated the verdict's own words (#2333).
        _logger.LogError("Mount safety limit: {Verdict} {Acting}", verdict.Describe(), verdict.ActingNote());
        _limitReached = true;
        _mountStopCommanded = true;
        if (verdict.Response is MountLimitResponse.Park && mount.CanPark)
        {
            _mountSentToPark = true;
        }
        Volatile.Write(ref _limitActed, await MountLimitAction.CarryOutAsync(mount, verdict, _mountState.IsSlewing, _logger, cancellationToken));
    }

    internal void AppendGuideErrorSample(GuideErrorSample sample)
    {
        _guideSamples.Add(sample);
    }

    /// <summary>
    /// Records one guide correction as a guide sample, stamped with the guide FRAME's time
    /// (<see cref="Devices.Guider.IGuider.GuideCorrectionEvent"/>), so the open exposure's
    /// <see cref="ExposureGuideTally"/> (which is what a light's <c>GUIDE*</c> cards are read from) counts real
    /// corrections and <c>GUIDEN</c> counts guide frames, not polls (#821). Runs on the
    /// guider's thread: <see cref="_guideSamples"/> is the lock-free <see cref="CircularBuffer{T}"/>, so no lock.
    /// <para>A correction with no measured error appends nothing (null is not zero), and a pending dither
    /// mark waits for the next real sample.</para>
    /// </summary>
    private void OnGuideCorrection(object? sender, Devices.Guider.GuideCorrectionEventArgs e)
    {
        if (e is not { RaError: { } raErr, DecError: { } decErr })
        {
            return;
        }

        var isDither = Interlocked.Exchange(ref _ditherPending, false);
        var isSettling = _guiderState is "Settling";
        RecordGuideSample(new GuideErrorSample(
            e.FrameTime, raErr, decErr, e.RaCorrectionMs, e.DecCorrectionMs, isDither, isSettling));
    }

    /// <summary>
    /// The recording body of <see cref="OnGuideCorrection"/>: appends to the graph's ring AND folds the
    /// sample into every open per-exposure tally, so a light's cards cover all of its corrections however
    /// short the ring is (#2100). Internal so a test can feed samples without a guider.
    /// </summary>
    internal void RecordGuideSample(GuideErrorSample sample)
    {
        AppendGuideErrorSample(sample);

        // Lock-free: the slot array is replaced whole only at the top of a run; each slot is swapped with a
        // CAS loop because the imaging loop (opening a window) and this guider thread (adding) both write it,
        // and the tally is immutable so a lost race just retries on the winner's value.
        var slots = Volatile.Read(ref _exposureTallies);
        for (var i = 0; i < slots.Length; i++)
        {
            while (Volatile.Read(ref slots[i]) is { } current)
            {
                var next = current.Add(sample);
                if (ReferenceEquals(next, current) || ReferenceEquals(Interlocked.CompareExchange(ref slots[i], next, current), current))
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Opens OTA <paramref name="otaIndex"/>'s tally over [<paramref name="start"/>, start + duration],
    /// seeded from the ring's samples already inside the window. A sample both seeded and delivered later
    /// is counted once (the tally ignores a timestamp not after its last).
    /// </summary>
    internal void OpenExposureGuideWindow(int otaIndex, DateTimeOffset start, TimeSpan duration)
    {
        var slots = Volatile.Read(ref _exposureTallies);
        if (otaIndex < 0 || otaIndex >= Setup.Telescopes.Length)
        {
            return;
        }

        if (slots.Length != Setup.Telescopes.Length)
        {
            // A path that never went through AllocateObservableState (a test seam): size the slots once, by CAS.
            Interlocked.CompareExchange(ref _exposureTallies, new ExposureGuideTally?[Setup.Telescopes.Length], slots);
            slots = Volatile.Read(ref _exposureTallies);
        }

        var tally = new ExposureGuideTally(start, duration);
        foreach (var sample in GuideSamples)
        {
            tally = tally.Add(sample);
        }

        // A new exposure replaces whatever the slot held, so this is an unconditional swap, not a CAS loop.
        // A sample recorded between the snapshot above and the swap is folded in again below (idempotent
        // through the last-included rule). That rule assumes samples reach a tally in time order: one that missed
        // the slot before the swap is dropped by the re-fold if a NEWER sample lands in the new tally first, since
        // the tally ignores a timestamp not after its last. The window is the microseconds between the swap and the
        // re-fold against a guide cadence of seconds, and the cost is one sample of an exposure's count.
        Interlocked.Exchange(ref slots[otaIndex], tally);

        // A sample recorded between the ring snapshot and the publish reached no open slot: fold it in now.
        foreach (var sample in GuideSamples)
        {
            while (Volatile.Read(ref slots[otaIndex]) is { } current)
            {
                var next = current.Add(sample);
                if (ReferenceEquals(next, current) || ReferenceEquals(Interlocked.CompareExchange(ref slots[otaIndex], next, current), current))
                {
                    break;
                }
            }
        }
    }

    /// <summary>The guide cards of OTA <paramref name="otaIndex"/>'s open exposure, or null (no window, or no sample).</summary>
    internal GuidingStats? ExposureGuideStats(int otaIndex)
    {
        var slots = Volatile.Read(ref _exposureTallies);
        return otaIndex >= 0 && otaIndex < slots.Length ? Volatile.Read(ref slots[otaIndex])?.ToStats() : null;
    }

    /// <summary>
    /// Records <paramref name="guider"/>'s corrections as guide samples until disposed. Taken for the
    /// stretches where guide samples were polled before (#821): the imaging loop and the guider's
    /// calibration and first settle (<see cref="GuideStatsPoller"/>).
    /// </summary>
    private GuideCorrectionListener ListenForGuideCorrections(Devices.Guider.IGuider guider)
    {
        var handler = new EventHandler<Devices.Guider.GuideCorrectionEventArgs>(OnGuideCorrection);
        guider.GuideCorrectionEvent += handler;
        return new GuideCorrectionListener(guider, handler);
    }

    private readonly struct GuideCorrectionListener(
        Devices.Guider.IGuider guider,
        EventHandler<Devices.Guider.GuideCorrectionEventArgs> handler) : IDisposable
    {
        public void Dispose() => guider.GuideCorrectionEvent -= handler;
    }

    internal void UpdateGuideStats(GuideStats stats)
    {
        _lastGuideStats = stats;
    }

    /// <summary>
    /// Allocates the per-telescope observable-surface arrays (camera states, last-captured images, viewer
    /// channels, frame metrics + history) so the telemetry properties don't index empty arrays. Called at the
    /// top of every run entry point (<see cref="RunAsync"/>, <see cref="RunFlatsOnlyAsync"/>). Before it, a poll looks at no telescope.
    /// </summary>
    internal void AllocateObservableState()
    {
        _cameraStates = CameraExposureState.UnsetFor(Setup.Telescopes.Length);
        ReleaseCapturedImages();
        EnsureCapturedImageSlots();
        _viewerChannels = new Imaging.Channel[]?[Setup.Telescopes.Length];
        _lastFrameMetrics = new FrameMetrics[Setup.Telescopes.Length];
        _frameMetricsHistory = CreateFrameMetricsHistory(Setup.Telescopes.Length);
        _exposureTallies = new ExposureGuideTally?[Setup.Telescopes.Length];
    }

    /// <summary>
    /// One buffer per OTA, sized to the drift-trend window
    /// (<see cref="SessionConfiguration.FocusDriftSampleSize"/>).
    /// </summary>
    private CircularBuffer<FrameMetrics>[] CreateFrameMetricsHistory(int scopes)
    {
        var history = new CircularBuffer<FrameMetrics>[scopes];
        for (var i = 0; i < scopes; i++)
        {
            history[i] = new CircularBuffer<FrameMetrics>(Math.Max(1, Configuration.FocusDriftSampleSize));
        }
        return history;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _failureReason = null;
        _observingEndedBy = null;

        // Claim the equipment for the whole run -- BEFORE the main try, so a conflict is reported as a
        // plain failure rather than running the finally over hardware we never owned. Held across
        // Finalise too: parking the mount and warming the cameras is exactly when a stray disconnect
        // does the most damage.
        using var _equipment = TryAcquireEquipmentForRun("the imaging session");
        if (_equipment is null)
        {
            return;
        }

        try
        {
            AllocateObservableState();
            var active = AdvanceObservation();
            // run initialisation code
            if (active == 0)
            {
                SetPhase(SessionPhase.Initialising);
                if (!await InitialisationAsync(cancellationToken))
                {
                    _logger.LogError("Initialization failed, aborting session.");
                    _failureReason ??= "Could not get the equipment ready. Check the log for the step that failed.";
                    SetPhase(SessionPhase.Failed);
                    return;
                }
            }
            else if (ActiveObservation is null)
            {
                _logger.LogInformation("Session complete, finished {ObservationCount} observations, finalizing.", _activeObservation);
                SetPhase(SessionPhase.Complete);
                return;
            }

            // Initial device state poll after all devices are connected
            await PollDeviceStatesAsync(cancellationToken);

            // A mount that came up having lost its position was asked about by that poll: a decline ends the run before
            // anything moves, and a restore needs no repoint yet, since nothing has been pointed (#1954).
            if (PositionLostEndsRun)
            {
                SetPhase(SessionPhase.Failed);
                return;
            }
            Interlocked.Exchange(ref _repointAfterPositionRestore, 0);

            // Optional dusk (evening) twilight sky-flat block. Runs at session start -- while the sky is still
            // in twilight, before the wait-for-dark -- and cools to the imaging setpoint first so the flats
            // match the light-frame temperature. Independent of the end-of-session (dawn) hook so both dusk
            // and dawn flats can be captured in one night (insurance against a clouded dawn). Skipped cleanly
            // when the dusk window has already passed (see TakeSkyFlatsAsync).
            if (Configuration.TakeSkyFlatsAtDusk)
            {
                SetPhase(SessionPhase.Cooling);
                await CoolCamerasForImagingAsync(cancellationToken).ConfigureAwait(false);

                SetPhase(SessionPhase.Flats);
                try
                {
                    if (!await TakeSkyFlatsAsync(TwilightPeriod.Dusk, cancellationToken).ConfigureAwait(false))
                    {
                        SetPhase(SessionPhase.Failed);
                        return;
                    }
                }
                catch (Exception ex) when (ex is not SessionFailedException && !cancellationToken.IsCancellationRequested)
                {
                    // As at the end of the night (below): flats that fail cost no exposure, so the night goes on without them.
                    _logger.LogError(ex, "Dusk sky flats failed; the night goes on without them.");
                }
            }

            SetPhase(SessionPhase.WaitingForDark);
            await WaitUntilTenMinutesBeforeAmateurAstroTwilightEndsAsync(cancellationToken).ConfigureAwait(false);

            // Unparked only now the wait is over (N.I.N.A. unparks on its sequence start too), never during it.
            if (!await UnparkForRunAsync(cancellationToken).ConfigureAwait(false))
            {
                SetPhase(SessionPhase.Failed);
                return;
            }

            SetPhase(SessionPhase.Cooling);
            await CoolCamerasForImagingAsync(cancellationToken).ConfigureAwait(false);

            SetPhase(SessionPhase.RoughFocus);
            if (!await InitialRoughFocusAsync(cancellationToken))
            {
                _logger.LogError("Failed to focus cameras (first time), aborting session.");
                _failureReason ??= "Could not achieve initial focus. Check that the covers are open, the sky is clear, and the focuser is near focus.";
                SetPhase(SessionPhase.Failed);
                return;
            }

            // Cloud gate (C): the zenith rough-focus gauge is an obstruction-free read of transparency.
            // If even the zenith is crushed, the whole sky is clouded; hold and re-gauge before sinking
            // the night into thick cloud. No-op when the sky reads clear or no valid gauge exists.
            await WaitForCloudGateAsync(cancellationToken);

            SetPhase(SessionPhase.AutoFocus);
            if (!await AutoFocusAllTelescopesAsync(cancellationToken))
            {
                _logger.LogWarning("Auto-focus did not converge for all telescopes, proceeding with rough focus.");
            }

            SetPhase(SessionPhase.CalibratingGuider);
            await CalibrateGuiderAsync(cancellationToken).ConfigureAwait(false);

            SetPhase(SessionPhase.Observing);
            await ObservationLoopAsync(cancellationToken).ConfigureAwait(false);
            // What follows (flats) is no observation's: its own gain and offset end with it.
            _observationUnderWay = null;

            // Then no end-of-night flats either, which may slew a mount nobody knows the position of.
            FailIfPositionLost();

            // Optional end-of-session flat block. Runs on normal completion only (an abort/exception
            // skips straight to Finalise), and BEFORE Finalise warms the cameras so the flats are taken
            // at the imaging setpoint temperature.
            if (Configuration.TakeFlatsOnSessionEnd)
            {
                SetPhase(SessionPhase.Flats);
                try
                {
                    await TakeFlatsAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Best-effort backstop: a flats failure at the END of a successful night (flaky cover
                    // I/O, capture error) must never flip the session to Failed -- the night's exposures
                    // are unaffected. Contrast init, where a cover that fails to CONNECT fails the session
                    // deliberately (a flip-flat we cannot open leaves the OTA blind). Cancellation still
                    // propagates to the abort path.
                    _logger.LogError(ex, "End-of-session flats failed; continuing to Finalise.");
                }
            }

            // Lost during the flats: the lights are safe, but the mount is not parked.
            FailIfPositionLost();

            if (_observingEndedBy is { } endedBy)
            {
                throw new SessionFailedException(endedBy);
            }

            SetPhase(SessionPhase.Complete);
        }
        catch (OperationCanceledException)
        {
            SetPhase(SessionPhase.Aborted);
        }
        catch (SessionFailedException sfe)
        {
            // A deliberate abort with a user-facing reason (e.g. a device that failed to connect at init).
            // The message goes to FailureReason verbatim; the technical cause to the log.
            _logger.LogError(sfe.InnerException ?? sfe, "Session failed: {Reason}", sfe.Message);
            _failureReason = sfe.Message;
            SetPhase(SessionPhase.Failed);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Exception while in main run loop, unrecoverable, aborting session.");
            _failureReason = $"Unexpected error: {e.Message}";
            SetPhase(SessionPhase.Failed);
        }
        finally
        {
            // Remember terminal state so we can restore it after Finalise
            var terminalPhase = _phase;

            // Finalise must complete: park mount, warm cameras, close covers.
            // Uses CancellationToken.None because interrupting warmup could damage hardware.
            SetPhase(SessionPhase.Finalising);
            await Finalise(CancellationToken.None).ConfigureAwait(false);

            // Restore the terminal state so the UI shows Complete/Aborted/Failed, not Finalising
            EndIn(terminalPhase);
        }
    }


    public async ValueTask DisposeAsync()
    {
        // Normally empty already (a run's finaliser empties them); this covers a session that never ran one.
        ReleaseCapturedImages();

        await Setup.DisposeAsync();

        GC.SuppressFinalize(this);
    }

    /// <summary>How often <see cref="GuideStatsPoller"/> polls: it sleeps beside the run on the run's clock, which a test tells apart by this.</summary>
    internal static readonly TimeSpan GuideStatsPollInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Polls guide stats and settle progress on a timer, feeding the UI during phases
    /// where the imaging loop isn't running (e.g. calibration + initial settle).
    /// Disposed when the calling scope ends.
    /// </summary>
    private sealed class GuideStatsPoller : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly Task _task;
        private readonly GuideCorrectionListener _corrections;

        public GuideStatsPoller(Session session, Devices.Guider.IGuider guider, ITimeProvider timeProvider, CancellationToken parentToken)
        {
            // The guide samples come from the guider's own corrections, not from this poll (#821).
            _corrections = session.ListenForGuideCorrections(guider);
            _cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
            _task = Task.Run(async () =>
            {
                var ct = _cts.Token;
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        var (appState, _) = await guider.GetStatusAsync(ct);
                        session.UpdateGuiderState(appState);
                        session._guiderSettleProgress = await guider.GetSettleProgressAsync(ct);

                        if (await guider.GetStatsAsync(ct) is { } gs)
                        {
                            session.UpdateGuideStats(gs);
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch { /* ignore transient errors */ }

                    await timeProvider.SleepAsync(GuideStatsPollInterval, ct);
                }
            }, _cts.Token);
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            try { await _task; } catch { /* expected */ }
            _cts.Dispose();
            _corrections.Dispose();
        }
    }
}

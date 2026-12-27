using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TianWen.Hosting.Dto;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;

namespace TianWen.Hosting;

public interface IHostedSession : IHostedService
{
    /// <summary>
    /// The node's session: the one going on, or the last one to end, until the next start replaces it. A
    /// finished run stays readable so a client polling <c>/session/state</c> sees how it ended. Null when the
    /// node's latest run is not a session (<see cref="CurrentRun"/>).
    /// </summary>
    ISession? CurrentSession { get; }

    /// <summary>
    /// <see cref="CurrentSession"/> with the id the node names it by for as long as it is the one on show (P5b part 7), in
    /// ONE read, so a state is never of one run and named for another: a client's cursor into a session's histories names
    /// the session, and one naming another gets them whole.
    /// </summary>
    (ISession Session, Guid Id)? CurrentSessionWithId { get; }

    /// <summary>
    /// The node's latest run that is not a session (a dark library, P5), going on or the last to end, until the next
    /// start replaces it; null when the latest run is a session, or none has been.
    /// </summary>
    INodeRun? CurrentRun { get; }

    /// <summary>Whether a run is going on now, of any kind. A run that has ended does not block the next start.</summary>
    bool IsRunning { get; }

    /// <summary>The kind of the run going on now, or null when none is: what a refused start names.</summary>
    NodeRunKind? RunningKind { get; }

    /// <summary>
    /// Active profile ID, set before starting a session or via profile/switch. Node state, kept in the data root
    /// (<see cref="NodeSettings"/>), so a restarted node is set up as it was.
    /// </summary>
    Guid? ActiveProfileId { get; }

    /// <summary>Targets queued before session start. Drained into the session when it begins.</summary>
    IReadOnlyList<PendingTarget> PendingTargets { get; }

    /// <summary>
    /// A full-fidelity schedule pushed by a driving client, or empty. Takes precedence over
    /// <see cref="PendingTargets"/> at session start, because it carries the scheduler's slot times and
    /// per-filter plans that <see cref="PendingTarget"/> cannot express.
    /// </summary>
    ImmutableArray<ScheduledObservation> PendingSchedule { get; }

    /// <summary>
    /// The session's outstanding user prompt, or null. Exposed on <c>/session/state</c> as well as via
    /// the <c>PROMPT-REQUESTED</c> broadcast: polling is the authoritative channel for a mirroring
    /// client, so a prompt that is only ever pushed would be unanswerable by a client that connected
    /// after it fired (or that dropped the socket while it was open).
    /// </summary>
    SessionPromptEventArgs? PendingPrompt { get; }

    /// <summary>Most recent notifications, oldest first.</summary>
    ImmutableArray<NotificationDto> Notifications { get; }

    /// <summary>Makes <paramref name="profileId"/> the active profile, kept for the node's next start too.</summary>
    Task SetActiveProfileAsync(Guid profileId, CancellationToken cancellationToken);
    void AddTarget(PendingTarget target);
    void ClearTargets();

    /// <summary>Replaces the pending schedule. An empty array clears it.</summary>
    void SetSchedule(ImmutableArray<ScheduledObservation> schedule);

    /// <summary>
    /// Answers the outstanding prompt. Returns false when there is none (a stale client retry, or a
    /// race with the session cancelling its own prompt) rather than throwing.
    /// </summary>
    bool TryRespondToPrompt(bool proceed);

    void AddNotification(NotificationDto notification);

    /// <summary>
    /// Completes once the node has discovered its profiles and devices. That starts with the host but in
    /// the background, so the server is listening at once; a start waits here instead, and the wait
    /// belongs to the caller's token.
    /// </summary>
    Task WhenInitialisedAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Runs <paramref name="run"/> over <paramref name="session"/> as the node's run, on a token the NODE
    /// owns, never a request's: it is cancelled by <see cref="TryAbort"/> and by the host stopping, and by
    /// nothing a client's connection does. A run that has ended is replaced, its session disposed before
    /// this one touches the rig.
    /// </summary>
    /// <param name="kind">What kind of run it is, and <paramref name="profileId"/> the profile it runs on: what the
    /// node's journal records, so a node started after this one crashed can say which run was interrupted.</param>
    /// <returns><see langword="false"/> when another run is going on, in which case the session is still
    /// the caller's to dispose.</returns>
    Task<bool> TryStartAsync(ISession session, NodeRunKind kind, Guid profileId, Func<ISession, CancellationToken, Task> run);

    /// <summary>
    /// Runs <paramref name="run"/> as the node's run, exactly as a session is run: on the node's token, one run at a
    /// time, replacing the last run to end (disposed before this one touches the rig), recorded in the journal as its
    /// <see cref="INodeRun.Kind"/>.
    /// </summary>
    /// <param name="profileId">The profile it runs on, for the journal; the active profile, for a run that uses none.</param>
    /// <returns><see langword="false"/> when another run is going on, in which case <paramref name="run"/> is still the
    /// caller's to dispose.</returns>
    Task<bool> TryStartAsync(INodeRun run, Guid profileId);

    /// <summary>
    /// Asks the run going on to stop. Its token is cancelled and it ends through its own Finalise (park,
    /// warm-up, covers), which the returned task completes after; its session is left readable, never
    /// disposed under it. Null when nothing is running.
    /// </summary>
    Task? TryAbort();

    /// <summary>
    /// <see cref="TryAbort()"/>, only while <paramref name="run"/> is the run going on: a stop meant for one run must never
    /// abort a run that replaced it between the caller's look and its stop. Null when <paramref name="run"/> is not going on.
    /// </summary>
    Task? TryAbort(INodeRun run);
}

internal class HostedSession(ISessionFactory sessionFactory, IDeviceHub hub, ITimeProvider timeProvider, NodeSettingsStore settings, ILogger<HostedSession> logger, IDeviceDiscovery? discovery = null)
    : IHostedSession
{
    /// <summary>
    /// Notification history depth. Deep enough that a client attaching part-way through a night still
    /// sees the run's story, shallow enough to stay a bounded in-memory cost.
    /// </summary>
    private const int NotificationCapacity = 200;

    /// <summary>
    /// How long the host may take to stop: a session's Finalise warm-up (cannot be cut short) and then the hub's own
    /// cameras, one after the other under one token. It is sized for the 2 C/min default (#1839): a warm-up of 30 C plans 15
    /// minutes, and one whose cooler does not follow is let go at about twice that, leaving room for the hub's. A slower
    /// configured rate is not covered: a session's Finalise warm-up at the GUI's 0.5 C/min floor plans 60 minutes by itself, so
    /// a host stop can still cut it off.
    /// </summary>
    internal static readonly TimeSpan ShutdownBudget = TimeSpan.FromMinutes(60);

    // The node's run, replaced WHOLE by compare-and-swap, so two starts cannot both win and a finished run
    // needs no clearing: the next start swaps it out. A run's body waits until its start has won the swap
    // (NodeRun.Release), so no run touches the rig before it owns the node.
    private NodeRun? _run;

    // The node's own lifetime: device discovery runs on it. Runs have their own tokens, cancelled only by an
    // abort, because a run must end through its Finalise rather than be cut off by whatever stops the host.
    private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
    private volatile Task _initialisation = Task.CompletedTask;
    private int _waitingForInitialisation;

    private SessionPromptEventArgs? _pendingPrompt;
    private ImmutableArray<ScheduledObservation> _pendingSchedule = [];
    private readonly List<PendingTarget> _pendingTargets = [];

    // System.Threading.Lock rather than an object: the standing rule in CLAUDE.md. The list itself
    // cannot be handed out immutably (callers Add/Clear/Drain individual items), so the lock stays --
    // it guards only these three O(n) list operations, is never taken from a render thread, and the
    // reads it serialises already copy out.
    private readonly Lock _targetLock = new Lock();

    // Node.Lib's ring, shared with pilot's node (TianWen.Lib keeps its own copy for the browser build).
    private readonly Node.Lib.CircularBuffer<NotificationDto> _notifications = new Node.Lib.CircularBuffer<NotificationDto>(NotificationCapacity);

    public ISession? CurrentSession => Volatile.Read(ref _run)?.Session;

    public (ISession Session, Guid Id)? CurrentSessionWithId =>
        Volatile.Read(ref _run) is { Session: { } session } run ? (session, run.SessionId) : null;

    public INodeRun? CurrentRun => Volatile.Read(ref _run)?.Other;

    /// <summary>
    /// Raised as a run starts: after its start has won the node and before its body is released, so a
    /// subscriber has the run's session before the session can raise anything. The broadcaster attaches
    /// here; attaching from its 1 s poll lost a run's first events, and a prompt raised in that second got
    /// the unattended answer while a client was watching (P0b item 13 of
    /// docs/plans/hardware-in-the-server.md, #752).
    /// </summary>
    internal event Action<ISession>? RunStarting;

    /// <summary>Raised as a run starts and again as it ends, from whichever thread did it: the journal listens.</summary>
    internal event Action? RunChanged;

    /// <summary>
    /// A run of the node has ended, its Finalise included: its session, still readable, and its record, the profile it
    /// was started from among it. What the node writes back into that profile hangs here (P3 part 3 of
    /// docs/plans/hardware-in-the-server.md, #930: the backlash mirror, <see cref="NodeRunProfileWrites"/>).
    /// </summary>
    internal event Action<ISession, NodeRunRecord>? RunEnded;

    public bool IsRunning => Volatile.Read(ref _run) is { Completion.IsCompleted: false };

    public NodeRunKind? RunningKind => Volatile.Read(ref _run) is { Completion.IsCompleted: false } run ? run.Record.Kind : null;

    /// <summary>
    /// Whether the host's stop finished: the run ended through its Finalise, the cameras warmed and every device
    /// released. The crash journal leaves nothing behind after one that did.
    /// </summary>
    internal bool ReleasedTheRig { get; private set; }

    /// <summary>What the run going on is (its kind, profile and start), or null when none is.</summary>
    internal NodeRunRecord? CurrentRunRecord => Volatile.Read(ref _run) is { Completion.IsCompleted: false } run ? run.Record : null;

    public Guid? ActiveProfileId => settings.Current.ActiveProfileId;

    public IReadOnlyList<PendingTarget> PendingTargets
    {
        get
        {
            lock (_targetLock)
            {
                return [.. _pendingTargets];
            }
        }
    }

    public ImmutableArray<ScheduledObservation> PendingSchedule => _pendingSchedule;

    public SessionPromptEventArgs? PendingPrompt => Volatile.Read(ref _pendingPrompt);

    public ImmutableArray<NotificationDto> Notifications => _notifications.Snapshot;

    public async Task SetActiveProfileAsync(Guid profileId, CancellationToken cancellationToken)
    {
        await settings.UpdateAsync(current => current with { ActiveProfileId = profileId }, cancellationToken);
    }

    public void AddTarget(PendingTarget target)
    {
        lock (_targetLock)
        {
            _pendingTargets.Add(target);
        }
    }

    public void ClearTargets()
    {
        lock (_targetLock)
        {
            _pendingTargets.Clear();
        }
    }

    public void SetSchedule(ImmutableArray<ScheduledObservation> schedule)
    {
        // Whole-array swap: readers snapshot with one read, no lock needed. ImmutableInterlocked rather
        // than Volatile/Interlocked because ImmutableArray<T> is a STRUCT wrapping the array reference --
        // the plain overloads only accept reference types (the same reason CircularBuffer uses it).
        ImmutableInterlocked.InterlockedExchange(ref _pendingSchedule, schedule.IsDefault ? [] : schedule);
    }

    public bool TryRespondToPrompt(bool proceed)
    {
        // Grab-and-clear so two racing responders cannot both answer; Respond itself is idempotent
        // (TrySetResult), but clearing here is what makes a second call report "no pending prompt"
        // instead of silently succeeding.
        if (Interlocked.Exchange(ref _pendingPrompt, null) is not { } prompt)
        {
            return false;
        }

        prompt.Respond(proceed);
        return true;
    }

    public void AddNotification(NotificationDto notification) => _notifications.Add(notification);

    /// <summary>
    /// Records the session's outstanding prompt so it can be answered over HTTP. Called by
    /// <c>EventBroadcaster</c>, which is the one component already subscribed to every session event.
    /// </summary>
    internal void SetPendingPrompt(SessionPromptEventArgs? prompt)
    {
        Volatile.Write(ref _pendingPrompt, prompt);
        if (prompt is not null)
        {
            // Offered until it settles, however it settles: an answer by another route, or the session
            // withdrawing it because its run was cancelled while it waited. Only while it is still the
            // prompt on offer, so a later prompt is never cleared by an earlier one settling.
            _ = prompt.Settled.ContinueWith(
                _ => { Interlocked.CompareExchange(ref _pendingPrompt, null, prompt); },
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Drains pending targets and clears the list. Called by session start endpoints.
    /// </summary>
    internal PendingTarget[] DrainTargets()
    {
        lock (_targetLock)
        {
            var result = _pendingTargets.ToArray();
            _pendingTargets.Clear();
            return result;
        }
    }

    /// <summary>
    /// Drains the pushed schedule and clears it, mirroring <see cref="DrainTargets"/>.
    /// </summary>
    internal ImmutableArray<ScheduledObservation> DrainSchedule()
        => ImmutableInterlocked.InterlockedExchange(ref _pendingSchedule, []);

    public async Task WhenInitialisedAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _waitingForInitialisation);
        using var deadline = timeProvider.CancelAfter(IDeviceDiscovery.ScanBudget);
        using var waited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            await _initialisation.WaitAsync(waited.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            SayWentWithout($"the start did not wait longer than {IDeviceDiscovery.ScanBudget.TotalMinutes:0} min for the first search for devices");
        }
        finally
        {
            Interlocked.Decrement(ref _waitingForInitialisation);
        }
    }

    /// <summary>
    /// How many callers are in <see cref="WhenInitialisedAsync"/>. A start is there only once it is past the node's
    /// "already running" check, so a test that means two starts to RACE for the node waits for both to arrive here
    /// before letting discovery finish (#1041): a start reaching the node after the other has begun is answered 409
    /// before any session is made, which is a different path from the one the race tests.
    /// </summary>
    internal int WaitingForInitialisation => Volatile.Read(ref _waitingForInitialisation);

    public Task<bool> TryStartAsync(ISession session, NodeRunKind kind, Guid profileId, Func<ISession, CancellationToken, Task> run)
        => TryStartAsync(() => new NodeRun(session, session, new NodeRunRecord(kind, profileId, timeProvider.GetUtcNow()),
            token => run(session, token), logger));

    public Task<bool> TryStartAsync(INodeRun run, Guid profileId)
        => TryStartAsync(() => new NodeRun(null, run, new NodeRunRecord(run.Kind, profileId, timeProvider.GetUtcNow()), run.RunAsync, logger));

    private async Task<bool> TryStartAsync(Func<NodeRun> build)
    {
        var previous = Volatile.Read(ref _run);
        if (previous is { Completion.IsCompleted: false })
        {
            return false;
        }

        // Built before the swap and started only by winning it: building the run INSIDE the exchange
        // would start it on every racing caller (CLAUDE.md, Concurrency).
        var next = build();
        if (Interlocked.CompareExchange(ref _run, next, previous) != previous)
        {
            next.Release(won: false);
            return false;
        }

        if (previous is not null)
        {
            // The last run's session goes before this one touches the rig: a session drives its own
            // drivers (until P0b item 11 borrows them from the hub), so both could hold one device.
            await previous.DisposeAsync(logger);
        }

        // Before the body is released, so a subscriber sees every event the run raises. A subscriber failing
        // must not keep the run from starting: the rig would sit idle on a start that answered success.
        if (next.Session is { } session)
        {
            try
            {
                RunStarting?.Invoke(session);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "A subscriber failed as the node's run started; the run starts anyway");
            }
        }

        next.Release(won: true);
        RaiseRunChanged();
        _ = RaiseRunEndedAsync(next);
        return true;
    }

    private async Task RaiseRunEndedAsync(NodeRun run)
    {
        // A run's completion never faults: its body's failures are caught and logged where it runs.
        await run.Completion.ConfigureAwait(false);
        if (run.Session is { } session)
        {
            try
            {
                RunEnded?.Invoke(session, run.Record);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "A subscriber failed as the node's run ended");
            }
        }
        RaiseRunChanged();
    }

    private void RaiseRunChanged()
    {
        try
        {
            RunChanged?.Invoke();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "A subscriber failed as the node's run started or ended");
        }
    }

    public Task? TryAbort()
    {
        if (Volatile.Read(ref _run) is not { Completion.IsCompleted: false } run)
        {
            return null;
        }

        run.Cancel();
        return run.Completion;
    }

    public Task? TryAbort(INodeRun run)
    {
        // One read: the run going on is the one named, or nothing is stopped.
        if (Volatile.Read(ref _run) is not { Completion.IsCompleted: false } going || !ReferenceEquals(going.Other, run))
        {
            return null;
        }

        going.Cancel();
        return going.Completion;
    }

    /// <summary>
    /// Starts the node's device discovery WITHOUT waiting for it: discovery probes serial ports and the
    /// network for tens of seconds, and the host must be listening long before that. This used to never
    /// run at all, since the host was never told to start this service.
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _initialisation = Task.Run(() => InitialiseAsync(_lifetime.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops the rig in the one safe order, the same one <c>RigShutdown</c> keeps for the GUI: the run
    /// first, aborted into its own Finalise and awaited, then every camera still connected to the hub,
    /// warmed where its cooler is on. <paramref name="cancellationToken"/> is the host's shutdown timeout,
    /// which <c>AddHostedSession</c> sets long enough for a warm-up ramp.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _run) is { } run)
        {
            var ended = true;
            if (!run.Completion.IsCompleted)
            {
                logger.LogWarning("The host is stopping: aborting the node's {Kind} run, which ends through its Finalise", run.Record.Kind);
                run.Cancel();
                try
                {
                    await run.Completion.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    ended = false;
                    logger.LogError("The host's shutdown timeout ran out before the session's Finalise finished");
                }
            }

            // Never under a run still going: disposing it disconnects its drivers mid-ramp, which is the
            // very thing the order above is for. A process that exits leaves it to the operating system.
            if (ended)
            {
                await run.DisposeAsync(logger);
            }
        }

        var camerasStopped = true;
        try
        {
            await hub.StopConnectedCamerasAsync(timeProvider, logger, discovery: discovery).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            camerasStopped = false;
            logger.LogError("The host's shutdown timeout ran out while its cameras were warming");
        }

        // Then every device left, as the process's exit would a moment later anyway, so a node whose stop FINISHED
        // holds nothing and leaves no crash journal. One cut short releases nothing more: a camera still warming, or a
        // run still in its Finalise, is what the journal must go on describing for the next node.
        if (camerasStopped && Volatile.Read(ref _run) is not { Completion.IsCompleted: false })
        {
            foreach (var (uri, _) in hub.ConnectedDevices)
            {
                try
                {
                    await hub.DisconnectAsync(uri, force: true, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "The host's stop could not disconnect {DeviceUri}", uri);
                }
            }
            ReleasedTheRig = true;
        }

        await _lifetime.CancelAsync();
    }

    // In the log and among the node's notes, so whoever starts a run can tell what it may be missing.
    private void SayWentWithout(string what)
    {
        logger.LogWarning("Node initialisation: {What}", what);
        AddNotification(new NotificationDto
        {
            Severity = "Warning",
            Kind = NoteKind.DeviceSearchCut.ToString(),
            Message = char.ToUpperInvariant(what[0]) + what[1..],
            TimestampUtc = timeProvider.GetUtcNow(),
        });
    }

    private async Task InitialiseAsync(CancellationToken cancellationToken)
    {
        try
        {
            await sessionFactory.InitializeAsync(cancellationToken);
            if (discovery?.WentWithout is { IsDefaultOrEmpty: false } behind)
            {
                SayWentWithout($"the first search for devices went on without {string.Join(", ", behind)}");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Node initialisation was cancelled: the host is stopping");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Node initialisation failed: device discovery did not complete");
        }
    }

    /// <summary>
    /// One run of the node: what it owns (its session, or another kind's run), the token that aborts it, and its whole
    /// life as a task.
    /// </summary>
    private sealed class NodeRun
    {
        private readonly CancellationTokenSource _abort = new CancellationTokenSource();
        private readonly TaskCompletionSource<bool> _release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly IAsyncDisposable _owned;
        private int _disposed;

        public NodeRun(ISession? session, IAsyncDisposable owned, NodeRunRecord record, Func<CancellationToken, Task> body, ILogger logger)
        {
            Session = session;
            _owned = owned;
            Record = record;
            Completion = RunWhenReleasedAsync(body, logger);
        }

        /// <summary>The run's session, for a session or a flat run; null for any other kind.</summary>
        public ISession? Session { get; }

        /// <summary>The id the node names <see cref="Session"/> by (<see cref="IHostedSession.CurrentSessionWithId"/>).</summary>
        public Guid SessionId { get; } = Guid.NewGuid();

        /// <summary>The run itself, for a kind that is not a session.</summary>
        public INodeRun? Other => _owned as INodeRun;

        public NodeRunRecord Record { get; }

        /// <summary>Completes when the run has ended, its Finalise included, or when its start lost the swap.</summary>
        public Task Completion { get; }

        public void Release(bool won) => _release.TrySetResult(won);

        public void Cancel()
        {
            try
            {
                _abort.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Disposed by the start that replaced it: the run had ended already, so nothing is left to stop.
            }
        }

        /// <summary>Disposes what the run owns once, whoever asks first.</summary>
        public async ValueTask DisposeAsync(ILogger logger)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                await _owned.DisposeAsync();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Disposing the node's last {Kind} run failed", Record.Kind);
            }
            _abort.Dispose();
        }

        private async Task RunWhenReleasedAsync(Func<CancellationToken, Task> body, ILogger logger)
        {
            // An abort asked for before the start won is a run that never began: nothing to finalise.
            if (!await _release.Task.ConfigureAwait(false) || _abort.IsCancellationRequested)
            {
                return;
            }

            try
            {
                // Off the starting thread, and on None: a token here would skip the run if it were already
                // cancelled, after the swap had published it, leaving a run that never ran.
                await Task.Run(() => body(_abort.Token), CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_abort.IsCancellationRequested)
            {
                logger.LogInformation("The node's {Kind} run ended on an abort", Record.Kind);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "The node's {Kind} run faulted", Record.Kind);
            }
        }
    }
}

/// <summary>What a node's run is: its kind, the profile it runs on, and when it started (for the journal).</summary>
internal sealed record NodeRunRecord(NodeRunKind Kind, Guid ProfileId, DateTimeOffset StartedUtc);

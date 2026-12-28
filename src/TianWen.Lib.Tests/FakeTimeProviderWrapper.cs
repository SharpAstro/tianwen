using Microsoft.Extensions.Time.Testing;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Tests;

/// <summary>
/// Test <see cref="ITimeProvider"/> that wraps <see cref="FakeTimeProvider"/>.
/// <see cref="SleepAsync"/> auto-advances fake time (unless <see cref="ExternalTimePump"/> is set),
/// enabling deterministic time-dependent tests without a pump loop.
/// </summary>
public sealed class FakeTimeProviderWrapper : ITimeProvider
{
    private readonly FakeTimeProvider _fake;

    /// <summary>The fake clock as a <see cref="TimeProvider"/> that records when each of its timers is next due.</summary>
    private readonly RecordingTimeProvider _recording;

    /// <summary>
    /// Every <see cref="SleepAsync"/> parked under the external pump, with its target in UTC ticks, keyed per park so
    /// two sleeps to the same instant are two entries. With <see cref="RecordingTimeProvider"/>'s timers it is what
    /// the pump steps to (<see cref="NextStep"/>).
    /// </summary>
    private readonly ConcurrentDictionary<long, Park> _parkedSleeps = new();
    private long _nextParkId;

    public FakeTimeProviderWrapper(DateTimeOffset? now = null, TimeSpan? autoAdvanceAmount = null)
    {
        _fake = now is { }
            ? new FakeTimeProvider(now.Value) { AutoAdvanceAmount = autoAdvanceAmount ?? TimeSpan.Zero }
            : new FakeTimeProvider() { AutoAdvanceAmount = autoAdvanceAmount ?? TimeSpan.Zero };
        _recording = new RecordingTimeProvider(_fake);
        _run = new FlowAtWork(SignalParksChanged);
    }

    /// <summary>The threads that are at work for the run that is pumped (<see cref="ExternalTimePump"/>).</summary>
    private readonly FlowAtWork _run;

    /// <summary>
    /// The finest step <see cref="PumpUntilCompletedAsync"/> takes unless a test says otherwise: the floor that keeps
    /// a crowd of tiny sleeps from turning the pump into a busy spin. A waiter due sooner than this wakes up to this
    /// much late, which is the one place a step still overshoots.
    /// </summary>
    public static readonly TimeSpan DefaultFinestStep = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// The coarsest step <see cref="PumpUntilCompletedAsync"/> takes unless a test says otherwise: the cap for work
    /// parked on nothing the wrapper sees (a poll between awaits that sleeps on no clock), and the step when nothing
    /// at all is due. Five seconds is what nearly every pumped test chose for itself before the pump stepped to
    /// the next due waiter.
    /// </summary>
    public static readonly TimeSpan DefaultCoarsestStep = TimeSpan.FromSeconds(5);

    /// <summary>
    /// When true, <see cref="SleepAsync"/> waits for the fake time to advance (driven by an external pump)
    /// rather than advancing time itself. This prevents concurrent Advance calls from racing.
    /// </summary>
    /// <remarks>
    /// What the test starts AFTER it has set this is the run: the pump does not move the clock while any thread computes for it
    /// (<see cref="FlowAtWork"/>). So it is set in the test's own method, before the run is started. Set in an <c>async</c> helper that has returned, the pump
    /// refuses; set after the run was started, it sees none of its work and goes by the sleepers alone.
    /// </remarks>
    public bool ExternalTimePump
    {
        get => _externalTimePump;
        set
        {
            _externalTimePump = value;
            if (value)
            {
                _run.Mark();
            }
        }
    }

    private volatile bool _externalTimePump;

    /// <summary>How long the pump waits, in real time, for the run to be done with its work before it fails the test: far above what a busy machine needs for a frame's stars, so only a thread that is stuck runs it out.</summary>
    public TimeSpan RunAtWorkBound { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long, in real time, a thread of the run may only wait before the pump takes it to wait for the clock. A loop's thread that has been woken and has no processor yet waits
    /// for tens of milliseconds; one that waits for the clock costs this once.
    /// </summary>
    private static readonly TimeSpan WaitingThreadBound = TimeSpan.FromSeconds(1);

    /// <summary>How often a pump of this provider was about to advance, found the run at work, and waited for it. A test asserts on the count, never on a time.</summary>
    public int WaitsForTheRun { get; private set; }

    /// <summary>
    /// Waits until no thread is at work for the run, and gives what it has queued its turn: true then, false after <see cref="RunAtWorkBound"/> or with a cancelled
    /// <paramref name="cancellationToken"/>. A thread of the pool that only waits is at work for so long as <see cref="WaitingThreadBound"/>.
    /// </summary>
    /// <remarks>
    /// Between two pieces of its work the run has no thread, for as long as the second waits in the pool's queue. So the pool gets its turn after every quiet look,
    /// and where the run has taken up work meanwhile it is waited for again. A thread that goes to sleep inside the run's code says nothing, so it is looked for every
    /// few milliseconds as well.
    /// </remarks>
    private async ValueTask<bool> WaitForTheRunAsync(Func<bool> isDone, Task? ends, CancellationToken cancellationToken)
    {
        var start = global::System.Diagnostics.Stopwatch.GetTimestamp();
        var hasWaited = false;
        long? onlyWaitsSince = null;
        while (true)
        {
            while (_run.Now is var now and not FlowAtWork.Doing.Nothing && !isDone())
            {
                if (!hasWaited)
                {
                    hasWaited = true;
                    WaitsForTheRun++;
                }

                if (cancellationToken.IsCancellationRequested || global::System.Diagnostics.Stopwatch.GetElapsedTime(start) > RunAtWorkBound)
                {
                    return false;
                }

                if (now is FlowAtWork.Doing.Computing)
                {
                    onlyWaitsSince = null;
                }
                else if (onlyWaitsSince is not { } since)
                {
                    onlyWaitsSince = global::System.Diagnostics.Stopwatch.GetTimestamp();
                }
                else if (global::System.Diagnostics.Stopwatch.GetElapsedTime(since) > WaitingThreadBound)
                {
                    _run.LetTheWaitingBe();
                }

                await WaitUntilAsync(() => _run.Now is FlowAtWork.Doing.Nothing || isDone(), LookForTheRunAgain, ends, cancellationToken);
            }

            var seen = _run.TakenUp;
            await GiveThePoolATurnAsync(isDone, cancellationToken);
            if (isDone() || cancellationToken.IsCancellationRequested || (_run.TakenUp == seen && _run.Now is FlowAtWork.Doing.Nothing))
            {
                return true;
            }
        }
    }

    private static readonly TimeSpan LookForTheRunAgain = TimeSpan.FromMilliseconds(5);

    /// <summary>
    /// Test seam: run on the creating thread after a timer's due time is recorded and before the inner timer is armed,
    /// the window an <see cref="Advance"/> from another thread can land in (#2194). Tests only.
    /// </summary>
    internal Action? BetweenRecordAndInnerTimer { get => _recording.Seam; set => _recording.Seam = value; }

    /// <summary>
    /// Whether the inner <see cref="FakeTimeProvider"/> timer behind a timer made here is still live (not disposed), which a
    /// disposed wrapper timer must keep: the inner dispose is what raced a <c>Change</c> into a null callback.
    /// </summary>
    internal static bool InnerTimerIsLive(ITimer timer)
        => timer is RecordingTimeProvider.RecordedTimer { InnerTakesChange: true };

    /// <summary>Whether a live one-shot timer is due after <paramref name="atLeast"/> from now (the look of <see cref="WaitForTimerDueAfterAsync"/>).</summary>
    internal bool HasTimerDueAfter(TimeSpan atLeast) => _recording.HasOneShotDueAfter(_fake.GetUtcNow().UtcTicks + atLeast.Ticks);

    /// <summary>
    /// How long <see cref="PumpUntilCompletedAsync"/> waits for a <see cref="SleepAsync"/> waiter to appear, or for a
    /// released one to leave its park, before advancing anyway. Pacing is an optimisation; liveness is not, and a
    /// session loop has phases with no waiter at all.
    /// </summary>
    private static readonly TimeSpan PacingBound = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// How long the pump gives a released sleep to park again before the next step: short, because a sleep that wakes
    /// to a timer or to the end of its loop never parks again and every advance that released one pays it.
    /// </summary>
    private static readonly TimeSpan SettleBound = TimeSpan.FromMilliseconds(2);

    /// <summary>
    /// How long the pump waits for its <c>clockHeld</c> to let go, in real time, before it fails the test: far above any
    /// delay of a busy machine, since what it waits for needs no clock, so only a driver that is stuck runs it out.
    /// </summary>
    private static readonly TimeSpan ClockHeldBound = TimeSpan.FromSeconds(20);

    /// <summary>
    /// How long the pump waits, in real time, for a timer callback running on another thread to return before it fails the
    /// test. A fake camera's render is the longest one (about 150 ms on CI), so only a callback that is stuck, or that waits on
    /// this clock itself, runs it out. A test that holds a callback open on purpose shortens it.
    /// </summary>
    public TimeSpan CallbackRunBound { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// How many times a pump of this provider found a timer callback running on another thread when it was about to advance,
    /// and waited for it to return. A test asserts on the count, never on a time.
    /// </summary>
    public int CallbackWaits { get; private set; }

    /// <summary>The least wall-clock time between two advances (see the dwell in <see cref="PumpUntilCompletedAsync"/>).</summary>
    private static readonly TimeSpan MinimumDwell = TimeSpan.FromMilliseconds(1);

    /// <summary>
    /// How many advances of this provider's pumps waited the whole re-park bound without the loop parking again
    /// (see the <c>settleBound</c> of <see cref="PumpUntilAsync"/>), and the real time spent in those re-park waits
    /// altogether. A pump whose bound is long pays it on every such advance, so this is what tells a backstop that
    /// never fires from one that sets the test's wall-clock time (#1910). Read once the pump has returned.
    /// </summary>
    public int ReParkWaitsRunOut { get; private set; }

    /// <inheritdoc cref="ReParkWaitsRunOut"/>
    public TimeSpan ReParkWaited { get; private set; }

    /// <summary>The dwell of an advance once the loop has gone half its budget without progress: a stalled off-clock poll gets real time to come back.</summary>
    private static readonly TimeSpan StalledDwell = TimeSpan.FromMilliseconds(5);

    /// <summary>How many of the <see cref="DwellsTaken"/> were in the stalled second half of a budget, and so waited <see cref="StalledDwell"/>.</summary>
    public int StalledDwells { get; private set; }

    /// <summary>
    /// How many advances of this provider's pumps slept a dwell, and how many went without it because the advance
    /// released a sleep that then parked again, whatever timers it fired, while the loop was still within the first half of
    /// its budget without progress (the dwell in <see cref="PumpUntilCompletedAsync"/> says why).
    /// A test asserts on the two counts, never on a time. Read once the pump has returned.
    /// </summary>
    public int DwellsTaken { get; private set; }

    /// <inheritdoc cref="DwellsTaken"/>
    public int DwellsSkipped { get; private set; }

    /// <summary>Every parked sleep an advance has released (<see cref="ReleaseDueParks"/>), from any thread that advanced the clock.</summary>
    private long _parksReleased;

    /// <summary>
    /// Waits until <paramref name="done"/> holds or <paramref name="bound"/> has passed, ASLEEP between looks: it looks again
    /// when a sleep parks or leaves its park (<see cref="NextParkChange"/>, which is what every <paramref name="done"/> the pump
    /// passes here reads), when <paramref name="ends"/> ends, or when the bound runs out. Returns whether it held.
    /// </summary>
    /// <remarks>
    /// It used to YIELD between looks (#1122), because a 1 ms <c>Task.Delay</c> was about 11 ms on Windows; a yield loop is
    /// never asleep, and held a core for as long as it waited (#2081). Measured on CI before the change, the whole functional
    /// suite twice per wait: on Linux this is 4% faster and takes 20% less CPU; on Windows it is 9% slower and takes the same
    /// CPU, since a woken wait there runs about 5 ms after its timer fires and the tests' own work fills the cores anyway
    /// (<c>docs/architecture/session-test-harness.md</c>).
    /// </remarks>
    private async ValueTask<bool> WaitUntilAsync(Func<bool> done, TimeSpan bound, Task? ends, CancellationToken cancellationToken, bool countsBoundWakes = false)
    {
        WaitUntilCalls++;
        var start = global::System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            // Taken BEFORE the look: a park that changes between the look and the wait has already ended this task.
            var change = NextParkChange;
            if (done())
            {
                return true;
            }

            var left = bound - global::System.Diagnostics.Stopwatch.GetElapsedTime(start);
            if (cancellationToken.IsCancellationRequested || left <= TimeSpan.Zero)
            {
                return false;
            }

            WaitUntilPasses++;
            if (await WaitForAnyAsync(left, change, ends, cancellationToken) && countsBoundWakes)
            {
                ReParkBoundWakes++;
            }
        }
    }

    /// <summary>
    /// How many re-park waits of this provider's pumps were woken by their bound timer instead of a park change or the end of
    /// the loop. A wait that lost its wake-up (the change task taken after the look, a park that never signals) still
    /// returns true when the timer fires and the look then finds the loop parked, so it is neither a
    /// <see cref="ReParkWaitsRunOut"/> nor a failure; this counts it, so a test can assert on a count and never on a time.
    /// Only a timer that ran out counts: a wait ended by a cancelled pump token (which cancels the timer too) is not a bound wake.
    /// </summary>
    public int ReParkBoundWakes { get; private set; }

    /// <summary>
    /// How many waits the pump began, and how many times they went to sleep between looks (one pass of the wait loop each).
    /// A wait sleeps until a park change, the end of the driven loop or its timer, so it needs about two passes: a count of
    /// passes far above the count of waits is a wait that did not sleep, a spin (#2081). A test asserts on the two counts, never on a time.
    /// </summary>
    public int WaitUntilCalls { get; private set; }

    /// <inheritdoc cref="WaitUntilCalls"/>
    public int WaitUntilPasses { get; private set; }

    /// <summary>
    /// Gives the thread pool's queued work one turn, when there is any and <paramref name="isDone"/> does not hold: a single
    /// <c>Task.Yield</c>, which puts the rest of the pump at the back of the pool's queue, behind everything queued before it.
    /// </summary>
    /// <remarks>
    /// It used to look again each millisecond after that turn until the queue was empty, for 2 ms at most. The queue is the
    /// whole process's, and on a loaded runner other tests' work keeps it busy, so that wait ran to its bound on about one
    /// advance in four and each 1 ms look cost about 8 ms on Windows: 28 to 31 s of the 90 s that
    /// <c>SessionImagingTests.GivenHighMinAltitudeWhenTargetDropsBelowThenImagingStopsEarly</c> took in a whole Windows suite,
    /// 0.4 s without it (<c>docs/architecture/session-test-harness.md</c>, "What the pump does not wait for").
    /// </remarks>
    private static async ValueTask GiveThePoolATurnAsync(Func<bool> isDone, CancellationToken cancellationToken)
    {
        if (ThreadPool.PendingWorkItemCount != 0 && !isDone() && !cancellationToken.IsCancellationRequested)
        {
            await Task.Yield();
        }
    }

    /// <summary>Sleeps until <paramref name="dwell"/> (<see cref="MinimumDwell"/>, or <see cref="StalledDwell"/> in the stalled half) has passed since <paramref name="advancedAt"/>, or until <paramref name="ends"/> ends.</summary>
    private static async ValueTask DwellAsync(long advancedAt, TimeSpan dwell, Func<bool> isDone, Task? ends, CancellationToken cancellationToken)
    {
        var left = dwell - global::System.Diagnostics.Stopwatch.GetElapsedTime(advancedAt);
        if (isDone() || left <= TimeSpan.Zero || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        await WaitForAnyAsync(left, change: null, ends, cancellationToken);
    }

    /// <summary>
    /// Waits for <paramref name="change"/>, <paramref name="ends"/> or a timer of <paramref name="look"/>, whichever is first, and
    /// cancels the timer if it was not. The timer is the ordinary one (<see cref="HighResolutionWait.CoarseDelayAsync(TimeSpan, CancellationToken)"/>,
    /// under the resolution <see cref="WindowsTimerResolution"/> holds up): the high-resolution timer measured no better here,
    /// since what a woken wait waits for on a busy machine is a thread, not the timer (#2081).
    /// </summary>
    private static async Task<bool> WaitForAnyAsync(TimeSpan look, Task? change, Task? ends, CancellationToken cancellationToken)
    {
        // A loop that has ended wakes nothing any more: its task is done at every look, so waiting on it again would return
        // at once, every pass, and the wait would spin to its bound instead of sleeping.
        if (ends is { IsCompleted: true })
        {
            ends = null;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timer = HighResolutionWait.CoarseDelayAsync(look, stop.Token);
        var first = (change, ends) switch
        {
            (null, null) => Task.WhenAny(timer),
            ({ } c, null) => Task.WhenAny(c, timer),
            (null, { } e) => Task.WhenAny(e, timer),
            ({ } c, { } e) => Task.WhenAny(c, e, timer),
        };
        var winner = await first;
        // The timer RAN OUT, not merely finished: a cancelled pump token cancels it, and WhenAny then returns it too.
        var timerRanOut = winner == timer && timer.IsCompletedSuccessfully;
        await stop.CancelAsync();
        return timerRanOut;
    }

    /// <summary>Ended when a <see cref="SleepAsync"/> parks or leaves its park, and replaced by the next (<see cref="SignalParksChanged"/>).</summary>
    private TaskCompletionSource _parksChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>What a wait of the pump takes before it looks: ends at the next park or leave.</summary>
    private Task NextParkChange => Volatile.Read(ref _parksChanged).Task;

    /// <summary>Ends the current <see cref="NextParkChange"/> and starts the next.</summary>
    private void SignalParksChanged()
        => Interlocked.Exchange(ref _parksChanged, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    /// <summary>
    /// Waits, on a real 1 ms <c>Task.Delay</c> (about 11 ms on Windows) and never by spinning, until <paramref name="held"/> lets go or <paramref name="isDone"/>
    /// holds, for at most <see cref="ClockHeldBound"/> of real time (a <c>CancelAfter</c> on the system clock). What it waits
    /// for is another thread that the machine has not scheduled yet, so a spin here would compete with it. Returns whether
    /// the hold ended; false on the deadline or a cancelled <paramref name="cancellationToken"/>.
    /// </summary>
    private static async ValueTask<bool> WaitWhileHeldAsync(Func<bool> held, Func<bool> isDone, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ClockHeldBound);
        try
        {
            // A 1 ms Task.Delay is about 11 ms on Windows even with the timer resolution raised (#1122, see WaitUntilAsync);
            // that is fine here: a hold costs a few such delays, and a timer wait leaves the thread being waited for its core.
            while (held() && !isDone())
            {
                await Task.Delay(1, deadline.Token);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Ends when a pump of this provider first begins to wait for a timer callback running on another thread to return
    /// (<see cref="CallbackWaits"/> went from 0 to 1). A test awaits it, instead of polling the count, to release the
    /// callback once the pump has begun to wait. It is completed before the first look, so the callback can return before
    /// the pump sleeps; the wait then ends by re-reading the running count, not by the wake-up.
    /// </summary>
    public Task CallbackWaitBegan => _callbackWaitBegan.Task;

    private readonly TaskCompletionSource _callbackWaitBegan = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>How long a wait for a callback sleeps before it looks at <c>isDone</c> again: nothing signals a flip of that predicate.</summary>
    private static readonly TimeSpan CallbackDoneLook = TimeSpan.FromMilliseconds(10);

    /// <summary>
    /// Waits, asleep, until no timer callback runs (woken by the callback's return, <see cref="RecordingTimeProvider.WhenNoCallbackRuns"/>),
    /// <paramref name="isDone"/> holds or <paramref name="ends"/> ends, for at most <see cref="CallbackRunBound"/> of real time.
    /// Nothing wakes the wait when <paramref name="isDone"/> flips (it is a bare predicate), so the sleep is cut into looks of
    /// <see cref="CallbackDoneLook"/>: a test that holds a callback until the pump returns, and raises the hold only once the
    /// pump is already waiting, then costs one look and not the whole bound.
    /// Returns true when the wait ended because no callback runs any more or <paramref name="isDone"/> holds (a callback may
    /// still run then; the caller re-reads <paramref name="isDone"/>); false on the bound or a cancelled <paramref name="cancellationToken"/>.
    /// </summary>
    private async ValueTask<bool> WaitWhileACallbackRunsAsync(Func<bool> isDone, Task? ends, CancellationToken cancellationToken)
    {
        CallbackWaits++;
        _callbackWaitBegan.TrySetResult();
        var start = global::System.Diagnostics.Stopwatch.GetTimestamp();
        while (_recording.ACallbackRuns && !isDone())
        {
            var left = CallbackRunBound - global::System.Diagnostics.Stopwatch.GetElapsedTime(start);
            if (cancellationToken.IsCancellationRequested || left <= TimeSpan.Zero)
            {
                return false;
            }

            await WaitForAnyAsync(left < CallbackDoneLook ? left : CallbackDoneLook, _recording.WhenNoCallbackRuns(), ends, cancellationToken);
        }

        return true;
    }

    /// <summary>
    /// Number of <see cref="SleepAsync"/> calls currently parked inside the
    /// <see cref="ExternalTimePump"/> wait loop. The external pump should wait
    /// for this to become &gt; 0 before advancing fake time on the first
    /// iteration -- otherwise the pump can rip through the observation window
    /// before the session-loop task even gets scheduled, leaving it to read
    /// <see cref="GetUtcNow"/> at a post-window time and exit without imaging.
    /// See <see cref="WaitForFirstWaiterAsync"/> for the idiomatic await.
    /// </summary>
    public int WaiterCount => Volatile.Read(ref _waiterCount);
    private int _waiterCount;

    /// <summary>
    /// Blocks until at least one task is parked in <see cref="SleepAsync"/>'s
    /// external-pump wait loop, OR the supplied <paramref name="loopTask"/>
    /// (the work the pump is meant to drive) has already completed, OR
    /// <paramref name="cancellationToken"/> fires. Use this in place of a
    /// fixed-duration <c>Task.Delay</c> warm-up before pumping fake time --
    /// it eliminates the CI-runner contention race where a 50 ms warm-up
    /// occasionally wasn't long enough for the Task.Run continuation to
    /// schedule + reach its first SleepAsync.
    /// </summary>
    public async Task WaitForFirstWaiterAsync(Task loopTask, CancellationToken cancellationToken = default)
    {
        while (WaiterCount == 0
            && !loopTask.IsCompleted
            && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(1, cancellationToken);
        }
    }

    /// <summary>
    /// <see cref="WaitForFirstWaiterAsync(Task, CancellationToken)"/> for work the test holds no task of (a driver's hold in the
    /// background): only a waiter or <paramref name="cancellationToken"/>, the fact's timeout, ends the wait.
    /// </summary>
    public async Task WaitForFirstWaiterAsync(CancellationToken cancellationToken)
    {
        while (WaiterCount == 0)
        {
            await Task.Delay(1, cancellationToken);
        }
    }

    /// <summary>
    /// Waits until a live one-shot timer is due at least <paramref name="atLeast"/> from now, ASLEEP between looks (it awaits the recording's next change, never yields or polls): a
    /// deadline test sets its deadline far past every other timer, waits here until the code under test has made it (a
    /// deadline built on this clock, never on the wall clock), then advances the clock past it ONCE.
    /// </summary>
    /// <param name="atLeast">The least distance from now the awaited timer is due at.</param>
    /// <param name="cancellationToken">The test's token; its cancellation (the fact's timeout) is the only end of a wait that never comes.</param>
    /// <param name="description">What is awaited ("attempt 2's handshake deadline"), named in the failure of a wait that never comes.</param>
    public async Task WaitForTimerDueAfterAsync(TimeSpan atLeast, CancellationToken cancellationToken, string? description = null)
    {
        try
        {
            while (true)
            {
                // Taken BEFORE the look: a timer recorded between the look and the wait has already ended this task,
                // so the wait returns at once and the look is made again. Nothing is polled.
                var change = _recording.NextChange;
                if (_recording.HasOneShotDueAfter(_fake.GetUtcNow().UtcTicks + atLeast.Ticks))
                {
                    return;
                }

                await change.WaitAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw NeverCame(ex, description, $"a one-shot timer due at least {atLeast} from now", cancellationToken);
        }
    }

    /// <summary>The clock's now and every live timer with its due time relative to now, for a failure message of a wait on something else (a fake device's write).</summary>
    public string DescribeLiveTimers()
        => $"Fake now is {_fake.GetUtcNow():O}. Live timers: {_recording.DescribeTimers(_fake.GetUtcNow().UtcTicks)}";

    /// <summary>
    /// The failure of a wait whose token ended: it names what was awaited and lists every live timer with its due time
    /// relative to now. Built only on this path, once the test's own token has ended the wait: the wait has no bound of
    /// its own (a wall-clock timeout inside a test is not allowed), so there is no earlier moment at which "it never came"
    /// is known, and a message written before that would describe a wait that may still succeed.
    /// </summary>
    private OperationCanceledException NeverCame(OperationCanceledException inner, string? description, string shape, CancellationToken token)
        => new($"Waited for {description ?? "a timer"} ({shape}) and the test's token ended first. "
            + $"Fake now is {_fake.GetUtcNow():O}. Live timers: {_recording.DescribeTimers(_fake.GetUtcNow().UtcTicks)}", inner, token);

    /// <summary>
    /// <see cref="WaitForTimerDueAfterAsync"/> for a timer due no later than <paramref name="atMost"/> from now as well.
    /// A test whose code under test keeps ANOTHER live deadline further out (a reader's silence timer, set past the
    /// advance so that the advance cannot wake it) needs this: "a timer due after half the deadline" is then true of
    /// that other deadline before the one under test has even been made, and an advance taken on that look fires nothing.
    /// </summary>
    public async Task WaitForTimerDueWithinAsync(TimeSpan atLeast, TimeSpan atMost, CancellationToken cancellationToken, string? description = null)
    {
        try
        {
            while (true)
            {
                // As in WaitForTimerDueAfterAsync. An advance is a change too: it moves the window this look is
                // taken through, so a timer that was further out than atMost can come into it with no timer made.
                var change = _recording.NextChange;
                var now = _fake.GetUtcNow().UtcTicks;
                if (_recording.HasOneShotDueAfter(now + atLeast.Ticks, now + atMost.Ticks))
                {
                    return;
                }

                await change.WaitAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw NeverCame(ex, description, $"a one-shot timer due between {atLeast} and {atMost} from now", cancellationToken);
        }
    }

    /// <summary>
    /// Drives <paramref name="loopTask"/> (a session loop started via <c>Task.Run</c> with
    /// <see cref="ExternalTimePump"/> = true) to completion by advancing fake time, PACED to the
    /// loop: it advances only while something is parked at a <see cref="SleepAsync"/> waiter, and
    /// waits while the loop is doing CPU work rather than racing wall-clock.
    /// <para>
    /// <b><paramref name="maxFakeTime"/> bounds a STALL, not the run</b>, and supplying
    /// <paramref name="progress"/> is what makes that true. The waiter pacing above is necessary but
    /// NOT sufficient, because <see cref="WaiterCount"/> is global: a fake guider's capture loop and
    /// a fake camera sit parked in <see cref="SleepAsync"/> more or less permanently, so "is anyone
    /// waiting?" answers yes whether or not the loop being driven has caught up. The loop's own tick
    /// is a <see cref="System.Threading.PeriodicTimer"/>, which registers no waiter AND coalesces --
    /// a tick that fires while its continuation is still queued is dropped, never queued behind the
    /// last one. So every advance the loop does not observe is budget spent for nothing, and how
    /// many of those there are is a property of the thread pool. Measured on one machine, one test,
    /// with nothing but scheduling changing: 30 minutes of observation cost 33 to 50 minutes of
    /// budget. A CI runner running four collections in parallel is free to be an order worse, and
    /// when it is, a perfectly healthy loop trips a fake-time cap that reads exactly like a hang.
    /// That was the <c>loopTask.IsCompleted == false</c> failure, and it is not flakiness: the cap
    /// was measuring the runner.
    /// </para>
    /// <para>
    /// With <paramref name="progress"/> supplied the budget resets every time the loop moves, so a
    /// slow runner merely takes longer instead of failing, while a loop that has genuinely stopped
    /// still trips it -- which is the only thing the cap was ever meant to catch. A real hang, where
    /// the loop never re-parks at all, stays bounded by the test's own <c>[Fact(Timeout)]</c>.
    /// </para>
    /// <para>
    /// <b>Each advance goes to the next instant anything is waiting for</b> (<see cref="NextStep"/>): the earliest
    /// target of a parked <see cref="SleepAsync"/> or due time of a one-shot timer made on this clock (a fake
    /// camera's exposure ending, a slew arriving, a <c>Task.Delay</c>), bounded below by <paramref name="finestStep"/>
    /// and above by <paramref name="coarsestStep"/>. So a waiter wakes at its own target rather than at the end of a
    /// step the test chose (#1122): a 100 ms focuser poll no longer oversleeps a 30 s step, and a whole run no
    /// longer pays a minute for a 1 s one. A periodic timer, the imaging loop's tick among them, is a poll and is
    /// coalesced within the coarsest step, as it always was (<see cref="RecordingTimeProvider.EarliestDueAfter"/>
    /// says why). A test sets neither bound unless it has a reason to.
    /// </para>
    /// <para>
    /// <b>What one advance releases, and in what order.</b> Timers due by the new instant fire first, inside the advance.
    /// Then every parked sleep it reached is released, the earliest target first and for one target in the order they
    /// parked (<see cref="ReleaseDueParks"/>). They resume on the pool, so sleeps released together run concurrently:
    /// the order is one of release, not of execution.
    /// </para>
    /// <para>
    /// <b>A sleep that parks late can be stepped past.</b> It is never lost: its target is read from the clock as it
    /// parks, and the next advance that reaches it releases it. But the step is chosen from the parks the pump can see,
    /// and after an advance it waits only a bounded real time (the settle bound, 2 ms unless given) for what it released
    /// to park again. A continuation a busy pool runs later than that parks after the next step was chosen, and wakes
    /// up to one coarsest step late. <see cref="ReParkWaitsRunOut"/> counts the advances whose wait ran out.
    /// </para>
    /// </summary>
    /// <param name="loopTask">The session-loop task to drive to completion.</param>
    /// <param name="maxFakeTime">Fake time the loop may go WITHOUT progressing before this throws
    ///   (the whole run when no <paramref name="progress"/> is supplied).</param>
    /// <param name="onIteration">Optional 1-based per-iteration hook, run after each advance, for
    ///   injecting conditions mid-run (clouds, focus drift, ...). Sync bodies return
    ///   <see cref="ValueTask.CompletedTask"/>.</param>
    /// <param name="progress">Monotonic counter of the DRIVEN loop's own progress -- for a session
    ///   loop, <c>Session.ImagingLoopTicks</c>. Pass it wherever one exists; without it the cap is
    ///   back to measuring the thread pool.</param>
    /// <param name="clockHeld">True while the clock must not move: a device owes work that takes no fake time, and every
    ///   advance meanwhile would be charged to it. A test that guides a SkyWatcher mount passes
    ///   <see cref="PulseOnAPumpedClock"/>'s <c>HasAPulseToAttendTo</c> (#2330). What it waits for must never itself wait on
    ///   this clock, or the pump fails the test after <see cref="ClockHeldBound"/>.</param>
    /// <param name="finestStep">The finest step, <see cref="DefaultFinestStep"/> unless given.</param>
    /// <param name="coarsestStep">The coarsest step, <see cref="DefaultCoarsestStep"/> unless given.</param>
    /// <param name="cancellationToken">Cancelled by the test's <c>[Fact(Timeout)]</c>, which bounds
    ///   a genuine hang (the loop never re-parking).</param>
    /// <returns>Total fake time pumped.</returns>
    /// <exception cref="TimeoutException">The loop stopped progressing for
    ///   <paramref name="maxFakeTime"/> of fake time. Every caller treats a non-completed loop as a
    ///   failure, so it is reported here, where the counters that say WHICH failure it was are still
    ///   in hand, rather than as a bare <c>IsCompleted</c> assertion downstream that cannot tell a
    ///   stalled loop from a starved one.</exception>
    public Task<TimeSpan> PumpUntilCompletedAsync(
        Task loopTask,
        TimeSpan maxFakeTime,
        Func<int, ValueTask>? onIteration = null,
        Func<long>? progress = null,
        TimeSpan? finestStep = null,
        TimeSpan? coarsestStep = null,
        Func<bool>? clockHeld = null,
        CancellationToken cancellationToken = default)
        => PumpCoreAsync(() => loopTask.IsCompleted, maxFakeTime, onIteration, progress, finestStep, coarsestStep, cancellationToken, clockHeld: clockHeld,
            ends: loopTask);

    /// <summary>
    /// The same cooperative pump as <see cref="PumpUntilCompletedAsync"/> for a loop that never completes
    /// (a guide loop parks at Guiding): advances paced to the loop, with the same progress probe, until
    /// <paramref name="condition"/> holds. The condition is read between advances, after the loop has been
    /// given its turn, so it never races a half-processed frame (#1910). Returns the fake time pumped.
    /// <paramref name="settleBound"/> is how long, in real time, an advance waits for the loop to park at a new
    /// <c>SleepAsync</c> after the advance released one (the 2 ms default unless given). The waiter count belongs to
    /// this provider alone, so unlike the pool's process-wide queue it measures this loop and nothing else, and the
    /// wait ends the moment the count is back. It is not always back: an advance that released two parks, one of which
    /// ends without parking again, pays the whole bound, so a long bound costs wall-clock time on every such advance
    /// (<see cref="ReParkWaitsRunOut"/> counts them). It does not bound the pool's turn, which is one yield whatever it is.
    /// <paramref name="advance"/> is how the clock is moved when the caller must not let the pump do it inline: a timer
    /// an advance fires can run the code under test on the advancing thread, and that code may block there (a test that
    /// holds a session at an event). It is given the step and returns when the clock has moved; null advances inline.
    /// <paramref name="clockHeld"/> is as on <see cref="PumpUntilCompletedAsync"/>. <paramref name="ends"/>, when given, is a task
    /// whose end wakes every wait of the pump (the driven loop's own task, as <see cref="PumpUntilCompletedAsync"/> passes it), so
    /// a <paramref name="condition"/> that flips when the loop ends need not be waited for to a bound. An <paramref name="ends"/> that has
    /// already ended is not waited on again (it would be a task that is done at every look): the waits then sleep on the park
    /// change and their timer alone.
    /// </summary>
    public Task<TimeSpan> PumpUntilAsync(
        Func<bool> condition,
        TimeSpan maxFakeTime,
        Func<int, ValueTask>? onIteration = null,
        Func<long>? progress = null,
        TimeSpan? finestStep = null,
        TimeSpan? coarsestStep = null,
        CancellationToken cancellationToken = default,
        TimeSpan? settleBound = null,
        Func<TimeSpan, Task>? advance = null,
        Func<bool>? clockHeld = null,
        Task? ends = null)
        => PumpCoreAsync(condition, maxFakeTime, onIteration, progress, finestStep, coarsestStep, cancellationToken, settleBound, advance, clockHeld, ends);

    private async Task<TimeSpan> PumpCoreAsync(
        Func<bool> isDone,
        TimeSpan maxFakeTime,
        Func<int, ValueTask>? onIteration = null,
        Func<long>? progress = null,
        TimeSpan? finestStep = null,
        TimeSpan? coarsestStep = null,
        CancellationToken cancellationToken = default,
        TimeSpan? settleBound = null,
        Func<TimeSpan, Task>? advance = null,
        Func<bool>? clockHeld = null,
        Task? ends = null)
    {
        // Whoever pumps a run has started it, and without the mark on them it has none either: the clock would move on while it computes, and nobody would know.
        if (!_run.IsMarked)
        {
            throw new InvalidOperationException($"Set {nameof(ExternalTimePump)} in the test's own method, before the run is started. Set in an async helper that has returned, or not at all, "
                + "the pump cannot see when the run is at work, and its clock would move on while the run computes.");
        }

        // The pump itself is no part of the run it waits for.
        _run.Leave();
        var settle = settleBound ?? SettleBound;
        var finest = finestStep ?? DefaultFinestStep;
        var coarsest = coarsestStep ?? DefaultCoarsestStep;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(finest, TimeSpan.Zero, nameof(finestStep));
        ArgumentOutOfRangeException.ThrowIfLessThan(coarsest, finest, nameof(coarsestStep));

        // The pump's waits sleep on a timer between looks (#2081), the code under test may too, and the parked sleeps
        // keep a 50 ms backstop. Before #1122 every wait here asked for 1 ms and got the Windows scheduling quantum,
        // ~15.7 ms, and holding the resolution up took the functional suite from 3m05 to 1m20. Treat it as removing a
        // floor, never as a fix for a slow test.
        using var _ = WindowsTimerResolution.Raise();

        var pumped = TimeSpan.Zero;
        var iteration = 0;
        var startProgress = progress?.Invoke() ?? 0L;
        var lastProgress = startProgress;
        var stalledFor = TimeSpan.Zero;
        while (!isDone() && !cancellationToken.IsCancellationRequested)
        {
            if (_recording.CallbackFailure is { } failure)
            {
                throw new InvalidOperationException(
                    "A timer callback threw, and FakeTimeProvider fires no timer after that (it never opens its gate again), "
                    + "so nothing waiting on one can move. The inner exception is the callback's.", failure);
            }

            // Pace to the loop: advance only once it is parked at a SleepAsync waiter; while it is
            // doing CPU work (no waiter) wait for it to re-park rather than racing wall-clock.
            //
            // BOUNDED, because pacing must never become the stop condition. A session loop has whole
            // phases with nothing parked in SleepAsync -- a slew poll, a goto-completion hook, the gap
            // between two observations -- and an unbounded wait there spins forever WITHOUT ever
            // reaching the budget check below, so the run hangs until the test's [Fact(Timeout)]
            // instead of failing with a diagnosis. Waiting a short while and then advancing anyway
            // costs the paced case nothing (a waiter appears at once) and keeps the loop live for the
            // phases that have no waiter at all.
            await WaitUntilAsync(() => WaiterCount > 0 || isDone(), PacingBound, ends, cancellationToken);

            // And give the pool's queued work its turn. What a timer woke (the imaging loop's PeriodicTimer), and a loop
            // just started with Task.Run, are parked on nothing the pump can see, and a parked device keeps the waiter
            // count above zero regardless. The old pump's 11 ms delays let such work run by accident; without this a
            // loop was overtaken by a hundred advances before it ran once (FakeTimePumpTests' healthy loop saw no
            // tick, #1017's shape). One turn and no more: other tests' work shares the pool, and never empties it.
            //
            // And never while a thread computes for the run. A clock that moves on after so many milliseconds measures the machine: a loop that found its stars
            // on a busy one came back minutes later by the clock, and met a night that no test had planned, another one each time.
            if (!await WaitForTheRunAsync(isDone, ends, cancellationToken) && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"A thread has been at work for the run for {RunAtWorkBound} of real time, {pumped} into it, and the clock does not move "
                    + "meanwhile: the thread is stuck, or it looks at this clock again and again without sleeping on it.");
            }

            if (isDone() || cancellationToken.IsCancellationRequested)
            {
                break;
            }

            // And not while a device owes work that takes no fake time. The waits above cannot say so: the pulse's caller
            // is parked, the pool may be quiet, and the mount's thread has only to lose its processor between the end of
            // its sleep and the stop for the axis to run through every step taken meanwhile (#2330).
            if (clockHeld is not null && clockHeld() && !isDone()
                && !await WaitWhileHeldAsync(clockHeld, isDone, cancellationToken)
                && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"The clock was held for {ClockHeldBound} of real time, {pumped} into the run: the device it "
                    + "waits for is stuck, or waits on this clock itself.");
            }

            if (isDone() || cancellationToken.IsCancellationRequested)
            {
                break;
            }

            // And never while a timer callback runs on another thread. FakeTimeProvider fires its timers one callback at a
            // time behind a gate, so while one runs no other timer fires, and an advance meanwhile only releases parked sleeps:
            // a loop then sleeps through time in which nothing it waits for can fire. A fake camera renders its frame inside its
            // exposure timer (up to about 150 ms on CI), and with no dwell between advances the pump took a dual-plate session
            // through the two minutes it gives a filter wheel in under 27 ms, the wheel's timer never fired
            // (docs/architecture/session-test-harness.md, "The clock stands still while a timer callback runs").
            // This narrows the window, it does not close it: the counter is read once before the advance, and the thread that
            // holds the clock's gate has it at 0 for a moment between two callbacks it fires, so a callback that starts after
            // the read, or a holder's next due one, is not seen. Holding while a recorded timer is overdue would close the
            // second gap, but nothing signals that a timer is due and unfireable (one armed at a past instant), so it could
            // only poll and would turn such a timer into a bound-long stall; the narrow window is the cheaper wrong.
            if (_recording.ACallbackRuns && !isDone()
                && !await WaitWhileACallbackRunsAsync(isDone, ends, cancellationToken)
                && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"A timer callback ran for {CallbackRunBound} of real time ({_recording.DescribeRunningCallback()}), "
                    + $"{pumped} into the run, and the clock does not move while one runs: it is stuck, or waits on this clock itself.");
            }

            if (isDone() || cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var waitersBefore = WaiterCount;
            var releasedBefore = Interlocked.Read(ref _parksReleased);
            var advancedAt = global::System.Diagnostics.Stopwatch.GetTimestamp();
            var step = NextStep(finest, coarsest);
            if (advance is null)
            {
                Advance(step);
            }
            else
            {
                await advance(step);
            }
            pumped += step;
            iteration++;

            // Let what this advance released see the instant it was released at: the advance released every sleep
            // due by now, and the clock does not move on until each has left its park. The waiter pacing above
            // cannot do this, since a parked device keeps the count above zero, and a step that lands exactly on a
            // 100 ms poll is worth nothing if the poll then reads the time of the step after it.
            await WaitUntilAsync(() => !HasReleasedParks() || isDone(), PacingBound, ends, cancellationToken);

            if (onIteration is not null)
            {
                await onIteration(iteration);
            }

            // And give what they woke to its turn: a poll that sleeps again parks a new target, which the next step
            // must see or it steps past it. Bounded short, since a sleep that wakes to a timer or to the end of its
            // loop never parks again, and every advance that released one pays the bound. So does an advance that
            // released two parks of which one ends without parking (one axis's pulse wait while the other's runs on),
            // which a guide loop does every few seconds of fake time (#1910): the count never climbs back.
            var reParkStart = global::System.Diagnostics.Stopwatch.GetTimestamp();
            var reParked = await WaitUntilAsync(() => WaiterCount >= waitersBefore || isDone(), settle, ends, cancellationToken, countsBoundWakes: true);
            if (!reParked)
            {
                ReParkWaitsRunOut++;
            }
            ReParkWaited += global::System.Diagnostics.Stopwatch.GetElapsedTime(reParkStart);

            // And never less than a short dwell per advance, asleep. Nothing the pump can observe says that a loop
            // just started, or still being compiled, has reached its first wait: measured, a healthy loop on a
            // PeriodicTimer was overtaken by all hundred advances of a budget, in 18 ms, before it ticked once. The old
            // pump's two 11 ms delays were this dwell by accident; this is it on purpose, at a twentieth of the cost.
            // Without it the clock outruns the loop: a wait that ended at once in its place (#2081's experiment, off
            // Windows) failed FakeTimePumpTests' WithAProgressProbeTheSameLoopIsAllowedToFinish.
            //
            // Except after an advance that released a sleep which has parked again: then the pump HAS seen the loop reach its
            // next wait, which is all the dwell stands in for. An advance that released nothing (only timers fired, the case
            // above) or whose sleep did not park again keeps it. On Windows a 1 ms dwell costs about 8 ms on a loaded runner,
            // and it was 50 s of the 90 s GivenHighMinAltitudeWhenTargetDropsBelowThenImagingStopsEarly took in a whole suite.
            //
            // A timer that fired in the same advance does not keep the dwell either: what it woke gets the pool's turn at the
            // top of the next pass, and its loop, if it then stops moving, gets the dwell back by the rule below. Keeping the
            // dwell after every step that fired a timer was tried in this change's review and measured on CI, on Windows: the
            // high-altitude test took 28.1 s counting every fire and 23.1 s counting one-shot timers only (a camera's exposure,
            // a guider's frame), against 6.0 s without, and SessionImagingTests 224 s and 218 s against 100 s. No test has
            // failed without it: the experiment ran the whole functional suite twice per OS with the dwell skipped (four runs),
            // and the CI of this change's first head that carried this skip rule and the half-budget rule below was green on
            // every leg (the heads before it were red: a seen-failing commit, and one that failed DALCameraSdkGateTests for
            // lack of that rule). That head dwelled 1 ms in the stalled half, not StalledDwell's 5 ms.
            //
            // And only while the loop moves: once it has gone half its budget without progress, every advance dwells again,
            // and for StalledDwell, not the minimum.
            // The count is of fake time pumped without progress; with no progress probe it is all the time pumped, so such a
            // caller loses the skip after half its budget.
            // A sleep that parks again can be a poll for work the clock cannot see, a vendor SDK's call on a thread of its own
            // that ends in real time: DALCameraSdkGateTests' reset polls every 20 ms of fake time for a stream's frame read to
            // come back, and without dwells all hundred advances of its 10 s budget passed in 8 ms, before the read had, and the
            // pump called it a stall (CI run 50252516138). A loop that progresses resets the count, so a session's imaging loop,
            // which ticks every few seconds against a budget of hours, never gets there.
            if (reParked && Interlocked.Read(ref _parksReleased) > releasedBefore && stalledFor < maxFakeTime / 2)
            {
                DwellsSkipped++;
            }
            else
            {
                DwellsTaken++;
                var stalledHalf = stalledFor >= maxFakeTime / 2;
                if (stalledHalf)
                {
                    StalledDwells++;
                }
                await DwellAsync(advancedAt, stalledHalf ? StalledDwell : MinimumDwell, isDone, ends, cancellationToken);
            }

            // Charge the budget only while the loop is NOT moving. The probe is read AFTER the wait
            // above, so a loop whose continuation merely had to wait its turn on the pool counts as
            // progress rather than as a stall -- which is the whole distinction this exists to make.
            if (progress is null)
            {
                stalledFor = pumped;
            }
            else
            {
                var current = progress();
                if (current != lastProgress)
                {
                    lastProgress = current;
                    stalledFor = TimeSpan.Zero;
                }
                else
                {
                    stalledFor += step;
                }
            }

            if (stalledFor >= maxFakeTime)
            {
                throw new TimeoutException(
                    $"Pumped {pumped} of fake time over {iteration} advances and the loop " +
                    (progress is null
                        ? "never completed. No progress probe was supplied, so this cap measured the RUN, and a "
                          + "run's fake-time cost depends on how often the thread pool let the loop observe an "
                          + "advance. Pass progress: () => session.ImagingLoopTicks before reading this as a hang."
                        : $"made no progress for the last {stalledFor} of it (probe {startProgress} -> "
                          + $"{lastProgress}). It is parked but not advancing: a stall, not a starved runner."));
            }
        }
        return pumped;
    }

    /// <summary>
    /// The step to the earliest instant anything is waiting for, strictly after now: a parked <see cref="SleepAsync"/>'s
    /// target or a timer's next due time, clamped to [<paramref name="finest"/>, <paramref name="coarsest"/>], and the
    /// coarsest when nothing is due at all. An instant already reached is skipped: its waiter has been released and is
    /// on its way out.
    /// </summary>
    internal TimeSpan NextStep(TimeSpan finest, TimeSpan coarsest)
    {
        var now = _fake.GetUtcNow().UtcTicks;
        var next = _recording.EarliestDueAfter(now);
        foreach (var (_, park) in _parkedSleeps)
        {
            if (park.Target > now && park.Target < next)
            {
                next = park.Target;
            }
        }

        if (next == long.MaxValue)
        {
            return coarsest;
        }

        var step = TimeSpan.FromTicks(next - now);
        return step < finest ? finest : step > coarsest ? coarsest : step;
    }

    /// <summary>Whether a parked sleep is due by now and has not yet left its park.</summary>
    private bool HasReleasedParks()
    {
        var now = _fake.GetUtcNow().UtcTicks;
        foreach (var (_, park) in _parkedSleeps)
        {
            if (park.Target <= now)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Releases every parked sleep whose target the clock has reached: the earliest target first, and for one target in
    /// the order the sleeps parked.
    /// </summary>
    /// <remarks>
    /// That is the order they are RELEASED in, and so the order their continuations are queued to the pool. It does not
    /// make them run one after another: a release completes its sleep asynchronously
    /// (<c>RunContinuationsAsynchronously</c>), so two sleeps one advance releases resume on two pool threads at once,
    /// and a test must not rely on which of them gets anywhere first. Only "a timer before a sleep" is a real order:
    /// timers fire inside the clock's own advance, before any park is released. Before #1414 the release followed the
    /// dictionary's enumeration, which is unspecified.
    /// </remarks>
    private void ReleaseDueParks()
    {
        if (DueParks(_fake.GetUtcNow().UtcTicks) is { } due)
        {
            foreach (var (_, park) in due)
            {
                park.Release();
            }
            Interlocked.Add(ref _parksReleased, due.Count);
        }
    }

    /// <summary>The parked sleeps due by <paramref name="now"/>, in the order they are released; null for none.</summary>
    private List<(long Id, Park Park)>? DueParks(long now)
    {
        List<(long Id, Park Park)>? due = null;
        foreach (var (id, park) in _parkedSleeps)
        {
            if (park.Target <= now)
            {
                (due ??= []).Add((id, park));
            }
        }

        due?.Sort(static (a, b) => a.Park.Target != b.Park.Target ? a.Park.Target.CompareTo(b.Park.Target) : a.Id.CompareTo(b.Id));
        return due;
    }

    /// <summary>
    /// The sleeps an advance to <paramref name="instant"/> would release, as the number each was parked under (1 for
    /// this clock's first park), in the order of release. For the test of that order; nothing is released.
    /// </summary>
    internal long[] ParksAnAdvanceToWouldRelease(DateTimeOffset instant)
        => DueParks(instant.UtcTicks) is { } due ? [.. due.ConvertAll(static d => d.Id)] : [];

    /// <summary>
    /// Advances the fake time provider by the specified duration, firing its due timers (inside the advance) and
    /// releasing every parked <see cref="SleepAsync"/> it has reached.
    /// Only for use by the external time pump (test thread).
    /// </summary>
    public void Advance(TimeSpan duration)
    {
        _fake.Advance(duration);
        // Now moved, and with it what "due within" means: wake the timer waits to look again.
        _recording.NoteChange();
        ReleaseDueParks();
    }

    /// <summary>
    /// How often a parked <see cref="SleepAsync"/> looks at the clock itself, as a backstop for a clock moved without
    /// <see cref="Advance"/>; the advance that reaches its target releases it at once.
    /// </summary>
    private static readonly TimeSpan BackstopPoll = TimeSpan.FromMilliseconds(50);

    /// <summary>A parked <see cref="SleepAsync"/>: its target, and the signal the advance that reaches it gives.</summary>
    private sealed class Park(long target)
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long Target { get; } = target;

        public Task Released => _released.Task;

        public void Release() => _released.TrySetResult();
    }

    public DateTimeOffset GetUtcNow() => _fake.GetUtcNow();

    public long GetTimestamp() => _fake.GetTimestamp();

    public long TimestampFrequency => _fake.TimestampFrequency;

    public ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        => _recording.CreateTimer(callback, state, dueTime, period);

    /// <summary>
    /// Sleeps in fake time -- and throws <see cref="OperationCanceledException"/> on a cancelled token,
    /// exactly as the real <c>Task.Delay(duration, timeProvider, ct)</c> does. That second half used to
    /// be missing from the auto-advance path, which simply advanced and returned, so a background loop
    /// that had been cancelled kept running to its next natural exit: a <c>FakeGuider</c> capture loop
    /// cancelled by <c>StopCaptureAsync</c> finished its frame while the next loop was already started
    /// on the same camera, and the two released each other's frames
    /// (<c>DeviceOwnershipTests.AFinishedRunGivesTheRigBack</c>, 6 of 9 runs in isolation). A sleep
    /// that ignores its token is not a faster fake; it is a different contract.
    /// </summary>
    public ValueTask SleepAsync(TimeSpan duration, CancellationToken cancellationToken = default)
        => SleepAsync(duration, cancellationToken, parked: null);

    /// <summary>
    /// <see cref="SleepAsync(TimeSpan, CancellationToken)"/>, telling <paramref name="parked"/> the park's own target (UTC
    /// ticks) once the park is one the pump steps to and before the sleep counts as a waiter. A caller that must know the
    /// instant it waits for (<see cref="DeviceClock"/>) takes it from here and not from a read of its own, which the pump
    /// could advance between (#2330). Not called without <see cref="ExternalTimePump"/>, where the sleep advances the clock itself.
    /// </summary>
    internal async ValueTask SleepAsync(TimeSpan duration, CancellationToken cancellationToken, Action<long>? parked)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (ExternalTimePump)
        {
            // Wait until the external pump has advanced time past our target.
            // Increment WaiterCount around the poll so the pump can detect that
            // at least one caller is parked before it starts advancing time
            // (see WaitForFirstWaiterAsync). Interlocked because the pump task
            // and any number of session worker tasks can park concurrently.
            //
            // The target is registered for the pump to step to (NextStep) BEFORE the sleep counts as parked: the pump
            // advances once it sees a waiter, and a waiter whose target it cannot yet see is stepped over (a 100 ms
            // sleep woke at the next 5 s tick when the count came first).
            //
            // Released by the advance that passes the target (ReleaseDueParks), never by polling the clock: a 1 ms
            // poll is about 11 ms on Windows, so a parked sleep took that long to notice each advance (#1122). A look
            // every BackstopPoll remains for a clock moved some other way than through Advance.
            var target = _fake.GetUtcNow() + duration;
            var id = Interlocked.Increment(ref _nextParkId);
            var park = new Park(target.UtcTicks);
            _parkedSleeps[id] = park;
            parked?.Invoke(park.Target);
            Interlocked.Increment(ref _waiterCount);
            SignalParksChanged();
            try
            {
                while (_fake.GetUtcNow() < target)
                {
                    await Task.WhenAny(park.Released, Task.Delay(BackstopPoll, cancellationToken));
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            finally
            {
                Interlocked.Decrement(ref _waiterCount);
                _parkedSleeps.TryRemove(id, out _);
                SignalParksChanged();
            }
        }
        else
        {
            Advance(duration);
        }

        // A timer callback fired inside Advance (or the pump) may have cancelled us mid-sleep; the real
        // sleep surfaces that as cancellation too, not as a normal return.
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// The fake clock for BCL interop (a <see cref="PeriodicTimer"/>, a <c>Task.Delay</c>, a timed
    /// <see cref="CancellationTokenSource"/>). It is the underlying <see cref="FakeTimeProvider"/> in every respect but
    /// one: it records when each timer it creates is next due, so the pump can step to a one-shot one. Before #1122 a
    /// timer made here went straight to the inner clock, and the pump could see none of them.
    /// </summary>
    public TimeProvider System => _recording;

    /// <summary>
    /// A <see cref="TimeProvider"/> over the fake clock that knows each live timer's next due time. Every timer is
    /// still the inner clock's own; this only wraps its callback, to move the due time on as it fires, and its
    /// <see cref="ITimer.Change"/> and dispose, to keep the record in step.
    /// </summary>
    internal sealed class RecordingTimeProvider(FakeTimeProvider inner) : TimeProvider
    {
        private readonly ConcurrentDictionary<RecordedTimer, byte> _timers = new();

        /// <summary>Test seam, run once between a timer's record and its inner timer (see <see cref="FakeTimeProviderWrapper.BetweenRecordAndInnerTimer"/>).</summary>
        public Action? Seam { get; set; }

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override long GetTimestamp() => inner.GetTimestamp();

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new RecordedTimer(this, callback, state);
            // Made dormant, then armed by Arm: the inner timer exists before anything can see the record.
            timer.Inner = inner.CreateTimer(static s => ((RecordedTimer)s!).Fire(), timer, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            timer.Arm(dueTime, period);
            // A zero due time fires the callback inside Arm, before the record below. That callback cannot dispose
            // THIS timer and leave a disposed one recorded (#2197 asked): the only reference to it is the one returned
            // here, which nobody holds yet, so a dispose can only come after the record.
            _timers[timer] = 0;
            NoteChange();
            return timer;
        }

        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Ends at the next change to what the timer waits look at: a timer recorded, a due time recorded or changed,
        /// or the clock advanced. A waiter takes it BEFORE it looks, so a change that lands between its look and its
        /// wait is not missed (<see cref="FakeTimeProviderWrapper.WaitForTimerDueAfterAsync"/>).
        /// </summary>
        public Task NextChange => Volatile.Read(ref _changed).Task;

        /// <summary>Ends the current <see cref="NextChange"/> and starts the next.</summary>
        public void NoteChange()
            => Interlocked.Exchange(ref _changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

        /// <summary>The clock's now, in UTC ticks.</summary>
        private long Now => inner.GetUtcNow().UtcTicks;

        /// <summary>
        /// The earliest due time, in UTC ticks, of a live ONE-SHOT timer strictly after <paramref name="now"/>;
        /// <see cref="long.MaxValue"/> when there is none.
        /// </summary>
        /// <remarks>
        /// A periodic timer is a POLL, and is left out on purpose. Its callback fires once per period inside an
        /// advance however far the advance goes, and a <see cref="PeriodicTimer"/> coalesces ticks by design, so it
        /// is observed at least once per coarsest step, as every test observed it before. A one-shot timer is an
        /// EVENT someone waits for (a fake camera's exposure ending, a slew arriving, a <c>Task.Delay</c>), and is
        /// stepped to. Stepping to periodic ticks was measured and is unaffordable: the fake mount's axis timer runs
        /// every 100 ms and the SkyWatcher's every 50 ms for the whole night, which is tens of thousands of advances
        /// per fake hour, and the 52 pumped session tests went from four minutes to past ten without finishing.
        /// </remarks>
        public long EarliestDueAfter(long now)
        {
            var next = long.MaxValue;
            foreach (var (timer, _) in _timers)
            {
                if (timer.IsPeriodic)
                {
                    continue;
                }

                var due = timer.NextDue;
                if (due > now && due < next)
                {
                    next = due;
                }
            }

            return next;
        }

        /// <summary>
        /// Whether a live one-shot timer is due after <paramref name="ticks"/> (UTC ticks), and no later than
        /// <paramref name="atMost"/> when that is given, and will fire at all.
        /// </summary>
        public bool HasOneShotDueAfter(long ticks, long atMost = long.MaxValue - 1)
        {
            foreach (var (timer, _) in _timers)
            {
                if (!timer.IsPeriodic && timer.NextDue > ticks && timer.NextDue <= atMost && timer.NextDue != long.MaxValue)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Every live timer, one-shot or periodic, with its due time (or period) relative to <paramref name="now"/> (UTC ticks).</summary>
        public string DescribeTimers(long now)
        {
            var parts = new System.Collections.Generic.List<string>();
            foreach (var (timer, _) in _timers)
            {
                var due = timer.NextDue;
                var when = due == long.MaxValue ? "never due" : $"due in {TimeSpan.FromTicks(due - now)}";
                parts.Add(timer.IsPeriodic ? $"periodic ({when})" : $"one-shot ({when})");
            }

            return parts.Count == 0 ? "none" : string.Join("; ", parts);
        }

        private void Forget(RecordedTimer timer) => _timers.TryRemove(timer, out _);

        private Exception? _callbackFailure;

        /// <summary>The timer callback running now, for a failure message: which, on which thread, since when (a Stopwatch timestamp).</summary>
        private sealed record RunningCallback(TimerCallback Callback, int Thread, long Since)
        {
            /// <summary>The callback's method, formatted only for a failure message.</summary>
            public string Name => $"{Callback.Method.DeclaringType?.Name}.{Callback.Method.Name}";
        }

        private int _callbacksRunning;
        private RunningCallback? _running;
        private TaskCompletionSource? _noCallbackRuns;

        /// <summary>
        /// Whether a timer callback made here is running. The inner clock runs one at a time (its gate), so this is at most one,
        /// on whichever thread won the gate: the pump's own advance, or any thread that read the clock or armed a timer.
        /// </summary>
        public bool ACallbackRuns => Volatile.Read(ref _callbacksRunning) > 0;

        /// <summary>Ends when no timer callback runs: at once when none does, else when the running one returns.</summary>
        public Task WhenNoCallbackRuns()
        {
            if (!ACallbackRuns)
            {
                return Task.CompletedTask;
            }

            // Published BEFORE the second look: a return between the two either finds this and ends it, or is seen by the look.
            var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var current = Interlocked.CompareExchange(ref _noCallbackRuns, mine, null) ?? mine;
            if (!ACallbackRuns)
            {
                Interlocked.CompareExchange(ref _noCallbackRuns, null, current);
                current.TrySetResult();
            }

            return current.Task;
        }

        /// <summary>The running callback in words, for a failure message.</summary>
        public string DescribeRunningCallback()
        {
            if (Volatile.Read(ref _running) is not { } running)
            {
                return "none by now";
            }

            var ms = global::System.Diagnostics.Stopwatch.GetElapsedTime(running.Since).TotalMilliseconds;
            return $"{running.Name} on thread {running.Thread}, for {ms:F0} ms";
        }

        private void CallbackEntered(TimerCallback callback)
        {
            Volatile.Write(ref _running, new RunningCallback(callback, Environment.CurrentManagedThreadId, global::System.Diagnostics.Stopwatch.GetTimestamp()));
            Interlocked.Increment(ref _callbacksRunning);
        }

        private void CallbackLeft()
        {
            if (Interlocked.Decrement(ref _callbacksRunning) == 0)
            {
                Volatile.Write(ref _running, null);
                Interlocked.Exchange(ref _noCallbackRuns, null)?.TrySetResult();
            }
        }

        /// <summary>
        /// The first exception a timer callback threw, or null. The inner clock lets it through to whoever advanced it and
        /// is dead from then on: <c>FakeTimeProvider.WakeWaiters</c> closes its gate before the callbacks and opens it only
        /// after the last of them returned.
        /// </summary>
        public Exception? CallbackFailure => Volatile.Read(ref _callbackFailure);

        private long _fires;

        /// <summary>How many times a timer made here has fired, periodic ones included.</summary>
        public long Fires => Interlocked.Read(ref _fires);

        internal sealed class RecordedTimer(RecordingTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {

            private long _nextDue = long.MaxValue;

            /// <summary>In ticks; zero for a timer that fires once.</summary>
            private long _period;

            public ITimer? Inner { get; set; }

            public long NextDue => Volatile.Read(ref _nextDue);

            public bool IsPeriodic => Volatile.Read(ref _period) > 0;

            public void Schedule(TimeSpan dueTime, TimeSpan period, long now)
            {
                Volatile.Write(ref _period, period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero ? 0 : period.Ticks);
                Volatile.Write(ref _nextDue, dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : now + dueTime.Ticks);
            }

            /// <summary>
            /// Fired at its due time: a periodic timer is next due one period on, which is how
            /// <see cref="FakeTimeProvider"/> moves its own wake-up (an advance past several periods fires it once per
            /// period, and this follows each), and a one-shot is never due again.
            /// </summary>
            public void Fire()
            {
                if (IsDisposed)
                {
                    // Disposed after the clock chose it, or armed again by a Change the dispose overtook (see Disarm).
                    return;
                }

                var period = Volatile.Read(ref _period);
                var due = NextDue;
                Volatile.Write(ref _nextDue, period > 0 && due != long.MaxValue ? due + period : long.MaxValue);
                Interlocked.Increment(ref owner._fires);
                Interlocked.Increment(ref _fired);
                owner.CallbackEntered(callback);
                try
                {
                    callback(state);
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref owner._callbackFailure, ex, null);
                    throw;
                }
                finally
                {
                    owner.CallbackLeft();
                }
            }

            private long _fired;

            /// <summary>
            /// Records a due time and arms the inner timer for it so that the two agree even when an
            /// <see cref="FakeTimeProvider.Advance"/> on another thread lands in between (#2194). Recording first and
            /// arming after left a gap: an advance in it moved the clock past the recorded due time, fired nothing
            /// (the inner timer was not armed yet), and the inner timer was then due a whole delay after the advance
            /// while the record showed the old due time, so a test that waited for that due time never saw it.
            /// <para>
            /// Chosen over a lock held across <c>Advance</c>: an advance runs timer callbacks on its own thread and a
            /// test may block one there (see the <c>advance</c> parameter of <c>PumpUntilAsync</c>), which would
            /// deadlock every thread that makes or changes a timer. Instead each pass reads the clock, records against
            /// that reading, arms, and reads the clock again. If it did not move, record and inner timer were made
            /// from the same instant. If it moved, the pass is repeated from the new instant, unless the timer fired
            /// meanwhile (an advance that reached it, which the fire already accounted for). The loop retries only
            /// when an advance actually happened, so it neither spins nor polls. While a pump on another thread keeps
            /// advancing, a timer made at that moment is therefore re-based once for each advance that lands during
            /// its arming, and comes due that much later than its first reading said: bounded by those advances.
            /// </para>
            /// <para>
            /// Known limit, accepted: <c>firedBefore</c> is read before the pass, so on a <c>Change</c> of a LIVE timer an
            /// advance that fires its OLDER arming just before <c>Inner.Change</c> counts as "fired meanwhile". The record
            /// then stays <c>never due</c> while the inner timer is armed, so a pump or a
            /// <see cref="WaitForTimerDueAfterAsync"/> is blind to that timer (the pump falls back to its coarse step).
            /// A timer created dormant and then changed (the Gemini deadline) has no older arming and cannot hit it, and
            /// the window is a few instructions wide. Reading the count only after <c>Inner.Change</c> would not close
            /// it, since a fire could still land between the read and the change. Likewise a periodic timer that fires
            /// while hidden keeps <c>long.MaxValue</c> (<see cref="Fire"/> leaves a hidden due time alone), so
            /// <c>DescribeTimers</c> shows it as <c>periodic (never due)</c>; harmless, it is a description only.
            /// </para>
            /// </summary>
            /// <returns>Whether the inner timer took the change: false once it is disposed, as <see cref="ITimer.Change"/> answers.</returns>
            public bool Arm(TimeSpan dueTime, TimeSpan period)
            {
                var first = true;
                var firedBefore = Interlocked.Read(ref _fired);
                // Hidden first: no waiter sees a due time until the inner timer holds it, so an Advance taken on a due
                // time the record shows has that timer armed for it (this holds for Change on a live timer as well,
                // whose old due time must not stay shown while the new one is being armed).
                Volatile.Write(ref _nextDue, long.MaxValue);
                while (true)
                {
                    var before = owner.Now;
                    if (first)
                    {
                        first = false;
                        owner.Seam?.Invoke();
                    }

                    var taken = Inner?.Change(dueTime, period) ?? false;
                    if (IsDisposed)
                    {
                        // Disposed while it was armed: whichever of the two came last, this leaves it disarmed.
                        Disarm();
                        return false;
                    }

                    if (Interlocked.Read(ref _fired) != firedBefore)
                    {
                        // An advance reached the timer meanwhile; Fire already accounted for it.
                        Volatile.Write(ref _period, period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero ? 0 : period.Ticks);
                        return taken;
                    }

                    if (owner.Now == before)
                    {
                        Schedule(dueTime, period, before);
                        if (Interlocked.Read(ref _fired) != firedBefore && _period == 0)
                        {
                            // Fired between the check and the publish: a one-shot is spent.
                            Volatile.Write(ref _nextDue, long.MaxValue);
                        }

                        // A due time is on show: wake the waits that look for one.
                        owner.NoteChange();
                        return taken;
                    }
                }
            }

            /// <summary>
            /// As <see cref="ITimer.Change"/> answers: false for a disposed timer, which is not armed again and stays
            /// out of the record. It used to answer true always, whatever the inner timer said.
            /// </summary>
            public bool Change(TimeSpan dueTime, TimeSpan period)
                => !IsDisposed && Arm(dueTime, period);

            private int _disposed;

            public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

            /// <summary>
            /// The inner timer is disarmed and never disposed. Its <c>Change</c> looks whether it is disposed and then reads
            /// its callback, with no lock, so a dispose on another thread in between queues a waiter with a null callback:
            /// the advance that reaches it throws a <see cref="NullReferenceException"/> and the clock is dead
            /// (<see cref="CallbackFailure"/>). <see cref="Arm"/>'s retry makes that likelier than it sounds, since it calls
            /// <c>Change</c> again exactly when another thread advanced the clock, which is when the timer fires, ends
            /// what it timed and is disposed. A timer that is only disarmed keeps its callback, and
            /// <see cref="Fire"/> does nothing once this one is disposed.
            /// </summary>
            private void Disarm() => Inner?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

            /// <summary>
            /// Whether the inner timer still takes a change: a disposed one answers false. A disposed wrapper timer must keep
            /// this true (see <see cref="Disarm"/>); the unit test reads it because the race it guards is not reproducible on CI.
            /// </summary>
            public bool InnerTakesChange => Inner?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan) ?? false;

            public void Dispose()
            {
                Volatile.Write(ref _disposed, 1);
                owner.Forget(this);
                Disarm();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}

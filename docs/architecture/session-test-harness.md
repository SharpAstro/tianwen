# The session test harness: fake time, the pump, and the guider race

Moved here verbatim from `CLAUDE.md` ("Test Collections & Parallelism") on 2026-09-12; the rules
that bite stay there as one-liners. Two stories, each a day of misdiagnosis, kept whole because a
paraphrase of a race is how it comes back.

## The guider race that was called starvation for a day

**A fake-clock `SleepAsync` must throw on a cancelled token, exactly as the real one does, and a guider's
`StopCaptureAsync` must not return until its loop has exited.** `FakeTimeProviderWrapper.SleepAsync`
used to `Advance` and return whatever the token said, so a cancelled background loop ran on to its next
natural exit; and `FakeGuider` / `BuiltInGuiderDriver.StopCaptureAsync` cancelled their capture loop and
returned at once (cancelling is synchronous, the exit is not). Every target start is "stop guiding,
slew, start guiding", so the next loop began on the guide camera while the previous one was still
mid-frame: two consumers of one camera, one guide frame released twice (`ChannelBuffer: more releases
than refs`), the new loop's `GuideLoop` nulled by the old one's finally, and the session never saw its
first exposure complete. That is what `DeviceOwnershipTests.AFinishedRunGivesTheRigBack` was -- **a
race, not starvation** (6 of 9 failures in isolation on a quiet box, 0 of 10 after the fix). It was
called starvation for a day because every measurement had been taken under load; instrumenting the fake
clock (fake time traversed, per thread) is what settled it.

**On a clock that a test pumps, a guider's stop is pumped too.** The loop leaves only once the mount has carried out the pulse it is in, whatever the
token says (`PulseGuideTargetExtensions.WaitForPulseCompleteAsync`), and a clock that stands still never ends that pulse
(`FakeCameraMountCouplingTests.StopGuiderAsync`).

## The cooperative time pump, and why the budget bounds a stall rather than the run

**Cooperative time pump pattern** for tests that run session loops via `Task.Run`. Use
`FakeTimeProviderWrapper.PumpUntilCompletedAsync` and **always pass the progress probe** -- never
hand-roll the `while (pumped < budget) { Advance(); }` loop this used to show:
```csharp
ctx.TimeProvider.ExternalTimePump = true;
var loopTask = ctx.Track(Task.Run(async () => await ctx.Session.ImagingLoopAsync(...), ctx.Token));
await ctx.TimeProvider.PumpUntilCompletedAsync(loopTask, TimeSpan.FromHours(4),
    progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);
```
The order matters: `ExternalTimePump` first, then the time a test measures from, then the task. A task started before that sleeps on a
clock that still moves by itself. `SessionCloudGateTests` started its hold first, and on a busy runner a hold of a minute read as 15 s (#2895).

**Pump only what waits on the fake clock.** Work that waits on nothing the clock drives (a disconnect waiting for a
stream's task, a stream that ends on a flag) is awaited on the test's token, bounded by the fact's `Timeout`, and never
pumped. With nothing parked on the clock the pump steps its coarsest 5 s after each 50 ms of wall-clock time, so a
10 s cap is about 100 ms of real time, and a probe cannot help when what runs late (a thread start, a hop through the
pool) moves no counter. `DALCameraSdkGateTests.ADisconnectDuringSetupEndsTheSegmentBeforeAnyWindowIsSet` was pumped
that way and failed five times on Windows CI with "Pumped 00:00:10 of fake time over 2 advances" (#2620); holding the
segment's thread 150 ms reproduced it 20 times in 20.

**One thread moves the fake clock.** Only one thread at a time fires its timers: an `Advance` made on a second thread meanwhile
returns at once, the clock moved and no timer fired. A test that sleeps on the clock in a loop of its own beside the session makes
two such threads, since without `ExternalTimePump` every `SleepAsync` is an advance. Held up in the middle of one, the test let
`MoveTelescopeCoversToStateAsync` run through all 1,000 of its 3 s waits, 50 minutes of fake time in 7 ms of real time, before the
timer that opens the cover had fired, and the move was reported as failed (#2462, reproduced by holding one callback open). So
the pump is the only thing that advances (`SessionLifecycleTests.PumpedAsync`), and `OneThreadMovesTheFakeClockTests` fails on the loop. It fails on a
loop of `clock.Advance(step)` as well: that one chooses its own step, and with only a `Task.Yield()` between two steps it holds a core
until the task is done. A wait for a sleeper the test holds no task of is `WaitForFirstWaiterAsync(ct)`.

**A timer callback that throws kills the fake clock.** `FakeTimeProvider.WakeWaiters` closes a gate before it runs the
callbacks and opens it only after the last one returned, so after an exception no timer on that clock fires again, while
the exception goes to whoever called `Advance`, who may log it and carry on. On CI (2026-12-16, tianwen#2781) that read
as "made no progress for the last 04:00:00", one minute and four fake hours after a frame's writer had logged a
`NullReferenceException`. The pump now throws at once, with the callback's exception as the inner one. The null came from
the library too: its timer's `Change` can be overtaken by a `Dispose` on another thread and then queues a waiter with no
callback. The wrapper's timers are therefore disarmed and never disposed (`RecordedTimer.Disarm`), and a test makes its
timers on the wrapper, never on a `FakeTimeProvider` that two threads use.

**The clock stands still while a timer callback runs.** The same gate means that while one callback runs, on whatever
thread won the gate, no other timer fires: a thread that reads the clock or arms a timer meanwhile returns at once, and
so does an advance. The wrapper's parks are not behind that gate, so an advance still releases the session's sleeps.
`FakeCameraDriver` renders its frame inside its exposure timer's callback, at most about 150 ms on CI. When that callback
ran on a thread other than the pump's, the pump went on advancing, and once it no longer dwelled after an advance whose
sleep parked again (#2829), it took a dual-plate session through the two minutes `FilterChange` gives a wheel in under
27 ms. The wheel's timer was then two minutes overdue and had never fired ("Fake Filter Wheel 1 did not reach SII within
2 minutes"). The high-altitude utilisation test and the Skywatcher meridian test failed the same way, a frame and a flip
waiting on a timer the gate held. Measured on #2845: the dual-plate test failed 4 times in about 280 runs, and the pump
advanced about 33 times a run while a callback ran on another thread. So the wrapper counts the callback running
(`RecordingTimeProvider.ACallbackRuns`), and before each advance the pump waits for it to return, woken by its return
(`WhenNoCallbackRuns`): with that, 0 failures in 100 runs, and the pump met a running callback once in those 100 runs and
waited 8 ms. This narrows the window and does not close it: the count is read once before each advance, so a callback
that starts after that read, or a gate holder that fires two callbacks in a row (the count is 0 between them), can still
overlap an advance. A callback that runs past `CallbackRunBound` (20 s) fails the test with its name and thread, as `ClockHeldBound` does
for a held clock: it is stuck, or waits on the clock itself. `FakeTimePumpTests.ThePumpDoesNotMoveTheClockWhileATimerCallbackRunsOnAnotherThread`
holds a callback open on a thread of its own and sees the clock stand still.

**No test chooses a step: each advance goes to the next instant something waits for** (#1122). That is the
earliest target of a parked `SleepAsync` or due time of a ONE-SHOT timer made on the clock (a fake camera's
exposure ending, a slew arriving, a `Task.Delay`), held between a finest step of 100 ms and a coarsest of 5 s
(`DefaultFinestStep`, `DefaultCoarsestStep`; a test passes its own only with a reason). A periodic timer is a
POLL and never sets the step: the fake mount's axis timer fires every 100 ms all night, and stepping to it cost
tens of thousands of advances per fake hour. Its callback still fires once per period inside the advance, and a
`PeriodicTimer` coalesces by design.

**The pump sleeps between its looks, and wakes on what it waits for** (#2081). A parked sleep is released by the
advance that reaches it (`Advance` releases every due park), and no wait of the pump polls a parked sleep. Each wait
looks at its condition and, while it does not hold, sleeps until a sleep parks or leaves its park, the driven loop
ends, or the wait's bound runs out, and looks again. The waits, and why each is there:
- after an advance, the released sleeps leave their parks before the clock moves on, so a poll reads the instant
  it was released at;
- before an advance, the pool's queued work gets one turn (a single `Task.Yield`), so what a timer woke (the imaging
  loop's tick) runs. The pool raises no event, and its queue is the whole process's, so the pump does not wait for it
  to empty (below);
- a 1 ms minimum dwell per advance, because nothing observable says a loop just started, or still being
  compiled, has reached its first wait: without it a healthy `PeriodicTimer` loop was overtaken by a whole
  budget of advances, in 18 ms, before it ticked once. The old delays were that dwell by accident. An advance that
  released a sleep which then parked again goes without it, whatever timers it fired, since the pump has seen the loop
  reach its next wait, but only while the loop moves: once it has gone half its budget without
  progress, every advance dwells again, for 5 ms (`StalledDwell`) instead of 1 ms, so an off-clock poll gets real time
  before the pump calls a stall (`DwellsTaken`, `DwellsSkipped`, `StalledDwells`).

**Until #2081 the pump waited by YIELDING** (#1122): a 1 ms `Task.Delay` measured about 11 ms on a win-arm64 laptop
even with `WindowsTimerResolution` held, a parked sleep polled with one, and the pump paid two per advance, about
22 ms. A yield loop puts itself back on the pool's queue each time it runs, so it is never asleep and held a core for
as long as it waited. Measured on CI before the change (an experiment branch, never merged: the whole functional suite
twice per wait on GitHub's runners, medians):

| | Linux run / CPU | Windows run / CPU |
|---|---:|---:|
| yield | 547 s / 1998 s | 672 s / 2356 s |
| sleep (this pump) | 524 s / 1588 s | 732 s / 2382 s |

The Windows cost is nearly all `SessionImagingTests` (150 s to 516 s, each test 3 to 7 times slower). On the Windows
runner a woken wait runs about 5 ms after its timer fires: a 1 ms pause cost 6.1 ms there, against 1.2 ms on Linux.
The high-resolution timer (`HighResolutionWait`) measured no better (6.6 ms), so the pump sleeps on the ordinary
timer, rounded up to whole milliseconds (`HighResolutionWait.CoarseDelayAsync`; `Task.Delay` drops the fraction, so a
wait under 1 ms would end at once). The tests' own work fills the Windows runner's cores, so no CPU was saved there
either. One wait per advance, with the dwell first, was slower again on Windows (951 s, and one test ran out of its
2 minutes). The owner chose the sleep at that cost over a pump that spins.

**What the pump does not wait for** (#2081 follow-up). Two of those pauses still cost Windows most of a test, and the
pump now skips them where they wait for nothing. In a whole Windows functional suite,
`GivenHighMinAltitudeWhenTargetDropsBelowThenImagingStopsEarly` took 71 to 92 s against its 120 s timeout (9 to 14 s
before the sleep, and 10 s when run alone). Over its 6,200 advances, 51 s went to the 1 ms dwell (about 8 ms each on
the loaded runner, up to 138 ms) and 28 to 31 s to the pool-quiet wait. That wait looked at the queue each millisecond
for up to 2 ms after its one turn, and on about one advance in four the queue never emptied, since other tests' work
fills it. So:
- the pool's work gets its one turn and no more;
- the dwell is skipped after an advance that released a sleep which then parked again, whatever timers the advance
  fired, and kept after one that only fired timers, the case it is for. Keeping it after any step that fired a timer was
  tried in review and measured on CI, on Windows: the high-altitude test took 28.1 s counting every fire and 23.1 s
  counting one-shot timers only (a camera's exposure, a guider's frame), against 6.0 s without, and `SessionImagingTests`
  224 s and 218 s against 100 s. What a timer woke gets the pool's turn at the top of the next pass, and no test failed
  without the gate;
- and it comes back, at 5 ms, once the loop has gone half its budget without progress (with no progress probe the count
  is all the fake time pumped, so such a caller loses the skip after half its budget). A sleep that parks again can be a poll
  for work the clock cannot see: `DALCameraSdkGateTests`' reset polls every 20 ms of fake time for a vendor call that
  ends in real time on the stream's own thread, and with no dwell at all the 100 advances of its 10 s budget went by in
  8 ms, before the call had, and the pump called a stall. A session's imaging loop ticks every few seconds against a
  budget of hours, so it never gets there.

Measured on CI (an experiment branch, never merged: the whole functional suite twice in each mode per OS, and the
pumped unit classes three times):

| | Before | After |
|---|---:|---:|
| `GivenHighMinAltitude...`, Windows | 88.6 s, 91.9 s | 7.2 s, 7.6 s |
| its dwell / pool-quiet time, Windows | 50.5 s / 28 to 31 s | under 0.1 s / 0.4 s |
| `GivenHighMinAltitude...`, Linux | 11.6 s, 11.7 s | 3.5 s, 3.8 s |
| Windows suite, test times summed | 1,875 s, 1,857 s | 1,491 s, 1,520 s |
| Windows suite, first start to last end | 727 s, 708 s | 648 s, 676 s |
| Linux suite, first start to last end | 599 s, 598 s | 605 s, 607 s |

No pumped test failed. The cost is on Windows: tests on the real clock that start a node and run beside the pumped
ones (`NodeGuidingTests`, `RigSiteTests`, `LocalNodeLauncherTests`) took about 7 s where they took about 2 s, since a pump
that does not pause keeps a core. Each is far below its timeout.

Measured on the 52 pumped session tests (`SessionPhase`, `SessionImaging`, `SessionObservationLoop`,
`SessionFilter`, `SessionScoutAndProbe`), win-arm64, against the fixed-step pump the day before: **4m06 to
2m27**, 244.8 s to 145.7 s of test time, 48 of 52 faster. The two flip tests that got slower (2.2 to 4.8 s and
3.7 to 5.9 s) run their guider at its own 2 s cadence now, about 900 guide frames over 35 fake minutes where 5 s
steps allowed about 400; that is more simulation, not pump overhead (about 1.6 ms an advance). The coupled
meridian run in `SessionObservationLoopTests` went from 3m06 to 51 s.

**The budget bounds a STALL, not the run, and the probe is what makes that true.** Waiter pacing alone
is not enough: `WaiterCount` is global and a fake guider/camera is parked in `SleepAsync` more or less
permanently, so "is anyone waiting?" answers yes whether or not the driven loop has caught up -- while
the loop's own tick is a `PeriodicTimer`, which registers no waiter AND **coalesces**, dropping any tick
whose continuation is still queued. Every advance the loop does not observe is budget spent for nothing,
and how many there are is a property of the thread pool: measured on one machine, one test, nothing but
scheduling changing, a 30-minute observation cost **33 to 50 minutes** of budget. A CI runner four
collections deep is free to be an order worse, and then a healthy loop trips a fake-time cap that reads
exactly like a hang -- which is what `GivenCloudsRollingInWhenStarCountDropsThenConditionDetected` did
on 2026-09-02. With the probe the budget resets on progress, so a slow runner merely takes longer, while
a loop that has genuinely stopped still trips it. A real hang stays bounded by `[Fact(Timeout = ...)]`.
Pinned by `FakeTimePumpTests`, whose no-probe case is the old pump kept green as the shape of that
failure. The pump **throws** with the counters on give-up, so do not read a downstream
`IsCompleted.ShouldBeTrue` as the diagnosis.

**The clock stands still while the run is at work (#3023).** The run is what a test starts after it has set `ExternalTimePump`. The
pump knows at any moment whether a thread computes for it, and does not move the clock while one does. `FlowAtWork` marks the run
with an `AsyncLocal`; the runtime carries the mark into every task, continuation, parallel loop and thread that comes out of the run,
and calls back on the thread itself when it takes the run's work up and when it puts it down. After each quiet look the pool gets its
turn, for between two pieces of its work the run has no thread. A thread that is at work for 30 s of real time fails the test and says so.

A thread of the pool that only waits inside the run's code counts too, for one second. A parallel loop's own thread waits for the last of
its parts, and once that has ended, for a processor. With more busy threads than processors that took up to 56 ms, in which no thread
computed for the run and the pool's queue was empty, and once the clock of `FakeTimePumpTests`' own loop went on by two and a half minutes
in it. After the second the thread is taken to wait for the clock, and is let be until it takes the run's work up again, so a test that
holds one at an event pays for it once. A thread that is not the pool's (a device's own loop, a log's writer) says nothing by waiting.

Until then the pump went by the sleepers alone. With nothing parked it moved on after 50 ms of real time, and at once where a guider or a
camera slept, by up to 5 s a step, so a run that took a second for a frame's stars on a busy machine came back minutes later by the
clock. Four copies at once of `ANightThatAMountLimitEndedIsComplete` on a busy machine: its lights of 30 s began 126 s apart in the middle and
up to 308 s; with the clock that waits 30 s and up to 47 s. Of the 22 tests that failed on one machine of CI only, in 60 failed runs between 19
and 28 December 2026, half ran on this pump, and 20 of the 22 failed just once: each run met another night, and each time another test tripped.

**What the pump still cannot see:** a file or a socket that the run waits for, a thread that the machine has not scheduled yet between two
pieces of work, and a run whose test set `ExternalTimePump` after it had begun. Set in an `async` helper that has returned the mark is
gone, and the pump refuses to pump. So the next rule stands.

**A test is held to what the run did, never to how much fake time it took.** Measured on 2026-12-23, before the clock waited for the run, with four
runs of the same tests at once: lights of 30 s began one to four minutes apart. Two minutes of cloud then held two
lights where a test asked for three, one minute two where another asked for three to five, and the nine minutes around
the meridian four where a third asked for more than eight; six more tests gave a wait a few minutes of room and had
only not met such a machine yet. So a count is taken against the run's own record (every light until the pause is
cloud; no exposure starts while the run says that it waits), and where a time has to be asked, it is that a wait ended
long before it would have by itself (within half an hour, of an hour and a half), not that it took what it takes on a
quiet machine. How many lights a whole observation has may be asked: the loop measures it in its own ticks.

**Where a step has to come before a time that the clock could run past, the clock is held while the run is awake.** Two tests
failed on CI on 2026-12-24, once each, because it was not. Rough focus takes a lost picture again after 11 s and points anew
after a quarter of an hour, and the clock went through all of that in the middle of one look at the camera
(`RoughFocusTakesAPictureThatNeverComesAgain`). A goto is stopped where it comes to the mount's limit, and it went on to its own
end between two looks at that (`AStageWhoseGotoComesToTheLimitEndsTheRunWithThat`). With one look held up for three seconds they
fail 9 times in 10 and 10 in 10, and not once in 10 each with the clock held. A third failed twice after that
(`ARunStoppedDuringALimitsParkLetsTheParkRunOn`, #2996): its goto comes to the limit after 55.5 s of the 60 it was given, so one
look that took more than 50 ms just before the limit, and with it one step of 5 s, was enough.

`CreateSessionAsync(withRunClock: true)` gives the run a `DeviceClock` of its own, as a guided mount has below, and the mount
shares it, since the run waits for a slew in the mount's sleeps. The pump's `clockHeld` is then that it has no sleep the clock
has yet to reach (`ctx.RunClock is { Asleep: 0 }`). Only for a stretch in which the run waits for nothing else that needs the
clock: the guider and a cover are waited for in sleeps of their own, so the run is awake then too, and holding the clock locks
up. So does holding it until the run has taken the step, asleep or not: its next look comes after a sleep.

**What a test does to the rig for a while is timed from the ask of the run that notices it.** A guider that was closed was back
two minutes after it went. The clock runs on while any device sleeps on it, so a few milliseconds in which the run is at work are
minutes of it: the guider was back before the run had asked it once, and a test that expects the run to wait for it failed
(`SessionGuiderLossTests`, on CI on 2026-12-24, #2927). It is now back two minutes after the run asked it in vain. Timed from
when the test sees the run say that it waits will not do either: by then a run 0.3 s late had given the guider up. A mount
that goes silent there is timed the same way, from its first read that goes unanswered (`ReadAsked`). The guide poll also
keeps the clock moving while the run is at work, and `clockHeld` begins only with the run's first wait, so more than five
minutes could pass during the first ask and the run gave the guider up unwaited for; it now counts from its first failed
ask (#2958).

**A poller beside the run sleeps on the run's clock too.** While a guider calibrates, its guide poll sleeps every
`Session.GuideStatsPollInterval`, so `Asleep` is not 0 while the run is at work. A pump that holds the clock for the run
asks `AsleepButFor` that interval.

**What a run says while it waits is noted as it goes to sleep with it (`DeviceClock.OnSleep`), never by a look between two steps
of the clock.** The pump looks when it gets to it, and a run whose guider is back at its second ask says that it waits, sleeps its
five seconds and is done with it between two of those looks (the same test, on CI on the same day). The hook runs on the run's own
thread, before the clock can move on for it.

**The pump advances on its own thread, so a fake device that reads the clock twice for one event can see it move
in between.** The fake camera reported its start from one reading and armed the timer that ends the exposure from a
second; a step landing between the two put the end that step late, past the session's wait for the reported end and
its fifth of a tick of polling, and one fetch was given up on CI
(`GivenHighAltitudeTargetWhenImagingLoopThenHighUtilization`, `FetchesGivenUp` 1 against 0; #1414 made that check).
The camera now ends a due exposure itself whenever its frame or state is read, at the reported start plus the
duration, and changes its state and the exposure it belongs to under one lock. A new fake device states each event's
instant once and derives the rest from it; `FakeCameraExposureTests` moves the clock as the timer is armed.

## Test collections and parallelism in full (moved from CLAUDE.md, 2026-10-09)

CLAUDE.md keeps one line per rule; this is the section's full text as it stood, moved verbatim ("this file" in it is CLAUDE.md).

Tests grouped into `[Collection("X")]` by functional area. **Any test that drives a `Session` belongs in
`[Collection("Session")]`: the rule is about what a test DOES, not what it is CALLED**, and they run
sequentially so several sessions' concurrent `Task.Run` + `FakeTimeProvider` timer callbacks cannot
starve the pool. It used to be written as "all `Session*Tests`", and three classes drove real sessions
from outside every collection because their names did not match: `DeviceOwnershipTests`,
`SessionFaultCounterTests` and `SessionScoutClassifierTests`. If it calls
`SessionTestHelper.CreateSessionAsync`, it is a session test.

**A fake-clock `SleepAsync` must throw on a cancelled token, and a guider's `StopCaptureAsync` must not
return until its loop has exited**, or the next target's guide loop starts on a camera the previous one
hasn't released yet: `DeviceOwnershipTests.AFinishedRunGivesTheRigBack` was this, a race misdiagnosed
as starvation for a day. Full story: `docs/architecture/session-test-harness.md`.

**No wall-clock timeout inside a test**, a `CancellationTokenSource` or a `Stopwatch` budget alike;
use `[Fact(Timeout = ...)]` and wait on `TestContext.Current.CancellationToken`, which xunit cancels at
it (inner timeouts cause flakes). #940 was one: a 10 s budget inside a 60 s test ran out while a machine
stalled by other work had not yet scheduled a node's first journal write, 40 ms of work on a quiet one.
`NodeWait` (the functional tests) is the shape: bounded only by the test's timeout, it logs what it sees
as it changes, so a timeout says whether the code was stuck or starved. **A test that drives a whole run
needs that bound**: a wedged run hangs rather than fails, and an unbounded hang is a five-minute
`--hangdump` timeout plus a multi-GB dump instead of one red test.

**A click through the GUI's handler is one shot, and a loaded runner can swallow it** (#2023, a TUI disconnect test
that hung to its 30 s on CI with a thread pool starved for longer than that). The handler's safety read and its
disconnect post are control calls, each on the client's 10 s budget (`Control`; the 5 s is the state poll's); a call that outruns it comes back as `TianWenNodeClient.NoAnswerText`,
the handler notes it and gives up, and a test that waits on what the click would have done waits for ever. Two rules for
a test in this shape. **Name every wait**: `GuiNodeHarness.UntilAsync(waitingFor, condition, ct)` is `NodeWait`'s, so the
output says what it waited for and the handler's notes meanwhile, and a timeout says it again. **Ask again for a no-answer,
and for nothing else**: `GuiNodeHarness.ActUntilAsync` makes the gesture again when the handler noted a no-answer and no
transition is in flight, never for a refusal (a leased device, a wrong signal), which is what such a test is FOR
(`GuiNodeHarnessAskAgainTests`). The harness's own connect asks again the same way: the launcher asks the node on its
socket within 2 s, and a 5.9 s GC pause lost a whole test's start to "No answer within 2s" (j4184). Once an ask after a no-answer connects, the harness clears the notes the unanswered asks left, so the test starts with the feed a clean start has. A row also captures its device's connection when it is built, so a test builds the
tab only after `UntilDevicesReadAsync`: the harness has no host loop to read the devices every two seconds. That wait,
and any wait for the view to learn a device, is on what the view holds of each device (connected or not, and who leases
it: `GuiNodeHarness.DevicesTheViewHasWrong`), never on a read's answer, which says whether the read CHANGED what the view
shows (#2130), not whether the node answered. The node's `DEVICE-STATE` pushes can tell the view everything before the
read lands, and once a run leases the mount nothing moves, so every read answers false: taken for no answer, that waited
out a click test's 30 s (#2828).
**A stall is said, never guessed**: a node's log with 8 to 16 s between two lines that are milliseconds apart in
every other run, on CI and on a busy desktop alike, is the process or its pool not running, which a wait that logs
only when its own loop runs cannot tell from a hang. `StallWatch` (started first and disposed last by
`GuiNodeHarness`) is a dedicated thread that wakes every 100 ms and a work item it keeps queued to the pool, and says
into the test's output when either is a second late: the dedicated thread late means the process was not scheduled
(its CPU time and GC pause over the gap say whether the operating system withheld it or the process was busy), the
pool item late with the thread on time means work that does not yield holds the pool. Read it before blaming a wait.
On a desktop at full load (pilot's jobs run below normal) it measured a process given no CPU at all for 47 s (cpu +0.1 s,
gc pause 0) and a GC pause of 7 s with no CPU behind it: a test with a 30 s timeout cannot pass through that, and the line
is how to tell it from a wait that never came. A test whose timeout ends it has its output closed under it while its body
runs on, so the watch stops at the first write that throws; letting that exception out of its own thread ended the host.

**Under xunit 4.x that bound is reliable** with the default `parallelAlgorithm`, Conservative, which all
three suites use: 4.0.1's `IFactAttribute.Timeout` documentation calls timing and timeouts undefined only
under `Aggressive`. Older xunit documented them as undefined whenever parallelization was on, and this
file said so until #940. Never set `parallelAlgorithm: aggressive` without giving that up.

**A `Timeout` on a SYNCHRONOUS test does nothing at all** and the analyzer now says so
(`xUnit1069`): the framework can fail the test but cannot interrupt a body that never awaits. 36
such attributes were decoration and were removed in 9.0; if you add one, the test must reference
`TestContext.Current.CancellationToken` for it to mean anything.

**Less parallelism is faster here, and the config only counts if it is copied to the output.** All three
test projects carry an `xunit.runner.json` (`maxParallelThreads: 4`; Simulators pins 1 +
`parallelizeTestCollections: false`) **and** a matching
`<Content Include="xunit.runner.json" CopyToOutputDirectory="PreserveNewest" />`. `TianWen.Lib.Tests`
had neither for a long time while this file claimed otherwise, so xUnit silently defaulted to the core
count and thrashed the box; adding both cut the suite from 8m45-12m to 7m46 **and made it green**:
contention was dominating. Never diagnose a slow suite by re-running it repeatedly: one run with a TRX
logger, then rank durations.

`SessionTestHelper` defaults to `FakeMountDriver`; pass `mountPort: "LX200"` or `"SkyWatcher"` only for
protocol-specific tests.

**Use the cooperative time pump** (`FakeTimeProviderWrapper.PumpUntilCompletedAsync`) for a session loop
run via `Task.Run`, **never choose a step** (each advance goes to the next parked sleep or one-shot timer,
#1122), and **always pass the progress probe**: the budget bounds a STALL, not the run,
because a `PeriodicTimer` tick coalesces and registers no waiter, so an unobserved advance is budget
spent for nothing (measured 33-50 minutes of budget for one 30-minute observation). Pattern, the
measurements and why a naive `while (pumped < budget) { Advance(); }` loop is wrong:
`docs/architecture/session-test-harness.md`.

**Never** use `SleepAsync(subExposure)` in a pump loop; it advances fake time even when the `Task.Run`
hasn't been scheduled yet, causing targets to "set" before imaging starts. `Advance` fires timers
synchronously; `Task.Delay(1)` yields to the thread pool.

## How much the misaligned-Skywatcher guider settle varies (#1910)

`GivenBuiltInGuiderWithMisalignedSkywatcherAndCameraPulseWhenCalibrateAndGuideThenStaysLockedWhileMountDrifts`
(`FakeCameraMountCouplingTests`) once settled at `TotalRMS=4.46" RaRMS=0.16" DecRMS=4.46"` on CI (run 40770669522,
x64 functional leg, PR #1873) against its 3" bound. #1910 asked how often that happens and why.

**Method.** A temporary `[Theory]` ran the unchanged scenario 400 times (two batches of 200) on win-x64, 16 cores,
Release, `maxParallelThreads: 4`. Each case printed the At-settle statistics, the hand-pump iterations, the fake
time pumped and the chosen guide star. Batch 1 ran with nothing else on the machine (23 min). Batch 2 ran while a CPU
burner was meant to keep the box busy, but the burner exited after about 26 of its 50 minutes, so only the first
part of that batch was loaded (23 min); how many burners that was is not recorded. The cases of one theory share a class and run one after another, so even
the loaded batch never had four of them contending. The theory is removed again and no seam was added or kept.

**Distribution of the At-settle RMS (arcsec).**

| Batch | Column | min | median | p95 | max | over 3" |
|---|---|---|---|---|---|---|
| 1, idle, 200 runs | Total | 0.021 | 0.158 | 0.212 | 0.244 | 0 |
| | Ra | 0.000 | 0.043 | 0.123 | 0.174 | 0 |
| | Dec | 0.003 | 0.141 | 0.197 | 0.215 | 0 |
| 2, partly loaded, 200 runs | Total | 0.012 | 0.062 | 0.186 | 1.987 | 0 |
| | Ra | 0.001 | 0.049 | 0.120 | 0.175 | 0 |
| | Dec | 0.002 | 0.029 | 0.162 | 1.987 | 0 |

**What was found.**

- The 4.46" settle did not reproduce in 400 runs. The worst run, 1.99" Dec (batch 2, run 36), is about 8 times the
  next worst Total of either batch (0.244") and 32 times batch 2's median, so the Dec distribution has a real tail,
  but it stays under the 3" bound.
- Suspect 1 (a fixed star field) is wrong as stated: the guide star the loop locks varies run to run (173 distinct
  positions in 200 idle runs, 138 in the batch 2 runs), clustering near (595, 490), (51, 270) and (198, 305). Odd-star
  runs settled as well as the rest, and the 1.99" run locked an ordinary star at (586.65, 480.91) with SNR 2710.
- Suspect 2 (the hand pump's real-time `Task.Delay(1)` yield) is not supported by cadence: the pump needed 434 to 468
  iterations and 108.5 to 117 s of fake time, and the 1.99" run sat in the middle (444 iterations, 111 s). Batch 2
  did not need more iterations than batch 1 (median 445 against 448). What was NOT tested is real four-way
  contention, since the burner died and the cases ran sequentially. The suspect is not cleared, only not shown.
- `GuideFrameCount` read 1 at settle in every run, so it says nothing about a settle's quality. It does advance
  across a pump: one unloaded run read 1 at settle and 83 after the 175 s sustained pump. That is why the pumps use it
  as their progress probe (a stall is a probe that stops moving), though it was not used as a statistic here.
- Reading: the 4.46" CI settle looks like the far tail of a mostly tight but occasionally spiky Dec distribution
  on a loaded runner. The 3" bound sits well over ten times above the typical settle. Nothing measured ties a bad run
  to a frame count, a pump cadence or a star choice, so the cause of the tail itself is not established.

**For the fix leg.** Do not widen the bound to hide it. Drive the scenario with the cooperative
`PumpUntilCompletedAsync` plus the progress probe (the pump the rest of the suite uses, #1122), which removes the
dependence on a real-time yield. To judge any fix, repeat the scenario under real contention (several such tests at
once from separate classes) and read the Dec RMS tail, since an idle sequential batch cannot show it.

### What the fix changed, and what a loaded re-run showed (#1910)

**The hand pump is gone.** Every guide loop in `FakeCameraMountCouplingTests` (the calibration waits, the 175 s
sustained run, the fresh-model run, the dither settle, the cloud-fail wait, the lost-lock and recover waits) now goes
through `FakeTimeProviderWrapper.PumpUntilAsync`, a pump-until-condition overload beside `PumpUntilCompletedAsync`
that shares its body (`PumpCoreAsync`) and takes the same progress probe (`GuideFrameCount`). The test helpers are
`PumpGuiderAsync`, `PumpUntilGuidingAsync` and `PumpForAsync`. Four mount-only loops (`Advance(1 s)` then `Task.Delay(1)`)
remain, in the slew and advance tests: none has a guide loop to pace against and none sets `ExternalTimePump`, so
there is no loop whose progress a probe could watch. They are left on purpose.

**The first loaded repeat still failed, and showed the real mechanism.** With the cooperative pump and nothing else
changed, 120 runs of the target test beside twelve CPU burners (each a 2400 s, 40 minute busy loop, all started at once; the
batch's own length and how much of it the burners overlapped were not recorded, and they had expired when checked
afterwards) on win-x64 (16 cores) failed 2 times, both in the
sustained phase and not at settle: `TotalRMS` 5.17" and 5.93" against the 5" bound (At-settle 0.50" and 0.60", so
the 3" settle bound held). Both runs carry the same signature, one frame with a single RA excursion of 26.0" (a
`corrRA` of -859 ms in one) while Dec stayed near 0.35". That is about 1.7 s of sidereal drift, a guide tick that was
never observed, not a spread in the guider's own behaviour.

**The cause is a hypothesis, now with a measured basis.** The guide loop waits only through `SleepAsync` (`GuideLoop`);
the one `PeriodicTimer` in the guider code is the dither settle ticker in `IGuider.cs`, on the real system clock and not
the fake one, so a coalescing `PeriodicTimer` tick is NOT the mechanism. The supposition is that the pump gave a released
sleep only `SettleBound` (2 ms) to park again before the next advance. Once that ran out, `NextStep` saw only the targets
already parked (another axis's pulse wait, a device poll) and stepped to the nearest of them, up to the 5 s coarsest step,
so the loop's next frame saw the drift of a whole skipped interval at once. Go-around 2 timed the re-park itself, unloaded
(win-x64, 16 cores, Release, the whole class): over about 2,000 re-parks the median is under 0.01 ms, but p90 is 1 to 3 ms,
p99 4 to 48 ms by test, and the longest 437 ms (calibration's first frames). So 2 ms cut real re-parks short on one advance
in ten even with nothing else running, which a loaded runner stretches. The skipped wake itself was still not caught in a
failing run; the 26" RA excursion (about 1.7 s of sidereal drift) in each of the two failing loaded runs is the only trace.

**The change.** `PumpUntilAsync` takes an optional `settleBound`. After an advance the pump waits for the loop to park again
(`WaiterCount` back at its earlier level; the count is per `FakeTimeProviderWrapper`, so it measures that test's loops only)
and ends the wait the moment it does. At the time of that change the pool-quiet wait kept the 2 ms default (the #2081 follow-up replaced it with one yield), since the pool's pending count is
process-wide and a neighbouring test would otherwise stretch it. No test bound was widened (3.0" settle and 5.0" sustained
stand).

**The guide pumps' bound, and what it cost (go-around 2; gone since #3023, see the end of this section).** The first version passed `GuideSettleBound` of 1 s and called it
a backstop that only a stopped loop would pay. That was wrong. `FakeTimeProviderWrapper.ReParkWaitsRunOut` now counts the
re-park waits that ran to the bound, and the guide pumps print it (`Pump: ... run out`). An advance that releases two parks of
which one ends without parking again (one pulse axis's wait finishing while the other's runs on) leaves the count one short
for good, so the wait runs out every few seconds of fake time: 80 to 100 times in the misaligned-Skywatcher test, about 40 per
110 s calibrate-and-settle pump elsewhere, and nearly all of each test's wall time was those waits. `GuideSettleBound` became
500 ms, above every re-park measured (437 ms), which halved that cost. The 1050 s training pump in
`FreshNeuralModelTrainsStablyAndSavesNewSample` kept the 2 ms default (about 450 run-outs; at 1 s it ran past its 180 s
`Timeout`). Every other guide pump used `GuideSettleBound`. A condition that tells "ended" from "not yet parked" would remove
the run-outs, but nothing the provider can see makes that distinction.

**Durations, unloaded** (win-x64, 16 cores, Release, `FakeCameraMountCouplingTests` alone, `maxParallelThreads` 4, one run
each):

| Test | `Timeout` | before (main, hand pump) | 1 s bound | 500 ms bound |
|---|---|---|---|---|
| MisalignedSkywatcher ... StaysLockedWhileMountDrifts | 120 s | 19.1 s | 84 to 92 s | 49.6 s |
| CloudDuringFirstCalibration ... RetrySucceedsAndGuides | 120 s | 10.1 s | 44 to 49 s | 23.7 s |
| GuidingWhenDither ... SettleCompletesViaGetSettleProgressAlone | 120 s | 6.5 s | 47 to 48 s | 22.4 s |
| CloudWhenGuidingRestarts ... AcquisitionFailsLoudly | 120 s | 10.5 s | 46 to 47 s | 23.9 s |
| CloudDuringGuiding ... LostLockAndRecoversOnClear | 120 s | 8.0 s | 38 to 47 s | 18.8 s |
| FreshNeuralModelTrainsStablyAndSavesNewSample | 180 s | 66.8 s | 4.7 s (2 ms training pump) | 4.7 s |

The paced tests are slower than the hand pump because the hand pump never waited for the loop at all, which is what this
issue is about. At 500 ms the target test uses about 41 % of its `Timeout` unloaded, against 70 to 77 % at 1 s.

**What was and was not shown.**
- No failing at-settle run was ever seen. The original 4.46" settle failure from #1910 never reproduced, so no traced
  cause exists for it.
- The only failures observed were the two loaded sustained-phase runs above (5.17" and 5.93"), and a 1.99" Dec
  outlier in one batch (batch 2) that is unexplained.
- An unloaded repeat after the first change passed 120 of 120 (a temporary `[Theory]`, since removed). It cannot
  show the fix works under load, because unloaded runs never failed even before.

**The loaded repeat.** Not run on this code. Go-around 2 asked the owner (a pilot ring card) to load the machine with
about 12 single-thread CPU burners for about 45 minutes beside a temporary 100-run theory, and the owner answered no
(2026-10-30), so no burner ran. The repeat is waived for this leg and moves to tianwen#1923 (opened when the owner first
declined the load), together with the question the measure leg left open: whether a loaded failure still shows
the one-frame 26" RA excursion. Until it runs, the fix rests on the re-park timing above and the unloaded repeat, not on a
loaded result.

**No guide pump has a bound of its own since #3023.** The 500 ms waited for a released sleep that was still on its way to the
next one. That is a run at work, and the clock stands still for it now, however long it takes. So `GuideSettleBound` is gone and
every guide pump takes the pump's 2 ms. On win-x64, 16 cores, Release, while other programs kept the machine busy
(processor at 100 %, 40 threads waiting for it in the middle of readings every ten seconds):

| | main, 500 ms | this |
|---|---|---|
| `FakeCameraMountCouplingTests`, all 15 tests | not run whole | 45 s |
| MisalignedSkywatcher ... StaysLockedWhileMountDrifts, right after one another | 59 s | 3.4 s |
| its Total RMS at settle / over the sustained run | 1.00" / 0.29" | 1.00" to 1.01" / 0.30" to 0.34" |

The loaded repeat was made with it, on that machine and without a burner: 120 runs of that test one after another, at below normal
priority. None failed. A run took 4.4 s in the middle and 143 s at the longest, where the programs above it left it no processor for a
second at a time. The clock before it had failed 2 of 120 beside twelve burners, with 5.17" and 5.93" over the sustained run.

## A guide pulse on a pumped clock (#2330)

A SkyWatcher board has no "pulse for N ms": the driver starts the axis, sleeps the pulse's length on the clock, and
sends the stop. The pump sees only that something is parked, and the pulse's caller parks a wait of its own (90 % of the
pulse, then a poll every 50 ms). So where the driver's thread lost its processor between the end of its sleep and the
stop, the pump moved the clock on for the caller, and the axis ran for all of that fake time. Forty milliseconds of a
busy machine became several pulse lengths. `GuiderCalibrationOnFakeGuideCameraTests` lost its star that way, once on CI;
with every driver held up 40 ms as a sleep ends, each pulse moves the star 4 to 7 px where about 1 px is meant, and the
test fails. One of `FakeCameraMountCouplingTests` (the misaligned mount guided by camera pulses) fails under the same delay. The
node's own pump (`NodeGuidingTests`) does not need this: it sleeps on a timer between steps, and its tests pass with it.

**A test that guides a SkyWatcher mount on a pumped clock does two things:**

1. It registers the hub as `ClockPerDevice.Hub(provider, clock)`, so each device has a `DeviceClock` of its own over the
   test's one clock. A driver asks for its clock once, as it is made.
2. It passes the mount's `HasAPulseToAttendTo` as the pump's `clockHeld`.

The clock then stands still while more pulses are in flight (`PulsesInFlight`, from before the first write until the
stop is acknowledged) than the mount has sleeps the clock has not reached. That covers both ends of a pulse, and an RA
and Dec pair. It is told by the clock and not by which sleeps have returned, since the moment between the two is the one
that matters. Nothing is timed: what the pump waits for needs no fake time, and only a driver that is stuck runs out its
20 s of real time, which fails the test with a message.

**A longer `settleBound` is not this.** It makes an advance wait for a released sleep to park again, and a pulse's last
one never does, so every pulse would pay the whole bound, and a delay longer than the bound would still get through.

To see a guide test on a busy machine, give `ClockPerDevice.Hub` a `wakesLate`: every device's thread is then held up by
that much real time as each of its sleeps ends. It is a real wait at the end of every sleep of every device (exposures, polls
and pulses), so it costs wall time in proportion to the sleeps: the calibration theory's 40 ms case (`driversWakeLateMs` 40)
took 5.5 s on Windows CI against 2.8 s for the 0 case, and 2.6 s on Linux against 0.9 s. The theory is in the Functional
project, where that is affordable; keep a `wakesLate` out of any test that has many sleeps and no need of one.

The pump waits on `clockHeld` with a `Task.Delay(1)` bounded by the 20 s (about 11 ms each on Windows even with the timer resolution raised, #1122), never by
yielding in a loop: what it waits for is a thread the machine has not scheduled yet, and a spin competes with it. A test that
must free that thread does so after a few asks of `clockHeld` (three in `ClockPerDeviceTests`), a count of asks, not of yields;
the first two asks come back to back (the pump's initial look and the loop's first look), so three asks are two delays.

`DeviceClock.Asleep` counts a sleep at the park's own target, which `FakeTimeProviderWrapper.SleepAsync(..., parked)` tells
once the park is one the pump steps to. A read of the clock before the park would be one the pump could advance past, and the
sleep would count as over while its thread was still parked.

A serial probe owes the same. Its budget runs from before it takes the port, so on a busy runner the clock spent all of it before
the first query was sent. `OnStepQuirkProbeTests` moves the clock only while a read waits for the silent device (#2807's CI,
2026-12-17). Such a read has stopped waiting where the end of its budget cancels it, not where a thread goes on after it: counted off
there, it let the clock run on through the second a probe has to answer its cancellation, and the port was given up (#2816; #2912's CI,
2026-12-24). So the cancellation counts it off, inside the clock's own step. The late cases park the port, or what goes on after the read,
on a `TaskCompletionSource` that the pump's fourth `clockHeld` ask releases, with no real delay.

## The fake camera is busy until its picture is in place (#2525)

**A fake camera that reads `Idle` has its picture, and a picture is stored only for the exposure it was
rendered for.** `FakeCameraDriver` renders its picture as an exposure ends, which takes milliseconds
(the failed run's log has 9 ms from a render's log line to its frame being read), and it used to read
`Idle` through all of them and store the picture afterwards with no look at whether the exposure was
still the camera's. On 2026-11-25
`NodeGuidingTests.NodeGuidingRefusesInWordsWhatItCannotRunAndAClaimedMountLeavesTheLoopGoing` timed out
on that: the live view was stopped inside the render (a guide start, then refused), its abort found
nothing to abort, the loop started in its place found the camera idle and exposed, and the old exposure's
picture landed in the new one. The loop read it as its first frame, 7 ms into a 100 ms exposure with no
render logged for it, went to start the next exposure, met its own first one still under way ("camera
state being Exposing") and ended for good. The log read as a second consumer exposing the guide camera;
there was none, and the "exposure nobody is reading" was the restarted loop's own.

The camera now reads `Download` until the picture is stored, the picture and the state change together
under the lock an exposure starts under, a picture is stored only while the count of exposures still says
it is the camera's, and an abort during the render gives the camera back idle and drops the picture.
`FakeCameraExposureTests` stands inside the render by holding the line it logs half way ("FakeCamera
synth"), which needs no seam in the fake. A real camera was checked for the same fault and does not have
it (`ToupTekHandBackProbe`: no early picture in 142 hand-backs on a G3M678M); what it has instead is in
`docs/architecture/driver-resilience.md`, "A stop asks the camera first".

**It hands each picture over once, as a native camera does** (2026-12). After a fetch `DALCameraDriver` still says that a
picture is ready but has none to give, until the next exposure starts. The fake said that none was ready, so a loop that
went on asking about a frame it had already fetched behaved here in a way no native camera does. Rough focus did that
after a quarter of an hour without stars and never exposed again (`docs/architecture/session-invariants.md`, "Rough focus
under a cloudy sky"). A loop that wants another picture starts another exposure; `GetImageReadyAsync` alone does not say
that there is one to come.

## Moved from CLAUDE.md, 2026-11-15

The text `CLAUDE.md` carried until 2026-11-15, where this document did not already hold it; `CLAUDE.md` keeps one line
per rule and points here.

### Test Collections & Parallelism (from CLAUDE.md)

Every rule below in full, with the incident behind it: this document (the guider
race, the time pump, and "Test collections and parallelism in full (moved from CLAUDE.md, 2026-10-09)").

- **Less parallelism is faster here, and the config only counts if it is copied to the output**: every test
  project carries an `xunit.runner.json` (`maxParallelThreads: 4`; Simulators 1 + `parallelizeTestCollections:
  false`) **and** its `<Content Include="xunit.runner.json" CopyToOutputDirectory="PreserveNewest" />`. Never
  diagnose a slow suite by re-running it: one run with a TRX, then rank durations.

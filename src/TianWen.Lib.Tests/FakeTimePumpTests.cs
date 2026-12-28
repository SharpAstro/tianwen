using Shouldly;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// What <see cref="FakeTimeProviderWrapper.PumpUntilCompletedAsync"/>'s budget is allowed to mean.
    /// <para>
    /// The loop below is shaped like <c>Session.ImagingLoopAsync</c> in the two ways that matter, and
    /// both are load-bearing rather than scenery. It parks on a <see cref="PeriodicTimer"/> fed by the
    /// fake clock, which registers NO <see cref="FakeTimeProviderWrapper.SleepAsync"/> waiter and
    /// COALESCES -- a tick that fires while its continuation is still queued is dropped, not queued
    /// behind the last one. And a second task sits parked in <c>SleepAsync</c> for the whole test,
    /// which is what a fake guider's capture loop and a fake camera do in every session test. That
    /// second task is why the pump's waiter pacing cannot save it: <c>WaiterCount</c> is global, so
    /// "is anyone parked?" answers yes whether or not the loop being driven has caught up.
    /// </para>
    /// <para>
    /// So an advance the loop does not observe is budget spent for nothing, and how many of those
    /// there are is a property of the thread pool. That is why the first two tests below differ ONLY
    /// in whether a progress probe is supplied: the no-probe case is the old pump exactly, and it is
    /// kept green here as the shape of the CI failure rather than deleted.
    /// </para>
    /// </summary>
    public class FakeTimePumpTests
    {
        private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);

        /// <summary>Ticks the loop must observe before it returns. Deliberately more than the budget.</summary>
        private const int LoopTicks = 400;

        /// <summary>
        /// A quarter of what the loop needs, so a cap that bounds the RUN can never see it finish
        /// while a cap that bounds a STALL tolerates 100 consecutive dropped ticks before giving up.
        /// </summary>
        private static readonly TimeSpan Budget = Tick * 100;

        /// <summary>
        /// Parks in <c>SleepAsync</c> for the duration, standing in for the fake guider and camera that
        /// keep <see cref="FakeTimeProviderWrapper.WaiterCount"/> off zero in every real session test.
        /// </summary>
        private static Task ParkedDeviceAsync(FakeTimeProviderWrapper time, CancellationToken ct)
        {
            return Task.Run(async () =>
            {
                try
                {
                    await time.SleepAsync(TimeSpan.FromDays(1), ct);
                }
                catch (OperationCanceledException)
                {
                    // The test is over; this is the only way out of a day-long park.
                }
            }, CancellationToken.None);
        }

        /// <summary>Where a run does its work.</summary>
        public enum WorkPlace { ItsOwnThread, AParallelLoop, ATaskOfThePool, AThreadOfItsOwn }

        // Three times and more what the pump used to give a run before it went on.
        private static readonly TimeSpan WorkTakes = TimeSpan.FromMilliseconds(200);

        /// <summary>Computes, and neither sleeps nor waits, for <see cref="WorkTakes"/> of real time.</summary>
        private static void Compute()
        {
            var began = Stopwatch.GetTimestamp();
            ComputeWhile(() => Stopwatch.GetElapsedTime(began) < WorkTakes);
        }

        private static void ComputeWhile(Func<bool> goesOn)
        {
            var data = new byte[1 << 16];
            while (goesOn())
            {
                SHA256.HashData(data, data.AsSpan(0, SHA256.HashSizeInBytes));
            }
        }

        private static Task ComputeAsync(WorkPlace place, Action work, CancellationToken ct)
        {
            switch (place)
            {
                case WorkPlace.AParallelLoop:
                    Parallel.For(0, 4, _ => work());
                    return Task.CompletedTask;
                case WorkPlace.ATaskOfThePool:
                    return Task.Run(work, ct);
                case WorkPlace.AThreadOfItsOwn:
                    return Task.Factory.StartNew(work, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                default:
                    work();
                    return Task.CompletedTask;
            }
        }

        /// <summary>
        /// The clock stands still while the run computes, wherever it does and whoever else sleeps on the clock. It went on after 50 ms, or at once where a device
        /// slept, so a run that took a second for a frame's stars on a busy machine was minutes late by the clock, and each time another test met a night that nobody
        /// had planned.
        /// </summary>
        /// <remarks>
        /// The clock is read on the thread that computes, as it begins and as it ends. Before it begins, while one thread hands the work to another that the machine has yet to schedule, none is at work and the clock goes on: on a
        /// full machine of CI four steps fell into that. One step may fall into the work itself: the one that the pump had decided on as it began.
        /// </remarks>
        /// <param name="place">Where the run computes.</param>
        [Theory(Timeout = 60_000)]
        [InlineData(WorkPlace.ItsOwnThread)]
        [InlineData(WorkPlace.AParallelLoop)]
        [InlineData(WorkPlace.ATaskOfThePool)]
        [InlineData(WorkPlace.AThreadOfItsOwn)]
        public async Task TheClockStandsStillWhileTheRunComputes(WorkPlace place)
        {
            var ct = TestContext.Current.CancellationToken;
            using var over = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var time = new FakeTimeProviderWrapper { ExternalTimePump = true };
            var second = TimeSpan.FromSeconds(1);
            // A guider that looks at its camera each second: with it the pump always has a sleeper to go by.
            var device = Task.Run(async () =>
            {
                while (!over.IsCancellationRequested)
                {
                    await time.SleepAsync(second, CancellationToken.None);
                }
            }, CancellationToken.None);
            var passed = new ConcurrentQueue<TimeSpan>();
            var run = Task.Run(async () =>
            {
                // On a full machine the pump can sleep through a frame's work as well: some more, until it has met the run at work once.
                for (var frame = 0; frame < 4 || (time.WaitsForTheRun == 0 && frame < 40); frame++)
                {
                    await time.SleepAsync(TimeSpan.FromSeconds(30), ct);
                    await ComputeAsync(place, () =>
                    {
                        var began = time.GetUtcNow();
                        Compute();
                        passed.Enqueue(time.GetUtcNow() - began);
                    }, ct);
                }
            }, ct);

            await time.PumpUntilCompletedAsync(run, TimeSpan.FromHours(1), coarsestStep: second, cancellationToken: ct);
            await run;
            await over.CancelAsync();
            await time.PumpUntilCompletedAsync(device, TimeSpan.FromMinutes(1), cancellationToken: ct);

            passed.Count.ShouldBeGreaterThanOrEqualTo(4);
            passed.Max().ShouldBeLessThanOrEqualTo(second);
            time.WaitsForTheRun.ShouldBeGreaterThan(0, "premise: the pump found the run at work");
        }

        /// <summary>A run that holds a thread while it waits for the clock is no run at work: the clock goes on, or neither would.</summary>
        [Fact(Timeout = 60_000)]
        public async Task ARunThatHoldsAThreadWhileItWaitsForTheClockGetsIt()
        {
            var ct = TestContext.Current.CancellationToken;
            var time = new FakeTimeProviderWrapper { ExternalTimePump = true };
            var run = Task.Run(() =>
            {
                using var rang = new ManualResetEventSlim();
                using var alarm = time.System.CreateTimer(_ => rang.Set(), null, TimeSpan.FromMinutes(1), Timeout.InfiniteTimeSpan);
                rang.Wait(ct);
            }, ct);

            var pumped = await time.PumpUntilCompletedAsync(run, TimeSpan.FromHours(1), cancellationToken: ct);
            await run;

            pumped.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMinutes(1));
            // Held for a moment, in case it is its own work that it waits for, and then no more: not once for every step.
            time.WaitsForTheRun.ShouldBeLessThanOrEqualTo(5);
        }

        /// <summary>
        /// A thread of the run that waits is at work too, for a while. A parallel loop's own thread waits for the last of its parts, and once that has ended, for a
        /// processor: on a busy machine that took 60 ms, in which no thread was seen at work, and the clock went on by minutes. Here the work it waits for is out of sight.
        /// </summary>
        [Fact(Timeout = 60_000)]
        public async Task TheClockStandsStillWhileAThreadOfTheRunWaitsForItsWork()
        {
            var ct = TestContext.Current.CancellationToken;
            using var over = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // A pool that is full takes the work up when it can: how long a waiting thread counts must not end before that.
            var time = new FakeTimeProviderWrapper { ExternalTimePump = true, WaitingThreadBound = TimeSpan.FromSeconds(20) };
            var second = TimeSpan.FromSeconds(1);
            var device = Task.Run(async () =>
            {
                while (!over.IsCancellationRequested)
                {
                    await time.SleepAsync(second, CancellationToken.None);
                }
            }, CancellationToken.None);
            var run = Task.Run(async () =>
            {
                await time.SleepAsync(TimeSpan.FromSeconds(30), ct);
                var began = time.GetUtcNow();
                using var done = new ManualResetEventSlim();
                ThreadPool.UnsafeQueueUserWorkItem(_ =>
                {
                    Compute();
                    done.Set();
                }, null);
                done.Wait(ct);
                return time.GetUtcNow() - began;
            }, ct);

            await time.PumpUntilCompletedAsync(run, TimeSpan.FromHours(1), coarsestStep: second, cancellationToken: ct);
            var passed = await run;
            await over.CancelAsync();
            await time.PumpUntilCompletedAsync(device, TimeSpan.FromMinutes(1), cancellationToken: ct);

            passed.ShouldBeLessThanOrEqualTo(second);
        }

        /// <summary>A thread that never comes back ends the test with what it was waiting for, not with the test's own time limit.</summary>
        [Fact(Timeout = 60_000)]
        public async Task ARunThatIsAtWorkForGoodFailsTheTestAndSaysSo()
        {
            var ct = TestContext.Current.CancellationToken;
            var time = new FakeTimeProviderWrapper { ExternalTimePump = true, RunAtWorkBound = WorkTakes / 4 };
            // It computes until the test has its answer, however late the pump comes to look on a full machine.
            var isAnswered = new StrongBox<bool>();
            var run = Task.Run(() => ComputeWhile(() => !Volatile.Read(ref isAnswered.Value) && !ct.IsCancellationRequested), ct);
            try
            {
                var stuck = await Should.ThrowAsync<TimeoutException>(() => time.PumpUntilCompletedAsync(run, TimeSpan.FromHours(1), cancellationToken: ct));

                stuck.Message.ShouldContain("at work for the run");
            }
            finally
            {
                Volatile.Write(ref isAnswered.Value, true);
            }
            await run;
        }

        /// <summary>The switch set in an <c>async</c> helper does nothing for the test that called it, so the pump would go by the sleepers alone again: it refuses.</summary>
        [Fact(Timeout = 60_000)]
        public async Task APumpThatCannotSeeTheRunRefuses()
        {
            var ct = TestContext.Current.CancellationToken;
            var time = await MadeByAHelperAsync();
            var run = Task.Run(async () => await time.SleepAsync(TimeSpan.FromMinutes(1), ct), ct);

            var refused = await Should.ThrowAsync<InvalidOperationException>(() => time.PumpUntilCompletedAsync(run, TimeSpan.FromHours(1), cancellationToken: ct));

            refused.Message.ShouldContain("before the run is started");
            time.ExternalTimePump = true;
            await time.PumpUntilCompletedAsync(run, TimeSpan.FromHours(1), cancellationToken: ct);
            await run;

            static async Task<FakeTimeProviderWrapper> MadeByAHelperAsync()
            {
                await Task.Yield();
                return new FakeTimeProviderWrapper { ExternalTimePump = true };
            }
        }

        private static Task TickingLoopAsync(FakeTimeProviderWrapper time, StrongBox<long> observed, CancellationToken ct)
        {
            return Task.Run(async () =>
            {
                using var ticker = new PeriodicTimer(Tick, time.System);
                while (Interlocked.Read(ref observed.Value) < LoopTicks)
                {
                    await ticker.WaitForNextTickAsync(ct);
                    Interlocked.Increment(ref observed.Value);
                }
            }, CancellationToken.None);
        }

        /// <summary>
        /// The failure this whole change is about, pinned rather than described. Nothing is wrong with
        /// the loop -- it ticks every time it is given one -- yet the pump gives up, because with no
        /// probe the cap is charged for every advance including the ones the loop never saw.
        /// </summary>
        [Fact(Timeout = 60_000)]
        public async Task WithNoProgressProbeTheBudgetBoundsTheRunAndAHealthyLoopTripsIt()
        {
            var ct = TestContext.Current.CancellationToken;
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 6, 15, 22, 0, 0, TimeSpan.Zero))
            {
                ExternalTimePump = true
            };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var parked = ParkedDeviceAsync(time, cts.Token);
            var observed = new StrongBox<long>(0);
            var loop = TickingLoopAsync(time, observed, cts.Token);

            var thrown = await Should.ThrowAsync<TimeoutException>(
                () => time.PumpUntilCompletedAsync(loop, Budget, cancellationToken: ct));

            thrown.Message.ShouldContain("measured the RUN");
            loop.IsCompleted.ShouldBeFalse("the loop is healthy and still ticking; the CAP is what ran out");
            Interlocked.Read(ref observed.Value).ShouldBeGreaterThan(0, "it was never stuck -- it was making progress the whole time");

            await cts.CancelAsync();
            await parked;
        }

        /// <summary>
        /// A re-park wait ends on the loop's park, not at its bound. The bound is 3 s and the loop sleeps five times. A wait
        /// that is woken by its bound timer instead of a signal still returns true (the timer's look finds the loop parked),
        /// so it passes any test that looks at the result alone; it is counted in
        /// <see cref="FakeTimeProviderWrapper.ReParkBoundWakes"/>, which must be 0. Each re-park is held until the gate
        /// that <c>onIteration</c> releases right before the pump's re-park wait (the pump is normally asleep in it by
        /// then, though a gate is released early when iterations run ahead), so only a park signal ends that wait; the
        /// last wait ends on the loop's end, which <c>ends</c> signals (#2081).
        /// </summary>
        [Fact(Timeout = 60_000)]
        public async Task AReParkWaitEndsOnTheParkNotAtItsBound()
        {
            var ct = TestContext.Current.CancellationToken;
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 6, 15, 22, 0, 0, TimeSpan.Zero))
            {
                ExternalTimePump = true
            };
            var bound = TimeSpan.FromSeconds(3);
            const int Sleeps = 5;
            var sleeps = 0L;
            var pumpAtReParkWait = Enumerable.Range(0, Sleeps)
                .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                .ToArray();
            var loop = Task.Run(async () =>
            {
                for (var i = 0; i < Sleeps; i++)
                {
                    await time.SleepAsync(TimeSpan.FromSeconds(1), ct);
                    Interlocked.Increment(ref sleeps);
                    // Re-parks (or ends) only after onIteration released this gate, right before the pump's re-park wait:
                    // the loop's pool hop lags the pump's synchronous run into taking the change, so the pump is normally
                    // asleep when the park happens.
                    await pumpAtReParkWait[i].Task.WaitAsync(ct);
                }
            }, CancellationToken.None);

            await time.PumpUntilAsync(
                () => Interlocked.Read(ref sleeps) >= Sleeps,
                TimeSpan.FromHours(1),
                onIteration: iteration =>
                {
                    // An advance that released nothing (the loop slow to its first park) puts iterations one ahead of the
                    // sleeps: release every gate up to this one, capped at the last (TrySetResult is idempotent). Such a
                    // step only lets one re-park come early, and never fails the test.
                    for (var i = 0; i < Math.Min(iteration, Sleeps); i++)
                    {
                        pumpAtReParkWait[i].TrySetResult();
                    }
                    return ValueTask.CompletedTask;
                },
                progress: () => Interlocked.Read(ref sleeps),
                cancellationToken: ct,
                settleBound: bound,
                ends: loop);
            await loop;

            // Counted, never timed: a wait that missed its signal sleeps to its bound timer, and that wake is counted. It is
            // not a run-out: the timer's look finds the loop parked and holds.
            time.ReParkBoundWakes.ShouldBe(0, "every re-park wait ends on the loop's park, none on its bound timer");
            time.ReParkWaitsRunOut.ShouldBe(0, "the loop parks again within moments, so no re-park wait may run to its bound");
        }

        /// <summary>
        /// An <c>ends</c> task that has already ended is not waited on again: with a condition that stays false, a wait that
        /// kept waiting on the done task would return at once on every pass and spin to its bound (#2081). The waits are counted
        /// instead of timed: a sleeping wait needs about two passes (the timer, then the bound check), a spinning one over a
        /// thousand.
        /// <para>
        /// The wait that has to sleep is the re-park wait, on a 5 ms bound: two sleeps are parked, the first advance releases the
        /// short one and nothing parks again, so the count stays below what it was before the advance until the bound. The long
        /// sleep keeps the pacing wait satisfied, so no wait here sleeps to the pump's 50 ms pacing bound, which an earlier form
        /// of this test paid twice: about 100 ms of real time, against 10 to 15 ms for the whole test now.
        /// </para>
        /// </summary>
        [Fact(Timeout = 60_000)]
        public async Task AnEndsThatHasEndedIsNotSpunOn()
        {
            var ct = TestContext.Current.CancellationToken;
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 6, 15, 22, 0, 0, TimeSpan.Zero))
            {
                ExternalTimePump = true
            };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // Both park before SleepAsync first awaits, so both are counted before the pump starts.
            var released = time.SleepAsync(TimeSpan.FromSeconds(1), ct).AsTask();
            var held = time.SleepAsync(TimeSpan.FromDays(1), cts.Token).AsTask();
            time.WaiterCount.ShouldBe(2);
            var iterations = 0;

            try
            {
                await time.PumpUntilAsync(
                    () => Volatile.Read(ref iterations) >= 2,
                    TimeSpan.FromHours(1),
                    onIteration: async iteration =>
                    {
                        Volatile.Write(ref iterations, iteration);
                        if (iteration == 1)
                        {
                            // The pump awaits this before its re-park wait, and the short sleep completes only after it left its
                            // park and decremented the count: the re-park wait starts at 1 whatever the pool is doing, so the
                            // run-out count below needs no timing.
                            await released.WaitAsync(ct);
                        }
                    },
                    cancellationToken: ct,
                    settleBound: TimeSpan.FromMilliseconds(5),
                    ends: Task.CompletedTask);
                await released;

                time.ReParkWaitsRunOut.ShouldBe(1, "the first advance's re-park wait sleeps to its bound with its loop ended: the case under test");
                time.WaitUntilPasses.ShouldBeLessThanOrEqualTo(time.WaitUntilCalls * 3,
                    "a wait whose loop has ended sleeps on its change and its timer; passes far above the waits are a spin");
            }
            finally
            {
                // A failed assertion must not leave the day-long park polling for the rest of the process.
                await cts.CancelAsync();
                try
                {
                    await held;
                }
                catch (OperationCanceledException)
                {
                    // The test is over; this is the only way out of a day-long park.
                }
            }
        }

        /// <summary>
        /// No dwell after an advance that released a sleep which then parked again: the pump has seen the loop reach its next
        /// wait, which is all the dwell stands in for. A loop that sleeps a second at a time, five times, is released by five
        /// advances, and each goes without the dwell (the last sleep ends the loop instead of parking, which the pump's
        /// condition sees). An advance that released nothing, while the loop was still on its way to its first park, keeps
        /// it. Counted, never timed: on a loaded Windows runner each 1 ms dwell cost about 8 ms, 50 s of the 90 s that
        /// <c>GivenHighMinAltitudeWhenTargetDropsBelowThenImagingStopsEarly</c> took in a whole suite.
        /// </summary>
        [Fact(Timeout = 60_000)]
        public async Task AnAdvanceWhoseSleepParksAgainSleepsNoDwell()
        {
            var ct = TestContext.Current.CancellationToken;
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 6, 15, 22, 0, 0, TimeSpan.Zero))
            {
                ExternalTimePump = true
            };
            const int Sleeps = 5;
            var sleeps = 0L;
            var loop = Task.Run(async () =>
            {
                for (var i = 0; i < Sleeps; i++)
                {
                    await time.SleepAsync(TimeSpan.FromSeconds(1), ct);
                    Interlocked.Increment(ref sleeps);
                }
            }, CancellationToken.None);
            var advances = 0;

            await time.PumpUntilAsync(
                () => Interlocked.Read(ref sleeps) >= Sleeps,
                TimeSpan.FromHours(1),
                onIteration: iteration =>
                {
                    advances = iteration;
                    return ValueTask.CompletedTask;
                },
                progress: () => Interlocked.Read(ref sleeps),
                cancellationToken: ct,
                // Far above any re-park on a loaded runner: a re-park wait that ran out keeps its dwell, and this test is not about that.
                settleBound: TimeSpan.FromSeconds(10),
                ends: loop);
            await loop;

            time.DwellsSkipped.ShouldBe(Sleeps, "each advance that released the loop's sleep saw it park again (or end), so none of them dwells");
            (time.DwellsTaken + time.DwellsSkipped).ShouldBe(advances, "every advance either dwells or goes without");
        }

        /// <summary>
        /// A loop that has gone half its budget without progress gets its dwells back, though its sleep parks again on every
        /// advance: that sleep can be a poll for work the clock cannot see, ending in real time on a thread of its own, and the
        /// pump must give it real time before it calls a stall. <c>DALCameraSdkGateTests</c>' reset polls every 20 ms of fake
        /// time for a vendor call to come back, and with no dwell at all its whole 10 s budget went by in 8 ms. Here a poll
        /// that never sees its work done runs the budget out: 100 advances of the 100 ms finest step, and the last 50, at least,
        /// dwell. Counted, never timed.
        /// </summary>
        [Fact(Timeout = 60_000)]
        public async Task AStalledLoopDwellsForTheSecondHalfOfItsBudget()
        {
            var ct = TestContext.Current.CancellationToken;
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 6, 15, 22, 0, 0, TimeSpan.Zero))
            {
                ExternalTimePump = true
            };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            async Task PollAsync()
            {
                try
                {
                    while (true)
                    {
                        await time.SleepAsync(TimeSpan.FromMilliseconds(20), cts.Token);
                    }
                }
                catch (OperationCanceledException)
                {
                    // The test is over; the work this poll waits for never comes.
                }
            }
            // Parked before the first await returns, so the first step is the poll's and every step is the 100 ms finest one.
            var poll = PollAsync();
            time.WaiterCount.ShouldBe(1);
            var advances = 0;

            try
            {
                await Should.ThrowAsync<TimeoutException>(() => time.PumpUntilAsync(
                    () => false,
                    TimeSpan.FromSeconds(10),
                    onIteration: iteration =>
                    {
                        advances = iteration;
                        return ValueTask.CompletedTask;
                    },
                    progress: static () => 0,
                    cancellationToken: ct,
                    // Far above any re-park on a loaded runner: a re-park wait that ran out dwells anyway, and would count here.
                    settleBound: TimeSpan.FromSeconds(10)));

                advances.ShouldBe(100, "10 s of budget at the 100 ms finest step");
                time.DwellsTaken.ShouldBeGreaterThanOrEqualTo(advances / 2,
                    "the second half of a stalled loop's budget dwells, so work off the clock has real time before the pump calls the stall");
                (time.DwellsTaken + time.DwellsSkipped).ShouldBe(advances);
                time.StalledDwells.ShouldBeGreaterThanOrEqualTo(advances / 2 - 1,
                    "every dwell of the second half is the longer stalled dwell, not the minimum");
            }
            finally
            {
                await cts.CancelAsync();
                await poll;
            }
        }

        /// <summary>
        /// A timer that fires in the same advance does not keep the dwell when the advance also released a sleep that parked
        /// again, one-shot or periodic: what the timer woke gets the pool's turn at the top of the next pass. A loop sleeps a
        /// second twice, and a timer is due at the first second, so the first advance does both; the second only ends the loop.
        /// Neither dwells. Keeping the dwell after a step that fired a timer was tried in review and measured on CI: on Windows
        /// it took the high-altitude session test from 6.0 s to 23.1 s (one-shot timers only) and 28.1 s (every fire), with no
        /// failure it prevented. Counted, never timed.
        /// </summary>
        [Theory(Timeout = 60_000)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnAdvanceThatFiresATimerAndReleasesASleepThatParksAgainSkipsItsDwell(bool periodic)
        {
            var ct = TestContext.Current.CancellationToken;
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 6, 15, 22, 0, 0, TimeSpan.Zero))
            {
                ExternalTimePump = true
            };
            var sleeps = 0L;
            async Task LoopAsync()
            {
                for (var i = 0; i < 2; i++)
                {
                    await time.SleepAsync(TimeSpan.FromSeconds(1), ct);
                    Interlocked.Increment(ref sleeps);
                }
            }
            // Parked before the first await returns, so the first step lands on the second at which both are due.
            var loop = LoopAsync();
            time.WaiterCount.ShouldBe(1);
            var fired = 0;
            using var timer = time.System.CreateTimer(_ => Interlocked.Increment(ref fired), null, TimeSpan.FromSeconds(1),
                periodic ? TimeSpan.FromSeconds(1) : Timeout.InfiniteTimeSpan);

            await time.PumpUntilAsync(
                () => Interlocked.Read(ref sleeps) >= 2,
                TimeSpan.FromHours(1),
                progress: () => Interlocked.Read(ref sleeps),
                cancellationToken: ct,
                settleBound: TimeSpan.FromSeconds(10),
                ends: loop);
            await loop;

            Volatile.Read(ref fired).ShouldBeGreaterThan(0, "the first advance fired the timer, so the step under test is a mixed one");
            time.DwellsTaken.ShouldBe(0, "a timer fired beside a sleep that parked again keeps no dwell");
            time.DwellsSkipped.ShouldBe(2);
        }

        /// <summary>
        /// The dwell stays after an advance that released no sleep: only timers fired, and nothing the pump can see says the
        /// work they woke has reached its next wait. That is the case the dwell is for
        /// (<see cref="WithAProgressProbeTheSameLoopIsAllowedToFinish"/> fails without it). A day-long park keeps the pacing wait
        /// satisfied, as a session's devices do, and is never released.
        /// </summary>
        [Fact(Timeout = 60_000)]
        public async Task AnAdvanceThatReleasedNoSleepKeepsItsDwell()
        {
            var ct = TestContext.Current.CancellationToken;
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 6, 15, 22, 0, 0, TimeSpan.Zero))
            {
                ExternalTimePump = true
            };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var parked = ParkedDeviceAsync(time, cts.Token);
            var fired = 0;
            using var timer = time.System.CreateTimer(_ => Interlocked.Increment(ref fired), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            var advances = 0;

            try
            {
                await time.PumpUntilAsync(
                    () => Volatile.Read(ref fired) >= 3,
                    TimeSpan.FromHours(1),
                    onIteration: iteration =>
                    {
                        advances = iteration;
                        return ValueTask.CompletedTask;
                    },
                    coarsestStep: TimeSpan.FromSeconds(1),
                    cancellationToken: ct);

                advances.ShouldBeGreaterThan(0);
                time.DwellsSkipped.ShouldBe(0, "no advance released a sleep, so every one dwells");
                time.DwellsTaken.ShouldBe(advances);
            }
            finally
            {
                await cts.CancelAsync();
                await parked;
            }
        }

        /// <summary>
        /// The same loop, the same budget, the same runner -- only now the pump can see it moving, so
        /// the budget resets on progress and the loop is allowed to finish. Fake time spent will
        /// exceed <see cref="Budget"/> several times over, which is the point.
        /// </summary>
        [Fact(Timeout = 60_000)]
        public async Task WithAProgressProbeTheSameLoopIsAllowedToFinish()
        {
            var ct = TestContext.Current.CancellationToken;
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 6, 15, 22, 0, 0, TimeSpan.Zero))
            {
                ExternalTimePump = true
            };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var parked = ParkedDeviceAsync(time, cts.Token);
            var observed = new StrongBox<long>(0);
            var loop = TickingLoopAsync(time, observed, cts.Token);

            var pumped = await time.PumpUntilCompletedAsync(
                loop, Budget,
                progress: () => Interlocked.Read(ref observed.Value),
                cancellationToken: ct);

            loop.IsCompleted.ShouldBeTrue("a loop that keeps progressing must never trip a stall budget");
            await loop;
            Interlocked.Read(ref observed.Value).ShouldBe(LoopTicks);
            pumped.ShouldBeGreaterThan(Budget, "the run legitimately costs more fake time than the budget, which now bounds a STALL");

            await cts.CancelAsync();
            await parked;
        }

        /// <summary>
        /// The one thing the cap was ever meant to catch, kept catchable: a loop that is parked and
        /// going nowhere. Without this the change would have traded a false red for a missed one.
        /// </summary>
        [Fact(Timeout = 60_000)]
        public async Task ALoopThatHasGenuinelyStoppedStillTripsTheBudget()
        {
            var ct = TestContext.Current.CancellationToken;
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 6, 15, 22, 0, 0, TimeSpan.Zero))
            {
                ExternalTimePump = true
            };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var parked = ParkedDeviceAsync(time, cts.Token);
            var wedged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var loop = wedged.Task;

            var thrown = await Should.ThrowAsync<TimeoutException>(
                () => time.PumpUntilCompletedAsync(
                    loop, Budget,
                    progress: () => 0L,
                    cancellationToken: ct));

            thrown.Message.ShouldContain("a stall, not a starved runner");
            loop.IsCompleted.ShouldBeFalse();

            wedged.SetResult();
            await cts.CancelAsync();
            await parked;
        }

        /// <summary>
        /// #1414: one advance that reaches several parked sleeps releases them earliest target first, and for one target
        /// in the order they parked. It used to follow a <see cref="ConcurrentDictionary{TKey, TValue}"/>'s enumeration,
        /// which is no order at all. This is the order of RELEASE: the sleeps still resume on the pool, at once.
        /// </summary>
        [Fact(Timeout = 30_000)]
        public async Task OneAdvancesParksAreReleasedByTargetAndThenInTheOrderTheyParked()
        {
            var ct = TestContext.Current.CancellationToken;
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 6, 15, 22, 0, 0, TimeSpan.Zero))
            {
                ExternalTimePump = true
            };
            var start = time.GetUtcNow();
            // A sleep registers its park before its first await, so these are parks 1 to 6, in this order.
            int[] seconds = [5, 1, 3, 1, 4, 3];
            var sleeps = seconds.Select(s => time.SleepAsync(TimeSpan.FromSeconds(s), ct).AsTask()).ToArray();
            time.WaiterCount.ShouldBe(seconds.Length, "premise: every sleep is parked");

            time.ParksAnAdvanceToWouldRelease(start + TimeSpan.FromSeconds(6)).ShouldBe([2L, 4L, 3L, 6L, 5L, 1L]);
            time.ParksAnAdvanceToWouldRelease(start + TimeSpan.FromSeconds(3)).ShouldBe([2L, 4L, 3L, 6L], "a park the advance does not reach stays");
            time.ParksAnAdvanceToWouldRelease(start).ShouldBeEmpty();

            time.Advance(TimeSpan.FromSeconds(6));
            await Task.WhenAll(sleeps);
        }

        /// <summary>
        /// What #1122 is for: the pump steps to the next instant anything waits for, so a 100 ms poll wakes at its
        /// own target, not at the end of a step some test chose. A coarse timer and a day-long park sit beside it,
        /// standing in for the imaging loop's tick and a parked device; neither may pull the step past the sleep.
        /// </summary>
        [Fact(Timeout = 60_000)]
        public async Task ASleepUnderThePumpWakesAtItsOwnTarget()
        {
            var ct = TestContext.Current.CancellationToken;
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 6, 15, 22, 0, 0, TimeSpan.Zero))
            {
                ExternalTimePump = true
            };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var start = time.GetUtcNow();
            var sleeper = Task.Run(async () =>
            {
                await time.SleepAsync(TimeSpan.FromMilliseconds(100), ct);
                return time.GetUtcNow();
            }, CancellationToken.None);

            // Nothing moves the clock until the pump runs, so the sleep's target is fixed once it is parked.
            await time.WaitForFirstWaiterAsync(sleeper, ct);
            var parked = ParkedDeviceAsync(time, cts.Token);
            using var coarseTick = time.System.CreateTimer(static _ => { }, null, Tick, Tick);

            // Read on the pump's own thread, right after each advance: what the clock was stepped to. The sleeper's own
            // read of the clock comes after it has left its park, which a later step may already have overtaken.
            var steppedTo = new ConcurrentQueue<DateTimeOffset>();
            await time.PumpUntilCompletedAsync(sleeper,
                Budget,
                onIteration: _ =>
                {
                    steppedTo.Enqueue(time.GetUtcNow());
                    return ValueTask.CompletedTask;
                },
                cancellationToken: ct);

            steppedTo.ShouldNotBeEmpty();
            steppedTo.First().ShouldBe(start + TimeSpan.FromMilliseconds(100),
                "the first advance goes to the sleep's target, not to the 5 s tick beside it");
            (await sleeper).ShouldBeGreaterThanOrEqualTo(start + TimeSpan.FromMilliseconds(100));

            await cts.CancelAsync();
            await parked;
        }

        /// <summary>
        /// A one-shot timer is an EVENT (a fake camera's exposure ending is one), and the pump steps to it: read inside
        /// the callback, which runs inside the advance, the clock says exactly when it fired. Each fire re-arms it 7 s
        /// on, longer than the coarsest step, so the pump also takes a capped step between events and must still land
        /// on every one.
        /// </summary>
        [Fact(Timeout = 60_000)]
        public async Task AOneShotTimerOnTheClockFiresAtItsOwnDueTime()
        {
            var ct = TestContext.Current.CancellationToken;
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 6, 15, 22, 0, 0, TimeSpan.Zero))
            {
                ExternalTimePump = true
            };
            var interval = TimeSpan.FromSeconds(7);
            var start = time.GetUtcNow();
            var fired = new ConcurrentQueue<DateTimeOffset>();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ITimer? timer = null;
            timer = time.System.CreateTimer(_ =>
            {
                fired.Enqueue(time.GetUtcNow());
                if (fired.Count == 5)
                {
                    done.TrySetResult();
                }
                else
                {
                    timer?.Change(interval, Timeout.InfiniteTimeSpan);
                }
            }, null, interval, Timeout.InfiniteTimeSpan);

            await time.PumpUntilCompletedAsync(done.Task, Budget, cancellationToken: ct);
            timer.Dispose();

            fired.ShouldBe([.. Enumerable.Range(1, 5).Select(k => start + interval * k)]);
        }

        /// <summary>
        /// The two bounds, each pinned: a waiter due sooner than the finest step is stepped to by the finest step, one
        /// due later than the coarsest by the coarsest, and with nothing due at all the step is the coarsest. A
        /// periodic timer is a poll and never sets the step, however soon it is due: the fake mount's axis timer runs
        /// every 100 ms all night, and stepping to it is what made a whole run cost tens of thousands of advances.
        /// </summary>
        [Fact(Timeout = 60_000)]
        public async Task TheStepIsTheNextDueTimeHeldBetweenTheFinestAndTheCoarsest()
        {
            var ct = TestContext.Current.CancellationToken;
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 6, 15, 22, 0, 0, TimeSpan.Zero))
            {
                ExternalTimePump = true
            };
            var finest = TimeSpan.FromMilliseconds(10);
            var coarsest = TimeSpan.FromSeconds(5);

            time.NextStep(finest, coarsest).ShouldBe(coarsest, "nothing is due");

            using (time.CreateTimer(static _ => { }, null, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100)))
            {
                time.NextStep(finest, coarsest).ShouldBe(coarsest, "a periodic timer is a poll, coalesced within the coarsest step");
            }

            using (time.System.CreateTimer(static _ => { }, null, TimeSpan.FromMinutes(2), Timeout.InfiniteTimeSpan))
            {
                time.NextStep(finest, coarsest).ShouldBe(coarsest, "a timer two minutes out is stepped toward by the coarsest");
            }

            using (time.System.CreateTimer(static _ => { }, null, TimeSpan.FromMilliseconds(700), Timeout.InfiniteTimeSpan))
            {
                time.NextStep(finest, coarsest).ShouldBe(TimeSpan.FromMilliseconds(700), "a timer within the bounds is stepped to exactly");
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var sleeper = Task.Run(async () =>
            {
                try
                {
                    await time.SleepAsync(TimeSpan.FromMilliseconds(3), cts.Token);
                }
                catch (OperationCanceledException)
                {
                    // Cancelled below once the step has been read.
                }
            }, CancellationToken.None);
            await time.WaitForFirstWaiterAsync(sleeper, ct);

            time.NextStep(finest, coarsest).ShouldBe(finest, "a sleep due in 3 ms is stepped to by the finest step");

            await cts.CancelAsync();
            await sleeper;
        }

        /// <summary>
        /// #2194: an Advance that lands between a timer's record and its inner timer must not leave the record showing a
        /// due time the inner timer does not have. The seam advances the clock there, deterministically.
        /// </summary>
        [Fact(Timeout = 30_000)]
        public void AnAdvanceBetweenTheRecordAndTheInnerTimerLeavesThemAgreeing()
        {
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var due = TimeSpan.FromSeconds(10);
            var fired = 0;
            var advancedInGap = false;
            time.BetweenRecordAndInnerTimer = () =>
            {
                if (!advancedInGap)
                {
                    advancedInGap = true;
                    time.Advance(TimeSpan.FromSeconds(6));
                }
            };

            using var timer = time.CreateTimer(_ => fired++, null, due, Timeout.InfiniteTimeSpan);

            advancedInGap.ShouldBeTrue();
            fired.ShouldBe(0);

            // The inner timer is armed from the clock as it now is (6 s on), so the record must say so: due after 5 s from now.
            time.HasTimerDueAfter(TimeSpan.FromSeconds(5)).ShouldBeTrue();

            time.Advance(TimeSpan.FromSeconds(4));
            fired.ShouldBe(0);
            time.Advance(due - TimeSpan.FromSeconds(4));
            fired.ShouldBe(1);
            time.HasTimerDueAfter(TimeSpan.Zero).ShouldBeFalse();
        }

        /// <summary>
        /// #2197: <c>ITimer.Change</c> answers false for a disposed timer, as the contract says, and does not put it
        /// back in the record. It used to answer true whatever the inner timer said.
        /// </summary>
        [Fact(Timeout = 30_000)]
        public void AChangeOnADisposedTimerAnswersFalseAndRecordsNothing()
        {
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var fired = 0;
            var timer = time.CreateTimer(_ => fired++, null, TimeSpan.FromSeconds(10), Timeout.InfiniteTimeSpan);
            timer.Change(TimeSpan.FromSeconds(20), Timeout.InfiniteTimeSpan).ShouldBeTrue("a live timer takes the change");
            time.HasTimerDueAfter(TimeSpan.FromSeconds(15)).ShouldBeTrue();

            timer.Dispose();

            timer.Change(TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan).ShouldBeFalse();
            time.HasTimerDueAfter(TimeSpan.Zero).ShouldBeFalse("a disposed timer is not recorded again");
            time.Advance(TimeSpan.FromSeconds(30));
            fired.ShouldBe(0);
        }

        /// <summary>
        /// #2197: a wait that began before its timer exists finishes once the timer is made. What this pins is that the
        /// wake is WIRED: the wait sleeps on the wrapper's change signal, so a timer made without signalling it would
        /// leave this test hanging to its timeout. It does not tell a woken wait from one that looked again every
        /// millisecond, as the wait used to: both finish within a millisecond of the timer, and nothing here has a
        /// clock to tell them apart with (pilot's review of #2307).
        /// </summary>
        [Fact(Timeout = 30_000)]
        public async Task AWaitForATimerIsWokenWhenTheTimerIsMade()
        {
            var ct = TestContext.Current.CancellationToken;
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

            var wait = time.WaitForTimerDueAfterAsync(TimeSpan.FromSeconds(5), ct, "the deadline under test");
            wait.IsCompleted.ShouldBeFalse("no timer exists yet, so a wait that is done already answered without looking");

            // A timer that is not the one waited for wakes the wait and must not finish it. That is not asserted: the
            // wait's continuation runs on another thread, so "still not done" read here would hold either way.
            using var near = time.CreateTimer(static _ => { }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);

            using var far = time.CreateTimer(static _ => { }, null, TimeSpan.FromSeconds(10), Timeout.InfiniteTimeSpan);
            await wait;
        }

        /// <summary>
        /// #2197: the same for a wait on a timer due inside a window, where an ADVANCE is what brings the timer into
        /// the window: nothing is made or changed, only now moves. As above, it pins that an advance wakes the wait (a
        /// missed wake hangs to the timeout), not that the wait does not poll.
        /// </summary>
        [Fact(Timeout = 30_000)]
        public async Task AWaitForATimerInsideAWindowIsWokenWhenAnAdvanceBringsItIn()
        {
            var ct = TestContext.Current.CancellationToken;
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            using var timer = time.CreateTimer(static _ => { }, null, TimeSpan.FromSeconds(100), Timeout.InfiniteTimeSpan);

            var wait = time.WaitForTimerDueWithinAsync(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20), ct, "the deadline under test");
            wait.IsCompleted.ShouldBeFalse("the timer is 100 s out, past the window");

            time.Advance(TimeSpan.FromSeconds(85));

            await wait;
        }

        /// <summary>The same window in <c>ITimer.Change</c>: the record and the inner timer are re-armed from one clock reading.</summary>
        [Fact(Timeout = 30_000)]
        public void AnAdvanceBetweenTheRecordAndTheInnerChangeLeavesThemAgreeing()
        {
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var due = TimeSpan.FromSeconds(10);
            var fired = 0;
            using var timer = time.CreateTimer(_ => fired++, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            var advancedInGap = false;
            time.BetweenRecordAndInnerTimer = () =>
            {
                if (!advancedInGap)
                {
                    advancedInGap = true;
                    time.Advance(TimeSpan.FromSeconds(6));
                }
            };

            timer.Change(due, Timeout.InfiniteTimeSpan);

            advancedInGap.ShouldBeTrue();
            fired.ShouldBe(0);
            time.HasTimerDueAfter(TimeSpan.FromSeconds(5)).ShouldBeTrue();
            time.Advance(due);
            fired.ShouldBe(1);
        }

        /// <summary>
        /// #2194, the Change path: an Advance in the gap that reaches the whole due time must not find the record showing a
        /// due time the inner timer does not have yet (the inner timer is still dormant, so that advance fires nothing and
        /// a waiter who took it would then wait for a timer a whole delay later). The record is hidden until armed.
        /// </summary>
        [Fact(Timeout = 30_000)]
        public void AChangeShowsNoDueTimeBeforeItsInnerTimerHasIt()
        {
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var due = TimeSpan.FromSeconds(10);
            var fired = 0;
            using var timer = time.CreateTimer(_ => fired++, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            var shownInGap = true;
            var advancedInGap = false;
            time.BetweenRecordAndInnerTimer = () =>
            {
                if (!advancedInGap)
                {
                    advancedInGap = true;
                    time.Advance(due);
                    // Due at (or after) a second before now would include a due time equal to now, which the record must not show.
                    shownInGap = time.HasTimerDueAfter(TimeSpan.FromSeconds(-1));
                }
            };

            timer.Change(due, Timeout.InfiniteTimeSpan);

            advancedInGap.ShouldBeTrue();
            shownInGap.ShouldBeFalse("the record showed a due time the inner timer did not hold");
            fired.ShouldBe(0, "the gap advance reached a dormant inner timer");
            time.HasTimerDueAfter(TimeSpan.FromSeconds(5)).ShouldBeTrue("re-armed from the clock as it now is");
            time.Advance(due);
            fired.ShouldBe(1);
        }

        /// <summary>
        /// A timer disposed while it is being armed stays disposed: the arming answers false, and the timer neither fires
        /// nor shows a due time. The seam disposes it there, deterministically.
        /// </summary>
        [Fact(Timeout = 30_000)]
        public void ATimerDisposedWhileItIsArmedNeverFires()
        {
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var fired = 0;
            var timer = time.CreateTimer(_ => fired++, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            time.BetweenRecordAndInnerTimer = timer.Dispose;

            timer.Change(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)).ShouldBeFalse("it was disposed before it was armed");

            time.HasTimerDueAfter(TimeSpan.Zero).ShouldBeFalse();
            time.Advance(TimeSpan.FromMinutes(1));
            fired.ShouldBe(0);
        }

        /// <summary>
        /// The deterministic guard for the race below, which only the off-CI stress test reproduces: a disposed timer keeps
        /// its inner timer undisposed (disarmed), so a <c>Change</c> that overtakes the dispose cannot queue a null callback.
        /// </summary>
        [Fact(Timeout = 30_000)]
        public void ADisposedTimerKeepsItsInnerTimerLiveAndDisarmed()
        {
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var fired = 0;
            var timer = time.CreateTimer(_ => fired++, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);

            timer.Dispose();

            FakeTimeProviderWrapper.InnerTimerIsLive(timer).ShouldBeTrue("a disposed inner timer is what let a Change queue a null callback");
            time.Advance(TimeSpan.FromMinutes(1));
            fired.ShouldBe(0, "a disposed timer is disarmed");
        }

        /// <summary>
        /// A timer changed on one thread and disposed on another must not kill the clock. <c>FakeTimeProvider</c>'s own
        /// timer could be queued there with no callback: the advance that reached it threw a
        /// <see cref="NullReferenceException"/>, and the clock fired nothing ever again. A focuser move armed by the pump's
        /// thread while a frame's writer advanced the clock did it once on CI (tianwen#2781, functional shard 1 of 3).
        /// </summary>
        [Fact(Timeout = 120_000)]
        public async Task ATimerChangedAndDisposedAtOnceLeavesTheClockRunning()
        {
            StressTestGate.SkipOnCi();

            // Without the fix 19 clocks in 1,000,000 rounds died (win-arm64), so about 6 are expected in this many.
            const int Rounds = 300_000;
            var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var time = new FakeTimeProviderWrapper(now);
            var timer = time.CreateTimer(static _ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            using var start = new Barrier(2);
            using var end = new Barrier(2);
            // Each thread cancels it when it ends, so one that threw cannot leave the other parked at a barrier.
            using var bothEnd = new CancellationTokenSource();
            var ct = bothEnd.Token;

            var disposing = Task.Factory.StartNew(() =>
            {
                try
                {
                    for (var round = 0; round < Rounds; round++)
                    {
                        start.SignalAndWait(ct);
                        timer.Dispose();
                        end.SignalAndWait(ct);
                    }
                }
                finally
                {
                    bothEnd.Cancel();
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            var changing = Task.Factory.StartNew(() =>
            {
                var broken = 0;
                try
                {
                    for (var round = 0; round < Rounds; round++)
                    {
                        start.SignalAndWait(ct);
                        timer.Change(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));
                        end.SignalAndWait(ct);

                        try
                        {
                            time.Advance(TimeSpan.FromMilliseconds(100));
                        }
                        catch (NullReferenceException)
                        {
                            // Counted, not thrown: the other thread is at the barrier and would wait there for ever. The clock is dead now.
                            broken++;
                            time = new FakeTimeProviderWrapper(now);
                        }

                        timer = time.CreateTimer(static _ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    }
                }
                finally
                {
                    bothEnd.Cancel();
                }

                return broken;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            // The changing task first: when it threw, its exception is the real one and the disposing task only saw the cancel.
            (await changing).ShouldBe(0);
            await disposing;

            var fired = 0;
            using var last = time.CreateTimer(_ => fired++, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
            time.Advance(TimeSpan.FromSeconds(1));
            fired.ShouldBe(1, "the clock still fires its timers");
        }

        /// <summary>
        /// A timer callback that throws leaves <c>FakeTimeProvider</c> unable to fire another timer, so a loop waiting on one
        /// never moves again. The exception goes to whoever advanced the clock, which may log it and carry on (a session
        /// does, for a frame it could not save), so the pump says what happened instead of reporting a stall hours later.
        /// </summary>
        [Fact(Timeout = 30_000)]
        public async Task APumpWhoseClockATimerCallbackKilledSaysSo()
        {
            var ct = TestContext.Current.CancellationToken;
            var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)) { ExternalTimePump = true };
            using var bad = time.CreateTimer(static _ => throw new NotSupportedException("boom"), null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
            Should.Throw<NotSupportedException>(() => time.Advance(TimeSpan.FromSeconds(1)));

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var observed = new StrongBox<long>();
            var loop = TickingLoopAsync(time, observed, cts.Token);

            var said = await Should.ThrowAsync<InvalidOperationException>(
                () => time.PumpUntilCompletedAsync(loop, Budget, progress: () => Interlocked.Read(ref observed.Value), cancellationToken: ct));
            said.InnerException.ShouldBeOfType<NotSupportedException>().Message.ShouldBe("boom");

            await cts.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => loop);
        }

        /// <summary>
        /// The pump never moves the clock while a timer callback runs on another thread. The fake clock fires no other timer
        /// until that callback returns, so an advance meanwhile lets a loop sleep through time in which nothing it waits for can
        /// fire: a fake camera rendering its frame inside its exposure timer held the clock for a few milliseconds, and the
        /// pump ran a dual-plate session through the two minutes it gives a filter wheel to arrive, with the wheel's timer
        /// never fired. Here a callback is held open on a thread of its own and a loop waits for a second timer: the clock
        /// must stand still, and a callback that never returns is named once <see cref="FakeTimeProviderWrapper.CallbackRunBound"/> has passed.
        /// </summary>
        [Fact(Timeout = 30_000)]
        public async Task ThePumpDoesNotMoveTheClockWhileATimerCallbackRunsOnAnotherThread()
        {
            var ct = TestContext.Current.CancellationToken;
            var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var time = new FakeTimeProviderWrapper(start) { ExternalTimePump = true, CallbackRunBound = TimeSpan.FromMilliseconds(50) };

            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var held = time.CreateTimer(_ =>
            {
                entered.TrySetResult();
                release.Wait(ct);
            }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
            var fired = 0;
            using var awaited = time.CreateTimer(_ => Interlocked.Exchange(ref fired, 1), null, TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);

            // The held callback runs on a thread of its own, as the render did on whichever thread won the clock's gate.
            var holder = Task.Factory.StartNew(() => time.Advance(TimeSpan.FromSeconds(1)), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task? loop = null;
            try
            {
                await entered.Task.WaitAsync(ct);
                loop = WaitForTheTimerAsync(time, () => Volatile.Read(ref fired) == 1, cts.Token);

                var said = await Should.ThrowAsync<TimeoutException>(() => time.PumpUntilCompletedAsync(loop, Budget, cancellationToken: ct));

                said.Message.ShouldContain("timer callback", Case.Insensitive);
                time.GetUtcNow().ShouldBe(start + TimeSpan.FromSeconds(1), "the clock stood still while the callback ran");
                Volatile.Read(ref fired).ShouldBe(0, "the second timer could not fire while the first one's callback ran");
                time.CallbackWaits.ShouldBe(1);
            }
            finally
            {
                release.Set();
                await holder;
                await cts.CancelAsync();
            }

            await Should.ThrowAsync<OperationCanceledException>(() => loop.ShouldNotBeNull());
        }

        /// <summary>
        /// The path the wait exists for: the callback returns while the pump waits for it, the pump wakes, advances and the loop
        /// finishes. The callback is released only once <see cref="FakeTimeProviderWrapper.CallbackWaitBegan"/> says the pump has
        /// begun to wait (it may return before the pump sleeps, which the wait handles by re-reading the running count), so no
        /// wall-clock time is waited and nothing is polled.
        /// </summary>
        [Fact(Timeout = 30_000)]
        public async Task ThePumpAdvancesOnceTheTimerCallbackItWaitedForReturns()
        {
            var ct = TestContext.Current.CancellationToken;
            var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var time = new FakeTimeProviderWrapper(start) { ExternalTimePump = true };

            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var held = time.CreateTimer(_ =>
            {
                entered.TrySetResult();
                release.Wait(ct);
            }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
            var fired = 0;
            using var awaited = time.CreateTimer(_ => Interlocked.Exchange(ref fired, 1), null, TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);

            var holder = Task.Factory.StartNew(() => time.Advance(TimeSpan.FromSeconds(1)), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                await entered.Task.WaitAsync(ct);
                var loop = WaitForTheTimerAsync(time, () => Volatile.Read(ref fired) == 1, cts.Token);
                var pump = time.PumpUntilCompletedAsync(loop, Budget, cancellationToken: ct);

                await time.CallbackWaitBegan.WaitAsync(ct);
                time.GetUtcNow().ShouldBe(start + TimeSpan.FromSeconds(1), "the clock stood still while the callback ran");
                release.Set();

                await pump;
                Volatile.Read(ref fired).ShouldBe(1);
                time.CallbackWaits.ShouldBe(1);
            }
            finally
            {
                release.Set();
                await holder;
                await cts.CancelAsync();
            }
        }

        /// <summary>Waits for a timer as a session waits for a device: a poll every 250 ms of fake time, given up after two minutes.</summary>
        private static Task WaitForTheTimerAsync(FakeTimeProviderWrapper time, Func<bool> fired, CancellationToken ct)
        {
            return Task.Run(async () =>
            {
                var giveUp = time.GetUtcNow() + TimeSpan.FromMinutes(2);
                while (!fired())
                {
                    await time.SleepAsync(TimeSpan.FromMilliseconds(250), ct);
                    if (time.GetUtcNow() >= giveUp)
                    {
                        throw new InvalidOperationException("the timer never fired in two minutes of fake time");
                    }
                }
            }, CancellationToken.None);
        }
    }
}

using Shouldly;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Lib.Devices;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>Two orders that take turns at the port, in every way they may.</summary>
public sealed partial class SkywatcherOrderTests
{
    /// <summary>In this many steps a start has asked what it wants to know, and has had both axes come to a stop.</summary>
    private const int LongestTurn = 12;

    /// <summary>
    /// The other tests give the newer order at each place of the older one, and the two go on from there in one way. Here the older one makes some steps, the newer one is given and
    /// makes some, the older one makes some more, and the newer one goes on, for any number of steps in each turn, or none. A release that came while a start still asked the board
    /// something set RA going beside it, and the start failed, a park included. And a start went by a look at its axis that did not hold any more.
    /// </summary>
    /// <param name="looksUntilItStands">At the second look a poll in between has seen an axis stand that the start saw running.</param>
    [Theory(Timeout = 60_000)]
    [InlineData("RA held slowly", "tracking on", "RA let go of")]
    [InlineData("RA held slowly", "a sync", "RA let go of")]
    [InlineData("RA held over tracking", "tracking on", "RA let go of")]
    [InlineData("RA held over tracking", "a flip", "RA let go of")]
    [InlineData("RA held over tracking", "a park", "RA let go of")]
    [InlineData("RA held over tracking", "a sync", "RA let go of")]
    [InlineData("tracking just turned off", "a sync", "a poll", 1)]
    [InlineData("stands", "a guide pulse in RA", "tracking on")]
    [InlineData("stands", "a guide pulse in RA", "a slow jog in RA")]
    [InlineData("tracks", "a guide pulse in RA", "a sync", 1)]
    [InlineData("tracks", "a guide pulse in Dec", "a jog in Dec")]
    [InlineData("tracks", "a guide pulse in Dec", "a sync")]
    public async Task WhoeverHasThePortNextTheyEndUpAsOneAfterTheOther(string mount, string older, string newer, int looksUntilItStands = 2)
    {
        var ct = TestContext.Current.CancellationToken;
        var wrongs = new List<string>();
        await Task.Run(() =>
        {
            using var thread = new OneThread();
            var expected = thread.Run(async () =>
            {
                var rig = await MountAsync(mount, ct, looksUntilItStands);
                await OrderOf(older)(rig, ct);
                await OrderOf(newer)(rig, ct);
                return await OutcomeAsync(rig, ct);
            });

            var turns = new int[3];
            while (true)
            {
                var (outcome, made, trace) = TakeTurns(thread, mount, looksUntilItStands, OrderOf(older), OrderOf(newer), turns, ct);
                if (outcome != expected)
                {
                    wrongs.Add($"{outcome}, and not: {expected}: {trace}");
                }
                // The last turn is made longer, or the one before it where that is as long as it gets: whoever was over before its end cannot make a longer one.
                while (made > 0 && turns[made - 1] == LongestTurn)
                {
                    made--;
                }
                if (made == 0)
                {
                    break;
                }
                turns[made - 1]++;
                turns.AsSpan(made).Clear();
            }
        }, ct);

        wrongs.Take(5).ShouldBeEmpty($"{wrongs.Count} schedules, the older order's commands, and in brackets those of the newer one");
    }

    private static Order OrderOf(string name) => name switch
    {
        "a guide pulse in RA" => static (rig, ct) => rig.Mount.StartPulseGuideAsync(GuideDirection.West, TimeSpan.FromMilliseconds(500), ct),
        "a guide pulse in Dec" => static (rig, ct) => rig.Mount.StartPulseGuideAsync(GuideDirection.North, TimeSpan.FromMilliseconds(500), ct),
        _ => Orders[name],
    };

    /// <summary>Gives both to a mount of their own, and says who goes on: <paramref name="turns"/> has the steps of the older one, of the newer one from there, and so on.</summary>
    /// <returns>What the mount comes to, and how many of the turns were made to their end.</returns>
    private (string Outcome, int Made, string Trace) TakeTurns(
        OneThread thread, string mount, int looks, Order older, Order newer, int[] turns, CancellationToken cancellationToken)
    {
        var rig = thread.Run(() => MountAsync(mount, cancellationToken, looks));
        rig.Link.Watch();
        var current = new AsyncLocal<Flow?>();
        rig.Link.BeforeEach = () => StopAsync(isWait: false);
        rig.Waits.BeforeEach = () => StopAsync(isWait: true);
        var trace = new List<string>();
        Flow[] flows = [new Flow(), new Flow()];
        Give(flows[0], older);

        var made = 0;
        for (var isOver = false; made < turns.Length && !isOver; made += isOver ? 0 : 1)
        {
            if (made == 1)
            {
                Give(flows[1], newer);
            }
            for (var step = 0; step < turns[made] && !isOver; step += isOver ? 0 : 1)
            {
                isOver = !GoOn(flows[made % 2], flows[1 - made % 2]);
            }
        }
        if (made == 0)
        {
            Give(flows[1], newer);
        }
        while (GoOn(flows[1], flows[0]) || GoOn(flows[0], flows[1]))
        {
            trace.Count.ShouldBeLessThan(10_000, "they go on for ever");
        }

        rig.Link.BeforeEach = null;
        rig.Waits.BeforeEach = null;
        var outcome = thread.Run(() => OutcomeAsync(rig, cancellationToken));
        return (string.Join(", ", [outcome, .. flows.Select(static flow => flow.Failure?.GetType().Name).OfType<string>()]), made, string.Join(' ', trace));

        void Give(Flow flow, Order order)
        {
            flow.Order = GiveAsync(flow, order);
            thread.GoOn();
        }

        async Task GiveAsync(Flow flow, Order order)
        {
            current.Value = flow;
            flow.Failure = await Record.ExceptionAsync(async () => await order(rig, cancellationToken));
        }

        Task StopAsync(bool isWait)
        {
            if (current.Value is not { } flow)
            {
                return Task.CompletedTask;
            }
            flow.IsWaiting = isWait;
            flow.Stop = new TaskCompletionSource();
            return flow.Stop.Task;
        }

        // One step of the flow whose turn it is, or false where that is over. One that waits has the other make a step first, if it can: that is what takes the time.
        bool GoOn(Flow flow, Flow other)
        {
            while (flow is { Stop: not null, IsWaiting: true } && other is { Stop: not null, IsWaiting: false })
            {
                Step(other, flow);
            }
            return Step(flow, other);
        }

        bool Step(Flow flow, Flow other)
        {
            if (flow.Stop is not { } stop)
            {
                return false;
            }
            var sent = rig.Link.Sent.Count;
            flow.Stop = null;
            other.IsWaiting = false;
            stop.SetResult();
            thread.GoOn();
            trace.AddRange(rig.Link.Sent.Skip(sent).Select(command => flow == flows[0] ? command : $"[{command}]"));
            return true;
        }
    }

    /// <summary>One of two orders, which stops before each of its exchanges and of its waits until it is let go on.</summary>
    private sealed class Flow
    {
        public Task? Order { get; set; }

        public Exception? Failure { get; set; }

        /// <summary>Where it has stopped, or null once it is over.</summary>
        public TaskCompletionSource? Stop { get; set; }

        public bool IsWaiting { get; set; }
    }

    /// <summary>Has everything go on in one thread, one after the other, each until it has to wait. So a schedule comes out the same every time.</summary>
    private sealed class OneThread : SynchronizationContext, IDisposable
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _due = new();
        private readonly SynchronizationContext? _before = Current;

        public OneThread() => SetSynchronizationContext(this);

        public void Dispose() => SetSynchronizationContext(_before);

        public override void Post(SendOrPostCallback d, object? state) => _due.Enqueue((d, state));

        public void GoOn()
        {
            while (_due.TryDequeue(out var next))
            {
                next.Callback(next.State);
            }
        }

        /// <summary>Does what nobody else has a part in.</summary>
        public T Run<T>(Func<Task<T>> what)
        {
            var task = what();
            GoOn();
            task.IsCompleted.ShouldBeTrue("premise: all that it waits for is simulated");
            return task.GetAwaiter().GetResult();
        }
    }
}

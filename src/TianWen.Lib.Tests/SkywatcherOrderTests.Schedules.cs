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
    [InlineData("RA held over tracking", "RA let go of", "RA let go of")]
    [InlineData("RA held slowly over tracking", "RA let go of", "RA let go of")]
    [InlineData("tracking just turned off", "a sync", "a poll", 1)]
    [InlineData("at the end of its corrections", "a guide pulse in RA", "a poll")]
    [InlineData("at the end of its corrections", "a guide pulse in RA", "a jog in Dec")]
    [InlineData("stands", "a guide pulse in RA", "tracking on")]
    [InlineData("stands", "a guide pulse in RA", "a slow jog in RA")]
    [InlineData("tracks", "a guide pulse in RA", "a sync", 1)]
    [InlineData("tracks", "a guide pulse in RA", "a fast jog in RA")]
    [InlineData("tracks", "a guide pulse in Dec", "a jog in Dec")]
    [InlineData("tracks", "a guide pulse in Dec", "a sync")]
    public async Task WhoeverHasThePortNextTheyEndUpAsOneAfterTheOther(string mount, string older, string newer, int looksUntilItStands = 2)
    {
        var ct = TestContext.Current.CancellationToken;
        var wrongs = new List<string>();
        await Task.Run(() =>
        {
            using var thread = new OneThread();
            var expected = OneAfterTheOther(thread, mount, looksUntilItStands, OrderOf(older), OrderOf(newer), NothingIsLost, ct);
            var turns = new int[3];
            while (true)
            {
                var (outcome, made, trace) = TakeTurns(
                    thread, mount, looksUntilItStands, OrderOf(older), OrderOf(newer), NothingIsLost, isStoppedBeforeAnswers: false,
                    turns.Length, (turn, step, _) => step < turns[turn], ct);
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

    /// <summary>
    /// The newer order is given while a command of the older one is out, and the answer to it is on its way, or lost. Whoever stops an axis goes by whose command that goes by, and
    /// nobody knows it at that moment. A button that was let go of as tracking was being turned on stopped RA behind that, and the end of a guide pulse did.
    /// </summary>
    /// <remarks>
    /// The last one has more turns than the schedules above: a guide pulse sets its rate between that of tracking and the start of it, and has to take it back.
    /// </remarks>
    /// <param name="schedule">
    /// Each turn goes on until this command is out, or has this many steps. Those in brackets are of the newer one, which is given behind the first turn at the latest.
    /// </param>
    /// <param name="answerLost">The command whose first answer is lost.</param>
    /// <param name="neverHeard">The command that never gets to the board, however often it is sent. What it belongs to fails then, and a button that is let go of still stops RA.</param>
    [Theory(Timeout = 30_000)]
    [InlineData("RA held slowly", "tracking on", "RA let go of", ":I1")]
    [InlineData("RA held slowly", "tracking on", "RA let go of", ":I1", ":I1")]
    [InlineData("RA held slowly", "tracking on", "RA let go of", ":I1", "", ":I1")]
    [InlineData("RA held slowly", "tracking on", "RA let go of", ":f2", "", ":I1")]
    [InlineData("RA held over tracking", "tracking on", "RA let go of", ":K1", "", ":K1")]
    [InlineData("RA held over tracking", "a goto", "RA let go of", ":K1", "", ":K1")]
    [InlineData("RA held over tracking", "a park", "RA let go of", ":K1", "", ":K1")]
    [InlineData("RA held slowly", "a park", "RA let go of", ":K1", ":K1")]
    [InlineData("RA held slowly", "a park", "RA let go of", ":K1", "", ":K1")]
    [InlineData("RA held", "a sync", "RA let go of", ":K1", "", ":K1")]
    [InlineData("stands", "a guide pulse in RA", "tracking on", ":J1 [:I1]", "[:I1]")]
    [InlineData("stands", "a guide pulse in RA", "tracking on", ":J1 [:I1]", "", "[:I1]")]
    [InlineData("tracks", "a guide pulse in Dec", "a park", ":J2 [:K1]", "", "[:K1]")]
    [InlineData("tracking just turned off", "a guide pulse in RA", "a guide pulse in RA", ":f1 [:J1] :I1", "", "", 1)]
    [InlineData("RA held over tracking", "a guide pulse in RA", "tracking on", "0 [:I1] :I1 [:J1]")]
    public async Task WhatIsGivenBeforeTheAnswerIsThereComesOutTheSame(
        string mount, string older, string newer, string schedule, string answerLost = "", string neverHeard = "", int looksUntilItStands = 2)
    {
        var ct = TestContext.Current.CancellationToken;
        var until = schedule.Split(' ');
        await Task.Run(() =>
        {
            using var thread = new OneThread();
            var expected = OneAfterTheOther(thread, mount, looksUntilItStands, OrderOf(older), OrderOf(newer), Faults(), ct);

            var (outcome, made, trace) = TakeTurns(
                thread, mount, looksUntilItStands, OrderOf(older), OrderOf(newer), Faults(), isStoppedBeforeAnswers: true,
                until.Length, (turn, step, last) => int.TryParse(until[turn], out var steps) ? step < steps : step == 0 || !IsIt(last, until[turn]), ct);

            made.ShouldBe(until.Length, $"premise: it is that schedule: {trace}");
            outcome.ShouldBe(expected, trace);
        }, ct);

        FaultOf Faults()
        {
            var isAnswerLost = false;
            return (isNewer, command) =>
            {
                var sent = isNewer ? $"[{command}]" : command;
                if (IsIt(sent, neverHeard))
                {
                    return LinkFault.CommandLost;
                }
                if (isAnswerLost || !IsIt(sent, answerLost))
                {
                    return LinkFault.None;
                }
                isAnswerLost = true;
                return LinkFault.ReplyLost;
            };
        }

        static bool IsIt(string sent, string command) => command is not "" && sent.StartsWith(command.TrimEnd(']'), StringComparison.Ordinal);
    }

    /// <summary>What becomes of a command of either order.</summary>
    private delegate LinkFault FaultOf(bool isNewer, string command);

    private static readonly FaultOf NothingIsLost = static (_, _) => LinkFault.None;

    private string OneAfterTheOther(OneThread thread, string mount, int looks, Order older, Order newer, FaultOf faultOf, CancellationToken cancellationToken) => thread.Run(async () =>
    {
        var rig = await MountAsync(mount, cancellationToken, looks);
        var failures = new List<Exception?>();
        foreach (var isNewer in (bool[])[false, true])
        {
            rig.Link.WatchCommands(command => faultOf(isNewer, command));
            failures.Add(await Record.ExceptionAsync(async () => await (isNewer ? newer : older)(rig, cancellationToken)));
        }
        rig.Link.Watch();
        return InWords(await OutcomeAsync(rig, cancellationToken), failures);
    });

    private static string InWords(string outcome, IEnumerable<Exception?> failures) => string.Join(", ", [outcome, .. failures.Select(static failure => failure?.GetType().Name).OfType<string>()]);

    private static Order OrderOf(string name) => name switch
    {
        "a guide pulse in RA" => PulseUnlessItSlews(GuideDirection.West),
        "a guide pulse in Dec" => PulseUnlessItSlews(GuideDirection.North),
        _ => Orders[name],
    };

    /// <summary>A guide pulse, which a mount refuses while it slews. That is over once a poll has seen the end of it, and a pulse may come while that poll is at it.</summary>
    private static Order PulseUnlessItSlews(GuideDirection direction) => async (rig, ct) =>
    {
        try
        {
            await rig.Mount.StartPulseGuideAsync(direction, TimeSpan.FromMilliseconds(500), ct);
        }
        catch (InvalidOperationException refusal) when (refusal.Message.Contains("is slewing", StringComparison.Ordinal))
        {
        }
    };

    /// <summary>Gives both to a mount of their own, and says who goes on: the older one in the first turn, the newer one in the second, and so on.</summary>
    /// <param name="isStoppedBeforeAnswers">Whether they also stop once a command is out, before they read the answer.</param>
    /// <param name="goesOn">Whether a turn goes on, by its number, the steps made in it, and the last command that was sent.</param>
    /// <param name="release">What ends the newer one as that waits for the first time, and waits for nobody itself, or null.</param>
    /// <returns>What the mount comes to, and how many of the turns were made to their end.</returns>
    private (string Outcome, int Made, string Trace) TakeTurns(
        OneThread thread, string mount, int looks, Order older, Order newer, FaultOf faultOf, bool isStoppedBeforeAnswers,
        int turns, Func<int, int, string, bool> goesOn, CancellationToken cancellationToken, Order? release = null)
    {
        var rig = thread.Run(() => MountAsync(mount, cancellationToken, looks));
        var current = new AsyncLocal<Flow?>();
        Flow[] flows = [new Flow(), new Flow()];
        rig.Link.WatchCommands(command => faultOf(current.Value == flows[1], command));
        rig.Link.BeforeEach = () => StopAsync(Next.Exchange);
        rig.Link.BeforeEachAnswer = isStoppedBeforeAnswers ? () => StopAsync(Next.Answer) : null;
        rig.Waits.BeforeEach = () => StopAsync(Next.Wait);
        var trace = new List<string>();
        Give(flows[0], older);

        var made = 0;
        for (var isOver = false; made < turns && !isOver; made += isOver ? 0 : 1)
        {
            if (made == 1)
            {
                Give(flows[1], newer);
            }
            for (var step = 0; !isOver && goesOn(made, step, trace.Count is 0 ? "" : trace[^1]); step += isOver ? 0 : 1)
            {
                isOver = !GoOn(flows[made % 2], flows[1 - made % 2]);
            }
        }
        if (flows[1].Order is null)
        {
            Give(flows[1], newer);
        }
        if (release is not null)
        {
            while (flows[1] is { Stop: not null, Next: not Next.Wait })
            {
                Step(flows[1], flows[0]);
            }
            var sent = rig.Link.Sent.Count;
            thread.Run(async () =>
            {
                await release(rig, cancellationToken);
                return true;
            });
            trace.AddRange(rig.Link.Sent.Skip(sent).Select(static command => $"({command})"));
        }
        while (GoOn(flows[1], flows[0]) || GoOn(flows[0], flows[1]))
        {
            trace.Count.ShouldBeLessThan(10_000, "they go on for ever");
        }

        rig.Link.BeforeEach = null;
        rig.Link.BeforeEachAnswer = null;
        rig.Waits.BeforeEach = null;
        rig.Link.Watch();
        return (InWords(thread.Run(() => OutcomeAsync(rig, cancellationToken)), flows.Select(static flow => flow.Failure)), made, string.Join(' ', trace));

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

        Task StopAsync(Next next)
        {
            if (current.Value is not { } flow)
            {
                return Task.CompletedTask;
            }
            flow.Next = next;
            flow.IsWaiting = next is Next.Wait;
            flow.Stop = new TaskCompletionSource();
            return flow.Stop.Task;
        }

        // One step of the flow whose turn it is, or false where that is over. One that waits has the other make a step first, if it can: that is what takes the time. And nobody has
        // an exchange while the other has the port.
        bool GoOn(Flow flow, Flow other)
        {
            while (flow.Stop is not null && other.Stop is not null
                && (flow.IsWaiting ? !other.IsWaiting : flow.Next is Next.Exchange && other.Next is Next.Answer))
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

        /// <summary>What it does as it goes on from there.</summary>
        public Next Next { get; set; }

        /// <summary>It waits, and the other one has not made a step since.</summary>
        public bool IsWaiting { get; set; }
    }

    private enum Next
    {
        Exchange,
        Answer,
        Wait,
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

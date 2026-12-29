using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary><see cref="SideBySide.SelectAsync"/>: several items at once, their results in the items' order, and nothing left at work behind it.</summary>
public class SideBySideTests
{
    /// <summary>Work that each test ends by hand: which items were begun, and what each of them answers.</summary>
    private sealed class ByHand(int count)
    {
        private readonly TaskCompletionSource[] _begun = [.. Enumerable.Range(0, count).Select(static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))];
        private readonly TaskCompletionSource<string>[] _answers = [.. Enumerable.Range(0, count).Select(static _ => new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously))];
        private int _underWay;
        private int _mostUnderWay;
        private int _stopped;

        public int MostUnderWay => Volatile.Read(ref _mostUnderWay);

        public int UnderWay => Volatile.Read(ref _underWay);

        /// <summary>How many were told to stop before they had an answer.</summary>
        public int Stopped => Volatile.Read(ref _stopped);

        public Task Begun(int item) => _begun[item].Task;

        public bool HasBegun(int item) => _begun[item].Task.IsCompleted;

        public void Answer(int item) => _answers[item].SetResult($"answer {item}");

        public void Fail(int item, Exception why) => _answers[item].SetException(why);

        public async Task<string> WorkAsync(int item, CancellationToken stop)
        {
            InterlockedMax(ref _mostUnderWay, Interlocked.Increment(ref _underWay));
            _begun[item].SetResult();
            try
            {
                return await _answers[item].Task.WaitAsync(stop);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref _stopped);
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref _underWay);
            }
        }

        private static void InterlockedMax(ref int most, int value)
        {
            for (var seen = Volatile.Read(ref most); value > seen;)
            {
                var before = Interlocked.CompareExchange(ref most, value, seen);
                if (before == seen)
                {
                    return;
                }
                seen = before;
            }
        }
    }

    private static readonly int[] Six = [0, 1, 2, 3, 4, 5];

    [Fact(Timeout = 30_000)]
    public async Task TheResultsComeInTheItemsOrderWhicheverIsDoneFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        var work = new ByHand(Six.Length);
        await using var results = SideBySide.SelectAsync(Six, 3, work.WorkAsync, ct).GetAsyncEnumerator(ct);

        var first = results.MoveNextAsync();
        await Task.WhenAll(work.Begun(0), work.Begun(1), work.Begun(2));
        work.HasBegun(3).ShouldBeFalse("three at once are asked for");
        work.Answer(2);
        work.Answer(1);
        first.IsCompleted.ShouldBeFalse("the first one is still under way");
        work.Answer(0);
        (await first).ShouldBeTrue();
        var taken = new List<string> { results.Current };

        foreach (var item in Six[3..])
        {
            work.Answer(item);
        }
        while (await results.MoveNextAsync())
        {
            taken.Add(results.Current);
        }

        taken.ShouldBe([.. Six.Select(static i => $"answer {i}")]);
        work.MostUnderWay.ShouldBeInRange(2, 3);
        work.UnderWay.ShouldBe(0);
    }

    [Fact(Timeout = 30_000)]
    public async Task OneAtATimeIsAPlainLoop()
    {
        var ct = TestContext.Current.CancellationToken;
        var work = new ByHand(Six.Length);
        await using var results = SideBySide.SelectAsync(Six, 1, work.WorkAsync, ct).GetAsyncEnumerator(ct);
        foreach (var item in Six)
        {
            var next = results.MoveNextAsync();
            await work.Begun(item);
            work.Answer(item);
            (await next).ShouldBeTrue();
            results.Current.ShouldBe($"answer {item}");
        }

        (await results.MoveNextAsync()).ShouldBeFalse();
        work.MostUnderWay.ShouldBe(1);
    }

    /// <summary>As a loop over the items would: those before the one that failed are handed on, its own exception ends it, and those under way are stopped and waited for.</summary>
    [Fact(Timeout = 30_000)]
    public async Task TheFirstItemThatFailsEndsItAndNothingIsLeftAtWork()
    {
        var ct = TestContext.Current.CancellationToken;
        var work = new ByHand(Six.Length);
        await using var results = SideBySide.SelectAsync(Six, 4, work.WorkAsync, ct).GetAsyncEnumerator(ct);
        var first = results.MoveNextAsync();
        await Task.WhenAll(work.Begun(0), work.Begun(1), work.Begun(2), work.Begun(3));
        work.Fail(2, new InvalidOperationException("later in the order"));
        work.Fail(1, new InvalidOperationException("this one cannot be read"));
        work.Answer(0);
        (await first).ShouldBeTrue();
        results.Current.ShouldBe("answer 0");

        var why = await Should.ThrowAsync<InvalidOperationException>(async () => await results.MoveNextAsync());

        why.Message.ShouldBe("this one cannot be read");
        work.UnderWay.ShouldBe(0);
        work.Stopped.ShouldBeGreaterThan(0, "the ones without an answer were told to stop");
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelOrACallerThatStopsAskingLeavesNothingAtWork(bool cancelled)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var work = new ByHand(Six.Length);
        var results = SideBySide.SelectAsync(Six, 3, work.WorkAsync, stop.Token).GetAsyncEnumerator(stop.Token);
        var first = results.MoveNextAsync();
        await Task.WhenAll(work.Begun(0), work.Begun(1), work.Begun(2));
        work.Answer(0);
        (await first).ShouldBeTrue();

        if (cancelled)
        {
            await stop.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(async () => await results.MoveNextAsync());
        }
        await results.DisposeAsync();

        work.UnderWay.ShouldBe(0);
        work.Stopped.ShouldBe(2, "the two that were under way");
        work.HasBegun(5).ShouldBeFalse();
    }

    /// <summary>
    /// Work does not end the moment it is told to stop: a light is loaded to its end, say. Until it has ended nobody is told that all is over, or a caller would go on beside work that
    /// still holds its pictures. A failure and a cancel end in the same place as a caller that stops asking.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task WorkThatIsSlowToStopIsWaitedFor()
    {
        var ct = TestContext.Current.CancellationToken;
        TaskCompletionSource begun = new(TaskCreationOptions.RunContinuationsAsynchronously), letGo = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var results = SideBySide.SelectAsync([0, 1], 2, async (item, _) =>
        {
            if (item == 1)
            {
                begun.SetResult();
                await letGo.Task;
            }
            return item;
        }, ct).GetAsyncEnumerator(ct);
        (await results.MoveNextAsync()).ShouldBeTrue();
        await begun.Task;

        // Nobody listens to the stop here, so the only thing left to wait for is the work itself: an end that does not wait for it is there at once.
        var end = results.DisposeAsync().AsTask();
        end.IsCompleted.ShouldBeFalse("the second one is still at work");

        letGo.SetResult();
        await end;
    }

    [Fact]
    public async Task NothingToWorkOnIsNothing()
        => (await SideBySide.SelectAsync(Array.Empty<int>(), 4, static (_, _) => Task.FromResult(1), TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken)).ShouldBeEmpty();
}

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib;

/// <summary>Several items worked on at the same time, their results taken one by one in the items' order.</summary>
internal static class SideBySide
{
    // The items that the work going on here is one of.
    private static readonly AsyncLocal<Items?> Among = new();

    /// <summary>
    /// The most threads that a loop which is begun here takes (<see cref="Imaging.ParallelFor"/>), -1 for as many as there are: inside the work on one of several items its part of them
    /// (<see cref="ThreadsForEach"/>).
    /// </summary>
    internal static int ThreadsHere => Among.Value?.Threads ?? -1;

    /// <summary>
    /// How many of <paramref name="processors"/> threads each of <paramref name="underWay"/> items may spread over, -1 for all of them. With as many items as threads each thread has one to itself, and
    /// a loop that spread out would only make them wait for one another. A few spread as they like: much of the work on a picture cannot be split, so that they never want all threads at the same time.
    /// </summary>
    internal static int ThreadsForEach(int underWay, int processors)
        => underWay >= processors ? 1 : underWay <= AFew ? -1 : (processors + underWay - 1) / underWay;

    private const int AFew = 4;

    /// <summary>
    /// <paramref name="work"/> on each of <paramref name="items"/>, on the thread pool and at most <paramref name="atOnce"/> at a time, handed on in the items' order. What a loop
    /// makes of the results therefore does not depend on which of them was done first.
    /// </summary>
    /// <remarks>
    /// The first item in that order that fails ends it with its own exception, as a plain loop over the items would. An end before the last item, by a failure, a cancel or a caller
    /// that stops asking, cancels what is under way and waits for it: nothing is left at work behind it.
    /// </remarks>
    /// <param name="items">What to work on.</param>
    /// <param name="atOnce">How many are under way at most, 1 or more; with 1 it is a plain loop.</param>
    /// <param name="work">The work on one item. It must not touch what the work on another one writes.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public static async IAsyncEnumerable<TResult> SelectAsync<T, TResult>(
        IReadOnlyList<T> items, int atOnce, Func<T, CancellationToken, Task<TResult>> work, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(atOnce, 1);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var all = new Items(items.Count, atOnce);
        var underWay = new Queue<Task<TResult>>(Math.Min(atOnce, items.Count));
        try
        {
            for (var next = 0; next < items.Count || underWay.Count > 0;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                while (next < items.Count && underWay.Count < atOnce)
                {
                    var item = items[next++];
                    underWay.Enqueue(Task.Run(() => all.WorkAsync(() => work(item, stop.Token)), stop.Token));
                }
                var result = await underWay.Peek();
                _ = underWay.Dequeue();
                yield return result;
            }
        }
        finally
        {
            await stop.CancelAsync();
            foreach (var task in underWay)
            {
                // Only waited for: the failure that ended this is told already, or nobody asks any more. Read, so that it does not come up again as one nobody saw.
                await ((Task)task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                _ = task.Exception;
            }
        }
    }

    /// <summary>The items of one call, and how many of them are not done yet.</summary>
    private sealed class Items(int count, int atOnce)
    {
        // Where the call itself is made in the work on an item, that one's threads are all there are for these.
        private readonly Items? _outer = Among.Value;
        private int _left = count;

        /// <summary>What each has now: the last ones have threads over, and spread out again.</summary>
        public int Threads => _outer?.Threads is > 0 and var ofTheOuter
            ? ThreadsForEach(UnderWay, ofTheOuter) is > 0 and var each ? each : ofTheOuter
            : ThreadsForEach(UnderWay, Environment.ProcessorCount);

        private int UnderWay => Math.Min(atOnce, Volatile.Read(ref _left));

        public async Task<TResult> WorkAsync<TResult>(Func<Task<TResult>> work)
        {
            // For this work and whatever it calls or begins; its caller does not see it.
            Among.Value = this;
            try
            {
                return await work();
            }
            finally
            {
                Interlocked.Decrement(ref _left);
            }
        }
    }
}

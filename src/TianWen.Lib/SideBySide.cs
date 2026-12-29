using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib;

/// <summary>Several items worked on at the same time, their results taken one by one in the items' order.</summary>
internal static class SideBySide
{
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
        var underWay = new Queue<Task<TResult>>(Math.Min(atOnce, items.Count));
        try
        {
            for (var next = 0; next < items.Count || underWay.Count > 0;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                while (next < items.Count && underWay.Count < atOnce)
                {
                    var item = items[next++];
                    underWay.Enqueue(Task.Run(() => work(item, stop.Token), stop.Token));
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
}

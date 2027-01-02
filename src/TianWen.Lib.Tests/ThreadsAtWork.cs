using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Tests;

/// <summary>
/// How many threads are at a piece of work at the same time, whoever put them to it: an async-local value goes with the work to every thread that takes part, and .NET says when a thread gets it and when
/// it lets go of it. That also shows what <see cref="LoopsWhereThereIsOneThread"/> is not told of, as a Parallel.ForAsync.
/// </summary>
internal sealed class ThreadsAtWork
{
    private readonly AsyncLocal<bool> _atIt;
    private readonly ConcurrentBag<int> _atOnce = [];
    private int _now;

    public ThreadsAtWork() => _atIt = new AsyncLocal<bool>(change =>
    {
        if (change.CurrentValue != change.PreviousValue)
        {
            _atOnce.Add(Interlocked.Add(ref _now, change.CurrentValue ? 1 : -1));
        }
    });

    /// <summary>The most at once.</summary>
    public int Most => _atOnce.Max();

    /// <summary><paramref name="work"/>, with its threads counted.</summary>
    public async Task<TResult> CountAsync<TResult>(Func<Task<TResult>> work)
    {
        _atIt.Value = true;
        return await work();
    }
}

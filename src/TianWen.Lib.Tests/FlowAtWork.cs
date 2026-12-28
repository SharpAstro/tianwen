using System;
using System.Collections.Concurrent;
using System.Threading;

namespace TianWen.Lib.Tests;

/// <summary>
/// Which threads are at work for one flow of execution right now: the code that <see cref="Mark"/> was called in, and every task, continuation, parallel loop
/// and thread that has come out of it since.
/// </summary>
/// <remarks>
/// The runtime carries an <see cref="AsyncLocal{T}"/> along with the flow and says, on the thread itself, when that takes the flow up and when it puts it down.
/// A loop that sleeps or awaits has no thread, and one that computes has one, on whatever pool: this is what no count of sleepers can say of it.
/// Not seen is work that has left the flow: a file or a socket that is waited for, and a timer of the test clock, whose callback runs on the thread that moves it.
/// </remarks>
internal sealed class FlowAtWork
{
    private readonly AsyncLocal<bool> _mark;
    private readonly ConcurrentDictionary<Thread, bool> _threads = new();
    private readonly Action _putDown;
    private long _takenUp;

    /// <param name="putDown">Called on the thread that was the last one at work, as it stops.</param>
    public FlowAtWork(Action putDown)
    {
        _putDown = putDown;
        _mark = new AsyncLocal<bool>(OnChanged);
    }

    /// <summary>How often a thread has taken the flow up so far. Between two pieces of work the flow has no thread for a moment, and only this tells that the second has begun.</summary>
    public long TakenUp => Interlocked.Read(ref _takenUp);

    /// <summary>Whether a thread computes for the flow. One that waits, for a lock, an event or another thread, does not: what it waits for may be the clock itself.</summary>
    public bool IsAtWork
    {
        get
        {
            foreach (var (thread, _) in _threads)
            {
                if ((thread.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) == 0)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Whether the calling code belongs to the flow.</summary>
    public bool IsMarked => _mark.Value;

    /// <summary>From here on the calling code belongs to the flow, and so does all that it starts.</summary>
    public void Mark() => _mark.Value = true;

    /// <summary>The calling code no longer does. In an <c>async</c> method this ends with the method: its caller stays in the flow.</summary>
    public void Leave() => _mark.Value = false;

    private void OnChanged(AsyncLocalValueChangedArgs<bool> change)
    {
        if (change.CurrentValue == change.PreviousValue)
        {
            return;
        }

        if (change.CurrentValue)
        {
            _threads[Thread.CurrentThread] = true;
            Interlocked.Increment(ref _takenUp);
        }
        else if (_threads.TryRemove(Thread.CurrentThread, out _) && _threads.IsEmpty)
        {
            _putDown();
        }
    }
}

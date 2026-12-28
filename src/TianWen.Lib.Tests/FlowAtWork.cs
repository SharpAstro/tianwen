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
    /// <summary>What the threads of the flow do.</summary>
    internal enum Doing
    {
        /// <summary>There is none, or what they wait for is none of the flow's own work.</summary>
        Nothing,

        /// <summary>
        /// One of the pool's threads waits inside the flow's code. A parallel loop does for the last of its parts, and once that has ended, for a processor: on a machine
        /// with more busy threads than processors that took up to 60 ms, in which no thread computed for the flow and the pool's queue was empty.
        /// </summary>
        Waiting,

        /// <summary>One computes.</summary>
        Computing,
    }

    private readonly AsyncLocal<bool> _mark;

    // Each thread that carries the flow, and whether it counts while it waits.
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

    /// <summary>What the flow's threads do right now. A thread that is not the pool's (a device's own loop, a log's writer) says nothing by waiting: it waits for its next task.</summary>
    public Doing Now
    {
        get
        {
            var waits = false;
            foreach (var (thread, countsWaiting) in _threads)
            {
                var state = thread.ThreadState;
                if ((state & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) == 0)
                {
                    return Doing.Computing;
                }

                waits |= countsWaiting && (state & ThreadState.WaitSleepJoin) != 0;
            }

            return waits ? Doing.Waiting : Doing.Nothing;
        }
    }

    /// <summary>The threads that wait now wait for something else than the flow's own work, the clock perhaps: until they take the flow up again, their waiting does not count.</summary>
    public void LetTheWaitingBe()
    {
        foreach (var (thread, countsWaiting) in _threads)
        {
            if (countsWaiting && (thread.ThreadState & ThreadState.WaitSleepJoin) != 0)
            {
                _threads.TryUpdate(thread, false, true);
            }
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
            _threads[Thread.CurrentThread] = Thread.CurrentThread.IsThreadPoolThread;
            Interlocked.Increment(ref _takenUp);
        }
        else if (_threads.TryRemove(Thread.CurrentThread, out _) && _threads.IsEmpty)
        {
            _putDown();
        }
    }
}

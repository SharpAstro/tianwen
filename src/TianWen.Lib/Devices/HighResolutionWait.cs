using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace TianWen.Lib.Devices;

/// <summary>
/// An asynchronous wait that ends when it should on Windows: what <see cref="SystemTimeProvider"/> waits with for a wait short
/// enough that a timer tick would be a real share of it (#2020).
/// </summary>
/// <remarks>
/// <para><b>On Windows every timer-based wait wakes on the system timer tick, 15.625 ms by default</b>, so a
/// <see cref="Task.Delay(TimeSpan, CancellationToken)"/> or a BCL timer of 1 ms lasts about 15.6 ms (2026-11-05). For a guide
/// pulse timed on our side the length of the wait IS the correction, so the tick is guiding error. TianWen is a library and
/// neither relies on its host calling <c>timeBeginPeriod(1)</c> nor calls it (process-wide, and a power cost).</para>
/// <para>Here each wait is a high-resolution waitable timer (<c>CREATE_WAITABLE_TIMER_HIGH_RESOLUTION</c>, Windows 10 1803 and
/// later), waited on by the thread pool's wait thread (<see cref="ThreadPool.UnsafeRegisterWaitForSingleObject(WaitHandle, WaitOrTimerCallback, object?, int, bool)"/>)
/// and completed through a <see cref="TaskCompletionSource"/>, so no thread is blocked and nothing changes for the rest of the
/// process. It is the async twin of TianWen.DAL's blocking <c>PreciseWait</c>, kept here because Lib must not need a DAL that
/// has it. Where the timer cannot be made, and on every other system, whose timer is good to about a millisecond, it is the
/// ordinary timer, <see cref="CoarseDelayAsync(TimeSpan, CancellationToken)"/>: <c>Task.Delay</c>, rounded up to whole milliseconds
/// because <c>Task.Delay</c> drops the fraction and would end the wait early (#2081).</para>
/// <para><b>Only up to <see cref="PreciseUpTo"/>.</b> The tick's error is absolute: a 1 s guide pulse a tick long moves the mount
/// as far wrong as a 50 ms one, so the threshold covers the whole guide-pulse range (<c>GuideLoop.MaxPulseMs</c>, 2 s) rather
/// than only the waits where the tick is a large fraction. Past it the waits are polls, settles and timeouts, where 16 ms is
/// nothing and a kernel timer plus a slot on the pool's wait thread buys nothing.</para>
/// </remarks>
internal static partial class HighResolutionWait
{
    /// <summary>The longest wait made precise: past the longest guide pulse (2 s), with room.</summary>
    internal static readonly TimeSpan PreciseUpTo = TimeSpan.FromMilliseconds(2500);

    private const uint CreateWaitableTimerHighResolution = 0x2;
    private const uint TimerAllAccess = 0x1F0003;

    /// <summary>Whether a wait of <paramref name="duration"/> goes through the high-resolution timer on this system.</summary>
    internal static bool Applies(TimeSpan duration)
        => OperatingSystem.IsWindows() && duration > TimeSpan.Zero && duration <= PreciseUpTo;

    /// <summary>
    /// Waits <paramref name="duration"/>, precisely where <see cref="Applies"/>, else on the ordinary timer (<see cref="CoarseDelayAsync(TimeSpan, CancellationToken)"/>).
    /// A cancelled token ends it with an <see cref="OperationCanceledException"/> and releases the timer.
    /// </summary>
    internal static Task DelayAsync(TimeSpan duration, CancellationToken cancellationToken)
        => Arm(duration, cancellationToken).Wait;

    /// <summary>
    /// <see cref="DelayAsync"/> and which primitive it armed, for a test to pin WHICH wait a duration gets (#2031): the answer
    /// belongs to this call alone, so tests running side by side cannot read one another's.
    /// </summary>
    internal static (Task Wait, WaitPrimitive Primitive) Arm(TimeSpan duration, CancellationToken cancellationToken)
    {
        if (!Applies(duration) || cancellationToken.IsCancellationRequested)
        {
            return (CoarseDelayAsync(duration, cancellationToken), WaitPrimitive.NotApplicable);
        }

        var timer = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, CreateWaitableTimerHighResolution, TimerAllAccess);
        // Negative is relative, in 100 ns units.
        var dueTime = -Math.Max(1L, duration.Ticks);
        if (timer.IsInvalid || !SetWaitableTimer(timer, in dueTime, 0, IntPtr.Zero, IntPtr.Zero, false))
        {
            // Older Windows refuses the flag: an ordinary delay, a tick long at worst.
            timer.Dispose();
            return (CoarseDelayAsync(duration, cancellationToken), WaitPrimitive.DelayFallback);
        }

        return (WaitAsync(timer, cancellationToken), WaitPrimitive.HighResolution);
    }

    /// <summary>
    /// A wait on the ordinary timer, <see cref="Task.Delay(TimeSpan, CancellationToken)"/>, rounded UP to whole milliseconds, so the
    /// timer is never asked for less than the wait. <c>Task.Delay</c> drops the fraction (<c>(long)TotalMilliseconds</c> in .NET's
    /// <c>Task.cs</c>; its documentation does not say so): a wait under one millisecond was over before it began, which a loop of
    /// such waits turns into a spin, and 10.7 ms waited 10 (#2081). The timer itself still counts whole milliseconds on a
    /// millisecond clock, so a wait can end up to a millisecond either side of what it asked (a 1 ms <c>Task.Delay</c> has been
    /// seen to end almost at once), and later still on Windows unless the timer resolution is raised.
    /// </summary>
    internal static Task CoarseDelayAsync(TimeSpan duration, CancellationToken cancellationToken)
        => CoarseDelayAsync(duration, TimeProvider.System, cancellationToken);

    /// <inheritdoc cref="CoarseDelayAsync(TimeSpan, CancellationToken)"/>
    /// <param name="duration">How long to wait at least.</param>
    /// <param name="timeProvider">Whose clock the wait is on: <see cref="TimeProvider.System"/>, or a test's fake one.</param>
    /// <param name="cancellationToken">Ends the wait cancelled.</param>
    internal static Task CoarseDelayAsync(TimeSpan duration, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        // A part of a millisecond makes a whole one more. Zero, a negative and the infinite duration are whole already, and are
        // left for Task.Delay to take as it does.
        var past = duration.Ticks % TimeSpan.TicksPerMillisecond;
        var whole = past > 0 ? duration + TimeSpan.FromTicks(TimeSpan.TicksPerMillisecond - past) : duration;
        return Task.Delay(whole, timeProvider, cancellationToken);
    }

    /// <summary>
    /// Waits for the armed <paramref name="timer"/>, then unregisters the wait and closes the timer, in that order and on every
    /// path: all the clean-up runs here, after the await, so neither a firing nor a cancellation races it.
    /// </summary>
    private static async Task WaitAsync(SafeWaitHandle timer, CancellationToken cancellationToken)
    {
        // Disposed last: closing the handle cancels a timer that has not fired. The registration holds its own reference to
        // the handle until it is unregistered, so the close never pulls a handle out from under the wait thread.
        using var handle = new TimerWaitHandle(timer);
        // Asynchronous continuations: a cancellation never runs the waiter's code on the thread that cancelled.
        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = ThreadPool.UnsafeRegisterWaitForSingleObject(handle,
            static (state, _) => (state as TaskCompletionSource)?.TrySetResult(), fired, Timeout.Infinite, executeOnlyOnce: true);
        try
        {
            using (cancellationToken.UnsafeRegister(static (state, token) => (state as TaskCompletionSource)?.TrySetCanceled(token), fired))
            {
                await fired.Task.ConfigureAwait(false);
            }
        }
        finally
        {
            wait.Unregister(null);
        }
    }

    /// <summary>A waitable timer as a <see cref="WaitHandle"/>, which is what the thread pool waits on.</summary>
    private sealed class TimerWaitHandle : WaitHandle
    {
        public TimerWaitHandle(SafeWaitHandle timer) => SafeWaitHandle = timer;
    }

    /// <summary>
    /// Which primitive a wait went through (<see cref="Arm"/>): what a test asserts instead of timing the wait against the
    /// wall clock, which a loaded machine moves whatever the code does (#2031).
    /// </summary>
    internal enum WaitPrimitive
    {
        /// <summary>
        /// Not a wait the high-resolution timer serves, so it took the ordinary path: an off-Windows system, a duration that
        /// is zero, negative or past <see cref="PreciseUpTo"/>, a token already cancelled, or (for a
        /// <see cref="HighResolutionTimer"/>) a periodic timer or one not yet armed.
        /// </summary>
        NotApplicable,

        /// <summary>A <c>CREATE_WAITABLE_TIMER_HIGH_RESOLUTION</c> timer was made, set and waited on.</summary>
        HighResolution,

        /// <summary>The wait is one the timer serves but it could not be made or set (Windows before 10 1803), so the ordinary timer (<see cref="CoarseDelayAsync(TimeSpan, CancellationToken)"/>).</summary>
        DelayFallback,
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeWaitHandle CreateWaitableTimerExW(IntPtr attributes, IntPtr name, uint flags, uint desiredAccess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWaitableTimer(SafeWaitHandle timer, in long dueTime, int period, IntPtr completionRoutine, IntPtr argument,
        [MarshalAs(UnmanagedType.Bool)] bool resume);
}

using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging;

/// <summary>
/// <see cref="Parallel.For(int, int, Action{int})"/>, rethrowing a failing body's OWN exception, with its own
/// stack, instead of the <see cref="AggregateException"/> Parallel.For wraps it in.
/// </summary>
/// <remarks>
/// A document open walks its channels, and each walk its bands, in parallel. A channel whose statistics cannot
/// be taken throws <see cref="InvalidOperationException"/>, and the viewer shows that message as the reason a
/// file did not open. Wrapped, the reason read "One or more errors occurred", once per channel: the same
/// failure, told worse than the one-walk-at-a-time code told it. When several bodies fail they fail alike, so
/// the first recorded is the one rethrown.
/// <para><b>In the work on one of many pictures a loop takes no more than that one's part of the threads</b> (<see cref="SideBySide.ThreadsHere"/>), which a bare Parallel.For does not know of: a
/// loop that such work may reach goes through here (<c>NoLoopInTheWorkOnALightTakesMoreThanItsThreads</c>).</para>
/// </remarks>
internal static class ParallelFor
{
    public static void Run(int count, Action<int> body) => Run(count, -1, body);

    private static int Threads(int wanted) => SideBySide.ThreadsHere is > 0 and var here ? wanted < 0 ? here : Math.Min(wanted, here) : wanted;

    /// <summary>
    /// <see cref="Run(int, Action{int})"/> with at most <paramref name="maxDegreeOfParallelism"/> bodies at once; -1 is
    /// as many as the scheduler runs, as there.
    /// </summary>
    public static void Run(int count, int maxDegreeOfParallelism, Action<int> body, CancellationToken cancellationToken = default)
    {
        var threads = Threads(maxDegreeOfParallelism);
        if (threads == 1)
        {
            for (var i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                body(i);
            }
            return;
        }
        try
        {
            Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = cancellationToken }, body);
        }
        catch (AggregateException wrapped) when (wrapped.InnerExceptions.Count > 0)
        {
            ExceptionDispatchInfo.Capture(wrapped.InnerExceptions[0]).Throw();
        }
    }

    /// <summary><see cref="Run(int, Action{int})"/> for a body that wants something to work with: <paramref name="make"/> makes one for each thread that takes part.</summary>
    public static void Run<TTool>(int count, Func<TTool> make, Action<int, TTool> body)
    {
        var threads = Threads(-1);
        if (threads == 1)
        {
            var own = make();
            for (var i = 0; i < count; i++)
            {
                body(i, own);
            }
            return;
        }
        try
        {
            Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = threads }, make, (i, _, own) =>
            {
                body(i, own);
                return own;
            }, static _ => { });
        }
        catch (AggregateException wrapped) when (wrapped.InnerExceptions.Count > 0)
        {
            ExceptionDispatchInfo.Capture(wrapped.InnerExceptions[0]).Throw();
        }
    }

    /// <summary>
    /// <see cref="Run(int, Action{int})"/> for a body that awaits. On one thread the next one is begun when the one before has ended. .NET tells no listener that a Parallel.ForAsync is begun, so the guard
    /// of these loops does not notice a bare one.
    /// </summary>
    public static async Task RunAsync(int count, Func<int, CancellationToken, ValueTask> body, CancellationToken cancellationToken = default)
    {
        var threads = Threads(-1);
        if (threads == 1)
        {
            for (var i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await body(i, cancellationToken);
            }
            return;
        }
        await Parallel.ForAsync(0, count, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = cancellationToken }, body);
    }

    /// <summary>
    /// <paramref name="body"/> over [0, <paramref name="count"/>) in contiguous bands, a few per core, each given as its first
    /// index and one past its last: for a kernel whose rows are independent, so a band's set-up (a stackalloc, a span) is paid
    /// once a band rather than once a row. A kernel that only GATHERS into its own row, as a stack's fold does, gives the same
    /// bits in bands as in one walk, since no output pixel's sum changes order.
    /// </summary>
    public static void RunBands(int count, Action<int, int> body)
    {
        if (count <= 0)
        {
            return;
        }

        var bands = Math.Min(count, Environment.ProcessorCount * 4);
        Run(bands, b => body((int)((long)b * count / bands), (int)((long)(b + 1) * count / bands)));
    }
}

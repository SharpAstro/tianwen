using System;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The stop path of <see cref="ContainedStepWorkerLauncher"/> against a real child: kill and bounded wait; the child's own pid, which it prints first, proves the process is gone. Real
/// process, so out of the default run (Heavy); it never spins, it waits on the child's own output and on its exit.
/// </summary>
[Trait("Category", "Heavy")]
public sealed class ContainedStepWorkerLauncherStopTests
{
    [Fact(Timeout = 60_000)]
    public async Task StopKillsASleepingWorkerAndReturnsPromptly()
    {
        var test = TestContext.Current.CancellationToken;
        var (program, arguments) = OperatingSystem.IsWindows()
            ? ("pwsh", ImmutableArray.Create("-NoProfile", "-NonInteractive", "-Command", "$PID; 1..200 | ForEach-Object { \"line $_\" }; Start-Sleep -Seconds 120"))
            : ("sh", ImmutableArray.Create("-c", "echo $$; i=0; while [ $i -lt 200 ]; do echo line; i=$((i+1)); done; sleep 120"));
        var launcher = new ContainedStepWorkerLauncher();
        var sawFirstLine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var returned = false;
        var lateLines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var inFlight = 0;
        // A timed wait on an event nobody sets: a slow consumer that sleeps, never spins.
        using var never = new ManualResetEventSlim(false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(test);

        var run = launcher.RunAsync(new StepWorkerLaunch(program, arguments, MemoryBudgetBytes: 1L << 30), line =>
        {
            Interlocked.Increment(ref inFlight);
            try
            {
                // The launcher promises its readers are drained before the call returns: a line after that is a late one.
                if (Volatile.Read(ref returned))
                {
                    lateLines.Enqueue(line);
                }

                var isFirst = lines.IsEmpty;
                lines.Enqueue(line);
                sawFirstLine.TrySetResult();
                if (!isFirst)
                {
                    // The child printed a backlog the pipe still holds when it is killed; a slow consumer keeps the reader busy on it
                    // (200 lines, 20 ms each, inside the stop's grace), so a launcher that did not drain would return with the reader
                    // still delivering lines: in flight at the check below, or late.
                    never.Wait(TimeSpan.FromMilliseconds(20));
                }
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }, stop.Token);

        // The child is up once it has said so; the stop then has a live process tree to end.
        await sawFirstLine.Task.WaitAsync(TimeSpan.FromSeconds(30), test);
        var clock = Stopwatch.StartNew();
        await stop.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(run);
        Volatile.Write(ref returned, true);

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30), "a stop ends the child, it does not wait out its sleep");
        // The first line is the child's pid: the process it names must be gone, not merely abandoned by the launcher.
        lines.TryPeek(out var first).ShouldBeTrue();
        var pid = int.Parse(first.Trim());
        Volatile.Read(ref inFlight).ShouldBe(0, "the readers are drained before the stop returns: no callback may still be running");
        lateLines.ShouldBeEmpty("no line may be reported after the stop returned: the readers are drained first");
        var alive = IsAlive(pid);
        alive.ShouldBeFalse($"the worker (pid {pid}) is still running after the stop returned");
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            // No process has that id any more.
            return false;
        }
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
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
    // The child's backlog after its pid line; the pipe holds it when the child is killed.
    private const int Backlog = 50;

    // What the consumer spends on each backlog line: Backlog lines take about a second to deliver, far longer than the stop's
    // kill and exit (tens of ms) and far shorter than its grace (10 s), so only a launcher that waits for its readers sees them all.
    private static readonly TimeSpan PerLine = TimeSpan.FromMilliseconds(20);

    [Fact(Timeout = 60_000)]
    public async Task StopKillsASleepingWorkerAndDrainsItsBacklogBeforeReturning()
    {
        var test = TestContext.Current.CancellationToken;
        using var folders = new TempFolders();
        var folder = folders.Create("stop-test-").FullName;
        var marker = Path.Combine(folder, "backlog-written");
        // The child prints its pid, then the backlog, then creates the marker: only then is the backlog certainly in the pipe.
        var (program, arguments) = OperatingSystem.IsWindows()
            ? ("pwsh", ImmutableArray.Create("-NoProfile", "-NonInteractive", "-Command",
                $"$PID; 1..{Backlog} | ForEach-Object {{ \"line $_\" }}; New-Item -ItemType File -Path '{marker}' | Out-Null; Start-Sleep -Seconds 120"))
            : ("sh", ImmutableArray.Create("-c",
                $"echo $$; i=0; while [ $i -lt {Backlog} ]; do echo line; i=$((i+1)); done; : > '{marker}'; sleep 120"));

        var markerWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(folder, Path.GetFileName(marker)) { EnableRaisingEvents = true };
        watcher.Created += (_, _) => markerWritten.TrySetResult();
        watcher.Renamed += (_, _) => markerWritten.TrySetResult();

        var launcher = new ContainedStepWorkerLauncher();
        var lines = new ConcurrentQueue<string>();
        var lateLines = new ConcurrentQueue<string>();
        var returned = false;
        var inFlight = 0;
        var sawFirstLine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The consumer is held on the first line until the stop has been asked, so the reader cannot drain the pipe before the kill;
        // a timed wait on an event the test sets, never a spin.
        using var release = new ManualResetEventSlim(false);
        // Never set: each backlog line waits out PerLine on it (a timed wait on an event, never a spin), so setting release does
        // not let the backlog through at full speed.
        using var slow = new ManualResetEventSlim(false);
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
                // First line: held until the stop is asked. Backlog lines: PerLine each on an event nothing sets, so after the stop the
                // reader is still working through the backlog well after the child is gone.
                if (isFirst)
                {
                    release.Wait(TimeSpan.FromSeconds(30));
                }
                else
                {
                    slow.Wait(PerLine);
                }
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }, stop.Token);

        try
        {
            await sawFirstLine.Task.WaitAsync(TimeSpan.FromSeconds(30), test);
            await markerWritten.Task.WaitAsync(TimeSpan.FromSeconds(30), test);
        }
        catch
        {
            // A wait above failed: stop the child, free the parked consumer and wait for the run, so neither outlives the test.
            await stop.CancelAsync();
            release.Set();
            await run.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }

        var clock = Stopwatch.StartNew();
        await stop.CancelAsync();
        release.Set();

        await Should.ThrowAsync<OperationCanceledException>(run);
        Volatile.Write(ref returned, true);

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30), "a stop ends the child, it does not wait out its sleep");
        // The first line is the child's pid: the process it names must be gone, not merely abandoned by the launcher.
        lines.TryPeek(out var first).ShouldBeTrue();
        var pid = int.Parse(first.Trim());
        // Everything the child wrote reached the callback before the stop returned: the pid and the whole backlog. A launcher that
        // skipped the drain returns while the reader is still working through the backlog, and fails here.
        lines.Count.ShouldBe(1 + Backlog, "the readers are drained before the stop returns: every line the child wrote is delivered");
        Volatile.Read(ref inFlight).ShouldBe(0, "no callback may still be running");
        lateLines.ShouldBeEmpty("no line may be reported after the stop returned");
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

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
/// The stop path of <see cref="ContainedStepWorkerLauncher"/> against a real child: kill, bounded wait, reader drain. Real
/// process, so out of the default run (Heavy); it never spins, it waits on the child's own output and on its exit.
/// </summary>
[Trait("Category", "Heavy")]
public sealed class ContainedStepWorkerLauncherStopTests
{
    [Fact(Timeout = 60_000)]
    public async Task StopKillsASleepingWorkerAndReturnsOnceItsOutputIsDrained()
    {
        var test = TestContext.Current.CancellationToken;
        var (program, arguments) = OperatingSystem.IsWindows()
            ? ("pwsh", ImmutableArray.Create("-NoProfile", "-NonInteractive", "-Command", "'started'; Start-Sleep -Seconds 120"))
            : ("sh", ImmutableArray.Create("-c", "echo started; sleep 120"));
        var launcher = new ContainedStepWorkerLauncher();
        var sawFirstLine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(test);

        var run = launcher.RunAsync(new StepWorkerLaunch(program, arguments, MemoryBudgetBytes: 1L << 30), line =>
        {
            lines.Enqueue(line);
            sawFirstLine.TrySetResult();
        }, stop.Token);

        // The child is up once it has said so; the stop then has a live process tree to end.
        await sawFirstLine.Task.WaitAsync(TimeSpan.FromSeconds(30), test);
        var clock = Stopwatch.StartNew();
        await stop.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(run);

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30), "a stop ends the child, it does not wait out its sleep");
        lines.ShouldContain("started");
        var countAtReturn = lines.Count;
        await Task.Yield();
        lines.Count.ShouldBe(countAtReturn, "no line is reported after the stop has returned");
    }
}

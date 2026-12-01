using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Node.Lib.Processes;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>What one worker process is started with.</summary>
/// <param name="ProgramPath">The program that has the <c>workbench step</c> verb (<c>tianwen</c>).</param>
/// <param name="Arguments">The arguments after it, one entry each (never a command line to split).</param>
/// <param name="MemoryBudgetBytes">The RAM the step was told to plan to; the process is held to more than this.</param>
public sealed record StepWorkerLaunch(string ProgramPath, ImmutableArray<string> Arguments, long MemoryBudgetBytes);

/// <summary>How a worker process ended.</summary>
/// <param name="ExitCode">Its exit code.</param>
/// <param name="StderrTail">The last lines it wrote to stderr, oldest first.</param>
/// <param name="NotHeld">The limits it was asked to be held to that did not hold, in words; empty when all did.</param>
public sealed record StepWorkerExit(int ExitCode, ImmutableArray<string> StderrTail, ImmutableArray<string> NotHeld)
{
    // 0xC0000017 STATUS_NO_MEMORY and 0xC000012D STATUS_COMMITMENT_LIMIT (a Windows job's memory ceiling), 137 (SIGKILL, the
    // cgroup's out-of-memory kill), 0xE0434352 (an unhandled .NET exception, only counted with an OutOfMemory line on stderr).
    private const int NoMemory = unchecked((int)0xC0000017);
    private const int CommitmentLimit = unchecked((int)0xC000012D);
    private const int Killed = 137;
    private const int ManagedException = unchecked((int)0xE0434352);

    /// <summary>True when the exit is what the memory ceiling, or the process running out of memory, leaves.</summary>
    public bool IsOutOfMemory
        => ExitCode is NoMemory or CommitmentLimit or Killed
            || (ExitCode == ManagedException && StderrTail.Any(static line => line.Contains("OutOfMemory", StringComparison.OrdinalIgnoreCase)));
}

/// <summary>
/// Starts the worker process of a step and tells how it ended. The seam of worker mode: the real one holds the process down
/// through Node.Lib's <c>ContainedProcess</c>, a test's is a fake that scripts the lines and the exit.
/// </summary>
public interface IStepWorkerLauncher
{
    /// <summary>
    /// Runs the worker to its end, handing each line of its stdout to <paramref name="stdoutLine"/> as it comes. When
    /// <paramref name="cancellationToken"/> is cancelled the process is stopped, its exit awaited, and the call ends with an
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    Task<StepWorkerExit> RunAsync(StepWorkerLaunch launch, Action<string> stdoutLine, CancellationToken cancellationToken);
}

/// <summary>The worker program could not be started (it is missing, or not runnable).</summary>
public sealed class StepWorkerStartException(string programPath, Exception inner)
    : Exception($"the worker program '{programPath}' could not be started: {inner.Message}", inner)
{
    /// <summary>The program that was to be started.</summary>
    public string ProgramPath { get; } = programPath;
}

/// <summary>The worker on <see cref="ContainedProcess"/>: held down, and never outliving this process.</summary>
public sealed class ContainedStepWorkerLauncher(ITimeProvider? timeProvider = null) : IStepWorkerLauncher
{
    // How long a stopped worker is given to be gone, and its output to drain, before the job's close ends it anyway.
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(10);

    private readonly ITimeProvider _clock = timeProvider ?? SystemTimeProvider.Instance;

    private const int StderrLines = 20;

    // The UI keeps two cores: a hard cap of the machine's cores less two, as a percent of the whole machine (never below 50 %, so a
    // two-core machine still gets its step done, and never above 90 %). A step is a long, many-threaded job, and what a person sees
    // of the app is its render and input threads; leaving them cores is what keeps the window answering while a step runs.
    internal static double CpuCapPercentFor(int processorCount)
        => Math.Clamp(100.0 * (processorCount - 2) / Math.Max(processorCount, 1), 50, 90);

    // The told budget is what the step plans its working set to; the runtime, the image planes outside the plan and the GC's slack
    // come on top, so the ceiling is a quarter more, and at least a gibibyte more, than what the step was told.
    internal static long CeilingFor(long budgetBytes)
        => budgetBytes + Math.Max(1L << 30, budgetBytes / 4);

    /// <inheritdoc />
    public async Task<StepWorkerExit> RunAsync(StepWorkerLaunch launch, Action<string> stdoutLine, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(stdoutLine);
        var start = new ProcessStartInfo(launch.ProgramPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in launch.Arguments)
        {
            start.ArgumentList.Add(argument);
        }

        ContainedProcess contained;
        try
        {
            contained = ContainedProcess.Start(start, new ProcessLimits
            {
                Background = true,
                EfficiencyCores = true,
                CpuCapPercent = CpuCapPercentFor(Environment.ProcessorCount),
                MemoryMaxBytes = CeilingFor(launch.MemoryBudgetBytes),
                DiesWithParent = true,
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
        {
            // The program is gone (or not runnable) between the app's start and this step: a refusal naming it, never a crash.
            throw new StepWorkerStartException(launch.ProgramPath, ex);
        }

        using var _ = contained;
        var notHeld = contained.Report.Outcomes.Where(static outcome => outcome.Status != LimitStatus.Applied).Select(static outcome => outcome.ToString()).ToImmutableArray();
        var tail = new Queue<string>(StderrLines);
        var stdout = PumpAsync(contained.StandardOutput, stdoutLine);
        var stderr = PumpAsync(contained.StandardError, line =>
        {
            lock (tail)
            {
                if (tail.Count == StderrLines)
                {
                    tail.Dequeue();
                }

                tail.Enqueue(line);
            }
        });
        try
        {
            // ContainedProcess's own wait, never contained.Process.WaitForExitAsync: on Windows that races the launch's exit
            // watchers for Process.Exited, whose handlers the BCL adds without a lock, so it could miss the exit for good (Node.Lib#11).
            await contained.WaitForExitAsync(cancellationToken);
            await Task.WhenAll(stdout, stderr);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stop: kill the tree (the job's kill-on-close does it on Windows; Unix needs the explicit kill), then wait for the exit
            // itself rather than poll for it, bounded so a handle that cannot be waited on cannot hold the stop.
            try
            {
                contained.Process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already gone.
            }

            // The readers end with the pipes; they are awaited (bounded the same way) so a fault is observed and no line is
            // reported after this call has returned.
            using var grace = _clock.CancelAfter(StopGrace);
            try
            {
                await contained.WaitForExitAsync(grace.Token);
                await Task.WhenAll(stdout, stderr).WaitAsync(grace.Token);
            }
            catch (OperationCanceledException)
            {
                // The dispose below closes the job, which ends the child all the same.
            }
            catch (IOException)
            {
                // A pipe closed under its reader.
            }

            throw;
        }

        string[] last;
        lock (tail)
        {
            last = [.. tail];
        }

        return new StepWorkerExit(contained.Process.ExitCode, [.. last], notHeld);
    }

    private static async Task PumpAsync(Stream? stream, Action<string> line)
    {
        if (stream is null)
        {
            return;
        }

        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync() is { } text)
        {
            line(text);
        }
    }
}

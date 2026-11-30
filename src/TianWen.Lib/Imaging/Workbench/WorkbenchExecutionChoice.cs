using System;
using System.IO;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>What <see cref="WorkbenchExecutionChoice.Choose"/> decided, and a sentence for the log saying why.</summary>
/// <param name="Setting">The runner's execution setting.</param>
/// <param name="Note">Why this mode: for a worker the program and the budget, for in-process what is missing.</param>
public readonly record struct WorkbenchExecutionDecision(StepExecutionSetting Setting, string Note);

/// <summary>
/// Picks how an app runs its steps, once at start: in a contained worker (<c>tianwen workbench step</c>, the CLI shipped beside the
/// app) where the program is there and the host can start processes, else in this process. Pure (the file test and the RAM figure are
/// arguments), so a test needs no process.
/// </summary>
public static class WorkbenchExecutionChoice
{
    /// <summary>
    /// The fraction of this computer's RAM a worker is told to plan to. A budget is a plan, not a cap: the app, the OS, the GPU's
    /// shared memory and the file cache keep the other half, so a stack never plans the machine into swap. Node.Lib's memory ceiling
    /// sits above it as the backstop. W11 measures other fractions; this is the default until it does.
    /// </summary>
    public const double DefaultBudgetFraction = 0.5;

    /// <summary>The file name of the program that has the worker verb, on this OS.</summary>
    public static string ProgramFileName => OperatingSystem.IsWindows() ? "tianwen.exe" : "tianwen";

    /// <summary>The budget for <paramref name="totalBytes"/> of RAM: <see cref="DefaultBudgetFraction"/> of it.</summary>
    public static long BudgetFor(long totalBytes) => Math.Max(1L << 28, (long)(totalBytes * DefaultBudgetFraction));

    /// <summary>
    /// Chooses the mode.
    /// </summary>
    /// <param name="baseDirectory">The app's own directory, where the program is looked for and nowhere else.</param>
    /// <param name="totalBytes">The RAM measured once at start (<see cref="MemoryBudget.TotalBytes"/> of <see cref="MemoryBudget.Unstated"/>).</param>
    /// <param name="canStartProcesses">False for a host that cannot start a process (the web host).</param>
    /// <param name="fileExists">Whether a file exists.</param>
    public static WorkbenchExecutionDecision Choose(string baseDirectory, long totalBytes, bool canStartProcesses, Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(fileExists);
        if (!canStartProcesses)
        {
            return new(StepExecutionSetting.InProcess, "Steps run in this process: this host cannot start a worker process.");
        }

        var program = Path.Combine(baseDirectory, ProgramFileName);
        if (!fileExists(program))
        {
            return new(StepExecutionSetting.InProcess,
                $"Steps run in this process: the worker program {ProgramFileName} is not beside this app ({baseDirectory}), so the app can stay slow while a step runs.");
        }

        var budget = BudgetFor(totalBytes);
        return new(StepExecutionSetting.InWorker(program, budget),
            $"Steps run in a contained worker, {program}, told to plan to {budget >> 20} MiB ({DefaultBudgetFraction:P0} of {totalBytes >> 20} MiB).");
    }
}

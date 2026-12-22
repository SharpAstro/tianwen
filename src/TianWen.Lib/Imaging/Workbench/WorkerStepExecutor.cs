using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>How the runner runs a step that writes files.</summary>
public enum StepExecutionMode
{
    /// <summary>In this process, by <see cref="StepExecution"/>: the default, and the only one tests and the web host use.</summary>
    InProcess,

    /// <summary>In a worker process (<c>tianwen workbench step</c>) held down by Node.Lib's <c>ContainedProcess</c>, so the app stays
    /// responsive while the step uses the machine.</summary>
    Worker,
}

/// <summary>
/// The runner's one step-execution setting: <see cref="InProcess"/> or a worker. There is no second code path in an operation: the
/// worker reaches the same <see cref="StepExecution"/> routine, in its own process.
/// </summary>
public sealed record StepExecutionSetting
{
    /// <summary>The default: every step in this process.</summary>
    public static StepExecutionSetting InProcess { get; } = new();

    /// <summary>What this setting says.</summary>
    public StepExecutionMode Mode { get; private init; } = StepExecutionMode.InProcess;

    /// <summary>The program that has the <c>workbench step</c> verb; empty for <see cref="StepExecutionMode.InProcess"/>.</summary>
    public string ProgramPath { get; private init; } = string.Empty;

    /// <summary>The RAM each worker is told to plan to, in bytes (<see cref="Stacking.MemoryBudget"/>).</summary>
    public long MemoryBudgetBytes { get; private init; }

    /// <summary>What starts a worker; set for <see cref="StepExecutionMode.Worker"/>, which only <see cref="InWorker"/> makes.</summary>
    public IStepWorkerLauncher? Launcher { get; private init; }

    /// <summary>Each step that writes files runs as <c>workbench step</c> of <paramref name="programPath"/>, told to plan to
    /// <paramref name="memoryBudgetBytes"/>; <paramref name="launcher"/> null starts it contained (<see cref="ContainedStepWorkerLauncher"/>).</summary>
    public static StepExecutionSetting InWorker(string programPath, long memoryBudgetBytes, IStepWorkerLauncher? launcher = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(programPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(memoryBudgetBytes);
        return new StepExecutionSetting
        {
            Mode = StepExecutionMode.Worker,
            ProgramPath = programPath,
            MemoryBudgetBytes = memoryBudgetBytes,
            Launcher = launcher ?? new ContainedStepWorkerLauncher(),
        };
    }
}

/// <summary>
/// Runs one step in a worker process: writes the request beside the run's staging, makes every in-memory input a file, starts the
/// worker, maps its NDJSON to the run's progress and log, and gives back what <see cref="StepExecution.RunAsync"/> would have, so
/// the runner stages and commits around it exactly as it does in process.
/// </summary>
internal sealed class WorkerStepExecutor(StepExecutionSetting setting, StepStore store)
{
    private int _notHeldSaid;

    public async ValueTask<StepRunResult> RunAsync(IOperation operation, string canonicalSettings, IReadOnlyList<OperationInput> inputs,
        IReadOnlyList<StepOutputs> outputs, Action<string>? say, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var id = operation.Description.Id;
        using var work = store.Work();
        var request = new StepRequest
        {
            Operation = id,
            Settings = canonicalSettings,
            LogLevel = StepLogLevel.Detailed,
            MemoryBudgetBytes = setting.MemoryBudgetBytes,
        };
        for (var i = 0; i < inputs.Count; i++)
        {
            // A derived input (a crop) has no file; the child reads files only, so it is written here, never run in process.
            // One that keeps its input's path (a solve's solution laid on the file) is written too: the file alone lacks the
            // derivation. The maps a step reads of an input go with it, to the bit, so the child is handed what a run in this
            // process is: the sidecars beside the original, or the cut a crop makes of them.
            // A folder a Grade step went over carries its finding across too (#2649).
            request.InputGrades.Add(inputs[i].GradesPath ?? string.Empty);
            // And the project's masters folder, so the child builds into and reads from the one the steps share (#2567).
            request.InputMasters.Add(inputs[i].MastersFolder ?? string.Empty);
            if (inputs[i].Path is { } path && !inputs[i].IsDerived)
            {
                request.Inputs.Add(path);
                continue;
            }

            if (!inputs[i].TryRead(out var image, out var wcs, out var refusal))
            {
                return StepRunResult.Of(OperationOutcome.BadInput(refusal));
            }

            var staged = Path.Combine(work.Folder, $"input-{i}.fits");
            image.WriteToFitsFile(staged, wcs);
            foreach (var map in Enum.GetValues<MasterMap>())
            {
                inputs[i].WriteMapBeside(staged, map, image.Width, image.Height, exactly: true);
            }

            request.Inputs.Add(staged);
        }

        foreach (var place in outputs)
        {
            request.Outputs.Add(new StepRequestOutput { Path = place.Path, Extra = new Dictionary<string, string>(place.Extra, StringComparer.Ordinal) });
        }

        var requestFile = Path.Combine(work.Folder, "request.json");
        await File.WriteAllTextAsync(requestFile, StepWorkerProtocol.Write(request), new UTF8Encoding(false), cancellationToken);

        StepLine? last = null;
        void OnLine(string text)
        {
            if (!StepWorkerProtocol.TryRead(text, out var line))
            {
                return;
            }

            switch (line.Kind)
            {
                case StepLineKind.Progress:
                    if (line.Fraction is { } fraction)
                    {
                        progress?.Report(fraction);
                    }
                    else if (line.AsProgress is { } phase && progress is IStepReports phases)
                    {
                        phases.Detail(phase);
                    }

                    break;
                case StepLineKind.Log:
                    Say(say, progress, line.Level, line.Text);
                    break;
                case StepLineKind.Result or StepLineKind.Refusal:
                    last = line;
                    break;
            }
        }

        var launcher = setting.Launcher ?? throw new InvalidOperationException("a worker setting without a launcher: build it through StepExecutionSetting.InWorker");
        StepWorkerExit exit;
        try
        {
            exit = await launcher.RunAsync(
                new StepWorkerLaunch(setting.ProgramPath, ["workbench", "step", requestFile, "--memory-budget", setting.MemoryBudgetBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)], setting.MemoryBudgetBytes),
                OnLine, cancellationToken);
        }
        catch (StepWorkerStartException ex)
        {
            return StepRunResult.Of(OperationOutcome.Failed($"'{id}' could not run: {ex.Message}"));
        }

        if (!exit.NotHeld.IsDefaultOrEmpty && Interlocked.Exchange(ref _notHeldSaid, 1) == 0)
        {
            Say(say, progress, StepLogLevel.Normal, "the worker process is not held to every limit asked for: " + string.Join("; ", exit.NotHeld));
        }

        if (last is { Kind: StepLineKind.Result } result && exit.ExitCode == StepWorker.ExitResult)
        {
            return new StepRunResult(OperationOutcome.Done,
                [.. result.Results.Select(static line => new NamedResult(line.Name, line.File, [.. line.Companions]))]);
        }

        if (last is { Kind: StepLineKind.Refusal } refused)
        {
            return StepRunResult.Of(new OperationOutcome(refused.Failure is OperationFailure.None ? OperationFailure.Failed : refused.Failure, refused.Text));
        }

        if (last is { Kind: StepLineKind.Result })
        {
            return StepRunResult.Of(OperationOutcome.Failed($"'{id}' reported a result, but its worker process then ended with exit code {exit.ExitCode}"));
        }

        // No closing line: the process died (a crash, the memory ceiling) or was ended from outside.
        var cause = exit.IsOutOfMemory
            ? $"'{id}' ran out of memory in its worker process (exit code {exit.ExitCode}); it was told to plan to {FormatBytes(setting.MemoryBudgetBytes)}"
            : $"'{id}' ended its worker process with exit code {exit.ExitCode} and no result";
        var tail = exit.StderrTail.IsDefaultOrEmpty ? string.Empty : "; its last lines: " + string.Join(" | ", exit.StderrTail);
        return StepRunResult.Of(OperationOutcome.Failed(cause + tail));
    }

    // A line of the worker's log: to the run's leveled log when it has one, else to the step's say.
    private static void Say(Action<string>? say, IProgress<double>? progress, StepLogLevel level, string text)
    {
        if (progress is IStepReports reports)
        {
            reports.Line(level, text);
        }
        else
        {
            say?.Invoke(text);
        }
    }

    private static string FormatBytes(long bytes)
        => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.#} GiB" : $"{bytes / (double)(1L << 20):0.#} MiB";
}

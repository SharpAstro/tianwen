using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>
/// Runs one step from a <see cref="StepRequest"/> and tells what happens as NDJSON (<see cref="StepLine"/>): the body of
/// <c>tianwen workbench step</c>. The step is run by <see cref="StepExecution"/>, the routine the runner calls too.
/// </summary>
public static class StepWorker
{
    /// <summary>The step gave its result.</summary>
    public const int ExitResult = 0;

    /// <summary>The step gave nothing: the operation refused, or failed.</summary>
    public const int ExitRefused = 1;

    /// <summary>The worker could not run the step: the request is unreadable or names no such operation, or something threw.</summary>
    public const int ExitBroken = 2;

    /// <summary>The step was cancelled.</summary>
    public const int ExitCancelled = 130;

    /// <summary>
    /// Runs the request in <paramref name="requestText"/> and writes its lines to <paramref name="output"/>. The last line is the
    /// result or the refusal; the exit code says which.
    /// </summary>
    /// <param name="requestText">The request file's text.</param>
    /// <param name="operations">The operations a request can name.</param>
    /// <param name="output">Where the lines go, one a line, flushed at each.</param>
    /// <param name="memoryBudgetBytes">A budget stated on the command line; it wins over the request's.</param>
    /// <param name="cancellationToken">Ends the step.</param>
    public static async Task<int> RunAsync(string requestText, OperationCatalog operations, TextWriter output, long? memoryBudgetBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operations);
        ArgumentNullException.ThrowIfNull(output);
        var writer = new Lines(output);
        try
        {
            if (!StepWorkerProtocol.TryReadRequest(requestText, out var request, out var unreadable))
            {
                return writer.Close(StepLine.OfRefusal(OperationFailure.Failed, unreadable), ExitBroken);
            }

            writer.Level = request.LogLevel;
            if (!operations.TryGet(request.Operation, out var operation))
            {
                return writer.Close(StepLine.OfRefusal(OperationFailure.Failed, $"there is no operation '{request.Operation}'"), ExitBroken);
            }

            if (!operation.TryReadSettings(request.Settings, out var settings, out var settingsRefusal))
            {
                return writer.Close(StepLine.OfRefusal(OperationFailure.Input, settingsRefusal), ExitRefused);
            }

            if (request.Inputs.Count == 0 || request.Inputs.Any(string.IsNullOrEmpty))
            {
                return writer.Close(StepLine.OfRefusal(OperationFailure.Input, "the step request names no input, or an empty one"), ExitBroken);
            }

            if (request.Outputs.Count == 0 || request.Outputs.Any(static place => string.IsNullOrEmpty(place.Path)))
            {
                return writer.Close(StepLine.OfRefusal(OperationFailure.Input, "the step request names no place for its result, or an empty one"), ExitBroken);
            }

            var inputs = request.Inputs
                .Select((path, i) =>
                {
                    var input = OperationInput.FromFile(path);
                    if (i < request.InputMasters.Count && request.InputMasters[i] is { Length: > 0 } masters)
                    {
                        input = input.WithMastersFolder(masters);
                    }

                    return i < request.InputGrades.Count && request.InputGrades[i] is { Length: > 0 } grades ? input.WithGrades(grades) : input;
                })
                .ToList();
            var outputs = request.Outputs
                .Select(static place => new StepOutputs(place.Path) { Extra = place.Extra.ToImmutableDictionary(StringComparer.Ordinal) })
                .ToList();

            using var budget = MemoryBudget.Scope(new MemoryBudget(memoryBudgetBytes ?? request.MemoryBudgetBytes));
            var ran = await StepExecution.RunAsync(operation, settings, inputs, outputs, writer.Say, writer, cancellationToken);
            var outcome = ran.Outcome;
            if (outcome.Succeeded && MissingResult(operation, outputs, ran.Named) is { } missing)
            {
                outcome = OperationOutcome.Failed($"'{operation.Description.Id}' reported its result and did not write {missing}");
            }

            return outcome.Succeeded
                ? writer.Close(StepLine.OfResult(ran.Named), ExitResult)
                : writer.Close(StepLine.OfRefusal(outcome.Failure, outcome.Message), ExitRefused);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return writer.Close(StepLine.OfRefusal(OperationFailure.Failed, "the step was cancelled"), ExitCancelled);
        }
        catch (Exception ex)
        {
            // Whatever the operation threw ends as the closing line, so the runner reads why instead of a stack on stderr.
            return writer.Close(StepLine.OfRefusal(OperationFailure.Failed, ex.Message), ExitBroken);
        }
    }

    // The first file a successful step was bound to write and did not: every member's result of a joint run, the main result
    // and each extra the description does not allow to be left out, each result a run that names its own results named.
    private static string? MissingResult(IOperation operation, List<StepOutputs> outputs, ImmutableArray<NamedResult> named)
    {
        if (operation is IRunNamedOperation)
        {
            return named.IsEmpty
                ? "any result"
                : named.FirstOrDefault(static result => !File.Exists(result.File)) is { } lost ? Path.GetFileName(lost.File) : null;
        }

        foreach (var place in operation is IJointOperation ? outputs : outputs.Take(1))
        {
            if (!File.Exists(place.Path))
            {
                return Path.GetFileName(place.Path);
            }

            foreach (var extra in operation.Description.ExtraResults.Where(static result => !result.Optional))
            {
                if (place.Extra.TryGetValue(extra.Name, out var file) && !File.Exists(file))
                {
                    return Path.GetFileName(file);
                }
            }
        }

        return null;
    }

    // The lines of one run, written whole and flushed one at a time from whatever thread an operation reports on.
    private sealed class Lines(TextWriter output) : IProgress<double>, IStepReports
    {
        private readonly Lock _gate = new();
        private double _lastFraction = -1;
        private bool _closed;

        public StepLogLevel Level { get; set; }

        public void Say(string text) => Line(StepLine.OfLog(StepLogLevel.Normal, text));

        public void Report(double value)
        {
            var fraction = double.IsNaN(value) ? 0 : Math.Clamp(value, 0, 1);
            lock (_gate)
            {
                // A fraction that moved by less than a thousandth is no news, except the two ends.
                if (fraction is not (0 or 1) && Math.Abs(fraction - _lastFraction) < 0.001)
                {
                    return;
                }

                _lastFraction = fraction;
            }

            Line(StepLine.OfFraction(fraction));
        }

        public void Detail(StepProgress progress) => Line(StepLine.OfProgress(progress));

        public void Line(StepLogLevel level, string text)
        {
            if (level <= Level)
            {
                Line(StepLine.OfLog(level, text));
            }
        }

        public int Close(StepLine last, int exit)
        {
            Line(last, closing: true);
            return exit;
        }

        private void Line(StepLine line, bool closing = false)
        {
            // The text goes out as one string and one flush, so two threads' lines never share a line.
            var text = StepWorkerProtocol.Write(line);
            lock (_gate)
            {
                if (_closed)
                {
                    return;
                }

                _closed = closing;
                output.WriteLine(text);
                output.Flush();
            }
        }
    }
}

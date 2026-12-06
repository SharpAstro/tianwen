using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>
/// What <c>tianwen workbench step</c> is asked to run: one step of the workbench, as a file. The step is the one
/// <see cref="StepExecution"/> calls, so a request names everything the runner would have handed the operation.
/// </summary>
/// <remarks>
/// A class with settable properties and their defaults (never <c>init</c>, never <c>required</c>): the JSON is read by a
/// worker that may be older or newer than the one that wrote it. Enums cross as numbers.
/// </remarks>
public sealed class StepRequest
{
    /// <summary>The operation's id (<see cref="OperationDescription.Id"/>).</summary>
    public string Operation { get; set; } = string.Empty;

    /// <summary>The settings in canonical form, as <see cref="IOperation.TryReadSettings"/> answered them; empty for the defaults.</summary>
    public string Settings { get; set; } = string.Empty;

    /// <summary>The inputs, as files: the edit list's image first, then the description's extra inputs in order (the members of
    /// the run for a joint operation).</summary>
    public List<string> Inputs { get; set; } = [];

    /// <summary>For each input in <see cref="Inputs"/>, in the same order, the finding of the Grade step that went over that folder of frames
    /// (<see cref="OperationInput.GradesPath"/>, #2649), or empty where none did. Shorter than <see cref="Inputs"/> where the rest have none.</summary>
    public List<string> InputGrades { get; set; } = [];

    /// <summary>For each input in <see cref="Inputs"/>, in the same order, the project's calibration masters folder
    /// (<see cref="OperationInput.MastersFolder"/>, #2567), or empty where it has none. Shorter than <see cref="Inputs"/> where the rest have none.</summary>
    public List<string> InputMasters { get; set; } = [];

    /// <summary>Where the results go: one place for a step, whose <see cref="StepRequestOutput.Path"/> is the result's file, a
    /// finding's file or a run's folder by the operation's kind; one for each member, in order, for a joint run.</summary>
    public List<StepRequestOutput> Outputs { get; set; } = [];

    /// <summary>How much of the step's log the worker writes: lines above this level are left out.</summary>
    public StepLogLevel LogLevel { get; set; } = StepLogLevel.Normal;

    /// <summary>The RAM the step plans against, in bytes (<see cref="Stacking.MemoryBudget"/>); null to plan against this computer.
    /// Never part of a step's key.</summary>
    public long? MemoryBudgetBytes { get; set; }
}

/// <summary>One place of a <see cref="StepRequest"/>.</summary>
public sealed class StepRequestOutput
{
    /// <summary>The main result's file, the finding's file, or the run's folder.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>The file each extra result goes to, by the result's name (<see cref="OperationDescription.ExtraResults"/>).</summary>
    public Dictionary<string, string> Extra { get; set; } = [];
}

/// <summary>What kind of line a worker wrote.</summary>
public enum StepLineKind
{
    /// <summary>Where the step stands: a fraction, or a phase with its count (<see cref="StepProgress"/>).</summary>
    Progress = 1,

    /// <summary>One line of the step's log, at a level.</summary>
    Log = 2,

    /// <summary>The step gave its result: the last line, with exit code 0.</summary>
    Result = 3,

    /// <summary>The step gave nothing, and why: the last line, with a non-zero exit code.</summary>
    Refusal = 4,
}

/// <summary>
/// One line of the worker's stdout: a JSON object, one to a line, flushed with its newline. Which members mean something
/// depends on <see cref="Kind"/>; a reader skips a line whose kind it does not know and ignores a member it does not know.
/// </summary>
public sealed class StepLine
{
    /// <summary>What the line is.</summary>
    public StepLineKind Kind { get; set; }

    /// <summary>Progress: the fraction in [0, 1] when the line reports one; null when it reports a phase.</summary>
    public double? Fraction { get; set; }

    /// <summary>Progress: what the step is doing (<see cref="StepProgress.Phase"/>).</summary>
    public string Phase { get; set; } = string.Empty;

    /// <summary>Progress: what it is doing it to (<see cref="StepProgress.Group"/>).</summary>
    public string Group { get; set; } = string.Empty;

    /// <summary>Progress: items finished (<see cref="StepProgress.Done"/>).</summary>
    public int Done { get; set; }

    /// <summary>Progress: items in the phase (<see cref="StepProgress.Total"/>).</summary>
    public int Total { get; set; }

    /// <summary>Progress: what an item is (<see cref="StepProgress.Unit"/>).</summary>
    public string Unit { get; set; } = string.Empty;

    /// <summary>Log: the level that shows the line.</summary>
    public StepLogLevel Level { get; set; }

    /// <summary>Log: the line. Refusal: why, in words.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>Refusal: how the operation failed; <see cref="OperationFailure.Failed"/> too for a request the worker could not read or an exception.</summary>
    public OperationFailure Failure { get; set; }

    /// <summary>Result: what a run that names its own results gave; empty for every other kind.</summary>
    public List<StepResultLine> Results { get; set; } = [];

    /// <summary>A progress line for a fraction.</summary>
    public static StepLine OfFraction(double fraction) => new() { Kind = StepLineKind.Progress, Fraction = fraction };

    /// <summary>A progress line for a phase.</summary>
    public static StepLine OfProgress(StepProgress progress)
        => new() { Kind = StepLineKind.Progress, Phase = progress.Phase, Group = progress.Group, Done = progress.Done, Total = progress.Total, Unit = progress.Unit };

    /// <summary>A log line.</summary>
    public static StepLine OfLog(StepLogLevel level, string text) => new() { Kind = StepLineKind.Log, Level = level, Text = text };

    /// <summary>The closing line of a step that gave its result.</summary>
    public static StepLine OfResult(IEnumerable<NamedResult>? named = null)
    {
        var line = new StepLine { Kind = StepLineKind.Result };
        if (named is not null)
        {
            foreach (var result in named)
            {
                line.Results.Add(new StepResultLine
                {
                    Name = result.Name,
                    File = result.File,
                    Companions = result.Companions.IsDefault ? [] : [.. result.Companions],
                });
            }
        }

        return line;
    }

    /// <summary>The closing line of a step that gave nothing.</summary>
    public static StepLine OfRefusal(OperationFailure failure, string why) => new() { Kind = StepLineKind.Refusal, Failure = failure, Text = why };

    /// <summary>This progress line's phase, as the strip shows it; null for a line that reports a fraction.</summary>
    public StepProgress? AsProgress => Kind == StepLineKind.Progress && Fraction is null ? new StepProgress(Phase, Group, Done, Total, Unit) : null;
}

/// <summary>One result a run named, as the result line carries it.</summary>
public sealed class StepResultLine
{
    /// <summary>What an image of the project names to start from it.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The file the run wrote.</summary>
    public string File { get; set; } = string.Empty;

    /// <summary>The files that belong beside it.</summary>
    public List<string> Companions { get; set; } = [];
}

/// <summary>The JSON of the worker protocol: AOT-safe, numeric enums, camelCase, a null left out. One line is one object, so nothing is indented.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(StepRequest))]
[JsonSerializable(typeof(StepLine))]
public sealed partial class StepWorkerJsonContext : JsonSerializerContext
{
}

/// <summary>Reads and writes the worker's lines.</summary>
public static class StepWorkerProtocol
{
    /// <summary>The line as the worker writes it: one JSON object, no newline.</summary>
    public static string Write(StepLine line) => JsonSerializer.Serialize(line, StepWorkerJsonContext.Default.StepLine);

    /// <summary>
    /// Reads one line of the worker's stdout. False for a line to skip: blank, not JSON, not an object, or a kind this reader does
    /// not know (a newer worker's), so a reader never dies of a line it cannot use.
    /// </summary>
    public static bool TryRead(string? text, out StepLine line)
    {
        line = new StepLine();
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        try
        {
            if (JsonSerializer.Deserialize(text, StepWorkerJsonContext.Default.StepLine) is { } read
                && Enum.IsDefined(read.Kind))
            {
                line = read;
                return true;
            }
        }
        catch (JsonException)
        {
            // A line that is no JSON (a stray write to stdout) is skipped like an unknown one: the closing line decides the step.
        }

        return false;
    }

    /// <summary>The request as a file's text.</summary>
    public static string Write(StepRequest request) => JsonSerializer.Serialize(request, StepWorkerJsonContext.Default.StepRequest);

    /// <summary>Reads a request; false with the reason in words when the text is not one.</summary>
    public static bool TryReadRequest(string text, out StepRequest request, out string refusal)
    {
        request = new StepRequest();
        try
        {
            if (JsonSerializer.Deserialize(text, StepWorkerJsonContext.Default.StepRequest) is { } read)
            {
                request = read;
                refusal = string.Empty;
                return true;
            }

            refusal = "the step request is empty";
        }
        catch (JsonException ex)
        {
            refusal = $"the step request cannot be read: {ex.Message}";
        }

        return false;
    }
}

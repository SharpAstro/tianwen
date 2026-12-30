using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Workbench;

// Every settings property is settable and carries its default (see OperationSettings.cs).

/// <summary>
/// The settings of <see cref="CalibrateOperation"/>: what says which calibration frames there are. The masters are built as the stack builds
/// them, so the Grade and Stack steps after it find each one already made.
/// </summary>
public sealed record CalibrateSettings
{
    /// <summary>The kinds the person set for files of the folder, taken before any master is built.</summary>
    public ImmutableArray<FrameReassignment> Reassign { get; set; } = [];

    /// <summary>These settings as the stack's, every setting this does not have at the stack's default.</summary>
    public StackSettings AsStack() => new() { Reassign = Reassign };
}

/// <summary>One calibration master a Calibrate step made or found made: its kind, its file's name in the masters folder and its frames.</summary>
public sealed class CalibrationMaster
{
    /// <summary>The kind of frames it combines: Bias, Dark, DarkFlat or Flat.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The master's file name in the project's masters folder.</summary>
    public string File { get; set; } = string.Empty;

    /// <summary>How many frames it combines.</summary>
    public int Frames { get; set; }
}

/// <summary>
/// What a Calibrate step found (#2567), kept in the store as one small file: every calibration master of the capture. The masters themselves
/// are in the project's masters folder (<see cref="OperationInput.MastersFolder"/>), where the steps after it take them.
/// </summary>
public sealed class CalibrationFinding
{
    /// <summary>The file's form; a later form is read by a later reader.</summary>
    public int Version { get; set; } = 1;

    /// <summary>The masters, in the order they were made: bias, dark, dark-flat, flat.</summary>
    public List<CalibrationMaster> Masters { get; set; } = [];

    /// <summary>Writes the finding to <paramref name="path"/>, whole or not at all.</summary>
    public void Write(string path)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, CalibrationFindingJsonContext.Default.CalibrationFinding));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>The finding in <paramref name="path"/>, or null when the file is not there or holds none.</summary>
    public static CalibrationFinding? Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), CalibrationFindingJsonContext.Default.CalibrationFinding) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>The finding's JSON.</summary>
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CalibrationFinding))]
public sealed partial class CalibrationFindingJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Calibrate (#2567): the calibration masters of a folder of frames, built by the stack's own builders into the project's masters folder, or
/// found there already built from the very same frames. It writes no pixels of its own: its finding (<see cref="CalibrationFinding"/>) lists
/// the masters, and what it hands on is the folder unchanged, whose Grade and Stack steps then take each master instead of building it again.
/// </summary>
/// <remarks>
/// The verb is <c>tianwen stack --masters-only</c>, whose output is the finding's file, the masters in a <c>masters</c> folder beside it.
/// </remarks>
public sealed class CalibrateOperation(ILogger<StackingPipeline>? logger = null) : FindingOperation<CalibrateSettings>
{
    /// <summary>The operation's id.</summary>
    public const string Id = "calibrate";

    /// <summary>Where the verb, and a step outside a project, keeps the masters: beside the finding's file.</summary>
    public static string MastersBeside(string findingPath) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(findingPath)) ?? ".", StepStore.MastersFolderName);

    /// <inheritdoc/>
    /// <remarks>Version 2 (2026-12-22): a frame that states no <c>IMAGETYP</c> is what its folder's name says
    /// (<see cref="FolderFrameKind"/>), two cameras' frames never share a master or a group (<see cref="MasterGroupKey.Camera"/>), and a flat is
    /// made again when its bias or dark flats are other frames (<see cref="MasterSet.Pedestal"/>). Version 3 (2026-12-29, #590, #682): a flat's
    /// own offset is chosen by the heat each candidate would leave in it, two telescopes' flats never share a master, and another program's
    /// finished master that something here takes is among them (<see cref="Calibration.FinishedMaster"/>). Version 4 (2026-12-29): one of another known filter is
    /// taken by nothing, as in <see cref="StackOperation"/>'s version 12. Version 5 (2026-12-30): flats of two f-numbers never share a master, and one at the lights' own goes first, as in its version 15.</remarks>
    public override OperationDescription Description { get; } = new(
        Id,
        Version: 5,
        Title: "Calibrate",
        Verb: "stack",
        OperationOutputKind.Finding,
        ExtraInputs: [],
        Settings:
        [
            new OperationSetting("reassign", "The kinds set by hand for files of the folder.") { Label = "Kinds set by hand" },
        ])
    {
        Summary = "Combines the darks, flats and bias frames into masters, once: the steps after it take each master instead of building it again. A finished master of another program is taken as it is.",
        TakesFrameSet = true,
        FileEnding = ".json",
    };

    /// <inheritdoc/>
    protected override JsonTypeInfo<CalibrateSettings> SettingsInfo => OperationSettingsJsonContext.Default.CalibrateSettings;

    /// <inheritdoc/>
    public override string? Refusal(CalibrateSettings settings) => new StackOperation().Refusal(settings.AsStack());

    /// <inheritdoc/>
    public override ImmutableArray<string> CommandLine(CalibrateSettings settings, IReadOnlyList<string> inputs, string output)
    {
        var line = StackOperation.LineOf(settings.AsStack(), inputs[0], output);
        line.Add("--masters-only");
        return line.ToImmutable();
    }

    /// <inheritdoc/>
    public override ValueTask<OperationOutcome> FindAsync(CalibrateSettings settings, IReadOnlyList<OperationInput> inputs, string findingPath, Action<string>? say,
        CancellationToken cancellationToken)
        => FindAsync(settings, inputs, findingPath, say, progress: null, cancellationToken);

    /// <summary>The masters built (or found built) into the project's masters folder, and the finding that lists them written to <paramref name="findingPath"/>.</summary>
    public override async ValueTask<OperationOutcome> FindAsync(CalibrateSettings settings, IReadOnlyList<OperationInput> inputs, string findingPath, Action<string>? say,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (inputs[0].Path is not { } frames || !Directory.Exists(frames))
        {
            return OperationOutcome.BadInput($"'{Id}' takes a folder of frames, and {inputs[0].Name} is none");
        }

        var masters = inputs[0].MastersFolder ?? MastersBeside(findingPath);
        // The pipeline's output folder holds nothing a Calibrate keeps: it is a work folder beside the finding, taken away after.
        var work = findingPath + ".work";
        ILogger pipelineLogger = logger is null ? NullLogger.Instance : logger;
        var reports = say is null && progress is null ? null
            : new StackOperation.FractionReports(say is null ? null : new StackOperation.ScanReports(say), progress, progress as IStepReports, StackOperation.FractionScope.Calibrate);
        var pipeline = new StackingPipeline(
            StackOperation.OptionsOf(settings.AsStack(), frames, work) with { MastersOnly = true, MastersFolder = masters },
            pipelineLogger,
            catalogDb: null,
            progress: reports,
            external: null);
        say?.Invoke($"making the calibration masters of {inputs[0].Name}");
        try
        {
            await foreach (var _ in pipeline.RunAsync(cancellationToken))
            {
                // A masters-only run gives no group.
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            pipelineLogger.LogError(ex, "The calibration of {Frames} failed", frames);
            return OperationOutcome.Failed($"the calibration masters of {inputs[0].Name} could not be made: {ex.Message}");
        }
        finally
        {
            reports?.Complete();
            try
            {
                if (Directory.Exists(work))
                {
                    Directory.Delete(work, recursive: true);
                }
            }
            catch (IOException ex)
            {
                pipelineLogger.LogWarning(ex, "The calibration's work folder {Work} was not taken away", work);
            }
        }

        var finding = new CalibrationFinding
        {
            Masters = [.. pipeline.Masters.Select(static master => new CalibrationMaster { Kind = master.Kind, File = master.File, Frames = master.Frames })],
        };
        try
        {
            finding.Write(findingPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return OperationOutcome.Failed($"the calibration could not be written to {findingPath}: {ex.Message}");
        }

        var built = pipeline.Masters.Count(static master => !master.WasThere);
        say?.Invoke(finding.Masters.Count == 0
            ? $"{inputs[0].Name} holds no darks, flats or bias frames: the lights are taken as they are"
            : $"{finding.Masters.Count} calibration masters ready ({built} made, {finding.Masters.Count - built} already made from the same frames)");
        return OperationOutcome.Done;
    }

    /// <inheritdoc/>
    public override OperationInput Apply(CalibrateSettings settings, IReadOnlyList<OperationInput> inputs, string findingPath) => inputs[0];

    /// <inheritdoc/>
    public override OperationOutcome Write(CalibrateSettings settings, IReadOnlyList<OperationInput> inputs, string findingPath, string outputPath)
    {
        File.Copy(findingPath, outputPath, overwrite: true);
        return OperationOutcome.Done;
    }

    /// <summary>The verb's routine (<c>tianwen stack --masters-only</c>): the masters, and their finding written to <paramref name="outputPath"/>.</summary>
    public override ValueTask<OperationOutcome> RunAsync(CalibrateSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
        => FindAsync(settings, inputs, outputPath, say, progress: null, cancellationToken);
}

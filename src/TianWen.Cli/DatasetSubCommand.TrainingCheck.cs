using System;
using System.Collections.Immutable;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.AI.Imaging;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.IO;

namespace TianWen.Cli;

/// <summary>
/// <c>tianwen dataset check-training</c>: whether a star remover's training data may be trained on, read off the finished tiles and
/// held against the data of a model known to be good (<see cref="TrainingDataCheck"/>, #2813).
/// </summary>
internal sealed partial class DatasetSubCommand
{
    /// <summary>The file the degrade verb leaves in its export: each run's arguments, a JSON list a line.</summary>
    internal const string DegradeCommandFileName = TianWen.Lib.Imaging.Dataset.Training.TrainingTruths.DegradeCommandsFileName;

    private Command BuildCheckTrainingCommand()
    {
        var dataArg = new Argument<string>("data") { Description = "The data to check: a degrade export's folder, or the trainer's prepared cache. Only read." };
        var referenceOpt = new Option<string>("--reference")
        {
            Description = "The data a good model was trained on, an export or a cache: what is asked of this data is held against it.",
            Required = true,
        };
        var sessionsFileOpt = new Option<string?>("--sessions-file") { Description = "The session list the data was made for, an id a line: every one must have tiles, and no other." };
        var heldOutOpt = new Option<string[]>("--held-out")
        {
            Description = "Files of session ids, one a line, the model is judged on (a bake's test-sessions.txt): one in the data that the reference had not fails.",
            AllowMultipleArgumentsPerToken = true,
        };
        var mastersOpt = new Option<string[]>("--masters")
        {
            Description = "The folders or files of the stacks the data was cut from: each one's grain is read for the sensor's colour grid, and its rows and columns "
                + "of pixels for stripes. The drawn stars' tiles carry noise of their own, so a bad stack's grain does not show in them.",
            AllowMultipleArgumentsPerToken = true,
        };
        var commandOpt = new Option<string?>("--command")
        {
            Description = $"A file with the degrade command the data was made with (default: the data's own {DegradeCommandFileName}): its options are told apart from the reference's.",
        };
        var referenceCommandOpt = new Option<string?>("--reference-command") { Description = "The same for the reference." };
        var command = new Command("check-training",
            "Check a star remover's training data before anything trains on it: what its finished tiles ask the model to take, against the data of a "
            + "model known to be good. Says in plain words what is wrong. Exit code 0: may be trained on; 1: must not be; 2: could not be read.")
        {
            Arguments = { dataArg },
            Options = { referenceOpt, sessionsFileOpt, heldOutOpt, mastersOpt, commandOpt, referenceCommandOpt },
        };
        command.SetAction(async (parseResult, ct) =>
        {
            var data = parseResult.GetRequiredValue(dataArg);
            var reference = parseResult.Required(referenceOpt);
            try
            {
                var around = new TrainingDataCheck.Around(
                    SessionIds(parseResult.GetValue(sessionsFileOpt) is { } list ? [list] : []),
                    SessionIds(parseResult.GetValue(heldOutOpt) ?? []),
                    Stacks(parseResult.GetValue(mastersOpt) ?? [], ct),
                    CommandOptions(parseResult.GetValue(commandOpt), data), CommandOptions(parseResult.GetValue(referenceCommandOpt), reference));
                var findings = TrainingDataCheck.Judge(
                    await TrainingDataCheck.MeasureAsync(data, ct), await TrainingDataCheck.MeasureAsync(reference, ct), around);
                foreach (var finding in findings)
                {
                    consoleHost.WriteScrollable($"{(finding.Fails ? "WRONG" : "ok   ")} {finding.What}: {finding.Words}");
                }
                var wrong = findings.Count(static f => f.Fails);
                consoleHost.WriteScrollable(wrong == 0 ? $"{data} may be trained on." : $"{data} must NOT be trained on: {wrong} things are wrong with it.");
                return wrong == 0 ? 0 : 1;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                consoleHost.WriteError(ex.Message);
                return 2;
            }
        });
        return command;
    }

    // The pinned split's own reader, so that its comments and its "# FORCED" marks are no part of an id; a list that names none is a
    // mistake and never an answer of "none".
    private static ImmutableArray<string> SessionIds(string[] files) =>
        [.. files.SelectMany(static f => DatasetSplitWriter.ReadPinned(f) is { Length: > 0 } ids ? ids
            : throw new InvalidDataException(File.Exists(f) ? $"{f} names no session" : $"{f} does not exist"))];

    private static ImmutableDictionary<string, string>? CommandOptions(string? given, string folder)
    {
        var path = given ?? Path.Combine(folder, DegradeCommandFileName);
        return given is null && !File.Exists(path) ? null : TrainingDataCheck.ReadOptions(path);
    }

    private static ImmutableArray<(string, double, PixelStripes.Reading)> Stacks(string[] entries, CancellationToken cancellationToken)
    {
        var stacks = ImmutableArray.CreateBuilder<(string, double, PixelStripes.Reading)>();
        foreach (var file in entries.SelectMany(static e => Directory.Exists(e)
            ? FileEnumeration.EnumerateFiles(e, MasterExtensions, recursive: false).Where(static f => !IntegrationFitsWriter.IsMapSidecarPath(f))
            : [e]))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Image.TryReadFitsFile(file, out var master))
            {
                throw new InvalidDataException($"{file} is no image that can be read");
            }
            stacks.Add((Path.GetFileNameWithoutExtension(file), PixelPatternGrain.Measure(master), PixelStripes.Measure(master)));
            master.Release();
        }
        return stacks.ToImmutable();
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string[]))]
internal sealed partial class DatasetCommandJsonContext : System.Text.Json.Serialization.JsonSerializerContext;

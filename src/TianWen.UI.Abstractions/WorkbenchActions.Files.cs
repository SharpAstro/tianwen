using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

/// <summary>One line of the canvas's Files view.</summary>
/// <param name="Role">Input (taken by the step), Left out (a frame the step does not take) or Result (what the step gave).</param>
/// <param name="Place">The path as it is listed: inside the capture folder for a frame, the full path for a result.</param>
/// <param name="FullPath">The full path, for the hover, the viewer and the file manager.</param>
/// <param name="Kind">Light, Dark, Flat, Bias, Image, Master...</param>
/// <param name="State">taken, left out, or the step's own state for a result.</param>
/// <param name="Why">Why a frame is left out; null otherwise.</param>
/// <param name="IsPicture">The file is an image the viewer can show.</param>
public sealed record WorkbenchFileRow(string Role, string Place, string FullPath, string Kind, string State, string? Why, bool IsPicture);

/// <summary>The rows of the Files view and their counts.</summary>
public sealed record WorkbenchFilesList(ImmutableArray<WorkbenchFileRow> Rows)
{
    /// <summary>Frames and images the step takes.</summary>
    public int Taken => Rows.Count(static r => r.Role == WorkbenchFileRoles.Input);

    /// <summary>Frames the step leaves out.</summary>
    public int LeftOut => Rows.Count(static r => r.Role == WorkbenchFileRoles.LeftOut);

    /// <summary>Files the step gave.</summary>
    public int Results => Rows.Count(static r => r.Role == WorkbenchFileRoles.Result);
}

/// <summary>The roles a row of the Files view has.</summary>
public static class WorkbenchFileRoles
{
    /// <summary>A file the step takes.</summary>
    public const string Input = "Input";

    /// <summary>A frame the step leaves out.</summary>
    public const string LeftOut = "Left out";

    /// <summary>A file the step gave.</summary>
    public const string Result = "Result";
}

public sealed partial class WorkbenchActions
{
    // The frames are held by reference beside the key, never by a hash code of them: two captures' frames whose hash codes
    // collide must never share rows.
    private (string Key, object? Frames, WorkbenchFilesList List)? _filesCache;
    private WorkbenchFilesList? _sizesFor;
    private ImmutableDictionary<string, long> _fileSizes = ImmutableDictionary<string, long>.Empty;

    /// <summary>Where a row is shown in the file manager; the host sets it, null where none can (the row's button is then dimmed).</summary>
    public Action<string>? RevealFile { get; set; }

    /// <summary>
    /// The files of the selected step, or null with no step selected. Rows are built once for a step, its answer and the capture's
    /// frames, never per frame; sizes are read off the render thread and arrive as they are known (<see cref="FileSize"/>).
    /// </summary>
    public WorkbenchFilesList? Files()
    {
        if (state.SelectedFrames is not null || !TrySelected(out var view, out var image, out var index))
        {
            return null;
        }

        var step = StepAnswer(image.Steps[index]);
        var frames = state.Frames;
        var key = string.Join('|', view.Folder, view.ImageName, index, step.Key, step.State, step.Output, step.Results.Length);
        if (_filesCache is { } cached && cached.Key == key && ReferenceEquals(cached.Frames, frames))
        {
            return cached.List;
        }

        var rows = new List<WorkbenchFileRow>();
        if (step.Operation == StackOperation.Id && frames is not null)
        {
            foreach (var group in frames.Groups)
            {
                // "Needs a look" is a second view of files that sit in another group (a light with no dark, a file of unknown kind
                // among the ones not stacked); listing it too would show each of them twice, a light as taken and as left out.
                if (group.Name == "Needs a look")
                {
                    continue;
                }

                var notStacked = group.Name == "Not stacked";
                if (group.Details.IsEmpty)
                {
                    rows.AddRange(group.Files.Select(file => new WorkbenchFileRow(
                        notStacked ? WorkbenchFileRoles.LeftOut : WorkbenchFileRoles.Input, file, Path.Combine(frames.Folder, file),
                        group.Name, notStacked ? "left out" : "taken", null, false)));
                    continue;
                }

                foreach (var file in group.Details)
                {
                    var left = notStacked || (file.Kind == FrameType.None && !file.IsCometTrack);
                    var why = left ? (file.KindUnknown ? "its kind is unknown: set it in the frames panel" : file.Why) : null;
                    var kind = file.IsCometTrack ? "Comet track" : file.Kind == FrameType.None ? group.Name : file.Kind.ToString();
                    rows.Add(new WorkbenchFileRow(left ? WorkbenchFileRoles.LeftOut : WorkbenchFileRoles.Input, file.Place, file.FullPath,
                        kind, left ? "left out" : "taken", why, false));
                }
            }
        }
        else
        {
            var offer = ViewOffer();
            if ((offer.InputFile ?? state.OriginalFile) is { } input)
            {
                rows.Add(new WorkbenchFileRow(WorkbenchFileRoles.Input, input, input, "Image", "taken", null, true));
            }
        }

        var words = step.Words;
        // A step the run names its results for keeps a record of them in Output (a .results.json), which is not a master: its rows follow.
        if (step.Output is { Length: > 0 } output && step.Results.Length == 0)
        {
            rows.Add(new WorkbenchFileRow(WorkbenchFileRoles.Result, output, output, step.Operation == StackOperation.Id ? "Master" : "Image",
                step.State is StepState.Kept or StepState.Ran ? (step.ChangedSinceLastRun ? "stale" : "up to date") : words, null,
                output.EndsWith(".fits", StringComparison.OrdinalIgnoreCase) || output.EndsWith(".fit", StringComparison.OrdinalIgnoreCase)
                    || output.EndsWith(".fz", StringComparison.OrdinalIgnoreCase)));
        }

        foreach (var name in step.Results)
        {
            rows.Add(new WorkbenchFileRow(WorkbenchFileRoles.Result, name, name, "Master", words, null, false));
        }

        var list = new WorkbenchFilesList([.. rows]);
        _filesCache = (key, frames, list);
        StartSizes(list);
        return list;
    }

    // Sizes are stats of files: asked off the render thread, and the frame draws what has arrived.
    private void StartSizes(WorkbenchFilesList list)
    {
        _sizesFor = list;
        _fileSizes = ImmutableDictionary<string, long>.Empty;
        var paths = list.Rows.Select(static r => r.FullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        tracker.RunExclusive<ImmutableDictionary<string, long>>("workbench-file-sizes", ct =>
            {
                var sizes = ImmutableDictionary.CreateBuilder<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var path in paths)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (new FileInfo(path) is { Exists: true } info)
                        {
                            sizes[path] = info.Length;
                        }
                    }
                    catch (IOException)
                    {
                        // A file that cannot be read has no size to show.
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // Likewise.
                    }
                }

                var known = sizes.ToImmutable();
                HandToFrame(() =>
                {
                    // The sizes belong to the list they were asked for, by reference, so a read for another step or capture never lands.
                    if (ReferenceEquals(_sizesFor, list))
                    {
                        _fileSizes = known;
                    }
                });
                return System.Threading.Tasks.Task.FromResult<ImmutableDictionary<string, long>?>(known);
            }, appToken, logger, "Read the sizes of a step's files",
            // A size that cannot be read stays a dash; the failure is logged by the tracker.
            onError: static _ => { });
    }

    /// <summary>The size of a file in words ("12.6 MB"); an em-less dash while it is not known.</summary>
    public string FileSize(string fullPath)
        => _fileSizes.TryGetValue(fullPath, out var bytes) ? SizeWords(bytes) : "-";

    internal static string SizeWords(long bytes)
        => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB"
            : bytes >= 1L << 20 ? $"{bytes / (double)(1L << 20):0.0} MB"
            : bytes >= 1L << 10 ? $"{bytes / (double)(1L << 10):0.0} KB"
            : $"{bytes} B";

    /// <summary>Shows a file of the Files view: a result or an input picture switches the canvas to it.</summary>
    public void ShowFile(WorkbenchFileRow row)
    {
        if (row.IsPicture)
        {
            ChooseView(row.Role == WorkbenchFileRoles.Result ? WorkbenchViewKind.Result : WorkbenchViewKind.Original);
        }
    }

    /// <summary>Reveals a file in the file manager where the host can.</summary>
    public void Reveal(WorkbenchFileRow row) => RevealFile?.Invoke(row.FullPath);
}

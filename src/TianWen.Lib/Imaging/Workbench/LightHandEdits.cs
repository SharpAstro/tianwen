using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>The hand lists of a project's stack step after a change, or why it was refused.</summary>
/// <param name="Rejected">The lights left out by hand (<see cref="StackSettings.Reject"/>), by place.</param>
/// <param name="Kept">The lights kept by hand (<see cref="StackSettings.Keep"/>), by place.</param>
/// <param name="Refusal">Why not, in words; null when it was done.</param>
public readonly record struct HandEditResult(ImmutableArray<string> Rejected, ImmutableArray<string> Kept, string? Refusal);

/// <summary>
/// Reject and restore a light by hand (#1644): the one routine <c>workbench reject</c> and <c>workbench restore</c> call, and the window's buttons
/// do. A hand edit is a setting of the stack step (<see cref="StackSettings.Reject"/> and <see cref="StackSettings.Keep"/>), written through
/// <see cref="WorkbenchWorkflows.WithSettings"/> so the step's key changes and the stack runs again; the capture folder is never written. A press
/// on any number of lights is one write of the project, both lists of every stack edit of the capture at once.
/// </summary>
public static class LightHandEdits
{
    /// <summary>
    /// Leaves <paramref name="file"/> (its place inside the capture, or its path) out of the stack by hand. A light kept by hand is taken off the keep
    /// list: the person's last word stands.
    /// </summary>
    public static Task<HandEditResult> RejectAsync(string projectFolder, OperationCatalog catalog, string file, CancellationToken cancellationToken = default)
        => ChangeAsync(projectFolder, catalog, [file], reject: true, cancellationToken);

    /// <summary>Leaves every one of <paramref name="files"/> out of the stack by hand, in one write of the project.</summary>
    public static Task<HandEditResult> RejectAsync(string projectFolder, OperationCatalog catalog, IReadOnlyList<string> files, CancellationToken cancellationToken = default)
        => ChangeAsync(projectFolder, catalog, files, reject: true, cancellationToken);

    /// <summary>
    /// Puts <paramref name="file"/> back: a light left out by hand is taken off the reject list; any other light (one the quality gate or the cloud
    /// judge left out) goes on the keep list, which the gate never overrules. The stack runs again.
    /// </summary>
    public static Task<HandEditResult> RestoreAsync(string projectFolder, OperationCatalog catalog, string file, CancellationToken cancellationToken = default)
        => ChangeAsync(projectFolder, catalog, [file], reject: false, cancellationToken);

    /// <summary>Puts every one of <paramref name="files"/> back, in one write of the project.</summary>
    public static Task<HandEditResult> RestoreAsync(string projectFolder, OperationCatalog catalog, IReadOnlyList<string> files, CancellationToken cancellationToken = default)
        => ChangeAsync(projectFolder, catalog, files, reject: false, cancellationToken);

    private static async Task<HandEditResult> ChangeAsync(string projectFolder, OperationCatalog catalog, IReadOnlyList<string> files, bool reject, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(files);
        var (project, unreadable) = await WorkbenchProjectFile.ReadAsync(projectFolder, cancellationToken);
        if (project is null)
        {
            return Refused(unreadable ?? $"{projectFolder} holds no project: make one first (workbench new)");
        }

        // The capture is the one the inspections read (ProjectStackEdits.Of); every stack of that capture takes the same word.
        if (ProjectStackEdits.Of(project, projectFolder) is not { } stack)
        {
            return Refused($"{projectFolder} has no image that stacks a capture");
        }

        var frames = stack.Frames;
        var places = new List<string>(files.Count);
        foreach (var file in files)
        {
            var place = Path.IsPathRooted(file) ? FrameReassignment.PlaceOf(frames, file) : FrameReassignment.Normalise(file);
            if (place is null || place.Length == 0 || !File.Exists(Path.Combine(frames, place.Replace('/', Path.DirectorySeparatorChar))))
            {
                return Refused($"{file} is not a file of the capture {frames}");
            }

            if (place.StartsWith(StackingPipeline.WorkdirName + "/", StringComparison.OrdinalIgnoreCase))
            {
                return Refused($"{file} is in {StackingPipeline.WorkdirName}, which the stack never reads");
            }

            places.Add(place);
        }

        var rejected = ImmutableArray<string>.Empty;
        var kept = ImmutableArray<string>.Empty;
        var done = await WorkbenchWorkflows.ChangeProjectAsync(projectFolder, current =>
        {
            var images = current.Images;
            foreach (var each in ProjectStackEdits.AllOf(current, projectFolder, frames))
            {
                var image = images.First(other => other.Name == each.Image.Name);
                var edit = image.Edits[each.Index];
                var (nowRejected, nowKept) = Changed(ListOf(edit, "reject"), ListOf(edit, "keep"), places, reject);
                var (refusal, changed) = WorkbenchWorkflows.WithSettings(catalog, edit, [("reject", NodeOf(nowRejected)), ("keep", NodeOf(nowKept))]);
                if (changed is null)
                {
                    return (refusal, null);
                }

                images = [.. images.Select(other => other.Name == image.Name
                    ? other with { Edits = [.. other.Edits.Select((e, index) => index == each.Index ? changed : e)] }
                    : other)];
                (rejected, kept) = (nowRejected, nowKept);
            }

            return (null, current with { Images = images });
        }, cancellationToken);
        return done.Refusal is { } why ? Refused(why) : new HandEditResult(rejected, kept, null);
    }

    // The two lists after the person's word on each of the places.
    private static (ImmutableArray<string> Rejected, ImmutableArray<string> Kept) Changed(ImmutableArray<string> rejected, ImmutableArray<string> kept, IReadOnlyList<string> places, bool reject)
    {
        foreach (var place in places)
        {
            var isRejected = rejected.Contains(place, StringComparer.OrdinalIgnoreCase);
            var others = (ImmutableArray<string> list) => list.Where(each => !string.Equals(each, place, StringComparison.OrdinalIgnoreCase));
            if (reject)
            {
                (rejected, kept) = (StackOperation.SortedPlaces(others(rejected).Append(place)), StackOperation.SortedPlaces(others(kept)));
            }
            else if (isRejected)
            {
                // A hand reject taken back leaves the light to the gate, as it was before.
                rejected = StackOperation.SortedPlaces(others(rejected));
            }
            else
            {
                kept = StackOperation.SortedPlaces(others(kept).Append(place));
            }
        }

        return (rejected, kept);
    }

    /// <summary>The places a stack edit's hand list holds, in the one order the step's key has them; none where the list is left out.</summary>
    public static ImmutableArray<string> ListOf(ProjectEdit edit, string setting)
        => edit.Settings?[setting] is JsonArray array
            ? StackOperation.SortedPlaces(array.Select(static node => node?.GetValue<string>() ?? string.Empty).Where(static place => place.Length > 0))
            : [];

    // An empty list leaves the setting out (its default), so the project file holds one form of "nothing said".
    private static JsonNode? NodeOf(ImmutableArray<string> places)
        => places.IsDefaultOrEmpty ? null : new JsonArray([.. places.Select(static place => (JsonNode?)JsonValue.Create(place))]);

    private static HandEditResult Refused(string why) => new([], [], why);
}

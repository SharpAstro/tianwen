using System;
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
/// will. A hand edit is a setting of the stack step (<see cref="StackSettings.Reject"/> and <see cref="StackSettings.Keep"/>), written through
/// <see cref="WorkbenchWorkflows.SetStepSettingAsync"/> so the step's key changes and the stack runs again; the capture folder is never written.
/// </summary>
public static class LightHandEdits
{
    /// <summary>
    /// Leaves <paramref name="file"/> (its place inside the capture, or its path) out of the stack by hand. A light kept by hand is taken off the keep
    /// list: the person's last word stands.
    /// </summary>
    public static Task<HandEditResult> RejectAsync(string projectFolder, OperationCatalog catalog, string file, CancellationToken cancellationToken = default)
        => ChangeAsync(projectFolder, catalog, file, reject: true, cancellationToken);

    /// <summary>
    /// Puts <paramref name="file"/> back: a light left out by hand is taken off the reject list; any other light (one the quality gate or the cloud
    /// judge left out) goes on the keep list, which the gate never overrules. The stack runs again.
    /// </summary>
    public static Task<HandEditResult> RestoreAsync(string projectFolder, OperationCatalog catalog, string file, CancellationToken cancellationToken = default)
        => ChangeAsync(projectFolder, catalog, file, reject: false, cancellationToken);

    private static async Task<HandEditResult> ChangeAsync(string projectFolder, OperationCatalog catalog, string file, bool reject, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var (project, unreadable) = await WorkbenchProjectFile.ReadAsync(projectFolder, cancellationToken);
        if (project is null)
        {
            return Refused(unreadable ?? $"{projectFolder} holds no project: make one first (workbench new)");
        }

        var edits = project.Images
            .Where(static image => image.From is null && image.Path.Length > 0)
            .SelectMany(image => image.Edits.Select((edit, index) => (Image: image, Edit: edit, Index: index)))
            .Where(static each => each.Edit.Operation is StackOperation.Id or CometStackOperation.Id)
            .ToList();
        if (edits.Count == 0)
        {
            return Refused($"{projectFolder} has no image that stacks a capture");
        }

        // A light is a file of the capture the first stacking image names; every stack of that capture takes the same word.
        var frames = Path.GetFullPath(edits[0].Image.Path, Path.GetFullPath(projectFolder));
        var place = Path.IsPathRooted(file) ? FrameReassignment.PlaceOf(frames, file) : FrameReassignment.Normalise(file);
        if (place is null || place.Length == 0 || !File.Exists(Path.Combine(frames, place.Replace('/', Path.DirectorySeparatorChar))))
        {
            return Refused($"{file} is not a file of the capture {frames}");
        }

        if (place.StartsWith(StackingPipeline.WorkdirName + "/", StringComparison.OrdinalIgnoreCase))
        {
            return Refused($"{file} is in {StackingPipeline.WorkdirName}, which the stack never reads");
        }

        var rejected = ImmutableArray<string>.Empty;
        var kept = ImmutableArray<string>.Empty;
        foreach (var (image, edit, index) in edits.Where(each => string.Equals(
            Path.GetFullPath(each.Image.Path, Path.GetFullPath(projectFolder)).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            frames.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)))
        {
            var (nowRejected, nowKept) = (ListOf(edit, "reject"), ListOf(edit, "keep"));
            var isRejected = nowRejected.Contains(place, StringComparer.OrdinalIgnoreCase);
            var others = (ImmutableArray<string> list) => list.Where(each => !string.Equals(each, place, StringComparison.OrdinalIgnoreCase));
            if (reject)
            {
                (nowRejected, nowKept) = (StackOperation.SortedPlaces(others(nowRejected).Append(place)), StackOperation.SortedPlaces(others(nowKept)));
            }
            else if (isRejected)
            {
                // A hand reject taken back leaves the light to the gate, as it was before.
                nowRejected = StackOperation.SortedPlaces(others(nowRejected));
            }
            else
            {
                nowKept = StackOperation.SortedPlaces(others(nowKept).Append(place));
            }

            foreach (var (setting, list) in new[] { ("reject", nowRejected), ("keep", nowKept) })
            {
                var done = await WorkbenchWorkflows.SetStepSettingAsync(projectFolder, catalog, image.Name, index, setting, NodeOf(list), cancellationToken);
                if (done.Refusal is { } refusal)
                {
                    return Refused(refusal);
                }
            }

            (rejected, kept) = (nowRejected, nowKept);
        }

        return new HandEditResult(rejected, kept, null);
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

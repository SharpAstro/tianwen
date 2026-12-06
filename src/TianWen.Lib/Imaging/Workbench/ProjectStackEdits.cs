using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>A stack edit of a project: the image it is on, the edit, its place among the image's edits, and the capture folder it stacks.</summary>
internal readonly record struct ProjectStackEdit(ProjectImage Image, ProjectEdit Edit, int Index, string Frames)
{
    /// <summary>The edit's settings, or the defaults where it states none.</summary>
    public StackSettings Settings => Edit.Settings is null
        ? new StackSettings()
        : JsonSerializer.Deserialize(Edit.Settings.ToJsonString(), OperationSettingsJsonContext.Default.StackSettings) ?? new StackSettings();

    /// <summary>
    /// The settings of the switched-on Grade step before this stack edit in the same image, or null where none is: the grade decides what
    /// the stack leaves out (#2649), so where its finding is not there to read (not made since its settings changed) the quality cut and
    /// the cloud choice Inspect draws with are the ones set on Grade, never the stack's, which its panel does not offer then.
    /// </summary>
    public GradeSettings? GradeBefore()
    {
        for (var at = Index - 1; at >= 0; at--)
        {
            if (Image.Edits[at] is { Enabled: true, Operation: GradeOperation.Id } grade)
            {
                return grade.Settings is null
                    ? new GradeSettings()
                    : JsonSerializer.Deserialize(grade.Settings.ToJsonString(), OperationSettingsJsonContext.Default.GradeSettings) ?? new GradeSettings();
            }
        }

        return null;
    }
}

/// <summary>
/// Which stack edit of a project the inspections read and the hand edits write (#1644), as one rule: the capture is the one the first
/// switched-on stack (or comet stack) edit of an image that starts from a folder stacks; Inspect and Calibrate read that edit's settings, and a
/// hand reject or restore is written into every stack edit of that same capture, on or off, so the words stay in step if one is switched on later.
/// </summary>
internal static class ProjectStackEdits
{
    private static bool IsStack(ProjectEdit edit) => edit.Operation is StackOperation.Id or CometStackOperation.Id;

    /// <summary>The stack edit the inspections read; null where no switched-on edit stacks a capture.</summary>
    public static ProjectStackEdit? Of(WorkbenchProject project, string projectFolder)
    {
        ArgumentNullException.ThrowIfNull(project);
        foreach (var image in project.Images.Where(static image => image.From is null && image.Path.Length > 0))
        {
            for (var index = 0; index < image.Edits.Length; index++)
            {
                if (image.Edits[index] is { Enabled: true } edit && IsStack(edit))
                {
                    return new ProjectStackEdit(image, edit, index, FramesOf(image, projectFolder));
                }
            }
        }

        return null;
    }

    /// <summary>Every stack edit, on or off, of the capture in <paramref name="frames"/>: what a hand edit writes.</summary>
    public static IReadOnlyList<ProjectStackEdit> AllOf(WorkbenchProject project, string projectFolder, string frames)
    {
        ArgumentNullException.ThrowIfNull(project);
        var target = frames.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return [.. project.Images
            .Where(static image => image.From is null && image.Path.Length > 0)
            .SelectMany(image => image.Edits.Select((edit, index) => (image, edit, index)))
            .Where(each => IsStack(each.edit))
            .Select(each => new ProjectStackEdit(each.image, each.edit, each.index, FramesOf(each.image, projectFolder)))
            .Where(each => string.Equals(each.Frames.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), target, StringComparison.OrdinalIgnoreCase))];
    }

    private static string FramesOf(ProjectImage image, string projectFolder) => Path.GetFullPath(image.Path, Path.GetFullPath(projectFolder));
}

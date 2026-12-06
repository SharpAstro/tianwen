using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>How a remembered project stood when it was last looked at.</summary>
public enum RecentProjectState
{
    /// <summary>Nothing is known beyond the entry itself (a project just made, never run).</summary>
    Unknown = 0,

    /// <summary>Every step's result is in the store.</summary>
    Finished = 1,

    /// <summary>Some steps are up to date and some are not: work is left.</summary>
    Unfinished = 2,

    /// <summary>A step is refused or failed; <see cref="RecentProject.Words"/> says which and why.</summary>
    Failed = 3,

    /// <summary>The project's folder is not there any more.</summary>
    Missing = 4,
}

/// <summary>
/// One project the Home screen lists. A plain record whose last property is non-nullable and without a nullable struct
/// (<c>JsonStreamReadTrapTests</c>); every property with a default is settable, never init-only.
/// </summary>
public sealed record RecentProject
{
    /// <summary>The project's folder (the one holding <c>project.json</c>), as a full path.</summary>
    public string Folder { get; set; } = string.Empty;

    /// <summary>What the project is of (the first image's name, e.g. 10P/Tempel 2); empty when not known.</summary>
    public string Target { get; set; } = string.Empty;

    /// <summary>The id of the workflow its steps came from; empty when it started from none.</summary>
    public string Workflow { get; set; } = string.Empty;

    /// <summary>When a verb or the app last touched it.</summary>
    public DateTimeOffset LastOpened { get; set; }

    /// <summary>How it stood when last looked at.</summary>
    public RecentProjectState State { get; set; }

    /// <summary>Steps whose results are up to date.</summary>
    public int StepsUpToDate { get; set; }

    /// <summary>Steps in all (switched-off ones left out).</summary>
    public int StepsTotal { get; set; }

    /// <summary>The state in words: "2 of 8 steps up to date", "Stack failed: ...", "Finished", "Folder not found".</summary>
    public string Words { get; set; } = string.Empty;
}

/// <summary>The file: a plain list ending on a non-nullable value.</summary>
public sealed record RecentProjectsFile(List<RecentProject> Projects, int Version = 1);

/// <summary>
/// The projects the Home screen offers to open again (#2581): <c>Workbench/recent-projects.json</c> under AppData, newest first,
/// at most <see cref="Cap"/>. Written through <c>UpdateJsonAsync</c> and read through <c>TryReadJsonAsync</c>, so the CLI and
/// the app, two processes, cannot lose each other's entries. The list is a hint: <see cref="RefreshAsync"/> reads the project
/// itself, and forgetting an entry never touches the project's folder.
/// </summary>
public static class WorkbenchRecentProjects
{
    /// <summary>How many projects are kept; the oldest beyond it are dropped.</summary>
    public const int Cap = 30;

    /// <summary>Where the list is kept: <c>Workbench/recent-projects.json</c>.</summary>
    public static string PathFor(IExternal external) => Path.Combine(external.AppDataFolder.FullName, "Workbench", "recent-projects.json");

    /// <summary>The key two spellings of one folder share.</summary>
    public static string Normalise(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    private static bool Same(string a, string b)
        => string.Equals(Normalise(a), Normalise(b), OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>Every remembered project, newest first; empty (never default) when none was kept.</summary>
    public static async Task<ImmutableArray<RecentProject>> LoadAsync(IExternal external, CancellationToken cancellationToken)
        => await external.TryReadJsonAsync(PathFor(external), RecentProjectsJsonContext.Default.RecentProjectsFile, logger: null, cancellationToken)
            .ConfigureAwait(false) is { } saved
            ? [.. saved.Projects.OrderByDescending(static each => each.LastOpened)]
            : [];

    /// <summary>
    /// Remembers <paramref name="project"/> (its <see cref="RecentProject.Folder"/> normalised): an entry of the same folder is
    /// replaced, never duplicated, and the list is cut to <see cref="Cap"/> newest. Returns what the file holds afterwards.
    /// </summary>
    public static async Task<ImmutableArray<RecentProject>> RecordAsync(IExternal external, RecentProject project, CancellationToken cancellationToken)
    {
        var entry = project with { Folder = Normalise(project.Folder) };
        return await UpdateAsync(external, list =>
        {
            list.RemoveAll(each => Same(each.Folder, entry.Folder));
            list.Add(entry);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Takes the entry of <paramref name="folder"/> off the list. The folder and its project are not touched.</summary>
    public static Task<ImmutableArray<RecentProject>> ForgetAsync(IExternal external, string folder, CancellationToken cancellationToken)
        => UpdateAsync(external, list => list.RemoveAll(each => Same(each.Folder, folder)), cancellationToken);

    private static async Task<ImmutableArray<RecentProject>> UpdateAsync(IExternal external, Action<List<RecentProject>> change, CancellationToken cancellationToken)
    {
        var path = PathFor(external);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? external.AppDataFolder.FullName);
        var after = ImmutableArray<RecentProject>.Empty;
        await external.UpdateJsonAsync(path, RecentProjectsJsonContext.Default.RecentProjectsFile, saved =>
        {
            var list = new List<RecentProject>(saved?.Projects ?? []);
            change(list);
            after = [.. list.OrderByDescending(static each => each.LastOpened).Take(Cap)];
            return new RecentProjectsFile([.. after]);
        }, logger: null, cancellationToken).ConfigureAwait(false);
        return after;
    }

    /// <summary>The longest edge of a card's picture, in pixels: enough for the 96x64 slot at 2x.</summary>
    public const int PictureEdge = 192;

    /// <summary>
    /// The entry brought up to date from the project itself, so a screen never trusts the list alone: a folder that is gone is
    /// <see cref="RecentProjectState.Missing"/>; otherwise the runner's status gives the steps up to date of the total, the
    /// words of the first refused step, or Finished. Reads the project and the store, and touches no UI; the one file the status
    /// may write is the digest index of a set of frames (so those frames are not read again).
    /// </summary>
    public static async Task<RecentProject> RefreshAsync(RecentProject entry, WorkbenchRunner runner, CancellationToken cancellationToken)
        => (await ReadAsync(entry, runner, cancellationToken).ConfigureAwait(false)).Entry;

    /// <summary>
    /// <see cref="RefreshAsync"/>, and the project's last result as a small picture (null when no step has kept an image yet). The
    /// picture is a CPU render of the kept FITS file, so a host that cannot sample a GPU texture of it still has it to draw.
    /// </summary>
    public static async Task<(RecentProject Entry, ThumbnailRaster? Picture)> ReadAsync(RecentProject entry, WorkbenchRunner runner, CancellationToken cancellationToken)
    {
        if (!File.Exists(Path.Combine(entry.Folder, "project.json")))
        {
            return (entry with { State = RecentProjectState.Missing, StepsUpToDate = 0, StepsTotal = 0, Words = "Folder not found" }, null);
        }

        var report = await runner.StatusAsync(entry.Folder, image: null, cancellationToken).ConfigureAwait(false);
        return (Describe(entry, report), await LastResultAsync(report, entry.Folder, cancellationToken).ConfigureAwait(false));
    }

    // A picture is made once per kept file: the store's results are written once under their key, so the path, its length and its
    // time name one picture, and Home's every visit draws it again without decoding a master afresh. Bounded: past twice the list's cap
    // the pictures are dropped and made again as asked.
    private static readonly ConcurrentDictionary<(string Path, long Length, DateTime Written), ThumbnailRaster> Pictures = new();

    /// <summary>
    /// The picture of the last kept result of the last image that has one; a finding (a header-only file), a file that cannot be read
    /// or one that cannot be drawn is passed over for the next older result. A step whose results are named by its run (the stack) has
    /// no output of its own: its masters are found in the project's store, the first named first. Null when no result can be drawn. The
    /// picture is decoration: nothing but a cancellation escapes, so a card keeps the status it was given.
    /// </summary>
    /// <param name="report">The project's status.</param>
    /// <param name="projectFolder">The project's folder, whose store holds the named results; null finds none of them.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    internal static async Task<ThumbnailRaster?> LastResultAsync(WorkbenchReport report, string? projectFolder, CancellationToken cancellationToken)
    {
        StepStore? store = null;
        foreach (var image in report.Images.Reverse())
        {
            foreach (var step in image.Steps.Reverse())
            {
                if (step.State is not (StepState.Kept or StepState.Ran))
                {
                    continue;
                }

                if (step.Output is { Length: > 0 } own)
                {
                    if (await PictureOfAsync(own, cancellationToken).ConfigureAwait(false) is { } picture)
                    {
                        return picture;
                    }
                }
                else if (!step.Results.IsDefaultOrEmpty && projectFolder is not null && step.Key.Length > 0)
                {
                    store ??= await StepStore.OpenAsync(Path.Combine(projectFolder, StepStore.FolderName), cancellationToken).ConfigureAwait(false);
                    foreach (var name in step.Results)
                    {
                        if (store.Find(StepKey.OfResult(step.Key, name)) is { } master
                            && await PictureOfAsync(master, cancellationToken).ConfigureAwait(false) is { } picture)
                        {
                            return picture;
                        }
                    }
                }
            }
        }

        return null;
    }

    // The picture of one kept file, made once (Pictures); null where it is not there or cannot be drawn.
    private static async Task<ThumbnailRaster?> PictureOfAsync(string output, CancellationToken cancellationToken)
    {
        if (!File.Exists(output))
        {
            return null;
        }

        try
        {
            var file = new FileInfo(output);
            var key = (Path.GetFullPath(output), file.Length, file.LastWriteTimeUtc);
            if (Pictures.TryGetValue(key, out var kept))
            {
                return kept;
            }

            ThumbnailRaster made;
            await using (var stream = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true))
            {
                made = await ThumbnailRenderer.RenderAsync(stream, PictureEdge, cancellationToken).ConfigureAwait(false);
            }

            if (Pictures.Count >= 2 * Cap)
            {
                Pictures.Clear();
            }

            Pictures[key] = made;
            return made;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A finding, a file in the middle of being written, or one the renderer cannot draw: the next older result is tried.
            return null;
        }
    }

    /// <summary>The entry as <paramref name="report"/> says it stands (the words are made here, once).</summary>
    public static RecentProject Describe(RecentProject entry, WorkbenchReport report)
    {
        if (report.Refusal is { } refusal)
        {
            return entry with { State = RecentProjectState.Failed, StepsUpToDate = 0, StepsTotal = 0, Words = refusal };
        }

        var steps = report.Images.SelectMany(static image => image.Steps).Where(static step => step.State is not StepState.Off).ToList();
        var upToDate = steps.Count(static step => step.State is StepState.Kept or StepState.Ran or StepState.Derived);

        string? why = null;
        var what = string.Empty;
        foreach (var image in report.Images)
        {
            if (image.Refusal is { } imageWhy)
            {
                why = imageWhy;
                what = image.Name;
                break;
            }
        }
        if (why is null)
        {
            foreach (var step in steps)
            {
                if (step.State is StepState.Refused or StepState.Blocked)
                {
                    why = step.Message ?? StepStates.Words(step.State);
                    what = step.Operation;
                    break;
                }
            }
        }

        if (why is not null)
        {
            return entry with { State = RecentProjectState.Failed, StepsUpToDate = upToDate, StepsTotal = steps.Count, Words = $"{what} failed: {why}" };
        }

        return steps.Count > 0 && upToDate == steps.Count
            ? entry with { State = RecentProjectState.Finished, StepsUpToDate = upToDate, StepsTotal = steps.Count, Words = "Finished" }
            : entry with { State = RecentProjectState.Unfinished, StepsUpToDate = upToDate, StepsTotal = steps.Count, Words = $"{upToDate} of {steps.Count} {(steps.Count == 1 ? "step" : "steps")} up to date" };
    }
}

[JsonSerializable(typeof(RecentProjectsFile))]
internal partial class RecentProjectsJsonContext : JsonSerializerContext;

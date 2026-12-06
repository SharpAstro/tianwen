using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

// The Home screen's actions (#2581): the remembered projects load and refresh off the render thread and are handed to the frame, a
// card opens its project, Forget takes an entry off the list, and an open (or a New project's finish) records the project. The list
// is only ever read and written through WorkbenchRecentProjects, which goes through UpdateJsonAsync.
public sealed partial class WorkbenchActions
{
    // Home is not a Stage of its own: it is what the window shows whenever no project is on show and none is being opened. A separate
    // stage would be a second source of truth for the same fact (View is null), and every path that clears the project would have to
    // remember to set it.
    /// <summary>True when the Home screen is what the window shows: the workbench stage, no project on show and none on its way open.</summary>
    public bool OnHome => state.Stage == WorkbenchStage.Workbench && state.View is null && state.Opening is null;

    /// <summary>The Home screen's cards as last handed to the frame; empty before the list has been read.</summary>
    public ImmutableArray<RecentProject> HomeProjects => state.Home?.Projects ?? [];

    /// <summary>True until the Home list has been read from its file.</summary>
    public bool HomeLoading => state.Home is null or { Loading: true };

    // On the frame, from TryAdoptStatus: the first frame Home is shown (or shown again after a close) reads the list and refreshes
    // each card from its project, so the list is never trusted over the project itself.
    private void StartHomeLoadIfNeeded()
    {
        if (!OnHome || state.Home is not null)
        {
            return;
        }

        state.Home = new WorkbenchHome([], Loading: true);
        state.NeedsRedraw = true;
        // This visit's load has a token of its own: leaving Home (a project opened, a close) or the next visit cancels it, so a loop of
        // an earlier visit never hands its answer over a newer list.
        CancelHomeLoad();
        var own = CancellationTokenSource.CreateLinkedTokenSource(appToken);
        _homeLoad = own;
        tracker.RunGuarded(async ct =>
        {
            var listed = await WorkbenchRecentProjects.LoadAsync(external, ct);
            HandToFrame(() =>
            {
                if (state.Home is not null && !own.IsCancellationRequested)
                {
                    state.Home = new WorkbenchHome(listed, Loading: false);
                    state.NeedsRedraw = true;
                }
            });

            foreach (var entry in listed)
            {
                ct.ThrowIfCancellationRequested();
                RecentProject fresh;
                ThumbnailRaster? picture = null;
                try
                {
                    (fresh, picture) = await WorkbenchRecentProjects.ReadAsync(entry, runner, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One project that cannot be read says so on its own card; the others are still refreshed.
                    logger.LogWarning(ex, "The recent project {Folder} could not be refreshed", entry.Folder);
                    fresh = entry with { State = RecentProjectState.Failed, Words = $"Could not be read: {ex.Message}" };
                }

                // The card is replaced where it stands: the list never reorders while it is shown, and an entry forgotten meanwhile stays gone.
                HandToFrame(() =>
                {
                    if (state.Home is { } home && !own.IsCancellationRequested)
                    {
                        var pictures = picture is { } made ? home.Pictures.SetItem(WorkbenchRecentProjects.Normalise(entry.Folder), made) : home.Pictures;
                        state.Home = home with { Projects = [.. home.Projects.Select(each => SameFolder(each.Folder, entry.Folder) ? fresh : each)], Pictures = pictures };
                        state.NeedsRedraw = true;
                    }
                });
            }
        }, own.Token, logger, "Read the recent workbench projects", onError: _ => state.NeedsRedraw = true, onFinally: () =>
        {
            // The visit's linked source is released once its load has ended, by whichever of this and CancelHomeLoad takes it off
            // the field first (so it is disposed once, and never cancelled after); the closures above only read
            // IsCancellationRequested, which stays valid after Dispose.
            if (ReferenceEquals(Interlocked.CompareExchange(ref _homeLoad, null, own), own))
            {
                own.Dispose();
            }
            state.NeedsRedraw = true;
        });
    }

    private CancellationTokenSource? _homeLoad;

    // Cancels the load of the visit that is over (or about to be replaced).
    private void CancelHomeLoad()
    {
        if (Interlocked.Exchange(ref _homeLoad, null) is { } ended)
        {
            ended.Cancel();
            ended.Dispose();
        }
    }

    private static bool SameFolder(string a, string b)
        => string.Equals(WorkbenchRecentProjects.Normalise(a), WorkbenchRecentProjects.Normalise(b),
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// True when <paramref name="picked"/>, a folder the person picked, is the project at <paramref name="projectFolder"/>: the same folder, or
    /// the capture folder whose workdir it is (<see cref="WorkbenchProjects.ProjectFolderOf"/> opens that workdir). Pure, so the render thread may ask.
    /// </summary>
    internal static bool NamesProject(string picked, string projectFolder)
        => SameFolder(picked, projectFolder) || SameFolder(WorkbenchProjects.WorkdirOf(picked), projectFolder);

    /// <summary>A card's Open or Continue: opens the project of the card. A card whose folder is gone opens nothing (it offers Locate instead).</summary>
    public bool OpenRecent(string folder)
    {
        if (state.Home?.Projects.FirstOrDefault(each => SameFolder(each.Folder, folder)) is { State: RecentProjectState.Missing })
        {
            return false;
        }

        return OpenProject(folder);
    }

    /// <summary>The picture of a card's project (its last result, small), or null when none has been made.</summary>
    public ThumbnailRaster? HomePictureOf(string folder)
        => state.Home is { } home && home.Pictures.TryGetValue(WorkbenchRecentProjects.Normalise(folder), out var picture) ? picture : null;

    /// <summary>
    /// A card's Forget: takes the entry off the list and nothing else; the folder and its project are not touched. The card goes when the
    /// file's own answer says the entry is gone, and the cards that stay keep what their refresh found.
    /// </summary>
    public void ForgetRecent(string folder)
    {
        tracker.RunGuarded(async ct =>
        {
            var after = await WorkbenchRecentProjects.ForgetAsync(external, folder, ct);
            HandToFrame(() =>
            {
                if (state.Home is { } home)
                {
                    state.Home = home with { Projects = [.. home.Projects.Where(each => after.Any(kept => SameFolder(kept.Folder, each.Folder)))] };
                    state.NeedsRedraw = true;
                }
            });
        }, appToken, logger, "Forget a recent workbench project", onError: ex =>
        {
            logger.LogWarning(ex, "{Folder} was not forgotten", folder);
            state.NeedsRedraw = true;
        });
    }

    /// <summary>
    /// Close project: refused with <see cref="ChoiceWaits"/> while a run holds the project; otherwise the project on show is let go and
    /// the window is on Home again, which reads the list afresh (so the project just closed is on it, newest).
    /// </summary>
    public bool CloseProject()
    {
        if (ChoiceWaits is not null || state.View is null)
        {
            state.NeedsRedraw = true;
            return false;
        }

        CancelHomeLoad();
        _locating = null;
        // A read still on its way must not bring the project back: its number is superseded.
        Interlocked.Increment(ref state.ReadNumber);
        state.View = null;
        state.Frames = null;
        state.Plan = null;
        state.SelectedStep = -1;
        state.SelectedFrames = null;
        state.PreviewFrame = null;
        state.ChosenView = null;
        state.OriginalFile = null;
        state.OriginalNote = null;
        state.IsReading = false;
        state.RecordNextView = false;
        state.NewProjectRefusal = null;
        state.MasterRefusal = null;
        state.TreeRefusal = null;
        state.TreeNote = null;
        state.SettingRefusal = null;
        // What belongs to the closed project goes with it: a running grading is cancelled and its verdicts forgotten (the next project's
        // lights are graded afresh), and a workflow switch that was asked about is not applied to the next project.
        ForgetGrades();
        state.PendingSwitch = null;
        state.RunAfterStatus = false;
        state.SelectAfterStatus = -1;
        state.CommandLineOpen = false;
        state.ComparisonDeclined = false;
        state.Frames = null;
        state.Home = null;
        state.NeedsRedraw = true;
        return true;
    }

    // A missing card's Locate folder whose pick was handed to OpenProject: the card's folder and the folder picked. Once that pick's
    // project is on show, the old entry is taken off. Set only by ChooseProject after OpenProject took the pick; cleared by every
    // other open, by the answer (refused or not) and by Close project.
    private (string Missing, string Picked)? _locating;

    /// <summary>
    /// A missing card's Locate folder: the folder dialog of Open a project, and when the project found there is opened, the missing entry
    /// is forgotten so the list holds the project once, at its new place.
    /// </summary>
    public void LocateRecent(string missingFolder)
    {
        if (ChoiceWaits is not null)
        {
            return;
        }

        ChooseProject(locating: missingFolder);
    }

    // On the frame, as TryAdoptStatus adopts the answer of an open that asked to be remembered: the project goes on the Home list, newest.
    // Off the render thread; a failed write never fails the open.
    private void RecordOpened(WorkbenchView view)
    {
        // The answer ends a Locate folder whatever it says; only the answer for the folder that Locate picked forgets the missing entry.
        var located = _locating is { } pending && NamesProject(pending.Picked, view.Folder) ? pending.Missing : null;
        _locating = null;
        if (view.Refusal is not null || view.Project is null)
        {
            return;
        }

        var folder = view.Folder;
        var workflow = view.Project.Workflow ?? string.Empty;
        var target = view.ImageNames.IsDefaultOrEmpty ? WorkbenchOpening.NameOf(folder) : view.ImageNames[0];
        tracker.RunGuarded(async ct =>
        {
            var entry = new RecentProject { Folder = folder, Target = target, Workflow = workflow, LastOpened = timeProvider.GetUtcNow() };
            await WorkbenchRecentProjects.RecordAsync(external, entry, ct);
            if (located is not null && !SameFolder(located, folder) && !System.IO.File.Exists(WorkbenchProjectFile.PathIn(located)))
            {
                await WorkbenchRecentProjects.ForgetAsync(external, located, ct);
            }
        }, appToken, logger, "Remember the opened workbench project",
            onError: ex => logger.LogWarning(ex, "{Folder} was not remembered for the Home screen", folder));
    }
}

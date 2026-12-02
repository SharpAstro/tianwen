using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

/// <summary>One row of the project tree: a step of some image, or a frame group, with the runner's state for it.</summary>
/// <param name="Row">The Lib's row (kind, depth, image, edit index, label, detail).</param>
/// <param name="State">The runner's state for the step; null for a row that is not a step.</param>
/// <param name="Mark">The mark the state is drawn with.</param>
/// <param name="Words">The state in words, for the hover.</param>
/// <param name="Selected">True for the row the selection is on.</param>
/// <param name="Number">The step's number in its image, from 1; 0 for a row that is not a step.</param>
public sealed record WorkbenchTreeRow(WorkflowRow Row, StepState? State, string Mark, string Words, bool Selected, int Number)
{
    /// <summary>True while a run is working on this step: it reads running, whatever the last answer said, and offers no ▶.</summary>
    public bool Running { get; init; }

    /// <summary>True where a ▶ is offered: a step that can run, and is not running now.</summary>
    public bool Runs => !Running && State is not null && State is not (StepState.Refused or StepState.Blocked or StepState.Off);
}

// The project tree (#2553 section 3): the frames, the workflow as the Lib draws it, a ▶ on each step that runs every step up to it, and
// the steps added, removed and switched through the Lib's routines. Every mark is the runner's answer, never a click.
public sealed partial class WorkbenchActions
{
    private const string FramesSlot = "workbench.frames";
    private WorkbenchProject? _treeFor;
    private ImmutableArray<WorkflowRow> _tree = [];

    /// <summary>The mark a state is drawn with in the tree: a tick up to date, a turn stale, a circle not run yet, a warning refused.</summary>
    public static string TreeMarkFor(StepState state, bool changed) => state switch
    {
        StepState.Kept or StepState.Ran => "✓",
        StepState.WillRun => changed ? "↻" : "○",
        StepState.Refused or StepState.Blocked => "⚠",
        StepState.Off => "–",
        StepState.Derived => "∘",
        _ => "·",
    };

    /// <summary>True while a run is working on step <paramref name="index"/> of <paramref name="image"/>: the one place a step is said to be running.</summary>
    public bool IsRunningStep(string image, int index)
        => Jobs.State is { Running: true, StepIndex: var running } job && running == index && string.Equals(job.Image, image, StringComparison.Ordinal);

    /// <summary>The workflow's name: the built-in workflow the project was made from, or Steps for one with none.</summary>
    public string WorkflowTitle
        => (Opening?.Project?.Workflow ?? state.View?.Project?.Workflow) is { } id && BuiltInWorkflows.Find(id) is { } template ? template.Title : "Custom workflow";

    /// <summary>
    /// The project being opened, while the screen has no answer for it: set from the moment it is chosen (a project of another folder than
    /// the one on show) until the runner's answer is adopted. The screen says what it is doing from this and never that no project is open;
    /// null when a project is on show and only re-read (a run's end), so the answer on show is not hidden.
    /// </summary>
    public WorkbenchOpening? Opening
        => state.Opening is { } opening && (state.View is not { } shown || !string.Equals(shown.Folder, opening.Folder, StringComparison.Ordinal))
            ? opening
            : null;

    /// <summary>The project's rows as the tree draws them, each step in the runner's state.</summary>
    public ImmutableArray<WorkbenchTreeRow> Tree()
    {
        // A project on its way open lists the steps its file holds at once, each marked as being worked out (no runner answer yet).
        var view = state.View;
        var opening = Opening;
        var project = opening is { Project: { } opened } ? opened : view?.Project;
        if (project is null)
        {
            return [];
        }

        if (!ReferenceEquals(_treeFor, project))
        {
            _tree = WorkbenchWorkflows.Tree(project, catalog);
            _treeFor = project;
        }

        var rows = ImmutableArray.CreateBuilder<WorkbenchTreeRow>(_tree.Length);
        foreach (var row in _tree)
        {
            if (row.EditIndex < 0)
            {
                // The mockup draws steps only: a source (the comet track a step reads) and the result a split hands on (the stars) are
                // not steps and are said by the step that takes or gives them. A project image with no step yet keeps its name row, so
                // an empty workflow's tree still says what it would add steps to.
                if (row.Kind == WorkflowRowKind.Image && project.Images.FirstOrDefault(each => each.Name == row.Image) is { From: null })
                {
                    rows.Add(new WorkbenchTreeRow(row, null, string.Empty, string.Empty, false, 0));
                }

                continue;
            }

            var current = view is not null && opening is null && string.Equals(row.Image, view.ImageName, StringComparison.Ordinal);
            StepReport? step = null;
            if (view is null || opening is not null)
            {
                // Opening: no step has an answer yet, so none is marked up to date or not run yet.
            }
            else if (current && view.Image is { } shown && row.EditIndex < shown.Steps.Length)
            {
                step = StepAnswer(shown.Steps[row.EditIndex]);
            }
            else if (view.Reports.FirstOrDefault(r => string.Equals(r.Name, row.Image, StringComparison.Ordinal)) is { } report && row.EditIndex < report.Steps.Length)
            {
                step = report.Steps[row.EditIndex];
            }

            var selected = current && state.SelectedFrames is null && row.EditIndex == state.SelectedStep;
            if (step is not null && IsRunningStep(row.Image, row.EditIndex))
            {
                rows.Add(new WorkbenchTreeRow(row, step.State, StepWording.RunningMark, StepWording.Running, selected, row.EditIndex + 1) { Running = true });
                continue;
            }

            rows.Add(step is null
                ? new WorkbenchTreeRow(row, null, "·", string.Empty, selected, row.EditIndex + 1)
                : new WorkbenchTreeRow(row, step.State, TreeMarkFor(step.State, step.ChangedSinceLastRun),
                    StepStates.Words(step.State), selected, row.EditIndex + 1));
        }

        return rows.ToImmutable();
    }

    /// <summary>How many steps of the whole project are up to date, and how many there are: "9 of 13 up to date" (<see cref="StepWording.Count"/>).</summary>
    public (int Made, int Total) MadeCount()
    {
        var steps = state.View?.Reports.SelectMany(static r => r.Steps).ToList() ?? [];
        return (steps.Count(static s => s.State is StepState.Kept or StepState.Ran), steps.Count);
    }

    /// <summary>
    /// Selects a step of the tree. A step of the image on show is selected at once; one of another image opens that image with the step
    /// selected. Nothing runs and no state changes: a mark is the runner's answer.
    /// </summary>
    public void SelectTreeRow(string image, int editIndex)
    {
        state.SelectedFrames = null;
        state.PreviewFrame = null;
        EndInspect();
        if (state.View is not { } view)
        {
            return;
        }

        if (string.Equals(view.ImageName, image, StringComparison.Ordinal))
        {
            SelectStep(editIndex);
            state.NeedsRedraw = true;
            return;
        }

        if (ChoiceWaits is not null)
        {
            return;
        }

        // Opening another image: its status is read, then the step is selected (SelectAfterStatus).
        state.SelectedStep = -1;
        state.SelectAfterStatus = editIndex;
        OpenProject(view.Folder, image);
    }

    /// <summary>
    /// The ▶ of a row: selects the step and runs every step up to it, the kept ones kept and the stale and missing ones first, as the
    /// toolbar's button does. A row of another image opens that image first and runs when its status is in.
    /// </summary>
    public void RunToRow(string image, int editIndex)
    {
        if (_jobs.IsRunning || state.View is not { } view)
        {
            return;
        }

        if (string.Equals(view.ImageName, image, StringComparison.Ordinal))
        {
            SelectStep(editIndex);
            if (view.Image is { } shown && editIndex < shown.Steps.Length && shown.Steps[editIndex].State is not (StepState.Refused or StepState.Blocked or StepState.Off))
            {
                _jobs.TryStart(view.Folder, image, editIndex);
            }

            return;
        }

        if (ChoiceWaits is not null)
        {
            return;
        }

        state.RunAfterStatus = true;
        SelectTreeRow(image, editIndex);
    }

    /// <summary>Selects a frame group of the tree (Lights, Darks, Flats or Bias); its files are listed in the panel.</summary>
    public void SelectFrames(string name)
    {
        state.SelectedFrames = name;
        state.PreviewFrame = null;
        state.InspectCurrent = null;
        state.NeedsRedraw = true;
        RequestCalibration();
        // Grading reads the pixels of the lights, so it is asked once, at the first look at them, in the background.
        // Inspect, the Lights panel, reads the same lights through the Lib; any other group ends a Play.
        if (name == "Lights")
        {
            StartGrading();
            RequestInspection();
        }
        else
        {
            EndInspect();
        }
    }

    // The grade is the frame group panel's, not the import's: the lights of the inventory are graded in the background, a few at a time,
    // each frame released once graded, each judged by LightGrading.Verdict against its own group; the panel fills in as verdicts come.
    private void StartGrading()
    {
        if (state.LightsGraded || state.Frames?.Capture is not { } capture)
        {
            return;
        }

        var total = capture.Groups.Where(static g => g.Kind == DetectedGroupKind.Lights).Sum(static g => g.Files.Length);
        if (total == 0)
        {
            return;
        }

        state.LightsGraded = true;
        state.Grading = (0, total);
        state.NeedsRedraw = true;
        // The grading belongs to the capture folder it was started for: another folder's frames cancel it (ForgetGradesOfAnotherCapture)
        // and a progress that arrives for a folder no longer on show is dropped.
        var folder = state.Frames.Folder;
        var own = new CancellationTokenSource();
        _gradeCts = own;
        var progress = new InlineGradeProgress(each => HandToFrame(() => ApplyGrades(folder, each.Done, each.Total, each.Grades)));
        tracker.RunGuarded(async ct =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, own.Token);
            // One run answers the verdicts and the readings they came from, which Inspect draws from (it never grades again).
            var grading = await CaptureDetection.GradeWithReadingsAsync(capture, new CaptureGradingOptions { Progress = progress }, linked.Token);
            HandToFrame(() =>
            {
                ApplyGrades(folder, total, total, grading.Verdicts);
                if (string.Equals(state.Frames?.Folder, folder, StringComparison.Ordinal))
                {
                    state.LightReadings = grading.Readings;
                    if (state.SelectedFrames == "Lights")
                    {
                        RequestInspection();
                    }
                }
            });
        }, appToken, logger, "Grade the lights of the capture in the background",
            onError: ex => HandToFrame(() =>
            {
                if (own.IsCancellationRequested || !string.Equals(state.Frames?.Folder, folder, StringComparison.Ordinal))
                {
                    return;
                }

                state.Grading = (0, 0);
                state.LightsGraded = false;
                state.TreeRefusal = $"The lights were not graded: {ex.Message}";
            }),
            onFinally: () => state.NeedsRedraw = true);
    }

    private sealed class InlineGradeProgress(Action<CaptureGradeProgress> report) : IProgress<CaptureGradeProgress>
    {
        public void Report(CaptureGradeProgress value) => report(value);
    }

    // Takes a grading answer between frames: never an older one over a newer one, and the files of the panel carry the verdicts.
    private void ApplyGrades(string folder, int done, int total, IReadOnlyDictionary<string, DetectedGrade> grades)
    {
        if (!string.Equals(state.Frames?.Folder, folder, StringComparison.Ordinal) || done < state.Grading.Done)
        {
            return;
        }

        state.LightGrades = grades;
        state.Grading = done >= total ? (total, total) : (done, total);
        if (state.Frames is { } frames)
        {
            state.Frames = WithGrades(frames, grades);
        }

        state.NeedsRedraw = true;
    }

    // Grades are one capture's: when the frames that come in are another folder's, the running grade is cancelled and what it
    // found is forgotten, so the new capture's lights are graded and show none of the old one's verdicts.
    private void ForgetGradesOfAnotherCapture(string folder)
    {
        if (state.Frames is { } shown && !string.Equals(shown.Folder, folder, StringComparison.Ordinal))
        {
            ForgetGrades();
        }
    }

    private void ForgetGrades()
    {
        _gradeCts?.Cancel();
        _gradeCts = null;
        state.LightsGraded = false;
        state.LightGrades = ImmutableDictionary<string, DetectedGrade>.Empty;
        state.LightReadings = state.LightReadings.Clear();
        state.Grading = (0, 0);
    }

    private CancellationTokenSource? _gradeCts;

    private static WorkbenchFrames WithGrades(WorkbenchFrames frames, IReadOnlyDictionary<string, DetectedGrade> grades)
        => grades.Count == 0
            ? frames
            : frames with
            {
                Groups = [.. frames.Groups.Select(group => group.Name != "Lights"
                    ? group
                    : group with { Details = [.. group.Details.Select(file => grades.TryGetValue(file.Place, out var grade) ? file with { Grade = grade } : file)] })],
            };

    /// <summary>The selected frame group; null while a step is selected.</summary>
    public WorkbenchFrameGroup? SelectedFrameGroup
        => state.SelectedFrames is { } name ? state.Frames?.Groups.FirstOrDefault(g => g.Name == name) : null;

    /// <summary>The capture the project's frames are in: the folder above the project's <c>workdir</c>; null for a project made elsewhere.</summary>
    /// <summary>Whether the open project was made from a capture folder (its folder is that folder's workdir), so it has frames to list.</summary>
    public bool HasCaptureFolder => state.View is { } view && CaptureFolderOf(view) is not null;

    private static string? CaptureFolderOf(WorkbenchView view)
    {
        var folder = view.Folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(Path.GetFileName(folder), "workdir", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(folder) : null;
    }

    // Reads what the capture folder holds once for each project shown, off the render thread, for the tree's Frames section.
    private void RequestFrames(WorkbenchView view, bool force = false)
    {
        if (CaptureFolderOf(view) is not { } capture || (!force && string.Equals(state.Frames?.Folder, capture, StringComparison.Ordinal)))
        {
            return;
        }

        tracker.RunExclusive<WorkbenchFrames>(FramesSlot, async ct =>
            {
                var detected = await CaptureDetection.DetectAsync(capture, new CaptureDetectionOptions
                {
                    Reassigned = await WorkbenchProjects.ReassignmentsAsync(capture, ct),
                    GradeLights = false,
                }, ct);
                ImmutableArray<DetectedFile> Of(params DetectedGroupKind[] kinds)
                    => [.. detected.Groups.Where(g => kinds.Contains(g.Kind)).SelectMany(static g => g.Files)];
                WorkbenchFrameGroup Group(string name, params DetectedGroupKind[] kinds)
                {
                    var files = Of(kinds);
                    return new WorkbenchFrameGroup(name, [.. files.Select(static f => f.Place)])
                    {
                        Details = files,
                        Detail = DetailOf(detected, files, kinds),
                    };
                }

                // The four a stack always takes are always listed; flat darks, files that need a look and files not stacked only
                // where the capture has them, so each can be seen and reassigned from the workbench as from the Import page.
                var groups = ImmutableArray.CreateBuilder<WorkbenchFrameGroup>();
                groups.Add(Group("Lights", DetectedGroupKind.Lights));
                groups.Add(Group("Darks", DetectedGroupKind.Darks));
                groups.Add(Group("Flats", DetectedGroupKind.Flats));
                groups.Add(Group("Bias", DetectedGroupKind.Bias));
                foreach (var (name, kind) in new[] { ("Flat darks", DetectedGroupKind.FlatDarks), ("Needs a look", DetectedGroupKind.NeedsALook), ("Not stacked", DetectedGroupKind.NotStacked) })
                {
                    if (Group(name, kind) is { Files.Length: > 0 } present)
                    {
                        groups.Add(present);
                    }
                }

                return new WorkbenchFrames(capture, groups.ToImmutable(), WorkflowFacts.From(detected).TargetName, detected);
            }, appToken, logger, "Read what the capture folder holds",
            onError: _ => state.Frames = new WorkbenchFrames(capture, []),
            onFinally: () => state.NeedsRedraw = true);
    }

    // The group's detail line as the Import page words it (the detection's own), with the sensor temperature the files share when they share one.
    internal static string DetailOf(DetectedCapture detected, ImmutableArray<DetectedFile> files, DetectedGroupKind[] kinds)
    {
        // A panel that merges several groups (the lights) says each distinct detail once, so no group is described by another's line.
        var detail = string.Join("; ", detected.Groups.Where(g => kinds.Contains(g.Kind) && g.Detail.Length > 0).Select(static g => g.Detail).Distinct());
        var temperatures = files.Select(static f => f.SensorTemperatureC).Where(static t => float.IsFinite(t)).Distinct().Take(2).ToList();
        if (temperatures.Count == 1 && !detail.Contains('°'))
        {
            var temperature = CaptureWords.Temperature(temperatures[0]);
            detail = detail.Length == 0 ? temperature : $"{detail} · {temperature}";
        }

        return detail;
    }

    // Takes the frames answer once it is in, between frames.
    private void TryAdoptFrames()
    {
        if (tracker.TryCollect<WorkbenchFrames>(FramesSlot, out var frames) && frames is not null)
        {
            ForgetGradesOfAnotherCapture(frames.Folder);
            state.Frames = WithGrades(frames, state.LightGrades);
            state.NeedsRedraw = true;
            // The Lights were on show before the inventory came in (or came in again after a reassignment): grading starts now.
            if (state.SelectedFrames == "Lights")
            {
                StartGrading();
            }
        }
    }

    /// <summary>The operations a "+ Step" can add: those that take no image beyond the one the steps go on from.</summary>
    public ImmutableArray<(string Id, string Title)> AddableSteps()
        => [.. catalog.All.Where(static o => o.Description.ExtraInputs.All(static role => role.Optional))
            .Select(static o => (o.Description.Id, o.Description.Title)).OrderBy(static t => t.Title, StringComparer.Ordinal)];

    /// <summary>
    /// Adds a step of the operation after the selected one, through <see cref="WorkbenchWorkflows.AddStepAsync"/>; the new step is then selected.
    /// With a frame group selected (no step shown as selected) or no step selected it goes at the end of the image's steps.
    /// </summary>
    public void AddStepAfterSelected(string operationId)
    {
        // One read of the view and the selection: a selected step counts only when it is inside the image the view shows.
        var inGroup = state.SelectedFrames is not null;
        var hasStep = TrySelected(out var selectedView, out _, out var selectedIndex);
        var selectedStep = hasStep && !inGroup;
        var view = hasStep ? selectedView : state.View;
        if (_jobs.IsRunning || view is not { ImageName: { } image })
        {
            return;
        }

        var after = selectedStep ? selectedIndex : (view.Image?.Steps.Length ?? 0) - 1;
        state.TreeRefusal = null;
        tracker.RunGuarded(async ct =>
        {
            var result = await WorkbenchWorkflows.AddStepAsync(view.Folder, catalog, image, after, operationId, null, ct);
            if (result.Refusal is { } refusal)
            {
                HandToFrame(() => state.TreeRefusal = $"The step was not added: {refusal}");
                return;
            }

            HandToFrame(() =>
            {
                state.SelectAfterStatus = after + 1;
                state.SelectedFrames = null;
                OpenProjectNow(view.Folder, image);
            });
        }, appToken, logger, "Add a step to the workbench project",
            onError: ex => HandToFrame(() => state.TreeRefusal = $"The step was not added: {ex.Message}"),
            onFinally: () => state.NeedsRedraw = true);
    }

    /// <summary>Removes the selected step, through <see cref="WorkbenchWorkflows.RemoveStepAsync"/>; the step before it is then selected.</summary>
    public void RemoveSelected()
    {
        if (_jobs.IsRunning || state.SelectedFrames is not null || !TrySelected(out var view, out _, out var index)
            || view.ImageName is not { } image)
        {
            return;
        }

        state.TreeRefusal = null;
        tracker.RunGuarded(async ct =>
        {
            var result = await WorkbenchWorkflows.RemoveStepAsync(view.Folder, catalog, image, index, ct);
            if (result.Refusal is { } refusal)
            {
                HandToFrame(() => state.TreeRefusal = $"The step was not removed: {refusal}");
                return;
            }

            HandToFrame(() =>
            {
                state.SelectAfterStatus = Math.Max(0, index - 1);
                OpenProjectNow(view.Folder, image);
            });
        }, appToken, logger, "Remove a step from the workbench project",
            onError: ex => HandToFrame(() => state.TreeRefusal = $"The step was not removed: {ex.Message}"),
            onFinally: () => state.NeedsRedraw = true);
    }

    /// <summary>The words that ask before a workflow replaces the person's changes to the steps.</summary>
    public static string SwitchWords(int changes)
        => $"Your {(changes == 1 ? "1 change" : $"{changes} changes")} to the steps {(changes == 1 ? "is" : "are")} replaced; results that are up to date are kept.";

    /// <summary>
    /// Switches the workflow of the project. Asks first (<see cref="WorkbenchState.PendingSwitch"/>) only when the steps were changed by
    /// hand, counted by <see cref="WorkbenchWorkflows.HandChanges"/>; otherwise applies it at once.
    /// </summary>
    public void SwitchWorkflow(string id)
    {
        if (_jobs.IsRunning || state.View is not { Project: { } project } view || string.Equals(project.Workflow, id, StringComparison.Ordinal))
        {
            return;
        }

        var changes = WorkbenchWorkflows.HandChanges(project);
        if (changes > 0)
        {
            state.PendingSwitch = new WorkbenchSwitch(id, changes);
            state.NeedsRedraw = true;
            return;
        }

        ApplyWorkflow(view, id);
    }

    /// <summary>The person agreed to replace their changes: applies the workflow they chose.</summary>
    public void ConfirmSwitch()
    {
        if (state.PendingSwitch is { } pending && state.View is { } view)
        {
            state.PendingSwitch = null;
            ApplyWorkflow(view, pending.Id);
        }
    }

    /// <summary>The person kept their steps: nothing is replaced.</summary>
    public void CancelSwitch()
    {
        state.PendingSwitch = null;
        state.NeedsRedraw = true;
    }

    // The Lib's apply routine, with the facts of the capture read afresh (the person's reassignments included), then the project is read again.
    private void ApplyWorkflow(WorkbenchView view, string id)
    {
        var capture = CaptureFolderOf(view);
        if (capture is null)
        {
            state.TreeRefusal = "This project has no capture folder, so there are no frames to fit a workflow to.";
            state.NeedsRedraw = true;
            return;
        }

        state.TreeRefusal = null;
        tracker.RunGuarded(async ct =>
        {
            var detected = await CaptureDetection.DetectAsync(capture, new CaptureDetectionOptions
            {
                Reassigned = await WorkbenchProjects.ReassignmentsAsync(capture, ct),
                GradeLights = false,
            }, ct);
            var applied = await WorkbenchWorkflows.ApplyAsync(capture, id, WorkflowFacts.From(detected), ct);
            if (applied.Refusal is { } refusal)
            {
                HandToFrame(() => state.TreeRefusal = $"The workflow was not used: {refusal}");
                return;
            }

            HandToFrame(() =>
            {
                state.SelectedStep = -1;
                state.SelectedFrames = null;
                OpenProjectNow(view.Folder, null);
            });
        }, appToken, logger, "Switch the workflow of the workbench project",
            onError: ex => HandToFrame(() => state.TreeRefusal = $"The workflow was not used: {ex.Message}"),
            onFinally: () => state.NeedsRedraw = true);
    }

    /// <summary>Where the person's choice of log level is kept; the host sets it (<see cref="WorkbenchLogLevelSettings"/>), a test leaves it null.</summary>
    public Action<TianWen.Lib.Imaging.Workbench.StepLogLevel>? LogLevelChosen { get; set; }

    /// <summary>Chooses how much the log shows. It reads the lines the run kept at every level, so it works on a run that ended too.</summary>
    public void SetLogLevel(TianWen.Lib.Imaging.Workbench.StepLogLevel level)
    {
        if (state.LogLevel == level)
        {
            return;
        }

        state.LogLevel = level;
        state.NeedsRedraw = true;
        LogLevelChosen?.Invoke(level);
    }

    /// <summary>The selected step's title for the toolbar's button; null where no step is selected.</summary>
    public string? SelectedStepTitle
        => state.SelectedFrames is null && TrySelected(out _, out var image, out var index)
            ? ItemFor(StepAnswer(image.Steps[index])).Title
            : null;

    /// <summary>What running the selected step will do and what is kept, in words: "Runs Remove stars, then Denoise. Steps 1 to 5 are kept."</summary>
    public string EmptyStateWords()
    {
        // The steps and the index come from one read of the view and the selection (TrySelected), so they agree.
        if (!TrySelected(out _, out var image, out var selected))
        {
            return "Select a step to see its output.";
        }

        var steps = ItemsOf(image);

        var step = steps[selected];
        if (step.State is StepState.Refused or StepState.Blocked)
        {
            return step.Message is { Length: > 0 } message ? $"{step.Words}: {message}" : step.Words;
        }

        if (step.State is StepState.Off)
        {
            return "This step is switched off, so it makes nothing; the steps after it take its input.";
        }

        if (state.Plan is not { } plan || plan.Index != selected)
        {
            return "Reading what a run to this step needs.";
        }

        var runs = steps.Take(selected + 1).Where(static s => s.State is StepState.WillRun).Select(static s => s.Title).ToList();
        var kept = steps.Take(selected).Where(static s => s.State is StepState.Kept or StepState.Ran).Select(static s => s.Index + 1).ToArray();
        var text = runs.Count == 0
            ? "Kept: nothing to run."
            : $"Runs {JoinWords(runs)}.";
        return kept.Length == 0 ? text : $"{text} {(kept.Length == 1 ? "Step" : "Steps")} {Ranges(kept)} {(kept.Length == 1 ? "is" : "are")} kept.";
    }

    private static string JoinWords(List<string> titles)
        => titles.Count == 1 ? titles[0] : $"{string.Join(", ", titles.Take(titles.Count - 1))}, then {titles[^1]}";

    /// <summary>The target of the capture the project was made from, for the top bar; empty while the capture is unread or names none.</summary>
    public string Target => state.Frames?.Target ?? string.Empty;

    /// <summary>The plan sentence beside the toolbar's buttons; empty where no step is selected.</summary>
    public string PlanWords() => SelectedStepTitle is null ? string.Empty : EmptyStateWords();

    /// <summary>The frame detail of the file the canvas shows from a frame group, or null.</summary>
    public DetectedFile? PreviewedFile
        => state.SelectedFrames is not null && state.PreviewFrame is { } path
            ? SelectedFrameGroup?.Details.FirstOrDefault(d => string.Equals(d.FullPath, path, StringComparison.OrdinalIgnoreCase))
            : null;

    /// <summary>The selected step's title and whether it is stale (changed since its last run) for the canvas caption; null where no step is selected.</summary>
    public (string Title, bool Stale, string? Input)? SelectedStepCaption
    {
        get
        {
            if (state.SelectedFrames is not null || !TrySelected(out _, out var image, out var index))
            {
                return null;
            }

            var item = ItemFor(StepAnswer(image.Steps[index]));
            var input = index > 0 ? ItemFor(StepAnswer(image.Steps[index - 1])).Title : null;
            return (item.Title, item.Changed, input);
        }
    }

    /// <summary>
    /// The run's elapsed time, and while it runs a remaining time only where it is measured from the running phase's own rate:
    /// "1 min 12 s" or "1 min 12 s, about 2 min left". Empty before any run.
    /// </summary>
    public string RunTiming()
    {
        var job = _jobs.State;
        var elapsed = job.Elapsed(_jobs.Time);
        if (elapsed <= TimeSpan.Zero)
        {
            return string.Empty;
        }

        return job.Remaining(_jobs.Time) is { } left ? $"{Duration(elapsed)}, about {Duration(left)} left" : Duration(elapsed);
    }

    /// <summary>A span as a person says it: "41 s", "1 min 12 s", "2 h 5 min"; never finer than a second.</summary>
    public static string Duration(TimeSpan span)
    {
        var seconds = (long)Math.Round(Math.Max(span.TotalSeconds, 0));
        return seconds switch
        {
            < 60 => $"{seconds} s",
            < 3600 => seconds % 60 == 0 ? $"{seconds / 60} min" : $"{seconds / 60} min {seconds % 60} s",
            _ => seconds % 3600 / 60 == 0 ? $"{seconds / 3600} h" : $"{seconds / 3600} h {seconds % 3600 / 60} min",
        };
    }

    /// <summary>The last run and where it is, for the status strip: its words, the fraction where the operation reports one, and the outcome.</summary>
    public (string Words, double? Fraction, bool Failed) LastRun()
    {
        var job = _jobs.State;
        if (!job.Running && job.Outcome is WorkbenchJobOutcome.None)
        {
            return ("No run yet", null, false);
        }

        return (job.Words, job.Running ? job.Fraction : null, !job.Running && job.Outcome is WorkbenchJobOutcome.Stopped or WorkbenchJobOutcome.Failed);
    }
}

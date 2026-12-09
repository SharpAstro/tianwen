using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Astrometry.Comets;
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
        StepState.Off => StepWording.OffMark,
        StepState.Derived => StepWording.MadeWhenNeededMark,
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
        => state.Opening is { } opening && (state.View is not { } shown || !NamesProject(opening.Folder, shown.Folder))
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
        // The one count Home's card shows too (StepStates.CountUpToDate): a step made when needed counts once what it reads is made.
        return state.View is { } view ? StepStates.CountUpToDate(view.Reports) : (0, 0);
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
        // The grades are the Grade step's: a first look at the lights runs the chain up to it where it is not made (#2649).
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

    // The grades are the Grade step's (#2649): its finding, kept in the store, is read once the step is made; where it is not, the chain is
    // run up to it as the row's play mark would run it, without moving the selection off Lights, and the status read after that run
    // brings the finding in (TryAdoptStatus). Nothing grades in the background: the window has one grading path, the stack's.
    private void StartGrading()
    {
        if (state.View is not { } view || GradeStepOf(view) is not { } grade)
        {
            return;
        }

        if (grade.Step.State is StepState.Kept or StepState.Ran && grade.Step.Output is { } finding)
        {
            AdoptGradeFinding(finding);
            return;
        }

        if (state.LightsGraded || _jobs.IsRunning || grade.Step.State is StepState.Refused or StepState.Blocked or StepState.Off)
        {
            return;
        }

        // Asked once for this capture: the run's end reads the status again, which brings the finding in.
        state.LightsGraded = true;
        _jobs.TryStart(view.Folder, grade.Image, grade.Step.Index);
    }

    // The project's Grade step and the image it is in; null for a project that has none (one made before #2649).
    private static (string Image, StepReport Step)? GradeStepOf(WorkbenchView view)
    {
        foreach (var image in view.Reports)
        {
            foreach (var step in image.Steps)
            {
                if (string.Equals(step.Operation, GradeOperation.Id, StringComparison.Ordinal))
                {
                    return (image.Name, step);
                }
            }
        }

        return null;
    }

    // The finding on show, so a status read that names the same file does not read it again.
    private string? _adoptedFinding;

    // Reads Grade's finding off the render thread and hands the verdicts and the readings to the frame: the file panel's grade cells and
    // Inspect's numbers both come from it.
    private void AdoptGradeFinding(string finding)
    {
        if (string.Equals(_adoptedFinding, finding, StringComparison.Ordinal))
        {
            return;
        }

        _adoptedFinding = finding;
        tracker.RunGuarded(_ =>
        {
            var read = GradeFinding.Read(finding);
            HandToFrame(() =>
            {
                if (!string.Equals(_adoptedFinding, finding, StringComparison.Ordinal))
                {
                    return;
                }

                if (read is null)
                {
                    _adoptedFinding = null;
                    state.TreeRefusal = $"The grades could not be read from {finding}: run Grade again.";
                    return;
                }

                var verdicts = read.Verdicts();
                state.Grading = (0, 0);
                state.LightGrades = verdicts;
                state.LightReadings = read.GradesByPlace();
                if (state.Frames is { } frames)
                {
                    state.Frames = WithGrades(frames, verdicts);
                }

                if (state.SelectedFrames == "Lights")
                {
                    RequestInspection();
                }

                state.NeedsRedraw = true;
            });
            return Task.CompletedTask;
        }, appToken, logger, "Read the grades of the lights",
            onError: ex => HandToFrame(() =>
            {
                _adoptedFinding = null;
                state.TreeRefusal = $"The grades could not be read: {ex.Message}";
            }));
    }

    // While the Grade step runs, the frames panel and Inspect say how far it is, in lights, from the job's own count; at its end the count
    // is cleared and the finding speaks.
    private void SyncGradingWithTheJob()
    {
        var job = _jobs.State;
        if (job.Running && state.View is { } view && GradeStepOf(view) is { } grade
            && string.Equals(grade.Image, job.Image, StringComparison.Ordinal) && grade.Step.Index == job.StepIndex)
        {
            var lights = state.Frames?.Capture?.Groups.Where(static g => g.Kind == DetectedGroupKind.Lights).Sum(static g => g.Files.Length) ?? 0;
            (int Done, int Total) now = job.Detail is { Total: > 0 } detail && detail.Phase.StartsWith("calibrating lights", StringComparison.Ordinal)
                ? (Math.Min(detail.Done, detail.Total), detail.Total)
                : (0, Math.Max(lights, 1));
            _gradingFromJob = true;
            if (now != state.Grading)
            {
                state.Grading = now;
                state.NeedsRedraw = true;
            }
        }
        else if (_gradingFromJob)
        {
            // The count this set is cleared once, when the Grade step's run ends; a count set elsewhere is left as it is.
            _gradingFromJob = false;
            state.Grading = (0, 0);
            state.NeedsRedraw = true;
        }
    }

    // True while state.Grading is the running Grade step's count.
    private bool _gradingFromJob;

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
        _adoptedFinding = null;
        state.LightsGraded = false;
        state.LightGrades = ImmutableDictionary<string, DetectedGrade>.Empty;
        state.LightReadings = state.LightReadings.Clear();
        state.Grading = (0, 0);
    }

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
        state.TreeNote = null;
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
        state.TreeNote = null;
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

    // The projects whose workflow was renewed (or found as it is) this session: each is looked at once, so a step refused for another
    // reason never renews the project at every status. Touched on the render thread only (TryAdoptStatus).
    private readonly HashSet<string> _renewChecked = new(StringComparer.Ordinal);

    /// <summary>
    /// How a workflow the person chose asks for a comet's track; null asks JPL Horizons. A renewal never asks it
    /// (<see cref="DeclineTrack"/>). A test hands a fake to see who asks.
    /// </summary>
    internal Func<CometTrackRequest, CancellationToken, Task<(CometTrack? Track, string? Refusal)>>? FetchTrack { get; set; }

    /// <summary>
    /// A renewal's answer to a comet track that is not at hand. A renewal happens on an open nobody pressed anything for, so it never
    /// asks the network: the comet stack stays refused, as it was, until the person makes the project again.
    /// </summary>
    internal static readonly Func<CometTrackRequest, CancellationToken, Task<(CometTrack? Track, string? Refusal)>> DeclineTrack
        = static (_, _) => Task.FromResult<(CometTrack? Track, string? Refusal)>((null, "an open of a project does not ask the network"));

    /// <summary>What a renewal passes as its answer to the track question; a test replaces it to see that a renewal asks it, and only it.</summary>
    internal Func<CometTrackRequest, CancellationToken, Task<(CometTrack? Track, string? Refusal)>> RenewalFetchTrack { get; set; } = DeclineTrack;

    /// <summary>The words under the tree once a project's steps were renewed to its workflow's current ones.</summary>
    public static string RenewedWords(string workflowTitle)
        => $"Updated to the current {workflowTitle} steps (none had been changed by hand). Steps that are the same keep their results.";

    /// <summary>
    /// A project made by a workflow whose steps nobody changed (no hand changes) and one of which is refused, as a step the workflow of an
    /// earlier version put where it cannot stand (a crop straight after the stack), is written again from its workflow as it is today, once a
    /// session. Nothing of the person's is lost: there are no hand changes, the frame kinds they set are kept, and a step that is the same
    /// finds its result by its key. A project whose workflow gives the same steps is left as it is and nothing is said.
    /// </summary>
    internal void RenewOutgrownWorkflow(WorkbenchView view)
    {
        if (_jobs.IsRunning || view.Project is not { Workflow: { } id } project || BuiltInWorkflows.Find(id) is null
            || !view.Reports.Any(static report => report.Steps.Any(static step => step.State is StepState.Refused))
            || WorkbenchWorkflows.HandChanges(project) != 0 || CaptureFolderOf(view) is null || !_renewChecked.Add(view.Folder))
        {
            return;
        }

        ApplyWorkflow(view, id, renewing: project);
    }

    // The Lib's apply routine, with the facts of the capture read afresh (the person's reassignments included), then the project is read again.
    // Renewing an outgrown project (RenewOutgrownWorkflow), a workflow that gives the steps the project has is no change: nothing is read again.
    private void ApplyWorkflow(WorkbenchView view, string id, WorkbenchProject? renewing = null)
    {
        var capture = CaptureFolderOf(view);
        if (capture is null)
        {
            state.TreeRefusal = "This project has no capture folder, so there are no frames to fit a workflow to.";
            state.NeedsRedraw = true;
            return;
        }

        state.TreeRefusal = null;
        state.TreeNote = null;
        var asked = Volatile.Read(ref state.ReadNumber);
        tracker.RunGuarded(async ct =>
        {
            var detected = await CaptureDetection.DetectAsync(capture, new CaptureDetectionOptions
            {
                Reassigned = await WorkbenchProjects.ReassignmentsAsync(capture, ct),
                GradeLights = false,
            }, ct);
            // Renewing happens on an open nobody pressed anything for, so it never asks the network (DeclineTrack); a workflow the person
            // chose asks through FetchTrack, Horizons where none is given.
            var options = renewing is not null ? new WorkflowApplyOptions { FetchTrack = RenewalFetchTrack }
                : FetchTrack is { } fetch ? new WorkflowApplyOptions { FetchTrack = fetch }
                : null;
            var applied = await WorkbenchWorkflows.ApplyAsync(capture, id, WorkflowFacts.From(detected), options, ct);
            if (applied.Refusal is { } refusal)
            {
                HandToFrame(() => state.TreeRefusal = $"The workflow was not used: {refusal}");
                return;
            }

            // What a workflow wrote is its origin: the same origin is the same steps, so a renewal that changed nothing says nothing.
            if (renewing is not null && applied.Project is { } written && written.WorkflowOrigin.SequenceEqual(renewing.WorkflowOrigin))
            {
                return;
            }

            var title = BuiltInWorkflows.Find(id)?.Title ?? id;
            HandToFrame(() =>
            {
                // A renewal answers for the project it was asked of: one closed, switched or started a run on while it was on its way
                // is left alone, never brought back or read again over what the person did since. Any open or close since the ask has
                // bumped the read number, even one whose answer is not yet on show (View still names this project until it is).
                if (renewing is not null && (Volatile.Read(ref state.ReadNumber) != asked || _jobs.IsRunning
                    || state.View is not { } shown || !NamesProject(view.Folder, shown.Folder)))
                {
                    // A read of this same project began meanwhile (an image chosen): it may have read the steps from before the renewal
                    // wrote them, so the project is looked at again rather than left with its refused step and no note until the next
                    // open. Its status, when it lands, looks (TryAdoptStatus); one already on show is looked at now. A renewal that finds
                    // the steps current says nothing.
                    if (!_jobs.IsRunning && state.View is { } same && NamesProject(view.Folder, same.Folder))
                    {
                        _renewChecked.Remove(view.Folder);
                        if (!state.IsReading)
                        {
                            RenewOutgrownWorkflow(same);
                        }
                    }

                    return;
                }

                state.SelectedStep = -1;
                state.SelectedFrames = null;
                state.TreeNote = renewing is null ? null : RenewedWords(title);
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

    /// <summary>What the disabled Run says where the selected step and every step before it are up to date: the one wording of that state.</summary>
    public const string NothingToRunWords = "Up to date: nothing to run.";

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
        // Nothing to run means the selected step is up to date too, so the steps before it are not listed as if they alone were kept.
        if (runs.Count == 0)
        {
            return NothingToRunWords;
        }

        var text = $"Runs {JoinWords(runs)}.";
        return kept.Length == 0 ? text : $"{text} {(kept.Length == 1 ? "Step" : "Steps")} {Ranges(kept)} {(kept.Length == 1 ? "is" : "are")} kept.";
    }

    private static string JoinWords(List<string> titles)
        => titles.Count == 1 ? titles[0] : $"{string.Join(", ", titles.Take(titles.Count - 1))}, then {titles[^1]}";

    /// <summary>The target of the capture the project was made from, for the top bar; empty while the capture is unread or names none.</summary>
    public string Target => state.Frames?.Target ?? string.Empty;

    /// <summary>The plan sentence the toolbar's Run says on hover; empty where no step is selected.</summary>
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

    /// <summary>
    /// What the window's taskbar button shows, from the same run the status strip reads (<see cref="LastRun"/>): the run's fraction while
    /// its step reports one, a pulse while it does not, and nothing when no run goes. The host applies it to the window only when it
    /// changes, so a person sees a long stack or grade move while the window is behind others.
    /// </summary>
    public WindowProgress TaskbarProgress()
    {
        var job = _jobs.State;
        if (!job.Running)
        {
            return WindowProgress.None;
        }

        return job.Fraction is { } fraction
            ? new WindowProgress(WindowProgressKind.Normal, (float)Math.Clamp(fraction, 0d, 1d))
            : new WindowProgress(WindowProgressKind.Indeterminate, 0f);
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

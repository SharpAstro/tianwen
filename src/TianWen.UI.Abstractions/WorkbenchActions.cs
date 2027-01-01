using System;
using System.IO;
using System.Linq;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

/// <summary>One step of the step bar: what to draw, taken from the runner's report and the operation's own description.</summary>
/// <param name="Index">The step's place in the edit list, from 0.</param>
/// <param name="Title">The operation's title (its id for an operation this computer does not know).</param>
/// <param name="State">The runner's state for the step.</param>
/// <param name="Words">The state in words (<see cref="StepStates.Words"/>).</param>
/// <param name="Mark">The state's mark: a tick for a step that is kept.</param>
/// <param name="Changed">True when the project recorded another key for the step since a run last ran it.</param>
/// <param name="Message">Why the step was refused or blocked; null otherwise.</param>
public sealed record WorkbenchStepItem(int Index, string Title, StepState State, string Words, string Mark, bool Changed, string? Message)
{
    /// <summary>The step's title: the tree row and the panel carry no step number.</summary>
    public string Label => Title;

    /// <summary>The step's whole text for a hover, which the tree row may have cut short.</summary>
    public string Hover => $"{Title}: {Words}{(Message is { Length: > 0 } ? $". {Message}" : string.Empty)}"
        + (Changed ? ". Changed since the last run." : string.Empty);

    /// <summary>
    /// The state as the mockup words it, one line the panel shows beside the mark: <c>Up to date</c>, <c>Stale: Deblur ran again,
    /// so this runs again</c>, <c>Not run yet</c>, <c>Running</c>, <c>Refused: why</c>. The runner's message is folded in, so it is said once.
    /// </summary>
    public string StateLine { get; init; } = string.Empty;

    /// <summary>True while a run is working on this step: the tree row and the panel show it running, whatever the last answer said.</summary>
    public bool Running { get; init; }
}

/// <summary>One setting shown in a step's panel.</summary>
/// <param name="Name">The setting's name in the settings JSON.</param>
/// <param name="Value">Its value as the operation reads it (the canonical settings, so a default shows as its value).</param>
/// <param name="Summary">What it does (<see cref="OperationSetting.Summary"/>); empty where the operation does not describe it.</param>
public sealed record WorkbenchSettingItem(string Name, string Value, string Summary);

/// <summary>What the selected step's panel shows.</summary>
public sealed record WorkbenchStepPanel(
    WorkbenchStepItem Step,
    string Summary,
    ImmutableArray<WorkbenchSettingItem> Settings,
    string? SettingsRefusal,
    string ServedBy,
    ImmutableArray<string> CommandLine)
{
    /// <summary>
    /// For the stack step, the name of each master it gave (one per target and filter group), as the runner answered; empty
    /// before it ran. Always empty for any other step. <see cref="ShowsMasters"/> says whether the panel has a list at all.
    /// </summary>
    public ImmutableArray<string> Masters { get; init; } = [];

    /// <summary>True for the stack step: its panel lists its masters, or says they come once it has run.</summary>
    public bool ShowsMasters { get; init; }

    /// <summary>The command as a person reads and pastes it.</summary>
    public string CommandText => StepCommandLine.Display(CommandLine);
}

/// <summary>
/// What the processing app's window does, away from its widgets: opening a project and asking the runner for a status off the
/// render thread, choosing an image and a step, and putting a step's command line on the clipboard. The window's handlers
/// route here and do nothing themselves.
/// </summary>
/// <remarks>
/// A step's state is only ever what the runner answered: a press selects a step and starts no run, and the answer replaces
/// <see cref="WorkbenchState.View"/> whole on the render thread, on a frame of its choosing.
/// </remarks>
public sealed partial class WorkbenchActions(
    WorkbenchState state,
    WorkbenchRunner runner,
    OperationCatalog catalog,
    BackgroundTaskTracker tracker,
    IFileDialogs dialogs,
    IExternal external,
    ITimeProvider timeProvider,
    Action<string> setClipboardText,
    ILogger logger,
    CancellationToken appToken)
{
    private const string StatusSlot = "workbench.status";
    private const string PlanSlot = "workbench.plan";

    /// <summary>Why "Process this master" is not offered while the project is being read.</summary>
    public const string MasterWaitsForTheRead = "The project is being read: a master can be processed when the answer is in";

    /// <summary>Why "Process this master" is not offered while an earlier press is still laying out its chain.</summary>
    public const string MasterWaitsForTheChain = "A master is being processed: another can be when its images are in the project";

    private readonly WorkbenchJobs _jobs = new(runner, catalog, tracker, logger, appToken,
        () => state.NeedsRedraw = true, settled => Settled(settled, state, runner, tracker, logger, appToken));

    /// <summary>The run on the tracker: its progress and lines, and the one place a run starts and is cancelled.</summary>
    public WorkbenchJobs Jobs => _jobs;

    // A run ended, however it did: the runner is asked afresh, so the bar shows its answer and never the click's.
    private static void Settled(WorkbenchJobSettled settled, WorkbenchState state, WorkbenchRunner runner,
        BackgroundTaskTracker tracker, ILogger logger, CancellationToken appToken)
        => HandToFrame(state, () =>
        {
            // What the run left is read only when it is what is on show and no read of another answer is on its way: a read in
            // flight is the person's own choice, and the run's end must not supersede it through the one status slot.
            if (state.IsReading || state.View is not { } shown || !string.Equals(shown.Folder, settled.Folder, StringComparison.Ordinal)
                || !string.Equals(shown.ImageName, settled.Image, StringComparison.Ordinal))
            {
                state.NeedsRedraw = true;
                return;
            }

            StartRead(state, runner, tracker, logger, appToken, new WorkbenchAsked(settled.Folder, settled.Image, settled.SelectStep), "Read the workbench project after a run");
        });

    // The one handover from a job to the frame. The frame is the only writer of the selection, of View and of Asked, and of
    // the New project pages' state (Import, Stage, NewProjectRefusal; #2616). The runner's status already arrives through
    // TryCollect between frames; so what a job would write after an await (and the open that starts a read) is queued here,
    // lock-free, and TryAdoptStatus applies it at the top of the next frame, before it collects the status slot. A job never
    // writes those from its own thread.
    private static void HandToFrame(WorkbenchState state, Action apply)
    {
        state.TailsForFrame.Enqueue(apply);
        state.NeedsRedraw = true;
    }

    private void HandToFrame(Action apply) => HandToFrame(state, apply);

    /// <summary>True while a job's tail waits for the frame to apply it: the work is not over until the frame has run it.</summary>
    internal bool HasTailForFrame => !state.TailsForFrame.IsEmpty;

    // Asks the runner where every edit of the image stands, off the caller's thread: the folder (or its project.json) is resolved
    // there too, so no file is touched on the render thread. A newer read supersedes an older one through the one slot, and with it
    // what the older one was asked for (its selection, its run).
    // Called on the frame only (a job hands its open to the frame through HandToFrame).
    private static void StartRead(WorkbenchState state, WorkbenchRunner runner, BackgroundTaskTracker tracker, ILogger logger,
        CancellationToken appToken, WorkbenchAsked asked, string description)
    {
        var folder = asked.Folder;
        var projectFolder = ProjectFolder(folder);
        state.Asked = asked with { Folder = projectFolder };
        state.NeedsRedraw = true;
        var mine = Interlocked.Increment(ref state.ReadNumber);
        // From now until the answer the screen names the project and says what it does; it never falls back to "no project is open".
        state.BeginOpening(new WorkbenchOpening(mine, projectFolder, WorkbenchOpening.NameOf(projectFolder), null, null));
        tracker.RunExclusive<WorkbenchView>(StatusSlot, ct => ReadViewAsync(runner, projectFolder, asked.Image, state, mine, ct),
            appToken, logger, description,
            // A failed read yields no result for TryCollect, so the refused view is handed to the frame, which adopts it and ends
            // the read, unless a newer read has begun by then (its number is newer; its answer, or its own failure, then speaks).
            onError: ex => HandToFrame(state, () =>
            {
                if (Volatile.Read(ref state.ReadNumber) == mine)
                {
                    // The refusal names the project, so a failed open is never an empty screen with a bare message.
                    state.View = new WorkbenchView(folder, null, [], null, null,
                        $"{WorkbenchOpening.NameOf(projectFolder)} could not be opened: {ex.Message}");
                    state.EndOpening(mine);
                    state.Asked = null;
                    state.NeedsRedraw = true;
                }
            }),
            onFinally: () => state.NeedsRedraw = true);
    }

    private static string ProjectFolder(string folder)
        => Path.GetFullPath(File.Exists(folder) ? Path.GetDirectoryName(folder) ?? folder : folder);

    /// <summary>Why the project and the image cannot be changed while a run goes; the screen shows it on the dimmed controls.</summary>
    public const string ChoiceWaitsForTheRun = "A run is going: another project or image can be chosen when it ends";

    /// <summary>Why the project and the image cannot be changed while a press of Process this master lays out its chain.</summary>
    public const string ChoiceWaitsForTheChain = "A master is being processed: another project or image can be chosen when its images are in the project";

    /// <summary>
    /// Why another project or image cannot be chosen now, in words for the dimmed controls' hover and the log; null when it can.
    /// The one reason Open project, New project and the image choice all wait on: a run writing the store, or a press of Process
    /// this master whose own open would land on the choice.
    /// </summary>
    public string? ChoiceWaits
        => _jobs.IsRunning ? ChoiceWaitsForTheRun
            : state.IsProcessingMaster ? ChoiceWaitsForTheChain
            : null;

    /// <summary>
    /// Opens the project in <paramref name="folder"/> (or its <c>project.json</c>; a capture folder whose workdir holds the project opens
    /// that workdir, so the view, its runs and the recent entry all name the workdir) and asks the runner where every edit of the
    /// image stands. Off the render thread, the path included; the answer is adopted by <see cref="TryAdoptStatus"/>. A newer
    /// call supersedes an older one that is still reading. False, and nothing asked, while a run goes: the run is writing the
    /// store, so no status is asked of it then, as no plan is (<see cref="RequestPlan"/>).
    /// </summary>
    public bool OpenProject(string folder, string? image = null) => Open(folder, image);

    // The open behind every choice of a person, with the step to select once the image is on show and whether a run to it starts then.
    private bool Open(string folder, string? image, int select = -1, bool run = false)
    {
        // A press of Process this master is laying out its chain: a choice taken meanwhile would be landed on by the chain's own open.
        if (ChoiceWaits is not null)
        {
            state.NeedsRedraw = true;
            return false;
        }

        return OpenProjectNow(folder, image, select, run);
    }

    /// <summary>The viewer's driver says why the comparison asked for cannot be shown, or null that nothing stands against it; the panel repeats it.</summary>
    internal void NoteComparisonRefused(string? why)
    {
        if (state.ComparisonRefusal != why)
        {
            state.ComparisonRefusal = why;
            state.NeedsRedraw = true;
        }
    }

    /// <summary>Why the comparison asked for shows the result alone; null where it does not.</summary>
    public string? ComparisonRefusal => state.ComparisonRefusal;

    // The open itself, for the press that owns IsProcessingMaster and opens its chain's result.
    private bool OpenProjectNow(string folder, string? image, int select = -1, bool run = false)
    {
        if (_jobs.IsRunning)
        {
            state.NeedsRedraw = true;
            return false;
        }

        state.NewProjectRefusal = null;
        state.MasterRefusal = null;
        // Any open supersedes a Locate folder still waiting for its answer; the Locate itself notes its pick after this call.
        _locating = null;
        // The project is remembered for the Home screen once its answer is in and is not refused (RecordOpened, off the render thread).
        // A project is recorded once, when it is opened: another image of the one on show (or a chain added to it) is not another open.
        state.RecordNextView = state.View is not { } shown || !NamesProject(folder, shown.Folder);
        // What was read of the project on show is that project's (its frames, its lights, the note under its tree): opening another drops it.
        if (state.RecordNextView)
        {
            ForgetTheProject();
        }

        StartRead(state, runner, tracker, logger, appToken, new WorkbenchAsked(folder, image, select, run), "Read the workbench project");
        return true;
    }

    /// <summary>
    /// Why "Process this master" cannot be pressed now, in words for the dimmed button's hover; null when it can. The stack step's
    /// masters are the runner's answer, so nothing is offered while a run writes the store or another answer is on its way.
    /// </summary>
    public string? ProcessMasterWaits
        => _jobs.IsRunning ? ChoiceWaitsForTheRun
            : state.IsReading || state.ChangesUnderWay > 0 ? MasterWaitsForTheRead
            : state.IsProcessingMaster ? MasterWaitsForTheChain
            : null;

    /// <summary>
    /// "Process this master": adds the image that starts from the master of <paramref name="group"/> that the image on show
    /// made, its edits the enhance laid out as its chain of single steps (<see cref="WorkbenchProjects.AddMasterChainAsync"/>), then
    /// opens the project on the chain's result. The routine runs off the render thread. False, and nothing asked, while
    /// <see cref="ProcessMasterWaits"/> says to wait; a refusal of the routine is kept in <see cref="WorkbenchState.MasterRefusal"/>
    /// and shown in words beside the list. A second press for a group the project already processed is named uniquely by the routine.
    /// </summary>
    public bool ProcessMaster(string group)
    {
        if (ProcessMasterWaits is not null || state.View is not { ImageName: { } stackImage } view)
        {
            state.NeedsRedraw = true;
            return false;
        }

        if (!catalog.TryGet(EnhanceOperation.Id, out var operation) || operation is not EnhanceOperation enhance)
        {
            state.MasterRefusal = $"{group} was not processed: this computer has no enhance operation to lay out";
            state.NeedsRedraw = true;
            return false;
        }

        var folder = view.Folder;
        state.MasterRefusal = null;
        state.IsProcessingMaster = true;
        state.NeedsRedraw = true;
        tracker.RunGuarded(async ct =>
        {
            var added = await WorkbenchProjects.AddMasterChainAsync(folder, runner, enhance, stackImage, group, name: null, say: null, ct);
            if (added.Refusal is { } refusal || added.Added.IsDefaultOrEmpty)
            {
                var why = $"{group} was not processed: {added.Refusal ?? "the chain has no image"}";
                HandToFrame(() => EndProcessingMaster(why));
                return;
            }

            // The chain's last image is its result (the starless and stars halves come before it); it is the one shown. The
            // frame opens it and ends IsProcessingMaster there, so no choice lands between the chain and its open (ChoiceWaits).
            // A refused open leaves the stack step selected, so its panel (the masters list, the refusal, Cancel) stays on screen.
            var opened = added.Added[^1].Name;
            HandToFrame(() =>
            {
                if (OpenProjectNow(folder, opened))
                {
                    state.SelectedStep = -1;
                    state.IsProcessingMaster = false;
                    return;
                }

                logger.LogInformation("{Group} was processed but the new image was not opened: {Why}", group, ChoiceWaitsForTheRun);
                EndProcessingMaster($"{group} was processed but its image was not opened: {ChoiceWaitsForTheRun}. Choose it from the image box.");
            });
        }, appToken, logger, "Process a master of the workbench project",
            onError: ex => HandToFrame(() => EndProcessingMaster($"{group} was not processed: {ex.Message}")),
            onCancel: () => HandToFrame(() => EndProcessingMaster(null)),
            onFinally: () => state.NeedsRedraw = true);
        return true;
    }

    // On the frame: the press of Process this master is over, with its refusal in words (null for a cancel, which has none).
    private void EndProcessingMaster(string? refusal)
    {
        if (refusal is not null)
        {
            state.MasterRefusal = refusal;
        }

        state.IsProcessingMaster = false;
        state.NeedsRedraw = true;
    }

    /// <summary>The Open project button: a folder dialog, then <see cref="OpenProject"/>. Not offered while <see cref="ChoiceWaits"/> says why not.</summary>
    public void ChooseProject() => ChooseProject(locating: null);

    // The folder dialog of Open a project; for a missing card's Locate folder, locating is the card's folder, and it is noted only once
    // the picked folder is handed to OpenProject (a cancelled dialog or a refused open leaves nothing behind for a later open to act on).
    private void ChooseProject(string? locating)
    {
        if (ChoiceWaits is not null)
        {
            return;
        }

        tracker.RunGuarded(async ct =>
        {
            var result = await dialogs.OpenFolderAsync(new FileDialogRequest
            {
                Title = "Open a workbench project",
                InitialDirectory = state.View?.Folder,
            }, ct);
            if (result.Path is { } picked)
            {
                HandToFrame(() =>
                {
                    if (!OpenProject(picked))
                    {
                        logger.LogInformation("{Folder} was not opened: {Why}", picked, ChoiceWaits);
                    }
                    else if (locating is not null)
                    {
                        _locating = (locating, picked);
                    }
                });
            }
        }, appToken, logger, "Choose a workbench project", onError: _ => state.NeedsRedraw = true);
    }

    /// <summary>
    /// The New project button: a folder dialog for the capture's folder (the project is made in its workdir), then the Lib routines
    /// off the render thread: the project (<see cref="WorkbenchProjects.NewAsync"/>), the detection of the folder, and the Import page. The
    /// Workflow page and <see cref="UseWorkflow"/> open the workbench on it. A cancelled dialog changes nothing; a refusal is kept in
    /// <see cref="WorkbenchState.NewProjectRefusal"/> and shown in words.
    /// Not offered while <see cref="ChoiceWaits"/> says why not.
    /// </summary>
    public void NewProject()
    {
        if (ChoiceWaits is not null)
        {
            return;
        }

        tracker.RunGuarded(async ct =>
        {
            // One folder: the capture. The project and every result are kept in its workdir (#2553).
            var capture = await dialogs.OpenFolderAsync(new FileDialogRequest
            {
                Title = "New project: choose the folder of the capture to stack",
                InitialDirectory = state.View?.Folder,
            }, ct);
            if (capture.Path is not { } captureFolder)
            {
                return;
            }

            // The project is made in the capture's workdir and the folder detected; the Import page then the Workflow page follow (#2553).
            await StartImportAsync(captureFolder, ct);
        }, appToken, logger, "Make a workbench project from a capture folder",
            onError: ex => HandToFrame(() => state.NewProjectRefusal = $"No project was created: {ex.Message}"));
    }

    /// <summary>Shows another image of the project. Refused while <see cref="ChoiceWaits"/> says why not, as <see cref="OpenProject"/> is.</summary>
    public void ChooseImage(string name)
    {
        // While another project is being opened the images are the old one's, and a choice of one would open the old one over it. The
        // image on show is a choice too while another is being read: it takes that read's place.
        if (ChoiceWaits is not null || Opening is not null || state.View is not { } view
            || string.Equals(state.Asked?.Image ?? view.ImageName, name, StringComparison.Ordinal))
        {
            return;
        }

        if (!string.Equals(view.ImageName, name, StringComparison.Ordinal))
        {
            state.SelectedStep = -1;
        }

        Open(view.Folder, name);
    }

    /// <summary>Selects a step: its panel is drawn. Nothing runs and nothing about any step's state changes.</summary>
    public void SelectStep(int index)
    {
        // The image is being read again (after a change or a run): its answer selects what is chosen now, by the number the step has there.
        if (state.Asked is { Image: { } coming } asked && state.View is { } view && string.Equals(coming, view.ImageName, StringComparison.Ordinal)
            && NamesProject(asked.Folder, view.Folder))
        {
            state.Asked = asked with { Select = NumberNow(index), Run = false };
        }

        if (state.SelectedStep != index || state.SelectedFrames is not null)
        {
            state.SelectedFrames = null;
            state.PreviewFrame = null;
            state.SettingRefusal = null;
            state.SelectedStep = index;
            state.CommandCopied = false;
            state.NeedsRedraw = true;
            state.Plan = null;
            RequestPlan();
            RequestFilesAnswers();
        }
    }

    /// <summary>
    /// Asks the runner, off the render thread, what a run to the selected step would do: a status through it. The latest selection
    /// wins (a newer ask cancels an older one, and an answer for a step no longer selected is dropped in <see cref="TryAdoptStatus"/>).
    /// Not asked while a run is going, which is writing the store.
    /// </summary>
    public void RequestPlan()
    {
        if (_jobs.IsRunning || !TrySelected(out var view, out _, out var index) || view.ImageName is not { } name)
        {
            return;
        }

        var folder = view.Folder;
        tracker.RunExclusive<WorkbenchPlan>(PlanSlot, async ct =>
            {
                var report = await runner.StatusAsync(folder, new WorkbenchRunOptions { Image = name, Through = index }, ct);
                var answered = report.Images.FirstOrDefault(i => string.Equals(i.Name, name, StringComparison.Ordinal));
                return answered is null || report.Refusal is not null || answered.Refusal is not null
                    ? null
                    : new WorkbenchPlan(folder, name, index, answered.Steps) { Existing = WorkbenchOriginal.ExistingOutputs(answered.Steps) };
            }, appToken, logger, "Plan a run to the selected step",
            // There is no plan until an answer is taken; an older ask that fails late must not take a newer one's answer away.
            onError: static _ => { },
            onFinally: () => state.NeedsRedraw = true);
    }

    /// <summary>
    /// The one reader of the selection: reads <see cref="WorkbenchState.View"/> and <see cref="WorkbenchState.SelectedStep"/> once each
    /// and is true only when the index is inside the shown image's steps. A reader indexes what this returned, never a fresh read of
    /// the state, so a view or selection that changes mid-read cannot send it past the end (#2554).
    /// </summary>
    private bool TrySelected(
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out WorkbenchView? view,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ImageReport? image,
        out int index)
    {
        var shown = state.View;
        var selected = state.SelectedStep;
        if (shown is { Image: { } report } && selected >= 0 && selected < report.Steps.Length)
        {
            (view, image, index) = (shown, report, selected);
            return true;
        }

        (view, image, index) = (null, null, -1);
        return false;
    }

    /// <summary>Starts a run that makes the selected step, taking each earlier step from the store where it is there. Nothing
    /// happens while a run is going or the step cannot run.</summary>
    public void RunToHere()
    {
        if (state.View is { ImageName: { } name } view && RunToHereOffer() is { CanRun: true } offer)
        {
            _jobs.TryStart(view.Folder, name, offer.Index);
        }
    }

    /// <summary>Ends the run that is going.</summary>
    public void CancelRun() => _jobs.Cancel();

    /// <summary>Chooses the picture over the canvas.</summary>
    public void ChooseView(WorkbenchViewKind kind)
    {
        state.ChosenView = kind;
        state.NeedsRedraw = true;
        RequestFilesAnswers();
    }

    /// <summary>
    /// What the "Run to here" button says it will do, from the runner's status through the selected step. Its <c>CanRun</c> is the one
    /// rule every Run button follows: false while <see cref="RunWaits"/> says why, or while the step cannot run; its label is then the reason,
    /// which is the button's hover text.
    /// </summary>
    public WorkbenchRunOffer RunToHereOffer()
    {
        // The steps and the index come from one read of the view and the selection (TrySelected), so they agree.
        var hasStep = TrySelected(out _, out var image, out var selected);
        // A read in flight is another answer on its way (the view on show is the old one): a run then would start on the wrong image or step.
        if (RunWaits is { } waits)
        {
            return new WorkbenchRunOffer(waits, false, selected);
        }

        if (!hasStep || image is null)
        {
            return new WorkbenchRunOffer("Select a step to run it", false, -1);
        }

        var steps = ItemsOf(image);

        // A refused, blocked or off step has no plan to wait for (the runner refuses a status through it, so none is ever stored):
        // its own state already says it cannot run.
        var step = steps[selected];
        switch (step.State)
        {
            case StepState.Refused or StepState.Blocked:
                return new WorkbenchRunOffer($"Cannot run to here: the step is {step.Words}", false, selected);
            case StepState.Off:
                return new WorkbenchRunOffer("Cannot run to here: the step is off", false, selected);
        }

        if (state.Plan is not { } plan || plan.Index != selected)
        {
            return new WorkbenchRunOffer("Run to here (reading what it needs)", false, selected);
        }

        if (!steps.Take(selected + 1).Any(static s => s.State is StepState.WillRun))
        {
            return new WorkbenchRunOffer(step.State is StepState.Derived
                ? "Nothing to run: a derived step is computed from its input when the step after it asks"
                : NothingToRunWords, false, selected);
        }

        // What it runs and what it keeps, by the steps' names: the sentence the canvas says for a step with no output yet.
        return new WorkbenchRunOffer(EmptyStateWords(), true, selected);
    }

    // 1-based step numbers as a person says them: "2", "2 to 4", "2, 4 to 5".
    internal static string Ranges(int[] numbers)
    {
        var parts = new System.Collections.Generic.List<string>();
        for (var i = 0; i < numbers.Length;)
        {
            var j = i;
            while (j + 1 < numbers.Length && numbers[j + 1] == numbers[j] + 1)
            {
                j++;
            }

            parts.Add(j == i ? $"{numbers[i]}" : $"{numbers[i]} to {numbers[j]}");
            i = j + 1;
        }

        return string.Join(", ", parts);
    }

    /// <summary>Puts the selected step's command line on the clipboard.</summary>
    public void CopyCommandLine()
    {
        if (Panel() is { CommandLine.IsEmpty: false } panel)
        {
            setClipboardText(panel.CommandText);
            state.CommandCopied = true;
            state.NeedsRedraw = true;
        }
    }

    /// <summary>
    /// Takes the runner's answer once it is in and puts it on show, between frames. Gives the viewer the image's original on
    /// the first answer for an image, and selects the first step where none is selected.
    /// </summary>
    public void TryAdoptStatus()
    {
        // First, what the jobs handed over: the selection and the view are written here and nowhere else (see HandToFrame).
        while (state.TailsForFrame.TryDequeue(out var tail))
        {
            // One bad tail must not end the frame or hold back the tails behind it.
            try
            {
                tail();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "A workbench job's hand-over to the frame failed");
            }
        }

        TryAdoptFrames();
        SyncGradingWithTheJob();
        StartHomeLoadIfNeeded();
        if (tracker.TryCollect<WorkbenchPlan>(PlanSlot, out var plan) && plan is not null && TrySelected(out var current, out _, out var planned)
            && string.Equals(plan.Folder, current.Folder, StringComparison.Ordinal)
            && string.Equals(plan.Image, current.ImageName, StringComparison.Ordinal)
            && plan.Index == planned)
        {
            state.Plan = plan;
            state.NeedsRedraw = true;
        }

        // An answer nobody asks for any more (its project was closed) is dropped: it never brings the project back.
        if (!tracker.TryCollect<WorkbenchView>(StatusSlot, out var view) || view is null || state.Asked is not { } asked)
        {
            return;
        }

        state.Asked = null;
        var previous = state.View;
        state.View = view;
        // The answer to a track that was fetched: until it is here the row says what the fetch did last, never that the track is still missing.
        if (state.ChangesUnderWay == 0)
        {
            state.FetchingTrack = null;
        }

        // Home is left once a project is on show: its load stops refreshing the other projects' cards while this one is worked on, and
        // the next visit reads the list afresh.
        if (previous is null)
        {
            CancelHomeLoad();
            state.Home = null;
        }

        if (state.RecordNextView)
        {
            state.RecordNextView = false;
            RecordOpened(view);
        }

        state.EndOpening(Volatile.Read(ref state.ReadNumber));
        state.NeedsRedraw = true;
        state.Plan = null;

        var steps = view.Image?.Steps.Length ?? 0;
        if (asked.Select >= 0 && asked.Select < steps)
        {
            state.SelectedStep = asked.Select;
            state.CommandCopied = false;
        }
        else if (state.SelectedStep < 0 || state.SelectedStep >= steps || previous?.ImageName != view.ImageName)
        {
            state.SelectedStep = steps > 0 ? 0 : -1;
            state.CommandCopied = false;
        }

        // A project an earlier workflow made, whose steps nobody changed and one of which is now refused, takes its workflow's current steps.
        RenewOutgrownWorkflow(view);
        ShowOriginal(view);
        RequestPlan();
        RequestFrames(view);
        // A status after a run may say the Grade step is made now: the Lights on show take its finding (#2649).
        if (state.SelectedFrames == "Lights")
        {
            StartGrading();
        }

        // What the stack left out may be another set of frames now.
        RequestFilesAnswers();

        // A ▶ on a row of an image that was not on show asked for a run: the image is on show and its step selected, so it starts now.
        // It is this read's own ask: an image chosen after it was asked for its picture, not for a run.
        if (asked.Run && RunWaits is null && TrySelected(out var running, out var shown, out var runIndex) && runIndex == asked.Select
            && running.ImageName is { } name && CanRun(shown.Steps[runIndex].State))
        {
            _jobs.TryStart(running.Folder, name, runIndex);
        }
    }

    // A step a ▶ can run: not one that is refused, blocked by a step before it or switched off.
    internal static bool CanRun(StepState step) => step is not (StepState.Refused or StepState.Blocked or StepState.Off);

    /// <summary>The step bar: each edit of the image, named by its operation's title, in the runner's state.</summary>
    public ImmutableArray<WorkbenchStepItem> Steps()
        => state.View is { Image: { } image } ? ItemsOf(image) : [];

    /// <summary>The step bar's items of one image report, so a reader that checked a report builds its items from that same report.</summary>
    private ImmutableArray<WorkbenchStepItem> ItemsOf(ImageReport image)
    {
        var items = ImmutableArray.CreateBuilder<WorkbenchStepItem>(image.Steps.Length);
        foreach (var step in image.Steps)
        {
            items.Add(ItemFor(StepAnswer(step), image));
        }

        return items.MoveToImmutable();
    }

    /// <summary>The selected step's panel; null where no step is selected.</summary>
    public WorkbenchStepPanel? Panel()
    {
        if (!TrySelected(out var view, out var image, out var index))
        {
            return null;
        }

        var step = StepAnswer(image.Steps[index]);
        var item = ItemFor(step, image);
        var description = catalog.TryGet(step.Operation, out var operation) ? operation.Description : null;
        var edit = view.ProjectImage is { } projectImage && step.Index < projectImage.Edits.Length ? projectImage.Edits[step.Index] : null;

        var settings = ImmutableArray<WorkbenchSettingItem>.Empty;
        string? settingsRefusal = null;
        if (operation is not null && edit is not null)
        {
            if (operation.TryReadSettings(edit.Settings?.ToJsonString(), out var canonical, out var refusal))
            {
                settings = SettingsOf(canonical, description!);
            }
            else
            {
                settingsRefusal = refusal;
            }
        }

        var isStack = string.Equals(step.Operation, StackOperation.Id, StringComparison.Ordinal);
        return new WorkbenchStepPanel(item, description?.Summary ?? string.Empty, settings, settingsRefusal, step.ServedBy, step.CommandLine)
        {
            // The names the runner answered with the step (StepReport.Results): never the store, never the disk on a frame.
            Masters = isStack ? step.Results : [],
            ShowsMasters = isStack,
        };
    }

    /// <summary>
    /// Which pictures the selected step can show beside the original, and in words why not where it cannot. A picture is a file of
    /// the step's own that the viewer can draw: a derived step, a step that writes no pixels (its stored output is a header-only
    /// finding), one whose results are named by its run, and one not run yet have none.
    /// </summary>
    public WorkbenchViewOffer ViewOffer()
    {
        if (!TrySelected(out _, out var image, out var index))
        {
            return new WorkbenchViewOffer(null, "Select a step to see its result.", null, "Select a step to compare it.");
        }

        var step = StepAnswer(image.Steps[index]);
        const string This = "This step";
        var resultFile = FileOfOwn(step, This, out var resultNote);
        if (resultFile is null)
        {
            return new WorkbenchViewOffer(null, resultNote, null, $"There is no result to compare: {Lower(resultNote)}");
        }

        var input = InputOf(image, step, out var inputNote);
        return new WorkbenchViewOffer(resultFile, null, input, inputNote);
    }

    /// <summary>
    /// The file a step reads, or null and why there is none. It is the nearest earlier enabled step's stored result, else the original. A step with no file of its
    /// own that makes the input (a derived step, one named by its run) leaves nothing to read, and says so. A step that writes no pixels hands its input on
    /// unchanged, so it is looked through.
    /// </summary>
    private string? InputOf(ImageReport image, StepReport step, out string? why)
    {
        why = null;
        for (var before = step.Index - 1; before >= 0; before--)
        {
            var earlier = StepAnswer(image.Steps[before]);
            if (earlier.State is StepState.Off || IsFinding(earlier))
            {
                continue;
            }

            // A step is named by its title: the tree and the panel carry no numbers to look one up by.
            var title = TitleOf(earlier);
            var input = FileOfOwn(earlier, title, out var inputNote);
            if (input is null)
            {
                why = $"Its input is {title}'s result, which has no file. {inputNote}";
            }

            return input;
        }

        if (state.OriginalFile is null)
        {
            why = $"Its input is the original, which has no picture of its own: {Lower(state.OriginalNote)}";
        }

        return state.OriginalFile;
    }

    private static string Lower(string? text) => string.IsNullOrEmpty(text) ? string.Empty : char.ToLowerInvariant(text[0]) + text[1..];

    private bool IsFinding(StepReport step) => catalog.TryGet(step.Operation, out var operation) && operation is IFindingOperation;

    // The image file a step keeps of its own, or null and why not, with the step called what the sentence calls it (its title, or "This step").
    private string? FileOfOwn(StepReport step, string subject, out string? why)
    {
        why = null;
        if (step.State is StepState.Off)
        {
            why = $"{subject} is switched off, so it has no result of its own.";
        }
        else if (step.State is StepState.Derived)
        {
            why = $"{subject} is derived: it is computed from its input when the step after it asks, and has no file of its own.";
        }
        else if (catalog.TryGet(step.Operation, out var operation) && operation is IFindingOperation)
        {
            why = $"{subject} writes no pixels: it keeps a finding that the steps after it apply, so there is no picture of its own.";
        }
        else if (operation is IRunNamedOperation)
        {
            why = $"{subject} gives results named by its run, so it has no one file to show.";
        }
        else if (step.Output is not { Length: > 0 } output || !IsThere(output))
        {
            why = step.State is StepState.Refused or StepState.Blocked
                ? $"{subject} wrote nothing: it is {step.Words}."
                : $"{subject} has not run yet.";
        }
        else
        {
            return output;
        }

        return null;
    }

    // Whether an output was there when the runner's answer was read: a value taken with the answer, never the disk on a frame.
    private bool IsThere(string output)
        => state.View?.Existing.Contains(output) == true || state.Plan?.Existing.Contains(output) == true;

    /// <summary>
    /// What the canvas shows: the view the person chose where the selected step can offer it, else the step's Output once it has an image
    /// and its Log until then (so the view switches to Output when the image arrives, unless the person chose one). With no step selected
    /// the image's original, as before.
    /// </summary>
    public WorkbenchViewKind EffectiveView()
    {
        var offer = ViewOffer();
        var hasStep = state.SelectedFrames is null && SelectedStepTitle is not null;
        return state.ChosenView switch
        {
            WorkbenchViewKind.Log => WorkbenchViewKind.Log,
            WorkbenchViewKind.Files when hasStep => WorkbenchViewKind.Files,
            WorkbenchViewKind.Original => WorkbenchViewKind.Original,
            WorkbenchViewKind.Comparison when offer.ResultFile is not null && offer.InputFile is not null => WorkbenchViewKind.Comparison,
            _ when offer.ResultFile is not null => WorkbenchViewKind.Result,
            _ => hasStep ? WorkbenchViewKind.Log : WorkbenchViewKind.Original,
        };
    }

    /// <summary>What the viewer should be showing now: the effective view and its files.</summary>
    public WorkbenchShown? Wanted()
    {
        // While another project is being opened the canvas says so, and no picture of the one that was on show is asked for.
        if (state.View is null || Opening is not null)
        {
            return null;
        }

        // A file of a frame group the person clicked: the viewer is given it as it is given any file, and nothing else is on show.
        if (state.SelectedFrames is not null)
        {
            return state.PreviewFrame is { } frame ? new WorkbenchShown(WorkbenchViewKind.Result, null, frame) : null;
        }

        var offer = ViewOffer();
        return EffectiveView() switch
        {
            WorkbenchViewKind.Result => new WorkbenchShown(WorkbenchViewKind.Result, null, offer.ResultFile),
            WorkbenchViewKind.Comparison => new WorkbenchShown(WorkbenchViewKind.Comparison, offer.InputFile, offer.ResultFile),
            // The log and the files are lists drawn by the screen: the viewer is asked for nothing.
            WorkbenchViewKind.Log or WorkbenchViewKind.Files => new WorkbenchShown(WorkbenchViewKind.Result, null, null),
            // Input: the step's own input where it has a picture, else the image's original.
            _ => new WorkbenchShown(WorkbenchViewKind.Original, null, offer.InputFile ?? state.OriginalFile),
        };
    }

    // A step up to the selected one is as the status through that step found it (which of them will run and which are kept); every
    // other step is as the whole image's status found it. Both are the runner's answers.
    private StepReport StepAnswer(StepReport step)
        => state.Plan is { } plan && step.Index <= plan.Index && step.Index < plan.Steps.Length && plan.Steps[step.Index].Operation == step.Operation
            ? plan.Steps[step.Index]
            : step;

    // The panel wears the tree's marks (TreeMarkFor): one set, so a step reads the same in both.
    private WorkbenchStepItem ItemFor(StepReport step, ImageReport? image = null)
    {
        var title = TitleOf(step);
        // The nearest step before this one that will be made again: what a stale step says it follows.
        string? madeAgain = null;
        if (image is not null)
        {
            for (var i = Math.Min(step.Index, image.Steps.Length) - 1; i >= 0; i--)
            {
                var before = StepAnswer(image.Steps[i]);
                if (before.ChangedSinceLastRun || before.State is StepState.WillRun)
                {
                    // "ran again" only for a step that has run; one still waiting to run "will run again".
                    madeAgain = before.State is StepState.WillRun ? $"{TitleOf(before)} will run again" : $"{TitleOf(before)} ran again";
                    break;
                }
            }
        }

        if (image is not null && IsRunningStep(image.Name, step.Index))
        {
            return new WorkbenchStepItem(step.Index, title, step.State, StepWording.Running, StepWording.RunningMark, step.ChangedSinceLastRun, null)
            {
                StateLine = Jobs.State.Detail is { } detail ? $"{StepWording.RunningLine}: {detail.Words}" : StepWording.RunningLine,
                Running = true,
            };
        }

        return new WorkbenchStepItem(step.Index, title, step.State, step.Words, TreeMarkFor(step.State, step.ChangedSinceLastRun), step.ChangedSinceLastRun, step.Message)
        {
            StateLine = StateLineFor(step, madeAgain),
        };
    }

    private string TitleOf(StepReport step) => catalog.TryGet(step.Operation, out var operation) ? operation.Description.Title : step.Operation;

    /// <summary>The state in the mockup's words (see <see cref="WorkbenchStepItem.StateLine"/>); <paramref name="madeAgain"/> names the step before it that changed.</summary>
    internal static string StateLineFor(StepReport step, string? madeAgain)
    {
        var said = step.Message is { Length: > 0 } message ? message.TrimEnd('.') : null;
        return step.State switch
        {
            StepState.Kept or StepState.Ran => StepWording.UpToDateLine,
            StepState.WillRun when step.ChangedSinceLastRun => madeAgain is null
                ? "Stale: its settings changed since it last ran, so this runs again"
                : $"Stale: {madeAgain}, so this runs again",
            StepState.WillRun => StepWording.NotRunYetLine,
            StepState.Refused => said is null ? "Refused" : $"Refused: {said}",
            StepState.Blocked => said is null ? "Blocked by a step before it" : $"Blocked: {said}",
            StepState.Off => "Switched off; the steps after it take its input. Switch it on to use it",
            StepState.Derived => "Made when needed: it keeps no file, and is worked out from its input when the step after it asks",
            StepState.NotNeeded => "Not run, and not needed",
            _ => step.Words,
        };
    }

    private static ImmutableArray<WorkbenchSettingItem> SettingsOf(string canonical, OperationDescription description)
    {
        if (JsonNode.Parse(canonical) is not JsonObject values)
        {
            return [];
        }

        var items = ImmutableArray.CreateBuilder<WorkbenchSettingItem>(values.Count);
        foreach (var (name, value) in values)
        {
            var shown = value switch
            {
                null => "none",
                JsonValue json when json.TryGetValue<string>(out var text) => text,
                _ => value.ToJsonString(),
            };
            var summary = description.Settings.FirstOrDefault(setting => string.Equals(setting.Name, name, StringComparison.Ordinal))?.Summary ?? string.Empty;
            items.Add(new WorkbenchSettingItem(name, shown, summary));
        }

        return items.MoveToImmutable();
    }

    private static async Task<WorkbenchView?> ReadViewAsync(WorkbenchRunner runner, string picked, string? image, WorkbenchState state, int number,
        CancellationToken ct)
    {
        // A capture folder picked to open is its workdir's project (the folder New project refuses because it already holds one).
        var folder = WorkbenchProjects.ProjectFolderOf(picked);
        var read = await WorkbenchProjectFile.ReadAsync(folder, ct);
        if (read.Project is not { } project)
        {
            return new WorkbenchView(folder, null, [], null, null, $"{WorkbenchOpening.NameOf(folder)} could not be opened: {read.Refusal ?? "the project could not be read."}");
        }

        // The steps are known without the runner: the screen lists them at once, marked as being worked out.
        state.UpdateOpening(number, opening => opening with { Project = project });

        var names = project.Images.Select(static i => i.Name).ToImmutableArray();
        // Never the comet's track a comet workflow writes first: every such project opened on it, and the viewer was handed a JSON file.
        var name = image is not null && names.Contains(image) ? image : WorkbenchProjects.FirstPictureOf(project)?.Name;
        if (name is null)
        {
            return new WorkbenchView(folder, project, names, null, null, "The project has no images.");
        }

        // Every image is asked at once (the runner plans them all anyway), so the tree marks the steps of the images not on show too.
        // The runner owns the count of the fingerprint read; the screen only draws what it is told (a superseded read's word is dropped).
        var report = await runner.StatusAsync(folder, new WorkbenchRunOptions
        {
            DigestProgress = new TianWen.Lib.SynchronousProgress<FrameDigestProgress>(p => state.UpdateOpening(number, opening => opening with { Digest = p })),
        }, ct);
        var imageReport = report.Images.FirstOrDefault(i => string.Equals(i.Name, name, StringComparison.Ordinal));
        // An image's refusal has no subject of its own ("its file is not there: ..."), so it is said with the image's name.
        return new WorkbenchView(folder, project, names, name, imageReport, report.Refusal ?? (imageReport?.Refusal is { } why ? $"{name}: {why}" : null))
        {
            Existing = imageReport is null ? [] : WorkbenchOriginal.ExistingOutputs(imageReport.Steps),
            Reports = report.Images,
            Original = WorkbenchOriginal.Of(imageReport?.Path),
        };
    }

    // Gives the viewer the original when it is a file it draws, and says in words what it is when it is not: as the answer found it.
    private void ShowOriginal(WorkbenchView view)
    {
        state.OriginalFile = view.Original?.File;
        state.OriginalNote = view.Original?.Note;
    }
}

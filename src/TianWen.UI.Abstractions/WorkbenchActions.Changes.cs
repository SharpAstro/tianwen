using System;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

// How the window changes a project (docs/architecture/workbench-app.md): every press that writes project.json is one counted change
// (ChangeProject), its tail speaks only while its project is still the one on show, and what the file then says is read again
// (ReadAgain) with whatever the person chose since. What waits for that is worded here once: RunWaits for every ▶, StepsWait for
// + Step, Remove and the workflow.
public sealed partial class WorkbenchActions
{
    /// <summary>Why no run starts while another goes.</summary>
    public const string RunWaitsForTheRun = "A run is going: the next one can start when it ends";

    /// <summary>Why no run starts while a change to the project is being written.</summary>
    public const string RunWaitsForTheChange = "A change to the steps is being written: a run can start when it is in";

    /// <summary>Why no run starts while the steps are being read again.</summary>
    public const string RunWaitsForTheRead = "The steps are being read again: a run can start when they are in";

    /// <summary>Why no step is added or removed, and no workflow switched, while a run goes.</summary>
    public const string StepsWaitForTheRun = "A run is going: the steps can be changed when it ends";

    /// <summary>Why no step is added or removed, and no workflow switched, while a project is being opened.</summary>
    public const string StepsWaitForTheOpening = "The project is being opened: its steps can be changed when the answer is in";

    /// <summary>Why no step is added or removed, and no workflow switched, while an earlier change is being written.</summary>
    public const string StepsWaitForTheChange = "A change to the steps is being written: the next one can be made when it is in";

    /// <summary>Why no step is added or removed, and no workflow switched, while the steps are being read again.</summary>
    public const string StepsWaitForTheRead = "The steps are being read again: they can be changed when they are in";

    /// <summary>
    /// Why no run can start now, in words for every ▶ and the Run button; null when one can. A step's number is only certain once the
    /// answer to the last change is on show: a ▶ pressed on the steps as they were before it once ran two steps where one was asked for.
    /// </summary>
    public string? RunWaits
        => Opening is { } opening ? $"Cannot run yet: {opening.Words}. A step can run when the answer is in"
            : _jobs.IsRunning ? RunWaitsForTheRun
            : state.ChangesUnderWay > 0 ? RunWaitsForTheChange
            : state.IsReading ? RunWaitsForTheRead
            : null;

    /// <summary>
    /// Why no step can be added or removed and no workflow switched now, in words for the dimmed controls; null when they can. The same
    /// reason as <see cref="RunWaits"/>: a second press of Remove on the steps as they were once took a second step away.
    /// </summary>
    public string? StepsWait
        => _jobs.IsRunning ? StepsWaitForTheRun
            : Opening is not null ? StepsWaitForTheOpening
            : state.ChangesUnderWay > 0 ? StepsWaitForTheChange
            : state.IsReading ? StepsWaitForTheRead
            : null;

    // True while the project in this folder is the one on show and no other is being opened over it.
    private bool IsOnShow(string folder)
        => state.View is { } shown && NamesProject(folder, shown.Folder)
            && (state.Asked is not { } asked || NamesProject(asked.Folder, shown.Folder));

    /// <summary>
    /// One change of the project, by one press. <paramref name="change"/> writes it off the render thread and answers the tail the frame
    /// is to apply; what it throws goes to <paramref name="refused"/>, on the frame too. The change is counted from the press until that
    /// tail has run (the tail's read is on its way by then), so nothing runs and no step moves in between, and a tail that comes after its
    /// project was closed, or while another is being opened, does nothing: it never brings a project back.
    /// </summary>
    private void ChangeProject(string folder, string description, Func<CancellationToken, Task<Action>> change, Action<string> refused)
    {
        state.ChangesUnderWay++;
        state.NeedsRedraw = true;
        void OnShow(Action tail) => HandToFrame(() =>
        {
            if (IsOnShow(folder))
            {
                tail();
            }
        });
        tracker.RunGuarded(async ct => OnShow(await change(ct)), appToken, logger, description,
            onError: ex => OnShow(() => refused(ex.Message)),
            // After the tail, in the same queue. The count is only ever taken down here, one for each press.
            onFinally: () => HandToFrame(() => state.ChangesUnderWay--));
    }

    /// <summary>
    /// Reads the project on show again after a change, with step <paramref name="select"/> selected (-1 keeps the selection). A read
    /// that is already on its way may have seen the file before the change, so it starts over, but it stays what was asked for: an image
    /// chosen since is still the one that comes, and so is its step.
    /// </summary>
    private void ReadAgain(string folder, int select = -1)
    {
        // A run's own end reads the project again.
        if (!IsOnShow(folder) || state.View is not { } shown || _jobs.IsRunning)
        {
            return;
        }

        var next = state.Asked is not { } asked ? new WorkbenchAsked(shown.Folder, shown.ImageName, select)
            : select >= 0 && string.Equals(asked.Image, shown.ImageName, StringComparison.Ordinal) ? asked with { Select = select }
            : asked;
        StartRead(state, runner, tracker, logger, appToken, next, "Read the workbench project after a change");
    }

    // How the steps on show moved with a step added or removed, until the answer that has them so is on show.
    private (WorkbenchView For, WorkbenchRenumbering By)? _moved;

    // Notes the move for the steps on show, when they are still the ones from before it.
    private void Renumber(ProjectImage before, WorkbenchRenumbering by)
    {
        if (state.View is { ProjectImage: { } shown } view && string.Equals(shown.Name, before.Name, StringComparison.Ordinal)
            && shown.Edits.Length == before.Edits.Length)
        {
            _moved = (view, by);
        }
    }

    // The number a step has in the project now, for its number on show.
    private int NumberNow(int shown) => _moved is { } moved && ReferenceEquals(moved.For, state.View) ? moved.By.Of(shown) : shown;

    /// <summary>
    /// The project on show is let go, for Home or for another project: what was read of it goes with it, and an answer about it that is
    /// still on its way is dropped when it comes. The one routine both go through, so nothing of one project (its frames, its lights, its
    /// calibration, a question or a refusal) is ever shown as another's.
    /// </summary>
    private void ForgetTheProject()
    {
        StopBlink();
        Interlocked.Increment(ref _inspectGeneration);
        Interlocked.Increment(ref _calibrationGeneration);
        tracker.Cancel(FramesSlot);
        tracker.Cancel(PlanSlot);
        // The grading's verdicts are the old capture's: the next project's lights are graded afresh.
        ForgetGrades();
        state.Frames = null;
        state.SelectedFrames = null;
        state.PreviewFrame = null;
        state.Inspection = [];
        state.InspectSelected = [];
        state.InspectAnchor = null;
        state.InspectCurrent = null;
        state.Inspecting = false;
        state.InspectRefusal = null;
        state.HandRefusal = null;
        state.Calibration = null;
        state.Calibrating = false;
        state.CalibrationRefusal = null;
        // A workflow switch that was asked about is not applied to the next project.
        state.PendingSwitch = null;
        state.TreeRefusal = null;
        state.TreeNote = null;
        state.FetchingTrack = null;
        state.SettingRefusal = null;
        state.SelectedStep = -1;
        state.Plan = null;
        state.CommandCopied = false;
        state.OriginalFile = null;
        state.OriginalNote = null;
        state.NeedsRedraw = true;
    }
}

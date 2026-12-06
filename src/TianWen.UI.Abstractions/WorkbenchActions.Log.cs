using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

/// <summary>What the Log view shows: a heading and the lines, each with the level that shows it.</summary>
/// <param name="Title">The heading: whose log it is.</param>
/// <param name="Lines">The lines, oldest first.</param>
/// <param name="FromTheStore">True where the lines are the selected step's own, kept from the run that made it; false for the last run's.</param>
public sealed record WorkbenchLog(string Title, IReadOnlyList<JobLogLine> Lines, bool FromTheStore)
{
    /// <summary>What the view says when there are no lines: why there are none, never a run that is not going.</summary>
    public string Empty { get; init; } = WorkbenchActions.RunSaidNothingYet;
}

// The Log view's source. A run that only takes a step from the store says nothing but "kept", so the selected step's own log, kept
// beside its result by the run that made it (StepStore.LogPathOf), is what a look at the step shows; the last run's lines while a run
// goes, and where the step has no log of its own.
public sealed partial class WorkbenchActions
{
    /// <summary>The heading over the last run's lines.</summary>
    public const string LastRunLogTitle = "Log of the last run";

    /// <summary>The empty log while a run goes and has said nothing yet.</summary>
    public const string RunSaidNothingYet = "The run has said nothing yet.";

    /// <summary>The empty log before any run since the workbench opened.</summary>
    public const string NoRunYetLog = "No run yet since the workbench opened.";

    /// <summary>The empty log of a run that ended without a line at the level shown.</summary>
    public const string RunSaidNothing = "The last run said nothing at this level.";

    // Why the last run's log is empty: a run going that has said nothing, no run since the workbench opened, or a run that said nothing.
    private string LastRunEmpty()
        => _jobs.IsRunning ? RunSaidNothingYet : _jobs.State.Outcome is WorkbenchJobOutcome.None ? NoRunYetLog : RunSaidNothing;

    // The log read, by what it was asked for: the file and the run it was asked after, so a run that makes the step again (its key the
    // same, as where the store had lost it) is read anew.
    private (string Asked, ImmutableArray<JobLogLine> Lines, ImmutableArray<JobLogLine> Normal)? _stepLog;
    private string? _stepLogAsked;

    /// <summary>
    /// The log the Log view shows. While a run goes, or with no step selected, or for a step that has no log of its own (not made yet,
    /// refused, made before logs were kept), the last run's lines. Otherwise the selected step's own log from the run that made it,
    /// read off the render thread: until it has arrived, the last run's lines.
    /// </summary>
    public WorkbenchLog Log()
    {
        // Asked every frame: nothing is copied, the lists are handed as they are held.
        var last = new WorkbenchLog(LastRunLogTitle, _jobs.State.Shown(state.LogLevel), false) { Empty = LastRunEmpty() };
        if (_jobs.IsRunning || state.SelectedFrames is not null || !TrySelected(out var view, out var image, out var index))
        {
            return last;
        }

        var step = StepAnswer(image.Steps[index]);
        // A step the last run made has its lines in that run's log, the same ones and live; the kept log is for a step it did not make.
        if (step.State is not (StepState.Kept or StepState.Ran) || step.Key.Length == 0 || _jobs.State.MadeStep(view.Folder, view.ImageName ?? string.Empty, index))
        {
            return last;
        }

        var path = StepStore.LogPathIn(Path.Combine(view.Folder, StepStore.FolderName), step.Key);
        var asked = path + "|" + _jobs.State.StartedAt.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (_stepLog is not { } kept || kept.Asked != asked)
        {
            StartStepLog(path, asked);
            return last;
        }

        if (kept.Lines.IsEmpty)
        {
            // The step is kept, but the run that made it kept no log of it (a run before logs were kept): said, not left to look like
            // a run that is going.
            return last.Lines.Count > 0 ? last : last with { Empty = $"{last.Empty} {SelectedStepTitle ?? "This step"} was made by an earlier run that kept no log of it." };
        }

        IReadOnlyList<JobLogLine> shown = state.LogLevel is StepLogLevel.Detailed ? kept.Lines : kept.Normal;
        var title = $"Log of {SelectedStepTitle ?? "this step"}, from the run that made it";
        return new WorkbenchLog(title, shown, true);
    }

    // The step's log is a file in the store: read off the render thread, and handed to the frame for the path it was asked for.
    private void StartStepLog(string path, string asked)
    {
        if (_stepLogAsked == asked)
        {
            return;
        }

        _stepLogAsked = asked;
        tracker.RunExclusive<string>("workbench-step-log", ct =>
            {
                var lines = WorkbenchRunner.ReadStepLog(path).Select(static line => new JobLogLine(line.Level, line.Text)).ToImmutableArray();
                var normal = lines.Where(static line => line.Level is StepLogLevel.Normal).ToImmutableArray();
                HandToFrame(() =>
                {
                    if (_stepLogAsked == asked)
                    {
                        _stepLog = (asked, lines, normal);
                    }
                });
                return System.Threading.Tasks.Task.FromResult<string?>(path);
            }, appToken, logger, "Read a step's log",
            // A log that cannot be read leaves the last run's lines in view; the failure is logged by the tracker.
            onError: static _ => { });
    }
}

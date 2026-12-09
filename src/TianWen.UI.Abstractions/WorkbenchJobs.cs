using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using DIR.Lib;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

/// <summary>How a run ended.</summary>
public enum WorkbenchJobOutcome
{
    /// <summary>No run has ended yet.</summary>
    None,

    /// <summary>The run made what it was asked for.</summary>
    Finished,

    /// <summary>The run stopped at a step that is refused or blocked (or the project was refused); the text says why.</summary>
    Stopped,

    /// <summary>The person cancelled the run.</summary>
    Cancelled,

    /// <summary>The run failed with an exception.</summary>
    Failed,
}

/// <summary>
/// What the job strip shows, as one immutable value replaced whole: the run's worker thread writes it and the render thread reads
/// it, with nothing to lock.
/// </summary>
/// <param name="Running">True while a run is going.</param>
/// <param name="Image">The image the run is making.</param>
/// <param name="StepIndex">The running step's place in the edit list, from 0; -1 before the first step starts.</param>
/// <param name="Title">The running step's title.</param>
/// <param name="Fraction">How far the running step is, where its operation reports it; null otherwise.</param>
/// <param name="Log">Every line the run said, oldest first, each with the level that shows it. A persistent list, so a line from any
/// thread is one append that costs O(log n) and a reader never sees half of one.</param>
/// <param name="Outcome">How the last run ended.</param>
/// <param name="Text">The last run's end in words (why it stopped); empty while running or before any run.</param>
public sealed record WorkbenchJobState(
    bool Running,
    string Image,
    int StepIndex,
    string Title,
    double? Fraction,
    ImmutableList<JobLogLine> Log,
    WorkbenchJobOutcome Outcome,
    string Text)
{
    /// <summary>No run yet.</summary>
    public static WorkbenchJobState Idle { get; } = new(false, string.Empty, -1, string.Empty, null, [], WorkbenchJobOutcome.None, string.Empty);

    /// <summary>Where the running step stands in words and counts, where its operation says; null otherwise.</summary>
    public StepProgress? Detail { get; init; }

    /// <summary>When the run started, on the job's clock; 0 before any run.</summary>
    internal long StartedAt { get; init; }

    /// <summary>The titles of the steps this run made (not those it took from the store), in the order they ended: what its end says.</summary>
    public ImmutableList<string> Made { get; init; } = [];

    /// <summary>The project folder of the run; empty before any run.</summary>
    public string Folder { get; init; } = string.Empty;

    /// <summary>Where the steps this run made are, in <see cref="Folder"/>'s project: the image and the step's place in its edit list, as
    /// <see cref="Made"/> names them. Two projects made from one template have the same image names, so a step is its project's.</summary>
    public ImmutableHashSet<(string Image, int Index)> MadeAt { get; init; } = [];

    /// <summary>Whether this run made the step at <paramref name="index"/> of <paramref name="image"/> in the project in <paramref name="folder"/>.</summary>
    public bool MadeStep(string folder, string image, int index)
        => string.Equals(Folder, folder, StringComparison.OrdinalIgnoreCase) && MadeAt.Contains((image, index));

    /// <summary>
    /// What a run that finished did, in words: the steps it ran, or that nothing needed running. "The run finished" said neither.
    /// </summary>
    public static string FinishedWords(IReadOnlyList<string> made)
    {
        if (made.Count == 0)
        {
            return "Nothing to run: every step was up to date.";
        }

        if (made.Count == 1)
        {
            return $"Ran {made[0]}: it is up to date.";
        }

        var titles = made.Distinct(StringComparer.Ordinal).ToList();
        var named = titles.Count == 1 ? titles[0] : string.Join(", ", titles.Take(titles.Count - 1)) + " and " + titles[^1];
        return $"Ran {made.Count} steps: {named}.";
    }

    /// <summary>When the phase now running began, on the job's clock.</summary>
    internal long PhaseStartedAt { get; init; }

    /// <summary>How long the run took, set when it ended; <see cref="TimeSpan.Zero"/> while it runs.</summary>
    public TimeSpan Took { get; init; }

    /// <summary>The run's elapsed time as it stood when this state was made: how long it took once it ended; zero while the strip reads the clock itself.</summary>
    public TimeSpan Elapsed(TimeProvider time) => Running && StartedAt != 0 ? time.GetElapsedTime(StartedAt) : Took;

    /// <summary>
    /// How long the phase now running has still to go, from that phase's own rate so far; null when it is not counted, has too
    /// little done to give a rate, or has run too short a while to be measured (never a guess).
    /// </summary>
    public TimeSpan? Remaining(TimeProvider time)
    {
        if (!Running || Detail is not { Total: > 0, Done: >= MinDoneForRate } detail || PhaseStartedAt == 0 || detail.Done >= detail.Total)
        {
            return null;
        }

        var spent = time.GetElapsedTime(PhaseStartedAt);
        return spent < MinSpentForRate ? null : spent * ((detail.Total - detail.Done) / (double)detail.Done);
    }

    /// <summary>Items a phase needs done before its rate is a measure.</summary>
    public const int MinDoneForRate = 3;

    /// <summary>How long a phase must have run before its rate is a measure.</summary>
    public static readonly TimeSpan MinSpentForRate = TimeSpan.FromSeconds(5);

    /// <summary>How many of the oldest lines were dropped to keep the log bounded; the log says so at its head.</summary>
    public int Dropped { get; init; }

    /// <summary>How many of the dropped lines were Normal ones: what the log at its Normal level lost.</summary>
    public int DroppedNormal { get; init; }

    /// <summary>How many lines the level would show that were dropped: Normal's alone, or every one at Detailed.</summary>
    public int DroppedAt(StepLogLevel level) => level is StepLogLevel.Detailed ? Dropped : DroppedNormal;

    /// <summary>
    /// The Normal lines of <see cref="Log"/>, kept beside it and appended in the same swap, so the log's frame reads a list that is
    /// already there instead of filtering every kept line every frame.
    /// </summary>
    public ImmutableList<JobLogLine> NormalLog { get; init; } = [];

    /// <summary>The lines at <see cref="StepLogLevel.Normal"/>: what the log shows at its default level.</summary>
    public ImmutableArray<string> Lines => [.. NormalLog.Select(static l => l.Text)];

    /// <summary>The lines the level shows: Normal's, or all of them at Detailed, oldest first.</summary>
    public ImmutableList<JobLogLine> Shown(StepLogLevel level) => level is StepLogLevel.Detailed ? Log : NormalLog;

    /// <summary>
    /// The cancel source of the run this state belongs to, published in the same swap as <see cref="Running"/>, so a cancel can
    /// never find a state with no source and a run can never take another's.
    /// </summary>
    internal CancellationTokenSource? Owner { get; init; }

    /// <summary>The running step in words: its number and title, and how far it is where that is known.</summary>
    public string Words => !Running ? Text
        : StepIndex < 0 ? "Starting"
        : Detail is { } detail ? $"{Title}{(detail.Group.Length > 0 ? $", {detail.Group}" : string.Empty)}: {detail.Words}"
        : Fraction is { } fraction ? $"Step {StepIndex + 1}, {Title}: {Math.Round(Math.Clamp(fraction, 0d, 1d) * 100d):0} %"
        : $"Step {StepIndex + 1}, {Title}: running";
}

/// <summary>One line of a run's log with the level that shows it.</summary>
/// <param name="Level">Normal for a stage, Detailed for an item.</param>
/// <param name="Text">The line.</param>
public readonly record struct JobLogLine(StepLogLevel Level, string Text);

/// <summary>What a run left behind, handed to whoever refreshes the screen.</summary>
/// <param name="Folder">The project.</param>
/// <param name="Image">The image the run made.</param>
/// <param name="Outcome">How it ended.</param>
/// <param name="SelectStep">The step to select next: where the run stopped, or the step an off switch made; -1 for none.</param>
public sealed record WorkbenchJobSettled(string Folder, string Image, WorkbenchJobOutcome Outcome, int SelectStep);

/// <summary>
/// One run at a time off the render thread, for the processing app: starts <see cref="WorkbenchRunner.RunAsync"/> on the tracker
/// with a token linked to the app's, takes its progress and lines into <see cref="State"/>, and says when it ended. No window is
/// needed to drive it.
/// </summary>
/// <remarks>
/// A second start while one runs is refused (<see cref="TryStart"/> answers false), so no screen offers it. What a run did to the
/// steps is never read from here: the settled callback asks the runner afresh.
/// </remarks>
public sealed class WorkbenchJobs(
    WorkbenchRunner runner,
    OperationCatalog catalog,
    BackgroundTaskTracker tracker,
    ILogger logger,
    CancellationToken appToken,
    Action requestRedraw,
    Action<WorkbenchJobSettled> onSettled)
{
    /// <summary>The most lines a run keeps, all levels together; older ones are dropped and counted (<see cref="WorkbenchJobState.Dropped"/>).</summary>
    public const int MostLines = 20_000;

    private WorkbenchJobState _state = WorkbenchJobState.Idle;

    /// <summary>The clock the run's elapsed time and a phase's rate are read from; a test hands in a fake.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Where each run's steps run (<see cref="WorkbenchExecutionChoice.Choose"/>, decided once at the app's start): in this process by default.</summary>
    public StepExecutionSetting Execution { get; set; } = StepExecutionSetting.InProcess;

    /// <summary>What the job strip shows now.</summary>
    public WorkbenchJobState State => Volatile.Read(ref _state);

    /// <summary>True while a run is going.</summary>
    public bool IsRunning => State.Running;

    /// <summary>
    /// Starts a run of one image, up to <paramref name="through"/> or to the end of its list. False, and nothing started, while a
    /// run is going.
    /// </summary>
    /// <param name="folder">The project folder.</param>
    /// <param name="image">The image to make.</param>
    /// <param name="through">The step to make it up to, from 0; null for the whole image.</param>
    /// <param name="selectAfter">The step to select when the run ended without stopping at a refused one; -1 for none.</param>
    public bool TryStart(string folder, string image, int? through, int selectAfter = -1)
    {
        // The source is made first and published in the same swap that says a run is going, so Cancel finds it from the moment
        // Running is true; at the end a run drops only its own state.
        var cts = CancellationTokenSource.CreateLinkedTokenSource(appToken);
        var now = Time.GetTimestamp();
        var started = new WorkbenchJobState(true, image, -1, string.Empty, null, [], WorkbenchJobOutcome.None, string.Empty) { Owner = cts, StartedAt = now, PhaseStartedAt = now, Folder = folder };
        while (true)
        {
            var seen = State;
            if (seen.Running)
            {
                cts.Dispose();
                return false;
            }

            if (ReferenceEquals(Interlocked.CompareExchange(ref _state, started, seen), seen))
            {
                break;
            }
        }

        var outcome = WorkbenchJobOutcome.Cancelled;
        var stoppedAt = -1;
        requestRedraw();
        tracker.RunGuarded(async ct =>
            {
                var report = await runner.RunAsync(folder, new WorkbenchRunOptions
                {
                    Image = image,
                    Through = through,
                    Execution = Execution,
                    // The log names the step in its own "Step 2, Gradient" lines, so the runner's "[m 2 gradient]" in front of each is not wanted.
                    Say = line => Update(s => Append(s, StepLogLevel.Normal, line)),
                    SayUnnamed = true,
                    Progress = new Sink(Progressed),
                }, ct);
                ct.ThrowIfCancellationRequested();
                (outcome, stoppedAt) = Judge(report, image, through);
            },
            cts.Token, logger, "Run the workbench project",
            onError: ex =>
            {
                outcome = WorkbenchJobOutcome.Failed;
                Update(s => Append(s, StepLogLevel.Normal, $"The run failed: {ex.Message}"));
            },
            onCancel: () => outcome = WorkbenchJobOutcome.Cancelled,
            onFinally: () =>
            {
                Finish(cts, outcome);
                cts.Dispose();
                requestRedraw();
                onSettled(new WorkbenchJobSettled(folder, image, outcome, outcome is WorkbenchJobOutcome.Stopped ? stoppedAt : selectAfter));
            });
        return true;
    }

    /// <summary>Cancels the run that is going, if any; it ends at its next check of the token.</summary>
    public void Cancel()
    {
        if (State is { Running: true, Owner: { } cts })
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The run ended between the read and the cancel: there is nothing left to cancel.
            }
        }
    }

    private (WorkbenchJobOutcome, int) Judge(WorkbenchReport report, string imageName, int? through)
    {
        if (report.Refusal is { } refusal)
        {
            Update(s => s with { Text = refusal });
            return (WorkbenchJobOutcome.Stopped, -1);
        }

        // The report holds every image of the project; this run answers for the one it made, never for another's refusal.
        foreach (var image in report.Images.Where(i => string.Equals(i.Name, imageName, StringComparison.Ordinal)))
        {
            if (image.Refusal is { } imageRefusal)
            {
                Update(s => s with { Text = imageRefusal });
                return (WorkbenchJobOutcome.Stopped, -1);
            }

            var steps = through is { } last ? image.Steps.Where(step => step.Index <= last) : image.Steps;
            if (steps.FirstOrDefault(static step => step.State is StepState.Refused or StepState.Blocked) is { } stopped)
            {
                var title = TitleOf(stopped.Operation);
                var why = stopped.Message is { Length: > 0 } message ? message : stopped.Words;
                Update(s => s with { Text = $"Stopped at step {stopped.Index + 1}, {title} ({stopped.Words}): {why}" });
                return (WorkbenchJobOutcome.Stopped, stopped.Index);
            }
        }

        return (WorkbenchJobOutcome.Finished, -1);
    }

    private void Progressed(WorkbenchProgress progress)
    {
        var title = TitleOf(progress.Operation);
        switch (progress.Kind)
        {
            case WorkbenchProgressKind.Started:
                Update(s => s with { StepIndex = progress.StepIndex, Title = title, Fraction = null, Detail = null, PhaseStartedAt = Time.GetTimestamp() });
                break;
            case WorkbenchProgressKind.Fraction:
                Update(s => s with { StepIndex = progress.StepIndex, Title = title, Fraction = progress.Fraction });
                break;
            case WorkbenchProgressKind.Detail when progress.Step is { } step:
                // A phase that changes starts its own clock, so the estimate is from that phase's own rate.
                Update(s => s with
                {
                    StepIndex = progress.StepIndex,
                    Title = title,
                    Detail = step,
                    PhaseStartedAt = s.Detail is { } before && before.Phase == step.Phase && before.Group == step.Group ? s.PhaseStartedAt : Time.GetTimestamp(),
                });
                break;
            case WorkbenchProgressKind.Line when progress.Message is { } text:
                Update(s => Append(s, progress.Level, text));
                break;
            default:
                var words = progress.State is { } state ? StepStates.Words(state) : "ended";
                var line = $"Step {progress.StepIndex + 1}, {title}: {words}{(progress.Message is { Length: > 0 } m ? $". {m}" : string.Empty)}";
                var made = progress.Kind == WorkbenchProgressKind.Ended && progress.State == StepState.Ran;
                Update(s => Append(s with
                    {
                        StepIndex = progress.StepIndex, Title = title, Fraction = null, Detail = null,
                        Made = made ? s.Made.Add(title) : s.Made,
                        MadeAt = made ? s.MadeAt.Add((progress.Image, progress.StepIndex)) : s.MadeAt,
                    }, StepLogLevel.Normal, line));
                break;
        }
    }

    private void Finish(CancellationTokenSource owner, WorkbenchJobOutcome outcome)
    {
        var text = outcome switch
        {
            WorkbenchJobOutcome.Finished => null,
            WorkbenchJobOutcome.Cancelled => "The run was cancelled.",
            WorkbenchJobOutcome.Failed => "The run failed; its last line says why.",
            _ => null,
        };
        Update(s => ReferenceEquals(s.Owner, owner)
            ? s with { Running = false, Fraction = null, Detail = null, Outcome = outcome,
                Text = outcome == WorkbenchJobOutcome.Finished ? WorkbenchJobState.FinishedWords(s.Made) : text ?? s.Text, Owner = null, Took = s.StartedAt == 0 ? TimeSpan.Zero : Time.GetElapsedTime(s.StartedAt) }
            : s);
    }

    private string TitleOf(string operation) => catalog.TryGet(operation, out var op) ? op.Description.Title : operation;

    // One line added to the log, the oldest dropped (and counted) when the run has said more than it keeps.
    private static WorkbenchJobState Append(WorkbenchJobState state, StepLogLevel level, string text)
    {
        var line = new JobLogLine(level, text);
        var log = state.Log.Add(line);
        var normal = level is StepLogLevel.Normal ? state.NormalLog.Add(line) : state.NormalLog;
        var drop = log.Count - MostLines;
        if (drop <= 0)
        {
            return state with { Log = log, NormalLog = normal };
        }

        // Past the bound the oldest lines go, one with every line from then on, so this stays as cheap as the append: the
        // Normal list holds the log's Normal lines in the log's order, so the lines dropped from the log's head take the
        // same number of Normal lines from its head. Never a filter of every kept line, which a run past the bound would
        // pay on each line, inside the compare-and-swap.
        var droppedNormal = 0;
        for (var i = 0; i < drop; i++)
        {
            if (log[i].Level is StepLogLevel.Normal)
            {
                droppedNormal++;
            }
        }

        return state with
        {
            Log = log.RemoveRange(0, drop),
            NormalLog = droppedNormal > 0 ? normal.RemoveRange(0, droppedNormal) : normal,
            Dropped = state.Dropped + drop,
            DroppedNormal = state.DroppedNormal + droppedNormal,
        };
    }

    // Replaces the state with a change of it, by compare-and-swap, so the worker's writes and a reader never see half of one.
    private void Update(Func<WorkbenchJobState, WorkbenchJobState> change)
    {
        while (true)
        {
            var seen = State;
            var next = change(seen);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _state, next, seen), seen))
            {
                break;
            }
        }

        requestRedraw();
    }

    private sealed class Sink(Action<WorkbenchProgress> report) : IProgress<WorkbenchProgress>
    {
        public void Report(WorkbenchProgress value) => report(value);
    }
}

using System;
using System.Collections.Concurrent;
using TianWen.Lib.Imaging.Stacking;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using Microsoft.Extensions.Logging;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.IO;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>Where a step stands.</summary>
public enum StepState
{
    /// <summary>The edit is switched off: the edit after it takes what the edit before it made.</summary>
    Off,

    /// <summary>A derived step: made from its input when the step after it asks, and never stored.</summary>
    Derived,

    /// <summary>Its result is in the store, and nothing ran.</summary>
    Kept,

    /// <summary>Its result is not in the store and what was asked for needs it, so a run makes it.</summary>
    WillRun,

    /// <summary>Its result is not in the store and nothing asked for needs it: a step after it has its own result
    /// there, or the run stops before it (<see cref="WorkbenchRunOptions.Through"/> names an earlier step). It is made
    /// again only when something asks for it.</summary>
    NotNeeded,

    /// <summary>This run made its result.</summary>
    Ran,

    /// <summary>It cannot be planned, or it ran and gave no result; the message says why.</summary>
    Refused,

    /// <summary>A step before it, or an image it takes, gave no result.</summary>
    Blocked,
}

/// <summary>One edit of an image, as a status or a run found it.</summary>
/// <param name="Index">Its place in the edit list, from 0.</param>
/// <param name="Operation">The operation's id.</param>
/// <param name="State">Where it stands.</param>
/// <param name="Key">The step's key; empty for an edit that is off or could not be planned.</param>
/// <param name="Output">Its result in the store, when it is there: an image, or the finding of a step that writes
/// no pixels.</param>
/// <param name="CommandLine">The command that does this step from a terminal, program name first; empty where there is no key.</param>
/// <param name="Message">Why it was refused or blocked; null otherwise.</param>
/// <param name="ChangedSinceLastRun">True when the project recorded another key for this edit: its settings, or
/// something before it, changed since a run last made it.</param>
public sealed record StepReport(
    int Index,
    string Operation,
    StepState State,
    string Key,
    string? Output,
    ImmutableArray<string> CommandLine,
    string? Message,
    bool ChangedSinceLastRun)
{
    /// <summary>
    /// What serves the step on this computer (<see cref="IOperation.ServedBy"/>), the text its key holds: the enhancer
    /// of each role, the gradient corrector, the catalogue. It is what an automatic setting resolved to, so a status
    /// and a run say it beside the step. Empty where nothing outside the operation serves it, and for an edit that
    /// could not be planned.
    /// </summary>
    public string ServedBy { get; init; } = string.Empty;

    /// <summary>One short word for whose models <see cref="ServedBy"/> names (<see cref="IOperation.ServedTag"/>): rc,
    /// tw or mix. Empty where no model serves the step, or what serves it does not say whose it is.</summary>
    public string ServedTag { get; init; } = string.Empty;

    /// <summary>
    /// For a kept or ran step whose results are named by its run (the stack): the name of each result it gave, in the
    /// order it gave them, so a host can list the masters (a group each) without reading the store itself. Empty for
    /// every other step, and for one not yet made or whose results the store has lost.
    /// </summary>
    public ImmutableArray<string> Results { get; init; } = [];

    /// <summary>
    /// True when the step's result is there to be read: it is kept or this run made it, or, for a derived step (which keeps nothing),
    /// everything it reads is there. A derived step after a step not made yet is not up to date, and one after made steps is, so a
    /// project whose every step is made counts them all (<see cref="StepStates.CountUpToDate"/>).
    /// </summary>
    public bool UpToDate => State is StepState.Kept or StepState.Ran || (State is StepState.Derived && ReadsMade);

    /// <summary>For a derived step: true when everything it reads is there to be read (the runner knows its inputs). False otherwise.</summary>
    public bool ReadsMade { get; init; }

    /// <summary>The state in the words a person reads (<see cref="StepStates.Words"/>).</summary>
    public string Words => StepStates.Words(State);
}

/// <summary>The words for a step's state, said once for every host: the command line's output and a window's step bar.</summary>
public static class StepStates
{
    /// <summary>
    /// The steps of <paramref name="images"/> that are up to date (<see cref="StepReport.UpToDate"/>) of those that are on: the one count
    /// every host shows ("9 of 13 up to date"), Home's card and the run bar alike. A step switched off is in neither number.
    /// </summary>
    public static (int UpToDate, int Total) CountUpToDate(IEnumerable<ImageReport> images)
    {
        ArgumentNullException.ThrowIfNull(images);
        var (upToDate, total) = (0, 0);
        foreach (var step in images.SelectMany(static image => image.Steps))
        {
            if (step.State is StepState.Off)
            {
                continue;
            }

            total++;
            upToDate += step.UpToDate ? 1 : 0;
        }

        return (upToDate, total);
    }

    /// <summary>The state in the words a status or a run prints.</summary>
    public static string Words(StepState state) => state switch
    {
        StepState.Off => "off",
        StepState.Derived => "derived",
        StepState.Kept => "kept",
        StepState.WillRun => "will run",
        StepState.NotNeeded => "not in the store, and not needed",
        StepState.Ran => "ran",
        StepState.Refused => "refused",
        StepState.Blocked => "blocked",
        _ => state.ToString(),
    };
}

/// <summary>What a <see cref="WorkbenchProgress"/> tells.</summary>
public enum WorkbenchProgressKind
{
    /// <summary>The step's work began. A step taken from the store never starts: it is only reported ended, as kept.</summary>
    Started,

    /// <summary>How far the running step is, in <see cref="WorkbenchProgress.Fraction"/>.</summary>
    Fraction,

    /// <summary>The step ended; <see cref="WorkbenchProgress.State"/> says how.</summary>
    Ended,

    /// <summary>Where the running step stands in words and counts, in <see cref="WorkbenchProgress.Step"/>.</summary>
    Detail,

    /// <summary>One line of the running step's log, in <see cref="WorkbenchProgress.Message"/> at <see cref="WorkbenchProgress.Level"/>.</summary>
    Line,
}

/// <summary>One report of a run: a step started, how far it is, or that it ended.</summary>
/// <param name="Image">The image whose edit list holds the step.</param>
/// <param name="StepIndex">The step's place in that edit list, from 0 (the number a status prints is one more).</param>
/// <param name="Operation">The operation's id.</param>
/// <param name="Kind">What is told.</param>
public sealed record WorkbenchProgress(string Image, int StepIndex, string Operation, WorkbenchProgressKind Kind)
{
    /// <summary>For <see cref="WorkbenchProgressKind.Fraction"/>: how far the work is, in [0, 1].</summary>
    public double Fraction { get; init; }

    /// <summary>For <see cref="WorkbenchProgressKind.Ended"/>: Ran, Kept, Refused or Blocked.</summary>
    public StepState? State { get; init; }

    /// <summary>For an ended step that was refused or blocked: why. For a <see cref="WorkbenchProgressKind.Line"/>: the line.</summary>
    public string? Message { get; init; }

    /// <summary>For <see cref="WorkbenchProgressKind.Detail"/>: where the step stands.</summary>
    public StepProgress? Step { get; init; }

    /// <summary>For <see cref="WorkbenchProgressKind.Line"/>: the level that shows the line.</summary>
    public StepLogLevel Level { get; init; }
}

/// <summary>One image of a project, as a status or a run found it.</summary>
/// <param name="Name">The image's name.</param>
/// <param name="Path">Its original file.</param>
/// <param name="Key">The file's key; empty when it could not be read.</param>
/// <param name="Steps">Its edits, in order.</param>
/// <param name="Refusal">Why the image cannot be worked on at all (its file is not there); null otherwise.</param>
/// <param name="FileChangedSinceLastRun">True when the file is not the one a run last read.</param>
public sealed record ImageReport(
    string Name,
    string Path,
    string Key,
    ImmutableArray<StepReport> Steps,
    string? Refusal,
    bool FileChangedSinceLastRun);

/// <summary>What a status or a run found.</summary>
/// <param name="Images">Every image of the project.</param>
/// <param name="Refusal">Why the project could not be worked on, or an export could not be written; null otherwise.</param>
/// <param name="Exported">The file an export wrote; null when none was asked for or it failed.</param>
public sealed record WorkbenchReport(ImmutableArray<ImageReport> Images, string? Refusal, string? Exported = null)
{
    /// <summary>Something a person should know that is not a refusal (the run's results could not be recorded in an
    /// unreadable project file); the run still succeeded. Null when there is nothing to say.</summary>
    public string? Note { get; init; }

    /// <summary>Frames of the project's sets of frames that were read to know their digest.</summary>
    public int FramesDigested { get; init; }

    /// <summary>Frames whose digest the index had (<see cref="FrameDigestIndex"/>), their size and time unmoved.</summary>
    public int FramesFromIndex { get; init; }

    /// <summary>True when the frame digest index could not be written (the run is unaffected; the frames are read again next time).</summary>
    public bool FramesIndexNotSaved { get; init; }

    /// <summary>True when nothing was refused: the project read, every image has its file, and no step is refused or blocked.</summary>
    public bool Succeeded => Refusal is null
        && Images.All(static image => image.Refusal is null
            && image.Steps.All(static step => step.State is not (StepState.Refused or StepState.Blocked)));
}

/// <summary>What a run is asked for beyond "make every image".</summary>
public sealed record WorkbenchRunOptions
{
    /// <summary>Only this image, with whatever its edits take; null for every image of the project.</summary>
    public string? Image { get; init; }

    /// <summary>Also write <see cref="Image"/>'s final result as this file, compressed where the name ends in <c>.fits.gz</c>, and with
    /// <c>.fits</c> after a name that is not a FITS file's (<see cref="Image.FitsOutputPath"/>). A derived result (a crop) has no file of
    /// its own, so this is how one is had: the operation's own routine writes it, as its verb would. A step that
    /// writes no pixels (the plate solve) keeps only its finding, a header-only FITS file with no image, so the
    /// image to have is this export.</summary>
    public string? ExportPath { get; init; }

    /// <summary>Takes each line a step reports, with the step named in front.</summary>
    public Action<string>? Say { get; init; }

    /// <summary>Hand <see cref="Say"/> each line as the step said it, with no label in front: for a screen that names the running step
    /// itself (the workbench's log, whose "Gradient: ran" lines bracket them), where "[m 2 gradient]" is the runner's own shorthand.</summary>
    public bool SayUnnamed { get; init; }

    /// <summary>Read every frame of every set of frames to know its key, whatever the digest index holds
    /// (<see cref="FrameDigestIndex"/>), and correct the index: what finds a frame changed in place under an unchanged
    /// size and time.</summary>
    public bool VerifyFrames { get; init; }

    /// <summary>
    /// Make <see cref="Image"/> only up to this edit: its place in the image's edit list, from 0 (a status prints the
    /// number as one more). A status says which steps up to it will run and which are kept; a run makes that step's
    /// result, taking each earlier step from the store when its key is there and running it otherwise. The steps after
    /// it are not asked for: they are Kept where their result is in the store, else NotNeeded, never WillRun. Null makes
    /// the image whole. It needs <see cref="Image"/>, cannot be combined with <see cref="ExportPath"/> (an export is the
    /// image's final result, which a run to a step does not make), and a step out of range or switched off is refused in words.
    /// </summary>
    public int? Through { get; init; }

    /// <summary>Told, synchronously on the thread that does the work, of each step a run makes or takes from the store: that it
    /// started, how far it is where its operation reports a fraction, and that it ended with its state and message. A
    /// status reports nothing.</summary>
    public IProgress<WorkbenchProgress>? Progress { get; init; }

    /// <summary>
    /// Told, synchronously on the thread that does the work, how far the read of each set of frames is (a status as well as a
    /// run): the count once the frames are listed, then after each. This is what a first open spends its time on, so a screen
    /// can say "212 of 540" instead of nothing (#2576).
    /// </summary>
    public IProgress<FrameDigestProgress>? DigestProgress { get; init; }

    /// <summary>Where a step that writes files runs: <see cref="StepExecutionSetting.InProcess"/> (the default, and the one tests and the web
    /// host use), or a contained worker process (<see cref="StepExecutionSetting.InWorker"/>). The store entries are the same either way.</summary>
    public StepExecutionSetting Execution { get; init; } = StepExecutionSetting.InProcess;
}

/// <summary>
/// Runs a project's edit lists (docs/plans/stacking-workbench.md, W1): works out every step's key, takes from the step
/// store each step whose key is there, and runs the rest.
/// </summary>
/// <remarks>
/// <para><b>Nothing is decided by a date.</b> A step runs when its key is not in the store and something asked for
/// needs it. A project run twice runs nothing the second time; a changed setting changes the key of its step and of
/// the steps after it, so those run and the ones before it do not (the plan's rule 2).</para>
/// <para><b>Work is pulled from the end.</b> A step whose result is in the store needs nothing before it, so an
/// earlier result that is gone is not made again for its sake. A step that writes no pixels is the exception: what
/// it keeps is a finding, not an image, so it needs its input whenever its own result is needed.</para>
/// <para><b>A stored step reads a file and writes a file.</b> Only a derived step hands its result over in memory,
/// and only to the step after it.</para>
/// <para><b>A step that writes no pixels keeps its finding.</b> The finding is in the store under a key of its own
/// (<see cref="StepKey.OfFinding"/>), so the step is not run again; what it hands on is its input with the finding
/// applied, so it needs what is before it whenever it is needed itself.</para>
/// <para>Call it off a render thread: it digests the original files and reads and writes images.</para>
/// </remarks>
public sealed class WorkbenchRunner(OperationCatalog operations, Microsoft.Extensions.Logging.ILogger<WorkbenchRunner>? logger = null)
{
    /// <summary>What a run would do, with nothing run and no result written. It writes one file, the digest index of a set
    /// of frames (store/frames.json, creating store/), so that what it read is not read again.</summary>
    /// <param name="projectFolder">The project's folder.</param>
    /// <param name="image">Only what this image needs counts as needed; null for every image.</param>
    /// <param name="cancellationToken">Ends the work.</param>
    public Task<WorkbenchReport> StatusAsync(string projectFolder, string? image = null, CancellationToken cancellationToken = default)
        => GoAsync(projectFolder, new WorkbenchRunOptions { Image = image }, run: false, cancellationToken);

    /// <summary>As <see cref="StatusAsync(string, string?, CancellationToken)"/>, with the options a status reads: the
    /// image, and whether every frame is read again (<see cref="WorkbenchRunOptions.VerifyFrames"/>). Nothing is
    /// exported and no step runs.</summary>
    public Task<WorkbenchReport> StatusAsync(string projectFolder, WorkbenchRunOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return GoAsync(projectFolder, options with { ExportPath = null }, run: false, cancellationToken);
    }

    /// <summary>Makes what is asked for, running only the steps whose results are not in the store, and records each
    /// step's key and result in the project file.</summary>
    public Task<WorkbenchReport> RunAsync(string projectFolder, WorkbenchRunOptions? options = null, CancellationToken cancellationToken = default)
        => GoAsync(projectFolder, options ?? new WorkbenchRunOptions(), run: true, cancellationToken);

    private async Task<WorkbenchReport> GoAsync(string projectFolder, WorkbenchRunOptions options, bool run, CancellationToken cancellationToken)
    {
        var folder = Path.GetFullPath(projectFolder);
        var read = await WorkbenchProjectFile.ReadAsync(folder, cancellationToken);
        if (read.Project is not { } project)
        {
            return new WorkbenchReport([], read.Refusal ?? $"{folder} holds no project");
        }

        var images = OrEmpty(project.Images);
        var byName = new Dictionary<string, ProjectImage>(StringComparer.Ordinal);
        foreach (var image in images)
        {
            if (string.IsNullOrWhiteSpace(image.Name))
            {
                return new WorkbenchReport([], "an image of the project has no name");
            }

            if (!byName.TryAdd(image.Name, image))
            {
                return new WorkbenchReport([], $"two images of the project are named '{image.Name}'");
            }
        }

        if (options.Image is { } only && !byName.ContainsKey(only))
        {
            return new WorkbenchReport([], $"the project has no image named '{only}'");
        }

        if (options.ExportPath is not null && options.Image is null)
        {
            return new WorkbenchReport([], "an export needs the image to write named");
        }

        if (options.ExportPath is { } named && string.IsNullOrWhiteSpace(Path.GetFileName(named)))
        {
            return new WorkbenchReport([], "an export needs the name of the file to write");
        }

        // Where a read's time goes, said in the log (the first open of a night reads every frame once): store, index, planning, save.
        var phases = System.Diagnostics.Stopwatch.StartNew();
        var store = await StepStore.OpenAsync(Path.Combine(folder, StepStore.FolderName), cancellationToken);
        var storeOpened = phases.Elapsed;
        var frames = await FrameDigestIndex.OpenAsync(store.Folder, cancellationToken);
        var indexOpened = phases.Elapsed - storeOpened;
        phases.Restart();
        frames.KeepOnly(images.Where(static image => !string.IsNullOrWhiteSpace(image.Path)).Select(image => Path.GetFullPath(image.Path, folder)));
        var planner = new Planner(folder, byName, operations, store, frames, options.VerifyFrames, run ? options.Progress : null, options.DigestProgress,
            run && options.Execution.Mode == StepExecutionMode.Worker ? new WorkerStepExecutor(options.Execution, store) : null, cancellationToken);
        try
        {
            foreach (var image in images)
            {
                planner.Plan(image.Name);
            }
        }
        finally
        {
            // What a set of frames was digested as is kept, by a status too: reading a night again to say the same thing
            // is the cost the index is there to save. A cancelled walk keeps what it learned (an unfinished walk
            // prunes nothing), so the next run does not start the night from zero.
            var planned = phases.Elapsed;
            phases.Restart();
            await frames.SaveAsync(CancellationToken.None);
            logger?.LogInformation(
                "{Mode} of {Folder}: store opened in {StoreMs} ms, frame index opened in {IndexMs} ms, planned in {PlanMs} ms{Digest}, index saved in {SaveMs} ms",
                run ? "Run" : "Status read", folder, (long)storeOpened.TotalMilliseconds, (long)indexOpened.TotalMilliseconds, (long)planned.TotalMilliseconds,
                frames.LastTimings is { } t
                    ? $" (frames: listed {t.Listing.TotalMilliseconds:0} ms, digested {t.Digesting.TotalMilliseconds:0} ms, keyed {t.Keying.TotalMilliseconds:0} ms; {t.Frames} frames, {t.FromIndex} from the index, {t.Digested} digested)"
                    : string.Empty,
                (long)phases.Elapsed.TotalMilliseconds);
        }

        if (options.Through is { } through)
        {
            if (options.Image is not { } throughImage)
            {
                return new WorkbenchReport([], "making an image up to a step needs the image named");
            }

            if (options.ExportPath is not null)
            {
                return new WorkbenchReport([], "an export is the image's final result, which making it up to a step does not make: leave one of them out");
            }

            var edits = planner.Plan(throughImage).Steps;
            if (through < 0 || through >= edits.Count)
            {
                return new WorkbenchReport([], edits.Count == 0
                    ? $"'{throughImage}' has no edits, so there is no step {through + 1} to make"
                    : $"'{throughImage}' has {edits.Count} edit(s), so there is no step {through + 1} to make (1 to {edits.Count})");
            }

            if (!edits[through].Edit.Enabled)
            {
                return new WorkbenchReport([], $"step {through + 1} of '{throughImage}' ({edits[through].Edit.Operation}) is switched off: there is nothing to make up to it");
            }
        }

        // Always named as a FITS file is, so never the project file or anything else that is no image.
        var export = options.ExportPath is { } wanted ? Path.GetFullPath(Image.FitsOutputPath(wanted)) : null;
        if (export is { } target)
        {
            // No original is ever written, and the store holds only what it wrote itself.
            if (images.Any(image => planner.Plan(image.Name).Path is { Length: > 0 } original && SamePath(original, target)))
            {
                return new WorkbenchReport([], $"an export never writes over an original: {target} is an image of the project");
            }

            if (images.Any(image => planner.Plan(image.Name).Path is { Length: > 0 } original && Directory.Exists(original) && LiesAmongFrames(original, target)))
            {
                return new WorkbenchReport([], $"an export never writes among an original's frames: {target}");
            }

            if (target.StartsWith(store.Folder + Path.DirectorySeparatorChar, PathComparison))
            {
                return new WorkbenchReport([], $"an export never writes into the step store: {target}");
            }
        }

        ImmutableArray<string> asked = options.Image is { } name ? [name] : [.. images.Select(static image => image.Name)];
        // An image is made as far as it can be planned: a refused edit stops what is after it, never what is before.
        // Up to a step, the image is made as far as that step: what is after it is not asked for.
        Node? TargetOf(ImagePlan plan) => options.Through is { } upTo && string.Equals(plan.Image.Name, options.Image, StringComparison.Ordinal)
            ? plan.NodeThrough(upTo)
            : plan.Furthest;

        foreach (var each in asked)
        {
            if (TargetOf(planner.Plan(each)) is { } furthest)
            {
                MarkNeeded(furthest);
            }
        }

        planner.Settle();

        string? refusal = null;
        string? exported = null;
        if (run)
        {
            foreach (var each in asked)
            {
                var asking = planner.Plan(each);
                if (TargetOf(asking) is { } furthest
                    && await EnsureAsync(furthest, store, VoiceOf(options), cancellationToken) is null
                    && furthest is { Producer: { Step.State: StepState.Ran or StepState.Kept } gaveNone, ResultName: { Length: > 0 } leftOut }
                    && asking.Refusal is null)
                {
                    // The image ends at a result its step may leave out, or one its run did not name (its own, or the
                    // one of the image it starts from, with no edit switched on after it), and this run the step gave
                    // none: the image has nothing, which is said and not passed over. An edit after it says so itself,
                    // as blocked.
                    asking.Refusal = LeftOut(leftOut, store, gaveNone);
                }
            }

            if (export is not null && options.Image is { } exportImage)
            {
                refusal = await ExportAsync(planner.Plan(exportImage), export, store, VoiceOf(options), cancellationToken);
                exported = refusal is null ? export : null;
            }
        }

        // The report is read off the plan before the project file takes this run's keys, so "changed since the last
        // run" is said against the run before this one.
        var report = new WorkbenchReport([.. images.Select(image => planner.Plan(image.Name).Report(store))], refusal, exported)
        {
            FramesDigested = frames.Digested,
            FramesFromIndex = frames.FromIndex,
            FramesIndexNotSaved = frames.NotSaved,
        };
        if (run && await RecordAsync(folder, project, planner, cancellationToken) is { } note)
        {
            report = report with { Note = note };
        }

        return report;
    }

    // A step whose result is in the store needs nothing before it; any other needs every input it has.
    private static void MarkNeeded(Node node)
    {
        if (node.Needed)
        {
            return;
        }

        node.Needed = true;
        if (node.File is not null)
        {
            return;
        }

        if (node.Producer is { } producer)
        {
            // An extra result is made by the step that gives it.
            MarkNeeded(producer);
            return;
        }

        if (node.Operation is null)
        {
            return;
        }

        foreach (var input in node.Inputs)
        {
            MarkNeeded(input);
        }
    }

    // What a step can be handed for this node: its file, a derivation of its inputs, or (a stored step not in the
    // store) the file it has just been run into. Null when it, or something before it, gave no result.
    private async ValueTask<OperationInput?> EnsureAsync(Node node, StepStore store, Action<Node, string>? say, CancellationToken cancellationToken)
    {
        var handed = await MakeAsync(node, store, say, cancellationToken);
        if (node is { Step.State: StepState.Ran, Reported: false })
        {
            await KeepLogAsync(node, store, cancellationToken);
        }

        if (node is { Progress: { } progress, Step: { State: StepState.Ran or StepState.Kept or StepState.Refused or StepState.Blocked } ended, Reported: false })
        {
            // Once a step: a kept one is told ended with no start, and a step several edit lists reach is told once.
            node.Reported = true;
            progress.Report(new WorkbenchProgress(node.ImageName, ended.Index, node.Operation?.Description.Id ?? ended.Edit.Operation, WorkbenchProgressKind.Ended)
            {
                State = ended.State,
                Message = ended.Message,
            });
        }

        if (handed is null && node is { Attempt: { } attempt, Step: { State: StepState.Refused, Message: { } why } })
        {
            // What it was refused for is kept for the length of the call, under the step's key or the key of the run
            // it shares: another edit list that asks for the same one is told the same, and nothing runs again.
            attempt.Refusal ??= why;
        }

        return handed;
    }

    private async ValueTask<OperationInput?> MakeAsync(Node node, StepStore store, Action<Node, string>? say, CancellationToken cancellationToken)
    {
        if (node.File is { } file)
        {
            // A folder of frames is a capture: the steps that calibrate it share the project's masters (#2567).
            return node.Operation is null && Directory.Exists(file)
                ? OperationInput.FromFile(file).WithMastersFolder(Path.Combine(store.Folder, StepStore.MastersFolderName))
                : OperationInput.FromFile(file);
        }

        if (node.Producer is { } producer)
        {
            // An extra result is in the store once the step that gives it has run.
            if (await EnsureAsync(producer, store, say, cancellationToken) is null)
            {
                return null;
            }

            node.File = store.Find(node.Key);
            return node.File is { } extra ? OperationInput.FromFile(extra) : null;
        }

        if (node.Operation is not { } operation || node.Step is not { } step || step.State is StepState.Refused or StepState.Blocked)
        {
            return null;
        }

        if (operation is not (IDerivedOperation or IFindingOperation) && InStore(store, node) is { } made)
        {
            // Another image of the project has the same step, and this run has made it already: one result, one run.
            node.File = made;
            step.State = StepState.Kept;
            return OperationInput.FromFile(made);
        }

        if (node.Attempt is { Refusal: { } refusedEarlier })
        {
            // Another edit list of this call asked for this step, or for the run it shares, and it gave nothing. A
            // remover that fails after minutes of work is not run again for each master of its run, to fail again.
            step.State = StepState.Refused;
            step.Message = refusedEarlier;
            return null;
        }

        var inputs = await EnsureInputsAsync(node, step, store, say, cancellationToken);
        if (inputs is null)
        {
            return null;
        }

        if (operation is IDerivedOperation derived)
        {
            return HandOn(node, step, () => derived.Derive(node.Settings, inputs), cancellationToken);
        }

        if (operation is IFindingOperation finder)
        {
            return await FindAsync(node, step, finder, inputs, store, say, cancellationToken);
        }

        if (operation is IJointOperation joint)
        {
            Start(node);
            return await RunJointAsync(node, step, joint, inputs, store, say, cancellationToken);
        }

        if (operation is IRunNamedOperation named)
        {
            return await RunNamedAsync(node, step, named, inputs, store, say, cancellationToken);
        }

        if (operation is IMultiResultOperation several)
        {
            Start(node);
            return await RunSeveralAsync(node, step, several, inputs, store, say, cancellationToken);
        }

        using var staging = store.Stage(node.Key);
        Start(node);
        // The call itself is StepExecution's, which `tianwen workbench step` calls too; staging and commit stay here.
        var outcome = (await RunStepAsync(node, operation, node.Settings, inputs, [new StepOutputs(staging.Path)], Named(say, node), FractionsOf(node), cancellationToken)).Outcome;
        if (outcome.Succeeded && !File.Exists(staging.Path))
        {
            outcome = OperationOutcome.Failed($"'{operation.Description.Id}' reported a result and wrote no file");
        }

        if (!outcome.Succeeded)
        {
            step.State = StepState.Refused;
            step.Message = outcome.Message;
            return null;
        }

        node.File = await store.CommitAsync(staging, operation.Description.Id, cancellationToken);
        step.State = StepState.Ran;
        return OperationInput.FromFile(node.File);
    }

    // The call of an operation for a step: in this process, or in a worker when the run is set so. Staging and commit stay with the caller,
    // so a step makes the same store entries either way.
    private async ValueTask<StepRunResult> RunStepAsync(Node node, IOperation operation, string settings, IReadOnlyList<OperationInput> inputs,
        IReadOnlyList<StepOutputs> outputs, Action<string>? say, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        // What the step says while it runs is kept with its result (StepStore.LogPathOf), so its log is there to read on a later run that
        // only takes it from the store. A step run again starts a log of its own.
        var lines = node.Lines = new StepLog();
        Action<string> kept = line =>
        {
            lines.Add(StepLogLevel.Normal, line);
            say?.Invoke(line);
        };
        var reports = progress is FractionReport fractions ? fractions.KeepingLinesIn(lines) : progress;
        try
        {
            return node.Worker is { } worker
                ? await worker.RunAsync(operation, settings, inputs, outputs, kept, reports, cancellationToken)
                : await StepExecution.RunAsync(operation, settings, inputs, outputs, kept, reports, cancellationToken);
        }
        catch (Exception ex) when (IsAFailure(ex, cancellationToken))
        {
            return StepRunResult.Of(Threw(node, ex));
        }
    }

    // What a step throws (a full disk, most often) is that step's refusal, in the words a worker process gives for the same (StepWorker), and never
    // the end of the run: the images that do not take its result are still made. The stack trace goes to the log.
    private OperationOutcome Threw(Node node, Exception ex)
    {
        logger?.LogError(ex, "The step {Step} threw", node.Label);
        return OperationOutcome.Failed(ex.Message);
    }

    // True for anything thrown but the caller's own cancellation, which ends the run.
    private static bool IsAFailure(Exception ex, CancellationToken cancellationToken)
        => ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested;

    // What a step hands on that runs nothing for it; null, with the step refused, where that threw.
    private OperationInput? HandOn(Node node, StepPlan step, Func<OperationInput> result, CancellationToken cancellationToken)
    {
        try
        {
            return result();
        }
        catch (Exception ex) when (IsAFailure(ex, cancellationToken))
        {
            step.State = StepState.Refused;
            step.Message = Threw(node, ex).Message;
            return null;
        }
    }

    // The log of a step this call ran, written beside its result. The log is a help to read, never part of the result: a write that
    // fails leaves the step as it is. A step several images went through in one run is looked at under each of them, so each member's
    // result gets the run's log.
    private static async ValueTask KeepLogAsync(Node node, StepStore store, CancellationToken cancellationToken)
    {
        if (node.Lines is not { } lines || node.Key.Length == 0)
        {
            return;
        }

        var kept = lines.Lines.ToList();
        if (lines.Dropped > 0)
        {
            kept.Insert(0, (StepLogLevel.Normal, $"{lines.Dropped} earlier lines are not kept (a step's log keeps its last {StepLog.MostLines:N0})."));
        }

        var text = string.Join('\n', kept.Select(static line => (line.Level == StepLogLevel.Detailed ? "D " : "N ") + line.Text.ReplaceLineEndings(" ")));
        ImmutableArray<string> keys = node.RunKey.Length == 0 ? [node.Key] : [.. node.Inputs.Select(member => StepKey.OfMember(node.RunKey, member.Key))];
        try
        {
            foreach (var key in keys)
            {
                var path = store.LogPathOf(key);
                var temp = path + ".tmp";
                await File.WriteAllTextAsync(temp, text, cancellationToken);
                File.Move(temp, path, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The step's result is kept; only its log is not.
        }
    }

    /// <summary>The log a run of a step kept (<see cref="StepStore.LogPathOf"/>, the file at <paramref name="path"/>), each line with the
    /// level that shows it; empty where the step was never run with a log kept.</summary>
    public static ImmutableArray<(StepLogLevel Level, string Text)> ReadStepLog(string path)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            return [.. File.ReadAllLines(path).Where(static line => line.Length >= 2)
                .Select(static line => (line[0] == 'D' ? StepLogLevel.Detailed : StepLogLevel.Normal, line[2..]))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // A step that writes no pixels: its finding is taken from the store or made into it, and what is handed on is the
    // step's input with the finding applied.
    private async ValueTask<OperationInput?> FindAsync(Node node, StepPlan step, IFindingOperation finder, List<OperationInput> inputs, StepStore store,
        Action<Node, string>? say, CancellationToken cancellationToken)
    {
        var finding = node.Finding;
        if (finding is null)
        {
            if (store.Find(node.FindingKey) is { } found)
            {
                // Another image of the project has the same step, and this run has made its finding already.
                finding = found;
                step.State = StepState.Kept;
            }
            else
            {
                using var staging = store.Stage(node.FindingKey);
                Start(node);
                var outcome = (await RunStepAsync(node, finder, node.Settings, inputs, [new StepOutputs(staging.Path)], Named(say, node), FractionsOf(node), cancellationToken)).Outcome;
                if (outcome.Succeeded && !File.Exists(staging.Path))
                {
                    outcome = OperationOutcome.Failed($"'{finder.Description.Id}' reported a finding and wrote no file");
                }

                if (!outcome.Succeeded)
                {
                    step.State = StepState.Refused;
                    step.Message = outcome.Message;
                    return null;
                }

                finding = await store.CommitAsync(staging, finder.Description.Id, cancellationToken);
                step.State = StepState.Ran;
            }

            node.Finding = finding;
        }

        return HandOn(node, step, () => finder.Apply(node.Settings, inputs, finding), cancellationToken);
    }

    // One run for every image of it: each image's results are staged, the operation writes them all, and all are taken
    // into the store, each under its own key. The other images' edit lists then find theirs there.
    private async ValueTask<OperationInput?> RunJointAsync(Node node, StepPlan step, IJointOperation joint, List<OperationInput> members, StepStore store,
        Action<Node, string>? say, CancellationToken cancellationToken)
    {
        var stagings = new List<StepStaging>();
        try
        {
            var outputs = new List<StepOutputs>(node.Inputs.Length);
            foreach (var member in node.Inputs)
            {
                var memberKey = StepKey.OfMember(node.RunKey, member.Key);
                var main = store.Stage(memberKey);
                stagings.Add(main);
                var extras = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
                foreach (var result in joint.Description.ExtraResults)
                {
                    var staged = store.Stage(StepKey.OfResult(memberKey, result.Name));
                    stagings.Add(staged);
                    extras[result.Name] = staged.Path;
                }

                outputs.Add(new StepOutputs(main.Path) { Extra = extras.ToImmutable() });
            }

            var outcome = (await RunStepAsync(node, joint, node.Settings, members, outputs, Named(say, node), null, cancellationToken)).Outcome;
            if (outcome.Succeeded && stagings.Find(static staged => !File.Exists(staged.Path)) is { } missing)
            {
                outcome = OperationOutcome.Failed($"'{joint.Description.Id}' reported its results and did not write {Path.GetFileName(missing.Path)}");
            }

            if (!outcome.Succeeded)
            {
                step.State = StepState.Refused;
                step.Message = outcome.Message;
                return null;
            }

            foreach (var staged in stagings)
            {
                await store.CommitAsync(staged, joint.Description.Id, cancellationToken);
            }
        }
        finally
        {
            foreach (var staged in stagings)
            {
                staged.Dispose();
            }
        }

        node.File = store.Find(node.Key);
        step.State = StepState.Ran;
        return node.File is { } stored ? OperationInput.FromFile(stored) : null;
    }

    // One run with fixed inputs that gives several results: the main one and each extra one are staged, the operation
    // writes them all, and all are taken into the store, each under its own key.
    private async ValueTask<OperationInput?> RunSeveralAsync(Node node, StepPlan step, IMultiResultOperation several, List<OperationInput> inputs, StepStore store,
        Action<Node, string>? say, CancellationToken cancellationToken)
    {
        var stagings = new List<StepStaging>();
        try
        {
            var main = store.Stage(node.Key);
            stagings.Add(main);
            var extras = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            // The places of the results the step may leave out, by name: one of these not written is no failure.
            var mayBeLeftOut = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var result in several.Description.ExtraResults)
            {
                var staged = store.Stage(StepKey.OfResult(node.Key, result.Name));
                stagings.Add(staged);
                extras[result.Name] = staged.Path;
                if (result.Optional)
                {
                    mayBeLeftOut[staged.Path] = result.Name;
                }
            }

            var outcome = (await RunStepAsync(node, several, node.Settings, inputs, [new StepOutputs(main.Path) { Extra = extras.ToImmutable() }], Named(say, node), null, cancellationToken)).Outcome;
            if (outcome.Succeeded && stagings.Find(staged => !mayBeLeftOut.ContainsKey(staged.Path) && !File.Exists(staged.Path)) is { } missing)
            {
                outcome = OperationOutcome.Failed($"'{several.Description.Id}' reported its results and did not write {Path.GetFileName(missing.Path)}");
            }

            if (!outcome.Succeeded)
            {
                step.State = StepState.Refused;
                step.Message = outcome.Message;
                return null;
            }

            // The extra results first and the main one last. The order does not decide what is kept (InStore needs the main
            // result and every extra, so a run that ends between two commits is made again either way). The main one's
            // entry names the results the step left out, so a result the store loses later is not taken for one of them.
            ImmutableArray<string> leftOut = [.. mayBeLeftOut.Where(static place => !File.Exists(place.Key)).Select(static place => place.Value).Order(StringComparer.Ordinal)];
            for (var i = stagings.Count - 1; i >= 1; i--)
            {
                // A result the step left out has no file to take in.
                if (File.Exists(stagings[i].Path))
                {
                    await store.CommitAsync(stagings[i], several.Description.Id, cancellationToken);
                }
            }

            await store.CommitAsync(main, several.Description.Id, leftOut, cancellationToken);
        }
        finally
        {
            foreach (var staged in stagings)
            {
                staged.Dispose();
            }
        }

        node.File = store.Find(node.Key);
        step.State = StepState.Ran;
        return node.File is { } stored ? OperationInput.FromFile(stored) : null;
    }

    // One run whose results are named by the run itself (a stack's masters): it writes into a folder of its own, each
    // result it names is taken into the store under its own key with the files that belong beside it, and the list of
    // the names last, under the step's key. The step is kept only when the list is there and every result it names.
    private async ValueTask<OperationInput?> RunNamedAsync(Node node, StepPlan step, IRunNamedOperation named, List<OperationInput> inputs, StepStore store,
        Action<Node, string>? say, CancellationToken cancellationToken)
    {
        var id = named.Description.Id;
        using var work = store.Work();
        Start(node);
        var ran = await RunStepAsync(node, named, node.Settings, inputs, [new StepOutputs(work.Folder)], Named(say, node), FractionsOf(node), cancellationToken);
        var outcome = ran.Outcome;
        var results = ran.Named;
        if (outcome.Succeeded)
        {
            if (results.IsEmpty)
            {
                outcome = OperationOutcome.Failed($"'{id}' reported its results and named none");
            }
            else if (results.Select(static result => result.Name).Distinct(StringComparer.Ordinal).Count() != results.Length)
            {
                outcome = OperationOutcome.Failed($"'{id}' gave two results one name");
            }
            else if (results.FirstOrDefault(static result => !File.Exists(result.File)) is { } missing)
            {
                outcome = OperationOutcome.Failed($"'{id}' named the result '{missing.Name}' and did not write {Path.GetFileName(missing.File)}");
            }
        }

        if (!outcome.Succeeded)
        {
            step.State = StepState.Refused;
            step.Message = outcome.Message;
            return null;
        }

        foreach (var result in results)
        {
            await store.AdoptAsync(StepKey.OfResult(node.Key, result.Name), result.File, result.Companions.IsDefault ? [] : result.Companions, id, cancellationToken);
        }

        using var list = store.Stage(node.Key, StepResultsList.Ending);
        await StepResultsList.WriteAsync(list.Path, [.. results.Select(static result => result.Name)], cancellationToken);
        node.File = await store.CommitAsync(list, id, cancellationToken);
        step.State = StepState.Ran;
        return OperationInput.FromFile(node.File);
    }

    // What an image is told when the result it starts from is one its step may leave out, and did.
    private static string LeftOut(string result) => $"the step it starts from gave no '{result}' for these images";

    // The same, with what a step whose results are named by its run did give.
    private static string LeftOut(string result, StepStore store, Node producer)
        => LeftOut(result) + (producer.Operation is IRunNamedOperation && NamesIn(store, producer) is { Length: > 0 } gave
            ? $": it gave {string.Join(", ", gave)}"
            : string.Empty);

    // A step's main result in the store, when its extra results are there too: a step is kept whole or made again. A
    // result it may leave out is there, or named by the main result's entry as left out; one it gave and the store has
    // lost since makes the step run again. A step whose results are named by its run is whole when its list is there
    // with every result the list names.
    private static string? InStore(StepStore store, Node node)
    {
        if (store.Find(node.Key) is not { } file
            || !node.ExtraKeys.All(key => store.Find(key) is not null)
            || !node.OptionalResults.All(name => store.Find(StepKey.OfResult(node.Key, name)) is not null || store.LeftOut(node.Key, name)))
        {
            return null;
        }

        return node.Operation is not IRunNamedOperation || NamesIn(store, node) is not null ? file : null;
    }

    // The names of the results a step named by its run gave, where its list and every result of it are in the store.
    private static ImmutableArray<string>? NamesIn(StepStore store, Node node)
        => store.Find(node.Key) is { } list && StepResultsList.TryRead(list, out var names)
            && names.All(name => store.Find(StepKey.OfResult(node.Key, name)) is not null)
            ? names
            : null;

    private async ValueTask<List<OperationInput>?> EnsureInputsAsync(Node node, StepPlan step, StepStore store, Action<Node, string>? say, CancellationToken cancellationToken)
    {
        var inputs = new List<OperationInput>(node.Inputs.Length);
        foreach (var input in node.Inputs)
        {
            if (await EnsureAsync(input, store, say, cancellationToken) is not { } value)
            {
                step.State = StepState.Blocked;
                // A result its step may leave out, and did, is said so in words rather than as no result.
                step.Message = input is { ResultName: { Length: > 0 } leftOut, Producer.Step.State: StepState.Ran or StepState.Kept }
                    ? $"'{input.Label}', which it takes: {LeftOut(leftOut)}"
                    : $"'{input.Label}', which it takes, gave no result";
                return null;
            }

            inputs.Add(value);
        }

        return inputs;
    }

    // Writes an image's final result as a file; null when written, else why not.
    private async ValueTask<string?> ExportAsync(ImagePlan plan, string exportPath, StepStore store, Action<Node, string>? say, CancellationToken cancellationToken)
    {
        var name = plan.Image.Name;
        if (plan.Head is not { } head)
        {
            return $"'{name}' has no result, so there is nothing to export";
        }

        if (head.Operation is null && head.Producer is null)
        {
            return $"'{name}' has no edit switched on: its result is its own file, {head.File}";
        }

        if (head.Operation is IRunNamedOperation)
        {
            return $"'{name}' gives one master for each group rather than one image: export one of its masters, or start a chain from one (Process this master, or workbench process)";
        }

        try
        {
            if (Path.GetDirectoryName(exportPath) is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
            }

            if (head.File is not null)
            {
                // A stored result is already the file its verb writes, and so is what the verb writes beside it.
                return store.TryCopy(head.Key, exportPath) ? null : $"'{name}' gave no result, so there is nothing to export";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{exportPath} cannot be written: {ex.Message}";
        }

        if (head.Step is not { } step || head.Operation is not { } operation || operation is not (IDerivedOperation or IFindingOperation))
        {
            return $"'{name}' gave no result, so there is nothing to export";
        }

        // A derived result has no file, and neither has the result of a step that writes no pixels: the operation's
        // own routine writes one, as its verb would.
        var inputs = await EnsureInputsAsync(head, step, store, say, cancellationToken);
        if (inputs is null)
        {
            return $"'{name}' has no result, so there is nothing to export";
        }

        try
        {
            if (operation is IFindingOperation finder)
            {
                // From the finding the run made or kept: nothing is found out a second time.
                if (head.Finding is not { } finding)
                {
                    return $"'{name}' gave no result, so there is nothing to export";
                }

                var written = finder.Write(head.Settings, inputs, finding, exportPath);
                return written.Succeeded ? null : written.Message;
            }

            var outcome = await operation.RunAsync(head.Settings, inputs, exportPath, Named(say, head), cancellationToken);
            return outcome.Succeeded ? null : outcome.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{exportPath} cannot be written: {ex.Message}";
        }
        catch (Exception ex) when (IsAFailure(ex, cancellationToken))
        {
            return $"'{name}' could not be exported: {Threw(head, ex).Message}";
        }
    }

    // The project file with this run's keys and results in it, written only when one of them changed. A run can last
    // minutes, so the file is read again under the file's lock and the keys go onto the edits that are still the ones
    // the run planned: an edit made to project.json meanwhile is kept, and an edit changed since gets no key of a
    // result it did not make.
    // Returns a note when the file could not be read under the lock (missing, or saved half way): it is then left as
    // it is, never overwritten with the run's start-of-run copy, and the next run finds the results again by their keys.
    private static async Task<string?> RecordAsync(string folder, WorkbenchProject project, Planner planner, CancellationToken cancellationToken)
    {
        if (!TryRecord(folder, project, planner, out _))
        {
            return null;
        }

        // A null from the callback leaves the file as the person left it: nothing is staged, so nothing is overwritten.
        var written = await WorkbenchProjectFile.UpdateAsync(
            folder,
            onDisk =>
            {
                if (onDisk is null)
                {
                    return null;
                }

                TryRecord(folder, onDisk, planner, out var recorded);
                return recorded;
            },
            cancellationToken);
        return written
            ? null
            : $"{WorkbenchProjectFile.PathIn(folder)} could not be read at the end of the run (it was removed or saved half way), so this run's results are not recorded in it; the next run finds them again";
    }

    // The keys and outputs of this run's plan put onto what is in <paramref name="current"/>, wherever the edit is still
    // the planned one; true when that changed anything.
    private static bool TryRecord(string folder, WorkbenchProject current, Planner planner, out WorkbenchProject recorded)
    {
        var changed = false;
        var images = ImmutableArray.CreateBuilder<ProjectImage>();
        foreach (var image in OrEmpty(current.Images))
        {
            if (!planner.Knows(image.Name) || planner.Plan(image.Name) is not { } plan
                || !string.Equals(plan.Image.Path, image.Path, StringComparison.Ordinal)
                || !string.Equals(plan.Image.From, image.From, StringComparison.Ordinal)
                || !string.Equals(plan.Image.Result, image.Result, StringComparison.Ordinal))
            {
                images.Add(image);
                continue;
            }

            var edits = ImmutableArray.CreateBuilder<ProjectEdit>(OrEmpty(image.Edits).Length);
            for (var index = 0; index < OrEmpty(image.Edits).Length; index++)
            {
                var edit = image.Edits[index];
                if (index < plan.Steps.Count
                    && plan.Steps[index] is { Node: { } node, State: StepState.Kept or StepState.Ran or StepState.Derived } step
                    && SameEdit(step.Edit, edit))
                {
                    var output = (node.File ?? node.Finding) is { } file ? Path.GetRelativePath(folder, file).Replace('\\', '/') : null;
                    if (!string.Equals(edit.Key, node.Key, StringComparison.Ordinal) || !string.Equals(edit.Output, output, StringComparison.Ordinal))
                    {
                        edit = edit with { Key = node.Key, Output = output };
                        changed = true;
                    }
                }

                edits.Add(edit);
            }

            var digest = plan.Key.Length > 0 ? plan.Key : image.Digest;
            changed |= !string.Equals(digest, image.Digest, StringComparison.Ordinal);
            images.Add(image with { Digest = digest, Edits = edits.ToImmutable() });
        }

        recorded = changed ? current with { Images = images.ToImmutable() } : current;
        return changed;
    }

    // Two edits that ask for the same step: the operation, its switch, its settings and the images it takes.
    private static bool SameEdit(ProjectEdit planned, ProjectEdit onDisk)
        => string.Equals(planned.Operation, onDisk.Operation, StringComparison.Ordinal)
            && planned.Enabled == onDisk.Enabled
            && OrEmpty(planned.Inputs).SequenceEqual(OrEmpty(onDisk.Inputs), StringComparer.Ordinal)
            && JsonNode.DeepEquals(planned.Settings ?? new JsonObject(), onDisk.Settings ?? new JsonObject());

    // A step's work began: told once, only for a step that is run (a kept step is only told ended).
    private static void Start(Node node)
    {
        if (node is { Progress: { } progress, Step: { } step })
        {
            progress.Report(new WorkbenchProgress(node.ImageName, step.Index, node.Operation?.Description.Id ?? step.Edit.Operation, WorkbenchProgressKind.Started));
        }
    }

    // Where a running operation reports its fraction: null when nobody listens. It reports on the caller's thread, as
    // the operation calls it, and never outside [0, 1].
    private static IProgress<double>? FractionsOf(Node node)
        => node is { Progress: { } progress, Step: { } step }
            ? new FractionReport(progress, node.ImageName, step.Index, node.Operation?.Description.Id ?? step.Edit.Operation)
            : null;

    private sealed class FractionReport(IProgress<WorkbenchProgress> progress, string image, int index, string operation,
        StepLog? lines = null) : IProgress<double>, IStepReports
    {
        /// <summary>The same reports, each line kept in <paramref name="kept"/> too.</summary>
        public FractionReport KeepingLinesIn(StepLog kept) => new(progress, image, index, operation, kept);

        public void Detail(StepProgress value)
            => progress.Report(new WorkbenchProgress(image, index, operation, WorkbenchProgressKind.Detail) { Step = value });

        public void Line(StepLogLevel level, string text)
        {
            lines?.Add(level, text);
            progress.Report(new WorkbenchProgress(image, index, operation, WorkbenchProgressKind.Line) { Level = level, Message = text });
        }

        public void Report(double value)
            => progress.Report(new WorkbenchProgress(image, index, operation, WorkbenchProgressKind.Fraction)
            {
                Fraction = double.IsNaN(value) ? 0 : Math.Clamp(value, 0, 1),
            });
    }

    /// <summary>
    /// What a step says while it runs, kept with its result (<see cref="StepStore.LogPathOf"/>): its last <see cref="MostLines"/> lines, as the
    /// job log keeps a run's, and how many came before them. Lines come from the step's own threads.
    /// </summary>
    internal sealed class StepLog
    {
        /// <summary>The most lines kept, the newest: the job log's own bound.</summary>
        public const int MostLines = 20_000;

        private readonly ConcurrentQueue<(StepLogLevel Level, string Text)> _lines = new();
        private int _dropped;

        /// <summary>The lines kept, oldest first.</summary>
        public IEnumerable<(StepLogLevel Level, string Text)> Lines => _lines;

        /// <summary>How many earlier lines were let go to keep the bound.</summary>
        public int Dropped => Volatile.Read(ref _dropped);

        /// <summary>Keeps a line, letting the oldest go past the bound.</summary>
        public void Add(StepLogLevel level, string text)
        {
            _lines.Enqueue((level, text));
            while (_lines.Count > MostLines && _lines.TryDequeue(out _))
            {
                Interlocked.Increment(ref _dropped);
            }
        }
    }

    private static Action<string>? Named(Action<Node, string>? say, Node node)
        => say is null ? null : line => say(node, line);

    // Where a step's lines go: to Say with the step's label in front, or as the step said them where the caller names the step itself.
    private static Action<Node, string>? VoiceOf(WorkbenchRunOptions options)
        => options.Say is not { } say ? null
            : options.SayUnnamed ? (_, line) => say(line)
            : (node, line) => say($"[{node.Label}] {line}");

    private static ImmutableArray<T> OrEmpty<T>(ImmutableArray<T> items) => items.IsDefault ? [] : items;

    // Two names of one file, as the file system this runs on compares them.
    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool SamePath(string one, string other) => string.Equals(Path.GetFullPath(one), Path.GetFullPath(other), PathComparison);

    // Whether <paramref name="inner"/> is <paramref name="folder"/> or lies anywhere under it.
    // The prefix test is FrameDigestIndex.IsUnder's, which keeps a root's own separator (E:\ or /) instead of doubling it.
    internal static bool HoldsOrIs(string folder, string inner)
    {
        var (outer, within) = (Path.GetFullPath(folder), Path.GetFullPath(inner));
        return string.Equals(Path.TrimEndingDirectorySeparator(outer), Path.TrimEndingDirectorySeparator(within), PathComparison)
            || FrameDigestIndex.IsUnder(within, outer);
    }

    // Whether a path lies among a capture's frames. The capture's own workdir is the one place inside its folder that is not among
    // them: the frames' key and the stack's scan leave it out (#2553), so a project there keeps its store and its exports in it.
    private static bool LiesAmongFrames(string capture, string path)
        => HoldsOrIs(capture, path) && !HoldsOrIs(Path.Combine(capture, StackingPipeline.WorkdirName), path);

    /// <summary>Something a step can take: an original file, or a step's result.</summary>
    private sealed class Node
    {
        /// <summary>What a message calls it: the image, and for a step its place and operation.</summary>
        public required string Label { get; init; }

        public required string Key { get; init; }

        /// <summary>Null for an original file.</summary>
        public IOperation? Operation { get; init; }

        /// <summary>The step's settings in canonical form.</summary>
        public string Settings { get; init; } = string.Empty;

        public ImmutableArray<Node> Inputs { get; init; } = [];

        public StepPlan? Step { get; init; }

        /// <summary>An original's file; a stored step's result once it is in the store.</summary>
        public string? File { get; set; }

        public bool Needed { get; set; }

        /// <summary>Who is told of this step's run (<see cref="WorkbenchRunOptions.Progress"/>); null on a status.</summary>
        public IProgress<WorkbenchProgress>? Progress { get; init; }

        /// <summary>Runs the step in a worker process (<see cref="WorkbenchRunOptions.Execution"/>); null runs it in this one.</summary>
        public WorkerStepExecutor? Worker { get; init; }

        /// <summary>The image whose edit list holds the step, for a progress report.</summary>
        public string ImageName { get; init; } = string.Empty;

        /// <summary>True once the step's end was told.</summary>
        public bool Reported { get; set; }

        /// <summary>What the step said while this call ran it; null for a step not run. Kept beside its result once it ran.</summary>
        public StepLog? Lines { get; set; }

        /// <summary>For a node that is an extra result of a step: the result's name. Null otherwise.</summary>
        public string? ResultName { get; init; }

        /// <summary>For a step several images go through in one run: the run's key. Its <see cref="Inputs"/> are then
        /// the images of the run, sorted by key. Empty otherwise.</summary>
        public string RunKey { get; init; } = string.Empty;

        /// <summary>What this step came to in this call, shared by every node of the same key (the run's key, for a
        /// step several images go through in one run), so a refusal is run into once and said to each. Null for an
        /// original and for a derived step, which run nothing.</summary>
        public Attempt? Attempt { get; init; }

        /// <summary>The keys of the step's extra results.</summary>
        public ImmutableArray<string> ExtraKeys { get; init; } = [];

        /// <summary>The names of the results the step may leave out: each is in the store, or the step's entry says it
        /// was left out.</summary>
        public ImmutableArray<string> OptionalResults { get; init; } = [];

        /// <summary>For an extra result: the step that gives it. Null otherwise.</summary>
        public Node? Producer { get; init; }

        /// <summary>For a step that writes no pixels: the key its finding is kept under. Empty otherwise.</summary>
        public string FindingKey { get; init; } = string.Empty;

        /// <summary>The finding's file once it is in the store. <see cref="File"/> stays null for such a step: it has no
        /// image there.</summary>
        public string? Finding { get; set; }
    }

    // What a step, or the run several images share, came to in one call.
    private sealed class Attempt
    {
        /// <summary>Why it gave nothing, once it has run and been refused.</summary>
        public string? Refusal { get; set; }
    }

    private sealed class StepPlan
    {
        public required int Index { get; init; }

        public required ProjectEdit Edit { get; init; }

        public Node? Node { get; set; }

        public StepState State { get; set; }

        public string? Message { get; set; }

        /// <summary>The command that does this step from a terminal, put together when a report asks for it: an input that is made by then is named by
        /// its file in the store, and one that is not by the file its own step's line writes. Null where the step has no key.</summary>
        public Func<ImmutableArray<string>>? CommandLine { get; set; }

        /// <summary>What serves the step, as its key holds it (<see cref="StepReport.ServedBy"/>).</summary>
        public string ServedBy { get; set; } = string.Empty;

        /// <summary>The short word for whose models serve it (<see cref="StepReport.ServedTag"/>).</summary>
        public string ServedTag { get; set; } = string.Empty;
    }

    private sealed class ImagePlan
    {
        public required ProjectImage Image { get; init; }

        public required string Path { get; init; }

        public string Key { get; set; } = string.Empty;

        public string? Refusal { get; set; }

        public List<StepPlan> Steps { get; } = [];

        /// <summary>The image as its edits leave it; null when it cannot be made.</summary>
        public Node? Head { get; set; }

        /// <summary>The image as far as its edits could be planned: <see cref="Head"/>, or what is before the first
        /// edit that was refused; null when its file is not there.</summary>
        public Node? Furthest { get; set; }

        /// <summary>What the image's first edit takes: its file, or what it starts from; null when that cannot be had.</summary>
        public Node? Origin { get; set; }

        /// <summary>The image as far as the edit at <paramref name="index"/>: that step's result, or where the steps up
        /// to it could be planned, when it, or one before it, cannot be.</summary>
        public Node? NodeThrough(int index)
        {
            var node = Origin;
            for (var i = 0; i <= index && i < Steps.Count; i++)
            {
                node = Steps[i].Node ?? node;
            }

            return node;
        }

        // True when what the node stands for is there to be read: an original's file, a result in the store or made by this call, a
        // finding kept, or a derived step's every input (a derived step keeps nothing, so it is there exactly when what it reads is).
        private static bool IsMade(Node node) => node switch
        {
            { Producer: { } producer } => node.File is not null || producer.Step?.State is StepState.Ran,
            { Operation: null } => node.File is not null,
            { Operation: IDerivedOperation } => node.Inputs.All(IsMade),
            { Operation: IFindingOperation } => node.Finding is not null || node.Step?.State is StepState.Kept or StepState.Ran,
            _ => node.File is not null || node.Step?.State is StepState.Kept or StepState.Ran,
        };

        public ImageReport Report(StepStore store) => new(
            Image.Name,
            Path.Length > 0 ? Path : Image.Result is { Length: > 0 } result ? $"from {Image.From} ({result})" : $"from {Image.From}",
            Key,
            [.. Steps.Select(step => new StepReport(
                step.Index,
                step.Edit.Operation,
                step.State,
                step.Node?.Key ?? string.Empty,
                step.Node?.File ?? step.Node?.Finding,
                step.CommandLine?.Invoke() ?? [],
                step.Message,
                step is { Node: { } node, Edit.Key: { } recorded } && !string.Equals(recorded, node.Key, StringComparison.Ordinal))
            {
                ServedBy = step.ServedBy,
                ServedTag = step.ServedTag,
                Results = step is { State: StepState.Kept or StepState.Ran, Node: { Operation: IRunNamedOperation } named } ? NamesIn(store, named) ?? [] : [],
                ReadsMade = step is { State: StepState.Derived, Node: { } derived } && IsMade(derived),
            })],
            Refusal,
            Image.Digest is { } digest && Key.Length > 0 && !string.Equals(digest, Key, StringComparison.Ordinal));
    }

    /// <summary>Works out every image's steps and keys, each image once.</summary>
    private sealed class Planner(string folder, Dictionary<string, ProjectImage> byName, OperationCatalog operations, StepStore store,
        FrameDigestIndex frames, bool verifyFrames, IProgress<WorkbenchProgress>? progress, IProgress<FrameDigestProgress>? digestProgress,
        WorkerStepExecutor? worker, CancellationToken cancellationToken)
    {
        private readonly Dictionary<string, ImagePlan> _plans = new(StringComparer.Ordinal);

        // What each step of this call came to, by its key, or by its run's key where several images share the run.
        private readonly Dictionary<string, Attempt> _attempts = new(StringComparer.Ordinal);

        // The images being planned, outermost first. An image named again while it is in here takes itself.
        private readonly List<string> _planning = [];

        // What serves an operation under given settings, asked once a plan. For a step a model serves the answer can
        // cost a licence probe (an RC-Astro role names its backend by asking whether its product is licensed), and a
        // plan would otherwise ask it for every step of every image, on a status as on a run.
        private readonly Dictionary<(IOperation Operation, string Settings), (string By, string Tag)> _served = [];

        public bool Knows(string name) => byName.ContainsKey(name);

        public ImagePlan Plan(string name)
        {
            if (_plans.TryGetValue(name, out var planned))
            {
                return planned;
            }

            var image = byName[name];
            var plan = new ImagePlan { Image = image, Path = string.IsNullOrWhiteSpace(image.Path) ? string.Empty : System.IO.Path.GetFullPath(image.Path, folder) };
            _planning.Add(name);
            try
            {
                PlanSteps(plan);
            }
            finally
            {
                _planning.RemoveAt(_planning.Count - 1);
            }

            _plans[name] = plan;
            return plan;
        }

        /// <summary>A step not in the store that nothing asked for needs is not going to run.</summary>
        public void Settle()
        {
            foreach (var plan in _plans.Values)
            {
                foreach (var step in plan.Steps)
                {
                    if (step is { State: StepState.WillRun, Node.Needed: false })
                    {
                        step.State = StepState.NotNeeded;
                    }
                }
            }
        }

        private void PlanSteps(ImagePlan plan)
        {
            var image = plan.Image;
            Node? current;
            if (image.From is { Length: > 0 } origin)
            {
                current = StartFrom(plan, origin);
            }
            else
            {
                if (image.Result is { Length: > 0 })
                {
                    plan.Refusal = "it names a result of another image and not the image: say which it starts from";
                }
                else if (string.IsNullOrWhiteSpace(image.Path))
                {
                    plan.Refusal = "it names no file";
                }
                else if (Directory.Exists(plan.Path))
                {
                    // A set of frames (a night's lights and its calibration frames): its key is every frame's place
                    // and digest, a digest taken from the index where the frame's size and time have not moved.
                    if (LiesAmongFrames(plan.Path, store.Folder))
                    {
                        plan.Refusal = "its folder holds this project's store, so a result would be one of its frames: keep the project's folder outside the frames";
                    }
                    else
                    {
                        plan.Key = frames.KeyOf(plan.Path, verifyFrames, out var unreadable, digestProgress, cancellationToken);
                        plan.Refusal = unreadable;
                    }
                }
                else if (!File.Exists(plan.Path))
                {
                    plan.Refusal = $"its file is not there: {plan.Path}";
                }
                else
                {
                    plan.Key = StepKey.OfFile(plan.Path);
                    if (plan.Key.Length == 0)
                    {
                        plan.Refusal = $"its file cannot be read: {plan.Path}";
                    }
                }

                current = plan.Refusal is null ? new Node { Label = image.Name, Key = plan.Key, File = plan.Path } : null;
            }

            plan.Furthest = current;
            plan.Origin = current;
            var edits = OrEmpty(image.Edits);
            for (var i = 0; i < edits.Length; i++)
            {
                var step = new StepPlan { Index = i, Edit = edits[i] };
                plan.Steps.Add(step);
                if (!step.Edit.Enabled)
                {
                    step.State = StepState.Off;
                    continue;
                }

                if (current is null)
                {
                    step.State = StepState.Blocked;
                    step.Message = "what is before it has no result";
                    continue;
                }

                current = PlanStep(plan, step, current);
                plan.Furthest = current ?? plan.Furthest;
            }

            plan.Head = current;
        }

        // Where an image that starts from another starts: that image as its edits leave it, or one of its extra results.
        // Null, with the reason on the plan, when there is no such start.
        private Node? StartFrom(ImagePlan plan, string origin)
        {
            var image = plan.Image;
            if (!string.IsNullOrWhiteSpace(image.Path))
            {
                plan.Refusal = "it names a file and an image to start from: one or the other";
                return null;
            }

            if (!byName.ContainsKey(origin))
            {
                plan.Refusal = $"it starts from the image '{origin}', and the project has none of that name";
                return null;
            }

            if (_planning.Contains(origin))
            {
                plan.Refusal = $"the images take one another in a circle: {string.Join(" -> ", _planning)} -> {origin}";
                return null;
            }

            var source = Plan(origin);
            if (image.Result is not { Length: > 0 } wanted)
            {
                if (source.Head is not { } head)
                {
                    // The reason that image has, when it has one, is said here too: one hop past a result its step
                    // left out, a status and a second run say that, as the first run does.
                    plan.Refusal = source.Refusal is { Length: > 0 } why
                        ? $"the image '{origin}', which it starts from, has no result: {why}"
                        : $"the image '{origin}', which it starts from, has no result";
                    return null;
                }

                if (head.Operation is IRunNamedOperation)
                {
                    plan.Refusal = $"'{origin}', which this starts from, gives one master for each group: say which master it starts from (\"result\")";
                    return null;
                }

                plan.Key = head.Key;
                return head;
            }

            // The last of that image's edits that gives a result of this name. An edit that is switched on and could
            // not be planned stops the search where it is the one that would give it, or where no operation has its
            // name and so nothing says what it gives: an earlier edit's result is never taken for the last one's.
            for (var i = source.Steps.Count - 1; i >= 0; i--)
            {
                var each = source.Steps[i];
                if (!each.Edit.Enabled || (operations.TryGet(each.Edit.Operation, out var named) && !Gives(named, wanted)))
                {
                    continue;
                }

                if (each.Node is not { } producer)
                {
                    plan.Refusal = $"edit {each.Index + 1} of the image '{origin}' ({each.Edit.Operation}), the last that would give '{wanted}', has no result";
                    return null;
                }

                var key = StepKey.OfResult(producer.Key, wanted);
                plan.Key = key;
                var whole = InStore(store, producer) is not null;
                var file = whole ? store.Find(key) : null;
                if (whole && file is null)
                {
                    // The step is whole in the store without this result, so it is one the step may leave out, and
                    // for these images it did: a status says so as a run does.
                    plan.Refusal = LeftOut(wanted, store, producer);
                    return null;
                }

                return new Node
                {
                    Label = $"{origin} {wanted}",
                    Key = key,
                    Producer = producer,
                    File = file,
                    ResultName = wanted,
                };
            }

            plan.Refusal = $"no edit of the image '{origin}' gives a result named '{wanted}'";
            return null;
        }

        // An operation's title for a refusal a person reads; its id where the catalog has none of that name.
        private string TitleOf(string operation) => operations.TryGet(operation, out var known) ? known.Description.Title : operation;

        // True for an operation one of whose results has this name, or could have: a step whose results are named by
        // its run gives whatever its run names, which only its list in the store says.
        private static bool Gives(IOperation operation, string result)
            => operation is IRunNamedOperation
                || operation.Description.ExtraResults.Any(role => string.Equals(role.Name, result, StringComparison.Ordinal));

        // The step's node, with its key and where it stands; null, with the step refused or blocked, when it cannot be planned.
        private Node? PlanStep(ImagePlan plan, StepPlan step, Node previous)
        {
            var edit = step.Edit;
            if (previous.Operation is IRunNamedOperation runNamed)
            {
                var after = runNamed.Description.Title;
                return Refuse(step, $"{TitleOf(edit.Operation)} cannot come after {after} in one chain: {after} gives one master for each group, so start a "
                    + "chain from one of its masters (Process this master, or workbench process) and add this step there");
            }

            if (!operations.TryGet(edit.Operation, out var operation))
            {
                return Refuse(step, $"there is no operation named '{edit.Operation}'");
            }

            if (!operation.TryReadSettings(edit.Settings?.ToJsonString(), out var settings, out var refusal))
            {
                return Refuse(step, refusal);
            }

            var id = operation.Description.Id;
            var roles = operation.Description.ExtraInputs;
            var named = OrEmpty(edit.Inputs);
            var joint = operation as IJointOperation;
            var needed = roles.Count(static role => !role.Optional);
            var anyNumber = operation.Description.AnyNumber;
            if (joint is null && !anyNumber && (named.Length < needed || named.Length > roles.Length))
            {
                var count = needed == roles.Length ? $"{needed}" : $"{needed} to {roles.Length}";
                return Refuse(step, roles.Length == 0
                    ? $"'{id}' takes no other image, and {named.Length} are named"
                    : $"'{id}' takes {count} other image(s) ({string.Join(", ", roles.Select(static role => role.Name))}), and {named.Length} are named");
            }

            var inputs = ImmutableArray.CreateBuilder<Node>(1 + named.Length);
            inputs.Add(previous);
            foreach (var name in named)
            {
                if (!byName.ContainsKey(name))
                {
                    return Refuse(step, $"it takes the image '{name}', and the project has none of that name");
                }

                if (_planning.Contains(name))
                {
                    return Refuse(step, $"the images take one another in a circle: {string.Join(" -> ", _planning)} -> {name}");
                }

                if (Plan(name).Head is not { } head)
                {
                    step.State = StepState.Blocked;
                    step.Message = $"the image '{name}', which it takes, has no result";
                    return null;
                }

                if (head.Operation is IRunNamedOperation)
                {
                    return Refuse(step, $"it takes '{name}', which gives one master for each group rather than one image: start a chain from one of "
                        + "its masters (Process this master, or workbench process) and take that");
                }

                inputs.Add(head);
            }

            if (!operation.Description.TakesFrameSet)
            {
                foreach (var input in inputs)
                {
                    if (FramesOf(input) is { } frameFolder)
                    {
                        return Refuse(step, $"{frameFolder} is a folder of frames, and '{id}' takes an image");
                    }
                }
            }

            Node node;
            var label = $"{plan.Image.Name} {step.Index + 1} {id}";
            if (joint is not null)
            {
                // The images of one run in an order every one of their edit lists agrees on, by key, so each list asks
                // for the same run and it happens once.
                var members = inputs.ToImmutable().Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
                for (var i = 1; i < members.Length; i++)
                {
                    if (string.Equals(members[i - 1].Key, members[i].Key, StringComparison.Ordinal))
                    {
                        return Refuse(step, $"'{id}' is handed one image twice: '{members[i].Label}' is '{members[i - 1].Label}'");
                    }
                }

                var runKey = StepKey.OfStep(operation.Description, settings, Served(step, operation, settings), [.. members.Select(static member => member.Key)]);
                var memberKey = StepKey.OfMember(runKey, previous.Key);
                node = new Node
                {
                    Label = label,
                    Key = memberKey,
                    Operation = operation,
                    Settings = settings,
                    Inputs = members,
                    Step = step,
                    Progress = progress,
                    Worker = worker,
                    ImageName = plan.Image.Name,
                    RunKey = runKey,
                    Attempt = AttemptOf(runKey),
                    ExtraKeys = [.. operation.Description.ExtraResults.Select(result => StepKey.OfResult(memberKey, result.Name))],
                };
                step.CommandLine = () => joint.CommandLine(
                    settings,
                    [.. members.Select(NameInALine)],
                    [.. members.Select(member => OutputsOf(operation.Description, StepKey.OfMember(runKey, member.Key)))]);
            }
            else
            {
                var taken = inputs.MoveToImmutable();
                if (anyNumber)
                {
                    // A set: in an order every edit list that holds this step agrees on, by key, so the lists share one
                    // result and it does not depend on the order an edit names the others in.
                    taken = taken.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
                    for (var i = 1; i < taken.Length; i++)
                    {
                        if (string.Equals(taken[i - 1].Key, taken[i].Key, StringComparison.Ordinal))
                        {
                            return Refuse(step, $"'{id}' is handed one image twice: '{taken[i].Label}' is '{taken[i - 1].Label}'");
                        }
                    }
                }

                var key = StepKey.OfStep(operation.Description, settings, Served(step, operation, settings), [.. taken.Select(static input => input.Key)]);
                node = new Node
                {
                    Label = label,
                    Key = key,
                    Operation = operation,
                    Settings = settings,
                    Inputs = taken,
                    Step = step,
                    Progress = progress,
                    Worker = worker,
                    ImageName = plan.Image.Name,
                    Attempt = operation is IDerivedOperation ? null : AttemptOf(key),
                    FindingKey = operation is IFindingOperation ? StepKey.OfFinding(key) : string.Empty,
                    // The results a step is not whole without: one it may leave out is not among them.
                    ExtraKeys = [.. operation.Description.ExtraResults.Where(static result => !result.Optional).Select(result => StepKey.OfResult(key, result.Name))],
                    OptionalResults = [.. operation.Description.ExtraResults.Where(static result => result.Optional).Select(static result => result.Name)],
                };
                step.CommandLine = () =>
                {
                    ImmutableArray<string> files = [.. node.Inputs.Select(NameInALine)];
                    return operation is IMultiResultOperation withResults
                        ? withResults.CommandLine(settings, files, OutputsOf(operation.Description, key))
                        // Results named by the run have no file to name beforehand: the line names the folder they go into.
                        : operation.CommandLine(settings, files, ByHand(operation.Description, key, operation is IRunNamedOperation ? string.Empty : operation.Description.FileEnding));
                };
            }

            step.Node = node;
            if (operation is IDerivedOperation)
            {
                step.State = StepState.Derived;
            }
            else if (operation is IFindingOperation)
            {
                // Settle() makes a finding that is not there NotNeeded where nothing asked for needs it.
                node.Finding = store.Find(node.FindingKey);
                step.State = node.Finding is null ? StepState.WillRun : StepState.Kept;
            }
            else if (InStore(store, node) is { } stored)
            {
                node.File = stored;
                step.State = StepState.Kept;
            }
            else
            {
                // Settle() makes this NotNeeded where nothing asked for needs it.
                step.State = StepState.WillRun;
            }

            return node;
        }

        // The one record of what a step, or the run several images share, came to in this call, by its key.
        private Attempt AttemptOf(string key)
        {
            if (!_attempts.TryGetValue(key, out var attempt))
            {
                attempt = new Attempt();
                _attempts[key] = attempt;
            }

            return attempt;
        }

        // The folder of frames a node hands on: a capture's own, or the one a step that writes no pixels went over (a calibration, a
        // grade), which hands on what it was handed. Null for an image.
        private static string? FramesOf(Node node) => node switch
        {
            { Operation: IFindingOperation, Inputs: [var first, ..] } => FramesOf(first),
            { Operation: null, Producer: null, File: { Length: > 0 } file } when Directory.Exists(file) => file,
            _ => null,
        };

        // Where a step's command line, run from a terminal, puts a result: the project's own folder, which is there, as the operation's name and
        // then the name the store gives the result. Never the store itself. What is in the store is taken for what its key names, so a copied line
        // run with one number changed would have replaced the step's result, and every later step would have taken it.
        private string ByHand(OperationDescription description, string key, string ending)
            => System.IO.Path.Combine(folder, $"{description.Id}-{StepStore.FileNameOf(key, ending)}");

        // What a command line names for an input: its file (an original, or a result in the store); the folder of frames that went through
        // a calibration or a grade; and for a result that has no file (a crop, a plate solve, a step not made yet) the one its own line writes.
        private string NameInALine(Node input) => input switch
        {
            { File: { } file } => file,
            _ when FramesOf(input) is { } frameFolder => frameFolder,
            { Operation: { } operation } => ByHand(operation.Description, input.Key, operation.Description.FileEnding),
            { Producer: { Operation: IRunNamedOperation named } run, ResultName: { Length: > 0 } result }
                => System.IO.Path.Combine(ByHand(named.Description, run.Key, string.Empty), named.FileNameOf(result)),
            { Producer.Operation: { } gives } => ByHand(gives.Description, input.Key, gives.Description.FileEnding),
            _ => store.PathOf(input.Key),
        };

        // Where a step's command line puts the results under this key, its extra ones beside its main one.
        private StepOutputs OutputsOf(OperationDescription description, string key)
            => new(ByHand(description, key, description.FileEnding))
            {
                Extra = description.ExtraResults.ToImmutableDictionary(
                    static result => result.Name, result => ByHand(description, StepKey.OfResult(key, result.Name), description.FileEnding), StringComparer.Ordinal),
            };

        // What serves the step, into its plan: the text its key holds, and the short word for whose models they are.
        private string Served(StepPlan step, IOperation operation, string settings)
        {
            if (!_served.TryGetValue((operation, settings), out var served))
            {
                served = operation.Served(settings);
                _served[(operation, settings)] = served;
            }

            (step.ServedBy, step.ServedTag) = served;
            return served.By;
        }

        private static Node? Refuse(StepPlan step, string why)
        {
            step.State = StepState.Refused;
            step.Message = why;
            return null;
        }
    }
}

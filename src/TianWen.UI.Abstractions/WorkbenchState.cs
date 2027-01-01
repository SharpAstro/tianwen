using System;
using System.Linq;
using System.Collections.Immutable;
using System.Threading;
using TianWen.Lib.Astrometry.Comets;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

/// <summary>
/// A project on its way open: what the screen can say before the runner has answered (#2576).
/// </summary>
/// <param name="Number">The read that owns this opening (<see cref="WorkbenchState.ReadNumber"/>); a superseded read changes nothing.</param>
/// <param name="Folder">The project's folder as chosen.</param>
/// <param name="Name">What the person calls it: the capture's folder name for a project in a capture's <c>workdir</c>, else the project's own.</param>
/// <param name="Project">The project file, once read (it is known without the runner); null until then.</param>
/// <param name="Digest">How far the fingerprint read of the frames is; null before the first frame is counted.</param>
public sealed record WorkbenchOpening(int Number, string Folder, string Name, WorkbenchProject? Project, FrameDigestProgress? Digest)
{
    /// <summary>The one line the screen says while it works: what is being read and how far.</summary>
    public string Words => Digest is { Total: > 0 } d
        ? $"Opening {Name}: reading the frames' fingerprints, {d.Done} of {d.Total}"
        : Project is null ? $"Opening {Name}: reading the project" : $"Opening {Name}: working out where each step stands";

    /// <summary>How far the fingerprint read is, 0 to 1; null when there is nothing to measure yet.</summary>
    public float? Fraction => Digest is { Total: > 0 } d ? (float)d.Done / d.Total : null;

    /// <summary>The name a person gives a project folder: a capture's <c>workdir</c> is named by the folder that holds it.</summary>
    public static string NameOf(string folder)
    {
        var full = System.IO.Path.TrimEndingDirectorySeparator(folder);
        var leaf = System.IO.Path.GetFileName(full);
        return string.Equals(leaf, "workdir", StringComparison.OrdinalIgnoreCase)
            && System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(full)) is { Length: > 0 } parent ? parent : leaf;
    }
}

/// <summary>
/// What the processing app knows of the project on show, as the runner last answered: the project, the image on show and
/// that image's report. It is one immutable value, replaced whole, so the render thread never sees half of an answer.
/// </summary>
/// <param name="Folder">The project folder (the one holding <c>project.json</c>).</param>
/// <param name="Project">The project file, read; null when it could not be read.</param>
/// <param name="ImageNames">The name of every image of the project, in file order.</param>
/// <param name="ImageName">The image on show; null when the project holds none.</param>
/// <param name="Image">The runner's report of that image: each edit's state; null when the project was refused.</param>
/// <param name="Refusal">Why the project cannot be worked on at all (no project file, one that does not read, a status the
/// runner refused); null when it can.</param>
public sealed record WorkbenchView(
    string Folder,
    WorkbenchProject? Project,
    ImmutableArray<string> ImageNames,
    string? ImageName,
    ImageReport? Image,
    string? Refusal)
{
    /// <summary>
    /// The files among the steps' outputs that were there when the runner answered, worked out off the render thread with the
    /// answer, so a frame asks this value and never the disk.
    /// </summary>
    public ImmutableHashSet<string> Existing { get; init; } = [];

    /// <summary>The runner's report of every image of the project, so the tree marks the steps of the images that are not on show too.</summary>
    public ImmutableArray<ImageReport> Reports { get; init; } = [];

    /// <summary>What the image's original is to the viewer, worked out with the answer; null before there is an image.</summary>
    public WorkbenchOriginal? Original { get; init; }

    /// <summary>The image on show, as the project file states it (its edits' settings).</summary>
    public ProjectImage? ProjectImage
        => Project is { } project && ImageName is { } name
            ? project.Images.FirstOrDefault(image => string.Equals(image.Name, name, StringComparison.Ordinal))
            : null;
}

/// <summary>
/// A read of the project on its way and what its answer is to do: which image it shows, which step it selects and whether a run to
/// that step starts with it. It goes with that one read, so an image or a step chosen after it never takes over what was asked
/// before it (a row's ▶ on image b, then a click on image c, once ran image c).
/// </summary>
/// <param name="Folder">The project's folder.</param>
/// <param name="Image">The image asked for; null for the project's first.</param>
/// <param name="Select">The step to select when the answer is in; -1 to keep the one selected (another image starts at its first).</param>
/// <param name="Run">True when a run to that step starts with the answer: a row's ▶ on an image that was not on show.</param>
public sealed record WorkbenchAsked(string Folder, string? Image, int Select = -1, bool Run = false);

/// <summary>
/// How a step that was added or removed moved the numbers of the others, for a press made on the steps as they were before their new
/// answer is on show.
/// </summary>
/// <param name="At">The place of the step added or removed, from 0.</param>
/// <param name="Removed">True for a removal, false for an addition.</param>
internal readonly record struct WorkbenchRenumbering(int At, bool Removed)
{
    /// <summary>The number the step shown as <paramref name="index"/> has now; the step before it for the one that was removed.</summary>
    public int Of(int index)
        => index < 0 ? index
            : Removed ? index > At || (index == At && At > 0) ? index - 1 : index
            : index >= At ? index + 1 : index;
}

/// <summary>
/// The state of the processing app's window: what the runner said about the project, which step is selected and the
/// flags the loop reads. Everything the runner said is set from its answer, never from a click.
/// </summary>
public sealed class WorkbenchState
{
    private WorkbenchView? _view;

    /// <summary>What the runner last said about the project on show; null before a project is opened.</summary>
    public WorkbenchView? View
    {
        get => Volatile.Read(ref _view);
        set => Volatile.Write(ref _view, value);
    }

    private WorkbenchFrames? _frames;

    /// <summary>What the project's capture folder holds (the tree's Frames section), read off the render thread; null until it is read.</summary>
    public WorkbenchFrames? Frames
    {
        get => Volatile.Read(ref _frames);
        set => Volatile.Write(ref _frames, value);
    }

    /// <summary>The frame group selected in the tree (Lights, Darks, Flats, Bias); null while a step is the selection.</summary>
    public string? SelectedFrames { get; set; }

    /// <summary>Why the last change of a setting or an on/off was refused, in words; null otherwise.</summary>
    public string? SettingRefusal { get; set; }

    /// <summary>True while the command line is unfolded under the selected step's panel (it is folded away otherwise).</summary>
    public bool CommandLineOpen { get; set; }

    /// <summary>The panel shows a step's settings that are not everyday ones (folded by default: the mockup's panel shows a few controls).</summary>
    public bool MoreSettingsOpen { get; set; }

    /// <summary>The file of a frame group shown on the canvas (a click on a file of the panel's list); null for none.</summary>
    public string? PreviewFrame { get; set; }

    /// <summary>True once the lights of the capture were handed to the background grading run (grading reads their pixels, so it waits for the first look at the Lights).</summary>
    public bool LightsGraded { get; set; }

    /// <summary>The verdict of each light graded so far, by place (<see cref="TianWen.Lib.Imaging.Workbench.CaptureDetection.GradeAsync(TianWen.Lib.Imaging.Workbench.DetectedCapture, TianWen.Lib.Imaging.Workbench.CaptureGradingOptions?, System.Threading.CancellationToken)"/>); the frames panel shows them.</summary>
    public System.Collections.Generic.IReadOnlyDictionary<string, TianWen.Lib.Imaging.Workbench.DetectedGrade> LightGrades { get; set; } = System.Collections.Immutable.ImmutableDictionary<string, TianWen.Lib.Imaging.Workbench.DetectedGrade>.Empty;

    /// <summary>
    /// What the background grading read of each light (its frame metrics and sky level), by place, once the run ends
    /// (<see cref="TianWen.Lib.Imaging.Workbench.CaptureDetection.GradeWithReadingsAsync"/>): Inspect draws from these, so a look at the lights or a
    /// Reject or Restore never reads a pixel again. Empty until the run ends.
    /// </summary>
    public System.Collections.Immutable.ImmutableDictionary<string, TianWen.Lib.Imaging.Grading.LightGrade> LightReadings { get; set; } = System.Collections.Immutable.ImmutableDictionary<string, TianWen.Lib.Imaging.Grading.LightGrade>.Empty;

    /// <summary>How far the background grading is: lights looked at, and lights to look at; <c>(0, 0)</c> when none is under way or done.</summary>
    public (int Done, int Total) Grading { get; set; }

    /// <summary>What Inspect shows (#1644): every lights group's inspection, read off the render thread by <see cref="TianWen.Lib.Imaging.Workbench.LightInspector"/> and replaced whole (the frame thread sets it); empty until read.</summary>
    public System.Collections.Immutable.ImmutableArray<TianWen.Lib.Imaging.Workbench.LightInspection> Inspection { get; set; } = [];

    /// <summary>What the frame group panels say of calibration (#1644): which masters each lights group takes and why, read off the render thread by <see cref="TianWen.Lib.Imaging.Workbench.CalibrationInspector"/> and replaced whole; null until read.</summary>
    public TianWen.Lib.Imaging.Workbench.CalibrationInspection? Calibration { get; set; }

    /// <summary>The Lights panel shows the reasons of each master its lights take (open), or only what each group takes (closed, the default, so the metrics table keeps its room).</summary>
    public bool CalibrationOpen { get; set; }

    /// <summary>True while the calibration is being read.</summary>
    public bool Calibrating { get; set; }

    /// <summary>Why the calibration was not inspected, in words; null otherwise.</summary>
    public string? CalibrationRefusal { get; set; }

    /// <summary>True while an inspection is being read.</summary>
    public bool Inspecting { get; set; }

    /// <summary>The Inspect column the table is sorted by.</summary>
    public InspectColumn InspectSort { get; set; } = InspectColumn.File;

    /// <summary>True when the sort runs from the largest.</summary>
    public bool InspectDescending { get; set; }

    /// <summary>The lights selected in the Inspect table, by place: Reject and Restore act on these.</summary>
    public System.Collections.Immutable.ImmutableArray<string> InspectSelected { get; set; } = [];

    /// <summary>The light the last plain click, Shift or Ctrl click was on, where a Shift click's range starts; null for none.</summary>
    public string? InspectAnchor { get; set; }

    /// <summary>The light the canvas shows through Inspect (a click, or a blink step); null for none.</summary>
    public string? InspectCurrent { get; set; }

    /// <summary>True while Play blinks through the lights.</summary>
    public bool BlinkPlaying { get; set; }

    /// <summary>Why the inspection was refused, in words; null otherwise. Every new inspection clears it.</summary>
    public string? InspectRefusal { get; set; }

    /// <summary>
    /// Why the last Reject or Restore was refused, in words; null otherwise. Apart from <see cref="InspectRefusal"/>, which the
    /// inspection read after the refusal would clear before anyone could read it.
    /// </summary>
    public string? HandRefusal { get; set; }

    /// <summary>True when the Inspect list scroll should bring the current light into view once (a blink step or a key moved it; a click does not).</summary>
    public bool InspectScrollToCurrent { get; set; }

    /// <summary>How much the log shows: one line a stage (Normal) or one a frame as well (Detailed). A property of the log and not of a run, so it can change after a run ended; kept per person by <see cref="WorkbenchActions.LogLevelChosen"/>.</summary>
    public TianWen.Lib.Imaging.Workbench.StepLogLevel LogLevel { get; set; }

    /// <summary>A workflow the person chose while their hand changes to the steps stand: asked about before it replaces them; null for none.</summary>
    public WorkbenchSwitch? PendingSwitch { get; set; }

    /// <summary>Why the last add, remove or switch of steps was refused, in words; null otherwise.</summary>
    public string? TreeRefusal { get; set; }

    /// <summary>What the workbench did to the steps on its own (a project's workflow renewed), said under the tree; null otherwise.</summary>
    public string? TreeNote { get; set; }

    /// <summary>What the fetch of a comet's track is doing (<see cref="WorkbenchActions.FetchMissingTrack"/>); null when none is under way.</summary>
    public string? FetchingTrack { get; set; }

    private WorkbenchHome? _home;

    /// <summary>
    /// What the Home screen lists (#2581): the remembered projects, newest first, each refreshed in place from its project. Null until
    /// the screen is first shown (or shown again after a project was closed), which is the frame's cue to load it. Replaced whole,
    /// written on the frame thread only (a job hands its answer over through <c>HandToFrame</c>).
    /// </summary>
    public WorkbenchHome? Home
    {
        get => Volatile.Read(ref _home);
        set => Volatile.Write(ref _home, value);
    }

    /// <summary>True from an open that asked to be remembered until the frame adopts its answer and records the project (#2581).</summary>
    internal bool RecordNextView { get; set; }

    private int _stage;

    /// <summary>The page on show: the workbench, or one of the two pages of New project. Opening a project is always the workbench.</summary>
    public WorkbenchStage Stage
    {
        get => (WorkbenchStage)Volatile.Read(ref _stage);
        set => Volatile.Write(ref _stage, (int)value);
    }

    private WorkbenchImport? _import;

    /// <summary>What the pages of New project show; null when no New project is under way. Replaced whole, from the Lib's answers.</summary>
    public WorkbenchImport? Import
    {
        get => Volatile.Read(ref _import);
        set => Volatile.Write(ref _import, value);
    }

    private string? _newProjectRefusal;

    /// <summary>Why the New project button made no project, in words (<see cref="WorkbenchProjects.NewAsync"/>'s refusal); null
    /// when the last one was made or none was asked. The next successful open clears it.</summary>
    public string? NewProjectRefusal
    {
        get => Volatile.Read(ref _newProjectRefusal);
        set => Volatile.Write(ref _newProjectRefusal, value);
    }

    private string? _masterRefusal;

    /// <summary>Why "Process this master" added nothing, in words (the routine's refusal); null when the last press worked or none
    /// was made. The next open of a project clears it.</summary>
    public string? MasterRefusal
    {
        get => Volatile.Read(ref _masterRefusal);
        set => Volatile.Write(ref _masterRefusal, value);
    }

    private string? _comparisonRefusal;

    /// <summary>Why the viewer cannot show the comparison asked for (no room on the card for the picture from before, a file that cannot be read), so
    /// the result stands alone; the panel says it. Null where nothing stands against it. Cleared when the screen asks for another picture.</summary>
    public string? ComparisonRefusal
    {
        get => Volatile.Read(ref _comparisonRefusal);
        set => Volatile.Write(ref _comparisonRefusal, value);
    }

    private int _isProcessingMaster;

    /// <summary>True from a press of "Process this master" until its images are in the project: no second press is taken meanwhile.</summary>
    public bool IsProcessingMaster
    {
        get => Volatile.Read(ref _isProcessingMaster) != 0;
        set => Volatile.Write(ref _isProcessingMaster, value ? 1 : 0);
    }

    /// <summary>
    /// The tails of jobs that wait for the frame (<see cref="WorkbenchActions"/> fills it from a job, <c>TryAdoptStatus</c> drains it on the
    /// render thread). It lives here so the run's settle callback, built before any instance exists, reaches the same queue.
    /// </summary>
    internal System.Collections.Concurrent.ConcurrentQueue<Action> TailsForFrame { get; } = new();

    /// <summary>The selected step's place in the edit list, from 0; -1 for none. Written on the frame thread only.</summary>
    public int SelectedStep { get; set; } = -1;

    /// <summary>The read of the project on its way and what its answer is to do; null while none is. Written on the frame thread only.</summary>
    public WorkbenchAsked? Asked { get; internal set; }

    /// <summary>True while the runner is asked for a status: the step bar then keeps what it had and says so.</summary>
    public bool IsReading => Asked is not null;

    /// <summary>
    /// How many changes to the project file are being written (a step, a setting, a workflow, a light left out), each counted from its
    /// press until the frame applied its answer. The steps on show may be older than the file meanwhile, so nothing runs and no
    /// other step is added or removed. Written on the frame thread only.
    /// </summary>
    internal int ChangesUnderWay { get; set; }

    // The number of the newest read started; a read's failure is adopted only while its own number is still this one.
    internal int ReadNumber;

    private WorkbenchOpening? _opening;

    /// <summary>
    /// The project being opened, from the moment it is chosen until the runner's answer (or its refusal) is on show; null otherwise. While
    /// it is set the screen names the project, lists the steps <c>project.json</c> holds and draws the fingerprint read's progress, and
    /// never says no project is open. Written by the read that owns it (a number guards a superseded read), read by the frame.
    /// </summary>
    public WorkbenchOpening? Opening => Volatile.Read(ref _opening);

    /// <summary>Starts the opening of a project: its name only, the steps and the progress follow as the read learns them.</summary>
    internal void BeginOpening(WorkbenchOpening opening) => Volatile.Write(ref _opening, opening);

    /// <summary>The opening is over, whichever way it ended; only the read that owns <paramref name="number"/> may end it.</summary>
    internal void EndOpening(int number)
    {
        var now = Volatile.Read(ref _opening);
        if (now is not null && now.Number == number)
        {
            Interlocked.CompareExchange(ref _opening, null, now);
        }
    }

    /// <summary>Records what a read learned of its opening (the project's steps, a step of the fingerprint read), unless a newer read owns it now.</summary>
    internal void UpdateOpening(int number, Func<WorkbenchOpening, WorkbenchOpening> learn)
    {
        while (true)
        {
            var now = Volatile.Read(ref _opening);
            if (now is null || now.Number != number)
            {
                return;
            }

            var next = learn(now);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _opening, next, now), now))
            {
                NeedsRedraw = true;
                return;
            }
        }
    }

    /// <summary>The window needs a frame. The clear after a frame leaves a raise that landed on another thread while that frame was drawn (a job's progress, a
    /// project read; <see cref="RedrawFlag"/>).</summary>
    public bool NeedsRedraw { get => Redraw.IsRaised; set => Redraw.Set(value); }

    /// <summary>The flag behind <see cref="NeedsRedraw"/>, which the host's <see cref="FrameDemand"/> begins and clears with each frame.</summary>
    internal RedrawFlag Redraw { get; } = new RedrawFlag(raised: true);

    /// <summary>Set when the selected step's command line was last put on the clipboard; cleared by choosing a step.</summary>
    public bool CommandCopied { get; set; }

    /// <summary>What the original is, in words, when the viewer cannot draw it (a folder of frames, a SER capture);
    /// null when the viewer is given the file.</summary>
    public string? OriginalNote { get; set; }

    /// <summary>The original's file as the viewer was last given it; null when it was given none.</summary>
    public string? OriginalFile { get; set; }

    /// <summary>What a run to the selected step would do, as the runner said it (a status through that step); null before the
    /// answer is in, and after any change of step or project. It is the runner's word, never the click's.</summary>
    public WorkbenchPlan? Plan
    {
        get => Volatile.Read(ref _plan);
        set => Volatile.Write(ref _plan, value);
    }

    private WorkbenchPlan? _plan;

    /// <summary>The view the person chose over the canvas; null until they choose, when a step shows its Output once it has one and its
    /// Log until then. A choice the selected step cannot offer is not shown.</summary>
    public WorkbenchViewKind? ChosenView { get; set; }
}

/// <summary>What the Home screen shows: the remembered projects, and whether the list is still being read.</summary>
/// <param name="Projects">The projects, newest first; a card is replaced in place when its refresh answers, so the list never reorders while shown.</param>
/// <param name="Loading">True until the list itself has been read from the file.</param>
public sealed record WorkbenchHome(ImmutableArray<TianWen.Lib.Imaging.Workbench.RecentProject> Projects, bool Loading)
{
    /// <summary>Each project's last result as a small picture, by its normalised folder; a project with none has no entry. Read from the project, never kept in the list's file.</summary>
    public ImmutableDictionary<string, TianWen.Lib.Imaging.ThumbnailRaster> Pictures { get; init; } = ImmutableDictionary<string, TianWen.Lib.Imaging.ThumbnailRaster>.Empty;
}

/// <summary>One group of the capture the tree's Frames section lists.</summary>
/// <param name="Name">Lights, Darks, Flats or Bias.</param>
/// <param name="Files">The files, as their places in the capture folder.</param>
public sealed record WorkbenchFrameGroup(string Name, ImmutableArray<string> Files)
{
    /// <summary>The files as the detection described them (kind, why, grade), in the order of <c>Files</c>; what the panel's file list shows.</summary>
    public ImmutableArray<TianWen.Lib.Imaging.Workbench.DetectedFile> Details { get; init; } = [];

    /// <summary>The group's detail line as the Import page words it, with the temperature: <c>10P/Tempel 2 · 60 s · IDAS LPS-D3 · gain 1600 · −5 °C</c>.</summary>
    public string Detail { get; init; } = string.Empty;

    /// <summary>How many files the group holds.</summary>
    public int Count => Files.Length;
}

/// <summary>What the project's capture folder holds, as the tree lists it.</summary>
/// <param name="Folder">The capture folder.</param>
/// <param name="Groups">Lights, Darks, Flats and Bias, in that order.</param>
/// <param name="Target">The target of the main light group (the capture's OBJECT card), for the top bar; empty where the files name none.</param>
/// <param name="Capture">The inventory the groups were made from; what the background grading is handed.</param>
public sealed record WorkbenchFrames(string Folder, ImmutableArray<WorkbenchFrameGroup> Groups, string Target = "", TianWen.Lib.Imaging.Workbench.DetectedCapture? Capture = null);

/// <summary>A workflow switch waiting for the person's answer.</summary>
/// <param name="Id">The workflow to switch to.</param>
/// <param name="Changes">How many hand changes to the steps it replaces.</param>
public sealed record WorkbenchSwitch(string Id, int Changes);

/// <summary>Which picture the canvas shows.</summary>
public enum WorkbenchViewKind
{
    /// <summary>The image's original file.</summary>
    Original,

    /// <summary>The selected step's stored result.</summary>
    Result,

    /// <summary>The selected step's input against its result, through the viewer's split.</summary>
    Comparison,

    /// <summary>The log of the last run, at the level the person chose.</summary>
    Log,

    /// <summary>The files the selected step takes and gave.</summary>
    Files,
}

/// <summary>
/// The runner's answer to "what would a run to this step do": a status through the step, so each earlier step is Kept or WillRun.
/// </summary>
/// <param name="Folder">The project folder it was asked of.</param>
/// <param name="Image">The image.</param>
/// <param name="Index">The step the status goes through.</param>
/// <param name="Steps">The image's steps as that status found them.</param>
public sealed record WorkbenchPlan(string Folder, string Image, int Index, ImmutableArray<StepReport> Steps)
{
    /// <summary>The outputs among its steps that were there when it was read, worked out off the render thread.</summary>
    public ImmutableHashSet<string> Existing { get; init; } = [];
}

/// <summary>What an image's original is to the viewer: a file it draws, or in words why not.</summary>
/// <param name="File">The file the viewer is given; null when it cannot draw the original.</param>
/// <param name="Note">What the original is in words when it cannot be drawn; null when there is a file.</param>
public sealed record WorkbenchOriginal(string? File, string? Note)
{
    /// <summary>Looks at the disk once; call it off the render thread.</summary>
    public static WorkbenchOriginal Of(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return new WorkbenchOriginal(null, null);
        }

        if (System.IO.Directory.Exists(path))
        {
            return new WorkbenchOriginal(null, "This image's original is a folder of frames. A step stacks them, and there is nothing to draw until it has run.");
        }

        if (string.Equals(System.IO.Path.GetExtension(path), ".ser", StringComparison.OrdinalIgnoreCase))
        {
            return new WorkbenchOriginal(null, "This image's original is a SER capture. The planetary stack step makes its master, and there is nothing to draw until it has run.");
        }

        if (!System.IO.File.Exists(path))
        {
            return new WorkbenchOriginal(null, $"The original is not there: {path}");
        }

        return CometTrack.IsTrackFile(path)
            ? new WorkbenchOriginal(null, "This image's original is a comet's track: where the comet stood through the night. The comet stack reads it, and there is nothing to draw.")
            : new WorkbenchOriginal(path, null);
    }

    /// <summary>The outputs among <paramref name="steps"/> that exist now; call it off the render thread.</summary>
    public static ImmutableHashSet<string> ExistingOutputs(System.Collections.Generic.IEnumerable<StepReport> steps)
        => steps.Select(static s => s.Output).OfType<string>().Where(static o => o.Length > 0 && System.IO.File.Exists(o)).ToImmutableHashSet();
}

/// <summary>What the "Run to here" button says it will do.</summary>
/// <param name="Label">The button's words.</param>
/// <param name="CanRun">True when pressing it starts a run.</param>
/// <param name="Index">The step the run goes through, from 0; -1 for none.</param>
public sealed record WorkbenchRunOffer(string Label, bool CanRun, int Index);

/// <summary>What the selected step can show: its result and its input as files, or in words why not.</summary>
/// <param name="ResultFile">The step's stored result as an image file; null when it has none of its own.</param>
/// <param name="ResultNote">Why there is no result to show; null when there is one.</param>
/// <param name="InputFile">The file of the step's input; null when there is none to compare with.</param>
/// <param name="ComparisonNote">Why there is no comparison; null when there is one.</param>
public sealed record WorkbenchViewOffer(string? ResultFile, string? ResultNote, string? InputFile, string? ComparisonNote)
{
    /// <summary>True when Result can be chosen.</summary>
    public bool ResultOffered => ResultFile is not null;

    /// <summary>True when Comparison can be chosen.</summary>
    public bool ComparisonOffered => ResultFile is not null && InputFile is not null;
}

/// <summary>What the viewer is to show: the view and the one or two files it takes (the input first for a comparison).</summary>
public sealed record WorkbenchShown(WorkbenchViewKind Kind, string? Input, string? File);

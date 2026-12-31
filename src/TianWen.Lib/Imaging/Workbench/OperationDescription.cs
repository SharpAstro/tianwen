using System.Collections.Immutable;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>How an operation's output is kept (docs/plans/stacking-workbench.md, "An operation").</summary>
public enum OperationOutputKind
{
    /// <summary>A file in the step store, written once and found again by its key: a gradient fit, a linear fit.</summary>
    Stored,

    /// <summary>Made again from its input whenever it is asked for, and never stored: a crop.</summary>
    Derived,

    /// <summary>No pixels are written (the plan's "metadata"): what the operation finds out about its input is a small
    /// file in the step store, and its result is its input with that applied. A plate solve.</summary>
    Finding,
}

/// <summary>One setting of an operation, as a listing or a panel shows it. Its default is not repeated here: it is the
/// value in <see cref="IOperation.DefaultSettings"/> under the same name.</summary>
/// <param name="Name">The property's name in the settings JSON.</param>
/// <param name="Summary">What it does.</param>
/// <param name="Measurement">What its default rests on, where that was measured (the plan's rule 4); null for a setting
/// with no default to defend, such as a rectangle.</param>
public sealed record OperationSetting(string Name, string Summary, string? Measurement = null)
{
    /// <summary>What a panel calls it, in plain words; null to read it off <see cref="Name"/> (<c>keepOvershoot</c> is "Keep overshoot").</summary>
    public string? Label { get; init; }

    /// <summary>A setting a person changes often: a panel shows it with the step; the rest are folded under More settings (the mockup's
    /// panel shows a step's few controls, not every option of its engine).</summary>
    public bool Everyday { get; init; }

    /// <summary>What a panel shows for a choice that is left out (a null in the JSON), such as "By the filter"; null for "Automatic".</summary>
    public string? LeftOut { get; init; }

    /// <summary>What a panel calls each value of a choice, by the name the JSON gives it; null to show that name.</summary>
    public ImmutableDictionary<string, string>? ValueNames { get; init; }
}

/// <summary>An image an operation takes besides the one its edit list holds: a linear fit's reference.</summary>
/// <param name="Name">What the input is, for a message and a listing.</param>
/// <param name="Summary">What it is used for.</param>
/// <param name="Optional">True for an input the operation runs without. Optional inputs come last, so an edit that
/// names fewer images leaves out the last ones.</param>
public sealed record OperationInputRole(string Name, string Summary, bool Optional = false);

/// <summary>A result an operation gives beyond its main one: the stars a star removal took out.</summary>
/// <param name="Name">What an image of a project names to start from it (<see cref="ProjectImage.Result"/>).</param>
/// <param name="Summary">What it is.</param>
/// <param name="Optional">True for a result the step gives only for some inputs (a luminance, where a stack through
/// an IR or L filter was among them). A step is whole in the store without it, and an image that starts from it has
/// nothing where the step left it out. Only a step with fixed inputs or any number of them has one; a run several
/// images share gives every result for every image.</param>
public sealed record OperationResultRole(string Name, string Summary, bool Optional = false);

/// <summary>
/// What an operation is, said once: the edit list, the step store, the command line shown under a step and a window's
/// panel all read this.
/// </summary>
/// <param name="Id">The name an edit refers to it by, and part of every step's key.</param>
/// <param name="Version">Part of every step's key. A change that gives other pixels for the same settings is a new
/// version, so an output of the old one is never taken for the new one's.</param>
/// <param name="Title">The name a person reads.</param>
/// <param name="Verb">The command-line verb whose routine this is.</param>
/// <param name="Output">How its output is kept.</param>
/// <param name="ExtraInputs">The images it takes after its edit list's own, in order.</param>
/// <param name="Settings">Its settings.</param>
public sealed record OperationDescription(
    string Id,
    int Version,
    string Title,
    string Verb,
    OperationOutputKind Output,
    ImmutableArray<OperationInputRole> ExtraInputs,
    ImmutableArray<OperationSetting> Settings)
{
    /// <summary>What the operation does, in one plain sentence a person reads in a step panel. No em-dash and no double
    /// hyphen. Every operation the catalog registers fills it (a test holds that).</summary>
    public string Summary { get; init; } = string.Empty;

    /// <summary>
    /// What has to be on a computer for this operation to run, as the end of the sentence "it needs ... on this computer"; empty where every
    /// computer runs it. Whether it IS there is <see cref="IOperation.ServedBy"/>'s to say: this is what a person is told where it is not.
    /// </summary>
    public string Needs { get; init; } = string.Empty;

    /// <summary>The results it gives beyond its main one, each kept in the store under a key of its own.</summary>
    public ImmutableArray<OperationResultRole> ExtraResults { get; init; } = [];

    /// <summary>
    /// True for an operation several images go through in ONE run, on one scale, each getting its own result
    /// (<see cref="IJointOperation"/>): a deblur, a denoise, a star removal. An edit of such an operation names the
    /// other images of its run, any number of them, and <see cref="ExtraInputs"/> is empty.
    /// </summary>
    public bool Joint { get; init; }

    /// <summary>
    /// True for an operation whose results are named by its run and not beforehand (<see cref="IRunNamedOperation"/>):
    /// a stack gives a master for each group its scan finds. The step keeps the list of them, each result is in the
    /// store under <see cref="StepKey.OfResult"/> of the step's key and its name, and an image of the project starts
    /// from one by that name. <see cref="ExtraResults"/> is then empty: nothing is known of them until the run.
    /// </summary>
    public bool NamedByRun { get; init; }

    /// <summary>
    /// True for an operation that takes any number of images after its edit list's own, as a SET: a colour master
    /// joined from every stack of a night. They are handed over sorted by key, the edit list's own among them, so the
    /// result does not depend on which list holds the edit nor on the order it names the others in, and two lists that
    /// hold the same edit over the same images share one result. <see cref="ExtraInputs"/> is then empty.
    /// </summary>
    public bool AnyNumber { get; init; }

    /// <summary>
    /// True for an operation that takes a set of frames (a folder) as its input, by its path, as the one that stacks a
    /// night will. Any other is refused a folder in words, by a status as by a run.
    /// </summary>
    public bool TakesFrameSet { get; init; }

    /// <summary>How the file its verb writes ends: an image, or, for a step that finds something out about a folder of frames, the finding
    /// itself. What a step's command line names its result with.</summary>
    public string FileEnding { get; init; } = ".fits";

    /// <summary>
    /// The settings, as JSON, a step of this operation starts with where a person adds one or a template writes one with none of its
    /// own; null for the defaults. For an operation whose defaults alone are refused (a crop's rectangle of no size), so a step added
    /// runs at once: Crop starts with the coverage scan.
    /// </summary>
    public string? NewStepSettings { get; init; }
}

/// <summary>Why an operation did not give a result: which of the verbs' exit codes it is.</summary>
public enum OperationFailure
{
    /// <summary>It gave its result.</summary>
    None,

    /// <summary>What it was handed cannot be worked on: a file that will not read, images on different grids, a
    /// rectangle outside the image.</summary>
    Input,

    /// <summary>It ran and failed.</summary>
    Failed,

    /// <summary>Nothing on this computer serves it: a backend that is not installed or not licensed.</summary>
    NotServed,
}

/// <summary>What an operation did: its result written, or a refusal in words.</summary>
/// <param name="Failure">Why there is no result, or <see cref="OperationFailure.None"/>.</param>
/// <param name="Message">Empty on success; on a refusal, what is wrong.</param>
public readonly record struct OperationOutcome(OperationFailure Failure, string Message)
{
    /// <summary>The result was written.</summary>
    public static OperationOutcome Done { get; } = new(OperationFailure.None, string.Empty);

    /// <summary>True when the result was written.</summary>
    public bool Succeeded => Failure is OperationFailure.None;

    /// <summary>The input cannot be worked on, for the reason given.</summary>
    public static OperationOutcome BadInput(string why) => new(OperationFailure.Input, why);

    /// <summary>The operation ran and failed, for the reason given.</summary>
    public static OperationOutcome Failed(string why) => new(OperationFailure.Failed, why);

    /// <summary>Nothing here serves the operation, for the reason given.</summary>
    public static OperationOutcome NotServed(string why) => new(OperationFailure.NotServed, why);
}

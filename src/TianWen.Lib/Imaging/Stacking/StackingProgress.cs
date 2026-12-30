using System;
using System.Collections.Immutable;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Per-group result yielded by <see cref="StackingPipeline.RunAsync"/>.
/// Streams as the pipeline finishes each light group so a CLI / TUI can
/// render results progressively. <see cref="SkipReason"/> is non-empty
/// when the group was scanned but not integrated (e.g. fewer than two
/// frames matched the reference).
/// </summary>
/// <param name="GroupSlug">The <see cref="LightGroupKey.Slug"/> for the
/// light group (e.g. <c>"Skull_Nebula_120s_g100_o25_-5C_RGGB"</c>).</param>
/// <param name="FramesAttempted">Light frames the group started with.</param>
/// <param name="FramesMatched">Light frames that registered cleanly
/// against the reference and contributed to the master.</param>
/// <param name="Result">Integration output (master + rejection map +
/// stats). Null when <see cref="SkipReason"/> is set.</param>
/// <param name="MasterFitsPath">Absolute path to <c>master_&lt;slug&gt;.fits</c>.
/// Null when skipped.</param>
/// <param name="PreviewPngPath">Absolute path to <c>master_&lt;slug&gt;.png</c>
/// (display-encoded preview with bg-neut + WB baked into the stretch).
/// Null when skipped.</param>
/// <param name="Elapsed">Wall clock for this group, from start of
/// reference-pick to end of post-processing.</param>
/// <param name="SkipReason">Empty when the group integrated; otherwise
/// a human-readable reason ("no reference frame", "fewer than 2 matched",
/// "no calibration master for shape").</param>
/// <param name="Stages">Per-stage wall time with Items AND Pixels
/// (<see cref="StageTimings"/>), so throughput is stored rather than
/// re-derived from log lines. On a skipped group it carries whatever
/// stages completed before the skip. Default (unset) when the group
/// never entered the per-group pipeline. NOTE: an ImmutableArray member
/// makes record equality reference-based for this field; consumers
/// compare fields, never whole GroupResults.</param>
/// <param name="CompositeFitsPath">Absolute path to <c>master_&lt;slug&gt;_composite.fits</c>, the
/// finished image of a comet run (star layer plus the body added back). Null for every other run,
/// and for a comet run whose star layer had to exclude the body rather than subtract it.</param>
public sealed record GroupResult(
    string GroupSlug,
    int FramesAttempted,
    int FramesMatched,
    IntegrationResult? Result,
    string? MasterFitsPath,
    string? PreviewPngPath,
    TimeSpan Elapsed,
    string SkipReason = "",
    SpccDiagnostics? Spcc = null,
    ImmutableArray<StageTimings.Stage> Stages = default,
    string? CompositeFitsPath = null)
{
    /// <summary>The integration strategy that made the master; null for a group skipped before one was picked.</summary>
    public IntegrationStrategyKind? Strategy { get; init; }

    /// <summary>Absolute path to <c>master_&lt;slug&gt;_stars.fits</c>, the star layer a comet run writes beside its
    /// comet-aligned master (the same frames registered on the stars, the body taken out); null where none was written.
    /// A workbench step names it a result of its own (#2489).</summary>
    public string? StarLayerFitsPath { get; init; }

    /// <summary>Where <see cref="Strategy"/> came from, in words a line can carry: <c>stated</c> (<c>--strategy</c>),
    /// <c>chosen for this computer</c>, or <c>chosen for the nominal computer</c>
    /// (<see cref="StackingOptions.NominalProbe"/>). Empty where there is no strategy.</summary>
    public string StrategyFrom { get; init; } = string.Empty;

    /// <summary>The group's masters that the run was to enhance (<see cref="StackingOptions.Enhance"/>) and could not, in the order they were written: each is whole as a stack. A comet's run writes three, its two layers
    /// and the composite of both.</summary>
    public ImmutableArray<NotEnhancedMaster> NotEnhanced { get; init; } = [];

    /// <summary>A grading run's answer (<see cref="StackingOptions.MeasureOnly"/>, #2649): every light of the group, what it measured and
    /// the verdict. Empty for a run that stacks.</summary>
    public ImmutableArray<MeasuredLight> Measured { get; init; } = [];

    /// <summary>The lines the quality gate drew over the group in a grading run; null where no gate ran.</summary>
    public ManifestGateLimits? GateLimits { get; init; }
}

/// <summary>
/// Coarse phase markers used by <see cref="StackingPipeline.RunAsync"/>
/// when reporting structured progress. Phase semantics:
/// <list type="bullet">
///   <item><c>Scanning</c>: walking <see cref="StackingOptions.DataRoot"/>
///     for FITS, no per-item progress.</item>
///   <item><c>BuildingMasters</c>: per-master-group cal build (bias/dark/flat).
///     <c>CompletedItems</c> = groups done, <c>TotalItems</c> = total.</item>
///   <item><c>Registering</c>: per-frame star detection + quad match.
///     <c>GroupSlug</c> set to the current light group.</item>
///   <item><c>Integrating</c>: the chosen strategy's pass over the matched
///     frames. <c>IntegrationProgress</c> carries the strategy's own
///     per-frame / per-strip tick when available.</item>
///   <item><c>PostProcessing</c>: bg-neut, plate-solve, SPCC WB, FITS +
///     preview write. No per-item progress.</item>
/// </list>
/// </summary>
public enum StackingPhase
{
    Scanning,
    BuildingMasters,
    Registering,
    Integrating,
    PostProcessing,

    /// <summary>
    /// The pass that loads, calibrates and finds the stars of each light, before any is registered. Last in the enum so the numbers
    /// of the others stay; in the order of the run it sits between <see cref="BuildingMasters"/> and <see cref="Registering"/>.
    /// </summary>
    Measuring,
}

/// <summary>
/// Structured progress tick. Stages with no item-level progress leave
/// <see cref="TotalItems"/> = 0 and report only the phase + group slug.
/// </summary>
/// <param name="Phase">Coarse stage marker -- see <see cref="StackingPhase"/>.</param>
/// <param name="GroupSlug">Light group currently being processed.
/// Empty for cross-group phases (<c>Scanning</c>, <c>BuildingMasters</c>).</param>
/// <param name="CompletedItems">Items finished at this tick.</param>
/// <param name="TotalItems">Total items in this phase (0 if not item-paced).</param>
/// <param name="Integration">Strategy's own structured progress, forwarded
/// when the pipeline is inside <see cref="StackingPhase.Integrating"/>.
/// Null for other phases.</param>
/// <param name="Scan">One-shot scan summary, set on the SECOND
/// <see cref="StackingPhase.Scanning"/> tick (after the DataRoot walk
/// completes). Null on the initial "scanning..." tick and every other phase.</param>
public sealed record StackingProgress(
    StackingPhase Phase,
    string GroupSlug,
    int CompletedItems,
    int TotalItems,
    IntegrationProgress? Integration = null,
    ScanSummary? Scan = null)
{
    /// <summary>
    /// What this tick did to one item, in words ("Light_0042.fits: registered, 412 stars, shift +3.2 -1.4 px, rotation 0.02 deg"); empty
    /// on a tick that only counts. An init property and not a positional parameter, which would be a binary break.
    /// </summary>
    public string Item { get; init; } = string.Empty;

    /// <summary>
    /// What the counted items are when they are not the phase's own ("strip" while a calibration master's frames are combined,
    /// after its frames, the phase's own items, were read); empty for the phase's own.
    /// </summary>
    public string Unit { get; init; } = string.Empty;

    /// <summary>
    /// Where this group starts in the run, as a share of the lights of every group the run makes, told on the group's first tick (the
    /// start of its measure pass) and meant for every later tick of the same group: a bar over the whole run weighs each group by its
    /// lights, so it goes on moving through the groups after the first. 0 on every other tick.
    /// </summary>
    public double RunShareFrom { get; init; }

    /// <summary>This group's share of the run's lights, told with <see cref="RunShareFrom"/>; 0 on every tick that tells none.</summary>
    public double RunShareSpan { get; init; }
}

/// <summary>
/// One-shot scan summary, reported once via <see cref="StackingPhase.Scanning"/>
/// after <see cref="StackingOptions.DataRoot"/> is fully walked. Lets a CLI / TUI
/// surface what the scan DROPPED -- silently re-ingesting a TianWen product (a
/// stale master, or a sharpen / enhance output that inherited the master's
/// <c>SWCREATE</c>) as a fresh light is a footgun, and a silent skip reads as
/// "there was nothing there to skip". Reported in addition to the initial bare
/// "scanning..." tick, not instead of it.
/// </summary>
/// <param name="FramesScanned">FITS kept after filtering, across ALL frame types
/// (lights + calibration + any integrations kept via IncludeIntegrations).</param>
/// <param name="ProductsSkipped">TianWen products dropped: STACK_N masters plus
/// SWCREATE-stamped derived outputs (sharpen / enhance). Zero unless such files
/// sat alongside the inputs; always 0 when IncludeIntegrations is set.</param>
/// <param name="RejectionMapsSkipped">Map sidecars dropped: rejection, coverage, bad pixel, saturation and standard error maps.</param>
/// <param name="ProductsKept">TianWen products kept as input under
/// IncludeIntegrations (two-stage mosaic re-stacking).</param>
public sealed record ScanSummary(
    int FramesScanned,
    int ProductsSkipped,
    int RejectionMapsSkipped,
    int ProductsKept)
{
    /// <summary>Frames named <c>MAYBE_CLOUD_</c> (#1977) left out of the scan; 0 when they were included.
    /// An init property, not a positional parameter: a defaulted one would be a binary break.</summary>
    public int SuspectedCloudSkipped { get; init; }

    /// <summary>Frames that state no kind and were taken for what their folder's name says (<see cref="FrameInfo.KindFolder"/>).</summary>
    public int KindsFromFolders { get; init; }

    /// <summary>Finished calibration masters of another program found beside the frames (<see cref="FrameInfo.IsMaster"/>); not among <see cref="FramesScanned"/>.</summary>
    public int FinishedMasters { get; init; }
}

/// <summary>A master that a run wrote and could not enhance.</summary>
/// <param name="MasterFitsPath">The master, which can still be enhanced by itself.</param>
/// <param name="Why">What went wrong, in the words of what failed.</param>
public readonly record struct NotEnhancedMaster(string MasterFitsPath, string Why);

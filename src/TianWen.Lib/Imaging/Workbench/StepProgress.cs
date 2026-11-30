using System;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>How much a step's log says. The level is a property of the log, not of the run: every line is kept with its level.</summary>
public enum StepLogLevel
{
    /// <summary>One line a stage: its start and its end, with the counts and the time.</summary>
    Normal,

    /// <summary>The stage lines, and one line an item as well: a frame calibrated, registered, stacked, a strip integrated.</summary>
    Detailed,
}

/// <summary>
/// Where a running step stands, in words and counts, beside the one fraction of <see cref="IProgress{T}"/> of double. Lib owns
/// the words (<see cref="StackProgressWords"/>); a screen only draws them.
/// </summary>
/// <param name="Phase">What the step is doing, in words ("registering lights").</param>
/// <param name="Group">What it is doing it to ("10P/Tempel 2 (60 s)"); empty when the stage is of the whole.</param>
/// <param name="Done">Items finished in this phase.</param>
/// <param name="Total">Items in this phase; 0 when the phase is not counted.</param>
/// <param name="Unit">What an item is when the count needs it ("strip": "integrating, strip 7 of 24"); empty for none.</param>
public sealed record StepProgress(string Phase, string Group, int Done, int Total, string Unit = "")
{
    /// <summary>The phase and its count as a person reads it: "registering lights, 42 of 135", "integrating, strip 7 of 24".</summary>
    public string Words
        => Total <= 0 ? Phase
            : string.IsNullOrEmpty(Unit) ? $"{Phase}, {Done} of {Total}"
            : $"{Phase}, {Unit} {Done} of {Total}";
}

/// <summary>
/// What a step may tell besides its fraction: where it stands, and lines of its log with their level. The runner's progress
/// object implements it, and an operation that has more to say than a fraction asks for it with <c>progress as IStepReports</c>.
/// Calls come from many threads and never block.
/// </summary>
public interface IStepReports
{
    /// <summary>Where the step stands now.</summary>
    void Detail(StepProgress progress);

    /// <summary>One line of the step's log, at the level that shows it.</summary>
    void Line(StepLogLevel level, string text);
}

/// <summary>The words of the stack's phases, worded once for the strip, the log and the verb.</summary>
public static class StackProgressWords
{
    /// <summary>Where the pipeline stands at a tick; null for a tick that does not move the strip.</summary>
    public static StepProgress? Of(StackingProgress tick)
    {
        ArgumentNullException.ThrowIfNull(tick);
        return tick.Phase switch
        {
            StackingPhase.Scanning => new StepProgress("scanning the folder", string.Empty, 0, 0),
            StackingPhase.BuildingMasters => new StepProgress("building the calibration masters", tick.GroupSlug, tick.CompletedItems, tick.TotalItems,
                tick.TotalItems <= 0 ? string.Empty : tick.Unit.Length > 0 ? tick.Unit : "frame"),
            StackingPhase.Measuring => new StepProgress("calibrating lights and finding stars", tick.GroupSlug, tick.CompletedItems, tick.TotalItems),
            StackingPhase.Registering => new StepProgress("registering lights", tick.GroupSlug, tick.CompletedItems, tick.TotalItems),
            StackingPhase.Integrating when tick.Integration is { } integration => IntegrationOf(tick.GroupSlug, integration),
            StackingPhase.Integrating => new StepProgress("integrating", tick.GroupSlug, 0, 0),
            StackingPhase.PostProcessing => new StepProgress("writing the master", tick.GroupSlug, 0, 0),
            _ => null,
        };
    }

    private static StepProgress IntegrationOf(string group, IntegrationProgress integration)
        => integration.Phase switch
        {
            IntegrationPhase.LoadingFrames => new StepProgress("integrating, loading frames", group, integration.CompletedItems, integration.TotalItems),
            IntegrationPhase.Warping => new StepProgress("integrating, warping", group, integration.CompletedItems, integration.TotalItems),
            IntegrationPhase.Normalizing => new StepProgress("integrating, measuring frame levels", group, integration.CompletedItems, integration.TotalItems),
            IntegrationPhase.Finalizing => new StepProgress("finishing the master", group, 0, 0),
            _ => new StepProgress("integrating", group, integration.CompletedItems, integration.TotalItems, "strip"),
        };

    /// <summary>The line that opens a phase (Normal level), with its count where it has one.</summary>
    public static string StartLine(StackingPhase phase, string group, int total)
    {
        var of = string.IsNullOrEmpty(group) ? string.Empty : $" of {group}";
        return phase switch
        {
            StackingPhase.Scanning => "Scanning the folder",
            StackingPhase.BuildingMasters => "Building the calibration masters",
            StackingPhase.Measuring => $"Calibrating lights and finding stars{of}: {total} frames",
            StackingPhase.Registering => $"Registering lights{of}: {total} frames",
            StackingPhase.Integrating => $"Integrating{of}",
            StackingPhase.PostProcessing => $"Writing the master{of}",
            _ => phase.ToString(),
        };
    }

    /// <summary>The line that closes a phase (Normal level): what it did and how long it took.</summary>
    public static string EndLine(StackingPhase phase, string group, int done, int total, TimeSpan elapsed)
    {
        var of = string.IsNullOrEmpty(group) ? string.Empty : $" of {group}";
        var took = $"{elapsed.TotalSeconds:0.#} s";
        return phase switch
        {
            StackingPhase.Scanning => $"Scanned the folder in {took}",
            StackingPhase.BuildingMasters => $"Built the calibration masters in {took}",
            StackingPhase.Measuring => $"Calibrated lights and found stars{of}: {done} of {total} in {took}",
            StackingPhase.Registering => $"Registered lights{of}: {done} of {total} in {took}",
            StackingPhase.Integrating => $"Integrated{of} in {took}",
            StackingPhase.PostProcessing => $"Wrote the master{of} in {took}",
            _ => $"{phase} ended in {took}",
        };
    }

    /// <summary>
    /// The item line of a tick (Detailed level, the verb's <c>--verbose</c>): what the item did, as the pipeline worded it, or
    /// for a strip of the combine "Strip 7 of 24 integrated"; empty for a tick that is no item.
    /// </summary>
    public static string ItemLine(StackingProgress tick)
    {
        ArgumentNullException.ThrowIfNull(tick);
        return tick switch
        {
            { Item.Length: > 0 } => tick.Item,
            { Phase: StackingPhase.Integrating, Integration: { Phase: IntegrationPhase.Integrating, TotalItems: > 0 } strip }
                => $"Strip {strip.CompletedItems} of {strip.TotalItems} integrated",
            _ => string.Empty,
        };
    }
}

using System;
using System.Collections.Generic;
using System.Linq;

namespace TianWen.UI.Abstractions;

/// <summary>
/// The words the Workbench says a step's state in, in one place: the tree's legend, a row's hover, the step panel's state line and the
/// results it gives. The owner dropped "made" from them on 2026-11-30, so a step is up to date, stale, not run yet, running or refused.
/// </summary>
public static class StepWording
{
    /// <summary>A step whose result is on disk and still valid.</summary>
    public const string UpToDate = "up to date";

    /// <summary>A step whose settings, or a step before it, changed since it last ran.</summary>
    public const string Stale = "stale";

    /// <summary>A step that has no result yet.</summary>
    public const string NotRunYet = "not run yet";

    /// <summary>A step a run is working on now.</summary>
    public const string Running = "running";

    /// <summary>A step the runner will not run.</summary>
    public const string Refused = "refused";

    /// <summary>A step that keeps no file (a crop): what it gives is worked out from its input when the step after it asks.</summary>
    public const string MadeWhenNeeded = "made when needed";

    /// <summary>A step switched off: the steps after it take its input.</summary>
    public const string Off = "off";

    /// <summary>The mark of a step that keeps no file.</summary>
    public const string MadeWhenNeededMark = "∘";

    /// <summary>The mark of a step switched off.</summary>
    public const string OffMark = "–";

    /// <summary>The panel's state line for a step that is up to date.</summary>
    public const string UpToDateLine = "Up to date";

    /// <summary>The panel's state line for a step that has not run.</summary>
    public const string NotRunYetLine = "Not run yet";

    /// <summary>The panel's state line for a step a run is working on.</summary>
    public const string RunningLine = "Running";

    /// <summary>The mark of a step a run is working on.</summary>
    public const string RunningMark = "◐";

    /// <summary>The tree's legend, one entry a mark, in the order the mockup draws them.</summary>
    public static readonly string[] Legend =
    [
        $"✓ {UpToDate} · ",
        $"↻ {Stale} · ",
        $"○ {NotRunYet} · ",
        $"{RunningMark} {Running} · ",
        $"⚠ {Refused} · ",
        "▶ runs every step up to it",
    ];

    /// <summary>
    /// The legend for a tree showing these marks: the mockup's five and ▶ always, and the marks of a step that keeps no file and of a
    /// step switched off only where the tree shows one, so no mark on screen goes unexplained and none is explained that is not there. A mark the tree
    /// shows comes first, so where the one-line legend is cut the entries for the marks only some trees show are the last to go (a mark that is
    /// always there, like stale or refused, may then be explained on hover only).
    /// </summary>
    public static string[] LegendFor(IEnumerable<string> marks)
    {
        var shown = marks.ToHashSet(StringComparer.Ordinal);
        var extra = new List<string>(2);
        if (shown.Contains(MadeWhenNeededMark))
        {
            extra.Add($"{MadeWhenNeededMark} {MadeWhenNeeded} · ");
        }

        if (shown.Contains(OffMark))
        {
            extra.Add($"{OffMark} {Off} · ");
        }

        return extra.Count == 0 ? Legend : [.. extra, .. Legend];
    }

    /// <summary>The run bar's count of the project's steps that are up to date: "9 of 13 up to date".</summary>
    public static string Count(int upToDate, int total) => $"{upToDate} of {total} {UpToDate}";
}

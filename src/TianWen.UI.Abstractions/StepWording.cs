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

    /// <summary>The run bar's count of the project's steps that are up to date: "9 of 13 up to date".</summary>
    public static string Count(int upToDate, int total) => $"{upToDate} of {total} {UpToDate}";
}

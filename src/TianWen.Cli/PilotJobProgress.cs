using System;
using System.Globalization;
using System.Threading;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.Cli;

/// <summary>
/// The report lines a long job hands to pilot ("pilot: progress 42/135 frames: group: phase", "pilot: state group: phase"),
/// worded once here for <c>tianwen stack</c>. The grammar is pilot's (ReportedProgress in
/// src/Pilot.Node/Flights/JobProgressReaders.cs, SharpAstro/pilot#262); the training scripts word the same lines in
/// training/denoise/pilot_progress.py and pilot-progress.ps1. Ticks come from several pipeline threads at once, so the
/// throttle keeps its last said key in one field moved by compare-and-swap, with no lock.
/// </summary>
internal sealed class PilotJobProgress
{
    // The key of the last line said: a hash of phase and group in the high bits, the whole percent of the phase (0..100) in the low
    // byte, or -1 before the first line.
    private long _lastKey = -1;

    /// <summary>The line for a tick, or null when the tick is not worth one (same phase and group, same whole percent).</summary>
    public string? LineFor(StepProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var percent = progress.Total > 0 ? (int)(100L * Math.Clamp(progress.Done, 0, progress.Total) / progress.Total) : 0;
        var key = ((long)HashCode.Combine(progress.Phase, progress.Group) << 8) | (uint)percent;
        // The new value is built before the call. A thread that loses the swap rereads and tries again, giving up only when
        // the key is already the one said, so the newest tick (a phase's last line included) is never dropped to a racing one.
        var said = Volatile.Read(ref _lastKey);
        while (said != key)
        {
            var seen = Interlocked.CompareExchange(ref _lastKey, key, said);
            if (seen == said)
            {
                return Words(progress);
            }

            said = seen;
        }

        return null;
    }

    /// <summary>The line for a tick, with no throttle.</summary>
    public static string Words(StepProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var group = OneLine(progress.Group);
        var phase = OneLine(progress.Phase);
        var state = group.Length > 0 ? $"{group}: {phase}" : phase;
        if (progress.Total <= 0)
        {
            return $"pilot: state {state}";
        }

        var unit = progress.Unit.Length == 0 ? "frames" : Plural(progress.Unit);
        var done = Math.Clamp(progress.Done, 0, progress.Total);
        return string.Create(CultureInfo.InvariantCulture, $"pilot: progress {done}/{progress.Total} {unit}: {state}");
    }

    private static string Plural(string unit) => unit.EndsWith('s') ? unit : unit + "s";

    private static string OneLine(string text)
        => string.Join(' ', text.Split(['\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
}

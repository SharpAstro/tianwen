using System;
using System.Globalization;
using System.Threading;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// The one source of the RAM the stacker plans against: the budget a caller stated, else what the GC reports now.
/// </summary>
/// <remarks>
/// A budget is a PLAN the stacker keeps to (strip sizes, frame-cache cap, strategy pick), not a cap the process is held
/// to. It never changes a pixel, so it is never part of a step's key. <see cref="Current"/> is the budget of the run in
/// scope (<see cref="Scope"/>), so the strategies deep in a run read the stated figure without a parameter on each.
/// </remarks>
public readonly record struct MemoryBudget(long? StatedBytes = null)
{
    private static readonly AsyncLocal<long?> s_current = new();

    /// <summary>No stated budget: plan against the GC's view of this computer.</summary>
    public static MemoryBudget Unstated => default;

    /// <summary>The budget of the run in scope, else <see cref="Unstated"/>.</summary>
    public static MemoryBudget Current => new(s_current.Value);

    /// <summary>Puts <paramref name="budget"/> in scope for this async flow until the result is disposed.</summary>
    public static IDisposable Scope(MemoryBudget budget)
    {
        var previous = s_current.Value;
        s_current.Value = budget.StatedBytes;
        return new Restore(previous);
    }

    /// <summary>RAM the process may grow into: the stated budget, else the GC's total available memory.</summary>
    public long TotalBytes => StatedBytes is { } s ? Math.Max(0, s) : GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

    /// <summary>RAM free to plan into now: the stated budget, else the GC's total less the memory load.</summary>
    public long FreeBytes
    {
        get
        {
            if (StatedBytes is { } s) return Math.Max(0, s);
            var info = GC.GetGCMemoryInfo();
            return Math.Max(0, info.TotalAvailableMemoryBytes - info.MemoryLoadBytes);
        }
    }

    /// <summary>
    /// <see cref="FreeBytes"/> for a plan that would take <paramref name="wanted"/>. What this program let go of since the last collection counts as used until the next one, so where there seems to be too
    /// little, it is given back first (<see cref="ManagedHeap.GiveBack"/>). A stated budget is an answer by itself.
    /// </summary>
    public long FreeFor(long wanted)
    {
        var free = FreeBytes;
        if (StatedBytes is not null || free >= wanted)
        {
            return free;
        }
        ManagedHeap.GiveBack();
        return FreeBytes;
    }

    /// <summary>Parses bytes (<c>1073741824</c>) or a size with a unit (<c>512MiB</c>, <c>8GiB</c>, <c>8GB</c>, <c>1.5g</c>).</summary>
    public static bool TryParse(string? text, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();
        var i = t.Length;
        while (i > 0 && char.IsLetter(t[i - 1])) i--;
        var number = t[..i].Trim();
        var unit = t[i..].ToLowerInvariant();
        long mult = unit switch
        {
            "" or "b" => 1L,
            "k" or "kb" or "kib" => 1L << 10,
            "m" or "mb" or "mib" => 1L << 20,
            "g" or "gb" or "gib" => 1L << 30,
            "t" or "tb" or "tib" => 1L << 40,
            _ => 0L,
        };
        if (mult == 0
            || !double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            || value <= 0 || double.IsInfinity(value))
        {
            return false;
        }
        var total = value * mult;
        if (total >= long.MaxValue) return false;
        bytes = (long)total;
        return true;
    }

    private sealed class Restore(long? previous) : IDisposable
    {
        public void Dispose() => s_current.Value = previous;
    }
}

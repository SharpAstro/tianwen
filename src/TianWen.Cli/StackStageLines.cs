using System.Threading;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.Cli;

/// <summary>
/// What <c>tianwen stack</c> says of a pass over the frames: a line where it starts and one where it ends, or one for each frame where <c>--verbose</c> asks for it. The words are
/// <see cref="StackProgressWords"/>'s, which the processing app shows too.
/// </summary>
/// <remarks>
/// Once the lights are registered each of them is looked at again (its grade, its sky, its colours), and every such look ticks with the count as full as the pass left it. So a line is said only where it
/// differs from the last: a stack of 243 photos said the end of the registering 243 times. And a tick of the masters that has no count says no more than that they are being built, which is said once. Ticks
/// may come from several threads at once.
/// </remarks>
internal sealed class StackStageLines(bool verbose)
{
    private string _last = "";
    private int _saidThatMastersAreBuilt;

    /// <summary>The line for a tick; null where it belongs to no such pass, falls inside of one, or would say what the last line said.</summary>
    public string? LineFor(StackingProgress tick)
    {
        if (tick is { Phase: StackingPhase.BuildingMasters, TotalItems: <= 0 })
        {
            return Interlocked.Exchange(ref _saidThatMastersAreBuilt, 1) == 0 ? $"[stack] {StackProgressWords.StartLine(tick.Phase, tick.GroupSlug, 0)}..." : null;
        }
        if (tick.Phase is not (StackingPhase.BuildingMasters or StackingPhase.Measuring or StackingPhase.Registering)
            || tick.TotalItems <= 0
            || !(verbose || tick.CompletedItems is 0 || tick.CompletedItems == tick.TotalItems)
            || StackProgressWords.Of(tick) is not { } words)
        {
            return null;
        }

        var line = $"[stack] {(tick.GroupSlug.Length > 0 ? tick.GroupSlug + ": " : string.Empty)}{words.Words}";
        return Interlocked.Exchange(ref _last, line) == line ? null : line;
    }
}

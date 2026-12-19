using System;
using DIR.Lib;

namespace TianWen.UI.Abstractions;

/// <summary>
/// What is tianwen's own in deciding the GUI's frames (#2130, #2838). The generic part of it, the stated-rectangle
/// narrowing, the cost-paced time-driven interval, the clock's tick, the caret and the idle wait, is the event loop's
/// frame schedule (<c>SdlVulkan.Renderer</c>'s <c>FrameSchedule</c>, 9.2), which the GUI tells its causes to. What stays here
/// names tianwen's own tabs and flags, and is pure: no clock but the timestamps it is handed, no window, no renderer.
/// <list type="bullet">
/// <item><b>Whether a frame must be drawn full</b> whatever the loop's causes say (<see cref="MustBeFull"/>): a tab whose
/// pipeline has not been looked at narrowed (<see cref="GuiTimeCadence.MayNarrow"/>), a redraw flag set since the check, a
/// closing window.</item>
/// <item><b>The tick's rectangle</b> a tab allows (<see cref="TickRect"/>): the clock's where the tab may be narrowed, none
/// elsewhere, so the loop draws that tick full.</item>
/// <item><b>The settling frame</b> (<see cref="EndFrame"/>): a second after a full frame whose own draw raised a redraw
/// flag that the host's clear then dropped, one frame that draws what the raise asked for. It never follows the settling
/// frame itself (what that clear drops buys no other), and any other full frame cancels it, since that frame draws what
/// the raise asked for. It used to follow EVERY caused frame, because a plain flag's clear also took what another thread
/// had raised while the frame was drawn: on an idle atlas that was every second full frame (2026-11-25). A
/// <see cref="RedrawFlag"/> keeps such a raise.</item>
/// </list>
/// </summary>
public sealed class GuiFrameScheduler(long ticksPerSecond)
{
    // The due time of the one settling frame, in the host's timestamps; 0 for none.
    private long _settlingFrameDue;

    /// <summary>How long after a full frame that dropped a raise the settling frame is due.</summary>
    public static readonly TimeSpan SettlingDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Frames on a tab that may be narrowed that found a redraw flag set when they began (whether the check had seen it or
    /// a writer set it since): for a log line, never for a decision.
    /// </summary>
    public int FlaggedFrames { get; private set; }

    /// <summary>The settling frames drawn: for a log line, never for a decision.</summary>
    public int SettlingFrames { get; private set; }

    /// <summary>Takes <see cref="FlaggedFrames"/> and <see cref="SettlingFrames"/> and starts them over.</summary>
    public (int Flagged, int Settling) TakeCounts()
    {
        var counts = (FlaggedFrames, SettlingFrames);
        FlaggedFrames = 0;
        SettlingFrames = 0;
        return counts;
    }

    /// <summary>
    /// Asked as a frame is committed to: whether it must be drawn in full for tianwen's own reasons, which the host then
    /// marks (<c>MarkFullFrameDamage</c>) after the loop set the frame's damage. False leaves the frame to the loop's causes.
    /// </summary>
    /// <param name="flagged">Whether a redraw flag is set NOW. Peeked, never consumed: a writer may have set one since the
    /// check, and a narrowed frame takes no part in the flags' life, so one that is set makes this frame a full one.</param>
    /// <param name="shuttingDown">The window is closing: its frames are full.</param>
    /// <param name="tab">The tab on show.</param>
    public bool BeginFrame(bool flagged, bool shuttingDown, GuiTab tab)
    {
        if (!MustBeFull(flagged, shuttingDown, tab))
        {
            return false;
        }

        if (flagged && !shuttingDown && GuiTimeCadence.MayNarrow(tab))
        {
            FlaggedFrames++;
        }

        return true;
    }

    /// <summary>Whether a frame must be drawn full for tianwen's own reasons (see <see cref="BeginFrame"/>).</summary>
    public static bool MustBeFull(bool flagged, bool shuttingDown, GuiTab tab)
        => shuttingDown || flagged || !GuiTimeCadence.MayNarrow(tab);

    /// <summary>
    /// What the clock's tick repaints on this tab, for the loop's tick rectangle: where the last paint drew the clock when
    /// the tab may be narrowed, else null, which makes the tick's frame a full one.
    /// </summary>
    /// <param name="tab">The tab on show.</param>
    /// <param name="clockRect">Where the last frame painted the clock, or null when it painted none.</param>
    public static RectF32? TickRect(GuiTab tab, RectF32? clockRect)
        => GuiTimeCadence.MayNarrow(tab) && clockRect is { Width: > 0f, Height: > 0f } ? clockRect : null;

    /// <summary>
    /// Asked once a frame has been drawn and its flags cleared: what the settling frame is now. True when the host must
    /// tell the loop (<c>SetTimeDrivenDueIn</c>) <paramref name="dueIn"/>: <see cref="SettlingDelay"/> to ask the settling
    /// frame, null to cancel one a full frame made needless. False leaves the loop as it is.
    /// </summary>
    /// <param name="now">The host's clock timestamp.</param>
    /// <param name="fullFrame">The renderer repainted the whole window (asked of what it DID, never of what was meant:
    /// a swapchain image that missed a full frame is repainted whole whatever damage was declared).</param>
    /// <param name="raiseDropped">The host's clear after this frame dropped a redraw flag that the frame's own draw had
    /// raised (<see cref="RedrawFlag.ClearAfterFrame"/>): nothing will draw what it asked for unless a settling frame does.</param>
    /// <param name="dueIn">What to tell the loop when this returns true.</param>
    public bool EndFrame(long now, bool fullFrame, bool raiseDropped, out TimeSpan? dueIn)
    {
        dueIn = null;
        if (!fullFrame)
        {
            // A narrowed frame drew nothing a flag asked for, and a raise it dropped is none.
            return false;
        }

        // The loop spends the due time on the full frame that reaches it: a full frame at or after it is the settling
        // frame, and what its own clear dropped buys no other.
        var wasSettling = _settlingFrameDue != 0 && now >= _settlingFrameDue;
        var hadPending = _settlingFrameDue != 0;
        _settlingFrameDue = 0;
        if (wasSettling)
        {
            SettlingFrames++;
        }

        if (raiseDropped && !wasSettling)
        {
            _settlingFrameDue = now + (long)(SettlingDelay.TotalSeconds * ticksPerSecond);
            dueIn = SettlingDelay;
            return true;
        }

        // Any other full frame drew what the dropped raise asked for.
        return hadPending && !wasSettling;
    }
}

/// <summary>
/// A tab that can say what a pointer move it took changed on screen: a chart whose crosshair follows the pointer. The frame
/// the move asks for then repaints that rectangle alone (the host states it to the loop, <c>RequestRedraw(RectF32)</c>),
/// where a tab that only answers "handled" gets the whole window.
/// </summary>
public interface IPointerMoveChange
{
    /// <summary>
    /// The extent, in the surface's pixels, of everything the moves taken since the last call changed, or null when the
    /// tab cannot say (it must then be repainted in full). The WHOLE extent: what the pointer left as well as what it
    /// reached, since the frame keeps every pixel outside it.
    /// </summary>
    RectF32? TakePointerMoveChanged();

    /// <summary>
    /// Brings what the tab shows for the pointer up to date with where the pointer is NOW, before a frame is decided:
    /// asked by the host from its redraw check, ahead of <see cref="TakePointerMoveChanged"/>. For a tab that does not
    /// answer every move as it arrives (the atlas resolves the object under the pointer at a bounded rate) this is where
    /// the moves it passed over are caught up, so a frame shows the pointer as of that frame and the last move of a
    /// gesture is never left unanswered. Nothing to do for a tab that answers each move in full.
    /// </summary>
    void SettlePointer()
    {
    }
}

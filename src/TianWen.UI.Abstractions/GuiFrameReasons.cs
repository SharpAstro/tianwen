using System;
using System.Collections.Generic;
using DIR.Lib;

namespace TianWen.UI.Abstractions;

/// <summary>
/// Why the GUI's next frame is owed, kept between the redraw check that asks for it and the frame that draws it, so the
/// frame can say what it must repaint (#2130).
/// <para>
/// The GUI used to repaint its whole window once a second so the top bar's clock ticks, on every tab. On a software
/// renderer that one frame a second was the app's whole idle cost (llvmpipe: about 100 ms of CPU a frame at 5 megapixels;
/// a Raspberry Pi 3B sat at 15 to 20 % of its four cores with no profile loaded). The same tick was also, unsaid, what made
/// every other time-driven thing on screen move, and what repainted a change the redraw flags had lost. Those are three
/// separate things now: the clock (<see cref="ClockTick"/>, which repaints the clock alone), the time-driven content of the
/// tab on show (<see cref="GuiTimeCadence"/>, a full frame at the tab's own interval), and a change (a redraw flag, a full
/// frame at once).
/// </para>
/// <para>
/// <b>Safe by construction, as the viewer's damage is</b> (<c>ImageRendererBase.Damage.cs</c>): a frame is repainted in
/// FULL unless the clock is positively its only cause. Every other cause, an unknown one included, calls
/// <see cref="Full"/>; narrowing wrongly is the one failure that shows (stale pixels), and failing to narrow only costs
/// what it always cost.
/// </para>
/// <para>
/// <b>A clock frame PEEKS at the redraw flags and consumes none.</b> The flags keep the life they always had: set by
/// whoever changed something, cleared by the host after the full frame that drew it (which is why a tab may set its own
/// flag while it paints without asking for a frame per frame, and why <c>SkyMapState.NeedsContinuousFrames</c> exists).
/// Clearing them BEFORE the frame instead was tried and made the atlas draw at the display's rate while idle.
/// </para>
/// </summary>
public sealed class GuiFrameReasons
{
    // A window's first frame has no previous frame to keep.
    private bool _full = true;
    private bool _clock;
    private readonly List<RectF32> _narrowed = [];

    /// <summary>Something asked for the pending frame that cannot say what it changed, or nobody can say what did.</summary>
    public void Full() => _full = true;

    /// <summary>
    /// A painted control moves with the motion clock (<c>WindowUiSettings.IsMoving</c>: a spinner, a sliding switch knob).
    /// It can be anywhere in the window, so the frame is full.
    /// </summary>
    public void Moving() => _full = true;

    /// <summary>The clock's second turned over: the clock's own rectangle, which the frame's host knows.</summary>
    public void ClockTick() => _clock = true;

    /// <summary>
    /// A cause that knows the whole extent of what it changed, in the surface's pixels: a chart's crosshair moving under
    /// the pointer. Call ONLY where that extent is known; an empty rectangle is no change and is dropped.
    /// </summary>
    public void Narrow(RectF32 changed)
    {
        if (changed.Width > 0f && changed.Height > 0f)
        {
            _narrowed.Add(changed);
        }
    }

    /// <summary>
    /// Takes the verdict for the frame about to be drawn and starts over for the next. True when every cause since the last
    /// frame said what it changed: <paramref name="clock"/> then says whether the clock's rectangle is one of them, and the
    /// rest are added to <paramref name="into"/>. False when the frame must be repainted in full, which is also the answer
    /// for a frame with no stated cause at all.
    /// </summary>
    public bool TryTakeNarrow(List<RectF32> into, out bool clock)
    {
        var narrow = !_full && (_clock || _narrowed.Count > 0);
        clock = narrow && _clock;
        if (narrow)
        {
            into.AddRange(_narrowed);
        }

        _full = false;
        _clock = false;
        _narrowed.Clear();
        return narrow;
    }

    /// <summary>
    /// Takes the verdict for the frame about to be drawn and starts over for the next: true when the clock's tick is the
    /// frame's only cause, so its rectangle alone may be repainted.
    /// </summary>
    public bool TakeIsClockOnly()
    {
        var clockOnly = _clock && !_full && _narrowed.Count == 0;
        _full = false;
        _clock = false;
        _narrowed.Clear();
        return clockOnly;
    }
}

/// <summary>
/// How often the GUI needs a frame for no reason but the passage of time, by what is on show (#2130). A change (input, a
/// poll that read a new value, a notification) asks for its own frame through a redraw flag and is not this; the clock is
/// not this either (<see cref="GuiFrameReasons.ClockTick"/>). What is left is content that is a function of "now":
/// <list type="bullet">
/// <item>a run's progress bars and countdowns, and a preview capture's: half a second;</item>
/// <item>the sky as it drifts: the time it takes to move a pixel on screen (<see cref="SkyDrift"/>), which is a
/// second only in a field of a couple of degrees and a good part of a minute in the atlas's opening view;</item>
/// <item>the ETA of a slew in flight: a second;</item>
/// <item>the Live Session's timeline marker: half a minute;</item>
/// <item>everything read to the minute (the top bar's night label and verdict, the planner's "now" line, the session's
/// remaining windows, the Home board's "last seen", a quiet rig's "not answering" age): a minute.</item>
/// </list>
/// A new piece of time-driven content states its interval HERE, never by leaning on the clock's tick.
/// </summary>
public static class GuiTimeCadence
{
    /// <summary>A run's progress, and a preview capture's.</summary>
    public static readonly TimeSpan Progress = TimeSpan.FromMilliseconds(500);

    /// <summary>The live sky, and a slew's ETA.</summary>
    public static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    /// <summary>The Live Session's timeline marker.</summary>
    public static readonly TimeSpan Timeline = TimeSpan.FromSeconds(30);

    /// <summary>Everything read to the minute.</summary>
    public static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    /// <summary>How fast the sky turns at its fastest (the celestial equator), in arcseconds per second of time.</summary>
    public const double SkyArcsecPerSecond = 15.041;

    /// <summary>
    /// How far the sky may drift on screen, in pixels, before the atlas owes a frame for it. One pixel: the sky has to
    /// move, and no sooner than it can be seen to (the owner, 2026-11-25: everything that needs updating should update
    /// eventually, but not excessively so). It was half a pixel, a step an anti-aliased star field cannot show, at twice
    /// the full frames: the whole map every 4 s in the opening view on a 1800 px window, where 8 s moves it one pixel.
    /// </summary>
    public const double SkyDriftPixels = 1.0;

    /// <summary>
    /// How long the sky takes to drift <see cref="SkyDriftPixels"/> on screen in a view of this field and height: the
    /// atlas's interval. A frame drawn sooner is the last one over again, pixel for pixel, and on a software renderer it
    /// costs what any full frame costs (llvmpipe at 1200x800: 15 % of a core for a frame a second, #2130). Never under
    /// a second, never over a minute; a view with no size yet answers a second.
    /// </summary>
    /// <param name="fieldOfViewDeg">The view's vertical field of view, in degrees.</param>
    /// <param name="viewHeightPx">The view's height, in the surface's pixels.</param>
    public static TimeSpan SkyDrift(double fieldOfViewDeg, float viewHeightPx)
    {
        if (!(fieldOfViewDeg > 0.0) || !(viewHeightPx > 0f))
        {
            return Second;
        }

        var arcsecPerPixel = fieldOfViewDeg * 3600.0 / viewHeightPx;
        var seconds = SkyDriftPixels * arcsecPerPixel / SkyArcsecPerSecond;
        return TimeSpan.FromSeconds(Math.Clamp(seconds, Second.TotalSeconds, Minute.TotalSeconds));
    }

    /// <summary>The interval at which the window needs a full frame for time's passing alone.</summary>
    /// <param name="tab">The tab on show.</param>
    /// <param name="runGoingOn">A session runs, or a polar alignment routine is past idle, in the local or the viewed context:
    /// its progress surfaces at half a second whatever tab is on show, as it always did.</param>
    /// <param name="previewCapturing">A preview exposure is in flight on the viewed context.</param>
    /// <param name="slewInFlight">The mount is on its way to a target whose ETA the top bar counts down.</param>
    /// <param name="skyDrift">The atlas's interval for the view it shows (<see cref="SkyDrift"/>); a second when the
    /// host cannot say.</param>
    /// <param name="busyDoneHeld">A busy button's Done or Failed outcome is held on show: it rests after three seconds, and
    /// nothing else repaints the tab then, so the frame that ends it is owed within half a second of the time.</param>
    public static TimeSpan Interval(GuiTab tab, bool runGoingOn, bool previewCapturing, bool slewInFlight, TimeSpan? skyDrift = null,
        bool busyDoneHeld = false)
    {
        if (runGoingOn || busyDoneHeld)
        {
            return Progress;
        }

        var tabs = tab switch
        {
            GuiTab.SkyMap => skyDrift ?? Second,
            GuiTab.LiveSession => previewCapturing ? Progress : Timeline,
            _ => Minute,
        };
        return slewInFlight && tabs > Second ? Second : tabs;
    }

    /// <summary>
    /// Whether a frame owed to the clock alone may repaint the clock's rectangle alone on this tab. The Sky Map may since
    /// its pipeline's draws are clipped through the renderer's clip stack, which the frame's region bounds (it used to set
    /// a scissor of its own and would have drawn outside a narrowed render area). The Live Session and the Guider, whose
    /// viewer can lay the sky behind a frame, keep a full frame for the tick until a narrowed frame has been looked at there.
    /// </summary>
    public static bool ClockMayRepaintAlone(GuiTab tab)
        => tab is GuiTab.Home or GuiTab.Equipment or GuiTab.Planner or GuiTab.Session or GuiTab.Notifications or GuiTab.SkyMap;

    /// <summary>Whether ANY frame may be narrowed on this tab: the same question as <see cref="ClockMayRepaintAlone"/>.</summary>
    public static bool MayNarrow(GuiTab tab) => ClockMayRepaintAlone(tab);

    /// <summary>
    /// How long until a focused field's caret next flips (DIR.Lib's <see cref="CaretBlink"/>, on the same clock and the
    /// same arithmetic as <see cref="CaretBlink.PhaseAt(long, long)"/>): a need the clock brings, like its tick. A host
    /// whose redraw check is not asked while nothing is owed has to be asked again by then, or the caret blinks late by
    /// however long the check was left: a quarter of a second of jitter on a half-second blink.
    /// </summary>
    public static TimeSpan UntilCaretFlips(long timestamp, long ticksPerSecond)
    {
        var milliseconds = (long)(timestamp * (1000.0 / ticksPerSecond));
        return TimeSpan.FromMilliseconds(CaretBlink.PhaseMilliseconds - (milliseconds % CaretBlink.PhaseMilliseconds));
    }
}

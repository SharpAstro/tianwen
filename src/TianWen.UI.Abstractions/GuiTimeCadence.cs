using System;

namespace TianWen.UI.Abstractions;

/// <summary>
/// How often the GUI needs a frame for no reason but the passage of time, by what is on show (#2130). A change (input, a
/// poll that read a new value, a notification) asks for its own frame through a redraw flag and is not this; the clock is
/// not this either (it is the tick the GUI declares to the event loop, <c>DeclareTick</c>). What is left is content that is
/// a function of "now":
/// <list type="bullet">
/// <item>a run's progress bars and countdowns, and a preview capture's: half a second;</item>
/// <item>the sky as it drifts: the time it takes to move a pixel on screen (<see cref="SkyDrift"/>), which is a
/// second only in a field of a couple of degrees and a good part of a minute in the atlas's opening view;</item>
/// <item>the ETA of a slew in flight: a second;</item>
/// <item>the Live Session's timeline marker: half a minute;</item>
/// <item>everything read to the minute (the top bar's night label and verdict, the planner's "now" line, the session's
/// remaining windows, the Home board's "last seen", a quiet rig's "not answering" age): a minute.</item>
/// </list>
/// A new piece of time-driven content states its interval HERE, never by leaning on the clock's tick. The GUI hands
/// <see cref="Interval"/> to the event loop (<c>TimeDrivenInterval</c>), which owns the pacing: it draws the frame when the
/// interval falls due and stretches it by what a full frame costs.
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
}

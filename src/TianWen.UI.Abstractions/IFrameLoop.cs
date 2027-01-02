using System;
using DIR.Lib;

namespace TianWen.UI.Abstractions;

/// <summary>
/// The event loop that draws a window, as a host of the viewer speaks to it (<see cref="FrameDemand"/>): what a moment changed, and how long the window may be left
/// alone. The programs hand in SdlVulkan.Renderer's, which this project does not know (<c>SdlFrameLoop</c>); a test hands in a stand-in with the same rules.
/// </summary>
public interface IFrameLoop
{
    /// <summary>
    /// Asks for a frame that repaints <paramref name="changed"/> and nothing else (the window's pixels): outside of it nothing differs from what is on the screen.
    /// Whatever else asks for that frame before it is drawn, without a rectangle, makes it a whole one. On the window's thread only.
    /// </summary>
    void RequestRedraw(RectF32 changed);

    /// <summary>Makes the frame that is about to be drawn a whole one, whatever it was asked for. Called after the loop has decided to draw it, before it is drawn.</summary>
    void RepaintEverything();

    /// <summary>Whether the last frame repainted the whole window.</summary>
    bool LastFrameWasWhole { get; }

    /// <summary>
    /// How long the loop may sleep before it asks the redraw question again, if nothing happens meanwhile: an input or a redraw flag raised on another thread
    /// (<see cref="RedrawFlag.WakeHostOnRaise"/>) ends the sleep. Zero asks once a refresh of the display.
    /// </summary>
    TimeSpan IdleCheckInterval { set; }
}

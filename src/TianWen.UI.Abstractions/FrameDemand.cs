using System;

namespace TianWen.UI.Abstractions;

/// <summary>
/// Whether a window draws a frame, and whether that frame repaints all of it: one rule for every host of the viewer (tianwen-fits, tianwen-edit).
/// A host says what waits for a frame and keeps no rule of its own.
/// </summary>
/// <remarks>
/// <para>An idle window draws nothing. A frame comes because something changed and a redraw flag was raised for it (<see cref="RedrawFlag"/>), or because
/// something waits for one: a file that was asked for, a picture that was read, a tooltip that is due.</para>
/// <para>A mouse move over a picture says what it changed, the readout, and its frame repaints that alone
/// (<see cref="ImageRendererBase{TSurface}.TryTakeFrameDamage"/>). Nobody describes what changes with a thing that was waited for, nor what another thread
/// has done, so a frame that is due for either repaints everything, whatever the mouse said in the same moment. With that left to each host, a comparison
/// whose pixels arrived under a moving mouse was drawn inside the readout's rectangle, and came on show when the mouse left the picture.</para>
/// <para>The GUI's window states its causes to its loop instead, each with a rectangle or none (<see cref="GuiFrameScheduler"/>).</para>
/// </remarks>
/// <param name="repaintEverything">Declares that the next frame repaints the whole window.</param>
/// <param name="flags">Every redraw flag of the window.</param>
public sealed class FrameDemand(Action repaintEverything, params RedrawFlag[] flags)
{
    /// <summary>The redraw question: whether to draw a frame now.</summary>
    /// <param name="owed">Whether something waits for a frame. The host evaluates every part of it before it combines them: some have an effect of their
    /// own (the pace of a playback).</param>
    public bool IsWanted(bool owed)
    {
        if (owed)
        {
            repaintEverything();
        }

        return owed || Array.Exists(flags, static flag => flag.IsRaised);
    }

    /// <summary>A frame begins, on the thread that draws it. Called before anything is done for the frame: what another thread asks for from here on is the next one's.</summary>
    public void Begin()
    {
        var askedElsewhere = false;
        foreach (var flag in flags)
        {
            askedElsewhere |= flag.BeginDraw();
        }

        if (askedElsewhere)
        {
            repaintEverything();
        }
    }

    /// <summary>The frame is drawn.</summary>
    public void End()
    {
        foreach (var flag in flags)
        {
            flag.ClearAfterFrame();
        }
    }
}

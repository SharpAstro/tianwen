using System;
using DIR.Lib;

namespace TianWen.UI.Abstractions;

/// <summary>
/// When a window draws a frame, and whether that frame repaints all of it: one rule for every host of the viewer (tianwen-fits, tianwen-edit). A host says what has
/// changed and what waits for a frame, and keeps no rule of its own. The event loop (<see cref="Loop"/>) does the drawing.
/// </summary>
/// <remarks>
/// <para>An idle window draws nothing and is left alone: the loop sleeps until something happens. A frame comes for one of two causes:</para>
/// <list type="bullet">
/// <item><b>Something knows the one rectangle it has changed</b> and says so (<see cref="OnlyThisChanged"/>): a mouse move over a picture the readout, the divider of a
/// before/after the strip it crossed, a spinner itself. Its frame repaints that.</item>
/// <item><b>Anything else</b>: a redraw flag was raised (<see cref="RedrawFlag"/>), or something waits for a frame, a file that was asked for, a picture that was read, a
/// tooltip that is due. Nobody has described what changes with it, so its frame repaints everything, whatever was said for the same frame besides. So does a frame the
/// loop owes for a cause of its own, a press, a key or a window that was uncovered.</item>
/// </list>
/// <para>With that left to each host, a comparison whose pixels arrived under a moving mouse was drawn inside the readout's rectangle, and came on show when the mouse
/// left the picture. The GUI's window states its causes to its loop in the same way, with its tabs' own rules (<see cref="GuiFrameScheduler"/>).</para>
/// </remarks>
/// <param name="flags">Every redraw flag of the window, its own first.</param>
public sealed class FrameDemand(params RedrawFlag[] flags)
{
    /// <summary>
    /// How long a window in which nothing happens is left alone. What ends on another thread raises a flag, which wakes the loop; this is how late something that forgot to
    /// can come, and the pace of what the redraw question looks for itself (a later launch's file, the progress of a stack).
    /// </summary>
    internal static readonly TimeSpan IdleInterval = TimeSpan.FromMilliseconds(250);

    private bool _inAMove;
    private bool _saidInTheMove;

    /// <summary>The loop that draws the window. Null until the program has one: every frame is a whole one then.</summary>
    public IFrameLoop? Loop { get; set; }

    /// <summary>Asks for a frame that repaints <paramref name="changed"/> alone: nothing else of the window has changed. On the window's thread only.</summary>
    public void OnlyThisChanged(RectF32 changed)
    {
        if (Loop is not { } loop)
        {
            flags[0].Raise();
            return;
        }

        _saidInTheMove |= _inAMove;
        loop.RequestRedraw(changed);
    }

    /// <summary>Hands a move of the pointer to the window's router, which is where a drag says what it changed (<see cref="OnlyThisChanged"/>).</summary>
    public bool Move(InputRouter router, InputEvent.MouseMove move)
    {
        (_inAMove, _saidInTheMove) = (true, false);
        try
        {
            return router.Handle(move);
        }
        finally
        {
            (_inAMove, _saidInTheMove) = (false, false);
        }
    }

    /// <summary>
    /// The router asks for a frame. It does for a changed hover, a tooltip, a changed focus and after every step of a drag, and cannot say where: the frame repaints
    /// everything. Only a drag that has just said itself what it changed has said all there is.
    /// </summary>
    public void RouterAsks()
    {
        if (!_saidInTheMove)
        {
            flags[0].Raise();
        }
    }

    /// <summary>
    /// The redraw question: whether to draw a frame that repaints everything now. The loop asks it before every frame, and between two of them no sooner than it was told
    /// to here.
    /// </summary>
    /// <param name="owed">Whether something waits for a frame. The host evaluates every part of it before it combines them: some have an effect of their
    /// own (the pace of a playback).</param>
    /// <param name="askAgain">How soon the question has to be asked again though nothing happens: zero, at the display's pace, while something goes on whose end nobody
    /// reports. Null where nothing does.</param>
    public bool IsWanted(bool owed, TimeSpan? askAgain = null)
    {
        var wanted = owed || Array.Exists(flags, static flag => flag.IsRaised);
        if (Loop is { } loop)
        {
            loop.IdleCheckInterval = wanted ? TimeSpan.Zero : askAgain is { } soon && soon < IdleInterval ? soon : IdleInterval;
        }

        return wanted;
    }

    /// <summary>A frame begins, on the thread that draws it. Called before anything is done for the frame: what another thread asks for from here on is the next one's.</summary>
    public void Begin()
    {
        foreach (var flag in flags)
        {
            flag.BeginDraw();
        }
    }

    /// <summary>
    /// All is done that a frame does before it is drawn. The loop has decided by now what it repaints, and that stands only where nothing was asked for since: by what was
    /// done for the frame, or by another thread.
    /// </summary>
    /// <param name="changed">Whether the host knows of a change that raises no flag.</param>
    public void Prepared(bool changed)
    {
        if (changed || Array.Exists(flags, static flag => flag.IsRaised))
        {
            Loop?.RepaintEverything();
        }
    }

    /// <summary>The frame is drawn. One that repainted a rectangle alone has not shown what a flag was raised for, and leaves it raised.</summary>
    public void End()
    {
        if (Loop is { LastFrameWasWhole: false })
        {
            return;
        }

        foreach (var flag in flags)
        {
            flag.ClearAfterFrame();
        }
    }
}

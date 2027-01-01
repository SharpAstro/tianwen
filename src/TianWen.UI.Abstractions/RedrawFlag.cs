using System;
using System.Threading;

namespace TianWen.UI.Abstractions;

/// <summary>
/// A redraw flag that knows what a frame drew. Whoever changes something raises it, and the host clears it after a frame
/// that repainted everything. A plain flag cannot tell what that frame drew from what was asked of it WHILE it was being
/// drawn, and its clear took both: a reading that landed on another thread mid-frame was lost until some other frame
/// happened along, which is what the GUI's settling frame existed to catch, a second late and after every frame whether
/// anything had been lost or not (2026-11-25).
/// </summary>
/// <remarks>
/// <para>Three ways a raise can fall between a frame's start and its clear, and what becomes of each:</para>
/// <list type="bullet">
/// <item><b>from another thread</b> (a load that finished, a run's progress): the frame may have drawn its subject
/// already, without it. It outlives the clear, and the next frame draws it.</item>
/// <item><b>from the draw, for the frame AFTER it</b> (<see cref="RequestFollowingFrame"/>: a texture uploaded in this
/// frame is drawable in the next). It outlives the clear, and buys exactly one frame.</item>
/// <item><b>from the draw, a plain raise</b>: usually for something the frame itself shows (the atlas levels its roll in
/// the draw, every frame), and kept it would buy another frame for ever. It is cleared, and
/// <see cref="ClearAfterFrame"/> says that it was, so a host that cannot vouch for every such raise can still give it a
/// frame of its own.</item>
/// </list>
/// <para>What another thread asked for nobody has described, whenever it did, and <see cref="BeginDraw"/> says so: a host that
/// repaints only what the input of a moment changed (a mouse move, the readout) then repaints everything.</para>
/// <para>A host that never calls <see cref="BeginDraw"/> has a plain flag.</para>
/// </remarks>
public sealed class RedrawFlag(bool raised = false)
{
    // Benign races, all of them: a raise that lands on either side of a write costs one frame more or is drawn by the
    // frame in progress, and nothing here guards memory.
    private volatile bool _raised = raised;
    private volatile bool _raisedBehindFrame;
    private volatile bool _raisedByTheDraw;
    private volatile int _frameThread;
    // The thread of the last frame, which goes on standing between two of them; and whether another one has raised the flag since a frame began.
    private volatile int _drawThread;
    private int _raisedElsewhere;

    // A host whose loop sleeps until something changes, and the thread it runs on. One per process, as its window's
    // loop is.
    private static Action? s_wakeHost;
    private static int s_hostThread;

    /// <summary>
    /// Has every raise from a thread other than the caller's wake the host: for a host whose loop is not asked for a
    /// frame again until its idle interval runs out, an event arrives, or it is woken (SdlVulkan.Renderer's
    /// <c>SdlEventLoop.Wake</c>). Called once, on the loop's thread; null takes it back. A raise on the loop's own thread
    /// wakes nothing: the loop is awake, and asks its check before it next sleeps.
    /// </summary>
    public static void WakeHostOnRaise(Action? wake)
    {
        s_hostThread = Environment.CurrentManagedThreadId;
        Volatile.Write(ref s_wakeHost, wake);
    }

    private static void WakeHost()
    {
        if (Volatile.Read(ref s_wakeHost) is { } wake && Environment.CurrentManagedThreadId != s_hostThread)
        {
            wake();
        }
    }

    /// <summary>Whether a frame is asked for.</summary>
    public bool IsRaised => _raised;

    /// <summary>Asks for a frame: something changed.</summary>
    public void Raise()
    {
        if (_drawThread != 0 && Environment.CurrentManagedThreadId != _drawThread)
        {
            // Before the frame's thread is read: BeginDraw writes that first and takes this last, so the frame this raise falls to is told of it.
            Interlocked.Exchange(ref _raisedElsewhere, 1);
        }

        var frameThread = _frameThread;
        if (frameThread != 0)
        {
            if (Environment.CurrentManagedThreadId != frameThread)
            {
                _raisedBehindFrame = true;
            }
            else
            {
                _raisedByTheDraw = true;
            }
        }

        _raised = true;
        WakeHost();
    }

    /// <summary>The flag as a state's own property sets it: true asks for a frame (<see cref="Raise"/>), false is the clear after one (<see cref="ClearAfterFrame"/>).</summary>
    public void Set(bool raised)
    {
        if (raised)
        {
            Raise();
        }
        else
        {
            ClearAfterFrame();
        }
    }

    /// <summary>
    /// Asks for the frame AFTER the one being drawn, from inside its draw. Not for a standing reason to draw: each call
    /// buys one frame. Outside a draw it is a plain raise.
    /// </summary>
    public void RequestFollowingFrame()
    {
        _raisedBehindFrame = _frameThread != 0;
        _raised = true;
        WakeHost();
    }

    /// <summary>
    /// Called as a frame starts to draw, on the thread that draws it: what was raised before now is this frame's to
    /// draw, and what is raised from here until the host's clear is judged as the remarks say.
    /// </summary>
    /// <returns>Whether another thread has asked for this frame. Nobody has described what changed there, so a host that repaints a part of its
    /// window alone repaints all of it.</returns>
    public bool BeginDraw()
    {
        _raisedBehindFrame = false;
        _raisedByTheDraw = false;
        _drawThread = _frameThread = Environment.CurrentManagedThreadId;
        return Interlocked.Exchange(ref _raisedElsewhere, 0) != 0;
    }

    /// <summary>
    /// The host's clear after a frame that repainted everything. What was raised behind that frame stays raised.
    /// </summary>
    /// <returns>Whether a plain raise the draw itself made was DROPPED by this clear: nothing will draw it unless the
    /// host gives it a frame. False when the flag stays raised, since the frame that follows draws everything.</returns>
    public bool ClearAfterFrame()
    {
        _frameThread = 0;
        var byTheDraw = _raisedByTheDraw;
        _raisedByTheDraw = false;
        if (_raisedBehindFrame)
        {
            _raisedBehindFrame = false;
            return false;
        }

        _raised = false;
        return byTheDraw;
    }
}

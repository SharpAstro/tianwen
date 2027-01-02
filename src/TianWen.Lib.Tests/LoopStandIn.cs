using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SdlVulkan.Renderer;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.UI.Abstractions;

namespace TianWen.Lib.Tests;

/// <summary>
/// SdlVulkan.Renderer's event loop for a window of the viewer, without SDL and without a graphics card: when a frame is drawn, what it repaints and how long the window is left
/// alone. What a frame repaints is the library's own answer (<see cref="FrameSchedule"/>); the rules round it are the loop's, which cannot be had without a window.
/// </summary>
/// <remarks>
/// <para><b>A frame that repaints a part of the window leaves the rest as it was</b>, as it does on the card. Where the rest would have changed too, something has changed that nobody
/// said, and the window shows it with the next whole frame, whenever that comes. It is looked at whenever no frame is owed (<see cref="Ask"/>), so in every test whose frames are asked for
/// here, whatever the test is about.</para>
/// <para>In one thing the loop is more careful: it draws the first frame whole that comes after the first rectangle it is ever told of.</para>
/// </remarks>
/// <param name="renderer">What the window paints on.</param>
/// <param name="clock">The window's clock.</param>
/// <param name="wantsFrame">The window's redraw question.</param>
/// <param name="beforeFrame">What the window does before a frame is drawn.</param>
/// <param name="paint">Paints the whole window.</param>
/// <param name="afterFrame">What it does after one.</param>
/// <param name="isWoken">Whether one of its redraw flags is raised. Raised on another thread, it wakes the loop (<see cref="RedrawFlag.WakeHostOnRaise"/>).</param>
internal sealed class LoopStandIn(RgbaImageRenderer renderer, ITimeProvider clock, Func<bool> wantsFrame, Action beforeFrame, Action paint, Action afterFrame, Func<bool> isWoken) : IFrameLoop
{
    private readonly FrameSchedule _schedule = new FrameSchedule(clock.System);
    private bool _isInAMove;
    private bool _saidInTheMove;
    private bool _repaintsEverything;

    // What the window shows, for as long as that is not what was painted last.
    private byte[]? _shown;

    /// <summary>Whether a frame is owed.</summary>
    internal bool IsOwed { get; private set; }

    /// <summary>What the last frame repainted: rectangles, or none of them for the whole window.</summary>
    internal RectF32[] Repainted { get; private set; } = [];

    /// <summary>The frames drawn so far.</summary>
    internal int Frames { get; private set; }

    /// <summary>How long the window may be left alone, as it said when it was last asked.</summary>
    internal TimeSpan LeftAloneFor { get; private set; }

    void IFrameLoop.RequestRedraw(RectF32 changed)
    {
        if (changed is not { Width: > 0f, Height: > 0f })
        {
            OweAWholeFrame();
            return;
        }

        _saidInTheMove |= _isInAMove;
        _schedule.Narrow(changed);
        IsOwed = true;
    }

    void IFrameLoop.RepaintEverything() => _repaintsEverything = true;

    bool IFrameLoop.LastFrameWasWhole => Repainted.Length == 0;

    TimeSpan IFrameLoop.IdleCheckInterval
    {
        set => LeftAloneFor = value;
    }

    /// <summary>
    /// Hands the window an input. One that is taken is a frame that repaints everything, but for a move of the pointer whose handler said meanwhile what it changed.
    /// </summary>
    internal bool Handle(InputEvent input, Func<InputEvent, bool> handler)
    {
        (_isInAMove, _saidInTheMove) = (input is InputEvent.MouseMove, false);
        var taken = handler(input);
        if (taken && !_saidInTheMove)
        {
            OweAWholeFrame();
        }

        (_isInAMove, _saidInTheMove) = (false, false);
        return taken;
    }

    /// <summary>Asks the window the redraw question, and answers whether a frame is owed. Where none is, the window shows what it would show if all of it were repainted.</summary>
    internal bool Ask()
    {
        if (wantsFrame())
        {
            OweAWholeFrame();
        }

        if (!IsOwed)
        {
            WhereItShowsWhatWas().ShouldBe("nowhere", "more has changed than the last frame repainted, and no frame is owed that would show it");
        }

        return IsOwed;
    }

    /// <summary>Draws a frame: of what it is owed for, or of everything.</summary>
    /// <param name="meanwhile">What happens on another thread before it is done.</param>
    internal void Draw(Action? meanwhile = null)
    {
        (IsOwed, _repaintsEverything) = (false, false);
        RectF32[] said = [.. _schedule.BeginFrame()];
        beforeFrame();
        Repainted = _repaintsEverything ? [] : said;

        var surface = renderer.Surface;
        var shown = Repainted.Length == 0 ? null : _shown ?? [.. surface.Pixels];
        // Each frame starts from a cleared surface, as a whole one does on the card (the render pass clears). Painted over the previous one instead, a translucent piece of chrome converges a
        // level a frame (the file list's divider did), and what that one drew and this one does not, a tooltip that has gone, stays on screen: neither is what the window shows.
        surface.Clear(new RGBAColor32(0, 0, 0, 255));
        paint();
        foreach (var rect in Repainted)
        {
            var (left, right) = (Math.Clamp((int)MathF.Floor(rect.X), 0, surface.Width), Math.Clamp((int)MathF.Ceiling(rect.X + rect.Width), 0, surface.Width));
            var (top, bottom) = (Math.Clamp((int)MathF.Floor(rect.Y), 0, surface.Height), Math.Clamp((int)MathF.Ceiling(rect.Y + rect.Height), 0, surface.Height));
            for (var y = top; y < bottom && left < right; y++)
            {
                var (at, length) = (((y * surface.Width) + left) * 4, (right - left) * 4);
                surface.Pixels.AsSpan(at, length).CopyTo(shown.AsSpan(at, length));
            }
        }

        _shown = shown is not null && !shown.AsSpan().SequenceEqual(surface.Pixels) ? shown : null;
        if (meanwhile is not null)
        {
            var other = new Thread(() => meanwhile());
            other.Start();
            other.Join();
        }

        Frames++;
        afterFrame();
    }

    /// <summary>A frame for a cause of the loop's own, a window that was uncovered: it repaints everything. The question is asked all the same, as it is before every frame.</summary>
    internal void Frame()
    {
        OweAWholeFrame();
        Ask();
        Draw();
    }

    /// <summary>Draws until no frame is owed any more. Fails where each asks for the next, which a window does that is left alone and never rests.</summary>
    internal void Settle()
    {
        Frame();
        for (var frames = 1; Ask(); frames++)
        {
            frames.ShouldBeLessThan(50, "nothing on the window changes, and each frame asks for the next");
            Draw();
        }
    }

    /// <summary>
    /// Runs the loop as the program does until <paramref name="done"/> holds: the window is asked as soon as it said it has to be, or a redraw flag was raised, and a frame is drawn where one is
    /// owed. What would come on show with the next move of the mouse alone is waited for in vain, for as long as the test's own <c>Timeout</c> allows (its token).
    /// </summary>
    /// <param name="inVain">What to say then.</param>
    /// <returns>How many frames were drawn.</returns>
    internal async Task<int> RunUntilAsync(Func<bool> done, Func<string> inVain, CancellationToken ct)
    {
        var before = Frames;
        // What the test has just done is an input, and the loop asks at once after one.
        LeftAloneFor = TimeSpan.Zero;
        var sinceAsked = Stopwatch.StartNew();
        while (!done())
        {
            if (IsOwed || isWoken() || sinceAsked.Elapsed >= LeftAloneFor)
            {
                sinceAsked.Restart();
                if (Ask())
                {
                    Draw();
                }
            }

            try
            {
                // On time, where a Task.Delay of 5 ms lasts a whole tick of Windows' timer, 15.6 ms.
                await HighResolutionWait.DelayAsync(TimeSpan.FromMilliseconds(5), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw new TimeoutException(inVain());
            }
        }

        return Frames - before;
    }

    private void OweAWholeFrame()
    {
        _schedule.Full();
        IsOwed = true;
    }

    private string WhereItShowsWhatWas()
    {
        if (_shown is not { } shown)
        {
            return "nowhere";
        }

        var (painted, width) = (renderer.Surface.Pixels, renderer.Surface.Width);
        var (left, top, right, bottom) = (int.MaxValue, int.MaxValue, -1, -1);
        for (var i = 0; i < painted.Length; i += 4)
        {
            if (!painted.AsSpan(i, 4).SequenceEqual(shown.AsSpan(i, 4)))
            {
                var (x, y) = (i / 4 % width, i / 4 / width);
                (left, top, right, bottom) = (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x), Math.Max(bottom, y));
            }
        }

        return $"x {left} to {right}, y {top} to {bottom}";
    }
}

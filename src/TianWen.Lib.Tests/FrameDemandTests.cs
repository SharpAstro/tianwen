using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using DIR.Lib;
using Shouldly;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

// When a window of the viewer draws, and how much of it: one rule for its hosts (docs/plans/damage-based-repaint.md, "One rule for the viewer's two windows").
public class FrameDemandTests
{
    private static readonly RectF32 Readout = new RectF32(0f, 576f, 1000f, 24f);

    private readonly RedrawFlag _window = new RedrawFlag();
    private readonly RedrawFlag _viewer = new RedrawFlag();
    private readonly Loop _loop = new Loop();
    private readonly FrameDemand _frames;

    public FrameDemandTests() => _frames = new FrameDemand(_window, _viewer) { Loop = _loop };

    // ---- when

    [Fact]
    public void AnIdleWindowDrawsNothingAndIsLeftAlone()
    {
        _frames.IsWanted(owed: false).ShouldBeFalse();
        _loop.IdleCheckInterval.ShouldBe(TimeSpan.FromMilliseconds(250));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(40, 40)]
    [InlineData(60_000, 250)]
    public void WhereItsHostWaitsForSomethingItIsAskedAgainInTime(int askAgain, int expected)
    {
        _frames.IsWanted(owed: false, TimeSpan.FromMilliseconds(askAgain)).ShouldBeFalse("there is nothing to draw yet");
        _loop.IdleCheckInterval.ShouldBe(TimeSpan.FromMilliseconds(expected));
    }

    [Fact]
    public void AFrameThatSomethingWaitsForIsWantedAtOnce()
    {
        _frames.IsWanted(owed: true, askAgain: TimeSpan.FromMilliseconds(40)).ShouldBeTrue();
        _loop.IdleCheckInterval.ShouldBe(TimeSpan.Zero);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWishGetsOneFrame(bool viewers)
    {
        (viewers ? _viewer : _window).Raise();
        _frames.IsWanted(owed: false).ShouldBeTrue();
        Draw();

        _frames.IsWanted(owed: false).ShouldBeFalse("it was drawn");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWishOfAnotherThreadWhileAFrameIsDrawnGetsOneAfterIt(bool viewers)
    {
        Draw(elsewhere: (viewers ? _viewer : _window).Raise);

        _frames.IsWanted(owed: false).ShouldBeTrue("it may have been drawn without what changed");
        Draw();
        _frames.IsWanted(owed: false).ShouldBeFalse("once");
    }

    // ---- how much of it

    [Fact]
    public void WhatKnowsTheOneRectangleItChangedTellsTheLoopAndNothingElseIsWanted()
    {
        _frames.OnlyThisChanged(Readout);

        _loop.Said.ShouldBe([Readout]);
        _frames.IsWanted(owed: false).ShouldBeFalse("the loop draws that, and a yes here is a whole frame");
    }

    [Fact]
    public void WithoutALoopThatIsAWishAsAnyOther()
    {
        _frames.Loop = null;

        _frames.OnlyThisChanged(Readout);

        _frames.IsWanted(owed: false).ShouldBeTrue();
    }

    [Theory]
    [InlineData("nothing", 0)]
    [InlineData("a wish of the window's", 1)]
    [InlineData("a wish of the viewer's", 1)]
    [InlineData("a picture that is there now", 1)]
    public void WhatCameSinceTheLoopDecidedWhatToRepaintMakesTheFrameAWholeOne(string since, int whole)
    {
        _frames.Begin();
        if (since.Contains("wish", StringComparison.Ordinal))
        {
            (since.Contains("window", StringComparison.Ordinal) ? _window : _viewer).Raise();
        }

        _frames.Prepared(changed: since.Contains("picture", StringComparison.Ordinal));

        _loop.Whole.ShouldBe(whole);
    }

    /// <summary>A plain wish from inside a draw is for what that draw shows, and goes with a frame that repainted the window. One that repainted a rectangle has not shown it.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AFrameThatRepaintedAPartAloneLeavesAWishStanding(bool whole, bool wanted)
    {
        _loop.LastFrameWasWhole = whole;

        Draw(inTheDraw: _window.Raise);

        _frames.IsWanted(owed: false).ShouldBe(wanted);
    }

    // ---- the router, which asks for a frame and cannot say of what

    /// <summary>After every step of a drag it asks, and the drag may have said just before what it has changed.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AStepOfADragIsAWholeFrameUnlessItSaidWhatItChanged(bool says, bool wanted)
    {
        Move(() =>
        {
            if (says)
            {
                _frames.OnlyThisChanged(Readout);
            }

            _frames.RouterAsks();
        });

        _frames.IsWanted(owed: false).ShouldBe(wanted);
    }

    /// <summary>A changed hover is asked for before the viewer is handed the move, and what the viewer then says is not all that has changed.</summary>
    [Fact]
    public void AChangedHoverIsAWholeFrame()
    {
        Move(() =>
        {
            _frames.RouterAsks();
            _frames.OnlyThisChanged(Readout);
        });

        _frames.IsWanted(owed: false).ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhatWasSaidOutsideOfTheMoveIsNotWhatTheRouterAsksFor(bool inAMoveThatFailed)
    {
        if (inAMoveThatFailed)
        {
            Should.Throw<InvalidOperationException>(() => Move(() =>
            {
                _frames.OnlyThisChanged(Readout);
                throw new InvalidOperationException("a handler's");
            }));
        }
        else
        {
            _frames.OnlyThisChanged(Readout);
        }

        _frames.RouterAsks();

        _frames.IsWanted(owed: false).ShouldBeTrue();
    }

    /// <summary>The rule is as good as its wiring: without the loop every frame is a whole one, and without the wake-up what ends on another thread waits until an idle window is asked again.</summary>
    [Theory]
    [InlineData("TianWen.UI.FitsViewer")]
    [InlineData("TianWen.UI.Workbench")]
    public void EachProgramHandsItsLoopOverAndHasItWoken(string project)
    {
        if (NoWallClockDeadlineTests.FindSourceRoot() is not { } root)
        {
            Assert.Skip("the source tree is not beside the test output");
            return;
        }

        var program = File.ReadAllText(Path.Combine(root, project, "Program.cs"));
        program.ShouldContain("host.Loop = new SdlFrameLoop(loop, renderer);");
        program.ShouldContain("RedrawFlag.WakeHostOnRaise(loop.Wake);");
    }

    private void Move(Action handler)
        => _frames.Move(new InputRouter(new WindowUiSettings(), new BackgroundTaskTracker(), _frames.RouterAsks)
        {
            Widgets = static () => [],
            Unhandled = _ =>
            {
                handler();
                return true;
            },
        }, new InputEvent.MouseMove(10f, 10f));

    // On this thread from end to end, as a window's frames are. What happens elsewhere happens on another.
    private void Draw(Action? inTheDraw = null, Action? elsewhere = null)
    {
        _frames.Begin();
        _frames.Prepared(changed: false);
        inTheDraw?.Invoke();
        if (elsewhere is not null)
        {
            var other = new Thread(() => elsewhere());
            other.Start();
            other.Join();
        }

        _frames.End();
    }

    private sealed class Loop : IFrameLoop
    {
        internal List<RectF32> Said { get; } = [];

        internal int Whole { get; private set; }

        public void RequestRedraw(RectF32 changed) => Said.Add(changed);

        public void RepaintEverything() => Whole++;

        public bool LastFrameWasWhole { get; set; } = true;

        public TimeSpan IdleCheckInterval { get; set; }
    }
}

using System;
using System.Threading;
using Shouldly;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

// When a window of the viewer draws, and how much of it: one rule for its hosts (docs/plans/damage-based-repaint.md, "One rule for the viewer's two windows").
public class FrameDemandTests
{
    private readonly RedrawFlag _window = new RedrawFlag();
    private readonly RedrawFlag _viewer = new RedrawFlag();
    private int _whole;

    private FrameDemand Frames() => new FrameDemand(() => _whole++, _window, _viewer);

    [Fact]
    public void AnIdleWindowDrawsNothing()
    {
        Frames().IsWanted(owed: false).ShouldBeFalse();
        _whole.ShouldBe(0);
    }

    [Fact]
    public void AFrameThatSomethingWaitsForRepaintsEverything()
    {
        Frames().IsWanted(owed: true).ShouldBeTrue();
        _whole.ShouldBe(1, "nobody has said what changes with it");
    }

    // The thread that draws says itself what it changed, a mouse move the readout alone, so its own wish leaves that as it is.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWishOfTheThreadThatDrawsGetsOneFrameAsItWasNarrowed(bool viewers)
    {
        var frames = Frames();
        Draw(frames);
        (viewers ? _viewer : _window).Raise();

        frames.IsWanted(owed: false).ShouldBeTrue();
        Draw(frames);

        frames.IsWanted(owed: false).ShouldBeFalse("it was drawn");
        _whole.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWishOfAnotherThreadWhileAFrameIsDrawnGetsAWholeFrameAfterIt(bool viewers)
    {
        var frames = Frames();
        Draw(frames, meanwhile: (viewers ? _viewer : _window).Raise);
        _whole.ShouldBe(0, "that frame is narrowed or whole already");

        frames.IsWanted(owed: false).ShouldBeTrue("it may have been drawn without what changed");
        Draw(frames);

        _whole.ShouldBe(1, "nobody has said what changed");
        frames.IsWanted(owed: false).ShouldBeFalse("once");
    }

    // On this thread from end to end, as a window's frames are. What happens meanwhile happens on another.
    private static void Draw(FrameDemand frames, Action? meanwhile = null)
    {
        frames.Begin();
        if (meanwhile is not null)
        {
            var other = new Thread(() => meanwhile());
            other.Start();
            other.Join();
        }
        frames.End();
    }
}

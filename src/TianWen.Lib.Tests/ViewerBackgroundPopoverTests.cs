using System;
using System.Linq;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The Background popover's reduce is on or off by DSN-1's switch, as every other preference is: its label at the left, the
/// switch at the right edge, and only the switch takes the press. Where the reduce cannot run the switch is locked, and it and its
/// label say why.
/// </summary>
/// <remarks>
/// Driven through <see cref="ViewerE2E"/>, the host tianwen-fits runs, on an open frame whose own work (the load, the star
/// detection) is done, so a frame asked for below is the switch's.
/// </remarks>
[Collection("Viewer")]
public class ViewerBackgroundPopoverTests
{
    private static async Task<ViewerE2E> WithThePopoverOpenAsync(float dpiScale, StretchMode? stretch = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var e2e = ViewerE2E.Start(dpiScale);
        await e2e.OpenAsync(e2e.WriteColourFits("frame.fits"), ct);
        await e2e.PumpUntilAsync(() => e2e.Controller.Document?.Findings.Stars is not null, "the opened frame's star detection", ct);
        if (stretch is { } mode)
        {
            e2e.State.StretchMode = mode;
        }
        e2e.Click(ToolbarAction.BackgroundNeutralize);
        e2e.State.BackgroundPopover.IsOpen.ShouldBeTrue("the button opens its popover");
        for (var i = 0; e2e.Host.WantsFrame(); i++)
        {
            i.ShouldBeLessThan(50, "the viewer settles once the open's work is done");
            e2e.Frame();
        }
        return e2e;
    }

    private static ClickableRegion Switch(ViewerE2E e2e)
        => e2e.Viewer.GetRegisteredRegions().Single(static r => r.Result is HitResult.ButtonHit { Action: "BackgroundReduce" });

    private static void ClickTheSwitch(ViewerE2E e2e)
    {
        var at = Switch(e2e);
        e2e.Click(at.X + (at.Width / 2f), at.Y + (at.Height / 2f));
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheSwitchTakesTheReduceOffAndOnAndItsLabelDoesNot(float dpiScale)
    {
        await using var e2e = await WithThePopoverOpenAsync(dpiScale);
        var level = e2e.State.BackgroundSky;
        level.ShouldBeLessThan(1f, "the reduce is on from the start");

        ClickTheSwitch(e2e);
        (e2e.State.BackgroundReduceEnabled, e2e.State.BackgroundSky).ShouldBe((false, 1f), "a press takes it off");
        ClickTheSwitch(e2e);
        (e2e.State.BackgroundReduceEnabled, e2e.State.BackgroundSky).ShouldBe((true, level), "and the next one on again, at the dial's level");

        var (track, label) = (Switch(e2e), e2e.Viewer.BackgroundLayoutForTest
            .Single(static n => n.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value: "Reduce background" } }).Bounds);
        track.Width.ShouldBe(40f * dpiScale, 1f, "a Regular switch's track");
        e2e.Click(label.X + (label.Width / 2f), label.Y + (label.Height / 2f));
        e2e.Click(track.X - (2f * dpiScale), track.Y + (track.Height / 2f));
        e2e.State.BackgroundReduceEnabled.ShouldBeTrue("neither its label nor the room beside it is the switch");
        e2e.State.BackgroundPopover.IsOpen.ShouldBeTrue("a press on the popover's own ground leaves it open");
    }

    [Theory]
    [InlineData(StretchMode.None, "needs a stretch", 1f)]
    [InlineData(StretchMode.None, "needs a stretch", 1.5f)]
    [InlineData(StretchMode.Planetary, "off under a planet's stretch, whose sky is already black", 1f)]
    [InlineData(StretchMode.Planetary, "off under a planet's stretch, whose sky is already black", 1.5f)]
    public async Task WhereTheReduceCannotRunItsSwitchIsLockedAndSaysWhy(StretchMode stretch, string reason, float dpiScale)
    {
        await using var e2e = await WithThePopoverOpenAsync(dpiScale, stretch);

        Switch(e2e).IsDisabled.ShouldBeTrue();
        Switch(e2e).Tooltip.ShouldBe(reason);
        e2e.Viewer.GetRegisteredRegions().Count(r => r.Tooltip == reason).ShouldBe(2, "the label says it as well, where the pointer is as likely to rest");

        ClickTheSwitch(e2e);
        e2e.State.BackgroundReduceEnabled.ShouldBeTrue("a locked switch takes no press and keeps its side");
        e2e.State.BackgroundPopover.IsOpen.ShouldBeTrue();
    }

    /// <summary>
    /// Pressed, the knob slides to its other side in <see cref="MotionClock.KnobSlideMilliseconds"/>, and the window draws each step
    /// its display can show, as tianwen-gui does: the twenty frames a second of a running enhance's spinner would leave it three.
    /// </summary>
    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task APressedSwitchsKnobSlidesAtTheDisplaysRateAndThenNoFrameIsAsked(float dpiScale)
    {
        await using var e2e = await WithThePopoverOpenAsync(dpiScale);
        e2e.Viewer.Ui.IsMoving.ShouldBeFalse("nothing moves before the press");

        ClickTheSwitch(e2e);
        e2e.Viewer.Ui.IsMoving.ShouldBeTrue("the knob leaves its side");

        // The loop asks once a refresh: 16 ms on a 60 Hz display.
        var frames = 0;
        for (; e2e.Viewer.Ui.IsMoving; frames++)
        {
            frames.ShouldBeLessThan(20, "the slide ends");
            e2e.Clock.Advance(TimeSpan.FromMilliseconds(16));
            e2e.Host.WantsFrame().ShouldBeTrue($"the knob is on its way {16 * (frames + 1)} ms after the press");
            e2e.Frame();
        }

        frames.ShouldBe((MotionClock.KnobSlideMilliseconds + 15) / 16, "a frame a refresh for as long as it slides");
        e2e.Host.WantsFrame().ShouldBeFalse("it has arrived");
        e2e.Clock.Advance(TimeSpan.FromSeconds(1));
        e2e.Host.WantsFrame().ShouldBeFalse("and stays there at no cost");
    }
}

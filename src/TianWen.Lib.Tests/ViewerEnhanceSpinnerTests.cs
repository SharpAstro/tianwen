using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The Enhance popover's busy button turns a spinner for as long as an enhance runs, where the other thing tianwen-fits paints
/// that moves, a switch's knob, is there in 150 ms (<see cref="ViewerBackgroundPopoverTests"/>). Its host sets the motion
/// clock each frame and asks for a frame while the spinner is painted: twenty a second, not the display's rate (the enhance runs
/// on the GPU the window draws with), and each one repaints the button's rect alone, never the picture under it.
/// </summary>
/// <remarks>
/// Driven through <see cref="ViewerE2E"/>, the host the window runs, on an open frame (with none the Enhance button is dim and the
/// popover has nothing to hang from). The open's own work (the load, the star detection) is let finish first, so no other reason
/// asks for a frame and every answer below is the spinner's.
/// </remarks>
[Collection("Viewer")]
public class ViewerEnhanceSpinnerTests
{
    private static async Task<ViewerE2E> RunningWithThePopoverOpenAsync(float dpiScale, bool popoverOpen = true)
    {
        var ct = TestContext.Current.CancellationToken;
        var e2e = ViewerE2E.Start(dpiScale);
        await e2e.OpenAsync(e2e.WriteColourFits("frame.fits"), ct);
        await e2e.PumpUntilAsync(() => e2e.Controller.Document?.Findings.Stars is not null, "the opened frame's star detection", ct);
        e2e.State.EnhanceChoices = [new EnhanceChoice(EnhanceBackend.Auto, EnhanceChoices.AutoLabel, ["gradient-correction"])];
        if (popoverOpen)
        {
            e2e.State.EnhancePopover.Open();
        }
        e2e.State.IsEnhancing = true;
        e2e.State.EnhanceProgressPct = 42f;

        // Frames until the host wants none: the popover's first frame asks for one more (its pointer claim settles), then it is
        // quiet. The clock stands still meanwhile, so a spinner's frame, once drawn, is not owed again until a test moves it on.
        e2e.Frame();
        for (var i = 0; e2e.Host.WantsFrame(); i++)
        {
            i.ShouldBeLessThan(50, "the viewer settles once the open's work is done");
            e2e.Frame();
        }
        e2e.Viewer.TryTakeFrameDamage([]);
        return e2e;
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ARunningEnhanceTurnsItsSpinnersTwentyTimesASecondOverTheirOwnRects(float dpiScale)
    {
        await using var e2e = await RunningWithThePopoverOpenAsync(dpiScale);
        e2e.Host.WantsFrame().ShouldBeFalse("its frame for this instant was drawn");
        e2e.Clock.Advance(TimeSpan.FromMilliseconds(StandaloneViewerHost<RgbaImage>.MotionFrameMilliseconds));

        e2e.Host.WantsFrame().ShouldBeTrue("a painted spinner owes the frame that turns it");
        var damage = new List<RectF32>();
        e2e.Viewer.TryTakeFrameDamage(damage).ShouldBeTrue("the frame repaints the spinners, not the whole window");
        damage.Count.ShouldBe(2, "the busy button's spinner and the running step's");
        e2e.Viewer.TryGetPaintedToolbarRect(ToolbarAction.Enhance, out var bar).ShouldBeTrue();
        var run = e2e.Viewer.EnhanceRunRectForTest.ShouldNotBeNull();
        damage.ShouldContain(run, "the run control's rect");
        var stop = StopCentre(e2e.Viewer);
        (stop.X >= run.X && stop.X <= run.X + run.Width && stop.Y >= run.Y && stop.Y <= run.Y + run.Height)
            .ShouldBeTrue("the Stop segment, joined to the spinner, is inside the run control's rect");
        var steps = damage.Single(r => r != run);
        steps.Y.ShouldBeGreaterThanOrEqualTo(bar.Bottom, "the step list is in the popover, under the bar");
        (steps.Y + steps.Height).ShouldBeLessThanOrEqualTo(run.Y + 0.5f, "the step list sits above the run row");
        steps.Height.ShouldBeLessThan(80f * dpiScale, "one step's row: the program here is one step");
        foreach (var rect in damage)
        {
            rect.Width.ShouldBeLessThanOrEqualTo(ImageRendererBase<RgbaImage>.EnhancePopoverMaxWidth * dpiScale,
                "a rect inside the popover, never the picture beside it");
        }

        // The loop asks once a refresh: 16 ms on a 60 Hz display.
        for (var since = 0L; since < StandaloneViewerHost<RgbaImage>.MotionFrameMilliseconds; since += 16)
        {
            e2e.Host.WantsFrame().ShouldBeFalse($"no second spinner frame {since} ms after the first");
            e2e.Clock.Advance(TimeSpan.FromMilliseconds(16));
        }

        e2e.Host.WantsFrame().ShouldBeTrue("50 ms on, the next one");
    }

    /// <summary>
    /// The enhance reports its progress from the pool, so a report can land after the host asked for a spinner's frame and before
    /// the frame is drawn: that frame repaints everything, or the new percentage would wait for the next report.
    /// </summary>
    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ProgressThatLandsAfterTheSpinnersAskRepaintsTheWholeFrame(float dpiScale)
    {
        await using var e2e = await RunningWithThePopoverOpenAsync(dpiScale);
        e2e.Clock.Advance(TimeSpan.FromMilliseconds(StandaloneViewerHost<RgbaImage>.MotionFrameMilliseconds));
        e2e.Host.WantsFrame().ShouldBeTrue();

        e2e.State.EnhanceProgressPct = 61f;
        e2e.State.NeedsRedraw = true;
        e2e.Host.BeforeFrame();

        e2e.Viewer.TryTakeFrameDamage([]).ShouldBeFalse("the frame repaints everything, the progress included");
    }

    /// <summary>
    /// A frame the window's loop owes for a cause of its own (an expose, a restore) is drawn whole even with the spinner turning:
    /// the spinner's rect is all the host knows of what changed, not what an expose needs.
    /// </summary>
    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task AFrameTheLoopOwesForACauseOfItsOwnIsDrawnWholeWithTheSpinnerTurning(float dpiScale)
    {
        await using var e2e = await RunningWithThePopoverOpenAsync(dpiScale);
        e2e.Host.LoopOwesAFrameOfItsOwn = () => true;
        e2e.Clock.Advance(TimeSpan.FromMilliseconds(StandaloneViewerHost<RgbaImage>.MotionFrameMilliseconds));

        e2e.Host.WantsFrame().ShouldBeTrue();
        e2e.Viewer.TryTakeFrameDamage([]).ShouldBeFalse("an expose's frame repaints everything, the spinner's rect inside it");
    }

    /// <summary>
    /// Minimised, the loop asks every 50 ms and draws nothing, so nothing takes the damage; each spinner's rect is declared once, not
    /// once an ask.
    /// </summary>
    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task AWindowThatDrawsNothingGathersEachSpinnersRectOnce(float dpiScale)
    {
        await using var e2e = await RunningWithThePopoverOpenAsync(dpiScale);
        for (var i = 0; i < 20; i++)
        {
            e2e.Clock.Advance(TimeSpan.FromMilliseconds(StandaloneViewerHost<RgbaImage>.MotionFrameMilliseconds));
            e2e.Host.WantsFrame().ShouldBeTrue();
        }

        var damage = new List<RectF32>();
        e2e.Viewer.TryTakeFrameDamage(damage).ShouldBeTrue();
        damage.Count.ShouldBe(2, "twenty asks with no frame between them leave the two spinners' rects, once each");
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheMotionClockFollowsTheHostsClock(float dpiScale)
    {
        await using var e2e = await RunningWithThePopoverOpenAsync(dpiScale);
        var before = e2e.Viewer.Ui.MotionMilliseconds;

        e2e.Clock.Advance(TimeSpan.FromMilliseconds(250));
        e2e.Frame();

        (e2e.Viewer.Ui.MotionMilliseconds - before).ShouldBe(250, "the spinner's angle is read off the clock the host was given");
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task WithThePopoverShutNothingMovesAndNoFrameIsAsked(float dpiScale)
    {
        await using var e2e = await RunningWithThePopoverOpenAsync(dpiScale, popoverOpen: false);

        e2e.Viewer.Ui.IsMoving.ShouldBeFalse("the toolbar's percentage is text, not a spinner");
        e2e.Clock.Advance(TimeSpan.FromSeconds(1));
        e2e.Host.WantsFrame().ShouldBeFalse("an enhance with its popover shut costs no frames of its own");
    }

    private static (float X, float Y) StopCentre(ImageRendererBase<RgbaImage> viewer)
    {
        foreach (var region in viewer.GetRegisteredRegions())
        {
            if (region.Result is HitResult.ButtonHit { Action: "EnhanceCancel" })
            {
                return (region.X + (region.Width / 2f), region.Y + (region.Height / 2f));
            }
        }
        throw new InvalidOperationException("no Stop segment was registered");
    }
}

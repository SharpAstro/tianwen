using System;
using DIR.Lib;
using Microsoft.Extensions.Time.Testing;
using SdlVulkan.Renderer;
using Shouldly;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What is tianwen's own in the GUI's frame decision (#2130, #2838), in memory on a fake clock. The generic part, the
/// stated-rectangle narrowing, the cost pace, the tick, the caret and the idle wait, is SdlVulkan.Renderer's
/// <see cref="FrameSchedule"/> and is tested there; what is tested here is what tianwen tells it: its tabs' intervals and
/// tick rectangle, the frames only tianwen can say are full, and the settling frame. Nothing waits and nothing spins:
/// time moves when a test moves it.
/// </summary>
public class GuiFrameSchedulerTests
{
    private const long Hz = 1000;
    private static readonly RectF32 Clock = new RectF32(900f, 0f, 180f, 30f);
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(10);

    // ---- what only tianwen can say is a full frame ----

    // A tab whose pipeline has not been looked at narrowed is drawn full whatever the loop's causes say.
    [Theory]
    [InlineData(GuiTab.Home, false)]
    [InlineData(GuiTab.Equipment, false)]
    [InlineData(GuiTab.Planner, false)]
    [InlineData(GuiTab.Session, false)]
    [InlineData(GuiTab.Notifications, false)]
    [InlineData(GuiTab.SkyMap, false)]
    [InlineData(GuiTab.LiveSession, true)]
    [InlineData(GuiTab.Guider, true)]
    public void ATabThatMayNotBeNarrowedIsDrawnFull(GuiTab tab, bool full)
    {
        GuiFrameScheduler.MustBeFull(flagged: false, shuttingDown: false, tab).ShouldBe(full);
        new GuiFrameScheduler(Hz).BeginFrame(flagged: false, shuttingDown: false, tab).ShouldBe(full);
    }

    // A flag set since the check is a change no cause told the loop: the frame is full after all.
    [Fact]
    public void ARedrawFlagSetSinceTheCheckMakesTheFrameFull()
    {
        var frames = new GuiFrameScheduler(Hz);
        frames.BeginFrame(flagged: true, shuttingDown: false, GuiTab.Home).ShouldBeTrue();
        frames.BeginFrame(flagged: false, shuttingDown: false, GuiTab.Home).ShouldBeFalse();
    }

    [Fact]
    public void AClosingWindowDrawsInFull()
    {
        var frames = new GuiFrameScheduler(Hz);
        frames.BeginFrame(flagged: false, shuttingDown: true, GuiTab.Home).ShouldBeTrue();
        frames.TakeCounts().Flagged.ShouldBe(0, "the window was closing, not a flag's fault");
    }

    // The log counts a flag only where it cost a narrowed frame: a tab that is always full has no frame to lose.
    [Fact]
    public void AFlagIsCountedOnlyWhereItCostANarrowedFrame()
    {
        var frames = new GuiFrameScheduler(Hz);
        frames.BeginFrame(flagged: true, shuttingDown: false, GuiTab.Home);
        frames.BeginFrame(flagged: true, shuttingDown: false, GuiTab.LiveSession);
        frames.BeginFrame(flagged: true, shuttingDown: true, GuiTab.Home);
        frames.TakeCounts().Flagged.ShouldBe(1);
        frames.TakeCounts().Flagged.ShouldBe(0, "taken once");
    }

    // ---- the tick's rectangle ----

    [Fact]
    public void TheTickRepaintsTheClocksRectangleWhereATabMayBeNarrowed()
    {
        GuiFrameScheduler.TickRect(GuiTab.Home, Clock).ShouldBe(Clock);
        GuiFrameScheduler.TickRect(GuiTab.SkyMap, Clock).ShouldBe(Clock);
    }

    [Theory]
    [InlineData(GuiTab.LiveSession)]
    [InlineData(GuiTab.Guider)]
    public void TheTickIsAFullFrameWhereATabMayNotBeNarrowed(GuiTab tab)
        => GuiFrameScheduler.TickRect(tab, Clock).ShouldBeNull();

    [Fact]
    public void AClockThatWasNotDrawnCannotBeRepaintedAlone()
    {
        GuiFrameScheduler.TickRect(GuiTab.Home, null).ShouldBeNull();
        GuiFrameScheduler.TickRect(GuiTab.Home, new RectF32(0f, 0f, 0f, 30f)).ShouldBeNull();
    }

    // ---- the settling frame ----

    [Fact]
    public void AFullFrameThatDroppedARaiseIsFollowedByOneSettlingFrameASecondLater()
    {
        var frames = new GuiFrameScheduler(Hz);
        frames.EndFrame(0, fullFrame: true, raiseDropped: true, out var dueIn).ShouldBeTrue();
        dueIn.ShouldBe(TimeSpan.FromSeconds(1));

        // The loop draws it a second later, and it asks for no other: what its own clear dropped is its own.
        frames.EndFrame(1000, fullFrame: true, raiseDropped: true, out dueIn).ShouldBeFalse();
        dueIn.ShouldBeNull();
        frames.TakeCounts().Settling.ShouldBe(1);
    }

    [Fact]
    public void ANarrowedFrameOwesNoSettlingFrameAndCancelsNone()
    {
        var frames = new GuiFrameScheduler(Hz);
        frames.EndFrame(0, fullFrame: true, raiseDropped: true, out _).ShouldBeTrue();

        // A frame that repainted part of the window drew nothing a flag asked for, and what it dropped is no raise.
        frames.EndFrame(500, fullFrame: false, raiseDropped: true, out var dueIn).ShouldBeFalse();
        dueIn.ShouldBeNull();

        // The first one is still owed.
        frames.EndFrame(1000, fullFrame: true, raiseDropped: false, out dueIn).ShouldBeFalse("this IS the settling frame");
        frames.TakeCounts().Settling.ShouldBe(1);
    }

    [Fact]
    public void AnyOtherFullFrameTakesThePlaceOfTheSettlingFrame()
    {
        var frames = new GuiFrameScheduler(Hz);
        frames.EndFrame(0, fullFrame: true, raiseDropped: true, out _).ShouldBeTrue();

        // A full frame for a cause of its own draws what the dropped raise asked for: the loop is told to drop the due time.
        frames.EndFrame(400, fullFrame: true, raiseDropped: false, out var dueIn).ShouldBeTrue();
        dueIn.ShouldBeNull();
        frames.EndFrame(900, fullFrame: true, raiseDropped: false, out _).ShouldBeFalse("nothing is owed any more");
        frames.TakeCounts().Settling.ShouldBe(0);
    }

    [Fact]
    public void ACausedFrameThatDroppedAnotherRaiseAsksAgain()
    {
        var frames = new GuiFrameScheduler(Hz);
        frames.EndFrame(0, fullFrame: true, raiseDropped: true, out _).ShouldBeTrue();

        // The one pending is moved a second on from the frame that dropped the newer raise.
        frames.EndFrame(400, fullFrame: true, raiseDropped: true, out var dueIn).ShouldBeTrue();
        dueIn.ShouldBe(TimeSpan.FromSeconds(1));
        frames.EndFrame(1400, fullFrame: true, raiseDropped: false, out _).ShouldBeFalse("the settling frame");
        frames.TakeCounts().Settling.ShouldBe(1);
    }

    [Fact]
    public void AFrameThatDroppedNothingAsksForNothing()
    {
        var frames = new GuiFrameScheduler(Hz);
        frames.EndFrame(0, fullFrame: true, raiseDropped: false, out var dueIn).ShouldBeFalse();
        dueIn.ShouldBeNull();
    }

    // ---- tianwen's intervals and tick, driven through SdlVulkan.Renderer's schedule on a fake clock ----

    // An idle Home tab draws the clock's rectangle once a second (a narrowed tick) and a full frame a minute.
    [Fact]
    public void AnIdleHomeTabDrawsANarrowedTickASecondAndAFullFrameAMinute()
    {
        var host = new Host(GuiTab.Home);

        var first = host.Run(TimeSpan.Zero);
        first.Full.ShouldBe(1, "the window's first frame");

        var counts = host.Run(TimeSpan.FromSeconds(120));
        counts.Full.ShouldBe(2, "the minute label's, at 60 s and at 120 s, each drawn on the tick that falls nearest");
        counts.Narrow.ShouldBe(118, "every other second's tick");
        counts.TickAlone.ShouldBe(counts.Narrow, "each is the clock alone, which the host paints without the window");
    }

    // The atlas is drawn when its sky has moved a pixel, which the view decides: a nine second interval is a full frame
    // every nine seconds between the clock's narrowed ticks.
    [Fact]
    public void TheAtlasIsDrawnAtItsSkyDrift()
    {
        var host = new Host(GuiTab.SkyMap) { SkyDrift = TimeSpan.FromSeconds(9) };
        host.Run(TimeSpan.Zero);

        var counts = host.Run(TimeSpan.FromSeconds(90));
        counts.Full.ShouldBe(10, "one every nine seconds");
        counts.Narrow.ShouldBe(80, "the rest are the clock's tick");
    }

    [Fact]
    public void ARunsProgressIsDrawnTwiceASecond()
    {
        var host = new Host(GuiTab.Home) { RunGoingOn = true };
        host.Run(TimeSpan.Zero);

        var counts = host.Run(TimeSpan.FromSeconds(10));
        counts.Full.ShouldBe(20);
        counts.Narrow.ShouldBe(0, "every tick lands on a full frame of the half second");
    }

    [Fact]
    public void ASlewsEtaIsDrawnEverySecondOnAnOtherwiseQuietTab()
    {
        var host = new Host(GuiTab.Planner) { SlewInFlight = true };
        host.Run(TimeSpan.Zero);

        var counts = host.Run(TimeSpan.FromSeconds(10));
        counts.Full.ShouldBe(10);
        counts.Narrow.ShouldBe(0);
    }

    // The Live Session's viewer can lay the sky behind a frame: the tick there is a full frame, never a narrowed one.
    [Fact]
    public void ALiveSessionTickIsDrawnFull()
    {
        var host = new Host(GuiTab.LiveSession);
        host.Run(TimeSpan.Zero);

        var counts = host.Run(TimeSpan.FromSeconds(10));
        counts.Full.ShouldBe(10);
        counts.Narrow.ShouldBe(0);
        counts.TickAlone.ShouldBe(0);
    }

    // A held busy outcome rests after three seconds and nothing else repaints the tab then.
    [Fact]
    public void AHeldOutcomeIsRepaintedWithinHalfASecondOfItsEnd()
    {
        var host = new Host(GuiTab.Equipment);
        host.Run(TimeSpan.Zero);

        host.BusyDoneHeld = true;
        var counts = host.Run(TimeSpan.FromSeconds(3));
        counts.Full.ShouldBe(6, "a frame every half second while it is held");
    }

    // The settling frame is asked of the loop as a due time: a second on from a full frame that dropped a raise, and the full
    // frame that reaches it spends it.
    [Fact]
    public void TheSettlingFrameIsAskedThroughTheLoopsDueTime()
    {
        var host = new Host(GuiTab.Home);
        host.Run(TimeSpan.Zero);
        host.Run(TimeSpan.FromSeconds(3));

        host.DropARaiseOnTheNextFullFrame = true;
        host.Schedule.Full();
        var drop = host.Run(TimeSpan.FromMilliseconds(10));
        drop.Full.ShouldBe(1, "the frame whose clear dropped the raise");

        var next = host.Run(TimeSpan.FromSeconds(3));
        next.Full.ShouldBe(1, "one settling frame, a second after");
        next.Narrow.ShouldBe(2, "and the ticks around it");
        host.Frames.TakeCounts().Settling.ShouldBe(1);
    }

    [Fact]
    public void AnotherFullFrameCancelsTheSettlingFrameInTheLoop()
    {
        var host = new Host(GuiTab.Home);
        host.Run(TimeSpan.Zero);
        host.Run(TimeSpan.FromSeconds(3));

        host.DropARaiseOnTheNextFullFrame = true;
        host.Schedule.Full();
        host.Run(TimeSpan.FromMilliseconds(10));

        // A change draws the window fully before the due time falls: the raise has been drawn, and no frame is owed later.
        host.Run(TimeSpan.FromMilliseconds(400));
        host.Schedule.Full();
        host.Run(TimeSpan.FromMilliseconds(10));
        var rest = host.Run(TimeSpan.FromSeconds(3));
        rest.Full.ShouldBe(0, "no settling frame");
        host.Frames.TakeCounts().Settling.ShouldBe(0);
    }

    /// <summary>
    /// The GUI's host as <c>Program.cs</c> wires it, on a fake clock: tianwen's intervals and tick go to the loop's
    /// schedule, and a frame is full when the schedule says so or tianwen's own rule does. The processor time reads zero,
    /// so no interval is stretched for cost (that is the framework's, and tested there).
    /// </summary>
    private sealed class Host
    {
        private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 19, 22, 0, 0, TimeSpan.Zero));

        public Host(GuiTab tab)
        {
            Tab = tab;
            Frames = new GuiFrameScheduler(_clock.TimestampFrequency);
            Schedule = new FrameSchedule(_clock, () => TimeSpan.Zero);
            Schedule.DeclareTick(GuiTimeCadence.Second);
            // A window's first frame has no previous frame to keep.
            Schedule.Full();
        }

        public GuiTab Tab { get; }
        public GuiFrameScheduler Frames { get; }
        public FrameSchedule Schedule { get; }
        public bool RunGoingOn { get; set; }
        public bool SlewInFlight { get; set; }
        public bool BusyDoneHeld { get; set; }
        public TimeSpan? SkyDrift { get; set; }
        public bool DropARaiseOnTheNextFullFrame { get; set; }

        private RectF32? _tickRect;

        /// <summary>Moves the clock <paramref name="duration"/> in steps, drawing each frame that is owed, and counts them.</summary>
        public (int Full, int Narrow, int TickAlone) Run(TimeSpan duration)
        {
            int full = 0, narrow = 0, tickAlone = 0;
            var until = _clock.GetUtcNow() + duration;
            do
            {
                // The redraw check: what is on show says its interval.
                Schedule.TimeDrivenInterval = GuiTimeCadence.Interval(Tab, RunGoingOn, previewCapturing: false, SlewInFlight, SkyDrift, BusyDoneHeld);
                if (Schedule.IsFrameOwed())
                {
                    var rects = Schedule.BeginFrame(_tickRect, caret: null, shuttingDown: false);
                    var isFull = rects.Count == 0 || Frames.BeginFrame(flagged: false, shuttingDown: false, Tab);
                    if (isFull)
                    {
                        full++;
                        // Painted whole: the clock's rectangle is known for the next tick.
                        _tickRect = GuiFrameScheduler.TickRect(Tab, Clock);
                    }
                    else
                    {
                        narrow++;
                        if (Schedule.FrameIsTickAlone)
                        {
                            tickAlone++;
                        }
                    }

                    var dropped = DropARaiseOnTheNextFullFrame && isFull;
                    DropARaiseOnTheNextFullFrame = false;
                    if (Frames.EndFrame(_clock.GetTimestamp(), isFull, dropped, out var dueIn))
                    {
                        // The loop's form: a due time, or none to cancel.
                        if (dueIn is { } delay)
                        {
                            Schedule.SetTimeDrivenDueIn(delay);
                        }
                        else
                        {
                            Schedule.TimeDrivenDue = null;
                        }
                    }
                }

                if (_clock.GetUtcNow() >= until)
                {
                    break;
                }

                _clock.Advance(Step);
            }
            while (true);

            return (full, narrow, tickAlone);
        }
    }
}

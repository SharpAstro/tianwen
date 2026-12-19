using System;
using DIR.Lib;
using Shouldly;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// How often the GUI owes a frame for time's passing alone, by what is on show (#2130), and which tabs may be narrowed:
/// tianwen's part of the frame decision. The rest of it is SdlVulkan.Renderer's frame schedule (see GuiFrameSchedulerTests).
/// </summary>
public class GuiFrameReasonsTests
{
    // The intervals are the rule: nothing time-driven leans on the clock's tick, so each tab states its own.
    [Theory]
    [InlineData(GuiTab.Home, 60.0)]
    [InlineData(GuiTab.Equipment, 60.0)]
    [InlineData(GuiTab.Planner, 60.0)]
    [InlineData(GuiTab.Session, 60.0)]
    [InlineData(GuiTab.Guider, 60.0)]
    [InlineData(GuiTab.Notifications, 60.0)]
    [InlineData(GuiTab.LiveSession, 30.0)]
    [InlineData(GuiTab.SkyMap, 1.0)]
    public void AnIdleTabAsksForAFrameAtItsOwnInterval(GuiTab tab, double seconds)
        => GuiTimeCadence.Interval(tab, runGoingOn: false, previewCapturing: false, slewInFlight: false).TotalSeconds.ShouldBe(seconds);

    // A pixel of drift at the sidereal rate: 60 degrees down 800 px is 270 arcseconds a pixel, 18 s. Never under a
    // second (a field of a degree) nor over a minute (the whole sky in a small window), and a second with no view yet.
    [Theory]
    [InlineData(60.0, 800f, 17.95)]
    [InlineData(60.0, 1600f, 8.98)]
    [InlineData(90.0, 480f, 44.88)]
    [InlineData(1.0, 800f, 1.0)]
    [InlineData(180.0, 200f, 60.0)]
    [InlineData(60.0, 0f, 1.0)]
    [InlineData(0.0, 800f, 1.0)]
    public void TheAtlasIsDrawnWhenItsSkyHasMovedAPixel(double fieldOfViewDeg, float heightPx, double seconds)
        => GuiTimeCadence.SkyDrift(fieldOfViewDeg, heightPx).TotalSeconds.ShouldBe(seconds, 0.01);

    [Fact]
    public void TheAtlassIntervalIsTheOneItsViewAsksFor()
        => GuiTimeCadence.Interval(GuiTab.SkyMap, runGoingOn: false, previewCapturing: false, slewInFlight: false, TimeSpan.FromSeconds(9))
            .ShouldBe(TimeSpan.FromSeconds(9));

    [Theory]
    [InlineData(GuiTab.Home)]
    [InlineData(GuiTab.Planner)]
    [InlineData(GuiTab.SkyMap)]
    [InlineData(GuiTab.LiveSession)]
    public void ARunsProgressSurfacesAtHalfASecondOnEveryTab(GuiTab tab)
        => GuiTimeCadence.Interval(tab, runGoingOn: true, previewCapturing: false, slewInFlight: false).ShouldBe(GuiTimeCadence.Progress);

    [Fact]
    public void APreviewCaptureIsProgressOnTheTabThatShowsIt()
    {
        GuiTimeCadence.Interval(GuiTab.LiveSession, runGoingOn: false, previewCapturing: true, slewInFlight: false).ShouldBe(GuiTimeCadence.Progress);
        // Nowhere else is its bar on show.
        GuiTimeCadence.Interval(GuiTab.Planner, runGoingOn: false, previewCapturing: true, slewInFlight: false).ShouldBe(GuiTimeCadence.Minute);
    }

    [Fact]
    public void ASlewsEtaCountsDownByTheSecondAndNeverSlowsAFasterTab()
    {
        GuiTimeCadence.Interval(GuiTab.Planner, runGoingOn: false, previewCapturing: false, slewInFlight: true).ShouldBe(GuiTimeCadence.Second);
        GuiTimeCadence.Interval(GuiTab.LiveSession, runGoingOn: false, previewCapturing: true, slewInFlight: true).ShouldBe(GuiTimeCadence.Progress);
    }

    // The Sky Map may since its pipeline draws through the renderer's clip stack (#2130). The viewer tabs, which can lay
    // the sky behind a frame, wait until a narrowed frame has been looked at there.
    [Theory]
    [InlineData(GuiTab.Home, true)]
    [InlineData(GuiTab.Equipment, true)]
    [InlineData(GuiTab.Planner, true)]
    [InlineData(GuiTab.Session, true)]
    [InlineData(GuiTab.Notifications, true)]
    [InlineData(GuiTab.SkyMap, true)]
    [InlineData(GuiTab.LiveSession, false)]
    [InlineData(GuiTab.Guider, false)]
    public void TheClockRepaintsAloneOnlyWhereANarrowedFrameIsKnownSound(GuiTab tab, bool alone)
        => GuiTimeCadence.ClockMayRepaintAlone(tab).ShouldBe(alone);

    // The window's motion time is the clock's reading in milliseconds, so a test that turns the clock turns the spinner.
    [Fact]
    public void MotionMillisecondsFollowTheClock()
    {
        var clock = new FakeTimeProviderWrapper();
        var start = MotionClock.MillisecondsAt(clock.GetTimestamp(), clock.TimestampFrequency);

        clock.Advance(TimeSpan.FromMilliseconds(150));
        MotionClock.MillisecondsAt(clock.GetTimestamp(), clock.TimestampFrequency).ShouldBe(start + MotionClock.KnobSlideMilliseconds);

        clock.Advance(TimeSpan.FromMilliseconds(850));
        var turned = MotionClock.MillisecondsAt(clock.GetTimestamp(), clock.TimestampFrequency);
        turned.ShouldBe(start + MotionClock.SpinnerTurnMilliseconds);
        MotionClock.SpinnerTurn(turned, reducedMotion: false).ShouldBe(MotionClock.SpinnerTurn(start, reducedMotion: false), 0.001f);
    }
}

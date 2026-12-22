using System;
using System.Collections.Generic;
using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The live session tab while a session runs, with two telescopes: what is drawn, and what gives way in a small window. That nothing overlaps or is
/// cut off at any size, and that how far the exposure is stays in sight, is <see cref="WireframeSweepTests"/>' to say.
/// </summary>
[Collection("UI")]
public class LiveSessionRunningViewTests
{
    /// <summary>
    /// While a telescope is focused its curve stands under the telescopes' columns, once for both: they are focused one after the other, and the samples do not
    /// say whose they are. It had a place in each column, and no height to be drawn in there. A run in progress has no fit; the last one's was drawn over it.
    /// Where the best focus is, here near the end of the scan, stands whole beside its line.
    /// </summary>
    [Theory]
    [InlineData(SessionPhase.AutoFocus, true)]
    [InlineData(SessionPhase.CalibratingGuider, false)]
    public void TheFocusCurveStandsOnceUnderTheTelescopes(SessionPhase phase, bool inProgress)
    {
        var state = LiveSessionSentencesTests.Observing();
        state.Phase = phase;
        state.FocusHistory = [state.FocusHistory[^1] with { BestPosition = 9880, FitA = 2.1, FitB = 40 }];
        state.ActiveFocusSamples = inProgress ? [(9650, 6.1f), (9700, 5.0f), (9750, 3.4f)] : [];

        foreach (var scale in new[] { 1f, 1.5f })
        {
            using var renderer = new WireframeRenderer((uint)(1200 * scale), (uint)(800 * scale));
            Drawn(renderer, state, scale);

            var axis = renderer.Frame.Texts.Where(static t => t.Text.StartsWith("Focuser position", StringComparison.Ordinal)).ShouldHaveSingleItem();
            LiveSessionSentencesTests.IsWhole(axis).ShouldBeTrue();
            axis.Box.Y.ShouldBeGreaterThan(Text(renderer, "40s left").Box.Y, "under the columns");
            axis.Box.Y.ShouldBeLessThan(Text(renderer, "Sky-Watcher EQ6-R Pro").Box.Y, "and above the mount");
            var best = renderer.Frame.Texts.Where(static t => t.Text.Contains("9880 (HFD", StringComparison.Ordinal)).ToList();
            if (inProgress)
            {
                best.ShouldBeEmpty("the last run's fit is not this one's");
            }
            else
            {
                LiveSessionSentencesTests.IsWhole(best.ShouldHaveSingleItem()).ShouldBeTrue();
            }
        }
    }

    /// <summary>In a short window the cooling sparkline gives way, not how far the exposure is; with room it is its whole height.</summary>
    [Theory]
    [InlineData(900, 60f, 60f)]
    [InlineData(350, 1f, 59f)]
    public void AShortWindowTakesItsHeightFromTheSparkline(int height, float least, float most)
    {
        using var renderer = new WireframeRenderer(1400, (uint)height);
        var tab = Drawn(renderer, LiveSessionSentencesTests.Observing(), 1f);

        var nodes = new List<Layout.ArrangedNode<float>>();
        tab.CollectPaintedNodes(nodes);
        nodes.Single(static n => n.Node is Layout.Node.Leaf { Content: Layout.Content.Fill { Key: "otaSpark:0" } }).Bounds.Height.ShouldBeInRange(least, most);
        LiveSessionSentencesTests.IsWhole(Text(renderer, "40s left")).ShouldBeTrue();
    }

    /// <summary>What marks the time now stands over the bars alone. It ran on through the time under them, wherever the clock came near a full hour.</summary>
    [Fact]
    public void TheNeedleStopsAboveTheTimes()
    {
        // Twice the size: the frame keeps no fill as thin as the needle is at one.
        using var renderer = new WireframeRenderer(2400, 1800);
        Drawn(renderer, LiveSessionSentencesTests.Observing(), 2f);

        var time = Text(renderer, "11:00");
        var needle = renderer.Frame.Fills.Where(f => f.Rect.Width == 4f && f.Rect.X > time.Box.X && f.Rect.X < time.Box.X + time.Box.Width).ShouldHaveSingleItem();
        LiveSessionSentencesTests.Meet(needle.Rect, time.Ink).ShouldBeFalse();
    }

    /// <summary>A name the log or a phase's bar has no room for ends in an ellipsis, and is whole on hover. They were cut after so many letters.</summary>
    [Fact]
    public void ANameThatIsCutIsWholeOnHover()
    {
        using var renderer = new WireframeRenderer(1200, 900);
        var tab = Drawn(renderer, LiveSessionSentencesTests.Observing(), 1f);

        renderer.Frame.Texts.Count(static t => t.Text.StartsWith("M8, the La", StringComparison.Ordinal) && t.Text.EndsWith('…')).ShouldBe(2);
        renderer.Frame.Texts.Count(static t => t.Text.StartsWith("Hydr", StringComparison.Ordinal) && t.Text.EndsWith('…')).ShouldBe(2);
        renderer.Frame.Texts.ShouldContain(static t => t.Text.StartsWith("Calib", StringComparison.Ordinal) && t.Text.EndsWith('…'));

        var hover = tab.GetRegisteredRegions().Select(static r => r.Tooltip).ToList();
        hover.Count(static t => t is "M8, the Lagoon Nebula, Hydrogen alpha").ShouldBe(2);
        hover.ShouldContain("Calibrating Guider, 09:55 to 10:00");
        hover.ShouldContain("Observing, since 10:00");
    }

    /// <summary>
    /// The telescopes' panels and the right one share a window too narrow for both: the panel with the buttons keeps its width, the other gives way and goes
    /// once nothing on it could be read. Each had its own width at every size, and the right one was painted over the telescopes'.
    /// </summary>
    [Theory]
    [InlineData(1600, 2, true, false, 560, 325)]
    [InlineData(800, 2, true, false, 475, 325)]
    [InlineData(667, 2, true, false, 360, 307)]
    [InlineData(500, 2, true, false, 500, 0)]
    [InlineData(373, 2, true, false, 373, 0)]
    // Before a session the telescopes' panels hold the capture buttons.
    [InlineData(700, 1, false, false, 280, 325)]
    [InlineData(420, 1, false, false, 280, 0)]
    // A polar alignment's and the flats' buttons are on the right.
    [InlineData(1000, 1, false, true, 280, 325)]
    [InlineData(560, 1, false, true, 0, 325)]
    [InlineData(300, 1, false, true, 0, 300)]
    public void ANarrowWindowIsShared(int width, int telescopes, bool isRunning, bool rightHasTheButtons, int panels, int right)
        => LiveSessionTab<RgbaImage>.PanelWidths(width, telescopes, isRunning, rightHasTheButtons).ShouldBe((panels, right));

    private static LiveSessionTab<RgbaImage> Drawn(WireframeRenderer renderer, LiveSessionState state, float scale)
    {
        var tab = new LiveSessionTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
        renderer.Begin();
        tab.Render(state, new RectF32(0f, 0f, renderer.Width, renderer.Height), new FakeTimeProviderWrapper(LiveSessionSentencesTests.Now));
        return tab;
    }

    private static WireframeText Text(WireframeRenderer renderer, string text)
        => renderer.Frame.Texts.Where(t => t.Text == text).ShouldHaveSingleItem();
}

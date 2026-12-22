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

        Painted(tab, static n => IsFill(n, "otaSpark:0")).Height.ShouldBeInRange(least, most);
        LiveSessionSentencesTests.IsWhole(Text(renderer, "40s left")).ShouldBeTrue();
    }

    /// <summary>The focus curve takes what the telescopes' rows leave: in a window with little room it stands under the exposure's bar, not on it.</summary>
    [Theory]
    [InlineData(520)]
    [InlineData(900)]
    public void TheFocusCurveLeavesTheRowsTheirHeight(int height)
    {
        var state = LiveSessionSentencesTests.Observing();
        state.Phase = SessionPhase.CalibratingGuider;
        using var renderer = new WireframeRenderer(1400, (uint)height);
        var tab = Drawn(renderer, state, 1f);

        var track = Painted(tab, static n => n.Node.Background == GuiTheme.Palette.Separator && n.Bounds.Height == 14f);
        Painted(tab, static n => IsFill(n, "focusCurve")).Y.ShouldBeGreaterThanOrEqualTo(track.Y + track.Height);
    }

    /// <summary>Between the panels the sentence that stands for the picture is whole or not there.</summary>
    [Theory]
    [InlineData(1400, true)]
    [InlineData(1000, false)]
    public void TheSentenceBetweenThePanelsIsWholeOrNotThere(int width, bool isThere)
    {
        using var renderer = new WireframeRenderer((uint)width, 900);
        Drawn(renderer, LiveSessionSentencesTests.Observing(), 1f);

        renderer.Frame.Texts.Count(static t => t.Text.StartsWith('W')).ShouldBe(isThere ? 1 : 0);
        renderer.Frame.Texts.Count(static t => t.Text is "Waiting for first frame\u2026" && LiveSessionSentencesTests.IsWhole(t)).ShouldBe(isThere ? 1 : 0);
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
    /// Before a session the strip shows the evening's twilights, the night and the morning's, end to end. They differ by their colour alone, so each says on
    /// hover what it is. A twilight the night does not know the time of leaves its place to the next.
    /// </summary>
    [Fact]
    public void TheTwilightsSayWhatTheyAre()
    {
        var now = LiveSessionSentencesTests.Now;
        var state = new LiveSessionState { AstroDark = now.AddMinutes(80), AstroTwilight = now.AddHours(7) };
        Bars().ShouldBe(["Astronomical twilight, 11:05 to 12:20", "Night, 12:20 to 18:00", "Astronomical twilight, 18:00 to 19:15"]);

        (state.CivilSet, state.NauticalSet) = (now.AddMinutes(10), now.AddMinutes(45));
        (state.NauticalRise, state.CivilRise) = (now.AddMinutes(455), now.AddMinutes(490));
        Bars().ShouldBe(
        [
            "Civil twilight, 10:55 to 11:10", "Nautical twilight, 11:10 to 11:45", "Astronomical twilight, 11:45 to 12:20", "Night, 12:20 to 18:00",
            "Astronomical twilight, 18:00 to 18:35", "Nautical twilight, 18:35 to 19:10", "Civil twilight, 19:10 to 19:25",
        ]);

        List<string> Bars()
        {
            using var renderer = new WireframeRenderer(1400, 900);
            var bars = Drawn(renderer, state, 1f).GetRegisteredRegions().Where(static r => r.Tooltip is { } tip && (tip.Contains("twilight, ") || tip.StartsWith("Night, "))).ToList();
            bars[0].X.ShouldBe(GuiTheme.Metrics.Padding);
            (bars[^1].X + bars[^1].Width).ShouldBe(1400f - GuiTheme.Metrics.Padding, tolerance: 1f);
            return [.. bars.Select(static r => r.Tooltip ?? "")];
        }
    }

    /// <summary>On a bar with room for hardly a letter stands nothing, no ellipsis alone either; what it is, is its hover text still.</summary>
    [Fact]
    public void ABarTooShortForALetterHasNone()
    {
        using var renderer = new WireframeRenderer(600, 900);
        var tab = Drawn(renderer, LiveSessionSentencesTests.Observing(), 1f);

        var bar = tab.GetRegisteredRegions().Where(static r => r.Tooltip == "Auto-Focus, 09:50 to 09:55").ShouldHaveSingleItem();
        bar.Width.ShouldBeLessThan(40f);
        renderer.Frame.Texts.ShouldNotContain(t => t.Box.X >= bar.X && t.Box.X < bar.X + bar.Width && t.Box.Y >= bar.Y && t.Box.Y < bar.Y + bar.Height);
    }

    /// <summary>
    /// The telescopes' panels and the right one share a window too narrow for both: the panel with the buttons keeps its width, the other gives way and goes
    /// once nothing on it could be read. Each had its own width at every size, and the right one was painted over the telescopes'.
    /// </summary>
    [Theory]
    [InlineData("a session with two telescopes", 1600, 560, 325)]
    [InlineData("a session with two telescopes", 800, 475, 325)]
    [InlineData("a session with two telescopes", 666, 360, 306)]
    [InlineData("a session with two telescopes", 500, 500, 0)]
    [InlineData("a session with two telescopes", 374, 374, 0)]
    // Before a session the telescopes' panels hold the capture buttons.
    [InlineData("the preview", 700, 280, 325)]
    [InlineData("the preview", 420, 280, 0)]
    // The flats' buttons are on the right, and so are a polar alignment's.
    [InlineData("flats by calibrator", 1000, 280, 325)]
    [InlineData("flats by calibrator", 560, 0, 325)]
    [InlineData("polar alignment failed", 560, 0, 325)]
    [InlineData("polar alignment failed", 300, 0, 300)]
    public void ANarrowWindowIsShared(string view, int width, int telescopes, int right)
    {
        var state = view switch
        {
            "a session with two telescopes" => LiveSessionSentencesTests.Observing(),
            "the preview" => new LiveSessionState(),
            _ => LiveSessionSentencesTests.Panel(view).State,
        };
        foreach (var scale in new[] { 1f, 1.5f })
        {
            using var renderer = new WireframeRenderer((uint)(width * scale), (uint)(700 * scale));
            var nodes = new List<Layout.ArrangedNode<float>>();
            Drawn(renderer, state, scale).CollectPaintedNodes(nodes);

            // Each panel begins with its own ground, from the timeline down to the strip at the bottom.
            var grounds = nodes.Where(n => n.Node is Layout.Node.Leaf && n.Node.Background == GuiTheme.Palette.PanelBg && n.Bounds.Height == 524f * scale);
            grounds.Select(n => $"{n.Bounds.X / scale:F0} to {(n.Bounds.X + n.Bounds.Width) / scale:F0}")
                .ShouldBe(new[] { (From: 0, Width: telescopes), (From: width - right, Width: right) }.Where(static p => p.Width > 0).Select(static p => $"{p.From} to {p.From + p.Width}"),
                    customMessage: $"at {scale}");
        }
    }

    private static LiveSessionTab<RgbaImage> Drawn(WireframeRenderer renderer, LiveSessionState state, float scale)
    {
        var tab = new LiveSessionTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
        renderer.Begin();
        tab.Render(state, new RectF32(0f, 0f, renderer.Width, renderer.Height), new FakeTimeProviderWrapper(LiveSessionSentencesTests.Now));
        return tab;
    }

    /// <summary>Where the one node that is it was painted.</summary>
    private static Rect<float> Painted(LiveSessionTab<RgbaImage> tab, Func<Layout.ArrangedNode<float>, bool> isIt)
    {
        var nodes = new List<Layout.ArrangedNode<float>>();
        tab.CollectPaintedNodes(nodes);
        return nodes.Where(isIt).ShouldHaveSingleItem().Bounds;
    }

    private static bool IsFill(Layout.ArrangedNode<float> node, string key)
        => node.Node is Layout.Node.Leaf { Content: Layout.Content.Fill fill } && fill.Key == key;

    private static WireframeText Text(WireframeRenderer renderer, string text)
        => renderer.Frame.Texts.Where(t => t.Text == text).ShouldHaveSingleItem();
}

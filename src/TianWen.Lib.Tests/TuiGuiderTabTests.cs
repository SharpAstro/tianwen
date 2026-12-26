using System;
using System.Collections.Immutable;
using System.Linq;
using Console.Lib;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Cli.Tui;
using TianWen.Lib.Devices.Guider;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>The TUI guider tab on a terminal that shows no pictures, painted into a <see cref="CellBuffer"/>.</summary>
[Collection("UI")]
public class TuiGuiderTabTests
{
    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 12, 12, 21, 0, 0, TimeSpan.Zero);

    private static BufferTerminal Paint(ImmutableArray<GuideErrorSample> samples, ColorMode mode, int width = 120, int height = 24)
    {
        var contexts = new ViewContexts();
        var live = contexts.Local.LiveSession;
        live.IsRunning = true;
        live.Phase = SessionPhase.Observing;
        live.GuiderState = "Guiding";
        live.LastGuideStats = new GuideStats { TotalRMS = 0.8, RaRMS = 0.5, DecRMS = 0.6 };
        live.GuideSamples = samples;
        var terminal = new BufferTerminal(width, height, mode);
        var tab = new TuiGuiderTab(new GuiAppState(), contexts, terminal, AppFace.Text, new FakeTimeProviderWrapper(Start));
        tab.Attach(terminal);
        tab.Render();
        return terminal;
    }

    private static GuideErrorSample Sample(int at, double ra, double dec) => new GuideErrorSample(Start + TimeSpan.FromSeconds(at), ra, dec);

    /// <summary>
    /// Like PHD2's graph: a bar for each sample, up from the zero line for an error above it and hanging from the line, under
    /// the same sample, for one below it. A bar that hangs is as long as one that stands for the same error.
    /// </summary>
    [Theory]
    [InlineData(ColorMode.Sgr16)]
    [InlineData(ColorMode.TrueColor)]
    public void AnErrorBelowZeroHangsFromTheZeroLineUnderItsSample(ColorMode mode)
    {
        // Right ascension: five a quarter above, five all the way below. Declination the other way round.
        var terminal = Paint([.. Enumerable.Range(0, 10).Select(i => i < 5 ? Sample(i, 0.25, -1) : Sample(i, -1, 0.25))], mode);

        var rows = terminal.Rows();
        var ground = terminal.Buffer.BackAt(20, 3).Style.Background;
        var ink = terminal.Buffer.BackAt(0, Array.FindIndex(rows, r => r.StartsWith("RA Error", StringComparison.Ordinal)) + 1).Style.Foreground;
        foreach (var (axis, up, down) in new[] { ("RA Error (±1.0\")", 0, 5), ("Dec Error (±1.0\")", 5, 0) })
        {
            var heading = Array.FindIndex(rows, r => r.StartsWith(axis, StringComparison.Ordinal));
            heading.ShouldBeGreaterThan(0, $"{axis} in\n{string.Join('\n', rows)}");
            for (var i = 0; i < 5; i++)
            {
                // A quarter of the scale is two eighths of the cell.
                terminal.Buffer.BackAt(up + i, heading + 1).ShouldSatisfyAllConditions(c => c.Glyph.ShouldBe('▂'), c => c.Style.ShouldBe(new VtStyle(ink, ground)));
                terminal.Buffer.BackAt(up + i, heading + 2).ShouldSatisfyAllConditions(c => c.Glyph.ShouldBe(' '), c => c.Style.Background.ShouldBe(ground));
                terminal.Buffer.BackAt(down + i, heading + 1).Glyph.ShouldBe(' ');
                // The whole cell is the bar's.
                terminal.Buffer.BackAt(down + i, heading + 2).ShouldSatisfyAllConditions(c => c.Glyph.ShouldBe(' '), c => c.Style.Background.ShouldBe(ink));
            }
        }
        rows.ShouldAllBe(r => !r.Contains("[7m", StringComparison.Ordinal));
    }

    /// <summary>A small error hangs a little and not a lot: the block glyph is what the bar leaves free of its cell.</summary>
    [Fact]
    public void ABarThatHangsIsAsLongAsOneThatStands()
    {
        var bars = GuiderActions.BuildGuideBars([.. new[] { 0.0, 0.5, 1.0, -0.01, -0.5, -1.0 }.Select((e, i) => Sample(i, e, 0))], 40).ShouldNotBeNull().Ra;

        bars.Above.ShouldBe([1, 4, 8, 0, 0, 0]);
        bars.Below.ShouldBe([0, 0, 0, 1, 4, 8]);
        var rows = Paint([.. new[] { 0.0, 0.5, 1.0, -0.01, -0.5, -1.0 }.Select((e, i) => Sample(i, e, 0))], ColorMode.TrueColor).Rows();
        var heading = Array.FindIndex(rows, r => r.StartsWith("RA Error", StringComparison.Ordinal));
        rows[heading + 1][..3].ShouldBe("▁▄█");
        rows[heading + 2][3..5].ShouldBe("▇▄");
    }

    /// <summary>With NO_COLOR a cell has its glyph and no colours, so a bar below zero stands in its row, as high as its error.</summary>
    [Fact]
    public void WithoutColoursABarBelowZeroShowsItsHeight()
    {
        var rows = Paint([.. new[] { 0.0, 0.5, 1.0, -0.01, -0.5, -1.0 }.Select((e, i) => Sample(i, e, 0))], ColorMode.None).Rows();

        var heading = Array.FindIndex(rows, r => r.StartsWith("RA Error", StringComparison.Ordinal));
        rows[heading + 1][..6].ShouldBe("▁▄█   ");
        rows[heading + 2][..6].ShouldBe("   ▁▄█");
    }

    [Fact]
    public void WithoutTwoSamplesThePlaceSaysSo() =>
        Paint([], ColorMode.TrueColor).Rows().ShouldContain(r => r.StartsWith("No guide data yet", StringComparison.Ordinal));
}

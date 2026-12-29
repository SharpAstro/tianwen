using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The Lights group's panel is Inspect (#1644), driven through <see cref="WorkbenchE2E"/> at DPI 1 and 1.5 on the fake clock: the
/// metrics table with the gate's lines drawn over it, the sort by a header, a blink by key and by Play on fake time (which ends with
/// the panel or a Stop), and a Reject then a Restore that go through the Lib into the project and make the stack step stale and fresh.
/// </summary>
/// <remarks>In the theme collection: the captures apply a palette, which is process-wide state.</remarks>
[Collection(ThemeCollection.Name)]
public sealed class WorkbenchInspectPanelTests : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static OperationCatalog Catalog() => WorkbenchFixtures.CaptureCatalog();

    private static WorkbenchRunner Runner() => new(Catalog());

    // Four lights (the fewest a stack stacks as a group) and a dark, made into a project whose capture folder is the one above its workdir.
    private async Task<(string Capture, string Workdir)> ProjectAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = Path.Combine(_folders.Create("capture-").FullName, "night");
        for (var i = 1; i <= 4; i++)
        {
            WorkbenchSettingsEditTests.WriteFrame(capture, $"light_{i:0000}.fits", FrameType.Light, 60);
        }

        WorkbenchSettingsEditTests.WriteFrame(capture, "dark_0001.fits", FrameType.Dark, 60);
        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        return (capture, WorkbenchProjects.WorkdirOf(capture));
    }

    private static async Task<WorkbenchE2E> OpenLightsAsync(float dpi, string workdir, CancellationToken ct, uint width = 1600, uint height = 1000)
    {
        var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), width, height);
        try
        {
            await e2e.OpenProjectAsync(workdir, ct);
            await e2e.PumpUntilAsync(() => e2e.State.Frames is { Groups.IsEmpty: false }, "the capture folder read", ct);
            e2e.Click(e2e.Region("Frames:Lights"));
            await e2e.PumpUntilAsync(() => e2e.State is { Inspecting: false, Inspection.IsEmpty: false }, "the lights inspected", ct);
            return e2e;
        }
        catch
        {
            await e2e.DisposeAsync();
            throw;
        }
    }

    private static string Joined(WorkbenchE2E e2e) => string.Join(' ', e2e.Texts().Select(static t => t.Text));

    private static InspectedLight Light(string place, float hfd, float fwhm, float ellipticity, int stars, float sky, float guide, FrameRejectReason reasons = FrameRejectReason.Kept,
        InspectedOutcome? outcome = null, HandState hand = HandState.None)
        => new(place, true, hfd, fwhm, ellipticity, stars, sky, float.IsNaN(guide) ? null : new GuidingStats(guide, float.NaN, float.NaN, guide, 100), 0.9f, GradeCause.None,
            reasons, null, hand, outcome ?? (reasons == FrameRejectReason.Kept ? InspectedOutcome.Stacked : InspectedOutcome.LeftOutByGate));

    private static LightInspection Inspection(params InspectedLight[] rows)
        => new("Lights, 60 s, 135 frames", "lights", InspectionBasis.BeforeStacking, [.. rows], new FrameGateLimits(3.10f, 0.280f, 40f, 1.40f, GuidingIsPeak: true), false);

    private static async Task<string> StepKeyAsync(string workdir, CancellationToken ct)
        => (await Runner().StatusAsync(workdir, image: null, ct)).Images.Single().Steps.Single(static step => step.Operation == StackOperation.Id).Key;

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheTableShowsEachLightWithTheGatesLinesAndMarksTheValuesPastThem(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, workdir) = await ProjectAsync();
        await using var e2e = await OpenLightsAsync(dpi, workdir, ct);

        e2e.State.Inspection = [Inspection(
            Light("light_0001.fits", 2.4f, 2.2f, 0.10f, 120, 310f, 0.8f),
            Light("light_0002.fits", 3.9f, 3.6f, 0.12f, 118, 312f, float.NaN, FrameRejectReason.HfdTooBroad),
            Light("light_0003.fits", 2.5f, 2.3f, 0.30f, 20, 305f, 1.9f, FrameRejectReason.EllipticityTooHigh | FrameRejectReason.StarCountTooLow | FrameRejectReason.GuidingTooPoor))];
        e2e.State.NeedsRedraw = true;
        e2e.Frame();

        var text = Joined(e2e);
        // The title is a flow of words, one leaf each.
        e2e.Texts().Select(static t => t.Text.Trim()).ShouldContain("Inspect:");
        foreach (var column in new[] { "File", "HFD", "FWHM", "Ellipticity", "Stars", "Sky", "Guiding", "Grade", "Outcome" })
        {
            text.ShouldContain(column);
        }

        text.ShouldContain("≤ 3.10");
        text.ShouldContain("≥ 40");
        text.ShouldContain("≤ 1.40");
        // The past-the-line mark is a drawn caret beside the cell, never a glyph in a cell (the footer's legend names the mark in prose); the sort arrow in the header is the same icon above the rows.
        var rowsTop = e2e.Texts().First(static t => t.Text == "quality cut").Bounds.Y;
        e2e.Icons().Count(i => i.Kind == Layout.IconKind.CaretUp && i.Bounds.Y > rowsTop).ShouldBe(4, "HFD of light 2, and ellipticity, stars and guiding of light 3, and nothing else, as the gate's reasons say");
        text.ShouldContain("unknown");
        text.ShouldContain("left out by the quality cut");
        // No stack has run (no light has a fate), so a light the cut keeps is kept for the stack, not "stacked".
        text.ShouldContain("kept");
        text.ShouldNotContain("stacked");
    }

    // The run strip under the canvas beside the Inspect panel (the canvas is narrow there) after Grade ran: its texts never overlap and
    // none runs past the window; what does not fit is cut with an ellipsis and on hover, as in the full strip (#2649, seen live on 10P).
    [Fact(Timeout = 120_000)]
    public async Task AColumnNoLightStatesIsNotShownAndTheGuidingHeaderSaysWhatItHolds()
    {
        // Only TianWen's own capture writes the guiding cards: another program's lights read "unknown" down the whole column, which is clutter.
        var ct = TestContext.Current.CancellationToken;
        var (_, workdir) = await ProjectAsync();
        await using var e2e = await OpenLightsAsync(1f, workdir, ct);

        e2e.State.Inspection = [Inspection(
            Light("light_0001.fits", 2.4f, 2.2f, 0.10f, 120, 310f, float.NaN),
            Light("light_0002.fits", 3.9f, 3.6f, 0.12f, 118, 312f, float.NaN, FrameRejectReason.HfdTooBroad))];
        e2e.State.NeedsRedraw = true;
        e2e.Frame();

        var texts = e2e.Texts().Select(static t => t.Text.Trim()).ToArray();
        texts.ShouldNotContain("Guiding", "no light states guiding, so the column is not shown");
        texts.ShouldNotContain("unknown");
        texts.ShouldContain("HFD");

        // One light that states it brings the column back, and its header says what it holds.
        e2e.State.Inspection = [Inspection(
            Light("light_0001.fits", 2.4f, 2.2f, 0.10f, 120, 310f, 0.8f),
            Light("light_0002.fits", 3.9f, 3.6f, 0.12f, 118, 312f, float.NaN, FrameRejectReason.HfdTooBroad))];
        e2e.State.NeedsRedraw = true;
        e2e.Frame();

        e2e.Texts().Select(static t => t.Text.Trim()).ShouldContain("Guiding");
        e2e.Regions().Any(static region => region.Tooltip is { } tip && tip.StartsWith(WorkbenchScreen<RgbaImage>.GuidingWords, StringComparison.Ordinal))
            .ShouldBeTrue("the header's hover says what the column holds");
    }

    [Theory(Timeout = 300_000)]
    [InlineData(1f, 1600u)]
    [InlineData(1.5f, 1600u)]
    [InlineData(1f, 2400u)]
    [InlineData(1.5f, 1280u)]
    public async Task TheRunStripBesideInspectDrawsNoTextOverText(float dpi, uint width)
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, workdir) = await ProjectAsync();
        await using var e2e = await OpenLightsAsync(dpi, workdir, ct, width, 950);
        await e2e.PumpUntilAsync(() => !e2e.Actions.Jobs.IsRunning && !e2e.State.IsReading
            && e2e.State.View?.Reports.SelectMany(static image => image.Steps).FirstOrDefault(static step => step.Operation == GradeOperation.Id)
                is { State: StepState.Kept or StepState.Ran or StepState.Refused }, "the Grade step", ct);
        e2e.State.NeedsRedraw = true;
        e2e.Frame();

        var words = e2e.Actions.LastRun().Words;
        var anchor = e2e.Texts().First(t => t.Text == words).Bounds;
        // The strip starts at its label where the full form is drawn, else at its words; the tree's legend shares the row further left.
        var left = e2e.Texts().Where(static t => t.Text == "Last run:").Select(static t => t.Bounds.X).DefaultIfEmpty(anchor.X).Min();
        var row = e2e.Texts().Where(t => t.Text.Length > 0 && t.Bounds.X >= left - 0.5f
            && t.Bounds.Y < anchor.Y + anchor.Height && anchor.Y < t.Bounds.Y + t.Bounds.Height).ToArray();
        var said = string.Join(" | ", row.Select(static t => $"{t.Text}@{t.Bounds.X:0}+{t.Bounds.Width:0}"));
        row.ShouldContain(t => t.Text == words, said);
        // The words keep room to be read (at least a few letters and the ellipsis), never a sliver beside the bar (26 px, seen live).
        anchor.Width.ShouldBeGreaterThanOrEqualTo(60f * dpi, said);
        foreach (var (text, bounds) in row)
        {
            (bounds.X + bounds.Width).ShouldBeLessThanOrEqualTo(width + 0.5f, $"'{text}' runs past the window: {said}");
            // A text given no room is painted past its box over the next one (the words at 0 wide under the timing, seen at DPI 1.5).
            bounds.Width.ShouldBeGreaterThan(0.5f, $"'{text}' is given no room: {said}");
        }

        for (var i = 0; i < row.Length; i++)
        {
            for (var j = i + 1; j < row.Length; j++)
            {
                var (a, b) = (row[i].Bounds, row[j].Bounds);
                var overlap = Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X);
                overlap.ShouldBeLessThanOrEqualTo(0.5f, $"'{row[i].Text}' and '{row[j].Text}' are drawn over each other");
            }
        }
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task APressOnAHeaderSortsAndASecondPressTurnsItRoundAndAnUnknownValueStaysLast(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, workdir) = await ProjectAsync();
        await using var e2e = await OpenLightsAsync(dpi, workdir, ct);
        e2e.State.Inspection = [Inspection(
            Light("light_0001.fits", 2.4f, 2.2f, 0.10f, 120, 310f, 0.8f),
            Light("light_0002.fits", 3.9f, 3.6f, 0.12f, 118, 312f, float.NaN),
            Light("light_0003.fits", 2.1f, 2.0f, 0.09f, 140, 305f, 0.5f))];
        e2e.State.NeedsRedraw = true;
        e2e.Frame();

        static string[] Order(WorkbenchE2E e2e) => [.. e2e.Actions.InspectedInOrder().Select(static row => row.Place)];
        Order(e2e).ShouldBe(["light_0001.fits", "light_0002.fits", "light_0003.fits"], "by file to begin with");

        e2e.Click(e2e.Region("InspectSort:Hfd"));
        Order(e2e).ShouldBe(["light_0003.fits", "light_0001.fits", "light_0002.fits"], "smallest first");
        e2e.Click(e2e.Region("InspectSort:Hfd"));
        Order(e2e).ShouldBe(["light_0002.fits", "light_0001.fits", "light_0003.fits"], "a second press turns it round");

        e2e.Click(e2e.Region("InspectSort:Guiding"));
        Order(e2e).ShouldBe(["light_0003.fits", "light_0001.fits", "light_0002.fits"], "smallest guiding first, the unknown last");
        e2e.Click(e2e.Region("InspectSort:Guiding"));
        Order(e2e).ShouldBe(["light_0001.fits", "light_0003.fits", "light_0002.fits"], "the unknown stays last when turned round");

        // The rows on the screen follow the order.
        // (the rows show each place without the prefix all three share, so "light_0003.fits" is "0003.fits")
        e2e.Frame();
        var names = e2e.Texts().Where(static t => t.Text is "0001.fits" or "0002.fits" or "0003.fits").OrderBy(static t => t.Bounds.Y).Select(static t => t.Text).ToArray();
        names.ShouldBe(["0001.fits", "0003.fits", "0002.fits"]);
    }

    // The sort caret sits beside its header's name, never over it: sorted by each column in turn, both ways, the header's caret clears every
    // text of the header, and a name the caret narrows is cut only with its whole name on hover. The Outcome header is auto-wide while the
    // others are fixed, and a star-wide name in an auto-wide cell once left the caret no room of its own (it was drawn over the last letter).
    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheSortCaretClearsItsHeadersTextForEveryColumnBothWays(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, workdir) = await ProjectAsync();
        await using var e2e = await OpenLightsAsync(dpi, workdir, ct);
        e2e.State.Inspection = [Inspection(
            Light("light_0001.fits", 2.4f, 2.2f, 0.10f, 120, 310f, 0.8f),
            Light("light_0002.fits", 3.9f, 3.6f, 0.12f, 118, 312f, float.NaN, FrameRejectReason.HfdTooBroad))];
        e2e.State.NeedsRedraw = true;
        e2e.Frame();

        var columns = new[] { InspectColumn.Outcome, InspectColumn.File, InspectColumn.Hfd, InspectColumn.Fwhm, InspectColumn.Ellipticity, InspectColumn.Stars,
            InspectColumn.Sky, InspectColumn.Guiding, InspectColumn.Grade };
        foreach (var column in columns)
        {
            foreach (var descending in new[] { false, true })
            {
                e2e.State.InspectSort = column;
                e2e.State.InspectDescending = descending;
                e2e.State.NeedsRedraw = true;
                e2e.Frame();

                var when = $"sorted by {column}, {(descending ? "largest" : "smallest")} first";
                var header = e2e.Region("InspectSort:" + column);
                var caret = e2e.Icons().Where(i => i.Kind is Layout.IconKind.CaretUp or Layout.IconKind.CaretDown
                    && i.Bounds.X >= header.X - 0.5f && i.Bounds.X + i.Bounds.Width <= header.X + header.Width + 0.5f
                    && i.Bounds.Y >= header.Y - 0.5f && i.Bounds.Y + i.Bounds.Height <= header.Y + header.Height + 0.5f).ToArray();
                caret.Length.ShouldBe(1, $"{when}: the header wears one caret");
                caret[0].Kind.ShouldBe(descending ? Layout.IconKind.CaretDown : Layout.IconKind.CaretUp, when);
                var c = caret[0].Bounds;
                var rowsTop = e2e.Texts().First(static t => t.Text == "quality cut").Bounds.Y;
                // Where the glyphs are drawn, not only the slot: a slot narrower than its glyphs overflows into its neighbour.
                var headerTexts = e2e.Host.Screen.TextGlyphExtents().Where(t => t.Text.Trim().Length > 0 && t.Glyphs.Y < rowsTop).ToArray();
                foreach (var (text, glyphs) in headerTexts)
                {
                    var overlaps = c.X < glyphs.X + glyphs.Width - 0.5f && glyphs.X < c.X + c.Width - 0.5f && c.Y < glyphs.Y + glyphs.Height && glyphs.Y < c.Y + c.Height;
                    overlaps.ShouldBeFalse($"{when}: the caret at {c} is drawn over '{text}', whose glyphs are at {glyphs}");
                }

                // And it marks its own header: the nearest name to its left is this column's, a few pixels away (File's caret once sat at the
                // far end of File's wide cell, by the Outcome header, and read as Outcome's).
                var name = WorkbenchInspectTable.Name(column);
                var before = headerTexts.Where(t => t.Glyphs.X + t.Glyphs.Width <= c.X + 0.5f && t.Glyphs.Y < c.Y + c.Height && c.Y < t.Glyphs.Y + t.Glyphs.Height)
                    .MaxBy(t => t.Glyphs.X + t.Glyphs.Width);
                before.Text.ShouldBe(name, $"{when}: the caret at {c} follows '{before.Text}'");
                (c.X - (before.Glyphs.X + before.Glyphs.Width)).ShouldBeLessThan(6f * dpi, $"{when}: the caret at {c} sits by '{name}' at {before.Glyphs}");

                AssertNothingCutSilently(e2e);
            }
        }
    }

    // The panel's words in reading order; a sentence is a flow of words, one leaf each, so they are joined by single spaces.
    private static string PanelWords(WorkbenchE2E e2e) => System.Text.RegularExpressions.Regex.Replace(e2e.PanelText(), @"\s+", " ");

    // The Grade step grades the lights once (#2649), and Inspect draws from its finding, which comes when it ends. While it
    // runs, the panel says how far it is and that the numbers come at its end, and each light it has not reached reads "grading…"; at the
    // end the line goes and the lights have their numbers. The loading state the UI rules ask to try, through the Lib's own answer, at
    // every size, DPI and palette, cutting nothing silently, and kept (to PILOT_TEST_CAPTURE when set) to be looked at.
    [Theory(Timeout = 120_000)]
    [MemberData(nameof(CaptureCases))]
    public async Task WhileTheGradingRunsInspectSaysHowFarAndThatTheNumbersComeWhenItEndsAndTheLineGoesWithIt(uint width, uint height, float dpi, UiThemeState theme)
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, workdir) = await ProjectAsync();
        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            await WhileTheGradingRunsAsync(width, height, dpi, theme, workdir, ct);
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    private static async Task WhileTheGradingRunsAsync(uint width, uint height, float dpi, UiThemeState theme, string workdir, CancellationToken ct)
    {
        await using var e2e = await OpenLightsAsync(dpi, workdir, ct, width, height);
        // The window's own grading of the three lights ends first, with the inspection it asks at its end, so nothing of it lands over what
        // the test sets.
        await e2e.PumpUntilAsync(() => !e2e.Actions.Jobs.IsRunning && e2e.State.LightReadings.Count == 4 && !e2e.State.Inspecting,
            "the grading and the inspection asked at its end", ct);
        var readings = e2e.State.LightReadings;

        // Mid-run: one light of four graded and no readings yet, and the panel asks the Lib as the first look at the Lights does. A Grade step
        // that is running has no finding in the store yet, so the finding the window's own run kept is held aside until the run's end
        // (Inspect reads a kept finding, and would read past the state this stages).
        var finding = e2e.State.View.ShouldNotBeNull().Image.ShouldNotBeNull().Steps.Single(static step => step.Operation == GradeOperation.Id).Output.ShouldNotBeNull();
        var aside = finding + ".aside";
        File.Move(finding, aside);
        e2e.State.Grading = (1, 4);
        e2e.State.LightReadings = readings.Clear();
        e2e.Actions.RequestInspection();
        await e2e.PumpUntilAsync(() => !e2e.State.Inspecting, "the inspection with no readings", ct);
        e2e.State.Inspection.ShouldHaveSingleItem().Rows.ShouldAllBe(static row => row.Outcome == InspectedOutcome.Unmeasured);
        var words = PanelWords(e2e);
        words.ShouldContain("Grade is running: 1 of 4 lights. The numbers come when it ends.", Case.Sensitive, $"the panel said: {words}");
        // Every row in view (at 1280x800 and DPI 1.5 the list scrolls) says so, by its name's row.
        var rowsShown = e2e.Texts().Count(static t => t.Text.Trim() is "0001.fits" or "0002.fits" or "0003.fits" or "0004.fits");
        rowsShown.ShouldBeGreaterThan(0, $"the panel said: {words}");
        e2e.Texts().Count(static t => t.Text.Trim() == WorkbenchInspectTable.GradingWord).ShouldBe(rowsShown, $"each light the run has not reached says so; the panel said: {words}");
        words.ShouldNotContain("not measured", Case.Sensitive, "a light the run has not reached yet will be measured");
        words.ShouldNotContain("graded once", Case.Sensitive, "Inspect grades nothing itself");
        AssertNothingCutSilently(e2e);
        Keep(e2e, $"workbench-inspect-grading-{width}x{height}-dpi{dpi:0.0}-{theme}");

        // The run's end: its finding in the store, its readings, and the ask it makes. The line goes and every light has its numbers.
        File.Move(aside, finding);
        e2e.State.Grading = (4, 4);
        e2e.State.LightReadings = readings;
        e2e.Actions.RequestInspection();
        await e2e.PumpUntilAsync(() => !e2e.State.Inspecting, "the inspection with the readings", ct);
        e2e.State.Inspection.ShouldHaveSingleItem().Rows.ShouldAllBe(static row => row.Measured);
        words = PanelWords(e2e);
        words.ShouldNotContain("Grade is running", Case.Sensitive, $"the run has ended; the panel said: {words}");
        words.ShouldNotContain("The numbers come", Case.Sensitive);
        e2e.Texts().ShouldNotContain(static t => t.Text.Trim() == WorkbenchInspectTable.GradingWord, "every light has its numbers");
        AssertNothingCutSilently(e2e);
        Keep(e2e, $"workbench-inspect-graded-{width}x{height}-dpi{dpi:0.0}-{theme}");
    }

    // R3.6: the grading line is drawn only where it is true: not beside a refusal that leaves the table empty, and not for groups that wait on no grading
    // (one the stack answered for, one left out whole as a ghost group is, which has no manifest and so reads before a stack).
    [Fact]
    public void TheGradingLineIsNotDrawnBesideARefusalOrForGroupsThatWaitOnNoGrading()
    {
        (int Done, int Total) running = (1, 4);
        static InspectedLight Light(InspectedOutcome outcome)
            => new("a.fits", outcome != InspectedOutcome.Unmeasured, 2f, 2f, 0.1f, 100, 300f, null, 1f, GradeCause.None, FrameRejectReason.Kept, null, HandState.None, outcome);
        static LightInspection Group(InspectionBasis basis, InspectedOutcome outcome)
            => new("g", "g", basis, [Light(outcome)], FrameGateLimits.None, false);

        WorkbenchInspectTable.GradingLineFor(running, [], null).ShouldNotBeNull("nothing is shown yet and nothing says why");
        WorkbenchInspectTable.GradingLineFor(running, [], "the capture folder is gone").ShouldBeNull("a refusal says why the table is empty");
        WorkbenchInspectTable.GradingLineFor(running, [Group(InspectionBasis.BeforeStacking, InspectedOutcome.Unmeasured)], null).ShouldNotBeNull();
        WorkbenchInspectTable.GradingLineFor(running, [Group(InspectionBasis.BeforeStacking, InspectedOutcome.GroupTooSmall)], null).ShouldBeNull("a ghost group waits on no grading");
        WorkbenchInspectTable.GradingLineFor(running, [Group(InspectionBasis.AfterStacking, InspectedOutcome.Stacked)], null).ShouldBeNull();
        WorkbenchInspectTable.GradingLineFor((4, 4), [Group(InspectionBasis.BeforeStacking, InspectedOutcome.Unmeasured)], null).ShouldBeNull("the run has ended");
    }

    [Fact(Timeout = 120_000)]
    public async Task TheBlinkStepsByKeyAndWrapsAndShowsTheCurrentLightOnTheCanvas()
    {
        var ct = TestContext.Current.CancellationToken;
        var (capture, workdir) = await ProjectAsync();
        await using var e2e = await OpenLightsAsync(1f, workdir, ct);
        var order = e2e.Actions.InspectedInOrder().Select(static row => row.Place).ToArray();
        order.Length.ShouldBe(4);

        e2e.Host.HandleKeyDown(new InputEvent.KeyDown(InputKey.Right, InputModifier.None));
        e2e.Frame();
        e2e.State.InspectCurrent.ShouldBe(order[0], "with none current, forward starts at the first");
        e2e.Host.HandleKeyDown(new InputEvent.KeyDown(InputKey.Right, InputModifier.None));
        e2e.State.InspectCurrent.ShouldBe(order[1]);
        e2e.Host.HandleKeyDown(new InputEvent.KeyDown(InputKey.Left, InputModifier.None));
        e2e.Host.HandleKeyDown(new InputEvent.KeyDown(InputKey.Left, InputModifier.None));
        e2e.State.InspectCurrent.ShouldBe(order[^1], "back from the first wraps to the last");
        e2e.State.InspectSelected.ShouldBe([order[^1]]);
        e2e.State.PreviewFrame.ShouldNotBeNull().ShouldEndWith(order[^1]);
        Path.GetDirectoryName(e2e.State.PreviewFrame).ShouldBe(capture, "the canvas shows the capture's own file, which is never written");
    }

    [Fact(Timeout = 120_000)]
    public async Task PlayStepsOnTheFakeClockAndAStopAndTheEndOfThePanelBothEndIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, workdir) = await ProjectAsync();
        await using var e2e = await OpenLightsAsync(1f, workdir, ct);
        var order = e2e.Actions.InspectedInOrder().Select(static row => row.Place).ToArray();
        e2e.Clock.ExternalTimePump = true;

        e2e.Click(e2e.Region("InspectPlay"));
        e2e.State.BlinkPlaying.ShouldBeTrue();
        e2e.State.InspectCurrent.ShouldBeNull("a Play waits one interval before its first step");
        Joined(e2e).ShouldContain("■ Stop");

        for (var step = 0; step < 4; step++)
        {
            await e2e.PumpFramesUntilAsync(() => e2e.Clock.WaiterCount == 1, "the blink parked on its sleep", ct);
            var before = e2e.State.InspectCurrent;
            e2e.Clock.Advance(WorkbenchActions.BlinkInterval);
            await e2e.PumpFramesUntilAsync(() => e2e.State.InspectCurrent != before, $"step {step + 1} of the blink", ct);
            e2e.State.InspectCurrent.ShouldBe(order[step % order.Length], $"step {step + 1} shows the next light in the shown order, wrapping at the end");
        }

        // A Stop ends it and leaves the light shown.
        var shown = e2e.State.InspectCurrent;
        e2e.Click(e2e.Region("InspectStop"));
        e2e.State.BlinkPlaying.ShouldBeFalse();
        await e2e.PumpFramesUntilAsync(() => e2e.Clock.WaiterCount == 0, "the blink to end", ct);
        e2e.State.InspectCurrent.ShouldBe(shown);

        // Played again, it ends with the panel: another group is chosen and nothing is left waiting.
        e2e.Click(e2e.Region("InspectPlay"));
        await e2e.PumpFramesUntilAsync(() => e2e.Clock.WaiterCount == 1, "the second play parked", ct);
        e2e.Click(e2e.Region("Frames:Darks"));
        e2e.State.BlinkPlaying.ShouldBeFalse("choosing another group ends the blink");
        // Waited on the tracker, not on the clock (#2640): the sleep leaves the clock's waiters in its own finally, a few
        // continuations before the blink's task completes, and a frame drops a finished task from the tracker only
        // after it completed. A blink that never ended would still fail here, as the pump's timeout.
        await e2e.PumpFramesUntilAsync(
            () => e2e.Clock.WaiterCount == 0 && !e2e.Tracker.PendingDescriptions.Any(static each => each.Contains("Blink", StringComparison.Ordinal)),
            "the blink to end with the panel and leave the tracker", ct);
        e2e.Tracker.PendingDescriptions.ShouldNotContain(static each => each.Contains("Blink", StringComparison.Ordinal));
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task RejectThenRestoreGoThroughTheLibIntoTheProjectAndTheStackStepGoesStaleAndFresh(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (capture, workdir) = await ProjectAsync();
        var original = await StepKeyAsync(workdir, ct);
        var framesBefore = Directory.EnumerateFiles(capture, "*", SearchOption.TopDirectoryOnly).Select(static path => (path, File.GetLastWriteTimeUtc(path))).ToArray();
        await using var e2e = await OpenLightsAsync(dpi, workdir, ct);

        // Nothing is selected, so Reject says why it cannot act, and a press changes nothing.
        e2e.Actions.RejectWaits.ShouldNotBeNull();
        e2e.Click(e2e.Region("Inspect:light_0002.fits"));
        e2e.State.InspectSelected.ShouldBe(["light_0002.fits"], "a click selects the one light");
        e2e.Actions.RejectWaits.ShouldBeNull();

        e2e.Click(e2e.Region("InspectReject"));
        await e2e.PumpUntilAsync(() => e2e.State.Inspection.SelectMany(static g => g.Rows).Any(static r => r.Hand == HandState.Rejected), "the reject to show", ct);
        (await StepKeyAsync(workdir, ct)).ShouldNotBe(original, "the hand reject is part of the stack step's key, so the step is stale");
        e2e.State.Inspection.SelectMany(static g => g.Rows).Single(static r => r.Place == "light_0002.fits").Outcome.ShouldBe(InspectedOutcome.LeftOutByHand);
        Joined(e2e).ShouldContain("left out by you");
        e2e.Actions.RejectWaits.ShouldNotBeNull("a light left out by hand cannot be rejected again");
        e2e.Actions.RestoreWaits.ShouldBeNull();

        e2e.Click(e2e.Region("InspectRestore"));
        await e2e.PumpUntilAsync(() => e2e.State.Inspection.SelectMany(static g => g.Rows).All(static r => r.Hand == HandState.None), "the restore to show", ct);
        (await StepKeyAsync(workdir, ct)).ShouldBe(original, "taking the reject back leaves the stack step as it was");

        Directory.EnumerateFiles(capture, "*", SearchOption.TopDirectoryOnly).Select(static path => (path, File.GetLastWriteTimeUtc(path))).ToArray()
            .ShouldBe(framesBefore, "the capture folder was only read");
    }

    [Fact(Timeout = 120_000)]
    public async Task ShiftAndCtrlExtendTheSelectionAndAPlainClickTakesItBackToOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, workdir) = await ProjectAsync();
        await using var e2e = await OpenLightsAsync(1f, workdir, ct);

        e2e.Actions.SelectInspected("light_0001.fits", InputModifier.None);
        e2e.Actions.SelectInspected("light_0003.fits", InputModifier.Shift);
        e2e.State.InspectSelected.ShouldBe(["light_0001.fits", "light_0002.fits", "light_0003.fits"], "Shift selects the range");
        e2e.Actions.SelectInspected("light_0002.fits", InputModifier.Ctrl);
        e2e.State.InspectSelected.ShouldBe(["light_0001.fits", "light_0003.fits"], "Ctrl takes one off");
        e2e.Actions.SelectInspected("light_0002.fits", InputModifier.None);
        e2e.State.InspectSelected.ShouldBe(["light_0002.fits"]);
    }

    // 135 lights with long names, some past the lines, some with no guiding stated.
    private static LightInspection BigInspection()
    {
        var rows = Enumerable.Range(1, 135).Select(n =>
        {
            var place = $"night_{((n - 1) / 45) + 1}/10PTempel2_ASI2600MC_IDAS-LPS-D3_light_60s_gain100_-5C_{n:0000}.fits";
            var hfd = 2.2f + ((n % 17) * 0.07f);
            var ellipticity = 0.08f + ((n % 11) * 0.02f);
            var stars = 90 + ((n % 23) * 3) - (n % 29 == 0 ? 70 : 0);
            var guide = n % 7 == 0 ? float.NaN : 0.6f + ((n % 13) * 0.1f);
            var reasons = FrameRejectReason.Kept;
            if (hfd > 3.10f)
            {
                reasons |= FrameRejectReason.HfdTooBroad;
            }

            if (ellipticity > 0.28f)
            {
                reasons |= FrameRejectReason.EllipticityTooHigh;
            }

            if (stars < 40)
            {
                reasons |= FrameRejectReason.StarCountTooLow;
            }

            if (!float.IsNaN(guide) && guide > 1.40f)
            {
                reasons |= FrameRejectReason.GuidingTooPoor;
            }

            var hand = n == 4 ? HandState.Rejected : n == 5 ? HandState.Kept : HandState.None;
            var outcome = hand == HandState.Rejected ? InspectedOutcome.LeftOutByHand : hand == HandState.Kept ? InspectedOutcome.KeptByHand
                : reasons == FrameRejectReason.Kept ? InspectedOutcome.Stacked : InspectedOutcome.LeftOutByGate;
            return Light(place, hfd, hfd * 0.93f, ellipticity, stars, 300f + n, guide, reasons & ~(hand == HandState.Kept ? reasons : 0), outcome, hand);
        }).ToArray();
        return Inspection(rows);
    }

    private static void AssertNothingCutSilently(WorkbenchE2E e2e)
    {
        var regions = e2e.Regions();
        foreach (var (full, shown, bounds) in e2e.Host.Screen.CutTexts())
        {
            // At the text's middle across, anywhere down it: a row on the list's edge is clipped by the scroll, its hover region with it, so
            // the part of the text the pointer can reach is what must say the whole text.
            var cx = bounds.X + (bounds.Width / 2f);
            regions.Where(r => cx >= r.X && cx <= r.X + r.Width && r.Y < bounds.Y + bounds.Height && r.Y + r.Height > bounds.Y && r.Tooltip is not null)
                .ShouldContain(r => r.Tooltip!.Contains(full, StringComparison.Ordinal), $"'{full}' is shown as '{shown}' in {bounds} and carries its whole text on hover");
        }
    }

    private static void Keep(WorkbenchE2E e2e, string name)
    {
        var to = Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE");
        if (string.IsNullOrEmpty(to) && Environment.GetEnvironmentVariable("TIANWEN_KEEP_TEST_OUTPUT") != "1")
        {
            return;
        }

        var surface = e2e.Renderer.Surface;
        var folder = string.IsNullOrEmpty(to) ? AppContext.BaseDirectory : to;
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, name + ".png"), Helpers.DisplayImageWriter.EncodePng(surface.Pixels, (int)surface.Width, (int)surface.Height));
    }

    public static TheoryData<uint, uint, float, UiThemeState> CaptureCases
    {
        get
        {
            var data = new TheoryData<uint, uint, float, UiThemeState>();
            foreach (var theme in new[] { UiThemeState.Light, UiThemeState.Dark, UiThemeState.Night })
            {
                data.Add(1280, 800, 1f, theme);
                data.Add(2000, 1100, 1f, theme);
                data.Add(1280, 800, 1.5f, theme);
            }

            return data;
        }
    }

    // The panel's texts (between the tree and the canvas, under the toolbar) against the fill beside each, at the floor of the palette: 4.5 to
    // 1, Night 3 to 1 (judged at night). Each kind of cell is named, so a miss says which. The toolbar's own words are not among them: at
    // 1.5 dpi its view switch stands right above the panel, and a segment with nothing to show is dim on purpose (3 to 1, DIR.Lib's rule).
    private static void PanelTextsMeetContrast(WorkbenchE2E e2e, UiThemeState theme, string when)
    {
        var floor = theme == UiThemeState.Night ? 3.0 : 4.5;
        var panel = e2e.Host.Screen.PanelRect;
        var surface = e2e.Renderer.Surface;
        var kinds = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach (var (text, bounds, ink) in e2e.TextInks().Where(t => t.Text.Trim().Length > 0 && t.Bounds.Width > 0
            && t.Bounds.X >= panel.X && t.Bounds.X + t.Bounds.Width <= panel.X + panel.Width
            && t.Bounds.Y >= panel.Y && t.Bounds.Y + t.Bounds.Height <= panel.Y + panel.Height))
        {
            var (fx, fy) = (Math.Max(0, (int)bounds.X - 2), (int)(bounds.Y + (bounds.Height / 2f)));
            if (fy < 0 || fy >= (int)surface.Height || fx >= (int)surface.Width)
            {
                continue; // a row scrolled out of the panel is not drawn
            }

            var fill = WorkbenchCaptureTests.PixelAt(e2e, fx, fy);
            WorkbenchCaptureTests.Contrast(ink, fill).ShouldBeGreaterThanOrEqualTo(floor, $"{when}, {theme}: '{text}' against the fill it is drawn on ({fill})");
            kinds.Add(text.Trim() switch
            {
                "-" or "unknown" or "not measured" or WorkbenchInspectTable.GradingWord => "dim",
                "HFD" or "FWHM" or "Stars" or "Sky" or "Guiding" or "Grade" or "Outcome" or "File" => "header",
                var t when t.StartsWith("left out", StringComparison.Ordinal) || t is "stacked" or "kept" || t.StartsWith("put back", StringComparison.Ordinal) => "outcome",
                _ when ink == GuiTheme.Palette.Warn => "warned",
                _ => "other",
            });
        }

        new[] { "dim", "header", "outcome", "warned" }.Where(kind => !kinds.Contains(kind)).ShouldBeEmpty($"{when}: every kind of cell was measured");
    }

    // 135 lights with long names in every palette at both sizes and at DPI 1.5: nothing is cut without its whole text on hover, and
    // the capture is kept (to PILOT_TEST_CAPTURE when set) to be looked at.
    [Theory(Timeout = 180_000)]
    [MemberData(nameof(CaptureCases))]
    public async Task ThePanelWithManyLightsIsCapturedInEveryPaletteAndCutsNothingSilently(uint width, uint height, float dpi, UiThemeState theme)
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, workdir) = await ProjectAsync();
        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            await using var e2e = await OpenLightsAsync(dpi, workdir, ct, width, height);
            e2e.State.Inspection = [BigInspection()];
            e2e.Actions.SelectInspected("night_1/10PTempel2_ASI2600MC_IDAS-LPS-D3_light_60s_gain100_-5C_0002.fits", InputModifier.None);
            e2e.Actions.SelectInspected("night_1/10PTempel2_ASI2600MC_IDAS-LPS-D3_light_60s_gain100_-5C_0004.fits", InputModifier.Shift);
            e2e.State.NeedsRedraw = true;
            e2e.Frame();
            Keep(e2e, $"workbench-inspect-{width}x{height}-dpi{dpi:0.0}-{theme}");
            AssertNothingCutSilently(e2e);
            e2e.Icons().ShouldContain(static i => i.Kind == Layout.IconKind.CaretUp, "the past-the-line mark is a drawn caret");

            // Every text of the panel against the pixel it is drawn on: the header cells on the header's fill, the warned cells and the
            // outcome words, the dim "-" and "unknown" cells, the selected rows, and a row under the pointer.
            PanelTextsMeetContrast(e2e, theme, "at rest");
            // The first row, never selected here and always in view at every size.
            var hovered = e2e.Region("Inspect:night_1/10PTempel2_ASI2600MC_IDAS-LPS-D3_light_60s_gain100_-5C_0001.fits");
            e2e.Host.HandlePointer(new InputEvent.MouseMove(hovered.X + (hovered.Width / 2f), hovered.Y + (hovered.Height / 2f)));
            e2e.Frame();
            PanelTextsMeetContrast(e2e, theme, "a row hovered");
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }
}

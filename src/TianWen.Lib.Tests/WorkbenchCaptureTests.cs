using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;
using TianWen.UI.Abstractions;
using Xunit;
using Xunit.Sdk;

namespace TianWen.Lib.Tests;

/// <summary>
/// <c>tianwen-edit</c>'s guided screen looked at, not only asserted (#1642, W2): a long edit list, step titles that need an
/// ellipsis, a refused step with its reason selected, a long command line and a run's lines in the job strip, at 1280 x 800 and
/// 2000 x 1100 in the standard (Dark) and Night palettes and once at DPI 1.5. Each render is kept as a PNG under
/// <c>TIANWEN_KEEP_TEST_OUTPUT=1</c>, beside the test binary, to be looked at against the UI checklist.
/// </summary>
/// <remarks>
/// In the theme collection: it applies a palette, which is process-wide state (<c>ThemeCollectionSourceTests</c>).
/// </remarks>
[Collection(ThemeCollection.Name)]
public sealed class WorkbenchCaptureTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _folders = new();
    private readonly AddOperation _add = new("add");
    // The same arithmetic under other names, so the capture's tree reads as a workflow and not one step repeated.
    private readonly AddOperation _addBlack = new("add-black", title: "Raise the black level");
    private readonly AddOperation _addSky = new("add-sky", title: "Add a sky offset");
    private readonly ServedOperation _served = new();
    private readonly LongOperation _gradient = new("gradient",
        "Estimate and remove the background gradient and the vignetting from every channel of the frame", gated: true);
    private readonly LongOperation _fit = new("fit", "Fit the red and the blue channel to the median of the green channel");
    private readonly LongOperation _deconvolve = new("deconvolve", "Deconvolve the stars with the point spread function measured on this telescope");

    public void Dispose() => _folders.Dispose();

    private OperationCatalog Catalog() => new([_add, _addBlack, _addSky, _served, _gradient, _fit, _deconvolve]);

    private WorkbenchRunner Runner() => new(Catalog());

    private static JsonObject Amount(float amount) => new() { ["amount"] = amount };

    // Fourteen steps: two adds, the gated gradient (index 2), a fit, a served step, an add, a deconvolution, an add, an operation
    // this computer does not know (index 8, refused) and five more behind it (blocked).
    private async Task<string> ProjectAsync(CancellationToken ct)
    {
        var folder = _folders.Create("workbench-capture-with-a-realistically-long-folder-name-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        ProjectEdit[] edits =
        [
            WorkbenchFixtures.Edit("add", Amount(1)), WorkbenchFixtures.Edit("add-black", Amount(2)), WorkbenchFixtures.Edit("gradient"),
            WorkbenchFixtures.Edit("fit"), WorkbenchFixtures.Edit("served"), WorkbenchFixtures.Edit("add-sky", Amount(3)),
            WorkbenchFixtures.Edit("deconvolve"), WorkbenchFixtures.Edit("add", Amount(4)),
            WorkbenchFixtures.Edit("narrowband-combination-from-a-newer-version"),
            WorkbenchFixtures.Edit("add-black", Amount(5)), WorkbenchFixtures.Edit("add-sky", Amount(6)), WorkbenchFixtures.Edit("fit"),
            WorkbenchFixtures.Edit("add", Amount(7)), WorkbenchFixtures.Edit("deconvolve"),
        ];
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master, edits)), ct);
        return folder;
    }

    public static TheoryData<uint, uint, float, UiThemeState, string> Cases => new()
    {
        { 1280, 800, 1f, UiThemeState.Dark, "refused" },
        { 1280, 800, 1f, UiThemeState.Night, "refused" },
        { 2000, 1100, 1f, UiThemeState.Dark, "refused" },
        { 2000, 1100, 1f, UiThemeState.Night, "refused" },
        { 2000, 1100, 1.5f, UiThemeState.Dark, "refused" },
        { 1280, 800, 1f, UiThemeState.Dark, "running" },
        { 1280, 800, 1f, UiThemeState.Night, "running" },
        { 2000, 1100, 1f, UiThemeState.Dark, "running" },
        { 2000, 1100, 1f, UiThemeState.Night, "running" },
        { 2000, 1100, 1.5f, UiThemeState.Dark, "running" },
        { 1280, 800, 1f, UiThemeState.Dark, "result" },
        { 1280, 800, 1f, UiThemeState.Night, "comparison" },
        { 2000, 1100, 1f, UiThemeState.Dark, "comparison" },
        { 2000, 1100, 1f, UiThemeState.Night, "result" },
        { 1280, 800, 1f, UiThemeState.Light, "refused" },
        { 2000, 1100, 1f, UiThemeState.Light, "running" },
        { 2000, 1100, 1f, UiThemeState.Light, "comparison" },
    };

    [Theory(Timeout = 180_000)]
    [MemberData(nameof(Cases))]
    public async Task TheGuidedScreenCutsNothingSilentlyMeetsContrastAndKeepsOneHeightAndOneMiddle(
        uint width, uint height, float dpi, UiThemeState theme, string scenario)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync(ct);
        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), width, height);
            e2e.Viewer.PaintsPicture = true;
            await e2e.OpenProjectAsync(folder, ct);
            var cells = e2e.StepCells();
            cells.Length.ShouldBe(14, "the whole edit list is on the bar");

            if (scenario == "refused")
            {
                e2e.Click(cells[8]);
                var steps = e2e.State.View!.Image!.Steps;
                steps[8].State.ShouldBe(StepState.Refused);
                steps[8].Message.ShouldNotBeNullOrWhiteSpace();

                // The capture is of the settled screen: the plan read has landed, so the offer says it cannot run (the toolbar's Run is
                // dimmed with that reason on hover).
                await e2e.PumpUntilAsync(
                    () => e2e.Actions.RunToHereOffer().Label.StartsWith("Cannot run to here", StringComparison.Ordinal),
                    "the refused step's run offer saying it cannot run", ct);
                e2e.Actions.RunToHereOffer().CanRun.ShouldBeFalse("a refused step offers no run");
            }
            else if (scenario is "result" or "comparison")
            {
                // Run to step 3 with the gate open, so steps 1 to 3 are kept (a tick), then look at step 2's result or comparison.
                _gradient.Release.TrySetResult();
                e2e.Click(cells[2]);
                await e2e.PumpUntilAsync(
                    () => e2e.Texts().Any(static t => t.Text.StartsWith("▶ Run", StringComparison.Ordinal)), "the run button for step 3", ct);
                e2e.ClickRun();
                await e2e.PumpFramesUntilAsync(
                    () => !e2e.Actions.Jobs.IsRunning && e2e.Actions.Jobs.State.Outcome is WorkbenchJobOutcome.Finished
                        && e2e.State.View!.Image!.Steps[2].State is StepState.Kept, "step 3 kept", ct);
                e2e.Click(cells[1]);
                await e2e.PumpFramesUntilAsync(() => e2e.Actions.ViewOffer() is { ResultOffered: true, ComparisonOffered: true },
                    "step 2's result and comparison offered", ct);
                e2e.Click(e2e.Region(scenario == "result" ? "View:Result" : "View:Comparison"));
                e2e.Actions.EffectiveView().ShouldBe(scenario == "result" ? WorkbenchViewKind.Result : WorkbenchViewKind.Comparison);
            }
            else
            {
                e2e.Click(cells[2]);
                await e2e.PumpUntilAsync(
                    () => e2e.Texts().Any(static t => t.Text.StartsWith("▶ Run", StringComparison.Ordinal)), "the run button for step 3", ct);
                e2e.ClickRun();
                await e2e.PumpFramesUntilAsync(
                    () => _gradient.Started.Task.IsCompleted && e2e.Actions.Jobs.State.Fraction is not null, "the gradient at its gate", ct);
                // During a run the painted Run button is not the accent, and says why on hover; once the run has ended (below, after
                // the capture) it is the accent again. There is one Run: the empty canvas no longer carries a second.
                e2e.Frame();
                var runs = RunButtons(e2e);
                runs.Length.ShouldBe(1, "the toolbar's Run is the only Run");
                foreach (var run in runs)
                {
                    Same(e2e.FillBesideLabel(run), GuiTheme.GoButtonBg).ShouldBeFalse($"'{run}': a run is going, so no Run is the accent");
                    e2e.TooltipAt(run).ShouldBe("A run is going: the next one can start when it ends");
                }
            }

            Keep(e2e, $"workbench-{scenario}-{width}x{height}-{theme}-dpi{dpi:0.0}");
            try
            {
                NothingIsCutSilently(e2e);
                StepWordsAndMarksMeetContrast(e2e, theme);
                ControlsShareOneHeightAndOneMiddle(e2e);
                NothingIsCutAtThePanelsEdge(e2e);
                if (scenario == "running")
                {
                    // The run ends; a step that will still run (step 4, after the kept step 3) offers its one Run as the accent again.
                    _gradient.Release.TrySetResult();
                    // Settled, not only ended: when the run stops, its closing step (WorkbenchActions.Settled) is still to be queued
                    // or its re-read of the project is in flight, and either turns the offer off for a while. A wait for no run alone
                    // returned with the workbench busy in every one of 90 local runs, so the colour below could be read in that window.
                    await e2e.PumpUntilAsync(() => !e2e.Actions.Jobs.IsRunning && e2e.State.Plan is not null && !e2e.State.IsReading,
                        "the run to end and the bar to show the runner's answer", ct);
                    e2e.Click(e2e.StepCells()[3]);
                    await e2e.PumpUntilAsync(() => e2e.Actions.RunToHereOffer().CanRun && RunButtons(e2e).Length == 1,
                        "step 4's run offered on the toolbar", ct);
                    foreach (var run in RunButtons(e2e))
                    {
                        Same(e2e.FillBesideLabel(run), GuiTheme.GoButtonBg).ShouldBeTrue($"'{run}': no run is going, so the Run is the accent");
                    }
                }
            }
            finally
            {
                _gradient.Release.TrySetResult();
            }
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    public static TheoryData<float, UiThemeState> PlayMarkCases => new()
    {
        { 1f, UiThemeState.Dark },
        { 1f, UiThemeState.Light },
        { 1f, UiThemeState.Night },
        { 1.5f, UiThemeState.Dark },
        { 1.5f, UiThemeState.Light },
    };

    // A row's ▶ as a person sees it, read off the painted pixels. It is on the selected row and on the one under the pointer, and until
    // 2026-12-23 that one was painted in the button's ink on the row's own fill: almost black on the dark panel, seen only once the pointer
    // was on the mark itself.
    [Theory(Timeout = 120_000)]
    [MemberData(nameof(PlayMarkCases))]
    public async Task TheRowsPlayMarkStandsOffWhatItIsDrawnOnWhereverThePointerIs(float dpi, UiThemeState theme)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync(ct);
        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), 1280, 800);
            await e2e.OpenProjectAsync(folder, ct);
            e2e.Click(e2e.StepCells()[0]);
            await e2e.PumpUntilAsync(() => e2e.State.Plan is { Index: 0 } && e2e.Actions.RunWaits is null, "step 1 selected, with a run on offer", ct);
            var selected = e2e.Region(WorkbenchScreen<RgbaImage>.PlayHitPrefix + "m:0");
            var other = e2e.Region(WorkbenchScreen<RgbaImage>.PlayHitPrefix + "m:1");

            // The contrast of the slot's middle, which is inside the mark, with the fill just under the slot's top edge, which is above it.
            double MarkOn(RectF32 slot, RGBAColor32 expected, string what)
            {
                var fill = e2e.PixelAt(slot.X + (slot.Width / 2f), slot.Y + 2f);
                Same(fill, expected).ShouldBeTrue($"{what}: the fill is {fill.Red},{fill.Green},{fill.Blue}, not {expected.Red},{expected.Green},{expected.Blue}");
                return Contrast(e2e.PixelAt(slot.X + (slot.Width / 2f), slot.Y + (slot.Height / 2f)), fill);
            }

            void PointAt(RectF32 rect, float along, string name)
            {
                e2e.Host.HandlePointer(new InputEvent.MouseMove(rect.X + (rect.Width * along), rect.Y + (rect.Height / 2f)));
                e2e.Frame();
                Keep(e2e, $"workbench-play-mark-{name}-{theme}-dpi{dpi:0.0}");
            }

            PointAt(e2e.Host.Screen.CanvasRect, 0.5f, "rest");
            MarkOn(selected, GuiTheme.GoButtonBg, "the selected row").ShouldBeGreaterThanOrEqualTo(3.0);
            MarkOn(other, GuiTheme.Palette.PanelBg, "a row that is neither selected nor under the pointer").ShouldBe(1.0, 0.001, "it shows no mark");

            PointAt(e2e.StepCells()[1], 0.3f, "row");
            MarkOn(other, GuiTheme.Hover(GuiTheme.Palette.PanelBg), "the row under the pointer").ShouldBeGreaterThanOrEqualTo(3.0);

            PointAt(other, 0.5f, "mark");
            MarkOn(other, GuiTheme.GoButtonBg, "the mark under the pointer").ShouldBeGreaterThanOrEqualTo(3.0);
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    // The list's rows are arranged above its top edge once it is scrolled, behind the header. The mark was painted after the whole tree and so
    // outside the list's clip: with the pointer on the header, the ▶ of the row behind it stood on the header's own controls.
    [Fact(Timeout = 120_000)]
    public async Task ARowScrolledOutOfTheTreeShowsNoPlayMarkOnTheHeaderAboveIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync(ct);
        // So low that the fourteen steps do not fit.
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog(), 1280, 400);
        await e2e.OpenProjectAsync(folder, ct);
        await e2e.PumpUntilAsync(() => e2e.Actions.RunWaits is null, "a run on offer", ct);
        var slot = e2e.Region(WorkbenchScreen<RgbaImage>.PlayHitPrefix + "m:0");
        // The list's first line; what lies above it, less the list's own padding, is the header.
        var header = (int)e2e.Texts().Single(static t => t.Text == "FRAMES").Bounds.Y - 8;

        // The window above the list, as far right as the marks go, with the pointer in their column this far above the list. The header has
        // controls that light under the pointer, so each place is compared with itself.
        byte[] HeaderWithThePointer(int above)
        {
            e2e.Host.HandlePointer(new InputEvent.MouseMove(slot.X + (slot.Width / 2f), header - above));
            e2e.Frame();
            var surface = e2e.Renderer.Surface;
            var width = (int)(slot.X + slot.Width);
            var pixels = new byte[header * width * 4];
            for (var y = 0; y < header; y++)
            {
                surface.Pixels.AsSpan(y * (int)surface.Width * 4, width * 4).CopyTo(pixels.AsSpan(y * width * 4));
            }

            return pixels;
        }

        int[] places = [10, 20, 30, 40];
        var before = places.Select(HeaderWithThePointer).ToList();
        e2e.Host.HandlePointer(new InputEvent.Scroll(-10_000f, slot.X - 40f, slot.Y));
        e2e.Frame();
        e2e.Regions().Any(static r => r.Result is HitResult.ButtonHit { Action: "Step:0" }).ShouldBeFalse("premise: the list is scrolled and its first steps lie behind the header");

        foreach (var (place, unscrolled) in places.Zip(before))
        {
            HeaderWithThePointer(place).AsSpan().SequenceEqual(unscrolled).ShouldBeTrue($"the pointer {place} px above the list: the header is as it was before the list was scrolled");
        }
    }

    public static TheoryData<uint, uint, UiThemeState, string> PanelCases => new()
    {
        { 1280, 800, UiThemeState.Light, "settings" },
        { 1280, 800, UiThemeState.Dark, "settings" },
        { 2000, 1100, UiThemeState.Night, "settings" },
        { 1280, 800, UiThemeState.Light, "frames" },
        { 1280, 800, UiThemeState.Dark, "frames" },
        { 2000, 1100, UiThemeState.Night, "frames" },
        { 1280, 800, UiThemeState.Light, "stack" },
        { 1280, 800, UiThemeState.Dark, "stack" },
        { 2000, 1100, UiThemeState.Night, "stack" },
    };

    // The panel beside the tree as controls (#2553 section 3): a step with a checkbox, a dropdown and fields of every kind, the Stack step's own
    // settings, which are the longest list there is, and a frame group's file list with its kind dropdowns, with the capture's groups read. The PNGs are kept for a look; the checks are that nothing is cut
    // silently (the whole text is on hover) and that no word of the panel runs past its edge.
    [Theory(Timeout = 180_000)]
    [MemberData(nameof(PanelCases))]
    public async Task ThePanelsControlsAndFileListCutNothingSilently(uint width, uint height, UiThemeState theme, string scenario)
    {
        var ct = TestContext.Current.CancellationToken;
        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            var catalog = new OperationCatalog([new KnobOperation(), new CalibrateOperation(), new GradeOperation(), new StackOperation()]);
            string folder;
            if (scenario == "settings")
            {
                folder = _folders.Create("workbench-settings-capture-").FullName;
                var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
                await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master,
                    WorkbenchFixtures.Edit(KnobOperation.Id, new JsonObject { ["flag"] = true, ["mode"] = "Thorough", ["count"] = 12, ["extra"] = 0.25 }),
                    WorkbenchFixtures.Edit(KnobOperation.Id))), ct);
            }
            else
            {
                var capture = Path.Combine(_folders.Create("capture-").FullName, "10p_tempel_night_with_a_long_folder_name");
                for (var i = 1; i <= 6; i++)
                {
                    WorkbenchSettingsEditTests.WriteFrame(capture, $"10PTempel2_ASI2600MC_IDAS-LPS-D3_light_60s_gain100_-5C_000{i}.fits", FrameType.Light, 60);
                }

                WorkbenchSettingsEditTests.WriteFrame(capture, "dark_60s_-5C_0001.fits", FrameType.Dark, 60);
                WorkbenchSettingsEditTests.WriteFrame(capture, "dark_60s_-5C_0002.fits", FrameType.Dark, 60);
                (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
                folder = WorkbenchProjects.WorkdirOf(capture);
            }

            await using var e2e = WorkbenchE2E.Start(1f, new WorkbenchRunner(catalog), catalog, width, height);
            e2e.Viewer.PaintsPicture = true;
            await e2e.OpenProjectAsync(folder, ct);
            if (scenario == "settings")
            {
                e2e.Click(e2e.StepCells()[0]);
                await e2e.PumpUntilAsync(() => e2e.State.Plan is { Index: 0 }, "step 1 selected", ct);
            }
            else if (scenario == "stack")
            {
                await e2e.PumpUntilAsync(() => e2e.State.Frames is { Groups.IsEmpty: false }, "the capture folder read", ct);
                static bool OpensThem((string Text, RectF32 Bounds) t) => t.Text.StartsWith("More settings", StringComparison.Ordinal);
                e2e.SelectStepOf(StackOperation.Id);
                await e2e.PumpUntilAsync(() => e2e.Texts().Any(OpensThem), "the Stack step on the panel", ct);
                e2e.ClickText(e2e.Texts().Single(OpensThem).Text);
                e2e.Texts().ShouldContain(static t => t.Text == "One picture of a mosaic");
            }
            else
            {
                await e2e.PumpUntilAsync(() => e2e.State.Frames is { Groups.IsEmpty: false }, "the capture folder read", ct);
                // The Darks: the Lights group's panel is Inspect (#1644, its own captures in WorkbenchInspectPanelTests); a file list is any other group's.
                e2e.Click(e2e.Region("Frames:Darks"));
                await e2e.PumpUntilAsync(() => e2e.State.Frames?.Groups.First(static g => g.Name == "Darks").Details.Length == 2, "the darks", ct);
                e2e.Frame();
                var first = e2e.State.Frames!.Groups.First(static g => g.Name == "Darks").Details[0];
                e2e.Click(e2e.Region("Frame:" + first.Place));
                await e2e.PumpUntilAsync(() => e2e.Controller.Document is not null, "the file shown", ct);
                // The picture is painted on the frame after the document arrives, so the capture is of that frame.
                e2e.Frame();
                e2e.Frame();
            }

            Keep(e2e, $"workbench-panel-{scenario}-{width}x{height}-{theme}");
            NothingIsCutAtThePanelsEdge(e2e);
            var regions = e2e.Regions();
            foreach (var (full, shown, bounds) in e2e.Host.Screen.CutTexts())
            {
                var (cx, cy) = (bounds.X + (bounds.Width / 2f), bounds.Y + (bounds.Height / 2f));
                if (cx < e2e.Host.Screen.CanvasRect.X)
                {
                    regions.Any(r => cx >= r.X && cx <= r.X + r.Width && cy >= r.Y && cy <= r.Y + r.Height && r.Tooltip is not null
                        && r.Tooltip.Contains(full, StringComparison.Ordinal)).ShouldBeTrue($"'{full}' is shown as '{shown}' and carries its whole text on hover");
                }
            }
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    // The painted "▶ Run to …" labels, the toolbar's first and the empty-canvas card's below it.
    private static RectF32[] RunButtons(WorkbenchE2E e2e)
        => [.. e2e.Texts().Where(static t => t.Text.StartsWith("▶ Run to", StringComparison.Ordinal)).OrderBy(static t => t.Bounds.Y).Select(static t => t.Bounds)];

    private static bool Same(RGBAColor32 a, RGBAColor32 b) => a.Red == b.Red && a.Green == b.Green && a.Blue == b.Blue;

    private static void NothingIsCutSilently(WorkbenchE2E e2e)
    {
        var regions = e2e.Regions();
        var cut = e2e.Host.Screen.CutTexts();
        cut.IsEmpty.ShouldBeFalse("premise: the long titles really do need an ellipsis, or this test proves nothing");
        var canvas = e2e.Host.Screen.CanvasRect;
        foreach (var (full, shown, bounds) in cut)
        {
            var (cx, cy) = (bounds.X + (bounds.Width / 2f), bounds.Y + (bounds.Height / 2f));
            if (cx >= canvas.X && cx <= canvas.X + canvas.Width && cy >= canvas.Y && cy <= canvas.Y + canvas.Height)
            {
                // The viewer's own toolbar and strips paint inside the canvas and are the viewer's to keep (ViewerE2E); this screen owns the rest.
                continue;
            }

            regions.Where(r => cx >= r.X && cx <= r.X + r.Width && cy >= r.Y && cy <= r.Y + r.Height && r.Tooltip is not null)
                .ShouldContain(r => r.Tooltip!.Contains(full, StringComparison.Ordinal),
                    $"'{full}' is shown as '{shown}' and carries its whole text on hover");
        }
    }

    // A text that fits no ellipsis can save is one longer than its box, drawn as arranged past the panel's edge: none of the panel's
    // painted texts may end beyond where the canvas begins, so a long unbroken word is broken, never cut at the edge.
    private static void NothingIsCutAtThePanelsEdge(WorkbenchE2E e2e)
    {
        var canvas = e2e.Host.Screen.CanvasRect;
        var edge = canvas.X;
        edge.ShouldBeGreaterThan(0f);
        foreach (var t in e2e.Texts().Where(t => t.Bounds.Y >= canvas.Y && t.Bounds.Y + t.Bounds.Height <= canvas.Y + canvas.Height && t.Bounds.X < edge))
        {
            (t.Bounds.X + t.Bounds.Width).ShouldBeLessThanOrEqualTo(edge + 0.5f, $"'{t.Text}' ends inside the panel");
        }
    }

    [Theory(Timeout = 180_000)]
    [InlineData(1280u, 800u, 1f, UiThemeState.Dark)]
    [InlineData(1280u, 800u, 1.5f, UiThemeState.Dark)]
    [InlineData(1280u, 800u, 1f, UiThemeState.Light)]
    [InlineData(2000u, 1100u, 1f, UiThemeState.Light)]
    [InlineData(2000u, 1100u, 1f, UiThemeState.Dark)]
    [InlineData(2000u, 1100u, 1f, UiThemeState.Night)]
    [InlineData(1280u, 800u, 1f, UiThemeState.Night)]
    public async Task SixImagesWithLongNamesKeepEveryTopBarControlInsideTheWindow(uint width, uint height, float dpi, UiThemeState theme)
    {
        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            await SixImagesAsync(width, height, dpi, theme);
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    private async Task SixImagesAsync(uint width, uint height, float dpi, UiThemeState theme)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("workbench-six-images-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        var pictures = Enumerable.Range(1, 6)
            .Select(i => WorkbenchFixtures.Picture($"narrowband-night-{i}-of-the-long-run", master, WorkbenchFixtures.Edit("add", Amount(i))))
            .ToArray();
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(pictures), ct);

        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), width, height);
        await e2e.OpenProjectAsync(folder, ct);

        var steps = e2e.StepCells();
        steps.Length.ShouldBe(1);
        var top = e2e.Regions().Where(r => r.Result is HitResult.ButtonHit && r.Y + r.Height <= steps[0].Y + 0.5f).ToArray();
        top.Length.ShouldBeGreaterThan(1, "the image choice and Open project are in the top bar");
        foreach (var r in top)
        {
            r.X.ShouldBeGreaterThanOrEqualTo(0f);
            (r.X + r.Width).ShouldBeLessThanOrEqualTo(width + 0.5f, $"a top bar control lies inside the window: {r}");
        }

        // Closed, the box draws the small chevron (MenuBox), as every other dropdown does.
        e2e.TextsIn(e2e.Region(WorkbenchScreen<RgbaImage>.ImageChoiceHit)).ShouldContain("⌄", "the closed box's chevron");
        Keep(e2e, $"workbench-image-closed-{width}x{height}-{theme}-dpi{dpi:0.0}");

        // The image choice's menu: every image a row, inside the window, over the canvas, each name whole or on hover.
        e2e.Click(e2e.Region(WorkbenchScreen<RgbaImage>.ImageChoiceHit));
        var rows = e2e.MenuRows();
        rows.Length.ShouldBe(6, "every image is a row of the menu");
        foreach (var row in rows)
        {
            row.X.ShouldBeGreaterThanOrEqualTo(0f);
            (row.X + row.Width).ShouldBeLessThanOrEqualTo(width + 0.5f, "a menu row lies inside the window");
            (row.Y + row.Height).ShouldBeLessThanOrEqualTo(height + 0.5f, "a menu row lies inside the window");
        }

        // Open, the box keeps the same small chevron every other dropdown draws.
        e2e.TextsIn(e2e.Region(WorkbenchScreen<RgbaImage>.ImageChoiceHit)).ShouldContain("⌄", "the open box's chevron");
        Keep(e2e, $"workbench-image-menu-{width}x{height}-{theme}-dpi{dpi:0.0}");
    }

    public static TheoryData<uint, uint, float, UiThemeState, string> NewProjectCases => new()
    {
        { 1280, 800, 1f, UiThemeState.Dark, "empty" },
        { 1280, 800, 1f, UiThemeState.Night, "empty" },
        { 2000, 1100, 1f, UiThemeState.Dark, "empty" },
        { 2000, 1100, 1f, UiThemeState.Night, "empty" },
        { 2000, 1100, 1.5f, UiThemeState.Dark, "empty" },
        { 1280, 800, 1f, UiThemeState.Dark, "new" },
        { 1280, 800, 1f, UiThemeState.Night, "new" },
        { 2000, 1100, 1f, UiThemeState.Dark, "new" },
        { 2000, 1100, 1f, UiThemeState.Night, "new" },
        { 2000, 1100, 1.5f, UiThemeState.Dark, "new" },
        { 1280, 800, 1f, UiThemeState.Dark, "long-path" },
        { 1280, 800, 1f, UiThemeState.Night, "long-path" },
        { 2000, 1100, 1f, UiThemeState.Dark, "long-path" },
        { 2000, 1100, 1f, UiThemeState.Night, "long-path" },
        { 1280, 800, 1.5f, UiThemeState.Dark, "long-path" },
        { 1280, 800, 1f, UiThemeState.Dark, "refused" },
        { 2000, 1100, 1f, UiThemeState.Night, "refused" },
    };

    // No project open, a new capture project before its stack, a capture folder with a long realistic path, and a refused New project:
    // the New project and Open project buttons stay on one height and one middle inside the window, and no text is cut silently.
    [Theory(Timeout = 180_000)]
    [MemberData(nameof(NewProjectCases))]
    public async Task TheNewProjectScreensCutNothingSilentlyMeetContrastAndKeepOneHeightAndOneMiddle(
        uint width, uint height, float dpi, UiThemeState theme, string scenario)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = Path.Combine(_folders.Create("capture-").FullName,
            scenario == "long-path" ? "2026-11-14 M31 Andromeda Galaxy HaLRGB mosaic panel 3 of 4 (SkyWatcher Esprit 100ED, ASI2600MM Pro)" : "night-1");
        Directory.CreateDirectory(capture);
        File.WriteAllBytes(Path.Combine(capture, "frame.fits"), new byte[2880]);
        var projects = _folders.Create(scenario == "long-path" ? "astrophotography-projects-for-the-winter-season-" : "projects-").FullName;
        var project = Path.Combine(projects, scenario == "long-path" ? "andromeda-galaxy-narrowband-and-broadband-reprocessing-attempt-two" : "project");
        var catalog = WorkbenchFixtures.CaptureCatalog();
        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            await using var e2e = WorkbenchE2E.Start(dpi, new WorkbenchRunner(catalog), catalog, width, height);
            if (scenario == "refused")
            {
                (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
                e2e.FakeFolderPicks(capture);
                e2e.Click(e2e.RegionOfLabel("New project"));
                await e2e.PumpUntilAsync(() => e2e.State.NewProjectRefusal is not null, "the refusal", ct);
            }
            else if (scenario != "empty")
            {
                e2e.FakeFolderPicks(capture);
                e2e.Click(e2e.RegionOfLabel("New project"));
                // New project now stops at the Import page; the capture of the workbench with a new project goes on through the
                // Workflow page with the empty workflow (the pages themselves are WorkbenchImportScreenTests').
                await e2e.PumpUntilAsync(() => e2e.State.Stage == WorkbenchStage.Import && e2e.State.Import is { Detecting: false }, "the Import page", ct);
                e2e.Actions.UseWorkflow(BuiltInWorkflows.Empty);
                await e2e.PumpUntilAsync(() => e2e.State.Stage == WorkbenchStage.Workbench && e2e.State.View is not null && !e2e.State.IsReading, "the new project", ct);
            }

            Keep(e2e, $"workbench-new-{scenario}-{width}x{height}-{theme}-dpi{dpi:0.0}");

            var (fresh, open) = (e2e.RegionOfLabel("New project"), e2e.RegionOfLabel("Open… ›"));
            fresh.Height.ShouldBe(open.Height, 1f, "one height");
            (fresh.Y + (fresh.Height / 2f)).ShouldBe(open.Y + (open.Height / 2f), 1f, "one middle");
            foreach (var r in new[] { fresh, open })
            {
                r.X.ShouldBeGreaterThanOrEqualTo(0f);
                (r.X + r.Width).ShouldBeLessThanOrEqualTo(width + 0.5f, $"a top bar control lies inside the window: {r}");
            }

            // Every text the screen drew shorter than it is carries its whole text on hover (the viewer's own strips are its own).
            var regions = e2e.Regions();
            var canvas = e2e.Host.Screen.CanvasRect;
            foreach (var (full, shown, bounds) in e2e.Host.Screen.CutTexts())
            {
                var (cx, cy) = (bounds.X + (bounds.Width / 2f), bounds.Y + (bounds.Height / 2f));
                if (cx >= canvas.X && cx <= canvas.X + canvas.Width && cy >= canvas.Y && cy <= canvas.Y + canvas.Height)
                {
                    continue;
                }

                regions.Where(r => cx >= r.X && cx <= r.X + r.Width && cy >= r.Y && cy <= r.Y + r.Height && r.Tooltip is not null)
                    .ShouldContain(r => r.Tooltip!.Contains(full, StringComparison.Ordinal), $"'{full}' is shown as '{shown}' and carries its whole text on hover");
            }

            // Contrast of each top bar and message text against the pixel beside it, which is the fill it is drawn on.
            var floor = theme == UiThemeState.Night ? 3.0 : 4.5;
            foreach (var (text, bounds, ink) in e2e.TextInks().Where(t => t.Bounds.Y < e2e.Renderer.Height / 2f && t.Bounds.X < canvas.X + canvas.Width && t.Bounds.Width > 0))
            {
                if (Inside(canvas, bounds))
                {
                    continue; // the viewer's own marks sit on the picture, not on the chrome's fill
                }

                if (regions.Any(r => r.Result is HitResult.ButtonHit && Inside(new RectF32(r.X, r.Y, r.Width, r.Height), bounds)))
                {
                    continue; // a button's own label is the theme's pair for its fill, checked by the theme's tests
                }

                // The pixel just left of the text, never one of its glyphs.
                var fill = PixelAt(e2e, Math.Max(0, (int)bounds.X - 3), (int)(bounds.Y + (bounds.Height / 2f)));
                Contrast(ink, fill).ShouldBeGreaterThanOrEqualTo(floor, $"'{text}' against the fill it is drawn on");
            }
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    public static TheoryData<uint, uint, float, UiThemeState, string> HomeCases => new()
    {
        { 1280, 800, 1f, UiThemeState.Light, "empty" },
        { 1280, 800, 1f, UiThemeState.Dark, "empty" },
        { 1280, 800, 1f, UiThemeState.Night, "empty" },
        { 2000, 1100, 1f, UiThemeState.Dark, "empty" },
        { 1280, 800, 1f, UiThemeState.Light, "projects" },
        { 1280, 800, 1f, UiThemeState.Dark, "projects" },
        { 1280, 800, 1f, UiThemeState.Night, "projects" },
        { 2000, 1100, 1f, UiThemeState.Light, "projects" },
        { 2000, 1100, 1f, UiThemeState.Dark, "projects" },
        { 2000, 1100, 1f, UiThemeState.Night, "projects" },
        { 1280, 800, 1.5f, UiThemeState.Light, "projects" },
        { 1280, 800, 1.5f, UiThemeState.Dark, "projects" },
        { 1280, 800, 1.5f, UiThemeState.Night, "projects" },
        { 700, 800, 1f, UiThemeState.Dark, "projects" },
        { 700, 800, 1f, UiThemeState.Light, "projects" },
        { 700, 800, 1f, UiThemeState.Night, "projects" },
    };

    // Home (#2581): the empty list, and five projects (two unfinished, one with a very long target and a 120-character capture path, one
    // that cannot be read, one whose folder is gone), at the sizes and palettes above; the narrow 700 stacks each card's buttons.
    [Theory(Timeout = 180_000)]
    [MemberData(nameof(HomeCases))]
    public async Task HomeCutsNothingSilentlyMeetsContrastAndKeepsOneHeightAndOneMiddle(
        uint width, uint height, float dpi, UiThemeState theme, string scenario)
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output, _folders.Create("home-capture-appdata-"));
        var catalog = new OperationCatalog([_add, _addBlack]);
        if (scenario == "projects")
        {
            var longPath = new string('x', 8);
            var deep = _folders.Create("astrophotography-projects-for-the-winter-season-and-its-long-nights-").FullName;
            while (deep.Length < 120)
            {
                deep = Directory.CreateDirectory(Path.Combine(deep, "andromeda-galaxy-narrowband-reprocessing-" + longPath)).FullName;
            }

            async Task<string> Make(string where, string target, params ProjectEdit[] edits)
            {
                Directory.CreateDirectory(where);
                var master = WorkbenchFixtures.WriteMaster(where, "master", WorkbenchFixtures.Master(seed: 1));
                await WorkbenchProjectFile.WriteAsync(where, WorkbenchFixtures.Project(WorkbenchFixtures.Picture(target, master, edits)), ct);
                return where;
            }

            var a = await Make(_folders.Create("home-a-").FullName, "Tempel 2", WorkbenchFixtures.Edit("add", Amount(1)), WorkbenchFixtures.Edit("add-black", Amount(2)));
            var b = await Make(deep, "Messier 31 Andromeda Galaxy HaLRGB mosaic panel 3 of 4 with an unusually long target name", WorkbenchFixtures.Edit("add", Amount(1)));
            var c = await Make(_folders.Create("home-c-").FullName, "NGC 7000 North America", WorkbenchFixtures.Edit("from-a-newer-version"));
            var gone = Path.Combine(_folders.Create("home-gone-").FullName, "capture-that-was-deleted");
            var d = await Make(_folders.Create("home-d-").FullName, "Jupiter", WorkbenchFixtures.Edit("add", Amount(3)));
            var stamp = new DateTimeOffset(2026, 11, 20, 20, 0, 0, TimeSpan.Zero);
            var entries = new[] { (a, "Tempel 2"), (b, "Messier 31 Andromeda Galaxy HaLRGB mosaic panel 3 of 4 with an unusually long target name"),
                (c, "NGC 7000 North America"), (gone, "Saturn"), (d, "Jupiter") };
            for (var i = 0; i < entries.Length; i++)
            {
                await WorkbenchRecentProjects.RecordAsync(external, new RecentProject
                {
                    Folder = entries[i].Item1, Target = entries[i].Item2, Workflow = "quick-look", LastOpened = stamp.AddMinutes(i),
                }, ct);
            }
        }

        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            await using var e2e = WorkbenchE2E.Start(dpi, new WorkbenchRunner(catalog), catalog, width, height, external);
            await e2e.PumpUntilAsync(() => !e2e.Actions.HomeLoading
                && e2e.Actions.HomeProjects.All(static p => p.State != RecentProjectState.Unknown), "Home's cards refreshed", ct);
            e2e.Actions.HomeProjects.Length.ShouldBe(scenario == "projects" ? 5 : 0);
            Keep(e2e, $"workbench-home-{scenario}-{width}x{height}-{theme}-dpi{dpi:0.0}");

            var regions = e2e.Regions();
            foreach (var (full, shown, bounds) in e2e.Host.Screen.CutTexts())
            {
                var (cx, cy) = (bounds.X + (bounds.Width / 2f), bounds.Y + (bounds.Height / 2f));
                regions.Where(r => cx >= r.X && cx <= r.X + r.Width && cy >= r.Y && cy <= r.Y + r.Height && r.Tooltip is not null)
                    .ShouldContain(r => r.Tooltip!.Contains(full, StringComparison.Ordinal), $"'{full}' is shown as '{shown}' and carries its whole text on hover");
            }

            var floor = theme == UiThemeState.Night ? 3.0 : 4.5;
            void Contrasts(string when)
            {
                var buttons = e2e.Regions().Where(static r => r.Result is HitResult.ButtonHit).Select(static r => new RectF32(r.X, r.Y, r.Width, r.Height)).ToArray();
                foreach (var (text, bounds, ink) in e2e.TextInks().Where(static t => t.Text.Length > 0 && t.Bounds.Width > 0))
                {
                    if (buttons.Any(b => Inside(b, bounds) && b.Height < 60f * e2e.Host.Screen.DpiScale && text is "Open" or "Continue" or "Forget" or "Locate folder…" or "New project from a capture folder" or "Open a project…" or "Close project" or "Open… ›" or "New project"))
                    {
                        continue; // a button's own label is the theme's pair for its fill, checked by the theme's tests
                    }

                    var (fx, fy) = (Math.Max(0, (int)bounds.X - 3), (int)(bounds.Y + (bounds.Height / 2f)));
                    if (fy < 0 || fy >= (int)e2e.Renderer.Surface.Height || fx >= (int)e2e.Renderer.Surface.Width)
                    {
                        continue; // a card scrolled out of the window is not drawn, so there is no fill to judge
                    }

                    var fill = PixelAt(e2e, fx, fy);
                    Contrast(ink, fill).ShouldBeGreaterThanOrEqualTo(floor, $"{when}: '{text}' against the fill it is drawn on");
                }
            }

            Contrasts("at rest");
            var buttonRegions = e2e.Regions().Where(static r => r.Result is HitResult.ButtonHit).ToArray();
            var cards = buttonRegions.Where(static r => r.Result is HitResult.ButtonHit h && h.Action.EndsWith(":card", StringComparison.Ordinal)).ToArray();
            if (scenario == "projects")
            {
                // The missing card is inert; a narrow window stacks the cards so the last may lie below the window edge, and at DPI 1.5 the window holds fewer design units.
                cards.Length.ShouldBeGreaterThanOrEqualTo(dpi > 1f ? 2 : width < 760 ? 3 : 4, "the cards that are on screen open on a click");
                // Hover the first card's words: its fill changes and its texts still meet the floor on it.
                var hover = cards[0];
                e2e.Host.HandlePointer(new InputEvent.MouseMove(hover.X + (hover.Width / 2f), hover.Y + (hover.Height / 2f)));
                e2e.Frame();
                Contrasts("hovered");
                e2e.Host.HandlePointer(new InputEvent.MouseMove(1f, 1f));
                e2e.Frame();

                // A card's controls share one height and one middle: Open or Continue and Forget of every card.
                foreach (var forget in buttonRegions.Where(static r => ((HitResult.ButtonHit)r.Result).Action.StartsWith(WorkbenchScreen<RgbaImage>.HomeForgetHitPrefix, StringComparison.Ordinal)))
                {
                    // Its mate is the Open (or Locate) button of the same project: the cards stand side by side in two columns.
                    var folder = ((HitResult.ButtonHit)forget.Result).Action[WorkbenchScreen<RgbaImage>.HomeForgetHitPrefix.Length..];
                    var mate = buttonRegions.Single(r => ((HitResult.ButtonHit)r.Result).Action is { } action
                        && (action == WorkbenchScreen<RgbaImage>.HomeOpenHitPrefix + folder || action == WorkbenchScreen<RgbaImage>.HomeOpenHitPrefix + folder + ":locate")
                        && Math.Abs(r.Y - forget.Y) < forget.Height * 2f);
                    mate.Height.ShouldBe(forget.Height, 1f, "one height on a card's controls");
                    if (width >= 760)
                    {
                        (mate.Y + (mate.Height / 2f)).ShouldBe(forget.Y + (forget.Height / 2f), 1f, "one middle on a card's controls");
                    }
                }
            }

            // The page's own two actions share one height (and one middle when they sit on one line).
            var (fresh, open) = (e2e.RegionOfLabel("New project from a capture folder"), e2e.RegionOfLabel("Open a project…"));
            fresh.Height.ShouldBe(open.Height, 1f, "one height");
            if (Math.Abs(fresh.Y - open.Y) < 1f)
            {
                (fresh.Y + (fresh.Height / 2f)).ShouldBe(open.Y + (open.Height / 2f), 1f, "one middle");
            }

            foreach (var r in buttonRegions)
            {
                (r.X + r.Width).ShouldBeLessThanOrEqualTo(width + 0.5f, $"a control lies inside the window: {r}");
            }
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    public static TheoryData<uint, uint, float, UiThemeState, string> MastersCases => new()
    {
        { 1280, 800, 1f, UiThemeState.Dark, "one" },
        { 1280, 800, 1f, UiThemeState.Night, "one" },
        { 2000, 1100, 1f, UiThemeState.Dark, "one" },
        { 2000, 1100, 1f, UiThemeState.Night, "one" },
        { 1280, 800, 1f, UiThemeState.Dark, "several" },
        { 1280, 800, 1f, UiThemeState.Night, "several" },
        { 2000, 1100, 1f, UiThemeState.Dark, "several" },
        { 2000, 1100, 1f, UiThemeState.Night, "several" },
        { 1280, 800, 1.5f, UiThemeState.Dark, "several" },
        { 2000, 1100, 1.5f, UiThemeState.Dark, "one" },
    };

    // After its stack: the stack step's masters, one (a short name) or several with long realistic group names (target, filter and
    // exposure). Each name carries its whole text on hover where it is cut, every button lies inside the panel on one height, and the
    // names meet contrast on the panel's fill.
    [Theory(Timeout = 180_000)]
    [MemberData(nameof(MastersCases))]
    public async Task TheMastersListCutsNothingSilentlyMeetsContrastAndKeepsOneHeightAndOneMiddle(
        uint width, uint height, float dpi, UiThemeState theme, string scenario)
    {
        var ct = TestContext.Current.CancellationToken;
        string[] groups = scenario == "one"
            ? ["m31_L"]
            :
            [
                "M31 Andromeda Galaxy panel 3 of 4_Hydrogen alpha 7nm_300s",
                "M31 Andromeda Galaxy panel 3 of 4_Luminance_180s",
                "M31 Andromeda Galaxy panel 3 of 4_Oxygen III 6.5nm_300s",
                "M31_R_120s",
                "NGC 7000 North America Nebula_Sulphur II 6.5nm_600s",
            ];
        var capture = Path.Combine(_folders.Create("capture-").FullName, "2026-11-14 M31 Andromeda Galaxy mosaic");
        Directory.CreateDirectory(capture);
        foreach (var group in groups)
        {
            File.WriteAllBytes(Path.Combine(capture, group + ".fits"), new byte[2880]);
        }

        var catalog = new OperationCatalog([new FakeCalibrateOperation(), new FakeGradeOperation(), new FakeStackOperation()]);
        var runner = new WorkbenchRunner(catalog);
        var project = Path.Combine(_folders.Create("projects-").FullName, "andromeda");
        (await WorkbenchProjects.NewAsync(project, capture, ct)).Refusal.ShouldBeNull();
        (await runner.RunAsync(project, cancellationToken: ct)).Succeeded.ShouldBeTrue();
        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            await using var e2e = WorkbenchE2E.Start(dpi, runner, catalog, width, height);
            await e2e.OpenProjectAsync(project, ct);
            e2e.SelectStepOf(StackOperation.Id);
            e2e.Actions.Panel().ShouldNotBeNull().Masters.Length.ShouldBe(groups.Length);

            Keep(e2e, $"workbench-masters-{scenario}-{width}x{height}-{theme}-dpi{dpi:0.0}");

            var canvas = e2e.Host.Screen.CanvasRect;
            var buttons = e2e.Texts().Where(static t => t.Text == "Process this master").OrderBy(static t => t.Bounds.Y).Select(t =>
            {
                var (cx, cy) = (t.Bounds.X + (t.Bounds.Width / 2f), t.Bounds.Y + (t.Bounds.Height / 2f));
                return e2e.Regions().Single(r => r.Result is HitResult.ButtonHit && cx >= r.X && cx <= r.X + r.Width && cy >= r.Y && cy <= r.Y + r.Height);
            }).ToArray();
            buttons.Length.ShouldBe(groups.Length, "a button for each master");
            foreach (var r in buttons)
            {
                (r.X + r.Width).ShouldBeLessThanOrEqualTo(canvas.X + 0.5f, "a button lies inside the panel");
                r.Height.ShouldBe(buttons[0].Height, 1f, "one height");
            }

            // Where a name is cut, its whole text is on hover.
            var regions = e2e.Regions();
            foreach (var (full, shown, bounds) in e2e.Host.Screen.CutTexts())
            {
                var (cx, cy) = (bounds.X + (bounds.Width / 2f), bounds.Y + (bounds.Height / 2f));
                if (cx >= canvas.X)
                {
                    continue;
                }

                regions.Where(r => cx >= r.X && cx <= r.X + r.Width && cy >= r.Y && cy <= r.Y + r.Height && r.Tooltip is not null)
                    .ShouldContain(r => r.Tooltip!.Contains(full, StringComparison.Ordinal), $"'{full}' is shown as '{shown}' and carries its whole text on hover");
            }

            // Each master's name against the panel's fill beside it, and on one middle with its button.
            var floor = theme == UiThemeState.Night ? 3.0 : 4.5;
            var names = e2e.TextInks().Where(t => groups.Any(g => t.Text.StartsWith(g[..Math.Min(g.Length, 3)], StringComparison.Ordinal)) && t.Bounds.X < canvas.X
                && t.Bounds.X >= e2e.Host.Screen.PanelRect.X).OrderBy(static t => t.Bounds.Y).ToArray();
            names.Length.ShouldBeGreaterThanOrEqualTo(groups.Length);
            foreach (var (text, bounds, ink) in names)
            {
                var fill = PixelAt(e2e, Math.Max(0, (int)bounds.X - 3), (int)(bounds.Y + (bounds.Height / 2f)));
                Contrast(ink, fill).ShouldBeGreaterThanOrEqualTo(floor, $"'{text}' against the fill it is drawn on");
            }

            NothingIsCutAtThePanelsEdge(e2e);
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    // Each step's words and marks against the fill the cell is drawn on, read off the painted pixels beside the text.
    private static void StepWordsAndMarksMeetContrast(WorkbenchE2E e2e, UiThemeState theme)
    {
        var cells = e2e.StepCells();
        var worst = double.MaxValue;
        string? worstText = null;
        foreach (var cell in cells)
        {
            foreach (var (text, bounds, ink) in e2e.TextInks().Where(t => Inside(cell, t.Bounds) && t.Text.Length > 0))
            {
                // The fill under the text itself. The ▶ is no text: TheRowsPlayMarkStandsOffWhatItIsDrawnOnWhereverThePointerIs.
                var fill = PixelAt(e2e, (int)(bounds.X + (bounds.Width / 2f)), (int)bounds.Y + 1);
                var ratio = Contrast(ink, fill);
                if (ratio < worst)
                {
                    (worst, worstText) = (ratio, text);
                }
            }
        }

        // Night is held to the floor its own palette guarantees (GuiThemeTests): no colour spends a blue channel.
        var floor = theme == UiThemeState.Night ? 3.0 : 4.5;
        worst.ShouldBeGreaterThanOrEqualTo(floor, $"the weakest step text is '{worstText}'");
    }

    private static void ControlsShareOneHeightAndOneMiddle(WorkbenchE2E e2e)
    {
        var steps = e2e.StepCells();
        foreach (var cell in steps)
        {
            cell.X.ShouldBe(steps[0].X, 0.5f, "the tree's rows are one column");
            cell.Height.ShouldBeLessThanOrEqualTo(steps[0].Height + 0.5f, "of one height (the last may be cut by the list's edge)");
        }

        var dpi = e2e.Host.Screen.DpiScale;
        var buttons = e2e.Regions().Where(static r => r.Result is HitResult.ButtonHit).ToArray();
        var topBar = buttons.Where(r => r.Y + (r.Height / 2f) < 44f * dpi).ToArray();
        // The toolbar's controls (Run, Stop, the picture choice, Fit, 1:1, the stretch) share one height and one middle too.
        var toolbar = buttons.Where(r => !(r.Result is HitResult.ButtonHit h && (h.Action.StartsWith("Play:", StringComparison.Ordinal) || h.Action.StartsWith("Step:", StringComparison.Ordinal)))
            && r.Y + (r.Height / 2f) > 44f * dpi && r.Y + (r.Height / 2f) < 88f * dpi).ToArray();
        toolbar.Length.ShouldBeGreaterThan(3, "the toolbar holds its controls");
        foreach (var r in toolbar)
        {
            (r.Y + (r.Height / 2f)).ShouldBe(toolbar[0].Y + (toolbar[0].Height / 2f), 1f, "one middle in the toolbar");
            if (!(r.Result is HitResult.ButtonHit view && view.Action.StartsWith("View:", StringComparison.Ordinal)))
            {
                r.Height.ShouldBe(toolbar[0].Height, 1f, "one height in the toolbar (the picture choice's segments are the engine's own height, checked among themselves below)");
            }
        }

        topBar.Length.ShouldBeGreaterThan(0, "the top bar holds a control");
        foreach (var r in topBar)
        {
            (r.Y + (r.Height / 2f)).ShouldBe(topBar[0].Y + (topBar[0].Height / 2f), 1f, "one middle in the top bar");
            r.Height.ShouldBe(topBar[0].Height, 1f, "one height in the top bar");
        }

        var views = buttons.Where(static r => r.Result is HitResult.ButtonHit hit && hit.Action.StartsWith("View:", StringComparison.Ordinal)).ToArray();
        foreach (var r in views)
        {
            (r.Y + (r.Height / 2f)).ShouldBe(views[0].Y + (views[0].Height / 2f), 1f, "one middle in the view choice");
            r.Height.ShouldBe(views[0].Height, 1f, "one height in the view choice");
        }

        // Within a cell the mark and its words stand on one middle.
        foreach (var cell in steps)
        {
            var row = e2e.Texts().Where(t => Inside(cell, t.Bounds) && t.Text.Length > 0).ToArray();
            foreach (var t in row)
            {
                (t.Bounds.Y + (t.Bounds.Height / 2f)).ShouldBe(row[0].Bounds.Y + (row[0].Bounds.Height / 2f), 1.5f, "the state row has one middle");
            }
        }
    }

    private static bool Inside(RectF32 outer, RectF32 inner)
        => inner.X >= outer.X - 0.5f && inner.Y >= outer.Y - 0.5f
            && inner.X + inner.Width <= outer.X + outer.Width + 0.5f && inner.Y + inner.Height <= outer.Y + outer.Height + 0.5f;

    internal static RGBAColor32 PixelAt(WorkbenchE2E e2e, int x, int y)
    {
        var surface = e2e.Renderer.Surface;
        var i = ((y * (int)surface.Width) + x) * 4;
        return new RGBAColor32(surface.Pixels[i], surface.Pixels[i + 1], surface.Pixels[i + 2], 255);
    }

    private static double Linear(byte c)
    {
        var v = c / 255.0;
        return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    private static double Luminance(RGBAColor32 c) => (0.2126 * Linear(c.Red)) + (0.7152 * Linear(c.Green)) + (0.0722 * Linear(c.Blue));

    internal static double Contrast(RGBAColor32 a, RGBAColor32 b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    // Kept output only (TIANWEN_KEEP_TEST_OUTPUT=1): the render beside the test binary, to be looked at.
    private static void Keep(WorkbenchE2E e2e, string name)
    {
        if (Environment.GetEnvironmentVariable("TIANWEN_KEEP_TEST_OUTPUT") == "1")
        {
            var surface = e2e.Renderer.Surface;
            File.WriteAllBytes(Path.Combine(AppContext.BaseDirectory, name + ".png"),
                Helpers.DisplayImageWriter.EncodePng(surface.Pixels, (int)surface.Width, (int)surface.Height));
        }
    }
}

/// <summary>An operation with a title long enough to need an ellipsis, a long command line, and (gated) a run that says several
/// lines and stands at half its work until the test lets it through.</summary>
internal sealed class LongOperation(string id, string title, bool gated = false) : Operation<AddSettings>
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override OperationDescription Description { get; } = new(
        id, Version: 1, Title: title, Verb: "none", OperationOutputKind.Stored, ExtraInputs: [],
        Settings: [new OperationSetting("amount", "What is added to every pixel, from a small number that keeps the faint nebulosity to a large one.")])
    {
        Summary = "Copies the image and adds a number to it, standing in for an operation whose title and command line are long.",
    };

    protected override JsonTypeInfo<AddSettings> SettingsInfo => WorkbenchTestJsonContext.Default.AddSettings;

    public override ImmutableArray<string> CommandLine(AddSettings settings, IReadOnlyList<string> inputs, string output)
        => [Description.Id, .. inputs, "-o", output, "--amount", StepCommandLine.Number(settings.Amount), "--protect-star-cores", "--model-directory",
            "C:/Users/someone/AppData/Local/TianWen/Models/a-very-long-model-folder-name/weights-v12.onnx"];

    public override ValueTask<OperationOutcome> RunAsync(AddSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
        => RunAsync(settings, inputs, outputPath, say, progress: null, cancellationToken);

    public override async ValueTask<OperationOutcome> RunAsync(AddSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath,
        Action<string>? say, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (gated)
        {
            say?.Invoke("measuring the background on a 16 x 16 grid of boxes, 41 of them rejected for stars");
            say?.Invoke("fitting a degree 3 polynomial to the 215 boxes that are left, and then the vignetting from the flat field model");
            say?.Invoke("subtracting the surface from the red channel");
            progress?.Report(0.4);
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }

        if (!inputs[0].TryRead(out var image, out var wcs, out var refusal))
        {
            return OperationOutcome.BadInput(refusal);
        }

        OperationOutput.Write(image, outputPath, wcs);
        return OperationOutcome.Done;
    }
}

using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Imaging.Workbench;
using TianWen.UI.Abstractions;
using TianWen.UI.Shared;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The workbench screen's project tree (#2553 section 3), driven through the real host at DPI 1 and 1.5 on fake operations and no
/// wall clock: a frame group and a step are selected, the row's ▶ and the toolbar's button run every step up to the step (the kept
/// ones are not run again), a step with no output says what running it will do, + Step and Remove change the steps through the Lib
/// routines, a switch of workflow asks only after a change by hand, and every mark is the runner's answer.
/// </summary>
[Collection("Viewer")]
public sealed class WorkbenchTreeTests : IDisposable
{
    private readonly TempFolders _folders = new();
    private readonly AddOperation _add = new("add");
    private readonly ServedOperation _served = new();

    public void Dispose() => _folders.Dispose();

    private OperationCatalog Catalog() => new([_add, _served]);

    private WorkbenchRunner Runner() => new(Catalog());

    private static JsonObject Amount(float amount) => new() { ["amount"] = amount };

    // add 1, add 2, served: three steps of the one image "m".
    private async Task<string> ProjectAsync(string name, bool fromAWorkflow = false)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create(name + "-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        var project = WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master,
            WorkbenchFixtures.Edit("add", Amount(1)), WorkbenchFixtures.Edit("add", Amount(2)), WorkbenchFixtures.Edit("served")));
        if (fromAWorkflow)
        {
            project = project with { Workflow = BuiltInWorkflows.QuickLook, WorkflowOrigin = WorkbenchWorkflows.SignatureOf(project.Images) };
        }

        await WorkbenchProjectFile.WriteAsync(folder, project, ct);
        return folder;
    }

    private static async Task SettleAsync(WorkbenchE2E e2e, System.Threading.CancellationToken ct)
        => await e2e.PumpUntilAsync(() => !e2e.Actions.Jobs.IsRunning && !e2e.State.IsReading && e2e.State.Plan is not null, "the run to end and the tree to show the runner's answer", ct);

    private static async Task SelectAsync(WorkbenchE2E e2e, int index, System.Threading.CancellationToken ct)
    {
        e2e.Click(e2e.StepCells()[index]);
        await e2e.PumpUntilAsync(() => e2e.State.Plan is { } plan && plan.Index == index, $"the status through step {index + 1}", ct);
    }

    private static string Joined(WorkbenchE2E e2e) => string.Join(' ', string.Join(' ', e2e.Texts().Select(static t => t.Text)).Split(' ', StringSplitOptions.RemoveEmptyEntries));

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task EveryMarkIsTheRunnersAnswerAndAPressChangesNone(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("marks");
        (await Runner().RunAsync(folder, new WorkbenchRunOptions { Image = "m", Through = 0 }, ct)).Refusal.ShouldBeNull();
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);

        var answer = (await Runner().StatusAsync(folder, "m", ct)).Images.Single().Steps;
        var cells = e2e.StepCells();
        cells.Length.ShouldBe(3);
        for (var i = 0; i < cells.Length; i++)
        {
            e2e.TextsIn(cells[i]).ShouldContain(WorkbenchActions.TreeMarkFor(answer[i].State, answer[i].ChangedSinceLastRun), $"step {i + 1} wears the mark of the runner's state");
            e2e.StepWords(i).ShouldBe(answer[i].Words);
        }

        e2e.TextsIn(cells[0]).ShouldContain("✓", "a kept step has a tick");
        e2e.TextsIn(cells[1]).ShouldNotContain("✓", "a step that is not made has none");
        var runs = _add.Runs;
        e2e.Click(cells[1]);
        e2e.Click(cells[2]);
        _add.Runs.ShouldBe(runs, "a press runs nothing");
        (await Runner().StatusAsync(folder, "m", ct)).Images.Single().Steps.Select(static s => s.State).ShouldBe(answer.Select(static s => s.State));
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task AFrameGroupAndAStepAreSelectedFromTheTree(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("select");
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), height: 1100);
        await e2e.OpenProjectAsync(folder, ct);

        // The capture folder is read off the render thread; a project with none shows the groups the test gives it.
        e2e.State.Frames = new WorkbenchFrames(folder,
        [
            new("Lights", ["light_0001.fits", "light_0002.fits"]),
            new("Darks", ["dark_0001.fits"]),
            new("Flats", []),
            new("Bias", []),
        ]);
        e2e.Frame();
        var texts = e2e.Texts().Select(static t => t.Text).ToArray();
        texts.ShouldContain("Lights");
        texts.ShouldContain("2", "a group's count");

        e2e.Click(e2e.Region("Frames:Lights"));
        e2e.State.SelectedFrames.ShouldBe("Lights");
        Joined(e2e).ShouldContain("light_0001.fits");
        Joined(e2e).ShouldContain("light_0002.fits");

        await SelectAsync(e2e, 1, ct);
        e2e.State.SelectedFrames.ShouldBeNull("a step takes the selection");
        e2e.State.SelectedStep.ShouldBe(1);
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheRowsPlayRunsEveryStepUpToItAndAKeptStepIsNotRunAgain(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("play");
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);

        e2e.Click(e2e.Region($"{WorkbenchScreen<RgbaImage>.PlayHitPrefix}m:1"));
        await SettleAsync(e2e, ct);
        _add.Runs.ShouldBe(2, "steps 1 and 2 ran, and nothing after");
        var answer = (await Runner().StatusAsync(folder, "m", ct)).Images.Single().Steps;
        answer[0].State.ShouldBe(StepState.Kept);
        answer[1].State.ShouldBe(StepState.Kept);
        answer[2].State.ShouldBe(StepState.WillRun);
        e2e.StepWords(1).ShouldBe(answer[1].Words, "the tree shows the runner's answer after the run");
        e2e.State.SelectedStep.ShouldBe(1, "the row is selected too");

        // Again: both are kept, so nothing runs.
        e2e.Click(e2e.Region($"{WorkbenchScreen<RgbaImage>.PlayHitPrefix}m:1"));
        await SettleAsync(e2e, ct);
        _add.Runs.ShouldBe(2, "kept steps are not run again");

        // Up to the last: only the one that is not kept runs.
        e2e.Click(e2e.Region($"{WorkbenchScreen<RgbaImage>.PlayHitPrefix}m:2"));
        await SettleAsync(e2e, ct);
        _add.Runs.ShouldBe(2, "the served step is made, the adds before it kept");
        (await Runner().StatusAsync(folder, "m", ct)).Images.Single().Steps[2].State.ShouldBe(StepState.Kept);
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheToolbarsRunButtonRunsToTheSelectedStepAndNamesIt(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("toolbar");
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 1, ct);

        var run = e2e.Texts().Where(static t => t.Text == "▶ Run to “Add pedestal”").OrderBy(static t => t.Bounds.Y).First().Bounds;
        run.Y.ShouldBeLessThan(e2e.Host.Screen.CanvasRect.Y, "the toolbar's button is above the canvas");
        e2e.Click(run);
        await SettleAsync(e2e, ct);

        _add.Runs.ShouldBe(2, "steps 1 and 2 ran, as the row's ▶ would have run them");
        var answer = (await Runner().StatusAsync(folder, "m", ct)).Images.Single().Steps;
        answer.Take(2).Select(static s => s.State).ShouldBe([StepState.Kept, StepState.Kept]);
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task AStepWithNoOutputShowsItsLogAndOnlyTheToolbarOffersItsPlay(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("empty");
        (await Runner().RunAsync(folder, new WorkbenchRunOptions { Image = "m", Through = 0 }, ct)).Refusal.ShouldBeNull();
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);

        await SelectAsync(e2e, 2, ct);
        var words = e2e.Actions.EmptyStateWords();
        words.ShouldBe("Runs Add pedestal, then Deblur stars. Step 1 is kept.", "what running it does, with the kept step numbers");
        e2e.Actions.EffectiveView().ShouldBe(WorkbenchViewKind.Log, "a step with no image shows its Log until the image arrives");
        Joined(e2e).ShouldNotContain("has no output yet", Case.Insensitive);
        // The sentence is the Run button's hover text, never a second line beside the button that says what it does.
        e2e.RegionOfLabel("▶ Run to “Deblur stars”").Tooltip.ShouldBe(words);
        Joined(e2e).ShouldNotContain(words, Case.Sensitive);

        // The toolbar's Run is the only one: the empty canvas card and its second button are gone.
        var plays = e2e.Texts().Where(static t => t.Text == "▶ Run to “Deblur stars”").ToArray();
        plays.Length.ShouldBe(1, "only the toolbar's button");
        Same(FillBesideLabel(e2e, plays[0].Bounds), GuiTheme.GoButtonBg).ShouldBeTrue("idle, it is the accent");
        e2e.Click(plays[0].Bounds);
        await SettleAsync(e2e, ct);
        _add.Runs.ShouldBe(2, "the second add ran; the first was kept");
        (await Runner().StatusAsync(folder, "m", ct)).Images.Single().Steps[2].State.ShouldBe(StepState.Kept);
        e2e.Actions.EffectiveView().ShouldBe(WorkbenchViewKind.Result, "the view switches to Output when the image arrives, the person having chosen none");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    public async Task AViewTheStepCannotOfferIsDimmedWithItsReasonAndAChosenViewIsKept(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("chosen");
        (await Runner().RunAsync(folder, new WorkbenchRunOptions { Image = "m", Through = 0 }, ct)).Refusal.ShouldBeNull();
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 2, ct);

        foreach (var view in new[] { "Output", "Input", "Before / after", "Log", "Files" })
        {
            e2e.Texts().ShouldContain(t => t.Text == view, $"{view} is always on the switch");
        }

        e2e.RegionOfLabel("Output").Tooltip.ShouldNotBeNullOrEmpty("Output waits for the image and says so on hover");
        e2e.RegionOfLabel("Before / after").Tooltip.ShouldNotBeNullOrEmpty("so does Before / after");

        // A view the person chose stays when the image arrives.
        e2e.Actions.ChooseView(WorkbenchViewKind.Files);
        e2e.Actions.EffectiveView().ShouldBe(WorkbenchViewKind.Files);
        e2e.Click(e2e.Texts().Single(static t => t.Text == "▶ Run to “Deblur stars”").Bounds);
        await SettleAsync(e2e, ct);
        e2e.Actions.EffectiveView().ShouldBe(WorkbenchViewKind.Files, "a chosen view is kept");
    }

    private static RGBAColor32 PixelAt(WorkbenchE2E e2e, float x, float y) => e2e.PixelAt(x, y);

    // The fill just left of a button's label, on the middle line: the button's own fill, never a glyph.
    private static RGBAColor32 FillBesideLabel(WorkbenchE2E e2e, RectF32 label) => e2e.FillBesideLabel(label);

    private static bool Same(RGBAColor32 a, RGBAColor32 b) => a.Red == b.Red && a.Green == b.Green && a.Blue == b.Blue;

    // The mockup's tree header: the workflow's name, + Step and Remove on ONE row, the two buttons subtle (no fill of their own).
    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheTreeHeaderIsOneRowOfTheWorkflowNamePlusStepAndRemove(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        // A workflow's name that fits beside the buttons ("Quick look"); a longer one ("Custom workflow") takes a row of its own, whole.
        var folder = await ProjectAsync("header", fromAWorkflow: true);
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), height: 1100);
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 0, ct);

        var firstStep = e2e.StepCells()[0];
        var texts = e2e.Texts();
        // The chevron is a node of its own, beside the name.
        texts.ShouldContain(t => t.Text == "⌄" && t.Bounds.Y < firstStep.Y, "the name's own dropdown mark");
        var name = texts.Where(t => t.Text == e2e.Actions.WorkflowTitle && t.Bounds.Y < firstStep.Y && t.Bounds.X < firstStep.X + firstStep.Width)
            .OrderBy(static t => t.Bounds.Y).First().Bounds;
        var add = texts.Single(t => t.Text == "+ Step ›").Bounds;
        var remove = texts.Single(t => t.Text == "Remove").Bounds;

        add.Y.ShouldBe(name.Y, 1.5f, "+ Step is on the workflow name's row");
        remove.Y.ShouldBe(name.Y, 1.5f, "and so is Remove");
        add.X.ShouldBeGreaterThan(name.X + name.Width, "the name first, then + Step");
        remove.X.ShouldBeGreaterThan(add.X + add.Width, "then Remove");
        var fill = FillBesideLabel(e2e, name);
        Same(FillBesideLabel(e2e, add), fill).ShouldBeTrue("+ Step is subtle: no fill of its own");
        Same(FillBesideLabel(e2e, remove), fill).ShouldBeTrue("Remove is subtle too");
    }

    // "Custom workflow" does not fit beside + Step and Remove in the 300-unit tree ("Custom wor…" at every width was the bug): the name is
    // drawn whole with its chevron beside it, and the two buttons take a row of their own below, right-aligned.
    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ANameThatDoesNotFitBesideTheButtonsIsDrawnWholeAndTheButtonsTakeARowBelowIt(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("header-two-rows");
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), height: 1100);
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 0, ct);

        e2e.Actions.WorkflowTitle.ShouldBe("Custom workflow");
        var firstStep = e2e.StepCells()[0];
        var treeRight = firstStep.X + firstStep.Width;
        var texts = e2e.Texts();
        var name = texts.Single(t => t.Text == "Custom workflow" && t.Bounds.Y < firstStep.Y).Bounds;
        var chevron = texts.Single(t => t.Text == "⌄" && t.Bounds.Y < firstStep.Y).Bounds;
        var add = texts.Single(t => t.Text == "+ Step ›").Bounds;
        var remove = texts.Single(t => t.Text == "Remove").Bounds;

        texts.ShouldNotContain(t => t.Text.EndsWith('…') && t.Bounds.Y < firstStep.Y, "no name is cut with an ellipsis");
        chevron.Y.ShouldBe(name.Y, 3f, "the chevron is beside the name");
        chevron.X.ShouldBeGreaterThan(name.X + name.Width - 1f, "after it");
        add.Y.ShouldBeGreaterThan(name.Y + name.Height - 1f, "+ Step is on a row below the name");
        remove.Y.ShouldBe(add.Y, 1.5f, "Remove is on + Step's row");
        remove.X.ShouldBeGreaterThan(add.X + add.Width, "after it");
        (remove.X + remove.Width).ShouldBeGreaterThan(treeRight - (40f * dpi), "the buttons are right-aligned in the tree");
        e2e.TooltipAt(name).ShouldNotBeNull().ShouldStartWith("Custom workflow ⌄", Case.Sensitive, "the name carries its explanation on hover");
    }

    // The legend is one line cut at the end with the whole key on hover; a mark the tree shows is the last thing to go.
    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheLegendIsOneLineWithTheWholeKeyOnHover(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("legend");
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), height: 1100);
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 0, ct);

        var whole = string.Concat(StepWording.LegendFor(e2e.Actions.Tree().Select(static item => item.Mark))).TrimEnd(' ', '·');
        var legend = e2e.Texts().Where(static t => t.Text.StartsWith("✓", StringComparison.Ordinal) || t.Text.StartsWith(StepWording.MadeWhenNeededMark, StringComparison.Ordinal)
                || t.Text.StartsWith(StepWording.OffMark, StringComparison.Ordinal)).Where(static t => t.Text.Contains(" · ", StringComparison.Ordinal)).ToArray();
        legend.Length.ShouldBe(1, "the key is one line of text, not a wrapped block");
        legend[0].Text.ShouldBe(whole, "one leaf holds the whole key, as one line");
        e2e.TooltipAt(legend[0].Bounds).ShouldBe(whole, "the whole key is on hover where the line is cut");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ATreeRowHasNoNumberAndTheSelectedRowUsesTheSharedSelectedLook(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("rows");
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), height: 1100);
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 1, ct);

        var cells = e2e.StepCells();
        for (var i = 0; i < cells.Length; i++)
        {
            e2e.TextsIn(cells[i]).ShouldNotContain((i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), $"row {i + 1} has no step number");
        }

        // The fill under a row's top edge, in its middle: the shared selected tint on the selected row, the panel's own on the others.
        var panelBg = GuiTheme.Palette.PanelBg;
        Same(PixelAt(e2e, cells[1].X + (cells[1].Width / 2f), cells[1].Y + 1f), WorkbenchScreen<RgbaImage>.SelectedRowFill(panelBg))
            .ShouldBeTrue("the selected row is tinted as every list's selected row");
        Same(PixelAt(e2e, cells[0].X + (cells[0].Width / 2f), cells[0].Y + 1f), panelBg).ShouldBeTrue("an unselected row keeps the panel's fill");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task EachFrameGroupWearsACheckMarkWhenItHasFiles(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("frame-marks");
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), height: 1100);
        await e2e.OpenProjectAsync(folder, ct);
        e2e.State.Frames = new WorkbenchFrames(folder,
        [
            new("Lights", ["light_0001.fits", "light_0002.fits"]),
            new("Darks", ["dark_0001.fits"]),
            new("Flats", []),
        ]);
        e2e.Frame();

        e2e.TextsIn(e2e.Region("Frames:Lights")).ShouldContain("✓", "a group with files has a check mark");
        e2e.TextsIn(e2e.Region("Frames:Darks")).ShouldContain("✓");
        e2e.TextsIn(e2e.Region("Frames:Flats")).ShouldNotContain("✓", "an empty group has none");
    }

    // One mark set for the tree and the panel, and the panel's state line in the mockup's words.
    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ThePanelWearsTheTreesMarkAndSaysTheStateInTheMockupsWords(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("words");
        (await Runner().RunAsync(folder, new WorkbenchRunOptions { Image = "m", Through = 0 }, ct)).Refusal.ShouldBeNull();
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), height: 1100);
        await e2e.OpenProjectAsync(folder, ct);

        await SelectAsync(e2e, 0, ct);
        var made = string.Join(' ', e2e.PanelText().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        made.ShouldContain("Up to date");
        made.ShouldContain("✓");
        e2e.Actions.Panel()!.Step.Mark.ShouldBe(e2e.Actions.Tree().First(static r => r.Row.EditIndex == 0).Mark, "the tree and the panel share one mark");

        await SelectAsync(e2e, 1, ct);
        var todo = string.Join(' ', e2e.PanelText().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        todo.ShouldContain("Not run yet");
        todo.ShouldContain("○");
        e2e.Actions.Panel()!.Step.Mark.ShouldBe(e2e.Actions.Tree().First(static r => r.Row.EditIndex == 1).Mark);
    }

    // The On checkbox sits beside the step's title and stays inside the panel, even where the panel is narrow.
    [Theory(Timeout = 120_000)]
    [InlineData(1f, 900u)]
    [InlineData(1.5f, 900u)]
    [InlineData(1f, 1600u)]
    public async Task TheOnCheckboxIsBesideTheTitleAndInsideThePanel(float dpi, uint width)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("on");
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), width: width, height: 1100);
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 0, ct);

        var panel = e2e.Host.Screen.PanelRect;
        var on = e2e.Region(WorkbenchScreen<RgbaImage>.StepSwitchHit);
        var title = e2e.Texts().Where(t => t.Text == "Add pedestal" && t.Bounds.X >= panel.X && t.Bounds.Y >= panel.Y).OrderBy(static t => t.Bounds.Y).First().Bounds;
        (on.Y + (on.Height / 2f)).ShouldBe(title.Y + (title.Height / 2f), 3f, "the checkbox is on the title's row");
        on.X.ShouldBeGreaterThanOrEqualTo(title.X + title.Width, "beside the title, after it");
        (on.X + on.Width).ShouldBeLessThanOrEqualTo(panel.X + panel.Width + 0.5f, "never cut by the panel's edge");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheTopBarToolbarAndBottomBarsAreTheMockups(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("chrome");
        (await Runner().RunAsync(folder, new WorkbenchRunOptions { Image = "m", Through = 0 }, ct)).Refusal.ShouldBeNull();
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), width: 1600);
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 2, ct);
        var canvas = e2e.Host.Screen.CanvasRect;
        var palette = GuiTheme.Palette;
        RectF32 Text(string text) => e2e.Texts().Where(t => t.Text == text).OrderBy(static t => t.Bounds.Y).First().Bounds;

        // Top bar: the folder and two subtle buttons (no fill at rest, so the bar's own fill shows); the app's name is the window title's.
        var texts = e2e.Texts();
        texts.ShouldNotContain(t => t.Text.Contains("Edit", StringComparison.Ordinal) || t.Text == DesktopAppIdentity.WorkbenchName);
        var (fresh, open) = (Text("New project"), Text("Open… ›"));
        Same(FillBesideLabel(e2e, fresh), palette.HeaderBg).ShouldBeTrue("New project is subtle");
        Same(FillBesideLabel(e2e, open), palette.HeaderBg).ShouldBeTrue("Open… › is subtle");
        Text("New project").Y.ShouldBeLessThan(Text("Output").Y, "the top bar is above the toolbar");

        // Toolbar: Run to the step in curly quotes (the accent: it can go), its plan on hover and not beside it, three views always.
        var run = texts.Where(t => t.Text == "▶ Run to “Deblur stars”").OrderBy(static t => t.Bounds.Y).First().Bounds;
        run.Y.ShouldBeLessThan(canvas.Y);
        Same(FillBesideLabel(e2e, run), palette.HeaderBg).ShouldBeFalse("the Run button is the accent");
        var plan = e2e.Actions.EmptyStateWords();
        texts.ShouldNotContain(t => t.Text == plan, "the plan sentence is the Run button's tooltip, not a line beside it");
        // The stretch button names its choice as the mockup's does where the row has room (1600 wide at DPI 1), else the mode alone.
        var stretch = texts.Any(static t => t.Text == $"{WorkbenchScreen<RgbaImage>.StretchWord}: Auto ⌄") ? $"{WorkbenchScreen<RgbaImage>.StretchWord}: Auto ⌄" : "Auto ⌄";
        if (dpi == 1f)
        {
            stretch.ShouldStartWith(WorkbenchScreen<RgbaImage>.StretchWord, Case.Sensitive, "at 1600 wide the row has room for the word");
        }

        foreach (var subtle in new[] { "■ Stop", "Fit", "1:1", stretch })
        {
            Same(FillBesideLabel(e2e, Text(subtle)), palette.HeaderBg).ShouldBeTrue($"{subtle} is subtle");
        }

        foreach (var view in new[] { "Output", "Input", "Before / after" })
        {
            texts.ShouldContain(t => t.Text == view, $"{view} is always offered");
        }

        e2e.RegionOfLabel("Before / after").Tooltip.ShouldNotBeNullOrEmpty("a segment with nothing to show says why on hover");

        // Canvas: a step with no image shows its Log, headed top-left; there is no second Run in it.
        texts.ShouldContain(t => t.Text == "Log of the last run" && t.Bounds.Y >= canvas.Y && t.Bounds.X >= canvas.X);
        texts.Count(t => t.Text == "▶ Run to “Deblur stars”").ShouldBe(1, "only the toolbar offers the run");

        // Bottom: the run bar inside the canvas column, then the full-width strip with the pixel readout and where the results are kept.
        var log = Text("Log of the last run");
        log.X.ShouldBeGreaterThanOrEqualTo(canvas.X, "the run bar is inside the canvas column");
        var keptText = texts.Single(t => t.Text.StartsWith("Results kept in ", StringComparison.Ordinal) && t.Text.EndsWith("store", StringComparison.Ordinal));
        keptText.Text.ShouldBe($"Results kept in {Path.Combine(Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)), StepStore.FolderName)}", "the project's own folder, the top bar carrying the whole path");
        e2e.TooltipAt(keptText.Bounds).ShouldBe($"Results kept in {Path.Combine(e2e.State.View!.Folder, StepStore.FolderName)}", "the strip shows the short form and the hover the whole path");
        var kept = keptText.Bounds;
        kept.Y.ShouldBeGreaterThan(log.Y, "the strip is under the run bar");
        (kept.X + kept.Width).ShouldBeGreaterThan(e2e.Renderer.Width * 0.8f, "the results' folder is at the right");
        texts.ShouldNotContain(t => t.Text.StartsWith("x ", StringComparison.Ordinal), "the Log shows no picture, so the strip shows no pixel readout");

        // On the Input view the readout is back, at the window's left edge under the tree, on the strip's one middle.
        e2e.Actions.ChooseView(WorkbenchViewKind.Original);
        e2e.Frame();
        var pixel = e2e.Texts().Single(t => t.Text == "x — y — · R — G — B —").Bounds;
        pixel.X.ShouldBeLessThan(canvas.X, "the pixel readout starts at the window's left edge, under the tree");
        pixel.Y.ShouldBe(kept.Y, 1.5f, "one strip, one middle");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task AnEmptyCanvasHasNoCaptionBand(float dpi)
    {
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), width: 1600);
        e2e.Frame();
        var canvas = e2e.Host.Screen.CanvasRect;
        var top = PixelAt(e2e, canvas.X + 4f, canvas.Y + 4f);
        var below = PixelAt(e2e, canvas.X + 4f, canvas.Y + (canvas.Height / 2f));
        Same(top, below).ShouldBeTrue("nothing is drawn over the top of an empty canvas: no strip, no veil");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheCanvasCaptionAndZoomAreTagsAndABeforeAfterSplitNamesBothHalves(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("tags");
        (await Runner().RunAsync(folder, new WorkbenchRunOptions { Image = "m", Through = 2 }, ct)).Refusal.ShouldBeNull();
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), width: 1600);
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 1, ct);
        e2e.ClickText("Before / after");
        await e2e.PumpUntilAsync(() => e2e.Actions.EffectiveView() is WorkbenchViewKind.Comparison, "the comparison view", ct);
        await e2e.PumpUntilAsync(() => e2e.Viewer.Split.IsOn, "the divider", ct);
        e2e.Frame();
        var canvas = e2e.Host.Screen.CanvasRect;
        var texts = e2e.Texts();

        var before = texts.Single(static t => t.Text.StartsWith("Input · ", StringComparison.Ordinal)).Bounds;
        var after = texts.Single(static t => t.Text.StartsWith("Output · ", StringComparison.Ordinal)).Bounds;
        before.X.ShouldBeLessThan(after.X, "the input tag is at the left, the output tag at the right");
        (after.X + after.Width).ShouldBeLessThanOrEqualTo(canvas.X + canvas.Width + 0.5f);
        var caption = texts.Single(static t => t.Text == "Add pedestal: input and output").Bounds;
        caption.Y.ShouldBeLessThan(before.Y, "the caption is on the top row, the split tags lower");
        before.Y.ShouldBeGreaterThan(canvas.Y + (canvas.Height * 0.75f), "the split tags sit at the foot of the canvas, as the mockup's do");
        (before.Y + before.Height).ShouldBeLessThanOrEqualTo(canvas.Y + canvas.Height + 0.5f);
        after.Y.ShouldBeGreaterThan(canvas.Y + (canvas.Height * 0.75f), "the output tag sits at the foot too");
        (after.Y + after.Height).ShouldBeLessThanOrEqualTo(canvas.Y + canvas.Height + 0.5f);
        Same(PixelAt(e2e, before.X - 3f, before.Y + (before.Height / 2f)), GuiTheme.Palette.ContentBg).ShouldBeFalse("each tag has a backing of its own");
        // The viewer's own "Before" and "After" beside the divider would say it twice, and on a narrow canvas the caption covered them.
        var besideTheDivider = canvas.X + (canvas.Width / 2f) + (13f * dpi);
        Same(PixelAt(e2e, besideTheDivider, canvas.Y + (16f * dpi)), PixelAt(e2e, besideTheDivider, canvas.Y + (2f * dpi))).ShouldBeTrue("nothing is written beside the divider");

        // The zoom is the words the viewer's zoom gives.
        var zoom = new ViewerState { ZoomToFit = true, Zoom = 0.224f };
        WorkbenchScreen<RgbaImage>.ZoomWords(zoom).ShouldBe("Fit · 22 %");
        zoom.ZoomToFit = false;
        zoom.Zoom = 1f;
        WorkbenchScreen<RgbaImage>.ZoomWords(zoom).ShouldBe("100 %");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task APlannedStepAfterAChangedOneSaysItWillBeMadeAgain(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("stale");
        (await Runner().RunAsync(folder, new WorkbenchRunOptions { Image = "m", Through = 2 }, ct)).Refusal.ShouldBeNull();
        var project = (await WorkbenchProjectFile.ReadAsync(folder, ct)).Project.ShouldNotBeNull();
        var edits = project.Images.Single().Edits.ToArray();
        edits[0] = WorkbenchFixtures.Edit("add", Amount(5));
        await WorkbenchProjectFile.WriteAsync(folder, project with { Images = [project.Images.Single() with { Edits = [.. edits] }] }, ct);
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), height: 1100);
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 2, ct);

        Joined(e2e).ShouldContain("Stale: Add pedestal will run again, so this runs again");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task PlusStepAddsAfterTheSelectedStepAndRemoveTakesItOut(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("addremove");
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), height: 1100);
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 0, ct);

        e2e.Click(e2e.Region(WorkbenchScreen<RgbaImage>.AddStepHit));
        var titles = e2e.MenuRows().Select(row => string.Join(' ', e2e.TextsIn(row))).ToArray();
        var served = titles.ToList().FindIndex(static t => t.StartsWith("Deblur stars", StringComparison.Ordinal));
        served.ShouldBeGreaterThanOrEqualTo(0, "the operations of the catalogue are offered");
        e2e.Click(e2e.MenuRows()[served]);
        await e2e.PumpUntilAsync(() => e2e.State.View?.Image?.Steps.Length == 4 && !e2e.State.IsReading, "the new step in the answer", ct);

        var project = (await WorkbenchProjectFile.ReadAsync(folder, ct)).Project.ShouldNotBeNull();
        project.Images.Single().Edits.Select(static e => e.Operation).ShouldBe(["add", "served", "add", "served"], "added after the selected step");
        e2e.State.SelectedStep.ShouldBe(1, "the new step is selected");

        e2e.ClickText("Remove");
        await e2e.PumpUntilAsync(() => e2e.State.View?.Image?.Steps.Length == 3 && !e2e.State.IsReading, "the step gone from the answer", ct);
        (await WorkbenchProjectFile.ReadAsync(folder, ct)).Project.ShouldNotBeNull().Images.Single().Edits.Select(static e => e.Operation)
            .ShouldBe(["add", "add", "served"]);
    }

    [Fact]
    public void TheLegendExplainsEveryMarkTheTreeShowsAndNoneItDoesNot()
    {
        // A crop keeps no file and wore an unexplained mark; a step switched off wore another. Each is in the legend only where the tree shows it.
        var plain = new[] { WorkbenchActions.TreeMarkFor(StepState.Kept, false), WorkbenchActions.TreeMarkFor(StepState.WillRun, false) };
        StepWording.LegendFor(plain).ShouldBe(StepWording.Legend);

        var withCrop = StepWording.LegendFor([.. plain, WorkbenchActions.TreeMarkFor(StepState.Derived, false)]);
        withCrop.ShouldContain($"{StepWording.MadeWhenNeededMark} {StepWording.MadeWhenNeeded} · ");
        withCrop.ShouldNotContain($"{StepWording.OffMark} {StepWording.Off} · ");
        withCrop[^1].ShouldBe(StepWording.Legend[^1], "the run mark stays last");
        withCrop[0].ShouldBe($"{StepWording.MadeWhenNeededMark} {StepWording.MadeWhenNeeded} · ", "a mark the tree shows comes first: the one-line legend is cut at its end, so the entries always there go first");

        StepWording.LegendFor([WorkbenchActions.TreeMarkFor(StepState.Off, false)]).ShouldContain($"{StepWording.OffMark} {StepWording.Off} · ");
    }

    [Fact]
    public void TheLightsPanelOfSeveralLightGroupsSaysEachDistinctDetailOnceAndTheSharedTemperature()
    {
        static DetectedFile Light(string name, double seconds)
            => new(name, name, Lib.Imaging.FrameType.Light, Lib.Imaging.FrameType.Light, "", false, false, seconds, "IDAS", -5f, 100, "cam");
        var short1 = Light("a_60.fits", 60);
        var short2 = Light("b_60.fits", 60);
        var long1 = Light("c_120.fits", 120);
        var capture = new DetectedCapture("f",
        [
            new DetectedGroup(DetectedGroupKind.Lights, "Lights", "10P · 60 s", [short1, short2], "10P_60s"),
            new DetectedGroup(DetectedGroupKind.Lights, "Lights", "10P · 120 s", [long1], "10P_120s"),
            new DetectedGroup(DetectedGroupKind.Lights, "Lights", "10P · 60 s", [], "10P_60s_again"),
        ], []);

        WorkbenchActions.DetailOf(capture, [short1, short2, long1], [DetectedGroupKind.Lights])
            .ShouldBe($"10P · 60 s; 10P · 120 s · {CaptureWords.Minus}5 °C", "each group's line once, joined, then the one temperature every file shares");
    }

    [Fact(Timeout = 120_000)]
    public async Task TheTreeDrawsStepsOnlyNoSourceRowAndAnImageWithNoStepKeepsItsName()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("source-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        // "track" is a source: an image with no step of its own that a step of "m" takes, as the comet workflow's track is.
        var project = WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("track", master),
            WorkbenchFixtures.Picture("m", master, WorkbenchFixtures.Edit("add", Amount(1), "track"), WorkbenchFixtures.Edit("add", Amount(2))));
        WorkbenchWorkflows.Tree(project, Catalog()).ShouldContain(static row => row.Kind == WorkflowRowKind.Source, "premise: the Lib's tree has the source row");
        await WorkbenchProjectFile.WriteAsync(folder, project, ct);
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog(), height: 1100);
        await e2e.OpenProjectAsync(folder, ct, "m");

        e2e.Actions.Tree().ShouldAllBe(static row => row.Row.EditIndex >= 0, "the mockup's tree draws steps only");
        e2e.Frame();
        e2e.Texts().ShouldNotContain(static t => t.Text == "track", "no row names the source");

        // An image with no step yet keeps its name row, so an empty workflow's tree still says what steps go on.
        var lone = _folders.Create("lone-").FullName;
        await WorkbenchProjectFile.WriteAsync(lone, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("lone", WorkbenchFixtures.WriteMaster(lone, "master", WorkbenchFixtures.Master(seed: 2)))), ct);
        await e2e.OpenProjectAsync(lone, ct);
        await e2e.PumpUntilAsync(() => e2e.State.View?.ImageName == "lone" && !e2e.State.IsReading, "the second project", ct);
        e2e.Actions.Tree().Select(static row => row.Row.Label).ShouldBe(["lone"]);
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task SwitchingWorkflowAsksOnlyAfterAChangeByHandAndSaysWhatIsReplaced(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("switch", fromAWorkflow: true);
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), height: 1100);
        await e2e.OpenProjectAsync(folder, ct);
        e2e.Actions.WorkflowTitle.ShouldBe("Quick look", "the tree's title is the workflow's name");
        Joined(e2e).ShouldContain("Quick look");
        WorkbenchWorkflows.HandChanges(e2e.State.View!.Project!).ShouldBe(0);

        // Nothing was changed by hand: no question (the project here has no capture folder, so the apply says so instead).
        e2e.Actions.SwitchWorkflow(BuiltInWorkflows.DeepSkyColour);
        e2e.State.PendingSwitch.ShouldBeNull("nothing of the person's is replaced, so nothing is asked");

        // A step added by hand in the middle is one change (the steps after it moving down are not): now the question comes
        // first, with the Lib's wording.
        await SelectAsync(e2e, 0, ct);
        e2e.Actions.AddStepAfterSelected("served");
        await e2e.PumpUntilAsync(() => e2e.State.View?.Image?.Steps.Length == 4 && !e2e.State.IsReading, "the added step", ct);
        WorkbenchWorkflows.HandChanges(e2e.State.View!.Project!).ShouldBe(1);

        e2e.Actions.SwitchWorkflow(BuiltInWorkflows.DeepSkyColour);
        e2e.State.PendingSwitch.ShouldNotBeNull().Changes.ShouldBe(1);
        e2e.Frame();
        Joined(e2e).ShouldContain(WorkbenchActions.SwitchWords(1));
        Joined(e2e).ShouldContain("results that are up to date are kept");

        e2e.ClickText("Keep my steps");
        e2e.State.PendingSwitch.ShouldBeNull();
        e2e.State.View!.Image!.Steps.Length.ShouldBe(4, "the steps are as they were");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task SwitchingTheWorkflowOfAProjectNoWorkflowWroteAsksFirst(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("custom");
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), height: 1100);
        await e2e.OpenProjectAsync(folder, ct);
        e2e.State.View!.Project!.Workflow.ShouldBeNull();

        // Every step of a project no workflow wrote is the person's: the switch asks before replacing them.
        e2e.Actions.SwitchWorkflow(BuiltInWorkflows.QuickLook);

        e2e.State.PendingSwitch.ShouldNotBeNull().Changes.ShouldBe(3);
        e2e.Frame();
        Joined(e2e).ShouldContain(WorkbenchActions.SwitchWords(3));
        e2e.ClickText("Keep my steps");
        e2e.State.PendingSwitch.ShouldBeNull();
        e2e.State.View!.Image!.Steps.Length.ShouldBe(3, "the steps are as they were");
    }
}

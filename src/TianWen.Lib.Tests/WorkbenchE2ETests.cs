using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using NSubstitute;
using Shouldly;
using TianWen.Lib.Imaging.Workbench;
using TianWen.UI.Abstractions;
using TianWen.UI.Shared;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <c>tianwen-edit</c>'s guided screen, driven through the real host at DPI 1 and 1.5 (#1642, W2): a project folder is opened and
/// the image's edits are drawn left to right, each step in the state the runner answered, a press selects a step and draws its
/// panel, and the original is shown through the viewer.
/// </summary>
[Collection("Viewer")]
public sealed class WorkbenchE2ETests : IDisposable
{
    private readonly TempFolders _folders = new();
    private readonly AddOperation _add = new("add");
    private readonly ServedOperation _served = new();

    public void Dispose() => _folders.Dispose();

    private readonly GateOperation _gate = new();

    private OperationCatalog Catalog() => new([_add, _served, _gate]);

    private WorkbenchRunner Runner() => new(Catalog());

    private static JsonObject Amount(float amount) => new() { ["amount"] = amount };

    // add 1, add 2, served, ghost (no such operation: refused), add 5 (after it: blocked).
    private async Task<(string Folder, string Master)> ProjectAsync(string name = "edit", bool refusedStep = true)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create(name + "-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        ProjectEdit[] edits = refusedStep
            ?
            [
                WorkbenchFixtures.Edit("add", Amount(1)), WorkbenchFixtures.Edit("add", Amount(2)),
                WorkbenchFixtures.Edit("served"), WorkbenchFixtures.Edit("ghost"), WorkbenchFixtures.Edit("add", Amount(5)),
            ]
            : [WorkbenchFixtures.Edit("add", Amount(1)), WorkbenchFixtures.Edit("add", Amount(2)), WorkbenchFixtures.Edit("served")];
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master, edits)), ct);
        return (folder, master);
    }

    [Fact(Timeout = 60_000)]
    public async Task AnIdleHomeScreenAsksForNoFrameAfterItsFirst()
    {
        // tianwen-edit drew 32 whole frames a second on an idle Home (20 % of the GPU's 3D engine on the laptop, 2026-12-06): the viewer's
        // texture upload flag starts set and only an upload clears it, and with no image there is never an upload, so every frame asked
        // for the next. docs/plans/damage-based-repaint.md has the GUI's half of the same lesson.
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = await WorkbenchE2E.StartSettledAsync(1f, Runner(), Catalog(), ct);
        e2e.Frame();

        e2e.Host.WantsFrame().ShouldBeFalse($"nothing changed, yet a frame is owed: texture update {e2e.ViewerState.NeedsTextureUpdate}, the screen wants {e2e.Actions.Wanted()}");
    }

    [Fact(Timeout = 60_000)]
    public async Task AnIdleProjectOnAStepWithNoPictureAsksForNoFrame()
    {
        // The other half of the idle Home: a project open on a step that has not run has no picture either, so the same flag stood set.
        var ct = TestContext.Current.CancellationToken;
        var (folder, _) = await ProjectAsync("idle", refusedStep: false);
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);
        await e2e.PumpUntilAsync(() => !e2e.State.IsReading && e2e.State.Plan is not null, "the plan of the step on show", ct);
        e2e.Frame();

        e2e.Host.WantsFrame().ShouldBeFalse($"nothing changed, yet a frame is owed: texture update {e2e.ViewerState.NeedsTextureUpdate}, the screen wants {e2e.Actions.Wanted()}");
    }

    [Fact(Timeout = 120_000)]
    public async Task AGivenUpWaitNamesWhereNewProjectStands()
    {
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog());
        using var cancelled = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await cancelled.CancelAsync();

        var ex = await Should.ThrowAsync<TimeoutException>(() => e2e.PumpUntilAsync(static () => false, "never", cancelled.Token));

        ex.Message.ShouldContain("stage ");
        ex.Message.ShouldContain("detecting: ");
        ex.Message.ShouldContain("NewProjectRefusal ");
        ex.Message.ShouldContain("folder dialog asked 0 times");
    }

    private static ImageReport Image(WorkbenchReport report) => report.Images.Single();

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheEditsAreDrawnLeftToRightEachNamedByItsOperationsTitle(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (folder, _) = await ProjectAsync();
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());

        await e2e.OpenProjectAsync(folder, ct);

        var cells = e2e.StepCells();
        cells.Length.ShouldBe(5, "one row for each edit of the image");
        for (var i = 1; i < cells.Length; i++)
        {
            cells[i].Y.ShouldBeGreaterThan(cells[i - 1].Y, "the steps run top to bottom");
            cells[i].X.ShouldBe(cells[0].X, 0.5f, "in one column");
            cells[i].Height.ShouldBe(cells[0].Height, 0.5f, "of one height");
        }

        // Named by the operation's title, with no step number (the mockup has none); an operation this computer does not know is named by its id.
        e2e.TextsIn(cells[0]).ShouldContain("Add pedestal");
        e2e.TextsIn(cells[1]).ShouldContain("Add pedestal");
        e2e.TextsIn(cells[2]).ShouldContain("Deblur stars");
        e2e.TextsIn(cells[3]).ShouldContain("ghost");
        e2e.TextsIn(cells[4]).ShouldContain("Add pedestal");
        for (var i = 0; i < cells.Length; i++)
        {
            e2e.TextsIn(cells[i]).ShouldNotContain((i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), $"step {i + 1} wears no number");
        }
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task EachStepsStateComesFromTheRunnersAnswerInWordsAndMarksAndNotFromAPress(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (folder, _) = await ProjectAsync();
        // Two steps made, so the runner can say kept for them.
        (await Runner().RunAsync(folder, new WorkbenchRunOptions { Image = "m", Through = 1 }, ct)).Refusal.ShouldBeNull();
        var runsBefore = _add.Runs;
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());

        await e2e.OpenProjectAsync(folder, ct);

        var expected = Image(await Runner().StatusAsync(folder, "m", ct)).Steps;
        expected.Select(static s => s.State).ShouldBe(
            [StepState.Kept, StepState.Kept, StepState.WillRun, StepState.Refused, StepState.Blocked],
            "the project holds two kept steps, a step that will run, one the runner refuses and one behind it");
        var cells = e2e.StepCells();
        for (var i = 0; i < expected.Length; i++)
        {
            var texts = e2e.TextsIn(cells[i]).ToArray();
            e2e.StepWords(i).ShouldBe(expected[i].Words, $"step {i + 1} says its state in the runner's words");
            texts.ShouldContain(WorkbenchActions.TreeMarkFor(expected[i].State, expected[i].ChangedSinceLastRun), $"step {i + 1} wears the mark of its state");
        }

        e2e.TextsIn(cells[0]).ShouldContain("✓", "a kept step has a tick");
        e2e.TextsIn(cells[2]).ShouldNotContain("✓", "a step that will run has none");

        // A press selects and asks nothing: no step ran, and no state moved.
        e2e.Click(cells[2]);
        e2e.Click(cells[3]);
        _add.Runs.ShouldBe(runsBefore, "a press runs nothing");
        Image(await Runner().StatusAsync(folder, "m", ct)).Steps.Select(static s => s.State).ShouldBe(expected.Select(static s => s.State));
        e2e.State.View!.Image!.Steps.Select(static s => s.State).ShouldBe(expected.Select(static s => s.State), "the bar still shows the runner's answer");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ARefusedAndABlockedStepSayWhyInTheirPanels(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (folder, _) = await ProjectAsync();
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);
        var expected = Image(await Runner().StatusAsync(folder, "m", ct)).Steps;
        expected[3].Message.ShouldNotBeNullOrWhiteSpace("the runner says why a step is refused");
        expected[4].Message.ShouldNotBeNullOrWhiteSpace("and why one behind it is blocked");

        e2e.Click(e2e.StepCells()[3]);
        Normalise(e2e.PanelText()).ShouldContain(Normalise(expected[3].Message!), Case.Insensitive, "a refused step's panel carries the runner's reason");

        e2e.Click(e2e.StepCells()[4]);
        Normalise(e2e.PanelText()).ShouldContain(Normalise(expected[4].Message!), Case.Insensitive, "and a blocked one's");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task APressSelectsAStepAndDrawsItsSummarySettingsServedByAndCommandLine(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (folder, _) = await ProjectAsync("panel", refusedStep: false);
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), height: 1500);
        await e2e.OpenProjectAsync(folder, ct);
        var report = Image(await Runner().StatusAsync(folder, "m", ct));

        // The second step: an add by 2.
        e2e.Click(e2e.StepCells()[1]);
        e2e.State.SelectedStep.ShouldBe(1);
        var panel = Normalise(e2e.PanelText());
        panel.ShouldStartWith("Add pedestal", Case.Insensitive, "the title, and no step number");
        e2e.Regions().Any(static r => r.Result is HitResult.ButtonHit { Action: WorkbenchScreen<RgbaImage>.StepSwitchHit }).ShouldBeTrue("the step's switch beside it");
        panel.ShouldContain(Normalise(_add.Description.Summary), Case.Insensitive, "what the operation does");
        e2e.TextsIn(e2e.Host.Screen.PanelRect).ShouldNotContain("Settings", "the mockup has no Settings heading");
        // A setting a person does not change every time is folded under More settings; opened, it is a row by its name, and what it does
        // is said on hover, never as a paragraph under it.
        e2e.ClickText(e2e.Texts().Single(static t => t.Text.StartsWith("More settings", StringComparison.Ordinal)).Text);
        panel = Normalise(e2e.PanelText());
        panel.ShouldContain("amount", Case.Insensitive, "a setting by its name");
        e2e.Regions().Any(r => r.Tooltip is { } tip && tip.Contains(_add.Description.Settings[0].Summary, StringComparison.Ordinal)).ShouldBeTrue("and what it does, on hover");
        e2e.Actions.SettingControls().Single().Value.ShouldBe("2", "its value as the operation reads it, in its field");
        panel.ShouldContain("Command line");
        e2e.ClickText("Command line \u2304");
        // A long argument is broken into pieces that each fit, so every character is painted: without the spaces between
        // pieces the panel holds the whole line, and no word lies outside the panel.
        Compact(e2e.PanelText()).ShouldContain(Compact(StepCommandLine.Display(report.Steps[1].CommandLine)), Case.Insensitive,
            "the command line, wrapped into the panel and not cut");
        var panelRect = PanelRect(e2e);
        e2e.Texts().Where(t => t.Bounds.Y >= panelRect.Y && t.Bounds.Y < panelRect.Y + panelRect.Height && t.Bounds.X >= panelRect.X)
            .Where(t => t.Bounds.X < panelRect.X + panelRect.Width)
            .ShouldAllBe(t => t.Bounds.X + t.Bounds.Width <= panelRect.X + panelRect.Width + 0.5f, "no word of the panel runs past its edge");

        // A number is a field of its own now (the panel edits settings).
        var inputs = new System.Collections.Generic.List<TextInputState>();
        e2e.Host.Screen.CollectRegisteredTextInputs(inputs);
        inputs.Count.ShouldBe(1, "the one number setting is a field");

        // The third step is served: the panel says by what.
        e2e.Click(e2e.StepCells()[2]);
        var served = Normalise(e2e.PanelText());
        served.ShouldContain("Served by", Case.Insensitive);
        served.ShouldContain("Test/Backend", Case.Insensitive);
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task CopyPutsTheSelectedStepsCommandLineOnTheClipboard(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (folder, _) = await ProjectAsync("copy", refusedStep: false);
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), height: 1500);
        await e2e.OpenProjectAsync(folder, ct);
        var report = Image(await Runner().StatusAsync(folder, "m", ct));
        e2e.Click(e2e.StepCells()[1]);

        e2e.ClickText("Command line \u2304");
        e2e.Click(e2e.Region("Copy"));

        e2e.Clipboard.ShouldBe([StepCommandLine.Display(report.Steps[1].CommandLine)], "the whole line, not what the panel could show");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheOriginalViewShowsTheImagesFileThroughTheViewer(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (folder, master) = await ProjectAsync("original", refusedStep: false);
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());

        await e2e.OpenProjectAsync(folder, ct);
        // The canvas shows the step's output, which the first step has not made: Input is the original, drawn through the viewer.
        e2e.Click(e2e.Region("View:Original"));
        await e2e.PumpUntilAsync(() => e2e.Controller.Document is { } document
            && string.Equals(document.FilePath, master, StringComparison.OrdinalIgnoreCase), "the original to open", ct);
        e2e.Frame();

        string.Equals(e2e.Controller.Document!.FilePath, master, StringComparison.OrdinalIgnoreCase).ShouldBeTrue("the viewer holds the image's original");
        var canvas = e2e.Host.Screen.CanvasRect;
        canvas.Width.ShouldBeGreaterThan(0f);
        e2e.Viewer.ImageArea.X.ShouldBeGreaterThanOrEqualTo(canvas.X - 0.5f, "the viewer paints inside the canvas the layout placed");
        e2e.Viewer.ImageArea.Width.ShouldBeLessThanOrEqualTo(canvas.Width + 0.5f);
        e2e.State.OriginalNote.ShouldBeNull();
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task AnOriginalThatIsAFolderOfFramesSaysSoInWords(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("frames-").FullName;
        var frames = Directory.CreateDirectory(Path.Combine(folder, "lights")).FullName;
        await WorkbenchProjectFile.WriteAsync(folder,
            WorkbenchFixtures.Project(WorkbenchFixtures.Picture("night", frames, WorkbenchFixtures.Edit("add", Amount(1)))), ct);
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());

        await e2e.OpenProjectAsync(folder, ct);

        e2e.State.OriginalNote.ShouldNotBeNull();
        e2e.Click(e2e.Region("View:Original"));
        Normalise(string.Join(' ', e2e.Texts().Select(static t => t.Text))).ShouldContain("folder of frames", Case.Insensitive);
        e2e.Controller.Document.ShouldBeNull("nothing was given to the viewer");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheTopBarHoldsTheProjectAndOpenProjectAndNothingForScreensThatDoNotExist(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (folder, _) = await ProjectAsync("topbar", refusedStep: false);
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);

        var topBar = new RectF32(0, 0, e2e.Renderer.Width, e2e.Region("View:Result").Y);
        var words = string.Join(' ', e2e.TextsIn(topBar));
        words.ShouldContain(Path.GetFileName(folder), Case.Sensitive, "the project folder");
        words.ShouldNotContain(DesktopAppIdentity.WorkbenchName, Case.Sensitive, "the app's name is the window title's, not drawn in the bar");
        words.ShouldContain("Open… ›");
        words.ShouldContain("New project");
        foreach (var absent in new[] { "Guided", "Stack", "Process", "Workflow" })
        {
            words.ShouldNotContain(absent, Case.Insensitive, $"nothing in the top bar for {absent}");
        }

        // One image: no choice of image is offered.
        e2e.Regions().Any(static r => r.Result is HitResult.ButtonHit hit && hit.Action.StartsWith("Image:", StringComparison.Ordinal))
            .ShouldBeFalse("an image choice only where the project has more than one");
    }

    // Selects a step by pressing its cell and pumps until the runner's status through it is on the bar.
    private static async Task SelectAsync(WorkbenchE2E e2e, int index, System.Threading.CancellationToken ct)
    {
        e2e.Click(e2e.StepCells()[index]);
        await e2e.PumpUntilAsync(() => e2e.State.Plan is { } plan && plan.Index == index, $"the status through step {index + 1}", ct);
    }

    private static async Task SettleAsync(WorkbenchE2E e2e, System.Threading.CancellationToken ct)
        => await e2e.PumpUntilAsync(() => !e2e.Actions.Jobs.IsRunning && e2e.State.Plan is not null && !e2e.State.IsReading, "the run to end and the bar to show the runner's answer", ct);

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task SelectingAStepSaysBeforeAnythingRunsWhichEarlierStepsWillRunAndWhichAreKeptAndTheButtonSaysWhatItWillDo(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (folder, _) = await ProjectAsync("plan", refusedStep: false);
        (await Runner().RunAsync(folder, new WorkbenchRunOptions { Image = "m", Through = 0 }, ct)).Refusal.ShouldBeNull();
        var runs = _add.Runs;
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);
        e2e.State.SelectedStep.ShouldBe(0);
        await e2e.PumpUntilAsync(() => e2e.State.Plan is not null, "the first plan", ct);

        await SelectAsync(e2e, 2, ct);

        var cells = e2e.StepCells();
        e2e.StepWords(0).ShouldBe("kept", "step 1 is in the store");
        e2e.StepWords(1).ShouldBe("will run", "step 2 is not, and step 3 needs it");
        e2e.StepWords(2).ShouldBe("will run");
        e2e.Actions.RunToHereOffer().Label.ShouldBe("Runs Add pedestal, then Deblur stars. Step 1 is kept.", "the offer says what runs, by name, and what is kept");
        _add.Runs.ShouldBe(runs, "selecting ran nothing");

        await SelectAsync(e2e, 0, ct);
        e2e.Actions.RunToHereOffer().CanRun.ShouldBeFalse("nothing to run where the step is kept");

        await SelectAsync(e2e, 1, ct);
        e2e.Actions.RunToHereOffer().Label.ShouldBe("Runs Add pedestal. Step 1 is kept.", "with nothing before it to run first it names the one step");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task RunToHereMakesTheStepsResultAndTheBarThenShowsTheRunnersAnswer(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (folder, _) = await ProjectAsync("runhere", refusedStep: false);
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 1, ct);

        e2e.ClickRun();
        await SettleAsync(e2e, ct);

        _add.Runs.ShouldBe(2, "steps 1 and 2 ran, and nothing after");
        var cells = e2e.StepCells();
        var answer = Image(await Runner().StatusAsync(folder, "m", ct)).Steps;
        for (var i = 0; i < cells.Length; i++)
        {
            e2e.StepWords(i).ShouldBe(answer[i].Words, $"step {i + 1} shows the runner's state after the run");
        }

        answer[0].State.ShouldBe(StepState.Kept);
        answer[1].State.ShouldBe(StepState.Kept);
        answer[2].State.ShouldBe(StepState.WillRun);
        Normalise(e2e.ScreenText()).ShouldContain("Ran 2 steps: Add pedestal.", Case.Sensitive, "the job strip says what the run ran, not only that it finished");

        // Step 2 is up to date and so is step 1: the plan says nothing runs, and does not list step 1 as if it alone were kept.
        await e2e.PumpUntilAsync(() => e2e.State.Plan is { Index: 1 } && e2e.StepWords(1) == answer[1].Words, "the plan of the kept step", ct);
        e2e.Actions.EmptyStateWords().ShouldBe("Up to date: nothing to run.");
        // What a person sees: the Run button is disabled and its hover is that one sentence.
        e2e.Actions.RunToHereOffer().CanRun.ShouldBeFalse("nothing needs running");
        var run = e2e.Texts().Single(static t => t.Text.StartsWith("▶ Run to ", StringComparison.Ordinal)).Bounds;
        e2e.TooltipAt(run).ShouldBe(WorkbenchActions.NothingToRunWords, "the disabled Run says why on hover, in the plan's own words");
        e2e.Actions.RunToHereOffer().Label.ShouldBe(WorkbenchActions.NothingToRunWords, "one wording, not the plan's and another for the offer");
    }

    [Fact]
    public void AStepARunMadeIsItsProjectsNotAnotherWithTheSameImageName()
    {
        // Two projects made from one template have the same image names: a step the run made in one is not a step of the other.
        var state = WorkbenchJobState.Idle with { Folder = "C:/nights/a/workdir", MadeAt = [("night-stack", 1)] };

        state.MadeStep("C:/nights/a/workdir", "night-stack", 1).ShouldBeTrue();
        state.MadeStep("C:/nights/b/workdir", "night-stack", 1).ShouldBeFalse("another project's step of the same name and place");
        state.MadeStep("C:/nights/a/workdir", "night-stack", 2).ShouldBeFalse();
    }

    [Fact]
    public void AFinishedRunSaysWhatItMadeOrThatNothingNeededMaking()
    {
        WorkbenchJobState.FinishedWords([]).ShouldBe("Nothing to run: every step was up to date.");
        WorkbenchJobState.FinishedWords(["Grade"]).ShouldBe("Ran Grade: it is up to date.");
        WorkbenchJobState.FinishedWords(["Calibrate", "Grade", "Stack"]).ShouldBe("Ran 3 steps: Calibrate, Grade and Stack.");
        WorkbenchJobState.FinishedWords(["Add pedestal", "Add pedestal"]).ShouldBe("Ran 2 steps: Add pedestal.");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ARunToTheEndOfTheListStopsAtTheFirstRefusedStepAndSaysWhy(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (folder, _) = await ProjectAsync("runon");
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);
        await e2e.PumpUntilAsync(() => e2e.State.Plan is not null, "the first plan", ct);

        e2e.Actions.Jobs.TryStart(folder, "m", through: null).ShouldBeTrue();
        await SettleAsync(e2e, ct);

        _add.Runs.ShouldBe(2, "the adds before the refused step ran, and the one behind it did not");
        var reason = Image(await Runner().StatusAsync(folder, "m", ct)).Steps[3].Message.ShouldNotBeNull();
        e2e.State.SelectedStep.ShouldBe(3, "the step that stopped the run is selected");
        var panel = Normalise(e2e.ScreenText());
        panel.ShouldContain("Stopped at ghost (refused): ", Case.Sensitive);
        panel.ShouldContain(Normalise(reason), Case.Insensitive, "and why");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task OneRunAtATimeTheJobPanelShowsTheStepItsFractionAndItsLinesAndCancelEndsItWithTheBarShowingTheRunnersState(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("gate-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master,
            WorkbenchFixtures.Edit("add", Amount(1)), WorkbenchFixtures.Edit("gate"))), ct);
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 1, ct);

        e2e.ClickRun();
        await e2e.PumpFramesUntilAsync(() => _gate.Started.Task.IsCompleted && e2e.Actions.Jobs.State.Fraction is not null, "the step at its gate", ct);

        var panel = Normalise(e2e.ScreenText());
        panel.ShouldContain("Remove hot pixels: 50 %", Case.Sensitive, "the running step, and its fraction in words");
        Normalise(string.Join(' ', e2e.Texts().Select(static t => t.Text))).ShouldContain("at the gate", Case.Sensitive, "the run's line, in the Log view a step with no image shows");
        // The step's line is as the step said it: the log names the step in its own "Remove hot pixels: ..." lines, never by the runner's "[m 2 gate]".
        e2e.Actions.Jobs.State.Lines.ShouldContain("at the gate");
        e2e.Actions.Jobs.State.Lines.ShouldNotContain(static l => l.StartsWith('['));
        e2e.Texts().ShouldContain(t => t.Text == "■ Stop");
        // The taskbar button shows the same run: half done, as the strip says.
        e2e.Actions.TaskbarProgress().ShouldBe(new WindowProgress(WindowProgressKind.Normal, 0.5f), "the run's fraction on the taskbar button");
        e2e.Actions.RunToHereOffer().CanRun.ShouldBeFalse("no start is offered while one runs (the toolbar dims its Run)");
        e2e.Actions.Jobs.TryStart(folder, "m", through: null).ShouldBeFalse();

        e2e.ClickText("■ Stop");
        await SettleAsync(e2e, ct);

        e2e.Actions.Jobs.State.Outcome.ShouldBe(WorkbenchJobOutcome.Cancelled);
        e2e.Actions.TaskbarProgress().ShouldBe(WindowProgress.None, "no run, a plain taskbar button");
        Normalise(e2e.ScreenText()).ShouldContain("The run was cancelled.", Case.Sensitive);
        var answer = Image(await Runner().StatusAsync(folder, "m", ct)).Steps;
        answer[0].State.ShouldBe(StepState.Kept, "step 1 finished before the gate");
        var cells = e2e.StepCells();
        e2e.StepWords(1).ShouldBe(answer[1].Words, "the tree shows what the runner says after the cancel");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ResultShowsTheSelectedStepsStoredResultAndComparisonItsInputAgainstItsResultThroughTheSplit(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (folder, master) = await ProjectAsync("views", refusedStep: false);
        (await Runner().RunAsync(folder, new WorkbenchRunOptions { Image = "m", Through = 1 }, ct)).Refusal.ShouldBeNull();
        var steps = Image(await Runner().StatusAsync(folder, "m", ct)).Steps;
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);
        await e2e.PumpUntilAsync(() => e2e.Controller.Document is not null, "the original", ct);
        await SelectAsync(e2e, 1, ct);

        e2e.Click(e2e.Region("View:Result"));
        // The step has a result, so Output is already what the canvas shows: a press on it chooses nothing new.
        e2e.State.ChosenView.ShouldBeNull("no view is chosen until the person picks another than the one shown");
        await e2e.PumpUntilAsync(() => SameFile(e2e.Controller.Document?.FilePath, steps[1].Output), "step 2's result to open", ct);
        e2e.Viewer.Split.IsOn.ShouldBeFalse();

        e2e.Click(e2e.Region("View:Comparison"));
        e2e.State.ChosenView.ShouldBe(WorkbenchViewKind.Comparison, "a press on another view chooses it");
        await e2e.PumpUntilAsync(() => e2e.Viewer.Split.IsOn && SameFile(e2e.Controller.Document?.FilePath, steps[1].Output), "the comparison", ct);
        e2e.Viewer.Split.Mode.ShouldBe(SplitCompare.BeforePixels, "the input's pixels were retained, so the split compares pixels");
        e2e.Viewer.Card.Retentions.ShouldBe(1, "the input's textures moved aside");
        e2e.Viewer.Card.BeforeUploads.ShouldBe(0, "and were not uploaded once more");
        e2e.Viewer.HasBeforeImageTextures.ShouldBeTrue();
        SameFile(e2e.Viewer.Split.BeforeDocument?.FilePath, steps[0].Output).ShouldBeTrue("the left half is the step's input");
        e2e.Viewer.Split.BeforeGeneration.ShouldBe(e2e.ViewerState.SourceGeneration, "the before belongs to what is on show");

        // Step 1's input is the original file; step 2's is step 1's stored result, which is what Input shows for step 2.
        e2e.Click(e2e.Region("View:Original"));
        await e2e.PumpUntilAsync(() => SameFile(e2e.Controller.Document?.FilePath, steps[0].Output) && !e2e.Viewer.Split.IsOn, "step 2's input", ct);
        e2e.Viewer.HasBeforeImageTextures.ShouldBeFalse("leaving the comparison frees the retained pixels");
    }

    /// <summary>
    /// What only the workbench compares: a picture beside one of another kind or size. Each half is as the step's own Input and Output views show it. A
    /// linear input beside its stretched output was drawn by the output's stretch, black, and a turned one was pulled into the other's shape.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData("stretch", 1f)]
    [InlineData("stretch", 1.5f)]
    [InlineData("resize", 1f)]
    [InlineData("rotate", 1f)]
    [InlineData("rotate", 1.5f)]
    public async Task EachHalfOfAComparisonIsThePictureTheStepsOwnViewsShow(string operation, float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("halves-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        var settings = operation switch { "resize" => new JsonObject { ["scale"] = 0.5 }, "rotate" => new JsonObject { ["angle"] = 90 }, _ => new JsonObject() };
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master, WorkbenchFixtures.Edit(operation, settings))), ct);
        var catalog = new OperationCatalog([new StretchOperation(), new ResizeOperation(), new RotateOperation()]);
        (await new WorkbenchRunner(catalog).RunAsync(folder, new WorkbenchRunOptions { Image = "m", Through = 0 }, ct)).Refusal.ShouldBeNull();
        var step = Image(await new WorkbenchRunner(catalog).StatusAsync(folder, "m", ct)).Steps.Single();
        step.State.ShouldBe(StepState.Kept);
        await using var e2e = WorkbenchE2E.Start(dpi, new WorkbenchRunner(catalog), catalog, (uint)(1400 * dpi), (uint)(800 * dpi));
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 0, ct);

        // Held, so that the cache gives back the very documents that were looked at. An input that is opened anew for a comparison is on show for a
        // frame or two, too short for its stars to be found, and its sky is then read with them in it: a difference nobody sees, but these pixels would.
        var seen = new List<AstroImageDocument?>();
        var (input, inputQuad) = await LookAsync("View:Original", master);
        var (output, outputQuad) = await LookAsync("View:Result", step.Output);
        var (halves, _) = await LookAsync("View:Comparison", step.Output);
        var divider = Looks.Divider(e2e.Viewer) ?? throw new InvalidOperationException("no divider");

        Looks.ShouldBeTheSame(halves, output, e2e.Renderer.Surface.Width, e2e.Viewer, divider, float.MaxValue, "the right half against the output");
        var (after, before) = e2e.Viewer.Quads;
        after.ShouldBe(outputQuad);
        if (operation != "rotate")
        {
            Looks.ShouldBeTheSame(halves, input, e2e.Renderer.Surface.Width, e2e.Viewer, 0f, divider, "the left half against the input");
            before.ShouldBe(inputQuad);
            return;
        }

        // Turned by a quarter it has the other shape: its own, at the output's scale, about the same middle.
        (before.Width / before.Height).ShouldBe((float)WorkbenchFixtures.W / WorkbenchFixtures.H, 0.01f);
        (after.Width / after.Height).ShouldBe((float)WorkbenchFixtures.H / WorkbenchFixtures.W, 0.01f);
        (before.Width / WorkbenchFixtures.W).ShouldBe(after.Width / WorkbenchFixtures.H, 0.01f);
        (before.X + (before.Width / 2f)).ShouldBe(after.X + (after.Width / 2f), 0.01f);
        (before.Y + (before.Height / 2f)).ShouldBe(after.Y + (after.Height / 2f), 0.01f);

        async Task<(byte[] Pixels, RectF32 Quad)> LookAsync(string view, string? file)
        {
            e2e.Click(e2e.Region(view));
            await e2e.PumpUntilAsync(() => SameFile(e2e.Controller.Document?.FilePath, file) && !e2e.Controller.IsMeasuringPicture && !e2e.ViewerState.NeedsTextureUpdate
                && (Looks.Divider(e2e.Viewer) is not null) == (view == "View:Comparison"), view, ct);
            e2e.Viewer.PaintsPicture = true;
            e2e.Frame();
            e2e.Viewer.PaintsPicture = false;
            seen.Add(e2e.Controller.Document);
            return ([.. e2e.Renderer.Surface.Pixels], e2e.Viewer.Quads.Picture);
        }
    }

    /// <summary>
    /// A comparison is two pictures in order, and the second is asked for once the first is on the card. The frame that puts it there asks for no other, so with both
    /// pictures in memory and their stars known the second waited for the next move of the mouse.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task BothHalvesOfAComparisonComeOnShowWithoutAMoveOfTheMouse()
    {
        var ct = TestContext.Current.CancellationToken;
        var (folder, _) = await ProjectAsync("idle-comparison", refusedStep: false);
        (await Runner().RunAsync(folder, new WorkbenchRunOptions { Image = "m", Through = 1 }, ct)).Refusal.ShouldBeNull();
        var steps = Image(await Runner().StatusAsync(folder, "m", ct)).Steps;
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 1, ct);
        // Held, so that the cache gives them back as they are: measured.
        var seen = new List<AstroImageDocument?>();
        foreach (var (view, file) in new[] { ("View:Original", steps[0].Output), ("View:Result", steps[1].Output) })
        {
            e2e.Click(e2e.Region(view));
            await e2e.PumpUntilAsync(() => SameFile(e2e.Controller.Document?.FilePath, file) && !e2e.Controller.IsMeasuringPicture && !e2e.ViewerState.NeedsTextureUpdate, view, ct);
            seen.Add(e2e.Controller.Document);
        }

        e2e.Click(e2e.Region("View:Comparison"));
        await e2e.PumpWhenAskedAsync(() => Looks.Divider(e2e.Viewer) is not null && SameFile(e2e.Controller.Document?.FilePath, steps[1].Output), "both halves", ct);

        seen.ShouldAllBe(static each => each != null);
        Looks.EachStepOfTheDividerRepaintsItsStripAlone(e2e.Loop, e2e.Pointer, e2e.Viewer, () => e2e.State.NeedsRedraw = true);
    }

    /// <summary>The values under the pointer are in the strip at the foot of the window and nowhere else. Every pixel the pointer crossed repainted the whole window.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task AMoveOverThePictureRepaintsThePixelStripAlone(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (folder, _) = await ProjectAsync("strip", refusedStep: false);
        (await Runner().RunAsync(folder, new WorkbenchRunOptions { Image = "m", Through = 1 }, ct)).Refusal.ShouldBeNull();
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 1, ct);
        await ShowAsync(e2e, "View:Original", Image(await Runner().StatusAsync(folder, "m", ct)).Steps[0].Output, ct);
        var picture = e2e.Viewer.CurrentImageRect;
        var (x, y) = (picture.X + (picture.Width * 0.5f), picture.Y + (picture.Height * 0.5f));
        // Onto the picture first: what the pointer leaves on its way is the router's to repaint.
        e2e.Pointer(new InputEvent.MouseMove(x, y));
        e2e.Settle();
        var before = e2e.ScreenText();

        // No await from here on: every frame and every move is on the one thread, as in the program.
        e2e.Pointer(new InputEvent.MouseMove(x + (picture.Width * 0.1f), y)).ShouldBeTrue();
        e2e.Loop.Ask().ShouldBeTrue();
        e2e.Loop.Draw();
        var strip = e2e.Loop.Repainted.ShouldHaveSingleItem("the picture has not moved");
        (strip.Width, strip.Y + strip.Height).ShouldBe((1600f, 1000f), "the strip at the foot of the window");
        e2e.ScreenText().ShouldNotBe(before, "premise: another pixel is named");
        string.Join(' ', e2e.TextsIn(strip)).ShouldStartWith("x ");
        e2e.Loop.Ask().ShouldBeFalse("nothing else has changed");

        e2e.Click(e2e.Region("View:Log"));
        e2e.Settle();
        e2e.Pointer(new InputEvent.MouseMove(x, y));
        e2e.Settle();
        e2e.Pointer(new InputEvent.MouseMove(x + (picture.Width * 0.1f), y)).ShouldBeFalse("the log is on show, and no pixel");
        e2e.Loop.Ask().ShouldBeFalse();
    }

    private readonly record struct ASignal;

    /// <summary>The signals that were posted in a frame are handed out after it, and what one of them asked for went with that frame's own wishes (<see cref="ViewerLoopTests"/> for the other window).</summary>
    [Fact]
    public async Task WhatASignalAsksForAfterAFrameGetsAFrame()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = await WorkbenchE2E.StartSettledAsync(1f, Runner(), Catalog(), ct);
        e2e.Settle();
        e2e.Loop.LeftAloneFor.ShouldBe(FrameDemand.IdleInterval);
        e2e.Bus.Subscribe<ASignal>(_ => e2e.State.NeedsRedraw = true);

        e2e.Bus.Post(new ASignal());
        e2e.Frame();

        e2e.Loop.Ask().ShouldBeTrue("what it changed is not in that frame");
        e2e.Loop.Draw();
        e2e.Loop.Ask().ShouldBeFalse("once");
    }

    private static async Task<AstroImageDocument> ShowAsync(WorkbenchE2E e2e, string view, string? file, CancellationToken ct)
    {
        e2e.Click(e2e.Region(view));
        await e2e.PumpUntilAsync(() => SameFile(e2e.Controller.Document?.FilePath, file) && !e2e.Controller.IsMeasuringPicture && !e2e.ViewerState.NeedsTextureUpdate, view, ct);
        return e2e.Controller.Document.ShouldNotBeNull();
    }

    /// <summary>Nothing on the window changes while a picture is read, so nothing is drawn: it was, at the display's rate.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TheWindowIsQuietWhileAPictureIsRead()
    {
        var ct = TestContext.Current.CancellationToken;
        var (folder, _) = await ProjectAsync("quiet", refusedStep: false);
        (await Runner().RunAsync(folder, new WorkbenchRunOptions { Image = "m", Through = 1 }, ct)).Refusal.ShouldBeNull();
        var steps = Image(await Runner().StatusAsync(folder, "m", ct)).Steps;
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 1, ct);
        var original = await ShowAsync(e2e, "View:Original", steps[0].Output, ct);
        await ShowAsync(e2e, "View:Result", steps[1].Output, ct);
        original.LetPlanesGo();
        await original.PlanesGoing;
        await original.ReloadGate.WaitAsync(ct);

        e2e.Click(e2e.Region("View:Original"));
        e2e.Settle();
        e2e.Controller.IsLoadPending.ShouldBeTrue("premise: it is being read");
        e2e.Loop.LeftAloneFor.ShouldBe(TimeSpan.Zero, "which the window looks for itself");
        original.ReloadGate.Release();
        await e2e.PumpWhenAskedAsync(() => ReferenceEquals(e2e.Controller.Document, original) && !e2e.ViewerState.NeedsTextureUpdate, "the original", ct);

        // Nor while the pixels of the picture on show are read back for another channel.
        await e2e.PumpUntilAsync(() => e2e.Controller is { Document.Findings.Stars: not null, IsMeasuringPicture: false }, "the stars", ct);
        original.PlaneBudgetBytes = 0;
        original.ReleasePlanesAfterLoad().ShouldBeTrue("premise: a big picture gives its pixels up");
        await original.ReloadGate.WaitAsync(ct);
        (e2e.ViewerState.ChannelView, e2e.ViewerState.NeedsTextureUpdate) = (ChannelView.Blue, true);
        e2e.Settle();
        e2e.ViewerState.NeedsTextureUpdate.ShouldBeTrue("they are still being read");
        original.ReloadGate.Release();
        await e2e.PumpWhenAskedAsync(() => !e2e.ViewerState.NeedsTextureUpdate, "the blue channel", ct);
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task AComparisonTheCardHasNoRoomForSaysSoInWordsAndShowsTheResultAlone(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (folder, _) = await ProjectAsync("declined", refusedStep: false);
        (await Runner().RunAsync(folder, new WorkbenchRunOptions { Image = "m", Through = 1 }, ct)).Refusal.ShouldBeNull();
        var steps = Image(await Runner().StatusAsync(folder, "m", ct)).Steps;
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        e2e.Viewer.Card.HasNoRoom = true;
        await e2e.OpenProjectAsync(folder, ct);
        await e2e.PumpUntilAsync(() => e2e.Controller.Document is not null, "the original", ct);
        await SelectAsync(e2e, 1, ct);

        e2e.Click(e2e.Region("View:Comparison"));
        await e2e.PumpWhenAskedAsync(() => e2e.Actions.ComparisonRefusal is not null && SameFile(e2e.Controller.Document?.FilePath, steps[1].Output), "the refusal", ct);

        e2e.Viewer.Split.IsOn.ShouldBeFalse("no before pixels, so no split");
        Normalise(e2e.PanelText()).ShouldContain("The result is shown alone. Not enough memory to show the picture from before.", Case.Sensitive, "said in words");

        e2e.Click(e2e.Region("View:Original"));
        await e2e.PumpUntilAsync(() => e2e.Actions.ComparisonRefusal is null, "the note to clear with another picture", ct);
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task AStepWithNoFileOfItsOwnSaysSoInWordsAndTheChoiceIsNotOffered(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var (folder, _) = await ProjectAsync("nofile", refusedStep: false);
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 1, ct);

        e2e.Texts().ShouldContain(t => t.Text == "Input");
        e2e.Texts().ShouldContain(t => t.Text == "Output", "the output is always chosen, and says so on the canvas when there is none");
        e2e.Texts().ShouldContain(t => t.Text == "Before / after", "the three views are always offered");
        e2e.RegionOfLabel("Before / after").Tooltip.ShouldNotBeNullOrEmpty("step 2 is not made yet: the segment says why on hover");
        e2e.Texts().ShouldContain(t => t.Text == "Log of the last run", "a step with no image shows its Log");
        e2e.Texts().ShouldNotContain(t => t.Text == "Add pedestal has no output yet", "the empty card is gone");
        e2e.RegionOfLabel("Output").Tooltip.ShouldNotBeNullOrEmpty("the Output segment says why it is dimmed");

        // The unknown operation is refused: nothing was made, and the words say so.
        var (refusedFolder, _) = await ProjectAsync("nofile2");
        await e2e.OpenProjectAsync(refusedFolder, ct);
        await SelectAsync(e2e, 3, ct);
        e2e.Texts().ShouldContain(t => t.Text == "Log of the last run", "the refused step shows its Log");
        e2e.Texts().ShouldContain(t => t.Text == "Before / after");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheImageDropdownListsEveryImageAndAPickShowsThatImageDirectly(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ImagesProjectAsync("images-", ct);
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct, "a");
        e2e.MenuRows().ShouldBeEmpty("the menu is closed until the box is pressed");
        // One dropdown look: the box draws the small chevron as text (MenuBox), closed and open. The engine's DropdownBox draws its
        // filled triangle as an icon and holds no such text, so a box built from it again fails here.
        e2e.TextsIn(e2e.Region(WorkbenchScreen<RgbaImage>.ImageChoiceHit)).ShouldContain("⌄", "the closed box's chevron");

        foreach (var (pick, expected) in new[] { (2, "c"), (0, "a"), (1, "b") })
        {
            e2e.Click(e2e.Region(WorkbenchScreen<RgbaImage>.ImageChoiceHit));
            e2e.TextsIn(e2e.Region(WorkbenchScreen<RgbaImage>.ImageChoiceHit)).ShouldContain("⌄", "the open box's chevron, the same mark");
            var rows = e2e.MenuRows();
            rows.Length.ShouldBe(3, "every image of the project is a row");
            e2e.TextsIn(rows[pick]).ShouldContain(expected);

            e2e.Click(rows[pick]);
            await e2e.PumpUntilAsync(() => e2e.State.View?.ImageName == expected && !e2e.State.IsReading, $"image {expected} on show", ct);
            e2e.MenuRows().ShouldBeEmpty("a pick closes the menu");
            e2e.State.SelectedStep.ShouldBe(0, "a new image's first step is selected");
            e2e.TextsIn(e2e.Region(WorkbenchScreen<RgbaImage>.ImageChoiceHit)).ShouldContain(expected, "the box names the image on show");
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task ImagesThatGoOnFromOneAnotherAreTheTreeAndTheBarOffersNoChoiceOfThem()
    {
        // The mockup's bar names no image: images that go on from one another are the one tree of steps on the left, each row opening its
        // image, so a choice of them in the bar said the tree again (10p's "10p_slice-stack" box). Images that start apart still have it.
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("lineage-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("m", master, WorkbenchFixtures.Edit("add", Amount(1))),
            new ProjectImage { Name = "m-more", From = "m", Edits = [WorkbenchFixtures.Edit("add", Amount(2))] }), ct);
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct, "m");

        e2e.State.View.ShouldNotBeNull().ImageNames.Length.ShouldBe(2);
        e2e.Regions().Any(static r => r.Result is HitResult.ButtonHit { Action: WorkbenchScreen<RgbaImage>.ImageChoiceHit }).ShouldBeFalse("one tree, no choice");
        e2e.Actions.Tree().Select(static row => row.Row.Image).Distinct().ShouldBe(["m", "m-more"], ignoreOrder: true, "the tree draws both images' steps");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task WhileARunGoesNoOtherImageOrProjectIsReadAndTheViewStaysOnTheRunsImage(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("during-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("m", master, WorkbenchFixtures.Edit("add", Amount(1)), WorkbenchFixtures.Edit("gate")),
            WorkbenchFixtures.Picture("n", master, WorkbenchFixtures.Edit("add", Amount(2)))), ct);
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct, "m");
        await SelectAsync(e2e, 1, ct);

        e2e.ClickRun();
        await e2e.PumpFramesUntilAsync(() => _gate.Started.Task.IsCompleted, "the step at its gate", ct);

        // The run writes the store, so no status is asked of it: the box does not open, and the actions refuse.
        e2e.Click(e2e.Region(WorkbenchScreen<RgbaImage>.ImageChoiceHit));
        e2e.MenuRows().ShouldBeEmpty("the image choice is dimmed while a run goes");
        e2e.Actions.ChooseImage("n");
        e2e.Actions.OpenProject(folder, "n").ShouldBeFalse();
        e2e.State.IsReading.ShouldBeFalse("nothing was asked of the runner");
        var choice = e2e.Regions().Where(static r => r.Result is HitResult.ButtonHit { Action: WorkbenchScreen<RgbaImage>.ImageChoiceHit })
            .Select(static r => r.Tooltip ?? string.Empty).ToArray();
        choice.ShouldContain(tooltip => tooltip.Contains(WorkbenchActions.ChoiceWaitsForTheRun, StringComparison.Ordinal),
            "the dimmed choice says why on hover");

        _gate.Release.SetResult();
        await SettleAsync(e2e, ct);

        e2e.State.View.ShouldNotBeNull().ImageName.ShouldBe("m", "the run's own image stays on show");
        var answer = (await Runner().StatusAsync(folder, "m", ct)).Images.Single(static i => i.Name == "m").Steps;
        e2e.StepWords(1).ShouldBe(answer[1].Words, "and is read afresh after the run");
        e2e.Click(e2e.Region(WorkbenchScreen<RgbaImage>.ImageChoiceHit));
        e2e.MenuRows().Length.ShouldBe(2, "once the run ended the choice is open again");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ARunsEndDoesNotReadOverAnImageWhoseReadIsOnItsWay(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ImagesProjectAsync("settled-", ct);
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct, "a");

        // The person chose b, and before its answer was adopted a run of a (on show) started and ended: the run's end leaves the
        // read of b alone rather than superseding it with a read of a through the one status slot.
        e2e.Actions.OpenProject(folder, "b").ShouldBeTrue();
        e2e.Actions.Jobs.TryStart(e2e.State.View.ShouldNotBeNull().Folder, "a", through: null).ShouldBeTrue();
        await e2e.PumpUntilAsync(() => !e2e.Actions.Jobs.IsRunning && !e2e.State.IsReading && e2e.State.View?.ImageName == "b",
            "the chosen image on show", ct);
        e2e.State.View.ShouldNotBeNull().ImageName.ShouldBe("b");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task NoRunStartsWhileAnotherImagesReadIsInFlight(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ImagesProjectAsync("reading-", ct);
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct, "a");
        await SelectAsync(e2e, 0, ct);

        // The view on show is still a's while b is read: a run asked for now would make a's step, not the image the person chose.
        e2e.Actions.OpenProject(folder, "b").ShouldBeTrue();
        e2e.State.IsReading.ShouldBeTrue("premise: the read of b is in flight");
        e2e.Actions.RunToHereOffer().ShouldBe(new WorkbenchRunOffer(WorkbenchActions.RunWaitsForTheRead, false, 0), "and the dimmed button says so on hover");
        e2e.Actions.RunToHere();
        e2e.Actions.RunToRow("a", 0);
        e2e.Actions.Jobs.IsRunning.ShouldBeFalse("no run started on the old image");

        await e2e.PumpUntilAsync(() => !e2e.State.IsReading && e2e.State.View?.ImageName == "b", "b on show", ct);
    }

    private async Task<string> ImagesProjectAsync(string name, System.Threading.CancellationToken ct)
    {
        var folder = _folders.Create(name).FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("a", master, WorkbenchFixtures.Edit("add", Amount(1))),
            WorkbenchFixtures.Picture("b", master, WorkbenchFixtures.Edit("add", Amount(2))),
            WorkbenchFixtures.Picture("c", master, WorkbenchFixtures.Edit("add", Amount(3)))), ct);
        return folder;
    }

    private static bool SameFile(string? a, string? b)
        => a is not null && b is not null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static RectF32 PanelRect(WorkbenchE2E e2e) => e2e.Host.Screen.PanelRect;

    private static string Compact(string text) => string.Concat(text.Where(static c => !char.IsWhiteSpace(c)));

    // Words painted one leaf at a time are joined by single spaces; a message's own line breaks and doubled spaces are not what is checked.
    private static string Normalise(string text) => string.Join(' ', text.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries));

    // A capture folder with one frame, for the stack step's input; the stack itself is never run in these tests.
    private string CaptureFolder()
    {
        var folder = Path.Combine(_folders.Create("capture-").FullName, "night-1");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "frame.fits"), new byte[2880]);
        return folder;
    }

    private static OperationCatalog StackCatalog() => WorkbenchFixtures.CaptureCatalog();

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task NewProjectStandsBesideOpenProjectOnOneRowOfOneHeightAndOneMiddle(float dpi)
    {
        await using var e2e = WorkbenchE2E.Start(dpi, new WorkbenchRunner(StackCatalog()), StackCatalog());

        var (fresh, open) = (e2e.RegionOfLabel("New project"), e2e.RegionOfLabel("Open… ›"));
        fresh.Height.ShouldBe(open.Height, 0.5f, "one height");
        (fresh.Y + (fresh.Height / 2f)).ShouldBe(open.Y + (open.Height / 2f), 0.5f, "one middle");
        (fresh.X + fresh.Width).ShouldBeLessThanOrEqualTo(open.X + 0.5f, "beside it, not over it");
        e2e.Texts().Select(static t => t.Text).ShouldContain("New project from a capture folder",
            "the empty window is Home, which offers the two actions");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task PressingNewProjectWithOneFolderPickWritesTheLibRoutinesProjectInItsWorkdirAndShowsTheImportPage(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = CaptureFolder();
        var made = WorkbenchProjects.WorkdirOf(capture);
        // The same routine on the same capture, its file read and taken away again: a project names its capture from its own folder, so one
        // made anywhere else would name it otherwise.
        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        var reference = File.ReadAllText(WorkbenchProjectFile.PathIn(made));
        Directory.Delete(made, recursive: true);
        await using var e2e = WorkbenchE2E.Start(dpi, new WorkbenchRunner(StackCatalog()), StackCatalog());
        e2e.FakeFolderPicks(capture);

        e2e.Click(e2e.RegionOfLabel("New project"));
        await e2e.PumpUntilAsync(() => e2e.State.Stage == WorkbenchStage.Import && e2e.State.Import is { Detecting: false }, "the Import page", ct);

        File.ReadAllText(WorkbenchProjectFile.PathIn(made)).ShouldBe(reference, "the window writes what the Lib routine writes");
        e2e.State.View.ShouldBeNull("the workbench opens after the workflow is chosen (WorkbenchImportScreenTests)");
        e2e.State.NewProjectRefusal.ShouldBeNull();
        e2e.Actions.Jobs.IsRunning.ShouldBeFalse("a press of New project starts no run");
    }

    // A Quick look project an earlier template wrote (Crop straight after Stack, refused now) whose steps nobody changed; the workdir.
    private async Task<string> OutgrownQuickLookAsync(CancellationToken ct)
    {
        var capture = CaptureFolder();
        var made = await WorkbenchProjects.NewAsync(capture, ct);
        made.Refusal.ShouldBeNull();
        var workdir = WorkbenchProjects.WorkdirOf(capture);
        var stack = made.Project.ShouldNotBeNull().Images[0].Edits.Single(static edit => edit.Operation == StackOperation.Id);
        ImmutableArray<ProjectImage> outgrown = [new ProjectImage { Name = "old", Path = capture, Edits = [stack, WorkbenchFixtures.Edit(CropOperation.Id)] }];
        await WorkbenchProjectFile.WriteAsync(workdir, new WorkbenchProject
        {
            Images = outgrown, Workflow = BuiltInWorkflows.QuickLook, WorkflowOrigin = WorkbenchWorkflows.SignatureOf(outgrown),
        }, ct);
        return workdir;
    }

    private static OperationCatalog RenewalCatalog()
        => new([new CalibrateOperation(), new GradeOperation(), new StackOperation(), new CropOperation(), new StretchOperation()]);

    // Frames until the renewal began to write (the capture's headers are read before that), and not one more: a frame applies the tails
    // handed over, so another would apply the renewal's own. Then no frame until it has written the project and its tail waits for one. The
    // file is not opened meanwhile, which could stand in the way of the write: its time says when it is another.
    private static async Task UntilTheRenewalWaitsForAFrameAsync(WorkbenchE2E e2e, string workdir, CancellationToken ct)
    {
        var file = WorkbenchProjectFile.PathIn(workdir);
        var outgrown = File.GetLastWriteTimeUtc(file);
        await e2e.PumpFramesUntilFirstAsync(() => e2e.State.ChangesUnderWay > 0, "the renewal to begin writing the steps", ct);
        while (File.GetLastWriteTimeUtc(file) == outgrown || !e2e.Actions.HasTailForFrame)
        {
            await Task.Delay(10, ct);
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task ARenewalThatEndsAfterAnotherProjectWasOpenedLeavesTheOtherOnShow()
    {
        // Pilot's review of #2659 (R8.1): the renewal's tail read its project again over whatever the person opened meanwhile.
        var ct = TestContext.Current.CancellationToken;
        var workdir = await OutgrownQuickLookAsync(ct);
        var catalog = RenewalCatalog();
        // Settled first, so the Home load's hand-over is not the tail waited for below.
        await using var e2e = await WorkbenchE2E.StartSettledAsync(1f, new WorkbenchRunner(catalog), catalog, ct);
        var (other, _) = await ProjectAsync();
        e2e.Actions.OpenProject(workdir).ShouldBeTrue();
        await UntilTheRenewalWaitsForAFrameAsync(e2e, workdir, ct);

        // The person opens another project before the frame that would have brought the renewed one.
        e2e.Actions.OpenProject(other).ShouldBeTrue();
        await e2e.PumpUntilAsync(() => e2e.Tracker.PendingCount == 0 && !e2e.State.IsReading, "the renewal and the open to end", ct);
        e2e.Frame();
        e2e.Frame();

        e2e.State.View.ShouldNotBeNull().Folder.ShouldBe(Path.GetFullPath(other), "the renewal does not bring its project back over the one opened since");
        e2e.State.TreeNote.ShouldBeNull();
    }

    [Fact(Timeout = 120_000)]
    public async Task TheRenewalsNoteGoesWithItsProjectWhenAnotherIsOpened()
    {
        // Pilot's review of #2659 (R8.2): the note stayed under the tree of the next project opened.
        var ct = TestContext.Current.CancellationToken;
        var workdir = await OutgrownQuickLookAsync(ct);
        var catalog = RenewalCatalog();
        await using var e2e = WorkbenchE2E.Start(1f, new WorkbenchRunner(catalog), catalog);
        e2e.Actions.OpenProject(workdir).ShouldBeTrue();
        await e2e.PumpUntilAsync(() => e2e.State.TreeNote is not null && !e2e.State.IsReading, "the renewed project", ct);

        var (other, _) = await ProjectAsync();
        e2e.Actions.OpenProject(other).ShouldBeTrue();
        e2e.State.TreeNote.ShouldBeNull("the open itself drops the note");
        await e2e.PumpUntilAsync(() => e2e.State.View is { } view && view.Folder == Path.GetFullPath(other) && !e2e.State.IsReading, "the other project", ct);

        e2e.State.TreeNote.ShouldBeNull("the note was said of the renewed project, not this one");
    }

    [Fact(Timeout = 120_000)]
    public async Task ARenewalThatEndsAfterTheProjectWasClosedLeavesHomeOnShow()
    {
        // Pilot's review of #2659 (R8.1, the Close case): a renewal whose tail waits while the person closes the project brings nothing back.
        var ct = TestContext.Current.CancellationToken;
        var workdir = await OutgrownQuickLookAsync(ct);
        var catalog = RenewalCatalog();
        await using var e2e = await WorkbenchE2E.StartSettledAsync(1f, new WorkbenchRunner(catalog), catalog, ct);
        e2e.Actions.OpenProject(workdir).ShouldBeTrue();
        await UntilTheRenewalWaitsForAFrameAsync(e2e, workdir, ct);

        e2e.Actions.CloseProject().ShouldBeTrue();
        await e2e.PumpUntilAsync(() => e2e.Tracker.PendingCount == 0 && !e2e.State.IsReading, "the renewal to end", ct);

        e2e.State.View.ShouldBeNull("the renewal does not open the project the person closed");
        e2e.State.TreeNote.ShouldBeNull();
    }

    [Fact(Timeout = 120_000)]
    public async Task AReadOfTheSameProjectWhileTheRenewalRunsEndsOnTheRenewedSteps()
    {
        // Pilot's review of #2659 (R8.1, a question): a read of the same project begun while the renewal runs may have read the steps from
        // before the renewal wrote them. The renewal's own read comes after it and takes its place, so the window does not keep the refused
        // step until the next open.
        var ct = TestContext.Current.CancellationToken;
        var workdir = await OutgrownQuickLookAsync(ct);
        var catalog = RenewalCatalog();
        await using var e2e = await WorkbenchE2E.StartSettledAsync(1f, new WorkbenchRunner(catalog), catalog, ct);
        // Nothing has touched the file since it was written: these are always the outgrown steps, before the renewal can write.
        var file = WorkbenchProjectFile.PathIn(workdir);
        var outgrown = await File.ReadAllBytesAsync(file, ct);
        e2e.Actions.OpenProject(workdir).ShouldBeTrue();
        await UntilTheRenewalWaitsForAFrameAsync(e2e, workdir, ct);

        // The renewal has written the steps and its tail waits. A read that read the project before that write is staged by putting the
        // old steps back until it has read them: it finds the refused step.
        var renewed = await File.ReadAllBytesAsync(file, ct);
        renewed.AsSpan().SequenceEqual(outgrown).ShouldBeFalse("the renewal wrote the project");
        await File.WriteAllBytesAsync(file, outgrown, ct);
        e2e.Actions.OpenProject(workdir).ShouldBeTrue();
        while (e2e.Tracker.PendingDescriptions.Any(static each => each.StartsWith("Read the workbench project", StringComparison.Ordinal)))
        {
            await Task.Delay(10, ct);
        }

        await File.WriteAllBytesAsync(file, renewed, ct);
        await e2e.PumpUntilAsync(() => e2e.Tracker.PendingCount == 0 && !e2e.State.IsReading, "the renewal and the read to end", ct);

        var view = e2e.State.View.ShouldNotBeNull();
        view.Folder.ShouldBe(Path.GetFullPath(workdir));
        view.Reports.SelectMany(static report => report.Steps).ShouldNotContain(static step => step.State == StepState.Refused,
            "the window shows the renewed steps, not the refused one the read found");
    }

    [Fact(Timeout = 120_000)]
    public async Task ARenewalOfACometProjectNeverAsksForTheTrack()
    {
        // Pilot's review of #2659 (R8.3): a renewal happens on an open nobody pressed anything for, so it makes the comet project with the
        // comet stack refused at the track's place and never asks for a track, though a workflow the person chooses would.
        var ct = TestContext.Current.CancellationToken;
        var capture = Path.Combine(_folders.Create("comet-").FullName, "10P");
        Directory.CreateDirectory(capture);
        var night = new DateTimeOffset(2026, 11, 2, 20, 0, 0, TimeSpan.Zero);
        foreach (var (name, start) in new[] { ("a.fits", night), ("b.fits", night.AddMinutes(30)) })
        {
            var meta = new TianWen.Lib.Imaging.ImageMeta("synth", start, TimeSpan.FromSeconds(60), TianWen.Lib.Imaging.FrameType.Light, "",
                3.76f, 3.76f, 130, TianWen.Lib.Devices.FocuserPositions.None, TianWen.Lib.Imaging.Filter.None, 1, 1, float.NaN,
                TianWen.Lib.Imaging.SensorType.Monochrome, 0, 0, TianWen.Lib.Imaging.RowOrder.TopDown, 48.2f, 16.3f,
                ObjectName: "10P/Tempel 2", SiteElevation: 200f);
            new TianWen.Lib.Imaging.Image([new float[8, 8]], TianWen.Lib.Imaging.BitDepth.Float32, 1f, 0f, 0f, meta).WriteToFitsFile(Path.Combine(capture, name));
        }

        // An earlier comet workflow's project whose steps nobody changed, with Crop straight after Stack (refused now).
        var workdir = WorkbenchProjects.WorkdirOf(capture);
        ImmutableArray<ProjectImage> outgrown = [new ProjectImage
        {
            Name = "old", Path = capture, Edits = [WorkbenchFixtures.Edit(StackOperation.Id), WorkbenchFixtures.Edit(CropOperation.Id)],
        }];
        await WorkbenchProjectFile.WriteAsync(workdir, new WorkbenchProject
        {
            Images = outgrown, Workflow = BuiltInWorkflows.CometColour, WorkflowOrigin = WorkbenchWorkflows.SignatureOf(outgrown),
        }, ct);
        var catalog = RenewalCatalog();
        await using var e2e = await WorkbenchE2E.StartSettledAsync(1f, new WorkbenchRunner(catalog), catalog, ct);
        var asked = 0;
        e2e.Actions.FetchTrack = (_, _) =>
        {
            Interlocked.Increment(ref asked);
            return Task.FromResult<(TianWen.Lib.Astrometry.Comets.CometTrack? Track, string? Refusal)>((null, "the test answers no track"));
        };
        var renewalAsked = 0;
        e2e.Actions.RenewalFetchTrack = (request, token) =>
        {
            Interlocked.Increment(ref renewalAsked);
            return WorkbenchActions.DeclineTrack(request, token);
        };

        e2e.Actions.OpenProject(workdir).ShouldBeTrue();
        await e2e.PumpUntilAsync(() => (e2e.State.TreeNote is not null || e2e.State.TreeRefusal is not null) && e2e.Tracker.PendingCount == 0 && !e2e.State.IsReading,
            "the renewed comet project", ct);

        e2e.State.TreeRefusal.ShouldBeNull();
        // The catalog here has no deblurrer and no denoiser, which the comet workflow goes on without: the note says that too.
        e2e.State.TreeNote.ShouldNotBeNull().ShouldStartWith(WorkbenchActions.RenewedWords(BuiltInWorkflows.Find(BuiltInWorkflows.CometColour).ShouldNotBeNull().Title));
        Volatile.Read(ref renewalAsked).ShouldBeGreaterThan(0, "the renewal reached the track question through its own seam");
        Volatile.Read(ref asked).ShouldBe(0, "a renewal never asks for the comet's track");
        var renewed = (await WorkbenchProjectFile.ReadAsync(workdir, ct)).Project.ShouldNotBeNull();
        renewed.Workflow.ShouldBe(BuiltInWorkflows.CometColour);
        renewed.Images.ShouldContain(static image => image.Edits.Any(static edit => edit.Operation == CometStackOperation.Id),
            "the comet project is made, its comet stack refused until a track is at its place");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProjectAnEarlierWorkflowMadeWhoseStepsNobodyChangedTakesTheWorkflowsCurrentStepsWhenOneIsRefused(bool changedByHand)
    {
        // 10p_tempel: an earlier Quick look put Crop straight after Stack in one chain, which the runner now refuses. Nobody had changed its
        // steps, so the workbench writes the workflow's current steps on open and says so; a project with a hand change is left as it is.
        var ct = TestContext.Current.CancellationToken;
        var capture = CaptureFolder();
        var made = await WorkbenchProjects.NewAsync(capture, ct);
        made.Refusal.ShouldBeNull();
        var workdir = WorkbenchProjects.WorkdirOf(capture);
        var stack = made.Project.ShouldNotBeNull().Images[0].Edits.Single(static edit => edit.Operation == StackOperation.Id);
        ImmutableArray<ProjectImage> outgrown = [new ProjectImage { Name = "old", Path = capture, Edits = [stack, WorkbenchFixtures.Edit(CropOperation.Id)] }];
        var origin = WorkbenchWorkflows.SignatureOf(outgrown);
        var images = changedByHand
            ? [outgrown[0] with { Edits = [.. outgrown[0].Edits, WorkbenchFixtures.Edit(StretchOperation.Id)] }]
            : outgrown;
        await WorkbenchProjectFile.WriteAsync(workdir, new WorkbenchProject { Images = images, Workflow = BuiltInWorkflows.QuickLook, WorkflowOrigin = origin }, ct);
        var catalog = new OperationCatalog([new CalibrateOperation(), new GradeOperation(), new StackOperation(), new CropOperation(), new StretchOperation()]);
        await using var e2e = WorkbenchE2E.Start(1f, new WorkbenchRunner(catalog), catalog);

        e2e.Actions.OpenProject(workdir).ShouldBeTrue();
        await e2e.PumpUntilAsync(() => e2e.State.View is not null && !e2e.State.IsReading, "the project's status", ct);
        if (changedByHand)
        {
            // Its refused step stays for the person to see: nothing of theirs is written over. The renewal is decided as the status lands, so
            // a frame after it has started any that was going to start.
            e2e.Frame();
            e2e.Tracker.PendingCount.ShouldBe(0, "no workflow is applied");
            e2e.State.TreeNote.ShouldBeNull();
            (await WorkbenchProjectFile.ReadAsync(workdir, ct)).Project.ShouldNotBeNull().Images.Select(static image => image.Name).ShouldBe(["old"]);
            return;
        }

        var title = BuiltInWorkflows.Find(BuiltInWorkflows.QuickLook).ShouldNotBeNull().Title;
        await e2e.PumpUntilAsync(() => e2e.State.TreeNote is not null && !e2e.State.IsReading, "the renewed project", ct);
        e2e.State.TreeNote.ShouldBe(WorkbenchActions.RenewedWords(title));
        e2e.Frame();
        // The note flows a word a piece: read as the words run on.
        string.Concat(e2e.Texts().Select(static t => t.Text)).ShouldContain($"Updated to the current {title} steps", Case.Sensitive, "the note is under the tree");
        var renewed = (await WorkbenchProjectFile.ReadAsync(workdir, ct)).Project.ShouldNotBeNull();
        renewed.Images.ShouldNotContain(static image => image.Edits.Any(static edit => edit.Operation == CropOperation.Id)
            && image.Edits.Any(static edit => edit.Operation == StackOperation.Id), "no chain holds Crop after Stack any more");
        WorkbenchWorkflows.HandChanges(renewed).ShouldBe(0);
        e2e.State.View.ShouldNotBeNull().Reports.SelectMany(static report => report.Steps).ShouldNotContain(static step => step.State == StepState.Refused);
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ARefusedNewProjectSaysWhyInWordsAndOpensNothing(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = CaptureFolder();
        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        await using var e2e = WorkbenchE2E.Start(dpi, new WorkbenchRunner(StackCatalog()), StackCatalog());
        e2e.FakeFolderPicks(capture);

        e2e.Click(e2e.RegionOfLabel("New project"));
        await e2e.PumpUntilAsync(() => e2e.State.NewProjectRefusal is not null, "the refusal", ct);

        e2e.State.View.ShouldBeNull("nothing was opened");
        var refusal = e2e.State.NewProjectRefusal!;
        refusal.ShouldContain("already holds");
        var shown = e2e.Texts().Single(static t => t.Text.StartsWith("No project was created", StringComparison.Ordinal));
        var (cx, cy) = (shown.Bounds.X + (shown.Bounds.Width / 2f), shown.Bounds.Y + (shown.Bounds.Height / 2f));
        e2e.Regions().Where(r => cx >= r.X && cx <= r.X + r.Width && cy >= r.Y && cy <= r.Y + r.Height && r.Tooltip is not null)
            .ShouldContain(r => r.Tooltip == refusal, "the whole refusal is on hover where the line is cut");

        // The next successful open clears it.
        var (folder, _) = await ProjectAsync();
        e2e.Actions.OpenProject(folder).ShouldBeTrue();
        await e2e.PumpUntilAsync(() => e2e.State.View is not null && !e2e.State.IsReading, "the project's status", ct);
        e2e.State.NewProjectRefusal.ShouldBeNull();
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task OpeningACaptureFolderOpensTheProjectInItsWorkdir(float dpi)
    {
        // New project on a capture whose workdir holds a project refuses and says to open it: picking that same capture
        // folder in Open project must then open it, not answer that the capture holds no project.json.
        var ct = TestContext.Current.CancellationToken;
        var capture = CaptureFolder();
        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        await using var e2e = WorkbenchE2E.Start(dpi, new WorkbenchRunner(StackCatalog()), StackCatalog());

        e2e.Actions.OpenProject(capture).ShouldBeTrue();
        await e2e.PumpUntilAsync(() => e2e.State.View is not null && !e2e.State.IsReading, "the project's status", ct);

        var view = e2e.State.View.ShouldNotBeNull();
        view.Project.ShouldNotBeNull($"the capture's workdir project opened, not: {view.Refusal}");
        view.Folder.ShouldBe(WorkbenchProjects.WorkdirOf(capture), "every later step reads and writes the workdir");
        var recent = await RecentsUntilAsync(e2e, list => list.Any(each => WorkbenchRecentProjects.Normalise(each.Folder)
            == WorkbenchRecentProjects.Normalise(WorkbenchProjects.WorkdirOf(capture))), ct);
        recent.ShouldContain(each => WorkbenchRecentProjects.Normalise(each.Folder) == WorkbenchRecentProjects.Normalise(WorkbenchProjects.WorkdirOf(capture)),
            "the recent entry names the workdir");
        recent.ShouldNotContain(each => WorkbenchRecentProjects.Normalise(each.Folder) == WorkbenchRecentProjects.Normalise(capture),
            "the capture folder is not itself recorded");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task LocatingAMissingCardOnACaptureFolderForgetsTheMissingEntry(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = CaptureFolder();
        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        await using var e2e = WorkbenchE2E.Start(dpi, new WorkbenchRunner(StackCatalog()), StackCatalog());
        var missing = Path.Combine(Path.GetTempPath(), "tianwen-missing-" + Guid.NewGuid().ToString("N"));
        await WorkbenchRecentProjects.RecordAsync(e2e.External,
            new RecentProject { Folder = missing, Target = "gone", LastOpened = e2e.Clock.GetUtcNow() }, ct);
        e2e.FakeFolderPicks(capture);

        e2e.Actions.LocateRecent(missing);
        await e2e.PumpUntilAsync(() => e2e.State.View is not null && !e2e.State.IsReading, "the located project", ct);

        e2e.State.View!.Folder.ShouldBe(WorkbenchProjects.WorkdirOf(capture));
        var workdir = WorkbenchRecentProjects.Normalise(WorkbenchProjects.WorkdirOf(capture));
        await RecentsUntilAsync(e2e, list => list.Any(each => WorkbenchRecentProjects.Normalise(each.Folder) == workdir)
            && !list.Any(each => WorkbenchRecentProjects.Normalise(each.Folder) == WorkbenchRecentProjects.Normalise(missing)), ct);
    }

    // The recent list is written off the render thread after the answer: poll the file on a timer, ending at the test token or the attempt cap.
    private static async Task<ImmutableArray<RecentProject>> RecentsUntilAsync(WorkbenchE2E e2e, Func<ImmutableArray<RecentProject>, bool> done, CancellationToken ct)
    {
        const int attempts = 200;
        var list = ImmutableArray<RecentProject>.Empty;
        for (var i = 0; i < attempts; i++)
        {
            ct.ThrowIfCancellationRequested();
            list = await WorkbenchRecentProjects.LoadAsync(e2e.External, ct);
            if (done(list))
            {
                return list;
            }

            await Task.Delay(10, ct);
        }

        throw new Xunit.Sdk.XunitException($"the recent list never satisfied the wait after {attempts} reads; it holds: {string.Join(", ", list.Select(each => each.Folder))}");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheRefusalInTheTopBarMovesNothingWhenItAppears(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = CaptureFolder();
        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        await using var e2e = WorkbenchE2E.Start(dpi, new WorkbenchRunner(StackCatalog()), StackCatalog());
        e2e.Frame();
        var before = e2e.RegionOfLabel("New project");
        var hintTop = e2e.Texts().First(static t => t.Text == "Home").Bounds.Y;
        // With no refusal nothing carries an empty hover text: an empty one would still be drawn, as an empty bubble.
        e2e.Regions().ShouldNotContain(static r => r.Tooltip == string.Empty, "no painted region has an empty tooltip");
        e2e.FakeFolderPicks(capture);

        e2e.Click(before);
        await e2e.PumpUntilAsync(() => e2e.State.NewProjectRefusal is not null, "the refusal", ct);

        var after = e2e.RegionOfLabel("New project");
        (after.X, after.Y, after.Width, after.Height).ShouldBe((before.X, before.Y, before.Width, before.Height));
        e2e.Texts().First(static t => t.Text == "Home").Bounds.Y
            .ShouldBe(hintTop, "nothing below the bar moved");
        var refusal = e2e.State.NewProjectRefusal.ShouldNotBeNull();
        e2e.Regions().ShouldContain(r => r.Tooltip == refusal, "the refusal's whole text is on hover");
        e2e.Regions().ShouldNotContain(static r => r.Tooltip == string.Empty, "no painted region has an empty tooltip");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ANewProjectThatCannotBeWrittenSaysWhyInsteadOfDoingNothing(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = CaptureFolder();
        // A workdir that is an existing file: the routine throws when it makes the folder.
        File.WriteAllText(Path.Combine(capture, "workdir"), "x");
        await using var e2e = WorkbenchE2E.Start(dpi, new WorkbenchRunner(StackCatalog()), StackCatalog());
        e2e.FakeFolderPicks(capture);

        e2e.Click(e2e.RegionOfLabel("New project"));
        await e2e.PumpUntilAsync(() => e2e.State.NewProjectRefusal is not null, "the refusal", ct);

        e2e.State.View.ShouldBeNull("nothing was opened");
        e2e.State.NewProjectRefusal.ShouldNotBeNull().ShouldStartWith("No project was created: ");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task CancellingTheFolderDialogChangesNothing(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = WorkbenchE2E.Start(dpi, new WorkbenchRunner(StackCatalog()), StackCatalog());
        e2e.FakeFolderPicks((string?)null);

        e2e.Click(e2e.RegionOfLabel("New project"));
        await e2e.PumpUntilAsync(() => true, "the dialog to end", ct);

        e2e.State.View.ShouldBeNull();
        e2e.State.NewProjectRefusal.ShouldBeNull();
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task NewProjectIsDimmedWithItsReasonWhileARunGoes(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("dimmed-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("m", master, WorkbenchFixtures.Edit("add", Amount(1)), WorkbenchFixtures.Edit("gate"))), ct);
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 1, ct);
        e2e.ClickRun();
        await e2e.PumpFramesUntilAsync(() => _gate.Started.Task.IsCompleted, "the step at its gate", ct);

        e2e.RegionOfLabel("New project").Tooltip.ShouldNotBeNull().ShouldContain(WorkbenchActions.ChoiceWaitsForTheRun, Case.Sensitive,
            "the dimmed button says why on hover");
        e2e.RegionOfLabel("Close project").Tooltip.ShouldBe(WorkbenchActions.ChoiceWaitsForTheRun, "Close project is refused with its reason while a run holds the project");
        e2e.Actions.CloseProject().ShouldBeFalse();
        e2e.State.View.ShouldNotBeNull("the project is still open");
        e2e.FakeFolderPicks(null);
        var pendingBefore = e2e.Tracker.PendingCount;
        e2e.Actions.NewProject();
        // The signal is the tracker itself: RunGuarded registers its work before it returns and the entry stays until a frame
        // collects it, so a press the guard let through would show here at once, whether or not its dialog was reached yet.
        // No frame runs between the press and this read.
        e2e.Tracker.PendingDescriptions.ShouldNotContain("Make a workbench project from a capture folder", "the press started no work");
        e2e.Tracker.PendingCount.ShouldBe(pendingBefore, "the press started no work");
        _ = e2e.FileDialog.DidNotReceiveWithAnyArgs().OpenFolderAsync(default!, default);

        _gate.Release.SetResult();
        await SettleAsync(e2e, ct);
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ANewProjectMadeWhileARunStartsIsNotOpenedAndSaysSoInWordsWithTheWholeTextOnHover(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("running-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("m", master, WorkbenchFixtures.Edit("add", Amount(1)), WorkbenchFixtures.Edit("gate"))), ct);
        var capture = CaptureFolder();
        var made = WorkbenchProjects.WorkdirOf(capture);
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());
        await e2e.OpenProjectAsync(folder, ct);
        await SelectAsync(e2e, 1, ct);

        // The press passes the guard (no run yet) and waits in its dialog; a run starts meanwhile and holds at its gate.
        var picked = new TaskCompletionSource<FileDialogResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        e2e.FileDialog.OpenFolderAsync(default!, default).ReturnsForAnyArgs(_ => picked.Task);
        e2e.Actions.NewProject();
        e2e.ClickRun();
        await e2e.PumpFramesUntilAsync(() => _gate.Started.Task.IsCompleted, "the step at its gate", ct);

        picked.SetResult(new FileDialogResult { Paths = [capture] });
        await e2e.PumpFramesUntilAsync(() => e2e.State.NewProjectRefusal is not null, "the refusal", ct);

        File.Exists(WorkbenchProjectFile.PathIn(made)).ShouldBeTrue("the project was made on disk");
        var refusal = e2e.State.NewProjectRefusal.ShouldNotBeNull();
        refusal.ShouldStartWith($"The project was created in {made}");
        refusal.ShouldContain(WorkbenchActions.ChoiceWaitsForTheRun, Case.Sensitive, "the one reason, read once");
        e2e.State.View!.Folder.ShouldBe(Path.GetFullPath(folder), "the project on show is still the one that was open");
        e2e.Frame();
        e2e.Texts().ShouldContain(t => t.Text.StartsWith("The project was created in", StringComparison.Ordinal), "a painted line carries it");
        e2e.Regions().ShouldContain(r => r.Tooltip == refusal, "the whole text is on hover");

        _gate.Release.SetResult();
        await SettleAsync(e2e, ct);
    }
}

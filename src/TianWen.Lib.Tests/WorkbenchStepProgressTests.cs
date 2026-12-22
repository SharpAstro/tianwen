using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A running step's progress in words and a log with two levels (#2576): the stack's phases reach the strip as phase, group and
/// count; the log keeps every line with its level, so the level can change after a run ended. All against fakes: no pipeline, no
/// clock, no waiting.
/// </summary>
[Collection("Imaging")]
public sealed class WorkbenchStepProgressTests : IDisposable
{
    private readonly TempFolders _folders = new();
    private readonly BackgroundTaskTracker _tracker = new();
    private readonly CancellationTokenSource _app = new();

    public void Dispose()
    {
        _app.Cancel();
        _app.Dispose();
        _folders.Dispose();
    }

    private sealed class Told : IStepReports
    {
        public ConcurrentQueue<StepProgress> Details { get; } = new();

        public ConcurrentQueue<(StepLogLevel Level, string Text)> Lines { get; } = new();

        public void Detail(StepProgress progress) => Details.Enqueue(progress);

        public void Line(StepLogLevel level, string text) => Lines.Enqueue((level, text));
    }

    private static StackingProgress Tick(StackingPhase phase, string group, int done, int total, string item = "")
        => new(phase, group, done, total) { Item = item };

    [Fact]
    public void EachPhaseSaysItsWordsAndCountsToTheStrip()
    {
        var told = new Told();
        var reports = new StackOperation.FractionReports(null, null, told);

        reports.Report(Tick(StackingPhase.BuildingMasters, "bias_g100", 200, 200));
        reports.Report(new StackingProgress(StackingPhase.BuildingMasters, "bias_g100", 7, 32) { Unit = "strip" });
        reports.Report(Tick(StackingPhase.Measuring, "10P (60 s)", 0, 135));
        reports.Report(Tick(StackingPhase.Registering, "10P (60 s)", 42, 135));
        reports.Report(Integrating(IntegrationPhase.Normalizing, 3, 132, "10P (60 s)"));
        reports.Report(Integrating(IntegrationPhase.Integrating, 7, 24, "10P (60 s)"));

        told.Details.Select(d => d.Words).ShouldBe(
        [
            "building the calibration masters, frame 200 of 200",
            "building the calibration masters, strip 7 of 32",
            "calibrating lights and finding stars, 0 of 135",
            "registering lights, 42 of 135",
            "integrating, measuring frame levels, 3 of 132",
            "integrating, strip 7 of 24",
        ]);
        told.Details.Take(2).ShouldAllBe(d => d.Group == "bias_g100");
        told.Details.Skip(2).ShouldAllBe(d => d.Group == "10P (60 s)");
    }

    [Fact]
    public void NormalHasOneLinePerStageStartAndEndAndDetailedOneLinePerFrameBesides()
    {
        var told = new Told();
        var reports = new StackOperation.FractionReports(null, null, told);

        reports.Report(Tick(StackingPhase.Registering, "g", 0, 3));
        for (var i = 1; i <= 3; i++)
        {
            reports.Report(Tick(StackingPhase.Registering, "g", i, 3, $"Light_{i}.fits: registered"));
        }

        reports.Report(Tick(StackingPhase.Integrating, "g", 0, 0));
        reports.Complete();

        var normal = told.Lines.Where(l => l.Level is StepLogLevel.Normal).Select(l => l.Text).ToList();
        normal.Count.ShouldBe(4, "a start and an end for each of the two stages");
        normal[0].ShouldStartWith("Registering lights");
        normal[1].ShouldContain("3 of 3");
        normal[2].ShouldStartWith("Integrating");
        normal[3].ShouldStartWith("Integrated");

        told.Lines.Where(l => l.Level is StepLogLevel.Detailed).Select(l => l.Text)
            .ShouldBe(["Light_1.fits: registered", "Light_2.fits: registered", "Light_3.fits: registered"]);
    }

    [Fact]
    public async Task ItemLinesFromManyThreadsArriveWholeAndInOrderPerFrame()
    {
        var told = new Told();
        var reports = new StackOperation.FractionReports(null, null, told);
        reports.Report(Tick(StackingPhase.Registering, "g", 0, 8 * 50));

        await Task.WhenAll(Enumerable.Range(0, 8).Select(frame => Task.Run(() =>
        {
            for (var step = 0; step < 50; step++)
            {
                reports.Report(Tick(StackingPhase.Registering, "g", frame * 50 + step, 8 * 50, $"frame {frame} step {step}"));
            }
        }, TestContext.Current.CancellationToken)));

        var detailed = told.Lines.Where(l => l.Level is StepLogLevel.Detailed).Select(l => l.Text).ToList();
        detailed.Count.ShouldBe(8 * 50, "no line lost");
        for (var frame = 0; frame < 8; frame++)
        {
            var own = detailed.Where(t => t.StartsWith($"frame {frame} ", StringComparison.Ordinal)).ToList();
            own.ShouldBe(Enumerable.Range(0, 50).Select(s => $"frame {frame} step {s}"), "one frame's lines are whole and in order");
        }
    }

    [Fact]
    public void TheMeasurePassFillsItsOwnShareSoTheFractionNeverStandsAtTheEndOfTheMasters()
    {
        var direct = new Direct();
        var again = new StackOperation.FractionReports(null, direct, null);
        again.Report(Tick(StackingPhase.Measuring, "g", 0, 100));
        again.Report(Tick(StackingPhase.Measuring, "g", 50, 100));
        again.Report(Tick(StackingPhase.Measuring, "g", 100, 100));
        direct.Values.ShouldBe([0.1, 0.2, 0.3], tolerance: 1e-6, "the pass moves the bar through its own fifth of the run");
    }

    [Fact]
    public void EachStageOfTheIntegrationMovesTheBarThroughItsOwnPartOfTheIntegrationsShare()
    {
        // The load filled the whole share, so the bar stood at its end while the frames were measured and the strips combined.
        var direct = new Direct();
        var reports = new StackOperation.FractionReports(null, direct, null);
        reports.Report(Integrating(IntegrationPhase.LoadingFrames, 132, 132));
        reports.Report(Integrating(IntegrationPhase.Normalizing, 66, 132));
        reports.Report(Integrating(IntegrationPhase.Normalizing, 132, 132));
        reports.Report(Integrating(IntegrationPhase.Integrating, 12, 24));
        reports.Report(Integrating(IntegrationPhase.Integrating, 24, 24));
        direct.Values.ShouldBe([0.7, 0.725, 0.75, 0.825, 0.9], tolerance: 1e-5, "loading, measuring and combining each move the bar");
    }

    [Fact]
    public void AStripCombinedIsAnItemLineForTheLogAndTheVerb()
    {
        StackProgressWords.ItemLine(Integrating(IntegrationPhase.Integrating, 7, 24)).ShouldBe("Strip 7 of 24 integrated");
        StackProgressWords.ItemLine(Tick(StackingPhase.Registering, "g", 1, 3, "Light_1.fits: registered")).ShouldBe("Light_1.fits: registered");
        StackProgressWords.ItemLine(Integrating(IntegrationPhase.Normalizing, 3, 132)).ShouldBeEmpty("a frame measured is a count, not a line");
    }

    private static StackingProgress Integrating(IntegrationPhase phase, int done, int total, string group = "g")
        => new(StackingPhase.Integrating, group, done, total, new IntegrationProgress(phase, done, total, TimeSpan.Zero));

    private sealed class Direct : IProgress<double>
    {
        public List<double> Values { get; } = [];

        public void Report(double value) => Values.Add(value);
    }

    /// <summary>A step that tells the strip and the log what a stack would, then waits at a gate.</summary>
    internal sealed class ReportingOperation(int items, string group = "g", bool realistic = false, string id = "report") : Operation<AddSettings>
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override OperationDescription Description { get; } = new(
            id, Version: 1, Title: "Stack", Verb: "none", OperationOutputKind.Stored, ExtraInputs: [], Settings: [])
        {
            Summary = realistic ? "Aligns the lights of the capture and averages them into one master." : "Tells where it stands (a test step).",
        };

        protected override JsonTypeInfo<AddSettings> SettingsInfo => WorkbenchTestJsonContext.Default.AddSettings;

        public override ImmutableArray<string> CommandLine(AddSettings settings, IReadOnlyList<string> inputs, string output)
            => [Description.Id, inputs[0], "-o", output];

        public override ValueTask<OperationOutcome> RunAsync(AddSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
            CancellationToken cancellationToken)
            => RunAsync(settings, inputs, outputPath, say, progress: null, cancellationToken);

        public override async ValueTask<OperationOutcome> RunAsync(AddSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath,
            Action<string>? say, IProgress<double>? progress, CancellationToken cancellationToken)
        {
            var steps = (IStepReports)progress!;
            steps.Line(StepLogLevel.Normal, "Scanning the folder");
            steps.Line(StepLogLevel.Normal, "Scanned the folder in 3.1 s");
            steps.Line(StepLogLevel.Normal, "Building the calibration masters");
            if (realistic)
            {
                // One word wider than the canvas of a narrow window, as a path is.
                steps.Line(StepLogLevel.Normal, "Calibration frames: D:/Astro-Organized/2026-11-02/10P_Tempel_2/SkyWatcher-Esprit-100ED_ASI2600MC-Pro_IDAS-LPS-D3_gain100_offset30_-5C/calibration-library-of-the-winter-season/darks-flats-and-bias");
                steps.Line(StepLogLevel.Detailed, "master_dark_60s.fits: built from 120 frames in 21.4 s");
                steps.Line(StepLogLevel.Detailed, "master_flat_L.fits: built from 51 frames in 9.8 s");
            }

            steps.Line(StepLogLevel.Normal, $"Built the calibration masters in 31.2 s");
            steps.Line(StepLogLevel.Normal, $"Registering lights of {group}: 135 frames");
            for (var i = 1; i <= items; i++)
            {
                steps.Line(StepLogLevel.Detailed, realistic
                    ? (i % 9 == 0
                        ? $"Light_{i:0000}.fits: left out, only 11 stars matched the reference"
                        : $"Light_{i:0000}.fits: registered, {380 + i % 37} stars, shift +{i % 7 + 0.4:0.0} -{i % 5 + 0.2:0.0} px, rotation 0.0{i % 4} deg")
                    : $"Light_{i}.fits: registered");
            }

            steps.Detail(new StepProgress("registering lights", group, realistic ? items : 42, 135));
            progress.Report(0.22);
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            if (!inputs[0].TryRead(out var image, out var wcs, out var refusal))
            {
                return OperationOutcome.BadInput(refusal);
            }

            OperationOutput.Write(image, outputPath, wcs);
            return OperationOutcome.Done;
        }
    }

    private async Task<(WorkbenchJobs Jobs, ReportingOperation Step, string Folder)> StartAsync(int items)
    {
        var step = new ReportingOperation(items);
        var catalog = new OperationCatalog([step]);
        var jobs = new WorkbenchJobs(new WorkbenchRunner(catalog), catalog, _tracker, NullLogger.Instance, _app.Token, () => { }, _ => { });
        var folder = _folders.Create("steps-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder,
            WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master, WorkbenchFixtures.Edit("report"))), TestContext.Current.CancellationToken);
        jobs.TryStart(folder, "m", through: null).ShouldBeTrue();
        await step.Started.Task.WaitAsync(TestContext.Current.CancellationToken);
        return (jobs, step, folder);
    }

    [Fact(Timeout = 120_000)]
    public async Task TheStripNamesTheStepGroupAndCountNeverABarePercent()
    {
        var (jobs, step, _) = await StartAsync(items: 2);

        jobs.State.Words.ShouldBe("Stack, g: registering lights, 42 of 135");

        step.Release.SetResult();
        await _tracker.DrainAsync();
    }

    [Fact(Timeout = 120_000)]
    public async Task SwitchingTheLevelAfterTheRunShowsTheDetailedLinesItKept()
    {
        var (jobs, step, _) = await StartAsync(items: 3);
        step.Release.SetResult();
        await _tracker.DrainAsync();

        var state = jobs.State;
        state.Running.ShouldBeFalse();
        state.Shown(StepLogLevel.Normal).Count(l => l.Level == StepLogLevel.Detailed).ShouldBe(0);
        state.Shown(StepLogLevel.Normal).Select(l => l.Text).ShouldContain("Registering lights of g: 135 frames");
        state.Shown(StepLogLevel.Detailed).Count(l => l.Level is StepLogLevel.Detailed).ShouldBe(3, "the per-frame lines of a run that already ended");
    }

    [Fact(Timeout = 120_000)]
    public async Task TheLogIsBoundedAndSaysHowManyOlderLinesWereDropped()
    {
        const int items = WorkbenchJobs.MostLines + 10;
        var (jobs, step, _) = await StartAsync(items);
        step.Release.SetResult();
        await _tracker.DrainAsync();

        var state = jobs.State;
        state.Log.Count.ShouldBe(WorkbenchJobs.MostLines);
        state.Dropped.ShouldBeGreaterThanOrEqualTo(11, "the oldest lines went, and the state counts them");
        state.NormalLog.ToArray().ShouldBe(
            state.Log.Where(static l => l.Level is StepLogLevel.Normal).ToArray(),
            "the Normal level shows the log's own Normal lines, in its order, once the oldest went");

        // The Normal level counts only the Normal lines it lost: every item line is Detailed, so the Detailed lines dropped are the
        // items said less those still kept, and the rest of what was dropped is Normal.
        var detailedDropped = items - state.Log.Count(static l => l.Level is StepLogLevel.Detailed);
        state.DroppedNormal.ShouldBe(state.Dropped - detailedDropped, "the Normal count is of Normal lines alone");
        state.DroppedNormal.ShouldBeGreaterThan(0, "the run's first stage lines were among the oldest");
        state.NormalLog.Select(static l => l.Text).ShouldNotContain("Scanning the folder", "that Normal line was dropped and is counted");
        state.DroppedAt(StepLogLevel.Normal).ShouldBe(state.DroppedNormal);
        state.DroppedAt(StepLogLevel.Detailed).ShouldBe(state.Dropped, "at Detailed every dropped line would have shown");
    }

    [Fact]
    public void ARemainingTimeComesOnlyFromAPhasesOwnMeasuredRate()
    {
        var clock = new FakeTimeProvider();
        var started = clock.GetTimestamp();
        var state = WorkbenchJobState.Idle with { Running = true };
        var phase = state with { Detail = new StepProgress("registering lights", "g", 10, 100) };

        // Nothing is measured before the phase has run a few seconds: no guess.
        (phase with { StartedAt = started, PhaseStartedAt = started }).Remaining(clock).ShouldBeNull();

        clock.Advance(TimeSpan.FromSeconds(10));
        (phase with { StartedAt = started, PhaseStartedAt = started }).Remaining(clock).ShouldBe(TimeSpan.FromSeconds(90), "10 of 100 in 10 s leaves 90 s");

        // Too few items done is no rate either.
        (phase with { Detail = new StepProgress("registering lights", "g", 2, 100), StartedAt = started, PhaseStartedAt = started })
            .Remaining(clock).ShouldBeNull();
    }

    [Theory]
    [InlineData(41, "41 s")]
    [InlineData(72, "1 min 12 s")]
    [InlineData(120, "2 min")]
    [InlineData(7500, "2 h 5 min")]
    public void ADurationReadsTheWayAPersonSaysIt(int seconds, string words)
        => WorkbenchActions.Duration(TimeSpan.FromSeconds(seconds)).ShouldBe(words);
}

/// <summary>The captures of the strip mid-stack and the log at both levels. Apart from the step tests because it changes the theme (#2169).</summary>
[Collection(ThemeCollection.Name)]
public sealed class WorkbenchStepProgressCaptureTests : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    // The Workbench scrollers and the dim ink go through Themed and ReadableDim, so Night keeps its "no blue anywhere" and its
    // readable text; a scroller or a dim line that goes back to the defaults fails here.
    [Fact]
    public void AWorkbenchScrollerSpendsNoBlueAtNightAndDimInkIsReadableThere()
    {
        try
        {
            GuiTheme.Apply(UiThemeState.Night, desktopIsDark: true);
            var scroll = WorkbenchScreen<RgbaImage>.Themed(new ListScrollController());

            scroll.TrackColor.ShouldBe(GuiTheme.Palette.Separator);
            scroll.ThumbColor.ShouldBe(GuiTheme.Palette.SeparatorStrong);
            scroll.TrackColor.Blue.ShouldBe((byte)0);
            scroll.ThumbColor.Blue.ShouldBe((byte)0);
            WorkbenchScreen<RgbaImage>.ReadableDim(GuiTheme.Palette).ShouldBe(GuiTheme.Palette.BodyText);

            GuiTheme.Apply(UiThemeState.Light, desktopIsDark: true);
            WorkbenchScreen<RgbaImage>.ReadableDim(GuiTheme.Palette).ShouldBe(GuiTheme.Palette.DimText, "only Night's dim ink is under the body bar");
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    public static TheoryData<uint, uint, UiThemeState> CaptureCases => new()
    {
        { 1280, 800, UiThemeState.Light },
        { 1280, 800, UiThemeState.Dark },
        { 1280, 800, UiThemeState.Night },
        { 2000, 1100, UiThemeState.Light },
        { 2000, 1100, UiThemeState.Dark },
        { 2000, 1100, UiThemeState.Night },
    };

    // The strip mid-stack and the log at both levels, kept for a look when PILOT_TEST_CAPTURE names a folder outside the repo (or
    // TIANWEN_KEEP_TEST_OUTPUT=1); the checks are that the words reach the screen and that Detailed shows what Normal does not.
    [Theory(Timeout = 180_000)]
    [MemberData(nameof(CaptureCases))]
    public async Task TheStripMidStackAndTheLogAtBothLevelsAreOnTheScreen(uint width, uint height, UiThemeState theme)
    {
        var ct = TestContext.Current.CancellationToken;
        var step = new WorkbenchStepProgressTests.ReportingOperation(items: 36, group: "10P/Tempel 2 (60 s)", realistic: true);
        var catalog = new OperationCatalog([step]);
        var folder = _folders.Create("workbench-step-progress-capture-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder,
            WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master, WorkbenchFixtures.Edit("report"))), ct);
        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            await using var e2e = WorkbenchE2E.Start(1f, new WorkbenchRunner(catalog), catalog, width, height);
            await e2e.OpenProjectAsync(folder, ct);
            e2e.Click(e2e.StepCells()[0]);
            await e2e.PumpUntilAsync(() => e2e.Texts().Any(static t => t.Text.StartsWith("▶ Run", StringComparison.Ordinal)), "the run button", ct);
            e2e.ClickRun();
            try
            {
                await e2e.PumpFramesUntilAsync(() => step.Started.Task.IsCompleted && e2e.Actions.Jobs.State.Detail is not null, "the step reporting where it stands", ct);
                e2e.Frame();
                e2e.ScreenText().ShouldContain("Stack, 10P/Tempel 2 (60 s): registering lights, 36 of 135");
                e2e.ScreenText().ShouldNotContain("percent", Case.Insensitive);
                // The strip while the run goes (its own words and bar), over the Files view so the picture is not the Log's; the Log
                // captures below are of the same run, at both levels.
                e2e.Actions.ChooseView(WorkbenchViewKind.Files);
                e2e.Frame();
                e2e.Frame();
                Keep(e2e, $"workbench-strip-{width}x{height}-{theme}");
                // The running step reads running in its tree row and its panel (no play button, no "Not run yet"), and no word says "made".
                var row = e2e.Actions.Tree().Single(static r => r.Row.EditIndex == 0);
                row.Running.ShouldBeTrue();
                row.Mark.ShouldBe(StepWording.RunningMark);
                row.Words.ShouldBe(StepWording.Running);
                row.Runs.ShouldBeFalse("a running step offers no play button");
                e2e.Actions.Panel()!.Step.StateLine.ShouldStartWith(StepWording.RunningLine);
                // The legend names "not run yet" on every screen, so the step's own words are the check: its row and its state line.
                row.Words.ShouldNotBe(StepWording.NotRunYet);
                e2e.Actions.Panel()!.Step.StateLine.ShouldNotBe(StepWording.NotRunYetLine);
                e2e.ScreenText().ShouldContain("up to date");
                e2e.ScreenText().ShouldNotContain("made", Case.Insensitive);

                e2e.Actions.ChooseView(WorkbenchViewKind.Log);
                e2e.Frame();
                e2e.Frame();
                // The log's lines are wrapped text, which the plain-text reader does not list: the picture is the look, the state the check.
                var job = e2e.Actions.Jobs.State;
                Keep(e2e, $"workbench-log-normal-{width}x{height}-{theme}");
                job.Shown(e2e.State.LogLevel).Select(static l => l.Text).ShouldContain("Registering lights of 10P/Tempel 2 (60 s): 135 frames");
                job.Shown(e2e.State.LogLevel).Select(static l => l.Text).ShouldNotContain(t => t.Contains("left out", StringComparison.Ordinal));

                e2e.Actions.SetLogLevel(StepLogLevel.Detailed);
                e2e.Frame();
                e2e.Frame();
                Keep(e2e, $"workbench-log-detailed-{width}x{height}-{theme}");
                job.Shown(e2e.State.LogLevel).Select(static l => l.Text).ShouldContain(t => t.Contains("left out", StringComparison.Ordinal));
            }
            finally
            {
                step.Release.TrySetResult();
            }
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    // A path in a line of the log is broken where the canvas ends, never drawn past it, on the first frame the log is on show and at every scale:
    // a width scaled twice, or not at all, reads the same as the right one at 1.
    [Theory(Timeout = 120_000)]
    [InlineData(1f, 1280u, 800u)]
    [InlineData(1.5f, 1920u, 1200u)]
    [InlineData(1.5f, 1280u, 800u)]
    public async Task ALongPathInTheLogIsBrokenWhereTheCanvasEnds(float dpiScale, uint width, uint height)
    {
        var ct = TestContext.Current.CancellationToken;
        var step = new WorkbenchStepProgressTests.ReportingOperation(items: 36, group: "10P/Tempel 2 (60 s)", realistic: true);
        var catalog = new OperationCatalog([step]);
        var folder = _folders.Create("workbench-log-path-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder,
            WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master, WorkbenchFixtures.Edit("report"))), ct);
        await using var e2e = WorkbenchE2E.Start(dpiScale, new WorkbenchRunner(catalog), catalog, width, height);
        await e2e.OpenProjectAsync(folder, ct);
        e2e.Click(e2e.StepCells()[0]);
        await e2e.PumpUntilAsync(() => e2e.Texts().Any(static t => t.Text.StartsWith("▶ Run", StringComparison.Ordinal)), "the run button", ct);
        e2e.ClickRun();
        try
        {
            await e2e.PumpFramesUntilAsync(() => step.Started.Task.IsCompleted && e2e.Actions.Jobs.State.Detail is not null, "the step reporting where it stands", ct);
            // From the files to the log: the first frame of the log breaks its lines at the log's own width.
            e2e.Actions.ChooseView(WorkbenchViewKind.Files);
            e2e.Frame();
            e2e.Actions.SetLogLevel(StepLogLevel.Detailed);
            e2e.Actions.ChooseView(WorkbenchViewKind.Log);
            e2e.Frame();
            NoWordLeavesTheCanvas(e2e);
            // The log goes to its newest line on the two frames after it changed; then it stays where it is put.
            e2e.Frame();
            e2e.Host.Screen.ScrollLogToStart();
            e2e.Frame();
            NoWordLeavesTheCanvas(e2e).ShouldContain("Astro-Organized", Case.Sensitive, "premise: the line with the path is on show");
        }
        finally
        {
            step.Release.TrySetResult();
        }
    }

    // What the canvas says, once every word of it is seen to end inside the canvas.
    private static string NoWordLeavesTheCanvas(WorkbenchE2E e2e)
    {
        var canvas = e2e.Host.Screen.CanvasRect;
        var words = e2e.Texts().Where(each => each.Bounds.X >= canvas.X && each.Bounds.Y >= canvas.Y && each.Bounds.Y < canvas.Y + canvas.Height).ToArray();
        words.ShouldNotBeEmpty("premise: the log says something");
        words.Where(each => each.Bounds.X + each.Bounds.Width > canvas.X + canvas.Width + 0.5f).Select(static each => each.Text).ShouldBeEmpty();
        e2e.TextsPastTheirFlow().ShouldBeEmpty("a word ends before the scroll bar, not under it");
        return string.Concat(words.Select(static each => each.Text));
    }

    // A step with nothing yet (its Log, the dimmed views) and the same step finished, on the Files view; kept like the others.
    [Theory(Timeout = 180_000)]
    [MemberData(nameof(CaptureCases))]
    public async Task ANewStepShowsItsLogAndAFinishedOneItsFiles(uint width, uint height, UiThemeState theme)
    {
        var ct = TestContext.Current.CancellationToken;
        var step = new WorkbenchStepProgressTests.ReportingOperation(items: 36, group: "10P/Tempel 2 (60 s)", realistic: true);
        var catalog = new OperationCatalog([step]);
        var folder = _folders.Create("workbench-files-capture-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder,
            WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master, WorkbenchFixtures.Edit("report"))), ct);
        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            await using var e2e = WorkbenchE2E.Start(1f, new WorkbenchRunner(catalog), catalog, width, height);
            await e2e.OpenProjectAsync(folder, ct);
            e2e.Click(e2e.StepCells()[0]);
            await e2e.PumpUntilAsync(() => e2e.Texts().Any(static t => t.Text.StartsWith("▶ Run", StringComparison.Ordinal)), "the run button", ct);
            e2e.Frame();
            e2e.Frame();
            e2e.Actions.EffectiveView().ShouldBe(WorkbenchViewKind.Log, "a step with nothing yet shows its log");
            Keep(e2e, $"workbench-nothing-yet-{width}x{height}-{theme}");

            e2e.ClickRun();
            await e2e.PumpFramesUntilAsync(() => step.Started.Task.IsCompleted, "the step starting", ct);
            step.Release.TrySetResult();
            await e2e.PumpFramesUntilAsync(() => !e2e.Actions.Tree().Single(static r => r.Row.EditIndex == 0).Running, "the step finishing", ct);
            e2e.Actions.ChooseView(WorkbenchViewKind.Files);
            await SettleFilesAsync(e2e, ct);
            var files = e2e.Actions.Files().ShouldNotBeNull();
            files.Rows.ShouldContain(static r => r.Role == WorkbenchFileRoles.Result, "the finished step's result is listed");
            Keep(e2e, $"workbench-files-{width}x{height}-{theme}");
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    // The panel reads "Up to date" and every file's size has landed (both arrive off the render thread after the run), so a capture
    // is of one state and not of whichever the pump caught. The wait is measured: how long the panel stays at "Not run yet".
    private static async Task SettleFilesAsync(WorkbenchE2E e2e, CancellationToken ct)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var frames = 0;
        await e2e.PumpFramesUntilAsync(() =>
        {
            frames++;
            return e2e.Actions.Panel()!.Step.StateLine != StepWording.NotRunYetLine
                && e2e.Actions.Files() is { } list
                && list.Rows.All(r => e2e.Actions.FileSize(r.FullPath) != "-" || !File.Exists(r.FullPath));
        }, "the panel and the sizes of the Files view settled", ct);
        TestContext.Current.SendDiagnosticMessage($"Files view settled after {watch.ElapsedMilliseconds} ms and {frames} frames");
        e2e.Frame();
        e2e.Frame();
    }

    // The Files view of a stack step over a capture folder, read the way the product reads it (CaptureDetection over real FITS files
    // in <capture>, the project in its workdir): a row per frame taken, the frames left out with the words the view gives, and the
    // masters the stack named. Kept like the others, at both widths and in every theme (Night included, where the ink of the kind
    // and size columns is the check). What the view lists as left out is what detection finds not stackable: a frame whose IMAGETYP
    // is not a stacked kind, or whose kind is open. A frame the stack rejects while registering is in the Log, not here.
    [Theory(Timeout = 180_000)]
    [MemberData(nameof(CaptureCases))]
    public async Task AStackStepsFilesListFramesTakenAndLeftOutWithWhy(uint width, uint height, UiThemeState theme)
    {
        var ct = TestContext.Current.CancellationToken;
        var step = new NamedStackOperation("10P/Tempel 2 (60 s)");
        var catalog = new OperationCatalog([step]);
        var capture = _folders.Create("workbench-stack-files-capture-").FullName;
        var start = new DateTimeOffset(2026, 11, 2, 20, 0, 0, TimeSpan.Zero);
        void Write(string name, FrameType kind, int minute)
        {
            var meta = new ImageMeta("synth", start.AddMinutes(minute), TimeSpan.FromSeconds(60), kind, "",
                3.76f, 3.76f, 130, TianWen.Lib.Devices.FocuserPositions.None, Filter.Luminance, 1, 1, -10f, SensorType.Monochrome, 0, 0,
                RowOrder.TopDown, 48.2f, 16.3f, ObjectName: "10P/Tempel 2", SiteElevation: 200f);
            var path = Path.Combine(capture, name);
            new Image([new float[8, 8]], BitDepth.Float32, 1f, 0f, 0f, meta).WriteToFitsFile(path);
        }

        for (var i = 1; i <= 4; i++)
        {
            Write($"Light_{i:0000}.fits", FrameType.Light, i);
        }

        Write("Light_0005.fits", FrameType.Focus, 5);
        Write("Light_0006.fits", FrameType.Scout, 6);
        // No IMAGETYP card and no folder word: the kind is open, and the pixels are not read.
        Write("Light_0007.fits", FrameType.None, 7);

        var workdir = WorkbenchProjects.WorkdirOf(capture);
        Directory.CreateDirectory(workdir);
        await WorkbenchProjectFile.WriteAsync(workdir,
            WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", capture, WorkbenchFixtures.Edit(StackOperation.Id))), ct);
        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            await using var e2e = WorkbenchE2E.Start(1f, new WorkbenchRunner(catalog), catalog, width, height);
            await e2e.OpenProjectAsync(workdir, ct);
            e2e.SelectStepOf(StackOperation.Id);
            await e2e.PumpFramesUntilAsync(() => e2e.State.Frames?.Capture is not null, "the capture folder read", ct);
            await e2e.PumpUntilAsync(() => e2e.Texts().Any(static t => t.Text.StartsWith("▶ Run", StringComparison.Ordinal)), "the run button", ct);
            e2e.ClickRun();
            await e2e.PumpFramesUntilAsync(() => step.Started.Task.IsCompleted, "the step starting", ct);
            step.Release.TrySetResult();
            await e2e.PumpFramesUntilAsync(() => !e2e.Actions.Tree().Single(static r => r.Row.EditIndex == 0).Running, "the step finishing", ct);
            e2e.Actions.ChooseView(WorkbenchViewKind.Files);
            await SettleFilesAsync(e2e, ct);

            var list = e2e.Actions.Files().ShouldNotBeNull();
            list.Taken.ShouldBe(4);
            list.LeftOut.ShouldBe(3);
            // The Needs a look group is a second view of these same files: each frame is one row, a light with no dark not also left out.
            list.Rows.Select(static r => r.Place).Distinct(StringComparer.OrdinalIgnoreCase).Count().ShouldBe(list.Rows.Count(), "no file is listed twice");
            var left = list.Rows.Where(static r => r.Role == WorkbenchFileRoles.LeftOut).ToDictionary(static r => r.Place, static r => r.Why);
            left["Light_0005.fits"].ShouldBe("IMAGETYP = Focus");
            left["Light_0006.fits"].ShouldBe("IMAGETYP = Scout");
            left["Light_0007.fits"].ShouldBe("its kind is unknown: set it in the frames panel");
            list.Rows.Where(static r => r.Role == WorkbenchFileRoles.Result).Select(static r => r.Place).ShouldBe(["10P/Tempel 2 (60 s)"], "the master the stack named, and no row for the record of it");
            Keep(e2e, $"workbench-files-stack-{width}x{height}-{theme}");
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    // The stack, as far as the workbench can tell: it names one master for the group and waits to be released.
    private sealed class NamedStackOperation(string group) : RunNamedOperation<AddSettings>
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override OperationDescription Description { get; } = new(
            StackOperation.Id, Version: 1, Title: "Stack", Verb: "none", OperationOutputKind.Stored, ExtraInputs: [], Settings: [])
        {
            NamedByRun = true,
            TakesFrameSet = true,
            Summary = "Aligns the lights of the capture and averages them into one master.",
        };

        protected override JsonTypeInfo<AddSettings> SettingsInfo => WorkbenchTestJsonContext.Default.AddSettings;

        public override ImmutableArray<string> CommandLine(AddSettings settings, IReadOnlyList<string> inputs, string output)
            => [Description.Id, inputs[0], "-o", output];

        public override async ValueTask<NamedResults> RunIntoAsync(AddSettings settings, IReadOnlyList<OperationInput> inputs, string folder, Action<string>? say,
            CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            var file = Path.Combine(folder, "master_group.fits");
            OperationOutput.Write(WorkbenchFixtures.Master(seed: 1), file, null);
            return new NamedResults(OperationOutcome.Done, [new NamedResult(group, file, [])]);
        }
    }

    // The drawn "N earlier lines are not shown" line, after a run past the log's bound: at Normal it counts the Normal lines lost, at
    // Detailed every line lost, plus those the screen leaves out of a long list. The state counters are pinned by the step tests;
    // this pins the words on the screen, so the line cannot go back to the one count for both levels.
    [Fact(Timeout = 180_000)]
    public async Task TheDrawnEarlierLinesCountIsOfTheLevelShown()
    {
        var ct = TestContext.Current.CancellationToken;
        const int items = WorkbenchJobs.MostLines + 10;
        var step = new WorkbenchStepProgressTests.ReportingOperation(items);
        var catalog = new OperationCatalog([step]);
        var folder = _folders.Create("workbench-earlier-lines-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder,
            WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master, WorkbenchFixtures.Edit("report"))), ct);
        await using var e2e = WorkbenchE2E.Start(1f, new WorkbenchRunner(catalog), catalog, 2000, 1100);
        await e2e.OpenProjectAsync(folder, ct);
        e2e.Click(e2e.StepCells()[0]);
        await e2e.PumpUntilAsync(() => e2e.Texts().Any(static t => t.Text.StartsWith("▶ Run", StringComparison.Ordinal)), "the run button", ct);
        e2e.ClickRun();
        try
        {
            await e2e.PumpFramesUntilAsync(() => step.Started.Task.IsCompleted, "the step starting", ct);
        }
        finally
        {
            step.Release.TrySetResult();
        }

        await e2e.PumpFramesUntilAsync(() => !e2e.Actions.Tree().Single(static r => r.Row.EditIndex == 0).Running, "the step finishing", ct);
        var job = e2e.Actions.Jobs.State;
        job.Dropped.ShouldBeGreaterThan(job.DroppedNormal, "the two levels lost different numbers, or the check says nothing");

        e2e.Actions.ChooseView(WorkbenchViewKind.Log);
        e2e.Actions.SetLogLevel(StepLogLevel.Normal);
        // Two frames: the log's scroll-to-end takes two (_jobScrollFrames = 2) and would otherwise undo the scroll to the start.
        e2e.Frame();
        e2e.Frame();
        e2e.Host.Screen.ScrollLogToStart();
        e2e.Frame();
        Words(e2e).ShouldContain($"{job.DroppedNormal} earlier lines are not shown");
        Words(e2e).ShouldNotContain($"{job.Dropped} earlier lines are not shown");

        e2e.Actions.SetLogLevel(StepLogLevel.Detailed);
        // Two frames: the log's scroll-to-end takes two (_jobScrollFrames = 2) and would otherwise undo the scroll to the start.
        e2e.Frame();
        e2e.Frame();
        e2e.Host.Screen.ScrollLogToStart();
        e2e.Frame();
        var left = Math.Max(0, job.Shown(StepLogLevel.Detailed).Count - WorkbenchScreen<RgbaImage>.ShownLogLines);
        Words(e2e).ShouldContain($"{job.Dropped + left} earlier lines are not shown");
    }

    // A flow draws each word with its trailing space as a leaf of its own, so the joined screen text has doubled spaces: read it as words.
    private static string Words(WorkbenchE2E e2e) => System.Text.RegularExpressions.Regex.Replace(e2e.ScreenText(), @"\s+", " ");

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
}

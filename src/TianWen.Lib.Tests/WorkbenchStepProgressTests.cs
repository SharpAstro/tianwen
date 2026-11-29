using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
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

        reports.Report(Tick(StackingPhase.Measuring, "10P (60 s)", 0, 135));
        reports.Report(Tick(StackingPhase.Registering, "10P (60 s)", 42, 135));
        reports.Report(new StackingProgress(StackingPhase.Integrating, "10P (60 s)", 7, 24,
            new IntegrationProgress(IntegrationPhase.Integrating, 7, 24, TimeSpan.Zero)));

        told.Details.Select(d => d.Words).ShouldBe(
        [
            "calibrating lights and finding stars, 0 of 135",
            "registering lights, 42 of 135",
            "integrating, strip 7 of 24",
        ]);
        told.Details.ShouldAllBe(d => d.Group == "10P (60 s)");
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

    private sealed class Direct : IProgress<double>
    {
        public List<double> Values { get; } = [];

        public void Report(double value) => Values.Add(value);
    }

    /// <summary>A step that tells the strip and the log what a stack would, then waits at a gate.</summary>
    private sealed class ReportingOperation(int items) : Operation<AddSettings>
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override OperationDescription Description { get; } = new(
            "report", Version: 1, Title: "Stack", Verb: "none", OperationOutputKind.Stored, ExtraInputs: [], Settings: [])
        {
            Summary = "Tells where it stands (a test step).",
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
            steps.Line(StepLogLevel.Normal, "Registering lights of g: 135 frames");
            for (var i = 1; i <= items; i++)
            {
                steps.Line(StepLogLevel.Detailed, $"Light_{i}.fits: registered");
            }

            steps.Detail(new StepProgress("registering lights", "g", 42, 135));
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
        var (jobs, step, _) = await StartAsync(items: WorkbenchJobs.MostLines + 10);
        step.Release.SetResult();
        await _tracker.DrainAsync();

        jobs.State.Log.Count.ShouldBe(WorkbenchJobs.MostLines);
        jobs.State.Dropped.ShouldBeGreaterThanOrEqualTo(11, "the oldest lines went, and the state counts them");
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

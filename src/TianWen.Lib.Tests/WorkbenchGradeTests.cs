using System;
using System.Collections.Concurrent;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using TianWen.Cli;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Grade as a step (#2649): the stack's own measure pass and judges over a folder of frames, nothing registered, its finding kept in the store
/// and handed to the stack after it, and that finding the file <c>tianwen stack --grade-only</c> writes.
/// </summary>
[Collection("Imaging")]
public sealed class WorkbenchGradeTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private sealed class PipelineLog(ITestOutputHelper output, ConcurrentQueue<string>? lines = null) : ILogger<StackingPipeline>
    {
        private readonly XunitLogger _inner = new(output);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => _inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lines?.Enqueue(formatter(state, exception));
            _inner.Log(logLevel, eventId, state, exception, formatter);
        }
    }

    private static string Said(WorkbenchReport report)
        => string.Join("; ", report.Images.Select(static image => image.Refusal).Concat(report.Images.SelectMany(static image => image.Steps).Select(static step => step.Message)));

    // The light out of focus in a night with a soft light: the quality cut leaves it out by its stars' width.
    private const string Soft = "LIGHT/frame_02.fits";

    // A night: ten lights of one target under one sky, in a folder of their own; with soft, the third one out of focus.
    private string Night(bool soft = false)
    {
        var frames = Path.Combine(_folders.Create("night-").FullName, "2026-12-21");
        var lights = Path.Combine(frames, "LIGHT");
        Directory.CreateDirectory(lights);
        StackingCloudEmptiedGroupTest.WriteFrames(lights, FrameType.Light, skyBackground: 100.0, defocusOf: soft ? static i => i == 2 ? 40.0 : 0.0 : null);
        return frames;
    }

    // The manifest of the project's stack step, as Inspect reads it after a stack: through the store, by the step's key and its one master.
    private static async Task<StackManifest> ManifestAsync(WorkbenchRunner runner, string project, CancellationToken ct)
    {
        var step = (await runner.StatusAsync(project, cancellationToken: ct)).Images.Single().Steps.Single(static s => s.Operation == StackOperation.Id);
        var store = await StepStore.OpenAsync(Path.Combine(project, StepStore.FolderName), ct);
        var master = store.Find(StepKey.OfResult(step.Key, step.Results.Single())).ShouldNotBeNull("the stack's master is in the store");
        return (await StackManifest.TryReadAsync(StackManifest.PathFor(master), ct)).ShouldNotBeNull();
    }

    private static ManifestFrame Of(StackManifest manifest, string place)
        => manifest.Frames.Single(frame => frame.Path.Replace('\\', '/').EndsWith(place, StringComparison.Ordinal));

    // Records every fraction as it is reported, on the reporting thread (Progress<T> would post them).
    private sealed class Fractions : IProgress<double>
    {
        public ConcurrentQueue<double> Values { get; } = new();

        public void Report(double value) => Values.Enqueue(value);
    }

    [Fact(Timeout = 300_000)]
    public async Task TheGradeStepsFindingIsTheFileTianwenStackGradeOnlyWritesAndASecondRunKeepsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = Night();
        var project = _folders.Create("grade-").FullName;
        await WorkbenchProjectFile.WriteAsync(project, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("night", frames, WorkbenchFixtures.Edit(GradeOperation.Id, new JsonObject { ["snrMin"] = 6 }))), ct);
        var log = new PipelineLog(output);
        var runner = new WorkbenchRunner(new OperationCatalog([new GradeOperation(log)]));

        var first = await runner.RunAsync(project, new WorkbenchRunOptions { Say = output.WriteLine }, ct);

        first.Succeeded.ShouldBeTrue(Said(first));
        var step = first.Images.Single().Steps.Single();
        step.State.ShouldBe(StepState.Ran, Said(first));
        var findingFile = step.Output.ShouldNotBeNull("a finding is kept in the store");
        var finding = GradeFinding.Read(findingFile).ShouldNotBeNull();
        var lights = finding.Lights.ToArray();
        lights.Length.ShouldBe(10, "every light of the night is graded");
        lights.ShouldAllBe(light => light.Metrics.StarCount > 0 && light.Grade != null, "each light was measured and graded on its calibrated pixels");
        lights.ShouldAllBe(light => light.Place.StartsWith("LIGHT/", StringComparison.Ordinal), "a light is named by its place in the folder");

        // A second run of the same project grades nothing again: the finding is the store's.
        var second = await runner.RunAsync(project, new WorkbenchRunOptions(), ct);
        second.Images.Single().Steps.Single().State.ShouldBe(StepState.Kept, Said(second));

        // The step's line through the real verb writes the same file.
        var line = step.CommandLine.ToArray();
        line[..3].ShouldBe([StepCommandLine.Program, "stack", frames]);
        line.ShouldContain("--grade-only");
        line.ShouldContain("--snr-min");
        var at = Array.IndexOf(line, "--output") + 1;
        var verbFile = Path.Combine(_folders.Create("verb-").FullName, "grades.json");
        line[at] = verbFile;
        var said = new ConcurrentQueue<string>();
        var host = Substitute.For<IConsoleHost>();
        host.When(h => h.WriteScrollable(Arg.Any<string>(), Arg.Any<bool>())).Do(call => said.Enqueue(call.Arg<string>()));
        host.When(h => h.WriteError(Arg.Any<string>())).Do(call => said.Enqueue("error: " + call.Arg<string>()));
        var verb = new StackSubCommand(host, log, Substitute.For<ICelestialObjectDB>(), new SharpenPipeline(), new FakeExternal(output, root: _folders.Create("memory-"))).Build();

        var exit = await verb.Parse(line[2..]).InvokeAsync(cancellationToken: ct);

        exit.ShouldBe(0, string.Join(Environment.NewLine, said));
        File.ReadAllBytes(verbFile).ShouldBe(File.ReadAllBytes(findingFile), "the step's finding is the file the verb writes");
    }

    [Fact(Timeout = 300_000)]
    public async Task AStackAfterAGradeLeavesOutWhatItLeftOutWithItsFateAndRecordsItsGateForInspect()
    {
        // The night has one light out of focus: the grade leaves it out for quality, and the stack after it does the same without a gate of its
        // own, recording the grade's lines and the light's reasons so Inspect after the stack draws them (they were lost: pilot's review of #2659).
        var ct = TestContext.Current.CancellationToken;
        var frames = Night(soft: true);
        var project = _folders.Create("graded-stack-").FullName;
        await WorkbenchProjectFile.WriteAsync(project, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("night", frames, WorkbenchFixtures.Edit(GradeOperation.Id), WorkbenchFixtures.Edit(StackOperation.Id))), ct);
        var lines = new ConcurrentQueue<string>();
        var log = new PipelineLog(output, lines);
        var runner = new WorkbenchRunner(new OperationCatalog([new GradeOperation(log), new StackOperation(log)]));

        var run = await runner.RunAsync(project, new WorkbenchRunOptions { Say = output.WriteLine }, ct);

        run.Succeeded.ShouldBeTrue(Said(run));
        run.Images.Single().Steps.Select(static s => s.State).ShouldBe([StepState.Ran, StepState.Ran], Said(run));
        var findingFile = run.Images.Single().Steps[0].Output.ShouldNotBeNull();
        var finding = GradeFinding.Read(findingFile).ShouldNotBeNull();
        finding.Lights.Single(static light => light.Place == Soft).LeftOut.ShouldNotBeNull("the grade leaves the soft light out").Cause.ShouldBe(GradedOutCause.Quality);
        finding.Lights.Where(static light => light.Place != Soft).ShouldAllBe(static light => light.LeftOut == null, "and keeps every other");
        using (var file = System.Text.Json.JsonDocument.Parse(File.ReadAllText(findingFile)))
        {
            file.RootElement.TryGetProperty("lights", out _).ShouldBeFalse("the file holds each light once, in its group");
        }

        lines.ShouldNotContain(line => line.Contains("[quality] sigma="), "the stack drew no gate of its own");
        var manifest = await ManifestAsync(runner, project, ct);
        Of(manifest, Soft).Fate.ShouldBe(FrameFate.SkippedQualityReject, "the fate the grade gave");
        manifest.Frames.Where(static frame => !frame.Path.Replace('\\', '/').EndsWith(Soft, StringComparison.Ordinal))
            .ShouldAllBe(static frame => frame.Fate == FrameFate.Matched, "every other light stacked");
        manifest.GateLimits.ShouldNotBeNull("the grade's lines are the stack's record, for Inspect after it");
        Of(manifest, Soft).RejectReasons.ShouldNotBeNullOrEmpty("and the soft light's reasons, for its marks and hover");
    }

    [Fact(Timeout = 300_000)]
    public async Task ALightKeptByHandIsStackedThoughTheGradeLeftItOut()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = Night(soft: true);
        var project = _folders.Create("kept-").FullName;
        await WorkbenchProjectFile.WriteAsync(project, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("night", frames, WorkbenchFixtures.Edit(GradeOperation.Id),
                WorkbenchFixtures.Edit(StackOperation.Id, new JsonObject { ["keep"] = new JsonArray(Soft) }))), ct);
        var log = new PipelineLog(output);
        var runner = new WorkbenchRunner(new OperationCatalog([new GradeOperation(log), new StackOperation(log)]));

        var run = await runner.RunAsync(project, new WorkbenchRunOptions { Say = output.WriteLine }, ct);

        run.Succeeded.ShouldBeTrue(Said(run));
        Of(await ManifestAsync(runner, project, ct), Soft).Fate.ShouldBe(FrameFate.Matched, "a keep by hand overrules the grade");
    }

    [Fact(Timeout = 300_000)]
    public async Task ALightTheGradeNeverSawMakesTheStackJudgeItsGroupItself()
    {
        // The stack takes maybe-cloud lights and the grade does not: the light the grade never judged is never stacked unjudged (pilot's review of
        // #2659); the stack judges the whole group itself and says how many lights the grading did not see.
        var ct = TestContext.Current.CancellationToken;
        var frames = Night();
        var lights = Path.Combine(frames, "LIGHT");
        File.Move(Path.Combine(lights, "frame_05.fits"), Path.Combine(lights, "MAYBE_CLOUD_frame_05.fits"));
        var project = _folders.Create("unseen-").FullName;
        await WorkbenchProjectFile.WriteAsync(project, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("night", frames, WorkbenchFixtures.Edit(GradeOperation.Id),
                WorkbenchFixtures.Edit(StackOperation.Id, new JsonObject { ["includeMaybeCloud"] = true }))), ct);
        var lines = new ConcurrentQueue<string>();
        var log = new PipelineLog(output, lines);
        var runner = new WorkbenchRunner(new OperationCatalog([new GradeOperation(log), new StackOperation(log)]));

        var run = await runner.RunAsync(project, new WorkbenchRunOptions { Say = output.WriteLine }, ct);

        run.Succeeded.ShouldBeTrue(Said(run));
        lines.ShouldContain(line => line.Contains("1 of 10 matched lights were not graded"), "the stack says what the grade did not see");
        lines.ShouldContain(line => line.Contains("[quality] sigma="), "and draws its own gate over the group");
    }

    [Fact(Timeout = 300_000)]
    public async Task TheGradesFractionRisesThroughTheMeasurePass()
    {
        // A report the pipeline gave before measuring held the bar at 99 percent for the whole pass (pilot's review of #2659).
        var ct = TestContext.Current.CancellationToken;
        var frames = Night();
        var fractions = new Fractions();
        var finding = Path.Combine(_folders.Create("fraction-").FullName, "grades.json");

        var outcome = await new GradeOperation(new PipelineLog(output)).FindAsync(new GradeSettings(), [OperationInput.FromFile(frames)], finding, output.WriteLine, fractions, ct);

        outcome.Succeeded.ShouldBeTrue(outcome.Message);
        var values = fractions.Values.ToArray();
        values.ShouldBe(values.Order().ToArray(), "the bar never goes back");
        values.Count(static v => v > 0.2 && v < 0.99).ShouldBeGreaterThanOrEqualTo(5, $"the measure pass moves the bar light by light: {string.Join(", ", values.Select(static v => v.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)))}");
    }
}

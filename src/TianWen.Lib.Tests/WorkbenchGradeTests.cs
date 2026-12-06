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
    public async Task InspectBeforeTheStackShowsTheGradesVerdictsAndLinesAndARejectByHandMovesNoLine()
    {
        // Grade decides: before the stack runs, Inspect shows the lines and the verdicts of the Grade step before it, not a gate of the stack's own.
        // The stack's own cut here would leave nothing out (sigma 0), so a light left out by the gate can only be the grade's verdict.
        var ct = TestContext.Current.CancellationToken;
        var frames = Night(soft: true);
        var project = _folders.Create("inspect-graded-").FullName;
        async Task WriteAsync(JsonArray reject) => await WorkbenchProjectFile.WriteAsync(project, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("night", frames, WorkbenchFixtures.Edit(GradeOperation.Id),
                WorkbenchFixtures.Edit(StackOperation.Id, new JsonObject { ["qualityRejectSigma"] = 0, ["reject"] = reject }))), ct);
        await WriteAsync([]);
        var log = new PipelineLog(output);
        var runner = new WorkbenchRunner(new OperationCatalog([new GradeOperation(log), new StackOperation(log)]));
        var run = await runner.RunAsync(project, new WorkbenchRunOptions { Image = "night", Through = 0, Say = output.WriteLine }, ct);
        run.Succeeded.ShouldBeTrue(Said(run));
        var finding = GradeFinding.Read(run.Images.Single().Steps[0].Output.ShouldNotBeNull()).ShouldNotBeNull().ToVerdicts();

        var first = await LightInspector.InspectAsync(project, runner, null, grade: false, cancellationToken: ct);

        first.Refusal.ShouldBeNull();
        var group = first.Groups.Single();
        group.Basis.ShouldBe(InspectionBasis.BeforeStacking, "the stack has not run");
        group.Limits.ShouldBe(finding.Limits[group.Slug].ToLimits(), "the lines are the grade's");
        var soft = group.Rows.Single(static row => row.Place == Soft);
        soft.Outcome.ShouldBe(InspectedOutcome.LeftOutByGate, "the grade left the soft light out, though the stack's own cut would not");
        soft.GateReasons.ShouldBe(finding.Lights[FrameReassignment.Normalise(Soft)].Gate);
        group.Rows.Where(static row => row.Place != Soft).ShouldAllBe(static row => row.Outcome == InspectedOutcome.Stacked, "and kept every other");

        // A reject by hand leaves one light out; the lines were drawn by the grade over the whole group and do not move.
        var other = group.Rows.First(static row => row.Place != Soft).Place;
        await WriteAsync([other]);
        var second = (await LightInspector.InspectAsync(project, runner, null, grade: false, cancellationToken: ct)).Groups.Single();

        second.Limits.ShouldBe(group.Limits, "a hand edit does not draw the grade's lines again");
        second.Rows.Single(row => row.Place == other).Outcome.ShouldBe(InspectedOutcome.LeftOutByHand);
        second.Rows.Single(static row => row.Place == Soft).Outcome.ShouldBe(InspectedOutcome.LeftOutByGate);

        // The stack after it leaves out the lights Inspect said it would, no more and no fewer.
        var stacked = await runner.RunAsync(project, new WorkbenchRunOptions { Say = output.WriteLine }, ct);
        stacked.Succeeded.ShouldBeTrue(Said(stacked));
        var manifest = await ManifestAsync(runner, project, ct);
        var leftOutByStack = manifest.Frames.Where(static frame => frame.Fate != FrameFate.Matched)
            .Select(static frame => "LIGHT/" + Path.GetFileName(frame.Path)).Order(StringComparer.Ordinal).ToArray();
        leftOutByStack.ShouldBe(second.Rows.Where(static row => row.IsLeftOut).Select(static row => row.Place).Order(StringComparer.Ordinal).ToArray(),
            "Inspect before the stack and the stack after it name the same lights");
    }

    // Grades the night, lets the test change the finding as a grading could have found it, and stacks over that finding: the stack's routine
    // with the folder handed on as the Grade step hands it. The manifest of the one master, and the pipeline's lines.
    private async Task<StackManifest> StackOverTheGradeAsync(string frames, Func<GradeFinding, GradeFinding> change, ConcurrentQueue<string> lines, CancellationToken ct)
    {
        var log = new PipelineLog(output, lines);
        var findingPath = Path.Combine(_folders.Create("finding-").FullName, "grades.json");
        var graded = await new GradeOperation(log).FindAsync(new GradeSettings(), [OperationInput.FromFile(frames)], findingPath, output.WriteLine, ct);
        graded.Succeeded.ShouldBeTrue(graded.Message);
        change(GradeFinding.Read(findingPath).ShouldNotBeNull()).Write(findingPath);
        lines.Clear();

        var stacked = await new StackOperation(log).RunIntoAsync(new StackSettings(), [OperationInput.FromFile(frames).WithGrades(findingPath)],
            _folders.Create("stacked-").FullName, output.WriteLine, progress: null, ct);

        stacked.Outcome.Succeeded.ShouldBeTrue(stacked.Outcome.Message);
        return (await StackManifest.TryReadAsync(StackManifest.PathFor(stacked.Results.Single().File), ct)).ShouldNotBeNull();
    }

    private static GradeFinding EachLight(GradeFinding finding, Func<MeasuredLight, MeasuredLight> change)
    {
        foreach (var group in finding.Groups)
        {
            group.Lights = [.. group.Lights.Select(change)];
        }

        return finding;
    }

    [Fact(Timeout = 300_000)]
    public async Task ALightTheGradeLeftOutForCloudIsSkippedForCloudInTheStack()
    {
        // The cloud judge needs a night's references to call a light cloud, so the finding says it of one light as a grading under cloud would.
        var ct = TestContext.Current.CancellationToken;
        const string Cloudy = "LIGHT/frame_04.fits";
        var lines = new ConcurrentQueue<string>();

        var manifest = await StackOverTheGradeAsync(Night(), finding => EachLight(finding,
            static light => light.Place == Cloudy ? light with { CloudWords = "sky 2.5 times the clear night's" } : light), lines, ct);

        Of(manifest, Cloudy).Fate.ShouldBe(FrameFate.SkippedCloud, "the fate the grade gave");
        manifest.Frames.Count(static frame => frame.Fate == FrameFate.Matched).ShouldBe(9, "and every other light stacked");
    }

    [Fact(Timeout = 300_000)]
    public async Task AGroupGradedAsAnotherIsJudgedByTheStackWithTheGradesOwnCut()
    {
        // The Stack step can group the lights otherwise than the Grade step did (a temperature tolerance, a pier side split): a verdict made
        // against another group's baselines is not taken. The stack judges the group itself, and with the grade's cut, which is where the cut
        // is set: here 0, so the soft light the stack's own default cut would leave out is stacked.
        var ct = TestContext.Current.CancellationToken;
        var lines = new ConcurrentQueue<string>();

        var manifest = await StackOverTheGradeAsync(Night(soft: true), finding =>
        {
            finding.QualityRejectSigma = 0f;
            return EachLight(finding, static light => light with { Group = "another-group" });
        }, lines, ct);

        lines.ShouldContain(line => line.Contains("10 of 10 matched lights were graded in another group"), "the stack says why it judges the group");
        lines.ShouldNotContain(line => line.Contains("[quality] sigma="), "with the grade's cut of 0 it draws no gate");
        Of(manifest, Soft).Fate.ShouldBe(FrameFate.Matched);
    }

    [Fact(Timeout = 300_000)]
    public async Task TheGradesBarGoesOnMovingThroughTheSecondGroup()
    {
        // Each group's measure pass filled the whole bar, so the first group's end was the bar's and a second group moved nothing (pilot's
        // review of #2659). Two groups of ten: the bar is past half way only once the second group is measuring, and still moves after.
        var ct = TestContext.Current.CancellationToken;
        var frames = Path.Combine(_folders.Create("two-").FullName, "2026-12-21");
        foreach (var target in new[] { "TargetA", "TargetB" })
        {
            var lights = Path.Combine(frames, "LIGHT", target);
            Directory.CreateDirectory(lights);
            StackingCloudEmptiedGroupTest.WriteFrames(lights, FrameType.Light, skyBackground: 100.0, target: target);
        }

        var fractions = new Fractions();
        var finding = Path.Combine(_folders.Create("fraction-").FullName, "grades.json");

        var outcome = await new GradeOperation(new PipelineLog(output)).FindAsync(new GradeSettings(), [OperationInput.FromFile(frames)], finding, output.WriteLine, fractions, ct);

        outcome.Succeeded.ShouldBeTrue(outcome.Message);
        GradeFinding.Read(finding).ShouldNotBeNull().Groups.Count.ShouldBe(2);
        var values = fractions.Values.ToArray();
        var said = string.Join(", ", values.Select(static v => v.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)));
        values.ShouldBe(values.Order().ToArray(), "the bar never goes back");
        values.Count(static v => v > 0.62 && v < 0.99).ShouldBeGreaterThanOrEqualTo(5, $"the second group's measure pass moves the bar light by light: {said}");
        values.Count(static v => v > 0.2 && v < 0.58).ShouldBeGreaterThanOrEqualTo(5, $"and the first group's fills only its share: {said}");
    }

    // The verb, as the step's line runs it: its exit code and every line it said.
    private async Task<(int Exit, string Said)> GradeVerbAsync(string[] arguments, CancellationToken ct)
    {
        var said = new ConcurrentQueue<string>();
        var host = Substitute.For<IConsoleHost>();
        host.When(h => h.WriteScrollable(Arg.Any<string>(), Arg.Any<bool>())).Do(call => said.Enqueue(call.Arg<string>()));
        host.When(h => h.WriteError(Arg.Any<string>())).Do(call => said.Enqueue("error: " + call.Arg<string>()));
        var verb = new StackSubCommand(host, new PipelineLog(output), Substitute.For<ICelestialObjectDB>(), new SharpenPipeline(),
            new FakeExternal(output, root: _folders.Create("memory-"))).Build();
        var exit = await verb.Parse(arguments).InvokeAsync(cancellationToken: ct);
        return (exit, string.Join(Environment.NewLine, said));
    }

    [Fact(Timeout = 300_000)]
    public async Task GradeOnlyNeedsAFileItCanWriteAndSaysWhyNot()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = Night();
        var elsewhere = _folders.Create("out-").FullName;
        var aFile = Path.Combine(elsewhere, "not-a-folder");
        File.WriteAllText(aFile, "");

        var none = await GradeVerbAsync([frames, "--grade-only"], ct);
        var folder = await GradeVerbAsync([frames, "--grade-only", "--output", elsewhere], ct);
        var under = await GradeVerbAsync([frames, "--grade-only", "--output", Path.Combine(aFile, "grades.json")], ct);

        none.Exit.ShouldBe(1);
        none.Said.ShouldContain("name it with --output");
        folder.Exit.ShouldBe(1);
        folder.Said.ShouldContain("names a folder");
        under.Exit.ShouldBe(1, "a folder that cannot be made is a refusal in words, never an unhandled exception");
        under.Said.ShouldContain("cannot be made");
        Directory.GetFileSystemEntries(frames).Select(Path.GetFileName).ShouldBe(["LIGHT"], "the frames folder gained nothing");
    }

    [Fact(Timeout = 300_000)]
    public async Task InspectBeforeGradeHasRunDrawsTheCutSetOnGradeNotTheStacks()
    {
        // Where the Grade step has no finding to read (not made since its settings changed), Inspect draws the lines itself, and with the cut
        // set on Grade: the Stack step's own cut is not offered in its panel after a Grade step (pilot's review of #2659).
        var ct = TestContext.Current.CancellationToken;
        var frames = Night(soft: true);
        var project = _folders.Create("inspect-stale-").FullName;
        async Task<InspectedOutcome> SoftAfterAsync(float gradeCut, float stackCut)
        {
            await WorkbenchProjectFile.WriteAsync(project, WorkbenchFixtures.Project(
                WorkbenchFixtures.Picture("night", frames, WorkbenchFixtures.Edit(GradeOperation.Id, new JsonObject { ["qualityRejectSigma"] = gradeCut }),
                    WorkbenchFixtures.Edit(StackOperation.Id, new JsonObject { ["qualityRejectSigma"] = stackCut }))), ct);
            var log = new PipelineLog(output);
            var inspected = await LightInspector.InspectAsync(project, new WorkbenchRunner(new OperationCatalog([new GradeOperation(log), new StackOperation(log)])),
                null, grade: true, cancellationToken: ct);
            inspected.Refusal.ShouldBeNull();
            return inspected.Groups.Single().Rows.Single(static row => row.Place == Soft).Outcome;
        }

        (await SoftAfterAsync(gradeCut: 0f, stackCut: 2f)).ShouldNotBe(InspectedOutcome.LeftOutByGate, "Grade's cut of 0 leaves nothing out, whatever the stack's says");
        (await SoftAfterAsync(gradeCut: 2f, stackCut: 0f)).ShouldBe(InspectedOutcome.LeftOutByGate, "and Grade's cut of 2 leaves the soft light out");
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

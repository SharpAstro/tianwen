using System;
using System.Collections.Concurrent;
using System.CommandLine;
using System.IO;
using System.Linq;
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
/// Calibrate as a step (#2567): the calibration masters of a capture made once, into the project's masters folder, where the Grade and the
/// Stack steps after it take each one instead of building it again; its finding lists them and is the file <c>tianwen stack --masters-only</c> writes.
/// </summary>
[Collection("Imaging")]
public sealed class WorkbenchCalibrateTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private sealed class PipelineLog(ITestOutputHelper output, ConcurrentQueue<string> lines) : ILogger<StackingPipeline>
    {
        private readonly XunitLogger _inner = new(output);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => _inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lines.Enqueue(formatter(state, exception));
            _inner.Log(logLevel, eventId, state, exception, formatter);
        }
    }

    private static string Said(WorkbenchReport report)
        => string.Join("; ", report.Images.Select(static image => image.Refusal).Concat(report.Images.SelectMany(static image => image.Steps).Select(static step => step.Message)));

    // A night: ten lights and ten darks of the same exposure and temperature, each in a folder of its own.
    private string Night()
    {
        var frames = Path.Combine(_folders.Create("night-").FullName, "2026-12-21");
        foreach (var (folder, kind) in new[] { ("LIGHT", FrameType.Light), ("DARK", FrameType.Dark) })
        {
            var at = Path.Combine(frames, folder);
            Directory.CreateDirectory(at);
            StackingCloudEmptiedGroupTest.WriteFrames(at, kind, skyBackground: 100.0);
        }

        return frames;
    }

    [Fact(Timeout = 300_000)]
    public async Task TheMastersAreMadeOnceAndTheGradeAndTheStackAfterItTakeThem()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = Night();
        var project = _folders.Create("calibrated-").FullName;
        await WorkbenchProjectFile.WriteAsync(project, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("night", frames,
            WorkbenchFixtures.Edit(CalibrateOperation.Id), WorkbenchFixtures.Edit(GradeOperation.Id), WorkbenchFixtures.Edit(StackOperation.Id))), ct);
        var lines = new ConcurrentQueue<string>();
        var log = new PipelineLog(output, lines);
        var runner = new WorkbenchRunner(new OperationCatalog([new CalibrateOperation(log), new GradeOperation(log), new StackOperation(log)]));

        var run = await runner.RunAsync(project, new WorkbenchRunOptions { Say = output.WriteLine }, ct);

        run.Succeeded.ShouldBeTrue(Said(run));
        run.Images.Single().Steps.Select(static step => step.State).ShouldBe([StepState.Ran, StepState.Ran, StepState.Ran], Said(run));
        var finding = CalibrationFinding.Read(run.Images.Single().Steps[0].Output.ShouldNotBeNull()).ShouldNotBeNull();
        var master = finding.Masters.ShouldHaveSingleItem("one dark master: the night has one set of darks");
        master.Kind.ShouldBe(nameof(FrameType.Dark));
        master.Frames.ShouldBe(10);
        File.Exists(Path.Combine(project, StepStore.FolderName, StepStore.MastersFolderName, master.File)).ShouldBeTrue("the master is in the project's masters folder");

        // Each step's own line is the stack verb's over the folder of frames: what a Calibrate or a Grade hands on is no input of a terminal.
        run.Images.Single().Steps.ShouldAllBe(step => step.CommandLine.Length > 3 && step.CommandLine[1] == "stack" && step.CommandLine[2] == frames);

        // The one master was built once, by Calibrate; the Grade and the Stack each took it as it was.
        lines.Count(static line => line.TrimStart().StartsWith("built ", StringComparison.Ordinal)).ShouldBe(1, string.Join(Environment.NewLine, lines));
        lines.Count(static line => line.TrimStart().StartsWith("cached ", StringComparison.Ordinal)).ShouldBe(2, "the grade and the stack took it");

        // A second run makes nothing.
        var again = await runner.RunAsync(project, new WorkbenchRunOptions(), ct);
        again.Images.Single().Steps.ShouldAllBe(static step => step.State == StepState.Kept, Said(again));
    }

    [Fact(Timeout = 300_000)]
    public async Task TheStepsFindingIsTheFileTheVerbWritesWithTheMastersBesideIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = Night();
        var project = _folders.Create("calibrate-").FullName;
        await WorkbenchProjectFile.WriteAsync(project, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("night", frames, WorkbenchFixtures.Edit(CalibrateOperation.Id))), ct);
        var lines = new ConcurrentQueue<string>();
        var log = new PipelineLog(output, lines);
        var runner = new WorkbenchRunner(new OperationCatalog([new CalibrateOperation(log)]));
        var run = await runner.RunAsync(project, new WorkbenchRunOptions(), ct);
        run.Succeeded.ShouldBeTrue(Said(run));
        var step = run.Images.Single().Steps.Single();
        var findingFile = step.Output.ShouldNotBeNull();

        var line = step.CommandLine.ToArray();
        line[..3].ShouldBe([StepCommandLine.Program, "stack", frames]);
        line.ShouldContain("--masters-only");
        var at = Array.IndexOf(line, "--output") + 1;
        var verbFile = Path.Combine(_folders.Create("verb-").FullName, "masters.json");
        line[at] = verbFile;
        var said = new ConcurrentQueue<string>();
        var host = Substitute.For<IConsoleHost>();
        host.When(h => h.WriteScrollable(Arg.Any<string>(), Arg.Any<bool>())).Do(call => said.Enqueue(call.Arg<string>()));
        host.When(h => h.WriteError(Arg.Any<string>())).Do(call => said.Enqueue("error: " + call.Arg<string>()));
        var verb = new StackSubCommand(host, log, Substitute.For<ICelestialObjectDB>(), new SharpenPipeline(), new FakeExternal(output, root: _folders.Create("memory-"))).Build();

        var exit = await verb.Parse(line[2..]).InvokeAsync(cancellationToken: ct);

        exit.ShouldBe(0, string.Join(Environment.NewLine, said));
        File.ReadAllBytes(verbFile).ShouldBe(File.ReadAllBytes(findingFile), "the step's finding is the file the verb writes");
        var master = CalibrationFinding.Read(verbFile).ShouldNotBeNull().Masters.ShouldHaveSingleItem();
        File.Exists(Path.Combine(CalibrateOperation.MastersBeside(verbFile), master.File)).ShouldBeTrue("the verb's masters are beside its file");
        Directory.GetFileSystemEntries(frames).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray().ShouldBe(["DARK", "LIGHT"], "the frames folder gained nothing");
    }

    [Fact(Timeout = 60_000)]
    public async Task AnImageStepAfterACalibrateOfAFolderIsRefusedByAStatusAlready()
    {
        // Calibrate makes masters and hands the folder of frames on; a step that takes an image said "will run" there and was refused only once
        // everything before it had been made.
        var ct = TestContext.Current.CancellationToken;
        var project = _folders.Create("calibrate-then-image-").FullName;
        await WorkbenchProjectFile.WriteAsync(project, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("night", Night(),
            WorkbenchFixtures.Edit(CalibrateOperation.Id), WorkbenchFixtures.Edit("add"))), ct);

        var status = await new WorkbenchRunner(new OperationCatalog([new CalibrateOperation(), new AddOperation("add")])).StatusAsync(project, cancellationToken: ct);

        var steps = status.Images.Single().Steps;
        steps[0].State.ShouldBe(StepState.WillRun, Said(status));
        steps[1].State.ShouldBe(StepState.Refused, "a folder of frames is no image, whatever went over it before");
        steps[1].Message.ShouldNotBeNull().ShouldContain("is a folder of frames");
    }

    [Fact(Timeout = 300_000)]
    public async Task TheInspectionSaysAMasterTheCalibrateStepMadeIsBuiltAndSaysSoNoLongerOnceItsFramesChange()
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = Night();
        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        var workdir = WorkbenchProjects.WorkdirOf(capture);
        async Task<CalibrationState> DarkAsync()
        {
            var inspected = await CalibrationInspector.InspectAsync(workdir, group: null, ct);
            return inspected.Inspection.ShouldNotBeNull(inspected.Refusal).Groups.Single().Of(CalibrationRole.Dark).State;
        }

        (await DarkAsync()).ShouldNotBe(CalibrationState.Cached, "nothing has been made yet");
        var run = await new WorkbenchRunner(WorkbenchFixtures.CaptureCatalog()).RunAsync(workdir, new WorkbenchRunOptions { Image = "2026-12-21", Through = 0 }, ct);
        run.Images.Single().Steps[0].State.ShouldBe(StepState.Ran, Said(run));

        (await DarkAsync()).ShouldBe(CalibrationState.Cached, "the panel said the stack would build a master that was there");

        // One dark is taken away: the master that is there is of other frames, and the stack makes it again.
        File.Delete(Directory.EnumerateFiles(Path.Combine(capture, "DARK")).First());
        (await DarkAsync()).ShouldNotBe(CalibrationState.Cached);
    }

    // Records every fraction as it is reported, on the reporting thread.
    private sealed class Fractions : IProgress<double>
    {
        public ConcurrentQueue<double> Values { get; } = new();

        public void Report(double value) => Values.Enqueue(value);
    }

    [Fact(Timeout = 300_000)]
    public async Task TheBarFillsThroughTheMastersAndNeverGoesBack()
    {
        // The calibration took the grading's mapping, in which the masters fill a fifth of the bar: it stood at 20 percent or less to its end
        // (pilot's review of #2659). Two sets of frames, darks and flats, so each master fills its own share.
        var ct = TestContext.Current.CancellationToken;
        var frames = Night();
        var flats = Path.Combine(frames, "FLAT");
        Directory.CreateDirectory(flats);
        StackingCloudEmptiedGroupTest.WriteFrames(flats, FrameType.Flat, skyBackground: 2000.0);
        var fractions = new Fractions();
        var finding = Path.Combine(_folders.Create("fraction-").FullName, "masters.json");

        var outcome = await new CalibrateOperation(new PipelineLog(output, new ConcurrentQueue<string>()))
            .FindAsync(new CalibrateSettings(), [OperationInput.FromFile(frames)], finding, output.WriteLine, fractions, ct);

        outcome.Succeeded.ShouldBeTrue(outcome.Message);
        CalibrationFinding.Read(finding).ShouldNotBeNull().Masters.Count.ShouldBe(2, "a dark and a flat");
        var values = fractions.Values.ToArray();
        var said = string.Join(", ", values.Select(static v => v.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)));
        values.ShouldBe(values.Order().ToArray(), $"the bar never goes back: {said}");
        values.Max().ShouldBeGreaterThan(0.9, $"the masters fill the whole bar: {said}");
        values.Count(static v => v > 0.2 && v < 0.5).ShouldBeGreaterThanOrEqualTo(3, $"and the first master fills only its share: {said}");

        // Again, into the same masters folder: every master is kept, and each kept one is its whole share done, so the bar ends full (a
        // kept master once said none of its share, and the bar ended at the last master's start; pilot's review of #2659).
        var again = new Fractions();
        (await new CalibrateOperation(new PipelineLog(output, new ConcurrentQueue<string>()))
            .FindAsync(new CalibrateSettings(), [OperationInput.FromFile(frames)], finding, output.WriteLine, again, ct)).Succeeded.ShouldBeTrue();
        var kept = again.Values.ToArray();
        var saidAgain = string.Join(", ", kept.Select(static v => v.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)));
        kept.ShouldBe(kept.Order().ToArray(), $"the bar never goes back: {saidAgain}");
        kept.Max().ShouldBeGreaterThan(0.99, $"with every master kept the bar still ends full: {saidAgain}");
    }
}

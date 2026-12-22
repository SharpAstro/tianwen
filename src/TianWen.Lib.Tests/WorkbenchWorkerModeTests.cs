using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The runner's worker mode (<see cref="StepExecutionSetting.InWorker"/>), driven through a fake launcher: no real process. The fake
/// child either does what <c>tianwen workbench step</c> does (it runs the request through <see cref="StepWorker"/> in memory) or
/// writes the lines and the exit a test scripts.
/// </summary>
[Collection("Imaging")]
public sealed class WorkbenchWorkerModeTests : IDisposable
{
    private readonly TempFolders _folders = new();
    private readonly AddOperation _add = new("add");
    private readonly OperationCatalog _catalog;

    public WorkbenchWorkerModeTests() => _catalog = new OperationCatalog([_add, new CropOperation()]);

    public void Dispose() => _folders.Dispose();

    /// <summary>A launcher that hands each launch to a script and records it.</summary>
    private sealed class FakeLauncher(Func<StepWorkerLaunch, Action<string>, CancellationToken, Task<StepWorkerExit>> script) : IStepWorkerLauncher
    {
        public ConcurrentQueue<StepWorkerLaunch> Launches { get; } = [];

        public Task<StepWorkerExit> RunAsync(StepWorkerLaunch launch, Action<string> stdoutLine, CancellationToken cancellationToken)
        {
            Launches.Enqueue(launch);
            return script(launch, stdoutLine, cancellationToken);
        }
    }

    private static readonly StepWorkerExit Held = new(0, [], []);

    // The child as it is: the request file through StepWorker, its lines handed on as they are written.
    private Func<StepWorkerLaunch, Action<string>, CancellationToken, Task<StepWorkerExit>> RealChild(ImmutableArray<string> notHeld = default, OperationCatalog? catalog = null)
        => async (launch, line, ct) =>
        {
            var writer = new LineWriter(line);
            var code = await StepWorker.RunAsync(await File.ReadAllTextAsync(launch.Arguments[2], ct), catalog ?? _catalog, writer, launch.MemoryBudgetBytes, ct);
            return new StepWorkerExit(code, [], notHeld.IsDefault ? [] : notHeld);
        };

    private sealed class LineWriter(Action<string> line) : StringWriter
    {
        public override void WriteLine(string? value) => line(value ?? string.Empty);
    }

    private sealed class Told : IProgress<WorkbenchProgress>
    {
        private readonly ConcurrentQueue<WorkbenchProgress> _reports = [];

        public ImmutableArray<WorkbenchProgress> Reports => [.. _reports];

        public void Report(WorkbenchProgress value) => _reports.Enqueue(value);
    }

    private static JsonObject Amount(float amount) => new() { ["amount"] = amount };

    private async Task<string> ProjectAsync(string name, Func<string, WorkbenchProject> project)
    {
        var folder = _folders.Create(name + "-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder, project(master), TestContext.Current.CancellationToken);
        return folder;
    }

    private static StepExecutionSetting Worker(IStepWorkerLauncher launcher) => StepExecutionSetting.InWorker("tianwen", 2L << 30, launcher);

    private static string[] StoreFiles(string folder)
        => [.. Directory.EnumerateFiles(Path.Combine(folder, StepStore.FolderName), "*.fits").Select(static file => Path.GetFileName(file)).Order(StringComparer.Ordinal)];

    [Fact]
    public void TheAppPicksTheWorkerWhereTheProgramIsBesideItAndStatesAFractionOfTheRam()
    {
        var program = Path.Combine("app", WorkbenchExecutionChoice.ProgramFileName);
        var decision = WorkbenchExecutionChoice.Choose("app", 16L << 30, canStartProcesses: true, path => path == program);

        decision.Setting.Mode.ShouldBe(StepExecutionMode.Worker);
        decision.Setting.ProgramPath.ShouldBe(program);
        decision.Setting.MemoryBudgetBytes.ShouldBe(8L << 30);
    }

    [Fact]
    public void TheAppRunsInProcessAndSaysWhyWhereTheProgramIsMissingOrTheHostCannotStartOne()
    {
        var missing = WorkbenchExecutionChoice.Choose("app", 16L << 30, canStartProcesses: true, static _ => false);
        missing.Setting.Mode.ShouldBe(StepExecutionMode.InProcess);
        missing.Note.ShouldContain(WorkbenchExecutionChoice.ProgramFileName);

        var web = WorkbenchExecutionChoice.Choose("app", 16L << 30, canStartProcesses: false, static _ => true);
        web.Setting.Mode.ShouldBe(StepExecutionMode.InProcess);
        web.Note.ShouldContain("cannot start");
    }

    [Fact]
    public void ATinyMachineStillGetsAWorkableBudget()
        => WorkbenchExecutionChoice.BudgetFor(1L << 20).ShouldBe(1L << 28);

    [Fact]
    public void InProcessIsTheDefault()
        => new WorkbenchRunOptions().Execution.Mode.ShouldBe(StepExecutionMode.InProcess);

    // The store's file names and bytes: what a worker run must leave exactly as an in-process run does.
    private static void ShouldHoldTheSameStoreBytes(string inWorker, string inProcess)
    {
        StoreFiles(inWorker).ShouldBe(StoreFiles(inProcess));
        StoreFiles(inProcess).ShouldNotBeEmpty();
        foreach (var file in StoreFiles(inWorker))
        {
            File.ReadAllBytes(Path.Combine(inWorker, StepStore.FolderName, file))
                .ShouldBe(File.ReadAllBytes(Path.Combine(inProcess, StepStore.FolderName, file)), file);
        }
    }

    // Runs the project in a folder made by `make` twice, in process and in the worker, and compares the stores.
    private async Task<(WorkbenchReport Report, FakeLauncher Launcher)> RunBothAsync(OperationCatalog catalog, Func<string, Task<string>> make)
    {
        var ct = TestContext.Current.CancellationToken;
        var inProcess = await make("in-process");
        var inWorker = await make("in-worker");
        var runner = new WorkbenchRunner(catalog);
        var launcher = new FakeLauncher(RealChild(catalog: catalog));

        var expected = await runner.RunAsync(inProcess, cancellationToken: ct);
        var report = await runner.RunAsync(inWorker, new WorkbenchRunOptions { Execution = Worker(launcher) }, ct);

        expected.Succeeded.ShouldBeTrue(string.Join("; ", expected.Images.SelectMany(static i => i.Steps).Select(static st => st.Message)));
        report.Succeeded.ShouldBeTrue(string.Join("; ", report.Images.SelectMany(static i => i.Steps).Select(static st => st.Message)));
        ShouldHoldTheSameStoreBytes(inWorker, inProcess);
        return (report, launcher);
    }

    [Fact(Timeout = 120_000)]
    public async Task AWorkerRunCommitsTheSameStoreBytesAsAnInProcessRunAfterADerivedInput()
    {
        var crop = new JsonObject { ["x"] = 20, ["y"] = 10, ["width"] = 100, ["height"] = 80 };
        var (report, launcher) = await RunBothAsync(_catalog, name => ProjectAsync(name, master => WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master,
            WorkbenchFixtures.Edit(CropOperation.Id, crop), WorkbenchFixtures.Edit("add", Amount(1)), WorkbenchFixtures.Edit("add", Amount(2))))));

        States(report).ShouldBe([StepState.Derived, StepState.Ran, StepState.Ran]);
        launcher.Launches.Count.ShouldBe(2, "one worker a step that writes a file; a crop is derived in memory");
    }

    [Fact(Timeout = 120_000)]
    public async Task AFindingStepRunsInTheWorkerAndKeepsTheSameFindingAsInProcess()
    {
        var solution = new WCS(83.822083 / 15.0, -5.391111) { CRPix1 = 127.3125, CRPix2 = 95.6875, CD1_1 = -0.0005273, CD1_2 = 0.0000134, CD2_1 = 0.0000139, CD2_2 = 0.0005269 };
        var catalog = new OperationCatalog([new SolveOperation(new FixedPlateSolver(solution)), _add]);
        var (_, launcher) = await RunBothAsync(catalog, name => ProjectAsync(name, master => WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master,
            WorkbenchFixtures.Edit(SolveOperation.Id), WorkbenchFixtures.Edit("add", Amount(1))))));

        launcher.Launches.Count.ShouldBe(2, "the finding and the step after it");
    }

    /// <summary>A step that notes every map its input has, as it is handed it, and writes its input back.</summary>
    private sealed class NoteMapsOperation : Operation<AddSettings>
    {
        public ConcurrentQueue<ImmutableDictionary<MasterMap, float[]>> Handed { get; } = [];

        public override OperationDescription Description { get; } = new(
            "note-maps", Version: 1, Title: "Note maps", Verb: "none", OperationOutputKind.Stored, ExtraInputs: [], Settings: []);

        protected override JsonTypeInfo<AddSettings> SettingsInfo => WorkbenchTestJsonContext.Default.AddSettings;

        public override ImmutableArray<string> CommandLine(AddSettings settings, IReadOnlyList<string> inputs, string output)
            => [Description.Id, inputs[0], "-o", output];

        public override ValueTask<OperationOutcome> RunAsync(AddSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
            CancellationToken cancellationToken)
        {
            if (!inputs[0].TryRead(out var image, out var wcs, out var refusal))
            {
                return ValueTask.FromResult(OperationOutcome.BadInput(refusal));
            }

            var handed = ImmutableDictionary.CreateBuilder<MasterMap, float[]>();
            foreach (var map in Enum.GetValues<MasterMap>())
            {
                if (inputs[0].ReadMap(map, image.Width, image.Height) is { } plane)
                {
                    handed[map] = plane.GetChannelSpan(0).ToArray();
                }
            }

            Handed.Enqueue(handed.ToImmutable());
            OperationOutput.Write(image, outputPath, wcs);
            return ValueTask.FromResult(OperationOutcome.Done);
        }
    }

    // A plane of the fixtures' size whose value at (x, y) is what `at` says.
    private static Image Plane(Func<int, int, float> at)
    {
        var plane = new float[WorkbenchFixtures.H, WorkbenchFixtures.W];
        var (min, max) = (float.MaxValue, float.MinValue);
        for (var y = 0; y < WorkbenchFixtures.H; y++)
        {
            for (var x = 0; x < WorkbenchFixtures.W; x++)
            {
                plane[y, x] = at(x, y);
                (min, max) = (MathF.Min(min, plane[y, x]), MathF.Max(max, plane[y, x]));
            }
        }

        return new Image([plane], BitDepth.Float32, max, min, 0f, WorkbenchFixtures.Meta());
    }

    [Theory(Timeout = 120_000)]
    [InlineData(CropOperation.Id)]
    [InlineData(SolveOperation.Id)]
    public async Task AStepAfterADerivedOneIsHandedEveryMapInTheWorkerAsInProcessToTheBit(string derived)
    {
        // Until 2026-12-22 the worker's denoiser got no coverage after a crop, and a star remover after a solve the measured noise only in the
        // worker: one key, two results. The weights are a drizzle's, which are no whole numbers.
        var solution = new WCS(83.822083 / 15.0, -5.391111) { CRPix1 = 127.3125, CRPix2 = 95.6875, CD1_1 = -0.0005273, CD1_2 = 0.0000134, CD2_1 = 0.0000139, CD2_2 = 0.0005269 };
        var note = new NoteMapsOperation();
        var catalog = new OperationCatalog([new CropOperation(), new SolveOperation(new FixedPlateSolver(solution)), note]);
        var crop = new JsonObject { ["x"] = 20, ["y"] = 10, ["width"] = 100, ["height"] = 80 };

        await RunBothAsync(catalog, name => ProjectAsync(name, master =>
        {
            IntegrationFitsWriter.WriteCoverageMap(master, Plane(static (x, y) => 0.37f + (0.0123f * x) + (0.0071f * y)), frameCount: 40);
            IntegrationFitsWriter.WriteSaturationMap(master, Plane(static (x, y) => x > 60 && y > 40 ? 1.6180f + (0.031f * (x % 7)) : 0f), frameCount: 40);
            IntegrationFitsWriter.WriteStandardErrorMap(master, Plane(static (x, _) => 0.0036f + (0.0000031f * x)), frameCount: 40);
            return WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master,
                WorkbenchFixtures.Edit(derived, derived == CropOperation.Id ? crop : null), WorkbenchFixtures.Edit("note-maps")));
        }));

        var handed = note.Handed.ToArray();
        handed.Length.ShouldBe(2, "in process, then in the worker");
        foreach (var map in Enum.GetValues<MasterMap>())
        {
            var inProcess = handed[0].GetValueOrDefault(map).ShouldNotBeNull($"in process the step is handed the {map}");
            var inWorker = handed[1].GetValueOrDefault(map).ShouldNotBeNull($"in the worker the step is handed the {map}");
            inWorker.AsSpan().SequenceEqual(inProcess).ShouldBeTrue($"the {map} to the bit");
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task AStepWithSeveralResultsPlacesItsExtraResultWhereTheRunnerSaidAndTheStoreHoldsTheSameBytes()
    {
        var catalog = new OperationCatalog([new SplitOperation(), _add]);
        var (_, launcher) = await RunBothAsync(catalog, name => ProjectAsync(name, master => WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("m", master, WorkbenchFixtures.Edit("split", Amount(2))),
            WorkbenchFixtures.StartingFromResult("h", "m", SplitOperation.Half, WorkbenchFixtures.Edit("add", Amount(1))))));

        launcher.Launches.Count.ShouldBe(2, "the split, and the step after its extra result");
    }

    [Fact(Timeout = 120_000)]
    public async Task ARunNamedStepCarriesItsNamedResultsAndCompanionsBackAndTheStoreHoldsTheSameBytes()
    {
        var catalog = new OperationCatalog([new SplitFramesOperation(), _add]);
        var (_, launcher) = await RunBothAsync(catalog, async name =>
        {
            var project = _folders.Create(name + "-").FullName;
            var frames = Path.Combine(_folders.Create(name + "-frames-").FullName, "night");
            Directory.CreateDirectory(frames);
            File.WriteAllBytes(Path.Combine(frames, "a.fits"), Enumerable.Repeat((byte)1, 2880).ToArray());
            File.WriteAllBytes(Path.Combine(frames, "b.fits"), Enumerable.Repeat((byte)2, 2880).ToArray());
            await WorkbenchProjectFile.WriteAsync(project, WorkbenchFixtures.Project(
                WorkbenchFixtures.Picture("night", frames, WorkbenchFixtures.Edit("split-frames")),
                WorkbenchFixtures.StartingFromResult("a", "night", "a", WorkbenchFixtures.Edit("add", Amount(1)))), TestContext.Current.CancellationToken);
            return project;
        });

        launcher.Launches.Count.ShouldBe(2, "the run-named step and the step after one of its results");
    }

    [Fact(Timeout = 120_000)]
    public async Task TheWorkerIsToldWhatTheRunnerWouldHaveToldTheOperation()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("request", m => WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", m, WorkbenchFixtures.Edit("add", Amount(3)))));
        var requests = new List<StepRequest>();
        var child = RealChild();
        var launcher = new FakeLauncher((launch, line, token) =>
        {
            StepWorkerProtocol.TryReadRequest(File.ReadAllText(launch.Arguments[2]), out var request, out _).ShouldBeTrue();
            requests.Add(request);
            return child(launch, line, token);
        });

        await new WorkbenchRunner(_catalog).RunAsync(folder, new WorkbenchRunOptions { Execution = Worker(launcher) }, ct);

        var launch = launcher.Launches.Single();
        launch.ProgramPath.ShouldBe("tianwen");
        launch.Arguments.Take(2).ShouldBe(["workbench", "step"]);
        launch.MemoryBudgetBytes.ShouldBe(2L << 30);
        requests.Single().Operation.ShouldBe("add");
        requests.Single().MemoryBudgetBytes.ShouldBe(2L << 30);
        requests.Single().Settings.ShouldContain("3");
    }

    [Fact(Timeout = 120_000)]
    public async Task ProgressAndLogLinesArriveAsTheStepGoes()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("lines", m => WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", m, WorkbenchFixtures.Edit("add", Amount(1)))));
        var told = new Told();
        var child = RealChild();
        var launcher = new FakeLauncher(async (launch, line, token) =>
        {
            line(StepWorkerProtocol.Write(StepLine.OfFraction(0.5)));
            line(StepWorkerProtocol.Write(StepLine.OfProgress(new StepProgress("integrating", "m", 3, 10, "strip"))));
            line(StepWorkerProtocol.Write(StepLine.OfLog(StepLogLevel.Detailed, "strip 3 done")));
            line("not json, a stray write");
            return await child(launch, line, token);
        });

        var report = await new WorkbenchRunner(_catalog).RunAsync(folder, new WorkbenchRunOptions { Execution = Worker(launcher), Progress = told }, ct);

        report.Succeeded.ShouldBeTrue();
        told.Reports.ShouldContain(static r => r.Kind == WorkbenchProgressKind.Fraction && Math.Abs(r.Fraction - 0.5) < 1e-9);
        told.Reports.ShouldContain(static r => r.Kind == WorkbenchProgressKind.Detail && r.Step == new StepProgress("integrating", "m", 3, 10, "strip"));
        told.Reports.ShouldContain(static r => r.Kind == WorkbenchProgressKind.Line && r.Level == StepLogLevel.Detailed && r.Message == "strip 3 done");
        told.Reports.ShouldContain(static r => r.Kind == WorkbenchProgressKind.Line && r.Message == "added 1");
    }

    [Fact(Timeout = 120_000)]
    public async Task ARefusalLineIsTheStepsRefusalAndNothingIsCommitted()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("refused", m => WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", m, WorkbenchFixtures.Edit("add", Amount(1)))));
        var launcher = new FakeLauncher((_, line, _) =>
        {
            line(StepWorkerProtocol.Write(StepLine.OfRefusal(OperationFailure.Failed, "the stars are too few")));
            return Task.FromResult(new StepWorkerExit(StepWorker.ExitRefused, [], []));
        });

        var report = await new WorkbenchRunner(_catalog).RunAsync(folder, new WorkbenchRunOptions { Execution = Worker(launcher) }, ct);

        report.Succeeded.ShouldBeFalse();
        var step = report.Images[0].Steps.Single();
        step.State.ShouldBe(StepState.Refused);
        step.Message.ShouldBe("the stars are too few");
        StoreFiles(folder).ShouldBeEmpty();
    }

    [Fact(Timeout = 120_000)]
    public async Task ACrashWithNoClosingLineIsARefusalWithTheCauseAndTheLastStderrLines()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("crash", m => WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", m, WorkbenchFixtures.Edit("add", Amount(1)))));
        var launcher = new FakeLauncher((_, _, _) => Task.FromResult(new StepWorkerExit(134, ["Unhandled exception.", "   at Foo.Bar()"], [])));

        var report = await new WorkbenchRunner(_catalog).RunAsync(folder, new WorkbenchRunOptions { Execution = Worker(launcher) }, ct);

        var step = report.Images[0].Steps.Single();
        step.State.ShouldBe(StepState.Refused);
        step.Message.ShouldNotBeNull().ShouldContain("exit code 134");
        step.Message.ShouldContain("Unhandled exception. |    at Foo.Bar()");
    }

    [Fact(Timeout = 120_000)]
    public async Task AnOutOfMemoryExitIsARefusalThatSaysSoAndWhatItWasTold()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("oom", m => WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", m, WorkbenchFixtures.Edit("add", Amount(1)))));
        var launcher = new FakeLauncher((_, _, _) => Task.FromResult(new StepWorkerExit(137, ["Killed"], [])));

        var report = await new WorkbenchRunner(_catalog).RunAsync(folder, new WorkbenchRunOptions { Execution = Worker(launcher) }, ct);

        var step = report.Images[0].Steps.Single();
        step.State.ShouldBe(StepState.Refused);
        step.Message.ShouldNotBeNull().ShouldContain("ran out of memory");
        step.Message.ShouldContain("2 GiB");
        step.Message.ShouldContain("Killed");
    }

    [Fact(Timeout = 120_000)]
    public async Task CancellingTheRunStopsTheChildAndEndsTheRun()
    {
        var folder = await ProjectAsync("stop", m => WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", m, WorkbenchFixtures.Edit("add", Amount(1)))));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launcher = new FakeLauncher(async (_, _, token) =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            finally
            {
                stopped.SetResult();
            }

            return Held;
        });

        var run = new WorkbenchRunner(_catalog).RunAsync(folder, new WorkbenchRunOptions { Execution = Worker(launcher) }, cts.Token);
        await started.Task;
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(async () => await run);
        stopped.Task.IsCompletedSuccessfully.ShouldBeTrue("the child's stop ran before the run ended");
        StoreFiles(folder).ShouldBeEmpty();
    }

    [Fact(Timeout = 120_000)]
    public async Task ADerivedInputIsWrittenToAFileBeforeTheChildStarts()
    {
        var ct = TestContext.Current.CancellationToken;
        var crop = new JsonObject { ["x"] = 20, ["y"] = 10, ["width"] = 100, ["height"] = 80 };
        string? master = null;
        var folder = await ProjectAsync("derived", m =>
        {
            master = m;
            return WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", m, WorkbenchFixtures.Edit(CropOperation.Id, crop), WorkbenchFixtures.Edit("add", Amount(1))));
        });
        var child = RealChild();
        var seen = new List<(string Input, bool Exists, int Width)>();
        var launcher = new FakeLauncher((launch, line, token) =>
        {
            StepWorkerProtocol.TryReadRequest(File.ReadAllText(launch.Arguments[2]), out var request, out _).ShouldBeTrue();
            var input = request.Inputs.Single();
            seen.Add((input, File.Exists(input), File.Exists(input) ? WorkbenchFixtures.Read(input).Width : 0));
            return child(launch, line, token);
        });

        var report = await new WorkbenchRunner(_catalog).RunAsync(folder, new WorkbenchRunOptions { Execution = Worker(launcher) }, ct);

        report.Succeeded.ShouldBeTrue();
        var (input, exists, width) = seen.Single();
        exists.ShouldBeTrue("the file is there when the child starts");
        width.ShouldBe(100, "it is the derived (cropped) image");
        input.ShouldNotBe(master);
        States(report).ShouldBe([StepState.Derived, StepState.Ran]);
        Directory.Exists(Path.GetDirectoryName(input)).ShouldBeFalse("the staging file goes with the step's work folder");
    }

    [Fact(Timeout = 120_000)]
    public async Task LimitsThatDidNotHoldAreSaidOncePerRunNotOncePerStep()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("notheld", m => WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", m,
            WorkbenchFixtures.Edit("add", Amount(1)), WorkbenchFixtures.Edit("add", Amount(2)))));
        var told = new Told();
        var launcher = new FakeLauncher(RealChild(["memory ceiling: not available (no systemd)"]));

        var report = await new WorkbenchRunner(_catalog).RunAsync(folder, new WorkbenchRunOptions { Execution = Worker(launcher), Progress = told }, ct);

        report.Succeeded.ShouldBeTrue();
        launcher.Launches.Count.ShouldBe(2);
        told.Reports.Where(static r => r.Kind == WorkbenchProgressKind.Line && r.Message!.Contains("not held to every limit", StringComparison.Ordinal)).Count().ShouldBe(1);
        told.Reports.Single(static r => r.Message?.Contains("not held", StringComparison.Ordinal) == true).Message.ShouldContain("memory ceiling: not available (no systemd)");
    }

    [Fact(Timeout = 120_000)]
    public async Task AStatusStartsNoWorker()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("status", m => WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", m, WorkbenchFixtures.Edit("add", Amount(1)))));
        var launcher = new FakeLauncher(RealChild());

        await new WorkbenchRunner(_catalog).StatusAsync(folder, new WorkbenchRunOptions { Execution = Worker(launcher) }, ct);

        launcher.Launches.ShouldBeEmpty();
    }

    private static StepState[] States(WorkbenchReport report) => [.. report.Images[0].Steps.Select(static step => step.State)];

    [Fact(Timeout = 120_000)]
    public async Task AWorkerProgramThatIsGoneWhenTheStepStartsIsARefusalNamingIt()
    {
        var folder = await ProjectAsync("gone", m => WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", m, WorkbenchFixtures.Edit("add", Amount(1)))));
        var launcher = new FakeLauncher((launch, _, _) => throw new StepWorkerStartException(launch.ProgramPath, new FileNotFoundException("no such file")));

        var report = await new WorkbenchRunner(_catalog).RunAsync(folder, new WorkbenchRunOptions { Execution = Worker(launcher) }, TestContext.Current.CancellationToken);

        var step = report.Images[0].Steps.Single();
        step.State.ShouldBe(StepState.Refused);
        step.Message.ShouldNotBeNull().ShouldContain("tianwen");
        step.Message.ShouldContain("could not be started");
    }

    [Fact(Timeout = 120_000)]
    public async Task AResultFollowedByABadExitSaysAResultWasReported()
    {
        var folder = await ProjectAsync("result-then-crash", m => WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", m, WorkbenchFixtures.Edit("add", Amount(1)))));
        var launcher = new FakeLauncher((_, line, _) =>
        {
            line(StepWorkerProtocol.Write(StepLine.OfResult([])));
            return Task.FromResult(new StepWorkerExit(3, [], []));
        });

        var report = await new WorkbenchRunner(_catalog).RunAsync(folder, new WorkbenchRunOptions { Execution = Worker(launcher) }, TestContext.Current.CancellationToken);

        var step = report.Images[0].Steps.Single();
        step.State.ShouldBe(StepState.Refused);
        step.Message.ShouldNotBeNull().ShouldContain("reported a result");
        step.Message.ShouldContain("exit code 3");
    }
}

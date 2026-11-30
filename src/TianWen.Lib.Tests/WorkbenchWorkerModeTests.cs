using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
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
    private Func<StepWorkerLaunch, Action<string>, CancellationToken, Task<StepWorkerExit>> RealChild(ImmutableArray<string> notHeld = default)
        => async (launch, line, ct) =>
        {
            var writer = new LineWriter(line);
            var code = await StepWorker.RunAsync(await File.ReadAllTextAsync(launch.Arguments[2], ct), _catalog, writer, launch.MemoryBudgetBytes, ct);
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

    [Fact(Timeout = 120_000)]
    public async Task AWorkerRunCommitsTheSameStoreEntriesAsAnInProcessRun()
    {
        var ct = TestContext.Current.CancellationToken;
        WorkbenchProject Project(string master) => WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master,
            WorkbenchFixtures.Edit("add", Amount(1)), WorkbenchFixtures.Edit("add", Amount(2))));
        var inProcess = await ProjectAsync("in-process", Project);
        var inWorker = await ProjectAsync("in-worker", Project);
        var runner = new WorkbenchRunner(_catalog);
        var launcher = new FakeLauncher(RealChild());

        var expected = await runner.RunAsync(inProcess, cancellationToken: ct);
        var report = await runner.RunAsync(inWorker, new WorkbenchRunOptions { Execution = Worker(launcher) }, ct);

        expected.Succeeded.ShouldBeTrue();
        report.Succeeded.ShouldBeTrue();
        report.Images[0].Steps.Select(static step => step.State).ShouldBe([StepState.Ran, StepState.Ran]);
        launcher.Launches.Count.ShouldBe(2, "one worker a step");
        StoreFiles(inWorker).ShouldBe(StoreFiles(inProcess));
        foreach (var file in StoreFiles(inWorker))
        {
            var (worked, direct) = (WorkbenchFixtures.Read(Path.Combine(inWorker, StepStore.FolderName, file)), WorkbenchFixtures.Read(Path.Combine(inProcess, StepStore.FolderName, file)));
            worked[0, 5, 7].ShouldBe(direct[0, 5, 7], 1e-6f);
        }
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
}

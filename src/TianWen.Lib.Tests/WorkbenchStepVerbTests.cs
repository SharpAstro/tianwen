using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using TianWen.Cli;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>A stored operation that reports a fraction, a phase and a Detailed line besides its Normal one, and notes the budget in scope.</summary>
internal sealed class ReportingOperation : Operation<AddSettings>
{
    public long? BudgetSeen { get; private set; }

    public override OperationDescription Description { get; } = new(
        "reporting", Version: 1, Title: "Reporting", Verb: "none", OperationOutputKind.Stored, ExtraInputs: [], Settings: [])
    {
        Summary = "Copies the image and tells how far it is.",
    };

    protected override JsonTypeInfo<AddSettings> SettingsInfo => WorkbenchTestJsonContext.Default.AddSettings;

    public override ImmutableArray<string> CommandLine(AddSettings settings, IReadOnlyList<string> inputs, string output) => [Description.Id, inputs[0], "-o", output];

    public override ValueTask<OperationOutcome> RunAsync(AddSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
        => RunAsync(settings, inputs, outputPath, say, progress: null, cancellationToken);

    public override ValueTask<OperationOutcome> RunAsync(AddSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        BudgetSeen = MemoryBudget.Current.StatedBytes;
        say?.Invoke("started");
        progress?.Report(0.5);
        (progress as IStepReports)?.Detail(new StepProgress("copying", "all", 1, 2, "plane"));
        (progress as IStepReports)?.Line(StepLogLevel.Detailed, "plane 1 copied");
        (progress as IStepReports)?.Line(StepLogLevel.Normal, "halfway");
        if (!inputs[0].TryRead(out var image, out var wcs, out var refusal))
        {
            return ValueTask.FromResult(OperationOutcome.BadInput(refusal));
        }

        OperationOutput.Write(image, outputPath, wcs);
        progress?.Report(1);
        return ValueTask.FromResult(OperationOutcome.Done);
    }
}

/// <summary>A stored operation that throws, as a bug in an engine does.</summary>
internal sealed class ThrowingOperation : Operation<AddSettings>
{
    public override OperationDescription Description { get; } = new(
        "throwing", Version: 1, Title: "Throwing", Verb: "none", OperationOutputKind.Stored, ExtraInputs: [], Settings: [])
    {
        Summary = "Throws.",
    };

    protected override JsonTypeInfo<AddSettings> SettingsInfo => WorkbenchTestJsonContext.Default.AddSettings;

    public override ImmutableArray<string> CommandLine(AddSettings settings, IReadOnlyList<string> inputs, string output) => [Description.Id];

    public override ValueTask<OperationOutcome> RunAsync(AddSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
        => throw new InvalidOperationException("the engine fell over");
}

/// <summary>
/// <c>tianwen workbench step</c> (the worker's verb) run in-process through its parser, on fake operations and a temp folder: the
/// lines it writes, the files it writes, its exit code. No process is started.
/// </summary>
[Collection("Imaging")]
public sealed class WorkbenchStepVerbTests : IDisposable
{
    private readonly TempFolders _folders = new();
    private readonly ReportingOperation _reporting = new();
    private readonly PlainOperation _plain = new();
    private readonly AddOperation _add = new("add");
    private readonly TogetherOperation _together = new();
    private readonly OperationCatalog _catalog;

    public WorkbenchStepVerbTests() => _catalog = new OperationCatalog([_plain, _add, _reporting, _together, new BreakOperation(), new ThrowingOperation(),
        new SplitOperation(), new SplitFramesOperation(), new SolveOperation(new FixedPlateSolver(new WCS(83.822083 / 15.0, -5.391111) { CRPix1 = 127.3125, CRPix2 = 95.6875, CD1_1 = -0.0005273, CD1_2 = 0.0000134, CD2_1 = 0.0000139, CD2_2 = 0.0005269 }))]);

    public void Dispose() => _folders.Dispose();

    private string Folder() => _folders.Create("step-").FullName;

    // The verb over the catalog, writing its lines to the returned writer instead of stdout.
    private async Task<(int Exit, List<StepLine> Lines, string Raw)> RunVerbAsync(StepRequest request, string folder, CancellationToken ct, params string[] more)
    {
        var requestFile = Path.Combine(folder, "request.json");
        await File.WriteAllTextAsync(requestFile, StepWorkerProtocol.Write(request), ct);
        return await RunVerbOnAsync(requestFile, ct, more);
    }

    private async Task<(int Exit, List<StepLine> Lines, string Raw)> RunVerbOnAsync(string requestFile, CancellationToken ct, params string[] more)
    {
        using var stdout = new StringWriter();
        var command = new WorkbenchSubCommand(Substitute.For<IConsoleHost>(), _catalog, new WorkbenchRunner(_catalog), stdout).Build();
        var exit = await command.Parse(["step", requestFile, .. more]).InvokeAsync(cancellationToken: ct);
        var raw = stdout.ToString();
        var lines = new List<StepLine>();
        foreach (var text in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            StepWorkerProtocol.TryRead(text, out var line).ShouldBeTrue($"every line the verb writes is a line of the protocol: {text}");
            lines.Add(line);
        }

        return (exit, lines, raw);
    }

    private static StepRequest Request(string operation, string input, string output, string settings = "")
        => new() { Operation = operation, Settings = settings, Inputs = [input], Outputs = [new StepRequestOutput { Path = output }] };

    [Fact(Timeout = 60_000)]
    public async Task AStepWritesItsFileAndEndsWithItsResultAndExitZero()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Folder();
        var input = WorkbenchFixtures.WriteMaster(folder, "in", WorkbenchFixtures.Master(seed: 1));
        var output = Path.Combine(folder, "out.fits");

        var (exit, lines, _) = await RunVerbAsync(Request("plain", input, output), folder, ct);

        exit.ShouldBe(0);
        lines.Count.ShouldBe(1);
        lines[0].Kind.ShouldBe(StepLineKind.Result);
        File.Exists(output).ShouldBeTrue();
        // The same routine as the runner's: the same pixels the operation writes in this process.
        var direct = Path.Combine(folder, "direct.fits");
        (await ((IOperation)_plain).RunAsync("{}", [OperationInput.FromFile(input)], direct, null, ct)).Succeeded.ShouldBeTrue();
        File.ReadAllBytes(output).ShouldBe(File.ReadAllBytes(direct));
    }

    [Fact(Timeout = 60_000)]
    public async Task AStepsLogLinesAndSettingsAreCarriedAndItsOperationSaysIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Folder();
        var input = WorkbenchFixtures.WriteMaster(folder, "in", WorkbenchFixtures.Master(seed: 1));
        var output = Path.Combine(folder, "out.fits");

        var (exit, lines, _) = await RunVerbAsync(Request("add", input, output, """{"amount":2}"""), folder, ct);

        exit.ShouldBe(0);
        lines.ShouldContain(line => line.Kind == StepLineKind.Log && line.Level == StepLogLevel.Normal && line.Text == "added 2");
        WorkbenchFixtures.Read(output)[0, 0, 0].ShouldBe(WorkbenchFixtures.Read(input)[0, 0, 0] + 2f, 1e-5f);
    }

    [Fact(Timeout = 60_000)]
    public async Task ProgressAndLogLinesAreWrittenAtTheRequestedLevel()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Folder();
        var input = WorkbenchFixtures.WriteMaster(folder, "in", WorkbenchFixtures.Master(seed: 1));

        var normal = await RunVerbAsync(Request("reporting", input, Path.Combine(folder, "n.fits")), folder, ct);
        normal.Exit.ShouldBe(0);
        normal.Lines.Where(static line => line.Kind == StepLineKind.Progress && line.Fraction is not null).Select(static line => line.Fraction).ShouldBe([0.5, 1.0]);
        normal.Lines.Single(static line => line.AsProgress is not null).AsProgress.ShouldBe(new StepProgress("copying", "all", 1, 2, "plane"));
        var logs = normal.Lines.Where(static line => line.Kind == StepLineKind.Log).Select(static line => line.Text).ToList();
        logs.ShouldBe(["started", "halfway"], "the Detailed line is left out at Normal");
        normal.Lines[^1].Kind.ShouldBe(StepLineKind.Result);

        var request = Request("reporting", input, Path.Combine(folder, "d.fits"));
        request.LogLevel = StepLogLevel.Detailed;
        var detailed = await RunVerbAsync(request, folder, ct);
        detailed.Lines.Where(static line => line.Kind == StepLineKind.Log).Select(static line => line.Text).ShouldBe(["started", "plane 1 copied", "halfway"]);
    }

    [Fact(Timeout = 60_000)]
    public async Task AMemoryBudgetOnTheCommandLineWinsOverTheRequestsAndIsInScopeForTheStep()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Folder();
        var input = WorkbenchFixtures.WriteMaster(folder, "in", WorkbenchFixtures.Master(seed: 1));

        var request = Request("reporting", input, Path.Combine(folder, "a.fits"));
        request.MemoryBudgetBytes = 1L << 30;
        (await RunVerbAsync(request, folder, ct)).Exit.ShouldBe(0);
        _reporting.BudgetSeen.ShouldBe(1L << 30);

        request.Outputs[0].Path = Path.Combine(folder, "b.fits");
        (await RunVerbAsync(request, folder, ct, "--memory-budget", "512MiB")).Exit.ShouldBe(0);
        _reporting.BudgetSeen.ShouldBe(512L << 20);

        request.MemoryBudgetBytes = null;
        request.Outputs[0].Path = Path.Combine(folder, "c.fits");
        (await RunVerbAsync(request, folder, ct)).Exit.ShouldBe(0);
        _reporting.BudgetSeen.ShouldBeNull("no stated budget: the step plans against the computer");
        MemoryBudget.Current.StatedBytes.ShouldBeNull("the scope ended with the step");
    }

    [Fact(Timeout = 60_000)]
    public async Task ABudgetThatIsNoSizeIsRefusedByTheParser()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Folder();
        var input = WorkbenchFixtures.WriteMaster(folder, "in", WorkbenchFixtures.Master(seed: 1));
        var (exit, lines, _) = await RunVerbAsync(Request("plain", input, Path.Combine(folder, "out.fits")), folder, ct, "--memory-budget", "lots");
        exit.ShouldNotBe(0);
        lines.ShouldBeEmpty("the step did not start");
    }

    [Fact(Timeout = 60_000)]
    public async Task ARefusingOperationEndsWithItsWordsAndExitOneAndLeavesNoFileThatCounts()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Folder();
        var input = WorkbenchFixtures.WriteMaster(folder, "in", WorkbenchFixtures.Master(seed: 1));

        var (exit, lines, _) = await RunVerbAsync(Request("break", input, Path.Combine(folder, "out.fits")), folder, ct);

        exit.ShouldBe(StepWorker.ExitRefused);
        lines[^1].Kind.ShouldBe(StepLineKind.Refusal);
        lines[^1].Failure.ShouldBe(OperationFailure.Failed);
        lines[^1].Text.ShouldBe(BreakOperation.WhyItFails);
        lines.Count(static line => line.Kind is StepLineKind.Result or StepLineKind.Refusal).ShouldBe(1, "one closing line");
    }

    [Fact(Timeout = 60_000)]
    public async Task AnInputThatWillNotReadIsARefusalWithItsFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Folder();
        var (exit, lines, _) = await RunVerbAsync(Request("plain", Path.Combine(folder, "missing.fits"), Path.Combine(folder, "out.fits")), folder, ct);
        exit.ShouldBe(StepWorker.ExitRefused);
        lines[^1].Kind.ShouldBe(StepLineKind.Refusal);
        lines[^1].Failure.ShouldBe(OperationFailure.Input);
        lines[^1].Text.ShouldContain("missing.fits");
    }

    [Fact(Timeout = 60_000)]
    public async Task AnExceptionBecomesARefusalLineWithItsMessage()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Folder();
        var input = WorkbenchFixtures.WriteMaster(folder, "in", WorkbenchFixtures.Master(seed: 1));
        var (exit, lines, _) = await RunVerbAsync(Request("throwing", input, Path.Combine(folder, "out.fits")), folder, ct);
        exit.ShouldBe(StepWorker.ExitBroken);
        lines[^1].Kind.ShouldBe(StepLineKind.Refusal);
        lines[^1].Text.ShouldBe("the engine fell over");
    }

    [Fact(Timeout = 60_000)]
    public async Task AnUnknownOperationSettingsItDoesNotHaveAndAnUnreadableRequestAreRefusals()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Folder();
        var input = WorkbenchFixtures.WriteMaster(folder, "in", WorkbenchFixtures.Master(seed: 1));
        var output = Path.Combine(folder, "out.fits");

        var unknown = await RunVerbAsync(Request("nothing", input, output), folder, ct);
        unknown.Exit.ShouldBe(StepWorker.ExitBroken);
        unknown.Lines[^1].Text.ShouldContain("nothing");

        var badSettings = await RunVerbAsync(Request("add", input, output, """{"nope":1}"""), folder, ct);
        badSettings.Exit.ShouldBe(StepWorker.ExitRefused);
        badSettings.Lines[^1].Kind.ShouldBe(StepLineKind.Refusal);
        badSettings.Lines[^1].Text.ShouldContain("nope");
        File.Exists(output).ShouldBeFalse();

        var garbage = Path.Combine(folder, "garbage.json");
        await File.WriteAllTextAsync(garbage, "{ not json", ct);
        var unreadable = await RunVerbOnAsync(garbage, ct);
        unreadable.Exit.ShouldBe(StepWorker.ExitBroken);
        unreadable.Lines.Single().Kind.ShouldBe(StepLineKind.Refusal);

        var absent = await RunVerbOnAsync(Path.Combine(folder, "absent.json"), ct);
        absent.Exit.ShouldBe(StepWorker.ExitBroken);
        absent.Lines.Single().Text.ShouldContain("absent.json");
    }

    [Fact(Timeout = 60_000)]
    public async Task AJointStepWritesEachMembersResultAndItsExtraToTheRequestsPlaces()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Folder();
        var one = WorkbenchFixtures.WriteMaster(folder, "one", WorkbenchFixtures.Master(seed: 1));
        var two = WorkbenchFixtures.WriteMaster(folder, "two", WorkbenchFixtures.Master(seed: 2));
        var request = new StepRequest
        {
            Operation = "together",
            Inputs = [one, two],
            Outputs =
            [
                new StepRequestOutput { Path = Path.Combine(folder, "one-out.fits"), Extra = new() { [TogetherOperation.Twin] = Path.Combine(folder, "one-twin.fits") } },
                new StepRequestOutput { Path = Path.Combine(folder, "two-out.fits"), Extra = new() { [TogetherOperation.Twin] = Path.Combine(folder, "two-twin.fits") } },
            ],
        };

        var (exit, lines, _) = await RunVerbAsync(request, folder, ct);

        exit.ShouldBe(0, lines[^1].Text);
        lines[^1].Kind.ShouldBe(StepLineKind.Result);
        foreach (var name in new[] { "one-out", "two-out", "one-twin", "two-twin" })
        {
            File.Exists(Path.Combine(folder, name + ".fits")).ShouldBeTrue(name);
        }
        _together.Runs.ShouldBe(1);
    }

    [Fact(Timeout = 60_000)]
    public async Task AJointStepWhoseMemberCannotBeWrittenIsARefusal()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Folder();
        var input = WorkbenchFixtures.WriteMaster(folder, "in", WorkbenchFixtures.Master(seed: 1));
        var request = new StepRequest { Operation = "together", Inputs = [input], Outputs = [new StepRequestOutput { Path = Path.Combine(folder, "out.fits") }] };
        // One member and one place: written.
        (await RunVerbAsync(request, folder, ct)).Exit.ShouldBe(0);

        // The second member's place lies in a folder that is not there: whatever way the write fails, it is a refusal line and a non-zero exit.
        var two = WorkbenchFixtures.WriteMaster(folder, "two", WorkbenchFixtures.Master(seed: 2));
        request.Inputs = [input, two];
        request.Outputs = [new StepRequestOutput { Path = Path.Combine(folder, "a.fits") }, new StepRequestOutput { Path = Path.Combine(folder, "gone", "b.fits") }];
        var lost = await RunVerbAsync(request, folder, ct);
        lost.Exit.ShouldNotBe(0);
        lost.Lines[^1].Kind.ShouldBe(StepLineKind.Refusal);
    }

    [Fact(Timeout = 60_000)]
    public async Task AFindingStepWritesItsFindingToTheRequestsPlace()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Folder();
        var input = WorkbenchFixtures.WriteMaster(folder, "in", WorkbenchFixtures.Master(seed: 1));
        var output = Path.Combine(folder, "solution.fits");

        var (exit, lines, _) = await RunVerbAsync(Request(SolveOperation.Id, input, output), folder, ct);

        exit.ShouldBe(0, lines[^1].Text);
        lines[^1].Kind.ShouldBe(StepLineKind.Result);
        PlateSolutionFile.Read(output).ShouldNotBeNull("the finding, and not an image, is the file");
    }

    [Fact(Timeout = 60_000)]
    public async Task AStepWithSeveralResultsWritesTheExtraWhereTheRequestPutsItAndLeavesOutOneItHasNoPlaceFor()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Folder();
        var input = WorkbenchFixtures.WriteMaster(folder, "in", WorkbenchFixtures.Master(seed: 1));
        var request = Request("split", input, Path.Combine(folder, "main.fits"), """{"amount":2}""");
        var half = Path.Combine(folder, "half.fits");
        request.Outputs[0].Extra[SplitOperation.Half] = half;

        var placed = await RunVerbAsync(request, folder, ct);

        placed.Exit.ShouldBe(0, placed.Lines[^1].Text);
        WorkbenchFixtures.Read(half)[0, 40, 50].ShouldBe(WorkbenchFixtures.Read(input)[0, 40, 50] * 0.5f, 1e-5f);

        var left = Request("split", input, Path.Combine(folder, "main2.fits"), """{"amount":2}""");
        var without = await RunVerbAsync(left, folder, ct);

        without.Exit.ShouldBe(0, without.Lines[^1].Text);
        File.Exists(Path.Combine(folder, "main2.fits")).ShouldBeTrue();
        Directory.GetFiles(folder, "*half*").ShouldBe([half], "an extra with no place is not written");
    }

    [Fact(Timeout = 60_000)]
    public async Task ARunNamedStepCarriesItsNamedResultsAndCompanionsOnTheResultLine()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Folder();
        var frames = Path.Combine(folder, "night");
        Directory.CreateDirectory(frames);
        File.WriteAllBytes(Path.Combine(frames, "a.fits"), Enumerable.Repeat((byte)1, 2880).ToArray());
        File.WriteAllBytes(Path.Combine(frames, "b.fits"), Enumerable.Repeat((byte)2, 2880).ToArray());
        var into = Path.Combine(folder, "into");
        Directory.CreateDirectory(into);

        var (exit, lines, _) = await RunVerbAsync(Request("split-frames", frames, into), folder, ct);

        exit.ShouldBe(0, lines[^1].Text);
        var result = lines[^1];
        result.Kind.ShouldBe(StepLineKind.Result);
        result.Results.Select(static named => named.Name).ShouldBe(["a", "b"]);
        foreach (var named in result.Results)
        {
            File.Exists(named.File).ShouldBeTrue(named.Name);
            named.Companions.Length.ShouldBe(1);
            File.Exists(named.Companions[0]).ShouldBeTrue(named.Name + " companion");
        }
    }
}

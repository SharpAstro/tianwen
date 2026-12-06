using System;
using System.Collections.Concurrent;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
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

    // A night: ten lights of one target under one sky, in a folder of their own.
    private string Night()
    {
        var frames = Path.Combine(_folders.Create("night-").FullName, "2026-12-21");
        var lights = Path.Combine(frames, "LIGHT");
        Directory.CreateDirectory(lights);
        StackingCloudEmptiedGroupTest.WriteFrames(lights, FrameType.Light, skyBackground: 100.0);
        return frames;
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
    public async Task AStackAfterAGradeTakesItsVerdictsAndJudgesNoLightAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = Night();
        var project = _folders.Create("graded-stack-").FullName;
        await WorkbenchProjectFile.WriteAsync(project, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("night", frames, WorkbenchFixtures.Edit(GradeOperation.Id), WorkbenchFixtures.Edit(StackOperation.Id))), ct);
        var lines = new ConcurrentQueue<string>();
        var log = new PipelineLog(output, lines);
        var runner = new WorkbenchRunner(new OperationCatalog([new GradeOperation(log), new StackOperation(log)]));

        var run = await runner.RunAsync(project, new WorkbenchRunOptions { Say = output.WriteLine }, ct);

        run.Succeeded.ShouldBeTrue(Said(run));
        run.Images.Single().Steps.Select(static s => s.State).ShouldBe([StepState.Ran, StepState.Ran], Said(run));
        lines.ShouldContain(line => line.Contains("left out by the grading that went before"), "the stack took the grade's verdicts");
        lines.ShouldNotContain(line => line.Contains("[quality] sigma="), "the stack drew no gate of its own");
    }
}

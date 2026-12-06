using System;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using TianWen.Cli;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What the <c>workbench</c> verbs remember for the Home screen (#2581): <c>new</c>, <c>apply</c> and <c>run</c> each record the project
/// they made or ran, a <c>run</c> keeps the workflow an earlier verb recorded, and a refused <c>run</c> of a folder that is no project
/// records nothing. The verb is built with a fake <see cref="TianWen.Lib.Devices.IExternal"/> and a fake clock.
/// </summary>
[Collection("Imaging")]
public sealed class WorkbenchCliRecordingTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private string Capture()
    {
        var folder = Path.Combine(_folders.Create("capture-").FullName, "night-1");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "a.fits"), new byte[2880]);
        return folder;
    }

    private (Command Command, FakeExternal External, System.Collections.Generic.List<string> Said) Verb()
    {
        var catalog = new OperationCatalog([new FakeCalibrateOperation(), new FakeGradeOperation(), new FakeStackOperation()]);
        var said = new System.Collections.Generic.List<string>();
        var host = Substitute.For<IConsoleHost>();
        host.When(h => h.WriteScrollable(Arg.Any<string>(), Arg.Any<bool>())).Do(call => said.Add(call.Arg<string>()));
        host.When(h => h.WriteError(Arg.Any<string>())).Do(call => said.Add("error: " + call.Arg<string>()));
        var external = new FakeExternal(output, _folders.Create("recording-appdata-"));
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 11, 20, 21, 0, 0, TimeSpan.Zero));
        return (new WorkbenchSubCommand(host, catalog, new WorkbenchRunner(catalog), external: external, time: clock).Build(), external, said);
    }

    [Fact(Timeout = 60_000)]
    public async Task NewRecordsTheProjectItMadeWithItsTargetAndTheTimeOfTheFakeClock()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = Capture();
        var (verb, external, said) = Verb();

        (await verb.Parse(["new", frames]).InvokeAsync(cancellationToken: ct)).ShouldBe(0, string.Join(Environment.NewLine, said));

        var kept = (await WorkbenchRecentProjects.LoadAsync(external, ct)).ShouldHaveSingleItem();
        kept.Folder.ShouldBe(WorkbenchRecentProjects.Normalise(WorkbenchProjects.WorkdirOf(frames)));
        kept.Target.ShouldBe("night-1");
        kept.LastOpened.ShouldBe(new DateTimeOffset(2026, 11, 20, 21, 0, 0, TimeSpan.Zero));
        // The entry's workflow is the one the project made by new holds, read back from its own file.
        var made = await WorkbenchProjectFile.ReadAsync(WorkbenchProjects.WorkdirOf(frames), ct);
        kept.Workflow.ShouldBe(made.Project.ShouldNotBeNull().Workflow ?? string.Empty);
        said.ShouldContain(line => line.StartsWith("[workbench] made ", StringComparison.Ordinal), "the output names the folder after a space");
    }

    [Fact(Timeout = 60_000)]
    public async Task ApplyRecordsItsWorkflowAndALaterRunKeepsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = Capture();
        var (verb, external, said) = Verb();

        (await verb.Parse(["apply", frames, BuiltInWorkflows.Empty]).InvokeAsync(cancellationToken: ct)).ShouldBe(0, string.Join(Environment.NewLine, said));
        var applied = (await WorkbenchRecentProjects.LoadAsync(external, ct)).ShouldHaveSingleItem();
        applied.Workflow.ShouldBe(BuiltInWorkflows.Empty);

        var workdir = WorkbenchProjects.WorkdirOf(frames);
        await verb.Parse(["run", workdir]).InvokeAsync(cancellationToken: ct);
        var afterRun = (await WorkbenchRecentProjects.LoadAsync(external, ct)).ShouldHaveSingleItem();
        afterRun.Workflow.ShouldBe(BuiltInWorkflows.Empty, "a run keeps the workflow the project holds");
    }

    [Fact(Timeout = 60_000)]
    public async Task ARunOfAFolderThatIsNoProjectRecordsNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var notAProject = _folders.Create("not-a-project-").FullName;
        var (verb, external, _) = Verb();

        (await verb.Parse(["run", notAProject]).InvokeAsync(cancellationToken: ct)).ShouldNotBe(0);

        (await WorkbenchRecentProjects.LoadAsync(external, ct)).ShouldBeEmpty();
    }
}

using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The Home screen's list of projects (#2581): kept in AppData's <c>Workbench/recent-projects.json</c>, newest first, capped,
/// written so two writers keep each other's entries, and never trusted over the project itself.
/// </summary>
public class WorkbenchRecentProjectsTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private FakeExternal MakeExternal() => new(output, _folders.Create("tianwen-recent-"));

    private static readonly DateTimeOffset T0 = new(2026, 11, 20, 20, 0, 0, TimeSpan.Zero);

    private RecentProject Entry(string name, int minutes)
        => new() { Folder = Path.Combine(_folders.Create("proj-").FullName, name), Target = name, Workflow = "quick-look", LastOpened = T0.AddMinutes(minutes) };

    [Fact(Timeout = 60_000)]
    public async Task NothingKeptLoadsAsEmpty()
    {
        var ct = TestContext.Current.CancellationToken;

        var loaded = await WorkbenchRecentProjects.LoadAsync(MakeExternal(), ct);

        loaded.IsDefault.ShouldBeFalse();
        loaded.ShouldBeEmpty();
    }

    [Fact(Timeout = 60_000)]
    public void TheListLivesUnderWorkbenchInAppData()
    {
        var external = MakeExternal();

        WorkbenchRecentProjects.PathFor(external).ShouldBe(Path.Combine(external.AppDataFolder.FullName, "Workbench", "recent-projects.json"));
    }

    [Fact(Timeout = 60_000)]
    public async Task TwoWritersInterleavedKeepBothEntries()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = MakeExternal();
        var a = Entry("a", 1);
        var b = Entry("b", 2);

        await Task.WhenAll(
            Task.Run(() => WorkbenchRecentProjects.RecordAsync(external, a, ct), ct),
            Task.Run(() => WorkbenchRecentProjects.RecordAsync(external, b, ct), ct));

        var loaded = await WorkbenchRecentProjects.LoadAsync(external, ct);
        loaded.Select(static each => each.Target).ShouldBe(["b", "a"]);
    }

    [Fact(Timeout = 60_000)]
    public async Task TheCapDropsTheOldest()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = MakeExternal();

        for (var i = 0; i < WorkbenchRecentProjects.Cap + 5; i++)
        {
            await WorkbenchRecentProjects.RecordAsync(external, Entry($"p{i}", i), ct);
        }

        var loaded = await WorkbenchRecentProjects.LoadAsync(external, ct);
        loaded.Length.ShouldBe(WorkbenchRecentProjects.Cap);
        loaded[0].Target.ShouldBe($"p{WorkbenchRecentProjects.Cap + 4}");
        loaded.Any(static each => each.Target is "p0" or "p4").ShouldBeFalse();
        loaded.Any(static each => each.Target == "p5").ShouldBeTrue();
    }

    [Fact(Timeout = 60_000)]
    public async Task RecordingAnExistingFolderMovesItToTheTopWithoutADuplicate()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = MakeExternal();
        var first = Entry("first", 1);
        await WorkbenchRecentProjects.RecordAsync(external, first, ct);
        await WorkbenchRecentProjects.RecordAsync(external, Entry("second", 2), ct);

        // The same folder, spelled with a trailing separator and a newer time.
        await WorkbenchRecentProjects.RecordAsync(external, first with { Folder = first.Folder + Path.DirectorySeparatorChar, LastOpened = T0.AddMinutes(9) }, ct);

        var loaded = await WorkbenchRecentProjects.LoadAsync(external, ct);
        loaded.Select(static each => each.Target).ShouldBe(["first", "second"]);
    }

    [Fact(Timeout = 60_000)]
    public async Task ForgetRemovesTheEntryAndLeavesTheFolder()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = MakeExternal();
        var entry = Entry("gone", 1);
        Directory.CreateDirectory(entry.Folder);
        var marker = Path.Combine(entry.Folder, "project.json");
        await File.WriteAllTextAsync(marker, "{}", ct);
        await WorkbenchRecentProjects.RecordAsync(external, entry, ct);

        var after = await WorkbenchRecentProjects.ForgetAsync(external, entry.Folder, ct);

        after.ShouldBeEmpty();
        (await WorkbenchRecentProjects.LoadAsync(external, ct)).ShouldBeEmpty();
        File.Exists(marker).ShouldBeTrue();
    }

    [Fact(Timeout = 60_000)]
    public async Task AMissingFolderIsReportedMissingByTheRefresh()
    {
        var ct = TestContext.Current.CancellationToken;
        var entry = Entry("lost", 1);
        var runner = new WorkbenchRunner(new OperationCatalog([]));

        var refreshed = await WorkbenchRecentProjects.RefreshAsync(entry, runner, ct);

        refreshed.State.ShouldBe(RecentProjectState.Missing);
        refreshed.Words.ShouldBe("Folder not found");
    }

    [Fact]
    public void TheWordsComeFromTheStepsTheReportHolds()
    {
        static StepReport Step(int i, StepState state, string? message = null) => new(i, "stack", state, "k", null, [], message, false);
        static WorkbenchReport Report(params StepReport[] steps) => new([new ImageReport("10P", "f", "k", [.. steps], null, false)], null);
        var entry = new RecentProject { Folder = "x" };

        WorkbenchRecentProjects.Describe(entry, Report(Step(0, StepState.Kept), Step(1, StepState.WillRun))).Words.ShouldBe("1 of 2 steps up to date");
        WorkbenchRecentProjects.Describe(entry, Report(Step(0, StepState.WillRun))).Words.ShouldBe("0 of 1 step up to date");
        WorkbenchRecentProjects.Describe(entry, Report(Step(0, StepState.Kept), Step(1, StepState.Off))).State.ShouldBe(RecentProjectState.Finished);
        var failed = WorkbenchRecentProjects.Describe(entry, Report(Step(0, StepState.Refused, "no darks")));
        failed.State.ShouldBe(RecentProjectState.Failed);
        failed.Words.ShouldBe("stack failed: no darks");
    }
}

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

    // A kept result on disk, shaped so its picture says which file it was made from: a wide one or a tall one.
    private string KeptResult(string name, int width, int height)
    {
        var pixels = new float[height, width];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                pixels[y, x] = 100f + ((x * 7 + y * 13) % 900);
            }
        }

        var meta = new TianWen.Lib.Imaging.ImageMeta
        {
            ExposureStartTime = T0,
            ExposureDuration = TimeSpan.FromSeconds(60),
            FrameType = TianWen.Lib.Imaging.FrameType.Light,
            PixelSizeX = 3.76f,
            PixelSizeY = 3.76f,
            BinX = 1,
            BinY = 1,
            SensorType = TianWen.Lib.Imaging.SensorType.Monochrome,
            ObjectName = name,
        };
        var path = Path.Combine(_folders.Create("store-").FullName, name + ".fits");
        new TianWen.Lib.Imaging.Image([pixels], TianWen.Lib.Imaging.BitDepth.Int16, maxValue: 1000f, minValue: 0f, pedestal: 0f, imageMeta: meta).WriteToFitsFile(path);
        return path;
    }

    [Fact(Timeout = 60_000)]
    public async Task TheCardsPictureIsTheLastKeptResultOfTheLastImageAndPassesOverWhatCannotBeDrawn()
    {
        var ct = TestContext.Current.CancellationToken;
        // The first image's result is wide, the second image's stack is tall: the picture is the tall one (the last image's last result).
        var older = KeptResult("older", 64, 32);
        var last = KeptResult("last", 32, 64);
        // A finding (a file that is no image) and a step that is not up to date come after it, and are passed over.
        var finding = Path.Combine(_folders.Create("finding-").FullName, "solve.json");
        await File.WriteAllTextAsync(finding, "{\"not\":\"an image\"}", ct);
        var notYet = KeptResult("not-yet", 64, 64);
        static StepReport Step(int i, StepState state, string? output) => new(i, "stack", state, "k", output, [], null, false);
        var report = new WorkbenchReport(
        [
            new ImageReport("first", "f1", "k1", [Step(0, StepState.Kept, older)], null, false),
            new ImageReport("second", "f2", "k2", [Step(0, StepState.Kept, last), Step(1, StepState.Ran, finding), Step(2, StepState.WillRun, notYet)], null, false),
        ], null);

        var picture = await WorkbenchRecentProjects.LastResultAsync(report, null, ct);

        var made = picture.ShouldNotBeNull();
        made.Height.ShouldBeGreaterThan(made.Width);
        made.Rgba.Length.ShouldBe(made.Width * made.Height * 4);

        // With the last image's result unreadable too, the older image's (wide) result is the picture.
        await File.WriteAllTextAsync(last, "not a fits file", ct);
        var fallback = (await WorkbenchRecentProjects.LastResultAsync(report, null, ct)).ShouldNotBeNull();
        fallback.Width.ShouldBeGreaterThan(fallback.Height);

        // Nothing that can be drawn: no picture, and no exception.
        File.Delete(older);
        (await WorkbenchRecentProjects.LastResultAsync(report, null, ct)).ShouldBeNull();
    }

    [Fact(Timeout = 60_000)]
    public async Task AStacksMasterInTheStoreIsTheCardsPictureThoughTheStepHasNoOutputOfItsOwn()
    {
        // A stack's masters are named by its run: the step has no output, its results are in the project's store. The card showed
        // "no preview" for a project whose stack had run.
        var ct = TestContext.Current.CancellationToken;
        var project = _folders.Create("stacked-").FullName;
        const string Key = "stack-key";
        var store = await StepStore.OpenAsync(Path.Combine(project, StepStore.FolderName), ct);
        var master = await store.AdoptAsync(StepKey.OfResult(Key, "night"), KeptResult("night", 32, 64), [], "stack", ct);

        var finding = Path.Combine(_folders.Create("finding-").FullName, "grades.json");
        await File.WriteAllTextAsync(finding, "{}", ct);
        var report = new WorkbenchReport(
        [
            new ImageReport("night-stack", "f", "k", [
                new StepReport(0, "grade", StepState.Kept, "g", finding, [], null, false),
                new StepReport(1, "stack", StepState.Kept, Key, null, [], null, false) { Results = ["night"] }], null, false),
        ], null);

        var picture = (await WorkbenchRecentProjects.LastResultAsync(report, project, ct)).ShouldNotBeNull("the master in the store is drawn");
        picture.Height.ShouldBeGreaterThan(picture.Width);
        File.Exists(master).ShouldBeTrue();
        (await WorkbenchRecentProjects.LastResultAsync(report, null, ct)).ShouldBeNull("with no project folder there is no store to look in");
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

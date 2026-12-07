using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using Shouldly;
using TianWen.Lib.Imaging.Workbench;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Opening a project says so (TIA2576): from the moment a project is chosen until the runner's answer is on screen, the screen
/// names it, lists the steps <c>project.json</c> holds without a state, draws the fingerprint read's progress, and never draws
/// the no-project state. The progress comes from <see cref="FrameDigestIndex"/> itself.
/// </summary>
[Collection("Viewer")]
public sealed class WorkbenchOpeningTests : IDisposable
{
    private const string NoProject = "No project is open";

    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static OperationCatalog Catalog() => new([new AddOperation("add"), new CountFramesOperation()]);

    private async Task<string> ProjectAsync(CancellationToken ct, int steps = 3)
    {
        var folder = _folders.Create("opening-a-project-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        var edits = Enumerable.Range(0, steps).Select(static i => WorkbenchFixtures.Edit("add", new() { ["amount"] = i + 1f })).ToArray();
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master, edits)), ct);
        return folder;
    }

    [Fact(Timeout = 120_000)]
    public async Task TheDigestReadReportsEveryFrameFromNoneToAll()
    {
        var ct = TestContext.Current.CancellationToken;
        var project = _folders.Create("digest-progress-").FullName;
        var frames = _folders.Create("frames-").FullName;
        for (var i = 0; i < 3; i++)
        {
            var path = Path.Combine(frames, $"f{i}.fits");
            File.WriteAllBytes(path, [.. Enumerable.Repeat((byte)(i + 1), 2880)]);
        }

        var index = await FrameDigestIndex.OpenAsync(Path.Combine(project, StepStore.FolderName), ct);
        var seen = new List<FrameDigestProgress>();

        index.KeyOf(frames, verify: false, out _, new SynchronousProgress<FrameDigestProgress>(seen.Add), ct);

        seen.Select(static p => (p.Done, p.Total)).ShouldBe([(0, 3), (1, 3), (2, 3), (3, 3)]);
        seen.ShouldAllBe(p => p.Folder == frames);
        var timings = index.LastTimings.ShouldNotBeNull("the read says where its time went");
        (timings.Frames, timings.Digested, timings.FromIndex).ShouldBe((3, 3, 0));
    }

    [Fact(Timeout = 120_000)]
    public async Task TheScreenNamesTheProjectAndListsItsStepsUnmarkedBeforeTheAnswer()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync(ct, steps: 3);
        var read = await WorkbenchProjectFile.ReadAsync(folder, ct);
        var project = read.Project.ShouldNotBeNull();
        await using var e2e = WorkbenchE2E.Start(1f, new WorkbenchRunner(Catalog()), Catalog(), 1600, 1000);
        var name = Path.GetFileName(folder);

        // The owner has chosen the project; the runner has not answered. Only the project file is read so far.
        e2e.State.BeginOpening(new WorkbenchOpening(1, folder, name, project, null));
        e2e.Frame();

        var screen = e2e.ScreenText();
        screen.ShouldNotContain(NoProject);
        screen.ShouldContain($"Opening {name}: working out where each step stands");
        // No answer is on show, so the rows are the tree's (TreeStep), not the current image's (Step).
        e2e.Regions().Count(static r => r.Result is HitResult.ButtonHit hit && hit.Action.StartsWith("TreeStep:", StringComparison.Ordinal))
            .ShouldBe(3, "the steps of project.json are listed at once");
        // The legend under the tree is a key and says "not run yet" always; no step row or result does before the answer.
        e2e.Texts().Where(static t => t.Text.Contains("not run yet", StringComparison.OrdinalIgnoreCase) && !t.Text.StartsWith('✓'))
            .ShouldBeEmpty("no step is called not run yet before the answer");
        e2e.Texts().Count(static t => t.Text == "·").ShouldBeGreaterThanOrEqualTo(3, "each step wears the not-yet-known mark, not 'not run yet'");

        var offer = e2e.Actions.RunToHereOffer();
        offer.CanRun.ShouldBeFalse();
        var label = offer.Label.ShouldNotBeNull();
        label.ShouldContain("Cannot run yet");
        label.ShouldContain("Opening " + name);
    }

    [Fact(Timeout = 120_000)]
    public async Task TheProgressAdvancesAsTheFingerprintReadReportsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync(ct);
        var project = (await WorkbenchProjectFile.ReadAsync(folder, ct)).Project.ShouldNotBeNull();
        await using var e2e = WorkbenchE2E.Start(1f, new WorkbenchRunner(Catalog()), Catalog(), 1600, 1000);
        var name = Path.GetFileName(folder);
        e2e.State.BeginOpening(new WorkbenchOpening(1, folder, name, project, null));

        e2e.State.UpdateOpening(1, o => o with { Digest = new FrameDigestProgress(folder, 212, 540) });
        e2e.Frame();
        e2e.ScreenText().ShouldContain($"Opening {name}: reading the frames' fingerprints, 212 of 540");

        e2e.State.UpdateOpening(1, o => o with { Digest = new FrameDigestProgress(folder, 300, 540) });
        e2e.Frame();
        var later = e2e.ScreenText();
        later.ShouldContain("300 of 540");
        later.ShouldNotContain("212 of 540");
        later.ShouldNotContain(NoProject);
        e2e.State.Opening.ShouldNotBeNull().Fraction.ShouldNotBeNull().ShouldBe(300f / 540f, 0.001f);
    }

    [Fact(Timeout = 120_000)]
    public async Task BetweenChoosingAndTheAnswerNoFrameShowsNoProjectIsOpen()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync(ct);
        await using var e2e = WorkbenchE2E.Start(1f, new WorkbenchRunner(Catalog()), Catalog(), 1600, 1000);

        e2e.Host.OpenProject(folder);

        e2e.State.Opening.ShouldNotBeNull("choosing a project starts its opening on the spot");
        await e2e.PumpUntilAsync(() =>
        {
            e2e.ScreenText().ShouldNotContain(NoProject);
            return e2e.State.View is not null && !e2e.State.IsReading;
        }, "the project's status", ct);

        e2e.State.Opening.ShouldBeNull("the answer ends the opening");
        e2e.ScreenText().ShouldNotContain(NoProject);
    }

    [Fact(Timeout = 120_000)]
    public async Task AFailedReadShowsItsRefusalWithTheProjectsName()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("a-broken-project-").FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, WorkbenchProjectFile.FileName), "{ this is not json", ct);
        await using var e2e = WorkbenchE2E.Start(1f, new WorkbenchRunner(Catalog()), Catalog(), 1600, 1000);
        var name = Path.GetFileName(folder);

        e2e.Host.OpenProject(folder);
        await e2e.PumpUntilAsync(() => e2e.State.View is not null && !e2e.State.IsReading, "the refusal", ct);

        e2e.State.View.ShouldNotBeNull().Refusal.ShouldNotBeNull().ShouldContain(name);
        e2e.State.View.Refusal.ShouldContain("could not be opened");
        e2e.State.Opening.ShouldBeNull("a refused read is no longer an opening");
        e2e.ScreenText().ShouldContain(name);
    }

    [Fact]
    public void ANewerReadOwnsTheOpeningAndAnOlderOnesWordsAreDropped()
    {
        var state = new WorkbenchState();
        state.BeginOpening(new WorkbenchOpening(1, "C:\\a", "a", null, null));
        state.BeginOpening(new WorkbenchOpening(2, "C:\\b", "b", null, null));

        state.UpdateOpening(1, o => o with { Digest = new FrameDigestProgress("C:\\a", 5, 9) });
        state.EndOpening(1);

        var now = state.Opening.ShouldNotBeNull();
        now.Name.ShouldBe("b");
        now.Digest.ShouldBeNull("a superseded read's progress is not drawn");

        state.EndOpening(2);
        state.Opening.ShouldBeNull();
    }

    [Fact]
    public void AWorkdirTakesItsParentsName()
    {
        var project = Path.Combine(Path.GetTempPath(), "10p_tempel");
        WorkbenchOpening.NameOf(project).ShouldBe("10p_tempel");
        WorkbenchOpening.NameOf(Path.Combine(project, "workdir")).ShouldBe("10p_tempel");
    }
}

/// <summary>
/// The opening state and the opened project, drawn at the narrow and the wide size in every palette. The PNGs are written only when
/// <c>PILOT_TEST_CAPTURE</c> names a folder (outside the repo); the checks are that the opening never says no project is open and
/// that the project's name and its progress are on the screen.
/// </summary>
[Collection(ThemeCollection.Name)]
public sealed class WorkbenchOpeningCaptureTests : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    public static TheoryData<uint, uint, UiThemeState> Cases => new()
    {
        { 1280, 800, UiThemeState.Light }, { 1280, 800, UiThemeState.Dark }, { 1280, 800, UiThemeState.Night },
        { 2000, 1100, UiThemeState.Light }, { 2000, 1100, UiThemeState.Dark }, { 2000, 1100, UiThemeState.Night },
    };

    [Theory(Timeout = 120_000)]
    [MemberData(nameof(Cases))]
    public async Task TheOpeningAndTheOpenedProjectAreDrawn(uint width, uint height, UiThemeState theme)
    {
        var ct = TestContext.Current.CancellationToken;
        var catalog = new OperationCatalog([new AddOperation("add", title: "Add pedestal"), new AddOperation("add-sky", title: "Add a sky offset")]);
        var folder = _folders.Create("10p_tempel-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master,
            WorkbenchFixtures.Edit("add", new() { ["amount"] = 2f }), WorkbenchFixtures.Edit("add-sky", new() { ["amount"] = 3f }),
            WorkbenchFixtures.Edit("add", new() { ["amount"] = 5f }))), ct);
        var project = (await WorkbenchProjectFile.ReadAsync(folder, ct)).Project.ShouldNotBeNull();
        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            await using var e2e = WorkbenchE2E.Start(1f, new WorkbenchRunner(catalog), catalog, width, height);
            var name = Path.GetFileName(folder);
            e2e.State.BeginOpening(new WorkbenchOpening(1, folder, name, project, null));
            e2e.State.UpdateOpening(1, o => o with { Digest = new FrameDigestProgress(folder, 212, 540) });
            e2e.Frame();
            e2e.ScreenText().ShouldNotContain("No project is open");
            e2e.ScreenText().ShouldContain("212 of 540");
            Keep(e2e, $"workbench-opening-{width}x{height}-{theme}");

            e2e.State.EndOpening(1);
            await e2e.OpenProjectAsync(folder, ct);
            e2e.Frame();
            e2e.ScreenText().ShouldNotContain("No project is open");
            Keep(e2e, $"workbench-opened-{width}x{height}-{theme}");
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    private static void Keep(WorkbenchE2E e2e, string name)
    {
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            var surface = e2e.Renderer.Surface;
            File.WriteAllBytes(Path.Combine(dir, name + ".png"),
                Helpers.DisplayImageWriter.EncodePng(surface.Pixels, (int)surface.Width, (int)surface.Height));
        }
    }
}

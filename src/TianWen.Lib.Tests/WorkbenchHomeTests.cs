using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Imaging.Workbench;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The Home screen of <c>tianwen-edit</c> (#2581), driven through <see cref="WorkbenchE2E"/>: shown whenever no project is open, the
/// recent projects as cards that open on a click, Forget, a folder that is gone said so, an open recorded, Close project back to Home.
/// </summary>
[Collection("Viewer")]
public sealed class WorkbenchHomeTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static OperationCatalog Catalog() => new([new AddOperation("add"), new CountFramesOperation()]);

    private static WorkbenchRunner Runner() => new(Catalog());

    private FakeExternal MakeExternal() => new(output, _folders.Create("home-appdata-"));

    private async Task<string> ProjectAsync(string prefix, CancellationToken ct)
    {
        var folder = _folders.Create(prefix).FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("m", master, WorkbenchFixtures.Edit("add", new() { ["amount"] = 1f }), WorkbenchFixtures.Edit("add", new() { ["amount"] = 2f }))), ct);
        return folder;
    }

    private static RecentProject Entry(string folder, string target, int minutes = 0)
        => new() { Folder = folder, Target = target, Workflow = "quick-look", LastOpened = new DateTimeOffset(2026, 11, 20, 20, 0, 0, TimeSpan.Zero).AddMinutes(minutes) };

    private static Task CardsAsync(WorkbenchE2E e2e, string what, Func<bool> done, CancellationToken ct) => e2e.PumpUntilAsync(done, what, ct);

    // The words of a flow carry their own trailing space, so the screen's text has doubled spaces between them.
    private static string Spoken(WorkbenchE2E e2e) => System.Text.RegularExpressions.Regex.Replace(e2e.ScreenText(), @"\s+", " ");

    private static bool Shows(WorkbenchE2E e2e, string text) => e2e.Texts().Any(t => t.Text == text);

    [Fact(Timeout = 120_000)]
    public async Task StartShowsHomeAndNoToolbarTreeOrPanel()
    {
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog());

        e2e.Actions.OnHome.ShouldBeTrue();
        Shows(e2e, "Home").ShouldBeTrue();
        Shows(e2e, "New project from a capture folder").ShouldBeTrue();
        Shows(e2e, "Open a project…").ShouldBeTrue();
        // The toolbar's view switch, its Run, the tree's rows and the canvas have nothing to show without a project.
        e2e.Regions().Any(static r => r.Result is HitResult.ButtonHit hit && hit.Action.StartsWith("View:", StringComparison.Ordinal)).ShouldBeFalse("no view switch");
        e2e.Regions().Any(static r => r.Result is HitResult.ButtonHit hit && hit.Action.StartsWith("Step:", StringComparison.Ordinal)).ShouldBeFalse("no tree rows");
        e2e.Texts().Any(static t => t.Text.StartsWith("▶ Run", StringComparison.Ordinal)).ShouldBeFalse("no toolbar Run");
        // The tree's heading, by its case: the first-start line (laid out while the list loads too, in the background colour) speaks of "captured frames".
        e2e.ScreenText().ShouldNotContain("FRAMES", Case.Sensitive);
        e2e.ScreenText().ShouldNotContain("No project is open");
        e2e.ScreenText().ShouldNotContain("Open a project, or make a new one");

        // The first-start line is invisible (the background colour) while the list is still read, and DimText once it is known empty.
        var ct = TestContext.Current.CancellationToken;
        e2e.Actions.HomeLoading.ShouldBeTrue("the list is not read yet at start");
        var palette = GuiTheme.Palette;
        var loadingInk = FirstStartInks(e2e);
        loadingInk.ShouldNotBeEmpty();
        loadingInk.ShouldAllBe(c => c == palette.ContentBg && c != palette.DimText, "the line is not drawn in DimText while the list loads");
        await CardsAsync(e2e, "the empty list to be read", () => !e2e.Actions.HomeLoading, ct);
        var readInk = FirstStartInks(e2e);
        readInk.ShouldNotBeEmpty();
        readInk.ShouldAllBe(c => c == palette.DimText, "the line is drawn in DimText once the list is read and empty");
    }

    private static RGBAColor32[] FirstStartInks(WorkbenchE2E e2e)
        => [.. e2e.TextInks().Where(static t => t.Text.Trim() is "captured" or "folder" or "written;").Select(static t => t.Ink)];

    [Fact(Timeout = 120_000)]
    public async Task TheEmptyListShowsTheTwoActionsAndOneLineOnWhatAProjectIs()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog());

        await CardsAsync(e2e, "the empty list to be read", () => !e2e.Actions.HomeLoading, ct);

        e2e.Actions.HomeProjects.ShouldBeEmpty();
        Shows(e2e, "RECENT PROJECTS").ShouldBeFalse("no list heading without a project");
        Spoken(e2e).ShouldContain("A project is a folder of your captured frames", Case.Sensitive);
        e2e.Regions().Count(static r => r.Result is HitResult.ButtonHit hit && hit.Action.StartsWith(WorkbenchScreen<RgbaImage>.HomeOpenHitPrefix, StringComparison.Ordinal)).ShouldBe(0);
    }

    [Fact(Timeout = 120_000)]
    public async Task ARecordedProjectShowsACardThatOpensItOnClick()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("home-card-", ct);
        var external = MakeExternal();
        await WorkbenchRecentProjects.RecordAsync(external, Entry(folder, "Tempel 2"), ct);
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog(), external: external);

        await CardsAsync(e2e, "the card and its refreshed state", () => Shows(e2e, "Tempel 2") && e2e.Texts().Any(t => t.Text.Contains("of 2 steps up to date", StringComparison.Ordinal)), ct);

        // A kept result is drawn as a picture in the card's slot; this project kept none, so the slot says so in words.
        Shows(e2e, "no preview").ShouldBeTrue("the slot of a project with no kept result");

        // The card says the folder (the whole path on hover), the workflow and a state as a mark plus words.
        e2e.Texts().Any(t => t.Text == Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar)).ShouldBeTrue("the capture folder");
        e2e.Texts().Any(t => t.Text.StartsWith("Quick look", StringComparison.Ordinal)).ShouldBeTrue("the workflow");
        e2e.Texts().Any(static t => t.Text == "◐").ShouldBeTrue("the unfinished mark, beside its words");

        e2e.Click(e2e.Region(WorkbenchScreen<RgbaImage>.HomeOpenHitPrefix + WorkbenchRecentProjects.Normalise(folder) + ":card"));
        await e2e.PumpUntilAsync(() => e2e.State.View is not null && !e2e.State.IsReading, "the project the card opened", ct);

        e2e.State.View.ShouldNotBeNull().Folder.ShouldBe(Path.GetFullPath(folder));
        e2e.Actions.OnHome.ShouldBeFalse();
    }

    [Fact(Timeout = 120_000)]
    public async Task ForgetRemovesTheCardAndLeavesTheFolder()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("home-forget-", ct);
        var external = MakeExternal();
        await WorkbenchRecentProjects.RecordAsync(external, Entry(folder, "Tempel 2"), ct);
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog(), external: external);
        await CardsAsync(e2e, "the card", () => Shows(e2e, "Tempel 2"), ct);

        e2e.Click(e2e.Region(WorkbenchScreen<RgbaImage>.HomeForgetHitPrefix + WorkbenchRecentProjects.Normalise(folder)));
        await CardsAsync(e2e, "the card to go", () => !Shows(e2e, "Tempel 2"), ct);

        (await WorkbenchRecentProjects.LoadAsync(external, ct)).ShouldBeEmpty("the entry is off the file");
        File.Exists(Path.Combine(folder, "project.json")).ShouldBeTrue("the project is untouched");
        Spoken(e2e).ShouldContain("A project is a folder of your captured frames", Case.Sensitive, "the empty state is back");
    }

    [Fact(Timeout = 120_000)]
    public async Task ADeletedFoldersCardSaysMissingWithAMarkAndOffersLocate()
    {
        var ct = TestContext.Current.CancellationToken;
        var gone = Path.Combine(_folders.Create("home-missing-").FullName, "capture-that-was-deleted");
        var external = MakeExternal();
        await WorkbenchRecentProjects.RecordAsync(external, Entry(gone, "Jupiter"), ct);
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog(), external: external);

        await CardsAsync(e2e, "the card to say its folder is gone", () => e2e.Texts().Any(t => t.Text.StartsWith("Folder not found", StringComparison.Ordinal)), ct);

        e2e.Texts().Any(static t => t.Text == "⚠").ShouldBeTrue("a mark, so the state is never colour alone");
        Shows(e2e, "Locate folder…").ShouldBeTrue("a folder that is gone offers to be found again");
        e2e.Actions.OpenRecent(gone).ShouldBeFalse("a project that is not there opens nothing");
        e2e.State.View.ShouldBeNull();
    }

    [Fact(Timeout = 120_000)]
    public async Task LocatingAMissingProjectOpensItAndLeavesOneEntryNotTwo()
    {
        var ct = TestContext.Current.CancellationToken;
        var found = await ProjectAsync("home-found-", ct);
        var gone = Path.Combine(_folders.Create("home-moved-").FullName, "where-it-was");
        var external = MakeExternal();
        await WorkbenchRecentProjects.RecordAsync(external, Entry(gone, "Moved"), ct);
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog(), external: external);
        await CardsAsync(e2e, "the missing card", () => Shows(e2e, "Locate folder…"), ct);

        e2e.FakeFolderPicks(found);
        e2e.Click(e2e.Region(WorkbenchScreen<RgbaImage>.HomeOpenHitPrefix + WorkbenchRecentProjects.Normalise(gone) + ":locate"));
        await e2e.PumpUntilAsync(() => e2e.State.View is not null && !e2e.State.IsReading, "the located project", ct);
        // The record and the forget of the old entry are one background job: nothing pending means both are on disk.
        await e2e.PumpUntilAsync(() => !e2e.Tracker.PendingDescriptions.Any(), "the remembering to finish", ct);

        (await WorkbenchRecentProjects.LoadAsync(external, ct)).Select(static each => each.Folder).ShouldBe([WorkbenchRecentProjects.Normalise(found)]);
    }

    [Fact(Timeout = 120_000)]
    public async Task ACancelledLocateLeavesTheMissingCardWhenAnotherProjectIsOpened()
    {
        var ct = TestContext.Current.CancellationToken;
        var other = await ProjectAsync("home-other-", ct);
        var gone = Path.Combine(_folders.Create("home-unplugged-").FullName, "on-a-drive-not-there");
        var external = MakeExternal();
        await WorkbenchRecentProjects.RecordAsync(external, Entry(other, "Other", 1), ct);
        await WorkbenchRecentProjects.RecordAsync(external, Entry(gone, "Unplugged", 2), ct);
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog(), external: external);
        await CardsAsync(e2e, "the missing card and the other", () => Shows(e2e, "Locate folder…") && Shows(e2e, "Other"), ct);

        // Locate folder, and the dialog is cancelled.
        e2e.FakeFolderPicks(null);
        e2e.Click(e2e.Region(WorkbenchScreen<RgbaImage>.HomeOpenHitPrefix + WorkbenchRecentProjects.Normalise(gone) + ":locate"));
        await e2e.PumpUntilAsync(() => !e2e.Tracker.PendingDescriptions.Any(d => d.Contains("Choose", StringComparison.Ordinal)), "the cancelled dialog", ct);

        // Later, another project is opened from its card: the missing entry is not forgotten on the way.
        e2e.Click(e2e.Region(WorkbenchScreen<RgbaImage>.HomeOpenHitPrefix + WorkbenchRecentProjects.Normalise(other) + ":card"));
        await e2e.PumpUntilAsync(() => e2e.State.View is not null && !e2e.State.IsReading, "the other project", ct);
        await e2e.PumpUntilAsync(() => !e2e.Tracker.PendingDescriptions.Any(), "the remembering to finish", ct);

        (await WorkbenchRecentProjects.LoadAsync(external, ct)).Select(static each => each.Folder)
            .ShouldBe([WorkbenchRecentProjects.Normalise(other), WorkbenchRecentProjects.Normalise(gone)], ignoreOrder: true, "the missing card is still listed");
    }

    [Fact(Timeout = 120_000)]
    public async Task AProjectWithAKeptResultShowsItsPictureInTheSlot()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("home-picture-", ct);
        var runner = Runner();
        (await runner.RunAsync(folder, cancellationToken: ct)).Refusal.ShouldBeNull();
        var external = MakeExternal();
        await WorkbenchRecentProjects.RecordAsync(external, Entry(folder, "Pictured"), ct);

        // The Lib side: the project's kept result is read as a picture.
        var (entry, picture) = await WorkbenchRecentProjects.ReadAsync(Entry(folder, "Pictured"), runner, ct);
        entry.State.ShouldBe(RecentProjectState.Finished);
        picture.ShouldNotBeNull().Rgba.Length.ShouldBeGreaterThan(0);

        await using var e2e = WorkbenchE2E.Start(1f, runner, Catalog(), external: external);
        await CardsAsync(e2e, "the card refreshed with its picture", () => e2e.Actions.HomePictureOf(folder) is not null, ct);

        e2e.Actions.HomePictureOf(folder).ShouldNotBeNull().Width.ShouldBe(picture.Value.Width);
        e2e.Actions.HomeProjects.Single().State.ShouldBe(RecentProjectState.Finished);
        Shows(e2e, "no preview").ShouldBeFalse("a held picture fills the slot instead of the words");
    }

    [Fact(Timeout = 120_000)]
    public async Task ACardPictureIsFoundByTheNormalisedFolderAndNotForAnotherFolder()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("home-picture-key-", ct);
        var other = await ProjectAsync("home-picture-none-", ct);
        var runner = Runner();
        (await runner.RunAsync(folder, cancellationToken: ct)).Refusal.ShouldBeNull();
        var external = MakeExternal();
        await WorkbenchRecentProjects.RecordAsync(external, Entry(folder, "Pictured"), ct);
        await using var e2e = WorkbenchE2E.Start(1f, runner, Catalog(), external: external);
        await CardsAsync(e2e, "the card refreshed with its picture", () => e2e.Actions.HomePictureOf(folder) is not null, ct);

        // A hit however the folder is spelled (a trailing separator), and a miss for a folder that was never refreshed.
        var held = e2e.Actions.HomePictureOf(folder).ShouldNotBeNull();
        e2e.Actions.HomePictureOf(WorkbenchRecentProjects.Normalise(folder)).ShouldNotBeNull().Width.ShouldBe(held.Width);
        e2e.Actions.HomePictureOf(folder + Path.DirectorySeparatorChar).ShouldNotBeNull().Width.ShouldBe(held.Width);
        e2e.Actions.HomePictureOf(other).ShouldBeNull();
    }

    [Fact(Timeout = 120_000)]
    public async Task OpeningAProjectFromHomeStopsTheRefreshOfTheOtherCards()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = await ProjectAsync("home-first-", ct);
        var external = MakeExternal();
        await WorkbenchRecentProjects.RecordAsync(external, Entry(first, "First", 1), ct);
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog(), external: external);
        await CardsAsync(e2e, "the card", () => Shows(e2e, "First"), ct);

        e2e.Click(e2e.Region(WorkbenchScreen<RgbaImage>.HomeOpenHitPrefix + WorkbenchRecentProjects.Normalise(first) + ":card"));
        await e2e.PumpUntilAsync(() => e2e.State.View is not null && !e2e.State.IsReading, "the project the card opened", ct);

        // Home's load is over once a project is on show: no refresh is left running, and nothing of Home's list is kept for the next visit.
        await e2e.PumpUntilAsync(() => !e2e.Tracker.PendingDescriptions.Any(d => d.Contains("recent workbench projects", StringComparison.Ordinal)), "Home's load to end", ct);
        e2e.State.Home.ShouldBeNull("the next visit reads the list afresh");
    }

    [Fact(Timeout = 120_000)]
    public async Task OpeningAProjectRecordsItAndClosingItGoesBackToHomeWithTheCard()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await ProjectAsync("home-record-", ct);
        var external = MakeExternal();
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog(), external: external);
        await CardsAsync(e2e, "the empty list", () => !e2e.Actions.HomeLoading, ct);

        await e2e.OpenProjectAsync(folder, ct);
        await e2e.PumpUntilAsync(() => File.Exists(WorkbenchRecentProjects.PathFor(external)), "the opened project to be remembered", ct);

        var kept = await WorkbenchRecentProjects.LoadAsync(external, ct);
        kept.Select(static each => each.Folder).ShouldBe([WorkbenchRecentProjects.Normalise(folder)]);
        kept[0].Target.ShouldBe("m");
        e2e.Actions.OnHome.ShouldBeFalse();
        e2e.Frame();
        Shows(e2e, WorkbenchScreen<RgbaImage>.HomeBarTitle).ShouldBeFalse("an open project's bar names the project, not the app");

        e2e.Click(e2e.RegionOfLabel("Close project"));
        await e2e.PumpUntilAsync(() => e2e.Actions.OnHome && Shows(e2e, "m"), "Home with the closed project's card", ct);

        e2e.State.View.ShouldBeNull("the project is let go");
        Shows(e2e, "Home").ShouldBeTrue();
        Shows(e2e, WorkbenchScreen<RgbaImage>.HomeBarTitle).ShouldBeTrue("the Home bar names the app, as the mockup's does");
        e2e.Texts().Any(static t => t.Text.StartsWith("▶ Run", StringComparison.Ordinal)).ShouldBeFalse("no toolbar on Home");
        Shows(e2e, "Close project").ShouldBeFalse("nothing to close on Home");
    }

    [Fact(Timeout = 120_000)]
    public async Task TheListDoesNotReorderWhenACardIsRefreshed()
    {
        var ct = TestContext.Current.CancellationToken;
        // The refresh gives the two cards different answers, chosen so that an order other than the kept one moves a card: the newer
        // one's folder is gone, so it refreshes to Missing (after the older one's Unfinished in the enum, where before the refresh its
        // Finished was ahead of the older one's Unknown); its target and its folder sort after the older one's; and it is refreshed first.
        // A card put back at the end in the order the refresh finished, or a list sorted again by state, target or folder, puts the older
        // card first and fails here.
        const string Newer = "Zeta (newer)";
        const string Older = "Alpha (older)";
        var older = await ProjectAsync("home-a-older-", ct);
        var newer = Path.Combine(_folders.Create("home-z-newer-").FullName, "gone");
        var external = MakeExternal();
        await WorkbenchRecentProjects.RecordAsync(external, Entry(older, Older, 1), ct);
        await WorkbenchRecentProjects.RecordAsync(external, Entry(newer, Newer, 2) with { State = RecentProjectState.Finished }, ct);
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog(), external: external);

        // The order is checked at every look until both are refreshed, so a list that moved a card while it was refreshed fails here.
        await CardsAsync(e2e, "both cards refreshed", () =>
        {
            var seen = e2e.Actions.HomeProjects.Select(static each => each.Target).ToArray();
            seen.ShouldBe(seen.Length == 2 ? [Newer, Older] : [], "newest first at every look");
            return seen.Length == 2
                && e2e.Actions.HomeProjects[0].State == RecentProjectState.Missing
                && e2e.Actions.HomeProjects[1].State == RecentProjectState.Unfinished;
        }, ct);

        e2e.Actions.HomeProjects.Select(static each => each.Target).ShouldBe([Newer, Older], "newest first, as kept");
        // On screen the newest card comes first in reading order: above the other, or at its left when the two cards share a row.
        var places = new[] { Newer, Older }.Select(name => e2e.Texts().Single(t => t.Text == name).Bounds).ToArray();
        (places[0].Y < places[1].Y - 0.5f || (MathF.Abs(places[0].Y - places[1].Y) <= 0.5f && places[0].X < places[1].X)).ShouldBeTrue("the newer card comes first in reading order");
    }
}

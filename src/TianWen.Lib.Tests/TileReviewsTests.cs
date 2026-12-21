using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.AI.Imaging;
using TianWen.Lib.Imaging.Dataset.Training;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The training board's review of truth tiles (the owner, 2026-12-20; 2026-12-21: every tile trains, the review is for finding faults to fix):
/// a verdict holds only for the bytes it was given on, only clean cells reach the trainer's list, two pages marking at once
/// both land, and the vision screen orders the review without deciding anything.
/// </summary>
public sealed class TileReviewsTests : IDisposable
{
    private readonly TempFolders _temp = new();

    public void Dispose() => _temp.Dispose();

    private static readonly TileExportCellKey First = new("ZWO-ASI533MC-Pro/IDAS-LPS-D3/M83/2023-05-15|M83 OSC 135mm", 1297, 1203);
    private static readonly TileExportCellKey Second = new("QHYCCD-QHY294C/IDAS-LPS-D3/Omega-Cen/2026-02-20|ome Cen", 2063, 2313);
    private static readonly TileExportCellKey Third = new("QHYCCD-QHY294C/IDAS-LPS-D3/Omega-Cen/2026-02-20|ome Cen", 399, 905);

    private static string WriteTile(string folder, string name, byte fill)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, Enumerable.Repeat(fill, 4096).ToArray());
        return path;
    }

    private static TileVerdict Verdict(string digest, bool clean, params string[] faults)
        => new() { Digest = digest, Clean = clean, Faults = faults, At = new DateTimeOffset(2026, 12, 20, 18, 0, 0, TimeSpan.FromHours(10)) };

    [Fact]
    public async Task OnlyACleanVerdictOnTheSameBytesReachesTheTrainersList()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = _temp.Create("review-data");
        var export = _temp.Create("review-export").FullName;
        var tiles = new Dictionary<TileExportCellKey, string>
        {
            [First] = WriteTile(export, "a_master.f16", 1),
            [Second] = WriteTile(export, "b_master.f16", 2),
            [Third] = WriteTile(export, "c_master.f16", 3),
        };
        var store = TileReviews.StorePath(data, export);

        await TileReviews.RecordAsync(store, export, TileReviews.CellKey(First), Verdict(TileReviews.Digest(tiles[First]), clean: true), cancellationToken: ct);
        await TileReviews.RecordAsync(store, export, TileReviews.CellKey(Second),
            Verdict(TileReviews.Digest(tiles[Second]), clean: false, TileFault.Residue, TileFault.Speckles), cancellationToken: ct);

        var read = await TileReviews.ReadAsync(store, export, cancellationToken: ct);
        read.Export.ShouldBe(export);
        read.Verdicts[TileReviews.CellKey(Second)].Faults.ShouldBe([TileFault.Residue, TileFault.Speckles]);
        string? DigestNow(TileExportCellKey cell) => File.Exists(tiles[cell]) ? TileReviews.Digest(tiles[cell]) : null;
        TileReviews.CleanCells(read, [First, Second, Third], DigestNow).ShouldBe([First]);
        TileReviews.StateOf(read.Verdicts.GetValueOrDefault(TileReviews.CellKey(Third)), DigestNow(Third)!).ShouldBe(TileReviewState.NotReviewed);

        // A new export of the first cell: its truth changed, so the verdict no longer holds and nothing reaches training.
        WriteTile(export, "a_master.f16", 9);
        TileReviews.StateOf(read.Verdicts[TileReviews.CellKey(First)], DigestNow(First)!).ShouldBe(TileReviewState.Changed);
        TileReviews.CleanCells(read, [First, Second, Third], DigestNow).ShouldBeEmpty();

        // A truth that is gone is left out too.
        File.Delete(tiles[First]);
        TileReviews.CleanCells(read, [First], DigestNow).ShouldBeEmpty();
    }

    [Fact]
    public async Task VerdictsGivenAtOnceAllLand()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = _temp.Create("review-data");
        var export = _temp.Create("review-export").FullName;
        var store = TileReviews.StorePath(data, export);

        var cells = Enumerable.Range(0, 24).Select(i => new TileExportCellKey("S|night", i * 256, 0)).ToArray();
        await Task.WhenAll(cells.Select(cell => Task.Run(() => TileReviews.RecordAsync(store, export, TileReviews.CellKey(cell),
            Verdict("d" + cell.CellX, clean: cell.CellX % 512 == 0), cancellationToken: ct), ct)));

        var read = await TileReviews.ReadAsync(store, export, cancellationToken: ct);
        read.Verdicts.Count.ShouldBe(cells.Length);
        read.Verdicts[TileReviews.CellKey(cells[2])].Clean.ShouldBeTrue();
        read.Verdicts[TileReviews.CellKey(cells[3])].Clean.ShouldBeFalse();
    }

    [Fact]
    public async Task AnUnreadableDocumentIsAnEmptyReviewNotAnError()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = _temp.Create("review-data");
        var export = _temp.Create("review-export").FullName;
        var store = TileReviews.StorePath(data, export);
        Directory.CreateDirectory(Path.GetDirectoryName(store)!);
        await File.WriteAllTextAsync(store, "{ not json", ct);

        var read = await TileReviews.ReadAsync(store, export, cancellationToken: ct);
        read.Verdicts.ShouldBeEmpty();
        read.Export.ShouldBe(export);
    }

    [Fact]
    public void TwoExportsOfOneNameKeepTheirOwnDocuments()
    {
        var data = _temp.Create("review-data");
        var a = Path.Combine(_temp.Create("review-a").FullName, "look rep|x");
        var b = Path.Combine(_temp.Create("review-b").FullName, "look rep|x");

        var storeA = TileReviews.StorePath(data, a);
        var storeB = TileReviews.StorePath(data, b);
        storeA.ShouldNotBe(storeB);
        Path.GetDirectoryName(storeA).ShouldBe(TileReviews.FolderUnder(data));
        Path.GetFileName(storeA).ShouldStartWith("look_rep_x-");
        TileReviews.StorePath(data, a + Path.DirectorySeparatorChar).ShouldBe(storeA);
    }

    [Fact]
    public void TheCleanListReadsBackAsTheTrainersCellList()
    {
        var path = Path.Combine(_temp.Create("review-list").FullName, "clean.tsv");
        File.WriteAllText(path, TileReviews.CellList(["confirmed clean on the board", "two lines\nof header"], [First, Third]));

        var read = DatasetCellList.Read(path);
        read.Keys.ShouldBe([First.SessionId, Third.SessionId], ignoreOrder: true);
        read[First.SessionId].ShouldBe([(First.CellX, First.CellY)]);
        read[Third.SessionId].ShouldBe([(Third.CellX, Third.CellY)]);
    }

    [Fact]
    public void TheScreenIsReadLineByLineAndABadLineIsCountedNotTrusted()
    {
        var export = _temp.Create("review-screen").FullName;
        File.WriteAllLines(Path.Combine(export, TileScreen.FileName),
        [
            """{"tile":"tiles/s/x1_y1_master.f16","digest":"aa","model":"m","scores":{"residue":0.2,"speckles":0.9},"where":{"speckles":"lower left"},"summary":"pits"}""",
            """{"tile":"tiles/s/x2_y2_master.f16","digest":"bb","model":"m","scores":{"residue":0.1}}""",
            """{"tile":"tiles/s/x2_y2_master.f16","digest":"cc","model":"m","scores":{"residue":0.3}}""",
            """{"tile":"tiles/s/x3_y3_master.f16","scores":{"residue":1.5}}""",
            """{"scores":{"residue":0.5}}""",
            """not json""",
            "",
        ]);

        var (entries, unreadable) = TileScreen.Read(export);
        unreadable.ShouldBe(3);
        entries.Count.ShouldBe(2);
        entries["tiles/s/x1_y1_master.f16"].Worst.ShouldBe(0.9);
        entries["tiles/s/x1_y1_master.f16"].Where[TileFault.Speckles].ShouldBe("lower left");
        entries["tiles/s/x2_y2_master.f16"].Digest.ShouldBe("cc");

        TileScreen.Read(_temp.Create("review-noscreen").FullName).Entries.ShouldBeEmpty();
    }

    [Fact]
    public void ScreenedCellsComeFirstInTheChosenOrderAndTheRestKeepTheExportsOrder()
    {
        double?[] worst = [null, 0.2, 0.9, null, 0.5, 0.9];

        TileReviews.Order(worst, TileReviewOrder.MostSuspectFirst).ShouldBe([2, 5, 4, 1, 0, 3]);
        TileReviews.Order(worst, TileReviewOrder.LikelyCleanFirst).ShouldBe([1, 4, 2, 5, 0, 3]);
        TileReviews.Order(worst, TileReviewOrder.ExportOrder).ShouldBe([0, 1, 2, 3, 4, 5]);
    }

    [Fact]
    public void AVerdictIsOnlyOnWhatTheReviewerWasShown()
    {
        var now = Second;
        TileReviews.IsWhatWasShown(now, "abc", now.SessionId, now.CellX, now.CellY, "abc").ShouldBeTrue();

        // The truth was re-exported between the page loading the cell and the keypress.
        TileReviews.IsWhatWasShown(now, "def", now.SessionId, now.CellX, now.CellY, "abc").ShouldBeFalse();
        // The manifest was reordered: the index now names another cell.
        TileReviews.IsWhatWasShown(now, "abc", Third.SessionId, Third.CellX, Third.CellY, "abc").ShouldBeFalse();
        TileReviews.IsWhatWasShown(now, "abc", now.SessionId, now.CellX + 1, now.CellY, "abc").ShouldBeFalse();
        TileReviews.IsWhatWasShown(now, "abc", now.SessionId, now.CellX, now.CellY + 1, "abc").ShouldBeFalse();
        // A request that was shown nothing.
        TileReviews.IsWhatWasShown(now, "abc", null, null, null, null).ShouldBeFalse();
        TileReviews.IsWhatWasShown(now, "abc", now.SessionId, now.CellX, now.CellY, "").ShouldBeFalse();
    }

    [Fact]
    public void AVerdictIsCheckedBeforeItIsKept()
    {
        TileReviews.CheckVerdict(true, [], "  looks real  ", out var note).ShouldBeNull();
        note.ShouldBe("looks real");
        TileReviews.CheckVerdict(false, [TileFault.Residue, TileFault.Other], null, out _).ShouldBeNull();
        TileReviews.CheckVerdict(false, ["halo"], "", out _).ShouldNotBeNull().ShouldContain("'halo'");
        TileReviews.CheckVerdict(true, [TileFault.Colour], "", out _).ShouldBe("a clean truth names no fault");
        TileReviews.CheckVerdict(true, [], new string('x', TileReviews.MaxNoteLength), out _).ShouldBeNull();
        TileReviews.CheckVerdict(true, [], new string('x', TileReviews.MaxNoteLength + 1), out _).ShouldNotBeNull();
        TileReviews.CheckVerdict(true, [], new string(' ', TileReviews.MaxNoteLength + 5) + "ok", out var padded).ShouldBeNull();
        padded.ShouldBe("ok");
    }

    [Theory]
    [InlineData(null, TileReviewState.NotReviewed, true)]
    [InlineData(null, TileReviewState.Changed, true)]
    [InlineData(null, TileReviewState.Clean, false)]
    [InlineData(null, TileReviewState.Unclean, false)]
    [InlineData("todo", TileReviewState.NotReviewed, true)]
    [InlineData("whatever", TileReviewState.Changed, true)]
    [InlineData("clean", TileReviewState.Clean, true)]
    [InlineData("clean", TileReviewState.Changed, false)]
    [InlineData("clean", TileReviewState.NotReviewed, false)]
    [InlineData("unclean", TileReviewState.Unclean, true)]
    [InlineData("unclean", TileReviewState.Clean, false)]
    [InlineData("all", TileReviewState.NotReviewed, true)]
    [InlineData("all", TileReviewState.Clean, true)]
    [InlineData("all", TileReviewState.Unclean, true)]
    [InlineData("all", TileReviewState.Changed, true)]
    public void TheShownFilterKeepsTheStatesItNames(string? show, TileReviewState state, bool shown)
        => TileReviews.Shown(state, show).ShouldBe(shown);

    [Fact]
    public async Task AnUnreadableStoreIsKeptBesideTheNewOneAndSaidSo()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = _temp.Create("review-data");
        var export = _temp.Create("review-export").FullName;
        var tile = WriteTile(export, "a_master.f16", 1);
        var store = TileReviews.StorePath(data, export);
        Directory.CreateDirectory(Path.GetDirectoryName(store)!);
        File.WriteAllText(store, "{ \"verdicts\": { \"1\\t2\\tS\": ");

        (await TileReviews.ReadAsync(store, export, cancellationToken: ct)).Unreadable.ShouldBeTrue();

        await TileReviews.RecordAsync(store, export, TileReviews.CellKey(First), Verdict(TileReviews.Digest(tile), clean: true), cancellationToken: ct);

        File.ReadAllText(TileReviews.UnreadablePath(store)).ShouldContain("verdicts");
        var read = await TileReviews.ReadAsync(store, export, cancellationToken: ct);
        read.Unreadable.ShouldBeFalse();
        read.Verdicts.Keys.ShouldBe([TileReviews.CellKey(First)]);

        // A second unreadable store does not overwrite the first one kept.
        File.WriteAllText(store, "not json");
        await TileReviews.RecordAsync(store, export, TileReviews.CellKey(Second), Verdict("d", clean: false, TileFault.Other), cancellationToken: ct);
        File.ReadAllText(TileReviews.UnreadablePath(store)).ShouldContain("verdicts");
        File.ReadAllText(TileReviews.UnreadablePath(store) + ".1").ShouldBe("not json");
    }

    /// <summary>The to-fix list's Reopen: the cell's verdict is taken back, so it is open again, and the others keep theirs; a
    /// cell with no verdict, or a store that does not exist, answers false and writes nothing.</summary>
    private static DateTime Made(int day) => new(2026, 12, day, 9, 30, 0, DateTimeKind.Utc);

    private static readonly (string Export, DateTime MadeUtc)[] NewestFirst = [("d", Made(20)), ("c", Made(15)), ("b", Made(10)), ("a", Made(5))];

    /// <summary>
    /// A page of the queue goes on where the last one ended. When the export it ended in has left the list, it goes on at the start
    /// of the next one: the position is that export's own, so on another it skips tiles, and a restart from the top repeats them.
    /// </summary>
    [Theory]
    [InlineData("b", 10, false, 2, 40)] // Still listed: the same place.
    [InlineData("gone", 12, false, 2, 0)] // Gone between c and b: b from its start.
    [InlineData("gone", 25, false, 0, 0)] // Gone from the top: the newest left, from its start.
    [InlineData("gone", 1, false, 4, 0)] // Gone from the end: nothing is left.
    [InlineData("gone", 12, true, 2, 0)] // Oldest first, gone between b and c: c from its start.
    [InlineData("gone", 25, true, 4, 0)]
    public void APageGoesOnWhereTheLastOneEndedThoughItsExportIsGone(string export, int day, bool oldestFirst, int index, int position)
    {
        var exports = oldestFirst ? NewestFirst.Reverse().ToArray() : NewestFirst;

        new TileQueuePlace(export, Made(day), 40).ResumeIn(exports, oldestFirst).ShouldBe((index, position));
    }

    [Fact]
    public void AQueuePlaceComesBackFromThePageAsItWasSent()
    {
        var place = new TileQueuePlace("0a1b2c3d4e5f", Made(12), 40);

        TileQueuePlace.Parse(place.ToString()).ShouldBe(place);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0a1b2c3d4e5f:40")]
    [InlineData(":638000000000000000:40")]
    [InlineData("0a1b2c3d4e5f:now:40")]
    [InlineData("0a1b2c3d4e5f:638000000000000000:-1")]
    [InlineData("0a1b2c3d4e5f:9223372036854775807:40")]
    public void WhatIsNotAQueuePlaceIsNone(string? text) => TileQueuePlace.Parse(text).ShouldBeNull();

    [Fact]
    public async Task AReopenedCellIsOpenAgainAndTheOthersKeepTheirVerdicts()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = _temp.Create("reopen-data");
        var export = _temp.Create("reopen-export").FullName;
        var first = WriteTile(export, "a_master.f16", 1);
        var second = WriteTile(export, "b_master.f16", 2);
        var store = TileReviews.StorePath(data, export);

        (await TileReviews.ReopenAsync(store, export, TileReviews.CellKey(First), cancellationToken: ct)).ShouldBeFalse();
        File.Exists(store).ShouldBeFalse();

        await TileReviews.RecordAsync(store, export, TileReviews.CellKey(First), Verdict(TileReviews.Digest(first), clean: false, TileFault.Speckles), cancellationToken: ct);
        await TileReviews.RecordAsync(store, export, TileReviews.CellKey(Second), Verdict(TileReviews.Digest(second), clean: true), cancellationToken: ct);

        (await TileReviews.ReopenAsync(store, export, TileReviews.CellKey(First), cancellationToken: ct)).ShouldBeTrue();
        (await TileReviews.ReopenAsync(store, export, TileReviews.CellKey(First), cancellationToken: ct)).ShouldBeFalse();

        var read = await TileReviews.ReadAsync(store, export, cancellationToken: ct);
        TileReviews.StateOf(read.Verdicts.GetValueOrDefault(TileReviews.CellKey(First)), TileReviews.Digest(first)).ShouldBe(TileReviewState.NotReviewed);
        TileReviews.StateOf(read.Verdicts[TileReviews.CellKey(Second)], TileReviews.Digest(second)).ShouldBe(TileReviewState.Clean);
    }
}

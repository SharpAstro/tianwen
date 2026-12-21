using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using TianWen.Lib;
using TianWen.Lib.Imaging.Dataset.Training;
using TianWen.Lib.IO;

namespace TrainingBoard;

// The review that works (design TIA-DSN2, #2882): one queue of open tiles across every export, newest export first, a tile
// at a time; the tiles marked to fix with their reasons; and each source's progress for the Tiles list. The verdicts stay
// TianWen.Lib's (TileReviews), on an export's truths; this file walks the exports and routes.

/// <summary>One tile in the queue or the to-fix list: its export, cell and review state, and what its truth and draws are.</summary>
/// <param name="TruthBadge">The truth's badge (<see cref="TruthFinding.SkyBadge"/>): real sky unless the exporter made it.</param>
/// <param name="TruthWords">The truth frame's label (<see cref="TruthFinding.TruthLabel"/>).</param>
/// <param name="ExportCells">How many cells its export has, for the link to all of them.</param>
/// <param name="PhotoBadge">The photo's badge (the photo truth's <see cref="TruthFinding.SkyBadge"/>), for the Input frame.</param>
internal sealed record ReviewTileDto(string Export, string ExportName, DateTimeOffset Made, string Goal, string TruthBadge, bool TruthSynthetic,
    string TruthWords, string DrawBadge, int Cell, string Session, int X, int Y, string State, ImmutableArray<string> Faults, string Note,
    DateTimeOffset? At, int ExportCells, string PhotoBadge);

/// <summary>
/// The queue's counts over every export it would walk: <paramref name="Open"/> counts an export nobody has started by its cells,
/// which a background read of its manifest gives (<see cref="ExportCellCounts"/>); <paramref name="ExportsCounting"/> are still
/// being read, so <paramref name="Open"/> is a floor until it is 0; <paramref name="ExportsApproximate"/> are counted by master
/// rows, which can exceed their cells by a couple of percent (57,675 rows for 56,476 cells on 2026-09-25-full), until one is opened.
/// </summary>
internal sealed record ReviewTotalsDto(int Open, int Clean, int Unclean, int Exports, int ExportsCounting, int ExportsApproximate);

/// <param name="Next">Where the next page starts (a <see cref="TileQueuePlace"/>), or null at the end.</param>
internal sealed record ReviewTilesDto(ImmutableArray<ReviewTileDto> Items, string? Next, ReviewTotalsDto Totals);

internal sealed record ReasonCountDto(string Fault, int Count);

/// <summary>One goal's tiles to fix and how often each fault was named on them (a tile can name more than one). A fault is
/// work, fixed at its source and the tile re-made, not a reason to drop the tile (the owner, 2026-12-21).</summary>
internal sealed record GoalReasonsDto(string Goal, int ToFix, ImmutableArray<ReasonCountDto> Reasons);

/// <param name="Shown">How many tiles the filters keep; <paramref name="Items"/> holds at most <see cref="Reviews.MaxToFixShown"/> of them.</param>
internal sealed record ReviewToFixDto(ImmutableArray<ReviewTileDto> Items, int Shown, ImmutableArray<GoalReasonsDto> Reasons, ReviewTotalsDto Totals);

/// <summary>A started export's review for the Tiles list's progress bar.</summary>
internal sealed record ReviewProgressDto(string Id, int Cells, ReviewCountsDto Counts);

/// <summary>A reopen as the page sends it: the cell it was shown, which must still be the cell at that index.</summary>
internal sealed record ReviewReopenRequest(string? Session, int? X, int? Y);

/// <summary>
/// How many cells each export has, for the queue's totals without opening every export (290 of them, 613 MB of manifests on
/// DE1, 2026-12-21): one background read at a time counts an export's master rows (<see cref="TileExportIndex.CountMasterRows"/>),
/// kept until its manifest's stamp moves; an export the board opens anyway gives its exact count instead.
/// </summary>
internal sealed class ExportCellCounts(ILogger<ExportCellCounts> logger)
{
    private readonly ConcurrentDictionary<string, (Stamp Stamp, int Cells, bool Exact)> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    /// <summary>The export's cells, or null while they are being counted (a count is started if none is).</summary>
    public int? Get(SourceEntry entry)
    {
        if (_known.TryGetValue(entry.Folder, out var known) && known.Stamp == entry.Stamp)
        {
            return known.Cells;
        }
        if (_pending.TryAdd(entry.Folder, 0))
        {
            _ = Task.Run(() => CountAsync(entry));
        }
        return null;
    }

    /// <summary>The exact count, from an export the board opened.</summary>
    public void Know(SourceEntry entry, int cells) => _known[entry.Folder] = (entry.Stamp, cells, true);

    /// <summary>The count is the index's own cell count, not the master-row count of the background read.</summary>
    public bool IsExact(SourceEntry entry) => _known.TryGetValue(entry.Folder, out var known) && known.Stamp == entry.Stamp && known.Exact;

    private async Task CountAsync(SourceEntry entry)
    {
        await _oneAtATime.WaitAsync();
        try
        {
            _known[entry.Folder] = (entry.Stamp, TileExportIndex.CountMasterRows(entry.Folder), false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "{Export}: its manifest could not be counted", entry.Folder);
        }
        finally
        {
            _oneAtATime.Release();
            _pending.TryRemove(entry.Folder, out _);
        }
    }
}

/// <summary>How many plates a source was cut from and their objects, most plates first; <paramref name="Pending"/> while they
/// are still being read, null and empty where its files do not say.</summary>
internal readonly record struct SourcePlatesFinding(int? Count, ImmutableArray<string> Objects, bool Pending);

/// <summary>
/// The plates a source was cut from, for the Tiles list's Input plates column: an export's session folders under
/// <c>tiles/</c>, a cache's sessions in its <c>meta.json</c>; each named by its object. Read in the background, one source at
/// a time (listing 353 exports' folders took 16 s on DE1's D:, 80 s while the board walked it, 2026-12-21), and kept until
/// the source's stamp moves.
/// </summary>
internal sealed class SourcePlates(ILogger<SourcePlates> logger)
{
    private readonly ConcurrentDictionary<string, (Stamp Stamp, int? Count, ImmutableArray<string> Objects)> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<SourceEntry> _queue = new();
    private readonly ConcurrentDictionary<string, byte> _queued = new(StringComparer.OrdinalIgnoreCase);
    private int _working;

    /// <summary>What is known of <paramref name="entry"/>'s plates; one not known yet is read in the background.</summary>
    public SourcePlatesFinding Of(SourceEntry entry)
    {
        if (_known.TryGetValue(entry.Folder, out var known) && known.Stamp == entry.Stamp)
        {
            return new(known.Count, known.Objects, false);
        }
        if (_queued.TryAdd(entry.Folder, 0))
        {
            _queue.Enqueue(entry);
            if (Interlocked.CompareExchange(ref _working, 1, 0) == 0)
            {
                _ = Task.Run(Work);
            }
        }
        return new(null, [], true);
    }

    // One reader drains the queue; a source queued as it stops is picked up by whichever call wins the flag next. The flag is
    // given back however the reader ends: left set, no source would be read again until a restart.
    private void Work()
    {
        do
        {
            try
            {
                while (_queue.TryDequeue(out var entry))
                {
                    ReadPlates(entry);
                }
            }
            finally
            {
                Volatile.Write(ref _working, 0);
            }
        }
        while (!_queue.IsEmpty && Interlocked.CompareExchange(ref _working, 1, 0) == 0);
    }

    private void ReadPlates(SourceEntry entry)
    {
        try
        {
            int? count = null;
            var objects = ImmutableArray<string>.Empty;
            if (SessionsOf(entry) is { } sessions)
            {
                count = sessions.Count;
                objects = [.. sessions.GroupBy(TrainingTruths.SessionObject).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key)];
            }
            _known[entry.Folder] = (entry.Stamp, count, objects);
        }
        // InvalidOperationException: a meta.json whose root is not an object, which the index lists as a cache it could not read.
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "{Source}: its plates could not be read", entry.Folder);
            _known[entry.Folder] = (entry.Stamp, null, []);
        }
        finally
        {
            _queued.TryRemove(entry.Folder, out _);
        }
    }

    private static List<string>? SessionsOf(SourceEntry entry)
    {
        {
            switch (entry.Kind)
            {
                case SourceKind.Export:
                    var tiles = Path.Combine(entry.Folder, "tiles");
                    return Directory.Exists(tiles) ? [.. Directory.EnumerateDirectories(tiles).Select(d => Path.GetFileName(d))] : null;
                case SourceKind.Cache:
                    using (var doc = JsonDocument.Parse(SharedRead.AllBytes(Path.Combine(entry.Folder, "meta.json"))))
                    {
                        var list = new List<string>();
                        foreach (var name in (string[])["train_sessions", "val_sessions"])
                        {
                            if (doc.RootElement.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array)
                            {
                                list.AddRange(array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString() ?? ""));
                            }
                        }
                        return list.Count == 0 ? null : list;
                    }
                default:
                    return null;
            }
        }
    }
}

internal sealed partial class Reviews
{
    /// <summary>The most tiles the to-fix list sends; its counts cover them all.</summary>
    internal const int MaxToFixShown = 500;

    /// <summary>An export's review as the queue reads it: each cell's state and verdict, and the two orders it is reviewed in
    /// (the vision screen's most suspect first, else the export's; and by place on the plate: session, then row, then column),
    /// kept until the export, its verdicts or its screen move.</summary>
    private sealed record ExportReview(Stamp Export, long StoreLength, DateTime StoreWrite, DateTime ScreenWrite, TileReviewState[] States,
        TileVerdict?[] Verdicts, ImmutableArray<int> Order, ImmutableArray<int> PlateOrder);

    private readonly ConcurrentDictionary<string, ExportReview> _exportReviews = new(StringComparer.OrdinalIgnoreCase);

    private static readonly string PhotoBadge = new TruthFinding(TruthSky.Photo, DrawKind.RealSubs).SkyBadge;

    private async Task<ExportReview> ReviewOfAsync(SourceEntry entry, ExportSource export, CancellationToken cancellationToken)
    {
        var store = new FileInfo(TileReviews.StorePath(TianWenDataRoot.Directory, export.Root));
        var screenFile = new FileInfo(Path.Combine(export.Root, TileScreen.FileName));
        var (length, written) = store.Exists ? (store.Length, store.LastWriteTimeUtc) : (-1L, DateTime.MinValue);
        var screened = screenFile.Exists ? screenFile.LastWriteTimeUtc : DateTime.MinValue;
        if (_exportReviews.TryGetValue(export.Root, out var known) && known.Export == entry.Stamp && known.StoreLength == length
            && known.StoreWrite == written && known.ScreenWrite == screened)
        {
            return known;
        }
        var document = store.Exists ? await TileReviews.ReadAsync(store.FullName, export.Root, logger, cancellationToken)
            : new TileReviewDocument { Export = export.Root };
        var (screen, _) = ScreenOf(export.Root);
        var count = export.CellCount;
        var states = new TileReviewState[count];
        var verdicts = new TileVerdict?[count];
        var worst = new double?[count];
        for (var cell = 0; cell < count; cell++)
        {
            verdicts[cell] = document.Verdicts.GetValueOrDefault(TileReviews.CellKey(export.KeyOf(cell)));
            states[cell] = StateOf(export, cell, verdicts[cell]);
            worst[cell] = export.TruthTile(cell) is { } tile && screen.TryGetValue(tile, out var line) ? line.Worst : null;
        }
        var plateOrder = Enumerable.Range(0, count).Select(c => (Cell: c, Key: export.KeyOf(c)))
            .OrderBy(c => c.Key.SessionId, StringComparer.Ordinal).ThenBy(c => c.Key.CellY).ThenBy(c => c.Key.CellX).Select(c => c.Cell);
        var review = new ExportReview(entry.Stamp, length, written, screened, states, verdicts, TileReviews.Order(worst, TileReviewOrder.MostSuspectFirst),
            [.. plateOrder]);
        _exportReviews[export.Root] = review;
        return review;
    }

    private static bool HasStore(SourceEntry entry) => File.Exists(TileReviews.StorePath(TianWenDataRoot.Directory, entry.Folder));

    // The exports the queue walks (QueueAsync's rule: a truth its degrade command names, drawn stars its rows name, or a review
    // or screen begun on it), filtered by goal and folder, newest first (or oldest).
    private static List<SourceEntry> QueueExports(IndexSnapshot snapshot, string? goal, string? folder, string? order)
    {
        var exports = snapshot.Sources.Where(s => s.Kind == SourceKind.Export
            && (s.Truth.Sky is TruthSky.StarlessPlate or TruthSky.SyntheticSky || s.Truth.Draws == DrawKind.DrawnStars
                || HasStore(s) || File.Exists(Path.Combine(s.Folder, TileScreen.FileName)))
            && (string.IsNullOrEmpty(goal) || goal == "all" || BoardApi.GoalId(s.Goal.Goal) == goal)
            && (string.IsNullOrWhiteSpace(folder) || s.Folder.Contains(folder.Trim(), StringComparison.OrdinalIgnoreCase)));
        return order == "oldest" ? [.. exports.OrderBy(s => s.Stamp.LastWriteUtc)] : [.. exports.OrderByDescending(s => s.Stamp.LastWriteUtc)];
    }

    // A cell's place in the queue's Show: open is what TileReviews.Shown calls still to look at (not reviewed, or changed since).
    private static bool Matches(TileReviewState state, string show) => TileReviews.Shown(state, show == "open" ? "todo" : show);

    private ReviewTileDto TileOf(SourceEntry entry, ExportSource export, int cell, ExportReview review)
    {
        var key = export.KeyOf(cell);
        var verdict = review.Verdicts[cell];
        return new ReviewTileDto(entry.Id, entry.Name, BoardApi.Utc(entry.Stamp.LastWriteUtc), BoardApi.GoalId(entry.Goal.Goal),
            entry.Truth.SkyBadge, entry.Truth.SkyIsSynthetic, entry.Truth.TruthLabel, entry.Truth.DrawBadge,
            cell, key.SessionId, key.CellX, key.CellY, StateName(review.States[cell]),
            verdict is null ? [] : [.. verdict.Faults], verdict?.Note ?? "", verdict?.At, export.CellCount, PhotoBadge);
    }

    /// <summary>
    /// A page of the queue: <paramref name="show"/> (open, unclean or clean) tiles across the exports newest first (oldest for
    /// <paramref name="order"/> oldest), each export in its own review order (by place on the plate for plate), from
    /// <paramref name="cursor"/> (a <see cref="TileQueuePlace"/>). An export is opened only when the page reaches it; one with no
    /// verdicts is not opened for unclean or clean.
    /// A first page (no <paramref name="cursor"/>) with <paramref name="at"/> (an export id and a cell, <c>id:cell</c>) is a link to
    /// one tile: that tile comes first, whatever its state, and the page goes on after it in its export's order, so a link opens
    /// the queue where it points. A link to a tile the board cannot find is ignored and the page starts at the top.
    /// </summary>
    public async Task<IResult> TilesAsync(IndexSnapshot snapshot, OpenedSources opened, ExportCellCounts counts, string? show, string? goal,
        string? folder, string? order, string? cursor, string? at, int? take, CancellationToken cancellationToken)
    {
        show = show is "unclean" or "clean" ? show : "open";
        var want = Math.Clamp(take ?? 40, 1, 200);
        var exports = QueueExports(snapshot, goal, folder, order);
        var (start, startPosition) = TileQueuePlace.Parse(cursor) is { } place
            ? place.ResumeIn([.. exports.Select(e => (e.Id, e.Stamp.LastWriteUtc))], order == "oldest")
            : (0, 0);
        var items = new List<ReviewTileDto>(want);
        string? next = null;
        var (linkedExport, linkedCell) = cursor is null ? ParseLink(at) : (null, 0);
        if (linkedExport is not null && snapshot.Sources.FirstOrDefault(s => s.Id == linkedExport && s.Kind == SourceKind.Export) is { } linkedEntry
            && TryOpenExport(snapshot, opened, linkedEntry.Id, out var linked) is null && linked is not null && linkedCell < linked.CellCount)
        {
            counts.Know(linkedEntry, linked.CellCount);
            var review = await ReviewOfAsync(linkedEntry, linked, cancellationToken);
            items.Add(TileOf(linkedEntry, linked, linkedCell, review));
            // Go on after it in its export's order when the filters keep that export; otherwise from the top, without it again.
            if (exports.FindIndex(e => e.Id == linkedEntry.Id) is var index and >= 0)
            {
                var within = order == "plate" ? review.PlateOrder : review.Order;
                (start, startPosition) = (index, within.IndexOf(linkedCell) + 1);
            }
        }
        else
        {
            linkedExport = null;
        }
        for (var i = start; i < exports.Count && next is null; i++)
        {
            var entry = exports[i];
            if (show != "open" && !HasStore(entry))
            {
                continue;
            }
            if (TryOpenExport(snapshot, opened, entry.Id, out var export) is not null || export is null)
            {
                continue;
            }
            counts.Know(entry, export.CellCount);
            var review = await ReviewOfAsync(entry, export, cancellationToken);
            var within = order == "plate" ? review.PlateOrder : review.Order;
            for (var k = i == start ? startPosition : 0; k < within.Length; k++)
            {
                var cell = within[k];
                if (!Matches(review.States[cell], show) || (entry.Id == linkedExport && cell == linkedCell))
                {
                    continue;
                }
                if (items.Count == want)
                {
                    next = new TileQueuePlace(entry.Id, entry.Stamp.LastWriteUtc, k).ToString();
                    break;
                }
                items.Add(TileOf(entry, export, cell, review));
            }
        }
        return Results.Ok(new ReviewTilesDto([.. items], next, await TotalsAsync(snapshot, opened, counts, exports, cancellationToken)));
    }

    private static (string? Export, int Cell) ParseLink(string? link)
    {
        var colon = link?.LastIndexOf(':') ?? -1;
        return link is not null && colon > 0 && int.TryParse(link.AsSpan(colon + 1), out var cell) && cell >= 0
            ? (link[..colon], cell)
            : (null, 0);
    }

    // Every export the queue walks: one with verdicts by its review, one without by its cells (open, every one of them).
    private async Task<ReviewTotalsDto> TotalsAsync(IndexSnapshot snapshot, OpenedSources opened, ExportCellCounts counts, List<SourceEntry> exports,
        CancellationToken cancellationToken)
    {
        int open = 0, clean = 0, unclean = 0, counting = 0, approximate = 0;
        foreach (var entry in exports)
        {
            if (HasStore(entry) && TryOpenExport(snapshot, opened, entry.Id, out var export) is null && export is not null)
            {
                counts.Know(entry, export.CellCount);
                var review = await ReviewOfAsync(entry, export, cancellationToken);
                foreach (var state in review.States)
                {
                    if (state == TileReviewState.Clean)
                    {
                        clean++;
                    }
                    else if (state == TileReviewState.Unclean)
                    {
                        unclean++;
                    }
                    else
                    {
                        open++;
                    }
                }
            }
            else if (opened.KnownCells(entry.Id) is { } openedCells)
            {
                open += openedCells;
            }
            else if (counts.Get(entry) is { } cells)
            {
                open += cells;
                if (!counts.IsExact(entry))
                {
                    approximate++;
                }
            }
            else
            {
                counting++;
            }
        }
        return new ReviewTotalsDto(open, clean, unclean, exports.Count, counting, approximate);
    }

    /// <summary>
    /// The tiles marked to fix across every export with verdicts, newest verdict first (or oldest), kept by goal and fault, and
    /// each goal's faults counted over all of its tiles to fix whatever the filters.
    /// </summary>
    public async Task<IResult> ToFixAsync(IndexSnapshot snapshot, OpenedSources opened, ExportCellCounts counts, string? goal, string? fault,
        string? order, CancellationToken cancellationToken)
    {
        var all = QueueExports(snapshot, null, null, null);
        var items = new List<ReviewTileDto>();
        var perGoal = new Dictionary<string, (int ToFix, Dictionary<string, int> Faults)>(StringComparer.Ordinal);
        foreach (var entry in all.Where(HasStore))
        {
            if (TryOpenExport(snapshot, opened, entry.Id, out var export) is not null || export is null)
            {
                continue;
            }
            var review = await ReviewOfAsync(entry, export, cancellationToken);
            var goalId = BoardApi.GoalId(entry.Goal.Goal);
            for (var cell = 0; cell < review.States.Length; cell++)
            {
                if (review.States[cell] != TileReviewState.Unclean || review.Verdicts[cell] is not { } verdict)
                {
                    continue;
                }
                if (!perGoal.TryGetValue(goalId, out var tally))
                {
                    tally = (0, new Dictionary<string, int>(StringComparer.Ordinal));
                }
                foreach (var named in verdict.Faults)
                {
                    tally.Faults[named] = tally.Faults.GetValueOrDefault(named) + 1;
                }
                perGoal[goalId] = (tally.ToFix + 1, tally.Faults);
                if ((string.IsNullOrEmpty(goal) || goal == "all" || goal == goalId)
                    && (string.IsNullOrEmpty(fault) || fault == "all" || verdict.Faults.Contains(fault, StringComparer.Ordinal)))
                {
                    items.Add(TileOf(entry, export, cell, review));
                }
            }
        }
        var sorted = order == "oldest" ? items.OrderBy(t => t.At) : items.OrderByDescending(t => t.At);
        var reasons = perGoal.OrderByDescending(kv => kv.Value.ToFix).ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new GoalReasonsDto(kv.Key, kv.Value.ToFix,
                [.. kv.Value.Faults.OrderByDescending(f => f.Value).ThenBy(f => f.Key, StringComparer.Ordinal).Select(f => new ReasonCountDto(f.Key, f.Value))]));
        return Results.Ok(new ReviewToFixDto([.. sorted.Take(MaxToFixShown)], items.Count, [.. reasons],
            await TotalsAsync(snapshot, opened, counts, all, cancellationToken)));
    }

    /// <summary>Takes a mistaken verdict back (the to-fix list's Reopen): the cell is open in the queue again.</summary>
    public async Task<IResult> ReopenAsync(HttpContext http, IndexSnapshot snapshot, OpenedSources opened, string id, int cell,
        ReviewReopenRequest request, CancellationToken cancellationToken)
    {
        if (!MayWrite(http))
        {
            return Results.Json(new ErrorDto("a tile is reopened from a page of this board on this machine"), statusCode: StatusCodes.Status403Forbidden);
        }
        if (TryOpenExport(snapshot, opened, id, out var found) is { } failed)
        {
            return failed;
        }
        var export = found ?? throw new InvalidOperationException("an open export");
        if ((uint)cell >= (uint)export.CellCount)
        {
            return Results.NotFound(new ErrorDto($"no cell {cell} of {export.CellCount}"));
        }
        var key = export.KeyOf(cell);
        if (request.Session != key.SessionId || request.X != key.CellX || request.Y != key.CellY)
        {
            return Results.Json(new ErrorDto("the export's cells moved since this page loaded it: it is loaded again"), statusCode: StatusCodes.Status409Conflict);
        }
        var store = TileReviews.StorePath(TianWenDataRoot.Directory, export.Root);
        await TileReviews.ReopenAsync(store, export.Root, TileReviews.CellKey(key), logger, cancellationToken);
        var document = await TileReviews.ReadAsync(store, export.Root, logger, cancellationToken);
        return Results.Ok(Describe(snapshot, id, export, cell, document, ScreenOf(export.Root).Entries));
    }

    /// <summary>Each export with verdicts: its cells and counts, for the Tiles list's progress bar (the rest have none begun).</summary>
    public async Task<IResult> ProgressAsync(IndexSnapshot snapshot, OpenedSources opened, CancellationToken cancellationToken)
    {
        var rows = new List<ReviewProgressDto>();
        foreach (var entry in snapshot.Sources.Where(s => s.Kind == SourceKind.Export && HasStore(s)))
        {
            if (TryOpenExport(snapshot, opened, entry.Id, out var export) is not null || export is null)
            {
                continue;
            }
            var review = await ReviewOfAsync(entry, export, cancellationToken);
            rows.Add(new ReviewProgressDto(entry.Id, export.CellCount, CountsOf(review.States)));
        }
        return Results.Ok(rows);
    }
}

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text.Json;
using TianWen.Lib;
using TianWen.Lib.Imaging.Dataset.Training;

namespace TrainingBoard;

// The review of an export's truths (the owner, 2026-12-20; 2026-12-21: every tile trains, the review is for finding faults to fix).
// The reading, the verdicts' store and the clean list are TianWen.Lib's (TileReviews, TileScreen); this file routes.

internal sealed record ReviewScreenDto(string Model, Dictionary<string, double> Scores, Dictionary<string, string> Where, string Summary,
    bool Changed);

internal sealed record ReviewVerdictDto(bool Clean, ImmutableArray<string> Faults, string Note, DateTimeOffset At);

internal sealed record ReviewItemDto(int Index, string Session, int X, int Y, string State, double? Worst);

internal sealed record ReviewCountsDto(int Clean, int Unclean, int Changed, int NotReviewed);

/// <summary>One export in the review queue: <paramref name="Counts"/> and <paramref name="Screened"/> are null until a review or
/// a vision screen has started on it (<paramref name="Started"/>), so the queue never opens an untouched export.</summary>
internal sealed record ReviewQueueItemDto(string Id, string Name, string Folder, DateTimeOffset Made, string Truth, string TruthWords, string TruthBadge, bool Started,
    int? Cells, ReviewCountsDto? Counts, int? Screened, string? Problem);

internal sealed record ReviewListDto(string Export, string Store, int Cells, int Screened, string? ScreenModel, int ScreenUnreadable,
    ReviewCountsDto Counts, ImmutableArray<ReviewItemDto> Items, string? StoreProblem);

/// <param name="Digest">The truth's digest (TileReviews.Digest) the page was shown, which a verdict must send back.</param>
/// <param name="Photo">The frame id of the stacked master at the cell: the export's own (through the same stretch), else the
/// board's cut from a bake (<see cref="SessionPhotos"/>), else null.</param>
/// <param name="PhotoLabel">What that photo is, for its panel's caption.</param>
internal sealed record ReviewCellDto(CellDto Cell, string? Truth, string? Input, string? InputLabel, string State, ReviewVerdictDto? Verdict,
    ReviewScreenDto? Screen, string? Digest, string? Photo, string? PhotoLabel);

/// <summary>A verdict as the page sends it, with the cell and the truth's digest it was shown (409 when they are not the ones now).</summary>
internal sealed record ReviewVerdictRequest(bool Clean, string[]? Faults, string? Note, string? Session, int? X, int? Y, string? Digest);

/// <summary>
/// The review routes' state: each truth's digest, kept until its file's length or write time moves (a review page asks for
/// the same truths again and again, and a bake's truth is 0.4 MB).
/// </summary>
internal sealed partial class Reviews(ILogger<Reviews> logger, SessionPhotos photos)
{
    private readonly ConcurrentDictionary<string, (long Length, DateTime WriteUtc, string Digest)> _digests = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (long Length, DateTime WriteUtc, ImmutableDictionary<string, TileScreenEntry> Entries, int Unreadable)> _screens
        = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The export's vision screen, kept until its file's length or write time moves: a cell's GET and every verdict ask for it,
    /// and a bake's screen is one JSON line per truth.
    /// </summary>
    private (ImmutableDictionary<string, TileScreenEntry> Entries, int Unreadable) ScreenOf(string exportRoot)
    {
        var info = new FileInfo(Path.Combine(exportRoot, TileScreen.FileName));
        if (!info.Exists)
        {
            _screens.TryRemove(exportRoot, out _);
            return TileScreen.Read(exportRoot);
        }
        if (_screens.TryGetValue(exportRoot, out var known) && known.Length == info.Length && known.WriteUtc == info.LastWriteTimeUtc)
        {
            return (known.Entries, known.Unreadable);
        }
        var (entries, unreadable) = TileScreen.Read(exportRoot);
        _screens[exportRoot] = (info.Length, info.LastWriteTimeUtc, entries, unreadable);
        return (entries, unreadable);
    }

    /// <summary>The truth's digest now, or null when it is gone.</summary>
    private string? DigestOf(string? path)
    {
        if (path is null)
        {
            return null;
        }
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return null;
        }
        if (_digests.TryGetValue(path, out var known) && known.Length == info.Length && known.WriteUtc == info.LastWriteTimeUtc)
        {
            return known.Digest;
        }
        var digest = TileReviews.Digest(path);
        _digests[path] = (info.Length, info.LastWriteTimeUtc, digest);
        return digest;
    }

    private static IResult? TryOpenExport(IndexSnapshot snapshot, OpenedSources opened, string id, out ExportSource? export)
    {
        export = null;
        if (snapshot.Source(id) is not { } entry)
        {
            return Results.NotFound(new ErrorDto($"no tile source {id}"));
        }
        if (entry.Kind != SourceKind.Export)
        {
            return Results.BadRequest(new ErrorDto($"{entry.Folder} is not an export: a review is of an export's truths"));
        }
        try
        {
            export = opened.Open(entry, snapshot) as ExportSource;
            return export is null ? Results.BadRequest(new ErrorDto($"{entry.Folder} is not an export")) : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or KeyNotFoundException)
        {
            return Results.Json(new ErrorDto($"{entry.Folder} could not be read: {ex.Message}"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static string StateName(TileReviewState state) => state switch
    {
        TileReviewState.Clean => "clean",
        TileReviewState.Unclean => "unclean",
        TileReviewState.Changed => "changed",
        _ => "not-reviewed",
    };

    private TileReviewState StateOf(ExportSource export, int cell, TileVerdict? verdict)
        => verdict is null ? TileReviewState.NotReviewed
            : DigestOf(export.TruthPath(cell)) is { } digest ? TileReviews.StateOf(verdict, digest)
            : TileReviewState.Changed;

    /// <summary>
    /// Every export with truths to review (its degrade command names its truth, its rows name drawn stars, or a review or
    /// screen has begun on it), newest first; the counts of each one begun, read as its own page reads them.
    /// </summary>
    public async Task<IResult> QueueAsync(IndexSnapshot snapshot, OpenedSources opened, CancellationToken cancellationToken)
    {
        var items = new List<ReviewQueueItemDto>();
        foreach (var entry in snapshot.Sources.Where(s => s.Kind == SourceKind.Export).OrderByDescending(s => s.Stamp.LastWriteUtc))
        {
            var store = TileReviews.StorePath(TianWenDataRoot.Directory, entry.Folder);
            var started = File.Exists(store) || File.Exists(Path.Combine(entry.Folder, TileScreen.FileName));
            // A truth to review: a plate or synthetic sky its degrade command names, or drawn stars its rows name (an export
            // made before the command file existed), or one whose review or screen has begun.
            if (!started && entry.Truth.Sky is not (TruthSky.StarlessPlate or TruthSky.SyntheticSky) && entry.Truth.Draws != DrawKind.DrawnStars)
            {
                continue;
            }
            var made = new DateTimeOffset(DateTime.SpecifyKind(entry.Stamp.LastWriteUtc, DateTimeKind.Utc));
            var truth = BoardApi.TruthId(entry.Truth.Sky);
            var words = entry.Truth.TruthLabel;
            if (!started)
            {
                items.Add(new ReviewQueueItemDto(entry.Id, entry.Name, entry.Folder, made, truth, words, entry.Truth.SkyBadge, false, entry.Cells ?? opened.KnownCells(entry.Id), null, null, null));
                continue;
            }
            if (TryOpenExport(snapshot, opened, entry.Id, out var export) is not null || export is null)
            {
                items.Add(new ReviewQueueItemDto(entry.Id, entry.Name, entry.Folder, made, truth, words, entry.Truth.SkyBadge, true, null, null, null, "it could not be read"));
                continue;
            }
            var document = await TileReviews.ReadAsync(store, export.Root, logger, cancellationToken);
            var (screen, _) = ScreenOf(export.Root);
            var states = new TileReviewState[export.CellCount];
            var screened = 0;
            for (var cell = 0; cell < states.Length; cell++)
            {
                states[cell] = StateOf(export, cell, document.Verdicts.GetValueOrDefault(TileReviews.CellKey(export.KeyOf(cell))));
                if (export.TruthTile(cell) is { } tile && screen.ContainsKey(tile))
                {
                    screened++;
                }
            }
            items.Add(new ReviewQueueItemDto(entry.Id, entry.Name, entry.Folder, made, truth, words, entry.Truth.SkyBadge, true, export.CellCount, CountsOf(states), screened,
                StoreProblemOf(document, store)));
        }
        return Results.Ok(items);
    }

    private static ReviewCountsDto CountsOf(TileReviewState[] states)
        => new(states.Count(s => s == TileReviewState.Clean), states.Count(s => s == TileReviewState.Unclean),
            states.Count(s => s == TileReviewState.Changed), states.Count(s => s == TileReviewState.NotReviewed));

    public async Task<IResult> ListAsync(IndexSnapshot snapshot, OpenedSources opened, string id, string? order, string? show,
        CancellationToken cancellationToken)
    {
        if (TryOpenExport(snapshot, opened, id, out var found) is { } failed)
        {
            return failed;
        }
        var export = found ?? throw new InvalidOperationException("an open export");
        var store = TileReviews.StorePath(TianWenDataRoot.Directory, export.Root);
        var document = await TileReviews.ReadAsync(store, export.Root, logger, cancellationToken);
        var (screen, unreadable) = ScreenOf(export.Root);

        var count = export.CellCount;
        var states = new TileReviewState[count];
        var worst = new double?[count];
        for (var cell = 0; cell < count; cell++)
        {
            states[cell] = StateOf(export, cell, document.Verdicts.GetValueOrDefault(TileReviews.CellKey(export.KeyOf(cell))));
            worst[cell] = export.TruthTile(cell) is { } tile && screen.TryGetValue(tile, out var entry) ? entry.Worst : null;
        }
        var reviewOrder = order switch
        {
            "clean" => TileReviewOrder.LikelyCleanFirst,
            "export" => TileReviewOrder.ExportOrder,
            _ => TileReviewOrder.MostSuspectFirst,
        };
        var items = TileReviews.Order(worst, reviewOrder)
            .Where(cell => TileReviews.Shown(states[cell], show))
            .Select(cell =>
            {
                var key = export.KeyOf(cell);
                return new ReviewItemDto(cell, key.SessionId, key.CellX, key.CellY, StateName(states[cell]), worst[cell]);
            });
        var counts = CountsOf(states);
        var models = screen.Values.Select(e => e.Model).Where(m => m.Length > 0).Distinct().ToArray();
        return Results.Ok(new ReviewListDto(export.Root, store, count, worst.Count(w => w is not null), models.Length == 0 ? null : string.Join(", ", models),
            unreadable, counts, [.. items], StoreProblemOf(document, store)));
    }

    public async Task<IResult> CellAsync(IndexSnapshot snapshot, OpenedSources opened, string id, int cell, CancellationToken cancellationToken)
    {
        if (TryOpenExport(snapshot, opened, id, out var found) is { } failed)
        {
            return failed;
        }
        var export = found ?? throw new InvalidOperationException("an open export");
        if ((uint)cell >= (uint)export.CellCount)
        {
            return Results.NotFound(new ErrorDto($"no cell {cell} of {export.CellCount}"));
        }
        var document = await TileReviews.ReadAsync(TileReviews.StorePath(TianWenDataRoot.Directory, export.Root), export.Root, logger, cancellationToken);
        return Results.Ok(Describe(snapshot, id, export, cell, document, ScreenOf(export.Root).Entries));
    }

    private ReviewCellDto Describe(IndexSnapshot snapshot, string id, ExportSource export, int cell, TileReviewDocument document,
        ImmutableDictionary<string, TileScreenEntry> screen)
    {
        var info = export.Cell(cell);
        var verdict = document.Verdicts.GetValueOrDefault(TileReviews.CellKey(export.KeyOf(cell)));
        var (master, input) = export.TruthAndInput(cell);
        var inputLabel = input is { } i ? export.Frames(cell).FirstOrDefault(f => f.Id == $"f{i}")?.Label : null;
        var (photo, photoLabel) = export.PhotoFrame(cell) is { } written ? (written, "Photo: the stacked master, same stretch as the truth")
            : snapshot.Source(id) is var source && photos.Find(snapshot, source, info.Session) is { } bake
                ? (BoardApi.BakePhotoFrame, $"Photo: the stacked master, the board's own stretch ({SessionPhotos.Describe(bake, photos.BlackPointOf(source))})")
            : ((string?)null, (string?)null);
        ReviewScreenDto? screenDto = null;
        if (export.TruthTile(cell) is { } tile && screen.TryGetValue(tile, out var entry))
        {
            screenDto = new ReviewScreenDto(entry.Model, new Dictionary<string, double>(entry.Scores), new Dictionary<string, string>(entry.Where),
                entry.Summary, !string.Equals(entry.Digest, DigestOf(export.TruthPath(cell)), StringComparison.Ordinal));
        }
        return new ReviewCellDto(new CellDto(info.Index, info.Session, info.X, info.Y, info.Label),
            master is { } m ? $"f{m}" : null, input is { } d ? $"f{d}" : null, inputLabel,
            StateName(StateOf(export, cell, verdict)),
            verdict is null ? null : new ReviewVerdictDto(verdict.Clean, [.. verdict.Faults], verdict.Note, verdict.At),
            screenDto, DigestOf(export.TruthPath(cell)), photo, photoLabel);
    }

    private static string? StoreProblemOf(TileReviewDocument document, string store)
    {
        if (document.Unreadable)
        {
            return $"The verdicts file {store} could not be read, so every cell shows as not reviewed. It is left as it is; the next verdict keeps it as {TileReviews.UnreadablePath(store)} (or a numbered copy) and starts a new file.";
        }
        return File.Exists(TileReviews.UnreadablePath(store))
            ? $"An earlier verdicts file that could not be read is kept as {TileReviews.UnreadablePath(store)}."
            : null;
    }

    private static bool MayWrite(HttpContext http)
        => BoardWriteGuard.Allows(http.Connection.RemoteIpAddress, http.Request.Headers["Sec-Fetch-Site"].ToString(), http.Request.Headers.Origin.ToString(),
            http.Request.Host.Value);

    public async Task<IResult> MarkAsync(HttpContext http, IndexSnapshot snapshot, OpenedSources opened, TimeProvider time, string id, int cell,
        ReviewVerdictRequest request, CancellationToken cancellationToken)
    {
        if (!MayWrite(http))
        {
            return Results.Json(new ErrorDto("a verdict is given from a page of this board on this machine"), statusCode: StatusCodes.Status403Forbidden);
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
        var faults = request.Faults ?? [];
        if (TileReviews.CheckVerdict(request.Clean, faults, request.Note, out var note) is { } invalid)
        {
            return Results.BadRequest(new ErrorDto(invalid));
        }
        if (DigestOf(export.TruthPath(cell)) is not { } digest)
        {
            return Results.NotFound(new ErrorDto($"cell {cell} has no truth tile to give a verdict on"));
        }
        // A verdict is on what the reviewer was shown: a re-export or a reordered manifest since the page loaded the cell is a 409,
        // and the page loads the cell again.
        if (!TileReviews.IsWhatWasShown(export.KeyOf(cell), digest, request.Session, request.X, request.Y, request.Digest))
        {
            return Results.Json(new ErrorDto("this cell's truth is not the one you were shown (it was exported again, or the export's cells moved): it is loaded again, look at it and mark it again"),
                statusCode: StatusCodes.Status409Conflict);
        }
        var store = TileReviews.StorePath(TianWenDataRoot.Directory, export.Root);
        var verdict = new TileVerdict { Digest = digest, Clean = request.Clean, Faults = [.. faults.Distinct()], Note = note, At = time.GetLocalNow() };
        await TileReviews.RecordAsync(store, export.Root, TileReviews.CellKey(export.KeyOf(cell)), verdict, logger, cancellationToken);
        var document = await TileReviews.ReadAsync(store, export.Root, logger, cancellationToken);
        return Results.Ok(Describe(snapshot, id, export, cell, document, ScreenOf(export.Root).Entries));
    }

    /// <summary>The trainer's <c>--only-cells</c> list: every cell confirmed clean whose truth is still the one confirmed.</summary>
    public async Task<IResult> CleanListAsync(IndexSnapshot snapshot, OpenedSources opened, TimeProvider time, string id, CancellationToken cancellationToken)
    {
        if (TryOpenExport(snapshot, opened, id, out var found) is { } failed)
        {
            return failed;
        }
        var export = found ?? throw new InvalidOperationException("an open export");
        var document = await TileReviews.ReadAsync(TileReviews.StorePath(TianWenDataRoot.Directory, export.Root), export.Root, logger, cancellationToken);
        var cells = Enumerable.Range(0, export.CellCount).ToDictionary(export.KeyOf);
        var clean = TileReviews.CleanCells(document, cells.Keys, key => DigestOf(export.TruthPath(cells[key])));
        var header = new[]
        {
            $"confirmed clean on the training board: {clean.Length} of {export.CellCount} cells",
            $"export {export.Root}",
            $"written {time.GetLocalNow().ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture)}",
        };
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(export.Root));
        return new DownloadResult(Results.Text(TileReviews.CellList(header, clean), "text/tab-separated-values; charset=utf-8"), $"{name}-clean.tsv");
    }

    /// <summary>A result served as a download under <paramref name="fileName"/>.</summary>
    private sealed class DownloadResult(IResult inner, string fileName) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            var safe = new string([.. fileName.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_')]);
            httpContext.Response.Headers.ContentDisposition = $"attachment; filename=\"{safe}\"";
            return inner.ExecuteAsync(httpContext);
        }
    }
}

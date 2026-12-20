using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text.Json;
using TianWen.Lib;
using TianWen.Lib.Imaging.Dataset.Training;

namespace TrainingBoard;

// The review of an export's truths (the owner, 2026-12-20: every training tile is unclean until confirmed on the board).
// The reading, the verdicts' store and the clean list are TianWen.Lib's (TileReviews, TileScreen); this file routes.

internal sealed record ReviewScreenDto(string Model, Dictionary<string, double> Scores, Dictionary<string, string> Where, string Summary,
    bool Changed);

internal sealed record ReviewVerdictDto(bool Clean, ImmutableArray<string> Faults, string Note, DateTimeOffset At);

internal sealed record ReviewItemDto(int Index, string Session, int X, int Y, string State, double? Worst);

internal sealed record ReviewCountsDto(int Clean, int Unclean, int Changed, int NotReviewed);

internal sealed record ReviewListDto(string Export, string Store, int Cells, int Screened, string? ScreenModel, int ScreenUnreadable,
    ReviewCountsDto Counts, ImmutableArray<ReviewItemDto> Items);

internal sealed record ReviewCellDto(CellDto Cell, string? Truth, string? Input, string? InputLabel, string State, ReviewVerdictDto? Verdict,
    ReviewScreenDto? Screen);

/// <summary>A verdict as the page sends it.</summary>
internal sealed record ReviewVerdictRequest(bool Clean, string[]? Faults, string? Note);

/// <summary>
/// The review routes' state: each truth's digest, kept until its file's length or write time moves (a review page asks for
/// the same truths again and again, and a bake's truth is 0.4 MB).
/// </summary>
internal sealed class Reviews(ILogger<Reviews> logger)
{
    private const int MaxNoteLength = 2000;

    private readonly ConcurrentDictionary<string, (long Length, DateTime WriteUtc, string Digest)> _digests = new(StringComparer.OrdinalIgnoreCase);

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
        var (screen, unreadable) = TileScreen.Read(export.Root);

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
        bool Shown(TileReviewState state) => show switch
        {
            "clean" => state == TileReviewState.Clean,
            "unclean" => state == TileReviewState.Unclean,
            "all" => true,
            _ => state is TileReviewState.NotReviewed or TileReviewState.Changed,
        };
        var items = TileReviews.Order(worst, reviewOrder)
            .Where(cell => Shown(states[cell]))
            .Select(cell =>
            {
                var key = export.KeyOf(cell);
                return new ReviewItemDto(cell, key.SessionId, key.CellX, key.CellY, StateName(states[cell]), worst[cell]);
            });
        var counts = new ReviewCountsDto(states.Count(s => s == TileReviewState.Clean), states.Count(s => s == TileReviewState.Unclean),
            states.Count(s => s == TileReviewState.Changed), states.Count(s => s == TileReviewState.NotReviewed));
        var models = screen.Values.Select(e => e.Model).Where(m => m.Length > 0).Distinct().ToArray();
        return Results.Ok(new ReviewListDto(export.Root, store, count, worst.Count(w => w is not null), models.Length == 0 ? null : string.Join(", ", models),
            unreadable, counts, [.. items]));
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
        return Results.Ok(Describe(export, cell, document, TileScreen.Read(export.Root).Entries));
    }

    private ReviewCellDto Describe(ExportSource export, int cell, TileReviewDocument document, ImmutableDictionary<string, TileScreenEntry> screen)
    {
        var info = export.Cell(cell);
        var verdict = document.Verdicts.GetValueOrDefault(TileReviews.CellKey(export.KeyOf(cell)));
        var (master, input) = export.TruthAndInput(cell);
        var inputLabel = input is { } i ? export.Frames(cell).FirstOrDefault(f => f.Id == $"f{i}")?.Label : null;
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
            screenDto);
    }

    /// <summary>
    /// Whether a request that writes comes from a page of this board on this machine: from a loopback address (under
    /// --lan the board is read from other machines, never written), and, when the browser says where the page is, from a
    /// page of this very origin. Together with the JSON body a form cannot send, a page of another site cannot mark a tile.
    /// </summary>
    private static bool MayWrite(HttpContext http)
    {
        if (http.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote))
        {
            return false;
        }
        var site = http.Request.Headers["Sec-Fetch-Site"].ToString();
        if (site.Length > 0 && site is not ("same-origin" or "none"))
        {
            return false;
        }
        var origin = http.Request.Headers.Origin.ToString();
        return origin.Length == 0
            || (Uri.TryCreate(origin, UriKind.Absolute, out var page) && string.Equals(page.Authority, http.Request.Host.Value, StringComparison.OrdinalIgnoreCase));
    }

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
        if (faults.FirstOrDefault(f => !TileFault.All.Contains(f)) is { } unknown)
        {
            return Results.BadRequest(new ErrorDto($"no fault called '{unknown}'; the faults are {string.Join(", ", TileFault.All)}"));
        }
        if (request.Clean && faults.Length > 0)
        {
            return Results.BadRequest(new ErrorDto("a clean truth names no fault"));
        }
        var note = (request.Note ?? "").Trim();
        if (note.Length > MaxNoteLength)
        {
            return Results.BadRequest(new ErrorDto($"a note is at most {MaxNoteLength} characters"));
        }
        if (DigestOf(export.TruthPath(cell)) is not { } digest)
        {
            return Results.NotFound(new ErrorDto($"cell {cell} has no truth tile to give a verdict on"));
        }
        var store = TileReviews.StorePath(TianWenDataRoot.Directory, export.Root);
        var verdict = new TileVerdict { Digest = digest, Clean = request.Clean, Faults = [.. faults.Distinct()], Note = note, At = time.GetLocalNow() };
        await TileReviews.RecordAsync(store, export.Root, TileReviews.CellKey(export.KeyOf(cell)), verdict, logger, cancellationToken);
        var document = await TileReviews.ReadAsync(store, export.Root, logger, cancellationToken);
        return Results.Ok(Describe(export, cell, document, TileScreen.Read(export.Root).Entries));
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

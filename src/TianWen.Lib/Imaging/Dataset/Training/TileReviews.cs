using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.IO;

namespace TianWen.Lib.Imaging.Dataset.Training;

/// <summary>
/// The faults a reviewer names on a truth tile, by their stored names: the ones the owner found in training truths
/// (2026-12-20, #2207) and that the vision screen scores. The page words them; the store and the screen keep these.
/// </summary>
public static class TileFault
{
    /// <summary>Anything a removed star left: a point, a ring or halo, a blotch.</summary>
    public const string Residue = "residue";

    /// <summary>Small dark pits or speckles, darker than what is around them.</summary>
    public const string Speckles = "speckles";

    /// <summary>Colour no sky has: green glows, fringes, specks of colour.</summary>
    public const string Colour = "colour";

    /// <summary>A galaxy that looks drawn, not photographed.</summary>
    public const string Galaxy = "galaxy";

    /// <summary>Painted or synthetic texture: streaks, mottling, faceted or flat patches.</summary>
    public const string Texture = "texture";

    /// <summary>Anything else, said in the note.</summary>
    public const string Other = "other";

    /// <summary>Every fault, in the order the page offers them.</summary>
    public static ImmutableArray<string> All { get; } = [Residue, Speckles, Colour, Galaxy, Texture, Other];

    /// <summary>The faults the vision screen scores (every one but <see cref="Other"/>).</summary>
    public static ImmutableArray<string> Screened { get; } = [Residue, Speckles, Colour, Galaxy, Texture];
}

/// <summary>Where a cell's truth stands in review. Every tile trains; the clean list only filters a run that asks for it.</summary>
public enum TileReviewState
{
    /// <summary>Nobody has looked at it yet.</summary>
    NotReviewed,

    /// <summary>Marked clean, and the truth is still the one that was marked.</summary>
    Clean,

    /// <summary>Marked to fix.</summary>
    Unclean,

    /// <summary>Marked, but the truth's bytes have changed since (a new export): open again, to be looked at.</summary>
    Changed,
}

/// <summary>A reviewer's verdict on one cell's truth, kept with the digest of the bytes it was given on.</summary>
public sealed class TileVerdict
{
    /// <summary>The truth tile's <see cref="TileReviews.Digest"/> when the verdict was given.</summary>
    public string Digest { get; set; } = "";

    /// <summary>Whether the truth was found clean.</summary>
    public bool Clean { get; set; }

    /// <summary>The <see cref="TileFault"/> names found; empty for a clean truth.</summary>
    public string[] Faults { get; set; } = [];

    /// <summary>What the reviewer wrote, if anything.</summary>
    public string Note { get; set; } = "";

    /// <summary>When it was given.</summary>
    public DateTimeOffset At { get; set; }
}

/// <summary>One export's verdicts, keyed by <see cref="TileReviews.CellKey"/>.</summary>
public sealed class TileReviewDocument
{
    /// <summary>The export's folder, as the board found it.</summary>
    public string Export { get; set; } = "";

    /// <summary>The verdicts by cell.</summary>
    public Dictionary<string, TileVerdict> Verdicts { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Set by <see cref="TileReviews.ReadAsync"/> when the file exists but could not be read: this document is
    /// empty, and the next verdict keeps the file beside it (<see cref="TileReviews.UnreadablePath"/>) before replacing it.</summary>
    [JsonIgnore]
    public bool Unreadable { get; set; }
}

/// <summary>One line of a vision screen (<see cref="TileScreen.FileName"/>): what a model scored one truth tile.</summary>
/// <param name="Tile">The truth tile's path relative to the export, with forward slashes.</param>
/// <param name="Digest">The tile's <see cref="TileReviews.Digest"/> when it was screened.</param>
/// <param name="Model">The model that screened it.</param>
/// <param name="Scores">Each screened fault's score, 0 (certainly absent) to 1 (certainly present).</param>
/// <param name="Where">Where in the tile the model saw each fault, in its words.</param>
/// <param name="Summary">The model's one-line summary.</param>
public sealed record TileScreenEntry(string Tile, string Digest, string Model, ImmutableDictionary<string, double> Scores,
    ImmutableDictionary<string, string> Where, string Summary)
{
    /// <summary>The highest of its scores: how suspect the tile is.</summary>
    public double Worst => Scores.IsEmpty ? 0 : Scores.Values.Max();
}

/// <summary>
/// How a review orders an export's cells. Every order puts the screened cells first: an unscreened cell has nothing to be
/// ordered by and keeps the export's order after them.
/// </summary>
public enum TileReviewOrder
{
    /// <summary>The highest screen score first: the faults are found fastest.</summary>
    MostSuspectFirst,

    /// <summary>The lowest screen score first: clean truths are confirmed fastest.</summary>
    LikelyCleanFirst,

    /// <summary>The export's own order.</summary>
    ExportOrder,
}

/// <summary>
/// Where a page of the training board's review queue ended: the export it was in, when that export was made, and the next
/// position in its order. The time is carried so the queue can go on when the export has left the list since (deleted, or
/// no longer kept by a filter): from the export that came after it, never from the top with another export's position.
/// </summary>
public readonly record struct TileQueuePlace(string Export, DateTime MadeUtc, int Position)
{
    /// <summary>The place as a page sends it back: <c>export:ticks:position</c>.</summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Export}:{MadeUtc.Ticks}:{Position}");

    /// <summary>The place <paramref name="text"/> says, or null when it is not one.</summary>
    public static TileQueuePlace? Parse(string? text)
        => text?.Split(':') is [{ Length: > 0 } export, var ticks, var position]
            && long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out var made) && made <= DateTime.MaxValue.Ticks
            && int.TryParse(position, NumberStyles.None, CultureInfo.InvariantCulture, out var at)
                ? new TileQueuePlace(export, new DateTime(made, DateTimeKind.Utc), at)
                : null;

    /// <summary>
    /// Where to go on in <paramref name="exports"/>, sorted by when they were made (<paramref name="oldestFirst"/>, else
    /// newest first): this place while its export is in the list; else the start of the first export that sorts at or after
    /// it, or past the end when none does.
    /// </summary>
    public (int Index, int Position) ResumeIn(IReadOnlyList<(string Export, DateTime MadeUtc)> exports, bool oldestFirst)
    {
        for (var i = 0; i < exports.Count; i++)
        {
            if (string.Equals(exports[i].Export, Export, StringComparison.Ordinal))
            {
                return (i, Position);
            }
        }
        for (var i = 0; i < exports.Count; i++)
        {
            if (oldestFirst ? exports[i].MadeUtc >= MadeUtc : exports[i].MadeUtc <= MadeUtc)
            {
                return (i, 0);
            }
        }
        return (exports.Count, 0);
    }
}

/// <summary>
/// The training board's review of an export's truth tiles (the owner, 2026-12-20; 2026-12-21: every tile trains, the review
/// is for finding faults to fix). A verdict is kept against the digest of the truth's bytes, so a new export of the
/// same cell is open again until it is looked at; the clean list (<see cref="CleanCells"/>) is an opt-in filter: the
/// trainer's <c>--only-cells</c> takes it when a run passes it, and with no such option every tile trains. The verdicts live in the TianWen data tree, never beside the export: the
/// board writes nothing under the roots it reads.
/// </summary>
public static class TileReviews
{
    /// <summary>The folder under the data root (<see cref="TianWenDataRoot"/>) holding one document per export.</summary>
    public static string FolderUnder(DirectoryInfo dataRoot) => Path.Combine(dataRoot.FullName, "TrainingBoard", "reviews");

    /// <summary>
    /// The document of the export at <paramref name="exportRoot"/>: its folder's name (so a person finds it) and 12 hex of
    /// the SHA-256 of its full path in upper case (so two exports of one name never share one).
    /// </summary>
    public static string StorePath(DirectoryInfo dataRoot, string exportRoot)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(exportRoot));
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full.ToUpperInvariant())))[..12];
        var name = new StringBuilder();
        foreach (var c in Path.GetFileName(full))
        {
            name.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        }
        return Path.Combine(FolderUnder(dataRoot), $"{name}-{id}.json");
    }

    /// <summary>A cell's key: its line in a cell list (<c>x TAB y TAB session id</c>), so the key and the list agree.</summary>
    public static string CellKey(TileExportCellKey cell)
        => string.Create(CultureInfo.InvariantCulture, $"{cell.CellX}\t{cell.CellY}\t{cell.SessionId}");

    /// <summary>
    /// The first 16 hex digits of the SHA-256 of a tile file's bytes: what a verdict and a screen line are kept against.
    /// The file is read with every share, so an exporter writing beside it is never refused.
    /// </summary>
    public static string Digest(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(SHA256.HashData(stream))[..16];
    }

    /// <summary>Where a cell stands, given its verdict (if any) and its truth's digest now.</summary>
    public static TileReviewState StateOf(TileVerdict? verdict, string digestNow)
        => verdict is null ? TileReviewState.NotReviewed
            : !string.Equals(verdict.Digest, digestNow, StringComparison.Ordinal) ? TileReviewState.Changed
            : verdict.Clean ? TileReviewState.Clean : TileReviewState.Unclean;

    /// <summary>The longest note a verdict carries.</summary>
    public const int MaxNoteLength = 2000;

    /// <summary>Where a store that could not be read is kept before a verdict replaces it.</summary>
    public static string UnreadablePath(string storePath) => storePath + ".unreadable";

    /// <summary>The first <see cref="UnreadablePath"/> (then <c>.unreadable.1</c>, <c>.2</c>, ...) that is not taken yet.</summary>
    private static string FreeUnreadablePath(string storePath)
    {
        var path = UnreadablePath(storePath);
        for (var n = 1; File.Exists(path); n++)
        {
            path = $"{UnreadablePath(storePath)}.{n}";
        }
        return path;
    }

    /// <summary>
    /// Why a verdict as sent is not one (an unknown fault, a fault named on a clean truth, a note too long), or null when it
    /// is. <paramref name="note"/> comes back trimmed.
    /// </summary>
    public static string? CheckVerdict(bool clean, IReadOnlyCollection<string> faults, string? note, out string trimmedNote)
    {
        trimmedNote = (note ?? "").Trim();
        if (faults.FirstOrDefault(f => !TileFault.All.Contains(f)) is { } unknown)
        {
            return $"no fault called '{unknown}'; the faults are {string.Join(", ", TileFault.All)}";
        }
        if (clean && faults.Count > 0)
        {
            return "a clean truth names no fault";
        }
        return trimmedNote.Length > MaxNoteLength ? $"a note is at most {MaxNoteLength} characters" : null;
    }

    /// <summary>
    /// Whether a cell is shown under the review's <paramref name="show"/> filter: <c>clean</c>, <c>unclean</c>, <c>all</c>,
    /// and anything else (the default, <c>todo</c>) the cells still to look at: not reviewed, or changed since.
    /// </summary>
    public static bool Shown(TileReviewState state, string? show) => show switch
    {
        "clean" => state == TileReviewState.Clean,
        "unclean" => state == TileReviewState.Unclean,
        "all" => true,
        _ => state is TileReviewState.NotReviewed or TileReviewState.Changed,
    };

    /// <summary>
    /// Whether a verdict is on what the reviewer was shown: the cell at the index is still the one the page described
    /// (<paramref name="session"/>, <paramref name="x"/>, <paramref name="y"/>) and its truth is still the bytes whose
    /// <paramref name="digest"/> the page was given. A request that names none of them was shown nothing.
    /// </summary>
    public static bool IsWhatWasShown(TileExportCellKey cellNow, string digestNow, string? session, int? x, int? y, string? digest)
        => session is not null && x is not null && y is not null && !string.IsNullOrEmpty(digest)
            && string.Equals(cellNow.SessionId, session, StringComparison.Ordinal) && cellNow.CellX == x && cellNow.CellY == y
            && string.Equals(digestNow, digest, StringComparison.Ordinal);

    /// <summary>The export's document, or an empty one when it has none yet (or it cannot be read: logged, and
    /// <see cref="TileReviewDocument.Unreadable"/> says so).</summary>
    public static async Task<TileReviewDocument> ReadAsync(string storePath, string exportRoot, ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        await using var stream = await SharedFile.TryOpenReadAsync(storePath, cancellationToken);
        if (stream is null)
        {
            return new TileReviewDocument { Export = exportRoot };
        }
        try
        {
            return await JsonSerializer.DeserializeAsync(stream, TileReviewJsonContext.Default.TileReviewDocument, cancellationToken)
                ?? new TileReviewDocument { Export = exportRoot };
        }
        catch (JsonException ex)
        {
            logger?.LogWarning(ex, "The review {Path} cannot be read; every cell counts as not reviewed", storePath);
            return new TileReviewDocument { Export = exportRoot, Unreadable = true };
        }
    }

    /// <summary>Records <paramref name="verdict"/> for <paramref name="cellKey"/>, replacing any earlier one, under the
    /// folder's lock (<see cref="SharedFile.UpdateJsonAsync"/>), so two pages marking at once both land. A store that cannot
    /// be read is copied to <see cref="UnreadablePath"/> first, so the verdicts in it are never lost to the next keypress.</summary>
    public static async Task RecordAsync(string storePath, string exportRoot, string cellKey, TileVerdict verdict, ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        if (File.Exists(storePath) && (await ReadAsync(storePath, exportRoot, null, cancellationToken)).Unreadable)
        {
            var kept = FreeUnreadablePath(storePath);
            File.Copy(storePath, kept);
            logger?.LogWarning("The review {Path} could not be read; kept as {Kept} before a new one is started", storePath, kept);
        }
        await SharedFile.UpdateJsonAsync(storePath, TileReviewJsonContext.Default.TileReviewDocument, current =>
        {
            var document = current ?? new TileReviewDocument();
            document.Export = exportRoot;
            document.Verdicts[cellKey] = verdict;
            return document;
        }, logger, cancellationToken);
    }

    /// <summary>
    /// Takes <paramref name="cellKey"/>'s verdict back, so the cell is open again (not reviewed);
    /// false when it had none. Under the folder's lock, as <see cref="RecordAsync"/>; a store that cannot be read is left as it
    /// is (there is no verdict in it to take back).
    /// </summary>
    public static async Task<bool> ReopenAsync(string storePath, string exportRoot, string cellKey, ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(storePath) || (await ReadAsync(storePath, exportRoot, null, cancellationToken)).Unreadable)
        {
            return false;
        }
        var removed = false;
        await SharedFile.UpdateJsonAsync(storePath, TileReviewJsonContext.Default.TileReviewDocument, current =>
        {
            var document = current ?? new TileReviewDocument();
            document.Export = exportRoot;
            removed = document.Verdicts.Remove(cellKey);
            return document;
        }, logger, cancellationToken);
        return removed;
    }

    /// <summary>
    /// The cells to train on: every cell marked clean whose truth is still the one that was marked. <paramref name="digestOf"/>
    /// answers a cell's truth digest now, or null when the cell or its truth is gone (then it is left out).
    /// </summary>
    public static ImmutableArray<TileExportCellKey> CleanCells(TileReviewDocument document, IEnumerable<TileExportCellKey> cells,
        Func<TileExportCellKey, string?> digestOf)
    {
        var clean = ImmutableArray.CreateBuilder<TileExportCellKey>();
        foreach (var cell in cells)
        {
            if (document.Verdicts.TryGetValue(CellKey(cell), out var verdict) && verdict.Clean
                && digestOf(cell) is { } digest && StateOf(verdict, digest) == TileReviewState.Clean)
            {
                clean.Add(cell);
            }
        }
        return clean.ToImmutable();
    }

    /// <summary>
    /// A cell list of <paramref name="cells"/> as the trainer's <c>--only-cells</c> reads it (and <c>DatasetCellList</c>):
    /// each header line as a <c>#</c> comment, then one <see cref="CellKey"/> line per cell.
    /// </summary>
    public static string CellList(IEnumerable<string> header, IEnumerable<TileExportCellKey> cells)
    {
        var text = new StringBuilder();
        foreach (var line in header)
        {
            text.Append("# ").Append(line.ReplaceLineEndings(" ")).Append('\n');
        }
        foreach (var cell in cells)
        {
            text.Append(CellKey(cell)).Append('\n');
        }
        return text.ToString();
    }

    /// <summary>
    /// The cells in review order: <paramref name="worst"/> is each cell's highest screen score, null when it was not
    /// screened. Screened cells come first in <paramref name="order"/>; ties and unscreened cells keep the export's order.
    /// </summary>
    public static ImmutableArray<int> Order(IReadOnlyList<double?> worst, TileReviewOrder order)
    {
        var cells = Enumerable.Range(0, worst.Count);
        return order switch
        {
            TileReviewOrder.MostSuspectFirst => [.. cells.OrderBy(i => worst[i] is null).ThenByDescending(i => worst[i] ?? 0).ThenBy(i => i)],
            TileReviewOrder.LikelyCleanFirst => [.. cells.OrderBy(i => worst[i] is null).ThenBy(i => worst[i] ?? 0).ThenBy(i => i)],
            _ => [.. cells],
        };
    }
}

/// <summary>
/// A vision screen of an export's truth tiles: <see cref="FileName"/> beside the export, one JSON line per tile, written
/// by the screen script (<c>tools/training-board/screen_tiles.py</c>). It only orders a review; it decides nothing.
/// </summary>
public static class TileScreen
{
    /// <summary>The screen's file name in an export's folder.</summary>
    public const string FileName = "tile-screen.jsonl";

    /// <summary>
    /// The export's screen by tile path (the last line for a tile wins), and how many lines could not be read. No file is
    /// an empty screen.
    /// </summary>
    public static (ImmutableDictionary<string, TileScreenEntry> Entries, int Unreadable) Read(string exportRoot)
    {
        var path = Path.Combine(exportRoot, FileName);
        var entries = ImmutableDictionary.CreateBuilder<string, TileScreenEntry>(StringComparer.Ordinal);
        if (!File.Exists(path))
        {
            return (entries.ToImmutable(), 0);
        }
        var unreadable = 0;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0)
            {
                continue;
            }
            if (ParseLine(line) is { } entry)
            {
                entries[entry.Tile] = entry;
            }
            else
            {
                unreadable++;
            }
        }
        return (entries.ToImmutable(), unreadable);
    }

    /// <summary>One screen line, or null when it is not one (no tile, a score that is not a number in [0, 1]).</summary>
    public static TileScreenEntry? ParseLine(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("tile", out var tile) || tile.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("scores", out var scores) || scores.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            var scoreMap = ImmutableDictionary.CreateBuilder<string, double>(StringComparer.Ordinal);
            foreach (var score in scores.EnumerateObject())
            {
                if (score.Value.ValueKind != JsonValueKind.Number || score.Value.GetDouble() is not (>= 0 and <= 1))
                {
                    return null;
                }
                scoreMap[score.Name] = score.Value.GetDouble();
            }
            var where = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            if (root.TryGetProperty("where", out var places) && places.ValueKind == JsonValueKind.Object)
            {
                foreach (var place in places.EnumerateObject())
                {
                    if (place.Value.ValueKind == JsonValueKind.String)
                    {
                        where[place.Name] = place.Value.GetString() ?? "";
                    }
                }
            }
            return new TileScreenEntry(tile.GetString() ?? "", Text(root, "digest"), Text(root, "model"), scoreMap.ToImmutable(),
                where.ToImmutable(), Text(root, "summary"));
        }
        catch (JsonException)
        {
            return null;
        }

        static string Text(JsonElement root, string name)
            => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    }
}

[JsonSerializable(typeof(TileReviewDocument))]
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal partial class TileReviewJsonContext : JsonSerializerContext;

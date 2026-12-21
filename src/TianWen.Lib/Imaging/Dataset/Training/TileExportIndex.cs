using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace TianWen.Lib.Imaging.Dataset.Training;

/// <summary>
/// One tile of an export's cell: <see cref="Name"/> is what its file is called after the cell's origin
/// (<c>x698_y193_deg002.f16</c> is <c>deg002</c>, a sub is <c>s012</c>), <see cref="Frame"/> the manifest's frame kind
/// (<c>master</c>, <c>halfmaster_a</c>, <c>sub</c>, <c>deg002</c>), <see cref="Tile"/> its path relative to the export
/// with forward slashes.
/// </summary>
public sealed record TileExportFrame(string Name, string Frame, string Tile, int Channels, int TileSize);

/// <summary>A cell of an export: the session it was cut from and its origin on the session's canvas.</summary>
public readonly record struct TileExportCellKey(string SessionId, int CellX, int CellY);

/// <summary>A sidecar beside a tile (<see cref="TileExportIndex.SidecarKinds"/>): its kind and its path relative to the
/// export.</summary>
public readonly record struct TileSidecar(string Kind, string Tile);

/// <summary>
/// An export's <c>tiles-manifest.jsonl</c> (written by <c>DatasetTileExporter</c> and the degradation exporters) read by
/// the fields a viewer needs, its rows grouped into cells by session and origin in the order the manifest first names
/// them. Built for manifests of half a gigabyte: each row keeps two small table indices, not its path. Immutable.
/// </summary>
public sealed class TileExportIndex
{
    /// <summary>The manifest's file name in an export's folder.</summary>
    public const string ManifestFileName = "tiles-manifest.jsonl";

    private const string TileExtension = ".f16";

    /// <summary>The kinds of sidecar a tile may have beside it, each with its extension (the exporters' own
    /// <c>SigmaTileExtension</c>, <c>KeepTileExtension</c>, <c>BigStarTileExtension</c>, <c>CatalogueTileExtension</c>,
    /// <c>PhotoTileExtension</c>, a test holds them equal). A photo has the tile's own channels; the others are one plane. The draw's context (<c>.ctx.f16</c>) is a wider window, not the tile's footprint, and
    /// is not listed.</summary>
    public static ImmutableArray<(string Kind, string Extension)> SidecarKinds { get; } =
        [("sigma", ".sigma.f16"), ("keep", ".keep.f16"), ("bigstar", ".bigstar.f16"), ("catalogue", ".cat.f16"), ("photo", ".photo.f16")];

    // One row, as small as a half-gigabyte manifest needs: the tile's folder and name are indices into tables (a tile
    // that is "<folder>/x{X}_y{Y}_<name>.f16" is rebuilt from them; any other keeps its path whole).
    private readonly record struct Row(int Folder, int Name, int Frame, int Channels, int TileSize, string? WholePath);

    private readonly string[] _sessions;
    private readonly string[] _strings;
    private readonly (int Session, int X, int Y)[] _cells;
    private readonly int[] _cellStart;
    private readonly Row[] _rows;

    private TileExportIndex(string root, string[] sessions, string[] strings, (int, int, int)[] cells, int[] cellStart, Row[] rows)
    {
        Root = root;
        _sessions = sessions;
        _strings = strings;
        _cells = cells;
        _cellStart = cellStart;
        _rows = rows;
    }

    /// <summary>The export's folder.</summary>
    public string Root { get; }

    /// <summary>How many cells the manifest names.</summary>
    public int CellCount => _cells.Length;

    /// <summary>How many rows (tiles) the manifest holds.</summary>
    public int RowCount => _rows.Length;

    /// <summary>The cell at <paramref name="cell"/>.</summary>
    public TileExportCellKey KeyOf(int cell)
    {
        var (session, x, y) = _cells[cell];
        return new TileExportCellKey(_sessions[session], x, y);
    }

    /// <summary>The cell's tiles in the manifest's order.</summary>
    public ImmutableArray<TileExportFrame> FramesOf(int cell)
    {
        var (_, x, y) = _cells[cell];
        var start = _cellStart[cell];
        var end = _cellStart[cell + 1];
        var frames = ImmutableArray.CreateBuilder<TileExportFrame>(end - start);
        for (var i = start; i < end; i++)
        {
            var row = _rows[i];
            var name = _strings[row.Name];
            var tile = row.WholePath ?? $"{_strings[row.Folder]}/x{x.ToString(CultureInfo.InvariantCulture)}_y{y.ToString(CultureInfo.InvariantCulture)}_{name}{TileExtension}";
            frames.Add(new TileExportFrame(name, _strings[row.Frame], tile, row.Channels, row.TileSize));
        }
        return frames.MoveToImmutable();
    }

    /// <summary>Reads <paramref name="root"/>'s manifest, sharing it with a writer that may still be appending to it; a line
    /// that is not a whole row (one being written) is passed over.</summary>
    public static TileExportIndex Read(string root, CancellationToken cancellationToken = default)
    {
        var sessions = new Interner();
        var strings = new Interner();
        var cellOf = new Dictionary<(int, int, int), int>();
        var cells = new List<(int Session, int X, int Y)>();
        var rowsOfCell = new List<List<Row>>();
        var rowCount = 0;
        using var stream = new FileStream(Path.Combine(root, ManifestFileName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            1, FileOptions.SequentialScan);
        var buffer = new byte[1 << 20];
        var carried = 0;
        int read;
        while ((read = stream.Read(buffer, carried, buffer.Length - carried)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var filled = carried + read;
            var span = buffer.AsSpan(0, filled);
            var lastEnd = span.LastIndexOf((byte)'\n');
            if (lastEnd < 0)
            {
                // A row longer than the buffer: grow it and read on.
                if (filled == buffer.Length)
                {
                    Array.Resize(ref buffer, buffer.Length * 2);
                }
                carried = filled;
                continue;
            }
            // Every whole line of this read, the last one up to its own line end.
            var lines = span[..lastEnd];
            while (true)
            {
                var end = lines.IndexOf((byte)'\n');
                var line = end < 0 ? lines : lines[..end];
                if (TryReadRow(line, out var parsed))
                {
                    var key = (sessions.Of(parsed.SessionId), parsed.CellX, parsed.CellY);
                    if (!cellOf.TryGetValue(key, out var cell))
                    {
                        cell = cells.Count;
                        cellOf[key] = cell;
                        cells.Add(key);
                        rowsOfCell.Add([]);
                    }
                    rowsOfCell[cell].Add(Compact(parsed, strings));
                    rowCount++;
                }
                if (end < 0)
                {
                    break;
                }
                lines = lines[(end + 1)..];
            }
            var rest = filled - (lastEnd + 1);
            buffer.AsSpan(lastEnd + 1, rest).CopyTo(buffer);
            carried = rest;
        }
        // What is left without a line end is a row still being written; a whole one would end with its newline.

        var rows = new Row[rowCount];
        var cellStart = new int[cells.Count + 1];
        var at = 0;
        for (var c = 0; c < cells.Count; c++)
        {
            cellStart[c] = at;
            rowsOfCell[c].CopyTo(rows, at);
            at += rowsOfCell[c].Count;
        }
        cellStart[cells.Count] = at;
        return new TileExportIndex(root, sessions.ToArray(), strings.ToArray(), [.. cells], cellStart, rows);
    }

    /// <summary>
    /// How many cells <paramref name="root"/>'s manifest has truths for, counted without building the index: the whole rows whose
    /// frame is <c>master</c> (each cell's truth; <c>halfmaster_a</c> is not one). For a page that lists many exports and
    /// opens none (the training board's review totals); <see cref="Read"/>'s <see cref="CellCount"/> is the exact count where
    /// a cell has more than one master row or none.
    /// </summary>
    public static int CountMasterRows(string root, CancellationToken cancellationToken = default)
    {
        ReadOnlySpan<byte> master = "\"Frame\":\"master\""u8;
        using var stream = new FileStream(Path.Combine(root, ManifestFileName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            1, FileOptions.SequentialScan);
        var buffer = new byte[1 << 20];
        var carried = 0;
        var count = 0;
        int read;
        while ((read = stream.Read(buffer, carried, buffer.Length - carried)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var filled = carried + read;
            var span = buffer.AsSpan(0, filled);
            var lastEnd = span.LastIndexOf((byte)'\n');
            if (lastEnd < 0)
            {
                if (filled == buffer.Length)
                {
                    Array.Resize(ref buffer, buffer.Length * 2);
                }
                carried = filled;
                continue;
            }
            // Only whole lines count: what follows the last line end is a row still being written.
            var lines = span[..lastEnd];
            while (true)
            {
                var end = lines.IndexOf((byte)'\n');
                var line = end < 0 ? lines : lines[..end];
                if (line.IndexOf(master) >= 0)
                {
                    count++;
                }
                if (end < 0)
                {
                    break;
                }
                lines = lines[(end + 1)..];
            }
            var rest = filled - (lastEnd + 1);
            buffer.AsSpan(lastEnd + 1, rest).CopyTo(buffer);
            carried = rest;
        }
        return count;
    }

    private readonly record struct ParsedRow(string Tile, string SessionId, string Frame, int CellX, int CellY, int TileSize, int Channels);

    // Reads the fields a viewer needs and skips the rest (stretch and noise arrays among them) without building them.
    private static bool TryReadRow(ReadOnlySpan<byte> line, out ParsedRow row)
    {
        row = default;
        if (line.IsEmpty || line.IndexOfAnyExcept((byte)' ', (byte)'\r', (byte)'\t') < 0)
        {
            return false;
        }
        string? tile = null, session = null, frame = null;
        int x = 0, y = 0, size = 0, channels = 0;
        try
        {
            var reader = new Utf8JsonReader(line);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals("Tile"u8)) { reader.Read(); tile = reader.GetString(); }
                else if (reader.ValueTextEquals("SessionId"u8)) { reader.Read(); session = reader.GetString(); }
                else if (reader.ValueTextEquals("Frame"u8)) { reader.Read(); frame = reader.GetString(); }
                else if (reader.ValueTextEquals("CellX"u8)) { reader.Read(); x = reader.GetInt32(); }
                else if (reader.ValueTextEquals("CellY"u8)) { reader.Read(); y = reader.GetInt32(); }
                else if (reader.ValueTextEquals("TileSize"u8)) { reader.Read(); size = reader.GetInt32(); }
                else if (reader.ValueTextEquals("Channels"u8)) { reader.Read(); channels = reader.GetInt32(); }
                else
                {
                    reader.Read();
                    reader.Skip();
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        if (tile is null || session is null || frame is null || size <= 0 || channels <= 0)
        {
            return false;
        }
        row = new ParsedRow(tile, session, frame, x, y, size, channels);
        return true;
    }

    private static Row Compact(ParsedRow row, Interner strings)
    {
        var slash = row.Tile.LastIndexOf('/');
        var prefix = $"x{row.CellX.ToString(CultureInfo.InvariantCulture)}_y{row.CellY.ToString(CultureInfo.InvariantCulture)}_";
        var file = slash < 0 ? row.Tile : row.Tile[(slash + 1)..];
        if (slash > 0 && file.StartsWith(prefix, StringComparison.Ordinal) && file.EndsWith(TileExtension, StringComparison.Ordinal)
            && file.Length > prefix.Length + TileExtension.Length)
        {
            var name = file[prefix.Length..^TileExtension.Length];
            return new Row(strings.Of(row.Tile[..slash]), strings.Of(name), strings.Of(row.Frame), row.Channels, row.TileSize, null);
        }
        return new Row(0, strings.Of(NameOf(row.Tile)), strings.Of(row.Frame), row.Channels, row.TileSize, row.Tile);
    }

    // Strings a manifest repeats on every row (sessions, folders, frame names) kept once.
    private sealed class Interner
    {
        private readonly Dictionary<string, int> _index = new(StringComparer.Ordinal);
        private readonly List<string> _values = [];

        public int Of(string value)
        {
            if (!_index.TryGetValue(value, out var id))
            {
                id = _values.Count;
                _index[value] = id;
                _values.Add(value);
            }
            return id;
        }

        public string[] ToArray() => [.. _values];
    }

    /// <summary>A tile's name after its cell's origin: <c>tiles/s/x698_y193_deg002.f16</c> is <c>deg002</c>; a path that does
    /// not follow the exporters' naming gives its file name without <c>.f16</c>.</summary>
    public static string NameOf(string tile)
    {
        var file = tile[(tile.LastIndexOf('/') + 1)..];
        if (file.EndsWith(TileExtension, StringComparison.Ordinal))
        {
            file = file[..^TileExtension.Length];
        }
        // x{X}_y{Y}_{name}: the name is what follows the second underscore when the first two parts are the origin.
        var first = file.IndexOf('_');
        var second = first < 0 ? -1 : file.IndexOf('_', first + 1);
        if (first > 1 && second > first + 2 && file[0] == 'x' && file[first + 1] == 'y'
            && IsDigits(file.AsSpan(1, first - 1)) && IsDigits(file.AsSpan(first + 2, second - first - 2)))
        {
            return file[(second + 1)..];
        }
        return file;
    }

    private static bool IsDigits(ReadOnlySpan<char> text)
    {
        var digits = text.Length > 0 && text[0] == '-' ? text[1..] : text;
        return !digits.IsEmpty && !digits.ContainsAnyExceptInRange('0', '9');
    }

    /// <summary>The sidecars that exist beside <paramref name="tile"/> in the export at <paramref name="root"/>.</summary>
    public static ImmutableArray<TileSidecar> SidecarsOf(string root, string tile)
    {
        if (!tile.EndsWith(TileExtension, StringComparison.Ordinal))
        {
            return [];
        }
        var stem = tile[..^TileExtension.Length];
        var found = ImmutableArray.CreateBuilder<TileSidecar>();
        foreach (var (kind, extension) in SidecarKinds)
        {
            var sidecar = stem + extension;
            if (File.Exists(Path.Combine(root, sidecar)))
            {
                found.Add(new TileSidecar(kind, sidecar));
            }
        }
        return found.ToImmutable();
    }
}

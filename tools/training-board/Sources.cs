using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text.Json;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Dataset.Training;
using TianWen.Lib.Imaging.StarRemoval;

namespace TrainingBoard;

/// <summary>How the page should map a frame's values to grey: an image is already stretched into [0, 1], a mask is 0 or 1,
/// a plane (noise, catalogue, big-star) is shown between its own low and high percentiles.</summary>
internal enum FrameDisplay
{
    Image,
    Mask,
    Plane,
}

/// <summary>One frame of a cell the page can ask for: its id in the tile route, its label, its group and its shape.</summary>
internal sealed record FrameInfo(string Id, string Label, string Group, int Channels, int Width, int Height, FrameDisplay Display);

/// <summary>A cell of a source: its index, the session it was cut from, its origin, and a short label for the grid.</summary>
internal sealed record CellInfo(int Index, string Session, int X, int Y, string? Label);

/// <summary>Values <c>[channel, row, column]</c> as float32, with their shape.</summary>
internal sealed record TileData(float[] Values, int Channels, int Width, int Height);

/// <summary>A thumbnail's two frames and their labels: the left half from <see cref="Left"/>, the right from
/// <see cref="Right"/>; with no left, the right frame whole.</summary>
internal readonly record struct ThumbPair(string? Left, string? LeftLabel, string Right, string RightLabel);

/// <summary>The catalogue planes' names, in <see cref="CataloguePlanes"/>' channel order.</summary>
internal static class CataloguePlaneNames
{
    public static readonly string[] Names = ["solved", "stars", "galaxies", "nebulae"];
}

/// <summary>A source opened for reading cells: a cache, an export or an eval set.</summary>
internal abstract class OpenedSource : IDisposable
{
    public abstract int CellCount { get; }

    public abstract CellInfo Cell(int cell);

    public abstract ImmutableArray<FrameInfo> Frames(int cell);

    /// <summary>The frame, or null when the cell has no such frame.</summary>
    public abstract TileData? Read(int cell, string frameId);

    /// <summary>What a thumbnail shows: the input on the left and what it is compared with on the right, or the right
    /// alone when the cell has no input.</summary>
    public abstract ThumbPair ThumbFrames(int cell);

    public virtual void Dispose()
    {
    }

    protected static float[] ToFloats(ReadOnlySpan<Half> halves)
    {
        var values = new float[halves.Length];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = (float)halves[i];
        }
        return values;
    }

    protected static float[] ToFloats(ReadOnlySpan<byte> bytes)
    {
        var values = new float[bytes.Length];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = bytes[i];
        }
        return values;
    }

    // One plane of a [channels, side, side] block.
    protected static float[] Plane(float[] values, int plane, int side) => values.AsSpan(plane * side * side, side * side).ToArray();
}

/// <summary>A trainer's cache with what lies beside it: its noise planes and masks, packed masks and teachers made over it.</summary>
internal sealed class CacheSource(TeacherCache cache, ImmutableArray<PackedKeepMasks> keeps, ImmutableArray<TeacherOutputs> teachers, TruthFinding truth) : OpenedSource
{
    private const int Tile = TeacherCache.Tile;
    private const int SubSlots = 8;

    public override int CellCount => cache.Cells;

    public override CellInfo Cell(int cell)
    {
        var key = cache.Keys[cell];
        return new CellInfo(cell, key.Session, key.X, key.Y, cell < cache.TrainCells ? null : "held out");
    }

    private IEnumerable<int> SlotsOf(int cell)
    {
        yield return 0;
        for (var slot = 1; slot <= Math.Min(cache.Draws, SubSlots) && slot < cache.Slots; slot++)
        {
            yield return slot;
        }
        if (cache.Slots > SubSlots + 2 && cache.HalvesAt is { IsDefaultOrEmpty: false } halves && halves[cell])
        {
            yield return SubSlots + 1;
            yield return SubSlots + 2;
        }
    }

    // The short name, for a mask's label ("sigma: draw 1").
    private string SlotLabel(int slot) => slot switch
    {
        0 => cache.Injected ? "truth (slot 0)" : "master (slot 0)",
        SubSlots + 1 => "half-master A",
        SubSlots + 2 => "half-master B",
        _ => cache.Injected ? $"draw {slot}" : $"sub {slot}",
    };

    // A frame's label says what it is made of (TruthFinding): a cache records its draws, not its truth's sky.
    private string FrameLabel(int slot) => slot switch
    {
        0 when cache.Injected => $"{truth.TruthLabel} (slot 0)",
        > 0 and <= SubSlots when cache.Injected => truth.DrawLabel(slot),
        > 0 and <= SubSlots => $"sub {slot} (real frame)",
        _ => SlotLabel(slot),
    };

    public override ImmutableArray<FrameInfo> Frames(int cell)
    {
        var frames = ImmutableArray.CreateBuilder<FrameInfo>();
        var slots = SlotsOf(cell).ToArray();
        foreach (var slot in slots)
        {
            frames.Add(new FrameInfo($"s{slot}", FrameLabel(slot), "frames", cache.Channels, Tile, Tile, FrameDisplay.Image));
        }
        for (var t = 0; t < teachers.Length; t++)
        {
            for (var draw = 0; draw < teachers[t].Draws; draw++)
            {
                var whose = teachers.Length > 1 ? $" ({Path.GetFileName(teachers[t].Folder)})" : "";
                frames.Add(new FrameInfo($"t{t}-{draw}", $"teacher on draw {draw + 1}{whose}", "teacher", teachers[t].Channels, Tile, Tile, FrameDisplay.Image));
            }
        }
        if (cache.HasSigma)
        {
            foreach (var slot in slots)
            {
                frames.Add(new FrameInfo($"g{slot}", $"sigma: {SlotLabel(slot)}", "masks", 1, Tile, Tile, FrameDisplay.Plane));
            }
        }
        for (var draw = 0; draw < cache.KeepDraws; draw++)
        {
            frames.Add(new FrameInfo($"k{draw}", $"keep: draw {draw + 1}", "masks", 1, Tile, Tile, FrameDisplay.Mask));
        }
        for (var p = 0; p < keeps.Length; p++)
        {
            for (var draw = 0; draw < keeps[p].Draws; draw++)
            {
                // Copies of one mask file sit in several rounds' folders, so each is named by its folder too.
                var stem = Path.GetFileName(keeps[p].Path)[..^PackedKeepMasks.Extension.Length];
                var folder = Path.GetFileName(Path.GetDirectoryName(keeps[p].Path)) ?? "";
                frames.Add(new FrameInfo($"p{p}-{draw}", $"keep {folder}/{stem}: draw {draw + 1}", "masks", 1, Tile, Tile, FrameDisplay.Mask));
            }
        }
        for (var draw = 0; draw < cache.CatalogueDraws; draw++)
        {
            for (var plane = 0; plane < CataloguePlanes.Channels; plane++)
            {
                frames.Add(new FrameInfo($"c{draw}-{plane}", $"catalogue {CataloguePlaneNames.Names[plane]}: draw {draw + 1}", "catalogue", 1, Tile, Tile, FrameDisplay.Mask));
            }
        }
        return frames.ToImmutable();
    }

    public override TileData? Read(int cell, string frameId)
    {
        if (frameId.Length < 2 || !int.TryParse(frameId.AsSpan(1).ToString().Split('-')[0], out var a))
        {
            return null;
        }
        var b = frameId.Contains('-') && int.TryParse(frameId[(frameId.IndexOf('-') + 1)..], out var second) ? second : -1;
        switch (frameId[0])
        {
            case 's' when SlotsOf(cell).Contains(a):
                return new TileData(ToFloats(cache.ReadSlot(cell, a)), cache.Channels, Tile, Tile);
            case 'g' when SlotsOf(cell).Contains(a) && cache.ReadSigma(cell, a) is { } sigma:
                return new TileData(ToFloats(sigma), 1, Tile, Tile);
            case 'k' when cache.ReadKeep(cell, a) is { } keep:
                return new TileData(ToFloats(keep), 1, Tile, Tile);
            case 'p' when a < keeps.Length && b >= 0 && b < keeps[a].Draws:
                return new TileData(ToFloats(keeps[a].Read(cell, b)), 1, Tile, Tile);
            case 't' when a < teachers.Length && b >= 0 && b < teachers[a].Draws:
                return new TileData(ToFloats(teachers[a].Read(cell, b)), teachers[a].Channels, Tile, Tile);
            case 'c' when b is >= 0 and < CataloguePlanes.Channels && cache.ReadCatalogue(cell, a) is { } planes:
                return new TileData(Plane(ToFloats(planes), b, Tile), 1, Tile, Tile);
            default:
                return null;
        }
    }

    // Draw 1 beside the truth; a cache with no draw shows its truth alone.
    public override ThumbPair ThumbFrames(int cell)
        => cache.Draws >= 1 && cache.Slots > 1 ? new ThumbPair("s1", cache.Injected ? "draw 1" : "sub 1", "s0", "truth") : new ThumbPair(null, null, "s0", "truth");

    public override void Dispose()
    {
        cache.Dispose();
        foreach (var keep in keeps)
        {
            keep.Dispose();
        }
        foreach (var teacher in teachers)
        {
            teacher.Dispose();
        }
    }
}

/// <summary>An export read through its manifest; each tile and sidecar is its own file, read when asked for.</summary>
internal sealed class ExportSource(TileExportIndex index, ImmutableArray<BoardRoot> roots, TruthFinding truth) : OpenedSource
{
    public override int CellCount => index.CellCount;

    public override CellInfo Cell(int cell)
    {
        var key = index.KeyOf(cell);
        return new CellInfo(cell, key.SessionId, key.CellX, key.CellY, null);
    }

    public override ImmutableArray<FrameInfo> Frames(int cell)
    {
        var frames = ImmutableArray.CreateBuilder<FrameInfo>();
        var tiles = index.FramesOf(cell);
        for (var i = 0; i < tiles.Length; i++)
        {
            frames.Add(new FrameInfo($"f{i}", FrameLabels.OfExportFrame(tiles[i].Name, truth), "frames", tiles[i].Channels, tiles[i].TileSize, tiles[i].TileSize, FrameDisplay.Image));
        }
        for (var i = 0; i < tiles.Length; i++)
        {
            foreach (var sidecar in TileExportIndex.SidecarsOf(index.Root, tiles[i].Tile))
            {
                var size = tiles[i].TileSize;
                if (sidecar.Kind == "photo")
                {
                    frames.Add(new FrameInfo($"f{i}-photo", FrameLabels.Photo, "frames", tiles[i].Channels, size, size, FrameDisplay.Image));
                }
                else if (sidecar.Kind == "catalogue")
                {
                    for (var plane = 0; plane < CataloguePlanes.Channels; plane++)
                    {
                        frames.Add(new FrameInfo($"f{i}-catalogue-{plane}", $"catalogue {CataloguePlaneNames.Names[plane]}: {tiles[i].Name}", "catalogue", 1, size, size, FrameDisplay.Mask));
                    }
                }
                else
                {
                    frames.Add(new FrameInfo($"f{i}-{sidecar.Kind}", $"{sidecar.Kind}: {tiles[i].Name}", "masks", 1, size, size,
                        sidecar.Kind == "keep" ? FrameDisplay.Mask : FrameDisplay.Plane));
                }
            }
        }
        return frames.ToImmutable();
    }

    public override TileData? Read(int cell, string frameId)
    {
        var parts = frameId.Split('-');
        if (parts[0].Length < 2 || parts[0][0] != 'f' || !int.TryParse(parts[0].AsSpan(1), out var i))
        {
            return null;
        }
        var tiles = index.FramesOf(cell);
        if ((uint)i >= (uint)tiles.Length)
        {
            return null;
        }
        var tile = tiles[i];
        var size = tile.TileSize;
        if (parts.Length == 1)
        {
            return TileFiles.Read(roots, Path.Combine(index.Root, tile.Tile), tile.Channels, size);
        }
        var kind = parts[1];
        var sidecar = TileExportIndex.SidecarsOf(index.Root, tile.Tile).FirstOrDefault(s => s.Kind == kind);
        if (sidecar.Tile is null)
        {
            return null;
        }
        var path = Path.Combine(index.Root, sidecar.Tile);
        if (kind == "photo")
        {
            return TileFiles.Read(roots, path, tile.Channels, size);
        }
        if (kind == "catalogue")
        {
            return parts.Length == 3 && int.TryParse(parts[2], out var plane) && plane is >= 0 and < CataloguePlanes.Channels
                && TileFiles.Read(roots, path, CataloguePlanes.Channels, size) is { } planes
                ? new TileData(Plane(planes.Values, plane, size), 1, size, size)
                : null;
        }
        return TileFiles.Read(roots, path, 1, size);
    }

    /// <summary>The export's folder.</summary>
    public string Root => index.Root;

    /// <summary>The cell's session and origin.</summary>
    public TileExportCellKey KeyOf(int cell) => index.KeyOf(cell);

    /// <summary>The cell's truth (its master frame) and its first draw (or sub), by their index among its frames.</summary>
    public (int? Master, int? Input) TruthAndInput(int cell)
    {
        var tiles = index.FramesOf(cell);
        int? master = null, input = null;
        for (var i = 0; i < tiles.Length; i++)
        {
            if (tiles[i].Frame == "master")
            {
                master ??= i;
            }
            else if (input is null && (tiles[i].Name.StartsWith("deg", StringComparison.Ordinal) || tiles[i].Frame == "sub"))
            {
                input = i;
            }
        }
        return (master, input);
    }

    /// <summary>The truth tile's path relative to the export (forward slashes), as a screen line names it; null with no
    /// master.</summary>
    public string? TruthTile(int cell) => TruthAndInput(cell).Master is { } m ? index.FramesOf(cell)[m].Tile : null;

    /// <summary>The frame id of the truth's photo (the stacked master at the cell, <c>--photo-tiles</c>), or null when the
    /// export wrote none.</summary>
    public string? PhotoFrame(int cell)
        => TruthAndInput(cell).Master is { } m && TileExportIndex.SidecarsOf(index.Root, index.FramesOf(cell)[m].Tile).Any(s => s.Kind == "photo")
            ? $"f{m}-photo"
            : null;

    /// <summary>The truth tile's full path, when it lies inside a root; null with no master or one outside them.</summary>
    public string? TruthPath(int cell) => TruthTile(cell) is { } tile ? BoardRoots.Inside(roots, Path.Combine(index.Root, tile)) : null;

    // The first draw (or sub) beside the master it is compared with; with no master, the first frame alone.
    public override ThumbPair ThumbFrames(int cell)
    {
        var tiles = index.FramesOf(cell);
        var (master, input) = TruthAndInput(cell);
        if (master is not { } m)
        {
            return new ThumbPair(null, null, "f0", tiles.IsEmpty ? "" : tiles[0].Name);
        }
        return input is { } d
            ? new ThumbPair($"f{d}", tiles[d].Frame == "sub" ? "sub 1" : "draw 1", $"f{m}", "master")
            : new ThumbPair(null, null, $"f{m}", "master");
    }
}

/// <summary>An eval set: each line of <c>outputs.jsonl</c> is a cell, the model's output beside its input from the export
/// the report names, the clean tile of the same cell when the export holds one, and the input's noise plane and mask.</summary>
internal sealed class EvalSource(string folder, string exportRoot, ImmutableArray<(string Tile, string Output)> rows, ImmutableArray<BoardRoot> roots) : OpenedSource
{
    private const int Size = TeacherCache.Tile;

    public static EvalSource Open(string folder, string exportRoot, ImmutableArray<BoardRoot> roots)
    {
        var rows = ImmutableArray.CreateBuilder<(string, string)>();
        using var stream = new FileStream(Path.Combine(folder, "outputs.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0)
            {
                continue;
            }
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("Tile", out var tile) && tile.GetString() is { } t
                    && doc.RootElement.TryGetProperty("Output", out var output) && output.GetString() is { } o)
                {
                    rows.Add((t, o));
                }
            }
            catch (JsonException)
            {
                // A line still being written.
            }
        }
        return new EvalSource(folder, exportRoot, rows.ToImmutable(), roots);
    }

    public override int CellCount => rows.Length;

    public override CellInfo Cell(int cell)
    {
        var tile = rows[cell].Tile;
        var name = TileExportIndex.NameOf(tile);
        var session = Path.GetFileName(Path.GetDirectoryName(tile.Replace('/', Path.DirectorySeparatorChar)) ?? "") ?? "";
        var origin = OriginOf(Path.GetFileName(tile));
        return new CellInfo(cell, session, origin.X, origin.Y, name);
    }

    private static (int X, int Y) OriginOf(string file)
    {
        // x698_y193_deg002.f16
        var parts = file.Split('_');
        return parts.Length >= 2 && parts[0].StartsWith('x') && parts[1].StartsWith('y')
            && int.TryParse(parts[0].AsSpan(1), out var x) && int.TryParse(parts[1].AsSpan(1), out var y) ? (x, y) : (0, 0);
    }

    private string Input(int cell) => Path.Combine(exportRoot, rows[cell].Tile);

    private string? Truth(int cell)
    {
        var tile = rows[cell].Tile;
        var name = TileExportIndex.NameOf(tile);
        var file = Path.GetFileName(tile);
        if (name == "master" || !file.EndsWith("_" + name + ".f16", StringComparison.Ordinal))
        {
            return null;
        }
        var master = Path.Combine(exportRoot, Path.GetDirectoryName(tile) ?? "", file[..^(name.Length + 4)] + "master.f16");
        return File.Exists(master) ? master : null;
    }

    private static int ChannelsOf(string path)
    {
        var info = new FileInfo(path);
        return info.Exists && info.Length % (2L * Size * Size) == 0 ? (int)(info.Length / (2L * Size * Size)) : 0;
    }

    public override ImmutableArray<FrameInfo> Frames(int cell)
    {
        var frames = ImmutableArray.CreateBuilder<FrameInfo>();
        if (ChannelsOf(Input(cell)) is var inC and > 0)
        {
            frames.Add(new FrameInfo("in", "input", "frames", inC, Size, Size, FrameDisplay.Image));
        }
        if (ChannelsOf(Path.Combine(folder, rows[cell].Output)) is var outC and > 0)
        {
            frames.Add(new FrameInfo("out", "output", "frames", outC, Size, Size, FrameDisplay.Image));
        }
        if (Truth(cell) is { } truth && ChannelsOf(truth) is var trueC and > 0)
        {
            frames.Add(new FrameInfo("truth", "clean (master)", "frames", trueC, Size, Size, FrameDisplay.Image));
        }
        foreach (var sidecar in TileExportIndex.SidecarsOf(exportRoot, rows[cell].Tile))
        {
            if (sidecar.Kind is "sigma" or "keep")
            {
                frames.Add(new FrameInfo("in-" + sidecar.Kind, $"{sidecar.Kind}: input", "masks", 1, Size, Size,
                    sidecar.Kind == "keep" ? FrameDisplay.Mask : FrameDisplay.Plane));
            }
        }
        return frames.ToImmutable();
    }

    public override TileData? Read(int cell, string frameId)
    {
        switch (frameId)
        {
            case "in":
                return TileFiles.Read(roots, Input(cell), ChannelsOf(Input(cell)), Size);
            case "out":
                var output = Path.Combine(folder, rows[cell].Output);
                return TileFiles.Read(roots, output, ChannelsOf(output), Size);
            case "truth" when Truth(cell) is { } truth:
                return TileFiles.Read(roots, truth, ChannelsOf(truth), Size);
            case "in-sigma" or "in-keep":
                var kind = frameId[3..];
                var sidecar = TileExportIndex.SidecarsOf(exportRoot, rows[cell].Tile).FirstOrDefault(s => s.Kind == kind);
                return sidecar.Tile is null ? null : TileFiles.Read(roots, Path.Combine(exportRoot, sidecar.Tile), 1, Size);
            default:
                return null;
        }
    }

    // An input export outside the roots (or gone) leaves the output alone, whole and labelled as such, never under split labels.
    public override ThumbPair ThumbFrames(int cell)
        => BoardRoots.Inside(roots, Input(cell)) is { } full && File.Exists(full)
            ? new("in", "input", "out", "output")
            : new(null, null, "out", "output");
}

/// <summary>The frame labels every view shares: what each frame is made of, in words (owner, 2026-12-21).</summary>
internal static class FrameLabels
{
    /// <summary>The stacked master at the cell, as the export wrote it beside the truth (<c>--photo-tiles</c>).</summary>
    public const string Photo = "photo (stacked master)";

    /// <summary>The stacked master at the cell as the board cut it from the bake, through a stretch of the board's own.</summary>
    public static string PhotoFromBake(BakeMaster master, PhotoBlackPoint rule)
        => $"photo (stacked master, the board's own stretch; {SessionPhotos.Describe(master, rule)})";

    /// <summary>The plate thumbnail's caption: the whole stacked master, small, with the cell marked.</summary>
    public static string PlateFromBake(BakeMaster master, PhotoBlackPoint rule)
        => $"the whole stacked master, the board's own stretch ({SessionPhotos.Describe(master, rule)})";

    /// <summary>
    /// An export's frame by its manifest name: its truth (master) and draws (deg000, ...) in words, the name kept after it in
    /// brackets; a bake's master is the photo itself. A name this does not know is shown as it is.
    /// </summary>
    public static string OfExportFrame(string name, TruthFinding truth)
    {
        if (name == "master")
        {
            return truth.Sky switch
            {
                TruthSky.Photo when truth.Draws == DrawKind.RealSubs => Photo,
                TruthSky.NotRecorded => name,
                _ => $"{truth.TruthLabel} [{name}]",
            };
        }
        if (truth.Draws is not (DrawKind.NotRecorded or DrawKind.RealSubs) && name.StartsWith("deg", StringComparison.Ordinal)
            && int.TryParse(name.AsSpan(3), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var draw))
        {
            return $"{truth.DrawLabel(draw + 1)} [{name}]";
        }
        return truth.Draws == DrawKind.RealSubs ? $"{name} (real frame)" : name;
    }
}

/// <summary>Reads a tile file: raw little-endian fp16, <c>[channel, row, column]</c>, only inside a root, only whole.</summary>
internal static class TileFiles
{
    public static TileData? Read(ImmutableArray<BoardRoot> roots, string path, int channels, int size)
    {
        if (channels <= 0 || BoardRoots.Inside(roots, path) is not { } full)
        {
            return null;
        }
        var expected = 2L * channels * size * size;
        var info = new FileInfo(full);
        if (!info.Exists || info.Length != expected)
        {
            return null;
        }
        var bytes = new byte[expected];
        using (var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            stream.ReadExactly(bytes);
        }
        var halves = MemoryMarshal.Cast<byte, Half>(bytes);
        var values = new float[halves.Length];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = (float)halves[i];
        }
        return new TileData(values, channels, size, size);
    }
}

/// <summary>
/// The sources the page has opened, kept open while their stamp holds so a grid of thumbnails does not parse a cache's meta
/// once per cell. A source whose files changed, or that nobody asked for in ten minutes, is retired: dropped from the map
/// at once and disposed two sweeps later, so a request that was reading it finishes first.
/// </summary>
internal sealed class OpenedSources(ImmutableArray<BoardRoot> roots, TimeProvider time, ILogger<OpenedSources> logger)
{
    private static readonly TimeSpan IdleFor = TimeSpan.FromMinutes(10);

    private sealed class Slot(SourceEntry entry, Lazy<OpenedSource> source)
    {
        public SourceEntry Entry { get; } = entry;
        public Lazy<OpenedSource> Source { get; } = source;
        public long LastUsed;
    }

    private readonly ConcurrentDictionary<string, Slot> _open = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<(OpenedSource Source, int Sweeps)> _retired = new();

    /// <summary>The source, opened now or before; an export's manifest is read on its first open.</summary>
    public OpenedSource Open(SourceEntry entry, IndexSnapshot snapshot)
    {
        var slot = _open.GetOrAdd(entry.Id, _ => new Slot(entry, new Lazy<OpenedSource>(() => Create(entry, snapshot), LazyThreadSafetyMode.ExecutionAndPublication)));
        if (slot.Entry.Stamp != entry.Stamp && _open.TryRemove(new KeyValuePair<string, Slot>(entry.Id, slot)))
        {
            Retire(slot);
            return Open(entry, snapshot);
        }
        Interlocked.Exchange(ref slot.LastUsed, time.GetTimestamp());
        try
        {
            return slot.Source.Value;
        }
        catch
        {
            // A source that failed to open is asked again next time, not remembered as failed.
            _open.TryRemove(new KeyValuePair<string, Slot>(entry.Id, slot));
            throw;
        }
    }

    /// <summary>A source's cell count once it has been opened, for the list.</summary>
    public int? KnownCells(string id) => _open.TryGetValue(id, out var slot) && slot.Source.IsValueCreated ? slot.Source.Value.CellCount : null;

    private OpenedSource Create(SourceEntry entry, IndexSnapshot snapshot)
    {
        switch (entry.Kind)
        {
            case SourceKind.Cache:
                var cache = TeacherCache.Open(entry.Folder);
                var keeps = ImmutableArray.CreateBuilder<PackedKeepMasks>();
                var parent = Path.GetDirectoryName(entry.Folder) ?? "";
                foreach (var keep in snapshot.Keeps.Where(k => k.KeysSha256 == cache.KeysSha256)
                    .OrderBy(k => string.Equals(Path.GetDirectoryName(k.Path), parent, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(k => k.Path, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        var masks = PackedKeepMasks.Open(keep.Path);
                        if (masks.IsFor(cache))
                        {
                            keeps.Add(masks);
                        }
                        else
                        {
                            masks.Dispose();
                        }
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
                    {
                        logger.LogWarning("{Keep}: {Message}", keep.Path, ex.Message);
                    }
                }
                var teachers = ImmutableArray.CreateBuilder<TeacherOutputs>();
                foreach (var teacher in snapshot.Teachers.Where(t => t.CacheMetaSha256 == cache.MetaSha256))
                {
                    try
                    {
                        var outputs = TeacherOutputs.Open(teacher.Folder);
                        if (outputs.IsFor(cache))
                        {
                            teachers.Add(outputs);
                        }
                        else
                        {
                            outputs.Dispose();
                        }
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
                    {
                        logger.LogWarning("{Teacher}: {Message}", teacher.Folder, ex.Message);
                    }
                }
                return new CacheSource(cache, keeps.ToImmutable(), teachers.ToImmutable(), entry.Truth);
            case SourceKind.Export:
                var started = time.GetTimestamp();
                var index = TileExportIndex.Read(entry.Folder);
                logger.LogInformation("read {Manifest}: {Rows} rows in {Cells} cells in {Seconds:F1} s", entry.Folder, index.RowCount, index.CellCount,
                    time.GetElapsedTime(started).TotalSeconds);
                return new ExportSource(index, roots, entry.Truth);
            case SourceKind.Eval when entry.ExportRoot is { } exportRoot:
                return EvalSource.Open(entry.Folder, exportRoot, roots);
            default:
                throw new InvalidDataException($"{entry.Folder}: its report names no export to read the inputs from");
        }
    }

    /// <summary>Retires what changed or sat idle, and disposes what was retired two sweeps ago.</summary>
    public void Sweep(IndexSnapshot snapshot)
    {
        var count = _retired.Count;
        for (var i = 0; i < count && _retired.TryDequeue(out var retired); i++)
        {
            if (retired.Sweeps >= 1)
            {
                retired.Source.Dispose();
            }
            else
            {
                _retired.Enqueue((retired.Source, retired.Sweeps + 1));
            }
        }
        foreach (var (id, slot) in _open)
        {
            var current = snapshot.Source(id);
            if (current is null || current.Stamp != slot.Entry.Stamp || time.GetElapsedTime(Interlocked.Read(ref slot.LastUsed)) > IdleFor)
            {
                if (_open.TryRemove(new KeyValuePair<string, Slot>(id, slot)))
                {
                    Retire(slot);
                }
            }
        }
    }

    private void Retire(Slot slot)
    {
        if (slot.Source.IsValueCreated)
        {
            _retired.Enqueue((slot.Source.Value, 0));
        }
    }
}

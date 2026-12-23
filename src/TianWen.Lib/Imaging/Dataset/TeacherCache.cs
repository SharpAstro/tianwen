using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TianWen.Lib.Imaging.StarRemoval;

using TianWen.Lib.IO;

namespace TianWen.Lib.Imaging.Dataset;

/// <summary>One cell of a trainer's cache: the session it was cut from and its frame origin.</summary>
public readonly record struct TeacherCacheKey(string Session, int X, int Y);

/// <summary>
/// The black point's rule a cache's <c>meta.json</c> records for its tiles' stretch, as <c>n2n_smoke.py --prepare</c> took it
/// from its export: a depth in sky-noise sigma under each channel's median (<see cref="Sigma"/>, #2309), a quantile of its
/// pixels (<see cref="Quantile"/>, R11), or both, the depth then bounded by the quantile
/// (<see cref="Image.TryBoundedSkyNoiseBlackPoint"/>, #2870). Neither is each channel's minimum, or a cache made before the
/// settings were recorded.
/// </summary>
/// <param name="Sigma"><c>stretch_black_point_sigma</c>, or null where none is recorded or it is no depth.</param>
/// <param name="Quantile"><c>stretch_black_point_quantile</c>, or null where none is recorded or it is no quantile.</param>
/// <param name="WellCovered"><c>stretch_well_covered</c>: whether the stretch's statistics were read over the frame's
/// well-covered area alone (<see cref="WellCoveredStretch"/>).</param>
public readonly record struct CacheBlackPoint(double? Sigma, double? Quantile, bool WellCovered)
{
    /// <summary>Reads the rule from <paramref name="metaJson"/>, a cache's whole <c>meta.json</c>; nothing recorded where its
    /// root is not an object.</summary>
    /// <exception cref="JsonException">The bytes are not JSON.</exception>
    public static CacheBlackPoint Read(ReadOnlyMemory<byte> metaJson)
    {
        using var doc = JsonDocument.Parse(metaJson);
        var root = doc.RootElement;
        return root.ValueKind != JsonValueKind.Object
            ? default
            : new CacheBlackPoint(
                NumberOf(root, "stretch_black_point_sigma") is { } depth && depth > 0 && double.IsFinite(depth) ? depth : null,
                NumberOf(root, "stretch_black_point_quantile") is { } quantile && quantile > 0 && quantile < 0.5 ? quantile : null,
                root.TryGetProperty("stretch_well_covered", out var area) && area.ValueKind == JsonValueKind.True);
    }

    private static double? NumberOf(JsonElement root, string key)
        => root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
}

/// <summary>
/// A trainer's tile cache (<c>training/denoise/n2n_smoke.py --prepare</c>) read for its meta and, one slot of one cell at a
/// time, its <c>tiles.f16</c> ([cells, slots, channels, 256, 256] float16, little-endian), and beside them each slot's noise
/// plane (<see cref="SigmaFileName"/>) and the draws' loss masks (<see cref="KeepFileName"/>) where the cache holds them.
/// Nothing is ever written to it, and every file is opened with every share, so a trainer preparing or reading the cache
/// is never refused while a reader holds it.
/// </summary>
public sealed class TeacherCache : IDisposable
{
    /// <summary>A tile's edge in pixels: every cache, plane and mask file the trainer writes is 256 by 256.</summary>
    public const int Tile = 256;

    private readonly FileStream? _tiles;
    private readonly FileStream? _catalogue;
    private readonly FileStream? _sigma;
    private readonly FileStream? _keep;

    private TeacherCache(string folder, int cells, int draws, int slots, int channels, int trainCells, TeacherCacheKey[] keys, FileStream? tiles,
        FileStream? catalogue, int catalogueDraws, CacheExtras extras)
    {
        _catalogue = catalogue;
        _sigma = extras.Sigma;
        _keep = extras.Keep;
        KeepDraws = extras.KeepDraws;
        Injected = extras.Injected;
        HalvesAt = extras.Halves;
        MetaSha256 = extras.MetaSha256;
        CatalogueDraws = catalogueDraws;
        Folder = folder;
        Cells = cells;
        Draws = draws;
        Slots = slots;
        Channels = channels;
        TrainCells = trainCells;
        Keys = keys;
        _tiles = tiles;
    }

    public string Folder { get; }

    public int Cells { get; }

    public int Draws { get; }

    public int Slots { get; }

    public int Channels { get; }

    public int TrainCells { get; }

    public TeacherCacheKey[] Keys { get; }

    /// <summary>The draws each cell has star catalogue planes for, or 0 where the cache holds none (or was opened without its tiles).</summary>
    public int CatalogueDraws { get; }

    /// <summary>The cache's cells in their order as one SHA-256 (lower-case hex), see <see cref="KeysDigest"/>.</summary>
    public string KeysSha256 => KeysDigest(Keys);

    /// <summary>SHA-256 (lower-case hex) of <c>meta.json</c>'s bytes: what a teacher made over this cache states
    /// (<see cref="TeacherOutputs.CacheMetaSha256"/>).</summary>
    public string MetaSha256 { get; }

    /// <summary>Whether the sub slots hold injected (degraded) draws of slot 0 rather than real subs.</summary>
    public bool Injected { get; }

    /// <summary>Per cell, whether its half-master slots (9 and 10) hold the half-masters; empty for a cache that states none.</summary>
    public ImmutableArray<bool> HalvesAt { get; }

    /// <summary>Whether <c>sigma.f16</c> (each slot's noise plane) was opened beside the tiles.</summary>
    public bool HasSigma => _sigma is not null;

    /// <summary>The draws each cell has a loss mask for in the cache's own <c>keep.u8</c>, or 0 where it holds none.</summary>
    public int KeepDraws { get; }

    /// <summary>Opens <c>meta.json</c>, and <c>tiles.f16</c> too when <paramref name="withTiles"/>.</summary>
    public static TeacherCache Open(string folder, bool withTiles = true)
    {
        var metaBytes = SharedRead.AllBytes(Path.Combine(folder, "meta.json"));
        using var doc = JsonDocument.Parse(metaBytes);
        var root = doc.RootElement;
        var cells = root.GetProperty("cells").GetInt32();
        var draws = root.TryGetProperty("draws", out var d) ? d.GetInt32() : 1;
        var slots = root.TryGetProperty("slots", out var s) ? s.GetInt32() : 9;
        var channels = root.TryGetProperty("channels", out var c) ? c.GetInt32() : 3;
        var train = root.GetProperty("train_cells").GetInt32();
        var keyArray = root.GetProperty("keys");
        var keys = new TeacherCacheKey[keyArray.GetArrayLength()];
        var i = 0;
        foreach (var k in keyArray.EnumerateArray())
        {
            keys[i++] = new TeacherCacheKey(k[0].GetString() ?? throw new InvalidDataException("a cache key has no session"), k[1].GetInt32(), k[2].GetInt32());
        }
        if (keys.Length != cells)
        {
            throw new InvalidDataException($"{folder}: meta.json states {cells} cells but lists {keys.Length} keys");
        }
        FileStream? tiles = null, catalogue = null;
        var catalogueDraws = 0;
        var extras = new CacheExtras(null, null, 0, root.TryGetProperty("injected", out var inj) && inj.ValueKind == JsonValueKind.True,
            HalvesOf(root, cells), Convert.ToHexStringLower(SHA256.HashData(metaBytes)));
        if (withTiles)
        {
            FileStream? sigma = null, keep = null;
            var keepDraws = 0;
            try
            {
                tiles = new FileStream(Path.Combine(folder, "tiles.f16"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.RandomAccess);
                var cataloguePath = Path.Combine(folder, "catalogue.f16");
                if (root.TryGetProperty("catalogue_draws", out var cd) && cd.ValueKind == JsonValueKind.Number && File.Exists(cataloguePath))
                {
                    catalogueDraws = cd.GetInt32();
                    catalogue = new FileStream(cataloguePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.RandomAccess);
                }
                sigma = OpenSized(root, "sigma_planes", Path.Combine(folder, SigmaFileName), (long)cells * slots * Tile * Tile * 2);
                if (root.TryGetProperty("keep_draws", out var kd) && kd.ValueKind == JsonValueKind.Number && kd.GetInt32() is var draws2 and > 0)
                {
                    keep = OpenSized(root, "keep_planes", Path.Combine(folder, KeepFileName), (long)cells * draws2 * Tile * Tile);
                    keepDraws = keep is null ? 0 : draws2;
                }
                extras = extras with { Sigma = sigma, Keep = keep, KeepDraws = keepDraws };
            }
            catch
            {
                // A later open failed: release what the earlier ones took.
                tiles?.Dispose();
                catalogue?.Dispose();
                sigma?.Dispose();
                keep?.Dispose();
                throw;
            }
        }

        return new TeacherCache(folder, cells, draws, slots, channels, train, keys, tiles, catalogue, catalogueDraws, extras);
    }

    /// <summary>The cache's per-slot noise planes, <c>[cells, slots, 256, 256]</c> fp16, in the plane's units
    /// (<c>StretchedNoise.PlaneScale</c> per stretched sigma).</summary>
    public const string SigmaFileName = "sigma.f16";

    /// <summary>The cache's own loss masks, <c>[cells, keep_draws, 256, 256]</c> uint8, 1 where a pixel counts in the loss
    /// (<c>n2n_smoke.py --prepare-keep</c>).</summary>
    public const string KeepFileName = "keep.u8";

    private sealed record CacheExtras(FileStream? Sigma, FileStream? Keep, int KeepDraws, bool Injected, ImmutableArray<bool> Halves, string MetaSha256);

    private static ImmutableArray<bool> HalvesOf(JsonElement root, int cells)
    {
        if (!root.TryGetProperty("has_halves", out var flags) || flags.ValueKind != JsonValueKind.Array || flags.GetArrayLength() != cells)
        {
            return [];
        }
        var halves = ImmutableArray.CreateBuilder<bool>(cells);
        foreach (var flag in flags.EnumerateArray())
        {
            halves.Add(flag.ValueKind == JsonValueKind.True);
        }
        return halves.MoveToImmutable();
    }

    // A file the meta says the cache holds (its count above zero) and whose size is the one its shape gives; anything else is
    // not opened, so a reader never reads planes that do not line up with the tiles.
    private static FileStream? OpenSized(JsonElement root, string countKey, string path, long expectedBytes)
    {
        if (!root.TryGetProperty(countKey, out var count) || count.ValueKind != JsonValueKind.Number || count.GetInt64() <= 0 || !File.Exists(path))
        {
            return null;
        }
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.RandomAccess);
        if (stream.Length != expectedBytes)
        {
            stream.Dispose();
            return null;
        }
        return stream;
    }

    /// <summary>One slot's noise plane of one cell, <c>[row, column]</c>, or null where the cache holds no planes. A slot
    /// without a plane of its own reads as zeros.</summary>
    public Half[]? ReadSigma(int cell, int slot)
    {
        if (_sigma is null)
        {
            return null;
        }
        if ((uint)cell >= (uint)Cells || (uint)slot >= (uint)Slots)
        {
            throw new ArgumentOutOfRangeException(nameof(cell), $"cell {cell} slot {slot} of {Cells} cells and {Slots} slots");
        }
        return ReadAt(_sigma, (long)cell * Slots + slot, Tile * Tile);
    }

    /// <summary>One draw's loss mask of one cell, <c>[row, column]</c> (1 counts in the loss), or null where the cache holds
    /// no masks for it.</summary>
    public byte[]? ReadKeep(int cell, int draw)
    {
        if (_keep is null || (uint)draw >= (uint)KeepDraws)
        {
            return null;
        }
        if ((uint)cell >= (uint)Cells)
        {
            throw new ArgumentOutOfRangeException(nameof(cell), $"cell {cell} of {Cells}");
        }
        return ReadBytesAt(_keep, (long)cell * KeepDraws + draw, Tile * Tile);
    }

    /// <summary>One slot of one cell, <c>[channel, row, column]</c>, read by its offset (slot 0 is the target, slot 1 the input).</summary>
    public Half[] ReadSlot(int cell, int slot)
    {
        if (_tiles is null)
        {
            throw new InvalidOperationException("the cache was opened without its tiles");
        }
        if ((uint)cell >= (uint)Cells || (uint)slot >= (uint)Slots)
        {
            throw new ArgumentOutOfRangeException(nameof(cell), $"cell {cell} slot {slot} of {Cells} cells and {Slots} slots");
        }
        return ReadAt(_tiles, (long)cell * Slots + slot, Channels * Tile * Tile);
    }

    /// <summary>One draw's star catalogue planes (<see cref="CataloguePlanes.Channels"/> of them), or null where the cache holds none for it.</summary>
    public Half[]? ReadCatalogue(int cell, int draw)
    {
        if (_catalogue is null || (uint)draw >= (uint)CatalogueDraws)
        {
            return null;
        }
        if ((uint)cell >= (uint)Cells)
        {
            throw new ArgumentOutOfRangeException(nameof(cell), $"cell {cell} of {Cells}");
        }
        return ReadAt(_catalogue, (long)cell * CatalogueDraws + draw, CataloguePlanes.Channels * Tile * Tile);
    }

    // By offset and never through the stream's own position, so that cells can be read from several threads.
    internal static Half[] ReadAt(FileStream file, long index, int values)
    {
        var half = new Half[values];
        var bytes = MemoryMarshal.AsBytes(half.AsSpan());
        var offset = index * values * 2L;
        while (bytes.Length > 0)
        {
            var read = RandomAccess.Read(file.SafeFileHandle, bytes, offset);
            if (read <= 0)
            {
                throw new EndOfStreamException($"{file.Name} ends at {file.Length:N0} bytes, inside block {index}");
            }
            offset += read;
            bytes = bytes[read..];
        }
        if (!BitConverter.IsLittleEndian)
        {
            for (var j = 0; j < half.Length; j++)
            {
                half[j] = BitConverter.Int16BitsToHalf(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(BitConverter.HalfToInt16Bits(half[j])));
            }
        }
        return half;
    }

    /// <summary>
    /// SHA-256 (lower-case hex) of the text <c>json.dumps(keys, separators=(",", ":"))</c> writes in Python: a double quote and
    /// a backslash escaped, control characters as Python escapes them, every non-ASCII UTF-16 unit as a lower-case
    /// <c>\uXXXX</c> (so an astral character is a surrogate pair).
    /// </summary>
    public static string KeysDigest(IReadOnlyList<TeacherCacheKey> keys)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(PythonJson(keys))));

    internal static string PythonJson(IReadOnlyList<TeacherCacheKey> keys)
    {
        var sb = new StringBuilder("[");
        for (var i = 0; i < keys.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }
            sb.Append("[\"");
            foreach (var ch in keys[i].Session)
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (ch < 0x20 || ch > 0x7e && ch != 0x7f)
                        {
                            sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(ch);
                        }
                        break;
                }
            }
            sb.Append("\",").Append(keys[i].X.ToString(CultureInfo.InvariantCulture)).Append(',').Append(keys[i].Y.ToString(CultureInfo.InvariantCulture)).Append(']');
        }
        return sb.Append(']').ToString();
    }

    // One block of bytes at index * count, by offset, as ReadAt reads halves.
    internal static byte[] ReadBytesAt(FileStream file, long index, int count)
    {
        var bytes = new byte[count];
        var span = bytes.AsSpan();
        var offset = index * count;
        while (span.Length > 0)
        {
            var read = RandomAccess.Read(file.SafeFileHandle, span, offset);
            if (read <= 0)
            {
                throw new EndOfStreamException($"{file.Name} ends at {file.Length:N0} bytes, inside block {index}");
            }
            offset += read;
            span = span[read..];
        }
        return bytes;
    }

    public void Dispose()
    {
        _tiles?.Dispose();
        _catalogue?.Dispose();
        _sigma?.Dispose();
        _keep?.Dispose();
    }
}

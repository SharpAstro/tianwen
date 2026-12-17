using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TianWen.Lib.Imaging.StarRemoval;

namespace TianWen.Lib.Imaging.Dataset;

/// <summary>One cell of a trainer's cache: the session it was cut from and its frame origin.</summary>
public readonly record struct TeacherCacheKey(string Session, int X, int Y);

/// <summary>
/// A trainer's tile cache (<c>training/denoise/n2n_smoke.py --prepare</c>) read for its meta and, one slot of one cell at a
/// time, its <c>tiles.f16</c> ([cells, slots, channels, 256, 256] float16, little-endian). Nothing is ever written to it.
/// </summary>
public sealed class TeacherCache : IDisposable
{
    private const int Tile = 256;
    private readonly FileStream? _tiles;
    private readonly FileStream? _catalogue;

    private TeacherCache(string folder, int cells, int draws, int slots, int channels, int trainCells, TeacherCacheKey[] keys, FileStream? tiles,
        FileStream? catalogue, int catalogueDraws)
    {
        _catalogue = catalogue;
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

    /// <summary>Opens <c>meta.json</c>, and <c>tiles.f16</c> too when <paramref name="withTiles"/>.</summary>
    public static TeacherCache Open(string folder, bool withTiles = true)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "meta.json")));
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
        if (withTiles)
        {
            tiles = new FileStream(Path.Combine(folder, "tiles.f16"), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.RandomAccess);
            var cataloguePath = Path.Combine(folder, "catalogue.f16");
            if (root.TryGetProperty("catalogue_draws", out var cd) && cd.ValueKind == JsonValueKind.Number && File.Exists(cataloguePath))
            {
                catalogueDraws = cd.GetInt32();
                catalogue = new FileStream(cataloguePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.RandomAccess);
            }
        }
        return new TeacherCache(folder, cells, draws, slots, channels, train, keys, tiles, catalogue, catalogueDraws);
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
    private static Half[] ReadAt(FileStream file, long index, int values)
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

    public void Dispose()
    {
        _tiles?.Dispose();
        _catalogue?.Dispose();
    }
}

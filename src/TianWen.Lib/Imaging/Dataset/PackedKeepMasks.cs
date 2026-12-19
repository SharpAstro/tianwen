using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

using TianWen.Lib.IO;

namespace TianWen.Lib.Imaging.Dataset;

/// <summary>
/// Loss masks packed apart from the cache they were made for (<c>tianwen dataset teacher-mask</c>, the trainer's
/// <c>--extra-keep</c>): <c>&lt;name&gt;.keep.u8</c>, <c>[cells, draws, 256, 256]</c> uint8 in the cache's own cell order (1
/// counts in the loss), beside <c>&lt;name&gt;.keep.u8.json</c> stating the cells, the draws, the cache's
/// <see cref="TeacherCache.KeysSha256"/> and the cache's folder name. Read one mask at a time by offset; nothing is written.
/// </summary>
public sealed class PackedKeepMasks : IDisposable
{
    /// <summary>The extension of a packed mask file.</summary>
    public const string Extension = ".keep.u8";

    private readonly FileStream _file;

    private PackedKeepMasks(string path, int cells, int draws, string keysSha256, string? cache, FileStream file)
    {
        Path = path;
        Cells = cells;
        Draws = draws;
        KeysSha256 = keysSha256;
        Cache = cache;
        _file = file;
    }

    /// <summary>The mask file.</summary>
    public string Path { get; }

    /// <summary>The cells it holds masks for.</summary>
    public int Cells { get; }

    /// <summary>The draws per cell.</summary>
    public int Draws { get; }

    /// <summary>The cells and their order it was packed for, as <see cref="TeacherCache.KeysSha256"/> states them.</summary>
    public string KeysSha256 { get; }

    /// <summary>The folder name of the cache it was packed for, as its sidecar states it, or null.</summary>
    public string? Cache { get; }

    /// <summary>Opens <paramref name="path"/> and its sidecar; throws <see cref="InvalidDataException"/> when the sidecar is
    /// missing or the file's size is not the one the sidecar's shape gives.</summary>
    public static PackedKeepMasks Open(string path)
    {
        var side = path + ".json";
        if (!File.Exists(side))
        {
            throw new InvalidDataException($"{path}: its sidecar {System.IO.Path.GetFileName(side)} is missing");
        }
        int cells, draws;
        string keys;
        string? cache;
        try
        {
            using (var doc = JsonDocument.Parse(SharedRead.AllBytes(side)))
            {
                var root = doc.RootElement;
                cells = root.GetProperty("cells").GetInt32();
                draws = root.GetProperty("draws").GetInt32();
                keys = root.GetProperty("keys_sha256").GetString() ?? throw new InvalidDataException($"{side} states no keys_sha256");
                cache = root.TryGetProperty("cache", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            }
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // A missing or mistyped field: its sidecar is not one the trainer wrote.
            throw new InvalidDataException($"{side}: {ex.Message}", ex);
        }
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.RandomAccess);
        var expected = (long)cells * draws * TeacherCache.Tile * TeacherCache.Tile;
        var length = file.Length;
        if (cells <= 0 || draws <= 0 || length != expected)
        {
            file.Dispose();
            throw new InvalidDataException($"{path} is {length:N0} bytes; its sidecar's {cells} cells x {draws} draws make {expected:N0}");
        }
        return new PackedKeepMasks(path, cells, draws, keys, cache, file);
    }

    /// <summary>Whether these masks were packed for <paramref name="cache"/>: the same cells in the same order.</summary>
    public bool IsFor(TeacherCache cache) => cache.Cells == Cells && string.Equals(cache.KeysSha256, KeysSha256, StringComparison.Ordinal);

    /// <summary>One draw's mask of one cell, <c>[row, column]</c>.</summary>
    public byte[] Read(int cell, int draw)
    {
        if ((uint)cell >= (uint)Cells || (uint)draw >= (uint)Draws)
        {
            throw new ArgumentOutOfRangeException(nameof(cell), $"cell {cell} draw {draw} of {Cells} cells and {Draws} draws");
        }
        return TeacherCache.ReadBytesAt(_file, (long)cell * Draws + draw, TeacherCache.Tile * TeacherCache.Tile);
    }

    public void Dispose() => _file.Dispose();
}

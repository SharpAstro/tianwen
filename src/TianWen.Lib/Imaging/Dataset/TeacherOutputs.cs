using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Text.Json;

using TianWen.Lib.IO;

namespace TianWen.Lib.Imaging.Dataset;

/// <summary>
/// A teacher's outputs over a cache (<c>training/denoise/n2n_teacher.py</c>, the trainer's <c>--teacher</c>): a folder
/// holding <c>teacher.f16</c>, <c>[cells, draws, channels, 256, 256]</c> fp16 in the cache's own cell and draw order (draw
/// j is the cache's sub slot j + 1), and <c>teacher.json</c> stating the cells, the draws, the members, the views and the
/// SHA-256 of the cache's <c>meta.json</c>. Read one draw of one cell at a time by offset; nothing is written.
/// </summary>
public sealed class TeacherOutputs : IDisposable
{
    /// <summary>The outputs' file name in the teacher's folder.</summary>
    public const string FileName = "teacher.f16";

    /// <summary>The description's file name in the teacher's folder.</summary>
    public const string InfoFileName = "teacher.json";

    private readonly FileStream _file;

    private TeacherOutputs(string folder, int cells, int draws, int channels, string cacheMetaSha256, ImmutableArray<string> members, int views, FileStream file)
    {
        Folder = folder;
        Cells = cells;
        Draws = draws;
        Channels = channels;
        CacheMetaSha256 = cacheMetaSha256;
        Members = members;
        Views = views;
        _file = file;
    }

    /// <summary>The teacher's folder.</summary>
    public string Folder { get; }

    /// <summary>The cells it holds outputs for.</summary>
    public int Cells { get; }

    /// <summary>The draws per cell.</summary>
    public int Draws { get; }

    /// <summary>The channels per output, from the file's size (the trainer's are 3).</summary>
    public int Channels { get; }

    /// <summary>The SHA-256 of the cache's <c>meta.json</c> it was made over (<see cref="TeacherCache.MetaSha256"/>).</summary>
    public string CacheMetaSha256 { get; }

    /// <summary>The checkpoints the teacher averaged.</summary>
    public ImmutableArray<string> Members { get; }

    /// <summary>The views each member saw.</summary>
    public int Views { get; }

    /// <summary>Opens a teacher's folder; throws <see cref="InvalidDataException"/> when its files do not agree.</summary>
    public static TeacherOutputs Open(string folder)
    {
        int cells, draws, views;
        string sha;
        var members = ImmutableArray.CreateBuilder<string>();
        try
        {
            using (var doc = JsonDocument.Parse(SharedRead.AllBytes(Path.Combine(folder, InfoFileName))))
            {
                var root = doc.RootElement;
                cells = root.GetProperty("cells").GetInt32();
                draws = root.GetProperty("draws").GetInt32();
                views = root.TryGetProperty("views", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
                sha = root.GetProperty("cache_meta_sha256").GetString() ?? throw new InvalidDataException($"{folder}: {InfoFileName} states no cache_meta_sha256");
                if (root.TryGetProperty("members", out var m) && m.ValueKind == JsonValueKind.Array)
                {
                    foreach (var member in m.EnumerateArray())
                    {
                        if (member.GetString() is { } name)
                        {
                            members.Add(name);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // A missing or mistyped field: its teacher.json is not one the trainer wrote.
            throw new InvalidDataException($"{folder}: {ex.Message}", ex);
        }
        var file = new FileStream(Path.Combine(folder, FileName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.RandomAccess);
        var perChannel = (long)cells * draws * TeacherCache.Tile * TeacherCache.Tile * 2;
        var length = file.Length;
        if (cells <= 0 || draws <= 0 || length == 0 || length % perChannel != 0)
        {
            file.Dispose();
            throw new InvalidDataException($"{folder}: {FileName} is {length:N0} bytes, not a whole number of channels of {cells} cells x {draws} draws");
        }
        return new TeacherOutputs(folder, cells, draws, (int)(length / perChannel), sha, members.ToImmutable(), views, file);
    }

    /// <summary>Whether this teacher was made over <paramref name="cache"/>.</summary>
    public bool IsFor(TeacherCache cache)
        => cache.Cells == Cells && cache.Draws == Draws && string.Equals(cache.MetaSha256, CacheMetaSha256, StringComparison.Ordinal);

    /// <summary>One draw's output of one cell, <c>[channel, row, column]</c>.</summary>
    public Half[] Read(int cell, int draw)
    {
        if ((uint)cell >= (uint)Cells || (uint)draw >= (uint)Draws)
        {
            throw new ArgumentOutOfRangeException(nameof(cell), $"cell {cell} draw {draw} of {Cells} cells and {Draws} draws");
        }
        return TeacherCache.ReadAt(_file, (long)cell * Draws + draw, Channels * TeacherCache.Tile * TeacherCache.Tile);
    }

    public void Dispose() => _file.Dispose();
}

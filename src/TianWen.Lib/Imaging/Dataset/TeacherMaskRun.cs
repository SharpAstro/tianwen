using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using TianWen.Lib.Imaging.StarRemoval;

namespace TianWen.Lib.Imaging.Dataset;

/// <summary>What a teacher-mask run counted, only inside the cell's 16 px border (the trainer's loss never reads the rim).</summary>
public sealed record TeacherMaskStats(int Cells, int TrainCells, int Draws, int GalaxyCells, int GalaxyTrainCells, long GalaxyPx,
    int StarCells, int StarTrainCells, long StarPx, long AnyPx, long AnyTrainPx, int GalaxySessions,
    long BigStarCountedPx = 0, int BigStarCells = 0, int ExcludedCells = 0, long ExcludedPx = 0, bool BigStarExport = false, bool Excluded = false)
{
    /// <summary>The line the Python wrote after its run.</summary>
    public string Summary()
    {
        var inner = (long)(TeacherPairMask.Tile - 2 * Border) * (TeacherPairMask.Tile - 2 * Border);
        var ci = CultureInfo.InvariantCulture;
        var text = string.Create(ci, $"{Cells} cells ({TrainCells} training): galaxies reach {GalaxyCells} ({GalaxyTrainCells} training), " +
            $"{GalaxySessions} galaxy-sessions, {GalaxyPx} px inside the rim; big stars in {StarCells} " +
            $"({StarTrainCells} training), {StarPx} px; left out {AnyPx} px of {Cells * inner} " +
            $"({(100.0 * AnyPx / (Cells * inner)).ToString("F3", ci)} %), training cells {AnyTrainPx} px " +
            $"({(100.0 * AnyTrainPx / (TrainCells * inner)).ToString("F3", ci)} % of theirs)");
        if (BigStarExport)
        {
            text += string.Create(ci, $"; the big-star export counts {BigStarCountedPx} px in {BigStarCells} cells back into the loss");
        }
        if (Excluded)
        {
            text += string.Create(ci, $"; the exclusion list leaves out {ExcludedCells} cells ({ExcludedPx} px)");
        }
        return text;
    }

    /// <summary>The trainer's border: no output pixel ever comes from a chunk edge (n2n_smoke.py BORDER).</summary>
    public const int Border = 16;
}

/// <summary>A real-pairs export's big-star planes (#2738), found by the host that knows the export's layout.</summary>
/// <param name="Folder">The export folder, named in the sidecar.</param>
/// <param name="HasSession">Whether the export holds tiles of the session at all.</param>
/// <param name="PlanePath">Where the plane of the cell (session, x, y) is, or would be.</param>
public sealed record BigStarExport(string Folder, Func<string, bool> HasSession, Func<string, int, int, string> PlanePath);

/// <summary>One row of an exclusion list: the cells of a session whose window comes within the radius of a frame position.</summary>
public readonly record struct TeacherExclusion(string Session, double X, double Y, double Radius, string Name)
{
    /// <summary>Whether the cell window at (cx, cy) comes within the radius of the position.</summary>
    public bool Reaches(int cx, int cy)
    {
        var dx = Math.Max(Math.Max(cx - X, X - (cx + TeacherPairMask.Tile - 1)), 0.0);
        var dy = Math.Max(Math.Max(cy - Y, Y - (cy + TeacherPairMask.Tile - 1)), 0.0);
        return dx * dx + dy * dy <= Radius * Radius;
    }
}

/// <summary>
/// <c>tianwen dataset teacher-mask</c>'s work: the keep file ([cells, draws, 256, 256] uint8, 1 = counts in the loss) and its
/// sidecar for a teacher cache, in the cache's own cell order, never written into the cache's folder.
/// </summary>
public static class TeacherMaskRun
{
    /// <summary>Session to ellipses, from <c>galaxy-nuclei --ellipses-out</c>: 8 columns, comment and blank lines skipped.</summary>
    public static Dictionary<string, List<TeacherEllipse>> ReadEllipses(string path)
    {
        var result = new Dictionary<string, List<TeacherEllipse>>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(path, Encoding.UTF8))
        {
            if (line.AsSpan().Trim().IsEmpty || line.StartsWith('#'))
            {
                continue;
            }
            var p = line.TrimEnd('\n').Split('\t');
            if (p.Length != 8)
            {
                throw new InvalidDataException($"{path}: expected 8 columns, got '{line}'");
            }
            if (!result.TryGetValue(p[0], out var list))
            {
                result[p[0]] = list = [];
            }
            list.Add(new TeacherEllipse(p[1], D(p[2]), D(p[3]), D(p[4]), D(p[5]), TeacherPairMask.RadiansOf(D(p[6]))));
        }
        return result;
    }

    /// <summary>Session to nuclei, from one or more <c>galaxy-nuclei --out</c> lists: session, name, x, y, integers.</summary>
    public static Dictionary<string, List<TeacherNucleus>> ReadNuclei(IEnumerable<string> paths)
    {
        var result = new Dictionary<string, List<TeacherNucleus>>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            foreach (var line in File.ReadLines(path, Encoding.UTF8))
            {
                if (line.AsSpan().Trim().IsEmpty || line.StartsWith('#'))
                {
                    continue;
                }
                var p = line.TrimEnd('\n').Split('\t');
                if (p.Length < 4)
                {
                    throw new InvalidDataException($"{path}: expected at least 4 columns, got '{line}'");
                }
                if (!result.TryGetValue(p[0], out var list))
                {
                    result[p[0]] = list = [];
                }
                list.Add(new TeacherNucleus(p[1], int.Parse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture),
                    int.Parse(p[3], NumberStyles.Integer, CultureInfo.InvariantCulture)));
            }
        }
        return result;
    }

    /// <summary>Rows of session, frame x, frame y, radius px, name; comment and blank lines skipped. A session the cache lacks is refused.</summary>
    public static List<TeacherExclusion> ReadExclusions(string path, IReadOnlySet<string> cacheSessions)
    {
        var result = new List<TeacherExclusion>();
        foreach (var line in File.ReadLines(path, Encoding.UTF8))
        {
            if (line.AsSpan().Trim().IsEmpty || line.StartsWith('#'))
            {
                continue;
            }
            var p = line.TrimEnd('\r', '\n').Split('\t');
            if (p.Length != 5)
            {
                throw new InvalidDataException($"{path}: expected 5 columns (session, x, y, radius, name), got '{line}'");
            }
            if (!cacheSessions.Contains(p[0]))
            {
                throw new InvalidDataException($"{path}: session '{p[0]}' ({p[4]}) is not in the cache, so the row would exclude nothing");
            }
            var radius = D(p[3]);
            if (!(radius >= 0))
            {
                throw new InvalidDataException($"{path}: radius of '{p[4]}' is not a number of pixels, 0 or more");
            }
            result.Add(new TeacherExclusion(p[0], D(p[1]), D(p[2]), radius, p[4]));
        }
        return result;
    }

    private static double D(string s) => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary>Writes <paramref name="outPath"/> and <paramref name="outPath"/>.json; <paramref name="reach"/> is the CLI's <c>reach0,reach_per</c> text.</summary>
    public static TeacherMaskStats Run(string cacheFolder, string ellipsesPath, IReadOnlyList<string> nucleiPaths, string outPath,
        in TeacherMaskRule rule, string reach, Action<string>? progress = null, CancellationToken ct = default, BigStarExport? bigStar = null, string? excludePath = null)
    {
        using var cache = TeacherCache.Open(cacheFolder);
        var sessions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var k in cache.Keys)
        {
            sessions.Add(k.Session);
        }
        if (bigStar is not null)
        {
            foreach (var session in sessions)
            {
                if (!bigStar.HasSession(session))
                {
                    throw new InvalidDataException($"{bigStar.Folder}: holds no tiles of the cache's session '{session}', so it does not cover the cache");
                }
            }
        }
        var exclusions = excludePath is null ? [] : ReadExclusions(excludePath, sessions);
        long bigCounted = 0, excludedPx = 0;
        int bigCells = 0, excludedCells = 0;
        var halves = new Half[TeacherPairMask.Tile * TeacherPairMask.Tile];
        var planeBytes = new byte[halves.Length * 2];
        var ellipses = ReadEllipses(ellipsesPath);
        var nuclei = ReadNuclei(nucleiPaths);
        var plane = TeacherPairMask.Tile * TeacherPairMask.Tile;
        var b = TeacherMaskStats.Border;
        int galaxyCells = 0, galaxyTrain = 0, starCells = 0, starTrain = 0;
        long galaxyPx = 0, starPx = 0, anyPx = 0, anyTrainPx = 0;
        var galaxySessions = new HashSet<(string, string)>();
        var empty = Array.Empty<TeacherEllipse>();
        var noNuclei = Array.Empty<TeacherNucleus>();
        var row = new byte[plane];
        using (var output = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        {
            for (var i = 0; i < cache.Cells; i++)
            {
                ct.ThrowIfCancellationRequested();
                var key = cache.Keys[i];
                var g = new bool[plane];
                var names = TeacherPairMask.Galaxies(key.X, key.Y,
                    ellipses.TryGetValue(key.Session, out var e) ? System.Runtime.InteropServices.CollectionsMarshal.AsSpan(e) : empty,
                    nuclei.TryGetValue(key.Session, out var n) ? System.Runtime.InteropServices.CollectionsMarshal.AsSpan(n) : noNuclei,
                    rule, g);
                var s = new bool[plane];
                TeacherPairMask.Stars(cache.ReadSlot(i, 1), cache.Channels, rule, s);
                long countedBack = 0;
                if (bigStar is not null)
                {
                    var planeFile = bigStar.PlanePath(key.Session, key.X, key.Y);
                    if (File.Exists(planeFile))
                    {
                        using (var fs = new FileStream(planeFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                        {
                            if (fs.Length != planeBytes.Length)
                            {
                                throw new InvalidDataException($"{planeFile}: {fs.Length} bytes, a {TeacherPairMask.Tile} x {TeacherPairMask.Tile} half plane is {planeBytes.Length}");
                            }
                            fs.ReadExactly(planeBytes);
                        }
                        System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(planeBytes).CopyTo(halves);
                        for (var p = 0; p < plane; p++)
                        {
                            if (s[p] && !g[p] && (float)halves[p] > 0.5f)
                            {
                                s[p] = false;
                                var py = p / TeacherPairMask.Tile;
                                var px = p % TeacherPairMask.Tile;
                                countedBack += py >= b && py < TeacherPairMask.Tile - b && px >= b && px < TeacherPairMask.Tile - b ? 1 : 0;
                            }
                        }
                        if (countedBack > 0)
                        {
                            bigCells++;
                            bigCounted += countedBack;
                        }
                    }
                }
                var excluded = false;
                foreach (var ex in exclusions)
                {
                    if (ex.Session == key.Session && ex.Reaches(key.X, key.Y))
                    {
                        excluded = true;
                        break;
                    }
                }
                long gi = 0, si = 0, mi = 0;
                for (var y = b; y < TeacherPairMask.Tile - b; y++)
                {
                    for (var x = b; x < TeacherPairMask.Tile - b; x++)
                    {
                        var p = y * TeacherPairMask.Tile + x;
                        gi += g[p] ? 1 : 0;
                        si += s[p] ? 1 : 0;
                        mi += g[p] || s[p] ? 1 : 0;
                    }
                }
                if (excluded)
                {
                    mi = (long)(TeacherPairMask.Tile - 2 * b) * (TeacherPairMask.Tile - 2 * b);
                    excludedCells++;
                    excludedPx += mi;
                }
                var train = i < cache.TrainCells;
                if (gi > 0)
                {
                    galaxyCells++;
                    galaxyTrain += train ? 1 : 0;
                    galaxyPx += gi;
                    foreach (var name in names)
                    {
                        galaxySessions.Add((key.Session, name));
                    }
                }
                if (si > 0)
                {
                    starCells++;
                    starTrain += train ? 1 : 0;
                    starPx += si;
                }
                anyPx += mi;
                anyTrainPx += train ? mi : 0;
                for (var p = 0; p < plane; p++)
                {
                    row[p] = excluded || g[p] || s[p] ? (byte)0 : (byte)1;
                }
                for (var d = 0; d < cache.Draws; d++)
                {
                    output.Write(row);
                }
                if ((i + 1) % 500 == 0)
                {
                    progress?.Invoke($"  {i + 1}/{cache.Cells} cells");
                }
            }
        }

        var stats = new TeacherMaskStats(cache.Cells, cache.TrainCells, cache.Draws, galaxyCells, galaxyTrain, galaxyPx, starCells, starTrain,
            starPx, anyPx, anyTrainPx, galaxySessions.Count, bigCounted, bigCells, excludedCells, excludedPx, bigStar is not null, excludePath is not null);
        using (var fs = File.Create(outPath + ".json"))
        using (var w = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("cells", cache.Cells);
            w.WriteNumber("draws", cache.Draws);
            w.WriteString("keys_sha256", cache.KeysSha256);
            w.WriteString("cache", Path.GetFileName(Path.TrimEndingDirectorySeparator(cacheFolder)));
            w.WriteStartObject("rule");
            w.WriteNumber("galaxy_scale", rule.GalaxyScale);
            w.WriteNumber("min_semi_px", rule.MinSemiPx);
            w.WriteNumber("nucleus_keep_px", rule.NucleusKeepPx);
            w.WriteNumber("max_semi_px", rule.MaxSemiPx);
            w.WriteNumber("top_level", rule.TopLevel);
            w.WriteNumber("top_radius", rule.TopRadius);
            w.WriteString("star_reach", reach);
            w.WriteEndObject();
            if (bigStar is not null)
            {
                w.WriteString("big_star_export", bigStar.Folder);
            }
            if (excludePath is not null)
            {
                w.WriteString("exclude", excludePath);
            }
            w.WriteString("ellipses", ellipsesPath);
            w.WriteStartArray("nuclei");
            foreach (var p in nucleiPaths)
            {
                w.WriteStringValue(p);
            }
            w.WriteEndArray();
            w.WriteNumber("galaxy_cells", galaxyCells);
            w.WriteNumber("galaxy_train_cells", galaxyTrain);
            w.WriteNumber("galaxy_px", galaxyPx);
            w.WriteNumber("star_cells", starCells);
            w.WriteNumber("star_train_cells", starTrain);
            w.WriteNumber("star_px", starPx);
            w.WriteNumber("any_px", anyPx);
            w.WriteNumber("any_train_px", anyTrainPx);
            if (bigStar is not null)
            {
                w.WriteNumber("big_star_counted_px", bigCounted);
                w.WriteNumber("big_star_cells", bigCells);
            }
            if (excludePath is not null)
            {
                w.WriteNumber("excluded_cells", excludedCells);
                w.WriteNumber("excluded_px", excludedPx);
            }
            w.WriteEndObject();
        }
        return stats;
    }
}

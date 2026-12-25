using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Stat;

namespace TianWen.AI.Imaging;

/// <summary>
/// What a star remover's finished training tiles ask the model to do (<c>tianwen dataset check-training</c>, #2813), read off the tiles
/// alone: an export of <c>dataset degrade --mode stars</c>, or the trainer's prepared cache. A model is trained to take an input to its
/// answer, so whatever the two differ by is what it learns to take, whichever option drew it. This half measures; the other
/// (<see cref="Judge"/>) holds the measures against those of data a good model was trained on.
/// </summary>
/// <remarks>
/// It exists because an option that does its own job can still spoil the whole: R25's drawn stars passed every test of every option, and
/// half as much light again to take per tile, with a giant beside every kept bright core, taught two models to eat nebula.
/// </remarks>
public static partial class TrainingDataCheck
{
    /// <summary>A sample under or over these is broken: an answer or an input lies in [0, 1] but for the stretch's rounding and noise.</summary>
    public const float LowestSample = -0.02f, HighestSample = 1.02f;

    /// <summary>The side of a block of exact zeros that no sky can hold (#2276 left such squares where a nebula knot came out as NaN).</summary>
    public const int EmptyBlock = 16;

    /// <summary>A draw that asks for more than this much light, the tile's mean, is a heavy one: a giant fills it.</summary>
    public const double HeavyDraw = 0.05;

    /// <summary>The answer's level, the mean of 9 by 9 pixels, from which it is a bright core the model must keep.</summary>
    public const float CoreLevel = 0.45f;

    /// <summary>The fewest bright-core pixels a tile is read round.</summary>
    public const int CorePixels = 60;

    /// <summary>The ring round a bright core its glow is read in: further than the first and up to the second, pixels.</summary>
    public const int CoreRingInner = 4, CoreRingOuter = 30;

    /// <summary>A removed star's peak, on the stretched scale, from which the answer under it is read.</summary>
    public const float RemovedPeak = 0.35f;

    /// <summary>How far, in the spread of the answer round it, the answer under a removed star lies off its surroundings to be a hole or a spot.</summary>
    public const double OffAnswer = 0.5;

    /// <summary>One session's share of a <see cref="Measures"/>. <paramref name="Grain"/> is its inputs' (<see cref="PixelPatternGrain"/>),
    /// <paramref name="Stripes"/> its answers', which are the photo's own pixels wherever no star stood.</summary>
    public sealed record SessionMeasures(string SessionId, int Cells, int Draws, double Light, double CoreGlow, double Grain, PixelStripes.Reading Stripes);

    /// <summary>What a set of tiles asks for.</summary>
    /// <param name="Source">The folder read.</param>
    /// <param name="Cells">Answers.</param>
    /// <param name="Draws">Inputs.</param>
    /// <param name="Broken">Tiles that cannot be used: missing, of the wrong size, not a number, outside the range, all one value, or with a
    /// block of exact zeros; <paramref name="FirstBroken"/> names one and says why.</param>
    /// <param name="ShortCells">Cells with fewer inputs than the set's fullest.</param>
    /// <param name="Light">Input less answer, the mean over a tile, averaged over the draws.</param>
    /// <param name="OrdinaryLight">The same over the draws that ask for <see cref="HeavyDraw"/> at most: the stars without the giants. NaN with none.</param>
    /// <param name="HeavyShare">The share of draws that ask for more than <see cref="HeavyDraw"/>.</param>
    /// <param name="CoreGlow">Round the answers' bright cores, the median light taken, averaged over the <paramref name="CoreDraws"/> draws
    /// that hold one; NaN with none.</param>
    /// <param name="UnderStars">The answer under a bright removed star against the plane of the ring round it, in the ring's spread: the
    /// median over <paramref name="Stars"/> stars. Below zero is a hole.</param>
    /// <param name="DugShare">The share of those stars whose answer lies more than <see cref="OffAnswer"/> under its surroundings.</param>
    /// <param name="SpotShare">The same, over them.</param>
    /// <param name="CatalogueShare">The share of draws whose star catalogue planes hold anything; NaN for data made without them.</param>
    /// <param name="Sessions">Each session's own numbers, by id.</param>
    public sealed record Measures(
        string Source, int Cells, int Draws, int Broken, string? FirstBroken, int ShortCells, double Light, double OrdinaryLight, double HeavyShare,
        double CoreGlow, int CoreDraws, double UnderStars, double DugShare, double SpotShare, int Stars, double CatalogueShare,
        ImmutableArray<SessionMeasures> Sessions);

    // One cell as both sources give it: its answer, its inputs and whether each input's catalogue planes hold anything (null: none made).
    private sealed record CellSource(string SessionId, int Inputs, Func<CellTiles> Read);

    private sealed record CellTiles(float[][]? Answer, ImmutableArray<(float[][]? Planes, bool? Catalogued)> Inputs, ImmutableArray<string> Faults);

    private sealed class CellReading
    {
        public required string SessionId { get; init; }
        public int Draws { get; set; }
        public List<string> Faults { get; } = [];
        public List<double> Light { get; } = [];
        public List<double> CoreGlow { get; } = [];
        public List<double> UnderStars { get; } = [];
        public int CatalogueKnown { get; set; }
        public int CatalogueFilled { get; set; }
        public List<double>[] Grain { get; set; } = [];
        public (float Rows, float Columns, float Checkerboard)?[] Stripes { get; set; } = [];
    }

    /// <summary>Measures every cell of <paramref name="folder"/>: a trainer's cache where it holds <c>meta.json</c>, else a degrade export.</summary>
    /// <exception cref="InvalidDataException">The folder is neither, or holds no cell.</exception>
    public static async Task<Measures> MeasureAsync(string folder, CancellationToken cancellationToken = default)
    {
        using var cache = OpenCache(folder);
        var cells = cache is not null ? CacheCells(cache) : await ExportCellsAsync(folder, cancellationToken);
        if (cells.Length == 0)
        {
            throw new InvalidDataException($"{folder} holds no training cell");
        }
        var readings = new CellReading[cells.Length];
        await Parallel.ForAsync(0, cells.Length,
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) },
            (i, _) =>
            {
                readings[i] = ReadCell(cells[i]);
                return ValueTask.CompletedTask;
            });
        return Sum(folder, readings, cells.Max(static c => c.Inputs));
    }

    // Null where the folder is no cache; one whose meta cannot be one is data that cannot be read, never data that was found wrong.
    private static TeacherCache? OpenCache(string folder)
    {
        if (!File.Exists(Path.Combine(folder, "meta.json")))
        {
            return null;
        }
        TeacherCache cache;
        try
        {
            cache = TeacherCache.Open(folder);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException($"{folder}'s meta.json is not a prepared cache's: {ex.Message}", ex);
        }
        if (cache.Draws < cache.Slots)
        {
            return cache;
        }
        cache.Dispose();
        throw new InvalidDataException($"{folder}'s meta.json states {cache.Draws} draws, and its {cache.Slots} slots hold {cache.Slots - 1} beside the answer");
    }

    private static Measures Sum(string folder, CellReading[] readings, int fullest)
    {
        var sessions = ImmutableArray.CreateBuilder<SessionMeasures>();
        foreach (var group in readings.GroupBy(static r => r.SessionId, StringComparer.Ordinal).OrderBy(static g => g.Key, StringComparer.Ordinal))
        {
            var grain = PixelPatternGrain.OfBlocks(Enumerable.Range(0, group.Max(static r => r.Grain.Length))
                .Select(c => group.Where(r => c < r.Grain.Length).SelectMany(r => r.Grain[c]).ToList()));
            var stripes = PixelStripes.OfBlocks(Enumerable.Range(0, group.Max(static r => r.Stripes.Length))
                .Select(c => group.Where(r => c < r.Stripes.Length).Select(r => r.Stripes[c])));
            sessions.Add(new SessionMeasures(group.Key, group.Count(), group.Sum(static r => r.Draws),
                MeanOf(group.SelectMany(static r => r.Light)), MeanOf(group.SelectMany(static r => r.CoreGlow)), grain, stripes));
        }
        var light = readings.SelectMany(static r => r.Light).ToList();
        var glow = readings.SelectMany(static r => r.CoreGlow).ToList();
        var under = readings.SelectMany(static r => r.UnderStars).ToList();
        var known = readings.Sum(static r => r.CatalogueKnown);
        var faults = readings.SelectMany(static r => r.Faults).ToList();
        return new Measures(folder, readings.Length, readings.Sum(static r => r.Draws), faults.Count, faults.FirstOrDefault(),
            readings.Count(r => r.Draws < fullest), MeanOf(light), MeanOf(light.Where(static v => v <= HeavyDraw)), Share(light, static v => v > HeavyDraw), MeanOf(glow), glow.Count,
            MedianOf(under), Share(under, static v => v < -OffAnswer), Share(under, static v => v > OffAnswer), under.Count,
            known == 0 ? double.NaN : readings.Sum(static r => r.CatalogueFilled) / (double)known, sessions.ToImmutable());
    }

    private static double MeanOf(IEnumerable<double> values) => values.DefaultIfEmpty(double.NaN).Average();

    private static double MedianOf(List<double> values) =>
        values.Count == 0 ? double.NaN : StatisticsHelper.MedianFast(CollectionsMarshal.AsSpan(values));

    private static double Share(List<double> values, Func<double, bool> counts) => values.Count == 0 ? double.NaN : values.Count(counts) / (double)values.Count;

    private static ImmutableArray<CellSource> CacheCells(TeacherCache cache) =>
        [.. Enumerable.Range(0, cache.Cells).Select(cell => new CellSource(cache.Keys[cell].Session, cache.Draws, () =>
        {
            var inputs = ImmutableArray.CreateBuilder<(float[][]?, bool?)>(cache.Draws);
            for (var d = 0; d < cache.Draws; d++)
            {
                // A cache made of one plane set per cell gives it to every draw.
                var planes = cache.CatalogueDraws == 0 ? null : cache.ReadCatalogue(cell, Math.Min(d, cache.CatalogueDraws - 1));
                inputs.Add((Split(cache.ReadSlot(cell, d + 1), cache.Channels), planes is null ? null : planes.AsSpan().ContainsAnyExcept(Half.Zero)));
            }
            return new CellTiles(Split(cache.ReadSlot(cell, 0), cache.Channels), inputs.MoveToImmutable(), []);
        }))];

    private static float[][] Split(Half[] values, int channels)
    {
        var size = values.Length / channels;
        var planes = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            planes[c] = new float[size];
            System.Numerics.Tensors.TensorPrimitives.ConvertToSingle(values.AsSpan(c * size, size), planes[c]);
        }
        return planes;
    }

    private static async Task<ImmutableArray<CellSource>> ExportCellsAsync(string root, CancellationToken cancellationToken)
    {
        var manifest = Path.Combine(root, DatasetTileExporter.ManifestFileName);
        if (!File.Exists(manifest))
        {
            throw new InvalidDataException($"{root} holds neither a degrade export's {DatasetTileExporter.ManifestFileName} nor a prepared cache's meta.json");
        }
        // A row written twice (a session exported again into the same folder) is one tile: the later row is the one on disk.
        var cells = new SortedDictionary<(string Session, int X, int Y), SortedDictionary<string, DatasetTileExporter.TileManifestRow>>();
        await foreach (var line in File.ReadLinesAsync(manifest, cancellationToken))
        {
            if (line.Length == 0)
            {
                continue;
            }
            DatasetTileExporter.TileManifestRow? row;
            try
            {
                row = JsonSerializer.Deserialize(line, DatasetDegradationJsonContext.Default.TileManifestRow);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"{manifest} holds a row that is not a tile's: {ex.Message}", ex);
            }
            if (row is null)
            {
                throw new InvalidDataException($"{manifest} holds an empty row");
            }
            var key = (row.SessionId, row.CellX, row.CellY);
            if (!cells.TryGetValue(key, out var frames))
            {
                cells[key] = frames = new SortedDictionary<string, DatasetTileExporter.TileManifestRow>(StringComparer.Ordinal);
            }
            frames[row.Frame] = row;
        }
        return [.. cells.Select(cell => new CellSource(cell.Key.Session, cell.Value.Keys.Count(static f => f != DatasetTileExporter.FrameMaster),
            () => ReadExportCell(root, cell.Key, cell.Value)))];
    }

    private static CellTiles ReadExportCell(string root, (string Session, int X, int Y) key, SortedDictionary<string, DatasetTileExporter.TileManifestRow> frames)
    {
        var faults = ImmutableArray.CreateBuilder<string>();
        float[][]? Planes(DatasetTileExporter.TileManifestRow row)
        {
            var path = Path.Combine(root, StarRemovalEval.Native(row.Tile));
            if (!File.Exists(path))
            {
                faults.Add($"{row.Tile} is listed but not on disk");
                return null;
            }
            try
            {
                return StarRemovalEval.ReadPlanes(path, row.Channels, out _);
            }
            catch (InvalidDataException wrongSize)
            {
                faults.Add(wrongSize.Message);
                return null;
            }
        }

        float[][]? answer = null;
        if (frames.TryGetValue(DatasetTileExporter.FrameMaster, out var answerRow))
        {
            answer = Planes(answerRow);
        }
        else
        {
            faults.Add($"{key.Session} at {key.X}, {key.Y} has inputs and no answer");
        }
        var inputs = ImmutableArray.CreateBuilder<(float[][]?, bool?)>();
        foreach (var (frame, row) in frames)
        {
            if (frame == DatasetTileExporter.FrameMaster)
            {
                continue;
            }
            // The row says whether the planes hold anything; reading them would take longer than the tiles.
            inputs.Add((Planes(row), row.CatalogueVersion is null ? null : row.CatalogueSolved is true));
        }
        return new CellTiles(answer, inputs.ToImmutable(), faults.ToImmutable());
    }

    private static CellReading ReadCell(CellSource cell)
    {
        var tiles = cell.Read();
        var reading = new CellReading { SessionId = cell.SessionId, Draws = cell.Inputs };
        reading.Faults.AddRange(tiles.Faults);
        foreach (var (_, catalogued) in tiles.Inputs)
        {
            if (catalogued is { } filled)
            {
                reading.CatalogueKnown++;
                reading.CatalogueFilled += filled ? 1 : 0;
            }
        }
        if (tiles.Answer is not { } answerPlanes)
        {
            return reading;
        }
        var width = (int)Math.Round(Math.Sqrt(answerPlanes[0].Length));
        var answerFault = FaultOf(answerPlanes, width);
        if (answerFault is not null)
        {
            reading.Faults.Add($"{cell.SessionId}: an answer {answerFault}");
        }
        else
        {
            reading.Stripes = [.. answerPlanes.Select(p => PixelStripes.Block(p, width, 0, 0, width))];
        }
        var answer = StarRemovalEval.Luminance(answerPlanes);
        var ring = answerFault is null ? CoreRing(answer, width) : null;
        foreach (var (planes, _) in tiles.Inputs)
        {
            if (planes is null)
            {
                continue;
            }
            if (FaultOf(planes, width) is { } fault)
            {
                reading.Faults.Add($"{cell.SessionId}: an input {fault}");
                continue;
            }
            if (answerFault is not null)
            {
                continue;
            }
            if (reading.Grain.Length == 0)
            {
                reading.Grain = [.. planes.Select(static _ => new List<double>())];
                for (var c = 0; c < planes.Length; c++)
                {
                    PixelPatternGrain.AddBlocks(planes[c], width, width, PixelPatternGrain.BlockSize, reading.Grain[c]);
                }
            }
            var taken = StarRemovalEval.Luminance(planes);
            for (var i = 0; i < taken.Length; i++)
            {
                taken[i] -= answer[i];
            }
            reading.Light.Add(MeanOf(taken));
            if (ring is { Length: > 0 })
            {
                var round = new float[ring.Length];
                for (var i = 0; i < ring.Length; i++)
                {
                    round[i] = taken[ring[i]];
                }
                reading.CoreGlow.Add(StatisticsHelper.NthSmallest(round, round.Length / 2));
            }
            ReadUnderStars(answer, taken, width, reading.UnderStars);
        }
        return reading;
    }

    private static double MeanOf(float[] values)
    {
        double sum = 0;
        foreach (var v in values)
        {
            sum += v;
        }
        return sum / values.Length;
    }

    // Why a tile cannot be used, or null where it can.
    private static string? FaultOf(float[][] planes, int width)
    {
        float low = float.PositiveInfinity, high = float.NegativeInfinity;
        foreach (var plane in planes)
        {
            foreach (var v in plane)
            {
                if (!float.IsFinite(v))
                {
                    return "holds pixels that are not numbers";
                }
                low = Math.Min(low, v);
                high = Math.Max(high, v);
            }
        }
        if (low == high)
        {
            return $"is one value all over ({low:G3}): an empty tile";
        }
        if (low < LowestSample || high > HighestSample)
        {
            return $"runs from {low:G4} to {high:G4}, outside 0 to 1";
        }
        for (var y0 = 0; y0 + EmptyBlock <= width; y0 += EmptyBlock)
        {
            for (var x0 = 0; x0 + EmptyBlock <= width; x0 += EmptyBlock)
            {
                if (planes.All(p => IsEmptyBlock(p, width, x0, y0)))
                {
                    return $"holds a {EmptyBlock} px square of exact zeros at {x0}, {y0}";
                }
            }
        }
        return null;
    }

    private static bool IsEmptyBlock(float[] plane, int width, int x0, int y0)
    {
        for (var y = 0; y < EmptyBlock; y++)
        {
            if (plane.AsSpan(((y0 + y) * width) + x0, EmptyBlock).ContainsAnyExcept(0f))
            {
                return false;
            }
        }
        return true;
    }

    // The pixels of the ring round the answer's bright cores, or null where the tile has none worth reading.
    private static int[]? CoreRing(float[] answer, int width)
    {
        var distance = new int[answer.Length];
        var cores = 0;
        for (var y = 0; y < width; y++)
        {
            for (var x = 0; x < width; x++)
            {
                float sum = 0;
                var n = 0;
                for (var v = Math.Max(0, y - 4); v <= Math.Min(width - 1, y + 4); v++)
                {
                    for (var u = Math.Max(0, x - 4); u <= Math.Min(width - 1, x + 4); u++)
                    {
                        sum += answer[(v * width) + u];
                        n++;
                    }
                }
                var core = sum / n > CoreLevel;
                distance[(y * width) + x] = core ? 0 : int.MaxValue / 2;
                cores += core ? 1 : 0;
            }
        }
        if (cores <= CorePixels)
        {
            return null;
        }
        // City-block distance to the nearest core pixel, in two passes.
        for (var y = 0; y < width; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width) + x;
                if (x > 0) { distance[i] = Math.Min(distance[i], distance[i - 1] + 1); }
                if (y > 0) { distance[i] = Math.Min(distance[i], distance[i - width] + 1); }
            }
        }
        for (var y = width - 1; y >= 0; y--)
        {
            for (var x = width - 1; x >= 0; x--)
            {
                var i = (y * width) + x;
                if (x < width - 1) { distance[i] = Math.Min(distance[i], distance[i + 1] + 1); }
                if (y < width - 1) { distance[i] = Math.Min(distance[i], distance[i + width] + 1); }
            }
        }
        return [.. Enumerable.Range(0, distance.Length).Where(i => distance[i] is > CoreRingInner and <= CoreRingOuter)];
    }

    // The answer under each bright star a draw asks for: the disc's level against the plane of the ring round it where no other
    // star's light lies, in the ring's spread. A star beside a bright structure, or with too little clear ring, is not read.
    private static void ReadUnderStars(float[] answer, float[] taken, int width, List<double> into)
    {
        const int outer = 13;
        var light = Smooth(taken, width);
        for (var y = outer + 2; y < width - outer - 1; y++)
        {
            for (var x = outer + 2; x < width - outer - 1; x++)
            {
                var peak = light[(y * width) + x];
                if (peak <= RemovedPeak || !IsPeak(light, width, x, y, peak))
                {
                    continue;
                }
                var ring = new List<(int Dx, int Dy, float V)>();
                var clear = true;
                for (var dy = -outer; dy <= outer && clear; dy++)
                {
                    for (var dx = -outer; dx <= outer; dx++)
                    {
                        var rr = (dx * dx) + (dy * dy);
                        var i = ((y + dy) * width) + x + dx;
                        if (rr is < 64 or > 169 || light[i] > 0.03f || light[i - 1] > 0.03f || light[i + 1] > 0.03f || light[i - width] > 0.03f || light[i + width] > 0.03f)
                        {
                            continue;
                        }
                        if (answer[i] >= 0.6f)
                        {
                            clear = false;
                            break;
                        }
                        ring.Add((dx, dy, answer[i]));
                    }
                }
                if (!clear || ring.Count < 60 || Plane(ring) is not var (a, b, c, spread))
                {
                    continue;
                }
                double off = 0;
                var disc = 0;
                for (var dy = -3; dy <= 3; dy++)
                {
                    for (var dx = -3; dx <= 3; dx++)
                    {
                        if ((dx * dx) + (dy * dy) <= 9)
                        {
                            off += answer[((y + dy) * width) + x + dx] - ((a * dx) + (b * dy) + c);
                            disc++;
                        }
                    }
                }
                into.Add(off / disc / Math.Max(spread, 1e-6));
            }
        }
    }

    private static bool IsPeak(float[] light, int width, int x, int y, float peak)
    {
        for (var dy = -4; dy <= 4; dy++)
        {
            for (var dx = -4; dx <= 4; dx++)
            {
                var v = light[((y + dy) * width) + x + dx];
                // A flat top counts once: at its first pixel.
                if (v > peak || (v == peak && (dy < 0 || (dy == 0 && dx < 0))))
                {
                    return false;
                }
            }
        }
        return true;
    }

    // Least squares v = a dx + b dy + c and the residuals' standard deviation, or null where the points lie on a line.
    private static (double A, double B, double C, double Spread)? Plane(List<(int Dx, int Dy, float V)> points)
    {
        double sx = 0, sy = 0, sv = 0;
        foreach (var (dx, dy, v) in points)
        {
            sx += dx;
            sy += dy;
            sv += v;
        }
        double mx = sx / points.Count, my = sy / points.Count, mv = sv / points.Count;
        double xx = 0, yy = 0, xy = 0, xv = 0, yv = 0;
        foreach (var (dx, dy, v) in points)
        {
            double ux = dx - mx, uy = dy - my, uv = v - mv;
            xx += ux * ux;
            yy += uy * uy;
            xy += ux * uy;
            xv += ux * uv;
            yv += uy * uv;
        }
        var det = (xx * yy) - (xy * xy);
        if (!(det > 1e-9))
        {
            return null;
        }
        var a = ((xv * yy) - (yv * xy)) / det;
        var b = ((yv * xx) - (xv * xy)) / det;
        var c = mv - (a * mx) - (b * my);
        double rest = 0;
        foreach (var (dx, dy, v) in points)
        {
            var r = v - ((a * dx) + (b * dy) + c);
            rest += r * r;
        }
        return (a, b, c, Math.Sqrt(rest / points.Count));
    }

    // A Gaussian of one pixel's sigma, the edge pixel repeated.
    private static float[] Smooth(float[] plane, int width)
    {
        ReadOnlySpan<float> k = [0.3991f, 0.2420f, 0.0540f, 0.0044f];
        var across = new float[plane.Length];
        for (var y = 0; y < width; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var v = k[0] * plane[(y * width) + x];
                for (var d = 1; d < k.Length; d++)
                {
                    v += k[d] * (plane[(y * width) + Math.Max(0, x - d)] + plane[(y * width) + Math.Min(width - 1, x + d)]);
                }
                across[(y * width) + x] = v;
            }
        }
        var result = new float[plane.Length];
        for (var y = 0; y < width; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var v = k[0] * across[(y * width) + x];
                for (var d = 1; d < k.Length; d++)
                {
                    v += k[d] * (across[(Math.Max(0, y - d) * width) + x] + across[(Math.Min(width - 1, y + d) * width) + x]);
                }
                result[(y * width) + x] = v;
            }
        }
        return result;
    }
}

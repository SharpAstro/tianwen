using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using SharpAstro.Png;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Dataset.Training;
using TianWen.Lib.IO;

namespace TrainingBoard;

/// <summary>A session's stacked master in a bake the board indexes, and that bake's folder name.</summary>
internal sealed record BakeMaster(string Path, string BakeName);

/// <summary>A whole master, small and stretched as the cuts are, as an RGB PNG of <paramref name="Width"/> by
/// <paramref name="Height"/>; one of its pixels is <paramref name="Scale"/> of the master's, which is
/// <paramref name="MasterWidth"/> by <paramref name="MasterHeight"/>.</summary>
internal sealed record PlateThumb(byte[] Png, int Width, int Height, double Scale, int MasterWidth, int MasterHeight);

/// <summary>
/// The photo beside every cell where the board can find it (owner, 2026-12-21: "always show the original input, where
/// possible"): a cell whose source wrote no photo (a cache, an export made without <c>--photo-tiles</c>) is shown the
/// session's stacked master from a bake the index found, cut at the cell. It is stretched by the board, not as the truth
/// was: one stretch per master (each channel's black point at a low quantile of its pixels, its median mapped to
/// <see cref="TargetMedian"/>), which the frame's label says. The bake is read and never written.
/// </summary>
/// <remarks>
/// A master is read whole (Lib has no FITS region read), so one read cuts the requested cell and the source's other cells
/// of the same session nearby, then releases the master; the cuts are kept within <see cref="TileBudgetBytes"/>, the
/// oldest dropped first. One read per master at a time (<see cref="_gates"/>): a page asks for a cell's frames together.
/// </remarks>
internal sealed class SessionPhotos(ILogger<SessionPhotos> logger)
{
    /// <summary>The median each channel is mapped to: a display choice of the board's, the tiles' own target.</summary>
    internal const double TargetMedian = 0.25;

    /// <summary>The black point's quantile when the source records none (the shipped star remover's).</summary>
    internal const double DefaultQuantile = 1e-5;

    /// <summary>The plate thumbnail's longer side, in pixels: the review shows where a cell sits on its plate, not detail.</summary>
    internal const int PlateSide = 480;

    private const int PlatesKept = 32;
    private const long TileBudgetBytes = 96L << 20;
    private const int CutsPerRead = 96;
    private static readonly TimeSpan NotFoundFor = TimeSpan.FromMinutes(2);

    private sealed record Stretch(float Divisor, float[] Black, double[] Balance);

    private readonly ConcurrentDictionary<string, DateTime> _hasMasters = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (BakeMaster? Master, DateTime CheckedUtc)> _found = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, double> _quantiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string Path, double Quantile), Stretch> _stretches = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string Path, double Quantile, int X, int Y, int Size), (TileData Tile, long Touched)> _tiles = new();
    private readonly ConcurrentDictionary<(string Path, double Quantile), (PlateThumb Thumb, long Touched)> _plates = new();
    private long _bytes;
    private long _clock;

    /// <summary>
    /// The newest bake (by its manifest's date) whose <c>session-masters</c> folder holds this session's master, or null. A
    /// bake is an export the index found whose frames are the night's own (no degrade command, no degradations).
    /// </summary>
    public BakeMaster? Find(IndexSnapshot snapshot, string sessionId)
    {
        if (_found.TryGetValue(sessionId, out var known)
            && (known.Master is { } m ? File.Exists(m.Path) : DateTime.UtcNow - known.CheckedUtc < NotFoundFor))
        {
            return known.Master;
        }
        BakeMaster? found = null;
        foreach (var bake in snapshot.Sources
            .Where(s => s.Kind == SourceKind.Export && s.Truth is { Sky: TruthSky.Photo, Draws: DrawKind.RealSubs })
            .OrderByDescending(s => s.Stamp.LastWriteUtc))
        {
            if (!HasMasters(bake.Folder))
            {
                continue;
            }
            var path = TrainingTruths.SessionMasterPath(bake.Folder, sessionId);
            if (File.Exists(path))
            {
                found = new BakeMaster(path, Path.GetFileName(Path.TrimEndingDirectorySeparator(bake.Folder)));
                break;
            }
        }
        _found[sessionId] = (found, DateTime.UtcNow);
        return found;
    }

    // The folder's existence is remembered once it is there; a bake still running has none yet, so "absent" is asked again after NotFoundFor.
    private bool HasMasters(string bakeFolder)
    {
        if (_hasMasters.ContainsKey(bakeFolder))
        {
            return true;
        }
        if (Directory.Exists(Path.Combine(bakeFolder, TrainingTruths.SessionMastersDirectoryName)))
        {
            _hasMasters[bakeFolder] = DateTime.UtcNow;
            return true;
        }
        return false;
    }

    /// <summary>The black point's quantile a source's own record states (a cache's <c>stretch_black_point_quantile</c>), else
    /// <see cref="DefaultQuantile"/>.</summary>
    public double QuantileOf(SourceEntry source)
        => source.Kind != SourceKind.Cache ? DefaultQuantile : _quantiles.GetOrAdd(source.Folder, folder =>
        {
            try
            {
                using var doc = JsonDocument.Parse(SharedRead.AllBytes(Path.Combine(folder, "meta.json")));
                return doc.RootElement.TryGetProperty("stretch_black_point_quantile", out var q) && q.ValueKind == JsonValueKind.Number
                    && q.GetDouble() is var value && value > 0 && value < 0.5 ? value : DefaultQuantile;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                return DefaultQuantile;
            }
        });

    /// <summary>
    /// The master cut at <paramref name="x"/>, <paramref name="y"/>, <paramref name="size"/> square, stretched; a pixel past
    /// the master's edge is NaN. <paramref name="alsoCut"/> are other origins of the same session the same read cuts too.
    /// </summary>
    public async Task<TileData?> CutAsync(BakeMaster master, double quantile, int x, int y, int size, IReadOnlyList<(int X, int Y)> alsoCut,
        CancellationToken cancellationToken)
    {
        var key = (master.Path, quantile, x, y, size);
        if (Touch(key) is { } cached)
        {
            return cached;
        }
        var gate = _gates.GetOrAdd(master.Path, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (Touch(key) is { } readMeanwhile)
            {
                return readMeanwhile;
            }
            return await Task.Run(() => ReadAndCut(master, quantile, x, y, size, alsoCut), cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The whole master small (<see cref="PlateSide"/> on its longer side), each pixel the mean of its block, stretched as the
    /// cuts are: made by the same read as a cut, or by a read of its own. The <see cref="PlatesKept"/> most recently asked are
    /// kept. Null when the master cannot be read.
    /// </summary>
    public async Task<PlateThumb?> PlateAsync(BakeMaster master, double quantile, CancellationToken cancellationToken)
    {
        var key = (master.Path, quantile);
        if (TouchPlate(key) is { } cached)
        {
            return cached;
        }
        var gate = _gates.GetOrAdd(master.Path, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (TouchPlate(key) is { } madeMeanwhile)
            {
                return madeMeanwhile;
            }
            return await Task.Run(() =>
            {
                if (!Image.TryReadFitsFile(master.Path, out var image))
                {
                    logger.LogWarning("{Master}: could not be read as a FITS image", master.Path);
                    return null;
                }
                try
                {
                    var stretch = _stretches.GetOrAdd(key, _ => StretchOf(image, quantile));
                    return KeepPlate(key, Plate(image, stretch.Divisor, stretch.Black, stretch.Balance, PlateSide));
                }
                finally
                {
                    image.Release();
                }
            }, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private PlateThumb? TouchPlate((string, double) key)
    {
        if (_plates.TryGetValue(key, out var entry))
        {
            _plates[key] = (entry.Thumb, Interlocked.Increment(ref _clock));
            return entry.Thumb;
        }
        return null;
    }

    private PlateThumb KeepPlate((string, double) key, PlateThumb thumb)
    {
        _plates[key] = (thumb, Interlocked.Increment(ref _clock));
        while (_plates.Count > PlatesKept && _plates.MinBy(kv => kv.Value.Touched).Key is var oldest)
        {
            _plates.TryRemove(oldest, out _);
        }
        return thumb;
    }

    /// <summary>
    /// The master shrunk to <paramref name="side"/> on its longer side: each pixel the mean of the block's finite pixels, then
    /// the stretch (a grey master is grey in all three), clipped to [0, 1], as an RGB PNG. A block with no finite pixel is black.
    /// </summary>
    internal static PlateThumb Plate(Image image, float divisor, ReadOnlySpan<float> black, ReadOnlySpan<double> balance, int side)
    {
        var (width, height) = (image.Width, image.Height);
        var block = Math.Max(1, (int)Math.Ceiling(Math.Max(width, height) / (double)side));
        var (tw, th) = ((width + block - 1) / block, (height + block - 1) / block);
        var rgb = new byte[tw * th * 3];
        for (var c = 0; c < 3; c++)
        {
            var channel = Math.Min(c, image.ChannelCount - 1);
            var plane = image.GetChannelSpan(channel);
            for (var ty = 0; ty < th; ty++)
            {
                for (var tx = 0; tx < tw; tx++)
                {
                    double sum = 0;
                    var n = 0;
                    for (var y = ty * block; y < Math.Min(height, (ty + 1) * block); y++)
                    {
                        for (var x = tx * block; x < Math.Min(width, (tx + 1) * block); x++)
                        {
                            var v = plane[y * width + x];
                            if (float.IsFinite(v))
                            {
                                sum += v;
                                n++;
                            }
                        }
                    }
                    var stretched = n == 0 ? 0.0 : Image.MidtonesTransferFunction(balance[channel], Math.Max(0f, (float)(sum / n) / divisor - black[channel]));
                    rgb[(ty * tw + tx) * 3 + c] = (byte)Math.Round(Math.Clamp(stretched, 0.0, 1.0) * 255.0);
                }
            }
        }
        return new PlateThumb(PngWriter.EncodeRgb8(rgb, tw, th), tw, th, 1.0 / block, width, height);
    }

    private TileData? Touch((string, double, int, int, int) key)
    {
        if (_tiles.TryGetValue(key, out var entry))
        {
            _tiles[key] = (entry.Tile, Interlocked.Increment(ref _clock));
            return entry.Tile;
        }
        return null;
    }

    private TileData? ReadAndCut(BakeMaster master, double quantile, int x, int y, int size, IReadOnlyList<(int X, int Y)> alsoCut)
    {
        if (!Image.TryReadFitsFile(master.Path, out var image))
        {
            logger.LogWarning("{Master}: could not be read as a FITS image", master.Path);
            return null;
        }
        try
        {
            var stretch = _stretches.GetOrAdd((master.Path, quantile), _ => StretchOf(image, quantile));
            if (!_plates.ContainsKey((master.Path, quantile)))
            {
                KeepPlate((master.Path, quantile), Plate(image, stretch.Divisor, stretch.Black, stretch.Balance, PlateSide));
            }
            var wanted = Cut(image, stretch, x, y, size);
            Keep((master.Path, quantile, x, y, size), wanted);
            foreach (var (ox, oy) in alsoCut.Take(CutsPerRead))
            {
                if (!_tiles.ContainsKey((master.Path, quantile, ox, oy, size)))
                {
                    Keep((master.Path, quantile, ox, oy, size), Cut(image, stretch, ox, oy, size));
                }
            }
            return wanted;
        }
        finally
        {
            image.Release();
        }
    }

    // Each channel's black point at the quantile and its median above it, in the unit range (Image.ModelInputDivisor), and the
    // balance mapping that median to the target.
    private static Stretch StretchOf(Image image, double quantile)
    {
        var divisor = image.ModelInputDivisor;
        var absent = image.AbsentPixels();
        var black = new float[image.ChannelCount];
        var balance = new double[image.ChannelCount];
        for (var c = 0; c < image.ChannelCount; c++)
        {
            var (point, shiftedMedian) = image.QuantileAndShiftedMedian(c, quantile, absent);
            black[c] = point / divisor;
            var median = shiftedMedian / divisor;
            balance[c] = median > 0f ? Image.MidtonesBalanceFor(median, TargetMedian) : 0.5;
        }
        return new Stretch(divisor, black, balance);
    }

    internal static TileData Cut(Image image, float divisor, ReadOnlySpan<float> black, ReadOnlySpan<double> balance, int x0, int y0, int size)
    {
        var channels = image.ChannelCount;
        var (width, height) = (image.Width, image.Height);
        var values = new float[channels * size * size];
        for (var c = 0; c < channels; c++)
        {
            var plane = image.GetChannelSpan(c);
            var offset = c * size * size;
            for (var dy = 0; dy < size; dy++)
            {
                var y = y0 + dy;
                for (var dx = 0; dx < size; dx++)
                {
                    var x = x0 + dx;
                    var v = (uint)x < (uint)width && (uint)y < (uint)height ? plane[y * width + x] : float.NaN;
                    values[offset + dy * size + dx] = float.IsNaN(v)
                        ? float.NaN
                        : (float)Image.MidtonesTransferFunction(balance[c], Math.Max(0f, v / divisor - black[c]));
                }
            }
        }
        return new TileData(values, channels, size, size);
    }

    private static TileData Cut(Image image, Stretch stretch, int x, int y, int size) => Cut(image, stretch.Divisor, stretch.Black, stretch.Balance, x, y, size);

    private void Keep((string, double, int, int, int) key, TileData tile)
    {
        if (_tiles.TryAdd(key, (tile, Interlocked.Increment(ref _clock))))
        {
            Interlocked.Add(ref _bytes, tile.Values.Length * sizeof(float));
        }
        while (Interlocked.Read(ref _bytes) > TileBudgetBytes && !_tiles.IsEmpty)
        {
            var oldest = _tiles.MinBy(kv => kv.Value.Touched).Key;
            if (_tiles.TryRemove(oldest, out var gone))
            {
                Interlocked.Add(ref _bytes, -gone.Tile.Values.Length * sizeof(float));
            }
        }
    }

    /// <summary>The words a page shows for where the photo came from, for a log line or a tooltip.</summary>
    public static string Describe(BakeMaster master, double quantile)
        => $"{master.BakeName}, black point at the {quantile.ToString("G3", CultureInfo.InvariantCulture)} quantile, median to {TargetMedian.ToString(CultureInfo.InvariantCulture)}";
}

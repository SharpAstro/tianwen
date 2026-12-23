using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using SharpAstro.Png;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Dataset.Training;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.IO;

namespace TrainingBoard;

/// <summary>A session's stacked master in a bake.</summary>
/// <param name="Origin">Which bake, for the photo's and the plate's labels: "from X" for the bake the source was cut from; for
/// another, that it may not line up with the cell, and why it was taken.</param>
internal sealed record BakeMaster(string Path, string Origin);

/// <summary>A whole master, small and stretched as the cuts are, as an RGB PNG of <paramref name="Width"/> by
/// <paramref name="Height"/>; one of its pixels is <paramref name="Scale"/> of the master's, which is
/// <paramref name="MasterWidth"/> by <paramref name="MasterHeight"/>.</summary>
internal sealed record PlateThumb(byte[] Png, int Width, int Height, double Scale, int MasterWidth, int MasterHeight);

/// <summary>
/// The rule a photo's black point is set by: a low quantile of each channel's pixels; and where the source's record states a
/// depth in sky noise beside its quantile, the truth's own rule, the depth bounded by that quantile
/// (<see cref="Image.TryBoundedSkyNoiseBlackPoint"/>, #2870), measured where the truth's was. By the quantile alone such a
/// cache's photo had another contrast than its truth, up to twice as grainy a sky, and on some tiles held at zero dark sky that
/// the truth shows (docs/plans/model-training-roadmap.md, "The photo beside every cell where the board can find it").
/// </summary>
/// <param name="Quantile">The quantile: the source's own, or <see cref="SessionPhotos.DefaultQuantile"/> where it records none.</param>
/// <param name="Depth">The depth in sky-noise sigma under the median, or null for a source that does not record both.</param>
/// <param name="WellCovered">With a depth, whether it is all measured over the master's well-covered area alone
/// (<see cref="WellCoveredStretch"/>), as the source records of its truths.</param>
internal readonly record struct PhotoBlackPoint(double Quantile, double? Depth = null, bool WellCovered = false)
{
    public override string ToString() => Depth is { } depth
        ? string.Create(CultureInfo.InvariantCulture, $"{depth:G3} sky-noise sigma under the median, bounded by the {Quantile:G3} quantile{(WellCovered ? ", over the well-covered area" : "")}")
        : string.Create(CultureInfo.InvariantCulture, $"at the {Quantile:G3} quantile");
}

/// <summary>
/// The photo beside every cell where the board can find it (owner, 2026-12-21: "always show the original input, where
/// possible"): a cell whose source wrote no photo (a cache, an export made without <c>--photo-tiles</c>) is shown the
/// session's stacked master from the bake it was cut from, cut at the cell; where that is not known or not there, from the
/// newest bake the index found, said so in the frame's label (<see cref="Find"/>). It is stretched by the board, on the whole
/// master: each channel's black point by <see cref="PhotoBlackPoint"/>'s rule, its median mapped to <see cref="TargetMedian"/>,
/// which the frame's label says. The bake is read and never written.
/// </summary>
/// <remarks>
/// A master is read whole (Lib has no FITS region read), so one read cuts the requested cell and the source's other cells
/// of the same session nearby, then releases the master; the cuts are kept within <see cref="TileBudgetBytes"/>, the
/// oldest dropped first. One read per master at a time (<see cref="_gates"/>), because a page asks for a cell's frames
/// together, and <see cref="MastersAtOnce"/> over all of them, because the to-fix list asks for a photo of every row in view and
/// a master is over 100 MB of floats.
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

    /// <summary>How many masters are read into memory at once, whoever asks.</summary>
    internal const int MastersAtOnce = 2;

    /// <summary>How long a session's master, or that it has none, is taken as found before the bakes are looked at again: a bake
    /// made since is then seen without a restart.</summary>
    private static readonly TimeSpan FoundFor = TimeSpan.FromMinutes(2);

    private sealed record Stretch(float Divisor, float[] Black, double[] Balance);

    private readonly ConcurrentDictionary<string, DateTime> _hasMasters = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string? Bake, string Session), (BakeMaster? Master, DateTime CheckedUtc)> _found = new();
    private readonly ConcurrentDictionary<string, PhotoBlackPoint> _blackPoints = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string Path, PhotoBlackPoint Rule), Stretch> _stretches = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _reads = new(MastersAtOnce, MastersAtOnce);
    private readonly ConcurrentDictionary<(string Path, PhotoBlackPoint Rule, int X, int Y, int Size), (TileData Tile, long Touched)> _tiles = new();
    private readonly ConcurrentDictionary<(string Path, PhotoBlackPoint Rule), (PlateThumb Thumb, long Touched)> _plates = new();
    private long _bytes;
    private long _clock;

    /// <summary>
    /// This session's master in the bake the source was cut from (<see cref="SourceEntry.Bake"/>), whose pixels its cells'
    /// origins are. Where the source does not name its bake, or that bake holds no such master or lies outside the roots, the
    /// newest bake (by its manifest's date) whose <c>session-masters</c> folder holds one, its
    /// <see cref="BakeMaster.Origin"/> saying that it may not line up; else null. A bake is an export the index found whose
    /// frames are the night's own (no degrade command, no degradations).
    /// </summary>
    public BakeMaster? Find(IndexSnapshot snapshot, SourceEntry? source, string sessionId)
    {
        var key = (source?.Bake, sessionId);
        if (_found.TryGetValue(key, out var known) && DateTime.UtcNow - known.CheckedUtc < FoundFor
            && (known.Master is not { } m || File.Exists(m.Path)))
        {
            return known.Master;
        }
        var found = InOwnBake(snapshot, source?.Bake, sessionId) ?? InNewestBake(snapshot, source?.Bake, sessionId);
        _found[key] = (found, DateTime.UtcNow);
        return found;
    }

    private static BakeMaster? InOwnBake(IndexSnapshot snapshot, string? ownBake, string sessionId)
        => ownBake is not null && BoardRoots.Inside(snapshot.Roots, ownBake) is { } folder
            && TrainingTruths.SessionMasterPath(folder, sessionId) is var path && File.Exists(path)
                ? new BakeMaster(path, $"from {NameOf(folder)}")
                : null;

    private BakeMaster? InNewestBake(IndexSnapshot snapshot, string? ownBake, string sessionId)
    {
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
                return new BakeMaster(path, ownBake is null
                    ? $"from {NameOf(bake.Folder)}, the newest bake with this session: may not line up with the cell"
                    : $"from {NameOf(bake.Folder)}, not the tile's own {NameOf(ownBake)}: may not line up with the cell");
            }
        }
        return null;
    }

    private static string NameOf(string bakeFolder) => Path.GetFileName(Path.TrimEndingDirectorySeparator(bakeFolder));

    // The folder's existence is remembered once it is there; a bake still running has none yet, so "absent" is asked again after FoundFor.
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

    /// <summary>The black point's rule for a source's photos: a cache's quantile where its <c>meta.json</c> states one
    /// (<see cref="CacheBlackPoint"/>), its whole rule where it states a depth beside it, else <see cref="DefaultQuantile"/>. A
    /// cache that states a depth alone keeps the board's quantile: its truth clips real dark sky (#2870), and its photo is there
    /// to show it.</summary>
    public PhotoBlackPoint BlackPointOf(SourceEntry? source)
        => source is not { Kind: SourceKind.Cache } ? new PhotoBlackPoint(DefaultQuantile) : _blackPoints.GetOrAdd(source.Folder, folder =>
        {
            try
            {
                var stated = CacheBlackPoint.Read(SharedRead.AllBytes(Path.Combine(folder, "meta.json")));
                return stated switch
                {
                    { Quantile: { } quantile, Sigma: { } depth } => new PhotoBlackPoint(quantile, depth, stated.WellCovered),
                    { Quantile: { } quantile } => new PhotoBlackPoint(quantile),
                    _ => new PhotoBlackPoint(DefaultQuantile),
                };
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                return new PhotoBlackPoint(DefaultQuantile);
            }
        });

    /// <summary>
    /// The master cut at <paramref name="x"/>, <paramref name="y"/>, <paramref name="size"/> square, stretched; a pixel past
    /// the master's edge is NaN. <paramref name="alsoCut"/> are other origins of the same session the same read cuts too.
    /// </summary>
    public Task<TileData?> CutAsync(BakeMaster master, PhotoBlackPoint rule, int x, int y, int size, IReadOnlyList<(int X, int Y)> alsoCut,
        CancellationToken cancellationToken)
        => KeptOrReadAsync(master, () => Touch((master.Path, rule, x, y, size)), () => ReadAndCut(master, rule, x, y, size, alsoCut), cancellationToken);

    // What is kept, else what a read of the master makes: one read of a master at a time, so the second of two that ask together
    // finds what the first kept, and MastersAtOnce over all masters. A read waits for its master first and for its turn second,
    // and holds a turn only while it reads, so the two never wait on each other.
    private async Task<T?> KeptOrReadAsync<T>(BakeMaster master, Func<T?> kept, Func<T?> read, CancellationToken cancellationToken) where T : class
    {
        if (kept() is { } cached)
        {
            return cached;
        }
        var gate = _gates.GetOrAdd(master.Path, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (kept() is { } readMeanwhile)
            {
                return readMeanwhile;
            }
            await _reads.WaitAsync(cancellationToken);
            try
            {
                return await Task.Run(read, cancellationToken);
            }
            finally
            {
                _reads.Release();
            }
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
    public Task<PlateThumb?> PlateAsync(BakeMaster master, PhotoBlackPoint rule, CancellationToken cancellationToken)
        => KeptOrReadAsync(master, () => TouchPlate((master.Path, rule)), () => ReadPlate(master, rule), cancellationToken);

    private PlateThumb? ReadPlate(BakeMaster master, PhotoBlackPoint rule)
    {
        var key = (master.Path, rule);
        if (!Image.TryReadFitsFile(master.Path, out var image))
        {
            logger.LogWarning("{Master}: could not be read as a FITS image", master.Path);
            return null;
        }
        try
        {
            var stretch = _stretches.GetOrAdd(key, _ => StretchOf(image, master.Path, rule));
            return KeepPlate(key, Plate(image, stretch.Divisor, stretch.Black, stretch.Balance, PlateSide));
        }
        finally
        {
            image.Release();
        }
    }

    private PlateThumb? TouchPlate((string, PhotoBlackPoint) key)
    {
        if (_plates.TryGetValue(key, out var entry))
        {
            _plates[key] = (entry.Thumb, Interlocked.Increment(ref _clock));
            return entry.Thumb;
        }
        return null;
    }

    private PlateThumb KeepPlate((string, PhotoBlackPoint) key, PlateThumb thumb)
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

    private TileData? Touch((string, PhotoBlackPoint, int, int, int) key)
    {
        if (_tiles.TryGetValue(key, out var entry))
        {
            _tiles[key] = (entry.Tile, Interlocked.Increment(ref _clock));
            return entry.Tile;
        }
        return null;
    }

    private TileData? ReadAndCut(BakeMaster master, PhotoBlackPoint rule, int x, int y, int size, IReadOnlyList<(int X, int Y)> alsoCut)
    {
        if (!Image.TryReadFitsFile(master.Path, out var image))
        {
            logger.LogWarning("{Master}: could not be read as a FITS image", master.Path);
            return null;
        }
        try
        {
            var stretch = _stretches.GetOrAdd((master.Path, rule), _ => StretchOf(image, master.Path, rule));
            if (!_plates.ContainsKey((master.Path, rule)))
            {
                KeepPlate((master.Path, rule), Plate(image, stretch.Divisor, stretch.Black, stretch.Balance, PlateSide));
            }
            var wanted = Cut(image, stretch, x, y, size);
            Keep((master.Path, rule, x, y, size), wanted);
            foreach (var (ox, oy) in alsoCut.Take(CutsPerRead))
            {
                if (!_tiles.ContainsKey((master.Path, rule, ox, oy, size)))
                {
                    Keep((master.Path, rule, ox, oy, size), Cut(image, stretch, ox, oy, size));
                }
            }
            return wanted;
        }
        finally
        {
            image.Release();
        }
    }

    // Each channel's black point by the rule and its median above it, in the unit range (Image.ModelInputDivisor), and the
    // balance mapping that median to the target. A channel with no sky noise to count a depth in takes the quantile alone.
    private static Stretch StretchOf(Image image, string path, PhotoBlackPoint rule)
    {
        var divisor = image.ModelInputDivisor;
        var absent = image.AbsentPixels();
        if (rule is { Depth: not null, WellCovered: true })
        {
            // As the exporter measured the truth: the unit range and every statistic over the area the coverage plane beside the
            // master gives, or the autocrop's estimate where there is none.
            var coverage = IntegrationFitsWriter.TryReadCoverageMap(path, out var plane) ? plane : null;
            try
            {
                var area = WellCoveredStretch.Area(image, coverage);
                absent = WellCoveredStretch.Excluding(image, absent, coverage, area);
                divisor = image.ModelInputDivisorWithin(area);
            }
            finally
            {
                coverage?.Release();
            }
        }
        var black = new float[image.ChannelCount];
        var balance = new double[image.ChannelCount];
        for (var c = 0; c < image.ChannelCount; c++)
        {
            if (rule.Depth is not { } depth || !image.TryBoundedSkyNoiseBlackPoint(c, depth, rule.Quantile, absent, out var point, out var medianAbove))
            {
                (point, medianAbove) = image.QuantileAndShiftedMedian(c, rule.Quantile, absent);
            }
            black[c] = point / divisor;
            var median = medianAbove / divisor;
            balance[c] = median > 0 ? Image.MidtonesBalanceFor(median, TargetMedian) : 0.5;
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

    private void Keep((string, PhotoBlackPoint, int, int, int) key, TileData tile)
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

    /// <summary>Where a photo came from and how it is stretched, as its frame's label, its caption and the plate's say it: the
    /// rule tells a photo stretched as its truth was from one that was not.</summary>
    public static string Describe(BakeMaster master, PhotoBlackPoint rule)
        => $"{master.Origin}, black point {rule}, median to {TargetMedian.ToString(CultureInfo.InvariantCulture)}";
}

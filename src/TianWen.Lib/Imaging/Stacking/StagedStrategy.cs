using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Geometry;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Stage each warped frame to disk, then tile-integrate from staging. One strategy, parameterised by its
/// <see cref="IStager"/>: <see cref="Footprint"/> stages float32 over each frame's non-NaN footprint AABB
/// (5-50% less disk than the full canvas, depending on mount motion), <see cref="Float16"/> stages the full
/// canvas as half precision (half the bytes, a small unpack cost on the read path, mantissa bits lost well
/// below the read-noise floor). Frames within the <see cref="FrameCache"/> strong tier never touch disk.
/// </summary>
public sealed class StagedStrategy : IIntegrationStrategy
{
    /// <summary>What differs between the two staged kinds: how many bytes a staged frame takes, what it costs to read
    /// back, how a spilled frame is written, and how the estimate words itself. Everything else is the strategy's.</summary>
    internal interface IStager
    {
        IntegrationStrategyKind Kind { get; }

        double FidelityScore { get; }

        /// <summary>Bytes one spilled frame takes on disk.</summary>
        long StagedBytesPerFrame(IntegrationProbe probe);

        /// <summary>CPU time to expand the spilled frames on read; zero when staging is float32.</summary>
        TimeSpan UnpackCost(IntegrationCostModel costs, IntegrationProbe probe, int diskFrames);

        /// <summary>Appended to the disk-bust rationale (may be empty).</summary>
        string DiskBustSuffix { get; }

        /// <summary>The "N cached + M spilled" wording for a run that spills at least one frame.</summary>
        string SpillNote(int strongCap, int diskFrames);

        /// <summary>Closes the rationale after the disk figure and the spill note.</summary>
        string RationaleEnd(string spillNote, DiskKind disk);

        /// <summary>Writes the spilled frame at <paramref name="path"/>.</summary>
        void Write(Image warped, string path, int index, IReadOnlyList<PixelRect>? footprints);
    }

    private sealed class FootprintStager(double footprintFraction) : IStager
    {
        public IntegrationStrategyKind Kind => IntegrationStrategyKind.FootprintStaged;

        /// <summary>Fractionally below tile-pipelined: full float32 precision retained, but a tiny bit of edge data is
        /// lost to the footprint crop vs the full union BB.</summary>
        public double FidelityScore => 0.95;

        public long StagedBytesPerFrame(IntegrationProbe probe) => (long)(probe.CanvasBytes * footprintFraction);

        public TimeSpan UnpackCost(IntegrationCostModel costs, IntegrationProbe probe, int diskFrames) => TimeSpan.Zero;

        public string DiskBustSuffix => $" (footprint {footprintFraction:P0})";

        public string SpillNote(int strongCap, int diskFrames) => $"{strongCap} cached + {diskFrames} spilled, {footprintFraction:P0} of canvas";

        public string RationaleEnd(string spillNote, DiskKind disk) => $"{spillNote}, {DiskLabel(disk)}";

        /// <summary>With a non-empty footprint for the index only that sub-region is staged (v2 format; the reader
        /// NaN-pads outside it); otherwise the full canvas (v1 format).</summary>
        public void Write(Image warped, string path, int index, IReadOnlyList<PixelRect>? footprints)
        {
            if (footprints is { Count: > 0 } && index < footprints.Count)
            {
                var fp = footprints[index];
                if (fp.Width > 0 && fp.Height > 0)
                {
                    StreamingFrameStaging.WriteWithFootprint(warped, path, fp);
                    return;
                }
            }

            StreamingFrameStaging.Write(warped, path);
        }

        private static string DiskLabel(DiskKind kind) => kind switch
        {
            DiskKind.Nvme => "NVMe",
            DiskKind.Ssd => "SSD",
            DiskKind.Hdd => "HDD (slow)",
            _ => "unknown disk",
        };
    }

    private sealed class Float16Stager : IStager
    {
        public IntegrationStrategyKind Kind => IntegrationStrategyKind.Float16Staged;

        /// <summary>Slight precision hit (10-bit mantissa vs 23) plus the footprint trim is not applied: below
        /// tile-pipelined but above chunked.</summary>
        public double FidelityScore => 0.92;

        /// <summary>Half the bytes of float32 (full canvas, sizeof(half) = 2).</summary>
        public long StagedBytesPerFrame(IntegrationProbe probe) => probe.CanvasBytes / 2;

        /// <summary>f16 to f32 unpack only for the spilled portion; cached frames slice straight from RAM.</summary>
        public TimeSpan UnpackCost(IntegrationCostModel costs, IntegrationProbe probe, int diskFrames)
        {
            var unpackPixels = (double)probe.CanvasBytes / sizeof(float) * diskFrames;
            var unpackMs = unpackPixels * costs.CpuNsPerFloat16Unpack / 1e6;
            return TimeSpan.FromMilliseconds(unpackMs);
        }

        public string DiskBustSuffix => "";

        public string SpillNote(int strongCap, int diskFrames) => $"{strongCap} cached + {diskFrames} spilled to disk";

        public string RationaleEnd(string spillNote, DiskKind disk) => $"{spillNote} (float16)";

        /// <summary>Pixel data stored as <see cref="Half"/>; the reader unpacks it on stripe reads. Footprints are ignored.</summary>
        public void Write(Image warped, string path, int index, IReadOnlyList<PixelRect>? footprints)
            => StreamingFrameStaging.WriteHalf(warped, path);
    }

    private readonly IntegrationCostModel _costs;
    private readonly IStager _stager;

    private StagedStrategy(IntegrationCostModel? costs, IStager stager, int? strongCapOverride = null)
    {
        _costs = costs ?? new IntegrationCostModel();
        _stager = stager;
        StrongCapOverride = strongCapOverride;
    }

    /// <summary>Stage the full warped canvas as float16.</summary>
    /// <param name="costs">Cost-model coefficients (default ok).</param>
    public static StagedStrategy Float16(IntegrationCostModel? costs = null) => new(costs, new Float16Stager());

    /// <summary>Test overload of <see cref="Float16(IntegrationCostModel?)"/> that fixes the strong cap (see <see cref="StrongCapOverride"/>).</summary>
    internal static StagedStrategy Float16(IntegrationCostModel? costs, int? strongCapOverride, bool readSpilledFramesFromDisk = false)
        => new(costs, new Float16Stager(), strongCapOverride) { ReadSpilledFramesFromDisk = readSpilledFramesFromDisk };

    /// <summary>Test overload of <see cref="Footprint(IntegrationCostModel?, double)"/> that fixes the strong cap (see <see cref="StrongCapOverride"/>).</summary>
    internal static StagedStrategy Footprint(IntegrationCostModel? costs, double footprintFraction, int? strongCapOverride, bool readSpilledFramesFromDisk = false)
        => new(costs, new FootprintStager(footprintFraction), strongCapOverride) { ReadSpilledFramesFromDisk = readSpilledFramesFromDisk };

    /// <summary>Stage float32 over each frame's non-NaN footprint.</summary>
    /// <param name="costs">Cost-model coefficients (default ok).</param>
    /// <param name="footprintFraction">Average per-frame non-NaN coverage as a fraction of the canvas. Defaults to 0.92
    /// (typical low-motion run); about 0.5 for sessions with meridian flips.</param>
    public static StagedStrategy Footprint(IntegrationCostModel? costs = null, double footprintFraction = 0.92)
        => new(costs, new FootprintStager(footprintFraction));

    public IntegrationStrategyKind Kind => _stager.Kind;

    public double FidelityScore => _stager.FidelityScore;

    public bool SupportsLiveStacking => false;

    /// <summary>Test seam: fixes the <see cref="FrameCache.StrongCap"/> RunAsync uses instead of deciding it from the host's RAM, so a small
    /// frame can be forced down the spilled (staged to disk) branch. Null, the default, decides as before.</summary>
    internal int? StrongCapOverride { get; }

    /// <summary>Test seam: a spilled frame's reader is not given the live image, so every read of it goes through the staged file.
    /// False, the default, keeps the live frame for the reader as before.</summary>
    internal bool ReadSpilledFramesFromDisk { get; init; }

    public StrategyFit Evaluate(IntegrationProbe probe, ResourceBudget budget)
    {
        var ramCap = budget.AllowedRam(probe) - probe.OutputRamBytes;
        if (ramCap <= 0)
        {
            return new StrategyFit(
                CanRun: false,
                EstimatedRamBytes: probe.OutputRamBytes,
                EstimatedDiskBytes: 0,
                EstimatedDuration: _costs.LoadAndCalibrateAllFrames(probe) + _costs.DebayerAllFrames(probe) + _costs.WarpAllFrames(probe) + _costs.StackAllFrames(probe),
                Rationale: $"output buffer alone ({Format.GB(probe.OutputRamBytes)}) busts RAM budget");
        }

        var tile = IntegrationTileSizing.Side(probe, ramCap);
        if (tile < 0)
        {
            return new StrategyFit(
                CanRun: false,
                EstimatedRamBytes: ramCap,
                EstimatedDiskBytes: 0,
                EstimatedDuration: _costs.LoadAndCalibrateAllFrames(probe) + _costs.DebayerAllFrames(probe) + _costs.WarpAllFrames(probe) + _costs.StackAllFrames(probe),
                Rationale: $"tile floor {IntegrationTileSizing.MinTileSide} px would need more than {Format.GB(ramCap)} for {probe.FrameCount} frames");
        }

        // Disk: per-frame staged bytes x N_spilled, write once + read once = 2x. Frames within the FrameCache
        // strong tier stay in RAM (no disk write, no read back, full float32 precision); only the overflow is
        // staged. The cap is sized on canvas bytes (worst case), as the runtime FrameCache.DecideCacheCap call is,
        // and fed the PROBE's budget, not this process's live GC state: planning has to answer for the host it
        // was told about. See the availableBytes remark on DecideCacheCap.
        var perFrameStaged = _stager.StagedBytesPerFrame(probe);
        var strongCap = FrameCache.DecideCacheCap(probe.FrameCount, probe.CanvasBytes,
            availableBytes: budget.AllowedRam(probe));
        var diskFrames = Math.Max(0, probe.FrameCount - strongCap);
        var diskBytes = perFrameStaged * diskFrames;
        var diskCap = budget.AllowedDisk(probe);
        if (diskBytes > diskCap)
        {
            return new StrategyFit(
                CanRun: false,
                EstimatedRamBytes: IntegrationTileSizing.TileRamBytes(tile, probe) + probe.OutputRamBytes,
                EstimatedDiskBytes: diskBytes,
                EstimatedDuration: _costs.LoadAndCalibrateAllFrames(probe) + _costs.DebayerAllFrames(probe) + _costs.WarpAllFrames(probe) + _costs.StackAllFrames(probe),
                Rationale: $"needs {Format.GB(diskBytes)} disk for {diskFrames}/{probe.FrameCount} spilled frames, cap {Format.GB(diskCap)}{_stager.DiskBustSuffix}");
        }

        var ram = IntegrationTileSizing.TileRamBytes(tile, probe) + probe.OutputRamBytes;

        // One sequential write pass + one sequential read pass per spilled frame. Seeks are roughly per-spilled-frame
        // + per-tile during the read back of spilled frames. Cached frames contribute zero IO.
        var tileCount = ((probe.CanvasWidth + tile - 1) / tile) * ((probe.CanvasHeight + tile - 1) / tile);
        var io = _costs.DiskIo(
            bytes: diskBytes * 2,
            seeks: diskFrames + tileCount * diskFrames,
            kind: probe.StagingDiskKind);
        var eta = _costs.LoadAndCalibrateAllFrames(probe) + _costs.DebayerAllFrames(probe) + _costs.WarpAllFrames(probe) + _costs.StackAllFrames(probe) + io
            + _stager.UnpackCost(_costs, probe, diskFrames);

        var spillNote = diskFrames == 0
            ? $"all {probe.FrameCount} frames fit in cache -> 0 disk"
            : _stager.SpillNote(strongCap, diskFrames);
        return new StrategyFit(
            CanRun: true,
            EstimatedRamBytes: ram,
            EstimatedDiskBytes: diskBytes,
            EstimatedDuration: eta,
            Rationale: $"tile {tile} px, {Format.GB(diskBytes)} disk -- {_stager.RationaleEnd(spillNote, probe.StagingDiskKind)}");
    }

    public async ValueTask<IntegrationResult> RunAsync(IntegrationJob job, CancellationToken ct)
    {
        Directory.CreateDirectory(job.StagingDir);

        // Per-frame stats are taken from the float32 warped image before staging so quantisation noise (float16) does
        // not bias the normalisation min/median. Every reader registers the warped Image so the integrator can slice
        // from RAM: on a roomy host all N frames stay alive end to end and disk reads collapse to RAM slices; a
        // spilled reader falls back to its staged file only when the cached image is gone.
        var staged = new List<StagedAlignedFrame>(job.ExpectedFrameCount);
        FrameCache? cache = null;
        using var drift = new FrameDrift.Reader();
        var swStrat = System.Diagnostics.Stopwatch.StartNew();
        var n = job.ExpectedFrameCount;
        try
        {
            var index = 0;
            await foreach (var warped in job.WarpedFrames(ct).WithCancellation(ct))
            {
                // Keyed on the cache being absent rather than on index == 0. They are the same instant (this is the
                // only assignment), and saying it this way lets every read below see a cache that exists, instead of
                // asserting it with a `!`.
                if (cache is null)
                {
                    var (c, w, h) = warped.Shape;
                    var frameBytes = (long)w * h * c * sizeof(float);
                    cache = new FrameCache(job.ExpectedFrameCount, StrongCapOverride ?? FrameCache.DecideCacheCap(job.ExpectedFrameCount, frameBytes));
                }

                var stats = job.StatsRect.Width > 0 && job.StatsRect.Height > 0
                    ? Normalizer.ComputeStats(warped, job.StatsRect)
                    : Normalizer.ComputeStats(warped);

                // Spill-to-disk: frames within the cache strong tier stay in RAM only (no write, no read back, no
                // quantisation noise; the in-memory reader holds its own strong ref). Frames past the cap are staged.
                StreamingFrameReader reader;
                if (index < cache.StrongCap)
                {
                    reader = StreamingFrameReader.InMemoryOnly(warped);
                }
                else
                {
                    var stagingPath = Path.Combine(job.StagingDir, $"frame_{index:D4}.bin");
                    _stager.Write(warped, stagingPath, index, job.FrameFootprints);
                    reader = new StreamingFrameReader(stagingPath);
                    if (!ReadSpilledFramesFromDisk)
                    {
                        reader.SetCachedImage(warped);
                    }
                }

                staged.Add(new StagedAlignedFrame(
                    reader,
                    warped.ImageMeta,
                    warped.MaxValue,
                    warped.Pedestal,
                    stats.PerChannelFloor,
                    stats.PerChannelMedian)
                {
                    // In the units the integrator combines in, which it takes from the same two statistics.
                    DriftBlocks = job.Options.ApplyNormalization
                        ? drift.Read(warped, stats.PerChannelFloor, Normalizer.ComputeScales(stats, job.Options.NormalizationTarget))
                        : drift.Read(warped),
                });

                cache.Set(index, warped);
                index++;
                job.Progress?.Report(new IntegrationProgress(IntegrationPhase.LoadingFrames, index, n, swStrat.Elapsed));
            }

            // Honour the selector's sink decision; null factory falls back to ArraySink inside StreamingIntegrator.
            // A tick per stripe combined.
            var first = staged[0].Reader;
            var masterSink = job.MasterSinkFactory?.Invoke(first.Channels, first.Width, first.Height);
            return StreamingIntegrator.Integrate(staged, job.Options, masterSink: masterSink, tick: IntegrationProgress.Ticks(job.Progress, swStrat));
        }
        finally
        {
            foreach (var s in staged) s.Dispose();
            try { Directory.Delete(job.StagingDir, recursive: true); }
            catch { /* best-effort; caller may inspect intermediates */ }
            // cache falls out of scope; FrameCache holds no native resources.
            _ = cache;
        }
    }
}

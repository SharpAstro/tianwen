using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Geometry;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Stage each warped frame to disk, then tile-integrate from staging. One strategy, parameterised by its
/// <see cref="IStager"/>: <see cref="Footprint"/> stages float32 over each frame's non-NaN footprint AABB
/// (5-50% less disk than the full canvas, depending on mount motion), <see cref="Float16"/> stages the full
/// canvas as half precision (half the bytes, a small unpack cost on the read path, mantissa bits lost well
/// below the read-noise floor). As many frames as the memory takes never touch the disk, and read back as those that do.
/// </summary>
/// <remarks>
/// <b>Several frames are made ready at the same time</b> (<see cref="IntegrationJob.FramesUnderWay"/>), each in one piece of work: made, asked for its statistics, and staged. Only its sky is read in the
/// stack's order, for it is read against the frames before it.
/// </remarks>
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

        /// <summary>Bytes that a sample takes in a frame that stays in memory.</summary>
        int BytesPerKeptSample { get; }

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

        /// <summary>Holds a frame in memory, and gives back of it what its file would. Says whether that is the frame itself, which the reader then releases.</summary>
        (StreamingFrameReader Reader, bool HoldsTheFrame) Keep(Image warped, int index, IReadOnlyList<PixelRect>? footprints);
    }

    private sealed class FootprintStager(double footprintFraction) : IStager
    {
        public IntegrationStrategyKind Kind => IntegrationStrategyKind.FootprintStaged;

        /// <summary>Fractionally below tile-pipelined: full float32 precision retained, but a tiny bit of edge data is
        /// lost to the footprint crop vs the full union BB.</summary>
        public double FidelityScore => 0.95;

        public long StagedBytesPerFrame(IntegrationProbe probe) => (long)(probe.CanvasBytes * footprintFraction);

        public int BytesPerKeptSample => sizeof(float);

        public TimeSpan UnpackCost(IntegrationCostModel costs, IntegrationProbe probe, int diskFrames) => TimeSpan.Zero;

        public string DiskBustSuffix => $" (footprint {footprintFraction:P0})";

        public string SpillNote(int strongCap, int diskFrames) => $"{strongCap} cached + {diskFrames} spilled, {footprintFraction:P0} of canvas";

        public string RationaleEnd(string spillNote, DiskKind disk) => $"{spillNote}, {DiskLabel(disk)}";

        /// <summary>With a non-empty footprint for the index only that sub-region is staged (v2 format; the reader
        /// NaN-pads outside it); otherwise the full canvas (v1 format).</summary>
        public void Write(Image warped, string path, int index, IReadOnlyList<PixelRect>? footprints)
        {
            if (FootprintOf(index, footprints) is { } footprint)
            {
                StreamingFrameStaging.WriteWithFootprint(warped, path, footprint);
            }
            else
            {
                StreamingFrameStaging.Write(warped, path);
            }
        }

        /// <summary>The file has every sample in full, so the frame itself says the same, within the same footprint.</summary>
        public (StreamingFrameReader Reader, bool HoldsTheFrame) Keep(Image warped, int index, IReadOnlyList<PixelRect>? footprints)
            => (StreamingFrameReader.AdoptInMemory(warped, FootprintOf(index, footprints) ?? new PixelRect(0, 0, warped.Width, warped.Height)), true);

        // Null for the full canvas.
        private static PixelRect? FootprintOf(int index, IReadOnlyList<PixelRect>? footprints)
            => footprints is not null && index < footprints.Count && !footprints[index].IsEmpty ? footprints[index] : null;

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

        public int BytesPerKeptSample => sizeof(short);

        /// <summary>f16 to f32 unpack for the spilled portion; that of the frames in memory is not worth counting.</summary>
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

        /// <summary>In half precision here too, or a stack would come out by how many of its frames the memory took.</summary>
        public (StreamingFrameReader Reader, bool HoldsTheFrame) Keep(Image warped, int index, IReadOnlyList<PixelRect>? footprints) => (StreamingFrameReader.HalfInMemory(warped), false);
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
    internal static StagedStrategy Float16(IntegrationCostModel? costs, int? strongCapOverride) => new(costs, new Float16Stager(), strongCapOverride);

    /// <summary>Test overload of <see cref="Footprint(IntegrationCostModel?, double)"/> that fixes the strong cap (see <see cref="StrongCapOverride"/>).</summary>
    internal static StagedStrategy Footprint(IntegrationCostModel? costs, double footprintFraction, int? strongCapOverride)
        => new(costs, new FootprintStager(footprintFraction), strongCapOverride);

    /// <summary>Stage float32 over each frame's non-NaN footprint.</summary>
    /// <param name="costs">Cost-model coefficients (default ok).</param>
    /// <param name="footprintFraction">Average per-frame non-NaN coverage as a fraction of the canvas. Defaults to 0.92
    /// (typical low-motion run); about 0.5 for sessions with meridian flips.</param>
    public static StagedStrategy Footprint(IntegrationCostModel? costs = null, double footprintFraction = 0.92)
        => new(costs, new FootprintStager(footprintFraction));

    public IntegrationStrategyKind Kind => _stager.Kind;

    public double FidelityScore => _stager.FidelityScore;

    public bool SupportsLiveStacking => false;

    /// <summary>Test seam: how many of the first frames stay in memory, the others going to the disk. Null, the default, goes by the memory that is free.</summary>
    internal int? StrongCapOverride { get; }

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

        // Disk: per-frame staged bytes x N_spilled, write once + read once = 2x. The frames that the memory takes
        // stay there (no disk write, no read back); only the overflow is
        // staged. The cap is sized on canvas bytes (worst case), as the run itself shares its memory out,
        // and fed the PROBE's budget, not this process's live GC state: planning has to answer for the host it
        // was told about. See the availableBytes remark on DecideCacheCap.
        var perFrameStaged = _stager.StagedBytesPerFrame(probe);
        var strongCap = FrameCache.DecideCacheCap(probe.FrameCount, probe.CanvasBytes / sizeof(float) * _stager.BytesPerKeptSample,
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

    /// <summary>A frame that has been put aside: its reader, its statistics where frames are normalised, and the frame itself, whose sky is still to be read.</summary>
    private readonly record struct Staged(Image Warped, StreamingFrameReader Reader, NormalizationStats? Stats, bool ReaderHoldsTheFrame);

    public async ValueTask<IntegrationResult> RunAsync(IntegrationJob job, CancellationToken ct)
    {
        Directory.CreateDirectory(job.StagingDir);

        var n = job.ExpectedFrameCount;
        var staged = new List<StagedAlignedFrame>(n);
        // Each in its frame's own place, so that one which was staged while another failed is let go of too: its file is open.
        var readers = new StreamingFrameReader?[n];
        using var drift = new FrameDrift.Reader();
        var swStrat = System.Diagnostics.Stopwatch.StartNew();
        // What is free is shared out once, before there is a frame: first to those under way, and of the rest as much as FrameCache allows to those that stay.
        var plane = (long)job.CanvasWidth * job.CanvasHeight;
        var underWay = StackingPipeline.PlanesPerLight * plane * sizeof(float);
        var budget = MemoryBudget.Current;
        var free = budget.FreeFor((3 * n * plane * _stager.BytesPerKeptSample) + (StackingPipeline.MostWholeFramesAtOnce * underWay));
        var atOnce = job.FramesUnderWay(free);
        var room = (long)(Math.Max(0, free - (atOnce * underWay)) * FrameCache.ScaledBudgetFraction(budget.TotalBytes));
        using var kept = Array2DPool<float>.Hold(atOnce * StackingPipeline.PlanesPerLight, job.CanvasHeight, job.CanvasWidth);
        try
        {
            await foreach (var frame in SideBySide.SelectAsync([.. Enumerable.Range(0, n)], atOnce, StageAsync, ct))
            {
                var (warped, stats) = (frame.Warped, frame.Stats);
                staged.Add(new StagedAlignedFrame(
                    frame.Reader,
                    warped.ImageMeta,
                    warped.MaxValue,
                    warped.Pedestal,
                    stats?.PerChannelFloor,
                    stats?.PerChannelMedian)
                {
                    // In the units the integrator combines in, which it takes from the same two statistics.
                    Sky = stats is null
                        ? drift.Read(warped)
                        : drift.Read(warped, stats.PerChannelFloor, Normalizer.ComputeScales(stats, job.Options.NormalizationTarget)),
                });
                if (!frame.ReaderHoldsTheFrame)
                {
                    warped.Release();
                }
                job.Progress?.Report(new IntegrationProgress(IntegrationPhase.LoadingFrames, staged.Count, n, swStrat.Elapsed));
            }

            // Honour the selector's sink decision; null factory falls back to ArraySink inside StreamingIntegrator.
            // A tick per stripe combined.
            var first = staged[0].Reader;
            var masterSink = job.MasterSinkFactory?.Invoke(first.Channels, first.Width, first.Height);
            return StreamingIntegrator.Integrate(staged, job.Options, masterSink: masterSink, tick: IntegrationProgress.Ticks(job.Progress, swStrat));
        }
        finally
        {
            foreach (var reader in readers)
            {
                reader?.Dispose();
            }
            try { Directory.Delete(job.StagingDir, recursive: true); }
            catch { /* best-effort; caller may inspect intermediates */ }
        }

        // It touches nothing that another frame's writes, but for the room, which is taken in whatever order they come: what a frame reads back as does not depend on where it lies.
        async Task<Staged> StageAsync(int index, CancellationToken token)
        {
            var warped = await job.WarpedFrameAt(index, token);
            // Of the frame as it was made, so that what staging rounds off does not bias the normalisation.
            var stats = job.Options.ApplyNormalization ? job.StatsOf(warped) : null;
            var (channels, width, height) = warped.Shape;
            var stays = StrongCapOverride is { } cap ? index < cap : Interlocked.Add(ref room, -((long)width * height * channels * _stager.BytesPerKeptSample)) >= 0;
            if (stays)
            {
                var (reader, holdsTheFrame) = _stager.Keep(warped, index, job.FrameFootprints);
                readers[index] = reader;
                return new Staged(warped, reader, stats, holdsTheFrame);
            }
            var path = Path.Combine(job.StagingDir, $"frame_{index:D4}.bin");
            _stager.Write(warped, path, index, job.FrameFootprints);
            var fromFile = new StreamingFrameReader(path);
            readers[index] = fromFile;
            return new Staged(warped, fromFile, stats, ReaderHoldsTheFrame: false);
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// #2735, the staged strategies: the float32 footprint-trimmed one and the float16 full-canvas one stage every warped frame the
/// same way and hand the staged frames to <see cref="StreamingIntegrator"/>, so each one's <c>RunAsync</c> must give the planes of
/// <see cref="StreamingIntegrator.Integrate"/> over in-memory frames carrying the same stats and drift blocks, bit for bit. The
/// cases print the SHA-256 of every plane (lines starting <c>PLANES</c>) and every <c>Evaluate</c> fit over a sweep of probes
/// (lines starting <c>FIT</c>), so a refactor can be compared with the output of the code before it.
/// </summary>
[Collection("Imaging")]
public class StagedStrategyTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    public enum Kind { Footprint, Float16 }

    /// <summary>The one place a test names how a strategy is built; the strong cap is the seam that forces frames down the spilled branch.</summary>
    private static IIntegrationStrategy Make(Kind kind, int? strongCap = null, double? footprintFraction = null, bool fromDisk = false) => kind switch
    {
        Kind.Footprint => StagedStrategy.Footprint(null, footprintFraction ?? 0.92, strongCap, fromDisk),
        _ => StagedStrategy.Float16(null, strongCap, fromDisk),
    };

    private static IPixelRejector? RejectorOf(string name) => name switch
    {
        "none" => null,
        _ => new SigmaClipRejector(),
    };

    /// <summary>The non-NaN bounding box of a frame, the footprint a warp would report for it.</summary>
    private static PixelRect FootprintOf(Image image)
    {
        var (channels, width, height) = image.Shape;
        int minX = width, minY = height, maxX = -1, maxY = -1;
        for (var c = 0; c < channels; c++)
        {
            var plane = image.GetChannelArray(c);
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    if (!float.IsNaN(plane[y, x]))
                    {
                        minX = Math.Min(minX, x);
                        maxX = Math.Max(maxX, x);
                        minY = Math.Min(minY, y);
                        maxY = Math.Max(maxY, y);
                    }
                }
            }
        }
        return maxX < 0 ? PixelRect.Empty : new PixelRect(minX, minY, maxX - minX + 1, maxY - minY + 1);
    }

    private static async IAsyncEnumerable<Image> Produce(IReadOnlyList<Image> frames, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var frame in frames)
        {
            ct.ThrowIfCancellationRequested();
            yield return frame;
            await Task.CompletedTask;
        }
    }

    private static byte[] BytesOf(Image image)
    {
        var (channels, width, height) = image.Shape;
        var bytes = new byte[channels * width * height * sizeof(int)];
        var at = 0;
        for (var c = 0; c < channels; c++)
        {
            var plane = image.GetChannelArray(c);
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    BitConverter.TryWriteBytes(bytes.AsSpan(at, sizeof(int)), BitConverter.SingleToInt32Bits(plane[y, x]));
                    at += sizeof(int);
                }
            }
        }
        return bytes;
    }

    private static string Digest(Image? image) => image is null ? "null" : Convert.ToHexString(SHA256.HashData(BytesOf(image)));

    private static string Planes(IntegrationResult r)
        => $"master={Digest(r.Master)} rejection={Digest(r.RejectionMap)} coverage={Digest(r.Coverage)} standardError={Digest(r.StandardError)} total={r.TotalRejections}";

    private static void ShouldBeBitEqual(Image? actual, Image? expected, string what)
    {
        if (expected is null)
        {
            actual.ShouldBeNull(what);
            return;
        }
        actual.ShouldNotBeNull(what);
        actual.Shape.ShouldBe(expected.Shape, what);
        var a = BytesOf(actual);
        var e = BytesOf(expected);
        a.AsSpan().SequenceEqual(e).ShouldBeTrue($"{what} differs bit for bit");
    }

    /// <summary>The reference: the same frames, stats (StatsRect-aware) and drift blocks, held in memory, through the streaming integrator.</summary>
    private static IntegrationResult Reference(IReadOnlyList<Image> images, IntegrationOptions options, PixelRect statsRect)
    {
        var staged = new List<StagedAlignedFrame>(images.Count);
        using var drift = new FrameDrift.Reader();
        foreach (var image in images)
        {
            var stats = statsRect.Width > 0 && statsRect.Height > 0
                ? Normalizer.ComputeStats(image, statsRect)
                : Normalizer.ComputeStats(image);
            staged.Add(new StagedAlignedFrame(StreamingFrameReader.InMemoryOnly(image), image.ImageMeta, image.MaxValue, image.Pedestal,
                stats.PerChannelFloor, stats.PerChannelMedian)
            {
                DriftBlocks = options.ApplyNormalization
                    ? drift.Read(image, stats.PerChannelFloor, Normalizer.ComputeScales(stats, options.NormalizationTarget))
                    : drift.Read(image),
            });
        }
        try
        {
            return StreamingIntegrator.Integrate(staged, options);
        }
        finally
        {
            foreach (var s in staged) s.Dispose();
        }
    }

    public static IEnumerable<object[]> Cases()
    {
        foreach (var kind in new[] { Kind.Footprint, Kind.Float16 })
        {
            foreach (var channels in new[] { 1, 3 })
            {
                foreach (var normalise in new[] { false, true })
                {
                    foreach (var rejector in new[] { "none", "sigma" })
                    {
                        foreach (var footprints in new[] { false, true })
                        {
                            foreach (var statsRect in new[] { false, true })
                            {
                                yield return [kind, channels, normalise, rejector, footprints, statsRect];
                            }
                        }
                    }
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task RunAsyncGivesTheStreamingIntegratorsPlanesForFramesHeldInCache(Kind kind, int channels, bool normalise, string rejector, bool footprints, bool statsRect)
    {
        var (digest, _) = await RunAndCompareAsync(kind, channels, normalise, rejector, footprints, statsRect, strongCap: null);
        output.WriteLine($"PLANES in-cache {kind} ch={channels} norm={normalise} rej={rejector} fp={footprints} stats={statsRect} {digest}");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task AFootprintStagedFrameReadsBackFromItsFileLosslesslyInsideItsFootprint(int channels)
    {
        // fromDisk: the spilled reader is not given the live frame, so every read goes through frame_NNNN.bin.
        var images = IntegrationColumnKernelTests.BuildFrames(channels);
        var options = new IntegrationOptions(Rejector: new SigmaClipRejector(), ApplyNormalization: true);
        var staging = Path.Combine(_folders.Create("staged-").FullName, "staging");
        var job = new IntegrationJob(ct => Produce(images, ct), images.Count, options, staging, PixelRect.Empty,
            FrameFootprints: images.Select(FootprintOf).ToList());

        var actual = await Make(Kind.Footprint, strongCap: 0, fromDisk: true).RunAsync(job, TestContext.Current.CancellationToken);
        var expected = Reference(images, options, PixelRect.Empty);

        ShouldBeBitEqual(actual.Master, expected.Master, "master");
        ShouldBeBitEqual(actual.RejectionMap, expected.RejectionMap, "rejection map");
        ShouldBeBitEqual(actual.Coverage, expected.Coverage, "coverage");
        ShouldBeBitEqual(actual.StandardError, expected.StandardError, "standard error");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task AFloat16StagedFrameReadsBackFromItsFileAsItsHalfPrecisionRoundTrip(int channels)
    {
        var images = IntegrationColumnKernelTests.BuildFrames(channels);
        var options = new IntegrationOptions(Rejector: null, ApplyNormalization: false);
        var staging = Path.Combine(_folders.Create("staged-").FullName, "staging");
        var job = new IntegrationJob(ct => Produce(images, ct), images.Count, options, staging, PixelRect.Empty);

        var actual = await Make(Kind.Float16, strongCap: 0, fromDisk: true).RunAsync(job, TestContext.Current.CancellationToken);

        // The reference holds the same frames quantised to half precision, so a broken Write or Read of the file fails.
        var quantised = new List<Image>(images.Count);
        foreach (var image in images)
        {
            var (c, w, h) = image.Shape;
            var planes = new float[c][,];
            for (var ch = 0; ch < c; ch++)
            {
                var src = image.GetChannelArray(ch);
                var dst = new float[h, w];
                for (var y = 0; y < h; y++)
                {
                    for (var x = 0; x < w; x++)
                    {
                        dst[y, x] = (float)(Half)src[y, x];
                    }
                }
                planes[ch] = dst;
            }
            quantised.Add(new Image(planes, image.BitDepth, image.MaxValue, image.MinValue, image.Pedestal, image.ImageMeta));
        }
        var expected = Reference(quantised, options, PixelRect.Empty);

        ShouldBeBitEqual(actual.Master, expected.Master, "master");
        ShouldBeBitEqual(actual.Coverage, expected.Coverage, "coverage");
    }


    [Theory]
    [InlineData(Kind.Footprint, 1, true, "sigma", true)]
    [InlineData(Kind.Footprint, 3, true, "sigma", false)]
    [InlineData(Kind.Footprint, 3, false, "none", true)]
    [InlineData(Kind.Float16, 1, true, "sigma", false)]
    [InlineData(Kind.Float16, 3, true, "sigma", true)]
    [InlineData(Kind.Float16, 3, false, "none", false)]
    public async Task RunAsyncGivesTheStreamingIntegratorsPlanesWhenEveryFrameIsStagedToDisk(Kind kind, int channels, bool normalise, string rejector, bool footprints)
    {
        // A strong cap of 0 sends every frame down the spilled branch: the stager's write runs for each. The spilled reader still
        // slices the LIVE frame from RAM while this test holds it (SetCachedImage keeps a weak reference the test's list keeps alive),
        // so this proves the write runs and the parity holds; the read-back through the file is the fromDisk tests below.
        var (digest, staged) = await RunAndCompareAsync(kind, channels, normalise, rejector, footprints, statsRect: true, strongCap: 0);
        output.WriteLine($"PLANES spilled {kind} ch={channels} norm={normalise} rej={rejector} fp={footprints} {digest}");
        staged.ShouldBe(0, "RunAsync deletes its staging folder");
    }

    private async Task<(string Digest, int LeftBehind)> RunAndCompareAsync(Kind kind, int channels, bool normalise, string rejector, bool footprints, bool statsRect, int? strongCap)
    {
        var images = IntegrationColumnKernelTests.BuildFrames(channels);
        var (_, width, height) = images[0].Shape;
        var rect = statsRect ? new PixelRect(12, 0, width - 12, height - 6) : PixelRect.Empty;
        var options = new IntegrationOptions(Rejector: RejectorOf(rejector), ApplyNormalization: normalise);
        var staging = Path.Combine(_folders.Create("staged-").FullName, "staging");

        var job = new IntegrationJob(
            ct => Produce(images, ct),
            images.Count,
            options,
            staging,
            rect,
            FrameFootprints: footprints ? images.Select(FootprintOf).ToList() : null);

        var actual = await Make(kind, strongCap).RunAsync(job, TestContext.Current.CancellationToken);
        var expected = Reference(images, options, rect);

        ShouldBeBitEqual(actual.Master, expected.Master, "master");
        ShouldBeBitEqual(actual.RejectionMap, expected.RejectionMap, "rejection map");
        ShouldBeBitEqual(actual.Coverage, expected.Coverage, "coverage");
        ShouldBeBitEqual(actual.StandardError, expected.StandardError, "standard error");
        actual.TotalRejections.ShouldBe(expected.TotalRejections);
        actual.FrameCount.ShouldBe(expected.FrameCount);

        return (Planes(actual), Directory.Exists(staging) ? Directory.GetFileSystemEntries(staging).Length : 0);
    }

    [Fact]
    public void EvaluateAnswersTheSameFitForEveryProbe()
    {
        var budget = new ResourceBudget();
        var sb = new StringBuilder();
        foreach (var kind in new[] { Kind.Footprint, Kind.Float16 })
        {
            foreach (var fraction in kind == Kind.Footprint ? new[] { 0.92, 0.5, 1.0 } : new[] { 0.92 })
            {
                var strategy = Make(kind, footprintFraction: fraction);
                foreach (var frames in new[] { 1, 10, 200, 5000 })
                {
                    foreach (var (cw, ch) in new[] { (512, 512), (3024, 3015) })
                    {
                        foreach (var channels in new[] { 1, 3 })
                        {
                            foreach (var ram in new[] { 8L << 20, 64L << 20, 4L << 30, 64L << 30 })
                            {
                                foreach (var disk in new[] { 1L << 20, 10L << 30, 1L << 40 })
                                {
                                    foreach (var diskKind in Enum.GetValues<DiskKind>())
                                    {
                                        var probe = new IntegrationProbe(frames, cw, ch, channels, cw, ch, ram, disk, "staging", SensorType.Monochrome, diskKind, FreeRamBytes: ram);
                                        var fit = strategy.Evaluate(probe, budget);
                                        sb.Append("FIT ").Append(kind).Append(" fp=").Append(fraction.ToString("R", System.Globalization.CultureInfo.InvariantCulture))
                                            .Append(" frames=").Append(frames).Append(" canvas=").Append(cw).Append('x').Append(ch).Append("x").Append(channels)
                                            .Append(" ram=").Append(ram).Append(" disk=").Append(disk).Append(" kind=").Append(diskKind)
                                            .Append(" canRun=").Append(fit.CanRun).Append(" estRam=").Append(fit.EstimatedRamBytes).Append(" estDisk=").Append(fit.EstimatedDiskBytes)
                                            .Append(" eta=").Append(fit.EstimatedDuration.Ticks).Append(" floorRam=").Append(fit.FloorRamBytes)
                                            .Append(" why=").Append(fit.Rationale).Append('\n');
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        var all = sb.ToString();
        foreach (var line in all.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            output.WriteLine(line);
        }
        all.ShouldContain("canRun=True");
        all.ShouldContain("canRun=False");
    }

#pragma warning disable CS0618 // the obsolete forwarders are what this test is about
    /// <summary>The published classes kept for compatibility: each pair is (obsolete forwarder, the one StagedStrategy it forwards to).</summary>
    private static (IIntegrationStrategy Forwarder, IIntegrationStrategy Strategy) ObsoletePair(Kind kind, double footprintFraction) => kind switch
    {
        Kind.Footprint => (new FootprintStagedStrategy(null, footprintFraction), StagedStrategy.Footprint(null, footprintFraction)),
        _ => (new Float16StagedStrategy(), StagedStrategy.Float16()),
    };
#pragma warning restore CS0618

    [Theory]
    [InlineData(Kind.Footprint, 0.92)]
    [InlineData(Kind.Footprint, 0.5)]
    [InlineData(Kind.Float16, 0.92)]
    public void TheObsoleteClassesAnswerWhatTheOneStagedStrategyAnswers(Kind kind, double footprintFraction)
    {
        var (forwarder, strategy) = ObsoletePair(kind, footprintFraction);
        forwarder.Kind.ShouldBe(strategy.Kind);
        forwarder.FidelityScore.ShouldBe(strategy.FidelityScore);
        forwarder.SupportsLiveStacking.ShouldBe(strategy.SupportsLiveStacking);

        var budget = new ResourceBudget();
        var seen = new HashSet<bool>();
        foreach (var frames in new[] { 1, 200, 5000 })
        {
            foreach (var (cw, ch) in new[] { (512, 512), (3024, 3015) })
            {
                foreach (var channels in new[] { 1, 3 })
                {
                    foreach (var ram in new[] { 8L << 20, 4L << 30, 64L << 30 })
                    {
                        foreach (var disk in new[] { 1L << 20, 1L << 40 })
                        {
                            foreach (var diskKind in Enum.GetValues<DiskKind>())
                            {
                                var probe = new IntegrationProbe(frames, cw, ch, channels, cw, ch, ram, disk, "staging", SensorType.Monochrome, diskKind, FreeRamBytes: ram);
                                var expected = strategy.Evaluate(probe, budget);
                                var actual = forwarder.Evaluate(probe, budget);
                                var what = $"{kind} frames={frames} canvas={cw}x{ch}x{channels} ram={ram} disk={disk} kind={diskKind}";
                                actual.CanRun.ShouldBe(expected.CanRun, what);
                                actual.EstimatedRamBytes.ShouldBe(expected.EstimatedRamBytes, what);
                                actual.EstimatedDiskBytes.ShouldBe(expected.EstimatedDiskBytes, what);
                                actual.EstimatedDuration.ShouldBe(expected.EstimatedDuration, what);
                                actual.FloorRamBytes.ShouldBe(expected.FloorRamBytes, what);
                                actual.Rationale.ShouldBe(expected.Rationale, what);
                                seen.Add(actual.CanRun);
                            }
                        }
                    }
                }
            }
        }
        seen.Count.ShouldBe(2, "the sweep reaches both a fit that runs and one that does not");
    }

    [Theory]
    [InlineData(Kind.Footprint, 1)]
    [InlineData(Kind.Footprint, 3)]
    [InlineData(Kind.Float16, 1)]
    [InlineData(Kind.Float16, 3)]
    public async Task TheObsoleteClassesRunToTheOneStagedStrategysPlanes(Kind kind, int channels)
    {
        var (forwarder, strategy) = ObsoletePair(kind, 0.92);
        var images = IntegrationColumnKernelTests.BuildFrames(channels);
        var options = new IntegrationOptions(Rejector: new SigmaClipRejector(), ApplyNormalization: true);
        var footprints = images.Select(FootprintOf).ToList();

        IntegrationJob JobIn(string prefix) => new(ct => Produce(images, ct), images.Count, options,
            Path.Combine(_folders.Create(prefix).FullName, "staging"), PixelRect.Empty, FrameFootprints: footprints);

        var actual = await forwarder.RunAsync(JobIn("forwarder-"), TestContext.Current.CancellationToken);
        var expected = await strategy.RunAsync(JobIn("staged-"), TestContext.Current.CancellationToken);

        ShouldBeBitEqual(actual.Master, expected.Master, "master");
        ShouldBeBitEqual(actual.RejectionMap, expected.RejectionMap, "rejection map");
        ShouldBeBitEqual(actual.Coverage, expected.Coverage, "coverage");
        ShouldBeBitEqual(actual.StandardError, expected.StandardError, "standard error");
        actual.TotalRejections.ShouldBe(expected.TotalRejections);
        actual.FrameCount.ShouldBe(expected.FrameCount);
    }

    [Fact]
    public void TheKindsAndFidelityScoresAreTheirOwn()
    {
        Make(Kind.Footprint).Kind.ShouldBe(IntegrationStrategyKind.FootprintStaged);
        Make(Kind.Float16).Kind.ShouldBe(IntegrationStrategyKind.Float16Staged);
        Make(Kind.Footprint).FidelityScore.ShouldBe(0.95);
        Make(Kind.Float16).FidelityScore.ShouldBe(0.92);
        Make(Kind.Footprint).SupportsLiveStacking.ShouldBeFalse();
        Make(Kind.Float16).SupportsLiveStacking.ShouldBeFalse();
    }
}

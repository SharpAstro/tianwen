using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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
public class StagedStrategyTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    public enum Kind { Footprint, Float16 }

    /// <summary>The one place a test names how a strategy is built; the strong cap is the seam that forces frames down the spilled branch.</summary>
    private static IIntegrationStrategy Make(Kind kind, int? strongCap = null, double? footprintFraction = null) => kind switch
    {
        Kind.Footprint => StagedStrategy.Footprint(null, footprintFraction ?? 0.92, strongCap),
        _ => StagedStrategy.Float16(null, strongCap),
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

    /// <summary>What a frame reads back as once it is staged, be that in memory or on the disk: itself, or each of its samples rounded to half precision.</summary>
    private static Image ReadBack(Image image, Kind kind)
    {
        if (kind is not Kind.Float16)
        {
            return image;
        }
        var (channels, width, height) = image.Shape;
        var planes = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            var from = image.GetChannelArray(c);
            planes[c] = new float[height, width];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    planes[c][y, x] = (float)(Half)from[y, x];
                }
            }
        }
        return new Image(planes, image.BitDepth, image.MaxValue, image.MinValue, image.Pedestal, image.ImageMeta);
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

    /// <summary>The reference: the same frames as they read back, with the stats (StatsRect-aware) and drift blocks of the frames as they were made, held in memory, through the streaming integrator.</summary>
    private static IntegrationResult Reference(IReadOnlyList<Image> images, IntegrationOptions options, PixelRect statsRect, Kind kind)
    {
        var staged = new List<StagedAlignedFrame>(images.Count);
        using var drift = new FrameDrift.Reader();
        foreach (var image in images)
        {
            var stats = statsRect.Width > 0 && statsRect.Height > 0
                ? Normalizer.ComputeStats(image, statsRect)
                : Normalizer.ComputeStats(image);
            staged.Add(new StagedAlignedFrame(StreamingFrameReader.InMemoryOnly(ReadBack(image, kind)), image.ImageMeta, image.MaxValue, image.Pedestal,
                stats.PerChannelFloor, stats.PerChannelMedian)
            {
                Sky = options.ApplyNormalization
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
    public async Task RunAsyncGivesTheStreamingIntegratorsPlanesForFramesHeldInMemory(Kind kind, int channels, bool normalise, string rejector, bool footprints, bool statsRect)
    {
        var (digest, _) = await RunAndCompareAsync(kind, channels, normalise, rejector, footprints, statsRect, strongCap: null);
        output.WriteLine($"PLANES in-memory {kind} ch={channels} norm={normalise} rej={rejector} fp={footprints} stats={statsRect} {digest}");
    }

    /// <summary>
    /// How many of the frames stayed in memory is no part of a stack: none, some or all of them give the same planes to the bit. A half precision stack was another one for each frame that the disk took, and for
    /// one of those it was the garbage collector's to say whether it came back rounded, from its file, or as it was made. A frame's footprint may be tighter than what it shows, as here: its file ends there,
    /// and so does what stays in memory.
    /// </summary>
    [Theory]
    [InlineData(Kind.Footprint)]
    [InlineData(Kind.Float16)]
    public async Task HowManyFramesTheMemoryTookIsNoPartOfTheResult(Kind kind)
    {
        var images = IntegrationColumnKernelTests.BuildFrames(3);
        var options = new IntegrationOptions(Rejector: new SigmaClipRejector(), ApplyNormalization: true);
        async Task<string> PlanesWith(int strongCap)
        {
            var job = new IntegrationJob((i, _) => Task.FromResult(images[i]), images.Count, options, Path.Combine(_folders.Create("staged-").FullName, "staging"), PixelRect.Empty,
                FrameFootprints: [.. images.Select(FootprintOf).Select(static f => new PixelRect(f.X + 2, f.Y + 1, f.Width - 5, f.Height - 3))]);
            return Planes(await Make(kind, strongCap).RunAsync(job, TestContext.Current.CancellationToken));
        }

        var onTheDisk = await PlanesWith(0);

        (await PlanesWith(4)).ShouldBe(onTheDisk, "four of them in memory");
        (await PlanesWith(images.Count)).ShouldBe(onTheDisk, "all of them in memory");
    }

    /// <summary>
    /// As many frames stay in memory as the budget has room for beside the light that is under way, and the others go to the disk. In half precision a frame takes half the room, so twice as many stay.
    /// </summary>
    [Theory]
    [InlineData(Kind.Footprint, 4)]
    [InlineData(Kind.Float16, 9)]
    public async Task AsManyFramesStayInMemoryAsTheBudgetHasRoomFor(Kind kind, int inMemory)
    {
        var images = IntegrationColumnKernelTests.BuildFrames(1);
        var (_, width, height) = images[0].Shape;
        var staging = Path.Combine(_folders.Create("staged-").FullName, "staging");
        var onTheDisk = 0;
        var job = new IntegrationJob((i, _) =>
        {
            // One at a time, so that every frame before this one has its place.
            onTheDisk = Directory.GetFiles(staging).Length;
            return Task.FromResult(images[i]);
        }, images.Count, new IntegrationOptions(), staging, PixelRect.Empty, CanvasWidth: width, CanvasHeight: height) { FramesAtOnce = 1 };
        // Room for a little over four and a half frames of single precision, beside the light.
        var frame = width * height * sizeof(float);
        using var scope = MemoryBudget.Scope(new MemoryBudget((long)((StackingPipeline.PlanesPerLight * frame) + (4.7 * frame / FrameCache.ScaledBudgetFraction(0)))));

        await Make(kind).RunAsync(job, TestContext.Current.CancellationToken);

        onTheDisk.ShouldBe(images.Count - 1 - inMemory, "of the frames before the last one");
    }

    /// <summary>
    /// Several frames are under way at once, and which of them is done first changes nothing: here the first of every four waits for the other three. Each is asked for once, and is given back once it has been
    /// read, never before: from there on its planes are somebody else's. Frames that were asked for one by one would wait for ever, hence the deadline.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData(Kind.Footprint, 0)]
    [InlineData(Kind.Footprint, 5)]
    [InlineData(Kind.Float16, 0)]
    [InlineData(Kind.Float16, 5)]
    public async Task FramesAreMadeReadySideBySideAndGivenBack(Kind kind, int strongCap)
    {
        const int AtOnce = 4;
        var images = IntegrationColumnKernelTests.BuildFrames(3);
        var options = new IntegrationOptions(Rejector: new SigmaClipRejector(), ApplyNormalization: true);
        var made = images.Select(static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var (asked, back) = (new int[images.Count], new int[images.Count]);
        async Task<Image> MakeAsync(int i, CancellationToken token)
        {
            Interlocked.Increment(ref asked[i]);
            if (i % AtOnce == 0)
            {
                await Task.WhenAll(made.Skip(i + 1).Take(AtOnce - 1).Select(static each => each.Task)).WaitAsync(token);
            }
            var frame = Lent(images[i], () => Interlocked.Increment(ref back[i]));
            made[i].SetResult();
            return frame;
        }
        var job = new IntegrationJob(MakeAsync, images.Count, options, Path.Combine(_folders.Create("staged-").FullName, "staging"), PixelRect.Empty) { FramesAtOnce = AtOnce };

        var actual = await Make(kind, strongCap).RunAsync(job, TestContext.Current.CancellationToken);

        Planes(actual).ShouldBe(Planes(Reference(images, options, PixelRect.Empty, kind)));
        asked.ShouldAllBe(static n => n == 1);
        back.ShouldAllBe(static n => n == 3, "each of its three planes");
    }

    /// <summary>How many frames are made at once is worked out from the canvas. A job that does not state it has one at a time, however much is free, and whoever says how many gets them.</summary>
    [Fact]
    public void AJobThatDoesNotStateItsCanvasMakesOneFrameAtATime()
    {
        var job = new IntegrationJob(static (_, _) => throw new InvalidOperationException("no frame was asked for"), 8, new IntegrationOptions(), "staging", PixelRect.Empty);

        job.FramesUnderWay(long.MaxValue).ShouldBe(1);
        (job with { CanvasWidth = 100 }).FramesUnderWay(long.MaxValue).ShouldBe(1, "half a canvas is none");
        (job with { CanvasWidth = 100, CanvasHeight = 100 }).FramesUnderWay(long.MaxValue).ShouldBe(Math.Min(StackingPipeline.MostWholeFramesAtOnce, Environment.ProcessorCount));
        (job with { FramesAtOnce = 3 }).FramesUnderWay(0).ShouldBe(3);
    }

    /// <summary>A copy of a frame whose planes are lent: once it is released they are full of not-a-number, as they might be of anything.</summary>
    private static Image Lent(Image image, Action onReturn)
    {
        var channels = System.Collections.Immutable.ImmutableArray.CreateBuilder<Channel>(image.ChannelCount);
        for (var c = 0; c < image.ChannelCount; c++)
        {
            var plane = image.GetChannelArray(c).Copy();
            channels.Add(new Channel(plane, default, image.MinValue, image.MaxValue, (byte)c)
            {
                Buffer = new ChannelBuffer(plane, returned =>
                {
                    onReturn();
                    MemoryMarshal.CreateSpan(ref returned[0, 0], returned.Length).Fill(float.NaN);
                }),
            });
        }
        return new Image(channels.MoveToImmutable(), image.BitDepth, image.Pedestal, image.ImageMeta);
    }

    /// <summary>One frame that cannot be made ends the stack with its own words, and nothing stays behind: not the folder, nor a file in it that is still open.</summary>
    [Theory]
    [InlineData(Kind.Footprint)]
    [InlineData(Kind.Float16)]
    public async Task AFrameThatFailsLeavesNothingBehind(Kind kind)
    {
        var images = IntegrationColumnKernelTests.BuildFrames(1);
        var staging = Path.Combine(_folders.Create("staged-").FullName, "staging");
        var job = new IntegrationJob((i, _) => i == 6 ? throw new IOException("the seventh is not there") : Task.FromResult(images[i]), images.Count, new IntegrationOptions(), staging, PixelRect.Empty)
        {
            FramesAtOnce = 4,
        };

        var failure = await Should.ThrowAsync<IOException>(async () => await Make(kind, strongCap: 0).RunAsync(job, TestContext.Current.CancellationToken));

        failure.Message.ShouldBe("the seventh is not there");
        Directory.Exists(staging).ShouldBeFalse();
    }

    [Theory]
    [InlineData(Kind.Footprint, 1, true, "sigma", true)]
    [InlineData(Kind.Footprint, 3, true, "sigma", false)]
    [InlineData(Kind.Footprint, 3, true, "sigma", true)]
    [InlineData(Kind.Footprint, 3, false, "none", true)]
    [InlineData(Kind.Float16, 1, true, "sigma", false)]
    [InlineData(Kind.Float16, 3, true, "sigma", true)]
    [InlineData(Kind.Float16, 3, false, "none", false)]
    public async Task RunAsyncGivesTheStreamingIntegratorsPlanesWhenEveryFrameIsStagedToDisk(Kind kind, int channels, bool normalise, string rejector, bool footprints)
    {
        // A strong cap of 0 sends every frame down the spilled branch: each is written to frame_NNNN.bin and read back from there,
        // the footprint's to the bit, the half precision one as the same samples rounded to it, so a broken write or read fails.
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
            (i, _) => Task.FromResult(images[i]),
            images.Count,
            options,
            staging,
            rect,
            FrameFootprints: footprints ? images.Select(FootprintOf).ToList() : null);

        var actual = await Make(kind, strongCap).RunAsync(job, TestContext.Current.CancellationToken);
        var expected = Reference(images, options, rect, kind);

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

        IntegrationJob JobIn(string prefix) => new((i, _) => Task.FromResult(images[i]), images.Count, options,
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

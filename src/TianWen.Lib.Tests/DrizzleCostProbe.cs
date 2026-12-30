using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Where a rejecting drizzle's time goes, per frame, on real lights: the load, the calibration, the
/// medians of its colours, its sky read place by place, and each of the three deposit kernels (plain,
/// moments, clipped), which put a photosite on the stack's level and take its sky off as they go. Both
/// passes load every light from its disk, so the first is load + calibrate + medians + sky + moments and the
/// second load + calibrate + clipped, and the question is which of those a faster rejection has to attack.
/// And how many frames at once are worth preparing (<see cref="HowManyFramesAtOnceAreWorthIt"/>).
/// </summary>
/// <remarks>
/// <para>Set <c>TIANWEN_DRIZZLE_COST_PROBE</c> to a folder of RGGB lights (the first
/// <c>TIANWEN_DRIZZLE_COST_PROBE_FRAMES</c>, default 12, are used). The calibration is synthetic, a
/// copy of the first frame as dark and flat, because only its arithmetic is being timed; the transform
/// is a small rotation plus a dither step per frame, like a session's.</para>
/// </remarks>
public sealed class DrizzleCostProbe(ITestOutputHelper output)
{
    private const int Margin = 16;

    /// <summary>The lights that the probe was given, a calibration for them, and where each is put on the canvas.</summary>
    private sealed record Lights(string Root, List<FrameInfo> Frames, Calibrator Calibrator, int Width, int Height, ImageMeta Meta)
    {
        public int CanvasWidth => Width + (2 * Margin);

        public int CanvasHeight => Height + (2 * Margin);

        public Matrix3x2 TransformFor(int i)
            => Matrix3x2.CreateRotation(0.0035f, new Vector2(Width / 2f, Height / 2f))
               * Matrix3x2.CreateTranslation(Margin + (0.37f * i), Margin + (0.23f * i));
    }

    /// <summary>The first lights of the folder that the environment names; skips the test where it names none.</summary>
    private static async Task<Lights> LightsAsync(CancellationToken ct)
    {
        var root = Environment.GetEnvironmentVariable("TIANWEN_DRIZZLE_COST_PROBE");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(root), "TIANWEN_DRIZZLE_COST_PROBE not set");
        var count = int.TryParse(Environment.GetEnvironmentVariable("TIANWEN_DRIZZLE_COST_PROBE_FRAMES"), out var n) ? n : 12;

        var frames = Directory.EnumerateFiles(root, "*.fits")
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .Take(count)
            .Select(p => Image.TryReadFitsHeader(p, out var fi) ? fi : null)
            .OfType<FrameInfo>()
            .ToList();
        Assert.SkipWhen(frames.Count < 2, $"fewer than two readable frames under {root}");

        // The synthetic masters, loaded outside the timed loop.
        var dark = await frames[0].LoadFullAsync(ct);
        var flat = await frames[0].LoadFullAsync(ct);
        return new Lights(root, frames, new Calibrator(Dark: dark, Flat: flat), dark.Width, dark.Height, dark.ImageMeta);
    }

    /// <summary>
    /// The whole integration, from the files, with as many frames prepared at once as each line says: how long it takes, how much of the computer it keeps busy, and that the master is the
    /// same to the bit. One frame at a time comes twice, so the last line against the second says what two equal runs lie apart; the first is the warm-up.
    /// </summary>
    [Fact]
    public async Task HowManyFramesAtOnceAreWorthIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var lights = await LightsAsync(ct);
        var frames = lights.Frames;

        static async IAsyncEnumerable<Image> NoWarped([EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            yield break;
        }

        var job = new IntegrationJob(
            WarpedFrames: NoWarped,
            ExpectedFrameCount: frames.Count,
            Options: new IntegrationOptions(Rejector: StackingPipeline.BuildRejector(frames.Count)),
            StagingDir: Path.GetTempPath(),
            StatsRect: PixelRect.Empty,
            RawBayerFrameAt: async (i, token) => new RawBayerFrame(lights.Calibrator.Apply(await frames[i].LoadFullAsync(token)), lights.TransformFor(i)),
            DrizzleOptions: new DrizzleOptions(),
            CanvasWidth: lights.CanvasWidth,
            CanvasHeight: lights.CanvasHeight);
        output.WriteLine($"{frames.Count} frames {lights.Width}x{lights.Height} from {lights.Root}, {Environment.ProcessorCount} threads");

        Image? first = null;
        foreach (var atOnce in new[] { 4, 1, 2, 4, 6, 8, 1 })
        {
            var (busy, paused, allocated) = (Environment.CpuUsage.TotalTime, GC.GetTotalPauseDuration(), GC.GetTotalAllocatedBytes());
            var wall = Stopwatch.StartNew();
            var master = (await new DrizzleStrategy().RunAsync(job with { FramesAtOnce = atOnce }, ct)).Master;
            wall.Stop();
            output.WriteLine($"{atOnce} at once: {wall.Elapsed.TotalMilliseconds / frames.Count:F0} ms/frame, {(Environment.CpuUsage.TotalTime - busy) / wall.Elapsed:F1} threads busy, " +
                             $"collector {(GC.GetTotalPauseDuration() - paused).TotalMilliseconds / frames.Count:F0} ms/frame, {(GC.GetTotalAllocatedBytes() - allocated) / 1e6 / frames.Count:F0} MB/frame allocated");
            first ??= master;
            for (var c = 0; c < 3; c++)
            {
                MemoryMarshal.AsBytes(master.GetChannelSpan(c)).SequenceEqual(MemoryMarshal.AsBytes(first.GetChannelSpan(c))).ShouldBeTrue($"{atOnce} at once: channel {c} is another one");
            }
        }
    }

    [Fact]
    public async Task WhereARejectingDrizzlePassSpendsItsTime()
    {
        var ct = TestContext.Current.CancellationToken;
        var lights = await LightsAsync(ct);
        var (root, frames, calibrator, w, h, meta) = lights;
        var pattern = meta.SensorType.GetBayerPatternMatrix(meta.BayerOffsetX, meta.BayerOffsetY);
        var (canvasW, canvasH) = (lights.CanvasWidth, lights.CanvasHeight);
        const float HalfP = 0.5f;
        var clip = new DrizzleClip(3f, 5f);

        var load = new Stopwatch();
        var calibrate = new Stopwatch();
        var median = new Stopwatch();
        var readSky = new Stopwatch();
        Normalizer.CfaNormalizationStats? reference = null;

        var prepared = new Image[frames.Count];
        var (wholes, skies) = (new CfaLevel[frames.Count], new LocalSky[frames.Count]);
        var levels = new OntoTheLevel[frames.Count];
        var steep = new LocalSky.SteepBlocks();

        for (var i = 0; i < frames.Count; i++)
        {
            load.Start();
            var raw = await frames[i].LoadFullAsync(ct);
            load.Stop();

            calibrate.Start();
            var calibrated = calibrator.Apply(raw);
            calibrate.Stop();

            median.Start();
            var stats = Normalizer.ComputeCfaStats(calibrated);
            median.Stop();
            reference ??= stats;
            var whole = CfaLevel.OnReference(stats, reference, pattern);

            readSky.Start();
            var sky = LocalSky.Of(LocalSky.Read(calibrated, whole, pattern, LightPatches.InOnePiece(lights.Width, lights.Height, lights.TransformFor(i)), default, canvasW, canvasH), steep);
            readSky.Stop();
            (wholes[i], skies[i], levels[i]) = (whole, sky, new OntoTheLevel(whole, sky));
            prepared[i] = calibrated;
        }

        var pPlain = new Stopwatch();
        var pMoments = new Stopwatch();
        var pClipped = new Stopwatch();
        var pFlux = NewPlanes(canvasH, canvasW);
        var pWeight = NewPlanes(canvasH, canvasW);
        var pMomentsPlanes = new DrizzleMoments(3, canvasH, canvasW);
        for (var i = 0; i < frames.Count; i++)
        {
            pPlain.Start();
            DrizzleKernel.IterateAndDepositParallel(prepared[i], levels[i], LightPatches.InOnePiece(lights.Width, lights.Height, lights.TransformFor(i)), pattern, HalfP, pFlux, pWeight,
                canvasW, canvasH, default, false);
            pPlain.Stop();
            pMoments.Start();
            DrizzleKernel.IterateAndAccumulateMomentsParallel(prepared[i], levels[i], LightPatches.InOnePiece(lights.Width, lights.Height, lights.TransformFor(i)), pattern, HalfP, pMomentsPlanes,
                canvasW, canvasH, default, false);
            pMoments.Stop();
        }
        var pSlope = Stopwatch.StartNew();
        pMomentsPlanes.ComputeSlope();
        pSlope.Stop();
        var pcFlux = NewPlanes(canvasH, canvasW);
        var pcWeight = NewPlanes(canvasH, canvasW);
        var scatter = new DrizzleScatter(3, canvasH, canvasW);
        long rejected = 0, total = 0;
        for (var i = 0; i < frames.Count; i++)
        {
            pClipped.Start();
            var (r, t) = DrizzleKernel.IterateAndDepositClippedParallel(prepared[i], levels[i], LightPatches.InOnePiece(lights.Width, lights.Height, lights.TransformFor(i)), pattern, HalfP, pMomentsPlanes, clip,
                pcFlux, pcWeight, canvasW, canvasH, default, false, scatter);
            pClipped.Stop();
            rejected += r;
            total += t;
        }
        output.WriteLine($"parallel, {Environment.ProcessorCount} cores, ms/frame: plain {pPlain.Elapsed.TotalMilliseconds / frames.Count:F0}, " +
                         $"moments {pMoments.Elapsed.TotalMilliseconds / frames.Count:F0}, clipped {pClipped.Elapsed.TotalMilliseconds / frames.Count:F0}; " +
                         $"slope {pSlope.Elapsed.TotalMilliseconds:F0} ms once");

        // What it costs the deposit to put each photosite on its level as it goes: against the same frames put on it before, which takes a plane for each and more ways through it.
        var (bring, asItGoes, broughtBefore) = (new Stopwatch(), new Stopwatch[] { new(), new() }, new Stopwatch[] { new(), new() });
        for (var i = 0; i < frames.Count; i++)
        {
            bring.Start();
            var levelled = skies[i].TakeOffInPlace(wholes[i].Applied(prepared[i]));
            bring.Stop();
            // Turn about, so that neither always finds the planes as the other left them.
            for (var turn = 0; turn < 2; turn++)
            {
                if ((turn == 0) == ((i & 1) == 0))
                {
                    asItGoes[0].Start();
                    DrizzleKernel.IterateAndAccumulateMomentsParallel(prepared[i], levels[i], LightPatches.InOnePiece(lights.Width, lights.Height, lights.TransformFor(i)), pattern, HalfP, pMomentsPlanes, canvasW, canvasH, default, false);
                    asItGoes[0].Stop();
                    asItGoes[1].Start();
                    DrizzleKernel.IterateAndDepositClippedParallel(prepared[i], levels[i], LightPatches.InOnePiece(lights.Width, lights.Height, lights.TransformFor(i)), pattern, HalfP, pMomentsPlanes, clip, pcFlux, pcWeight, canvasW, canvasH, default, false, scatter);
                    asItGoes[1].Stop();
                }
                else
                {
                    broughtBefore[0].Start();
                    DrizzleKernel.IterateAndAccumulateMomentsParallel(levelled, lights.TransformFor(i), pattern, HalfP, pMomentsPlanes, canvasW, canvasH, default, false);
                    broughtBefore[0].Stop();
                    broughtBefore[1].Start();
                    DrizzleKernel.IterateAndDepositClippedParallel(levelled, lights.TransformFor(i), pattern, HalfP, pMomentsPlanes, clip, pcFlux, pcWeight, canvasW, canvasH, default, false, scatter);
                    broughtBefore[1].Stop();
                }
            }
        }
        output.WriteLine($"the level taken as the deposit goes, ms/frame: moments {PerFrame(asItGoes[0]):F0}, clipped {PerFrame(asItGoes[1]):F0}; " +
                         $"before it: moments {PerFrame(broughtBefore[0]):F0}, clipped {PerFrame(broughtBefore[1]):F0}, and {PerFrame(bring):F0} to write the frame down");

        // The same frames again, now in the OS file cache: what is left of a load is the decode.
        var warmLoad = Stopwatch.StartNew();
        for (var i = 1; i < frames.Count; i++)
        {
            _ = await frames[i].LoadFullAsync(ct);
        }
        warmLoad.Stop();
        output.WriteLine($"warm reload (file cache): {warmLoad.Elapsed.TotalMilliseconds / (frames.Count - 1):F0} ms/frame");

        double PerFrame(Stopwatch s) => s.Elapsed.TotalMilliseconds / frames.Count;
        var (loadMs, calMs, medMs, readMs) = (PerFrame(load), PerFrame(calibrate), PerFrame(median), PerFrame(readSky));
        var (first, second) = (loadMs + calMs + medMs + readMs, loadMs + calMs);
        output.WriteLine($"{frames.Count} frames {w}x{h} ({new FileInfo(frames[0].Path).Length / 1e6:F1} MB) from {root}");
        output.WriteLine($"to prepare one frame, ms: load {loadMs:F0}, calibrate {calMs:F0}, medians {medMs:F0}, read the sky {readMs:F0}; the first pass {first:F0}, the second {second:F0}");
        output.WriteLine($"a rejecting master with one frame prepared at a time: {first + PerFrame(pMoments) + second + PerFrame(pClipped):F0} ms/frame, " +
                         $"of which preparing {(first + second) / (first + PerFrame(pMoments) + second + PerFrame(pClipped)):P0}");
        output.WriteLine($"clip rejected {rejected} of {total} deposits ({(double)rejected / Math.Max(1, total):P3})");
    }

    private static float[][,] NewPlanes(int h, int w) => [new float[h, w], new float[h, w], new float[h, w]];
}

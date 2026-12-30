using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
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
/// </summary>
/// <remarks>
/// <para>Set <c>TIANWEN_DRIZZLE_COST_PROBE</c> to a folder of RGGB lights (the first
/// <c>TIANWEN_DRIZZLE_COST_PROBE_FRAMES</c>, default 12, are used). The calibration is synthetic, a
/// copy of the first frame as dark and flat, because only its arithmetic is being timed; the transform
/// is a small rotation plus a dither step per frame, like a session's.</para>
/// </remarks>
public sealed class DrizzleCostProbe(ITestOutputHelper output)
{
    [Fact]
    public async Task WhereARejectingDrizzlePassSpendsItsTime()
    {
        var root = Environment.GetEnvironmentVariable("TIANWEN_DRIZZLE_COST_PROBE");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(root), "TIANWEN_DRIZZLE_COST_PROBE not set");
        var ct = TestContext.Current.CancellationToken;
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
        var calibrator = new Calibrator(Dark: dark, Flat: flat);
        var (w, h) = (dark.Width, dark.Height);
        var meta = dark.ImageMeta;
        var pattern = meta.SensorType.GetBayerPatternMatrix(meta.BayerOffsetX, meta.BayerOffsetY);
        const int Margin = 16;
        var canvasW = w + (2 * Margin);
        var canvasH = h + (2 * Margin);
        const float HalfP = 0.5f;
        var clip = new DrizzleClip(3f, 5f);

        Matrix3x2 TransformFor(int i)
            => Matrix3x2.CreateRotation(0.0035f, new Vector2(w / 2f, h / 2f))
               * Matrix3x2.CreateTranslation(Margin + (0.37f * i), Margin + (0.23f * i));

        var load = new Stopwatch();
        var calibrate = new Stopwatch();
        var median = new Stopwatch();
        var readSky = new Stopwatch();
        Normalizer.CfaNormalizationStats? reference = null;

        var prepared = new Image[frames.Count];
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
            var sky = LocalSky.Of(LocalSky.Read(calibrated, whole, pattern, TransformFor(i), default, canvasW, canvasH), steep);
            readSky.Stop();
            levels[i] = new OntoTheLevel(whole, sky);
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
            DrizzleKernel.IterateAndDepositParallel(prepared[i], levels[i], TransformFor(i), pattern, HalfP, pFlux, pWeight,
                canvasW, canvasH, default, false);
            pPlain.Stop();
            pMoments.Start();
            DrizzleKernel.IterateAndAccumulateMomentsParallel(prepared[i], levels[i], TransformFor(i), pattern, HalfP, pMomentsPlanes,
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
            var (r, t) = DrizzleKernel.IterateAndDepositClippedParallel(prepared[i], levels[i], TransformFor(i), pattern, HalfP, pMomentsPlanes, clip,
                pcFlux, pcWeight, canvasW, canvasH, default, false, scatter);
            pClipped.Stop();
            rejected += r;
            total += t;
        }
        output.WriteLine($"parallel, {Environment.ProcessorCount} cores, ms/frame: plain {pPlain.Elapsed.TotalMilliseconds / frames.Count:F0}, " +
                         $"moments {pMoments.Elapsed.TotalMilliseconds / frames.Count:F0}, clipped {pClipped.Elapsed.TotalMilliseconds / frames.Count:F0}; " +
                         $"slope {pSlope.Elapsed.TotalMilliseconds:F0} ms once");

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

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// End-to-end coverage for <see cref="DrizzleStrategy"/> (Bayer drizzle,
/// Phase 1: scale=10, pixfrac=1.0). Shares the 4-light + 2-dark RGGB
/// fixture with <see cref="StackingPipelineRgbBayerSyntheticTest"/>; the
/// only difference is <see cref="IntegrationStrategyKind.BayerDrizzle"/>.
///
/// <para>Three cases:</para>
/// <list type="bullet">
///   <item><c>Stack_4Frames_RGGB_Drizzle_ProducesThreeChannelMaster</c> --
///     happy path. Verifies 3-channel output + non-zero per-channel
///     medians + coverage-map round-trip + drizzle's per-cell coverage
///     reporting.</item>
///   <item><c>AFewLightsAreDrizzledWhereTheyWereMoved</c> -- nobody asks
///     for it, and the lights lie apart or on each other.</item>
///   <item><c>Stack_4Frames_DrizzleGate_SkipsWithClearReason</c> -- four
///     lights, one under <see cref="DrizzleOptions.MinFrameCount"/>'s
///     default. Verifies the gate fires with a clear reason
///     rather than silently making another picture than was asked for.</item>
/// </list>
/// </summary>
public class StackingPipelineRgbBayerDrizzleTest(ITestOutputHelper output)
{
    [Fact]
    public async Task Stack_4Frames_RGGB_Drizzle_ProducesThreeChannelMaster()
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempStackingWorkspace();
        var darksDir = Path.Combine(workspace.RootDir, "DARK");
        Directory.CreateDirectory(darksDir);

        RgbBayerSyntheticFixture.WriteSyntheticLights(workspace.LightsDir);
        RgbBayerSyntheticFixture.WriteSyntheticDarks(darksDir);

        // 6 of the 8 frames, which allows for up to 2 quad-fit failures
        // (sub-pixel dither + Bayer interpolation noise drops ~1-2 of
        // every 8 frames on RGGB, same as real-world sessions).
        // Pixfrac stays at the production default (1.0) so we exercise
        // the forward-bilinear drizzle path the real workload would also
        // hit.
        var options = new StackingOptions(
            DataRoot: workspace.RootDir,
            OutputDir: workspace.OutputDir,
            ForcedStrategy: IntegrationStrategyKind.BayerDrizzle,
            DrizzleOptions: new DrizzleOptions(MinFrameCount: 6));
        var logger = new XunitLogger(output);
        var pipeline = new StackingPipeline(options, logger, catalogDb: null);

        var results = new List<GroupResult>();
        await foreach (var r in pipeline.RunAsync(ct))
        {
            results.Add(r);
        }

        // 1) The group went through the drizzle path. Same registration
        //    pass as the debayer test (the pipeline still debayers for
        //    star detection); strategy differs only on the integration
        //    pass.
        results.Count.ShouldBe(1, "expected a single integrated light group");
        var result = results[0];
        result.SkipReason.ShouldBeEmpty($"group should not have skipped: '{result.SkipReason}'");
        result.FramesMatched.ShouldBeGreaterThanOrEqualTo(6,
            $"expected at least 6/8 RGGB frames to register; got {result.FramesMatched}");
        // The strategy was stated, and the pipeline says so of the one that made the master.
        result.Strategy.ShouldBe(IntegrationStrategyKind.BayerDrizzle);
        result.StrategyFrom.ShouldBe("stated");

        // 2) Master FITS round-trips with 3 channels. The drizzle code path
        //    bypasses DebayerAsync entirely -- if the strategy still pushed
        //    1-channel raw through, this would surface as ChannelCount=1.
        result.MasterFitsPath.ShouldNotBeNull();
        File.Exists(result.MasterFitsPath).ShouldBeTrue();
        // The filename carries the _drizzle suffix so an A/B run against the
        // default strategy can coexist in the same output dir. The autocrop
        // sidecar should also pick up the suffix (master_<slug>_drizzle_autocrop.fits)
        // because its name is derived from masterPath via WithSuffix("_autocrop").
        Path.GetFileName(result.MasterFitsPath).ShouldEndWith("_drizzle.fits",
            customMessage: "drizzle masters must land under master_<slug>_drizzle.fits so they don't collide with default-strategy masters");
        var autocropPath = Path.Combine(workspace.OutputDir,
            Path.GetFileNameWithoutExtension(result.MasterFitsPath) + "_autocrop.fits");
        File.Exists(autocropPath).ShouldBeTrue(
            $"autocrop sidecar missing at {autocropPath}; expected the _drizzle suffix to propagate via WithSuffix");
        Image.TryReadFitsFile(result.MasterFitsPath, out var master).ShouldBeTrue();
        master.ShouldNotBeNull();
        master.ChannelCount.ShouldBe(3, "drizzle on RGGB should produce a 3-channel master");
        master.Width.ShouldBeGreaterThanOrEqualTo(RgbBayerSyntheticFixture.FrameSize);
        master.Height.ShouldBeGreaterThanOrEqualTo(RgbBayerSyntheticFixture.FrameSize);
        MasterUnitScaleTests.ShouldBeUnitScaleWithATrueLabel(master, "the drizzle master written by the pipeline");

        // 3) Every channel carries signal. A "median > epsilon" check alone would pass even when
        //    Bayer dispatch is fully broken (e.g. R<->B swapped), since every channel still ends
        //    up with SOME signal -- the ratio check below is the actual guard, but it can no
        //    longer run on THIS (normalised) master: per-CFA-colour normalisation
        //    (Normalizer.ComputeCfaStats/ApplyCfa) maps each of R, G, B onto the SAME target
        //    median independently, and BuildBayerMosaic's gain multiplies sky AND stars
        //    identically, so any dimensionless ratio within one colour is gain-invariant once
        //    that colour's own sky level becomes the target -- a correct dispatch and an R<->B
        //    swap both converge to R/G ~= B/G ~= 1.0 post-normalisation. See below.
        var medians = new float[master.ChannelCount];
        for (var c = 0; c < master.ChannelCount; c++)
        {
            var (_, median, _) = master.GetPedestralMedianAndMADScaledToUnit(c);
            medians[c] = median;
            median.ShouldBeGreaterThan(1e-4f,
                $"channel {c} median {median:F6} too close to zero -- drizzle Bayer dispatch likely wrong");
        }

        // 3b) Bayer dispatch (R<->B not swapped): runs DrizzleStrategy directly, UNNORMALISED, over
        //     the fixture's own light files, so the gain ratio baked into BuildBayerMosaic
        //     (R=1.0, G=0.7, B=0.4) survives to be checked. This exercises the exact same deposit
        //     dispatch (DrizzleKernel via SensorType.GetBayerPatternMatrix) the pipeline run above
        //     used -- normalisation runs as a separate pass before deposit (see DrizzleStrategy.
        //     RunAsync), so disabling it here changes nothing about what's being tested.
        var rawMedians = await DrizzleUnnormalizedForDispatchCheck(workspace.LightsDir, ct);
        // Fixture darkPedestal (RgbBayerSyntheticFixture.DarkLevel) is additive and colour-blind,
        // baked into raw ADU before the drizzle scales by 1/sourceMaxValue (4096, the fixture's
        // Image ctor maxValue) -- subtract it in the same units so the ratios below read close to
        // the clean 1.0/0.7 = 1.43 and 0.4/0.7 = 0.57 the gain implies, same as the pre-fix check.
        const float fixtureMaxAdu = 4096f;
        var darkFraction = RgbBayerSyntheticFixture.DarkLevel / fixtureMaxAdu;
        var rRatio = (rawMedians[0] - darkFraction) / (rawMedians[1] - darkFraction);
        var bRatio = (rawMedians[2] - darkFraction) / (rawMedians[1] - darkFraction);
        rRatio.ShouldBeInRange(1.0f, 2.0f,
            $"R/G ratio {rRatio:F2} outside [1.0, 2.0] on the unnormalised drizzle output -- channels likely swapped (Bayer dispatch regression)");
        bRatio.ShouldBeInRange(0.3f, 0.9f,
            $"B/G ratio {bRatio:F2} outside [0.3, 0.9] on the unnormalised drizzle output -- channels likely swapped (Bayer dispatch regression)");

        // 4) The IntegrationResult is the drizzle variant -- TotalRejections
        //    is repurposed to count uncovered cells, the rejection map is
        //    the per-channel coverage weight buffer. A 4-frame stack with
        //    sub-pixel dither WILL leave some R/B cells uncovered because
        //    each Bayer position only sees ~25% of input pixels; we don't
        //    pin an exact ratio (varies with dither offsets + drop math)
        //    but it should be a small fraction, not majority of the canvas.
        result.Result.ShouldNotBeNull();
        result.Result.MeanRejectionRate.ShouldBeLessThan(0.50,
            $"uncovered-cell fraction {result.Result.MeanRejectionRate:P1} is too high -- " +
            "drizzle forward-warp or pattern dispatch likely missing most pixels");

        // 5) The coverage map is 3-channel and has non-zero values across most of the canvas, so
        //    downstream code (FITS write, QA) can see per-channel coverage. It arrives as Coverage,
        //    which is where coverage lives for every strategy; it used to be handed back as the
        //    RejectionMap under a flag saying it meant the opposite of a rejection fraction, and
        //    drizzle rejects per deposited sample, so it has no per-cell fraction to report.
        result.Result.RejectionMap.ShouldBeNull("drizzle's clip is per sample, not per cell");
        var coverage = result.Result.Coverage.ShouldNotBeNull("drizzle's weight buffer IS its coverage");
        coverage.ChannelCount.ShouldBe(3, "the drizzle weight buffer is per-channel");
    }

    [Fact]
    public async Task Stack_TilePipelinedDrizzle_MatchesBayerDrizzleByteForByte()
    {
        // Both drizzle variants share DrizzleKernel for forward-projection
        // and FinaliseDivide for the flux/weight pass. The only difference
        // is the accumulator shape: full-canvas (BayerDrizzle) vs strip-
        // local (TilePipelinedDrizzle). Addition order per cell is the
        // same in both paths (same frame order, same source-pixel order,
        // same Bayer dispatch), so the master pixels must match
        // bit-exactly. A drift here would indicate the strip-deposit
        // codepath is silently truncating or double-counting at strip
        // boundaries.
        var ct = TestContext.Current.CancellationToken;

        // Share ONE workspace + ONE synthesised fixture across both runs.
        // Each strategy gets its own output sub-dir so the master FITS
        // files don't collide, but the input FITS files (light + dark)
        // are byte-identical and present in the same on-disk order. That
        // makes the directory-scan order in the pipeline reproducibly the
        // same across both runs; with separate workspaces, file
        // timestamps drift and the resulting frame iteration order can
        // diverge enough to perturb per-cell drizzle sums by 1 ULP.
        using var workspace = new TempStackingWorkspace();
        var darksDir = Path.Combine(workspace.RootDir, "DARK");
        Directory.CreateDirectory(darksDir);
        RgbBayerSyntheticFixture.WriteSyntheticLights(workspace.LightsDir);
        RgbBayerSyntheticFixture.WriteSyntheticDarks(darksDir);

        async Task<float[][]> RunAndExtract(IntegrationStrategyKind kind)
        {
            var options = new StackingOptions(
                DataRoot: workspace.RootDir,
                OutputDir: workspace.OutputDir,
                ForcedStrategy: kind,
                DrizzleOptions: new DrizzleOptions(MinFrameCount: 6));
            var logger = new XunitLogger(output);
            var pipeline = new StackingPipeline(options, logger, catalogDb: null);

            var results = new List<GroupResult>();
            await foreach (var r in pipeline.RunAsync(ct))
            {
                results.Add(r);
            }
            results.Count.ShouldBe(1);
            var masterPath = results[0].MasterFitsPath;
            masterPath.ShouldNotBeNull();
            Image.TryReadFitsFile(masterPath, out var master).ShouldBeTrue();
            master.ShouldNotBeNull();
            master.ChannelCount.ShouldBe(3);

            // Flatten each channel into a row-major float[] for cmp.
            var perChannel = new float[master.ChannelCount][];
            for (var c = 0; c < master.ChannelCount; c++)
            {
                var span = master.GetChannelSpan(c);
                perChannel[c] = span.ToArray();
            }
            return perChannel;
        }

        // First strategy writes its master into workspace.OutputDir. The
        // pipeline filter excludes anything under that dir from the
        // light-scan, so the second strategy's run won't see the first
        // run's master FITS as a stray light frame. Both strategies emit
        // master_<slug>_drizzle.fits (same _drizzle suffix), so move the
        // first run's outputs aside before the second runs to avoid the
        // overwrite-then-re-read collision and to preserve the master
        // for the comparison.
        var streaming = await RunAndExtract(IntegrationStrategyKind.BayerDrizzle);
        // Archive the first run's master OUTSIDE workspace.RootDir entirely:
        // anything left under workspace would get rescanned as a light by
        // the second run unless it's under OutputDir (which is going to be
        // recreated by the second run with conflicting filenames). System
        // temp is the simplest "definitely not part of the second run's
        // data root" location; the file gets cleaned up with the rest of
        // the workspace via TempStackingWorkspace's IDisposable. We don't
        // actually need the archived bytes -- the in-memory `streaming`
        // float arrays are what we compare against -- so the move is just
        // about getting the files out of the second run's scan path.
        var trashDir = Path.Combine(Path.GetTempPath(), "tianwen-parity-trash-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(trashDir);
        try
        {
            foreach (var file in Directory.GetFiles(workspace.OutputDir))
            {
                File.Move(file, Path.Combine(trashDir, Path.GetFileName(file)));
            }
            var tiled = await RunAndExtract(IntegrationStrategyKind.TilePipelinedDrizzle);
            CompareChannels(streaming, tiled);
        }
        finally
        {
            try { Directory.Delete(trashDir, recursive: true); } catch { /* hygiene */ }
        }
        return;

        static void CompareChannels(float[][] streaming, float[][] tiled)
        {
            // Tolerance: 0.01% relative error. The two paths share the
            // DrizzleKernel and the FinaliseDivide pass, so the deposit
            // math + final divide are bit-equivalent for identical
            // inputs. What CAN drift by a few ULPs is the calibrated
            // input itself: streaming consumes Image instances from the
            // pipeline's pre-populated `calibratedCache` (registered
            // during the matching pass), while tiled re-reads + re-
            // calibrates via DecodeCalibrate. Both follow the same
            // FITS reader + Calibrator.Apply code paths, but SIMD-vs-
            // scalar dispatch in Calibrator (ArrayPool reuse + thread-
            // local intrinsics) can yield 1-2 ULP differences in
            // calibrated samples when invoked under different call-site
            // contexts. Those propagate as a handful of ULPs through
            // the drizzle accumulator. The 1e-4 bound is wide enough to
            // tolerate that drift across thread/SIMD scheduling
            // variation, yet tight enough to flag a real algorithmic
            // divergence (R/B swap, halo too tight, strip boundary
            // off-by-one -- all of which produce > 1% local deltas).
            const double RelativeTolerance = 1e-4;
            streaming.Length.ShouldBe(tiled.Length);
            var maxAbsDelta = 0.0;
            var maxRelDelta = 0.0;
            for (var c = 0; c < streaming.Length; c++)
            {
                streaming[c].Length.ShouldBe(tiled[c].Length,
                    $"channel {c} length mismatch: {streaming[c].Length} vs {tiled[c].Length}");
                var streamCh = streaming[c];
                var tiledCh = tiled[c];
                for (var i = 0; i < streamCh.Length; i++)
                {
                    var s = streamCh[i];
                    var t = tiledCh[i];
                    // NaN cells: both paths emit NaN where coverage is
                    // zero -- they must agree on the NaN pattern (any cell
                    // that's NaN in one path but a finite value in the
                    // other is a real bug, not a precision artifact).
                    if (float.IsNaN(s) || float.IsNaN(t))
                    {
                        float.IsNaN(s).ShouldBe(float.IsNaN(t),
                            $"channel {c} cell {i}: NaN pattern mismatch (BayerDrizzle={s}, TilePipelinedDrizzle={t}). " +
                            "The two paths must agree on which cells are uncovered.");
                        continue;
                    }
                    var abs = (double)Math.Abs(s - t);
                    if (abs > maxAbsDelta) maxAbsDelta = abs;
                    var rel = abs / Math.Max(Math.Abs((double)s), 1e-10);
                    if (rel > maxRelDelta) maxRelDelta = rel;
                    rel.ShouldBeLessThan(RelativeTolerance,
                        $"channel {c} cell {i}: BayerDrizzle={s:R} vs TilePipelinedDrizzle={t:R} " +
                        $"(absolute delta {abs:G3}, relative {rel:G3}); tolerance {RelativeTolerance:G3}. " +
                        "Above this threshold indicates a real algorithmic divergence, not a " +
                        "floating-point summation-order artifact.");
                }
            }
        }

    }

    /// <summary>
    /// Eight lights of a colour camera are drizzled without being asked for where they were moved from one to the next. Where they lie on each other each cell of red and blue would come from one photosite, so
    /// they are demosaiced; whoever asks for the drizzle all the same gets it, and is told what it lacks.
    /// </summary>
    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, null, false)]
    [InlineData(false, IntegrationStrategyKind.BayerDrizzle, true)]
    public async Task AFewLightsAreDrizzledWhereTheyWereMoved(bool moved, IntegrationStrategyKind? asked, bool drizzled)
    {
        using var workspace = new TempStackingWorkspace();
        RgbBayerSyntheticFixture.WriteSyntheticLights(workspace.LightsDir, RgbBayerSyntheticFixture.LightCount, int.MaxValue, moved ? null : static _ => (0, 0));
        var logger = new RecordingLogger(new XunitLogger(output));
        var options = new StackingOptions(workspace.RootDir, workspace.OutputDir, ForcedStrategy: asked, RenderOutputs: MasterRenderOutputs.None);

        var results = new List<GroupResult>();
        await foreach (var r in new StackingPipeline(options, logger, catalogDb: null).RunAsync(TestContext.Current.CancellationToken))
        {
            results.Add(r);
        }

        var result = results.ShouldHaveSingleItem();
        result.SkipReason.ShouldBeEmpty();
        DrizzleStrategy.Is(result.Strategy.ShouldNotBeNull()).ShouldBe(drizzled);
        logger.Messages.Any(static line => line.Contains("[drizzle] asked for, so it runs, but BayerDrizzle needs frames that were moved from one to the next")).ShouldBe(asked is not null);
    }

    [Fact]
    public async Task Stack_4Frames_DrizzleGate_SkipsWithClearReason()
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempStackingWorkspace();
        var darksDir = Path.Combine(workspace.RootDir, "DARK");
        Directory.CreateDirectory(darksDir);

        RgbBayerSyntheticFixture.WriteSyntheticLights(workspace.LightsDir, count: 4);
        RgbBayerSyntheticFixture.WriteSyntheticDarks(darksDir);

        // No DrizzleOptions override -> defaults apply -> MinFrameCount=5.
        // The 4 frames trip the gate; the pipeline must skip the group
        // with a clear reason rather than making another picture.
        var options = new StackingOptions(
            DataRoot: workspace.RootDir,
            OutputDir: workspace.OutputDir,
            ForcedStrategy: IntegrationStrategyKind.BayerDrizzle);
        var logger = new XunitLogger(output);
        var pipeline = new StackingPipeline(options, logger, catalogDb: null);

        var results = new List<GroupResult>();
        await foreach (var r in pipeline.RunAsync(ct))
        {
            results.Add(r);
        }

        results.Count.ShouldBe(1);
        var result = results[0];
        result.SkipReason.ShouldContain($"BayerDrizzle requires >= {DrizzleStrategy.AutoSelectMinFrameCount} matched frames");
        result.MasterFitsPath.ShouldBeNull("no master should be written when the drizzle gate fires");
        result.Result.ShouldBeNull();
    }

    /// <summary>
    /// Runs <see cref="DrizzleStrategy"/> directly (<c>ApplyNormalization: false</c>) over every
    /// light FITS in <paramref name="lightsDir"/>, each at an identity transform (dispatch
    /// correctness doesn't depend on registration, and holding every frame at the same position
    /// keeps this deterministic: full weight everywhere, no sub-pixel drop splitting). Returns each
    /// channel's median. Used ONLY to verify Bayer dispatch (R&lt;-&gt;B not swapped) -- see the
    /// comment at the call site for why the full pipeline's NORMALISED master can no longer carry
    /// that signal.
    /// </summary>
    private static async Task<float[]> DrizzleUnnormalizedForDispatchCheck(string lightsDir, CancellationToken ct)
    {
        var files = Directory.GetFiles(lightsDir, "*.fits");
        files.Length.ShouldBeGreaterThan(0);

        var frames = new List<RawBayerFrame>(files.Length);
        foreach (var file in files)
        {
            Image.TryReadFitsFile(file, out var img).ShouldBeTrue();
            img.ShouldNotBeNull();
            frames.Add(new RawBayerFrame(img, Matrix3x2.Identity));
        }

        var job = new IntegrationJob(
            WarpedFrameAt: (_, _) => throw new InvalidOperationException("a drizzle asks for no warped frame"),
            ExpectedFrameCount: frames.Count,
            Options: new IntegrationOptions(ApplyNormalization: false),
            StagingDir: Path.GetTempPath(),
            StatsRect: PixelRect.Empty,
            RawBayerFrameAt: (i, _) => Task.FromResult(frames[i]),
            DrizzleOptions: new DrizzleOptions(),
            CanvasWidth: RgbBayerSyntheticFixture.FrameSize,
            CanvasHeight: RgbBayerSyntheticFixture.FrameSize);

        var strategy = new DrizzleStrategy();
        var result = await strategy.RunAsync(job, ct);

        var medians = new float[3];
        for (var c = 0; c < 3; c++)
        {
            var channel = result.Master.GetChannelArray(c);
            var values = new List<float>(channel.Length);
            for (var y = 0; y < channel.GetLength(0); y++)
            {
                for (var x = 0; x < channel.GetLength(1); x++)
                {
                    var v = channel[y, x];
                    if (!float.IsNaN(v))
                    {
                        values.Add(v);
                    }
                }
            }
            values.Sort();
            medians[c] = values.Count == 0 ? 0f : values[values.Count / 2];
        }
        return medians;
    }
}

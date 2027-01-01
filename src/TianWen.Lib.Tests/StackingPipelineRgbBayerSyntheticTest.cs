using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Stat;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// RGB Bayer counterpart to <see cref="StackingPipelineSyntheticTest"/>:
/// exercises the calibrate -> debayer -> register -> integrate chain end-
/// to-end on synthetic <see cref="SensorType.RGGB"/> data, plus a tiny
/// 2-frame master dark group so the Calibrator gets a real dark to
/// subtract. Catches regressions in the Bayer code path that the mono
/// test cannot see (debayer choice, RGGB Bayer pattern propagation,
/// 3-channel master output).
///
/// <para>Shares fixture data with <see cref="StackingPipelineRgbBayerDrizzleTest"/>
/// via <see cref="RgbBayerSyntheticFixture"/> -- the only variable between
/// the two tests is the integration strategy.</para>
/// </summary>
public class StackingPipelineRgbBayerSyntheticTest(ITestOutputHelper output)
{
    [Fact]
    public async Task Stack_4Frames_RGGB_WithDarkMaster_ProducesThreeChannelMaster()
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempStackingWorkspace();
        var darksDir = Path.Combine(workspace.RootDir, "DARK");
        Directory.CreateDirectory(darksDir);

        RgbBayerSyntheticFixture.WriteSyntheticLights(workspace.LightsDir);
        RgbBayerSyntheticFixture.WriteSyntheticDarks(darksDir);

        // No catalog DB -> plate-solve skipped. The Bayer/debayer path is
        // what we're verifying here, not the WCS pipeline, and not the
        // drizzle, which these lights would get if it were not switched off.
        var options = new StackingOptions(
            DataRoot: workspace.RootDir,
            OutputDir: workspace.OutputDir,
            DisableBayerDrizzle: true);
        var logger = new XunitLogger(output);
        var pipeline = new StackingPipeline(options, logger, catalogDb: null);

        var results = new List<GroupResult>();
        await foreach (var r in pipeline.RunAsync(ct))
        {
            results.Add(r);
        }

        // 1) One light group survived; all 4 RGGB frames registered against
        //    the reference. If FrameType.Dark frames had leaked into the
        //    light enumeration we'd see a second group or a registration
        //    skip; if SensorType.RGGB had been ignored we'd get a
        //    single-channel master.
        results.Count.ShouldBe(1, "expected a single integrated light group");
        var result = results[0];
        result.SkipReason.ShouldBeEmpty($"group should not have skipped: '{result.SkipReason}'");
        result.FramesAttempted.ShouldBe(RgbBayerSyntheticFixture.LightCount);
        // RGGB + sub-pixel dither stresses the quad-matcher more than the
        // mono path -- debayer interpolation at star edges drifts centroids
        // by ~0.1-0.3 px in a phase-dependent way that scales with dither.
        // The mono synthetic test matches 8/8 on the same dither magnitude
        // range; here we expect at least 3/4 (75%). A regression that broke
        // debayer or quad matching outright would drop below 2 and trip
        // the SkipReason check above.
        result.FramesMatched.ShouldBeGreaterThanOrEqualTo(6,
            $"expected at least 6/8 RGGB frames to register; got {result.FramesMatched}");
        // No strategy was stated and no nominal host asked for, so the pipeline says it chose one for this computer.
        result.Strategy.ShouldNotBeNull();
        result.StrategyFrom.ShouldBe("chosen for this computer");

        // 2) Master FITS landed on disk + round-trips with a 3-channel
        //    shape. This is the key Bayer assertion: a missed debayer
        //    step would yield ChannelCount = 1.
        result.MasterFitsPath.ShouldNotBeNull();
        File.Exists(result.MasterFitsPath).ShouldBeTrue($"master FITS missing at {result.MasterFitsPath}");
        // Non-drizzle masters keep the canonical master_<slug>.fits name
        // (the _drizzle suffix is reserved for BayerDrizzle outputs so the
        // two strategies can A/B in the same output dir without collision).
        Path.GetFileName(result.MasterFitsPath).ShouldNotContain("_drizzle",
            customMessage: "default-strategy masters must not carry the _drizzle suffix");
        Image.TryReadFitsFile(result.MasterFitsPath, out var master).ShouldBeTrue();
        master.ShouldNotBeNull();
        master.ChannelCount.ShouldBe(3, "RGGB lights should produce a 3-channel debayered master");
        master.Width.ShouldBeGreaterThanOrEqualTo(RgbBayerSyntheticFixture.FrameSize);
        master.Height.ShouldBeGreaterThanOrEqualTo(RgbBayerSyntheticFixture.FrameSize);

        // 3) Every channel carries signal, and the stack brought the sky of
        //    each colour to the same level. So nothing in the master says
        //    which colour is which: with R and B swapped it would look the
        //    same (see StackingPipelineRgbBayerDrizzleTest). 3b asks that.
        var medians = new float[master.ChannelCount];
        for (var c = 0; c < master.ChannelCount; c++)
        {
            var (_, median, _) = master.GetPedestralMedianAndMADScaledToUnit(c);
            medians[c] = median;
            median.ShouldBeGreaterThan(1e-4f,
                $"channel {c} median {median:F6} is too close to zero -- debayer / calibration likely zeroed it");
        }
        (medians[0] / medians[1]).ShouldBe(1f, tolerance: 0.01f, "the sky in red and in green");
        (medians[2] / medians[1]).ShouldBe(1f, tolerance: 0.01f, "the sky in blue and in green");

        // 3b) Bayer dispatch (R<->B not swapped): one of the lights through
        //     the very step that demosaics each light of the stack and lays
        //     it on the canvas, before any colour is brought to a level. The
        //     gains baked into BuildBayerMosaic (R=1.0, G=0.7, B=0.4) are
        //     still in it, over the dark's level, which no gain changes and
        //     which is taken off first.
        Image.TryReadFitsFile(Path.Combine(workspace.LightsDir, "light_00.fits"), out var light).ShouldBeTrue();
        light.ShouldNotBeNull();
        var mosaic = light.GetChannelArray(0);
        for (var y = 0; y < light.Height; y++)
        {
            for (var x = 0; x < light.Width; x++)
            {
                mosaic[y, x] -= RgbBayerSyntheticFixture.DarkLevel;
            }
        }
        var laid = await FrameRegistration.AdoptOntoCanvasAsync(light, Matrix3x2.Identity, options.StackDebayerAlg, light.Width, light.Height,
            options.WarpInterpolation, ChannelShifts.None, knownBad: null, ct);
        laid.ChannelCount.ShouldBe(3);
        float[] sky = [.. Enumerable.Range(0, 3).Select(c => StatisticsHelper.MedianFast(laid.GetChannelSpan(c).ToArray()))];
        (sky[0] / sky[1]).ShouldBe(1f / 0.7f, tolerance: 0.03f, "red against green, as the sensor's gains have it");
        (sky[2] / sky[1]).ShouldBe(0.4f / 0.7f, tolerance: 0.03f, "blue against green, as the sensor's gains have it");

        // 4) Calibration master cache populated. The 2-dark group should
        //    have built one master_*.fits under output/masters/. Calibration
        //    masters are written by MasterFrameBuilder, NOT IntegrationFitsWriter,
        //    so they're deliberately NOT stamped with SWCREATE -- they live
        //    under masters/ which the wipe scan never touches.
        var mastersDir = Path.Combine(workspace.OutputDir, "masters");
        Directory.Exists(mastersDir).ShouldBeTrue();
        var cachedMasters = Directory.GetFiles(mastersDir, "*.fits");
        cachedMasters.Length.ShouldBe(1, "exactly one dark master should have been cached");

        // 5) The integrated master FITS at outputDir top-level IS stamped
        //    and would survive the wipe-on-rerun scan as one of our own.
        IntegrationFitsWriter.IsTianWenMaster(result.MasterFitsPath).ShouldBeTrue(
            "integrated master should round-trip through IsTianWenMaster (SWCREATE stamping)");
    }

    /// <summary>
    /// A stack driven by a manifest that lists a THIRD of the group writes a manifest of that third,
    /// not of the group. Until 2026-09-13 every group frame the input manifest did not list as matched
    /// was recorded as a quality reject, as though this run had considered it (E2.10b's 79-frame third
    /// wrote a 244-frame manifest), and a downstream split reading that manifest would have re-offered
    /// every frame the third had been cut to exclude. The manifest's own contract separates "considered
    /// and rejected" from "never offered", and a frame the input manifest did not select was never
    /// offered here.
    /// </summary>
    [Fact]
    public async Task AManifestStackWritesTheFramesItStackedNotTheGroup()
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempStackingWorkspace();
        RgbBayerSyntheticFixture.WriteSyntheticLights(workspace.LightsDir);
        var logger = new XunitLogger(output);

        // 1) The whole group, which writes the manifest a split is cut from.
        var whole = await RunSingleGroupAsync(
            new StackingOptions(DataRoot: workspace.RootDir, OutputDir: workspace.OutputDir), logger, ct);
        whole.MasterFitsPath.ShouldNotBeNull();
        var wholeManifest = await StackManifest.TryReadAsync(StackManifest.PathFor(whole.MasterFitsPath), ct);
        wholeManifest.ShouldNotBeNull();
        var matched = wholeManifest.Frames.Where(f => f.Fate == FrameFate.Matched).ToArray();
        matched.Length.ShouldBeGreaterThanOrEqualTo(6, "the whole group has to register for a third to be cut from it");

        // 2) A third: the reference plus the next three matched frames, the way E2.10b cut its thirds.
        var reference = matched.Single(f => string.Equals(f.Path, wholeManifest.ReferencePath, StringComparison.OrdinalIgnoreCase));
        var third = new[] { reference }
            .Concat(matched.Where(f => !ReferenceEquals(f, reference)).Take(3))
            .ToArray();
        third.Length.ShouldBe(4);
        var thirdPath = Path.Combine(workspace.RootDir, "third.manifest.json");
        await (wholeManifest with { Frames = third }).WriteAsync(thirdPath, ct);

        // 3) Stack the third from its manifest into its own output dir.
        var thirdOut = Path.Combine(workspace.RootDir, "output-third");
        var stacked = await RunSingleGroupAsync(
            new StackingOptions(DataRoot: workspace.RootDir, OutputDir: thirdOut, ManifestPath: thirdPath), logger, ct);
        stacked.MasterFitsPath.ShouldNotBeNull();
        stacked.FramesMatched.ShouldBe(third.Length, "a manifest stack integrates exactly the manifest's matched frames");

        // 4) The manifest it writes is the third, not the group: the same four digests, every one
        //    matched, and none of the frames the input manifest never offered.
        var writtenManifest = await StackManifest.TryReadAsync(StackManifest.PathFor(stacked.MasterFitsPath), ct);
        writtenManifest.ShouldNotBeNull();
        writtenManifest.Frames.Length.ShouldBe(third.Length,
            $"the written manifest lists {writtenManifest.Frames.Length} frames for a stack of {third.Length}");
        writtenManifest.Frames.Select(f => f.Fate).ShouldAllBe(f => f == FrameFate.Matched);
        writtenManifest.Frames.Select(f => f.DataDigest).Order().SequenceEqual(third.Select(f => f.DataDigest).Order())
            .ShouldBeTrue("the written manifest's frames are the input manifest's, by data digest");
    }

    private static async Task<GroupResult> RunSingleGroupAsync(StackingOptions options, XunitLogger logger, CancellationToken ct)
    {
        var pipeline = new StackingPipeline(options, logger, catalogDb: null);
        var results = new List<GroupResult>();
        await foreach (var r in pipeline.RunAsync(ct))
        {
            results.Add(r);
        }
        results.Count.ShouldBe(1, "expected a single integrated light group");
        results[0].SkipReason.ShouldBeEmpty($"group should not have skipped: '{results[0].SkipReason}'");
        return results[0];
    }
}

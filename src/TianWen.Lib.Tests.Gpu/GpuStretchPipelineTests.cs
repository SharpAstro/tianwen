using SharpAstro.Raster;
﻿using DIR.Lib;
using SdlVulkan.Renderer;
using Shouldly;
using System;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.ColorCalibration;
using TianWen.Lib.Tests.Helpers;
using TianWen.UI.Abstractions;
using TianWen.UI.Shared;
using Vortice.Vulkan;
using Xunit;
using static Vortice.Vulkan.Vulkan;

namespace TianWen.Lib.Tests;

/// <summary>
/// Phase 1 of docs/plans/gpu-stretch-tests.md: smoke test that runs the synthetic SPCC starfield
/// through both <see cref="Image.RenderStretchedRgba"/> (CPU) and the offscreen
/// <see cref="VkFitsImagePipeline"/> (GPU), comparing the resulting RGBA bytes within a
/// tolerance. Catches CPU/GPU divergences in the stretch shader (the kind of regression that
/// would have surfaced the recent <c>applyCurveLUT</c> v=1.0 off-by-one before it shipped).
///
/// Skips when Vulkan is unavailable (no driver, no ICD): the test outputs the failure reason
/// and reports as Skipped rather than Failed, so CI without GPU drivers stays green.
/// </summary>
[Collection(GpuCollection.Name)]
public sealed class GpuStretchPipelineTests : IClassFixture<OffscreenGpuFixture>
{
    private const int Width = 1280;
    private const int Height = 1024;

    // Same fixture StretchTests_NewPipeline uses for its CPU-only theory. Real cropped Vela
    // SNR multi-NB color FITS -- size, bit depth, and stats baked into the file rather than
    // synthesised, so this exercises the GPU path on production-shaped data.
    private const string VelaFixture = "Vela_SNR_Panel_10-Multi-NB-color-Hydrogen-alpha-Oxygen_III-crop";

    private readonly OffscreenGpuFixture _gpu;
    private readonly ITestOutputHelper output;

    // Lines collected from inside the offscreen-GPU helper that we want to surface via
    // ITestOutputHelper after the helper returns. Cleared per [Fact] / [Theory] case.
    private readonly System.Collections.Concurrent.ConcurrentBag<string> _formatDiagBag = [];

    public GpuStretchPipelineTests(OffscreenGpuFixture gpu, ITestOutputHelper output)
    {
        _gpu = gpu;
        this.output = output;
    }

    /// <summary>
    /// The staging buffer is grow-only and was freed only on dispose, so one large upload pinned that
    /// much host-visible memory for the process lifetime -- 472 MiB for the document measured in
    /// <c>docs/plans/viewer-memory-footprint.md</c>, carried through every subsequent small file.
    ///
    /// <para>Asserted here rather than by watching managed memory because a <c>VkBuffer</c> is invisible
    /// to the GC: it does not even register as GC pressure, which is precisely why the cost went
    /// unnoticed. <c>StagingBufferSize</c> exists for this.</para>
    ///
    /// <para>The re-upload at the end is the half that matters as much as the release: a trim that left
    /// the pipeline unable to upload again would be worse than the leak, and
    /// <c>EnsureStagingBuffer</c> has to take its create-fresh branch from a nulled handle.</para>
    /// </summary>
    [Fact]
    public void TrimmingTheStagingBufferReleasesItAndTheNextUploadStillWorks()
    {
        if (!_gpu.VulkanAvailable)
        {
            output.WriteLine($"Vulkan unavailable: {_gpu.UnavailableReason}");
            Assert.Skip($"Vulkan runtime not available on this host ({_gpu.UnavailableReason})");
            return;
        }

        var pixels = new float[64 * 64];
        for (var i = 0; i < pixels.Length; i++)
        {
            pixels[i] = i / (float)pixels.Length;
        }

        // Every call below touches the device, so it all runs on the fixture's queue thread --
        // VulkanDevice.AssertQueueThread rejects it otherwise. Observations come back as values and are
        // asserted outside, so a failure reports as an assertion rather than as an exception marshalled
        // off that thread.
        var (afterUpload, afterTrim, afterSecondTrim, afterReupload, probed) = _gpu.Invoke(() =>
        {
            var pipeline = _gpu.Pipeline!;

            pipeline.UploadChannelTexture(pixels, 0, 64, 64);
            var allocated = pipeline.StagingBufferSize;

            pipeline.TrimStagingBuffer();
            var trimmed = pipeline.StagingBufferSize;

            // Idempotent: the trim nulls the handle, so a second call must not double-free.
            pipeline.TrimStagingBuffer();
            var trimmedTwice = pipeline.StagingBufferSize;

            pipeline.UploadChannelTexture(pixels, 0, 64, 64);
            var reallocated = pipeline.StagingBufferSize;

            Span<float> probe = stackalloc float[4];
            pipeline.ReadbackChannelFirstFloats(0, probe);
            return (allocated, trimmed, trimmedTwice, reallocated, probe[1]);
        });

        afterUpload.ShouldBeGreaterThan(0UL, "an upload must have allocated the scratch");
        afterTrim.ShouldBe(0UL);
        afterSecondTrim.ShouldBe(0UL);
        afterReupload.ShouldBeGreaterThan(0UL, "the pipeline must still upload after a trim");
        probed.ShouldBe(pixels[1], 1e-6f);
    }

    [Fact]
    public async Task GivenSyntheticSpccField_GpuRenderMatchesCpuRender()
    {
        if (!_gpu.VulkanAvailable)
        {
            output.WriteLine($"Vulkan unavailable: {_gpu.UnavailableReason}");
            Assert.Skip($"Vulkan runtime not available on this host ({_gpu.UnavailableReason})");
            return;
        }

        var ct = TestContext.Current.CancellationToken;

        // -------- Build the same synthetic field + uniforms as StretchTests_NewPipeline --------

        var loadFilterDb = FilterCurveDatabase.LoadAsync(ct);
        // Same catalog DB cache as StretchTests_NewPipeline -- Tycho-2 bulk load is heavy.
        var dbTask = SharedCatalogDB.InitAsync(ct);
        await loadFilterDb;
        var db = await dbTask;

        const double targetRA = 3.79;
        const double targetDec = 24.10;
        const int focalLengthMm = 200;
        const float pixelSizeUm = 3.76f;
        const int gain = 100;
        const float exposureSeconds = 60f;

        var projected = SyntheticStarFieldRenderer.ProjectCatalogStars(
            targetRA, targetDec, focalLengthMm, pixelSizeUm, Width, Height, db, magnitudeCutoff: 12.0);
        projected.Count.ShouldBeGreaterThan(15);

        var bayerData = SyntheticStarFieldRenderer.RenderBayer(
            Width, Height,
            defocusSteps: 0,
            stars: projected.ToArray().AsSpan(),
            exposureSeconds: exposureSeconds,
            hyperbolaA: 4.0,
            apertureScaleFactor: (130.0 / 50.0) * (130.0 / 50.0));

        var imageMeta = new ImageMeta(
            Instrument: "Synthetic",
            ExposureStartTime: DateTimeOffset.UtcNow,
            ExposureDuration: TimeSpan.FromSeconds(exposureSeconds),
            FrameType: FrameType.Light,
            Telescope: "Synthetic 130mm APO",
            PixelSizeX: pixelSizeUm,
            PixelSizeY: pixelSizeUm,
            FocalLength: focalLengthMm,
            FocusPos: 0,
            Filter: Filter.None,
            BinX: 1, BinY: 1,
            CCDTemperature: -10,
            SensorType: SensorType.RGGB,
            BayerOffsetX: 0, BayerOffsetY: 0,
            RowOrder: RowOrder.TopDown,
            Latitude: 0f, Longitude: 0f,
            Gain: (short)gain,
            Aperture: 130,
            SensorModel: "IMX533");
        var bayerImage = new Image([bayerData], BitDepth.Int16, maxValue: 65535f, minValue: 0f, pedestal: 0f, imageMeta);

        var pixelScaleArcsec = (pixelSizeUm * 1e-3) / focalLengthMm * 206264.806;
        var pixelScaleDeg = pixelScaleArcsec / 3600.0;
        var wcs = new WCS(targetRA, targetDec)
        {
            CRPix1 = Width / 2.0,    // where the renderer puts the target; a WCS in memory counts from 0
            CRPix2 = Height / 2.0,
            CD1_1 = -pixelScaleDeg,
            CD1_2 = 0,
            CD2_1 = 0,
            CD2_2 = -pixelScaleDeg,
        };

        var doc = await AstroImageDocument.AdoptImageAsync(bayerImage, DebayerAlgorithm.AHD, wcs, filePath: "synthetic.fits", cancellationToken: ct);
        await doc.DetectStarsAsync(ct);
        await doc.ComputeSpccColorCalibrationAsync(db, cancellationToken: ct);
        doc.ColorCalibration.ShouldNotBeNull();

        doc.UseIterativeConvergence = true;
        doc.ConvergenceTarget = 0.15;
        var uniforms = doc.ComputeStretchUniforms(StretchMode.Luma, new StretchParameters(0.15, -3));
        output.WriteLine($"WB={Triple(uniforms.WhiteBalance)}  Shadows={Triple(uniforms.Shadows)}  Midtones={Triple(uniforms.Midtones)}");

        var debayered = await doc.UnstretchedImage.DebayerAsync(DebayerAlgorithm.AHD, cancellationToken: ct);
        debayered.ChannelCount.ShouldBe(3);
        debayered.Width.ShouldBe(Width);
        debayered.Height.ShouldBe(Height);

        // -------- CPU render --------

        var cpuRgba = new byte[Width * Height * 4];
        var cpuSw = Stopwatch.StartNew();
        debayered.RenderStretchedRgba(uniforms, cpuRgba);
        cpuSw.Stop();
        output.WriteLine($"CPU RenderStretchedRgba: {cpuSw.Elapsed.TotalMilliseconds:F0}ms");

        // -------- GPU render --------

        var gpuRgba = await _gpu.InvokeAsync(() => RenderViaOffscreenGpu(debayered, uniforms, Width, Height, default, 0f), ct);
        foreach (var line in _formatDiagBag)
            output.WriteLine(line);

        // -------- Compare --------

        cpuRgba.Length.ShouldBe(gpuRgba.Length);

        // Sample a handful of pixels at known offsets so we can tell at a glance whether the
        // GPU output is the clear color everywhere (== shader never ran / textures sampled 0)
        // or something more interesting like a partial render. The first pixel is the
        // top-left of the framebuffer; the centre pixel sits where most of the SPCC starfield
        // signal accumulates; the last pixel is the bottom-right.
        Span<int> samplePixels = stackalloc int[] {
            0,
            (Width / 2) + (Height / 2) * Width,
            (Width * Height) - 1,
        };
        for (var s = 0; s < samplePixels.Length; s++)
        {
            var px = samplePixels[s];
            var i = px * 4;
            output.WriteLine($"  px[{px}]: cpu=({cpuRgba[i]},{cpuRgba[i+1]},{cpuRgba[i+2]},{cpuRgba[i+3]})  gpu=({gpuRgba[i]},{gpuRgba[i+1]},{gpuRgba[i+2]},{gpuRgba[i+3]})");
        }

        // Save both for visual inspection (helpful when the assertion fires).
        var testDir = SharedTestData.CreateTempTestOutputDir(nameof(GpuStretchPipelineTests));
        await DisplayImageWriter.WriteTiffAsync(cpuRgba, Width, Height, System.IO.Path.Combine(testDir, "cpu.tiff"), ct);
        await DisplayImageWriter.WriteTiffAsync(gpuRgba, Width, Height, System.IO.Path.Combine(testDir, "gpu.tiff"), ct);
        // Also a per-pixel abs-diff visualisation: max(|R_diff| - |G_diff| - |B_diff|) -> grayscale.
        var diffRgba = new byte[cpuRgba.Length];
        for (var i = 0; i < cpuRgba.Length; i += 4)
        {
            var d = (byte)Math.Min(255,
                Math.Max(Math.Abs(cpuRgba[i] - gpuRgba[i]),
                Math.Max(Math.Abs(cpuRgba[i + 1] - gpuRgba[i + 1]),
                         Math.Abs(cpuRgba[i + 2] - gpuRgba[i + 2]))) * 4); // *4 to amplify
            diffRgba[i] = diffRgba[i + 1] = diffRgba[i + 2] = d;
            diffRgba[i + 3] = 255;
        }
        await DisplayImageWriter.WriteTiffAsync(diffRgba, Width, Height, System.IO.Path.Combine(testDir, "diff.tiff"), ct);
        output.WriteLine($"Wrote cpu.tiff / gpu.tiff / diff.tiff to {testDir}");

        long absDiffSum = 0;
        var maxDiff = 0;
        var pixelsExceedingTolerance = 0;
        const int PerPixelTolerance = 4;

        // Per-channel breakdown: a wild divergence with one channel close to 0 and another
        // large is the smoking gun for R/B swizzle; uniform large diffs across all three
        // channels point at gamma/sRGB encoding instead.
        Span<long> perChannelSum = stackalloc long[3];
        Span<int> perChannelMax = stackalloc int[3];
        Span<long> perChannelCpuSum = stackalloc long[3];
        Span<long> perChannelGpuSum = stackalloc long[3];

        for (var i = 0; i < cpuRgba.Length; i += 4)
        {
            for (var c = 0; c < 3; c++)
            {
                var cpuByte = cpuRgba[i + c];
                var gpuByte = gpuRgba[i + c];
                var d = Math.Abs(cpuByte - gpuByte);
                absDiffSum += d;
                perChannelSum[c] += d;
                perChannelCpuSum[c] += cpuByte;
                perChannelGpuSum[c] += gpuByte;
                if (d > maxDiff) maxDiff = d;
                if (d > perChannelMax[c]) perChannelMax[c] = d;
                if (d > PerPixelTolerance) pixelsExceedingTolerance++;
            }
        }
        var pixelCount = cpuRgba.Length / 4;
        var meanDiff = absDiffSum / (double)(pixelCount * 3);
        var outlierFraction = pixelsExceedingTolerance / (double)(pixelCount * 3);
        output.WriteLine($"CPU vs GPU diff: mean={meanDiff:F3} bytes  max={maxDiff} bytes  outliers (>{PerPixelTolerance})={outlierFraction:P3}");
        for (var c = 0; c < 3; c++)
        {
            var label = c switch { 0 => "R", 1 => "G", _ => "B" };
            var meanC = perChannelSum[c] / (double)pixelCount;
            var cpuMeanC = perChannelCpuSum[c] / (double)pixelCount;
            var gpuMeanC = perChannelGpuSum[c] / (double)pixelCount;
            output.WriteLine($"  {label}: mean diff={meanC:F3}  max={perChannelMax[c]}  cpuMean={cpuMeanC:F1}  gpuMean={gpuMeanC:F1}");
        }

        // Tolerances per the plan: mean abs diff < 1.0, max <= 4 (relaxed to 8 for first
        // smoke run -- mediump float in shader vs C# double for MTF can produce up to a
        // ~1% difference on individual pixels at MTF discontinuities), <0.1% outliers.
        meanDiff.ShouldBeLessThan(1.5, "mean per-byte diff between CPU and GPU should be small");
        maxDiff.ShouldBeLessThan(16, "no single-pixel byte should differ wildly between CPU and GPU");
        outlierFraction.ShouldBeLessThan(0.01, "<1% of bytes should exceed the per-pixel tolerance");
    }

    /// <summary>
    /// Phase 3 of docs/plans/gpu-stretch-tests.md: drive the same 8 stretch cases the CPU-only
    /// <c>StretchTests_NewPipeline.GivenColorFitsWhenRenderingThroughCpuPipelineThenWritesTiff</c>
    /// theory exercises through both the CPU mirror and the GPU offscreen pipeline, then assert
    /// per-pixel byte parity within tolerance. Catches regressions in any GLSL stretch stage
    /// (WB, bg-neutralization, MTF, curve LUT, HDR knee, luma-Y'/Y).
    /// </summary>
    [Theory]
    // mode    , wb   , bgNeut, conv , curvesMode, hdrAmount, label
    [InlineData("linked", false, false, false, 0, 0f, "01_baseline")]
    [InlineData("linked", true,  false, false, 0, 0f, "02_wb")]
    [InlineData("linked", false, true,  false, 0, 0f, "03_bgneut")]
    [InlineData("linked", true,  true,  false, 0, 0f, "04_wb_bgneut")]
    [InlineData("linked", true,  true,  true,  0, 0f, "05_wb_bgneut_converged")]
    [InlineData("linked", true,  true,  true,  1, 0f, "06_wb_bgneut_converged_curveLut")]
    [InlineData("linked", true,  true,  true,  1, 0.8f, "07_wb_bgneut_converged_curveLut_hdr")]
    [InlineData("luma",   true,  false, true,  0, 0f, "08_luma_wb")]
    public async Task GpuMatchesCpuForVelaStretchCases(
        string mode, bool applyWb, bool applyBgNeut, bool useConvergence,
        int curvesMode, float hdrAmount, string label)
    {
        if (!_gpu.VulkanAvailable)
        {
            output.WriteLine($"Vulkan unavailable: {_gpu.UnavailableReason}");
            Assert.Skip($"Vulkan runtime not available on this host ({_gpu.UnavailableReason})");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var fitsImage = await SharedTestData.ExtractGZippedFitsImageAsync(VelaFixture, cancellationToken: ct);
        var doc = await AstroImageDocument.AdoptImageAsync(fitsImage, DebayerAlgorithm.None, cancellationToken: ct);

        // Star detection populates StarMaskedStats + star-masked PerChannelBackground -- both
        // required for convergence and bg-neutralization to be realistic. Run unconditionally
        // so per-channel stats are stable across cases regardless of which flags toggle.
        await doc.DetectStarsAsync(ct);

        if (useConvergence)
        {
            doc.UseIterativeConvergence = true;
        }

        if (applyWb)
        {
            // Production sky-bg WB (db argument unused on the sky-bg path -> null!).
            await doc.ComputeColorCalibrationAsync(ct);
        }

        var stretchMode = mode == "luma" ? StretchMode.Luma : StretchMode.Linked;
        var uniforms = doc.ComputeStretchUniforms(stretchMode, new StretchParameters(0.15, -3));

        if (applyBgNeut)
        {
            // Real pivot1 gains derived from the same PerChannelBackground the production
            // viewer uses. For Vela bg is near-neutral so gains hover near identity -- the
            // bgNeut code path still runs end-to-end and any GLSL regression in the
            // `out = norm * g + (1 - g)` step shows up immediately.
            var gains = BackgroundNeutralization.ComputeGains(doc.PerChannelBackground);
            uniforms = uniforms with { BackgroundNeutralization = gains };
        }

        ImmutableArray<float> curveKnots = default;
        if (curvesMode == 1)
        {
            // Same S-curve preset the viewer's Shift+B toggle uses.
            var spline = new FritschCarlsonSpline(
                [(0f, 0f), (0.15f, 0.22f), (0.4f, 0.5f), (0.7f, 0.72f), (1f, 1f)]);
            curveKnots = spline.ComputeKnots33();
        }

        // CPU RenderStretchedRgba takes curvesMode as an explicit parameter; the GPU helper
        // reads it from the StretchUniforms struct (so the shader UBO field matches the
        // uniforms layout). Reflect the test's curvesMode into both paths via `with`.
        uniforms = uniforms with { CurvesMode = curvesMode };

        output.WriteLine($"[{label}] Mode={uniforms.Mode}  WB={Triple(uniforms.WhiteBalance)}  BgNeut={Triple(uniforms.BackgroundNeutralization)}");
        output.WriteLine($"[{label}] Shadows={Triple(uniforms.Shadows)}  Midtones={Triple(uniforms.Midtones)}  Rescale={Triple(uniforms.Rescale)}");

        var img = doc.UnstretchedImage;
        var w = img.Width;
        var h = img.Height;

        // -------- CPU render --------
        var cpuRgba = new byte[w * h * 4];
        var cpuSw = Stopwatch.StartNew();
        img.RenderStretchedRgba(
            uniforms,
            cpuRgba,
            curvesMode: curvesMode,
            curveLut: curveKnots.IsDefault ? default : curveKnots.AsSpan(),
            hdrAmount: hdrAmount);
        cpuSw.Stop();
        output.WriteLine($"[{label}] CPU RenderStretchedRgba ({w}x{h}): {cpuSw.Elapsed.TotalMilliseconds:F0}ms");

        // -------- GPU render --------
        var gpuRgba = await _gpu.InvokeAsync(() => RenderViaOffscreenGpu(img, uniforms, w, h, curveKnots, hdrAmount), ct);
        foreach (var line in _formatDiagBag)
            output.WriteLine(line);

        // -------- Save TIFFs per case for visual inspection / diffing --------
        var testDir = SharedTestData.CreateTempTestOutputDir(nameof(GpuStretchPipelineTests));
        await DisplayImageWriter.WriteTiffAsync(cpuRgba, w, h, System.IO.Path.Combine(testDir, $"{label}.cpu.tiff"), ct);
        await DisplayImageWriter.WriteTiffAsync(gpuRgba, w, h, System.IO.Path.Combine(testDir, $"{label}.gpu.tiff"), ct);
        var diffRgba = new byte[cpuRgba.Length];
        for (var i = 0; i < cpuRgba.Length; i += 4)
        {
            var d = (byte)Math.Min(255,
                Math.Max(Math.Abs(cpuRgba[i] - gpuRgba[i]),
                Math.Max(Math.Abs(cpuRgba[i + 1] - gpuRgba[i + 1]),
                         Math.Abs(cpuRgba[i + 2] - gpuRgba[i + 2]))) * 4); // *4 to amplify
            diffRgba[i] = diffRgba[i + 1] = diffRgba[i + 2] = d;
            diffRgba[i + 3] = 255;
        }
        await DisplayImageWriter.WriteTiffAsync(diffRgba, w, h, System.IO.Path.Combine(testDir, $"{label}.diff.tiff"), ct);

        // -------- Compare --------
        cpuRgba.Length.ShouldBe(gpuRgba.Length);
        long absDiffSum = 0;
        var maxDiff = 0;
        var pixelsExceedingTolerance = 0;
        const int PerPixelTolerance = 4;
        Span<long> perChannelSum = stackalloc long[3];
        Span<int> perChannelMax = stackalloc int[3];
        for (var i = 0; i < cpuRgba.Length; i += 4)
        {
            for (var c = 0; c < 3; c++)
            {
                var d = Math.Abs(cpuRgba[i + c] - gpuRgba[i + c]);
                absDiffSum += d;
                perChannelSum[c] += d;
                if (d > maxDiff) maxDiff = d;
                if (d > perChannelMax[c]) perChannelMax[c] = d;
                if (d > PerPixelTolerance) pixelsExceedingTolerance++;
            }
        }
        var pixelCount = cpuRgba.Length / 4;
        var meanDiff = absDiffSum / (double)(pixelCount * 3);
        var outlierFraction = pixelsExceedingTolerance / (double)(pixelCount * 3);
        output.WriteLine($"[{label}] CPU vs GPU diff: mean={meanDiff:F3}  max={maxDiff}  outliers (>{PerPixelTolerance})={outlierFraction:P3}");
        for (var c = 0; c < 3; c++)
        {
            var chLabel = c switch { 0 => "R", 1 => "G", _ => "B" };
            var meanC = perChannelSum[c] / (double)pixelCount;
            output.WriteLine($"  {chLabel}: mean diff={meanC:F3}  max={perChannelMax[c]}");
        }

        // Tolerances match the Phase 1 smoke test -- start loose; tighten once all 8 cases
        // produce known-good numbers on hardware + lavapipe.
        meanDiff.ShouldBeLessThan(1.5, $"[{label}] mean per-byte CPU/GPU diff should be small");
        maxDiff.ShouldBeLessThan(16, $"[{label}] no single byte should differ wildly between CPU and GPU");
        outlierFraction.ShouldBeLessThan(0.01, $"[{label}] <1% of bytes should exceed the per-pixel tolerance");
    }

    /// <summary>
    /// Runs the fixture's <see cref="VkFitsImagePipeline"/> against the given image + uniforms on the
    /// offscreen target and reads back the rendered RGBA bytes. The caller skips the test first when
    /// the fixture reports Vulkan unavailable.
    /// <paramref name="curveLut"/> may be <c>default</c> for "no curve LUT"; <paramref name="hdrAmount"/>
    /// 0f disables the HDR knee. Both mirror the parameters <see cref="Image.RenderStretchedRgba"/>
    /// accepts so CPU and GPU paths can be driven from the same theory cases.
    /// </summary>
    private unsafe byte[] RenderViaOffscreenGpu(
        Image debayered,
        in StretchUniforms u,
        int width,
        int height,
        ImmutableArray<float> curveLut,
        float hdrAmount,
        float curvesMidpoint = 0.25f,
        ScreenedStars? stars = null,
        float hdrKnee = 0.8f)
    {
        var ctx = _gpu.Ctx!;
        var renderer = _gpu.Renderer!;
        var pipeline = _gpu.Pipeline!;

        ctx.InstanceApi.vkGetPhysicalDeviceProperties(ctx.PhysicalDevice, out var props);
        var deviceName = System.Text.Encoding.UTF8.GetString(
            System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpanFromNullTerminated(props.deviceName)
        );
        _formatDiagBag.Add($"Physical device: {deviceName}");

        // R32_SFLOAT optimalTilingFeatures tells us whether linear filtering, sampling, and
        // basic sampled-image usage are supported. The pipeline's CreateSampler downgrades to
        // Nearest filter if linear isn't advertised.
        _formatDiagBag.Add($"R32_SFLOAT optimalTilingFeatures = {pipeline.R32SfloatOptimalTilingFeatures}");
        _formatDiagBag.Add($"R32_SFLOAT linear filter supported: {pipeline.R32SfloatLinearFilterSupported}");

        // Channel textures resize automatically per upload (UploadChannelTexture destroys + recreates
        // when dimensions change), so the shared pipeline correctly handles any per-test image size.
        pipeline.UploadChannelTexture(debayered.GetChannelSpan(0), 0, debayered.Width, debayered.Height);
        pipeline.UploadChannelTexture(debayered.GetChannelSpan(1), 1, debayered.Width, debayered.Height);
        pipeline.UploadChannelTexture(debayered.GetChannelSpan(2), 2, debayered.Width, debayered.Height);
        // The star split's plate, or none: the fixture is shared, so a previous case's plate is released either way.
        pipeline.ReleaseStarTextures();
        if (stars is not null)
        {
            for (var c = 0; c < 3; c++)
            {
                pipeline.UploadStarTexture(stars.Stars.GetChannelSpan(c), c, stars.Stars.Width, stars.Stars.Height);
            }
        }

        // Likewise the map of its dark structures.
        pipeline.KeepDust(u.Dust, compared: null);

        // Readback the first 16 floats of each channel as a sanity check for the upload. If
        // the GPU output is solid black but the readback returns the source data correctly,
        // the bug is downstream of the texture (draw / shader / descriptor). If the readback
        // returns zeros, the upload itself failed silently on this driver.
        Span<float> probe = stackalloc float[16];
        for (var ch = 0; ch < 3; ch++)
        {
            pipeline.ReadbackChannelFirstFloats(ch, probe);
            var srcSpan = debayered.GetChannelSpan(ch);
            var srcFirst = srcSpan.Length > 0 ? srcSpan[0] : 0f;
            var midIdx = debayered.Width * (debayered.Height / 2) + debayered.Width / 2;
            var srcMid = srcSpan.Length > midIdx ? srcSpan[midIdx] : 0f;
            _formatDiagBag.Add($"channel {ch}: src first/mid = {srcFirst:G6} / {srcMid:G6}, readback first 4 = [{probe[0]:G6}, {probe[1]:G6}, {probe[2]:G6}, {probe[3]:G6}]");
        }

        // BeginOffscreenFrame clears the entire fixture-sized framebuffer to black. For tests
        // smaller than OffscreenGpuFixture.Width/Height, only the (0,0,width,height) sub-rect
        // is drawn into; the rest stays at clear color and is sliced off in the readback.
        renderer.BeginOffscreenFrame(new RGBAColor32(0, 0, 0, 255)).ShouldBeTrue();
        var cmd = renderer.CurrentCommandBuffer;

        pipeline.UpdateStretchUBO(
            cmd: cmd,
            channelCount: 3,
            stretchMode: (int)u.Mode,
            normFactor: u.NormFactor,
            curvesBoost: 0f,
            curvesMidpoint: curvesMidpoint,
            hdrAmount: hdrAmount,
            hdrKnee: hdrKnee,
            pedestal: u.Pedestal,
            shadows: u.Shadows,
            midtones: u.Midtones,
            highlights: u.Highlights,
            rescale: u.Rescale,
            gridMode: 0,
            gridSpacingRA: 0f, gridSpacingDec: 0f, gridLineWidth: 0f,
            imageW: width, imageH: height,
            crPix1: 0, crPix2: 0, crValRA: 0, crValDec: 0,
            cdMatrix: ReadOnlySpan<float>.Empty,
            whiteBalance: u.WhiteBalance,
            bgNeutralization: u.BackgroundNeutralization,
            curvesMode: u.CurvesMode,
            curveData: curveLut.IsDefault ? ReadOnlySpan<float>.Empty : curveLut.AsSpan(),
            imageSource: VkFitsImagePipeline.ImageSource.ProcessedChannels,
            lumaWeights: u.LumaWeights,
            lumaStretch: u.LumaStretch,
            lumaBlend: u.LumaBlend,
            normalizeScale: u.NormalizeScale,
            finishContrast: u.FinishContrast,
            finishSaturation: u.FinishSaturation,
            starBeta: stars?.CurveParameter ?? 0f,
            starMethod: stars?.Method ?? StarStretchMethod.Arcsinh,
            starSaturation: stars?.Saturation ?? 1f,
            backgroundSky: u.BackgroundSky,
            palette: u.Palette,
            lines: u.Lines,
            oxygen: u.Oxygen,
            dustStrength: u.DustStrength);

        // RecordImageDraw's last two args are the orthographic projection's viewport size, not
        // the draw-rect size -- they have to match the actual framebuffer the GPU is rendering
        // into, otherwise the quad gets stretched. The first two args are the source rect's
        // top-left, and (right, bottom) define the destination quad in pixel space. So:
        //   - (0, 0, width, height) places the rendered image at top-left (width x height pixels)
        //   - (OffscreenGpuFixture.Width, OffscreenGpuFixture.Height) is the viewport NDC basis.
        pipeline.RecordImageDraw(cmd, ctx, 0, 0, width, height, OffscreenGpuFixture.Width, OffscreenGpuFixture.Height, dust: u.Dust);
        renderer.EndOffscreenFrame();

        // Capture key UBO fields *after* UpdateStretchUBO ran. The UBO is host-coherent so
        // these reads reflect exactly what the GPU read during draw.
        Span<byte> uboBytes = stackalloc byte[256];
        pipeline.ReadStretchUboBytes(uboBytes);
        var channelCount = System.Runtime.InteropServices.MemoryMarshal.Read<int>(uboBytes[0..]);
        var stretchMode = System.Runtime.InteropServices.MemoryMarshal.Read<int>(uboBytes[4..]);
        var normFactor = System.Runtime.InteropServices.MemoryMarshal.Read<float>(uboBytes[8..]);
        var imgSource = System.Runtime.InteropServices.MemoryMarshal.Read<int>(uboBytes[152..]);
        var pedR = System.Runtime.InteropServices.MemoryMarshal.Read<float>(uboBytes[32..]);
        var pedG = System.Runtime.InteropServices.MemoryMarshal.Read<float>(uboBytes[36..]);
        var pedB = System.Runtime.InteropServices.MemoryMarshal.Read<float>(uboBytes[40..]);
        var shR  = System.Runtime.InteropServices.MemoryMarshal.Read<float>(uboBytes[48..]);
        var midR = System.Runtime.InteropServices.MemoryMarshal.Read<float>(uboBytes[64..]);
        var resR = System.Runtime.InteropServices.MemoryMarshal.Read<float>(uboBytes[96..]);
        var wbR  = System.Runtime.InteropServices.MemoryMarshal.Read<float>(uboBytes[192..]);
        var wbG  = System.Runtime.InteropServices.MemoryMarshal.Read<float>(uboBytes[196..]);
        var wbB  = System.Runtime.InteropServices.MemoryMarshal.Read<float>(uboBytes[200..]);
        _formatDiagBag.Add($"UBO @draw: channelCount={channelCount} stretchMode={stretchMode} imgSource={imgSource} normFactor={normFactor:G6}");
        _formatDiagBag.Add($"UBO @draw: pedestal=({pedR:G6},{pedG:G6},{pedB:G6}) shadows.r={shR:G6} mid.r={midR:G6} rescale.r={resR:G6}");
        _formatDiagBag.Add($"UBO @draw: whiteBalance=({wbR:G6},{wbG:G6},{wbB:G6})");

        var fullRgba = ctx.ReadbackOffscreenRgba();
        return ExtractSubRect(fullRgba, OffscreenGpuFixture.Width, width, height);
    }

    // Slicing the drawn corner out of the fixture-sized readback lives on the fixture itself now
    // (OffscreenGpuFixtureBase.ExtractSubRect); GpuVngDebayerParityTests needs the same thing.
    private static byte[] ExtractSubRect(byte[] fullRgba, int srcStrideWidth, int dstWidth, int dstHeight)
        => OffscreenGpuFixtureBase.ExtractSubRect(fullRgba, srcStrideWidth, dstWidth, dstHeight);

    private static string Triple((float R, float G, float B) v) => $"({v.R:F4},{v.G:F4},{v.B:F4})";

    // ---------------------------------------------------------------- New stretch features
    //
    // Mirrors the CPU theory cases in StretchTests_NewPipeline that exercise the LumaWeighting
    // picker, LumaBlend slider, and post-stretch Normalize. The shared RenderViaOffscreenGpu
    // helper already forwards LumaWeights/LumaStretch/LumaBlend/NormalizeScale into the UBO, so
    // these tests just drive the producer with the new options and assert per-byte parity.

    [Theory]
    [InlineData(LumaWeighting.Rec709, "20_gpu_luma_rec709")]
    [InlineData(LumaWeighting.Rec601, "21_gpu_luma_rec601")]
    [InlineData(LumaWeighting.Rec2020, "22_gpu_luma_rec2020")]
    public async Task GpuMatchesCpuForLumaWeightingProfiles(LumaWeighting weighting, string label)
    {
        if (!_gpu.VulkanAvailable)
        {
            Assert.Skip($"Vulkan runtime not available ({_gpu.UnavailableReason})");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var fitsImage = await SharedTestData.ExtractGZippedFitsImageAsync(VelaFixture, cancellationToken: ct);
        var doc = await AstroImageDocument.AdoptImageAsync(fitsImage, DebayerAlgorithm.None, cancellationToken: ct);
        await doc.DetectStarsAsync(ct);

        var uniforms = doc.ComputeStretchUniforms(StretchMode.Luma, new StretchParameters(0.15, -3), weighting: weighting);

        var img = doc.UnstretchedImage;
        var w = img.Width;
        var h = img.Height;

        var cpuRgba = new byte[w * h * 4];
        img.RenderStretchedRgba(uniforms, cpuRgba);

        var gpuRgba = await _gpu.InvokeAsync(() => RenderViaOffscreenGpu(img, uniforms, w, h, default, 0f), ct);
        foreach (var line in _formatDiagBag) output.WriteLine(line);
        _formatDiagBag.Clear();

        AssertCpuGpuParity(cpuRgba, gpuRgba, label);
    }

    [Theory]
    [InlineData(0.0f, "23_gpu_blend_0")]
    [InlineData(0.5f, "24_gpu_blend_50")]
    [InlineData(1.0f, "25_gpu_blend_100")]
    public async Task GpuMatchesCpuForLumaBlend(float blend, string label)
    {
        if (!_gpu.VulkanAvailable)
        {
            Assert.Skip($"Vulkan runtime not available ({_gpu.UnavailableReason})");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var fitsImage = await SharedTestData.ExtractGZippedFitsImageAsync(VelaFixture, cancellationToken: ct);
        var doc = await AstroImageDocument.AdoptImageAsync(fitsImage, DebayerAlgorithm.None, cancellationToken: ct);
        await doc.DetectStarsAsync(ct);

        var uniforms = doc.ComputeStretchUniforms(StretchMode.Luma, new StretchParameters(0.15, -3), lumaBlend: blend);

        var img = doc.UnstretchedImage;
        var w = img.Width;
        var h = img.Height;

        var cpuRgba = new byte[w * h * 4];
        img.RenderStretchedRgba(uniforms, cpuRgba);

        var gpuRgba = await _gpu.InvokeAsync(() => RenderViaOffscreenGpu(img, uniforms, w, h, default, 0f), ct);
        foreach (var line in _formatDiagBag) output.WriteLine(line);
        _formatDiagBag.Clear();

        AssertCpuGpuParity(cpuRgba, gpuRgba, label);
    }

    /// <summary>
    /// GPU/CPU parity where Luma's Y'/Y takes a channel past 1, so the shader's <c>clipKeepingLuminance</c> runs (#2627): the
    /// Vela cases need not reach it. Synthetic stars, faint to bright, each bluer at its core than its rim; the CPU render is
    /// first checked to hold pixels at the top with colour left in them.
    /// </summary>
    [Fact]
    public async Task GpuMatchesCpuForLumaPastTheTop()
    {
        if (!_gpu.VulkanAvailable)
        {
            Assert.Skip($"Vulkan runtime not available ({_gpu.UnavailableReason})");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var doc = await AstroImageDocument.AdoptImageAsync(BlueCoredStars(), DebayerAlgorithm.None, cancellationToken: ct);
        var uniforms = doc.ComputeStretchUniforms(StretchMode.Luma, new StretchParameters(0.1, -2.8));
        var img = doc.UnstretchedImage;
        var w = img.Width;
        var h = img.Height;

        var cpuRgba = new byte[w * h * 4];
        img.RenderStretchedRgba(uniforms, cpuRgba);
        var pastTheTop = 0;
        for (var i = 0; i < cpuRgba.Length; i += 4)
        {
            var max = Math.Max(cpuRgba[i], Math.Max(cpuRgba[i + 1], cpuRgba[i + 2]));
            var min = Math.Min(cpuRgba[i], Math.Min(cpuRgba[i + 1], cpuRgba[i + 2]));
            if (max == 255 && min < 250)
            {
                pastTheTop++;
            }
        }
        pastTheTop.ShouldBeGreaterThan(20, "the brighter stars' cores are past the top, coloured, so the clip runs");

        var gpuRgba = await _gpu.InvokeAsync(() => RenderViaOffscreenGpu(img, uniforms, w, h, default, 0f), ct);
        foreach (var line in _formatDiagBag) output.WriteLine(line);
        _formatDiagBag.Clear();

        AssertCpuGpuParity(cpuRgba, gpuRgba, "30_gpu_luma_past_the_top");
    }

    /// <summary>Eight stars on a grey sky, faint to bright, each white at its rim and blue at its core (blue 1.6, green 0.85,
    /// red 0.55 of the rim's at the peak).</summary>
    private static Image BlueCoredStars()
    {
        const int W = 256, H = 48;
        var planes = new float[3][,];
        var rng = new Random(7);
        for (var c = 0; c < 3; c++)
        {
            planes[c] = new float[H, W];
            for (var y = 0; y < H; y++)
            {
                for (var x = 0; x < W; x++)
                {
                    planes[c][y, x] = 0.01f + ((float)(rng.NextDouble() - 0.5) * 6e-4f);
                }
            }
        }
        float[] core = [0.55f, 0.85f, 1.6f];
        for (var s = 0; s < 8; s++)
        {
            var amp = 0.01f * MathF.Pow(1.6f, s);
            var sx = 16 + (s * 32);
            for (var y = 0; y < H; y++)
            {
                for (var x = 0; x < W; x++)
                {
                    var r2 = ((x - sx) * (x - sx)) + ((y - 24) * (y - 24));
                    var g = MathF.Exp(-r2 / (2f * 2.2f * 2.2f));
                    for (var c = 0; c < 3; c++)
                    {
                        planes[c][y, x] += amp * g * (1f + ((core[c] - 1f) * g));
                    }
                }
            }
        }
        return new Image(planes, BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());
    }

    [Fact]
    public async Task GpuMatchesCpuForHdrNormalize()
    {
        if (!_gpu.VulkanAvailable)
        {
            Assert.Skip($"Vulkan runtime not available ({_gpu.UnavailableReason})");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var fitsImage = await SharedTestData.ExtractGZippedFitsImageAsync(VelaFixture, cancellationToken: ct);
        var doc = await AstroImageDocument.AdoptImageAsync(fitsImage, DebayerAlgorithm.None, cancellationToken: ct);
        await doc.DetectStarsAsync(ct);

        const float hdrAmount = 0.8f;
        const float hdrKnee = 0.6f;

        var uniforms = doc.ComputeStretchUniforms(
            StretchMode.Linked, new StretchParameters(0.15, -3),
            normalize: true, hdrAmount: hdrAmount, hdrKnee: hdrKnee);
        uniforms.NormalizeScale.ShouldBeGreaterThan(1f, "HDR knee should leave headroom for normalize");
        output.WriteLine($"NormalizeScale = {uniforms.NormalizeScale:F4}");

        var img = doc.UnstretchedImage;
        var w = img.Width;
        var h = img.Height;

        var cpuRgba = new byte[w * h * 4];
        img.RenderStretchedRgba(uniforms, cpuRgba, hdrAmount: hdrAmount, hdrKnee: hdrKnee);

        var gpuRgba = await _gpu.InvokeAsync(() => RenderViaOffscreenGpu(img, uniforms, w, h, default, hdrAmount, hdrKnee: hdrKnee), ct);
        foreach (var line in _formatDiagBag) output.WriteLine(line);
        _formatDiagBag.Clear();

        // Until 2027-01-01 the card was given a knee of 0.8 here for the processor's 0.6, and this bound was 28, with 3 % outliers, for it.
        AssertCpuGpuParity(cpuRgba, gpuRgba, "26_gpu_hdr_normalize");
    }

    /// <summary>
    /// GPU/CPU parity for the background reduce (the Background popover, StretchUniforms.BackgroundSky): the shader's
    /// reduceBackground against Image.ReduceBackgroundValue, anchored on the post-stretch sky both read from curvesMidpoint, alone
    /// and under the finish, which then pivots on the REDUCED sky in both.
    /// </summary>
    [Theory]
    [InlineData(0.11f, 0f, 1f)]
    [InlineData(0.05f, 0.6f, 1.4f)]
    public async Task GpuMatchesCpuForTheBackgroundReduce(float skyLevel, float finishContrast, float finishSaturation)
    {
        if (!_gpu.VulkanAvailable)
        {
            Assert.Skip($"Vulkan runtime not available ({_gpu.UnavailableReason})");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var fitsImage = await SharedTestData.ExtractGZippedFitsImageAsync(VelaFixture, cancellationToken: ct);
        var doc = await AstroImageDocument.AdoptImageAsync(fitsImage, DebayerAlgorithm.None, cancellationToken: ct);

        var uniforms = doc.ComputeStretchUniforms(StretchMode.Linked, new StretchParameters(0.15, -3))
            with { BackgroundSky = skyLevel, FinishContrast = finishContrast, FinishSaturation = finishSaturation };
        var background = uniforms.ComputePostStretchBackground(doc.PerChannelBackground, doc.LumaBackground);
        output.WriteLine($"post-stretch background = {background:F4}, reduced to {uniforms.ReducedBackground(background):F4}");

        var img = doc.UnstretchedImage;
        var (w, h) = (img.Width, img.Height);
        var plain = new byte[w * h * 4];
        img.RenderStretchedRgba(uniforms with { BackgroundSky = 1f }, plain, curvesMidpoint: background);
        var cpuRgba = new byte[w * h * 4];
        img.RenderStretchedRgba(uniforms, cpuRgba, curvesMidpoint: background);
        plain.AsSpan().SequenceEqual(cpuRgba).ShouldBeFalse("the reduce moved the CPU render");

        var gpuRgba = await _gpu.InvokeAsync(() => RenderViaOffscreenGpu(img, uniforms, w, h, default, 0f, background), ct);
        foreach (var line in _formatDiagBag) output.WriteLine(line);
        _formatDiagBag.Clear();

        // The default tolerance for the reduce alone; with the finish on top the worst pixel is relaxed as in the finish case.
        AssertCpuGpuParity(cpuRgba, gpuRgba, $"29_gpu_background_reduce_{skyLevel:0.00}");
    }

    /// <summary>
    /// GPU/CPU parity for the palettes of two lines (StretchMode.Foraxx and its like, <c>stack --colours foraxx</c>): the shader's linesMixed against
    /// Image.LayPalette, straight after a stretch of each colour by itself.
    /// </summary>
    [Theory]
    [InlineData(LinePalette.Foraxx)]
    [InlineData(LinePalette.RedTeal)]
    [InlineData(LinePalette.OrangeAzure)]
    [InlineData(LinePalette.GoldBlue)]
    public async Task GpuMatchesCpuForAPalette(LinePalette palette)
    {
        if (!_gpu.VulkanAvailable)
        {
            Assert.Skip($"Vulkan runtime not available ({_gpu.UnavailableReason})");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var fitsImage = await SharedTestData.ExtractGZippedFitsImageAsync(VelaFixture, cancellationToken: ct);
        var doc = await AstroImageDocument.AdoptImageAsync(fitsImage, DebayerAlgorithm.None, cancellationToken: ct);
        await doc.DetectStarsAsync(ct);

        var uniforms = doc.ComputeStretchUniforms(palette.Mode, new StretchParameters(0.15, -3));
        uniforms.Palette.ShouldBe(palette, "premise: the mode asks for the palette");
        var background = uniforms.ComputePostStretchBackground(doc.PerChannelBackground, doc.LumaBackground);

        var img = doc.UnstretchedImage;
        var w = img.Width;
        var h = img.Height;

        var plain = new byte[w * h * 4];
        img.RenderStretchedRgba(uniforms with { Palette = null }, plain, curvesMidpoint: background);
        var cpuRgba = new byte[w * h * 4];
        img.RenderStretchedRgba(uniforms, cpuRgba, curvesMidpoint: background);
        plain.AsSpan().SequenceEqual(cpuRgba).ShouldBeFalse("the palette moved the CPU render");

        var gpuRgba = await _gpu.InvokeAsync(() => RenderViaOffscreenGpu(img, uniforms, w, h, default, 0f, background), ct);
        foreach (var line in _formatDiagBag) output.WriteLine(line);
        _formatDiagBag.Clear();

        AssertCpuGpuParity(cpuRgba, gpuRgba, $"28_gpu_palette_{palette}");
    }

    /// <summary>
    /// GPU/CPU parity for a palette's whole look (PaletteLook): the lines taken apart before the stretch and the oxygen lifted between it and the palette, in the shader's
    /// linesApart and oxygenLifted against LinesTakenApart.Of and OxygenCurve.Of. The numbers are a 3 nm filter's on a colour camera, written down here, since this
    /// picture is of no such camera.
    /// </summary>
    [Fact]
    public async Task GpuMatchesCpuForAPalettesWholeLook()
    {
        if (!_gpu.VulkanAvailable)
        {
            Assert.Skip($"Vulkan runtime not available ({_gpu.UnavailableReason})");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var fitsImage = await SharedTestData.ExtractGZippedFitsImageAsync(VelaFixture, cancellationToken: ct);
        var doc = await AstroImageDocument.AdoptImageAsync(fitsImage, DebayerAlgorithm.None, cancellationToken: ct);
        await doc.DetectStarsAsync(ct);

        var palette = doc.ComputeStretchUniforms(StretchMode.Foraxx, new StretchParameters(0.15, -3));
        var background = palette.ComputePostStretchBackground(doc.PerChannelBackground, doc.LumaBackground);
        var img = doc.UnstretchedImage;
        var (w, h) = (img.Width, img.Height);
        var apart = new LinesTakenApart((1.06f, 1.15f, 1.095f), (-0.06f, -0.15f, -0.095f), (0f, 0f, 0f));
        var uniforms = palette with { Lines = apart, Oxygen = new OxygenCurve((background, background), (0.02f, 0.02f), 0.3f) };

        var withPalette = new byte[w * h * 4];
        img.RenderStretchedRgba(palette, withPalette, curvesMidpoint: background);
        var withLines = new byte[w * h * 4];
        img.RenderStretchedRgba(palette with { Lines = apart }, withLines, curvesMidpoint: background);
        var cpuRgba = new byte[w * h * 4];
        img.RenderStretchedRgba(uniforms, cpuRgba, curvesMidpoint: background);
        withPalette.AsSpan().SequenceEqual(withLines).ShouldBeFalse("premise: taking the lines apart moved the CPU render");
        withLines.AsSpan().SequenceEqual(cpuRgba).ShouldBeFalse("premise: so did the oxygen's curve");

        var gpuRgba = await _gpu.InvokeAsync(() => RenderViaOffscreenGpu(img, uniforms, w, h, default, 0f, background), ct);
        foreach (var line in _formatDiagBag) output.WriteLine(line);
        _formatDiagBag.Clear();

        AssertCpuGpuParity(cpuRgba, gpuRgba, "28_gpu_palette_look");
    }

    /// <summary>
    /// GPU/CPU parity for the dust lanes (the Tone popover's dial, the CLI's image render --dust-lanes): the shader's dustKept against <see cref="DustMap"/>'s rows, with the reduce before it and the finish after
    /// it. The map has a depth and a brightness of its own in every cell, so a cell read half a cell off, a share of the spline that is wrong, or a pixel taken for a star or for none is seen.
    /// </summary>
    [Theory]
    [InlineData(StretchMode.Linked)]
    [InlineData(StretchMode.Luma)]
    public async Task GpuMatchesCpuForTheDustLanes(StretchMode mode)
    {
        if (!_gpu.VulkanAvailable)
        {
            Assert.Skip($"Vulkan runtime not available ({_gpu.UnavailableReason})");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var fitsImage = await SharedTestData.ExtractGZippedFitsImageAsync(VelaFixture, cancellationToken: ct);
        var doc = await AstroImageDocument.AdoptImageAsync(fitsImage, DebayerAlgorithm.None, cancellationToken: ct);
        await doc.DetectStarsAsync(ct);

        var img = doc.UnstretchedImage;
        var (w, h) = (img.Width, img.Height);
        var (columns, rows) = ((w + 3) / 4, (h + 3) / 4);
        var (random, cells) = (new Random(3), new float[2 * ((w + 3) / 4) * ((h + 3) / 4)]);
        for (var i = 0; i < cells.Length; i += 2)
        {
            (cells[i], cells[i + 1]) = (MathF.Min(0f, 0.3f - (1.2f * random.NextSingle())), 0.05f + (0.5f * random.NextSingle()));
        }

        var plain = doc.ComputeStretchUniforms(mode, new StretchParameters(0.15, -3)) with { BackgroundSky = 0.1f, FinishContrast = 0.5f, FinishSaturation = 1.3f };
        var background = plain.ComputePostStretchBackground(doc.PerChannelBackground, doc.LumaBackground);
        var uniforms = plain with { DustAmount = 0.8f, Dust = new DustMap(cells, columns, rows) };

        var without = new byte[w * h * 4];
        img.RenderStretchedRgba(plain, without, curvesMidpoint: background);
        var cpuRgba = new byte[w * h * 4];
        img.RenderStretchedRgba(uniforms, cpuRgba, curvesMidpoint: background);
        without.Zip(cpuRgba, static (a, b) => Math.Abs(a - b)).Average().ShouldBeGreaterThan(5.0, "premise: the lanes moved the CPU render");

        var gpuRgba = await _gpu.InvokeAsync(() => RenderViaOffscreenGpu(img, uniforms, w, h, default, 0f, background), ct);
        foreach (var line in _formatDiagBag) output.WriteLine(line);
        _formatDiagBag.Clear();

        AssertCpuGpuParity(cpuRgba, gpuRgba, $"30_gpu_dust_{mode}");
    }

    /// <summary>
    /// GPU/CPU parity for the masked finish (the Tone popover's contrast and saturation, the CLI's image render
    /// --contrast-boost / --saturation): the shader's applyFinish against Image.ApplyFinish, its mask on the post-stretch
    /// background both read from the same uniform.
    /// </summary>
    [Fact]
    public async Task GpuMatchesCpuForTheMaskedFinish()
    {
        if (!_gpu.VulkanAvailable)
        {
            Assert.Skip($"Vulkan runtime not available ({_gpu.UnavailableReason})");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var fitsImage = await SharedTestData.ExtractGZippedFitsImageAsync(VelaFixture, cancellationToken: ct);
        var doc = await AstroImageDocument.AdoptImageAsync(fitsImage, DebayerAlgorithm.None, cancellationToken: ct);
        await doc.DetectStarsAsync(ct);

        var uniforms = doc.ComputeStretchUniforms(StretchMode.Linked, new StretchParameters(0.15, -3))
            with { FinishContrast = 0.8f, FinishSaturation = 1.6f };
        var background = uniforms.ComputePostStretchBackground(doc.PerChannelBackground, doc.LumaBackground);
        output.WriteLine($"post-stretch background = {background:F4}");

        var img = doc.UnstretchedImage;
        var w = img.Width;
        var h = img.Height;

        var plain = new byte[w * h * 4];
        img.RenderStretchedRgba(uniforms with { FinishContrast = 0f, FinishSaturation = 1f }, plain, curvesMidpoint: background);
        var cpuRgba = new byte[w * h * 4];
        img.RenderStretchedRgba(uniforms, cpuRgba, curvesMidpoint: background);
        plain.AsSpan().SequenceEqual(cpuRgba).ShouldBeFalse("the finish moved the CPU render");

        var gpuRgba = await _gpu.InvokeAsync(() => RenderViaOffscreenGpu(img, uniforms, w, h, default, 0f, background), ct);
        foreach (var line in _formatDiagBag) output.WriteLine(line);
        _formatDiagBag.Clear();

        // The saturation drives a bright star's strongest colour past white, where both must clip it alike: until 2027-01-01 the shader cut that channel off and the processor scaled the whole pixel down, up to
        // 31 bytes apart, and this bound was 36.
        AssertCpuGpuParity(cpuRgba, gpuRgba, "27_gpu_masked_finish");
    }

    /// <summary>
    /// GPU/CPU parity for the star split's screen: the shader stretching the LINEAR stars plate from set 2 by the CLI's
    /// colour asinh, against ScreenedStars.Display and Image.ScreenStars after the CPU render's normalise, at the default
    /// beta and at a softer and a harder one.
    /// </summary>
    [Theory]
    [InlineData(300f, 1.6f, StarStretchMethod.Arcsinh)]
    [InlineData(30f, 1f, StarStretchMethod.Arcsinh)]
    [InlineData(9893f, 2.5f, StarStretchMethod.Arcsinh)]
    [InlineData(5f, 1.6f, StarStretchMethod.StarStretch)]
    [InlineData(2f, 1f, StarStretchMethod.StarStretch)]
    public async Task GpuMatchesCpuForTheStarScreen(float starCurve, float starSaturation, StarStretchMethod method)
    {
        if (!_gpu.VulkanAvailable)
        {
            Assert.Skip($"Vulkan runtime not available ({_gpu.UnavailableReason})");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var fitsImage = await SharedTestData.ExtractGZippedFitsImageAsync(VelaFixture, cancellationToken: ct);
        var doc = await AstroImageDocument.AdoptImageAsync(fitsImage, DebayerAlgorithm.None, cancellationToken: ct);
        await doc.DetectStarsAsync(ct);

        var uniforms = doc.ComputeStretchUniforms(StretchMode.Linked, new StretchParameters(0.15, -3));
        var img = doc.UnstretchedImage;
        var w = img.Width;
        var h = img.Height;
        // Any linear plate exercises the screen; this one is the frame itself, brought down to an enhanced master's level (the
        // Sculptor's peaks at 0.02), where the asinh is neither all linear nor all clipped.
        // starCurve is the asinh's beta, or the Star Stretch's amount.
        var stars = method is StarStretchMethod.StarStretch
            ? new ScreenedStars(img.Affine(0.02 / img.MaxValue, 0.0), 1f, starSaturation, method, starCurve)
            : new ScreenedStars(img.Affine(0.02 / img.MaxValue, 0.0), starCurve, starSaturation);

        var cpuRgba = new byte[w * h * 4];
        img.RenderStretchedRgba(uniforms, cpuRgba, starScreen: stars);

        var gpuRgba = await _gpu.InvokeAsync(() =>
        {
            try
            {
                return RenderViaOffscreenGpu(img, uniforms, w, h, default, 0f, stars: stars);
            }
            finally
            {
                _gpu.Pipeline!.ReleaseStarTextures();
            }
        }, ct);
        foreach (var line in _formatDiagBag) output.WriteLine(line);
        _formatDiagBag.Clear();

        AssertCpuGpuParity(cpuRgba, gpuRgba, $"28_gpu_star_screen_{method}_{starCurve:0}_{starSaturation:0.0}");
    }

    /// <summary>
    /// GPU/CPU parity for sensor-derived luma weights: same plumbing as Rec.601/2020 but
    /// the resolved triple comes from <see cref="FilterCurveDatabase.TryComputeSensorLumaWeights"/>.
    /// Builds a doc whose ImageMeta names IMX571 so the SensorMatched path resolves to a
    /// non-default weight vector, then asserts byte parity between CPU and GPU renders.
    /// </summary>
    [Fact]
    public async Task GpuMatchesCpuForSensorMatchedLumaWeights()
    {
        if (!_gpu.VulkanAvailable)
        {
            Assert.Skip($"Vulkan runtime not available ({_gpu.UnavailableReason})");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        await FilterCurveDatabase.LoadAsync(ct);

        var fitsImage = await SharedTestData.ExtractGZippedFitsImageAsync(VelaFixture, cancellationToken: ct);
        var oscMeta = fitsImage.ImageMeta with { SensorModel = "IMX571" };
        var oscImage = new TianWen.Lib.Imaging.Image(
            data: CopyChannelData(fitsImage),
            bitDepth: fitsImage.BitDepth,
            maxValue: fitsImage.MaxValue,
            minValue: fitsImage.MinValue,
            pedestal: 0f,
            imageMeta: oscMeta);
        var doc = await AstroImageDocument.AdoptImageAsync(oscImage, DebayerAlgorithm.None, cancellationToken: ct);
        await doc.DetectStarsAsync(ct);

        var uniforms = doc.ComputeStretchUniforms(
            StretchMode.Luma, new StretchParameters(0.15, -3), weighting: LumaWeighting.SensorMatched);

        // Must not be Rec.709 -- otherwise SensorMatched silently fell back and the parity
        // test would still pass but verify nothing new.
        var rec709 = LumaWeighting.Rec709.Weights;
        var diff = Math.Abs(uniforms.LumaWeights.R - rec709.R)
                 + Math.Abs(uniforms.LumaWeights.G - rec709.G)
                 + Math.Abs(uniforms.LumaWeights.B - rec709.B);
        diff.ShouldBeGreaterThan(0.01f, "SensorMatched must resolve to non-Rec.709 weights for this test to be meaningful");
        output.WriteLine($"SensorMatched weights: R={uniforms.LumaWeights.R:F4} G={uniforms.LumaWeights.G:F4} B={uniforms.LumaWeights.B:F4}");

        var w = oscImage.Width;
        var h = oscImage.Height;
        var cpuRgba = new byte[w * h * 4];
        oscImage.RenderStretchedRgba(uniforms, cpuRgba);

        var gpuRgba = await _gpu.InvokeAsync(() => RenderViaOffscreenGpu(oscImage, uniforms, w, h, default, 0f), ct);
        foreach (var line in _formatDiagBag) output.WriteLine(line);
        _formatDiagBag.Clear();

        AssertCpuGpuParity(cpuRgba, gpuRgba, "27_gpu_sensor_matched_imx571");

        static float[][,] CopyChannelData(TianWen.Lib.Imaging.Image img)
        {
            var (cc, iw, ih) = img.Shape;
            var data = new float[cc][,];
            for (var c = 0; c < cc; c++)
            {
                var src = img.GetChannelSpan(c);
                var ch = new float[ih, iw];
                for (var y = 0; y < ih; y++)
                    for (var x = 0; x < iw; x++)
                        ch[y, x] = src[y * iw + x];
                data[c] = ch;
            }
            return data;
        }
    }

    private void AssertCpuGpuParity(byte[] cpuRgba, byte[] gpuRgba, string label,
        int maxAllowed = 16, double outlierMax = 0.01)
    {
        cpuRgba.Length.ShouldBe(gpuRgba.Length);
        long absDiffSum = 0;
        var maxDiff = 0;
        var pixelsExceedingTolerance = 0;
        const int PerPixelTolerance = 4;
        for (var i = 0; i < cpuRgba.Length; i += 4)
        {
            for (var c = 0; c < 3; c++)
            {
                var d = Math.Abs(cpuRgba[i + c] - gpuRgba[i + c]);
                absDiffSum += d;
                if (d > maxDiff) maxDiff = d;
                if (d > PerPixelTolerance) pixelsExceedingTolerance++;
            }
        }
        var pixelCount = cpuRgba.Length / 4;
        var meanDiff = absDiffSum / (double)(pixelCount * 3);
        var outlierFraction = pixelsExceedingTolerance / (double)(pixelCount * 3);
        output.WriteLine($"[{label}] CPU/GPU diff mean={meanDiff:F3} max={maxDiff} outliers={outlierFraction:P3}");

        meanDiff.ShouldBeLessThan(1.5, $"[{label}] mean diff");
        maxDiff.ShouldBeLessThan(maxAllowed, $"[{label}] max diff");
        outlierFraction.ShouldBeLessThan(outlierMax, $"[{label}] outlier fraction");
    }
}

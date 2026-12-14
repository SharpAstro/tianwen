using System;
using System.Threading;
using System.Threading.Tasks;
using Meziantou.Extensions.Logging.Xunit.v3;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using TianWen.AI.Imaging;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Tests for the <see cref="SharpenPipeline"/> orchestrator. The
/// step-validation rules + per-step pass-through behaviour are exercised
/// against trivial fake enhancers (no model files needed). One end-to-end
/// test drives the real ONNX enhancers; it gates on model availability and
/// skips silently otherwise.
/// </summary>
[Collection("Imaging")]
public class SharpenPipelineTests(ITestOutputHelper output)
{
    // --- Fake enhancers for validation + pass-through behaviour --------

    /// <summary>
    /// Keeps a fraction of each pixel, per channel, as its "fake starless" plate: the canonical Source - Starless split then
    /// leaves the rest as the stars. Proportional, as a real remover's plate is to what it is handed: the enhance's split
    /// is the guarded one (<c>NarrowbandCombination.SplitStarsAsync</c>), which hands the remover its frame divided by the
    /// peak and multiplies the plate back, so a remover that took off a constant would take off a different amount on
    /// every frame.
    /// </summary>
    private sealed class ProportionalStarRemover(params float[] keep) : IStarRemover
    {
        public string Name => "Test/ProportionalStarRemover";
        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
        {
            var (channels, w, h) = input.Shape;
            var data = new float[channels][,];
            for (var c = 0; c < channels; c++)
            {
                var plane = new float[h, w];
                var src = input.GetChannelSpan(c);
                var fraction = keep[Math.Min(c, keep.Length - 1)];
                for (var y = 0; y < h; y++)
                {
                    for (var x = 0; x < w; x++)
                    {
                        plane[y, x] = src[y * w + x] * fraction;
                    }
                }
                data[c] = plane;
            }
            return Task.FromResult(new Image(data, BitDepth.Float32, 1.0f, 0f, 0f, input.ImageMeta));
        }
    }

    /// <summary>Identity enhancer (returns input unchanged). Stand-in for any role.</summary>
    private sealed class IdentityEnhancer(string name) : IStarRemover, IStellarSharpener, INonStellarDeconvolver, IDenoiseEnhancer, IGradientCorrector
    {
        public string Name => name;
        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
            => Task.FromResult(input);
    }

    /// <summary>Multiplies every pixel by a scalar. Stand-in for an enhancer that
    /// actually changes its input so the blend math is observable in tests.</summary>
    private sealed class ScaleEnhancer(float scale) : IStarRemover, IStellarSharpener, INonStellarDeconvolver, IDenoiseEnhancer, IGradientCorrector
    {
        public string Name => $"Test/Scale({scale})";
        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
        {
            var (channels, w, h) = input.Shape;
            var data = new float[channels][,];
            for (var c = 0; c < channels; c++)
            {
                var plane = new float[h, w];
                var src = input.GetChannelSpan(c);
                for (var y = 0; y < h; y++)
                    for (var x = 0; x < w; x++)
                        plane[y, x] = src[y * w + x] * scale;
                data[c] = plane;
            }
            return Task.FromResult(new Image(data, BitDepth.Float32, 1.0f, 0f, 0f, input.ImageMeta));
        }
    }

    private static Image SyntheticRgb(int w, int h, float fill)
    {
        var r = new float[h, w];
        var g = new float[h, w];
        var b = new float[h, w];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                r[y, x] = fill;
                g[y, x] = fill;
                b[y, x] = fill;
            }
        return new Image([r, g, b], BitDepth.Float32, 1.0f, 0f, 0f,
            new ImageMeta { SensorType = SensorType.Color });
    }

    /// <summary>Synchronous <see cref="IProgress{T}"/> collector. The pipeline reports on the
    /// awaiting thread and the fakes complete synchronously, so a plain list captures every tick
    /// in order with no async-dispatch reordering (unlike <see cref="Progress{T}"/>).</summary>
    private sealed class CollectingProgress<T> : IProgress<T>
    {
        public System.Collections.Generic.List<T> Items { get; } = [];
        public void Report(T value) => Items.Add(value);
    }

    /// <summary>Star remover that reports two sub-step ticks (0.5 then 1.0) through the options
    /// overload, standing in for an RC-Astro NDJSON percent stream.</summary>
    private sealed class ProgressingStarRemover : IStarRemover
    {
        public string Name => "Test/ProgressingStarRemover";
        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
            => Task.FromResult(input);
        public Task<Image> EnhanceAsync(Image input, EnhanceOptions options, IProgress<float>? progress = null, CancellationToken cancellationToken = default)
        {
            progress?.Report(0.5f);
            progress?.Report(1.0f);
            return Task.FromResult(input);
        }
    }

    // --- Progress reporting (Phase 3b) ---------------------------------

    [Fact]
    public async Task ProcessAsync_ReportsOneBoundaryTickPerStep()
    {
        // ProportionalStarRemover (not identity) for the star remover so `starless` is a fresh
        // plate -- mirrors ProcessAsync_CanonicalWithIdentityEnhancers, which releases the
        // identity gradientCorrected (== source) safely because starless is distinct.
        var pipeline = new SharpenPipeline(
            starRemover: new ProportionalStarRemover(0.6f),
            gradientCorrector: new IdentityEnhancer("identity"));
        var src = SyntheticRgb(8, 8, 0.5f);
        var progress = new CollectingProgress<EnhanceProgress>();

        await pipeline.ProcessAsync(
            new SharpenRequest(src, [new GradientCorrectionStep(), new RemoveStarsStep(), new RecombineStep()]),
            EnhanceOptions.Default, progress, TestContext.Current.CancellationToken);

        // Neither fake emits sub-step ticks, so exactly one boundary tick (StepPercent 0) per step.
        progress.Items.Count.ShouldBe(3);
        progress.Items[0].StepName.ShouldBe("gradient-correction");
        progress.Items[1].StepName.ShouldBe("remove-stars");
        progress.Items[2].StepName.ShouldBe("recombine");
        for (var i = 0; i < progress.Items.Count; i++)
        {
            progress.Items[i].StepIndex.ShouldBe(i);
            progress.Items[i].StepCount.ShouldBe(3);
            progress.Items[i].StepPercent.ShouldBe(0f);
        }
    }

    [Fact]
    public async Task ProcessAsync_ForwardsEnhancerSubStepTicks()
    {
        var pipeline = new SharpenPipeline(starRemover: new ProgressingStarRemover());
        var src = SyntheticRgb(8, 8, 0.5f);
        var progress = new CollectingProgress<EnhanceProgress>();

        await pipeline.ProcessAsync(
            new SharpenRequest(src, [new RemoveStarsStep()]),
            EnhanceOptions.Default, progress, TestContext.Current.CancellationToken);

        // Boundary tick (0) then the enhancer's two forwarded sub-step ticks (0.5, 1.0), all
        // stamped under the single remove-stars step identity.
        progress.Items.Count.ShouldBe(3);
        foreach (var p in progress.Items)
        {
            p.StepName.ShouldBe("remove-stars");
            p.StepIndex.ShouldBe(0);
            p.StepCount.ShouldBe(1);
        }
        progress.Items[0].StepPercent.ShouldBe(0f);
        progress.Items[1].StepPercent.ShouldBe(0.5f);
        progress.Items[2].StepPercent.ShouldBe(1.0f);
    }

    // --- Request validation: topology --------------------------------

    [Fact]
    public async Task ProcessAsync_RejectsEmptyStepList()
    {
        var pipeline = new SharpenPipeline(starRemover: new IdentityEnhancer("star"));
        var src = SyntheticRgb(8, 8, 0.5f);

        var ex = await Should.ThrowAsync<ArgumentException>(async () =>
            await pipeline.ProcessAsync(new SharpenRequest(src, []), TestContext.Current.CancellationToken));
        ex.Message.ShouldContain("at least one step");
    }

    [Fact]
    public async Task ProcessAsync_RejectsSharpenStarsWithoutRemoveStars()
    {
        var pipeline = new SharpenPipeline(
            starRemover: new IdentityEnhancer("star"),
            stellarSharpener: new IdentityEnhancer("stellar"));
        var src = SyntheticRgb(8, 8, 0.5f);

        var ex = await Should.ThrowAsync<ArgumentException>(async () =>
            await pipeline.ProcessAsync(new SharpenRequest(src, [new SharpenStarsStep()]), TestContext.Current.CancellationToken));
        ex.Message.ShouldContain("SharpenStarsStep requires");
    }

    [Fact]
    public async Task ProcessAsync_RejectsDeconvolveWithoutRemoveStars()
    {
        var pipeline = new SharpenPipeline(
            starRemover: new IdentityEnhancer("star"),
            nonStellarDeconvolver: new IdentityEnhancer("deconv"));
        var src = SyntheticRgb(8, 8, 0.5f);

        var ex = await Should.ThrowAsync<ArgumentException>(async () =>
            await pipeline.ProcessAsync(new SharpenRequest(src, [new DeconvolveStarlessStep()]), TestContext.Current.CancellationToken));
        ex.Message.ShouldContain("DeconvolveStarlessStep requires");
    }

    [Fact]
    public async Task ProcessAsync_RejectsDenoiseWithoutRemoveStars()
    {
        var pipeline = new SharpenPipeline(
            starRemover: new IdentityEnhancer("star"),
            denoiser: new IdentityEnhancer("denoise"));
        var src = SyntheticRgb(8, 8, 0.5f);

        var ex = await Should.ThrowAsync<ArgumentException>(async () =>
            await pipeline.ProcessAsync(new SharpenRequest(src, [new DenoiseStarlessStep()]), TestContext.Current.CancellationToken));
        ex.Message.ShouldContain("DenoiseStarlessStep requires");
    }

    [Fact]
    public async Task ProcessAsync_RejectsRecombineWithoutRemoveStars()
    {
        var pipeline = new SharpenPipeline(starRemover: new IdentityEnhancer("star"));
        var src = SyntheticRgb(8, 8, 0.5f);

        var ex = await Should.ThrowAsync<ArgumentException>(async () =>
            await pipeline.ProcessAsync(new SharpenRequest(src, [new RecombineStep()]), TestContext.Current.CancellationToken));
        ex.Message.ShouldContain("RecombineStep requires");
    }

    [Fact]
    public async Task ProcessAsync_RejectsRecombineNotAtEnd()
    {
        var pipeline = new SharpenPipeline(
            starRemover: new IdentityEnhancer("star"),
            denoiser: new IdentityEnhancer("denoise"));
        var src = SyntheticRgb(8, 8, 0.5f);

        // RecombineStep may now be followed by MtfStretchFinalStep or
        // GhsStretchFinalStep (the post-recombine stretch pair) but
        // nothing else; a DenoiseStarlessStep here should still be rejected.
        var ex = await Should.ThrowAsync<ArgumentException>(async () =>
            await pipeline.ProcessAsync(new SharpenRequest(src,
            [
                new RemoveStarsStep(),
                new RecombineStep(),
                new DenoiseStarlessStep(),
            ]), TestContext.Current.CancellationToken));
        ex.Message.ShouldContain("only MtfStretchFinalStep, GhsStretchFinalStep or AsinhStretchFinalStep may follow RecombineStep");
    }

    [Fact]
    public async Task ProcessAsync_RejectsDuplicateStepType()
    {
        var pipeline = new SharpenPipeline(
            starRemover: new IdentityEnhancer("star"),
            denoiser: new IdentityEnhancer("denoise"));
        var src = SyntheticRgb(8, 8, 0.5f);

        var ex = await Should.ThrowAsync<ArgumentException>(async () =>
            await pipeline.ProcessAsync(new SharpenRequest(src,
            [
                new RemoveStarsStep(),
                new DenoiseStarlessStep(),
                new DenoiseStarlessStep(),
            ]), TestContext.Current.CancellationToken));
        ex.Message.ShouldContain("duplicate step");
    }

    [Fact]
    public async Task ProcessAsync_FailsClearlyWhenEnhancerNotRegistered()
    {
        // Pipeline with no enhancers; a hand-built RemoveStarsStep throws first, naming what serves
        // the role (RC-Astro, AddRcAstroAi) and the whole-frame program to run without one.
        var pipeline = new SharpenPipeline();
        var src = SyntheticRgb(8, 8, 0.5f);

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await pipeline.ProcessAsync(new SharpenRequest(src, [new RemoveStarsStep()]), TestContext.Current.CancellationToken));
        ex.Message.ShouldContain("AddRcAstroAi");
        ex.Message.ShouldContain("CanonicalProgram");
    }

    [Fact]
    public async Task ProcessAsync_FailsClearlyWhenDenoiserNotRegistered()
    {
        // Star remover present, denoiser missing; the denoise step throws.
        var pipeline = new SharpenPipeline(starRemover: new IdentityEnhancer("star"));
        var src = SyntheticRgb(8, 8, 0.5f);

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await pipeline.ProcessAsync(new SharpenRequest(src,
            [
                new RemoveStarsStep(),
                new DenoiseStarlessStep(),
            ]), TestContext.Current.CancellationToken));
        ex.Message.ShouldContain("IDenoiseEnhancer");
    }

    // --- Per-step results + recombine math -----------------------------

    [Fact]
    public async Task ProcessAsync_StarRemovalOnly_PopulatesStarlessAndStarsOnly()
    {
        var pipeline = new SharpenPipeline(starRemover: new ProportionalStarRemover(0.6f));
        var src = SyntheticRgb(8, 8, 0.5f);

        var result = await pipeline.ProcessAsync(
            new SharpenRequest(src, [new RemoveStarsStep()]),
            TestContext.Current.CancellationToken);

        result.Starless.ShouldNotBeNull();
        result.StarsOnly.ShouldNotBeNull();
        result.SharpenedStars.ShouldBeNull();
        result.DeconvolvedStarless.ShouldBeNull();
        result.DenoisedStarless.ShouldBeNull();
        result.Final.ShouldBeNull();

        // Starless = 0.6 * Source = 0.3 everywhere.
        // StarsOnly = max(Source - Starless, 0) = max(0.5 - 0.3, 0) = 0.2.
        result.Starless[0, 0, 0].ShouldBe(0.3f, 1e-5f);
        result.StarsOnly[0, 0, 0].ShouldBe(0.2f, 1e-5f);
    }

    [Fact]
    public async Task ProcessAsync_CanonicalWithIdentityEnhancers_RoundTripsToSource()
    {
        // With identity enhancers everywhere, the full canonical workflow
        // produces Final = StarsOnly + Starless = Source (modulo clamping).
        var identity = new IdentityEnhancer("identity");
        var pipeline = new SharpenPipeline(
            starRemover: new ProportionalStarRemover(0.6f),
            stellarSharpener: identity,
            nonStellarDeconvolver: identity,
            denoiser: identity,
            gradientCorrector: identity);
        var src = SyntheticRgb(8, 8, 0.5f);

        var result = await pipeline.ProcessAsync(SharpenRequest.Canonical(src), TestContext.Current.CancellationToken);

        result.Final.ShouldNotBeNull();
        result.SharpenedStars.ShouldNotBeNull();
        result.DeconvolvedStarless.ShouldNotBeNull();
        result.DenoisedStarless.ShouldNotBeNull();

        // Final = identity(StarsOnly) + identity(identity(Starless)) = 0.2 + 0.3 = 0.5.
        result.Final[0, 0, 0].ShouldBe(0.5f, 1e-5f);
    }

    [Fact]
    public async Task ProcessAsync_KeepIntermediatesNone_OnlyFinalReturned()
    {
        // KeepIntermediates=None trims peak memory by releasing each plate
        // as soon as downstream consumes it. Contract: SharpenResult.Final
        // is the only non-null Image slot; every other plate is null (and
        // the underlying buffers released).
        var identity = new IdentityEnhancer("identity");
        var pipeline = new SharpenPipeline(
            starRemover: new ProportionalStarRemover(0.6f),
            stellarSharpener: identity,
            nonStellarDeconvolver: identity,
            denoiser: identity,
            gradientCorrector: identity);
        var src = SyntheticRgb(8, 8, 0.5f);

        var request = SharpenRequest.Canonical(src) with { KeepIntermediates = SharpenIntermediates.None };
        var result = await pipeline.ProcessAsync(request, TestContext.Current.CancellationToken);

        // Final must survive -- the whole point of the run.
        result.Final.ShouldNotBeNull();
        result.Final[0, 0, 0].ShouldBe(0.5f, 1e-5f);

        // All intermediate slots null -- released mid-pipeline + at recombine.
        result.GradientCorrected.ShouldBeNull();
        result.Starless.ShouldBeNull();
        result.StarsOnly.ShouldBeNull();
        result.SharpenedStars.ShouldBeNull();
        result.DeconvolvedStarless.ShouldBeNull();
        result.DenoisedStarless.ShouldBeNull();

        // Noise telemetry survives -- ImmutableArray<float> is value-type-tiny.
        result.InputNoise.IsDefaultOrEmpty.ShouldBeFalse();
        result.FinalNoise.IsDefaultOrEmpty.ShouldBeFalse();
    }

    [Fact]
    public async Task ProcessAsync_KeepIntermediatesStarsAndStarlessLineage_DropsGradientOnly()
    {
        // The CLI --dual-stretch preset: needs the stars and starless
        // lineages for per-plate TIFF export, doesn't need the gradient-
        // corrected plate. Verify the flag keeps the lineages but drops
        // gradientCorrected.
        var identity = new IdentityEnhancer("identity");
        var pipeline = new SharpenPipeline(
            starRemover: new ProportionalStarRemover(0.6f),
            stellarSharpener: identity,
            nonStellarDeconvolver: identity,
            denoiser: identity,
            gradientCorrector: identity);
        var src = SyntheticRgb(8, 8, 0.5f);

        var request = SharpenRequest.Canonical(src) with { KeepIntermediates = SharpenIntermediates.StarsAndStarlessLineage };
        var result = await pipeline.ProcessAsync(request, TestContext.Current.CancellationToken);

        result.Final.ShouldNotBeNull();
        result.GradientCorrected.ShouldBeNull();  // dropped by the preset
        result.Starless.ShouldNotBeNull();
        result.StarsOnly.ShouldNotBeNull();
        result.SharpenedStars.ShouldNotBeNull();
        result.DeconvolvedStarless.ShouldNotBeNull();
        result.DenoisedStarless.ShouldNotBeNull();
    }

    [Fact]
    public async Task ProcessAsync_RecombineWithSharpenedStarsOnly_FallsBackToStarlessForBackground()
    {
        // No deconv/denoise -> recombine uses raw Starless as the bg.
        var pipeline = new SharpenPipeline(
            starRemover: new ProportionalStarRemover(0.6f),
            stellarSharpener: new IdentityEnhancer("stellar"));
        var src = SyntheticRgb(8, 8, 0.5f);

        var result = await pipeline.ProcessAsync(new SharpenRequest(src,
        [
            new RemoveStarsStep(),
            new SharpenStarsStep(),
            new RecombineStep(),
        ]),
            TestContext.Current.CancellationToken);

        result.Final.ShouldNotBeNull();
        result.DeconvolvedStarless.ShouldBeNull();
        result.DenoisedStarless.ShouldBeNull();
        // Final = SharpenedStars (0.2) + Starless (0.3) = 0.5.
        result.Final[0, 0, 0].ShouldBe(0.5f, 1e-5f);
    }

    [Fact]
    public async Task ProcessAsync_RecombineWithDeconvOnly_FallsBackToStarsOnlyForForeground()
    {
        var pipeline = new SharpenPipeline(
            starRemover: new ProportionalStarRemover(0.6f),
            nonStellarDeconvolver: new IdentityEnhancer("deconv"));
        var src = SyntheticRgb(8, 8, 0.5f);

        var result = await pipeline.ProcessAsync(new SharpenRequest(src,
        [
            new RemoveStarsStep(),
            new DeconvolveStarlessStep(),
            new RecombineStep(),
        ]),
            TestContext.Current.CancellationToken);

        result.Final.ShouldNotBeNull();
        result.SharpenedStars.ShouldBeNull();
        // Final = StarsOnly (0.2) + DeconvolvedStarless (0.3) = 0.5.
        result.Final[0, 0, 0].ShouldBe(0.5f, 1e-5f);
    }

    [Fact]
    public async Task ProcessAsync_RecombineWithDenoiseOnly_FallsBackToStarsOnlyForForeground()
    {
        // Denoise runs on the raw starless when no deconv preceded.
        var pipeline = new SharpenPipeline(
            starRemover: new ProportionalStarRemover(0.6f),
            denoiser: new IdentityEnhancer("denoise"));
        var src = SyntheticRgb(8, 8, 0.5f);

        var result = await pipeline.ProcessAsync(new SharpenRequest(src,
        [
            new RemoveStarsStep(),
            new DenoiseStarlessStep(),
            new RecombineStep(),
        ]),
            TestContext.Current.CancellationToken);

        result.Final.ShouldNotBeNull();
        result.SharpenedStars.ShouldBeNull();
        result.DeconvolvedStarless.ShouldBeNull();
        result.DenoisedStarless.ShouldNotBeNull();
        // Final = StarsOnly (0.2) + DenoisedStarless (= identity(Starless) = 0.3) = 0.5.
        result.Final[0, 0, 0].ShouldBe(0.5f, 1e-5f);
    }

    // --- Order semantics: declared order matters ---------------------

    [Fact]
    public async Task ProcessAsync_DenoiseAfterDeconv_SeesDeconvOutput()
    {
        // Canonical order: Deconv then Denoise on the starless plate.
        // ScaleEnhancer(2x) -> 0.6 starless after deconv.
        // ScaleEnhancer(3x) on that -> 1.8 after denoise.
        // If denoise saw the raw starless (0.3) it'd produce 0.9.
        var pipeline = new SharpenPipeline(
            starRemover: new ProportionalStarRemover(0.6f),
            nonStellarDeconvolver: new ScaleEnhancer(2.0f),
            denoiser: new ScaleEnhancer(3.0f));
        var src = SyntheticRgb(8, 8, 0.5f);

        var result = await pipeline.ProcessAsync(new SharpenRequest(src,
        [
            new RemoveStarsStep(),
            new DeconvolveStarlessStep(),
            new DenoiseStarlessStep(),
        ]),
            TestContext.Current.CancellationToken);

        result.DeconvolvedStarless![0, 0, 0].ShouldBe(0.6f, 1e-5f);
        result.DenoisedStarless![0, 0, 0].ShouldBe(1.8f, 1e-5f);
    }

    [Fact]
    public async Task ProcessAsync_DenoiseBeforeDeconv_SeesRawStarless()
    {
        // Reversed order: Denoise FIRST sees raw starless, then Deconv sees
        // raw starless again (deconv reads starless directly, not denoise
        // output -- denoise's output lives in a separate slot).
        // Starless = 0.3.
        // Denoise (x3) -> 0.9, stored in DenoisedStarless.
        // Deconv (x2) on raw Starless (0.3) -> 0.6, stored in DeconvolvedStarless.
        var pipeline = new SharpenPipeline(
            starRemover: new ProportionalStarRemover(0.6f),
            nonStellarDeconvolver: new ScaleEnhancer(2.0f),
            denoiser: new ScaleEnhancer(3.0f));
        var src = SyntheticRgb(8, 8, 0.5f);

        var result = await pipeline.ProcessAsync(new SharpenRequest(src,
        [
            new RemoveStarsStep(),
            new DenoiseStarlessStep(),
            new DeconvolveStarlessStep(),
        ]),
            TestContext.Current.CancellationToken);

        result.DenoisedStarless![0, 0, 0].ShouldBe(0.9f, 1e-5f);
        result.DeconvolvedStarless![0, 0, 0].ShouldBe(0.6f, 1e-5f);
    }

    // --- Blend amounts ------------------------------------------------

    [Fact]
    public async Task ProcessAsync_StellarBlend_BlendsAiOutputBackTowardStarsOnly()
    {
        // StarsOnly = 0.2. ScaleEnhancer(2x) -> 0.4.
        // Blend=0.5 -> lerp(0.2, 0.4, 0.5) = 0.3.
        // Blend=0 -> input unchanged at 0.2.
        var pipeline = new SharpenPipeline(
            starRemover: new ProportionalStarRemover(0.6f),
            stellarSharpener: new ScaleEnhancer(2.0f));
        var src = SyntheticRgb(8, 8, 0.5f);

        var halfResult = await pipeline.ProcessAsync(new SharpenRequest(src,
        [
            new RemoveStarsStep(),
            new SharpenStarsStep(Blend: 0.5f),
        ]),
            TestContext.Current.CancellationToken);
        halfResult.SharpenedStars![0, 0, 0].ShouldBe(0.3f, 1e-5f);

        var zeroResult = await pipeline.ProcessAsync(new SharpenRequest(src,
        [
            new RemoveStarsStep(),
            new SharpenStarsStep(Blend: 0.0f),
        ]),
            TestContext.Current.CancellationToken);
        zeroResult.SharpenedStars![0, 0, 0].ShouldBe(0.2f, 1e-5f);
    }

    [Fact]
    public async Task ProcessAsync_DenoiseBlend_BlendsAiOutputBackTowardInput()
    {
        // Starless=0.3. ScaleEnhancer(2x) -> 0.6.
        // Blend=0.5 -> lerp(0.3, 0.6, 0.5) = 0.45.
        var pipeline = new SharpenPipeline(
            starRemover: new ProportionalStarRemover(0.6f),
            denoiser: new ScaleEnhancer(2.0f));
        var src = SyntheticRgb(8, 8, 0.5f);

        var halfResult = await pipeline.ProcessAsync(new SharpenRequest(src,
        [
            new RemoveStarsStep(),
            new DenoiseStarlessStep(Blend: 0.5f),
        ]),
            TestContext.Current.CancellationToken);
        halfResult.DenoisedStarless![0, 0, 0].ShouldBe(0.45f, 1e-5f);

        var zeroResult = await pipeline.ProcessAsync(new SharpenRequest(src,
        [
            new RemoveStarsStep(),
            new DenoiseStarlessStep(Blend: 0.0f),
        ]),
            TestContext.Current.CancellationToken);
        zeroResult.DenoisedStarless![0, 0, 0].ShouldBe(0.3f, 1e-5f);
    }

    // --- Screen mode -------------------------------------------------

    [Fact]
    public async Task ProcessAsync_ScreenMode_UnscreenSplitRoundTripsThroughScreenRecombine()
    {
        // With identity enhancers, screen-mode split + screen-mode recombine
        // produces Final = Source.
        var pipeline = new SharpenPipeline(
            starRemover: new ProportionalStarRemover(0.6f),
            stellarSharpener: new IdentityEnhancer("stellar"),
            nonStellarDeconvolver: new IdentityEnhancer("deconv"));
        var src = SyntheticRgb(8, 8, 0.5f);

        var result = await pipeline.ProcessAsync(new SharpenRequest(src,
        [
            new RemoveStarsStep(SplitMode: RecombineMode.Screen),
            new SharpenStarsStep(),
            new DeconvolveStarlessStep(),
            new RecombineStep(Mode: RecombineMode.Screen),
        ]),
            TestContext.Current.CancellationToken);

        result.Final.ShouldNotBeNull();
        // Starless = 0.3, StarsOnly = 1 - 0.5/0.7 ≈ 0.2857.
        // Identities pass through; Final = 1 - (1 - 0.3) * (1 - 0.2857) ≈ 0.5.
        result.Final[0, 0, 0].ShouldBe(0.5f, 1e-4f);
    }

    [Fact]
    public async Task ProcessAsync_ScreenMode_UnscreenSplitProducesExpectedStarsValue()
    {
        var pipeline = new SharpenPipeline(starRemover: new ProportionalStarRemover(0.6f));
        var src = SyntheticRgb(8, 8, 0.5f);

        var result = await pipeline.ProcessAsync(new SharpenRequest(src,
        [
            new RemoveStarsStep(SplitMode: RecombineMode.Screen),
        ]),
            TestContext.Current.CancellationToken);

        result.Starless.ShouldNotBeNull();
        result.StarsOnly.ShouldNotBeNull();
        // Unscreen: StarsOnly = 1 - (1 - 0.5) / (1 - 0.3) = 1 - 5/7 ≈ 0.2857.
        result.Starless[0, 0, 0].ShouldBe(0.3f, 1e-5f);
        result.StarsOnly[0, 0, 0].ShouldBe(1f - 5f / 7f, 1e-4f);
    }

    // --- SCNR-on-stars ----------------------------------------------

    [Fact]
    public async Task ProcessAsync_ScnrStars_AppliesToStarsPlateNotStarless()
    {
        // Source = (0.5, 0.8, 0.5). ProportionalStarRemover(0.6, 0.375, 0.6) ->
        //   Starless = (0.3, 0.3, 0.3), StarsOnly = (0.2, 0.5, 0.2).
        // SCNR Average + amount=1 on stars: m = (0.2+0.2)/2 = 0.2,
        //   excess = 0.5-0.2 = 0.3, Gnew = 0.5 - 0.3 = 0.2 -- neutralised.
        // Starless untouched -> (0.3, 0.3, 0.3). Recombined -> (0.5, 0.5, 0.5).
        // The source is BALANCED (its white balance is in its pixels), which is the only colour SCNR may act on.
        var src = GreenStars(balanced: true);

        var pipeline = new SharpenPipeline(starRemover: new ProportionalStarRemover(0.6f, 0.375f, 0.6f));
        var result = await pipeline.ProcessAsync(new SharpenRequest(src,
        [
            new RemoveStarsStep(),
            new ScnrStarsStep(ScnrMode.Average),
            new RecombineStep(),
        ]),
            TestContext.Current.CancellationToken);

        result.Final.ShouldNotBeNull();
        // Stars plate after SCNR: G pulled from 0.5 down to 0.2.
        result.StarsOnly![1, 0, 0].ShouldBe(0.2f, 1e-5f);
        // Starless untouched.
        result.Starless![1, 0, 0].ShouldBe(0.3f, 1e-5f);
        // Recombined neutral.
        result.Final[0, 0, 0].ShouldBe(0.5f, 1e-5f);
        result.Final[1, 0, 0].ShouldBe(0.5f, 1e-5f);
        result.Final[2, 0, 0].ShouldBe(0.5f, 1e-5f);
    }

    /// <summary>
    /// SCNR on UNBALANCED colour is skipped. A raw OSC star has more green than red or blue because the sensor does,
    /// not because it is green, so taking green down to where a neutral star has it stripped every star and the
    /// balance the render applied afterwards turned them magenta (the dataset gallery's Omega Centauri, a whole
    /// globular cluster).
    /// </summary>
    [Fact]
    public async Task ProcessAsync_ScnrStars_IsSkippedOnUnbalancedColour()
    {
        var pipeline = new SharpenPipeline(starRemover: new ProportionalStarRemover(0.6f, 0.375f, 0.6f));
        var result = await pipeline.ProcessAsync(new SharpenRequest(GreenStars(balanced: false),
        [
            new RemoveStarsStep(),
            new ScnrStarsStep(ScnrMode.Average),
            new RecombineStep(),
        ]),
            TestContext.Current.CancellationToken);

        result.StarsOnly![1, 0, 0].ShouldBe(0.5f, 1e-5f, "the stars keep their green");
        result.Final![1, 0, 0].ShouldBe(0.8f, 1e-5f);
    }

    /// <summary>A host that puts its balance in first (<see cref="WhiteBalanceStep"/>) gets SCNR, on the balanced plate.</summary>
    [Fact]
    public async Task ProcessAsync_ScnrStars_RunsAfterTheProgramsWhiteBalance()
    {
        var pipeline = new SharpenPipeline(starRemover: new ProportionalStarRemover(0.6f, 0.375f, 0.6f));
        var result = await pipeline.ProcessAsync(new SharpenRequest(GreenStars(balanced: false),
        [
            new WhiteBalanceStep(new ColourCalibration(1f, 1f, 1f, ColourCalibrationSource.Spcc)),
            new RemoveStarsStep(),
            new ScnrStarsStep(ScnrMode.Average),
            new RecombineStep(),
        ]),
            TestContext.Current.CancellationToken);

        result.StarsOnly![1, 0, 0].ShouldBe(0.2f, 1e-5f, "SCNR ran on the balanced stars");
    }

    // (0.5, 0.8, 0.5) everywhere; a ProportionalStarRemover(0.6, 0.375, 0.6) leaves a plate of (0.3, 0.3, 0.3) and stars of
    // (0.2, 0.5, 0.2).
    private static Image GreenStars(bool balanced)
    {
        const int w = 4, h = 4;
        var r = new float[h, w];
        var g = new float[h, w];
        var b = new float[h, w];
        for (var y = 0; y < h; y++) for (var x = 0; x < w; x++) { r[y, x] = 0.5f; g[y, x] = 0.8f; b[y, x] = 0.5f; }
        var meta = new ImageMeta
        {
            SensorType = SensorType.Color,
            ColourCalibration = balanced ? new ColourCalibration(1f, 1f, 1f, ColourCalibrationSource.Spcc, Applied: true) : null,
        };
        return new Image([r, g, b], BitDepth.Float32, 1.0f, 0f, 0f, meta);
    }

    // --- DI wiring ---------------------------------------------------

    [Fact]
    public void AddTianWenAi_WiresUpSharpenPipeline()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTianWenAi();

        using var provider = services.BuildServiceProvider();
        var pipeline = provider.GetRequiredService<SharpenPipeline>();
        pipeline.ShouldNotBeNull();
    }

    // --- End-to-end smoke test (gated on the in-house weights) ----------

    /// <summary>
    /// What TianWen ships WITHOUT RC-Astro, end to end: <c>AddTianWenAi()</c> registers TianWen's own
    /// star remover (R22 half's seed 0, after R9c's and R7's of 2026-12-03), so the canonical program for a colour frame is the
    /// split one: gradient correction (GraXpert, else the classical fit), the stars split off by our remover with
    /// its cores protected and its digs filled, the in-house N2N denoise on the starless plate, and the
    /// stars put back. Before R7 shipped it was the whole-frame program. Gated on both models' weights,
    /// which ship in the repo (LFS).
    /// </summary>
    [Fact]
    public async Task ProcessAsync_TheCanonicalProgramWithoutRcAstroSplitsTheStarsOnTheInHouseModels()
    {
        foreach (var weights in new[] { TianWen.AI.Imaging.Onnx.N2nDenoiser.ModelFileName, TianWen.AI.Imaging.Onnx.TianWenStarRemover.ModelFileName })
        {
            if (!new ModelResolver().TryResolve(weights, out _))
            {
                Assert.Skip($"{weights} not found (or an LFS pointer); run 'git lfs pull' to enable this test.");
                return;
            }
        }

        using var factory = LoggerFactory.Create(b => b.AddProvider(new XUnitLoggerProvider(output, appendScope: false)));
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(factory);
        services.AddLogging();
        services.AddTianWenAi();

        using var provider = services.BuildServiceProvider();
        var pipeline = provider.GetRequiredService<SharpenPipeline>();

        // Synthetic but realistic: low-key background + a couple of bright Gaussian blobs (stars). Small, since our remover runs
        // on the CPU on a CI runner: a frame under one tile's interior is four windows of two views (256 x 192 was twelve).
        const int w = 96, h = 72;
        var src = SyntheticRgb(w, h, 0.10f);
        for (var dy = -5; dy <= 5; dy++)
            for (var dx = -5; dx <= 5; dx++)
            {
                var weight = 0.7f * MathF.Exp(-(dx * dx + dy * dy) / 8f);
                AddStarPixel(src, w / 3 + dx, h / 2 + dy, weight);
                AddStarPixel(src, 2 * w / 3 + dx, h / 2 + dy, weight);
            }

        var program = pipeline.CanonicalProgram(src, EnhanceOptions.Default);
        program.SplitStars.ShouldBeTrue("AddTianWenAi registers TianWen's own star remover");
        program.ToSteps().ShouldBe([new GradientCorrectionStep(), new RemoveStarsStep(), new DenoiseStarlessStep(), new RecombineStep()]);

        var result = await pipeline.ProcessAsync(
            new SharpenRequest(src, program.ToSteps(), SharpenIntermediates.None), TestContext.Current.CancellationToken);

        var final = result.Final.ShouldNotBeNull();
        result.Starless.ShouldBeNull();
        var (rc, rw, rh) = final.Shape;
        rc.ShouldBe(3);
        rw.ShouldBe(w);
        rh.ShouldBe(h);
        for (var c = 0; c < 3; c++)
        {
            var span = final.GetChannelSpan(c);
            for (var i = 0; i < span.Length; i++)
            {
                float.IsFinite(span[i]).ShouldBeTrue($"non-finite c={c} idx={i}: {span[i]}");
            }
        }

        final.Release();
    }

    private static void AddStarPixel(Image image, int x, int y, float weight)
    {
        if ((uint)x >= (uint)image.Width || (uint)y >= (uint)image.Height) return;
        for (var c = 0; c < image.ChannelCount; c++)
        {
            var arr = image.GetChannelArray(c);
            arr[y, x] = MathF.Min(1f, arr[y, x] + weight);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging.StarRemoval;

namespace TianWen.Lib.Imaging.Enhancement;

/// <summary>
/// Composes the role-typed enhancers into a sharpen flow described by a sequence
/// of strongly-typed <see cref="SharpenStep"/> records: each step bundles
/// "what to do" with its own parameters (blend amount, mode, etc.).
/// Pipeline execution honours <see cref="SharpenRequest.Steps"/> order
/// strictly -- the request is the program, the pipeline is the interpreter.
/// </summary>
/// <remarks>
/// <para>Lives in <c>TianWen.Lib</c> with zero ONNX dependency -- the
/// orchestrator only talks to the role-typed enhancer interfaces
/// (<see cref="IStarRemover"/>, <see cref="IStellarSharpener"/>,
/// <see cref="INonStellarDeconvolver"/>, <see cref="IDenoiseEnhancer"/>),
/// so consumers can substitute classical fallbacks or alternative model
/// backends without changing the pipeline. All enhancer dependencies are
/// nullable so the pipeline is constructible even when no concrete impls
/// are registered; it throws only when <see cref="ProcessAsync"/> sees a
/// step whose enhancer wasn't supplied.</para>
///
/// <para><b>Frame ownership: a step owns what it produces, and every release here is gated on the
/// predicate that produced it</b> -- <c>Blend &lt; 1f</c> for the four blended steps (a blend always
/// allocates, so that branch IS "did this make a new image?"), and an explicit ownership flag for the
/// stretch accumulator. This file held six of the fourteen <c>ReferenceEquals</c>-before-release
/// guards P1 of <c>docs/plans/frame-lifecycle.md</c> retired, being the volume user; do not
/// reintroduce the idiom. The one identity check left is a control-flow test for an enhancer that
/// DECLINES the plate (an unlicensed deblurrer hands its input straight back), which is a question
/// about the enhancer, not about ownership. See the frame-ownership notes on
/// <see cref="Image"/>.</para>
///
/// <para>Step semantics are documented on the individual records;
/// <see cref="SharpenRequest.Canonical"/> wires up the recommended order
/// for a "sharpen everything" workflow. Validation is topological -- each
/// step's prerequisites must already be satisfied by earlier steps in the
/// array (e.g. <see cref="SharpenStarsStep"/> requires a preceding
/// <see cref="RemoveStarsStep"/> to have produced the stars-only plate).
/// Duplicate step types are rejected in v1 (callers compose differently
/// instead of stacking the same step twice).</para>
/// </remarks>
public sealed class SharpenPipeline(
    IStarRemover? starRemover = null,
    IStellarSharpener? stellarSharpener = null,
    INonStellarDeconvolver? nonStellarDeconvolver = null,
    IDenoiseEnhancer? denoiser = null,
    IGradientCorrector? gradientCorrector = null,
    IImageDeblurrer? deblurrer = null,
    ILogger<SharpenPipeline>? logger = null,
    ICelestialObjectDB? objectDb = null)
{
    /// <summary>
    /// Value stamped into the FITS <c>SWMODIFY</c> header (MaxIm DL's "software that modified the
    /// image" card) of every FITS the enhancement layer writes: the recombined sharpen output, the
    /// per-plate exports, the standalone remove-stars / flatten outputs, and the hosted enhance
    /// endpoint's result.
    ///
    /// <para>Why the card earns its keep: an enhance output INHERITS its source's <c>SWCREATE</c>
    /// (an <c>image sharpen</c> of a N.I.N.A.-authored sub keeps <c>SWCREATE='N.I.N.A. ...'</c>) and
    /// carries no <c>STACK_N</c>, so on a foreign source SWMODIFY is the ONLY TianWen fingerprint
    /// the file has. <b>The scan guard reads it now</b> --
    /// <see cref="Stacking.IntegrationFitsWriter.IsTianWenProduct(string?, string?)"/> takes both
    /// cards and either one disqualifies a file. The <c>TianWen.</c> prefix deliberately matches
    /// that check's across-version prefix test.</para>
    ///
    /// <para>This was deferred once, to "the older-years archive bake", and the deferral cost a
    /// stack run: star-removing a single light left its starless plate in the lights folder and the
    /// next scan ingested 137 frames where there were 135. Building a comet layer removes stars
    /// from every light, so the same folder would have stacked 270 and reported 135.</para>
    /// </summary>
    public const string SoftwareModifier = "TianWen.Imaging.Enhancement";

    /// <summary>
    /// Ready-made extra-headers dictionary for the <see cref="Image.WriteToFitsFile(string,
    /// Astrometry.WCS?)"/> extras overload, carrying only the <c>SWMODIFY</c> card. A fresh
    /// instance per call because FITS.Lib consumes the dictionary during the write.
    /// </summary>
    public static Dictionary<string, (object Value, string Comment)> SwModifyHeader() => new()
    {
        ["SWMODIFY"] = (SoftwareModifier, "Software that modified this image"),
    };

    /// <summary>
    /// Which roles can serve <paramref name="input"/> under <paramref name="options"/>, asked at
    /// ENHANCE time. A deferred RC-Astro role answers by its licence (its probe runs here, on the first
    /// enhance, never at DI build), the in-house denoiser by the channel count and its weights; a role
    /// with no registration is absent, and one that cannot say serves everything it is handed.
    /// </summary>
    /// <remarks>
    /// The channel count asked about is the one the steps will SEE: a 1-channel CFA mosaic is debayered
    /// before any step runs (<see cref="ProcessAsync(SharpenRequest, EnhanceOptions, IProgress{EnhanceProgress}, CancellationToken)"/>),
    /// so it counts as three.
    /// </remarks>
    public EnhanceCapabilities CapabilitiesFor(Image input, EnhanceOptions options)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(options);
        var channels = input.ChannelCount == 1 && input.ImageMeta.SensorType is SensorType.RGGB ? 3 : input.ChannelCount;
        return new EnhanceCapabilities(
            Deblur: IEnhancerAvailability.Serves(deblurrer, channels, options),
            GradientCorrection: IEnhancerAvailability.Serves(gradientCorrector, channels, options),
            StarRemoval: IEnhancerAvailability.Serves(starRemover, channels, options),
            StellarSharpen: IEnhancerAvailability.Serves(stellarSharpener, channels, options),
            Deconvolve: IEnhancerAvailability.Serves(nonStellarDeconvolver, channels, options),
            Denoise: IEnhancerAvailability.Serves(denoiser, channels, options));
    }

    /// <summary>
    /// What each role's preferred backend refused under <paramref name="options"/>, once per refusal
    /// (<see cref="IEnhancerAvailability.Refusal"/>; one product serves two roles). Empty when nothing was
    /// refused. Ask it after <see cref="CapabilitiesFor"/>, which is what asks the backends.
    /// </summary>
    public ImmutableArray<string> RefusalsFor(EnhanceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        IImageEnhancer?[] roles = [deblurrer, gradientCorrector, starRemover, stellarSharpener, nonStellarDeconvolver, denoiser];
        return [.. roles.OfType<IEnhancerAvailability>().Select(role => role.Refusal(options)).OfType<string>().Distinct()];
    }

    /// <summary>
    /// <paramref name="options"/> with the frame's catalogue scene, for a remover that reads catalogue planes: read from
    /// <paramref name="wcs"/> by <see cref="CatalogueScene.ForRemoverAsync"/>, the routine <c>image remove-stars</c> and
    /// <c>image combine</c> read it by (#2722). A caller that set <see cref="EnhanceOptions.Catalogue"/> itself is kept to its
    /// scene, and a remover that reads none is run as it was.
    /// </summary>
    /// <param name="chosen">The remover the step runs, already chosen (<see cref="IStarRemover.ChooseFor"/>).</param>
    private async ValueTask<EnhanceOptions> WithCatalogueAsync(IStarRemover chosen, EnhanceOptions options, WCS? wcs, int width, int height,
        CancellationToken cancellationToken)
    {
        if (options.Catalogue is not null || !chosen.TakesCatalogue)
        {
            return options;
        }

        var scene = await CatalogueScene.ForRemoverAsync(wcs, width, height, objectDb,
            line => logger?.LogInformation("SharpenPipeline: {Line}", line), cancellationToken);
        return options with { Catalogue = scene };
    }

    /// <summary>
    /// The canonical linear program for <paramref name="input"/>, shaped by what can serve it: the ONE
    /// program the viewer, the CLI, the stacking <c>--enhance</c> and the enhance endpoint run. With a
    /// star remover it is the split program (BlurX-first when a deblurrer serves); without one it is
    /// whole-frame (deblur, gradient, denoise). A caller varies blends and switches on the result; it
    /// never chooses the shape.
    /// </summary>
    public LinearEnhanceProgram CanonicalProgram(Image input, EnhanceOptions options)
        => LinearEnhanceProgram.For(CapabilitiesFor(input, options));

    /// <summary>
    /// The enhancer that would serve each role <paramref name="program"/> asks under <paramref name="options"/>, by
    /// name, with "none" where a role has none and "left out" where no step of the program asks it: what an enhance
    /// step's key holds beside its settings (<c>docs/architecture/workbench-operations.md</c>), so a result one set of
    /// enhancers made is never taken for another's. A role whose backend follows from the options is named by the one
    /// they choose (<see cref="IEnhancerAvailability.NameUnder"/>): a step that says the in-house backend is keyed by
    /// the in-house model where RC-Astro is licensed too. A role the program leaves out never runs, so it is not named,
    /// and installing or removing its enhancer moves no key of a step that does not use it (#2475). Whether a role
    /// SERVES a given image is <see cref="CapabilitiesFor"/>'s to say; this only names what would run.
    /// </summary>
    /// <param name="options">The backend, the tuning and the gradient extractor the roles are named under.</param>
    /// <param name="program">The steps that may run: every switch a caller can leave on, whatever serves.</param>
    public string DescribeRoles(EnhanceOptions options, LinearEnhanceProgram program)
        => Describe(Roles(options, program));

    /// <summary>The words of <paramref name="roles"/> as <see cref="DescribeRoles"/> gives them, from roles already resolved. A
    /// star remover that reads catalogue planes is served by the catalogue too, worded as <c>image remove-stars</c> words it
    /// (<see cref="CatalogueScene.StepKeyWords"/>, #2722); a result's header cards keep the remover's name alone.</summary>
    public static string Describe(ImmutableArray<EnhanceRole> roles)
        => string.Join("; ", roles.Select(static role => role.ReadsCatalogue
            ? $"{role.Role} {role.Served}, {CatalogueScene.StepKeyWords}"
            : $"{role.Role} {role.Served}"));

    /// <summary>
    /// The roles <see cref="DescribeRoles"/> words, one by one and in its order: each with the name of what would
    /// serve it and whose model that is (<see cref="IEnhancerAvailability.OriginUnder"/>). What a result's header
    /// cards and a step's short tag are made from, so they say what the key's text says.
    /// </summary>
    public ImmutableArray<EnhanceRole> Roles(EnhanceOptions options, LinearEnhanceProgram program)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(program);
        // The stellar sharpening and the starless deconvolution are steps of the split program alone (PlateSteps).
        return
        [
            RoleOf("deblur", deblurrer, options, program.Deblur),
            RoleOf("gradient", gradientCorrector, options, program.GradientCorrection),
            RoleOf("stars", starRemover, options, program.SplitStars),
            RoleOf("stellar", stellarSharpener, options, program.SplitStars && program.StellarSharpen),
            RoleOf("deconvolve", nonStellarDeconvolver, options, program.SplitStars && program.DeconvolveStarless),
            RoleOf("denoise", denoiser, options, program.Denoise),
        ];
    }

    private static EnhanceRole RoleOf(string word, IImageEnhancer? role, EnhanceOptions options, bool asked)
    {
        if (!asked)
        {
            return new EnhanceRole(word, EnhanceRole.LeftOut, null);
        }
        if (role is null)
        {
            return new EnhanceRole(word, "none", null);
        }
        // A remover that is one model says itself whether it reads catalogue planes; a dispatcher says it in its answer.
        // TakesCatalogue of a deferred remover resolves a backend (a licence probe under Auto), so it is read only where
        // it is used, never before AnswerUnder has had its say.
        if (role is not IEnhancerAvailability availability)
        {
            return new EnhanceRole(word, role.Name, null, role is IStarRemover { TakesCatalogue: true });
        }

        // One resolution for the name, the origin and the catalogue of a deferred role: AnswerUnder resolves it once.
        return availability.AnswerUnder(options) is { } answer
            ? new EnhanceRole(word, answer.Name, answer.Origin, answer.ReadsCatalogue)
            : new EnhanceRole(word, availability.NameUnder(options) ?? role.Name, availability.OriginUnder(options),
                role is IStarRemover { TakesCatalogue: true });
    }

    /// <summary>
    /// Whether a whole-frame deblurrer serves EVERY input under <paramref name="options"/>, mono and colour alike
    /// (<see cref="IEnhancerAvailability.ServesEvery"/>). Then <see cref="EnhanceCapabilities.Deblur"/> is true for
    /// any image, and what a live deblurrer leaves out of the program (<see cref="LinearEnhanceProgram.For"/>: the
    /// stellar sharpening and the starless deconvolution) is left out whatever the image: the one thing about the
    /// program's shape that can be known before its image is read.
    /// </summary>
    public bool DeblurServesEveryInput(EnhanceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return IEnhancerAvailability.ServesEvery(deblurrer, options);
    }

    /// <summary>
    /// The finite-input boundary every enhancer stands behind: interior holes are interpolated from
    /// their neighbours, a canvas ring no crop removed becomes the pipeline's zero ring, and only what
    /// is left after both falls back to the per-channel mean. The same instance comes back when there
    /// is nothing to fill.
    /// </summary>
    /// <remarks>
    /// <para><b>The enhancers -- RC-Astro and the ONNX runners alike -- compute non-NaN-aware global
    /// normalisation, so a single NaN poisons the whole output to NaN.</b> That much was always
    /// handled here. What was not is WHICH value goes into a hole, and it was the per-channel MEAN
    /// on the reasoning that non-finite samples "sit in the sparse-coverage border that autocrop
    /// discards, so the exact fill value is not critical". A drizzle master's holes are not on the
    /// border: rejection takes every sample of a saturated core, and the void is dead centre on the
    /// brightest part of the picture. The Great Orion master carries 1,240 / 493 / 769 NaN at the
    /// Trapezium, different pixels per channel, so a pixel where red is NaN and green is not got
    /// red's frame mean (0.002, the sky) beside green's real value (0.27): an impossible colour the
    /// render then faithfully drew as a cyan-and-magenta speck, and the ONLY view of that card it
    /// appeared on was the enhanced one, because the display render fills its own holes from the
    /// neighbours and this path did not. That is the third implementation of the hole fill, and the
    /// wrong one; <see cref="Image.WithInteriorHolesFilled"/> is the rule the viewer's document open
    /// and the headless render already share, and now this shares it too.</para>
    /// <para><b>A NaN connected to the border is the canvas ring, which is evidence for the crop
    /// and is never interpolated; it becomes the zero ring</b> (<see cref="Image.AbsentPixels"/>:
    /// exact zero in every channel, or NaN in any, reachable from the border), which is how a TianWen
    /// master already carries it and what every step holds out of what it measures and hands back as
    /// it came. It used to get the per-channel mean, on the reasoning that the exact value is not
    /// critical for a band the crop discards. But a mean is SKY to every step after it: the gradient
    /// correctors fitted it and wrote their correction into it, GraXpert's ring handling never saw a
    /// ring at all, and the ring came out of the enhance as data rather than absence (#1399). A pixel
    /// where only one channel is NaN is absent by the same rule, so it is zeroed in every channel,
    /// never left a real green beside an invented red.</para>
    /// <para>The mean fallback stays for what both leave: an interior hole wider than the fill
    /// reaches.</para>
    /// </remarks>
    /// <summary>The most denoise passes the gate runs (<see cref="NarrowbandCombination.DenoisePassesAsync"/>).</summary>
    internal const int MaxDenoisePasses = 3;

    /// <summary>
    /// The least share of the starless plate's coarse sky noise (<see cref="MultiScaleNoise.Coarse"/>, the 16 and 32 px bands)
    /// a further denoise pass must take off to be kept. Measured on the enhanced Sculptor master with NoiseXTerminator: pass 2
    /// took 47 % off and was the owner's choice by eye, pass 3 took 22 % and only smoothed the sky into blotches. A provisional
    /// value from one master, to be checked on more (#1805).
    /// </summary>
    internal const float MinCoarseReduction = 0.35f;

    internal static Image SanitiseForEnhance(Image source, ILogger? logger)
    {
        var filled = source.WithInteriorHolesFilled();
        if (!ReferenceEquals(filled, source))
        {
            logger?.LogInformation("SharpenPipeline: interior holes (rejection voids) interpolated from their neighbours before enhancement.");
        }

        // A NaN left after the interior fill is the ring (or a hole too wide for the fill); a frame with
        // none, or whose ring is already zero, keeps its instance.
        if (filled.AnyNaN() && filled.AbsentPixels() is { } ring)
        {
            filled = filled.WithRingSetTo(ring, 0f);
            logger?.LogInformation("SharpenPipeline: the canvas ring is held as absence (zero) through the enhance; crop before enhancing to drop it.");
        }

        var finite = filled.ReplaceNonFiniteWithChannelMean();
        if (!ReferenceEquals(finite, filled))
        {
            logger?.LogWarning("SharpenPipeline: source has non-finite samples in a hole wider than the interior fill reaches; filled with the per-channel mean.");
        }

        return finite;
    }

    /// <summary>Auto-backend, no-tuning convenience overload (pre-Phase-3 behaviour).</summary>
    public Task<SharpenResult> ProcessAsync(SharpenRequest request, CancellationToken cancellationToken = default)
        => ProcessAsync(request, EnhanceOptions.Default, null, cancellationToken);

    /// <summary>
    /// Runs the step program with per-operation <paramref name="options"/> (backend selection +
    /// RC-Astro tuning) threaded to every enhancer. <paramref name="progress"/> receives a stamped
    /// <see cref="EnhanceProgress"/> at each step boundary (StepPercent 0); the enhancer-backed
    /// steps additionally forward their backend's sub-step ticks (RC-Astro's NDJSON percent stream,
    /// relayed through <see cref="StepProgressRelay"/>) under the same step identity with a rising
    /// StepPercent. CPU-only steps emit only the boundary tick.
    /// </summary>
    public async Task<SharpenResult> ProcessAsync(SharpenRequest request, EnhanceOptions options, IProgress<EnhanceProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Source);
        ArgumentNullException.ThrowIfNull(options);
        ValidateRequest(request);

        // Every enhancer needs finite input, and WHICH finite value goes into a hole decides the
        // colour of the picture that comes out. See SanitiseForEnhance for the rule and the card
        // that found it. No-op + same instance when already clean.
        var source = SanitiseForEnhance(request.Source, logger);

        // Every model takes [0, 1]: GraXpert's background model and TianWen's ONNX denoiser, deconvolvers and star remover
        // refuse a peak above 1.5. A deblurred master that says it is on a unit scale with a star above 1.0 (#2504) is
        // divided here, once, by ModelInputDivisor (the sensor full scale where it stands above the peak, else the peak), for every
        // route (the enhance step, image sharpen, the viewer, the node's enhance endpoint), as such a file was before it could say
        // its scale. The pipeline's result is on [0, 1] and SharpenResult.ModelRangeDivisor says what it was divided by, for the
        // writer to multiply back. Any other image is as it
        // came. OWNERSHIP as the debayer below: the divided copy is pipeline-owned and becomes the working source, and the
        // image it was made from stays the caller's (or is the sanitiser's copy of it).
        var modelRangeDivisor = source.ModelRangeDivisor;
        if (modelRangeDivisor > 1f)
        {
            var declared = source;
            source = declared.ScaleFloatValuesIntoModelRange();
            // Report the divisor that was applied, not the peak: ScaleFloatValuesIntoModelRange divides by ModelInputDivisor, which
            // is the stated SATURATE where that stands above the peak, and the writer must multiply back by what was divided.
            modelRangeDivisor = declared.ModelInputDivisor;
            logger?.LogInformation(
                "SharpenPipeline: the input says it is on a unit scale, with highlights up to {Peak}; divided by {Divisor} (the sensor full scale where it stands above the peak, else the peak) for the models, which take [0, 1].",
                declared.MaxValue, modelRangeDivisor);
        }

        // A raw CFA mosaic is debayered ONCE, here, before any step sees it -- every enhancer in
        // the program applies a SPATIAL kernel, and a kernel over an interleaved mosaic blends
        // photosites of different colours into each other. Measured on a 3008x3008x1 RGGB sub: the
        // R/G1/G2/B plane MEDIANS converge 4.2x (spread 0.000549 -> 0.000130) once bxt and nxt run,
        // and medians are not noise, so no colour-correct operation may move them. What comes out
        // is grey, and debayering afterwards cannot undo it -- the colour is already gone in the
        // linear data. (sxt and the BGE gradient step are individually mosaic-SAFE, reproducing
        // every plane median exactly; it is deconvolution and denoise that do the damage. But the
        // BlurX-first program runs deblur at the head, so there is no ordering that keeps a mosaic
        // for some steps and not others.)
        //
        // This is the shape the rest of the codebase already uses -- planetary is
        // SplitCfa -> per-photosite -> demosaic ONCE, and stacking Bayer-drizzles then demosaics
        // once. The enhance path was the one place handing a mosaic to spatial models.
        //
        // Deliberately NOT reached by two neighbours: MasterPostProcessor enhances a finished
        // master, which is already 3-channel (no-op here), and the stacking per-frame star removal
        // calls IStarRemover directly rather than through this pipeline, so Bayer drizzle keeps the
        // undebayered frames it requires.
        //
        // VNG rather than AHD: AHD's phase-4 chroma median is the documented colour compressor
        // (docs/plans/comet-integration.md), which is the opposite of what this fix is for.
        if (source.ChannelCount == 1 && source.ImageMeta.SensorType is SensorType.RGGB)
        {
            var mosaic = source;
            source = await mosaic.DebayerAsync(DebayerAlgorithm.VNG, cancellationToken: cancellationToken);
            logger?.LogInformation(
                "SharpenPipeline: debayered the CFA mosaic ({W}x{H}x1 -> x{C}, VNG) before enhancement; spatial AI on a mosaic destroys colour.",
                mosaic.Width, mosaic.Height, source.ChannelCount);
            // OWNERSHIP: `mosaic` is request.Source (or the sanitiser's copy of it) and stays the
            // CALLER's, exactly as it would be had no debayer happened -- this method has never
            // released its input and must not start. The debayered plate is pipeline-owned and
            // becomes the working source; it is returned in the result lineage like any other
            // intermediate, so it is not released here either.
        }

        var totalSw = Stopwatch.StartNew();
        var (channels, srcW, srcH) = source.Shape;
        // Capture entry noise before any step runs so the result has a clean
        // baseline for "how much grain did the AI pipeline remove" deltas.
        // MAD-based estimator naturally rejects bright outliers (stars, nebula
        // cores) so this is background σ even without segmentation. See
        // Image.EstimateNoiseProfile xmldoc.
        var inputNoise = source.EstimateNoiseProfile();
        logger?.LogDebug("SharpenPipeline.ProcessAsync: input {W}x{H}x{C} σ=[{Sigma}] steps=[{Steps}]",
            srcW, srcH, channels, FormatNoise(inputNoise),
            string.Join(", ", request.Steps.Select(s => s.GetType().Name)));

        // Gradient-corrected source plate. Populated by GradientCorrectionStep
        // (head of Frank Sackenheim's canonical order). Downstream steps that
        // read from the source -- only RemoveStarsStep, since everything else
        // works off starless/stars lineages -- pick gradientCorrected if
        // present, else fall back to request.Source. This keeps the request
        // immutable.
        // Full-image deblur (BlurX) output. When DeblurStep runs at the head it
        // replaces the working source for every downstream step (gradient, star
        // removal) via the `deblurred ?? source` fallback -- the BlurX-first
        // (PixInsight OSC) shape, where stars are tightened before removal so no
        // separate stellar-sharpen step is needed.
        Image? deblurred = null;
        Image? gradientCorrected = null;
        Image? starless = null;
        Image? starsOnly = null;
        Image? sharpenedStars = null;
        Image? deconvolvedStarless = null;
        Image? denoisedStarless = null;
        Image? final = null;
        // The white balance a WhiteBalanceStep multiplied into the source, as its plates record it.
        ColourCalibration? appliedWhiteBalance = null;
        // Whether a stars plate has been stretched for display (StretchStarsStep, AsinhStretchStarsStep): SCNR after
        // a per-plate stretch is the caller's own choice (--dual-stretch, PixInsight's convention), see ScnrStarsStep.
        var starsStretched = false;

        var timings = new List<(string Name, long Ms, ImmutableArray<float> NoiseAfter)>(request.Steps.Length);
        // Tracks the noise σ of the most-processed *linear* starless plate.
        // Bumped only by linear-domain steps (RemoveStars / Deconv / Denoise);
        // stretch / bg-reduce / compress / GHS steps that mutate the
        // denoisedStarless slot in stretched space do NOT update this -- they
        // would conflate AI noise reduction with histogram redistribution.
        // Anchors the headline "AI removed X% noise" delta in SharpenResult.
        var linearStarlessNoise = inputNoise;
        var splits = request.Steps.Any(static s => s is RemoveStarsStep);

        // The canvas ring is the PIPELINE's, not a step's (#1399). The sanitiser made it the zero ring
        // every step recognises, but a step is free to write into it (an RC-Astro product does not know it
        // is there, a deblur spreads its kernel across its edge), and a ring a step wrote over is no longer
        // absence to the step after it, nor to the crop at the end. So every enhancer's output gets the
        // ring back from the source before anything reads it: one walk of the ring's bits when the step
        // kept it, as the ONNX runners and the gradient correctors do, and a copy only when it did not.
        var ring = source.AbsentPixels();
        Image HoldRing(Image output, Image stepInput)
        {
            if (ring is not { } held || ReferenceEquals(output, stepInput))
            {
                return output;
            }
            var restored = output.WithRingFrom(source, held);
            if (!ReferenceEquals(restored, output))
            {
                output.Release();
            }
            return restored;
        }

        // In the whole-frame program (no split), the most-processed whole frame IS the result: it is
        // promoted to `final` and leaves its intermediate slot, so it is never returned twice. Called by
        // a final-plate stretch that runs before any DenoiseFrameStep made one (a mono frame with no
        // RC-Astro: gradient correction, then the stretch), and at the end of the run. Returns null
        // when nothing produced a frame, rather than ever promoting the caller's own source.
        Image? PromoteWholeFrame()
        {
            if (final is not null || splits)
            {
                return final;
            }
            if (gradientCorrected is not null)
            {
                final = gradientCorrected;
                gradientCorrected = null;
            }
            else if (deblurred is not null)
            {
                final = deblurred;
                deblurred = null;
            }
            if (final is not null)
            {
                linearStarlessNoise = final.EstimateNoiseProfile();
            }
            return final;
        }

        var phaseSw = Stopwatch.StartNew();
        var stepCount = request.Steps.Length;
        var stepIndex = 0;

        try
        {
            foreach (var step in request.Steps)
            {
                phaseSw.Restart();
                // Per-step progress identity (pipeline-owned). The boundary tick (StepPercent 0)
                // fires for every step so the consumer sees even the fast CPU-only steps; the
                // enhancer-backed steps below pass `stepProgress` so their backend's sub-step
                // ticks re-stamp under this same identity with a rising StepPercent.
                var stepName = StepDisplayName(step);
                progress?.Report(new EnhanceProgress(stepName, stepIndex, stepCount, 0f, 0));
                var stepProgress = progress is null ? null : new StepProgressRelay(progress, stepName, stepIndex, stepCount);
                await RunAsync();
                stepIndex++;
                // What waits for a step runs on inside of the step's own end, on the same stack, and everything there still counts as used. So the next step is begun from outside, or the memory that it gives back
                // before a program starts would leave this one's pictures behind.
                await Task.Yield();

                // A method of its own, so that what a step holds goes with it. A local that lives across an await stays until its method ends, whatever was released: the deblurred and the gradient-corrected plate,
                // read by the first steps, lay in memory beside those of the last ones (EnhanceMemoryTests).
                async Task RunAsync()
                {
                    switch (step)
                    {
                        case WhiteBalanceStep whiteBalanceStep:
                        {
                            // The calibration goes into the working source, so every step after it reads the balanced
                            // pixels through `deblurred ?? source` exactly as it read the unbalanced ones. The balanced copy
                            // is the pipeline's, like the debayered plate above, and the caller's source is never touched.
                            source = source.WithWhiteBalanceApplied(whiteBalanceStep.Calibration);
                            appliedWhiteBalance = source.ImageMeta.ColourCalibration;
                            // The noise baseline is the balanced frame's, or the run's "noise removed" would read each
                            // channel's gain as noise reduction.
                            inputNoise = source.EstimateNoiseProfile();
                            linearStarlessNoise = inputNoise;
                            timings.Add(($"white-balance({appliedWhiteBalance?.R:F3},{appliedWhiteBalance?.G:F3},{appliedWhiteBalance?.B:F3})", phaseSw.ElapsedMilliseconds, default));
                            break;
                        }

                        case DeblurStep deblurStep:
                        {
                            // Full-image deconvolution (BlurX) at the head: tightens
                            // stars AND non-stellar structure on the source before any
                            // split, so downstream steps consume `deblurred ?? source`.
                            // The one deblur, image deblur's (the owner's choice, 2026-11-26): the frame goes to the
                            // deblurrer with headroom below its ceiling and comes back on its own scale, so a lifted star
                            // keeps its light (above 1.0, and the result says it is on a unit scale, #2504) where a call
                            // at the frame's own peak clipped it.
                            var (deblurredPlanes, _, passedThrough) = await NarrowbandCombination.DeblurAsync(
                                [source], Require(deblurrer), NarrowbandCombination.DefaultDeblurHeadroom, options, stepProgress, cancellationToken);
                            var raw = deblurredPlanes[0];
                            if (passedThrough)
                            {
                                // No-op passthrough (e.g. bxt present but unlicensed):
                                // leave `deblurred` null so downstream falls back to
                                // `source` and we never release the caller's image.
                                raw.Release();
                                timings.Add(("deblur(skipped)", phaseSw.ElapsedMilliseconds, default));
                                break;
                            }
                            raw = HoldRing(raw, source);
                            // Lerp always allocates, so "did the blend produce a new image?" IS
                            // `Blend < 1f` -- the branch above. Asking the reference instead was P1's
                            // convention 5 in its most avoidable form: a runtime restatement of a
                            // condition already in hand. See docs/plans/frame-lifecycle.md.
                            if (deblurStep.Blend < 1f)
                            {
                                deblurred = source.Lerp(raw, deblurStep.Blend);
                                raw.Release();
                            }
                            else
                            {
                                deblurred = raw;
                            }
                            timings.Add(("deblur", phaseSw.ElapsedMilliseconds, deblurred.EstimateNoiseProfile()));
                            break;
                        }

                        case GradientCorrectionStep:
                        {
                            // Removes the smooth background gradient at the head
                            // of the pipeline. All downstream steps that consume
                            // the source pick `gradientCorrected ?? source`
                            // so they see the cleaned plate.
                            var gradientInput = deblurred ?? source;
                            // A deblurred frame keeps its lifted stars above 1.0, and a gradient model takes [0, 1]: it goes
                            // in divided by its peak and comes back on its own scale, as the gradient step runs it (#2504).
                            gradientCorrected = HoldRing(await gradientInput.ThroughModelRangeAsync(
                                input => Require(gradientCorrector).EnhanceAsync(input, options, stepProgress, cancellationToken)), gradientInput);
                            timings.Add(("gradient-correction", phaseSw.ElapsedMilliseconds, gradientCorrected.EstimateNoiseProfile()));

                            // The background stage is the gradient AND the level: the gradient correction flattens each
                            // channel about its own level and leaves the sky's tint, by design, so the sky is levelled here,
                            // in the pixels, on every colour frame, where every later step and every program that opens the
                            // result sees it (Image.WithBackgroundNeutralised). A white balance levels the stars, never the
                            // sky; a sky already level takes a zero offset.
                            if (gradientCorrected.ChannelCount >= 3)
                            {
                                phaseSw.Restart();
                                var (neutralised, offsets) = gradientCorrected.WithBackgroundNeutralised();
                                // A corrector that passed its input through returned the step's INPUT, which is the deblurred
                                // plate or the caller's own source, and is not ours to release.
                                if (!ReferenceEquals(gradientCorrected, gradientInput))
                                {
                                    gradientCorrected.Release();
                                }
                                gradientCorrected = HoldRing(neutralised, gradientInput);
                                timings.Add(($"background-neutralise({offsets[0]:E2},{offsets[1]:E2},{offsets[2]:E2})", phaseSw.ElapsedMilliseconds, default));
                            }
                            // Every step from here on reads the corrected plate in its place.
                            if (deblurred is not null && !ReferenceEquals(gradientCorrected, deblurred))
                            {
                                deblurred.Release();
                                deblurred = null;
                            }
                            break;
                        }

                        case RemoveStarsStep removeStars:
                        {
                            // Read from the corrected plate when GradientCorrectionStep
                            // ran upstream; falls back to the original source otherwise.
                            var starsInput = gradientCorrected ?? deblurred ?? source;
                            // One choice of backend for the step (IStarRemover.ChooseFor), as image remove-stars makes it: the scene
                            // goes to the remover that runs. One that reads catalogue planes (R16) is given the frame's scene from the
                            // request's plate solution (#2722); every step so far kept the source's grid.
                            var chosenRemover = Require(starRemover).ChooseFor(options);
                            var removeOptions = await WithCatalogueAsync(chosenRemover, options, request.Wcs, starsInput.Width, starsInput.Height,
                                cancellationToken);
                            // Pixel split:
                            //   Additive (default): the one star removal, image remove-stars' (the owner's choice,
                            //     2026-11-26): on one scale, each galaxy's and nebula's core kept out of the stars
                            //     (#1658), a giant star taken out by measurement before TianWen's own model
                            //     (GiantStarRemoval), the holes that model digs filled (#2204), and the plate held at or
                            //     under its input (#2433), so the stars are the input less the plate and never negative,
                            //     but at a hole of the input's own, where the plate is held at the sky instead (#2701).
                            //     Physically correct in linear-light photon space.
                            //   Screen: StarsOnly = unscreen(Source, Starless).
                            //     Matches the stretched-space identity NAFNet was
                            //     trained against -- prefer when callers pass
                            //     pre-stretched data or want to round-trip through
                            //     the screen identity.
                            if (removeStars.SplitMode == RecombineMode.Screen)
                            {
                                starless = HoldRing(await starsInput.ThroughModelRangeAsync(
                                    input => chosenRemover.EnhanceAsync(input, removeOptions, stepProgress, cancellationToken)), starsInput);
                                starsOnly = starsInput.Unscreen(starless);
                            }
                            else
                            {
                                var split = new Workbench.RemoveStarsSettings();
                                var (plates, stars, _, _, giants) = await NarrowbandCombination.SplitStarsAsync([starsInput], chosenRemover,
                                    split.RemoveGiants, split.ProtectCores ? ExtendedCoreMask.Options.Default : null, split.FillDigs, catalogStars: null,
                                    holdAtOrUnderPlane: !split.KeepOvershoot, removeOptions, standardErrors: null, stepProgress, cancellationToken);
                                foreach (var giant in giants?[0] ?? [])
                                {
                                    logger?.LogInformation("SharpenPipeline: giant star taken out by measurement {Giant}", giant.Describe());
                                }
                                starless = HoldRing(plates[0], starsInput);
                                starsOnly = HoldRing(stars[0], starsInput);
                            }
                            linearStarlessNoise = starless.EstimateNoiseProfile();
                            timings.Add(("remove-stars+split", phaseSw.ElapsedMilliseconds, linearStarlessNoise));
                            // gradientCorrected's only consumer was the star
                            // remover + the split math above. Caller opts out of
                            // keeping it via the GradientCorrected flag -- by
                            // default (All) it's preserved for inspection.
                            if (!request.KeepIntermediates.HasFlag(SharpenIntermediates.GradientCorrected) && gradientCorrected is not null)
                            {
                                gradientCorrected.Release();
                                gradientCorrected = null;
                            }
                            // deblurred fed the star remover + the split above; it's
                            // an internal plate (never exposed on SharpenResult), so
                            // release it unconditionally once consumed.
                            if (deblurred is not null)
                            {
                                deblurred.Release();
                                deblurred = null;
                            }
                            break;
                        }

                        case SharpenStarsStep sharpStep:
                        {
                            // Input is whatever the stars plate currently is -- raw
                            // starsOnly normally, or an SCNR'd version if ScnrStarsStep
                            // ran earlier in the same request.
                            var inputPlate = Require(starsOnly);
                            var raw = HoldRing(await Require(stellarSharpener).EnhanceAsync(inputPlate, options, stepProgress, cancellationToken), inputPlate);
                            if (sharpStep.Blend < 1f)
                            {
                                sharpenedStars = inputPlate.Lerp(raw, sharpStep.Blend);
                                raw.Release();
                            }
                            else
                            {
                                sharpenedStars = raw;
                            }
                            timings.Add(("sharpen-stars", phaseSw.ElapsedMilliseconds, sharpenedStars.EstimateNoiseProfile()));
                            break;
                        }

                        case DeconvolveStarlessStep deconvStep:
                        {
                            var inputPlate = Require(starless);
                            var raw = HoldRing(await Require(nonStellarDeconvolver).EnhanceAsync(inputPlate, options, stepProgress, cancellationToken), inputPlate);
                            if (deconvStep.Blend < 1f)
                            {
                                deconvolvedStarless = inputPlate.Lerp(raw, deconvStep.Blend);
                                raw.Release();
                            }
                            else
                            {
                                deconvolvedStarless = raw;
                            }
                            linearStarlessNoise = deconvolvedStarless.EstimateNoiseProfile();
                            timings.Add(("deconv-starless", phaseSw.ElapsedMilliseconds, linearStarlessNoise));
                            // starless is dead once deconv lands -- downstream
                            // (denoise / recombine fallback) prefers deconv ->
                            // denoised in the rolling-most-processed chain.
                            if (!request.KeepIntermediates.HasFlag(SharpenIntermediates.Starless) && starless is not null)
                            {
                                starless.Release();
                                starless = null;
                            }
                            break;
                        }

                        case DenoiseStarlessStep denoiseStep:
                        {
                            // Denoise sees the most-processed starless: deconv
                            // output if a DeconvolveStarlessStep ran earlier,
                            // otherwise the raw starless plate.
                            var inputPlate = deconvolvedStarless ?? Require(starless);
                            // The one denoise, image denoise's (the owner's choice, 2026-11-26): the gated passes, on the
                            // plate's own scale (a deblurred plate keeps its lifted light above 1.0).
                            var raw = HoldRing((await NarrowbandCombination.DenoisePassesAsync([inputPlate], Require(denoiser), denoiseStep.Variant,
                                options, stepProgress, logger, request.Coverage, cancellationToken))[0], inputPlate);
                            if (denoiseStep.Blend < 1f)
                            {
                                denoisedStarless = inputPlate.Lerp(raw, denoiseStep.Blend);
                                raw.Release();
                            }
                            else
                            {
                                denoisedStarless = raw;
                            }
                            linearStarlessNoise = denoisedStarless.EstimateNoiseProfile();
                            timings.Add(("denoise-starless", phaseSw.ElapsedMilliseconds, linearStarlessNoise));
                            // deconvolvedStarless is dead once denoise lands
                            // (same rolling-most-processed argument); release if
                            // the caller didn't flag it for retention.
                            if (!request.KeepIntermediates.HasFlag(SharpenIntermediates.DeconvolvedStarless) && deconvolvedStarless is not null)
                            {
                                deconvolvedStarless.Release();
                                deconvolvedStarless = null;
                            }
                            // Likewise starless when denoise reads directly from
                            // it (no deconv ran in between -- starless is now dead).
                            if (!request.KeepIntermediates.HasFlag(SharpenIntermediates.Starless) && starless is not null)
                            {
                                starless.Release();
                                starless = null;
                            }
                            break;
                        }

                        case DenoiseFrameStep denoiseFrame:
                        {
                            // The whole-frame program's denoise, run when no star remover serves the input:
                            // the most-processed WHOLE frame goes in and what comes out is the result, so it
                            // is `final` directly, with nothing to recombine.
                            var inputPlate = gradientCorrected ?? deblurred ?? source;
                            // The one denoise, image denoise's gated passes, as the split program's starless denoise runs them,
                            // each pass on the frame's own scale (a deblurred frame keeps its lifted stars above 1.0, #2504).
                            var raw = HoldRing((await NarrowbandCombination.DenoisePassesAsync([inputPlate], Require(denoiser), denoiseFrame.Variant,
                                options, stepProgress, logger, request.Coverage, cancellationToken))[0], inputPlate);
                            if (denoiseFrame.Blend < 1f)
                            {
                                final = inputPlate.Lerp(raw, denoiseFrame.Blend);
                                raw.Release();
                            }
                            else
                            {
                                final = raw;
                            }
                            linearStarlessNoise = final.EstimateNoiseProfile();
                            timings.Add(("denoise-frame", phaseSw.ElapsedMilliseconds, linearStarlessNoise));
                            // The two plates it read from are consumed: the gradient-corrected one is kept
                            // only when the caller asked for it, the deblurred one is always internal.
                            if (!request.KeepIntermediates.HasFlag(SharpenIntermediates.GradientCorrected) && gradientCorrected is not null)
                            {
                                gradientCorrected.Release();
                                gradientCorrected = null;
                            }
                            if (deblurred is not null)
                            {
                                deblurred.Release();
                                deblurred = null;
                            }
                            break;
                        }

                        case BackgroundReduceStep bgStep:
                        {
                            // Pulls background luminosity down on the starless
                            // plate via an S-curve. Auto-derives the histogram
                            // peak when BackgroundPeak is null.
                            var inputPlate = denoisedStarless ?? deconvolvedStarless ?? Require(starless);
                            var bgPeak = bgStep.BackgroundPeak ?? inputPlate.EstimateBackgroundPeak();
                            var reduced = inputPlate.ReduceBackground(bgPeak, bgStep.Compression);
                            if (denoisedStarless is not null) denoisedStarless.Release();
                            denoisedStarless = reduced;
                            timings.Add(("background-reduce", phaseSw.ElapsedMilliseconds, denoisedStarless.EstimateNoiseProfile()));
                            break;
                        }

                        case CompressHighlightsStep hiStep:
                        {
                            // Soft highlight roll-off on the starless plate. Knee
                            // threshold below which curve is identity; above,
                            // Reinhard-style compression. Auto-slotted into the
                            // denoisedStarless lineage like the other starless
                            // transforms.
                            var inputPlate = denoisedStarless ?? deconvolvedStarless ?? Require(starless);
                            var compressed = inputPlate.CompressHighlights(hiStep.Knee, hiStep.Amount);
                            if (denoisedStarless is not null) denoisedStarless.Release();
                            denoisedStarless = compressed;
                            timings.Add(("compress-highlights", phaseSw.ElapsedMilliseconds, denoisedStarless.EstimateNoiseProfile()));
                            break;
                        }

                        case ScnrStarsStep scnrStep:
                        {
                            // SCNR (Subtractive Chromatic Noise Reduction) on the
                            // stellar plate only -- the starless plate keeps
                            // legitimate green nebula signal (OIII / H-beta).
                            // Mutates the most-processed stars plate in-place
                            // (sharpened if present, else raw starsOnly).
                            var inputPlate = sharpenedStars ?? Require(starsOnly);
                            // ONLY ON BALANCED COLOUR, the one rule image scnr refuses by (Image.ScnrRefusal, where the
                            // reason is written). A host that has a balance puts it in first (WhiteBalanceStep, or an input
                            // already WBAPPLD); without one this step is skipped and says so. A plate already stretched for
                            // display is the caller's (--dual-stretch).
                            if (inputPlate.ChannelCount >= 3 && !starsStretched && Image.ScnrRefusal(source.ImageMeta) is { } notBalanced)
                            {
                                logger?.LogInformation("SharpenPipeline: SCNR skipped: {Why} (WhiteBalanceStep) to run it.", notBalanced);
                                timings.Add(("scnr-stars (skipped: colour not balanced)", phaseSw.ElapsedMilliseconds, default));
                                break;
                            }
                            var afterScnr = inputPlate.SubtractiveChromaticNoise(scnrStep.Mode, scnrStep.Amount);
                            if (sharpenedStars is not null)
                            {
                                sharpenedStars.Release();
                                sharpenedStars = afterScnr;
                            }
                            else
                            {
                                Require(starsOnly).Release();
                                starsOnly = afterScnr;
                            }
                            // SCNR mutates the stars plate; report its noise to track G-channel drift.
                            var scnrTracked = sharpenedStars ?? Require(starsOnly);
                            timings.Add(("scnr-stars", phaseSw.ElapsedMilliseconds, scnrTracked.EstimateNoiseProfile()));
                            break;
                        }

                        case StretchStarsStep stretchStarsStep:
                        {
                            // Frank-style fixed-curve StarStretch on the most-
                            // processed stars plate. The fixed curve is critical
                            // here -- auto-targeted MtfStretch would push the
                            // stars plate's near-zero median to the target and
                            // saturate all bright peaks. In-place mutation
                            // lineage matches SCNR.
                            var inputPlate = sharpenedStars ?? Require(starsOnly);
                            var stretched = inputPlate.StarStretch(stretchStarsStep.Amount);
                            if (sharpenedStars is not null)
                            {
                                sharpenedStars.Release();
                                sharpenedStars = stretched;
                            }
                            else
                            {
                                Require(starsOnly).Release();
                                starsOnly = stretched;
                            }
                            var stretchTracked = sharpenedStars ?? Require(starsOnly);
                            timings.Add(("stretch-stars", phaseSw.ElapsedMilliseconds, stretchTracked.EstimateNoiseProfile()));
                            starsStretched = true;
                            break;
                        }

                        case AsinhStretchStarsStep asinhStarsStep:
                        {
                            // Asinh stretch on the most-processed stars plate.
                            // Chrominance-preserving by construction (all channels
                            // share one luma-derived scale); the right curve when
                            // star colour matters under heavy lift. Same in-place
                            // mutation lineage as StretchStarsStep.
                            var inputPlate = sharpenedStars ?? Require(starsOnly);
                            var stretched = inputPlate.AsinhStretch(
                                asinhStarsStep.Beta, asinhStarsStep.BlackPoint, asinhStarsStep.LumaWeights);
                            if (sharpenedStars is not null)
                            {
                                sharpenedStars.Release();
                                sharpenedStars = stretched;
                            }
                            else
                            {
                                Require(starsOnly).Release();
                                starsOnly = stretched;
                            }
                            var stretchTracked = sharpenedStars ?? Require(starsOnly);
                            timings.Add(($"asinh-stretch-stars(β={asinhStarsStep.Beta:F1},bp={asinhStarsStep.BlackPoint:F3})", phaseSw.ElapsedMilliseconds, stretchTracked.EstimateNoiseProfile()));
                            starsStretched = true;
                            break;
                        }

                        case GhsStretchStarlessStep ghsStep:
                        {
                            // Generalised Hyperbolic Stretch on the most-processed
                            // starless plate. Cranfield's reference implementation
                            // (see docs/plans/ghs.md). All curve mechanics live in
                            // ApplyGhsChain, shared with GhsStretchFinalStep.
                            var inputPlate = denoisedStarless ?? deconvolvedStarless ?? Require(starless);
                            var (stretched, spLabel, convergenceLabel) = ApplyGhsChain(
                                inputPlate,
                                lnD: ghsStep.LnD, b: ghsStep.B, userSp: ghsStep.SP,
                                lp: ghsStep.LP, hp: ghsStep.HP, passes: ghsStep.Passes,
                                autoConverge: ghsStep.AutoConverge,
                                autoTargetValue: ghsStep.AutoTargetValue, autoTarget: ghsStep.AutoTarget);
                            if (denoisedStarless is not null) denoisedStarless.Release();
                            denoisedStarless = stretched;
                            timings.Add(($"ghs-stretch-starless(b{ghsStep.B:F1},{spLabel},hp{ghsStep.HP:F2},{ghsStep.Passes}x{convergenceLabel})", phaseSw.ElapsedMilliseconds, denoisedStarless.EstimateNoiseProfile()));
                            break;
                        }

                        case StretchStarlessStep stretchStarlessStep:
                        {
                            // MTF stretch on the most-processed starless plate
                            // (denoised > deconvolved > raw). Slotted as a NEW
                            // denoisedStarless entry so the rolling
                            // "most-processed" chain remains valid downstream.
                            var inputPlate = denoisedStarless ?? deconvolvedStarless ?? Require(starless);
                            var stretched = inputPlate.MtfStretch(stretchStarlessStep.TargetMedian, out _, out _);
                            // Release whichever slot we're shadowing -- the
                            // recombine fallback chain picks denoisedStarless
                            // first regardless of how it got there.
                            if (denoisedStarless is not null)
                            {
                                denoisedStarless.Release();
                            }
                            denoisedStarless = stretched;
                            timings.Add(("stretch-starless", phaseSw.ElapsedMilliseconds, denoisedStarless.EstimateNoiseProfile()));
                            break;
                        }

                        case AsinhStretchStarlessStep asinhStarlessStep:
                        {
                            // Asinh stretch on the most-processed starless plate.
                            // Same "slotted as denoisedStarless" pattern as the MTF
                            // and GHS starless cases.
                            var inputPlate = denoisedStarless ?? deconvolvedStarless ?? Require(starless);
                            var stretched = inputPlate.AsinhStretch(
                                asinhStarlessStep.Beta, asinhStarlessStep.BlackPoint, asinhStarlessStep.LumaWeights);
                            if (denoisedStarless is not null) denoisedStarless.Release();
                            denoisedStarless = stretched;
                            timings.Add(($"asinh-stretch-starless(β={asinhStarlessStep.Beta:F1},bp={asinhStarlessStep.BlackPoint:F3})", phaseSw.ElapsedMilliseconds, denoisedStarless.EstimateNoiseProfile()));
                            break;
                        }

                        case RecombineStep recombineStep:
                        {
                            // Most-processed plate wins on each side:
                            //   bg = denoised > deconvolved > raw starless
                            //   fg = sharpened > raw starsOnly
                            var bg = denoisedStarless ?? deconvolvedStarless ?? Require(starless);
                            var fg = sharpenedStars ?? Require(starsOnly);
                            // Additive is image add-stars' routine (NarrowbandCombination.WithStars), so a chain's add-stars and
                            // the enhance's recombine are one sum.
                            final = recombineStep.Mode == RecombineMode.Screen ? bg.Screen(fg) : NarrowbandCombination.WithStars(bg, fg);
                            timings.Add(("recombine", phaseSw.ElapsedMilliseconds, final.EstimateNoiseProfile()));
                            // Recombine may be followed by a post-recombine stretch
                            // step (MtfStretchFinalStep / GhsStretchFinalStep); the
                            // contributing per-plate slots stay around so an explicit
                            // keep-intermediates flag honours them, but they get
                            // released here on the no-keep path because the final
                            // stretch only reads `final`.
                            var keep = request.KeepIntermediates;
                            if (!keep.HasFlag(SharpenIntermediates.GradientCorrected)   && gradientCorrected   is not null) { gradientCorrected.Release();   gradientCorrected   = null; }
                            if (!keep.HasFlag(SharpenIntermediates.Starless)            && starless            is not null) { starless.Release();            starless            = null; }
                            if (!keep.HasFlag(SharpenIntermediates.StarsOnly)           && starsOnly           is not null) { starsOnly.Release();           starsOnly           = null; }
                            if (!keep.HasFlag(SharpenIntermediates.SharpenedStars)      && sharpenedStars      is not null) { sharpenedStars.Release();      sharpenedStars      = null; }
                            if (!keep.HasFlag(SharpenIntermediates.DeconvolvedStarless) && deconvolvedStarless is not null) { deconvolvedStarless.Release(); deconvolvedStarless = null; }
                            if (!keep.HasFlag(SharpenIntermediates.DenoisedStarless)    && denoisedStarless    is not null) { denoisedStarless.Release();    denoisedStarless    = null; }
                            break;
                        }

                        case MtfStretchFinalStep mtfFinalStep:
                        {
                            // MTF stretch on the recombined `final` plate.
                            // The non-split workflow's stretch step: validation
                            // ensures this only fires after RecombineStep, so
                            // `final` is populated.
                            var input = Require(final ?? PromoteWholeFrame());
                            var stretched = input.MtfStretch(mtfFinalStep.TargetMedian, out _, out _);
                            input.Release();
                            final = stretched;
                            timings.Add(($"mtf-stretch-final(tm={mtfFinalStep.TargetMedian:F2})", phaseSw.ElapsedMilliseconds, final.EstimateNoiseProfile()));
                            break;
                        }

                        case GhsStretchFinalStep ghsFinalStep:
                        {
                            // GHS chain on the recombined `final` plate. Reuses
                            // ApplyGhsChain (single source of truth for per-channel
                            // auto-converge + multi-pass + telemetry); validation
                            // ensures `final` is populated.
                            var input = Require(final ?? PromoteWholeFrame());
                            var (stretched, spLabel, convergenceLabel) = ApplyGhsChain(
                                input,
                                lnD: ghsFinalStep.LnD, b: ghsFinalStep.B, userSp: ghsFinalStep.SP,
                                lp: ghsFinalStep.LP, hp: ghsFinalStep.HP, passes: ghsFinalStep.Passes,
                                autoConverge: ghsFinalStep.AutoConverge,
                                autoTargetValue: ghsFinalStep.AutoTargetValue, autoTarget: ghsFinalStep.AutoTarget);
                            input.Release();
                            final = stretched;
                            timings.Add(($"ghs-stretch-final(b{ghsFinalStep.B:F1},{spLabel},hp{ghsFinalStep.HP:F2},{ghsFinalStep.Passes}x{convergenceLabel})", phaseSw.ElapsedMilliseconds, final.EstimateNoiseProfile()));
                            break;
                        }

                        case AsinhStretchFinalStep asinhFinalStep:
                        {
                            // Asinh stretch on the recombined `final` plate. The
                            // non-split-workflow asinh option. Validation ensures
                            // `final` is populated.
                            var input = Require(final ?? PromoteWholeFrame());
                            var stretched = input.AsinhStretch(
                                asinhFinalStep.Beta, asinhFinalStep.BlackPoint, asinhFinalStep.LumaWeights);
                            input.Release();
                            final = stretched;
                            timings.Add(($"asinh-stretch-final(β={asinhFinalStep.Beta:F1},bp={asinhFinalStep.BlackPoint:F3})", phaseSw.ElapsedMilliseconds, final.EstimateNoiseProfile()));
                            break;
                        }

                        default:
                            // Defensive: validation catches unknown step types,
                            // but if a new SharpenStep is added without a switch
                            // arm we want a loud failure rather than a silent skip.
                            throw new NotSupportedException(
                                $"SharpenPipeline: unhandled step type {step.GetType().Name}.");
                    }
                }
            }
        }
        catch
        {
            // On failure release everything we've allocated so the camera
            // buffer pool doesn't grow unboundedly across failed runs.
            deblurred?.Release();
            gradientCorrected?.Release();
            starless?.Release();
            starsOnly?.Release();
            sharpenedStars?.Release();
            deconvolvedStarless?.Release();
            denoisedStarless?.Release();
            final?.Release();
            throw;
        }

        // A whole-frame program with nothing to denoise (a mono frame and no RC-Astro: gradient
        // correction alone) still has a result: with no split, the most-processed whole frame IS the
        // result, so it is promoted to `final` and leaves its intermediate slot, never returned twice.
        // A program that splits the stars ends at its recombine as before, and one that produced no
        // frame at all (only a declined deblur) returns no Final rather than the caller's own source.
        PromoteWholeFrame();

        // Every plate a balanced run returns says the balance is in its pixels, or a renderer would multiply it in a
        // second time. The in-house enhancers carry their input's metadata through; one that reads its output back from
        // a file of its own (RC-Astro) does not, and its plates are restamped here. Two slots can hold one image (the
        // SCNR'd stars), so each image is restamped once.
        //
        // And every plate says how much quieter the run left it than its input (ImageMeta.NoiseReduction, the mean noise in
        // over the result's, compounding over an earlier enhance): a stretch sizes its black point by the noise, and on a
        // denoised frame that is a fraction of the data's real depth, so the auto-stretch read it back up by this factor
        // rather than throw everything above the sky toward white (the enhanced Sculptor master, midtones 0.000127).
        var noiseReduction = final is { } result
            ? ImageMeta.CompoundNoiseReduction(inputNoise, result.EstimateNoiseProfile(), request.Source.ImageMeta.NoiseReduction)
            : null;
        var stampedColour = appliedWhiteBalance;
        if (stampedColour is not null || noiseReduction is not null)
        {
            var restamped = new List<(Image Plate, Image Stamped)>(4);
            Image? Stamp(Image? plate)
            {
                if (plate is null)
                {
                    return plate;
                }
                var meta = plate.ImageMeta with
                {
                    ColourCalibration = stampedColour ?? plate.ImageMeta.ColourCalibration,
                    NoiseReduction = noiseReduction ?? plate.ImageMeta.NoiseReduction,
                };
                if (meta == plate.ImageMeta)
                {
                    return plate;
                }
                foreach (var (seen, stamped) in restamped)
                {
                    if (ReferenceEquals(seen, plate))
                    {
                        return stamped;
                    }
                }
                var copy = plate.Affine(1.0, 0.0, meta);
                restamped.Add((plate, copy));
                return copy;
            }
            final = Stamp(final);
            starless = Stamp(starless);
            starsOnly = Stamp(starsOnly);
            sharpenedStars = Stamp(sharpenedStars);
            deconvolvedStarless = Stamp(deconvolvedStarless);
            denoisedStarless = Stamp(denoisedStarless);
            gradientCorrected = Stamp(gradientCorrected);
            foreach (var (plate, _) in restamped)
            {
                plate.Release();
            }
        }

        // FinalNoise = the σ of the most-processed *linear* starless plate,
        // tracked separately via linearStarlessNoise so stretch / bg-reduce /
        // compress / GHS steps (which mutate the denoisedStarless SLOT in
        // stretched space) don't poison the headline Δ%. See the variable's
        // declaration for the full rationale.
        var finalNoise = linearStarlessNoise;

        logger?.LogInformation(
            "SharpenPipeline.ProcessAsync: {W}x{H}x{C} σ_in=[{NoiseIn}] σ_out=[{NoiseOut}] timings={Timings} total={Total}ms",
            srcW, srcH, channels,
            FormatNoise(inputNoise), FormatNoise(finalNoise),
            string.Join(" ", timings.Select(t => $"{t.Name}={t.Ms}ms{(t.NoiseAfter.IsDefaultOrEmpty ? "" : $" σ=[{FormatNoise(t.NoiseAfter)}]")}")),
            totalSw.ElapsedMilliseconds);

        return new SharpenResult(
            Final: final,
            Starless: starless,
            StarsOnly: starsOnly,
            SharpenedStars: sharpenedStars,
            DeconvolvedStarless: deconvolvedStarless,
            DenoisedStarless: denoisedStarless,
            GradientCorrected: gradientCorrected,
            InputNoise: inputNoise,
            FinalNoise: finalNoise,
            AppliedWhiteBalance: appliedWhiteBalance,
            ModelRangeDivisor: modelRangeDivisor);
    }

    /// <summary>The mean of a per-channel noise profile, 0 for an empty one.</summary>
    /// <summary>
    /// Renders a per-channel σ vector as a slash-separated scientific-notation
    /// string for log lines (e.g. <c>4.21E-003/5.18E-003/4.99E-003</c>).
    /// Used by both the entry log and the per-step timing summary.
    /// </summary>
    private static string FormatNoise(ImmutableArray<float> sigmas)
    {
        if (sigmas.IsDefaultOrEmpty) return "n/a";
        return string.Join("/", sigmas.Select(s => s.ToString("E2", System.Globalization.CultureInfo.InvariantCulture)));
    }

    /// <summary>
    /// Stable short display name for a step, used as <see cref="EnhanceProgress.StepName"/>.
    /// Matches the base label the per-step timing log uses (minus the parameter suffixes) so
    /// the progress lines and the timing summary read as the same steps.
    /// </summary>
    public static string StepDisplayName(SharpenStep step) => step switch
    {
        WhiteBalanceStep => "white-balance",
        DeblurStep => "deblur",
        GradientCorrectionStep => "gradient-correction",
        RemoveStarsStep => "remove-stars",
        SharpenStarsStep => "sharpen-stars",
        DeconvolveStarlessStep => "deconv-starless",
        DenoiseStarlessStep => "denoise-starless",
        BackgroundReduceStep => "background-reduce",
        CompressHighlightsStep => "compress-highlights",
        ScnrStarsStep => "scnr-stars",
        StretchStarsStep => "stretch-stars",
        AsinhStretchStarsStep => "asinh-stretch-stars",
        GhsStretchStarlessStep => "ghs-stretch-starless",
        StretchStarlessStep => "stretch-starless",
        AsinhStretchStarlessStep => "asinh-stretch-starless",
        RecombineStep => "recombine",
        MtfStretchFinalStep => "mtf-stretch-final",
        GhsStretchFinalStep => "ghs-stretch-final",
        AsinhStretchFinalStep => "asinh-stretch-final",
        _ => step.GetType().Name,
    };

    /// <summary>
    /// Forwards an enhancer's sub-step fraction (0..1) as a fully-stamped
    /// <see cref="EnhanceProgress"/> under the pipeline-owned step identity. A synchronous
    /// relay (not <see cref="Progress{T}"/>) so the backend's tick order is preserved on the
    /// way to the consumer. EtaSeconds is 0: the <see cref="IProgress{T}"/>-of-float contract
    /// carries only the fraction (RC-Astro's NDJSON eta is logged in the wrapper but not
    /// surfaced through this hop).
    /// </summary>
    private sealed class StepProgressRelay(IProgress<EnhanceProgress> sink, string name, int index, int count) : IProgress<float>
    {
        public void Report(float fraction)
            => sink.Report(new EnhanceProgress(name, index, count, Math.Clamp(fraction, 0f, 1f), 0));
    }

    /// <summary>
    /// Asserts a plate / enhancer the pipeline expects (per
    /// <see cref="ValidateRequest"/>) is actually present. Removes the need
    /// for the null-forgiving <c>!</c> operator at call sites while keeping
    /// the cross-method invariant explicit. The <c>InvalidOperationException</c>
    /// here is dead code in practice -- <see cref="ValidateRequest"/> catches
    /// the missing-precondition case before execution -- but it makes the
    /// assumption legible and turns any future validation bug into a clear
    /// diagnostic rather than a NullReferenceException.
    /// </summary>
    private static T Require<T>(T? value, [CallerArgumentExpression(nameof(value))] string? expression = null) where T : class
        => value ?? throw new InvalidOperationException(
            $"SharpenPipeline invariant violated: '{expression}' is null at use. ValidateRequest should have rejected this request.");

    /// <summary>
    /// Run a (possibly multi-pass, possibly per-channel auto-converged) GHS
    /// chain on <paramref name="input"/>. Single source of truth for the
    /// dispatcher cases that apply GHS to a plate, regardless of which
    /// plate slot (starless / final). Returns the stretched <see cref="Image"/>
    /// and two telemetry labels (sp and convergence) that the caller stitches
    /// into the timing-log line.
    /// </summary>
    /// <remarks>
    /// Per-channel auto-converge fires when <paramref name="autoConverge"/>
    /// is true AND the plate has &gt; 1 channel -- each channel gets its
    /// own SP detection + LnD bisection. Linked mode otherwise. SP
    /// auto-detects ONCE before the multi-pass loop: re-estimating after
    /// each pass would chase the already-stretched histogram and bias the
    /// hinge toward the new mode, defeating the "pivot at the linear
    /// lift-off" intent.
    /// </remarks>
    private static (Image Stretched, string SpLabel, string ConvergenceLabel) ApplyGhsChain(
        Image input,
        double lnD, double b, double? userSp, double lp, double hp,
        int passes, bool autoConverge,
        double autoTargetValue, Image.GhsConvergeTarget autoTarget)
    {
        var channelCount = input.ChannelCount;
        // `current` starts as the caller's frame and each pass replaces it with one of ours; the
        // flag is which of those two it is. Derived from the assignment that made it true rather
        // than from a reference comparison against `input` -- P1 of docs/plans/frame-lifecycle.md.
        var current = input;
        var currentIsOurs = false;
        string spLabel;
        var convergenceLabel = "";

        if (autoConverge && channelCount > 1)
        {
            // Per-channel: detect SP + bisect LnD independently per channel;
            // build per-channel LUTs in a single GeneralizedHyperbolicStretchPerChannel
            // call. Matches PixInsight's "unlinked" stretch mode and avoids
            // the colour cast that linked AutoConverge produces on OSC drizzle
            // plates with uneven channel bg.
            var perChannelLnD = new double[channelCount];
            var perChannelSp = new double[channelCount];
            var perChannelMedian = new double[channelCount];
            var perChannelMode = new double[channelCount];
            var perChannelR2 = new double[channelCount];
            var perChannelB = new double[channelCount];
            var perChannelLp = new double[channelCount];
            var perChannelHp = new double[channelCount];
            var allConverged = true;
            for (var c = 0; c < channelCount; c++)
            {
                var hist = input.Histogram(channel: c);
                var chSp = userSp ?? Math.Clamp(input.EstimateRisingEdge(channel: c), 1e-4, 0.999);
                var convergence = Image.ConvergeGhsStretchFactor(
                    hist, b: b, sp: chSp,
                    lp: lp, hp: hp,
                    targetValue: autoTargetValue,
                    target: autoTarget);
                perChannelLnD[c] = convergence.LnD;
                perChannelSp[c] = chSp;
                perChannelMedian[c] = convergence.PostStretchMedian;
                perChannelMode[c] = convergence.PostStretchMode;
                perChannelR2[c] = convergence.LogSlopeRSquared;
                perChannelB[c] = b;
                perChannelLp[c] = lp;
                perChannelHp[c] = hp;
                allConverged &= convergence.Converged;
            }
            for (var pass = 0; pass < passes; pass++)
            {
                var stretched = current.GeneralizedHyperbolicStretchPerChannel(
                    perChannelLnD, perChannelB, perChannelSp,
                    perChannelLp, perChannelHp);
                if (currentIsOurs) current.Release();
                current = stretched;
                currentIsOurs = true;
            }
            // Telemetry: show the metric the bisection targeted (med vs mode);
            // both numbers are computed regardless of target so the operator can
            // sanity-check that the non-targeted metric hasn't drifted too far.
            var perChTargeted = autoTarget == Image.GhsConvergeTarget.Mode ? perChannelMode : perChannelMedian;
            var perChLabel = autoTarget == Image.GhsConvergeTarget.Mode ? "mode" : "med";
            spLabel = $"sp~[{string.Join("/", perChannelSp.Select(v => v.ToString("F4")))}]";
            convergenceLabel = $",auto-perch(lnD=[{string.Join("/", perChannelLnD.Select(v => v.ToString("F2")))}],{perChLabel}=[{string.Join("/", perChTargeted.Select(v => v.ToString("F3")))}]" +
                (allConverged ? "" : ",BEST-EFFORT") + ")";
        }
        else
        {
            // Single-channel mono OR multi-channel non-auto: linked.
            // Either there's only one channel or the caller is supplying
            // explicit LnD (knows their input is balanced).
            var sp = userSp ?? Math.Clamp(input.EstimateRisingEdge(), 1e-4, 0.999);
            var effectiveLnD = lnD;
            if (autoConverge)
            {
                var histogram = input.Histogram(channel: 0);
                var convergence = Image.ConvergeGhsStretchFactor(
                    histogram, b: b, sp: sp,
                    lp: lp, hp: hp,
                    targetValue: autoTargetValue,
                    target: autoTarget);
                effectiveLnD = convergence.LnD;
                convergenceLabel = convergence.Converged
                    ? $",auto(med={convergence.PostStretchMedian:F3},mode={convergence.PostStretchMode:F3},R^2={convergence.LogSlopeRSquared:F2})"
                    : $",auto(BEST-EFFORT med={convergence.PostStretchMedian:F3},mode={convergence.PostStretchMode:F3})";
            }
            for (var pass = 0; pass < passes; pass++)
            {
                var stretched = current.GeneralizedHyperbolicStretch(
                    lnD: effectiveLnD, b: b, sp: sp,
                    lp: lp, hp: hp);
                if (currentIsOurs) current.Release();
                current = stretched;
                currentIsOurs = true;
            }
            spLabel = userSp is null ? $"sp~{sp:F4}auto" : $"sp={sp:F3}";
        }

        return (current, spLabel, convergenceLabel);
    }

    /// <summary>Whether a step before <paramref name="index"/> produced the final plate: a
    /// <see cref="RecombineStep"/> in the split program, a <see cref="DenoiseFrameStep"/> in the
    /// whole-frame one.</summary>
    private static bool HasPrecedingFinal(SharpenRequest request, int index)
    {
        var splits = request.Steps.Any(static s => s is RemoveStarsStep);
        for (var k = 0; k < index; k++)
        {
            // In the whole-frame program the gradient-corrected frame is promoted to the final plate
            // when nothing later made one, which is what a mono frame with no RC-Astro gets.
            if (request.Steps[k] is RecombineStep or DenoiseFrameStep || (!splits && request.Steps[k] is GradientCorrectionStep)) return true;
        }
        return false;
    }

    private void ValidateRequest(SharpenRequest request)
    {
        if (request.Steps.IsDefaultOrEmpty)
        {
            throw new ArgumentException(
                "SharpenRequest.Steps must contain at least one step. Use SharpenRequest.Canonical(source) for the default sharpen workflow.",
                nameof(request));
        }

        // Topological walk: for each step, every plate it reads must be
        // produced by an earlier step. Most step types are rejected on
        // duplicate (v1 simplification) except those that have a
        // documented multi-application recipe -- e.g. GhsStretchStarlessStep
        // for Mike Cranfield's two-pass workflow (gh-astro sections 2.7-2.9:
        // pass 1 lifts the linear histogram, BackgroundReduceStep does the
        // "linear prestretch", pass 2 redistributes contrast).
        var hasStarless = false;
        var hasStarsOnly = false;
        var hasFrameResult = false;
        var seenTypes = new HashSet<Type>();

        for (var i = 0; i < request.Steps.Length; i++)
        {
            var step = request.Steps[i];
            var t = step.GetType();
            var alreadySeen = !seenTypes.Add(t);
            if (alreadySeen && step is not GhsStretchStarlessStep)
            {
                throw new ArgumentException(
                    $"SharpenRequest.Steps[{i}]: duplicate step of type {t.Name}. Each step type may appear at most once.",
                    nameof(request));
            }
            switch (step)
            {
                case WhiteBalanceStep:
                    if (i != 0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: WhiteBalanceStep must be the FIRST step -- SPCC is applied to the linear source before any enhancer sees it.",
                        nameof(request));
                    // A CFA mosaic counts as colour: it is debayered before the first step runs.
                    if (request.Source.ChannelCount < 3 && request.Source.ImageMeta.SensorType is not SensorType.RGGB) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: WhiteBalanceStep needs a colour source; this one has {request.Source.ChannelCount} channel(s).",
                        nameof(request));
                    break;
                case DeblurStep:
                    if (i != 0 && !(i == 1 && request.Steps[0] is WhiteBalanceStep)) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: DeblurStep must be the FIRST step, or follow only a WhiteBalanceStep -- it deconvolves the full source (stars + non-stellar) before gradient correction / star removal (BlurX-first / PixInsight OSC order).",
                        nameof(request));
                    break;
                case GradientCorrectionStep:
                    if (hasStarless || hasFrameResult) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: GradientCorrectionStep must run BEFORE RemoveStarsStep or DenoiseFrameStep -- Frank Sackenheim's canonical order is gradient -> stars -> detail -> stretch. Move the gradient step to the head of the request.",
                        nameof(request));
                    break;
                case RemoveStarsStep:
                    if (hasFrameResult) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: RemoveStarsStep cannot follow DenoiseFrameStep; a program either splits the stars (and denoises the starless plate) or works on the whole frame, never both.",
                        nameof(request));
                    hasStarless = true;
                    hasStarsOnly = true;
                    break;
                case DenoiseFrameStep:
                    if (hasStarless) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: DenoiseFrameStep denoises the WHOLE frame and cannot follow RemoveStarsStep; a split program denoises the starless plate with DenoiseStarlessStep.",
                        nameof(request));
                    hasFrameResult = true;
                    for (var j = i + 1; j < request.Steps.Length; j++)
                    {
                        if (request.Steps[j] is not (MtfStretchFinalStep or GhsStretchFinalStep or AsinhStretchFinalStep))
                        {
                            throw new ArgumentException(
                                $"SharpenRequest.Steps[{i}]: only MtfStretchFinalStep, GhsStretchFinalStep or AsinhStretchFinalStep may follow DenoiseFrameStep; got {request.Steps[j].GetType().Name} at Steps[{j}].",
                                nameof(request));
                        }
                    }
                    break;
                case SharpenStarsStep:
                    if (!hasStarsOnly) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: SharpenStarsStep requires a preceding RemoveStarsStep (no stars-only plate to sharpen).",
                        nameof(request));
                    break;
                case DeconvolveStarlessStep:
                    if (!hasStarless) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: DeconvolveStarlessStep requires a preceding RemoveStarsStep (no starless plate to deconvolve).",
                        nameof(request));
                    break;
                case DenoiseStarlessStep:
                    if (!hasStarless) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: DenoiseStarlessStep requires a preceding RemoveStarsStep (no starless plate to denoise).",
                        nameof(request));
                    break;
                case ScnrStarsStep:
                    if (!hasStarsOnly) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: ScnrStarsStep requires a preceding RemoveStarsStep (no stars-only plate for SCNR).",
                        nameof(request));
                    break;
                case BackgroundReduceStep bgReduce:
                    if (!hasStarless) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: BackgroundReduceStep requires a preceding RemoveStarsStep (no starless plate to reduce).",
                        nameof(request));
                    if (bgReduce.Compression is <= 0.0 or > 1.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: BackgroundReduceStep.Compression must be in (0, 1]; got {bgReduce.Compression}.",
                        nameof(request));
                    if (bgReduce.BackgroundPeak is { } bp && (bp <= 0.0 || bp >= 0.5)) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: BackgroundReduceStep.BackgroundPeak must be in (0, 0.5); got {bp}.",
                        nameof(request));
                    break;
                case CompressHighlightsStep hi:
                    if (!hasStarless) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: CompressHighlightsStep requires a preceding RemoveStarsStep (no starless plate to compress).",
                        nameof(request));
                    if (hi.Knee is <= 0.0 or >= 1.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: CompressHighlightsStep.Knee must be in (0, 1); got {hi.Knee}.",
                        nameof(request));
                    if (hi.Amount < 0.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: CompressHighlightsStep.Amount must be >= 0; got {hi.Amount}.",
                        nameof(request));
                    break;
                case StretchStarsStep stretchStars:
                    if (!hasStarsOnly) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: StretchStarsStep requires a preceding RemoveStarsStep (no stars plate to stretch).",
                        nameof(request));
                    if (stretchStars.Amount is <= 0.0 or > 10.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: StretchStarsStep.Amount must be in (0, 10]; got {stretchStars.Amount}. " +
                        "SAS Pro slider range is 0-8; typical linear-input values are 1.5-3.0.",
                        nameof(request));
                    break;
                case StretchStarlessStep stretchStarless:
                    if (!hasStarless) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: StretchStarlessStep requires a preceding RemoveStarsStep (no starless plate to stretch).",
                        nameof(request));
                    if (stretchStarless.TargetMedian is <= 0.0 or >= 1.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: StretchStarlessStep.TargetMedian must be in (0, 1); got {stretchStarless.TargetMedian}.",
                        nameof(request));
                    break;
                case GhsStretchStarlessStep ghs:
                    if (!hasStarless) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: GhsStretchStarlessStep requires a preceding RemoveStarsStep (no starless plate to stretch).",
                        nameof(request));
                    if (ghs.LnD < 0.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: GhsStretchStarlessStep.LnD must be >= 0 (0 = identity); got {ghs.LnD}.",
                        nameof(request));
                    if (ghs.LP < 0.0 || ghs.LP > 1.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: GhsStretchStarlessStep.LP must be in [0, 1]; got {ghs.LP}.",
                        nameof(request));
                    if (ghs.HP < 0.0 || ghs.HP > 1.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: GhsStretchStarlessStep.HP must be in [0, 1]; got {ghs.HP}.",
                        nameof(request));
                    if (ghs.HP < ghs.LP) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: GhsStretchStarlessStep requires LP <= HP; got LP={ghs.LP}, HP={ghs.HP}.",
                        nameof(request));
                    if (ghs.SP is { } spVal && (spVal < ghs.LP || spVal > ghs.HP)) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: GhsStretchStarlessStep.SP must be null (auto-detect) or in [LP, HP] = [{ghs.LP}, {ghs.HP}]; got {spVal}.",
                        nameof(request));
                    if (ghs.Passes is < 1 or > 10) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: GhsStretchStarlessStep.Passes must be in [1, 10]; got {ghs.Passes}.",
                        nameof(request));
                    if (ghs.AutoTargetValue is <= 0.0 or >= 1.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: GhsStretchStarlessStep.AutoTargetValue must be in (0, 1); got {ghs.AutoTargetValue}.",
                        nameof(request));
                    break;
                case RecombineStep:
                    if (!hasStarless || !hasStarsOnly) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: RecombineStep requires a preceding RemoveStarsStep (no plates to recombine).",
                        nameof(request));
                    // Recombine no longer has to be last -- post-recombine
                    // stretch steps (MtfStretchFinalStep / GhsStretchFinalStep
                    // / AsinhStretchFinalStep) are allowed afterwards.
                    // Forbid anything else though.
                    for (var j = i + 1; j < request.Steps.Length; j++)
                    {
                        if (request.Steps[j] is not (MtfStretchFinalStep or GhsStretchFinalStep or AsinhStretchFinalStep))
                        {
                            throw new ArgumentException(
                                $"SharpenRequest.Steps[{i}]: only MtfStretchFinalStep, GhsStretchFinalStep or AsinhStretchFinalStep may follow RecombineStep; got {request.Steps[j].GetType().Name} at Steps[{j}].",
                                nameof(request));
                        }
                    }
                    break;
                case MtfStretchFinalStep mtfFinal:
                    if (!HasPrecedingFinal(request, i)) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: MtfStretchFinalStep requires a preceding RecombineStep or DenoiseFrameStep (no final plate to stretch).",
                        nameof(request));
                    if (mtfFinal.TargetMedian is <= 0.0 or >= 1.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: MtfStretchFinalStep.TargetMedian must be in (0, 1); got {mtfFinal.TargetMedian}.",
                        nameof(request));
                    break;
                case GhsStretchFinalStep ghsFinal:
                    if (!HasPrecedingFinal(request, i)) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: GhsStretchFinalStep requires a preceding RecombineStep or DenoiseFrameStep (no final plate to stretch).",
                        nameof(request));
                    if (ghsFinal.LnD < 0.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: GhsStretchFinalStep.LnD must be >= 0; got {ghsFinal.LnD}.",
                        nameof(request));
                    if (ghsFinal.LP is < 0.0 or > 1.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: GhsStretchFinalStep.LP must be in [0, 1]; got {ghsFinal.LP}.",
                        nameof(request));
                    if (ghsFinal.HP is < 0.0 or > 1.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: GhsStretchFinalStep.HP must be in [0, 1]; got {ghsFinal.HP}.",
                        nameof(request));
                    if (ghsFinal.SP is { } sp && sp is <= 0.0 or >= 1.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: GhsStretchFinalStep.SP must be in (0, 1); got {sp}.",
                        nameof(request));
                    if (ghsFinal.Passes is < 1 or > 10) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: GhsStretchFinalStep.Passes must be in [1, 10]; got {ghsFinal.Passes}.",
                        nameof(request));
                    if (ghsFinal.AutoTargetValue is <= 0.0 or >= 1.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: GhsStretchFinalStep.AutoTargetValue must be in (0, 1); got {ghsFinal.AutoTargetValue}.",
                        nameof(request));
                    break;
                case AsinhStretchStarsStep asinhStars:
                    if (!hasStarsOnly) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: AsinhStretchStarsStep requires a preceding RemoveStarsStep (no stars plate to stretch).",
                        nameof(request));
                    if (asinhStars.Beta < 1.0 || asinhStars.Beta > 1000.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: AsinhStretchStarsStep.Beta must be in [1, 1000]; got {asinhStars.Beta}. Siril's typical range is 1-1000.",
                        nameof(request));
                    if (asinhStars.BlackPoint is < 0.0 or >= 1.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: AsinhStretchStarsStep.BlackPoint must be in [0, 1); got {asinhStars.BlackPoint}.",
                        nameof(request));
                    break;
                case AsinhStretchStarlessStep asinhStarless:
                    if (!hasStarless) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: AsinhStretchStarlessStep requires a preceding RemoveStarsStep (no starless plate to stretch).",
                        nameof(request));
                    if (asinhStarless.Beta < 1.0 || asinhStarless.Beta > 1000.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: AsinhStretchStarlessStep.Beta must be in [1, 1000]; got {asinhStarless.Beta}.",
                        nameof(request));
                    if (asinhStarless.BlackPoint is < 0.0 or >= 1.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: AsinhStretchStarlessStep.BlackPoint must be in [0, 1); got {asinhStarless.BlackPoint}.",
                        nameof(request));
                    break;
                case AsinhStretchFinalStep asinhFinal:
                    if (!HasPrecedingFinal(request, i)) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: AsinhStretchFinalStep requires a preceding RecombineStep or DenoiseFrameStep (no final plate to stretch).",
                        nameof(request));
                    if (asinhFinal.Beta < 1.0 || asinhFinal.Beta > 1000.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: AsinhStretchFinalStep.Beta must be in [1, 1000]; got {asinhFinal.Beta}.",
                        nameof(request));
                    if (asinhFinal.BlackPoint is < 0.0 or >= 1.0) throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: AsinhStretchFinalStep.BlackPoint must be in [0, 1); got {asinhFinal.BlackPoint}.",
                        nameof(request));
                    break;
                default:
                    throw new ArgumentException(
                        $"SharpenRequest.Steps[{i}]: unknown step type {t.Name}.",
                        nameof(request));
            }
        }

        // DI availability: each step's enhancer must be registered.
        foreach (var step in request.Steps)
        {
            switch (step)
            {
                // The canonical program never reaches these (CanonicalProgram asks the roles first);
                // they are for a hand-built request, and each names what would serve the role.
                case DeblurStep when deblurrer is null:
                    throw new InvalidOperationException(
                        "SharpenPipeline: DeblurStep requested but no IImageDeblurrer registered. " +
                        "The whole-frame deblur is RC-Astro BlurXTerminator (AddRcAstroAi()).");
                case GradientCorrectionStep when gradientCorrector is null:
                    throw new InvalidOperationException(
                        "SharpenPipeline: GradientCorrectionStep requested but no IGradientCorrector registered. " +
                        "Call AddTianWenAi() (or register a custom IGradientCorrector) in your composition root.");
                case RemoveStarsStep when starRemover is null:
                    throw new InvalidOperationException(
                        "SharpenPipeline: RemoveStarsStep requested but no IStarRemover registered. Star removal is " +
                        "TianWen's own remover (AddTianWenAi()) or RC-Astro StarXTerminator before it (AddRcAstroAi()); " +
                        "without one, run the whole-frame program SharpenPipeline.CanonicalProgram builds.");
                case SharpenStarsStep when stellarSharpener is null:
                    throw new InvalidOperationException(
                        "SharpenPipeline: SharpenStarsStep requested but no IStellarSharpener registered. None ships " +
                        "today; RC-Astro BlurXTerminator's whole-frame deblur tightens the stars instead.");
                case DeconvolveStarlessStep when nonStellarDeconvolver is null:
                    throw new InvalidOperationException(
                        "SharpenPipeline: DeconvolveStarlessStep requested but no INonStellarDeconvolver registered. " +
                        "It is RC-Astro BlurXTerminator (AddRcAstroAi()) until TianWen's own deconvolver ships.");
                case DenoiseStarlessStep or DenoiseFrameStep when denoiser is null:
                    throw new InvalidOperationException(
                        $"SharpenPipeline: {step.GetType().Name} requested but no IDenoiseEnhancer registered.");
            }
        }
    }
}

/// <summary>Base type for the discriminated union of steps a
/// <see cref="SharpenPipeline"/> can execute. Concrete steps bundle "what
/// to do" with the parameters that govern it.</summary>
public abstract record SharpenStep;

/// <summary>Full-image deconvolution (RC-Astro BlurXTerminator): sharpens stars
/// AND non-stellar structure on the source, at the HEAD of the pipeline (before
/// gradient correction and star removal) -- the BlurX-first / PixInsight OSC
/// shape. Because stars are tightened in place, no separate
/// <see cref="SharpenStarsStep"/> is needed. Backed by
/// <see cref="IImageDeblurrer"/>. Must be the first step, or follow only a <see cref="WhiteBalanceStep"/>.</summary>
/// <param name="Blend">AI strength in [0, 1], applied as a post-hoc lerp toward
/// the source (0 = source untouched; 1 = full deblur). The product's own
/// stellar / non-stellar sharpening amounts are configured on the enhancer.</param>
public sealed record DeblurStep(float Blend = 1.0f) : SharpenStep;

/// <summary>
/// Multiplies a colour calibration into the source before anything else runs (<see cref="Image.WithWhiteBalanceApplied"/>):
/// SPCC on the LINEAR data and then the deblur, the gradient, the stars and the denoise, every one of them seeing the colour
/// it will be shown in (an order measured, not PixInsight's: docs/architecture/stacking-render-pipeline.md). Only ever the FIRST step. Every plate the run returns says the balance is in
/// its pixels (<see cref="ColourCalibration.Applied"/>), so a renderer shows it as it is and nothing solves SPCC again on
/// stars the enhance has reshaped. A host passes a calibration here only where it is photometric: a broadband SPCC fit,
/// never the sky-background fallback nor a fit through a line-selective filter, which stay display multipliers
/// (<see cref="LinearEnhanceProgram.WhiteBalance"/>).
/// </summary>
/// <param name="Calibration">The white balance to multiply in.</param>
public sealed record WhiteBalanceStep(ColourCalibration Calibration) : SharpenStep;

/// <summary>Gradient / background correction. Slots at the head of the
/// canonical Frank Sackenheim flow (gradient -> stars -> detail -> stretch)
/// so every downstream stage sees a flat-background plate. Validation
/// enforces this ordering -- a gradient step that lands after
/// <see cref="RemoveStarsStep"/> is rejected because the starless plate is
/// itself a smoothed estimate of background + structure and a gradient
/// solver wants the raw photon counts.</summary>
/// <remarks>
/// Backed by <see cref="IGradientCorrector"/>. Output replaces the
/// source for downstream steps that read it (currently only
/// <see cref="RemoveStarsStep"/>); the original <c>request.Source</c> is
/// left untouched and remains the <c>InputNoise</c> baseline.
/// </remarks>
public sealed record GradientCorrectionStep : SharpenStep;

/// <summary>Star removal: produces a starless plate and (via the chosen
/// split mode) a stars-only plate.</summary>
/// <param name="SplitMode">How <c>StarsOnly</c> is derived from <c>Source</c>
/// and <c>Starless</c>. Default <see cref="RecombineMode.Additive"/>
/// (linear-light correct). Use <see cref="RecombineMode.Screen"/> to match
/// NAFNet's stretched-space training identity -- and match it on the
/// downstream <see cref="RecombineStep.Mode"/> for round-trip consistency.</param>
public sealed record RemoveStarsStep(RecombineMode SplitMode = RecombineMode.Additive) : SharpenStep;

/// <summary>Stellar sharpening on the stars-only plate. No sharpener ships today (the SAS one went with
/// the SAS tier on 2026-09-26); the role stays for an in-house model, and the canonical program asks for
/// it only when one serves.</summary>
/// <param name="Blend">AI strength in [0, 1]. 0 = stars untouched; 1 = full AI output.</param>
public sealed record SharpenStarsStep(float Blend = 1.0f) : SharpenStep;

/// <summary>Non-stellar deconvolution on the starless plate (PSF-conditional).</summary>
/// <param name="Blend">AI strength in [0, 1]. 0 = nebula untouched; 1 = full
/// AI output. Nebula usually tolerates higher values than stellar sharpening.</param>
public sealed record DeconvolveStarlessStep(float Blend = 1.0f) : SharpenStep;

/// <summary>Noise reduction on the starless plate. Sees the
/// <see cref="DeconvolveStarlessStep"/> output if that step ran first,
/// otherwise the raw starless plate.</summary>
/// <param name="Blend">AI strength in [0, 1]. 0 = noise untouched; 1 = full AI output.</param>
/// <param name="Variant">Model weight bundle; see <see cref="DenoiseVariant"/> for which backend
/// offers which.</param>
public sealed record DenoiseStarlessStep(float Blend = 1.0f, DenoiseVariant Variant = DenoiseVariant.Default) : SharpenStep;

/// <summary>Noise reduction on the WHOLE frame: the whole-frame program's denoise, for an input no star
/// remover serves (no RC-Astro StarXTerminator). Reads the most-processed whole frame (gradient-corrected,
/// else deblurred, else the source) and produces the final plate directly, so it takes the place of the
/// split and the recombine. Never combined with <see cref="RemoveStarsStep"/>.</summary>
/// <param name="Blend">AI strength in [0, 1]. 0 = noise untouched; 1 = full AI output.</param>
/// <param name="Variant">Model weight bundle; see <see cref="DenoiseVariant"/>.</param>
public sealed record DenoiseFrameStep(float Blend = 1.0f, DenoiseVariant Variant = DenoiseVariant.Default) : SharpenStep;

/// <summary>S-curve background reduction on the starless / nebula plate.
/// Pulls the histogram peak down toward black via a symmetric cubic-Hermite
/// curve through <c>(0,0), (bg, bg·c), (0.5, 0.5), (1-bg, 1-bg·c), (1, 1)</c>.
/// Mirrors the "Reduce Background Luminosity" step in SAS Pro's statistical
/// stretch script (and the equivalent Affinity / Photoshop curves workflow).
/// </summary>
/// <remarks>
/// Applied AFTER <see cref="StretchStarlessStep"/> only -- the stars plate
/// already has black background between star peaks and shouldn't have it
/// pushed further down. Identity at midpoint, symmetric around it, so
/// highlights are preserved while the histogram peak (background) gets
/// crushed toward black.
/// </remarks>
/// <param name="Compression">Multiplier applied to <paramref name="BackgroundPeak"/>
/// for the low control point. Default <c>0.36</c> matches the empirical
/// Affinity curve point <c>(0.112, 0.04)</c> from finished real-world
/// processing -- the histogram peak gets compressed by ~3x. Subsequent
/// layers (Masked Contrast Boost etc.) push the visible picker reading
/// further down to ~3/255; this step is just the curves layer.
/// Range (0, 1]; 1.0 = no reduction (identity curve).</param>
/// <param name="BackgroundPeak">X anchor of the low control point. Null
/// (default) auto-derives via <see cref="Image.EstimateBackgroundPeak"/>
/// at execution time -- the histogram peak post-stretch, matching where
/// the eye picks the "background level" on an inspected histogram.
/// Range (0, 0.5).</param>
public sealed record BackgroundReduceStep(double Compression = 0.36, double? BackgroundPeak = null) : SharpenStep;

/// <summary>Reinhard-style soft highlight compression on the starless /
/// nebula plate. Pairs with <see cref="BackgroundReduceStep"/>: that step
/// pulls the low end down, this step compresses the high end -- together
/// they reproduce the SAS Pro statistical-stretch shape (asymmetric curve
/// passing through identity at the midpoint). Applied AFTER
/// <see cref="BackgroundReduceStep"/> in the canonical order.
/// </summary>
/// <param name="Knee">Threshold above which compression starts (below =
/// identity). Default <c>0.7</c>.</param>
/// <param name="Amount">Compression strength; higher = stronger roll-off.
/// Default <c>1.0</c>. Range &gt;= 0.</param>
public sealed record CompressHighlightsStep(double Knee = 0.7, double Amount = 1.0) : SharpenStep;

/// <summary>Subtractive Chromatic Noise Reduction on the stars-only plate
/// only -- preserves legitimate green nebula signal (OIII / H-beta) on the
/// starless side. Mutates the most-processed stars plate (sharpened if a
/// <see cref="SharpenStarsStep"/> ran first, else the raw stars plate).</summary>
/// <param name="Mode">Reference used to neutralise green:
/// <see cref="ScnrMode.Average"/> = pull G down to (R+B)/2;
/// <see cref="ScnrMode.Maximum"/> = pull G down to max(R, B).</param>
/// <param name="Amount">SCNR strength in [0, 1]. 1 = full neutralise.</param>
public sealed record ScnrStarsStep(ScnrMode Mode, float Amount = 1.0f) : SharpenStep;

/// <summary>Frank Sackenheim's fixed-curve StarStretch on the stars-only
/// plate. Applies <see cref="Image.StarStretch"/> (PixInsight MTF with a
/// fixed midtones balance, NOT auto-targeted to the channel median) to
/// whatever the current stars plate is (sharpened or raw, scnr'd or not).
/// </summary>
/// <remarks>
/// <para>The fixed-curve approach is critical for stars-only plates: the
/// plate's channel median is near zero (mostly background with sparse
/// bright peaks), so a median-targeting <see cref="MtfStretch"/> would
/// shove that near-zero median to the target and over-saturate the bright
/// peaks. Frank's approach uses a single fixed curve based on
/// <paramref name="Amount"/> -- same lift for every pixel regardless of
/// channel statistics.</para>
///
/// <para>Output is in stretched [0, 1] space; the downstream
/// <see cref="RecombineStep"/> should use <see cref="RecombineMode.Screen"/>
/// when both plates are pre-stretched (screen is the natural bounded
/// composite for stretched data).</para>
/// </remarks>
/// <param name="Amount">SAS Pro slider amount. UI default in SAS Pro is
/// 5.0 (factor = 243, midtones ≈ 0.004) for already-stretched input. On
/// linear stars-only data values in [1.5, 3.0] usually balance the lift
/// without over-brightening; we default to <c>2.0</c>.</param>
public sealed record StretchStarsStep(double Amount = 2.0) : SharpenStep;

/// <summary>Mike Cranfield's Generalized Hyperbolic Stretch on the
/// starless / nebula plate -- an alternative to <see cref="StretchStarlessStep"/>
/// (MTF) with built-in shadow / highlight protection controls. Use when MTF's
/// single-hyperbolic shape over-lifts highlights (the "core blowout" symptom)
/// and you don't want to stack a Reinhard <see cref="CompressHighlightsStep"/>
/// band-aid on top.
/// </summary>
/// <remarks>
/// <para>Pick this OR <see cref="StretchStarlessStep"/>, not both -- validation
/// rejects duplicate-purpose stretches on the same plate.</para>
///
/// <para>Defaults mirror Paul (Polymath Astro)'s PixInsight workflow as a
/// single-pass stretch-from-linear stage: <c>Asymmetry=8.0</c> (his "local
/// stretch intensity" of 8-10), <c>HighlightProtection=0.8</c> to preserve
/// bright structure without core blowout, <c>SymmetryPoint=null</c> (auto-
/// detect via <see cref="Image.EstimateRisingEdge"/> -- finds the histogram
/// lift-off point), <c>Passes=1</c> with these correct parameters.</para>
/// </remarks>
/// <param name="Intensity">Curve exponent (a). Smaller = stronger lift. Default <c>1.5</c>.</param>
/// <param name="Asymmetry">Direction (b in SAS Pro; "local stretch intensity"
/// in PixInsight). 1.0 = symmetric; higher = stronger hyperbolic curvature.
/// Default <c>8.0</c> -- Paul (Polymath Astro) recommends 8-10 for an initial
/// stretch-from-linear pass; lower values were the underlying cause of the
/// "GHS landed flat" symptom in the 3-pass workaround.</param>
/// <param name="ShadowProtection">LP in [0, 1] -- identity blend below SP. Default <c>0.0</c>.</param>
/// <param name="HighlightProtection">HP in [0, 1] -- identity blend above SP.
/// Default <c>0.8</c> per Paul's PixInsight workflow: high HP combined with
/// the high <paramref name="Asymmetry"/> gives a gentle highlight roll-off
/// without an external Reinhard band-aid.</param>
/// <param name="SymmetryPoint">SP in (0, 1) -- the curve hinges at this input
/// value (output at <c>x = 0.5</c> equals SP). <c>null</c> (default) auto-
/// detects via <see cref="Image.EstimateRisingEdge"/> on the input plate --
/// the histogram lift-off point on the left side of the background mode.
/// Mirrors Paul's "where the histogram starts lifting up towards the peak"
/// rule of thumb.</param>
/// <param name="Passes">How many times to apply the GHS curve. Default
/// <c>1</c> -- with correct defaults (b=8, hp=0.8, sp=auto) a single pass
/// gives the same shape as Paul's PixInsight workflow. Higher values are a
/// workaround for sub-optimal defaults; prefer raising
/// <paramref name="Asymmetry"/> over stacking passes. Range [1, 10].</param>
/// <summary>
/// Generalised Hyperbolic Stretch on the starless plate, faithfully porting
/// Mike Cranfield's PixInsight script
/// (<a href="https://github.com/mikec1485/GHS">mikec1485/GHS</a>). Defaults
/// match Paul (Polymath Astro)'s video walkthrough for the case-1
/// (linear -> display) stretch: <c>B = 8</c> (hyperbolic branch),
/// SP auto-detect via histogram lift-off, <c>HP = 0.8</c>.
/// See docs/plans/ghs.md for the math.
/// </summary>
/// <param name="LnD">User-facing stretch factor in the
/// <c>ln(D + 1)</c> convention -- internally <c>D = exp(LnD) - 1</c>.</param>
/// <param name="B">Signed local stretch intensity. <c>B = 8</c>
/// is Paul's case-1 recommendation (hyperbolic branch). <c>B = -1</c>
/// switches to the logarithmic branch for case-2
/// (local contrast on already-stretched input).</param>
/// <param name="SP">Symmetry point (input value where curve hinges).
/// Null = auto-detect via <see cref="Image.EstimateRisingEdge"/> on the
/// input histogram.</param>
/// <param name="LP">Shadow protection point in <c>[0, SP]</c>.</param>
/// <param name="HP">Highlight protection point in <c>[SP, 1]</c>.</param>
/// <param name="Passes">Number of times to apply the curve. Default 1.</param>
/// <param name="AutoConverge">When true, ignore <paramref name="LnD"/>
/// and bisect via <see cref="Image.ConvergeGhsStretchFactor"/> against
/// the input plate's histogram until the metric chosen by
/// <paramref name="AutoTarget"/> lands near
/// <paramref name="AutoTargetValue"/>. B / SP / LP / HP stay
/// caller-supplied.</param>
/// <param name="AutoTargetValue">Target value for AutoConverge. Default
/// 0.25 (SAS Pro / PixInsight convention for
/// <see cref="Image.GhsConvergeTarget.Median"/>; Paul's bg-lift recipe
/// for <see cref="Image.GhsConvergeTarget.Mode"/>).</param>
/// <param name="AutoTarget">Which post-stretch metric AutoConverge
/// bisects against. <see cref="Image.GhsConvergeTarget.Median"/> matches
/// PixInsight STF (historical default); <see cref="Image.GhsConvergeTarget.Mode"/>
/// targets the bg peak instead and produces a visibly brighter result.</param>
public sealed record GhsStretchStarlessStep(
    double LnD = 1.3,
    double B = 8.0,
    double? SP = null,
    double LP = 0.0,
    double HP = 0.8,
    int Passes = 1,
    bool AutoConverge = false,
    double AutoTargetValue = 0.25,
    Image.GhsConvergeTarget AutoTarget = Image.GhsConvergeTarget.Median) : SharpenStep;

/// <summary>Per-plate MTF stretch on the starless plate. Companion to
/// <see cref="StretchStarsStep"/>; see its xmldoc for the dual-stretch
/// motivation. Applies <see cref="Image.MtfStretch"/> to the
/// most-processed starless plate (denoised, deconvolved, or raw).</summary>
/// <param name="TargetMedian">MTF target median in [0.01, 0.50]; default
/// <c>0.25</c> matches the SAS Pro / cosmicclarity convention.</param>
public sealed record StretchStarlessStep(double TargetMedian = 0.25) : SharpenStep;

/// <summary>Recombine the processed plates into the final image. Validation
/// permits only <see cref="MtfStretchFinalStep"/> or
/// <see cref="GhsStretchFinalStep"/> after this step (the post-recombine
/// stretch pair).</summary>
/// <param name="Mode">Recombine math:
/// <see cref="RecombineMode.Additive"/> = <c>bg + fg</c> (linear-light
/// correct, two light sources summing on the sensor);
/// <see cref="RecombineMode.Screen"/> = <c>1 - (1-bg) * (1-fg)</c>
/// (matches NAFNet's stretched-space training identity). For round-trip
/// consistency match the <see cref="RemoveStarsStep.SplitMode"/>.</param>
public sealed record RecombineStep(RecombineMode Mode = RecombineMode.Additive) : SharpenStep;

/// <summary>MTF stretch applied to the recombined <c>final</c> plate AFTER
/// <see cref="RecombineStep"/>. This is the "non-split" stretch path:
/// AI ops still split + recombine, but a single MTF curve shapes the
/// final composite rather than each plate getting its own stretch.
/// Mutually exclusive with <see cref="GhsStretchFinalStep"/> and with the
/// dual-stretch step set (<see cref="StretchStarsStep"/>,
/// <see cref="StretchStarlessStep"/>, <see cref="GhsStretchStarlessStep"/>,
/// <see cref="BackgroundReduceStep"/>, <see cref="CompressHighlightsStep"/>).
/// </summary>
/// <param name="TargetMedian">MTF target median in (0, 1); default
/// <c>0.25</c> matches the PixInsight STF convention.</param>
public sealed record MtfStretchFinalStep(double TargetMedian = 0.25) : SharpenStep;

/// <summary>GHS chain applied to the recombined <c>final</c> plate AFTER
/// <see cref="RecombineStep"/>. The "non-split" GHS path: AI ops split +
/// recombine, then a single GHS curve (optionally multi-stage per Cranfield's
/// canonical workflow) shapes the final composite. Field semantics mirror
/// <see cref="GhsStretchStarlessStep"/>; see its xmldoc for details on each.
/// Mutually exclusive with <see cref="MtfStretchFinalStep"/> and with the
/// dual-stretch step set.</summary>
public sealed record GhsStretchFinalStep(
    double LnD = 1.3,
    double B = 8.0,
    double? SP = null,
    double LP = 0.0,
    double HP = 0.8,
    int Passes = 1,
    bool AutoConverge = false,
    double AutoTargetValue = 0.25,
    Image.GhsConvergeTarget AutoTarget = Image.GhsConvergeTarget.Median) : SharpenStep;

/// <summary>Asinh stretch (Siril's color-aware formula) applied to the
/// stars-only plate. Calls <see cref="Image.AsinhStretch"/>. Scales all
/// channels by the same luma-derived factor so star colour is preserved
/// by construction -- the only thing that can desaturate stars under
/// this curve is the <see cref="BlackPoint"/> subtraction near zero.</summary>
/// <param name="Beta">Stretch strength (Siril "stretch" parameter).
/// Typical range 1-1000. Linear stars-only plates usually want 10-50;
/// already-stretched inputs 3-10.</param>
/// <param name="BlackPoint">Subtracted before the scaled output.
/// 0 (default) is correct for stars-only plates (the bg has already
/// been subtracted by RemoveStarsStep). Range [0, 1).</param>
/// <param name="LumaWeights">Weighting profile for the per-pixel luma
/// in the colour formula. <see cref="LumaWeighting.Rec709"/> default.</param>
public sealed record AsinhStretchStarsStep(
    double Beta = 10.0,
    double BlackPoint = 0.0,
    LumaWeighting LumaWeights = LumaWeighting.Rec709) : SharpenStep;

/// <summary>Asinh stretch applied to the starless plate. See
/// <see cref="AsinhStretchStarsStep"/> for math details; same helper,
/// different plate target. Companion to <see cref="StretchStarlessStep"/>
/// (MTF) and <see cref="GhsStretchStarlessStep"/> (GHS) under the
/// <c>--dual-stretch</c> umbrella.</summary>
public sealed record AsinhStretchStarlessStep(
    double Beta = 10.0,
    double BlackPoint = 0.0,
    LumaWeighting LumaWeights = LumaWeighting.Rec709) : SharpenStep;

/// <summary>Asinh stretch applied to the recombined <c>final</c> plate
/// AFTER <see cref="RecombineStep"/>. The non-split-workflow asinh
/// option; companion to <see cref="MtfStretchFinalStep"/> and
/// <see cref="GhsStretchFinalStep"/>. Mutually exclusive with those
/// (validation enforces at most one post-recombine stretch).</summary>
public sealed record AsinhStretchFinalStep(
    double Beta = 10.0,
    double BlackPoint = 0.0,
    LumaWeighting LumaWeights = LumaWeighting.Rec709) : SharpenStep;

/// <summary>
/// Per-plate intermediate-retention selector for <see cref="SharpenRequest.KeepIntermediates"/>.
/// Each flag corresponds to a slot on <see cref="SharpenResult"/>; the pipeline
/// releases plates whose flag is unset as soon as the downstream chain has
/// consumed them. Lets each consumer state exactly which intermediates it
/// needs -- the canonical sharpen flow wants <see cref="None"/> (composite
/// only), a dual-stretch CLI run wants <see cref="StarsAndStarlessLineage"/>,
/// a per-plate analyst wants <see cref="All"/>.
/// </summary>
[Flags]
public enum SharpenIntermediates
{
    /// <summary>Release every intermediate as soon as downstream lands. Only
    /// <see cref="SharpenResult.Final"/> survives. Trims peak memory from
    /// ~8 plates to ~3 for the canonical workflow.</summary>
    None = 0,
    /// <summary>Keep the gradient-corrected source plate (output of
    /// <see cref="GradientCorrectionStep"/>).</summary>
    GradientCorrected   = 1 << 0,
    /// <summary>Keep the raw starless plate (output of <see cref="RemoveStarsStep"/>).</summary>
    Starless            = 1 << 1,
    /// <summary>Keep the stars-only plate (source minus starless).</summary>
    StarsOnly           = 1 << 2,
    /// <summary>Keep the stellar-sharpener output.</summary>
    SharpenedStars      = 1 << 3,
    /// <summary>Keep the non-stellar deconvolver output.</summary>
    DeconvolvedStarless = 1 << 4,
    /// <summary>Keep the denoiser output (and any stretch / bg-reduce / compress
    /// mutations that overwrite this slot in dual-stretch mode).</summary>
    DenoisedStarless    = 1 << 5,
    /// <summary>Preset: both star and starless lineages (everything except
    /// gradient-corrected). What the CLI <c>--dual-stretch</c> path needs to
    /// write per-plate stretched float TIFFs from the most-processed plate
    /// on each side.</summary>
    StarsAndStarlessLineage = Starless | StarsOnly | SharpenedStars | DeconvolvedStarless | DenoisedStarless,
    /// <summary>Keep everything -- previous behaviour, what the CLI
    /// <c>--no-recombine</c> path uses since it writes each plate as a
    /// separate FITS file.</summary>
    All = GradientCorrected | StarsAndStarlessLineage,
}

/// <summary>
/// The canonical LINEAR enhance program: linear in, linear out, no baked stretch.
/// <para>
/// This is the ONE place the step ORDER is written. Every caller that runs a linear
/// enhance -- <see cref="SharpenRequest.Canonical"/> and <see cref="SharpenRequest.DeblurFirst"/>,
/// the stacking pipeline's <c>--enhance</c>, the hosted enhance endpoint, and the CLI's
/// <c>image sharpen</c> -- asks for it here and varies only WHICH steps are present and at
/// what blend, never their sequence. The three used to carry three hand-written copies of
/// the order, and they had already drifted: <c>image sharpen</c>'s list began at
/// <see cref="RemoveStarsStep"/>, so the command line ran neither the whole-frame deblur nor
/// the gradient correction the other two always ran, and the same master enhanced in the
/// viewer and on the command line came out visibly different with nothing to say so.
/// </para>
/// <para>
/// A caller that ALSO stretches (the CLI's <c>--dual-stretch</c>) reads
/// <see cref="PlateSteps"/> and <see cref="CompositeSteps"/> separately and puts its own
/// per-plate stretch between them. That keeps the placement decision -- "SCNR after the
/// stretch, PixInsight convention" -- at the caller, while the order of everything around
/// it still comes from here.
/// </para>
/// </summary>
public sealed record LinearEnhanceProgram
{
    /// <summary>A colour calibration to multiply into the linear source before anything else runs
    /// (<see cref="WhiteBalanceStep"/>), or null for none. Never set by <see cref="For"/>: the solve needs the frame's
    /// plate solution and the catalogue, which a host has and the pipeline does not, so a host sets it, and only to a
    /// PHOTOMETRIC balance (a broadband SPCC fit). The sky-background fallback and a fit through a line-selective filter
    /// stay display multipliers.</summary>
    public ColourCalibration? WhiteBalance { get; init; }

    /// <summary>Whole-frame deblur (BlurXTerminator) ahead of star extraction.
    /// Requires an <see cref="IImageDeblurrer"/> that serves the input; see <see cref="SharpenPipeline.CapabilitiesFor"/>.</summary>
    public bool Deblur { get; init; }

    /// <inheritdoc cref="DeblurStep.Blend"/>
    public float DeblurBlend { get; init; } = 1.0f;

    /// <summary>Flatten the background before the stars come out. On by default:
    /// every canonical program has always included it.</summary>
    public bool GradientCorrection { get; init; } = true;

    /// <summary>Split the stars from the starless plate and work on each (the split program), or
    /// work on the whole frame (the whole-frame program, for an input no star remover serves). In
    /// the whole-frame program the denoise runs on the frame and yields the result directly, and the
    /// plate-only steps (stellar sharpen, starless deconvolution, SCNR, recombine) do not exist.</summary>
    public bool SplitStars { get; init; } = true;

    /// <inheritdoc cref="RemoveStarsStep.SplitMode"/>
    public RecombineMode SplitMode { get; init; } = RecombineMode.Additive;

    /// <summary>Sharpen the extracted stars plate. Meaningless with <see cref="Deblur"/>
    /// live -- BlurX has already tightened every star, so re-sharpening double-dips.</summary>
    public bool StellarSharpen { get; init; }

    /// <inheritdoc cref="SharpenStarsStep.Blend"/>
    public float StellarBlend { get; init; } = 1.0f;

    /// <summary>Deconvolve the starless plate. Omitted with <see cref="Deblur"/> live for
    /// the same reason: the whole frame has already been deconvolved.</summary>
    public bool DeconvolveStarless { get; init; }

    /// <inheritdoc cref="DeconvolveStarlessStep.Blend"/>
    public float DeconvolveBlend { get; init; } = 1.0f;

    /// <summary>Denoise the starless plate. On in every canonical program.</summary>
    public bool Denoise { get; init; } = true;

    /// <inheritdoc cref="DenoiseStarlessStep.Blend"/>
    public float DenoiseBlend { get; init; } = 1.0f;

    /// <inheritdoc cref="DenoiseStarlessStep.Variant"/>
    public DenoiseVariant DenoiseVariant { get; init; } = DenoiseVariant.Default;

    /// <summary>Green-channel neutralisation on the stars plate.
    /// <see cref="ScnrMode.None"/> omits the step.</summary>
    public ScnrMode Scnr { get; init; } = ScnrMode.None;

    /// <inheritdoc cref="ScnrStarsStep.Amount"/>
    public float ScnrAmount { get; init; } = 1.0f;

    /// <summary>Reassemble the plates. A caller writing each plate out separately
    /// (the CLI's <c>--no-recombine</c>) clears this.</summary>
    public bool Recombine { get; init; } = true;

    /// <inheritdoc cref="RecombineStep.Mode"/>
    public RecombineMode RecombineMode { get; init; } = RecombineMode.Additive;

    /// <summary>
    /// The canonical program for what can serve an input, which is the only thing that changes its
    /// SHAPE (<see cref="SharpenPipeline.CanonicalProgram"/> asks the roles, then calls this).
    /// <list type="bullet">
    /// <item>A star remover serves: the SPLIT program. With a whole-frame deblurrer (RC-Astro), deblur
    /// first, then no stellar sharpen and no starless deconvolution (both already done) and SCNR on the
    /// stars, which BlurX's tightened faint stars need. Without one, the stars plate is sharpened and
    /// the starless plate deconvolved where those roles serve, with nothing for SCNR to
    /// neutralise.</item>
    /// <item>No star remover: the WHOLE-FRAME program, deblur (where it serves), gradient correction,
    /// and a whole-frame denoise (where it serves) whose output is the result.</item>
    /// </list>
    /// No step is asked of a role nothing serves.
    /// </summary>
    public static LinearEnhanceProgram For(EnhanceCapabilities capabilities) => new()
    {
        Deblur = capabilities.Deblur,
        GradientCorrection = capabilities.GradientCorrection,
        SplitStars = capabilities.StarRemoval,
        StellarSharpen = capabilities.StarRemoval && capabilities.StellarSharpen && !capabilities.Deblur,
        DeconvolveStarless = capabilities.StarRemoval && capabilities.Deconvolve && !capabilities.Deblur,
        Denoise = capabilities.Denoise,
        Scnr = capabilities.StarRemoval && capabilities.Deblur ? ScnrMode.Average : ScnrMode.None,
    };

    /// <summary>Every step that acts on the plates (or, whole-frame, on the frame), in order, up to but
    /// not including the composite. A caller inserting its own per-plate stretch inserts it after these,
    /// and only in the split program.</summary>
    public ImmutableArray<SharpenStep> PlateSteps
    {
        get
        {
            var steps = ImmutableArray.CreateBuilder<SharpenStep>(7);
            if (WhiteBalance is { } whiteBalance) steps.Add(new WhiteBalanceStep(whiteBalance));
            if (Deblur) steps.Add(new DeblurStep(Blend: DeblurBlend));
            if (GradientCorrection) steps.Add(new GradientCorrectionStep());
            if (!SplitStars)
            {
                if (Denoise) steps.Add(new DenoiseFrameStep(Blend: DenoiseBlend, Variant: DenoiseVariant));
                return steps.ToImmutable();
            }
            steps.Add(new RemoveStarsStep(SplitMode: SplitMode));
            if (StellarSharpen) steps.Add(new SharpenStarsStep(Blend: StellarBlend));
            if (DeconvolveStarless) steps.Add(new DeconvolveStarlessStep(Blend: DeconvolveBlend));
            if (Denoise) steps.Add(new DenoiseStarlessStep(Blend: DenoiseBlend, Variant: DenoiseVariant));
            return steps.ToImmutable();
        }
    }

    /// <summary>SCNR on the stars plate and the recombine that ends the split program; empty for the
    /// whole-frame program, whose last step already produced the result.</summary>
    public ImmutableArray<SharpenStep> CompositeSteps
    {
        get
        {
            if (!SplitStars)
            {
                return [];
            }
            var steps = ImmutableArray.CreateBuilder<SharpenStep>(2);
            if (Scnr != ScnrMode.None) steps.Add(new ScnrStarsStep(Mode: Scnr, Amount: ScnrAmount));
            if (Recombine) steps.Add(new RecombineStep(Mode: RecombineMode));
            return steps.ToImmutable();
        }
    }

    /// <summary>The whole program, plates then composite.</summary>
    public ImmutableArray<SharpenStep> ToSteps() => [.. PlateSteps, .. CompositeSteps];
}

/// <summary>
/// Inputs to <see cref="SharpenPipeline.ProcessAsync"/>. The pipeline runs
/// <paramref name="Steps"/> in declared order, so the request <i>is</i> the
/// program: callers compose the workflow they want by choosing which
/// <see cref="SharpenStep"/> records to include and in what order.
/// </summary>
/// <param name="Source">Linear-units source image (typically a freshly-
/// loaded calibrated stack). The pipeline reads but never mutates this.</param>
/// <param name="Steps">Ordered program of steps to run. <see cref="SharpenRequest.Canonical"/>
/// returns Frank Sackenheim's gradient -> stars -> detail -> stretch order.</param>
/// <param name="KeepIntermediates">Which intermediate plates to retain on the
/// returned <see cref="SharpenResult"/>. Default <see cref="SharpenIntermediates.All"/>
/// preserves backwards-compatible behaviour -- every plate is exposed. Set
/// to <see cref="SharpenIntermediates.None"/> for the canonical "just give
/// me the composite" path (drops peak memory from ~8 plates to ~3), or to
/// <see cref="SharpenIntermediates.StarsAndStarlessLineage"/> when a caller
/// wants per-plate outputs (e.g. dual-stretch TIFF export) without paying
/// for the gradient-corrected plate.</param>
/// <param name="Coverage">The master's coverage plane on <paramref name="Source"/>'s grid (cropped as the source was), or
/// null: the denoise steps hand it to the denoiser (<see cref="IDenoiseEnhancer.EnhanceWithCoverageAsync"/>), so TianWen's
/// own holds its moves to each pixel's noise where the stack is thin (#2652). No other step reads it, and the pipeline
/// never releases it.</param>
/// <param name="Wcs">The plate solution of <paramref name="Source"/> on its own grid (a cropped source's, cropped with it), or
/// null: the remove-stars step reads the frame's catalogue scene from it for a star remover that reads catalogue planes
/// (R16, <see cref="IStarRemover.TakesCatalogue"/>, #2722), as <c>image remove-stars</c> does. Without it such a remover is fed
/// blank planes, as for an unsolved frame. No other step reads it.</param>
public sealed record SharpenRequest(Image Source, ImmutableArray<SharpenStep> Steps, SharpenIntermediates KeepIntermediates = SharpenIntermediates.All,
    Image? Coverage = null, WCS? Wcs = null)
{
    /// <summary>The split program with EVERY role, per Frank Sackenheim: gradient correction, remove
    /// stars, sharpen stars, deconvolve starless, denoise starless, recombine, all at default blend. A
    /// named shape for a caller that has every role (tests, a custom pipeline); a host running the
    /// canonical enhance asks <see cref="SharpenPipeline.CanonicalProgram"/> instead, which drops what
    /// nothing serves.</summary>
    public static SharpenRequest Canonical(Image source)
        => new(source, LinearEnhanceProgram.For(EnhanceCapabilities.AllRoles(deblur: false)).ToSteps());

    /// <summary>
    /// BlurX-first split program for the RC-Astro / PixInsight OSC flow: full-image
    /// deblur (BlurXTerminator) -&gt; gradient correction -&gt; remove stars -&gt;
    /// denoise the starless plate + SCNR the stars plate -&gt; recombine. There is
    /// NO stellar sharpener (BlurX already tightened the stars) and NO baked
    /// stretch -- the output is a LINEAR master to be stretched downstream, just
    /// like <see cref="Canonical"/>. A named shape like <see cref="Canonical"/>;
    /// <see cref="SharpenPipeline.CanonicalProgram"/> picks it when a deblurrer serves.
    /// </summary>
    public static SharpenRequest DeblurFirst(Image source)
        => new(source, LinearEnhanceProgram.For(EnhanceCapabilities.AllRoles(deblur: true)).ToSteps());
}

/// <summary>
/// How <see cref="RemoveStarsStep.SplitMode"/> derives the stars-only plate
/// and how <see cref="RecombineStep.Mode"/> reassembles the final output.
/// </summary>
public enum RecombineMode
{
    /// <summary>
    /// Split: <c>StarsOnly = max(Source - Starless, 0)</c>;
    /// Recombine: <c>Final = SharpenedStars + DenoisedStarless</c>.
    /// Physically correct in linear-light photon space -- two light sources
    /// sum on the sensor. Default since <see cref="IImageEnhancer"/> works
    /// linear in / linear out.
    /// </summary>
    Additive = 0,

    /// <summary>
    /// Split: <c>StarsOnly = unscreen(Source, Starless) = 1 - (1-Source)/(1-Starless)</c>;
    /// Recombine: <c>Final = screen(bg, fg) = 1 - (1-bg) * (1-fg)</c>.
    /// Matches the stretched-space identity NAFNet star-removers were
    /// trained against. Use when callers pass pre-stretched data or want
    /// to round-trip through the network's training identity.
    /// </summary>
    Screen = 1,
}

/// <summary>
/// Output of <see cref="SharpenPipeline.ProcessAsync"/>. Each property is
/// non-null iff the corresponding step ran. The caller owns disposal of
/// every returned image -- call <see cref="Image.Release"/> on each when
/// done.
/// </summary>
/// <param name="Final">Composite result. Present iff the request included
/// a <see cref="RecombineStep"/>.</param>
/// <param name="Starless">Star-removal output. Present iff the request
/// included a <see cref="RemoveStarsStep"/>.</param>
/// <param name="StarsOnly">Source minus Starless (additive) or
/// <c>unscreen(source, starless)</c> (screen). Present iff the request
/// included a <see cref="RemoveStarsStep"/>. May be the SCNR-mutated plate
/// when a <see cref="ScnrStarsStep"/> ran without a preceding
/// <see cref="SharpenStarsStep"/>.</param>
/// <param name="SharpenedStars">Stellar sharpener output of
/// <paramref name="StarsOnly"/> (possibly SCNR-mutated afterwards if a
/// <see cref="ScnrStarsStep"/> followed). Present iff the request included
/// a <see cref="SharpenStarsStep"/>.</param>
/// <param name="DeconvolvedStarless">Non-stellar deconvolver output of
/// <paramref name="Starless"/>. Present iff the request included a
/// <see cref="DeconvolveStarlessStep"/>.</param>
/// <param name="DenoisedStarless">Denoiser output of the post-deconv
/// starless plate (or the raw <paramref name="Starless"/> when no
/// deconv step preceded). Present iff the request included a
/// <see cref="DenoiseStarlessStep"/>.</param>
/// <param name="GradientCorrected">Background-gradient-corrected plate
/// produced by <see cref="GradientCorrectionStep"/>. Replaces the
/// original source for downstream steps that read it. Present iff the
/// request included a <see cref="GradientCorrectionStep"/>.</param>
/// <param name="InputNoise">Per-channel σ of the input image as measured
/// by <see cref="Image.EstimateNoiseProfile"/> (MAD × 1.4826, unit-scaled).
/// Always populated. Default <see cref="ImmutableArray{T}.Empty"/> only on
/// the mostly-empty failure return; success paths always have at least
/// 1 (mono) or 3 (RGB) entries.</param>
/// <param name="FinalNoise">Per-channel σ of the most-processed LINEAR
/// plate (denoised > deconvolved > raw starless), NOT the recombined
/// composite. Pairs with <paramref name="InputNoise"/> for an apples-to-
/// apples linear-domain "AI removed X% noise" delta -- the composite is
/// excluded because <c>--dual-stretch</c> renders it in stretched space,
/// which would conflate AI noise reduction with histogram redistribution.</param>
/// <param name="AppliedWhiteBalance">The white balance a <see cref="WhiteBalanceStep"/> multiplied into the source, as every
/// returned plate's metadata records it (<see cref="ColourCalibration.Applied"/>), or null when the run applied none. A host
/// shows the plates with no white balance of its own when it is set.</param>
/// <param name="ModelRangeDivisor">What the pipeline divided its input by for the models (a unit-referred master with a lifted star,
/// #2504), 1 where it divided nothing. The plates are on [0, 1]; a writer of a linear result multiplies them back by it
/// (<see cref="Image.BackOnTheScaleOfAnEnhanceOf"/>), a stretched result stays as it is.</param>
public sealed record SharpenResult(
    Image? Final,
    Image? Starless,
    Image? StarsOnly,
    Image? SharpenedStars,
    Image? DeconvolvedStarless,
    Image? DenoisedStarless,
    Image? GradientCorrected = null,
    ImmutableArray<float> InputNoise = default,
    ImmutableArray<float> FinalNoise = default,
    ColourCalibration? AppliedWhiteBalance = null,
    float ModelRangeDivisor = 1f);

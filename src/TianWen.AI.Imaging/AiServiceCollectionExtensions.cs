using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using TianWen.AI.Imaging.GraXpert;
using TianWen.AI.Imaging.Onnx;
using TianWen.Lib.Extensions;
using TianWen.Lib.Imaging.BackgroundExtraction;
using TianWen.Lib.Imaging.Enhancement;

namespace TianWen.AI.Imaging;

/// <summary>
/// Extension methods that register TianWen's own <see cref="IImageEnhancer"/> implementations into a
/// service collection. Consumers (CLI, server, viewer composition roots) call <see cref="AddTianWenAi"/>
/// from their DI setup, usually through <c>AddRcAstroAi()</c>, which layers the RC-Astro roles on top;
/// <see cref="TianWen.Lib"/> stays free of any ONNX Runtime dependency.
/// </summary>
public static class AiServiceCollectionExtensions
{
    /// <summary>
    /// Registers the enhancers TianWen ships itself, plus supporting infrastructure, as singletons.
    /// Idempotent: repeated calls are no-ops (uses <c>TryAdd*</c> under the hood) so composition
    /// roots can safely call this from multiple places.
    /// </summary>
    /// <remarks>
    /// Registers:
    /// <list type="bullet">
    /// <item><see cref="IModelResolver"/> -> <see cref="ModelResolver"/> (default search paths).</item>
    /// <item><see cref="IPsfEstimator"/> -> <see cref="HfdPsfEstimator"/> (whole-image scalar via FindStarsAsync).</item>
    /// <item><see cref="IDenoiseEnhancer"/> -> <see cref="N2nDenoiser"/>, the in-house OSC model; it
    /// declines mono input through <see cref="IEnhancerAvailability"/>, so the canonical program simply
    /// leaves the denoise out there.</item>
    /// <item><see cref="IStarRemover"/> -> <see cref="TianWenStarRemover"/>, R22 half's seed 0, for mono and colour
    /// input alike; it serves only where its weights and their contract are found.</item>
    /// <item><see cref="IGradientCorrector"/> -> <see cref="FallbackGradientCorrector"/>: <see cref="GraXpertBackgroundExtractor"/>
    /// (GraXpert BGE) when its weights are installed, else the classical <see cref="ClassicalBackgroundExtractor"/>,
    /// which is also registered as <see cref="IBackgroundExtractor"/> in its own right.</item>
    /// <item><see cref="SharpenPipeline"/>, the orchestrator.</item>
    /// </list>
    /// <para><b>No stellar sharpener or starless deconvolver is registered here</b>: TianWen has no model
    /// for those roles yet (the SETI Astro ones went with the SAS tier on 2026-09-26, whose licence
    /// allows use only within SASpro). <c>AddRcAstroAi()</c> serves them where RC-Astro is licensed,
    /// and <see cref="SharpenPipeline.CanonicalProgram"/> leaves them out where nothing does. An
    /// in-house model for a role arrives as one more registration here, as the star remover did on
    /// 2026-12-03.</para>
    /// </remarks>
    public static IServiceCollection AddTianWenAi(this IServiceCollection services)
    {
        services.TryAddSingleton<IModelResolver, ModelResolver>();
        services.TryAddSingleton<IPsfEstimator, HfdPsfEstimator>();
        services.TryAddSingleton<IDenoiseEnhancer>(sp => new N2nDenoiser(
            sp.GetRequiredService<IModelResolver>(),
            sp.GetService<ILogger<N2nDenoiser>>()));
        // TianWen's own deconvolver is the whole-frame deblur, and it serves only a run that names it and states its
        // kernel (OnnxTianWenDeconvolver.CanServe), so registering it changes nothing for any other run.
        services.TryAddSingleton<IImageDeblurrer>(sp => new OnnxTianWenDeconvolver(
            sp.GetRequiredService<IModelResolver>(),
            sp.GetService<ILogger<OnnxTianWenDeconvolver>>()));
        // TianWen's own star remover, R22 half's seed 0 (R9c's, then R7's of 2026-12-03, before it). Opened on first use, so
        // registering it reads nothing; a host whose install lacks the weights answers that it cannot serve, and the program
        // stays whole-frame there.
        services.TryAddSingleton<IStarRemover>(sp => new TianWenStarRemover(
            sp.GetRequiredService<IModelResolver>(),
            sp.GetService<ILogger<TianWenStarRemover>>()));
        // Gradient correction is the one role with an AI-free implementation in TianWen.Lib, so a missing
        // GraXpert install degrades to it instead of to a missing-model failure.
        services.TryAddSingleton<GraXpertBackgroundExtractor>();
        services.AddClassicalBackgroundExtractor();
        services.TryAddSingleton<IGradientCorrector>(sp => new FallbackGradientCorrector(
            sp.GetRequiredService<IModelResolver>(),
            sp.GetRequiredService<GraXpertBackgroundExtractor>(),
            sp.GetRequiredService<ClassicalBackgroundExtractor>(),
            sp.GetService<ILogger<FallbackGradientCorrector>>()));
        // The orchestrator lives in TianWen.Lib (zero-AI dep) but consumers
        // will want both wired together; register it here so a single
        // AddTianWenAi() call sets up the whole sharpen flow.
        services.TryAddSingleton<SharpenPipeline>();
        return services;
    }
}

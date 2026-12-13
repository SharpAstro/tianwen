using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using TianWen.AI.Inference;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Degradation;
using TianWen.Lib.Imaging.Enhancement;

namespace TianWen.AI.Imaging.Onnx;

/// <summary>
/// The in-house denoiser for one-shot-colour stacked masters: a 0.81 M-parameter UNet conditioned on a
/// per-pixel noise plane, trained on injected pairs (a master plus noise drawn at a known depth as the
/// input, the master itself as the target).
/// </summary>
/// <remarks>
/// <para><b>Provenance, stated because it changes how to treat this model.</b> The shipped weights are
/// <c>convmapb_s2</c>, seed 2 of E16b's arm (<c>docs/plans/denoiser-training.md</c>, "E16b's result"):
/// E16a's recipe on the recipe-3 store, the noise injected per channel on each master's own recorded
/// calibration and shaped by its integration, plus 45 bright cells. They replaced <c>e2_wide_s2</c> on
/// 2026-10-01, which took the tile's scalar sigma and was never shown a bright level being cleaned.
/// The seed is the one nearest its arm's mean on the two registered primary measures, not the best of
/// four, so the arm's published numbers describe what ships; the arm effect cleared its seed spread on
/// every field that carries it.</para>
///
/// <para><b>What it does that the model it replaced did not</b>, at full strength against half B on the
/// E16b eval (14 fields): it CLEANS a bright level, where every earlier model left one as it came or
/// worse. The finest-band error left at level 0.45-0.60 is 0.743 against the E16b control's 0.907 and
/// E16a's 0.947, and 0.862 at 0.60 and up, while <c>e2_wide_s2</c> left 1.36 and 2.05 (it added error
/// there); bright detail is kept at 0.991 and 1.000 against 0.849 and 0.844. On the densest cells of
/// the Sgr Star Cloud it keeps 0.999 of the unresolved stars' amplitude and 0.992 of their grain, where
/// <c>e2_wide_s2</c> kept 0.790 and 0.875, and in the NGC 362 core it moves no channel's level (that
/// one put red at 1.012 of half B's level against its input's 0.998, and more pixels toward clipping).
/// It removes somewhat less noise at full strength (22.6
/// percent on the eval's mean against 24.5), because its planes are calibrated to the noise it is
/// actually fed.</para>
///
/// <para><b>The plane is the runner's to compute</b> (<see cref="N2nLinearRunner"/>'s remarks): one
/// calibration per channel from the frame itself, then each chunk's plane from the tile the net is fed,
/// exactly as the eval's planes were made. A frame whose noise cannot be estimated (no 32 px block free
/// of the canvas ring) is refused rather than guessed at.</para>
///
/// <para><b>It loads only against its contract</b> (#824): <c>tianwen_denoise_osc_convmapb_s2.contract.json</c>, beside
/// the weights, states the file's SHA-256, the graph's inputs and output, the domain the graph was trained in
/// (MTF-stretched, per-channel median 0.25) and the plane's units, and the first use refuses with a message naming every
/// mismatch against the weights, the graph or what <see cref="N2nLinearRunner"/> feeds (<see cref="ModelContract"/>). A
/// missing sidecar is a refusal too. The 100x domain skew this model once ran with is a mismatch of exactly this kind.</para>
///
/// <para><b>Domain semantics: linear in, linear out, the exporter's stretch in between.</b> The
/// contract at this boundary is a linear <c>[0, 1]</c> frame, the one every enhancer here takes, and
/// the net itself works in the MTF-stretched domain: every training tile was stored
/// after <see cref="ChunkedNafnetRunner.ApplyInputStretch"/>, so <see cref="N2nLinearRunner"/>
/// applies that call to the whole frame, runs, and inverts it before blending. Until 2026-09-02 the
/// runner fed the frame verbatim on the belief that the tiles were linear, which put a real master
/// about 100x below its training band; the measurement that settled it is in the runner's remarks.
/// The output is linear, so it chains with other linear-domain processing.</para>
///
/// <para><b>One-shot-colour only.</b> Every training session was OSC, so a mono input is rejected
/// rather than tiled across the three input slots: that would feed it a distribution nobody has
/// measured it on, and there is no mono weight bundle to fall back to.</para>
///
/// <para><b>The default local <see cref="IDenoiseEnhancer"/> since 2026-09-26</b>, when the SETI Astro
/// tier it was once opt-in beside was removed (its licence allows use only within SASpro).
/// <c>AddTianWenAi()</c> registers it, and <c>AddRcAstroAi()</c> makes it the fallback behind
/// NoiseXTerminator. It declines mono through <see cref="IEnhancerAvailability"/>, so the canonical
/// program leaves the denoise out there instead of failing.</para>
///
/// <para>Session lifecycle: one lazily-created <see cref="InferenceSession"/>, cached for the
/// lifetime of the instance and released on <see cref="Dispose"/>.</para>
/// </remarks>
public sealed class N2nDenoiser(
    IModelResolver modelResolver,
    ILogger<N2nDenoiser>? logger = null,
    float defaultStrength = 1.0f,
    int overlap = 64,
    double maxMoveInSigmas = N2nLinearRunner.MaxMoveInSigmas,
    int views = N2nDenoiser.DefaultViews)
    : IDenoiseEnhancer, IEnhancerAvailability, IDisposable
{
    /// <summary>
    /// The views of each chunk the net sees when none are asked for: its four quarter turns, their outputs turned back and
    /// averaged (<see cref="N2nLinearRunner.Run"/>). Measured by E17 (#2647, <c>docs/plans/denoiser-training.md</c>, "E17")
    /// on the shipped weights over E16b's eval: against one view, four leave less error at every level and band, most at
    /// the coarse band on bright nebula, keep the same detail and spend the same on stars; two (the mirror) gain under
    /// half as much, and eight no more than four. Adopted at the owner's word ("apply fixes as identified", 2026-12-05),
    /// not by E17's registered rule, which read two views only. Four views take about four times the inference.
    /// </summary>
    public const int DefaultViews = 4;

    /// <summary>
    /// The shipped weights. The <c>convmapb_s2</c> segment is deliberate: the checkpoint identity is
    /// part of what this model is (see the provenance note on the class), so a retrain gets a new
    /// file name rather than silently replacing this one under the same one. That rule was honoured
    /// on 2026-09-06, when this stopped being <c>tianwen_denoise_osc_v19d.onnx</c>, and on 2026-10-01,
    /// when it stopped being <c>tianwen_denoise_osc_e2wide_s2.onnx</c>; the old weights are one
    /// <c>git show</c> away, and the seam probe's model-directory override exists to compare two
    /// checkpoints on one frame without swapping the file back.
    /// </summary>
    public const string ModelFileName = "tianwen_denoise_osc_convmapb_s2.onnx";

    /// <summary>One-shot-colour only: the graph takes red, green and blue, and a mono frame is refused.</summary>
    private const int ColourChannels = 3;

    private readonly System.Threading.Lock _gate = new(); // serializes lazy InferenceSession creation and Dispose; session build is a one-time cold path, not a hot-path hand-off
    private InferenceSession? _session;
    private bool _disposed;
    // Set with the session, under _gate, from the model's contract (ModelContract.StretchWellCovered).
    private bool _wellCoveredStretch;

    /// <summary>The name carries the model's file: a retrain is a new file (its contract), so it is a new name, and a
    /// step's key, which holds what served it (<c>SharpenPipeline.DescribeRoles</c>), is then a new key. The views
    /// (<c>x4</c>), the noise bound (#1708) and the level restore are in it too, since each changes the pixels for the same
    /// settings: <c>linear level</c> is <see cref="N2nLevelRestore.Pedestal"/>, adopted 2026-12-07 (#2652, the remarks on
    /// <see cref="N2nLinearRunner.RestoreLevel"/>), so no step stored under the stretched restore is reused. It fits the
    /// <c>ENHDENOI</c> header card whole (<c>EnhanceOperation.MaxCardText</c>, 68 characters; 64 at the defaults), which
    /// says what served the step wherever the file goes: the file's name already says TianWen, denoise and one-shot
    /// colour.</summary>
    public string Name => $"{ModelFileName} x{views}, bound {maxMoveInSigmas:0.##}x, linear level";

    // The restore Name words as "linear level": the two change together, or a stored step is reused for other pixels.
    private const N2nLevelRestore LevelRestore = N2nLevelRestore.Pedestal;

    /// <summary>
    /// Serves 3-channel input whose weights resolve with a contract beside them, and nothing else: a mono
    /// frame is refused by design (one-shot-colour model, no mono bundle), a checkout without the weights
    /// (or with an LFS pointer stub) has nothing to run, and weights with no contract are refused at load
    /// (#824), so the canonical program leaves the denoise out rather than failing the whole enhance on it.
    /// Answered by file probes, never a session build or a hash, so the canonical program can ask it
    /// before any inference; a contract that is PRESENT but wrong still refuses loudly at first use, since
    /// that is a broken install, not a capability this host lacks.
    /// </summary>
    public bool CanServe(int channelCount, EnhanceOptions options)
        => channelCount == ColourChannels
            && modelResolver.TryResolve(ModelFileName, out var modelPath)
            && modelPath is { } path
            && File.Exists(ModelContract.PathBeside(path));

    public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
        => EnhanceAsync(input, defaultStrength, cancellationToken);

    /// <summary>
    /// The variant axis names weight bundles (Default / Lite / Walking) and there is exactly one
    /// bundle here, so anything but <see cref="DenoiseVariant.Default"/> is refused
    /// instead of being quietly ignored -- a caller asking for Lite should learn it is not on offer.
    /// </summary>
    public Task<Image> EnhanceAsync(Image input, DenoiseVariant variant, CancellationToken cancellationToken = default)
        => variant is DenoiseVariant.Default
            ? EnhanceAsync(input, defaultStrength, cancellationToken)
            : throw RefuseVariant(variant);

    /// <summary>
    /// The pipeline path (<c>SharpenPipeline</c>'s denoise step calls this overload). The one
    /// tuning knob this model reads is <see cref="EnhanceTuning.DenoiseStrength"/>, which maps
    /// onto the blend dial -- the same "how much denoising" the user meant when they set it for
    /// RC's <c>nxt --dn</c>. <paramref name="progress"/> is dropped: chunked ORT inference has no
    /// sub-step stream, so the pipeline's own step-boundary ticks are the progress.
    /// </summary>
    public Task<Image> EnhanceAsync(Image input, DenoiseVariant variant, EnhanceOptions options, IProgress<float>? progress = null, CancellationToken cancellationToken = default)
        => variant is DenoiseVariant.Default
            ? EnhanceAsync(input, options.Tuning?.DenoiseStrength ?? defaultStrength, cancellationToken)
            : throw RefuseVariant(variant);

    /// <summary>The pipeline path with the master's coverage plane (#2652): the bound reads each pixel's noise from it
    /// (<see cref="EnhanceAsync(Image, float, Image?, CancellationToken)"/>).</summary>
    public Task<Image> EnhanceWithCoverageAsync(Image input, Image coverage, DenoiseVariant variant, EnhanceOptions options,
        IProgress<float>? progress = null, CancellationToken cancellationToken = default)
        => variant is DenoiseVariant.Default
            ? EnhanceAsync(input, options.Tuning?.DenoiseStrength ?? defaultStrength, coverage, cancellationToken)
            : throw RefuseVariant(variant);

    private static ArgumentOutOfRangeException RefuseVariant(DenoiseVariant variant) => new(
        nameof(variant), variant,
        $"{nameof(N2nDenoiser)} ships a single weight bundle; only {nameof(DenoiseVariant.Default)} is available.");

    /// <summary>
    /// Denoise and blend the result back toward the input.
    /// </summary>
    /// <param name="strength">In <c>(0, 1]</c>. The output is
    /// <c>input + strength * (denoised - input)</c>: 1.0 is the model's full opinion, and lower
    /// values walk back toward the untouched input along a straight line.
    /// <para>This is deliberately the blend and not the model's own conditioning dial, which was
    /// measured and rejected: see the remarks on <see cref="N2nLinearRunner"/> for the three
    /// reasons, of which the disqualifying one is that fabricated point sources RISE as that dial
    /// is turned down.</para>
    /// </param>
    public Task<Image> EnhanceAsync(Image input, float strength, CancellationToken cancellationToken = default)
        => EnhanceAsync(input, strength, coverage: null, cancellationToken);

    /// <summary>
    /// <see cref="EnhanceAsync(Image, float, CancellationToken)"/> with the master's coverage plane, on the input's own
    /// grid: the noise bound then takes each pixel's noise as the frame's scaled by its coverage
    /// (<see cref="N2nLinearRunner.CoverageNoiseScales"/>, #2652), so a corner few frames reached is held to its own,
    /// larger noise instead of the full stack's. A null coverage is the plain call. The net is fed the same either way.
    /// </summary>
    /// <param name="input">Source image, linear, normalised to about [0, 1].</param>
    /// <param name="strength">In (0, 1], the blend toward the denoised result.</param>
    /// <param name="coverage">The coverage plane (<c>IntegrationFitsWriter.TryReadCoverageMap</c>), cropped as the input
    /// was, or null.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    public async Task<Image> EnhanceAsync(Image input, float strength, Image? coverage, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(input);
        if (!float.IsFinite(strength) || strength <= 0f || strength > 1f)
        {
            throw new ArgumentOutOfRangeException(
                nameof(strength), strength, "strength must lie in (0, 1]; it is a blend fraction toward the denoised result.");
        }
        if (input.ChannelCount != ColourChannels)
        {
            throw new NotSupportedException(
                $"{nameof(N2nDenoiser)} is a one-shot-colour model and requires 3 channels, got {input.ChannelCount}. " +
                "It has no mono weight bundle; a mono frame is denoised by RC-Astro NoiseXTerminator or not at all.");
        }
        // The trainer fed tiles normalised by Image.ModelInputDivisor (the one rule, #2736), so anything far outside
        // [0, 1] is a miscalibrated input (raw camera ADU being the usual case) rather than a
        // frame this model can be expected to handle. A 1.5 tolerance, because enhanced masters can
        // overshoot slightly above 1.
        if (input.MaxValue > 1.5f)
        {
            throw new ArgumentException(
                $"{nameof(N2nDenoiser)} requires input normalised to ~[0, 1], got MaxValue={input.MaxValue}. " +
                "Use AstroImageDocument.AdoptImageAsync or Image.ScaleFloatValuesToUnitInPlace first.",
                nameof(input));
        }

        return await Task.Run(() => RunPipeline(input, strength, coverage, cancellationToken), cancellationToken);
    }

    private Image RunPipeline(Image input, float strength, Image? coverage, CancellationToken ct)
    {
        var (channels, srcW, srcH) = input.Shape;
        var session = AcquireSession();
        // The graph's inputs say which conditioning it takes: a per-pixel plane (E16's, the shipped weights since
        // 2026-10) or the tile's scalar sigma computed in-graph (every model before it).
        N2nRunResult result;
        if (OnnxIoNames.IsImagePlusPlane(session))
        {
            var (imageInput, planeInput, output) = OnnxIoNames.ImagePlusPlane(session);
            result = N2nLinearRunner.Run(input, session, imageInput, null, planeInput, output, blend: strength, overlap: overlap,
                views: views, ct: ct, maxMoveInSigmas: maxMoveInSigmas, coverage: coverage, levelRestore: LevelRestore,
                wellCoveredStretch: _wellCoveredStretch);
        }
        else
        {
            var (imageInput, strengthInput, output) = OnnxIoNames.ImagePlusScalar(session);
            result = N2nLinearRunner.Run(input, session, imageInput, strengthInput, null, output, blend: strength, overlap: overlap,
                views: views, ct: ct, maxMoveInSigmas: maxMoveInSigmas, coverage: coverage, levelRestore: LevelRestore,
                wellCoveredStretch: _wellCoveredStretch);
        }

        var megapixels = (channels * srcW * (double)srcH) / 1_000_000.0;
        var throughputMpps = result.TotalMs > 0 ? megapixels * 1000.0 / result.TotalMs : 0.0;
        logger?.LogInformation(
            "N2nDenoiser.EnhanceAsync: {Model} {W}x{H}x{C} strength={Strength} tile={Tile} overlap={Overlap} views={Views} chunks={Chunks} " +
            "stretch={Stretched} ({StretchMs}ms) prep={Prep}ms infer={Infer}ms stitch={Stitch}ms unstretch+blend={Unstretch}ms " +
            "throughput={Mpps:F2} Mp/s total={Total}ms level-restore |offset| median={OffsetMedian:E2} max={OffsetMax:E2} " +
            "held to {MaxSigmas}x own noise ({NoiseFrom}): {Bound}",
            ModelFileName, srcW, srcH, channels, strength, result.TileSize, overlap, views, result.ChunkCount,
            result.StretchApplied, result.StretchMs, result.PrepMs, result.InferMs, result.StitchMs, result.UnstretchMs,
            throughputMpps, result.TotalMs, result.LevelOffsetMedianAbs, result.LevelOffsetMaxAbs,
            maxMoveInSigmas,
            coverage is null ? "the frame's" : "the frame's, scaled by coverage",
            result.BoundPixels is { } held ? $"{held} channel-pixels" : "bound off (no noise estimate)");

        return result.Output;
    }

    private InferenceSession AcquireSession()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _session ??= OpenSession();
            return _session;
        }
    }

    /// <summary>
    /// Builds the session for the resolved weights, and only against the contract beside them. The contract is read
    /// first (an absent or unreadable one refuses before a session is built) and checked once the graph is open; a
    /// session that fails its contract is disposed and never kept. A refusal is logged here as well as thrown, so it
    /// reaches the log whatever the caller does with the exception.
    /// </summary>
    private InferenceSession OpenSession()
    {
        var modelPath = modelResolver.Resolve(ModelFileName);
        logger?.LogInformation("N2nDenoiser: loading {Model} from {Path}", ModelFileName, modelPath);
        try
        {
            var contract = ModelContract.LoadBeside(modelPath);
            using var options = ExecutionProviderResolver.CreateSessionOptions(deviceId: 0, logger: logger);
            var session = new InferenceSession(modelPath, options);
            // The stretch area is the model's own (its contract), as the star remover takes its black point: the runner can
            // measure either way, and a model is fed the way it was trained.
            var wellCovered = contract.StretchWellCovered == true;
            var problems = contract.Check(modelPath, Feed(OnnxIoNames.IsImagePlusPlane(session)) with { StretchWellCovered = wellCovered },
                ModelGraph.From(session));
            if (problems.Length > 0)
            {
                session.Dispose();
                throw ModelContractException.Refused(ModelFileName, ModelContract.PathBeside(modelPath), problems);
            }
            logger?.LogInformation(
                "N2nDenoiser: {Model} matches its contract (v{Version}, domain {Domain}, weights {Sha}, stretch measured {Area})",
                ModelFileName, contract.ContractVersion, contract.Domain, contract.OnnxSha256,
                wellCovered ? "over the well-covered area" : "over every covered pixel");
            _wellCoveredStretch = wellCovered;
            return session;
        }
        catch (ModelContractException e)
        {
            logger?.LogError(e, "N2nDenoiser: {Model} refused by its contract", ModelFileName);
            throw;
        }
    }

    /// <summary>
    /// What this runner feeds the graph, from its own constants and never from the contract it is checked against: the
    /// frame MTF-stretched to <see cref="AiNafnetInputs.TargetMedian"/> (the exporter's stretch, which
    /// <see cref="N2nLinearRunner"/> applies), as <see cref="ColourChannels"/> channels, and beside it the graph's second
    /// input: a per-pixel plane in <see cref="StretchedNoise.PlaneScale"/> units where the graph takes one
    /// (<paramref name="planeConditioned"/>, <see cref="OnnxIoNames.IsImagePlusPlane"/>), else the scalar strength. A change
    /// to any of these without a re-export, or a re-export without the change, is a contract mismatch at load.
    /// </summary>
    internal static ModelFeed Feed(bool planeConditioned) => new(
        ModelDomain.MtfStretched,
        AiNafnetInputs.TargetMedian,
        planeConditioned
            ? [new ModelFeedInput(ModelRoles.Image, ColourChannels), new ModelFeedInput(ModelRoles.Plane, 1, StretchedNoise.PlaneScale)]
            : [new ModelFeedInput(ModelRoles.Image, ColourChannels), new ModelFeedInput(ModelRoles.Strength, null)]);

    public void Dispose()
    {
        lock (_gate)
        {
            _session?.Dispose();
            _session = null;
            _disposed = true;
        }
    }
}

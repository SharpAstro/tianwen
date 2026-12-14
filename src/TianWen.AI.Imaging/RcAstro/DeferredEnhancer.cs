using System;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;

namespace TianWen.AI.Imaging.RcAstro
{
    /// <summary>
    /// Wraps one role's backend choice so it is made on the FIRST actual enhancement call (or the first
    /// <see cref="IEnhancerAvailability.CanServe"/>, which the canonical program asks right before it
    /// runs), not at DI registration or service resolution. This keeps the (blocking,
    /// subprocess-backed) license probe off the construction path entirely: building the service
    /// provider -- even resolving the enhancer / <c>SharpenPipeline</c> -- spawns no <c>rc-astro</c>
    /// process. A granted licence is cached in <c>RcAstroCli</c>; a refusal is asked again on the next call.
    /// </summary>
    /// <remarks>
    /// The choice, in order: RC-Astro when its product is licensed; else TianWen's own model where
    /// the role has one (<paramref name="inHouseFactory"/>: the denoise role's N2N, the star remover's
    /// R22h, the whole-frame deblur's deconvolver); else <paramref name="declinedFactory"/> where the role has a do-nothing
    /// stand-in (the deblurrer's passthrough); else nothing, and the role reports that it cannot
    /// serve, which is what keeps the canonical program from asking for it. There is no SETI Astro
    /// fallback any more: that tier was removed on 2026-09-26 (its model licence allows use only within
    /// SASpro).
    /// </remarks>
    internal abstract class DeferredEnhancer(
        IRcAstroCli cli,
        string productKey,
        string role,
        Func<IImageEnhancer> rcFactory,
        Func<IImageEnhancer>? inHouseFactory = null,
        Func<IImageEnhancer>? declinedFactory = null) : IEnhancerAvailability
    {
        private IImageEnhancer? _rc;
        private IImageEnhancer? _inHouse;
        private IImageEnhancer? _declined;

        // The backend instances are constructed lazily + memoized (stateless wrappers, so a lost race
        // just discards a duplicate). The DECISION is re-evaluated per call from EnhanceOptions.Backend
        // (see Resolve), so a caller can force RC-Astro for one enhance and Auto for the next.
        private IImageEnhancer Rc => Memoize(ref _rc, rcFactory);

        /// <summary>The in-house TianWen model for this role, or <c>null</c> where the role has none.</summary>
        private protected IImageEnhancer? InHouse => inHouseFactory is null ? null : Memoize(ref _inHouse, inHouseFactory);

        private IImageEnhancer? Declined => declinedFactory is null ? null : Memoize(ref _declined, declinedFactory);

        private static IImageEnhancer Memoize(ref IImageEnhancer? slot, Func<IImageEnhancer> factory)
        {
            var existing = slot;
            if (existing is not null)
            {
                return existing;
            }
            var candidate = factory();
            return Interlocked.CompareExchange(ref slot, candidate, null) ?? candidate;
        }

        /// <summary>
        /// Picks the backend for <paramref name="backend"/>: <see cref="EnhanceBackend.ForceRcAstro"/>
        /// -&gt; RC whenever the CLI binary is present (license gate skipped), else the in-house model;
        /// <see cref="EnhanceBackend.TianWen"/> -&gt; the in-house model where this role HAS one, and the
        /// Auto behaviour where it does not -- the same options record reaches every role in a pipeline
        /// run, so a role without an in-house lane must keep working rather than throw;
        /// <see cref="EnhanceBackend.Auto"/> -&gt; RC when present AND licensed, else the in-house model.
        /// Falls to the declined stand-in, or <c>null</c>, when none of those exists.
        /// </summary>
        private protected IImageEnhancer? Resolve(EnhanceBackend backend) => (backend switch
        {
            EnhanceBackend.ForceRcAstro => cli.IsAvailable ? Rc : InHouse,
            EnhanceBackend.TianWen when InHouse is { } inHouse => inHouse,
            _ => cli.IsAvailable && cli.IsLicensed(productKey) ? Rc : InHouse,
        }) ?? Declined;

        /// <summary>The backend for <paramref name="backend"/>, or a failure that names what would serve.</summary>
        private protected IImageEnhancer Require(EnhanceBackend backend)
            => Resolve(backend) ?? throw new InvalidOperationException(
                $"No backend serves {role}: RC-Astro '{productKey}' is not installed or not licensed, and TianWen has no model for this role yet.");

        /// <summary>Whether a backend serves an input of <paramref name="channelCount"/> channels under
        /// <paramref name="options"/>, deferring to that backend's own answer where it has one (the N2N
        /// model declines mono; the passthrough declines everything).</summary>
        public bool CanServe(int channelCount, EnhanceOptions options)
            => Resolve(options.Backend) is { } chosen
               && (chosen is not IEnhancerAvailability availability || availability.CanServe(channelCount, options));

        /// <summary>RC-Astro's own refusal, when <see cref="EnhanceBackend.Auto"/> asked for it and it was refused;
        /// a forced backend (<see cref="EnhanceBackend.TianWen"/>, <see cref="EnhanceBackend.ForceRcAstro"/>) asked
        /// for nothing it was refused.</summary>
        public string? Refusal(EnhanceOptions options)
            => options.Backend is EnhanceBackend.Auto && Resolve(options.Backend) != Rc && cli.LicenseRefusal(productKey) is { } refusal
                ? $"{Rc.Name}: {refusal}"
                : null;

        /// <summary>The Auto-resolved backend (used by <see cref="Name"/> and the param-less path).</summary>
        internal IImageEnhancer? Backend => Resolve(EnhanceBackend.Auto);

        public string Name => Backend?.Name ?? NoBackend;

        /// <summary>The name of the backend <paramref name="options"/> choose, which is the one that would run: an
        /// enhance step that states a backend is keyed by that backend's model, never by what Auto would pick (#2475).
        /// Like <see cref="Name"/> it can cost a licence probe, and only where the backend asked for is Auto.</summary>
        public string NameUnder(EnhanceOptions options) => Resolve(options.Backend)?.Name ?? NoBackend;

        /// <summary>Whose model <paramref name="options"/> choose: RC-Astro's, with its CLI's version, or TianWen's
        /// own. Null where nothing serves, and for the declined stand-in, which runs no model.</summary>
        public EnhancerOrigin? OriginUnder(EnhanceOptions options) => AnswerUnder(options)?.Origin;

        /// <summary>The name and the origin of the backend <paramref name="options"/> choose, from ONE resolution: it
        /// can cost a licence probe, and a refusal can flip between two asks, so the two are never asked apart.</summary>
        public EnhancerAnswer? AnswerUnder(EnhanceOptions options)
        {
            var chosen = Resolve(options.Backend);
            if (chosen is null)
            {
                return new EnhancerAnswer(NoBackend, null);
            }

            var origin = ReferenceEquals(chosen, _rc) ? new EnhancerOrigin(EnhancerOrigin.RcAstro, cli.CliVersion)
                : ReferenceEquals(chosen, _inHouse) ? new EnhancerOrigin(EnhancerOrigin.TianWen)
                : null;
            return new EnhancerAnswer(chosen.Name, origin, chosen is IStarRemover { TakesCatalogue: true });
        }

        private string NoBackend => $"{role} (no backend: RC-Astro '{productKey}' unavailable)";

        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
            => Require(EnhanceBackend.Auto).EnhanceAsync(input, cancellationToken);

        public Task<Image> EnhanceAsync(Image input, EnhanceOptions options, IProgress<float>? progress = null, CancellationToken cancellationToken = default)
            => Require(options.Backend).EnhanceAsync(input, options, progress, cancellationToken);
    }

    /// <summary>Deferred sxt -&gt; <see cref="IStarRemover"/> dispatcher: RC-Astro StarXTerminator where licensed, else
    /// TianWen's own remover (R22 half's seed 0, <c>TianWenStarRemover</c>), which <see cref="EnhanceBackend.TianWen"/> chooses
    /// outright. The split runs the backend this chooses and fills that one's plate (<see cref="ChooseFor"/>).</summary>
    internal sealed class DeferredStarRemover(IRcAstroCli cli, Func<IImageEnhancer> rcFactory, Func<IImageEnhancer>? inHouseFactory = null)
        : DeferredEnhancer(cli, "sxt", "star removal", rcFactory, inHouseFactory), IStarRemover
    {
        /// <summary>
        /// The backend <paramref name="options"/> choose, from one resolution, for the split to run and to ask about the dig
        /// fill: TianWen's own takes it, StarXTerminator never does. Under <see cref="EnhanceBackend.Auto"/> the choice is the
        /// licence's, and a refusal is asked again on every resolution, so the run and its dig fill must share this one.
        /// Throws, as a run would, when nothing serves.
        /// </summary>
        public IStarRemover ChooseFor(EnhanceOptions options) => Require(options.Backend) as IStarRemover ?? this;

        /// <summary>
        /// Whether the backend Auto resolves reads catalogue planes (R16): the in-house lane does where its model has a catalogue
        /// input, StarXTerminator never. A step's key asks this of the registered remover (<c>RemoveStarsOperation.Served</c>), so
        /// the dispatcher answers for what it would run, as <see cref="ChooseFor"/> does; never throws when nothing serves.
        /// </summary>
        public bool TakesCatalogue => Backend is IStarRemover { TakesCatalogue: true };
    }

    /// <summary>Deferred bxt -&gt; <see cref="INonStellarDeconvolver"/> dispatcher. RC-Astro only until
    /// TianWen's own deconvolver ships (deconvolver-training.md E7), which arrives as the in-house lane.</summary>
    internal sealed class DeferredNonStellarDeconvolver(IRcAstroCli cli, Func<IImageEnhancer> rcFactory)
        : DeferredEnhancer(cli, "bxt", "starless deconvolution", rcFactory), INonStellarDeconvolver
    {
    }

    /// <summary>Deferred bxt -&gt; <see cref="IImageDeblurrer"/> dispatcher (full-image deconvolution): BlurX where
    /// licensed, else TianWen's own deconvolver, which serves only <see cref="EnhanceBackend.TianWen"/> with a stated
    /// kernel and otherwise declines (it reports that it cannot serve and passes a frame through), so an unlicensed bxt
    /// under Auto still leaves the step out of the canonical program.</summary>
    internal sealed class DeferredDeblurrer(IRcAstroCli cli, Func<IImageEnhancer> rcFactory, Func<IImageEnhancer> inHouseFactory)
        : DeferredEnhancer(cli, "bxt", "whole-frame deblur", rcFactory, inHouseFactory), IImageDeblurrer
    {
    }

    /// <summary>
    /// Deferred nxt -&gt; <see cref="IDenoiseEnhancer"/> dispatcher: RC-Astro NoiseXTerminator where
    /// licensed, else the in-house N2N model (3-channel input), else nothing. <see cref="EnhanceBackend.TianWen"/>
    /// routes to the in-house model explicitly.
    /// </summary>
    internal sealed class DeferredDenoiser(IRcAstroCli cli, Func<IImageEnhancer> rcFactory, Func<IImageEnhancer>? inHouseFactory = null)
        : DeferredEnhancer(cli, "nxt", "denoise", rcFactory, inHouseFactory), IDenoiseEnhancer
    {
        public Task<Image> EnhanceAsync(Image input, DenoiseVariant variant, CancellationToken cancellationToken = default)
            => Require(EnhanceBackend.Auto) is IDenoiseEnhancer denoiser
                ? denoiser.EnhanceAsync(input, variant, cancellationToken)
                : EnhanceAsync(input, cancellationToken);

        public Task<Image> EnhanceAsync(Image input, DenoiseVariant variant, EnhanceOptions options, IProgress<float>? progress = null, CancellationToken cancellationToken = default)
            => Require(options.Backend) is IDenoiseEnhancer denoiser
                ? denoiser.EnhanceAsync(input, variant, options, progress, cancellationToken)
                : EnhanceAsync(input, options, progress, cancellationToken);

        /// <summary>The coverage handed on to whichever denoiser serves (#2652); one that reads none ignores it.</summary>
        public Task<Image> EnhanceWithCoverageAsync(Image input, Image coverage, DenoiseVariant variant, EnhanceOptions options,
            IProgress<float>? progress = null, CancellationToken cancellationToken = default)
            => Require(options.Backend) is IDenoiseEnhancer denoiser
                ? denoiser.EnhanceWithCoverageAsync(input, coverage, variant, options, progress, cancellationToken)
                : EnhanceAsync(input, options, progress, cancellationToken);
    }
}

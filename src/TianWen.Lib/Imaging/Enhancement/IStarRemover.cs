namespace TianWen.Lib.Imaging.Enhancement;

/// <summary>
/// Marker interface for image enhancers that produce a *starless* image from
/// the source -- the stars have been removed (in-painted to the local
/// background level) leaving only nebula / galaxy / dust / sky structure.
/// </summary>
/// <remarks>
/// <para>Used by the <see cref="SharpenPipeline"/> orchestrator (planned) to
/// split a frame into a starless plate and a stars-only plate
/// (<c>StarsOnly = Source - Starless</c>) so the stellar and non-stellar
/// components can be processed independently. Also useful standalone as a
/// "starless export" feature for users doing manual processing in tools like
/// PixInsight.</para>
///
/// <para>Implementations should accept any source colour space and produce
/// output in the same units (linear in -> linear out, stretched in ->
/// stretched out). The output's <i>units</i> match the input, but the
/// transformation applied is <i>not</i> a linear-domain function of the
/// input -- star removal globally rewrites the histogram (stellar pixels
/// collapse to the local nebula level). See docs/plans/ai-enhancement.md "Domain
/// semantics" for the implications when chaining with other linear-domain
/// tools.</para>
/// </remarks>
public interface IStarRemover : IImageEnhancer
{
    /// <summary>
    /// Whether this remover's plate takes the dig-fill step after it (<see cref="StarRemoval.DigFill"/>, #2204): true only
    /// for TianWen's own remover, whose model digs under the stars it takes. RC-Astro's plate is never touched by it.
    /// </summary>
    bool TakesDigFill => false;

    /// <summary>
    /// Whether this remover reads the frame's catalogue planes (R16, #2713, <see cref="StarRemoval.CatalogueScene"/>): true
    /// only for a TianWen model whose contract has a catalogue input. A caller that runs it hands it the frame's scene through
    /// <see cref="EnhanceOptions.Catalogue"/>, read from the frame's plate solution.
    /// </summary>
    bool TakesCatalogue => false;

    /// <summary>
    /// Whether this remover reads the stack's measured noise (<see cref="EnhanceOptions.StandardError"/>) for its noise plane:
    /// true only for TianWen's own model. RC-Astro ignores it, so a caller that would read the sidecars asks first.
    /// </summary>
    bool TakesMeasuredNoise => false;

    /// <summary>
    /// Whether the giant stars are taken out by measurement before this remover sees the photo
    /// (<see cref="StarRemoval.GiantStarRemoval"/>): true only for TianWen's own remover, whose model leaves a stump of a star that
    /// fills hundreds of pixels. RC-Astro is handed the photo as it is.
    /// </summary>
    bool TakesGiantStep => false;

    /// <summary>
    /// The remover <paramref name="options"/> run, chosen ONCE: this one for a remover that is one model; for a dispatcher
    /// that chooses its backend per run (StarXTerminator where it serves, else TianWen's own), that backend. The split
    /// (<c>NarrowbandCombination.SplitStarsAsync</c>) runs what this returns and asks the same remover whether its plate
    /// takes the dig fill (<see cref="TakesDigFill"/>), so TianWen's plate is filled behind a dispatcher and RC-Astro's is
    /// not. Asking the dispatcher twice could answer twice: a refused licence is asked again each time.
    /// </summary>
    IStarRemover ChooseFor(EnhanceOptions options) => this;
}

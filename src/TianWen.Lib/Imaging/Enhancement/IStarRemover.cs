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
    /// Whether the plate of the remover <paramref name="options"/> run takes the dig-fill step: what the split asks
    /// (<c>NarrowbandCombination.SplitStarsAsync</c>). <see cref="TakesDigFill"/> for a remover that is one model; a
    /// dispatcher that chooses its backend per run (StarXTerminator where it serves, else TianWen's own) answers for the
    /// backend <paramref name="options"/> choose, so TianWen's plate is filled behind it and RC-Astro's is not.
    /// </summary>
    bool TakesDigFillUnder(EnhanceOptions options) => TakesDigFill;
}

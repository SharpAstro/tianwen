using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;

namespace TianWen.AI.Imaging.RcAstro
{
    /// <summary>
    /// <see cref="IStarRemover"/> backed by RC-Astro StarXTerminator (sxt),
    /// driven through the CLI. The product's default <c>-o</c> output IS the
    /// starless plate -- exactly the <see cref="IStarRemover"/> contract -- so
    /// the <c>SharpenPipeline</c> derives the stars-only plate itself
    /// (<c>StarsOnly = Source - Starless</c>).
    /// </summary>
    public sealed class RcAstroStarRemover(IRcAstroCli cli, ILogger<RcAstroStarRemover>? logger = null)
        : RcAstroEnhancerBase(cli, logger), IStarRemover
    {
        protected override string ProductName => "RC-Astro StarXTerminator (sxt)";

        protected override string ProductKey => "sxt";

        /// <summary>
        /// The tile overlap sxt is asked for (its <c>--overlap</c>, 0 to 0.5, default 0.2): the largest. sxt cuts the frame
        /// into tiles itself and gives each its own background level; at 0.2 its stars layer shows a hard block grid under a
        /// strong stretch (the owner's LMC master, 2026-12-03), at 0.5 the edges blend, though soft per-tile patches stay,
        /// for 40 % more time (9.6 s to 13.3 s a 3000 px master on the GTX 1070). PixInsight's "Large overlap" is the same
        /// setting as far as its users report.
        /// </summary>
        internal const string TileOverlap = "0.5";

        // sxt removes stars at the TileOverlap above, on its other defaults. We intentionally
        // do NOT pass --stars: per `sxt --help` that output is defined as
        // "original minus starless" -- exactly the pipeline's own additive split
        // (StarsOnly = max(Source - Starless, 0); both sides clamp negatives),
        // and `--stars --unscreen` is likewise the pipeline's Screen split
        // (Image.Unscreen). Emitting it would be a duplicate plate plus a file
        // round-trip, and the split-mode choice must live in the pipeline where
        // RecombineStep.Mode has to match it. sxt has NO star-mask output --
        // derive a mask from the stars plate instead (Binarize + GaussianBlur).
        protected override IReadOnlyList<string> BuildArgs(Image input, EnhanceTuning? tuning) => ["--overlap", TileOverlap];
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Per-frame PSF metrics extracted during registration. Median over the
/// stars detected on the frame, computed once and carried through the
/// pipeline so the post-registration quality filter has session-wide
/// statistics without re-running star detection.
/// </summary>
/// <param name="MedianHfd">Median half-flux diameter, pixels.</param>
/// <param name="MedianFwhm">Median full-width-half-maximum, pixels.</param>
/// <param name="MedianEllipticity">Median moment-based ellipticity, in
/// [0, 1]. 0 = round, → 1 = elongated.</param>
/// <param name="StarCount">Number of stars the detector found on the
/// frame. Used by <see cref="FrameQualityFilter"/> as a left-tail
/// reject metric: a session-wide drop in star count catches haze,
/// clouds, or dew which reduce transparency without necessarily
/// widening HFD on the few stars that do detect. Independent of the
/// <c>MinStarsForMatch</c> registration gate (that's an absolute
/// floor; this is a relative-to-session-median outlier check).</param>
/// <param name="FitFwhmGreen">The bright-star profile fit's FWHM on the debayered GREEN plane
/// (channel 0 on a mono frame), in pixels, or NaN when the fit refused or was not taken. This is
/// the per-frame width that reads SEEING: <paramref name="MedianFwhm"/> is the registration
/// detector's statistic on the pre-debayer mosaic, and on an OSC frame it reads a floor of about
/// 1.7 px whatever the sky did (a whole night at 1.70 while the green plane ran 1.7 to 2.5;
/// docs/known-limitations.md). Not used by <see cref="FrameQualityFilter"/>, whose gate is
/// relative within a session and stays on the detector's numbers.</param>
public readonly record struct FrameMetrics(
    float MedianHfd,
    float MedianFwhm,
    float MedianEllipticity,
    int StarCount,
    float FitFwhmGreen = float.NaN);

/// <summary>
/// Reason(s) a frame was kept or dropped by <see cref="FrameQualityFilter"/>.
/// Flags so a frame can fail multiple criteria simultaneously (HFD broad
/// AND star count low, for instance) without losing detail.
/// </summary>
[System.Flags]
public enum FrameRejectReason : byte
{
    Kept = 0,
    /// <summary>Median HFD above session-wide threshold (right tail).</summary>
    HfdTooBroad = 1 << 0,
    /// <summary>Median ellipticity above session-wide threshold (right tail).</summary>
    EllipticityTooHigh = 1 << 1,
    /// <summary>Star count below session-wide threshold (left tail).
    /// Catches haze / clouds / dew which reduce transparency without
    /// necessarily widening HFD on the few stars that do detect.</summary>
    StarCountTooLow = 1 << 2,
    /// <summary>The light's own guiding (peak excursion, else total RMS, over its exposure) above the
    /// session-wide threshold (right tail). Never set for a light with no guiding cards.</summary>
    GuidingTooPoor = 1 << 3,
}

/// <summary>
/// Outcome of one filter pass over a session's matched frames.
/// </summary>
/// <param name="Reasons">Per-frame keep/drop decision, indexed the same
/// as the input metrics. <see cref="FrameRejectReason.Kept"/> means the
/// frame contributes to the integration; anything else means rejected.</param>
/// <param name="KeptCount">Number of kept frames -- redundant with
/// counting <see cref="FrameRejectReason.Kept"/> in <see cref="Reasons"/>
/// but cheaper than re-scanning at log time.</param>
/// <param name="FloorTriggered">True when the MAD threshold flagged
/// more than the 20% keep-floor would allow and the filter degraded to
/// severity-ranked quantile rejection. Surfaced so callers can log
/// "threshold mis-calibrated for this session" rather than the simpler
/// per-frame line.</param>
/// <param name="Limits">The three lines the gate drew, so a caller can say WHY a frame went: without them a
/// skipped session's log said only "kept 9/11", and finding which two and for what took a re-bake.</param>
public readonly record struct FrameQualityFilterResult(
    FrameRejectReason[] Reasons,
    int KeptCount,
    bool FloorTriggered,
    FrameGateLimits Limits)
{
    /// <summary>Of a mosaic's frames the lines of each panel that was judged, in that panel's own numbers; null for frames of one sky, whose lines are <see cref="Limits"/>.</summary>
    public IReadOnlyDictionary<int, FrameGateLimits>? LimitsOfPanels { get; init; }
}

/// <summary>
/// The lines one gate pass drew over a session: a frame is dropped when its median HFD or ellipticity is
/// ABOVE the first two, or its star count BELOW the third. NaN when the gate drew none (fewer than four
/// measurable frames, or the gate switched off), which <see cref="Drawn"/> says.
/// </summary>
/// <param name="GuidingAbove">The guiding line in arcseconds (a frame's GUIDEPK, or GUIDERMS when the session
/// carries no peaks), above which a light is dropped; NaN when the session was not guided enough to draw one.</param>
/// <param name="GuidingIsPeak">True when <paramref name="GuidingAbove"/> is on the peak excursion, false when on the total RMS.</param>
public readonly record struct FrameGateLimits(float HfdAbove, float EllipticityAbove, float StarsBelow, float GuidingAbove = float.NaN, bool GuidingIsPeak = false)
{
    public static FrameGateLimits None { get; } = new(float.NaN, float.NaN, float.NaN);

    /// <summary>True when the gate drew a guiding line.</summary>
    public bool GuidingDrawn => float.IsFinite(GuidingAbove);

    public bool Drawn => float.IsFinite(HfdAbove);

    /// <summary>The lines in words, as a log or a table of the lights says them.</summary>
    internal string InWords()
    {
        var guiding = GuidingDrawn ? FormattableString.Invariant($", {(GuidingIsPeak ? "guide peak" : "guide RMS")} over {GuidingAbove:F2} arcsec") : "";
        return FormattableString.Invariant($"HFD over {HfdAbove:F2} px, ellipticity over {EllipticityAbove:F3}, under {StarsBelow:F0} stars{guiding}");
    }
}

/// <summary>
/// Per-frame quality filter: MAD-based outlier rejection on HFD,
/// ellipticity, star count and guiding, with a keep floor (at most
/// <see cref="DefaultMaxRejectFraction"/> of the frames go, the worst
/// by severity, even when the lines would cut more).
///
/// <para>A frame goes for being WORSE, not for being different. Where a
/// night's frames are all alike three spreads are next to nothing, so a
/// spread counts as at least <see cref="LeastSpread"/>, or
/// <see cref="LeastSpreadOfACount"/> for the stars.</para>
///
/// <para>The filter is pure: in metrics + sigma, out keep/drop array. No
/// I/O, no image access. The pipeline computes <see cref="FrameMetrics"/>
/// once per frame during registration and passes the full session to
/// this filter after the loop completes, so the threshold is anchored
/// to session-wide median + MAD rather than any single frame.</para>
/// </summary>
internal static class FrameQualityFilter
{
    /// <summary>
    /// MAD → standard-deviation scale factor (so the sigma knob reads
    /// like "N standard deviations" for users familiar with kappa-sigma
    /// rejection literature). Exact for Gaussian noise; the right rule
    /// of thumb for real PSF distributions which are right-skewed.
    /// </summary>
    private const float MadToStdDev = 1.4826f;

    /// <summary>
    /// Default sigma for the gate, shared by every caller: `tianwen stack` through
    /// <c>StackingOptions.QualityRejectSigma</c> and the dataset bake through
    /// <c>DatasetBuildOptions.QualityRejectSigma</c>.
    ///
    /// <para><b>One number in one place, because the two paths answer the same question.</b> They
    /// used to answer it differently: the bake ran at 3 while stacking left the gate off entirely,
    /// a null default carried over from this feature's own introduction to "preserve the
    /// pre-this-feature behaviour" and never revisited. So the same session stacked both ways
    /// produced two different masters and nothing in either output said which rule built it.
    /// Measured on the archive's 2022-08-31 Helix session, that was six powerline-obstructed frames
    /// integrated by one path and dropped by the other.</para>
    /// </summary>
    public const float DefaultSigma = 3.0f;

    /// <summary>
    /// Default maximum fraction of frames marked rejected in one pass. If the MAD threshold flags
    /// more than this, we fall back to severity-ranked quantile rejection.
    ///
    /// <para>One value for both callers, and it is the dataset bake's, which favours purity over
    /// yield: every master under <c>Astro-Dataset</c> was built at it, the bake invocations
    /// carrying no override, so it is the setting with real output behind it.</para>
    ///
    /// <para><b>A frame with no stars at all does not count against this fraction.</b> It is
    /// rejected as invalid rather than as an outlier, so the cap bounds only the statistical
    /// rejection.</para>
    /// </summary>
    public const float DefaultMaxRejectFraction = 0.50f;

    /// <summary>
    /// The least that the spread of a width, a length or a guiding error counts as, in shares of its middle value: a thirtieth. At <see cref="DefaultSigma"/> no frame goes for stars that are less
    /// than a tenth wider than usual, or less than a tenth longer for their width.
    /// </summary>
    /// <remarks>
    /// Without it the gate took good light off the steadiest nights. Of 101 sessions of the archive it left out 205 of 8,628 lights that had stars enough; half of those dropped for their width alone
    /// were at most 4.5 % wider than usual, and half of those dropped for their length alone at most 2.3 % longer. That costs a stack nothing one could see: ten in a hundred lights whose stars are a
    /// tenth wider make its stars a hundredth wider, and its noise a twentieth less.
    /// </remarks>
    internal const float LeastSpread = 0.1f / DefaultSigma;

    /// <summary>
    /// The least that the spread of a count of stars counts as, in square roots of the count: the faintest stars come and go by the noise alone, also under one and the same sky.
    /// </summary>
    /// <remarks>
    /// Not <see cref="LeastSpread"/>, for a count says something else: on a steady night a twentieth of the stars is not missing by chance, something lies before them. On six lights of the archive with a
    /// power line across them a stand-in for this count was short by 4 in 100 and more, and such lights leave a darker stripe in the stack.
    /// </remarks>
    internal const float LeastSpreadOfACount = 0.3f;

    /// <summary>For how many frames of its own all panels of a mosaic together count, where it is asked how far off the frames of one panel usually are (<see cref="SpreadOfPanel"/>).</summary>
    internal const int AllPanelsCountFor = 20;

    /// <summary>
    /// Minimum input length where MAD-based thresholding is statistically
    /// meaningful. Below this we skip the filter entirely and keep all
    /// frames -- a 3-frame session's "outlier" is just noise on a noise
    /// distribution.
    /// </summary>
    private const int MinFramesForFilter = 4;

    /// <summary>
    /// A light whose guiding statistics rest on fewer samples than this (GUIDEN) is not judged on guiding:
    /// an RMS or peak over two samples says nothing about the exposure (a short sub or a slow guide camera).
    /// A light that states no count at all (GUIDEN 0, the card absent) is judged on what it states.
    /// </summary>
    internal const int MinGuideSamples = 5;

    /// <summary>The value the guiding line is drawn on for one light, or NaN when it is unknown or not judged.</summary>
    private static float GuidingValue(GuidingStats? g, bool peak)
    {
        if (g is not { } v || (v.SampleCount > 0 && v.SampleCount < MinGuideSamples)) return float.NaN;
        var x = peak ? v.Peak : v.RmsTotal;
        return float.IsFinite(x) ? x : float.NaN;
    }

    /// <summary>
    /// Filter the input <paramref name="metrics"/> at the given
    /// <paramref name="sigma"/> threshold. See class doc for the
    /// algorithm. <paramref name="maxRejectFraction"/> caps how many frames
    /// one pass may reject before the severity-ranked keep-floor engages
    /// (default <see cref="DefaultMaxRejectFraction"/>, stacking's
    /// yield-preserving value; the dataset builder passes a higher fraction
    /// because it favours purity over yield).
    /// </summary>
    /// <param name="guiding">Each frame's own guiding (<see cref="ImageMeta.Guiding"/>, null when its cards are absent),
    /// indexed as <paramref name="metrics"/>, or empty for a caller with none. An absent entry is unknown: never rejected for guiding.</param>
    /// <param name="panels">Of a mosaic the panel that each frame shows, indexed as <paramref name="metrics"/>; empty for frames of one sky. Another part of the sky has other stars, and a panel had
    /// a night of its own, so each number is held against the middle one of the others of its panel, and the panel's own frames say how far off is usual, with what all panels say beside it: five frames
    /// cannot say it by themselves. Each panel then has lines of its own (<see cref="FrameQualityFilterResult.LimitsOfPanels"/>), and <see cref="FrameQualityFilterResult.Limits"/> are those of one that
    /// is like all together. A panel of fewer than four frames is not judged, as a session of so few is not.</param>
    public static FrameQualityFilterResult Filter(ReadOnlySpan<FrameMetrics> metrics, float sigma, float maxRejectFraction = DefaultMaxRejectFraction, ReadOnlySpan<GuidingStats?> guiding = default,
        ReadOnlySpan<int> panels = default)
    {
        var n = metrics.Length;
        var reasons = new FrameRejectReason[n];
        var ofPanels = n > 0 && panels.Length == n;

        // A frame the detector found NO stars in is rejected whatever the gate is set to. That is a
        // VALIDITY check rather than a tuning choice -- such a frame cannot be registered and cannot
        // contribute -- so it also takes no part in the statistics below (a zero would drag the star
        // median toward it) and does not count against the keep floor, which bounds the STATISTICAL
        // rejection only. This rule used to live in the dataset bake's SessionFrameAnalyzer alone,
        // so `tianwen stack` kept such frames unconditionally.
        var indices = new int[n];
        var measurable = 0;
        for (var i = 0; i < n; i++)
        {
            if (metrics[i].StarCount <= 0)
            {
                reasons[i] = FrameRejectReason.StarCountTooLow;
            }
            else
            {
                indices[measurable++] = i;
            }
        }
        var withStars = measurable;
        if (ofPanels)
        {
            measurable = InPanelsLargeEnough(indices.AsSpan(0, measurable), panels);
        }

        if (measurable < MinFramesForFilter || sigma <= 0f)
        {
            // Below 4 measurable frames the MAD estimate is dominated by noise; sigma <= 0 is the
            // documented "off" path. Either way: keep every frame that has stars.
            return new FrameQualityFilterResult(reasons, withStars, FloorTriggered: false, FrameGateLimits.None);
        }

        // What each measurable frame is judged by.
        var (hfds, eccs, starCounts) = (new float[n], new float[n], new float[n]);
        for (var j = 0; j < measurable; j++)
        {
            var i = indices[j];
            (hfds[i], eccs[i], starCounts[i]) = (metrics[i].MedianHfd, metrics[i].MedianEllipticity, metrics[i].StarCount);
        }
        // Frames that all show one panel are a session.
        ofPanels = ofPanels && AreOfSeveral(panels, indices.AsSpan(0, measurable));
        var (hfdOf, eccOf, starsOf, guidingOf) = (new Dictionary<int, float>(), new Dictionary<int, float>(), new Dictionary<int, float>(), new Dictionary<int, float>());
        if (ofPanels)
        {
            hfdOf = HoldAgainstPanels(hfds, panels, indices.AsSpan(0, measurable));
            eccOf = HoldAgainstPanels(eccs, panels, indices.AsSpan(0, measurable));
            starsOf = HoldAgainstPanels(starCounts, panels, indices.AsSpan(0, measurable));
        }

        // Robust median + MAD per metric, over the measurable frames. Three metrics: HFD and
        // ellipticity are right-tail (high is bad), star count is left-tail (low is bad, since
        // haze, cloud or dew reduce transparency).
        //
        // UpperMedianAndMad, NOT MedianAndMad: this gate has always taken sorted[n / 2], and the
        // two conventions differ on an even count, so the named pair is what keeps every threshold
        // where it was. The scratch buffer is reused because the helper leaves it holding
        // deviations rather than inputs, and each metric refills it.
        Span<float> scratch = measurable <= 256 ? stackalloc float[measurable] : new float[measurable];
        for (var j = 0; j < measurable; j++) scratch[j] = hfds[indices[j]];
        var (hfdMedian, hfdMad) = StatisticsHelper.UpperMedianAndMad(scratch);
        for (var j = 0; j < measurable; j++) scratch[j] = eccs[indices[j]];
        var (eccMedian, eccMad) = StatisticsHelper.UpperMedianAndMad(scratch);
        for (var j = 0; j < measurable; j++) scratch[j] = starCounts[indices[j]];
        var (starMedian, starMad) = StatisticsHelper.UpperMedianAndMad(scratch);

        // The guiding: on the peak when at least a gate's worth of lights state one, else on the total
        // RMS, one choice per session so every light is judged on the same quantity. Lights with no cards
        // (or too few samples) are unknown and take no part in the statistics or the verdict.
        var (guidingMedian, guidingMad) = (float.NaN, 0f);
        var guidingIsPeak = false;
        var guidingValues = new float[n];
        Array.Fill(guidingValues, float.NaN);
        if (guiding.Length == n)
        {
            for (var pass = 0; pass < 2 && !float.IsFinite(guidingMedian); pass++)
            {
                var usePeak = pass == 0;
                var count = 0;
                for (var j = 0; j < measurable; j++) guidingValues[indices[j]] = GuidingValue(guiding[indices[j]], usePeak);
                if (ofPanels) guidingOf = HoldAgainstPanels(guidingValues, panels, indices.AsSpan(0, measurable));
                for (var j = 0; j < measurable; j++)
                {
                    if (guidingValues[indices[j]] is var x && float.IsFinite(x)) scratch[count++] = x;
                }
                if (count < MinFramesForFilter) continue;
                (guidingMedian, guidingMad) = StatisticsHelper.UpperMedianAndMad(scratch[..count]);
                guidingIsPeak = usePeak;
            }
            if (!float.IsFinite(guidingMedian)) Array.Fill(guidingValues, float.NaN);
        }

        // Per-metric reject threshold. MadToStdDev makes sigma read
        // like a standard-deviation cutoff. HFD, ecc and guiding are
        // right-tail (reject when metric exceeds threshold); star count
        // is left-tail (reject when metric falls below). No spread counts
        // as less than its least, in shares of how LONG the stars are
        // for the ellipticity, which near round stars is no measure of it.
        // Of a panel of a mosaic the values are held against the middle of
        // all, and its numbers are so many times as large as held. The least
        // of the ellipticity and of the count do not grow in proportion, so
        // each is worked out in the panel's numbers and held like a value.
        FrameGateLimits LinesAt(float hfd, float ecc, float stars, float guide, float eccLargerBy = 1f, float starsLargerBy = 1f) => new(
            hfdMedian + sigma * MathF.Max(hfd, LeastSpread * hfdMedian),
            MathF.Max(eccMedian + sigma * ecc, EllipticityOfLonger(eccMedian * eccLargerBy, sigma * LeastSpread) / eccLargerBy),
            starMedian - sigma * MathF.Max(stars, LeastSpreadOfACount * MathF.Sqrt(starMedian / starsLargerBy)),
            guidingMedian + sigma * MathF.Max(guide, LeastSpread * guidingMedian),
            guidingIsPeak);

        var (hfdSpread, eccSpread, starSpread, guidingSpread) = (MadToStdDev * hfdMad, MadToStdDev * eccMad, MadToStdDev * starMad, MadToStdDev * guidingMad);
        var limits = LinesAt(hfdSpread, eccSpread, starSpread, guidingSpread);
        // Of a mosaic every panel has lines of its own, for the values as they are held against each other and in the panel's own numbers.
        Dictionary<int, FrameGateLimits>? linesOf = null, limitsOf = null;
        if (ofPanels)
        {
            linesOf = [];
            limitsOf = [];
            var frames = indices.AsSpan(0, measurable);
            foreach (var frame in frames)
            {
                var panel = panels[frame];
                if (linesOf.ContainsKey(panel))
                {
                    continue;
                }
                var (eccLargerBy, starsLargerBy) = (LargerBy(eccOf, panel), LargerBy(starsOf, panel));
                var lines = linesOf[panel] = LinesAt(
                    SpreadOfPanel(panel, hfds, hfdSpread, panels, frames, scratch),
                    SpreadOfPanel(panel, eccs, eccSpread, panels, frames, scratch),
                    SpreadOfPanel(panel, starCounts, starSpread, panels, frames, scratch),
                    SpreadOfPanel(panel, guidingValues, guidingSpread, panels, frames, scratch),
                    eccLargerBy,
                    starsLargerBy);
                limitsOf[panel] = lines with
                {
                    HfdAbove = lines.HfdAbove * hfdOf.GetValueOrDefault(panel, float.NaN),
                    EllipticityAbove = lines.EllipticityAbove * eccOf.GetValueOrDefault(panel, float.NaN),
                    StarsBelow = lines.StarsBelow * starsOf.GetValueOrDefault(panel, float.NaN),
                    GuidingAbove = lines.GuidingAbove * guidingOf.GetValueOrDefault(panel, float.NaN),
                };
            }
        }

        // First pass: mark all frames that fail any metric. severity[i]
        // is how far off the frame is in its worst metric, where 1 is on
        // that metric's line, so the floor fallback can rank without a
        // second pass.
        var severity = new float[n];
        var flaggedCount = 0;
        for (var j = 0; j < measurable; j++)
        {
            var i = indices[j];
            var lines = linesOf is null ? limits : linesOf[panels[i]];
            var reason = FrameRejectReason.Kept;
            if (hfds[i] > lines.HfdAbove) reason |= FrameRejectReason.HfdTooBroad;
            if (eccs[i] > lines.EllipticityAbove) reason |= FrameRejectReason.EllipticityTooHigh;
            if (starCounts[i] < lines.StarsBelow) reason |= FrameRejectReason.StarCountTooLow;
            if (float.IsFinite(guidingValues[i]) && guidingValues[i] > lines.GuidingAbove) reason |= FrameRejectReason.GuidingTooPoor;
            reasons[i] = reason;
            if (reason != FrameRejectReason.Kept) flaggedCount++;

            severity[i] = MathF.Max(
                MathF.Max(HowFarOff(hfds[i], hfdMedian, lines.HfdAbove), HowFarOff(eccs[i], eccMedian, lines.EllipticityAbove)),
                MathF.Max(HowFarOff(starCounts[i], starMedian, lines.StarsBelow), float.IsFinite(guidingValues[i]) ? HowFarOff(guidingValues[i], guidingMedian, lines.GuidingAbove) : 0f));
        }

        // The keep floor: at most maxRejectFraction of the MEASURABLE frames may end up rejected by
        // the statistics. If the MAD threshold flagged more, rank the flagged frames worst-first
        // and reprieve everything past the cap.
        //
        // Ranking the flagged SET is what makes the cap a bound. The previous form sorted a clone
        // of every severity, took a cutoff VALUE, and reprieved `severity < cutoff`, which has two
        // faults: it reprieves nobody sitting exactly ON the cutoff, so tied severities (identical
        // metrics all score 0) could leave more than the cap rejected; and with a cap of zero it
        // indexed one past the end, which a 4-frame session at the old 0.20 fraction reached
        // exactly (floor(0.2 * 4) == 0).
        var maxReject = (int)MathF.Floor(Math.Clamp(maxRejectFraction, 0f, 1f) * measurable);
        var floorTriggered = flaggedCount > maxReject;
        if (floorTriggered)
        {
            var flagged = new int[flaggedCount];
            var f = 0;
            for (var j = 0; j < measurable; j++)
            {
                var i = indices[j];
                if (reasons[i] != FrameRejectReason.Kept) flagged[f++] = i;
            }

            // Worst first, frame order breaking a tie so the outcome is deterministic.
            Array.Sort(flagged, (a, b) =>
            {
                var bySeverity = severity[b].CompareTo(severity[a]);
                return bySeverity != 0 ? bySeverity : a.CompareTo(b);
            });
            for (var k = maxReject; k < flagged.Length; k++)
            {
                reasons[flagged[k]] = FrameRejectReason.Kept; // floor reprieve
            }
        }

        var keptCount = 0;
        for (var i = 0; i < n; i++)
        {
            if (reasons[i] == FrameRejectReason.Kept) keptCount++;
        }
        return new FrameQualityFilterResult(reasons, keptCount, floorTriggered, limits) { LimitsOfPanels = limitsOf };
    }

    // How many times as large a panel's numbers are as they are held; 1 where that says nothing, as of stars that are all round.
    private static float LargerBy(Dictionary<int, float> ofPanel, int panel) => ofPanel.GetValueOrDefault(panel) is > 0f and < float.PositiveInfinity and var largerBy ? largerBy : 1f;

    /// <summary>How far a value is off the middle one towards a line: 1 on it, more past it, less than nothing on the other side of the middle.</summary>
    private static float HowFarOff(float value, float middle, float line) => line != middle ? (value - middle) / (line - middle) : 0f;

    /// <summary>The ellipticity (<c>sqrt(1 - b²/a²)</c>) of stars that are longer by a share than stars of the one given, and as wide.</summary>
    internal static float EllipticityOfLonger(float ellipticity, float share) => MathF.Sqrt(1f - ((1f - (ellipticity * ellipticity)) / ((1f + share) * (1f + share))));

    private static bool AreOfSeveral(ReadOnlySpan<int> panels, ReadOnlySpan<int> frames)
    {
        foreach (var frame in frames)
        {
            if (panels[frame] != panels[frames[0]])
            {
                return true;
            }
        }
        return false;
    }

    // Moves the frames of panels that have enough of them to the front of the list, in their order, and says how many they are.
    private static int InPanelsLargeEnough(Span<int> frames, ReadOnlySpan<int> panels)
    {
        var sizes = new Dictionary<int, int>();
        foreach (var frame in frames)
        {
            sizes[panels[frame]] = sizes.GetValueOrDefault(panels[frame]) + 1;
        }
        var kept = 0;
        for (var j = 0; j < frames.Length; j++)
        {
            if (sizes[panels[frames[j]]] >= MinFramesForFilter)
            {
                frames[kept++] = frames[j];
            }
        }
        return kept;
    }

    /// <summary>
    /// Gives each value the size it would have if the middle one of the other frames of its panel were the middle one of all. A value that is unknown stays so, and so do all of a panel that states
    /// too few of them.
    /// </summary>
    /// <returns>How many times as large each panel's own numbers are, the middle one of all its frames against the middle one of all panels; NaN for one that states too few.</returns>
    /// <remarks>
    /// The other frames, for one that helps to say what is usual looks more usual than it is. Of seven panels with five good frames each the gate drops 6 in 100 where each panel is judged by itself, 4
    /// or 5 where each frame is held against the middle one of all five, and 1 this way, as many as of a session of 35. A frame that is 8 times the usual spread off is found all the same, and one 5
    /// times off in 8 of 10 mosaics (made-up numbers on a bell curve of a tenth).
    /// </remarks>
    private static Dictionary<int, float> HoldAgainstPanels(Span<float> values, ReadOnlySpan<int> panels, ReadOnlySpan<int> frames)
    {
        var known = new List<float>(frames.Length);
        var ofPanel = new Dictionary<int, List<float>>();
        foreach (var frame in frames)
        {
            if (!ofPanel.TryGetValue(panels[frame], out var own))
            {
                ofPanel[panels[frame]] = own = [];
            }
            if (float.IsFinite(values[frame]))
            {
                own.Add(values[frame]);
                known.Add(values[frame]);
            }
        }
        var largerBy = new Dictionary<int, float>();
        if (known.Count == 0)
        {
            return largerBy;
        }
        known.Sort();
        foreach (var own in ofPanel.Values)
        {
            own.Sort();
        }
        var middle = known[known.Count / 2];
        foreach (var (panel, own) in ofPanel)
        {
            largerBy[panel] = own.Count < MinFramesForFilter ? float.NaN : own[own.Count / 2] / middle;
        }
        foreach (var frame in frames)
        {
            var own = ofPanel[panels[frame]];
            if (own.Count < MinFramesForFilter)
            {
                values[frame] = float.NaN;
            }
            else if (float.IsFinite(values[frame]) && MiddleOfTheOthers(own, values[frame]) is not 0f and var others)
            {
                values[frame] *= middle / others;
            }
        }
        return largerBy;

        // Of the values in order, one of them left out; between the two in the middle where they are an even number.
        static float MiddleOfTheOthers(List<float> sorted, float value)
        {
            var (without, count) = (sorted.BinarySearch(value), sorted.Count - 1);
            return (At((count - 1) / 2) + At(count / 2)) / 2f;

            float At(int i) => sorted[i < without ? i : i + 1];
        }
    }

    /// <summary>How far off the frames of a panel usually are, of values that are held against their panels: as its own frames say, and as all panels together do, who count for as much as <see cref="AllPanelsCountFor"/> of its own.</summary>
    /// <remarks>
    /// <para>A few frames cannot say it, and many can: a panel's night was as restless as it was, whatever the others' nights were. Until January 2027 all panels together said it for every one. A mosaic of two nights of the archive lost
    /// 22 of the 64 frames of the first one so, whose stars grew a tenth wider and a third fewer from its first hour to its last, since the 63 of the other night were alike to a hundredth. Stacked by itself it lost 2.</para>
    /// <para>In made-up mosaics a panel whose frames vary by a tenth, beside one of 60 that vary by a fiftieth, lost 24 of 100 good frames so where it had 60, 35 where it had 20 and 43 where it had 5. Now it
    /// loses 1, 3 and 13; by itself 1, 1 and 6. And of seven panels of five frames each, all alike, 1 in 100 goes, where each by itself would lose 6.</para>
    /// </remarks>
    private static float SpreadOfPanel(int panel, ReadOnlySpan<float> held, float ofAll, ReadOnlySpan<int> panels, ReadOnlySpan<int> frames, Span<float> scratch)
    {
        var count = 0;
        foreach (var frame in frames)
        {
            if (panels[frame] == panel && float.IsFinite(held[frame]))
            {
                scratch[count++] = held[frame];
            }
        }
        if (count == 0)
        {
            return ofAll;
        }
        var own = MadToStdDev * StatisticsHelper.UpperMedianAndMad(scratch[..count]).Mad;
        return MathF.Sqrt(((count * own * own) + (AllPanelsCountFor * ofAll * ofAll)) / (count + AllPanelsCountFor));
    }
}

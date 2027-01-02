using System;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Enhancement;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// Inputs to <see cref="StackingPipeline.RunAsync"/>. Defaults match the
/// constants used by the original end-to-end manual test against the SoL
/// dataset; the CLI exposes overrides for the knobs that practically vary
/// between sessions (which strategy to force, which groups to include /
/// exclude, debayer algorithms per pass).
/// </summary>
/// <param name="DataRoot">Recursively scanned for FITS files. Anything under
/// <paramref name="OutputDir"/> is filtered out so previous-run masters
/// aren't re-ingested as lights.</param>
/// <param name="OutputDir">Where <c>master_*.fits</c>, <c>master_*.png</c>,
/// <c>master_*_autocrop.fits</c>, the per-run audit log
/// <c>stack-run.log</c>, the <c>masters/</c> cache, and the per-group
/// <c>_staging/</c> scratch live.</param>
/// <param name="GroupFilter">Substring of <see cref="LightGroupKey.Slug"/>
/// to keep. Empty matches all.</param>
/// <param name="GroupExclude">Substring of <see cref="LightGroupKey.Slug"/>
/// to drop. Empty drops nothing. Applied before <paramref name="GroupFilter"/>.</param>
/// <param name="ForcedStrategy">If set, <see cref="IntegrationStrategySelector"/>
/// uses this as its preferred kind instead of letting the cost model pick.
/// Production runs leave this null; useful for benchmarking + bug repros.</param>
/// <param name="CentroidDebayerAlg">Changes nothing: a frame's stars are found on its mosaic
/// (<see cref="FrameRegistration.FindStarsAsync"/>). Kept for the command lines and the
/// stored workbench steps that state it.</param>
/// <param name="StackDebayerAlg">Debayer algorithm for the integration pass of colour lights that
/// are not drizzled (<see cref="DefaultDebayer"/>).</param>
/// <param name="SnrMin">FindStarsAsync SNR floor.</param>
/// <param name="MinStars">FindStarsAsync retry floor -- forces a second
/// pass at a lower detection level when the first returns fewer than this.</param>
/// <param name="QuadStars">Top-K brightest stars used for quad fingerprints.
/// Defaults to <see cref="FrameRegistration.DefaultQuadStars"/>; see there for why 100 rather
/// than the 500 this used to carry (a quad needs the same four stars in both frames, so only
/// about p^4 of quads can match and p falls with depth).</param>
/// <param name="DrizzleOptions">Knobs for <see cref="DrizzleStrategy"/> when
/// <paramref name="ForcedStrategy"/> is <see cref="IntegrationStrategyKind.BayerDrizzle"/>.
/// Null falls back to <see cref="Stacking.DrizzleOptions"/> defaults
/// (Pixfrac=1.0, OutputScale=10, MinFrameCount=5). Ignored unless drizzle
/// is the chosen strategy.</param>
/// <param name="SplitByPierSide">When true, sub-partition each light group
/// by the per-frame FITS <c>PIERSIDE</c> header so pre-meridian-flip and
/// post-flip frames integrate into separate masters. Useful for diagnostics
/// (mirrored optical aberrations + flipped Bayer offsets across the flip
/// can produce drizzle streaks that disappear when each side is integrated
/// alone) and as a workaround for capture software that doesn't update
/// BayerOffsetX/Y post-flip. Frames missing PIERSIDE land in their own
/// "pierUnknown" sub-group rather than being silently merged with East. Off
/// by default -- a unified master across the meridian is the production
/// norm.</param>
/// <param name="RequireGainMatch">When true (the default), a dark master whose
/// gain is KNOWN and differs from the light group's is rejected outright
/// rather than score-penalised, mirroring the dataset builder's flag of the
/// same name: the fixed-pattern amplitude a dark subtracts is gain-dependent,
/// so a wrong-gain dark mis-scales it. A group whose only dark is wrong-gain
/// then stacks with NO dark (the sigma-clip rejector and, for drizzle, the
/// session-derived bad-pixel map carry hot-pixel handling) instead of being
/// silently mis-calibrated. Unknown gain on either side stays a wildcard.
/// Pass false to deliberately accept wrong-gain darks.</param>
/// <param name="HotPixelSigma">One knob for both bad-pixel-map producers,
/// whose UNION is the shipped mask (they flag nearly disjoint real
/// populations; see <see cref="Calibration.BadPixelAccumulator.UnionInto"/>);
/// 0 disables masking entirely (legacy behaviour). It is the per-frame
/// outlier sigma of the session-derived registration map
/// (<see cref="Calibration.BadPixelAccumulator"/>, built whenever the
/// group's own dither/drift lets it be -- it flags defects at the
/// lights' own exposure, gain and temperature, needing no dark) AND the
/// threshold (in Gaussian sigmas above the dark master's per-channel
/// median) of the dark-derived map. A drizzle skips the flagged
/// positions in its deposit and a stack that demosaics repairs them in
/// every frame first (#453) -- dark subtraction alone removes the
/// average per-pixel offset but leaves per-frame shot-noise variance
/// from genuinely-hot pixels, which then survives into the master.
/// Default 8 is conservative; hot pixels typically score 100+ sigma.
/// Where no dark can be subtracted from the light group, the dark-derived
/// map is read off another dark of its camera, never subtracted.</param>
/// <param name="QualityRejectSigma">Sigma for the post-registration frame quality filter: a frame
/// is dropped from integration if its median HFD or ellipticity exceeds
/// <c>median + sigma · 1.4826 · MAD</c> of the session's matched-frame distribution, or if its
/// star count falls the same distance below. However steady the night, the spread of a width or a
/// length counts as at least <see cref="FrameQualityFilter.LeastSpread"/>, so at 3 a frame goes from
/// a tenth worse on. A keep floor caps how much one pass may reject; see
/// <see cref="FrameQualityFilter.DefaultMaxRejectFraction"/>. 0 or null runs no relative gate, but
/// a frame with NO stars is still rejected either way, being invalid rather than an outlier.
/// <para>Defaults to <see cref="FrameQualityFilter.DefaultSigma"/>, the SAME value the dataset
/// bake uses. It used to default to null here and 3 there, so one session stacked the two ways
/// gave two different masters with nothing saying which rule built it.</para>
/// See <see cref="FrameQualityFilter"/>.</param>
/// <param name="RejectLowSigma">Overrides the PIXEL rejector's low
/// (dark-outlier) threshold. Null keeps the per-kind default of 3.
/// Distinct from <paramref name="QualityRejectSigma"/>, which drops whole
/// FRAMES before integration; this one clips individual samples within a
/// pixel's stack. The rejector KIND is still chosen by frame count.</param>
/// <param name="RejectHighSigma">Overrides the PIXEL rejector's high
/// (bright-outlier) threshold. Null keeps the per-kind default, which is 5
/// at N >= 30 and deliberately generous so a real star is not clipped out of
/// a sidereal stack. A comet layer wants the opposite -- comet-aligned, a
/// star is present in a handful of frames at any given canvas cell, so it IS
/// the outlier -- and something near 2.5-3 is the useful range there.
/// See <see cref="StackingPipeline.BuildRejector"/>.</param>
/// <param name="StarRemovalMode">How a Bayer frame is reshaped before
/// <paramref name="RemoveStarsPerFrame"/> hands it to the star remover.
/// Defaults to <see cref="Stacking.StarRemovalMode.Mosaic"/>, which preserves
/// extended objects at the cost of coloured residue on the star trails;
/// <see cref="Stacking.StarRemovalMode.SplitCfa"/> removes the residue and also
/// removes anything star-sized at half resolution, which includes a comet's
/// coma. See <see cref="Stacking.StarRemovalMode"/> for the measurements.</param>
/// <param name="SaveCalibrated">Persist each light's CALIBRATED frame (bias /
/// dark / flat applied, before registration) under
/// <c>_staging/&lt;slug&gt;/calibrated/</c>. Off by default. Diagnostic only --
/// the dumps carry a TianWen <c>SWCREATE</c>, so the scan's provenance skip
/// drops them and they cannot be re-ingested as lights. Costs one float32
/// frame per light, so budget accordingly. Under
/// <paramref name="RemoveStarsPerFrame"/> this captures the frame as the star
/// remover was handed it, which is the whole point of having it.</param>
/// <param name="SaveNormalized">Persist each light's NORMALIZED frame (after
/// the per-frame level match that precedes the combine) under
/// <c>_staging/&lt;slug&gt;/normalized/</c>. Off by default, same cost and same
/// provenance rules as <paramref name="SaveCalibrated"/>.</param>
/// <param name="ReferenceFrameHint">Debug knob: when set, pins the
/// reference frame for each light group to the first candidate whose
/// path contains this case-insensitive substring. Null falls back to
/// the composite-quality score reference picker (the production
/// default). Use to isolate per-frame Bayer-drizzle artifacts that
/// correlate with reference choice -- pinning to a frame near the
/// temporal MIDDLE of a session makes per-frame rotation residuals
/// symmetric around zero, balancing per-channel drizzle coverage. Off
/// by default.</param>
/// <param name="IncludeIntegrations">When true, the scan keeps frames with a
/// non-zero FITS <c>STACK_N</c> header (integrated masters from a previous
/// run) and feeds them into the next-stage grouping. Two-stage mosaic
/// stacking is the canonical use case: each panel is integrated separately,
/// then the resulting masters are re-stacked as the panel-aligned final
/// mosaic. Off by default -- stale masters in adjacent <c>output-*/</c> dirs
/// from prior runs would otherwise pollute the next session's lights. The
/// <c>.rejection.fits</c> sidecar is ALWAYS dropped regardless of this flag:
/// it's a per-pixel rejection-fraction map, not an image suitable for
/// further integration.</param>
/// <param name="DisableBayerDrizzle">Opt out of drizzle auto-selection.
/// Drizzle (both <see cref="IntegrationStrategyKind.BayerDrizzle"/> and
/// <see cref="IntegrationStrategyKind.TilePipelinedDrizzle"/>) is
/// auto-pickable when the sensor is RGGB and the matched-frame count
/// reaches the minimum (<see cref="DrizzleStrategy.AutoSelectMinFrameCount"/> by default) and the frames feed its cells. Where a
/// drizzle can run, the demosaicing strategies are left out before ranking
/// (<see cref="IntegrationStrategySelector"/>). Set this when you want the demosaiced
/// (<see cref="DefaultDebayer"/>) + warp-rejected master instead -- e.g. for SPCC
/// validation against a reference master, or when you specifically
/// want the standard rejection kernel's outlier handling rather than
/// drizzle's per-cell coverage map. It wins over a drizzle stated in
/// <see cref="ForcedStrategy"/>: drizzle is then not among the strategies,
/// so the pick is made from the others.</param>
/// <param name="ManifestPath">Path to a <see cref="StackManifest"/> written by an earlier run. When
/// set it DRIVES the run rather than merely informing it: the frame list, the reference frame and
/// every per-frame star transform come from the manifest, and measure + register are skipped
/// entirely. Nor are its frames judged again (<paramref name="QualityRejectSigma"/>, <paramref name="RejectCloud"/>):
/// they were when it was written.
/// <para>This is what makes a starless layer possible at all. StarXTerminator leaves no point
/// sources, so a starless plate cannot be star-registered -- it has no quads to match -- and its
/// transform has to come from the original it was derived from. It is also what keeps two layers
/// combinable: same frames, same reference, same canvas origin and orientation.</para>
/// <para>A run supplies its own compose (the comet translation) ON TOP of transforms it did not
/// re-derive, which is why the manifest stores the star solution rather than whatever the producing
/// run composed.</para></param>
/// <param name="RemoveStarsPerFrame">Remove the stars from every frame AFTER registration and BEFORE
/// integration, producing the comet layer. Removing them per frame is what keeps the trails out of a
/// comet-aligned stack; rejection afterwards is a second line, not the method.
/// <para>It happens inside one run on purpose. The frames are registered while they still HAVE stars
/// (a starless plate has no quads), the star remover is handed CALIBRATED pixels (it is trained on
/// astronomical images, and a raw frame's pedestal, hot pixels and vignetting are out of
/// distribution -- a hot pixel looks like a faint star), and integration is then given a no-op
/// calibrator because the plates are already calibrated. Splitting those steps across runs is what
/// makes double-calibration possible, and double-calibration is silent.</para>
/// <para>Requires an <c>IStarRemover</c> in the composition root; the run fails with that message
/// rather than quietly producing a star layer under a comet layer's name.</para></param>
public sealed record StackingOptions(
    string DataRoot,
    string OutputDir,
    string GroupFilter = "",
    string GroupExclude = "",
    IntegrationStrategyKind? ForcedStrategy = null,
    DebayerAlgorithm CentroidDebayerAlg = DebayerAlgorithm.VNG,
    DebayerAlgorithm StackDebayerAlg = StackingOptions.DefaultDebayer,
    float SnrMin = 5f,
    int MinStars = 2000,
    int QuadStars = FrameRegistration.DefaultQuadStars,
    DrizzleOptions? DrizzleOptions = null,
    bool SplitByPierSide = false,
    bool RequireGainMatch = true,
    float HotPixelSigma = 8.0f,
    float? QualityRejectSigma = FrameQualityFilter.DefaultSigma,
    float? RejectLowSigma = null,
    float? RejectHighSigma = null,
    StarRemovalMode StarRemovalMode = StarRemovalMode.Mosaic,
    bool SaveCalibrated = false,
    bool SaveNormalized = false,
    string? ReferenceFrameHint = null,
    string? ManifestPath = null,
    bool RemoveStarsPerFrame = false,
    bool DisableBayerDrizzle = false,
    bool IncludeIntegrations = false,
    bool Enhance = false,
    float EnhanceBlend = 1.0f,
    bool SplitPlates = false,
    // Which display-side renditions to emit (preview PNG and/or Ultra HDR gain-map JPEG).
    // Default = the PNG quick-look, matching the pre-flags behaviour.
    MasterRenderOutputs RenderOutputs = MasterRenderOutputs.PreviewPng,
    // Enhancer backend selection (RC-Astro, in-house) + per-product strength overrides for the
    // --enhance pass. null = EnhanceOptions.Default (Auto backend, no overrides) --
    // identical to the pre-option behaviour. Threaded immutably to SharpenPipeline.
    EnhanceOptions? EnhanceOptions = null,
    // Opt-in masked finish (saturation / contrast through the signal mask, the stretch's own
    // stage, Image.ApplyFinish) baked into the rendered preview PNG only. The linear masters
    // (FITS / EXR) and the --split-plates TIFFs are never touched: the plates stay edit-ready
    // for the user's own Affinity / Photoshop finishing. null = off (render path
    // byte-identical to before).
    MaskedBoostOptions? PreviewBoost = null,
    // Linear display headroom for the Ultra HDR rendition (MasterRenderOutputs.UltraHdr):
    // peak nits / 203-nit BT.2408 SDR reference white sets how far the recovered cores roll
    // off above SDR white. Ignored unless RenderOutputs includes UltraHdr.
    float UltraHdrPeakNits = 1000f,
    // Comet / moving-target integration: the target's apparent motion in CANVAS PIXELS PER HOUR,
    // stated in the reference frame's pixel basis. Set it and every frame's star-registration
    // solution is composed with a translation of -(rate * dt) from the reference frame's own epoch,
    // so the MOVING target lands on a fixed canvas pixel instead of the star field: stars trail,
    // the comet integrates sharp.
    //
    // Why canvas pixels rather than a sky rate. The star solution has already absorbed dither and
    // any field rotation by the time this applies, so canvas space is the one basis where the
    // target's own motion is clean -- measured on the 10P/Tempel set, dither was 88.6 px against a
    // 44.7 px comet track, so in FRAME pixels the dither dominates and a frame-space shift would be
    // wrong. A rate is also invariant under the later canvas shift (a constant translation), so it
    // needs no knowledge of the final canvas origin.
    //
    // A single linear rate is deliberate: over a 3.5 h run the apparent path departed from linear by
    // 0.185 px worst case (0.080 rms), under the registration's own residual, while plate scale held
    // to 0.028%. If a longer run ever needs it, this is where a quadratic term would go.
    // Null = the ordinary star-aligned stack, byte-identical to before.
    Vector2? CometRatePxPerHour = null,
    // The moving target to DERIVE that rate for, e.g. "10P" or "10P/Tempel 2". This is the
    // unattended path: the pipeline plate-solves the reference frame, asks JPL Horizons for a
    // topocentric track over the group's own time span from the site the frames record, and fits
    // the canvas rate. CometRatePxPerHour wins when both are set, so an explicit rate remains the
    // offline answer for a run with no network -- and the escape hatch if an ephemeris is ever
    // wrong.
    //
    // "Auto" (the empty string) reads the designation from the frames' own OBJECT card, which is
    // what makes a whole folder of comet lights stack correctly with no argument beyond the flag.
    string? CometDesignation = null,
    // The companion STAR layer, emitted by the same comet run as master_<slug>_stars.fits. Both
    // layers exist to be combined, so producing them from one run is not a convenience: it is the
    // only way they are guaranteed to share a reference frame, a canvas origin, a debayer and a
    // frame set. Two runs can differ in all four, and then the layers do not overlay.
    //
    // The comet is EXCLUDED from it per frame rather than rejected out of it (see CometMask for the
    // measurements). Off gives the plain comet-aligned run, byte-identical to before.
    bool CometStarLayer = true,
    // Radius of that exclusion, in ARCSECONDS. Angular because a coma's apparent size is a property
    // of the body and its distance, not of the telescope it is pointed through, so a pixel default
    // would be right for one rig and wrong for the next. Converted per group via the reference
    // frame's own pixel scale.
    //
    // The 240" default is where C/2025 R2's coma reached the background: measured on the
    // comet-aligned master, 60" per wedge typical and 100 px (287") in its worst, against a smear in
    // the star-aligned master that was 1.76 sigma at the track and 0.33 sigma by 80 px (230").
    // Sized generously on purpose -- too small leaves the residue this exists to remove, while too
    // large only spends frames in a band, and the band is under 1% of the canvas.
    float CometMaskArcsec = 240f,
    // The finished image: the star layer with the body ADDED back once, at the ephemeris position
    // for the reference epoch, as master_<slug>_composite.fits. Only possible when the body was
    // SUBTRACTED from the star layer (the model is what gets added), so a masked star layer has no
    // composite. Placement is astrometric and needs no WCS and no centroid: both layers share the
    // reference frame, so the body's position is the same reference-space point the subtraction used.
    bool CometComposite = true,
    // A white balance INHERITED from another master rather than solved here. Set it and the SPCC
    // solve is skipped entirely -- which is not an optimisation but the only way to colour a plate
    // that has no stars: SPCC fits against catalogue stars, so a star-removed comet layer has
    // nothing to fit and must take the star layer's calibration or the two cannot be combined.
    //
    // Background neutralisation is deliberately NOT inherited. Each plate solves its own from its
    // own pixels; grafting one plate's bg-neut onto another whose background differs
    // double-corrects it into a colour cast.
    // Carries the donor's SOURCE as well as its numbers: WBSOURCE describes how the triple was
    // DERIVED, and that provenance is a property of the numbers, not of the run that copies them.
    // Re-deriving it from "did SPCC run here" stamps SKYBG onto an inherited photometric
    // calibration -- which is exactly the misreport the card exists to prevent.
    ColourCalibration? InheritedWhiteBalance = null,
    // How far apart in sensor temperature two lights of one target may sit and still stack into ONE
    // master. The default, 0, is the behaviour this option was added beside: a light group carries
    // MasterGroupKey's temperature ROUNDED TO THE DEGREE, so a night whose cooler drifted from 13.7
    // to 12.1 C (a real SV605CC session, 2025-10-15) came out as three masters of 49, 18 and 4 frames
    // with three references and three canvases, which no later step can put back together. With a
    // tolerance, frames of one target are sorted by temperature and split only where consecutive
    // readings are FURTHER apart than this (single-linkage clusters), so a drift stays whole and a
    // genuinely different night (8 C against 12 C) still separates; the cluster's key carries its
    // median temperature, rounded, which is what the dark match and the slug then see. Two degrees
    // covers a cooled camera's drift over a night at roughly a quarter of one dark-current doubling.
    double LightGroupTemperatureToleranceC = 0,
    // The resampling kernel that places each frame on the reference grid. Clamped Lanczos-3 is the
    // default since 7.1 (decided 2026-09-12): it keeps a 2 px star's width where bilinear, every
    // master built before R1, adds phase times one minus phase of a pixel's variance per axis, about
    // a pixel of FWHM in quadrature at 2 px seeing; the clamp bounds the ring the plain kernel draws
    // on a debayered OSC plane, where every star is a spike (13 percent of the peak, measured). The
    // measurements: docs/plans/deconvolver-training.md, R1, and the enum's own remarks.
    WarpInterpolation WarpInterpolation = WarpInterpolation.Lanczos3Clamped,
    // A frame named MAYBE_CLOUD_ (the session suspects cloud, #1977) is left out by default, never
    // read; true feeds them in with the rest. A suspicion is not a BAD_ reject, so this is its own switch.
    bool IncludeSuspectedCloud = false,
    // Leave out the lights the viewer's grade calls cloud or twilight (CloudRejection, LightGrading.Verdict, #1981): each light is
    // graded on its calibrated frame before normalization, which would erase the night-sky term, and every frame dropped is
    // logged with the verdict's own words and marked SkippedCloud in the manifest. ON by default since two of the owner's labelled
    // nights read the same through the stacker as through the viewer: 490 of 506 frames, 4 unmarked frames dropped (2026-09-10 and
    // 09-12, docs/plans/stacking.md, section O).
    bool RejectCloud = true,
    // Place red and blue on green per frame before integration (#1993): the measure pass reads each colour's centroid offset
    // from green on the frame's own stars (Image.ChannelOffsets), and the debayered paths warp each colour plane by its own
    // shift while the drizzle deposits each photosite colour by its own, so atmospheric dispersion and lateral colour that
    // change with altitude do not fringe the stars. ON by default; off integrates every colour by the frame's transform alone.
    bool AlignColours = true)
{
    /// <summary>
    /// The demosaic of colour lights that are not drizzled, for they are too few or lie on each other: MHC, each value held between its neighbours (#2787). A stack's colours are measured on its
    /// stars, so the demosaic has to leave each star its colour. AHD, which was the default until 2027, levels red and blue against green by the sky and smooths the differences between the colours
    /// away: over three nights it kept 20 to 76 % of those between the bright stars, held MHC 91 to 122 %, a drizzle being 100.
    /// </summary>
    public const DebayerAlgorithm DefaultDebayer = DebayerAlgorithm.MHCHeld;

    /// <summary>
    /// Files the person says are another kind of frame than the scan took them for (#2553, <see cref="FrameReassignment"/>):
    /// the scan sets each one's kind before any group or calibration is made. Empty (the default) leaves every file as the
    /// cards and the folder named it.
    /// </summary>
    public ImmutableArray<FrameReassignment> Reassigned { get; init; } = ImmutableArray<FrameReassignment>.Empty;

    /// <summary>
    /// Lights the person left out by hand, each as its place inside <see cref="DataRoot"/> (forward slashes, as
    /// <see cref="FrameReassignment.Path"/> names a file). The stack leaves each out before the quality gate draws its lines, so a
    /// hand-rejected light sets no baseline, and records it as <see cref="FrameFate.SkippedHandReject"/>.
    /// </summary>
    public ImmutableArray<string> RejectedByHand { get; init; } = ImmutableArray<string>.Empty;

    /// <summary>
    /// Lights the person kept by hand, each as its place inside <see cref="DataRoot"/>: a light on this list is never left out by the
    /// quality gate or the cloud judge (the log says so), which is how a light the gate dropped is put back. A hand reject wins over it.
    /// </summary>
    public ImmutableArray<string> KeptByHand { get; init; } = ImmutableArray<string>.Empty;

    /// <summary>
    /// Grade only (#2649): each group is scanned, calibrated and measured, and judged by the quality gate and the cloud judge on those
    /// numbers, and then the group ends: nothing is registered, integrated or written beyond the calibration masters. Each
    /// <see cref="GroupResult.Measured"/> carries what every light measured and the verdict, which the workbench's Grade step keeps.
    /// </summary>
    public bool MeasureOnly { get; init; }

    /// <summary>
    /// Where the calibration masters are built and taken from; null for <c>masters</c> inside <see cref="OutputDir"/>. A workbench project
    /// shares one folder among its steps (#2567, <see cref="Workbench.OperationInput.MastersFolder"/>), so a master is built once: a master
    /// is taken only where it states the very frames of its set.
    /// </summary>
    public string? MastersFolder { get; init; }

    /// <summary>
    /// Calibrate only (#2567): the calibration masters are built (or found already built) and the run ends, no light group processed.
    /// The workbench's Calibrate step.
    /// </summary>
    public bool MastersOnly { get; init; }

    /// <summary>
    /// A grading's verdicts (#2649): for a group whose every matched light the grading judged, the stack leaves out what it left out where it
    /// leaves out a hand reject, records the fate the grade gave (quality or cloud) and the gate's reasons and lines in its manifest, and draws
    /// no gate and judges no cloud of its own, so the lights it stacks are the ones the grade kept. A light kept by hand is stacked all the
    /// same. A group with a light the grading never saw (the stack's settings take lights the Grade step's did not) is judged by the stack
    /// itself, and says how many. Null for a stack no grading went before.
    /// </summary>
    public GradeVerdicts? Graded { get; init; }

    /// <summary>
    /// Judge cloud against the clear nights this computer keeps (<c>LightGradeReferenceStore</c>, #1976), where the
    /// host hands the pipeline its data folder. ON by default. Off judges on the group's own baselines alone, so the
    /// masters follow from the frames and the options: what a workbench step runs with (#2467), and the verb's
    /// <c>--no-clear-night-references</c>.
    /// </summary>
    /// <remarks>A property and not one more parameter: the constructor every caller compiled against stays.</remarks>
    public bool ClearNightReferences { get; init; } = true;

    /// <summary>
    /// Choose an unstated integration strategy from the frames alone, against a fixed nominal host
    /// (<see cref="IntegrationProbe.ToNominalHost"/>), and refuse in words where this computer cannot fit the one chosen.
    /// Off (the verb) picks against this computer's free memory and disk. A workbench step runs it on, so its master
    /// follows from its frames and its settings and one step key never holds two masters (#2467).
    /// </summary>
    public bool NominalProbe { get; init; }

    /// <summary>
    /// Whether a drizzle is stated and may be taken: <see cref="ForcedStrategy"/> names one and <see cref="DisableBayerDrizzle"/> is not
    /// set. Where both are set the drizzle is not among the strategies, so nothing is asked or waited for on its behalf.
    /// </summary>
    [MemberNotNullWhen(true, nameof(ForcedStrategy))]
    internal bool StatesADrizzle => ForcedStrategy is { } stated && DrizzleStrategy.Is(stated) && !DisableBayerDrizzle;

    /// <summary>
    /// RAM, in bytes, the stacker plans its strips and frame cache to (<see cref="MemoryBudget"/>); null plans to what
    /// this computer's GC reports. A plan the stacker keeps to, not a cap on the process. The masters are the same bytes
    /// with or without it, so it is never part of a workbench step's key.
    /// </summary>
    public long? MemoryBudgetBytes { get; init; }

    /// <summary>
    /// What a drizzle's frames are added up on: the best graphics card where one will do, unless it is stated. <b>The masters are the same bytes on every device</b>, so it is never part of a workbench
    /// step's key.
    /// </summary>
    public ComputeDevice Device { get; init; }

    /// <summary>
    /// How many lights the measure pass works on at once; null is one for each of this computer's threads, as far as its memory goes (<see cref="StackingPipeline.LightsAtOnce"/>). Never a
    /// part of a result, so of no step's key either: the tests state it to show that.
    /// </summary>
    internal int? LightsAtOnce { get; init; }

    /// <summary>
    /// The comet's track as a file (<see cref="Astrometry.Comets.CometTrack"/>, <c>--comet-track</c>): the run registers on
    /// the body by it and asks no network. The reference frame is still plate-solved, to project the track onto its pixels.
    /// It names its own comet, so it is not given with <see cref="CometDesignation"/>; <see cref="CometRatePxPerHour"/>
    /// still wins over it, as over a designation. Null asks Horizons where a designation is given, as before.
    /// </summary>
    public Astrometry.Comets.CometTrack? CometTrack { get; init; }

    /// <summary>
    /// How the masters' pictures are coloured, which their files then state (<see cref="ImageMeta.Colours"/>). It never changes a linear pixel.
    /// </summary>
    public PictureColours Colours { get; init; }

    /// <summary>
    /// What a master's balance holds to be white; null goes by the filter (<see cref="ColourWhite.For"/>). An inherited balance is brought to it.
    /// </summary>
    public ColourWhite? White { get; init; }

    /// <summary>
    /// Plate-solve each finished master, where the host handed the pipeline a catalogue. ON by default. Off leaves a
    /// master unsolved and still lets a comet run solve its REFERENCE frame, which it needs to place the comet's track:
    /// the verb's <c>--no-plate-solve</c>, and a workbench step, whose solve is a step of its own. Before this the two
    /// solves were one switch, the catalogue's presence, so <c>--no-plate-solve --comet</c> could derive no rate.
    /// </summary>
    public bool SolveMaster { get; init; } = true;

    /// <summary>
    /// The lights show the panels of a mosaic, and all of them go into one picture (docs/plans/wcs-reprojection.md, "A mosaic is one stack"). Which lights show the same panel is read off their
    /// stars, and one of them is plate-solved, which says where on the sky all the panels lie that hang together. Each panel is judged and combined by itself, on one canvas, and then they are joined.
    /// Neither the lights' names nor their exposure, gain or temperature part a group, for each night takes its own masters, and nothing is cropped. OFF by default: a stack then leaves out what shares less than a third of its picture with the reference.
    /// </summary>
    public bool Mosaic { get; init; }

    /// <summary>Why a mosaic cannot be stacked with these options, in words; null where it can, and where none is asked for.</summary>
    public string? MosaicRefusal => !Mosaic ? null
        : CometRatePxPerHour is not null || CometDesignation is not null || CometTrack is not null ? "a mosaic is laid on the stars, and a comet moves among them: stack one or the other"
        : RemoveStarsPerFrame ? "a mosaic's panels are joined by the stars they share, so it cannot be stacked from photos whose stars were removed"
        : SplitByPierSide ? "a mosaic is one picture, so the two sides of the meridian cannot be stacked apart: leave one of the two out"
        : ManifestPath is { Length: > 0 } ? "a manifest says where the photos of an ordinary stack lie, and a mosaic finds its own places: leave the manifest out"
        : null;
}


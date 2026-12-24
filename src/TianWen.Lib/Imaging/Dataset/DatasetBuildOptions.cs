using System;
using System.Collections.Immutable;
using System.IO;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Dataset;

/// <summary>
/// Options for the training-dataset builder (<c>tianwen dataset build</c>). See
/// docs/plans/ai-denoise-deconv.md §2.4. Contract: NOTHING here defaults to a
/// machine-specific value: archive locations are required parameters supplied by the
/// caller, behavioural knobs carry portable defaults only.
/// </summary>
public sealed record DatasetBuildOptions
{
    /// <summary>Archive roots to scan (required, repeatable on the CLI). No default.</summary>
    public required ImmutableArray<string> ArchiveRoots { get; init; }

    /// <summary>Output root for tiles/manifest/masters-cache/stats (required). No default.</summary>
    public required string OutputDir { get; init; }

    /// <summary>Lights below this exposure are excluded (planetary/lucky bursts). Default 10 s.</summary>
    public TimeSpan MinExposure { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Lights above this exposure are excluded; null (the default) keeps every length. It was
    /// 300 s until 2026-10-04, standing in for a product test: a live stack reports its ACCUMULATED
    /// exposure (SharpCap, ASTAP), so a cap kept them out, and it kept out every genuine long sub with
    /// them (a CCD's 900 s RGB and 1,800 s H-alpha lights, LDN 1622). The product gate now knows those stacks by
    /// their headers (<see cref="FrameInfo.IsIntegration"/>); on the bake roots the cap was catching
    /// nine frames, all products, and the product cards catch every one.</summary>
    public TimeSpan? MaxExposure { get; init; }

    /// <summary>Case-insensitive wildcard on INSTRUME; matching frames are excluded.
    /// Default excludes simulator cameras (synthetic frames would poison the noise model, 
    /// a real N.I.N.A. "Camera V3 simulator" session was found in the reference archive).</summary>
    public string ExcludeInstrumePattern { get; init; } = "*simulator*";

    /// <summary>Case-insensitive wildcard on OBJECT; matching lights are excluded. Empty (the
    /// default) disables the gate. Sessions are grouped by target (see
    /// <see cref="ImagingSession.Target"/>), so this drops one target cleanly even when it shares
    /// a dated LIGHT folder with other pointings, e.g. <c>*vela*</c> removes the Vela SNR frames
    /// that live alongside HD 71272 + RCW 27 in one N.I.N.A. night.</summary>
    public string ExcludeObjectPattern { get; init; } = "";

    /// <summary>Case-insensitive wildcards matched against each PATH SEGMENT; a frame under a
    /// matching directory is excluded. Belt-and-braces on top of the header gates for
    /// processed-data directories whose frames still carry Light-like headers
    /// (SharpCap AutoSave live stacks, PixInsight workspaces).</summary>
    public ImmutableArray<string> ExcludePathSegments { get; init; } =
        ["autosave", "proc*", "reproc", "pixinsight", "pi_swap"];

    /// <summary>Sessions with fewer gated lights than this are skipped (too few for
    /// registration + a meaningful master). Default 10.</summary>
    public int MinSubsPerSession { get; init; } = 10;

    /// <summary>
    /// Session ids FORCED into the held-out test split whatever their hash bucket says, for a
    /// judgement the hash cannot make.
    /// </summary>
    /// <remarks>
    /// <para>The case this exists for: a night whose field rotation is strong enough that the stacked
    /// canvas is mostly partial coverage. It is worthless as a TRAINING example, because the wedges
    /// where only a few subs reached are a canvas artefact rather than sky, and it is valuable as a
    /// TEST fixture, being exactly the input the auto-crop and the gradient remover have to survive.
    /// Dropping the session would throw the fixture away; leaving it in training would teach the net
    /// the artefact.</para>
    /// <para>It can only force INTO test, never out, so adding an id cannot move any other session
    /// between train and test and cannot invalidate a past eval number.</para>
    /// </remarks>
    public ImmutableArray<string> AlwaysHeldOutSessions { get; init; } = [];

    /// <summary>
    /// Session ids left out of the dataset altogether: never grouped into a session, so never built,
    /// never in the split, and on a resume their rows leave the tile manifest (their tiles stay on disk,
    /// unlisted, so taking an id back out of the list and resuming rebuilds the session).
    /// </summary>
    /// <remarks>
    /// <para>Held out is "score it, never train on it"; excluded is "neither". Matched as a held-out id is
    /// (<see cref="DatasetSplitWriter.NamesSession"/>): the id, the night's id for its flip sides, or either
    /// before the session gained a <c>FILTER</c>.</para>
    /// <para>It lives in <see cref="DatasetParameters"/> and nowhere on the command line: leaving a session
    /// out is a judgement about the data, true for every future bake, and a flag holds it only as long as
    /// someone retypes it.</para>
    /// </remarks>
    public ImmutableArray<string> ExcludedSessions { get; init; } = [];

    /// <summary>
    /// The store whose split this bake keeps: a session that store knew stays in its set (matched by its id,
    /// or by its id before it gained a <c>FILTER</c> card), a new one takes its hash. Null means the output
    /// store itself; a fresh store names the one it replaces, or its split is drawn anew.
    /// </summary>
    public string? SplitFrom { get; init; }

    /// <summary>
    /// Case-insensitive wildcards on the session id (the <see cref="ExcludeObjectPattern"/> matching):
    /// on a resume a matching session is rebuilt even when its inputs and recipe are unchanged.
    /// </summary>
    /// <remarks>
    /// For a change that reaches only some sessions without moving any input: a solver that now
    /// places a field it refused (the dense 24 mm masters of 2026-09-25) rebuilds their masters with a
    /// WCS while every other session resumes. Deliberately NOT part of <see cref="RecipeKey"/>: it
    /// decides WHICH sessions are redone, never what a session's outputs are.
    /// </remarks>
    public ImmutableArray<string> RebuildSessionPatterns { get; init; } = [];

    /// <summary>
    /// Case-insensitive wildcards on the session id (the <see cref="RebuildSessionPatterns"/> matching): when any
    /// are given, only matching sessions are built. Empty builds every session.
    /// </summary>
    /// <remarks>
    /// For a store of a few named sessions, such as the eval fields re-baked by a recipe change, built from the SAME
    /// roots, so calibration resolves exactly as in the full bake. The pinned split is still written over every
    /// session the archive holds, so a subset store holds out the same sessions the full one does. Not part of
    /// <see cref="RecipeKey"/>: it decides which sessions are built, never what a session's outputs are.
    /// </remarks>
    public ImmutableArray<string> SessionPatterns { get; init; } = [];

    /// <summary>MAD threshold (standard-deviation-equivalent units) for the session-relative
    /// quality gate (<see cref="SessionFrameAnalyzer.ApplyGate"/>); the stacker's
    /// <c>--quality-reject-sigma</c> semantics. 0 disables the relative gate
    /// (zero-star frames are still rejected). Default 3.</summary>
    public float QualityRejectSigma { get; init; } = FrameQualityFilter.DefaultSigma;

    /// <summary>
    /// Sigma above the master dark's own background at which a pixel is masked out of drizzle
    /// deposition (<see cref="Calibration.BadPixelDetection.BuildMaskFromDark"/>), matching the
    /// stacker's <c>--hot-pixel-sigma</c>. 0 disables. Default 8.
    /// <para><b>Not redundant with dark subtraction</b>, which is the assumption that let hot
    /// pixels into 45 of 64 drizzled masters. <see cref="Calibration.Calibrator"/> now rescales the
    /// dark's thermal component to the light's EXPOSURE (<c>DarkScale</c>), but that closes only one
    /// of three holes: temperature is still not compensated (dark current roughly doubles per 6 C),
    /// and many hot pixels are non-linear or telegraph-noise unstable, so no scaling of any kind
    /// removes them. Measured on this archive, exposure scaling moves almost nothing in the bulk
    /// anyway: on all three sensors the master dark's median EQUALS the master bias's median to the
    /// ADU, so there is no bulk thermal signal to rescale and the arithmetic only ever moves
    /// defective pixels. Drizzle's own clip is no substitute: it rejects a sample that disagrees
    /// with the rest of its cell, and a hot photosite on an undithered session lands in the same
    /// cell every frame, where it IS the rest of the cell. That leaves the mask as the defence.</para>
    /// <para><b>A ceiling, not the threshold.</b> Sigma multiplies a quantized MAD and so is not
    /// portable between darks: 8 recovered 32.95% of one ASI533's consensus defect set from its
    /// gain-121 master dark and 74.77% from its gain-252 one. The detector walks this value DOWN to
    /// a defect budget, which brings both to 86-89%, so raising it does not tighten the mask the
    /// way it reads.</para>
    /// </summary>
    public float HotPixelSigma { get; init; } = 8f;

    /// <summary>The resampling kernel that places each sub on the session canvas, handed to
    /// <see cref="SessionRegistrar.RegisterAsync"/> and so the same choice the stacker makes. Clamped
    /// Lanczos-3 since 7.1; every store baked before it is bilinear, about a pixel of FWHM in
    /// quadrature at 2 px seeing, and E3 trains on tiles cut from those masters, which is why a bake
    /// states its kernel (the launcher's <c>bake-provenance.json</c> records the argument).</summary>
    public WarpInterpolation WarpInterpolation { get; init; } = WarpInterpolation.Lanczos3Clamped;

    /// <summary>The demosaic a colour session's subs are measured and warped by when the session is not Bayer-drizzled, handed to
    /// <see cref="SessionRegistrar.RegisterAsync"/>. VNG by default, as every store so far was baked. On a small star VNG widens red
    /// and blue by about a fifth against green and takes about a quarter of their light, which leaves a purple rim round the star in
    /// the master (#2787); <see cref="DebayerAlgorithm.MHCHeld"/> stays near what the photosites hold. Only a demosaic that keeps
    /// three colour planes and names one method: <see cref="IsStoreDebayer"/> says which.</summary>
    public DebayerAlgorithm Debayer { get; init; } = DebayerAlgorithm.VNG;

    /// <summary>Whether <paramref name="debayer"/> can be a store's <see cref="Debayer"/>: one named method that keeps colour. Not
    /// <see cref="DebayerAlgorithm.None"/> or <see cref="DebayerAlgorithm.BilinearMono"/> (a colour session must come out in colour)
    /// nor <see cref="DebayerAlgorithm.Auto"/> (a store states one choice). A list of the allowed, so a new demosaic is let in on
    /// purpose.</summary>
    public static bool IsStoreDebayer(DebayerAlgorithm debayer)
        => debayer is DebayerAlgorithm.VNG or DebayerAlgorithm.AHD or DebayerAlgorithm.MHC or DebayerAlgorithm.MHCHeld;

    /// <summary>The fewest registered subs a colour session is Bayer-drizzled from, beside a matched dark; under it the session is
    /// demosaiced and warped. The default is the stacker's own (<see cref="DrizzleStrategy.AutoSelectMinFrameCount"/>), which answers
    /// red and blue coverage for a user's stack of unknown dither. Training wants photosites, not interpolated values, so a bake may
    /// go lower (#1996): October 2026's drizzled pier sides have no hole in red or blue from 13 subs up wherever the side covers.</summary>
    public int DrizzleMinFrames { get; init; } = DrizzleStrategy.AutoSelectMinFrameCount;

    /// <summary>Keep-floor for the quality gate: the maximum fraction of a session's frames the
    /// gate may reject before the severity-ranked floor engages. Dataset building favours purity over
    /// yield (there are 20k+ subs to draw from, so dropping a few good frames to keep clouded ones
    /// out is the right trade), and that judgement is now the SHARED default rather than an
    /// override: <see cref="FrameQualityFilter.DefaultMaxRejectFraction"/>.</summary>
    public float QualityMaxRejectFraction { get; init; } = FrameQualityFilter.DefaultMaxRejectFraction;

    /// <summary>Tile edge length in pixels. Must match the inference tiling contract
    /// (<c>ChunkedInference</c> default 256).</summary>
    public int TileSize { get; init; } = 256;

    /// <summary>Upper bound of sampled grid cells per session (structure-biased sampling).</summary>
    public int CellsPerSession { get; init; } = 300;

    /// <summary>Sub tiles exported per sampled cell (bounds dataset size; any two subs of a
    /// cell form a Noise2Noise pair).</summary>
    public int SubsPerCell { get; init; } = 8;

    /// <summary>Fraction of sessions held out as the pinned TEST split (<see cref="DatasetSplitWriter"/>).
    /// By session, never by tile. Default 0.15.</summary>
    public double TestFraction { get; init; } = 0.15;

    /// <summary>When true, a session that resolves NO master dark is skipped rather than registered
    /// uncalibrated. An uncalibrated N2N pair shares the sensor's fixed-pattern dark signal, which
    /// correlates between the two subs and violates the noise-independence assumption, so it is not
    /// a valid training sample. Drops e.g. a camera with no matching dark library in the archive (a
    /// Newtonian rig whose darks were never shot). A resolved dark that is only an imperfect match
    /// (wrong gain, or a shorter exposure than the light) still counts as calibrated; this gate is
    /// about the presence of a dark, not its quality. Default false (preserve the prior
    /// register-everything behaviour + existing tests).</summary>
    public bool RequireDarkCalibration { get; init; } = false;

    /// <summary>When true, a dark whose gain is KNOWN and differs from the session's lights is
    /// rejected outright (not merely score-penalised), so a wrong-gain dark is never silently
    /// substituted: the fixed-pattern amplitude a dark subtracts is gain-dependent, so a
    /// mismatched-gain dark mis-scales it and weakens N2N validity. An unknown gain on either side
    /// stays a wildcard (a header-less library is not dropped). Pairs naturally with
    /// <see cref="RequireDarkCalibration"/>: strict-gain narrows the candidates, require-dark then
    /// skips a session left with none. Flats are unaffected (flat division normalises gain away).
    /// Default TRUE (flipped 2026-08-17): gain is a discrete axis like sensor and geometry, and a
    /// wrong-gain dark leaves a residual fixed pattern CORRELATED between the two subs of an N2N
    /// pair, the exact independence violation the temperature gate's doc below describes. Pass
    /// false only to deliberately accept wrong-gain darks (e.g. salvaging a camera whose same-gain
    /// library was never shot).</summary>
    public bool RequireGainMatch { get; init; } = true;

    /// <summary>Maximum |dark - light| sensor temperature, in degrees C, for a dark to be a
    /// candidate at all. Null (default) keeps the prior behaviour, where temperature only weights
    /// the score and there is no cutoff.
    ///
    /// <para><b>Why a score is not enough.</b> Dark current roughly doubles per 6 C, so a dark shot
    /// far from the light's temperature under-subtracts by a large factor: 17 C off is about 7x.
    /// Every other axis (exposure, dimensions, camera, and with <see cref="RequireGainMatch"/> the
    /// gain) is a hard gate, so a same-gain, same-exposure dark 17 C too cold passes every gate and
    /// then wins on score, because it is the ONLY candidate. It is then recorded as calibrated. The
    /// residual fixed pattern that leaves behind is <b>correlated between both subs of an N2N
    /// pair</b>, which is precisely the independence the training objective assumes, so the sample
    /// is worse than useless: the model learns to reproduce the residual rather than average it
    /// away.</para>
    ///
    /// <para>Pairs with <see cref="RequireDarkCalibration"/> exactly as
    /// <see cref="RequireGainMatch"/> does: this narrows the candidates, require-dark then skips a
    /// session left with none. A frame with no temperature header on either side stays a wildcard,
    /// so a header-less library is not silently dropped.</para>
    ///
    /// <para>Portable default is null rather than a number: the right tolerance is a property of
    /// the sensor's dark current, not of this tool. The operator's runner picks it (the reference
    /// archive uses 1 C for the ASI533 and 3 C for the SV605CC).</para></summary>
    public double? MaxDarkTemperatureDelta { get; init; }

    /// <summary>Case-insensitive wildcard on the SWCREATE header; when non-empty, only LIGHTS whose
    /// creating software matches are kept (e.g. <c>*N.I.N.A.*</c> to exclude SharpCap planetary/EAA
    /// captures that carry Light-like headers but were never meant for deep-sky training).
    /// <b>Applies to lights only</b>: calibration frames are matched by sensor/optics headers
    /// regardless of authoring software, so a master dark authored by any tool still resolves. Empty
    /// (the default) disables the gate.</summary>
    public string SoftwareIncludePattern { get; init; } = "";

    /// <summary>When true, a stopped run continues where it left off: the existing manifest is the
    /// checkpoint (kept, not regenerated), and any session whose tiles are already listed in it is
    /// skipped wholesale: a session's rows are appended in one block as the LAST step of its
    /// export, so "rows present" means "fully exported". The session a stop interrupted mid-export
    /// has no rows and re-runs cleanly (deterministic tile names overwrite its partial files).
    /// Assumes the SAME archive roots and gates as the interrupted run; changed options make the
    /// checkpoint's session set stale. A skip additionally requires the tiles to still be PRESENT on
    /// disk (count matching the manifest); the manifest is a claim about the past, not proof, and a
    /// session whose tiles went missing is re-registered rather than silently counted. The PSF/noise
    /// report accumulates across runs via <see cref="DatasetPsfStore"/>, so a resumed run no longer
    /// narrows it; a session with tiles but no stored PSF record needs
    /// <see cref="FillMissingPsf"/>. Default false (fresh manifest, prior behaviour).</summary>
    public bool Resume { get; init; } = false;

    /// <summary>
    /// When true, a session whose tiles are already exported but which has NO record in
    /// <see cref="DatasetPsfStore"/> is re-registered so its PSF/noise stats can be measured, and its
    /// tiles are left exactly as they are (no re-export, no manifest rows). But for a session that an older
    /// recipe made (<see cref="DatasetSessionLedger.RecipeVersion"/>): that one is made again whole, tiles and all.
    ///
    /// <para>Opt-in because it is expensive and the cost is invisible from the outside: the
    /// field-radius profile is measured on the session MASTER, which only exists as the output of
    /// register + integrate, so recovering it costs the same as building the session in the first
    /// place. A plain resume must stay a fast skip, so it reports how many sessions are missing PSF
    /// records and leaves the choice to the caller. Default false.</para>
    ///
    /// <para><b>The name says what it does, and only that</b> (#557). It was <c>--regen-psf</c>, which
    /// promised a re-measure it never did: a session that already has a record is decided before this
    /// is read, and a 2026-08-11 re-run needed the store rotated aside by hand to make the flag do
    /// anything. Re-measuring a record that exists is <see cref="ForcePsfRemeasure"/>.</para>
    /// </summary>
    public bool FillMissingPsf { get; init; } = false;

    /// <summary>
    /// When true, each integrated session master is written to
    /// <c>&lt;out&gt;/session-masters/&lt;sessionSlug&gt;.fits</c> and kept.
    ///
    /// <para><b>The master is the only perishable artifact a run produces.</b> Scratch is wiped per
    /// session, so afterwards the master exists nowhere, and every statistic measured ON it (the
    /// field-radius PSF profile, which is the input to the deconvolver's position-varying sweep) can
    /// then only be recovered by registering the whole session again. That has cost two full 7h16m
    /// re-runs in two days: once for a star-detection fix, once for an FWHM estimator fix. Neither
    /// re-derived anything that needed the SUBS; both needed only the master, which the run had
    /// already built and thrown away.</para>
    ///
    /// <para>Costs about 108 MB per session (union canvas, RGB float32), so roughly 5.4 GB for a
    /// 50-session archive, against re-registration at ~9 minutes per session. Defaults to
    /// <c>true</c>: the asymmetry is stark enough that keeping it is the sane default, and a caller
    /// that genuinely cannot spare the disk can turn it off deliberately.</para>
    ///
    /// <para><b>What this does NOT cover:</b> the per-sub PSF distribution
    /// (<c>SessionPsf.SubFwhm</c>) comes from the analysis pass over every sub, not from the master,
    /// so re-deriving that half still needs a calibrate + detect sweep of the subs. Much cheaper than
    /// register + integrate, but not free. Retaining masters makes the field-radius half nearly free
    /// and leaves the per-sub half a separate question.</para>
    /// </summary>
    public bool RetainSessionMasters { get; init; } = true;

    /// <summary>
    /// Parent directory for the per-session warped-sub scratch. Empty (the default) puts it at
    /// <c>&lt;out&gt;/_scratch</c>, beside the tiles; otherwise scratch lands in
    /// <c>&lt;ScratchRoot&gt;/_scratch</c>. Only ever that subdirectory is created and deleted, so
    /// pointing this at an existing directory cannot take the directory itself with it.
    ///
    /// <para><b>Why this is worth a knob: scratch is the build's dominant I/O by a wide margin, and
    /// it is pure churn.</b> Registration warps every sub onto the union canvas and persists it as a
    /// float32 FITS (~117 MB each on a 3250x3060x3 canvas), the integrator reads them all back, and
    /// the lot is deleted when the session ends. A 200-sub session therefore writes and re-reads
    /// roughly 47 GB that nothing outside that session will ever look at.</para>
    ///
    /// <para>Measured on this dev box 2026-08-11, mid-run: the archive and output live on a USB
    /// <b>hard disk</b> sustaining ~37 MB/s with a disk queue length of 1.67 (saturated, requests
    /// waiting), while the process used <b>12% of a 16-core CPU</b>. The build was entirely I/O-bound
    /// on spinning rust, at ~11 minutes per session. Pointing scratch at an NVMe volume moves the
    /// churn off the slow disk and leaves only the archive reads and the tile writes there. Size the
    /// target for the largest single session, not the archive: peak is subs x canvas bytes, so allow
    /// ~40 GB for a 300-sub session.</para>
    ///
    /// <para>Confirmed the same day by sampling both disks through one session with scratch on NVMe:
    /// the warp phase wrote at <b>400-564 MB/s</b> (against the 37 MB/s the same writes got on the
    /// hard disk) with the slow disk completely idle, the integrator then read scratch back at
    /// ~300 MB/s, and the slow disk went busy again only for the next session's raw lights at
    /// 22-38 MB/s. <b>So the remaining slow-disk traffic is the archive reads: the lights live
    /// there.</b> Do not read a busy archive disk as evidence this setting is not working; check that
    /// the scratch volume is the one taking the write burst. What CAN be taken off the critical path is
    /// WHEN those reads happen: <see cref="StageLights"/> copies the next session's lights here while
    /// the current one bakes (2026-09-24).</para>
    /// </summary>
    public string ScratchRoot { get; init; } = "";

    /// <summary>
    /// Copy the next session's raw lights to <c>&lt;ScratchRoot&gt;/_stage</c> while the current one
    /// bakes, and read them from there (<see cref="SessionStager"/>). On by default: a session reads
    /// its lights at least four times, the archive disk is the slow one here, and the copy of session
    /// k+1 overlaps session k's compute. A session whose lights already sit on the scratch volume, or
    /// would not fit beside the stager's reserve, is read from the archive as before, so turning this
    /// off (<c>--no-stage-lights</c>) is only for measuring what it buys.
    /// </summary>
    public bool StageLights { get; init; } = true;

    /// <summary>
    /// Remember every archive root's FITS headers between scans (<see cref="FitsHeaderIndex"/>) under
    /// <see cref="HeaderIndexDirectory"/>, so a rescan reads only the files that changed. On by default:
    /// a cold scan of this archive's 35,000 headers off its USB disk took 26 minutes (2026-09-24) and
    /// preceded every bake. <c>--no-header-index</c> reads every header, for measuring what it buys.
    /// </summary>
    public bool UseHeaderIndex { get; init; } = true;

    /// <summary>Where the header indexes live: <c>&lt;ScratchRoot&gt;/_header-index</c> (the fast local
    /// disk, which outlives any one output store), else beside the output. Never inside
    /// <c>_scratch</c>, which is wiped after every session.</summary>
    public string HeaderIndexDirectory =>
        Path.Combine(string.IsNullOrWhiteSpace(ScratchRoot) ? OutputDir : ScratchRoot, "_header-index");

    /// <summary>
    /// Re-measure the PSF/noise record for exported sessions <b>even when one already exists</b>,
    /// replacing it. Tiles are left untouched, but for a session of an older recipe that has no retained master to
    /// measure, or no record yet: that one is made again whole, tiles and all.
    ///
    /// <para>Distinct from <see cref="FillMissingPsf"/>, which fills GAPS: that one only
    /// touches sessions the report does not cover, so it is idempotent, converges, and costs nothing
    /// on a second run. It cannot express the case this exists for, because the sessions whose
    /// records are wrong are precisely the ones that HAVE a record.</para>
    ///
    /// <para><b>Use it when the measurement itself changed</b>, which is the only time it is correct:
    /// a new FWHM estimator, a different star-detection path, a changed radius binning. It costs a
    /// full re-registration of every exported session, so it is never implied by anything and
    /// defaults off. Before this existed the only way to force a re-measure was to delete
    /// <c>stats/psf-sessions.jsonl</c> by hand, which also threw away the records of sessions that
    /// were still fine.</para>
    ///
    /// <para>Safe to append rather than rewrite: <c>DatasetPsfStore</c> is last-wins by session id by
    /// design, so a re-measure adds a line and the earlier record stays readable for comparison.</para>
    /// </summary>
    public bool ForcePsfRemeasure { get; init; }

    /// <summary>
    /// Re-run the MEASURE stage alone for every exported session that already has a record, and
    /// rewrite that record's per-sub arrays: the widths, and the per-sub identity (file, epoch, computed
    /// air mass, header air mass) that records written before 2026-09-07 do not carry. The master-derived
    /// fields are carried over from the prior record untouched, because the master has not changed.
    ///
    /// <para><b>Why a third switch.</b> <see cref="ForcePsfRemeasure"/> re-measures the MASTER, cheaply
    /// from the retained file, and can only carry the sub arrays through, since a master cannot say
    /// which frames made it; giving the subs an identity therefore needs the frames read again, and the
    /// full re-registration that implies costs about ten minutes a session against about two for the
    /// measure stage (measured over the 2026-09-full bake: 112 s a session, 147 minutes for 79, against
    /// 13.3 hours). This runs only that stage.</para>
    ///
    /// <para>The subs it describes are the quality gate's SURVIVORS, not the registered set (the record
    /// says so in <c>SessionPsf.SubSelection</c>); which survivors would have failed to register is
    /// exactly the expensive half this skips. Sessions with no record are left alone (that is
    /// <see cref="FillMissingPsf"/>'s job), and it is refused together with
    /// <see cref="ForcePsfRemeasure"/>: run them as two passes, subs first, so the forced master
    /// re-measure has an identity to carry.</para>
    /// </summary>
    public bool RemeasureSubs { get; init; }

    /// <summary>
    /// The observing site, in decimal degrees, for a light whose header carries NO site: the per-sub air
    /// mass (<c>SessionPsf.SubAirmass</c>) is computed from it where <c>SITELAT</c>/<c>SITELONG</c> are
    /// absent, and the record marks that it was (<c>SessionPsf.SubSiteFromFallback</c>). A header site
    /// is never overridden. Null (the default) leaves such subs at NaN, as before.
    ///
    /// <para><b>Why.</b> Every SharpCap capture in this archive writes target coordinates and
    /// <c>DATE-OBS</c> and no site at all, so 27 of 79 sessions had no computed air mass (E2.9,
    /// 2026-09-07, <c>docs/known-limitations.md</c>). The value is the caller's assertion about where
    /// the archive was shot, which is why it is an explicit switch rather than a profile default and
    /// why the record says which sessions leaned on it.</para>
    /// </summary>
    public (double LatitudeDeg, double LongitudeDeg)? FallbackSite { get; init; }

    /// <summary>
    /// Re-render the PSF/noise report from <see cref="DatasetPsfStore"/> and stop. No archive scan,
    /// no registration, no export; nothing is measured and no tile is touched.
    ///
    /// <para><b>Why it has to skip discovery.</b> A normal run filters the report to the sessions
    /// the current scan found, which is why it must walk every FITS header first -- ~19k of them on
    /// a USB spindle, seek-bound and the dominant cost of a re-run. Report-only takes its session
    /// set from the tile manifest instead: that is the record of what was actually exported into
    /// this output directory, which is exactly what the report should describe, and reading it is
    /// one sequential pass over a single file.</para>
    ///
    /// <para>It exists because the report is derived state with inputs that legitimately change
    /// without the measurements changing -- a telescope alias (<see cref="TelescopeAliases"/>), a
    /// rendering fix, a re-tuned bin count. Before this, correcting any of those cost a full
    /// archive scan, so "just re-render the report" was true in principle and expensive in
    /// practice.</para>
    ///
    /// <para>Sessions with tiles but no stored PSF record are reported as missing exactly as a
    /// normal run reports them; report-only cannot fix that, because measuring needs the master.</para>
    /// </summary>
    public bool ReportOnly { get; init; }

    /// <summary>
    /// The options that shape what a session's OUTPUTS are, as one string, for the session ledger's
    /// fingerprint (<see cref="DatasetSessionLedger.FingerprintOf"/>). Membership options (exposure
    /// bounds, exclusions, the minimum sub count as a discovery filter) are left out on purpose: a
    /// change there changes WHICH lights a session has, and the lights are fingerprinted themselves.
    /// Run-mode switches (resume, regen, remeasure, report-only, scratch root) describe the run, not
    /// the outputs, and are left out for the same reason. <b>A new option that changes what a session
    /// produces for the same lights is added here</b>, or a resume will keep the old outputs.
    /// </summary>
    public string RecipeKey() => string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"gate:{QualityRejectSigma}/{QualityMaxRejectFraction}|hot:{HotPixelSigma}|warp:{WarpInterpolation}|tiles:{TileSize}/{CellsPerSession}/{SubsPerCell}|cal:{RequireDarkCalibration}/{RequireGainMatch}/{MaxDarkTemperatureDelta?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"}|retain:{RetainSessionMasters}")
        // Only where it is not the default, so a store baked before the option keeps its key.
        + (DrizzleMinFrames == DrizzleStrategy.AutoSelectMinFrameCount ? "" : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"|drizzle-min:{DrizzleMinFrames}"))
        + (Debayer == DebayerAlgorithm.VNG ? "" : $"|debayer:{Debayer}");
}

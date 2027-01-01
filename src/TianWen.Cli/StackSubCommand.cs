using System;
using System.Collections.Generic;
using System.CommandLine;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.Comets;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using TianWen.UI.Abstractions;

namespace TianWen.Cli;

/// <summary>
/// <c>tianwen stack &lt;data-root&gt;</c> -- end-to-end stacking against a
/// folder of FITS lights + calibration. Wraps
/// <see cref="StackingPipeline"/> with arg parsing. The preview PNG + split-plate
/// TIFFs are rendered inside the pipeline (<see cref="MasterPostProcessor"/>), so no
/// renderer is composed here.
/// </summary>
internal sealed class StackSubCommand(
    IConsoleHost consoleHost,
    ILogger<StackingPipeline> pipelineLogger,
    ICelestialObjectDB catalogDb,
    TianWen.Lib.Imaging.Enhancement.SharpenPipeline sharpenPipeline,
    // The data folder the viewer's clear-night references (#1976) are read from, so the stack judges cloud as the viewer does.
    TianWen.Lib.Devices.IExternal external,
    // Optional: --remove-stars needs it, nothing else does, and a host that registered no AI backend
    // must still be able to run an ordinary stack.
    TianWen.Lib.Imaging.Enhancement.IStarRemover? starRemover = null,
    // Optional too: without it every stack is added up by the processor.
    IGraphicsCards? graphicsCards = null)
{
    /// <summary>
    /// The frame quality gate's sigma when <c>--quality-reject-sigma</c> is not typed: the record's own default, read from it
    /// rather than restated (<c>FrameQualityFilter</c>, where the number lives, is internal to TianWen.Lib).
    /// </summary>
    private static readonly float? DefaultQualityRejectSigma = new StackingOptions(string.Empty, string.Empty).QualityRejectSigma;

    /// <summary>
    /// The drizzle knobs when <c>--drizzle-pixfrac</c> and <c>--drizzle-min-frames</c> are not typed: the record's own, read from it
    /// rather than restated, so the defaults, the help and the "ignored" warning below cannot drift from what the pipeline uses.
    /// </summary>
    private static readonly DrizzleOptions DefaultDrizzle = new();

    /// <summary>
    /// Test seam: when set, the command hands this the <see cref="StackingOptions"/> it resolved from the argument line and
    /// returns its answer as the exit code, instead of starting the pipeline. It lets a test pin what an argument line MEANS
    /// (an absent option's default above all) through the real option definitions, without scanning a folder.
    /// </summary>
    internal Func<StackingOptions, int>? OptionsSink { get; init; }

    public Command Build()
    {
        var dataRootArg = new Argument<string>("data-root")
        {
            Description = "Folder recursively scanned for FITS lights + bias/dark/flat calibration frames.",
            // Asked for by the command's own validator below, for --device alone lists the devices and needs no frames.
            Arity = ArgumentArity.ZeroOrOne,
        };

        var outputOpt = new Option<string?>("--output", "-o")
        {
            Description = "Where master_*.fits, master_*.png and the masters/ cache live. Defaults to <data-root>/output.",
        };
        var groupFilterOpt = new Option<string>("--group-filter")
        {
            Description = "Substring filter on light-group slug; only matching groups are processed. Empty = all.",
            DefaultValueFactory = _ => "",
        };
        var groupExcludeOpt = new Option<string>("--group-exclude")
        {
            Description = "Substring exclude on light-group slug. Empty = none.",
            DefaultValueFactory = _ => "",
        };
        var groupTempToleranceOpt = new Option<double>("--group-temp-tolerance")
        {
            Description = "Sensor-temperature tolerance in C for grouping lights of one target into one master. Default 0 groups "
                        + "by the temperature rounded to the degree, so a cooler drifting from 13.7 to 12.1 C over one night writes "
                        + "three masters (49, 18 and 4 frames on a real SV605CC session) with three references. With a tolerance, "
                        + "frames are split only where consecutive temperatures are further apart than it, so a drift stacks whole "
                        + "and a different night's 8 C still separates; the group's dark is matched at its median temperature. "
                        + "2 covers a cooled camera's drift at about a quarter of one dark-current doubling.",
            DefaultValueFactory = _ => 0.0,
        };
        var strategyOpt = new Option<IntegrationStrategyKind?>("--strategy")
        {
            Description = "Force a specific integration strategy. Default = let the selector pick.",
        };
        var centroidDebayerOpt = new Option<DebayerAlgorithm>("--centroid-debayer")
        {
            Description = "Changes nothing: stars are found on the mosaic itself. Kept for command lines that state it.",
            Hidden = true,
            DefaultValueFactory = _ => DebayerAlgorithm.VNG,
        };
        var stackDebayerOpt = new Option<DebayerAlgorithm>("--stack-debayer")
        {
            Description = "How the two missing colours of each pixel are found where the photos of a colour camera are not drizzled: MHCHeld (the default: "
                        + "it leaves the stars their colours), MHC, AHD (smoother; it washes the stars' colours out) or VNG.",
            DefaultValueFactory = _ => StackingOptions.DefaultDebayer,
        };
        var warpInterpolationOpt = new Option<WarpInterpolation>("--warp-interpolation")
        {
            Description = "Resampling kernel that places each frame on the reference grid. Lanczos3Clamped (the default since 7.1; "
                        + "six taps an axis, PixInsight's clamping rule at a measured threshold) keeps a 2 px star's width and bounds "
                        + "the ring a debayered OSC plane draws, where every star is a spike per colour. Lanczos3 is the same kernel "
                        + "unclamped (13 percent of a bright star's peak below the sky on such a plane). Bilinear (every master built "
                        + "before 7.1) adds phase times one minus phase of a pixel's variance per axis: about a pixel of FWHM in "
                        + "quadrature at 2 px seeing, measured star by star on a real night. docs/plans/deconvolver-training.md, R1. "
                        + "Lanczos3Rooted leaves fewer stars under 2 px wide with a pixel darker than the sky beside them; it needs a "
                        + "strategy that shifts whole frames (Float16Staged, not TilePipelined).",
            DefaultValueFactory = _ => WarpInterpolation.Lanczos3Clamped,
        };
        var snrMinOpt = new Option<float>("--snr-min")
        {
            Description = "FindStarsAsync SNR floor.",
            DefaultValueFactory = _ => 5f,
        };
        var minStarsOpt = new Option<int>("--min-stars")
        {
            Description = "FindStarsAsync retry floor (forces a second pass at a lower detection level).",
            DefaultValueFactory = _ => 2000,
        };
        var quadStarsOpt = new Option<int>("--quad-stars")
        {
            Description = "Top-K brightest stars used for quad fingerprints during registration. " +
                          "Lower keeps the fingerprint set at the bright end where detections " +
                          "reproduce between frames, which is what a quad match needs.",
            DefaultValueFactory = _ => FrameRegistration.DefaultQuadStars,
        };
        var formatOpt = new Option<ImageOutputFormat>("--output-format")
        {
            Description = "2D-viewer companion alongside master_*.fits + master_*_autocrop.fits. 'png' (default) = stretched 8-bit-per-channel RGBA via MasterPreviewRenderer (SPCC + WB + auto-stretch + sRGB ICC). 'uhdr' = Ultra HDR (gain-map / hdrgm 1.0) JPEG: the same stretched SDR base plus an attached gain map that recovers the highlights the MTF stretch clipped (star / nebula / galaxy cores glow on HDR viewers - Chrome, Android, Photoshop; legacy viewers see the SDR base). See --hdr-peak-nits. 'exr' = OpenEXR with float-true HDR pixels (FLOAT mono + RGB) - writes the master FITS verbatim with NO SPCC / stretch baked in (the unstretched linear master); SPCC diagnostics are skipped for the EXR path. Open .exr in PixInsight / Siril / Affinity / Photoshop / Blender. 'none' = no companion (just the FITS outputs). ('jxr' is for stretched/processed output via the 'image' command, not a stacking master format.)",
            DefaultValueFactory = _ => ImageOutputFormat.Png,
        };
        var hdrPeakNitsOpt = new Option<float>("--hdr-peak-nits")
        {
            Description = "Ultra HDR (--output-format uhdr) linear display headroom: the peak display luminance mapped to stretched 1.0 (SDR white). Headroom = peak nits / 203-nit BT.2408 SDR reference white, so 1000 (default) is ~4.9x headroom, 4000 is premium-HDR. Range (0, 10000]. Ignored unless --output-format uhdr.",
            DefaultValueFactory = _ => 1000f,
        };
        var noPlateSolveOpt = new Option<bool>("--no-plate-solve")
        {
            Description = "Skip plate-solving the master (master FITS still written, just without WCS).",
        };
        var drizzlePixfracOpt = new Option<float>("--drizzle-pixfrac")
        {
            Description = $"BayerDrizzle: linear drop size in [0, 1]. {DefaultDrizzle.Pixfrac.ToString("0.0", CultureInfo.InvariantCulture)} = full unit-square drop (default). Counts for every drizzle, whether the stack picks it or --strategy asks for it.",
            DefaultValueFactory = _ => DefaultDrizzle.Pixfrac,
        };
        var drizzleMinFramesOpt = new Option<int>("--drizzle-min-frames")
        {
            Description = $"BayerDrizzle: minimum matched frames required before the strategy runs. Defaults to {DefaultDrizzle.MinFrameCount}: of fewer nothing finds a satellite trail. Raise it to have small stacks demosaiced. Counts for every drizzle, whether the stack picks it or --strategy asks for it; one that the stack picks also needs photos that were moved from one to the next.",
            DefaultValueFactory = _ => DefaultDrizzle.MinFrameCount,
        };
        var splitByPierSideOpt = new Option<bool>("--split-by-pierside")
        {
            Description = "Sub-partition each light group by FITS PIERSIDE (pre/post meridian flip) and write separate masters per pier side. Useful for diagnosing drizzle streaks tied to the flip, or for capture setups that don't update BayerOffset post-flip. Filenames pick up _pierE / _pierW / _pierUnknown suffixes.",
        };
        var mosaicOpt = new Option<bool>("--mosaic")
        {
            Description = "The photos show the panels of a mosaic: all of them go into one picture. Which photos show the same panel is read off their stars, "
                          + "whatever object each of them names, and one plate solution places all the panels that hang together. They may be of several nights with other "
                          + "exposures, gains and temperatures: each night is calibrated with the dark and flat that fit it. Each panel is stacked by itself "
                          + "on one canvas of the sky; then they are brought to one brightness and joined. The picture is not cropped.",
        };
        var requireGainMatchOpt = new Option<bool>("--require-gain-match")
        {
            Description = "Reject a dark master whose gain is known and differs from the lights (not just " +
                          "score-penalise it), mirroring the dataset builder's flag of the same name: a " +
                          "wrong-gain dark mis-scales the fixed pattern it exists to remove. A group whose " +
                          "only dark is wrong-gain then stacks with NO dark. ON by default; pass " +
                          "'--require-gain-match false' to deliberately accept wrong-gain darks.",
            DefaultValueFactory = _ => true,
        };
        var hotPixelSigmaOpt = new Option<float>("--hot-pixel-sigma")
        {
            Description = "Bad-pixel masking sigma, one knob for both producers, whose UNION is the shipped mask: the per-frame outlier sigma of the session-derived registration map (built when the group's own dither lets it be; flags defects at the lights' own exposure/gain/temperature, no dark needed) and the threshold above the dark master's median for the dark-derived map. Flagged pixels are left out of a drizzle's deposit, and repaired in each frame before a demosaic. Default 8 (hot pixels typically score 100+). Pass 0 to disable masking.",
            DefaultValueFactory = _ => 8.0f,
        };
        var qualityRejectSigmaOpt = new Option<float?>("--quality-reject-sigma")
        {
            Description = "Per-frame quality filtering sigma: a frame is dropped from integration when its median HFD or ellipticity exceeds median + sigma * 1.4826 * MAD of the session, or its star count falls the same distance below. On a steady night that distance is at least sigma thirtieths of the usual width, or of how long the stars are for their width, so at 3 a frame goes from a tenth worse on. A keep floor caps how much one pass may reject. Defaults to 3, the same value the dataset bake uses, so one session stacked either way is admitted by the same rule; it used to be off here and 3 there. Pass 0 to run no relative gate; a frame with NO stars is rejected either way, being invalid rather than an outlier.",
            // An absent option must hand the pipeline the record's own default. GetValue answers null for an
            // absent nullable option, and a null passed by name REPLACES the record's default instead of
            // deferring to it, which switched the gate off for every run that did not type the flag (#1370).
            DefaultValueFactory = _ => DefaultQualityRejectSigma,
        };
        var rejectCloudOpt = new Option<bool>("--reject-cloud")
        {
            Description = "Leave out the lights the FITS viewer's grade calls cloud or twilight: each light is graded on its calibrated frame before normalization (the sky's patchiness against the group's clearest and its neighbours within an hour, the sky against the night's darkest, the Sun's altitude), and every frame left out is logged with the reason and marked SkippedCloud in the manifest. On by default; --reject-cloud false stacks every light the other gates keep.",
            // The record's own default, so an absent option defers to it rather than replacing it (#1370's lesson).
            DefaultValueFactory = _ => new StackingOptions(string.Empty, string.Empty).RejectCloud,
        };
        var rejectLowSigmaOpt = new Option<float?>("--reject-low-sigma")
        {
            Description = "Override the PIXEL rejector's low (dark-outlier) threshold. Default 3. This clips individual samples inside one pixel's stack and is a different knob from --quality-reject-sigma, which drops whole frames. The rejector kind is still chosen by frame count (LinearFitClip under 30 frames, Winsorized under 60, SigmaClip at or above 60); this only moves its thresholds.",
        };
        var rejectHighSigmaOpt = new Option<float?>("--reject-high-sigma")
        {
            Description = "Override the PIXEL rejector's high (bright-outlier) threshold. Default 5 at 30+ frames, chosen to be generous so a real star is never clipped out of a sidereal stack. A comet layer wants the opposite: comet-aligned, a star lands on any given canvas cell in only a handful of frames, so it IS the outlier. Try 2.5-3.0 with --remove-stars to take out the trailed residuals per-frame star removal leaves behind. Applies under BayerDrizzle too, whose per-sample clip takes the same thresholds.",
        };
        var starRemovalModeOpt = new Option<StarRemovalMode>("--star-removal-mode")
        {
            Description = "How a Bayer frame is reshaped before --remove-stars hands it to the star remover. 'Mosaic' (default) passes the raw CFA whole: it leaves channel-asymmetric coloured residue on star trails, and it PRESERVES extended objects. 'SplitCfa' splits the mosaic into its four half-resolution photosite planes and removes stars from each, which eliminates the residue but also removes anything star-sized at half resolution - measured on 10P/Tempel 2, that took the comet from 85.7% of its flux down to 22.4% and left a visible donut where the nucleus was. Use SplitCfa when the frame holds no extended target; keep Mosaic for a comet layer.",
            DefaultValueFactory = _ => StarRemovalMode.Mosaic,
        };
        var saveCalibratedOpt = new Option<bool>("--save-calibrated")
        {
            Description = "Write each light's calibrated frame (bias / dark / flat applied, before registration) to _staging/<slug>/calibrated/. Off by default. This is the intermediate Astro Pixel Processor and PixInsight let you keep, and for the same reason: when a master comes out wrong, the master alone cannot say which stage did it. Under --remove-stars it captures exactly the pixels the star remover was handed. Diagnostic only - the dumps carry a TianWen SWCREATE so the scan's provenance skip drops them and they can never be re-ingested as lights. Costs one float32 frame per light (about 6 GB for a 135-frame session at 11.6 Mpx) and nothing prunes them.",
        };
        var saveNormalizedOpt = new Option<bool>("--save-normalized")
        {
            Description = "Write each light's normalized frame (after the per-frame level match that precedes the combine) to _staging/<slug>/normalized/. Off by default; same cost, provenance and pruning notes as --save-calibrated.",
        };
        var referenceFrameHintOpt = new Option<string?>("--reference-frame")
        {
            Description = "Debug knob: pin the reference frame to the first candidate whose path contains this case-insensitive substring (e.g. '_0233' to pin to that filename). Falls back to the composite-quality score picker when unset or no match. Use to isolate per-frame artifacts that correlate with reference choice - a frame near the session's temporal middle keeps per-frame rotation residuals symmetric, which balances per-channel drizzle coverage.",
        };
        var inheritWbOpt = new Option<string?>("--inherit-wb")
        {
            Description = "Take the white balance from an already-calibrated master FITS instead of solving SPCC here. "
                          + "Point it at the star-aligned master (its WBRED/WBGREEN/WBBLUE cards). This is not a shortcut: "
                          + "SPCC fits against CATALOGUE STARS, so a star-removed plate -- a comet layer, a starless "
                          + "integration -- has nothing to fit and can only inherit. Two layers meant to be combined must "
                          + "share one calibration or their colours will not match. Background neutralisation is NOT "
                          + "inherited: each plate solves its own from its own pixels.",
        };
        var coloursOpt = PictureColoursOption.Colours(" The masters stay linear and only state the choice in their headers (COLOURS), so the "
            + "viewer, the workbench and image render draw them the same way.");
        var whiteOpt = PictureColoursOption.White(" An inherited balance (--inherit-wb) is brought to it.");
        var removeStarsOpt = new Option<bool>("--remove-stars")
        {
            Description = "Remove the stars from every frame AFTER registration and BEFORE integration: the comet LAYER. "
                          + "Removing them per frame is what keeps star trails out of a comet-aligned stack; statistical rejection "
                          + "afterwards is a second line, not the method. It runs inside ONE stack run on purpose -- the frames are "
                          + "registered while they still have stars (a starless plate has no quads and cannot be registered at all), "
                          + "the remover is handed CALIBRATED pixels (it is trained on astronomical images; a raw frame's pedestal, "
                          + "hot pixels and vignetting are out of distribution, and a hot pixel looks like a faint star), and "
                          + "integration is then given a no-op calibrator because the plates are already calibrated. Doing those "
                          + "steps as separate runs is what makes double-calibration possible, and double-calibration is silent. "
                          + "Needs a star remover that serves (RC-Astro StarXTerminator where licensed, else TianWen's own); the run "
                          + "fails rather than quietly producing a star layer under a comet layer's name. Pair with --manifest so "
                          + "this layer shares the star layer's frames and reference.",
        };
        var manifestOpt = new Option<string?>("--manifest")
        {
            Description = "Build this run from an earlier run's manifest (master_<slug>.manifest.json). It DRIVES the run rather than informing it: "
                          + "the frame list, the reference frame and every per-frame star transform come from the manifest, and measure + register "
                          + "are skipped. Its frames were judged when it was written, so --quality-reject-sigma and --reject-cloud leave out no more of them. "
                          + "This is what makes a starless layer possible at all -- StarXTerminator leaves no point sources, so a "
                          + "starless plate has no quads and cannot be star-registered at any tolerance; its transform has to come from the original "
                          + "it was derived from. It is also what keeps two layers combinable: same frames, same reference, so the same canvas origin "
                          + "and orientation. A comet run still applies its own drift ON TOP of the inherited star solutions. Frames are matched by a "
                          + "digest of their data section; a derived plate carries SRCDGST naming the frame it came from. A manifest reference that is "
                          + "not among this run's frames is an error, not a fallback -- silently picking a different one is the failure the manifest exists to prevent.",
        };
        var cometOpt = new Option<string?>("--comet")
        {
            Description = "Comet / moving-target integration: register on the BODY instead of the star field, so the comet integrates sharp and the stars trail. Pass a designation ('10P', 'C/2023 A3') or leave the value empty to read it from the frames' own OBJECT card. The rate is derived by plate-solving the reference frame and asking JPL Horizons for a TOPOCENTRIC track over the session's own span, from the site the frames record in SITELAT/SITELONG/SITEELEV - a geocentric ephemeris is NOT good enough (diurnal parallax moved 10P by 2.7 px across one night, 25x the registration residual). Needs network; offline, give the track as a file with --comet-track (written by 'tianwen comet track', and it keeps the star layer and the composite), or a bare rate with --comet-rate.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var cometRateOpt = new Option<string?>("--comet-rate")
        {
            Description = "Comet integration with an EXPLICIT canvas rate, as 'dx,dy' in pixels per hour of the reference frame's pixel grid (e.g. '-11.2,5.9'). The offline counterpart to --comet, and the override when an ephemeris is wrong; wins over --comet when both are given. Note this is CANVAS pixels per hour, not a sky rate: the star solution has already absorbed dither and field rotation by the time it applies. Carries no POSITION, only a rate, so it cannot drive the companion star layer - use --comet, or --comet-track offline, for that.",
        };
        var cometTrackOpt = new Option<string?>("--comet-track")
        {
            Description = "Comet integration on a track FILE instead of asking JPL Horizons: the file 'tianwen comet track' writes for these frames "
                          + "(the body's topocentric positions over the night, from the frames' own site). The reference frame is still plate-solved, to "
                          + "project the track onto its pixels, so the star layer and the composite are made as with --comet; but no network is asked, "
                          + "and one file always places the comet the same way, which is why a workbench step takes its comet this way (#2489). "
                          + "The track names its comet, so it is not given with --comet; --comet-rate wins over it, as over --comet. A track asked from "
                          + "another site, or that does not cover every frame, skips the group and says why.",
        };
        var noStarLayerOpt = new Option<bool>("--no-star-layer")
        {
            Description = "Skip the companion STAR layer that a --comet run writes beside the comet master as master_<slug>_stars.fits. That layer is the same frames registered on the STARS, with the comet EXCLUDED from each frame rather than rejected out of the stack - kappa-sigma removes the compact nucleus trail and structurally cannot remove the diffuse coma, because at a pixel the body crosses it is present in a large fraction of the frames rather than a small one (measured on C/2025 R2: rejection ran 0.086 along the track against 0.036 baseline, about five points extra, leaving a 1.76 sigma ridge). The two layers exist to be combined, and building them in one run is what guarantees they share a reference frame, canvas origin, debayer and frame set.",
        };
        var noCompositeOpt = new Option<bool>("--no-composite")
        {
            Description = "Skip the finished image a --comet run writes as master_<slug>_composite.fits: the star layer with the body added back once, at the ephemeris position for the reference epoch. Written only when the body was SUBTRACTED from the star layer (a star remover is registered), since the model that came out of every frame is what goes back in. Placement is astrometric and shared with the subtraction, so it needs no WCS and no centroid.",
        };
        var cometMaskArcsecOpt = new Option<float>("--comet-mask-arcsec")
        {
            Description = "Radius of the region excluded from the star layer, in ARCSECONDS (default 240). Angular rather than pixels because a coma's apparent size belongs to the body, not to the telescope; converted per group via the reference frame's own pixel scale. Cost is small and self-limiting: a pixel is blanked only while the body is within the radius, so a pixel at perpendicular distance p loses 2*sqrt(R^2-p^2)/travel of the session and the average over the affected band is pi*R/(2*travel). On C/2025 R2 that was 35% of frames over a band covering 0.9% of the canvas. Prefer too large over too small - too small leaves the residue this exists to remove.",
            DefaultValueFactory = _ => 240f,
        };

        var noBayerDrizzleOpt = new Option<bool>("--no-bayer-drizzle")
        {
            Description = "Opt out of drizzle auto-selection. The photos of a colour camera are drizzled by default, from 5 on, wherever they were moved from one to the next (BayerDrizzle / TilePipelinedDrizzle; truer in red and blue than the demosaiced path); this flag forces the demosaiced path instead. Useful for A/B against a reference master, or to compare the two strategies' rejection (the demosaiced path rejects per output pixel, drizzle per deposited sample). It wins over a drizzle asked for with --strategy too: the pick is then made from the other strategies.",
        };
        var noColourAlignOpt = new Option<bool>("--no-colour-align")
        {
            Description = "Do not place red and blue on green per frame. By default each frame's red and blue centroid offsets from green are measured on its stars and taken out before integration (the debayered paths warp each colour plane by its own shift, the Bayer drizzle deposits each photosite colour by its own), so dispersion that changes with altitude does not fringe the stars. A frame with too few stars aligns with zero offsets and is counted in the log.",
        };
        var verboseOpt = new Option<bool>("--verbose")
        {
            Description = "Say one line for each frame as well as one for each stage: a calibration master built, a light calibrated, a light registered (its stars, shift and rotation, or why it was left out), a strip integrated. By default the run says one line a stage, with its counts and its time. The same two levels the processing app's log offers as Normal and Detailed.",
        };
        var includeMaybeCloudOpt = new Option<bool>("--include-maybe-cloud")
        {
            Description = "Keep frames named MAYBE_CLOUD_ (the session suspects cloud, #1977) as inputs. Default behaviour is to leave them out, and to say how many. Confirm one as cloud in the viewer to rename it BAD_CLOUD_, or keep it to take the prefix off.",
        };
        var includeIntegrationsOpt = new Option<bool>("--include-integrations")
        {
            Description = "Keep frames with a non-zero FITS STACK_N header (integrated masters from a previous run) as scan inputs. Default behaviour is to drop them since stale masters in adjacent output-*/ dirs otherwise pollute the next session's grouping. Pass this flag for two-stage mosaic stacking: integrate each panel separately, then re-run with --include-integrations against the panel masters to produce the final mosaic. .rejection.fits sidecars are ALWAYS dropped regardless of this flag.",
        };
        var reassignOpt = new Option<string[]>("--reassign")
        {
            Description = "Take a file for another kind of frame than its cards and its folder say: path=kind, the path inside the frames folder, the kind one of light, dark, flat, bias, darkflat or ignore (leave it out). Repeatable, once for each file. What a project records when a frame is reassigned in the processing app (workbench reassign).",
            // One value for each use, so a path with a space in it needs no splitting.
            AllowMultipleArgumentsPerToken = false,
        };
        var rejectOpt = new Option<string[]>("--reject")
        {
            Description = "Leave a light out by hand: its place inside the frames folder. The stack leaves it out before its quality gate draws its lines, and records it as left out by hand. Repeatable, once for each light. What a project records when a light is rejected in the processing app (workbench reject).",
            AllowMultipleArgumentsPerToken = false,
        };
        var keepOpt = new Option<string[]>("--keep")
        {
            Description = "Keep a light by hand: its place inside the frames folder. The quality gate and the cloud judge never leave it out (the log says so), which puts back a light they dropped. A light also given to --reject is left out. Repeatable, once for each light (workbench restore).",
            AllowMultipleArgumentsPerToken = false,
        };
        var gradeOnlyOpt = new Option<bool>("--grade-only")
        {
            Description = "Grade the lights and stop: each is calibrated, its stars and sky measured, and judged by the quality gate and the cloud judge as the stack would, and nothing is registered or integrated. --output, required with it, names the file the grades are written to (JSON: every light's numbers and verdict, by group). What a project's Grade step runs (#2649).",
        };
        var mastersOnlyOpt = new Option<bool>("--masters-only")
        {
            Description = "Make the calibration masters and stop: the darks, flats and bias frames are combined into masters, written to a masters folder beside the --output file, and nothing else is done. --output, required with it, names the file that lists the masters (JSON). A master already there, built from the very same frames, is taken as it is. What a project's Calibrate step runs (#2567).",
        };
        var noClearNightReferencesOpt = new Option<bool>("--no-clear-night-references")
        {
            Description = "Judge cloud on each group's own baselines alone, never against the clear nights the FITS viewer recorded on this computer. By default --reject-cloud reads them, so a run cloudy from first light to last is judged against a clear one. With this flag the masters follow from the frames and the options alone, which is what a workbench step runs with.",
        };
        var nominalHostOpt = new Option<bool>("--nominal-host")
        {
            Description = "Choose an unstated integration strategy by the frames alone, against a fixed nominal computer (32 GB of memory, 1 TB of SSD), and refuse in words where this computer cannot fit the one chosen. By default the strategy is chosen against this computer's free memory and disk. With this flag the masters follow from the frames and the options alone, which is what a workbench step runs with.",
        };
        var memoryBudgetOpt = new Option<string?>("--memory-budget")
        {
            Description = "RAM the stacker plans its strips and frame cache to, in bytes or with a unit (512MiB, 8GiB). A plan the stacker keeps to, not a cap on the process: it is not enforced, and the masters are the same bytes with or without it. By default the plan follows what this computer reports free.",
        };
        memoryBudgetOpt.Validators.Add(r =>
        {
            if (r.GetValueOrDefault<string?>() is { } text && !MemoryBudget.TryParse(text, out _))
            {
                r.AddError($"--memory-budget '{text}' is not a size: give bytes or a number with KiB, MiB, GiB or TiB, more than 0.");
            }
        });
        var deviceOpt = new Option<string?>("--device")
        {
            Description = "What a drizzled stack of 30 photos or more is added up on (a smaller one is always added up by the processor): auto (default: the best graphics card that will do, else the processor), cpu, gpu (the best card, and an error where there is none), gpu0, gpu1, or a part of a card's name. The picture is the same to the bit on each. Alone, with no data root, it lists them and says which one auto takes.",
            HelpName = "auto|cpu|gpu|gpu0|name",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var enhanceOpt = new Option<bool>("--enhance")
        {
            Description = "Run the canonical AI sharpen pipeline (gradient correction + remove stars + sharpen stars + deconvolve + denoise + recombine) against each master after integration. Writes master_*_sharpened.fits and (when autocrop is active) master_*_sharpened_autocrop.fits alongside the raw masters; the linear masters are never overwritten. Each step needs an installed backend (RC-Astro, or model weights the resolver finds); one that has none fails naming the paths it searched.",
        };
        var enhanceBlendOpt = new Option<float>("--enhance-blend")
        {
            Description = "Uniform AI strength for the sharpen pass in [0, 1]. 0 = each AI step is a no-op (master passes through unmodified); 1 = full AI output. Applied to the stellar-sharpen, non-stellar deconv, and denoise steps. Implies --enhance.",
            DefaultValueFactory = _ => 1.0f,
        };
        var removeHalosOpt = new Option<bool>("--remove-halos")
        {
            Description = "With --enhance: take the discs round the bright stars off, once the stars are out, as image remove-stars "
                + "--remove-halos does. Implies --enhance.",
        };
        var splitPlatesOpt = new Option<bool>("--split-plates")
        {
            Description = "Also emit edit-ready, dual-stretched per-plate TIFFs (master_*_stars.tif + master_*_starless.tif) from the SAME enhance pass - no second AI run. The stars-only and starless plates produced internally by the BlurX-first enhance are stretched (StarStretch / MTF + reduce-bg + compress-highlights, fixed defaults) and written as sRGB-ICC float TIFFs, cropped to the autocrop AABB, for layering in Photoshop / Affinity (Screen-blend stars over starless). Implies --enhance.",
        };
        // AI backend selection + per-role strength overrides (Phase 3a; flags renamed
        // backend-neutral when the n2n lane made them serve more than RC-Astro),
        // mirrored from `image sharpen` so `stack --enhance` honours the same knobs.
        var aiBackendOpt = new Option<string>("--ai-backend")
        {
            Description = "AI enhancer backend for the RC-servable roles (star removal / deblur / deconvolution / denoise): 'auto' (RC-Astro when present + licensed, else TianWen's own model where the role has one - default), 'rc' (force RC-Astro whenever the CLI is installed, skipping the license probe), or 'tianwen' (TianWen's own model wherever a role has one: the star remover (R22h, serves mono and OSC), the denoise step's (OSC-only), and the deblur's when --deconv-kernel states the blur (OSC-only); other roles behave as auto). 'n2n', the old name of 'tianwen', was removed on 2026-10-09 with no alias. A role nothing serves is left out: with no star remover (neither StarXTerminator nor TianWen's own weights) the master is enhanced whole-frame. No effect on gradient correction, which --gradient chooses. 'sas' was removed on 2026-09-26. Implies --enhance unless 'auto'.",
            DefaultValueFactory = _ => "auto",
        };
        var deblurSharpenOpt = new Option<double>("--deblur-sharpen")
        {
            Description = "Non-stellar deblur/deconvolution sharpen in [0, 1], applied to the full-image deblur and the starless deconvolution. RC-Astro maps it to BlurXTerminator's bxt --sn; < 0 (default) = the enhancer's own default (0.90). Other backends ignore it. Implies --enhance.",
            DefaultValueFactory = _ => -1.0,
        };
        var denoiseStrengthOpt = new Option<double>("--denoise-strength")
        {
            Description = "Denoise strength in [0, 1]. RC-Astro maps it to NoiseXTerminator's nxt --dn (< 0, the default, = noise-adaptive auto); TianWen's own denoiser maps it to its blend dial (out = in + s*(den - in), default 1.0). Implies --enhance.",
            DefaultValueFactory = _ => -1.0,
        };
        var denoiseIterationsOpt = new Option<int>("--denoise-iterations")
        {
            Description = "Denoise passes on the starless plate, each a denoiser call on the last one's output, run that many ungated; < 1 (default) = gated: up to 3, a further pass kept only while it takes at least 35 % off the coarse (16 and 32 px) sky noise. Never NoiseXTerminator's own --it, which stays at 1. Implies --enhance.",
            DefaultValueFactory = _ => 0,
        };
        // Masked finish for the preview PNG (Image.ApplyFinish, the viewer's Tone > Contrast and Saturation): the stretch's
        // own stage, through the signal mask, so background and star cores stay untouched.
        // Display-render only -- the linear masters and --split-plates TIFFs are never boosted.
        var saturationOpt = new Option<float>("--saturation")
        {
            Description = "Masked saturation baked into the rendered preview PNG only, the viewer's Tone > Saturation (the sky and star cores are protected by the signal mask). 1.0 = off (default); typical 1.3-2.0. The linear masters (FITS / EXR) and --split-plates TIFFs are never touched.",
            DefaultValueFactory = _ => 1.0f,
        };
        var contrastBoostOpt = new Option<float>("--contrast-boost")
        {
            Description = "Masked contrast against the background baked into the rendered preview PNG only, the viewer's Tone > Contrast (same protective mask as --saturation). 0 = off (default) to 1, the full S-curve; a larger value is held at 1.",
            DefaultValueFactory = _ => 0f,
        };

        var stackCommand = new Command("stack", "Stack a folder of FITS lights into a master frame.")
        {
            Arguments = { dataRootArg },
            Options =
            {
                outputOpt, groupFilterOpt, groupExcludeOpt, groupTempToleranceOpt, strategyOpt,
                centroidDebayerOpt, stackDebayerOpt, warpInterpolationOpt,
                snrMinOpt, minStarsOpt, quadStarsOpt,
                formatOpt, hdrPeakNitsOpt, noPlateSolveOpt,
                drizzlePixfracOpt, drizzleMinFramesOpt,
                splitByPierSideOpt, mosaicOpt, requireGainMatchOpt, hotPixelSigmaOpt,
                qualityRejectSigmaOpt, rejectCloudOpt, rejectLowSigmaOpt, rejectHighSigmaOpt,
                starRemovalModeOpt, saveCalibratedOpt, saveNormalizedOpt,
                referenceFrameHintOpt, manifestOpt, removeStarsOpt,
                cometOpt, cometRateOpt, cometTrackOpt, noStarLayerOpt, noCompositeOpt, cometMaskArcsecOpt,
                inheritWbOpt, coloursOpt, whiteOpt,
                noBayerDrizzleOpt, noColourAlignOpt, includeIntegrationsOpt, includeMaybeCloudOpt, reassignOpt, rejectOpt, keepOpt, gradeOnlyOpt, mastersOnlyOpt, noClearNightReferencesOpt, nominalHostOpt, memoryBudgetOpt, deviceOpt, verboseOpt,
                enhanceOpt, enhanceBlendOpt, removeHalosOpt, splitPlatesOpt,
                aiBackendOpt, deblurSharpenOpt, denoiseStrengthOpt, denoiseIterationsOpt,
                saturationOpt, contrastBoostOpt,
            },
        };
        var deconvKernelOpts = new DeconvolutionKernelOptions();
        deconvKernelOpts.AddTo(stackCommand);
        var gradientOpt = GradientBackendOption.Create(" Implies --enhance unless 'auto'.");
        stackCommand.Options.Add(gradientOpt);
        stackCommand.Validators.Add(r =>
        {
            var hasDataRoot = r.GetResult(dataRootArg) is { Tokens.Count: > 0 };
            var listsDevices = r.GetResult(deviceOpt) is { Implicit: false, Tokens.Count: 0 };
            if (!hasDataRoot && !listsDevices)
            {
                r.AddError("Required argument missing for command: 'stack'.");
            }
            else if (hasDataRoot && listsDevices)
            {
                // Listing and exiting 0 would read to a script as a finished stack.
                r.AddError("--device takes a value when there are frames to stack (auto, cpu, gpu, gpu0 or a part of a card's name); alone, with no data root, it lists the devices.");
            }
        });
        stackCommand.SetAction(async (parseResult, ct) =>
        {
            if (parseResult.GetResult(deviceOpt) is { Implicit: false, Tokens.Count: 0 })
            {
                foreach (var line in graphicsCards?.Describe() ?? ["cpu   the processor  <- auto"])
                {
                    consoleHost.WriteScrollable(line);
                }
                return 0;
            }

            var dataRoot = parseResult.Required(dataRootArg);
            if (!Directory.Exists(dataRoot))
            {
                consoleHost.WriteError($"Data root does not exist: {dataRoot}");
                return 1;
            }

            // Checked HERE rather than inside the pipeline. A missing star remover is a USAGE error,
            // not a data condition, so it must not cost a 506-file scan and a full measure pass first
            // -- and it must not exit 0. A skipped GROUP is a legitimate outcome the run reports and
            // survives; a capability that was asked for and cannot exist is not.
            // SERVES, not registered: AddRcAstroAi() registers a deferred remover on every host, and on one
            // without a licensed StarXTerminator its first use throws, mid-run, after the scan this check
            // exists to spare. Asked under Auto, which is what the per-frame path runs.
            if (parseResult.GetValue(removeStarsOpt)
                && !TianWen.Lib.Imaging.Enhancement.IEnhancerAvailability.ServesAny(starRemover, TianWen.Lib.Imaging.Enhancement.EnhanceOptions.Default))
            {
                consoleHost.WriteError(
                    "--remove-stars needs a star remover, and none serves: TianWen's own remover's weights are not installed "
                    + "(models/" + TianWen.AI.Imaging.Onnx.TianWenStarRemover.ModelFileName + "), and the RC-Astro CLI (StarXTerminator, licensed) is not either.");
                return 1;
            }

            var outputDir = parseResult.GetValue(outputOpt) ?? Path.Combine(dataRoot, "output");
            // The options that choose which frames and groups are stacked, how they are registered and how they are
            // integrated are the stack operation's settings (StackOperation, #2467). A workbench step and this verb
            // build the pipeline's options from them in one place, StackOperation.OptionsOf, so the two cannot differ.
            var reassigned = new System.Collections.Generic.List<FrameReassignment>();
            foreach (var text in parseResult.GetValue(reassignOpt) ?? [])
            {
                if (!FrameReassignment.TryParse(text, out var each, out var why) || each is null)
                {
                    consoleHost.WriteError($"--reassign: {why}");
                    return 1;
                }

                reassigned.Add(each);
            }

            var settings = new StackSettings
            {
                Reassign = FrameReassignment.Sorted(reassigned),
                Reject = StackOperation.SortedPlaces(parseResult.GetValue(rejectOpt) ?? []),
                Keep = StackOperation.SortedPlaces(parseResult.GetValue(keepOpt) ?? []),
                GroupFilter = parseResult.GetValue(groupFilterOpt) is { Length: > 0 } groupFilter ? groupFilter : null,
                GroupExclude = parseResult.GetValue(groupExcludeOpt) is { Length: > 0 } groupExclude ? groupExclude : null,
                GroupTemperatureTolerance = parseResult.GetValue(groupTempToleranceOpt),
                SplitByPierSide = parseResult.GetValue(splitByPierSideOpt),
                Mosaic = parseResult.GetValue(mosaicOpt),
                IncludeMaybeCloud = parseResult.GetValue(includeMaybeCloudOpt),
                IncludeIntegrations = parseResult.GetValue(includeIntegrationsOpt),
                // The option is never absent (its default is the record's, above), and 0 runs no relative gate.
                QualityRejectSigma = parseResult.GetValue(qualityRejectSigmaOpt) ?? 0f,
                RejectCloud = parseResult.GetValue(rejectCloudOpt),
                RequireGainMatch = parseResult.GetValue(requireGainMatchOpt),
                CentroidDebayer = parseResult.GetValue(centroidDebayerOpt),
                SnrMin = parseResult.GetValue(snrMinOpt),
                MinStars = parseResult.GetValue(minStarsOpt),
                QuadStars = parseResult.GetValue(quadStarsOpt),
                ReferenceFrame = parseResult.GetValue(referenceFrameHintOpt),
                WarpInterpolation = parseResult.GetValue(warpInterpolationOpt),
                ColourAlign = !parseResult.GetValue(noColourAlignOpt),
                Strategy = parseResult.GetValue(strategyOpt),
                StackDebayer = parseResult.GetValue(stackDebayerOpt),
                RejectLowSigma = parseResult.GetValue(rejectLowSigmaOpt),
                RejectHighSigma = parseResult.GetValue(rejectHighSigmaOpt),
                HotPixelSigma = parseResult.GetValue(hotPixelSigmaOpt),
                DrizzlePixfrac = parseResult.GetValue(drizzlePixfracOpt),
                DrizzleMinFrames = parseResult.GetValue(drizzleMinFramesOpt),
                BayerDrizzle = !parseResult.GetValue(noBayerDrizzleOpt),
            };
            // Drizzle options now apply for both forced drizzle AND auto-
            // picked drizzle, so build them whenever drizzle could be
            // selected (anything except a non-drizzle forced strategy).
            // The pixfrac / min-frames flags stay no-ops only when the
            // user has BOTH forced a non-drizzle strategy AND set them
            // -- the previous warning fired too eagerly under auto-pick.
            // (StackOperation.OptionsOf builds them; here only the warning is left.)
            // One file named by --output, its folder made: what --grade-only and --masters-only write. The default output is the masters'
            // folder inside the frames folder, which the frames' own folder must never gain a file for (the frames are read, never written).
            // Null where it is not given, names a folder or its folder cannot be made, each said in words.
            string? OneFileOutput(string flag, string tag)
            {
                if (parseResult.GetValue(outputOpt) is not { Length: > 0 } file)
                {
                    consoleHost.WriteError($"{flag} writes one file: name it with --output <file.json> (the frames folder is read, never written)");
                    return null;
                }

                if (Directory.Exists(file))
                {
                    consoleHost.WriteError($"--output names a folder ({file}): {flag} writes one file, so name the file");
                    return null;
                }

                if (Path.GetDirectoryName(Path.GetFullPath(file)) is { Length: > 0 } folder)
                {
                    // A folder that cannot be made is said in words, as a write that fails is: never an unhandled exception.
                    try
                    {
                        Directory.CreateDirectory(folder);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        consoleHost.WriteError($"[{tag}] the folder for {file} cannot be made: {ex.Message}");
                        return null;
                    }
                }

                return file;
            }

            if (parseResult.GetValue(mastersOnlyOpt))
            {
                // The Calibrate step's routine (#2567), so the step and this line write the same file.
                if (OneFileOutput("--masters-only", "calibrate") is not { } mastersFile)
                {
                    return 1;
                }

                var calibrated = await new CalibrateOperation(pipelineLogger).RunAsync(new CalibrateSettings { Reassign = settings.Reassign },
                    [OperationInput.FromFile(dataRoot)], mastersFile, line => consoleHost.WriteScrollable($"[calibrate] {line}"), ct);
                if (!calibrated.Succeeded)
                {
                    consoleHost.WriteError($"[calibrate] {calibrated.Message}");
                    return 1;
                }

                return 0;
            }

            if (parseResult.GetValue(gradeOnlyOpt))
            {
                // The Grade step's routine (#2649), so the step and this line write the same file.
                var grade = new GradeSettings
                {
                    GroupFilter = settings.GroupFilter,
                    GroupExclude = settings.GroupExclude,
                    GroupTemperatureTolerance = settings.GroupTemperatureTolerance,
                    SplitByPierSide = settings.SplitByPierSide,
                    Mosaic = settings.Mosaic,
                    IncludeMaybeCloud = settings.IncludeMaybeCloud,
                    IncludeIntegrations = settings.IncludeIntegrations,
                    QualityRejectSigma = settings.QualityRejectSigma,
                    RejectCloud = settings.RejectCloud,
                    RequireGainMatch = settings.RequireGainMatch,
                    CentroidDebayer = settings.CentroidDebayer,
                    SnrMin = settings.SnrMin,
                    MinStars = settings.MinStars,
                    Reassign = settings.Reassign,
                };
                if (OneFileOutput("--grade-only", "grade") is not { } gradesFile)
                {
                    return 1;
                }

                var graded = await new GradeOperation(pipelineLogger).RunAsync(grade, [OperationInput.FromFile(dataRoot)], gradesFile,
                    line => consoleHost.WriteScrollable($"[grade] {line}"), ct);
                if (!graded.Succeeded)
                {
                    consoleHost.WriteError($"[grade] {graded.Message}");
                    return 1;
                }

                return 0;
            }

            if (StackOperation.IgnoresDrizzle(settings)
                && (settings.DrizzlePixfrac != DefaultDrizzle.Pixfrac || settings.DrizzleMinFrames != DefaultDrizzle.MinFrameCount))
            {
                consoleHost.WriteScrollable(
                    $"[stack] warning: --drizzle-* options ignored when --strategy={settings.Strategy} (non-drizzle)");
            }
            // Comet mode. --comet with NO value means "read the designation off the frames", which
            // is the unattended case, so absence and empty have to be told apart -- GetValue answers
            // null for both, and only the parse RESULT knows whether the flag was typed.
            var cometDesignation = parseResult.GetResult(cometOpt) is not null
                ? parseResult.GetValue(cometOpt) ?? ""
                : null;
            Vector2? cometRate = null;
            if (parseResult.GetValue(cometRateOpt) is { Length: > 0 } cometRateText)
            {
                if (!CometRateSolver.TryParsePxPerHour(cometRateText, out var explicitRate))
                {
                    consoleHost.WriteError($"--comet-rate: expected 'dx,dy' in canvas px/hr, got '{cometRateText}'");
                    return 1;
                }
                cometRate = explicitRate;
            }

            // A comet's track as a file (#2489): read here, so a file that is no track is a usage error before any scan.
            // It names its own comet, so a designation beside it would be a second answer to one question.
            TianWen.Lib.Astrometry.Comets.CometTrack? cometTrack = null;
            if (parseResult.GetValue(cometTrackOpt) is { Length: > 0 } cometTrackPath)
            {
                if (cometDesignation is not null)
                {
                    consoleHost.WriteError("--comet-track names its own comet: give it or --comet, not both");
                    return 1;
                }

                if (!TianWen.Lib.Astrometry.Comets.CometTrack.TryRead(cometTrackPath, out var readTrack, out var trackRefusal))
                {
                    consoleHost.WriteError($"--comet-track: {trackRefusal}");
                    return 1;
                }

                cometTrack = readTrack;
                consoleHost.WriteScrollable(
                    $"[stack] comet track of {readTrack.Designation}: {readTrack.Samples.Length} positions from {readTrack.Samples[0].TimeUtc:u} to {readTrack.Samples[^1].TimeUtc:u}, no network asked");
            }

            // An inherited white balance is read from the DONOR master's own header, so the number
            // never passes through a human. Failing loudly matters here: silently falling back to a
            // fresh SPCC solve would produce a plate calibrated differently from the one it is meant
            // to be combined with, and the mismatch shows only once they are composited.
            ColourCalibration? inheritedWb = null;
            if (parseResult.GetValue(inheritWbOpt) is { Length: > 0 } donorPath)
            {
                if (!File.Exists(donorPath))
                {
                    consoleHost.WriteError($"--inherit-wb: no such file: {donorPath}");
                    return 1;
                }
                if (!Image.TryReadFitsHeader(donorPath, out var donor) || donor.Meta.ColourCalibration is not { } donorWb)
                {
                    consoleHost.WriteError(
                        $"--inherit-wb: {donorPath} states no white balance (needs WBRED/WBGREEN/WBBLUE). "
                        + "Stack the star layer first -- a master gets those cards when its preview render solves SPCC.");
                    return 1;
                }
                inheritedWb = donorWb;
                consoleHost.WriteScrollable(
                    $"[stack] inheriting {ColourCalibration.CardOf(donorWb.Source)} white balance ({donorWb.R:F3}, {donorWb.G:F3}, {donorWb.B:F3}) "
                    + $"from {Path.GetFileName(donorPath)}");
            }

            // --enhance-blend is the implicit gate for --enhance: passing a
            // blend < 1 without --enhance still enables the pipeline (the
            // blend value would otherwise be silently ignored, which would
            // be more confusing than auto-on).
            var enhanceBlendArg = Math.Clamp(parseResult.GetValue(enhanceBlendOpt), 0f, 1f);
            // --split-plates needs the enhance pass to produce the stars/starless
            // plates, so it implies --enhance just like a sub-1 blend does.
            var splitPlatesArg = parseResult.GetValue(splitPlatesOpt);

            // Enhancer backend + per-product tuning (mirrors `image sharpen`):
            // a non-default backend or any tuning override is built into the immutable
            // EnhanceOptions threaded to SharpenPipeline. Like a sub-1 blend, these also
            // imply --enhance (a backend/tuning flag without --enhance would otherwise be
            // silently ignored).
            var deblurSharpen = parseResult.GetValue(deblurSharpenOpt);
            var denoiseStrength = parseResult.GetValue(denoiseStrengthOpt);
            var denoiseIterations = parseResult.GetValue(denoiseIterationsOpt);
            // Shared backend + tuning parse (see EnhanceOptions.TryParse) -- same source of truth
            // as `image sharpen` and the server enhance endpoint. CLI sentinels (-1 / 0) map to null.
            if (!deconvKernelOpts.TryRead(parseResult, out var deconvKernel, out var kernelError))
            {
                consoleHost.WriteError(kernelError);
                return 1;
            }
            if (!EnhanceOptions.TryParse(
                    parseResult.GetValue(aiBackendOpt),
                    deblurSharpen >= 0 ? (float)deblurSharpen : null,
                    denoiseStrength >= 0 ? (float)denoiseStrength : null,
                    denoiseIterations >= 1 ? denoiseIterations : null,
                    deconvKernel,
                    out var enhanceOptions, out var enhanceError))
            {
                consoleHost.WriteError(enhanceError);
                return 1;
            }
            enhanceOptions = enhanceOptions with { Gradient = parseResult.GetValue(gradientOpt), RemoveHalos = parseResult.GetValue(removeHalosOpt) };

            // Masked preview boost: identity values collapse to null so the render path
            // stays byte-identical to the pre-option behaviour when the flags are unused.
            var saturationArg = parseResult.GetValue(saturationOpt);
            var contrastBoostArg = parseResult.GetValue(contrastBoostOpt);
            if (saturationArg < 0f || !float.IsFinite(saturationArg) ||
                contrastBoostArg < 0f || !float.IsFinite(contrastBoostArg))
            {
                consoleHost.WriteError("--saturation and --contrast-boost must be finite values >= 0.");
                return 1;
            }
            var previewBoost = saturationArg != 1.0f || contrastBoostArg != 0f
                ? new MaskedBoostOptions(saturationArg, contrastBoostArg)
                : null;

            var enhanceArg = parseResult.GetValue(enhanceOpt) || enhanceBlendArg < 1.0f || splitPlatesArg
                || enhanceOptions.Backend != EnhanceBackend.Auto || enhanceOptions.Tuning is not null
                || enhanceOptions.Gradient != GradientBackend.Auto || enhanceOptions.RemoveHalos;
            // What a step runs with, then what only this verb does: a comet run, an enhance, a rendition, and this
            // computer's clear nights.
            var options = StackOperation.OptionsOf(settings, dataRoot, outputDir) with
            {
                StarRemovalMode = parseResult.GetValue(starRemovalModeOpt),
                SaveCalibrated = parseResult.GetValue(saveCalibratedOpt),
                SaveNormalized = parseResult.GetValue(saveNormalizedOpt),
                ManifestPath = parseResult.GetValue(manifestOpt),
                RemoveStarsPerFrame = parseResult.GetValue(removeStarsOpt),
                CometRatePxPerHour = cometRate,
                CometDesignation = cometDesignation,
                CometTrack = cometTrack,
                // --no-plate-solve leaves the masters unsolved; a comet run still solves its reference frame below.
                SolveMaster = !parseResult.GetValue(noPlateSolveOpt),
                CometStarLayer = !parseResult.GetValue(noStarLayerOpt),
                CometComposite = !parseResult.GetValue(noCompositeOpt),
                CometMaskArcsec = parseResult.GetValue(cometMaskArcsecOpt),
                InheritedWhiteBalance = inheritedWb,
                Colours = parseResult.GetValue(coloursOpt),
                White = parseResult.GetValue(whiteOpt),
                Enhance = enhanceArg,
                EnhanceBlend = enhanceBlendArg,
                SplitPlates = splitPlatesArg,
                EnhanceOptions = enhanceOptions,
                // The pipeline (MasterPostProcessor) renders the display outputs now, so
                // the PNG / Ultra HDR JPEG + split-plate TIFFs share one WB + bg-neut solve.
                // The --output-format selects which display rendition(s) to emit.
                RenderOutputs = parseResult.GetValue(formatOpt) switch
                {
                    ImageOutputFormat.Png => MasterRenderOutputs.PreviewPng,
                    ImageOutputFormat.UltraHdr => MasterRenderOutputs.UltraHdr,
                    _ => MasterRenderOutputs.None,
                },
                UltraHdrPeakNits = Math.Clamp(parseResult.GetValue(hdrPeakNitsOpt), 1f, 10000f),
                PreviewBoost = previewBoost,
                // The clear nights the viewer recorded on this computer judge cloud, unless the line leaves them out.
                ClearNightReferences = !parseResult.GetValue(noClearNightReferencesOpt),
                // The strategy is chosen against this computer, unless the line says the nominal one (a step's line does).
                NominalProbe = parseResult.GetValue(nominalHostOpt),
                // The RAM the plan is made against; stated, it never changes a pixel.
                MemoryBudgetBytes = MemoryBudget.TryParse(parseResult.GetValue(memoryBudgetOpt), out var memoryBudgetBytes) ? memoryBudgetBytes : null,
                // What a drizzle is added up on; it never changes a pixel either.
                Device = ComputeDevice.Parse(parseResult.GetValue(deviceOpt) ?? "auto"),
            };

            if (OptionsSink is { } optionsSink)
            {
                return optionsSink(options);
            }

            if (options.MosaicRefusal is { } noMosaic)
            {
                consoleHost.WriteError($"--mosaic: {noMosaic}");
                return 1;
            }

            // A card that was asked for and is not there is a usage error: said before the first frame is read, not minutes later.
            if (options.Device.Kind == ComputeDeviceKind.Card)
            {
                var whyNot = "this build computes on no graphics card";
                if (graphicsCards is null || !graphicsCards.TryChoose(options.Device, out _, out whyNot))
                {
                    consoleHost.WriteError($"--device {options.Device}: {whyNot}");
                    return 1;
                }
            }

            var format = parseResult.GetValue(formatOpt);
            var skipPlateSolve = parseResult.GetValue(noPlateSolveOpt);

            // The masked boost is baked into any rendered display raster (PNG or the Ultra HDR
            // SDR base), so it is only truly ignored when no display rendition is emitted.
            if (previewBoost is not null && options.RenderOutputs == MasterRenderOutputs.None)
            {
                consoleHost.WriteScrollable(
                    $"[stack] warning: --saturation/--contrast-boost only affect the rendered display outputs (png / uhdr); ignored with --output-format={format.ToString().ToLowerInvariant()}");
            }

            // JXR is for stretched/processed output (the 'image' command), not a stacking
            // master format; EXR is the unstretched linear HDR master here.
            if (format == ImageOutputFormat.Jxr)
            {
                consoleHost.WriteError("--output-format jxr is not a stacking master format (JXR is for stretched/processed output via the 'image' command). Use 'exr' for the unstretched HDR master, or 'png' / 'none'.");
                return 1;
            }

            // Echo the resolved enhance configuration once so the chosen backend /
            // blend / tuning is captured in the run log (the actual RC-vs-in-house pick
            // is deferred to first EnhanceAsync; this prints the requested intent).
            if (options.Enhance)
            {
                var tuning = enhanceOptions.Tuning;
                var tuneSummary = tuning is null
                    ? "defaults"
                    : $"bxt-sn={tuning.DeblurSharpen?.ToString("0.00") ?? "def"} " +
                      $"nxt-dn={tuning.DenoiseStrength?.ToString("0.00") ?? "auto"} " +
                      $"denoise-passes={tuning.DenoiseIterations?.ToString() ?? "gated"}";
                consoleHost.WriteScrollable(
                    $"[stack] enhance: backend={enhanceOptions.Backend} gradient={enhanceOptions.Gradient.ToString().ToLowerInvariant()} blend={enhanceBlendArg:0.00} " +
                    $"split-plates={(splitPlatesArg ? "on" : "off")} tuning={tuneSummary}");
            }

            // Forward in-flight pipeline progress to the console. Per-group
            // result lines still go through the foreach below; this hook is
            // for the long-running stages (Integrating in particular) where
            // a single group can sit silent for minutes otherwise. We rate-
            // limit Integrating ticks to one line per ~5% strategy progress
            // to avoid flooding the terminal on tile-pipelined strategies
            // that report per-strip.
            // Told INLINE, on the pipeline's own threads, never through Progress<T>: that posts each tick to the thread pool,
            // which the integration's parallel loops hold, so the integrate lines came late, after the integration they
            // describe (the cause StackingPipeline.IntegrationTicks names). Ticks can therefore come from several threads at
            // once, so the 5% step is taken by compare-and-swap. The integration has stages of its own (loading the frames,
            // measuring them, combining the strips), each counted from its start, so the step is kept per stage: the
            // stage times 1000 plus its percent, -1 before the first.
            var lastIntegration = -1;
            var verbose = parseResult.GetValue(verboseOpt);
            // A pilot job's output is a file: only then are the "pilot: progress" lines written, a person at a terminal gets none.
            var reportsToJob = consoleHost.Terminal.IsOutputRedirected;
            var jobProgress = new PilotJobProgress();
            var stageLines = new StackStageLines(verbose);
            var progress = new TianWen.Lib.SynchronousProgress<StackingProgress>(p =>
            {
                if (reportsToJob && StackProgressWords.Of(p) is { } jobWords && jobProgress.LineFor(jobWords) is { } jobLine)
                {
                    consoleHost.WriteScrollable(jobLine);
                }

                // --verbose: what each item did, worded once (the processing app's Detailed log level).
                if (verbose && StackProgressWords.ItemLine(p) is { Length: > 0 } item)
                {
                    consoleHost.WriteScrollable($"[stack]   {item}");
                }

                switch (p.Phase)
                {
                    case StackingPhase.Scanning when p.Scan is { } s:
                    {
                        // Post-walk summary. Always report the scanned count;
                        // append what was dropped so a re-ingested TianWen
                        // product (the silent footgun) is never invisible.
                        // Worded once, by the stack operation: a workbench step says the same line.
                        consoleHost.WriteScrollable($"[stack] {StackOperation.ScanLine(s)}");
                        break;
                    }
                    case StackingPhase.Scanning:
                        consoleHost.WriteScrollable("[stack] scanning...");
                        break;
                    case StackingPhase.BuildingMasters or StackingPhase.Measuring or StackingPhase.Registering:
                        // A stage line: where the pass starts and where it ends (every frame with --verbose), in the words the
                        // processing app's strip uses, worded once by StackProgressWords.
                        if (stageLines.LineFor(p) is { } stageLine)
                        {
                            consoleHost.WriteScrollable(stageLine);
                        }
                        break;
                    case StackingPhase.Integrating when p.Integration is { } integ && integ.TotalItems > 0:
                        var pct = (int)(100.0 * integ.CompletedItems / integ.TotalItems);
                        var stage = (int)integ.Phase;
                        var said = Volatile.Read(ref lastIntegration);
                        var saidPct = said >= 0 && said / 1000 == stage ? said % 1000 : -1;
                        if ((saidPct < 0 || pct >= saidPct + 5 || (pct == 100 && saidPct != 100))
                            && Interlocked.CompareExchange(ref lastIntegration, (stage * 1000) + pct, said) == said
                            && StackProgressWords.Of(p) is { } integrating)
                        {
                            consoleHost.WriteScrollable($"[stack] {p.GroupSlug}: {integrating.Words} ({pct}%)");
                        }
                        break;
                    case StackingPhase.PostProcessing:
                        consoleHost.WriteScrollable($"[stack] {p.GroupSlug}: plate-solve + write");
                        Interlocked.Exchange(ref lastIntegration, -1); // reset for the next group
                        break;
                }
            });

            // The DI-registered ICelestialObjectDB is a singleton but its
            // catalog grid stays empty until InitDBAsync runs (loads
            // Tycho-2 + IC/NGC etc into memory). The GUI / FitsViewer
            // trigger this via their own startup paths; the CLI has been
            // resolving the uninitialised DB and silently feeding it to
            // the master plate-solve, which then returned matched=0/0
            // because the catalog grid was empty (no stars to match
            // against, regardless of how many image stars FindStars
            // detected). Fire-and-forget here so the load (a few hundred
            // ms to seconds depending on disk) overlaps with the scan /
            // register / integrate phases (60-90s typically). The
            // post-processor calls InitDBAsync again just before the
            // CatalogPlateSolver -- since the underlying init is
            // idempotent and singleton-cached, that second call is
            // instant when the background load has completed and
            // otherwise blocks the minimal necessary window. Skipped
            // entirely under --no-plate-solve.
            // A comet run placed by a track or a designation solves its REFERENCE frame against the catalogue whether or
            // not the masters are solved (StackingOptions.SolveMaster), so it is handed the catalogue under
            // --no-plate-solve too. Before, the catalogue's absence was the only switch, and --no-plate-solve --comet
            // derived no rate and skipped every group.
            var cometSolvesReference = options.CometTrack is not null || options.CometDesignation is not null;
            // And a mosaic is laid on the sky by one of its photos' plate solution.
            var handCatalogue = !skipPlateSolve || cometSolvesReference || options.Mosaic;
            if (handCatalogue)
            {
                _ = catalogDb.InitDBAsync(waitForTycho2BulkLoad: true, cancellationToken: ct);
            }

            var pipeline = new StackingPipeline(
                options,
                pipelineLogger,
                catalogDb: handCatalogue ? catalogDb : null,
                progress: progress,
                sharpenPipeline: options.Enhance ? sharpenPipeline : null,
                // Per-step enhance progress (deblur / denoise can run for minutes) -- only
                // wired when enhancing; otherwise ProcessAsync is never reached.
                enhanceProgress: options.Enhance ? EnhanceProgressConsole.Create(consoleHost, "[stack] enhance:") : null,
                // Two callers now: --remove-stars builds the comet layer from starless frames, and a
                // --comet run's companion STAR layer uses the remover on the comet-aligned master to
                // isolate the body it then subtracts from every frame. Passing it costs nothing when
                // unused -- the RC-vs-in-house choice and its licence probe are deferred to the first
                // EnhanceAsync, so merely holding the reference spawns no process.
                starRemover: options.RemoveStarsPerFrame || options.CometStarLayer ? starRemover : null,
                external: external,
                graphicsCards: graphicsCards);
            // The preview PNG + split-plate TIFFs are rendered INSIDE the pipeline
            // (MasterPostProcessor) now, so they share one WB + bg-neut solve and the
            // plates come out colour-matched to the preview. EXR is still written here
            // from the emitted FITS; the SPCC summary comes back on GroupResult.Spcc.

            var groupCount = 0;
            var integratedCount = 0;
            var notEnhanced = new List<NotEnhancedMaster>();
            var isRefused = false;
            try
            {
                await foreach (var result in pipeline.RunAsync(ct))
                {
                    groupCount++;
                    // What became of the group, worded once by the stack operation: a workbench step says the same line.
                    consoleHost.WriteScrollable($"[stack] {StackOperation.GroupLine(result)}");
                    if (!string.IsNullOrEmpty(result.SkipReason))
                    {
                        continue;
                    }
                    integratedCount++;
                    notEnhanced.AddRange(result.NotEnhanced);
                    if (result.CompositeFitsPath is { } compositePath)
                    {
                        // The finished picture of a comet run is neither of the two layers, so name it.
                        consoleHost.WriteScrollable($"[stack] {result.GroupSlug}: composite {Path.GetFileName(compositePath)}");
                    }
                    // Per-stage wall time with stored Items/Pixels denominators (GroupResult.Stages) --
                    // the same table the dataset build prints, so a stack and a bake read side by side.
                    if (!result.Stages.IsDefaultOrEmpty)
                    {
                        foreach (var line in TianWen.Lib.Imaging.Stacking.StageTimings
                            .DescribeTable(result.Stages, result.Elapsed.TotalSeconds)
                            .Split('\n', StringSplitOptions.RemoveEmptyEntries))
                        {
                            consoleHost.WriteScrollable($"[stack]   {line.TrimEnd()}");
                        }
                    }

                    // EXR companion path: short-circuit before the PNG renderer
                    // block. Both master + autocrop are written as float-true
                    // .exr next to the FITS, no SPCC / stretch involved -- the
                    // unstretched linear HDR master.
                    if (format == ImageOutputFormat.Exr && result.MasterFitsPath is { } masterFitsForExr)
                    {
                        var autocropFitsForExr = Path.Combine(
                            Path.GetDirectoryName(masterFitsForExr) ?? string.Empty,
                            Path.GetFileNameWithoutExtension(masterFitsForExr) + "_autocrop.fits");
                        if (Image.TryReadFitsFile(masterFitsForExr, out var masterImageForExr, out _) && masterImageForExr is not null)
                        {
                            try
                            {
                                var exrPath = Path.ChangeExtension(masterFitsForExr, ".exr");
                                await masterImageForExr.WriteExrAsync(exrPath, DebayerAlgorithm.VNG, ct);
                                consoleHost.WriteScrollable($"[stack] {result.GroupSlug}: wrote {Path.GetFileName(exrPath)} (EXR HDR)");
                            }
                            catch (Exception ex)
                            {
                                consoleHost.WriteError($"[stack] {result.GroupSlug}: master EXR failed: {ex.Message}");
                            }
                        }
                        if (File.Exists(autocropFitsForExr)
                            && Image.TryReadFitsFile(autocropFitsForExr, out var cropImageForExr, out _)
                            && cropImageForExr is not null)
                        {
                            try
                            {
                                var cropExrPath = Path.ChangeExtension(autocropFitsForExr, ".exr");
                                await cropImageForExr.WriteExrAsync(cropExrPath, DebayerAlgorithm.VNG, ct);
                                consoleHost.WriteScrollable($"[stack] {result.GroupSlug}: wrote {Path.GetFileName(cropExrPath)} (EXR HDR)");
                            }
                            catch (Exception ex)
                            {
                                consoleHost.WriteError($"[stack] {result.GroupSlug}: autocrop EXR failed: {ex.Message}");
                            }
                        }
                    }

                    // SPCC summary + per-gate funnel from the pipeline's preview solve
                    // (computed in MasterPostProcessor now, against the ENHANCED master when
                    // enhancing -- so it reflects the actual output the PNG + split plates
                    // share). Release console is Warning-floored, so the renderer's ILogger
                    // lines are file-only; surface the summary here through IConsoleHost.
                    //
                    // Funnel reads: "of <detected> stars FindStarsAsync reported, breakdown by
                    // gate to the photometric kappa-sigma stage" -- lets us answer "why are we
                    // losing X% of stars" by which counter dominates (no-cand = catalog missing,
                    // tol-miss = WCS distortion, no-bv = Tycho-2 photometry gaps, k-rej =
                    // kappa-sigma outliers after the match).
                    {
                        if (result.Spcc is { } s)
                        {
                            consoleHost.WriteScrollable(
                                $"[stack] {result.GroupSlug}: SPCC WB=({s.WbR:F3}, {s.WbG:F3}, {s.WbB:F3}) " +
                                $"{s.FinalMatches}/{s.InitialMatches} Tycho-2 matches " +
                                $"({s.Iterations} iters, {s.Elapsed.TotalMilliseconds:F0} ms)");

                            var f = s.Funnel;
                            var kRej = s.InitialMatches - s.FinalMatches;
                            var gate = f.MagGateActive ? $"zp={f.ZeroPoint:F2}" : "off";
                            // Probe stats are NaN when the field was too sparse for adaptive sizing;
                            // surface "probe=off" in that case so the log is unambiguous.
                            var probe = float.IsNaN(f.ProbeMedianArcsec)
                                ? "off"
                                : $"med={f.ProbeMedianArcsec:F1}\" mad={f.ProbeMadArcsec:F1}\"";
                            consoleHost.WriteScrollable(
                                $"[stack] {result.GroupSlug}: SPCC funnel " +
                                $"detected={f.Detected} wcs-fail={f.WcsFail} no-cand={f.NoCandidates} " +
                                $"tol-miss={f.TolMissed} rej-mag={f.RejMagDiff} no-bv={f.NoBmv} no-v={f.NoVmag} " +
                                $"accepted={f.Accepted} k-rej={kRej} " +
                                $"tol={f.EffectiveRadiusArcsec:F1}\" probe={probe} mag-gate={gate}");

                            // Per-quadrant tol-miss + rej-mag localisation -- a corner heavy on
                            // tol-miss% points at lens distortion (SIP); a corner heavy on rej-mag
                            // points at dense-field close-pair contamination that the magnitude
                            // gate caught (or at zero-point bias if every quadrant rises together).
                            consoleHost.WriteScrollable(
                                $"[stack] {result.GroupSlug}: SPCC by-quadrant (det/tol-miss/rej-mag/acc)  " +
                                $"TL={f.TL.Detected}/{f.TL.TolMissed}/{f.TL.RejMagDiff}/{f.TL.Accepted}  " +
                                $"TR={f.TR.Detected}/{f.TR.TolMissed}/{f.TR.RejMagDiff}/{f.TR.Accepted}  " +
                                $"BL={f.BL.Detected}/{f.BL.TolMissed}/{f.BL.RejMagDiff}/{f.BL.Accepted}  " +
                                $"BR={f.BR.Detected}/{f.BR.TolMissed}/{f.BR.RejMagDiff}/{f.BR.Accepted}");
                        }
                    }
                }
            }
            // A nominal-host step is refused when this computer cannot run the pick, and so is a strategy stated by hand that cannot stack these
            // lights; the verb says it in the step's own words. Anything else is a fault and keeps its stack trace.
            catch (IntegrationRefusedException ex)
            {
                consoleHost.WriteError($"[stack] {ex.Message}");
                isRefused = true;
            }

            if (!isRefused)
            {
                consoleHost.WriteScrollable($"[stack] done: {integratedCount} integrated / {groupCount} groups");
            }
            // Last of all, for it is what the run was asked for and did not do: said only as it happens, it goes by long before the end.
            foreach (var line in notEnhanced.SelectMany(NotEnhanced))
            {
                consoleHost.WriteError($"[stack] {line}");
            }
            return isRefused || notEnhanced.Count > 0 ? 1 : 0;
        });
        return stackCommand;
    }

    /// <summary>What a run says at its end of a master that it wrote and could not enhance: why, and what can be done.</summary>
    private static string[] NotEnhanced(NotEnhancedMaster master) =>
    [
        $"NOT ENHANCED: {Path.GetFileName(master.MasterFitsPath)}: {master.Why}",
        $"The stack itself is whole. To enhance it by itself: tianwen image sharpen \"{master.MasterFitsPath}\"",
    ];
}

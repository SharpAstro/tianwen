using System;
using System.Collections.Immutable;
using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Optics;
using TianWen.Lib.Imaging.Planetary;
using TianWen.Lib.Imaging.Stacking;
using TianWen.UI.Abstractions;

namespace TianWen.Cli;

/// <summary>
/// <c>tianwen planetary stack &lt;ser-file&gt;...</c> -- end-to-end planetary lucky-imaging stack of a SER video, or of a
/// run of them joined in time order (<see cref="PlanetaryFrameSequence"/>), each frame carried through the planet's rotation to
/// the run's middle first when the turn moves the disk's middle a pixel or more (docs/plans/planetary-restoration.md, R6 part 2):
/// grade the frames by sharpness, keep the best, align (global disk-COM + cross-correlation against a stack of the best frames,
/// then feature-driven alignment points + a per-AP displacement mesh), integrate with per-AP "best-of"
/// quality weighting, and optionally wavelet-sharpen. Every default is the measured best of R4 to R6 (the enhanced pipeline,
/// #1159); <c>--legacy</c> stacks as every master before it was. Wraps <see cref="LuckyImagingStacker"/>. Writes the
/// linear integrated master as FITS, an optional wavelet-sharpened master FITS, and a high-key planetary
/// PNG preview via <see cref="MasterPreviewRenderer.RenderPlanetaryAsync"/> (per-channel black point +
/// common-scale + gentle gamma -- the deep-sky MTF auto-stretch would blow a bright disk out to white;
/// no plate-solve / SPCC, a planet has no field stars). <c>--auto</c> is AUTO (#817, A4 #1391): the capture identified and stacked at
/// the defaults with nothing asked, by <see cref="PlanetaryAuto"/>, the routine the viewer's Auto view runs.
/// </summary>
internal sealed class PlanetaryStackSubCommand(
    IConsoleHost consoleHost,
    MasterPreviewRenderer previewRenderer,
    TianWen.Lib.Devices.IExternal external)
{
    private enum QualityMetric
    {
        Laplacian,
        Gradient,
    }

    private enum Correlation
    {
        /// <summary>A plain cross-correlation, its peak climbed (R5's measured best on 8-bit frames).</summary>
        Plain,

        /// <summary>Phase correlation, every frequency weighted alike (every stack before the enhanced pipeline).</summary>
        Whitened,
    }

    // A stack left unsharpened keeps the best tenth: R4's raw optimum, 5 to 10 % of 3,000 frames, where each frame added blurs it.
    private const double UnsharpenedKeep = 0.1;

    private enum SharpenPreset
    {
        /// <summary>Boosts the finest band hardest (<see cref="WaveletSharpenOptions.PlanetaryDefault"/>).</summary>
        Default,

        /// <summary>Boosts the mid belt-structure band, holds the finest down (<see cref="WaveletSharpenOptions.Bandpass"/>).</summary>
        Bandpass,

        /// <summary>Boosts fine AND mid in one pass -- AutoStakkert-sharpen + bandpass (<see cref="WaveletSharpenOptions.Combo"/>).</summary>
        Combo,
    }

    public Command Build()
    {
        var serArg = new Argument<string[]>("ser-files")
        {
            Description = "The .ser planetary video to stack, or several of one run, joined in time order (or none, with --session).",
            Arity = ArgumentArity.ZeroOrMore,
        };
        var sessionOpt = new Option<string?>("--session")
        {
            Description = "Stack a session of the survey's manifest (--manifest) as one run, its captures joined in time order, by its name (planetary survey prints them; #1308).",
        };
        var manifestOpt = new Option<string?>("--manifest")
        {
            Description = "The survey's manifest (planetary survey -o) that --session names a session of.",
        };
        var epochOpt = new Option<string?>("--epoch")
        {
            Description = "The instant a de-rotated run is carried to: a UTC time (2022-09-29T13:05:00Z), or a capture whose best frame's time it is, such as the run's middle file. The middle of the whole run when not given (#1308).",
        };
        var derotateOpt = new Option<bool>("--derotate")
        {
            Description = "Carry every frame through the planet's rotation to the run's middle before it is stacked, however short the run (R6): over a run of minutes the belts move and the limb does not. Needs the frames' timestamps. The north is the one the run's first and last quarters agree on. Without it a run of Jupiter is de-rotated when the planet's turn moves its disk's middle a pixel or more. Saturn's globe turns under rings that stay where they lie (S5, #1234).",
        };
        var noDerotateOpt = new Option<bool>("--no-derotate")
        {
            Description = "Stack every frame as taken, however long the run.",
        };
        var planetOpt = new Option<string?>("--planet")
        {
            Description = "The planet whose rotation is taken out: jupiter or saturn. Read off the capture's file or folder name when not given.",
        };
        var legacyOpt = new Option<bool>("--legacy")
        {
            Description = "Stack as every master before the enhanced pipeline (#1159) was: the Laplacian keeping a quarter, phase correlation against the best frame, bilinear resampling, no de-rotation. An option given beside it still applies.",
        };
        var truthOpt = new Option<string?>("--truth")
        {
            Description = "A synthetic capture's truth (planetary degrade's .truth.fits; a colour capture's .truth.r/.g/.b.fits beside it): every master written is scored against it, R3's band transfer and error and the limb's undershoot. The master then keeps the frames' full size (--no-crop), the truth's grid.",
        };
        var turnNorthOverOpt = new Option<bool>("--turn-north-over")
        {
            Description = "Under --derotate, turn the north the run agreed on over: the planet then turns backwards (a check, never a stack).",
        };
        var northOpt = new Option<double?>("--north")
        {
            Description = "The planet's north, degrees from +x toward +y, that a de-rotation takes instead of reading the run's own first and last quarters (#1347): a session's, as --each-file decides it. The limb fit's axis is kept and, of its two ways round, the one nearer this.",
        };
        var eachFileOpt = new Option<bool>("--each-file")
        {
            Description = "With --session (or several SER files of one run): read the session's north once, from its first and last captures, and stack each capture on its own with it, a master each in a folder of its own named after it (#1347). A capture's own quarters, minutes apart, can tie on a bland globe; the session's ends, hours apart, do not.",
        };

        var outputOpt = new Option<string?>("--output", "-o")
        {
            Description = "Output directory for master_*.fits / *.png. Defaults to the SER file's directory.",
        };
        var labelOpt = new Option<string?>("--label")
        {
            Description = "Filename prefix for this run's outputs (e.g. 'k10_ap400'), so multiple experiments can share one output folder without colliding. Empty = no prefix.",
        };
        var keepOpt = new Option<double?>("--keep")
        {
            Description = "Fraction of frames to keep, sharpest first (lucky imaging). By default half when the master is sharpened (#1083: restoration divides the blur out, and every frame then lowers the noise) and a tenth under --no-sharpen (R4); a quarter under --legacy.",
        };
        var pointKeepOpt = new Option<double?>("--point-keep")
        {
            Description = "Each alignment point keeps its own best share of the frames --keep selects (#1350, Strata's Warp+): every such frame scored at every point by its patch's gain in a trous band 2 against the stacked reference, a pixel weighted by the share of the points about it that kept the frame. --keep 1 --point-keep K is Warp+; --keep 0.25 --point-keep 0.2 keeps 5 % of the frames a point from the best quarter. The alignment-point stack only.",
        };
        var gradeCacheOpt = new Option<string?>("--grade-cache")
        {
            Description = "A folder each capture file's frame grades are kept in between stacks (#1351): a second stack of the same file, at another --keep or in a session, does not grade it again. Keyed by the file's path, size and time and the grading's estimator.",
        };
        var qualityOpt = new Option<QualityMetric?>("--quality")
        {
            Description = "Sharpness metric for grading + per-AP best-of: gradient (Sobel energy, the default; R4 ranks 8-bit frames by it at +0.87 against their true transfer) or laplacian (variance, +0.19; the --legacy metric).",
        };
        var globalOpt = new Option<bool>("--global")
        {
            Description = "Use whole-disk translation only (the cheap global align), skipping alignment points + the mesh warp. Faster, but no per-region distortion correction.",
        };
        var drizzleOpt = new Option<float>("--drizzle")
        {
            Description = "Bayer drizzle at this output scale (e.g. 1.5 = Drizzle1.5). Forward-scatters raw CFA samples onto an upscaled grid with NO interpolation/demosaic - recovers sub-Bayer resolution, and (by default) forward-scatters through the per-AP displacement mesh so it also gets the local seeing de-warp. 0 (default) = off (mesh/translate integrator). Bayer source only; see --drizzle-global to use whole-disk alignment instead.",
            DefaultValueFactory = _ => 0f,
        };
        var drizzlePixfracOpt = new Option<float>("--drizzle-pixfrac")
        {
            Description = "Drizzle drop size in (0, 1], a fraction of a photosite. 0.5 (default, measured on the sensor grid, #1092); 1 is a whole photosite (the most coverage per frame). Ignored unless --drizzle > 0.",
            DefaultValueFactory = _ => PlanetaryDrizzleOptions.DefaultPixfrac,
        };
        var drizzleGlobalOpt = new Option<bool>("--drizzle-global")
        {
            Description = "Drizzle with whole-disk global alignment only, skipping the per-AP displacement mesh. The mesh (on by default) forward-scatters each raw sample through the local seeing de-warp for sharper, more even detail; this flag is the cheaper whole-disk A/B baseline. Ignored unless --drizzle > 0.",
        };
        var noPerPointOpt = new Option<bool>("--no-per-point")
        {
            Description = "Disable per-AP best-of weighting (each output pixel drawn more from frames locally sharp there). Folds frames in with their global quality weight only. Ignored under --global.",
        };
        var noSignalGateOpt = new Option<bool>("--no-signal-gate")
        {
            Description = "Disable the signal-confidence gate on the per-AP best-of weighting. The gate keeps best-of on the bright disk but uses an unbiased mean in faint regions; disabling it lets the local-sharpness weight amplify the faint halo (use only for A/B comparison). Ignored under --global / --no-per-point.",
        };
        var noChannelAlignOpt = new Option<bool>("--no-channel-align")
        {
            Description = "Leave a colour master's planes where the stack put them. By default red and blue are moved onto green before the demosaic, as AutoStakkert's RGB align does: the atmosphere's dispersion leaves the colours apart (#1202). Each colour is read by its own limb fit when the planet and the capture's time are known, else by correlation. Off under --legacy.",
        };
        var noCropOpt = new Option<bool>("--no-crop")
        {
            Description = "Keep the master at the frames' full size. By default it is cropped to the largest rectangle 95 % of the frames' weight reached (#1300): the frames are moved onto the reference, so the edges are reached by fewer of them, or by none, hold no part of the planet and ring under the sharpening. The planet, its rings and its moons are never cut.",
        };
        var colourSaturationOpt = new Option<double>("--colour-saturation")
        {
            Description = "The saturation a colour master of Jupiter or Saturn is balanced at: its disk's mean colour (Saturn's globe where its rings leave it clear) is taken to the planet's own (OPAL's reflectance through the eye's response, #1212, #1235), one gain a channel, then saturated about that colour at each pixel's luminance. Both masters are balanced, the FITS cards CBALGNR, CBALGNB and CBALSAT say by how much. 1.1, the default (#1664), gives back the colour contrast the blur takes, as the twins' truth measured it (L-COLOUR); 1 is the gains alone, the default from 2026-10-06 to 10-19; 1.4 was the default until 2026-10-06.",
            DefaultValueFactory = _ => PlanetaryColourBalance.DefaultSaturation,
        };
        var whitePointOpt = new Option<string>("--white-point")
        {
            Description = "What the colour balance takes the disk's mean to (#1664): opal (the default, the planet's own colour from OPAL's reflectance) or neutral (grey). Both outside observers' Jupiter posts are near grey and both Saturn posts warm like OPAL's, so neither follows from them; the FITS card CBALWP says neutral.",
            DefaultValueFactory = _ => "opal",
        };
        var noColourBalanceOpt = new Option<bool>("--no-colour-balance")
        {
            Description = "Leave a colour master's colours as the camera recorded them. Off under --legacy.",
        };
        var colourMatrixOpt = new Option<string>("--colour-matrix")
        {
            Description = "What the colour balance goes through after its gains (#1279): camera (the default: the camera's own matrix, from its sensor's QE and the CFA's curves, found by the master's INSTRUME, which the stack writes from the SER header; the FITS card CBALCAM names it, and a camera the curves do not know is balanced by its gains alone) or none (the gains alone, the balance before 2026-10-12).",
            DefaultValueFactory = _ => "camera",
        };
        var noSharpenOpt = new Option<bool>("--no-sharpen")
        {
            Description = "Skip sharpening. By default the master is sharpened into a separate master_*_sharpened.fits and the PNG: by gains derived from the stack through the limb's edge when the telescope is given (--aperture-mm or --telescope, R8), else by PlanetaryDefault with the limb kept as stacked; the raw linear master is never sharpened.",
        };
        var sharpenPresetOpt = new Option<SharpenPreset?>("--sharpen-preset")
        {
            Description = "Sharpen by a fixed wavelet profile instead of the derived gains (an a-trous decomposition is a bank of frequency bands; the preset is the gain curve over them): 'default' boosts the finest band hardest; 'bandpass' boosts the mid belt-structure band and holds the finest down; 'combo' boosts fine AND mid in one pass. Ignored under --no-sharpen or when --sharpen-gains is given; --legacy sharpens by 'default'.",
        };
        var wavelengthOpt = new Option<string?>("--wavelength")
        {
            Description = "The filter's effective wavelength, nm, for the derived sharpening's diffraction: one for a mono capture (550, a broadband luminance, when not given), a comma list for a colour one's channels (610, 530, 460 when not given).",
        };
        var fixOpt = new Option<PlanetaryLimbFix?>("--limb-fix")
        {
            Description = "How the derived sharpening keeps the limb from ringing: modeltoframe (the measured choice when not given, #1681), modelfeathered (the one before), plain, floored, bounded, limbchannel or feathered.",
        };
        var strengthOpt = new Option<double>("--strength")
        {
            Description = "How far past the truth the derived sharpening takes bands 2 and 3 (#1251): 1, the default, is the truth on the twins; a capture's own post sits at about 1.5 to 2.",
            DefaultValueFactory = _ => 1,
        };
        var sharpenLuminanceOpt = new Option<bool>("--sharpen-luminance")
        {
            Description = "Sharpen a colour master's luminance once and keep the stack's own colour, rather than each channel through its own diffraction (#1295): an option, since the colour twins kept the per-channel default nearer their truth, while on a real Saturn it takes away the teal fringe between the globe and the inner ring.",
        };
        var channelLimbOpt = new Option<string>("--fit-channels")
        {
            Description = "What a colour master's channels are each read against for the derived sharpening (#1498): shared (the default: one limb fit of the channels' mean) or per-channel (each channel's own fit).",
            DefaultValueFactory = _ => "shared",
        };
        var limbKOpt = new Option<string>("--fit-k")
        {
            Description = "Minnaert's k in the limb fit the derived sharpening is read through (#1221, #1498): fitted (the default), opal (held at OPAL's, Jupiter only), or the k to hold for each channel (0.85,0.82,0.84, the last repeated; a shared fit holds their mean).",
            DefaultValueFactory = _ => "fitted",
        };
        var edgeReachOpt = new Option<double?>("--edge-reach")
        {
            Description = "Take the derived sharpening's kernel as the physical one fitted to the limb's edge from 0.02 cycles a pixel to this, carried by its physics to the cutoff, rather than the edge as read at every frequency (#1498).",
        };
        var plateScaleOpt = new Option<double?>("--plate-scale")
        {
            Description = "The master's plate scale in seconds of arc a pixel: the derived sharpening's limb fit holds the planet's equatorial radius at the ephemeris's semi-diameter over it, rather than fitting it (#1498).",
        };
        var learnedOpt = new Option<bool>("--learned-gains")
        {
            Description = "Take the derived sharpening's a trous gains, channel by channel, from the learned model (#1552, PlanetaryGainsModels) where the master lies inside what it was fitted on (its sampling, and its limb's edge inside its twins'); elsewhere the derived gains stand, and the words say which, and why.",
        };
        var pupil = PlanetaryMasterScore.PupilOptions();
        var sharpenGainsOpt = new Option<string?>("--sharpen-gains")
        {
            Description = "Override the wavelet per-scale gains as a comma list, finest scale first (e.g. '2,1.8,1.4,1.1,1'). Length sets the scale count. Takes precedence over --sharpen-preset. Ignored under --no-sharpen.",
        };
        var noPngOpt = new Option<bool>("--no-png")
        {
            Description = "Skip the stretched PNG preview (just the linear master FITS outputs).",
        };
        var pngGammaOpt = new Option<double>("--png-gamma")
        {
            Description = "Midtones gamma for the high-key planetary PNG preview. 1.0 = pure linear (planets need little stretching); lower lifts the belts. Default 0.75. Ignored under --no-png.",
            DefaultValueFactory = _ => 0.75,
        };
        var reportOpt = new Option<bool>("--report")
        {
            Description = "Also draw the run's frame-quality curve beside its master (<master>_quality.png, #1364): the frames sorted best first with the keep's cut marked, and their quality through the run in time order, a segment a file.",
        };
        var reportOnlyOpt = new Option<bool>("--report-only")
        {
            Description = "Grade the run and draw its frame-quality curve as --report does, stacking nothing: with --grade-cache from the grades a stack already kept, so a keep can be chosen before the stack runs.",
        };

        // Advanced alignment knobs (sensible defaults; only touch for tuning).
        var tileSizeOpt = new Option<int>("--align-tile")
        {
            Description = "Advanced: phase-correlation tile edge for global alignment. 0 = auto-size to the disk.",
        };
        var apSpacingOpt = new Option<int>("--ap-spacing")
        {
            Description = "Advanced: alignment-point grid cell spacing (px). Smaller = more APs.",
            DefaultValueFactory = _ => 24,
        };
        var maxApOpt = new Option<int>("--max-ap")
        {
            Description = "Advanced: maximum number of alignment points to track.",
            DefaultValueFactory = _ => 64,
        };
        var patchSizeOpt = new Option<int>("--ap-patch")
        {
            Description = "Advanced: power-of-two patch edge phase-correlated per alignment point.",
            DefaultValueFactory = _ => 32,
        };
        var correlationOpt = new Option<Correlation?>("--correlation")
        {
            Description = "How frames and points are registered: plain (a cross-correlation, its peak climbed; the default, R5: 3 times better placed on a single 8-bit frame) or whitened (phase correlation, the --legacy registration).",
        };
        var interpolationOpt = new Option<WarpInterpolation?>("--interpolation")
        {
            Description = "The kernel each frame is resampled by as it is stacked: lanczos3clamped (the default; R5 part 3: band 1's error 0.014 to 0.024 lower), lanczos3 or bilinear (the --legacy kernel). Not drizzle, which scatters.",
        };
        var referenceFramesOpt = new Option<int?>("--reference-frames")
        {
            Description = "Register against a stack of this many of the best frames (1,000 by default, as AutoStakkert does; R5 part 3), or 0 for the best frame alone (--legacy).",
        };
        var meshSpacingOpt = new Option<float>("--mesh-spacing")
        {
            Description = "Advanced: displacement-mesh node spacing (px). Smaller = finer distortion correction.",
            DefaultValueFactory = _ => 24f,
        };
        var meshInfluenceOpt = new Option<float?>("--mesh-influence")
        {
            Description = "Advanced: how far a point's displacement reaches into the mesh (px; 48 by default). A dense grid wants it near its spacing (#1081, #1195).",
        };
        var meshRegularizationOpt = new Option<float?>("--mesh-regularization")
        {
            Description = "Advanced: the weight the global shift holds in each mesh node's blend of the points (0.25 by default, above zero): a node one point dominates reads 1 / (1 + this) of it (#1412).",
        };
        var placementOpt = new Option<PlanetaryPointPlacement?>("--ap-placement")
        {
            Description = "Advanced: where alignment points go: peakfraction (a fifth of the strongest gradient in the bright disk's box, the default) or overplanet (the whole planet, by the frame's own noise, #1253; Saturn gets points on its globe).",
        };
        var estimatorOpt = new Option<string?>("--estimator")
        {
            Description = "Advanced: how each point's shift is read: correlation (windowed, the default), weighted (the correlation by its maximum-likelihood weight) or sdf (square difference, #1082).",
        };

        var autoOpt = new Option<bool>("--auto")
        {
            Description = "AUTO (#817): nothing asked. The capture is identified (its planet, its filter and its telescope, read from its header, its capture program's settings beside it, its file and folder names and its frames, the telescope else the one last given for its camera) and stacked and sharpened at the measured defaults, as the viewer's Full view does: master_<capture>_auto.fits, its _sharpened and its PNG. --planet, --wavelength (one, for a mono capture), --aperture-mm with --design, or --telescope give what it would read, and a telescope given is remembered for the capture's camera. Three choices about the finished masters go with it and do not tune the stack: --strength, --sharpen-luminance, and --colour-saturation or --no-colour-balance. Every other setting is refused.",
        };
        var designOpt = PlanetaryMasterScore.DesignOption();
        // What lets a project's planetary stack step (PlanetaryStackOperation) be done from a terminal: its two files
        // named, and nothing taken from this computer's memory.
        var masterOpt = new Option<string?>("--master")
        {
            Description = "With --auto and --sharpened: the file the linear master is written to, in place of master_<capture>_auto.fits in the output folder.",
        };
        var sharpenedOpt = new Option<string?>("--sharpened")
        {
            Description = "With --auto and --master: the file the sharpened master is written to.",
        };
        var noTelescopeMemoryOpt = new Option<bool>("--no-telescope-memory")
        {
            Description = "With --auto: do not take the telescope this camera was last said to be on, and do not remember one. The run then follows from the capture and the options alone, as a project's step does.",
        };
        var halvesOpt = new Option<bool>("--halves")
        {
            Description = "Also fold the frames into two halves, alternately by rank, and write them beside the master on its grid (master_*_halfA.fits, _halfB.fits): half their difference is the master's noise, which planetary sharpen --shrink reads (#1313). The alignment-point stack only.",
        };

        var command = new Command("stack", "Stack a planetary SER video into a sharpened lucky-imaging master.")
        {
            Arguments = { serArg },
            Options =
            {
                outputOpt, labelOpt, keepOpt, pointKeepOpt, gradeCacheOpt, qualityOpt, globalOpt, drizzleOpt, drizzlePixfracOpt, drizzleGlobalOpt,
                noPerPointOpt, noSignalGateOpt, noChannelAlignOpt, noCropOpt, colourSaturationOpt, whitePointOpt, noColourBalanceOpt, colourMatrixOpt,
                noSharpenOpt, sharpenPresetOpt, sharpenGainsOpt, wavelengthOpt, fixOpt, strengthOpt, sharpenLuminanceOpt, channelLimbOpt, limbKOpt, edgeReachOpt, plateScaleOpt, learnedOpt, pupil.ApertureMm, pupil.Obstruction, pupil.Telescope, noPngOpt, pngGammaOpt, reportOpt, reportOnlyOpt,
                tileSizeOpt, apSpacingOpt, maxApOpt, placementOpt, patchSizeOpt, meshSpacingOpt, meshInfluenceOpt, meshRegularizationOpt, estimatorOpt, correlationOpt, interpolationOpt,
                referenceFramesOpt, derotateOpt, noDerotateOpt, planetOpt, turnNorthOverOpt, northOpt, eachFileOpt, legacyOpt, truthOpt, halvesOpt, sessionOpt, manifestOpt, epochOpt,
                autoOpt, designOpt, masterOpt, sharpenedOpt, noTelescopeMemoryOpt,
            },
        };

        // What --auto refuses: every setting it would otherwise take, since AUTO's are the measured defaults (A2, #1389).
        // Not among them are AUTO's three choices about the finished masters (PlanetaryAutoChoices, #2468): the strength,
        // the luminance-only sharpening, and the colour balance's saturation or none. None of them tunes the stack.
        Option[] autoRefuses =
        [
            keepOpt, pointKeepOpt, qualityOpt, globalOpt, drizzleOpt, drizzlePixfracOpt, drizzleGlobalOpt, noPerPointOpt, noSignalGateOpt,
            noChannelAlignOpt, noCropOpt, whitePointOpt, colourMatrixOpt, noSharpenOpt, sharpenPresetOpt, sharpenGainsOpt, fixOpt,
            channelLimbOpt, limbKOpt, edgeReachOpt, plateScaleOpt, learnedOpt, pupil.Obstruction, tileSizeOpt, apSpacingOpt, maxApOpt, placementOpt, patchSizeOpt, meshSpacingOpt, meshInfluenceOpt,
            meshRegularizationOpt, estimatorOpt, correlationOpt, interpolationOpt, referenceFramesOpt, derotateOpt, noDerotateOpt, turnNorthOverOpt, northOpt, eachFileOpt,
            legacyOpt, truthOpt, halvesOpt, epochOpt, reportOnlyOpt,
        ];

        command.SetAction(async (parseResult, ct) =>
        {
            var serPaths = parseResult.GetValue(serArg) ?? [];
            if (PlanetaryMasterScore.LimbReading(consoleHost, parseResult.GetValue(channelLimbOpt), parseResult.GetValue(limbKOpt)) is not { } limbReading)
            {
                return 1;
            }
            if (parseResult.GetValue(plateScaleOpt) is <= 0 and var badScale)
            {
                consoleHost.WriteError(string.Create(CultureInfo.InvariantCulture, $"--plate-scale {badScale}: seconds of arc a pixel, above 0"));
                return 1;
            }
            if (parseResult.GetValue(sessionOpt) is { } sessionName)
            {
                if (serPaths.Length > 0)
                {
                    consoleHost.WriteError("Give the run's SER files or a --session, not both.");
                    return 1;
                }
                if (parseResult.GetValue(manifestOpt) is not { } manifestPath || !File.Exists(manifestPath))
                {
                    consoleHost.WriteError("--session names a session of the survey's manifest: give it with --manifest (planetary survey -o).");
                    return 1;
                }
                // The sessions are found again from the manifest's captures, by the rule this build holds: a manifest written before
                // #1336 lists a filter-wheel run as one session of every filter.
                var manifest = await PlanetaryCorpus.ReadManifestAsync(manifestPath, ct);
                if (manifest is null
                    || PlanetaryCorpus.Sessions(manifest.Captures).FirstOrDefault(s => string.Equals(s.Name, sessionName, StringComparison.OrdinalIgnoreCase)) is not { } session)
                {
                    consoleHost.WriteError($"No session named '{sessionName}' in {manifestPath}; planetary survey prints the sessions it found.");
                    return 1;
                }
                serPaths = session.Captures;
                consoleHost.WriteScrollable($"[planetary] session '{session.Name}': {session.Captures.Length} captures, {session.Frames} frames, {session.FirstUtc} to {session.LastUtc}");
            }
            if (serPaths.Length == 0)
            {
                consoleHost.WriteError("Give the SER files of one run, or --session NAME --manifest PATH.");
                return 1;
            }
            if (serPaths.FirstOrDefault(path => !File.Exists(path)) is { } missing)
            {
                consoleHost.WriteError($"SER file does not exist: {missing}");
                return 1;
            }
            var serPath = serPaths[0];
            if (parseResult.GetValue(autoOpt))
            {
                return await AutoAsync();
            }
            if (parseResult.GetValue(designOpt) is not null)
            {
                consoleHost.WriteError("--design gives --auto the telescope's design; without --auto, give --obstruction.");
                return 1;
            }
            if (parseResult.GetValue(masterOpt) is not null || parseResult.GetValue(sharpenedOpt) is not null || parseResult.GetValue(noTelescopeMemoryOpt))
            {
                consoleHost.WriteError("--master, --sharpened and --no-telescope-memory go with --auto.");
                return 1;
            }

            var colourMatrix = (parseResult.GetValue(colourMatrixOpt) ?? "camera").ToLowerInvariant();
            if (colourMatrix is not ("camera" or "none"))
            {
                consoleHost.WriteError($"--colour-matrix {colourMatrix}: camera or none");
                return 1;
            }
            var whitePoint = (parseResult.GetValue(whitePointOpt) ?? "opal").ToLowerInvariant();
            if (whitePoint is not ("opal" or "neutral"))
            {
                consoleHost.WriteError($"--white-point {whitePoint}: opal or neutral");
                return 1;
            }
            var legacy = parseResult.GetValue(legacyOpt);
            var baseline = legacy ? PlanetaryStackOptions.Legacy : new PlanetaryStackOptions();
            var keep = parseResult.GetValue(keepOpt)
                ?? (!legacy && parseResult.GetValue(noSharpenOpt) ? UnsharpenedKeep : baseline.KeepFraction);
            if (keep is <= 0 or > 1)
            {
                consoleHost.WriteError($"--keep must be in (0, 1]; got {keep}.");
                return 1;
            }
            var derotate = parseResult.GetValue(derotateOpt);
            if (derotate && parseResult.GetValue(noDerotateOpt))
            {
                consoleHost.WriteError("--derotate and --no-derotate ask for opposite things.");
                return 1;
            }
            var planetName = parseResult.GetValue(planetOpt)?.ToLowerInvariant();
            var planet = PlanetaryGeometrySubCommands.ParsePlanet(planetName, serPaths[0]);
            if (planetName is not null && planet is null)
            {
                consoleHost.WriteError($"--planet {planetName}: jupiter or saturn.");
                return 1;
            }
            if (derotate && (planet is not { } named || !PhysicalEphemeris.SupportsPlanetaryStacking(named)))
            {
                consoleHost.WriteError("--derotate: name the planet to de-rotate (--planet jupiter or saturn); the capture's name does not say which.");
                return 1;
            }

            var outputDir = parseResult.GetValue(outputOpt)
                ?? Path.GetDirectoryName(Path.GetFullPath(serPath))
                ?? Directory.GetCurrentDirectory();
            Directory.CreateDirectory(outputDir);

            var metric = parseResult.GetValue(qualityOpt);
            var useGlobal = parseResult.GetValue(globalOpt);
            var drizzleScale = parseResult.GetValue(drizzleOpt);
            var useDrizzle = drizzleScale > 0f;
            var halves = parseResult.GetValue(halvesOpt);
            var pointKeep = parseResult.GetValue(pointKeepOpt);
            if (pointKeep is { } pointShare && (pointShare is <= 0 or > 1 || useDrizzle || useGlobal))
            {
                consoleHost.WriteError(useDrizzle || useGlobal
                    ? "--point-keep chooses each alignment point's frames: the alignment-point stack only, not a drizzle or a global one."
                    : $"--point-keep must be in (0, 1]; got {pointShare}.");
                return 1;
            }
            if (halves && (useDrizzle || useGlobal))
            {
                consoleHost.WriteError("--halves folds its halves beside the alignment-point stack, not a drizzle or a global one.");
                return 1;
            }

            // Parse the optional wavelet gains override before doing any heavy work so a typo fails fast. A fixed profile (a preset, the
            // gains given, or --legacy) sharpens as every master before the enhanced pipeline; otherwise the sharpening is derived.
            var sharpen = !parseResult.GetValue(noSharpenOpt);
            WaveletSharpenOptions? sharpenOptions = null;
            if (sharpen)
            {
                var gainsArg = parseResult.GetValue(sharpenGainsOpt);
                if (string.IsNullOrWhiteSpace(gainsArg))
                {
                    sharpenOptions = parseResult.GetValue(sharpenPresetOpt) switch
                    {
                        SharpenPreset.Bandpass => WaveletSharpenOptions.Bandpass,
                        SharpenPreset.Combo => WaveletSharpenOptions.Combo,
                        SharpenPreset.Default => WaveletSharpenOptions.PlanetaryDefault,
                        _ => legacy ? WaveletSharpenOptions.PlanetaryDefault : null,
                    };
                }
                else if (TryParseGains(gainsArg, out var gains))
                {
                    // Match PlanetaryDefault's grain control: soft-threshold the two finest scales so custom
                    // gains do not amplify limb / sensor noise.
                    var denoise = System.Collections.Immutable.ImmutableArray.CreateBuilder<float>(gains.Length);
                    for (var i = 0; i < gains.Length; i++)
                    {
                        denoise.Add(i == 0 ? 0.005f : i == 1 ? 0.0025f : 0f);
                    }

                    sharpenOptions = new WaveletSharpenOptions { Gains = gains, DenoiseThresholds = denoise.MoveToImmutable() };
                }
                else
                {
                    consoleHost.WriteError($"--sharpen-gains must be a comma list of floats (e.g. '2,1.8,1.4'); got '{gainsArg}'.");
                    return 1;
                }
                if (sharpenOptions is not null && parseResult.GetValue(learnedOpt))
                {
                    consoleHost.WriteError("--learned-gains takes the derived sharpening's gains from the model: not with a fixed profile (--sharpen-preset, --sharpen-gains or --legacy).");
                    return 1;
                }
            }

            var wavelengthText = parseResult.GetValue(wavelengthOpt);
            // An unreadable --wavelength stops here, before the stack: it once printed its error and went on at 550 nm.
            if (wavelengthText is not null && PlanetaryMasterScore.Wavelengths(consoleHost, wavelengthText) is null)
            {
                return 1;
            }
            // The telescope the options give, else the one the capture's header names (a TianWen recording's, #1179).
            var telescope = PlanetaryMasterScore.PupilFrom(parseResult, pupil);
            if (telescope is null && HeaderPupil(serPath) is { } fromCapture)
            {
                telescope = fromCapture;
                consoleHost.WriteScrollable(string.Create(CultureInfo.InvariantCulture,
                    $"[planetary] the telescope from the capture's header: a {fromCapture.DiameterM * 1000:0} mm pupil {fromCapture.ObstructionRatio:P0} obstructed"));
            }

            // The instant a de-rotated run is carried to (#1308): a time, or a capture's best frame, graded as the stack grades.
            DateTimeOffset? carriedTo = null;
            if (parseResult.GetValue(epochOpt) is { } epochText)
            {
                if (DateTimeOffset.TryParse(epochText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                {
                    carriedTo = at;
                }
                else if (File.Exists(epochText))
                {
                    using var epochStream = SerFrameStream.Open(epochText);
                    var grader = new FrameGrader(metric == QualityMetric.Laplacian ? new LaplacianEnergyEstimator() : baseline.QualityEstimator);
                    if (await grader.BestFrameTimeAsync(epochStream, ct) is not { } best)
                    {
                        consoleHost.WriteError($"--epoch {epochText}: the capture carries no frame times.");
                        return 1;
                    }
                    carriedTo = best;
                    consoleHost.WriteScrollable(string.Create(CultureInfo.InvariantCulture,
                        $"[planetary] the epoch: {Path.GetFileName(epochText)}'s best frame, {best.UtcDateTime:yyyy-MM-dd HH:mm:ss.fff} UTC"));
                }
                else
                {
                    consoleHost.WriteError($"--epoch {epochText}: a UTC time (2022-09-29T13:05:00Z) or a capture whose best frame's time it is.");
                    return 1;
                }
            }

            if (parseResult.GetValue(meshRegularizationOpt) is { } regularization && regularization <= 0)
            {
                consoleHost.WriteError($"--mesh-regularization {regularization}: above zero (it is what a node no point reaches takes the global shift by)");
                return 1;
            }
            // Every choice the options leave open is the baseline's: the pipeline's defaults, or the legacy recipe.
            var options = baseline with
            {
                KeepFraction = keep,
                PointKeep = pointKeep,
                GradeCache = parseResult.GetValue(gradeCacheOpt),
                QualityEstimator = metric switch
                {
                    QualityMetric.Gradient => new GradientEnergyEstimator(),
                    QualityMetric.Laplacian => new LaplacianEnergyEstimator(),
                    _ => baseline.QualityEstimator,
                },
                AlignTileSize = parseResult.GetValue(tileSizeOpt),
                AlignmentPointSpacing = parseResult.GetValue(apSpacingOpt),
                MaxAlignmentPoints = parseResult.GetValue(maxApOpt),
                PointPlacement = parseResult.GetValue(placementOpt) ?? baseline.PointPlacement,
                AlignmentPatchSize = RoundUpToPowerOfTwo(parseResult.GetValue(patchSizeOpt)),
                MeshNodeSpacing = parseResult.GetValue(meshSpacingOpt),
                MeshInfluence = parseResult.GetValue(meshInfluenceOpt) ?? baseline.MeshInfluence,
                MeshRegularization = parseResult.GetValue(meshRegularizationOpt) ?? baseline.MeshRegularization,
                PointEstimator = parseResult.GetValue(estimatorOpt) is { } estimator ? PlanetaryDewarpSubCommand.ParseEstimator(estimator) : baseline.PointEstimator,
                WhitenedCorrelation = parseResult.GetValue(correlationOpt) is { } correlation ? correlation == Correlation.Whitened : baseline.WhitenedCorrelation,
                Interpolation = parseResult.GetValue(interpolationOpt) ?? baseline.Interpolation,
                ReferenceFrames = parseResult.GetValue(referenceFramesOpt) ?? baseline.ReferenceFrames,
                PerPointQualityWeighting = !parseResult.GetValue(noPerPointOpt),
                PerPointSignalGate = !parseResult.GetValue(noSignalGateOpt),
                Drizzle = drizzleScale > 0f
                    ? new PlanetaryDrizzleOptions(drizzleScale, parseResult.GetValue(drizzlePixfracOpt),
                        AlignmentPointMesh: !parseResult.GetValue(drizzleGlobalOpt))
                    : null,
                // Asked for, every run is de-rotated; otherwise a run of a planet with a rotation model is, once its turn moves the
                // disk's middle a pixel (the stacker measures it), and never under --legacy or --no-derotate.
                Derotation = (derotate || !(legacy || parseResult.GetValue(noDerotateOpt))) && PlanetaryBestStack.DerotationFor(planet, always: derotate) is { } rotation
                    ? rotation with { TurnNorthOver = parseResult.GetValue(turnNorthOverOpt), Epoch = carriedTo, North = parseResult.GetValue(northOpt) }
                    : null,
                // The planet into the master's OBJECT, which a viewer opens linear by.
                Planet = planet,
                AlignChannels = baseline.AlignChannels && !parseResult.GetValue(noChannelAlignOpt),
                // A truth lies on the frames' full grid, so a master scored against it keeps that grid (#1281: cropped, nothing was scored).
                CropToCoverage = baseline.CropToCoverage && !parseResult.GetValue(noCropOpt) && parseResult.GetValue(truthOpt) is null,
                Halves = halves,
                // The raw integrated master stays linear/unsharpened (downstream-friendly); the sharpen
                // pass is applied separately below so we can emit both the raw and sharpened masters.
            };

            if (carriedTo is not null && options.Derotation is null)
            {
                consoleHost.WriteError("--epoch is the instant a de-rotation carries the run to: this run is not de-rotated (--no-derotate, --legacy, or no planet with a rotation model).");
                return 1;
            }

            if (parseResult.GetValue(northOpt) is not null && options.Derotation is null)
            {
                consoleHost.WriteError("--north is the north a de-rotation takes: this run is not de-rotated (--no-derotate, --legacy, or no planet with a rotation model).");
                return 1;
            }
            if (parseResult.GetValue(eachFileOpt))
            {
                if (serPaths.Length < 2)
                {
                    consoleHost.WriteError("--each-file stacks each capture of a session (--session) or of several SER files of one run.");
                    return 1;
                }
                if (options.Derotation is not { } sessionRotation)
                {
                    consoleHost.WriteError("--each-file gives each capture its session's north, for a de-rotation: this run is not de-rotated (--no-derotate, --legacy, or no planet with a rotation model).");
                    return 1;
                }
                // The session's ends by their frames' times (#1292: a capture's span, whatever order its frames come in).
                var byTime = serPaths.Select(path =>
                {
                    using var capture = SerFrameStream.Open(path);
                    return (Path: path, Earliest: capture.CaptureSpan?.Earliest);
                }).OrderBy(c => c.Earliest).Select(c => c.Path).ToArray();
                var sessionNorth = sessionRotation.North;
                if (sessionNorth is null)
                {
                    var read = Stopwatch.StartNew();
                    PlanetaryNorthDecision? decided;
                    using (var ends = PlanetaryFrameSequence.OpenSer([byTime[0], byTime[^1]]))
                    {
                        decided = await LuckyImagingStacker.ReadNorthAsync(ends, options, ct);
                    }
                    if (decided is null)
                    {
                        consoleHost.WriteError($"The session's first and last captures ({Path.GetFileName(byTime[0])}, {Path.GetFileName(byTime[^1])}) turn the planet too little to tell its north, or one holds no frame to stack.");
                        return 1;
                    }
                    // The session's own north; each capture's stack turns it over, once, when --turn-north-over asks (#1409)
                    sessionNorth = decided.NorthAngleDeg;
                    consoleHost.WriteScrollable(string.Create(CultureInfo.InvariantCulture,
                        $"[planetary] the session's north, read once from {Path.GetFileName(byTime[0])} and {Path.GetFileName(byTime[^1])}: {Wrapped(decided.NorthAngleDeg):0.0} deg (RMS apart {decided.AgreementAsFitted:0.00000} with the limb fit's north, {decided.AgreementTurnedOver:0.00000} turned over){(sessionRotation.TurnNorthOver ? $", each capture taking it turned over, {Wrapped(decided.NorthAngleDeg + 180):0.0} deg" : "")} in {read.Elapsed.TotalSeconds:F1}s"));
                }
                var each = options with { Derotation = sessionRotation with { North = sessionNorth } };
                foreach (var capturePath in byTime)
                {
                    var captureDir = Path.Combine(outputDir, Path.GetFileNameWithoutExtension(capturePath));
                    Directory.CreateDirectory(captureDir);
                    if (await StackRunAsync([capturePath], captureDir, each) is var failed and not 0)
                    {
                        return failed;
                    }
                }
                return 0;
            }
            return await StackRunAsync(serPaths, outputDir, options);

            // AUTO (#817, A4 #1391): the run identified, then stacked and sharpened at the measured defaults by the routine the viewer's
            // Auto view runs (PlanetaryAuto), so the two write the same masters.
            async Task<int> AutoAsync()
            {
                if (autoRefuses.FirstOrDefault(option => parseResult.GetResult(option) is { Implicit: false }) is { } refused)
                {
                    consoleHost.WriteError($"--auto stacks at the measured defaults: {refused.Name} is a setting it does not take.");
                    return 1;
                }
                // The step's own refusals (PlanetaryStackOperation.Refusal), asked before any work so a verb and its step refuse alike.
                if (TianWen.Lib.Imaging.Workbench.PlanetarySharpenOperation.StrengthRefusal(parseResult.GetValue(strengthOpt)) is { } strengthRefusal)
                {
                    consoleHost.WriteError($"--strength: {strengthRefusal}.");
                    return 1;
                }
                var chosenSaturation = parseResult.GetValue(colourSaturationOpt);
                if (!(chosenSaturation >= 0 && double.IsFinite(chosenSaturation)))
                {
                    consoleHost.WriteError("--colour-saturation is 0 or more.");
                    return 1;
                }
                if (parseResult.GetValue(noColourBalanceOpt) && parseResult.GetResult(colourSaturationOpt) is { Implicit: false })
                {
                    consoleHost.WriteError("--colour-saturation is the colour balance's: with --no-colour-balance there is nothing it saturates.");
                    return 1;
                }
                if (AutoGiven() is not { } given)
                {
                    return 1;
                }
                var (masterFile, sharpenedFile) = (parseResult.GetValue(masterOpt), parseResult.GetValue(sharpenedOpt));
                if ((masterFile is null) != (sharpenedFile is null))
                {
                    consoleHost.WriteError("--master and --sharpened name AUTO's two files: give both, or neither.");
                    return 1;
                }
                // --no-telescope-memory: neither asked nor told, so the run is the capture's and the options' alone.
                var noTelescopeMemory = parseResult.GetValue(noTelescopeMemoryOpt);
                var identity = await PlanetaryIdentification.IdentifyAsync(serPaths[0], given, noTelescopeMemory ? null : external, ct);
                if (!noTelescopeMemory && given.ApertureMm is { } givenMm && identity.Camera is { } camera)
                {
                    await PlanetaryTelescopeMemory.RememberAsync(external, camera, givenMm, given.Design, ct);
                    consoleHost.WriteScrollable($"[planetary] remembered: {camera} is on a {identity.TelescopeName}");
                }
                consoleHost.WriteScrollable($"[planetary] AUTO: {identity.Describe()}");

                var autoDir = parseResult.GetValue(outputOpt) ?? Path.GetDirectoryName(Path.GetFullPath(serPaths[0])) ?? Directory.GetCurrentDirectory();
                Directory.CreateDirectory(autoDir);
                var label = parseResult.GetValue(labelOpt);
                var prefix = string.IsNullOrWhiteSpace(label) ? "" : label.Trim() + "_";
                var baseName = Path.GetFileNameWithoutExtension(serPaths.Order(StringComparer.OrdinalIgnoreCase).First())
                    + (serPaths.Length > 1 ? $"+{serPaths.Length - 1}" : "");
                var sw = Stopwatch.StartNew();
                var stageTimer = new PlanetaryStageTimer();
                PlanetaryBestStackResult result;
                ImmutableArray<int> autoFileStarts;
                using (IPlanetaryFrameStream stream = serPaths.Length == 1 ? SerFrameStream.Open(serPaths[0]) : PlanetaryFrameSequence.OpenSer(serPaths))
                {
                    consoleHost.WriteScrollable($"[planetary] {baseName}: {stream.FrameCount} frames, {stream.Width}x{stream.Height}, layout {stream.Layout}, at the measured defaults...");
                    autoFileStarts = PlanetaryQualityCurve.FileStartsOf(stream);
                    // What was chosen of the result, each at AUTO's own default when its option was not given.
                    var autoChoices = new PlanetaryAutoChoices
                    {
                        Strength = parseResult.GetValue(strengthOpt),
                        LuminanceOnly = parseResult.GetValue(sharpenLuminanceOpt),
                        ColourSaturation = parseResult.GetValue(noColourBalanceOpt) ? null : parseResult.GetValue(colourSaturationOpt),
                    };
                    result = await PlanetaryAuto.RunAsync(stream, identity, autoChoices, stageTimer, ct);
                }
                stageTimer.Enter(PlanetaryStackStage.Writing);
                try
                {
                    consoleHost.WriteScrollable(
                        $"[planetary] {baseName}: stacked {result.Stack.FramesUsed}/{result.Stack.FramesGraded} frames in {sw.Elapsed.TotalSeconds:F1}s");
                    (string Master, string Sharpened) paths = masterFile is not null && sharpenedFile is not null
                        ? (Image.FitsOutputPath(masterFile), Image.FitsOutputPath(sharpenedFile))
                        : PlanetaryAuto.OutputPaths(autoDir, prefix + baseName);
                    foreach (var autoFile in new[] { paths.Master, paths.Sharpened })
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(autoFile)) ?? autoDir);
                    }
                    PlanetaryAuto.Write(result, paths);
                    consoleHost.WriteScrollable($"[planetary] wrote {Path.GetFileName(paths.Master)} (linear master) and {Path.GetFileName(paths.Sharpened)} ({result.HowSharpened})");
                    if (parseResult.GetValue(reportOpt))
                    {
                        // AUTO stacks at the measured defaults, so its keep is theirs.
                        await WriteReportAsync(result.Stack.Grades, new PlanetaryStackOptions().KeepFraction, autoFileStarts, paths.Master, baseName);
                    }
                    if (result.Stack.Master.ChannelCount == 3)
                    {
                        consoleHost.WriteScrollable($"[planetary] {result.HowBalanced}");
                    }
                    if (!parseResult.GetValue(noPngOpt))
                    {
                        var pngPath = ImageSubCommand.StripExtension(paths.Sharpened) is var stem && stem.EndsWith("_sharpened", StringComparison.Ordinal)
                            ? stem[..^"_sharpened".Length] + ".png"
                            : stem + ".png";
                        await previewRenderer.RenderPlanetaryAsync(result.Sharpened, pngPath, gamma: parseResult.GetValue(pngGammaOpt), ct: ct);
                        consoleHost.WriteScrollable($"[planetary] wrote {Path.GetFileName(pngPath)} (high-key planetary preview)");
                    }
                }
                finally
                {
                    result.Stack.Master.Release();
                    result.Sharpened.Release();
                    result.Layer?.Master.Release();
                }
                // Each stage's wall time, on stderr (#1879): the one place a long run's tail is read.
                foreach (var (stage, elapsed) in stageTimer.Spent)
                {
                    consoleHost.WriteError($"[planetary] stage {PlanetaryStackProgress.Words(stage)}: {elapsed.TotalSeconds:F1}s");
                }
                consoleHost.WriteScrollable($"[planetary] done in {sw.Elapsed.TotalSeconds:F1}s -> {autoDir}");
                return 0;
            }

            PlanetaryIdentityGiven? AutoGiven() => PlanetaryMasterScore.AutoGiven(consoleHost, parseResult, planetOpt, wavelengthOpt, pupil, designOpt);

            // One run stacked and written: the captures given, or one capture of a session (--each-file).
            // The run's frame-quality curve beside its master (#1364), read off the grades the keep was chosen on: nothing graded again.
            async Task WriteReportAsync(ImmutableArray<FrameGrade> grades, double keepFraction, ImmutableArray<int> starts, string masterFits, string name)
            {
                if (grades.IsDefaultOrEmpty)
                {
                    consoleHost.WriteError($"[planetary] {name}: no grades to draw a quality curve from");
                    return;
                }
                var curve = PlanetaryQualityCurve.From(grades, keepFraction, starts);
                var path = ImageSubCommand.StripExtension(masterFits) + "_quality.png";
                await PlanetaryQualityReport.WritePngAsync(curve, $"{name}: frame quality", path, ct);
                var cuts = string.Join(", ", curve.ReferenceCuts.Select(cut => string.Create(CultureInfo.InvariantCulture, $"{cut.Share:0%} {cut.Quality:0}")));
                consoleHost.WriteScrollable(string.Create(CultureInfo.InvariantCulture,
                    $"[planetary] wrote {Path.GetFileName(path)} (frame quality): keep {keepFraction:0.##%} cuts at {curve.KeepQuality:0} of the best frame's 100{(cuts.Length > 0 ? $" (at {cuts})" : "")}; {PlanetaryQualityReport.Caption(curve)}"));
            }

            async Task<int> StackRunAsync(string[] runPaths, string runDir, PlanetaryStackOptions runOptions)
            {
                var label = parseResult.GetValue(labelOpt);
                var prefix = string.IsNullOrWhiteSpace(label) ? "" : label.Trim() + "_";
                // A run is named by its first capture and how many follow it.
                var baseName = Path.GetFileNameWithoutExtension(runPaths.Order(StringComparer.OrdinalIgnoreCase).First())
                    + (runPaths.Length > 1 ? $"+{runPaths.Length - 1}" : "");
                var sw = Stopwatch.StartNew();

                PlanetaryStackResult result;
                ImmutableArray<int> fileStarts;
                using (IPlanetaryFrameStream stream = runPaths.Length == 1 ? SerFrameStream.Open(runPaths[0]) : PlanetaryFrameSequence.OpenSer(runPaths))
                {
                    consoleHost.WriteScrollable(
                        $"[planetary] {baseName}: {stream.FrameCount} frames{(runPaths.Length > 1 ? $" of {runPaths.Length} captures" : "")}, {stream.Width}x{stream.Height}, layout {stream.Layout}");
                    fileStarts = PlanetaryQualityCurve.FileStartsOf(stream);
                    if (parseResult.GetValue(reportOnlyOpt))
                    {
                        // Graded as the stack would grade it, and drawn where its master would go, with nothing stacked (#1364).
                        var grades = await LuckyImagingStacker.GradeAsync(stream, runOptions, ct);
                        consoleHost.WriteScrollable($"[planetary] {baseName}: graded {grades.Length} frames in {sw.Elapsed.TotalSeconds:F1}s, stacking nothing (--report-only)");
                        await WriteReportAsync(grades, runOptions.KeepFraction, fileStarts, PlanetaryBestStack.OutputPaths(runDir, baseName, prefix).Master, baseName);
                        return 0;
                    }
                    var mode = useDrizzle ? $"Bayer drizzle x{drizzleScale:0.0#}"
                        : useGlobal ? "global-translate"
                        : "alignment-point mesh";
                    consoleHost.WriteScrollable(string.Create(CultureInfo.InvariantCulture,
                        $"[planetary] grading + {mode} stack{(legacy ? " (legacy)" : "")}, keeping the best {keep:P0} by {Describe(runOptions.QualityEstimator)}, {(runOptions.WhitenedCorrelation ? "phase" : "plain")} correlation against {(runOptions.ReferenceFrames > 1 ? $"a stack of the best {runOptions.ReferenceFrames}" : "the best frame")}, {runOptions.Interpolation} resampling..."));

                    var stacker = new LuckyImagingStacker();
                    result = useDrizzle ? await stacker.StackDrizzleAsync(stream, runOptions, ct)
                        : useGlobal ? await stacker.StackGlobalAsync(stream, runOptions, ct)
                        : await stacker.StackAsync(stream, runOptions, ct);
                }

                var master = result.Master;
                consoleHost.WriteScrollable(
                    $"[planetary] {baseName}: stacked {result.FramesUsed}/{result.FramesGraded} frames " +
                    $"(reference #{result.ReferenceIndex}{(result.AlignmentPoints > 0 ? $", {FeatureDetector.PointsInWords(result.AlignmentPoints, result.AlignmentPointCandidates)}" : "")}) in {sw.Elapsed.TotalSeconds:F1}s");
                if (result.DrizzleHolesFilled > 0)
                {
                    // A steady capture leaves the most: its drops land on the same cells frame after frame (#1412)
                    consoleHost.WriteScrollable($"[planetary] {baseName}: {result.DrizzleHolesFilled} drizzled colour cells no drop reached, filled from the cells about them");
                }
                if (result.PointKeptEach > 0)
                {
                    consoleHost.WriteScrollable(
                        $"[planetary] each of {result.AlignmentPoints} points kept its best {result.PointKeptEach} of {result.PointKeepCandidates} frames by its patch's gain in band 2; {result.FramesUsed} frames kept by some point were folded");
                }
                if (result.FramesCut > 0)
                {
                    consoleHost.WriteScrollable($"[planetary] left out {result.FramesCut} frames whose planet is cut, by the frame's edge or a straight line inside it, or which hold none (it drifted out of the field)");
                }
                if (result.FramesCutKept > 0)
                {
                    consoleHost.WriteScrollable($"[planetary] kept {result.FramesCutKept} frames whose planet reads as cut or missing: fewer than one frame in twenty is whole, too few to stack without them");
                }
                if (!result.Cropped.IsEmpty)
                {
                    consoleHost.WriteScrollable(string.Create(CultureInfo.InvariantCulture,
                        $"[planetary] cropped to {result.Cropped.Width}x{result.Cropped.Height} at ({result.Cropped.X}, {result.Cropped.Y}): the edges fewer than {PlanetaryStackOptions.CoverageCropFraction:0%} of the frames reached"));
                }
                if (result.FramesDim > 0)
                {
                    consoleHost.WriteScrollable($"[planetary] left out {result.FramesDim} frames whose planet is dim, under {FrameGrader.DimRatio:0.#} of the run's brightness (cloud, a bump or defocus)");
                }
                if (result.FramesSmeared > 0)
                {
                    consoleHost.WriteScrollable($"[planetary] left out {result.FramesSmeared} frames whose planet is smeared, taken as the telescope moved (more than {FrameGrader.SmearRatio} times as elongated as the run's)");
                }
                if (result.NorthUnread && result.TurnPx is { } unreadTurn)
                {
                    consoleHost.WriteScrollable(string.Create(CultureInfo.InvariantCulture,
                        $"[planetary] stacked as taken: the planet's turn moves its disk's middle {unreadTurn:0.00} px over the run, but its first and last quarters could not tell the planet's north, which a de-rotation needs"));
                }
                else if (result.Epoch is null && result.TurnPx is { } turn)
                {
                    consoleHost.WriteScrollable(double.IsNaN(turn)
                        ? "[planetary] stacked as taken: the frames carry no times to de-rotate by"
                        : string.Create(CultureInfo.InvariantCulture, $"[planetary] stacked as taken: the planet's turn moves its disk's middle {turn:0.00} px over the run, under the {PlanetaryBestStack.TurnWorthDerotatingPx:0.#} px a de-rotation is worth"));
                }
                if (result.ChannelAlignment is { } aligned)
                {
                    consoleHost.WriteScrollable($"[planetary] {aligned.Describe()}");
                }
                if (result.Epoch is { } epoch && result.North is { } north)
                {
                    consoleHost.WriteScrollable(north.Given is { } given
                        ? string.Create(CultureInfo.InvariantCulture, $"[planetary] every frame carried to {epoch:yyyy-MM-dd HH:mm:ss.f} UTC, north at {Wrapped(north.NorthAngleDeg):0.0} deg, the limb fit's axis the way round nearer the {Wrapped(given):0.0} deg given")
                        : string.Create(CultureInfo.InvariantCulture, $"[planetary] every frame carried to {epoch:yyyy-MM-dd HH:mm:ss.f} UTC, north at {Wrapped(north.NorthAngleDeg):0.0} deg (the run's quarters {north.AgreementAsFitted:0.00000} apart with the limb fit's north, {north.AgreementTurnedOver:0.00000} turned over)"));
                }

                // A colour master of Jupiter or Saturn is balanced to that planet's own colour (#1212, S6 #1235): the stack as written, and the sharpening once it has
                // read each channel's edge through that channel's own diffraction (the saturation mixes the channels).
                // Through the camera's own matrix, found by the INSTRUME the stack wrote from the SER header (#1279).
                var unbalanced = legacy || parseResult.GetValue(noColourBalanceOpt);
                var camera = unbalanced || colourMatrix == "none" || master.ChannelCount != 3
                    ? null
                    : await PlanetaryColourBalance.CameraColourAsync(master.ImageMeta.Instrument, ct);
                if (!unbalanced && colourMatrix == "camera" && master.ChannelCount == 3 && camera is null)
                {
                    consoleHost.WriteScrollable($"[planetary] {PlanetaryColourBalance.WithoutMatrix(master.ImageMeta.Instrument)}");
                }
                var (balance, howBalanced) = unbalanced
                    ? (null, "colours left as captured")
                    : PlanetaryColourBalance.For(master, planet, result.Epoch, parseResult.GetValue(colourSaturationOpt), camera, whitePoint == "neutral");
                var written = balance?.Apply(master) ?? master;
                var (masterFits, sharpenedFits) = PlanetaryBestStack.OutputPaths(runDir, baseName, prefix);
                written.WriteToFitsFile(masterFits, null, balance?.HeaderCards());
                consoleHost.WriteScrollable($"[planetary] wrote {Path.GetFileName(masterFits)} (linear master, {master.ChannelCount}ch {master.Width}x{master.Height})");
                if (parseResult.GetValue(reportOpt))
                {
                    await WriteReportAsync(result.Grades, runOptions.KeepFraction, fileStarts, masterFits, baseName);
                }
                if (result.Halves is { } halfStacks)
                {
                    // Balanced as the master is, so half their difference is the written master's noise.
                    foreach (var (half, name) in new[] { (halfStacks.A, "A"), (halfStacks.B, "B") })
                    {
                        var halfFits = Path.ChangeExtension(masterFits, null) + $"_half{name}.fits";
                        var balancedHalf = balance?.Apply(half);
                        (balancedHalf ?? half).WriteToFitsFile(halfFits, null, balance?.HeaderCards());
                        balancedHalf?.Release();
                        half.Release();
                        consoleHost.WriteScrollable($"[planetary] wrote {Path.GetFileName(halfFits)} (half {name} of the frames, on the master's grid)");
                    }
                }
                if (master.ChannelCount == 3)
                {
                    consoleHost.WriteScrollable($"[planetary] {howBalanced}");
                }
                var truthPath = parseResult.GetValue(truthOpt);
                if (truthPath is not null)
                {
                    PlanetaryMasterScore.AgainstTruth(consoleHost, master, truthPath, planet ?? CatalogIndex.Jupiter, "the stack");
                }

                // The display image is the sharpened master when sharpening is on, else the raw master; balanced either way when it is.
                var display = written;
                if (sharpen)
                {
                    var (sharpened, how) = Sharpened(master, sharpenOptions, planet, result.Epoch, wavelengthText, PlanetaryCaptureName.WavelengthNm(runPaths[0]), telescope,
                        parseResult.GetValue(fixOpt), parseResult.GetValue(strengthOpt), parseResult.GetValue(sharpenLuminanceOpt), limbReading, parseResult.GetValue(edgeReachOpt),
                        parseResult.GetValue(plateScaleOpt), parseResult.GetValue(learnedOpt) ? PlanetaryGainsModels.EdgeHd11Jupiter : null);
                    display = balance?.Apply(sharpened) ?? sharpened;
                    display.WriteToFitsFile(sharpenedFits, null, balance?.HeaderCards());
                    consoleHost.WriteScrollable($"[planetary] wrote {Path.GetFileName(sharpenedFits)} ({how})");
                    if (truthPath is not null)
                    {
                        PlanetaryMasterScore.AgainstTruth(consoleHost, display, truthPath, planet ?? CatalogIndex.Jupiter, "the sharpened master");
                    }
                }
                // With no truth, the master shown is read truth-free (R3): the limb's undershoot below the sky and its rebound above it,
                // what the enhanced pipeline is judged by on a real capture (#1159).
                if (truthPath is null && planet is { } body && PhysicalEphemeris.SupportsPlanetaryStacking(body) && PlanetaryBestStack.InstantOf(display, result.Epoch) is { } instant)
                {
                    PlanetaryMasterScore.Undershoot(consoleHost, display, body, instant, sharpen ? "the sharpened master" : "the stack");
                }

                if (!parseResult.GetValue(noPngOpt))
                {
                    var pngPath = Path.Combine(runDir, $"{prefix}master_{baseName}.png");
                    try
                    {
                        // Planets are a bright disk on a dark sky: use the high-key PLANETARY stretch
                        // (per-channel black point + common scale + gentle gamma), NOT the deep-sky MTF
                        // auto-stretch, which targets a faint background and blows the disk out to a white blob.
                        await previewRenderer.RenderPlanetaryAsync(
                            display,
                            pngPath,
                            gamma: parseResult.GetValue(pngGammaOpt),
                            ct: ct);
                        consoleHost.WriteScrollable($"[planetary] wrote {Path.GetFileName(pngPath)} (high-key planetary preview)");
                    }
                    catch (Exception ex)
                    {
                        consoleHost.WriteError($"[planetary] PNG render failed: {ex.Message}");
                    }
                }

                consoleHost.WriteScrollable($"[planetary] done in {sw.Elapsed.TotalSeconds:F1}s -> {runDir}");
                return 0;
            }
        });

        return command;
    }

    // A north as printed: an angle in 0 to 360, however many turns its sums took it round (a fit's north turned over twice read 544).
    private static double Wrapped(double degrees) => ((degrees % 360) + 360) % 360;

    private static string Describe(IFrameQualityEstimator estimator) => estimator switch
    {
        GradientEnergyEstimator => "the gradient",
        LaplacianEnergyEstimator => "the Laplacian",
        _ => estimator.GetType().Name,
    };

    // The master sharpened: by a fixed profile when one was asked for (a preset, gains, or --legacy), else as the pipeline sharpens it
    // (PlanetaryBestStack.Sharpen, the one routine the GUI's best stack runs too).
    // The filter word in a mono capture's name stands in for --wavelength, as the viewer's best stack takes it (#1179).
    private (Image Sharpened, string How) Sharpened(Image master, WaveletSharpenOptions? fixedProfile, CatalogIndex? planet, DateTimeOffset? epoch,
        string? wavelengthText, double? nameWavelengthNm, Pupil? telescope, PlanetaryLimbFix? fix, double strength, bool luminanceOnly,
        (PlanetaryChannelLimb ChannelLimb, PlanetaryLimbDarkening LimbDarkening, System.Collections.Immutable.ImmutableArray<double> HeldK) limbReading,
        double? edgeReach, double? plateScaleArcsec, PlanetaryGainsModel? gainsModel)
    {
        if (fixedProfile is { } profile)
        {
            return (WaveletSharpen.Sharpen(master, profile), $"wavelet-sharpened, {profile.ScaleCount} scales");
        }
        System.Collections.Immutable.ImmutableArray<double> wavelengths = [];
        if (wavelengthText is not null)
        {
            wavelengths = [.. PlanetaryMasterScore.Wavelengths(consoleHost, wavelengthText) ?? [550]];
        }
        else if (nameWavelengthNm is { } nm && master.ChannelCount == 1)
        {
            wavelengths = [nm];
        }
        return PlanetaryBestStack.Sharpen(master, planet, epoch, telescope, wavelengths, fix, strength, luminanceOnly,
            channelLimb: limbReading.ChannelLimb, limbDarkening: limbReading.LimbDarkening, heldMinnaertK: limbReading.HeldK, edgeReach: edgeReach,
            plateScaleArcsec: plateScaleArcsec, gainsModel: gainsModel);
    }

    // The pupil a SER capture's header names, or null (a file that is not one, or names none).
    private static Pupil? HeaderPupil(string serPath)
    {
        if (!serPath.EndsWith(".ser", StringComparison.OrdinalIgnoreCase) || !File.Exists(serPath))
        {
            return null;
        }
        using var reader = SharpAstro.Ser.SerReader.Open(serPath);
        return PlanetaryBestStack.PupilOf(reader.Header.Telescope);
    }

    // The AP matcher FFTs each patch, so the patch edge must be a power of two; round up rather than throw.
    private static int RoundUpToPowerOfTwo(int value)
    {
        if (value <= 1)
        {
            return 1;
        }

        var p = 1;
        while (p < value)
        {
            p <<= 1;
        }

        return p;
    }

    private static bool TryParseGains(string arg, out System.Collections.Immutable.ImmutableArray<float> gains)
    {
        var parts = arg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            gains = default;
            return false;
        }

        var builder = System.Collections.Immutable.ImmutableArray.CreateBuilder<float>(parts.Length);
        foreach (var part in parts)
        {
            if (!float.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var g))
            {
                gains = default;
                return false;
            }

            builder.Add(g);
        }

        gains = builder.MoveToImmutable();
        return true;
    }
}

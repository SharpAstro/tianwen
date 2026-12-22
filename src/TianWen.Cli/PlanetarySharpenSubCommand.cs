using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Console.Lib;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Planetary;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using TianWen.Lib.Stat;

namespace TianWen.Cli;

/// <summary>
/// <c>tianwen planetary sharpen &lt;master.fits&gt;</c>: a planetary master sharpened again without stacking it again, as
/// <c>planetary stack</c> sharpens it (<see cref="PlanetarySharpening"/>: gains derived through the limb's edge given the telescope, the
/// limb kept from ringing). With <c>--limb-fix all</c> and a synthetic capture's <c>--truth</c> it is also how the enhanced pipeline's
/// sharpening was chosen (docs/plans/planetary-restoration.md). <c>--auto</c> (AUTO, #817, A4 #1391) reads the planet, the filter and
/// the telescope off the master itself (<see cref="PlanetaryIdentification.IdentifyMasterAsync"/>), as <c>planetary stack --auto</c> wrote them.
/// </summary>
internal sealed class PlanetarySharpenSubCommand(IConsoleHost consoleHost, MasterPreviewRenderer previewRenderer, TianWen.Lib.Devices.IExternal external)
{
    public Command Build()
    {
        var masterArg = new Argument<string>("master") { Description = "A linear planetary master (planetary stack's master_*.fits)." };
        var planetOpt = new Option<string?>("--planet") { Description = "mars, jupiter or saturn; read off the file's name when not given." };
        var utcOpt = new Option<string?>("--utc") { Description = "The instant the master shows the planet at (ISO 8601, UTC); its own DATE-OBS and EXPTIME's middle when not given, else the truth's." };
        var wavelengthOpt = new Option<string?>("--wavelength") { Description = "The filter's effective wavelength, nm, a comma list for a colour master's channels (550 when not given)." };
        var fixOpt = new Option<string>("--limb-fix") { Description = "How the limb is kept from ringing (#1479: was --fix): modeltoframe (the default: outside the limb the planet's model through the pupil to the frame's edge, its faint moons as stacked, #1681), modelfeathered (the model feathered to the stack far out, the default before, #1171), bounded (never brighter than the stack outside the limb but for its moons), floored, limb (the limb as its own channel), feathered, plain, heldoutside, modelfloor, blended, modelglow, modeloutside or glowswapped (#1171's candidates against bounded's trough), all to compare the first five, or outside to compare bounded with #1171's.", DefaultValueFactory = _ => "modeltoframe" };
        var truthOpt = new Option<string?>("--truth") { Description = "A synthetic capture's truth (planetary degrade's .truth.fits): every sharpening scored against it." };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Where the sharpened masters go (master_*_sharpened[_fix].fits); the master's folder when not given." };
        var noWriteOpt = new Option<bool>("--no-write") { Description = "Score only, write nothing." };
        var stackedPreviewOpt = new Option<bool>("--stacked-preview") { Description = "Also write the master as stacked through the same high-key planetary preview as the sharpened one (<name>_stacked.png), so the two are seen through one renderer: planetary stack's own preview is of the sharpened master." };
        var fitOpt = new Option<string>("--gains-fit") { Description = "How the gains are fitted (#1479: was --fit): free, nonnegative (their composite through the kernel held at or above zero), or both to compare them.", DefaultValueFactory = _ => "free" };
        var finestOpt = new Option<string>("--colour-finest") { Description = "A colour master's finest band (#1187): held (as stacked on every colour, the default), derived (its derived gain), heldbutgreen (as stacked on red and blue), bounded (fitted with the others, never above as stacked, free to fall, #1376), or all to compare them.", DefaultValueFactory = _ => "held" };
        var ringEdgeOpt = new Option<bool>("--edge-rings") { Description = "Read Saturn's edge off its rings' outer rim as well as its polar limb (#1256; #1479: was --ring-edge)." };
        var edgeReachOpt = new Option<double?>("--edge-reach") { Description = "Take the kernel as the physical one fitted to the limb's edge from 0.02 cycles a pixel to this, carried by its physics to the cutoff, rather than the edge as read at every frequency." };
        var plateScaleOpt = new Option<double?>("--plate-scale") { Description = "The master's plate scale in seconds of arc a pixel: the limb fit the gains are read through holds the planet's equatorial radius at the ephemeris's semi-diameter over it, rather than fitting it (#1498)." };
        var slidersOpt = new Option<bool>("--sliders") { Description = "Also sharpen as a live view's wavelet sliders do once a derivation seeds them (the same gains over the whole master, no denoise, held at its darkest level), then drawn outside the limb by the limb the derivation keeps (#1201), and score both: whether the live view reaches the derived sharpening. Says how far the live drawing lies from this sharpening outside the limb, and what the drawing costs beside the sliders' wavelet pass." };
        var finishOpt = new Option<string>("--finish") { Description = "A finishing step after the derived sharpening (#1279): none (the default), cutoff (a low-pass at the pupil's diffraction cutoff), adaptive (the change from the stack weighted by the stack's local contrast, at matched noise), kolivas (Kolivas's own damped Richardson-Lucy step, a reference), wiener (Kolivas's FFT denoise: a smooth low-pass fitted to the sharpened window's Wiener target), deconvolve (Richardson-Lucy with the pupil's own diffraction, the telescope undone after the gains, --deconvolve-iterations steps), joined by + (adaptive+cutoff); a comma list sharpens with each, each written and scored.", DefaultValueFactory = _ => "none" };
        var kolivasAmountOpt = new Option<string>("--kolivas-amount") { Description = "The amount --finish kolivas takes, as his tool's slider (15.6, his PlanetRecon's judging recipe); a comma list finishes with each, each written and scored.", DefaultValueFactory = _ => "15.6" };
        var deconvolveIterationsOpt = new Option<string>("--deconvolve-iterations") { Description = "The Richardson-Lucy steps --finish deconvolve takes; a comma list finishes with each, each written and scored.", DefaultValueFactory = _ => "20" };
        var colourOpt = new Option<string>("--colour") { Description = "How a colour master's detail is sharpened (#1295): perchannel (the default: each channel through its own diffraction), luminance (the mean of the planes sharpened once, every plane given the stack's own colour), or both to compare them.", DefaultValueFactory = _ => "perchannel" };
        var strengthOpt = new Option<string>("--strength") { Description = "How far past the truth bands 2 and 3 are taken (#1251): 1, the default, is the derived sharpening; a comma list sharpens at each (e.g. '1,1.5,2'), each written and scored.", DefaultValueFactory = _ => "1" };
        var targetOpt = new Option<string>("--target") { Description = "What the gains, derived or given or learned, restore toward (#1366): auto (the default, #1632: the aperture where every channel's pupil cutoff lies below 0.5 cycles a pixel, the master resolving the telescope, else the telescope), telescope (the planet through the pupil's diffraction), aperture (the telescope's diffraction undone too, up to its cutoff), or both (telescope and aperture) to compare them.", DefaultValueFactory = _ => "auto" };
        var taperOpt = new Option<string>("--aperture-taper") { Description = "The aperture target's fall to nothing at the cutoff (#1661, L-TAPER): hann (the default: a raised cosine from nothing, an edge response 0.6 % past a step), tukey (#1366's: one to half the cutoff, 7.9 %, which rebounded past Saturn's limb) or clear (the clear aperture's own transfer, an Airy pattern: no overshoot, its wing kept). Shapes the truth --score-against aperture reads alike.", DefaultValueFactory = _ => "hann" };
        var scoreTaperOpt = new Option<string?>("--score-taper") { Description = "With --score-against aperture, the taper the truth is carried to when it is not the target's own (--aperture-taper): hann, tukey or clear. L-TAPER scored every taper against Tukey's truth too (#1661)." };
        var scoreAgainstOpt = new Option<string>("--score-against") { Description = "With --truth, what every sharpening is scored against (#1366): telescope (the default: the truth as rendered, through the pupil) or aperture (the truth carried to the aperture target, the pupil's diffraction divided out and the taper put in).", DefaultValueFactory = _ => "telescope" };
        var gainsOpt = new Option<string?>("--gains") { Description = "Apply these a trous gains instead of deriving them, finest first, comma separated, one set per channel separated by ';' (the last repeated): a twin's own best gains, say, applied through the same limb window (#817). Layers past a set are held at 1." };
        var learnedOpt = new Option<bool>("--learned-gains") { Description = "Take each channel's a trous gains from the learned model (#1552, PlanetaryGainsModels) where the master lies inside what it was fitted on (its sampling, and its limb's edge inside its twins'); elsewhere the derived gains stand. Each channel says which, and why." };
        var shrinkOpt = new Option<bool>("--shrink") { Description = "Shrink each a trous band against the master's own noise, read off its two halves (--halves), before the gains are derived (BayesShrink, #1313)." };
        var kernelOpt = new Option<string>("--kernel") { Description = "The stack's kernel the gains are derived through: edge (the default, read off the limb's edge) or truth (with --truth: the stack measured against the twin's truth, a diagnostic of whether a gain set misses by the kernel or by the fit, #1376).", DefaultValueFactory = _ => "edge" };
        var colourTargetOpt = new Option<string>("--colour-target") { Description = "A colour master's Wiener target (#1376): full (the default) or cut (for a master stacked from split-CFA planes, the stack's way: tapered from 0.125 cycles a pixel to nothing at those planes' Nyquist, 0.25, by #1366's taper, so nothing is restored where a demosaiced plane carries nothing; not for a Bayer drizzle, whose Nyquist is its own), or both to compare them.", DefaultValueFactory = _ => "full" };
        var wienerFloorOpt = new Option<string>("--wiener-floor") { Description = "How the derived Wiener filter meets a kernel's transfer near nothing (#1406): step (the default: nothing restored under 0.02), tikhonov (H / (H^2 + 0.02^2) in place of 1 / H, so nothing steps), or both to compare them.", DefaultValueFactory = _ => "step" };
        var limbFloorOpt = new Option<string>("--limb-floor") { Description = "What a pixel inside the planet's outline is floored at (#1479: was --under-sky and --limb-band): model (the default: a pixel the sharpening drives to the sky or below takes the planet's model through the pupil, as drawn just past the outline, #1471), sky (the sharpening floored at the sky, as before #1471), band (model, and the globe's last band inside its outline floored at the model too, #1329), or all to compare them.", DefaultValueFactory = _ => "model" };
        var channelLimbOpt = new Option<string>("--fit-channels") { Description = "What a colour master's channels are each read against (#1498; #1479: was --channel-limb): shared (the default: one limb fit of the channels' mean) or per-channel (each channel's own fit, so a colour balance cannot move another channel's reference).", DefaultValueFactory = _ => "shared" };
        var limbKOpt = new Option<string>("--fit-k") { Description = "Minnaert's k in the limb fit the gains are read through (#1221; #1479: was --limb-k): fitted (the default), opal (held at OPAL's for the channels' wavelengths, Jupiter only), both to compare them, or the k to hold for each channel (#1498: 0.85,0.82,0.84, the last repeated; a shared fit holds their mean).", DefaultValueFactory = _ => "fitted" };
        var noiseOpt = new Option<string>("--noise") { Description = "The noise the derived gains' Wiener target is read against (#1373): white (the default: one level, read past 0.4 cycles a pixel), halves (ring by ring off the master's two halves, --halves, whose difference is the stack's own noise, coloured as a demosaic colours it), or both to compare them.", DefaultValueFactory = _ => "white" };
        var halvesOpt = new Option<string[]>("--halves")
        {
            Description = "The master's two halves (planetary stack --halves: master_*_halfA.fits and _halfB.fits), which --shrink and --noise halves read its noise off.",
            Arity = new ArgumentArity(2, 2),
            AllowMultipleArgumentsPerToken = true,
        };
        var pupil = PlanetaryMasterScore.PupilOptions();
        var autoOpt = new Option<bool>("--auto")
        {
            Description = "AUTO (#817): the planet, the filter and the telescope read off the master itself (OBJECT, FILTER, TELESCOP and APTDIA, which planetary stack --auto writes), then its file and folder names, the telescope else the one last given for its camera; sharpened as the pipeline sharpens, nothing asked. --planet, one --wavelength, --aperture-mm with --design, or --telescope give what it would read; every other setting is refused, except that with --sharpened one --strength and --colour perchannel or luminance go with it.",
        };
        var designOpt = PlanetaryMasterScore.DesignOption();
        // What lets a project's planetary sharpen step (PlanetarySharpenOperation) be done from a terminal: its one file
        // named, and nothing taken from this computer's memory.
        var sharpenedOpt = new Option<string?>("--sharpened")
        {
            Description = "With --auto: the one file the sharpened master is written to, by the routine a project's sharpen step runs (the master identified, then sharpened as planetary stack --auto sharpens the master it has just stacked). Nothing is scored and no preview is drawn: -o, --no-write, --stacked-preview, --truth, --utc and the score options do not go with it. Two choices do: one --strength, and --colour perchannel or luminance.",
        };
        var noTelescopeMemoryOpt = new Option<bool>("--no-telescope-memory")
        {
            Description = "With --auto: do not take the telescope this camera was last said to be on, and do not remember one. The run then follows from the master and the options alone, as a project's step does.",
        };

        var command = new Command("sharpen", "Sharpen a planetary master again, by gains derived through the limb's edge (R8), the limb kept from ringing.")
        {
            Arguments = { masterArg },
            Options = { planetOpt, utcOpt, wavelengthOpt, fixOpt, fitOpt, finestOpt, colourOpt, strengthOpt, edgeReachOpt, plateScaleOpt, ringEdgeOpt, slidersOpt, truthOpt, outputOpt, noWriteOpt, stackedPreviewOpt, pupil.ApertureMm, pupil.Obstruction, pupil.Telescope, finishOpt, kolivasAmountOpt, deconvolveIterationsOpt, targetOpt, taperOpt, scoreTaperOpt, scoreAgainstOpt, gainsOpt, learnedOpt, shrinkOpt, noiseOpt, kernelOpt, colourTargetOpt, wienerFloorOpt, limbFloorOpt, limbKOpt, channelLimbOpt, halvesOpt, autoOpt, designOpt, sharpenedOpt, noTelescopeMemoryOpt },
        };

        // What --auto refuses: every setting the pipeline's sharpening otherwise takes (A2, #1389, found none worth tuning per capture).
        Option[] autoRefuses =
        [
            fixOpt, fitOpt, finestOpt, colourOpt, strengthOpt, edgeReachOpt, plateScaleOpt, ringEdgeOpt, slidersOpt, finishOpt, kolivasAmountOpt, deconvolveIterationsOpt, targetOpt, taperOpt, gainsOpt,
            learnedOpt, shrinkOpt, noiseOpt, kernelOpt, colourTargetOpt, wienerFloorOpt, limbFloorOpt, limbKOpt, channelLimbOpt, halvesOpt, pupil.Obstruction,
        ];
        // What --sharpened does not go with: it writes one file, and reads nothing else off the result.
        Option[] sharpenedRefuses = [outputOpt, noWriteOpt, stackedPreviewOpt, truthOpt, utcOpt, scoreTaperOpt, scoreAgainstOpt];

        command.SetAction(async (parseResult, ct) =>
        {
            var inv = CultureInfo.InvariantCulture;
            var path = parseResult.GetValue(masterArg) ?? "";
            if (!Image.TryReadFitsFile(path, out var master))
            {
                consoleHost.WriteError($"{path}: not a readable FITS image");
                return 1;
            }
            PlanetaryStackHalves? halves = null;
            try
            {
                var shrink = parseResult.GetValue(shrinkOpt);
                var noiseName = (parseResult.GetValue(noiseOpt) ?? "white").ToLowerInvariant();
                bool[] halvesNoises = noiseName switch
                {
                    "white" => [false],
                    "halves" => [true],
                    "both" => [false, true],
                    _ => [],
                };
                var colourTargetName = (parseResult.GetValue(colourTargetOpt) ?? "full").ToLowerInvariant();
                bool[] colourTargetCuts = colourTargetName switch
                {
                    "full" => [false],
                    "cut" => [true],
                    "both" => [false, true],
                    _ => [],
                };
                var wienerFloorName = (parseResult.GetValue(wienerFloorOpt) ?? "step").ToLowerInvariant();
                PlanetaryWienerFloor[] wienerFloors = wienerFloorName switch
                {
                    "step" => [PlanetaryWienerFloor.Step],
                    "tikhonov" => [PlanetaryWienerFloor.Tikhonov],
                    "both" => [PlanetaryWienerFloor.Step, PlanetaryWienerFloor.Tikhonov],
                    _ => [],
                };
                if (wienerFloors.Length == 0)
                {
                    consoleHost.WriteError($"--wiener-floor {wienerFloorName}: step, tikhonov or both");
                    return 1;
                }
                // One floor names both (#1479): below the sky inside the outline (#1471), and the globe's last band (#1329).
                var limbFloorName = (parseResult.GetValue(limbFloorOpt) ?? "model").ToLowerInvariant();
                (PlanetaryLimbBand Band, PlanetaryUnderSky UnderSky)[] limbFloors = limbFloorName switch
                {
                    "model" => [(PlanetaryLimbBand.Sky, PlanetaryUnderSky.Model)],
                    "sky" => [(PlanetaryLimbBand.Sky, PlanetaryUnderSky.Sky)],
                    "band" => [(PlanetaryLimbBand.Model, PlanetaryUnderSky.Model)],
                    "all" => [(PlanetaryLimbBand.Sky, PlanetaryUnderSky.Model), (PlanetaryLimbBand.Sky, PlanetaryUnderSky.Sky), (PlanetaryLimbBand.Model, PlanetaryUnderSky.Model)],
                    _ => [],
                };
                if (limbFloors.Length == 0)
                {
                    consoleHost.WriteError($"--limb-floor {limbFloorName}: model, sky, band or all");
                    return 1;
                }
                var limbKName = (parseResult.GetValue(limbKOpt) ?? "fitted").ToLowerInvariant();
                // Both compares the fitted k with OPAL's; anything else is one reading, read as planetary stack reads it (#1498).
                if (PlanetaryMasterScore.LimbReading(consoleHost, parseResult.GetValue(channelLimbOpt), limbKName == "both" ? "fitted" : limbKName) is not
                    var (limbPerChannel, oneLimbK, heldK))
                {
                    return 1;
                }
                if (parseResult.GetValue(plateScaleOpt) is <= 0 and var badScale)
                {
                    consoleHost.WriteError(string.Create(inv, $"--plate-scale {badScale}: seconds of arc a pixel, above 0"));
                    return 1;
                }
                PlanetaryLimbDarkening[] limbKs = limbKName == "both" ? [PlanetaryLimbDarkening.Fitted, PlanetaryLimbDarkening.Opal] : [oneLimbK];
                if (colourTargetCuts.Length == 0)
                {
                    consoleHost.WriteError($"--colour-target {colourTargetName}: full, cut or both");
                    return 1;
                }
                if (halvesNoises.Length == 0)
                {
                    consoleHost.WriteError($"--noise {noiseName}: white, halves or both");
                    return 1;
                }
                if (shrink || halvesNoises.Contains(true))
                {
                    if (parseResult.GetValue(halvesOpt) is not [var halfAPath, var halfBPath])
                    {
                        consoleHost.WriteError("--shrink and --noise halves read the master's noise off its two halves: give --halves A B");
                        return 1;
                    }
                    if (!Image.TryReadFitsFile(halfAPath, out var halfA))
                    {
                        consoleHost.WriteError($"{halfAPath}: not a readable FITS image");
                        return 1;
                    }
                    if (!Image.TryReadFitsFile(halfBPath, out var halfB))
                    {
                        halfA.Release();
                        consoleHost.WriteError($"{halfBPath}: not a readable FITS image");
                        return 1;
                    }
                    halves = new PlanetaryStackHalves(halfA, halfB);
                }
                // AUTO reads what the master is off the master itself; otherwise the options and the file's name say.
                PlanetaryIdentity? identity = null;
                if (parseResult.GetValue(autoOpt))
                {
                    // With --sharpened, AUTO's two choices about sharpening go with it (PlanetaryAutoChoices, #2468): one strength,
                    // and a colour master's luminance alone. The research path further down takes neither under --auto.
                    var stepFile = parseResult.GetValue(sharpenedOpt);
                    if (autoRefuses.FirstOrDefault(option => parseResult.GetResult(option) is { Implicit: false }
                            && !(stepFile is not null && (ReferenceEquals(option, strengthOpt) || ReferenceEquals(option, colourOpt)))) is { } refused)
                    {
                        consoleHost.WriteError($"--auto sharpens as the pipeline does: {refused.Name} is a setting it does not take.");
                        return 1;
                    }
                    if (PlanetaryMasterScore.AutoGiven(consoleHost, parseResult, planetOpt, wavelengthOpt, pupil, designOpt) is not { } given)
                    {
                        return 1;
                    }
                    // --no-telescope-memory: neither asked nor told, so the run is the master's and the options' alone.
                    var remembered = parseResult.GetValue(noTelescopeMemoryOpt) ? null : external;
                    if (stepFile is { } sharpenedAsked)
                    {
                        var sharpenedFile = Image.FitsOutputPath(sharpenedAsked);
                        // The file a project's sharpen step writes, by its routine (PlanetarySharpenOperation.SharpenToAsync):
                        // identified, sharpened as AUTO sharpens the master it has just stacked, written. The readings
                        // further down are this verb's own research, and are not part of a step.
                        if (sharpenedRefuses.FirstOrDefault(option => parseResult.GetResult(option) is { Implicit: false }) is { } notWith)
                        {
                            consoleHost.WriteError($"--sharpened writes the one file a project's step writes: {notWith.Name} does not go with it.");
                            return 1;
                        }
                        if (!double.TryParse(parseResult.GetValue(strengthOpt), NumberStyles.Float, inv, out var stepStrength)
                            || PlanetarySharpenOperation.StrengthRefusal(stepStrength) is not null)
                        {
                            consoleHost.WriteError("--strength with --sharpened is one number above 0.");
                            return 1;
                        }
                        var stepColour = (parseResult.GetValue(colourOpt) ?? "perchannel").ToLowerInvariant();
                        if (stepColour is not ("perchannel" or "luminance"))
                        {
                            consoleHost.WriteError($"--colour {stepColour} with --sharpened: perchannel or luminance.");
                            return 1;
                        }
                        if (Path.GetDirectoryName(Path.GetFullPath(sharpenedFile)) is { Length: > 0 } sharpenedFolder)
                        {
                            Directory.CreateDirectory(sharpenedFolder);
                        }
                        await PlanetarySharpenOperation.SharpenToAsync(master, path, given,
                            new PlanetaryAutoChoices { Strength = stepStrength, LuminanceOnly = stepColour == "luminance" }, remembered, sharpenedFile,
                            autoLine => consoleHost.WriteScrollable($"[planetary] {autoLine}"), ct);
                        return 0;
                    }
                    identity = await PlanetaryIdentification.IdentifyMasterAsync(master, path, given, remembered, ct);
                    consoleHost.WriteScrollable($"[planetary] AUTO: {identity.Describe()}");
                }
                else if (parseResult.GetValue(sharpenedOpt) is not null || parseResult.GetValue(noTelescopeMemoryOpt))
                {
                    consoleHost.WriteError("--sharpened and --no-telescope-memory go with --auto.");
                    return 1;
                }
                else if (parseResult.GetValue(designOpt) is not null)
                {
                    consoleHost.WriteError("--design gives --auto the telescope's design; without --auto, give --obstruction.");
                    return 1;
                }
                var planetName = parseResult.GetValue(planetOpt)?.ToLowerInvariant();
                var planet = identity is not null ? identity.Planet : PlanetaryGeometrySubCommands.ParsePlanet(planetName, path);
                if (planet is not { } body)
                {
                    consoleHost.WriteError($"{path}: name the planet (--planet jupiter or saturn)");
                    return 1;
                }
                var truthPath = parseResult.GetValue(truthOpt);
                var when = PlanetaryGeometrySubCommands.ParseUtc(parseResult.GetValue(utcOpt))
                    ?? PlanetaryBestStack.InstantOf(master, epoch: null)
                    ?? (truthPath is not null ? PlanetaryMeasureSubCommand.ReadTruth(colourTruth(truthPath, master), consoleHost)?.Time : null);
                if (when is not { } instant)
                {
                    consoleHost.WriteError($"{path}: no time in its header; give --utc");
                    return 1;
                }
                // AUTO's wavelengths are the pipeline's: a mono master's filter, else 550 mono and 610, 530, 460 in colour (PlanetaryBestStack).
                double[]? wavelengths = identity is null
                    ? PlanetaryMasterScore.Wavelengths(consoleHost, parseResult.GetValue(wavelengthOpt))
                    : !identity.WavelengthsNm.IsEmpty ? [.. identity.WavelengthsNm] : master.ChannelCount == 3 ? [610, 530, 460] : [550];
                if (wavelengths is null)
                {
                    return 1;
                }
                var fixName = (parseResult.GetValue(fixOpt) ?? "modeltoframe").ToLowerInvariant();
                PlanetaryLimbFix[] fixes = fixName switch
                {
                    "all" => [PlanetaryLimbFix.Plain, PlanetaryLimbFix.Floored, PlanetaryLimbFix.LimbChannel, PlanetaryLimbFix.Feathered, PlanetaryLimbFix.Bounded],
                    "plain" => [PlanetaryLimbFix.Plain],
                    "floored" => [PlanetaryLimbFix.Floored],
                    "bounded" => [PlanetaryLimbFix.Bounded],
                    "feathered" => [PlanetaryLimbFix.Feathered],
                    "limb" => [PlanetaryLimbFix.LimbChannel],
                    "heldoutside" => [PlanetaryLimbFix.HeldOutside],
                    "modelfloor" => [PlanetaryLimbFix.ModelFloor],
                    "blended" => [PlanetaryLimbFix.Blended],
                    "modelglow" => [PlanetaryLimbFix.ModelGlow],
                    "modeloutside" => [PlanetaryLimbFix.ModelOutside],
                    "glowswapped" => [PlanetaryLimbFix.GlowSwapped],
                    "modelfeathered" => [PlanetaryLimbFix.ModelFeathered],
                    "modeltoframe" => [PlanetaryLimbFix.ModelToFrame],
                    // #1171's candidates against the trough bounded leaves at the limb.
                    "outside" => [PlanetaryLimbFix.Bounded, PlanetaryLimbFix.HeldOutside, PlanetaryLimbFix.ModelFloor, PlanetaryLimbFix.Blended, PlanetaryLimbFix.ModelGlow, PlanetaryLimbFix.ModelOutside, PlanetaryLimbFix.GlowSwapped, PlanetaryLimbFix.ModelFeathered],
                    _ => [],
                };
                if (fixes.Length == 0)
                {
                    consoleHost.WriteError($"--limb-fix {fixName}: modeltoframe, modelfeathered, floored, bounded, limb, feathered, plain or all");
                    return 1;
                }
                var options = new PlanetarySharpenOptions(body, instant, identity is not null ? identity.Telescope : PlanetaryMasterScore.PupilFrom(parseResult, pupil))
                {
                    WavelengthsNm = [.. wavelengths],
                    ChannelLimb = limbPerChannel,
                    HeldMinnaertK = heldK,
                };
                consoleHost.WriteScrollable(string.Create(inv,
                    $"{Path.GetFileName(path)}: {master.ChannelCount}ch {master.Width}x{master.Height}, {body} at {instant:yyyy-MM-dd HH:mm:ss} UTC, {(options.Pupil is { } p ? $"a {p.DiameterM * 1000:0} mm pupil {p.ObstructionRatio:P0} obstructed" : "no telescope (the preset, the limb kept as stacked)")}"));
                var targetName = (parseResult.GetValue(targetOpt) ?? "auto").ToLowerInvariant();
                PlanetarySharpenTarget[] targets = targetName switch
                {
                    "auto" => [PlanetarySharpenTarget.Auto],
                    "both" => [PlanetarySharpenTarget.Telescope, PlanetarySharpenTarget.Aperture],
                    "telescope" => [PlanetarySharpenTarget.Telescope],
                    "aperture" => [PlanetarySharpenTarget.Aperture],
                    _ => [],
                };
                if (targets.Length == 0)
                {
                    consoleHost.WriteError($"--target {targetName}: auto, telescope, aperture or both");
                    return 1;
                }
                var scoreAgainst = (parseResult.GetValue(scoreAgainstOpt) ?? "telescope").ToLowerInvariant();
                if (scoreAgainst is not ("telescope" or "aperture"))
                {
                    consoleHost.WriteError($"--score-against {scoreAgainst}: telescope or aperture");
                    return 1;
                }
                if (scoreAgainst == "aperture" && options.Pupil is null)
                {
                    consoleHost.WriteError("--score-against aperture needs the telescope (--telescope or --aperture-mm)");
                    return 1;
                }
                var taperName = parseResult.GetValue(taperOpt) ?? "hann";
                if (Taper(taperName) is not { } apertureTaper)
                {
                    consoleHost.WriteError($"--aperture-taper {taperName}: hann, tukey or clear");
                    return 1;
                }
                options = options with { ApertureTaper = apertureTaper };
                var scoreTaperName = parseResult.GetValue(scoreTaperOpt);
                if ((scoreTaperName is null ? apertureTaper : Taper(scoreTaperName)) is not { } scoredTaper)
                {
                    consoleHost.WriteError($"--score-taper {scoreTaperName}: hann, tukey or clear");
                    return 1;
                }
                // The truth every score reads: as rendered, or carried to the aperture target (#1366), in the taper asked.
                var scoredAperture = scoreAgainst == "aperture" ? options.Pupil : null;
                if (parseResult.GetValue(gainsOpt) is { } gainsText)
                {
                    var sets = ImmutableArray.CreateBuilder<ImmutableArray<double>>();
                    foreach (var set in gainsText.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var gainSet = ImmutableArray.CreateBuilder<double>();
                        foreach (var word in set.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            if (!double.TryParse(word, NumberStyles.Float, inv, out var gain))
                            {
                                consoleHost.WriteError($"--gains {word}: a number");
                                return 1;
                            }
                            gainSet.Add(gain);
                        }
                        sets.Add(gainSet.ToImmutable());
                    }
                    if (options.Pupil is null || sets.Count == 0)
                    {
                        consoleHost.WriteError("--gains needs the telescope (--telescope or --aperture-mm) and at least one gain");
                        return 1;
                    }
                    options = options with { FixedGains = sets.ToImmutable() };
                }
                if (parseResult.GetValue(learnedOpt))
                {
                    if (options.Pupil is null || !options.FixedGains.IsDefaultOrEmpty)
                    {
                        consoleHost.WriteError("--learned-gains needs the telescope (--telescope or --aperture-mm), and takes the place of --gains");
                        return 1;
                    }
                    options = options with { GainsModel = PlanetaryGainsModels.EdgeHd11Jupiter };
                }
                // The master's own disk, fitted once for its undershoot and its lattice below (each fitted it alone, #1577).
                var masterDisk = truthPath is null || master.ChannelCount == 3 ? PlanetaryMasterScore.Disk(master, body, instant) : null;
                if (truthPath is not null)
                {
                    PlanetaryMasterScore.AgainstTruth(consoleHost, master, truthPath, body, "the master as stacked", aperture: scoredAperture, taper: scoredTaper);
                    PlanetaryMasterScore.TruthGains(consoleHost, master, truthPath, body, scoredAperture, scoredTaper);
                }
                else
                {
                    PlanetaryMasterScore.Undershoot(consoleHost, master, masterDisk, "the master as stacked");
                }
                var kernelName = (parseResult.GetValue(kernelOpt) ?? "edge").ToLowerInvariant();
                if (kernelName is not ("edge" or "truth"))
                {
                    consoleHost.WriteError($"--kernel {kernelName}: edge or truth");
                    return 1;
                }
                if (kernelName == "truth")
                {
                    if (truthPath is null || PlanetaryMasterScore.TrueKernels(consoleHost, master, truthPath, body) is not { } trueKernels)
                    {
                        consoleHost.WriteError("--kernel truth measures the stack against its twin's truth: give --truth");
                        return 1;
                    }
                    options = options with { GivenKernels = trueKernels };
                    consoleHost.WriteScrollable(string.Create(inv,
                        $"[planetary] the true kernel, each channel, at 0.05, 0.1, 0.2, 0.3 and 0.4 cycles a pixel: {string.Join("; ", trueKernels.Select(k => string.Join(", ", new[] { 0.05, 0.1, 0.2, 0.3, 0.4 }.Select(f => k.At(f).ToString("0.000", inv)))))}"));
                }
                // A colour master's 2-pixel lattice, the stack's and each sharpening's on the stack's own disk (#1376).
                var latticeDisk = master.ChannelCount == 3 ? masterDisk : null;
                if (latticeDisk is { } stackDisk)
                {
                    PlanetaryMasterScore.Lattice(consoleHost, master, stackDisk, "the master as stacked");
                }

                var fitName = (parseResult.GetValue(fitOpt) ?? "free").ToLowerInvariant();
                bool[] fits = fitName switch
                {
                    "both" => [false, true],
                    "free" => [false],
                    "nonnegative" => [true],
                    _ => [],
                };
                if (fits.Length == 0)
                {
                    consoleHost.WriteError($"--gains-fit {fitName}: free, nonnegative or both");
                    return 1;
                }
                var finestName = (parseResult.GetValue(finestOpt) ?? "held").ToLowerInvariant();
                PlanetaryColourFinestBand[] finests = finestName switch
                {
                    "all" => [PlanetaryColourFinestBand.Derived, PlanetaryColourFinestBand.Held, PlanetaryColourFinestBand.HeldButGreen, PlanetaryColourFinestBand.Bounded],
                    "derived" => [PlanetaryColourFinestBand.Derived],
                    "held" => [PlanetaryColourFinestBand.Held],
                    "heldbutgreen" => [PlanetaryColourFinestBand.HeldButGreen],
                    "bounded" => [PlanetaryColourFinestBand.Bounded],
                    _ => [],
                };
                if (finests.Length == 0)
                {
                    consoleHost.WriteError($"--colour-finest {finestName}: derived, held, heldbutgreen, bounded or all");
                    return 1;
                }
                var colourName = (parseResult.GetValue(colourOpt) ?? "perchannel").ToLowerInvariant();
                bool[] luminances = colourName switch
                {
                    "both" => [false, true],
                    "perchannel" => [false],
                    "luminance" => [true],
                    _ => [],
                };
                if (luminances.Length == 0)
                {
                    consoleHost.WriteError($"--colour {colourName}: perchannel, luminance or both");
                    return 1;
                }
                var strengths = new List<double>();
                foreach (var word in (parseResult.GetValue(strengthOpt) ?? "1").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!double.TryParse(word, NumberStyles.Float, inv, out var strength) || strength <= 0)
                    {
                        consoleHost.WriteError($"--strength {word}: a positive number, or a comma list of them");
                        return 1;
                    }
                    strengths.Add(strength);
                }
                var kolivasAmounts = new List<double>();
                foreach (var word in (parseResult.GetValue(kolivasAmountOpt) ?? "15.6").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!double.TryParse(word, NumberStyles.Float, inv, out var amount) || amount < 0)
                    {
                        consoleHost.WriteError($"--kolivas-amount {word}: zero or more, or a comma list of them");
                        return 1;
                    }
                    kolivasAmounts.Add(amount);
                }
                var deconvolveSteps = new List<int>();
                foreach (var word in (parseResult.GetValue(deconvolveIterationsOpt) ?? "20").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!int.TryParse(word, NumberStyles.Integer, inv, out var steps) || steps < 0)
                    {
                        consoleHost.WriteError($"--deconvolve-iterations {word}: zero or more, or a comma list of them");
                        return 1;
                    }
                    deconvolveSteps.Add(steps);
                }
                if (kolivasAmounts.Count == 0 || deconvolveSteps.Count == 0)
                {
                    consoleHost.WriteError("--kolivas-amount and --deconvolve-iterations each need a value");
                    return 1;
                }
                // Each finish once per Kolivas amount it takes and per deconvolution's step count, its word naming which where several were asked.
                var finishes = new List<(PlanetaryFinish Finish, string Word, double KolivasAmount, int DeconvolveIterations)>();
                foreach (var word in (parseResult.GetValue(finishOpt) ?? "none").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var finish = PlanetaryFinish.None;
                    foreach (var part in word.ToLowerInvariant().Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        PlanetaryFinish? step = part switch
                        {
                            "none" => PlanetaryFinish.None,
                            "cutoff" => PlanetaryFinish.Cutoff,
                            "adaptive" => PlanetaryFinish.Adaptive,
                            "kolivas" => PlanetaryFinish.Kolivas,
                            "wiener" => PlanetaryFinish.Wiener,
                            "deconvolve" => PlanetaryFinish.Deconvolve,
                            _ => null,
                        };
                        if (step is not { } known)
                        {
                            consoleHost.WriteError($"--finish {word}: none, cutoff, adaptive, kolivas, wiener or deconvolve, joined by + and listed by commas");
                            return 1;
                        }
                        finish |= known;
                    }
                    var amounts = finish.HasFlag(PlanetaryFinish.Kolivas) ? kolivasAmounts : [kolivasAmounts[0]];
                    var stepCounts = finish.HasFlag(PlanetaryFinish.Deconvolve) ? deconvolveSteps : [deconvolveSteps[0]];
                    foreach (var amount in amounts)
                    {
                        foreach (var steps in stepCounts)
                        {
                            finishes.Add((finish, word.ToLowerInvariant()
                                + (amounts.Count > 1 ? string.Create(inv, $"{amount:0.##}") : "")
                                + (stepCounts.Count > 1 ? string.Create(inv, $"{steps}") : ""), amount, steps));
                        }
                    }
                }
                var outputDir = parseResult.GetValue(outputOpt) ?? Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
                // A non-negative fit fits every band, so on a colour master its finest band is derived whatever --colour-finest asks (#1398).
                PlanetaryColourFinestBand[] FinestsFor(bool nonNegative) => nonNegative && master.ChannelCount == 3 ? [PlanetaryColourFinestBand.Derived] : finests;
                var variants = (options.Pupil is null ? [PlanetaryLimbFix.LimbChannel] : fixes)
                    .SelectMany(f => fits.SelectMany(n => FinestsFor(n).SelectMany(b => strengths.SelectMany(k => finishes.SelectMany(e => luminances.SelectMany(l => targets.SelectMany(t => halvesNoises.SelectMany(h => colourTargetCuts.SelectMany(kc => wienerFloors.SelectMany(wf => limbFloors.SelectMany(fl => limbKs.Select(lk => (Fix: f, NonNegative: n, Finest: b, Strength: k, Finish: e, Luminance: l, Target: t, HalvesNoise: h, TargetCut: kc, WienerFloor: wf, LimbBand: fl.Band, UnderSky: fl.UnderSky, LimbK: lk))))))))))))).ToArray();
                foreach (var (fix, nonNegative, finest, strength, (finish, finishWord, kolivasAmount, deconvolveIterations), luminance, target, halvesNoise, targetCut, wienerFloor, limbBand, underSky, limbK) in variants)
                {
                    ct.ThrowIfCancellationRequested();
                    if (PlanetarySharpening.Sharpen(master, options with { Fix = fix, NonNegative = nonNegative, ColourFinestBand = finest, Strength = strength, EdgeReach = parseResult.GetValue(edgeReachOpt), PlateScaleArcsec = parseResult.GetValue(plateScaleOpt), RingEdge = parseResult.GetValue(ringEdgeOpt), Finish = finish, KolivasAmount = kolivasAmount, DeconvolveIterations = deconvolveIterations, LuminanceOnly = luminance, ShrinkHalves = shrink ? halves : null, NoiseHalves = halvesNoise ? halves : null, Target = target, ColourTargetCutFor = targetCut ? PlanetaryFrameLayout.SplitCfa : null, WienerFloor = wienerFloor, LimbBand = limbBand, UnderSky = underSky, LimbDarkening = limbK }) is not { } result)
                    {
                        consoleHost.WriteError($"{path}: the planet's limb could not be fitted");
                        return 1;
                    }
                    try
                    {
                        var stem = Path.Combine(outputDir, Path.GetFileNameWithoutExtension(path) + "_sharpened"
                            + (variants.Length > strengths.Count * finishes.Count * luminances.Length * targets.Length * halvesNoises.Length * colourTargetCuts.Length * wienerFloors.Length * limbFloors.Length * limbKs.Length ? "_" + fix.ToString().ToLowerInvariant() + (nonNegative ? "_nonnegative" : "") + (finests.Length > 1 ? "_" + finest.ToString().ToLowerInvariant() : "") : "")
                            + (strengths.Count > 1 ? string.Create(inv, $"_s{strength:0.##}") : "")
                            + (finishes.Count > 1 ? "_f" + finishWord.Replace('+', '-') : "")
                            + (luminances.Length > 1 ? (luminance ? "_luminance" : "_perchannel") : "")
                            + (target == PlanetarySharpenTarget.Aperture ? "_aperture" : "")
                            + (options.GivenKernels.IsDefaultOrEmpty ? "" : "_truekernel")
                            + (options.GainsModel is null ? "" : "_learned")
                            + (halvesNoise ? "_halvesnoise" : "")
                            + (targetCut ? "_targetcut" : "")
                            + (wienerFloor == PlanetaryWienerFloor.Tikhonov ? "_tikhonov" : "")
                            + (limbBand == PlanetaryLimbBand.Model ? "_limbmodel" : "")
                            + (underSky == PlanetaryUnderSky.Sky ? "_skyfloor" : "")
                            + (limbK == PlanetaryLimbDarkening.Opal ? "_opalk" : "")
                            + (limbK == PlanetaryLimbDarkening.Held ? "_k" + string.Join("-", heldK.Select(k => k.ToString("0.###", inv))) : "")
                            + (parseResult.GetValue(plateScaleOpt) is { } scaleName ? "_ps" + scaleName.ToString("0.####", inv) : "")
                            + (shrink ? "_shrunk" : ""));
                        var finestWords = nonNegative && master.ChannelCount == 3 ? ", the colour's finest band derived, as a non-negative fit fits every band"
                            : finests.Length > 1 ? $", the colour's finest band {finest.ToString().ToLowerInvariant()}" : "";
                        var strengthWords = (strength == 1 ? "" : string.Create(inv, $", strength {strength:0.##}"))
                            + (finish == PlanetaryFinish.None ? "" : $", finished {finishWord}" + (finish.HasFlag(PlanetaryFinish.Deconvolve) ? $" ({deconvolveIterations} steps)" : ""))
                            + (luminance && master.ChannelCount == 3 ? ", the luminance sharpened, the stack's colour kept" : "")
                            + (result.Target == PlanetarySharpenTarget.Aperture ? ", toward the aperture (the telescope undone)" : "")
                            + (options.FixedGains.IsDefaultOrEmpty ? "" : ", the gains given, not derived")
                            + (options.GainsModel is null ? "" : ", the gains learned where the model holds")
                            + (options.GivenKernels.IsDefaultOrEmpty ? "" : ", through the true kernel")
                            + (halvesNoise ? ", the noise read off its halves" : "")
                            + (targetCut && master.ChannelCount == 3 ? ", the colour target cut at the split planes' Nyquist" : "")
                            + (wienerFloor == PlanetaryWienerFloor.Tikhonov ? ", the Wiener floored by Tikhonov's form" : "")
                            + (limbBand == PlanetaryLimbBand.Model ? ", the limb's last band floored at the model" : "")
                            + (underSky == PlanetaryUnderSky.Sky ? ", the sharpening floored at the sky inside the outline" : "")
                            + (limbK == PlanetaryLimbDarkening.Opal ? ", the limb's k held at OPAL's" : "")
                            + (limbK == PlanetaryLimbDarkening.Held ? ", the limb's k held at " + string.Join(", ", heldK.Select(k => k.ToString("0.###", inv))) : "")
                            + (parseResult.GetValue(plateScaleOpt) is { } scaleWords ? string.Create(inv, $", the limb's radius held at a plate scale of {scaleWords:0.####}\"/px") : "")
                            + (shrink ? ", shrunk by its halves" : "");
                        var what = result.Derived ? $"derived{(nonNegative ? " non-negative" : "")}, {PlanetaryBestStack.Describe(fix)}{finestWords}{strengthWords}" : $"PlanetaryDefault{strengthWords}, the limb kept as stacked";
                        consoleHost.WriteScrollable(string.Create(inv,
                            $"[planetary] {what}: gains {string.Join(", ", result.Gains.Select(g => g.ToString("0.00", inv)))}; the limb's edge at 0.1 and 0.3 cycles a pixel {result.EdgeAtTenth:0.000}, {result.EdgeAtThreeTenths:0.000}"));
                        if (!result.Gains.IsDefaultOrEmpty)
                        {
                            consoleHost.WriteScrollable($"[planetary] {what}: {PlanetaryMasterScore.FilterWords(result.Gains.AsSpan())}");
                        }
                        // A colour master's channels each derive their own gains (#1314); the line above is the first's.
                        if (result.Derived && result.ChannelGains.Length > 1)
                        {
                            var names = "rgb";
                            consoleHost.WriteScrollable(string.Create(inv, $"[planetary] {what}: each channel's gains {string.Join("; ", result.ChannelGains.Select((g, c) => $"{(c < names.Length ? names[c] : '?')} {string.Join(", ", g.Select(x => x.ToString("0.00", inv)))}"))}"));
                            // And the limb each channel's edge was read against (#1498): what moves when the gains do.
                            consoleHost.WriteScrollable(string.Create(inv, $"[planetary] {what}: each channel's limb {string.Join("; ", result.ChannelEdges.Select((e, c) => $"{(c < names.Length ? names[c] : '?')} k {e.Fit.LimbDarkening:0.000}, radius {e.Fit.EquatorialRadius:0.00} px, core {e.Fit.PsfSigma:0.00} px, halo {e.Fit.HaloFraction:0.00} of {e.Fit.HaloWidth:0.0} px, edge {e.EdgeAtTenth:0.000} / {e.EdgeAtThreeTenths:0.000}{(double.IsFinite(e.NearGlow) ? $", glow {e.NearGlow:0.000}" : "")}"))}"));
                        }
                        if (result.LearnedInWords() is { } learnedWords)
                        {
                            // Under --learned-gains, whether each channel took the model's gains, and why not where it did not (#1552).
                            consoleHost.WriteScrollable($"[planetary] {what}: {learnedWords}");
                        }
                        if (latticeDisk is { } sharpenedDisk)
                        {
                            PlanetaryMasterScore.Lattice(consoleHost, result.Sharpened, sharpenedDisk, what);
                        }
                        for (var c = 0; c < result.Shrinks.Length; c++)
                        {
                            // Each band's noise and signal spread inside the disk and its threshold, in the disk's level above its sky.
                            consoleHost.WriteScrollable(string.Create(inv,
                                $"[planetary] channel {c} shrunk, band by band (noise, signal, threshold): {string.Join("; ", result.Shrinks[c].Select(b => string.Create(inv, $"{b.NoiseSigma:0.00000}, {b.SignalSigma:0.00000}, {b.Threshold:0.00000}")))}"));
                        }
                        if (!result.Cutoffs.IsDefaultOrEmpty)
                        {
                            var sampled = result.Cutoffs.Max() >= 0.5 ? "; at or past 0.5 the master is sampled coarser than the optics resolve, and nothing lies past the cutoff" : "";
                            consoleHost.WriteScrollable(string.Create(inv,
                                $"[planetary] the pupil's cutoff, each channel: {string.Join(", ", result.Cutoffs.Select(f => f.ToString("0.000", inv)))} cycles a pixel{sampled}"));
                        }
                        if (result.WhiteLevels.Any(w => double.IsFinite(w.Halves)))
                        {
                            // The white level the Wiener reads by default, against the same estimator on the halves' difference (#1398): the
                            // stack's above the halves' is scene the white level takes for noise.
                            consoleHost.WriteScrollable(string.Create(inv,
                                $"[planetary] {what}: the white level past 0.4 cycles a pixel, each channel, the stack's against its halves' difference: {string.Join("; ", result.WhiteLevels.Select(w => string.Create(inv, $"{w.Stack:0.000e0} against {w.Halves:0.000e0} ({w.Stack / w.Halves:0.00} times)")))}"));
                        }
                        else if (!result.WhiteLevels.IsDefaultOrEmpty)
                        {
                            // The stack's own noise as the Wiener reads it, which sets how far a deconvolution's steps pay (L-DECONV, #1552).
                            consoleHost.WriteScrollable(string.Create(inv,
                                $"[planetary] {what}: the white level past 0.4 cycles a pixel, each channel: {string.Join(", ", result.WhiteLevels.Select(w => w.Stack.ToString("0.000e0", inv)))}"));
                        }
                        if (!result.FaintSourcesKept.IsDefaultOrEmpty)
                        {
                            consoleHost.WriteScrollable(string.Create(inv,
                                $"[planetary] {what}: faint sources kept past the limb as stacked, each channel {string.Join(", ", result.FaintSourcesKept)}"));
                        }
                        if (!result.WienerCuts.IsDefaultOrEmpty)
                        {
                            consoleHost.WriteScrollable(string.Create(inv,
                                $"[planetary] {what}: the fitted Wiener low-pass, each channel, from and to: {string.Join("; ", result.WienerCuts.Select(w => string.Create(inv, $"{w.From:0.00} to {w.To:0.00}")))} cycles a pixel"));
                        }
                        if (truthPath is not null)
                        {
                            PlanetaryMasterScore.AgainstTruth(consoleHost, result.Sharpened, truthPath, body, what, master, scoredAperture, scoredTaper);
                        }
                        else
                        {
                            PlanetaryMasterScore.Undershoot(consoleHost, result.Sharpened, body, instant, what, master);
                        }
                        if (parseResult.GetValue(slidersOpt) && result.Derived && !result.Gains.IsDefaultOrEmpty)
                        {
                            // The live view's path: one set of gains over the whole master, then the limb the derivation kept drawn outside
                            // it, followed to the master first as every live master is (#1201).
                            var sliderOptions = PlanetaryBestStack.SliderOptions([.. result.Gains.Select(g => (float)g)]);
                            var slid = WaveletSharpen.Sharpen(master, sliderOptions);
                            // Timed warm, the median of five, as a live view runs them master after master.
                            var waveletMs = MedianMs(() => WaveletSharpen.Sharpen(master, sliderOptions).Release());
                            Image? drawn = null;
                            try
                            {
                                const string sliders = "the live view's sliders, the same gains held at the darkest";
                                const string live = "the live view's sliders, the kept limb drawn outside them";
                                if (result.Limb is { } kept)
                                {
                                    var followed = kept.FollowedTo(master);
                                    drawn = followed?.Draw(master, slid);
                                    var drawMs = MedianMs(() => kept.FollowedTo(master)?.Draw(master, slid).Release());
                                    consoleHost.WriteScrollable(string.Create(inv,
                                        $"[planetary] the sliders' wavelet pass {waveletMs:0.0} ms; the kept limb followed{(ReferenceEquals(followed, kept) ? " (unmoved)" : followed is null ? " (lost)" : " (moved)")} and drawn {drawMs:0.0} ms"));
                                    if (drawn is not null)
                                    {
                                        consoleHost.WriteScrollable(string.Create(inv,
                                            $"[planetary] outside the limb the live drawing is {LargestOutsideTheLimb(result.Sharpened, drawn, kept.Disk):E2} of the disk's level from this {PlanetaryBestStack.Describe(fix)} sharpening (the sliders alone {LargestOutsideTheLimb(result.Sharpened, slid, kept.Disk):0.0000})"));
                                    }
                                }
                                foreach (var (image, label, suffix) in new[] { (slid, sliders, "_sliders"), (drawn, live, "_live") })
                                {
                                    if (image is null)
                                    {
                                        continue;
                                    }
                                    if (truthPath is not null)
                                    {
                                        PlanetaryMasterScore.AgainstTruth(consoleHost, image, truthPath, body, label, aperture: scoredAperture, taper: scoredTaper);
                                    }
                                    else
                                    {
                                        PlanetaryMasterScore.Undershoot(consoleHost, image, body, instant, label);
                                    }
                                    if (!parseResult.GetValue(noWriteOpt))
                                    {
                                        Directory.CreateDirectory(outputDir);
                                        image.WriteToFitsFile(stem + suffix + ".fits");
                                        consoleHost.WriteScrollable($"[planetary] wrote {Path.GetFileName(stem + suffix + ".fits")}, {label}");
                                    }
                                }
                            }
                            finally
                            {
                                slid.Release();
                                drawn?.Release();
                            }
                        }
                        if (!parseResult.GetValue(noWriteOpt))
                        {
                            Directory.CreateDirectory(outputDir);
                            var file = stem + ".fits";
                            result.Sharpened.WriteToFitsFile(file);
                            var png = Path.ChangeExtension(file, ".png");
                            await previewRenderer.RenderPlanetaryAsync(result.Sharpened, png, gamma: 0.75, ct: ct);
                            consoleHost.WriteScrollable($"[planetary] wrote {Path.GetFileName(file)} and its high-key preview {Path.GetFileName(png)}");
                            if (parseResult.GetValue(stackedPreviewOpt))
                            {
                                var stacked = Path.Combine(outputDir, Path.GetFileNameWithoutExtension(path) + "_stacked.png");
                                await previewRenderer.RenderPlanetaryAsync(master, stacked, gamma: 0.75, ct: ct);
                                consoleHost.WriteScrollable($"[planetary] wrote {Path.GetFileName(stacked)}, the master as stacked through the same preview");
                            }
                        }
                    }
                    finally
                    {
                        result.Sharpened.Release();
                    }
                }
                return 0;
            }
            finally
            {
                master.Release();
                halves?.A.Release();
                halves?.B.Release();
            }
        });
        return command;

        // A colour master's truths are its colours'; the red one carries the time.
        static string colourTruth(string truthPath, Image master) => master.ChannelCount == 3 ? Path.ChangeExtension(truthPath, ".r.fits") : truthPath;
    }

    // The largest difference between two masters past the disk's limb, over every channel, in each channel's disk level above its sky
    // (the first master's): how far a live drawing lies from the batch's where neither sharpens (#1201).
    private static double LargestOutsideTheLimb(Image a, Image b, MetricDisk disk)
    {
        double largest = 0;
        for (var c = 0; c < a.ChannelCount; c++)
        {
            var planeA = a.GetChannelSpan(c);
            var planeB = b.GetChannelSpan(c);
            var (_, scale) = PlanetaryMetrics.NormalisationLevels(planeA, a.Width, a.Height, disk);
            for (var y = 0; y < a.Height; y++)
            {
                for (var x = 0; x < a.Width; x++)
                {
                    if (disk.RadiiAt(x, y) > 1)
                    {
                        largest = Math.Max(largest, Math.Abs(planeA[(y * a.Width) + x] - planeB[(y * a.Width) + x]) / scale);
                    }
                }
            }
        }
        return largest;
    }

    // The median of five timed runs of `run`, after one untimed (the JIT's).
    private static double MedianMs(Action run)
    {
        run();
        var times = new double[5];
        for (var i = 0; i < times.Length; i++)
        {
            var started = Stopwatch.GetTimestamp();
            run();
            times[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
        return StatisticsHelper.NthSmallest(times, times.Length / 2);
    }

    // An aperture taper by its name (--aperture-taper, --score-taper, #1661), or null for none of them.
    private static PlanetaryApertureTaper? Taper(string name) => name.ToLowerInvariant() switch
    {
        "hann" => PlanetaryApertureTaper.Hann,
        "tukey" => PlanetaryApertureTaper.Tukey,
        "clear" => PlanetaryApertureTaper.Clear,
        _ => null,
    };
}

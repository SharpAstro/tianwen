using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.CommandLine;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.AI.Imaging.Onnx;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.Cli;

/// <summary>
/// The steps of a mono colour composition, one verb each, PixInsight's way: run them one at a time and look at every
/// result, or run <c>image combine</c>, which runs the same routines in the same order (<see cref="ColourComposition"/>).
/// </summary>
/// <remarks>
/// <para><b>A step writes its result on its input's scale.</b> Nothing is divided by its own peak on the way out, so two
/// files a step wrote still relate as their inputs did: a red and an H-alpha master through the star remover keep the
/// continuum scale measured between them. A step handed several masters puts them through its enhancer on ONE scale, as
/// the recipe does, so the verbs run one by one give the recipe's image (<c>ColourCompositionTests</c>).</para>
/// <para><b>What a later step needs travels in the file.</b> A linear fit's slope is <c>FLUXSCAL</c>
/// (<see cref="ImageMeta.FluxScale"/>), which <c>image add-line</c> reads; the LRGB scale is measured from the planes it is
/// applied to. The continuum scale is the one number carried by hand: <c>image continuum --dry-run</c> on the masters
/// WITH their stars says it, and <c>image add-line --scale</c> takes it.</para>
/// </remarks>
internal sealed partial class ImageSubCommand
{
    // -------- tianwen image linear-fit ---------------------------------

    private Command BuildLinearFitCommand()
    {
        var referenceArg = new Argument<string>("reference") { Description = "The master the others are put on the scale of (green, as a rule)." };
        var targetsArg = new Argument<string[]>("masters") { Description = "The masters to fit onto it.", Arity = ArgumentArity.OneOrMore };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS, with one master only. Default: <master>_linearfit.fits." };
        var rejectHighOpt = new Option<double>("--reject-high")
        {
            Description = "Pixels at or above this fraction of either image's peak carry no weight (PixInsight's default).",
            DefaultValueFactory = _ => LinearFit.DefaultRejectHigh,
        };
        var cmd = new Command("linear-fit", "Put mono masters on one master's scale (PixInsight's LinearFit): a least-absolute-deviation "
            + "line over the pixels both hold below --reject-high of their peaks. The slope goes into FLUXSCAL, which image add-line reads.")
        {
            Arguments = { referenceArg, targetsArg },
            Options = { outputOpt, rejectHighOpt },
        };
        // The fit itself is the operation an edit list runs (docs/plans/stacking-workbench.md, W1), so this verb and a
        // project's step are one routine. It fits one master onto the reference, so several are several runs of it.
        var linearFit = new LinearFitOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            var reference = parseResult.Required(referenceArg);
            var targets = parseResult.Required(targetsArg);
            var settings = new LinearFitSettings { RejectHigh = parseResult.GetValue(rejectHighOpt) };
            foreach (var target in targets)
            {
                if (await RunStepAsync("linear-fit", linearFit, settings, [target, reference],
                        StepOutput(target, "_linearfit", parseResult.GetValue(outputOpt), targets.Length), ct) != 0)
                {
                    return 1;
                }
            }
            return 0;
        });
        return cmd;
    }

    // -------- tianwen image match-psf ----------------------------------

    private Command BuildMatchPsfCommand()
    {
        var mastersArg = new Argument<string[]>("masters") { Description = "Masters on one grid.", Arity = ArgumentArity.OneOrMore };
        var outputOpt = StepOutputsOption("<master>_psf.fits");
        var cmd = new Command("match-psf", "Blur every sharper master to the widest one's star width (PsfMatch), the fallback where no "
            + "deblurrer serves; writes <master>_psf.fits. Use the result for the colour and the measurements, never for a luminance.")
        {
            Arguments = { mastersArg },
            Options = { outputOpt },
        };
        var matchPsf = new MatchPsfOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            var paths = parseResult.Required(mastersArg);
            return TryStepOutputs("match-psf", paths, "_psf", parseResult.GetValue(outputOpt), out var outputs)
                ? await RunJointStepAsync("match-psf", matchPsf, new NoSettings(), paths, [.. outputs.Select(static output => new StepOutputs(output))], ct)
                : 1;
        });
        return cmd;
    }

    // -------- tianwen image deblur -------------------------------------

    private Command BuildDeblurCommand()
    {
        var mastersArg = new Argument<string[]>("masters") { Description = "FITS images to deblur; several go through on one scale.", Arity = ArgumentArity.OneOrMore };
        var outputOpt = StepOutputsOption("<input>_deblur.fits");
        var headroomOpt = new Option<float>("--headroom")
        {
            Description = "The brightest input pixel goes to the deblurrer at 1/headroom of its ceiling, so no sharpened star clips.",
            DefaultValueFactory = _ => NarrowbandCombination.DefaultDeblurHeadroom,
        };
        var cmd = new Command("deblur",
            "Whole-frame deconvolution (RC-Astro BlurXTerminator) and nothing else, run before the stars come out. Linear in, linear "
            + "out, each result on its input's scale; several masters go through on one scale with --headroom below the ceiling.")
        {
            Arguments = { mastersArg },
            Options = { outputOpt, headroomOpt },
        };
        var deblur = new DeblurOperation(deblurrer);
        cmd.SetAction(async (parseResult, ct) =>
        {
            var paths = parseResult.Required(mastersArg);
            return TryStepOutputs("deblur", paths, "_deblur", parseResult.GetValue(outputOpt), out var outputs)
                ? await RunJointStepAsync("deblur", deblur, new DeblurSettings { Headroom = Math.Max(1f, parseResult.GetValue(headroomOpt)) }, paths,
                    [.. outputs.Select(static output => new StepOutputs(output))], ct)
                : 1;
        });
        return cmd;
    }

    // -------- tianwen image remove-stars -------------------------------

    private Command BuildRemoveStarsCommand()
    {
        var mastersArg = new Argument<string[]>("masters") { Description = "FITS images to split; several go through on one scale.", Arity = ArgumentArity.OneOrMore };
        var outputOpt = StepOutputsOption("<input>_starless.fits");
        var starsOutputOpt = new Option<string[]>("--stars-output")
        {
            Description = "The stars FITS, once for each input in their order. Default: beside each starless output (see --no-stars).",
            Arity = ArgumentArity.ZeroOrMore,
        };
        var noStarsOpt = new Option<bool>("--no-stars") { Description = "Write the starless plate only, not the stars (the input less its starless plate, written beside the starless output: <input>_stars.fits by default, <name>_stars.fits beside an -o of <name>_starless.fits or <name>.fits)." };
        var modelOpt = new Option<string[]>("--model")
        {
            Description = "Star-remover weights of TianWen's own line instead of the registered remover: ONNX files, each with its "
                + "contract beside it, averaged together (docs/plans/star-remover-training.md). The registered remover is RC-Astro's "
                + "where licensed, else the one that ships (R22 half's seed 0); this is the path to try others.",
            AllowMultipleArgumentsPerToken = true,
        };
        var viewsOpt = new Option<int>("--views")
        {
            Description = "With --model: how many of a tile's eight flips and quarter turns each model sees, turned back and averaged (1, 2, 4 or 8). "
                + "Two by default: on R7, more views read the same and took up to four times as long.",
            DefaultValueFactory = _ => OnnxTianWenStarRemover.DefaultViews,
        };
        var monoAsRgbOpt = new Option<bool>("--mono-as-rgb") { Description = "With --model: put a mono master in all three channels, as R7, R9c and R22 were trained to take mono (the R2 line before them was one-shot colour only). The shipped remover always does." };
        var noProtectCoresOpt = new Option<bool>("--no-protect-cores")
        {
            Description = "Do not protect cores. By default the brightest part of each galaxy or nebula is kept out of the stars, whichever "
                + "remover runs: a nucleus like M31's or a bright knot a remover takes as a star stays in the starless plate (#1658). On a "
                + "plate-solved master the catalogued stars inside it are still removed (#2242, see --core-catalogue); on an unsolved "
                + "one they stay with the core. Give this, with --keep-overshoot, to read the remover's own behaviour.",
        };
        var coreCatalogueOpt = CoreCatalogueOption();
        var protectCoresOpt = new Option<bool>("--protect-cores")
        {
            Description = "Accepted and ignored: core protection is the default (see --no-protect-cores).",
        };
        var noGiantStepOpt = new Option<bool>("--no-giant-step")
        {
            Description = "Do not take the giant stars out first. By default a star as bright as Antares is measured on the photo itself, its "
                + "halo, rays, spikes and reflection, and taken out before TianWen's own models run, which leave a stump of it (image "
                + "remove-giants is the step alone). StarXTerminator is handed the photo as it is. Give this to read the models' own output.",
        };
        var noFillDigsOpt = new Option<bool>("--no-fill-digs")
        {
            Description = "Do not fill the digs. By default the holes TianWen's own models dig under the stars they take are "
                + "filled to the sky around them, and the little light they leave is lowered a little (#2204; image fill-digs is the step "
                + "alone). RC-Astro's plate is never touched. Give this, with --keep-overshoot, to read the models' own output.",
        };
        var keepOvershootOpt = new Option<bool>("--keep-overshoot")
        {
            Description = "Leave the plate as the remover wrote it. By default it is held at or under its input, so the stars layer is "
                + "never negative and plate plus stars is the input (#2433); where the input is itself a hole under the sky about a "
                + "removed star (a clipped core's), at or under that sky instead, so the hole is not copied (#2701). Give this, with "
                + "--no-giant-step, --no-protect-cores and --no-fill-digs, "
                + "to read the remover's own overshoot: a score of the light a plate added over its input needs it.",
        };
        var removeHalosOpt = new Option<bool>("--remove-halos")
        {
            Description = "Take the discs round the bright stars off the starless plate and off the stars, whichever of the two the remover left "
                + "them in: flat, round light with an edge, as a filter throws it (#1659). A nebula round a star has no such edge and stays, and so does a soft glow. "
                + "image add-stars then gives the input without its halos.",
        };
        var noMeasuredNoiseOpt = new Option<bool>("--no-measured-noise")
        {
            Description = "Estimate TianWen's own model's noise plane from the frame, as before #2831. By default it is read from the standard "
                + "error the stack measured beside each master (<master>.stderr.fits.gz), each pixel held at or under the estimate: the "
                + "estimate reads the frame with its stars in, which on a crowded field states more noise than lies between the stars "
                + "and leaves faint stars as grain. A master without one is estimated either way, and said.",
        };
        var blackPointSigmaOpt = new Option<double?>(BlackPointOption.Name)
        {
            Description = "With --model, for measurement only: stretch the frame with each channel's black point this many sky-noise "
                + "sigma under its median, whatever the models' contracts say (#2309). A model is otherwise stretched as its "
                + "contract states it was trained: at that depth, or from each channel's minimum where the contract is silent. "
                + "This runs a model outside its contract, and the log says so.",
        };
        var catalogueExtraOpt = new Option<string?>("--catalogue-extra")
        {
            Description = "For a model that reads catalogue planes (R16), a scoring read's planted stars: a TSV with the header x<TAB>y<TAB>flux "
                + "and one plant a row (its centre in 0-based frame pixels, its whole stamp summed in the master's stored units). Each is "
                + "entered in the frame's catalogue as a catalogue would list it: its magnitude from the master's own zero point, then the "
                + "training draws' jitter, completeness and drop, seeded by its position so a read repeats. Needs a plate-solved master.",
        };
        var noCatalogueOpt = new Option<bool>("--no-catalogue")
        {
            Description = "For a model that reads catalogue planes (R16): feed blank planes on any frame, as for one with no plate solution "
                + "(the read of the model without its catalogue). Refused for a model trained with no blank planes.",
        };
        var cmd = new Command("remove-stars", "Star removal (RC-Astro StarXTerminator where licensed, else TianWen's own R22h that ships; --model names other weights): the starless "
            + "plate and the stars it took out, each on its input's scale, so image add-stars puts them back exactly. Several masters "
            + "go through on one scale, so a scale measured between two of them still holds between their plates.")
        {
            Arguments = { mastersArg },
            Options = { outputOpt, starsOutputOpt, noStarsOpt, modelOpt, viewsOpt, monoAsRgbOpt, noProtectCoresOpt, protectCoresOpt, coreCatalogueOpt, noGiantStepOpt, noFillDigsOpt, keepOvershootOpt, removeHalosOpt, noMeasuredNoiseOpt, blackPointSigmaOpt, catalogueExtraOpt, noCatalogueOpt },
        };
        var removeStars = new RemoveStarsOperation(starRemover, objectDb);
        cmd.SetAction(async (parseResult, ct) =>
        {
            var paths = parseResult.Required(mastersArg);
            var noProtect = parseResult.GetValue(noProtectCoresOpt);
            if (!TryResolveCoreProtection(noProtect, parseResult.GetValue(protectCoresOpt), out _))
            {
                consoleHost.WriteScrollable("[remove-stars] --protect-cores and --no-protect-cores contradict each other; give one");
                return 1;
            }
            var blackPointSigma = parseResult.GetValue(blackPointSigmaOpt);
            if (BlackPointOption.Refusal(blackPointSigma, applies: parseResult.GetValue(modelOpt) is { Length: > 0 },
                    needs: "--black-point-sigma sets the stretch of TianWen's own models; it needs --model") is { } blackPointRefusal)
            {
                consoleHost.WriteScrollable($"[remove-stars] {blackPointRefusal}");
                return 1;
            }
            // R16: how a catalogue model is given its planes beside the frame's own solution.
            var catalogueRead = RemoveStarsCatalogueRead.Plain;
            var noCatalogue = parseResult.GetValue(noCatalogueOpt);
            if (parseResult.GetValue(catalogueExtraOpt) is { Length: > 0 } extraPath)
            {
                if (noCatalogue)
                {
                    consoleHost.WriteError("[remove-stars] --catalogue-extra enters stars in the catalogue planes and --no-catalogue leaves them out; give one");
                    return 1;
                }
                if (RemoveStarsCatalogueRead.ReadPlants(extraPath, out var plantsRefusal) is not { } plants)
                {
                    consoleHost.WriteError($"[remove-stars] --catalogue-extra: {plantsRefusal}");
                    return 1;
                }
                catalogueRead = catalogueRead with { Plants = plants };
            }
            else if (noCatalogue)
            {
                catalogueRead = catalogueRead with { Blank = true };
            }
            if (!TryStepOutputs("remove-stars", paths, "_starless", parseResult.GetValue(outputOpt), out var starless))
            {
                return 1;
            }
            // The stars go beside each STARLESS output unless they are named, and nowhere with --no-stars.
            var noStars = parseResult.GetValue(noStarsOpt);
            var starsGiven = parseResult.GetValue(starsOutputOpt) ?? [];
            if (starsGiven.Length > 0 && (noStars || starsGiven.Length != paths.Length))
            {
                consoleHost.WriteError($"[remove-stars] --stars-output is given once for each master ({paths.Length}) and not with --no-stars; got {starsGiven.Length}.");
                return 1;
            }
            var outputs = new List<StepOutputs>(paths.Length);
            var written = new List<string>(starless);
            for (var i = 0; i < paths.Length; i++)
            {
                var stars = starsGiven.Length > 0 ? Image.FitsOutputPath(starsGiven[i]) : StarsOutput(starless[i]);
                if (!noStars)
                {
                    written.Add(stars);
                }
                outputs.Add(noStars
                    ? new StepOutputs(starless[i])
                    : new StepOutputs(starless[i]) { Extra = System.Collections.Immutable.ImmutableDictionary<string, string>.Empty.Add(RemoveStarsOperation.Stars, stars) });
            }
            // A stars file that is a starless plate's file, or another master's stars file, is one result lost.
            if (NamedTwice(written) is { } twice)
            {
                consoleHost.WriteError($"[remove-stars] {twice} is named twice among the starless and the stars outputs: each needs a file of its own.");
                return 1;
            }
            // The settings of the operation an edit list runs (RemoveStarsOperation): the split, its core protection and
            // its dig fill are that operation's routine, here with the registered remover or one of this run's own.
            var settings = new RemoveStarsSettings
            {
                ProtectCores = !noProtect,
                Catalogue = CoreCatalogue.Parse(parseResult.GetValue(coreCatalogueOpt)),
                RemoveGiants = !parseResult.GetValue(noGiantStepOpt),
                FillDigs = !parseResult.GetValue(noFillDigsOpt),
                KeepOvershoot = parseResult.GetValue(keepOvershootOpt),
                RemoveHalos = parseResult.GetValue(removeHalosOpt),
                MeasuredNoise = !parseResult.GetValue(noMeasuredNoiseOpt),
            };
            // Weights named on the command line are a remover of this run's own, and closed with it; otherwise the registered one.
            using var own = parseResult.GetValue(modelOpt) is { Length: > 0 } models
                ? OnnxTianWenStarRemover.Open(models, parseResult.GetValue(viewsOpt), parseResult.GetValue(monoAsRgbOpt), logger, blackPointSigma)
                : null;
            var outcome = await removeStars.SplitAsync(own ?? starRemover, settings, [.. paths.Select(OperationInput.FromFile)], outputs, catalogueRead,
                line => consoleHost.WriteScrollable($"[remove-stars] {line}"), ct);
            if (!outcome.Succeeded)
            {
                consoleHost.WriteError($"[remove-stars] {outcome.Message}");
                return 1;
            }
            return 0;
        });
        return cmd;
    }

    // -------- tianwen image protect-cores ------------------------------

    private Command BuildProtectCoresCommand()
    {
        var inputOpt = new Option<string>("--input") { Description = "The master the stars were removed from.", Required = true };
        var starlessOpt = new Option<string>("--starless") { Description = "Its starless plate as the remover left it (image remove-stars --no-protect-cores --keep-overshoot).", Required = true };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <starless>_cores.fits." };
        var catalogueOpt = CoreCatalogueOption();
        var cmd = new Command("protect-cores", "The step image remove-stars runs after its remover, alone (ExtendedCoreMask, #1658): the brightest "
            + "part of each galaxy or nebula takes the input back, so a nucleus or knot the remover took as a star is in the starless plate "
            + "again. On a plate-solved master the catalogued stars inside a core stay removed (#2242). No remover runs.")
        {
            Options = { inputOpt, starlessOpt, outputOpt, catalogueOpt },
        };
        var protectCores = new ProtectCoresOperation(objectDb);
        cmd.SetAction(async (parseResult, ct) =>
        {
            var starlessPath = parseResult.Required(starlessOpt);
            // The plate is read as written there (its absent pixels are NaN, and an exact zero in it is the remover's value).
            return await RunStepAsync("protect-cores", protectCores,
                new ProtectCoresSettings { Catalogue = CoreCatalogue.Parse(parseResult.GetValue(catalogueOpt)) },
                [starlessPath, parseResult.Required(inputOpt)],
                StepOutput(starlessPath, "_cores", parseResult.GetValue(outputOpt), 1), ct);
        });
        return cmd;
    }

    // Which star catalogue core protection asks: the installed ASTAP database and, without one, the embedded Tycho-2
    // (auto); the embedded one alone; or none, and every star inside a core then stays with it.
    internal static Option<string> CoreCatalogueOption()
    {
        var option = new Option<string>("--core-catalogue")
        {
            Description = "The star catalogue asked for the stars inside a protected core, which then stay removed (a plate-solved master only): "
                + "auto (the star database ASTAP installs, else the embedded Tycho-2), embedded (Tycho-2 alone), or none (every star inside a "
                + "core stays in the starless plate with it).",
            DefaultValueFactory = _ => "auto",
        };
        option.AcceptOnlyFromAmong("auto", "embedded", "none");
        return option;
    }

    // -------- tianwen image remove-giants -------------------------------

    private Command BuildRemoveGiantsCommand()
    {
        var inputArg = new Argument<string>("master") { Description = "The linear master to take the giant stars out of." };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <master>_nogiants.fits." };
        var cmd = new Command("remove-giants", "The step image remove-stars runs before TianWen's own models, alone (GiantStarRemoval): the few "
            + "stars so bright that they fill hundreds of pixels, as Antares does, are measured on the photo itself (halo, rays, spikes and "
            + "reflection) and taken out; every other star stays. No model runs. A master with no such star is written as it is.")
        {
            Arguments = { inputArg },
            Options = { outputOpt },
        };
        var removeGiants = new RemoveGiantsOperation(objectDb);
        cmd.SetAction(async (parseResult, ct) =>
        {
            var input = parseResult.Required(inputArg);
            return await RunStepAsync("remove-giants", removeGiants, new NoSettings(), [input],
                StepOutput(input, "_nogiants", parseResult.GetValue(outputOpt), 1), ct);
        });
        return cmd;
    }

    // -------- tianwen image fill-digs ----------------------------------

    private Command BuildFillDigsCommand()
    {
        var inputOpt = new Option<string>("--input") { Description = "The master the stars were removed from.", Required = true };
        var starlessOpt = new Option<string>("--starless") { Description = "Its starless plate as the models left it (image remove-stars --model ... --no-fill-digs --keep-overshoot).", Required = true };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <starless>_filled.fits." };
        var keepOvershootOpt = new Option<bool>("--keep-overshoot")
        {
            Description = "Leave the filled plate where it stands over the input. By default it is then held at or under the input (at "
                + "or under the sky where the input is itself a hole, #2701), as image remove-stars holds it (#2433), so this step on "
                + "the plate remove-stars --no-protect-cores --no-fill-digs "
                + "--keep-overshoot wrote gives what remove-stars --no-protect-cores writes.",
        };
        var cmd = new Command("fill-digs", "The step image remove-stars runs after TianWen's own models, alone (DigFill, #2204): where a star was "
            + "taken, a hole dug under it is filled to the sky around it and light left standing is lowered a little, each bounded by "
            + "what the model took there; then the plate is held at or under the input, as remove-stars does last. No model runs. "
            + "Not for an RC-Astro plate, which has no digs to fill.")
        {
            Options = { inputOpt, starlessOpt, outputOpt, keepOvershootOpt },
        };
        var fillDigs = new FillDigsOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            var starlessPath = parseResult.Required(starlessOpt);
            // The plate is read as written there: remove-stars wrote its absent pixels as NaN, and an exact zero in it
            // is a value the model gave, not the absent ring a master marks with zero.
            return await RunStepAsync("fill-digs", fillDigs, new FillDigsSettings { KeepOvershoot = parseResult.GetValue(keepOvershootOpt) },
                [starlessPath, parseResult.Required(inputOpt)],
                StepOutput(starlessPath, "_filled", parseResult.GetValue(outputOpt), 1), ct);
        });
        return cmd;
    }

    // -------- tianwen image scnr ---------------------------------------

    private Command BuildScnrCommand()
    {
        var inputArg = new Argument<string>("stars") { Description = "The stars plate (image remove-stars --stars-output), its colour balanced." };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <stars>_scnr.fits." };
        var modeOpt = new Option<string>("--mode")
        {
            Description = "What green is taken down to: average, the mean of red and blue (the enhance's), or maximum, the larger of them, "
                + "which takes more.",
            DefaultValueFactory = static _ => "average",
        };
        var amountOpt = new Option<float>("--amount")
        {
            Description = "How much of the way green goes, from above 0 to 1.",
            DefaultValueFactory = static _ => 1f,
        };
        var cmd = new Command("scnr", "The step the enhance runs on its stars before they go back, alone (SCNR, Image.SubtractiveChromaticNoise): "
            + "green taken down to where a neutral star has it. Balanced colour only: on a plate whose colour is not balanced in its pixels "
            + "green is not where a neutral star has it, and the step refuses it.")
        {
            Arguments = { inputArg },
            Options = { outputOpt, modeOpt, amountOpt },
        };
        var scnr = new ScnrOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            // The enum is the one list of modes; the step's own refusal says what a mode of none is.
            if (!Enum.TryParse<ScnrMode>(parseResult.GetValue(modeOpt), ignoreCase: true, out var chosen))
            {
                consoleHost.WriteError($"[scnr] --mode is average or maximum, not '{parseResult.GetValue(modeOpt)}'.");
                return 1;
            }

            var input = parseResult.Required(inputArg);
            return await RunStepAsync("scnr", scnr, new ScnrSettings { Mode = chosen, Amount = parseResult.GetValue(amountOpt) },
                [input], StepOutput(input, "_scnr", parseResult.GetValue(outputOpt), 1), ct);
        });
        return cmd;
    }

    // -------- tianwen image stretch ------------------------------------

    private Command BuildStretchCommand()
    {
        var inputArg = new Argument<string>("image") { Description = "A linear image: a master, or a step's result." };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <image>_stretched.fits." };
        var backgroundOpt = new Option<float>("--background")
        {
            Description = "How bright the sky is made, from above 0 to below 1: 0.25 is a quarter of white.",
            DefaultValueFactory = static _ => new StretchSettings().Background,
        };
        var cmd = new Command("stretch", "Brighten a linear image to look at and save it as a FITS (Stretch and save, StretchOperation): each colour's floor "
            + "taken off and its sky brought to --background by the midtones transfer function, each colour on its own. The header says how "
            + "(STRETCH, STRBKG, and STRMIN and STRBAL for each colour), so the stretch can be undone.")
        {
            Arguments = { inputArg },
            Options = { outputOpt, backgroundOpt },
        };
        var stretch = new StretchOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            var input = parseResult.Required(inputArg);
            return await RunStepAsync("stretch", stretch, new StretchSettings { Background = parseResult.GetValue(backgroundOpt) },
                [input], StepOutput(input, "_stretched", parseResult.GetValue(outputOpt), 1), ct);
        });
        return cmd;
    }

    // -------- tianwen image blend ---------------------------------------

    private Command BuildBlendCommand()
    {
        var starsOpt = new Option<string>("--stars") { Description = "The stars: the comet stack's star layer, finished.", Required = true };
        var cometOpt = new Option<string>("--comet") { Description = "The starless comet: the comet stack's master with its stars removed.", Required = true };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <stars>_blended.fits." };
        var gainOpt = new Option<float>("--gain")
        {
            Description = "How bright the comet goes on: 1 adds its light above its own sky and noise, scaled by the stars' sky over its sky.",
            DefaultValueFactory = static _ => new BlendSettings().Gain,
        };
        var cmd = new Command("blend", "Put the starless comet back onto the stars (Blend comet onto the stars, BlendOperation): the comet's light above "
            + "its own sky, placed where the two plates' CANVASX0/CANVASY0 cards say each sits on the comet stack's reference frame.")
        {
            Options = { starsOpt, cometOpt, outputOpt, gainOpt },
        };
        var blend = new BlendOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            var starsPath = parseResult.Required(starsOpt);
            return await RunStepAsync("blend", blend, new BlendSettings { Gain = parseResult.GetValue(gainOpt) }, [starsPath, parseResult.Required(cometOpt)],
                StepOutput(starsPath, "_blended", parseResult.GetValue(outputOpt), 1), ct);
        });
        return cmd;
    }

    // -------- tianwen image white-balance ------------------------------

    private Command BuildWhiteBalanceCommand()
    {
        var inputArg = new Argument<string>("master") { Description = "A colour master." };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <master>_wb.fits." };
        var whiteBalanceOpt = new Option<string?>("--white-balance")
        {
            Description = "An SPCC white balance as 'R,G,B' (the triple image render prints with '(SPCC)'). Left out: the balance the master's "
                + "own WB cards state, else one measured from its stars against the star catalogue, after a plate solve where the master has "
                + "no solution.",
        };
        var whiteOpt = PictureColoursOption.White(" A balance the master states is brought to it.");
        var optionalOpt = new Option<bool>("--optional")
        {
            Description = "Where there is no balance to be had (an image that cannot be plate solved, too few stars the catalogue knows), write "
                + "the master with its colours as they are and say why, rather than refuse it.",
        };
        var cmd = new Command("white-balance", "The step the enhance runs first, alone: an SPCC white balance multiplied into the "
            + "master's linear pixels, so its stars are neutral before SCNR. It is the one given, the one the master states, or one measured "
            + "from its stars. The plate solution found on the way is written with it, and so are the coverage and saturation beside the "
            + "master.")
        {
            Arguments = { inputArg },
            Options = { outputOpt, whiteBalanceOpt, whiteOpt, optionalOpt },
        };
        var whiteBalance = new WhiteBalanceOperation(plateSolver, objectDb, logger);
        cmd.SetAction(async (parseResult, ct) =>
        {
            ImmutableArray<float> stated = [];
            if (parseResult.GetValue(whiteBalanceOpt) is { Length: > 0 } text)
            {
                if (!TryParseWhiteBalance(text, out var given))
                {
                    consoleHost.WriteError($"[white-balance] --white-balance must be three positive finite numbers 'R,G,B'; got '{text}'.");
                    return 1;
                }
                stated = [given.R, given.G, given.B];
            }

            var input = parseResult.Required(inputArg);
            return await RunStepAsync("white-balance", whiteBalance,
                new WhiteBalanceSettings { WhiteBalance = stated, White = parseResult.GetValue(whiteOpt), Optional = parseResult.GetValue(optionalOpt) },
                [input], StepOutput(input, "_wb", parseResult.GetValue(outputOpt), 1), ct);
        });
        return cmd;
    }

    // -------- tianwen image denoise ------------------------------------

    private Command BuildDenoiseCommand()
    {
        var mastersArg = new Argument<string[]>("masters") { Description = "FITS images to denoise; several go through on one scale.", Arity = ArgumentArity.OneOrMore };
        var outputOpt = StepOutputsOption("<input>_denoise.fits");
        var colourOpt = new Option<bool>("--colour") { Description = "Three mono planes (red, green, blue) denoised together as ONE colour image, so the denoiser sees their colour." };
        var strengthOpt = new Option<float?>("--strength") { Description = "Strength in [0, 1]. Default: the denoiser's own (NoiseXTerminator's is set from each plate's noise)." };
        var cmd = new Command("denoise",
            "Noise reduction (RC-Astro NoiseXTerminator where licensed, else the in-house N2N denoiser, which takes colour only) and "
            + "nothing else, each result on its input's scale. Hand it STARLESS planes (image remove-stars): the stars are never "
            + "denoised, as the split program inside image sharpen never does.")
        {
            Arguments = { mastersArg },
            Options = { outputOpt, colourOpt, strengthOpt },
        };
        var denoise = new DenoiseOperation(denoiser);
        var denoiseColour = new DenoiseColourOperation(denoiser);
        cmd.SetAction(async (parseResult, ct) =>
        {
            var paths = parseResult.Required(mastersArg);
            if (!TryStepOutputs("denoise", paths, "_denoise", parseResult.GetValue(outputOpt), out var outputs))
            {
                return 1;
            }
            var settings = new DenoiseSettings { Strength = parseResult.GetValue(strengthOpt) is { } strength ? Math.Clamp(strength, 0f, 1f) : null };
            if (!parseResult.GetValue(colourOpt))
            {
                // The operation an edit list runs (DenoiseOperation): every master through the denoiser on one scale.
                return await RunJointStepAsync("denoise", denoise, settings, paths, [.. outputs.Select(static output => new StepOutputs(output))], ct);
            }

            // --colour: three mono planes as ONE colour image. Their order is their colour, so this is not that operation
            // but one of its own (DenoiseColourOperation), which an edit list runs too: red's plane is its result, green's
            // and blue's its extra results.
            if (paths.Length != 3)
            {
                consoleHost.WriteError("[denoise] --colour takes three mono planes: red, green and blue.");
                return 1;
            }
            return await RunSeveralStepAsync("denoise", denoiseColour, settings, paths, DenoiseColourOperation.Outputs(outputs[0], outputs[1], outputs[2]), ct);
        });
        return cmd;
    }

    // -------- tianwen image add-line -----------------------------------

    private Command BuildAddLineCommand()
    {
        var broadbandOpt = new Option<string>("--broadband") { Description = "The broadband master the line goes into (red, for H-alpha).", Required = true };
        var lineOpt = new Option<string>("--line") { Description = "The narrowband master (H-alpha).", Required = true };
        var scaleOpt = new Option<double>("--scale")
        {
            Description = "The continuum scale between the two, as image continuum --dry-run says it on the masters WITH their stars "
                + "(on starless plates the only structure the two share is the line, and a fit there takes it out).",
            Required = true,
        };
        var weightOpt = new Option<double>("--weight")
        {
            Description = "How much of the pure line goes in, in the broadband's own units: 1 adds it once more at the line master's "
                + "signal to noise. Times what a line value is worth there, read off the two files (exposures, FLUXSCAL).",
            DefaultValueFactory = _ => 1.0,
        };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <broadband>_line.fits." };
        var cmd = new Command("add-line", "A narrowband line's emission into a broadband channel (the HaRGB step): the line's continuum taken out "
            + "against the broadband at --scale, the rest added. Run it on starless plates, so no star is left a pit or a ring.")
        {
            Options = { broadbandOpt, lineOpt, scaleOpt, weightOpt, outputOpt },
        };
        var addLine = new AddLineOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            var broadbandPath = parseResult.Required(broadbandOpt);
            return await RunStepAsync("add-line", addLine,
                new AddLineSettings { Scale = parseResult.GetValue(scaleOpt), Weight = parseResult.GetValue(weightOpt) },
                [broadbandPath, parseResult.Required(lineOpt)],
                StepOutput(broadbandPath, "_line", parseResult.GetValue(outputOpt), 1), ct);
        });
        return cmd;
    }

    // -------- tianwen image luminance ----------------------------------

    private Command BuildLuminanceCommand()
    {
        var redOpt = new Option<string>("--red") { Description = "The red master.", Required = true };
        var greenOpt = new Option<string>("--green") { Description = "The green master, whose scale the luminance is on.", Required = true };
        var blueOpt = new Option<string>("--blue") { Description = "The blue master.", Required = true };
        var measureOpt = new Option<string[]>("--measure-on")
        {
            Description = "Red, green and blue copies to read the star scales on (the image match-psf results), when the masters "
                + "themselves differ in star width; the noise is still read on the masters, and they are what is combined.",
            AllowMultipleArgumentsPerToken = true,
        };
        var outputOpt = new Option<string>("--output", "-o") { Description = "Output FITS.", Required = true };
        var cmd = new Command("luminance", "A synthetic luminance from red, green and blue masters WITH their stars (SyntheticLuminance): each "
            + "on green's scale by its stars' flux ratios, weighted by its noise over 4 px blocks there. Remove its stars after "
            + "(image remove-stars), denoise the starless plate, and give its detail to the starless channels (image lrgb).")
        {
            Options = { redOpt, greenOpt, blueOpt, measureOpt, outputOpt },
        };
        var luminance = new LuminanceOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            // Green first: the luminance is on its scale, and it is the image the operation's edit is on.
            List<string> inputs = [parseResult.Required(greenOpt), parseResult.Required(redOpt), parseResult.Required(blueOpt)];
            if (parseResult.GetValue(measureOpt) is { Length: > 0 } measurePaths)
            {
                if (measurePaths.Length != 3)
                {
                    consoleHost.WriteError("[luminance] --measure-on takes red, green and blue on the masters' grid.");
                    return 1;
                }
                inputs.AddRange(measurePaths);
            }
            return await RunStepAsync("luminance", luminance, new NoSettings(), inputs, Image.FitsOutputPath(parseResult.Required(outputOpt)), ct);
        });
        return cmd;
    }

    // -------- tianwen image lrgb ---------------------------------------

    private Command BuildLrgbCommand()
    {
        var luminanceOpt = new Option<string>("--luminance") { Description = "The (starless, denoised) luminance.", Required = true };
        var channelsArg = new Argument<string[]>("channels") { Description = "The (starless) channels to give its detail; each writes <channel>_lrgb.fits.", Arity = ArgumentArity.OneOrMore };
        var colourSigmaOpt = new Option<float>("--colour-sigma")
        {
            Description = "The blur in pixels a channel keeps its own colour above; below it, the luminance's detail.",
            DefaultValueFactory = _ => LuminanceDetail.DefaultColourSigma,
        };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS, with one channel only. Default: <channel>_lrgb.fits." };
        var cmd = new Command("lrgb", "Give each channel the luminance's fine detail (LuminanceDetail, LRGB in linear form): blur(channel) + "
            + "(L - blur(L)) / scale, the scale measured between the two by a linear fit. Run it on starless planes; the stars go back "
            + "after with image add-stars, in their own colour.")
        {
            Arguments = { channelsArg },
            Options = { luminanceOpt, colourSigmaOpt, outputOpt },
        };
        var lrgb = new LrgbOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            var channels = parseResult.Required(channelsArg);
            var luminancePath = parseResult.Required(luminanceOpt);
            var settings = new LrgbSettings { ColourSigma = parseResult.GetValue(colourSigmaOpt) };
            // One channel a run of the operation, so the luminance is read for each.
            foreach (var channel in channels)
            {
                if (await RunStepAsync("lrgb", lrgb, settings, [channel, luminancePath],
                        StepOutput(channel, "_lrgb", parseResult.GetValue(outputOpt), channels.Length), ct) != 0)
                {
                    return 1;
                }
            }
            return 0;
        });
        return cmd;
    }

    // -------- tianwen image add-stars ----------------------------------

    private Command BuildAddStarsCommand()
    {
        var starlessOpt = new Option<string>("--starless") { Description = "The starless plate.", Required = true };
        var starsOpt = new Option<string>("--stars") { Description = "The stars image remove-stars wrote beside it.", Required = true };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <starless>_stars-back.fits." };
        var cmd = new Command("add-stars", "Put the stars back: the starless plate plus the stars image remove-stars took out (PixelMath's starless + stars).")
        {
            Options = { starlessOpt, starsOpt, outputOpt },
        };
        var addStars = new AddStarsOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            var starlessPath = parseResult.Required(starlessOpt);
            // The stars are read as written there: a stars image is exactly zero wherever the remover left a pixel alone,
            // which is a value there, not the absent ring a master marks with zero.
            return await RunStepAsync("add-stars", addStars, new NoSettings(), [starlessPath, parseResult.Required(starsOpt)],
                StepOutput(starlessPath, "_stars-back", parseResult.GetValue(outputOpt), 1), ct);
        });
        return cmd;
    }

    // -------- shared -----------------------------------------------------

    /// <summary>Every path read as a master, absent pixels made absent (<see cref="MasterAlignment.MaskAbsent"/>: a master's
    /// uncovered ring is exact zero) unless <paramref name="maskAbsent"/> is false, and the first one's WCS; false, said,
    /// when one will not read. A step writes absent pixels as NaN, so masking its results again changes nothing.</summary>
    private bool TryReadMasters(IReadOnlyList<string> paths, out List<Image> masters, out WCS? wcs, bool maskAbsent = true)
    {
        masters = new List<Image>(paths.Count);
        wcs = null;
        foreach (var path in paths)
        {
            if (!Image.TryReadFitsFile(path, out var image, out var imageWcs))
            {
                consoleHost.WriteError($"Failed to read FITS file: {path}");
                return false;
            }
            wcs ??= imageWcs;
            if (maskAbsent)
            {
                masters.Add(MasterAlignment.MaskAbsent(image));
                image.Release();
            }
            else
            {
                masters.Add(image);
            }
        }
        return true;
    }

    private bool OneGrid(IReadOnlyList<Image> images)
    {
        foreach (var image in images)
        {
            if (image.Width != images[0].Width || image.Height != images[0].Height)
            {
                consoleHost.WriteError("the masters are not on one grid: put them there first (tianwen image align).");
                return false;
            }
        }
        return true;
    }

    // One run of the operation an edit list runs (docs/plans/stacking-workbench.md, W1), given files and said under the
    // verb's name, so the verb and a project's step are one routine. The exit code: 0, or 1 where it gave no result.
    private async Task<int> RunStepAsync<TSettings>(string verb, Operation<TSettings> operation, TSettings settings, IReadOnlyList<string> inputs, string output,
        CancellationToken ct)
        where TSettings : class, new()
    {
        if (operation.Refusal(settings) is { } refusal)
        {
            consoleHost.WriteError($"[{verb}] {refusal}");
            return 1;
        }
        var outcome = await operation.RunAsync(settings, [.. inputs.Select(OperationInput.FromFile)], output,
            line => consoleHost.WriteScrollable($"[{verb}] {line}"), ct);
        if (!outcome.Succeeded)
        {
            consoleHost.WriteError($"[{verb}] {outcome.Message}");
            return 1;
        }
        return 0;
    }

    // One run of an operation several masters go through together (IJointOperation), given files and said under the
    // verb's name. The exit code: 0, 3 where nothing here serves it, else 1.
    private async Task<int> RunJointStepAsync<TSettings>(string verb, JointOperation<TSettings> operation, TSettings settings, IReadOnlyList<string> inputs,
        IReadOnlyList<StepOutputs> outputs, CancellationToken ct)
        where TSettings : class, new()
    {
        if (operation.Refusal(settings) is { } refusal)
        {
            consoleHost.WriteError($"[{verb}] {refusal}");
            return 1;
        }
        var outcome = await operation.RunJointAsync(settings, [.. inputs.Select(OperationInput.FromFile)], outputs,
            line => consoleHost.WriteScrollable($"[{verb}] {line}"), ct);
        if (!outcome.Succeeded)
        {
            consoleHost.WriteError($"[{verb}] {outcome.Message}");
            return outcome.Failure is OperationFailure.NotServed ? 3 : 1;
        }
        return 0;
    }

    // One run of an operation with fixed inputs that gives several results (IMultiResultOperation), given files and said
    // under the verb's name. The exit code: 0, 3 where nothing here serves it, else 1.
    private async Task<int> RunSeveralStepAsync<TSettings>(string verb, MultiResultOperation<TSettings> operation, TSettings settings, IReadOnlyList<string> inputs,
        StepOutputs outputs, CancellationToken ct)
        where TSettings : class, new()
    {
        if (operation.Refusal(settings) is { } refusal)
        {
            consoleHost.WriteError($"[{verb}] {refusal}");
            return 1;
        }
        var outcome = await operation.RunAsync(settings, [.. inputs.Select(OperationInput.FromFile)], outputs,
            line => consoleHost.WriteScrollable($"[{verb}] {line}"), ct);
        if (!outcome.Succeeded)
        {
            consoleHost.WriteError($"[{verb}] {outcome.Message}");
            return outcome.Failure is OperationFailure.NotServed ? 3 : 1;
        }
        return 0;
    }

    // The -o of a verb that takes several masters: once for each, in their order.
    private static Option<string[]> StepOutputsOption(string byDefault) => new("--output", "-o")
    {
        Description = $"Output FITS, once for each input in their order. Default: {byDefault} beside each input.",
        Arity = ArgumentArity.ZeroOrMore,
    };

    // Where each master's result goes: the -o given for it, or beside it under the suffix when none is given. False,
    // said, when -o is given some other number of times than there are masters.
    private bool TryStepOutputs(string verb, IReadOnlyList<string> inputs, string suffix, string[]? given, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string[]? outputs)
    {
        if (given is not { Length: > 0 })
        {
            outputs = [.. inputs.Select(input => DefaultOut(input, suffix))];
        }
        else if (given.Length != inputs.Count)
        {
            consoleHost.WriteError($"[{verb}] -o is given once for each input ({inputs.Count}), or not at all; got {given.Length}.");
            outputs = null;
            return false;
        }
        else
        {
            outputs = [.. given.Select(Image.FitsOutputPath)];
        }

        // Two masters' results in one file is one of them lost: the second written over the first without a word.
        if (NamedTwice(outputs) is { } twice)
        {
            consoleHost.WriteError($"[{verb}] {twice} is named twice among the outputs: each master's result needs a file of its own.");
            outputs = null;
            return false;
        }

        return true;
    }

    // The first file named twice among a verb's outputs, as the file system tells files apart; null when each is its own.
    internal static string? NamedTwice(IEnumerable<string> files)
    {
        // Windows and macOS fold the case of a file's name by default, Linux does not.
        var seen = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            if (!seen.Add(Path.GetFullPath(file)))
            {
                return file;
            }
        }

        return null;
    }

    // -o names the output of a step with one input; with several each goes beside its input.
    private static string StepOutput(string input, string suffix, string? output, int inputs)
        => output is not null && inputs == 1 ? Image.FitsOutputPath(output) : DefaultOut(input, suffix);

    // Core protection is on unless --no-protect-cores; --protect-cores is a no-op kept for old command lines; both is an error.
    internal static bool TryResolveCoreProtection(bool noProtect, bool protect, out ExtendedCoreMask.Options? options)
    {
        options = noProtect ? null : ExtendedCoreMask.Options.Default;
        return !(noProtect && protect);
    }

    // The stars go beside the STARLESS output, wherever -o put it: a _starless name becomes _stars, any other gains it.
    // It used to fall back to the input's folder whenever -o's name ended in _starless, so a master read from a store
    // had its stars written into that store (an Omega Cen session master, 2026-10-07).
    internal static string StarsOutput(string starlessPath)
    {
        var stem = StripExtension(starlessPath);
        return (stem.EndsWith("_starless", StringComparison.OrdinalIgnoreCase) ? stem[..^"_starless".Length] : stem) + "_stars.fits";
    }

    // On the image's own scale, never divided by its own peak: a step's results must still relate as its inputs did.
    private void WriteStep(Image image, string path, WCS? wcs, string verb)
    {
        image.WriteToFitsFile(path, wcs, SharpenPipeline.SwModifyHeader());
        consoleHost.WriteScrollable($"[{verb}] wrote {path}");
    }
}

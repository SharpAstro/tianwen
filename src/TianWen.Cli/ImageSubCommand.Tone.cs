using System.CommandLine;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.Cli;

/// <summary>The verbs that change how an image looks, and the one that puts two together. Each calls its operation's routine.</summary>
internal sealed partial class ImageSubCommand
{
    private const string StretchedInput = "A stretched FITS image (image stretch). A linear one is taken too, and the step says it is linear.";

    // -------- tianwen image saturate -----------------------------------

    private Command BuildSaturateCommand()
    {
        var inputArg = new Argument<string>("input") { Description = StretchedInput };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <input>_saturated.fits." };
        var amountOpt = new Option<float>("--amount")
        {
            Description = $"How strong the colours are made: 1 leaves them, 2 doubles them, 0 makes the image grey. At most {SaturateOperation.MaxAmount}.",
            DefaultValueFactory = static _ => new SaturateSettings().Amount,
        };
        var everywhereOpt = new Option<bool>("--everywhere") { Description = "Change the sky and the star cores too. Without it they keep their colour, as in the viewer's Tone popover, so the sky's colour noise stays as it is." };
        var cmd = new Command("saturate", "Make the colours of an image stronger or weaker about each pixel's own brightness.")
        {
            Arguments = { inputArg },
            Options = { outputOpt, amountOpt, everywhereOpt },
        };
        var saturate = new SaturateOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            var input = parseResult.Required(inputArg);
            var settings = new SaturateSettings { Amount = parseResult.GetValue(amountOpt), Everywhere = parseResult.GetValue(everywhereOpt) };
            return await RunStepAsync("saturate", saturate, settings, [input], StepOutput(input, "_saturated", parseResult.GetValue(outputOpt), 1), ct);
        });
        return cmd;
    }

    // -------- tianwen image palette ------------------------------------

    private Command BuildPaletteCommand()
    {
        var inputArg = new Argument<string>("input") { Description = "A FITS image stretched with each colour by itself (image stretch). A linear one is taken too, and the step says it is linear." };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <input>_<palette>.fits." };
        var paletteOpt = new Option<LinePalette>("--palette")
        {
            Description = "The colours of the two lines: " + PictureColoursOption.Palettes + ".",
            DefaultValueFactory = static _ => new PaletteSettings().Palette,
        };
        var cmd = new Command("palette", "Colour a picture taken through a hydrogen and oxygen filter by a palette of those two lines. A look, not a measurement. Before it come image separate-lines on "
            + "the linear picture, image stretch and image normalize-lines; image render --colours <palette> draws all four at once.")
        {
            Arguments = { inputArg },
            Options = { outputOpt, paletteOpt },
        };
        var palette = new PaletteOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            var input = parseResult.Required(inputArg);
            var settings = new PaletteSettings { Palette = parseResult.GetValue(paletteOpt) };
            return await RunStepAsync("palette", palette, settings, [input], StepOutput(input, $"_{settings.Palette.ToString().ToLowerInvariant()}", parseResult.GetValue(outputOpt), 1), ct);
        });
        return cmd;
    }

    // -------- tianwen image compress-highlights ------------------------

    private Command BuildCompressHighlightsCommand()
    {
        var inputArg = new Argument<string>("input") { Description = StretchedInput };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <input>_highlights.fits." };
        var amountOpt = new Option<double>("--amount")
        {
            Description = "How far the brightest parts come down, above 0: at 1, white ends halfway between the knee and white.",
            DefaultValueFactory = static _ => new CompressHighlightsSettings().Amount,
        };
        var kneeOpt = new Option<double>("--knee")
        {
            Description = "Where it starts, above 0 and below 1: everything darker stays as it is.",
            DefaultValueFactory = static _ => new CompressHighlightsSettings().Knee,
        };
        var cmd = new Command("compress-highlights", "Bring the brightest parts of an image down softly, so a bright core shows its detail.")
        {
            Arguments = { inputArg },
            Options = { outputOpt, amountOpt, kneeOpt },
        };
        var compress = new CompressHighlightsOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            var input = parseResult.Required(inputArg);
            var settings = new CompressHighlightsSettings { Amount = parseResult.GetValue(amountOpt), Knee = parseResult.GetValue(kneeOpt) };
            return await RunStepAsync("compress-highlights", compress, settings, [input], StepOutput(input, "_highlights", parseResult.GetValue(outputOpt), 1), ct);
        });
        return cmd;
    }

    // -------- tianwen image reduce-background --------------------------

    private Command BuildReduceBackgroundCommand()
    {
        var inputArg = new Argument<string>("input") { Description = StretchedInput };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <input>_darksky.fits." };
        var keepOpt = new Option<double>("--keep")
        {
            Description = "The share of its brightness the sky keeps, above 0 and below 1: 0.36 brings a sky at 0.25 of white down to 0.09.",
            DefaultValueFactory = static _ => new ReduceBackgroundSettings().Keep,
        };
        var skyOpt = new Option<double?>("--sky") { Description = "How bright the sky is now, above 0 and below 0.5 of white. Default: the brightness most pixels have." };
        var cmd = new Command("reduce-background", "Make the sky of an image darker and leave what is brighter than the middle about where it is. To take a gradient out, use image flatten.")
        {
            Arguments = { inputArg },
            Options = { outputOpt, keepOpt, skyOpt },
        };
        var reduce = new ReduceBackgroundOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            var input = parseResult.Required(inputArg);
            var settings = new ReduceBackgroundSettings { Keep = parseResult.GetValue(keepOpt), Sky = parseResult.GetValue(skyOpt) };
            return await RunStepAsync("reduce-background", reduce, settings, [input], StepOutput(input, "_darksky", parseResult.GetValue(outputOpt), 1), ct);
        });
        return cmd;
    }

    // -------- tianwen image darken-dust --------------------------------

    private Command BuildDarkenDustCommand()
    {
        var inputArg = new Argument<string>("input") { Description = StretchedInput };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <input>_dust.fits." };
        var amountOpt = new Option<float>("--amount")
        {
            Description = $"How much deeper the dark structures get, above 0 and at most {DarkenDustOperation.MaxAmount}: 1 makes a dust lane about twice as deep, 0.5 half as much.",
            DefaultValueFactory = static _ => new DarkenDustSettings().Amount,
        };
        var widestOpt = new Option<int?>("--widest") { Description = "The widest dark structure that is made darker, in pixels; one a quarter as wide or less counts in full. Default: a sixth of the image's shorter side." };
        var cmd = new Command("darken-dust", "Make dust lanes before a nebula and dark clouds before a field of stars darker, and leave the sky beside bright things alone. It works with the stars "
            + "in the image too, best between image remove-stars and image add-stars.")
        {
            Arguments = { inputArg },
            Options = { outputOpt, amountOpt, widestOpt },
        };
        var darken = new DarkenDustOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            var input = parseResult.Required(inputArg);
            var settings = new DarkenDustSettings { Amount = parseResult.GetValue(amountOpt), Widest = parseResult.GetValue(widestOpt) };
            return await RunStepAsync("darken-dust", darken, settings, [input], StepOutput(input, "_dust", parseResult.GetValue(outputOpt), 1), ct);
        });
        return cmd;
    }

    // -------- tianwen image mix ----------------------------------------

    private Command BuildMixCommand()
    {
        var firstArg = new Argument<string>("image") { Description = "A FITS image." };
        var secondArg = new Argument<string>("with") { Description = "The second FITS image, of the same size and with the same channels, on the same scale." };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <image>_mixed.fits." };
        var formOpt = new Option<MixForm>("--form")
        {
            Description = "How they are put together: average, add, subtract (the second from the first, 0 where that is below 0), multiply, screen (light on light, "
                + "never past white) or unscreen (takes a screened image out again).",
            DefaultValueFactory = static _ => new MixSettings().Form,
        };
        var amountOpt = new Option<float?>("--amount") { Description = "How much of it, above 0 and at most 1. Default: all of it, or half and half for an average." };
        var cmd = new Command("mix", "Put two images together pixel by pixel by one named form. The first one's plate solution stays.")
        {
            Arguments = { firstArg, secondArg },
            Options = { outputOpt, formOpt, amountOpt },
        };
        var mix = new MixOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            var first = parseResult.Required(firstArg);
            var settings = new MixSettings { Form = parseResult.GetValue(formOpt), Amount = parseResult.GetValue(amountOpt) };
            return await RunStepAsync("mix", mix, settings, [first, parseResult.Required(secondArg)], StepOutput(first, "_mixed", parseResult.GetValue(outputOpt), 1), ct);
        });
        return cmd;
    }
}

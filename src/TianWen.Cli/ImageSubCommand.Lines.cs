using System.CommandLine;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.Cli;

// The steps of a picture taken through a filter for emission lines (docs/plans/narrowband-colour.md).
internal sealed partial class ImageSubCommand
{
    // -------- tianwen image separate-lines -----------------------------

    private Command BuildSeparateLinesCommand()
    {
        var inputArg = new Argument<string>("input")
        {
            Description = "A LINEAR colour FITS taken through a filter that passes hydrogen (or sulphur) and oxygen, with its white balance measured (tianwen stack measures it, "
                + "or image white-balance).",
        };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <input>_lines.fits." };
        var optionalOpt = new Option<bool>("--optional")
        {
            Description = "Where its lines cannot be told apart (a camera or a filter with no known curve, no white balance measured from its stars), write the picture as it is "
                + "and say why, rather than stop.",
        };
        var cmd = new Command("separate-lines", "Take the two lines of such a picture apart: a colour camera's green and blue see some of the hydrogen, its red a little of the "
            + "oxygen. White stars and the sky stay as they are. Run it before the stretch, and a palette (image palette) after it.")
        {
            Arguments = { inputArg },
            Options = { outputOpt, optionalOpt },
        };
        var separate = new SeparateLinesOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            var input = parseResult.Required(inputArg);
            var settings = new SeparateLinesSettings { Optional = parseResult.GetValue(optionalOpt) };
            return await RunStepAsync("separate-lines", separate, settings, [input], StepOutput(input, "_lines", parseResult.GetValue(outputOpt), 1), ct);
        });
        return cmd;
    }

    // -------- tianwen image normalize-lines ----------------------------

    private Command BuildNormalizeLinesCommand()
    {
        var inputArg = new Argument<string>("input") { Description = StretchedInput };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <input>_normalized.fits." };
        var strengthOpt = new Option<double>("--strength")
        {
            Description = "How far the other lines are brought to hydrogen's brightness, above 0 and at most 1: 0.5 is halfway.",
            DefaultValueFactory = static _ => new NormalizeLinesSettings().Strength,
        };
        var hydrogenOpt = new Option<ColourChannel>("--hydrogen")
        {
            Description = "The colour that holds hydrogen: red behind a colour camera's filter, green in a made-up SHO.",
            DefaultValueFactory = static _ => new NormalizeLinesSettings().Hydrogen,
        };
        var cmd = new Command("normalize-lines", "Make oxygen (and sulphur) as bright as hydrogen in a stretched picture, by a curve for each line, so that a palette shows them all. "
            + "A look, not a measurement. The way of Bill Blanshan's and Mike Cranfield's NarrowbandNormalization.")
        {
            Arguments = { inputArg },
            Options = { outputOpt, strengthOpt, hydrogenOpt },
        };
        var normalize = new NormalizeLinesOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            var input = parseResult.Required(inputArg);
            var settings = new NormalizeLinesSettings { Strength = parseResult.GetValue(strengthOpt), Hydrogen = parseResult.GetValue(hydrogenOpt) };
            return await RunStepAsync("normalize-lines", normalize, settings, [input], StepOutput(input, "_normalized", parseResult.GetValue(outputOpt), 1), ct);
        });
        return cmd;
    }
}

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.CommandLine;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using nom.tam.fits;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;
using TianWen.UI.Abstractions;

namespace TianWen.Cli;

/// <summary>
/// The verbs about an image as a file: what its header says, how its values are spread, its colours from a raw mosaic, its size and
/// its format. Each calls one routine of the library and says what it did.
/// </summary>
internal sealed partial class ImageSubCommand
{
    private const int TextBins = 32;
    private const int PictureBins = 256;
    private const int MaxBins = 1024;

    // -------- tianwen image info ---------------------------------------

    private Command BuildInfoCommand()
    {
        var inputArg = new Argument<string>("input") { Description = "A FITS file; .fz and .gz are read too." };
        var cmd = new Command("info", "Print a FITS file's headers: what each part of the file holds, then its cards in the file's order.")
        {
            Arguments = { inputArg },
        };
        cmd.SetAction(parseResult =>
        {
            var input = parseResult.Required(inputArg);
            if (!File.Exists(input))
            {
                consoleHost.WriteError($"Input not found: {input}");
                return 1;
            }

            if (!Image.IsFitsPath(input))
            {
                consoleHost.WriteError($"[info] {input} is not a FITS file, so it has no header to print.");
                return 1;
            }

            ImmutableArray<FitsHeaderPart> parts;
            try
            {
                parts = FitsHeaderListing.Read(input);
            }
            catch (Exception ex) when (ex is FitsException or IOException or InvalidDataException)
            {
                consoleHost.WriteError($"[info] {input} could not be read as FITS: {ex.Message}");
                return 2;
            }

            if (parts.IsEmpty)
            {
                consoleHost.WriteError($"[info] {input} holds no FITS header.");
                return 2;
            }

            foreach (var part in parts)
            {
                consoleHost.WriteScrollable($"[info] part {part.Index}: {part.Holds}");
                foreach (var card in part.Cards)
                {
                    consoleHost.WriteScrollable(card);
                }
            }

            return 0;
        });
        return cmd;
    }

    // -------- tianwen image histogram ----------------------------------

    private Command BuildHistogramCommand()
    {
        var inputArg = new Argument<string>("input") { Description = "An image: FITS, TIFF, Canon raw, PNG, JPEG, EXR, JPEG XR or JPEG XL." };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Write the histogram as a picture to this .png, in place of printing it as text." };
        var binsOpt = new Option<int?>("--bins") { Description = $"How many bins to count into at most, 2 to {MaxBins}. Default: {TextBins} as text, {PictureBins} in a picture." };
        var fullOpt = new Option<bool>("--full") { Description = "From 0 to 1, or to the peak of an image in ADU. By default only the values nearly all pixels have are shown, since a linear image crowds them into the first hundredth of its range." };
        var logOpt = new Option<bool>("--log") { Description = "Draw the counts by their logarithm, so the few bright pixels show beside the many of the sky." };
        var cmd = new Command("histogram", "Show how an image's pixel values are spread, each colour by itself, as text or as a PNG. A raw colour mosaic is counted per colour.")
        {
            Arguments = { inputArg },
            Options = { outputOpt, binsOpt, fullOpt, logOpt },
        };
        cmd.SetAction(async (parseResult, ct) =>
        {
            var input = parseResult.Required(inputArg);
            var output = parseResult.GetValue(outputOpt);
            if (output is not null && !string.Equals(Path.GetExtension(output), ".png", StringComparison.OrdinalIgnoreCase))
            {
                consoleHost.WriteError($"[histogram] the picture is a PNG, so --output ends in .png, not '{Path.GetFileName(output)}'.");
                return 1;
            }

            var bins = parseResult.GetValue(binsOpt) ?? (output is null ? TextBins : PictureBins);
            if (bins is < 2 or > MaxBins)
            {
                consoleHost.WriteError($"[histogram] --bins is 2 to {MaxBins}, not {bins}.");
                return 1;
            }

            if (ReadAnyImage("histogram", input) is not { } read)
            {
                return 1;
            }

            var image = read.Image;
            var view = ImageHistogramView.Of(image, bins, parseResult.GetValue(fullOpt));
            var log = parseResult.GetValue(logOpt);
            if (output is not null)
            {
                await ImageHistogramReport.WritePngAsync(view, Path.GetFileName(input), output, log, ct);
                consoleHost.WriteScrollable($"[histogram] wrote {output}");
                return 0;
            }

            consoleHost.WriteScrollable($"[histogram] {Path.GetFileName(input)}: {image.Width}x{image.Height}, shown from {ImageHistogramReport.Value(view.From, view)} to "
                + $"{ImageHistogramReport.Value(view.To, view)}, counted up to {ImageHistogramReport.Value(view.Top, view)}");
            foreach (var channel in view.Channels)
            {
                consoleHost.WriteScrollable($"[histogram] {ImageHistogramReport.Words(channel, view)}");
            }
            foreach (var line in HistogramLines(view, log))
            {
                consoleHost.WriteScrollable(line);
            }
            return 0;
        });
        return cmd;
    }

    // A row a bin: the value it starts at, then a bar for each colour, the longest one its colour's fullest bin. A bin with
    // any pixel in it shows at least one mark.
    internal static IEnumerable<string> HistogramLines(ImageHistogramView view, bool log)
    {
        const int Bar = 24;
        var values = Enumerable.Range(0, view.BinCount)
            .Select(bin => ImageHistogramReport.Value(view.From + ((view.To - view.From) * bin / view.BinCount), view)).ToArray();
        var wide = Math.Max("from".Length, values.Max(static value => value.Length));
        var peaks = view.Channels.Select(static channel => Math.Max(1, channel.Counts.Max())).ToArray();

        yield return "from".PadLeft(wide) + string.Concat(view.Channels.Select(static channel => "  " + channel.Name.PadRight(Bar))).TrimEnd();
        for (var bin = 0; bin < view.BinCount; bin++)
        {
            var line = new StringBuilder(values[bin].PadLeft(wide));
            for (var c = 0; c < view.Channels.Length; c++)
            {
                var count = view.Channels[c].Counts[bin];
                var share = log ? Math.Log(1 + count) / Math.Log(1 + peaks[c]) : (double)count / peaks[c];
                line.Append("  ").Append(new string('#', count == 0 ? 0 : Math.Max(1, (int)Math.Round(share * Bar))).PadRight(Bar));
            }
            yield return line.ToString().TrimEnd();
        }
    }

    // -------- tianwen image debayer ------------------------------------

    private Command BuildDebayerCommand()
    {
        var inputArg = new Argument<string>("input") { Description = "A raw colour frame: a FITS file with a Bayer pattern, or a Canon CR2 or CR3." };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <input>_debayered.fits." };
        var algorithmOpt = new Option<string>("--algorithm")
        {
            Description = "How the two missing colours of each pixel are found: auto (VNG, as the viewer picks for a still), VNG, AHD, MHC, MHCHeld (no "
                + "dark pixels round small stars), or mono, which averages each 2x2 block into one grey plane.",
            DefaultValueFactory = static _ => "auto",
        };
        var cmd = new Command("debayer", "Turn a raw colour mosaic into a red, green and blue image of the same size, on the frame's own scale. Its plate solution, if it has one, stays.")
        {
            Arguments = { inputArg },
            Options = { outputOpt, algorithmOpt },
        };
        cmd.SetAction(async (parseResult, ct) =>
        {
            var input = parseResult.Required(inputArg);
            if (DebayerNamed(parseResult.GetValue(algorithmOpt)) is not { } chosen)
            {
                consoleHost.WriteError($"[debayer] --algorithm is auto, VNG, AHD, MHC, MHCHeld or mono, not '{parseResult.GetValue(algorithmOpt)}'.");
                return 1;
            }

            if (ReadAnyImage("debayer", input) is not { } read)
            {
                return 1;
            }

            var (image, wcs) = read;
            if (!image.IsCfaMosaic)
            {
                consoleHost.WriteError($"[debayer] {input} is not a raw colour mosaic: "
                    + (image.ChannelCount >= 3 ? "it has its colours already." : "it is one grey plane with no Bayer pattern in its header."));
                return 2;
            }

            var algorithm = chosen.ResolveAuto(image);
            // The file states the peak it holds, which a demosaic can lift above the raw frame's.
            var colour = (await image.DebayerAsync(algorithm, normalizeToUnit: false, logger, ct)).WithObservedRange();
            consoleHost.WriteScrollable($"[debayer] {Path.GetFileName(input)}: {image.Width}x{image.Height}, {algorithm.DisplayName}");
            WriteStep(colour, StepOutput(input, "_debayered", parseResult.GetValue(outputOpt), 1),
                // A mono pixel (y, x) is the mean of the mosaic quad centred at (y + 0.5, x + 0.5), so its sky is the mosaic's half a pixel on.
                algorithm == DebayerAlgorithm.BilinearMono ? wcs?.TranslatedBy(Image.BilinearMonoGridOffset, Image.BilinearMonoGridOffset) : wcs, "debayer");
            return 0;
        });
        return cmd;
    }

    // A demosaic by the name --stack-debayer has for it, whatever its case; null for none, a number or anything else.
    private static DebayerAlgorithm? DebayerNamed(string? name) => name?.ToLowerInvariant() switch
    {
        "auto" => DebayerAlgorithm.Auto,
        "vng" => DebayerAlgorithm.VNG,
        "ahd" => DebayerAlgorithm.AHD,
        "mhc" => DebayerAlgorithm.MHC,
        "mhcheld" => DebayerAlgorithm.MHCHeld,
        "mono" or "bilinearmono" => DebayerAlgorithm.BilinearMono,
        _ => null,
    };

    // -------- tianwen image resize -------------------------------------

    private Command BuildResizeCommand()
    {
        var inputArg = new Argument<string>("input") { Description = "A FITS image. Autocrop a stacked master first (image autocrop): its empty edge would come out as a line of half-lit pixels." };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <input>_resized.fits." };
        var scaleOpt = new Option<double>("--scale") { Description = $"The new size as a share of the old: 0.5 is half as wide and half as high. At most {ResizeOperation.MaxEnlargement}." };
        var widthOpt = new Option<int>("--width") { Description = "The new width in pixels; the height follows." };
        var heightOpt = new Option<int>("--height") { Description = "The new height in pixels; the width follows." };
        var binOpt = new Option<int>("--bin") { Description = "Average every block of this many by this many pixels into one, as a camera bins; columns and rows that do not fill a block are dropped." };
        var cmd = new Command("resize", "Make an image smaller, by averaging, or larger, and write its plate solution and pixel scale to match. "
            + "Give one of --scale, --width, --height and --bin; the proportions are always kept.")
        {
            Arguments = { inputArg },
            Options = { outputOpt, scaleOpt, widthOpt, heightOpt, binOpt },
        };
        var resize = new ResizeOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            var input = parseResult.Required(inputArg);
            var settings = new ResizeSettings
            {
                Scale = parseResult.GetValue(scaleOpt),
                Width = parseResult.GetValue(widthOpt),
                Height = parseResult.GetValue(heightOpt),
                Bin = parseResult.GetValue(binOpt),
            };
            return await RunStepAsync("resize", resize, settings, [input], StepOutput(input, "_resized", parseResult.GetValue(outputOpt), 1), ct);
        });
        return cmd;
    }

    // -------- tianwen image rotate -------------------------------------

    private Command BuildRotateCommand()
    {
        var inputArg = new Argument<string>("input") { Description = "A FITS image. Autocrop a stacked master first (image autocrop) unless you turn it by a multiple of 90 degrees: its empty edge would come out as a line of half-lit pixels." };
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output FITS. Default: <input>_rotated.fits." };
        var angleOpt = new Option<double>("--angle") { Description = "How far to turn, in degrees clockwise; a negative number turns the other way. Multiples of 90 keep every pixel as it was; another angle resamples and leaves empty corners." };
        var flipOpt = new Option<ImageFlip>("--flip") { Description = "Mirror the image before it is turned: horizontal swaps left and right, vertical swaps top and bottom." };
        var northUpOpt = new Option<bool>("--north-up") { Description = "Turn the image so north is up, in place of --angle. It needs a plate solution (tianwen solve)." };
        var cmd = new Command("rotate", "Turn or mirror an image, or turn it so north is up, and write its plate solution to match.")
        {
            Arguments = { inputArg },
            Options = { outputOpt, angleOpt, flipOpt, northUpOpt },
        };
        var rotate = new RotateOperation();
        cmd.SetAction(async (parseResult, ct) =>
        {
            var input = parseResult.Required(inputArg);
            var settings = new RotateSettings
            {
                Angle = parseResult.GetValue(angleOpt),
                Flip = parseResult.GetValue(flipOpt),
                NorthUp = parseResult.GetValue(northUpOpt),
            };
            return await RunStepAsync("rotate", rotate, settings, [input], StepOutput(input, "_rotated", parseResult.GetValue(outputOpt), 1), ct);
        });
        return cmd;
    }

    // -------- tianwen image convert ------------------------------------

    private Command BuildConvertCommand()
    {
        var inputArg = new Argument<string>("input") { Description = "An image: FITS, TIFF, Canon raw, PNG, JPEG, EXR, JPEG XR or JPEG XL." };
        var formatArg = new Argument<string>("format") { Description = "fits (the values as they are), tiff (32-bit float), png (16-bit) or jpg." };
        formatArg.AcceptOnlyFromAmong("fits", "tiff", "png", "jpg");
        var outputOpt = new Option<string?>("--output", "-o") { Description = "Output file. Default: the input's name with the format's ending." };
        var cmd = new Command("convert", "Write an image in another file format, its pixel values unchanged: nothing is stretched, so a linear image comes out dark as a PNG or a JPEG "
            + "(`image render` makes the picture to look at). Values are put on 0 to 1 for a TIFF, a PNG and a JPEG, and a raw colour mosaic is debayered for them (VNG); "
            + "a FITS keeps both. Of a FITS file with several images the first is converted.")
        {
            Arguments = { inputArg, formatArg },
            Options = { outputOpt },
        };
        cmd.SetAction(async (parseResult, ct) =>
        {
            var input = parseResult.Required(inputArg);
            var format = parseResult.Required(formatArg);
            var dst = parseResult.GetValue(outputOpt) ?? ReplaceExtension(input, "." + (format == "tiff" ? "tif" : format));
            if (FormatOf(dst) != format)
            {
                consoleHost.WriteError($"[convert] --output '{Path.GetFileName(dst)}' does not end as a {format} file does.");
                return 1;
            }

            if (string.Equals(Path.GetFullPath(dst), Path.GetFullPath(input), StringComparison.OrdinalIgnoreCase))
            {
                consoleHost.WriteError($"[convert] {input} is a {format} file already; name another with --output to write a copy.");
                return 1;
            }

            if (ReadAnyImage("convert", input) is not { } read)
            {
                return 1;
            }

            var (image, wcs) = read;
            switch (format)
            {
                case "fits":
                    image.WriteToFitsFile(dst, wcs);
                    break;
                case "tiff":
                    await image.WriteTiffAsync(dst, cancellationToken: ct);
                    break;
                default:
                    var unit = image.ScaleFloatValuesToUnit();
                    await DisplayRasterExport.WriteAsync(unit, dst, format == "png" ? DisplayRasterFormat.Png16 : DisplayRasterFormat.Jpeg, AsTheyAre, cancellationToken: ct);
                    if (!Image.DetectPreStretched(unit))
                    {
                        consoleHost.WriteScrollable("[convert] the image is linear, so it looks dark; `image render` stretches it into a picture.");
                    }
                    break;
            }

            consoleHost.WriteScrollable($"[convert] {Path.GetFileName(input)}: {image.Width}x{image.Height}, {image.ChannelCount} channel{(image.ChannelCount == 1 ? "" : "s")} -> {dst}");
            if (format == "fits" && Image.IsFitsPath(input) && CardsLeftOut(input, dst) is { Count: > 0 } left)
            {
                consoleHost.WriteScrollable($"[convert] header cards not carried over: {string.Join(", ", left)}");
            }
            return 0;
        });
        return cmd;
    }

    // No stretch: each value is its own place between black and white.
    private static readonly StretchUniforms AsTheyAre = new(StretchMode.None, NormFactor: 1f, Pedestal: default, Shadows: default,
        Midtones: (0.5f, 0.5f, 0.5f), Highlights: (1f, 1f, 1f), Rescale: (1f, 1f, 1f));

    private static string? FormatOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".fits" or ".fit" or ".fts" => "fits",
        ".tif" or ".tiff" => "tiff",
        ".png" => "png",
        ".jpg" or ".jpeg" => "jpg",
        _ => null,
    };

    // The keywords of the input's image that the written file does not have: a FITS written here holds what TianWen reads of a header.
    private static List<string> CardsLeftOut(string input, string output)
    {
        var written = Keywords(output).ToHashSet(StringComparer.Ordinal);
        // How the samples are stored is the file's own business, and the two may differ.
        written.UnionWith(["", "SIMPLE", "XTENSION", "EXTEND", "PCOUNT", "GCOUNT", "GROUPS", "BZERO", "BSCALE", "CHECKSUM", "DATASUM", "END"]);
        return [.. Keywords(input).Where(keyword => !written.Contains(keyword)).Distinct()];

        static IEnumerable<string> Keywords(string path)
            => (FitsHeaderListing.Read(path).FirstOrDefault(static part => part.Holds.StartsWith("image", StringComparison.Ordinal))?.Cards ?? [])
                .Select(static card => card[..Math.Min(8, card.Length)].TrimEnd());
    }

    // Any image the library reads, or null with the reason said.
    private (Image Image, TianWen.Lib.Astrometry.WCS? Wcs)? ReadAnyImage(string verb, string input)
    {
        if (!File.Exists(input))
        {
            consoleHost.WriteError($"Input not found: {input}");
            return null;
        }

        if (!Image.TryReadImageFile(input, out var image, out var wcs))
        {
            consoleHost.WriteError($"[{verb}] {input} could not be read as an image.");
            return null;
        }

        return (image, wcs);
    }
}

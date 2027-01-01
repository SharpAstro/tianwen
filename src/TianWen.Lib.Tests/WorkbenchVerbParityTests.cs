using System.Collections.Concurrent;
using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using TianWen.Cli;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.BackgroundExtraction;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A step of a project and its command-line verb are one routine (docs/plans/stacking-workbench.md, rules 1 and 3;
/// #1641): every step's printed command line is run through the real <c>tianwen image</c> command, and the file it
/// writes is the step's result to the byte. So what a project made can be made again from a terminal, and a bug
/// report can carry the lines.
/// </summary>
public sealed class WorkbenchVerbParityTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    /// <summary>An enhancer that scales what it is handed: the same answer for the same input, which is all a step and
    /// its verb need to be held to one another.</summary>
    private sealed class ScalingEnhancer(string name, float factor) : IStarRemover, IImageDeblurrer, IDenoiseEnhancer
    {
        public string Name => name;

        /// <summary>As TianWen's own removers do: a giant star is taken out of what it is handed.</summary>
        public bool TakesGiantStep => true;

        /// <summary>The channel count of every image this stand-in was handed: what tells one colour image from three mono planes.</summary>
        public ConcurrentQueue<int> ChannelsSeen { get; } = new();

        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
        {
            var (channels, width, height) = input.Shape;
            ChannelsSeen.Enqueue(channels);
            var planes = new float[channels][,];
            for (var c = 0; c < channels; c++)
            {
                var source = input.GetChannelSpan(c);
                var plane = new float[height, width];
                for (var y = 0; y < height; y++)
                {
                    for (var x = 0; x < width; x++)
                    {
                        plane[y, x] = source[(y * width) + x] * factor;
                    }
                }

                planes[c] = plane;
            }

            return Task.FromResult(new Image(planes, BitDepth.Float32, 1f, 0f, 0f, input.ImageMeta));
        }
    }

    private static readonly ScalingEnhancer Remover = new("Test/Remover", 0.5f);
    private static readonly ScalingEnhancer Deblurrer = new("Test/Deblurrer", 0.9f);
    private static readonly ScalingEnhancer Denoiser = new("Test/Denoiser", 0.8f);

    private static OperationCatalog Catalog() => new(
    [
        new MatchPsfOperation(),
        new DeblurOperation(Deblurrer),
        new DenoiseOperation(Denoiser),
        new DenoiseColourOperation(Denoiser),
        new RemoveStarsOperation(Remover),
        new CombineOperation(Remover, Deblurrer, Denoiser),
        new CropOperation(),
        new LinearFitOperation(),
        new GradientOperation(new ClassicalBackgroundExtractor(), Substitute.For<IGradientCorrector>()),
        new AlignOperation(),
        new ContinuumOperation(),
        new AddLineOperation(),
        new LuminanceOperation(),
        new LrgbOperation(),
        new AddStarsOperation(),
        new RemoveGiantsOperation(),
        new FillDigsOperation(),
        new ProtectCoresOperation(),
        new ScnrOperation(),
        new ResizeOperation(),
        new RotateOperation(),
        new SaturateOperation(),
        new CompressHighlightsOperation(),
        new ReduceBackgroundOperation(),
        new DarkenDustOperation(),
        new SeparateLinesOperation(),
        new NormalizeLinesOperation(),
        new PaletteOperation(),
        new MixOperation(),
        new WhiteBalanceOperation(),
        new StretchOperation(),
        new BlendOperation(),
    ]);

    // The real image command over the classical extractor, with what it said.
    private static (Command Command, List<string> Said) ImageCommand()
    {
        var said = new List<string>();
        var host = Substitute.For<IConsoleHost>();
        host.When(h => h.WriteScrollable(Arg.Any<string>(), Arg.Any<bool>())).Do(call => said.Add(call.Arg<string>()));
        host.When(h => h.WriteError(Arg.Any<string>())).Do(call => said.Add("error: " + call.Arg<string>()));
        var command = new ImageSubCommand(
            host,
            new SharpenPipeline(),
            Remover,
            Substitute.For<IGradientCorrector>(),
            new ClassicalBackgroundExtractor(),
            new MasterPreviewRenderer(catalogDb: null, NullLogger.Instance),
            Deblurrer,
            Denoiser).Build();
        return (command, said);
    }

    /// <summary>
    /// Runs every step's command line, in order, through the real verbs: each writes the files its line names, beside
    /// the project and outside its store, and a later line that takes an earlier step's stored result is handed the file that step's
    /// verb wrote. So the chain is verbs only. The name of a file a line writes is given without its ending, which every verb puts after it
    /// (<see cref="Image.FitsOutputPath"/>); lines run as they stand in
    /// <see cref="TheLinesAStatusGivesBeforeAnythingRanMakeTheRunsFilesWhenRunOneAfterAnother"/>.
    /// </summary>
    /// <returns>For the place each result has in the store (or would have, for one the store does not keep), the file its verb wrote.</returns>
    private async Task<Dictionary<string, string>> ReplayThroughTheVerbsAsync(WorkbenchReport report, string folder, CancellationToken ct)
    {
        var (image, said) = ImageCommand();
        var store = Path.Combine(folder, StepStore.FolderName) + Path.DirectorySeparatorChar;
        var written = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var step in report.Images.SelectMany(static each => each.Steps))
        {
            var line = step.CommandLine.ToArray();
            line[..2].ShouldBe([StepCommandLine.Program, "image"]);
            line.ShouldContain("-o", "every step's command line names its output with -o");
            for (var i = 2; i < line.Length; i++)
            {
                if (line[i].StartsWith(store, StringComparison.Ordinal))
                {
                    written.ShouldContainKey(line[i], "a line names a file of the store to read it, never to write it: a line run with another setting would replace a stored result");
                    line[i] = written[line[i]];
                }
            }

            // What it writes is named by its operation. (A crop of a crop also reads such a file, which is in here already.)
            var own = Path.Combine(folder, step.Operation + "-");
            var writes = new List<string>();
            for (var i = 2; i < line.Length; i++)
            {
                if (line[i].StartsWith(own, StringComparison.Ordinal) && !written.ContainsKey(InTheStore(line[i])))
                {
                    writes.Add(line[i]);
                    // Without an ending image align takes the name for the folder its results go into, as its help says.
                    line[i] = step.Operation == AlignOperation.Id ? line[i] : Path.ChangeExtension(line[i], null);
                }
            }

            output.WriteLine(StepCommandLine.Display(line));
            said.Clear();
            var exit = await image.Parse(line[2..]).InvokeAsync(cancellationToken: ct);
            exit.ShouldBe(0, string.Join(Environment.NewLine, said));
            foreach (var file in writes)
            {
                File.Exists(file).ShouldBeTrue($"{step.Operation} writes a FITS file under a FITS file's name, whatever name it is given: {file}");
                written[InTheStore(file)] = file;
            }
        }

        return written;
    }

    // The place in the store of the result a file named by its operation holds.
    private static string InTheStore(string byHand)
    {
        var name = Path.GetFileName(byHand);
        return Path.Combine(Path.GetDirectoryName(byHand).ShouldNotBeNull(), StepStore.FolderName, name[(name.LastIndexOf('-') + 1)..]);
    }

    // The place in the store of what a step's own command line writes.
    private static string NamedOutput(StepReport step) => InTheStore(step.CommandLine[step.CommandLine.IndexOf("-o") + 1]);

    private static void ShouldBeTheSameFile(string actual, string expected, string what)
    {
        var (a, e) = (File.ReadAllBytes(actual), File.ReadAllBytes(expected));
        var at = a.AsSpan().CommonPrefixLength(e);
        if (at == a.Length && at == e.Length)
        {
            return;
        }

        // A FITS header is 80-character cards, so the card holding the first difference says what differs.
        var card = at / 80 * 80;
        string Card(byte[] bytes) => card + 80 <= bytes.Length ? Encoding.ASCII.GetString(bytes, card, 80).TrimEnd() : "(past its end)";
        Assert.Fail($"{what}: the step's file and the verb's differ at byte {at} (lengths {a.Length} and {e.Length}). "
            + $"The 80 bytes there read '{Card(a)}' in the step's and '{Card(e)}' in the verb's.");
    }

    [Fact(Timeout = 300_000)]
    public async Task EveryStepsResultIsTheFileItsVerbWrites()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("parity-").FullName;
        var green = WorkbenchFixtures.WriteMaster(folder, "green", WorkbenchFixtures.Master(seed: 1));
        var red = WorkbenchFixtures.WriteMaster(folder, "red", WorkbenchFixtures.Master(seed: 2, gain: 0.5f));
        JsonObject Rectangle() => new() { ["x"] = 16, ["y"] = 8, ["width"] = 200, ["height"] = 160 };
        // An image another takes is listed before it, so the lines replay in an order a terminal could run them in.
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            // A linear fit of two crops: both of its inputs are derived, handed over in memory.
            WorkbenchFixtures.Picture("green", green, WorkbenchFixtures.Edit(CropOperation.Id, Rectangle())),
            WorkbenchFixtures.Picture("red", red, WorkbenchFixtures.Edit(CropOperation.Id, Rectangle()), WorkbenchFixtures.Edit(LinearFitOperation.Id, null, "green")),
            // The same fit of two files, and one whose reference is a stored step's file.
            WorkbenchFixtures.Picture("green-file", green),
            WorkbenchFixtures.Picture("red-file", red, WorkbenchFixtures.Edit(LinearFitOperation.Id, new JsonObject { ["rejectHigh"] = 0.8 }, "green-file")),
            // A gradient fit of a file, and of a crop.
            WorkbenchFixtures.Picture("plain", green, WorkbenchFixtures.Edit(GradientOperation.Id, new JsonObject { ["backend"] = "classical" })),
            WorkbenchFixtures.Picture("cropped-flat", green,
                WorkbenchFixtures.Edit(CropOperation.Id, Rectangle()),
                WorkbenchFixtures.Edit(GradientOperation.Id, new JsonObject { ["backend"] = "classical", ["degree"] = 1, ["downsample"] = 2 })),
            WorkbenchFixtures.Picture("red-on-flat", red,
                WorkbenchFixtures.Edit(GradientOperation.Id, new JsonObject { ["backend"] = "classical" }),
                WorkbenchFixtures.Edit(LinearFitOperation.Id, null, "plain"))), ct);
        var runner = new WorkbenchRunner(Catalog());

        var report = await runner.RunAsync(folder, new WorkbenchRunOptions { Say = output.WriteLine }, ct);

        report.Succeeded.ShouldBeTrue(string.Join("; ", report.Images.SelectMany(static image => image.Steps).Select(static step => step.Message)));
        var verbs = await ReplayThroughTheVerbsAsync(report, folder, ct);
        var stored = 0;
        foreach (var image in report.Images)
        {
            foreach (var step in image.Steps)
            {
                if (step.Output is { } result)
                {
                    ShouldBeTheSameFile(result, verbs[NamedOutput(step)], $"{image.Name}, step {step.Index + 1} ({step.Operation})");
                    stored++;
                }
            }
        }

        stored.ShouldBe(6, "three linear fits and three gradient fits were stored and compared");

        // A crop has no file in the store. Written when asked for, it is the file image crop writes.
        var exported = await runner.RunAsync(folder, new WorkbenchRunOptions { Image = "green", ExportPath = Path.Combine(folder, "green-exported.fits") }, ct);
        var crop = exported.Images.Single(static image => image.Name == "green").Steps[0];
        crop.State.ShouldBe(StepState.Derived);
        ShouldBeTheSameFile(exported.Exported.ShouldNotBeNull(exported.Refusal), verbs[NamedOutput(crop)], "the exported crop");

        // A stored result exported is that result.
        var fit = await runner.RunAsync(folder, new WorkbenchRunOptions { Image = "red", ExportPath = Path.Combine(folder, "red-exported.fits") }, ct);
        ShouldBeTheSameFile(fit.Exported.ShouldNotBeNull(fit.Refusal), fit.Images.Single(static image => image.Name == "red").Steps[1].Output.ShouldNotBeNull(), "the exported fit");
    }

    [Fact(Timeout = 300_000)]
    public async Task TheLinesAStatusGivesBeforeAnythingRanMakeTheRunsFilesWhenRunOneAfterAnother()
    {
        // A person takes a project's lines into a terminal and runs them in order. Each later line has to name the file the one before it wrote: what the
        // store will hold is not there, and a line that names it stops at "not a readable FITS image".
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("parity-planned-").FullName;
        var green = WorkbenchFixtures.WriteMaster(folder, "green", WorkbenchFixtures.Master(seed: 1));
        var red = WorkbenchFixtures.WriteMaster(folder, "red", WorkbenchFixtures.Master(seed: 2, gain: 0.5f));
        JsonObject Rectangle() => new() { ["x"] = 16, ["y"] = 8, ["width"] = 200, ["height"] = 160 };
        JsonObject Classical() => new() { ["backend"] = "classical" };
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("green", green, WorkbenchFixtures.Edit(CropOperation.Id, Rectangle()), WorkbenchFixtures.Edit(GradientOperation.Id, Classical())),
            WorkbenchFixtures.Picture("red", red, WorkbenchFixtures.Edit(CropOperation.Id, Rectangle()), WorkbenchFixtures.Edit(GradientOperation.Id, Classical()),
                WorkbenchFixtures.Edit(LinearFitOperation.Id, null, "green"))), ct);
        var runner = new WorkbenchRunner(Catalog());
        var planned = (await runner.StatusAsync(folder, cancellationToken: ct)).Images.SelectMany(static each => each.Steps).ToArray();
        var (image, said) = ImageCommand();
        foreach (var step in planned)
        {
            output.WriteLine(StepCommandLine.Display(step.CommandLine));
            said.Clear();
            (await image.Parse([.. step.CommandLine.Skip(2)]).InvokeAsync(cancellationToken: ct)).ShouldBe(0, string.Join(Environment.NewLine, said));
        }

        Directory.Exists(Path.Combine(folder, StepStore.FolderName)).ShouldBeFalse("nothing of the store was made by hand");
        var report = await runner.RunAsync(folder, cancellationToken: ct);

        var ran = report.Images.SelectMany(static each => each.Steps).ToArray();
        ran.Select(static step => step.Key).ShouldBe(planned.Select(static step => step.Key));
        var compared = 0;
        foreach (var (before, after) in planned.Zip(ran))
        {
            if (after.Output is { } stored)
            {
                ShouldBeTheSameFile(stored, before.CommandLine[before.CommandLine.IndexOf("-o") + 1], $"step {after.Index + 1} ({after.Operation})");
                compared++;
            }
        }

        compared.ShouldBe(3, "two gradient fits and the linear fit");
    }

    private const int FieldSize = 512;

    // One sky seen through another filter or on another night: the same stars, noise of its own.
    private static Image Field(int noiseSeed)
        => new([SyntheticStarFieldRenderer.Render(FieldSize, FieldSize, defocusSteps: 0, exposureSeconds: 10, skyBackground: 100, readNoise: 5,
            starCount: 250, seed: 5, noiseSeed: noiseSeed)], BitDepth.Float32, 65535f, 0f, 0f, new ImageMeta());

    // Three fields as one OSC colour image through a broadband filter the curves know, stating an SPCC balance that is not
    // in its pixels yet: what a stacked master states, and what the enhance (and the white-balance step) put in.
    private static Image StatingABalance(Image red, Image green, Image blue)
        => new([red.GetChannelArray(0), green.GetChannelArray(0), blue.GetChannelArray(0)], BitDepth.Float32,
            MathF.Max(red.MaxValue, MathF.Max(green.MaxValue, blue.MaxValue)), MathF.Min(red.MinValue, MathF.Min(green.MinValue, blue.MinValue)), 0f,
            new ImageMeta
            {
                Instrument = "SVBONY SV605CC",
                SensorType = SensorType.Color,
                Filter = Filter.FromName("Optolong L-Quad Enhance"),
                ColourCalibration = new ColourCalibration(1.52f, 1f, 1.78f, ColourCalibrationSource.Spcc),
            });

    private static string WriteField(string folder, string name, Image field)
    {
        var path = Path.Combine(folder, name + ".fits");
        field.WriteToFitsFile(path);
        return path;
    }

    /// <summary>
    /// The colour steps that take fixed images and give one result (#2465), each as an edit, each held to its verb's
    /// file. What the fields are does not matter here, only that a step and its verb make the same file from them.
    /// </summary>
    [Fact(Timeout = 600_000)]
    public async Task TheColourStepsAreTheFilesTheirVerbsWrite()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("parity-colour-").FullName;
        var red = WriteField(folder, "red", Field(noiseSeed: 1));
        var green = WriteField(folder, "green", Field(noiseSeed: 2));
        var blue = WriteField(folder, "blue", Field(noiseSeed: 3));
        var line = WriteField(folder, "ha", Field(noiseSeed: 4));
        // Another night of the same sky, turned and shifted.
        var turn = Matrix3x2.CreateRotation(3f * MathF.PI / 180f, new Vector2(FieldSize / 2f, FieldSize / 2f)) * Matrix3x2.CreateTranslation(14.5f, -9.25f);
        var moved = WriteField(folder, "moved", await Field(noiseSeed: 5).WarpToReferenceGridAsync(turn, FieldSize, FieldSize, ct));
        // A colour plate that states a broadband SPCC balance not yet in its pixels: white-balance puts it in, and SCNR then
        // takes the stars of the balanced colour, the only colour it runs on.
        var stated = WriteField(folder, "stars-stated", StatingABalance(Field(noiseSeed: 6), Field(noiseSeed: 7), Field(noiseSeed: 8)));
        // The same through a filter for two lines, which is what taking them apart needs: a camera, a filter whose curve is known, a measured balance.
        var twoLines = StatingABalance(Field(noiseSeed: 6), Field(noiseSeed: 7), Field(noiseSeed: 8));
        var lines = WriteField(folder, "two-lines", new Image([twoLines.GetChannelArray(0), twoLines.GetChannelArray(1), twoLines.GetChannelArray(2)],
            BitDepth.Float32, twoLines.MaxValue, twoLines.MinValue, 0f, twoLines.ImageMeta with { Filter = Filter.FromName("Optolong L-Ultimate 3nm") }));
        // The two plates of one comet stack, each saying where it sits on the reference frame: the blend puts the comet onto the stars.
        var onTheStars = WriteField(folder, "on-the-stars", Field(noiseSeed: 9) is var starField
            ? new Image([starField.GetChannelArray(0)], BitDepth.Float32, starField.MaxValue, starField.MinValue, 0f,
                new ImageMeta { Alignment = new TianWen.Lib.Imaging.Stacking.AlignmentProvenance("Sidereal", CanvasOriginX: 4, CanvasOriginY: 6, ReferenceFrame: "ref.fits") })
            : throw new InvalidOperationException());
        var onTheComet = WriteField(folder, "on-the-comet", Field(noiseSeed: 10) is var cometField
            ? new Image([cometField.GetChannelArray(0)], BitDepth.Float32, cometField.MaxValue, cometField.MinValue, 0f,
                new ImageMeta { Alignment = new TianWen.Lib.Imaging.Stacking.AlignmentProvenance("Comet", CanvasOriginX: 9, CanvasOriginY: 3, ReferenceFrame: "ref.fits") })
            : throw new InvalidOperationException());
        // An image another takes is listed before it.
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("red", red),
            WorkbenchFixtures.Picture("green", green),
            WorkbenchFixtures.Picture("blue", blue),
            WorkbenchFixtures.Picture("ha", line),
            WorkbenchFixtures.Picture("comet", onTheComet),
            WorkbenchFixtures.Picture("aligned", moved, WorkbenchFixtures.Edit(AlignOperation.Id, null, "red")),
            WorkbenchFixtures.Picture("ha-pure", line, WorkbenchFixtures.Edit(ContinuumOperation.Id, new JsonObject { ["scale"] = 0.25, ["method"] = "photometric" }, "red")),
            WorkbenchFixtures.Picture("red-with-line", red, WorkbenchFixtures.Edit(AddLineOperation.Id, new JsonObject { ["scale"] = 0.25, ["weight"] = 0.5 }, "ha")),
            WorkbenchFixtures.Picture("luminance", green, WorkbenchFixtures.Edit(LuminanceOperation.Id, null, "red", "blue")),
            WorkbenchFixtures.Picture("red-lrgb", red, WorkbenchFixtures.Edit(LrgbOperation.Id, new JsonObject { ["colourSigma"] = 2 }, "luminance")),
            WorkbenchFixtures.Picture("red-with-stars", red, WorkbenchFixtures.Edit(AddStarsOperation.Id, null, "blue")),
            WorkbenchFixtures.Picture("red-nogiants", red, WorkbenchFixtures.Edit(RemoveGiantsOperation.Id)),
            WorkbenchFixtures.Picture("red-filled", red, WorkbenchFixtures.Edit(FillDigsOperation.Id, new JsonObject { ["keepOvershoot"] = true }, "green")),
            WorkbenchFixtures.Picture("red-cores", red, WorkbenchFixtures.Edit(ProtectCoresOperation.Id, new JsonObject { ["catalogue"] = "none" }, "green")),
            WorkbenchFixtures.Picture("stars-scnr", stated,
                WorkbenchFixtures.Edit(WhiteBalanceOperation.Id),
                WorkbenchFixtures.Edit(ScnrOperation.Id, new JsonObject { ["mode"] = "maximum", ["amount"] = 0.5 })),
            WorkbenchFixtures.Picture("red-stretched", red, WorkbenchFixtures.Edit(StretchOperation.Id, new JsonObject { ["background"] = 0.2 })),
            WorkbenchFixtures.Picture("red-sizes", red,
                WorkbenchFixtures.Edit(ResizeOperation.Id, new JsonObject { ["scale"] = 0.7 }),
                WorkbenchFixtures.Edit(ResizeOperation.Id, new JsonObject { ["width"] = 300 }),
                WorkbenchFixtures.Edit(ResizeOperation.Id, new JsonObject { ["height"] = 201 }),
                WorkbenchFixtures.Edit(ResizeOperation.Id, new JsonObject { ["bin"] = 2 })),
            WorkbenchFixtures.Picture("red-turned", red,
                WorkbenchFixtures.Edit(RotateOperation.Id, new JsonObject { ["angle"] = -90, ["flip"] = "vertical" }),
                WorkbenchFixtures.Edit(RotateOperation.Id, new JsonObject { ["angle"] = 12.5 })),
            WorkbenchFixtures.Picture("colour-toned", stated,
                WorkbenchFixtures.Edit(StretchOperation.Id),
                WorkbenchFixtures.Edit(PaletteOperation.Id),
                WorkbenchFixtures.Edit(SaturateOperation.Id, new JsonObject { ["amount"] = 1.8 }),
                WorkbenchFixtures.Edit(SaturateOperation.Id, new JsonObject { ["amount"] = 0.5, ["everywhere"] = true }),
                WorkbenchFixtures.Edit(CompressHighlightsOperation.Id, new JsonObject { ["amount"] = 0.6, ["knee"] = 0.65 }),
                WorkbenchFixtures.Edit(ReduceBackgroundOperation.Id, new JsonObject { ["keep"] = 0.5 }),
                WorkbenchFixtures.Edit(ReduceBackgroundOperation.Id, new JsonObject { ["keep"] = 0.8, ["sky"] = 0.12 }),
                WorkbenchFixtures.Edit(DarkenDustOperation.Id, new JsonObject { ["amount"] = 0.7 }),
                WorkbenchFixtures.Edit(DarkenDustOperation.Id, new JsonObject { ["amount"] = 1.5, ["widest"] = 90 })),
            WorkbenchFixtures.Picture("lines-coloured", lines,
                WorkbenchFixtures.Edit(SeparateLinesOperation.Id),
                WorkbenchFixtures.Edit(StretchOperation.Id),
                WorkbenchFixtures.Edit(NormalizeLinesOperation.Id, new JsonObject { ["strength"] = 0.8 }),
                WorkbenchFixtures.Edit(PaletteOperation.Id, new JsonObject { ["palette"] = nameof(LinePalette.NaturalMix) })),
            WorkbenchFixtures.Picture("lines-mixed", stated, WorkbenchFixtures.Edit(SeparateLinesOperation.Id, new JsonObject { ["optional"] = true })),
            WorkbenchFixtures.Picture("red-mixed", red,
                WorkbenchFixtures.Edit(MixOperation.Id, null, "green"),
                WorkbenchFixtures.Edit(MixOperation.Id, new JsonObject { ["form"] = "screen", ["amount"] = 0.4 }, "blue")),
            WorkbenchFixtures.Picture("blended", onTheStars, WorkbenchFixtures.Edit(BlendOperation.Id, new JsonObject { ["gain"] = 0.8 }, "comet"))), ct);
        var runner = new WorkbenchRunner(Catalog());

        var report = await runner.RunAsync(folder, new WorkbenchRunOptions { Say = output.WriteLine }, ct);

        report.Succeeded.ShouldBeTrue(string.Join("; ", report.Images.SelectMany(static image => image.Steps).Select(static step => step.Message)));
        var verbs = await ReplayThroughTheVerbsAsync(report, folder, ct);
        var compared = new List<string>();
        foreach (var image in report.Images)
        {
            foreach (var step in image.Steps)
            {
                ShouldBeTheSameFile(step.Output.ShouldNotBeNull(), verbs[NamedOutput(step)], $"{image.Name} ({step.Operation})");
                compared.Add(step.Operation);
            }
        }

        compared.ShouldBe(
        [
            AlignOperation.Id, ContinuumOperation.Id, AddLineOperation.Id, LuminanceOperation.Id, LrgbOperation.Id, AddStarsOperation.Id,
            RemoveGiantsOperation.Id, FillDigsOperation.Id, ProtectCoresOperation.Id, WhiteBalanceOperation.Id, ScnrOperation.Id, StretchOperation.Id,
            ResizeOperation.Id, ResizeOperation.Id, ResizeOperation.Id, ResizeOperation.Id, RotateOperation.Id, RotateOperation.Id,
            StretchOperation.Id, PaletteOperation.Id, SaturateOperation.Id, SaturateOperation.Id, CompressHighlightsOperation.Id, ReduceBackgroundOperation.Id, ReduceBackgroundOperation.Id,
            DarkenDustOperation.Id, DarkenDustOperation.Id,
            SeparateLinesOperation.Id, StretchOperation.Id, NormalizeLinesOperation.Id, PaletteOperation.Id, SeparateLinesOperation.Id,
            MixOperation.Id, MixOperation.Id, BlendOperation.Id,
        ]);
    }

    /// <summary>
    /// The steps several masters go through in one run (#2465), each held to its verb's files: every master's result,
    /// and the stars a star removal took out. Stand-in enhancers serve the three roles, the same ones in the catalog
    /// and in the image command.
    /// </summary>
    [Fact(Timeout = 600_000)]
    public async Task TheStepsSeveralMastersGoThroughTogetherAreTheFilesTheirVerbsWrite()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("parity-together-").FullName;
        var red = WriteField(folder, "red", Field(noiseSeed: 1));
        var green = WriteField(folder, "green", Field(noiseSeed: 2));
        var blue = WriteField(folder, "blue", Field(noiseSeed: 3));
        JsonObject NoCatalogue() => new() { ["catalogue"] = "none" };
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("red", red),
            WorkbenchFixtures.Picture("green", green),
            WorkbenchFixtures.Picture("blue", blue),
            // Two edit lists of one run of three: the second finds its result in the store.
            WorkbenchFixtures.Starting("red-psf", "red", WorkbenchFixtures.Edit(MatchPsfOperation.Id, null, "green", "blue")),
            WorkbenchFixtures.Starting("green-psf", "green", WorkbenchFixtures.Edit(MatchPsfOperation.Id, null, "blue", "red")),
            WorkbenchFixtures.Starting("red-deblur", "red", WorkbenchFixtures.Edit(DeblurOperation.Id, new JsonObject { ["headroom"] = 2 }, "green")),
            WorkbenchFixtures.Starting("red-denoise", "red", WorkbenchFixtures.Edit(DenoiseOperation.Id, new JsonObject { ["strength"] = 0.5 }, "blue")),
            // A run of one, its stars as an image of their own, and the two put back together.
            WorkbenchFixtures.Starting("red-starless", "red", WorkbenchFixtures.Edit(RemoveStarsOperation.Id, NoCatalogue())),
            WorkbenchFixtures.StartingFromResult("red-stars", "red-starless", RemoveStarsOperation.Stars),
            WorkbenchFixtures.Starting("red-back", "red-starless", WorkbenchFixtures.Edit(AddStarsOperation.Id, null, "red-stars")),
            // And a star removal of two on one scale, with nothing protected and the remover's overshoot kept.
            WorkbenchFixtures.Starting("green-starless", "green",
                WorkbenchFixtures.Edit(RemoveStarsOperation.Id, new JsonObject { ["protectCores"] = false, ["fillDigs"] = false, ["keepOvershoot"] = true }, "blue"))), ct);
        var runner = new WorkbenchRunner(Catalog());

        var report = await runner.RunAsync(folder, new WorkbenchRunOptions { Say = output.WriteLine }, ct);

        report.Succeeded.ShouldBeTrue(string.Join("; ", report.Images.SelectMany(static image => image.Steps).Select(static step => step.Message)));
        ImageReport Of(string name) => report.Images.Single(image => image.Name == name);
        Of("red-psf").Steps[0].State.ShouldBe(StepState.Ran);
        Of("green-psf").Steps[0].State.ShouldBe(StepState.Kept, "the run of three happened once");
        var verbs = await ReplayThroughTheVerbsAsync(report, folder, ct);
        var compared = new List<string>();
        foreach (var image in report.Images)
        {
            foreach (var step in image.Steps)
            {
                var result = step.Output.ShouldNotBeNull();
                ShouldBeTheSameFile(result, verbs[result], $"{image.Name} ({step.Operation})");
                compared.Add(step.Operation);
            }
        }

        compared.ShouldBe(
        [
            MatchPsfOperation.Id, MatchPsfOperation.Id, DeblurOperation.Id, DenoiseOperation.Id, RemoveStarsOperation.Id, AddStarsOperation.Id,
            RemoveStarsOperation.Id,
        ]);

        // The stars are a result of their own in the store, and the file the verb wrote for them.
        var stars = Path.Combine(folder, StepStore.FolderName, StepStore.FileNameOf(Of("red-stars").Key));
        ShouldBeTheSameFile(stars, verbs[stars], "the stars a star removal took out");
        // Plate plus stars is the input: the remover's half and the other half.
        var back = WorkbenchFixtures.Read(Of("red-back").Steps[0].Output.ShouldNotBeNull());
        var original = WorkbenchFixtures.Read(red);
        back[0, 100, 100].ShouldBe(original[0, 100, 100], original[0, 100, 100] * 1e-4f);
    }

    /// <summary>
    /// A photo with a giant star (#2892) through the step that takes it out alone and through a star removal, with it and without:
    /// each held to its verb's file, and each seen to have done its work. The other photos of this class have no giant on them.
    /// </summary>
    [Fact(Timeout = 600_000)]
    public async Task AGiantStarIsTakenOutAlikeByAStepAndItsVerb()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("parity-giant-").FullName;
        var scene = GiantStarScene.Draw(size: 320, channels: 1, spikes: false, reflection: false, stars: 60, nebula: 0, seed: 23);
        var photo = WriteField(folder, "photo", scene.PhotoImage);
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("alone", photo, WorkbenchFixtures.Edit(RemoveGiantsOperation.Id)),
            WorkbenchFixtures.Picture("starless", photo, WorkbenchFixtures.Edit(RemoveStarsOperation.Id, new JsonObject { ["catalogue"] = "none" })),
            WorkbenchFixtures.Picture("kept", photo, WorkbenchFixtures.Edit(RemoveStarsOperation.Id, new JsonObject { ["catalogue"] = "none", ["removeGiants"] = false }))), ct);
        var said = new ConcurrentQueue<string>();
        var runner = new WorkbenchRunner(Catalog());

        var report = await runner.RunAsync(folder, new WorkbenchRunOptions { Say = said.Enqueue }, ct);

        report.Succeeded.ShouldBeTrue(string.Join("; ", report.Images.SelectMany(static image => image.Steps).Select(static step => step.Message)));
        var verbs = await ReplayThroughTheVerbsAsync(report, folder, ct);
        float AtTheGiant(int k)
        {
            var result = report.Images[k].Steps[0].Output.ShouldNotBeNull();
            ShouldBeTheSameFile(result, verbs[result], report.Images[k].Name);
            return WorkbenchFixtures.Read(result)[0, (int)scene.Y, (int)scene.X];
        }

        // The sky stands at .05 and the giant is burnt at .9; the stand-in remover halves what it is handed.
        AtTheGiant(0).ShouldBe(.05f, .01f, "the ground");
        AtTheGiant(1).ShouldBe(.025f, .005f, "half of the ground: the remover never saw the giant");
        AtTheGiant(2).ShouldBe(.45f, .05f, "half of the giant");
        report.Images[2].Steps[0].CommandLine.ShouldContain("--no-giant-step");
        said.Count(static line => line.Contains("giant star taken out by measurement", StringComparison.Ordinal)).ShouldBe(2);
    }

    /// <summary>
    /// Three planes denoised as ONE colour image (#2465): red's plane is the step's own result and green's and blue's
    /// are results beside it, each held to the file <c>image denoise --colour</c> writes for it.
    /// </summary>
    [Fact(Timeout = 600_000)]
    public async Task ThreePlanesDenoisedAsOneColourImageAreTheFilesImageDenoiseColourWrites()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("parity-denoise-colour-").FullName;
        var red = WriteField(folder, "red", Field(noiseSeed: 1));
        var green = WriteField(folder, "green", Field(noiseSeed: 2));
        var blue = WriteField(folder, "blue", Field(noiseSeed: 3));
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("green", green),
            WorkbenchFixtures.Picture("blue", blue),
            WorkbenchFixtures.Picture("red-denoised", red, WorkbenchFixtures.Edit(DenoiseColourOperation.Id, new JsonObject { ["strength"] = 0.5 }, "green", "blue")),
            WorkbenchFixtures.StartingFromResult("green-denoised", "red-denoised", DenoiseColourOperation.Green),
            WorkbenchFixtures.StartingFromResult("blue-denoised", "red-denoised", DenoiseColourOperation.Blue)), ct);
        var runner = new WorkbenchRunner(Catalog());

        var seen = Denoiser.ChannelsSeen.Count;
        var report = await runner.RunAsync(folder, new WorkbenchRunOptions { Say = output.WriteLine }, ct);
        var workbenchCalls = Denoiser.ChannelsSeen.Skip(seen).ToArray();

        report.Succeeded.ShouldBeTrue(string.Join("; ", report.Images.SelectMany(static image => image.Steps).Select(static step => step.Message)));
        ImageReport Of(string name) => report.Images.Single(image => image.Name == name);
        var step = Of("red-denoised").Steps[0];
        step.State.ShouldBe(StepState.Ran);
        step.CommandLine.ShouldContain("--colour");
        var verbs = await ReplayThroughTheVerbsAsync(report, folder, ct);
        verbs.Count.ShouldBe(3, "one line, three files");
        var plane = step.Output.ShouldNotBeNull();
        ShouldBeTheSameFile(plane, verbs[plane], "red");
        foreach (var name in new[] { "green-denoised", "blue-denoised" })
        {
            // An extra result is an image of the project that starts from the step, and a file of its own in the store.
            var extra = Path.Combine(folder, StepStore.FolderName, StepStore.FileNameOf(Of(name).Key));
            File.Exists(extra).ShouldBeTrue($"{name} is in the store");
            ShouldBeTheSameFile(extra, verbs[extra], name);
        }

        // The planes went through as one colour image (the stand-in saw three channels at once, not three mono planes) and
        // came back as three, each its OWN input's: the stand-in scales by 0.8, so a swapped or reused plane would show.
        // Denoiser is shared by the class's tests, so only what THIS run's workbench step handed it counts (the replay
        // through the verbs above has called it again). Two calls: the gated passes run pass 2, measure that it takes a fifth
        // off (under the gate's 35 %) and discard it, so the result is pass 1's.
        workbenchCalls.ShouldBe([3, 3]);
        foreach (var (written, input) in new[]
        {
            (plane, red),
            (Path.Combine(folder, StepStore.FolderName, StepStore.FileNameOf(Of("green-denoised").Key)), green),
            (Path.Combine(folder, StepStore.FolderName, StepStore.FileNameOf(Of("blue-denoised").Key)), blue),
        })
        {
            var result = WorkbenchFixtures.Read(written);
            var source = WorkbenchFixtures.Read(input);
            foreach (var (x, y) in new[] { (100, 100), (60, 140), (150, 90) })
            {
                result[0, y, x].ShouldBe(source[0, y, x] * 0.8f, Math.Max(1f, MathF.Abs(source[0, y, x]) * 0.02f), Path.GetFileName(written));
            }
        }
    }

    // The frame counts a stack of 40 writes beside its master: thin along the left edge, and a few frames saturated in one corner.
    private static void WriteCounts(string master)
    {
        var (covered, saturated) = (new float[FieldSize, FieldSize], new float[FieldSize, FieldSize]);
        for (var y = 0; y < FieldSize; y++)
        {
            for (var x = 0; x < FieldSize; x++)
            {
                covered[y, x] = x < 32 ? 1 + x : 40;
                saturated[y, x] = x < 8 && y < 8 ? 3 : 0;
            }
        }

        IntegrationFitsWriter.WriteCoverageMap(master, new Image([covered], BitDepth.Float32, 40f, 1f, 0f, new ImageMeta()), frameCount: 40);
        IntegrationFitsWriter.WriteSaturationMap(master, new Image([saturated], BitDepth.Float32, 3f, 0f, 0f, new ImageMeta()), frameCount: 40);
    }

    /// <summary>
    /// A master's frame counts (how many frames reached each pixel, and how many were saturated there) go on with the result of a step that
    /// keeps its grid, and the step's verb writes the same ones beside its own file: what comes after finds them whichever way it was made.
    /// </summary>
    [Fact(Timeout = 600_000)]
    public async Task AStepThatHandsItsMastersFrameCountsOnWritesTheMapsItsVerbWrites()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("parity-counts-").FullName;
        var red = WriteField(folder, "red", Field(noiseSeed: 1));
        var green = WriteField(folder, "green", Field(noiseSeed: 2));
        var blue = WriteField(folder, "blue", Field(noiseSeed: 3));
        var stated = WriteField(folder, "stated", StatingABalance(Field(noiseSeed: 6), Field(noiseSeed: 7), Field(noiseSeed: 8)));
        foreach (var master in new[] { red, green, blue, stated })
        {
            WriteCounts(master);
        }

        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("green", green),
            WorkbenchFixtures.Picture("blue", blue),
            WorkbenchFixtures.Picture("flat", red, WorkbenchFixtures.Edit(GradientOperation.Id, new JsonObject { ["backend"] = "classical" })),
            WorkbenchFixtures.Picture("sharp", red, WorkbenchFixtures.Edit(DeblurOperation.Id)),
            WorkbenchFixtures.Picture("starless", red, WorkbenchFixtures.Edit(RemoveStarsOperation.Id, new JsonObject { ["catalogue"] = "none" })),
            WorkbenchFixtures.Picture("no-giants", red, WorkbenchFixtures.Edit(RemoveGiantsOperation.Id)),
            WorkbenchFixtures.Picture("smooth", red, WorkbenchFixtures.Edit(DenoiseOperation.Id)),
            WorkbenchFixtures.Picture("smooth-colour", red, WorkbenchFixtures.Edit(DenoiseColourOperation.Id, null, "green", "blue")),
            WorkbenchFixtures.Picture("balanced", stated, WorkbenchFixtures.Edit(WhiteBalanceOperation.Id))), ct);
        var runner = new WorkbenchRunner(Catalog());

        var report = await runner.RunAsync(folder, new WorkbenchRunOptions { Say = output.WriteLine }, ct);

        report.Succeeded.ShouldBeTrue(string.Join("; ", report.Images.SelectMany(static image => image.Steps).Select(static step => step.Message)));
        var verbs = await ReplayThroughTheVerbsAsync(report, folder, ct);
        foreach (var step in report.Images.SelectMany(static image => image.Steps))
        {
            var result = step.Output.ShouldNotBeNull();
            ShouldBeTheSameFile(result, verbs[result], step.Operation);
            foreach (var map in new[] { MasterMap.Coverage, MasterMap.Saturation })
            {
                IntegrationFitsWriter.TryReadMap(result, map, out var stored).ShouldBeTrue($"{step.Operation} left its input's {map} behind");
                IntegrationFitsWriter.TryReadMap(verbs[result], map, out var byHand).ShouldBeTrue($"the verb of {step.Operation} left its input's {map} behind");
                IntegrationFitsWriter.TryReadMap(red, map, out var given).ShouldBeTrue();
                var counts = stored.ShouldNotBeNull().GetChannelSpan(0);
                counts.SequenceEqual(byHand.ShouldNotBeNull().GetChannelSpan(0)).ShouldBeTrue($"{step.Operation}: the step's {map} and the verb's");
                counts.SequenceEqual(given.ShouldNotBeNull().GetChannelSpan(0)).ShouldBeTrue($"{step.Operation}: the {map} it was given");
            }
        }
    }

    /// <summary>
    /// The recipe as one step (#2465): red, green and blue made one colour image, held to the file image combine writes,
    /// once as it is by default and once with the steps a stand-in enhancer can serve switched on.
    /// </summary>
    [Fact(Timeout = 600_000)]
    public async Task TheColourRecipeAsOneStepIsTheFileImageCombineWrites()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("parity-combine-").FullName;
        var red = WriteField(folder, "red", Field(noiseSeed: 1));
        var green = WriteField(folder, "green", Field(noiseSeed: 2));
        var blue = WriteField(folder, "blue", Field(noiseSeed: 3));
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("green", green),
            WorkbenchFixtures.Picture("blue", blue),
            WorkbenchFixtures.Picture("plain", red, WorkbenchFixtures.Edit(CombineOperation.Id, null, "green", "blue")),
            WorkbenchFixtures.Picture("worked", red, WorkbenchFixtures.Edit(CombineOperation.Id,
                new JsonObject { ["linearFit"] = "red", ["matchPsf"] = true, ["starless"] = true, ["catalogue"] = "none", ["lrgb"] = true, ["colourSigma"] = 2, ["denoise"] = true, ["denoiseStrength"] = 0.4 },
                "green", "blue"))), ct);
        var runner = new WorkbenchRunner(Catalog());

        var report = await runner.RunAsync(folder, new WorkbenchRunOptions { Say = output.WriteLine }, ct);

        report.Succeeded.ShouldBeTrue(string.Join("; ", report.Images.SelectMany(static image => image.Steps).Select(static step => step.Message)));
        var verbs = await ReplayThroughTheVerbsAsync(report, folder, ct);
        foreach (var image in report.Images.Where(static image => image.Steps.Length > 0))
        {
            var result = image.Steps[0].Output.ShouldNotBeNull();
            ShouldBeTheSameFile(result, verbs[result], image.Name);
            WorkbenchFixtures.Read(result).ChannelCount.ShouldBe(3, "one colour image");
        }

        report.Images[3].Steps[0].CommandLine.ShouldContain("--starless");
        report.Images[3].Steps[0].Key.ShouldNotBe(report.Images[2].Steps[0].Key);
    }

    [Fact(Timeout = 300_000)]
    public async Task AnAutoCropIsTheRuleResolvedAgainstItsInputAsImageAutocropResolvesIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("parity-auto-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "ringed", WorkbenchFixtures.Master(seed: 3, ring: 12));
        JsonObject Auto() => new() { ["auto"] = true, ["trimDeclined"] = 0.1 };
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("auto", master, WorkbenchFixtures.Edit(CropOperation.Id, Auto())),
            WorkbenchFixtures.Picture("auto-flat", master,
                WorkbenchFixtures.Edit(CropOperation.Id, Auto()),
                WorkbenchFixtures.Edit(GradientOperation.Id, new JsonObject { ["backend"] = "classical" }))), ct);
        var runner = new WorkbenchRunner(Catalog());

        var report = await runner.RunAsync(folder, new WorkbenchRunOptions { Image = "auto", ExportPath = Path.Combine(folder, "auto-exported.fits"), Say = output.WriteLine }, ct);
        var all = await runner.RunAsync(folder, cancellationToken: ct);

        all.Succeeded.ShouldBeTrue(string.Join("; ", all.Images.SelectMany(static image => image.Steps).Select(static step => step.Message)));
        var verbs = await ReplayThroughTheVerbsAsync(all, folder, ct);
        var crop = all.Images[0].Steps[0];
        crop.CommandLine.ShouldContain("autocrop");
        ShouldBeTheSameFile(report.Exported.ShouldNotBeNull(report.Refusal), verbs[NamedOutput(crop)], "the exported auto-crop");
        var cropped = WorkbenchFixtures.Read(verbs[NamedOutput(crop)]);
        cropped.Width.ShouldBeLessThanOrEqualTo(WorkbenchFixtures.W - 24, "the ring is gone");
        cropped.Height.ShouldBeLessThanOrEqualTo(WorkbenchFixtures.H - 24);

        var flat = all.Images[1].Steps[1];
        ShouldBeTheSameFile(flat.Output.ShouldNotBeNull(), verbs[NamedOutput(flat)], "the gradient fit of an auto-crop");
    }

    // Every option of a line, not only the ones a default run prints: a wrong --surface, --divide, --exclude or --margin
    // makes a different file, and this holds each to its verb's, to the byte. (backend graxpert is not here: it needs
    // the model's weights, which a unit test has not; its line is `--backend graxpert` alone.)
    [Fact(Timeout = 300_000)]
    public async Task EveryOptionOfAGradientAndAnAutoCropLineIsHeldToItsVerb()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("parity-options-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "ringed", WorkbenchFixtures.Master(seed: 5, ring: 12));
        JsonObject Classical(Action<JsonObject> tune)
        {
            var settings = new JsonObject { ["backend"] = "classical", ["degree"] = 1, ["downsample"] = 2 };
            tune(settings);
            return settings;
        }

        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("surface", master, WorkbenchFixtures.Edit(GradientOperation.Id, Classical(s => s["surface"] = true))),
            WorkbenchFixtures.Picture("divide", master, WorkbenchFixtures.Edit(GradientOperation.Id, Classical(s => s["divide"] = true))),
            WorkbenchFixtures.Picture("exclude", master, WorkbenchFixtures.Edit(GradientOperation.Id,
                Classical(s => s["exclusions"] = new JsonArray(new JsonArray(40, 40, 120, 40, 120, 100, 40, 100))))),
            WorkbenchFixtures.Picture("margin", master, WorkbenchFixtures.Edit(CropOperation.Id,
                new JsonObject { ["auto"] = true, ["trimDeclined"] = 0.1, ["margin"] = 0.03 })),
            WorkbenchFixtures.Picture("margin-flat", master,
                WorkbenchFixtures.Edit(CropOperation.Id, new JsonObject { ["auto"] = true, ["margin"] = 0.02 }),
                WorkbenchFixtures.Edit(GradientOperation.Id, Classical(s => s["surface"] = true)))), ct);
        var runner = new WorkbenchRunner(Catalog());

        var all = await runner.RunAsync(folder, cancellationToken: ct);

        all.Succeeded.ShouldBeTrue(string.Join("; ", all.Images.SelectMany(static image => image.Steps).Select(static step => step.Message)));
        var lines = all.Images.SelectMany(static image => image.Steps).Select(static step => string.Join(' ', step.CommandLine)).ToList();
        lines.ShouldContain(line => line.Contains("--surface"));
        lines.ShouldContain(line => line.Contains("--divide"));
        lines.ShouldContain(line => line.Contains("--exclude"));
        lines.ShouldContain(line => line.Contains("--margin 0.03"));
        var verbs = await ReplayThroughTheVerbsAsync(all, folder, ct);
        foreach (var image in all.Images)
        {
            foreach (var step in image.Steps)
            {
                // A stored step is held to its file; a crop is derived, so the exported file is what the verb is held to.
                if (step.Output is { } result)
                {
                    ShouldBeTheSameFile(result, verbs[NamedOutput(step)], $"{image.Name}, step {step.Index + 1} ({step.Operation})");
                }
            }
        }

        var exported = await runner.RunAsync(folder, new WorkbenchRunOptions { Image = "margin", ExportPath = Path.Combine(folder, "margin-exported.fits") }, ct);
        var crop = exported.Images.Single(static image => image.Name == "margin").Steps[0];
        ShouldBeTheSameFile(exported.Exported.ShouldNotBeNull(exported.Refusal), verbs[NamedOutput(crop)], "the exported auto-crop with a margin");
    }

    // The lines of a status or a run that say what serves a step.
    private static string[] ServedLines(string said)
        => [.. said.Split(Environment.NewLine).Where(static line => line.Contains("served by:", StringComparison.Ordinal))];

    [Fact(Timeout = 300_000)]
    public async Task TheWorkbenchVerbSaysWhatWillRunRunsItAndThenKeepsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("workbench-verb-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("m", master,
                WorkbenchFixtures.Edit(CropOperation.Id, new JsonObject { ["x"] = 16, ["y"] = 8, ["width"] = 200, ["height"] = 160 }),
                WorkbenchFixtures.Edit(GradientOperation.Id, new JsonObject { ["backend"] = "classical" }))), ct);
        var said = new List<string>();
        var host = Substitute.For<IConsoleHost>();
        host.When(h => h.WriteScrollable(Arg.Any<string>(), Arg.Any<bool>())).Do(call => said.Add(call.Arg<string>()));
        host.When(h => h.WriteError(Arg.Any<string>())).Do(call => said.Add("error: " + call.Arg<string>()));
        var catalog = Catalog();
        var workbench = new WorkbenchSubCommand(host, catalog, new WorkbenchRunner(catalog)).Build();

        async Task<(int Exit, string Said)> InvokeAsync(params string[] args)
        {
            said.Clear();
            var exit = await workbench.Parse(args).InvokeAsync(cancellationToken: ct);
            var text = string.Join(Environment.NewLine, said);
            output.WriteLine($"> workbench {string.Join(' ', args)} (exit {exit})");
            output.WriteLine(text);
            return (exit, text);
        }

        var status = await InvokeAsync("status", folder);
        status.Exit.ShouldBe(0);
        status.Said.ShouldContain("1 crop: derived");
        status.Said.ShouldContain("2 gradient: will run");
        status.Said.ShouldContain("tianwen image crop");
        status.Said.ShouldContain("tianwen image flatten");
        status.Said.ShouldContain("--backend classical --degree 2 --downsample 4");
        // What serves a step is said beside it, before it runs: the text its key holds. The crop is served by nothing
        // outside itself, so it has no such line.
        ServedLines(status.Said).ShouldBe(["[workbench]     served by: classical"]);

        var first = await InvokeAsync("run", folder);
        first.Exit.ShouldBe(0);
        first.Said.ShouldContain("2 gradient: ran");
        // A step's own lines are said with the step named.
        first.Said.ShouldContain("[m 2 gradient]");
        ServedLines(first.Said).ShouldBe(["[workbench]     served by: classical"]);

        var second = await InvokeAsync("run", folder);
        second.Exit.ShouldBe(0);
        second.Said.ShouldContain("2 gradient: kept");
        second.Said.ShouldNotContain(": ran");
        // A kept step says it too: it is what made the result the store serves.
        ServedLines(second.Said).ShouldBe(["[workbench]     served by: classical"]);

        var exportedTo = Path.Combine(folder, "out", "m.fits");
        var export = await InvokeAsync("run", folder, "--image", "m", "--export", exportedTo);
        export.Exit.ShouldBe(0);
        export.Said.ShouldContain("exported");
        File.Exists(exportedTo).ShouldBeTrue();

        (await InvokeAsync("run", folder, "--export", exportedTo)).Exit.ShouldBe(1, "an export names its image");
        var missing = await InvokeAsync("status", Path.Combine(folder, "no-such-project"));
        missing.Exit.ShouldBe(1);
        missing.Said.ShouldContain("there is no project.json");

        var operations = await InvokeAsync("operations");
        operations.Exit.ShouldBe(0);
        operations.Said.ShouldContain("crop (version 3)");
        operations.Said.ShouldContain("gradient (version 5)");
        operations.Said.ShouldContain("linear-fit (version 1)");
        operations.Said.ShouldContain("\"rejectHigh\":0.92");

        // A step that gives no result is exit 2, said in words: a rectangle outside the image.
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("m", master,
                WorkbenchFixtures.Edit(CropOperation.Id, new JsonObject { ["x"] = 200, ["y"] = 8, ["width"] = 200, ["height"] = 160 }),
                WorkbenchFixtures.Edit(GradientOperation.Id, new JsonObject { ["backend"] = "classical" }))), ct);
        var refused = await InvokeAsync("run", folder);
        refused.Exit.ShouldBe(2);
        refused.Said.ShouldContain("2 gradient: refused");
        refused.Said.ShouldContain("past the image width 256");
    }

    [Fact(Timeout = 300_000)]
    public async Task TheWorkbenchRunVerbPrintsTheNoteWhenTheProjectFileCannotBeRecordedInto()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("workbench-verb-note-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
            WorkbenchFixtures.Picture("m", master,
                WorkbenchFixtures.Edit(GradientOperation.Id, new JsonObject { ["backend"] = "classical" }))), ct);
        var said = new List<string>();
        var host = Substitute.For<IConsoleHost>();
        host.When(h => h.WriteScrollable(Arg.Any<string>(), Arg.Any<bool>())).Do(call =>
        {
            var line = call.Arg<string>();
            said.Add(line);
            // The step speaks while the run works, before its results are recorded: the person removes project.json then.
            if (line.Contains("[m 1 gradient]") && File.Exists(WorkbenchProjectFile.PathIn(folder)))
            {
                File.Delete(WorkbenchProjectFile.PathIn(folder));
            }
        });
        host.When(h => h.WriteError(Arg.Any<string>())).Do(call => said.Add("error: " + call.Arg<string>()));
        var catalog = Catalog();
        var workbench = new WorkbenchSubCommand(host, catalog, new WorkbenchRunner(catalog)).Build();

        var exit = await workbench.Parse(["run", folder]).InvokeAsync(cancellationToken: ct);

        var text = string.Join(Environment.NewLine, said);
        output.WriteLine(text);
        exit.ShouldBe(0, "a run that only could not record is still a success");
        text.ShouldContain("[workbench] note: ");
        text.ShouldContain("removed or saved half way");
        File.Exists(WorkbenchProjectFile.PathIn(folder)).ShouldBeFalse();
    }

    /// <summary>
    /// The verbs that take several masters name a file for each result, and refuse what they cannot do so with: -o some
    /// other number of times than there are masters, the stars' files likewise or with <c>--no-stars</c>, and two
    /// results named into one file, which would be one of them written over the other without a word.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AVerbForSeveralMastersRefusesOutputsItCannotGiveEachAFileOfItsOwn()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("outputs-").FullName;
        var a = WorkbenchFixtures.WriteMaster(folder, "a", WorkbenchFixtures.Master(seed: 1));
        var b = WorkbenchFixtures.WriteMaster(folder, "b", WorkbenchFixtures.Master(seed: 2));
        var (x, s) = (Path.Combine(folder, "x.fits"), Path.Combine(folder, "s.fits"));
        var (image, said) = ImageCommand();

        async Task RefusesAsync(string says, params string[] line)
        {
            said.Clear();
            var exit = await image.Parse(line).InvokeAsync(cancellationToken: ct);
            exit.ShouldBe(1, string.Join(' ', line));
            string.Join(Environment.NewLine, said).ShouldContain(says);
        }

        await RefusesAsync("-o is given once for each input (2), or not at all; got 1", "match-psf", a, b, "-o", x);
        await RefusesAsync("is named twice among the outputs", "match-psf", a, b, "-o", x, "-o", x);
        // The same file under another spelling of its path is the same file.
        await RefusesAsync("is named twice among the outputs", "deblur", a, b, "-o", x, "-o", Path.Combine(folder, ".", "x.fits"));
        await RefusesAsync("--stars-output is given once for each master (2)", "remove-stars", a, b, "--stars-output", s);
        await RefusesAsync("not with --no-stars", "remove-stars", a, "--no-stars", "--stars-output", s);
        await RefusesAsync("is named twice among the starless and the stars outputs", "remove-stars", a, "-o", x, "--stars-output", x);
        await RefusesAsync("is named twice among the starless and the stars outputs", "remove-stars", a, b, "--stars-output", s, "--stars-output", s);

        // A refusal writes nothing: the two masters are all there is.
        Directory.GetFiles(folder).Select(static file => Path.GetFileName(file)).Order(StringComparer.Ordinal).ToArray().ShouldBe(["a.fits", "b.fits"]);
    }

    /// <summary>The list of operations says what an edit of a shared run names, and what a step gives beside its own
    /// image, so a person reading it learns both.</summary>
    [Fact]
    public async Task TheListOfOperationsSaysWhatASharedRunTakesAndWhatAStepGives()
    {
        var said = new List<string>();
        var host = Substitute.For<IConsoleHost>();
        host.When(h => h.WriteScrollable(Arg.Any<string>(), Arg.Any<bool>())).Do(call => said.Add(call.Arg<string>()));
        var catalog = Catalog();
        var workbench = new WorkbenchSubCommand(host, catalog, new WorkbenchRunner(catalog)).Build();

        var exit = await workbench.Parse(new[] { "operations" }).InvokeAsync(cancellationToken: TestContext.Current.CancellationToken);

        exit.ShouldBe(0, string.Join(Environment.NewLine, said));
        // Under each operation of a shared run, and under no other.
        var takesTheRun = said.Count(static line => line.Contains("takes the other images of its run, any number of them", StringComparison.Ordinal));
        takesTheRun.ShouldBe(catalog.All.Count(static operation => operation.Description.Joint));
        takesTheRun.ShouldBe(4, "match-psf, deblur, denoise and remove-stars");
        said.ShouldContain(line => line.StartsWith($"    gives {RemoveStarsOperation.Stars}: ", StringComparison.Ordinal));
    }
}

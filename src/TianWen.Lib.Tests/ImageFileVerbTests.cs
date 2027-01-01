using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SharpAstro.Png;
using Shouldly;
using TianWen.Cli;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.BackgroundExtraction;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.StarRemoval;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The image command's verbs about an image as a file, run as the terminal runs them: <c>info</c> (#513), <c>histogram</c> (#514),
/// <c>debayer</c> (#510), <c>resize</c> (#2281) and <c>convert</c> (#515).
/// </summary>
public sealed class ImageFileVerbTests : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static async Task<(int Exit, List<string> Said, List<string> Errors)> RunAsync(params string[] args)
    {
        var (said, errors) = (new List<string>(), new List<string>());
        var host = Substitute.For<IConsoleHost>();
        host.When(static h => h.WriteScrollable(Arg.Any<string>(), Arg.Any<bool>())).Do(call => said.Add(call.Arg<string>()));
        host.When(static h => h.WriteError(Arg.Any<string>())).Do(call => errors.Add(call.Arg<string>()));
        var image = new ImageSubCommand(host, new SharpenPipeline(), Substitute.For<IStarRemover>(), Substitute.For<IGradientCorrector>(),
            new ClassicalBackgroundExtractor(), new MasterPreviewRenderer(catalogDb: null, NullLogger.Instance)).Build();
        var parsed = image.Parse(args);
        // The parser's own refusals (a format that is not one) go to its error writer, never the host.
        var refused = new StringWriter();
        var exit = await parsed.InvokeAsync(new InvocationConfiguration { Error = refused, Output = TextWriter.Null }, TestContext.Current.CancellationToken);
        errors.AddRange(refused.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        return (exit, said, errors);
    }

    /// <summary>The viewer's dial for dust lanes on the command line: either way of rendering draws the lanes darker and leaves what lies beside them as it is.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenderDrawsDustLanesDarkerWhereAsked(bool asTheViewerDoes)
    {
        var folder = _folders.Create("render-dust").FullName;
        var from = Path.Combine(folder, "nebula.fits");
        DustInARenderTests.Linear().WriteToFitsFile(from);

        var (plain, dark) = (await LaneAsync("plain.png"), await LaneAsync("dark.png", "--dust-lanes", "1"));

        dark.Lane.ShouldBeLessThan(0.85 * plain.Lane);
        dark.Beside.ShouldBe(plain.Beside, 1.5);

        async Task<(double Lane, double Beside)> LaneAsync(string name, params string[] more)
        {
            var to = Path.Combine(folder, name);
            string[] way = asTheViewerDoes ? ["--viewer"] : [];
            var (exit, _, errors) = await RunAsync(["render", from, "-o", to, .. way, .. more]);
            (exit, string.Join("; ", errors)).ShouldBe((0, ""));
            return DustInARenderTests.LaneIn(PngReader.Decode(await File.ReadAllBytesAsync(to, TestContext.Current.CancellationToken)));
        }
    }

    /// <summary>As the viewer shows it, a single raw frame has no dust lanes drawn, and the line that asks for them is told so.</summary>
    [Fact]
    public async Task RenderAsTheViewerDoesSaysThatARawFrameHasNoDustLanes()
    {
        var folder = _folders.Create("render-dust").FullName;
        var from = Path.Combine(folder, "raw.fits");
        var grey = DustInARenderTests.Linear(1);
        new Image([grey.GetChannelArray(0)], BitDepth.Float32, 1f, 0f, 0f, grey.ImageMeta with { SensorType = SensorType.RGGB }).WriteToFitsFile(from);

        var (exit, said, errors) = await RunAsync("render", from, "-o", Path.Combine(folder, "dark.png"), "--viewer", "--dust-lanes", "1");

        (exit, string.Join("; ", errors)).ShouldBe((0, ""));
        said.ShouldContain(static line => line.Contains("warning: --dust-lanes needs a stacked picture", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("-0.5")]
    [InlineData("7")]
    [InlineData("NaN")]
    public async Task RenderRefusesAnAmountOfDustThatCannotBe(string amount)
    {
        var from = Path.Combine(_folders.Create("render-dust").FullName, "nebula.fits");
        DustInARenderTests.Linear().WriteToFitsFile(from);

        var (exit, _, errors) = await RunAsync(["render", from, "--dust-lanes", amount]);

        exit.ShouldBe(1);
        errors.ShouldContain(static e => e.Contains("--dust-lanes must be in [0, 5]", StringComparison.Ordinal));
    }

    private static readonly WCS Solution = new(5.5, -8.2)
    {
        CRPix1 = 20, CRPix2 = 12, CD1_1 = -3.9e-4, CD1_2 = 2.1e-5, CD2_1 = 1.9e-5, CD2_2 = 4.0e-4,
    };

    private static float[,] Plane(int width, int height, Func<int, int, float> value)
    {
        var plane = new float[height, width];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                plane[y, x] = value(x, y);
            }
        }
        return plane;
    }

    private static Image Ramp(int channels, float top, BitDepth depth = BitDepth.Float32)
        => new([.. Enumerable.Range(0, channels).Select(c => Plane(40, 24, (x, y) => top * ((x + (40 * y) + c) / 961f)))], depth, top, 0f, 0f,
            new ImageMeta { Instrument = "Test camera", SensorType = channels == 1 ? SensorType.Monochrome : SensorType.Color, PixelSizeX = 4f, PixelSizeY = 4f, BinX = 1, BinY = 1 });

    // A grey scene through a Bayer pattern whose red photosite is at (1, 0): each colour at its own level.
    private static Image Mosaic(float red, float green, float blue, BitDepth depth = BitDepth.Int16)
        => new([Plane(40, 24, (x, y) => ((x ^ 1) & 1, y & 1) switch { (0, 0) => red, (1, 1) => blue, _ => green })], depth,
            MathF.Max(red, MathF.Max(green, blue)), MathF.Min(red, MathF.Min(green, blue)), 0f,
            new ImageMeta { Instrument = "Test camera", SensorType = SensorType.RGGB, BayerOffsetX = 1, BayerOffsetY = 0, SensorFullScaleAdu = 65535f });

    private string Write(Image image, string name, WCS? wcs = null, IReadOnlyDictionary<string, (object Value, string Comment)>? cards = null)
    {
        var path = Path.Combine(_folders.Create("verbs-").FullName, name);
        image.WriteToFitsFile(path, wcs, cards);
        return path;
    }

    private static Image Read(string path, out WCS? wcs)
    {
        Image.TryReadImageFile(path, out var image, out wcs).ShouldBeTrue($"{path} reads back");
        return image.ShouldNotBeNull();
    }

    // -------- info

    [Fact]
    public async Task InfoPrintsEveryCardInTheFilesOrder()
    {
        var path = Write(Ramp(3, 1f), "colour.fits", Solution, new Dictionary<string, (object, string)> { ["STACK_N"] = (42, "frames") });

        var (exit, said, errors) = await RunAsync("info", path);

        exit.ShouldBe(0, string.Join("; ", errors));
        said[0].ShouldBe("[info] part 0: image, 40 x 24 x 3, 32-bit float");
        said[1].ShouldStartWith("SIMPLE  =");
        said.ShouldContain(static line => line.StartsWith("INSTRUME= 'Test camera"));
        said.ShouldContain(static line => line.StartsWith("STACK_N =") && line.Contains("42") && line.Contains("frames"));
        said.FindIndex(static line => line.StartsWith("NAXIS1")).ShouldBeLessThan(said.FindIndex(static line => line.StartsWith("CRPIX1")));
    }

    [Fact]
    public async Task InfoSaysWhyAFileHasNoHeaderToPrint()
    {
        var folder = _folders.Create("verbs-").FullName;
        var (png, broken) = (Path.Combine(folder, "a.png"), Path.Combine(folder, "a.fits"));
        await File.WriteAllTextAsync(png, "x", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(broken, "not a header", TestContext.Current.CancellationToken);

        (await RunAsync("info", Path.Combine(folder, "none.fits"))).ShouldSatisfyAllConditions(
            static run => run.Exit.ShouldBe(1), static run => run.Errors.Single().ShouldContain("not found"));
        (await RunAsync("info", png)).ShouldSatisfyAllConditions(
            static run => run.Exit.ShouldBe(1), static run => run.Errors.Single().ShouldContain("not a FITS file"));
        (await RunAsync("info", broken)).ShouldSatisfyAllConditions(
            static run => run.Exit.ShouldBe(2), static run => run.Errors.Count.ShouldBe(1), static run => run.Said.ShouldBeEmpty());
    }

    // -------- histogram

    /// <summary>A raw mosaic's colours each have their own median, wherever its pattern starts, and every photosite is counted once.</summary>
    [Fact]
    public void AMosaicIsCountedPerColour()
    {
        var view = ImageHistogramView.Of(Mosaic(red: 300, green: 900, blue: 500), bins: 32);

        view.Channels.Select(static channel => (channel.Name, channel.Median)).ShouldBe([("red", 300f), ("green", 900f), ("blue", 500f)]);
        view.Channels.Select(static channel => channel.Counted).ShouldBe([240L, 480L, 240L]);
        view.Channels.Select(static channel => channel.Pixels).ShouldBe([240L, 480L, 240L]);
        view.Channels.ShouldAllBe(static channel => channel.ShareShown == 1.0);
        view.From.ShouldBeLessThan(300);
        view.To.ShouldBeGreaterThan(900);
    }

    /// <summary>A linear frame's sky fills the view, where the whole range would show it as one bin; --full is the whole range.</summary>
    [Fact]
    public void TheViewIsWhereThePixelsCrowd()
    {
        var random = new Random(3);
        var sky = new Image([Plane(400, 300, (x, y) => (x, y) is (5, 5) ? 1f : 0.01f + (0.002f * (float)random.NextDouble()))], BitDepth.Float32, 1f, 0.01f, 0f, new ImageMeta());

        var near = ImageHistogramView.Of(sky, bins: 64);
        var full = ImageHistogramView.Of(sky, bins: 64, fullRange: true);

        near.From.ShouldBeInRange(0.0095, 0.0101);
        near.To.ShouldBeInRange(0.0118, 0.0125);
        near.Channels[0].Counts.Count(static count => count > 0).ShouldBeGreaterThan(40);
        near.Channels[0].ShareShown.ShouldBeGreaterThan(0.999);
        near.BinCount.ShouldBeLessThanOrEqualTo(64);

        (full.From, full.Top).ShouldBe((0.0, 1.0));
        full.Channels[0].Counts.Count(static count => count > 0).ShouldBe(2, "the sky in one bin, the star in the last");
        full.Channels[0].ShareShown.ShouldBe(1.0);
    }

    /// <summary>Flat data gives a flat histogram: no bin of the view takes in more of the raw ones than its neighbours.</summary>
    [Fact]
    public void ARampHasNoComb()
    {
        var ramp = new Image([Plane(1000, 100, static (x, y) => (x + (1000 * y)) / 100_000f)], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta());

        var counts = ImageHistogramView.Of(ramp, bins: 100, fullRange: true).Channels[0].Counts;

        counts.Length.ShouldBeLessThanOrEqualTo(100);
        var whole = counts[1..^1];
        (whole.Max() - whole.Min()).ShouldBeLessThanOrEqualTo(whole.Max() / 100 * 2);
    }

    [Fact]
    public void AnImageOfZerosHasAHistogram()
    {
        var view = ImageHistogramView.Of(new Image([new float[8, 8]], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta()), bins: 16);

        view.Channels[0].Counts[0].ShouldBe(64);
        view.From.ShouldBe(0);
    }

    [Fact]
    public async Task TheHistogramPrintsABarForEachColour()
    {
        var path = Write(Mosaic(red: 300, green: 900, blue: 500), "raw.fits");

        var (exit, said, errors) = await RunAsync("histogram", path, "--bins", "8");

        exit.ShouldBe(0, string.Join("; ", errors));
        // The MAD of one level is read inside its bin, which is one ADU wide.
        said.ShouldContain("[histogram] red: median 300, MAD 0.25; 100.0% of 240 pixels shown");
        var header = said.FindIndex(static line => line.TrimStart().StartsWith("from"));
        said[header].Split(' ', StringSplitOptions.RemoveEmptyEntries).ShouldBe(["from", "red", "green", "blue"]);
        var rows = said[(header + 1)..];
        rows.Count.ShouldBeLessThanOrEqualTo(8);
        // Every colour is at one level, so it has one full bar, under its own name.
        foreach (var name in new[] { "red", "green", "blue" })
        {
            var column = said[header].IndexOf(name, StringComparison.Ordinal);
            rows.Count(row => row.Length >= column + 24 && row.Substring(column, 24) == new string('#', 24)).ShouldBe(1, name);
        }
        rows.Sum(static row => row.Count(static c => c == '#')).ShouldBe(3 * 24);
    }

    [Fact]
    public async Task TheHistogramIsWrittenAsAPicture()
    {
        var path = Write(Ramp(3, 1f), "colour.fits");
        var picture = Path.ChangeExtension(path, ".png");

        var (exit, _, errors) = await RunAsync("histogram", path, "--full", "--log", "-o", picture);

        exit.ShouldBe(0, string.Join("; ", errors));
        var written = Read(picture, out _);
        written.Width.ShouldBe(1200);
        (await RunAsync("histogram", path, "-o", Path.ChangeExtension(path, ".jpg"))).Errors.Single().ShouldContain(".png");
        (await RunAsync("histogram", path, "--bins", "1")).Exit.ShouldBe(1);
    }

    // -------- debayer

    /// <summary>The three colours of a mosaic come back at their own levels, on the frame's scale, with its solution and no Bayer pattern.</summary>
    [Theory]
    [InlineData("auto")]
    [InlineData("VNG")]
    [InlineData("ahd")]
    [InlineData("mhc")]
    [InlineData("MHCHeld")]
    public async Task DebayerGivesEachColourItsLevel(string algorithm)
    {
        var path = Write(Mosaic(red: 1000, green: 2000, blue: 3000), "raw.fits", Solution);
        var output = Path.ChangeExtension(path, ".rgb.fits");

        var (exit, _, errors) = await RunAsync("debayer", path, "--algorithm", algorithm, "-o", output);

        exit.ShouldBe(0, string.Join("; ", errors));
        var colour = Read(output, out var wcs);
        (colour.ChannelCount, colour.Width, colour.Height).ShouldBe((3, 40, 24));
        colour.IsCfaMosaic.ShouldBeFalse();
        // Different levels, so a swapped red and blue or a wrong Bayer offset fails here: channel 0 is red.
        float[] levels = [1000f, 2000f, 3000f];
        foreach (var (y, x) in new[] { (12, 20), (11, 21), (13, 18), (10, 25) })
        {
            for (var c = 0; c < 3; c++)
            {
                colour[c, y, x].ShouldBe(levels[c], 1f, $"channel {c} at ({x}, {y})");
            }
        }
        wcs.ShouldNotBeNull().CRPix1.ShouldBe(Solution.CRPix1, 1e-9);
    }

    /// <summary>
    /// A demosaic can lift a star's edge above every raw sample, and the file states the peak it holds: it stated the raw frame's, 65535 on
    /// a frame whose green reached 89264, and a step that divides by the stated peak then worked above 1.
    /// </summary>
    [Theory]
    [InlineData("VNG")]
    [InlineData("AHD")]
    [InlineData("MHC")]
    [InlineData("mono")]
    public async Task DebayerStatesThePeakItsFileHolds(string algorithm)
    {
        // A saturated star three pixels wide on a dark sky, off the mosaic's own rhythm.
        var mosaic = new Image([Plane(40, 24, static (x, y) => Math.Abs(x - 20) <= 1 && Math.Abs(y - 12) <= 1 ? 60000f : 1000f + (10 * ((x + y) % 3)))],
            BitDepth.Int16, 60000f, 1000f, 0f,
            new ImageMeta { Instrument = "Test camera", SensorType = SensorType.RGGB, BayerOffsetX = 1, BayerOffsetY = 0 });
        var path = Write(mosaic, "raw.fits");
        var output = Path.ChangeExtension(path, ".rgb.fits");

        var (exit, _, errors) = await RunAsync("debayer", path, "--algorithm", algorithm, "-o", output);

        exit.ShouldBe(0, string.Join("; ", errors));
        var colour = Read(output, out _);
        var (held, floor) = (float.NegativeInfinity, float.PositiveInfinity);
        for (var c = 0; c < colour.ChannelCount; c++)
        {
            foreach (var v in colour.GetChannelSpan(c))
            {
                (held, floor) = (MathF.Max(held, v), MathF.Min(floor, v));
            }
        }
        colour.MaxValue.ShouldBe(held, held * 1e-6f);
        colour.MinValue.ShouldBe(floor, MathF.Abs(floor) * 1e-6f);
    }

    /// <summary>
    /// <c>image flatten</c> on a three-plane master in ADU writes the flattened file and the <c>--save-gradient</c> file in ADU, on the input's
    /// own peak and sky (#2202); the picture copy is made only when a format is asked for.
    /// </summary>
    [Fact]
    public async Task FlattenOnAColourMasterInAduWritesTheFlattenedAndTheGradientFilesInAdu()
    {
        const int width = 128, height = 96;
        const float peak = 30000f;
        float[] skies = [1200f, 1300f, 1400f];
        var rng = new Random(7);
        var planes = new float[3][,];
        for (var c = 0; c < 3; c++)
        {
            planes[c] = Plane(width, height, (x, y) =>
            {
                var star = Math.Abs(x - 64) <= 1 && Math.Abs(y - 48) <= 1 ? peak - skies[c] : 0f;
                return skies[c] + (skies[c] * 0.03f * (float)(rng.NextDouble() - 0.5)) + star;
            });
        }
        var master = new Image(planes, BitDepth.Float32, peak, skies.Min() * 0.9f, 0f,
            new ImageMeta { Instrument = "Test camera", SensorType = SensorType.Color, PixelSizeX = 4f, PixelSizeY = 4f, BinX = 1, BinY = 1 });
        var path = Write(master, "master.fits");
        var plain = Path.ChangeExtension(path, null) + "_flattened.fits";
        var gradient = Path.ChangeExtension(path, null) + "_flattened_gradient.fits";

        var (exit, _, errors) = await RunAsync("flatten", path, "--backend", "classical", "--save-gradient");

        exit.ShouldBe(0, string.Join("; ", errors));
        File.Exists(Path.ChangeExtension(plain, ".png")).ShouldBeFalse("no picture is written unless a format is asked for");
        File.Exists(Path.ChangeExtension(gradient, ".png")).ShouldBeFalse("nor one of the gradient");
        AssertInAdu(plain, "flattened");
        AssertInAdu(gradient, "gradient");

        var (exitPng, _, errorsPng) = await RunAsync("flatten", path, "--backend", "classical", "--save-gradient", "--output-format", "png");

        exitPng.ShouldBe(0, string.Join("; ", errorsPng));
        File.Exists(Path.ChangeExtension(plain, ".png")).ShouldBeTrue("the picture is written when a format is asked for");
        AssertInAdu(plain, "flattened, after a picture was asked for");
        AssertInAdu(gradient, "gradient, after a picture was asked for");

        void AssertInAdu(string file, string what)
        {
            var flattened = what.StartsWith("flattened", StringComparison.Ordinal);
            var read = Read(file, out _);
            read.ChannelCount.ShouldBe(3, what);
            read.IsUnitReferred.ShouldBeFalse($"{what} stays in ADU like its input");
            for (var c = 0; c < 3; c++)
            {
                var span = read.GetChannelSpan(c).ToArray();
                Array.Sort(span);
                // The flattened colour frame has its sky levelled across the planes (SkyLevelled, to the brightest), the gradient keeps each plane's own.
                var expected = flattened ? skies.Max() : skies[c];
                span[span.Length / 2].ShouldBe(expected, expected * 0.1f, $"{what}: plane {c}'s sky is on the input's scale");
            }
            if (flattened)
            {
                read.MaxValue.ShouldBe(peak, peak * 0.1f, $"{what}: the peak is the input's");
            }
        }
    }

    [Fact]
    public async Task DebayerSaysWhyAnImageIsNotAMosaic()
    {
        (await RunAsync("debayer", Write(Ramp(3, 1f), "colour.fits"))).ShouldSatisfyAllConditions(
            static run => run.Exit.ShouldBe(2), static run => run.Errors.Single().ShouldContain("has its colours already"));
        (await RunAsync("debayer", Write(Ramp(1, 1f), "grey.fits"))).ShouldSatisfyAllConditions(
            static run => run.Exit.ShouldBe(2), static run => run.Errors.Single().ShouldContain("no Bayer pattern"));
        (await RunAsync("debayer", "any.fits", "--algorithm", "none")).ShouldSatisfyAllConditions(
            static run => run.Exit.ShouldBe(1), static run => run.Errors.Single().ShouldContain("not 'none'"));
    }

    /// <summary>A mono pixel p is the mean of the mosaic quad centred at p + 0.5, so the plate solution moves half a pixel with it.</summary>
    [Fact]
    public async Task DebayerMonoWritesTheSolutionOnItsOwnGrid()
    {
        var path = Write(Mosaic(red: 100, green: 200, blue: 300), "raw.fits", Solution);

        (await RunAsync("debayer", path, "--algorithm", "mono")).Exit.ShouldBe(0);

        Read(Path.Combine(Path.GetDirectoryName(path) ?? "", "raw_debayered.fits"), out var wcs);
        var written = wcs.ShouldNotBeNull();
        written.CRPix1.ShouldBe(Solution.CRPix1 - 0.5, 1e-9);
        written.CRPix2.ShouldBe(Solution.CRPix2 - 0.5, 1e-9);
    }

    /// <summary>A bin of an integer FITS is a float one: the mean 100.75 is kept, and the lit section moves to the binned grid.</summary>
    [Fact]
    public async Task ResizeBinOfAnIntegerFileKeepsTheMeanAndMovesTheSections()
    {
        var plane = Plane(40, 24, (x, y) => ((x & 1) == 1 && (y & 1) == 1) ? 103f : 100f);
        var source = new Image([plane], BitDepth.Int16, 103f, 100f, 0f,
            new ImageMeta { Instrument = "Test camera", SensorType = SensorType.Monochrome, PixelSizeX = 4f, PixelSizeY = 4f, BinX = 1, BinY = 1, DataSection = new PixelRect(4, 2, 32, 20) });
        var path = Write(source, "int.fits");

        var (exit, _, errors) = await RunAsync("resize", path, "--bin", "2");

        exit.ShouldBe(0, string.Join("; ", errors));
        var binned = Read(Path.Combine(Path.GetDirectoryName(path) ?? "", "int_resized.fits"), out _);
        (binned.Width, binned.Height).ShouldBe((20, 12));
        binned.BitDepth.ShouldBe(BitDepth.Float32);
        binned[0, 5, 5].ShouldBe(100.75f, 1e-3f);
        binned.ImageMeta.DataSection.ShouldBe(new PixelRect(2, 1, 16, 10));
    }

    /// <summary>A bin's in-memory peak is the mean's, not the source's; and a resized comet master's alignment cards read back from the written file.</summary>
    [Fact]
    public async Task ResizeBinStatesItsOwnPeakAndWritesTheScaledAlignmentCards()
    {
        var plane = Plane(40, 24, (x, y) => ((x & 1) == 1 && (y & 1) == 1) ? 103f : 100f);
        var alignment = new AlignmentProvenance("Comet", CanvasOriginX: 4, CanvasOriginY: 6, ReferenceFrame: "ref.fits", DriftPxPerHour: new System.Numerics.Vector2(4f, 6f));
        var source = new Image([plane], BitDepth.Int16, 103f, 100f, 0f,
            new ImageMeta { Instrument = "Test camera", SensorType = SensorType.Monochrome, PixelSizeX = 4f, PixelSizeY = 4f, BinX = 1, BinY = 1, Alignment = alignment });

        var binned = source.Bin(2);
        binned.MaxValue.ShouldBe(100.75f, 1e-3f);
        binned.MinValue.ShouldBe(100.75f, 1e-3f);

        var path = Write(source, "comet.fits");
        (await RunAsync("resize", path, "--bin", "2")).Exit.ShouldBe(0);
        var read = Read(Path.Combine(Path.GetDirectoryName(path) ?? "", "comet_resized.fits"), out _);
        var kept = read.ImageMeta.Alignment.ShouldNotBeNull("the alignment cards that are not in pixels survive the file");
        kept.Basis.ShouldBe("Comet");
        kept.ReferenceFrame.ShouldBe("ref.fits");
        kept.CanvasOriginX.ShouldBeNull();
        kept.DriftPxPerHour.ShouldBe(new System.Numerics.Vector2(2f, 3f));
    }

    [Fact]
    public async Task DebayerMonoIsOneGreyPlane()
    {
        var path = Write(Mosaic(red: 100, green: 200, blue: 300), "raw.fits");

        (await RunAsync("debayer", path, "--algorithm", "mono")).Exit.ShouldBe(0);

        var grey = Read(Path.Combine(Path.GetDirectoryName(path) ?? "", "raw_debayered.fits"), out _);
        grey.ChannelCount.ShouldBe(1);
        grey.IsCfaMosaic.ShouldBeFalse();
        grey[0, 12, 20].ShouldBe(200f, 0.5f);
    }

    // -------- resize

    /// <summary>The written file solves where the old one did and states its new pixel scale.</summary>
    [Fact]
    public async Task ResizeWritesTheSolutionAndTheScaleToMatch()
    {
        var path = Write(Ramp(3, 1f), "colour.fits", Solution);

        var (exit, said, errors) = await RunAsync("resize", path, "--bin", "4");

        exit.ShouldBe(0, string.Join("; ", errors));
        said[0].ShouldContain("40x24 -> 10x6");
        var small = Read(Path.Combine(Path.GetDirectoryName(path) ?? "", "colour_resized.fits"), out var wcs);
        (small.ChannelCount, small.Width, small.Height).ShouldBe((3, 10, 6));
        small.ImageMeta.PixelSizeX.ShouldBe(16f, 1e-4f);
        var sky = Solution.PixelToSky(19.5, 11.5).ShouldNotBeNull();
        var at = wcs.ShouldNotBeNull().SkyToPixel(sky.RA, sky.Dec).ShouldNotBeNull();
        at.X.ShouldBe(4.5, 1e-6);
        at.Y.ShouldBe(2.5, 1e-6);
    }

    [Fact]
    public async Task ResizeRefusesAMosaicAndASizeSaidTwice()
    {
        var mosaic = Write(Mosaic(red: 100, green: 200, blue: 300), "raw.fits");

        (await RunAsync("resize", mosaic, "--scale", "0.5")).Errors.Single().ShouldContain("debayer it first");
        (await RunAsync("resize", mosaic, "--scale", "0.5", "--width", "10")).Errors.Single().ShouldContain("one way");
        File.Exists(Path.Combine(Path.GetDirectoryName(mosaic) ?? "", "raw_resized.fits")).ShouldBeFalse();
    }

    // -------- convert

    /// <summary>Nothing is stretched: each value of a linear image is in the file as it was, to what the format can hold.</summary>
    [Theory]
    [InlineData("tiff", ".tif", 1e-6f)]
    [InlineData("png", ".png", 1f / 65535f)]
    [InlineData("jpg", ".jpg", 0.03f)]
    public async Task ConvertKeepsTheValues(string format, string ending, float within)
    {
        foreach (var channels in new[] { 1, 3 })
        {
            var source = Ramp(channels, 1f);
            var path = Write(source, "linear.fits");

            var (exit, _, errors) = await RunAsync("convert", path, format);

            exit.ShouldBe(0, string.Join("; ", errors));
            var written = Read(Path.ChangeExtension(path, ending), out _);
            (written.Width, written.Height).ShouldBe((40, 24));
            for (var c = 0; c < channels; c++)
            {
                written[c, 3, 7].ShouldBe(source[c, 3, 7], within);
                written[c, 22, 31].ShouldBe(source[c, 22, 31], within);
            }
        }
    }

    /// <summary>
    /// A 16-bit PNG is read onto 0 to 1, and a FITS written from it must hold those values: as the 16-bit integers its bit depth
    /// names they would be 0 and 1, with nothing between.
    /// </summary>
    [Fact]
    public async Task ConvertedBackToFitsThePixelsAreStillThere()
    {
        var source = Ramp(1, 1f);
        var path = Write(source, "linear.fits");
        (await RunAsync("convert", path, "png")).Exit.ShouldBe(0);
        var back = Path.Combine(Path.GetDirectoryName(path) ?? "", "back.fits");

        var (exit, _, errors) = await RunAsync("convert", Path.ChangeExtension(path, ".png"), "fits", "-o", back);

        exit.ShouldBe(0, string.Join("; ", errors));
        Read(back, out _)[0, 22, 31].ShouldBe(source[0, 22, 31], 1f / 65535f);
    }

    /// <summary>A FITS file can be asked for by a compressed name, and is written compressed. Any other name that ends so may be an archive's.</summary>
    [Fact]
    public async Task ConvertWritesACompressedFitsUnderACompressedName()
    {
        var source = Ramp(1, 1f);
        var path = Write(source, "linear.fits");
        var packed = Path.Combine(Path.GetDirectoryName(path) ?? "", "packed.fits.gz");

        var (exit, _, errors) = await RunAsync("convert", path, "fits", "-o", packed);

        exit.ShouldBe(0, string.Join("; ", errors));
        (await File.ReadAllBytesAsync(packed, TestContext.Current.CancellationToken))[..2].ShouldBe([(byte)0x1F, (byte)0x8B], "the two bytes a gzip file starts with");
        Read(packed, out _)[0, 22, 31].ShouldBe(source[0, 22, 31]);
        foreach (var other in new[] { "packed.gz", "packed.fits.fz", "packed" })
        {
            (await RunAsync("convert", path, "fits", "-o", Path.Combine(Path.GetDirectoryName(path) ?? "", other))).ShouldSatisfyAllConditions(
                static run => run.Exit.ShouldBe(1), static run => run.Errors.Single().ShouldContain("does not end as a fits file does"));
        }
    }

    /// <summary>A raw frame stays a raw frame as FITS, integers and all; a picture format gets its colours.</summary>
    [Fact]
    public async Task AMosaicStaysOneAsFitsAndIsDebayeredForAPicture()
    {
        var path = Write(Mosaic(red: 6000, green: 6000, blue: 6000), "raw.fits.gz", Solution, new Dictionary<string, (object, string)> { ["STACK_N"] = (42, "frames") });
        var folder = Path.GetDirectoryName(path) ?? "";

        var (exit, said, errors) = await RunAsync("convert", path, "fits");

        exit.ShouldBe(0, string.Join("; ", errors));
        var plain = Read(Path.Combine(folder, "raw.fits"), out var wcs);
        plain.IsCfaMosaic.ShouldBeTrue();
        plain.BitDepth.ShouldBe(BitDepth.Int16);
        plain[0, 5, 5].ShouldBe(6000f);
        wcs.ShouldNotBeNull();
        said.ShouldContain(static line => line.Contains("not carried over") && line.Contains("STACK_N") && !line.Contains("INSTRUME") && !line.Contains("BZERO"));

        (await RunAsync("convert", path, "tiff")).Exit.ShouldBe(0);
        Read(Path.Combine(folder, "raw.tif"), out _).ChannelCount.ShouldBe(3);

        // The compressed file's header is read too, and its name loses both endings.
        (await RunAsync("info", path)).Said[0].ShouldBe("[info] part 0: image, 40 x 24, 16-bit integer");
        (await RunAsync("debayer", path)).Exit.ShouldBe(0);
        File.Exists(Path.Combine(folder, "raw_debayered.fits")).ShouldBeTrue();
    }

    [Fact]
    public async Task ConvertRefusesToWriteOverItsInputOrUnderAnotherFormatsEnding()
    {
        var path = Write(Ramp(1, 1f), "linear.fits");
        var before = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);

        (await RunAsync("convert", path, "fits")).ShouldSatisfyAllConditions(
            static run => run.Exit.ShouldBe(1), static run => run.Errors.Single().ShouldContain("already"));
        (await RunAsync("convert", path, "png", "-o", Path.ChangeExtension(path, ".jpg"))).ShouldSatisfyAllConditions(
            static run => run.Exit.ShouldBe(1), static run => run.Errors.Single().ShouldContain("does not end as a png file does"));
        (await RunAsync("convert", path, "gif")).Exit.ShouldNotBe(0);

        (await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)).ShouldBe(before);
    }
}

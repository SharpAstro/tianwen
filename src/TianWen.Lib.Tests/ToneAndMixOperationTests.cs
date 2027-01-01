using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// #2282 and #2283: saturation, highlight compression, a darker sky, and two images mixed, as steps that read a file and write one on
/// its scale with its plate solution.
/// </summary>
public sealed class ToneAndMixOperationTests : IDisposable
{
    private const int Size = 64;
    private const float Sky = 0.25f;

    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static WCS Solved(double x = 30) => new(5.5, 30) { CRPix1 = x, CRPix2 = 20, CD1_1 = -4e-4, CD1_2 = 0, CD2_1 = 0, CD2_2 = -4e-4 };

    // A stretched picture: sky everywhere, a red nebula in the rows from 20 to 39, and a white star core at (50, 50).
    private static (float R, float G, float B) Picture(int x, int y)
        => (x, y) == (50, 50) ? (1f, 0.98f, 0.96f) : y is >= 20 and < 40 ? (0.6f, 0.4f, 0.4f) : (Sky, Sky - 0.01f, Sky + 0.01f);

    private string Write(string name, Func<int, int, (float R, float G, float B)> value, float scale = 1f, ImageMeta meta = default, WCS? wcs = null, int size = Size)
    {
        var planes = new[] { new float[size, size], new float[size, size], new float[size, size] };
        var (min, max) = (float.PositiveInfinity, float.NegativeInfinity);
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var (r, g, b) = value(x, y);
                (planes[0][y, x], planes[1][y, x], planes[2][y, x]) = (r * scale, g * scale, b * scale);
                (min, max) = (MathF.Min(min, MathF.Min(r, MathF.Min(g, b)) * scale), MathF.Max(max, MathF.Max(r, MathF.Max(g, b)) * scale));
            }
        }

        var path = Path.Combine(_folders.Create("tone").FullName, name + ".fits");
        new Image(planes, BitDepth.Float32, max, min, 0f, meta).WriteToFitsFile(path, wcs ?? Solved());
        return path;
    }

    private static async Task<(OperationOutcome Outcome, Image? Image, WCS? Wcs, List<string> Said)> RunAsync<T>(Operation<T> operation, T settings, params string[] inputs)
        where T : class, new()
    {
        operation.Refusal(settings).ShouldBeNull();
        var said = new List<string>();
        var to = Path.Combine(Path.GetDirectoryName(inputs[0]) ?? throw new InvalidOperationException("a file is in a folder"), "result.fits");
        var outcome = await operation.RunAsync(settings, Array.ConvertAll(inputs, OperationInput.FromFile), to, said.Add, TestContext.Current.CancellationToken);
        if (outcome != OperationOutcome.Done)
        {
            return (outcome, null, null, said);
        }

        Image.TryReadFitsFile(to, out var image, out var wcs).ShouldBeTrue();
        return (outcome, image, wcs, said);
    }

    private static (float R, float G, float B) At(Image? image, int x, int y)
        => image is null ? throw new InvalidOperationException("the step wrote nothing") : (image[0, y, x], image[1, y, x], image[2, y, x]);

    /// <summary>Each step writes on the scale it read: a picture in ADU comes back in ADU, the same picture.</summary>
    [Theory]
    [InlineData(1f)]
    [InlineData(60000f)]
    public async Task TheColourGrowsAboutTheBrightnessAndTheSkyAndTheStarKeepTheirs(float scale)
    {
        var (outcome, image, wcs, said) = await RunAsync(new SaturateOperation(), new SaturateSettings { Amount = 2f }, Write("m", Picture, scale));

        outcome.ShouldBe(OperationOutcome.Done);
        var (r, g, b) = At(image, 10, 30);
        var luma = (0.2126f * 0.6f) + (0.7874f * 0.4f);
        (r / scale).ShouldBe(luma + (2 * (0.6f - luma)), 2e-3f);
        (g / scale).ShouldBe(luma + (2 * (0.4f - luma)), 2e-3f);
        b.ShouldBe(g, 1e-3f * scale);
        At(image, 10, 5).R.ShouldBe(Sky * scale, 1e-5f * scale, "the sky keeps its colour");
        At(image, 50, 50).B.ShouldBe(0.96f * scale, 0.01f * scale, "so does the star's core");
        wcs.ShouldNotBeNull().CRPix1.ShouldBe(30, 1e-9);
        said.ShouldNotContain(static line => line.Contains("linear"));
    }

    [Fact]
    public async Task EverywhereChangesTheSkyToo()
    {
        var (_, image, _, _) = await RunAsync(new SaturateOperation(), new SaturateSettings { Amount = 0f, Everywhere = true }, Write("m", Picture));

        foreach (var (x, y) in new[] { (10, 5), (10, 30), (50, 50) })
        {
            var (r, g, b) = At(image, x, y);
            r.ShouldBe(g, 1e-5f);
            b.ShouldBe(g, 1e-5f);
        }
    }

    /// <summary>A deblurred star stands above 1 in an image that says it is on a unit scale (#2504): the step leaves its light.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStarAboveOneKeepsItsLight(bool everywhere)
    {
        var lifted = Write("m", static (x, y) => (x, y) switch { (50, 50) => (2.5f, 2.5f, 2.5f), (52, 50) => (1.5f, 2f, 2.5f), _ => Picture(x, y) }, meta: new ImageMeta { UnitReferred = true });

        var (_, image, _, _) = await RunAsync(new SaturateOperation(), new SaturateSettings { Amount = 1.5f, Everywhere = everywhere }, lifted);

        At(image, 50, 50).G.ShouldBe(2.5f, 1e-4f);
        var (r, g, b) = At(image, 52, 50);
        LumaWeighting.Rec709.ToLuma(r, g, b).ShouldBe(LumaWeighting.Rec709.ToLuma(1.5f, 2f, 2.5f), 1e-3f, "a blue one too, whose blue is at the image's peak");
    }

    /// <summary>
    /// A bright colour made stronger than there is room for keeps its brightness and gives up only as much of its colour as it must, as the viewer draws it under the same saturation
    /// (<see cref="Image.ClipKeepingLuminance"/>). Until 2027-01-01 its strongest channel was cut off, which made it darker and turned its hue.
    /// </summary>
    [Theory]
    [InlineData(false, 1f)]
    [InlineData(false, 60000f)]
    [InlineData(true, 1f)]
    public async Task ABrightColourMadeStrongerKeepsItsBrightness(bool everywhere, float scale)
    {
        static (float R, float G, float B) WithAKnot(int x, int y) => (x, y) == (10, 30) ? (0.95f, 0.5f, 0.4f) : Picture(x, y);

        var (_, image, _, _) = await RunAsync(new SaturateOperation(), new SaturateSettings { Amount = 2f, Everywhere = everywhere }, Write("m", WithAKnot, scale));

        var (r, g, b) = At(image, 10, 30);
        (r / scale).ShouldBe(1f, 1e-3f, "its red stands at the top");
        (LumaWeighting.Rec709.ToLuma(r, g, b) / scale).ShouldBe(LumaWeighting.Rec709.ToLuma(0.95f, 0.5f, 0.4f), 1e-3f);
        (g / b).ShouldBeGreaterThan(0.5f / 0.4f, "and it has more colour than it had");
    }

    /// <summary>A palette as a step (#3062): its formula on every pixel, on the scale the picture came in, and the header no longer asks for
    /// one, or a viewer would put it on again.</summary>
    [Theory]
    [InlineData(1f, LinePalette.Foraxx)]
    [InlineData(60000f, LinePalette.Foraxx)]
    [InlineData(1f, LinePalette.OrangeAzure)]
    public async Task ThePaletteStepMixesTheColoursOfTheTwoLinesAndTakesTheChoiceOffTheHeader(float scale, LinePalette palette)
    {
        var meta = new ImageMeta { Colours = PictureColours.Foraxx, Instrument = "SVBONY SV605CC", SensorType = SensorType.Color, Filter = Filter.FromName("Optolong L-Ultimate 3nm") };

        var (outcome, image, wcs, said) = await RunAsync(new PaletteOperation(), new PaletteSettings { Palette = palette }, Write("m", Picture, scale, meta));

        outcome.ShouldBe(OperationOutcome.Done);
        var (r, g, b) = At(image, 10, 30);
        var (inGreen, inBlue) = palette is LinePalette.Foraxx ? (MathF.Pow(0.6f * 0.4f, 1f - (0.6f * 0.4f)), 0f) : (0.3f, 0.1f);
        (r / scale).ShouldBe(0.6f, 1e-5f, "red is the hydrogen");
        (b / scale).ShouldBe((inBlue * 0.6f) + ((1f - inBlue) * 0.4f), 1e-5f, "blue is the oxygen, and what the palette adds of the hydrogen");
        (g / scale).ShouldBe((inGreen * 0.6f) + ((1f - inGreen) * 0.4f), 1e-4f, "and green with the palette's own share, Foraxx's by how much of both is there");
        wcs.ShouldNotBeNull().CRPix1.ShouldBe(30, 1e-9);
        image.ShouldNotBeNull().ImageMeta.Colours.ShouldBe(PictureColours.Auto);
        var words = palette.Words;
        said.ShouldContain(line => line.Contains(words));
        LinePalette.Foraxx.Words.ShouldContain("thecoldestnights.com", Case.Sensitive, "its author asks to be credited");
        said.ShouldNotContain(static line => line.Contains("lets more through"), "this filter passes the two lines only");
    }

    [Fact]
    public async Task ThePaletteStepSaysWhatItIsNotMadeFor()
    {
        var broadband = new ImageMeta { Instrument = "SVBONY SV605CC", SensorType = SensorType.Color, Filter = Filter.FromName("Optolong L-Quad Enhance") };

        var (outcome, _, _, said) = await RunAsync(new PaletteOperation(), new PaletteSettings(), Write("m", Picture, meta: broadband));

        outcome.ShouldBe(OperationOutcome.Done, "it is the person's picture");
        said.ShouldContain(static line => line.Contains("lets more through"));

        var grey = Path.Combine(_folders.Create("tone").FullName, "grey.fits");
        new Image([new float[Size, Size]], BitDepth.Float32, 1f, 0f, 0f, default).WriteToFitsFile(grey, Solved());
        (await RunAsync(new PaletteOperation(), new PaletteSettings(), grey)).Outcome.Message.ShouldContain("not colour");
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(60000f)]
    public async Task TheHighlightsComeDownAndTheRestStays(float scale)
    {
        var (_, image, _, _) = await RunAsync(new CompressHighlightsOperation(), new CompressHighlightsSettings(), Write("m", Picture, scale));

        At(image, 50, 50).R.ShouldBe(0.85f * scale, 1e-4f * scale, "halfway between the knee at 0.7 and white");
        At(image, 10, 30).R.ShouldBe(0.6f * scale, 1e-5f * scale);
        At(image, 10, 5).R.ShouldBe(Sky * scale, 1e-5f * scale);
        image.ShouldNotBeNull().MaxValue.ShouldBe(0.85f * scale, 1e-4f * scale, "the file states the peak it holds");
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(60000f)]
    public async Task TheSkyComesDownToTheShareItKeeps(float scale)
    {
        // A white pixel, so an ADU image's full scale is its white.
        var flat = Write("m", static (x, y) => (x, y) == (0, 0) ? (1f, 1f, 1f) : y is >= 20 and < 40 ? (0.5f, 0.5f, 0.5f) : (Sky, Sky, Sky), scale);

        var (_, image, _, _) = await RunAsync(new ReduceBackgroundOperation(), new ReduceBackgroundSettings { Keep = 0.4, Sky = Sky }, flat);

        (At(image, 10, 5).R / scale).ShouldBe(0.4f * Sky, 1e-4f);
        (At(image, 10, 30).R / scale).ShouldBe(0.5f, 1e-4f, "the middle stays");
        (At(image, 0, 0).R / scale).ShouldBe(1f, 1e-4f);

        // Not told how bright the sky is, the step measures it, to a 256th of white.
        var (_, measured, _, said) = await RunAsync(new ReduceBackgroundOperation(), new ReduceBackgroundSettings { Keep = 0.4 }, flat);
        (At(measured, 10, 5).R / scale).ShouldBe(0.4f * Sky, 4e-3f);
        said.ShouldContain(static line => line.Contains("the sky from 0.25"));
    }

    [Fact]
    public async Task ASkyNobodyCouldDarkenIsRefusedWithWhatToDo()
    {
        var bright = Write("m", static (_, _) => (0.8f, 0.8f, 0.8f));

        var (outcome, _, _, _) = await RunAsync(new ReduceBackgroundOperation(), new ReduceBackgroundSettings(), bright);

        outcome.Message.ShouldNotBeNull().ShouldContain("--sky");
    }

    [Fact]
    public async Task ALinearImageIsTakenAndTheStepSaysSo()
    {
        var (outcome, _, _, said) = await RunAsync(new CompressHighlightsOperation(), new CompressHighlightsSettings(), Write("m", static (_, _) => (0.002f, 0.002f, 0.002f)));

        outcome.ShouldBe(OperationOutcome.Done);
        said.ShouldContain(static line => line.Contains("looks linear"));
    }

    /// <summary>Each form is its own arithmetic, on 0 to 1 and in ADU alike, where the screen and the product are taken against one white.</summary>
    [Theory]
    [InlineData(MixForm.Average, null, 0.4f)]
    [InlineData(MixForm.Average, 0.25f, 0.5f)]
    [InlineData(MixForm.Add, null, 0.8f)]
    [InlineData(MixForm.Subtract, null, 0.4f)]
    [InlineData(MixForm.Multiply, null, 0.12f)]
    [InlineData(MixForm.Screen, null, 0.68f)]
    [InlineData(MixForm.Screen, 0.5f, 0.64f)]
    [InlineData(MixForm.Unscreen, null, 0.5f)]
    public async Task EachFormIsItsArithmetic(MixForm form, float? amount, float expected)
    {
        foreach (var scale in new[] { 1f, 50000f })
        {
            // Both reach white in a corner, so an ADU image's full scale is the same for the two.
            var first = Write("a", static (x, y) => (x, y) == (0, 0) ? (1f, 1f, 1f) : (0.6f, 0.6f, 0.6f), scale);
            var second = Write("b", static (x, y) => (x, y) == (0, 0) ? (1f, 1f, 1f) : (0.2f, 0.2f, 0.2f), scale);

            var (_, image, wcs, said) = await RunAsync(new MixOperation(), new MixSettings { Form = form, Amount = amount }, first, second);

            (At(image, 10, 10).G / scale).ShouldBe(expected, 1e-4f, $"at a scale of {scale}");
            wcs.ShouldNotBeNull().CRPix1.ShouldBe(30, 1e-9);
            said.ShouldNotContain(static line => line.Contains("align"));
        }
    }

    /// <summary>A sum of two images on 0 to 1 goes past 1 and is still on their scale, and its file says so.</summary>
    [Fact]
    public async Task ASumPastWhiteIsStillOnItsInputsScale()
    {
        var first = Write("a", static (_, _) => (0.9f, 0.9f, 0.9f));
        var second = Write("b", static (_, _) => (0.8f, 0.8f, 0.8f));

        var (_, image, _, _) = await RunAsync(new MixOperation(), new MixSettings { Form = MixForm.Add }, first, second);

        image.ShouldNotBeNull().MaxValue.ShouldBe(1.7f, 1e-4f);
        image.ImageMeta.UnitReferred.ShouldBeTrue();
    }

    [Fact]
    public async Task ImagesThatDoNotCompareAreRefused()
    {
        var unit = Write("a", Picture);
        (await RunAsync(new MixOperation(), new MixSettings(), unit, Write("adu", Picture, 60000f))).Outcome.Message.ShouldNotBeNull().ShouldContain("do not compare");
        (await RunAsync(new MixOperation(), new MixSettings(), unit, Write("small", Picture, size: 60))).Outcome.Message.ShouldNotBeNull().ShouldContain("image align");
    }

    [Fact]
    public async Task TwoPointingsAreMixedAndTheStepSaysSo()
    {
        var (outcome, _, _, said) = await RunAsync(new MixOperation(), new MixSettings(), Write("a", Picture), Write("b", Picture, wcs: Solved(42)));

        outcome.ShouldBe(OperationOutcome.Done);
        said.ShouldContain(static line => line.Contains("12 pixels apart"));
    }

    [Fact]
    public void SettingsThatMeanNothingAreRefused()
    {
        new SaturateOperation().Refusal(new SaturateSettings { Amount = 1f }).ShouldNotBeNull();
        new SaturateOperation().Refusal(new SaturateSettings { Amount = -1f }).ShouldNotBeNull();
        new SaturateOperation().Refusal(new SaturateSettings { Amount = float.NaN }).ShouldNotBeNull();
        new CompressHighlightsOperation().Refusal(new CompressHighlightsSettings { Knee = 1 }).ShouldNotBeNull();
        new CompressHighlightsOperation().Refusal(new CompressHighlightsSettings { Amount = 0 }).ShouldNotBeNull();
        new ReduceBackgroundOperation().Refusal(new ReduceBackgroundSettings { Keep = 1 }).ShouldNotBeNull();
        new ReduceBackgroundOperation().Refusal(new ReduceBackgroundSettings { Sky = 0.5 }).ShouldNotBeNull();
        new MixOperation().Refusal(new MixSettings { Amount = 0f }).ShouldNotBeNull();
        new MixOperation().Refusal(new MixSettings { Form = (MixForm)9 }).ShouldNotBeNull();
        new PaletteOperation().Refusal(new PaletteSettings { Palette = (LinePalette)9 }).ShouldNotBeNull();
    }
}

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Cli.View;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A palette for two lines with one click (<see cref="PaletteLook"/>): a linear picture of a colour camera behind a filter for two lines, drawn as the steps write it one after
/// the other (lines apart, each colour stretched by itself, lines equally bright, the palette), without a second copy of it.
/// </summary>
public class PaletteLookTests(ITestOutputHelper output)
{
    internal const int Size = 640;
    private const double Sky = 0.02, Grain = 0.0003;
    private const string TwoLines = "Optolong L-Ultimate 3nm";

    internal static ImageMeta Osc(bool isBalanced, string filter = TwoLines) => new()
    {
        Instrument = "ZWO ASI533MC Pro",
        SensorType = SensorType.Color,
        FrameType = FrameType.Light,
        Filter = Filter.FromName(filter),
        ColourCalibration = new ColourCalibration(0.7f, 1f, 0.9f, ColourCalibrationSource.Spcc, Applied: isBalanced) { White = ColourWhite.SunLikeStar },
        TargetRA = double.NaN,
        TargetDec = double.NaN,
    };

    // A nebula of hydrogen, one of oxygen half over it and 200 stars, as the camera sees them: a part of each line in the colour that holds the other one.
    internal static async Task<Image> LinearAsync(ImageMeta meta, double oxygen = 0.003, float unit = 1f, int border = 0, int stars = 200, double leaks = 1, double oxygensWidth = 110, double redSky = Sky)
    {
        var (found, why) = await LineLeak.OfAsync(Osc(isBalanced: true), 3, TestContext.Current.CancellationToken);
        var leak = found.ShouldNotBeNull(why);
        var (r, g, b) = meta.ColourCalibration is { Applied: false, Gains: var gains } ? gains : (1f, 1f, 1f);
        var rng = new Random(11);
        var all = Enumerable.Range(0, stars).Select(_ => (X: 8 + (rng.NextDouble() * (Size - 16)), Y: 8 + (rng.NextDouble() * (Size - 16)), Light: 0.002 * Math.Pow(300, rng.NextDouble()))).ToArray();
        var starlight = new double[Size, Size];
        foreach (var (atX, atY, light) in all)
        {
            for (var y = (int)atY - 7; y <= (int)atY + 7; y++)
            {
                for (var x = (int)atX - 7; x <= (int)atX + 7; x++)
                {
                    starlight[y, x] += light * Glow(x, y, atX, atY, 1.6);
                }
            }
        }

        var planes = new[] { new float[Size, Size], new float[Size, Size], new float[Size, Size] };
        for (var y = 0; y < Size; y++)
        {
            for (var x = border; x < Size; x++)
            {
                var (h, o, s) = (0.01 * Glow(x, y, 270, 280, 110), oxygen * Glow(x, y, 380, 350, oxygensWidth), starlight[y, x]);
                planes[0][y, x] = Seen(h + (leaks * leak.OxygenInRed * o) + s, r, redSky);
                planes[1][y, x] = Seen(o + (leaks * leak.InGreen * h) + s, g, Sky);
                planes[2][y, x] = Seen(o + (leaks * leak.InBlue * h) + s, b, Sky);
            }
        }

        return new Image(planes, BitDepth.Float32, unit, 0f, 0f, meta).WithObservedRange();

        float Seen(double light, double gain, double sky) => (float)(unit * (sky + ((light + Noise()) / gain)));

        double Noise() => Grain * Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());
    }

    /// <summary>
    /// A file that is opened is shown as the steps write it, and the picture <c>tianwen view</c> puts into a terminal is the one every other way to look at it shows, its
    /// stretch and its palette included.
    /// </summary>
    [Fact]
    public async Task ATerminalShowsTheSamePicture()
    {
        var ct = TestContext.Current.CancellationToken;
        using var folders = new TempFolders();
        var path = Path.Combine(folders.Create("foraxx-view-").FullName, "nebula.fits");
        var picture = await LinearAsync(Osc(isBalanced: false));
        picture.WriteToFitsFile(path);
        var (leak, _) = await LineLeak.OfAsync(picture.ImageMeta, 3, ct);
        var written = StepByStep(picture, leak.ShouldNotBeNull(), balance: (0.7f, 1f, 0.9f), out _);
        var document = (await AstroImageDocument.OpenAsync(path, cancellationToken: ct)).ShouldNotBeNull();
        await document.ReadPaletteLookAsync(StretchMode.Foraxx, cancellationToken: ct);
        var state = new ViewerState { StretchMode = StretchMode.Foraxx, StretchParameters = new StretchParameters(0.15, -3), BackgroundReduceEnabled = false };
        var (terminal, expected) = (new ConsoleImageRenderer(Size, Size), new byte[Size * Size * 4]);

        terminal.RenderImage(document, state);
        var stretch = document.ComputeStretchUniforms(state.StretchMode, state.StretchParameters);
        document.UnstretchedImage.RenderStretchedRgba(stretch, expected);

        (stretch.Lines.IsNone, stretch.Oxygen.IsNone).ShouldBe((false, false), "premise: the whole look");
        terminal.Surface.Pixels.Zip(expected, static (a, b) => Math.Abs(a - b)).Max().ShouldBeLessThan(2);
        var (largest, mean) = Apart(Drawn(document.UnstretchedImage, stretch), written);
        output.WriteLine($"off the steps by {largest:F2} levels of 255 at most, {mean:F3} on average");
        largest.ShouldBeLessThan(0.5, "of a level");
    }

    /// <summary>
    /// Boost turns about the sky that is drawn and darkens it. The lines apart have a darkest value of their own, which the stretch takes off, and the sky it turns
    /// about was measured above the mixed picture's: the level lay below the drawn sky, and Boost lifted the sky.
    /// </summary>
    [Fact]
    public async Task BoostDoesNotLiftTheSky()
    {
        var ct = TestContext.Current.CancellationToken;
        var document = await AstroImageDocument.AdoptImageAsync(await LinearAsync(Osc(isBalanced: true)), cancellationToken: ct);
        await document.ReadPaletteLookAsync(StretchMode.Foraxx, cancellationToken: ct);
        var stretch = document.ComputeStretchUniforms(StretchMode.Foraxx, new StretchParameters(0.15, -3));

        var pivot = stretch.ComputePostStretchBackground(document.PerChannelBackground, document.LumaBackground);
        var drawn = Drawn(document.UnstretchedImage, stretch);

        // The corner away from both nebulae.
        var sky = new float[80 * 80];
        for (var y = 0; y < 80; y++)
        {
            for (var x = 0; x < 80; x++)
            {
                var at = ((y * Size) + Size - 80 + x) * 4;
                sky[(y * 80) + x] = ((0.2126f * drawn[at]) + (0.7152f * drawn[at + 1]) + (0.0722f * drawn[at + 2])) / 65535f;
            }
        }
        Array.Sort(sky);
        var median = sky[sky.Length / 2];
        output.WriteLine($"the sky is drawn at {median:F4}, Boost turns about {pivot:F4}");

        stretch.Lines.IsNone.ShouldBeFalse("premise: the lines are apart");
        pivot.ShouldBe(median, 0.005f);
        Image.ApplyBoost(median, 0.5f, pivot).ShouldBeLessThanOrEqualTo(median);
    }

    /// <summary>A raw sub is one plane in the viewer, whose colours are made where it is drawn: it gets the whole look too.</summary>
    [Fact]
    public async Task ARawBayerSubGetsTheWholeLook()
    {
        var ct = TestContext.Current.CancellationToken;
        var colour = await LinearAsync(Osc(isBalanced: true));
        var mosaic = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                mosaic[y, x] = colour[(y & 1) + (x & 1), y, x];
            }
        }
        var document = await AstroImageDocument.AdoptImageAsync(
            new Image([mosaic], BitDepth.Float32, 1f, 0f, 0f, colour.ImageMeta with { SensorType = SensorType.RGGB }).WithObservedRange(), cancellationToken: ct);
        document.UnstretchedImage.ChannelCount.ShouldBe(1, "premise: a mosaic");
        document.LacksPaletteLook(StretchMode.Foraxx).ShouldBeTrue();

        await document.ReadPaletteLookAsync(StretchMode.Foraxx, cancellationToken: ct);
        var stretch = document.ComputeStretchUniforms(StretchMode.Foraxx, new StretchParameters(0.15, -3));

        document.LacksPaletteLook(StretchMode.Foraxx).ShouldBeFalse();
        (stretch.Palette, stretch.Lines.IsNone, stretch.Oxygen.IsNone).ShouldBe((LinePalette.Foraxx, false, false));
    }

    private static double Glow(int x, int y, double atX, double atY, double wide) => Math.Exp(-(((x - atX) * (x - atX)) + ((y - atY) * (y - atY))) / (2 * wide * wide));

    private static StretchUniforms Stretch(Image of, ChannelStretchStats[] stats, StretchMode mode, (float R, float G, float B)? balance, double background = 0.15)
        => StretchSolver.ComputeStretchUniforms(mode, new StretchParameters(background, -3), stats, lumaStats: null, of.MaxValue, balance, imageUnitReferred: of.IsUnitReferred);

    // The steps, one picture after the other; without the first where it is not known what takes the lines apart.
    private static Image StepByStep(Image picture, LineLeak? leak, (float R, float G, float B)? balance, out Image.LineLift? lift, double background = 0.15, LinePalette palette = LinePalette.Foraxx)
    {
        var apart = leak is { } known ? picture.WithLinesApart(known.NoMoreThanIn(picture)) : picture;
        var stretch = Stretch(picture, StretchSolver.CollectPerChannelStats(apart, 3), StretchMode.Unlinked, balance, background);
        var planes = new[] { new float[Size, Size], new float[Size, Size], new float[Size, Size] };
        for (var c = 0; c < 3; c++)
        {
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    planes[c][y, x] = Image.StretchChannelCpu(apart[c, y, x], c, stretch);
                }
            }
        }

        var level = new Image(planes, BitDepth.Float32, 1f, 0f, 0f, apart.ImageMeta).WithLinesEquallyBright(ColourChannel.Red, 1, oneOxygen: true, out var lifts);
        lift = lifts.Length > 0 ? lifts[0] : null;
        return level.WithPalette(palette);
    }

    private static ushort[] Drawn(Image picture, in StretchUniforms stretch)
    {
        var rgba = new ushort[Size * Size * 4];
        picture.RenderStretchedRgba16(stretch, rgba);
        return rgba;
    }

    // How far the drawn picture lies from the written one, in levels of a screen.
    private static (double Largest, double Mean) Apart(ushort[] drawn, Image written)
    {
        var (largest, sum) = (0.0, 0.0);
        for (var i = 0; i < Size * Size; i++)
        {
            for (var c = 0; c < 3; c++)
            {
                var off = Math.Abs((drawn[(i * 4) + c] / 65535.0) - Math.Clamp(written.GetChannelSpan(c)[i], 0f, 1f)) * 255;
                (largest, sum) = (Math.Max(largest, off), sum + off);
            }
        }
        return (largest, sum / (3 * Size * Size));
    }

    /// <summary>
    /// One click shows what the steps write, whether the balance is in the pixels or still to be applied, in whatever units the picture is, and where the picture shows less
    /// of the other line than its camera's curves say.
    /// </summary>
    [Theory]
    [InlineData(true, 1f, 1, LinePalette.Foraxx)]
    [InlineData(false, 1f, 1, LinePalette.Foraxx)]
    [InlineData(false, 60000f, 1, LinePalette.Foraxx)]
    [InlineData(true, 1f, 0.5, LinePalette.Foraxx)]
    [InlineData(false, 1f, 1, LinePalette.RedTeal)]
    [InlineData(false, 1f, 1, LinePalette.NaturalMix)]
    public async Task OneClickShowsWhatTheStepsWrite(bool isBalanced, float unit, double leaks, LinePalette palette)
    {
        var ct = TestContext.Current.CancellationToken;
        var picture = await LinearAsync(Osc(isBalanced), unit: unit, oxygen: leaks < 1 ? 0.0008 : 0.003, leaks: leaks);
        (float, float, float)? balance = isBalanced ? null : (0.7f, 1f, 0.9f);
        var (leak, _) = await LineLeak.OfAsync(picture.ImageMeta, 3, ct);
        var written = StepByStep(picture, leak.ShouldNotBeNull(), balance, out var lift, palette: palette);

        var look = await PaletteLook.OfAsync(picture, picture.ImageMeta, ct);
        var stretch = look.On(Stretch(picture, look.Stats, palette.Mode, balance));
        var (largest, mean) = Apart(Drawn(picture, stretch), written);

        output.WriteLine($"{look.Words}; {stretch.Oxygen.Words}; the step lifts {lift?.Lift:F3} times; off by {largest:F2} levels of 255 at most, {mean:F3} on average");
        lift.ShouldNotBeNull().Lift.ShouldBeGreaterThan(1.5, "premise: the oxygen is faint");
        (leak.ShouldNotBeNull().NoMoreThanIn(picture).Words != leak.ShouldNotBeNull().Words).ShouldBe(leaks < 1, "premise: whether it shows less than the curves say");
        largest.ShouldBeLessThan(0.5, "of a level, which nobody sees");
    }

    /// <summary>Where it is not known what the colours see of each other's line, they stay as they are, which is said, and the rest is done as the steps do it.</summary>
    [Theory]
    [InlineData(TwoLines, false, "no white balance measured from its stars")]
    [InlineData("My duo band", true, "no filter whose curve is known here")]
    public async Task WhereTheLinesCannotBeToldApartTheRestIsDone(string filter, bool isBalanced, string why)
    {
        var ct = TestContext.Current.CancellationToken;
        var drawn = await LinearAsync(Osc(isBalanced: true));
        var meta = Osc(isBalanced: true, filter) with { ColourCalibration = isBalanced ? Osc(isBalanced: true).ColourCalibration : null };
        var written = StepByStep(drawn, leak: null, balance: null, out var lift);

        var look = await PaletteLook.OfAsync(drawn, meta, ct);
        var stretch = look.On(Stretch(drawn, look.Stats, StretchMode.Foraxx, balance: null));

        look.Lines.IsNone.ShouldBeTrue();
        look.Words.ShouldStartWith("lines left as they are: ");
        look.Words.ShouldContain(why);
        lift.ShouldNotBeNull().Lift.ShouldBeGreaterThan(1.1, "premise: there is something to lift");
        Apart(Drawn(drawn, stretch), written).Largest.ShouldBeLessThan(0.2);
    }

    /// <summary>
    /// A raw photo's palette is worked out in colours that are made for that alone, and laid over the photo, whose sky begins at its own darkest value. A demosaic goes below that in the grain of
    /// a sky, and says the photo's range all the same.
    /// </summary>
    [Theory]
    [InlineData(DebayerAlgorithm.VNG)]
    [InlineData(DebayerAlgorithm.AHD)]
    [InlineData(DebayerAlgorithm.MHC)]
    [InlineData(DebayerAlgorithm.MHCHeld)]
    public async Task TheColoursOfARawPhotoSayThePhotosOwnRange(DebayerAlgorithm demosaic)
    {
        var (mosaic, grain) = (new float[40, 40], new Random(3));
        for (var i = 0; i < mosaic.Length; i++)
        {
            mosaic[i / 40, i % 40] = (float)(0.1 + (0.02 * grain.NextDouble()));
        }

        var photo = new Image([mosaic], BitDepth.Float32, 1f, 0f, 0f, Osc(isBalanced: true) with { SensorType = SensorType.RGGB }).WithObservedRange();
        var colours = await photo.DebayerAsync(demosaic, cancellationToken: TestContext.Current.CancellationToken);

        var (least, most) = Image.ObservedRange([colours.GetChannelArray(0), colours.GetChannelArray(1), colours.GetChannelArray(2)]);
        output.WriteLine($"{demosaic}: {least} to {most}, the photo {photo.MinValue} to {photo.MaxValue}");
        (least, most).ShouldNotBe((photo.MinValue, photo.MaxValue), "premise: its values go elsewhere");
        (colours.MinValue, colours.MaxValue).ShouldBe((photo.MinValue, photo.MaxValue));
    }

    /// <summary>A night of hydrogen alone: what there is of oxygen is noise, and lifting that to the brightness of the hydrogen would be all there is to see.</summary>
    [Fact]
    public async Task HardlyAnyOxygenIsNotLifted()
    {
        var ct = TestContext.Current.CancellationToken;
        var picture = await LinearAsync(Osc(isBalanced: true), oxygen: 0);
        var (leak, _) = await LineLeak.OfAsync(picture.ImageMeta, 3, ct);
        var written = StepByStep(picture, leak.ShouldNotBeNull(), balance: null, out _);

        var look = await PaletteLook.OfAsync(picture, picture.ImageMeta, ct);
        var stretch = look.On(Stretch(picture, look.Stats, StretchMode.Foraxx, balance: null));

        stretch.Oxygen.IsNone.ShouldBeTrue();
        stretch.Oxygen.Words.ShouldContain("hardly any oxygen");
        Apart(Drawn(picture, stretch), written).Largest.ShouldBeLessThan(0.2);
    }

    /// <summary>The oxygen is made as bright as the hydrogen is under the stretch the picture is shown with, and not under the one it was shown with before.</summary>
    [Fact]
    public async Task TheOxygensCurveGoesWithTheStretch()
    {
        var ct = TestContext.Current.CancellationToken;
        var picture = await LinearAsync(Osc(isBalanced: true));
        var (leak, _) = await LineLeak.OfAsync(picture.ImageMeta, 3, ct);
        var look = await PaletteLook.OfAsync(picture, picture.ImageMeta, ct);
        var (dark, bright) = (Stretch(picture, look.Stats, StretchMode.Foraxx, null, 0.08), Stretch(picture, look.Stats, StretchMode.Foraxx, null, 0.3));

        look.On(dark).Oxygen.ShouldNotBe(look.On(bright).Oxygen);
        foreach (var (stretch, background) in new[] { (dark, 0.08), (bright, 0.3), (dark, 0.08) })
        {
            var written = StepByStep(picture, leak.ShouldNotBeNull(), balance: null, out _, background);
            Apart(Drawn(picture, look.On(stretch)), written).Largest.ShouldBeLessThan(0.3, $"a sky at {background}");
        }
    }

    /// <summary>
    /// A master is exactly zero where no frame reached, and that is black, whatever is taken off or added to the colours elsewhere: under a sky that is bright in red, green
    /// gets more than the whole of its own. Nor does a border that is wider than the part of a picture nobody reads, a tenth, count as its sky.
    /// </summary>
    [Theory]
    [InlineData(40, Sky)]
    [InlineData(200, Sky)]
    [InlineData(40, 0.3)]
    public async Task WhereNoFrameReachedItStaysBlack(int border, double redSky)
    {
        var ct = TestContext.Current.CancellationToken;
        var picture = await LinearAsync(Osc(isBalanced: true), border: border, redSky: redSky);
        var (leak, _) = await LineLeak.OfAsync(picture.ImageMeta, 3, ct);
        var written = StepByStep(picture, leak.ShouldNotBeNull(), balance: null, out _);

        var look = await PaletteLook.OfAsync(picture, picture.ImageMeta, ct);
        var drawn = Drawn(picture, look.On(Stretch(picture, look.Stats, StretchMode.Foraxx, balance: null)));

        var (black, inside) = (0, 0);
        for (var i = 0; i < Size * Size; i++)
        {
            var isBlack = drawn[i * 4] == 0 && drawn[(i * 4) + 1] == 0 && drawn[(i * 4) + 2] == 0;
            black += i % Size < border && isBlack ? 1 : 0;
            inside += i % Size >= border && isBlack ? 1 : 0;
        }
        black.ShouldBe(border * Size);
        inside.ShouldBeLessThan(Size, "the sky is not black");
        Apart(drawn, written).Largest.ShouldBeLessThan(0.2);
    }

    /// <summary>
    /// "Normalize" brings the brightest of a picture to white, in whatever units the picture is, and through the palette too. A picture in a camera's units was left as it
    /// was: its brightest was read as a part of 65535 and then divided by the picture's range once more.
    /// </summary>
    /// <remarks>In the last two the oxygen is a small bright nebula, which is the brightest of the picture once it is lifted, and only then.</remarks>
    [Theory]
    [InlineData(StretchMode.Unlinked, 1f, false)]
    [InlineData(StretchMode.Unlinked, 60000f, false)]
    [InlineData(StretchMode.Foraxx, 1f, false)]
    [InlineData(StretchMode.Foraxx, 60000f, false)]
    [InlineData(StretchMode.Foraxx, 1f, true)]
    [InlineData(StretchMode.Foraxx, 60000f, true)]
    public async Task NormalizeBringsTheBrightestToWhite(StretchMode mode, float unit, bool isSmallAndBright)
    {
        var ct = TestContext.Current.CancellationToken;
        // No stars: their cores are white already.
        var picture = await LinearAsync(Osc(isBalanced: true), oxygen: isSmallAndBright ? 0.008 : 0.003, unit: unit, stars: 0, oxygensWidth: isSmallAndBright ? 50 : 110);
        var look = await PaletteLook.OfAsync(picture, picture.ImageMeta, ct);
        var stretch = mode is StretchMode.Foraxx
            ? look.On(Stretch(picture, look.Stats, mode, balance: null))
            : Stretch(picture, StretchSolver.CollectPerChannelStats(picture, 3), mode, balance: null);
        var before = Brightest(stretch);

        var scale = Image.PredictPostStretchMaxScale(stretch, [.. Enumerable.Range(0, 3).Select(c => picture.Statistics(c))]);
        var after = Brightest(stretch with { NormalizeScale = scale });

        output.WriteLine($"brought up {scale:F3} times, the brightest from {before:F3} to {after:F3}");
        before.ShouldBeLessThan(0.9, "premise: there is room above the brightest");
        (Brightest(stretch with { Palette = null }) < 0.95 * before).ShouldBe(isSmallAndBright, "premise: whether the palette makes something brighter than it was");
        after.ShouldBeInRange(0.9, 1);
        // The brightest of each colour are taken for one pixel, which they need not be, so it is not exact.
        (before * scale).ShouldBeInRange(0.9, 1.05, "much brighter than white would cut off what stands above it");

        double Brightest(StretchUniforms by) => Drawn(picture, by).Where(static (_, at) => at % 4 != 3).Max() / 65535.0;
    }

    /// <summary>A picture for a bright screen keeps the light that an ordinary one shows as white, and how much of it is told by the palette's colours with the lines apart.</summary>
    [Theory]
    [InlineData(LinePalette.Foraxx)]
    [InlineData(LinePalette.NaturalMix)]
    public async Task ThePictureForBrightScreensIsThePalettes(LinePalette chosen)
    {
        var ct = TestContext.Current.CancellationToken;
        // Stars up to three times as bright as white, under a stretch that leaves a value where it is but for its midtones.
        var picture = await LinearAsync(Osc(isBalanced: true), unit: 5f);
        var (leak, _) = await LineLeak.OfAsync(picture.ImageMeta, 3, ct);
        var look = await PaletteLook.OfAsync(picture, picture.ImageMeta, ct);
        var plain = new StretchUniforms(StretchMode.Unlinked, 1f, default, default, (0.2f, 0.2f, 0.2f), (1f, 1f, 1f), (1f, 1f, 1f));
        var palette = plain with { Palette = chosen, Lines = look.Lines };
        var (ordinary, shown, written) = (Drawn(picture, palette), new float[Size * Size * 3], new float[Size * Size * 3]);

        picture.RenderHdrLinearRgb(palette, ordinary, shown, headroom: 4f);
        picture.WithLinesApart(leak.ShouldNotBeNull().NoMoreThanIn(picture)).WithPalette(chosen).RenderHdrLinearRgb(plain, ordinary, written, headroom: 4f);

        shown.Max().ShouldBeGreaterThan(1.5f, "premise: some of it is brighter than white");
        shown.Zip(written, static (a, b) => Math.Abs(a - b)).Max().ShouldBeLessThan(1e-3f);
    }
}

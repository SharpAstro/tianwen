using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SharpAstro.Png;
using Shouldly;
using TianWen.Cli;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.ColorCalibration;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// How a picture gets its colours, as a choice (#3062, <c>docs/plans/narrowband-colour.md</c> ADR-14 and ADR-15): the balance measured from the
/// stars, each colour by itself, or a palette for two lines; and what the balance holds to be white. What is chosen, where it is written, and that
/// every host draws it.
/// </summary>
public sealed class PictureColoursTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private const string Broadband = "Optolong L-Quad Enhance";
    private const string LineSelective = "Optolong L-Ultimate 3nm";

    private static readonly ColourCalibration Stated = new(0.6f, 1f, 1.02f, ColourCalibrationSource.Spcc) { White = ColourWhite.SunLikeStar };

    private static ImageMeta Osc(string filterName) => new()
    {
        Instrument = "SVBONY SV605CC",
        SensorType = SensorType.Color,
        Filter = Filter.FromName(filterName),
    };

    private const int Size = 96;
    private const int Edge = 24;

    // A level sky with a little noise, and in the middle a patch of nebula that is brighter by a known amount in each colour. Red is the
    // noisiest colour, as it is behind a camera's red filter.
    // Of a frame this small the scan for the sky (Image.FindBackgroundRegion) looks at one square, which "darker" takes light from.
    private static Image Nebula(ImageMeta meta, float red = 0.05f, float green = 0.02f, float blue = 0.02f, float[]? sky = null, float[]? grain = null,
        float[]? darker = null)
    {
        sky ??= [0.030f, 0.024f, 0.022f];
        grain ??= [0.0016f, 0.0008f, 0.0010f];
        float[] light = [red, green, blue];
        var planes = new float[3][,];
        for (var c = 0; c < 3; c++)
        {
            var plane = new float[Size, Size];
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    var inside = x is >= Edge and < Size - Edge && y is >= Edge and < Size - Edge;
                    // Steps of a fixed pattern, so the noise is the same in every run and its spread is known.
                    var noise = grain[c] * ((((x * 7) + (y * 13) + (c * 5)) % 11) - 5) / 5f;
                    plane[y, x] = sky[c] + noise + (inside && Bright(x, y) ? light[c] : 0f) - (x < Edge + 12 && y < Edge + 12 ? darker?[c] ?? 0f : 0f);
                }
            }

            planes[c] = plane;
        }

        return new Image(planes, BitDepth.Float32, maxValue: 1f, minValue: 0f, pedestal: 0f, meta);

        // A third of the frame, so the sky is still its median.
        static bool Bright(int x, int y) => ((x - (Size / 2)) * (x - (Size / 2))) + ((y - (Size / 2)) * (y - (Size / 2))) < Edge * Edge;
    }

    private static MasterPreviewRenderer Renderer(PictureColours colours = PictureColours.Auto, ColourWhite? white = null, ICelestialObjectDB? catalogue = null)
        => new(catalogue, NullLogger.Instance) { Colours = colours, White = white };

    private static async Task<PreviewRender> RenderAsync(MasterPreviewRenderer renderer, Image image, (float R, float G, float B)? balance = null)
        => await renderer.RenderAsync(image, image.ImageMeta, wcs: null, statsSource: null, outputPath: string.Empty, whiteBalanceOverride: balance,
            ct: TestContext.Current.CancellationToken);

    // The nebula's colour in the picture, in the middle of the patch.
    private static (float R, float G, float B) Shown(Image image, StretchUniforms uniforms) => ShownAt(image, uniforms, (Size / 2) - 8);

    // The colour of the 16 px square whose first pixel is at (corner, corner).
    private static (float R, float G, float B) ShownAt(Image image, StretchUniforms uniforms, int corner)
    {
        var picture = new ushort[image.Width * image.Height * 4];
        image.RenderStretchedRgba16(uniforms, picture);
        double r = 0, g = 0, b = 0;
        var count = 0;
        for (var y = corner; y < corner + 16; y++)
        {
            for (var x = corner; x < corner + 16; x++)
            {
                var at = ((y * image.Width) + x) * 4;
                r += picture[at] / 65535.0;
                g += picture[at + 1] / 65535.0;
                b += picture[at + 2] / 65535.0;
                count++;
            }
        }

        return ((float)(r / count), (float)(g / count), (float)(b / count));
    }

    // ---- What the choice comes to ----

    [Theory]
    [InlineData(PictureColours.Auto, true, StretchMode.Linked)]
    [InlineData(PictureColours.Measured, true, StretchMode.Linked)]
    [InlineData(PictureColours.Separate, true, StretchMode.Unlinked)]
    [InlineData(PictureColours.Foraxx, true, StretchMode.Foraxx)]
    [InlineData(PictureColours.Auto, false, StretchMode.Unlinked)]
    [InlineData(PictureColours.Measured, false, StretchMode.Unlinked)] // with no balance there is nothing measured to show
    [InlineData(PictureColours.Foraxx, false, StretchMode.Foraxx)]
    [InlineData(PictureColours.OrangeAzure, true, StretchMode.OrangeAzure)]
    public void AChoiceIsAStretchAndAStretchPickedByHandWins(PictureColours colours, bool calibrated, StretchMode expected)
    {
        StretchMode.Auto.ResolveAuto(isColour: true, calibrated, colours: colours).ShouldBe(expected);
        StretchMode.Luma.ResolveAuto(isColour: true, calibrated, colours: colours).ShouldBe(StretchMode.Luma, "a stretch picked by hand is what the person sees");
        StretchMode.Auto.ResolveAuto(isColour: false, calibrated, colours: colours).ShouldBe(StretchMode.Linked, "a mono frame has no colours to choose");
    }

    [Fact]
    public async Task TheMeasuredBalanceReachesTheNebulaAndStretchingEachColourByItselfCancelsIt()
    {
        // The owner of a supernova remnant's mosaic, of a picture whose stars were balanced: "the SPCC doesn't flow back into the nebulosity?
        // that can't be right?". It did not, for a line filter's master was stretched colour by colour whatever its balance said.
        await FilterCurveDatabase.LoadAsync(TestContext.Current.CancellationToken);
        var image = Nebula(Osc(LineSelective));

        var measured = await RenderAsync(Renderer(), image, (0.6f, 1f, 1.02f));
        var redder = await RenderAsync(Renderer(), image, (0.9f, 1f, 1.02f));
        var separate = await RenderAsync(Renderer(PictureColours.Separate), image, (0.6f, 1f, 1.02f));
        var separateRedder = await RenderAsync(Renderer(PictureColours.Separate), image, (0.9f, 1f, 1.02f));

        var (one, other) = (Shown(image, measured.Uniforms), Shown(image, redder.Uniforms));
        output.WriteLine($"measured {one}, with more red {other}, each by itself {Shown(image, separate.Uniforms)}");
        (measured.Uniforms.Mode, separate.Uniforms.Mode).ShouldBe((StretchMode.Linked, StretchMode.Unlinked));
        one.R.ShouldBeGreaterThan(one.G + 0.05f, "half as much again of red light, balanced, is a red nebula");
        one.G.ShouldBe(one.B, 0.03f, "and as much green as blue is neither");
        other.R.ShouldBeGreaterThan(one.R + 0.03f, "a balance with more red shows a redder nebula");
        var (alone, aloneRedder) = (Shown(image, separate.Uniforms), Shown(image, separateRedder.Uniforms));
        aloneRedder.R.ShouldBe(alone.R, 0.005f, "each colour by itself: the balance is cancelled again, but for the rounding of its curve");
        aloneRedder.G.ShouldBe(alone.G, 0.005f);
    }

    /// <summary>
    /// Five of 139 enhanced masters through this filter once came out teal under one shared stretch, which is why a line filter's balance was
    /// not shown at all until 2026-12-31. An enhance leaves a fraction of the noise, and the skies are levelled at one dark place that is
    /// never quite like the rest: a black point as close as what is left of the noise stands over the colour that place was richest in. It is
    /// sized by the noise the data had (<see cref="ImageMeta.NoiseReduction"/>). The sky and the grain are those of the eta Carinae master of
    /// 2026-02-20 after its enhance, in 65535ths.
    /// </summary>
    [Fact]
    public async Task TheSkyOfAnEnhancedMasterThroughALineFilterKeepsItsRed()
    {
        await FilterCurveDatabase.LoadAsync(TestContext.Current.CancellationToken);
        var enhanced = Enhanced(noiseReduction: 3);

        var (measured, sky, nebula) = await DrawnAsync(enhanced);
        var (_, blind, _) = await DrawnAsync(Enhanced(noiseReduction: null));

        output.WriteLine($"sky {sky}, nebula {nebula}; with a black point sized by what is left of the noise the sky is {blind}");
        measured.Uniforms.Mode.ShouldBe(StretchMode.Linked, "premise: one stretch for all three");
        blind.R.ShouldBeLessThan(0.01f, "premise: this is a master that lost its red");
        sky.R.ShouldBeGreaterThan(0.05f, "red has a sky");
        nebula.R.ShouldBeGreaterThan(nebula.G + 0.03f, "and the nebula is red");

        async Task<(PreviewRender Render, (float R, float G, float B) Sky, (float R, float G, float B) Nebula)> DrawnAsync(Image image)
        {
            var render = await RenderAsync(Renderer(PictureColours.Measured), image, (1.136f, 1f, 1.860f));
            return (render, ShownAt(image, render.Uniforms, Size - 20), Shown(image, render.Uniforms));
        }

        static Image Enhanced(double? noiseReduction)
        {
            const float Step = 1f / 65535f;
            return Nebula(Osc(LineSelective) with { NoiseReduction = noiseReduction }, 40f * Step, 16f * Step, 9f * Step,
                sky: [5.08f * Step, 11.42f * Step, 6.53f * Step], grain: [1.04f * Step, 0.66f * Step, 0.40f * Step],
                // Where the skies are levelled green and blue lie a little lower than elsewhere.
                darker: [0f, 4f * Step, 3f * Step]);
        }
    }

    [Fact]
    public async Task AGuessFromTheSkyStillSaysNothingThroughALineFilter()
    {
        await FilterCurveDatabase.LoadAsync(TestContext.Current.CancellationToken);
        var image = Nebula(Osc(LineSelective));

        var guessed = await Renderer().RenderAsync(image, image.ImageMeta, wcs: null, statsSource: null, outputPath: string.Empty,
            whiteBalanceOverride: (0.6f, 1f, 1.02f), colourIsAGuess: true, ct: TestContext.Current.CancellationToken);

        guessed.Uniforms.Mode.ShouldBe(StretchMode.Unlinked);
        new WhiteBalanceSolve(Stated with { Source = ColourCalibrationSource.SkyBackground }, null, LineSelective: true).ColourIsAGuess.ShouldBeTrue();
        new WhiteBalanceSolve(Stated with { Source = ColourCalibrationSource.SkyBackground }, null, LineSelective: false).ColourIsAGuess.ShouldBeFalse();
        new WhiteBalanceSolve(Stated, null, LineSelective: true).ColourIsAGuess.ShouldBeFalse("a balance measured from the stars is a measurement there too");
    }

    [Fact]
    public async Task APictureIsColouredAsItsHeaderStatesUnlessTheRendererIsToldOtherwise()
    {
        await FilterCurveDatabase.LoadAsync(TestContext.Current.CancellationToken);
        var image = Nebula(Osc(LineSelective) with { ColourCalibration = Stated, Colours = PictureColours.Foraxx });

        var asStated = await RenderAsync(Renderer(), image);
        var asTold = await RenderAsync(Renderer(PictureColours.Measured), image);

        (asStated.Uniforms.ShownMode, asStated.Uniforms.Mode).ShouldBe((StretchMode.Foraxx, StretchMode.Unlinked), "the shader stretches it colour by colour and mixes then");
        asTold.Uniforms.ShownMode.ShouldBe(StretchMode.Linked);
        asTold.WhiteBalance.ShouldBe(Stated.Gains, "a balance the image states is shown where no star can be asked");
        asTold.Solved.ShouldBe(Stated);
    }

    // ---- The Foraxx palette ----

    [Theory]
    [InlineData(0.2f, 0.2f, 0.2f)]
    [InlineData(0.9f, 0.9f, 0.9f)]
    [InlineData(0f, 0f, 0f)]
    [InlineData(1f, 1f, 1f)]
    public void ForaxxLeavesGreyGrey(float r, float g, float b)
    {
        var grey = r;
        Image.LayPalette(ref r, ref g, ref b, LinePalette.Foraxx.Mix);
        r.ShouldBe(grey);
        g.ShouldBe(grey, 1e-6f);
        b.ShouldBe(grey, 1e-6f);
    }

    [Fact]
    public void ForaxxTurnsGoldWhereBothLinesAreStrongAndStaysBlueWhereOxygenIsAlone()
    {
        // By the published formula, with O = (2 G + B) / 3: f = (O H)^(1 - O H), G = f H + (1 - f) O.
        var (r, g, b) = (0.9f, 0.5f, 0.5f);
        Image.LayPalette(ref r, ref g, ref b, LinePalette.Foraxx.Mix);
        var f = MathF.Pow(0.45f, 0.55f);
        (r, b).ShouldBe((0.9f, 0.5f));
        g.ShouldBe((f * 0.9f) + ((1f - f) * 0.5f), 1e-6f);
        g.ShouldBeInRange(0.7f, 0.85f, "green goes most of the way to the hydrogen: gold");

        (r, g, b) = (0.05f, 0.6f, 0.6f);
        Image.LayPalette(ref r, ref g, ref b, LinePalette.Foraxx.Mix);
        g.ShouldBeInRange(0.55f, 0.6f, "with hardly any hydrogen green stays the oxygen's");
        b.ShouldBe(0.6f, 1e-6f);

        // The two greens of a camera weigh twice its blue.
        (r, g, b) = (0f, 0.6f, 0.3f);
        Image.LayPalette(ref r, ref g, ref b, LinePalette.Foraxx.Mix);
        (g, b).ShouldBe((0.5f, 0.5f));
    }

    [Fact]
    public void ThePaletteIsTheUnlinkedStretchAndOneWordMore()
    {
        ChannelStretchStats[] stats = [new(0f, 0.030f, 0.0008f), new(0f, 0.024f, 0.0004f), new(0f, 0.022f, 0.0005f)];
        var separate = StretchSolver.ComputeStretchUniforms(StretchMode.Unlinked, StretchParameters.Default, stats, lumaStats: null, imageMaxValue: 1f, noiseScale: 2);
        var palette = StretchSolver.ComputeStretchUniforms(StretchMode.Foraxx, StretchParameters.Default, stats, lumaStats: null, imageMaxValue: 1f, noiseScale: 2);

        palette.Palette.ShouldBe(LinePalette.Foraxx);
        separate.Palette.ShouldBeNull();
        (palette with { Palette = null }).ShouldBe(separate, "the noise of the data counts once, not twice");
    }

    // A picture as it is drawn, its values where a file would hold them.
    private static Image Drawn(Image image, StretchUniforms uniforms)
    {
        var picture = new ushort[image.Width * image.Height * 4];
        image.RenderStretchedRgba16(uniforms, picture);
        var planes = new[] { new float[image.Height, image.Width], new float[image.Height, image.Width], new float[image.Height, image.Width] };
        for (var i = 0; i < image.Width * image.Height; i++)
        {
            for (var c = 0; c < 3; c++)
            {
                planes[c][i / image.Width, i % image.Width] = picture[(i * 4) + c] / 65535f;
            }
        }

        return new Image(planes, BitDepth.Float32, 1f, 0f, 0f, image.ImageMeta);
    }

    /// <summary>
    /// The picture of a stack shows in one go what the steps make one after the other: its lines taken apart, each colour stretched by itself, the oxygen as bright as the
    /// hydrogen, and the palette. Where the balance is not one measured from stars, nothing says how much of one line the other's colour sees, and the lines stay as they are.
    /// </summary>
    [Theory]
    [InlineData(PictureColours.Foraxx, false)]
    [InlineData(PictureColours.Foraxx, true)]
    [InlineData(PictureColours.GoldBlue, false)]
    public async Task ThePictureHoldsWhatTheStepsMakeOneAfterTheOther(PictureColours asked, bool isAGuess)
    {
        var ct = TestContext.Current.CancellationToken;
        await FilterCurveDatabase.LoadAsync(ct);
        var image = Nebula(Osc(LineSelective), red: 0.05f, green: 0.02f, blue: 0.02f);
        var apart = image;
        if (!isAGuess)
        {
            var (leak, why) = await LineLeak.OfAsync(image.ImageMeta with { ColourCalibration = Stated }, 3, ct);
            apart = image.WithLinesApart(leak.ShouldNotBeNull(why).NoMoreThanIn(image));
        }

        var stretched = Drawn(apart, await UniformsAsync(PictureColours.Separate, apart));
        var steps = stretched.WithLinesEquallyBright(ColourChannel.Red, 1, oneOxygen: true, out var lifts).WithPalette(asked.Palette.ShouldNotBeNull());
        var atOnce = Drawn(image, await UniformsAsync(asked, image));

        var middle = (Size / 2) - 8;
        foreach (var (c, tolerance) in ((int, float)[])[(0, 0.005f), (1, 0.01f), (2, 0.01f)])
        {
            var (expected, shown, plain) = (Level(steps, c), Level(atOnce, c), Level(image, c));
            output.WriteLine($"colour {c}: {plain:F4} in the master, {Level(stretched, c):F4} stretched, {expected:F4} by the steps, {shown:F4} at once");
            shown.ShouldBe(expected, tolerance);
        }
        lifts[0].Lift.ShouldBeGreaterThan(1.1, "premise: the oxygen is the fainter line here");

        float Level(Image of, int colour) => Enumerable.Range(0, 16 * 16).Average(i => of[colour, middle + (i / 16), middle + (i % 16)]);

        async Task<StretchUniforms> UniformsAsync(PictureColours colours, Image of)
            => (await Renderer(colours).RenderAsync(of, of.ImageMeta, wcs: null, statsSource: null, outputPath: string.Empty, whiteBalanceOverride: Stated.Gains, colourIsAGuess: isAGuess, ct: ct)).Uniforms;
    }

    /// <summary>A place one colour is missing from has nothing to mix it with, so the other two stay as they are.</summary>
    [Fact]
    public void APixelThatOneColourIsMissingFromIsNotMixed()
    {
        var (red, green, blue) = (new float[2, 2], new float[2, 2], new float[2, 2]);
        for (var y = 0; y < 2; y++)
        {
            for (var x = 0; x < 2; x++)
            {
                (red[y, x], green[y, x], blue[y, x]) = (0.8f, 0.5f, 0.2f);
            }
        }
        red[0, 0] = float.NaN;

        var mixed = new Image([red, green, blue], BitDepth.Float32, 1f, 0f, 0f, Osc(LineSelective)).WithPalette(LinePalette.Foraxx);

        mixed[0, 0, 0].ShouldBe(float.NaN);
        (mixed[1, 0, 0], mixed[2, 0, 0]).ShouldBe((0.5f, 0.2f));
        mixed[2, 0, 1].ShouldBe(0.4f, 1e-6f, "its neighbour is mixed: the oxygen is two parts green and one part blue");
    }

    /// <summary>The picture Explorer shows of a master is drawn in the colours the master asks for, like every other.</summary>
    [Theory]
    [InlineData(PictureColours.Foraxx, 0.03f, 0.05f, 0.01f)]
    [InlineData(PictureColours.GoldBlue, 0.05f, 0.02f, 0.02f)]
    public async Task AThumbnailIsDrawnInTheColoursItsMasterStates(PictureColours colours, float red, float green, float blue)
    {
        var ct = TestContext.Current.CancellationToken;
        await FilterCurveDatabase.LoadAsync(ct);
        var master = Nebula(Osc(LineSelective) with { ColourCalibration = Stated, Colours = colours }, red: red, green: green, blue: blue);

        var rendered = Shown(master, (await RenderAsync(Renderer(), master)).Uniforms);
        var separate = Shown(master, (await RenderAsync(Renderer(PictureColours.Separate), master)).Uniforms);
        var palette = await ThumbnailShownAsync(master);

        output.WriteLine($"each by itself {separate}, rendered in the palette {rendered}, the thumbnail {palette}");
        palette.R.ShouldBe(rendered.R, 0.02f);
        palette.G.ShouldBe(rendered.G, 0.02f);
        palette.B.ShouldBe(rendered.B, 0.02f);
        (palette.B - separate.B).ShouldBeGreaterThan(0.05f, "premise: the palette changes this colour, its blue is mostly the camera's green, or is lifted with the oxygen");
    }

    /// <summary>A balance the master states, or holds in its pixels, is in the thumbnail as it is in the render.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AThumbnailShowsTheBalanceItsMasterStates(bool inThePixels)
    {
        await FilterCurveDatabase.LoadAsync(TestContext.Current.CancellationToken);
        var image = inThePixels
            ? Nebula(Osc(LineSelective)).WithWhiteBalanceApplied(Stated)
            : Nebula(Osc(LineSelective) with { ColourCalibration = Stated });

        var rendered = Shown(image, (await RenderAsync(Renderer(), image)).Uniforms);
        var thumbnail = await ThumbnailShownAsync(image);

        output.WriteLine($"render {rendered}, thumbnail {thumbnail}");
        rendered.R.ShouldBeGreaterThan(rendered.G + 0.05f, "premise: one stretch for all colours shows a red nebula");
        thumbnail.R.ShouldBe(rendered.R, 0.02f);
        thumbnail.G.ShouldBe(rendered.G, 0.02f);
        thumbnail.B.ShouldBe(rendered.B, 0.02f);
    }

    // The nebula's colour in the thumbnail, over the square Shown reads.
    private static async Task<(float R, float G, float B)> ThumbnailShownAsync(Image image)
    {
        var drawn = await ThumbnailRenderer.RenderAsync(image, 256, TestContext.Current.CancellationToken);
        drawn.Width.ShouldBe(Size, "premise: it is drawn pixel for pixel");
        double red = 0, green = 0, blue = 0;
        const int from = (Size / 2) - 8, side = 16;
        for (var y = from; y < from + side; y++)
        {
            for (var x = from; x < from + side; x++)
            {
                var at = ((y * drawn.Width) + x) * 4;
                red += drawn.Rgba[at] / 255.0;
                green += drawn.Rgba[at + 1] / 255.0;
                blue += drawn.Rgba[at + 2] / 255.0;
            }
        }
        return ((float)(red / (side * side)), (float)(green / (side * side)), (float)(blue / (side * side)));
    }

    // ---- What white is ----

    // Stars whose colours the catalogue knows, seen through a camera and filter.
    private static (Image Image, StarList Stars, ICelestialObjectDB Catalogue, WCS Wcs) Field(ImageMeta meta)
    {
        var (field, stars, catalogue, wcs, _) = SaturationSidecarTests.BuildField(smear: false);
        return (new Image([field.GetChannelArray(0), field.GetChannelArray(1), field.GetChannelArray(2)], BitDepth.Float32, field.MaxValue, field.MinValue, 0f, meta), stars, catalogue, wcs);
    }

    /// <summary>A file that says what its balance holds to be white is measured against that again, not against what its filter would take.</summary>
    [Theory]
    [InlineData(Broadband, ColourWhite.SunLikeStar)]
    [InlineData(LineSelective, ColourWhite.AverageSpiralGalaxy)]
    public async Task ABalanceMeasuredAgainKeepsTheWhiteItsFileStates(string filter, ColourWhite stated)
    {
        var ct = TestContext.Current.CancellationToken;
        await FilterCurveDatabase.LoadAsync(ct);
        var (image, _, catalogue, wcs) = Field(Osc(filter) with { ColourCalibration = Stated with { White = stated } });

        var again = (await Renderer(catalogue: catalogue).SolveWhiteBalanceAsync(image, wcs, image.ImageMeta, ct)).ToApply.ShouldNotBeNull("premise: the field's balance can be measured");

        again.R.ShouldNotBe(Stated.R, "premise: it was measured, not read off the file");
        again.White.ShouldBe(stated);
    }

    [Theory(Timeout = 300_000)]
    [InlineData(Broadband, ColourWhite.AverageSpiralGalaxy)]
    [InlineData(LineSelective, ColourWhite.SunLikeStar)]
    public async Task ABalanceIsBroughtToAnotherWhiteWithoutAStarBeingAskedAgain(string filter, ColourWhite byDefault)
    {
        var ct = TestContext.Current.CancellationToken;
        await FilterCurveDatabase.LoadAsync(ct);
        var (image, _, catalogue, wcs) = Field(Osc(filter));
        async Task<ColourCalibration> MeasuredAsync(ColourWhite? white)
            => (await Renderer(white: white, catalogue: catalogue).SolveWhiteBalanceAsync(image, wcs, image.ImageMeta, ct)).ToApply.ShouldNotBeNull("premise: the field's balance can be measured");

        var galaxy = await MeasuredAsync(ColourWhite.AverageSpiralGalaxy);
        var sun = await MeasuredAsync(ColourWhite.SunLikeStar);
        var left = await MeasuredAsync(null);

        output.WriteLine($"{filter}: galaxy {galaxy.Gains}, Sun {sun.Gains}");
        left.White.ShouldBe(byDefault, "the filter says which where nobody does");
        left.ShouldBe(byDefault is ColourWhite.SunLikeStar ? sun : galaxy);
        sun.R.ShouldBeGreaterThan(galaxy.R * 1.02f, "a star like the Sun is bluer than a galaxy, so red needs more");
        var brought = await MasterPreviewRenderer.AgainstWhiteAsync(galaxy, ColourWhite.SunLikeStar, image.ImageMeta, ct);
        brought.White.ShouldBe(ColourWhite.SunLikeStar);
        brought.R.ShouldBe(sun.R, sun.R * 1e-4f);
        brought.G.ShouldBe(sun.G, 1e-6f);
        brought.B.ShouldBe(sun.B, sun.B * 1e-4f);
        (await MasterPreviewRenderer.AgainstWhiteAsync(galaxy, null, image.ImageMeta, ct)).ShouldBe(galaxy, "nobody asked for another");
        var guess = galaxy with { Source = ColourCalibrationSource.SkyBackground };
        (await MasterPreviewRenderer.AgainstWhiteAsync(guess, ColourWhite.SunLikeStar, image.ImageMeta, ct)).ShouldBe(guess, "a guess from the sky holds nothing to be white");
    }

    [Fact]
    public async Task ABalanceInThePixelsIsShownAgainstAnotherWhiteAndAStatedOneIsNotMeasuredAnew()
    {
        await FilterCurveDatabase.LoadAsync(TestContext.Current.CancellationToken);
        var balanced = Nebula(Osc(LineSelective)).WithWhiteBalanceApplied(Stated);
        balanced.ImageMeta.ColourCalibration.ShouldNotBeNull().White.ShouldBe(ColourWhite.SunLikeStar, "the pixels' balance says what it holds to be white");

        var asItIs = await RenderAsync(Renderer(), balanced);
        var galaxy = await RenderAsync(Renderer(white: ColourWhite.AverageSpiralGalaxy), balanced);

        asItIs.WhiteBalance.ShouldBe((1f, 1f, 1f));
        var shown = galaxy.WhiteBalance.ShouldNotBeNull();
        var moved = await MasterPreviewRenderer.AgainstWhiteAsync(Stated, ColourWhite.AverageSpiralGalaxy, balanced.ImageMeta, TestContext.Current.CancellationToken);
        shown.R.ShouldBe(moved.R / Stated.R, 1e-5f);
        shown.R.ShouldBeLessThan(0.9f, "hydrogen a sixth fainter against the redder galaxy");
        shown.G.ShouldBe(1f, 1e-6f);
    }

    // ---- What is written ----

    [Theory]
    [InlineData(PictureColours.Auto, null)]
    [InlineData(PictureColours.Measured, "MEASURED")]
    [InlineData(PictureColours.Separate, "SEPARATE")]
    [InlineData(PictureColours.Foraxx, "FORAXX")]
    [InlineData(PictureColours.RedTeal, "REDTEAL")]
    [InlineData(PictureColours.OrangeAzure, "ORANGEAZURE")]
    [InlineData(PictureColours.GoldBlue, "GOLDBLUE")]
    public void TheHeaderStatesTheChoiceAndTheWhiteAndBothReadPathsKnowThem(PictureColours colours, string? card)
    {
        var path = Path.Combine(_folders.Create("colours-").FullName, "master.fits");
        Nebula(Osc(LineSelective) with { ColourCalibration = Stated, Colours = colours }).WriteToFitsFile(path);

        Image.TryReadFitsFile(path, out var read).ShouldBeTrue();
        Image.TryReadFitsHeader(path, out var header).ShouldBeTrue();
        foreach (var meta in new[] { read.ShouldNotBeNull().ImageMeta, header.Meta })
        {
            meta.Colours.ShouldBe(colours);
            meta.ColourCalibration.ShouldBe(Stated);
        }

        var text = System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(path), 0, 2880 * 2);
        text.Contains("COLOURS =").ShouldBe(card is not null, "a choice nobody made is not stated");
        if (card is not null)
        {
            text.ShouldContain($"COLOURS = '{card}");
        }

        text.ShouldContain("WBWHITE = 'SUN");
    }

    [Fact]
    public void ABalanceWrittenBeforeTheCardWasMeasuredAgainstTheGalaxy()
    {
        ColourWhite.FromCard(null).ShouldBe(ColourWhite.AverageSpiralGalaxy);
        ColourWhite.FromCard(" sun ").ShouldBe(ColourWhite.SunLikeStar);
        PictureColours.FromCard("something else").ShouldBe(PictureColours.Auto);
        PictureColours.FromCard(" foraxx").ShouldBe(PictureColours.Foraxx);
        default(ColourCalibration).White.ShouldBe(ColourWhite.AverageSpiralGalaxy);
    }

    private sealed class CopyEnhancer : IStarRemover, IDenoiseEnhancer, IGradientCorrector
    {
        public string Name => "Test/Copy";

        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default) => Task.FromResult(input.Affine(1.0, 0.0));
    }

    [Theory]
    [InlineData(LineSelective, PictureColours.Foraxx, PictureColours.Foraxx)]
    [InlineData(Broadband, PictureColours.GoldBlue, PictureColours.Measured)]
    [InlineData(Broadband, PictureColours.Foraxx, PictureColours.Measured)] // a run may hold both kinds, and the palette is for lines
    [InlineData("", PictureColours.Foraxx, PictureColours.Foraxx)] // a header that names no filter does not overrule the person
    [InlineData(Broadband, PictureColours.Separate, PictureColours.Separate)]
    [InlineData(LineSelective, PictureColours.Auto, PictureColours.Auto)]
    public async Task AStacksFilesStateTheChoiceAndTheWhite(string filter, PictureColours asked, PictureColours stated)
    {
        var ct = TestContext.Current.CancellationToken;
        await FilterCurveDatabase.LoadAsync(ct);
        var master = Nebula(Osc(filter));
        var folder = _folders.Create("stack-colours-").FullName;
        var path = Path.Combine(folder, "master_test.fits");
        var copy = new CopyEnhancer();
        var processor = new MasterPostProcessor(NullLogger.Instance, catalogDb: null, new SharpenPipeline(starRemover: copy, denoiser: copy, gradientCorrector: copy))
        {
            Colours = asked,
            White = ColourWhite.SunLikeStar,
        };
        var galaxy = new ColourCalibration(0.5f, 1f, 1.02f, ColourCalibrationSource.Spcc);

        await processor.WriteMasterAsync(
            new IntegrationResult(master, new Image([new float[Size, Size]], BitDepth.Float32, 1f, 0f, 0f, master.ImageMeta), FrameCount: 1, TotalRejections: 0, MeanRejectionRate: 0.0),
            path, searchHint: null, imageDim: null, refMeta: master.ImageMeta, autocropRect: new PixelRect(4, 4, Size - 8, Size - 8),
            strategy: IntegrationStrategyKind.InRamAllFrames, enhance: true, enhanceBlend: 1f, splitPlates: false, enhanceOptions: EnhanceOptions.Default,
            outputs: MasterRenderOutputs.PreviewPng, inheritedWhiteBalance: galaxy, ct: ct);

        var expected = await MasterPreviewRenderer.AgainstWhiteAsync(galaxy, ColourWhite.SunLikeStar, master.ImageMeta, ct);
        foreach (var name in new[] { "master_test.fits", "master_test_autocrop.fits", "master_test_sharpened.fits", "master_test_sharpened_autocrop.fits" })
        {
            Image.TryReadFitsFile(Path.Combine(folder, name), out var written).ShouldBeTrue(name);
            var meta = written.ShouldNotBeNull().ImageMeta;
            meta.Colours.ShouldBe(stated, name);
            var balance = meta.ColourCalibration.ShouldNotBeNull(name);
            balance.White.ShouldBe(ColourWhite.SunLikeStar, name);
            balance.Applied.ShouldBe(name.Contains("sharpened"), $"{name}: the balance goes into the enhanced pixels, through either filter");
            if (!balance.Applied)
            {
                balance.R.ShouldBe(expected.R, 1e-5f, name);
            }
        }
    }

    // ---- The stars laid over the picture ----

    [Fact]
    public void StarsLaidOverABalancedPictureTakeItsBalanceOnce()
    {
        var plate = Nebula(Osc(LineSelective));
        var stars = new ScreenedStars(plate, Beta: 10f, Saturation: 1f);

        var balanced = stars.Balanced(Stated);

        balanced.Stars[0, Size / 2, Size / 2].ShouldBe(plate[0, Size / 2, Size / 2] * Stated.R / Stated.B, 1e-6f, "by the largest gain, as a balance goes into pixels");
        balanced.Balanced(Stated).ShouldBeSameAs(balanced, "a plate that has its balance in its pixels takes no second one");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StarsLaidOverAPictureAreDrawnInTheWhiteThatItIsDrawnIn(bool balancedInThePixels)
    {
        var ct = TestContext.Current.CancellationToken;
        await FilterCurveDatabase.LoadAsync(ct);
        // The stars of an enhance's split, white once they are balanced against a star like the Sun, over a sky with no nebula in it.
        var nebula = Nebula(Osc(LineSelective) with { ColourCalibration = Stated }, red: 0f, green: 0f, blue: 0f);
        var plate = Nebula(Osc(LineSelective), red: 0.2f / Stated.R, green: 0.2f / Stated.G, blue: 0.2f / Stated.B, sky: [0f, 0f, 0f], grain: [0f, 0f, 0f]);
        if (balancedInThePixels)
        {
            (nebula, plate) = (nebula.WithWhiteBalanceApplied(Stated), plate.WithWhiteBalanceApplied(Stated));
        }
        var folder = _folders.Create("stars-in-white-").FullName;

        var asItIs = await StarInThePictureAsync(null, "sun.png");
        var galaxy = await StarInThePictureAsync(ColourWhite.AverageSpiralGalaxy, "galaxy.png");

        asItIs.R.ShouldBe(asItIs.G, 0.02f, "a star that the balance holds to be white is drawn white");
        asItIs.B.ShouldBe(asItIs.G, 0.02f);
        (galaxy.R / galaxy.G).ShouldBeLessThan(0.93f, "against the redder galaxy the same star is drawn less red, as the nebula under it is");

        async Task<(float R, float G, float B)> StarInThePictureAsync(ColourWhite? white, string name)
        {
            var path = Path.Combine(folder, name);
            await Renderer(white: white).RenderAsync(nebula, nebula.ImageMeta, wcs: null, statsSource: null, path,
                starScreen: new ScreenedStars(plate, Beta: 10f, Saturation: 1f), ct: ct);
            var png = PngReader.Decode(await File.ReadAllBytesAsync(path, ct));
            var samples = png.ColorType == 6 ? 4 : 3;
            return (Mean(0), Mean(1), Mean(2));

            // Over 16 x 16 pixels in the middle, for the sky under the star has grain. Sixteen bits a sample, the high byte first.
            float Mean(int colour)
            {
                var sum = 0L;
                for (var y = (Size / 2) - 8; y < (Size / 2) + 8; y++)
                {
                    for (var x = (Size / 2) - 8; x < (Size / 2) + 8; x++)
                    {
                        var at = ((((y * png.Width) + x) * samples) + colour) * 2;
                        sum += (png.Pixels[at] << 8) | png.Pixels[at + 1];
                    }
                }

                return sum / (256f * 65535f);
            }
        }
    }

    // ---- The command line ----

    [Theory]
    [InlineData(PictureColours.Measured, false, StretchMode.Unlinked)] // over a file that says FORAXX or SEPARATE, too
    [InlineData(PictureColours.Measured, true, StretchMode.Linked)]
    [InlineData(PictureColours.Separate, true, StretchMode.Unlinked)]
    [InlineData(PictureColours.Foraxx, false, StretchMode.Foraxx)]
    [InlineData(PictureColours.OrangeAzure, true, StretchMode.OrangeAzure)]
    [InlineData(PictureColours.Auto, false, StretchMode.Auto)] // nothing was chosen, so the file decides
    public void TheViewersRenderTakesTheColoursAskedForOverTheFiles(PictureColours colours, bool hasBalance, StretchMode expected)
        => PictureColoursOption.ViewerStretch(colours, hasBalance, StretchMode.Auto).ShouldBe(expected);

    [Theory]
    [InlineData("moon")]
    [InlineData("SunLikeStar")]
    public void AnUnknownWhiteIsRefusedInWords(string word)
    {
        var option = PictureColoursOption.White(string.Empty);
        var command = new System.CommandLine.Command("draw") { Options = { option } };
        command.Parse(["--white", word]).Errors.ShouldContain(error => error.Message.Contains("galaxy or sun"));
    }

    // ---- The workbench ----

    [Fact]
    public async Task TheStepsTakeTheWhiteAndTheirCommandLinesSayIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await FilterCurveDatabase.LoadAsync(ct);
        var step = new WhiteBalanceOperation();
        step.CommandLine(new WhiteBalanceSettings { White = ColourWhite.SunLikeStar, Optional = true }, ["m.fits"], "o.fits").TakeLast(3)
            .ShouldBe(["--white", "sun", "--optional"]);
        step.CommandLine(new WhiteBalanceSettings(), ["m.fits"], "o.fits").ShouldNotContain("--white");
        var field = OperationSettingsForm.Describe(step).Single(static setting => setting.Name == "white");
        (field.Kind, field.Nullable, field.Everyday).ShouldBe((OperationSettingKind.Choice, true, true));
        field.Choices.ShouldBe([nameof(ColourWhite.AverageSpiralGalaxy), nameof(ColourWhite.SunLikeStar)]);
        field.Choices.Prepend(string.Empty).Select(field.Shown).ShouldBe(["By the filter", "Galaxy", "Sun"], "the viewer's words");

        // A balance the master states is brought to the white asked for, and one a person gives is taken as it is.
        var meta = Osc(LineSelective) with { ColourCalibration = Stated };
        var said = new List<string>();
        var galaxy = (await EnhanceOperation.WhiteBalanceToApplyAsync(meta, [], ColourWhite.AverageSpiralGalaxy, said.Add, ct)).ShouldNotBeNull();
        galaxy.White.ShouldBe(ColourWhite.AverageSpiralGalaxy);
        galaxy.R.ShouldBeLessThan(Stated.R * 0.9f);
        said.ShouldContain(static line => line.Contains("white is an average spiral galaxy"));
        (await EnhanceOperation.WhiteBalanceToApplyAsync(meta, [], null, say: null, ct)).ShouldBe(Stated, "its own white where nobody asks for another");
        var given = (await EnhanceOperation.WhiteBalanceToApplyAsync(meta, [0.7f, 1f, 1.1f], null, say: null, ct)).ShouldNotBeNull();
        (given.Gains, given.White).ShouldBe(((0.7f, 1f, 1.1f), ColourWhite.SunLikeStar), "what a render behind this filter prints was measured against the Sun");
    }

    // ---- The viewer ----

    private static async Task<AstroImageDocument> OpenedAsync(ImageMeta meta, CancellationToken cancellationToken)
        => await AstroImageDocument.AdoptImageAsync(Nebula(meta), DebayerAlgorithm.None, wcs: null, filePath: "master.fits", cancellationToken: cancellationToken);

    [Fact]
    public async Task TheViewerOpensAMasterInTheColoursItStates()
    {
        var ct = TestContext.Current.CancellationToken;
        await FilterCurveDatabase.LoadAsync(ct);
        var plain = await OpenedAsync(Osc(LineSelective) with { ColourCalibration = Stated }, ct);
        var foraxx = await OpenedAsync(Osc(LineSelective) with { ColourCalibration = Stated, Colours = PictureColours.Foraxx }, ct);

        plain.IsNarrowbandColorCalibration.ShouldBeTrue("premise: the filter passes lines only");
        plain.ComputeStretchUniforms(StretchMode.Auto, StretchParameters.Default).ShownMode.ShouldBe(StretchMode.Linked, "a balance measured from the stars is shown");
        foraxx.ComputeStretchUniforms(StretchMode.Auto, StretchParameters.Default).ShownMode.ShouldBe(StretchMode.Foraxx);
        foraxx.ComputeStretchUniforms(StretchMode.Unlinked, StretchParameters.Default).ShownMode.ShouldBe(StretchMode.Unlinked, "the menu's choice wins");
    }

    /// <summary>Where nobody chose a white, the viewer's own measurement takes the one that fits the filter, as the stacker's does.</summary>
    [Theory]
    [InlineData(Broadband, ColourWhite.AverageSpiralGalaxy)]
    [InlineData(LineSelective, ColourWhite.SunLikeStar)]
    public async Task TheViewerMeasuresAgainstTheWhiteThatFitsTheFilter(string filter, ColourWhite expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var (image, stars, catalogue, wcs) = Field(Osc(filter));
        var document = await AstroImageDocument.AdoptImageAsync(image, DebayerAlgorithm.None, wcs: wcs, filePath: "field.fits", cancellationToken: ct);
        document.RecordStars(stars);

        var (matched, said) = await document.ComputeSpccColorCalibrationAsync(catalogue, cancellationToken: ct);

        matched.ShouldBeGreaterThan(0, said);
        document.ColorCalibrationSummary.ShouldNotBeNull().White.ShouldBe(expected);
    }

    [Fact]
    public async Task TheViewerBringsTheBalanceToAnotherWhiteAndBack()
    {
        var ct = TestContext.Current.CancellationToken;
        await FilterCurveDatabase.LoadAsync(ct);
        var document = await OpenedAsync(Osc(LineSelective) with { ColourCalibration = Stated }, ct);
        document.CanChangeWhite.ShouldBeTrue();
        document.ColorCalibrationSummary.ShouldNotBeNull().White.ShouldBe(ColourWhite.SunLikeStar);

        (await document.ChangeWhiteAsync(ColourWhite.AverageSpiralGalaxy, ct)).ShouldBeTrue();
        document.ColorCalibration.ShouldNotBeNull().R.ShouldBeLessThan(Stated.R * 0.9f);
        document.PhotometricColorCalibration.ShouldNotBeNull().White.ShouldBe(ColourWhite.AverageSpiralGalaxy, "an enhance puts in what is shown");
        document.ColorCalibrationSummary.ShouldNotBeNull().ProvenanceLines()[1].ShouldContain("spiral galaxy");
        (await document.ChangeWhiteAsync(ColourWhite.AverageSpiralGalaxy, ct)).ShouldBeFalse("nothing is left to change");

        (await document.ChangeWhiteAsync(null, ct)).ShouldBeTrue("and back to the white the file states");
        document.ColorCalibration.ShouldNotBeNull().R.ShouldBe(Stated.R, 1e-5f);

        var balanced = await AstroImageDocument.AdoptImageAsync(Nebula(Osc(LineSelective)).WithWhiteBalanceApplied(Stated), DebayerAlgorithm.None, wcs: null, filePath: "sharpened.fits", cancellationToken: ct);
        balanced.CanChangeWhite.ShouldBeFalse("its stars hold the balance too, and a display multiplier does not reach them");
        (await balanced.ChangeWhiteAsync(ColourWhite.AverageSpiralGalaxy, ct)).ShouldBeFalse();
    }
}

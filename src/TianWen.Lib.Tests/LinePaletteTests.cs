using System;
using System.Linq;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>The palettes for a picture of two lines (<see cref="LinePalette"/>): one table that the picture, the menus, the command line and the files ask.</summary>
public class LinePaletteTests
{
    public static TheoryData<LinePalette> Every => [.. LinePalette.All];

    /// <summary>A palette is the same choice wherever it is made or written down: a viewer's stretch, <c>--colours</c> and a master's header.</summary>
    [Theory]
    [MemberData(nameof(Every))]
    public void IsTheSameChoiceInEveryPlace(LinePalette palette)
    {
        var colours = Enum.Parse<PictureColours>(palette.ToString());

        palette.Mode.ToString().ShouldBe(palette.ToString(), "the word that image render --stretch takes");
        palette.Mode.Palette.ShouldBe(palette);
        colours.Palette.ShouldBe(palette);
        PictureColours.FromCard(colours.CardValue).ShouldBe(colours);
        StretchMode.Auto.ResolveAuto(isColour: true, calibrationActive: true, colours: colours).ShouldBe(palette.Mode);
        StretchMode.Auto.ResolveAuto(isColour: false, calibrationActive: false, colours: colours).ShouldBe(StretchMode.Linked, "one colour has nothing to mix");
        palette.Mode.DisplayName.ShouldBe(palette.Name);
        ViewerActions.StretchLinkModes.ShouldContain(palette.Mode, "the viewer offers it");
    }

    [Fact]
    public void NoOtherChoiceLaysOne()
    {
        Enum.GetValues<StretchMode>().Count(static mode => mode.Palette is not null).ShouldBe(LinePalette.All.Length);
        Enum.GetValues<PictureColours>().Count(static colours => colours.Palette is not null).ShouldBe(LinePalette.All.Length);
        // A palette without a row of its own throws, so a new one that misses it fails here.
        LinePalette.All.Select(static palette => palette.Name).Distinct().Count().ShouldBe(LinePalette.All.Length);
        LinePalette.All.Select(static palette => palette.Mix).Distinct().Count().ShouldBe(LinePalette.All.Length);
        LinePalette.All.Select(static palette => palette.Words).Distinct().Count().ShouldBe(LinePalette.All.Length);
    }

    /// <summary>What a pixel of hydrogen alone, one of oxygen alone and one of much of both come to: what each palette is named after.</summary>
    [Theory]
    // 0.45 of both, and 0.45^0.55 = 0.6446 of the green is the hydrogen.
    [InlineData(LinePalette.Foraxx, 0f, 0f, 1f, 1f, 0.7578f, 0.5f)]
    [InlineData(LinePalette.RedTeal, 0f, 0f, 1f, 1f, 0.5f, 0.5f)]
    [InlineData(LinePalette.NaturalMix, 0.3f, 0.1f, 0.7f, 0.9f, 0.62f, 0.54f)]
    public void EachLineHasTheColourItsNameSays(LinePalette palette, float hydrogensGreen, float hydrogensBlue, float oxygensGreen, float oxygensBlue, float bothGreen, float bothBlue)
    {
        Laid(palette, 1f, 0f).ShouldBe((1f, hydrogensGreen, hydrogensBlue));
        Laid(palette, 0f, 1f).ShouldBe((0f, oxygensGreen, oxygensBlue));
        var (r, g, b) = Laid(palette, 0.9f, 0.5f);
        r.ShouldBe(0.9f);
        g.ShouldBe(bothGreen, 1e-3f);
        b.ShouldBe(bothBlue, 1e-3f);

        static (float R, float G, float B) Laid(LinePalette palette, float hydrogen, float oxygen)
        {
            var (r, g, b) = (hydrogen, oxygen, oxygen);
            Image.LayPalette(ref r, ref g, ref b, palette.Mix);
            return (r, MathF.Round(g, 6), MathF.Round(b, 6));
        }
    }

    /// <summary>"Normalize" brings the brightest to white as the palette shows it: pure oxygen is less bright in one that mixes hydrogen into its blue.</summary>
    [Theory]
    [MemberData(nameof(Every))]
    public void NormalizeGoesByThePalettesOwnBrightest(LinePalette palette)
    {
        // Every colour has its brightest in the same pixel, so the prediction is exact but for a histogram's bin.
        var planes = Image.CreateChannelData(3, 24, 24);
        for (var i = 0; i < 24 * 24; i++)
        {
            (planes[0][i / 24, i % 24], planes[1][i / 24, i % 24], planes[2][i / 24, i % 24]) = (0.02f + (0.0001f * (i % 5)), 0.02f, 0.02f);
        }
        (planes[0][12, 12], planes[1][12, 12], planes[2][12, 12]) = (0.1f, 0.5f, 0.5f);
        var picture = new Image(planes, BitDepth.Float32, 1f, 0f, 0f, new ImageMeta { SensorType = SensorType.Color });
        var stretch = new StretchUniforms(StretchMode.Unlinked, 1f, default, default, (0.4f, 0.4f, 0.4f), (1f, 1f, 1f), (1f, 1f, 1f)) { Palette = palette };
        var drawn = new ushort[24 * 24 * 4];

        picture.RenderStretchedRgba16(stretch, drawn);
        var scale = Image.PredictPostStretchMaxScale(stretch, [.. Enumerable.Range(0, 3).Select(c => picture.Statistics(c))]);

        var at = ((12 * 24) + 12) * 4;
        var brightest = Math.Max(drawn[at], Math.Max(drawn[at + 1], drawn[at + 2])) / 65535f;
        brightest.ShouldBeLessThan(0.8f, "premise: there is room above it");
        (brightest * scale).ShouldBe(1f, 2e-3f);
    }

    /// <summary>The sky and the white stars hold as much of one line as of the other, and no palette colours them.</summary>
    [Theory]
    [MemberData(nameof(Every))]
    public void GreyStaysGrey(LinePalette palette)
    {
        foreach (var grey in new[] { 0f, 0.05f, 0.2f, 0.5f, 0.9f, 1f })
        {
            var (r, g, b) = (grey, grey, grey);
            Image.LayPalette(ref r, ref g, ref b, palette.Mix);
            r.ShouldBe(grey);
            g.ShouldBe(grey, 1e-6f);
            b.ShouldBe(grey, 1e-6f);
        }
    }
}

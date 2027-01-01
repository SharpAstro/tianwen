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
        LinePalette.All.Select(static palette => palette.Name).Distinct().Count().ShouldBe(LinePalette.All.Length);
    }

    /// <summary>What a pixel of hydrogen alone, one of oxygen alone and one of much of both come to: what each palette is named after.</summary>
    [Theory]
    // 0.45 of both, and 0.45^0.55 = 0.6446 of the green is the hydrogen.
    [InlineData(LinePalette.Foraxx, 0f, 0f, 1f, 1f, 0.7578f, 0.5f)]
    [InlineData(LinePalette.RedTeal, 0f, 0f, 1f, 1f, 0.5f, 0.5f)]
    [InlineData(LinePalette.OrangeAzure, 0.3f, 0.1f, 0.7f, 0.9f, 0.62f, 0.54f)]
    [InlineData(LinePalette.GoldBlue, 0.75f, 0f, 0.25f, 1f, 0.8f, 0.5f)]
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

using System;
using System.Collections.Immutable;

namespace TianWen.Lib.Imaging;

/// <summary>
/// How a stretched picture taken through a filter for hydrogen and oxygen gets its three colours from those two lines (<see cref="Image.LayPalette"/>): a look, and no
/// measurement. Red is always the hydrogen. What sets them apart is how much of it goes into green and blue beside the oxygen, which
/// <see cref="LinePaletteExtensions"/> says for each: the one table that the picture, the shader, the menus and the command line ask.
/// </summary>
/// <remarks>A picture in its own colours has none, so where one may be missing it is a <c>LinePalette?</c>.</remarks>
public enum LinePalette
{
    /// <summary>
    /// Hydrogen red, oxygen teal, and gold where both are strong: green takes of each pixel by how much of both is there. The Coldest Nights' formula, named after
    /// Paulyman Astro's PixInsight script (<see cref="Image.LayPalette"/> says where it is from).
    /// </summary>
    Foraxx,

    /// <summary>Hydrogen red, oxygen teal: green and blue are both the oxygen. What most people call HOO.</summary>
    RedTeal,

    /// <summary>Hydrogen orange, oxygen azure: a little of the hydrogen goes into green, and less into blue. The palette pickers' natural mix, without their sulphur.</summary>
    NaturalMix,
}

/// <summary>
/// How much of the hydrogen a palette puts into green and into blue; the rest of each is the oxygen. <paramref name="Green"/> below zero stands for the share that
/// changes from pixel to pixel (<see cref="LinePalette.Foraxx"/>). The <c>default</c> is red and teal.
/// </summary>
public readonly record struct LineMix(float Green, float Blue)
{
    /// <summary><see cref="Green"/> where the share goes by how much of both lines a pixel holds.</summary>
    public const float ByThePixel = -1f;
}

/// <summary>What is known of each <see cref="LinePalette"/>.</summary>
public static class LinePaletteExtensions
{
    private static readonly ImmutableArray<LinePalette> Every = [.. Enum.GetValues<LinePalette>()];

    extension(LinePalette)
    {
        /// <summary>The palettes, in the order a menu shows them.</summary>
        public static ImmutableArray<LinePalette> All => Every;
    }

    extension(LinePalette palette)
    {
        /// <summary>What it puts into green and blue.</summary>
        public LineMix Mix => palette switch
        {
            LinePalette.Foraxx => new LineMix(LineMix.ByThePixel, 0f),
            LinePalette.NaturalMix => new LineMix(0.3f, 0.1f),
            _ => default,
        };

        /// <summary>The stretch that draws a picture in it.</summary>
        public StretchMode Mode => palette switch
        {
            LinePalette.RedTeal => StretchMode.RedTeal,
            LinePalette.NaturalMix => StretchMode.NaturalMix,
            _ => StretchMode.Foraxx,
        };

        /// <summary>What a menu calls it.</summary>
        public string Name => palette switch
        {
            LinePalette.RedTeal => "Red and teal",
            LinePalette.NaturalMix => "Natural mix",
            _ => "Foraxx",
        };

        /// <summary>What it makes of the two lines, for a hover text, a help text and a log.</summary>
        public string Words => palette switch
        {
            LinePalette.RedTeal => "hydrogen red, oxygen teal (HOO)",
            LinePalette.NaturalMix => "hydrogen orange, oxygen azure: softer than red and teal",
            _ => "hydrogen red, oxygen teal, gold where both are strong (the formula of thecoldestnights.com)",
        };
    }

    extension(StretchMode mode)
    {
        /// <summary>The palette this stretch lays on, or none.</summary>
        public LinePalette? Palette => mode switch
        {
            StretchMode.Foraxx => LinePalette.Foraxx,
            StretchMode.RedTeal => LinePalette.RedTeal,
            StretchMode.NaturalMix => LinePalette.NaturalMix,
            _ => null,
        };
    }

    extension(PictureColours colours)
    {
        /// <summary>The palette this choice of colours asks for, or none.</summary>
        public LinePalette? Palette => colours switch
        {
            PictureColours.Foraxx => LinePalette.Foraxx,
            PictureColours.RedTeal => LinePalette.RedTeal,
            PictureColours.NaturalMix => LinePalette.NaturalMix,
            _ => null,
        };
    }
}

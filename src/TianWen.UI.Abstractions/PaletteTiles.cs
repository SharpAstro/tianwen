using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Imaging;

namespace TianWen.UI.Abstractions;

/// <summary>
/// The palettes for two lines (<see cref="LinePalette"/>) as tiles to press, each with a small picture of what it makes of the picture on show: names alone do not tell
/// them apart. The viewer's popover and the workbench's palette step show the same tiles.
/// </summary>
internal static class PaletteTiles
{
    /// <summary>The tile for a picture in its own colours.</summary>
    public const string NoPalette = "No palette";

    private const string NoPaletteWords = "the picture in the colours the stretch gives it";
    private const string PictureKeyPrefix = "PalettePicture:";
    private const string HitPrefix = "Palette:";
    private const float Gap = 6f;

    /// <summary>About the width of a tile that shares its row, in design units: what its height goes by.</summary>
    private const float SharedTileWidth = 140f;

    /// <summary>The boxes of a sample (<see cref="Sample"/>), from hydrogen alone to oxygen alone.</summary>
    private const int SampleBoxes = 9;

    /// <summary>The hit of the tile of a palette, or of none.</summary>
    public static HitResult.ButtonHit Hit(LinePalette? palette) => new HitResult.ButtonHit(HitPrefix + (palette?.ToString() ?? "None"));

    /// <summary>The key a tile's small picture is drawn and kept under.</summary>
    public static string PictureKey(LinePalette? palette) => PictureKeyPrefix + (palette?.ToString() ?? "None");

    /// <summary>Whether a setting's values are the palettes, by the names the settings are written with.</summary>
    public static bool AreOffered(ImmutableArray<string> values) => values.SequenceEqual(LinePalette.All.Select(static palette => palette.ToString()));

    /// <summary>
    /// The tiles in rows of <paramref name="columns"/>, of one size.
    /// </summary>
    /// <param name="offered">What is offered, in order; null among them is the picture in no palette.</param>
    /// <param name="chosen">Which is on.</param>
    /// <param name="choose">What a press on another does.</param>
    /// <param name="picture">Whether there is a small picture for it, or null where there will never be one: a sample of the palette's colours stands there instead.</param>
    /// <param name="aspect">The width of the picture over its height.</param>
    /// <param name="tileWidth">The width of a picture in its tile, in design units; null for tiles that share the width they are given.</param>
    public static Layout.Node Build(ReadOnlySpan<LinePalette?> offered, LinePalette? chosen, Action<LinePalette?> choose, Func<LinePalette?, bool?> picture, float aspect, float? tileWidth, int columns, float fontSize)
    {
        // A picture that is very wide or very tall is drawn fitted into a tile that is not.
        var height = MathF.Round((tileWidth ?? SharedTileWidth) / Math.Clamp(aspect, 1f, 1.8f));
        var rows = new List<Layout.Node>();
        for (var from = 0; from < offered.Length; from += columns)
        {
            var row = new List<Layout.Node>();
            foreach (var palette in offered.Slice(from, Math.Min(columns, offered.Length - from)))
            {
                row.Add(Tile(palette, palette == chosen, choose, picture(palette), tileWidth, height, fontSize));
            }
            rows.Add(InWidth(Layout.Builder.HStack([.. row]).WithGap(Gap)));
        }

        return InWidth(Layout.Builder.VStack([.. rows]).WithGap(Gap));

        Layout.Node InWidth(Layout.Node node) => tileWidth is null ? node.WStar() : node;
    }

    private static Layout.Node Tile(LinePalette? palette, bool isChosen, Action<LinePalette?> choose, bool? picture, float? width, float height, float fontSize)
    {
        var name = palette?.Name ?? NoPalette;
        var theme = GuiTheme.Palette;
        var look = isChosen ? GuiTheme.Chosen : new ControlLook(theme.PanelBg, GuiTheme.Hover(theme.PanelBg), theme.BodyText);
        var slot = picture is null ? Sample(palette?.Mix ?? default) : Layout.Builder.Fill(key: PictureKey(palette)).WStar().HStar();
        return InWidth(Layout.Builder.VStack(
                InWidth(slot.HFixed(height).Bg(theme.ContentBg)),
                InWidth(Layout.Builder.Text(name, fontSize, look.Ink, TextAlign.Center, trim: TextTrim.End)))
            .WithGap(Gap * 0.5f)
            .Pad(Gap * 0.75f)
            .Bg(look.Fill).BgHover(look.Lit).Radius(4f)
            .Clickable(Hit(palette), _ => choose(palette), CursorKind.Pointer)
            .WithTooltip($"{name}: {palette?.Words ?? NoPaletteWords}"), ofTheTile: true)
            .WithEdgeOf(look);

        // A tile of a stated width is as wide as its picture and its padding; the others share what they are given.
        Layout.Node InWidth(Layout.Node node, bool ofTheTile = false) => width is not { } stated ? node.WStar() : ofTheTile ? node : node.WFixed(stated);
    }

    /// <summary>
    /// The colours of a palette where there is no picture to show them in: from a pixel of hydrogen alone on the left, over one of as much of both, to one of oxygen
    /// alone. A camera sees hydrogen in red and oxygen in green and blue, so in no palette they are those of the <c>default</c> mix.
    /// </summary>
    private static Layout.Node Sample(LineMix mix)
    {
        var boxes = new Layout.Node[SampleBoxes];
        for (var i = 0; i < SampleBoxes; i++)
        {
            var oxygen = (float)i / (SampleBoxes - 1);
            var (r, g, b) = (1f - oxygen, oxygen, oxygen);
            Image.LayPalette(ref r, ref g, ref b, mix);
            boxes[i] = Layout.Builder.Spacer().Stretch().Bg(RGBAColor32.FromFloat(r, g, b, 1f));
        }

        return Layout.Builder.HStack(boxes);
    }

    /// <summary>The palette whose small picture is to be drawn into a leaf of these tiles, and whether the leaf is one of theirs at all.</summary>
    public static bool TryOfPicture(string? key, out LinePalette? palette)
    {
        palette = null;
        if (key is null || !key.StartsWith(PictureKeyPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        palette = Enum.TryParse<LinePalette>(key.AsSpan(PictureKeyPrefix.Length), out var named) ? named : null;
        return true;
    }
}

using System;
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

    /// <summary>The boxes of a sample (<see cref="Sample"/>), from hydrogen alone to oxygen alone.</summary>
    private const int SampleBoxes = 9;

    /// <summary>The hit of the tile of a palette, or of none.</summary>
    public static HitResult.ButtonHit Hit(LinePalette? palette) => new HitResult.ButtonHit(HitPrefix + (palette?.ToString() ?? "None"));

    /// <summary>The key a tile's small picture is drawn and kept under.</summary>
    public static string PictureKey(LinePalette? palette) => PictureKeyPrefix + (palette?.ToString() ?? "None");

    /// <summary>Whether a setting's values are the palettes, by the names the settings are written with.</summary>
    public static bool AreOffered(ImmutableArray<string> values) => values.SequenceEqual(LinePalette.All.Select(static palette => palette.ToString()));

    /// <summary>
    /// The tiles in rows of <paramref name="columns"/>, of one size: they share the width they are given.
    /// </summary>
    /// <param name="offered">What is offered, in order; null among them is the picture in no palette.</param>
    /// <param name="isOn">Whether it is the one that is on.</param>
    /// <param name="choose">What a press does.</param>
    /// <param name="picture">Whether there is a small picture for it, or null where there will never be one: a sample of the palette's colours stands there instead.</param>
    /// <param name="pictureHeight">How high the room for a picture is, in design units. A picture of another shape than that room is fitted into it.</param>
    /// <param name="columns">How many stand beside each other.</param>
    /// <param name="fontSize">The size of their names.</param>
    /// <param name="each">What is made of every tile last: one that cannot be pressed now has to say so itself, for its own hover text stands before that of what it lies in.</param>
    public static Layout.Node Build(ReadOnlySpan<LinePalette?> offered, Func<LinePalette?, bool> isOn, Action<LinePalette?> choose, Func<LinePalette?, bool?> picture, float pictureHeight, int columns, float fontSize,
        Func<Layout.Node, Layout.Node>? each = null)
    {
        var tiles = new Layout.Node[offered.Length];
        for (var i = 0; i < tiles.Length; i++)
        {
            var tile = Tile(offered[i], isOn(offered[i]), choose, picture(offered[i]), pictureHeight, fontSize);
            tiles[i] = each is null ? tile : each(tile);
        }

        return Layout.Builder.Grid(columns, tiles).WithGaps(Gap, Gap).WithAutoRows().WStar();
    }

    private static Layout.Node Tile(LinePalette? palette, bool isOn, Action<LinePalette?> choose, bool? picture, float pictureHeight, float fontSize)
    {
        var name = palette?.Name ?? NoPalette;
        var theme = GuiTheme.Palette;
        var look = isOn ? GuiTheme.Chosen : new ControlLook(theme.PanelBg, GuiTheme.Hover(theme.PanelBg), theme.BodyText);
        var slot = picture is null ? Sample(palette?.Mix ?? default) : Layout.Builder.Fill(key: PictureKey(palette));
        return Layout.Builder.VStack(
                slot.RowH(pictureHeight).Bg(theme.ContentBg),
                Layout.Builder.Text(name, fontSize, look.Ink, TextAlign.Center, trim: TextTrim.End).WStar())
            .WithGap(Gap * 0.5f)
            .Pad(Gap * 0.75f)
            .Bg(look.Fill).BgHover(look.Lit).Radius(4f)
            .Clickable(Hit(palette), _ => choose(palette), CursorKind.Pointer)
            .WithTooltip($"{name}: {palette?.Words ?? NoPaletteWords}")
            .WStar()
            .WithEdgeOf(look);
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

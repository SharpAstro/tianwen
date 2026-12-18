using System.Globalization;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Imaging;

namespace TianWen.UI.Abstractions;

/// <summary>How many of a frame's star marks are in view, and how many of those were drawn.</summary>
/// <param name="FoundInView">Stars found in the frame that are in view.</param>
/// <param name="FoundShown">Those drawn: the most significant ones where there is no room for all.</param>
/// <param name="CatalogueOnlyInView">Catalogued stars in view that were not found in the frame.</param>
/// <param name="CatalogueOnlyShown">Those drawn, the brightest ones.</param>
public readonly record struct StarMarkCount(int FoundInView, int FoundShown, int CatalogueOnlyInView, int CatalogueOnlyShown)
{
    /// <summary>Whether some marks in view were left out for want of room.</summary>
    public bool LeftSomeOut => FoundShown < FoundInView || CatalogueOnlyShown < CatalogueOnlyInView;
}

/// <summary>
/// The star overlay's two marks and what each means (#2206), as nova.astrometry.net's plots have them: a red ring round a
/// star found in the frame, green ticks about a star the catalogue puts there. A star that is both has both.
/// </summary>
/// <remarks>
/// <b>The shape says which, and the colour repeats it</b>: a ring and ticks are told apart without seeing red and green, and
/// in the Night palette, whose marks are two warm colours with no blue in them.
/// </remarks>
public static class StarMarkLegend
{
    /// <summary>The fills a host draws the two marks into.</summary>
    public const string FoundFillKey = "star-mark-found";
    public const string CatalogueFillKey = "star-mark-catalogue";

    /// <summary>What the marks stand on in the legend: a picture's dark sky, in every palette, so they look as they do on it.</summary>
    private static readonly RGBAColor32 Sky = new RGBAColor32(0x10, 0x10, 0x10, 0xFF);

    private const float SwatchSize = 22f;

    /// <summary>The ring round a star found in the frame.</summary>
    public static RGBAColor32 FoundColor => GuiTheme.State == UiThemeState.Night
        ? new RGBAColor32(0xFF, 0x48, 0x00, 0xFF)
        : new RGBAColor32(0xFF, 0x5A, 0x4D, 0xFF);

    /// <summary>The ticks about a star of the catalogue.</summary>
    public static RGBAColor32 CatalogueColor => GuiTheme.State == UiThemeState.Night
        ? new RGBAColor32(0xC8, 0xA0, 0x00, 0xFF)
        : new RGBAColor32(0x3D, 0xE0, 0x7A, 0xFF);

    /// <summary>What the legend says of the found stars, and of the catalogue's; the second null while nothing is known of it.</summary>
    public static (string Found, string? Catalogue, string? Note) Words(StarMarks? marks, int measured, bool looking, StarMarkCount count)
    {
        var inv = CultureInfo.InvariantCulture;
        if (marks is null)
        {
            return (string.Create(inv, $"Measured in this frame: {measured:N0}"), null, looking ? "Looking for the fainter ones..." : null);
        }

        var catalogue = looking && marks.WhyNoCatalogue is not null
            ? "Looking up the catalogue..."
            : marks.WhyNoCatalogue ?? (marks.Catalogued == 0
                ? "No Tycho-2 catalogue stars on this frame"
                : marks.Matched == marks.Catalogued
                ? string.Create(inv, $"In the Tycho-2 catalogue: {marks.Catalogued:N0}, all of them found")
                : string.Create(inv, $"In the Tycho-2 catalogue: {marks.Catalogued:N0}, {marks.Matched:N0} of them found"));
        var note = count.LeftSomeOut
            ? string.Create(inv, $"Showing the brightest {count.FoundShown + count.CatalogueOnlyShown:N0} in view. Zoom in for more.")
            : null;
        return (string.Create(inv, $"Found in this frame: {marks.Found.Length:N0}"), catalogue, note);
    }

    /// <summary>
    /// The legend as one declared tree, as wide as its longest line where there is room and wrapped where there is not: its words
    /// flow, so the engine measures the box and a narrow window cuts nothing.
    /// </summary>
    public static Layout.Node Build(StarMarks? marks, int measured, bool looking, StarMarkCount count, in ObjectInfoPanel.PanelPalette palette)
    {
        var (found, catalogue, note) = Words(marks, measured, looking, count);
        var rows = new System.Collections.Generic.List<Layout.Node>(3) { Row(FoundFillKey, found, palette.Text) };
        if (catalogue is not null)
        {
            rows.Add(marks is { WhyNoCatalogue: null } ? Row(CatalogueFillKey, catalogue, palette.Text) : Plain(catalogue, palette.Text));
        }
        if (note is not null)
        {
            rows.Add(Plain(note, palette.DimText));
        }

        var body = Layout.Builder.VStack([.. rows]).WithGap(3f).Pad(8f, 6f).Bg(palette.Background);
        return Layout.Builder.VStack(body).Pad(1f).Bg(palette.Border)
            .Clickable(new HitResult.ButtonHit("StarLegendBackground"), _ => { });
    }

    private static Layout.Node Row(string markKey, string text, RGBAColor32 ink) => Layout.Builder.HStack(
            Layout.Builder.Fill(1f, 1f, key: markKey).WFixed(SwatchSize).HFixed(SwatchSize).Bg(Sky),
            Plain(text, ink))
        .WithGap(8f).Align(Layout.CrossAlign.Center);

    /// <summary>The text word by word, each a leaf that keeps its space, so a line ends between two words.</summary>
    private static Layout.Node Plain(string text, RGBAColor32 ink)
    {
        var words = text.Split(' ');
        var leaves = new Layout.Node[words.Length];
        for (var i = 0; i < words.Length; i++)
        {
            leaves[i] = Layout.Builder.Text(i < words.Length - 1 ? words[i] + " " : words[i], ObjectInfoPanel.DesignFontSize, ink).WAuto();
        }
        return Layout.Builder.WrapH(leaves).WStarUpToContent();
    }
}

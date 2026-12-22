using DIR.Lib;
using SharpAstro.Raster;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// The FITS viewer's chrome theme. Distinct from <see cref="GuiTheme"/> only in its
    /// <see cref="UiMetrics"/> (18px base font against the GUI's 14px) and in the five translucent
    /// panel fills below, which are alpha-blended over the rendered image and so do not map onto
    /// the opaque shared roles.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The colours are <see cref="GuiTheme"/>'s, not a second scheme.</b> They used to be an
    /// independent neutral-grey ramp (R=G=B exactly), which read visibly colder and flatter than
    /// the GUI hosting it in a tab -- two palettes side by side on one screen, agreeing about
    /// nothing. Following the shared state also means the viewer goes Night with everything else,
    /// which a private palette could not.
    /// </para>
    /// <para>
    /// The panel fills derive their alpha from the state: over a dark image a light scrim would
    /// wash it out and vice versa, so <see cref="UiPalette.IsDark"/> selects which way to tint.
    /// </para>
    /// </remarks>
    public static class ViewerTheme
    {
        /// <summary>Shared chrome colour roles, following the app-wide theme state.</summary>
        public static UiPalette Palette => GuiTheme.Palette;

        /// <summary>Base (unscaled) layout metrics. The viewer renders at an 18px base font.</summary>
        public static UiMetrics Metrics { get; } = new UiMetrics(
            BaseFontSize: 18f,
            Padding:      6f,
            HeaderHeight: 40f,   // toolbar
            ItemHeight:   24f,   // status bar / list row
            ButtonHeight: 28f);

        /// <summary>
        /// The combined viewer theme (palette + viewer metrics), what the popovers' DIR.Lib controls are drawn from. One instance per
        /// palette, since a theme derives its control styles once per instance and a popover builds every frame.
        /// </summary>
        public static UiTheme Theme
        {
            get
            {
                var palette = Palette;
                return _theme is { } theme && ReferenceEquals(theme.Palette, palette)
                    ? theme
                    : _theme = new UiTheme { Palette = palette, Metrics = Metrics };
            }
        }

        private static UiTheme? _theme;

        // Viewer-specific panel fills, alpha-blended over the rendered image. Derived from the
        // shared roles at a stated alpha rather than hardcoded, so they follow the theme; the alpha
        // IS the design here and only the hue comes from the palette.

        /// <summary>Toolbar strip background (opaque).</summary>
        public static RGBAColor32 ToolbarBg => Palette.HeaderBg;

        /// <summary>Status bar background (slightly translucent).</summary>
        public static RGBAColor32 StatusBarBg => WithAlpha(Palette.HeaderBg, PanelAlpha);

        /// <summary>File-list sidebar background (translucent).</summary>
        public static RGBAColor32 FileListBg => WithAlpha(Palette.PanelBg, PanelAlpha);

        /// <summary>Background of the info panel, the popovers and the selected object's panel (translucent so the image shows faintly behind it).</summary>
        public static RGBAColor32 InfoPanelBg => WithAlpha(Palette.PanelBg, PanelAlpha);

        /// <summary>
        /// How opaque a panel over the picture is. Its words have to be read whatever lies behind it, the black round a picture under Light's panel or a bright
        /// picture under Dark's: with 15 % of that showing, the headings were 4.0:1 in Light and the dim words 3.5:1 in Dark.
        /// </summary>
        private const byte PanelAlpha = 0xf2;

        /// <summary>
        /// Histogram overlay background. Tints toward the extreme the image is NOT, so the plot
        /// stays legible over both a dense star field and a blown flat.
        /// </summary>
        public static RGBAColor32 HistogramBg => Palette.IsDark
            ? new RGBAColor32(0x00, 0x00, 0x00, 0x99)
            : new RGBAColor32(0xff, 0xff, 0xff, 0x99);

        private static RGBAColor32 WithAlpha(RGBAColor32 c, byte alpha) => new RGBAColor32(c.Red, c.Green, c.Blue, alpha);
    }
}

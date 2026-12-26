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
        /// A colour that says something (how good a frame's grade is) as a word on <see cref="InfoPanelBg"/>: itself where it is read there with black behind the panel and
        /// with white, else as much darker or lighter as that takes. Light's green on the strip beside a black ground was 4.49:1.
        /// </summary>
        public static RGBAColor32 ReadableOnPanel(RGBAColor32 ink)
        {
            static RGBAColor32 Over(byte behind) => GuiTheme.Mix(new RGBAColor32(behind, behind, behind, 0xff), Palette.PanelBg, PanelAlpha / 255f);
            return GuiTheme.ReadableOnBoth(Over(0x00), Over(0xff), ink);
        }

        /// <summary>
        /// Histogram overlay background. Tints toward the extreme the image is NOT, so the plot
        /// stays legible over both a dense star field and a blown flat.
        /// </summary>
        public static RGBAColor32 HistogramBg => Palette.IsDark
            ? new RGBAColor32(0x00, 0x00, 0x00, 0x99)
            : new RGBAColor32(0xff, 0xff, 0xff, 0x99);

        /// <summary>
        /// The edge of the histogram's box at night. By day the box is darker than the ground it lies on, or lighter; the night's ground is black like the box, and with no
        /// edge nothing says where the plot begins and ends.
        /// </summary>
        public static RGBAColor32? HistogramEdge => GuiTheme.State is UiThemeState.Night ? Palette.SeparatorStrong : null;

        private static RGBAColor32 WithAlpha(RGBAColor32 c, byte alpha) => new RGBAColor32(c.Red, c.Green, c.Blue, alpha);

        /// <summary>
        /// What lies round a picture, and is the whole pane before one is loaded: the colour its host states (<c>ImageRendererBase.CanvasBackground</c>), and black at
        /// night, when that grey was four fifths of the light of a viewer with no picture open.
        /// </summary>
        public static RGBAColor32 Ground(RGBAColor32 byDay) => GuiTheme.State is UiThemeState.Night ? new RGBAColor32(0x00, 0x00, 0x00, 0xff) : byDay;

        /// <summary>The colours that stand for a picture's red, green and blue.</summary>
        public readonly record struct ChannelColors(RGBAColor32 Red, RGBAColor32 Green, RGBAColor32 Blue);

        /// <summary>
        /// The channels on a button of the toolbar. Muted rather than saturated: they stand in a row of words and must read as a label, not as an alert.
        /// </summary>
        public static ChannelColors ChannelMarks => GuiTheme.State is UiThemeState.Night ? NightChannels : DayChannelMarks;

        /// <summary>
        /// The curves of the histogram. Where some overlap the stronger of each primary is drawn: by day the three share none, so all of them are grey, and at night
        /// nothing is lighter than the curves are.
        /// </summary>
        public static ChannelColors HistogramCurves => GuiTheme.State is UiThemeState.Night ? NightChannels : DayHistogramCurves;

        /// <summary>The curve of a picture of one channel.</summary>
        public static RGBAColor32 HistogramCurve => GuiTheme.State is UiThemeState.Night ? Palette.BodyText : RGBAColor32.FromFloat(0.80f, 0.80f, 0.80f, 1f);

        /// <summary>The white balance's dials, the same in every theme: there the hue is what the dial is.</summary>
        public static ChannelColors WhiteBalanceDials { get; } = new ChannelColors(
            RGBAColor32.FromFloat(0.85f, 0.32f, 0.32f, 1f), RGBAColor32.FromFloat(0.34f, 0.74f, 0.38f, 1f), RGBAColor32.FromFloat(0.38f, 0.56f, 0.92f, 1f));

        internal static ChannelColors DayChannelMarks { get; } = new ChannelColors(
            RGBAColor32.FromFloat(0.78f, 0.28f, 0.28f, 1f), RGBAColor32.FromFloat(0.36f, 0.70f, 0.36f, 1f), RGBAColor32.FromFloat(0.34f, 0.46f, 0.82f, 1f));

        private static ChannelColors DayHistogramCurves { get; } = new ChannelColors(
            RGBAColor32.FromFloat(0.85f, 0f, 0f, 1f), RGBAColor32.FromFloat(0f, 0.85f, 0f, 1f), RGBAColor32.FromFloat(0f, 0f, 0.85f, 1f));

        /// <summary>
        /// Red, a yellow green, and brown for blue, which the night has none of: that brown is blue is said by the order they stand in. The closest two are 27 steps of
        /// CIEDE2000 apart, and each is seen (3:1) on a button of the toolbar at rest and lit as it is: a shade that is not is moved toward the night's orange there
        /// (<see cref="GuiTheme.SeenOn"/>), which took a darker red and olive to two oranges. The day's three in the night's one hue would leave red and blue two steps
        /// apart. Searched for, not picked by eye; <c>ViewerNightTests</c> holds the measures.
        /// </summary>
        private static ChannelColors NightChannels { get; } = new ChannelColors(
            new RGBAColor32(0xf0, 0x00, 0x00, 0xff), new RGBAColor32(0x58, 0x84, 0x00, 0xff), new RGBAColor32(0xa8, 0x74, 0x00, 0xff));
    }
}

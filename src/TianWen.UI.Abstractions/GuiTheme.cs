using System;
using DIR.Lib;
using SharpAstro.Fonts.Rendering;
using SharpAstro.Raster;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// TianWen's chrome theme: the three concrete palettes (Light / Dark / Night) and the currently
    /// resolved one. Single source of truth for the shared chrome colours and base metrics that
    /// were once duplicated as <c>private static readonly</c> constants across every tab.
    /// Tab-specific colours (sky map, guide graph, plate-solve overlays, planner pins) still live
    /// with their owner -- but they now need a per-state variant too, so a NEW one belongs here
    /// unless it is genuinely one tab's business.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The resolved palette is a single reference, swapped by <see cref="Apply"/>.</b> Readers
    /// take <see cref="Palette"/> per frame, and a state that resolved on every read would both
    /// re-derive constantly and let a reader observe a torn pair (the state changed but the
    /// desktop's light/dark answer not yet, or the reverse). One reference write is atomic, so a
    /// frame sees one palette or the other and never a mixture. This is also what makes DIR.Lib's
    /// "derive when the theme MOVES, not per frame" advice structural here rather than advisory.
    /// </para>
    /// <para>
    /// A process-wide static rather than a widget property, unlike <c>DpiScale</c> and
    /// <c>FontPath</c>: those genuinely differ per window, whereas the theme is one user
    /// preference for the whole app, and threading it through every tab would buy nothing.
    /// </para>
    /// <para>
    /// Values chosen 2026-08-07 from <c>docs/plans/colour-theme-mocks/studio.html</c>: the "Plate"
    /// core for Light and Dark, the "Ember" core for Night.
    /// </para>
    /// </remarks>
    public static class GuiTheme
    {
        /// <summary>Cool neutrals on paper white. Daytime planning, stacking, reviewing subs.</summary>
        public static UiPalette LightPalette { get; } = new UiPalette
        {
            ContentBg       = new RGBAColor32(0xf2, 0xf4, 0xf6, 0xff),
            PanelBg         = new RGBAColor32(0xff, 0xff, 0xff, 0xff),
            HeaderBg        = new RGBAColor32(0xe9, 0xed, 0xf1, 0xff),
            Separator       = new RGBAColor32(0xd8, 0xde, 0xe5, 0xff),
            SeparatorStrong = new RGBAColor32(0xbc, 0xc5, 0xcf, 0xff),
            BodyText        = new RGBAColor32(0x14, 0x18, 0x1d, 0xff),
            DimText         = new RGBAColor32(0x5a, 0x62, 0x6c, 0xff),
            // The logo's orange (#e04a00) in its darker site shade: the logo value itself is about 4:1 on white, below
            // the 4.5:1 body text needs, and #b83c00 is the shade sharpastro.github.io already uses on a light page (#2025).
            Accent          = new RGBAColor32(0xb8, 0x3c, 0x00, 0xff),
            // A warm neutral, not the old blue: Accent text on the blue fill measured 4.48:1 (below AA), and an orange
            // mark on a blue wash reads as two themes. Still 1.22:1 against the panel, the same subtle band as before.
            Selection       = new RGBAColor32(0xf6, 0xe6, 0xda, 0xff),
            Info            = new RGBAColor32(0x0a, 0x63, 0xa8, 0xff),
            // An olive-ochre (hue 45 degrees) where it was a burnt amber (36 degrees): the amber sat 16 degrees from the orange
            // Accent and a highlighted control read as a warning (#2025). Now 26 degrees clear of Accent and 41 of Error.
            Warn            = new RGBAColor32(0x7a, 0x5c, 0x00, 0xff),
            Error           = new RGBAColor32(0xb0, 0x2a, 0x20, 0xff),
            Success         = new RGBAColor32(0x1a, 0x7f, 0x4b, 0xff),
        };

        /// <summary>
        /// The default, and a retune of the scheme this app always had rather than a replacement:
        /// same cool-neutral family, but the ramp gains a real blue bias (the old
        /// <c>#1e1e28</c> had R=G with only blue lifted, which reads faintly violet) and every text
        /// pair gains contrast -- body 10.29:1 -> 13.78:1, dim 4.66:1 -> 5.57:1 against
        /// <see cref="UiPalette.PanelBg"/>. The accent was that blue (9.21:1) until #2025 gave Light
        /// and Dark the logo's orange, as Night always had.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <see cref="UiPalette.Success"/> is stated rather than left to its accent fallback, and the
        /// bug that forced it is why Light states one too. The home board's status dot is a THREE-way
        /// mark (offline / online / running) drawn from <c>DimText</c> / <c>Success</c> / <c>Info</c>
        /// -- and when <c>Info</c> was <c>Accent</c>, an unstated Success collapsed online and
        /// running onto the identical dot. The accent fallback is correct only where the green
        /// channel is genuinely unavailable, which is Night alone.
        /// </para>
        /// <para>
        /// <see cref="UiPalette.Info"/> is the blue the accent used to be and is NOT the accent any
        /// more (#2025): <see cref="SkyBand"/> draws the twilight ramp from its hue, and the status
        /// dot needs Info, Success and DimText three ways apart. <see cref="UiPalette.Warn"/> moved
        /// towards yellow so an orange accent never reads as a warning.
        /// </para>
        /// </remarks>
        public static UiPalette DarkPalette { get; } = new UiPalette
        {
            ContentBg       = new RGBAColor32(0x10, 0x13, 0x18, 0xff),
            PanelBg         = new RGBAColor32(0x17, 0x1b, 0x22, 0xff),
            HeaderBg        = new RGBAColor32(0x1e, 0x23, 0x2c, 0xff),
            Separator       = new RGBAColor32(0x2a, 0x30, 0x39, 0xff),
            SeparatorStrong = new RGBAColor32(0x3c, 0x44, 0x4f, 0xff),
            BodyText        = new RGBAColor32(0xe2, 0xe6, 0xec, 0xff),
            DimText         = new RGBAColor32(0x8b, 0x93, 0x9f, 0xff),
            // A logo-family orange (hue 22 degrees against the logo's 20), 5.6:1 on PanelBg and 5.1:1 on HeaderBg (#2025).
            Accent          = new RGBAColor32(0xff, 0x5e, 0x00, 0xff),
            // A warm neutral for the same reason as in Light: Accent text on the old blue measured 4.40:1.
            Selection       = new RGBAColor32(0x30, 0x28, 0x20, 0xff),
            Info            = new RGBAColor32(0x7c, 0xc4, 0xff, 0xff),
            // A yellow-amber (hue 49 degrees) where it was an orange-amber (36 degrees), for the reason Light's is an olive (#2025).
            // Kept dark enough that BodyText on EquipmentTab's ConfirmForceBg (a half mix with the panel) is 4.71:1, as it
            // was before, and the Caution mix still carries a white label at 5.3:1.
            Warn            = new RGBAColor32(0xcc, 0xac, 0x18, 0xff),
            Error           = new RGBAColor32(0xff, 0x7a, 0x70, 0xff),
            Success         = new RGBAColor32(0x4c, 0xc3, 0x8a, 0xff),
        };

        // The roles of Night, before the glyph tint is added: an object initialiser cannot read its own members, and this must
        // be declared before NightPalette (static initialisers run in textual order).
        private static UiPalette NightRoles { get; } = new UiPalette
        {
            ContentBg       = new RGBAColor32(0x00, 0x00, 0x00, 0xff),
            PanelBg         = new RGBAColor32(0x0c, 0x04, 0x00, 0xff),
            HeaderBg        = new RGBAColor32(0x18, 0x08, 0x00, 0xff),
            Separator       = new RGBAColor32(0x2e, 0x12, 0x00, 0xff),
            SeparatorStrong = new RGBAColor32(0x4d, 0x1e, 0x00, 0xff),
            BodyText        = new RGBAColor32(0xe0, 0x4a, 0x00, 0xff),
            DimText         = new RGBAColor32(0xb8, 0x3c, 0x00, 0xff),
            Accent          = new RGBAColor32(0xff, 0x6a, 0x00, 0xff),
            AccentAlt       = new RGBAColor32(0xa8, 0x3c, 0x00, 0xff),
            Selection       = new RGBAColor32(0x3a, 0x10, 0x00, 0xff),
            // Info carries the BodyText value on purpose. It was its own dim red (#8c3000) and measured
            // 2.46:1 on PanelBg, which is unreadable; every value that IS readable collides with Warn,
            // because with blue at zero and green rationed there is not enough room for a fourth
            // distinguishable semantic hue. The way out is not a compromise colour: informational IS the
            // baseline weight, so Info reads as ordinary text and the two severities that must interrupt
            // keep the hue budget (Warn orange, Error pure red). Same reasoning as Success borrowing the
            // accent. An info message therefore reads as text in Night and as blue in Light and Dark,
            // which is correct rather than a shortcoming.
            Info            = new RGBAColor32(0xe0, 0x4a, 0x00, 0xff),
            Warn            = new RGBAColor32(0xcc, 0x5c, 0x00, 0xff),
            Error           = new RGBAColor32(0xff, 0x15, 0x00, 0xff),
            // A standard button's fills and edge. DIR.Lib derives them from PanelBg by stepping all three channels, which
            // puts blue into Night's buttons, and Night's invariant is no blue anywhere. Edge: DimText, 3:1 on PanelBg.
            ControlFill        = new RGBAColor32(0x24, 0x0c, 0x00, 0xff),
            ControlFillHover   = new RGBAColor32(0x34, 0x12, 0x00, 0xff),
            ControlFillPressed = new RGBAColor32(0x46, 0x18, 0x00, 0xff),
            ControlEdge        = new RGBAColor32(0xb8, 0x3c, 0x00, 0xff),
            // Where the keyboard is. The accent is what is CHOSEN at night, drawn as an edge (Chosen), so a ring of the accent round a control said the
            // same thing twice. An amber: as much green as it takes to be told from the accent, on a ring two units wide and a field's border, the least area of any role.
            Focus              = new RGBAColor32(0xff, 0xb0, 0x00, 0xff),
        };

        /// <summary>
        /// Dark-adaptation mode: blue is zero in every role, and green is spent only where hue
        /// separation has to be bought. See <see cref="UiThemeState.Night"/> for why, and for the
        /// two rules the values encode.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <see cref="UiPalette.Warn"/> is a burnt orange rather than a true amber, and that is not
        /// a taste call. Green carries 71.5% of relative luminance, so an amber warn out-shouts a
        /// red error: dialling it back to <c>#cc5c00</c> (0.205) puts it under <c>Error</c>
        /// <c>#ff1500</c> (0.218) while keeping the hues apart. The pair is only about 22 degrees
        /// apart, the tightest call in the palette, so severity should also carry a form cue
        /// (a filled stripe against an outlined one) rather than resting on hue alone.
        /// </para>
        /// <para>
        /// <see cref="UiPalette.AccentAlt"/> is muted specifically so a two-trace chart does not
        /// draw its second series in the warning colour.
        /// </para>
        /// <para>
        /// <see cref="UiPalette.ColorGlyphTint"/> recolours a colour emoji from ContentBg (black) up to Accent (#ff6a00), so the
        /// tab icons keep their shapes in Night's one hue. Chosen 2026-12-19 by its rod index (tools/theme-mocks.py's weights)
        /// over tianwen's emoji: 8.7 % of what the full-colour emoji cost today. SeparatorStrong to Accent (10.8 %) is the
        /// fallback if the darkest outlines are lost at the mount. It is the same Accent tint the orrery backdrop and planet
        /// bodies are drawn in. Light and Dark state no tint, so their emoji keep their own colours. Built from the roles, never
        /// a new literal, and ONE static reference: <see cref="Apply"/> compares palettes by reference.
        /// </para>
        /// </remarks>
        public static UiPalette NightPalette { get; } = NightRoles with { ColorGlyphTint = new GlyphTint(NightRoles.ContentBg, NightRoles.Accent) };

        /// <summary>
        /// The GUI's own chrome scale over the window's DPI (DIR.Lib's <c>InterfaceScale</c>), set on the window's chrome and
        /// tabs and NOT on the image viewers they embed, whose toolbar keeps the size it has in <c>tianwen-fits</c>. With a
        /// live view the viewer's toolbar sat in the Live Session tab at half again the size of the tab's own controls
        /// (18-point text in a 40-unit bar beside 12-point text in 20-unit rows), and the user asked for the rest "just a
        /// tad bit bigger" (2026-10-03). One dial: every font, row and padding a tab lays out grows with it, so nothing clips.
        /// </summary>
        public const float InterfaceScale = 1.15f;

        /// <summary>Shared base (unscaled) layout metrics. Identical across states.</summary>
        public static UiMetrics Metrics { get; } = new UiMetrics(
            BaseFontSize: 14f,
            Padding:      8f,
            HeaderHeight: 28f,
            ItemHeight:   24f,
            ButtonHeight: 28f);

        /// <summary>
        /// The dark palette with the metrics, whatever the theme in force: for controls on a ground that stays dark in every theme, as the sky map's strip does.
        /// </summary>
        public static UiTheme DarkTheme { get; } = new UiTheme { Palette = DarkPalette, Metrics = Metrics };

        private static UiTheme _current = DarkTheme;

        // Seeds the shared DIR.Lib widgets that keep their own palette, so a process that never calls
        // Apply (a test, a headless render) still draws them in the startup scheme rather than in the
        // library's defaults.
        static GuiTheme() => PublishToSharedWidgets(DarkPalette);

        /// <summary>
        /// Pushes the resolved palette into the DIR.Lib widgets that hold their own copy.
        /// </summary>
        /// <remarks>
        /// These widgets are shared across consumers, so they cannot read a TianWen static; they take a
        /// palette instead and derive once. Called only when the palette MOVES, which is the contract
        /// those properties document: deriving per frame would rebuild eight colours for every field on
        /// screen. The bug that put this here: night mode restyled every surface TianWen draws itself
        /// and still left a slate-blue input box in the middle of the Equipment tab, because
        /// <c>TextInputRenderer</c> had the first consumer's dark scheme frozen into it.
        /// </remarks>
        private static void PublishToSharedWidgets(UiPalette palette)
            => TextInputRenderer.Colors = TextInputColors.FromPalette(palette);

        /// <summary>The state the user picked. Change it through <see cref="Apply"/>.</summary>
        public static UiThemeState State { get; private set; } = UiThemeState.Dark;

        /// <summary>
        /// The desktop's own light/dark answer as last reported by the host. Only consulted when
        /// <see cref="State"/> is <see cref="UiThemeState.System"/>.
        /// </summary>
        public static bool DesktopIsDark { get; private set; } = true;

        /// <summary>The palette every consumer paints with. One reference read, never torn.</summary>
        public static UiPalette Palette => _current.Palette;

        /// <summary>The combined theme (palette + metrics).</summary>
        public static UiTheme Theme => _current;

        /// <summary>
        /// Adopt a state, plus the desktop's current light/dark answer (which the host reads from
        /// SDL once per frame and only matters under <see cref="UiThemeState.System"/>). Resolves
        /// once and swaps the result in as a single reference write.
        /// </summary>
        /// <returns>True when the resolved palette actually changed, so the caller can rebuild
        /// whatever it projects from the palette -- a tab bar's colours, a cached gradient -- only
        /// then, rather than every frame.</returns>
        public static bool Apply(UiThemeState state, bool desktopIsDark)
        {
            State = state;
            DesktopIsDark = desktopIsDark;

            var resolved = Resolve(state, desktopIsDark);
            if (ReferenceEquals(resolved, _current.Palette))
            {
                return false;
            }

            _current = new UiTheme { Palette = resolved, Metrics = Metrics };
            PaletteGeneration++;
            PublishToSharedWidgets(resolved);
            return true;
        }

        /// <summary>
        /// Bumped every time the resolved palette actually moves. Anything that CACHES a projection of
        /// the palette must carry this in its cache key.
        /// </summary>
        /// <remarks>
        /// The frozen-snapshot bug in a second costume: the planner's chart is rendered to a GPU
        /// texture keyed on the data it draws, and a theme switch changes none of that data, so the
        /// chart went on painting the old palette after F12 while every other surface moved. A boolean
        /// "did it change" cannot fix a cache (the consumer may not have been asked), whereas a
        /// generation is comparable at any later point by anyone.
        /// </remarks>
        public static int PaletteGeneration { get; private set; }

        /// <summary>
        /// Text to lay ON a filled colour chip, chosen from the fill's own lightness.
        /// </summary>
        /// <remarks>
        /// A semantic fill's lightness flips between states: <see cref="UiPalette.Warn"/> is a dark ochre
        /// in Light and a bright amber in Dark, and <see cref="UiPalette.Success"/> is a deep green in
        /// Light and a light one in Dark. So ANY fixed ink is legible in one state and invisible in
        /// another, and a de-emphasised role is wrong in all of them: a <c>DimText</c> label on the green
        /// Connect All fill measured about 1.4:1. Ask here instead of picking a colour per call site.
        /// <para>
        /// Night has no white to answer with, since it spends no blue: there it is the palette's own text or its black ground, and a fill half
        /// way between the two carries neither (2.5:1). A fill of one's own is therefore near the panel or near its full colour, and
        /// <c>GuiThemeTests</c> measures the ones there are.
        /// </para>
        /// </remarks>
        public static RGBAColor32 InkOn(RGBAColor32 fill)
        {
            if (State is UiThemeState.Night)
            {
                return Palette.InkOn(fill);
            }

            // Pick whichever ink MEASURES better, rather than branching on a lightness threshold. Two
            // reasons. RGBAColor32.Luminance is the gamma-encoded NTSC approximation, which is fine for
            // "is this dark" and is not the quantity a contrast ratio is defined on; and a threshold has
            // to guess at the crossover, which it got wrong for Night's Warn, Error and Info fills (all
            // three landed near 4:1 on white when black would have given 4.5 or better). Comparing the
            // two candidates has no crossover to get wrong.
            var white = new RGBAColor32(0xff, 0xff, 0xff, 0xff);
            // Warm near-black, with the blue channel at ZERO rather than the 8 it used to carry. Eight
            // units are imperceptible here, but Night's invariant is that no colour on screen spends
            // blue at all, and an invariant with a "except a bit, in the ink" clause is one nobody can
            // check. Dropping it costs nothing: the ink is a near-black either way.
            var ink = new RGBAColor32(0x14, 0x10, 0x00, 0xff);
            return Contrast(white, fill) >= Contrast(ink, fill) ? white : ink;
        }

        /// <summary>The least contrast a word has on what it stands on: 4.5:1 (WCAG AA) by day, 3.4:1 at night.</summary>
        /// <remarks>Night is red on black, which caps at 5.25:1, so all its weights live under that ceiling and 4.5 would leave no room for a secondary one.</remarks>
        public static double WordContrast => State is UiThemeState.Night ? 3.4 : 4.5;

        /// <summary><paramref name="ink"/> where it is read on <paramref name="fill"/> (<see cref="WordContrast"/>), else <paramref name="otherwise"/>.</summary>
        /// <remarks>For words that have an ink of their own and lose it only where a palette cannot carry it there. <see cref="InkOn"/> is for those that have none.</remarks>
        public static RGBAColor32 ReadableInk(RGBAColor32 fill, RGBAColor32 ink, RGBAColor32 otherwise)
            => Contrast(ink, fill) >= WordContrast ? ink : otherwise;

        /// <summary>
        /// <paramref name="ink"/> as a word on <paramref name="fill"/>: itself where it is read there (<see cref="WordContrast"/>), else moved in tenths toward
        /// <see cref="InkOn"/> of the fill to the first step that is, and that ink itself on a fill that carries none.
        /// </summary>
        /// <remarks>
        /// For a word whose colour says something: the camera, axis or target it belongs to, a warning, a link, a lesser weight. Such a colour is picked for a line
        /// or for one ground, and is not read on every ground it comes to (a camera's green is 2.1:1 on Light's panel, the dim ink 4.3:1 on Dark's slots). This
        /// keeps as much of it as can be read, where <see cref="ReadableInk(RGBAColor32, RGBAColor32, RGBAColor32)"/> gives it up for another.
        /// </remarks>
        public static RGBAColor32 ReadableInk(RGBAColor32 fill, RGBAColor32 ink) => ReadableOnBoth(fill, fill, ink);

        /// <summary>
        /// <paramref name="ink"/> as a word or a mark on a control that lights under the pointer: <see cref="ReadableInk(RGBAColor32, RGBAColor32)"/> on
        /// <paramref name="fill"/> and on its <see cref="Hover(RGBAColor32)"/> alike.
        /// </summary>
        /// <remarks>
        /// The light takes a fill a step toward the ink on it, so a colour measured on the resting fill is not read on the lit one: Dark's accent on a section's
        /// header went from 6.1:1 to 4.0:1 there, and the green mark that pins a target from 3.6:1 to 2.6:1 in Light.
        /// </remarks>
        public static RGBAColor32 ReadableInkWhenLit(RGBAColor32 fill, RGBAColor32 ink) => ReadableOnBoth(fill, Hover(fill), ink);

        /// <summary><see cref="ReadableInkWhenLit(RGBAColor32, RGBAColor32)"/> for a control that lights in a fill of its own, <paramref name="lit"/>.</summary>
        public static RGBAColor32 ReadableInkWhenLit(RGBAColor32 fill, RGBAColor32 lit, RGBAColor32 ink) => ReadableOnBoth(fill, lit, ink);

        // The ink moved toward the one of the two fills' best inks that does better on the worse of them, to the first tenth that is read on both.
        private static RGBAColor32 ReadableOnBoth(RGBAColor32 fill, RGBAColor32 lit, RGBAColor32 ink) => MovedUntilRead(fill, lit, ink, WordContrast);

        /// <summary>The least contrast of a mark, and of a word that takes no press, with what it stands on (WCAG's 3:1 for what is not body text).</summary>
        public const double MarkContrast = 3.0;

        /// <summary>
        /// The colour of a mark whose hue is what it says (a filter of the sensor, a channel) on a button that lights from <paramref name="fill"/> to
        /// <paramref name="lit"/>: itself where it is seen on both (<see cref="MarkContrast"/>), else as much darker or lighter as that takes.
        /// </summary>
        public static RGBAColor32 SeenOn(RGBAColor32 fill, RGBAColor32 lit, RGBAColor32 mark) => MovedUntilRead(fill, lit, mark, MarkContrast);

        private static RGBAColor32 MovedUntilRead(RGBAColor32 fill, RGBAColor32 lit, RGBAColor32 ink, double floor)
        {
            double Worst(RGBAColor32 color) => Math.Min(Contrast(color, fill), Contrast(color, lit));

            var (atRest, whenLit) = (InkOn(fill), InkOn(lit));
            var pole = Worst(atRest) >= Worst(whenLit) ? atRest : whenLit;
            for (var tenths = 0; tenths < 10; tenths++)
            {
                var moved = Mix(ink, pole, tenths / 10f);
                if (Worst(moved) >= floor)
                {
                    return moved;
                }
            }

            return pole;
        }

        /// <summary>
        /// Linear blend between two palette colours, <paramref name="t"/> = 0 giving
        /// <paramref name="a"/> and 1 giving <paramref name="b"/>.
        /// </summary>
        /// <remarks>
        /// The point is that a derived tint stays derived. A hand-picked "slightly lighter than the
        /// panel" is a literal that a theme switch cannot reach, which is the whole class of bug C2a
        /// unfroze; a blend of two roles moves when they move. Alpha follows <paramref name="a"/>,
        /// since the caller is tinting a known surface rather than compositing.
        /// </remarks>
        public static RGBAColor32 Mix(RGBAColor32 a, RGBAColor32 b, float t)
        {
            var k = Math.Clamp(t, 0f, 1f);
            static byte Lerp(byte x, byte y, float u) => (byte)Math.Round(x + ((y - x) * u));
            return new RGBAColor32(Lerp(a.Red, b.Red, k), Lerp(a.Green, b.Green, k), Lerp(a.Blue, b.Blue, k), a.Alpha);
        }

        /// <summary>
        /// A control's fill under the pointer: <paramref name="fill"/> tinted toward <paramref name="ink"/>, the
        /// colour drawn on it. The one hover rule for every layout-built button and link
        /// (<c>Layout.Node.BgHover</c>), so a hover reads the same in every panel and follows the palette through
        /// F12 and Night with no second colour to pick per control.
        /// </summary>
        /// <remarks>
        /// Toward the ink rather than toward white, so it lightens on a dark ground, darkens on a light one and
        /// stays red at night. Raised 2026-09-18: no panel or popover button in the app lit under the pointer,
        /// while the hand-painted toolbar beside them always had.
        /// </remarks>
        public static RGBAColor32 Hover(RGBAColor32 fill, RGBAColor32 ink) => Mix(fill, ink, HoverPercent / 100f);

        /// <inheritdoc cref="Hover(RGBAColor32, RGBAColor32)"/>
        /// <remarks>
        /// Toward the body text, and no nearer than it can still be read (<see cref="WordContrast"/>): where the whole step would take it under that, the step is
        /// up to a half shorter. The night's chosen card is such a fill. A fill that cannot keep it that way takes the whole step: its words have an ink of their own.
        /// </remarks>
        public static RGBAColor32 Hover(RGBAColor32 fill)
        {
            var text = Palette.BodyText;
            for (var percent = HoverPercent; percent >= HoverPercent / 2; percent -= 2)
            {
                var lit = Mix(fill, text, percent / 100f);
                if (Contrast(text, lit) >= WordContrast)
                {
                    return lit;
                }
            }

            return Hover(fill, text);
        }

        /// <summary>
        /// The hover of a fill that carries words in an <paramref name="ink"/> chosen for it: a step away from that ink, so the pointer takes nothing from
        /// the words. <see cref="Hover(RGBAColor32)"/> steps toward the body text, which on such a fill can be the ink itself.
        /// </summary>
        public static RGBAColor32 HoverAwayFrom(RGBAColor32 ink, RGBAColor32 fill) => Hover(fill, Palette.InkOn(ink));

        /// <summary>How far toward its ink a hovered fill moves, in hundredths.</summary>
        private const int HoverPercent = 16;

        /// <summary>
        /// The banding colour for alternate rows in a list sitting on <see cref="UiPalette.PanelBg"/>.
        /// </summary>
        /// <remarks>
        /// Halfway to <see cref="UiPalette.ContentBg"/>, which is darker than the panel on a dark ground
        /// and lighter on a light one, so the band reads as a band in every state without anyone picking
        /// a direction per theme.
        /// </remarks>
        public static RGBAColor32 AltRowBg => Mix(Palette.PanelBg, Palette.ContentBg, 0.5f);

        /// <summary>An inert button: cancel, an unselected segment, a disabled action.</summary>
        public static RGBAColor32 NeutralButtonBg => Palette.Separator;

        /// <summary>
        /// Width of the edge round what is chosen at night, in design units: two, where a button that can be pressed has an edge of one. The night's two oranges
        /// are only 2:1 apart, so the colour alone would leave a choice and a button beside it to be told by a shade.
        /// </summary>
        private const float ChosenEdgeWidth = 2f;

        /// <summary>What is chosen, or on: a segment, a switch of the toolbar, the row of the slot being filled.</summary>
        /// <remarks>
        /// By day a wash of the accent under the palette's body text or its ground, whichever measures better there: the body text, 7.1:1 in Light and 5.5:1 in
        /// Dark. Never under the accent (<see cref="UiPalette.HeaderText"/>), which is 2.3:1 on a wash of itself and is what the planetary panel wrote its
        /// choices in. Under the pointer the wash steps away from its words, where <see cref="Hover(RGBAColor32)"/> steps toward them and takes Dark's to 4.1:1.
        /// <para>
        /// At night the header's dark fill with the accent round it and on it: 6.8:1, and 5.8:1 under the pointer. A wash there lies half way between the
        /// palette's two inks and carries neither, its ground at 2.9:1 and its body text at 1.8:1. The full accent would read as well and is
        /// <see cref="GoButtonBg"/>'s, a bright patch in the dark for every choice on a page.
        /// </para>
        /// </remarks>
        public static ControlLook Chosen
        {
            get
            {
                if (State is UiThemeState.Night)
                {
                    var dark = Palette.HeaderBg;
                    return new ControlLook(dark, Hover(dark), Palette.Accent, Palette.Accent, ChosenEdgeWidth);
                }

                var wash = Mix(Palette.PanelBg, Palette.Accent, 0.55f);
                var ink = Palette.InkOn(wash);
                return new ControlLook(wash, HoverAwayFrom(ink, wash), ink);
            }
        }

        /// <summary><see cref="Chosen"/> at night, when everything chosen looks alike; <paramref name="byDay"/> otherwise, for a place that has a fill of its own by day.</summary>
        public static ControlLook ChosenOr(in ControlLook byDay) => State is UiThemeState.Night ? Chosen : byDay;

        /// <summary>
        /// A button that shows a value and changes it (one that steps through a few, a - or a +, one that opens an editor): the standard button's look at night,
        /// <paramref name="byDay"/> otherwise.
        /// </summary>
        /// <remarks>
        /// By day these stand on a wash of the accent, shallower than what is chosen or as deep. At night such a wash carries no ink that reads (2.3:1 on the
        /// Equipment tab's), and the look of what is chosen would say that the value is one of several on show.
        /// </remarks>
        public static ControlLook ValueButtonOr(in ControlLook byDay) => State is UiThemeState.Night
            ? new ControlLook(Palette.ControlFill, Palette.ControlFillHover, Palette.BodyText, Palette.ControlEdge, Metrics.ControlEdgeWidth)
            : byDay;

        /// <summary>A list's scroll bar in the palette's colours. Every list goes through here where it is drawn, each frame, so a change of theme reaches its bar with the next one.</summary>
        /// <remarks>
        /// The library draws a bar in a fixed blue-grey where the host states nothing: near-black on a light page, and at night the one blue on it. While each list
        /// had to state it for itself, five of them and every menu did not. <c>EveryScrollBarIsThemedTests</c> reads the source for one that goes round this.
        /// </remarks>
        public static ListScrollController Themed(ListScrollController scroll)
        {
            scroll.TrackColor = Palette.Separator;
            scroll.ThumbColor = Palette.SeparatorStrong;
            return scroll;
        }

        /// <summary>A drop-down menu with its scroll bar, which it has where its entries outgrow the room, in the palette's colours (<see cref="Themed(ListScrollController)"/>).</summary>
        public static DropdownMenuState<T> Themed<T>(DropdownMenuState<T> menu)
        {
            Themed(menu.Scroll);
            return menu;
        }

        /// <summary>
        /// The button that starts the thing: Start, Done, Confirm, Connect All. The accent at full strength (#2125): the
        /// brand's orange is the colour of the primary action, and green is left meaning a STATE that is good (online,
        /// guiding well, a clear frame). Solid where <see cref="Chosen"/> is a mix by day and an edge at night, so "start" outranks "selected".
        /// Its label is <see cref="GoButtonInk"/>, never a text role: a mid orange carries neither ink well, the full
        /// accent carries one of them in every state, and which one differs by state.
        /// </summary>
        public static RGBAColor32 GoButtonBg => Palette.Accent;

        /// <summary>The label on a <see cref="GoButtonBg"/> fill, measured (<see cref="InkOn"/>).</summary>
        public static RGBAColor32 GoButtonInk => InkOn(GoButtonBg);

        /// <summary>
        /// The bar on the navigation rail's active tab: a MARK that says "the tab you are on", on the rail's outer edge.
        /// </summary>
        /// <remarks>
        /// A role of its own rather than <see cref="GoButtonBg"/>, because it marks a state and the go button is an
        /// action; the two share the accent's colour today and nothing else. A mark has to stand off both grounds it
        /// touches, the active plate (<see cref="UiPalette.Selection"/>) and the rail (<see cref="UiPalette.PanelBg"/>),
        /// at 3:1; a palette whose accent does not gets the body ink instead, which always does.
        /// </remarks>
        public static RGBAColor32 RailAccent
        {
            get
            {
                var p = Palette;
                return Contrast(p.Accent, p.Selection) >= MarkContrast && Contrast(p.Accent, p.PanelBg) >= MarkContrast
                    ? p.Accent
                    : p.BodyText;
            }
        }

        /// <summary>An action that loses work or takes hardware away.</summary>
        /// <remarks>At night a shallower wash, as deep as the night's text is read on (3.6:1, where the day's depth leaves it 2.5:1).</remarks>
        public static RGBAColor32 DangerButtonBg => Mix(Palette.PanelBg, Palette.Error, State is UiThemeState.Night ? 0.3f : 0.5f);

        /// <summary>A <see cref="DangerButtonBg"/> fill under the pointer: a step away from its ink, as that of what is <see cref="Chosen"/> by day, since a step toward it leaves the night's 3.0:1.</summary>
        public static RGBAColor32 DangerButtonHoverBg => HoverAwayFrom(InkOn(DangerButtonBg), DangerButtonBg);

        /// <summary>
        /// A band of sky at brightness <paramref name="t"/>, 0 being full night and ~0.3 civil twilight.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A plot that DEPICTS the sky (the altitude chart, the session timeline's twilight ramp) stays
        /// dark in every state, for the same reason image data is never recoloured: the thing being drawn
        /// is dark. What the theme changes is its HUE, which comes from <see cref="UiPalette.Info"/>, so
        /// Night gets a warm sky rather than the one colour it cannot afford.
        /// </para>
        /// <para>
        /// Anchored on black rather than on <see cref="UiPalette.ContentBg"/> deliberately. Anchoring on
        /// the page would invert the twilight ordering in Light, where "further from the ground" is
        /// darker while on a dark ground it is brighter, so civil twilight would render darker than
        /// astronomical in exactly one state.
        /// </para>
        /// </remarks>
        public static RGBAColor32 SkyBand(float t) => Mix(new RGBAColor32(0, 0, 0, 0xff), Palette.Info, t);

        /// <summary>
        /// A colour that has no role, a category's, as the theme in force can show it: itself by day, and at night its own light in the night's one hue
        /// (<see cref="UiPalette.Accent"/>), as the Milky Way and an object's photo are drawn (<see cref="SkyMapColors.Tint"/>). Categories of one light look alike
        /// then, so something else has to say which is which.
        /// </summary>
        public static RGBAColor32 InHueAtNight(RGBAColor32 color)
        {
            if (State is not UiThemeState.Night)
            {
                return color;
            }

            var light = (0.2126f * color.RedF) + (0.7152f * color.GreenF) + (0.0722f * color.BlueF);
            var hue = Palette.Accent;
            return RGBAColor32.FromFloat(light * hue.RedF, light * hue.GreenF, light * hue.BlueF, color.AlphaF);
        }

        /// <summary>Ink legible on <see cref="SkyBand"/>, which is dark whatever the theme.</summary>
        /// <remarks>
        /// <para>
        /// Prefers <see cref="UiPalette.BodyText"/> and falls back to white only when the palette's own
        /// text cannot carry the dark plot. That fallback fires in Light alone, where BodyText is
        /// near-black and would vanish over the sky panel.
        /// </para>
        /// <para>
        /// <b>Do NOT simplify this to <see cref="InkOn"/>.</b> InkOn picks whichever of white or
        /// near-black measures better, and against a dark plot that is always white, so Night's chart
        /// title rendered pure white: full blue and full green, on the one screen whose entire purpose
        /// is to spend neither. Legibility was never the failing constraint here; the palette's own
        /// BodyText clears 4.5:1 on this ground in both dark states.
        /// </para>
        /// </remarks>
        public static RGBAColor32 SkyInk(byte alpha = 0xff)
            => ReadableInk(SkyBand(0.09f), Palette.BodyText, new RGBAColor32(0xff, 0xff, 0xff, 0xff)).WithAlpha(alpha);

        // WCAG relative luminance + contrast ratio. Small enough to keep here rather than take a
        // dependency, and it is the only place production code needs it.
        private static double Contrast(RGBAColor32 a, RGBAColor32 b)
        {
            double x = RelativeLuminance(a), y = RelativeLuminance(b);
            return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
        }

        private static double RelativeLuminance(RGBAColor32 c)
            => (0.2126 * Linearise(c.Red)) + (0.7152 * Linearise(c.Green)) + (0.0722 * Linearise(c.Blue));

        private static double Linearise(byte channel)
        {
            var v = channel / 255.0;
            return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        // What Night was toggled ON from, so toggling OFF restores it rather than guessing. Seeded to
        // the startup state so an F12 pressed before anything else has touched the theme still returns
        // somewhere sensible.
        private static UiThemeState _stateBeforeNight = UiThemeState.Dark;

        /// <summary>
        /// Toggles dark-adaptation mode, the SharpCap F12 gesture. Turning it ON remembers the state it
        /// came from; turning it OFF restores that state rather than assuming a default, so an observer
        /// who runs the app in Light by day, or on System, gets their own scheme back at dawn instead of
        /// whichever one the app happened to ship with.
        /// </summary>
        /// <returns>True when the resolved palette actually changed, same contract as
        /// <see cref="Apply"/>. Note it can be false even though the state moved -- toggling off a Night
        /// that was entered from System on a dark desktop lands back on the same
        /// <see cref="DarkPalette"/> reference.</returns>
        public static bool ToggleNight()
        {
            if (State == UiThemeState.Night)
            {
                return Apply(_stateBeforeNight, DesktopIsDark);
            }

            _stateBeforeNight = State;
            return Apply(UiThemeState.Night, DesktopIsDark);
        }

        /// <summary>
        /// Advances to the next state in <see cref="UiThemeStateExtensions"/>' order, which is what a
        /// four-state theme control on a screen posts. Same return contract as <see cref="Apply"/>.
        /// </summary>
        /// <remarks>
        /// It remembers the state it entered Night FROM, exactly as <see cref="ToggleNight"/> does, so the
        /// two controls compose: cycling into Night and then pressing F12 lands back where the cycle came
        /// from rather than on whatever the last toggle happened to record. Without this the memory would
        /// be stale precisely when both are used, which is the case an observer at the mount is in.
        /// </remarks>
        public static bool CycleTheme()
        {
            var next = State.Next();
            if (next == UiThemeState.Night)
            {
                _stateBeforeNight = State;
            }

            return Apply(next, DesktopIsDark);
        }

        /// <summary>
        /// Which palette a state resolves to. Pure, so the settings UI can preview a state without
        /// adopting it. <see cref="UiThemeState.System"/> never resolves to
        /// <see cref="NightPalette"/>: a desktop has no way to ask for dark adaptation, and
        /// inferring it from "the OS is in dark mode" would drop an observer into red chrome at
        /// their desk.
        /// </summary>
        public static UiPalette Resolve(UiThemeState state, bool desktopIsDark) => state switch
        {
            UiThemeState.Light => LightPalette,
            UiThemeState.Dark => DarkPalette,
            UiThemeState.Night => NightPalette,
            _ => desktopIsDark ? DarkPalette : LightPalette,
        };
    }
}

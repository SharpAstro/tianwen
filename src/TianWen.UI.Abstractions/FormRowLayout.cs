using System;
using DIR.Lib;
using SharpAstro.Raster;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// Surface-neutral, app-neutral builders for the common interactive panel rows shared across tabs
    /// (Equipment, Session, and the rest). These were originally split between
    /// <see cref="EquipmentPanelLayout"/> (which kept generic row builders) and a private
    /// <c>StepperControl</c> in the Session tab; consolidating them here gives every tab one source of
    /// truth, so the GPU panel and a future TUI panel build the same trees. Equipment-panel structure
    /// that is genuinely equipment-typed (the per-OTA <see cref="EquipmentPanelLayout.Build"/>,
    /// <c>SlotRow</c>, header/properties/filter-table) stays in <see cref="EquipmentPanelLayout"/>.
    /// <para>
    /// Built with the <c>Layout.Builder</c> DSL: factories (<c>Text</c>/<c>HStack</c>/<c>Spacer</c>) plus
    /// fluent modifiers (<c>.WFixed()</c>/<c>.RowH()</c>/<c>.Bg()</c>/<c>.Clickable()</c>) emit the same
    /// <c>Layout.Node</c> records a hand-written initializer would, with the chrome read as a chain.
    /// </para>
    /// </summary>
    public static class FormRowLayout
    {
        /// <summary>
        /// Button styling for a <see cref="StepperControl"/>: the normal / disabled colours plus the
        /// button glyph font size and button width, all in <i>design units</i> (the engine scales them
        /// by dpiScale). Bundled so callers pass one value instead of six positional args. A
        /// <see cref="ButtonEdge"/> and <see cref="ButtonRadius"/> give the buttons DSN-1 v4's rounded, edged look
        /// (opt-in: left at their defaults the buttons are the square, unedged blocks every other caller draws).
        /// </summary>
        public readonly record struct StepperStyle(
            RGBAColor32 ButtonBg, RGBAColor32 ButtonText,
            RGBAColor32 DisabledBg, RGBAColor32 DisabledText,
            float ButtonFontSize, float ButtonDesignW,
            RGBAColor32? ButtonEdge = null, float ButtonRadius = 0f);

        /// <summary>A sentence on as many lines as its column needs: a word a node in a flow, a third of the font between words.</summary>
        /// <remarks>
        /// <para>
        /// <b>A <see cref="Layout.Content.Text"/> is one line, however tall its box is</b>, and ends in an ellipsis where it does not fit. The flats
        /// panel's hint, a flat run's status and the polar alignment's were given two or three rows and lost their ends all the same, the
        /// reason an alignment failed among them.
        /// </para>
        /// <para>
        /// Star in WIDTH only: its height is what the wrap measures, and a Star height shared a column's leftover between its sentences, so one
        /// wrapped to two lines was laid over the next.
        /// </para>
        /// </remarks>
        public static Layout.Node Paragraph(string text, float fontSize, RGBAColor32 color)
        {
            var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var nodes = new Layout.Node[words.Length];
            for (var i = 0; i < words.Length; i++)
            {
                nodes[i] = Layout.Builder.Text(words[i], fontSize, color);
            }
            return Layout.Builder.WrapH(nodes).WithGap(fontSize / 3f).WStar();
        }

        /// <summary>
        /// Builds a control-only stepper <c>[dec | value | inc]</c> as one <see cref="Layout.Node"/>.
        /// The buttons are <c>Fixed</c> at <see cref="StepperStyle.ButtonDesignW"/> design units (the
        /// engine scales by dpiScale); the value cell is <c>Star</c> so it fills the remaining width --
        /// callers size the bounds rect = buttonW + valueW + buttonW so the value column equals the
        /// shared measured width and every stepper stays aligned. Font sizes are raw design units
        /// (PaintLayout re-applies dpiScale). A disabled control keeps its hit regions but drops the
        /// click handlers (dimmed), so the layout/hit-test surface is unchanged.
        /// </summary>
        /// <summary>
        /// The mark a step / jog / pan button shows: an <see cref="Layout.Content.Icon"/> for every
        /// glyph <see cref="Layout.IconKind"/> has a member for, and a drawn run for anything else.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>A mark is an Icon, never a symbol character in a Text run</b> (CLAUDE.md): a glyph draws
        /// .notdef wherever the face lacks it, and the face is the host's. The left/right pair could
        /// not follow that rule until DIR.Lib 9.2 gave <see cref="Layout.IconKind"/> its horizontal
        /// carets, so nine buttons across three files were still passing a character. This is where
        /// they all ask now, because the alternative -- the same switch copied per helper -- is how
        /// one of them ends up a character again.
        /// </para>
        /// <para>
        /// The fallthrough is not a loose end. The DOUBLE guillemets a coarse jog uses have no member,
        /// and a run is still the right answer for a WORD; it is only a MARK that has to be baked.
        /// </para>
        /// <para>
        /// The icon size is the same x-height ratio <c>Content.Icon.MatchesText</c> derives on its own,
        /// stated explicitly because a mark here often sits beside a different font from its own
        /// button's, and the sibling-derived size would then pick up the wrong one.
        /// </para>
        /// </remarks>
        public static Layout.Node StepMark(string glyph, float fontSize, RGBAColor32 color)
        {
            var iconSize = fontSize * Layout.Content.Icon.TextSizeRatio;
            return glyph switch
            {
                "+" => Layout.Builder.Icon(Layout.IconKind.Plus, iconSize, color),
                "-" or "−" => Layout.Builder.Icon(Layout.IconKind.Minus, iconSize, color),
                "◀" or "‹" => Layout.Builder.Icon(Layout.IconKind.CaretLeft, iconSize, color),
                "▶" or "›" => Layout.Builder.Icon(Layout.IconKind.CaretRight, iconSize, color),
                "▲" => Layout.Builder.Icon(Layout.IconKind.CaretUp, iconSize, color),
                "▼" => Layout.Builder.Icon(Layout.IconKind.CaretDown, iconSize, color),
                _ => Layout.Builder.Text(glyph, fontSize, color, TextAlign.Center, TextAlign.Center),
            };
        }

        public static Layout.Node StepperControl(
            in StepperStyle style,
            string decGlyph, string decHit, Action<InputModifier> onDec,
            string incGlyph, string incHit, Action<InputModifier> onInc,
            string valueText, float valueFontSize, RGBAColor32 valueColor, bool enabled)
            => StepperControl(style, decGlyph, decHit, onDec, incGlyph, incHit, onInc,
                Layout.Builder.Text(valueText, valueFontSize, valueColor, TextAlign.Center, TextAlign.Center), decEnabled: enabled, incEnabled: enabled);

        /// <summary>
        /// The same control around a value cell of the caller's own (one that opens a field on a double-click, or that field), with a button that
        /// has nowhere to go dimmed on its own: a press that does nothing should not look like one that does.
        /// </summary>
        public static Layout.Node StepperControl(
            in StepperStyle style,
            string decGlyph, string decHit, Action<InputModifier> onDec,
            string incGlyph, string incHit, Action<InputModifier> onInc,
            Layout.Node value, bool decEnabled, bool incEnabled)
        {
            var (normalBg, normalText, disabledBg, disabledText) = (style.ButtonBg, style.ButtonText, style.DisabledBg, style.DisabledText);
            var btnFont = style.ButtonFontSize;
            var btnW = style.ButtonDesignW;
            var btnEdge = style.ButtonEdge;
            var btnRadius = style.ButtonRadius;

            Layout.Node Btn(string glyph, string hit, Action<InputModifier> onClick, bool canClick)
            {
                var btnBg = canClick ? normalBg : disabledBg;
                var btnText = canClick ? normalText : disabledText;
                var node = StepMark(glyph, btnFont, btnText).WFixed(btnW).HStar().Bg(btnBg);
                if (btnRadius > 0f) node = node.Radius(btnRadius);
                if (btnEdge is { } edge) node = node.Border(edge, GuiTheme.Metrics.ControlEdgeWidth, btnRadius);
                node = node.Clickable(new HitResult.ButtonHit(hit), canClick ? onClick : null);
                return canClick ? node.BgHover(GuiTheme.Hover(btnBg)) : node;
            }

            return Layout.Builder.HStack(Btn(decGlyph, decHit, onDec, decEnabled), value.Stretch(), Btn(incGlyph, incHit, onInc, incEnabled));
        }

        /// <summary>
        /// One "pill" button for a confirmation / segmented strip: a full-cell click target whose coloured
        /// background is inset vertically to <paramref name="fillFraction"/> of the cell height (the classic
        /// inset-pill look), with the label centred over the whole cell. The engine binds both
        /// <see cref="Layout.Node.Background"/> and <see cref="Layout.Node.Hit"/> to a node's <i>whole</i> rect, so
        /// an inset background and a full-height hit cannot share one leaf -- this is a vertical Stack
        /// <c>[spacer | pill | spacer]</c> with the Hit on the outer Stack (full height) and the Background on
        /// the inner pill (the inset band). The spacers are <c>Star</c>-sized, so the inset stays a true
        /// fraction of the row at any DPI with no pixel/design-unit conversion. A null <paramref name="hit"/>
        /// (or <paramref name="onClick"/>) leaves the cell inert -- clicks fall through to whatever is behind.
        /// </summary>
        public static Layout.Node InsetPillButton(
            string label, float fontSize, RGBAColor32 bg, RGBAColor32 textColor,
            HitResult? hit, Action<InputModifier>? onClick,
            float widthWeight = 1f, float fillFraction = 0.7f)
        {
            var insetWeight = (1f - fillFraction) * 0.5f;
            Layout.Node Spacer() => Layout.Builder.Spacer().HStar(insetWeight);
            var pill = Layout.Builder.Text(label, fontSize, textColor, TextAlign.Center, TextAlign.Center)
                .WStar().HStar(fillFraction).Bg(bg);
            return Layout.Builder.VStack(Spacer(), pill, Spacer())
                .WStar(widthWeight).HStar()
                .Clickable(hit, onClick);
        }

        /// <summary>
        /// Builds a clickable toggle-header row: background + hit + label text.
        /// Used for collapsible sections (Filter table, Cooler Control, Mount Status, Device Settings, Advanced sub-section).
        /// </summary>
        public static Layout.Node ToggleHeaderRow(
            string label, float rowH,
            RGBAColor32 bg, RGBAColor32 textColor, float fontSize,
            HitResult hit, Action<InputModifier>? onClick)
        {
            return Layout.Builder.Text(label, fontSize, GuiTheme.ReadableInkWhenLit(bg, textColor))
                .RowH(rowH).Bg(bg).BgHover(GuiTheme.Hover(bg)).Clickable(hit, onClick);
        }

        /// <summary>
        /// A true/false preference: its label at the left and a Regular switch at the right edge, and only the switch flips it, never its row or its
        /// label (DSN-1 v4). <paramref name="onToggle"/> is given the new value.
        /// </summary>
        /// <remarks>
        /// The row spans its column (WStar) and is as tall as the switch with the room of its ring: left to its content, the star label would get no
        /// width and the switch would sit on it.
        /// </remarks>
        /// <param name="lockedReason">Why the preference does nothing now, null where it does. The switch keeps its side, dims and takes no press, and
        /// the reason is on hover, over the label too, since that is where the eye is.</param>
        public static Layout.Node SwitchRow(string label, bool on, string action, Action<bool> onToggle, float fontSize, RGBAColor32 labelInk,
            string? lockedReason = null)
        {
            var words = Layout.Builder.Text(label, fontSize, labelInk, TextAlign.Near, TextAlign.Center).WStar();
            return Layout.Builder.HStack(
                    lockedReason is null ? words : words.WithTooltip(lockedReason),
                    Layout.Builder.Switch(on, onToggle, GuiTheme.Theme, Layout.SwitchSize.Regular, lockedReason: lockedReason,
                        hit: new HitResult.ButtonHit(action)))
                .CrossCenter().WStar();
        }

        /// <summary>
        /// Builds a horizontal labeled-input row: <c>[label fixed-labelW | field *]</c>.
        /// <para>
        /// The field is a <see cref="Layout.Content.TextInput"/> leaf, so declaring the row is the whole
        /// declaration: the painter draws it, registers its click region, its focus and its I-beam, and puts
        /// it in Tab order. It used to emit a keyed <see cref="Layout.Content.Fill"/> that the caller had to
        /// match with a dictionary entry and a painter lambda -- three places a compiler could not keep in
        /// agreement, where a mistyped key produced a silently blank field rather than an error.
        /// </para>
        /// </summary>
        /// <param name="inputFontSize">Field text size, when it differs from the label's (most panels draw
        /// the value a little smaller than its label). Defaults to <paramref name="fontSize"/>.</param>
        /// <param name="focusOnOpen">The field takes the keyboard when it appears, as the first field of an editor
        /// that has just opened does (<see cref="Layout.Content.TextInput.FocusOnOpen"/>).</param>
        public static Layout.Node LabeledInputRow(
            string label, float labelW, float rowH, float padding, float fontSize,
            RGBAColor32 textColor, TextInputState input, RGBAColor32? bg = null, float? inputFontSize = null,
            bool focusOnOpen = false)
        {
            var labelLeaf = Layout.Builder.Text(label, fontSize, textColor).WFixed(labelW).HStar();
            var fieldLeaf = Layout.Builder.TextInput(input, inputFontSize ?? fontSize, focusOnOpen: focusOnOpen).Stretch();
            var row = Layout.Builder.HStack(labelLeaf, fieldLeaf).WStar().HFixed(rowH);
            return bg is { } b ? row.Bg(b) : row;
        }

        /// <summary>
        /// Builds a full stepper row including its own label: [label * | [-] valueText [+]].
        /// Disabled dec/inc = no Hit on the respective button leaf. (The control-only variant, where the
        /// label is drawn by the caller, is <see cref="StepperControl"/>.)
        /// </summary>
        public static Layout.Node StepperRow(
            string label, string valueText, float rowH, float padding,
            float fontSize, float stepBtnW,
            RGBAColor32 rowBg, RGBAColor32 btnBg, RGBAColor32 labelColor, RGBAColor32 valueColor, RGBAColor32 bodyText,
            string decHitKey, Action<InputModifier>? onDec,
            string incHitKey, Action<InputModifier>? onInc,
            bool decEnabled = true, bool incEnabled = true)
        {
            var labelLeaf = Layout.Builder.Text(label, fontSize, labelColor).Stretch();
            var iconSize = fontSize * Layout.Content.Icon.TextSizeRatio;

            // A disabled step button keeps its cell but drops the background fill + hit + handler (dimmed).
            Layout.Node StepBtn(Layout.IconKind icon, string hitKey, Action<InputModifier>? onClick, bool stepEnabled)
            {
                var btn = Layout.Builder.Icon(icon, iconSize, bodyText).WFixed(stepBtnW).HStar();
                return stepEnabled
                    ? btn.Bg(btnBg).BgHover(GuiTheme.Hover(btnBg)).Clickable(new HitResult.ButtonHit(hitKey), onClick)
                    : btn;
            }

            var decLeaf = StepBtn(Layout.IconKind.Minus, decHitKey, onDec, decEnabled);
            var valueLeaf = Layout.Builder.Text(valueText, fontSize, valueColor, TextAlign.Center, TextAlign.Center).WFixed(stepBtnW * 2f).HStar();
            var incLeaf = StepBtn(Layout.IconKind.Plus, incHitKey, onInc, incEnabled);

            return Layout.Builder.HStack(labelLeaf, decLeaf, valueLeaf, incLeaf).RowH(rowH).Bg(rowBg);
        }
    }
}

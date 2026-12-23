using TianWen.Lib.Devices;
using System;
using System.Collections.Immutable;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Sequencing;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// Colours + design-unit metrics for the Session configuration form, bundled so
    /// <see cref="SessionConfigLayout.Build"/> reads them from one place (mirrors
    /// <see cref="EquipmentPanelStyle"/>). Every size is a <i>design unit</i> -- the layout engine scales
    /// the whole tree by dpiScale in a single pass, so nothing here is pre-multiplied (this is the
    /// discipline that keeps the form free of the double-DPI bug the earlier whole-panel attempt hit).
    /// </summary>
    public readonly record struct SessionConfigStyle(
        FormRowLayout.StepperStyle Stepper,
        RGBAColor32 HeaderBg, RGBAColor32 HeaderText,
        RGBAColor32 BodyText, RGBAColor32 DimText,
        RGBAColor32 RowBg, RGBAColor32 RowAltBg, RGBAColor32 SelectedRowBg,
        RGBAColor32 DisabledBg,
        RGBAColor32 WarnText,
        float FontSize, float HeaderHeight, float ItemHeight,
        float LabelWidth, float Padding);

    /// <summary>
    /// Builds the entire <see cref="SessionConfiguration"/> form as ONE surface-agnostic
    /// <see cref="Layout.Node"/> tree -- the "full single-panel tree" (Phase 4 of the layout-engine plan).
    /// Earlier tabs adopted the engine per row (each stepper / toggle its own <c>RenderLayout</c>, the
    /// vertical flow still an imperative <c>cursor += itemH</c> walk); this builder owns the <i>whole</i>
    /// vertical flow -- section headers, alternating row backgrounds, the selected-row highlight, the
    /// per-field label + control -- as a single declarative <see cref="Layout.Node.Stack"/>. The host
    /// arranges it once into a tall bounds offset by the scroll position and clips to the panel
    /// (scroll-via-root-bounds-offset), so there is no per-row cursor math left.
    ///
    /// The config form is the cleanest candidate for this because it is flat and data-driven
    /// (<see cref="SessionConfigGroups.Groups"/> -> groups -> typed fields). Every node is a real
    /// Text / Box / control subtree -- NOT a <see cref="Layout.Content.Fill"/> leaf that re-dispatches to an
    /// imperative renderer, which is the facade the EquipmentTab whole-tree attempt degraded into and was
    /// reverted for. Interactive widgets that genuinely resist the static engine (the right-hand camera
    /// settings + observation list) stay imperative; this is only the left config form.
    /// </summary>
    public static class SessionConfigLayout
    {
        private static readonly Action<InputModifier> NoOp = _ => { };

        /// <summary>
        /// The list the config rows declare themselves as, and the one the keyboard cursor is opened on.
        /// Named so the row and the cursor cannot drift into two spellings of one list.
        /// </summary>
        public const string FieldListId = "ConfigField";

        /// <summary>
        /// The text shown in a stepper's centre value cell: formatted value + optional unit. Public so the
        /// host measures the shared value-column width against the exact strings this builder renders (one
        /// source of truth -- a drift here would mis-size the column).
        /// </summary>
        public static string FormatStepperDisplay(ConfigFieldDescriptor field, SessionConfiguration config)
        {
            var value = field.FormatValue(config);
            return field.Unit.Length > 0 ? $"{value} {field.Unit}" : value;
        }

        /// <summary>
        /// Builds the form tree. <paramref name="valueWidth"/> is the shared (design-unit) stepper value
        /// column width measured by the host so every stepper aligns. The three callbacks are optional so
        /// the builder stays unit-testable; the host wires them to mutate <c>SessionConfiguration</c> +
        /// request a redraw. When <paramref name="running"/> is true the controls keep their hit surface
        /// but drop their handlers (dimmed / inert), matching the rest of the tabs.
        /// <paramref name="wordsCut"/> says of a field that its words are wider than the column the host gave them
        /// (<see cref="SessionConfigStyle.LabelWidth"/>): its row then says the whole of them on hover.
        /// </summary>
        public static Layout.Node Build(
            ImmutableArray<ConfigGroup> groups,
            SessionConfiguration config,
            int selectedFieldIndex,
            bool running,
            float valueWidth,
            in SessionConfigStyle style,
            Func<int, Action<InputModifier>?>? onSelectField = null,
            Func<ConfigFieldDescriptor, Action<InputModifier>?>? onDecrement = null,
            Func<ConfigFieldDescriptor, Action<InputModifier>?>? onIncrement = null,
            ProfileData? profile = null,
            Func<ConfigFieldDescriptor, bool>? wordsCut = null)
        {
            var btnW = style.Stepper.ButtonDesignW;
            var children = ImmutableArray.CreateBuilder<Layout.Node>();
            var globalIdx = 0;

            if (running)
            {
                children.Add(Banner(style));
            }

            for (var gi = 0; gi < groups.Length; gi++)
            {
                var group = groups[gi];
                children.Add(Header(group.Name, style));

                for (var fi = 0; fi < group.Fields.Length; fi++)
                {
                    var field = group.Fields[fi];
                    var idx = globalIdx++;
                    var isSelected = idx == selectedFieldIndex;
                    // Alternating background resets per group (matches the old fi % 2 walk).
                    var rowBg = isSelected ? style.SelectedRowBg : (fi % 2 == 0 ? style.RowBg : style.RowAltBg);
                    // The dimmed ink is not read on the chosen row's fill at night (2.94:1), so there all that row says is body text. By day it
                    // is, and a locked value stays dimmed as in every other row: in body text it looked like the one that could still be changed.
                    children.Add(FieldRow(field, idx, rowBg, config, valueWidth, btnW, running,
                        isSelected ? style with { DimText = GuiTheme.ReadableInk(rowBg, style.DimText, style.BodyText) } : style,
                        onSelectField, onDecrement, onIncrement, profile, wordsCut?.Invoke(field) is true));
                }

                // Small gap between groups (mirrors the old cursor += padding * 0.5 step).
                children.Add(GroupGap(style.Padding * 0.5f));
            }

            return Layout.Builder.VStack(children.ToImmutable().AsSpan())
                .WStar();
        }

        // Section header: inset label over a header-coloured band. A Text leaf cannot carry padding (the
        // painter draws it at the node's full rect), so the left inset is a fixed pad cell in a Stack.
        // The panel beside the form draws its headings by it too.
        internal static Layout.Node Header(string name, in SessionConfigStyle style) =>
            Layout.Builder.HStack(
                Pad(style.Padding),
                Layout.Builder.Text(name, style.FontSize, style.HeaderText).Stretch())
            .RowH(style.HeaderHeight).Bg(style.HeaderBg);

        private static Layout.Node GroupGap(float height) =>
            Layout.Builder.Spacer().RowH(height);

        private static Layout.Node Pad(float width) =>
            Layout.Builder.Spacer().ColW(width);

        /// <summary>The sentence the page shows, and every locked switch gives as its tooltip, while a session runs.</summary>
        public const string LockedBanner = "The session is running: its settings are locked until it stops.";

        // Space above and below a row's two lines, in design units: the row's height is the engine's measure of
        // name + description + this, never a constant.
        private const float RowPadY = 6f;
        /// <summary>The description's size as a share of the name's.</summary>
        public const float DescriptionScale = 0.8f;

        // The warning banner: Warn ink on a faint Warn wash over the row colour, moved as far off that wash as its words need (4.4:1 in Light as it is).
        private static Layout.Node Banner(in SessionConfigStyle style)
        {
            var wash = RGBAColor32.Mix(style.RowBg, style.WarnText, 0.18f);
            return Layout.Builder.HStack(
                    Layout.Builder.Text(LockedBanner, style.FontSize, GuiTheme.ReadableInk(wash, style.WarnText), TextAlign.Near, TextAlign.Center).Stretch())
                .Pad(style.Padding, RowPadY).WStar()
                .Bg(wash);
        }

        /// <summary>A field's words as its row draws them, the name over what it does. The host measures the words' column by these.</summary>
        public static Layout.Node Words(ConfigFieldDescriptor field, in SessionConfigStyle style)
            => field.Description.Length > 0
                ? Layout.Builder.VStack(
                    Layout.Builder.Text(field.Name, style.FontSize, style.BodyText, TextAlign.Near, TextAlign.Center, trim: TextTrim.End),
                    Layout.Builder.Text(field.Description, style.FontSize * DescriptionScale, style.DimText, TextAlign.Near, TextAlign.Center, trim: TextTrim.End))
                : Layout.Builder.VStack(
                    Layout.Builder.Text(field.Name, style.FontSize, style.BodyText, TextAlign.Near, TextAlign.Center, trim: TextTrim.End));

        private static readonly ConfigFieldDescriptor NoField =
            new ConfigFieldDescriptor("", ConfigFieldKind.IntStepper, "", static _ => "", static c => c, static c => c);

        /// <summary>
        /// A row with nothing in its two columns, the words' and the value's: what the engine measures of it is what every row holds beside
        /// them. The host asks that before it can say how wide the two may be.
        /// </summary>
        public static Layout.Node RowOfEmptyColumns(in SessionConfigStyle style)
            => FieldRow(NoField, 0, style.RowBg, new SessionConfiguration(), valueWidth: 0f, style.Stepper.ButtonDesignW, running: false,
                style with { LabelWidth = 0f }, onSelectField: null, onDecrement: null, onIncrement: null, profile: null, wordsCut: false);

        // One field row: [ name over description ]  [ caveat ]  [ control at the right edge ].
        private static Layout.Node FieldRow(
            ConfigFieldDescriptor field, int idx, RGBAColor32 rowBg,
            SessionConfiguration config, float valueWidth, float btnW, bool running, in SessionConfigStyle style,
            Func<int, Action<InputModifier>?>? onSelectField,
            Func<ConfigFieldDescriptor, Action<InputModifier>?>? onDecrement,
            Func<ConfigFieldDescriptor, Action<InputModifier>?>? onIncrement,
            ProfileData? profile, bool wordsCut)
        {
            // Name over description is the select-clickable region and takes the row's remaining width. The words
            // take the host's measured column (style.LabelWidth, the widest line the host found; an ellipsis where the
            // tab is narrower), so the form's floor holds them beside the control; the padding sits INSIDE the
            // region, so the whole row height answers a press, and is added to the words' width. The control registers later
            // (children win), so a stepper button or a switch still gets its own press and a press on the row or its
            // words only moves the keyboard selection.
            var selectCell = Words(field, style).WFixed(style.LabelWidth + style.Padding * 2f).Pad(style.Padding, RowPadY)
                .Clickable(new HitResult.ListItemHit(FieldListId, idx), onSelectField?.Invoke(idx));
            if (wordsCut)
            {
                selectCell = selectCell.WithTooltip(field.Description.Length > 0 ? $"{field.Name}: {field.Description}" : field.Name);
            }

            var control = Control(field, config, valueWidth, btnW, running, style, onDecrement, onIncrement);

            // A caveat is a fact about the rig overriding this preference (see ConfigFieldDescriptor.Caveat); it sits
            // beside the control in the warning colour and, like the plain gap it replaces, is a star: it adds nothing
            // to the form's measured floor, so it coming and going does not move the split.
            var gap = field.Caveat?.Invoke(config, profile) is { } caveat
                ? Layout.Builder.Text($"\u26A0 {caveat}", style.FontSize * 0.85f, style.WarnText, TextAlign.Far, TextAlign.Center).Stretch()
                : Layout.Builder.Spacer().Stretch();
            var row = Layout.Builder.HStack(selectCell, gap, Pad(style.Padding), control, Pad(style.Padding));
            return row.CrossCenter().WStar().Bg(rowBg);
        }

        private static Layout.Node Control(
            ConfigFieldDescriptor field, SessionConfiguration config, float valueWidth, float btnW, bool running,
            in SessionConfigStyle style,
            Func<ConfigFieldDescriptor, Action<InputModifier>?>? onDecrement,
            Func<ConfigFieldDescriptor, Action<InputModifier>?>? onIncrement)
        {
            // What a stepper and the cycle cell are both wide, their edges included, so that they stand in one column. The engine's own sum of the cell's
            // parts adds its edge on both sides, which made it 2 units wider than the steppers.
            var controlW = btnW * 2f + valueWidth;
            switch (field.Kind)
            {
                case ConfigFieldKind.BoolToggle:
                {
                    // Only the switch flips the preference. While a session runs it is locked: dimmed, its side kept,
                    // the reason its tooltip, no press.
                    var isOn = field.FormatValue(config) == "ON";
                    var flip = onIncrement?.Invoke(field);
                    return Layout.Builder.Switch(isOn, flip is null ? null : _ => flip(InputModifier.None),
                        GuiTheme.Theme, Layout.SwitchSize.Regular,
                        lockedReason: running ? LockedBanner : null,
                        hit: new HitResult.ButtonHit($"Toggle:{field.Label}"));
                }

                case ConfigFieldKind.EnumCycle:
                {
                    // One cell is the whole control: a press anywhere on it steps the value on. It stands where the steppers do and is shaped
                    // as they are, its value under their values and its mark under their [+]. Fill and ink are the palette's own for a control:
                    // on a wash of the accent the value read at 1.8:1 at night.
                    var palette = GuiTheme.Palette;
                    var ink = running ? style.Stepper.DisabledText : palette.ControlText;
                    var cell = Layout.Builder.HStack(
                            Pad(btnW),
                            Layout.Builder.Text(field.FormatValue(config), style.FontSize, ink, TextAlign.Center, TextAlign.Center).Stretch(),
                            FormRowLayout.StepMark("\u25B6", style.Stepper.ButtonFontSize, ink).WFixed(btnW).HStar())
                        .WFixed(controlW).HFixed(style.ItemHeight)
                        .Bg(running ? style.DisabledBg : palette.ControlFill).Radius(style.Stepper.ButtonRadius)
                        .Clickable(new HitResult.ButtonHit($"Cycle:{field.Label}"), running ? null : onIncrement?.Invoke(field));
                    if (style.Stepper.ButtonEdge is { } edge)
                    {
                        cell = cell.Border(edge, GuiTheme.Metrics.ControlEdgeWidth, style.Stepper.ButtonRadius);
                    }

                    return running ? cell : cell.BgHover(palette.ControlFillHover);
                }

                default:
                {
                    // [-] value [+] via the shared builder; the value cell is Star, so a Fixed total width
                    // makes it equal the shared measured column and every stepper aligns.
                    var display = FormatStepperDisplay(field, config);
                    var ctrl = FormRowLayout.StepperControl(style.Stepper,
                        "\u2212", $"Dec:{field.Label}", onDecrement?.Invoke(field) ?? NoOp,
                        "+", $"Inc:{field.Label}", onIncrement?.Invoke(field) ?? NoOp,
                        display, style.FontSize, running ? style.DimText : style.BodyText, enabled: !running);

                    return ctrl with { Width = Layout.Sizing.Fixed(controlW), Height = Layout.Sizing.Fixed(style.ItemHeight) };
                }
            }
        }
    }
}

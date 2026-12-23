using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// Renderer-agnostic Session configuration tab. Left: scrollable SessionConfiguration form.
    /// Right: per-OTA camera settings + observation list.
    /// </summary>
    public class SessionTab<TSurface>(Renderer<TSurface> renderer) : PixelWidgetBase<TSurface>(renderer)
    {
        // Layout constants (at 1x scale)
        private static readonly float BaseFontSize     = GuiTheme.Metrics.BaseFontSize;
        private const float BaseItemHeight    = 26f;
        private static readonly float BaseHeaderHeight = GuiTheme.Metrics.HeaderHeight;
        private static readonly float BasePadding      = GuiTheme.Metrics.Padding;
        private const float BaseStepperBtnW   = 28f;
        private const float BaseValueW        = 80f;
        private const float BaseLabelW        = 160f;
        private const float BaseObsRowHeight  = 26f;
        private const float BaseSeparatorW    = 1f;
        private const float BaseObsPanelWidth = 440f;

        /// <summary>The least the right panel is given beside the form; with less room than this for it, the tab stacks.</summary>
        private const float BaseObsPanelLeastWidth = 320f;

        /// <summary>
        /// The least of the form's own scroll lines it keeps when the two halves are stacked: the right panel is
        /// served its whole height first (it is what the tab is opened for, and the form scrolls), down to this.
        /// </summary>
        private const float StackedFormLeastLines = 3f;

        /// <summary>The Start Session button's height, inside the panel's padding.</summary>
        private const float BaseStartButtonHeight = 36f;

        // Colors. The palette-derived ones are PROPERTIES, not static readonly fields: a field
        // initialiser snapshots the palette at type-init, so this tab went on painting the startup
        // scheme through every theme switch. RGBAColor32 is a struct, so reading through allocates
        // nothing. What literals remain are CATEGORICAL series (index N, no severity to express)
        // or the two-trace exemption, each noted at its declaration.
        private static RGBAColor32 ContentBg      => GuiTheme.Palette.ContentBg;
        private static RGBAColor32 PanelBg        => GuiTheme.Palette.PanelBg;
        private static RGBAColor32 HeaderBg       => GuiTheme.Palette.HeaderBg;
        private static RGBAColor32 HeaderText     => GuiTheme.Palette.HeaderText;
        private static RGBAColor32 BodyText       => GuiTheme.Palette.BodyText;
        private static RGBAColor32 DimText        => GuiTheme.Palette.DimText;
        private static RGBAColor32 SeparatorColor => GuiTheme.Palette.Separator;
        private static RGBAColor32 StepperBg      => GuiTheme.Palette.Separator;
        private static RGBAColor32 RowAltBg       => GuiTheme.AltRowBg;
        private static RGBAColor32 AccentColor    => GuiTheme.Palette.Accent;
        private static RGBAColor32 WarningColor   => GuiTheme.Palette.Warn;
        private static RGBAColor32 HintText       => GuiTheme.Palette.DimText;
        private static RGBAColor32 OtaHeaderBg    => GuiTheme.Palette.HeaderBg;
        private static RGBAColor32 FrameCountText => GuiTheme.Palette.Success;
        private static RGBAColor32 SelectedRowBg           => GuiTheme.Palette.Selection;

        /// <summary>Per-frame Fill-leaf painter dispatch for the observation list's single RenderLayout
        /// (the per-row exposure value cell). Render-thread-only, so a plain Dictionary is safe.</summary>
        private readonly Dictionary<string, Action<RectF32>> _obsFills = new();

        /// <summary>
        /// The observation list's scroll, its viewport the rect the engine arranges the list to (it is declared
        /// <see cref="Layout.Node.WithScroll"/>, so the router brings it the wheel). The list used to build only
        /// the rows that fit and drop the rest without saying so.
        /// </summary>
        private readonly ListScrollController _obsScroll = new ListScrollController { Mode = ScrollBarMode.Decorative };

        /// <summary>The observation list's scroll, for tests.</summary>
        internal ListScrollController ObservationScroll => _obsScroll;

        /// <summary>Cached reference to time provider for observation list rendering.</summary>
        private ITimeProvider? _timeProvider;

        /// <summary>Tab state (configuration values, per-OTA camera settings, scroll offset).</summary>
        public SessionTabState State { get; } = new SessionTabState();

        /// <summary>
        /// The config form's scroll. The form is declared <see cref="Layout.Node.WithScroll"/>, so the engine states
        /// its extent and viewport; one atom is one form line (<see cref="ListScrollController.AtomDesignUnits"/>),
        /// which keeps <see cref="SessionTabState.ConfigScrollOffset"/>, the mirror the terminal host reads, in lines
        /// as its rows are. It owns the fractional offset (the trackpad wheel carry) and the clamp. The bar is drawn
        /// as the observation list's is: the form had none, so nothing said it scrolled.
        /// </summary>
        private readonly ListScrollController _configScroll =
            new ListScrollController { Mode = ScrollBarMode.Decorative, AtomDesignUnits = BaseItemHeight };

        /// <summary>
        /// The narrowest tab, in design units, that still holds the form beside the panel, as the last render
        /// measured it: the form's own floor, the rule and the panel's least. A test draws the tab at exactly this
        /// width, where the form has its floor and nothing to spare.
        /// </summary>
        internal float SideBySideLeastWidth { get; private set; }

        /// <summary>Where the last render arranged the form, in device px: the whole of it, and the part left of its scrollbar.</summary>
        internal (RectF32 Viewport, RectF32 Content) FormArea => (_configScroll.Viewport, _configScroll.ContentArea);


        // -----------------------------------------------------------------------
        // Public entry point
        // -----------------------------------------------------------------------

        public void Render(
            GuiAppState appState,
            PlannerState plannerState,
            RectF32 contentRect,
            ITimeProvider? timeProvider = null)
        {
            BeginFrame();
            // DPI comes from the inherited DpiScale (host-set); local alias keeps the px math unchanged.
            var dpiScale = DpiScale;
            _timeProvider = timeProvider;
            RenderLayout(Layout.Builder.Spacer().Bg(ContentBg), contentRect);
            CloseFieldsWithoutTheKeyboard();

            // Reinitialize per-OTA settings when the profile changes
            if (State.NeedsReinitialization(appState.ActiveProfile))
            {
                State.InitializeFromProfile(appState.ActiveProfile, appState.CameraCapabilitiesOf);
            }
            // The config form's caveats compare a preference against the profile (the flip deadline against
            // the mount safety limit); the form is built deeper in, where the profile is not in scope.
            State.ActiveProfileData = appState.ActiveProfile?.Data;

            // The config form on the left, a rule, and the right panel (camera settings + observation list). The
            // panel used to take a fixed width and the form the rest, so in a window narrower than the two together
            // the form's steppers ran off its edge and its labels were cut (1000 px at 150% was enough; found by
            // WireframeSweepTests). The form is now given at least what the engine measures its widest row to need,
            // the panel what is left up to its full width, and where even the panel's least does not fit beside the
            // form the two are stacked, the form above. The whole tab is ONE tree in design units, the form and the
            // panel declared in it alike, and each of the two scrolls in the engine (WithScroll).
            // A caveat beside a value is a star, which adds nothing to the measure, so it coming and going does not
            // move the split.
            // The tab's width in design units, the unit every node below is declared in.
            var tabW = contentRect.Width / dpiScale;
            var style = ConfigStyle;
            // What a row of the form holds beside its words and its value, as the engine measures one with nothing in the two,
            // and the column it reserves for the form's scroll bar.
            var rowRest = WidthOf(Layout.Builder.VStack(SessionConfigLayout.RowOfEmptyColumns(style)).WithScroll(_configScroll));
            var (widestValue, widestWords) = MeasureColumns(style);
            // The value column is bounded by the whole tab, so even stacked (where the form has the tab's width) a
            // long value cannot push a row's steppers past its edge.
            _stepperValueW = Math.Min(widestValue, Math.Max(BaseValueW, tabW - rowRest - BaseLabelW));
            // The words column is bounded by what the tab leaves beside the widest control: there a longer line ends in an
            // ellipsis, and its row says the whole of it on hover.
            // A unit over: the painter fits a line to its column without a tolerance, and a width that goes to design units
            // and back can come out a hair under the text's own.
            _labelColW = Math.Min(widestWords + 1f, Math.Max(BaseLabelW, tabW - rowRest - _stepperValueW));
            // The form scrolls in the engine, one atom a form line: the engine measures it, slides it and clips it,
            // and the row an arrow key lands on is brought into view by the widget base (RevealListRow). It used to
            // sum its own rows into a height and a Y per field, to feed a hand-fed controller and scroll a field
            // into view, beside a panel the engine already scrolled.
            _configScroll.TrackColor = SeparatorColor;
            _configScroll.ThumbColor = GuiTheme.Palette.SeparatorStrong;
            var form = BuildConfigTree(
                    wordsCut: widestWords > _labelColW ? field => WidthOfWords(field, style) > _labelColW : null)
                .WithScroll(_configScroll).Bg(ContentBg);
            // The form's floor is the measure of the SCROLLED node, so it holds the bar's column beside the widest
            // row (DIR.Lib 11.66; measured bare, the floor was one bar short of what the arrange then reserved).
            var formNeed = WidthOf(form);
            var panel = BuildRightPanel(appState, plannerState);
            var rule = Layout.Builder.Spacer().Bg(SeparatorColor);
            // Each floor is stated once: the side-by-side tree declares them and the fit test below reads the same
            // values (a star's floor is not part of the engine's measure of the row, so the test cannot ask it).
            SideBySideLeastWidth = formNeed + BaseSeparatorW + BaseObsPanelLeastWidth;
            var fitsSideBySide = SideBySideLeastWidth <= tabW;
            // The panel's ceiling is what the form's floor leaves, up to its full width: the engine freezes a capped star
            // first, so a ceiling above that share took the panel its full width and pushed it past the tab once the
            // form's floor grew (the settings rows carry a description).
            var panelMost = Math.Clamp(tabW - formNeed - BaseSeparatorW, BaseObsPanelLeastWidth, BaseObsPanelWidth);
            var tab = fitsSideBySide
                ? Layout.Builder.HStack(
                    form.WStar(1f, min: formNeed).HStar(),
                    rule.WFixed(BaseSeparatorW).HStar(),
                    // Equal shares between the form's floor and the panel's ceiling. The two bounds cannot both bind
                    // (the ceiling binds in a wide tab, the floor in a narrow one), which matters: the engine freezes a
                    // capped star and a floored one in the same pass, and a panel weighted to fill first overflowed
                    // the tab.
                    panel.WStar(1f, min: BaseObsPanelLeastWidth, max: panelMost).HStar())
                // Stacked, the panel is served first, up to its own measured height, out of what the form's floor
                // leaves, and the form (which scrolls) takes the rest. A fixed share of the height used to split
                // them, which in a short tab left the observations room for their header alone, and in a tall one
                // a band of empty panel under them.
                : Layout.Builder.VStack(
                    form.WStar().HStar(1f, min: BaseItemHeight * StackedFormLeastLines),
                    rule.HFixed(BaseSeparatorW).WStar(),
                    panel.WStar().HStarUpToContent());
            RenderLayout(tab, contentRect,
                drawFill: (fill, r) => { if (fill.Key is { } k && _obsFills.TryGetValue(k, out var painter)) painter(r); });

            // The terminal host reads the form's scroll in lines, which is what an atom is here.
            State.ConfigScrollOffset = _configScroll.AtomOffset;
        }

        // -----------------------------------------------------------------------
        // Input handling
        // -----------------------------------------------------------------------

        public override bool HandleInput(InputEvent evt)
        {
            switch (evt)
            {
                case InputEvent.KeyDown(var key, _):
                    return HandleConfigKey(key);

                default:
                    // Wheel + touch/mouse drag over the config form via the controller (its viewport is the
                    // rect the engine last arranged the form to, so right-panel input falls through untouched;
                    // before the first frame the extent is empty and every event is ignored). Field rows +
                    // stepper buttons are registered clickables the host dispatches BEFORE HandleInput, so
                    // only unclaimed presses land here \u2014 an empty-space tap selects nothing, hence the
                    // pending tap is drained and dropped.
                    if (_configScroll.HandleInput(evt))
                    {
                        _configScroll.TakeAtomTap();
                        State.NeedsRedraw = true;
                        return true;
                    }
                    return false;
            }
        }

        // Wired on first use: the cursor belongs to the widget base, and there is no constructor of this
        // class to bind it in without giving up the primary one.
        private bool _fieldCursorWired;

        private bool HandleConfigKey(InputKey key)
        {
            switch (key)
            {
                case InputKey.Up:
                case InputKey.Down:
                    SyncFieldCursor();
                    MoveListCursor(key == InputKey.Down ? 1 : -1);
                    return true;

                case InputKey.Left when !State.IsSessionRunning:
                    State.DecrementSelectedField();
                    return true;

                case InputKey.Right when !State.IsSessionRunning:
                case InputKey.Enter when !State.IsSessionRunning:
                    State.IncrementSelectedField();
                    return true;

                default:
                    return false;
            }
        }

        /// <summary>
        /// Places the keyboard's cursor on the selected field before a step, and hangs the scroll on it.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The selection lives in <see cref="SessionTabState.SelectedFieldIndex"/> because the terminal
        /// host reads it too, so the cursor is placed FROM it rather than owning it: a click writes the
        /// index straight, and this brings the cursor to wherever the index is before the arrows move it.
        /// </para>
        /// <para>
        /// Opened with the row COUNT, which is what lets it walk a form taller than its panel. The form is a
        /// scroll node, so an off-screen row registers nothing, and a cursor with no count stops dead at the
        /// bottom of the window -- the reason this list could not take a cursor before DIR.Lib 9.2.
        /// </para>
        /// </remarks>
        private void SyncFieldCursor()
        {
            if (!_fieldCursorWired)
            {
                _fieldCursorWired = true;
                // The step brings its row into view itself (MoveListCursor reveals it in the form's scroll).
                ListCursor.Moved += index =>
                {
                    State.SelectedFieldIndex = index;
                    State.NeedsRedraw = true;
                };
            }

            ListCursor.Open(SessionConfigLayout.FieldListId, State.SelectedFieldIndex, State.FieldCount);
        }

        /// <summary>
        /// Opens the exposure field on proposal <paramref name="proposalIdx"/>, seeded with its current
        /// sub-exposure. Reached by a double-click DECLARED on the exposure cell
        /// (<see cref="Layout.Node.DoubleClickable"/>), which replaced a host arm that caught the second press
        /// and then searched the arranged tree for an "exp:{index}" key under the pointer to learn which cell
        /// it was: the cell that was pressed already knew.
        /// </summary>
        private void BeginExposureEdit(PlannerState plannerState, int proposalIdx)
        {
            var (target, before) = (plannerState.Proposals[proposalIdx].Target, plannerState.Proposals[proposalIdx].SubExposure);
            State.EditingExposureIndex = proposalIdx;
            EditInPlace(State.ExposureInput, $"{(int)(before ?? SessionContent.EffectiveDefaultSubExposure(State)).TotalSeconds}",
                take: text =>
                {
                    if (SessionTabState.TryParseExposureInput(text, out var exposure))
                    {
                        PlannerActions.SetSubExposure(plannerState, proposalIdx, target, exposure);
                    }
                },
                putBack: () => PlannerActions.SetSubExposure(plannerState, proposalIdx, target, before),
                close: () => State.EditingExposureIndex = -1);
        }

        /// <summary>
        /// Opens <paramref name="input"/> in the place of a value. What is typed is taken as it is typed, so that Start, pressed beside an open
        /// field, sends what the field says; it used to send the value from before, unless Enter came first. Enter closes the field, and so does
        /// a press elsewhere, which takes the keyboard from it (<see cref="CloseFieldsWithoutTheKeyboard"/>); Escape puts back what was there.
        /// </summary>
        private void EditInPlace(TextInputState input, string seed, Action<string> take, Action putBack, Action close)
        {
            // The exposures share a field, and the cameras' settings another. One that is open on another value is let go of first: the focus
            // leaves a field alone that has the keyboard already, with the other value's text in it.
            Ui.Focus.BlurIfFocused(input);
            input.OnTextChanged = take;
            input.OnCommit = _ =>
            {
                Close();
                return Task.CompletedTask;
            };
            input.OnCancel = () =>
            {
                putBack();
                Close();
            };
            // Through the focus owner, seeded and selected in one call. This was three spellings of
            // one act -- Activate, SelectAll, and a DEFERRED ActivateTextInputSignal that re-focused
            // the field a frame later -- from before the tab had a route to the owner; it has one
            // now, Ui.Focus being the window's own.
            Ui.Focus.Focus(input, seed);
            State.NeedsRedraw = true;

            void Close()
            {
                close();
                PostSignal(new DeactivateTextInputSignal());
                State.NeedsRedraw = true;
            }
        }

        /// <summary>Puts the value back in the place of a field that has lost the keyboard.</summary>
        private void CloseFieldsWithoutTheKeyboard()
        {
            if (!State.ExposureInput.IsActive)
            {
                State.EditingExposureIndex = -1;
            }
            if (!State.CameraSettingInput.IsActive)
            {
                State.EditingCameraSetting = null;
            }
        }

        // -----------------------------------------------------------------------
        // Right panel: camera settings (top) + observation list (bottom)
        // -----------------------------------------------------------------------

        // Button colors
        private static RGBAColor32 StartBtnBg      => GuiTheme.GoButtonBg;
        private static RGBAColor32 StartBtnText    => GuiTheme.GoButtonInk;
        private static RGBAColor32 DisabledBtnBg   => GuiTheme.Palette.Separator;
        private static RGBAColor32 DisabledBtnText => GuiTheme.Palette.DimText;

        // Shared stepper button styling for this tab (design-unit [-]/[+] look), passed to
        // FormRowLayout.StepperControl so the config + camera steppers share one definition.
        // Computed, never a static readonly field: a field initialised FROM the palette keeps the palette of the moment
        // the class loaded, so F12 turned the window red and left this tab's whole form in Dark (found 2026-11-14).
        private static FormRowLayout.StepperStyle SessionStepperStyle => new(
            StepperBg, BodyText, DisabledBtnBg, DimText, BaseFontSize, BaseStepperBtnW,
            ButtonEdge: GuiTheme.Palette.SeparatorStrong, ButtonRadius: StepperRadius);

        // DSN-1 v4's rounded, edged stepper buttons (design units).
        private const float StepperRadius = 6f;

        // Bundles every colour + design-unit metric the config form needs into one value so
        // SessionConfigLayout.Build reads them from a single place (mirrors EquipmentPanelStyle).
        // Computed for the reason SessionStepperStyle is.
        private static SessionConfigStyle ConfigStyle => new(
            Stepper: SessionStepperStyle,
            HeaderBg: HeaderBg, HeaderText: HeaderText,
            BodyText: BodyText, DimText: DimText,
            RowBg: ContentBg, RowAltBg: RowAltBg, SelectedRowBg: SelectedRowBg,
            DisabledBg: DisabledBtnBg,
            WarnText: GuiTheme.Palette.Warn,
            FontSize: BaseFontSize, HeaderHeight: BaseHeaderHeight, ItemHeight: BaseItemHeight,
            LabelWidth: BaseLabelW, Padding: BasePadding);

        /// <summary>
        /// The right panel as ONE tree in design units: the camera settings at their own height, a rule, the
        /// observations (their list scrolling once it is given less than it holds), and the Start button at the
        /// foot. Its height is the engine's measure of these, which the stacked tab serves first; it used to be
        /// carved by a dock from a camera band summed by hand and a list that counted its rows into what was left.
        /// </summary>
        private Layout.Node BuildRightPanel(GuiAppState appState, PlannerState plannerState)
        {
            var bands = new List<Layout.Node>
            {
                // Each band declares its width: a child of a stack is Auto across it, so rows whose columns are
                // stars would sit at their natural width (each band was the root of its own arrange before, and a
                // root fills its rect).
                BuildCameraSettings(appState).WStar(),
                Layout.Builder.Spacer().RowH(BaseSeparatorW).Bg(SeparatorColor),
                BuildObservationList(plannerState).WStar().HStarUpToContent(),
            };

            // Start button: offered when proposals exist; startable only tonight and with no session running.
            if (plannerState.Proposals.Length > 0)
            {
                var isTonight = !plannerState.PlanningDate.HasValue;
                var btnNode = Layout.Builder.Button(
                    State.IsSessionRunning ? "Session running…" : isTonight ? "▶ Start Session" : "Start (tonight only)",
                    Layout.ButtonKind.Accent, () => PostSignal(new StartSessionSignal()), GuiTheme.Theme,
                    disabledReason: State.IsSessionRunning ? "A session is already running" : isTonight ? null : "A session can only start for tonight",
                    hit: new HitResult.ButtonHit("StartSession"), fill: true);

                // A plain star above the button takes what the list leaves, so the button rests at the foot of a
                // tall panel as it did when it was docked there.
                bands.Add(Layout.Builder.Spacer().HStar());
                bands.Add(Layout.Builder.VStack(btnNode.RowH(MathF.Max(BaseStartButtonHeight, GuiTheme.Metrics.ButtonHeight))).Pad(BasePadding).WStar());
            }

            return Layout.Builder.VStack([.. bands]).Bg(PanelBg);
        }

        // -----------------------------------------------------------------------
        // Per-OTA camera settings
        // -----------------------------------------------------------------------

        private Layout.Node BuildCameraSettings(GuiAppState appState)
        {
            // ONE arranged tree: "Camera Settings" header + per-OTA (name header, a row a setting). The stepper value cells are Star, so
            // every row is the same width and the value columns align with no measured-width pass. Was a cursor walk with a
            // MeasureValueColumnWidth pre-pass. Label column fixed; the stepper fills the rest.
            var rows = new List<Layout.Node>
            {
                SessionConfigLayout.Header("Camera Settings", ConfigStyle),
            };

            var cameras = State.CameraSettings;
            if (cameras.Length == 0)
            {
                rows.Add(Layout.Builder.Text("No cameras configured.", BaseFontSize * 0.9f, HintText, TextAlign.Center, TextAlign.Center)
                    .RowH(BaseItemHeight));
                return Layout.Builder.VStack([.. rows]);
            }

            for (var i = 0; i < cameras.Length; i++)
            {
                var cam = cameras[i];

                // OTA header: name + f-ratio
                var fRatioStr = !double.IsNaN(cam.FRatio) ? $"  f/{cam.FRatio:0.#}" : "";
                rows.Add(Layout.Builder.HStack(Layout.Builder.Text($"{cam.OtaName}{fRatioStr}", BaseFontSize, BodyText).Stretch())
                    .Pad(BasePadding, 0f).RowH(BaseItemHeight).Bg(OtaHeaderBg));

                foreach (var kind in CameraSettingsForm.Kinds)
                {
                    if (CameraSettingsForm.Has(cam, kind))
                    {
                        rows.Add(BuildCameraSetting(appState, i, cam, kind).Bg(kind is CameraSettingKind.Gain ? RowAltBg : PanelBg));
                    }
                }

                // Gap between OTAs
                rows.Add(Layout.Builder.Spacer().RowH(BasePadding * 0.5f));
            }

            return Layout.Builder.VStack([.. rows]);
        }

        /// <summary>
        /// One setting of a camera: its name and a stepper, whose value opens a field on a double-click where it is a number. A value nobody set is
        /// dimmed and in brackets, and says on hover where it comes from.
        /// </summary>
        private Layout.Node BuildCameraSetting(GuiAppState appState, int ota, PerOtaCameraSettings camera, CameraSettingKind kind)
        {
            const float labelW = 80f;
            var now = appState.CameraReadingOf(camera.Camera);
            var shown = CameraSettingsForm.Show(camera, kind, now);
            // Locked while a session runs, as the banner over the form says of all the settings: a run reads none of them once it has started.
            var canChange = shown.CanChange && !State.IsSessionRunning;
            var canType = CameraSettingsForm.CanType(camera, kind);

            Layout.Node value;
            if (State.EditingCameraSetting is { } editing && editing == (ota, kind))
            {
                value = Layout.Builder.TextInput(State.CameraSettingInput, BaseFontSize * 0.9f);
            }
            else
            {
                // A name can be longer than the column, a number cannot.
                value = Layout.Builder.Text(shown.Text, canType ? BaseFontSize : BaseFontSize * 0.9f, canChange && shown.IsSet ? BodyText : DimText,
                    TextAlign.Center, TextAlign.Center).WithTooltip(canType ? shown.Hint : $"{shown.Text}: {shown.Hint}");
                if (canChange && canType)
                {
                    value = value.Clickable(new HitResult.ButtonHit($"Edit:{kind}:{ota}")).DoubleClickable(_ => BeginCameraSettingEdit(appState, ota, kind));
                }
            }

            void Step(bool up, InputModifier modifiers) => State.ChangeCamera(ota, before => CameraSettingsForm.Step(before, kind, up,
                fine: (modifiers & InputModifier.Shift) != 0, appState.CameraReadingOf(before.Camera)));

            var stepper = FormRowLayout.StepperControl(SessionStepperStyle,
                canType ? "\u2212" : "\u25c0", $"Dec:{kind}:{ota}", modifiers => Step(up: false, modifiers),
                canType ? "+" : "\u25b6", $"Inc:{kind}:{ota}", modifiers => Step(up: true, modifiers),
                value,
                decEnabled: canChange && CameraSettingsForm.CanStep(camera, kind, up: false, now),
                incEnabled: canChange && CameraSettingsForm.CanStep(camera, kind, up: true, now));
            return Layout.Builder.HStack(
                    Layout.Builder.Text($"{kind}", BaseFontSize * 0.9f, DimText).WFixed(labelW).HStar(),
                    stepper.Stretch())
                .Pad(BasePadding, 0f).RowH(BaseItemHeight);
        }

        /// <summary>Opens the field on one setting of a camera, with what is set of it; an empty field takes the setting back.</summary>
        private void BeginCameraSettingEdit(GuiAppState appState, int ota, CameraSettingKind kind)
        {
            if (ota >= State.CameraSettings.Length)
            {
                return;
            }

            var before = CameraSettingsForm.ValueOf(State.CameraSettings[ota], kind);
            State.EditingCameraSetting = (ota, kind);
            State.CameraSettingInput.Placeholder = kind is CameraSettingKind.Setpoint ? "\u00b0C" : CameraSettingsForm.CamerasOwn;
            EditInPlace(State.CameraSettingInput, $"{before}",
                take: text => State.ChangeCamera(ota, camera => CameraSettingsForm.Type(camera, kind, text, appState.CameraReadingOf(camera.Camera))),
                putBack: () => State.ChangeCamera(ota, camera => CameraSettingsForm.With(camera, kind, before)),
                close: () => State.EditingCameraSetting = null);
        }

        // -----------------------------------------------------------------------
        // Observation list with exposure steppers and frame estimates
        // -----------------------------------------------------------------------

        private Layout.Node BuildObservationList(PlannerState plannerState)
        {
            var dpiScale = DpiScale;
            // Font from the inherited FontPath (host-set); captured by the exposure-cell painter lambda below.
            var fontPath = FontPath;
            _obsFills.Clear();

            const float colNumW = 22f;
            const float colExpW = 100f;
            const float colFrameW = 50f;
            var expBtnW = BaseStepperBtnW * 0.85f;

            // "Observations" header + column headers, then per-proposal (row1: # / target / exposure stepper /
            // frames, row2: time window) as ONE arranged tree. The exposure value cell stays a keyed Fill --
            // its painter shows the value text (+ registers the double-click-to-edit region) or the inline
            // text input while editing -- dispatched through _obsFills. Was a y += rowH cursor walk.
            var rows = new List<Layout.Node>
            {
                SessionConfigLayout.Header("Observations", ConfigStyle),
            };

            if (plannerState.Proposals.Length == 0)
            {
                rows.Add(Layout.Builder.Text("No targets pinned.", BaseFontSize * 0.9f, HintText, TextAlign.Center, TextAlign.Center).RowH(BaseObsRowHeight));
                rows.Add(Layout.Builder.Text("Use the Planner tab to add targets.", BaseFontSize * 0.9f, HintText, TextAlign.Center, TextAlign.Center).RowH(BaseObsRowHeight));
                return Layout.Builder.VStack([.. rows]);
            }

            // Column header row
            rows.Add(Layout.Builder.HStack(
                    Layout.Builder.Text("#", BaseFontSize * 0.85f, DimText, TextAlign.Near, TextAlign.Center).WFixed(colNumW).HStar(),
                    Layout.Builder.Text("Target", BaseFontSize * 0.85f, DimText, TextAlign.Near, TextAlign.Center).Stretch(),
                    Layout.Builder.Text("Exp", BaseFontSize * 0.85f, DimText, TextAlign.Center, TextAlign.Center).WFixed(colExpW).HStar(),
                    Layout.Builder.Text("~N", BaseFontSize * 0.85f, DimText, TextAlign.Center, TextAlign.Center).WFixed(colFrameW).HStar())
                .Pad(BasePadding, 0f).RowH(BaseObsRowHeight));
            rows.Add(Layout.Builder.Spacer().RowH(BaseSeparatorW).Bg(SeparatorColor));

            // A run's plan is the one it started with, so the exposures are locked with the rest of the page.
            var locked = State.IsSessionRunning;
            var valueInk = locked ? DimText : BodyText;
            var proposals = plannerState.Proposals;
            var sliders = plannerState.HandoffSliders;
            var dark = plannerState.AstroDark;
            var twilight = plannerState.AstroTwilight;
            // What a target without an exposure of its own is taken at, the configured default included: the rows used to say the f-ratio's
            // while the run took the configured one.
            var defaultExposure = SessionContent.EffectiveDefaultSubExposure(State);

            // Every proposal is a row of the scrolling list below the headers, which the engine clips to the room
            // the panel gives it; it used to build only the rows that fit and drop the rest without a word.
            var items = new List<Layout.Node>(proposals.Length * 3);
            for (var i = 0; i < proposals.Length; i++)
            {
                var proposal = proposals[i];
                var capturedI = i;
                var bgColor = i % 2 == 0 ? PanelBg : RowAltBg;

                // Remaining window (clipped to now)
                var windowStart = i > 0 && i - 1 < sliders.Length ? sliders[i - 1] : dark;
                var windowEnd = i < sliders.Length ? sliders[i] : twilight;
                var effectiveStart = windowStart;
                var utcNow = (_timeProvider ?? SystemTimeProvider.Instance).GetUtcNow();
                if (utcNow > windowStart && utcNow < windowEnd)
                {
                    effectiveStart = utcNow;
                }
                var window = effectiveStart != default && windowEnd != default
                    ? windowEnd - effectiveStart
                    : TimeSpan.Zero;

                var subExp = proposal.SubExposure ?? defaultExposure;
                var expStr = SessionContent.FormatExposure(subExp);

                // Exposure value cell. The two states are two different NODES rather than one Fill that
                // branches inside its painter: editing is a TextInput leaf, display stays a Fill because it
                // is genuinely bespoke. The display cell DECLARES its double-click-to-edit, so the press
                // reaches this cell's own proposal index and no host arm has to find the cell again.
                var expKey = $"exp:{i}";
                _obsFills[expKey] = r =>
                    DrawText(expStr, fontPath, r.X, r.Y, r.Width, r.Height, BaseFontSize * 0.9f * dpiScale, valueInk, TextAlign.Center, TextAlign.Center);
                var expCell = State.EditingExposureIndex == capturedI
                    ? Layout.Builder.TextInput(State.ExposureInput, BaseFontSize * 0.9f)
                    : locked
                        ? Layout.Builder.Fill(key: expKey)
                        : Layout.Builder.Fill(key: expKey)
                            .Clickable(new HitResult.ButtonHit($"EditExp:{i}"))
                            .DoubleClickable(_ => BeginExposureEdit(plannerState, capturedI))
                            .WithTooltip("Double-click to type an exposure");

                Layout.Node ExpButton(Layout.IconKind icon, string hit, Action<InputModifier> onClick)
                {
                    var button = Layout.Builder.Icon(icon, BaseFontSize * 0.85f * Layout.Content.Icon.TextSizeRatio, valueInk)
                        .WFixed(expBtnW).HStar().Bg(locked ? DisabledBtnBg : StepperBg)
                        .Clickable(new HitResult.ButtonHit(hit), locked ? null : onClick);
                    return locked ? button : button.BgHover(GuiTheme.Hover(StepperBg));
                }

                var expStepper = Layout.Builder.HStack(
                    ExpButton(Layout.IconKind.Minus, $"Dec:Exp:{i}",
                        _ => Step(up: false)),
                    expCell.Stretch(),
                    ExpButton(Layout.IconKind.Plus, $"Inc:Exp:{i}",
                        _ => Step(up: true)));

                void Step(bool up)
                {
                    if (capturedI < plannerState.Proposals.Length)
                    {
                        PlannerActions.SetSubExposure(plannerState, capturedI, proposal.Target,
                            SessionTabState.StepExposure(plannerState.Proposals[capturedI].SubExposure ?? defaultExposure, up));
                        State.NeedsRedraw = true;
                    }
                }

                var frameCount = window > TimeSpan.Zero ? SessionTabState.EstimateFrameCount(window, subExp) : 0;
                var frameStr = frameCount > 0 ? $"~{frameCount}" : "\u2014";

                // Row 1: # | target | exposure stepper | frames
                items.Add(Layout.Builder.HStack(
                        Layout.Builder.Text($"{i + 1}", BaseFontSize * 0.85f, DimText, TextAlign.Near, TextAlign.Center).WFixed(colNumW).HStar(),
                        Layout.Builder.Text(proposal.Target.Name, BaseFontSize, BodyText, TextAlign.Near, TextAlign.Center).Stretch()
                            .WithTooltip(proposal.Target.Name), // the column may cut a long name
                        expStepper.WFixed(colExpW).HStar(),
                        Layout.Builder.Text(frameStr, BaseFontSize * 0.9f, FrameCountText, TextAlign.Center, TextAlign.Center).WFixed(colFrameW).HStar())
                    .Pad(BasePadding, 0f).RowH(BaseObsRowHeight).Bg(bgColor));

                // Row 2: time window + duration (indented past the # column), or an empty bg row
                if (window > TimeSpan.Zero)
                {
                    var tz = plannerState.SiteTimeZone;
                    var startStr = windowStart.ToOffset(tz).ToString("HH:mm");
                    var endStr = windowEnd.ToOffset(tz).ToString("HH:mm");
                    var durColor = window.TotalHours < 1.5 ? WarningColor : AccentColor;
                    var durStr = window.TotalHours >= 1
                        ? $"{(int)window.TotalHours}h {window.Minutes:D2}m"
                        : $"{(int)window.TotalMinutes}m";
                    items.Add(Layout.Builder.HStack(
                            Layout.Builder.Spacer().WFixed(colNumW).HStar(),
                            Layout.Builder.Text($"{startStr}-{endStr}  ({durStr})", BaseFontSize * 0.85f, durColor, TextAlign.Near, TextAlign.Center).Stretch())
                        .Pad(BasePadding, 0f).RowH(BaseObsRowHeight * 0.8f).Bg(bgColor));
                }
                else
                {
                    items.Add(Layout.Builder.Spacer().RowH(BaseObsRowHeight * 0.8f).Bg(bgColor));
                }

                // Thin separator
                items.Add(Layout.Builder.Spacer().RowH(BaseSeparatorW).Bg(SeparatorColor));
            }

            _obsScroll.TrackColor = SeparatorColor;
            _obsScroll.ThumbColor = GuiTheme.Palette.SeparatorStrong;
            rows.Add(Layout.Builder.VStack([.. items]).WithScroll(_obsScroll).WStar().HStarUpToContent());
            return Layout.Builder.VStack([.. rows]);
        }

        // -----------------------------------------------------------------------
        // Helpers
        // -----------------------------------------------------------------------

        // -----------------------------------------------------------------------
        // Configuration form panel (left side, scrollable)
        // -----------------------------------------------------------------------

        /// <summary>
        /// The widths of the form's two columns in design units, the least a column has included: the widest value (e.g. "Auto (3min)") with its padding, so
        /// long ones neither clip nor collide with the buttons while every stepper aligns in one column, and the widest name or description. Both as the
        /// engine measures the rows' own text at the size it is drawn at: a renderer rounds its glyphs' size, so a line measured in design units was drawn
        /// 3 % wider at 150 % than its column.
        /// </summary>
        private (float Value, float Words) MeasureColumns(in SessionConfigStyle style)
        {
            var (value, words, fields) = (BaseValueW, BaseLabelW, 0);
            foreach (var group in SessionConfigGroups.Groups)
            {
                foreach (var field in group.Fields)
                {
                    fields++;
                    words = Math.Max(words, WidthOfWords(field, style));
                    if (field.Kind is not ConfigFieldKind.BoolToggle) // a switch shows no value and has a size of its own
                    {
                        var shown = Layout.Builder.Text(SessionConfigLayout.FormatStepperDisplay(field, State.Configuration), style.FontSize, style.BodyText);
                        value = Math.Max(value, WidthOf(shown) + 2f * BasePadding);
                    }
                }
            }

            State.FieldCount = fields;
            return (value, words);
        }

        /// <summary>
        /// The stepper value column's width in design units: the widest value, measured once a frame by
        /// <see cref="Render"/>, so the form is arranged with the column it was measured with.
        /// </summary>
        private float _stepperValueW = BaseValueW;

        /// <summary>The width of the name-and-description column in design units, measured with the value column.</summary>
        private float _labelColW = BaseLabelW;

        /// <summary>How wide a field's words are drawn, in design units.</summary>
        private float WidthOfWords(ConfigFieldDescriptor field, in SessionConfigStyle style) => WidthOf(SessionConfigLayout.Words(field, style));

        /// <summary>
        /// The width the engine measures a tree to need, in design units, the unit the tab's tree is declared in. The engine measures at the size the
        /// tree is drawn at, in device px.
        /// </summary>
        private float WidthOf(Layout.Node node) => MeasureLayout(node, new Layout.Size<float>(float.MaxValue, float.MaxValue)).Width / DpiScale;

        private Layout.Node BuildConfigTree(Func<ConfigFieldDescriptor, bool>? wordsCut) => SessionConfigLayout.Build(
            SessionConfigGroups.Groups, State.Configuration, State.SelectedFieldIndex, State.IsSessionRunning,
            _stepperValueW, ConfigStyle with { LabelWidth = _labelColW },
            onSelectField: idx => _ => { State.SelectedFieldIndex = idx; State.NeedsRedraw = true; },
            onDecrement: field => _ => { State.Configuration = field.Decrement(State.Configuration); State.IsDirty = true; State.NeedsRedraw = true; },
            onIncrement: field => _ => { State.Configuration = field.Increment(State.Configuration); State.IsDirty = true; State.NeedsRedraw = true; },
            profile: State.ActiveProfileData,
            wordsCut: wordsCut);
    }
}

using System;
using DIR.Lib;
using TianWen.Lib.Sequencing;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// Flats mode (<see cref="LiveSessionMode.Flats"/>): the side panel for on-demand flat capture.
    /// Setup phase renders an illumination-source selector + flats-per-filter stepper + Start; while a
    /// run is going on (<see cref="LiveSessionState.IsFlatRunGoingOn"/>, the view's node's) it renders the flat phase +
    /// status + Cancel. The centre preview viewer (shared with Preview / PolarAlign) shows the metering
    /// and kept frames the session publishes. Mirrors <see cref="LiveSessionTab{TSurface}"/>'s
    /// <c>.Polar</c> partial.
    /// </summary>
    public partial class LiveSessionTab<TSurface>
    {
        /// <summary>
        /// Surface-level precondition hint for the Flats Start button. The authoritative check lives
        /// in <c>AppSignalHandler.StartFlatsSignal</c> (device hub, cover/calibrator presence, mount for
        /// sky) and returns its own notifications; this is only a UX hint about whether the click will
        /// take.
        /// </summary>
        private static (bool Enabled, string Reason) EvaluateFlatsPreconditions(LiveSessionState state)
        {
            if (state.OtaCount == 0)
            {
                return (false, "Flats: no OTA configured");
            }
            if (state.FlatSetupSource is FlatIlluminationChoice.SkyDusk or FlatIlluminationChoice.SkyDawn
                && string.IsNullOrEmpty(state.MountDisplayName))
            {
                return (false, "Sky-flats: connect a mount first");
            }
            return (true, "Start flat capture");
        }

        /// <summary>Human label for the illumination-source selector.</summary>
        private static string FlatSourceLabel(FlatIlluminationChoice choice) => choice switch
        {
            FlatIlluminationChoice.Calibrator => "Calibrator / panel",
            FlatIlluminationChoice.SkyDusk => "Sky flats (dusk)",
            FlatIlluminationChoice.SkyDawn => "Sky flats (dawn)",
            _ => "?"
        };

        /// <summary>What a run with this source does, for the setup panel.</summary>
        internal static string FlatSourceHint(FlatIlluminationChoice choice) => choice switch
        {
            FlatIlluminationChoice.Calibrator => "Uses the OTA's cover/calibrator (flip-flat, panel, or manual light panel). Converge once, then shoot.",
            FlatIlluminationChoice.SkyDusk => "Slews near the anti-solar zenith (tracking off) and re-meters each frame as the sky darkens.",
            FlatIlluminationChoice.SkyDawn => "Slews near the anti-solar zenith (tracking off) and re-meters each frame as the sky brightens.",
            _ => ""
        };

        /// <summary>
        /// Side panel for Flats mode, replacing the exposure-log panel while
        /// <see cref="LiveSessionMode.Flats"/> is active. Setup form when idle, phase + status + Cancel
        /// while a run is in flight.
        /// </summary>
        private void RenderFlatsSidePanel(LiveSessionState state, RectF32 rect,
            float fontSize, float pad, float rowH)
        {
            var fontPath = FontPath;
            // A run is in flight while the view's node runs one (the mirror's report). Running -> phase/status/Cancel.
            if (state.IsFlatRunGoingOn)
            {
                DrawText("Flat Capture", fontPath,
                    rect.X + pad, rect.Y, rect.Width - pad * 2, rowH, fontSize, HeaderText, TextAlign.Near, TextAlign.Center);
                RenderFlatsRunningRows(state, rect, rect.X + pad, rect.Y + rowH + pad, rect.Width - pad * 2, rowH, fontSize, pad);
                return;
            }

            // SETUP: the WHOLE panel is ONE tree rooted at the host-provided rect -- there is no internal
            // x0/y cursor and no per-row `new RectF32`. Header + source + count + hint stack from the top
            // (the Dock fill); Cancel/Start pin to the bottom (Dock.Bottom). Every sub-rect the panel draws
            // comes from the arrangement, not hand-computed pixels; the only rect passed is the panel's own.
            var (canStart, reason) = EvaluateFlatsPreconditions(state);

            Layout.Node LabeledRow(string label, Layout.Node control) =>
                Layout.Builder.HStack(
                        Layout.Builder.Text(label, BaseFontSize * 0.78f, DimText).WStar(0.42f).HStar(),
                        control.WStar(0.58f).HStar())
                    .RowH(BaseRowHeight);

            Layout.Node CountStep(Layout.IconKind icon, string action, Action onClick) =>
                Layout.Builder.Icon(icon, BaseFontSize * 0.78f * Layout.Content.Icon.TextSizeRatio, BodyText)
                    .WFixed(24f).HStar().Bg(GuiTheme.NeutralButtonBg).BgHover(GuiTheme.Hover(GuiTheme.NeutralButtonBg))
                    .Clickable(new HitResult.ButtonHit(action), _ => { onClick(); });

            var buttonRowH = MathF.Max(BaseRowHeight * 1.2f, GuiTheme.Metrics.ButtonHeight);

            var content = Layout.Builder.VStack(
                Layout.Builder.Text("Flat Capture", BaseFontSize, HeaderText).RowH(BaseRowHeight),
                Layout.Builder.Spacer().RowH(BasePadding),
                LabeledRow("Source",
                    Layout.Builder.Text(FlatSourceLabel(state.FlatSetupSource), BaseFontSize * 0.78f, BodyText, TextAlign.Center, TextAlign.Center)
                        .Bg(GuiTheme.PrimaryButtonBg).BgHover(GuiTheme.Hover(GuiTheme.PrimaryButtonBg))
                        .Clickable(new HitResult.ButtonHit("FlatsSetupSource"), _ =>
                        {
                            state.FlatSetupSource = state.FlatSetupSource switch
                            {
                                FlatIlluminationChoice.Calibrator => FlatIlluminationChoice.SkyDusk,
                                FlatIlluminationChoice.SkyDusk => FlatIlluminationChoice.SkyDawn,
                                _ => FlatIlluminationChoice.Calibrator,
                            };
                            state.NeedsRedraw = true;
                        })),
                LabeledRow("Per filter",
                    Layout.Builder.HStack(
                        CountStep(Layout.IconKind.Minus, "FlatsSetupCountMinus", () => { state.FlatSetupPerFilter = Math.Max(1, state.FlatSetupPerFilter - 1); state.NeedsRedraw = true; }),
                        Layout.Builder.Text($"{state.FlatSetupPerFilter}", BaseFontSize * 0.78f, BrightText, TextAlign.Center, TextAlign.Center).Stretch(),
                        CountStep(Layout.IconKind.Plus, "FlatsSetupCountPlus", () => { state.FlatSetupPerFilter = Math.Min(100, state.FlatSetupPerFilter + 1); state.NeedsRedraw = true; }))),
                Layout.Builder.Spacer().RowH(BasePadding),
                FormRowLayout.Paragraph(FlatSourceHint(state.FlatSetupSource), BaseFontSize * 0.78f, DimText));

            var buttons = Layout.Builder.VStack(
                Layout.Builder.Button("Cancel", Layout.ButtonKind.Standard,
                    () => { state.Mode = LiveSessionMode.Preview; state.FlatStatusMessage = ""; state.NeedsRedraw = true; },
                    GuiTheme.Theme, hit: new HitResult.ButtonHit("FlatsSetupBack"), fill: true).RowH(buttonRowH),
                Layout.Builder.Button("Start", Layout.ButtonKind.Accent,
                    () => PostSignal(new StartFlatsSignal(state.FlatSetupSource, state.FlatSetupPerFilter)),
                    GuiTheme.Theme, disabledReason: canStart ? null : reason,
                    hit: new HitResult.ButtonHit("FlatsSetupStart"), fill: true).RowH(buttonRowH)).WithGap(BasePadding);

            var bottomH = buttonRowH * 2f + BasePadding;
            var tree = Layout.Builder.Dock(InSideScroll(content, _flatsSetupScroll), Layout.Builder.Bottom(buttons, bottomH)).Pad(BasePadding);
            RenderLayout(tree, rect);
        }

        /// <summary>
        /// Running-phase rendering: a phase pill driven by the session phase (Cooling / Flats /
        /// Finalising), the current-activity status line, and a Cancel button. The kept + metering
        /// frames appear in the centre preview viewer.
        /// </summary>
        private void RenderFlatsRunningRows(
            LiveSessionState state, RectF32 rect,
            float x0, float y, float w, float rowH, float fontSize, float pad)
        {
            var fontPath = FontPath;
            var (phaseLabel, phaseColor) = state.Phase switch
            {
                SessionPhase.Initialising => ("CONNECTING", StatusSlewing),
                SessionPhase.Cooling => ("COOLING", StatusSolving),
                SessionPhase.Flats => ("CAPTURING", StatusTracking),
                SessionPhase.Finalising => ("FINALISING", StatusSlewing),
                SessionPhase.Complete => ("COMPLETE", GuiTheme.Palette.Success),
                SessionPhase.Aborted => ("CANCELLED", AbortBg),
                SessionPhase.Failed => ("FAILED", AbortBg),
                _ => (state.Phase.ToString().ToUpperInvariant(), DimText)
            };
            RenderLayout(
                Layout.Builder.Text(phaseLabel, BaseFontSize * 0.95f, BrightText, TextAlign.Center, TextAlign.Center).Bg(phaseColor),
                new RectF32(x0, y, w, rowH));
            y += rowH + pad;

            // Source line
            DrawText($"Source: {FlatSourceLabel(state.FlatSetupSource)}", fontPath,
                x0, y, w, rowH, fontSize * 0.8f, DimText, TextAlign.Near, TextAlign.Center);
            y += rowH;

            // Status line: the session's per-filter current-activity (set during the flat capture loop)
            // is the live progress signal -- flat frames don't flow through TotalFramesWritten, so there
            // is no session-wide count to show. Fall back to the panel's own FlatStatusMessage between
            // phases. Both are mirrored from the session by PollSession.
            var status = !string.IsNullOrEmpty(state.CurrentActivity)
                ? state.CurrentActivity
                : state.FlatStatusMessage;
            // The button's own height (the theme's, at the tab's scale): a rect taller than that stretches it.
            var buttonH = GuiTheme.Metrics.ButtonHeight * DpiScale;
            var buttonY = rect.Y + rect.Height - buttonH - pad * 2;
            if (!string.IsNullOrEmpty(status))
            {
                RenderLayout(FormRowLayout.Paragraph(status, BaseFontSize * 0.85f, BodyText), new RectF32(x0, y, w, MathF.Max(0f, buttonY - pad - y)));
            }

            // Cancel (bottom). A terminal phase disables it (nothing left to cancel).
            var terminal = state.Phase is SessionPhase.Complete or SessionPhase.Aborted or SessionPhase.Failed;
            var cancelInFlight = state.FlatCancelRequested;
            var canCancel = !terminal && !cancelInFlight;
            var cancelNode = Layout.Builder.Button(cancelInFlight ? "Cancelling…" : "Cancel", Layout.ButtonKind.Destructive,
                () => PostSignal(new CancelFlatsSignal()), GuiTheme.Theme,
                disabledReason: canCancel ? null : cancelInFlight ? "Cancelling" : "Nothing left to cancel",
                hit: new HitResult.ButtonHit("FlatsCancel"), fill: true);
            RenderLayout(cancelNode, new RectF32(x0, buttonY, w, buttonH));
        }
    }
}

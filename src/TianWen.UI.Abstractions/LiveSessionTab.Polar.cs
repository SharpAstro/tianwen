using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing;
using TianWen.Lib.Sequencing.PolarAlignment;
using TianWen.UI.Abstractions.Overlays;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// Polar-alignment mode: preconditions, side panel, setup rows, config rows, error gauges.
    /// </summary>
    public partial class LiveSessionTab<TSurface>
    {
        /// <summary>
        /// Surface-level precondition check for the toolbar PA button. Mirrors the
        /// authoritative check in <c>AppSignalHandler.StartPolarAlignmentSignal</c> --
        /// the handler re-validates and returns its own notifications so this is
        /// purely a UX hint about whether the click will succeed.
        /// </summary>
        private static (bool Enabled, string Reason) EvaluatePolarPreconditions(LiveSessionState state)
        {
            // Routine already running -> the PA button becomes a Cancel; the caller
            // handles that via the "active" branch. Treat as enabled here.
            if (state.Mode == LiveSessionMode.PolarAlign)
            {
                return (true, "Cancel polar alignment");
            }
            if (state.OtaCount == 0)
            {
                return (false, "Polar align: no OTA configured");
            }
            if (string.IsNullOrEmpty(state.MountDisplayName))
            {
                return (false, "Polar align: connect a mount first");
            }
            return (true, "Start polar alignment");
        }

        /// <summary>
        /// Side panel for polar-align mode: status pill, error needles, exposure
        /// indicator, IsSettled / IsAligned LEDs, direction-hint badges, Cancel /
        /// Done buttons. Replaces the right-hand exposure-log panel while
        /// <see cref="LiveSessionMode.PolarAlign"/> is active.
        /// </summary>
        private void RenderPolarSidePanel(LiveSessionState state, RectF32 rect,
            float fontSize, float pad, float rowH)
        {
            // Setup phase: routine not yet started -> the whole panel is ONE arranged tree (header +
            // source + config + bottom-pinned Cancel/Start). The running phase keeps its status/gauge
            // flow (raster gauges) below.
            if (PolarSetupOnScreen(state))
            {
                RenderPolarSetupPanel(state, rect);
                return;
            }

            // Running phase: header + source toggle + phase pill + status + phase-A readout + error gauges
            // as ONE arranged tree, with Cancel / Done docked to the bottom. The error gauges stay a raster
            // block (needles + LEDs) painted into a keyed Fill; everything else is declarative. Was a
            // y += rowH cursor with per-row RenderLayout / DrawText calls.
            var (phaseLabel, phaseColor) = state.PolarPhase switch
            {
                PolarAlignmentPhase.Idle => ("IDLE", DimText),
                PolarAlignmentPhase.ProbingExposure => ("PROBING", StatusSolving),
                PolarAlignmentPhase.Rotating => ("ROTATING", StatusSlewing),
                PolarAlignmentPhase.Frame2 => ("FRAME 2", StatusSolving),
                PolarAlignmentPhase.Refining => ("REFINING", StatusTracking),
                PolarAlignmentPhase.Aligned => ("ALIGNED", GuiTheme.Palette.Success),
                PolarAlignmentPhase.RestoringMount => ("RESTORING", StatusSlewing),
                PolarAlignmentPhase.Failed => ("FAILED", AbortBg),
                _ => ("?", DimText)
            };

            var rows = new List<Layout.Node>
            {
                Layout.Builder.Text("Polar Alignment", BaseFontSize, HeaderText).RowH(BaseRowHeight),
                PolarSourceRow(state),
                Layout.Builder.Spacer().RowH(BasePadding),
                Layout.Builder.Text(phaseLabel, BaseFontSize * 0.95f, BrightText, TextAlign.Center, TextAlign.Center)
                    .RowH(BaseRowHeight).Bg(phaseColor),
                Layout.Builder.Spacer().RowH(BasePadding),
            };

            if (state.PolarStatusMessage is { Length: > 0 } status)
            {
                // Two rows are kept for it whatever it says, so what stands under it stays put while it changes; a reason for a failure takes more.
                rows.Add(FormRowLayout.Paragraph(status, BaseFontSize * 0.8f, BodyText).HClamp(BaseRowHeight * 2f));
                rows.Add(Layout.Builder.Spacer().RowH(BasePadding));
            }

            if (state.PolarPhaseAResult is { Success: true } phaseA)
            {
                var lockedMs = phaseA.LockedExposure.TotalMilliseconds;
                rows.Add(Layout.Builder.Text(
                        $"Locked: {lockedMs:F0}ms  ({phaseA.StarsMatchedFrame1}/{phaseA.StarsMatchedFrame2} stars)",
                        BaseFontSize * 0.78f, DimText)
                    .RowH(BaseRowHeight));

                var chordObsArcsec = phaseA.ChordAngleObservedRad * 180.0 / Math.PI * 3600.0;
                var chordPredArcsec = phaseA.ChordAnglePredictedRad * 180.0 / Math.PI * 3600.0;
                var chordDiff = Math.Abs(chordObsArcsec - chordPredArcsec);
                var chordColor = chordDiff < 5 ? StatusTracking : chordDiff < 30 ? StatusSlewing : AbortBg;
                rows.Add(Layout.Builder.Text($"Chord \u0394: {chordDiff:F1}\u2033", BaseFontSize * 0.78f, chordColor).RowH(BaseRowHeight));
                rows.Add(Layout.Builder.Spacer().RowH(BasePadding));
            }

            // Live solve gauges (Az / Alt error needles + Settled/Aligned LEDs) as a raster Fill that fills
            // the remaining height above the docked buttons.
            if (state.LastPolarSolve is not null)
            {
                rows.Add(Layout.Builder.Fill(key: "polarGauges").WStar().HStar(min: PolarGaugesHeight));
            }

            var content = Layout.Builder.VStack([.. rows]);

            // Cancel / Done buttons. The Cancel button gates on three states: idle (greyed), active (red,
            // clickable), and cancellation-in-flight (amber, disabled, "Cancelling..."). The intermediate
            // state covers the gap between the user's click and the session's RestoringMount cleanup
            // completing -- otherwise a mash of repeated clicks could fire multiple Cancel signals.
            var cancelInFlight = state.PolarAlignmentCts is { IsCancellationRequested: true };
            var canCancel = state.Mode == LiveSessionMode.PolarAlign
                && state.PolarPhase != PolarAlignmentPhase.Idle
                && !cancelInFlight;
            var canDone = state.PolarPhase == PolarAlignmentPhase.Aligned
                || (state.PolarPhase == PolarAlignmentPhase.Refining && state.LastPolarSolve is { IsSettled: true, IsAligned: true });

            var cancelBtn = Layout.Builder.Button(cancelInFlight ? "Cancelling…" : "Cancel", Layout.ButtonKind.Destructive,
                () => PostSignal(new CancelPolarAlignmentSignal()), GuiTheme.Theme,
                disabledReason: canCancel ? null : cancelInFlight ? "Cancelling" : "No alignment is running",
                hit: new HitResult.ButtonHit("PolarCancel"), fill: true);

            var doneBtn = Layout.Builder.Button("Done", Layout.ButtonKind.Accent,
                () => PostSignal(new DonePolarAlignmentSignal()), GuiTheme.Theme,
                disabledReason: canDone ? null : "Not aligned yet",
                hit: new HitResult.ButtonHit("PolarDone"), fill: true);

            var buttonRow = Layout.Builder.HStack(cancelBtn, doneBtn)
                .WithGap(BasePadding);

            var tree = Layout.Builder.Dock(InSideScroll(content, _polarRunScroll),
                Layout.Builder.Bottom(buttonRow, MathF.Max(BaseRowHeight * 1.5f, GuiTheme.Metrics.ButtonHeight) + BasePadding)).Pad(BasePadding);
            RenderLayout(tree, rect, drawFill: (fill, r) =>
            {
                if (fill.Key == "polarGauges" && state.LastPolarSolve is { } solve)
                {
                    RenderPolarErrorGauges(state, solve, r.X, r.Y, r.Width, rowH, fontSize, pad);
                }
            });
        }

        /// <summary>
        /// A side panel's rows scroll where the panel is shorter than they are (a short window at 1.5): in a plain stack
        /// they ran under the docked Cancel and Start. Its viewport is the rect the engine last arranged the rows to. One a panel, so
        /// none opens scrolled to where another was left.
        /// </summary>
        private readonly ListScrollController _polarSetupScroll = NewSideScroll();
        private readonly ListScrollController _polarRunScroll = NewSideScroll();
        private readonly ListScrollController _flatsSetupScroll = NewSideScroll();

        private static ListScrollController NewSideScroll()
            => new ListScrollController { Mode = ScrollBarMode.Decorative, AtomDesignUnits = BaseRowHeight };

        private static Layout.Node InSideScroll(Layout.Node rows, ListScrollController scroll)
        {
            scroll.TrackColor = GuiTheme.Palette.Separator;
            scroll.ThumbColor = GuiTheme.Palette.SeparatorStrong;
            return rows.WithScroll(scroll);
        }

        /// <summary>The scroll of the rows the side panel shows, or null for a panel that has none.</summary>
        private ListScrollController? SideScrollOnScreen(LiveSessionState state) => state.Mode switch
        {
            LiveSessionMode.PolarAlign when !state.IsRunning => PolarSetupOnScreen(state) ? _polarSetupScroll : _polarRunScroll,
            LiveSessionMode.Flats when !state.IsFlatRunGoingOn => _flatsSetupScroll,
            _ => null,
        };

        /// <summary>Whether the side panel shows the setup panel (the routine not started), as <see cref="RenderPolarSidePanel"/> decides.</summary>
        private static bool PolarSetupOnScreen(LiveSessionState state)
            => state.Mode == LiveSessionMode.PolarAlign && state.PolarPhase == PolarAlignmentPhase.Idle && state.PolarAlignmentCts is null;

        /// <summary>
        /// Setup-phase panel as ONE arranged tree: header + source toggle + five numeric config rows +
        /// an On-done cycle + Save-frames / Incremental toggles stack from the top (the Dock fill), and
        /// Cancel / Start pin to the bottom (Dock.Bottom). No internal cursor -- the only constructed rect
        /// is the panel rect. Start posts StartPolarAlignmentSignal with a snapshot of PolarSetupConfig.
        /// </summary>
        private void RenderPolarSetupPanel(LiveSessionState state, RectF32 rect)
        {
            var (canStart, startReason) = EvaluatePolarPreconditions(state);
            var cfg = state.PolarSetupConfig;
            var toggleActiveBg = GuiTheme.PrimaryButtonBg;
            var buttonRowH = MathF.Max(BaseRowHeight * 1.2f, GuiTheme.Metrics.ButtonHeight);

            Layout.Node ConfigRow(string label, string valueText, string minusAction, Action onMinus, string plusAction, Action onPlus)
            {
                var btnBg = GuiTheme.NeutralButtonBg;
                var style = new FormRowLayout.StepperStyle(btnBg, BodyText, btnBg, DimText, BaseFontSize * 0.78f, 34f,
                    ButtonEdge: GuiTheme.Palette.SeparatorStrong, ButtonRadius: 6f);
                var stepper = FormRowLayout.StepperControl(style,
                    "-", minusAction, _ => onMinus(),
                    "+", plusAction, _ => onPlus(),
                    valueText, BaseFontSize * 0.78f, BrightText, enabled: true);
                return Layout.Builder.HStack(
                        Layout.Builder.Text(label, BaseFontSize * 0.78f, DimText).WStar(0.42f).HStar(),
                        stepper.WStar(0.58f).HStar())
                    .RowH(BaseRowHeight);
            }

            Layout.Node ChoiceRow(string label, string valueText, RGBAColor32 bg, string action, Action onClick) =>
                Layout.Builder.HStack(
                        Layout.Builder.Text(label, BaseFontSize * 0.78f, DimText).WStar(0.42f).HStar(),
                        Layout.Builder.Text(valueText, BaseFontSize * 0.78f, BodyText, TextAlign.Center, TextAlign.Center)
                            .WStar(0.58f).HStar().Bg(bg).BgHover(GuiTheme.Hover(bg))
                            .Clickable(new HitResult.ButtonHit(action), _ => { onClick(); }))
                    .RowH(BaseRowHeight);

            // A true/false preference is a label at the left and a Regular switch at the right edge; only the switch
            // flips it, never its row or label (DSN-1 v4). The row spans the panel (WStar): left to its content, the star
            // label would get no width and the switch would sit on it.
            Layout.Node SwitchRow(string label, bool on, string action, Action<bool> onToggle) =>
                Layout.Builder.HStack(
                        Layout.Builder.Text(label, BaseFontSize * 0.78f, DimText, TextAlign.Near, TextAlign.Center).WStar(),
                        Layout.Builder.Switch(on, onToggle, GuiTheme.Theme, Layout.SwitchSize.Regular,
                            hit: new HitResult.ButtonHit(action)))
                    .CrossCenter().WStar();

            var onDoneLabel = cfg.OnDone switch
            {
                PolarAlignmentOnDone.ReverseAxisBack => "Reverse",
                PolarAlignmentOnDone.Park => "Park",
                PolarAlignmentOnDone.LeaveInPlace => "Leave",
                _ => "?"
            };
            var reseedText = cfg.RefineFullSolveInterval <= 0 ? "off" : $"{cfg.RefineFullSolveInterval}";

            var content = Layout.Builder.VStack(
                Layout.Builder.Text("Polar Alignment", BaseFontSize, HeaderText).RowH(BaseRowHeight),
                PolarSourceRow(state),
                ConfigRow("Rotation", $"{cfg.RotationDeg:F0}\u00b0",
                    "PolarSetupRotMinus", () => { state.PolarSetupConfig = state.PolarSetupConfig with { RotationDeg = Math.Max(15.0, state.PolarSetupConfig.RotationDeg - 15.0) }; state.NeedsRedraw = true; },
                    "PolarSetupRotPlus", () => { state.PolarSetupConfig = state.PolarSetupConfig with { RotationDeg = Math.Min(180.0, state.PolarSetupConfig.RotationDeg + 15.0) }; state.NeedsRedraw = true; }),
                ConfigRow("Settle", $"{cfg.SettleSeconds:F0}s",
                    "PolarSetupSettleMinus", () => { state.PolarSetupConfig = state.PolarSetupConfig with { SettleSeconds = Math.Max(0.0, state.PolarSetupConfig.SettleSeconds - 1.0) }; state.NeedsRedraw = true; },
                    "PolarSetupSettlePlus", () => { state.PolarSetupConfig = state.PolarSetupConfig with { SettleSeconds = Math.Min(30.0, state.PolarSetupConfig.SettleSeconds + 1.0) }; state.NeedsRedraw = true; }),
                ConfigRow("Target acc", $"{cfg.TargetAccuracyArcmin:F1}\u2032",
                    "PolarSetupAccMinus", () => { state.PolarSetupConfig = state.PolarSetupConfig with { TargetAccuracyArcmin = Math.Max(0.5, state.PolarSetupConfig.TargetAccuracyArcmin - 0.5) }; state.NeedsRedraw = true; },
                    "PolarSetupAccPlus", () => { state.PolarSetupConfig = state.PolarSetupConfig with { TargetAccuracyArcmin = Math.Min(10.0, state.PolarSetupConfig.TargetAccuracyArcmin + 0.5) }; state.NeedsRedraw = true; }),
                ConfigRow("Min stars", $"{cfg.MinStarsForSolve}",
                    "PolarSetupMinStarsMinus", () => { state.PolarSetupConfig = state.PolarSetupConfig with { MinStarsForSolve = Math.Max(5, state.PolarSetupConfig.MinStarsForSolve - 5) }; state.NeedsRedraw = true; },
                    "PolarSetupMinStarsPlus", () => { state.PolarSetupConfig = state.PolarSetupConfig with { MinStarsForSolve = Math.Min(100, state.PolarSetupConfig.MinStarsForSolve + 5) }; state.NeedsRedraw = true; }),
                ConfigRow("Re-seed every", reseedText,
                    "PolarSetupReseedMinus", () => { state.PolarSetupConfig = state.PolarSetupConfig with { RefineFullSolveInterval = Math.Max(0, state.PolarSetupConfig.RefineFullSolveInterval - 10) }; state.NeedsRedraw = true; },
                    "PolarSetupReseedPlus", () => { state.PolarSetupConfig = state.PolarSetupConfig with { RefineFullSolveInterval = Math.Min(200, state.PolarSetupConfig.RefineFullSolveInterval + 10) }; state.NeedsRedraw = true; }),
                Layout.Builder.Spacer().RowH(BasePadding),
                ChoiceRow("On done", onDoneLabel, toggleActiveBg, "PolarSetupOnDone", () =>
                {
                    var next = state.PolarSetupConfig.OnDone switch
                    {
                        PolarAlignmentOnDone.ReverseAxisBack => PolarAlignmentOnDone.Park,
                        PolarAlignmentOnDone.Park => PolarAlignmentOnDone.LeaveInPlace,
                        _ => PolarAlignmentOnDone.ReverseAxisBack,
                    };
                    state.PolarSetupConfig = state.PolarSetupConfig with { OnDone = next };
                    state.NeedsRedraw = true;
                }),
                SwitchRow("Save frames", cfg.SaveFrames, "PolarSetupSaveFrames", on =>
                {
                    state.PolarSetupConfig = state.PolarSetupConfig with { SaveFrames = on };
                    state.NeedsRedraw = true;
                }),
                SwitchRow("Incremental", cfg.UseIncrementalSolver, "PolarSetupUseIncremental", on =>
                {
                    state.PolarSetupConfig = state.PolarSetupConfig with { UseIncrementalSolver = on };
                    state.NeedsRedraw = true;
                }));

            var startBtn = Layout.Builder.Button("Start", Layout.ButtonKind.Accent, () =>
                {
                    var miniIdx = PreviewView is not null ? _previewState.SelectedCameraIndex : -1;
                    var otaIdx = miniIdx >= 0 ? miniIdx : 0;
                    PostSignal(new StartPolarAlignmentSignal(
                        OtaIndex: otaIdx,
                        DeltaRaDeg: state.PolarSetupConfig.RotationDeg,
                        UseGuider: state.PolarAlignUseGuider,
                        Configuration: state.PolarSetupConfig));
                }, GuiTheme.Theme,
                disabledReason: canStart ? null : startReason,
                hit: new HitResult.ButtonHit("PolarSetupStart"), fill: true).RowH(buttonRowH);

            var buttons = Layout.Builder.VStack(
                Layout.Builder.Button("Cancel", Layout.ButtonKind.Standard, () =>
                    {
                        state.Mode = LiveSessionMode.Preview;
                        state.PolarStatusMessage = "";
                        state.NeedsRedraw = true;
                    }, GuiTheme.Theme, hit: new HitResult.ButtonHit("PolarSetupBack"), fill: true).RowH(buttonRowH),
                Layout.Builder.Spacer().RowH(BasePadding),
                startBtn);

            var bottomH = buttonRowH * 2f + BasePadding;
            var tree = Layout.Builder.Dock(InSideScroll(content, _polarSetupScroll), Layout.Builder.Bottom(buttons, bottomH)).Pad(BasePadding);
            RenderLayout(tree, rect);
        }

        /// <summary>
        /// The [Source | Main | Guider] toggle as a Layout.Node, shared by the setup tree and the running
        /// panel. Switching is inert while a run is in flight (only Idle / Failed can switch source).
        /// </summary>
        private Layout.Node PolarSourceRow(LiveSessionState state)
        {
            var canSwitchSource = state.PolarPhase == PolarAlignmentPhase.Idle
                || state.PolarPhase == PolarAlignmentPhase.Failed;
            var activeSrcBg = GuiTheme.PrimaryButtonBg;
            var inactiveSrcBg = GuiTheme.NeutralButtonBg;
            var srcFg = canSwitchSource ? BodyText : DimText;
            var mainFill = state.PolarAlignUseGuider ? inactiveSrcBg : activeSrcBg;
            var mainBtn = Layout.Builder.Text("Main", BaseFontSize * 0.85f, srcFg, TextAlign.Center, TextAlign.Center)
                .WStar(0.35f).HStar().Bg(mainFill)
                .Clickable(new HitResult.ButtonHit("PolarSrcMain"), _ =>
                {
                    if (canSwitchSource && state.PolarAlignUseGuider) { state.PolarAlignUseGuider = false; state.NeedsRedraw = true; }
                });
            // Lit only where a press switches: the source already in use does nothing when pressed.
            if (canSwitchSource && state.PolarAlignUseGuider) mainBtn = mainBtn.BgHover(GuiTheme.Hover(mainFill));

            var guiderFill = state.PolarAlignUseGuider ? activeSrcBg : inactiveSrcBg;
            var guiderBtn = Layout.Builder.Text("Guider", BaseFontSize * 0.85f, srcFg, TextAlign.Center, TextAlign.Center)
                .WStar(0.35f).HStar().Bg(guiderFill)
                .Clickable(new HitResult.ButtonHit("PolarSrcGuider"), _ =>
                {
                    if (canSwitchSource && !state.PolarAlignUseGuider) { state.PolarAlignUseGuider = true; state.NeedsRedraw = true; }
                });
            if (canSwitchSource && !state.PolarAlignUseGuider) guiderBtn = guiderBtn.BgHover(GuiTheme.Hover(guiderFill));

            return Layout.Builder.HStack(
                    Layout.Builder.Text("Source", BaseFontSize * 0.8f, DimText).WStar(0.30f).HStar(),
                    mainBtn,
                    guiderBtn)
                .WithGap(2f).RowH(BaseRowHeight);
        }

        /// <summary>The height <see cref="RenderPolarErrorGauges"/> draws in: two gauges under their labels, two hints, the exposure and two LEDs.</summary>
        private const float PolarGaugesHeight = BaseRowHeight * 8.2f + BasePadding * 3f;

        private float RenderPolarErrorGauges(
            LiveSessionState state,
            LiveSolveResult solve,
            float x0, float y, float w, float rowH, float fontSize, float pad)
        {
            var fontPath = FontPath;
            const double radToArcmin = 60.0 * 180.0 / Math.PI;
            // Use raw (per-frame) errors on the gauge so the user sees their
            // knob nudges land within one solve cycle (~250ms). The smoothed
            // values are still consumed by the IsSettled / IsAligned latches
            // -- the gauge needs responsiveness, the latches need stability.
            // Stale solve (lost lock near pole, FOV slewed away from catalog
            // window): NaN errors / null WCS. Surface a "Solve lost" badge
            // and skip the gauge so the user knows the readout isn't tracking
            // their knob nudges anymore.
            if (solve.Wcs is null || double.IsNaN(solve.AzErrorRad))
            {
                DrawText($"Solve lost ({solve.ConsecutiveFailedSolves} fail)",
                    fontPath, x0, y, w, rowH,
                    fontSize * 0.85f, AbortBg, TextAlign.Near, TextAlign.Center);
                y += rowH + pad;
                DrawText("Move mount slightly off pole and re-solve",
                    fontPath, x0, y, w, rowH,
                    fontSize * 0.78f, DimText, TextAlign.Near, TextAlign.Center);
                y += rowH + pad;
                return y;
            }
            var azArcmin = solve.AzErrorRad * radToArcmin;
            var altArcmin = solve.AltErrorRad * radToArcmin;

            DrawText("Az error", fontPath,
                x0, y, w, rowH,
                fontSize * 0.8f, DimText, TextAlign.Near, TextAlign.Center);
            y = RenderErrorBar(azArcmin, x0, y + rowH, w, rowH * 0.6f, fontSize);
            y += pad;

            DrawText("Alt error", fontPath,
                x0, y, w, rowH,
                fontSize * 0.8f, DimText, TextAlign.Near, TextAlign.Center);
            y = RenderErrorBar(altArcmin, x0, y + rowH, w, rowH * 0.6f, fontSize);
            y += pad;

            // Direction hint badges (where to push the knobs).
            var azHint = azArcmin >= 0 ? "\u2192 East" : "\u2190 West";
            var altHint = altArcmin >= 0 ? "\u2191 Up" : "\u2193 Down";
            DrawText($"Az: {azHint} {Math.Abs(azArcmin):F1}\u2032", fontPath,
                x0, y, w, rowH,
                fontSize * 0.85f, BodyText, TextAlign.Near, TextAlign.Center);
            y += rowH;
            DrawText($"Alt: {altHint} {Math.Abs(altArcmin):F1}\u2032", fontPath,
                x0, y, w, rowH,
                fontSize * 0.85f, BodyText, TextAlign.Near, TextAlign.Center);
            y += rowH + pad;

            // Exposure / star indicator
            DrawText(
                $"{solve.ExposureUsed.TotalMilliseconds:F0}ms  {solve.StarsMatched} stars"
                + (solve.ConsecutiveFailedSolves > 0 ? $"  ({solve.ConsecutiveFailedSolves} fail)" : ""),
                fontPath,
                x0, y, w, rowH,
                fontSize * 0.78f, DimText, TextAlign.Near, TextAlign.Center);
            y += rowH;

            // IsSettled / IsAligned LEDs
            var ledY = y;
            var ledSize = rowH * 0.6f;
            var settledColor = solve.IsSettled ? StatusTracking : DimText;
            var alignedColor = solve.IsAligned ? GuiTheme.Palette.Success : DimText;
            FillRect(x0, ledY + (rowH - ledSize) / 2, ledSize, ledSize, settledColor);
            DrawText("Settled", fontPath,
                x0 + ledSize + pad, ledY, w - ledSize - pad, rowH,
                fontSize * 0.8f, BodyText, TextAlign.Near, TextAlign.Center);
            ledY += rowH;
            FillRect(x0, ledY + (rowH - ledSize) / 2, ledSize, ledSize, alignedColor);
            DrawText("Aligned", fontPath,
                x0 + ledSize + pad, ledY, w - ledSize - pad, rowH,
                fontSize * 0.8f, BodyText, TextAlign.Near, TextAlign.Center);
            return ledY + rowH;
        }

        private float RenderErrorBar(double arcmin, float x, float y, float w, float h, float fontSize)
        {
            var fontPath = FontPath;
            // Centred zero-line bar; needle position scaled to a +/- 30' span (clamped).
            FillRect(x, y, w, h, GraphBg);
            var midX = x + w / 2;
            FillRect(midX, y, 1, h, SeparatorColor);

            const double FullScaleArcmin = 30.0;
            var clamped = Math.Clamp(arcmin, -FullScaleArcmin, FullScaleArcmin);
            var fraction = (float)(clamped / FullScaleArcmin);

            var absArcmin = Math.Abs(arcmin);
            var color = absArcmin < 1.0 ? StatusTracking
                : absArcmin < 5.0 ? StatusSlewing
                : AbortBg;
            var needleX = midX + fraction * (w / 2);
            var needleW = Math.Max(2f, h * 0.25f);
            FillRect(needleX - needleW / 2, y, needleW, h, color);

            DrawText($"{arcmin:+0.0;-0.0}\u2032", fontPath,
                x, y, w, h,
                fontSize * 0.8f, BrightText, TextAlign.Center, TextAlign.Center);
            return y + h;
        }
    }
}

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
        private void RenderPolarSidePanel(LiveSessionState state, RectF32 rect)
        {
            // Setup phase: routine not yet started -> the whole panel is ONE arranged tree (header +
            // source + config + bottom-pinned Cancel/Start).
            if (PolarSetupOnScreen(state))
            {
                RenderPolarSetupPanel(state, rect);
                return;
            }

            // Running phase: header + source toggle + phase pill + status + phase-A readout + error gauges
            // as ONE arranged tree, with Cancel / Done docked to the bottom. Only the needles are painted, each
            // into the keyed Fill of its own bar; everything else is declarative. Was a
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
                PhasePill(phaseLabel, phaseColor),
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

            // Live solve gauges (Az / Alt error needles + Settled/Aligned lights).
            if (state.LastPolarSolve is { } lastSolve)
            {
                rows.AddRange(PolarGaugeRows(lastSolve));
            }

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
                .WithGap(BasePadding)
                .RowH(MathF.Max(BaseRowHeight * 1.5f, GuiTheme.Metrics.ButtonHeight) + BasePadding);

            RenderLayout(SidePanel(Layout.Builder.VStack([.. rows]), _polarRunScroll, buttonRow), rect, drawFill: (fill, r) =>
            {
                if (state.LastPolarSolve is not { } solve)
                {
                    return;
                }
                switch (fill.Key)
                {
                    case PolarAzBar:
                        PaintErrorNeedle(solve.AzErrorRad * RadToArcmin, r);
                        break;
                    case PolarAltBar:
                        PaintErrorNeedle(solve.AltErrorRad * RadToArcmin, r);
                        break;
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
        private readonly ListScrollController _flatsRunScroll = NewSideScroll();

        // Counted in surface units: these rows are of many heights, and a list counted in rows of one height scrolls on for up to two of them past its last.
        private static ListScrollController NewSideScroll() => new ListScrollController { Mode = ScrollBarMode.Decorative };

        /// <summary>One side panel, polar alignment's or the flats': its rows, which scroll, above its buttons, which are as high as the engine measures them.</summary>
        private static Layout.Node SidePanel(Layout.Node rows, ListScrollController scroll, Layout.Node buttons)
        {
            scroll.TrackColor = GuiTheme.Palette.Separator;
            scroll.ThumbColor = GuiTheme.Palette.SeparatorStrong;
            return Layout.Builder.Dock(rows.WithScroll(scroll), new Layout.DockChild(Layout.DockSide.Bottom, buttons, Layout.Sizing.Auto)).Pad(BasePadding);
        }

        /// <summary>
        /// The word for what a run is at, across the panel on the colour of that state. Its ink is chosen for that colour: a state's is light in one
        /// theme and dark in another, and in the body text the word stood at 1.0 to 3.6:1 on it.
        /// </summary>
        private static Layout.Node PhasePill(string label, RGBAColor32 color)
            => Layout.Builder.Text(label, BaseFontSize * 0.95f, GuiTheme.InkOn(color), TextAlign.Center, TextAlign.Center).RowH(BaseRowHeight).Bg(color);

        /// <summary>The scroll of the rows the side panel shows, or null for a panel that has none.</summary>
        private ListScrollController? SideScrollOnScreen(LiveSessionState state) => state.Mode switch
        {
            LiveSessionMode.PolarAlign when !state.IsRunning => PolarSetupOnScreen(state) ? _polarSetupScroll : _polarRunScroll,
            LiveSessionMode.Flats => state.IsFlatRunGoingOn ? _flatsRunScroll : _flatsSetupScroll,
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

            var choice = GuiTheme.ValueButtonOr(GuiTheme.Chosen);
            Layout.Node ChoiceRow(string label, string valueText, string action, Action onClick) =>
                Layout.Builder.HStack(
                        Layout.Builder.Text(label, BaseFontSize * 0.78f, DimText).WStar(0.42f).HStar(),
                        Layout.Builder.Text(valueText, BaseFontSize * 0.78f, choice.Ink, TextAlign.Center, TextAlign.Center)
                            .WStar(0.58f).HStar().Bg(choice.Fill).BgHover(choice.Lit)
                            .Clickable(new HitResult.ButtonHit(action), _ => { onClick(); })
                            .WithEdgeOf(choice))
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
                ChoiceRow("On done", onDoneLabel, "PolarSetupOnDone", () =>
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

            RenderLayout(SidePanel(content, _polarSetupScroll, buttons), rect);
        }

        // The segmented control asks for a cursor and never moves it: each choice keeps the hit it had, which puts it off the arrow keys' walk.
        private readonly ListCursor _polarSourceCursor = new ListCursor();

        /// <summary>
        /// The camera the alignment looks through, a choice of two shared by the setup panel and the running one. It is fixed while a run is in flight
        /// (only Idle and Failed can switch), and the control says so then instead of taking a press that does nothing.
        /// </summary>
        private Layout.Node PolarSourceRow(LiveSessionState state)
        {
            ReadOnlySpan<Layout.ButtonGroupOption<bool>> sources =
            [
                new(false, "Main") { Hit = new HitResult.ButtonHit("PolarSrcMain") },
                new(true, "Guider") { Hit = new HitResult.ButtonHit("PolarSrcGuider") },
            ];
            var canSwitchSource = state.PolarPhase is PolarAlignmentPhase.Idle or PolarAlignmentPhase.Failed;
            return Layout.Builder.HStack(
                    Layout.Builder.Text("Source", BaseFontSize * 0.78f, DimText).WStar(0.42f),
                    Layout.Builder.Segmented(sources, state.PolarAlignUseGuider, useGuider =>
                        {
                            state.PolarAlignUseGuider = useGuider;
                            state.NeedsRedraw = true;
                        }, GuiTheme.Theme, _polarSourceCursor, "polar-source",
                        canSwitchSource ? null : "The source is fixed while an alignment runs.", fillTrack: true, BaseFontSize * 0.85f).WStar(0.58f))
                .CrossCenter().WStar();
        }

        private const double RadToArcmin = 60.0 * 180.0 / Math.PI;
        private const string PolarAzBar = "polarAzBar";
        private const string PolarAltBar = "polarAltBar";

        /// <summary>
        /// The last solve as rows of the panel: each axis' error on its bar, which way its knob goes, the exposure, and whether the solves have
        /// settled and the mount is aligned. The panel's rows are as long as they come out, so a row more here only scrolls sooner.
        /// </summary>
        private static Layout.Node[] PolarGaugeRows(LiveSolveResult solve)
        {
            // Stale solve (lost lock near pole, FOV slewed away from catalog
            // window): NaN errors / null WCS. Surface a "Solve lost" badge
            // and skip the gauge so the user knows the readout isn't tracking
            // their knob nudges anymore.
            if (solve.Wcs is null || double.IsNaN(solve.AzErrorRad))
            {
                return
                [
                    Row($"Solve lost ({solve.ConsecutiveFailedSolves} fail)", 0.85f, AbortBg),
                    Gap(),
                    FormRowLayout.Paragraph("Move mount slightly off pole and re-solve", BaseFontSize * 0.78f, DimText),
                ];
            }

            // Use raw (per-frame) errors on the gauge so the user sees their
            // knob nudges land within one solve cycle (~250ms). The smoothed
            // values are still consumed by the IsSettled / IsAligned latches
            // -- the gauge needs responsiveness, the latches need stability.
            var azArcmin = solve.AzErrorRad * RadToArcmin;
            var altArcmin = solve.AltErrorRad * RadToArcmin;

            // Direction hint badges (where to push the knobs).
            var azHint = azArcmin >= 0 ? "\u2192 East" : "\u2190 West";
            var altHint = altArcmin >= 0 ? "\u2191 Up" : "\u2193 Down";

            return
            [
                Row("Az error", 0.8f, DimText),
                Bar(PolarAzBar, azArcmin),
                Gap(),
                Row("Alt error", 0.8f, DimText),
                Bar(PolarAltBar, altArcmin),
                Gap(),
                Row($"Az: {azHint} {Math.Abs(azArcmin):F1}\u2032", 0.85f, BodyText),
                Row($"Alt: {altHint} {Math.Abs(altArcmin):F1}\u2032", 0.85f, BodyText),
                Gap(),
                // Exposure / star indicator
                Row($"{solve.ExposureUsed.TotalMilliseconds:F0}ms  {solve.StarsMatched} stars"
                    + (solve.ConsecutiveFailedSolves > 0 ? $"  ({solve.ConsecutiveFailedSolves} fail)" : ""), 0.78f, DimText),
                Light("Settled", solve.IsSettled),
                Light("Aligned", solve.IsAligned),
            ];

            static Layout.Node Row(string text, float size, RGBAColor32 color) => Layout.Builder.Text(text, BaseFontSize * size, color).RowH(BaseRowHeight);

            static Layout.Node Gap() => Layout.Builder.Spacer().RowH(BasePadding);

            // The value stands on the bar, over the needle.
            static Layout.Node Bar(string key, double arcmin) => Layout.Builder.Overlay(
                    Layout.Builder.Fill(key: key).Stretch(),
                    Layout.Builder.Text($"{arcmin:+0.0;-0.0}\u2032", BaseFontSize * 0.8f, BodyText, TextAlign.Center, TextAlign.Center).Stretch())
                .RowH(BaseRowHeight * 0.6f);

            // Filled once it is so and empty until then, so that the colour alone does not tell it.
            static Layout.Node Light(string label, bool lit)
            {
                var lamp = Layout.Builder.Spacer().WFixed(BaseRowHeight * 0.6f).HFixed(BaseRowHeight * 0.6f);
                return Layout.Builder.HStack(
                        lit ? lamp.Bg(StatusTracking) : lamp.Border(DimText, GuiTheme.Metrics.ControlEdgeWidth),
                        Layout.Builder.Text(label, BaseFontSize * 0.8f, BodyText).WStar())
                    .WithGap(BasePadding).CrossCenter().RowH(BaseRowHeight);
            }
        }

        /// <summary>An error's bar: its zero in the middle, and the needle as far to one side as the error, up to 30'.</summary>
        private void PaintErrorNeedle(double arcmin, RectF32 bar)
        {
            FillRect(bar.X, bar.Y, bar.Width, bar.Height, GraphBg);
            var midX = bar.X + bar.Width / 2;
            FillRect(midX, bar.Y, 1, bar.Height, SeparatorColor);

            const double FullScaleArcmin = 30.0;
            var clamped = Math.Clamp(arcmin, -FullScaleArcmin, FullScaleArcmin);
            var fraction = (float)(clamped / FullScaleArcmin);

            var absArcmin = Math.Abs(arcmin);
            var color = absArcmin < 1.0 ? StatusTracking
                : absArcmin < 5.0 ? StatusSlewing
                : AbortBg;
            var needleX = midX + fraction * (bar.Width / 2);
            var needleW = Math.Max(2f, bar.Height * 0.25f);
            FillRect(needleX - needleW / 2, bar.Y, needleW, bar.Height, color);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Hosting.Dto;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing;
using TianWen.Lib.Sequencing.PolarAlignment;
using TianWen.UI.Abstractions.Overlays;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// Session-mode chrome: top status strip, schedule timeline, bottom strip, abort-confirm overlay.
    /// </summary>
    public partial class LiveSessionTab<TSurface>
    {
        private void RenderTopStrip(LiveSessionState state, RectF32 rect, float fontSize, ITimeProvider timeProvider)
        {
            RenderLayout(Layout.Builder.Spacer().Bg(HeaderBg), rect);

            var dpiScale = DpiScale;
            var pad = BasePadding * dpiScale;
            var pillW = 140f * dpiScale;
            var pillH = rect.Height - pad * 2;

            if (!state.IsRunning)
            {
                // Mode pill -- doubles as a dropdown trigger so the user can switch
                // between Preview and Polar Align without hunting for a separate
                // toolbar button. The polar-align entry posts the standard signal
                // (re-validated by AppSignalHandler); selecting Preview while polar
                // is active posts a Cancel. Caret hint indicates the click affordance.
                var inPolar = state.Mode == LiveSessionMode.PolarAlign;
                var inPlanetary = state.Mode == LiveSessionMode.Planetary;
                var inFlats = state.Mode == LiveSessionMode.Flats;
                var modePillColor = LiveSessionActions.ModeColor(state.Mode);
                var modePillInk = GuiTheme.InkOn(modePillColor);
                var pillLabel = inPolar ? "POLAR" : inPlanetary ? "PLANETARY" : inFlats ? "FLATS" : "PREVIEW";
                var pillX = rect.X + pad;
                var pillY = rect.Y + pad;
                // Click-to-open: anchor the dropdown directly under the pill. Background, label, caret and
                // click region all bind to ONE node's rect (the HStack, rendered via the layout engine), so
                // the hit target still cannot drift from the paint even though the pill now has two pieces.
                //
                // The caret is an ICON, not a character in the label. It used to be a U+25BE baked into the
                // string, which asks whichever face the host resolved to have that glyph and draws .notdef
                // where it does not; Layout.IconKind names the MEANING and each surface constructs the mark
                // it can draw (the GPU board fills rows of rectangles, the TUI picks a block element).
                //
                // PadX, not Pad: the pill is a FIXED-height bar, so there is no vertical room to give away.
                // Padded symmetrically the content box loses the caret first -- text overflows its rect and
                // goes on looking correct, while an icon, square by its smaller side, collapses to a stub.
                var labelSize = fontSize * 0.9f / dpiScale;
                var caretSize = labelSize * 0.8f;
                var dropdown = state.ModeDropdown;
                var modeLeaf = Layout.Builder.HStack(
                        Layout.Builder.Text(pillLabel, labelSize, modePillInk, TextAlign.Center, TextAlign.Center)
                            .WStar().HStar(),
                        Layout.Builder.Icon(Layout.IconKind.CaretDown, caretSize, modePillInk)
                            .WFixed(caretSize).HFixed(caretSize))
                    .WithGap(caretSize * 0.5f).PadX(caretSize * 0.75f).CrossCenter()
                    .Bg(modePillColor).BgHover(GuiTheme.HoverAwayFrom(modePillInk, modePillColor))
                    .Clickable(new HitResult.ButtonHit("ModePill"), _ =>
                    {
                        if (dropdown.IsOpen)
                        {
                            dropdown.Close();
                            return;
                        }
                        // Polar align is gated on real preconditions (a connected mount, a guide camera).
                        // Stating that HERE, as a disabled entry carrying its reason, is what stopped the
                        // row from being clickable-but-inert: the check used to run after the selection and
                        // write its reason into the polar panel -- a panel you only reach by making the
                        // selection that just failed, so the click simply looked dead.
                        var (polarOk, polarWhy) = EvaluatePolarPreconditions(state);
                        var modes = ImmutableArray.Create(
                            new DropdownItem<LiveSessionMode>("Preview", LiveSessionMode.Preview),
                            DropdownItem<LiveSessionMode>.When(polarOk, "Polar Align", LiveSessionMode.PolarAlign, polarWhy),
                            new DropdownItem<LiveSessionMode>("Planetary", LiveSessionMode.Planetary),
                            new DropdownItem<LiveSessionMode>("Flats", LiveSessionMode.Flats));

                        dropdown.Open(
                            pillX, pillY + pillH, pillW,
                            modes,
                            item =>
                            {
                                // The entry IS the mode: no index-to-enum switch to keep in step with the
                                // label order.
                                var target = item.Value;
                                if (target == state.Mode)
                                {
                                    return;
                                }

                                // Leaving an ACTIVE polar-align routine tears it down via the cancel
                                // signal, which flips Mode back to Preview itself -- so don't also set
                                // the target here (that would race the async handler); the user re-picks
                                // once it has stopped. An idle (setup-phase) polar flips directly below.
                                if (state.Mode == LiveSessionMode.PolarAlign
                                    && !(state.PolarAlignmentCts is null && state.PolarPhase == PolarAlignmentPhase.Idle))
                                {
                                    PostSignal(new CancelPolarAlignmentSignal());
                                    if (target != LiveSessionMode.Preview)
                                    {
                                        state.PolarStatusMessage = "Polar align stopped -- pick the mode again";
                                    }
                                    state.NeedsRedraw = true;
                                    return;
                                }

                                // Same guard for an in-flight flat run: cancel it and let the async
                                // handler flip Mode back; the user re-picks once it has stopped.
                                if (state.Mode == LiveSessionMode.Flats && state.IsFlatRunGoingOn)
                                {
                                    PostSignal(new CancelFlatsSignal());
                                    if (target != LiveSessionMode.Preview)
                                    {
                                        state.FlatStatusMessage = "Flat run stopping -- pick the mode again";
                                    }
                                    state.NeedsRedraw = true;
                                    return;
                                }

                                if (state.Mode == LiveSessionMode.PolarAlign)
                                {
                                    state.PolarStatusMessage = "";
                                }
                                if (state.Mode == LiveSessionMode.Flats)
                                {
                                    state.FlatStatusMessage = "";
                                }

                                switch (target)
                                {
                                    case LiveSessionMode.PolarAlign:
                                    {
                                        // No precondition re-check: the entry could not have been chosen
                                        // unless it was enabled, and re-testing here would be a second
                                        // verdict free to disagree with the one the user was shown.
                                        // Switch into PolarAlign setup (PolarPhase.Idle); the panel's
                                        // Start button fires StartPolarAlignmentSignal after the user
                                        // reviews the config. Auto-enable the WCS grid so meridians
                                        // appear once the first probe frame solves.
                                        if (PreviewView is not null)
                                        {
                                            _previewState.ShowGrid = true;
                                        }
                                        state.Mode = LiveSessionMode.PolarAlign;
                                        state.PolarPhase = PolarAlignmentPhase.Idle;
                                        state.PolarStatusMessage = "Configure and click Start";
                                        break;
                                    }
                                    case LiveSessionMode.Planetary:
                                        state.Mode = LiveSessionMode.Planetary;
                                        break;
                                    case LiveSessionMode.Flats:
                                        // Enter Flats setup: the panel's Start button fires StartFlatsSignal
                                        // after the user picks a source + count. Seed the per-filter count
                                        // from the working copy (persisted across mode switches).
                                        state.Mode = LiveSessionMode.Flats;
                                        state.FlatStatusMessage = "Pick a source and click Start";
                                        break;
                                    default:
                                        state.Mode = LiveSessionMode.Preview;
                                        break;
                                }
                                state.NeedsRedraw = true;
                            });
                        state.NeedsRedraw = true;
                    });
                RenderLayout(modeLeaf, new RectF32(pillX, pillY, pillW, pillH));

                // A rig whose node has gone quiet says so beside the pill (P5b part 6): what the tab shows is then only
                // the last thing the node said.
                if (RemoteRigActions.DescribeContact(state.Contact, binding: null, timeProvider.GetUtcNow()) is { } quiet)
                {
                    var quietX = pillX + pillW + pad;
                    RenderLayout(Layout.Builder.Text(quiet, BaseFontSize, GuiTheme.Palette.Warn, TextAlign.Near, TextAlign.Center).WithTooltip(quiet),
                        new RectF32(quietX, rect.Y, MathF.Max(0f, rect.X + rect.Width - pad - quietX), rect.Height));
                }

                // Current time is shown by the global status-bar clock (top-right on every
                // tab) -- no separate in-content clock here, to avoid a duplicate display.
                return;
            }

            // Running: phase pill + activity text + obs/frame/exposure progress, as ONE arranged row.
            // The strip background is already filled above; the pill's own colour is on its leaf. Was a
            // hand-placed FillRect pill + three absolutely-positioned DrawText columns.
            var pillColor = LiveSessionActions.PhaseColor(state.Phase);
            var label = LiveSessionActions.PhaseLabel(state.Phase);
            // A rig whose node has gone quiet says so in place of the activity (P5b part 6), which would otherwise go on
            // reading as live.
            var quietText = RemoteRigActions.DescribeContact(state.Contact, binding: null, timeProvider.GetUtcNow());
            var activityText = quietText ?? LiveSessionActions.PhaseStatusText(state, timeProvider);

            var obsIdx = state.CurrentObservationIndex;
            var obsCount = state.ActiveSession?.Observations.Count ?? 0;
            var obsDisplay = obsCount > 0 ? Math.Clamp(obsIdx + 1, 0, obsCount) : 0;
            var progressParts = $"Obs: {obsDisplay}/{obsCount}";
            if (state.ActiveObservation is { } topObs)
            {
                var subSec = topObs.SubExposure.TotalSeconds;
                var estimatedFrames = subSec > 0 ? (int)(topObs.Duration.TotalSeconds / (subSec + 10)) : 0;
                progressParts += $"  Frames: {state.TotalFramesWritten}/~{estimatedFrames}";
            }
            progressParts += $"  Exp: {LiveSessionActions.FormatDuration(state.TotalExposureTime)}";

            var activity = Layout.Builder.Text(activityText, BaseFontSize, quietText is null ? BodyText : GuiTheme.Palette.Warn,
                TextAlign.Near, TextAlign.Center);
            var runTree = Layout.Builder.HStack(
                    Layout.Builder.Text(label, BaseFontSize * 0.9f, GuiTheme.InkOn(pillColor), TextAlign.Center, TextAlign.Center)
                        .WFixed(140f).HStar().Bg(pillColor),
                    // A quiet rig's sentence may be longer than the strip has room for, so it is the hover too.
                    (quietText is null ? activity : activity.WithTooltip(quietText)).WStar(),
                    Layout.Builder.Text(progressParts, BaseFontSize, DimText, TextAlign.Far, TextAlign.Center).WStar())
                .WithGap(BasePadding).Pad(BasePadding);
            RenderLayout(runTree, rect);
        }

        // -----------------------------------------------------------------------
        // Timeline: phase bars + now needle + time axis
        // -----------------------------------------------------------------------

        /// <summary>The session timeline strip, <see cref="SessionTimelineRenderer"/>'s: a running session shows phase bars, the pre-session preview twilight bands.</summary>
        private void RenderTimeline(LiveSessionState state, RectF32 rect, float fontSize, ITimeProvider timeProvider)
        {
            var now = timeProvider.GetUtcNow();
            RenderLayout(SessionTimelineRenderer.Strip(state, now), rect,
                drawFill: (part, r) => SessionTimelineRenderer.PaintPart(Renderer, part, r, state, now, DpiScale, FontPath, fontSize));
        }

        private void RenderBottomStrip(LiveSessionState state, RectF32 rect)
        {
            // One arranged row over the header background with a 1px top hairline:
            // [mini guide graph (raster Fill) * | RMS stats | ABORT]. Was a hand-computed
            // guideW/rmsX/abortX split with a RenderButton.
            var rmsText = LiveSessionActions.FormatGuideRms(state.LastGuideStats);

            var children = new List<Layout.Node> { Layout.Builder.Fill(key: "bottomGuide").Stretch() };
            // While Abort asks, its question takes the readout's room: beside the readout it ran past a narrow window's edge.
            if (!(state.IsRunning && _abortAsk.IsAsking))
            {
                children.Add(Layout.Builder.Text(rmsText, BaseFontSize * 0.9f, BodyText, TextAlign.Near, TextAlign.Center).WFixed(220f).HStar());
            }
            if (state.IsRunning)
            {
                children.Add(Layout.Builder.ConfirmStrip(_abortAsk, GuiTheme.Theme,
                    open => Layout.Builder.Button("Abort", Layout.ButtonKind.Destructive,
                        () => { open(); state.NeedsRedraw = true; }, GuiTheme.Theme,
                        hit: new HitResult.ButtonHit("AbortSession")),
                    "Abort the session?", "Abort",
                    () => { PostSignal(new ConfirmAbortSessionSignal()); state.NeedsRedraw = true; },
                    Layout.Consequence.Destroys));
            }
            else if (_abortAsk.IsAsking)
            {
                // A run that ended with the question open must not leave it asking for the next one, whose first Enter
                // would abort it.
                _abortAsk.Cancel();
            }

            var root = Layout.Builder.VStack(
                    Layout.Builder.Box(0f, 1f, SeparatorColor).RowH(1f),
                    Layout.Builder.HStack([.. children]).WithGap(BasePadding).Stretch().Pad(2f))
                .Bg(HeaderBg);
            RenderLayout(root, rect,
                drawFill: (fill, r) => { if (fill.Key == "bottomGuide") RenderCompactGuideGraph(state, r); });
        }

        /// <summary>
        /// Session-driven user prompt overlay ("switch on the panel, then Continue"): a centred card with the
        /// title, message, and clickable [Continue] / [Cancel] buttons; Enter = Continue, Escape = Cancel (handled in
        /// <c>.Input</c>). Rendered whenever <see cref="LiveSessionState.PendingPrompt"/> is non-null, in any mode, so a
        /// future dark-frame cover-close prompt reuses it unchanged.
        /// </summary>
        private void RenderSessionPrompt(RectF32 contentRect, SessionPromptEventArgs prompt)
        {
            // A prompt that gates a PHYSICAL act ("switch the panel on", "cap the scope") gets an extra warning row
            // and loses its ordinary go-coloured Continue. Answering one asserts that somebody did something at the rig --
            // if nobody did, the session proceeds on a false premise, and for flats it only survives because the
            // exposure solver fails the metering. A dark-frame prompt would have no such backstop. So the UI must not
            // present Continue as the obvious default: it is a Destructive button (the warning's colour), not the go button's, since the
            // go colour reads as "the safe, expected choice", exactly the wrong signal for a claim the person clicking may not be
            // in a position to make. The caution line above the buttons carries the difference as well as the hue.
            var warning = PhysicalPresenceWarning(prompt);

            // [Cancel] left, [Continue] right (primary in the muscle-memory spot).
            RenderQuestionCard(contentRect, "SessionPromptBackdrop", prompt.Title, prompt.Message,
                warning is null ? null : QuestionCard.Note(warning, StatusSlewing),
                QuestionButton(prompt.CancelLabel, Layout.ButtonKind.Standard, "SessionPromptCancel",
                    () => PostSignal(new RespondSessionPromptSignal(false))),
                QuestionButton(prompt.ContinueLabel, warning is null ? Layout.ButtonKind.Accent : Layout.ButtonKind.Destructive, "SessionPromptContinue",
                    () => PostSignal(new RespondSessionPromptSignal(true))));
        }

        /// <summary>
        /// The quit's question (decision 1 of docs/plans/hardware-in-the-server.md, #936): a centred card with the question
        /// and its two choices, the default on the right in the muscle-memory spot. Enter takes the default, its letter the
        /// other and Escape stays (handled in <c>.Input</c>). Stopping the rig is amber, since it ends a night.
        /// </summary>
        private void RenderQuitDialog(RectF32 contentRect, QuitDialog dialog)
        {
            var otherKind = dialog.Other is QuitAction.StopTheRig ? Layout.ButtonKind.Destructive : Layout.ButtonKind.Standard;
            RenderQuestionCard(contentRect, "QuitBackdrop", dialog.Title, dialog.Message, QuestionCard.Keys(dialog.KeyHint),
                QuestionButton(QuitDialog.LabelOf(dialog.Other), otherKind, "QuitOther",
                    () => PostSignal(new AnswerQuitSignal(dialog.Other))),
                QuestionButton(QuitDialog.LabelOf(dialog.Default), Layout.ButtonKind.Accent, "QuitDefault",
                    () => PostSignal(new AnswerQuitSignal(dialog.Default))));
        }

        /// <summary>
        /// A request for control of this computer's rig (P6b, <see cref="ControlRequestQuestion"/>): a centred card over
        /// everything but the quit's question. The asking window's code is typed where Allow would stand, with Decline beside
        /// it; a code that was right shows the second one, large, until it is closed (#2981).
        /// </summary>
        private void RenderControlRequest(RectF32 contentRect, LiveSessionState state, PendingControlRequestDto request)
        {
            var reply = state.ControlReply;
            if (reply is { SecondCode: { } second } && reply.RequestId == request.Id)
            {
                RenderLayout(QuestionCard.Build("ControlRequestBackdrop", StatusSlewing, ControlRequestQuestion.Title,
                    ControlRequestQuestion.SecondCodeMessage, SecondCode(second),
                    QuestionButton("Close", Layout.ButtonKind.Standard, "ControlRequestClose",
                        () => PostSignal(new CloseSecondCodeSignal()))), contentRect);
                return;
            }

            var field = state.ControlCode;
            field.Send = code => PostSignal(new TypeControlCodeSignal(request.Id, code));
            field.Cancel = () => PostSignal(new DismissControlRequestSignal());
            var keys = QuestionCard.Keys(ControlRequestQuestion.KeyHint);
            var note = ControlRequestQuestion.TriesLeft(reply) is { } tries
                ? Layout.Builder.VStack(QuestionCard.Note(tries, GuiTheme.Palette.BodyText), keys).WithGap(GuiTheme.Metrics.Padding).WStar()
                : keys;
            RenderQuestionCard(contentRect, "ControlRequestBackdrop", ControlRequestQuestion.Title,
                ControlRequestQuestion.Message(request), note,
                QuestionButton("Later", Layout.ButtonKind.Standard, "ControlRequestLater",
                    () => PostSignal(new DismissControlRequestSignal())),
                Layout.Builder.HStack(
                        Layout.Builder.TextInput(field.Input, GuiTheme.Metrics.BaseFontSize * 1.2f).WStar().HStar(),
                        QuestionButton("Decline", Layout.ButtonKind.Standard, "ControlRequestDecline",
                            () => PostSignal(new DeclineControlRequestSignal(request.Id))).WStar())
                    .WithGap(GuiTheme.Metrics.Padding).WStar());
        }

        private static Layout.Node SecondCode(string code) => Layout.Builder.VStack(
                Layout.Builder.Text(code, GuiTheme.Metrics.BaseFontSize * 3f, GuiTheme.Palette.BodyText, TextAlign.Center).WStar(),
                QuestionCard.Note(ControlRequestQuestion.SecondCodeStays, GuiTheme.Palette.BodyText),
                QuestionCard.Keys(ControlRequestQuestion.SecondCodeKeyHint))
            .WithGap(GuiTheme.Metrics.Padding).WStar();

        // The request whose field has, or had, the keyboard, and what had it before.
        private string? _codeFocusedFor;
        private TextInputState? _focusBeforeCode;

        /// <summary>
        /// Gives the code's field the keyboard as its question opens, and gives it back where it was once the card has no
        /// field any more. The quit's question stands above, and its keys are not the field's while it does.
        /// </summary>
        private void FocusTheCode(LiveSessionState state)
        {
            var input = state.ControlCode.Input;
            var asks = state.ControlRequest is { } request
                && !(state.ControlReply is { SecondCode: not null } reply && reply.RequestId == request.Id)
                ? request.Id
                : null;
            if (asks is null)
            {
                if (_codeFocusedFor is not null)
                {
                    Ui.Focus.BlurIfFocused(input);
                    if (Ui.Focus.Current is null && _focusBeforeCode is { } before)
                    {
                        Ui.Focus.Focus(before);
                    }
                    (_codeFocusedFor, _focusBeforeCode) = (null, null);
                }
                return;
            }
            if (state.QuitDialog is not null)
            {
                Ui.Focus.BlurIfFocused(input);
                return;
            }
            if (!string.Equals(_codeFocusedFor, asks, StringComparison.Ordinal))
            {
                _codeFocusedFor = asks;
                _focusBeforeCode = ReferenceEquals(Ui.Focus.Current, input) ? null : Ui.Focus.Current;
                Ui.Focus.Focus(input);
            }
            else if (Ui.Focus.Current is null)
            {
                Ui.Focus.Focus(input);
            }
        }

        /// <summary>One question over everything (a session's prompt, a request for control, the quit's), on a <see cref="QuestionCard"/> with its two answers.</summary>
        private void RenderQuestionCard(RectF32 contentRect, string backdropHit, string title, string message,
            Layout.Node? note, Layout.Node left, Layout.Node right)
            => RenderLayout(QuestionCard.Build(backdropHit, StatusSlewing, title, message, note, QuestionCard.Answers(left, right)), contentRect);

        /// <summary>One answer on a question's card: as wide as <see cref="QuestionCard.Answers"/> gives it, lit on hover, and a press that answers.</summary>
        private static Layout.Node QuestionButton(string label, Layout.ButtonKind kind, string hit, Action answer)
            => Layout.Builder.Button(label, kind, answer, GuiTheme.Theme, hit: new HitResult.ButtonHit(hit), fill: true);

        /// <summary>
        /// The caution line for a prompt that gates a physical act, or null when none is needed.
        /// <para>
        /// Shown for the local context too, not only remote: "physical presence" means somebody has to be
        /// at the telescope, and the person at the keyboard may be indoors two rooms away. Watching a rig
        /// only makes it more certain, which is why the remote wording names the rig.
        /// </para>
        /// </summary>
        internal string? PhysicalPresenceWarning(SessionPromptEventArgs prompt) =>
            !prompt.RequiresPhysicalPresence
                ? null
                : RemoteRigName is { Length: > 0 } rig
                    ? $"⚠ Someone has to be at {rig} for this. Continuing asserts it was done; the session cannot check."
                    : "⚠ Someone has to be at the telescope for this. Continuing asserts it was done; the session cannot check.";

        // -----------------------------------------------------------------------
        // Polar alignment: precondition gating + side panel
        // -----------------------------------------------------------------------
    }
}

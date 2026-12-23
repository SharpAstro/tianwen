using System;
using System.Collections.Immutable;
using DIR.Lib;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// The Enhance popover: what the sparkles button opens, one panel for the viewer's enhancement (#1345, P36 of
    /// <c>docs/plans/viewer-prerelease-fixes.md</c>).
    /// </summary>
    /// <remarks>
    /// <para><b>Two halves, one rule.</b> <see cref="ViewerState.EnhancesAsPlanet"/> says which shows: the deep-sky AI
    /// program for a frame, the planetary sharpening for a SER, the live stack or a planetary master. The deep-sky models
    /// do not serve a planetary frame, so neither half shares the popover with the other. The planetary half holds
    /// the planet and telescope and the wavelet sharpening (<see cref="AddPlanetaryRows"/>), which the info strip held until P36.</para>
    /// <para><b>The panel runs nothing.</b> Run, Cancel and Off all press the Enhance button with no mouse button, which is
    /// what <c>E</c> does, so the one toggle (run, cancel, revert) is the controller's, through the host's press policy.
    /// The backend is the one thing the panel writes (<see cref="ViewerState.PreferredEnhanceBackend"/>), and only among the
    /// backends the controller found to serve (<see cref="ViewerState.EnhanceChoices"/>), which is the only way to choose
    /// one now that the right-click cycle is gone.</para>
    /// </remarks>
    partial class ImageRendererBase<TSurface>
    {
        /// <summary>
        /// The run button's one width, design units, at rest, busy and done alike (a busy button keeps its place): room for the
        /// spinner and the widest of "Enhancing…", "Cancelling…" and the done tick with "Enhanced" at the viewer's 18-unit font.
        /// </summary>
        /// <remarks>
        /// Hand-fitted, because <see cref="Layout.Builder.BusyButton"/> takes one width and does not measure its labels; it goes
        /// once the button sizes itself from the widest of them (SharpAstro/DIR.Lib#352).
        /// </remarks>
        private const float EnhanceRunWidth = 168f;

        /// <summary>
        /// The popover's widest, in design units (#1878): about its choice rows' own width. A sentence in it (the derivation's note)
        /// WRAPS at this width, and the dials take it, rather than the unwrapped sentence setting the popover's width.
        /// </summary>
        internal const float EnhancePopoverMaxWidth = 440f;

        private const string EnhanceCheckingText = "Checking what serves this frame...";

        /// <summary>Presses the Enhance button as <c>E</c> does: through the host's policy, to the controller's toggle.</summary>
        private void PressEnhanceToggle(ViewerState state)
        {
            PressToolbarButton(state, ToolbarAction.Enhance, MouseButton.None);
            state.NeedsRedraw = true;
        }

        private Layout.Node BuildEnhanceTree(ViewerState state)
        {
            _enhanceRunNode = null;
            _enhanceMovingNodes.Clear();
            var rows = ImmutableArray.CreateBuilder<Layout.Node>();
            var small = BaseFontSize * 0.85f;

            if (state.EnhancesAsPlanet)
            {
                AddPlanetaryRows(rows, state);
            }
            else
            {
                AddDeepSkyRows(rows, state, small);
            }

            // Outer: a one-unit border ring around the padded body; the body swallows a press anywhere on it.
            return Layout.Builder.VStack(
                    Layout.Builder.VStack(rows.ToImmutable().AsSpan())
                        .Pad(BasePanelPadding)
                        .Bg(ViewerTheme.InfoPanelBg)
                        .Clickable(new HitResult.ButtonHit("EnhancePanelBackground"), _ => { })
                        .WStar())
                .Pad(1f)
                .Bg(ViewerTheme.Palette.SeparatorStrong)
                .WStar();
        }

        /// <summary>
        /// The planetary half: the planet and telescope (what the derived sharpening is made for) and the wavelet dials, as the info strip
        /// held them. The dials carry the gains into the tree by reference, so they are seeded before it is built. The telescope applies
        /// to a SER, the live stack and a planetary master; the dials re-sharpen a master, not a raw frame.
        /// </summary>
        private void AddPlanetaryRows(ImmutableArray<Layout.Node>.Builder rows, ViewerState state)
        {
            if (state.ShowStacked || state.SequencePath is not null || state.IsPlanetaryMaster)
            {
                rows.Add(Section([SectionHeading("Planet and telescope"),
                    BuildTelescopeTree(state, _source?.SensorType is SensorType.Monochrome)]));
            }

            if (state.ShowStacked || state.ShowAuto || state.IsPlanetaryMaster)
            {
                SeedWaveletDials(state);
                rows.Add(Section([SectionHeading("Wavelet Sharpen"), BuildWaveletTree(state)]));
            }
        }

        private void AddDeepSkyRows(ImmutableArray<Layout.Node>.Builder rows, ViewerState state, float small)
        {
            var choices = state.EnhanceChoices;
            if (choices.IsDefaultOrEmpty)
            {
                rows.Add(Layout.Builder.Text(EnhanceCheckingText, small, ViewerTheme.Palette.DimText).WStar());
            }
            else
            {
                // Only the backends that serve: one way to choose.
                var options = new Layout.ButtonGroupOption<EnhanceBackend>[choices.Length];
                for (var i = 0; i < choices.Length; i++)
                {
                    options[i] = new(choices[i].Backend, choices[i].Label) { Hit = new HitResult.ButtonHit($"EnhanceBackend{choices[i].Backend}") };
                }
                rows.Add(PopoverChoice<EnhanceBackend>(options, state.PreferredEnhanceBackend,
                    chosen =>
                    {
                        state.PreferredEnhanceBackend = chosen;
                        state.NeedsRedraw = true;
                    },
                    "enhance-backend"));

                // The program as the canonical one would run it from what serves, one step to a row. A run going or done lists its
                // own steps (the same rows, EnhanceChoices.Rows), so a backend chosen meanwhile does not relabel what is running.
                var selected = choices[0];
                foreach (var choice in choices)
                {
                    if (choice.Backend == state.PreferredEnhanceBackend)
                    {
                        selected = choice;
                    }
                }
                var running = state.IsEnhancing;
                var steps = (running || state.IsEnhanced) && !state.EnhanceRunSteps.IsDefaultOrEmpty ? state.EnhanceRunSteps : selected.Steps;
                var list = Layout.Builder.StepList(EnhanceStepItems(steps, running, state.IsEnhanced, state.EnhanceStepsDone, state.IsCancellingEnhance),
                    ViewerTheme.Theme, small);
                if (running)
                {
                    // The running step's spinner turns inside the list, so a frame drawn for it repaints the list.
                    _enhanceMovingNodes.Add(list);
                }
                rows.Add(list);
            }

            rows.Add(BuildEnhanceRunRow(state));
        }

        /// <summary>
        /// Where each step of the program is, for DIR.Lib's step list: no mark at rest (the program a run would make, its marks' room
        /// kept); in a run, a tick on each step finished, the spinner on the one running (dimmed while the run is being cancelled) and
        /// the empty ring on each still to come; a tick on every step while the frame on show is the enhanced one.
        /// </summary>
        internal static Layout.StepListItem[] EnhanceStepItems(ImmutableArray<string> steps, bool running, bool enhanced, int done, bool cancelling)
        {
            var items = new Layout.StepListItem[steps.Length];
            for (var i = 0; i < steps.Length; i++)
            {
                var phase = running
                    ? i < done ? Layout.StepPhase.Done
                        : i == done ? (cancelling ? Layout.StepPhase.Stopping : Layout.StepPhase.Running)
                        : Layout.StepPhase.Pending
                    : enhanced ? Layout.StepPhase.Done
                    : Layout.StepPhase.None;
                items[i] = new Layout.StepListItem(steps[i], phase);
            }
            return items;
        }

        /// <summary>
        /// The run row, DSN-1's busy button (<see cref="Layout.Builder.BusyButton"/>) with Off before it. One toggle under all of it, the
        /// press E makes: Run starts the program; running, the button keeps its place and shows the spinner and "Enhancing…" with the
        /// progress to its left, and a Stop segment out of its left edge cancels (the pipeline kills the vendor's process, so the run
        /// can be stopped); Cancelling… until the run lets go. While the frame on show IS the enhanced one the button holds its done
        /// look, "Enhanced" with the tick, and takes no press, since a second run would stack a pass on the first one's output; Off
        /// reverts it. A failure is said where it always was, in the status line.
        /// </summary>
        /// <remarks>
        /// Done is held for as long as the enhancement is in force, not the three seconds DSN-1 gives a finished task: here the
        /// result stays on screen, and the button resting as Run would offer the press that turns it off under the name of the one
        /// that turns it on.
        /// </remarks>
        private Layout.Node BuildEnhanceRunRow(ViewerState state)
        {
            var theme = ViewerTheme.Theme;
            var running = state.IsEnhancing;
            var busy = running
                ? (state.IsCancellingEnhance ? Layout.BusyState.Stopping : Layout.BusyState.Busy)
                : state.IsEnhanced ? Layout.BusyState.Done() : Layout.BusyState.Rest;
            var runHit = new HitResult.ButtonHit("EnhanceRun");

            // Rest with nothing it could run: a disabled button of the same name, which takes the press and says why. It is as wide
            // as its label, not EnhanceRunWidth: a busy button has no disabled rest of its own and Builder.Button takes no width
            // (SharpAstro/DIR.Lib#352). Right-aligned like the busy button, so its right edge is where Run's is.
            var run = busy.Phase == Layout.BusyPhase.Rest && !IsToolbarButtonEnabled(ToolbarAction.Enhance, _document)
                ? Layout.Builder.HStack(Layout.Builder.Spacer().WStar(),
                        Layout.Builder.Button("Run", Layout.ButtonKind.Standard, static () => { }, theme,
                            disabledReason: "Nothing on show that this enhance can run on", hit: runHit))
                    .CrossCenter().WStar()
                : Layout.Builder.BusyButton("Run", "Enhancing…", busy, estimate: null,
                    onStop: () => PressEnhanceToggle(state), onStart: () => PressEnhanceToggle(state), theme,
                    stoppingLabel: "Cancelling…", doneLabel: "Enhanced", stopTooltip: "Cancel the enhance (E)",
                    width: EnhanceRunWidth, hit: runHit, stopHit: new HitResult.ButtonHit("EnhanceCancel"));

            var off = Layout.Builder.Button("Off", Layout.ButtonKind.Standard, () => PressEnhanceToggle(state), theme,
                disabledReason: state.IsEnhanced && !running ? null
                    : running ? "Wait for the run to finish, or cancel it"
                    : "Nothing to turn off: the frame is not enhanced",
                tooltip: "Back to the frame before the enhance (E)",
                hit: new HitResult.ButtonHit("EnhanceOff"));

            // The progress where DSN-1 puts an estimate, to the left of the control, but a text of the row's own: the busy button's
            // estimate is a star leaf, which the popover's width does not make room for, so it was cut to "5…". Its room is kept at
            // rest too ("100%"), so the row is one width whether or not a run is going.
            var progress = Layout.Builder.Text(running && !state.IsCancellingEnhance ? UiFormat.Percent0(state.EnhanceProgressPct / 100f) : string.Empty,
                    theme.Metrics.BaseFontSize, ViewerTheme.Palette.DimText, TextAlign.Far, TextAlign.Center, widthSample: "100%")
                .HFixed(theme.Metrics.ButtonHeight);

            _enhanceRunNode = run = run.WAuto();
            _enhanceMovingNodes.Add(run);
            return Layout.Builder.HStack(off, Layout.Builder.Spacer().WStar(), progress, run).WithGap(WbGap).CrossCenter().WStar();
        }

        /// <summary>The run control this frame built, matched by reference to its arranged rect after the popover is arranged.</summary>
        private Layout.Node? _enhanceRunNode;

        /// <summary>
        /// What this frame built that can move: the run control (its spinner, while busy) and, while a run goes, the step list, which
        /// holds the running step's spinner. Matched by reference to their arranged rects after the popover is arranged.
        /// </summary>
        private readonly System.Collections.Generic.List<Layout.Node> _enhanceMovingNodes = new(2);

        /// <summary>Where the run control was painted this frame, device pixels; null while the popover is shut or holds no run row.</summary>
        private RectF32? _enhanceRunRect;

        /// <summary>Where <see cref="_enhanceMovingNodes"/> were painted this frame, device pixels; empty while the popover is shut.</summary>
        private readonly System.Collections.Generic.List<RectF32> _enhanceMotionRects = new(2);

        /// <summary>Test seam: the run control's painted rect this frame, read off the arranged popover.</summary>
        internal RectF32? EnhanceRunRectForTest => _enhanceRunRect;

        /// <summary>
        /// The damage of a frame drawn only because something painted moves (<see cref="WindowUiSettings.IsMoving"/>), which a host
        /// declares instead of a full frame. What the viewer paints that goes on moving is in the Enhance popover: its busy button's
        /// spinner and the running step's, so a motion frame repaints the run control's rect and the step list's (the step list is one
        /// node from DIR.Lib, so its whole rect, a few rows); with neither painted the whole surface repaints, as every
        /// undescribed frame does. That is so while a switch's knob slides, in a popover that stands without the Enhance one: a handful of
        /// frames after a press that has changed the picture anyway. A host calls it only for a frame nothing else asked for: another
        /// reason's change lies outside the rects.
        /// </summary>
        internal void RequestMotionDamage()
        {
            if (_enhanceMotionRects.Count == 0)
            {
                RequestFullFrameDamage();
                return;
            }

            foreach (var rect in _enhanceMotionRects)
            {
                // Once per drawn frame: while the window is minimised the loop still asks, every 50 ms, but draws nothing, so the
                // same rects would otherwise pile up until the restore.
                if (!_damage.Contains(rect))
                {
                    RequestDamage(rect);
                }
            }
        }

        private void RenderEnhancePanel(ViewerState state)
        {
            _enhanceRunRect = null;
            _enhanceMotionRects.Clear();
            // The engine paints nothing for a closed popover; this is the measure the frame does not pay for.
            if (!state.EnhancePopover.IsOpen)
            {
                return;
            }

            // Nothing to hang it from: the button is not on this bar. It closes rather than floating at a guess.
            if (!TryGetPaintedToolbarRect(ToolbarAction.Enhance, out var anchor))
            {
                state.EnhancePopover.Close();
                return;
            }

            var ctx = MeasureContext();
            // Both halves have ONE width. The planetary half's, with or without the derivation's note (#1878): a capped node's rows are
            // measured at the cap (DIR.Lib 11.57), so a wrapping sentence would otherwise widen the popover from its dials' width to the
            // cap. The deep-sky half's, whatever its program's steps and whether a run is going: its run button grows a Stop segment
            // out of its left edge as a run starts, and a popover sized by its rows would widen with it and slide the button out from
            // under the pointer that pressed it.
            var content = BuildEnhanceTree(state).WFixed(EnhancePopoverMaxWidth);
            var tree = Layout.Builder.Popover(anchor, content, state.EnhancePopover);
            _enhanceArranged = ArrangeLayout(tree, new RectF32(0f, 0f, Width, Height), ctx);
            foreach (var arranged in _enhanceArranged)
            {
                // By reference: a node is a record, so two equal declarations would otherwise match each other's rects.
                foreach (var moving in _enhanceMovingNodes)
                {
                    if (ReferenceEquals(arranged.Node, moving))
                    {
                        var rect = new RectF32(arranged.Bounds.X, arranged.Bounds.Y, arranged.Bounds.Width, arranged.Bounds.Height);
                        _enhanceMotionRects.Add(rect);
                        if (ReferenceEquals(moving, _enhanceRunNode))
                        {
                            _enhanceRunRect = rect;
                        }
                    }
                }
            }
            PaintLayout(_enhanceArranged, ctx);
        }

        private System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> _enhanceArranged = [];

        /// <summary>The Enhance popover's last arranged tree, what the painted panel says.</summary>
        internal System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> EnhanceLayoutForTest => _enhanceArranged;
    }
}

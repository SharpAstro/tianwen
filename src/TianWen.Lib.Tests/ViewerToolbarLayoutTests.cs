using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using SharpAstro.Png;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// Offline tests for the viewer toolbar's geometry over the CPU <see cref="RgbaImageRenderer"/>.
    /// </summary>
    /// <remarks>
    /// <para>Two things here are only checkable from the arranged rects, never from a screenshot: that the
    /// help button is <b>pinned</b> to the right edge rather than merely near it, and that it <b>stays</b>
    /// there when a neighbour relabels. A rendered bar looks correct in both the fixed and the drifting
    /// case, for whichever frame you happened to capture.</para>
    /// <para>The other half is that hit-testing now answers from the painted rects, so a hit test and a
    /// paint can no longer disagree. That is asserted directly: the centre of the rect each button was
    /// painted at must resolve back to that button.</para>
    /// </remarks>
    [Collection("UI")]
    public class ViewerToolbarLayoutTests
    {
        // Wide enough to seat the whole run on ONE row, so the pinning tests below exercise the plain
        // bar. It has to be stated: at 1400 the full set already needs two rows, which is exactly the
        // case that used to lose its tail silently.
        private const uint SurfaceW = 2400;
        private const uint SurfaceH = 700;

        // An ordinary desktop window, and narrower than the run -- the wrap case in normal use rather
        // than at a contrived size.
        //
        // It has to be re-lowered whenever the bar gets more compact, and it silently stopped wrapping
        // once the toolbar swapped four text labels for marks (Channel, Grid, Objects and the Stars
        // count), which is about 130 design units of text gone. That showed up as FOUR wrap tests failing
        // on their own guard assertions, which does not name the cause, so
        // TheOrdinaryWindowIsStillNarrowerThanTheRun now pins the premise itself and reports both numbers.
        private const uint OrdinaryWindowW = 1150;

        // The toolbar spans the full content width and the layout insets it by PanelPadding (6 design
        // units) at DpiScale 1. Restated rather than read off the widget: a test that sources the constant
        // it is checking cannot notice the constant changing.
        private const float ExpectedRightInset = 6f;

        private sealed class ToolbarViewer : ImageRendererBase<RgbaImage>
        {
            public ToolbarViewer(RgbaImageRenderer renderer) : base(renderer)
            {
                Width = renderer.Width;
                Height = renderer.Height;
                FontPath = AppFace.Text;
            }

            protected override void RenderImageQuad(IPreviewSource? source, ViewerState state,
                in DisplayRendition rendition, WCS? wcs,
                float left, float top, float right, float bottom, uint projW, uint projH,
                RenditionSlot slot, bool sampleBeforeChannels) { }

            protected override void RenderHistogramQuad(StretchUniforms stretch, HistogramDisplay histogram,
                ViewerState state, float left, float top, float right, float bottom, uint projW, uint projH) { }

            protected override void DrawEllipseOverlay(float cx, float cy, float semiMajor, float semiMinor,
                float rotationRad, RGBAColor32 color, float thickness) { }

            protected override void DrawCrossOverlay(float cx, float cy, float armLength, RGBAColor32 color) { }

            protected override void DrawLineOverlay(float x0, float y0, float x1, float y1,
                RGBAColor32 color, float thickness) { }

            protected override void OnResize(uint width, uint height) { }

            public override void UploadImageTexture(ReadOnlySpan<float> data, int channel,
                int width, int height) { }

            public override void UploadHistogramData(IPreviewSource source) { }

            protected override HistogramDisplay? GetHistogramDisplay() => null;
        }

        private static ViewerState NewState() => new ViewerState
        {
            ShowFileList = false,
            ShowInfoPanel = false,
            ShowHistogram = false,
            StretchMode = StretchMode.None,
        };

        private static ToolbarViewer NewViewer(RgbaImageRenderer renderer)
        {
            var viewer = new ToolbarViewer(renderer);
            // Gives the widget an image without a source, so the buttons gated on one are enabled.
            viewer.UploadChannelTexture(ReadOnlySpan<float>.Empty, 0, 400, 300);
            // The WIDEST button set, which is the only one worth wrapping tests around -- and the one
            // tianwen-fits actually ships (Program.cs sets this), less the sky, which needs a map this
            // surface does not have. Left at the default offer, these tests measured a bar with no Enhance
            // button, i.e. a configuration no shipped app draws, so the wrap assertions were made against a
            // narrower bar than any user sees.
            viewer.Offer = ToolbarOffer.FileViewer.With(ToolbarAction.Enhance);
            return viewer;
        }

        // Placed rect for any button, enabled or not. TryGetPaintedToolbarRect only answers for
        // REGISTERED buttons, and a button can legitimately be laid out while disabled (Boost needs a
        // document); the layout question is about placement, not about whether it can be clicked.
        private static RectF32 PlacedRect(ToolbarViewer viewer, ToolbarAction action)
            => viewer.PaintedToolbarButtons.Single(b => b.Action == action).Rect;

        // The invariant is that no button overlaps another, NOT that every button is left of the help
        // button -- once the run can wrap, a second-row button legitimately extends past its x. Stating
        // it as an intersection is also the stronger form: it was only ever "left of" because a
        // single-row bar made the two equivalent.
        private static bool Overlaps(in RectF32 a, in RectF32 b)
            => a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom;

        /// <summary>
        /// Changing the zoom must not move any button. The Zoom button relabels as it goes -- "Fit", a
        /// ratio, a percentage -- and the run is packed left to right, so a label that changes width
        /// drags every button after it sideways.
        /// </summary>
        /// <remarks>
        /// This is what "the top bar is flickering" was, and it is only visible from the arranged rects:
        /// any single frame looks perfectly correct. Measured from two inspector snapshots one zoom
        /// apart on a real window before the fix -- the Zoom button went 107.1 -> 133.5 px and AutoCrop,
        /// Overlays, Stars and Enhance each moved by exactly that 26.4 px. A wheel zoom walks the label
        /// continuously, so the whole tail of the bar jitters for as long as the wheel turns.
        /// </remarks>
        /// <remarks>
        /// <b>Only the multi-digit cases have teeth</b>, which the sabotage run is what says: with the
        /// reservation removed, "Fit", "51%" and "1:4" all measure the same and only "800%" and "1:16"
        /// move the run. They are kept anyway -- they cost nothing and they are the labels a user
        /// actually walks through -- but a suite of three-character zooms would have passed over the
        /// defect it was written for.
        /// </remarks>
        [Theory]
        [InlineData(1.0f)]      // "1:1", a ratio
        [InlineData(0.5136f)]   // "51%", the wheel's own answer -- no ratio, so the percentage branch
        [InlineData(0.25f)]     // "1:4"
        [InlineData(0.0625f)]   // "1:16", the widest ratio
        [InlineData(8.0f)]      // "800%", and the one that failed without the fix
        public void ChangingTheZoomMovesNoButton(float zoom)
        {
            using var renderer = new RgbaImageRenderer(SurfaceW, SurfaceH);
            var viewer = NewViewer(renderer);

            var state = NewState();
            viewer.Render(null, state);
            var atFit = viewer.PaintedToolbarButtons.ToDictionary(b => b.Action, b => b.Rect);

            state.ZoomToFit = false;
            state.Zoom = zoom;
            viewer.Render(null, state);

            foreach (var (action, rect) in viewer.PaintedToolbarButtons.ToArray())
            {
                atFit.ShouldContainKey(action);
                var before = atFit[action];
                rect.X.ShouldBe(before.X, 0.01, $"{action} moved when the zoom changed");
                rect.Width.ShouldBe(before.Width, 0.01, $"{action} resized when the zoom changed");
            }
        }

        /// <summary>
        /// The Zoom button itself reserves the same width at every zoom, which is what holds the rest
        /// of the run still. Stated separately because it is the mechanism: the test above would also
        /// pass if the button were pinned some other way, and this one fails for the right reason.
        /// </summary>
        [Fact]
        public void TheZoomButtonReservesOneWidthForEveryLabelItCanShow()
        {
            using var renderer = new RgbaImageRenderer(SurfaceW, SurfaceH);
            var viewer = NewViewer(renderer);
            var state = NewState();

            viewer.Render(null, state);
            var fitWidth = PlacedRect(viewer, ToolbarAction.Zoom).Width;

            foreach (var zoom in new[] { 1f, 0.5136f, 0.25f, 0.125f, 2f, 8f })
            {
                state.ZoomToFit = false;
                state.Zoom = zoom;
                viewer.Render(null, state);
                PlacedRect(viewer, ToolbarAction.Zoom).Width
                    .ShouldBe(fitWidth, 0.01, $"the button changed width at zoom {zoom}");
            }
        }

        [Fact]
        public void TheHelpButtonIsPinnedToTheRightEdge()
        {
            using var renderer = new RgbaImageRenderer(SurfaceW, SurfaceH);
            var viewer = NewViewer(renderer);

            viewer.Render(null, NewState());

            viewer.TryGetPaintedToolbarRect(ToolbarAction.Shortcuts, out var help).ShouldBeTrue();
            help.Right.ShouldBe(SurfaceW - ExpectedRightInset, 0.5);
        }

        [Fact]
        public void NoOtherButtonOverlapsTheHelpButton()
        {
            using var renderer = new RgbaImageRenderer(SurfaceW, SurfaceH);
            var viewer = NewViewer(renderer);

            viewer.Render(null, NewState());

            viewer.TryGetPaintedToolbarRect(ToolbarAction.Shortcuts, out var help).ShouldBeTrue();
            var others = viewer.PaintedToolbarButtons
                .Where(b => b.Action is not ToolbarAction.Shortcuts)
                .ToArray();

            others.ShouldNotBeEmpty();
            foreach (var (action, rect) in others)
            {
                // An overlapped button is worse than an absent one: it is still registered, so it takes
                // the click aimed at whatever is drawn over it.
                Overlaps(rect, help).ShouldBeFalse($"{action} runs into the help button");
            }
        }

        /// <summary>
        /// A toolbar dropdown applies the DPI scale ONCE: twice the scale gives twice the row height, and
        /// the rows are at least as wide as the anchor the button opened the menu on, and grow with the scale once.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The menu is a declared <c>Layout.Builder.Dropdown</c>, and everything the toolbar hands it is
        /// already in device pixels: the font size (<c>BaseToolbarFontSize * DpiScale</c>), the anchor
        /// (the button's painted rect) and the width <c>OpenDropdown</c> measured with that font. The
        /// default measure context reads a tree as DESIGN units and scales it, so the scale was applied a
        /// second time. At 1.5x that gave 72.9 px rows against a 48 px button and 40.5 px text against 27,
        /// which is the "help menu DPI seems off" report, and a menu 1.5 times too wide pushed against
        /// the right edge.
        /// </para>
        /// <para>
        /// Every viewer test ran at DpiScale 1, where applying the scale twice changes nothing, so two
        /// scales are the whole test. StretchParams is the menu from that report; it goes through the
        /// same <c>OpenDropdown</c> as the help menu and every other toolbar menu.
        /// </para>
        /// </remarks>
        [Fact]
        public async Task AToolbarDropdownAppliesTheDpiScaleOnce()
        {
            var ct = TestContext.Current.CancellationToken;

            using var oneX = new RgbaImageRenderer(SurfaceW, SurfaceH);
            var (rowAtOne, widthAtOne) = await OpenStretchParamsMenuAsync(oneX, 1f, ct);

            using var twoX = new RgbaImageRenderer(SurfaceW, SurfaceH);
            var (rowAtTwo, widthAtTwo) = await OpenStretchParamsMenuAsync(twoX, 2f, ct);

            rowAtTwo.Height.ShouldBe(rowAtOne.Height * 2f, 0.5f,
                "a row is sized from the font alone, so twice the scale is exactly twice the height");
            // DIR.Lib (11.130) sizes the list from its widest entry as the engine measures it, with the anchor's width
            // only a floor, so a row may be wider than OpenDropdown's hand-measured width but never narrower.
            rowAtOne.Width.ShouldBeGreaterThanOrEqualTo(widthAtOne - 0.5f, "the anchor width is the floor of the menu");
            rowAtTwo.Width.ShouldBeGreaterThanOrEqualTo(widthAtTwo - 0.5f,
                "and that width is already device pixels, so it must not be scaled a second time");
            rowAtTwo.Width.ShouldBe(rowAtOne.Width * 2f, rowAtOne.Width * 0.1f,
                "the engine-measured menu grows with the scale once (a second scaling would be about 4x), give or take its fixed text slack");
        }

        private static async Task<(RectF32 Row, float MenuWidth)> OpenStretchParamsMenuAsync(
            RgbaImageRenderer renderer, float dpiScale, CancellationToken ct)
        {
            var document = await ViewerInfoPanelCollapseTests.NewColourDocumentAsync(ct);
            var viewer = NewViewer(renderer);
            viewer.DpiScale = dpiScale;
            viewer.UploadChannelTexture(ReadOnlySpan<float>.Empty, 0,
                document.UnstretchedImage.Width, document.UnstretchedImage.Height);
            var state = NewState();

            viewer.Render(document, state);
            viewer.OpenToolbarDropdown(state, ToolbarAction.StretchParams)
                .ShouldBeTrue("the stretch-parameters button is on the bar once a document is open");
            viewer.Render(document, state);

            return (DropdownRows.First(viewer), state.ToolbarDropdown.AnchorWidth);
        }

        /// <summary>
        /// A ROUTED press on a toolbar button runs that button's action.
        /// </summary>
        /// <remarks>
        /// <para>
        /// This was a shipped bug, and the shape of it is the region model's sharpest edge:
        /// <c>InputRouter</c> consumes a press for ANY region under the pointer, whether or not a handler
        /// ran ("the press is consumed either way, the topmost region under the pointer being the one
        /// that owns it"). The toolbar registered a <c>ButtonHit</c> and no handler, so under a router
        /// every button hit-tested, showed its hover and its tooltip, and did NOTHING -- and the GUI
        /// routes, with the planetary tab showing this bar.
        /// </para>
        /// <para>
        /// Asserted through <see cref="ImageRendererBase{TSurface}.ToolbarPressPolicy"/> rather than
        /// through any one action's side effect, because what is being pinned is that the press REACHES
        /// the button's own handler at all. Which action it then performs is each host's policy, and
        /// the two hosts differ on purpose.
        /// </para>
        /// </remarks>
        [Fact]
        public void ARoutedPressOnAToolbarButtonRunsThatButtonsAction()
        {
            using var renderer = new RgbaImageRenderer(SurfaceW, SurfaceH);
            var viewer = NewViewer(renderer);
            var state = NewState();
            viewer.Render(null, state);

            viewer.TryGetPaintedToolbarRect(ToolbarAction.Shortcuts, out var rect)
                .ShouldBeTrue("the help button is always on the bar");

            var seen = new System.Collections.Generic.List<(ToolbarAction Action, MouseButton Button)>();
            viewer.ToolbarPressPolicy = (_, action, button) =>
            {
                seen.Add((action, button));
                return true;
            };

            UiRouting.RouterFor(viewer).Handle(new InputEvent.MouseDown(
                rect.X + rect.Width / 2f, rect.Y + rect.Height / 2f, MouseButton.Right));

            seen.ShouldBe([(ToolbarAction.Shortcuts, MouseButton.Right)],
                "the button carries its own handler, and the press brings the button with it");
        }

        /// <summary>
        /// A host can replace what a toolbar press DOES, and saying nothing keeps the embedded behaviour.
        /// </summary>
        /// <remarks>
        /// The two hosts disagree on purpose -- the GUI tab cycles a stateful button where
        /// <c>tianwen-fits</c> opens its menu -- and that disagreement used to be two press WALKS, which
        /// is how single-click selection stayed broken in the standalone viewer after the embedded walk
        /// was fixed. One hook is what lets both be right; this pins that the hook is actually consulted
        /// and that the default is unchanged for a host that sets none.
        /// </remarks>
        [Fact]
        public void AHostCanReplaceWhatAToolbarPressDoes()
        {
            using var renderer = new RgbaImageRenderer(SurfaceW, SurfaceH);
            var viewer = NewViewer(renderer);
            var state = NewState();
            viewer.Render(null, state);

            var seen = new System.Collections.Generic.List<(ToolbarAction Action, MouseButton Button)>();
            viewer.ToolbarPressPolicy = (_, action, button) =>
            {
                seen.Add((action, button));
                return true;
            };

            viewer.PressToolbarButton(state, ToolbarAction.Zoom, MouseButton.Right);

            seen.ShouldBe([(ToolbarAction.Zoom, MouseButton.Right)],
                "the press reaches the policy, button and all -- a right press is what reverse-cycling needs");
        }

        /// <summary>The default is the embedded behaviour: a stateful button CYCLES rather than opening a menu.</summary>
        [Fact]
        public void WithNoPolicyAToolbarPressStillCyclesTheButton()
        {
            using var renderer = new RgbaImageRenderer(SurfaceW, SurfaceH);
            var viewer = NewViewer(renderer);
            var state = NewState();
            viewer.Render(null, state);

            var before = state.StretchMode;
            viewer.PressToolbarButton(state, ToolbarAction.StretchLink, MouseButton.Left);

            state.StretchMode.ShouldNotBe(before, "no policy set, so the embedded default cycled it");
            state.ToolbarDropdown.IsOpen.ShouldBeFalse("and did not open a menu, which is the other host's answer");
        }

        [Fact]
        public void TheHelpButtonDoesNotMoveWhenANeighbourRelabels()
        {
            using var renderer = new RgbaImageRenderer(SurfaceW, SurfaceH);
            var viewer = NewViewer(renderer);

            var state = NewState();
            // The narrower of the two link labels, so the change below is a widening. NewState's
            // StretchMode.None already reads "Unlinked", which would have made this a no-op.
            state.StretchMode = StretchMode.Linked;
            viewer.Render(null, state);
            viewer.TryGetPaintedToolbarRect(ToolbarAction.Shortcuts, out var before).ShouldBeTrue();
            var plainLink = PlacedRect(viewer, ToolbarAction.StretchLink);

            // "Linked" becomes "Unlinked", widening a button to the LEFT of help. Under a purely
            // left-to-right bar that shifts everything after it, which is the drift that makes a help
            // button unfindable. (It was the Boost button's "Boost" -> "Boost 25%" until Boost folded
            // into the tone popover; the drift this pins is the bar's, not that button's.)
            state.StretchMode = StretchMode.Unlinked;
            viewer.Render(null, state);
            var wideLink = PlacedRect(viewer, ToolbarAction.StretchLink);
            viewer.TryGetPaintedToolbarRect(ToolbarAction.Shortcuts, out var after).ShouldBeTrue();

            // Guard the guard FIRST: if the label did not actually widen, the pin assertion proves nothing.
            wideLink.Width.ShouldBeGreaterThan(plainLink.Width);
            after.ShouldBe(before);
        }

        [Fact]
        public void HitTestingAnswersFromTheRectTheButtonWasPaintedAt()
        {
            using var renderer = new RgbaImageRenderer(SurfaceW, SurfaceH);
            var viewer = NewViewer(renderer);

            viewer.Render(null, NewState());

            var checked_ = 0;
            foreach (var (action, rect) in viewer.PaintedToolbarButtons.ToArray())
            {
                if (!viewer.TryGetPaintedToolbarRect(action, out _))
                {
                    continue; // disabled this frame, so deliberately never registered
                }

                viewer.HitTestToolbar(rect.X + rect.Width * 0.5f, rect.Y + rect.Height * 0.5f)
                    .ShouldBe(action);
                checked_++;
            }

            checked_.ShouldBeGreaterThan(0);
        }

        [Fact]
        public void OnANarrowSurfaceTheLeftRunStopsShortInsteadOfSlidingUnderTheHelpButton()
        {
            const uint narrow = 360;
            using var wideRenderer = new RgbaImageRenderer(SurfaceW, SurfaceH);
            var wide = NewViewer(wideRenderer);
            wide.Render(null, NewState());
            var wideCount = wide.PaintedToolbarButtons.Count();

            // Far too narrow for the full set -- the case that used to overflow past the right edge.
            using var renderer = new RgbaImageRenderer(narrow, SurfaceH);
            var viewer = NewViewer(renderer);
            viewer.Render(null, NewState());

            viewer.TryGetPaintedToolbarRect(ToolbarAction.Shortcuts, out var help).ShouldBeTrue();
            help.Right.ShouldBe(narrow - ExpectedRightInset, 0.5);

            var placed = viewer.PaintedToolbarButtons.ToArray();
            // Buttons had to be dropped for this to be the narrow case at all -- two rows is the cap, and
            // 360 px is far below what even two rows can seat.
            placed.Length.ShouldBeLessThan(wideCount);
            foreach (var (action, rect) in placed.Where(b => b.Action is not ToolbarAction.Shortcuts))
            {
                Overlaps(rect, help).ShouldBeFalse($"{action} runs into the help button");
            }
        }

        [Fact]
        public void TheOrdinaryWindowIsStillNarrowerThanTheRun()
        {
            // Every wrap test below opens with a "guard the guard" row-count assertion, and those guards
            // can only say "this is not two rows" -- not WHY. This says why: the fixture width is only a
            // wrap case for as long as the bar is wider than it, and the bar gets narrower every time a
            // label becomes a mark. When this fails, lower OrdinaryWindowW past the width reported here.
            using var wideRenderer = new RgbaImageRenderer(SurfaceW, SurfaceH);
            var wide = NewViewer(wideRenderer);
            wide.Render(null, NewState());

            var placed = wide.PaintedToolbarButtons.ToArray();
            placed.Select(b => MathF.Round(b.Rect.Y)).Distinct().Count()
                .ShouldBe(1, "the wide baseline must be one row for its right edge to mean the run width");

            // The left run only, so the help button parked at the right edge is not mistaken for its end.
            var runRight = placed.Where(b => b.Action != ToolbarAction.Shortcuts).Max(b => b.Rect.Right);

            ((float)OrdinaryWindowW).ShouldBeLessThan(runRight,
                $"OrdinaryWindowW is {OrdinaryWindowW} but the run now ends at {runRight:F0}, so it fits " +
                "on one row and every wrap test below is asserting against a bar that never wrapped");
        }

        [Fact]
        public void AnOrdinaryWindowWrapsToASecondRowInsteadOfDroppingButtons()
        {
            using var wideRenderer = new RgbaImageRenderer(SurfaceW, SurfaceH);
            var wide = NewViewer(wideRenderer);
            wide.Render(null, NewState());
            var everything = wide.PaintedToolbarButtons.Select(b => b.Action).ToArray();
            var oneRowBand = wide.ScaledToolbarHeight;

            // Guard the guard: if the baseline is not actually one row, "twice the band" below means
            // nothing and the whole test degenerates.
            wide.PaintedToolbarButtons.Select(b => MathF.Round(b.Rect.Y)).Distinct().Count().ShouldBe(1);

            using var renderer = new RgbaImageRenderer(OrdinaryWindowW, SurfaceH);
            var viewer = NewViewer(renderer);
            viewer.Render(null, NewState());

            var placed = viewer.PaintedToolbarButtons.ToArray();
            var rowTops = placed.Select(b => MathF.Round(b.Rect.Y)).Distinct().ToArray();

            rowTops.Length.ShouldBe(2, "the run should have wrapped, not run off the edge");
            // Nothing dropped: keeping the buttons IS the point of wrapping, and this is an ordinary
            // window -- before the wrap the tail of the bar was simply missing at this size.
            placed.Select(b => b.Action).ShouldBe(everything, ignoreOrder: true);
            // ...and the band grew to hold the second row, rather than that row painting over the image.
            viewer.ScaledToolbarHeight.ShouldBe(oneRowBand * 2f, 0.5);

            var bandBottom = viewer.ScaledToolbarHeight;
            foreach (var (action, rect) in placed)
            {
                rect.Bottom.ShouldBeLessThanOrEqualTo(bandBottom, $"{action} hangs below the toolbar band");
            }
        }

        [Fact]
        public void NoButtonOverlapsAnyOtherWhenTheRunWraps()
        {
            using var renderer = new RgbaImageRenderer(OrdinaryWindowW, SurfaceH);
            var viewer = NewViewer(renderer);
            viewer.Render(null, NewState());

            var placed = viewer.PaintedToolbarButtons.ToArray();
            placed.Select(b => MathF.Round(b.Rect.Y)).Distinct().Count().ShouldBe(2);

            for (var i = 0; i < placed.Length; i++)
            {
                for (var j = i + 1; j < placed.Length; j++)
                {
                    Overlaps(placed[i].Rect, placed[j].Rect)
                        .ShouldBeFalse($"{placed[i].Action} overlaps {placed[j].Action}");
                }
            }
        }

        [Fact]
        public void TheHelpButtonKeepsTheTopRightCornerWhenTheRunWraps()
        {
            using var renderer = new RgbaImageRenderer(OrdinaryWindowW, SurfaceH);
            var viewer = NewViewer(renderer);
            viewer.Render(null, NewState());

            // Guard the guard: on a one-row bar the corner assertions below are trivially true, so this
            // has to be the wrapped case for the test to be testing anything.
            viewer.PaintedToolbarButtons.Select(b => MathF.Round(b.Rect.Y)).Distinct().Count().ShouldBe(2);

            viewer.TryGetPaintedToolbarRect(ToolbarAction.Shortcuts, out var help).ShouldBeTrue();
            var firstRowTop = viewer.PaintedToolbarButtons.Min(b => b.Rect.Y);

            // The FIRST row, not the last. A corner that moves down whenever the wrap count changes is
            // exactly the drift the pin exists to prevent -- and the wrap count changes with the window.
            help.Y.ShouldBe(firstRowTop, 0.5);
            help.Right.ShouldBe(OrdinaryWindowW - ExpectedRightInset, 0.5);
        }

        [Fact]
        public void TheSecondRowIsActuallyPAINTEDAndNotJustLaidOut()
        {
            using var renderer = new RgbaImageRenderer(OrdinaryWindowW, SurfaceH);
            var viewer = NewViewer(renderer);
            viewer.Render(null, NewState());

            var placed = viewer.PaintedToolbarButtons.ToArray();
            var rowTops = placed.Select(b => b.Rect.Y).Distinct().OrderBy(y => y).ToArray();
            rowTops.Length.ShouldBe(2);

            // Correct rects and a painted bar are separate claims: a row laid out below a clip, or past a
            // band the paint still sizes for one row, arranges perfectly and draws nothing. Only the
            // pixels answer that, so this reads them.
            var pixels = renderer.Surface.Pixels;
            var bandBottom = (int)MathF.Ceiling(viewer.ScaledToolbarHeight);
            var secondRowTop = (int)MathF.Floor(rowTops[1]);

            var litFirst = CountLabelPixels(pixels, renderer.Surface.Width, (int)MathF.Floor(rowTops[0]), secondRowTop);
            var litSecond = CountLabelPixels(pixels, renderer.Surface.Width, secondRowTop, bandBottom);

            // Emit the frame beside the test binary so the wrap can also be eyeballed.
            var pngPath = Path.Combine(AppContext.BaseDirectory, "viewer-toolbar-wrapped.png");
            File.WriteAllBytes(pngPath, PngWriter.Encode(pixels, renderer.Surface.Width, renderer.Surface.Height));

            litFirst.ShouldBeGreaterThan(0, $"the first row drew no label text; PNG at {pngPath}");
            litSecond.ShouldBeGreaterThan(0, $"the second row was laid out but never painted; PNG at {pngPath}");
        }

        // A label is the only grey in the band brighter than this. Enabled text draws at 0.9 (229) and
        // DISABLED text at 0.45 (115), while the brightest grey fill is the hover button at 0.40 (102) --
        // so the bar sits between 102 and 115, not somewhere comfortable. It has to: the wrapped row here
        // holds NeutBg and SPCC, both of which are disabled without a document, and a threshold picked
        // for enabled text alone reads a perfectly painted row as blank. The coloured fills (active blue,
        // selection) are excluded by requiring all three channels, since none of them is grey.
        private const byte LabelInkLevel = 108;

        private static int CountLabelPixels(ReadOnlySpan<byte> pixels, int width, int yStart, int yEnd)
        {
            var lit = 0;
            for (var y = Math.Max(yStart, 0); y < yEnd; y++)
            {
                var row = y * width * 4;
                for (var x = 0; x < width; x++)
                {
                    var i = row + x * 4;
                    if (i + 2 < pixels.Length
                        && pixels[i] > LabelInkLevel && pixels[i + 1] > LabelInkLevel && pixels[i + 2] > LabelInkLevel)
                    {
                        lit++;
                    }
                }
            }
            return lit;
        }
    }
}

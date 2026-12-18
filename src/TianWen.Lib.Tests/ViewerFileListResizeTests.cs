using System;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// The file-list divider must stay draggable in a NARROW window.
    /// </summary>
    /// <remarks>
    /// <para>Reported from a tall, ~500 px wide window: the divider would not move at all. The width the
    /// user sees is what <c>Layout.Builder.Split</c> GRANTED, which is not the width that was requested --
    /// so a request the layout can never honour looks exactly like a dead handle.</para>
    /// <para>These assert the granted rect, never the stored request, because the stored value was
    /// changing the whole time the bug was live. That is the whole reason it presented as "the drag does
    /// nothing" rather than as a clamp being wrong.</para>
    /// </remarks>
    [Collection("UI")]
    public class ViewerFileListResizeTests
    {
        // The reported window: tall, and narrow enough that the file list cannot have its nominal minimum.
        private const uint NarrowW = 503;
        private const uint NarrowH = 1533;

        private sealed class ResizeViewer : ImageRendererBase<RgbaImage>
        {
            public ResizeViewer(RgbaImageRenderer renderer, float dpiScale)
                : base(renderer)
            {
                Width = renderer.Width;
                Height = renderer.Height;
                DpiScale = dpiScale;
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

            public RectF32 FileList => FileListRect;

            public RectF32 ImageArea => ImageAreaRect;

            public RectF32 InfoPanel => InfoPanelRect;
        }

        private static ViewerState NewState() => new ViewerState
        {
            ShowFileList = true,
            ShowInfoPanel = true,
            ShowHistogram = false,
            StretchMode = StretchMode.None,
        };

        private static ResizeViewer NewViewer(RgbaImageRenderer renderer, float dpiScale = 1f)
        {
            var viewer = new ResizeViewer(renderer, dpiScale);
            viewer.UploadChannelTexture(ReadOnlySpan<float>.Empty, 0, 400, 300);
            return viewer;
        }

        /// <summary>Drives a press-drag-release over the divider and reports the granted width after it.</summary>
        private static float DragDividerTo(ResizeViewer viewer, ViewerState state, float targetX)
        {
            viewer.Render(null, state);
            var divider = viewer.FileList.Right;

            UiRouting.Route(viewer,
                new InputEvent.MouseDown(divider + 1f, NarrowH * 0.5f, MouseButton.Left),
                new InputEvent.MouseMove(targetX, NarrowH * 0.5f),
                new InputEvent.MouseUp(targetX, NarrowH * 0.5f, MouseButton.Left));

            viewer.Render(null, state);
            return viewer.FileList.Width;
        }

        /// <summary>
        /// In a narrow window the file list is the pane that gives: the info panel's text is cut at its own width, so the list
        /// is granted less than it was dragged to, and a drag wider takes nothing from the panel. The divider stays a handle
        /// with a width to grab (#2139).
        /// </summary>
        [Theory]
        [InlineData(1f)]
        [InlineData(1.5f)]
        [InlineData(2f)]
        public void InANarrowWindowTheInfoPanelKeepsItsWidthWhateverTheListIsDraggedTo(float dpiScale)
        {
            using var renderer = new RgbaImageRenderer(NarrowW, NarrowH);
            var viewer = NewViewer(renderer, dpiScale);
            var state = NewState();

            // The panel keeps its nominal width unless the window cannot seat it beside the list's narrow floor (60 + a 6 divider,
            // in design units): then it takes what is left, and the list is at its floor.
            var expected = MathF.Min(300f, (NarrowW / dpiScale) - 66f) * dpiScale - 0.5f;

            viewer.Render(null, state);
            var listWidth = viewer.FileList.Width;
            var panelWidth = viewer.InfoPanel.Width;
            panelWidth.ShouldBeGreaterThanOrEqualTo(expected);

            var wider = DragDividerTo(viewer, state, NarrowW * 0.9f);
            viewer.InfoPanel.Width.ShouldBeGreaterThanOrEqualTo(expected);
            wider.ShouldBeGreaterThan(0f);

            var narrower = DragDividerTo(viewer, state, 10f);
            viewer.InfoPanel.Width.ShouldBeGreaterThanOrEqualTo(expected);
            narrower.ShouldBeGreaterThan(0f);

            // A drag below the granted width shrinks the list (never grows it): the clamp that once pinned the divider is what
            // the earlier drag tests guarded. Equal only where the window already sits at the list's floor.
            narrower.ShouldBeLessThanOrEqualTo(wider);
            narrower.ShouldBeLessThanOrEqualTo(listWidth);
        }

        /// <summary>
        /// The drag itself, where it can be seen to act (#2164): the test above runs in a window so narrow that the list
        /// already sits at its floor, so a drag that changed nothing passes it. Here the window leaves the list room, and a
        /// drag narrower must make it strictly narrower, and a drag wider strictly wider again.
        /// </summary>
        [Theory]
        [InlineData(1f)]
        [InlineData(1.5f)]
        public void InAWindowWithRoomADragMovesTheDividerBothWays(float dpiScale)
        {
            const uint wide = 2400;
            using var renderer = new RgbaImageRenderer(wide, NarrowH);
            var viewer = NewViewer(renderer, dpiScale);
            var state = NewState();
            viewer.Render(null, state);
            var listWidth = viewer.FileList.Width;
            // Premise: the list is well clear of its floor (60 design units), or the drags below could not show anything.
            listWidth.ShouldBeGreaterThan(150f * dpiScale, "the wide window seats the list at more than its floor");

            var narrower = DragDividerTo(viewer, state, 100f * dpiScale);
            narrower.ShouldBeLessThan(listWidth, "a drag to the left of the divider narrows the list");

            var wider = DragDividerTo(viewer, state, narrower + (80f * dpiScale));
            wider.ShouldBeGreaterThan(narrower, "and a drag to the right widens it again");
        }

        /// <summary>
        /// However hard the divider is dragged, the panes tile the band: none goes negative and none
        /// overhangs.
        /// </summary>
        /// <remarks>
        /// <para>This is the invariant the <c>DockLayout</c> clamp establishes, and the one whose absence
        /// caused the reported bug. Before it, dragging into a narrow window gave the info panel its full
        /// requested width regardless -- placing it at <c>parent.Right - requested</c>, i.e. LEFT of its
        /// parent and straight over the split divider -- and handed the image pane the negative
        /// remainder. An occluded divider cannot be grabbed, which is what "I cannot resize the file list"
        /// actually was.</para>
        /// <para>Deliberately NOT asserted: that the image pane keeps a MINIMUM. It can still legitimately
        /// arrive at zero here, because nothing yet decides what yields when the band cannot seat both
        /// panels -- that is a policy choice (hide the info panel? cap the file list?) and is queued in
        /// docs/todo/ui.md rather than invented here.</para>
        /// </remarks>
        [Theory]
        [InlineData(1f)]
        [InlineData(1.5f)]
        [InlineData(2f)]
        public void HoweverFarTheDividerIsDraggedThePanesStillTileTheBand(float dpiScale)
        {
            using var renderer = new RgbaImageRenderer(NarrowW, NarrowH);
            var viewer = NewViewer(renderer, dpiScale);
            var state = NewState();

            // Far past the right edge, which is what over-commits the band.
            DragDividerTo(viewer, state, NarrowW * 4f);

            var fileList = viewer.FileList;
            var image = viewer.ImageArea;
            var info = viewer.InfoPanel;

            // Nothing negative.
            fileList.Width.ShouldBeGreaterThanOrEqualTo(0f);
            image.Width.ShouldBeGreaterThanOrEqualTo(0f);
            info.Width.ShouldBeGreaterThanOrEqualTo(0f);

            // Nothing overhangs the surface, and the info panel does not reach back over the divider.
            info.Right.ShouldBeLessThanOrEqualTo(NarrowW + 0.5f);
            info.X.ShouldBeGreaterThanOrEqualTo(fileList.Right);

            // The three panes plus the divider never claim more than the band has.
            (fileList.Width + image.Width + info.Width).ShouldBeLessThanOrEqualTo(NarrowW + 0.5f);
        }

        [Fact]
        public void InAWideWindowTheNominalMinimumStillApplies()
        {
            // The narrow-window fix must not remove the floor where there IS room for it: a 20 px file
            // list on a desktop window is a mis-drag, not a preference.
            using var renderer = new RgbaImageRenderer(2400, 1200);
            var viewer = NewViewer(renderer);
            var state = NewState();

            var after = DragDividerTo(viewer, state, 20f);

            after.ShouldBeGreaterThanOrEqualTo(ViewerState.FileListWidthBaseMin - 1f);
        }

        /// <summary>
        /// With the list COLLAPSED, a drag in the strip it used to occupy must pan the picture.
        /// </summary>
        /// <remarks>
        /// <para>Reported as "even when the list is collapsed, pan doesn't work in that region (where
        /// it was before)". Not a stale hit REGION -- those are cleared every frame and only honoured
        /// when the current frame registered them. It is the scroll controller: its extent is set
        /// inside <c>RenderFileList</c>, which the caller gates on <c>ShowFileList</c>, so a collapsed
        /// list leaves it holding the band the list had and it claimed any press landing there as a
        /// scroll gesture.</para>
        /// <para>What made it findable was the asymmetry the user spotted: the INFO panel on the right
        /// owns no such controller, so a press there falls through and the image drags from on top of
        /// it. Same gesture, opposite outcome, and only one of the two panels has a controller.</para>
        /// <para>The list is painted open FIRST, because that is what gives the controller its extent:
        /// a viewer that never showed the list cannot reproduce this at all.</para>
        /// </remarks>
        [Fact]
        public void APressWhereTheCollapsedListUsedToBeDragsThePicture()
        {
            using var renderer = new RgbaImageRenderer(NarrowW, NarrowH);
            var viewer = NewViewer(renderer);
            var state = NewState();
            state.ImageFileNames = ["a.fits", "b.fits", "c.fits", "d.fits", "e.fits", "f.fits"];
            state.ZoomToFit = false;
            state.Zoom = 2f;

            viewer.Render(null, state);
            var band = viewer.FileList;
            band.Width.ShouldBeGreaterThan(0f, "the list has to have been shown for this to mean anything");

            state.ShowFileList = false;
            viewer.Render(null, state);

            var before = state.PanOffset;
            var x = band.X + (band.Width / 2f);
            var y = band.Y + (band.Height / 2f);

            UiRouting.Route(viewer,
                new InputEvent.MouseDown(x, y),
                new InputEvent.MouseMove(x + 40f, y + 30f),
                new InputEvent.MouseUp(x + 40f, y + 30f));

            state.PanOffset.ShouldNotBe(before, "a drag in the collapsed list's band must pan the image");
        }

        /// <summary>
        /// And with the list OPEN the same gesture must NOT pan -- it is the list's. This is the half
        /// the gate must not cost, and it fails if the gate is written as "never consult the
        /// controller" rather than "not while hidden".
        /// </summary>
        [Fact]
        public void APressOnTheOpenListDoesNotDragThePicture()
        {
            using var renderer = new RgbaImageRenderer(NarrowW, NarrowH);
            var viewer = NewViewer(renderer);
            var state = NewState();
            state.ImageFileNames = ["a.fits", "b.fits", "c.fits", "d.fits", "e.fits", "f.fits"];
            state.ZoomToFit = false;
            state.Zoom = 2f;

            viewer.Render(null, state);
            var band = viewer.FileList;
            var before = state.PanOffset;
            var x = band.X + (band.Width / 2f);
            var y = band.Y + (band.Height / 2f);

            UiRouting.Route(viewer,
                new InputEvent.MouseDown(x, y),
                new InputEvent.MouseMove(x + 40f, y + 30f),
                new InputEvent.MouseUp(x + 40f, y + 30f));

            state.PanOffset.ShouldBe(before, "a press on the visible list belongs to the list");
        }

    }
}

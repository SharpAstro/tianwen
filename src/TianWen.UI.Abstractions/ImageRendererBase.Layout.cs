using System;
using TianWen.Lib.Geometry;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions.Overlays;

namespace TianWen.UI.Abstractions
{
    partial class ImageRendererBase<TSurface>
    {
        // -----------------------------------------------------------------------
        // Content region (embedding seam)
        //
        // The widget normally owns the whole surface (tianwen-fits is full-screen). When embedded in a host
        // that owns chrome of its own (the GUI's 🪐 tab, with a left sidebar + top status bar + a capture
        // control strip), the host hands it a content rect via SetContentRegion. That rect is simply the
        // ROOT the single layout pass arranges within -- exactly like every GUI tab arranges within the rect
        // GetContentArea() hands it. Toolbar, image pane, info panel and status bar are all leaves of that one
        // arranged tree (see ComputeLayout), so "embed" is "arrange at a different root" with no per-site
        // offset math. The GPU image/histogram quads still project over the FULL surface (projW/projH =
        // Width/Height); only the placement rects move. Default (empty) = full surface, so tianwen-fits is
        // byte-identical.
        // -----------------------------------------------------------------------

        private RectF32 _contentRect;

        /// <summary>The region the layout + chrome are arranged within: the host rect when embedded, else the full surface.</summary>
        private RectF32 ContentRegion =>
            _contentRect is { Width: > 0f, Height: > 0f } ? _contentRect : new RectF32(0f, 0f, Width, Height);

        /// <summary>
        /// Sets the content region the layout pass roots at. Pass an empty rect (default) to use the full
        /// surface. The GPU projection stays full-surface; only the arranged layout/chrome placement moves.
        /// </summary>
        public void SetContentRegion(RectF32 region) => _contentRect = region;

        // -----------------------------------------------------------------------
        // Single-source layout pass
        //
        // The WHOLE widget chrome derives its geometry from ONE arrangement rooted at ContentRegion (the
        // full surface, or the host rect when embedded): an outer Dock pins the toolbar strip to the top and
        // the status bar to the bottom; the remaining middle band holds a Split (file list + draggable
        // divider) wrapping a Dock (right-edge info panel + fill image). Every consumer reads the arranged
        // pane rects + the single image placement below -- no chrome is hand-placed at (0,0,Width,...), so
        // embedding is "arrange at a different root" with no offset math. The Split divider is the draw==hit
        // node, so the resize grab region IS the drawn bar.
        // -----------------------------------------------------------------------

        private readonly record struct ViewerLayout(
            RectF32 Toolbar, RectF32 FileList, RectF32 ImageArea, RectF32 InfoPanel, RectF32 StatusBar);

        internal readonly record struct ImagePlacement(float OffsetX, float OffsetY, float DrawW, float DrawH, float Scale);

        private ViewerLayout _layout;
        private ImmutableArray<Layout.ArrangedNode<float>> _layoutArranged;
        private ImagePlacement _placement;

        /// <summary>
        /// The on-screen rectangle the image is currently drawn into (fit / zoom / pan applied), in surface
        /// pixels. Empty (zero size) before the first frame. Exposed so a subclass can draw an overlay aligned
        /// to the displayed image -- e.g. the planetary ROI rectangle on the live stream, or a host that
        /// composites a guide-star reticle on top after <see cref="Render"/> returns.
        /// </summary>
        public RectF32 CurrentImageRect => new RectF32(_placement.OffsetX, _placement.OffsetY, _placement.DrawW, _placement.DrawH);

        /// <summary>The docked info strip's rect from the last layout pass; empty while it is hidden.</summary>
        public RectF32 CurrentInfoPanelRect => _layout.InfoPanel;

        /// <summary>
        /// The arranged image-area rectangle (the region between the toolbar and the info panel / file list /
        /// status bar), in surface pixels, as of the last <see cref="Render"/>. Exposed so a subclass can clamp
        /// an on-image overlay to where the image is actually shown -- not over the surrounding chrome.
        /// </summary>
        protected RectF32 ImageAreaRect => _layout.ImageArea;

        /// <summary>
        /// What the image pane shows by day where the picture does not reach: the letterbox around a fitted
        /// image, and the whole pane before one is loaded. What it is painted in is <see cref="CanvasGround"/>.
        /// </summary>
        /// <remarks>
        /// Stated by the HOST rather than taken from the palette, because it has to agree with the colour
        /// that host clears its window to (<c>SdlWindowView.BackgroundColor</c>, which is 0x1a1a1a in
        /// tianwen-fits and 0x121218 in the GUI). If the two disagree, a full repaint and a partial one
        /// show different backgrounds, which is a worse bug than the one the fill exists to remove. A host
        /// that states neither gets the viewer's own default and is consistent with itself.
        /// </remarks>
        public RGBAColor32 CanvasBackground { get; set; } = new RGBAColor32(0x1a, 0x1a, 0x1a, 0xff);

        /// <summary>
        /// <see cref="CanvasBackground"/> in the theme in force (<see cref="ViewerTheme.Ground"/>): what the pane and the cached layer are painted in, and what a host whose
        /// theme can change clears its window to, asked before every frame.
        /// </summary>
        public RGBAColor32 CanvasGround => ViewerTheme.Ground(CanvasBackground);

        /// <summary>The arranged file-list rect. Test seam: the file-list width the user actually sees is
        /// what the Split GRANTED, which is not the same as the width that was requested.</summary>
        internal RectF32 FileListRect => _layout.FileList;

        /// <summary>The arranged info-panel rect. Test seam: pinning that it never reaches back over the
        /// split divider, which an unclamped dock strip used to let it do -- painting over a sibling and
        /// leaving the fill pane a negative width.</summary>
        internal RectF32 InfoPanelRect => _layout.InfoPanel;

        /// <summary>The arranged status-bar strip: one of the two places a cursor readout is shown,
        /// hence one of the two rects a readout change damages.</summary>
        internal RectF32 StatusBarRect => _layout.StatusBar;

        /// <summary>The arranged toolbar strip. Test seam: the band a hover tooltip is anchored under,
        /// which is the one thing a pointer move paints that a readout change does not cover.</summary>
        internal RectF32 ToolbarRect => _layout.Toolbar;

        /// <summary>Design-unit thickness of the file-list resize divider (the Split divider IS the grab bar).</summary>
        private const float BaseFileListDividerWidth = 6f;

        /// <summary>The least the image is left, design units, when a narrow window has to give the list less than it was dragged to.</summary>
        private const float BaseImageAreaFloor = 40f;

        /// <summary>The least a list shrinks to, design units, however narrow the window.</summary>
        private const float BaseFileListNarrowFloor = 60f;

        /// <summary>
        /// The file list's width as dragged, or less when the window cannot hold it beside the info panel: the panel's text is cut
        /// at its own width, so the list is the pane that gives. The dragged width in the state is untouched, so the list takes it
        /// back when the window grows. This sums the Dock's right extent and the divider by hand only because Split cannot yet
        /// give its second pane a minimum: SharpAstro/DIR.Lib#237 (and the same issue for a Popover's room). Drop it with that.
        /// </summary>
        private float FileListExtentThatLeavesTheInfoPanelItsWidth(ViewerState state)
        {
            var taken = (state.ShowInfoPanel ? BaseInfoPanelWidth : 0f) + BaseFileListDividerWidth + BaseImageAreaFloor;
            var room = ContentRegion.Width / DpiScale - taken;
            return MathF.Min(state.FileListWidthBase, MathF.Max(BaseFileListNarrowFloor, room));
        }

        private void ComputeLayout(ViewerState state)
        {
            Layout.Node content = state.ShowInfoPanel
                ? Layout.Builder.Dock(
                    Layout.Builder.Fill(key: "image"),
                    Layout.Builder.Right(Layout.Builder.Fill(key: "infoPanel"), BaseInfoPanelWidth))
                : Layout.Builder.Fill(key: "image");

            // The divider drags itself (DIR.Lib 11.18, #1489): the engine reports the list's width in design units at
            // every step of the drag, relative to the press, and states the resize cursor, which a drag keeps wherever
            // the pointer travels. FileListWidthBase's setter clamps; the flag is only what the divider's colour reads.
            Layout.Node middle = state.ShowFileList
                ? Layout.Builder.Split(
                    Layout.Builder.Fill(key: "fileList"),
                    content,
                    resize =>
                    {
                        state.FileListWidthBase = resize.FirstExtent;
                        state.IsResizingFileList = !resize.Ended;
                        state.NeedsRedraw = true;
                    },
                    firstExtent: FileListExtentThatLeavesTheInfoPanelItsWidth(state),
                    dividerThickness: BaseFileListDividerWidth,
                    grabThickness: BaseSplitGrabWidth,
                    dividerHit: new ResizeHandleHit(FileListId),
                    dividerColor: state.IsResizingFileList ? ViewerTheme.Palette.Accent : ViewerTheme.Palette.SeparatorStrong)
                : content;

            // Outer chrome as part of the SAME arrangement: toolbar pinned top, status bar pinned bottom
            // (design-unit extents -- the engine scales them by DpiScale, matching the old ToolbarHeight /
            // StatusBarHeight pixel reservations), the middle band fills the remainder. With HideChrome the
            // toolbar/status rows are dropped entirely so the image (+ optional panels) fills the whole region
            // -- an embedded live preview wants no standalone-viewer chrome (Render also skips painting them).
            Layout.Node root = state.HideChrome
                ? middle
                : Layout.Builder.Dock(
                    middle,
                    Layout.Builder.Top(Layout.Builder.Fill(key: "toolbar"), BaseToolbarHeight * _toolbarRows),
                    Layout.Builder.Bottom(Layout.Builder.Fill(key: "statusBar"), BaseStatusBarHeight));

            _layoutArranged = ArrangeLayout(root, ContentRegion);

            RectF32 toolbar = default, fileList = default, image = default, infoPanel = default, statusBar = default;
            foreach (var (node, b) in _layoutArranged)
            {
                if (node is Layout.Node.Leaf { Content: Layout.Content.Fill fill })
                {
                    var r = new RectF32(b.X, b.Y, b.Width, b.Height);
                    switch (fill.Key)
                    {
                        case "toolbar": toolbar = r; break;
                        case "fileList": fileList = r; break;
                        case "image": image = r; break;
                        case "infoPanel": infoPanel = r; break;
                        case "statusBar": statusBar = r; break;
                    }
                }
            }

            // Reserve the transport strip at the bottom of the image pane for a sequence, shrinking the
            // image area so the strip never overlaps the picture. The file list / info panel keep their
            // full height -- the transport belongs to the image column only.
            _transportRect = default;
            if (state.IsSequence)
            {
                var th = MathF.Min(TransportHeight, image.Height);
                var shrunk = new RectF32(image.X, image.Y, image.Width, image.Height - th);
                _transportRect = new RectF32(image.X, shrunk.Y + shrunk.Height, image.Width, th);
                image = shrunk;
            }

            _layout = new ViewerLayout(toolbar, fileList, image, infoPanel, statusBar);
        }

        /// <summary>
        /// The image region on screen: the drawn quad clipped to the crop when one is in force. The image
        /// pane's own rect is the other bound, applied where this is used.
        /// </summary>
        protected RectF32 ShownImageRect => _shownRect;

        private RectF32 _shownRect;

        private bool _cropActive;

        /// <summary>Whether a display crop is narrowing what the viewer shows, as of the last arranged
        /// frame. The split asks, because a crop is something to compare against.</summary>
        public bool HasDisplayCrop => _cropActive;

        /// <summary>
        /// Narrows a clip rect to the region actually being shown, so a crop discards the border by never
        /// rasterising it. With no crop this is the quad's own rect, which is a no-op against the pane:
        /// zoomed in the quad covers the pane, and zoomed out nothing is drawn outside it anyway.
        /// </summary>
        protected RectF32 ClipToShown(in RectF32 rect)
        {
            // Only a crop narrows anything. Without one the shown region is the quad itself, and clipping
            // to it would be invisible on screen (nothing is drawn outside the quad) but would still
            // change the declared clip, which the split and damage suites pin as the PANE.
            if (!_cropActive)
            {
                return rect;
            }

            return Intersect(rect, _shownRect);
        }

        /// <summary>The overlap of two rectangles, zero-sized when they do not meet.</summary>
        protected static RectF32 Intersect(in RectF32 a, in RectF32 b)
        {
            var x0 = MathF.Max(a.X, b.X);
            var y0 = MathF.Max(a.Y, b.Y);
            var x1 = MathF.Min(a.X + a.Width, b.X + b.Width);
            var y1 = MathF.Min(a.Y + a.Height, b.Y + b.Height);
            return new RectF32(x0, y0, MathF.Max(0f, x1 - x0), MathF.Max(0f, y1 - y0));
        }

        /// <summary>
        /// The part of the image to show, in image pixels: <see cref="ViewerState.DisplayCrop"/> when it is
        /// set AND fits the image that is currently loaded, the whole frame otherwise. The fit test is what
        /// lets a crop survive a step to the next file without anyone having to clear it.
        /// </summary>
        private PixelRect VisibleImageRegion(ViewerState state)
            => ViewerState.ResolveDisplayCrop(state.DisplayCrop, ImageWidth, ImageHeight)
                ?? new PixelRect(0, 0, ImageWidth, ImageHeight);

        private void ComputeImagePlacement(ViewerState state)
        {
            var area = _layout.ImageArea;
            if (ImageWidth <= 0 || ImageHeight <= 0)
            {
                _placement = new ImagePlacement(area.X, area.Y, 0f, 0f, state.Zoom);
                _shownRect = area;
                _cropActive = false;
                return;
            }

            // What the viewer is SHOWING: the crop when one is set and fits, the whole frame otherwise.
            // Everything below is expressed against it, so fit, centring and the pan clamp all apply to
            // what is on screen rather than to a border that has been clipped away. With no crop the two
            // are the same rectangle and the arithmetic is unchanged.
            var shown = VisibleImageRegion(state);
            _cropActive = shown.Width < ImageWidth || shown.Height < ImageHeight;
            var fitScale = MathF.Min(area.Width / shown.Width, area.Height / shown.Height);
            if (state.ZoomToFit)
            {
                state.Zoom = fitScale;
            }

            // WHILE THE SKY IS BEHIND IT, THE ZOOM STOPS WHERE THE PROJECTION DOES. The backdrop states
            // its view from this placement, and a projection cannot be asked for more than the whole
            // sky, so SkyBackdropView clamps at MaxFieldOfViewDeg. Past that point the map stops
            // widening while the photograph's quad goes on shrinking linearly, the two decouple, and
            // the frame slides off its own sky position -- reported as "the image moves when zoomed out
            // a lot", with an M8 frame sitting in Scutum while Sagittarius was drawn beside it.
            //
            // Bounding the zoom is what keeps the two in step, and it belongs here rather than in the
            // zoom handlers for the reason the pan clamp does: every path (wheel, keys, the ratio menu,
            // Fit) arrives at this one pass, and the value is written back so a wheel held at the limit
            // cannot accumulate a zoom nothing is showing. It reads as the view stopping once the whole
            // sky is on screen, which is where there is nothing further to zoom out TO.
            if (SkyBackdropActive && MinZoomForBackdrop(area) is { } floor && state.Zoom < floor)
            {
                state.Zoom = floor;
                state.ZoomToFit = false;
            }

            var scale = state.Zoom;
            var drawW = ImageWidth * scale;
            var drawH = ImageHeight * scale;
            var shownW = shown.Width * scale;
            var shownH = shown.Height * scale;
            var centeredX = area.X + (area.Width - shownW) / 2f;
            var centeredY = area.Y + (area.Height - shownH) / 2f;
            var offsetX = centeredX + state.PanOffset.X;
            var offsetY = centeredY + state.PanOffset.Y;

            // Confine the image to its viewport: zoomed IN (image larger than the area) it must stay covering
            // the area; zoomed OUT (smaller) it must stay fully inside. So a drag can't fling the image off
            // into the chrome / off-screen. Both cases reduce to clamping the top-left into the slack range.
            //
            // EXCEPT while the sky is drawn behind the frame, where the clamp is exactly wrong: what is
            // around the photograph is then real content, and confining the pan to the picture is what
            // stops you bringing it to the middle of the pane. Nothing is lost by letting go -- the sky
            // says where you are, and F / Ctrl+0 fits the frame back in one press. The gate is the
            // backdrop actually being DRAWN rather than merely switched on, so a frame with no
            // astrometric solution keeps the confined pan instead of turning loose over blank ground.
            if (!SkyBackdropActive)
            {
                offsetX = ConfineToViewport(offsetX, area.X, area.Width, shownW);
                offsetY = ConfineToViewport(offsetY, area.Y, area.Height, shownH);
            }

            // Write the clamped position back so a drag held against the edge doesn't accumulate hidden offset
            // (the image would otherwise "stick" until you dragged all the slack back).
            state.PanOffset = (offsetX - centeredX, offsetY - centeredY);

            // offsetX/Y is where the SHOWN region starts; the quad still covers the whole image, so its
            // origin sits back by the crop's own offset. With no crop that subtraction is zero.
            _shownRect = new RectF32(offsetX, offsetY, shownW, shownH);
            _placement = new ImagePlacement(
                offsetX - (shown.X * scale), offsetY - (shown.Y * scale), drawW, drawH, scale);
        }

        /// <summary>
        /// The smallest zoom at which the pane still asks the backdrop for a field it can project, or
        /// null when the frame carries no scale to work it out from.
        /// </summary>
        /// <remarks>
        /// The pane spans <c>paneEdge / zoom</c> image pixels, which is that many times the frame's own
        /// plate scale in angle. Requiring that to stay within
        /// <see cref="SkyBackdropView.MaxFieldOfViewDeg"/> and solving for the zoom is the whole of it.
        /// Taken on the LONGER pane edge, since the field the projection is asked for is set by whichever
        /// side reaches furthest.
        /// </remarks>
        private float? MinZoomForBackdrop(RectF32 area)
        {
            if (Findings.Wcs is not { HasCDMatrix: true } wcs)
            {
                return null;
            }

            var arcsecPerPixel = wcs.PixelScaleArcsec;
            if (!double.IsFinite(arcsecPerPixel) || arcsecPerPixel <= 0.0)
            {
                return null;
            }

            var paneEdge = MathF.Max(area.Width, area.Height);
            if (paneEdge <= 0f)
            {
                return null;
            }

            const double MaxArcsec = SkyBackdropView.MaxFieldOfViewDeg * 3600.0;
            var floor = (float)(paneEdge * arcsecPerPixel / MaxArcsec);
            return float.IsFinite(floor) && floor > 0f ? floor : null;
        }

        /// <summary>
        /// The quad origin the placement pass gives a pan offset at a zoom, by the pass's own arithmetic,
        /// and <see cref="PanForOrigin"/> its inverse. For the gestures that solve a placement between
        /// frames, where the last drawn placement is one move stale.
        /// </summary>
        private (float X, float Y) OriginForPan(ViewerState state, RectF32 area, float zoom, (float X, float Y) pan)
        {
            var shown = VisibleImageRegion(state);
            var centredX = area.X + ((area.Width - (shown.Width * zoom)) / 2f);
            var centredY = area.Y + ((area.Height - (shown.Height * zoom)) / 2f);
            return (centredX + pan.X - (shown.X * zoom), centredY + pan.Y - (shown.Y * zoom));
        }

        /// <summary>The pan offset that draws the quad from an origin at a zoom; see <see cref="OriginForPan"/>.</summary>
        private (float X, float Y) PanForOrigin(ViewerState state, RectF32 area, float zoom, (float X, float Y) origin)
        {
            var shown = VisibleImageRegion(state);
            var centredX = area.X + ((area.Width - (shown.Width * zoom)) / 2f);
            var centredY = area.Y + ((area.Height - (shown.Height * zoom)) / 2f);
            return (origin.X + (shown.X * zoom) - centredX, origin.Y + (shown.Y * zoom) - centredY);
        }

        // Clamp a top-left coordinate so a draw of <paramref name="drawSize"/> stays confined to the viewport
        // axis [areaStart, areaStart + areaSize]: covering it when larger, inside it when smaller.
        private static float ConfineToViewport(float offset, float areaStart, float areaSize, float drawSize)
        {
            var slack = areaSize - drawSize;
            var lo = areaStart + MathF.Min(0f, slack);
            var hi = areaStart + MathF.Max(0f, slack);
            return Math.Clamp(offset, lo, hi);
        }

    }
}

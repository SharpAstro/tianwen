using System;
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
        // WCS Grid labels
        // -----------------------------------------------------------------------

        /// <summary>
        /// How far apart the grid's lines stand in the view as it is now (<see cref="EquatorialGridSpacing.For"/>), by the declination in the middle of what is seen of the
        /// frame. A backend draws the lines by it and <see cref="RenderGridLabels"/> writes their labels. Both read the declination in <see cref="GridWcs"/>, whatever solution
        /// they hand in, so that on a distorted frame near a step's boundary the lines and the labels cannot take different steps.
        /// </summary>
        protected EquatorialGridSpacing GridSpacing(ViewerState state, in WCS wcs)
        {
            var layout = CurrentViewportLayout(state);
            var pane = _layout.ImageArea;
            var (x, y) = WcsAnnotationLayer.ScreenToImage(pane.X + (pane.Width * 0.5f), pane.Y + (pane.Height * 0.5f), layout);
            var linear = GridWcs(wcs);
            var viewArcsec = MathF.Min(pane.Width, pane.Height) / layout.Zoom * linear.PixelScaleArcsec;
            return EquatorialGridSpacing.For(viewArcsec, linear.PixelToSky(x, y)?.Dec ?? linear.CenterDec);
        }

        /// <summary>
        /// The frame coordinate under a screen point of the last render, through the layout every overlay draws with: for a host
        /// widget that lets the user point at the frame (the Guider tab's star pick, #1915), never its own origin arithmetic.
        /// </summary>
        public (double X, double Y) ScreenToFrame(ViewerState state, double screenX, double screenY)
            => WcsAnnotationLayer.ScreenToImage(screenX, screenY, CurrentViewportLayout(state));

        /// <summary>The screen point of a frame coordinate, the inverse of <see cref="ScreenToFrame"/>, with the zoom the frame is drawn at.</summary>
        public (double X, double Y, double Zoom) FrameToScreen(ViewerState state, double frameX, double frameY)
        {
            var layout = CurrentViewportLayout(state);
            var (x, y) = WcsAnnotationLayer.ImageToScreen(frameX, frameY, layout);
            return (x, y, layout.Zoom);
        }

        /// <summary>
        /// The viewport every overlay draws into, from the same placement the picture was drawn with.
        /// </summary>
        /// <remarks>
        /// The origin is the placement's rather than re-derived from the pan, so a display crop moves
        /// the overlays with the quad; before this each overlay built its own layout from
        /// <c>Zoom</c> and <c>PanOffset</c>, which is the uncropped frame's geometry. One builder, so
        /// the markers, the grid, the ring, the star circles and both readouts cannot disagree about
        /// where pixel (0, 0) is.
        /// </remarks>
        private ViewportLayout CurrentViewportLayout(ViewerState state)
        {
            var area = _layout.ImageArea;
            return new ViewportLayout(
                WindowWidth: Width,
                WindowHeight: Height,
                ImageWidth: ImageWidth,
                ImageHeight: ImageHeight,
                Zoom: state.Zoom,
                PanOffset: state.PanOffset,
                AreaLeft: area.X,
                AreaTop: area.Y,
                AreaWidth: area.Width,
                AreaHeight: area.Height,
                DpiScale: DpiScale,
                ImageOrigin: (_placement.OffsetX, _placement.OffsetY));
        }

        /// <summary>
        /// Renders RA/Dec labels at grid line intersections with image edges.
        /// The grid lines themselves are drawn by the GPU shader.
        /// </summary>
        private void RenderGridLabels(ViewerState state, WCS solution)
        {
            // The lines are the shader's, and the shader deprojects through CRPIX and CD alone (the grid's UBO carries no
            // distortion polynomial), so a label that names where ITS line leaves the picture reads the same linear
            // solution. Read through the SIP-corrected one it named a declination the line drawn there was not on, by the
            // distortion at the edge (52 px on a distorted frame, #1994), and the backdrop's continuation of that line
            // sat that far from its label. One transform for a grid's lines and its labels.
            var wcs = GridWcs(solution);
            GridLabelPlacements.Clear();
            if (string.IsNullOrEmpty(FontPath) || ImageWidth <= 0 || ImageHeight <= 0)
            {
                return;
            }

            // No label is written over another, nor over a name of the annotation, which says more than the degrees do and is written later.
            var written = AnnotationNames(state, solution).Written;

            // All geometry from the single layout pass (arranged image-pane rect + image placement).
            var area = _layout.ImageArea;
            var layout = CurrentViewportLayout(state);

            // The visible part of the sensor in the frame's own pixel coordinates: the pane's edges
            // brought into the frame and clamped to the raster, which runs from -0.5 to Width - 0.5
            // because the centre of pixel i is i. Labels are then placed where a grid line leaves the
            // PICTURE, which is where the shader stops drawing it.
            var (paneLeftPx, paneTopPx) = WcsAnnotationLayer.ScreenToImage(area.X, area.Y, layout);
            var (paneRightPx, paneBottomPx) = WcsAnnotationLayer.ScreenToImage(
                area.X + area.Width, area.Y + area.Height, layout);
            var visLeft = Math.Max(-0.5, paneLeftPx);
            var visRight = Math.Min(ImageWidth - 0.5, paneRightPx);
            var visTop = Math.Max(-0.5, paneTopPx);
            var visBottom = Math.Min(ImageHeight - 0.5, paneBottomPx);

            if (visLeft >= visRight || visTop >= visBottom)
            {
                return;
            }

            // Get sky coordinates at corners to determine RA/Dec range
            var corners = new (double RA, double Dec)?[]
            {
                wcs.PixelToSky(visLeft, visTop),
                wcs.PixelToSky(visRight, visTop),
                wcs.PixelToSky(visLeft, visBottom),
                wcs.PixelToSky(visRight, visBottom),
                wcs.PixelToSky((visLeft + visRight) / 2, visTop),
                wcs.PixelToSky((visLeft + visRight) / 2, visBottom),
                wcs.PixelToSky(visLeft, (visTop + visBottom) / 2),
                wcs.PixelToSky(visRight, (visTop + visBottom) / 2),
            };

            double minRA = double.MaxValue, maxRA = double.MinValue;
            double minDec = double.MaxValue, maxDec = double.MinValue;
            foreach (var c in corners)
            {
                if (c is not { } sky)
                {
                    continue;
                }
                minRA = Math.Min(minRA, sky.RA);
                maxRA = Math.Max(maxRA, sky.RA);
                minDec = Math.Min(minDec, sky.Dec);
                maxDec = Math.Max(maxDec, sky.Dec);
            }

            if (minRA > maxRA || minDec > maxDec)
            {
                return;
            }

            // Handle RA wraparound (if range spans 0h/24h)
            if (maxRA - minRA > 12.0)
            {
                double wrapMin = double.MaxValue, wrapMax = double.MinValue;
                foreach (var c in corners)
                {
                    if (c is not { } sky)
                    {
                        continue;
                    }
                    var ra = sky.RA < 12.0 ? sky.RA + 24.0 : sky.RA;
                    wrapMin = Math.Min(wrapMin, ra);
                    wrapMax = Math.Max(wrapMax, ra);
                }
                minRA = wrapMin;
                maxRA = wrapMax;
            }

            // Compute grid spacing in sky units
            var spacing = GridSpacing(state, wcs);
            var spacingDecDeg = spacing.DecDegrees;
            var spacingRAhours = spacing.RaHours;

            var labelSize = FontSize * 0.85f;
            var labelPad = 3f;

            var raOnHorizEdges = Math.Abs(wcs.CD1_1) > Math.Abs(wcs.CD1_2);

            var cornerMargin = labelSize * 4f;

            var numSamples = 300;

            var edges = new (double X0, double Y0, double X1, double Y1, bool IsHorizontal)[]
            {
                (visLeft, visTop, visRight, visTop, true),       // top edge
                (visLeft, visBottom, visRight, visBottom, true),  // bottom edge
                (visLeft, visTop, visLeft, visBottom, false),     // left edge
                (visRight, visTop, visRight, visBottom, false),   // right edge
            };

            foreach (var (x0, y0, x1, y1, isHoriz) in edges)
            {
                var showRA = isHoriz == raOnHorizEdges;
                var showDec = isHoriz != raOnHorizEdges;
                var isFirstEdge = isHoriz ? (y0 <= visTop + 1) : (x0 <= visLeft + 1);

                var (edgeStartXd, edgeStartYd) = WcsAnnotationLayer.ImageToScreen(x0, y0, layout);
                var (edgeEndXd, edgeEndYd) = WcsAnnotationLayer.ImageToScreen(x1, y1, layout);
                var edgeStartX = (float)edgeStartXd;
                var edgeStartY = (float)edgeStartYd;
                var edgeEndX = (float)edgeEndXd;
                var edgeEndY = (float)edgeEndYd;

                double prevRA = double.NaN, prevDec = double.NaN;
                float prevScreenX = 0, prevScreenY = 0;

                for (int i = 0; i <= numSamples; i++)
                {
                    var t = (double)i / numSamples;
                    var px = x0 + (x1 - x0) * t;
                    var py = y0 + (y1 - y0) * t;
                    var sky = wcs.PixelToSky(px, py);
                    if (sky is not { } s)
                    {
                        prevRA = double.NaN;
                        prevDec = double.NaN;
                        continue;
                    }

                    var (screenXd, screenYd) = WcsAnnotationLayer.ImageToScreen(px, py, layout);
                    var screenX = (float)screenXd;
                    var screenY = (float)screenYd;

                    if (!double.IsNaN(prevRA))
                    {
                        // RA crossings (skip wraparound jumps)
                        if (showRA && Math.Abs(s.RA - prevRA) < 12.0)
                        {
                            var raLo = Math.Min(prevRA, s.RA);
                            var raHi = Math.Max(prevRA, s.RA);
                            var firstG = (int)Math.Ceiling(raLo / spacingRAhours);
                            var lastG = (int)Math.Floor(raHi / spacingRAhours);
                            for (var g = firstG; g <= lastG; g++)
                            {
                                var gridRA = g * spacingRAhours;
                                var frac = (gridRA - prevRA) / (s.RA - prevRA);
                                var lx = prevScreenX + (screenX - prevScreenX) * (float)frac;
                                var ly = prevScreenY + (screenY - prevScreenY) * (float)frac;

                                var distToStart = MathF.Abs(isHoriz ? lx - edgeStartX : ly - edgeStartY);
                                var distToEnd = MathF.Abs(isHoriz ? lx - edgeEndX : ly - edgeEndY);
                                if (distToStart < cornerMargin || distToEnd < cornerMargin)
                                {
                                    continue;
                                }

                                var normalizedRA = gridRA % 24.0;
                                if (normalizedRA < 0) normalizedRA += 24.0;
                                var raLabel = spacing.RaLabel(normalizedRA);
                                PlaceEdgeLabel(raLabel, false, lx, ly, labelSize, labelPad, isHoriz, isFirstEdge, written);
                            }
                        }

                        // Dec crossings
                        if (showDec)
                        {
                            var decLo = Math.Min(prevDec, s.Dec);
                            var decHi = Math.Max(prevDec, s.Dec);
                            var firstG = (int)Math.Ceiling(decLo / spacingDecDeg);
                            var lastG = (int)Math.Floor(decHi / spacingDecDeg);
                            for (var g = firstG; g <= lastG; g++)
                            {
                                var gridDec = g * spacingDecDeg;
                                var frac = (gridDec - prevDec) / (s.Dec - prevDec);
                                var lx = prevScreenX + (screenX - prevScreenX) * (float)frac;
                                var ly = prevScreenY + (screenY - prevScreenY) * (float)frac;

                                var distToStart = MathF.Abs(isHoriz ? lx - edgeStartX : ly - edgeStartY);
                                var distToEnd = MathF.Abs(isHoriz ? lx - edgeEndX : ly - edgeEndY);
                                if (distToStart < cornerMargin || distToEnd < cornerMargin)
                                {
                                    continue;
                                }

                                var decLabel = spacing.DecLabel(gridDec);
                                PlaceEdgeLabel(decLabel, true, lx, ly, labelSize, labelPad, isHoriz, isFirstEdge, written);
                            }
                        }
                    }

                    prevRA = s.RA;
                    prevDec = s.Dec;
                    prevScreenX = screenX;
                    prevScreenY = screenY;
                }
            }
        }

        /// <summary>
        /// The solution the coordinate grid is drawn in: the frame's tangent plane (reference pixel and CD matrix), which is all
        /// the grid shader is given. A backend that draws the lines from a solution with a distortion polynomial owes the labels
        /// the same one.
        /// </summary>
        internal static WCS GridWcs(in WCS wcs) => wcs with { SipOrder = 0 };

        /// <summary>One grid label as placed: its text, which axis it names, the screen point where its grid line leaves the picture, and the box it is drawn in.</summary>
        internal readonly record struct GridLabelPlacement(string Text, bool IsDec, float LineX, float LineY, RectF32 Box);

        /// <summary>The labels of the last <see cref="RenderGridLabels"/>, so a test reads where they sit rather than reading pixels.</summary>
        internal List<GridLabelPlacement> GridLabelPlacements { get; } = [];

        private void PlaceEdgeLabel(string label, bool isDec, float lx, float ly, float labelSize, float labelPad,
            bool isHoriz, bool isFirstEdge, List<RectF32> written)
        {
            var lineOffset = labelPad + 2f;
            var width = MeasureText(label, labelSize);
            float labelX, labelY;
            if (isHoriz)
            {
                labelX = isFirstEdge ? lx + lineOffset : lx - width - lineOffset;
                labelY = isFirstEdge ? ly + labelPad : ly - labelSize - labelPad;
            }
            else
            {
                labelX = isFirstEdge ? lx + labelPad : lx - width - labelPad;
                labelY = isFirstEdge ? ly + lineOffset : ly - labelSize - lineOffset;
            }

            // One that would run into another is left out: an edge that passes close by a pole is crossed by a meridian every few pixels. And a line that leaves the picture
            // right at a sample of the edge is found from both sides of it, which wrote its label twice, in bold.
            var box = new RectF32(labelX, labelY, width, labelSize);
            foreach (var other in written)
            {
                if (WcsAnnotationLayer.LiesOver(box, other, gap: 2 * labelPad))
                {
                    return;
                }
            }

            written.Add(box);
            GridLabelPlacements.Add(new GridLabelPlacement(label, isDec, lx, ly, box));
            DrawText(label, labelX, labelY, labelSize, MapColors.PhotoGridLabel);
        }

        // -----------------------------------------------------------------------
        // Object Overlays
        // -----------------------------------------------------------------------

        /// <summary>
        /// One catalogued object as the overlay DREW it last frame: where its marker is, what shape
        /// the marker has, and the box its label occupies when something gave it one.
        /// </summary>
        /// <param name="NamedByRing">
        /// True when <paramref name="LabelBox"/> is the selection ring's name rather than a label the
        /// overlay's own pass placed -- which is the SELECTED object's case, and only if the overlay
        /// really did leave it out: the placement outcome is consulted first, so an overlay that went
        /// on labelling the selected object reports that, box and all.
        /// </param>
        internal readonly record struct DrawnOverlayObject(
            CatalogIndex Index,
            float ScreenX,
            float ScreenY,
            OverlayMarker Marker,
            (float X, float Y, float W, float H)? LabelBox,
            bool NamedByRing);

        /// <summary>
        /// What the object overlay drew last frame, in screen pixels -- empty whenever it did not draw.
        /// </summary>
        /// <remarks>
        /// <para><b>This is what a tap resolves against first.</b> A label is drawn BESIDE its marker,
        /// usually further from the object's centre than the click tolerance reaches, and the resolver
        /// used to know nothing about it: a tap on the letters answered with whichever catalogue CENTRE
        /// was nearest them. Measured on the 10P master's seven ellipse-marked galaxies, a tap on the
        /// label selected a neighbour three times and nothing once -- a tap on "NGC 7201" selected the
        /// star NGC 7202, whose circular ring then sat beside the galaxy's ellipse, which is what
        /// "the ring is a circle and it is off-centre" was. Recording where things were drawn is the
        /// only way to answer "what did I click on" with what was on the screen.</para>
        /// <para>Written by the render pass and read by the input pass on the SAME thread (both hosts
        /// dispatch input from the thread that renders), so a plain field suffices. Cleared whenever
        /// the overlay is not drawn, so a label from the last frame it was ON can never be hit after
        /// it is switched off: a hidden widget consumes no input.</para>
        /// </remarks>
        private ImmutableArray<DrawnOverlayObject> _drawnOverlayObjects = ImmutableArray<DrawnOverlayObject>.Empty;

        /// <summary>Test seam: what the overlay drew last frame. See <see cref="_drawnOverlayObjects"/>.</summary>
        internal ImmutableArray<DrawnOverlayObject> DrawnOverlayObjects => _drawnOverlayObjects;

        /// <summary>
        /// Draws the catalogue markers and their labels, and records where each landed.
        /// </summary>
        /// <param name="selectionRing">
        /// The selection ring this frame, if any: its object's own label is left OUT of the label
        /// pass and the ring's name box is reserved instead. The ring names the object, in the accent
        /// colour, and a second copy of the name drawn by the overlay landed on the first -- that is
        /// what "the text is mangled" was. Reserving the box is what keeps a NEIGHBOUR's label off the
        /// ring's name too: the ring is drawn after this pass and cannot dodge.
        /// </param>
        /// <param name="confineToFrame">Whether to draw only what lands ON the photograph. Set while
        /// the sky is behind it, because the map is then drawing the same catalogue everywhere else
        /// and this overlay reaches past the frame edge -- the band where both would draw is exactly
        /// the band that produced two stacked labels per object.</param>
        /// <param name="onlyWithPicture">Passed through to the gather, for the same reason
        /// <paramref name="showDarkNebulae"/> is: this overlay is a producer the palette's rows drive,
        /// so a row that reaches the sky around the photograph but not the photograph would leave the
        /// objects it filtered still marked and labelled on the frame.</param>
        /// <param name="showDarkNebulae">Passed through to the gather; false while the sky map's own
        /// [D] row is off, so one row switches them off everywhere rather than only outside.</param>
        private void RenderOverlays(ViewerState state, WCS wcs, ICelestialObjectDB db,
            SelectionRingGeometry? selectionRing, bool confineToFrame = false, bool showDarkNebulae = true,
            bool onlyWithPicture = false)
        {
            _drawnOverlayObjects = ImmutableArray<DrawnOverlayObject>.Empty;

            if (string.IsNullOrEmpty(FontPath) || ImageWidth <= 0 || ImageHeight <= 0)
            {
                return;
            }

            var layout = CurrentViewportLayout(state);

            var items = OverlayEngine.ComputeOverlays(layout, wcs, db, MeasureText, BaseFontSize,
                showDarkNebulae, onlyWithPicture);

            // The split is by the marker's CENTRE, not by clipping, so an object is drawn whole by
            // exactly one of the two producers -- a clip would cut markers in half at the frame edge
            // and leave the other half to a producer drawing at a slightly different size.
            if (confineToFrame && items.Count > 0)
            {
                var frame = _placement;
                var kept = new List<OverlayItem>(items.Count);
                foreach (var item in items)
                {
                    if (item.ScreenX >= frame.OffsetX && item.ScreenX <= frame.OffsetX + frame.DrawW
                        && item.ScreenY >= frame.OffsetY && item.ScreenY <= frame.OffsetY + frame.DrawH)
                    {
                        kept.Add(item);
                    }
                }

                items = kept;
            }

            if (items.Count == 0)
            {
                return;
            }

            var labelSize = FontSize * 0.85f;
            var labelPad = 4f;

            // Draw markers first (brightest-first order is preserved by the engine)
            const float MarkerStrokePx = 1.5f;
            foreach (var item in items)
            {
                var color = MapColors.Of(item.ObjectType);
                var marker = item.Marker;
                switch (marker.Kind)
                {
                    case OverlayMarkerKind.Ellipse:
                        // The selected object's own ellipse is not drawn here: the selection ring IS
                        // that ellipse, in the accent at SelectionStrokePx, drawn after this pass. Two
                        // outlines a few percent apart read as a double outline, not as a selection.
                        if (selectionRing is { Pair: false, Index: { } selectedShaped } && item.Index == selectedShaped)
                        {
                            break;
                        }

                        // A ring the whole pane sits inside is invisible and costs a full-pane pass.
                        if (OverlayEngine.RingEnclosesRect(item.ScreenX, item.ScreenY,
                            MathF.Min(marker.SemiMajorPx, marker.SemiMinorPx) - MarkerStrokePx,
                            layout.AreaLeft, layout.AreaTop, layout.AreaWidth, layout.AreaHeight))
                        {
                            break;
                        }

                        DrawEllipseOverlay(item.ScreenX, item.ScreenY,
                            marker.SemiMajorPx, marker.SemiMinorPx, marker.AngleRad,
                            color, MarkerStrokePx);
                        break;
                    case OverlayMarkerKind.Cross:
                        DrawCrossOverlay(item.ScreenX, item.ScreenY, marker.ArmPx, color);
                        break;
                    case OverlayMarkerKind.Circle:
                        if (OverlayEngine.RingEnclosesRect(item.ScreenX, item.ScreenY, marker.RadiusPx - MarkerStrokePx,
                            layout.AreaLeft, layout.AreaTop, layout.AreaWidth, layout.AreaHeight))
                        {
                            break;
                        }

                        DrawEllipseOverlay(item.ScreenX, item.ScreenY,
                            marker.RadiusPx, marker.RadiusPx, 0f,
                            MapColors.Of(item.ObjectType, isPinned: false, 0.9f), MarkerStrokePx);
                        break;
                }
            }

            IReadOnlyList<OverlayItem> toLabel = items;
            IReadOnlyList<(float X, float Y, float W, float H)>? reserved = null;
            if (selectionRing is { Index: { } selectedIndex } ring)
            {
                var others = new List<OverlayItem>(items.Count);
                foreach (var item in items)
                {
                    if (item.Index != selectedIndex)
                    {
                        others.Add(item);
                    }
                }
                toLabel = others;
                reserved = [ring.LabelBox];
            }

            // Label placement + collision avoidance is shared with the sky map object
            // overlay (see OverlayEngine.PlaceLabels).
            var lineH = labelSize * 1.2f;
            var placed = new Dictionary<OverlayItem, PlacedLabel>();
            OverlayEngine.PlaceLabels(toLabel, labelSize, labelPad, MeasureText,
                label =>
                {
                    DrawOverlayLabelLines(label.Item.LabelLines, label.X, label.Y, lineH, labelSize, MapColors.Of(label.Item.ObjectType));
                    placed[label.Item] = label;
                },
                reservedRegions: reserved);

            var drawn = ImmutableArray.CreateBuilder<DrawnOverlayObject>(items.Count);
            foreach (var item in items)
            {
                (float X, float Y, float W, float H)? box = null;
                var namedByRing = false;
                if (placed.TryGetValue(item, out var label))
                {
                    box = (label.X, label.Y, label.Width, label.Height);
                }
                else if (selectionRing is { } sel && sel.Index == item.Index)
                {
                    // The ring's name IS this object's label this frame, so that is its box.
                    box = sel.LabelBox;
                    namedByRing = true;
                }
                drawn.Add(new DrawnOverlayObject(item.Index, item.ScreenX, item.ScreenY, item.Marker, box, namedByRing));
            }
            _drawnOverlayObjects = drawn.MoveToImmutable();
        }

        /// <summary>
        /// Where the names of the <see cref="Annotation"/> are written, a box for each of its markers, of its rings and of its lines (an empty one where it has none), and all
        /// that there are in one list: none over another, and none past the pane's edge while another side of it has room. The markers' are placed first, since they say which
        /// pole it is, then the rings', which say how wide it is, and last those at the end of a line.
        /// </summary>
        internal (ImmutableArray<RectF32> Markers, ImmutableArray<RectF32> Rings, ImmutableArray<RectF32> Arrows, List<RectF32> Written) AnnotationNames(ViewerState state, WCS wcs)
        {
            var written = new List<RectF32>();
            if (Annotation.IsEmpty)
            {
                return ([], [], [], written);
            }

            var layout = CurrentViewportLayout(state);
            var pane = _layout.ImageArea;
            var markers = ImmutableArray.CreateBuilder<RectF32>();
            foreach (var marker in Annotation.Markers.IsDefault ? [] : Annotation.Markers)
            {
                markers.Add(marker.Label is { Length: > 0 } label && WcsAnnotationLayer.ProjectMarker(marker, wcs, layout) is { } placement
                    ? Written(WcsAnnotationLayer.PlaceMarkerLabel(placement, marker.SizePx, WidthOf(label), AnnotationNameSize, AnnotationNamePad, pane, written))
                    : default);
            }

            var rings = ImmutableArray.CreateBuilder<RectF32>();
            foreach (var ring in Annotation.Rings.IsDefault ? [] : Annotation.Rings)
            {
                rings.Add(ring.Label is { Length: > 0 } label && WcsAnnotationLayer.ProjectRing(ring, wcs, layout) is { RadiusScreenPx: >= 1f } placement
                    ? Written(WcsAnnotationLayer.PlaceRingLabel(placement, WidthOf(label), AnnotationNameSize, AnnotationNamePad, pane, written))
                    : default);
            }

            var arrows = ImmutableArray.CreateBuilder<RectF32>();
            foreach (var arrow in Annotation.Arrows.IsDefault ? [] : Annotation.Arrows)
            {
                // Beside the line's end, as a marker of no size is named. One that projects to a point is not drawn, so it has no name either.
                arrows.Add(arrow.Label is { Length: > 0 } label && WcsAnnotationLayer.ProjectArrow(arrow, wcs, layout) is { } placement && !IsPoint(placement)
                    ? Written(WcsAnnotationLayer.PlaceMarkerLabel(new MarkerPlacement(placement.EndScreenX, placement.EndScreenY, placement.IsEndOnScreen), 0f,
                        WidthOf(label), AnnotationNameSize, AnnotationNamePad, pane, written))
                    : default);
            }

            return (markers.ToImmutable(), rings.ToImmutable(), arrows.ToImmutable(), written);

            float WidthOf(string label) => MeasureText(label, AnnotationNameSize);

            RectF32 Written(RectF32 box)
            {
                written.Add(box);
                return box;
            }
        }

        /// <summary>A line whose two ends project to about the same pixel carries no direction, so neither it nor its name is drawn.</summary>
        private static bool IsPoint(in ArrowPlacement arrow)
        {
            var dx = arrow.EndScreenX - arrow.StartScreenX;
            var dy = arrow.EndScreenY - arrow.StartScreenY;
            return (dx * dx) + (dy * dy) < 1f;
        }

        private float AnnotationNameSize => FontSize * 0.85f;

        private const float AnnotationNamePad = 4f;

        /// <summary>
        /// Render the caller-supplied <see cref="WcsAnnotation"/> through the active
        /// WCS using the renderer's existing primitives. Generic; knows nothing
        /// about polar alignment, plate-solve verification, etc.; just iterates the
        /// annotation list, projects each item via <see cref="WcsAnnotationLayer"/>,
        /// dispatches to <see cref="DrawCrossOverlay"/> or
        /// <see cref="DrawEllipseOverlay"/>.
        /// </summary>
        private void RenderWcsAnnotation(ViewerState state, WCS wcs)
        {
            if (ImageWidth <= 0 || ImageHeight <= 0) return;

            var layout = CurrentViewportLayout(state);

            var labelSize = AnnotationNameSize;
            var (markerNames, ringNames, arrowNames, _) = AnnotationNames(state, wcs);

            // Rings drawn first so marker glyphs draw on top of them.
            if (!Annotation.Rings.IsDefaultOrEmpty)
            {
                for (var i = 0; i < ringNames.Length; i++)
                {
                    var ring = Annotation.Rings[i];
                    if (WcsAnnotationLayer.ProjectRing(ring, wcs, layout) is not { } placement) continue;
                    if (placement.RadiusScreenPx < 1f) continue;
                    DrawEllipseOverlay(placement.ScreenX, placement.ScreenY,
                        placement.RadiusScreenPx, placement.RadiusScreenPx, 0f,
                        ring.Color, thickness: 1.5f);
                    if (!string.IsNullOrEmpty(ring.Label))
                    {
                        DrawText(ring.Label, ringNames[i].X, ringNames[i].Y, labelSize, ring.Color);
                    }
                }
            }

            if (!Annotation.Markers.IsDefaultOrEmpty)
            {
                for (var i = 0; i < markerNames.Length; i++)
                {
                    var marker = Annotation.Markers[i];
                    if (WcsAnnotationLayer.ProjectMarker(marker, wcs, layout) is not { } placement) continue;

                    switch (marker.Glyph)
                    {
                        case SkyMarkerGlyph.Cross:
                            DrawCrossOverlay(placement.ScreenX, placement.ScreenY, marker.SizePx, marker.Color);
                            break;
                        case SkyMarkerGlyph.Dot:
                            DrawEllipseOverlay(placement.ScreenX, placement.ScreenY,
                                marker.SizePx, marker.SizePx, 0f, marker.Color, thickness: 0f);
                            break;
                        case SkyMarkerGlyph.Circle:
                            DrawEllipseOverlay(placement.ScreenX, placement.ScreenY,
                                marker.SizePx, marker.SizePx, 0f, marker.Color, thickness: 1.5f);
                            break;
                        case SkyMarkerGlyph.CircledCross:
                            DrawEllipseOverlay(placement.ScreenX, placement.ScreenY,
                                marker.SizePx, marker.SizePx, 0f, marker.Color, thickness: 1.5f);
                            DrawCrossOverlay(placement.ScreenX, placement.ScreenY, marker.SizePx * 0.6f, marker.Color);
                            break;
                    }

                    if (!string.IsNullOrEmpty(marker.Label))
                    {
                        DrawText(marker.Label, markerNames[i].X, markerNames[i].Y, labelSize, marker.Color);
                    }
                }
            }

            if (!Annotation.Arrows.IsDefaultOrEmpty)
            {
                for (var i = 0; i < arrowNames.Length; i++)
                {
                    var arrow = Annotation.Arrows[i];
                    if (WcsAnnotationLayer.ProjectArrow(arrow, wcs, layout) is not { } placement) continue;

                    var dx = placement.EndScreenX - placement.StartScreenX;
                    var dy = placement.EndScreenY - placement.StartScreenY;
                    var len = MathF.Sqrt(dx * dx + dy * dy);
                    if (IsPoint(placement)) continue;

                    DrawLineOverlay(placement.StartScreenX, placement.StartScreenY,
                        placement.EndScreenX, placement.EndScreenY,
                        arrow.Color, arrow.ThicknessPx);

                    // HeadSizePx <= 0 -> bare line segment, no arrowhead.
                    // Used by the polar-align cross meridians (4 radial line
                    // segments from refracted pole to outer ring).
                    if (arrow.HeadSizePx > 0f)
                    {
                        // Two-segment arrowhead: angle off the shaft direction at
                        // the head endpoint. 30deg legs match SharpCap's look.
                        var headLen = arrow.HeadSizePx;
                        var ux = dx / len;
                        var uy = dy / len;
                        const float headAngle = 0.5236f; // 30 degrees in radians
                        var ca = MathF.Cos(headAngle);
                        var sa = MathF.Sin(headAngle);
                        // Two unit vectors rotated +/-headAngle from the *reverse*
                        // shaft direction; scale by head length to produce the
                        // two head-leg endpoints.
                        var leg1X = placement.EndScreenX - headLen * (ca * ux - sa * uy);
                        var leg1Y = placement.EndScreenY - headLen * (sa * ux + ca * uy);
                        var leg2X = placement.EndScreenX - headLen * (ca * ux + sa * uy);
                        var leg2Y = placement.EndScreenY - headLen * (-sa * ux + ca * uy);
                        DrawLineOverlay(placement.EndScreenX, placement.EndScreenY, leg1X, leg1Y, arrow.Color, arrow.ThicknessPx);
                        DrawLineOverlay(placement.EndScreenX, placement.EndScreenY, leg2X, leg2Y, arrow.Color, arrow.ThicknessPx);
                    }

                    if (!string.IsNullOrEmpty(arrow.Label))
                    {
                        DrawText(arrow.Label, arrowNames[i].X, arrowNames[i].Y, labelSize, arrow.Color);
                    }
                }
            }
        }

        private void DrawOverlayLabelLines(IReadOnlyList<string> lines, float x, float y, float lineH, float fontSize, RGBAColor32 color)
        {
            // First line full intensity; continuation lines dimmed. Dim by scaling
            // the RGB toward black (the original behaviour) rather than via alpha.
            const float dim = SkyMapColors.FurtherLinesFade;
            var further = MapColors.FurtherLines ?? RGBAColor32.FromFloat(color.RedF * dim, color.GreenF * dim, color.BlueF * dim, 1f);
            for (int li = 0; li < lines.Count; li++)
            {
                DrawText(lines[li], x, y + li * lineH, fontSize, li == 0 ? color : further);
            }
        }

        /// <summary>
        /// Rings the SELECTED object and names it, at whatever rung of the context ladder the viewer
        /// is on.
        /// </summary>
        /// <remarks>
        /// <para><b>Independent of <see cref="ViewerState.ShowOverlays"/> on purpose.</b> The resolver
        /// behind a selection needs only a WCS and the catalogue, so an object can be selected with the
        /// overlay off -- and a selection that answers a click by drawing nothing is indistinguishable
        /// from a click that missed. The NAME is drawn beside the ring for the same reason: with the
        /// overlay off there is no label anywhere else, and a bare ring says "something" rather than
        /// "tau PsA".</para>
        /// <para><b>Two rings rather than one, and the accent colour rather than a marker colour.</b>
        /// A single ring in a marker's own palette is a marker; the pair plus the theme's
        /// <see cref="UiPalette.Accent"/> cannot be mistaken for one. Accent, not a literal, so Night
        /// mode gets a ring with no blue in it instead of a cyan one on a red-on-black sky.</para>
        /// <para>Drawn from the OBJECT's coordinates through the same
        /// <see cref="ViewportLayout"/> the markers use, so the ring lands on the marker rather than
        /// beside it -- and it is the object's position, never the click's, so it stays put when the
        /// pointer moves on.</para>
        /// <para><b>Solved before the overlay pass and drawn after it.</b> The geometry is one
        /// <see cref="SolveSelectionRing"/> per frame: the overlay needs the name's box first, to keep
        /// every label off it and to leave the selected object's own label out, while the ring itself
        /// has to be drawn LAST so it sits over that object's marker rather than under it.</para>
        /// </remarks>
        /// <summary>
        /// The hover wash: the object's ring, filled. A shaped object lights as its own ellipse, a
        /// star or a shapeless entry as the disc its circle pair encloses.
        /// </summary>
        private void RenderHoverWash(in SelectionRingGeometry ring)
        {
            var semiMajor = ring.Pair ? ring.OuterMajor : ring.InnerMajor;
            var semiMinor = ring.Pair ? ring.OuterMinor : ring.InnerMinor;
            FillEllipseOverlay(ring.ScreenX, ring.ScreenY, semiMajor, semiMinor, ring.AngleRad, MapColors.Hover);
        }

        private void RenderSelectedStar(ViewerState state, ImagedStar star)
        {
            var layout = CurrentViewportLayout(state);
            var (sx, sy) = WcsAnnotationLayer.ImageToScreen(star.XCentroid, star.YCentroid, layout);
            var accent = ViewerTheme.Palette.Accent;
            var inner = 9f * DpiScale;
            var outer = inner + (3f * DpiScale);
            DrawEllipseOverlay((float)sx, (float)sy, inner, inner, 0f, accent, 1.5f);
            DrawEllipseOverlay((float)sx, (float)sy, outer, outer, 0f, accent, 1.5f);
        }

        private void RenderSelectionHighlight(in SelectionRingGeometry ring)
        {
            var accent = ViewerTheme.Palette.Accent;

            if (ring.Pair)
            {
                DrawEllipseOverlay(ring.ScreenX, ring.ScreenY, ring.InnerMajor, ring.InnerMinor, ring.AngleRad, accent, 1.5f);
                DrawEllipseOverlay(ring.ScreenX, ring.ScreenY, ring.OuterMajor, ring.OuterMinor, ring.AngleRad, accent, 1.5f);
            }
            else
            {
                DrawEllipseOverlay(ring.ScreenX, ring.ScreenY, ring.InnerMajor, ring.InnerMinor, ring.AngleRad, accent,
                    OverlayEngine.SelectionStrokePx);
            }

            if (!ring.NameDrawnByMap && !string.IsNullOrEmpty(FontPath))
            {
                DrawText(ring.Name, ring.LabelBox.X, ring.LabelBox.Y, FontSize * 0.85f, accent);
            }
        }

        /// <summary>
        /// The selection ring and its name, placed for this frame.
        /// </summary>
        /// <remarks>
        /// <see cref="Index"/> is the selected object's catalogue identity, so the overlay pass can tell
        /// which of its items the ring stands in for; a selection built without one (the panel's
        /// position-only payloads) simply has no label to step aside. <see cref="LabelBox"/> is in the
        /// overlay's own box vocabulary (top-left, width, height) because that is what it is reserved
        /// and hit-tested as.
        /// </remarks>
        private readonly record struct SelectionRingGeometry(
            CatalogIndex? Index,
            float ScreenX,
            float ScreenY,
            float InnerMajor,
            float InnerMinor,
            float OuterMajor,
            float OuterMinor,
            float AngleRad,
            bool Pair,
            bool NameDrawnByMap,
            string Name,
            (float X, float Y, float W, float H) LabelBox);


        /// <summary>
        /// Where the selection ring and its name land this frame, or null when there is no selection
        /// or it does not project.
        /// </summary>
        /// <remarks>
        /// An extended object is ringed by its OWN outline, one ring stroked
        /// <see cref="OverlayEngine.SelectionStrokePx"/> that stands in for the overlay's marker
        /// rather than sitting beside it; only a star or a shapeless entry falls back to the circle
        /// pair, which is the atlas's rule and now this one's. The name sits to the right of the
        /// ring's widest point on the screen's X axis, which for a rotated ellipse is neither
        /// semi-axis but the projection of both.
        /// <para><b>Placed by whoever owns the object.</b> Inside the picture the ring is
        /// projected through the frame's WCS, the one mapping every WCS-drawn thing uses, so it lands
        /// on the object's marker and on its light. Past the picture's edge, or beyond five degrees,
        /// while the sky map is painted behind the frame, the map places it
        /// (<see cref="SkyMapTab{TSurface}.TryPlaceSelectionForHost"/>), since it draws the marker there with a rigid view
        /// that cannot follow the frame's distortion (#1994). Beyond five degrees a gnomonic solution fitted to one field says nothing about a point thirty degrees from it,
        /// which put NGC 7320's ring 330 px from where the map had drawn the galaxy.</para>
        /// </remarks>
        private SelectionRingGeometry? SolveSelectionRing(ViewerState state, WCS wcs)
            => state.SelectedObject is { } selection ? SolveObjectRing(in selection, state, wcs) : null;

        /// <summary>
        /// The ring for ANY object payload: the selection's, stroked, and the hover's, filled as the
        /// wash. One solver, so the wash under the pointer is exactly the ring a click there would draw.
        /// </summary>
        private SelectionRingGeometry? SolveObjectRing(in SkyMapInfoPanelData selection, ViewerState state, WCS wcs)
        {
            if (ImageWidth <= 0 || ImageHeight <= 0)
            {
                return null;
            }

            var layout = CurrentViewportLayout(state);

            float screenX, screenY;
            (float SemiMajor, float SemiMinor, float AngleRad, float HalfWidth)? ellipse;
            var nameDrawnByMap = false;

            var framePx = wcs.SkyToPixel(selection.RA, selection.Dec);
            // The map draws the marker of every object OUTSIDE the picture, through its own rigid view,
            // which cannot follow a plate solution's distortion. The ring goes where that marker is
            // (#1994), so past the picture's edge there is one transform, the map's.
            var beyondFrame = framePx is not { } fp
                || !(SkyBackdropView.TangentAngleDeg(in wcs, fp.X, fp.Y) <= MaxOffFrameClickAngleDeg)
                || (PaintedSkyBackdrop is not null
                    && (fp.X < -0.5 || fp.Y < -0.5 || fp.X > ImageWidth - 0.5 || fp.Y > ImageHeight - 0.5));
            if (beyondFrame && PaintedSkyBackdrop is { } sky)
            {
                // The map's object, the map's projection: see the remarks.
                if (!sky.TryPlaceSelectionForHost(in selection, out screenX, out screenY, out var u, out var v))
                {
                    return null;
                }

                ellipse = u == default && v == default ? null : MapSolvedEllipse(u, v);

                // The map draws this object's label in this widget's accent (HostSelection), so the
                // ring adds no name of its own: one name, not two.
                nameDrawnByMap = true;
            }
            else if (framePx is { } px)
            {
                // Through the one mapping every WCS-drawn thing uses, so the ring lands on the object's
                // marker AND on the object's light -- the second is what the test measures.
                var (sx, sy) = WcsAnnotationLayer.ImageToScreen(px.X, px.Y, layout);
                screenX = (float)sx;
                screenY = (float)sy;
                ellipse = TrySolveSelectionEllipse(in selection, in wcs, in layout);
            }
            else
            {
                return null;
            }

            float innerMajor, innerMinor, outerMajor, outerMinor, angleRad, halfWidth;
            bool pair;
            if (ellipse is { } solved)
            {
                (innerMajor, innerMinor, angleRad, halfWidth) = solved;
                outerMajor = innerMajor;
                outerMinor = innerMinor;
                pair = false;
            }
            else
            {
                // The two concentric circles a shapeless selection gets.
                innerMajor = innerMinor = 9f * DpiScale;
                outerMajor = outerMinor = innerMajor + (3f * DpiScale);
                angleRad = 0f;
                halfWidth = outerMajor;
                pair = true;
            }

            var labelSize = FontSize * 0.85f;
            var labelBox = (
                X: screenX + halfWidth + (4f * DpiScale),
                Y: screenY - (FontSize * 0.5f),
                W: MeasureText(selection.Name, labelSize),
                H: labelSize * 1.2f);

            return new SelectionRingGeometry(
                selection.Index, screenX, screenY,
                innerMajor, innerMinor, outerMajor, outerMinor, angleRad, pair, nameDrawnByMap,
                selection.Name, labelBox);
        }

        /// <summary>
        /// The selection's ring as the object's OWN projected ellipse -- true axis ratio, true
        /// position angle -- or null for anything the catalogue gives no usable shape for, which
        /// then takes the circle pair.
        /// </summary>
        /// <returns>
        /// The ring's semi-axes, its screen angle, and its half-width on the screen's X axis including
        /// the stroke's outer half, which is what the name has to clear.
        /// </returns>
        /// <remarks>
        /// <para><b>Every input is the one the [O] overlay already uses for the same object</b> --
        /// <see cref="OverlayEngine.ChooseMarkerKind"/>, the same arcmin-to-pixel conversion off
        /// <see cref="WCS.PixelScaleArcsec"/>, and <see cref="OverlayEngine.ComputeScreenPA"/> for
        /// the angle. That is what makes the ring sit concentric with the outline the overlay draws
        /// underneath it instead of merely near it, and it is why the shape is not re-derived from
        /// the CD matrix here: the overlay probes the WCS and so does this.</para>
        /// <para><b>The classifier gate is load-bearing, not defensive.</b> A star can carry a stray
        /// or cross-linked shape -- Antares sits inside the rho Ophiuchi dark-cloud complex -- and
        /// must still ring as a star rather than acquire a nebula's ellipse. Asking the same
        /// classifier the overlay markers ask is what keeps the two answers the same one.</para>
        /// <para><b>One ring, not the circle pair.</b> It used to be a pair with the outer a UNIFORM
        /// scale of the inner (a constant pixel offset rounds an edge-on galaxy off, the failure
        /// <see cref="OverlayEngine.EllipseLegibilityScale"/> exists to prevent at the small end), and
        /// that is exactly why it could not work: see <see cref="OverlayEngine.SelectionStrokePx"/>.</para>
        /// </remarks>
        private (float SemiMajor, float SemiMinor, float AngleRad, float HalfWidth)?
            TrySolveSelectionEllipse(in SkyMapInfoPanelData selection, in WCS wcs, in ViewportLayout layout)
        {
            if (selection.Shape is not { } shape
                || OverlayEngine.ChooseMarkerKind(selection.ObjType, hasShape: true)
                    != OverlayMarkerKind.Ellipse)
            {
                return null;
            }

            var majorArcmin = (double)shape.MajorAxis;
            if (double.IsNaN(majorArcmin) || majorArcmin <= 0.0)
            {
                return null;
            }

            // A catalogue entry with a major axis and no minor one is round, not degenerate.
            var minorArcmin = (double)shape.MinorAxis;
            var effectiveMinor = double.IsNaN(minorArcmin) || minorArcmin <= 0.0 ? majorArcmin : minorArcmin;

            var pixelScaleArcsec = wcs.PixelScaleArcsec;
            if (!double.IsFinite(pixelScaleArcsec) || pixelScaleArcsec <= 0.0)
            {
                return null;
            }

            var arcminToPixels = layout.Zoom / (pixelScaleArcsec / 60.0);
            var semiMajorPx = (float)(majorArcmin * 0.5 * arcminToPixels);
            var semiMinorPx = (float)(effectiveMinor * 0.5 * arcminToPixels);
            if (!float.IsFinite(semiMajorPx) || semiMajorPx <= 0f)
            {
                return null;
            }

            // Grows a too-small ellipse to a legibility floor and holds the slack that keeps the ring
            // outside the overlay's own outline -- one uniform factor, so the ratio is untouched.
            var inflate = OverlayEngine.EllipseLegibilityScale(
                semiMajorPx,
                OverlayEngine.SelectionMinSemiMajorPx * DpiScale,
                minScale: 1f);
            semiMajorPx *= inflate;
            semiMinorPx *= inflate;

            var angleRad = OverlayEngine.ComputeScreenPA(wcs, selection.RA, selection.Dec, shape.PositionAngle);

            return (semiMajorPx, semiMinorPx, angleRad, RingHalfWidth(semiMajorPx, semiMinorPx, angleRad));
        }

        /// <summary>
        /// The ring's half-width on the screen's X axis, which for a rotated ellipse is neither
        /// semi-axis but the projection of both, plus the stroke's outer half: what the name clears.
        /// </summary>
        private float RingHalfWidth(float semiMajorPx, float semiMinorPx, float angleRad)
        {
            var (sin, cos) = MathF.SinCos(angleRad);
            var halfStroke = OverlayEngine.SelectionStrokePx * 0.5f * DpiScale;
            var halfWidth = MathF.Sqrt(
                (semiMajorPx * cos * (semiMajorPx * cos)) + (semiMinorPx * sin * (semiMinorPx * sin)));
            return (float.IsFinite(halfWidth) ? halfWidth : semiMajorPx) + halfStroke;
        }

        /// <summary>
        /// A ring the MAP solved, as semi-axis VECTORS in screen pixels, in this class's terms: the
        /// major axis lies along <c>u</c>, as <see cref="OverlayEngine.EllipseAxes"/> lays it.
        /// </summary>
        private (float SemiMajor, float SemiMinor, float AngleRad, float HalfWidth) MapSolvedEllipse(
            (float X, float Y) u, (float X, float Y) v)
        {
            var semiMajor = MathF.Sqrt((u.X * u.X) + (u.Y * u.Y));
            var semiMinor = MathF.Sqrt((v.X * v.X) + (v.Y * v.Y));
            var angleRad = MathF.Atan2(u.Y, u.X);
            return (semiMajor, semiMinor, angleRad, RingHalfWidth(semiMajor, semiMinor, angleRad));
        }
    }
}

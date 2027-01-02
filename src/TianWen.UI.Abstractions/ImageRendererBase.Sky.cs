using System;
using System.Collections.Generic;
using DIR.Lib;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// The sky the photograph came from, drawn behind it -- the top rung of the context ladder
    /// (<see cref="ViewerOverlayLevel.Sky"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The map is HOSTED, not reimplemented.</b> <see cref="SkyMapTab{TSurface}"/> already draws the
    /// star field, the constellations, the milky way, the planets, the comets and the horizon, and it
    /// is renderer-agnostic, so the viewer supplies one and points it at the frame. Drawing any of
    /// that a second time here would be the twin the annotated export deliberately avoided
    /// (docs/plans/viewer-prerelease-fixes.md, P22) -- a second path that drifts from the first with
    /// nothing failing when it does.
    /// </para>
    /// <para>
    /// <b>Two passes, because the palette has to outrank the picture.</b> The sky is drawn first, under
    /// the image quad; the palette floats above everything. They are the two halves of one frame the
    /// map opened, so the sky pass must come first and both must run or neither.
    /// </para>
    /// </remarks>
    public abstract partial class ImageRendererBase<TSurface>
    {
        /// <summary>
        /// The sky map this viewer draws behind the frame, supplied by the host. Null in a host that
        /// wired none -- the CPU export surface, the GUI's embedded preview panes -- and then the top
        /// rung of the ladder simply has nothing extra to show.
        /// </summary>
        /// <remarks>
        /// The host also owns its lifetime and its GPU resources; this class only points it and asks
        /// it to draw. Set <see cref="SkyMapState.ViewDrivenExternally"/> on its state when attaching,
        /// which is what stops the map homing on the site and rolling back to north under the frame.
        /// </remarks>
        public SkyMapTab<TSurface>? SkyBackdrop
        {
            get => _skyBackdrop;
            set
            {
                _skyBackdrop = value;
                // The composition is STATED, once, here: the map's labels are registered on the map, and
                // nothing asking only this widget would ever find them. Empty when there is no backdrop,
                // which is what makes a host that wired none behave exactly as before.
                _children = value is null ? [] : [value];
                ShareUiContext(value is null ? [] : [value]);

                if (value is not null)
                {
                    // Start the palette BELOW the histogram. Both float against the pane's top right,
                    // so the map's own default (a margin from the top, which is right in a host whose
                    // corner is empty) lands the panel squarely on top of it. Derived from the
                    // histogram's own metrics rather than guessed, and only a DEFAULT: it is the
                    // palette's stored offset, so the first drag replaces it and nothing here fights
                    // the user afterwards.
                    value.State.LayerPalette.OffsetAlong =
                        BaseHistogramMargin + BaseHistogramHeight + FloatingPalette.Margin;

                    // The map's label regions win the hit test over this widget's press, so a tap on
                    // one has to come back here as a selection rather than leave as a signal nothing
                    // in this host subscribes to. The point is the object's own screen position, so
                    // it resolves exactly as a tap on the marker would; a name says which object it is.
                    value.HostSelectAt = (x, y, named) =>
                    {
                        if (_state is { } current
                            && (named is { } index && LoadedCatalog is { } db && db.TryLookupByIndex(index, out var obj)
                                ? TrySelect(current, obj, index)
                                : TrySelectObjectAt(current, x, y)))
                        {
                            current.NeedsRedraw = true;
                        }
                    };
                }
            }
        }

        private SkyMapTab<TSurface>? _skyBackdrop;
        private IReadOnlyList<PixelWidgetBase<TSurface>> _children = [];

        /// <inheritdoc/>
        /// <remarks>
        /// Gated on the map actually being DRAWN this frame, not merely attached. A widget keeps the
        /// regions it registered on its last paint, so a map that has stopped painting -- the ladder
        /// stepped off the sky rung, the frame lost its solution -- would go on answering hit tests
        /// for labels that are no longer on screen.
        /// </remarks>
        protected override IReadOnlyList<PixelWidgetBase<TSurface>> Children
            => SkyBackdropActive ? _children : [];

        /// <inheritdoc/>
        /// <remarks>
        /// The map, which paints UNDER everything this widget draws, so every query (a routed press, the hover
        /// highlight, a shortcut, <c>HitTest</c>, the cursor) asks this widget's own regions first. Its palette is not
        /// among its regions: this widget paints it as its own chrome (<see cref="RenderSkyPalette"/>), so a child
        /// drawn in two passes no longer needs one split to describe it (#1513). What the map registers is its labels,
        /// only where the photograph leaves them seen (<see cref="SkyMapState.OccludedByHost"/>), which the host turns
        /// back into a selection here (<see cref="SkyBackdrop"/>).
        /// </remarks>
        protected override int ChildrenUnderOwn => 1;

        /// <summary>The map, but only while it is on screen -- see the note on <see cref="Children"/>.</summary>
        private SkyMapTab<TSurface>? PaintedSkyBackdrop => SkyBackdropActive ? _skyBackdrop : null;

        /// <summary>
        /// What the sky map reads its catalog, site and instant from, supplied by the host. The viewer
        /// has no planner; this is a carrier, and the fields that matter are the object database, the
        /// site (for the horizon) and the planning date (the frame's own capture instant).
        /// </summary>
        public PlannerState? SkyPlannerState { get; set; }

        /// <summary>The clock the sky map runs on, supplied by the host.</summary>
        public ITimeProvider? SkyTimeProvider { get; set; }

        /// <summary>
        /// Whether the backdrop is switched on AND has everything it needs to draw: a map, a carrier
        /// with a catalog in it, a clock, and a frame with an astrometric solution to place.
        /// </summary>
        /// <remarks>
        /// The WCS requirement is what makes this honest rather than decorative: without one there is
        /// no answer to where the photograph is, and a sky drawn behind it would be a picture of the
        /// wrong part of the sky rather than a missing feature.
        /// </remarks>
        private bool SkyBackdropActive
            => _state is { ShowSkyBackdrop: true }
               && SkyBackdrop is not null
               && SkyTimeProvider is not null
               && SkyPlannerState is { ObjectDb: not null }
               && Findings.Wcs is { HasCDMatrix: true };

        /// <summary>
        /// Whether the coordinate grid spans the whole PANE rather than just the picture. The grid is
        /// dual-state: the same layer, on the same key, drawn frame-wide at the ladder's lower rungs
        /// and pane-wide the moment the sky is behind the frame -- which is the only arrangement in
        /// which a grid over a photograph AND a grid over the sky are one grid rather than two.
        /// </summary>
        /// <remarks>
        /// It is not a separate toggle and deliberately so: a second switch produced exactly the
        /// confusion it looks like it avoids -- turning "grid" off showed MORE grid, because the
        /// frame's fine one went away and the sky map's coarse one appeared behind it.
        /// </remarks>
        internal bool PaneWideGrid
            => SkyBackdropActive && _state is { ShowGrid: true }
               && _paneTangentAngleDeg <= PaneGridMaxTangentAngleDeg;

        /// <summary>
        /// How far the pane's furthest corner is from the frame's tangent point, in degrees, as of the
        /// last solve. <see cref="double.PositiveInfinity"/> until one has run, so the frame's grid is
        /// never chosen on an absent measurement -- the map's spherical grid is correct everywhere and
        /// is therefore the safe default of the two.
        /// </summary>
        private double _paneTangentAngleDeg = double.PositiveInfinity;

        /// <summary>
        /// How far from the frame's TANGENT POINT the pane may reach before the frame's own grid stops
        /// being the right one -- see <see cref="SkyBackdropView.MaxTangentAngleDeg"/> for why the
        /// measure is a distance from that point rather than a field of view.
        /// </summary>
        /// <remarks>
        /// <b>A frame's grid is drawn on its TANGENT PLANE, and a tangent plane is not the sky.</b>
        /// The shader deprojects gnomonically about the frame's reference, which is faithful near it
        /// and diverges as the square of the angle away -- under a percent at 10 degrees out, some
        /// seven at 30. Zoomed right out it stops being a grid at all: the meridians sweep PAST the
        /// celestial pole in broad arcs instead of converging on it, which is what a tangent plane
        /// does with a point 90 degrees from its centre. Past this bound the sky map's own grid takes
        /// over, and that one is drawn on the sphere and is correct everywhere -- coarser, because it
        /// is baked geometry, which is the right trade at constellation scale.
        /// </remarks>
        private const double PaneGridMaxTangentAngleDeg = 20.0;

        /// <summary>The map's grid flag as of the last frame, to tell which side moved the switch.</summary>
        private bool _lastSkyGridFlag;

        /// <summary>The map's object-overlay flag as of the last frame, for the same reason.</summary>
        private bool _lastSkyObjectsFlag;

        /// <summary>
        /// Whether the sky map wants another frame -- a star buffer that finished building off-thread,
        /// a milky-way texture that landed. Its palette's fade is no wish of the flag's (<see cref="SkyPaletteMovesIn"/>).
        /// </summary>
        /// <remarks>
        /// The map keeps its own redraw flag and the viewer keeps its own, and a host that gates on
        /// only one of them renders a frozen sky under a live image. Reading it CLEARS it, the same
        /// contract the viewer's own flag has with its frame loop. A map that is not on screen owes no
        /// frame: what it asked for stays asked, and is answered once it is drawn again.
        /// </remarks>
        public bool TakeSkyRedrawRequest()
        {
            if (PaintedSkyBackdrop is not { State.NeedsRedraw: true } tab)
            {
                return false;
            }

            tab.State.NeedsRedraw = false;
            return true;
        }

        /// <summary>
        /// When the sky map's layer palette next moves by itself: zero while it fades to its rest, which is a frame at every refresh for 0.4 s, and what is left of the wait
        /// before that. Null where it stands still, and where it is not on screen.
        /// </summary>
        /// <remarks>
        /// A standing reason, which no redraw flag can carry: the clear after a frame takes what that frame raised. The map says it in
        /// <see cref="SkyMapState.NeedsContinuousFrames"/>, which the GUI's window asks. Nobody asked it here, so in this window the palette stayed bright until something
        /// else was drawn and then stood at its rest at once.
        /// </remarks>
        public virtual TimeSpan? SkyPaletteMovesIn => PaintedSkyBackdrop is { LayerPaletteOnShow: true } sky ? sky.State.LayerPalette.NextFrameIn : null;

        /// <summary>
        /// Draws the sky behind the photograph, pointed at wherever the viewer has currently placed
        /// it. Called from the image pane's own paint, after the canvas ground and before the image
        /// quad. Returns whether it drew, which is what tells the palette pass there is a frame open.
        /// </summary>
        private bool RenderSkyBackdrop(ViewerState state, RectF32 area)
        {
            if (!SkyBackdropActive
                || SkyBackdrop is not { } tab
                || SkyPlannerState is not { } planner
                || SkyTimeProvider is not { } clock
                || Findings.Wcs is not { } wcs)
            {
                // Nothing is being composited over the map on this path, so it must not go on
                // holding a hole in its labels from the last frame that was.
                if (SkyBackdrop is { } idle)
                {
                    idle.State.OccludedByHost = null;
                    idle.State.HostSelection = null;
                }

                return false;
            }

            var p = _placement;
            if (SkyBackdropView.Solve(in wcs, area, p.OffsetX, p.OffsetY, p.Scale) is not { } solution)
            {
                return false;
            }

            SkyBackdropView.ApplyTo(tab.State, in solution);

            // The map names this widget's selection in this widget's colour, in its own label, so the
            // ring beside a map-placed selection draws no second name (SolveSelectionRing).
            tab.State.HostSelection = state.SelectedObject is { Index: { } selectedIndex }
                ? (selectedIndex, ViewerTheme.Palette.Accent)
                : null;

            // Which of the two grids is right depends on how far past the frame's reference the pane
            // reaches, so it is measured HERE, where the placement that decides it is in hand.
            _paneTangentAngleDeg = SkyBackdropView.MaxTangentAngleDeg(
                in wcs, area, p.OffsetX, p.OffsetY, p.Scale);
            ApplyFrameContext(planner);

            // ONE grid switch with two faces: the ladder and the G key write the viewer's flag, the
            // palette's Grid row writes the map's, and whichever moved since the last frame wins. The
            // palette has to keep the row -- it is this view's only visible control surface, and a
            // layer you can toggle with a key but cannot see is exactly what the panel exists to fix.
            if (tab.State.ShowGrid != _lastSkyGridFlag)
            {
                state.ShowGrid = tab.State.ShowGrid;
            }
            else
            {
                tab.State.ShowGrid = state.ShowGrid;
            }

            _lastSkyGridFlag = tab.State.ShowGrid;

            // The OBJECT overlay is the same idea drawn either side of the frame's edge -- the viewer's
            // own from the frame's WCS inside it, the map's from the view matrix around it -- so it
            // gets the same one-switch-two-faces treatment. Without this the ladder's Objects rung lit
            // the markers on the photograph and left the palette's row dark beside an overlay plainly
            // on, which is the exact confusion the grid arrangement was rebuilt three times to avoid.
            //
            // Turning it off cannot collapse the ladder: OverlayLevel is cumulative and reads
            // ShowSkyBackdrop FIRST, so the rung stays Sky whatever these two say -- which is also what
            // makes the grid mirror above safe.
            if (tab.State.ShowObjectOverlay != _lastSkyObjectsFlag)
            {
                state.ShowOverlays = tab.State.ShowObjectOverlay;
            }
            else
            {
                tab.State.ShowObjectOverlay = state.ShowOverlays;
            }

            _lastSkyObjectsFlag = tab.State.ShowObjectOverlay;

            // Which of the two grids is drawn is then GEOMETRY, not a second choice: the frame's own
            // while its tangent plane holds, the map's spherical one once the view outgrows it. The
            // reader never loses the grid at the handover -- only its density changes, along with
            // what it is a grid OF.
            tab.State.SuppressOwnGrid = PaneWideGrid;

            // Where the photograph will land, so the map's catalog labels keep clear of it. Markers
            // still go behind it -- that is the point of the imagery/lines split -- but a label is
            // text, and a name sliced in half by the frame edge reads as broken rather than as
            // occluded. Set from the SAME placement the quad is drawn from, so the two cannot
            // disagree, and cleared below whenever the backdrop is not drawn.
            var q = _placement;
            tab.State.OccludedByHost = new RectF32(q.OffsetX, q.OffsetY, q.DrawW, q.DrawH);

            // The map paints its own ground (a sky colour driven by the sun's altitude) across the
            // whole rect it is given, so it replaces the canvas fill rather than sitting on it -- and
            // it must be clipped to the pane, or a star field reaches under the toolbar and the file
            // list exactly as the image quad would.
            PushClip(area.X, area.Y, area.Width, area.Height);
            tab.RenderSkyBehind(planner, area, clock, deferLines: true);
            PopClip();
            return true;
        }

        /// <summary>
        /// Draws the sky's LINE geometry over the photograph -- constellation figures and boundaries,
        /// the coordinate grid, the horizon, the meridian -- and the labels that name them. Called
        /// straight after the image quad, before the viewer's own overlays, so the frame's own
        /// markers still sit on top.
        /// </summary>
        /// <remarks>
        /// A constellation line that stops at the edge of a photograph and resumes on the other side
        /// reads as BROKEN, not as occluded, which is why these cross the frame while the star field
        /// and the milky way behind it do not: the photograph is a better picture of the same stars,
        /// and it is not a picture of the figure at all.
        /// </remarks>
        private void RenderSkyLinesOverImage(RectF32 area)
        {
            if (!SkyBackdropActive || SkyBackdrop is not { } tab)
            {
                return;
            }

            PushClip(area.X, area.Y, area.Width, area.Height);
            tab.RenderSkyLines(area);

            // The frame's own grid, now spanning the pane: drawn with the sky's lines because it is
            // one of them here, and over the photograph for the same reason they are.
            if (PaneWideGrid && Findings.Wcs is { HasCDMatrix: true } gridWcs)
            {
                var p = _placement;
                RenderPaneWideGrid(gridWcs, area, p.OffsetX, p.OffsetY, p.DrawW, p.DrawH);
            }

            PopClip();
        }

        /// <summary>
        /// Draws the WCS grid across the whole image pane rather than only over the picture, so one
        /// grid covers the photograph and the sky it sits on. A backend that cannot do it draws
        /// nothing extra and the grid simply stops at the frame, as it did before.
        /// </summary>
        /// <param name="wcs">The frame's solution; the grid is evaluated from it per pixel.</param>
        /// <param name="pane">The whole image pane, which is what the grid now covers.</param>
        /// <param name="imageLeft">Screen x of the drawn picture's left edge.</param>
        /// <param name="imageTop">Screen y of the drawn picture's top edge.</param>
        /// <param name="imageWidth">Drawn width of the picture in screen pixels.</param>
        /// <param name="imageHeight">Drawn height of the picture in screen pixels.</param>
        protected virtual void RenderPaneWideGrid(in WCS wcs, RectF32 pane,
            float imageLeft, float imageTop, float imageWidth, float imageHeight)
        {
        }

        /// <summary>
        /// Hands the sky map the object catalog once it has finished loading. The map and the viewer's
        /// own overlays read the SAME instance, so the top rung costs no second load.
        /// </summary>
        /// <remarks>
        /// Per frame rather than from a continuation on the load, because the carrier is the host's and
        /// the load is not: a completion callback would have to know which state object to write to and
        /// whether it still exists. This is one null check on the common path.
        /// </remarks>
        private void PublishCatalogToSky()
        {
            // Through LoadedCatalog, which is the only safe read from a draw path: the underlying
            // peek answers null while the build is in flight -- so the catalog's cost stays off the
            // frame, the sky draws without objects, and they appear once it lands -- but the result it
            // wraps RETHROWS a failed load, which would then fault every frame rather than once.
            if (SkyPlannerState is { ObjectDb: null } planner && LoadedCatalog is { } db)
            {
                planner.ObjectDb = db;
            }
        }

        /// <summary>
        /// The site the sky is currently drawn for, and where that answer came from. Held across
        /// documents so a folder where only some frames carry the cards keeps its horizon; surfaced so
        /// the status bar can say which frame the horizon actually belongs to.
        /// </summary>
        public FrameSite SkySite { get; private set; } = FrameSite.Unknown;

        /// <summary>
        /// Whether the sky is drawn at the instant the shutter was open, rather than at the wall clock.
        /// </summary>
        public bool SkyIsAtCaptureTime { get; private set; }

        /// <summary>
        /// Points the sky at WHEN and WHERE the photograph was taken: the frame's own capture instant,
        /// so the planets, the comets and the horizon are where they were while the shutter was open,
        /// and its own site, so there is a horizon at all.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Both are optional and degrade separately, which is the whole shape of this: with no instant
        /// the sky runs on the wall clock (the stars are in the right place either way -- it is the
        /// solar system and the horizon that move), and with no site there is no horizon and no Alt/Az
        /// grid and everything else is unchanged. Neither absence is an error state to report.
        /// </para>
        /// <para>
        /// The site is REMEMBERED across frames deliberately: stepping through a folder where one file
        /// carries the cards and the next does not would otherwise drop the horizon on an arrow key.
        /// <see cref="FrameSite.Source"/> says when that has happened.
        /// </para>
        /// </remarks>
        private void ApplyFrameContext(PlannerState planner)
        {
            if (_source?.ImageMeta is not { } meta)
            {
                return;
            }

            var capturedAt = FrameSiteResolver.CapturedAt(in meta);
            SkyIsAtCaptureTime = capturedAt.HasValue;
            planner.PlanningDate = capturedAt;

            SkySite = FrameSiteResolver.Resolve(in meta, SkySite);
            planner.SiteLatitude = SkySite.IsKnown ? SkySite.LatitudeDeg : double.NaN;
            planner.SiteLongitude = SkySite.IsKnown ? SkySite.LongitudeDeg : double.NaN;
        }

        /// <summary>
        /// Draws the layer palette over everything the frame has drawn, when the sky is behind it.
        /// </summary>
        /// <remarks>
        /// <b>Without the key hints.</b> The palette doubles as the map's legend in a tab host, where
        /// those letters are the only way to reach the layers; here every one of them already
        /// means something else (<c>S</c> detects stars, <c>C</c> cycles the channel, <c>D</c> the
        /// demosaic), so printing them would be a row teaching a shortcut that does something quite
        /// different. Clicking the rows is the whole interface, which is what the palette was built to
        /// be in the first place.
        /// </remarks>
        private void RenderSkyPalette(RectF32 area)
        {
            // Painted by THIS widget, so its regions are the viewer's own, in its paint order: over the picture,
            // the histogram and the info panel, under the selection panel, the status bar and every popover, which
            // a press reaches in that order too (#1513). As the map's child the palette was over everything the
            // viewer drew, and took the presses of a dropdown opened over it.
            if (SkyBackdropActive && SkyBackdrop is { LayerPaletteOnShow: true } tab)
            {
                var scale = Scale;
                var arranged = RenderLayout(tab.LayerPaletteTree(scale, includeKeyHints: false, () =>
                {
                    if (_state is { } state)
                    {
                        state.NeedsRedraw = true;
                    }
                }), area);
                tab.NoteLayerPaletteArranged(arranged, area, scale);
            }
        }
    }
}

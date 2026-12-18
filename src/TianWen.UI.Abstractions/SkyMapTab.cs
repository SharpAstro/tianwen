using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Devices;
using TianWen.UI.Abstractions.Overlays;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// The atlas's cost by part, in milliseconds: its map draw (with the instant, the site and the ephemerides before
    /// it) and each layer drawn on it. Cumulative as <see cref="SkyMapTab{TSurface}.LayerCosts"/> gives it; the
    /// difference of two is one frame's.
    /// </summary>
    public readonly record struct SkyMapLayerCosts(
        double Map, double GridLabels, double ConstellationNames, double PlanetLabels, double CometLabels,
        double ObjectOverlay, double FixedMarkers, double InfoStrip, double SearchPanel)
    {
        /// <summary>What was spent between <paramref name="before"/> and this.</summary>
        public SkyMapLayerCosts Since(in SkyMapLayerCosts before) => new SkyMapLayerCosts(
            Map - before.Map, GridLabels - before.GridLabels, ConstellationNames - before.ConstellationNames,
            PlanetLabels - before.PlanetLabels, CometLabels - before.CometLabels, ObjectOverlay - before.ObjectOverlay,
            FixedMarkers - before.FixedMarkers, InfoStrip - before.InfoStrip, SearchPanel - before.SearchPanel);

        /// <summary>The sum of the parts.</summary>
        public double Total => Map + GridLabels + ConstellationNames + PlanetLabels + CometLabels + ObjectOverlay
            + FixedMarkers + InfoStrip + SearchPanel;
    }

    /// <summary>
    /// Renderer-agnostic Sky Map tab. The heavy rendering (stars, lines, grid, horizon)
    /// is delegated to <see cref="RenderSkyMap"/> which the Vulkan subclass overrides
    /// to cache as a GPU texture. Text labels and overlays are drawn natively on top.
    /// </summary>
    public partial class SkyMapTab<TSurface>(Renderer<TSurface> renderer) : PixelWidgetBase<TSurface>(renderer), IPointerMoveChange
    {
        private static readonly RGBAColor32 InfoPanelBg   = new(0x10, 0x10, 0x1C, 0xE0);
        private static readonly RGBAColor32 InfoText      = new(0xCC, 0xCC, 0xCC, 0xFF);
        private static readonly RGBAColor32 PlanetLabel   = new(0xFF, 0xEE, 0x88, 0xFF);
        private static readonly RGBAColor32 GridLabelColor = new(0x60, 0x80, 0xA0, 0xCC);

        private const float BaseFontSize = 12f;

        private const string MilkyWayFileName = "milkyway.bgra.lz";

        public SkyMapState State { get; } = new SkyMapState();
        public ILogger? Logger { get; set; }
        private PlannerState? _plannerState;
        private ITimeProvider? _timeProvider;
        protected bool _milkyWayLoadAttempted;

        // Async Milky Way load: the file read + lzip decompress (~270 ms for the raw BGRA
        // texture) runs on a background thread so it never stalls the first sky-map frame. The
        // Task itself is the cross-thread handoff -- TryApplyPendingMilkyWay polls it and does
        // the GPU upload (OnMilkyWayLoaded) on a later render frame once it completes, mirroring
        // the async Tycho-2 star-buffer swap. No lock needed: the field is only touched on the
        // render thread, and the decoded payload travels via the Task's result (TPL-safe).
        private Task<MilkyWayTextureFile?>? _milkyWayLoadTask;

        // Cached live viewing time -- refreshed once per second to avoid per-frame GetUtcNow() calls.
        // GetTimestamp() is a cheap stopwatch read; GetUtcNow() is a heavier system call.
        private DateTimeOffset _cachedLiveTime;
        private long _liveTimeRefreshTicks;

        // The instant the last frame DREW. Input arrives between frames, so this is the instant the
        // hover resolver has to hit-test against: a planet's marker is where the last frame put it,
        // and re-deriving the instant in the input path would test against a different one.
        private DateTimeOffset _lastViewingTime;
        private float _contentHeight;
        private float _contentX;
        private float _contentY;
        private float _contentWidth;
        private double _lastSiteLat = double.NaN;
        private double _lastSiteLon = double.NaN;

        // Grid-label edge crossings are a pure f(viewMatrix, FOV, rect, fontSize).
        // At narrow FOV this costs up to ~6700 CPU projections per frame
        // (FindEdgeCrossing does 80 projection samples per gridline x dozens of
        // gridlines). Cache the resolved label (x, y, w, h, text) tuples and
        // rebuild only when any input changes.
        private Matrix4x4 _gridLabelsViewKey;
        private double _gridLabelsFovKey = -1.0;
        private float _gridLabelsRectXKey;
        private float _gridLabelsRectYKey;
        private float _gridLabelsRectWKey;
        private float _gridLabelsRectHKey;
        private float _gridLabelsFontSizeKey;
        // Ra/Dec: where the label's line meets the edge of the view, the point the ground test asks about.
        private readonly List<(float X, float Y, float W, float H, string Label, double Ra, double Dec)> _gridLabelsCache = [];

        // The question of the info panel's Goto when the object is the Sun (a hazard); held here as the tree is rebuilt every frame.
        private readonly Layout.ConfirmState _sunGotoAsk = new() { ListId = "skymap-sun-goto-confirm" };

        // Constellation name placement is pure f(viewMatrix, FOV, rect, fontSize).
        // ~88 projections + text-measurements per frame. Positions and widths
        // are cached; horizon dimming is reapplied per-frame at draw time.
        private Matrix4x4 _constellNamesViewKey;
        private double _constellNamesFovKey = -1.0;
        private float _constellNamesRectXKey;
        private float _constellNamesRectYKey;
        private float _constellNamesRectWKey;
        private float _constellNamesRectHKey;
        private float _constellNamesFontSizeKey;
        private readonly List<(string Name, double RA, double Dec, float SX, float SY, float TextW)> _constellNamesCache = [];

        /// <summary>
        /// The whole tab: the sky, its labels, and the layer palette floating on top of it. What a
        /// host that gives the map a screen to itself calls.
        /// </summary>
        public void Render(
            PlannerState plannerState,
            RectF32 contentRect,
            ITimeProvider timeProvider)
        {
            OnFrameStarting();
            // The orrery is a MODE of the map (docs/plans/atlas-planet-detail.md, A5): it takes the rect in the sky's place, and the
            // sky's chrome (the palette, F3's search, the large picture) waits behind it.
            if (State.Orrery.IsOpen)
            {
                RenderOrrery(plannerState, contentRect, timeProvider);
                RenderOrreryBinding(contentRect);
                return;
            }
            RenderSkyBehind(plannerState, contentRect, timeProvider);
            RenderLayerPalette(contentRect);
            RenderSearchBinding(contentRect);
            RenderOrreryBinding(contentRect);
            // Last, over the palette too: it covers the map and takes every press until it is closed.
            RenderLargePicture(plannerState, contentRect);
        }

        /// <summary>
        /// The start of one frame of <see cref="Render"/>, for a host whose per-frame resources are counted per frame: the web's planet
        /// bodies, which give each draw of a body within a frame its own block (<see cref="PlanetBodyInstances{TBuffer}"/>), and its
        /// sprites and pictures, which give each draw its own quad (<see cref="FrameDrawBuffers{TBuffer}"/>).
        /// </summary>
        protected virtual void OnFrameStarting()
        {
        }

        /// <summary>
        /// The map's own keyboard binding, stated on the surface it belongs to: F3 opens the search
        /// window, and closes it again.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A declaration, not a drawing: the node has no background, no hit and no cursor, so it paints
        /// nothing and registers nothing. What it does is make the binding a property of the PAINTED tree,
        /// which is what the input router matches a chord against -- so F3 reaches the map exactly while
        /// the map is on screen, and reaches it even while a text field has the keyboard, because a
        /// function key beats a focused field by <c>KeyChord.BeatsFocusedField</c>. That rule used to be
        /// written out as <c>if (key == F3) return false;</c> in the desktop host's key router,
        /// with a comment calling F3 global and nothing making it so on the other two surfaces.
        /// </para>
        /// <para>
        /// In <see cref="Render"/> rather than in <see cref="RenderSkyBehind"/>, which is the half a
        /// document viewer composites its photograph onto: a sky drawn BEHIND a frame is a backdrop and
        /// has no search window to open.
        /// </para>
        /// </remarks>
        private void RenderSearchBinding(RectF32 contentRect)
            => RenderLayout(
                Layout.Builder.Spacer().Stretch()
                    .WithShortcut(InputKey.F3)
                    .Activatable(_ => ToggleSearch()),
                contentRect);

        /// <summary>
        /// The sky and its labels WITHOUT the palette, for a host that draws its own content over the
        /// sky and needs the palette above that rather than under it -- the FITS viewer, which
        /// composites a photograph onto the sky it was taken from. Begins the frame; pair it with
        /// <see cref="RenderLayerPalette"/>, which does not.
        /// </summary>
        public void RenderSkyBehind(
            PlannerState plannerState,
            RectF32 contentRect,
            ITimeProvider timeProvider,
            bool deferLines = false)
        {
            BeginFrame();
            _deferredLines = null;
            PlacedMapLabels.Clear();
            _contentDesignWidth = contentRect.Width / DpiScale;
            // DPI + font come from the inherited DpiScale / FontPath (host-set); the input path
            // (tap-vs-drag slop) reads DpiScale directly, which retired the old render-time
            // _lastDpiScale cache.
            var dpiScale = DpiScale;
            var fontPath = FontPath;
            _plannerState = plannerState;
            _timeProvider = timeProvider;

            var db = plannerState.ObjectDb;
            if (db is null)
            {
                // A BACKDROP with no catalog draws nothing at all, rather than a dark rectangle and a
                // message: the host owns this rect and has its own content to put in it, so the sky
                // simply is not there yet. The placeholder below is for a host that gave the map the
                // screen, where an empty rect would be the app looking broken.
                if (State.ViewDrivenExternally)
                {
                    return;
                }

                RenderLayout(Layout.Builder.Spacer().Bg(new RGBAColor32(0x06, 0x06, 0x10, 0xFF)), contentRect);

                // Distinguish "catalog is loading" from "catalog isn't loading because
                // we have no site coordinates". The latter is blocked until the user
                // connects a mount or edits the site manually.
                var hasSite = plannerState.SiteLatitude is not double.NaN
                    && plannerState.SiteLongitude is not double.NaN
                    && !double.IsNaN(plannerState.SiteLatitude)
                    && !double.IsNaN(plannerState.SiteLongitude);
                var message = hasSite
                    ? "Loading star catalog..."
                    : "No site coordinates.\nConnect a mount to auto-seed, or set the site manually in the Equipment tab.";

                DrawText(message.AsSpan(), fontPath,
                    contentRect.X, contentRect.Y + contentRect.Height * 0.45f,
                    contentRect.Width, 60,
                    BaseFontSize * dpiScale, InfoText, TextAlign.Center, TextAlign.Center);
                return;
            }

            _contentHeight = contentRect.Height;
            _contentWidth = contentRect.Width;
            _contentX = contentRect.X;
            _contentY = contentRect.Y;
            State.LastContentRect = contentRect;
            State.BeginDraw();
            _mapDrawMark = System.Diagnostics.Stopwatch.GetTimestamp();
            _layerBytesMark = GC.GetAllocatedBytesForCurrentThread();
            var siteLat = plannerState.SiteLatitude;
            var siteLon = plannerState.SiteLongitude;
            var viewingTime = ResolveViewingTime(plannerState, timeProvider);
            var site = SiteContext.Create(siteLat, siteLon, viewingTime);
            State.SiteAvailable = site.IsValid;
            RenderSkyPass(plannerState, contentRect, deferLines, db, siteLat, siteLon, viewingTime, site);
        }

        /// <summary>
        /// The instant the atlas shows, ONE clock for the sky and the orrery: the planner's date when one is set, else the live clock
        /// (cached, interpolated between one-second syncs), and the scrub offset on top.
        /// </summary>
        private DateTimeOffset ResolveViewingTime(PlannerState plannerState, ITimeProvider timeProvider)
        {
            // A frame that repaints one rectangle draws the instant the rest of the map was drawn at, or the rectangle
            // would show a sky up to a second later than the map around it: several pixels of drift at a deep zoom.
            if (HoldViewingTime && _lastViewingTime != default)
            {
                return _lastViewingTime;
            }

            var viewingTime = ResolveBaseTime(plannerState, timeProvider) + State.TimeOffset;
            _lastViewingTime = viewingTime;
            return viewingTime;
        }

        /// <summary>
        /// The instant the scrub offset is added to: the planner's date when one is set, else the live clock. Apart from
        /// <see cref="ResolveViewingTime"/> so the orrery's Play can bound the offset before it is added (<see cref="OrreryState.PlayEnd"/>).
        /// </summary>
        private DateTimeOffset ResolveBaseTime(PlannerState plannerState, ITimeProvider timeProvider)
        {
            // Viewing time: use the planning date (which preserves time-of-day across
            // date shifts) when set, otherwise live wall-clock time cached with 1s refresh.
            var nowTicks = timeProvider.GetTimestamp();
            var liveTime = _cachedLiveTime;
            if (plannerState.PlanningDate is null)
            {
                var sinceSync = timeProvider.GetElapsedTime(_liveTimeRefreshTicks, nowTicks);
                if (_liveTimeRefreshTicks == 0 || sinceSync >= TimeSpan.FromSeconds(1))
                {
                    _cachedLiveTime = timeProvider.GetUtcNow();
                    _liveTimeRefreshTicks = nowTicks;
                    liveTime = _cachedLiveTime;
                }
                else
                {
                    // Advance from the last sync by the elapsed stopwatch interval rather than reusing
                    // the sync instant for the whole second. The cache exists to keep GetUtcNow (a
                    // syscall) off the per-frame path, and interpolating keeps that while making the
                    // viewing time CONTINUOUS: every consumer downstream is a function of it, so a
                    // once-a-second step moved the alt-az roll reference, the planet and comet
                    // positions and the whole horizon-mode view matrix in 1 Hz jumps. During a slow pan
                    // that reads as the sky twitching, which is exactly what was reported.
                    liveTime = _cachedLiveTime + sinceSync;
                }
            }
            // Base instant: the planner's absolute date (when set) else the live wall clock.
            // The sky-map scrub offset (Up/Down/Left/Right/PageUp/PageDown/N) stacks on top so
            // the scrubbed instant keeps advancing with real time in live mode (offset is fixed,
            // liveTime keeps advancing). PlanningDate stays planner-driven; scrubbing
            // here never recomputes the planner.
            return plannerState.PlanningDate?.ToUniversalTime() ?? liveTime;
        }

        // The rest of RenderSkyBehind, once the instant and the site are known.
        private void RenderSkyPass(PlannerState plannerState, RectF32 contentRect, bool deferLines, ICelestialObjectDB db,
            double siteLat, double siteLon, DateTimeOffset viewingTime, SiteContext site)
        {
            var dpiScale = DpiScale;
            var fontPath = FontPath;

            // Initialize view to zenith on first valid site, or re-center on profile switch
            if (!State.ViewDrivenExternally
                && site.IsValid && (!State.Initialized || siteLat != _lastSiteLat || siteLon != _lastSiteLon))
            {
                _lastSiteLat = siteLat;
                _lastSiteLon = siteLon;
                State.Initialized = true;
                if (State.ExternalViewPending)
                {
                    // Someone positioned the view before this first pass (a share link). Record the
                    // site above so a later profile switch still re-homes, but do not overwrite a
                    // pointing that is more specific than any default could be.
                    State.ExternalViewPending = false;
                }
                else
                {
                    // Home position: look at the visible celestial pole (SCP for southern hemisphere, NCP for northern)
                    State.CenterRA = site.LST;
                    State.CenterDec = siteLat < 0 ? -89.0 : 89.0;
                }
                State.NeedsRedraw = true;
            }

            // Delegate pixel rendering to virtual method (overridden by VkSkyMapTab for GPU caching).
            // Pass the already-built SiteContext so the override does not rebuild it; the two
            // callers (this + VkSkyMapTab.RenderSkyMap) previously produced the same SiteContext
            // from the same inputs on every frame.
            RenderSkyMap(db, contentRect, viewingTime, siteLat, siteLon, site,
                deferLines ? SkyMapDrawPhase.Backdrop : SkyMapDrawPhase.All);

            // Draw text overlays natively (GPU text rendering on top of cached texture)
            var ppr = SkyMapProjection.PixelsPerRadian(contentRect.Height, State.FieldOfViewDeg);
            var cx = contentRect.X + contentRect.Width * 0.5f;
            var cy = contentRect.Y + contentRect.Height * 0.5f;
            var fontSize = BaseFontSize * dpiScale;

            // Per-label-layer timing. These layers are the residual left over once the map draw is
            // measured, and on the browser build that residual is 80% of a repaint (6.9 ms of an
            // 8.5 ms frame, against 1.1 ms for the whole 2.5M-star field). A residual is not a
            // finding, though -- it is the bucket a wrong attribution hides in -- so each layer says
            // what it costs. Cheap: one timestamp pair per layer per frame.
            var layerMark = System.Diagnostics.Stopwatch.GetTimestamp();
            MapDrawMs += System.Diagnostics.Stopwatch.GetElapsedTime(_mapDrawMark, layerMark).TotalMilliseconds;
            MapDrawBytes += LayerAllocated();

            // The ground: while the horizon is drawn, it is opaque and everything below it is hidden -- labels, markers, planets,
            // comets, radiants, planned targets -- with nothing to click (the owner, 2026-11-25: you cannot see through the ground).
            // Only a constellation's lines are traced faintly on it (SkyMapGpuGeometry.BelowHorizon). It used to dim them to 35%.
            var clipBelowHorizon = State.ShowHorizon && site.IsValid;

            // The grid's labels and the constellation names belong WITH the lines they name, so a
            // host drawing its own content between the two passes gets label and line on the same
            // side of it. Everything below this stays with the imagery: those are point annotations
            // for objects the host's own content shows, and drawing them over it would double them.
            if (deferLines)
            {
                _deferredLines = new DeferredLinePass(ppr, cx, cy, fontSize, site, clipBelowHorizon);
            }
            else
            {
                if (State.DrawOwnGrid)
                {
                    DrawGridLabels(contentRect, fontSize * 0.8f, ppr, cx, cy, site, clipBelowHorizon);
                }
                GridLabelMs += LayerElapsed(ref layerMark);
                GridLabelBytes += LayerAllocated();

                // Constellation names at boundary centroids (always shown)
                DrawConstellationNames(contentRect, fontSize * 0.85f, ppr, cx, cy, site, clipBelowHorizon);
                ConstellationNameMs += LayerElapsed(ref layerMark);
                ConstellationNameBytes += LayerAllocated();
            }

            // The hover wash goes FIRST of the point annotations, so every marker and label it names
            // draws on top of it -- and so does the chrome, which is what makes a pointer resting on
            // the search modal or the layer palette harmless: the sky behind them still resolves, and
            // the wash is then painted under the panel that covers it. See SkyMapTab.Hover.cs.
            DrawHoverSpot(contentRect, ppr, cx, cy);

            DrawPlanetLabels(db, viewingTime, siteLat, siteLon, contentRect, fontSize, ppr, cx, cy, site, clipBelowHorizon);
            PlanetLabelMs += LayerElapsed(ref layerMark);
            PlanetLabelBytes += LayerAllocated();

            // Ephemeris-computed JPL comet markers (candidate set filtered to the zoom-aware magnitude
            // limit, except for pinned ones). Drawn after planets so a bright comet's label sits above
            // the planet layer.
            //
            // Runs when the layer is on OR a COMET is pinned, mirroring the object overlay below: a
            // pinned target is a landmark and must be visible with its layer off. Comets need the rule
            // stated HERE and not only there, because the overlay pass gathers out of the object DB and
            // comets are deliberately not in it, so a pinned comet has no other path onto the map.
            //
            // "A comet is pinned", not "anything is pinned": every pin bypasses its own layer's gate,
            // not every other layer's, and pinning a galaxy used to switch the whole comet layer on for
            // a user who had turned it off.
            var pinnedIndices = PinnedCatalogIndices(plannerState);
            var pinnedComets = HasPinnedComet(pinnedIndices) ? pinnedIndices : null;
            if (State.ShowComets || pinnedComets is not null)
            {
                // Null when no COMET is pinned, so the draw loop -- which asks the set about every one
                // of ~1,600 cached markers on every frame -- skips a hash lookup per marker that can
                // only ever answer no.
                DrawCometLabels(viewingTime, contentRect, fontSize, ppr, cx, cy, site, clipBelowHorizon, pinnedComets);
            }
            CometLabelMs += LayerElapsed(ref layerMark);
            CometLabelBytes += LayerAllocated();

            // Radiants of the meteor showers active on the viewing night: an event, never in the object DB, drawn through the
            // object layers' own gate ([O], "only with photo", a pin bypasses both), the same SkyMapState.ShouldDrawShowerRadiant
            // the click and hover resolver asks.
            DrawShowerRadiants(viewingTime, contentRect, fontSize, ppr, cx, cy, site, clipBelowHorizon, pinnedIndices);

            // Always render the object overlay pass, when [O] is off, only pinned
            // planner targets are drawn (the user's planned observations should always
            // be visible as landmarks on the sky map). The showAll flag tells the engine
            // whether to include non-pinned catalog objects in the result.
            RenderObjectOverlay(db, contentRect, BaseFontSize, site, clipBelowHorizon, plannerState, State.ShowObjectOverlay);
            ObjectOverlayMs += LayerElapsed(ref layerMark);
            ObjectOverlayBytes += LayerAllocated();

            // Mosaic panel grid: drawn BEHIND the mount reticle but ON TOP of catalog
            // overlays so panel outlines don't get buried under catalog markers but the
            // reticle crosshair remains the topmost element.
            if (State.MosaicPanels.Length > 0 && State.MountOverlay is { SensorFovDeg: not null })
            {
                RenderMosaicPanels(contentRect, ppr, cx, cy);
            }

            // Committed plan target markers (where tonight's targets are). Drawn under the
            // mount reticle so the reticle stays the topmost element when it overlaps a target.
            if (State.ScheduleTargets.Length > 0)
            {
                RenderScheduleTargets(contentRect, BaseFontSize, ppr, cx, cy, site, clipBelowHorizon);
            }

            // NCP/SCP/Zenith reticles (clickable goto targets) and N/S/E/W horizon
            // cardinal labels.
            RenderFixedPointMarkers(contentRect, BaseFontSize, ppr, cx, cy, site);

            // Mount reticle LAST, on top of everything, the fixed markers included: its click region
            // is then the topmost, so a press on it opens the mount. A mount at home sits on its pole,
            // whose 36 px box used to cover all but a 4 px ring of the reticle's; Ctrl+click passes the
            // press on to the sky under it (RenderMountOverlay), and a goto to the pole is Home.
            if (State.ShowMountOverlay && State.MountOverlay is { } mountOverlay)
            {
                RenderMountOverlay(mountOverlay, contentRect, BaseFontSize, ppr, cx, cy);
            }
            FixedMarkerMs += LayerElapsed(ref layerMark);
            FixedMarkerBytes += LayerAllocated();

            // The strip and the crosshair say where the VIEW is pointing and where its centre is, and
            // a driven host has already answered both -- its own status bar names the frame, and its
            // own content is what the middle of the rect is for. They would also be drawn UNDER that
            // content, so at most they show around the edges of it.
            if (!State.ViewDrivenExternally)
            {
                var isTimeShifted = plannerState.PlanningDate.HasValue || State.TimeOffset != TimeSpan.Zero;
                DrawInfoStrip(contentRect, fontSize, cx, cy,
                    viewingTime, plannerState.SiteTimeZone, isTimeShifted);
                InfoStripMs += LayerElapsed(ref layerMark);
                InfoStripBytes += LayerAllocated();

                // Crosshair
                var crossColor = new RGBAColor32(0xFF, 0xFF, 0xFF, 0x40);
                FillRect(cx - 10, cy, 20, 1, crossColor);
                FillRect(cx, cy - 10, 1, 20, crossColor);
            }

            // First-load hint: while the full Tycho-2 star field is still building off-thread
            // (the first frame shows only the HIP bright-star seed), show an unobtrusive top-left
            // chip so the user knows fainter stars are still streaming in. Auto-hides once the
            // async build swaps in (FullStarsLoading flips false). The sky is already fully
            // interactive: this is purely a "more stars are coming" cue.
            if (FullStarsLoading)
            {
                DrawText("Loading stars...".AsSpan(), fontPath,
                    contentRect.X + 12f * dpiScale, contentRect.Y + 10f * dpiScale,
                    220f * dpiScale, 18f * dpiScale,
                    BaseFontSize * dpiScale * 0.85f, InfoText, TextAlign.Near, TextAlign.Center);
            }

            // Search modal + info panel: drawn LAST of this pass so their clickable regions win hit
            // testing against the map's own (paint order = z-order). Only the palette outranks them,
            // and it is a pass of its own -- see RenderLayerPalette.
            DrawSearchAndInfoPanel(plannerState, contentRect, db,
                siteLat, siteLon, viewingTime, site, ppr, cx, cy);
            SearchPanelMs += LayerElapsed(ref layerMark);
            SearchPanelBytes += LayerAllocated();

            // The strip's time landmarks drop up over everything above, the search panel included.
            if (!State.ViewDrivenExternally)
            {
                RenderTimeMenu(contentRect, fontSize * 0.85f);
            }
        }

        /// <summary>
        /// What the backdrop pass held back: the line geometry, the grid's labels and the
        /// constellation names, drawn OVER whatever the host put on top of the sky.
        /// </summary>
        /// <remarks>
        /// A no-op unless <see cref="RenderSkyBehind"/> ran this frame with <c>deferLines</c>, so a
        /// host that forgets the second call loses the lines rather than drawing them twice. It
        /// reuses the geometry that pass already wrote to the frame's ring buffer -- same frame, same
        /// offsets -- so the split costs one extra command recording and no extra CPU work.
        /// </remarks>
        public void RenderSkyLines(RectF32 contentRect)
        {
            if (_deferredLines is not { } deferred)
            {
                return;
            }

            _deferredLines = null;
            var layerMark = System.Diagnostics.Stopwatch.GetTimestamp();
            _layerBytesMark = GC.GetAllocatedBytesForCurrentThread();

            RenderSkyMapLines(contentRect);

            if (State.DrawOwnGrid)
            {
                DrawGridLabels(contentRect, deferred.FontSize * 0.8f, deferred.Ppr, deferred.CenterX, deferred.CenterY,
                    deferred.Site, deferred.ClipBelowHorizon);
            }
            GridLabelMs += LayerElapsed(ref layerMark);
            GridLabelBytes += LayerAllocated();

            DrawConstellationNames(contentRect, deferred.FontSize * 0.85f, deferred.Ppr,
                deferred.CenterX, deferred.CenterY, deferred.Site, deferred.ClipBelowHorizon);
            ConstellationNameMs += LayerElapsed(ref layerMark);
            ConstellationNameBytes += LayerAllocated();
        }

        /// <summary>What the line pass needs that the backdrop pass computed.</summary>
        private readonly record struct DeferredLinePass(
            double Ppr, float CenterX, float CenterY, float FontSize,
            SiteContext Site, bool ClipBelowHorizon);

        private DeferredLinePass? _deferredLines;

        /// <summary>
        /// Whether <see cref="RenderLayerPalette"/> draws the palette this frame. One definition, because
        /// the grid labels step out of its way and must agree with it about whether it is there.
        /// </summary>
        private bool LayerPaletteShown => State.ShowLayerPalette && !State.Search.IsOpen && !PaletteGivesWayToInfoPanel;

        /// <summary>
        /// The content area's width in design units, as the last frame was given it. The info panel pins bottom-left and the
        /// palette floats right, which is two panels side by side only while the area is wide enough for both.
        /// </summary>
        private float _contentDesignWidth = float.MaxValue;

        /// <summary>
        /// The info panel's width plus its margin plus the palette's and its margin: below this, an open info panel is where
        /// the palette would be, so the palette stays out of its way (it is one key, or the title bar, from coming back).
        /// </summary>
        private const float InfoPanelAndPaletteDesignWidth = 12f + ObjectInfoPanel.DesignWidth + 8f + 140f + 8f;

        private bool PaletteGivesWayToInfoPanel => State.Search.InfoPanel is not null && _contentDesignWidth < InfoPanelAndPaletteDesignWidth;

        /// <summary>
        /// The layer palette on its own, floated against the right edge of <paramref name="contentRect"/>
        /// -- the half of the content area the info panel does not use, since that one pins itself
        /// bottom-left above the status strip.
        /// </summary>
        /// <remarks>
        /// Its own pass, and the LAST one, so it is chrome rather than something the sky draws over.
        /// The selected-object reticle is drawn from inside DrawInfoPanel (map annotation living in the
        /// panel's method, because that is where the selection is resolved), so a palette drawn before
        /// that pass had a yellow crosshair sitting on top of its rows wherever the selection happened
        /// to fall behind it. Separating it also lets a host that composites its own content over the
        /// sky put the palette above THAT -- which is the whole reason it is public.
        /// <para>
        /// Does not begin the frame: it is the second half of one <see cref="RenderSkyBehind"/> opened.
        /// </para>
        /// </remarks>
        public void RenderLayerPalette(RectF32 contentRect, bool includeKeyHints = true)
        {
            if (!LayerPaletteShown)
            {
                return;
            }

            // The palette's tree is the same tree until a layer is switched, the panel is moved or collapsed, or it
            // fades: kept across the frames between (KeptLayout). It was 62 KB of every frame.
            var scale = Scale;
            var fontPath = FontPath;
            var palette = State.LayerPalette;
            var layers = 0UL;
            for (var i = 0; i < SkyMapLayers.All.Length; i++)
            {
                var layer = SkyMapLayers.All[i];
                var available = layer.Available(State);
                layers |= (available ? 1UL : 0UL) << (2 * i);
                layers |= (available && layer.IsOn(State) ? 1UL : 0UL) << (2 * i + 1);
            }

            var key = new LayerPaletteKey(
                palette.OffsetAlong, palette.OffsetAcross, palette.Side, palette.Collapsed, palette.Fade, layers,
                includeKeyHints, BaseFontSize);
            if (!_keptLayerPalette.TryGet(key, contentRect, scale, fontPath, GuiTheme.PaletteGeneration, out var arranged))
            {
                arranged = _keptLayerPalette.Keep(key, contentRect, scale, fontPath, GuiTheme.PaletteGeneration,
                    ArrangeLayout(LayerPaletteTree(scale, includeKeyHints), contentRect, fontPath, scale));
            }

            PaintLayout(arranged, fontPath, scale);
            NoteLayerPaletteArranged(arranged, contentRect, scale);
        }

        // Everything SkyMapLayerPalette.Build reads of the state: where the panel is and whether it is rolled up, how
        // far it has faded, and each layer's availability and on/off (two bits a layer, in the table's order).
        private readonly record struct LayerPaletteKey(
            float OffsetAlong, float OffsetAcross, Layout.DockSide? Side, bool Collapsed, float Fade, ulong Layers,
            bool KeyHints, float FontSize);

        private KeptLayout<LayerPaletteKey> _keptLayerPalette;

        /// <summary>How many times the layer palette's tree was built (<see cref="KeptLayout{TKey}.Builds"/>).</summary>
        internal int LayerPaletteBuilds => _keptLayerPalette.Builds;

        /// <summary>
        /// Whether the layer palette is on show this frame (<see cref="LayerPaletteShown"/>), for a host that paints it
        /// as its own chrome (the FITS viewer, #1513).
        /// </summary>
        internal bool LayerPaletteOnShow => LayerPaletteShown;

        /// <summary>
        /// The palette's tree, for <see cref="RenderLayerPalette"/> or a host that paints it as its own chrome, at the
        /// point in its frame where the palette is drawn, so its regions take their place among the host's own
        /// (#1513). Pair it with <see cref="NoteLayerPaletteArranged"/>.
        /// </summary>
        /// <param name="scale">The scale the painter arranges the tree at.</param>
        /// <param name="includeKeyHints">Whether each row prints its key; see <see cref="SkyMapLayerPalette.ItemsFor"/>.</param>
        /// <param name="onChanged">What a grip gesture asks of the painter; a frame of this map's by default.</param>
        internal Layout.Node LayerPaletteTree(DesignScale scale, bool includeKeyHints, Action? onChanged = null)
            => SkyMapLayerPalette.Build(State, BaseFontSize * 0.9f, ToggleLayerFromPalette, scale,
                onChanged ?? (() => State.NeedsRedraw = true), includeKeyHints);

        /// <summary>
        /// Hands the palette where it actually landed, which is also what reconciles its stored offset with the
        /// engine's clamp (the thing that stopped collapsing near the bottom from dropping the title bar), and keeps
        /// asking for frames while it fades.
        /// </summary>
        /// <param name="arranged">What painting <see cref="LayerPaletteTree"/> arranged.</param>
        /// <param name="contentRect">The rect it was arranged into.</param>
        /// <param name="scale">The scale it was arranged at.</param>
        internal void NoteLayerPaletteArranged(IReadOnlyList<Layout.ArrangedNode<float>> arranged, RectF32 contentRect, DesignScale scale)
        {
            foreach (var node in arranged)
            {
                if (node.Node is Layout.Node.Stack { Axis: Layout.Axis.Vertical })
                {
                    State.LayerPalette.NoteArranged(
                        new RectF32(node.Bounds.X, node.Bounds.Y, node.Bounds.Width, node.Bounds.Height),
                        contentRect.Y, scale);
                    break;
                }
            }

            // A fade in progress keeps asking for frames through SkyMapState.NeedsContinuousFrames, a standing reason the
            // host's redraw check reads. It used to raise the redraw flag here, in the draw, which the host's clear after
            // this very frame took: the fade then moved a step whenever something else drew.
        }

        /// <summary>
        /// True while the full star catalog is still being built in the background and only the
        /// bright-star seed is currently displayed, so <see cref="Render"/> shows a "Loading
        /// stars..." hint. Base implementation is <c>false</c> (software / TUI fallback has no
        /// progressive star buffer); the GPU subclass overrides it from its pipeline state.
        /// </summary>
        protected virtual bool FullStarsLoading => false;

        /// <summary>
        /// Cumulative cost of each label layer drawn on top of the map, so the layers can be ranked
        /// instead of inferred. On the browser build everything after the map draw is 80% of a
        /// repaint (6.9 ms of an 8.5 ms frame) against 1.1 ms for the entire 2.5M-star field, and a
        /// residual that large is exactly where a wrong attribution hides -- this investigation had
        /// already blamed the wrong half of a phase twice before these existed.
        ///
        /// <para>These layers are SKY-ANCHORED: their screen positions change on every frame of a
        /// pan, so they cannot be cached as retained geometry the way static chrome could. What can
        /// be done with an expensive one is what the object overlay already does -- skip it while
        /// the view is moving and draw it back on settle, because the text is sliding past too fast
        /// to read anyway.</para>
        /// </summary>
        internal double GridLabelMs { get; private set; }

        /// <inheritdoc cref="GridLabelMs"/>
        internal double ConstellationNameMs { get; private set; }

        /// <inheritdoc cref="GridLabelMs"/>
        internal double PlanetLabelMs { get; private set; }

        /// <summary>
        /// Cumulative cost of everything before the label layers: the viewing instant, the site, the ephemerides and the
        /// map's own draw (<see cref="RenderSkyMap"/>). The other half of a frame's account, beside the layers'.
        /// </summary>
        internal double MapDrawMs { get; private set; }

        // When this frame's draw began, for MapDrawMs: taken in RenderSkyBehind, read where the label layers start.
        private long _mapDrawMark;

        /// <summary>
        /// What the map's draw and each layer drawn on it have cost so far, cumulative: a host takes it before and
        /// after a frame and says where a slow one went, where a profiler could only sample it.
        /// </summary>
        public SkyMapLayerCosts LayerCosts => new SkyMapLayerCosts(
            MapDrawMs, GridLabelMs, ConstellationNameMs, PlanetLabelMs, CometLabelMs, ObjectOverlayMs, FixedMarkerMs,
            InfoStripMs, SearchPanelMs);

        /// <summary>
        /// How the overlay engine placed a catalogue label: with collision avoidance (<see cref="OverlayEngine.PlaceLabels"/>, so a
        /// label that would overlap another is moved or dropped) or best effort (<see cref="OverlayEngine.PlaceLabelsBestEffort"/>,
        /// Stellarium style: overlaps are accepted).
        /// </summary>
        internal enum LabelPlacement { Collision, BestEffort }

        /// <summary>One catalogue label the engine placed this frame, and how.</summary>
        internal readonly record struct PlacedMapLabel(RectF32 Box, LabelPlacement Placement);

        /// <summary>
        /// The catalogue labels placed by the last <see cref="RenderSkyBehind"/>, for the wireframe sweep, which judges the
        /// collision-placed ones (their promise is no overlap) and leaves the best-effort ones alone (overlap is accepted).
        /// A host that places labels with <see cref="OverlayEngine.PlaceLabels"/> records them here as
        /// <see cref="LabelPlacement.Collision"/>.
        /// </summary>
        internal List<PlacedMapLabel> PlacedMapLabels { get; } = [];

        /// <summary>
        /// Whether the label painter writes <see cref="PlacedMapLabels"/>. Off in the shipped atlas, so the per-label
        /// frame path does no test-only bookkeeping; the wireframe sweep turns it on.
        /// </summary>
        internal bool RecordPlacedLabels { get; set; }

        /// <inheritdoc cref="GridLabelMs"/>
        internal double CometLabelMs { get; private set; }

        /// <inheritdoc cref="GridLabelMs"/>
        internal double ObjectOverlayMs { get; private set; }

        /// <inheritdoc cref="GridLabelMs"/>
        internal double FixedMarkerMs { get; private set; }

        /// <inheritdoc cref="GridLabelMs"/>
        internal double InfoStripMs { get; private set; }

        /// <inheritdoc cref="GridLabelMs"/>
        internal double SearchPanelMs { get; private set; }

        // What the calling thread has allocated since the last layer, which the next starts from. Beside each layer's time,
        // so a paint that allocates a lot says which layer did (a traced run's account of a large paint).
        private long LayerAllocated()
        {
            var now = GC.GetAllocatedBytesForCurrentThread();
            var bytes = now - _layerBytesMark;
            _layerBytesMark = now;
            return bytes;
        }

        private long _layerBytesMark;

        internal long MapDrawBytes { get; private set; }
        internal long GridLabelBytes { get; private set; }
        internal long ConstellationNameBytes { get; private set; }
        internal long PlanetLabelBytes { get; private set; }
        internal long CometLabelBytes { get; private set; }
        internal long ObjectOverlayBytes { get; private set; }
        internal long FixedMarkerBytes { get; private set; }
        internal long InfoStripBytes { get; private set; }
        internal long SearchPanelBytes { get; private set; }

        /// <summary>
        /// What the map's draw and each layer drawn on it have allocated so far, cumulative, in kilobytes, in the shape of
        /// <see cref="LayerCosts"/>: the difference of two is a frame's.
        /// </summary>
        public SkyMapLayerCosts LayerKilobytes => new SkyMapLayerCosts(
            MapDrawBytes / 1024.0, GridLabelBytes / 1024.0, ConstellationNameBytes / 1024.0, PlanetLabelBytes / 1024.0,
            CometLabelBytes / 1024.0, ObjectOverlayBytes / 1024.0, FixedMarkerBytes / 1024.0, InfoStripBytes / 1024.0,
            SearchPanelBytes / 1024.0);

        private static double LayerElapsed(ref long mark)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var ms = System.Diagnostics.Stopwatch.GetElapsedTime(mark, now).TotalMilliseconds;
            mark = now;
            return ms;
        }

        /// <summary>
        /// Override in the GPU subclass to draw the <c>[O]</c> object overlay (ellipses
        /// for DSOs, crosses for named stars, plus labels with collision avoidance).
        /// Base implementation is a no-op: the software / TUI fallback does not render
        /// shape markers. GPU subclasses use
        /// <see cref="Overlays.OverlayEngine.GatherSkyMapOverlayCandidates"/> +
        /// <see cref="Overlays.OverlayEngine.ProjectSkyMapCandidatesInto"/> to compute
        /// per-frame items and <see cref="Overlays.OverlayEngine.PlaceLabels"/> for label
        /// placement, both shared with the FITS viewer.
        /// </summary>
        protected virtual void RenderObjectOverlay(
            ICelestialObjectDB db, RectF32 contentRect,
            float baseFontSize, SiteContext site, bool clipBelowHorizon, PlannerState plannerState,
            bool showAllOverlays)
        {
        }

        /// <summary>
        /// Override in the GPU subclass to draw committed observing-plan target markers
        /// (a small reticle + label per <see cref="SkyMapState.ScheduleTargets"/> entry,
        /// the active observation highlighted). Base implementation is a no-op; the
        /// software / TUI fallback does not render shape markers.
        /// </summary>
        protected virtual void RenderScheduleTargets(
            RectF32 contentRect, float baseFontSize,
            double ppr, float cx, float cy, SiteContext site, bool clipBelowHorizon)
        {
        }

        /// <summary>
        /// Override in the GPU subclass to draw mosaic panel outlines for pinned targets
        /// whose catalog shape exceeds the sensor FOV. Each panel is a thin semi-transparent
        /// rectangle at the panel's RA/Dec, sized by the sensor FOV.
        /// </summary>
        protected virtual void RenderMosaicPanels(
            RectF32 contentRect, double ppr, float cx, float cy)
        {
        }

        /// <summary>
        /// Override in the GPU subclass to draw the Stellarium-style mount reticle at
        /// the connected mount's current J2000 pointing. Base implementation is a no-op.
        /// Called after the object overlay so the reticle is drawn on top of catalog
        /// markers: the mount position should never be buried under label clutter.
        /// </summary>
        protected virtual void RenderMountOverlay(
            SkyMapMountOverlay mountOverlay, RectF32 contentRect,
            float baseFontSize, double ppr, float cx, float cy)
        {
        }

        /// <summary>
        /// Override in the GPU subclass to draw fixed-frame reticles (NCP, SCP, Zenith)
        /// and horizon cardinal labels (N, S, E, W). The pole/zenith reticles are
        /// clickable: click posts a <see cref="SkyMapSlewToObjectSignal"/> with the
        /// marker's current J2000 RA/Dec. Horizon-relative markers (Zenith, cardinals)
        /// should be gated on <see cref="SkyMapMode.Horizon"/> and <c>site.IsValid</c>.
        /// Base implementation is a no-op.
        /// </summary>
        protected virtual void RenderFixedPointMarkers(
            RectF32 contentRect, float baseFontSize,
            double ppr, float cx, float cy, SiteContext site)
        {
        }

        /// <summary>
        /// Override in GPU subclass to render to a cached texture.
        /// Base implementation fills background only.
        /// </summary>
        protected virtual void RenderSkyMap(
            ICelestialObjectDB db, RectF32 contentRect,
            DateTimeOffset viewingTime, double siteLat, double siteLon, SiteContext site,
            SkyMapDrawPhase phase = SkyMapDrawPhase.All)
        {
            if (phase is SkyMapDrawPhase.Lines)
            {
                // This fallback paints a ground and nothing else, and a ground is imagery.
                return;
            }

            // A backdrop view (the orrery's) has no ground: on the CPU surface it is the map's own star field through that view
            // (SkyMapRenderer's, the field the terminal map draws), and on a GPU host the override draws it through its pipeline.
            if (State.Backdrop is { } backdrop)
            {
                if (Renderer.Surface is RgbaImage image)
                {
                    SkyMapRenderer.DrawBackdropStars(image, db, backdrop,
                        contentRect.X + (contentRect.Width / 2), contentRect.Y + (contentRect.Height / 2), State.EffectiveMagnitudeLimit);
                }
                return;
            }

            double sunAltDeg = State.GetSunAltitudeDegCached(viewingTime, siteLat, siteLon);
            RenderLayout(Layout.Builder.Spacer().Bg(SkyMapState.SkyBackgroundColorForSunAltitude(sunAltDeg)), contentRect);
        }

        /// <summary>
        /// Records the line half of the map -- see <see cref="SkyMapDrawPhase"/> -- reusing the
        /// geometry the backdrop pass already wrote for this frame. Only a host that splits the two
        /// calls this, and only after it has drawn whatever goes between them.
        /// </summary>
        protected virtual void RenderSkyMapLines(RectF32 contentRect)
        {
        }

        // ── Text overlay methods (use native GPU DrawText, drawn on top of cached texture) ──

        /// <summary>
        /// Place grid labels where grid lines intersect the viewport edges,
        /// matching the FITS viewer WCS overlay approach.
        /// </summary>
        private void DrawGridLabels(RectF32 rect, float fontSize, double ppr, float cx, float cy, SiteContext site, bool clipBelowHorizon)
        {
            var fontPath = FontPath;
            var fov = State.FieldOfViewDeg;
            var viewMatrix = State.CurrentViewMatrix;

            var cacheHit = viewMatrix.Equals(_gridLabelsViewKey)
                && fov == _gridLabelsFovKey
                && rect.X == _gridLabelsRectXKey
                && rect.Y == _gridLabelsRectYKey
                && rect.Width == _gridLabelsRectWKey
                && rect.Height == _gridLabelsRectHKey
                && fontSize == _gridLabelsFontSizeKey;

            if (!cacheHit)
            {
                RebuildGridLabelsCache(rect, fontSize, ppr, cx, cy, fov);
                _gridLabelsViewKey = viewMatrix;
                _gridLabelsFovKey = fov;
                _gridLabelsRectXKey = rect.X;
                _gridLabelsRectYKey = rect.Y;
                _gridLabelsRectWKey = rect.Width;
                _gridLabelsRectHKey = rect.Height;
                _gridLabelsFontSizeKey = fontSize;
            }

            // A grid label sits where its line meets the edge of the view, and the layer palette floats
            // against an edge, so on the right-hand side labels land under it on almost every pan. The
            // palette recedes to 40 percent when idle, so a label under it is not covered but read
            // through, garbling the row it crosses (a "15h" through "Objects" on the deployed atlas,
            // 2026-09-17). Skipping it loses nothing: the line still runs under the palette and its
            // neighbours' labels say which hour it is. Only grid labels, because only they are pinned to
            // the edge the palette docks against; a sky-anchored name passes under it and out again.
            // The test is on the label's layout box rather than its measured text (chrome measurement is
            // ratcheted by ChromeMeasuresThroughTheEngineTests), so a label ending just short of the
            // palette can go too. The rect is where the palette landed LAST frame, since it is arranged
            // after this pass: a drag moves the gap one frame late, which does not show.
            var palette = LayerPaletteShown ? State.LayerPalette.PanelRect : default;
            var avoidPalette = palette.Width > 0f && palette.Height > 0f;

            foreach (var (x, y, w, h, label, ra, dec) in _gridLabelsCache)
            {
                if (avoidPalette
                    && x < palette.Right && x + w > palette.X
                    && y < palette.Bottom && y + h > palette.Y)
                {
                    continue;
                }

                // A label goes into the ground with its line: the grid is hidden there (SkyMapGpuGeometry.BelowHorizon).
                // Asked here rather than when the cache is built, which is keyed on the view while the ground turns with the clock.
                if (clipBelowHorizon && !site.IsAboveHorizon(ra, dec))
                {
                    continue;
                }

                DrawText(label.AsSpan(), fontPath,
                    x, y, w, h,
                    fontSize, GridLabelColor, TextAlign.Near, TextAlign.Near);
            }
        }

        private void RebuildGridLabelsCache(RectF32 rect, float fontSize, double ppr, float cx, float cy, double fov)
        {
            _gridLabelsCache.Clear();

            var raStep = fov switch { < 5 => 0.5, < 15 => 1.0, < 40 => 2.0, < 90 => 3.0, _ => 6.0 };
            var decStep = fov switch { < 5 => 5.0, < 15 => 10.0, < 40 => 15.0, _ => 30.0 };
            var labelH = fontSize * 1.3f;
            var margin = 4f;

            // RA labels: find where each constant-RA line crosses the viewport edge
            for (var ra = 0.0; ra < 24.0; ra += raStep)
            {
                if (FindEdgeCrossing(ra, true, rect, ppr, cx, cy, out var lx, out var ly, out var edge, out var atRa, out var atDec))
                {
                    var label = raStep < 1 ? $"{ra:F1}h" : $"{ra:F0}h";
                    // Place label near the edge crossing, offset inward
                    var textX = edge == Edge.Right ? lx - 45 : lx + margin;
                    var textY = edge == Edge.Bottom ? ly - labelH : ly + margin;
                    _gridLabelsCache.Add((textX, textY, 50, labelH, label, atRa, atDec));
                }
            }

            // Dec labels: find where each constant-Dec line crosses the viewport edge
            for (var dec = -90.0 + decStep; dec < 90.0; dec += decStep)
            {
                if (FindEdgeCrossing(dec, false, rect, ppr, cx, cy, out var lx, out var ly, out var edge, out var atRa, out var atDec))
                {
                    var label = dec >= 0 ? $"+{dec:F0}\u00B0" : $"{dec:F0}\u00B0";
                    var textX = edge == Edge.Right ? lx - 45 : lx + margin;
                    var textY = edge == Edge.Bottom ? ly - labelH : ly + margin;
                    _gridLabelsCache.Add((textX, textY, 50, labelH, label, atRa, atDec));
                }
            }
        }

        private enum Edge { Top, Bottom, Left, Right }

        // How many steps a grid line is traced in to find where it meets the view's edge, and the sine and cosine of each
        // step's varying coordinate as SkyMapState.RaDecToUnitVec takes them: the declination of a line of right ascension,
        // and the right ascension of a line of declination.
        private const int GridEdgeSteps = 80;
        private const float GridHours2RadF = MathF.PI / 12f;

        private static readonly (float Sin, float Cos)[] s_gridDecSamples = GridSamples(
            static i => MathF.SinCos(float.DegreesToRadians((float)(-90.0 + i * 180.0 / GridEdgeSteps))));

        private static readonly (float Sin, float Cos)[] s_gridRaSamples = GridSamples(
            static i => MathF.SinCos((float)(i * 24.0 / GridEdgeSteps * GridHours2RadF)));

        private static (float Sin, float Cos)[] GridSamples(Func<int, (float, float)> sample)
        {
            var samples = new (float Sin, float Cos)[GridEdgeSteps + 1];
            for (var i = 0; i <= GridEdgeSteps; i++)
            {
                samples[i] = sample(i);
            }
            return samples;
        }

        /// <summary>
        /// Trace a grid line and find where it crosses a viewport edge (entry or exit).
        /// For RA lines (isRA=true): traces Dec from -90 to +90 at constant RA.
        /// For Dec lines (isRA=false): traces RA from 0 to 24 at constant Dec.
        /// Returns the crossing point nearest to a viewport edge for label placement, and where it is on the sky.
        /// </summary>
        private bool FindEdgeCrossing(double value, bool isRA, RectF32 rect, double ppr,
            float cx, float cy, out float crossX, out float crossY, out Edge edge, out double crossRa, out double crossDec)
        {
            crossX = 0;
            crossY = 0;
            edge = Edge.Top;
            crossRa = 0;
            crossDec = 0;
            var prevRa = 0.0;
            var prevDec = 0.0;

            const int steps = GridEdgeSteps;
            var prevInside = false;
            var prevSx = 0f;
            var prevSy = 0f;
            var prevValid = false;

            // The line's fixed coordinate once, and the varying one from a table: the same unit vector
            // SkyMapState.RaDecToUnitVec makes from (ra, dec), float for float, without its two sines and cosines at every
            // one of the 81 steps of every line on every frame of a pan (a third of the labels' cost, 2026-11-25). The
            // projection below is SkyMapProjection.ProjectWithMatrix's, from that vector.
            var view = State.CurrentViewMatrix;
            var (sinFixed, cosFixed) = isRA
                ? MathF.SinCos((float)(value * GridHours2RadF))
                : MathF.SinCos(float.DegreesToRadians((float)value));
            var samples = isRA ? s_gridDecSamples : s_gridRaSamples;

            for (var i = 0; i <= steps; i++)
            {
                double ra, dec;
                if (isRA)
                {
                    ra = value;
                    dec = -90.0 + i * 180.0 / steps;
                }
                else
                {
                    ra = i * 24.0 / steps;
                    dec = value;
                }

                var (sinVar, cosVar) = samples[i];
                var (ux, uy, uz) = isRA
                    ? (cosVar * cosFixed, cosVar * sinFixed, sinVar)
                    : (cosFixed * cosVar, cosFixed * sinVar, sinFixed);
                var camX = view.M11 * ux + view.M12 * uy + view.M13 * uz;
                var camY = view.M21 * ux + view.M22 * uy + view.M23 * uz;
                var cosD = -(view.M31 * ux + view.M32 * uy + view.M33 * uz);
                if (cosD <= -0.99f)
                {
                    prevValid = false;
                    prevInside = false;
                    continue;
                }

                var k = 2.0 / (1.0 + cosD);
                var sx = cx + (float)(camX * k * ppr);
                var sy = cy - (float)(camY * k * ppr);

                var inside = sx >= rect.X && sx < rect.X + rect.Width
                          && sy >= rect.Y && sy < rect.Y + rect.Height;

                // Detect any crossing (entry or exit)
                if (prevValid && inside != prevInside)
                {
                    // Use the point that's inside the viewport
                    crossX = inside ? sx : prevSx;
                    crossY = inside ? sy : prevSy;
                    crossRa = inside ? ra : prevRa;
                    crossDec = inside ? dec : prevDec;

                    // Determine which edge based on the crossing point's position
                    var edgeX = crossX;
                    var edgeY = crossY;
                    var distTop = edgeY - rect.Y;
                    var distBot = rect.Y + rect.Height - edgeY;
                    var distLeft = edgeX - rect.X;
                    var distRight = rect.X + rect.Width - edgeX;
                    var minDist = Math.Min(Math.Min(distTop, distBot), Math.Min(distLeft, distRight));

                    if (minDist == distTop) edge = Edge.Top;
                    else if (minDist == distBot) edge = Edge.Bottom;
                    else if (minDist == distLeft) edge = Edge.Left;
                    else edge = Edge.Right;

                    return true;
                }

                prevSx = sx;
                prevSy = sy;
                prevRa = ra;
                prevDec = dec;
                prevInside = inside;
                prevValid = true;
            }

            return false;
        }


        private static readonly RGBAColor32 ConstellNameColor = new(0x60, 0x90, 0x60, 0xB0);

        /// <summary>
        /// Draw constellation names at the centroid of each constellation's boundary strips.
        /// </summary>
        // Cached constellation centroids. ConstellationBoundary.Table is static
        // so the centroids never change; computing once at first use avoids a
        // ~300-entry dictionary build + double foreach every frame (especially
        // noticeable at wide FOV where all ~88 constellations project on-screen).
        private static (Constellation Constellation, double AvgRA, double AvgDec, string Name)[]? _constellationCentroids;

        private static (Constellation, double, double, string)[] GetConstellationCentroids()
        {
            if (_constellationCentroids is not null) return _constellationCentroids;

            var sums = new Dictionary<Constellation, (double RaSum, double DecSum, int Count)>();
            foreach (var b in ConstellationBoundary.Table)
            {
                var midRA = (b.LowerRA + b.UpperRA) * 0.5;
                var midDec = b.LowerDec + 2.0; // approximate; offset above lower dec boundary
                if (!sums.TryGetValue(b.Constellation, out var c)) c = (0, 0, 0);
                sums[b.Constellation] = (c.RaSum + midRA, c.DecSum + midDec, c.Count + 1);
            }

            var result = new (Constellation, double, double, string)[sums.Count];
            var i = 0;
            foreach (var (c, s) in sums)
            {
                result[i++] = (c, s.RaSum / s.Count, s.DecSum / s.Count, c.ToName());
            }
            _constellationCentroids = result;
            return result;
        }

        private void DrawConstellationNames(RectF32 rect, float fontSize, double ppr, float cx, float cy,
            SiteContext site, bool clipBelowHorizon)
        {
            var fontPath = FontPath;
            var fov = State.FieldOfViewDeg;
            var viewMatrix = State.CurrentViewMatrix;

            var cacheHit = viewMatrix.Equals(_constellNamesViewKey)
                && fov == _constellNamesFovKey
                && rect.X == _constellNamesRectXKey
                && rect.Y == _constellNamesRectYKey
                && rect.Width == _constellNamesRectWKey
                && rect.Height == _constellNamesRectHKey
                && fontSize == _constellNamesFontSizeKey;

            if (!cacheHit)
            {
                RebuildConstellationNamesCache(rect, fontSize, ppr, cx, cy);
                _constellNamesViewKey = viewMatrix;
                _constellNamesFovKey = fov;
                _constellNamesRectXKey = rect.X;
                _constellNamesRectYKey = rect.Y;
                _constellNamesRectWKey = rect.Width;
                _constellNamesRectHKey = rect.Height;
                _constellNamesFontSizeKey = fontSize;
            }

            foreach (var (name, ra, dec, sx, sy, tw) in _constellNamesCache)
            {
                // Under the ground no name: the constellation's own lines are traced faintly there, its name is not.
                if (clipBelowHorizon && !site.IsAboveHorizon(ra, dec))
                {
                    continue;
                }
                DrawText(name.AsSpan(), fontPath,
                    sx - tw * 0.5f, sy - fontSize * 0.5f, tw + 4, fontSize * 1.2f,
                    fontSize, ConstellNameColor, TextAlign.Center, TextAlign.Center);
            }
        }

        private void RebuildConstellationNamesCache(RectF32 rect, float fontSize, double ppr, float cx, float cy)
        {
            var fontPath = FontPath;
            _constellNamesCache.Clear();
            foreach (var (_, avgRA, avgDec, name) in GetConstellationCentroids())
            {
                if (SkyMapProjection.ProjectWithMatrix(avgRA, avgDec, State.CurrentViewMatrix,
                    ppr, cx, cy, out var sx, out var sy)
                    && sx >= rect.X && sx < rect.X + rect.Width
                    && sy >= rect.Y && sy < rect.Y + rect.Height)
                {
                    var (tw, _) = Renderer.MeasureText(name, fontPath, fontSize);
                    _constellNamesCache.Add((name, avgRA, avgDec, sx, sy, tw));
                }
            }
        }

        private void DrawPlanetLabels(
            ICelestialObjectDB db, DateTimeOffset viewingTime, double siteLat, double siteLon,
            RectF32 rect, float fontSize, double ppr, float cx, float cy,
            SiteContext site, bool clipBelowHorizon)
        {
            var fontPath = FontPath;
            _planetDiscsThisFrame.Clear();

            foreach (var (planetIdx, ra, dec, aspect, vmag) in State.GetPlanetPositionsCached(viewingTime))
            {
                // Under the ground: no dot, disc or label, and nothing to click (the ground is opaque).
                if (clipBelowHorizon && !site.IsAboveHorizon(ra, dec))
                {
                    continue;
                }
                if (!SkyMapProjection.ProjectWithMatrix(ra, dec, State.CurrentViewMatrix, ppr, cx, cy, out var sx, out var sy))
                {
                    continue;
                }
                if (sx < rect.X || sx >= rect.X + rect.Width || sy < rect.Y || sy >= rect.Y + rect.Height)
                {
                    // The centre is off screen, so no dot and no label; but a large disc (the Moon at the atlas's half-degree
                    // field, a planet in the viewer's sky backdrop) still covers the view out to its REACH, and is drawn and
                    // hit there.
                    if (aspect is { } offCentre)
                    {
                        var reach = (float)(PlanetSpriteCache.DiscDiameterPx(offCentre, ppr) / 2 * PlanetDiscSprite.ExtentRadii(planetIdx));
                        if (sx + reach >= rect.X && sx - reach < rect.X + rect.Width && sy + reach >= rect.Y && sy - reach < rect.Y + rect.Height
                            && TryDrawPlanetDisc(offCentre, ra, dec, sx, sy, ppr, cx, cy, SkyMapState.PlanetDotRadius(planetIdx, vmag), out _))
                        {
                            _planetDiscsThisFrame.Add(planetIdx);
                        }
                    }
                    continue;
                }
                {
                    // Everything about a planet except where it is on screen is FIXED, so it is
                    // resolved once and kept: the display name (a DB lookup), the hit result, and the
                    // click delegate. Rebuilding those per planet per frame is ~30 allocations a frame
                    // on a path that runs on every pointermove -- an interpolated hit label, a closure
                    // over the screen position, and a delegate, plus a catalog lookup for a name that
                    // cannot change. Measured on the deployed build this layer was 2.91 ms/frame, 41%
                    // of the whole map render, against 0.38 ms for all 88 constellation names -- and
                    // those draw text the same way but register nothing, which is what points here
                    // rather than at the glyphs.
                    var label = GetPlanetLabel(db, planetIdx);
                    var name = label.Name;
                    var planetColor = SkyMapRenderer.GetPlanetColor(planetIdx);

                    // The textured disc once it is big enough on screen (A4), else the filled dot sized by its live
                    // magnitude (the Sun and Moon fixed). Below the threshold nothing about a sprite is touched.
                    var dotRadius = SkyMapState.PlanetDotRadius(planetIdx, vmag);
                    // The label starts past whatever was drawn: 10 px from a dot, clear of the sprite's reach (Saturn's rings past its globe).
                    var labelOffset = 10f;
                    if (aspect is { } shown && TryDrawPlanetDisc(shown, ra, dec, sx, sy, ppr, cx, cy, dotRadius, out var discRadius))
                    {
                        labelOffset = MathF.Max(labelOffset, (discRadius * (float)PlanetDiscSprite.ExtentRadii(planetIdx)) + 4f);
                        _planetDiscsThisFrame.Add(planetIdx);
                    }
                    else
                    {
                        FillCircle(sx, sy, dotRadius, planetColor);
                    }

                    DrawText(name.AsSpan(), fontPath,
                        sx + labelOffset, sy - fontSize, 100, fontSize * 1.2f,
                        fontSize, planetColor, TextAlign.Near, TextAlign.Center);

                    // Make the label clickable. The dot itself is already selectable via the map-wide
                    // click resolver (the planet pass hit-tests within ClickToleranceScreenPx of the
                    // dot), but the label text sits ~10px to the right and is ~100px wide -- well
                    // outside that tolerance -- so it was unclickable. Register a hit box over the
                    // label that synthesizes a click-select at the DOT position, so the same resolver
                    // selects the planet. Mirrors how catalog-object labels are made clickable.
                    //
                    // The delegate reads the position off the cached entry instead of capturing it,
                    // so it is allocated once rather than per frame. The click still uses THIS
                    // frame's position, because the entry is stamped just below.
                    label.ScreenX = sx;
                    label.ScreenY = sy;
                    RegisterLabel(sx + labelOffset, sy - fontSize, 100, fontSize * 1.2f,
                        label.Hit, label.OnClick);
                }
            }

            // Published only when it changed: the planet layer runs on every pointer move, and this allocates nothing otherwise.
            if (!State.PlanetDiscsDrawn.AsSpan().SequenceEqual(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_planetDiscsThisFrame)))
            {
                State.PlanetDiscsDrawn = [.. _planetDiscsThisFrame];
            }
        }

        // The bodies this frame painted as discs; render thread only, published to SkyMapState.PlanetDiscsDrawn.
        private readonly List<CatalogIndex> _planetDiscsThisFrame = [];

        /// <summary>
        /// Everything about a sky-anchored marker label that CANNOT change, resolved on first sight
        /// and kept: the name, the hit result, and the click delegate. Only
        /// <see cref="ScreenX"/> / <see cref="ScreenY"/> move, and they are re-stamped each frame so
        /// the one delegate reads the current position instead of a fresh closure capturing it.
        ///
        /// <para>Shared by the planet and comet layers, which were 41% and 17% of the map render
        /// respectively for exactly this reason -- rebuilding an interpolated hit string, a closure
        /// and a delegate per marker per frame on a path that runs on every pointermove.</para>
        /// </summary>
        private class MarkerLabelEntry
        {
            public MarkerLabelEntry(string name, string hitPrefix, SkyMapTab<TSurface> owner)
            {
                Name = name;
                Hit = new HitResult.ButtonHit(hitPrefix + name);
                OnClick = _ => owner.EmitSelectAt(ScreenX, ScreenY, InputModifier.None);
            }

            public string Name { get; }

            public HitResult Hit { get; }

            public Action<InputModifier> OnClick { get; }

            public float ScreenX;

            public float ScreenY;
        }

        private readonly Dictionary<CatalogIndex, MarkerLabelEntry> _planetLabels = [];

        private MarkerLabelEntry GetPlanetLabel(ICelestialObjectDB db, CatalogIndex planetIdx)
        {
            if (!_planetLabels.TryGetValue(planetIdx, out var label))
            {
                var name = planetIdx == CatalogIndex.Moon ? "Moon"
                    : planetIdx == CatalogIndex.Sol ? "Sun"
                    : db.TryLookupByIndex(planetIdx, out var obj) ? obj.DisplayName : "?";
                label = new MarkerLabelEntry(name, "SkyMapPlanetLabel:", this);
                _planetLabels[planetIdx] = label;
            }
            return label;
        }

        // A radiant is warm amber on the atlas's dark sky; Night takes the palette's accent (red, never blue) for the mark and
        // the body text for the name, which is what Night reads from.
        private static readonly RGBAColor32 ShowerColor      = new(0xFF, 0xB8, 0x5C, 0xFF);
        private static readonly RGBAColor32 ShowerLabelColor = new(0xFF, 0xD8, 0xA0, 0xFF);

        private readonly Dictionary<CatalogIndex, MarkerLabelEntry> _showerLabels = [];

        /// <summary>
        /// Draws the radiant of every shower active on the viewing night: a ring with eight rays (the way meteors fan out of
        /// it) and its name, the label clickable at the radiant like a planet's. The set comes from
        /// <see cref="SkyMapState.GetShowerRadiantsCached"/>, computed once per night.
        /// </summary>
        private void DrawShowerRadiants(
            DateTimeOffset viewingTime, RectF32 rect, float fontSize, double ppr, float cx, float cy,
            SiteContext site, bool clipBelowHorizon, IReadOnlySet<CatalogIndex>? pinnedIndices)
        {
            State.ShowerSiteLongitudeDeg = site.IsValid ? site.Longitude : 0.0;
            var radiants = State.GetShowerRadiantsCached(viewingTime);
            if (radiants.Length == 0)
            {
                return;
            }

            var night = GuiTheme.State == UiThemeState.Night;
            var markColor = night ? GuiTheme.Palette.Accent : ShowerColor;
            var nameColor = night ? GuiTheme.Palette.BodyText : ShowerLabelColor;
            var dpiScale = DpiScale;
            var ring = 5f * dpiScale;
            var rayInner = 7f * dpiScale;
            var rayOuter = 12f * dpiScale;

            foreach (var radiant in radiants)
            {
                var isPinned = pinnedIndices is not null && pinnedIndices.Contains(radiant.Index);
                if (!State.ShouldDrawShowerRadiant(isPinned))
                {
                    continue;
                }

                if (!SkyMapProjection.ProjectWithMatrix(radiant.RA, radiant.Dec, State.CurrentViewMatrix, ppr, cx, cy, out var sx, out var sy)
                    || sx < rect.X || sx >= rect.X + rect.Width
                    || sy < rect.Y || sy >= rect.Y + rect.Height)
                {
                    continue;
                }

                // Under the ground: no radiant, nothing to click (the ground is opaque).
                if (clipBelowHorizon && !site.IsAboveHorizon(radiant.RA, radiant.Dec))
                {
                    continue;
                }
                var mark = markColor;
                DrawCircle(sx, sy, ring, mark, 1.5f);
                for (var i = 0; i < 8; i++)
                {
                    var (sin, cos) = MathF.SinCos(i * MathF.PI / 4f);
                    DrawLine(sx + cos * rayInner, sy + sin * rayInner, sx + cos * rayOuter, sy + sin * rayOuter, mark);
                }

                if (!_showerLabels.TryGetValue(radiant.Index, out var entry))
                {
                    entry = new MarkerLabelEntry(radiant.Name, "SkyMapShowerLabel:", this);
                    _showerLabels[radiant.Index] = entry;
                }

                DrawText(radiant.Name.AsSpan(), FontPath, sx + rayOuter + 3f * dpiScale, sy - fontSize, 190f * dpiScale, fontSize * 1.2f,
                    fontSize, nameColor, TextAlign.Near, TextAlign.Center);
                entry.ScreenX = sx;
                entry.ScreenY = sy;
                RegisterLabel(sx + rayOuter + 3f * dpiScale, sy - fontSize, 190f * dpiScale, fontSize * 1.2f, entry.Hit, entry.OnClick);
            }
        }

        private static readonly RGBAColor32 CometColor      = new(0x88, 0xEE, 0xCC, 0xFF);
        private static readonly RGBAColor32 CometLabelColor = new(0xAA, 0xFF, 0xDD, 0xFF);

        /// <summary>
        /// Draw ephemeris-computed comet markers + labels, the comet twin of <see cref="DrawPlanetLabels"/>.
        /// Positions come from <see cref="SkyMapState.GetCometPositionsCached"/> (candidate set, cached per
        /// viewing time); only comets brighter than the zoom-aware limit draw. Each marker is a coma dot +
        /// ring + a short anti-solar tail, with a clickable name/mag label that selects the comet at its dot
        /// (routing through the same <see cref="SkyMapClickSelectSignal"/> resolver the planet labels use).
        /// </summary>
        private void DrawCometLabels(
            DateTimeOffset viewingTime, RectF32 rect, float fontSize,
            double ppr, float cx, float cy, SiteContext site, bool clipBelowHorizon,
            IReadOnlySet<CatalogIndex>? pinnedIndices = null)
        {
            var fontPath = FontPath;
            var comets = _plannerState?.Comets;
            if (comets is null)
            {
                return;
            }

            var markers = State.GetCometPositionsCached(comets, viewingTime);
            if (markers.Length == 0)
            {
                return;
            }

            var limit = Math.Max(SkyMapState.CometBaseMagnitudeLimit, State.EffectiveMagnitudeLimit);

            // Sun screen position, for the anti-solar tail direction. Sol lives in the planet cache (keyed
            // on the same viewing time). NaN when off-projection -- the tail is then simply skipped.
            var sunX = float.NaN;
            var sunY = float.NaN;
            foreach (var (pIdx, pRa, pDec) in State.GetPlanetPositionsCached(viewingTime))
            {
                if (pIdx == CatalogIndex.Sol)
                {
                    SkyMapProjection.ProjectWithMatrix(pRa, pDec, State.CurrentViewMatrix, ppr, cx, cy, out sunX, out sunY);
                    break;
                }
            }

            var dpiScale = DpiScale;

            foreach (var marker in markers)
            {
                // Layer toggle + magnitude limit, both bypassed by a pin. Rule lives in
                // SkyMapState.ShouldDrawCometMarker so it is testable without a renderer.
                var isPinned = pinnedIndices is not null && pinnedIndices.Contains(marker.Index);
                if (!SkyMapState.ShouldDrawCometMarker(State.ShowComets, isPinned, marker.VMag, limit))
                {
                    continue;
                }

                // This comet is on screen and its elements are old enough to put it degrees away, so
                // ask for the current-apparition set. Fire-and-forget, single-flight, and a no-op for
                // anything already upgraded, so calling it per drawn marker per frame is free; the
                // marker simply moves to the right place on a later frame once the fetch lands.
                if (marker.PositionUncertain)
                {
                    comets.RequestCurrentApparition(marker.Index);
                }
                if (!SkyMapProjection.ProjectWithMatrix(marker.RA, marker.Dec, State.CurrentViewMatrix,
                        ppr, cx, cy, out var sx, out var sy)
                    || sx < rect.X || sx >= rect.X + rect.Width
                    || sy < rect.Y || sy >= rect.Y + rect.Height)
                {
                    continue;
                }

                // Under the ground: no coma, tail or label, pinned or not (the ground is opaque).
                if (clipBelowHorizon && !site.IsAboveHorizon(marker.RA, marker.Dec))
                {
                    continue;
                }
                var comaColor = CometColor;
                var labelColor = CometLabelColor;

                // Anti-solar tail: a short segment from the coma pointing directly away from the Sun.
                if (!float.IsNaN(sunX))
                {
                    var tdx = sx - sunX;
                    var tdy = sy - sunY;
                    var tlen = MathF.Sqrt(tdx * tdx + tdy * tdy);
                    if (tlen > 1e-3f)
                    {
                        const float tailLen = 16f;
                        DrawLine(sx, sy, sx + tdx / tlen * tailLen, sy + tdy / tlen * tailLen, comaColor);
                    }
                }

                // Pinned halo behind the coma, the same ring a pinned DB object wears (geometry from the
                // shared OverlayEngine.PinnedHalo* constants). A comet has no catalog shape, so it takes
                // the floor radius, which is the circle branch the object overlay uses for a shapeless
                // target.
                if (isPinned)
                {
                    DrawCircle(sx, sy,
                        OverlayEngine.PinnedHaloMinSemiMajorPx * dpiScale * OverlayEngine.PinnedHaloScale,
                        OverlayEngine.PinnedHaloColor, OverlayEngine.PinnedHaloStrokePx);
                }

                // Coma: filled dot + a soft ring so it reads distinctly from a star/planet dot.
                FillCircle(sx, sy, 3f, comaColor);
                DrawCircle(sx, sy, 5f, comaColor, 1f);

                // Name + magnitude to the right, clickable (selects the comet at its dot). Mirrors how the
                // planet label registers a hit box that synthesises a click-select at the marker position.
                // "?" after the NAME when the element set is a revolution or more old, because what is
                // then uncertain is WHERE THE MARKER IS, not how bright it says the comet is. Measured
                // on 10P in 2026: our two-body propagation lands 9.3 degrees from Horizons after two
                // revolutions, while the magnitude agrees with Horizons to 0.03 mag. So the label
                // qualifies the dot the user is looking at, and leaves the number alone.
                // Cached exactly as the planet label is, and for the same measured reason: the hit
                // result, the click delegate and the display text would otherwise be rebuilt per
                // marker per frame, on a path that runs on every pointermove. The text is rebuilt
                // only when what it SAYS changes -- the magnitude is formatted to 0.1, so it is
                // stable across a whole gesture even though the underlying value drifts continuously.
                var entry = GetCometLabel(marker.Index, marker.Label);
                DrawText(entry.Text(marker.VMag, marker.PositionUncertain).AsSpan(), fontPath,
                    sx + 10, sy - fontSize, 170, fontSize * 1.2f,
                    fontSize, labelColor, TextAlign.Near, TextAlign.Center);

                entry.ScreenX = sx;
                entry.ScreenY = sy;
                RegisterLabel(sx + 10, sy - fontSize, 170, fontSize * 1.2f,
                    entry.Hit, entry.OnClick);
            }
        }

        /// <summary>
        /// A <see cref="MarkerLabelEntry"/> whose displayed text is not just its name: a comet shows
        /// its magnitude too, so the ONE thing it adds is a cache for that formatting.
        /// </summary>
        private sealed class CometLabelEntry(string label, SkyMapTab<TSurface> owner)
            : MarkerLabelEntry(label, "SkyMapCometLabel:", owner)
        {
            private string _text = string.Empty;
            private int _textMagTenths = int.MinValue;
            private bool _textUncertain;

            /// <summary>The rendered label, rebuilt only when the displayed magnitude (to 0.1) or the
            /// uncertainty marker actually changes -- never merely because the frame did.</summary>
            public string Text(double vMag, bool positionUncertain)
            {
                var tenths = (int)Math.Round(vMag * 10.0);
                if (tenths != _textMagTenths || positionUncertain != _textUncertain || _text.Length == 0)
                {
                    _textMagTenths = tenths;
                    _textUncertain = positionUncertain;
                    _text = $"{Name}{(positionUncertain ? "?" : "")}  {vMag:F1}m";
                }
                return _text;
            }
        }

        private readonly Dictionary<CatalogIndex, CometLabelEntry> _cometLabels = [];

        private CometLabelEntry GetCometLabel(CatalogIndex index, string label)
        {
            if (!_cometLabels.TryGetValue(index, out var entry) || entry.Name != label)
            {
                entry = new CometLabelEntry(label, this);
                _cometLabels[index] = entry;
            }
            return entry;
        }

        private static readonly RGBAColor32 TimeShiftColor = new(0x88, 0xCC, 0xFF, 0xFF);

        private void DrawInfoStrip(RectF32 rect, float fontSize,
            float cx, float cy, DateTimeOffset viewingTime, TimeSpan siteTimeZone, bool isTimeShifted)
        {
            var dpiScale = DpiScale;
            var fontPath = FontPath;
            // A button tall at least: the strip holds the time controls, which are the theme's buttons.
            var stripH = MathF.Max(24f, GuiTheme.Metrics.ButtonHeight) * dpiScale;
            var stripY = rect.Y + rect.Height - stripH;
            var backRect = new RectF32(rect.X, stripY, rect.Width, stripH);
            if (!_keptStripBack.TryGet(default, backRect, Scale, fontPath, GuiTheme.PaletteGeneration, out var back))
            {
                back = _keptStripBack.Keep(default, backRect, Scale, fontPath, GuiTheme.PaletteGeneration,
                    ArrangeLayout(Layout.Builder.Spacer().Bg(InfoPanelBg), backRect));
            }
            PaintLayout(back);

            // To the minute, shifted or not. The seconds are the top bar's clock, which ticks in its own rectangle; a
            // second count here would be a second clock, and one that stood still between the map's frames, which
            // are drawn when the sky has moved (GuiTimeCadence.SkyDrift) and not once a second.
            // Written out when the minute it names changes, not for every frame of that minute.
            var localTime = viewingTime.ToOffset(siteTimeZone);
            var timeTextFor = (localTime.Ticks / TimeSpan.TicksPerMinute, isTimeShifted, State.TimeOffset);
            if (_stripTimeText is null || timeTextFor != _stripTimeTextFor)
            {
                var text = isTimeShifted
                    ? $"{localTime:yyyy-MM-dd HH:mm}"
                    : $"{localTime:HH:mm}";

                // Append a compact signed offset chip while scrubbed (e.g. "(+2d 03h)") so the
                // absolute instant above is read as a deliberate offset from the live wall clock
                // (which stays visible in the global status bar). Only the scrub offset is shown;
                // a planner-set PlanningDate is already self-evident from the absolute date.
                if (State.TimeOffset != TimeSpan.Zero)
                {
                    text += $"  ({SkyMapState.FormatOffset(State.TimeOffset)})";
                }

                _stripTimeText = text;
                _stripTimeTextFor = timeTextFor;
            }
            var timeText = _stripTimeText;

            var fovText = State.FieldOfViewDeg < 1
                ? $"FOV: {State.FieldOfViewDeg * 60:F0}'"
                : $"FOV: {State.FieldOfViewDeg:F1}\u00B0";
            var skyHint = State.MilkyWayAvailable ? " [S]ky" : "";

            // The layer keys were listed here, bracketed, and that list is what the palette replaced:
            // it says the same letters in a panel that also shows which layers are ON and can be
            // CLICKED, which this line never could -- and a click is the only route at all on the
            // browser build's touch devices. Printing both is one legend too many in a strip that also
            // carries the coordinates, so the keys stay only while the panel is away, and then the
            // strip is also the one place that can say how to get it back.
            var layerHints = State.ShowLayerPalette
                ? "  [V] layers"
                : $"  [H]orizon [G]rid [A]lt/Az [B]oundaries [C]onst [O]bjects [D]ark [M]ount com[e]t{skyHint}  [V] panel";
            // Surfaced only while the view is actually off its reference, so the way back appears at
            // exactly the moment it is wanted instead of sitting in the strip as one more letter.
            // A pan near the pole rolls the frame by design and this is the only route back.
            var rollDeg = double.RadiansToDegrees(SkyMapState.NormalizeSignedAngle(State.CenterRoll));
            var levelHint = Math.Abs(rollDeg) >= 1.0 ? $"  [L]evel ({rollDeg:+0;-0}°)" : "";
            // Limiting magnitude actually rendered (FOV-aware; grows as you zoom in). Gives the
            // +/- magnitude-floor keys visible feedback, which they previously lacked.
            var magText = $"Lim mag {State.EffectiveMagnitudeLimit:F1}";
            // The view's frame is the switch at the strip's left (BuildModeSwitch), in words; [P] stays in the readout
            // whatever the palette is doing, since the frame is the map's MODE, not one of its layers, so it is not in
            // the table the panel renders.
            var position = $"RA: {State.CenterRA:F2}h  Dec: {State.CenterDec:F1}\u00B0";
            // The time on the right, blue when time-shifted, inside its controls (SkyMapTab.TimeControls): the
            // steps the arrow keys take either side of it, a press on the time for the night's landmarks, and
            // Now while scrubbed. The info text takes what they leave, so the two can no longer overlap.
            var timeColor = isTimeShifted ? TimeShiftColor : InfoText;
            var stripFont = fontSize * 0.85f;
            var stripRect = new RectF32(rect.X + 8, stripY, rect.Width - 16, stripH);
            var scrubbed = State.TimeOffset != TimeSpan.Zero;

            // The readout is packed from the left and the time controls from the right, and a row packed from both ends
            // draws over itself once the window is narrower than the two together (it did, from about 1100 px). So the
            // strip gives things up until what is left fits, on the engine's measurement of the row: the readout a part
            // at a time, then the steps either side of the time down to the hour, then those. The time is measured at the
            // width its button keeps for a scrubbed date, which is what the button takes of the room when it can.
            //
            // The row is the controls and the readout side by side, so its width is the controls' (the same for every
            // frame of a pan, and kept: StripControlsWidth) plus the readout's own, which is the one part that changes
            // as the view moves. Each readout is written when the one before it did not fit.
            //
            // The controls are measured with Now whether or not the view is scrubbed: measured without it, the press that took
            // the view off live brought Now in and, in a strip with room for every step but not for Now as well, took the
            // outer steps away, under the pointer aimed at the next one (DejaVu Sans at 1.5x on a 1000 px strip, #2611).
            ReadOnlySpan<(int Readout, int Steps)> fits =
            [
                (0, 3), (1, 3), (2, 3), (3, 3), (4, 3), (4, 1), (4, 0),
            ];
            var fit = fits[^1];
            var info = "";
            var readoutAt = -1;
            var readoutWidth = 0f;
            foreach (var candidate in fits)
            {
                if (candidate.Readout != readoutAt)
                {
                    readoutAt = candidate.Readout;
                    // What the readout says with less and less room, least needed first: the key hints (the palette
                    // and F1 say them), the limiting magnitude, the position, the field, and then nothing.
                    info = readoutAt switch
                    {
                        0 => $"{position}    {fovText}    {magText}    [P] view{layerHints}{levelHint}",
                        1 => $"{position}    {fovText}    {magText}",
                        2 => $"{position}    {fovText}",
                        3 => fovText,
                        _ => "",
                    };
                    readoutWidth = Layout.Engine.Measure(
                        Layout.Builder.Text(info, stripFont, trim: TextTrim.None).WAuto(),
                        new Layout.Size<float>(float.MaxValue, stripH), MeasureContext(scale: DesignScale.One)).Width;
                }

                if (StripControlsWidth(candidate.Steps, timeColor, stripFont, dpiScale, stripH) + readoutWidth <= stripRect.Width)
                {
                    fit = candidate;
                    break;
                }
            }

            // The strip's own tree holds the mode switch and the time controls, and the readout is drawn into the room
            // it leaves: the tree is the same one until the mode, the time's text or the room changes, so it is kept
            // across the frames of a pan (KeptLayout). The mode is in the key because the switch shows it.
            var stripKey = new InfoStripKey(State.Mode, timeText, timeColor, stripFont, dpiScale, fit.Steps, scrubbed);
            if (!_keptInfoStrip.TryGet(stripKey, stripRect, Scale, fontPath, GuiTheme.PaletteGeneration, out var arranged))
            {
                arranged = _keptInfoStrip.Keep(stripKey, stripRect, Scale, fontPath, GuiTheme.PaletteGeneration,
                    ArrangeLayout(
                        Layout.Builder.HStack(
                            BuildModeSwitch(stripFont / dpiScale),
                            Layout.Builder.Spacer().WFixed(8f),
                            Layout.Builder.Fill(key: InfoStripTextKey).WStar(),
                            TimeControlsGroup(BuildTimeControls(timeText, timeColor, stripFont / dpiScale, stepsPerSide: fit.Steps)))
                            .CrossCenter(),
                        stripRect));
                RememberTimeButton(arranged);
            }
            PaintLayout(arranged);

            // Clipped to its own slot besides: a readout a digit wider than the one measured ends at the controls, never
            // over them.
            var infoRect = ArrangedFills.RectOf(arranged, InfoStripTextKey);
            if (info.Length > 0 && infoRect.Width > 0f)
            {
                PushClip(infoRect.X, stripY, infoRect.Width, stripH);
                DrawText(info.AsSpan(), fontPath,
                    infoRect.X, stripY, infoRect.Width, stripH,
                    stripFont, InfoText, TextAlign.Near, TextAlign.Center);
                PopClip();
            }
        }

        private const string InfoStripTextKey = "skymap-info-text";

        // Everything the strip's tree is built from: the mode its switch shows, the time's text and colour, the sizes,
        // how many steps there is room for, and whether the view is scrubbed (which adds Now).
        private readonly record struct InfoStripKey(
            SkyMapMode Mode, string TimeText, RGBAColor32 TimeColor, float FontSize, float DpiScale, int Steps, bool Scrubbed);

        private KeptLayout<InfoStripKey> _keptInfoStrip;
        private KeptLayout<int> _keptStripBack;

        /// <summary>How many times the info strip's tree was built (<see cref="KeptLayout{TKey}.Builds"/>).</summary>
        internal int InfoStripBuilds => _keptInfoStrip.Builds;

        // The strip's time as text, and the minute, shift and offset it was written for.
        private string? _stripTimeText;
        private (long Minute, bool Shifted, TimeSpan Offset) _stripTimeTextFor;

        // The width the strip's controls take with this many steps a side: the mode switch, its gap and the time
        // controls at the widest time they show, Now among them, on the engine's measurement of them as a row. The same for every frame
        // until a size or the theme changes, so measured once for each count of steps.
        private readonly record struct StripControlsKey(RGBAColor32 TimeColor, float FontSize, float DpiScale, float StripHeight, int PaletteGeneration, string? FontPath);

        private StripControlsKey _stripControlsFor;
        private readonly float[] _stripControlsWidth = [float.NaN, float.NaN, float.NaN, float.NaN];

        private float StripControlsWidth(int steps, RGBAColor32 timeColor, float stripFont, float dpiScale, float stripH)
        {
            var key = new StripControlsKey(timeColor, stripFont, dpiScale, stripH, GuiTheme.PaletteGeneration, FontPath);
            if (key != _stripControlsFor)
            {
                _stripControlsFor = key;
                Array.Fill(_stripControlsWidth, float.NaN);
            }

            ref var width = ref _stripControlsWidth[Math.Clamp(steps, 0, _stripControlsWidth.Length - 1)];
            if (float.IsNaN(width))
            {
                var row = Layout.Builder.HStack(
                        BuildModeSwitch(stripFont / dpiScale),
                        Layout.Builder.Spacer().WFixed(8f),
                        TimeControlsGroup(BuildTimeControls(TimeTextWidthSample, timeColor, stripFont / dpiScale, stepsPerSide: steps, showNow: true))
                            .WAuto())
                    .CrossCenter().WAuto();
                width = Layout.Engine.Measure(
                    row, new Layout.Size<float>(float.MaxValue, stripH), MeasureContext()).Width;
            }

            return width;
        }

        /// <summary>The mode switch's segments, by name, for a host or an inspector.</summary>
        internal const string ModeHorizonAction = "SkyMapMode:AltAz";

        /// <inheritdoc cref="ModeHorizonAction"/>
        internal const string ModeEquatorialAction = "SkyMapMode:Equatorial";

        // The chosen segment carries the map's own warm title ink on a lifted panel, so the frame in force reads at a
        // glance against the starfield; the other is the strip's plain text, a press away.
        private static readonly RGBAColor32 ModeSelectedFill = new(0x37, 0x48, 0x5C, 0xFF);
        private static readonly RGBAColor32 ModeSelectedInk = new(0xE8, 0xDC, 0xB4, 0xFF);

        /// <summary>
        /// Switches the view's frame, as P does: Horizon (alt-az, the horizon kept parallel to the window) or Equatorial
        /// (celestial north up). Either way the new frame is established by a level, since nothing else takes a roll
        /// a pan left in Equatorial back.
        /// </summary>
        private void SwitchMode(SkyMapMode mode)
        {
            if (State.Mode == mode)
            {
                return;
            }

            State.Mode = mode;
            State.RequestLevelToReference();
            State.NeedsRedraw = true;
        }

        /// <summary>
        /// The view's frame, shown and switched in words at the status strip's left: "Alt/Az" or "Equatorial". It was
        /// a bracketed two-letter code mid-strip ("[AZ]  [P]roj", which also misnamed the frame a projection), and
        /// nothing in it said which mode was in force at a glance (the owner, 2026-10-12). Device-pixel sizes, as the
        /// strip's; each segment as wide as the wider label plus a margin either side, measured by the engine, so
        /// neither is cut and the two read as one control.
        /// </summary>
        /// <remarks>
        /// The measure is a stop-gap: a ButtonGroup has no "every segment as wide as the widest label" of its own
        /// (SegmentWidth is fixed or shared), so it is worked out here, as the viewer's transport bar works out its view
        /// switch. That option belongs in DIR.Lib's ButtonGroupStyle, where both would drop their measure.
        /// </remarks>
        private Layout.Node BuildModeSwitch(float fontSize)
        {
            var padX = 6f;
            // The engine's measure is in device pixels; the group's segment width is in design units.
            var widest = Layout.Engine.Measure(
                Layout.Builder.Text("Equatorial", fontSize, trim: TextTrim.None).PadX(padX),
                new Layout.Size<float>(float.MaxValue, float.MaxValue), MeasureContext()).Width / DpiScale;
            ReadOnlySpan<Layout.ButtonGroupOption<SkyMapMode>> modes =
            [
                new(SkyMapMode.Horizon, "Alt/Az") { Hit = new HitResult.ButtonHit(ModeHorizonAction), Tooltip = "Horizon kept level (P)" },
                new(SkyMapMode.Equatorial, "Equatorial") { Hit = new HitResult.ButtonHit(ModeEquatorialAction), Tooltip = "Celestial north up (P)" },
            ];
            var style = new Layout.ButtonGroupStyle(ModeSelectedFill, InfoPanelBg, ModeSelectedInk, InfoText, GuiTheme.Hover(InfoPanelBg))
            {
                Gap = 2f,
                CornerRadius = 3f,
                InsetFraction = 0.8f,
                SegmentWidth = widest,
            };
            // The strip's full height: a group's cells fill the height they are given, and a group left to size itself
            // in a row of automatic height is given none, so it painted nothing and took no press.
            return Layout.Builder.ButtonGroup(modes, State.Mode, SwitchMode, style, fontSize).HStar();
        }

        // ── Milky Way texture loading ──

        /// <summary>
        /// Tries to load the Milky Way texture from <c>milkyway.bgra.lz</c> next to the executable.
        /// The file is lzip-compressed (supports multi-member via <c>lzip -m</c>). After the lzip
        /// header, the first 8 bytes are a little-endian int32 width + int32 height, followed by
        /// <c>width * height * 4</c> raw BGRA pixels. Calls <see cref="OnMilkyWayLoaded"/> on success.
        /// </summary>
        protected void TryLoadMilkyWayTexture()
        {
            var texturePath = Path.Combine(AppContext.BaseDirectory, MilkyWayFileName);
            if (!File.Exists(texturePath))
            {
                Logger?.LogInformation("Milky Way texture not found at {Path}", texturePath);
                return;
            }

            // Decode (file read + lzip decompress, ~270 ms) on a background thread so it never
            // blocks the first sky-map frame; the decoded buffer is returned through the Task and
            // TryApplyPendingMilkyWay does the GPU upload on a later render frame. The inner
            // try/catch returns null on a bad/corrupt file (logged) so a failure reads as "no
            // Milky Way" instead of tearing down the process.
            var task = Task.Run<MilkyWayTextureFile?>(() =>
            {
                try
                {
                    Logger?.LogInformation("Loading Milky Way texture from {Path}", texturePath);
                    // The header parse and its validation live in MilkyWayTextureFile, shared with the
                    // web build's PNG bake; a bad file throws InvalidDataException into the catch below.
                    var decoded = MilkyWayTextureFile.Decode(File.ReadAllBytes(texturePath));
                    Logger?.LogInformation("Milky Way texture {Width}x{Height} decompressed ({RawSize} bytes)",
                        decoded.Width, decoded.Height, decoded.Raw.Length);
                    return decoded;
                }
                catch (Exception ex)
                {
                    Logger?.LogWarning(ex, "Failed to load Milky Way texture from {Path}", texturePath);
                    return null;
                }
            });
            _milkyWayLoadTask = task;

            // Wake the NeedsRedraw-gated render loop once the decode finishes so the next frame's
            // TryApplyPendingMilkyWay observes the completed Task and uploads. The continuation
            // runs after completion, so the Task is guaranteed observable when NeedsRedraw is set.
            _ = task.ContinueWith(_ => State.NeedsRedraw = true, TaskScheduler.Default);
        }

        /// <summary>
        /// Render-thread half of the async Milky Way load: once the background decode Task has
        /// completed, read its result and upload the texture (via <see cref="OnMilkyWayLoaded"/>),
        /// then drop the Task so the upload happens exactly once. Cheap no-op while the decode is
        /// still in flight. Keeps the GPU upload on the render thread; mirrors the Tycho-2 swap.
        /// The Task is kept, and the upload asked for again on a later frame, when the upload says the
        /// display device could not take it YET (a stuck GPU): dropping it first, as this used to, lost
        /// the Milky Way for the rest of the process on one failed upload.
        /// </summary>
        protected void TryApplyPendingMilkyWay()
        {
            if (_milkyWayLoadTask is not { IsCompleted: true } task)
            {
                return;
            }

            // IsCompletedSuccessfully filters out a faulted/cancelled decode; a null result is the
            // already-logged "bad file" path. Reading .Result on a completed Task does not block.
            if (task.IsCompletedSuccessfully && task.Result is { } decoded)
            {
                if (!OnMilkyWayLoaded(decoded.Bgra, decoded.Width, decoded.Height))
                {
                    State.NeedsRedraw = true;
                    return;
                }
                Logger?.LogInformation("Milky Way texture loaded, available={Available}", State.MilkyWayAvailable);
            }
            _milkyWayLoadTask = null;
        }

        /// <summary>
        /// Called when the Milky Way BGRA texture has been decompressed and is ready for upload.
        /// Override in the GPU subclass to create a Vulkan texture. Returns false to be called again on
        /// a later frame, for a display device that cannot take the upload yet; true when it is done with
        /// it, uploaded or given up on (an upload that fails for good must not be retried every frame).
        /// </summary>
        protected virtual bool OnMilkyWayLoaded(ReadOnlySpan<byte> bgraData, int width, int height) => true;

        // ── Input handling ──

        public override bool HandleInput(InputEvent evt)
        {
            // Any PRESS retires the hover wash, and one line covers three cases that have no signal
            // of their own. A DIR.Lib DragCapture begins with a press and then takes every move
            // straight to itself, so the tab would stop being told where the pointer is and the wash
            // would sit on whatever it last resolved; a tab switch IS a press, on the tab button; and
            // a press on the sky is the user acting rather than asking what a click would take, which
            // is the only question the wash answers. (Leaving the map needs nothing: the resolver
            // already returns null outside the content rect. Leaving the WINDOW is undetectable --
            // InputEvent has no leave event at all.)
            if (evt is InputEvent.MouseDown)
            {
                ClearHoverTarget();
            }

            // A driven view is not this map's to move, so every gesture that would move it is left
            // UNHANDLED for the host that owns it -- the viewer pans and zooms the photograph, and the
            // sky follows from where that lands. What still reaches here is the pointer's position, which
            // holds the palette's fade open; its grip's drag is declared on the grip (#1513) and goes
            // through the host's router.
            if (State.ViewDrivenExternally)
            {
                if (evt is InputEvent.MouseMove(var mx, var my))
                {
                    NotePalettePointer(mx, my);
                }
                return false;
            }

            return HandleOwnedInput(evt);
        }

        private bool HandleOwnedInput(InputEvent evt) => State.Orrery.IsOpen ? HandleOrreryInput(evt) : evt switch
        {
            InputEvent.Scroll(var scrollY, var mx, var my, _) => HandleZoom(scrollY, mx, my),
            InputEvent.Pinch p => HandlePinchZoom(p.Scale, p.X, p.Y, p.Source),
            InputEvent.PinchEnd => HandlePinchEnd(),
            InputEvent.MouseDown(var x, var y, _, var mods, _) => HandleDragStart(x, y, mods),
            InputEvent.MouseUp(var x, var y, _) => HandleMouseUp(x, y),
            InputEvent.MouseMove(var x, var y) => HandleMouseMove(x, y),
            InputEvent.KeyDown(var key, var modifiers) => HandleKey(key, modifiers),
            _ => false
        };

        private bool HandleMouseUp(float x, float y)
        {
            // Distinguish a click (emit select signal) from the end of a pan drag.
            TryEmitClickSelect(x, y);
            return HandleDragEnd();
        }

        /// <summary>
        /// Routes a move: a pan while the sky is dragged, else the hover. The palette only notes the pointer here
        /// (its fade); its grip's drag is the router's (#1513), so a palette drag never reaches this and cannot
        /// also pan the sky under it.
        /// </summary>
        private bool HandleMouseMove(float x, float y)
        {
            NotePalettePointer(x, y);

            // A drag is moving the sky, not inspecting it: the object under the cursor changes with
            // every frame of it and the answer would be stale before it was drawn.
            if (State.IsDragging && !State.IsPinching)
            {
                ClearHoverTarget();
                return HandleDrag(x, y);
            }

            // Hover NEVER consumes the move -- it is something the map notices on the way past, so a
            // host with its own use for the position still gets it. A host that owns the SELECTION
            // (HostSelectAt) owns the wash too: it resolves the pointer through this map's resolver and
            // rings the object with this map's shape solver, so a wash of this map's own would be a
            // second wash on the same object, and of a different size where the host's ring rule and
            // this map's spot rule differ (NGC 346 wore both, 2026-09-22).
            if (HostSelectAt is null)
            {
                TrackHoverPointer(x, y);
            }
            return false;
        }

        /// <summary>Tells the palette where the pointer is, which holds its fade open while it is over the panel.</summary>
        internal void NotePalettePointer(float x, float y) => State.LayerPalette.NotePointer(x, y);

        /// <summary>Toggling a layer counts as engagement, so the panel does not fade under the click.</summary>
        private void ToggleLayerFromPalette(SkyMapLayer layer)
        {
            layer.Toggle(State);
            State.LayerPalette.NoteEngaged();
        }

        private bool HandlePinchZoom(float scale, float centerX, float centerY, PinchSource source)
        {
            _sincePinch.Restart(); // keep the wheel-dedup grace window fresh for the whole gesture
            if (!State.IsPinching)
            {
                // Pinch start: suppress drag, undo any drag the first finger caused, and cancel the
                // click-vs-drag gesture (the first finger's release must not fire a click-select).
                State.IsPinching = true;
                _mapGesture.Cancel();
                if (State.IsDragging)
                {
                    var (startRA, startDec) = State.DragStartCenter;
                    State.CenterRA = startRA;
                    State.CenterDec = startDec;
                    State.IsDragging = false;
                }
            }

            // Convert relative per-frame pinch scale to proportional zoom (scale ~1.01/frame → small step).
            // A touchscreen pinch carries a real on-screen finger midpoint, so anchor the zoom there.
            // A touchpad pinch's coords don't map to the screen, so zoom around the view CENTRE
            // (spin-free, like the wheel) -- the renderer has already tagged the source for us.
            return source == PinchSource.Touchscreen
                ? HandleZoomByFactor(1.0 / scale, centerX, centerY)
                : HandleZoomByFactor(1.0 / scale);
        }

        private bool HandlePinchEnd()
        {
            State.IsPinching = false;
            return true;
        }

        // Runaway-zoom flood detector. Zoom events arriving faster than any human could scroll
        // (a stuck wheel, or a Windows precision touchpad firing both FingerMotion AND MouseWheel for
        // one gesture) ramp the FOV every frame until a wide-FOV frame wedges the GPU. We log one
        // warning per burst so a recurrence is instantly visible in the log instead of inferred from
        // the FOV ramp. Stopwatch is a monotonic elapsed timer (input pacing), not a wall-clock read.
        private readonly System.Diagnostics.Stopwatch _zoomFloodWindow = System.Diagnostics.Stopwatch.StartNew();
        private int _zoomEventsInWindow;
        private const int ZoomFloodWarnThreshold = 20; // >20 zoom events in <200ms (~100/s) is not a human

        // Trackpad-pinch dedup: a Windows precision touchpad fires both FingerMotion (pinch) AND
        // MouseWheel for one zoom gesture. Track the time since the last pinch event so the wheel path
        // can ignore the duplicate wheel zoom during a pinch and for a short grace window after it
        // (trailing OS-momentum wheel events). Not started until the first pinch, so a plain mouse
        // wheel before any pinch is never suppressed.
        private readonly System.Diagnostics.Stopwatch _sincePinch = new();
        private const long PinchWheelGraceMs = 300;

        // Keyboard zoom (Ctrl +/-) FOV multipliers: < 1 zooms in (smaller FOV), > 1 zooms out.
        // ~20% per press; centre-anchored like the wheel, so it never spins.
        private const double KeyboardZoomInFactor = 0.8;
        private const double KeyboardZoomOutFactor = 1.25;

        private bool HandleZoom(float scrollY, float mouseX, float mouseY)
        {
            // While a pinch is active -- or just ended -- the simultaneous mouse-wheel events are the
            // OS's duplicate of the same trackpad gesture, so ignore them. This is the targeted fix for
            // the dual-fire FOV runaway; a pure mouse wheel with no pinch is unaffected.
            if (State.IsPinching || (_sincePinch.IsRunning && _sincePinch.ElapsedMilliseconds < PinchWheelGraceMs))
            {
#if DEBUG
                Logger?.LogDebug("SkyMap wheel zoom ignored (trackpad pinch active/recent); scrollY={ScrollY:F2}", scrollY);
#endif
                return true; // consume the duplicate wheel event without zooming
            }

            // Scale proportionally to scroll magnitude, each unit ≈ 15% zoom.
            // Wheel zoom anchors at the view CENTRE (not the cursor) so it never swings RA and can't
            // spin near the pole/zenith. mouseX/mouseY are intentionally unused here.
            var factor = Math.Pow(0.85, scrollY);
            return HandleZoomByFactor(factor);
        }

        // A null anchor zooms around the view CENTRE: only the FOV changes, the centre stays put.
        // Because the centre's RA never moves, the view can't roll, so this is spin-free even at the
        // pole / zenith (the old cursor-anchored path recomputed the centre, and near the pole that
        // swung RA and spun the field). A non-null anchor keeps the sky point under the anchor fixed
        // on screen -- used only for a touchscreen finger pinch, where the anchor is a real on-screen
        // location the user is touching.
        private bool HandleZoomByFactor(double factor, float? anchorX = null, float? anchorY = null)
        {
            var oldFovDeg = State.FieldOfViewDeg;

            if (anchorX is { } ax && anchorY is { } ay)
            {
                // Anchored zoom: keep the sky position under the anchor fixed.
                var ppr = SkyMapProjection.PixelsPerRadian(_contentHeight, State.FieldOfViewDeg);
                var screenCx = _contentX + _contentWidth * 0.5f;
                var screenCy = _contentY + _contentHeight * 0.5f;

                // Sky position under the anchor before zoom
                var (anchorRA, anchorDec) = SkyMapProjection.UnprojectWithMatrix(
                    ax, ay, State.CurrentViewMatrix, ppr, screenCx, screenCy);

                // Apply zoom
                State.FieldOfViewDeg = Math.Clamp(State.FieldOfViewDeg * factor, 0.5, 180.0);

                // Recompute ppr after zoom and find where the anchor sky position would end up
                var newPpr = SkyMapProjection.PixelsPerRadian(_contentHeight, State.FieldOfViewDeg);
                SkyMapProjection.ProjectWithMatrix(anchorRA, anchorDec, State.CurrentViewMatrix,
                    newPpr, screenCx, screenCy, out var newMx, out var newMy);

                // Shift the view center so the anchor sky position stays under the anchor
                // by unprojecting the delta
                if (!float.IsNaN(newMx))
                {
                    var (centerRA, centerDec) = SkyMapProjection.UnprojectWithMatrix(
                        screenCx + (ax - newMx), screenCy + (ay - newMy),
                        State.CurrentViewMatrix, newPpr, screenCx, screenCy);
                    State.CenterRA = centerRA;
                    State.CenterDec = centerDec;
                    State.NormalizeCenter();
                }
            }
            else
            {
                // Centre-anchored: FOV only, centre untouched (no RA swing => no spin).
                State.FieldOfViewDeg = Math.Clamp(State.FieldOfViewDeg * factor, 0.5, 180.0);
            }

            State.NeedsRedraw = true;

            // Flood detection (see fields above): one-shot warning per burst when zoom events arrive
            // impossibly fast: the signature of the touchpad-dual-fire / stuck-scroll FOV runaway.
            if (_zoomFloodWindow.ElapsedMilliseconds > 200)
            {
                _zoomFloodWindow.Restart();
                _zoomEventsInWindow = 0;
            }
            if (++_zoomEventsInWindow == ZoomFloodWarnThreshold)
            {
                Logger?.LogWarning(
                    "SkyMap zoom flood: {Count}+ events in <200ms (FOV {Old:F1} -> {New:F1} deg) - likely a stuck scroll / touchpad dual-fire, not user input.",
                    _zoomEventsInWindow, oldFovDeg, State.FieldOfViewDeg);
            }
#if DEBUG
            Logger?.LogDebug("SkyMap zoom: factor={Factor:F3} FOV {Old:F1} -> {New:F1} deg", factor, oldFovDeg, State.FieldOfViewDeg);
#endif
            return true;
        }

        private bool HandleDragStart(float x, float y, InputModifier modifiers = InputModifier.None)
        {
            // Modal swallows click-outside via its backdrop region, so this only runs
            // for clicks on the map itself when the modal is closed. Modifiers are
            // captured here (mouse-down) and replayed on the mouse-up click-select,
            // since InputEvent.MouseUp does not carry them.
            RememberMouseDown(x, y, modifiers);
            State.IsDragging = true;
            State.DragStart = (x, y);
            State.DragStartCenter = (State.CenterRA, State.CenterDec);
            State.DragStartViewMatrix = State.CurrentViewMatrix;
            return true;
        }

        private bool HandleDragEnd()
        {
            State.IsDragging = false;
            State.NeedsRedraw = true;
            return true;
        }

        private bool HandleDrag(float x, float y)
        {
            // Latch the click-vs-drag gesture (a pan that wanders back over its start stays a drag).
            _mapGesture.Update(x, y);

            // Both points are taken in the frame the PRESS found, so every step is measured from the press and a
            // drag cannot accumulate error; what the step does with them is the mode's (SkyMapState.Pan): a rigid
            // rotation in Equatorial, an alt-az pan that keeps the horizon level in Horizon.
            var ppr = SkyMapProjection.PixelsPerRadian(_contentHeight, State.FieldOfViewDeg);
            var screenCx = _contentX + _contentWidth * 0.5f;
            var screenCy = _contentY + _contentHeight * 0.5f;

            var (startX, startY) = State.DragStart;
            var startMatrix = State.DragStartViewMatrix;
            var (ra1, dec1) = SkyMapProjection.UnprojectWithMatrix(startX, startY, startMatrix, ppr, screenCx, screenCy);
            var (ra2, dec2) = SkyMapProjection.UnprojectWithMatrix(x, y, startMatrix, ppr, screenCx, screenCy);
            var grabbed = SkyMapState.RaDecToUnitVec(ra1, dec1);
            var underPointer = SkyMapState.RaDecToUnitVec(ra2, dec2);

            State.Pan(
                new System.Numerics.Vector3(grabbed.X, grabbed.Y, grabbed.Z),
                new System.Numerics.Vector3(underPointer.X, underPointer.Y, underPointer.Z));
            return true;
        }

        private bool HandleKey(InputKey key, InputModifier modifiers = InputModifier.None)
        {
            var fineStep = (modifiers & InputModifier.Shift) != 0;
            var ctrl = (modifiers & InputModifier.Ctrl) != 0;

            switch (key)
            {
                // The large picture is what Escape retires first: it covers the map, so nothing else on
                // screen is reachable while it is open.
                case InputKey.Escape when State.PictureExpanded:
                    CollapsePicture();
                    return true;

                // Every layer toggle (G / A / H / C / B / S / O / I / D / E / M) resolves through the one
                // table the palette also renders, so a layer cannot reach the keyboard and not the
                // panel. TryToggleByKey answers false for a key no layer claims AND for one whose
                // layer is unavailable, which is what preserves the old `case InputKey.S when
                // State.MilkyWayAvailable` behaviour: with no texture the press stays unhandled and
                // goes on to whatever else wants it, rather than being silently swallowed here.
                case InputKey.G or InputKey.A or InputKey.H or InputKey.C or InputKey.B
                    or InputKey.S or InputKey.O or InputKey.I or InputKey.D or InputKey.E or InputKey.M
                    when SkyMapLayers.TryToggleByKey(State, key):
                    return true;

                // Put the palette away, and bring it back. The one control the palette cannot carry
                // itself: a panel that hides on its own button leaves nothing to press.
                case InputKey.V:
                    State.ShowLayerPalette = !State.ShowLayerPalette;
                    State.NeedsRedraw = true;
                    return true;
                // Level the view back to the mode's reference. Needed because a pan owns the roll and
                // nothing takes it back on its own any more: a drag near the pole legitimately rolls
                // the frame by tens of degrees, and this is the way back to north-up (zenith-up in
                // Horizon mode).
                case InputKey.L:
                    State.RequestLevelToReference();
                    return true;
                case InputKey.P:
                    SwitchMode(State.Mode == SkyMapMode.Equatorial ? SkyMapMode.Horizon : SkyMapMode.Equatorial);
                    return true;
                // Ctrl +/- : keyboard zoom (centre-anchored, spin-free). Plain +/- adjusts the
                // magnitude-limit floor (surfaced in the status strip below as "Lim mag").
                case InputKey.Plus when ctrl:
                    return HandleZoomByFactor(KeyboardZoomInFactor);
                case InputKey.Minus when ctrl:
                    return HandleZoomByFactor(KeyboardZoomOutFactor);
                case InputKey.Plus:
                    State.MagnitudeLimit = Math.Min(State.MagnitudeLimit + 0.5f, 12f);
                    State.NeedsRedraw = true;
                    return true;
                case InputKey.Minus:
                    State.MagnitudeLimit = Math.Max(State.MagnitudeLimit - 0.5f, 1f);
                    State.NeedsRedraw = true;
                    return true;
                // Time scrubbing (Stellarium-style): the arrows now step the sky-map-scoped
                // TimeOffset, NOT the planner's PlanningDate. The sky map is purely visual --
                // scrubbing never triggers a planner recompute. The planner tab keeps its own
                // date controls. OS key-repeat drives hold-to-repeat (no custom repeat logic).
                // The strip's step buttons (SkyMapTab.TimeControls) go through the same StepTime.
                case InputKey.Up:
                    StepTime(fineStep ? TimeSpan.FromMinutes(10) : TimeSpan.FromHours(1));
                    return true;
                case InputKey.Down:
                    StepTime(fineStep ? TimeSpan.FromMinutes(-10) : TimeSpan.FromHours(-1));
                    return true;
                case InputKey.Right:
                    StepTime(TimeSpan.FromDays(1));
                    return true;
                case InputKey.Left:
                    StepTime(TimeSpan.FromDays(-1));
                    return true;
                // PgUp/PgDn move the planning DATE by a day -- the keyboard twin of the on-screen
                // [<] [>] buttons (PlannerActions.ShiftPlanningDate), which recompute the night.
                // Previously a +/-7-day VISUAL scrub, which was a surprising week-long jump. Like the
                // N/T keys below, this operates on the planner date, not the sky-map scrub offset.
                // Direction preserved from the old binding: PgUp = next night, PgDn = previous night.
                case InputKey.PageUp when _plannerState is not null && _timeProvider is not null:
                    PlannerActions.ShiftPlanningDate(_plannerState, _timeProvider, +1, State);
                    return true;
                case InputKey.PageDown when _plannerState is not null && _timeProvider is not null:
                    PlannerActions.ShiftPlanningDate(_plannerState, _timeProvider, -1, State);
                    return true;
                case InputKey.N when _timeProvider is not null && _plannerState is not null:
                    // Jump to the midnight of the current observing night, computed in the
                    // site-local frame of the current base instant (planner date if set, else now).
                    var baseUtc = _plannerState.PlanningDate?.ToUniversalTime() ?? _timeProvider.GetUtcNow();
                    var baseLocal = baseUtc.ToOffset(_plannerState.SiteTimeZone);
                    State.TimeOffset = SkyMapState.ComputeMidnightOffset(baseLocal);
                    State.NeedsRedraw = true;
                    return true;
                case InputKey.D0:
                    // Reset only the scrub offset -- a PlanningDate set in the planner is preserved (Now).
                    ResetTimeOffset();
                    return true;
                case InputKey.T when _plannerState is not null:
                    // Full "back to live": clear both the planner date and the scrub offset.
                    PlannerActions.ResetPlanningDate(_plannerState);
                    State.TimeOffset = TimeSpan.Zero;
                    State.NeedsRedraw = true;
                    return true;
                default:
                    return false;
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Numerics;
using DIR.Lib;
using TianWen.Lib.Astrometry.MeteorShowers;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.SOFA;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// F3 search modal overlay + selected-object info panel. Split into a partial
    /// file so the core sky-map rendering stays focused on catalog projection.
    /// </summary>
    public partial class SkyMapTab<TSurface>
    {
        // ── Modal colours ──
        private static readonly RGBAColor32 SearchBackdrop   = new(0x00, 0x00, 0x00, 0x80);
        private static readonly RGBAColor32 SearchPanelBg    = new(0x22, 0x22, 0x28, 0xF0);
        private static readonly RGBAColor32 SearchPanelBorder = new(0x50, 0x50, 0x60, 0xFF);
        private static readonly RGBAColor32 SearchHeaderBg   = new(0x30, 0x30, 0x38, 0xFF);
        private static readonly RGBAColor32 SearchRowHover   = new(0xC0, 0x90, 0x30, 0xD0);
        private static readonly RGBAColor32 SearchText       = new(0xDD, 0xDD, 0xDD, 0xFF);
        private static readonly RGBAColor32 SearchDimText    = new(0x80, 0x80, 0x88, 0xFF);
        private static readonly RGBAColor32 SelectionMarker  = new(0xFF, 0xEE, 0x60, 0xFF);
        private static readonly RGBAColor32 PinButtonBg      = new(0x3A, 0x5A, 0x3A, 0xFF);
        private static readonly RGBAColor32 UnpinButtonBg    = new(0x5A, 0x3A, 0x3A, 0xFF);
        private static readonly RGBAColor32 ViewButtonBg     = new(0x3A, 0x4A, 0x5A, 0xFF);
        private static readonly RGBAColor32 GotoButtonBg     = new(0x5A, 0x3A, 0x5A, 0xFF);
        private static readonly RGBAColor32 GotoDisabledBg   = new(0x38, 0x38, 0x3C, 0xFF);

        /// <summary>
        /// The id the result rows declare, and the one the <see cref="ListCursor"/> is opened on -- stated
        /// once so the row a click reaches and the row the keyboard lights cannot be two different lists.
        /// </summary>
        private const string SearchResultListId = "SearchResult";

        /// <summary>
        /// The atlas's own chrome for the shared object panel.
        /// </summary>
        /// <remarks>
        /// Hand-picked literals from before there was a palette, kept verbatim so hoisting the panel's
        /// layout into <see cref="ObjectInfoPanel"/> changed nothing a user can see. The viewer passes
        /// theme-derived colours to the same panel, which is why the colours are a parameter rather
        /// than something the shared class decides: re-tinting a shipped panel is not part of sharing
        /// its layout, and doing it silently would have been.
        /// <para>
        /// Under Night the literals give way to the palette (#1656, found by the orrery's Night test: the panel spent 64,400
        /// pixels of blue): read text in BodyText, the buttons the named fills, as Night asks of everything (CLAUDE.md, "Colour
        /// Theme"). Light and Dark keep the shipped colours.
        /// </para>
        /// </remarks>
        private static ObjectInfoPanel.PanelPalette InfoPanelPalette
            => GuiTheme.State == UiThemeState.Night
                ? new ObjectInfoPanel.PanelPalette(
                    Background: GuiTheme.Palette.PanelBg,
                    Border: GuiTheme.Palette.Separator,
                    Text: GuiTheme.Palette.BodyText,
                    DimText: GuiTheme.Palette.BodyText,
                    ButtonText: GuiTheme.Palette.BodyText,
                    GotoBg: GuiTheme.PrimaryButtonBg,
                    DisabledBg: GuiTheme.NeutralButtonBg,
                    ViewBg: GuiTheme.PrimaryButtonBg,
                    // Pinned is a STATE, and its colour in the planner is the green of a pinned row: the button that makes it so
                    // keeps that green, where the go button took the accent (#2125).
                    PinBg: GuiTheme.Mix(GuiTheme.Palette.PanelBg, GuiTheme.Palette.Success, 0.55f),
                    UnpinBg: GuiTheme.DangerButtonBg,
                    Link: GuiTheme.Palette.Accent)
                : new ObjectInfoPanel.PanelPalette(
                Background: InfoPanelBg,
                Border: SearchPanelBorder,
                Text: SearchText,
                DimText: SearchDimText,
                ButtonText: SearchText,
                GotoBg: GotoButtonBg,
                DisabledBg: GotoDisabledBg,
                ViewBg: ViewButtonBg,
                PinBg: PinButtonBg,
                UnpinBg: UnpinButtonBg,
                // The one colour here from the theme: a link colour is new, so there is no shipped literal
                // to keep, and the accent is what follows the palette into Night.
                Link: GuiTheme.Palette.Accent);

        /// <summary>Dismisses the info panel. The <c>Close</c> action handed to the shared panel.</summary>
        private void CloseInfoPanel()
        {
            State.PictureExpanded = false;
            State.Search.InfoPanel = null;
            State.NeedsRedraw = true;
        }

        private const float SearchPanelWidth  = 480f;
        private const float SearchPanelHeight = 500f;
        private const float SearchRowHeight   = 28f;
        private const float SearchPanelMargin = 8f;

        // Click-vs-drag classification (DIR.Lib TapOrDragGesture, 4px slop at 1x -- the Stellarium/OS
        // convention -- now DPI-scaled). Arming only when the MouseDown actually reached this tab
        // replaces the old _mouseDownOnMap flag: a sidebar click (chrome consumes MouseDown) followed
        // by chrome forwarding MouseUp to the now-active tab releases an IDLE gesture -> None, never a
        // spurious click-select. Update() latches a drag, so a pan that wanders back over its start no
        // longer misclassifies as a click (the old total-displacement check did). The press modifiers
        // ride on the gesture (MouseUp doesn't carry them; click-select fires on release).
        private TapOrDragGesture _mapGesture;

        /// <summary>
        /// The panel the last frame drew, after its per-frame re-resolve at that frame's viewing instant. A test
        /// seam: the re-resolved panel lives only for the frame, and what it SAYS (a planet's live magnitude
        /// under a time scrub) cannot be read back out of the pixels.
        /// </summary>
        internal SkyMapInfoPanelData? LastDrawnInfoPanel { get; private set; }

        /// <summary>
        /// Draws the search modal and/or the info panel. Called last in <see cref="Render"/>
        /// so its clickable regions take priority over map drag gestures.
        /// </summary>
        protected void DrawSearchAndInfoPanel(
            PlannerState plannerState,
            RectF32 contentRect,
            ICelestialObjectDB db,
            double siteLat, double siteLon,
            DateTimeOffset viewingTime,
            in SiteContext site,
            double pixelsPerRadian, float cx, float cy)
        {
            // Draw info panel regardless of modal state: a selected object should
            // remain visible after the user closes the search window.
            if (State.Search.InfoPanel is { } info)
            {
                // The zenith is horizon-relative: its RA (= LST) and Dec (= latitude) advance with the
                // viewing time, so a selection made earlier must re-resolve to the CURRENT overhead point
                // each frame -- the same live treatment the solar-system bodies get below -- or the
                // crosshair drifts off the amber Zenith marker as the map is date-/time-scrubbed.
                // Projecting (RA = LST, Dec = latitude) reproduces the marker's own unit vector exactly,
                // so the re-resolved crosshair lands right on it.
                if (info.FixedPoint == SkyFixedPoint.Zenith && site.IsValid)
                {
                    var zenithRa = site.LST;
                    var zenithDec = double.RadiansToDegrees(Math.Asin(site.SinLat));
                    info = SkyMapInfoPanelData.FromPosition("Zenith", zenithRa, zenithDec,
                        siteLat, siteLon, viewingTime, site) with { FixedPoint = SkyFixedPoint.Zenith };
                }
                // A solar-system body's true RA/Dec is viewing-time dependent, so a selection made on an
                // earlier date/time would otherwise freeze the crosshair + RA/Dec/Alt at that instant while
                // the live planet dot moves on (the "Venus moved but the crosshair didn't" bug). Only a
                // Pl-catalog body can move, so gate on IsSolarSystemObject FIRST (O(1) on the index) -- a
                // fixed star/DSO or the mount marker never enters the ephemeris path at all. For a planet,
                // re-resolve from the per-frame cache the dot/label draws from (keyed on the SAME
                // viewingTime) and rebuild the panel via the shared builder, so stepping the date keeps the
                // marker on the planet and its Alt/RA/Dec live.
                else if (info.Index is { } selIdx && selIdx.IsSolarSystemObject)
                {
                    if (selIdx.ToCatalog() == Catalog.Comet)
                    {
                        // A comet moves AND brightens with time; re-resolve its live position + magnitude
                        // from the same per-frame cache the marker draws from, keyed on the SAME viewing
                        // time, so stepping the date keeps the panel (and the sparkline "now" point) live.
                        if (plannerState.Comets is { } comets)
                        {
                            foreach (var m in State.GetCometPositionsCached(comets, viewingTime))
                            {
                                if (m.Index == selIdx)
                                {
                                    info = SkyMapSearchActions.CometInfoPanel(
                                        comets, selIdx, m.RA, m.Dec, m.VMag, siteLat, siteLon, viewingTime, in site);
                                    break;
                                }
                            }
                        }
                    }
                    else
                    {
                        if (State.TryGetPlanetCached(selIdx, viewingTime, out var planet))
                        {
                            info = SkyMapSearchActions.PlanetInfoPanel(
                                db, planet, siteLat, siteLon, viewingTime, in site);
                        }
                    }
                }
                else if (info.Index is { } showerIdx && showerIdx.IsMeteorShower
                    && MeteorShowerIdentity.TryGet(showerIdx, out var selectedShower))
                {
                    // A shower's radiant drifts, its window opens and closes and its peak comes and goes: a selection made
                    // on one night must say the VIEWING night's answer. Built once per night (SkyMapState.GetShowerPanelCached),
                    // then only the altitude and azimuth are refreshed per frame.
                    info = State.GetShowerPanelCached(selectedShower, showerIdx, siteLat, siteLon, viewingTime, in site)
                        .WithLiveHorizontal(site);
                }
                else
                {
                    // Fixed-RA/Dec selection (star / DSO / plain position / mount marker). Its RA/Dec don't
                    // move with time, so the reticle already tracks (it projects through the live view
                    // matrix), but Alt/Az are horizon coordinates that DO swing with the hour angle -- so
                    // refresh just those from the current site each frame. Cheap (O(1) trig); rise/transit/
                    // set stay date-resolved (see WithLiveHorizontal).
                    info = info.WithLiveHorizontal(site);
                }

                LastDrawnInfoPanel = info;
                DrawInfoPanel(plannerState, info, contentRect,
                    viewingTime, pixelsPerRadian, cx, cy);
            }

            if (State.Search.IsOpen)
            {
                DrawSearchModal(contentRect, db,
                    siteLat, siteLon, viewingTime, site);
            }
            else
            {
                // The results list is the only list this tab declares, so a closed modal leaves the
                // keyboard in no list at all rather than parked on rows nothing paints any more.
                ListCursor.Close();
            }
        }

        private void DrawSearchModal(
            RectF32 contentRect,
            ICelestialObjectDB db,
            double siteLat, double siteLon,
            DateTimeOffset viewingTime,
            in SiteContext site)
        {
            var dpiScale = DpiScale;
            var fontPath = FontPath;
            // Full-content backdrop -- swallows clicks outside the panel. One draw==hit Box
            // leaf (fill and hit are the same arranged rect) instead of a FillRect +
            // RegisterClickable pair whose rects could silently drift apart.
            RenderLayout(
                Layout.Builder.Spacer().Stretch().Bg(SearchBackdrop)
                    .Clickable(new HitResult.ButtonHit("SearchBackdrop"), _ => PostSignal(new CloseSkyMapSearchSignal())),
                contentRect, scale: Scale);

            // The panel is its design size in a roomy window and the content less a margin in a small one.
            var panelWDesign = Math.Min(SearchPanelWidth, contentRect.Width / dpiScale - 2f * SearchPanelMargin);
            var panelHDesign = Math.Min(SearchPanelHeight, contentRect.Height / dpiScale - 2f * SearchPanelMargin);
            var pw = panelWDesign * dpiScale;
            var ph = panelHDesign * dpiScale;
            var px = contentRect.X + (contentRect.Width - pw) * 0.5f;
            var py = contentRect.Y + (contentRect.Height - ph) * 0.35f;
            var fontSize = 14f * dpiScale;

            const float headerHDesign = 32f;
            const float inputHDesign = 30f;
            const float bodyPad = 12f;
            const float inputGap = 8f;

            // Title bar: centred label + a right-pinned close X (draw==hit leaf), full panel width.
            var titleBar = Layout.Builder.HStack(
                    Layout.Builder.Text("Search window", 14f, SearchText, TextAlign.Center, TextAlign.Center).WStar().HStar(),
                    Layout.Builder.Text("X", 14f, SearchText, TextAlign.Center, TextAlign.Center).WFixed(headerHDesign).HStar()
                        .Clickable(new HitResult.ButtonHit("SearchClose"), _ => PostSignal(new CloseSkyMapSearchSignal())))
                .RowH(headerHDesign).Bg(SearchHeaderBg);

            // Results area design height (panel minus title + body padding + input + gap), for the row cap.
            var resultsDesignH = panelHDesign - headerHDesign - bodyPad * 2f - inputHDesign - inputGap;
            var visibleRows = Math.Max(0, (int)(resultsDesignH / SearchRowHeight));

            // The keyboard's position in the results IS the interaction's SelectedIndex (SearchInteraction
            // owns Up/Down/Enter here), so the cursor is OPENED from it each paint rather than being a
            // second highlight index kept beside the rows -- which is what lets a row declare its highlight
            // once, as .BgFocus over the ListItemHit it already registers for the mouse.
            ListCursor.Open(SearchResultListId, State.Search.Interaction?.SelectedIndex ?? -1);

            // Body: search field (a TextInput leaf, so it draws + focuses itself) + results list, padded.
            // MUST be .Stretch() -- an Auto-width/height VStack collapses to intrinsic (the input + rows
            // starve to their text width instead of filling the panel).
            var body = Layout.Builder.VStack(
                    // Ctrl+F puts the keyboard back in the box from anywhere inside the open window --
                    // a chord on a TextInput leaf is "focus me", seeded with its own value so the next
                    // keystroke replaces the search rather than appending to it.
                    Layout.Builder.TextInput(State.Search.SearchInput, 14f).RowH(inputHDesign)
                        .WithShortcut(InputKey.F, InputModifier.Ctrl),
                    Layout.Builder.Spacer().RowH(inputGap),
                    BuildSearchResults(
                        State.Search.Interaction?.Results ?? [],
                        State.Search.Interaction?.SelectedIndex ?? -1, visibleRows).Stretch())
                .Stretch().Pad(bodyPad);

            // Panel (bg) inside a 1px border frame (an outer Box.Bg + Pad(1)); the whole card is ONE tree.
            var panel = Layout.Builder.VStack(titleBar, body).Bg(SearchPanelBg);
            var framed = Layout.Builder.VStack(panel.Stretch()).Bg(SearchPanelBorder).Pad(1f);

            RenderLayout(framed, new RectF32(px - 1, py - 1, pw + 2, ph + 2), scale: Scale);

            // db + site are passed to keep the hot path closure-free; right now they
            // are only needed for click-to-select on the map, not inside the modal.
            _ = db;
            _ = siteLat; _ = siteLon; _ = viewingTime;
            _ = site;
        }

        /// <summary>
        /// Builds the search results list as a VStack of draw==hit rows (or the empty-state hint), capped to
        /// <paramref name="visibleRows"/>. Each row's selected-highlight, name + optional V-mag, and click
        /// surface are the same arranged rect. Was a <c>y + i*rowH</c> per-row cursor.
        /// </summary>
        private Layout.Node BuildSearchResults(
            ImmutableArray<SkyMapSearchResult> results, int selectedIndex, int visibleRows)
        {
            if (results.IsDefaultOrEmpty)
            {
                return Layout.Builder.Text("Type to search catalog...", 14f, SearchDimText, TextAlign.Center, TextAlign.Center).Stretch();
            }

            var count = Math.Min(results.Length, visibleRows);
            var selectedTextColor = new RGBAColor32(0x00, 0x00, 0x00, 0xFF);
            var rows = new List<Layout.Node>(count);

            for (var i = 0; i < count; i++)
            {
                var entry = results[i];
                var isSelected = i == selectedIndex;
                var capturedIndex = i;

                var rowChildren = new List<Layout.Node>
                {
                    Layout.Builder.Spacer().ColW(12f),
                    Layout.Builder.Text(entry.Display, 14f, isSelected ? selectedTextColor : SearchText).Stretch(),
                };
                if (!float.IsNaN(entry.VMag))
                {
                    rowChildren.Add(Layout.Builder.Text($"{entry.VMag:F1}m", 14f * 0.9f, isSelected ? selectedTextColor : SearchDimText, TextAlign.Far).WFixed(52f).HStar());
                }
                rowChildren.Add(Layout.Builder.Spacer().ColW(10f));

                var rowNode = Layout.Builder.HStack([.. rowChildren])
                    .RowH(SearchRowHeight)
                    // Mouse commit == keyboard Enter-on-highlight: CommitAt sets the selected index AND
                    // commits through the same base path (which posts SkyMapSearchCommitSignal).
                    .Clickable(new HitResult.ListItemHit(SearchResultListId, capturedIndex),
                        _ => State.Search.Interaction?.CommitAt(capturedIndex))
                    // Unconditional: FocusBackground paints only while the cursor is on this row, and an
                    // unselected row has no Background of its own, so this is the same picture the
                    // `if (isSelected) .Bg(...)` drew -- stated on the row instead of beside it.
                    .BgFocus(SearchRowHover);
                rows.Add(rowNode);
            }

            return Layout.Builder.VStack([.. rows]);
        }

        /// <summary>
        /// Draws an object's picture into its slot on the info panel. The base draws nothing, so the slot shows
        /// its dark frame: this renderer-agnostic tab cannot draw an image, and the hosts that can override it
        /// (a Vulkan texture on the desktop, a WebGL texture in the browser).
        /// </summary>
        /// <param name="image">The picture, whose <see cref="ObjectArticleImage.ThumbnailUrl"/> the host fetches.</param>
        /// <param name="rect">The slot, in surface pixels. Its width is what the host asks Wikimedia for.</param>
        protected virtual void DrawObjectPicture(in ObjectArticleImage image, RectF32 rect)
        {
        }

        /// <summary>
        /// The selected object's picture open large over the map: a scrim over the whole content rect that
        /// closes it, the picture, and its credit. Called by <see cref="Render"/> AFTER everything else the
        /// tab paints, because paint order is z-order for both the pixels and the hit test. It used to be
        /// drawn inside <see cref="DrawInfoPanel"/>, which the selection marker, a comet's path and the layer
        /// palette all follow: each painted over the scrim, and the palette's rows, registered after the
        /// scrim's, took the press meant to close it. The one thing that outranks it is the search window,
        /// which owns the screen while it is open; the picture is retired rather than drawn over it.
        /// </summary>
        private void RenderLargePicture(PlannerState plannerState, RectF32 contentRect)
        {
            if (!State.PictureExpanded)
            {
                return;
            }

            if (State.Search.IsOpen || State.Search.InfoPanel is not { } info
                || ObjectInfoPanel.PictureFor(info.Index, plannerState.ObjectDb) is not { } picture)
            {
                State.PictureExpanded = false;
                return;
            }

            // The same host hook that fills the panel's thumbnail fills this, at a rect big enough that a wider
            // standard thumbnail is asked for.
            var (scrim, body, bodyRect) = ObjectInfoPanel.PlaceLargePicture(
                contentRect, in picture, InfoPanelPalette, DpiScale, CollapsePicture);
            RenderLayout(scrim, contentRect);
            RenderLayout(body, bodyRect,
                scale: Scale,
                drawFill: (fill, rect) =>
                {
                    if (fill.Key == ObjectInfoPanel.LargePictureFillKey)
                    {
                        DrawObjectPicture(in picture, rect);
                    }
                });
        }

        private void ExpandPicture()
        {
            State.PictureExpanded = true;
            State.NeedsRedraw = true;
        }

        private void CollapsePicture()
        {
            State.PictureExpanded = false;
            State.NeedsRedraw = true;
        }

        private void DrawInfoPanel(
            PlannerState plannerState,
            in SkyMapInfoPanelData info,
            RectF32 contentRect,
            DateTimeOffset viewingTime,
            double pixelsPerRadian, float cx, float cy)
        {
            var dpiScale = DpiScale;
            LastPanelDiscRect = null;
            LastPanelDiscCredit = null;

            // A comet carries a vmag sparkline under the text rows; fetch the state-cached curve
            // (recomputed only when the comet / viewing day changes) and grow the panel to fit it.
            var magCurve = info.Index is { } ci && ci.ToCatalog() == Catalog.Comet
                ? State.GetCometMagnitudeCurveCached(plannerState.Comets, ci, viewingTime)
                : default;
            var hasCurve = magCurve.Length > 0;

            // The night's altitude curve (#2059): scored once per object and night off this thread, so a pan or a scrub never
            // rescores it; nothing when there is no site or night, and its height reserved while it is computed.
            var (nightCurve, nightCurvePending, nightCurveUnavailable) = NightCurveFor(plannerState, in info);

            // What the panel SAYS, which buttons it offers and how big that makes it are all
            // ObjectInfoPanel's, shared with the FITS viewer; where it SITS is still this method's.
            // The atlas passes its own hand-picked chrome colours rather than the theme's, so sharing
            // the layout re-tints nothing.
            var palette = InfoPanelPalette;
            var options = new ObjectInfoPanel.PanelDisplayOptions(
                ShowAltAz: true,
                ShowRiseSet: true,
                TimeZone: plannerState.SiteTimeZone,
                Sparkline: hasCurve,
                Picture: ObjectInfoPanel.PictureFor(info.Index, plannerState.ObjectDb),
                Disk: ObjectInfoPanel.DiskLine(in info),
                Footnote: info.DetailNote,
                // A solar-system body's disc (A4): the map's narrowest field shows few of them as more than a dot.
                Disc: info.Aspect is not null,
                // And where its texture came from, under it (#1567), once the texture has landed.
                DiscCredit: info.Aspect is { } discBody && PlanetTextures.TryGet(discBody.Planet, out _, out var discCredit) ? discCredit : null,
                NightCurve: nightCurve,
                NightCurvePending: nightCurvePending,
                NightCurveUnavailable: nightCurveUnavailable);
            LastPanelDiscCredit = options.DiscCredit;

            // Copied into locals because a click lambda cannot close over an `in` parameter.
            var pinName = info.Name;
            var pinRA = info.RA;
            var pinDec = info.Dec;
            var pinIndex = info.Index;
            var pinType = info.ObjType;
            var isPinned = pinIndex is { } catIdx && IsPinned(plannerState, catIdx);
            var isSun = pinIndex == CatalogIndex.Sol;
            // The busy buttons' states, from what the sky map holds: a slew in flight or a solve in progress is busy; after it,
            // the handler's outcome stands for three seconds on the motion clock, then the button rests.
            var motionNow = Ui.MotionMilliseconds;
            // Goto's is the slewed-to object's alone: another object's panel rests while the mount slews elsewhere, and shows
            // no Arrived or reason of a goto that was not its own.
            var slewingHere = State.ActiveSlewTarget is { } slewTarget && slewTarget.Name == info.Name;
            var gotoOutcomeHere = State.GotoOutcomeTarget == info.Name ? State.GotoOutcome : null;
            var gotoState = BusyOutcome.StateFor(slewingHere, gotoOutcomeHere, motionNow);
            var solveState = BusyOutcome.StateFor(State.SolveSyncInProgress, State.SolveOutcome, motionNow);
            var slewEta = State.SlewEtaSeconds;

            // The mount entry gets Solve & Sync INSTEAD of the other three; the handler remains the
            // source of truth for the session / camera / CanSync gates, as it is for Goto's.
            var actions = info.IsMount
                ? new ObjectInfoPanel.PanelActions(
                    Close: CloseInfoPanel,
                    SolveSync: () => PostSignal(new SkyMapSolveSyncSignal()),
                    SolveState: solveState)
                : new ObjectInfoPanel.PanelActions(
                    Close: CloseInfoPanel,
                    // The Sun's Goto asks first (a hazard); the strip's confirm is the only thing that says it was confirmed.
                    Goto: () => PostSignal(
                        new SkyMapSlewToObjectSignal(pinName, pinRA, pinDec, pinIndex, pinType, Confirmed: isSun)),
                    GotoAsk: isSun ? _sunGotoAsk : null,
                    GotoEnabled: !info.NeverRises,
                    GotoState: gotoState,
                    GotoEstimate: gotoState.Phase == Layout.BusyPhase.Busy && double.IsFinite(slewEta) && slewEta > 0.0
                        ? $"about {System.Math.Max(1, (int)System.Math.Round(slewEta))} seconds"
                        : null,
                    ViewInPlanner: () => PostSignal(
                        new ViewInPlannerSignal(pinName, pinRA, pinDec, pinIndex, pinType)),
                    TogglePin: () => PostSignal(
                        new SkyMapPinObjectSignal(pinName, pinRA, pinDec, pinIndex, pinType)),
                    IsPinned: isPinned,
                    ArticleUrl: ObjectInfoPanel.ArticleUrlFor(info.Index, plannerState.ObjectDb),
                    // The solar system in 3D (A5), for a body of the Sun's: a planet, the Sun, the Moon or a comet.
                    Orrery: pinIndex is { } bodyIndex && bodyIndex.IsSolarSystemObject ? OpenOrrery : null);

            // The picture is the panel's one optional block that is tall (up to 220 design units): in a window too short for the
            // panel with it, the panel is shown without it, so its rows and buttons stay on screen.
            if (options.Picture is not null
                && ObjectInfoPanel.DesignHeight(in options, in actions) + 32f > contentRect.Height / dpiScale)
            {
                options = options with { Picture = null };
            }

            // The selection's own marks on the map go down BEFORE the panel, so the panel covers them. They
            // were drawn last, and a big object's ring (the SMC's, selected with its panel open) ran across
            // the panel's text and picture, while every other ellipse, drawn in an earlier pass, went under it.

            // Path across the sky for a selected solar-system body (planet / comet): a thin polyline of its
            // motion over a body-appropriate window + labelled event markers (stations, elongation,
            // perihelion), drawn UNDER the reticle so "now" stays on top.
            DrawSelectedObjectPath(info, plannerState, viewingTime, pixelsPerRadian, cx, cy, contentRect);

            // Selection marker on the map itself. For objects with a known shape
            // (nebulae, galaxies, clusters) we trace the projected ellipse so the
            // marker actually hugs the object; for stars and shapeless entries we
            // fall back to the crosshair circle so there is still a clear indicator.
            if (SkyMapProjection.ProjectWithMatrix(info.RA, info.Dec, State.CurrentViewMatrix,
                pixelsPerRadian, cx, cy, out var sx, out var sy)
                && sx >= contentRect.X && sx < contentRect.X + contentRect.Width
                && sy >= contentRect.Y && sy < contentRect.Y + contentRect.Height)
            {
                if (!TryDrawShapeMarker(info, pixelsPerRadian, sx, sy))
                {
                    DrawCircle(sx, sy, 14f * dpiScale, SelectionMarker, 1.5f);
                    DrawLine(sx - 18f * dpiScale, sy, sx - 8f * dpiScale, sy, SelectionMarker);
                    DrawLine(sx + 8f * dpiScale, sy, sx + 18f * dpiScale, sy, SelectionMarker);
                    DrawLine(sx, sy - 18f * dpiScale, sx, sy - 8f * dpiScale, SelectionMarker);
                    DrawLine(sx, sy + 8f * dpiScale, sx, sy + 18f * dpiScale, SelectionMarker);
                }
            }

            var aspect = info.Aspect;
            DrawObjectPanelBox(in info, in options, in actions, magCurve, contentRect,
                aspect is { } body ? rect => DrawPanelDisc(body, rect) : null);

            // The large view is NOT drawn here: see RenderLargePicture, which Render calls last.
        }

        /// <summary>
        /// The object panel itself, bottom-left of <paramref name="contentRect"/>: its box, rows, sparkline, disc and picture, links, buttons
        /// and close. Shared by the sky (after the selection's marks on the map) and the orrery (#1656), which has no sky to mark;
        /// <paramref name="drawDisc"/> fills the disc's slot, each host from its own view of the body.
        /// </summary>
        private void DrawObjectPanelBox(
            in SkyMapInfoPanelData info,
            in ObjectInfoPanel.PanelDisplayOptions options,
            in ObjectInfoPanel.PanelActions actions,
            ReadOnlySpan<float> magCurve,
            RectF32 contentRect,
            Action<RectF32>? drawDisc)
        {
            var hasCurve = magCurve.Length > 0;

            // The panel's trees are the same until what it shows changes: built when its key changes and painted every
            // frame, which registers their regions and draws the fills (the night curve's "now", the disc, the picture)
            // as they are now. Building them was 40% of what the render thread allocated with an object selected, every
            // frame of a pan or a hover (traced 2026-11-25), for a panel whose rows change every few seconds.
            var key = new ObjectPanelKey(
                ShownOnPanel(in info), options, new ObjectPanelShownActions(in actions), hasCurve, State.Orrery.IsOpen, DpiScale);
            if (!_keptObjectPanel.TryGet(key, contentRect, Scale, FontPath, GuiTheme.PaletteGeneration, out _))
            {
                _keptObjectPanel.Keep(key, contentRect, Scale, FontPath, GuiTheme.PaletteGeneration,
                    BuildObjectPanel(in info, in options, in actions, hasCurve, contentRect));
            }

            var parts = _objectPanelParts;
            LastPanelTextRect = _objectPanelTextRect;
            (LastNightCurve, LastNightCurveRect) = (null, null);
            _panelNightCurve = options.NightCurve;
            _panelPicture = options.Picture;
            _panelDrawDisc = drawDisc;

            PaintLayout(parts[ObjectPanelBorder], scale: Scale);
            PaintLayout(parts[ObjectPanelBackground], scale: Scale);
            PaintLayout(parts[ObjectPanelText], scale: Scale);

            // Comet vmag sparkline (brighter = up), auto-scaled to the sampled +/-45-day window. The
            // "now" sample (window centre) is dotted, so the current trend reads at a glance.
            if (hasCurve)
            {
                var (sx, sy, sw, sh) = _objectPanelSparkline;
                DrawMagnitudeSparkline(magCurve, sx, sy, sw, sh, 12f * DpiScale);
            }

            for (var part = ObjectPanelNight; part < parts.Length; part++)
            {
                if (!parts[part].IsDefaultOrEmpty)
                {
                    PaintLayout(parts[part], scale: Scale, drawFill: _paintObjectPanelFill ??= PaintObjectPanelFill);
                }
            }

            if (options.Picture is null)
            {
                // Nothing to expand: an object whose article kept no picture, or one whose panel replaced a
                // picture that was open.
                State.PictureExpanded = false;
            }

            _panelDrawDisc = null;
        }

        // The panel's parts in the order they are painted: its border (which swallows a press anywhere on it), its ground,
        // the text rows, then the night curve, the disc and picture, the links, the buttons and the close affordance.
        private const int ObjectPanelBorder = 0, ObjectPanelBackground = 1, ObjectPanelText = 2, ObjectPanelNight = 3,
            ObjectPanelMedia = 4, ObjectPanelLinks = 5, ObjectPanelButtons = 6, ObjectPanelClose = 7;

        private readonly ImmutableArray<Layout.ArrangedNode<float>>[] _objectPanelParts =
            new ImmutableArray<Layout.ArrangedNode<float>>[ObjectPanelClose + 1];

        private RectF32 _objectPanelTextRect;
        private (float X, float Y, float W, float H) _objectPanelSparkline;

        // What the panel's fills draw this frame: set by DrawObjectPanelBox before it paints.
        private AtlasNightCurve? _panelNightCurve;
        private ObjectArticleImage? _panelPicture;
        private Action<RectF32>? _panelDrawDisc;
        private Action<Layout.Content.Fill, RectF32>? _paintObjectPanelFill;

        private KeptLayout<ObjectPanelKey> _keptObjectPanel;

        /// <summary>How many times the object panel's trees were built (<see cref="KeptLayout{TKey}.Builds"/>).</summary>
        internal int ObjectPanelBuilds => _keptObjectPanel.Builds;

        // The panel's fills, drawn every frame into the slots the kept trees hold for them.
        private void PaintObjectPanelFill(Layout.Content.Fill fill, RectF32 rect)
        {
            if (fill.Key == ObjectInfoPanel.NightCurveFillKey && _panelNightCurve is { } shown)
            {
                (LastNightCurve, LastNightCurveRect) = (shown, rect);
                DrawNightCurve(shown, rect, _lastViewingTime);
            }
            else if (fill.Key == ObjectInfoPanel.PictureFillKey && _panelPicture is { } picture)
            {
                DrawObjectPicture(in picture, rect);
            }
            else if (fill.Key == ObjectInfoPanel.DiscFillKey)
            {
                LastPanelDiscRect = rect;
                _panelDrawDisc?.Invoke(rect);
            }
        }

        // Everything the panel is built from: what it shows of the object (ShownOnPanel), its options, which buttons it
        // offers and their states, whether a comet's sparkline takes room, the host (the sky or the orrery, whose
        // buttons act differently) and the display scale. The handlers in the kept trees act on the object they were
        // made for, which the key names.
        private readonly record struct ObjectPanelKey(
            SkyMapInfoPanelData Shown, ObjectInfoPanel.PanelDisplayOptions Options, ObjectPanelShownActions Buttons,
            bool HasCurve, bool InOrrery, float DpiScale);

        // The panel's actions as what they show: whether each button is there and in what state. Their handlers are made
        // again every frame, so they are not compared; the kept tree's act on the same object.
        private readonly record struct ObjectPanelShownActions(
            bool Close, bool Goto, bool GotoEnabled, Layout.BusyState? GotoState, string? GotoEstimate, bool ViewInPlanner, bool TogglePin, bool IsPinned,
            bool SolveSync, Layout.BusyState? SolveState, string? ArticleUrl, string? AtlasUrl, bool AtlasOpened, bool Orrery,
            bool Centre, bool GotoAsking)
        {
            public ObjectPanelShownActions(in ObjectInfoPanel.PanelActions actions)
                : this(actions.Close is not null, actions.Goto is not null, actions.GotoEnabled, actions.GotoState, actions.GotoEstimate,
                    actions.ViewInPlanner is not null, actions.TogglePin is not null, actions.IsPinned,
                    actions.SolveSync is not null, actions.SolveState, actions.ArticleUrl, actions.AtlasUrl,
                    actions.AtlasOpened is not null, actions.Orrery is not null, actions.Centre is not null,
                    // Whether Goto is asking is what the kept tree draws (the question or the button), so it is in the key.
                    actions.GotoAsk is { IsAsking: true })
            {
            }
        }

        /// <summary>
        /// What the panel shows of <paramref name="info"/>, for its key: each value that moves with the clock floored to
        /// a grid its printed form's rounding boundaries all lie on, so the key changes whenever the printed value does
        /// and not on every frame. Altitude and azimuth print to 0.1 degree (grid 0.01), RA and Dec to a tenth of a
        /// second (grid 0.01 s), the magnitude to 0.01 (grid 0.001), the times to the minute. The body's aspect is out:
        /// the panel shows it as <see cref="ObjectInfoPanel.PanelDisplayOptions.Disk"/>, which the options carry.
        /// </summary>
        internal static SkyMapInfoPanelData ShownOnPanel(in SkyMapInfoPanelData info) => info with
        {
            RA = Math.Floor(info.RA * 360_000.0),
            Dec = Math.Floor(info.Dec * 360_000.0),
            AltDeg = Math.Floor(info.AltDeg * 100.0),
            AzDeg = Math.Floor(info.AzDeg * 100.0),
            VMag = MathF.Floor(info.VMag * 1000f),
            RiseTime = ToTheMinute(info.RiseTime),
            TransitTime = ToTheMinute(info.TransitTime),
            SetTime = ToTheMinute(info.SetTime),
            Aspect = null,
        };

        private static DateTimeOffset? ToTheMinute(DateTimeOffset? time)
            => time is { } t ? new DateTimeOffset(t.Ticks - (t.Ticks % TimeSpan.TicksPerMinute), t.Offset) : null;

        /// <summary>
        /// The panel's trees, arranged: its box at the bottom-left of <paramref name="contentRect"/>, its rows, night curve,
        /// disc and picture, links, buttons and close, into <see cref="_objectPanelParts"/>. Returns the text rows'.
        /// </summary>
        private ImmutableArray<Layout.ArrangedNode<float>> BuildObjectPanel(
            in SkyMapInfoPanelData info,
            in ObjectInfoPanel.PanelDisplayOptions options,
            in ObjectInfoPanel.PanelActions actions,
            bool hasCurve,
            RectF32 contentRect)
        {
            var dpiScale = DpiScale;
            var scale = Scale;
            var palette = InfoPanelPalette;
            var parts = _objectPanelParts;
            Array.Fill(parts, default);
            // The BOX comes from the same method the content does. It used to be two literals sitting
            // here (348 wide, 205 or 250 tall) while ObjectInfoPanel computed its own for the viewer,
            // which is the drift the hoist was meant to close: a row added to the shared panel would
            // have grown one host and left the other with a box sized for the rows it no longer had.
            var pw = ObjectInfoPanel.DesignWidth * dpiScale;
            var ph = ObjectInfoPanel.DesignHeight(in options, in actions) * dpiScale;
            var px = contentRect.X + 12f * dpiScale;

            // Bottom-left, clear of the status strip -- and never climbing out of the TOP of the
            // content rect. Nothing clips the panel, so in a rect shorter than it is the clamp only
            // chooses which end is lost: the button row off the bottom rather than the object's NAME
            // off the top, which is the row the panel exists for.
            var py = MathF.Max(
                contentRect.Y,
                contentRect.Y + contentRect.Height - ph - 32f * dpiScale);

            // The border rect is the panel's whole visual extent, so ONE no-op Clickable there swallows
            // a press anywhere on the panel -- its blank area included, not just its buttons -- rather
            // than letting it fall through to the map's own click-select underneath. Registered on the
            // border layer rather than the background one so the two rects do not both claim the region.
            parts[ObjectPanelBorder] = ArrangeLayout(Layout.Builder.Spacer().Bg(palette.Border)
                    .Clickable(new HitResult.ButtonHit("InfoPanelBackground"), _ => { }),
                new RectF32(px - 1, py - 1, pw + 2, ph + 2), scale: scale);
            parts[ObjectPanelBackground] = ArrangeLayout(Layout.Builder.Spacer().Bg(palette.Background),
                new RectF32(px, py, pw, ph), scale: scale);

            // Text inset from the panel edge, and narrow enough to clear the close affordance: the viewer's column too.
            var (textX, textW) = ObjectInfoPanel.TextColumn(px, pw, dpiScale);

            var textBlockH = ObjectInfoPanel.DesignTextBlockHeight(in options) * dpiScale;
            var textRect = new RectF32(textX, py, textW, textBlockH);
            _objectPanelTextRect = textRect;
            parts[ObjectPanelText] = ArrangeLayout(ObjectInfoPanel.BuildTextRows(in info, in options, in palette), textRect, scale: scale);
            var row = textBlockH;
            _objectPanelSparkline = (textX, py + row + 2f * dpiScale, textW, ObjectInfoPanel.DesignSparklineHeight * dpiScale);

            // The night curve sits under the rows and the sparkline: its slot is a fill the engine places, the curve drawn into it.
            var belowRows = py + row + 8f * dpiScale
                + (hasCurve ? (ObjectInfoPanel.DesignSparklineHeight + 4f) * dpiScale : 0f);
            var nightSectionH = ObjectInfoPanel.HasNightCurveSection(in options) ? ObjectInfoPanel.DesignNightCurveSectionHeight * dpiScale : 0f;
            if (ObjectInfoPanel.BuildNightCurveSection(in options, in palette) is { } nightSection)
            {
                // In the text rows' column (textX, textW), so the curve and its line align with the rows and clear the frame. The
                // column's right inset is wider than its left on purpose: it clears the close affordance
                // (ObjectInfoPanel.DesignTextInsetRight), and one column for every row is what keeps the curve flush with the text.
                parts[ObjectPanelNight] = ArrangeLayout(nightSection, new RectF32(textX, belowRows, textW, nightSectionH), scale: scale);
            }

            // The disc and the picture sit under the rows, the sparkline and the night curve and above the buttons, not at the
            // top, where the close affordance would land on them: one stack the engine lays out, both fills drawn here.
            if (ObjectInfoPanel.BuildMediaSections(in options, in palette, onOpenPicture: ExpandPicture) is { } media)
            {
                var sectionY = belowRows + nightSectionH;
                parts[ObjectPanelMedia] = ArrangeLayout(media,
                    new RectF32(px, sectionY, pw, ObjectInfoPanel.DesignMediaHeight(in options) * dpiScale), scale: scale);
            }

            // The links sit under the text column, their words aligned with it (the link's own 3-unit padding
            // is what the row starts left of the column by). Same placement rule as the viewer's copy.
            if (ObjectInfoPanel.BuildLinkRow(in actions, in palette) is { } linkRow)
            {
                parts[ObjectPanelLinks] = ArrangeLayout(linkRow,
                    new RectF32(textX - 3f * dpiScale, py + ObjectInfoPanel.DesignLinkRowTop(in options, in actions) * dpiScale,
                        textW, ObjectInfoPanel.DesignLinkRowHeight * dpiScale),
                    scale: scale);
            }

            var btnH = ObjectInfoPanel.DesignButtonHeight * dpiScale;
            var btnY = py + ph - btnH - 8f * dpiScale;
            if (ObjectInfoPanel.BuildButtonRow(in actions, in palette) is { } buttonRow)
            {
                parts[ObjectPanelButtons] = ArrangeLayout(buttonRow, new RectF32(px, btnY, pw, btnH), scale: scale);
            }

            // Close affordance -- top-right of the panel, its tree shared with the viewer's.
            var closeSize = ObjectInfoPanel.DesignCloseSize * dpiScale;
            if (ObjectInfoPanel.BuildCloseButton(in actions, in palette) is { } closeNode)
            {
                parts[ObjectPanelClose] = ArrangeLayout(closeNode,
                    new RectF32(px + pw - closeSize, py, closeSize, closeSize), scale: scale);
            }

            return parts[ObjectPanelText];
        }

        // Draw the selected solar-system body's sky path (planet or comet) as a thin polyline over its
        // cached RA/Dec samples. Projection is per-frame (the view pans/zooms/scrubs); the samples come
        // from the day-keyed cache so no ephemeris runs here. Segments that fail to project or that span an
        // implausibly long screen distance (projection wrap / behind-camera) are skipped.
        private static readonly RGBAColor32 PathEventColor = new(0xFF, 0xE0, 0x60, 0xFF);

        private void DrawSelectedObjectPath(
            in SkyMapInfoPanelData info, PlannerState plannerState, DateTimeOffset viewingTime,
            double pixelsPerRadian, float cx, float cy, RectF32 contentRect)
        {
            var dpiScale = DpiScale;
            var fontPath = FontPath;
            if (info.Index is not { } idx || !idx.IsSolarSystemObject)
            {
                return;
            }

            var path = State.GetSelectedPathCached(plannerState.Comets, idx, viewingTime);
            if (path.Length < 2)
            {
                return;
            }

            var baseColor = idx.ToCatalog() == Catalog.Comet ? CometColor : SkyMapRenderer.GetPlanetColor(idx);
            var pathColor = new RGBAColor32(baseColor.Red, baseColor.Green, baseColor.Blue, 0xA0);
            var maxSegSq = contentRect.Width * contentRect.Width + contentRect.Height * contentRect.Height;

            var prevValid = false;
            var prevX = 0f;
            var prevY = 0f;
            foreach (var (ra, dec) in path)
            {
                if (SkyMapProjection.ProjectWithMatrix(ra, dec, State.CurrentViewMatrix,
                        pixelsPerRadian, cx, cy, out var sx, out var sy))
                {
                    if (prevValid)
                    {
                        var dx = sx - prevX;
                        var dy = sy - prevY;
                        if (dx * dx + dy * dy < maxSegSq)
                        {
                            DrawLine(prevX, prevY, sx, sy, pathColor);
                        }
                    }
                    prevX = sx;
                    prevY = sy;
                    prevValid = true;
                }
                else
                {
                    prevValid = false;
                }
            }

            // Event markers along the path: a small ring + short label (R/D station, GE/Opp, q perihelion),
            // computed with the path (SkyMapState.SelectedPathEvents) so no ephemeris runs here.
            var eventFont = 11f * dpiScale;
            foreach (var ev in State.SelectedPathEvents)
            {
                if (!SkyMapProjection.ProjectWithMatrix(ev.RaJ2000Hours, ev.DecJ2000Deg, State.CurrentViewMatrix,
                        pixelsPerRadian, cx, cy, out var ex, out var ey)
                    || ex < contentRect.X || ex >= contentRect.X + contentRect.Width
                    || ey < contentRect.Y || ey >= contentRect.Y + contentRect.Height)
                {
                    continue;
                }
                DrawCircle(ex, ey, 4f * dpiScale, PathEventColor, 1.5f);
                DrawText(ev.Label.AsSpan(), fontPath,
                    ex + 6f * dpiScale, ey - eventFont, 60f, eventFont * 1.2f,
                    eventFont, PathEventColor, TextAlign.Near, TextAlign.Center);
            }
        }

        // Trace a rotated ellipse approximating the catalog object's shape. Returns
        // false when there is no usable shape (or it belongs to a star, or the projection
        // is degenerate); the caller then falls back to the circle+crosshair marker. On-screen
        // size is NOT a reason to return false: a small shape is inflated to a legibility
        // floor instead, so an extended object always reads as its own shape.
        //
        // Orientation uses the object's actual sky-projected north/east directions
        // (sampled via SkyMapProjection) rather than assuming north = screen up.
        // That stays correct under view rotation (Horizon mode, near-pole pointing)
        // and under stereographic distortion at edges of the viewport.
        private bool TryDrawShapeMarker(in SkyMapInfoPanelData info, double pixelsPerRadian,
            float centerX, float centerY)
        {
            if (!TrySolveShapeEllipse(in info, pixelsPerRadian, centerX, centerY, out var u, out var v))
            {
                return false;
            }

            // One ring through the affine ellipse on the abstraction (DIR.Lib 10.4): the object's own
            // axes, an anti-aliased edge and a pixel-width stroke on every backend, in place of the
            // 36-segment DrawLine walk that existed while the renderer's ellipse was axis-aligned
            // only. At SelectionStrokePx it covers the overlay's own 1.5 px outline of the same
            // object underneath, which is drawn from the same inputs.
            Renderer.DrawEllipse((centerX, centerY), u, v, SelectionMarker, Overlays.OverlayEngine.SelectionStrokePx);

            // Tiny centre cross so users can still see the centroid for large shapes.
            var tick = 4f * DpiScale;
            DrawLine(centerX - tick, centerY, centerX + tick, centerY, SelectionMarker);
            DrawLine(centerX, centerY - tick, centerX, centerY + tick, SelectionMarker);
            return true;
        }

        /// <summary>
        /// The selection ellipse of a shaped object at screen (<paramref name="centerX"/>,
        /// <paramref name="centerY"/>), as its semi-axis VECTORS in pixels, or false for anything that
        /// takes the crosshair instead. The one solver: this tab's own marker draws from it, and a host
        /// painting this map behind its own content places its selection from it
        /// (<see cref="TryPlaceSelectionForHost"/>), so the two cannot disagree about the shape.
        /// </summary>
        internal bool TrySolveShapeEllipse(in SkyMapInfoPanelData info, double pixelsPerRadian,
            float centerX, float centerY, out (float X, float Y) semiAxisU, out (float X, float Y) semiAxisV)
        {
            semiAxisU = default;
            semiAxisV = default;
            return info.Shape is { } shape
                && TrySolveShapeEllipse(info.ObjType, in shape, info.RA, info.Dec, pixelsPerRadian, centerX, centerY,
                    out semiAxisU, out semiAxisV);
        }

        /// <summary>
        /// The same solve for an object given by its type, shape and position: what the hover wash
        /// asks, whose target carries those rather than a panel's data. The panel form above
        /// delegates here, so the selection ring, the host's ring and the wash are one ellipse.
        /// </summary>
        internal bool TrySolveShapeEllipse(ObjectType objType, in CelestialObjectShape shape, double ra, double dec,
            double pixelsPerRadian, float centerX, float centerY,
            out (float X, float Y) semiAxisU, out (float X, float Y) semiAxisV)
        {
            semiAxisU = default;
            semiAxisV = default;
            var dpiScale = DpiScale;

            // A star can carry a stray/cross-linked shape (e.g. Antares sits inside the
            // rho-Oph dark-cloud complex), but it must still draw as the crosshair, never
            // an extended-object ellipse. Gate on the same classifier the overlay markers
            // use so all three marker paths agree.
            if (Overlays.OverlayEngine.ChooseMarkerKind(objType, hasShape: true)
                != Overlays.OverlayMarkerKind.Ellipse)
            {
                return false;
            }

            var majorArcmin = (double)shape.MajorAxis;
            var minorArcmin = (double)shape.MinorAxis;
            if (double.IsNaN(majorArcmin) || majorArcmin <= 0) return false;

            var effectiveMinor = double.IsNaN(minorArcmin) || minorArcmin <= 0
                ? majorArcmin
                : minorArcmin;

            const double ArcminToRad = Math.PI / (180.0 * 60.0);
            var semiMajorPx = (float)(majorArcmin * 0.5 * ArcminToRad * pixelsPerRadian);
            var semiMinorPx = (float)(effectiveMinor * 0.5 * ArcminToRad * pixelsPerRadian);

            // A small projected shape used to BAIL here (semiMajorPx < 10 * dpi), which fell through to
            // the caller's fixed 14 px crosshair circle, and at ordinary zooms that circle is LARGER
            // than the object's own overlay ellipse still drawn underneath, which is exactly the
            // reported "the shape is an ellipse but the selection is a circle" mismatch. So the size
            // floor is an INFLATE, not a gate: scale both axes by the same factor, so the marker keeps
            // the object's true axis ratio and position angle and only grows to a legibility floor.
            // No slack: the ring IS the object's ellipse, and a ring a few percent outside the overlay's
            // own outline read as a double outline rather than a selection (see
            // OverlayEngine.SelectionMinSemiMajorPx). The crosshair stays for genuinely shapeless
            // entries: stars, which ChooseMarkerKind already separates out above.
            if (!(semiMajorPx > 0f)) return false;
            var inflate = Overlays.OverlayEngine.EllipseLegibilityScale(
                semiMajorPx,
                Overlays.OverlayEngine.SelectionMinSemiMajorPx * dpiScale,
                minScale: 1f);
            semiMajorPx *= inflate;
            semiMinorPx *= inflate;

            // Sample screen-space north unit vector by projecting a point 1' north
            // of the object and subtracting the projected centre. We only care about
            // direction, so magnitude is renormalised. Bail if any projection fails
            // (object at antipode, etc.): crosshair fallback still works.
            if (!SkyMapProjection.ProjectWithMatrix(ra, dec, State.CurrentViewMatrix,
                    pixelsPerRadian, centerX, centerY, out var ox, out var oy)
                || !SkyMapProjection.ProjectWithMatrix(ra, dec + 1.0 / 60.0,
                    State.CurrentViewMatrix, pixelsPerRadian, centerX, centerY,
                    out var nx, out var ny))
            {
                return false;
            }

            var dnx = nx - ox;
            var dny = ny - oy;
            if (dnx * dnx + dny * dny < 1e-10f) return false;

            var paDeg = (double)shape.PositionAngle;
            if (double.IsNaN(paDeg)) paDeg = 0;
            var paRad = (float)double.DegreesToRadians(paDeg);

            // Major / minor axis screen directions come from the single shared helper so
            // this selection ellipse and the [O] overlay ellipse for the same object are
            // oriented identically (true sky position angle). The GPU overlay shader is a
            // hand-maintained mirror of the same convention -- see
            // Overlays.OverlayEngine.ComputeEllipseScreenAxes.
            var (majorX, majorY, minorX, minorY) =
                Overlays.OverlayEngine.ComputeEllipseScreenAxes(dnx, dny, paRad, State.MirrorView);

            semiAxisU = (semiMajorPx * majorX, semiMajorPx * majorY);
            semiAxisV = (semiMinorPx * minorX, semiMinorPx * minorY);
            return true;
        }

        private static readonly RGBAColor32 SparklineAxis = new(0x50, 0x50, 0x58, 0xFF);
        private static readonly RGBAColor32 SparklineLine = new(0x88, 0xEE, 0xCC, 0xFF);
        private static readonly RGBAColor32 SparklineNow  = new(0xFF, 0xEE, 0x60, 0xFF);

        // The sparkline's colours under Night come from the palette, as the panel's do (InfoPanelPalette).
        private static bool Night => GuiTheme.State == UiThemeState.Night;
        private static RGBAColor32 SparklineLabelColour => Night ? GuiTheme.Palette.BodyText : SearchDimText;

        /// <summary>
        /// Draw a small vmag sparkline: magnitude vs time with the axis INVERTED (brighter/lower magnitude
        /// at the top), auto-scaled to the finite-sample range, with a left gutter carrying the bright/faint
        /// magnitude bounds and a dotted "now" marker at the window centre. Uses the tab's shared
        /// <c>DrawLine</c> / <c>FillCircle</c> / <c>DrawText</c> primitives so it works on GPU and TUI alike.
        /// </summary>
        private void DrawMagnitudeSparkline(
            ReadOnlySpan<float> mags, float x, float y, float w, float h,
            float fontSize)
        {
            var dpiScale = DpiScale;
            var fontPath = FontPath;
            var min = float.MaxValue;
            var max = float.MinValue;
            var finite = 0;
            foreach (var m in mags)
            {
                if (!float.IsNaN(m))
                {
                    if (m < min) min = m;
                    if (m > max) max = m;
                    finite++;
                }
            }

            if (finite < 2 || max - min < 1e-3f)
            {
                // Flat / degenerate curve (e.g. a distant comet whose brightness barely moves): a bare
                // label reads clearer than a flat line pinned to an arbitrary edge.
                DrawText("vmag ~flat".AsSpan(), fontPath, x, y, w, h,
                    fontSize * 0.8f, SparklineLabelColour, TextAlign.Near, TextAlign.Center);
                return;
            }

            var gutter = 30f * dpiScale;
            var plotX = x + gutter;
            var plotW = w - gutter;
            var range = max - min;

            // Axis frame (left + bottom).
            var axis = Night ? GuiTheme.Palette.Separator : SparklineAxis;
            DrawLine(plotX, y, plotX, y + h, axis);
            DrawLine(plotX, y + h, plotX + plotW, y + h, axis);

            // Bright (min mag) at top, faint (max mag) at bottom.
            var labelFont = fontSize * 0.7f;
            DrawText($"{min:F1}".AsSpan(), fontPath, x, y - labelFont * 0.2f, gutter - 3f, labelFont * 1.4f,
                labelFont, SparklineLabelColour, TextAlign.Far, TextAlign.Near);
            DrawText($"{max:F1}".AsSpan(), fontPath, x, y + h - labelFont * 1.2f, gutter - 3f, labelFont * 1.4f,
                labelFont, SparklineLabelColour, TextAlign.Far, TextAlign.Near);

            var n = mags.Length;
            var prevX = 0f;
            var prevY = 0f;
            var prevValid = false;
            for (var i = 0; i < n; i++)
            {
                if (float.IsNaN(mags[i]))
                {
                    prevValid = false;
                    continue;
                }
                var fx = plotX + plotW * (n == 1 ? 0.5f : i / (float)(n - 1));
                var fy = y + h * ((mags[i] - min) / range); // min -> top, max -> bottom
                if (prevValid)
                {
                    DrawLine(prevX, prevY, fx, fy, Night ? GuiTheme.Palette.Accent : SparklineLine);
                }
                prevX = fx;
                prevY = fy;
                prevValid = true;
            }

            // "Now" marker: the centre sample (the curve is centred on the viewing instant).
            var mid = n / 2;
            if (!float.IsNaN(mags[mid]))
            {
                var nx = plotX + plotW * (n == 1 ? 0.5f : mid / (float)(n - 1));
                var ny = y + h * ((mags[mid] - min) / range);
                var now = Night ? GuiTheme.Palette.BodyText : SparklineNow;
                DrawLine(nx, y, nx, y + h, now with { Alpha = 0x40 });
                FillCircle(nx, ny, 2.5f, now);
            }
        }

        // Rise/Transit/Set are UTC instants; render them in the site timezone, never the
        // machine timezone (.LocalDateTime would show UTC on a UTC-set machine).
        private static string FormatHHMM(DateTimeOffset? t, TimeSpan siteTimeZone)
            => t is { } dt ? $"{dt.ToOffset(siteTimeZone):HH:mm}" : "--:--";

        // Walk PlannerState.Proposals to see if this catalog index is pinned.
        // Called once per frame while the info panel is visible; proposals are few
        // so O(n) is fine. ImmutableArray enumerator is zero-alloc.
        private static bool IsPinned(PlannerState plannerState, CatalogIndex catIdx)
        {
            foreach (var p in plannerState.Proposals)
            {
                if (p.Target.CatalogIndex == catIdx) return true;
            }
            return false;
        }

        /// <summary>
        /// Opens the search window, or closes it again. What the F3 binding declared on the tab's own
        /// surface does (<c>RenderSearchBinding</c>).
        /// </summary>
        /// <remarks>
        /// Up/Down over the result list is <see cref="SearchInteraction.HandleNavKey"/>'s while the
        /// modal's input has the keyboard, which the router hands it -- the modal always focuses the input
        /// on open, so an arrow-nav fallback here would be unreachable.
        /// </remarks>
        protected void ToggleSearch()
        {
            // Two statements, not a conditional expression: PostSignal is generic over the signal TYPE
            // and the bus dispatches on it, so a ternary widening both arms to object would post a signal
            // no subscriber is listening for -- silently.
            if (State.Search.IsOpen)
            {
                PostSignal(new CloseSkyMapSearchSignal());
            }
            else
            {
                PostSignal(new OpenSkyMapSearchSignal());
            }

            State.NeedsRedraw = true;
        }

        /// <summary>
        /// Detect click-vs-drag on the map and emit a <see cref="SkyMapClickSelectSignal"/>
        /// when the mouse didn't move far enough to count as a pan.
        /// Call from the tab's <c>MouseUp</c> handler before <see cref="HandleDragEndInternal"/>.
        /// </summary>
        protected bool TryEmitClickSelect(float upX, float upY)
        {
            if (State.Search.IsOpen) return false;
            if (State.IsPinching) return false;

            // Modifiers must be read BEFORE Release resets the gesture to idle.
            var downModifiers = _mapGesture.DownModifiers;
            if (_mapGesture.Release(upX, upY) != GestureOutcome.Tap)
            {
                return false; // never armed (press didn't reach the map) or classified as a drag-pan
            }

            EmitSelectAt(upX, upY, downModifiers);
            return true;
        }

        /// <summary>
        /// Arm the click-vs-drag gesture at the mouse-down location (and modifiers).
        /// Call from the tab's <c>MouseDown</c> handler. The modifiers are captured here
        /// because <see cref="InputEvent.MouseUp"/> does not carry them, only
        /// <see cref="InputEvent.MouseDown"/> does, and the click-select fires on mouse-up.
        /// </summary>
        protected void RememberMouseDown(float x, float y, InputModifier modifiers = InputModifier.None)
            => _mapGesture.Arm(x, y, modifiers, Scale);

        /// <summary>
        /// Project ppr for click-handling code outside this partial.
        /// </summary>
        internal (double Ppr, float CenterX, float CenterY) GetProjectionParams()
        {
            var ppr = SkyMapProjection.PixelsPerRadian(_contentHeight, State.FieldOfViewDeg);
            var cx = _contentX + _contentWidth * 0.5f;
            var cy = _contentY + _contentHeight * 0.5f;
            return (ppr, cx, cy);
        }

        /// <summary>
        /// Expose the cached viewing time + site for click-select handlers routed
        /// through <see cref="AppSignalHandler"/>.
        /// </summary>
        internal (double SiteLat, double SiteLon, DateTimeOffset ViewingUtc, Matrix4x4 ViewMatrix) GetClickContext(PlannerState plannerState)
        {
            var siteLat = plannerState.SiteLatitude;
            var siteLon = plannerState.SiteLongitude;
            var viewingUtc = plannerState.PlanningDate?.ToUniversalTime() ?? _cachedLiveTime;
            return (siteLat, siteLon, viewingUtc, State.CurrentViewMatrix);
        }
    }
}

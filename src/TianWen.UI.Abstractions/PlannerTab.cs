using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using DIR.Lib;
using SharpAstro.Raster;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// Renderer-agnostic Planner tab. The top-level frame is a declarative layout tree branched on
    /// aspect (see <see cref="BuildFrameLayout"/>): landscape docks the target list left with the
    /// details strip bottom-right and the chart filling the remainder; portrait (phones, narrow
    /// windows) stacks chart / compact details / list vertically instead. All three regions paint
    /// with opaque backgrounds into rects sourced from the same arranged tree hit-testing uses.
    /// </summary>
    public class PlannerTab<TSurface>(Renderer<TSurface> renderer) : PixelWidgetBase<TSurface>(renderer), IPointerMoveChange
    {
        /// <summary>Where a picture host reports a load it could not finish; set by the host like the atlas's.</summary>
        public ILogger? Logger { get; set; }

        // Layout constants (at 1x scale)
        private const float BaseTargetListWidth    = 330f;
        private const float BaseDetailsPanelHeight = 120f;
        private static readonly float BaseFontSize     = GuiTheme.Metrics.BaseFontSize;
        private static readonly float BaseHeaderHeight = GuiTheme.Metrics.HeaderHeight;
        private const float BaseItemHeight         = 22f;
        internal const float BasePadding            = 6f;

        // Portrait (H > W: phones, narrow windows) reflow constants. The landscape left-list dock
        // would eat most of a narrow screen and squash the chart to a sliver, so portrait stacks
        // chart / details / list vertically instead (see BuildFrameLayout).
        private const float PortraitChartAspect       = 0.72f; // chart height as a fraction of the full width (natural plot aspect)
        private const float PortraitChartMaxFraction  = 0.45f; // ...but never more than this fraction of the content height
        private const float PortraitDetailsCollapse   = 48f;   // an info strip shorter than this is unreadable -> collapses away
        private const float PortraitDetailsLineHeight = 1.5f;  // min readable line height (x fontSize) driving the portrait line budget
        private const float LandscapeListMaxFraction  = 0.42f; // cap the fixed list width on small landscape windows
        // Keyed Fill leaves routing the three custom-painted regions out of the arranged frame tree.
        private const string ChartFillKey   = "chart";
        private const string ListFillKey    = "list";
        private const string DetailsFillKey = "details";
        // ...and the three the target list panel carves itself into (header / search strip / rows).
        private const string ListHeaderFillKey = "listHeader";
        private const string ListSearchFillKey = "listSearch";
        private const string ListItemsFillKey  = "listItems";
        // The suggestion dropdown IS a list, so the keyboard's position in it is a ListCursor rather than
        // an index kept beside the rows; this is the id its rows declare.
        private const string SuggestionListId = "Suggestion";

        // Colors
        private static RGBAColor32 PanelBgOpaque            => GuiTheme.Palette.PanelBg;
        // These are PROPERTIES, not static readonly fields: a field initialiser snapshots the palette
        // at type-init, so this tab went on painting the startup scheme through every theme switch.
        // RGBAColor32 is a struct, so reading through allocates nothing.
        private static RGBAColor32 HeaderBg                 => GuiTheme.Palette.HeaderBg;
        private static RGBAColor32 HeaderText               => GuiTheme.Palette.HeaderText;
        private static RGBAColor32 ItemText                 => GuiTheme.Palette.BodyText;
        private static RGBAColor32 SelectedBg               => GuiTheme.Palette.Selection;
        private static RGBAColor32 SelectedText             => GuiTheme.Palette.BodyText;
        // A pin is a positive state, so it borrows Success rather than a teal of its own.
        private static RGBAColor32 PinnedBg                 => GuiTheme.Mix(GuiTheme.Palette.PanelBg, GuiTheme.Palette.Success, 0.25f);
        private static RGBAColor32 PinnedText               => GuiTheme.Palette.Success;
        // Unpin on the map's panel does the same and wears the same.
        private static RGBAColor32 RemoveBtnBg              => GuiTheme.DangerButtonBg;
        private static RGBAColor32 RemoveMark               => GuiTheme.ReadableInkWhenLit(RemoveBtnBg, GuiTheme.DangerButtonHoverBg, GuiTheme.Palette.Error);
        private static RGBAColor32 AddMark                  => GuiTheme.ReadableInkWhenLit(PinnedBg, PinnedText);
        private static RGBAColor32 DimText                  => GuiTheme.Palette.DimText;
        private static RGBAColor32 DetailsBg                => GuiTheme.Palette.ContentBg;
        private static RGBAColor32 DetailsNameText          => GuiTheme.Palette.BodyText;
        private static RGBAColor32 DetailsInfoText          => GuiTheme.Palette.DimText;
        private static RGBAColor32 SeparatorColor           => GuiTheme.Palette.Separator;
        private static RGBAColor32 FilterBtnBg              => GuiTheme.Palette.Separator;
        private static RGBAColor32 ActiveFilterBg           => GuiTheme.PrimaryButtonBg; // a filter that is ON is a selection (#2125)
        private static RGBAColor32 FilterBtnText            => GuiTheme.Palette.BodyText;
        private static RGBAColor32 DropdownBg               => GuiTheme.Palette.PanelBg;
        private static RGBAColor32 DropdownSelBg            => GuiTheme.Palette.Selection;
        private static RGBAColor32 DropdownBorder           => GuiTheme.Palette.SeparatorStrong;

        private IReadOnlyList<ScoredTarget> _lastFilteredTargets = [];

        /// <summary>Reference to the planner state from the last Render call.</summary>
        private PlannerState? _state;


        // Layout rects computed during Render, used by hit testing
        private RectF32 _targetListRect;
        private RectF32 _listItemsRect;
        private RectF32 _chartRect;
        private (float X, float Y)? _appMousePosition;
        private DateTimeOffset? _currentTime;
        private ITimeProvider? _timeProvider;
        private float _itemHeight;
        private float _searchBarBottom;
        private float _searchBarLeft;
        private float _searchBarWidth;
        // Atom-model scroll controller for the target list (DIR.Lib). Row-snapped selection list with an
        // interactive scrollbar; replaces the hand-rolled ScrollBar + fractional wheel-accumulator wiring.
        private readonly ListScrollController _targetScroll = new ListScrollController { SnapToAtom = true };

        /// <summary>The filtered target list from the last render pass.</summary>
        public IReadOnlyList<ScoredTarget> FilteredTargets => _lastFilteredTargets;

        /// <summary>The target list panel rect from the last render pass (for scroll wheel detection).</summary>
        public RectF32 TargetListRect => _targetListRect;

        /// <summary>Current scroll offset (in whole items) for the target list, backed by the atom controller.</summary>
        public int ScrollOffset { get => _targetScroll.AtomOffset; set => _targetScroll.AtomOffset = value; }

        /// <summary>Number of visible rows from the last render (the controller's visible-atom count).</summary>
        public int VisibleRows => _targetScroll.VisibleAtoms;

        /// <summary>
        /// Adjusts the scroll offset so that the item at <paramref name="index"/> is visible
        /// (delegates to the controller's minimal-scroll EnsureVisible).
        /// </summary>
        public void EnsureVisible(int index) => _targetScroll.EnsureVisible(index);

        /// <summary>
        /// Renders the planner tab into the given content area. The frame layout (chart / target
        /// list / details) branches on the content rect's aspect -- see <see cref="BuildFrameLayout"/>.
        /// </summary>
        public void Render(
            PlannerState state,
            RectF32 contentRect,
            ITimeProvider timeProvider,
            (float X, float Y) mouseScreenPosition = default)
        {
            _state = state;
            // DPI comes from the inherited DpiScale (host-set); local alias keeps the px math unchanged.
            var dpiScale = DpiScale;
            var headerHeight     = BaseHeaderHeight * dpiScale;
            var itemHeight       = BaseItemHeight * dpiScale;
            var fontSize         = BaseFontSize * dpiScale;
            var padding          = BasePadding * dpiScale;

            _itemHeight = itemHeight;
            _appMousePosition = mouseScreenPosition;

            BeginFrame();

            // Compute filtered target list (respects rating filter, always includes proposed)
            var filteredTargets = PlannerActions.GetFilteredTargets(state);
            _lastFilteredTargets = filteredTargets;

            // Top-level frame: a declarative Layout.Builder tree branched on aspect (the immediate-mode
            // media query -- the tree is rebuilt every frame, so orientation is just a C# branch).
            // RenderLayout paints nothing here (the frame tree is pure keyed Fill leaves) but captures
            // the arranged tree for the DEBUG inspector's describe_layout; the regions themselves render
            // below in explicit order with opaque backgrounds.
            var portrait = contentRect.Height > contentRect.Width;
            var arranged = RenderLayout(
                BuildFrameLayout(contentRect.Width / dpiScale, contentRect.Height / dpiScale, portrait),
                contentRect);
            _targetListRect = ArrangedFills.RectOf(arranged, ListFillKey);
            var detailsRect = ArrangedFills.RectOf(arranged, DetailsFillKey);
            DetailsRect = detailsRect;
            PaintedDetailsTextRect = default;
            PaintedDetailLines = [];
            _chartRect = ArrangedFills.RectOf(arranged, ChartFillKey);

            // --- 1. Altitude chart ---
            var selectedIndex = state.SelectedTargetIndex >= 0
                                && state.SelectedTargetIndex < filteredTargets.Count
                ? state.SelectedTargetIndex
                : (int?)null;

            var now = timeProvider.GetUtcNow().ToOffset(state.SiteTimeZone);
            _currentTime = now;
            _timeProvider = timeProvider;

            // Always hand the chart the live "now". The renderer only draws the elapsed-time
            // shade when now falls inside the displayed night's [tStart, tEnd] window, so it
            // self-hides for any other night. Gating on PlanningDate == null was wrong: arrowing
            // back to today sets PlanningDate to a concrete (non-null) date, which used to suppress
            // the shade even though the chart is showing tonight.
            var chartCurrentTime = now;
            // Only show mouse follower when not dragging and mouse is inside the chart area
            (float, float)? mousePos = null;
            if (state.DraggingSliderIndex < 0 && _appMousePosition is var (mx, my)
                && _chartRect.Contains(mx, my))
            {
                mousePos = (mx, my);
            }

            RenderChart(state, _chartRect, selectedIndex, chartCurrentTime, mousePos);

            // Register slider hit regions for drag interaction
            RegisterSliderHitRegions(state);

            // --- 2. Target list panel (opaque background; left dock in landscape, bottom fill in portrait) ---
            RenderTargetList(
                state, _targetListRect,
                headerHeight, itemHeight, fontSize, padding);

            // --- 3. Details panel (opaque background). In a squeezed portrait the strip collapses away
            // entirely (CollapseBelow) -- its Fill leaf is then absent from the arranged tree and the
            // rect comes back empty. Portrait also gets a line budget so the compact strip shows the
            // most important lines at a readable size instead of cramming all of them.
            // Worked out once so the strip and RenderLargePicture agree on whether the scrim is drawn this frame.
            var largePictureOpen = state.PictureExpanded && SelectedPicture(state) is not null;
            if (detailsRect.Width > 0f && detailsRect.Height > 0f)
            {
                var maxLines = portrait
                    ? Math.Max(2, (int)(detailsRect.Height / (fontSize * PortraitDetailsLineHeight)))
                    : int.MaxValue;
                RenderDetailsPanel(state, detailsRect, fontSize, padding, maxLines, withPicture: !portrait, largePictureOpen);
            }

            // Last of everything the tab paints: paint order is z-order for pixels and hit test alike.
            RenderLargePicture(state, contentRect);
        }

        /// <summary>The key of the details strip's text column, beside the picture section when there is one.</summary>
        internal const string DetailsTextFillKey = "detailsText";

        /// <summary>The widest share of the strip its picture section may take, so the text keeps the most.</summary>
        internal const float DetailsPictureMaxShare = 0.4f;

        /// <summary>
        /// The colours the picture section and the large view paint with: the credit row's, which is all they take
        /// from a panel palette, and the theme's for the rest, never painted here.
        /// </summary>
        private static ObjectInfoPanel.PanelPalette PicturePalette
            => new(
                Background: GuiTheme.Palette.PanelBg, Border: GuiTheme.Palette.Separator,
                Text: GuiTheme.Palette.BodyText, DimText: GuiTheme.Palette.DimText,
                ButtonText: GuiTheme.Palette.BodyText, GotoBg: FilterBtnBg, DisabledBg: FilterBtnBg,
                ViewBg: FilterBtnBg, PinBg: FilterBtnBg, UnpinBg: FilterBtnBg, Link: GuiTheme.Palette.Accent);

        /// <summary>
        /// Draws an object's picture into its slot (the details strip's thumbnail and the large view). The base
        /// draws nothing, so the slot keeps its dark frame: this renderer-agnostic tab cannot draw an image, and
        /// the hosts that can override it (a Vulkan texture on the desktop).
        /// </summary>
        /// <param name="image">The picture, whose <see cref="ObjectArticleImage.ThumbnailUrl"/> the host fetches.</param>
        /// <param name="rect">The slot, in surface pixels. Its width is what the host asks Wikimedia for.</param>
        protected virtual void DrawObjectPicture(in ObjectArticleImage image, RectF32 rect)
        {
        }

        /// <summary>The selected target's verified article picture, or null for none (or no selection).</summary>
        private ObjectArticleImage? SelectedPicture(PlannerState state)
            => state.SelectedTargetIndex >= 0 && state.SelectedTargetIndex < _lastFilteredTargets.Count
                ? ObjectInfoPanel.PictureFor(_lastFilteredTargets[state.SelectedTargetIndex].Target.CatalogIndex, state.ObjectDb)
                : null;

        /// <summary>
        /// The selected target's picture open large over the tab, painted AFTER everything else (the same rule and
        /// the same placement as the atlas's: <see cref="ObjectInfoPanel.PlaceLargePicture"/>). Retired for a
        /// selection with no picture.
        /// </summary>
        private void RenderLargePicture(PlannerState state, RectF32 contentRect)
        {
            if (!state.PictureExpanded)
            {
                return;
            }

            if (SelectedPicture(state) is not { } picture)
            {
                state.PictureExpanded = false;
                return;
            }

            var (scrim, body, bodyRect) = ObjectInfoPanel.PlaceLargePicture(
                contentRect, in picture, PicturePalette, DpiScale, CollapsePicture);
            RenderLayout(scrim, contentRect);
            RenderLayout(body, bodyRect, drawFill: (fill, rect) =>
            {
                if (fill.Key == ObjectInfoPanel.LargePictureFillKey)
                {
                    DrawObjectPicture(in picture, rect);
                }
            });
        }

        /// <summary>Asks for another frame, for a host whose picture arrives after the frame that asked for it.</summary>
        protected void RequestRedraw()
        {
            if (_state is { } state)
            {
                state.NeedsRedraw = true;
            }
        }

        private void CollapsePicture()
        {
            if (_state is { } state)
            {
                state.PictureExpanded = false;
                state.NeedsRedraw = true;
            }
        }

        /// <summary>
        /// The top-level frame tree (design units; the engine applies dpiScale). Landscape: target list
        /// docked left (capped so a small window can never starve the chart), details strip docked
        /// bottom-right, chart fills the remainder -- the geometry the tab has always had. Portrait:
        /// chart spans the full width on top at a natural aspect, a compact details strip sits under it
        /// (max-clamped star that collapses entirely when too short to read), and the target list fills
        /// the rest (min-clamped so it can never be squeezed to nothing).
        /// </summary>
        private static Layout.Node BuildFrameLayout(float contentWDesign, float contentHDesign, bool portrait)
        {
            if (portrait)
            {
                var chartH = MathF.Min(contentWDesign * PortraitChartAspect, contentHDesign * PortraitChartMaxFraction);
                return Layout.Builder.VStack(
                    Layout.Builder.Fill(key: ChartFillKey).WStar().HFixed(chartH),
                    Layout.Builder.Fill(key: DetailsFillKey).WStar()
                        .HStar(1f, max: BaseDetailsPanelHeight)
                        .CollapseBelow(PortraitDetailsCollapse),
                    Layout.Builder.Fill(key: ListFillKey).WStar().HStar(2f, min: BaseItemHeight * 4f));
            }

            var listW = MathF.Min(BaseTargetListWidth, contentWDesign * LandscapeListMaxFraction);
            return Layout.Builder.Dock(
                Layout.Builder.Fill(key: ChartFillKey).Stretch(),
                Layout.Builder.Left(Layout.Builder.Fill(key: ListFillKey), listW),
                Layout.Builder.Bottom(Layout.Builder.Fill(key: DetailsFillKey), BaseDetailsPanelHeight));
        }

        /// <summary>Chart rect from last render (for slider drag coordinate conversion).</summary>
        public RectF32 ChartRect => _chartRect;

        /// <summary>The details strip's rect from the last render (empty when it collapsed away).</summary>
        public RectF32 DetailsRect { get; private set; }

        /// <summary>The column the details strip's text had last render: the strip less its picture section, when it has one.</summary>
        public RectF32 PaintedDetailsTextRect { get; private set; }

        /// <summary>The lines the details strip painted last render, so a test reads what was drawn.</summary>
        public IReadOnlyList<string> PaintedDetailLines { get; private set; } = [];

        /// <summary>
        /// Renders the altitude chart. Override in GPU-backed subclasses to use cached textures.
        /// Default implementation renders directly via the renderer.
        /// </summary>
        protected virtual void RenderChart(PlannerState state, RectF32 chartRect,
            int? selectedIndex, DateTimeOffset? chartCurrentTime, (float, float)? mousePos)
        {
            // AltitudeChartRenderer is a static (non-widget) helper, so it keeps its font params -- fed here
            // from the inherited FontPath / EmojiFontPath (host-set) properties.
            AltitudeChartRenderer.Render(Renderer, state, FontPath,
                (int)chartRect.X, (int)chartRect.Y, (int)chartRect.Width, (int)chartRect.Height,
                selectedIndex, chartCurrentTime, mousePos, EmojiFontPath, DpiScale);
        }

        /// <summary>
        /// The chart as a click-to-place surface, with a grab handle over each divider.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Both ARM THEIR OWN DRAG, through <see cref="ClickableRegion.OnPress"/>'s
        /// <see cref="DragCapture"/>. That is what deleted the press / move / release branch trio every
        /// host carried for this one control, and <c>HitResult.SliderHit</c> with it: a region that can
        /// start a gesture needs no hit result for a dispatcher to recognise.
        /// </para>
        /// <para>
        /// ORDER IS LOAD-BEARING. The chart registers first and the handles after it, because a later
        /// registration wins the hit -- so a press on a handle grabs it and a press anywhere else in the
        /// plot places the nearest one. The other way round makes every handle unreachable, and it looks
        /// like click-to-place working perfectly.
        /// </para>
        /// </remarks>
        private void RegisterSliderHitRegions(PlannerState state)
        {
            var chart = _chartRect;
            RegisterClickable(chart.X, chart.Y, chart.Width, chart.Height,
                new HitResult.ButtonHit(PlannerSliderInteraction.ChartRegion),
                onPress: press => PlannerSliderInteraction.BeginPlaceNearest(state, chart, press.X, press.Y, DpiScale));

            // Band geometry (including the plot-Y bound that keeps a click on the weather band above the
            // plot from grabbing a divider) is shared with every other host that hit-tests this chart.
            var bands = PlannerSliderInteraction.GetHitBands(
                state, chart, PlannerSliderInteraction.DefaultBandWidth * DpiScale, DpiScale);

            for (var i = 0; i < bands.Count; i++)
            {
                var band = bands[i];
                var index = i;
                RegisterClickable(band.X, band.Y, band.Width, band.Height,
                    new HitResult.ButtonHit(PlannerSliderInteraction.DividerRegion),
                    onPress: _ =>
                    {
                        PlannerActions.SelectSlider(state, index);
                        return PlannerSliderInteraction.BeginDrag(state, index, chart, DpiScale);
                    });
            }
        }

        // -----------------------------------------------------------------------
        // Target list
        // -----------------------------------------------------------------------

        private void RenderTargetList(
            PlannerState state,
            RectF32 rect,
            float headerHeight, float itemHeight, float fontSize, float padding)
        {
            var dpiScale = DpiScale;
            var fontPath = FontPath;
            var searchH = (int)(itemHeight * 1.1f);

            // Sub-layout: header top, search strip below, items fill remainder. A Dock tree of keyed Fill
            // leaves rather than the older PixelLayout cursor -- the engine docks through the very same
            // DockLayout that cursor wrapped, so the three rects are identical, and the arrangement is now
            // visible to the DEBUG inspector's describe_layout like the rest of the tab's geometry. The
            // sizes here are already device px (headerHeight / searchH were scaled by the caller), so the
            // tree is arranged at DesignScale.One -- one design unit is one device px.
            var listArranged = RenderLayout(
                Layout.Builder.Dock(
                    Layout.Builder.Fill(key: ListItemsFillKey),
                    Layout.Builder.Top(Layout.Builder.Fill(key: ListHeaderFillKey), headerHeight),
                    Layout.Builder.Top(Layout.Builder.Fill(key: ListSearchFillKey), searchH + 4f)),
                rect, scale: DesignScale.One);
            var headerRect = ArrangedFills.RectOf(listArranged, ListHeaderFillKey);
            var searchStripRect = ArrangedFills.RectOf(listArranged, ListSearchFillKey);
            _listItemsRect = ArrangedFills.RectOf(listArranged, ListItemsFillKey);

            // Hand the controller this frame's geometry (viewport = the items rect, one atom = one row) up
            // front, so ContentArea -- the width with the scrollbar column reserved -- drives the header and
            // row widths. The controller owns the offset + wheel/drag/thumb math + the trackpad carry, and
            // VisibleRows() below owns per-row placement; the consumer keeps no scrollbar-width math.
            var filtered = _lastFilteredTargets;
            var totalItems = filtered.Count;
            _targetScroll.SetExtent(_listItemsRect, itemHeight, totalItems, Scale);
            var contentW = _targetScroll.ContentArea.Width;

            // Save search bar geometry for dropdown overlay
            _searchBarBottom = searchStripRect.Bottom;
            _searchBarLeft = rect.X + padding;
            _searchBarWidth = contentW - padding * 2f;

            // Opaque background covers the chart behind the list
            RenderLayout(Layout.Builder.Spacer().Bg(PanelBgOpaque), rect);

            // Header: full-width bg (panel chrome) behind a [title * | filter button] HStack. The filter
            // button is a declarative node (was a RenderButton); the title is the star cell.
            RenderLayout(Layout.Builder.Spacer().Bg(HeaderBg), headerRect);

            var filterBtnLabel = state.MinRatingFilter > 0f
                ? $"\u2605{state.MinRatingFilter:F0}+"
                : "All";
            var (filterBtnBg, filterBtnInk, filterBtnHover) = state.MinRatingFilter > 0f
                ? (ActiveFilterBg, GuiTheme.PrimaryButtonInk, GuiTheme.PrimaryButtonHoverBg)
                : (FilterBtnBg, FilterBtnText, GuiTheme.Hover(FilterBtnBg));
            var headerContent = Layout.Builder.HStack(
                    Layout.Builder.Text("Tonight's Best", BaseFontSize, HeaderText).WStar().HStar(),
                    Layout.Builder.Text(filterBtnLabel, BaseFontSize * 0.9f, filterBtnInk, TextAlign.Center, TextAlign.Center)
                        .WFixed(60f).HStar().Bg(filterBtnBg).BgHover(filterBtnHover)
                        .Clickable(new HitResult.ButtonHit("CycleFilter"), _ =>
                        {
                            PlannerActions.CycleRatingFilter(state);
                            state.SelectedTargetIndex = 0;
                            ScrollOffset = 0;
                        }))
                .WithGap(BasePadding);
            RenderLayout(headerContent,
                new RectF32(headerRect.X + padding, headerRect.Y, contentW - padding * 2f, headerRect.Height));

            // Search field below the header (within the search strip, with 2px top gap). Declared rather
            // than hand-placed: this was the last direct RenderTextInput call in the app, kept on the
            // integer signature because it had no arranged rect of its own. It has one now.
            RenderLayout(
                Layout.Builder.TextInput(state.SearchInput, BaseFontSize * 0.9f),
                new RectF32(rect.X + padding, searchStripRect.Y + 2, contentW - padding * 2f, searchH));

            var pinnedCount = state.PinnedCount;
            var drawnSeparator = false;

            // VisibleRows() yields each visible atom with its content rect (scrollbar column reserved,
            // overflow clipped) -- no hand-rolled rowY / content width / break here.
            foreach (var (i, rowRect) in _targetScroll.VisibleRows())
            {
                // Draw separator line between pinned and unpinned sections
                if (!drawnSeparator && i >= pinnedCount && pinnedCount > 0)
                {
                    RenderLayout(Layout.Builder.Spacer().Bg(SeparatorColor),
                        new RectF32(rowRect.X + padding, rowRect.Y - 1f, rowRect.Width - padding * 2f, 1f));
                    drawnSeparator = true;
                }

                var scored     = filtered[i];
                var isSelected = i == state.SelectedTargetIndex;
                var isPinned   = i < pinnedCount;

                var rowBg = isSelected ? SelectedBg
                          : isPinned   ? PinnedBg
                                       : PanelBgOpaque;
                // Each in an ink that is read on the row's own ground: a pin's green on its wash was 3.6:1 in Light.
                var rowTextColor = GuiTheme.ReadableInk(rowBg, isSelected ? SelectedText
                                                             : isPinned   ? PinnedText
                                                                          : ItemText);
                var infoTextColor = GuiTheme.ReadableInk(rowBg, isSelected ? SelectedText : DimText);

                // Altitude / peak time shown right-aligned (start time for pinned, peak altitude otherwise).
                string infoStr;
                if (isPinned)
                {
                    var startTime = i == 0 || state.HandoffSliders.Length == 0
                        ? state.AstroDark
                        : i - 1 < state.HandoffSliders.Length
                            ? state.HandoffSliders[i - 1]
                            : scored.OptimalStart;
                    infoStr = startTime.ToOffset(state.SiteTimeZone).ToString("HH:mm");
                }
                else
                {
                    infoStr = $"{scored.OptimalAltitude:F0}\u00b0";
                }

                // Pin/unpin button leaf: [-] removes a pinned target, [+] pins an unpinned one. Its own
                // hit wins over the row-selection hit for the button column (inner registrations win).
                Layout.Node pinLeaf;
                if (isPinned)
                {
                    var capturedPinIdx = PlannerActions.FindProposalIndex(state.Proposals, scored.Target);
                    pinLeaf = Layout.Builder.Icon(Layout.IconKind.Minus, BaseFontSize * Layout.Content.Icon.TextSizeRatio, RemoveMark)
                        .WFixed(BaseFontSize * 1.5f).HStar().Bg(RemoveBtnBg)
                        .Clickable(
                            capturedPinIdx >= 0 ? new HitResult.ButtonHit("RemoveProposal") : null,
                            capturedPinIdx >= 0 ? (Action<InputModifier>)(_ =>
                            {
                                PlannerActions.RemoveProposal(state, capturedPinIdx);
                                if (state.SelectedTargetIndex >= state.PinnedCount)
                                {
                                    state.SelectedTargetIndex = Math.Max(0, state.SelectedTargetIndex - 1);
                                }
                            }) : null);
                    if (capturedPinIdx >= 0) pinLeaf = pinLeaf.BgHover(GuiTheme.DangerButtonHoverBg);
                }
                else
                {
                    var capturedTarget = scored.Target;
                    pinLeaf = Layout.Builder.Icon(Layout.IconKind.Plus, BaseFontSize * Layout.Content.Icon.TextSizeRatio, AddMark)
                        .WFixed(BaseFontSize * 1.5f).HStar().Bg(PinnedBg).BgHover(GuiTheme.Hover(PinnedBg))
                        .Clickable(new HitResult.ButtonHit("AddProposal"), _ =>
                        {
                            // Match the keyboard-pin behaviour: the selection follows the pinned target
                            // up into the pinned section, and we scroll it into view.
                            PlannerActions.ToggleProposal(state, capturedTarget, followPinnedSelection: true);
                            EnsureVisible(state.SelectedTargetIndex);
                        });
                }

                // Whole row: [pad | name * | type | info | pad | pin]. Column widths + fonts are raw design
                // units (the engine applies dpiScale); the row is arranged into rowRect (the controller's
                // per-atom content rect) so the Star name cell fills the remaining width. Only pinLeaf acts on a
                // press; the row body is unclaimed so a press falls through to the controller (tap selects), and
                // the name, a region for its hover text, hands its presses on to it.
                Layout.Node Spacer() => Layout.Builder.Spacer().ColW(BasePadding);
                Layout.Node Cell(string text, float fontMul, RGBAColor32 color, TextAlign halign, float widthDesign) =>
                    widthDesign > 0f
                        ? Layout.Builder.Text(text, BaseFontSize * fontMul, color, halign, TextAlign.Center).WFixed(widthDesign).HStar()
                        : Layout.Builder.Text(text, BaseFontSize * fontMul, color, halign, TextAlign.Center).Stretch();
                // Row select is no longer a registered clickable: a press on the row body falls through to
                // the controller (tap-on-release selects, drag scrolls). The pin button stays a registered
                // clickable and wins first via HitTestAndDispatch (topmost / later-registration).
                var row = Layout.Builder.HStack(
                    Spacer(),
                    Cell(scored.Target.Name, 1f, rowTextColor, TextAlign.Near, 0f).WithTooltip(scored.Target.Name) // the column may cut a long name
                        .InScrolledRow(new HitResult.ListItemHit("TargetName", i), _targetScroll, () => state.NeedsRedraw = true),
                    Cell(scored.ObjectType.ToAbbreviation(), 0.85f, GuiTheme.ReadableInk(rowBg, DimText), TextAlign.Near, BaseFontSize * 3.2f),
                    Cell(infoStr, 1f, infoTextColor, TextAlign.Far, BaseFontSize * 3.5f),
                    Spacer(),
                    pinLeaf)
                    .Bg(rowBg);
                RenderLayout(row, rowRect);
            }

            // Scrollbar: the controller draws its own track + thumb at the right edge of its viewport
            // (no-op when the list fits).
            _targetScroll.DrawScrollBar(FillRect);

            // Autocomplete dropdown (overlay, painted last so it's on top)
            if (state.Search is { Results.Length: > 0 } && state.SearchInput.IsActive)
            {
                RenderSuggestionDropdown(state, itemHeight, fontSize, padding);
            }
            else
            {
                // Nothing of that list is painted, so a stale cursor would light nothing -- but leaving it
                // open would still claim the widget's one cursor for a list that is gone.
                ListCursor.Close();
            }
        }

        // -----------------------------------------------------------------------
        // Autocomplete dropdown
        // -----------------------------------------------------------------------

        private void RenderSuggestionDropdown(
            PlannerState state,
            float itemHeight, float fontSize, float padding)
        {
            // Guarded by the caller (state.Search is { Results.Length: > 0 }); re-checked so this method is
            // safe to call standalone. Suggestion list + highlight now live on the DIR.Lib SearchInteraction.
            if (state.Search is not { } search)
            {
                ListCursor.Close();
                return;
            }

            // The keyboard's position in this list IS the interaction's SelectedIndex -- SearchInteraction
            // owns Up/Down/Enter for the dropdown -- so the cursor is OPENED from it each paint rather than
            // being a second highlight index kept beside the rows. That is what lets the row declare its
            // highlight once, as .BgFocus over the ListItemHit it already registers for the mouse: what
            // lights up and what a click reaches are then the same row by construction.
            ListCursor.Open(SuggestionListId, search.SelectedIndex);

            var suggestions = search.Results;
            var dropdownH = suggestions.Length * itemHeight;
            var dropdownY = _searchBarBottom;

            // Clamp to not extend past the target list panel
            var maxH = _targetListRect.Bottom - dropdownY;
            if (dropdownH > maxH)
            {
                dropdownH = maxH;
            }

            // The dropdown is ONE arranged tree: a bordered panel (outer Box.Bg + Pad(1)) over a VStack of
            // draw==hit suggestion rows -- each row's highlight, indented label, and click surface are the
            // same arranged rect (was a FillRect border/bg + per-row FillRect/DrawText + a separate
            // RegisterClickable whose rect could drift). Sizes here are already device px, so the tree is
            // arranged at dpiScale 1 (design unit == device px). Commit on click is the mouse counterpart of
            // the keyboard Enter-on-highlighted path -- both go through PlannerState.CommitSuggestionAt.
            var rowFs = fontSize * 0.9f;
            var maxRows = itemHeight > 0 ? (int)(dropdownH / itemHeight) : 0;
            var rows = new List<Layout.Node>(Math.Min(suggestions.Length, maxRows));
            for (var i = 0; i < suggestions.Length && i < maxRows; i++)
            {
                var isHighlighted = i == search.SelectedIndex;
                var capturedSuggestion = i;
                var row = Layout.Builder.HStack(
                        Layout.Builder.Spacer().WFixed(padding).HStar(),
                        Layout.Builder.Text(suggestions[i], rowFs, isHighlighted ? SelectedText : ItemText).Stretch(),
                        Layout.Builder.Spacer().WFixed(padding).HStar())
                    .RowH(itemHeight)
                    .Clickable(new HitResult.ListItemHit(SuggestionListId, capturedSuggestion),
                        _ => search.CommitAt(capturedSuggestion))
                    // Unconditional: FocusBackground paints only while the cursor is on this row, and a row
                    // that is not the cursor's has no Background of its own, so the panel's DropdownBg shows
                    // through exactly as it did when the highlight was an `if (isHighlighted) .Bg(...)`.
                    .BgFocus(DropdownSelBg);
                rows.Add(row);
            }

            var panel = Layout.Builder.VStack([.. rows]).Bg(DropdownBg);
            var framed = Layout.Builder.VStack(panel.Stretch()).Bg(DropdownBorder).Pad(1f);
            RenderLayout(framed, new RectF32(_searchBarLeft - 1f, dropdownY - 1f, _searchBarWidth + 2f, dropdownH + 2f), scale: DesignScale.One);
        }

        // -----------------------------------------------------------------------
        // Details panel
        // -----------------------------------------------------------------------

        /// <summary>The details panel's Show in atlas button (<see cref="ViewInSkyMapSignal"/>).</summary>
        internal const string ShowInAtlasAction = "ShowInAtlas";

        // The narrowest details strip, in design units, that offers a picture section, and so keeps the Show in atlas
        // button clear of where one would stand. Under it the 60 % the text keeps is too little for the button AND a
        // name beside it (560x520 at 150 %: a 210-unit strip, the button over the name), so the strip offers no
        // picture and the button keeps the strip's end. By the STRIP's width, never the selection's, so the button
        // still stands in one place for every target. Not higher: a 1600 px window at 150 % with the GUI's interface
        // scale has a strip of about 598 units and shows its picture, so at 480 the name's room is the 60 % less the
        // button and its paddings, about 163 units, some eighteen characters at the name's size, and a longer name ends
        // in the strip's usual cut.
        internal const float DetailsPictureMinStripWidth = 480f;

        // The gap between the details strip's top edge and its Show in atlas button, in design units.
        private const float DetailsButtonTopMargin = 4f;

        private void RenderDetailsPanel(
            PlannerState state,
            RectF32 rect,
            float fontSize, float padding,
            int maxLines = int.MaxValue,
            bool withPicture = false,
            bool largePictureOpen = false)
        {
            var fontPath = FontPath;
            RenderLayout(Layout.Builder.Spacer().Bg(DetailsBg), rect);

            // Separator line at top
            RenderLayout(Layout.Builder.Spacer().Bg(SeparatorColor), new RectF32(rect.X, rect.Y, rect.Width, 1f));

            // The selected target's picture takes a section at the strip's right end, at the strip's own height
            // (the strip does not grow for it): a declared split, the text column a Fill beside the section, so the
            // text's width is the arranged one and never a sum. The section is offered only while the column it
            // leaves still holds every line of the strip; a narrow strip, a target with no picture and the compact
            // portrait strip keep the whole width for text as before.
            // The engine measures a line at the strip's own scale (design-unit font, MeasureContext's DpiScale), so
            // the fit rule is the one a declared Text node would be laid out by.
            var measureCtx = MeasureContext();
            bool Fits(string line, RectF32 column)
                => Layout.Engine.Measure(Layout.Builder.Text(line, BaseFontSize, DetailsInfoText),
                    new Layout.Size<float>(float.MaxValue, float.MaxValue), measureCtx).Width <= column.Width - padding * 2f;
            List<string> LinesFor(RectF32 column)
                => PlannerDetails.GetLines(state, _lastFilteredTargets, _currentTime, maxLines, line => Fits(line, column));

            var text = rect;
            List<string>? lines = null;
            var pictureOffered = withPicture && rect.Width / DpiScale >= DetailsPictureMinStripWidth;
            if (pictureOffered && SelectedPicture(state) is { } picture)
            {
                var dpiScale = DpiScale;
                var pictureH = ObjectInfoPanel.DesignPictureHeightIn(rect.Height / dpiScale);
                var sectionW = ObjectInfoPanel.DesignPictureSectionWidthFor(
                    in picture, pictureH, (rect.Width / dpiScale) * DetailsPictureMaxShare);
                // Under the open large view the credit is plain text: a host that draws a link as a DOM anchor
                // would otherwise leave it above the scrim, taking the press meant to close the view.
                var split = Layout.Builder.HStack(
                    Layout.Builder.Fill(key: DetailsTextFillKey).WStar().HStar(),
                    ObjectInfoPanel.BuildPictureSection(in picture, PicturePalette, onOpen: () =>
                        {
                            state.PictureExpanded = true;
                            state.NeedsRedraw = true;
                        }, designPictureHeight: pictureH, creditLinks: !largePictureOpen)
                        .WFixed(sectionW).HStar());
                var arranged = ArrangeLayout(split, rect, measureCtx);
                var column = ArrangedFills.RectOf(arranged, DetailsTextFillKey);
                var columnLines = LinesFor(column);
                // The name line gives way to the Show in atlas button and is not held to the column.
                if (columnLines.Skip(1).All(line => Fits(line, column)))
                {
                    PaintLayout(arranged, measureCtx, drawFill: (fill, slot) =>
                    {
                        if (fill.Key == ObjectInfoPanel.PictureFillKey)
                        {
                            DrawObjectPicture(in picture, slot);
                        }
                    });
                    text = column;
                    lines = columnLines;
                }
            }
            lines ??= LinesFor(text);
            PaintedDetailsTextRect = text;
            PaintedDetailLines = lines;
            if (lines.Count == 0)
            {
                DrawText("Select a target to see details.".AsSpan(), fontPath,
                    rect.X + padding, rect.Y, rect.Width - padding * 2f, rect.Height,
                    fontSize, DimText, TextAlign.Near, TextAlign.Center);
                return;
            }

            // Show in atlas, at the end of the name line: the mirror of the atlas panel's View in Planner,
            // which had no way back (reported 2026-09-28). The name line gives up the width it takes.
            var nameW = text.Width - padding * 2f;
            var shown = _lastFilteredTargets[state.SelectedTargetIndex].Target;
            var shownType = shown.CatalogIndex is { } shownIdx && state.ObjectDb?.TryLookupByIndex(shownIdx, out var shownObj) == true
                ? shownObj.ObjectType
                : ObjectType.Unknown;
            // ONE place whatever target is selected (reported 2026-11-16: it moved at almost every row). It was laid out
            // in the name line of the text column, so its left edge followed the picture's width, and jumped to the
            // strip's end for a target with none, while its top and height followed the line count. Now it ends where
            // the widest picture section there can be would begin (the strip less DetailsPictureMaxShare), at a fixed
            // margin under the strip's top, at its own height: none of which the selection changes. A strip that
            // offers no picture at all (the compact portrait one, and one under DetailsPictureMinStripWidth) keeps it
            // at the strip's end.
            var atlasButton = Layout.Builder.HStack(
                Layout.Builder.VStack(
                    Layout.Builder.Spacer().RowH(DetailsButtonTopMargin),
                    Layout.Builder.HStack(
                        Layout.Builder.Spacer().WStar(),
                        Layout.Builder.Button("Show in atlas", Layout.ButtonKind.Standard, () => PostSignal(
                                new ViewInSkyMapSignal(shown.Name, shown.RA, shown.Dec, shown.CatalogIndex, shownType)), GuiTheme.Theme,
                            hit: new HitResult.ButtonHit(ShowInAtlasAction)).WAuto(),
                        Layout.Builder.Spacer().WFixed(BasePadding))
                        .WStar().HAuto(),
                    Layout.Builder.Spacer().HStar())
                    .WStar(1f - DetailsPictureMaxShare).HStar(),
                Layout.Builder.Spacer().WStar(pictureOffered ? DetailsPictureMaxShare : 0f).HStar());
            // The name's row is the button's band: the button's height with the margin over it under it too, so the
            // name and the button share one middle and no line under the name stands beside the button. Only the name
            // gives up the width the button takes, read from where the engine put it. The other lines share what the
            // name's row leaves. (The rows were equal shares of the strip, which put the button across the second line
            // and often the third, where a line that cannot be shortened ran under it.)
            var buttonTop = rect.Y;
            var buttonBottom = rect.Y;
            foreach (var node in RenderLayout(atlasButton, rect))
            {
                if (node.Node.Hit is HitResult.ButtonHit { Action: ShowInAtlasAction })
                {
                    nameW = node.Bounds.X - (rect.X + padding) - padding;
                    buttonTop = node.Bounds.Y;
                    buttonBottom = node.Bounds.Y + node.Bounds.Height;
                }
            }
            // Always the band, never a share of the strip: the name then stays where it is too, whatever the line count.
            var nameH = MathF.Min(rect.Height, (buttonBottom - rect.Y) + (buttonTop - rect.Y));
            var restH = lines.Count > 1 ? (rect.Height - nameH) / (lines.Count - 1) : 0f;

            // The name line links to the object's Wikipedia article, the one the object-imagery bake
            // verified. Web-only affordance: the DOM text layer renders it as a real <a href>; the
            // desktop raster path ignores the href and draws the name as before. Null for bare positions
            // and for any object the bake verified no article for.
            var nameHref = PlannerDetails.GetWikipediaUrl(state, _lastFilteredTargets);

            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                var y = i == 0 ? rect.Y : rect.Y + nameH + restH * (i - 1);
                var rowH = i == 0 ? nameH : restH;

                // First line is the name (larger, white), rest are info (normal, grey)
                var fs = i == 0 ? BaseFontSize * 1.25f : BaseFontSize;
                var color = i == 0 ? DetailsNameText
                    : line.StartsWith("Imaging:") && line.Contains("m)") && !line.Contains("h ")
                        ? GuiTheme.ReadableInk(DetailsBg, GuiTheme.Palette.Warn) // warning color for short imaging windows
                        : line.StartsWith("Also:") ? DimText
                        : DetailsInfoText;

                // Selectable: these are the stable, copy-worthy detail lines (designations, coords,
                // photometry). Rasters exactly like DrawText on desktop; on the web a DOM text layer
                // renders them as real selectable text instead (Renderer.HostRendersSelectableText). The
                // name line additionally carries the Wikipedia href -> a real <a> on the web host.
                var lineW = i == 0 ? nameW : text.Width - padding * 2f;
                // Under the large view's canvas scrim the line is plain raster text: a host that draws selectable
                // text as DOM spans would otherwise leave it at full brightness above the scrim.
                // A node, so a line longer than its room ends in an ellipsis: a long name ran on under the button.
                var words = Layout.Builder.Text(line, fs, color, TextAlign.Near, TextAlign.Center).Selectable(!largePictureOpen).Stretch();
                if (i == 0)
                {
                    words = words.WithTooltip(line); // whole on hover, where the button leaves it too little room

                    // Desktop realization of the same link: register the name as a LinkHit region. The host
                    // owns what a link does -- the SDL/Vulkan chrome opens the OS browser on click; on the web
                    // the DOM <a> sits on top and intercepts the click, so this canvas region never dispatches
                    // there (no double open). No per-region OnClick: the host's central dispatch maps LinkHit
                    // uniformly, so every link behaves the same.
                    //
                    // The hand cursor is DECLARED here rather than derived by the host. A host that answers
                    // "is this a link?" with its own predicate is keeping a second copy of what the region
                    // list already knows, and every overlay drawn later silently invalidates it (see
                    // DIR.Lib's CursorKind remarks); stating it beside the click binds the two together.
                    if (nameHref is { } href && !largePictureOpen)
                    {
                        words = words.Clickable(new HitResult.LinkHit(href), cursor: CursorKind.Pointer);
                    }
                }

                RenderLayout(words, new RectF32(rect.X + padding, y, lineW, rowH));
            }
        }

        // -----------------------------------------------------------------------
        // Input handling
        // -----------------------------------------------------------------------

        public override bool HandleInput(InputEvent evt)
        {
            switch (evt)
            {
                // Wheel over the list panel scrolls the target list. The controller gates on the items
                // rect and keeps the fractional trackpad carry in its offset (the old ref-float accum).
                case InputEvent.Scroll(_, var sx, var sy, _) when _targetListRect.Contains(sx, sy):
                    if (_targetScroll.HandleInput(evt) && _state is not null) _state.NeedsRedraw = true;
                    return true;

                // Unclaimed left press (row sub-buttons are registered clickables that win first via
                // HitTestAndDispatch): arm the surface tap-or-drag, or grab the scrollbar thumb/track.
                case InputEvent.MouseDown(_, _, MouseButton.Left, _, _):
                    return ForwardTargetListInput(evt);

                // Drag scrolls; otherwise flag a redraw for the chart's mouse follower.
                case InputEvent.MouseMove(var mx, var my):
                    if (_targetScroll.HandleInput(evt))
                    {
                        if (_state is not null) _state.NeedsRedraw = true;
                        return true;
                    }
                    return NoteFollowerMove(mx, my);

                // Release: end a drag, or select the tapped row (tap-on-release).
                case InputEvent.MouseUp(_, _, MouseButton.Left):
                    return HandleTargetListRelease(evt);

                case InputEvent.KeyDown(var key, var modifiers):
                    return HandlePlannerKey(key, modifiers);

                default:
                    return false;
            }
        }

        // What the last move made the chart's hover draw: the follower's extent (null while it draws none), and whether
        // the pointer was on the weather band, whose tooltip the layout engine places.
        private RectF32? _followerDrawn;
        private bool _onWeatherBand;
        private RectF32? _followerChanged;
        private bool _followerUnstated;

        /// <summary>
        /// A pointer move over the chart, or off it: says whether what the chart's hover draws changed (a frame is owed)
        /// and records the extent of the change, so that frame repaints it alone (<see cref="IPointerMoveChange"/>, #2130).
        /// The chart is a cached texture and the follower an overlay on it, so a move changes two strips: where the
        /// follower was and where it is, each <see cref="AltitudeChartRenderer.FollowerRect"/>, the rectangle the painter
        /// itself clips to. The whole window used to be repainted for it, thirty times a second while hovering. The
        /// weather band's tooltip is placed by the layout engine, so a move on or off the band states nothing and its
        /// frame is a full one.
        /// </summary>
        private bool NoteFollowerMove(float x, float y)
        {
            var chart = _chartRect;
            RectF32? now = null;
            var onBand = false;
            if (_state is { } state && chart.Contains(x, y))
            {
                // The chart's area as RenderChart hands it to the painter.
                var (areaX, areaY, areaW, areaH) = ((int)chart.X, (int)chart.Y, (int)chart.Width, (int)chart.Height);
                if (AltitudeChartRenderer.FollowerRect(state, (x, y), areaX, areaY, areaW, areaH, DpiScale) is { } drawn)
                {
                    now = new RectF32(drawn.UpperLeft.X, drawn.UpperLeft.Y, drawn.Width, drawn.Height);
                }
                onBand = AltitudeChartRenderer.IsOnWeatherBand(state, (x, y), areaX, areaY, areaW, areaH, DpiScale);
            }

            var was = _followerDrawn;
            var wasOnBand = _onWeatherBand;
            _followerDrawn = now;
            _onWeatherBand = onBand;
            if (onBand || wasOnBand)
            {
                _followerUnstated = true;
                return true;
            }
            if (was is null && now is null)
            {
                // Over the chart's margins, or off it with nothing left behind: the move changed nothing.
                return false;
            }

            // Leaving the plot is a change too: the follower has to go. It used to stay drawn until some other frame.
            _followerChanged = Union(_followerChanged, Union(was, now));
            return true;
        }

        private static RectF32? Union(RectF32? a, RectF32? b)
        {
            if (a is not { } ra)
            {
                return b;
            }
            if (b is not { } rb)
            {
                return a;
            }

            var x0 = MathF.Min(ra.X, rb.X);
            var y0 = MathF.Min(ra.Y, rb.Y);
            var x1 = MathF.Max(ra.X + ra.Width, rb.X + rb.Width);
            var y1 = MathF.Max(ra.Y + ra.Height, rb.Y + rb.Height);
            return new RectF32(x0, y0, x1 - x0, y1 - y0);
        }

        /// <inheritdoc/>
        public RectF32? TakePointerMoveChanged()
        {
            var changed = _followerUnstated ? null : _followerChanged;
            _followerChanged = null;
            _followerUnstated = false;
            return changed;
        }

        private bool ForwardTargetListInput(InputEvent evt)
        {
            var consumed = _targetScroll.HandleInput(evt);
            if (consumed && _state is not null) _state.NeedsRedraw = true;
            return consumed;
        }

        private bool HandleTargetListRelease(InputEvent evt)
        {
            var consumed = _targetScroll.HandleInput(evt);
            if (_targetScroll.TakeAtomTap() is { } atom && _state is { } state && atom < _lastFilteredTargets.Count)
            {
                state.SelectedTargetIndex = atom;
                state.NeedsRedraw = true;
            }
            else if (consumed && _state is not null)
            {
                _state.NeedsRedraw = true;
            }
            return consumed;
        }

        private bool HandlePlannerKey(InputKey key, InputModifier modifiers)
        {
            if (_state is not { } state)
            {
                return false;
            }

            // The large picture covers the tab, so Escape retires it before anything else sees the key.
            if (key == InputKey.Escape && state.PictureExpanded)
            {
                CollapsePicture();
                return true;
            }

            // Slider keyboard takes priority (Left/Right/Enter/Escape/Tab when a slider is selected)
            if (PlannerActions.HandleSliderKeyboard(state, key, modifiers))
            {
                return true;
            }

            var filtered = _lastFilteredTargets;

            switch (key)
            {
                case InputKey.Up:
                    if (state.SelectedTargetIndex > 0)
                    {
                        state.SelectedTargetIndex--;
                        EnsureVisible(state.SelectedTargetIndex);
                        state.NeedsRedraw = true;
                    }
                    return true;

                case InputKey.Down:
                    if (state.SelectedTargetIndex < filtered.Count - 1)
                    {
                        state.SelectedTargetIndex++;
                        EnsureVisible(state.SelectedTargetIndex);
                        state.NeedsRedraw = true;
                    }
                    return true;

                case InputKey.Enter when state.SelectedTargetIndex >= 0 && state.SelectedTargetIndex < filtered.Count:
                    PlannerActions.ToggleProposal(state, filtered[state.SelectedTargetIndex].Target, followPinnedSelection: true);
                    // On a pin the selection followed the target into the pinned section at the top;
                    // scroll it into view (a no-op when it's already visible).
                    EnsureVisible(state.SelectedTargetIndex);
                    return true;

                case InputKey.P when state.SelectedTargetIndex >= 0 && state.SelectedTargetIndex < filtered.Count:
                    var propIdx = PlannerActions.FindProposalIndex(state.Proposals, filtered[state.SelectedTargetIndex].Target);
                    if (propIdx >= 0)
                    {
                        PlannerActions.CyclePriority(state, propIdx);
                    }
                    return true;

                case InputKey.F:
                    PlannerActions.CycleRatingFilter(state);
                    state.SelectedTargetIndex = 0;
                    ScrollOffset = 0;
                    return true;

                case InputKey.M:
                    // Cycle min altitude and trigger recompute via the existing loop
                    state.MinHeightAboveHorizon = state.MinHeightAboveHorizon switch
                    {
                        15 => 20, 20 => 25, 25 => 30, 30 => 35, _ => 15
                    };
                    state.NeedsRecompute = true;
                    state.NeedsRedraw = true;
                    return true;

                case InputKey.T:
                    PlannerActions.ResetPlanningDate(state);
                    return true;

                case InputKey.Left when _timeProvider is not null:
                    PlannerActions.ShiftPlanningDate(state, _timeProvider, -1);
                    return true;

                case InputKey.Right when _timeProvider is not null:
                    PlannerActions.ShiftPlanningDate(state, _timeProvider, 1);
                    return true;

                // PageUp/PageDown mirror Right/Left (date +1 / -1), matching the sky-map tab's
                // convention so the two tabs step the night identically. No scrub fold here; 
                // the planner has no visual scrub of its own.
                case InputKey.PageUp when _timeProvider is not null:
                    PlannerActions.ShiftPlanningDate(state, _timeProvider, 1);
                    return true;

                case InputKey.PageDown when _timeProvider is not null:
                    PlannerActions.ShiftPlanningDate(state, _timeProvider, -1);
                    return true;

                default:
                    return false;
            }
        }

        // Drawing helpers inherited from VkTabBase: FillRect, DrawText, RenderButton, RegisterClickable, etc.
    }
}

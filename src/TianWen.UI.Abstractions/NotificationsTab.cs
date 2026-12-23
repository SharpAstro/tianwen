using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Sequencing;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// Renderer-agnostic Notifications tab. Shows the feed of the view on show (<see cref="NotificationFeed"/>): this
    /// computer's <see cref="GuiAppState.Notifications"/>, or a rig's node's notes while the rig is on screen, as a
    /// newest-first scrollable list, with colour-coded severity and a timestamp.
    /// No per-tab state: scroll position lives on the tab instance (session-scoped).
    /// </summary>
    public class NotificationsTab<TSurface>(Renderer<TSurface> renderer) : PixelWidgetBase<TSurface>(renderer)
    {
        private static RGBAColor32 ContentBg  => GuiTheme.Palette.ContentBg;
        private static RGBAColor32 HeaderBg   => GuiTheme.Palette.HeaderBg;
        private static RGBAColor32 HeaderText => GuiTheme.Palette.HeaderText;
        private static RGBAColor32 BodyText   => GuiTheme.Palette.BodyText;
        private static RGBAColor32 DimText    => GuiTheme.Palette.DimText;

        private const float BaseFontSize = 13f;
        private const float BasePadding  = 10f;

        // One adapter per tab: it keeps DIR.Lib's feed and the list's state in step with the view on show.
        private readonly NotificationsProjection _projection = new();

        public void Render(GuiAppState appState, ViewContext view, RectF32 contentRect)
        {
            // Drops last frame's clickable regions, as every other tab's Render does.
            BeginFrame();
            RenderLayout(Layout.Builder.Spacer().Bg(ContentBg), contentRect);

            _projection.Sync(view, appState);
            var feed = NotificationFeed.Of(view, appState);

            // The strip holds only what is tianwen's: the desktop alert choice and, on a rig's view, the rig's name. Its height is
            // the engine's measurement of it at this width; with nothing to hold there is no strip.
            var (segmentWidth, choiceFont) = AlertChoiceFit(contentRect.Width / DpiScale);
            var strip = BuildStrip(feed, appState, level => PostSignal(new SetDesktopAlertLevelSignal(level)), segmentWidth, choiceFont);
            var stripH = 0f;
            if (strip is not null)
            {
                stripH = Layout.Engine.Measure(strip, new Layout.Size<float>(contentRect.Width, contentRect.Height), MeasureContext()).Height;
                RenderLayout(strip, new RectF32(contentRect.X, contentRect.Y, contentRect.Width, stripH));
            }

            // The list is DIR.Lib's frame (heading, Clear, scrolled rows); colours are read per frame so a theme switch repaints, its scroll bar's too.
            GuiTheme.Themed(_projection.State.ListScroll);
            var list = DIR.Lib.Notifications.NotificationsLayout.BuildList(
                _projection.Feed, _projection.State, NotificationsProjection.Colors, NotificationsProjection.Style);
            RenderLayout(list, new RectF32(contentRect.X, contentRect.Y + stripH, contentRect.Width, contentRect.Height - stripH));
        }

        // One header row's height, design units. The controls on it fill what its vertical padding leaves, so they share one
        // height and one middle; a header that wraps (narrow) is two of these.
        private static float HeaderRowHeight => MathF.Max(GuiTheme.Metrics.HeaderHeight, GuiTheme.Metrics.ButtonHeight + 6f);

        // Room a segment of the alert choice keeps around its word, design units.
        private const float AlertSegmentSlack = 8f;

        // The chosen segment's edge lies inside the segment, over that room: where there is one (the night), its two sides are added, so that it stands clear of the word.
        private static float AlertEdgeRoom => GuiTheme.Chosen is { Edge: not null, EdgeWidth: var width } ? 2f * width : 0f;

        // The alert choice's font, design units: smaller than the heading so it reads as a control.
        private const float AlertChoiceFontSize = BaseFontSize * 0.85f;

        /// <summary>
        /// The width, in design units, of one segment of the alert choice: the widest of its options' words as the engine
        /// measures them at design scale, plus slack. A segmented control has no intrinsic width of its own, so it is measured
        /// here and never written as a number; an edited label or another face changes it. The pinned DIR.Lib's ButtonGroup
        /// cannot size its segments to the widest word itself (only <c>Text</c> takes a width sample), so the equal width is
        /// stated through <c>ButtonGroupStyle.SegmentWidth</c>, as <c>SkyMapTab.BuildModeSwitch</c> does; this goes when
        /// DIR.Lib's group can.
        /// </summary>
        private (float SegmentWidth, float FontSize) AlertChoiceFit(float surfaceWidthDesign)
        {
            var ctx = MeasureContext(scale: DesignScale.One);
            var widest = 0f;
            foreach (var option in AlertOptions)
            {
                widest = MathF.Max(widest, Layout.Engine.Measure(Layout.Builder.Text(option.Label ?? "", AlertChoiceFontSize),
                    new Layout.Size<float>(float.MaxValue, float.MaxValue), ctx).Width);
            }
            return FitSegments(widest, surfaceWidthDesign);
        }

        /// <summary>
        /// The pure arithmetic of <see cref="AlertChoiceFit"/>, given the widest option word's measured width. The choice has a
        /// row of its own where the surface is narrow, so it must fit the surface whatever the face's width: three equal
        /// segments, the two gaps, the ring, the row's padding either side and the row's own gap (between its spacer and the
        /// choice). Where the words want more than the surface leaves, the segments take what it leaves and the words shrink
        /// with them (never cut, never past the edge).
        /// </summary>
        internal static (float SegmentWidth, float FontSize) FitSegments(float widestWord, float surfaceWidthDesign)
        {
            var wanted = widestWord + AlertSegmentSlack + AlertEdgeRoom;
            var overhead = 2f * BasePadding + HeaderRowGap + 2f * GuiTheme.Metrics.ControlEdgeWidth + 2f * AlertSegmentGap;
            var room = MathF.Max(0f, (surfaceWidthDesign - overhead) / 3f);
            if (wanted <= room || wanted <= 0f)
            {
                return (wanted, AlertChoiceFontSize);
            }
            var shrink = MathF.Max(room / wanted, 0.5f);
            return (wanted * shrink, AlertChoiceFontSize * shrink);
        }

        // The gap between a header row's pieces, design units.
        private const float HeaderRowGap = 8f;

        // The gap between the choice's segments, design units.
        private const float AlertSegmentGap = 1f;

        /// <summary>The words of the three alert levels, as the choice shows them.</summary>
        internal static string LevelLabel(DesktopAlertLevel level) => level switch
        {
            DesktopAlertLevel.Off => "Off",
            DesktopAlertLevel.ErrorsAndSafety => "Errors and safety",
            _ => "All warnings"
        };

        // The alert choice's segments, built once: the choice shows these and AlertChoiceFit measures these, so the words
        // measured are the words drawn.
        private static readonly Layout.ButtonGroupOption<DesktopAlertLevel>[] AlertOptions =
        [
            new(DesktopAlertLevel.Off, LevelLabel(DesktopAlertLevel.Off)) { Hit = new HitResult.ButtonHit("DesktopAlertOff") },
            new(DesktopAlertLevel.ErrorsAndSafety, LevelLabel(DesktopAlertLevel.ErrorsAndSafety)) { Hit = new HitResult.ButtonHit("DesktopAlertErrors") },
            new(DesktopAlertLevel.AllWarnings, LevelLabel(DesktopAlertLevel.AllWarnings)) { Hit = new HitResult.ButtonHit("DesktopAlertAll") },
        ];

        /// <summary>
        /// What the alert choice says on hover: what the levels mean, and why Windows refused the last alert when it did. It names
        /// every kind <see cref="DesktopAlerts.IsSafetyKind"/> holds; a test fails when that list gains one these words do not name.
        /// </summary>
        internal static string AlertTooltip(DesktopAlerts alerts)
            => "Desktop alerts on this computer. Errors and safety: every error, a mount limit, and a run that was aborted, "
               + "stopped because no one was watching it, or ended on a fault. All warnings: every warning too."
               + (alerts.LastRefusal is { } why ? $" Windows did not show the last alert: {why}. Check that notifications are on for this app." : "");

        /// <summary>
        /// The ring round the header's controls (the alert choice and Clear), so each one's extent reads against the header. A
        /// control's edge stands 3:1 off what it is drawn on (ui-changes.md) in every palette: <c>DimText</c> does on the header
        /// (5.3:1 day, 5.1:1 dark, 3.4:1 night, with no blue at night). DIR.Lib's <c>ControlEdge</c> default is tuned to the panel
        /// and is 2.7:1 on the day header and spends blue at night; the separators are under 2:1.
        /// </summary>
        internal static RGBAColor32 HeaderControlEdge => DimText;

        /// <summary>
        /// The fill of the header's controls at rest (Clear, and the alert choice's unchosen segments): a step off the header,
        /// with the body text on it. Clear's was a literal slate, which carried its word at about 1.6:1 in the day palette and
        /// spent blue at night.
        /// </summary>
        internal static RGBAColor32 HeaderControlFill => GuiTheme.Mix(HeaderBg, BodyText, 0.14f);

        /// <summary>
        /// How the alert choice shows its levels: by day the chosen segment is the accent, its word in the ink that measures best on it
        /// (the design language's segmented control), and the others <see cref="HeaderControlFill"/> with the body text. At night it
        /// is what everything chosen is (<see cref="GuiTheme.Chosen"/>), not a patch of the full accent.
        /// </summary>
        /// <param name="segmentWidth">Design units each segment takes (see <c>AlertChoiceFit</c>).</param>
        internal static Layout.ButtonGroupStyle AlertChoiceStyle(float segmentWidth)
        {
            var accent = GuiTheme.Palette.Accent;
            var rest = HeaderControlFill;
            return GuiTheme.ChosenOr(new ControlLook(accent, accent, GuiTheme.InkOn(accent))).InGroup(rest, BodyText, GuiTheme.Hover(rest)) with
            {
                Gap = AlertSegmentGap,
                InsetFraction = 0.7f,
                SegmentWidth = segmentWidth,
            };
        }

        /// <summary>
        /// The strip above the list as one declared tree: [rig name | spacer | alert choice], or, where that does not fit, the same
        /// pieces on two rows (<c>OrWhenNarrow</c>, by the engine's own measurement). The choice is this computer's setting, so it
        /// shows on a rig's view too; it is left out where the host has no alerts. Null where the strip would hold nothing.
        /// </summary>
        /// <param name="segmentWidth">Design units each segment of the choice takes (see <c>AlertChoiceFit</c>).</param>
        internal static Layout.Node? BuildStrip(NotificationFeed feed, GuiAppState appState, Action<DesktopAlertLevel> onLevel, float segmentWidth, float choiceFontSize = AlertChoiceFontSize)
        {
            Layout.Node? choice = null;
            if (appState.DesktopAlerts is { IsAvailable: true } alerts)
            {
                var style = AlertChoiceStyle(segmentWidth);
                choice = Layout.Builder.ButtonGroup<DesktopAlertLevel>(AlertOptions, alerts.Level, onLevel, style, choiceFontSize)
                    .Border(HeaderControlEdge, GuiTheme.Metrics.ControlEdgeWidth, GuiTheme.Metrics.ControlRadius)
                    .WithTooltip(AlertTooltip(alerts)).HStar();
            }

            var rig = feed.RigName;
            if (choice is null && rig is null)
            {
                return null;
            }

            static Layout.Node Row(List<Layout.Node> nodes)
                => Layout.Builder.HStack([.. nodes]).WithGap(HeaderRowGap).Pad(BasePadding, 3f).CrossCenter().WStar().HFixed(HeaderRowHeight).Bg(HeaderBg);

            Layout.Node Name()
                => Layout.Builder.Text($"Notes from {rig}", BaseFontSize * 1.05f, HeaderText, TextAlign.Near, TextAlign.Center, TextTrim.End)
                    .WithTooltip($"Notes from {rig}").WStar().HStar();

            if (choice is null)
            {
                return Row([Name()]);
            }
            if (rig is null)
            {
                return Row([Layout.Builder.Spacer().WStar(), choice]);
            }

            var full = Row([Name(), choice]);
            var twoRows = Layout.Builder.VStack(Row([Name()]), Row([Layout.Builder.Spacer().WStar(), choice])).WStar();
            return full.OrWhenNarrow(twoRows);
        }
    }
}

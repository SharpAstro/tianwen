using System;
using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// What a panel about a selected celestial object SAYS, and which of its buttons exist -- shared by
    /// the sky atlas and the FITS viewer.
    /// </summary>
    /// <remarks>
    /// <para><b>The content is shared; the placement is not.</b> Every string, row, button and size
    /// lives here, because that is the half that would drift: the atlas panel grew six rows, a comet
    /// sparkline and three actions over months, and a second copy in the viewer would have started as
    /// one line and diverged from the first edit. Where the panel SITS is the host's own business --
    /// the atlas floats it bottom-left of its content rect over a whole-sky projection, the viewer
    /// puts it over a photograph -- so each host does its own <c>RenderLayout</c> with its own rects,
    /// and nothing here knows about either geometry.</para>
    /// <para><b>An action is a callback, not a flag.</b> A null callback means the button is not
    /// offered, so a host cannot switch a button on and leave it wired to nothing, and this class
    /// needs no knowledge of signals, planners or mounts to describe a Goto. The atlas passes four
    /// (Goto, View in Planner, Pin, Solve &amp; Sync); the viewer passes Close and the sky-atlas link and
    /// gets a panel with no mount actions on it at all.</para>
    /// <para><b>Where an action LEAVES the app it is a link, not a button.</b> The object's Wikipedia
    /// article and the web sky atlas open a browser, so they read as links: underlined words in the
    /// palette's link colour, on a row of their own above the buttons, with the hand pointer. Each is a
    /// <see cref="HitResult.LinkHit"/>, so the web host draws a real anchor and a desktop host opens the
    /// page through its router's <c>OpenUrl</c>. A link is a URL for the reason an action is a callback:
    /// null is a link that is not offered.</para>
    /// <para><b>The rows a host cannot answer are omitted, not blanked.</b> Alt/Az and rise/transit/set
    /// need a SITE, and a photograph does not always carry one -- so they are options rather than
    /// always-present rows showing dashes. See <see cref="PanelDisplayOptions"/>.</para>
    /// </remarks>
    public static class ObjectInfoPanel
    {
        /// <summary>
        /// The panel's design width, before DPI. Widened 300 -> 320 -> 348 while it lived in the
        /// atlas, to fit three action buttons (Goto / View in Planner / Pin) without the longest
        /// label clipping.
        /// </summary>
        public const float DesignWidth = 348f;

        /// <summary>Design font size for the body rows; the title and subtitle scale off it.</summary>
        public const float DesignFontSize = 12f;

        /// <summary>One text row's design height.</summary>
        public const float DesignRowHeight = DesignFontSize * 1.35f;

        /// <summary>The title row is slightly taller than the five below it.</summary>
        public const float DesignTitleRowHeight = DesignRowHeight * 1.15f;

        /// <summary>Design height of the comet magnitude sparkline, when one is drawn.</summary>
        public const float DesignSparklineHeight = 30f;

        /// <summary>Design height of an action button.</summary>
        public static float DesignButtonHeight => MathF.Max(28f, GuiTheme.Metrics.ButtonHeight);

        /// <summary>Design size of the square close affordance at the top right.</summary>
        public const float DesignCloseSize = 20f;

        /// <summary>Design inset of the text column from the panel's left edge.</summary>
        public const float DesignTextInsetLeft = 10f;

        /// <summary>
        /// Design inset of the text column from the panel's right edge: the close affordance and a gap the size of the
        /// left inset, so the rows, and the night curve and links that share their column, never run under the close.
        /// </summary>
        public const float DesignTextInsetRight = DesignCloseSize + DesignTextInsetLeft;

        /// <summary>
        /// The text column of a panel at <paramref name="panelX"/>, <paramref name="panelWidth"/> wide (device pixels): the rows,
        /// the sparkline, the night curve and the links all sit in it. Both hosts place the column through this, so neither
        /// re-derives the insets; the atlas's copy once kept them in raw pixels and its rows ran under the close above 100% (#1447).
        /// </summary>
        public static (float X, float Width) TextColumn(float panelX, float panelWidth, float dpiScale)
            => (panelX + (DesignTextInsetLeft * dpiScale), panelWidth - ((DesignTextInsetLeft + DesignTextInsetRight) * dpiScale));

        /// <summary>
        /// Which optional pieces this host can answer for. Everything here defaults to the CHEAPEST
        /// answer, so a host that states nothing gets the four rows that need no site and no actions.
        /// </summary>
        /// <param name="ShowAltAz">
        /// The object's altitude and azimuth. Needs a site; omitted entirely rather than shown as
        /// dashes, because a row of dashes reads as "the sky is broken" rather than "this frame does
        /// not say where it was taken".
        /// </param>
        /// <param name="ShowRiseSet">Rise / transit / set, likewise site-dependent.</param>
        /// <param name="TimeZone">
        /// The offset those times are stated in. The atlas uses the planner's site zone; the viewer
        /// uses the frame's own capture offset, so the panel's clock agrees with the timestamp in the
        /// metadata beside it.
        /// </param>
        /// <param name="Footnote">
        /// One dim line under the rows, or null. What the viewer says here is which INSTANT the
        /// site-dependent rows answer for -- they describe the night the photograph was taken, not
        /// tonight, and nothing else on the panel would give that away.
        /// </param>
        /// <param name="Sparkline">Leave room under the rows for a host-drawn magnitude curve.</param>
        /// <param name="Picture">
        /// The object's picture, when its verified article has one (<see cref="ICelestialObjectDB.TryGetArticle"/>),
        /// shown under the rows with its credit. Sized from the aspect ratio the table records, so the panel is
        /// its final height before a single byte of the picture has arrived and does not jump when it does.
        /// </param>
        /// <param name="Disc">
        /// Leave a slot for the selected solar-system body's disc (A4 of docs/plans/atlas-planet-detail.md), which the host
        /// draws into (<see cref="DiscFillKey"/>): the Sun, the Moon or a planet as it is now, phased, turned and, for Saturn,
        /// ringed. The map's narrowest field shows few planets as more than a dot, so the panel is where the disc is seen.
        /// </param>
        /// <param name="DiscCredit">
        /// The disc's texture credit (<see cref="PlanetTextures.TryGet"/>, <c>PlanetTextureAtlas.Credit</c>), drawn under the disc; null
        /// until the texture has landed, when the row stays empty.
        /// </param>
        /// <param name="NightCurve">
        /// The night's altitude curve with the planner's usable part shaded (#2059), and the line under it. Null when the host
        /// has no site or no night, the rule rise/set already follows, so the FITS viewer passes nothing and is unchanged.
        /// The host draws into <see cref="NightCurveFillKey"/>.
        /// </param>
        /// <param name="NightCurvePending">
        /// True while the host's curve is still being computed off the render thread: the section's height is reserved, its slot
        /// empty, so the panel does not grow under the pointer when the curve lands.
        /// </param>
        /// <param name="NightCurveUnavailable">
        /// True when the host would show a curve but could not score one for this object (an unplaceable body): the section keeps
        /// its height and says so, so the panel does not shrink and jump when the answer lands.
        /// </param>
        public readonly record struct PanelDisplayOptions(
            bool ShowAltAz = false,
            bool ShowRiseSet = false,
            TimeSpan TimeZone = default,
            string? Footnote = null,
            bool Sparkline = false,
            ObjectArticleImage? Picture = null,
            string? Disk = null,
            bool Disc = false,
            string? DiscCredit = null,
            AtlasNightCurve? NightCurve = null,
            bool NightCurvePending = false,
            bool NightCurveUnavailable = false);

        /// <summary>What the night curve's line reads when no curve could be scored for the object.</summary>
        public const string NightCurveUnavailableLine = "No night curve for this object";

        /// <summary>Whether the panel has a night curve section: a curve to draw, one on its way, or a note that there is none.</summary>
        public static bool HasNightCurveSection(in PanelDisplayOptions options)
            => options.NightCurve is not null || options.NightCurvePending || options.NightCurveUnavailable;

        /// <summary>The key of the night curve slot's <see cref="Layout.Content.Fill"/>, which the host draws the curve into.</summary>
        public const string NightCurveFillKey = "ObjectInfoNightCurve";

        /// <summary>The night curve's design height.</summary>
        public const float DesignNightCurveHeight = 44f;

        /// <summary>The night curve section's margin above and below, and either side of its slot.</summary>
        public const float DesignNightCurveMargin = 4f;

        /// <summary>
        /// The night curve section's whole design height: the curve and the line under it (<see cref="NightLine"/>), with their margins.
        /// The line is part of the SECTION, not a text row, so <see cref="RowCount"/> is unchanged by it.
        /// </summary>
        public const float DesignNightCurveSectionHeight = DesignNightCurveMargin + DesignNightCurveHeight + DesignRowHeight + DesignNightCurveMargin;

        /// <summary>What the article link reads.</summary>
        public const string ArticleLinkLabel = "Wikipedia";

        /// <summary>What the sky-atlas link reads.</summary>
        public const string AtlasLinkLabel = "Sky atlas";

        /// <summary>The link row's design height: a text row and the underline under it.</summary>
        public const float DesignLinkRowHeight = DesignRowHeight + 2f;

        /// <summary>The key of the picture slot's <see cref="Layout.Content.Fill"/>, which the host draws into.</summary>
        public const string PictureFillKey = "ObjectInfoPicture";

        /// <summary>The key of the disc slot's <see cref="Layout.Content.Fill"/>, which the host draws the body's sprite into.</summary>
        public const string DiscFillKey = "ObjectInfoDisc";

        /// <summary>
        /// The disc slot's design height. The host fits the body's whole sprite in it, Saturn's rings included
        /// (<see cref="PlanetDiscSprite.ExtentRadii"/>), so every body is drawn as large as the slot allows.
        /// </summary>
        public const float DesignDiscHeight = 132f;

        /// <summary>The disc section's margin above and below its slot: the one number the section's spacers and its height read.</summary>
        public const float DesignDiscMargin = 4f;

        /// <summary>
        /// The disc section's whole design height: the slot, its margins and the credit row under it, reserved whether or not the
        /// credit has arrived, so the panel does not move when the texture lands.
        /// </summary>
        public const float DesignDiscSectionHeight = DesignDiscMargin + DesignDiscHeight + DesignRowHeight + DesignDiscMargin;

        /// <summary>The key of the large view's slot, drawn by the same host hook at a bigger size.</summary>
        public const string LargePictureFillKey = "ObjectInfoPictureLarge";

        /// <summary>The share of the host's content rect the large view may cover.</summary>
        private const float LargePictureShare = 0.8f;

        /// <summary>The picture's design width: the panel's, less an 8-unit margin either side.</summary>
        public const float DesignPictureWidth = DesignWidth - 16f;

        /// <summary>The shortest and tallest the picture is drawn, whatever its aspect ratio.</summary>
        public const float DesignPictureMinHeight = 60f;

        /// <inheritdoc cref="DesignPictureMinHeight"/>
        public const float DesignPictureMaxHeight = 220f;

        /// <summary>
        /// The picture's design height at <see cref="DesignPictureWidth"/>, from the table's recorded size and
        /// clamped, so a panorama does not become a sliver and a tall frame does not push the buttons off.
        /// </summary>
        public static float DesignPictureHeight(in ObjectArticleImage image)
            => image.Width > 0 && image.Height > 0
                ? Math.Clamp(DesignPictureWidth * image.Height / image.Width, DesignPictureMinHeight, DesignPictureMaxHeight)
                : DesignPictureMinHeight;

        /// <summary>
        /// The picture a selected object's panel shows: its verified article's lead image, or null for an object
        /// with no article, an article with no picture the bake kept, or no catalogue to ask.
        /// </summary>
        public static ObjectArticleImage? PictureFor(CatalogIndex? index, ICelestialObjectDB? db)
            => index is { } catalogIndex && db is not null
               && db.TryGetArticle(catalogIndex, out var article) && article.Image is { } image
                ? image
                : null;

        /// <summary>
        /// The article a selected object's Wikipedia link opens: its verified article's URL, or null for an
        /// object with no article or no catalogue to ask, which gets no link rather than a guessed one.
        /// </summary>
        public static string? ArticleUrlFor(CatalogIndex? index, ICelestialObjectDB? db)
            => index is { } catalogIndex && db is not null && db.TryGetArticle(catalogIndex, out var article)
                ? article.Url
                : null;

        /// <summary>The picture section's whole design height: margins, the picture and its credit row.</summary>
        public static float DesignPictureSectionHeight(in ObjectArticleImage image)
            => (2f * PictureSectionMargin) + DesignPictureHeight(in image) + DesignRowHeight;

        /// <summary>The picture section's margin above and below, and either side of its slot: the one number its spacers and its sizes read.</summary>
        private const float PictureSectionMargin = 4f;

        private const float PictureSectionSideMargin = 8f;

        /// <summary>
        /// What the panel's buttons DO. A null callback is a button that is not offered.
        /// </summary>
        /// <param name="Close">Dismiss the panel.</param>
        /// <param name="Goto">Slew a mount to the object.</param>
        /// <param name="GotoAsk">
        /// Set where the object is the Sun: Goto then opens a hazard question in its own place ("Unfiltered Sun?",
        /// <see cref="Layout.Consequence.Hazard"/>) and <paramref name="Goto"/> runs only from the confirming button.
        /// Null for every other object, whose Goto runs at once.
        /// </param>
        /// <param name="GotoEnabled">
        /// False draws Goto disabled rather than hiding it -- an object that never rises from the
        /// current site still has the affordance, greyed, which is what says why.
        /// </param>
        /// <param name="ViewInPlanner">Open the planner on this target.</param>
        /// <param name="TogglePin">Pin or unpin the object.</param>
        /// <param name="IsPinned">Which way <paramref name="TogglePin"/> currently reads.</param>
        /// <param name="SolveSync">
        /// Solve the current frame and sync the mount. The mount entry's one meaningful action, and it
        /// REPLACES the other three: a goto to where the mount already reports being is a no-op and
        /// pinning it makes no sense.
        /// </param>
        /// <param name="SolveState">
        /// The Solve &amp; Sync busy button's state (DSN-1 v4, busy): busy shows the spinner and Solving…, takes no press, and
        /// Done or Failed hold their result beside it. Null draws the button at rest.
        /// </param>
        /// <param name="GotoState">
        /// The Goto button's state: busy while the slew is in flight (Slewing…), then Done with Arrived or Failed with its reason.
        /// Null draws Goto at rest.
        /// </param>
        /// <param name="GotoEstimate">The slew's estimate in words ("about 12 seconds"), to the left of the busy Goto; null where
        /// none is known.</param>
        /// <param name="ArticleUrl">
        /// The object's verified Wikipedia article (<see cref="ArticleUrlFor"/>), offered as a link. Null for an
        /// object the bake did not verify: no link rather than a guessed one.
        /// </param>
        /// <param name="AtlasUrl">This object in the web sky atlas (<see cref="SkyAtlasLink"/>), offered as a link.</param>
        /// <param name="AtlasOpened">
        /// What the host does beside the browser opening <paramref name="AtlasUrl"/>: the viewer says so on its
        /// status line. Opening the page is the link's own job, never this callback's, so it cannot open twice.
        /// </param>
        public readonly record struct PanelActions(
            Action? Close = null,
            Action? Goto = null,
            bool GotoEnabled = true,
            Layout.BusyState? GotoState = null,
            string? GotoEstimate = null,
            Action? ViewInPlanner = null,
            Action? TogglePin = null,
            bool IsPinned = false,
            Action? SolveSync = null,
            Layout.BusyState? SolveState = null,
            string? ArticleUrl = null,
            string? AtlasUrl = null,
            Action? AtlasOpened = null,
            Action? Orrery = null,
            Action? Centre = null,
            Layout.ConfirmState? GotoAsk = null)
        {
            /// <summary>Whether any button at all is offered, i.e. whether the row needs its height.</summary>
            public bool HasButtons
                => Goto is not null || ViewInPlanner is not null || TogglePin is not null
                   || SolveSync is not null || Orrery is not null || Centre is not null;

            /// <summary>Whether any link is offered, i.e. whether the link row needs its height.</summary>
            public bool HasLinks => ArticleUrl is { Length: > 0 } || AtlasUrl is { Length: > 0 };
        }

        /// <summary>
        /// The colours the panel draws in. Passed rather than read from the theme so the atlas keeps
        /// the chrome it has always had while the viewer uses theme-derived colours -- the atlas's are
        /// hand-picked literals from before there was a palette, and quietly re-tinting a shipped panel
        /// is not part of sharing its layout.
        /// </summary>
        /// <param name="Link">
        /// The links' words and underline. Both hosts pass the theme's accent, which is what makes a link read
        /// as one and follows the palette into Night, where a fixed blue would be the brightest thing on screen.
        /// </param>
        /// <param name="ButtonEdge">
        /// The edge round View in Planner and Pin, for a <paramref name="ViewBg"/> and a <paramref name="PinBg"/> too near the panel's own fill to be seen on
        /// it: the atlas's at night.
        /// </param>
        public readonly record struct PanelPalette(
            RGBAColor32 Background,
            RGBAColor32 Border,
            RGBAColor32 Text,
            RGBAColor32 DimText,
            RGBAColor32 ButtonText,
            RGBAColor32 DisabledBg,
            RGBAColor32 ViewBg,
            RGBAColor32 PinBg,
            RGBAColor32 UnpinBg,
            RGBAColor32 Link,
            RGBAColor32? ButtonEdge = null);

        /// <summary>
        /// How many text rows this panel shows: name, subtitle, RA/Dec and brightness always, then
        /// Alt/Az, rise/set and the footnote when the host can answer for them.
        /// </summary>
        public static int RowCount(in PanelDisplayOptions options)
            => 4
               + (options.Disk is { Length: > 0 } ? 1 : 0)
               + (options.ShowAltAz ? 1 : 0)
               + (options.ShowRiseSet ? 1 : 0)
               + (options.Footnote is { Length: > 0 } ? 1 : 0);

        /// <summary>The design height of the text block alone.</summary>
        public static float DesignTextBlockHeight(in PanelDisplayOptions options)
            => DesignTitleRowHeight + (DesignRowHeight * (RowCount(in options) - 1));

        /// <summary>
        /// The whole panel's design height: the rows, the sparkline when there is one, the button row
        /// when any button is offered, and the padding that keeps them apart.
        /// </summary>
        public static float DesignHeight(in PanelDisplayOptions options, in PanelActions actions)
        {
            var height = DesignTextBlockHeight(in options) + 8f;
            if (options.Sparkline)
            {
                height += DesignSparklineHeight + 4f;
            }
            if (HasNightCurveSection(in options))
            {
                height += DesignNightCurveSectionHeight;
            }
            height += DesignMediaHeight(in options);
            if (actions.HasLinks)
            {
                height += DesignLinkRowHeight + (actions.HasButtons ? 4f : 8f);
            }
            if (actions.HasButtons)
            {
                height += DesignButtonHeight + 16f;
            }
            return height;
        }

        /// <summary>
        /// The link row's top edge, in design units below the panel's top: just above the button row when there
        /// is one, else above the bottom margin. Both hosts place the row with this, so it cannot sit on the
        /// buttons in one host and float in the other.
        /// </summary>
        public static float DesignLinkRowTop(in PanelDisplayOptions options, in PanelActions actions)
            => DesignHeight(in options, in actions)
               - (actions.HasButtons ? DesignButtonHeight + 16f + 4f : 8f)
               - DesignLinkRowHeight;

        /// <summary>
        /// What separates the pieces of the grey line (the designations, constellation and type). A dot
        /// rather than the two spaces it was: with a second designation on the line, spacing alone no
        /// longer showed where one piece ended.
        /// </summary>
        public const string Separator = " · ";

        /// <summary>
        /// Designations, constellation and type, joined by <see cref="Separator"/> -- whichever of them the
        /// object actually has.
        /// </summary>
        /// <remarks>
        /// A planet carries no catalogue designation but DOES have a type and a current constellation,
        /// so an empty designation must not suppress those, nor show the "(no designation)" placeholder
        /// while there is still real information to show. That placeholder is for the case where all
        /// three are empty and the row would otherwise be blank.
        /// </remarks>
        public static string SubtitleLine(in SkyMapInfoPanelData info)
        {
            var subtitle = info.Canonical ?? "";
            var constell = info.Constellation != default ? info.Constellation.ToIAUAbbreviation() : "";
            var objType = info.ObjType != ObjectType.Unknown ? info.ObjType.ToName() : "";

            if (constell.Length > 0)
            {
                subtitle = subtitle.Length > 0 ? subtitle + Separator + constell : constell;
            }
            if (objType.Length > 0)
            {
                subtitle = subtitle.Length > 0 ? subtitle + Separator + objType : objType;
            }

            return subtitle.Length == 0 ? "(no designation)" : subtitle;
        }

        /// <summary>
        /// The position, sexagesimal to a tenth of a second (the owner, 2026-11-25: a reader needs one digit, and the milliseconds of
        /// a live position such as the zenith's changed on every frame); dashes where it is not known, as the Earth's is not from the
        /// Earth (the orrery's panel, #1656).
        /// </summary>
        public static string CoordinateLine(in SkyMapInfoPanelData info)
            => double.IsNaN(info.RA) || double.IsNaN(info.Dec)
                ? "RA -   Dec -"
                : $"RA {CoordinateUtils.HoursToHMS(info.RA, precision: SexagesimalPrecision.TenthSecond, modulo24: true)}   " +
                  $"Dec {CoordinateUtils.DegreesToDMS(info.Dec, precision: SexagesimalPrecision.TenthSecond)}";

        /// <summary>
        /// Magnitude, surface brightness, B-V and angular size -- each omitted when the catalogue does
        /// not know it, rather than printed as a dash.
        /// </summary>
        /// <remarks>
        /// Surface brightness carries no unit here: the panel is narrow and mag/arcsec squared is the
        /// astronomer default (the planner's details panel spells it out). Magnitude is the one field
        /// that shows a dash when unknown, because a brightness panel with no brightness row at all
        /// reads as a rendering fault.
        /// </remarks>
        public static string BrightnessLine(in SkyMapInfoPanelData info)
        {
            var magPart = float.IsNaN(info.VMag) ? "mag -" : $"mag {info.VMag:F2}";
            // One decimal: the catalogue keeps surface brightness as a Half, whose step between 16 and 32 is
            // 1/64, so a second decimal is noise (OpenNGC's 23.60 read back as 23.59, 35 percent of its values
            // printed wrong that way). A tenth of a magnitude per square arcsecond is all a planner needs.
            var sbPart = float.IsNaN(info.SurfaceBrightness) ? "" : $"   SB {info.SurfaceBrightness:F1}";
            var bvPart = float.IsNaN(info.BMinusV) ? "" : $"   B-V {info.BMinusV:F2}";
            var sizePart = info.AngularSizeDeg is { } s ? $"   size {s * 60:F1}'" : "";

            return $"{magPart}{sbPart}{bvPart}{sizePart}";
        }

        /// <summary>
        /// A solar-system body's disk at the viewing instant: its apparent equatorial diameter (arcseconds, or
        /// arcminutes for the Sun and the Moon), the lit fraction for a body we see phased (any whose lit fraction
        /// rounds below 100 %), and Saturn's ring opening B, signed, its south face seen when negative. Empty
        /// without an aspect.
        /// </summary>
        public static string DiskLine(in SkyMapInfoPanelData info)
        {
            if (info.Aspect is not { } aspect)
            {
                return info.Detail ?? "";
            }
            var diameter = aspect.AngularDiameterArcsec;
            var line = diameter >= 120 ? $"diam {diameter / 60:F1}'" : $"diam {diameter:F1}\"";
            var lit = aspect.IlluminatedFraction;
            if (lit < 0.995)
            {
                line += $"   lit {lit * 100:F0}%";
            }
            if (aspect.Planet == CatalogIndex.Saturn)
            {
                line += $"   rings {aspect.RingOpening:+0.0;-0.0}°";
            }
            return line;
        }

        /// <summary>Altitude and azimuth, or dashes when the site is known but the object's are not.</summary>
        public static string AltAzLine(in SkyMapInfoPanelData info)
            => double.IsNaN(info.AltDeg)
                ? "Alt -  Az -"
                : $"Alt {info.AltDeg:+0.0;-0.0}°   Az {info.AzDeg:F1}°";

        /// <summary>
        /// Rise, transit and set -- collapsing to one statement for an object that never sets or never
        /// rises, since three times are meaningless for either.
        /// </summary>
        public static string RiseSetLine(in SkyMapInfoPanelData info, TimeSpan timeZone)
            => info.NeverRises ? "Never rises (below horizon)"
                : info.Circumpolar ? $"Circumpolar   Transit {FormatHHMM(info.TransitTime, timeZone)}"
                : $"Rise {FormatHHMM(info.RiseTime, timeZone)}   Transit {FormatHHMM(info.TransitTime, timeZone)}   Set {FormatHHMM(info.SetTime, timeZone)}";

        /// <summary>
        /// The line under the night curve: the usable time (h:mm), the window in <paramref name="timeZone"/> and the rating as the
        /// planner shows it (stars against tonight's best), e.g. <c>Usable 4:15   21:30 to 01:45   3.5★</c>. A bare score is never
        /// shown, since it has no unit. Null for a body that gets no shade (the Moon); an object that never gets above the
        /// profile's minimum in the dark says so, with the minimum.
        /// </summary>
        public static string? NightLine(AtlasNightCurve curve, TimeSpan timeZone)
        {
            if (!curve.Shaded)
            {
                return null;
            }
            if (curve.WindowStart is not { } start || curve.WindowEnd is not { } end)
            {
                return $"Not above {curve.MinAltitude}° in the dark";
            }

            var minutes = (int)Math.Round(curve.UsableTime.TotalMinutes);
            var usable = $"{minutes / 60}:{minutes % 60:00}";
            return $"Usable {usable}   {FormatHHMM(start, timeZone)} to {FormatHHMM(end, timeZone)}   {Math.Min(curve.Rating, 5f):F1}★";
        }

        /// <summary>
        /// The night curve section: the slot the host draws the curve into (<see cref="NightCurveFillKey"/>) and <see cref="NightLine"/>
        /// under it, or null when the host offered no curve. The line is omitted for a body with no shade; its row stays so the
        /// panel does not move. The host lays it into the text rows' rect, which carries the panel's inset.
        /// </summary>
        public static Layout.Node? BuildNightCurveSection(in PanelDisplayOptions options, in PanelPalette palette)
        {
            if (!HasNightCurveSection(in options))
            {
                return null;
            }

            // No curve to draw: the note takes the slot's place and the line's row together, centred in the section's reserved
            // height, instead of sitting under an empty slot. It is declared at the section's own height, so nothing moves when
            // the answer lands and no sum of the margins and rows is repeated here.
            if (options.NightCurve is null && options.NightCurveUnavailable)
            {
                return Layout.Builder.Text(NightCurveUnavailableLine, DesignFontSize * 0.9f, palette.Text, TextAlign.Near, TextAlign.Center)
                    .WStar().RowH(DesignNightCurveSectionHeight);
            }

            return Layout.Builder.VStack(
                Layout.Builder.Spacer().RowH(DesignNightCurveMargin),
                Layout.Builder.Fill(key: NightCurveFillKey).WStar().RowH(DesignNightCurveHeight),
                Layout.Builder.Text(
                    options.NightCurve is { } curve ? NightLine(curve, options.TimeZone) ?? "" : "",
                    DesignFontSize * 0.9f, palette.Text, TextAlign.Near, TextAlign.Center)
                    .WStar().RowH(DesignRowHeight),
                Layout.Builder.Spacer().RowH(DesignNightCurveMargin));
        }

        /// <summary>
        /// The text rows, as one tree. What each row SAYS is one of the builders above, so the strings
        /// can be asserted without arranging a layout.
        /// </summary>
        public static Layout.Node BuildTextRows(
            in SkyMapInfoPanelData info, in PanelDisplayOptions options, in PanelPalette palette)
        {
            const float dFont = DesignFontSize;
            const float dRow = DesignRowHeight;

            var subtitle = SubtitleLine(in info);
            var raDec = CoordinateLine(in info);
            var magLine = BrightnessLine(in info);

            var rows = new Layout.Node[RowCount(in options)];
            var next = 0;
            rows[next++] = Layout.Builder
                .Text(info.Name, dFont * 1.1f, palette.Text, TextAlign.Near, TextAlign.Near)
                .RowH(DesignTitleRowHeight);
            rows[next++] = Layout.Builder.Text(subtitle, dFont * 0.9f, palette.DimText).RowH(dRow);
            rows[next++] = Layout.Builder.Text(raDec, dFont, palette.Text).RowH(dRow);
            rows[next++] = Layout.Builder.Text(magLine, dFont, palette.Text).RowH(dRow);

            if (options.Disk is { Length: > 0 } disk)
            {
                rows[next++] = Layout.Builder.Text(disk, dFont, palette.Text).RowH(dRow);
            }

            if (options.ShowAltAz)
            {
                rows[next++] = Layout.Builder.Text(AltAzLine(in info), dFont, palette.Text).RowH(dRow);
            }

            if (options.ShowRiseSet)
            {
                rows[next++] = Layout.Builder
                    .Text(RiseSetLine(in info, options.TimeZone), dFont, palette.Text).RowH(dRow);
            }

            if (options.Footnote is { Length: > 0 } footnote)
            {
                rows[next++] = Layout.Builder.Text(footnote, dFont * 0.85f, palette.DimText).RowH(dRow);
            }

            return Layout.Builder.VStack(rows);
        }

        /// <summary>
        /// The credit a picture is shown with: who made it and under what licence, which is what CC BY and
        /// CC BY-SA require wherever the picture appears. The artist where Commons names one, else its credit
        /// text; long values are cut, since the whole credit is one click away on the file page.
        /// </summary>
        public static string CreditLine(in ObjectArticleImage image)
        {
            const int MaxWho = 48;
            var who = image.Artist is { Length: > 0 } artist ? artist : image.Credit;
            if (who.Length > MaxWho)
            {
                who = who[..MaxWho].TrimEnd() + "...";
            }
            return who.Length > 0 ? $"{who}, {image.Licence}" : image.Licence;
        }

        /// <summary>
        /// The picture section: the slot the host draws the picture into (a keyed
        /// <see cref="Layout.Content.Fill"/>, backed dark so it reads as a picture frame while loading) and the
        /// credit under it, which links to the Commons file page.
        /// </summary>
        /// <remarks>
        /// The credit is a <see cref="HitResult.LinkHit"/> on the node, so the web host renders it as a real
        /// anchor and a desktop host opens it in the browser, from this one declaration.
        /// </remarks>
        /// <param name="image">The picture.</param>
        /// <param name="palette">The panel's colours.</param>
        /// <param name="onOpen">What a press on the thumbnail does; null leaves it inert.</param>
        /// <param name="designPictureHeight">
        /// The slot's design height when the host's room is not the panel's: the planner's details strip fits
        /// the section to its own height. Null is <see cref="DesignPictureHeight"/>, the panel's.
        /// </param>
        /// <param name="creditLinks">
        /// False draws the credit as plain text, for a frame where something is painted over the section (the
        /// planner's open large view): a host that draws a link as a DOM anchor would leave it above that.
        /// </param>
        public static Layout.Node BuildPictureSection(
            in ObjectArticleImage image, in PanelPalette palette, Action? onOpen = null, float? designPictureHeight = null,
            bool creditLinks = true)
        {
            var credit = CreditLine(in image);
            var filePage = image.FilePageUrl;
            var creditText = Layout.Builder.Text(credit, DesignFontSize * 0.8f, palette.DimText, TextAlign.Near, TextAlign.Center)
                .WStar().HStar();
            if (creditLinks)
            {
                creditText = creditText.Clickable(new HitResult.LinkHit(filePage), cursor: CursorKind.Pointer);
            }
            var slot = Layout.Builder.Fill(key: PictureFillKey).WStar().HStar().Bg(PictureFrame);
            if (onOpen is not null)
            {
                slot = slot.Clickable(new HitResult.ButtonHit("ObjectInfoPictureOpen"), _ => onOpen(), CursorKind.Pointer);
            }

            return Layout.Builder.VStack(
                Layout.Builder.Spacer().RowH(PictureSectionMargin),
                Layout.Builder.HStack(
                    Layout.Builder.Spacer().WFixed(PictureSectionSideMargin).HStar(),
                    slot,
                    Layout.Builder.Spacer().WFixed(PictureSectionSideMargin).HStar())
                    .RowH(designPictureHeight ?? DesignPictureHeight(in image)),
                Layout.Builder.HStack(
                    Layout.Builder.Spacer().WFixed(PictureSectionSideMargin).HStar(),
                    creditText,
                    Layout.Builder.Spacer().WFixed(PictureSectionSideMargin).HStar())
                    .RowH(DesignRowHeight),
                Layout.Builder.Spacer().RowH(PictureSectionMargin));
        }

        /// <summary>
        /// The picture slot's design height inside a section of <paramref name="sectionDesignHeight"/>: what is left once the
        /// section's margins and credit row are taken (the inverse of <see cref="DesignPictureSectionHeight"/>).
        /// </summary>
        public static float DesignPictureHeightIn(float sectionDesignHeight)
            => MathF.Max(0f, sectionDesignHeight - (2f * PictureSectionMargin) - DesignRowHeight);

        /// <summary>
        /// The width of a picture section whose slot is <paramref name="designPictureHeight"/> tall: the slot at the
        /// picture's own aspect ratio (a panorama or a tall frame is fitted inside it by the host), plus the section's
        /// 8-unit margins, never more than <paramref name="maxDesignWidth"/>.
        /// </summary>
        public static float DesignPictureSectionWidthFor(in ObjectArticleImage image, float designPictureHeight, float maxDesignWidth)
        {
            var aspect = image.Width > 0 && image.Height > 0 ? (float)image.Width / image.Height : 4f / 3f;
            return MathF.Min(maxDesignWidth, (designPictureHeight * aspect) + (2f * PictureSectionSideMargin));
        }

        /// <summary>The design height of the media under the rows: the disc section and the picture section, each when shown.</summary>
        public static float DesignMediaHeight(in PanelDisplayOptions options)
            => (options.Disc ? DesignDiscSectionHeight : 0f)
               + (options.Picture is { } picture ? DesignPictureSectionHeight(in picture) : 0f);

        /// <summary>
        /// The media under the rows, one stack the engine lays out: the disc section (<see cref="DiscFillKey"/>) over the
        /// picture section (<see cref="BuildPictureSection"/>), each when shown; null when neither is. The host draws both
        /// fills through one <c>drawFill</c>.
        /// </summary>
        public static Layout.Node? BuildMediaSections(in PanelDisplayOptions options, in PanelPalette palette, Action? onOpenPicture = null)
        {
            var disc = options.Disc
                ? Layout.Builder.VStack(
                    Layout.Builder.Spacer().RowH(DesignDiscMargin),
                    Layout.Builder.HStack(
                        Layout.Builder.Spacer().WFixed(8f).HStar(),
                        Layout.Builder.Fill(key: DiscFillKey).WStar().HStar().Bg(PictureFrame),
                        Layout.Builder.Spacer().WFixed(8f).HStar())
                        .RowH(DesignDiscHeight),
                    // Where the disc's texture came from (#1567): a CC BY map must say so wherever it shows.
                    Layout.Builder.HStack(
                        Layout.Builder.Spacer().WFixed(8f).HStar(),
                        Layout.Builder.Text(options.DiscCredit ?? "", DesignFontSize * 0.8f, palette.DimText, TextAlign.Near, TextAlign.Center)
                            .WStar().HStar(),
                        Layout.Builder.Spacer().WFixed(8f).HStar())
                        .RowH(DesignRowHeight),
                    Layout.Builder.Spacer().RowH(DesignDiscMargin))
                : null;
            var picture = options.Picture is { } image ? BuildPictureSection(in image, in palette, onOpenPicture) : null;
            return (disc, picture) switch
            {
                ({ } d, { } p) => Layout.Builder.VStack(d.RowH(DesignDiscSectionHeight), p),
                ({ } d, null) => d,
                (null, { } p) => p,
                _ => null,
            };
        }

        // A picture frame is near-black in every theme, as image data is never re-tinted: a dim grey would
        // read as a mat around the picture rather than the absence of one. Under Night it is black, since its
        // faint blue was still blue: 41,545 pixels of a disc's slot in the orrery's panel (#1656).
        private static RGBAColor32 PictureFrame => GuiTheme.State == UiThemeState.Night
            ? new RGBAColor32(0x00, 0x00, 0x00, 0xFF)
            : new RGBAColor32(0x08, 0x08, 0x0C, 0xFF);

        // What the large view dims its host behind: dark enough that the picture is what the eye lands on,
        // and translucent so the sky (or the photograph) is still recognisably there.
        private static readonly RGBAColor32 LargePictureScrim = new RGBAColor32(0x00, 0x00, 0x00, 0xC8);

        /// <summary>
        /// Where the large view's picture goes in <paramref name="content"/>: the object's own aspect ratio, as
        /// large as fits in <see cref="LargePictureShare"/> of it, centred, with its credit row below.
        /// </summary>
        public static RectF32 LargePictureRect(RectF32 content, in ObjectArticleImage image, float dpiScale)
        {
            var creditRow = DesignRowHeight * dpiScale;
            var boxW = content.Width * LargePictureShare;
            var boxH = (content.Height * LargePictureShare) - creditRow;
            var aspect = image.Width > 0 && image.Height > 0 ? (float)image.Height / image.Width : 0.75f;
            var w = MathF.Min(boxW, boxH / aspect);
            var h = w * aspect;
            return new RectF32(
                content.X + ((content.Width - w) / 2f),
                content.Y + ((content.Height - h - creditRow) / 2f),
                w, h);
        }

        /// <summary>
        /// The large view's whole placement, which every host paints the same way: the scrim (arranged over the
        /// content rect <see cref="PlaceLargePicture"/> was given), the body (the picture's slot and its credit row, arranged in
        /// <paramref name="BodyRect"/>) and the picture's own rect, which is the slot a host's draw hook is handed.
        /// </summary>
        public readonly record struct LargePicturePlacement(Layout.Node Scrim, Layout.Node Body, RectF32 BodyRect);

        /// <summary>
        /// The large view for <paramref name="content"/>, in one call: <see cref="LargePictureRect"/> and
        /// <see cref="BuildLargePicture"/> with the pixel and design heights kept apart, and the body's rect including
        /// its credit row. The atlas, the viewer and the planner each used to repeat this arithmetic.
        /// </summary>
        public static LargePicturePlacement PlaceLargePicture(
            RectF32 content, in ObjectArticleImage image, in PanelPalette palette, float dpiScale, Action close)
        {
            var pictureRect = LargePictureRect(content, in image, dpiScale);
            var (scrim, body) = BuildLargePicture(in image, in palette, pictureRect.Height / dpiScale, close);
            return new LargePicturePlacement(scrim, body,
                new RectF32(pictureRect.X, pictureRect.Y, pictureRect.Width, pictureRect.Height + (DesignRowHeight * dpiScale)));
        }

        /// <summary>
        /// The large view: a scrim over the whole content rect that dismisses it, the picture in its own slot,
        /// and the credit under it. Drawn by the host after everything else, so it covers what it dims.
        /// </summary>
        /// <param name="pictureDesignHeight">
        /// The picture slot's height in DESIGN units: the height of the rect <see cref="LargePictureRect"/>
        /// placed it in, divided by the DPI scale the host arranges this tree at. The rect is in pixels and
        /// the tree is not; stating the pixel height here arranged a slot 1.5x too tall on a 1.5x screen, so
        /// the picture sat below the centre under a black band and the credit row fell off the window.
        /// </param>
        public static (Layout.Node Scrim, Layout.Node Picture) BuildLargePicture(
            in ObjectArticleImage image, in PanelPalette palette, float pictureDesignHeight, Action close)
        {
            var credit = CreditLine(in image) + "   (Esc closes)";
            var filePage = image.FilePageUrl;
            var scrim = Layout.Builder.Spacer().Bg(LargePictureScrim)
                .Clickable(new HitResult.ButtonHit("ObjectInfoPictureClose"), _ => close());
            var body = Layout.Builder.VStack(
                Layout.Builder.Fill(key: LargePictureFillKey).WStar().HStar().Bg(PictureFrame)
                    .RowH(pictureDesignHeight),
                Layout.Builder.Text(credit, DesignFontSize * 0.9f, palette.DimText, TextAlign.Center, TextAlign.Center)
                    .RowH(DesignRowHeight)
                    .Clickable(new HitResult.LinkHit(filePage), cursor: CursorKind.Pointer));
            return (scrim, body);
        }

        /// <summary>The orrery button's action, for a host or an inspector.</summary>
        public const string OrreryAction = "ObjectInfoOrrery";

        /// <summary>The Centre button's action, the orrery's panel's (#1656): centre the orrery on the body.</summary>
        public const string CentreAction = "ObjectInfoCentre";

        /// <summary>The side padding, design units, of a button measured from its label (the row with the orrery's button).</summary>
        private const float MeasuredPadX = 6f;

        /// <summary>The button row's margin at each end, design units.</summary>
        private const float RowMargin = 10f;

        // Between the action buttons. The theme's buttons pad more than the bare labels did, so with Goto, View, Pin and the orrery's
        // two the row ran 3.5 px past the panel in Linux's wider face; a smaller gap takes that back.
        private const float ActionGap = 4f;

        /// <summary>
        /// The width, design units, of a question asked across the button row (the Sun's Goto): the row is the panel's
        /// <see cref="DesignWidth"/> less its margins, so the question takes what the strip's buttons leave and ends in an
        /// ellipsis where a face is wider.
        /// </summary>
        private const float AskingStripWidth = DesignWidth - 2f * RowMargin;

        /// <summary>
        /// The action row, right-aligned, or null when the host offered no actions.
        /// </summary>
        /// <remarks>
        /// A leading Star spacer pushes the buttons right and a trailing fixed one holds the margin;
        /// the buttons are Clickable Text leaves, so what is drawn IS what is hit. Widths and gaps are
        /// DESIGN units -- the caller's <c>RenderLayout</c> re-applies the DPI scale.
        /// </remarks>
        public static Layout.Node? BuildButtonRow(in PanelActions actions, in PanelPalette palette)
        {
            if (!actions.HasButtons)
            {
                return null;
            }

            const float dFont = DesignFontSize;

            // The mount entry: Solve & Sync replaces the ordinary three (see PanelActions.SolveSync).
            if (actions.SolveSync is { } solveSync)
            {
                // A busy button: the rest button keeps its place and hit, busy shows the spinner and Solving… and takes no
                // press, Done holds Synced beside it and Failed its reason. No Stop: the solve has no cancel the GUI can reach.
                return Layout.Builder.HStack(
                    Layout.Builder.BusyButton("Solve & Sync", "Solving\u2026", actions.SolveState ?? Layout.BusyState.Rest, null, null,
                        solveSync, GuiTheme.Theme, doneLabel: "Synced", width: 120f,
                        hit: new HitResult.ButtonHit("ObjectInfoSolveSync")),
                    Layout.Builder.Spacer().WFixed(RowMargin).HStar());
            }

            // Up to four buttons, each present only if it has a handler, separated by fixed gaps. Every one
            // that can act lights under the pointer; a disabled Goto does not, since nothing would happen. A
            // solar-system body's fourth, the orrery, makes every button the engine's measure of its label and
            // padding, so all four fit the panel whatever they say; a row of three keeps its widths.
            // The side padding of a measured button is MeasuredPadX: Goto's busy slot is the busy button's fixed width in every
            // phase, so the room left for the others must hold on a wider face than Windows' (Linux CI's ran 14 units over at 10).
            var measured = actions.Orrery is not null || actions.Centre is not null;
            Layout.Node Sized(Layout.Node node, float width) => measured ? node.PadX(MeasuredPadX) : node.WFixed(width);
            var parts = new System.Collections.Generic.List<Layout.Node>(9)
            {
                Layout.Builder.Spacer().WStar(),
            };

            // A busy button is its own row that takes the free width (its estimate or result sits left of it). Alone it takes the
            // place of the leading spacer; beside View, Pin or the orrery it is held to the width of its rest place (the button
            // and the row's gap) so the others never move, and its result or reason, which has no room there, is its tooltip.
            var others = actions.ViewInPlanner is not null || actions.TogglePin is not null || actions.Orrery is not null || actions.Centre is not null;

            // A palette that gives View and Pin an edge has them stand as Goto, Orrery and Centre in the same row, which are the engine's: round corners too.
            var corners = palette.ButtonEdge is null ? 0f : GuiTheme.Metrics.ControlRadius;
            var leadingTaken = false;
            void Add(Layout.Node node)
            {
                if (parts.Count > 1 || leadingTaken)
                {
                    parts.Add(Layout.Builder.Spacer().WFixed(ActionGap).HStar());
                }
                parts.Add(node);
            }

            Layout.Node InPlace(Layout.Node busy, Layout.BusyState busyState)
            {
                if (!others)
                {
                    leadingTaken = true;
                    parts.Clear();
                    return busy;
                }
                var held = busy.WFixed(90f + 10f);
                return busyState.Text is { Length: > 0 } text ? held.WithTooltip(text) : held;
            }

            if (actions.Goto is { } go)
            {
                // Goto is a busy button (DSN-1 v4, busy): while the slew runs it shows the spinner and Slewing… and takes no
                // press (a second goto was refused by the node as busy), then Arrived or the reason beside it. A disabled Goto
                // (an object that never rises) keeps its greyed label, which is what says why. No Stop: the GUI reaches no
                // slew abort from here, so none is drawn.
                var state = actions.GotoState ?? Layout.BusyState.Rest;
                var gotoHit = new HitResult.ButtonHit("ObjectInfoGoto");
                if (state.Phase == Layout.BusyPhase.Rest && !actions.GotoEnabled)
                {
                    Add(Sized(Layout.Builder
                        .Text("Goto", dFont, ButtonInk(palette.DisabledBg, in palette), TextAlign.Center, TextAlign.Center), 90f).HStar()
                        .Bg(palette.DisabledBg));
                }
                else if (actions.GotoAsk is { } ask && state.Phase is Layout.BusyPhase.Rest or Layout.BusyPhase.Failed or Layout.BusyPhase.Done)
                {
                    // The Sun asks first, in its own place, from rest and from a failed or finished slew alike (the retry of a
                    // failed Sun slew must not run it unasked); confirming runs into the busy button. The opener keeps the
                    // Done and Failed looks, so the result or reason still reads.
                    var strip = Layout.Builder.ConfirmStrip(ask, GuiTheme.Theme,
                        open => Layout.Builder.BusyButton("Goto", "Slewing\u2026", state, null, null, open, GuiTheme.Theme,
                            doneLabel: "Arrived", width: 90f, hit: gotoHit),
                        "Unfiltered Sun?", "Goto", go, Layout.Consequence.Hazard,
                        width: ask.IsAsking ? AskingStripWidth : null);
                    if (ask.IsAsking)
                    {
                        // Asking, the question takes the row: held to Goto's slot it drew over View, Pin and the orrery. A press
                        // anywhere else cancels it, so nothing beside it could be pressed meanwhile anyway.
                        return Layout.Builder.HStack(Layout.Builder.Spacer().WStar(), strip, Layout.Builder.Spacer().WFixed(RowMargin).HStar());
                    }
                    Add(InPlace(strip, state));
                }
                else
                {
                    Add(InPlace(Layout.Builder.BusyButton("Goto", "Slewing\u2026", state, actions.GotoEstimate, null, go, GuiTheme.Theme,
                        doneLabel: "Arrived", width: 90f, hit: gotoHit), state));
                }
            }

            if (actions.ViewInPlanner is { } view)
            {
                // Wider and a smaller font than its neighbours: the longer label clipped at 90.
                var look = ButtonLook(palette.ViewBg, palette.ButtonEdge, in palette);
                Add(Sized(Layout.Builder
                    .Text("View in Planner", dFont * 0.9f, look.Ink, TextAlign.Center, TextAlign.Center), 116f).HStar().Bg(look.Fill)
                    .BgHover(look.Lit)
                    .Radius(corners)
                    .Clickable(new HitResult.ButtonHit("ObjectInfoViewInPlanner"), _ => view())
                    .WithEdgeOf(look));
            }

            if (actions.TogglePin is { } pin)
            {
                var look = actions.IsPinned ? ButtonLook(palette.UnpinBg, edge: null, in palette) : ButtonLook(palette.PinBg, palette.ButtonEdge, in palette);
                Add(Sized(Layout.Builder
                    .Text(actions.IsPinned ? "Unpin" : "Pin", dFont, look.Ink, TextAlign.Center, TextAlign.Center, widthSample: "Unpin"), 90f).HStar()
                    .Bg(look.Fill)
                    .BgHover(look.Lit)
                    .Radius(corners)
                    .Clickable(new HitResult.ButtonHit("ObjectInfoPinToggle"), _ => pin())
                    .WithEdgeOf(look));
            }

            if (actions.Orrery is { } orrery)
            {
                Add(Layout.Builder.Button("Orrery", Layout.ButtonKind.Standard, orrery, GuiTheme.Theme,
                    tooltip: "The solar system in 3D, at this instant", hit: new HitResult.ButtonHit(OrreryAction)).WAuto());
            }

            if (actions.Centre is { } centre)
            {
                Add(Layout.Builder.Button("Centre", Layout.ButtonKind.Standard, centre, GuiTheme.Theme,
                    tooltip: "Centre the orrery on it, and see the others from it", hit: new HitResult.ButtonHit(CentreAction)).WAuto());
            }

            parts.Add(Layout.Builder.Spacer().WFixed(RowMargin).HStar());
            return Layout.Builder.HStack([.. parts]);
        }

        /// <summary>
        /// The close affordance, or null when the host did not offer one. A draw==hit Text leaf, so the
        /// glyph box and the click surface are the same arranged rect.
        /// </summary>
        public static Layout.Node? BuildCloseButton(in PanelActions actions, in PanelPalette palette)
            => actions.Close is { } close
                ? Layout.Builder
                    .Text("X", DesignFontSize * 0.9f, LitButtonInk(palette.Background, palette.DimText, in palette), TextAlign.Center, TextAlign.Center)
                    .Stretch()
                    .BgHover(ButtonHover(palette.Background, in palette))
                    .Clickable(new HitResult.ButtonHit("ObjectInfoClose"), _ => close())
                : null;

        /// <summary>
        /// The link row, left-aligned under the text column, or null when the host offered no links: the
        /// Wikipedia article when the object has a verified one, then the sky atlas.
        /// </summary>
        public static Layout.Node? BuildLinkRow(in PanelActions actions, in PanelPalette palette)
        {
            if (!actions.HasLinks)
            {
                return null;
            }

            var parts = new System.Collections.Generic.List<Layout.Node>(4);
            if (actions.ArticleUrl is { Length: > 0 } article)
            {
                parts.Add(Link(ArticleLinkLabel, article, opened: null, in palette));
            }

            if (actions.AtlasUrl is { Length: > 0 } atlas)
            {
                if (parts.Count > 0)
                {
                    parts.Add(Layout.Builder.Spacer().WFixed(12f).HStar());
                }
                parts.Add(Link(AtlasLinkLabel, atlas, actions.AtlasOpened, in palette));
            }

            parts.Add(Layout.Builder.Spacer().WStar());
            return Layout.Builder.HStack([.. parts]);
        }

        /// <summary>
        /// One link: its word in <see cref="PanelPalette.Link"/>, underlined at the word's own width, with the
        /// hand pointer and a hover tint. The <see cref="HitResult.LinkHit"/> is on the whole node, the padding
        /// included, so the press target is a little larger than the word, as a button's is.
        /// </summary>
        /// <remarks>
        /// The underline is the word's width because the stack is as wide as its widest child, the word, and a
        /// Star child stretches across it. <paramref name="opened"/> runs beside the router opening the page,
        /// never instead of it (see <see cref="PanelActions.AtlasOpened"/>).
        /// </remarks>
        private static Layout.Node Link(string label, string url, Action? opened, in PanelPalette palette)
            => Layout.Builder.VStack(
                    Layout.Builder.Text(label, DesignFontSize, palette.Link, TextAlign.Near, TextAlign.Center).HStar(),
                    Layout.Builder.Spacer().Bg(palette.Link).WStar().HFixed(1f))
                .PadX(3f)
                .HStar()
                .BgHover(GuiTheme.Hover(palette.Background, palette.Link))
                .Clickable(new HitResult.LinkHit(url), opened is null ? null : _ => opened(), CursorKind.Pointer);

        /// <summary>
        /// A button's fill under the pointer, tinted toward the text drawn on it (<see cref="GuiTheme.Hover(RGBAColor32, RGBAColor32)"/>), or away from its
        /// words where that would leave them unread (Unpin at night).
        /// </summary>
        private static RGBAColor32 ButtonHover(RGBAColor32 fill, in PanelPalette palette)
        {
            var lit = GuiTheme.Hover(fill, palette.Text);
            var ink = ButtonInk(fill, in palette);
            return RGBAColor32.ContrastRatio(ink, lit) >= GuiTheme.WordContrast ? lit : GuiTheme.HoverAwayFrom(ink, fill);
        }

        /// <summary>How a button of the panel stands on <paramref name="fill"/>: the fill it lights to, the ink that is read on both, and <paramref name="edge"/> round it.</summary>
        private static ControlLook ButtonLook(RGBAColor32 fill, RGBAColor32? edge, in PanelPalette palette)
            => new ControlLook(fill, ButtonHover(fill, in palette), LitButtonInk(fill, palette.ButtonText, in palette), edge, GuiTheme.Metrics.ControlEdgeWidth);

        /// <summary>The words of a button on its fill: the panel's ink for them, unless that is not read there (the night's text on a wash of its accent).</summary>
        private static RGBAColor32 ButtonInk(RGBAColor32 fill, in PanelPalette palette) => GuiTheme.ReadableInk(fill, palette.ButtonText);

        /// <summary>The words of a button that lights under the pointer, in <paramref name="ink"/> as far as that is read on its fill and on the lit one.</summary>
        private static RGBAColor32 LitButtonInk(RGBAColor32 fill, RGBAColor32 ink, in PanelPalette palette)
            => GuiTheme.ReadableInkWhenLit(fill, ButtonHover(fill, in palette), ink);

        /// <summary>A clock time in the panel's stated offset, or dashes when there is none.</summary>
        public static string FormatHHMM(DateTimeOffset? t, TimeSpan timeZone)
            => t is { } dt ? $"{dt.ToOffset(timeZone):HH:mm}" : "--:--";
    }
}

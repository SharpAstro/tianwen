using DIR.Lib;
using SharpAstro.Raster;
using TianWen.Lib.Astrometry.Catalogs;

namespace TianWen.UI.Abstractions;

/// <summary>
/// Every colour the sky atlas draws with but a star's, a planet's and a picture's, by what it is for: one table, with a column for the day (<see cref="Day"/>)
/// and one for Night (<see cref="Night"/>). What the FITS viewer draws over a photo is here too: its grid, objects and hover are the atlas's own.
/// </summary>
/// <remarks>
/// <para>
/// A star chart is dark in every theme, so Light and Dark share the day's column. At night the lines, the names, the marks and the panels take the palette's
/// roles, and what glows without being a point (the Milky Way, the sky, the ground, an object's photo, a planet close enough to show its disc) becomes its own
/// light in one hue (<see cref="Tint"/>). The stars and the planets' dots keep their colours in every theme: they are what the chart is looked at for. The
/// owner chose that from four drafts, 2026-12-25; the light each one spent is in <c>docs/plans/colour-theme.md</c>, "The atlas at night".
/// </para>
/// <para>
/// <b>A colour is asked for where it is drawn (<see cref="Current"/>) and never kept.</b> A marker keeps which KIND of object it is (<see cref="Of(ObjectType)"/>),
/// so F12 reaches the ones that were gathered before it. What has to keep a colour, a vertex buffer or an arranged layout, has it, or
/// <see cref="GuiTheme.PaletteGeneration"/>, in its key.
/// </para>
/// <para>
/// Every member is required, so a new colour states both columns or does not compile. A record, so that it prints them all: <c>SkyMapColorsTests</c> reads there
/// that the night's column has no blue, a new colour's included. It also asks that every word is read on every sky of the night, and of the atlas's files that no
/// colour is written in them.
/// </para>
/// </remarks>
public sealed record SkyMapColors
{
    /// <summary>The column of the theme in force.</summary>
    public static SkyMapColors Current => GuiTheme.State is UiThemeState.Night ? Night : Day;

    // ── The sky ──

    /// <summary>The sky behind everything, by how high the Sun is.</summary>
    public required SkyRamp Sky { get; init; }

    /// <summary>The ground of the tab while the catalogue loads.</summary>
    public required RGBAColor32 Loading { get; init; }

    /// <summary>
    /// What the Milky Way, the ground below the horizon, an object's photo and a planet's disc are drawn in: their luminance in this one hue, or their own
    /// colours where it is null.
    /// </summary>
    public required RGBAColor32? Tint { get; init; }

    // ── Lines on the sky ──

    /// <summary>
    /// The RA/Dec grid at full fade. <b>The ONE definition of it, everywhere</b>: both GPU backends and the FITS viewer's own per-pixel grid
    /// (<c>image.frag</c>'s block, written by <c>VkFitsImagePipeline</c>) read it from here.
    /// </summary>
    /// <remarks>
    /// An EQ grid is the same grid however it is drawn, and the viewer's hands over to the atlas's when the view outgrows a tangent plane, so two literals meant
    /// the reader watched the grid change colour mid-zoom, which is what the handover must NOT look like.
    /// </remarks>
    public required RGBAColor32 GridLine { get; init; }

    /// <summary>The altitude and azimuth grid.</summary>
    public required RGBAColor32 AltAzLine { get; init; }

    public required RGBAColor32 Meridian { get; init; }

    public required RGBAColor32 Ecliptic { get; init; }

    public required RGBAColor32 ConstellationBoundary { get; init; }

    public required RGBAColor32 ConstellationFigure { get; init; }

    public required RGBAColor32 Horizon { get; init; }

    /// <summary>The sensor's frame where the mount points, and the panels of a mosaic.</summary>
    public required RGBAColor32 SensorFrame { get; init; }

    /// <summary>The small cross at the middle of the view.</summary>
    public required RGBAColor32 Crosshair { get; init; }

    // ── Names and marks on the sky ──

    /// <summary>The hours and degrees where a grid line leaves the view.</summary>
    public required RGBAColor32 GridLabel { get; init; }

    public required RGBAColor32 ConstellationName { get; init; }

    /// <summary>The name of the Sun, the Moon or a planet, or null where it has the body's own colour.</summary>
    public required RGBAColor32? PlanetName { get; init; }

    public required RGBAColor32 Comet { get; init; }

    public required RGBAColor32 CometName { get; init; }

    public required RGBAColor32 Shower { get; init; }

    public required RGBAColor32 ShowerName { get; init; }

    public required RGBAColor32 CelestialPole { get; init; }

    public required RGBAColor32 Zenith { get; init; }

    public required RGBAColor32 Cardinal { get; init; }

    /// <summary>North, the one of the four cardinal points that tells which way the view is turned.</summary>
    public required RGBAColor32 North { get; init; }

    // ── Objects of the catalogue, by kind ──

    public required RGBAColor32 Galaxy { get; init; }

    public required RGBAColor32 Cluster { get; init; }

    public required RGBAColor32 PlanetaryNebula { get; init; }

    public required RGBAColor32 DarkNebula { get; init; }

    public required RGBAColor32 Star { get; init; }

    /// <summary>Every other kind: emission and reflection nebulae, H II regions, supernova remnants.</summary>
    public required RGBAColor32 Nebula { get; init; }

    /// <summary>The lines of an object's name after the first, its designations, or null where they are the first's own colour, fainter.</summary>
    public required RGBAColor32? FurtherLines { get; init; }

    /// <summary>The marker and the name of an object of a kind.</summary>
    public RGBAColor32 Of(ObjectType kind) => kind switch
    {
        ObjectType.Galaxy or ObjectType.PairG or ObjectType.GroupG => Galaxy,
        ObjectType.OpenCluster or ObjectType.GlobCluster or ObjectType.ClusterStar or ObjectType.Association => Cluster,
        ObjectType.PlanetaryNeb => PlanetaryNebula,
        ObjectType.DarkNeb => DarkNebula,
        _ when kind.IsStar => Star,
        _ => Nebula,
    };

    /// <summary>The marker of an object at the alpha the caller resolved: the one colour of what is pinned (<see cref="PinnedMarker"/>), else its kind's.</summary>
    public RGBAColor32 Of(ObjectType kind, bool isPinned, float alpha) => Faded(isPinned ? PinnedMarker : Of(kind), alpha);

    /// <summary>A line of an object's name, the first being line 0, at the alpha the caller resolved for it.</summary>
    public RGBAColor32 NameOf(ObjectType kind, bool isPinned, int line, float alpha)
        => line == 0 ? Of(kind, isPinned, alpha)
            : FurtherLines is { } designations ? Faded(designations, alpha)
            : Of(kind, isPinned, alpha * FurtherLinesFade);

    /// <summary>
    /// Whether an object's name fades with its marker where the view is wide. Not at night: its inks start too near what is read to give any of it away (the dim
    /// one would be 2.1:1 at the widest view), while the day's white and cyan stay well over it.
    /// </summary>
    public required bool NamesFadeWithTheirMarkers { get; init; }

    /// <summary>The alpha of a name on the sky, from the fade the day gives it: a wide view's on its marker, or that of the coordinate line under a mount's name.</summary>
    public float NameAlpha(float markerAlpha) => NamesFadeWithTheirMarkers ? markerAlpha : 1f;

    /// <summary>What is left of a name's colour in the lines after its first, where <see cref="FurtherLines"/> states none.</summary>
    public const float FurtherLinesFade = 0.7f;

    private static RGBAColor32 Faded(RGBAColor32 color, float alpha) => RGBAColor32.FromFloat(color.RedF, color.GreenF, color.BlueF, alpha);

    // ── What the user chose ──

    /// <summary>
    /// The halo round a target that is pinned. Here because it is drawn by the object overlay for a pinned catalog target AND by the comet layer for a pinned
    /// comet (which cannot go through the overlay at all, since comets are not in the object DB), and a pinned target that changes colour depending on which
    /// layer happens to draw it is not a landmark. Its alpha is scaled for the wide-FOV fade (<see cref="PinnedHaloAt"/>).
    /// </summary>
    public required RGBAColor32 PinnedHalo { get; init; }

    /// <summary><see cref="PinnedHalo"/> at the fade a wide view gives every marker.</summary>
    public RGBAColor32 PinnedHaloAt(float fovAlpha) => PinnedHalo with { Alpha = (byte)(PinnedHalo.Alpha * fovAlpha) };

    /// <summary>
    /// A pinned target's own marker (the ring or the cross inside <see cref="PinnedHalo"/>) and its name. Alpha is a placeholder: every caller substitutes the
    /// horizon / wide-FOV fade it resolved.
    /// </summary>
    public required RGBAColor32 PinnedMarker { get; init; }

    /// <summary>The ring or the cross on the selected object.</summary>
    public required RGBAColor32 Selection { get; init; }

    /// <summary>
    /// What the object under the pointer lights up with: <see cref="Selection"/> at a low alpha, so the thing a click would take and the thing it took are one
    /// colour at two alphas, distinguishable from the <see cref="PinnedHalo"/> it can sit under.
    /// </summary>
    /// <remarks>
    /// A WASH rather than a ring, deliberately. A ring is what selection already is, and a second ring a few pixels out reads as a second object; a fill is a
    /// different visual channel, so the two separate without needing a hue difference to carry the distinction.
    /// </remarks>
    public required RGBAColor32 Hover { get; init; }

    /// <summary>The way of a selected planet or comet across the sky, or null where it has the body's own colour. The line has an alpha of its own.</summary>
    public required RGBAColor32? BodyPath { get; init; }

    /// <summary>The marks along that way, with their words: a station, an opposition, a perihelion.</summary>
    public required RGBAColor32 PathEvent { get; init; }

    // ── The mount and the schedule ──

    /// <summary>The reticle of a slewing mount, the line and the mark of where it is going, and the target being observed.</summary>
    public required RGBAColor32 SlewingOrActive { get; init; }

    /// <summary>The reticle of a tracking mount, and a scheduled target that waits its turn.</summary>
    public required RGBAColor32 TrackingOrScheduled { get; init; }

    /// <summary>The reticle of a mount that neither slews nor tracks.</summary>
    public required RGBAColor32 MountIdle { get; init; }

    // ── The strip and the panels over the map ──

    /// <summary>The ground of the strip, and by day of the object panel (<see cref="ObjectPanel"/>).</summary>
    public required RGBAColor32 StripBg { get; init; }

    public required RGBAColor32 StripText { get; init; }

    /// <summary>The time on the strip while it is not the clock's.</summary>
    public required RGBAColor32 ShiftedTime { get; init; }

    /// <summary>
    /// The frame in force on the strip's switch. By day it carries the map's own warm title ink on a lifted panel, so it reads at a glance against the starfield;
    /// at night it stands as everything chosen does.
    /// </summary>
    public static ControlLook ChosenFrame => GuiTheme.ChosenOr(new ControlLook(
        Fill: new RGBAColor32(0x37, 0x48, 0x5C, 0xFF), Lit: new RGBAColor32(0x37, 0x48, 0x5C, 0xFF), Ink: new RGBAColor32(0xE8, 0xDC, 0xB4, 0xFF)));

    /// <summary>The panel of layers.</summary>
    /// <remarks>
    /// By day the title ink is warm and the count carries the map's own selection yellow. Grey-on-starfield is the one combination this map has none of (its
    /// labels are warm or tinted), so a neutral title reads as haze, and collapsed the count is the panel's entire state readout.
    /// </remarks>
    public required PaletteColors LayerPanel { get; init; }

    /// <summary>
    /// The atlas's own chrome for the shared object panel.
    /// </summary>
    /// <remarks>
    /// By day the hand-picked colours from before there was a palette, kept verbatim so hoisting the panel's layout into <see cref="ObjectInfoPanel"/> changed
    /// nothing a user can see. The viewer passes theme-derived colours to the same panel, which is why the colours are a parameter rather than something the
    /// shared class decides: re-tinting a shipped panel is not part of sharing its layout, and doing it silently would have been.
    /// <para>
    /// Under Night they give way to the palette (#1656, found by the orrery's Night test: the panel spent 64,400 pixels of blue): read text in BodyText, the
    /// buttons the named fills, as Night asks of everything (CLAUDE.md, "Colour Theme"). Light and Dark keep the shipped colours. A member of the theme in
    /// force, not of a column, since a dangerous button's fill is <see cref="GuiTheme"/>'s to say.
    /// </para>
    /// </remarks>
    public static ObjectInfoPanel.PanelPalette ObjectPanel => GuiTheme.State is UiThemeState.Night
        ? new ObjectInfoPanel.PanelPalette(
            Background: GuiTheme.Palette.PanelBg,
            Border: GuiTheme.Palette.Separator,
            Text: GuiTheme.Palette.BodyText,
            DimText: GuiTheme.Palette.BodyText,
            ButtonText: GuiTheme.Palette.BodyText,
            DisabledBg: GuiTheme.NeutralButtonBg,
            // Buttons to press, not choices: they stand as Orrery and Centre beside them, which are the engine's. By day Pin has the green of a
            // pinned row in the planner; the night has no green, and what stood for it was a wash of the accent, which carries no words.
            ViewBg: GuiTheme.Palette.ControlFill,
            PinBg: GuiTheme.Palette.ControlFill,
            UnpinBg: GuiTheme.DangerButtonBg,
            Link: GuiTheme.Palette.Accent,
            ButtonEdge: GuiTheme.Palette.ControlEdge)
        : new ObjectInfoPanel.PanelPalette(
            Background: Day.StripBg,
            Border: Day.SearchBorder,
            Text: Day.SearchText,
            DimText: Day.SearchDimText,
            ButtonText: Day.SearchText,
            DisabledBg: new RGBAColor32(0x38, 0x38, 0x3C, 0xFF),
            ViewBg: new RGBAColor32(0x3A, 0x4A, 0x5A, 0xFF),
            PinBg: new RGBAColor32(0x3A, 0x5A, 0x3A, 0xFF),
            UnpinBg: new RGBAColor32(0x5A, 0x3A, 0x3A, 0xFF),
            // The one colour here from the theme: a link colour is new, so there is no shipped literal
            // to keep, and the accent is what follows the palette into Night. The dark theme's by day: this panel
            // is dark in Light too, whose own accent is made for a white page (3.3:1 here).
            Link: GuiTheme.DarkTheme.Palette.Accent);

    /// <summary>What the search window lays over the map behind it.</summary>
    public required RGBAColor32 SearchBackdrop { get; init; }

    public required RGBAColor32 SearchBg { get; init; }

    /// <summary>The edge of the search window, and by day of the object panel (<see cref="ObjectPanel"/>).</summary>
    public required RGBAColor32 SearchBorder { get; init; }

    public required RGBAColor32 SearchHeaderBg { get; init; }

    public required RGBAColor32 SearchText { get; init; }

    public required RGBAColor32 SearchDimText { get; init; }

    /// <summary>The row of the search window the keyboard is on.</summary>
    public required RGBAColor32 SearchChosenBg { get; init; }

    public required RGBAColor32 SearchChosenText { get; init; }

    // ── The two charts of the object panel: a comet's brightness, and the night's altitude ──

    public required RGBAColor32 ChartAxis { get; init; }

    public required RGBAColor32 ChartLine { get; init; }

    /// <summary>The mark at the time the map shows.</summary>
    public required RGBAColor32 ChartNow { get; init; }

    public required RGBAColor32 ChartLabel { get; init; }

    // ── Over a photo, in the FITS viewer ──

    /// <summary>The hours and degrees where a grid line leaves the photo.</summary>
    public required RGBAColor32 PhotoGridLabel { get; init; }

    /// <summary>The ring round a star found in the frame.</summary>
    public required RGBAColor32 FoundStar { get; init; }

    /// <summary>The ticks about a star of the catalogue.</summary>
    public required RGBAColor32 CatalogueStar { get; init; }

    // ── A polar alignment, over the camera's picture ──
    // By day white, green, yellow and red as SharpCap's overlay has them, so returning users get a familiar look. An alignment is done in the dark, at the mount: at
    // night green stays the greenest there is without blue, yellow is amber and red stays red, so what each says is the same.

    /// <summary>The cross on the true pole, a reference beside the refracted one.</summary>
    public required RGBAColor32 PolarTruePole { get; init; }

    /// <summary>The cross on the refracted pole, which is where the axis has to go.</summary>
    public required RGBAColor32 PolarRefractedPole { get; init; }

    /// <summary>The rings round the refracted pole, with their arcminutes: quieter than its cross.</summary>
    public required RGBAColor32 PolarRing { get; init; }

    /// <summary>
    /// The one ring while the axis is still being found. Brighter and more opaque: it is the only ring on screen during the rotation and has to read against the
    /// dimmed grid, where <see cref="PolarRing"/> is made for the busier stack of four.
    /// </summary>
    public required RGBAColor32 PolarPreviewRing { get; init; }

    /// <summary>
    /// The cross on the centre of rotation, where the axis points now. Always red, whatever the error: how far it still has to go is said by its distance from the
    /// refracted pole, not by a colour. Red, which reads against the green of the grid and the rings without colour-blind ambiguity.
    /// </summary>
    public required RGBAColor32 PolarAxis { get; init; }

    /// <summary>
    /// The arrow that says which way to turn the knobs, and the circle it ends in: "yellow is what you should do", beside "red is where the axis is" and the green of
    /// the pole and the rings.
    /// </summary>
    public required RGBAColor32 PolarCorrection { get; init; }

    /// <summary>
    /// The meridian and the prime vertical through the pole, along which the two knobs move the axis. Quieter than the rings: they say which way, not how far.
    /// </summary>
    public required RGBAColor32 PolarMeridian { get; init; }

    /// <summary>The atlas's own colours, in every theme but Night, and those of a file whatever the theme is.</summary>
    public static SkyMapColors Day { get; } = new SkyMapColors
    {
        // Darker than real daylight so stars stay visible; this is still an app, not a simulator.
        Sky = new SkyRamp(
            Night: new RGBAColor32(0x02, 0x03, 0x08, 0xFF),          // almost black
            Astronomical: new RGBAColor32(0x0A, 0x0C, 0x1C, 0xFF),   // very dark blue
            Nautical: new RGBAColor32(0x14, 0x14, 0x2A, 0xFF),       // darker blue
            Civil: new RGBAColor32(0x20, 0x20, 0x38, 0xFF),          // dark blue
            GoldenHour: new RGBAColor32(0x3A, 0x2C, 0x54, 0xFF),     // purple/magenta
            Daylight: new RGBAColor32(0x28, 0x34, 0x50, 0xFF)),      // dusty blue
        Loading = new RGBAColor32(0x06, 0x06, 0x10, 0xFF),
        Tint = null,

        GridLine = new RGBAColor32(0x30, 0x60, 0xA0, 0xB0),
        AltAzLine = new RGBAColor32(0x80, 0xA0, 0x30, 0x80),             // olive/yellow-green, semi-transparent
        Meridian = new RGBAColor32(0x30, 0xDD, 0x30, 0xA0),              // green
        Ecliptic = new RGBAColor32(0xE0, 0xC0, 0x40, 0xB0),              // warm yellow
        ConstellationBoundary = new RGBAColor32(0xAA, 0x44, 0x44, 0x80), // red, semi-transparent
        ConstellationFigure = new RGBAColor32(0x40, 0x80, 0xDD, 0x90),   // blue stick figures
        Horizon = new RGBAColor32(0x80, 0x40, 0x20, 0xFF),               // brown
        SensorFrame = new RGBAColor32(0xDD, 0x33, 0x33, 0xDD),           // Stellarium-style red
        Crosshair = new RGBAColor32(0xFF, 0xFF, 0xFF, 0x40),

        GridLabel = new RGBAColor32(0x60, 0x80, 0xA0, 0xCC),
        ConstellationName = new RGBAColor32(0x60, 0x90, 0x60, 0xB0),
        PlanetName = null,
        Comet = new RGBAColor32(0x88, 0xEE, 0xCC, 0xFF),
        CometName = new RGBAColor32(0xAA, 0xFF, 0xDD, 0xFF),
        Shower = new RGBAColor32(0xFF, 0xB8, 0x5C, 0xFF),                // warm amber
        ShowerName = new RGBAColor32(0xFF, 0xD8, 0xA0, 0xFF),
        CelestialPole = new RGBAColor32(0x80, 0xC8, 0xFF, 0xE0),         // pale cyan
        Zenith = new RGBAColor32(0xFF, 0xD0, 0x80, 0xE0),                // warm amber
        Cardinal = new RGBAColor32(0xFF, 0xFF, 0xFF, 0xE0),              // white
        North = new RGBAColor32(0xFF, 0xB0, 0xB0, 0xE0),                 // soft red

        Galaxy = new RGBAColor32(0x00, 0xCC, 0xCC, 0xFF),                // cyan
        Cluster = new RGBAColor32(0xFF, 0xCC, 0x00, 0xFF),               // yellow
        PlanetaryNebula = new RGBAColor32(0x99, 0x4D, 0xFF, 0xFF),       // purple
        DarkNebula = new RGBAColor32(0x99, 0x99, 0x99, 0xFF),            // gray
        Star = new RGBAColor32(0xFF, 0xFF, 0xFF, 0xFF),                  // white
        Nebula = new RGBAColor32(0xFF, 0x66, 0x40, 0xFF),                // orange
        FurtherLines = null,
        NamesFadeWithTheirMarkers = true,

        PinnedHalo = new RGBAColor32(0xFF, 0x60, 0x20, 0x50),
        PinnedMarker = new RGBAColor32(0xFF, 0x70, 0x30, 0xFF),
        Selection = new RGBAColor32(0xFF, 0xEE, 0x60, 0xFF),
        Hover = new RGBAColor32(0xFF, 0xEE, 0x60, 0x30),
        BodyPath = null,
        PathEvent = new RGBAColor32(0xFF, 0xE0, 0x60, 0xFF),

        // The dark theme's roles, in Light too: that theme's own inks are made for a white page.
        SlewingOrActive = GuiTheme.DarkTheme.Palette.Warn,               // amber
        TrackingOrScheduled = GuiTheme.DarkTheme.Palette.Success,        // green
        MountIdle = GuiTheme.DarkTheme.Palette.DimText,                  // grey

        StripBg = new RGBAColor32(0x10, 0x10, 0x1C, 0xE0),
        StripText = new RGBAColor32(0xCC, 0xCC, 0xCC, 0xFF),
        ShiftedTime = new RGBAColor32(0x88, 0xCC, 0xFF, 0xFF),
        LayerPanel = new PaletteColors(
            PanelBg: new RGBAColor32(0x14, 0x14, 0x1C, 0x9C),
            GripBg: new RGBAColor32(0x2A, 0x2A, 0x36, 0xB4),
            TitleInk: new RGBAColor32(0xE8, 0xDC, 0xB4, 0xFF),
            CountInk: new RGBAColor32(0xFF, 0xEE, 0x60, 0xFF),
            RowOnBg: new RGBAColor32(0x37, 0x48, 0x5C, 0xDC),
            RowOffBg: new RGBAColor32(0x20, 0x20, 0x2A, 0xA0),
            RowHoverBg: new RGBAColor32(0x44, 0x56, 0x6A, 0xE6),
            KeyChipBg: new RGBAColor32(0x2C, 0x2C, 0x36, 0xC8),
            OnInk: new RGBAColor32(0xE8, 0xE8, 0xF0, 0xFF),
            OffInk: new RGBAColor32(0x9A, 0x9A, 0xA6, 0xFF),
            DisabledInk: new RGBAColor32(0x74, 0x74, 0x80, 0xFF)),       // 3.8:1 on a row that is off, over the map

        SearchBackdrop = new RGBAColor32(0x00, 0x00, 0x00, 0x80),
        SearchBg = new RGBAColor32(0x22, 0x22, 0x28, 0xF0),
        SearchBorder = new RGBAColor32(0x50, 0x50, 0x60, 0xFF),
        SearchHeaderBg = new RGBAColor32(0x30, 0x30, 0x38, 0xFF),
        SearchText = new RGBAColor32(0xDD, 0xDD, 0xDD, 0xFF),
        SearchDimText = new RGBAColor32(0x8C, 0x8C, 0x94, 0xFF),         // 4.7:1 on SearchBg
        SearchChosenBg = new RGBAColor32(0xC0, 0x90, 0x30, 0xD0),
        SearchChosenText = new RGBAColor32(0x00, 0x00, 0x00, 0xFF),

        ChartAxis = new RGBAColor32(0x50, 0x50, 0x58, 0xFF),
        ChartLine = new RGBAColor32(0x88, 0xEE, 0xCC, 0xFF),
        ChartNow = new RGBAColor32(0xFF, 0xEE, 0x60, 0xFF),
        ChartLabel = new RGBAColor32(0x8C, 0x8C, 0x94, 0xFF),

        PhotoGridLabel = new RGBAColor32(0x00, 0xD9, 0x00, 0xFF),        // green
        FoundStar = new RGBAColor32(0xFF, 0x5A, 0x4D, 0xFF),
        CatalogueStar = new RGBAColor32(0x3D, 0xE0, 0x7A, 0xFF),

        PolarTruePole = new RGBAColor32(0xFF, 0xFF, 0xFF, 0xFF),         // white
        PolarRefractedPole = new RGBAColor32(0x44, 0xFF, 0x88, 0xFF),    // green
        PolarRing = new RGBAColor32(0x44, 0xCC, 0x66, 0x88),
        PolarPreviewRing = new RGBAColor32(0x88, 0xFF, 0xAA, 0xEE),
        PolarAxis = new RGBAColor32(0xFF, 0x44, 0x44, 0xFF),             // red
        PolarCorrection = new RGBAColor32(0xFF, 0xFF, 0x55, 0xFF),       // yellow
        PolarMeridian = new RGBAColor32(0x66, 0xCC, 0xFF, 0x99),         // faint cyan
    };

    /// <summary>The atlas at night, out of <see cref="GuiTheme.NightPalette"/>'s roles: no blue anywhere, and the hue a thing has by day told by its place in the warm band.</summary>
    public static SkyMapColors Night { get; } = OfNight(GuiTheme.NightPalette);

    private static SkyMapColors OfNight(UiPalette night)
    {
        var black = new RGBAColor32(0x00, 0x00, 0x00, 0xFF);
        return new SkyMapColors
        {
            // Black under the stars, and by day as light as leaves the dimmest word readable (3.4:1), so the steps still tell which twilight it is.
            Sky = new SkyRamp(
                Night: black,
                Astronomical: GuiTheme.Mix(black, night.Info, 0.02f),
                Nautical: GuiTheme.Mix(black, night.Info, 0.04f),
                Civil: GuiTheme.Mix(black, night.Info, 0.06f),
                GoldenHour: GuiTheme.Mix(black, night.Info, 0.08f),
                Daylight: GuiTheme.Mix(black, night.Info, 0.10f)),
            Loading = black,
            Tint = night.Accent,

            GridLine = night.AccentAlt.WithAlpha(0x90),
            AltAzLine = night.Warn.WithAlpha(0x50),
            Meridian = night.Accent.WithAlpha(0x90),
            Ecliptic = night.Focus.WithAlpha(0x70),
            ConstellationBoundary = night.Error.WithAlpha(0x50),
            ConstellationFigure = night.BodyText.WithAlpha(0x90),
            Horizon = night.AccentAlt,
            SensorFrame = night.Error.WithAlpha(0xDD),
            Crosshair = night.BodyText.WithAlpha(0x70),

            // The dimmest ink that is read on black (3.7:1), so whole, where the day's two let the sky through.
            GridLabel = night.DimText,
            ConstellationName = night.DimText,
            PlanetName = night.BodyText,
            Comet = night.Warn,
            CometName = night.BodyText,
            Shower = night.Accent,
            ShowerName = night.BodyText,
            CelestialPole = night.BodyText.WithAlpha(0xE0),
            Zenith = night.BodyText.WithAlpha(0xE0),
            Cardinal = night.BodyText,
            North = night.Accent,

            // Five hues the band has room for: a planetary nebula shares the red with the other nebulae that shine.
            Galaxy = night.Accent,
            Cluster = night.Focus,
            PlanetaryNebula = night.Error,
            DarkNebula = night.DimText,
            Star = night.BodyText,
            Nebula = night.Error,
            // Fainter than its own colour, a name in red or in the text's would be under what is read (2.9:1).
            FurtherLines = night.DimText,
            NamesFadeWithTheirMarkers = false,

            PinnedHalo = night.Accent.WithAlpha(0x50),
            PinnedMarker = night.Accent,
            Selection = night.Focus,
            Hover = night.Focus.WithAlpha(0x30),
            BodyPath = night.Warn,
            PathEvent = night.Focus,

            SlewingOrActive = night.Warn,
            TrackingOrScheduled = night.Success,
            MountIdle = night.DimText,

            StripBg = night.PanelBg,
            StripText = night.BodyText,
            ShiftedTime = night.Accent,
            // What is on in the accent, as everything chosen is, and what is off in the dim ink.
            LayerPanel = new PaletteColors(
                PanelBg: night.PanelBg.WithAlpha(0x9C),
                GripBg: night.HeaderBg.WithAlpha(0xB4),
                TitleInk: night.BodyText,
                CountInk: night.Accent,
                RowOnBg: night.Selection.WithAlpha(0xDC),
                RowOffBg: night.PanelBg.WithAlpha(0xA0),
                RowHoverBg: night.ControlFillHover.WithAlpha(0xE6),
                KeyChipBg: night.HeaderBg.WithAlpha(0xC8),
                OnInk: night.Accent,
                OffInk: night.DimText,
                DisabledInk: night.AccentAlt),

            SearchBackdrop = black.WithAlpha(0x80),
            SearchBg = night.PanelBg,
            SearchBorder = night.SeparatorStrong,
            SearchHeaderBg = night.HeaderBg,
            SearchText = night.BodyText,
            SearchDimText = night.DimText,
            SearchChosenBg = night.Selection,
            SearchChosenText = night.Accent,

            ChartAxis = night.Separator,
            ChartLine = night.Accent,
            ChartNow = night.BodyText,
            ChartLabel = night.BodyText,

            PhotoGridLabel = night.BodyText,
            // Two warm colours apart in hue as far as the band goes: the shapes, a ring and ticks, say which is which.
            FoundStar = new RGBAColor32(0xFF, 0x48, 0x00, 0xFF),
            CatalogueStar = new RGBAColor32(0xC8, 0xA0, 0x00, 0xFF),

            PolarTruePole = night.DimText,
            PolarRefractedPole = new RGBAColor32(0x90, 0xAC, 0x00, 0xFF),
            // Whole, where the day's lets the picture through: its arcminutes are words, and half of this olive is not read.
            PolarRing = new RGBAColor32(0x68, 0x7C, 0x00, 0xFF),
            PolarPreviewRing = new RGBAColor32(0x90, 0xAC, 0x00, 0xEE),
            PolarAxis = night.Error,
            PolarCorrection = night.Focus,
            PolarMeridian = night.DimText,
        };
    }
}

/// <summary>
/// The colours of the sky by how high the Sun is, in the planner's civil / nautical / astronomical twilight zones: smooth bands, not a gradient, so the picture
/// is not re-tinted on every frame.
/// </summary>
/// <param name="Night">The Sun below -18 degrees, or nobody knows where it is.</param>
/// <param name="Astronomical">From -18 to -12.</param>
/// <param name="Nautical">From -12 to -6.</param>
/// <param name="Civil">From -6 to the horizon.</param>
/// <param name="GoldenHour">The first five degrees above it.</param>
/// <param name="Daylight">Above those.</param>
public readonly record struct SkyRamp(
    RGBAColor32 Night, RGBAColor32 Astronomical, RGBAColor32 Nautical, RGBAColor32 Civil, RGBAColor32 GoldenHour, RGBAColor32 Daylight)
{
    /// <summary>The sky while the Sun is at an altitude in degrees; <see cref="double.NaN"/> (no site) gets the dark-night default.</summary>
    public RGBAColor32 At(double sunAltDeg) => sunAltDeg switch
    {
        double.NaN or < -18.0 => Night,
        < -12.0 => Astronomical,
        < -6.0 => Nautical,
        < 0.0 => Civil,
        < 5.0 => GoldenHour,
        _ => Daylight,
    };
}

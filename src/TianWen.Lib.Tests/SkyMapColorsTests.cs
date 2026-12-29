using System;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Sequencing.PolarAlignment;
using TianWen.UI.Abstractions;
using TianWen.UI.Abstractions.Overlays;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The sky atlas's one table of colours (<see cref="SkyMapColors"/>): the night's column has no blue in it and no word that is not read, the day's is the one the
/// atlas always had, and no file of the atlas states a colour of its own. What reaches the screen is asked in <see cref="WireframeSweepTests"/> (the panels) and in
/// the GPU project's <c>SkyMapNightGpuTests</c> (what the shaders draw).
/// </summary>
public class SkyMapColorsTests
{
    /// <summary>What a word needs at night (<see cref="GuiTheme.WordContrast"/>, which answers for the theme in force).</summary>
    private const float ReadAtNight = 3.4f;

    private static readonly double[] SunAltitudes = [double.NaN, -30, -15, -9, -3, 2, 40];

    private static readonly Regex PrintedColor = new(@"(\w+) = RGBAColor32 \{ Red = \d+, Green = \d+, Blue = (\d+),", RegexOptions.NonBacktracking);

    /// <summary>The blue of every colour a record holds, by the member that holds it, read off what the record prints: a member that is new is among them.</summary>
    internal static (string Member, int Blue)[] BlueIn(object colors)
        => [.. PrintedColor.Matches(colors.ToString() ?? "").Select(static m => (m.Groups[1].Value, int.Parse(m.Groups[2].ValueSpan, CultureInfo.InvariantCulture)))];

    [Fact]
    public void TheNightsColumnHasNoBlue()
    {
        BlueIn(SkyMapColors.Day).Count(static c => c.Blue != 0).ShouldBeGreaterThan(50, "what reads the night's column sees the blue in the day's");

        var night = BlueIn(SkyMapColors.Night);
        night.Length.ShouldBeGreaterThan(60, "the table printed its colours, those of the sky and of the layer panel with them");
        night.Where(static c => c.Blue != 0).ShouldBeEmpty();
    }

    /// <summary>The sky at night is lighter while the Sun is near, and every word on it has to be read on the lightest as well.</summary>
    [Fact]
    public void EveryWordOnTheSkyIsReadOnEverySkyOfTheNight()
    {
        var night = SkyMapColors.Night;
        (string Word, RGBAColor32? Ink)[] words =
        [
            (nameof(night.GridLabel), night.GridLabel), (nameof(night.ConstellationName), night.ConstellationName), (nameof(night.PlanetName), night.PlanetName),
            (nameof(night.CometName), night.CometName), (nameof(night.ShowerName), night.ShowerName), (nameof(night.CelestialPole), night.CelestialPole),
            (nameof(night.Zenith), night.Zenith), (nameof(night.Cardinal), night.Cardinal), (nameof(night.North), night.North), (nameof(night.Galaxy), night.Galaxy),
            (nameof(night.Cluster), night.Cluster), (nameof(night.PlanetaryNebula), night.PlanetaryNebula), (nameof(night.DarkNebula), night.DarkNebula),
            (nameof(night.Star), night.Star), (nameof(night.Nebula), night.Nebula), (nameof(night.FurtherLines), night.FurtherLines),
            (nameof(night.PinnedMarker), night.PinnedMarker), (nameof(night.PathEvent), night.PathEvent),
            // Written under the mount's reticle, a slew's target and a scheduled target.
            (nameof(night.SlewingOrActive), night.SlewingOrActive), (nameof(night.TrackingOrScheduled), night.TrackingOrScheduled),
            (nameof(night.MountIdle), night.MountIdle),
            // Written beside a cross, a ring or a line of a polar alignment.
            (nameof(night.PolarTruePole), night.PolarTruePole), (nameof(night.PolarRefractedPole), night.PolarRefractedPole), (nameof(night.PolarRing), night.PolarRing),
            (nameof(night.PolarPreviewRing), night.PolarPreviewRing), (nameof(night.PolarAxis), night.PolarAxis), (nameof(night.PolarMeridian), night.PolarMeridian),
        ];

        words.Where(static w => w.Ink is null).ShouldBeEmpty("each of these has a colour of its own at night");
        words.SelectMany(w => SunAltitudes.Select(sun => (w.Word, Sun: sun, Contrast: w.Ink is { } ink ? ContrastOver(night.Sky.At(sun), ink) : 0f)))
            .Where(static r => r.Contrast < ReadAtNight).ShouldBeEmpty();
    }

    /// <summary>A wide view fades the markers down to 0.55 of themselves (<c>VkSkyMapTab</c> and the shared tab): a name has to be read there as well.</summary>
    [Fact]
    public void EveryNameOfAnObjectIsReadAtTheWidestViewAtNight()
    {
        var night = SkyMapColors.Night;
        ObjectType[] kinds = [ObjectType.Galaxy, ObjectType.OpenCluster, ObjectType.PlanetaryNeb, ObjectType.DarkNeb, ObjectType.Star, ObjectType.HIIReg];

        var names = from kind in kinds
                    from line in new[] { 0, 1 }
                    from sun in SunAltitudes
                    select (Kind: kind, Line: line, Sun: sun,
                        Contrast: ContrastOver(night.Sky.At(sun), night.NameOf(kind, isPinned: false, line, night.NameAlpha(0.55f))));

        names.Where(static r => r.Contrast < ReadAtNight).ShouldBeEmpty();
        SkyMapColors.Day.NameAlpha(0.55f).ShouldBe(0.55f, "by day a name fades with its marker");
    }

    /// <summary>The coordinate line under the mount's name is drawn at 80 % by day (<c>VkSkyMapTab</c>), which an idle mount's grey has no room for at night.</summary>
    [Fact]
    public void TheMountsCoordinatesAreReadAtNight()
    {
        var night = SkyMapColors.Night;
        RGBAColor32[] inks = [night.SlewingOrActive, night.TrackingOrScheduled, night.MountIdle];

        var lines = from ink in inks
                    from sun in SunAltitudes
                    select ContrastOver(night.Sky.At(sun), ink.WithAlpha((byte)(ink.Alpha * night.NameAlpha(0.8f))));

        lines.Where(static contrast => contrast < ReadAtNight).ShouldBeEmpty();
    }

    [Fact]
    public void EveryWordOnAPanelIsReadThereAtNight()
    {
        var night = SkyMapColors.Night;
        var layers = night.LayerPanel;
        var sky = night.Sky.At(40);
        (string Word, RGBAColor32 Ink, RGBAColor32 Ground)[] words =
        [
            (nameof(night.StripText), night.StripText, night.StripBg), (nameof(night.ShiftedTime), night.ShiftedTime, night.StripBg),
            (nameof(night.SearchText), night.SearchText, night.SearchHeaderBg), (nameof(night.SearchDimText), night.SearchDimText, night.SearchBg),
            (nameof(night.SearchChosenText), night.SearchChosenText, night.SearchChosenBg), (nameof(night.ChartLabel), night.ChartLabel, night.StripBg),
            // The layer panel lets the sky through.
            (nameof(layers.TitleInk), layers.TitleInk, Over(sky, layers.GripBg)), (nameof(layers.CountInk), layers.CountInk, Over(sky, layers.GripBg)),
            (nameof(layers.OnInk), layers.OnInk, Over(sky, layers.RowOnBg)), (nameof(layers.OffInk), layers.OffInk, Over(sky, layers.RowOffBg)),
        ];

        words.Select(static w => (w.Word, Contrast: ContrastOver(w.Ground, w.Ink))).Where(static r => r.Contrast < ReadAtNight).ShouldBeEmpty();
    }

    /// <summary>What <paramref name="color"/> gives over <paramref name="ground"/>, which shows through a translucent one.</summary>
    private static RGBAColor32 Over(RGBAColor32 ground, RGBAColor32 color) => RGBAColor32.Mix(ground, color with { Alpha = 0xFF }, color.AlphaF) with { Alpha = 0xFF };

    private static float ContrastOver(RGBAColor32 ground, RGBAColor32 ink) => RGBAColor32.ContrastRatio(Over(ground, ink), ground);

    /// <summary>The colours the atlas and the viewer have always marked an object's kind with.</summary>
    [Theory]
    [InlineData(ObjectType.Galaxy, 0x00, 0xCC, 0xCC)]
    [InlineData(ObjectType.PairG, 0x00, 0xCC, 0xCC)]
    [InlineData(ObjectType.GroupG, 0x00, 0xCC, 0xCC)]
    [InlineData(ObjectType.OpenCluster, 0xFF, 0xCC, 0x00)]
    [InlineData(ObjectType.GlobCluster, 0xFF, 0xCC, 0x00)]
    [InlineData(ObjectType.Association, 0xFF, 0xCC, 0x00)]
    [InlineData(ObjectType.Star, 0xFF, 0xFF, 0xFF)]
    [InlineData(ObjectType.DoubleStar, 0xFF, 0xFF, 0xFF)]
    [InlineData(ObjectType.Mira, 0xFF, 0xFF, 0xFF)]
    [InlineData(ObjectType.PlanetaryNeb, 0x99, 0x4D, 0xFF)]
    [InlineData(ObjectType.DarkNeb, 0x99, 0x99, 0x99)]
    [InlineData(ObjectType.EmObj, 0xFF, 0x66, 0x40)]
    [InlineData(ObjectType.HIIReg, 0xFF, 0x66, 0x40)]
    public void ByDayAKindOfObjectHasTheHueItAlwaysHad(ObjectType kind, byte red, byte green, byte blue)
        => SkyMapColors.Day.Of(kind).ShouldBe(new RGBAColor32(red, green, blue, 0xFF));

    /// <summary>The night has room for five hues: a planetary nebula shares the red with the other nebulae that shine, and no other two kinds share one.</summary>
    [Fact]
    public void AtNightTheKindsOfObjectAreStillToldApart()
    {
        var night = SkyMapColors.Night;
        night.PlanetaryNebula.ShouldBe(night.Nebula);
        RGBAColor32[] kinds = [night.Galaxy, night.Cluster, night.Star, night.DarkNebula, night.Nebula];
        kinds.ShouldBeUnique();
    }

    /// <summary>
    /// The second line of a name is quieter than its first: the same colour fainter by day, and at night, where the red and the text's own would then be under what is
    /// read, the dim ink whole. What is pinned has the pin's colour whatever its kind.
    /// </summary>
    [Fact]
    public void TheFurtherLinesOfANameAreQuieterThanItsFirst()
    {
        var (day, night) = (SkyMapColors.Day, SkyMapColors.Night);

        day.NameOf(ObjectType.Galaxy, isPinned: false, line: 0, alpha: 1f).ShouldBe(day.Galaxy);
        day.NameOf(ObjectType.Galaxy, isPinned: false, line: 1, alpha: 1f).ShouldBe(day.Of(ObjectType.Galaxy, isPinned: false, alpha: SkyMapColors.FurtherLinesFade));
        day.NameOf(ObjectType.Galaxy, isPinned: true, line: 0, alpha: 1f).ShouldBe(day.PinnedMarker);

        night.NameOf(ObjectType.HIIReg, isPinned: false, line: 0, alpha: 1f).ShouldBe(night.Nebula);
        night.FurtherLines.ShouldBe(night.NameOf(ObjectType.HIIReg, isPinned: false, line: 1, alpha: 1f));
        night.NameOf(ObjectType.HIIReg, isPinned: true, line: 0, alpha: 1f).ShouldBe(night.PinnedMarker);
    }

    /// <summary>Each twilight has a sky of its own, in both columns, and where nobody knows how high the Sun is it is the night's.</summary>
    [Fact]
    public void TheSkyTellsWhichTwilightItIs()
    {
        foreach (var sky in new[] { SkyMapColors.Day.Sky, SkyMapColors.Night.Sky })
        {
            SunAltitudes.Skip(1).Select(sky.At).ShouldBeUnique();
            sky.At(double.NaN).ShouldBe(sky.Night);
        }

        SunAltitudes.Skip(1).Select(static sun => SkyMapColors.Night.Sky.At(sun).RelativeLuminance).ShouldBeInOrder();
    }

    /// <summary>
    /// The crosses and the arrow of a polar alignment stand close together once it is nearly done, and what each is has to be seen in the dark: where the axis is, where
    /// it has to go, and which way to turn. The names beside two of them are small.
    /// </summary>
    [Fact]
    public void AtNightTheMarksOfAPolarAlignmentAreToldApart()
    {
        var night = SkyMapColors.Night;
        RGBAColor32[] marks = [night.PolarTruePole, night.PolarRefractedPole, night.PolarAxis, night.PolarCorrection];
        marks.SelectMany((a, i) => marks.Skip(i + 1).Select(b => ColorDistance.Between(a, b))).Min().ShouldBeGreaterThan(13);
        foreach (var mark in marks.Where(mark => mark != night.PolarRefractedPole))
        {
            ColorDistance.Between(mark, night.PolarRefractedPole).ShouldBeGreaterThan(20, $"{mark} beside where the axis has to go");
        }
    }

    // A colour written out in numbers: new RGBAColor32(0x30, 0x60, 0xA0, 0xB0), new(48, 96, 160), RGBAColor32.FromFloat(0.2f, 0.4f, 0.6f, 1f).
    private static readonly Regex WrittenColor = new(
        @"\bnew(\s+RGBAColor32)?\s*\(\s*(0x[0-9A-Fa-f]+|\d+)\s*,\s*(0x[0-9A-Fa-f]+|\d+)\s*,\s*(0x[0-9A-Fa-f]+|\d+)\b|\bFromFloat\(\s*[\d.]+f?\s*,\s*[\d.]+f?\s*,\s*[\d.]+f?\b",
        RegexOptions.NonBacktracking);

    /// <summary>White that a texture is multiplied with is no colour of the chart: the texture keeps its own.</summary>
    private const string AsItIs = "FromFloat(1f, 1f, 1f";

    internal static string[] FindWrittenColors(string path, string code)
        => [.. WrittenColor.Matches(code).Where(static m => m.Value != AsItIs).Select(m => $"{path}:{code.AsSpan(0, m.Index).Count('\n') + 1}")];

    // What the atlas is drawn by: the shared tab and its geometry, what the FITS viewer shares of it and lays over a picture, and the two hosts that draw it on a GPU.
    // The bodies' own colours (SkyMapRenderer) are a planet's.
    private static bool IsOfTheAtlas(string path)
        => (path.StartsWith("TianWen.UI.Abstractions/SkyMap", StringComparison.Ordinal) && path is not ("TianWen.UI.Abstractions/SkyMapColors.cs" or "TianWen.UI.Abstractions/SkyMapRenderer.cs"))
            || path.StartsWith("TianWen.UI.Abstractions/Overlays/", StringComparison.Ordinal)
            || path is "TianWen.UI.Abstractions/ImageRendererBase.Overlays.cs" or "TianWen.UI.Abstractions/ImageRendererBase.StarMarks.cs"
                or "TianWen.UI.Shared/VkSkyMapTab.cs" or "TianWen.UI.Shared/VkSkyMapPipeline.cs" or "TianWen.UI.Web/SkyMap/WebSkyMapTab.cs" or "TianWen.UI.Web/SkyMap/WebGlSkyMapPipeline.cs";

    /// <summary>A colour in a file of the atlas is one the night does not know of: while each stated its own, the night view of the atlas had twenty-odd in blue, green and white.</summary>
    [Fact]
    [Trait("Category", "Invariant")]
    public void NoFileOfTheAtlasStatesAColour()
    {
        if (NoWallClockDeadlineTests.FindSourceRoot() is not { } root)
        {
            Assert.Skip("the source tree is not beside the test output");
            return;
        }

        var all = GlyphTintSourceTests.Sources(root);
        FindWrittenColors("the table", all.Single(static s => s.Path == "TianWen.UI.Abstractions/SkyMapColors.cs").Code).Length.ShouldBeGreaterThan(50, "the table's own colours are seen");

        var atlas = all.Where(static s => IsOfTheAtlas(s.Path)).ToArray();
        atlas.Length.ShouldBeGreaterThan(25, "the atlas's files were found");
        atlas.SelectMany(static s => FindWrittenColors(s.Path, s.Code)).ShouldBeEmpty("give the colour a name and both its columns in SkyMapColors, and draw with SkyMapColors.Current");
    }

    [Fact]
    [Trait("Category", "Invariant")]
    public void TheMatcherSeesItsFault()
    {
        FindWrittenColors("X.cs", "\nstatic readonly RGBAColor32 A = new(0x30, 0x60, 0xA0, 0xB0);").ShouldBe(["X.cs:2"]);
        FindWrittenColors("X.cs", "var a = new RGBAColor32(48, 96, 160);").ShouldBe(["X.cs:1"]);
        FindWrittenColors("X.cs", "var a = RGBAColor32.FromFloat(0.2f, 0.4f, 0.6f, alpha);").ShouldBe(["X.cs:1"]);
        FindWrittenColors("X.cs", "var a = RGBAColor32.FromFloat(1f, 1f, 1f, alpha);").ShouldBeEmpty();
        FindWrittenColors("X.cs", "var a = new List<float>(2048); var b = new(0, VkFormat.R32G32B32Sfloat, 0); var c = new RGBAColor32(r, g, b, 0xFF);").ShouldBeEmpty();
    }
}

/// <summary>What follows the theme in force. Apart from <see cref="SkyMapColorsTests"/>, because it switches the theme of the whole process.</summary>
[Collection(ThemeCollection.Name)]
public class SkyMapColorsThemeTests
{
    private static void InTheTheme(UiThemeState state, Action check)
    {
        try
        {
            GuiTheme.Apply(state, desktopIsDark: true);
            check();
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    /// <summary>A star chart is dark in every theme, so Light has the day's column as well.</summary>
    [Theory]
    [InlineData(UiThemeState.Light, false)]
    [InlineData(UiThemeState.Dark, false)]
    [InlineData(UiThemeState.Night, true)]
    public void OnlyNightHasTheNightsColumn(UiThemeState state, bool isNight)
        => InTheTheme(state, () => SkyMapColors.Current.ShouldBeSameAs(isNight ? SkyMapColors.Night : SkyMapColors.Day));

    /// <summary>The two that are not in a column, since part of them is the theme's to say.</summary>
    [Fact]
    public void TheObjectPanelAndTheFrameInForceHaveNoBlueAtNight()
        => InTheTheme(UiThemeState.Night, static () =>
        {
            SkyMapColorsTests.BlueIn(SkyMapColors.ObjectPanel).Length.ShouldBeGreaterThan(9);
            SkyMapColorsTests.BlueIn(SkyMapColors.ObjectPanel).Where(static c => c.Blue != 0).ShouldBeEmpty();
            SkyMapColorsTests.BlueIn(SkyMapColors.ChosenFrame).Length.ShouldBeGreaterThan(2);
            SkyMapColorsTests.BlueIn(SkyMapColors.ChosenFrame).Where(static c => c.Blue != 0).ShouldBeEmpty();
        });

    /// <summary>A polar alignment is done in the dark: what is drawn over the camera's picture is in the night's colours from the first frame after F12.</summary>
    [Fact]
    public void APolarAlignmentIsDrawnInTheNightsColours()
        => InTheTheme(UiThemeState.Night, static () =>
        {
            var overlay = new PolarOverlay(TruePoleRaHours: 0, TruePoleDecDeg: -90, RefractedPoleRaHours: 0, RefractedPoleDecDeg: -89.95, AxisRaHours: 6, AxisDecDeg: -89,
                RingRadiiArcmin: [5f, 30f], AzErrorArcmin: 2, AltErrorArcmin: 3, Hemisphere: Hemisphere.South, CorrectionArrow: new PolarCorrectionArrow(1, -89, 2, -89.5), LSTHours: 4);
            foreach (var annotation in new[] { PolarAnnotationBuilder.Build(overlay), PolarAnnotationBuilder.BuildJ2000PolePreview(centerDecDeg: -88) })
            {
                RGBAColor32[] colors = [.. annotation.Markers.Select(static m => m.Color), .. annotation.Rings.Select(static r => r.Color), .. annotation.Arrows.Select(static a => a.Color)];
                colors.Length.ShouldBeGreaterThan(1);
                colors.ShouldAllBe(static c => c.Blue == 0);
            }
        });

    private static (Vector3 Tint, int TintsStars) BlockOf(SkyMapState state)
    {
        Span<byte> block = stackalloc byte[SkyMapUbo.Size];
        SkyMapUbo.Write(block, state, viewportWidth: 800, viewportHeight: 600, offsetX: 0, offsetY: 0, site: default);
        return (MemoryMarshal.Read<Vector3>(block[112..]), MemoryMarshal.Read<int>(block[132..]));
    }

    /// <summary>
    /// What the shaders are told: by day nothing, at night the one hue of what glows, and on the map never to tint the stars. The solar system's backdrop brings its
    /// own hue and has its stars in it, whatever the theme.
    /// </summary>
    [Fact]
    public void TheShadersAreGivenTheHueOfWhatGlowsAndLeaveTheStarsTheirs()
    {
        var map = new SkyMapState();
        var backdrop = new SkyMapState { Backdrop = new SkyOrreryBackdrop(Matrix4x4.Identity, 500, (0f, 0f, 1f), 90, 60, 0.6f, 0.35f, new RGBAColor32(0xFF, 0x00, 0x33, 0xFF)) };
        var its = (new Vector3(1f, 0f, 0.2f), 1);

        InTheTheme(UiThemeState.Dark, () =>
        {
            BlockOf(map).ShouldBe((Vector3.Zero, 0));
            BlockOf(backdrop).ShouldBe(its);
        });
        InTheTheme(UiThemeState.Night, () =>
        {
            var accent = GuiTheme.NightPalette.Accent;
            BlockOf(map).ShouldBe((new Vector3(accent.RedF, accent.GreenF, accent.BlueF), 0));
            BlockOf(backdrop).ShouldBe(its);
        });
    }

    /// <summary>The names on a map as wide as it goes: whole at night, where the markers have faded, and faded with them by day.</summary>
    [Fact]
    public async Task AtTheWidestViewANameKeepsItsWholeAlphaAtNight()
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        using var renderer = new TextCapturingRenderer(1200, 800);
        var tab = new SkyMapPinnedHaloTests.HaloTestSkyMapTab(renderer) { FontPath = AppFace.Text };
        var state = new PlannerState
        {
            ObjectDb = db,
            SiteLatitude = 48.0,
            SiteLongitude = 11.0,
            SiteTimeZone = TimeSpan.FromHours(1),
            PlanningDate = new DateTimeOffset(2026, 4, 15, 0, 0, 0, TimeSpan.FromHours(1)),
        };
        var time = new FakeTimeProviderWrapper(state.PlanningDate.Value);
        var content = new RectF32(0, 0, renderer.Width, renderer.Height);
        tab.Render(state, content, time);
        tab.State.FieldOfViewDeg = 180.0;
        tab.State.ShowObjectOverlay = true;
        tab.State.ShowGrid = false;
        tab.State.ShowLayerPalette = false;

        // The names of nebulae, clusters and galaxies, in the colours of their kinds: a map this wide names ten objects, half of them stars, whose
        // colour other words have too. The first frame of a view places no name.
        RGBAColor32[] NamesDrawn(SkyMapColors colors)
        {
            tab.Render(state, content, time);
            renderer.Inks.Clear();
            tab.Render(state, content, time);
            return [.. renderer.Inks.Select(static i => i.Color).Where(c => new[] { colors.Nebula, colors.Cluster, colors.Galaxy }.Any(k => c with { Alpha = 0xFF } == k))];
        }

        var byDay = NamesDrawn(SkyMapColors.Day);
        byDay.ShouldNotBeEmpty();
        byDay.ShouldAllBe(static c => c.Alpha < 0xFF, "by day a name fades with its marker");

        InTheTheme(UiThemeState.Night, () =>
        {
            var atNight = NamesDrawn(SkyMapColors.Night);
            atNight.ShouldNotBeEmpty();
            atNight.ShouldAllBe(static c => c.Alpha == 0xFF);
        });
    }

    /// <summary>
    /// F12 colours what is on the map, and does not look the objects up again to do it: a marker that was gathered by day keeps what KIND of object it is, not its
    /// colour. While it kept the colour, a pinned target went on in the day's orange until the view had moved far enough.
    /// </summary>
    [Fact]
    public async Task F12ColoursTheMarkersThatWereGatheredByDay()
    {
        using var renderer = new SkyMapPinnedHaloTests.RingCapturingRenderer(800, 800);
        var (tab, render) = await SkyMapPinnedHaloTests.LookAtThePinnedNeedleAsync(renderer);
        render();
        var gathers = tab.PrimOverlayGathers;
        gathers.ShouldBeGreaterThan(0, "the pinned galaxy was gathered");
        renderer.Rings.ShouldContain(static r => SkyMapPinnedHaloTests.IsMarker(r.Color, SkyMapColors.Day));

        InTheTheme(UiThemeState.Night, () =>
        {
            render();
            renderer.Rings.ShouldNotBeEmpty("the galaxy's ring and its halo are drawn at night too");
            renderer.Rings.ShouldAllBe(static r => SkyMapPinnedHaloTests.IsMarker(r.Color, SkyMapColors.Night));
            tab.PrimOverlayGathers.ShouldBe(gathers);
        });
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Png;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Weather;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Imaging.Stacking;
using TwilightPeriod = TianWen.Lib.Sequencing.TwilightPeriod;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Where tianwen draws colour emoji, Night recolours them in the night hue (#2848, SharpAstro/.github#35): the palette states a
/// <c>ColorGlyphTint</c> (ContentBg up to Accent) and the frame hands it to the renderer through <c>UsePalette</c>. Painted on the
/// CPU surface at two widths and two display scales, for the window's chrome (every tab icon, each Live Session icon, the status
/// bar), the planner's altitude chart (weather band; its moon phase is an emoji by day alone) and the viewer's file list (grade marks):
/// <list type="bullet">
/// <item>Night AFTER: every pixel the emoji change holds no blue and lies on the ContentBg to Accent ramp.</item>
/// <item>Night BEFORE (the same palette with no tint, today's look): the same cells DO hold blue, so the test is seen to catch the fault.</item>
/// <item>Light and Dark: a paint after <c>UsePalette</c> equals a paint without it, byte for byte.</item>
/// </list>
/// </summary>
/// <remarks>
/// The emoji cells are not hand-measured: a scene is painted twice under the same palette, with the emoji face and without it, and
/// the pixels that differ are the emoji (and what they sit over). With <c>TIANWEN_KEEP_TEST_OUTPUT=1</c> each capture is written as
/// a PNG, Night before and after side by side, plus Light and Dark. In the Theme collection because it applies the process-wide theme.
/// </remarks>
[Collection(ThemeCollection.Name)]
public sealed class NightGlyphTintCaptureTests
{
    private const uint ChromeH = 1000;
    private const uint ChartH = 600;

    // Night's emoji pixels are asserted on the ramp within this many levels (of 255) of the line from ContentBg to Accent.
    // Measured: a glyph's edge blends with the dark ground, which bends the ramp by up to 17 levels in the green channel.
    private const int RampTolerance = 20;

    // A pixel is "strong" (inside a glyph, not an antialiased edge blended with its ground) from this red level up.
    private const int StrongRed = 128;

    public static TheoryData<uint, float> Windows => new()
    {
        { 1280u, 1f },
        { 2000u, 1f },
        { 1280u, 1.5f },
        { 2000u, 1.5f },
    };

    private delegate void Scene(RgbaImageRenderer renderer, string? emojiFace, float dpi);

    private sealed record Surface(string Name, uint Height, Func<uint, Scene> Make, bool WholeFrameHasNoBlue);

    private static readonly (string Name, bool Running, LiveSessionMode Mode)[] SessionIcons =
    [
        ("idle", false, LiveSessionMode.Preview),
        ("running", true, LiveSessionMode.Preview),
        ("polar", false, LiveSessionMode.PolarAlign),
        ("planetary", false, LiveSessionMode.Planetary),
        ("flats", false, LiveSessionMode.Flats),
    ];

    private static Scene ChromeScene(bool running, LiveSessionMode mode, uint width) => (renderer, emoji, dpi) =>
    {
        var font = AppFace.Text;
        var face = emoji ?? string.Empty;
        var chrome = new GuiWindowChrome<RgbaImage>(renderer) { FontPath = font, DpiScale = dpi, EmojiFontPath = face };
        chrome.Sidebar.FontPath = font;
        chrome.Sidebar.DpiScale = dpi;
        chrome.Sidebar.EmojiFontPath = face;
        chrome.NavigationStrip.FontPath = font;
        chrome.NavigationStrip.DpiScale = dpi;
        chrome.NavigationStrip.EmojiFontPath = face;

        var appState = new GuiAppState
        {
            ActiveProfile = new Profile(Guid.NewGuid(), "Test", ProfileData.Empty),
            StatusMessage = "Found 3 devices",
        };
        var local = new LiveSessionState { IsRunning = running, Mode = mode };
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 9, 19, 17, 0, 0, TimeSpan.Zero));
        chrome.Render(appState, new PlannerState(), clock, local, local,
            new EquipmentTabState(), new SessionTabState(), new SkyMapState(), width, ChromeH);
    };

    private static readonly DateTimeOffset NightStart = new(2026, 6, 21, 22, 0, 0, TimeSpan.FromHours(2));
    private static readonly DateTimeOffset NightEnd = new(2026, 6, 22, 4, 0, 0, TimeSpan.FromHours(2));

    private static PlannerState ChartState()
    {
        // Hours from the afternoon (sun) to the small hours, one of each weather the band draws, the night ones with the moon behind.
        (double Cloud, double Rain, int Code)[] hours =
        [
            (0, 0, 0), (30, 0, 2), (60, 0, 3), (95, 0, 3), (95, 1.2, 61), (95, 1.0, 73), (95, 2.0, 95), (40, 0, 45),
            (5, 0, 0), (30, 0, 2), (60, 0, 3), (90, 0, 3),
        ];
        var start = NightStart.AddHours(-4);
        var forecast = hours.Select((h, i) => new HourlyWeatherForecast(start.AddHours(i), h.Cloud, h.Rain, 12, 70, 8, 10, 15, 200, 20000, h.Code)).ToList();
        var moon = Enumerable.Range(0, 13).Select(i => (NightStart.AddHours(i - 2), 10.0 + 40.0 * Math.Sin(Math.PI * i / 12.0))).ToList();
        return new PlannerState
        {
            AstroDark = NightStart,
            AstroTwilight = NightEnd,
            CivilSet = NightStart - TimeSpan.FromMinutes(60),
            NauticalSet = NightStart - TimeSpan.FromMinutes(30),
            NauticalRise = NightEnd + TimeSpan.FromMinutes(30),
            CivilRise = NightEnd + TimeSpan.FromMinutes(60),
            SiteLatitude = -37.8,
            SiteLongitude = 145.0,
            SiteTimeZone = TimeSpan.FromHours(10),
            MinHeightAboveHorizon = 20,
            WeatherForecast = forecast,
            MoonAltitudeProfile = moon,
            MoonPhaseEmoji = "\U0001F314",
            MoonIllumination = 0.8,
            MoonWaxing = true,
        };
    }

    private static Scene ChartScene() => (renderer, emoji, dpi) =>
        AltitudeChartRenderer.Render(renderer, ChartState(), AppFace.Text, null, emoji, dpi);

    private static readonly Surface[] Chromes =
        [.. SessionIcons.Select(s => new Surface("chrome-" + s.Name, ChromeH, w => ChromeScene(s.Running, s.Mode, w), WholeFrameHasNoBlue: true))];

    private static readonly Surface Chart = new("chart", ChartH, _ => ChartScene(), WholeFrameHasNoBlue: false);

    /// <summary>One frame: the theme applied, the palette handed over as a host does (or not), the scene painted.</summary>
    private static byte[] Paint(Surface surface, uint width, float dpi, UiThemeState state, UiPalette? handedOver, bool withEmoji)
    {
        try
        {
            GuiTheme.Apply(state, desktopIsDark: state != UiThemeState.Light);
            using var renderer = new RgbaImageRenderer(width, surface.Height);
            if (handedOver is not null)
            {
                renderer.UsePalette(handedOver);
            }

            surface.Make(width)(renderer, withEmoji ? AppFace.Emoji : null, dpi);
            return [.. renderer.Surface.Pixels];
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    private static readonly string[] FileListNames =
    [
        "light_0001.fits", "BAD_light_0002.fits", "BAD_CLOUD_light_0003.fits", "BAD_STREAKY_light_0004.fits",
        "BAD_DEFOCUSED_light_0005.fits", "BAD_OBSTRUCTION_light_0006.fits", "MAYBE_CLOUD_light_0007.fits", "light_0008.fits",
        DawnName, DuskName,
    ];

    private const string DawnName = "light_0009.fits";
    private const string DuskName = "light_0010.fits";

    /// <summary>Grades for two lights taken in twilight, so their rows carry the sunrise and sunset marks (the emoji says which).</summary>
    private static void RecordTwilightGrades(ViewerE2E e2e)
    {
        var key = new LightGradeKey(64, 64, SensorType.Monochrome, "", "target", 60_000, 1);
        foreach (var (name, period) in new[] { (DawnName, TwilightPeriod.Dawn), (DuskName, TwilightPeriod.Dusk) })
        {
            e2e.State.RecordFrameGrade(Path.Combine(e2e.Folder, name), new LightGrade(key, new FrameMetrics(2f, 2.2f, 0.1f, 100), 50f, Twilight: period));
        }
    }

    /// <summary>The viewer's file list over graded lights, so the marks draw as emoji where a face resolved.</summary>
    private static async Task<byte[]> PaintFileListAsync(uint width, float dpi, UiThemeState state, UiPalette? handedOver, bool withEmoji)
    {
        try
        {
            GuiTheme.Apply(state, desktopIsDark: state != UiThemeState.Light);
            await using var e2e = ViewerE2E.Start(dpi, width, 700);
            e2e.Viewer.EmojiFontPath = withEmoji ? AppFace.Emoji : string.Empty;
            e2e.State.CurrentFolder = e2e.Folder;
            e2e.State.ImageFileNames = [.. FileListNames];
            e2e.State.ShowFileList = true;
            RecordTwilightGrades(e2e);
            if (handedOver is not null)
            {
                e2e.Renderer.UsePalette(handedOver);
            }

            e2e.Frame();
            return e2e.Pixels();
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    /// <summary>
    /// The same viewer painted before and after the palette is handed over. One viewer for both, because its folder is a
    /// random name the file list prints in its header: two viewers would differ by that, not by the palette.
    /// </summary>
    private static async Task<(byte[] Plain, byte[] Handed)> PaintFileListPairAsync(uint width, float dpi, UiThemeState state, UiPalette palette)
    {
        try
        {
            GuiTheme.Apply(state, desktopIsDark: state != UiThemeState.Light);
            await using var e2e = ViewerE2E.Start(dpi, width, 700);
            e2e.Viewer.EmojiFontPath = AppFace.Emoji;
            e2e.State.CurrentFolder = e2e.Folder;
            e2e.State.ImageFileNames = [.. FileListNames];
            e2e.State.ShowFileList = true;
            RecordTwilightGrades(e2e);

            e2e.Frame();
            var plain = e2e.Pixels();
            e2e.Renderer.UsePalette(palette);
            e2e.Frame();
            return (plain, e2e.Pixels());
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    private static UiPalette NightBefore { get; } = GuiTheme.NightPalette with { ColorGlyphTint = null };

    private readonly record struct Cells(int Count, int WithBlue, int Strong, int StrongOffRamp);

    /// <summary>True where the plain paint holds blue within two pixels: the ground there is the host's own fill, not the glyph's.</summary>
    private static bool BlueGroundNear(byte[] without, int width, int index)
    {
        var pixel = index / 4;
        int x = pixel % width, y = pixel / width, height = without.Length / 4 / width;
        for (var dy = -2; dy <= 2; dy++)
        {
            for (var dx = -2; dx <= 2; dx++)
            {
                int nx = x + dx, ny = y + dy;
                if (nx >= 0 && nx < width && ny >= 0 && ny < height && without[(ny * width + nx) * 4 + 2] != 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>The pixels the emoji change touches, and what they hold: blue, and how far each strong one is from the ContentBg to Accent ramp.</summary>
    private static Cells Examine(byte[] withEmoji, byte[] without, int width, bool groundMayHoldBlue)
    {
        withEmoji.Length.ShouldBe(without.Length);
        var accent = GuiTheme.NightPalette.Accent;
        var bg = GuiTheme.NightPalette.ContentBg;
        int count = 0, blue = 0, strong = 0, off = 0;
        for (var i = 0; i + 3 < withEmoji.Length; i += 4)
        {
            if (withEmoji[i] == without[i] && withEmoji[i + 1] == without[i + 1] && withEmoji[i + 2] == without[i + 2])
            {
                continue;
            }

            // A ground that itself holds blue (the weather band's cloud-cover fills) is not the glyph's to answer for:
            // an edge pixel blended over it carries that blue. Those pixels are judged by neither side of the test.
            if (groundMayHoldBlue && BlueGroundNear(without, width, i))
            {
                continue;
            }

            count++;
            byte r = withEmoji[i], g = withEmoji[i + 1], b = withEmoji[i + 2];
            if (b != 0)
            {
                blue++;
            }

            if (r >= StrongRed)
            {
                strong++;
                // The ramp's level t from the red channel, then the other two where the ramp puts them at that level.
                var t = (r - bg.Red) / (double)Math.Max(1, accent.Red - bg.Red);
                var wantG = bg.Green + t * (accent.Green - bg.Green);
                var wantB = bg.Blue + t * (accent.Blue - bg.Blue);
                if (Math.Abs(g - wantG) > RampTolerance || Math.Abs(b - wantB) > RampTolerance)
                {
                    off++;
                }
            }
        }

        return new Cells(count, blue, strong, off);
    }

    private static int BlueIn(byte[] pixels)
    {
        var n = 0;
        for (var i = 2; i < pixels.Length; i += 4)
        {
            n += pixels[i] != 0 ? 1 : 0;
        }

        return n;
    }

    private static void AssertNightAfter(string what, byte[] with, byte[] without, uint width, bool wholeFrame, bool groundMayHoldBlue = false)
    {
        var cells = Examine(with, without, (int)width, groundMayHoldBlue);
        cells.Count.ShouldBeGreaterThan(50, $"{what}: the emoji must draw, or this proves nothing");
        cells.WithBlue.ShouldBe(0, $"{what}: no emoji pixel holds blue under the tint");
        cells.Strong.ShouldBeGreaterThan(20, $"{what}: glyph interiors must be there to judge the ramp");
        cells.StrongOffRamp.ShouldBe(0,
            $"{what}: each strong emoji pixel lies on the ContentBg to Accent ramp (within {RampTolerance}); {cells.StrongOffRamp} of {cells.Strong} do not");
        if (wholeFrame)
        {
            BlueIn(with).ShouldBe(0, $"{what}: every Night role has blue 0, so the whole frame holds none");
        }
    }

    private static void AssertNightBefore(string what, byte[] with, byte[] without, uint width, bool groundMayHoldBlue = false)
    {
        var cells = Examine(with, without, (int)width, groundMayHoldBlue);
        cells.Count.ShouldBeGreaterThan(50, $"{what}: the emoji must draw, or this proves nothing");
        cells.WithBlue.ShouldBeGreaterThan(20, $"{what}: with no tint the same cells DO hold blue (today's look), so this test sees the fault");
    }

    private static void AssertSame(string what, byte[] a, byte[] b)
        => a.AsSpan().SequenceEqual(b).ShouldBeTrue($"{what}: a paint after UsePalette is a paint without it, byte for byte");

    // ---- captures ----

    private static string? _outFolder;

    private static string OutFolder => _outFolder ??= TestOutput.CreateForRun("NightGlyphTint");

    private static void Write(string name, byte[] left, byte[]? right, uint width, uint height)
    {
        if (!TestOutput.KeepRequested)
        {
            return;
        }

        var w = (int)width;
        var h = (int)height;
        byte[] image;
        int outW;
        if (right is null)
        {
            image = left;
            outW = w;
        }
        else
        {
            outW = w * 2 + 8;
            image = new byte[outW * h * 4];
            for (var i = 3; i < image.Length; i += 4)
            {
                image[i] = 255;
            }

            for (var y = 0; y < h; y++)
            {
                Buffer.BlockCopy(left, y * w * 4, image, y * outW * 4, w * 4);
                Buffer.BlockCopy(right, y * w * 4, image, (y * outW + w + 8) * 4, w * 4);
            }
        }

        File.WriteAllBytes(Path.Combine(OutFolder, name + ".png"), PngWriter.Encode(image, outW, h));
    }

    private static string Tag(uint width, float dpi) => $"{width}-dpi{dpi.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    [Theory]
    [MemberData(nameof(Windows))]
    public void TheWindowsChromeIsInTheNightHueAndLightAndDarkAreUnchanged(uint width, float dpi)
    {
        foreach (var surface in Chromes)
        {
            var what = $"{surface.Name} {width} dpi {dpi}";
            var night = Paint(surface, width, dpi, UiThemeState.Night, GuiTheme.NightPalette, withEmoji: true);
            var nightNoEmoji = Paint(surface, width, dpi, UiThemeState.Night, GuiTheme.NightPalette, withEmoji: false);
            AssertNightAfter("Night after, " + what, night, nightNoEmoji, width, surface.WholeFrameHasNoBlue);

            var before = Paint(surface, width, dpi, UiThemeState.Night, NightBefore, withEmoji: true);
            var beforeNoEmoji = Paint(surface, width, dpi, UiThemeState.Night, NightBefore, withEmoji: false);
            AssertNightBefore("Night before, " + what, before, beforeNoEmoji, width);

            Write($"chrome-{surface.Name.Replace("chrome-", "")}-night-before-after-{Tag(width, dpi)}", before, night, width, surface.Height);

            if (surface.Name != "chrome-idle")
            {
                continue;
            }

            foreach (var (state, palette) in new[] { (UiThemeState.Light, GuiTheme.LightPalette), (UiThemeState.Dark, GuiTheme.DarkPalette) })
            {
                var handed = Paint(surface, width, dpi, state, palette, withEmoji: true);
                var plain = Paint(surface, width, dpi, state, null, withEmoji: true);
                AssertSame($"{state}, {what}", handed, plain);
                Write($"chrome-idle-{state.ToString().ToLowerInvariant()}-{Tag(width, dpi)}", handed, null, width, surface.Height);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public void TheAltitudeChartsWeatherAndMoonAreInTheNightHueAndLightAndDarkAreUnchanged(uint width, float dpi)
    {
        var what = $"chart {width} dpi {dpi}";
        var night = Paint(Chart, width, dpi, UiThemeState.Night, GuiTheme.NightPalette, withEmoji: true);
        var nightNoEmoji = Paint(Chart, width, dpi, UiThemeState.Night, GuiTheme.NightPalette, withEmoji: false);
        var before = Paint(Chart, width, dpi, UiThemeState.Night, NightBefore, withEmoji: true);
        var beforeNoEmoji = Paint(Chart, width, dpi, UiThemeState.Night, NightBefore, withEmoji: false);
        Write($"chart-night-before-after-{Tag(width, dpi)}", before, night, width, ChartH);
        Write($"chart-night-without-emoji-{Tag(width, dpi)}", nightNoEmoji, null, width, ChartH);
        AssertNightAfter("Night after, " + what, night, nightNoEmoji, width, Chart.WholeFrameHasNoBlue, groundMayHoldBlue: true);
        AssertNightBefore("Night before, " + what, before, beforeNoEmoji, width, groundMayHoldBlue: true);

        foreach (var (state, palette) in new[] { (UiThemeState.Light, GuiTheme.LightPalette), (UiThemeState.Dark, GuiTheme.DarkPalette) })
        {
            var handed = Paint(Chart, width, dpi, state, palette, withEmoji: true);
            var plain = Paint(Chart, width, dpi, state, null, withEmoji: true);
            AssertSame($"{state}, {what}", handed, plain);
            Write($"chart-{state.ToString().ToLowerInvariant()}-{Tag(width, dpi)}", handed, null, width, ChartH);
        }
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task TheViewersGradeMarksAreInTheNightHueAndLightAndDarkAreUnchanged(uint width, float dpi)
    {
        const uint height = 700;
        var what = $"file list {width} dpi {dpi}";
        var night = await PaintFileListAsync(width, dpi, UiThemeState.Night, GuiTheme.NightPalette, withEmoji: true);
        var nightNoEmoji = await PaintFileListAsync(width, dpi, UiThemeState.Night, GuiTheme.NightPalette, withEmoji: false);
        var before = await PaintFileListAsync(width, dpi, UiThemeState.Night, NightBefore, withEmoji: true);
        var beforeNoEmoji = await PaintFileListAsync(width, dpi, UiThemeState.Night, NightBefore, withEmoji: false);
        Write($"filelist-night-before-after-{Tag(width, dpi)}", before, night, width, height);
        Write($"filelist-night-without-emoji-{Tag(width, dpi)}", nightNoEmoji, null, width, height);
        AssertNightAfter("Night after, " + what, night, nightNoEmoji, width, wholeFrame: false);
        AssertNightBefore("Night before, " + what, before, beforeNoEmoji, width);

        foreach (var (state, palette) in new[] { (UiThemeState.Light, GuiTheme.LightPalette), (UiThemeState.Dark, GuiTheme.DarkPalette) })
        {
            var (plain, handed) = await PaintFileListPairAsync(width, dpi, state, palette);
            AssertSame($"{state}, {what}", handed, plain);
            Write($"filelist-{state.ToString().ToLowerInvariant()}-{Tag(width, dpi)}", handed, null, width, height);
        }
    }

    /// <summary>
    /// Under Night, with an emoji face, the file list asks for its marks in colour (#2848): the night-only stand-in that swapped in
    /// the baked masks is gone, since the tint recolours the emoji. A host with no face still keeps the masks.
    /// </summary>
    [Fact]
    public void UnderNightTheFileListAsksForItsMarksInColour()
    {
        try
        {
            GuiTheme.Apply(UiThemeState.Night, desktopIsDark: true);
            using var renderer = new RgbaImageRenderer(400, 300);
            var surface = new ViewerE2E.Surface(renderer, new SignalBus()) { EmojiFontPath = AppFace.Emoji };
            surface.GradeMarksInColour.ShouldBeTrue();
            surface.EmojiFontPath = string.Empty;
            surface.GradeMarksInColour.ShouldBeFalse("no emoji face keeps the baked masks");
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }
}

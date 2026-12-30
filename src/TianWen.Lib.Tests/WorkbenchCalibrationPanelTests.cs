using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Calibrate's inspection in the frame group panels (#1644), through <see cref="WorkbenchE2E"/> at DPI 1 and 1.5 on the fake clock: the Lights panel says what
/// the lights take and why and what they go without, the Darks and Bias panels say which lights take them or that none does, and the panels are captured
/// in every palette at both sizes with nothing cut silently.
/// </summary>
/// <remarks>In the theme collection: the captures apply a palette, which is process-wide state.</remarks>
[Collection(ThemeCollection.Name)]
public sealed class WorkbenchCalibrationPanelTests : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static OperationCatalog Catalog() => WorkbenchFixtures.CaptureCatalog();

    private static WorkbenchRunner Runner() => new(Catalog());

    // Four lights (the smallest group the stack stacks), three darks of their exposure, three flats and two biases: the flat takes its offset from the bias.
    private async Task<string> ProjectAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = Path.Combine(_folders.Create("capture-").FullName, "night");
        for (var i = 1; i <= 3; i++)
        {
            WorkbenchSettingsEditTests.WriteFrame(capture, $"dark_{i:0000}.fits", FrameType.Dark, 60);
            WorkbenchSettingsEditTests.WriteFrame(capture, $"flat_{i:0000}.fits", FrameType.Flat, 2);
        }

        for (var i = 1; i <= StackCalibration.MinSubGroupFrames; i++)
        {
            WorkbenchSettingsEditTests.WriteFrame(capture, $"light_{i:0000}.fits", FrameType.Light, 60);
        }

        // Two biases: one frame cannot build a master, so a lone bias would be taken by no one.
        WorkbenchSettingsEditTests.WriteFrame(capture, "bias_0001.fits", FrameType.Bias, 0);
        WorkbenchSettingsEditTests.WriteFrame(capture, "bias_0002.fits", FrameType.Bias, 0);
        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        return WorkbenchProjects.WorkdirOf(capture);
    }

    private static async Task<WorkbenchE2E> OpenAsync(float dpi, string workdir, CancellationToken ct, uint width = 1600, uint height = 1000)
    {
        var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), width, height);
        try
        {
            await e2e.OpenProjectAsync(workdir, ct);
            await e2e.PumpUntilAsync(() => e2e.State.Frames is { Groups.IsEmpty: false }, "the capture folder read", ct);
            return e2e;
        }
        catch
        {
            await e2e.DisposeAsync();
            throw;
        }
    }

    private static async Task ShowAsync(WorkbenchE2E e2e, string group, CancellationToken ct)
    {
        e2e.State.Calibration = null;
        e2e.State.CalibrationRefusal = null;
        e2e.Click(e2e.Region("Frames:" + group));
        // The read ends either way: with an inspection, or with a refusal, which fails here at once and says why.
        await e2e.PumpUntilAsync(() => e2e.State is { Calibrating: false } && (e2e.State.Calibration is not null || e2e.State.CalibrationRefusal is not null), "the calibration inspected", ct);
        e2e.State.Calibration.ShouldNotBeNull($"the calibration was refused: {e2e.State.CalibrationRefusal}");
        e2e.State.NeedsRedraw = true;
        e2e.Frame();
    }

    // Says what the panel showed when the words are not there, which Shouldly would cut.
    private static void Has(string text, string words) => text.Contains(words, StringComparison.Ordinal).ShouldBeTrue($"'{words}' not in the panel's words: {text}");

    // A sentence is a flow of words, one leaf each, so the words are joined by single spaces whatever the leaves' own padding.
    private static string Joined(WorkbenchE2E e2e) => System.Text.RegularExpressions.Regex.Replace(string.Join(' ', e2e.Texts().Select(static t => t.Text)), @"\s+", " ");

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheLightsPanelSaysWhatTheLightsTakeAndWhatTheyGoWithout(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = await OpenAsync(dpi, await ProjectAsync(), ct);

        await ShowAsync(e2e, "Lights", ct);

        // Folded, the panel says what the lights take in one line, and the table keeps its room.
        var folded = Joined(e2e);
        Has(folded, "Calibration: takes dark, flat, flat offset");
        folded.Contains("because", StringComparison.Ordinal).ShouldBeFalse("the reasons are shown only once the line is pressed");

        e2e.Click(e2e.Region("Calibration:toggle"));
        e2e.State.NeedsRedraw = true;
        e2e.Frame();
        var text = Joined(e2e);
        Has(text, "Calibration: takes dark, flat, flat offset");
        Has(text, "Dark:");
        Has(text, "gain 100 as the lights");
        // The bias is there, so the flat's offset comes from it; the dark carries the lights' own offset, so the bias stands in for nothing.
        e2e.State.Calibration.ShouldNotBeNull().Groups.ShouldHaveSingleItem().Of(CalibrationRole.FlatPedestal).IsChosen.ShouldBeTrue();
        Has(text, "Flat offset:");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheDarksPanelSaysWhichLightsTakeThemAndTheBiasPanelSaysItIsTakenByTheFlat(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = await OpenAsync(dpi, await ProjectAsync(), ct);

        await ShowAsync(e2e, "Darks", ct);
        var darks = Joined(e2e);
        Has(darks, "Taken as the dark by");
        darks.ShouldContain("3 of 3 files here");

        await ShowAsync(e2e, "Bias", ct);
        Has(Joined(e2e), "Taken as the flat offset by");
    }

    [Fact(Timeout = 120_000)]
    public async Task ADarkNoLightsGroupTakesIsSaidToBeTakenByNone()
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = Path.Combine(_folders.Create("capture-").FullName, "night");
        for (var i = 1; i <= StackCalibration.MinSubGroupFrames; i++)
        {
            WorkbenchSettingsEditTests.WriteFrame(capture, $"light_{i:0000}.fits", FrameType.Light, 60);
            // 600 s against 60 s lights is outside the exposure band the stack takes a dark from.
            WorkbenchSettingsEditTests.WriteFrame(capture, $"dark_{i:0000}.fits", FrameType.Dark, 600);
        }

        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        await using var e2e = await OpenAsync(1f, WorkbenchProjects.WorkdirOf(capture), ct);

        await ShowAsync(e2e, "Darks", ct);

        Has(Joined(e2e), "Taken by no lights group");
        e2e.State.Calibration.ShouldNotBeNull().Groups.ShouldHaveSingleItem().Of(CalibrationRole.Dark).IsMissing.ShouldBeTrue();

        // The Lights panel, folded, says why it goes without a dark beside a Darks group that lists four: never a bare "no dark".
        await ShowAsync(e2e, "Lights", ct);
        e2e.State.CalibrationOpen.ShouldBeFalse();
        var folded = Joined(e2e);
        Has(folded, "no dark");
        Has(folded, "no dark: none of the");
    }

    private static FrameInfo Synth(FrameType type, string folder, int index, double exposure, string objectName, string filter, int gain = 100, string calStat = "", int days = 0)
    {
        var meta = new ImageMeta(
            Instrument: "ZWO ASI2600MC Pro",
            ExposureStartTime: new DateTimeOffset(2026, 11, 20, 21, 0, 0, TimeSpan.Zero).AddDays(days).AddMinutes(index),
            ExposureDuration: TimeSpan.FromSeconds(exposure),
            FrameType: type,
            Telescope: "Askar FRA400 f/5.6 quintuplet apochromatic astrograph",
            PixelSizeX: 3.76f,
            PixelSizeY: 3.76f,
            FocalLength: 400,
            FocusPos: FocuserPositions.None,
            Filter: filter.Length == 0 ? Filter.None : Filter.FromName(filter),
            BinX: 1,
            BinY: 1,
            CCDTemperature: -5,
            SensorType: SensorType.Monochrome,
            BayerOffsetX: 0,
            BayerOffsetY: 0,
            RowOrder: RowOrder.TopDown,
            Latitude: float.NaN,
            Longitude: float.NaN)
        { Gain = (short)gain, ObjectName = objectName, PreCalibrated = PreCalibration.Parse(calStat) };
        return new FrameInfo($"C:/capture/{folder}/{type}_{index:00}.fits", 100, 100, 1, BitDepth.Float32, meta);
    }

    // Two lights groups: one takes a dark of another exposure, unscaled as the stack takes it, and has flats of another filter alone; the other arrives calibrated.
    private static CalibrationInspection LongInspection()
    {
        var frames = new List<FrameInfo>();
        frames.AddRange(Enumerable.Range(0, 4).Select(i => Synth(FrameType.Light, "Lights", i, 60, "10P/Tempel 2", "Ha")));
        frames.AddRange(Enumerable.Range(0, 4).Select(i => Synth(FrameType.Light, "Lights calibrated by the telescope's own software", i, 120, "NGC 7000, the North America nebula", "Ha", calStat: "BDF")));
        frames.AddRange(Enumerable.Range(0, 5).Select(i => Synth(FrameType.Dark, "Darks 120 s", i, 120, "", "")));
        frames.AddRange(Enumerable.Range(0, 5).Select(i => Synth(FrameType.Flat, "Flats", i, 2, "", "Baader OIII 8.5nm CMOS-optimised")));
        return CalibrationInspector.Inspect(frames);
    }

    // Lights of two nights and lights through another telescope, both on another program's finished masters under the names that program gives them (#682).
    private static CalibrationInspection FinishedInspection()
    {
        static FrameInfo Finished(FrameType type, double exposure, string name, int days)
        {
            var frame = Synth(type, "proc", 0, exposure, "", type == FrameType.Flat ? "Ha" : "", days: days);
            return frame with { Path = $"C:/capture/proc/{name}.fits", StackedFrameCount = 40, Meta = frame.Meta with { IsMaster = true } };
        }

        FrameInfo[] lights =
        [
            .. Enumerable.Range(0, 4).Select(i => Synth(FrameType.Light, "Lights", i, 60, "NGC 7000, the North America nebula", "Ha")),
            .. Enumerable.Range(0, 4).Select(i => Synth(FrameType.Light, "Lights", i, 60, "NGC 7000, the North America nebula", "Ha", days: 6)),
            .. Enumerable.Range(0, 4).Select(i => Synth(FrameType.Light, "Lights", i, 60, "10P/Tempel 2", "Ha"))
                .Select(static frame => frame with { Meta = frame.Meta with { Telescope = "Samyang 135mm f/2.0 ED UMC", FocalLength = 135 } }),
        ];
        return CalibrationInspector.Inspect(lights, finished:
        [
            Finished(FrameType.Dark, 60, "MD-IG_100.0-E_60.0s-ZWO_ASI2600MC_Pro-6248x4176-all_channels-session_1", 0),
            Finished(FrameType.Flat, 2, "MF-IG_100.0-E_2.0s-ZWO_ASI2600MC_Pro-6248x4176-H-Alpha-session_1", 0),
        ]);
    }

    public static TheoryData<uint, uint, float, UiThemeState> CaptureCases
    {
        get
        {
            var data = new TheoryData<uint, uint, float, UiThemeState>();
            foreach (var theme in new[] { UiThemeState.Light, UiThemeState.Dark, UiThemeState.Night })
            {
                data.Add(1280, 800, 1f, theme);
                data.Add(2000, 1100, 1f, theme);
                data.Add(1280, 800, 1.5f, theme);
            }

            return data;
        }
    }

    private static void Keep(WorkbenchE2E e2e, string name)
    {
        var to = Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE");
        if (string.IsNullOrEmpty(to) && Environment.GetEnvironmentVariable("TIANWEN_KEEP_TEST_OUTPUT") != "1")
        {
            return;
        }

        var surface = e2e.Renderer.Surface;
        var folder = string.IsNullOrEmpty(to) ? AppContext.BaseDirectory : to;
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, name + ".png"), Helpers.DisplayImageWriter.EncodePng(surface.Pixels, (int)surface.Width, (int)surface.Height));
    }

    private static void AssertNothingCutSilently(WorkbenchE2E e2e)
    {
        var regions = e2e.Regions();
        foreach (var (full, shown, bounds) in e2e.Host.Screen.CutTexts())
        {
            var (cx, cy) = (bounds.X + (bounds.Width / 2f), bounds.Y + (bounds.Height / 2f));
            regions.Where(r => cx >= r.X && cx <= r.X + r.Width && cy >= r.Y && cy <= r.Y + r.Height && r.Tooltip is not null)
                .ShouldContain(r => r.Tooltip!.Contains(full, StringComparison.Ordinal), $"'{full}' is shown as '{shown}' in {bounds} and carries its whole text on hover");
        }
    }

    // The Lights panel with two long lights groups (flats of another filter alone and a dark of another exposure, one group calibrated already), the
    // same panel with another program's finished masters, the Darks panel of a real capture, and the Flats panel where no lights take them, in every
    // palette at both sizes and at DPI 1.5. Kept to PILOT_TEST_CAPTURE when set, to be looked at.
    [Theory(Timeout = 180_000)]
    [MemberData(nameof(CaptureCases))]
    public async Task ThePanelsAreCapturedInEveryPaletteAndCutNothingSilently(uint width, uint height, float dpi, UiThemeState theme)
    {
        var ct = TestContext.Current.CancellationToken;
        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            await using var e2e = await OpenAsync(dpi, await ProjectAsync(), ct, width, height);
            await ShowAsync(e2e, "Lights", ct);
            e2e.State.Calibration = LongInspection();
            e2e.Actions.ToggleCalibration();
            e2e.State.NeedsRedraw = true;
            e2e.Frame();
            Keep(e2e, $"workbench-calibration-lights-{width}x{height}-dpi{dpi:0.0}-{theme}");
            AssertNothingCutSilently(e2e);
            var lights = Joined(e2e);
            Has(lights, "no flat for H-Alpha: the flats here are for Baader OIII 8.5nm CMOS-optimised, and another filter's dust and shading are not the lights'");
            Has(lights, "it is not scaled");
            Has(lights, "To fix:");
            Has(lights, "lights already calibrated (BDF)");

            e2e.State.Calibration = FinishedInspection();
            e2e.State.NeedsRedraw = true;
            e2e.Frame();
            Keep(e2e, $"workbench-calibration-finished-{width}x{height}-dpi{dpi:0.0}-{theme}");
            AssertNothingCutSilently(e2e);
            var finished = Joined(e2e);
            Has(finished, "a finished master of another program, taken as it is when the stack runs");
            Has(finished, "shot with the lights of one night; others are up to 6 days away");
            Has(finished, "not the lights' Samyang 135mm f/2.0 ED UMC at 135 mm");
            Has(finished, "To fix: Shoot flats for");

            await ShowAsync(e2e, "Darks", ct);
            Keep(e2e, $"workbench-calibration-darks-{width}x{height}-dpi{dpi:0.0}-{theme}");
            AssertNothingCutSilently(e2e);

            await ShowAsync(e2e, "Flats", ct);
            Has(Joined(e2e), "Taken as the flat by");
            e2e.State.Calibration = LongInspection();
            e2e.State.NeedsRedraw = true;
            e2e.Frame();
            Keep(e2e, $"workbench-calibration-flats-{width}x{height}-dpi{dpi:0.0}-{theme}");
            AssertNothingCutSilently(e2e);
            var flats = Joined(e2e);
            Has(flats, "Taken by no lights group");
            Has(flats, "a flat by its filter, telescope, f-number and date");
            Has(flats, "a flat of another filter");
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }
}

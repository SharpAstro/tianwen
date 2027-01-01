using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using NSubstitute;
using Shouldly;
using TianWen.Lib.Astrometry.Comets;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.BackgroundExtraction;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The two pages of New project in <c>tianwen-edit</c> (#2553, sections 1 and 2), driven through <see cref="WorkbenchE2E"/> at DPI 1
/// and 1.5 on a synthetic 10P-like capture: lights of a comet with a track, darks, flats, bias, one file with no type that is a
/// guess, and one light no dark matches. A press picks a folder, the detection runs off the render thread, the Import page shows
/// the groups and the chosen group's files; a reassignment goes through the Lib and the table shows the saved answer; the Workflow
/// page lists what fits and what does not, previews the chosen one, and a press, a double-click or Enter uses it.
/// </summary>
/// <remarks>In the theme collection: the captures apply a palette, which is process-wide state.</remarks>
[Collection(ThemeCollection.Name)]
public sealed class WorkbenchImportScreenTests : IDisposable
{
    private const int Size = 32;
    private const float FullScale = 4096f;
    private const string LongLight = "10PTempel2_ASI2600MC_IDAS-LPS-D3_light_60s_gain1600_-5C_2026-12-21T00-00-00_0001_with_a_very_long_name.fits";
    private readonly TempFolders _folders = new();
    private int _serial;

    public void Dispose() => _folders.Dispose();

    // Every operation the templates put in a project made from a capture: Calibrate first (a step whose operation the catalog lacks is
    // refused and blocks every step after it, so the grading never starts) and Quick look's Stretch and save last.
    private static OperationCatalog Catalog() => new(
    [
        new CalibrateOperation(),
        new StackOperation(),
        new GradeOperation(),
        new StretchOperation(),
        new CometStackOperation(),
        new WhiteBalanceOperation(),
        new CropOperation(),
        new DeblurOperation(),
        new GradientOperation(Substitute.For<IBackgroundExtractor>(), Substitute.For<IGradientCorrector>()),
        new RemoveStarsOperation(),
        new DenoiseOperation(),
        new ScnrOperation(),
        new AddStarsOperation(),
        // The comet workflow ends in Blend: without it the preview drew its id ("blend") where the app draws its title.
        new BlendOperation(),
        new SeparateLinesOperation(),
        new NormalizeLinesOperation(),
        new PaletteOperation(),
    ]);

    private static WorkbenchRunner Runner() => new(Catalog());

    private void Write(string folder, string name, FrameType type, double exposure, double level, float temperature = -5f, bool stars = false, short gain = 1600, string? target = null, string? filter = null)
    {
        Directory.CreateDirectory(folder);
        var pixels = new float[Size, Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                pixels[y, x] = (float)(level + (((x * 7) + (y * 13)) % 5) - 2);
            }
        }

        if (stars)
        {
            foreach (var (bx, by) in new[] { (4, 4), (20, 18) })
            {
                for (var y = by; y < by + 6; y++)
                {
                    for (var x = bx; x < bx + 6; x++)
                    {
                        pixels[y, x] = 3900f;
                    }
                }
            }
        }

        var meta = new ImageMeta
        {
            Instrument = "ASI2600MC",
            ExposureStartTime = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero).AddMinutes(_serial++),
            ExposureDuration = TimeSpan.FromSeconds(exposure),
            FrameType = type,
            PixelSizeX = 3.76f,
            PixelSizeY = 3.76f,
            FocalLength = 1000,
            BinX = 1,
            BinY = 1,
            CCDTemperature = temperature,
            SensorType = SensorType.RGGB,
            ObjectName = target ?? (type == FrameType.Light ? "10P/Tempel 2" : string.Empty),
            Gain = gain,
            Offset = 25,
            Latitude = 48f,
            Longitude = 11f,
            SensorFullScaleAdu = FullScale,
            Filter = filter is null ? default : Filter.FromName(filter),
        };
        new Image(data: [pixels], bitDepth: BitDepth.Int16, maxValue: FullScale, minValue: 0f, pedestal: 0f, imageMeta: meta)
            .WriteToFitsFile(Path.Combine(folder, name));
    }

    // The 10P night: five lights at -5 C and a sixth of 120 s at another gain (no dark matches it), three darks at -5 C, three flats, two bias, a file
    // with no type (an even field: a flat, guessed), and the comet's track.
    private async Task<string> CaptureAsync(CancellationToken ct)
    {
        var folder = Path.Combine(_folders.Create("capture-").FullName, "10p_tempel");
        Write(folder, LongLight, FrameType.Light, 60, 300, stars: true);
        for (var i = 2; i <= 5; i++)
        {
            Write(folder, $"10PTempel2_light_60s_-5C_{i:0000}.fits", FrameType.Light, 60, 300, stars: true);
        }

        Write(folder, "10PTempel2_light_120s_-5C_0006.fits", FrameType.Light, 120, 300, stars: true, gain: 300);
        for (var i = 1; i <= 3; i++)
        {
            Write(folder, $"dark_60s_-5C_{i:0000}.fits", FrameType.Dark, 60, 100);
            Write(folder, $"flat_{i:0000}.fits", FrameType.Flat, 2, 2000);
        }

        Write(folder, "bias_0001.fits", FrameType.Bias, 0, 100);
        Write(folder, "bias_0002.fits", FrameType.Bias, 0, 100);
        Write(folder, "IMG_0412.fits", FrameType.None, 2, 2000);
        var start = new DateTimeOffset(2026, 12, 20, 23, 50, 0, TimeSpan.Zero);
        await new CometTrack(CometTrack.CurrentSchemaVersion, CometTrack.Horizons, "10P", 48f, 11f, 0,
            [.. Enumerable.Range(0, 4).Select(i => new EphemerisSample(start.AddMinutes(10 * i), 127.0 + (0.001 * i), -41.2))])
            .WriteAsync(Path.Combine(folder, "10P.track.json"), ct);
        return folder;
    }

    private static async Task<WorkbenchE2E> StartAtImportAsync(float dpi, string capture, CancellationToken ct, uint width = 1600, uint height = 1000)
    {
        var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), width, height);
        e2e.FakeFolderPicks(capture);
        e2e.Click(e2e.RegionOfLabel("New project"));
        await e2e.PumpUntilAsync(() => e2e.State.Stage == WorkbenchStage.Import && e2e.State.Import is { Capture: not null, Detecting: false },
            "the Import page with the detected folder", ct);
        return e2e;
    }

    private static async Task GoToWorkflowAsync(WorkbenchE2E e2e, CancellationToken ct)
    {
        e2e.ClickText("Choose a workflow ›");
        await e2e.PumpUntilAsync(() => e2e.State.Stage == WorkbenchStage.Workflow, "the Workflow page", ct);
    }

    private static bool Shows(WorkbenchE2E e2e, string text) => e2e.Texts().Any(t => t.Text == text);

    private static void DoubleClick(WorkbenchE2E e2e, RectF32 rect)
    {
        var (x, y) = (rect.X + (rect.Width / 2f), rect.Y + (rect.Height / 2f));
        e2e.Host.HandlePointer(new InputEvent.MouseDown(x, y, MouseButton.Left, ClickCount: 1));
        e2e.Host.HandlePointer(new InputEvent.MouseUp(x, y, MouseButton.Left));
        e2e.Host.HandlePointer(new InputEvent.MouseDown(x, y, MouseButton.Left, ClickCount: 2));
        e2e.Host.HandlePointer(new InputEvent.MouseUp(x, y, MouseButton.Left));
        e2e.Frame();
    }

    private static int GroupIndex(WorkbenchE2E e2e, DetectedGroupKind kind)
        => e2e.State.Import!.Capture!.Groups.ToList().FindIndex(group => group.Kind == kind);

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task NewProjectShowsTheImportPageWithTheGroupsFoundAndTheFirstGroupsFiles(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = await CaptureAsync(ct);
        await using var e2e = await StartAtImportAsync(dpi, capture, ct);

        e2e.State.Stage.ShouldBe(WorkbenchStage.Import);
        var groups = e2e.State.Import!.Capture!.Groups;
        groups.Select(static g => g.Kind).ShouldBe(
            [DetectedGroupKind.Lights, DetectedGroupKind.Lights, DetectedGroupKind.Darks, DetectedGroupKind.Flats, DetectedGroupKind.Bias, DetectedGroupKind.CometTrack, DetectedGroupKind.NeedsALook, DetectedGroupKind.NotStacked],
            "lights first, then the calibration, the track and what needs a look");
        foreach (var title in new[] { "FOUND", "10P/Tempel 2", "Darks", "Flats", "Bias", "Comet track", "Choose a workflow ›", "Cancel" })
        {
            Shows(e2e, title).ShouldBeTrue($"the page says '{title}'");
        }

        e2e.Texts().Select(static t => t.Text).ShouldContain(static t => t.StartsWith("⚠ 2 files need a look", StringComparison.Ordinal));
        Shows(e2e, "10PTempel2_light_60s_-5C_0002.fits").ShouldBeTrue("the chosen (first) group's files are the table");
        Shows(e2e, "dark_60s_-5C_0001.fits").ShouldBeFalse("another group's files are not");
        e2e.State.View.ShouldBeNull("nothing of the workbench is opened yet");
        File.Exists(WorkbenchProjectFile.PathIn(WorkbenchProjects.WorkdirOf(capture))).ShouldBeTrue("the project is in the capture's workdir");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ChoosingAGroupShowsItsFilesAndTheNeedsALookGroupHoldsTheGuessAndTheLightNoDarkMatches(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = await CaptureAsync(ct);
        await using var e2e = await StartAtImportAsync(dpi, capture, ct);

        var darks = GroupIndex(e2e, DetectedGroupKind.Darks);
        e2e.Click(e2e.Region($"Group:{darks}"));
        e2e.State.Import!.SelectedGroup.ShouldBe(darks);
        Shows(e2e, "dark_60s_-5C_0001.fits").ShouldBeTrue();
        Shows(e2e, "10PTempel2_light_60s_-5C_0002.fits").ShouldBeFalse();

        var look = GroupIndex(e2e, DetectedGroupKind.NeedsALook);
        e2e.Click(e2e.Region($"Group:{look}"));
        Shows(e2e, "IMG_0412.fits").ShouldBeTrue("the file with no IMAGETYP");
        Shows(e2e, "10PTempel2_light_120s_-5C_0006.fits").ShouldBeTrue("the light no dark matches");
        e2e.Texts().Select(static t => t.Text).ShouldContain(static t => t.StartsWith("no IMAGETYP", StringComparison.Ordinal), "the guess says why");
        e2e.Texts().Select(static t => t.Text).ShouldContain("Unknown", "a file the cards and the folder leave open is listed as kind unknown, and no pixel was read to guess");
        e2e.Texts().Select(static t => t.Text).ShouldContain("IMAGETYP = Light, but no dark at −5 °C", "the Because cell words the missing dark as the mockup does");
    }

    [Fact(Timeout = 120_000)]
    public async Task TheImportIsAnInventoryWithNoGradeAndALightWithNoDarkSaysSoInItsBecauseCell()
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = await CaptureAsync(ct);
        await using var e2e = await StartAtImportAsync(1f, capture, ct);
        var lights = e2e.State.Import!.Capture!.Groups.ToList().FindIndex(g => g.Kind == DetectedGroupKind.Lights && g.Files.Any(f => f.Note is not null));
        e2e.Click(e2e.Region($"Group:{lights}"));

        // The header: File, Is, Because, Exposure, Filter, Sensor, Night, left to right; no Grade column, the import grades nothing.
        var headers = new[] { "File", "Is", "Because", "Exposure", "Filter", "Sensor", "Night" }
            .Select(title => e2e.Texts().Where(t => string.Equals(t.Text, title, StringComparison.OrdinalIgnoreCase) && t.Bounds.X > 300f).OrderBy(t => t.Bounds.Y).First())
            .ToArray();
        headers.Select(static h => h.Bounds.X).ShouldBe(headers.Select(static h => h.Bounds.X).Order().ToArray(), "Night is the last column");
        e2e.Texts().Select(static t => t.Text).ShouldNotContain(static t => string.Equals(t, "Grade", StringComparison.OrdinalIgnoreCase));
        e2e.Texts().Select(static t => t.Text).ShouldNotContain("good");

        // The light with no dark says so in its Because cell, in the warn colour.
        e2e.TextInks().Single(t => t.Text == "IMAGETYP = Light, but no dark at −5 °C").Ink.ShouldBe(GuiTheme.Palette.Warn);

        // The group is named by its object, and the inventory line says how many headers were read and that no pixel was.
        e2e.Texts().Select(static t => t.Text).ShouldContain("10P/Tempel 2");
        var line = string.Concat(e2e.Texts().Where(static t => t.Bounds.X < 300f).OrderBy(static t => Math.Round(t.Bounds.Y)).ThenBy(static t => t.Bounds.X).Select(static t => t.Text));
        line.ShouldContain("file headers");
        line.ShouldContain("no pixels read");
    }

    [Fact(Timeout = 120_000)]
    public async Task ChooseAWorkflowWaitsForTheInventoryAndCancelEndsTheReadingAtOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog(), 1600, 1000);
        // An inventory under way: 312 of 540 headers read, nothing known yet.
        e2e.State.Import = new WorkbenchImport("C:/temp/10p_tempel") { Detecting = true, HeaderProgress = (312, 540) };
        e2e.State.Stage = WorkbenchStage.Import;
        e2e.State.NeedsRedraw = true;
        e2e.Frame();

        e2e.Texts().Select(static t => t.Text).ShouldContain(static t => t.Contains("312 of 540 file headers", StringComparison.Ordinal), "the progress line");
        e2e.ClickText("Choose a workflow ›");
        e2e.State.Stage.ShouldBe(WorkbenchStage.Import, "the button is disabled until the inventory is in");

        e2e.ClickText("Cancel");
        await e2e.PumpUntilAsync(() => e2e.State.Stage == WorkbenchStage.Workbench && e2e.State.Import is null, "the workbench again", ct);
    }

    [Fact(Timeout = 120_000)]
    public async Task CancelStopsARealInventoryReadThatIsUnderWay()
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = await CaptureAsync(ct);
        await using var e2e = WorkbenchE2E.Start(1f, Runner(), Catalog(), 1600, 1000);
        // The walk is held after its first header until its token is cancelled (an event wait, with a deadline), so the read is under way when Cancel comes.
        var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledInTime = true;
        e2e.Actions.HeaderReadSeen = (_, token) =>
        {
            firstRead.TrySetResult();
            cancelledInTime &= token.WaitHandle.WaitOne(TimeSpan.FromSeconds(60));
        };
        e2e.FakeFolderPicks(capture);
        e2e.Click(e2e.RegionOfLabel("New project"));
        // Not PumpUntilAsync: it waits for the background to be idle too, and the held read is the background.
        await firstRead.Task.WaitAsync(ct);
        e2e.Frame();
        e2e.Actions.ReadsInventory.ShouldBeTrue("the inventory is being read");
        e2e.State.Import.ShouldNotBeNull().Capture.ShouldBeNull("nothing is known yet");

        e2e.ClickText("Cancel");

        await e2e.PumpUntilAsync(() => !e2e.Actions.ReadsInventory, "the read let go of its token", ct);
        cancelledInTime.ShouldBeTrue("the held walk saw its token cancelled");
        e2e.State.Import.ShouldBeNull();
        e2e.State.Stage.ShouldBe(WorkbenchStage.Workbench);
    }

    [Fact]
    public void AGroupIsNamedByItsObjectAndItsDetailStartsWithWhatItIs()
    {
        var group = new DetectedGroup(DetectedGroupKind.Lights, "Lights", "M 31 · 60 s · L · gain 100 · 2 nights", [], "slug", "M 31", 2);
        WorkbenchScreen<RgbaImage>.GroupName(group).ShouldBe("M 31");
        WorkbenchScreen<RgbaImage>.GroupDetail(group).ShouldBe("Lights · 60 s · L · gain 100 · 2 nights");
        var darks = new DetectedGroup(DetectedGroupKind.Darks, "Darks", "60 s", []);
        WorkbenchScreen<RgbaImage>.GroupName(darks).ShouldBe("Darks");
        WorkbenchScreen<RgbaImage>.GroupDetail(darks).ShouldBe("60 s");
    }

    [Fact(Timeout = 120_000)]
    public async Task TheHintIsOnTheHeadingRowAtTheRightAndNoBandIsReservedForARefusal()
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = await CaptureAsync(ct);
        await using var e2e = await StartAtImportAsync(1f, capture, ct);

        var hint = e2e.Texts().Single(static t => t.Text.StartsWith("Read from the FITS cards and the folder names", StringComparison.Ordinal));
        var title = e2e.Texts().Where(static t => t.Text == "10P/Tempel 2" && t.Bounds.X > 300f).OrderBy(static t => t.Bounds.Y).First();
        (hint.Bounds.Y + (hint.Bounds.Height / 2f)).ShouldBe(title.Bounds.Y + (title.Bounds.Height / 2f), 2f, "one row, one middle");
        hint.Bounds.X.ShouldBeGreaterThan(title.Bounds.X);
        (hint.Bounds.X + hint.Bounds.Width).ShouldBeGreaterThan(1500f, "right-aligned at the page's edge");

        // The strip is 56 units under the 40-unit title bar and nothing sits under it: the groups' first label starts right below.
        e2e.Texts().Single(static t => t.Text == "FOUND").Bounds.Y.ShouldBeLessThan(40f + 56f + 24f);
    }

    [Fact(Timeout = 120_000)]
    public async Task TheGroupDetailsAreTheMockupsAndACalloutNamesEachFilesReason()
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = await CaptureAsync(ct);
        await using var e2e = await StartAtImportAsync(1f, capture, ct);
        var texts = e2e.Texts().Select(static t => t.Text).ToArray();

        texts.ShouldContain("not sure what these are");
        texts.ShouldContain("10P.track.json · for a comet stack");
        texts.ShouldContain("⚠ 2 files need a look");
        // The callout's sentences are flows of words, so they are read back in order from the groups column.
        var callout = string.Concat(e2e.Texts().Where(static t => t.Bounds.X < 300f).OrderBy(static t => Math.Round(t.Bounds.Y)).ThenBy(static t => t.Bounds.X).Select(static t => t.Text));
        callout.ShouldContain("IMG_0412.fits has no IMAGETYP card and no folder name: kind unknown.");
        callout.ShouldContain("10PTempel2_light_120s_-5C_0006.fits is a light with no dark at −5 °C.");
    }

    [Fact]
    public void TheNeedsALookCalloutGroupsFilesByReasonAndNamesAFileOnlyWhereItIsAlone()
    {
        static DetectedFile File(int i, FrameType kind, bool unsure, string? note) =>
            new($"light_{i:0000}.fits", $"light_{i:0000}.fits", kind, kind, "test", unsure, false, 60, string.Empty, -5f, 100, "cam", Note: note);

        // 40 lights with no dark and one file of unknown type: two sentences, not forty-one.
        var many = Enumerable.Range(1, 40).Select(i => File(i, FrameType.Light, false, "no dark at −5 °C"))
            .Append(File(41, FrameType.Flat, true, null)).ToArray();
        var words = WorkbenchScreen<RgbaImage>.NeedsALookSummary(many);
        words.ShouldBe("light_0041.fits has no IMAGETYP card and could be a flat. 40 lights have no dark at −5 °C.");

        WorkbenchScreen<RgbaImage>.NeedsALookSummary(many.Take(2).Append(many[40]).Append(File(42, FrameType.Flat, true, null)))
            .ShouldBe("2 files have no IMAGETYP card and could be a flat. 2 lights have no dark at −5 °C.");
    }

    [Fact(Timeout = 120_000)]
    public async Task AFooterRefusalIsSaidInPlaceAndReservesNoBand()
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = await CaptureAsync(ct);
        await using var e2e = await StartAtImportAsync(1f, capture, ct);
        var found = e2e.Texts().Single(static t => t.Text == "FOUND").Bounds.Y;

        e2e.State.Import = e2e.State.Import! with { Refusal = "The folder could not be read: access denied" };
        e2e.Frame();

        // The refusal is a flow of words, so it is read back joined.
        var said = string.Join(' ', string.Join(' ', e2e.Texts().OrderBy(static t => Math.Round(t.Bounds.Y)).ThenBy(static t => t.Bounds.X).Select(static t => t.Text))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        said.Contains("The folder could not be read: access denied", StringComparison.Ordinal).ShouldBeTrue("the refusal is said; the page says: " + said);
        e2e.Texts().Single(static t => t.Text == "FOUND").Bounds.Y.ShouldBe(found, 0.5f, "no band was reserved for it: nothing moved");
    }

    [Theory]
    [InlineData(UiThemeState.Light)]
    [InlineData(UiThemeState.Dark)]
    [InlineData(UiThemeState.Night)]
    public void ASelectedRowsTextMeetsContrastOnItsTint(UiThemeState theme)
    {
        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            var palette = GuiTheme.Palette;
            var fill = WorkbenchScreen<RgbaImage>.SelectedRowFill(palette.PanelBg);
            Contrast(palette.BodyText, fill).ShouldBeGreaterThanOrEqualTo(4.5, "body text on the tinted row");
            // The palette's own dim text is below 4.5 on a plain panel in Night (a palette matter, not the tint's): the tint must not cost it more than a tenth.
            Contrast(palette.DimText, fill).ShouldBeGreaterThanOrEqualTo(Math.Min(4.5, Contrast(palette.DimText, palette.PanelBg) * 0.9), "dim text on the tinted row");
            Contrast(palette.Accent, fill).ShouldBeGreaterThanOrEqualTo(3.0, "the accent bar against the tint");
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    private static double Contrast(RGBAColor32 a, RGBAColor32 b)
    {
        static double Luminance(RGBAColor32 c)
        {
            static double Channel(byte v) { var s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
            return (0.2126 * Channel(c.Red)) + (0.7152 * Channel(c.Green)) + (0.0722 * Channel(c.Blue));
        }

        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task AReassignmentIsSavedInTheProjectAndTheTableShowsTheSavedAnswer(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = await CaptureAsync(ct);
        await using var e2e = await StartAtImportAsync(dpi, capture, ct);
        e2e.Click(e2e.Region($"Group:{GroupIndex(e2e, DetectedGroupKind.NeedsALook)}"));

        // Open the kind box of the guessed file and choose Bias (the menu is Detected, Light, Dark, Flat, Bias, Dark flat, Leave out).
        e2e.Click(e2e.Region(WorkbenchScreen<RgbaImage>.KindHitPrefix + "IMG_0412.fits"));
        var rows = e2e.MenuRows();
        rows.Length.ShouldBe(WorkbenchActions.KindChoices.Length, "every kind a stack takes, and the way back to the detection");
        e2e.Click(rows[4]);
        await e2e.PumpUntilAsync(() => e2e.State.Import is { Reassigning: false } && e2e.State.Import.Capture!.Files
            .Any(static f => f.Place == "IMG_0412.fits" && f.Kind == FrameType.Bias), "the saved answer", ct);

        var saved = await WorkbenchProjects.ReassignmentsAsync(capture, ct);
        saved.Select(static r => (r.Path, r.Kind)).ShouldBe([("IMG_0412.fits", FrameType.Bias)], "project.json holds it");
        File.ReadAllText(WorkbenchProjectFile.PathIn(WorkbenchProjects.WorkdirOf(capture))).ShouldContain("IMG_0412.fits");
        var detected = e2e.State.Import.Capture!.Files.Single(static f => f.Place == "IMG_0412.fits");
        (detected.Reassigned, detected.Unsure).ShouldBe((true, false));
        // The file left the needs-a-look group; the group on show is now the light with no dark, and the table says what the Lib answered.
        e2e.State.Import.NeedsALook.ShouldBe(1);
        Shows(e2e, "IMG_0412.fits").ShouldBeFalse("it is no longer among the files to look at");
        e2e.Click(e2e.Region($"Group:{e2e.State.Import.Capture!.Groups.ToList().FindIndex(g => g.Kind == DetectedGroupKind.Bias && g.Files.Any(f => f.Place == "IMG_0412.fits"))}"));
        Shows(e2e, "IMG_0412.fits").ShouldBeTrue("it is a bias now");
        Shows(e2e, "Bias ✎").ShouldBeTrue("its kind box says it was set by the person");
        Shows(e2e, "Flat?").ShouldBeFalse();

        // And taking the answer back (the first entry) restores the detection.
        e2e.Click(e2e.Region(WorkbenchScreen<RgbaImage>.KindHitPrefix + "IMG_0412.fits"));
        e2e.Click(e2e.MenuRows()[0]);
        await e2e.PumpUntilAsync(() => e2e.State.Import is { Reassigning: false } && e2e.State.Import.NeedsALook == 2, "the detection standing again", ct);
        (await WorkbenchProjects.ReassignmentsAsync(capture, ct)).ShouldBeEmpty();
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheWorkflowPageListsWhatFitsAndWhatDoesNotWithWhyAndPreviewsTheBestFit(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = await CaptureAsync(ct);
        await using var e2e = await StartAtImportAsync(dpi, capture, ct, height: 1700);
        await GoToWorkflowAsync(e2e, ct);

        var import = e2e.State.Import!;
        import.ChosenWorkflow.ShouldBe(BuiltInWorkflows.CometColour, "the best fit is preselected");
        foreach (var text in new[] { "FITS THESE FRAMES", "WHAT IT WILL DO", "Comet, colour camera", "Deep sky, colour camera",
            "Start from an empty workflow", "‹ Back", "Use selected workflow ›", "Or double-click a workflow, or press Enter" })
        {
            Shows(e2e, text).ShouldBeTrue($"the page says '{text}'");
        }

        foreach (var choice in import.Workflows.Where(static w => !w.Answer.Fit.Fits))
        {
            Shows(e2e, choice.Answer.Template.Title).ShouldBeTrue($"{choice.Id} says it does not fit");
            e2e.Regions().Any(r => r.Result is HitResult.ButtonHit hit && hit.Action == $"Workflow:{choice.Id}")
                .ShouldBeFalse("a workflow that does not fit is not chosen");
        }

        var preview = import.Workflows.Single(static w => w.Id == BuiltInWorkflows.CometColour).Tree;
        preview.Length.ShouldBeGreaterThan(5, "the preview is the tree the workflow writes");
        e2e.Texts().Select(static t => t.Text).ShouldContain(preview.First(static r => r.Kind == WorkflowRowKind.Step).Label);

        // A press chooses another that fits; the preview follows the Lib's choice.
        e2e.Click(e2e.Region($"Workflow:{BuiltInWorkflows.DeepSkyColour}"));
        e2e.State.Import!.ChosenWorkflow.ShouldBe(BuiltInWorkflows.DeepSkyColour);
        e2e.State.Stage.ShouldBe(WorkbenchStage.Workflow, "choosing does not use it");

        e2e.ClickText("‹ Back");
        e2e.State.Stage.ShouldBe(WorkbenchStage.Import);
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheWorkflowPageDimsTheDoesNotFitCardsPutsTheEmptyButtonUnderThemAndPreviewsWithTheMockupsMarksAndNotes(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = await CaptureAsync(ct);
        await using var e2e = await StartAtImportAsync(dpi, capture, ct, height: 1700);
        await GoToWorkflowAsync(e2e, ct);
        var palette = GuiTheme.Palette;
        var inks = e2e.TextInks();

        // The Does-not-fit titles are in the dim ink (the mockup's opacity .55), which keeps AA contrast on the card's own ground.
        foreach (var choice in e2e.State.Import!.Workflows.Where(static w => !w.Answer.Fit.Fits))
        {
            inks.Single(t => t.Text == choice.Answer.Template.Title).Ink.ShouldBe(palette.DimText, $"{choice.Id} is dimmed");
        }

        Contrast(palette.DimText, palette.PanelBg).ShouldBeGreaterThanOrEqualTo(4.5, "the dimmed card's text on its ground");

        // The empty-workflow button is under the Does-not-fit list, at the left, and not in the footer.
        var texts = e2e.Texts();
        var empty = texts.Single(t => t.Text == "Start from an empty workflow").Bounds;
        var lastReason = texts.Where(t => t.Text.StartsWith("Needs ", StringComparison.Ordinal)).Max(t => t.Bounds.Y);
        empty.Y.ShouldBeGreaterThan(lastReason, "under the Does-not-fit list");
        empty.X.ShouldBeLessThan(texts.Single(t => t.Text == "Does not fit".ToUpperInvariant()).Bounds.X + (200f * dpi), "left-aligned with the cards");
        empty.Y.ShouldBeLessThan(texts.Single(t => t.Text == "Use selected workflow ›").Bounds.Y, "above the footer");

        // Page 2 has no folder at the right of the strip, and the preview has no summary and no 'on <image>' captions.
        texts.Any(t => t.Text.Contains(capture, StringComparison.OrdinalIgnoreCase)).ShouldBeFalse("no folder on page 2");
        texts.Any(t => t.Text is "on stars" or "on comet" or "on night-stars" or "on night-comet").ShouldBeFalse("no branch captions");
        texts.Any(t => t.Text.StartsWith("Stacks the night on the comet", StringComparison.Ordinal)).ShouldBeFalse("no summary paragraph");
        texts.Select(static t => t.Text).ShouldContain(WorkflowMarks.Split);
        texts.Select(static t => t.Text).ShouldContain(WorkflowMarks.Join);
        texts.Select(static t => t.Text).ShouldContain("comet master");
        texts.Select(static t => t.Text).ShouldContain("starless comet");
        texts.Select(static t => t.Text).ShouldContain("splits");
        texts.Select(static t => t.Text).ShouldContain("joins");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task AWorkflowThatDoesNotFitSaysWhyAndIsNotChosen(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = await CaptureAsync(ct);
        File.Delete(Path.Combine(capture, "10P.track.json"));
        await using var e2e = await StartAtImportAsync(dpi, capture, ct, height: 1700);
        await GoToWorkflowAsync(e2e, ct);

        // A comet folder with no track still fits the comet workflow (the project's making fetches it); a mono workflow does not fit these colour frames.
        var comet = e2e.State.Import!.Workflows.Single(static w => w.Id == BuiltInWorkflows.CometColour);
        comet.Answer.Fit.Fits.ShouldBeTrue("a comet needs no track in the folder: it is fetched when the project is made");
        var mono = e2e.State.Import.Workflows.Single(static w => w.Id == BuiltInWorkflows.MonoLrgb);
        mono.Answer.Fit.Fits.ShouldBeFalse("these frames are colour");
        Shows(e2e, "DOES NOT FIT").ShouldBeTrue();
        Shows(e2e, mono.Answer.Template.Title).ShouldBeTrue("the workflow that does not fit is listed");
        e2e.Texts().Select(static t => t.Text).ShouldContain(static t => t.Contains("colour", StringComparison.OrdinalIgnoreCase), "its reason (these frames are colour) is on the page");
        e2e.State.Import.ChosenWorkflow.ShouldBe(BuiltInWorkflows.CometColour, "the comet workflow is the best fit of a comet folder and is preselected");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task UseSelectedWorkflowWritesTheProjectAndOpensTheWorkbench(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = await CaptureAsync(ct);
        await using var e2e = await StartAtImportAsync(dpi, capture, ct);
        await GoToWorkflowAsync(e2e, ct);
        e2e.Click(e2e.Region($"Workflow:{BuiltInWorkflows.DeepSkyColour}"));

        e2e.ClickText("Use selected workflow ›");
        await e2e.PumpUntilAsync(() => e2e.State.Stage == WorkbenchStage.Workbench && e2e.State.View is { Image: not null } && !e2e.State.IsReading,
            "the workbench on the new project", ct);

        e2e.State.Import.ShouldBeNull();
        var (project, _) = await WorkbenchProjectFile.ReadAsync(WorkbenchProjects.WorkdirOf(capture), ct);
        project!.Workflow.ShouldBe(BuiltInWorkflows.DeepSkyColour);
        e2e.StepCells().Length.ShouldBeGreaterThan(0, "the step bar shows the workflow's steps");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ADoubleClickOnAWorkflowUsesIt(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = await CaptureAsync(ct);
        await using var e2e = await StartAtImportAsync(dpi, capture, ct);
        await GoToWorkflowAsync(e2e, ct);

        DoubleClick(e2e, e2e.Region($"Workflow:{BuiltInWorkflows.DeepSkyColour}"));
        await e2e.PumpUntilAsync(() => e2e.State.Stage == WorkbenchStage.Workbench && e2e.State.View is { Image: not null } && !e2e.State.IsReading,
            "the workbench", ct);

        var (project, _) = await WorkbenchProjectFile.ReadAsync(WorkbenchProjects.WorkdirOf(capture), ct);
        project!.Workflow.ShouldBe(BuiltInWorkflows.DeepSkyColour);
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task EnterUsesTheSelectedWorkflow(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = await CaptureAsync(ct);
        await using var e2e = await StartAtImportAsync(dpi, capture, ct);
        await GoToWorkflowAsync(e2e, ct);

        e2e.Host.HandleKeyDown(new InputEvent.KeyDown(InputKey.Enter, InputModifier.None));
        e2e.Frame();
        await e2e.PumpUntilAsync(() => e2e.State.Stage == WorkbenchStage.Workbench && e2e.State.View is { Image: not null } && !e2e.State.IsReading,
            "the workbench", ct);

        var (project, _) = await WorkbenchProjectFile.ReadAsync(WorkbenchProjects.WorkdirOf(capture), ct);
        project!.Workflow.ShouldBe(BuiltInWorkflows.CometColour, "the best fit was selected");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task AnEmptyWorkflowCanBeStartedFromAndCancelTakesTheNewProjectBack(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = await CaptureAsync(ct);
        await using (var e2e = await StartAtImportAsync(dpi, capture, ct))
        {
            e2e.ClickText("Cancel");
            await e2e.PumpUntilAsync(() => !File.Exists(WorkbenchProjectFile.PathIn(WorkbenchProjects.WorkdirOf(capture))), "the project taken back", ct);
            e2e.State.Stage.ShouldBe(WorkbenchStage.Workbench);
            e2e.State.Import.ShouldBeNull();
        }

        await using var again = await StartAtImportAsync(dpi, capture, ct, height: 1700);
        await GoToWorkflowAsync(again, ct);
        again.ClickText("Start from an empty workflow");
        await again.PumpUntilAsync(() => again.State.Stage == WorkbenchStage.Workbench && again.State.View is not null && !again.State.IsReading, "the workbench", ct);
        var (project, _) = await WorkbenchProjectFile.ReadAsync(WorkbenchProjects.WorkdirOf(capture), ct);
        project!.Workflow.ShouldBe(BuiltInWorkflows.Empty);
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task OpeningAnExistingProjectGoesStraightToTheWorkbench(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = await CaptureAsync(ct);
        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        await using var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog());

        await e2e.OpenProjectAsync(WorkbenchProjects.WorkdirOf(capture), ct);

        e2e.State.Stage.ShouldBe(WorkbenchStage.Workbench);
        e2e.State.Import.ShouldBeNull();
        e2e.StepCells().Length.ShouldBe(3, "a new project makes its calibration masters, grades its lights, then stacks them");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f, "import")]
    [InlineData(1.5f, "import")]
    [InlineData(1f, "workflow")]
    [InlineData(1.5f, "workflow")]
    public async Task LongNamesAreNeverCutSilentlyOnEitherPage(float dpi, string page)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = await CaptureAsync(ct);
        await using var e2e = await StartAtImportAsync(dpi, capture, ct, 1280, 800);
        if (page == "workflow")
        {
            await GoToWorkflowAsync(e2e, ct);
        }

        AssertNothingCutSilently(e2e);
        if (page == "import")
        {
            e2e.Texts().Select(static t => t.Text).ShouldContain(LongLight, "the long name is the text, cut only by the painter");
        }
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

    public static TheoryData<uint, uint, UiThemeState, string> CaptureCases
    {
        get
        {
            var data = new TheoryData<uint, uint, UiThemeState, string>();
            foreach (var page in new[] { "import", "needs-a-look", "workflow", "finished-masters" })
            {
                foreach (var theme in new[] { UiThemeState.Light, UiThemeState.Dark, UiThemeState.Night })
                {
                    data.Add(1280, 800, theme, page);
                    data.Add(2000, 1100, theme, page);
                }
            }

            return data;
        }
    }

    [Theory(Timeout = 180_000)]
    [MemberData(nameof(CaptureCases))]
    public async Task ThePagesAreCapturedInEveryPaletteAndCutNothingSilently(uint width, uint height, UiThemeState theme, string page)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = await CaptureAsync(ct);
        if (page == "finished-masters")
        {
            // What another program made of the night, beside the frames it made it of (#682).
            foreach (var (name, kind, exposure) in new[] { ("MF-IG_1600.0-E_2.0s-ZWO_ASI2600MC_Pro-6248x4176-all_channels-session_1", "MasterFlat", 2.0),
                ("MD-IG_1600.0-E_60.0s-ZWO_ASI2600MC_Pro-6248x4176-all_channels-session_1", "MasterDark", 60.0), ("BPM-ZWO_ASI2600MC_Pro-6248x4176", "BadPixelMap", 60.0) })
            {
                FinishedMasterTests.WriteFinished(Path.Combine(capture, "proc"), name, kind, exposure, static (_, _) => 0.5f, days: 217, instrument: "ASI2600MC");
            }
        }

        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            await using var e2e = await StartAtImportAsync(1f, capture, ct, width, height);
            if (page == "finished-masters")
            {
                e2e.Click(e2e.Region($"Group:{e2e.State.Import.ShouldNotBeNull().Capture.ShouldNotBeNull().Groups.ToList().FindIndex(static g => g.Kind == DetectedGroupKind.Flats && g.Files.Any(static f => f.IsFinishedMaster))}"));
            }
            else if (page == "needs-a-look")
            {
                e2e.Click(e2e.Region($"Group:{GroupIndex(e2e, DetectedGroupKind.NeedsALook)}"));
            }
            else if (page == "workflow")
            {
                await GoToWorkflowAsync(e2e, ct);
            }

            Keep(e2e, $"workbench-new-{page}-{width}x{height}-{theme}");
            AssertNothingCutSilently(e2e);
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    public static TheoryData<uint, uint, UiThemeState> InventoryCases => new()
    {
        { 1280, 800, UiThemeState.Light },
        { 1280, 800, UiThemeState.Dark },
        { 1280, 800, UiThemeState.Night },
        { 2000, 1100, UiThemeState.Light },
        { 2000, 1100, UiThemeState.Dark },
        { 2000, 1100, UiThemeState.Night },
    };

    // The inventory while it reads (progress line, button disabled), the inventory of a two-object folder with a file of unknown kind,
    // and the frame group panel grading the lights in the background. Rendered at both sizes in every palette and kept (to
    // PILOT_TEST_CAPTURE when set, else beside the test binary, under TIANWEN_KEEP_TEST_OUTPUT=1) to be looked at.
    [Theory(Timeout = 180_000)]
    [MemberData(nameof(InventoryCases))]
    public async Task TheInventoryAndTheGradingPanelRenderAtBothSizesInEveryPalette(uint width, uint height, UiThemeState theme)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = await CaptureAsync(ct);
        var folder = capture;
        for (var i = 1; i <= 3; i++)
        {
            Write(folder, $"M31_Andromeda_Galaxy_light_120s_-5C_{i:0000}.fits", FrameType.Light, 120, 300, stars: true, target: "M 31 Andromeda Galaxy");
        }

        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            await using (var reading = WorkbenchE2E.Start(1f, Runner(), Catalog(), width, height))
            {
                reading.State.Import = new WorkbenchImport(folder) { Detecting = true, HeaderProgress = (312, 540) };
                reading.State.Stage = WorkbenchStage.Import;
                reading.State.NeedsRedraw = true;
                reading.Frame();
                Keep(reading, $"workbench-import-reading-{width}x{height}-{theme}");
            }

            await using var e2e = await StartAtImportAsync(1f, folder, ct, width, height);
            e2e.State.Import!.Capture!.Groups.Count(static g => g.Kind == DetectedGroupKind.Lights).ShouldBe(3, "two objects, the first at two exposures");
            Keep(e2e, $"workbench-import-done-{width}x{height}-{theme}");
            AssertNothingCutSilently(e2e);
            e2e.Click(e2e.Region($"Group:{GroupIndex(e2e, DetectedGroupKind.NeedsALook)}"));
            Keep(e2e, $"workbench-import-needs-a-look-{width}x{height}-{theme}");
            AssertNothingCutSilently(e2e);

            e2e.Actions.UseWorkflow(BuiltInWorkflows.QuickLook);
            await e2e.PumpUntilAsync(() => e2e.State.Stage == WorkbenchStage.Workbench && e2e.State.View is not null && !e2e.State.IsReading, "the project", ct);
            await e2e.PumpUntilAsync(() => e2e.State.Frames?.Capture is not null, "the frames", ct);
            e2e.Actions.SelectFrames("Lights");
            await e2e.PumpUntilAsync(() => GradeSettled(e2e), "the Grade step", ct);
            e2e.State.NeedsRedraw = true;
            e2e.Frame();
            Keep(e2e, $"workbench-frames-graded-{width}x{height}-{theme}");
            // Mid-run, as the panel shows it while it works.
            // The line is Inspect's and is drawn only while a light waits for the run, so the lights are unmeasured as they are mid-run:
            // no readings yet, and the panel asks the Lib as the first look at the Lights does.
            await e2e.PumpUntilAsync(() => !e2e.State.Inspecting, "the inspection asked at the grading's end", ct);
            e2e.State.Grading = (3, 8);
            e2e.State.LightReadings = e2e.State.LightReadings.Clear();
            e2e.Actions.RequestInspection();
            await e2e.PumpUntilAsync(() => !e2e.State.Inspecting, "the inspection with no readings", ct);
            e2e.State.NeedsRedraw = true;
            e2e.Frame();
            // The line wraps in the panel, so it is read as the panel's words with the runs of spaces closed up.
            var panelWords = string.Join(' ', e2e.PanelText().Split(' ', StringSplitOptions.RemoveEmptyEntries));
            panelWords.ShouldContain("Grade is running: 3 of 8 lights", Case.Insensitive, $"the panel said: {panelWords}; inspection rows: {e2e.State.Inspection.Length}, inspecting: {e2e.State.Inspecting}");
            Keep(e2e, $"workbench-frames-grading-{width}x{height}-{theme}");
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    // The project's Grade step has settled: its run is over and the status says where it stands (#2649: the window's one grading path).
    private static bool GradeSettled(WorkbenchE2E e2e)
        => !e2e.Actions.Jobs.IsRunning && !e2e.State.IsReading
            && e2e.State.View?.Reports.SelectMany(static image => image.Steps).FirstOrDefault(static step => step.Operation == GradeOperation.Id)
                is { State: StepState.Kept or StepState.Ran or StepState.Refused };

    // Grades are one capture's: after A's lights are graded, B (the same file names in another folder) is graded on its own and
    // none of A's verdicts lands on B's files by place.
    [Fact(Timeout = 180_000)]
    public async Task AnotherCapturesLightsAreGradedAgainAndShowNoneOfTheFirstCapturesGrades()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = await CaptureAsync(ct);
        var b = await CaptureAsync(ct);
        await using var e2e = await StartAtImportAsync(1f, a, ct);
        e2e.Actions.UseWorkflow(BuiltInWorkflows.QuickLook);
        await e2e.PumpUntilAsync(() => e2e.State.Stage == WorkbenchStage.Workbench && e2e.State.View is not null && !e2e.State.IsReading, "project A", ct);
        await e2e.PumpUntilAsync(() => e2e.State.Frames?.Capture is not null, "A's frames", ct);
        e2e.Actions.SelectFrames("Lights");
        await e2e.PumpUntilAsync(() => GradeSettled(e2e), "A's Grade step", ct);
        // A verdict for each of A's lights, marked so that one landing on a file of B by its place is seen. (The synthetic lights
        // may find too few stars for a grade of their own; what matters is that A's verdicts are A's.)
        var marked = new DetectedGrade(-42f, default);
        e2e.State.LightGrades = e2e.State.Frames.ShouldNotBeNull().Capture.ShouldNotBeNull().Groups
            .Where(static g => g.Kind == DetectedGroupKind.Lights).SelectMany(static g => g.Files)
            .ToImmutableDictionary(static f => f.Place, _ => marked, StringComparer.OrdinalIgnoreCase);
        e2e.State.LightGrades.ShouldNotBeEmpty("premise: A has lights");

        e2e.FakeFolderPicks(b);
        e2e.Click(e2e.RegionOfLabel("New project"));
        await e2e.PumpUntilAsync(() => e2e.State.Stage == WorkbenchStage.Import && e2e.State.Import is { Capture: not null, Detecting: false }, "B's Import page", ct);
        e2e.Actions.UseWorkflow(BuiltInWorkflows.QuickLook);
        var bFolder = Path.GetFullPath(b);
        await e2e.PumpUntilAsync(() => e2e.State.Frames is { Capture: not null } f && string.Equals(Path.GetFullPath(f.Folder), bFolder, StringComparison.OrdinalIgnoreCase),
            "B's frames", ct);
        e2e.Actions.SelectFrames("Lights");
        await e2e.PumpUntilAsync(() => GradeSettled(e2e), "B's Grade step", ct);

        e2e.State.LightGrades.Values.ShouldNotContain(marked, "B is graded on its own, never with A's verdicts");
        e2e.State.Frames.ShouldNotBeNull().Groups.SelectMany(static g => g.Details).Select(static f => f.Grade).ShouldNotContain((DetectedGrade?)marked);
    }

    // Close project lets go of what belongs to the project: its grading and verdicts, a workflow switch it asked about. The next project
    // is graded afresh and has no switch pending (#2581).
    [Fact(Timeout = 180_000)]
    public async Task ClosingAProjectDropsItsGradesAndPendingSwitchSoTheNextProjectStartsClean()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = await CaptureAsync(ct);
        var b = await CaptureAsync(ct);
        await using var e2e = await StartAtImportAsync(1f, a, ct);
        e2e.Actions.UseWorkflow(BuiltInWorkflows.QuickLook);
        await e2e.PumpUntilAsync(() => e2e.State.Stage == WorkbenchStage.Workbench && e2e.State.View is not null && !e2e.State.IsReading, "project A", ct);
        await e2e.PumpUntilAsync(() => e2e.State.Frames?.Capture is not null, "A's frames", ct);
        e2e.Actions.SelectFrames("Lights");
        await e2e.PumpUntilAsync(() => GradeSettled(e2e), "A's Grade step", ct);
        var marked = new DetectedGrade(-42f, default);
        e2e.State.LightGrades = e2e.State.Frames.ShouldNotBeNull().Capture.ShouldNotBeNull().Groups
            .Where(static g => g.Kind == DetectedGroupKind.Lights).SelectMany(static g => g.Files)
            .ToImmutableDictionary(static f => f.Place, _ => marked, StringComparer.OrdinalIgnoreCase);
        e2e.State.PendingSwitch = new WorkbenchSwitch("quick-look", 1);
        e2e.State.Asked = new WorkbenchAsked(e2e.State.View.ShouldNotBeNull().Folder, null, Select: 0, Run: true);

        e2e.Click(e2e.RegionOfLabel("Close project"));
        await e2e.PumpUntilAsync(() => e2e.Actions.OnHome, "Home", ct);

        e2e.State.LightsGraded.ShouldBeFalse("the next project's lights are graded");
        e2e.State.LightGrades.ShouldBeEmpty("A's verdicts are gone");
        e2e.State.Grading.ShouldBe((0, 0));
        e2e.State.PendingSwitch.ShouldBeNull("a switch A asked about is not applied to B");
        e2e.State.Asked.ShouldBeNull("neither is the run a ▶ asked for");

        e2e.FakeFolderPicks(b);
        e2e.Click(e2e.Region(WorkbenchScreen<RgbaImage>.HomeNewHit));
        await e2e.PumpUntilAsync(() => e2e.State.Stage == WorkbenchStage.Import && e2e.State.Import is { Capture: not null, Detecting: false }, "B's Import page", ct);
        e2e.Actions.UseWorkflow(BuiltInWorkflows.QuickLook);
        var bFolder = Path.GetFullPath(b);
        await e2e.PumpUntilAsync(() => e2e.State.Frames is { Capture: not null } f && string.Equals(Path.GetFullPath(f.Folder), bFolder, StringComparison.OrdinalIgnoreCase),
            "B's frames", ct);
        e2e.Actions.SelectFrames("Lights");
        await e2e.PumpUntilAsync(() => GradeSettled(e2e), "B's Grade step", ct);

        e2e.State.LightGrades.Values.ShouldNotContain(marked, "B is graded on its own");
        e2e.State.PendingSwitch.ShouldBeNull();
    }

    // A comet folder with no track: the Import page says "a comet" on the object's group, and the Workflow page puts Comet first, preselected,
    // with the line that the track is fetched when the project is made. Both sizes in every palette, kept to be looked at.
    [Theory(Timeout = 180_000)]
    [MemberData(nameof(InventoryCases))]
    public async Task ACometFolderIsShownAsACometAndTheCometWorkflowIsFirstAtBothSizesInEveryPalette(uint width, uint height, UiThemeState theme)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await CaptureAsync(ct);
        File.Delete(Path.Combine(folder, "10P.track.json"));
        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            await using var e2e = await StartAtImportAsync(1f, folder, ct, width, height);
            e2e.State.Import!.Capture!.Groups.Where(static g => g.Kind == DetectedGroupKind.Lights).ShouldAllBe(static g => g.IsComet);
            string.Concat(e2e.Texts().Select(static t => t.Text)).ShouldContain("Lights · a comet · ", customMessage: "the object's group says it is a comet, without a stray comma where the object's name was");
            Keep(e2e, $"workbench-import-comet-{width}x{height}-{theme}");
            AssertNothingCutSilently(e2e);

            await GoToWorkflowAsync(e2e, ct);
            e2e.State.Import.ChosenWorkflow.ShouldBe(BuiltInWorkflows.CometColour, "the comet workflow is the one to choose for this folder");
            e2e.State.Import.Workflows.First(static w => w.Answer.Fit.Fits).Id.ShouldBe(BuiltInWorkflows.CometColour, "and it is listed first");
            string.Concat(e2e.Texts().Select(static t => t.Text)).ShouldContain("Horizons");
            Keep(e2e, $"workbench-workflow-comet-{width}x{height}-{theme}");
            AssertNothingCutSilently(e2e);
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    // A night through a filter for hydrogen and oxygen: the Workflow page puts the workflow for its two lines first, preselected, says why it fits, and previews its steps with
    // the lines apart after the balance and the palette at the end. Both sizes in every palette, kept to be looked at.
    [Theory(Timeout = 180_000)]
    [MemberData(nameof(InventoryCases))]
    public async Task ANightThroughAFilterForTwoLinesIsOfferedTheNarrowbandWorkflowFirstAtBothSizesInEveryPalette(uint width, uint height, UiThemeState theme)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Path.Combine(_folders.Create("capture-").FullName, "m8");
        for (var i = 1; i <= 5; i++)
        {
            Write(folder, $"M8_light_60s_{i:0000}.fits", FrameType.Light, 60, 300, stars: true, target: "M 8", filter: "Optolong L-Ultimate 3nm");
        }

        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            await using var e2e = await StartAtImportAsync(1f, folder, ct, width, height);
            await GoToWorkflowAsync(e2e, ct);

            e2e.State.Import.ShouldNotBeNull().ChosenWorkflow.ShouldBe(BuiltInWorkflows.NarrowbandColour);
            var texts = e2e.Texts().Select(static t => t.Text).ToList();
            string.Concat(texts).ShouldContain("which passes hydrogen");
            texts.ShouldContain("Lines apart");
            texts.IndexOf("White balance").ShouldBeLessThan(texts.IndexOf("Lines apart"));
            Keep(e2e, $"workbench-workflow-narrowband-{width}x{height}-{theme}");
            AssertNothingCutSilently(e2e);
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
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
        Directory.CreateDirectory(string.IsNullOrEmpty(to) ? AppContext.BaseDirectory : to);
        File.WriteAllBytes(Path.Combine(string.IsNullOrEmpty(to) ? AppContext.BaseDirectory : to, name + ".png"),
            Helpers.DisplayImageWriter.EncodePng(surface.Pixels, (int)surface.Width, (int)surface.Height));
    }
}

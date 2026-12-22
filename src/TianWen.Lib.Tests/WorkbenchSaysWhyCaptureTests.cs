using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using NSubstitute;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Astrometry.Comets;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.BackgroundExtraction;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Workbench;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The states of <c>tianwen-edit</c>'s window that say why, looked at and not only asserted: the frames a stack leaves out under their reasons,
/// a refused Reject beside the lights, what a switch of workflow could not bring along, the white balance's one everyday setting, a project
/// with no picture, and an image whose file was moved. Narrow and wide in every palette, with names as long as a capture program writes them; kept as PNGs under
/// <c>TIANWEN_KEEP_TEST_OUTPUT=1</c>, beside the test binary. What each state says is <see cref="WorkbenchProjectOnShowTests"/>'s to check; here
/// it is that every word of it can be read: nothing cut without its whole text on hover, and enough contrast on the fill it is drawn on.
/// </summary>
/// <remarks>In the theme collection: it applies a palette, which is process-wide state (<c>ThemeCollectionSourceTests</c>).</remarks>
[Collection(ThemeCollection.Name)]
public sealed class WorkbenchSaysWhyCaptureTests : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    public static TheoryData<uint, uint, float, UiThemeState, string> Cases
    {
        get
        {
            var data = new TheoryData<uint, uint, float, UiThemeState, string>();
            foreach (var state in new[] { "files", "refused", "switched", "white-balance", "no-picture", "moved" })
            {
                foreach (var theme in new[] { UiThemeState.Light, UiThemeState.Dark, UiThemeState.Night })
                {
                    data.Add(1280, 800, 1f, theme, state);
                    data.Add(2000, 1100, 1f, theme, state);
                }

                // The narrow window again on a screen of another scale.
                data.Add(1920, 1200, 1.5f, UiThemeState.Dark, state);
            }

            return data;
        }
    }

    // Every operation the built-in colour workflows write, with nothing here to serve the two a model serves.
    internal static OperationCatalog Catalog() => new(
    [
        new CalibrateOperation(),
        new GradeOperation(),
        new StackOperation(),
        new CometStackOperation(),
        new CropOperation(),
        new GradientOperation(Substitute.For<IBackgroundExtractor>(), Substitute.For<IGradientCorrector>()),
        new WhiteBalanceOperation(),
        new DeblurOperation(),
        new RemoveStarsOperation(),
        new DenoiseOperation(),
        new AddStarsOperation(),
        new BlendOperation(),
        new StretchOperation(),
    ]);

    private static string Light(int i) => $"10PTempel2_ASI2600MC-Pro_IDAS-LPS-D3_light_60s_gain100_-5C_2026-11-02T20-{i:00}-00_{i:0000}.fits";

    // Eight lights of a comet with darks of their own exposure and three of another, which no group of lights takes.
    private async Task<string> CaptureAsync(CancellationToken ct)
    {
        var capture = Path.Combine(_folders.Create("capture-").FullName, "10p_tempel_night_with_a_long_folder_name");
        for (var i = 1; i <= 8; i++)
        {
            WorkbenchSettingsEditTests.WriteFrame(Path.Combine(capture, "Lights"), Light(i), FrameType.Light, 60);
        }

        for (var i = 1; i <= 3; i++)
        {
            WorkbenchSettingsEditTests.WriteFrame(Path.Combine(capture, "Darks"), $"dark_60s_gain100_-5C_{i:0000}.fits", FrameType.Dark, 60);
            WorkbenchSettingsEditTests.WriteFrame(Path.Combine(capture, "Darks"), $"dark_180s_gain100_-5C_{i:0000}.fits", FrameType.Dark, 180);
        }

        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        return capture;
    }

    private static Task SettleAsync(WorkbenchE2E e2e, CancellationToken ct)
        => e2e.PumpUntilAsync(() => e2e.State is { IsReading: false, Inspecting: false, Calibrating: false } && !e2e.Actions.Jobs.IsRunning, "nothing to be under way", ct);

    // Two lights picked in the panel, and Reject pressed.
    private static async Task RejectTwoAsync(WorkbenchE2E e2e, CancellationToken ct, Action? beforeThePress = null)
    {
        e2e.Click(e2e.Region("Frames:Lights"));
        await SettleAsync(e2e, ct);
        e2e.Actions.SelectInspected("Lights/" + Light(2), InputModifier.None);
        e2e.Actions.SelectInspected("Lights/" + Light(5), InputModifier.Ctrl);
        await SettleAsync(e2e, ct);
        beforeThePress?.Invoke();
        e2e.Actions.RejectWaits.ShouldBeNull("premise: Reject is offered");
        e2e.Click(e2e.Region("InspectReject"));
        await SettleAsync(e2e, ct);
    }

    [Theory(Timeout = 240_000)]
    [MemberData(nameof(Cases))]
    public async Task EveryWordOfWhyCanBeRead(uint width, uint height, float dpiScale, UiThemeState theme, string state)
    {
        var ct = TestContext.Current.CancellationToken;
        GuiTheme.Apply(theme, desktopIsDark: true);
        try
        {
            var catalog = Catalog();
            await using var e2e = WorkbenchE2E.Start(dpiScale, new WorkbenchRunner(catalog), catalog, width, height);
            e2e.Viewer.PaintsPicture = true;
            string[] says;
            switch (state)
            {
                case "files":
                    await e2e.OpenProjectAsync(WorkbenchProjects.WorkdirOf(await CaptureAsync(ct)), ct);
                    await RejectTwoAsync(e2e, ct);
                    e2e.SelectStepOf(StackOperation.Id);
                    e2e.Actions.ChooseView(WorkbenchViewKind.Files);
                    await SettleAsync(e2e, ct);
                    says = ["Left out: by you", "Left out: no group of lights takes it"];
                    break;
                case "refused":
                {
                    var capture = await CaptureAsync(ct);
                    await e2e.OpenProjectAsync(WorkbenchProjects.WorkdirOf(capture), ct);
                    // One of the two is deleted in the file manager before the press.
                    await RejectTwoAsync(e2e, ct, () => File.Delete(Path.Combine(capture, "Lights", Light(2))));
                    says = ["The lights were not left out:", "is not a file of the capture"];
                    break;
                }

                case "switched":
                    e2e.Actions.FetchTrack = static (_, _) => Task.FromResult<(CometTrack? Track, string? Refusal)>((null, "JPL Horizons did not answer in time"));
                    await e2e.OpenProjectAsync(WorkbenchProjects.WorkdirOf(await CaptureAsync(ct)), ct);
                    e2e.Actions.SwitchWorkflow(BuiltInWorkflows.CometColour);
                    // A project no workflow wrote asks first.
                    e2e.Actions.ConfirmSwitch();
                    await SettleAsync(e2e, ct);
                    says = ["The comet stack waits for the comet's track.", "The comet's track was not fetched: JPL Horizons did not answer in time.",
                        "Without Deblur: it needs RC-Astro's BlurXTerminator, installed and licensed, on this computer."];
                    break;
                case "white-balance":
                {
                    var folder = _folders.Create("balance-").FullName;
                    var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
                    await WorkbenchProjectFile.WriteAsync(folder,
                        WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master, WorkbenchFixtures.Edit(WhiteBalanceOperation.Id, new JsonObject { ["optional"] = true }))), ct);
                    await e2e.OpenProjectAsync(folder, ct);
                    e2e.SelectStepOf(WhiteBalanceOperation.Id);
                    await SettleAsync(e2e, ct);
                    says = ["Go on without one"];
                    break;
                }

                case "moved":
                {
                    // Its master is taken away after the project was made, from a folder with a name of its own.
                    var folder = _folders.Create("moved-").FullName;
                    var masters = Directory.CreateDirectory(Path.Combine(folder, "masters of the winter season, reprocessed with the new flats")).FullName;
                    var master = WorkbenchFixtures.WriteMaster(masters, "10P_Tempel_2_60s_gain100_-5C_IDAS-LPS-D3_2026-11-02_integrated_autocrop_linear", WorkbenchFixtures.Master(seed: 1));
                    await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("10P_60s", master)), ct);
                    File.Delete(master);
                    await e2e.OpenProjectAsync(folder, ct);
                    await SettleAsync(e2e, ct);
                    says = ["10P_60s: its file is not there:", "The original is not there:"];
                    break;
                }

                default:
                {
                    // A project with a picture, then one that cannot be read.
                    var folder = _folders.Create("picture-").FullName;
                    var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
                    await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master)), ct);
                    await e2e.OpenProjectAsync(folder, ct);
                    await SettleAsync(e2e, ct);
                    var broken = _folders.Create("broken-").FullName;
                    await File.WriteAllTextAsync(WorkbenchProjectFile.PathIn(broken), "{ this is no project", ct);
                    await e2e.OpenProjectAsync(broken, ct);
                    await SettleAsync(e2e, ct);
                    says = ["There is no picture to show here."];
                    break;
                }
            }

            Keep(e2e, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"workbench-why-{state}-{width}x{height}-{theme}{(dpiScale == 1f ? string.Empty : $"-dpi{dpiScale}")}"));
            foreach (var sentence in says)
            {
                Reads(e2e, sentence, theme);
            }

            NothingIsCutSilently(e2e);
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, desktopIsDark: true);
        }
    }

    // The sentence is painted, and each of its words has the contrast its palette is held to against the fill it is drawn on. A sentence is painted
    // a word a piece, one after the other.
    private static void Reads(WorkbenchE2E e2e, string sentence, UiThemeState theme)
    {
        var inks = e2e.TextInks().SelectMany(static each => each.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(word => (Word: word, each.Bounds, each.Ink))).ToArray();
        var words = sentence.Split(' ');
        var at = Enumerable.Range(0, Math.Max(0, inks.Length - words.Length + 1))
            .FirstOrDefault(i => words.Select((word, k) => string.Equals(inks[i + k].Word, word, StringComparison.Ordinal)).All(static same => same), -1);
        at.ShouldBeGreaterThanOrEqualTo(0, $"the window does not say '{sentence}'");
        var floor = theme == UiThemeState.Night ? 3.0 : 4.5;
        foreach (var (word, bounds, ink) in inks.Skip(at).Take(words.Length))
        {
            var fill = WorkbenchCaptureTests.PixelAt(e2e, Math.Max(0, (int)bounds.X - 1), (int)bounds.Y + 1);
            WorkbenchCaptureTests.Contrast(ink, fill).ShouldBeGreaterThanOrEqualTo(floor, $"'{word}' of '{sentence}' against the fill it is drawn on");
        }
    }

    private static void NothingIsCutSilently(WorkbenchE2E e2e)
    {
        e2e.TextsPastTheirFlow().ShouldBeEmpty();
        var regions = e2e.Regions();
        foreach (var (full, shown, bounds) in e2e.Host.Screen.CutTexts())
        {
            var (cx, cy) = (bounds.X + (bounds.Width / 2f), bounds.Y + (bounds.Height / 2f));
            // A frame is listed by its place, with forward slashes on every computer, and its hover text is its path on this one.
            regions.Where(r => cx >= r.X && cx <= r.X + r.Width && cy >= r.Y && cy <= r.Y + r.Height && r.Tooltip is not null)
                .ShouldContain(r => r.Tooltip!.Replace('\\', '/').Contains(full.Replace('\\', '/'), StringComparison.Ordinal), $"'{full}' is shown as '{shown}' and carries its whole text on hover");
        }
    }

    // Kept output only (TIANWEN_KEEP_TEST_OUTPUT=1): the render beside the test binary, to be looked at.
    private static void Keep(WorkbenchE2E e2e, string name)
    {
        if (Environment.GetEnvironmentVariable("TIANWEN_KEEP_TEST_OUTPUT") == "1")
        {
            var surface = e2e.Renderer.Surface;
            File.WriteAllBytes(Path.Combine(AppContext.BaseDirectory, name + ".png"),
                Helpers.DisplayImageWriter.EncodePng(surface.Pixels, (int)surface.Width, (int)surface.Height));
        }
    }
}

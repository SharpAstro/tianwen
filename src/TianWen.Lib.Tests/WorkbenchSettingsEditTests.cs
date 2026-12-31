using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The panel beside the project tree as controls (#2553 section 3), driven through the real host at DPI 1 and 1.5: every kind of setting the
/// Lib derives from an operation's JSON contract (a checkbox for on/off, a dropdown for one of a few, a field for a number) edits and
/// saves into <c>project.json</c>, the step's key changes so the runner answers it as not made (stale), a step is switched off and on, a
/// frame group's file list reassigns through the Lib routine, and a click on a file shows it on the canvas.
/// </summary>
[Collection("Viewer")]
public sealed class WorkbenchSettingsEditTests : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static OperationCatalog Catalog() => new([new KnobOperation()]);

    private static WorkbenchRunner Runner() => new(Catalog());

    // Two knob steps of the image "m", both made, so a change to the first is seen as stale on both.
    private async Task<string> MadeProjectAsync(string name)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create(name + "-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder,
            WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master, WorkbenchFixtures.Edit(KnobOperation.Id), WorkbenchFixtures.Edit(KnobOperation.Id))), ct);
        (await Runner().RunAsync(folder, new WorkbenchRunOptions { Image = "m", Through = 1 }, ct)).Refusal.ShouldBeNull();
        return folder;
    }

    private static async Task<WorkbenchE2E> OpenAndSelectFirstAsync(float dpi, string folder, CancellationToken ct)
    {
        var e2e = WorkbenchE2E.Start(dpi, Runner(), Catalog(), height: 1500);
        await e2e.OpenProjectAsync(folder, ct);
        e2e.Click(e2e.StepCells()[0]);
        await e2e.PumpUntilAsync(() => e2e.State.SelectedStep == 0 && e2e.State.Plan is { Index: 0 }, "step 1 to be selected", ct);
        // The settings past the everyday ones are folded under More settings: opened as a person does, so every kind of control is drawn.
        if (e2e.Texts().Where(static t => t.Text.StartsWith("More settings", StringComparison.Ordinal)).Select(static t => t.Bounds).FirstOrDefault() is { Width: > 0 } more)
        {
            e2e.Click(more);
        }

        return e2e;
    }

    private static async Task<JsonObject> SettingsOfFirstAsync(string folder, CancellationToken ct)
        => (await WorkbenchProjectFile.ReadAsync(folder, ct)).Project!.Images[0].Edits[0].Settings ?? [];

    private static async Task<ImmutableArray<StepReport>> StatusAsync(string folder, CancellationToken ct)
        => (await Runner().StatusAsync(folder, "m", ct)).Images.Single().Steps;

    private static async Task SettleStaleAsync(WorkbenchE2E e2e, CancellationToken ct)
        => await e2e.PumpUntilAsync(() => !e2e.State.IsReading && e2e.State.View?.Image?.Steps[0].State is StepState.WillRun, "the runner to answer the step as not made", ct);

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task EveryKindOfSettingIsAControlTheLibDerivedFromTheOperationsContract(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await MadeProjectAsync("kinds");
        await using var e2e = await OpenAndSelectFirstAsync(dpi, folder, ct);

        var kinds = OperationSettingsForm.Describe(new KnobOperation()).ToDictionary(static f => f.Name, static f => f.Kind);
        kinds.ShouldBe(new Dictionary<string, OperationSettingKind>
        {
            ["flag"] = OperationSettingKind.Bool,
            ["mode"] = OperationSettingKind.Choice,
            ["pace"] = OperationSettingKind.Choice,
            ["count"] = OperationSettingKind.Integer,
            ["gain"] = OperationSettingKind.Number,
            ["extra"] = OperationSettingKind.Number,
            ["marks"] = OperationSettingKind.Other,
        });
        OperationSettingsForm.Describe(new KnobOperation()).Single(static f => f.Name == "mode").Choices.ShouldBe(["Fast", "Thorough"]);

        e2e.Regions().Any(r => r.Result is HitResult.ButtonHit { Action: "Setting:flag" }).ShouldBeTrue("a bool is a checkbox");
        e2e.Regions().Any(r => r.Result is HitResult.ButtonHit { Action: "Setting:m:0:mode" }).ShouldBeTrue("a choice is a dropdown");
        var inputs = new List<TextInputState>();
        e2e.Host.Screen.CollectRegisteredTextInputs(inputs);
        inputs.Count.ShouldBe(3, "a whole number, a number and a number that may be left out are fields");
        e2e.PanelText().ShouldContain("Flag");
        e2e.PanelText().ShouldNotContain("SETTINGS", Case.Sensitive, "the mockup has no Settings heading");
        e2e.PanelText().ShouldContain("GIVES", Case.Sensitive, "a section label is the small dim upper-case one");
    }

    [Fact(Timeout = 120_000)]
    public async Task AListSettingIsCountedOffItsJsonNodeAndNeverShownAsJson()
    {
        // The panel once sniffed the value's first character for '[' and showed the raw JSON on hover.
        var ct = TestContext.Current.CancellationToken;
        var folder = await MadeProjectAsync("list");
        await using (var empty = await OpenAndSelectFirstAsync(1f, folder, ct))
        {
            empty.Actions.SettingControls().Single(static c => c.Field.Name == "marks").Entries.ShouldBe(0, "left out is none");
        }

        var read = (await WorkbenchProjectFile.ReadAsync(folder, ct)).Project.ShouldNotBeNull();
        var image = read.Images[0];
        var edits = image.Edits.SetItem(0, image.Edits[0] with { Settings = new JsonObject { ["marks"] = new JsonArray(1.5, 2.5) } });
        await WorkbenchProjectFile.WriteAsync(folder, read with { Images = [image with { Edits = edits }] }, ct);
        await using var e2e = await OpenAndSelectFirstAsync(1f, folder, ct);

        e2e.Actions.SettingControls().Single(static c => c.Field.Name == "marks").Entries.ShouldBe(2);
        e2e.Regions().ShouldNotContain(static r => r.Tooltip != null && r.Tooltip.Contains("1.5"), "the hover says what the words mean, never the JSON");
        e2e.PanelText().ShouldNotContain("[1.5");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ACheckboxSavesIntoTheProjectAndTheStepReadsStaleFromTheRunnersAnswer(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await MadeProjectAsync("flag");
        var before = await StatusAsync(folder, ct);
        before.Select(static s => s.State).ShouldBe([StepState.Kept, StepState.Kept]);
        await using var e2e = await OpenAndSelectFirstAsync(dpi, folder, ct);

        e2e.Click(e2e.Region("Setting:flag"));
        await SettleStaleAsync(e2e, ct);

        (await SettingsOfFirstAsync(folder, ct))["flag"]!.GetValue<bool>().ShouldBeTrue("the edit is written to project.json");
        var after = await StatusAsync(folder, ct);
        after[0].State.ShouldBe(StepState.WillRun, "its key changed");
        after[1].State.ShouldBe(StepState.WillRun, "and so did the step after it, which takes its result");
        e2e.State.View!.Image!.Steps[0].State.ShouldBe(StepState.WillRun, "the screen shows the runner's answer");
        e2e.Actions.Tree().First(static r => r.Row.EditIndex == 0).Mark.ShouldBe(WorkbenchActions.TreeMarkFor(StepState.WillRun, changed: true), "the tree marks it stale");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ADropdownSavesTheChosenValue(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await MadeProjectAsync("choice");
        await using var e2e = await OpenAndSelectFirstAsync(dpi, folder, ct);

        e2e.Click(e2e.Region("Setting:m:0:mode"));
        e2e.MenuRows().Length.ShouldBe(2, "the menu offers each value of the enum");
        e2e.Click(e2e.MenuRows()[1]);
        await SettleStaleAsync(e2e, ct);

        (await SettingsOfFirstAsync(folder, ct))["mode"]!.GetValue<string>().ShouldBe("Thorough");
        e2e.Actions.SettingControls().Single(static c => c.Field.Name == "mode").Value.ShouldBe("Thorough", "the panel shows what the project now holds");
    }

    [Fact(Timeout = 120_000)]
    public async Task AChoiceThatIsLeftOutSaysSoAndCanBeLeftOutAgain()
    {
        // Its box was empty, and the menu held the values alone, so a value once chosen could not be given back.
        var ct = TestContext.Current.CancellationToken;
        var folder = await MadeProjectAsync("left-out");
        await using var e2e = await OpenAndSelectFirstAsync(1f, folder, ct);
        e2e.PanelText().ShouldContain("By the lights", Case.Sensitive);

        e2e.Click(e2e.Region("Setting:m:0:pace"));
        e2e.MenuRows().Select(row => string.Join(' ', e2e.TextsIn(row))).ShouldBe(["By the lights", "Quick", "Slow"], "left out first, then each value by its name");
        e2e.Click(e2e.MenuRows()[1]);
        await SettleStaleAsync(e2e, ct);
        (await SettingsOfFirstAsync(folder, ct))["pace"].ShouldNotBeNull().GetValue<string>().ShouldBe(nameof(KnobMode.Fast), "the file holds the value, never its name on the screen");
        e2e.PanelText().ShouldContain("Quick", Case.Sensitive);

        e2e.Click(e2e.Region("Setting:m:0:pace"));
        e2e.Click(e2e.MenuRows()[0]);
        await e2e.PumpUntilAsync(() => !e2e.State.IsReading && e2e.State.View?.Image?.Steps[0].State is StepState.Kept, "the step to be the one that was made", ct);
        (await SettingsOfFirstAsync(folder, ct))["pace"].ShouldBeNull("left out again");
        e2e.PanelText().ShouldContain("By the lights", Case.Sensitive);
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task ANumberFieldSavesOnEnterAndARefusedTextSaysWhyAndWritesNothing(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await MadeProjectAsync("number");
        await using var e2e = await OpenAndSelectFirstAsync(dpi, folder, ct);
        var inputs = new List<TextInputState>();
        e2e.Host.Screen.CollectRegisteredTextInputs(inputs);
        var count = inputs.Single(static i => i.Placeholder == "3");

        count.Text = "seven";
        await count.OnCommit!("seven");
        e2e.Frame();
        e2e.State.SettingRefusal.ShouldNotBeNull().ShouldContain("whole number");
        (await SettingsOfFirstAsync(folder, ct)).ContainsKey("count").ShouldBeFalse("nothing was written");
        (await StatusAsync(folder, ct))[0].State.ShouldBe(StepState.Kept, "and the step is still made");

        count.Text = "7";
        await count.OnCommit!("7");
        await SettleStaleAsync(e2e, ct);
        (await SettingsOfFirstAsync(folder, ct))["count"]!.GetValue<int>().ShouldBe(7);
        e2e.State.SettingRefusal.ShouldBeNull();
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheOnOffSwitchesTheStepOffAndTheStepsAfterItTakeItsInput(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await MadeProjectAsync("switch");
        await using var e2e = await OpenAndSelectFirstAsync(dpi, folder, ct);

        e2e.Click(e2e.Region(WorkbenchScreen<RgbaImage>.StepSwitchHit));
        await e2e.PumpUntilAsync(() => !e2e.State.IsReading && e2e.State.View?.Image?.Steps[0].State is StepState.Off, "the runner to answer the step as off", ct);

        (await WorkbenchProjectFile.ReadAsync(folder, ct)).Project!.Images[0].Edits[0].Enabled.ShouldBeFalse();
        (await StatusAsync(folder, ct))[0].State.ShouldBe(StepState.Off);
        string.Join(' ', e2e.PanelText().Split(' ', StringSplitOptions.RemoveEmptyEntries)).ShouldContain("Switch it on", Case.Insensitive, "the panel says what fixes it");

        e2e.Click(e2e.Region(WorkbenchScreen<RgbaImage>.StepSwitchHit));
        await e2e.PumpUntilAsync(() => !e2e.State.IsReading && e2e.State.View?.Image?.Steps[0].State is not StepState.Off, "the step to be on again", ct);
        (await WorkbenchProjectFile.ReadAsync(folder, ct)).Project!.Images[0].Edits[0].Enabled.ShouldBeTrue();
        (await StatusAsync(folder, ct))[0].State.ShouldBe(StepState.Kept, "its earlier result is found in the store");
    }

    [Fact(Timeout = 120_000)]
    public async Task TheCommandLineIsFoldedAwayUntilItIsAsked()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await MadeProjectAsync("fold");
        await using var e2e = await OpenAndSelectFirstAsync(1f, folder, ct);

        e2e.PanelText().ShouldContain("Command line");
        e2e.Texts().ShouldNotContain(static t => t.Text == "Copy", "folded");
        e2e.ClickText("Command line ⌄");
        e2e.Texts().ShouldContain(static t => t.Text == "Copy");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task AFileOfAFrameGroupShowsOnTheCanvasAndAReassignGoesThroughTheLib(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = Path.Combine(_folders.Create("capture-").FullName, "night");
        WriteFrame(capture, "dark_0001.fits", FrameType.Dark, 60);
        WriteFrame(capture, "dark_0002.fits", FrameType.Dark, 60);
        WriteFrame(capture, "light_0001.fits", FrameType.Light, 60);
        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        var workdir = WorkbenchProjects.WorkdirOf(capture);
        await using var e2e = WorkbenchE2E.Start(dpi, new WorkbenchRunner(WorkbenchFixtures.CaptureCatalog()), new OperationCatalog([new StackOperation()]), height: 1500);
        await e2e.OpenProjectAsync(workdir, ct);
        await e2e.PumpUntilAsync(() => e2e.State.Frames is { Groups.IsEmpty: false }, "the capture folder to be read", ct);

        e2e.Click(e2e.Region("Frames:Darks"));
        await e2e.PumpUntilAsync(() => e2e.State.Frames?.Groups.First(static g => g.Name == "Darks").Details.Length == 2, "the darks", ct);
        e2e.Frame();
        e2e.Texts().ShouldContain(static t => t.Text.Contains("0001", StringComparison.Ordinal), "the file list, each name without what every file starts with");
        e2e.Texts().ShouldNotContain(static t => t.Text.Contains("dark_0001", StringComparison.Ordinal), "the common prefix is stripped");

        // The mockup's panel: a detail line under the name, the File | Kind | Grade header, the whole name on hover, the footer sentence.
        var lights = e2e.State.Frames!.Groups.First(static g => g.Name == "Darks");
        string Flat(string text) => string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        lights.Detail.ShouldNotBeNullOrWhiteSpace("the group's detail line");
        Flat(e2e.PanelText()).ShouldContain(Flat(lights.Detail), Case.Insensitive, "the detail line is under the group's name");
        var header = e2e.Texts().Where(static t => t.Text is "File" or "Kind" or "Grade").OrderBy(static t => t.Bounds.X).ToArray();
        header.Select(static t => t.Text).ShouldBe(["File", "Kind", "Grade"], "the header of the columns, in order");
        header.Select(static t => t.Bounds.Y).Max().ShouldBe(header.Select(static t => t.Bounds.Y).Min(), 1.5f, "on one row");
        var lightFile = lights.Details.First(static d => d.Place.Contains("dark_0001", StringComparison.Ordinal));
        e2e.Regions().ShouldContain(r => r.Tooltip != null && r.Tooltip.Contains(lightFile.FullPath, StringComparison.Ordinal), "the whole name is on hover");
        Flat(e2e.PanelText()).ShouldContain("Change a file's kind from its menu; a left-out file is not stacked.", Case.Insensitive, "the footer sentence");

        var file = e2e.State.Frames!.Groups.First(static g => g.Name == "Darks").Details.First(static d => d.Place.Contains("dark_0001", StringComparison.Ordinal));
        e2e.Click(e2e.Region("Frame:" + file.Place));
        await e2e.PumpUntilAsync(() => e2e.Controller.Document is { } document && string.Equals(document.FilePath, file.FullPath, StringComparison.OrdinalIgnoreCase),
            "the file to open in the viewer", ct);
        e2e.State.PreviewFrame.ShouldBe(file.FullPath);

        // The top bar says "<target> · <workdir>"; the canvas says what it shows top left and the zoom top right, each on a tag of its own.
        e2e.Frame();
        e2e.Texts().ShouldContain(t => t.Text.StartsWith("10P/Tempel 2 · ", StringComparison.Ordinal) && t.Text.Contains("workdir", StringComparison.Ordinal),
            "the top bar: target, a middle dot, the work folder");
        var canvas = e2e.Host.Screen.CanvasRect;
        var caption = e2e.Texts().Single(t => t.Text.StartsWith("Dark · 60 s", StringComparison.Ordinal) && t.Bounds.X >= canvas.X);
        var zoom = e2e.Texts().Single(t => t.Text.StartsWith("Fit · ", StringComparison.Ordinal) && t.Text.EndsWith(" %", StringComparison.Ordinal));
        caption.Bounds.Y.ShouldBe(zoom.Bounds.Y, 1.5f, "caption and zoom share the top row of the canvas");
        zoom.Bounds.X.ShouldBeGreaterThan(caption.Bounds.X, "the zoom is at the right");

        e2e.Click(e2e.Region(WorkbenchScreen<RgbaImage>.KindHitPrefix + file.Place));
        var rows = e2e.MenuRows();
        var light = WorkbenchActions.KindChoices.ToList().FindIndex(static c => c.Kind == FrameType.Light);
        e2e.Click(rows[light]);
        await e2e.PumpUntilAsync(() => e2e.State.Frames?.Groups.First(static g => g.Name == "Darks").Details.Length == 1, "the file to be a light", ct);
        (await WorkbenchProjects.ReassignmentsAsync(capture, ct)).Single().Kind.ShouldBe(FrameType.Light);
    }

    [Fact(Timeout = 120_000)]
    public async Task TheSelectedFileBlockWordsItsExposureAndTemperatureAsTheImportPageDoes()
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = Path.Combine(_folders.Create("capture-").FullName, "night");
        // A sub-second exposure, so the shared words (1/250 s) differ from a plain number (0.004 s); the fixture's sensor is at -5 °C.
        WriteFrame(capture, "dark_0001.fits", FrameType.Dark, 0.004);
        WriteFrame(capture, "dark_0002.fits", FrameType.Dark, 0.004);
        (await WorkbenchProjects.NewAsync(capture, ct)).Refusal.ShouldBeNull();
        await using var e2e = WorkbenchE2E.Start(1f, new WorkbenchRunner(WorkbenchFixtures.CaptureCatalog()), new OperationCatalog([new StackOperation()]), height: 1500);
        await e2e.OpenProjectAsync(WorkbenchProjects.WorkdirOf(capture), ct);
        await e2e.PumpUntilAsync(() => e2e.State.Frames is { Groups.IsEmpty: false }, "the capture folder to be read", ct);

        var group = e2e.State.Frames!.Groups.First(static g => g.Details.Length == 2);
        e2e.Click(e2e.Region("Frames:" + group.Name));
        e2e.Frame();
        var file = group.Details.First(static d => d.Place.Contains("dark_0001", StringComparison.Ordinal));
        e2e.Click(e2e.Region("Frame:" + file.Place));
        await e2e.PumpUntilAsync(() => e2e.State.PreviewFrame == file.FullPath, "the file to be selected", ct);
        e2e.Frame();

        // Only the words after the block's heading: the group's detail line above it uses the same words and must not answer for it.
        var panel = string.Join(' ', e2e.PanelText().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var at = panel.IndexOf("SELECTED FILE", StringComparison.Ordinal);
        at.ShouldBeGreaterThanOrEqualTo(0, $"the Selected file block; the panel says: {panel}");
        var block = panel[at..];
        block.ShouldContain("1/250 s", Case.Sensitive, "the exposure as CaptureWords.Seconds words it");
        block.ShouldNotContain("0.004 s", Case.Sensitive);
        block.ShouldContain(CaptureWords.Minus + "5 °C", Case.Sensitive, "a true minus (U+2212), as the mockups draw a temperature");
        block.ShouldNotContain("-5 °C", Case.Sensitive);
    }

    [Fact(Timeout = 120_000)]
    public async Task AStepWithNoSettingsSaysSoInDimWordsAndHasNoSettingsHeading()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("plain-").FullName;
        var master = WorkbenchFixtures.WriteMaster(folder, "master", WorkbenchFixtures.Master(seed: 1));
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(WorkbenchFixtures.Picture("m", master, WorkbenchFixtures.Edit("plain"))), ct);
        var catalog = new OperationCatalog([new PlainOperation()]);
        await using var e2e = WorkbenchE2E.Start(1f, new WorkbenchRunner(catalog), catalog, height: 1100);
        await e2e.OpenProjectAsync(folder, ct);

        e2e.Click(e2e.StepCells()[0]);
        await e2e.PumpUntilAsync(() => e2e.State.Plan is { Index: 0 }, "the first step to be selected", ct);
        e2e.Frame();
        var panel = e2e.PanelText();
        var flat = string.Join(' ', panel.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        flat.Contains("This step has no settings to change.", StringComparison.OrdinalIgnoreCase).ShouldBeTrue("the panel says: " + flat);
        e2e.Texts().ShouldNotContain(static t => string.Equals(t.Text, "Settings", StringComparison.OrdinalIgnoreCase), "no heading over the settings");
    }

    // A light holds a sky with a gentle gradient and a few stars, so a stretch has something to show on the canvas; a
    // calibration frame is the flat field it would be. The cards agree with what a capture's file name says: name a file
    // with the gain and the target this writes (gain 100; 10P/Tempel 2 for a light unless objectName says otherwise).
    internal static void WriteFrame(string folder, string name, FrameType type, double exposure, string objectName = "10P/Tempel 2", short gain = 100, float temperature = -5f)
    {
        Directory.CreateDirectory(folder);
        const int width = 96, height = 64;
        var pixels = new float[height, width];
        (float X, float Y, float Peak)[] stars = type == FrameType.Light
            ? [(20.3f, 14.6f, 2400f), (61.8f, 22.2f, 1500f), (44.1f, 47.4f, 3100f), (80.6f, 52.9f, 900f), (11.2f, 50.1f, 1200f)]
            : [];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var value = 300f + (((x * 7) + (y * 13)) % 5);
                if (type == FrameType.Light)
                {
                    value += x * 1.5f + y * 0.8f;
                    foreach (var (sx, sy, peak) in stars)
                    {
                        var r2 = ((x - sx) * (x - sx)) + ((y - sy) * (y - sy));
                        value += peak * MathF.Exp(-r2 / (2f * 1.6f * 1.6f));
                    }
                }

                pixels[y, x] = MathF.Min(value, 4095f);
            }
        }

        var meta = new ImageMeta
        {
            Instrument = "ASI2600MC",
            ExposureStartTime = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero).AddMinutes(Math.Abs(name.GetHashCode()) % 600),
            ExposureDuration = TimeSpan.FromSeconds(exposure),
            FrameType = type,
            PixelSizeX = 3.76f,
            PixelSizeY = 3.76f,
            FocalLength = 1000,
            BinX = 1,
            BinY = 1,
            CCDTemperature = temperature,
            SensorType = SensorType.RGGB,
            ObjectName = type == FrameType.Light ? objectName : string.Empty,
            Gain = gain,
            Offset = 25,
            SensorFullScaleAdu = 4096f,
        };
        new Image(data: [pixels], bitDepth: BitDepth.Int16, maxValue: 4096f, minValue: 0f, pedestal: 0f, imageMeta: meta).WriteToFitsFile(Path.Combine(folder, name));
    }
}

/// <summary>The choices of <see cref="KnobSettings.Mode"/>.</summary>
internal enum KnobMode
{
    Fast,
    Thorough,
}

/// <summary>One setting of every kind the panel makes a control for.</summary>
internal sealed record KnobSettings
{
    public bool Flag { get; set; }

    public KnobMode Mode { get; set; } = KnobMode.Fast;

    public KnobMode? Pace { get; set; }

    public int Count { get; set; } = 3;

    public double Gain { get; set; } = 1.5;

    public float? Extra { get; set; }

    public ImmutableArray<float> Marks { get; set; } = [];
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, UseStringEnumConverter = true)]
[JsonSerializable(typeof(KnobSettings))]
internal sealed partial class KnobJsonContext : JsonSerializerContext
{
}

/// <summary>A stored operation whose settings carry one of each kind; it copies its input, so a run is made and a key is the thing under test.</summary>
internal sealed class KnobOperation : Operation<KnobSettings>
{
    public const string Id = "knob";

    public override OperationDescription Description { get; } = new(
        Id, Version: 1, Title: "Adjust levels", Verb: "none", OperationOutputKind.Stored, ExtraInputs: [],
        Settings:
        [
            new OperationSetting("flag", "Does the flag thing."),
            new OperationSetting("pace", "How long it takes.")
            {
                LeftOut = "By the lights", ValueNames = ImmutableDictionary<string, string>.Empty.Add(nameof(KnobMode.Fast), "Quick").Add(nameof(KnobMode.Thorough), "Slow"),
            },
        ])
    {
        Summary = "Copies the image, with every kind of setting to try.",
    };

    protected override JsonTypeInfo<KnobSettings> SettingsInfo => KnobJsonContext.Default.KnobSettings;

    public override ImmutableArray<string> CommandLine(KnobSettings settings, IReadOnlyList<string> inputs, string output)
        => [Id, .. inputs, "-o", output, "--count", StepCommandLine.Number(settings.Count)];

    public override ValueTask<OperationOutcome> RunAsync(KnobSettings settings, IReadOnlyList<OperationInput> inputs, string outputPath, Action<string>? say,
        CancellationToken cancellationToken)
    {
        if (!inputs[0].TryRead(out var image, out var wcs, out var refusal))
        {
            return ValueTask.FromResult(OperationOutcome.BadInput(refusal));
        }

        OperationOutput.Write(image, outputPath, wcs);
        return ValueTask.FromResult(OperationOutcome.Done);
    }
}

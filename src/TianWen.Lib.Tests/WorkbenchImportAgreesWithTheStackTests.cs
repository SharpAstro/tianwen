using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Dataset;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What the import page says of a capture folder is what the stack does with it: the kind of a file that states none, the master the later
/// steps go on from, how many lights a workflow needs, and which darks are the lights' own camera's. Each was an answer of its own on each
/// side until 2026-12-22.
/// </summary>
[Collection("Imaging")]
public sealed class WorkbenchImportAgreesWithTheStackTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private string NewCapture(string prefix) => Path.Combine(_folders.Create(prefix).FullName, "night");

    // One small capture frame; only its cards matter here.
    private static void Frame(string folder, string name, FrameType type, double seconds = 60, string target = "", float temperature = -10f,
        string camera = "Synth", int minute = 0)
    {
        Directory.CreateDirectory(folder);
        const int width = 48, height = 32;
        var pixels = new float[height, width];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                pixels[y, x] = 300f + (((x * 7) + (y * 13)) % 5);
            }
        }

        var meta = new ImageMeta
        {
            Instrument = camera,
            ExposureStartTime = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero).AddMinutes(minute),
            ExposureDuration = TimeSpan.FromSeconds(seconds),
            FrameType = type,
            PixelSizeX = 3.76f,
            PixelSizeY = 3.76f,
            FocalLength = 1000,
            BinX = 1,
            BinY = 1,
            CCDTemperature = temperature,
            SensorType = SensorType.RGGB,
            ObjectName = target,
            Gain = 100,
            Offset = 25,
            SensorFullScaleAdu = 4096f,
        };
        new Image(data: [pixels], bitDepth: BitDepth.Int16, maxValue: 4096f, minValue: 0f, pedestal: 0f, imageMeta: meta).WriteToFitsFile(Path.Combine(folder, name));
    }

    private static Task<StackingPipeline.FrameScan> ScanAsync(string capture, ImmutableArray<FrameReassignment> reassigned, CancellationToken cancellationToken)
        => StackingPipeline.ScanFramesAsync(capture, outputDir: null, includeIntegrations: false, includeSuspectedCloud: false, reassigned, cancellationToken);

    private static StackingOptions Options(string capture) => StackOperation.OptionsOf(new StackSettings(), capture, string.Empty);

    [Theory]
    [InlineData("Lights/a.fits", FrameType.Light)]
    [InlineData("M31/Darks_2026-10-12/a.fits", FrameType.Dark)]
    [InlineData("Bias/a.fits", FrameType.Bias)]
    [InlineData("Dark Flats/a.fits", FrameType.DarkFlat)]
    [InlineData("Dark Flats 2s/a.fits", FrameType.DarkFlat)]
    [InlineData("Flat Darks Ha/a.fits", FrameType.DarkFlat)]
    [InlineData("flat-darks/a.fits", FrameType.DarkFlat)]
    [InlineData("DarkFlats/a.fits", FrameType.DarkFlat)]
    // The deepest folder that names a kind answers.
    [InlineData("Lights/Flats/a.fits", FrameType.Flat)]
    [InlineData("Lights/M31/a.fits", FrameType.Light)]
    // Two kinds in one name, words that only look like one, and the sky's own dark things say nothing.
    [InlineData("Darks and Flats/a.fits", null)]
    [InlineData("Lights/Darks and Flats/a.fits", null)]
    [InlineData("Flatland/a.fits", null)]
    [InlineData("Gain 100 Offset 30/a.fits", null)]
    [InlineData("Dark Shark/a.fits", null)]
    [InlineData("LDN 1251 Dark Nebula/a.fits", null)]
    [InlineData("a.fits", null)]
    public void AFoldersNameSaysTheKindOfTheFramesInItOnlyWhereItNamesOneKind(string place, FrameType? kind)
        => (FolderFrameKind.Of(place)?.Kind).ShouldBe(kind);

    [Fact(Timeout = 120_000)]
    public async Task AKindReadOffTheFoldersNameIsTheKindTheStackTakesTheFrameFor()
    {
        // The page said "Light" and "Dark", sure of both, and offered a workflow; the stack found no light at all.
        var ct = TestContext.Current.CancellationToken;
        var capture = NewCapture("by-folder-");
        for (var i = 0; i < 5; i++)
        {
            Frame(Path.Combine(capture, "Lights"), $"a_{i}.fits", FrameType.None, target: "M31", minute: i);
            Frame(Path.Combine(capture, "Darks"), $"b_{i}.fits", FrameType.None, minute: 10 + i);
        }

        var detected = await CaptureDetection.DetectAsync(capture, cancellationToken: ct);
        detected.Files.ShouldAllBe(static file => !file.Unsure);
        var facts = WorkflowFacts.From(detected);
        facts.LightCount.ShouldBe(5);
        BuiltInWorkflows.Answer(facts).Single(static answer => answer.Best).Template.Id.ShouldBe(BuiltInWorkflows.DeepSkyColour);

        var scan = await ScanAsync(capture, [], ct);

        scan.Frames.Select(frame => $"{FrameReassignment.PlaceOf(capture, frame.Path)}: {frame.FrameType}").Order(StringComparer.Ordinal).ToArray()
            .ShouldBe(detected.Files.Select(static file => $"{file.Place}: {file.Kind}").Order(StringComparer.Ordinal).ToArray(), "the stack takes each frame for what the page said it is");
        scan.KindsFromFolders.ShouldBe(10, "and its log can say how many it took by their folder");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1, 6)]
    [InlineData(5, 12)]
    public async Task AWorkflowGoesOnFromTheMasterOfMostOfItsLights(int warm, int cold)
    {
        // The first lights at -9 degrees and the rest at -10, a cooler still settling: one lights group on the page and one for each degree in
        // the stack. The later steps named the first light's group, which the stack may not even make.
        var ct = TestContext.Current.CancellationToken;
        var capture = NewCapture("drift-");
        for (var i = 0; i < warm + cold; i++)
        {
            Frame(capture, $"light_{i:D2}.fits", FrameType.Light, target: "M31", temperature: i < warm ? -9f : -10f, minute: i);
        }

        var detected = await CaptureDetection.DetectAsync(capture, cancellationToken: ct);
        detected.Groups.Count(static group => group.Kind == DetectedGroupKind.Lights).ShouldBe(1, "one lights group on the page");
        var plan = StackCalibration.PlanLightGroups(detected.LightFrames, Options(capture));
        foreach (var group in plan.SubGroups)
        {
            output.WriteLine($"the stack makes {group.Slug} of {group.Frames.Count} lights");
        }

        var facts = WorkflowFacts.From(detected);

        var most = plan.SubGroups.MaxBy(static group => group.Frames.Count).ShouldNotBeNull();
        most.Frames.Count.ShouldBe(cold);
        facts.LightSlug.ShouldBe(most.Slug, $"the stack makes: {string.Join(", ", plan.SubGroups.Select(static group => group.Slug))}");
        facts.StackedLights.ShouldBe(cold);
        facts.TargetName.ShouldBe("M31");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task AWorkflowThatStacksFitsOnlyWhereTheStackHasAGroupToStack(int lights)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = NewCapture("few-");
        for (var i = 0; i < lights; i++)
        {
            Frame(capture, $"light_{i}.fits", FrameType.Light, target: "M31", minute: i);
        }

        var detected = await CaptureDetection.DetectAsync(capture, cancellationToken: ct);
        var stacks = StackCalibration.PlanLightGroups(detected.LightFrames, Options(capture)).SubGroups.Count > 0;
        stacks.ShouldBe(lights >= StackCalibration.MinSubGroupFrames, "premise");
        var answers = BuiltInWorkflows.Answer(WorkflowFacts.From(detected));

        foreach (var id in new[] { BuiltInWorkflows.QuickLook, BuiltInWorkflows.DeepSkyColour })
        {
            var fit = answers.Single(answer => answer.Template.Id == id).Fit;
            fit.Fits.ShouldBe(stacks, $"{id}, {lights} light(s), says: {fit.Why}");
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task TheDarksOfTwoCamerasOfOneSensorAreTwoMastersInTwoFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = NewCapture("two-cameras-");
        for (var i = 0; i < 4; i++)
        {
            Frame(capture, $"dark_a{i}.fits", FrameType.Dark, camera: "SV605CC", minute: i);
            Frame(capture, $"dark_b{i}.fits", FrameType.Dark, camera: "ZWO ASI533MC Pro", minute: 10 + i);
        }

        var frames = (await ScanAsync(capture, [], ct)).Frames;
        var sets = StackCalibration.PlanMasters(frames);

        sets.Select(static set => string.Join(" and ", set.Frames.Select(static frame => frame.Meta.Instrument).Distinct())).Order(StringComparer.Ordinal).ToArray()
            .ShouldBe(["SV605CC", "ZWO ASI533MC Pro"], "one master for each camera's darks");
        sets.Select(static set => set.FileName).Order(StringComparer.Ordinal).ToArray()
            .ShouldBe(["master_dark_60s_-10C_g100_SV605CC.fits", "master_dark_60s_-10C_g100_ZWOASI533MCPro.fits"], "neither is written over the other");
        StackCalibration.PlanMasters([.. frames.Where(static frame => frame.Meta.Instrument == "SV605CC")]).Single().FileName
            .ShouldBe("master_dark_60s_-10C_g100.fits", "a folder of one camera keeps the names it always had");
    }

    [Fact(Timeout = 60_000)]
    public async Task ADarkOfAnotherCameraIsNoDarkOfTheseLightsOnThePageOrInTheStack()
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = NewCapture("other-camera-");
        for (var i = 0; i < 5; i++)
        {
            Frame(capture, $"light_{i}.fits", FrameType.Light, target: "M31", camera: "SV605CC", minute: i);
            Frame(capture, $"dark_{i}.fits", FrameType.Dark, camera: "ZWO ASI533MC Pro", minute: 10 + i);
        }

        var detected = await CaptureDetection.DetectAsync(capture, cancellationToken: ct);
        var inspection = CalibrationInspector.Inspect((await ScanAsync(capture, [], ct)).Frames, Options(capture));

        detected.Files.Where(static file => file.Kind == FrameType.Light).Select(static file => file.Note).Distinct().ToArray().ShouldBe(["no dark at −10 °C"]);
        var dark = inspection.Groups.Single().Of(CalibrationRole.Dark);
        dark.IsMissing.ShouldBeTrue($"the page says there is no dark for these lights, and the stack takes this one: {dark.Summary}");
    }

    [Theory]
    [InlineData("SV605CC", "SV605CC", true)]
    [InlineData("SV605CC", "sv605cc", true)]
    [InlineData("SV605CC", "ZWO ASI533MC Pro", false)]
    [InlineData(null, "SV605CC", true)]
    [InlineData("SV605CC", null, true)]
    [InlineData(null, null, true)]
    public void AMasterServesItsOwnCameraAndAnUnnamedOneServesAny(string? masterCamera, string? lightCamera, bool compatible)
    {
        MasterGroupKey Key(FrameType type, string? camera)
            => new(type, TimeSpan.FromSeconds(60), -10, "", 3008, 3008, 1, SensorType.RGGB, 100, 25, ReadoutMode: null, camera);

        CalibrationResolver.CameraCompatible(Key(FrameType.Dark, masterCamera), Key(FrameType.Light, lightCamera)).ShouldBe(compatible);
    }

    [Fact(Timeout = 60_000)]
    public async Task AFileWhoseTypeIsAWordNobodyKnowsSaysWhichWordAndAsksToBeSet()
    {
        // The header says something, so its folder is not asked; the page names the word instead of calling the frame typeless.
        var ct = TestContext.Current.CancellationToken;
        var folder = Path.Combine(NewCapture("unknown-kind-"), "Lights");
        Frame(folder, "a.fits", FrameType.Light, target: "M31");
        var file = Path.Combine(folder, "a.fits");
        var bytes = await File.ReadAllBytesAsync(file, ct);
        var text = System.Text.Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 2880 * 4));
        // A frame of ours states its kind on two cards.
        foreach (var card in new[] { "FRAMETYP", "IMAGETYP" })
        {
            var at = text.IndexOf(card + "=", StringComparison.Ordinal);
            at.ShouldBeGreaterThan(0, $"premise: the frame states its kind on {card}");
            System.Text.Encoding.ASCII.GetBytes($"{card}= 'SKYPROBE'".PadRight(80)).CopyTo(bytes, at);
        }

        await File.WriteAllBytesAsync(file, bytes, ct);

        var detected = (await CaptureDetection.DetectAsync(Path.GetDirectoryName(folder).ShouldNotBeNull(), cancellationToken: ct)).Files.Single();

        detected.Why.ShouldBe("IMAGETYP = SKYPROBE, which is no kind of frame known here (set it if it is one)");
    }
}

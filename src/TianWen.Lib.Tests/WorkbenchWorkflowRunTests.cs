using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.BackgroundExtraction;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;
using Scaling = TianWen.Lib.Tests.WorkbenchEnhanceParityTests.Scaling;

namespace TianWen.Lib.Tests;

/// <summary>
/// The colour workflows run to their finished picture, on a computer that has everything and on one without a deblurrer. Until 2026-12-22
/// the two there were could not: the stack's master states no white balance, which the deep-sky workflow's White balance step refused, and a Deblur nothing
/// served blocked every step after it in both.
/// </summary>
public sealed class WorkbenchWorkflowRunTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    // The real operations of the workflows, with fakes for what a model serves; no deblurrer is a computer without BlurXTerminator.
    private static OperationCatalog Catalog(IImageDeblurrer? deblurrer)
    {
        var gradient = new ClassicalBackgroundExtractor();
        return new OperationCatalog(
        [
            new CalibrateOperation(),
            new GradeOperation(),
            new StackOperation(),
            new CropOperation(),
            new GradientOperation(gradient, gradient),
            new WhiteBalanceOperation(),
            new DeblurOperation(deblurrer),
            new RemoveStarsOperation(new Scaling("Test/Remover", 0.5f)),
            new DenoiseOperation(new Scaling("Test/Denoiser", 0.8f)),
            new AddStarsOperation(),
            new BlendOperation(),
            new SeparateLinesOperation(),
            new StretchOperation(),
            new NormalizeLinesOperation(),
            new PaletteOperation(),
        ]);
    }

    private static string Said(WorkbenchReport report)
    {
        var lines = new List<string> { string.Empty };
        foreach (var image in report.Images)
        {
            if (image.Refusal is { } refusal)
            {
                lines.Add($"{image.Name}: {refusal}");
            }

            lines.AddRange(image.Steps.Select(step => $"{image.Name} / {step.Operation}: {step.State} {step.Message}"));
        }

        return string.Join(Environment.NewLine, lines);
    }

    [Theory(Timeout = 600_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheDeepSkyWorkflowOfAColourNightMakesItsFinishedPicture(bool deblurrerServes)
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = Path.Combine(_folders.Create("deep-sky-").FullName, "night");
        var lights = Path.Combine(capture, "LIGHT");
        Directory.CreateDirectory(lights);
        StackingCloudEmptiedGroupTest.WriteFrames(lights, FrameType.Light, skyBackground: 100.0, count: 6, SensorType.RGGB);
        var facts = WorkflowFacts.From(await CaptureDetection.DetectAsync(capture, cancellationToken: ct));
        BuiltInWorkflows.Answer(facts).Single(static answer => answer.Best).Template.Id.ShouldBe(BuiltInWorkflows.DeepSkyColour, "the workflow offered first");
        var catalog = Catalog(deblurrerServes ? new Scaling("Test/Deblurrer", 0.95f) : null);
        var applied = await WorkbenchWorkflows.ApplyAsync(capture, BuiltInWorkflows.DeepSkyColour, facts, catalog, ct);
        applied.Refusal.ShouldBeNull();
        applied.LeftOut.ShouldBe(deblurrerServes ? null : "Without Deblur: it needs RC-Astro's BlurXTerminator, installed and licensed, on this computer.");
        // The stack says its lines from its own threads.
        var said = new ConcurrentQueue<string>();

        var report = await new WorkbenchRunner(catalog).RunAsync(WorkbenchProjects.WorkdirOf(capture),
            new WorkbenchRunOptions
            {
                Say = line =>
                {
                    said.Enqueue(line);
                    output.WriteLine(line);
                },
            }, ct);

        report.Succeeded.ShouldBeTrue(Said(report));
        report.Images.Single(static image => image.Name == "night").Steps[^1].State.ShouldBe(StepState.Ran, "the stars go back onto the plate last: " + Said(report));
        report.Images.SelectMany(static image => image.Steps).Any(static step => step.Operation == DeblurOperation.Id).ShouldBe(deblurrerServes);
        // This catalog of operations has no star catalogue, so no balance can be measured; the workflow asks for the picture all the same, and
        // says so.
        said.ShouldContain(static line => line.Contains("goes on with its colours as they are: there is no star catalogue here to measure one against"));
    }

    /// <summary>
    /// A colour camera's night through a filter for two lines is known by the filter's curve, is offered its own workflow first, and that ends with the coloured picture, here
    /// without the lines taken apart: no balance can be measured with no star catalogue, and the workflow goes on.
    /// </summary>
    [Fact(Timeout = 600_000)]
    public async Task TheNarrowbandWorkflowOfAColourNightMakesItsFinishedPicture()
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = Capture("narrowband-", "Optolong L-Ultimate 3nm");
        var facts = WorkflowFacts.From(await CaptureDetection.DetectAsync(capture, cancellationToken: ct));
        BuiltInWorkflows.Answer(facts).Single(static answer => answer.Best).Template.Id.ShouldBe(BuiltInWorkflows.NarrowbandColour, "the workflow offered first");
        var catalog = Catalog(new Scaling("Test/Deblurrer", 0.95f));
        (await WorkbenchWorkflows.ApplyAsync(capture, BuiltInWorkflows.NarrowbandColour, facts, catalog, ct)).Refusal.ShouldBeNull();
        var said = new ConcurrentQueue<string>();

        var report = await new WorkbenchRunner(catalog).RunAsync(WorkbenchProjects.WorkdirOf(capture),
            new WorkbenchRunOptions
            {
                Say = line =>
                {
                    said.Enqueue(line);
                    output.WriteLine(line);
                },
            }, ct);

        report.Succeeded.ShouldBeTrue(Said(report));
        var finished = report.Images.Single(static image => image.Name == "night").Steps;
        finished.Select(static step => step.Operation).ShouldBe([AddStarsOperation.Id, StretchOperation.Id, NormalizeLinesOperation.Id, PaletteOperation.Id]);
        finished.ShouldAllBe(static step => step.State == StepState.Ran, Said(report));
        said.ShouldContain(static line => line.Contains("goes on with its lines mixed: it states no white balance measured from its stars"));
    }

    private string Capture(string folder, string? filter, int count = 6)
    {
        var capture = Path.Combine(_folders.Create(folder).FullName, "night");
        var lights = Path.Combine(capture, "LIGHT");
        Directory.CreateDirectory(lights);
        StackingCloudEmptiedGroupTest.WriteFrames(lights, FrameType.Light, skyBackground: 100.0, count, SensorType.RGGB, filter: filter);
        return capture;
    }

    /// <summary>Whether a night is one of two lines goes by its filter's curve, which the look into the folder has at hand by the time the workflows are asked.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData("Optolong L-Ultimate 3nm", true)]
    [InlineData("IDAS LPS-D3", false)]
    [InlineData("My duo band", null)]
    [InlineData(null, null)]
    public async Task ANightsFilterIsLookedUpByItsCurve(string? filter, bool? twoLines)
    {
        var capture = Capture("filter-", filter, count: 4);

        var facts = WorkflowFacts.From(await CaptureDetection.DetectAsync(capture, cancellationToken: TestContext.Current.CancellationToken));

        facts.StackedLights.ShouldBe(4);
        facts.TwoLines.ShouldBe(twoLines);
    }

    private static Image Placed(Image source, string basis, int x)
        => new([source.GetChannelArray(0)], BitDepth.Float32, source.MaxValue, source.MinValue, 0f,
            source.ImageMeta with { Alignment = new AlignmentProvenance(basis, CanvasOriginX: x, CanvasOriginY: 20, ReferenceFrame: "ref.fits") });

    /// <summary>The comet workflow's own images, with its stack's two masters handed in as files, as <see cref="CometChainOriginTests"/> does.</summary>
    [Theory(Timeout = 600_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheCometWorkflowMakesItsFinishedPictureWithAndWithoutADeblurrer(bool deblurrerServes)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("comet-").FullName;
        var stars = WorkbenchFixtures.WriteMaster(folder, "stars-stack", Placed(WorkbenchFixtures.Master(seed: 1, ring: 8), "Sidereal", 10));
        var comet = WorkbenchFixtures.WriteMaster(folder, "comet-stack", Placed(WorkbenchFixtures.Master(seed: 2, ring: 8), "Comet", 14));
        const string slug = "10P_60s";
        var facts = new WorkflowFacts("night", 40, true, ["IDAS LPS-D3"], "c/track.json", slug, "10P/Tempel 2", "RGGB", Comet: true);
        var template = BuiltInWorkflows.Find(BuiltInWorkflows.CometColour).ShouldNotBeNull();
        template.Fit(facts).Fits.ShouldBeTrue();
        var catalog = Catalog(deblurrerServes ? new Scaling("Test/Deblurrer", 0.95f) : null);
        ImmutableArray<ProjectImage> images =
        [
            new ProjectImage { Name = "stars-stack", Path = stars },
            new ProjectImage { Name = "comet-stack", Path = comet },
            .. template.StepsFor(facts, catalog).Images
                .Where(static image => image.Path.Length == 0)
                .Select(static image => image.From != "night-comet-stack"
                    ? image
                    : image with { From = image.Result == slug + CometStackOperation.StarsEnding ? "stars-stack" : "comet-stack", Result = null }),
        ];
        await WorkbenchProjectFile.WriteAsync(folder, new WorkbenchProject { Images = images }, ct);

        var report = await new WorkbenchRunner(catalog).RunAsync(folder, new WorkbenchRunOptions { Say = output.WriteLine }, ct);

        report.Succeeded.ShouldBeTrue(Said(report));
        report.Images.Single(static image => image.Name == "night").Steps[^1].State.ShouldBe(StepState.Ran, Said(report));
        report.Images.SelectMany(static image => image.Steps).Any(static step => step.Operation == DeblurOperation.Id).ShouldBe(deblurrerServes);
    }

    [Fact]
    public void AWorkflowGoesOnWithoutWhatNothingHereServesAndSaysWhatEachStepNeeds()
    {
        var facts = new WorkflowFacts("night", 40, true, ["IDAS LPS-D3"], null, "M31_60s", "M31", "RGGB");
        var template = BuiltInWorkflows.Find(BuiltInWorkflows.DeepSkyColour).ShouldNotBeNull();
        var gradient = new ClassicalBackgroundExtractor();

        var whole = template.StepsFor(facts, Catalog(new Scaling("Test/Deblurrer", 0.95f)));
        var bare = template.StepsFor(facts, new OperationCatalog(
        [
            new CalibrateOperation(), new GradeOperation(), new StackOperation(), new CropOperation(), new GradientOperation(gradient, gradient),
            new WhiteBalanceOperation(), new DeblurOperation(), new RemoveStarsOperation(), new DenoiseOperation(), new AddStarsOperation(),
        ]));

        whole.LeftOut.ShouldBeEmpty();
        whole.LeftOutWords.ShouldBeNull();
        bare.LeftOut.ShouldBe(
        [
            "Without Deblur: it needs RC-Astro's BlurXTerminator, installed and licensed, on this computer.",
            "Without Denoise: it needs TianWen's own denoiser or RC-Astro's NoiseXTerminator, installed and licensed, on this computer.",
        ]);
        // Every other step, in its place: Remove stars is one the workflow cannot do without, so it stays and says what it needs when it runs.
        string[] Steps(WorkflowSteps steps) => [.. steps.Images.SelectMany(static image => image.Edits.Select(edit => $"{image.Name} {edit.Operation}"))];
        Steps(bare).ShouldBe(Steps(whole).Where(static step => !step.EndsWith(" " + DeblurOperation.Id, StringComparison.Ordinal) && !step.EndsWith(" " + DenoiseOperation.Id, StringComparison.Ordinal)));
    }

    [Fact(Timeout = 60_000)]
    public async Task AWorkflowPutOverStepsThatChangedSinceTheyWereShownWritesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var capture = Path.Combine(_folders.Create("shown-").FullName, "night");
        Directory.CreateDirectory(capture);
        await File.WriteAllTextAsync(Path.Combine(capture, "a.fits"), "x", ct);
        var facts = new WorkflowFacts(capture, 40, true, ["IDAS LPS-D3"], null, "M31_60s", "M31", "RGGB");
        var catalog = Catalog(new Scaling("Test/Deblurrer", 0.95f));
        var first = await WorkbenchWorkflows.ApplyAsync(capture, BuiltInWorkflows.DeepSkyColour, facts, catalog, ct);
        var shown = first.Project.ShouldNotBeNull();
        var workdir = WorkbenchProjects.WorkdirOf(capture);
        // A step is switched off after that, by another window or the command line.
        var last = shown.Images.Last(static image => image.Edits.Length > 0);
        (await WorkbenchWorkflows.SetStepEnabledAsync(workdir, last, 0, enabled: false, ct)).Refusal.ShouldBeNull();
        var before = await File.ReadAllBytesAsync(WorkbenchProjectFile.PathIn(workdir), ct);

        var refused = await WorkbenchWorkflows.ApplyAsync(capture, BuiltInWorkflows.QuickLook, facts, catalog, new WorkflowApplyOptions { Shown = shown }, ct);

        refused.Refusal.ShouldNotBeNull().ShouldContain("changed since they were shown");
        refused.Project.ShouldBeNull();
        (await File.ReadAllBytesAsync(WorkbenchProjectFile.PathIn(workdir), ct)).AsSpan().SequenceEqual(before).ShouldBeTrue("the hand change stands");
    }
}

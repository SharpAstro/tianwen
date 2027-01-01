using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using NSubstitute;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.BackgroundExtraction;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Workbench;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The built-in workflows (#2553, "Choose a workflow"): each fit rule on synthetic detections, the best fit, applying one into a
/// project, hand changes counted and reported, a step added and removed, and the tree the screen draws. In memory and in a temporary
/// folder; no frame is read.
/// </summary>
public sealed class WorkbenchWorkflowTests : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static WorkflowFacts Facts(string folder = "night", int lights = 40, bool? colour = true, string[]? filters = null, string? track = null, string target = "10P/Tempel 2")
        => new(folder, lights, colour, [.. filters ?? ["IDAS LPS-D3"]], track, "10P_60s", target, "RGGB");

    // An enhancer that is there: a workflow leaves out the deblur and the denoise that nothing serves (AWorkflowGoesOnWithout...).
    private static T Serving<T>(string name)
        where T : class, IImageEnhancer
    {
        var enhancer = Substitute.For<T>();
        enhancer.Name.Returns(name);
        return enhancer;
    }

    // The image as a screen shows it: a change to one of its steps is asked for against that.
    private static async Task<ProjectImage> ShownAsync(string workdir, string image, CancellationToken ct)
        => (await WorkbenchProjectFile.ReadAsync(workdir, ct)).Project.ShouldNotBeNull().Images.Single(each => each.Name == image);

    private static OperationCatalog Catalog(bool enhancers = true) => new(
    [
        new StackOperation(),
        new CalibrateOperation(),
        new StretchOperation(),
        new BlendOperation(),
        new GradeOperation(),
        new CometStackOperation(),
        new WhiteBalanceOperation(),
        new CropOperation(),
        new DeblurOperation(enhancers ? Serving<IImageDeblurrer>("Test/Deblurrer") : null),
        new GradientOperation(Substitute.For<IBackgroundExtractor>(), Substitute.For<IGradientCorrector>()),
        new RemoveStarsOperation(),
        new DenoiseOperation(enhancers ? Serving<IDenoiseEnhancer>("Test/Denoiser") : null),
        new ScnrOperation(),
        new AddStarsOperation(),
        new SeparateLinesOperation(),
        new NormalizeLinesOperation(),
        new PaletteOperation(),
    ]);

    private static WorkflowAnswer Of(WorkflowFacts facts, string id) => BuiltInWorkflows.Answer(facts).Single(each => each.Template.Id == id);

    private string NewCapture()
    {
        var folder = Path.Combine(_folders.Create("capture-").FullName, "night");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.fits"), "x");
        return folder;
    }

    [Fact]
    public void ACometWorkflowFitsAColourCameraWithOneFilterAndATrackAndSaysWhy()
    {
        var answer = Of(Facts(track: "c/track.json"), BuiltInWorkflows.CometColour);

        answer.Fit.Fits.ShouldBeTrue();
        answer.Fit.Why.ShouldStartWith("Fits: a one-shot colour camera (RGGB), one filter (IDAS LPS-D3), and a comet named in the headers (OBJECT = 10P/Tempel 2) with its track (track.json).");
        answer.Fit.Why.ShouldContain("Stacks on the comet");
    }

    [Fact]
    public void TheCfaIsLeftOutOfTheSentenceWhereTheFilesGiveNone()
    {
        var facts = Facts(track: "c/track.json") with { Cfa = "" };

        Of(facts, BuiltInWorkflows.CometColour).Fit.Why.ShouldStartWith("Fits: a one-shot colour camera, one filter (IDAS LPS-D3), and a comet");
        Of(facts, BuiltInWorkflows.DeepSkyColour).Fit.Why.ShouldBe("Fits: a one-shot colour camera, one filter (IDAS LPS-D3). Treats the comet as any object, so it smears.");
    }

    [Fact]
    public void TheDeepSkyAndQuickLookCardsSayWhatTheyFitInTheMockupsWords()
    {
        Of(Facts(), BuiltInWorkflows.DeepSkyColour).Fit.Why.ShouldBe("Fits: a one-shot colour camera (RGGB), one filter (IDAS LPS-D3).", "no comet, so nothing about smearing");
        Of(Facts(track: "t.json"), BuiltInWorkflows.DeepSkyColour).Fit.Why.ShouldEndWith("Treats the comet as any object, so it smears.");
        Of(Facts(lights: 40), BuiltInWorkflows.QuickLook).Fit.Why.ShouldBe("Fits anything: stack, crop and brighten 40 lights into a preview. No AI steps.");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void TooFewLightsToStackFitNoWorkflowWithStepsAndTheCardSaysHowManyItNeeds(int lights)
    {
        // Every workflow with steps begins with a stack, and the stack makes no master of fewer than four lights: until 2026-12-22 the cards
        // said a night of three fits and its first step was refused.
        var answers = BuiltInWorkflows.Answer(Facts(lights: lights, track: "t.json"));

        answers.Where(static each => each.Fit.Fits).Select(static each => each.Template.Id).ShouldBe([BuiltInWorkflows.Empty]);
        answers.Where(static each => !each.Fit.Fits).ShouldAllBe(each => each.Fit.Why == $"Needs 4 or more lights to stack; the folder holds {lights}.");
        BuiltInWorkflows.Answer(Facts(lights: 4)).Single(static each => each.Template.Id == BuiltInWorkflows.QuickLook).Fit.Fits.ShouldBeTrue("four stack");
    }

    [Fact]
    public void ManyLightsOfWhichNoFourStackTogetherFitNoWorkflowWithStepsEither()
    {
        var answers = BuiltInWorkflows.Answer(Facts(lights: 9) with { StackedLights = 3 });

        answers.Where(static each => each.Fit.Fits).Select(static each => each.Template.Id).ShouldBe([BuiltInWorkflows.Empty]);
        answers.Single(static each => each.Template.Id == BuiltInWorkflows.QuickLook).Fit.Why
            .ShouldBe("Needs 4 or more lights that stack together (one target, exposure, filter, gain and temperature); no group of these 9 lights has that many.");
    }

    [Fact]
    public void TheMonoCardsSayWhatTheyNeedAndWhatTheFramesAre()
    {
        var colour = Facts();

        Of(colour, BuiltInWorkflows.MonoLrgb).Fit.Why.ShouldBe("Needs a mono camera and L, R, G, B filters; these frames are colour.");
        Of(colour, BuiltInWorkflows.Narrowband).Fit.Why.ShouldBe("Needs a mono camera and Ha, OIII, SII filters; these frames are colour.");
        Of(Facts(colour: false), BuiltInWorkflows.Narrowband).Fit.Why.ShouldBe("Needs Ha, OIII, SII frames; these are through one filter (IDAS LPS-D3).");
        Of(Facts(colour: false, filters: []), BuiltInWorkflows.MonoLrgb).Fit.Why.ShouldBe("Needs L, R, G, B frames; no filter is named in these frames.");
    }

    [Fact]
    public void EveryCardThatFitsLeadsWithFitsAsTheMockupsCardsDo()
    {
        Of(Facts(colour: false, filters: ["L", "R", "G", "B"]), BuiltInWorkflows.MonoLrgb).Fit.Why
            .ShouldBe("Fits: a mono camera, 4 filters (L, R, G, B).");
        Of(Facts(colour: false, filters: ["Ha", "OIII"]), BuiltInWorkflows.Narrowband).Fit.Why
            .ShouldBe("Fits: a mono camera, 2 filters (Ha, OIII).");
        Of(Facts(), BuiltInWorkflows.Empty).Fit.Why.ShouldBe("Fits any folder: no steps, to add them one by one.");
        BuiltInWorkflows.Answer(Facts()).Where(static each => each.Fit.Fits)
            .ShouldAllBe(each => each.Fit.Why.StartsWith("Fits", StringComparison.Ordinal));
    }

    [Fact]
    public void FromACaptureTheFactsCarryTheCfaOfTheLights()
    {
        var light = new DetectedFile("a.fits", "a.fits", FrameType.Light, FrameType.Light, "", false, false, 60, "IDAS", -10f, 100, "cam", Colour: true, Cfa: "GBRG");
        var capture = new DetectedCapture("f", [new DetectedGroup(DetectedGroupKind.Lights, "Lights", "10P · 60 s", [light], "10P_60s")], []);

        WorkflowFacts.From(capture).Cfa.ShouldBe("GBRG");
    }

    [Fact]
    public void ACometWorkflowDoesNotFitLightsThatNameNoCometAndHoldNoTrackAndSaysSo()
    {
        // Lights of a galaxy: a real detection never says Comet = false for lights that name a comet.
        var fit = Of(Facts(track: null, target: "M 31"), BuiltInWorkflows.CometColour).Fit;

        fit.Fits.ShouldBeFalse();
        fit.Why.ShouldBe("Needs a comet: the lights name none (OBJECT = M 31) and the folder holds no comet track; tianwen comet track writes one.");
    }

    [Fact]
    public void AMonoCameraFitsNeitherColourWorkflowButFitsAQuickLook()
    {
        var facts = Facts(colour: false, track: "t.json");

        var comet = Of(facts, BuiltInWorkflows.CometColour).Fit;
        var deep = Of(facts, BuiltInWorkflows.DeepSkyColour).Fit;
        comet.Fits.ShouldBeFalse();
        comet.Why.ShouldContain("mono");
        deep.Fits.ShouldBeFalse();
        deep.Why.ShouldContain("mono");
        Of(facts, BuiltInWorkflows.QuickLook).Fit.Fits.ShouldBeTrue();
    }

    [Theory]
    [InlineData("H-alpha", "OIII")]
    [InlineData("Ha", "OIII", "SII")]
    [InlineData("Hydrogen-alpha", "S2")]
    public void AMonoNarrowbandNightIsNarrowbandAndNotLrgb(params string[] filters)
    {
        var facts = Facts(colour: false, filters: filters);

        Of(facts, BuiltInWorkflows.MonoLrgb).Fit.Fits.ShouldBeFalse("a letter inside a filter's name is not a filter of its own");
        Of(facts, BuiltInWorkflows.Narrowband).Fit.Fits.ShouldBeTrue();
        BuiltInWorkflows.Answer(facts).Single(static each => each.Best).Template.Id.ShouldBe(BuiltInWorkflows.Narrowband);
    }

    [Theory]
    [InlineData("L", "R", "G", "B")]
    [InlineData("Lum", "Red", "Green", "Blue")]
    [InlineData("Luminance", "R")]
    public void AMonoLrgbNightIsMonoLrgbAndNotNarrowband(params string[] filters)
    {
        var facts = Facts(colour: false, filters: filters);

        Of(facts, BuiltInWorkflows.Narrowband).Fit.Fits.ShouldBeFalse();
        Of(facts, BuiltInWorkflows.MonoLrgb).Fit.Fits.ShouldBeTrue();
        BuiltInWorkflows.Answer(facts).Single(static each => each.Best).Template.Id.ShouldBe(BuiltInWorkflows.MonoLrgb);
    }

    [Fact]
    public void FiltersOfNeitherKindFitNeitherMonoWorkflow()
    {
        var facts = Facts(colour: false, filters: ["L-eXtreme", "UV/IR"]);

        Of(facts, BuiltInWorkflows.MonoLrgb).Fit.Fits.ShouldBeFalse();
        Of(facts, BuiltInWorkflows.Narrowband).Fit.Fits.ShouldBeFalse();
        Of(facts, BuiltInWorkflows.MonoLrgb).Fit.Why.ShouldContain("L-eXtreme, UV/IR");
    }

    [Fact]
    public void SeveralFiltersRuleOutTheColourWorkflowsAndNameTheFilters()
    {
        var fit = Of(Facts(filters: ["L-eXtreme", "UV/IR"], track: "t.json"), BuiltInWorkflows.DeepSkyColour).Fit;

        fit.Fits.ShouldBeFalse();
        fit.Why.ShouldContain("2 filters (L-eXtreme, UV/IR)");
    }

    [Fact]
    public void AnUnstatedSensorIsNotTakenForColour()
    {
        var fit = Of(Facts(colour: null), BuiltInWorkflows.DeepSkyColour).Fit;

        fit.Fits.ShouldBeFalse();
        fit.Why.ShouldContain("do not say whether the camera is colour");
    }

    [Fact]
    public void NoLightsFitOnlyTheEmptyWorkflow()
    {
        var answers = BuiltInWorkflows.Answer(Facts(lights: 0));

        answers.Where(static each => each.Fit.Fits).Select(static each => each.Template.Id).ShouldBe([BuiltInWorkflows.Empty]);
        answers.Single(static each => each.Best).Template.Id.ShouldBe(BuiltInWorkflows.Empty);
    }

    [Fact]
    public void TheBestFitIsTheFirstThatFitsInTheStatedOrder()
    {
        BuiltInWorkflows.Answer(Facts(track: "t.json")).Single(static each => each.Best).Template.Id.ShouldBe(BuiltInWorkflows.CometColour);
        BuiltInWorkflows.Answer(Facts()).Single(static each => each.Best).Template.Id.ShouldBe(BuiltInWorkflows.DeepSkyColour);
        BuiltInWorkflows.Answer(Facts(colour: false)).Single(static each => each.Best).Template.Id.ShouldBe(BuiltInWorkflows.QuickLook);
        BuiltInWorkflows.Answer(Facts()).Count(static each => each.Best).ShouldBe(1);
        BuiltInWorkflows.All.Select(static each => each.Id).ShouldBe(
            [BuiltInWorkflows.CometColour, BuiltInWorkflows.NarrowbandColour, BuiltInWorkflows.DeepSkyColour, BuiltInWorkflows.MonoLrgb, BuiltInWorkflows.Narrowband, BuiltInWorkflows.QuickLook, BuiltInWorkflows.Empty]);
    }

    /// <summary>A colour camera's night through a filter for two lines is offered the workflow that colours it by them first, and Deep sky still fits it.</summary>
    [Fact]
    public void ANightThroughAFilterForTwoLinesIsOfferedTheNarrowbandWorkflowFirst()
    {
        var facts = Facts(filters: ["Optolong L-Ultimate 3nm"], target: "M 8") with { TwoLines = true };

        BuiltInWorkflows.Answer(facts).Single(static each => each.Best).Template.Id.ShouldBe(BuiltInWorkflows.NarrowbandColour);
        Of(facts, BuiltInWorkflows.NarrowbandColour).Fit.Why.ShouldBe("Fits: a one-shot colour camera (RGGB), one filter (Optolong L-Ultimate 3nm), which passes hydrogen (or sulphur) "
            + "and oxygen and no other light. Hydrogen comes out red to gold, oxygen blue.");
        Of(facts, BuiltInWorkflows.DeepSkyColour).Fit.Fits.ShouldBeTrue();
        BuiltInWorkflows.Answer(facts with { CometTrack = "t.json" }).Single(static each => each.Best).Template.Id.ShouldBe(BuiltInWorkflows.CometColour);
        Of(facts with { CometTrack = "t.json" }, BuiltInWorkflows.NarrowbandColour).Fit.Why.ShouldEndWith("Treats the comet as any object, so it smears.");
    }

    [Theory]
    [InlineData("IDAS LPS-D3", false, "IDAS LPS-D3 is not one.")]
    [InlineData("My duo band", null, "what My duo band passes is not known here.")]
    [InlineData(null, null, "no filter is named in these frames.")]
    public void TheNarrowbandWorkflowSaysWhyAFilterIsNotForIt(string? filter, bool? twoLines, string why)
    {
        var facts = Facts(filters: filter is null ? [] : [filter]) with { TwoLines = twoLines };

        var fit = Of(facts, BuiltInWorkflows.NarrowbandColour).Fit;

        fit.Fits.ShouldBeFalse();
        fit.Why.ShouldBe("Needs a filter that passes hydrogen (or sulphur) and oxygen and no other light; " + why);
        Of(facts with { Colour = false }, BuiltInWorkflows.NarrowbandColour).Fit.Why.ShouldContain("mono");
    }

    /// <summary>The narrowband workflow is the deep-sky one with its lines taken apart right after the balance, and the finished picture stretched and coloured at the end.</summary>
    [Fact]
    public void TheNarrowbandWorkflowIsDeepSkysWithTheStepsOfTheLinesInTheirPlaces()
    {
        var facts = Facts() with { TwoLines = true };
        string[] Steps(string id) => [.. BuiltInWorkflows.Find(id).ShouldNotBeNull().StepsFor(facts, Catalog()).Images.SelectMany(static image => image.Edits.Select(edit => $"{image.Name} {edit.Operation}"))];
        var (deep, narrow) = (Steps(BuiltInWorkflows.DeepSkyColour).ToList(), Steps(BuiltInWorkflows.NarrowbandColour));

        deep.Insert(deep.IndexOf("night-starless " + WhiteBalanceOperation.Id) + 1, "night-starless " + SeparateLinesOperation.Id);
        deep.AddRange(["night " + StretchOperation.Id, "night " + NormalizeLinesOperation.Id, "night " + PaletteOperation.Id]);

        narrow.ShouldBe(deep);
    }

    [Fact]
    public void EveryTemplateUsesOnlyOperationsTheCatalogHasAndInputsItsImagesHave()
    {
        var catalog = Catalog();
        foreach (var template in BuiltInWorkflows.All)
        {
            var images = template.Build(Facts(track: "t.json"));
            foreach (var edit in images.SelectMany(static image => image.Edits))
            {
                catalog.TryGet(edit.Operation, out _).ShouldBeTrue($"{template.Id} names {edit.Operation}");
                foreach (var input in edit.Inputs)
                {
                    images.Any(image => image.Name == input).ShouldBeTrue($"{template.Id} takes {input}");
                }
            }
        }
    }

    [Fact]
    public async Task ApplyingAWorkflowWritesItsEditsAndNameIntoTheWorkdirAndLeavesTheStoreAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = NewCapture();
        var workdir = WorkbenchProjects.WorkdirOf(frames);
        var kept = Path.Combine(workdir, StepStore.FolderName, "result.fits");
        Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
        File.WriteAllText(kept, "made");

        var done = await WorkbenchWorkflows.ApplyAsync(frames, BuiltInWorkflows.DeepSkyColour, Facts(frames), Catalog(), ct);

        done.Refusal.ShouldBeNull();
        done.Replaced.ShouldBe(0);
        var (project, _) = await WorkbenchProjectFile.ReadAsync(workdir, ct);
        project.ShouldNotBeNull().Workflow.ShouldBe(BuiltInWorkflows.DeepSkyColour);
        project.Images.Select(static image => image.Name).ShouldBe(["night-stack", "night-starless", "night-stars", "night"]);
        project.Images[0].Edits.Select(static edit => edit.Operation).ShouldBe([CalibrateOperation.Id, GradeOperation.Id, StackOperation.Id]);
        project.Images[1].Edits.Select(static edit => edit.Operation).ShouldBe(
            [CropOperation.Id, GradientOperation.Id, WhiteBalanceOperation.Id, DeblurOperation.Id, RemoveStarsOperation.Id, DenoiseOperation.Id]);
        project.Images[1].Result.ShouldBe("10P_60s");
        project.WorkflowOrigin.Length.ShouldBe(project.Images.Sum(static image => image.Edits.Length));
        File.ReadAllText(kept).ShouldBe("made");
        WorkbenchWorkflows.HandChanges(project).ShouldBe(0);
    }

    [Fact]
    public async Task AnUnknownWorkflowIsRefusedInWordsAndNothingIsWritten()
    {
        var frames = NewCapture();

        var done = await WorkbenchWorkflows.ApplyAsync(frames, "nope", Facts(frames), Catalog(), TestContext.Current.CancellationToken);

        done.Project.ShouldBeNull();
        done.Refusal.ShouldNotBeNull().ShouldContain("there is no workflow 'nope'");
        File.Exists(WorkbenchProjectFile.PathIn(WorkbenchProjects.WorkdirOf(frames))).ShouldBeFalse();
    }

    [Fact]
    public async Task AHandChangeIsCountedAndSwitchingReportsItAsReplaced()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = NewCapture();
        var workdir = WorkbenchProjects.WorkdirOf(frames);
        (await WorkbenchWorkflows.ApplyAsync(frames, BuiltInWorkflows.DeepSkyColour, Facts(frames), Catalog(), ct)).Refusal.ShouldBeNull();

        // Three changes by hand: a setting, a step added, a step removed.
        var (project, _) = await WorkbenchProjectFile.ReadAsync(workdir, ct);
        var starless = project.ShouldNotBeNull().Images[1];
        var changed = starless with
        {
            Edits =
            [
                starless.Edits[0] with { Settings = new JsonObject { ["whiteBalance"] = new JsonArray(1, 1, 1) } },
                .. starless.Edits.Skip(1).Take(4),
            ],
        };
        var edited = project with { Images = [project.Images[0], changed, .. project.Images.Skip(2)] };
        await WorkbenchProjectFile.WriteAsync(workdir, edited, ct);
        var added = await WorkbenchWorkflows.AddStepAsync(workdir, Catalog(), await ShownAsync(workdir, "night-stars", ct), -1, ScnrOperation.Id, cancellationToken: ct);
        added.Refusal.ShouldBeNull();

        (await WorkbenchWorkflows.HandChangesAsync(frames, ct)).ShouldBe(3);

        var switched = await WorkbenchWorkflows.ApplyAsync(frames, BuiltInWorkflows.QuickLook, Facts(frames), Catalog(), ct);

        switched.Refusal.ShouldBeNull();
        switched.Replaced.ShouldBe(3);
        (await WorkbenchWorkflows.HandChangesAsync(frames, ct)).ShouldBe(0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task OneStepInsertedInTheMiddleIsOneChange(int afterIndex)
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = NewCapture();
        var workdir = WorkbenchProjects.WorkdirOf(frames);
        (await WorkbenchWorkflows.ApplyAsync(frames, BuiltInWorkflows.DeepSkyColour, Facts(frames), Catalog(), ct)).Refusal.ShouldBeNull();

        var added = await WorkbenchWorkflows.AddStepAsync(workdir, Catalog(), await ShownAsync(workdir, "night-starless", ct), afterIndex, ScnrOperation.Id, cancellationToken: ct);

        added.Refusal.ShouldBeNull();
        (await WorkbenchWorkflows.HandChangesAsync(frames, ct)).ShouldBe(1, "the steps after it moving down are not changes of their own");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task OneStepRemovedFromTheMiddleIsOneChange(int index)
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = NewCapture();
        var workdir = WorkbenchProjects.WorkdirOf(frames);
        (await WorkbenchWorkflows.ApplyAsync(frames, BuiltInWorkflows.DeepSkyColour, Facts(frames), Catalog(), ct)).Refusal.ShouldBeNull();

        var removed = await WorkbenchWorkflows.RemoveStepAsync(workdir, Catalog(), await ShownAsync(workdir, "night-starless", ct), index, ct);

        removed.Refusal.ShouldBeNull();
        (await WorkbenchWorkflows.HandChangesAsync(frames, ct)).ShouldBe(1, "the steps after it moving up are not changes of their own");
        var switched = await WorkbenchWorkflows.ApplyAsync(frames, BuiltInWorkflows.QuickLook, Facts(frames), Catalog(), ct);
        switched.Replaced.ShouldBe(1);
    }

    [Fact]
    public async Task EveryStepOfAProjectNoWorkflowWroteIsTheirsSoASwitchCountsThem()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = NewCapture();
        var workdir = WorkbenchProjects.WorkdirOf(frames);
        var made = await WorkbenchProjects.NewAsync(workdir, frames, ct);
        made.Project.ShouldNotBeNull().Workflow.ShouldBeNull();
        var image = made.Project.Images.Single().Name;
        (await WorkbenchWorkflows.AddStepAsync(workdir, Catalog(), await ShownAsync(workdir, image, ct), 0, WhiteBalanceOperation.Id, cancellationToken: ct)).Refusal.ShouldBeNull();

        (await WorkbenchWorkflows.HandChangesAsync(frames, ct)).ShouldBe(4, "the calibration, the grade and the stack the project was made with and the step added are all the person's");

        var switched = await WorkbenchWorkflows.ApplyAsync(frames, BuiltInWorkflows.QuickLook, Facts(frames), Catalog(), ct);
        switched.Replaced.ShouldBe(4);
    }

    [Fact]
    public async Task ASwitchKeepsTheReassignmentsOfFrames()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = NewCapture();
        (await WorkbenchWorkflows.ApplyAsync(frames, BuiltInWorkflows.QuickLook, Facts(frames), Catalog(), ct)).Refusal.ShouldBeNull();
        (await WorkbenchProjects.ReassignAsync(frames, "a.fits", FrameType.Flat, ct)).Refusal.ShouldBeNull();
        (await WorkbenchWorkflows.HandChangesAsync(frames, ct)).ShouldBe(0, "a reassignment is the capture's, not a change to the steps");

        (await WorkbenchWorkflows.ApplyAsync(frames, BuiltInWorkflows.DeepSkyColour, Facts(frames), Catalog(), ct)).Refusal.ShouldBeNull();

        var kept = await WorkbenchProjects.ReassignmentsAsync(frames, ct);
        kept.Select(static each => each.Path).ShouldBe(["a.fits"]);
        (await WorkbenchWorkflows.HandChangesAsync(frames, ct)).ShouldBe(0);
    }

    [Fact]
    public async Task AStepIsAddedAfterAnotherAndRemoved()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = NewCapture();
        var workdir = WorkbenchProjects.WorkdirOf(frames);
        await WorkbenchWorkflows.ApplyAsync(frames, BuiltInWorkflows.QuickLook, Facts(frames), Catalog(), ct);

        var added = await WorkbenchWorkflows.AddStepAsync(workdir, Catalog(), await ShownAsync(workdir, "night", ct), 0, GradientOperation.Id, cancellationToken: ct);

        added.Project.ShouldNotBeNull().Images.Single(static image => image.Name == "night").Edits.Select(static edit => edit.Operation)
            .ShouldBe([CropOperation.Id, GradientOperation.Id, StretchOperation.Id], "the night image starts from the stack's light master, crops it and stretches it");
        var first = await WorkbenchWorkflows.AddStepAsync(workdir, Catalog(), await ShownAsync(workdir, "night", ct), -1, DenoiseOperation.Id, cancellationToken: ct);
        first.Project.ShouldNotBeNull().Images.Single(static image => image.Name == "night").Edits[0].Operation.ShouldBe(DenoiseOperation.Id);

        var removed = await WorkbenchWorkflows.RemoveStepAsync(workdir, Catalog(), await ShownAsync(workdir, "night", ct), 0, ct);

        removed.Project.ShouldNotBeNull().Images.Single(static image => image.Name == "night").Edits.Select(static edit => edit.Operation)
            .ShouldBe([CropOperation.Id, GradientOperation.Id, StretchOperation.Id]);
    }

    [Fact]
    public async Task AddAndRemoveRefuseInWords()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = NewCapture();
        var workdir = WorkbenchProjects.WorkdirOf(frames);
        await WorkbenchWorkflows.ApplyAsync(frames, BuiltInWorkflows.DeepSkyColour, Facts(frames), Catalog(), ct);
        var catalog = Catalog();

        (await WorkbenchWorkflows.AddStepAsync(workdir, catalog, await ShownAsync(workdir, "night", ct), 0, "no-such", cancellationToken: ct)).Refusal.ShouldNotBeNull().ShouldContain("there is no operation 'no-such'");
        (await WorkbenchWorkflows.AddStepAsync(workdir, catalog, new ProjectImage { Name = "nobody" }, 0, ScnrOperation.Id, cancellationToken: ct)).Refusal.ShouldNotBeNull().ShouldContain("no image named nobody");
        (await WorkbenchWorkflows.AddStepAsync(workdir, catalog, await ShownAsync(workdir, "night", ct), 5, ScnrOperation.Id, cancellationToken: ct)).Refusal.ShouldNotBeNull().ShouldContain("there is no step 5");
        (await WorkbenchWorkflows.AddStepAsync(workdir, catalog, await ShownAsync(workdir, "night", ct), 0, AddStarsOperation.Id, cancellationToken: ct)).Refusal.ShouldNotBeNull().ShouldContain("takes 1 other image(s): stars");
        (await WorkbenchWorkflows.AddStepAsync(workdir, catalog, await ShownAsync(workdir, "night", ct), 0, AddStarsOperation.Id, ["ghost"], ct)).Refusal.ShouldNotBeNull().ShouldContain("no image named ghost");
        (await WorkbenchWorkflows.RemoveStepAsync(workdir, catalog, await ShownAsync(workdir, "night", ct), 4, ct)).Refusal.ShouldNotBeNull().ShouldContain("no step 4");

        // The star removal's result is the start of the stars image: it is removed after that image is.
        (await WorkbenchWorkflows.RemoveStepAsync(workdir, catalog, await ShownAsync(workdir, "night-starless", ct), 4, ct)).Refusal.ShouldNotBeNull().ShouldContain("remove night-stars first");
    }

    private static string[] StepTitlesOf(string id, WorkflowFacts facts)
    {
        var project = new WorkbenchProject { Images = BuiltInWorkflows.Find(id)!.Build(facts) };
        return [.. WorkbenchWorkflows.Tree(project, Catalog()).Where(static row => row.Kind is not (WorkflowRowKind.Source or WorkflowRowKind.Image or WorkflowRowKind.Branch)).Select(static row => row.Label)];
    }

    [Fact]
    public void TheDeepSkyTemplateIsTheMockupsOrder()
    {
        StepTitlesOf(BuiltInWorkflows.DeepSkyColour, Facts("night")).ShouldBe(
            ["Calibrate", "Grade", "Stack", "Crop", "Gradient", "White balance (SPCC)", "Deblur", "Remove stars", "Denoise", "Add stars"]);
    }

    [Fact]
    public void TheQuickLookTemplateIsStackThenCropOfTheLightMasterWithNoAiStep()
    {
        var images = BuiltInWorkflows.Find(BuiltInWorkflows.QuickLook)!.Build(Facts("night"));

        images.Length.ShouldBe(2, "a stack's masters are named by its run, so the crop is an image that starts from one");
        images[0].Edits.Select(static edit => edit.Operation).ShouldBe([CalibrateOperation.Id, GradeOperation.Id, StackOperation.Id]);
        images[1].From.ShouldBe(images[0].Name);
        images[1].Result.ShouldNotBeNullOrEmpty("the crop starts from the light master by name");
        images[1].Edits.Select(static edit => edit.Operation).ShouldBe([CropOperation.Id, StretchOperation.Id]);
        StepTitlesOf(BuiltInWorkflows.QuickLook, Facts("night")).ShouldBe(["Calibrate", "Grade", "Stack", "Crop", "Stretch and save"]);
    }

    [Fact]
    public void NoTemplatePutsAStepAfterOneWhoseResultsAreNamedByItsRun()
    {
        // The runner refuses such a step ("cannot come after"): a template that holds one fails at its first run.
        var catalog = Catalog();
        foreach (var template in BuiltInWorkflows.All)
        {
            foreach (var image in template.Build(Facts("night", track: "c/track.json")))
            {
                var edits = image.Edits.ToArray();
                for (var i = 0; i < edits.Length - 1; i++)
                {
                    catalog.TryGet(edits[i].Operation, out var operation).ShouldBeTrue();
                    operation.ShouldNotBeNull().Description.NamedByRun.ShouldBeFalse(
                        $"{template.Id}: '{edits[i + 1].Operation}' follows '{edits[i].Operation}' in the image '{image.Name}'");
                }
            }
        }
    }

    [Fact]
    public void EveryStepOfEveryTemplateHasSettingsItsOperationTakes()
    {
        // A template's crop with no settings was a rectangle of no size, refused at the first run ("a rectangle needs a width and a height
        // of at least 1, or set auto") and every step after it blocked, in every template since the mockups were matched (#2575).
        var catalog = Catalog();
        foreach (var template in BuiltInWorkflows.All)
        {
            foreach (var image in template.Build(Facts("night", track: "c/track.json")))
            {
                foreach (var edit in image.Edits)
                {
                    catalog.TryGet(edit.Operation, out var operation).ShouldBeTrue();
                    operation.ShouldNotBeNull().TryReadSettings(edit.Settings?.ToJsonString(), out _, out var refusal)
                        .ShouldBeTrue($"{template.Id}: '{edit.Operation}' in the image '{image.Name}': {refusal}");
                }
            }
        }
    }

    [Fact]
    public async Task ACropAddedByHandStartsWithTheCoverageScanSoItIsNotRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var frames = NewCapture();
        var workdir = WorkbenchProjects.WorkdirOf(frames);
        var made = await WorkbenchProjects.NewAsync(workdir, frames, ct);
        var image = made.Project.ShouldNotBeNull().Images.Single().Name;

        var added = await WorkbenchWorkflows.AddStepAsync(workdir, Catalog(), await ShownAsync(workdir, image, ct), -1, CropOperation.Id, cancellationToken: ct);

        added.Refusal.ShouldBeNull();
        var edit = (await WorkbenchProjectFile.ReadAsync(workdir, ct)).Project.ShouldNotBeNull().Images.Single().Edits
            .Single(static each => each.Operation == CropOperation.Id);
        Catalog().TryGet(CropOperation.Id, out var crop).ShouldBeTrue();
        crop.ShouldNotBeNull().TryReadSettings(edit.Settings?.ToJsonString(), out _, out var refusal).ShouldBeTrue(refusal);
    }

    [Fact]
    public void TheCometTemplateCropsDeblursAndSplitsTheStarPlateAndCropsAndRemovesStarsOnTheComet()
    {
        var images = BuiltInWorkflows.Find(BuiltInWorkflows.CometColour)!.Build(Facts("night", track: "c/track.json"));

        images.Single(static image => image.Name == "night-stars").Edits.Select(static edit => edit.Operation).ShouldBe(
            [CropOperation.Id, GradientOperation.Id, DeblurOperation.Id, RemoveStarsOperation.Id, DenoiseOperation.Id]);
        images.Single(static image => image.Name == "night-comet").Edits.Select(static edit => edit.Operation).ShouldBe(
            [CropOperation.Id, RemoveStarsOperation.Id]);
        images.Single(static image => image.Name == "night-stars-back").Edits.Select(static edit => edit.Operation).ShouldBe([AddStarsOperation.Id]);
        // The mockup's last step: the starless comet put back onto the stars (#2568).
        var blend = images.Single(static image => image.Name == "night").Edits.ShouldHaveSingleItem();
        (blend.Operation, blend.Inputs.ShouldHaveSingleItem()).ShouldBe((BlendOperation.Id, "night-comet"));
        images.SelectMany(static image => image.Edits).Select(static edit => edit.Operation).ShouldNotContain(ScnrOperation.Id);
    }

    [Fact]
    public void TheStepCountsFollowFromTheTemplates()
    {
        StepTitlesOf(BuiltInWorkflows.DeepSkyColour, Facts("night")).Length.ShouldBe(10);
        StepTitlesOf(BuiltInWorkflows.QuickLook, Facts("night")).Length.ShouldBe(5);
        // The mockup's 13 less its Solve, which a starless comet cannot have (its plates are lined up by their CANVASX0/Y0 cards, #2568).
        StepTitlesOf(BuiltInWorkflows.CometColour, Facts("night", track: "c/track.json")).Length.ShouldBe(12);
    }

    [Fact]
    public void TheRowsNoteWhatAStepMakes()
    {
        var deep = new WorkbenchProject { Images = BuiltInWorkflows.Find(BuiltInWorkflows.DeepSkyColour)!.Build(Facts("night")) };
        var notes = WorkbenchWorkflows.Tree(deep, Catalog()).Where(static row => row.EditIndex >= 0).Select(static row => (row.Label, row.Note)).ToArray();

        notes.ShouldBe(
        [
            ("Calibrate", ""), ("Grade", ""), ("Stack", "master \"night\""), ("Crop", ""), ("Gradient", ""), ("White balance (SPCC)", ""), ("Deblur", ""),
            ("Remove stars", "splits"), ("Denoise", "starless"), ("Add stars", "joins"),
        ]);

        var comet = new WorkbenchProject { Images = BuiltInWorkflows.Find(BuiltInWorkflows.CometColour)!.Build(Facts("night", track: "c/track.json")) };
        var cometNotes = WorkbenchWorkflows.Tree(comet, Catalog()).Where(static row => row.EditIndex >= 0).Select(static row => (row.Image, row.Label, row.Note)).ToArray();
        cometNotes.ShouldContain(("night-comet-stack", "Comet stack", "comet master"));
        cometNotes.ShouldContain(("night-comet", "Remove stars", "starless comet"));
        cometNotes.ShouldContain(("night-stars", "Remove stars", "splits"));
        cometNotes.ShouldContain(("night-stars", "Denoise", "starless"));
        cometNotes.Count(static row => row.Note == "joins").ShouldBe(2, "Add stars joins the stars branch and Blend the two branches");
    }

    [Fact]
    public void ThePreviewMarksAreInTheBundledFace()
    {
        var face = new FontFallbackResolver(AppFace.Text, []);

        foreach (var mark in new[] { WorkflowMarks.Split, WorkflowMarks.Join, WorkflowMarks.Step, "\u2018", "\u2019", "\u201C", "\u201D" })
        {
            face.TryResolveFont(new System.Text.Rune(mark[0])).ShouldNotBeNull($"U+{(int)mark[0]:X4} would draw blank");
        }
    }

    [Fact]
    public void TheCometWorkflowsTreeSplitsAfterTheStackAndJoinsBackOut()
    {
        var project = new WorkbenchProject { Images = BuiltInWorkflows.Find(BuiltInWorkflows.CometColour)!.Build(Facts("night", track: "c/track.json")) };

        var rows = WorkbenchWorkflows.Tree(project, Catalog()).Select(static row => (row.Kind, row.Depth, row.Image, row.EditIndex)).ToArray();

        rows.ShouldBe(
        [
            (WorkflowRowKind.Source, 0, "comet-track", -1),
            (WorkflowRowKind.Step, 0, "night-comet-stack", 0),
            (WorkflowRowKind.Step, 0, "night-comet-stack", 1),
            (WorkflowRowKind.Split, 0, "night-comet-stack", 2),
            (WorkflowRowKind.Step, 1, "night-stars", 0),
            (WorkflowRowKind.Step, 1, "night-stars", 1),
            (WorkflowRowKind.Step, 1, "night-stars", 2),
            (WorkflowRowKind.Split, 1, "night-stars", 3),
            (WorkflowRowKind.Image, 2, "night-stars-stars", -1),
            (WorkflowRowKind.Step, 2, "night-stars", 4),
            (WorkflowRowKind.Join, 1, "night-stars-back", 0),
            (WorkflowRowKind.Step, 1, "night-comet", 0),
            (WorkflowRowKind.Step, 1, "night-comet", 1),
            // Main.dc.html's last row: Blend, back at the top, after both branches it takes.
            (WorkflowRowKind.Join, 0, "night", 0),
        ]);
    }

    [Fact]
    public void ThePreviewsCometTreeNamesEachBranchOfTheStackSoNoStepHangsWithoutAParent()
    {
        var project = new WorkbenchProject { Images = BuiltInWorkflows.Find(BuiltInWorkflows.CometColour)!.Build(Facts("night", track: "c/track.json")) };

        var rows = WorkbenchWorkflows.Tree(project, Catalog(), branchHeadings: true).Select(static row => (row.Kind, row.Depth, row.Image, row.EditIndex)).ToArray();

        rows.ShouldBe(
        [
            (WorkflowRowKind.Source, 0, "comet-track", -1),
            (WorkflowRowKind.Step, 0, "night-comet-stack", 0),
            (WorkflowRowKind.Step, 0, "night-comet-stack", 1),
            (WorkflowRowKind.Split, 0, "night-comet-stack", 2),
            (WorkflowRowKind.Branch, 1, "night-stars", -1),
            (WorkflowRowKind.Step, 2, "night-stars", 0),
            (WorkflowRowKind.Step, 2, "night-stars", 1),
            (WorkflowRowKind.Step, 2, "night-stars", 2),
            (WorkflowRowKind.Split, 2, "night-stars", 3),
            (WorkflowRowKind.Image, 3, "night-stars-stars", -1),
            (WorkflowRowKind.Step, 3, "night-stars", 4),
            (WorkflowRowKind.Join, 2, "night-stars-back", 0),
            (WorkflowRowKind.Branch, 1, "night-comet", -1),
            (WorkflowRowKind.Step, 2, "night-comet", 0),
            (WorkflowRowKind.Step, 2, "night-comet", 1),
            (WorkflowRowKind.Join, 1, "night", 0),
        ]);

        WorkbenchWorkflows.Tree(project, Catalog(), branchHeadings: true).Where(static row => row.Kind is WorkflowRowKind.Branch).Select(static row => row.Label)
            .ShouldBe(["Stars", "Comet"], "each branch heading is titled by BranchTitle");
    }

    [Fact]
    public void TheDeepSkyTreeNestsAsTheMockupsDoTheMastersStepsInAndDenoiseUnderTheSplit()
    {
        var project = new WorkbenchProject { Images = BuiltInWorkflows.Find(BuiltInWorkflows.DeepSkyColour)!.Build(Facts("night")) };

        var rows = WorkbenchWorkflows.Tree(project, Catalog()).Select(static row => (row.Kind, row.Depth, row.Image, row.EditIndex)).ToArray();

        rows.ShouldBe(
        [
            // Main.dc.html and Workflow.dc.html: Calibrate, Grade, Stack 0; Crop, Gradient, White balance, Deblur, Remove stars 1; Denoise 2; Add stars 1.
            (WorkflowRowKind.Step, 0, "night-stack", 0),
            (WorkflowRowKind.Step, 0, "night-stack", 1),
            (WorkflowRowKind.Step, 0, "night-stack", 2),
            (WorkflowRowKind.Step, 1, "night-starless", 0),
            (WorkflowRowKind.Step, 1, "night-starless", 1),
            (WorkflowRowKind.Step, 1, "night-starless", 2),
            (WorkflowRowKind.Step, 1, "night-starless", 3),
            (WorkflowRowKind.Split, 1, "night-starless", 4),
            (WorkflowRowKind.Image, 2, "night-stars", -1),
            (WorkflowRowKind.Step, 2, "night-starless", 5),
            (WorkflowRowKind.Join, 1, "night", 0),
        ]);
    }
}

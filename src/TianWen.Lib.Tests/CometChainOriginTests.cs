using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.BackgroundExtraction;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;
using Scaling = TianWen.Lib.Tests.WorkbenchEnhanceParityTests.Scaling;

namespace TianWen.Lib.Tests;

/// <summary>
/// The steps the comet workflow really gives Blend (#2568), run in a project: Crop, Gradient, Deblur, Remove stars, Denoise and Add stars on
/// the stars side, Crop and Remove stars on the comet side. Each side's file keeps where it sits on the stack's reference frame, the crop
/// moves it, and Blend then places the comet by the two: a step that built its result without the input's metadata would show here as a
/// missing origin, not as a refusal at run time.
/// </summary>
[Collection("Imaging")]
public sealed class CometChainOriginTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static AlignmentProvenance Origin(string basis, int x, int y) => new(basis, CanvasOriginX: x, CanvasOriginY: y, ReferenceFrame: "ref.fits");

    private static Image Placed(Image source, AlignmentProvenance alignment)
        => new([source.GetChannelArray(0)], BitDepth.Float32, source.MaxValue, source.MinValue, 0f, source.ImageMeta with { Alignment = alignment });

    [Fact(Timeout = 600_000)]
    public async Task EveryStepOfTheCometChainKeepsItsOriginAndBlendPlacesTheCometByThem()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("comet-chain-").FullName;
        // A ring of zeros the auto crop takes off, on both plates, so each crop moves the origin the same way.
        var starsPath = WorkbenchFixtures.WriteMaster(folder, "stars-stack", Placed(WorkbenchFixtures.Master(seed: 1, ring: 8), Origin("Sidereal", 10, 20)));
        var cometPath = WorkbenchFixtures.WriteMaster(folder, "comet-stack", Placed(WorkbenchFixtures.Master(seed: 2, ring: 8), Origin("Comet", 14, 20)));
        var crop = new ProjectEdit { Operation = CropOperation.Id, Settings = new JsonObject { ["auto"] = true } };
        var removeStars = new ProjectEdit { Operation = RemoveStarsOperation.Id, Settings = new JsonObject { ["catalogue"] = "none" } };
        await WorkbenchProjectFile.WriteAsync(folder, WorkbenchFixtures.Project(
        [
            new ProjectImage { Name = "stars-stack", Path = starsPath },
            new ProjectImage { Name = "comet-stack", Path = cometPath },
            new ProjectImage
            {
                Name = "plate", From = "stars-stack",
                Edits = [crop, new() { Operation = GradientOperation.Id }, new() { Operation = DeblurOperation.Id }, removeStars, new() { Operation = DenoiseOperation.Id }],
            },
            new ProjectImage { Name = "stars-layer", From = "plate", Result = RemoveStarsOperation.Stars },
            new ProjectImage { Name = "comet", From = "comet-stack", Edits = [crop, removeStars] },
            new ProjectImage { Name = "stars-back", From = "plate", Edits = [new() { Operation = AddStarsOperation.Id, Inputs = ["stars-layer"] }] },
            new ProjectImage { Name = "blended", From = "stars-back", Edits = [new() { Operation = BlendOperation.Id, Inputs = ["comet"] }] },
        ]), ct);
        var gradient = new ClassicalBackgroundExtractor();
        var runner = new WorkbenchRunner(new OperationCatalog(
        [
            new CropOperation(),
            new GradientOperation(gradient, gradient),
            new DeblurOperation(new Scaling("Test/Deblurrer", 0.95f)),
            new RemoveStarsOperation(new Scaling("Test/Remover", 0.5f)),
            new DenoiseOperation(new Scaling("Test/Denoiser", 0.8f)),
            new AddStarsOperation(),
            new BlendOperation(),
        ]));

        var report = await runner.RunAsync(folder, new WorkbenchRunOptions { Say = output.WriteLine }, ct);

        report.Succeeded.ShouldBeTrue(string.Join("; ", report.Images.SelectMany(static image => image.Steps).Select(static step => step.Message)));
        foreach (var image in report.Images.Where(static each => each.Steps.Length > 0))
        {
            foreach (var step in image.Steps.Where(static each => each.Output is not null))
            {
                var alignment = WorkbenchFixtures.Read(Path.Combine(folder, step.Output!)).ImageMeta.Alignment;
                alignment.ShouldNotBeNull($"{image.Name}: the step that wrote {step.Output} kept where the plate sits");
                alignment.CanvasOriginX.ShouldNotBeNull($"{image.Name}: {step.Output} keeps its origin");
            }
        }

        var blended = WorkbenchFixtures.Read(Path.Combine(folder, report.Images.Single(each => each.Name == "blended").Steps[^1].Output!));
        // The same ring is cropped off both plates, so each origin moved by the same amount; the blend keeps the stars' origin, and the comet
        // plate is placed by the difference of the two, which is the 4 px the stacks started apart.
        var origin = blended.ImageMeta.Alignment.ShouldNotBeNull();
        var cometOrigin = WorkbenchFixtures.Read(Path.Combine(folder, report.Images.Single(each => each.Name == "comet").Steps[^1].Output!)).ImageMeta.Alignment.ShouldNotBeNull();
        var starsOrigin = WorkbenchFixtures.Read(Path.Combine(folder, report.Images.Single(each => each.Name == "stars-back").Steps[^1].Output!)).ImageMeta.Alignment.ShouldNotBeNull();
        (origin.CanvasOriginX, origin.CanvasOriginY).ShouldBe((starsOrigin.CanvasOriginX, starsOrigin.CanvasOriginY));
        var (blendX, blendY) = (origin.CanvasOriginX.ShouldNotBeNull(), origin.CanvasOriginY.ShouldNotBeNull());
        blendX.ShouldBeGreaterThan(10, "the crop moved the stars' origin");
        (cometOrigin.CanvasOriginX.ShouldNotBeNull() - blendX, cometOrigin.CanvasOriginY.ShouldNotBeNull() - blendY).ShouldBe((4, 0));
    }
}

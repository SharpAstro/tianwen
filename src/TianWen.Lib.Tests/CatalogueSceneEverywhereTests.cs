using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A star remover that reads catalogue planes (R16) is given the frame's scene wherever it runs, not only by
/// <c>image remove-stars</c>: the enhance program's star split and <c>image combine</c> read it by the same routine
/// (<see cref="CatalogueScene.ForRemoverAsync"/>), and every step that runs such a remover names the planes in its key (#2722).
/// </summary>
[Collection("Imaging")]
public sealed class CatalogueSceneEverywhereTests
{
    private const int Size = 64;

    // lambda Cen, the clipped-star guard's star: a frame at its place holds it at the centre.
    private const double RaHours = 11.5964;
    private const double DecDeg = -63.0198;

    internal static WCS FrameAt(double raHours, double decDeg, double arcsecPerPx, int size, double shiftPx = 0)
    {
        var scale = arcsecPerPx / 3600.0;
        return new WCS(raHours, decDeg)
        {
            CRPix1 = ((size - 1) / 2.0) + shiftPx, CRPix2 = (size - 1) / 2.0, CD1_1 = -scale, CD1_2 = 0, CD2_1 = 0, CD2_2 = scale,
        };
    }

    internal static Image Plane(int channels, float fill)
    {
        var data = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            var plane = new float[Size, Size];
            for (var y = 0; y < Size; y++)
            {
                for (var x = 0; x < Size; x++)
                {
                    plane[y, x] = fill;
                }
            }
            data[c] = plane;
        }
        return new Image(data, BitDepth.Float32, 1.0f, 0f, 0f, new ImageMeta { SensorType = channels == 3 ? SensorType.Color : SensorType.Monochrome });
    }

    [Fact]
    public async Task TheEnhanceGivesACatalogueRemoverTheFramesSceneFromTheRequestsSolution()
    {
        var ct = TestContext.Current.CancellationToken;
        var db = await SharedCatalogDB.InitAsync(ct);
        var reads = new CatalogueRecorder(takesCatalogue: true);
        var pipeline = new SharpenPipeline(starRemover: reads, objectDb: db);

        await pipeline.ProcessAsync(new SharpenRequest(Plane(3, 0.3f), [new RemoveStarsStep()], Wcs: FrameAt(RaHours, DecDeg, 2.0, Size)),
            EnhanceOptions.Default, null, ct);
        await pipeline.ProcessAsync(new SharpenRequest(Plane(3, 0.3f), [new RemoveStarsStep()]), EnhanceOptions.Default, null, ct);

        var seen = reads.Seen.ToArray();
        seen.Length.ShouldBe(2, "one split each");
        var solved = seen[0].ShouldNotBeNull("a remover that reads the planes is always handed a scene");
        solved.Solved.ShouldBeTrue("the request carried a plate solution");
        solved.Stars.ShouldContain(s => Math.Abs(s.X - ((Size - 1) / 2.0)) < 5 && Math.Abs(s.Y - ((Size - 1) / 2.0)) < 5 && s.Magnitude < 4,
            "lambda Cen stands at the frame's centre");
        seen[1].ShouldNotBeNull().Solved.ShouldBeFalse("without a solution the planes are blank, as for an unsolved frame");
    }

    [Fact]
    public async Task TheEnhanceLeavesARemoverThatReadsNoPlanesAsItWas()
    {
        var ct = TestContext.Current.CancellationToken;
        var db = await SharedCatalogDB.InitAsync(ct);
        var plain = new CatalogueRecorder(takesCatalogue: false);

        await new SharpenPipeline(starRemover: plain, objectDb: db).ProcessAsync(
            new SharpenRequest(Plane(3, 0.3f), [new RemoveStarsStep()], Wcs: FrameAt(RaHours, DecDeg, 2.0, Size)), EnhanceOptions.Default, null, ct);

        plain.Seen.ShouldHaveSingleItem().ShouldBeNull("no catalogue is read for a remover that does not read one");
    }

    [Fact]
    public async Task TheWorkbenchEnhanceStepHandsTheInputsSolutionToACatalogueRemover()
    {
        var ct = TestContext.Current.CancellationToken;
        var db = await SharedCatalogDB.InitAsync(ct);
        var reads = new CatalogueRecorder(takesCatalogue: true);
        var enhance = new EnhanceOperation(new SharpenPipeline(starRemover: reads, objectDb: db));
        using var folders = new TempFolders();
        var output = System.IO.Path.Combine(folders.Create("enhance-scene").FullName, "out.fits");
        var wcs = FrameAt(RaHours, DecDeg, 2.0, Size);
        var input = OperationInput.FromDerivation("master",
            ([NotNullWhen(true)] out Image? image, out WCS? solution, [NotNullWhen(false)] out string? refusal) =>
        {
            image = Plane(3, 0.3f);
            solution = wcs;
            refusal = null;
            return true;
        });

        var outcome = await enhance.RunAsync(new EnhanceSettings(), [input], output, null, ct);

        outcome.ShouldBe(OperationOutcome.Done);
        var scene = reads.Seen.ShouldHaveSingleItem().ShouldNotBeNull("the step ran the split on a catalogue remover");
        scene.Solved.ShouldBeTrue("the input's solution reached the remover through the step");
    }

    [Fact]
    public async Task TheHostedEnhanceGivesACatalogueRemoverTheFilesSolution()
    {
        var ct = TestContext.Current.CancellationToken;
        var db = await SharedCatalogDB.InitAsync(ct);
        var reads = new CatalogueRecorder(takesCatalogue: true);
        var enhancer = new TianWen.Hosting.HostedImageEnhancer(
            new SharpenPipeline(starRemover: reads, objectDb: db),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TianWen.Hosting.HostedImageEnhancer>.Instance);
        using var folders = new TempFolders();
        var dir = folders.Create("hosted-scene").FullName;
        var input = System.IO.Path.Combine(dir, "master.fits");
        Plane(3, 0.3f).WriteToFitsFile(input, FrameAt(RaHours, DecDeg, 2.0, Size));
        var done = new TaskCompletionSource<TianWen.Hosting.EnhanceJobCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        enhancer.Completed += (_, e) => done.TrySetResult(e);

        enhancer.TryStart(new TianWen.Hosting.Dto.EnhanceRequestDto { InputPath = input, OutputPath = System.IO.Path.Combine(dir, "out.fits") },
            EnhanceOptions.Default, ct).ShouldBeTrue();
        var completed = await done.Task.WaitAsync(ct);

        completed.Succeeded.ShouldBeTrue(completed.Error);
        var scene = reads.Seen.ShouldHaveSingleItem().ShouldNotBeNull("the hosted run split with a catalogue remover");
        scene.Solved.ShouldBeTrue("the input file's plate solution reached the remover");
    }

    /// <summary>The viewer's enhance hands the document's solution on, whole and cut by a crop (the crop's origin moves the scene).</summary>
    [Fact]
    public async Task TheViewersEnhanceGivesACatalogueRemoverTheDocumentsSolution()
    {
        var ct = TestContext.Current.CancellationToken;
        var db = await SharedCatalogDB.InitAsync(ct);
        var reads = new CatalogueRecorder(takesCatalogue: true);
        var pipeline = new SharpenPipeline(starRemover: reads, objectDb: db);
        var source = await TianWen.UI.Abstractions.AstroImageDocument.AdoptImageAsync(Plane(3, 0.3f), DebayerAlgorithm.None,
            FrameAt(RaHours, DecDeg, 2.0, Size), filePath: "viewer-scene.fits", cancellationToken: ct);

        var whole = await TianWen.UI.Abstractions.EnhanceActions.EnhanceAsync(
            source, new TianWen.UI.Abstractions.ViewerState(), pipeline, EnhanceOptions.Default, DebayerAlgorithm.None, crop: null, ct);
        var cut = await TianWen.UI.Abstractions.EnhanceActions.EnhanceAsync(
            source, new TianWen.UI.Abstractions.ViewerState(), pipeline, EnhanceOptions.Default, DebayerAlgorithm.None,
            new TianWen.Lib.Geometry.PixelRect(8, 8, 48, 48), ct);

        whole.ShouldNotBeNull();
        cut.ShouldNotBeNull();
        var seen = reads.Seen.ToArray();
        seen.Length.ShouldBe(2, "one split each");
        seen.ShouldAllBe(scene => scene != null && scene.Solved, "the document's solution reached the remover, cropped or not");
    }

    [Fact]
    public async Task TheCombineGivesEverySplitTheMastersScene()
    {
        var ct = TestContext.Current.CancellationToken;
        var db = await SharedCatalogDB.InitAsync(ct);
        var reads = new CatalogueRecorder(takesCatalogue: true);
        var combine = new CombineOperation(starRemover: reads, objectDb: db);
        var wcs = FrameAt(RaHours, DecDeg, 2.0, Size);
        OperationInput Master(string name, float fill) => OperationInput.FromDerivation(name,
            ([NotNullWhen(true)] out Image? image, out WCS? solution, [NotNullWhen(false)] out string? refusal) =>
        {
            // A fresh image a read: an operation releases what it reads.
            image = Plane(1, fill);
            solution = wcs;
            refusal = null;
            return true;
        });

        var (result, outcome) = await combine.ComposeAsync(
            new CombineSettings { Starless = true, LinearFit = CombineLinearFit.None, Catalogue = CoreCatalogueChoice.None },
            [Master("red", 0.3f), Master("green", 0.4f), Master("blue", 0.25f)], withLuminance: false, say: null, ct);

        outcome.ShouldBe(OperationOutcome.Done);
        result.ShouldNotBeNull().Rgb.Release();
        reads.Seen.Count.ShouldBe(3, "each master's split");
        reads.Seen.ShouldAllBe(scene => scene != null && scene.Solved, "every split is given the masters' scene from their solution");
    }

    [Fact]
    public void EveryStepThatRunsACatalogueRemoverNamesThePlanesInItsKey()
    {
        var reads = new CatalogueRecorder(takesCatalogue: true);
        var plain = new CatalogueRecorder(takesCatalogue: false);
        var starless = new CombineSettings { Starless = true };

        new RemoveStarsOperation(reads).ServedBy(new RemoveStarsSettings()).ShouldContain(CatalogueScene.StepKeyWords);
        new CombineOperation(starRemover: reads).ServedBy(starless).ShouldContain(CatalogueScene.StepKeyWords);
        new EnhanceOperation(new SharpenPipeline(starRemover: reads)).ServedBy(new EnhanceSettings()).ShouldContain(CatalogueScene.StepKeyWords);

        new RemoveStarsOperation(plain).ServedBy(new RemoveStarsSettings()).ShouldNotContain("catalogue planes");
        new CombineOperation(starRemover: plain).ServedBy(starless).ShouldNotContain("catalogue planes");
        new EnhanceOperation(new SharpenPipeline(starRemover: plain)).ServedBy(new EnhanceSettings()).ShouldNotContain("catalogue planes");
    }

    /// <summary>
    /// What #2722 asked of the step key holds by its make: a key is a digest of the input file's bytes, header and all
    /// (<see cref="StepKey.OfFile"/>), so the same pixels under another plate solution are another input, and every step on them
    /// another step. A solve inside a project keys its solution by its own step (<see cref="StepKey.OfFinding"/>).
    /// </summary>
    [Fact]
    public void TheSamePixelsUnderAnotherPlateSolutionAreAnotherStep()
    {
        using var folders = new TempFolders();
        var dir = folders.Create("wcs-key").FullName;
        var here = System.IO.Path.Combine(dir, "here.fits");
        var moved = System.IO.Path.Combine(dir, "moved.fits");
        Plane(3, 0.3f).WriteToFitsFile(here, FrameAt(RaHours, DecDeg, 2.0, Size));
        Plane(3, 0.3f).WriteToFitsFile(moved, FrameAt(RaHours, DecDeg, 2.0, Size, shiftPx: 1.0));

        var hereKey = StepKey.OfFile(here);
        var movedKey = StepKey.OfFile(moved);
        hereKey.ShouldNotBeEmpty();
        movedKey.ShouldNotBe(hereKey, "the plate solution is in the file the key digests");

        // One step's settings and server, on the two inputs.
        var removeStars = new RemoveStarsOperation(new CatalogueRecorder(takesCatalogue: true));
        const string settings = "{}";
        var served = removeStars.ServedBy(new RemoveStarsSettings());
        StepKey.OfStep(removeStars.Description, settings, served, [movedKey])
            .ShouldNotBe(StepKey.OfStep(removeStars.Description, settings, served, [hereKey]));
    }
}

/// <summary>A star remover that keeps half of every pixel and records the catalogue scene each run is handed.</summary>
internal sealed class CatalogueRecorder(bool takesCatalogue) : IStarRemover
{
    public string Name => takesCatalogue ? "Test/reads-catalogue" : "Test/reads-none";

    public bool TakesCatalogue => takesCatalogue;

    /// <summary>The scene each run was handed, null where none was.</summary>
    public ConcurrentQueue<CatalogueScene?> Seen { get; } = new();

    public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
        => EnhanceAsync(input, EnhanceOptions.Default, null, cancellationToken);

    public Task<Image> EnhanceAsync(Image input, EnhanceOptions options, IProgress<float>? progress = null, CancellationToken cancellationToken = default)
    {
        Seen.Enqueue(options.Catalogue);
        var (channels, w, h) = input.Shape;
        var data = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            var plane = new float[h, w];
            var src = input.GetChannelSpan(c);
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    plane[y, x] = src[(y * w) + x] * 0.5f;
                }
            }
            data[c] = plane;
        }
        return Task.FromResult(new Image(data, BitDepth.Float32, 1.0f, 0f, 0f, input.ImageMeta));
    }
}

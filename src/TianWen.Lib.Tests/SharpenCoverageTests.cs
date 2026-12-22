using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// #2652: every host hands the enhance the master's coverage on the input's grid. A file host reads the sidecar beside the
/// master and cuts it as the input was (<see cref="SharpenCoverage.For"/>); a workbench crop derived in memory cuts its
/// source's plane by its own rectangle (<see cref="OperationInput.ReadMap"/>).
/// </summary>
public sealed class SharpenCoverageTests : IDisposable
{
    private const int W = 64;
    private const int H = 48;
    private readonly TempFolders _temp = new();

    public void Dispose() => _temp.Dispose();

    /// <summary>A master with a coverage sidecar whose value at (x, y) is 100 y + x, so a cut says where it was cut.</summary>
    private string Master()
    {
        var path = Path.Combine(_temp.Create("sharpen-coverage").FullName, "master.fits");
        var master = new Image([new float[H, W]], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta { SensorType = SensorType.Monochrome });
        master.WriteToFitsFile(path, null);
        var counts = new float[H, W];
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                counts[y, x] = (100 * y) + x;
            }
        }
        var coverage = new Image([counts], BitDepth.Float32, 100 * H, 0f, 0f, new ImageMeta { SensorType = SensorType.Monochrome });
        IntegrationFitsWriter.WriteCoverageMap(path, coverage, frameCount: 100 * H);
        coverage.Release();
        master.Release();
        return path;
    }

    [Fact]
    public void TheSidecarIsHandedOnTheInputsGridAndCutAsTheInputWas()
    {
        var path = Master();

        var whole = SharpenCoverage.For(path, W, H);
        var cut = SharpenCoverage.For(path, W, H, new PixelRect(5, 7, 20, 10));

        // The sidecar is stored narrowed to an integer container scaled to its values, so a value reads back within a step.
        whole.ShouldNotBeNull();
        whole[0, 3, 2].ShouldBe(302f, 0.5f);
        cut.ShouldNotBeNull();
        (cut.Width, cut.Height).ShouldBe((20, 10));
        cut[0, 0, 0].ShouldBe(705f, 0.5f, "the cut starts at the rectangle's corner");
        whole.Release();
        cut.Release();
    }

    [Fact]
    public void NoPlaneIsHandedOffTheInputsGridOrWhereThereIsNone()
    {
        var path = Master();

        SharpenCoverage.For(path, W - 1, H).ShouldBeNull("an autocropped copy with no sidecar of its own grid");
        SharpenCoverage.For(path, W, H, new PixelRect(50, 40, 20, 10)).ShouldBeNull("a rectangle outside the plane");
        SharpenCoverage.For(Path.Combine(_temp.Create("no-sidecar").FullName, "none.fits"), W, H).ShouldBeNull();
        SharpenCoverage.For(null, W, H).ShouldBeNull();
    }

    [Fact]
    public void AWorkbenchCropInMemoryCutsItsSourcesPlane()
    {
        var path = Master();
        var crop = new CropOperation();
        var settings = new CropSettings { Auto = false, X = 4, Y = 6, Width = 32, Height = 24 };
        var derived = crop.Derive(settings, [OperationInput.FromFile(path)]);

        derived.TryRead(out var image, out _, out var refusal).ShouldBeTrue(refusal);
        var plane = derived.ReadMap(MasterMap.Coverage, image.Width, image.Height);

        plane.ShouldNotBeNull();
        (plane.Width, plane.Height).ShouldBe((image.Width, image.Height));
        plane[0, 0, 0].ShouldBe(604f, 0.5f);
        plane.Release();
        image.Release();
    }

    // A rectangle fits inside a larger plane of other pixels too, and what is cut out of that has the crop's size and passed for the crop's own:
    // each host that cuts a plane has to hold it to the master's size first. The verbs' crop always did; the workbench's crop and the viewer's
    // enhance of its crop did not (pilot's second review of #2893).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NothingIsCutOutOfAPlaneOfOtherPixels(bool imageReadFirst)
    {
        var path = Master();
        IntegrationFitsWriter.WriteCoverageMap(path,
            new Image([new float[2 * H, 2 * W]], BitDepth.Float32, 24f, 0f, 0f, new ImageMeta { SensorType = SensorType.Monochrome }), frameCount: 24);

        SharpenCoverage.For(path, W, H, new PixelRect(4, 6, 32, 24)).ShouldBeNull("the viewer's crop");

        var derived = new CropOperation().Derive(new CropSettings { Auto = false, X = 4, Y = 6, Width = 32, Height = 24 }, [OperationInput.FromFile(path)]);
        if (imageReadFirst)
        {
            derived.TryRead(out _, out _, out var refusal).ShouldBeTrue(refusal);
        }

        derived.ReadMap(MasterMap.Coverage, 32, 24).ShouldBeNull("the workbench's crop, whether the image or its map is asked for first");
    }

    /// <summary>A master of a flat sky (a zero master would read as all absent) with the coverage sidecar of <see cref="Master"/>.</summary>
    private string MasterWithSky()
    {
        var path = Master();
        var sky = new float[H, W];
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                sky[y, x] = 0.1f + (0.001f * ((x + (3 * y)) % 7));
            }
        }
        new Image([sky], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta { SensorType = SensorType.Monochrome }).WriteToFitsFile(path, null);
        return path;
    }

    /// <summary>
    /// #2652, image denoise (<see cref="DenoiseOperation"/>, the Deep sky template's denoise step): each member hands its own
    /// coverage plane to the denoiser, a plane on another grid than its member is dropped and that member denoised without
    /// one, a crop derived in memory hands its cut of its source's plane, and every plane read is released.
    /// </summary>
    [Fact]
    public async Task TheStandAloneDenoiseHandsEachMemberItsOwnPlaneAndReleasesEveryOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var outDir = _temp.Create("denoise-out").FullName;
        var read = new List<Image>();
        Image? Tracked(Image? plane)
        {
            if (plane is not null)
            {
                read.Add(plane);
            }
            return plane;
        }
        var own = MasterWithSky();
        var withOwn = OperationInput.FromFile(own);
        var offGrid = OperationInput.FromFile(MasterWithSky())
            .WithMaps(_ => Tracked(new Image([new float[H + 1, W]], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta())));
        var tracked = withOwn.WithMaps(map => Tracked(withOwn.ReadMap(map, W, H)));
        var denoiser = new CoverageRecorder();

        var outcome = await new DenoiseOperation(denoiser).RunJointAsync(new DenoiseSettings(), [tracked, offGrid],
            [new StepOutputs(Path.Combine(outDir, "own.fits")), new StepOutputs(Path.Combine(outDir, "off.fits"))], say: null, ct);

        outcome.ShouldBe(OperationOutcome.Done);
        // One call per member per pass, in the members' order (the gate may run further passes; each hands the same planes).
        denoiser.Calls.Count.ShouldBeGreaterThanOrEqualTo(2);
        denoiser.Calls.Count.ShouldBe(2 * (denoiser.Calls.Count / 2));
        for (var i = 0; i < denoiser.Calls.Count; i += 2)
        {
            denoiser.Calls[i].Size.ShouldBe((W, H));
            denoiser.Calls[i].At32.ShouldNotBeNull().ShouldBe(302f, 0.5f, "the member's own sidecar, its value at x 2, y 3");
            denoiser.Calls[i + 1].At32.ShouldBeNull("a plane on another grid is dropped and the member denoised without one");
        }
        // Two for the denoise, one a member. Then the counts that go on beside each result (OperationOutput.WriteWithCounts): the first member has
        // a coverage map and no saturation map, the second answers both with a plane on another grid.
        read.Count.ShouldBe(2 + 1 + 2);
        read.ShouldAllBe(static p => p.IsReleased, "every plane read is released, the dropped one too");
        IntegrationFitsWriter.ExistingSidecarPath(IntegrationFitsWriter.CoveragePathFor(Path.Combine(outDir, "own.fits"))).ShouldNotBeNull("the member's own coverage goes on with its result");
        IntegrationFitsWriter.ExistingSidecarPath(IntegrationFitsWriter.CoveragePathFor(Path.Combine(outDir, "off.fits"))).ShouldBeNull("a map on another grid is left behind");

        // A crop derived in memory, on its own grid: its cut of the source's plane.
        var crop = new CropOperation().Derive(new CropSettings { Auto = false, X = 4, Y = 6, Width = 32, Height = 24 }, [OperationInput.FromFile(own)]);
        var cropped = new CoverageRecorder();
        (await new DenoiseOperation(cropped).RunJointAsync(new DenoiseSettings(), [crop], [new StepOutputs(Path.Combine(outDir, "crop.fits"))], say: null, ct))
            .ShouldBe(OperationOutcome.Done);
        cropped.Calls.Count.ShouldBeGreaterThanOrEqualTo(1);
        foreach (var call in cropped.Calls)
        {
            call.Size.ShouldBe((32, 24));
            call.At00.ShouldNotBeNull().ShouldBe(604f, 0.5f, "the cut starts at the crop's corner");
        }
    }

    private sealed class CoverageRecorder : IDenoiseEnhancer
    {
        /// <summary>Each call's input size and its coverage plane's values at (0, 0) and at x 2, y 3, or null with none.</summary>
        public List<((int W, int H) Size, float? At00, float? At32)> Calls { get; } = [];

        public string Name => "Test/CoverageRecorder";

        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
        {
            Calls.Add(((input.Width, input.Height), null, null));
            return Task.FromResult(input.Affine(1.0, 0.0));
        }

        public Task<Image> EnhanceWithCoverageAsync(Image input, Image coverage, DenoiseVariant variant, EnhanceOptions options,
            IProgress<float>? progress = null, CancellationToken cancellationToken = default)
        {
            Calls.Add(((input.Width, input.Height), coverage[0, 0, 0], coverage[0, 3, 2]));
            return Task.FromResult(input.Affine(1.0, 0.0));
        }
    }
}

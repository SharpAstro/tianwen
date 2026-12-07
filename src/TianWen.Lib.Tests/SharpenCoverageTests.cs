using System;
using System.IO;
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
/// source's plane by its own rectangle (<see cref="OperationInput.ReadCoverage"/>).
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
        var cut = SharpenCoverage.For(path, 20, 10, new PixelRect(5, 7, 20, 10));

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
        SharpenCoverage.For(path, 20, 10, new PixelRect(50, 40, 20, 10)).ShouldBeNull("a rectangle outside the plane");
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
        var plane = derived.ReadCoverage();

        plane.ShouldNotBeNull();
        (plane.Width, plane.Height).ShouldBe((image.Width, image.Height));
        plane[0, 0, 0].ShouldBe(604f, 0.5f);
        plane.Release();
        image.Release();
    }
}

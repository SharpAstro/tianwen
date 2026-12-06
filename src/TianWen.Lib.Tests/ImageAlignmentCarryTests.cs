using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Where a plate sits on its stack's reference frame (CANVASX0/CANVASY0) is carried by <see cref="ImageMeta.Alignment"/>, so every
/// workbench step keeps it and a crop moves it (#2568: the comet's two branches are blended by these cards). Before, every step wrote a
/// fresh header and the cards were gone after the first one.
/// </summary>
public sealed class ImageAlignmentCarryTests : System.IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static Image Plate(AlignmentProvenance? alignment)
        => new([SyntheticStarFieldRenderer.Render(64, 48, defocusSteps: 0, exposureSeconds: 10, skyBackground: 100, readNoise: 5,
            starCount: 20, seed: 3, noiseSeed: 4)], BitDepth.Float32, 65535f, 0f, 0f, new ImageMeta { Alignment = alignment });

    private static AlignmentProvenance? ReadBack(string path)
    {
        Image.TryReadFitsFile(path, out var image).ShouldBeTrue();
        return image.ShouldNotBeNull().ImageMeta.Alignment;
    }

    [Fact(Timeout = 60_000)]
    public async Task AStepKeepsWhereThePlateSitsAndACropMovesIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("align-").FullName;
        var input = Path.Combine(folder, "comet.fits");
        Plate(new AlignmentProvenance("Comet", CanvasOriginX: 10, CanvasOriginY: 20, ReferenceFrame: "ref.fits")).WriteToFitsFile(input);

        var read = ReadBack(input).ShouldNotBeNull("the cards are read into the metadata");
        (read.Basis, read.CanvasOriginX, read.CanvasOriginY, read.ReferenceFrame).ShouldBe(("Comet", 10, 20, "ref.fits"));

        // A workbench step writes a header of its own: the origin is carried all the same.
        var stretched = Path.Combine(folder, "stretched.fits");
        (await new StretchOperation().RunAsync(new StretchSettings(), [OperationInput.FromFile(input)], stretched, null, ct)).Succeeded.ShouldBeTrue();
        var afterStep = ReadBack(stretched).ShouldNotBeNull("Stretch and save keeps where the plate sits");
        (afterStep.CanvasOriginX, afterStep.CanvasOriginY).ShouldBe((10, 20));

        // A crop moves the origin with the pixels.
        Image.TryReadFitsFile(stretched, out var plate).ShouldBeTrue();
        var cropped = plate.ShouldNotBeNull().Crop(new PixelRect(5, 7, 30, 20));
        var croppedPath = Path.Combine(folder, "cropped.fits");
        cropped.WriteToFitsFile(croppedPath);
        var afterCrop = ReadBack(croppedPath).ShouldNotBeNull();
        (afterCrop.CanvasOriginX, afterCrop.CanvasOriginY).ShouldBe((15, 27), "the crop's top-left is added to the origin");
    }

    [Fact]
    public void ACallerThatStatesItsOwnProvenanceReplacesTheInputsWhole()
    {
        var path = Path.Combine(_folders.Create("align-own-").FullName, "master.fits");
        var extras = new Dictionary<string, (object Value, string Comment)>();
        new AlignmentProvenance("Sidereal").AddHeaderCards(extras);

        Plate(new AlignmentProvenance("Comet", CanvasOriginX: 10, CanvasOriginY: 20)).WriteToFitsFile(path, null, extras);

        var read = ReadBack(path).ShouldNotBeNull();
        read.Basis.ShouldBe("Sidereal");
        read.CanvasOriginX.ShouldBeNull("no origin of the input's is left beside a provenance it does not belong to");
    }
}

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using nom.tam.fits;
using nom.tam.util;
using Shouldly;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Stretch and save (#2285): a linear image brightened to look at and written as a FITS whose header says how, so the stretch can be undone.
/// </summary>
public sealed class StretchOperationTests : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    // A linear field in ADU: the sky a little above the floor, as a master's is.
    private static Image Field()
        => new([SyntheticStarFieldRenderer.Render(256, 256, defocusSteps: 0, exposureSeconds: 10, skyBackground: 100, readNoise: 5,
            starCount: 120, seed: 5, noiseSeed: 3)], BitDepth.Float32, 65535f, 0f, 0f, new ImageMeta());

    private static float Median(Image image, int channel)
    {
        var values = image.GetChannelArray(channel).Cast<float>().Where(float.IsFinite).Order().ToArray();
        return values[values.Length / 2];
    }

    private static Header HeaderOf(string path)
    {
        using var source = new BufferedFile(path, FileAccess.Read, FileShare.Read, 4 * 2880);
        return new Fits(source).ReadHDU().Header;
    }

    [Fact(Timeout = 60_000)]
    public async Task TheSkyIsBroughtToTheBackgroundAskedForAndTheHeaderUndoesIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("stretch-").FullName;
        var input = Path.Combine(folder, "linear.fits");
        var field = Field();
        field.WriteToFitsFile(input);
        var output = Path.Combine(folder, "stretched.fits");

        var outcome = await new StretchOperation().RunAsync(new StretchSettings { Background = 0.2f }, [OperationInput.FromFile(input)], output, null, ct);

        outcome.Succeeded.ShouldBeTrue(outcome.Message);
        Image.TryReadFitsFile(output, out var stretched).ShouldBeTrue();
        Median(stretched!, 0).ShouldBe(0.2f, tolerance: 0.01f, "the sky is where it was asked to be");
        Median(field, 0).ShouldBeGreaterThan(1f, "the input was linear ADU, nowhere near it");

        var header = HeaderOf(output);
        header.GetStringValue(StretchOperation.MethodCard).ShouldBe("MTF");
        header.GetDoubleValue(StretchOperation.BackgroundCard, double.NaN).ShouldBe(0.2, tolerance: 1e-6);
        var undo = StretchOperation.ReadUndo(card => header.GetDoubleValue(card, double.NaN), stretched!.ChannelCount).ShouldNotBeNull("the header says what to undo");

        // Undone, the stretched file is the input on its unit scale again.
        var back = stretched!.MtfUnstretch(undo.Floors, undo.Balances);
        var unit = field.ScaleFloatValuesToUnit();
        Median(back, 0).ShouldBe(Median(unit, 0), tolerance: 1e-4f);
    }

    [Fact]
    public void ASkyBrightnessOutsideZeroToOneIsRefusedInWords()
    {
        var stretch = new StretchOperation();
        stretch.Refusal(new StretchSettings { Background = 0f }).ShouldNotBeNull();
        stretch.Refusal(new StretchSettings { Background = 1f }).ShouldNotBeNull();
        stretch.Refusal(new StretchSettings { Background = float.NaN }).ShouldNotBeNull();
        stretch.Refusal(new StretchSettings()).ShouldBeNull("the default is a sky at a quarter of white");
    }
}

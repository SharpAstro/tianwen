using System;
using System.Collections.Generic;
using System.IO;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Stacking;
using Xunit;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Tests;

public class IntegrationFitsWriterTests : IDisposable
{
    private readonly TempFolders _folders = new TempFolders();

    public void Dispose() => _folders.Dispose();

    private string CreateTempDir([System.Runtime.CompilerServices.CallerMemberName] string? name = null)
        => _folders.Create((name ?? "x") + "-").FullName;

    private static Image MonoFrame(float baseline, FrameType type = FrameType.Light)
    {
        var arr = new float[3, 5];
        for (var h = 0; h < 3; h++)
            for (var w = 0; w < 5; w++)
                arr[h, w] = baseline + 0.01f * (h * 5 + w);
        var meta = new ImageMeta(
            Instrument: "synthetic", ExposureStartTime: DateTimeOffset.UnixEpoch,
            ExposureDuration: TimeSpan.FromSeconds(60), FrameType: type,
            Telescope: "TestScope", PixelSizeX: 3.76f, PixelSizeY: 3.76f, FocalLength: 400, FocusPos: FocuserPositions.None,
            Filter: Filter.Luminance, BinX: 1, BinY: 1, CCDTemperature: -10f,
            SensorType: SensorType.Monochrome, BayerOffsetX: 0, BayerOffsetY: 0,
            RowOrder: RowOrder.TopDown, Latitude: float.NaN, Longitude: float.NaN);
        return new Image([arr], BitDepth.Float32, maxValue: 1f, minValue: 0f, pedestal: 0f, imageMeta: meta);
    }

    /// <summary>Two masters from one reference sit on different canvases (the union of each frame set's
    /// footprints); the origin cards are what lets them be overlaid after the fact, and a crop moves them.</summary>
    [Fact]
    public void Write_CanvasOriginCards_RoundTripAndFollowACrop()
    {
        var dir = CreateTempDir();
        var masterPath = Path.Combine(dir, "master.fits");
        var result = Integrator.Integrate(
            new List<Image> { MonoFrame(0.1f), MonoFrame(0.2f) },
            new IntegrationOptions(ApplyNormalization: false));
        var alignment = AlignmentProvenance.Sidereal with { CanvasOriginX = -63, CanvasOriginY = 25, ReferenceFrame = "ref_0033.fits" };

        IntegrationFitsWriter.Write(masterPath, result, alignment: alignment);
        var cropPath = Path.Combine(dir, "master_autocrop.fits");
        IntegrationFitsWriter.Write(cropPath, result, alignment: alignment.ForCrop(40, 12));

        using (var fits = new nom.tam.fits.Fits(masterPath))
        {
            var header = fits.ReadFirstImageHduHeaderOnly()!.Header;
            header.GetIntValue("CANVASX0", int.MinValue).ShouldBe(-63);
            header.GetIntValue("CANVASY0", int.MinValue).ShouldBe(25);
            header.GetStringValue("REFFRAME").ShouldBe("ref_0033.fits");
        }

        using (var fits = new nom.tam.fits.Fits(cropPath))
        {
            var header = fits.ReadFirstImageHduHeaderOnly()!.Header;
            header.GetIntValue("CANVASX0", int.MinValue).ShouldBe(-23);
            header.GetIntValue("CANVASY0", int.MinValue).ShouldBe(37);
        }

        // A sidereal master with no origin writes no card, so an older reader sees nothing new.
        var bare = Path.Combine(dir, "bare.fits");
        IntegrationFitsWriter.Write(bare, result);
        using (var fits = new nom.tam.fits.Fits(bare))
        {
            fits.ReadFirstImageHduHeaderOnly()!.Header.ContainsKey("CANVASX0").ShouldBeFalse();
        }
    }

    [Fact]
    public void Write_NoRejections_OnlyMasterFileWritten()
    {
        var dir = CreateTempDir();
        var masterPath = Path.Combine(dir, "master.fits");
        var result = Integrator.Integrate(
            new List<Image> { MonoFrame(0.1f), MonoFrame(0.2f) },
            new IntegrationOptions(ApplyNormalization: false));

        IntegrationFitsWriter.Write(masterPath, result);

        File.Exists(masterPath).ShouldBeTrue();
        IntegrationFitsWriter.ExistingSidecarPath(IntegrationFitsWriter.RejectionPathFor(masterPath))
            .ShouldBeNull();
    }

    [Fact]
    public void Write_WithRejections_BothFilesWritten()
    {
        var dir = CreateTempDir();
        var masterPath = Path.Combine(dir, "master.fits");

        // Five clean + one cosmic-ray hit -> sigma clip will reject -> non-zero map
        var frames = new List<Image>
        {
            MonoFrame(0.50f), MonoFrame(0.51f), MonoFrame(0.49f),
            MonoFrame(0.50f), MonoFrame(0.498f), MonoFrame(99.0f),
        };
        var result = Integrator.Integrate(frames,
            new IntegrationOptions(Rejector: new SigmaClipRejector(), ApplyNormalization: false));
        result.TotalRejections.ShouldBeGreaterThan(0);

        IntegrationFitsWriter.Write(masterPath, result);

        File.Exists(masterPath).ShouldBeTrue();
        // Through ExistingSidecarPath: a map is STORED compressed, and only that helper and the
        // writer know it. Asking File.Exists about the logical name answers no.
        IntegrationFitsWriter.ExistingSidecarPath(IntegrationFitsWriter.RejectionPathFor(masterPath))
            .ShouldNotBeNull();
    }

    /// <summary>A master and its maps are written side by side. Each file is to the byte the one that writing it by itself gives, and none is missing.</summary>
    [Fact]
    public void Write_EveryMapIsTheFileThatWritingItAloneGives()
    {
        var frames = new List<Image> { MonoFrame(0.50f), MonoFrame(0.51f), MonoFrame(0.49f), MonoFrame(0.50f), MonoFrame(0.498f), MonoFrame(99.0f) };
        var result = Integrator.Integrate(frames, new IntegrationOptions(Rejector: new SigmaClipRejector(), ApplyNormalization: false)) with
        {
            Coverage = MonoFrame(3f), StandardError = MonoFrame(0.01f), Saturation = MonoFrame(1f),
        };
        var mask = new BitMatrix(3, 5);
        mask[1, 2] = true;
        const IntegrationStrategyKind strategy = IntegrationStrategyKind.BayerDrizzle;
        var together = Path.Combine(CreateTempDir("together"), "master.fits");
        var alone = Path.Combine(CreateTempDir("alone"), "master.fits");

        IntegrationFitsWriter.Write(together, result, strategy: strategy, badPixelMask: [mask]);

        IntegrationFitsWriter.WriteRejectionMap(alone, result.RejectionMap.ShouldNotBeNull(), result.FrameCount, result.MeanRejectionRate, strategy);
        IntegrationFitsWriter.WriteCoverageMap(alone, result.Coverage.ShouldNotBeNull(), result.FrameCount, strategy);
        IntegrationFitsWriter.WriteStandardErrorMap(alone, result.StandardError.ShouldNotBeNull(), result.FrameCount, strategy);
        IntegrationFitsWriter.WriteSaturationMap(alone, result.Saturation.ShouldNotBeNull(), result.FrameCount, strategy);
        IntegrationFitsWriter.WriteBadPixelMap(alone, [mask], result.Master.ImageMeta, result.FrameCount);
        foreach (var path in (Func<string, string>[])[IntegrationFitsWriter.RejectionPathFor, IntegrationFitsWriter.CoveragePathFor, IntegrationFitsWriter.StandardErrorPathFor,
            IntegrationFitsWriter.SaturationPathFor, IntegrationFitsWriter.BadPixelPathFor])
        {
            var its = IntegrationFitsWriter.ExistingSidecarPath(path(together)).ShouldNotBeNull();
            var byItself = IntegrationFitsWriter.ExistingSidecarPath(path(alone)).ShouldNotBeNull();
            File.ReadAllBytes(its).AsSpan().SequenceEqual(File.ReadAllBytes(byItself)).ShouldBeTrue(Path.GetFileName(its));
        }
        File.Exists(together).ShouldBeTrue();
        Directory.GetFiles(Path.GetDirectoryName(together).ShouldNotBeNull()).Length.ShouldBe(6, "the master and five maps, and nothing else");
    }

    /// <summary>What goes wrong with one file is told as it was with one file after another: by its own exception.</summary>
    [Fact]
    public void Write_AFolderThatIsNotThereIsToldByItsOwnException()
    {
        var result = Integrator.Integrate(new List<Image> { MonoFrame(0.1f), MonoFrame(0.2f) }, new IntegrationOptions(ApplyNormalization: false));

        Should.Throw<DirectoryNotFoundException>(() => IntegrationFitsWriter.Write(Path.Combine(CreateTempDir(), "not-there", "master.fits"), result));
    }

    [Fact]
    public void Write_StackHeadersStampedOnMaster()
    {
        var dir = CreateTempDir();
        var masterPath = Path.Combine(dir, "stack.fits");
        var frames = new List<Image>
        {
            MonoFrame(0.50f), MonoFrame(0.51f), MonoFrame(0.49f),
            MonoFrame(0.50f), MonoFrame(99.0f),
        };
        var result = Integrator.Integrate(frames,
            new IntegrationOptions(Rejector: new SigmaClipRejector(), ApplyNormalization: false));

        IntegrationFitsWriter.Write(masterPath, result);

        // Read back and inspect headers via FITS.Lib
        using var bf = new nom.tam.util.BufferedFile(masterPath, FileAccess.Read, FileShare.Read, 1024);
        using var fits = new nom.tam.fits.Fits(bf, false);
        var hdu = fits.ReadHDUHeaderOnly();
        hdu.ShouldNotBeNull();
        hdu.Header.GetIntValue("STACK_N", -1).ShouldBe(5);
        // SBFITSEXT spells the combined-frame count SNAPSHOT; the writer stamps both
        // so MaxIm-vocabulary readers see the fact too.
        hdu.Header.GetIntValue("SNAPSHOT", -1).ShouldBe(5);
        hdu.Header.GetLongValue("REJ_TOT", -1L).ShouldBeGreaterThan(0L);
        hdu.Header.GetDoubleValue("REJ_RATE", -1.0).ShouldBeGreaterThan(0.0);
        // Custom SWCREATE overrides the ImageMeta default (which is empty
        // for our synthetic frames, but extras-supplied header wins regardless).
        // It names the version and the commit too (#3017), and a scan still knows it for ours.
        hdu.Header.GetStringValue("SWCREATE").ShouldBe(IntegrationFitsWriter.SoftwareCreator);
        IntegrationFitsWriter.SoftwareCreator.ShouldBe($"TianWen.Imaging.Stacking.Integrator {BuildInfo.Program}");
        IntegrationFitsWriter.IsTianWenMaster(masterPath).ShouldBeTrue();
        var map = IntegrationFitsWriter.ExistingSidecarPath(IntegrationFitsWriter.RejectionPathFor(masterPath)).ShouldNotBeNull();
        using (var opened = Image.OpenFits(map))
        {
            opened.ReadFirstImageHdu().ShouldNotBeNull().Header.GetStringValue("SWCREATE").ShouldBe(IntegrationFitsWriter.SoftwareCreator);
        }
        // A freshly integrated master was not modified by anything.
        hdu.Header.GetStringValue("SWMODIFY").ShouldBeNull();
    }

    [Fact]
    public void Write_ModifiedBy_StampsSwModifyOnTheMasterButNeverTheRejectionMap()
    {
        var dir = CreateTempDir();
        var masterPath = Path.Combine(dir, "sharpened.fits");
        var frames = new List<Image>
        {
            MonoFrame(0.50f), MonoFrame(0.51f), MonoFrame(0.49f),
            MonoFrame(0.50f), MonoFrame(99.0f),
        };
        var result = Integrator.Integrate(frames,
            new IntegrationOptions(Rejector: new SigmaClipRejector(), ApplyNormalization: false));
        result.TotalRejections.ShouldBeGreaterThan(0);

        IntegrationFitsWriter.Write(masterPath, result, modifiedBy: "TianWen.Test.Modifier");

        using (var bf = new nom.tam.util.BufferedFile(masterPath, FileAccess.Read, FileShare.Read, 1024))
        using (var fits = new nom.tam.fits.Fits(bf, false))
        {
            var hdu = fits.ReadHDUHeaderOnly();
            hdu.ShouldNotBeNull();
            hdu.Header.GetStringValue("SWMODIFY").ShouldBe("TianWen.Test.Modifier");
        }

        // The rejection map is the ORIGINAL integration statistic re-written beside the
        // modified pixels; a modifier card there would claim something touched it.
        var rejectionPath = IntegrationFitsWriter.ExistingSidecarPath(
            IntegrationFitsWriter.RejectionPathFor(masterPath));
        rejectionPath.ShouldNotBeNull();
        using (var fits = Image.OpenFits(rejectionPath))
        {
            // The whole HDU; only its header is asserted on.
            var hdu = fits.ReadFirstImageHdu();
            hdu.ShouldNotBeNull();
            hdu.Header.GetStringValue("SWMODIFY").ShouldBeNull();
        }
    }

    [Fact]
    public void Write_RoundTripsMasterPixels()
    {
        var dir = CreateTempDir();
        var masterPath = Path.Combine(dir, "master.fits");
        var frames = new List<Image> { MonoFrame(0.3f), MonoFrame(0.4f) };
        var result = Integrator.Integrate(frames, new IntegrationOptions(ApplyNormalization: false));

        IntegrationFitsWriter.Write(masterPath, result);

        Image.TryReadFitsFile(masterPath, out var loaded).ShouldBeTrue();
        loaded.ShouldNotBeNull();
        // Pixel (0, 0): (0.3 + 0.4) / 2 = 0.35
        loaded[0, 0, 0].ShouldBe(0.35f, tolerance: 1e-5f);
    }

    [Fact]
    public void RejectionPathFor_AppendsSuffixCorrectly()
    {
        // Use absolute path with native separators to avoid OS-specific
        // Path.GetDirectoryName / Path.Combine normalization differences.
        var inputA = Path.Combine("data", "master.fits");
        IntegrationFitsWriter.RejectionPathFor(inputA)
            .ShouldBe(Path.Combine("data", "master.rejection.fits"));

        var inputB = Path.Combine("user", "m31.fit");
        IntegrationFitsWriter.RejectionPathFor(inputB)
            .ShouldBe(Path.Combine("user", "m31.fit.rejection.fits"), "m31.fits beside it has m31.rejection.fits");

        // No-dir case: just the filename.
        IntegrationFitsWriter.RejectionPathFor("solo.fits")
            .ShouldBe("solo.rejection.fits");
    }
}

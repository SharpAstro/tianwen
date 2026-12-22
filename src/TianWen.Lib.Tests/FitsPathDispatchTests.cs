using System;
using System.IO;
using Shouldly;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Which names <see cref="Image.TryReadImageFile(string, out Image?, out TianWen.Lib.Astrometry.WCS?)"/> reads as FITS.
/// </summary>
/// <remarks>
/// <c>tianwen solve</c> moved from <c>TryReadFitsFile</c>, which reads any name ending <c>.gz</c> as gzipped FITS, to
/// the format-agnostic reader so a PoleMaster PNG solves too; the dispatch had to keep what the old call read, and did
/// not for <c>x.fits.gz</c> (reported on PR #2036).
/// </remarks>
[Collection("Imaging")]
public class FitsPathDispatchTests : IDisposable
{
    private const int W = 24;
    private const int H = 16;

    private readonly TempFolders _temp = new TempFolders();

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData("a.fits", true)]
    [InlineData("a.FIT", true)]
    [InlineData("a.fts", true)]
    [InlineData("a.fz", true)]
    [InlineData("a.fit.fz", true)]
    [InlineData("a.fits.gz", true)]
    [InlineData("A.FITS.GZ", true)]
    [InlineData("a.png", false)]
    [InlineData("a.tif", false)]
    [InlineData("a.cr3", false)]
    [InlineData("a", false)]
    public void AFitsNameIsOneTheFitsReaderTakes(string name, bool isFits)
        => Image.IsFitsPath(name).ShouldBe(isFits);

    /// <summary>What a verb's <c>-o</c> and a project's export write under a name given to them: that name where it says what the file is, else
    /// the name with <c>.fits</c> after it.</summary>
    [Theory]
    [InlineData("a.fits", "a.fits")]
    [InlineData("a.FIT", "a.FIT")]
    [InlineData("a.fts", "a.fts")]
    [InlineData("a.fits.gz", "a.fits.gz")]
    [InlineData("A.FIT.GZ", "A.FIT.GZ")]
    [InlineData("a", "a.fits")]
    [InlineData("a.tif", "a.tif.fits")]
    // Nothing here writes fpack's compression, and a .gz after any other name may be an archive.
    [InlineData("a.fits.fz", "a.fits.fz.fits")]
    [InlineData("a.gz", "a.gz.fits")]
    [InlineData("night.tar.gz", "night.tar.gz.fits")]
    public void AFitsImageIsWrittenUnderANameThatSaysWhatItIs(string asked, string written)
    {
        Image.FitsOutputPath(asked).ShouldBe(written);
        Image.IsFitsPath(written).ShouldBeTrue("a reader takes it for the FITS file it is");
        Image.FitsOutputPath(written).ShouldBe(written);
    }

    [Fact]
    public void AGzippedFitsFileReadsThroughTheFormatAgnosticReader()
    {
        var folder = _temp.Create("fits-gz").FullName;
        var plain = Path.Combine(folder, "frame.fits");
        var gzipped = Path.Combine(folder, "frame.fits" + Image.GzipSuffix);

        var plane = new float[H, W];
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                plane[y, x] = 0.25f + (x * 0.01f) + (y * 0.001f);
            }
        }

        var image = new Image([plane], BitDepth.Float32, maxValue: 1f, minValue: 0f, pedestal: 0f,
            new ImageMeta { SensorType = SensorType.Monochrome });
        image.WriteToFitsFile(plain);
        image.WriteToFitsFile(gzipped);

        // The compressed file really is gzip, or the test would pass over a plain file with a .gz name.
        using (var stream = File.OpenRead(gzipped))
        {
            stream.ReadByte().ShouldBe(0x1f);
            stream.ReadByte().ShouldBe(0x8b);
        }

        Image.TryReadImageFile(plain, out var fromPlain, out _).ShouldBeTrue("the plain file reads");
        Image.TryReadImageFile(gzipped, out var fromGzipped, out _).ShouldBeTrue("a .fits.gz reads as FITS, as it did through TryReadFitsFile");

        fromGzipped.Width.ShouldBe(W);
        fromGzipped.Height.ShouldBe(H);
        fromGzipped.GetChannelSpan(0).SequenceEqual(fromPlain.GetChannelSpan(0)).ShouldBeTrue("the same pixels as the uncompressed file");
    }

    /// <summary>
    /// The archive scan reads a gzipped light's header as it does a plain one's. It reads headers alone, and FITS.Lib 7.0's
    /// header-only read asked a gzip stream where it was before it skipped the pixels: the stream refused, the scan's catch took
    /// that for a bad file, and every <c>.fits.gz</c> light was left out without a word (FITS.Lib#15, fixed in 7.1).
    /// </summary>
    [Fact]
    public void TheArchiveScanReadsAGzippedLightsHeaderAsAPlainOnes()
    {
        var folder = _temp.Create("fits-gz-scan").FullName;
        var plain = Path.Combine(folder, "light.fits");
        var gzipped = Path.Combine(folder, "light.fits" + Image.GzipSuffix);
        var image = new Image([new float[H, W]], BitDepth.Float32, maxValue: 1f, minValue: 0f, pedestal: 0f,
            new ImageMeta { SensorType = SensorType.Monochrome, ExposureStartTime = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero) });
        image.WriteToFitsFile(plain);
        image.WriteToFitsFile(gzipped);

        Image.TryReadFitsHeader(plain, out var fromPlain).ShouldBeTrue("premise: the plain light's header reads");
        Image.TryReadFitsHeader(gzipped, out var fromGzipped).ShouldBeTrue("the gzipped light is found, not left out as unreadable");
        (fromGzipped.Width, fromGzipped.Height).ShouldBe((fromPlain.Width, fromPlain.Height));
        FitsHeaderListing.Read(gzipped).ShouldHaveSingleItem().Holds.ShouldBe(FitsHeaderListing.Read(plain).ShouldHaveSingleItem().Holds);
    }
}

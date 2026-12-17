using System;
using System.Diagnostics;
using System.IO;
using TianWen.Lib.Imaging;
using Xunit;
using Xunit.Sdk;

namespace TianWen.Lib.Tests;

/// <summary>
/// What a header-only read of a gzipped full-size light costs against the same light plain (PR #2818). FITS.Lib 7.1 skips
/// a gzip stream's data block by inflating and discarding it, so the archive scan pays a full decode per <c>.fits.gz</c>
/// light where a plain file costs one read-ahead. Opt-in (<see cref="TimingTestGate"/>), prints the multiple and asserts
/// nothing about time.
/// </summary>
[Collection(TimingCollection.Name)]
[Trait("Category", "Timing")]
public class GzippedHeaderReadCostProbe(ITestOutputHelper output) : IDisposable
{
    private const int W = 6248;
    private const int H = 4176;
    private const int Readings = 5;

    private readonly TempFolders _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact(Timeout = 300_000)]
    public void AHeaderReadOfAGzippedFullSizeLightAgainstAPlainOne()
    {
        TimingTestGate.SkipUnlessOptedIn();

        var folder = _temp.Create("gz-header-cost").FullName;
        var plain = Path.Combine(folder, "light.fits");
        var gzipped = plain + Image.GzipSuffix;

        // Noise-like 16-bit values, so the gzip stream is as hard to inflate as a real sky's is.
        var pixels = new float[H, W];
        var random = new Random(2818);
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                pixels[y, x] = 1000f + random.Next(0, 4096);
            }
        }

        var image = new Image([pixels], BitDepth.Int16, maxValue: 65535f, minValue: 0f, pedestal: 0f,
            new ImageMeta { SensorType = SensorType.Monochrome, ExposureStartTime = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero) });
        image.WriteToFitsFile(plain);
        image.WriteToFitsFile(gzipped);

        // One warm-up of each, then the least of several readings: a loaded machine only ever adds time.
        var plainLeast = Least(plain);
        var gzippedLeast = Least(gzipped);

        output.WriteLine($"{W}x{H} 16-bit; plain {new FileInfo(plain).Length / 1048576.0:F1} MB, gzipped {new FileInfo(gzipped).Length / 1048576.0:F1} MB");
        output.WriteLine($"header-only read, least of {Readings}: plain {plainLeast.TotalMilliseconds:F2} ms, gzipped {gzippedLeast.TotalMilliseconds:F2} ms, multiple {gzippedLeast / plainLeast:F0}x");
    }

    private static TimeSpan Least(string path)
    {
        Assert.True(Image.TryReadFitsHeader(path, out _), "the header reads");
        var least = TimeSpan.MaxValue;
        for (var i = 0; i < Readings; i++)
        {
            TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
            var started = Stopwatch.GetTimestamp();
            Assert.True(Image.TryReadFitsHeader(path, out _), "the header reads");
            var took = Stopwatch.GetElapsedTime(started);
            if (took < least)
            {
                least = took;
            }
        }

        return least;
    }
}

using System;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Planetary;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A cancelled stack stops inside a limb fit. The fit took no token, and a cold one lasts tens of seconds, so a test past its 300 s
/// ended 87 s late (#1368) and a person who cancelled a stack waited as long.
/// </summary>
public class PlanetaryLimbFitCancellationTests
{
    private const int Size = FrameDerotationCaptures.Size;

    private static readonly PlanetAspect Aspect = PhysicalEphemeris.Compute(CatalogIndex.Jupiter, FrameDerotationCaptures.Night);

    private static float[] Disk() => FrameDerotationCaptures.Render(Aspect, FrameDerotationCaptures.Disk, Size);

    private static Image ImageOf(params float[][] planes)
    {
        var data = new float[planes.Length][,];
        for (var c = 0; c < planes.Length; c++)
        {
            data[c] = new float[Size, Size];
            Buffer.BlockCopy(planes[c], 0, data[c], 0, planes[c].Length * sizeof(float));
        }
        return new Image(data, BitDepth.Float32, 1f, 0f, 0f, default);
    }

    [Fact(Timeout = 60_000)]
    public async Task ACancelledFitEndsWithoutAnAnswer()
    {
        var disk = Disk();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        Should.Throw<OperationCanceledException>(() => PlanetaryLimbFit.Fit(ImageOf(disk), PlanetaryLimbFit.OptionsFor(Aspect), cancelled.Token));
    }

    [Fact(Timeout = 60_000)]
    public async Task TheDerotationAndTheColourAlignmentOfACancelledStackStopInTheirFits()
    {
        var disk = Disk();
        var night = FrameDerotationCaptures.Night;
        var frame = new float[Size, Size];
        Buffer.BlockCopy(disk, 0, frame, 0, disk.Length * sizeof(float));
        using var stream = new InMemoryFrameStream([frame, frame], [night, night.AddMinutes(1)]);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        Should.Throw<OperationCanceledException>(() => FrameDerotator.Create(stream, ImageOf(disk), 0, new PlanetaryDerotationOptions(CatalogIndex.Jupiter),
            alignTileSize: 0, whiten: false, cancelled.Token));
        Should.Throw<OperationCanceledException>(() => PlanetaryChannelAlignment.Align(ImageOf(disk, disk, disk), PlanetaryFrameLayout.Rgb,
            PlanetaryLimbFit.OptionsFor(Aspect), cancelled.Token));
    }
}

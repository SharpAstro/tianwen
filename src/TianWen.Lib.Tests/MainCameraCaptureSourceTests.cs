using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing;
using TianWen.Lib.Sequencing.PolarAlignment;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>How a polar alignment has the main camera's photos solved.</summary>
public class MainCameraCaptureSourceTests(ITestOutputHelper output)
{
    /// <summary>
    /// Near the mount's word alone where the exposure is short, as the guider's are (<see cref="GuiderCaptureSourceTests"/>): one rule for both, which the photo carries with it
    /// (<see cref="CaptureResult.SearchRadiusDeg"/>).
    /// </summary>
    [Theory]
    [InlineData(100, true, CaptureResult.MountWordRadiusDeg)]
    [InlineData(1000, true, null)]
    [InlineData(100, false, null)]
    public async Task AShortExposureIsSolvedNearTheMountsWordAlone(int milliseconds, bool mountSpeaks, double? radius)
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 4, 27, 10, 0, 0, TimeSpan.Zero));
        await using var camera = new FakeCameraDriver(new FakeDevice(DeviceType.Camera, 2), new FakeExternal(output, time).BuildServiceProvider());
        await camera.ConnectAsync(ct);
        camera.SetFrameSize(64, 48);
        camera.Target = mountSpeaks ? new Target(3.5, -88.0, "SCP", null) : null;
        var source = new MainCameraCaptureSource(camera, "Test camera", focalLengthMm: 200, apertureMm: 50, "Test OTA", focuser: null, filterWheel: null, mount: null, "SCP", catalogDb: null,
            time, imageReadyPollInterval: TimeSpan.FromMilliseconds(50), NullLogger.Instance);
        var solver = Substitute.For<IPlateSolver>();

        await source.CaptureAndSolveAsync(TimeSpan.FromMilliseconds(milliseconds), solver, ct);

        await solver.Received(1).SolveImageAsync(Arg.Any<Image>(), Arg.Any<ImageDim?>(), Arg.Any<float>(), mountSpeaks ? new WCS(3.5, -88.0) : null, radius, Arg.Any<CancellationToken>());
    }
}

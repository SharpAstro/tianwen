using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.DAL;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using Xunit;
using HeldCell = TianWen.Lib.Devices.DeviceDriverBase<TianWen.Lib.Devices.Fake.FakeDevice, TianWen.Lib.Tests.FakeCmosCamera>.DeviceInfoCell;

namespace TianWen.Lib.Tests;

/// <summary>
/// A reopen or a reset of a DAL camera publishes the device info it found again as one reference swap of a new cell, so a
/// reader on any thread sees one whole open, never a struct torn between two (#1598). The recovery is held at three points
/// (just before the publish, just after it as the vendor's step begins, and while the settings go back), and at each a reader
/// on another thread reads the published device info and the cell it held from before the recovery.
/// </summary>
/// <remarks>
/// Covers the video stream's reopen and reset rungs (<c>DALCameraDriver.Video.cs</c>, #1596) and the lost-exposure reset
/// (<c>DALCameraDriver.Recovery.cs</c>). The fake carries each open's number in three fields
/// (<see cref="FakeCmosCamera.IsWhole"/>), so a read that mixed two opens is detected.
/// </remarks>
[Collection("Devices")]
public class DALCameraRecoveryPublicationTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Exposure = TimeSpan.FromSeconds(10);

    [Fact(Timeout = 30_000)]
    public async Task AStreamReopenPublishesTheDeviceInfoItFoundAsOneWholeOpen()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output, canStream: true);
        camera.NumX = 64;
        camera.NumY = 32;

        await using var frames = camera.CaptureVideoAsync(new VideoCaptureOptions(TimeSpan.FromMilliseconds(1)), ct).GetAsyncEnumerator(ct);
        (await NextAsync(frames)).Release();
        var held = camera.PublishedDeviceInfoCell;
        using var pauses = new RecoveryPauses(camera, state, targetOpen: 2, ct);
        state.Stall(FakeCmosState.Cure.Reopen);

        var recovery = Task.Run(async () =>
        {
            while (camera.VideoRecoveries < 1)
            {
                (await NextAsync(frames)).Release();
            }
        }, ct);

        await pauses.CheckEveryPointAsync(held);
        await recovery;

        camera.VideoRecoveryLog.Single().Rung.ShouldBe(TestDalCameraDriver.VideoRecoveryRung.Reopen);
        AssertPublishedWhole(camera, held, targetOpen: 2);
    }

    [Fact(Timeout = 30_000)]
    public async Task AStreamResetPublishesTheDeviceInfoItFoundAsOneWholeOpen()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output, canReset: true, canStream: true);
        camera.NumX = 64;
        camera.NumY = 32;

        await using var frames = camera.CaptureVideoAsync(new VideoCaptureOptions(TimeSpan.FromMilliseconds(1)), ct).GetAsyncEnumerator(ct);
        (await NextAsync(frames)).Release();
        var held = camera.PublishedDeviceInfoCell;
        // The ladder reopens first (open 2) and a stall only a reset cures goes on to the reset (open 3): the points held are the reset's.
        using var pauses = new RecoveryPauses(camera, state, targetOpen: 3, ct);
        state.Stall(FakeCmosState.Cure.Reset);

        var recovery = Task.Run(async () =>
        {
            while (camera.VideoRecoveries < 1)
            {
                (await NextAsync(frames)).Release();
            }
        }, ct);

        await pauses.CheckEveryPointAsync(held);
        await recovery;

        camera.VideoRecoveryLog.Single().Rung.ShouldBe(TestDalCameraDriver.VideoRecoveryRung.Reset);
        state.ResetCount.ShouldBe(1);
        AssertPublishedWhole(camera, held, targetOpen: 3);
    }

    [Fact(Timeout = 30_000)]
    public async Task TheLostExposureResetPublishesTheDeviceInfoItFoundAsOneWholeOpen()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, time) = await ScriptedDalCamera.ConnectAsync(output, canReset: true);
        state.LoseNext = 2;
        for (var lost = 0; lost < 2; lost++)
        {
            await camera.StartExposureAsync(Exposure, cancellationToken: ct);
            time.Advance(Exposure + TestDalCameraDriver.Grace(Exposure) + TimeSpan.FromSeconds(1));
            (await camera.GetCameraStateAsync(ct)).ShouldBe(CameraState.Idle);
        }
        state.ResetCount.ShouldBe(0, "the reset waits for the next exposure");

        var held = camera.PublishedDeviceInfoCell;
        using var pauses = new RecoveryPauses(camera, state, targetOpen: 2, ct);

        // The next start runs the reset on the caller's thread, so it is started from a task of its own and held there.
        var start = Task.Run(async () => await camera.StartExposureAsync(Exposure, cancellationToken: ct), ct);

        await pauses.CheckEveryPointAsync(held);
        await start;

        state.ResetCount.ShouldBe(1);
        AssertPublishedWhole(camera, held, targetOpen: 2);
    }

    private static readonly SettingsRead Configured = new(2, 2, 40, 30, 5, 3, BitDepth.Int8, true);

    /// <summary>Bin 2, a sub-frame, 8 bit and the fast readout: none of it the power-on default of the full frame at bin 1.</summary>
    private static async Task ConfigureAsync(TestDalCameraDriver camera, CancellationToken ct)
    {
        camera.BinX = 2;
        camera.BinY = 2;
        camera.NumX = 40;
        camera.NumY = 30;
        camera.StartX = 5;
        camera.StartY = 3;
        await camera.SetBitDepthAsync(BitDepth.Int8, ct);
        await camera.SetFastReadoutAsync(true, ct);
        (await SettingsRead.OfAsync(camera, ct)).ShouldBe(Configured);
    }

    [Fact(Timeout = 30_000)]
    public async Task AStreamReopenKeepsTheCamerasSettingsReadableAtEveryPoint()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output, canStream: true, hasHighSpeed: true,
            formats: [PixelDataFormat.RAW8, PixelDataFormat.RAW16]);
        await ConfigureAsync(camera, ct);

        await using var frames = camera.CaptureVideoAsync(new VideoCaptureOptions(TimeSpan.FromMilliseconds(1)), ct).GetAsyncEnumerator(ct);
        (await NextAsync(frames)).Release();
        var held = camera.PublishedDeviceInfoCell;
        using var pauses = new RecoveryPauses(camera, state, targetOpen: 2, ct) { ExpectedSettings = Configured };
        state.Stall(FakeCmosState.Cure.Reopen);

        var recovery = Task.Run(async () =>
        {
            while (camera.VideoRecoveries < 1)
            {
                (await NextAsync(frames)).Release();
            }
        }, ct);

        await pauses.CheckEveryPointAsync(held);
        await recovery;

        (await SettingsRead.OfAsync(camera, ct)).ShouldBe(Configured);
    }

    [Fact(Timeout = 30_000)]
    public async Task AStreamResetKeepsTheCamerasSettingsReadableAtEveryPoint()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output, canReset: true, canStream: true, hasHighSpeed: true,
            formats: [PixelDataFormat.RAW8, PixelDataFormat.RAW16]);
        await ConfigureAsync(camera, ct);

        await using var frames = camera.CaptureVideoAsync(new VideoCaptureOptions(TimeSpan.FromMilliseconds(1)), ct).GetAsyncEnumerator(ct);
        (await NextAsync(frames)).Release();
        var held = camera.PublishedDeviceInfoCell;
        using var pauses = new RecoveryPauses(camera, state, targetOpen: 3, ct) { ExpectedSettings = Configured };
        state.Stall(FakeCmosState.Cure.Reset);

        var recovery = Task.Run(async () =>
        {
            while (camera.VideoRecoveries < 1)
            {
                (await NextAsync(frames)).Release();
            }
        }, ct);

        await pauses.CheckEveryPointAsync(held);
        await recovery;

        (await SettingsRead.OfAsync(camera, ct)).ShouldBe(Configured);
    }

    [Fact(Timeout = 30_000)]
    public async Task TheLostExposureResetKeepsTheCamerasSettingsReadableAtEveryPoint()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, time) = await ScriptedDalCamera.ConnectAsync(output, canReset: true, hasHighSpeed: true,
            formats: [PixelDataFormat.RAW8, PixelDataFormat.RAW16]);
        await ConfigureAsync(camera, ct);
        await LoseTwoExposuresAsync(camera, state, time, ct);

        var held = camera.PublishedDeviceInfoCell;
        using var pauses = new RecoveryPauses(camera, state, targetOpen: 2, ct) { ExpectedSettings = Configured };
        var start = Task.Run(async () => await camera.StartExposureAsync(Exposure, cancellationToken: ct), ct);

        await pauses.CheckEveryPointAsync(held);
        await start;

        (await SettingsRead.OfAsync(camera, ct)).ShouldBe(Configured);
    }

    [Fact(Timeout = 30_000)]
    public async Task ASetterThatLandsDuringTheLostExposureResetIsKept()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, time) = await ScriptedDalCamera.ConnectAsync(output, canReset: true, hasHighSpeed: true,
            formats: [PixelDataFormat.RAW8, PixelDataFormat.RAW16]);
        await ConfigureAsync(camera, ct);
        await LoseTwoExposuresAsync(camera, state, time, ct);

        var held = camera.PublishedDeviceInfoCell;
        using var pauses = new RecoveryPauses(camera, state, targetOpen: 2, ct)
        {
            ExpectedSettings = Configured,
            AtSettingsGoBack = () => Task.Run(() => { camera.NumX = 36; }, ct),
        };
        var start = Task.Run(async () => await camera.StartExposureAsync(Exposure, cancellationToken: ct), ct);

        await pauses.CheckEveryPointAsync(held);
        await start;

        camera.NumX.ShouldBe(36, "a NumX set during the recovery is kept, not overwritten by the copy read before the close");
        (await SettingsRead.OfAsync(camera, ct)).ShouldBe(Configured with { NumX = 36 });
    }

    private static async Task LoseTwoExposuresAsync(TestDalCameraDriver camera, FakeCmosState state, FakeTimeProviderWrapper time, CancellationToken ct)
    {
        state.LoseNext = 2;
        for (var lost = 0; lost < 2; lost++)
        {
            await camera.StartExposureAsync(Exposure, cancellationToken: ct);
            time.Advance(Exposure + TestDalCameraDriver.Grace(Exposure) + TimeSpan.FromSeconds(1));
            (await camera.GetCameraStateAsync(ct)).ShouldBe(CameraState.Idle);
        }
        state.ResetCount.ShouldBe(0, "the reset waits for the next exposure");
    }

    /// <summary>After the recovery: the new open is published whole, in a new cell, and the cell held from before still reads the first open whole.</summary>
    private static void AssertPublishedWhole(TestDalCameraDriver camera, HeldCell held, int targetOpen)
    {
        ReferenceEquals(camera.PublishedDeviceInfoCell, held).ShouldBeFalse("the recovery published a new cell");
        var published = camera.ReadDeviceInfo();
        published.IsWhole.ShouldBeTrue();
        published.OpenNumber.ShouldBe(targetOpen);
        held.Value.IsWhole.ShouldBeTrue("the cell held from before the recovery is still one whole open");
        held.Value.OpenNumber.ShouldBe(1);
    }

    private static async Task<Image> NextAsync(IAsyncEnumerator<Image> frames)
    {
        (await frames.MoveNextAsync()).ShouldBeTrue("the stream goes on until it is stopped");
        return frames.Current;
    }
}

/// <summary>What a reader sees of the camera's settings through the public surface.</summary>
internal readonly record struct SettingsRead(int BinX, int BinY, int NumX, int NumY, int StartX, int StartY, BitDepth? BitDepth, bool FastReadout)
{
    public static async Task<SettingsRead> OfAsync(TestDalCameraDriver camera, CancellationToken ct)
        => new(camera.BinX, camera.BinY, camera.NumX, camera.NumY, camera.StartX, camera.StartY,
            await camera.GetBitDepthAsync(ct), await camera.GetFastReadoutAsync(ct));
}

/// <summary>
/// Holds a recovery at the three points a reader can see the device info in: just before the publish (the open found, nothing
/// published yet), as the vendor's step begins (published, nothing read from it yet) and as the settings go back (published,
/// the recovery using it). The recovery's thread blocks at each on an event; the test thread reads from another thread and
/// then lets it go. Nothing here polls or waits on a clock.
/// </summary>
internal sealed class RecoveryPauses : IDisposable
{
    private sealed class Point(CancellationToken ct) : IDisposable
    {
        private readonly ManualResetEventSlim _reached = new();
        private readonly ManualResetEventSlim _go = new();

        /// <summary>The recovery's thread: says it is here and waits to be let go.</summary>
        public void Hold()
        {
            _reached.Set();
            _go.Wait(ct);
        }

        /// <summary>The test's thread: waits until the recovery is held here.</summary>
        public void WaitReached() => _reached.Wait(ct);

        public void Go() => _go.Set();

        public void Dispose()
        {
            // Opens the point for good, so a recovery blocked here is never left waiting on a failed assertion.
            // The events are deliberately not disposed: a recovery thread may still be inside Wait on _go (or the test
            // thread on _reached) when this runs, and disposing a ManualResetEventSlim under a waiter throws
            // ObjectDisposedException on that thread. Set() releases every waiter; the events hold no handle until a
            // waiter blocks, and the GC reclaims them.
            _go.Set();
            _reached.Set();
        }
    }

    /// <summary>When set, a reader on another thread also reads the settings at each point and gets exactly these (#1598).</summary>
    public SettingsRead? ExpectedSettings { get; init; }

    /// <summary>Run from another thread while the recovery is held as the settings go back, before it is let go.</summary>
    public Func<Task>? AtSettingsGoBack { get; init; }

    private readonly TestDalCameraDriver _camera;
    private readonly int _targetOpen;
    private readonly Point _beforePublish;
    private readonly Point _afterPublish;
    private readonly Point _settingsGoBack;

    public RecoveryPauses(TestDalCameraDriver camera, FakeCmosState state, int targetOpen, CancellationToken ct)
    {
        _camera = camera;
        _targetOpen = targetOpen;
        _beforePublish = new Point(ct);
        _afterPublish = new Point(ct);
        _settingsGoBack = new Point(ct);
        var settingsSeen = 0;

        // The open being recovered to: found and opened, with nothing published yet.
        state.OnOpened = open =>
        {
            if (open == targetOpen)
            {
                _beforePublish.Hold();
            }
        };
        // The same open, published: the driver's own step begins on it.
        camera.OnSdkInit = inits =>
        {
            if (inits == targetOpen)
            {
                _afterPublish.Hold();
            }
        };
        // The first setting written to the open once it is published: the recovery putting the camera back as it was.
        state.OnSetControl = _ =>
        {
            if (state.Opens == targetOpen && Interlocked.Increment(ref settingsSeen) == 1)
            {
                _settingsGoBack.Hold();
            }
        };
    }

    /// <summary>What a reader on another thread saw at one point.</summary>
    private readonly record struct Seen(FakeCmosCamera Published, FakeCmosCamera Held, bool PublishedIsHeld);

    /// <summary>
    /// At each point in order: waits for the recovery to be held there, reads on another thread the published device info and
    /// the cell held from before, asserts what it saw, and lets the recovery go on.
    /// </summary>
    public async Task CheckEveryPointAsync(HeldCell held)
    {
        var oldOpen = _targetOpen - 1;

        await CheckAsync(_beforePublish, held, expectedOpen: oldOpen, publishedIsHeld: _targetOpen == 2, "before the publish: the last open, whole");
        await CheckAsync(_afterPublish, held, expectedOpen: _targetOpen, publishedIsHeld: false, "once published: the new open, whole");
        await CheckAsync(_settingsGoBack, held, expectedOpen: _targetOpen, publishedIsHeld: false, "while the settings go back: the new open, whole");
    }

    private async Task CheckAsync(Point point, HeldCell held, int expectedOpen, bool publishedIsHeld, string why)
    {
        point.WaitReached();
        var seen = await Task.Run(() => new Seen(_camera.ReadDeviceInfo(), held.Value, ReferenceEquals(_camera.PublishedDeviceInfoCell, held)));

        seen.Published.IsWhole.ShouldBeTrue($"{why}: a read of the device info mixed two opens");
        seen.Published.OpenNumber.ShouldBe(expectedOpen, why);
        seen.Held.IsWhole.ShouldBeTrue("the cell held from before the recovery stayed one whole open");
        seen.Held.OpenNumber.ShouldBe(1, "the cell held from before the recovery is still the first open");
        seen.PublishedIsHeld.ShouldBe(publishedIsHeld, why);
        if (ExpectedSettings is { } expected)
        {
            var settings = await Task.Run(async () => await SettingsRead.OfAsync(_camera, CancellationToken.None));
            settings.ShouldBe(expected, $"{why}: the settings read were not the camera's own");
        }
        if (ReferenceEquals(point, _settingsGoBack) && AtSettingsGoBack is { } during)
        {
            await during();
        }
        point.Go();
    }

    public void Dispose()
    {
        _beforePublish.Dispose();
        _afterPublish.Dispose();
        _settingsGoBack.Dispose();
    }
}

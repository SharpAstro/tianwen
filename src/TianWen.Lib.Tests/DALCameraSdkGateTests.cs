using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.DAL;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// No call into a vendor's SDK runs on a camera the SDK has closed (#1758). On hardware such a call is a use-after-free
/// inside the vendor's library, an access violation no .NET handler catches, which ends the node with any cooler left as
/// it was. A close waits for the calls inside the SDK to come back, gives up rather than close under one that does not,
/// and a call after the close is refused at the gate without reaching the SDK.
/// </summary>
[Collection("Devices")]
public class DALCameraSdkGateTests(ITestOutputHelper output)
{
    [Fact(Timeout = 60_000)]
    public async Task ADisconnectNeverClosesUnderACallStillInsideTheSdk()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output);
        using var inside = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        state.OnGetControl = control =>
        {
            if (control is CMOSControlType.TemperatureDeci)
            {
                inside.Set();
                release.Wait(ct);
            }
        };

        // A telemetry read held inside the SDK, as a poll from the GUI or the node would be.
        var read = Task.Run(async () => await camera.GetCCDTemperatureAsync(ct), ct);
        inside.Wait(ct);
        camera.SdkCallsInFlight.ShouldBe(1);

        // The disconnect waits for it, and (the fake clock running out its bound at once) gives up rather than close.
        await Should.ThrowAsync<System.InvalidOperationException>(async () => await camera.DisconnectAsync(ct));
        state.Closes.ShouldBe(0, "closing under a call inside the SDK is the crash");
        camera.Connected.ShouldBeFalse("a disconnect that could not close leaves the driver failed, never connected");

        // Once the call has left, a disconnect closes it, and nothing ever reached a closed camera.
        state.OnGetControl = null;
        release.Set();
        (await read).ShouldBe(20.0);
        camera.SdkCallsInFlight.ShouldBe(0);
        await camera.DisconnectAsync(ct);
        state.Closes.ShouldBe(1);
        state.CallsWhileClosed.ShouldBe(0);
    }

    [Fact(Timeout = 60_000)]
    public async Task ACallAfterTheCloseIsRefusedWithoutReachingTheSdk()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output);
        await camera.DisconnectAsync(ct);
        state.Closes.ShouldBe(1);

        (await camera.GetCCDTemperatureAsync(ct)).ShouldBe(double.NaN, "a closed camera's temperature is unknown");
        (await camera.GetCoolerOnAsync(ct)).ShouldBeFalse();
        await Should.ThrowAsync<System.InvalidOperationException>(async () => await camera.GetCoolerPowerAsync(ct));
        state.CallsWhileClosed.ShouldBe(0);
        camera.SdkCallsInFlight.ShouldBe(0);
    }

    /// <summary>
    /// A connect that found no camera leaves <c>_deviceInfo</c> the default, which on ZWO addresses camera id 0, possibly a
    /// body another driver holds (#1760). Nothing may call through it: the gate opens only for a connect that found its
    /// camera. Here the default fake has no state at all, so a call that got through would throw rather than answer.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ACameraNeverFoundIsNeverCalledThrough()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProviderWrapper();
        var external = new FakeExternal(output, time);
        var device = new FakeDevice(DeviceType.Camera, 1);
        // int.MaxValue: never back on the bus (FakeCmosState.Enumerate brings it back after that many listings otherwise).
        var state = new FakeCmosState(device.DeviceId) { Present = false, EnumerationsLeft = int.MaxValue };
        var camera = new TestDalCameraDriver(device, external.BuildServiceProvider(), state);

        await Should.ThrowAsync<InvalidOperationException>(camera.ConnectAsync(ct).AsTask());

        camera.Connected.ShouldBeFalse();
        (await camera.GetCCDTemperatureAsync(ct)).ShouldBe(double.NaN, "a camera never found has no temperature");
        state.Opens.ShouldBe(0);
        camera.SdkCallsInFlight.ShouldBe(0);
    }

    /// <summary>
    /// A camera that opened and then refused its init is closed once, by the connect that opened it (a second close, as the
    /// ZWO driver's own did, ended a listing's hold under it), and nothing reaches it afterwards (#1760).
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ACameraWhoseInitFailedIsClosedOnceAndNeverCalledAfter()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProviderWrapper();
        var external = new FakeExternal(output, time);
        var device = new FakeDevice(DeviceType.Camera, 1);
        var state = new FakeCmosState(device.DeviceId) { RefuseSdkInit = true };
        var camera = new TestDalCameraDriver(device, external.BuildServiceProvider(), state);

        await Should.ThrowAsync<InvalidOperationException>(camera.ConnectAsync(ct).AsTask());

        state.Opens.ShouldBe(1);
        state.Closes.ShouldBe(1, "closed by the connect that opened it, and only by it");
        // Only the temperature read discriminates on the gate: the cooler flag is set in InitCamera, which never ran here.
        (await camera.GetCCDTemperatureAsync(ct)).ShouldBe(double.NaN);
        state.CallsWhileClosed.ShouldBe(0);
    }

    [Fact(Timeout = 60_000)]
    public async Task AReconnectOpensTheGateAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, _, _) = await ScriptedDalCamera.ConnectAsync(output);
        await camera.DisconnectAsync(ct);
        await camera.ConnectAsync(ct);

        (await camera.GetCCDTemperatureAsync(ct)).ShouldBe(20.0);
    }

    /// <summary>A running stream is counted in the gate, so a close or reset waits for it (#2574).</summary>
    [Fact(Timeout = 30_000)]
    public async Task AVideoStreamIsCountedInTheGateWhileItRuns()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, _, _) = await ScriptedDalCamera.ConnectAsync(output, canStream: true);

        await using (var frames = camera.CaptureVideoAsync(new VideoCaptureOptions(TimeSpan.FromMilliseconds(1)), ct).GetAsyncEnumerator(ct))
        {
            (await frames.MoveNextAsync()).ShouldBeTrue("the stream serves a first frame");
            camera.SdkCallsInFlight.ShouldBeGreaterThanOrEqualTo(1, "the segment holds its count for its whole life");
            frames.Current.Release();
        }

        camera.SdkCallsInFlight.ShouldBe(0, "the reader let the stream go, and the segment left the SDK");
    }

    /// <summary>
    /// Two lost exposures make a reset due, and a live view then runs. The start is refused as a running stream refuses it,
    /// and refused BEFORE the reset, which would have closed the handle under the stream's frame read (#2574).
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AStartRefusedForARunningStreamNeverResetsTheCameraUnderIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, time) = await ScriptedDalCamera.ConnectAsync(output, canReset: true, canStream: true);
        var exposure = TimeSpan.FromSeconds(10);
        state.LoseNext = 2;
        for (var lost = 0; lost < 2; lost++)
        {
            await camera.StartExposureAsync(exposure, cancellationToken: ct);
            time.Advance(exposure + TestDalCameraDriver.Grace(exposure) + TimeSpan.FromSeconds(1));
            (await camera.GetCameraStateAsync(ct)).ShouldBe(CameraState.Idle);
        }

        await using var frames = camera.CaptureVideoAsync(new VideoCaptureOptions(TimeSpan.FromMilliseconds(1)), ct).GetAsyncEnumerator(ct);
        (await frames.MoveNextAsync()).ShouldBeTrue("the stream serves a frame");
        frames.Current.Release();

        await Should.ThrowAsync<InvalidOperationException>(async () => await camera.StartExposureAsync(exposure, cancellationToken: ct));

        state.ResetCount.ShouldBe(0, "a start that is refused never resets the camera under a live view");
        (await frames.MoveNextAsync()).ShouldBeTrue("the stream still serves frames afterwards");
        frames.Current.Release();
    }

    /// <summary>
    /// A reset from another flow than the stream's own (what the ToupTek probe does) runs against a stream that is serving frames:
    /// it waits for the segment, which stops the body's stream first, so the reset runs under no call and nothing reaches the
    /// handle afterwards (#2574). The clock is pumped, since the drain's 30 s bound runs out in microseconds on the auto-advancing
    /// one, before the segment's thread has left, and the test would only see a refused reset.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AResetFromOutsideWaitsForARunningStreamAndRunsAfterItStopped()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, time) = await ScriptedDalCamera.ConnectAsync(output, canReset: true, canStream: true);
        time.ExternalTimePump = true;

        await using var frames = camera.CaptureVideoAsync(new VideoCaptureOptions(TimeSpan.FromMilliseconds(1)), ct).GetAsyncEnumerator(ct);
        (await frames.MoveNextAsync()).ShouldBeTrue("the stream serves a frame before the reset starts");
        frames.Current.Release();
        state.Streaming.ShouldBeTrue();
        state.VideoStops.ShouldBe(0);

        var reset = camera.ResetAndReopenAsync(ct).AsTask();
        await time.PumpUntilCompletedAsync(reset, TimeSpan.FromSeconds(10), progress: () => state.Progress, cancellationToken: ct);

        (await reset).ShouldBeTrue("the drain did not give up: the reset ran");
        state.ResetCount.ShouldBe(1);
        state.VideoStops.ShouldBe(1, "the body's stream was stopped, by the segment, before the reset");
        state.Streaming.ShouldBeFalse();
        state.ResetWhileStreaming.ShouldBeFalse("the reset ran after the body's stream stopped");
        state.ClosedOrResetUnderACall.ShouldBe(0, "no call was inside the fake as it reset");
        state.CallsOnAStaleHandle.ShouldBe(0, "no call reached the handle the reset ended");
        state.CallsWhileClosed.ShouldBe(0);
        state.ClosedWhileStreaming.ShouldBeFalse();
        state.CallsInside.ShouldBe(0);

        (await ReaderEndsAsync(frames)).Message.ShouldContain("closed or reset by something other than its video stream");

        // The reset camera takes a single exposure again.
        var exposure = TimeSpan.FromSeconds(10);
        await camera.StartExposureAsync(exposure, cancellationToken: ct);
        time.Advance(exposure);
        (await camera.GetImageReadyAsync(ct)).ShouldBeTrue("the exposure after the reset is a normal one");
        state.CallsOnAStaleHandle.ShouldBe(0);
    }

    /// <summary>
    /// The same for a close: another flow shuts the gate on a running stream and closes the handle once the segment has left. It
    /// closed (a drain that gave up would leave <c>Closes</c> at 0), after the body's stream stopped and under no call, and the
    /// reader's stream ended with its reason (#2574). The test ends there: the seam is not a close path, so no disconnect follows.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ACloseFromOutsideWaitsForARunningStreamAndRunsAfterItStopped()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, time) = await ScriptedDalCamera.ConnectAsync(output, canStream: true);
        time.ExternalTimePump = true;

        await using var frames = camera.CaptureVideoAsync(new VideoCaptureOptions(TimeSpan.FromMilliseconds(1)), ct).GetAsyncEnumerator(ct);
        (await frames.MoveNextAsync()).ShouldBeTrue("the stream serves a frame before the close starts");
        frames.Current.Release();
        state.Streaming.ShouldBeTrue();

        var close = camera.CloseFromAnotherFlowAsync().AsTask();
        await time.PumpUntilCompletedAsync(close, TimeSpan.FromSeconds(10), progress: () => state.Progress, cancellationToken: ct);

        (await close).ShouldBeTrue("the drain did not give up: the camera closed");
        state.Closes.ShouldBe(1);
        state.VideoStops.ShouldBe(1, "the body's stream was stopped, by the segment, before the close");
        state.Streaming.ShouldBeFalse();
        state.ClosedWhileStreaming.ShouldBeFalse("the close ran after the body's stream stopped");
        state.ClosedOrResetUnderACall.ShouldBe(0, "no call was inside the fake as it closed");
        state.CallsOnAStaleHandle.ShouldBe(0, "no call reached the closed handle");
        state.CallsWhileClosed.ShouldBe(0);
        state.CallsInside.ShouldBe(0);

        (await ReaderEndsAsync(frames)).Message.ShouldContain("closed or reset by something other than its video stream");
    }

    /// <summary>
    /// The window's constraints are polled from outside the stream (a live reframe, the hub's readings), so their SDK call
    /// goes through the gate like any other (#2574): with the gate shut by a close from another flow, the getter answers
    /// the sensor's own bounds and the call never reaches the closed handle.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task TheWindowConstraintsAreNeverAskedOfAClosedHandle()
    {
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output, canStream: true);
        camera.RoiConstraints.WidthStep.ShouldBe(8, "with the gate open the steps are the SDK's own");

        (await camera.CloseFromAnotherFlowAsync()).ShouldBeTrue();
        state.Closes.ShouldBe(1);
        camera.Connected.ShouldBeTrue("the driver still reads as connected, so only the gate stands between the getter and the closed handle");

        camera.RoiConstraints.ShouldBe(RoiConstraints.ForSensor(camera.CameraXSize, camera.CameraYSize));
        state.CallsOnAStaleHandle.ShouldBe(0, "no call reached the closed handle");
        state.CallsWhileClosed.ShouldBe(0);
        state.CallsInside.ShouldBe(0);
    }

    /// <summary>
    /// A close from another flow that shuts the gate while the segment is still setting its controls: the window getter then
    /// answers the sensor's fallback bounds, and the segment must end there, never setting a window from them or starting
    /// the body's stream (#2574, review note R4.1).
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ACloseDuringSetupEndsTheSegmentBeforeAnyWindowIsSet()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, time) = await ScriptedDalCamera.ConnectAsync(output, canStream: true);
        time.ExternalTimePump = true;

        Task<bool>? close = null;
        var closeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        state.OnSetControl = control =>
        {
            if (control is CMOSControlType.Exposure && close is null)
            {
                // On the segment's thread, inside its count: the closer shuts the gate and then waits for this segment.
                close = camera.CloseFromAnotherFlowAsync().AsTask();
                closeStarted.TrySetResult();
            }
        };

        await using var frames = camera.CaptureVideoAsync(new VideoCaptureOptions(TimeSpan.FromMilliseconds(1)), ct).GetAsyncEnumerator(ct);
        var first = frames.MoveNextAsync().AsTask();
        // The closer is created late (the stream's thread start and pool hops), and nothing is parked on the clock until then:
        // wait for it on the token, then pump only it, which does sleep on the fake clock. The reader needs no clock; it ends
        // once the segment does, with the closed-from-outside reason or none, which this test does not judge (#2620).
        await closeStarted.Task.WaitAsync(ct);
        await time.PumpUntilCompletedAsync(close.ShouldNotBeNull(), TimeSpan.FromSeconds(10), cancellationToken: ct);
        try
        {
            await first.WaitAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The stream was closed from outside: the reason is what the first read faults with.
        }

        (await close).ShouldBeTrue("the segment left, so the drain did not give up");
        state.Closes.ShouldBe(1);
        state.VideoStarts.ShouldBe(0, "no window was set from the fallback bounds and no body stream started");
        state.ClosedOrResetUnderACall.ShouldBe(0);
        state.CallsOnAStaleHandle.ShouldBe(0);
        state.CallsInside.ShouldBe(0);
    }

    /// <summary>
    /// A disconnect that starts while the segment is still setting its controls marks the driver not connected before it
    /// closes anything, so the gate is still open when the segment checks: the <c>!Connected</c> half of the setup check
    /// must end the segment before any window is set or the body's stream starts (#2574, review note R5.1).
    /// </summary>
    /// <remarks>
    /// Nothing here waits on the fake clock: the disconnect waits for the stream's task, never for the SDK gate to drain,
    /// so nothing pumps it, and both tasks are awaited on the test's token (#2620). It was pumped with no progress probe,
    /// and a pump with nothing parked on the clock steps its coarsest 5 s after each 50 ms of wall-clock time, so its 10 s
    /// cap failed the test whenever the stream's thread start and pool hops took longer than about 100 ms on a busy runner.
    /// The clock is left auto-advancing: a drain that ever had to wait here would run out its bound at once and fail the
    /// disconnect, rather than park until the fact's timeout.
    /// </remarks>
    [Fact(Timeout = 60_000)]
    public async Task ADisconnectDuringSetupEndsTheSegmentBeforeAnyWindowIsSet()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output, canStream: true);

        Task? disconnect = null;
        state.OnSetControl = control =>
        {
            if (control is CMOSControlType.Exposure && disconnect is null)
            {
                // On the segment's thread, inside its count: the disconnect marks the driver first, then waits for the stream.
                disconnect = camera.DisconnectAsync(ct).AsTask();
            }
        };

        await using var frames = camera.CaptureVideoAsync(new VideoCaptureOptions(TimeSpan.FromMilliseconds(1)), ct).GetAsyncEnumerator(ct);
        (await frames.MoveNextAsync().AsTask().WaitAsync(ct)).ShouldBeFalse("the disconnect stopped the stream, which ended with no frame and no failure");
        await disconnect.ShouldNotBeNull("the hook ran during the segment's setup").WaitAsync(ct);

        camera.Connected.ShouldBeFalse();
        state.Closes.ShouldBe(1);
        state.VideoStarts.ShouldBe(0, "no window was set and no body stream started once the driver stopped reading as connected");
        state.ClosedOrResetUnderACall.ShouldBe(0);
        state.CallsOnAStaleHandle.ShouldBe(0);
        state.CallsInside.ShouldBe(0);
    }

    /// <summary>
    /// A stream is published before it runs, so a disconnect that comes while it is still unstarted finds it (#2620): the
    /// disconnect stops the stream and waits for it, the stream ends with no frame and no failure, and the camera closes
    /// under no call. Started first and published after, that disconnect found no stream,
    /// shut the SDK gate under the segment instead, and the stream failed as one closed by something other than itself.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ADisconnectBeforeTheStreamStartsFindsTheStreamAndWaitsForIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, state, _) = await ScriptedDalCamera.ConnectAsync(output, canStream: true);

        // The reader is held after the stream is published and before it is started: a disconnect from here must find the
        // unstarted stream and wait for it. Run before the publish, it would find none and shut the SDK gate instead.
        Task? disconnect = null;
        var waitedForTheStream = false;
        camera.BeforeVideoStreamStarts = () =>
        {
            disconnect = camera.DisconnectAsync(ct).AsTask();
            waitedForTheStream = !disconnect.IsCompleted;
            return Task.CompletedTask;
        };

        await using var frames = camera.CaptureVideoAsync(new VideoCaptureOptions(TimeSpan.FromMilliseconds(1)), ct).GetAsyncEnumerator(ct);
        (await frames.MoveNextAsync().AsTask().WaitAsync(ct)).ShouldBeFalse("the disconnect found the stream and stopped it: no frame and no failure");
        await disconnect.ShouldNotBeNull("the seam ran before the stream started").WaitAsync(ct);
        waitedForTheStream.ShouldBeTrue("the disconnect waited for the unstarted stream rather than finishing without it");

        camera.Connected.ShouldBeFalse();
        state.Closes.ShouldBe(1, "the disconnect closed the camera once the stream had left the SDK");
        state.VideoStarts.ShouldBe(0);
        state.ClosedOrResetUnderACall.ShouldBe(0);
        state.CallsOnAStaleHandle.ShouldBe(0);
        state.CallsInside.ShouldBe(0);
    }

    /// <summary>
    /// A seam that throws fails the reader with its own exception: the stream is started anyway and stopped, so the reader's
    /// cleanup does not wait on a task that never ran.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ASeamThatThrowsFailsTheReaderInsteadOfHangingIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var (camera, _, _) = await ScriptedDalCamera.ConnectAsync(output, canStream: true);
        camera.BeforeVideoStreamStarts = () => throw new InvalidOperationException("seam failed");

        await using var frames = camera.CaptureVideoAsync(new VideoCaptureOptions(TimeSpan.FromMilliseconds(1)), ct).GetAsyncEnumerator(ct);
        var ex = await Should.ThrowAsync<InvalidOperationException>(async () => await frames.MoveNextAsync().AsTask().WaitAsync(ct));
        ex.Message.ShouldBe("seam failed");
    }

    /// <summary>Reads a stream to its end, taking the frames still buffered, and returns what ended it: a stream that ends with no reason fails the test.</summary>
    private static async Task<Exception> ReaderEndsAsync(IAsyncEnumerator<Image> frames)
    {
        try
        {
            while (await frames.MoveNextAsync())
            {
                frames.Current.Release();
            }
        }
        catch (Exception ex)
        {
            return ex;
        }

        throw new Xunit.Sdk.XunitException("the stream ended with no reason after a close or reset from outside");
    }
}

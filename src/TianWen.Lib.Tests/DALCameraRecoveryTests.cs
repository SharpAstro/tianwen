using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shouldly;
using TianWen.DAL;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.DAL;
using TianWen.Lib.Devices.Fake;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A DAL camera that loses exposures: the frame is given up at its deadline so the night goes on,
/// and a camera that keeps losing them is reset, found again and put back as it was.
/// </summary>
/// <remarks>
/// Pinned against a scripted fake rather than hardware because the failure is intermittent on the
/// hardware (one lost trigger in 600 on a G3M678M), and what matters is the driver's answer to it:
/// before the deadline existed a lost frame left the camera reporting Exposing for ever, and the
/// imaging loop, which only starts frames on an idle camera, stopped starting them without a word.
/// </remarks>
[Collection("Devices")]
public class DALCameraRecoveryTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Exposure = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AnExposureThatNeverFinishesIsGivenUpAtItsDeadline()
    {
        var (camera, state, time) = await NewConnectedCameraAsync();
        state.LoseNext = 1;

        await camera.StartExposureAsync(Exposure, cancellationToken: TestContext.Current.CancellationToken);
        var deadline = Exposure + TestDalCameraDriver.Grace(Exposure);

        time.Advance(deadline - TimeSpan.FromSeconds(1));
        (await camera.GetCameraStateAsync(TestContext.Current.CancellationToken)).ShouldBe(CameraState.Exposing, "still inside its grace");

        time.Advance(TimeSpan.FromSeconds(2));
        (await camera.GetCameraStateAsync(TestContext.Current.CancellationToken)).ShouldBe(CameraState.Idle, "given up, so the loop can start the next frame");
        (await camera.GetImageReadyAsync(TestContext.Current.CancellationToken)).ShouldBeFalse("a lost frame is not a frame to download");
        state.StopCount.ShouldBe(1);
        camera.ConsecutiveLostExposures.ShouldBe(1);

        // The next exposure is simply tried, and one that arrives clears the count.
        await camera.StartExposureAsync(Exposure, cancellationToken: TestContext.Current.CancellationToken);
        time.Advance(Exposure);
        (await camera.GetCameraStateAsync(TestContext.Current.CancellationToken)).ShouldBe(CameraState.Idle);
        (await camera.GetImageReadyAsync(TestContext.Current.CancellationToken)).ShouldBeTrue();
        camera.ConsecutiveLostExposures.ShouldBe(0);
        state.ResetCount.ShouldBe(0, "one lost frame is not a wedged camera");
    }

    /// <summary>
    /// A consumer that stops between a frame's arrival and its next poll aborts an exposure that has already ended. The
    /// driver still remembered Exposing and sent the camera a cancel with nothing under way; on a ToupTek G3M678M six of
    /// those left the camera deaf to its trigger (<c>ToupTekHandBackProbe</c>, 2026-11-30). The driver asks first.
    /// </summary>
    [Fact]
    public async Task AnAbortOfAnExposureThatHasEndedSendsTheCameraNoStopAndLeavesItsPicture()
    {
        var (camera, state, _) = await NewConnectedCameraAsync();
        var ct = TestContext.Current.CancellationToken;

        // The scripted camera's frame is there at once, and nobody has asked since the start.
        await camera.StartExposureAsync(Exposure, cancellationToken: ct);
        await camera.AbortExposureAsync(ct);

        state.StopCount.ShouldBe(0, "a stop was sent to a camera whose exposure had already ended");
        (await camera.GetCameraStateAsync(ct)).ShouldBe(CameraState.Idle);
        (await camera.GetImageReadyAsync(ct)).ShouldBeTrue("the finished exposure's picture stays to be read");
    }

    [Fact]
    public async Task AnAbortOfAnExposureStillUnderWayStopsIt()
    {
        var (camera, state, _) = await NewConnectedCameraAsync();
        var ct = TestContext.Current.CancellationToken;
        state.LoseNext = 1;

        await camera.StartExposureAsync(Exposure, cancellationToken: ct);
        await camera.AbortExposureAsync(ct);

        state.StopCount.ShouldBe(1);
        (await camera.GetCameraStateAsync(ct)).ShouldBe(CameraState.Idle);
    }

    [Fact]
    public async Task ALostFrameIsCountedOnceHoweverOftenItIsPolled()
    {
        var (camera, state, time) = await NewConnectedCameraAsync();
        state.LoseNext = 1;

        await camera.StartExposureAsync(Exposure, cancellationToken: TestContext.Current.CancellationToken);
        time.Advance(Exposure + TestDalCameraDriver.Grace(Exposure) + TimeSpan.FromSeconds(1));
        for (var poll = 0; poll < 5; poll++)
        {
            _ = await camera.GetCameraStateAsync(TestContext.Current.CancellationToken);
        }

        camera.ConsecutiveLostExposures.ShouldBe(1);
        state.StopCount.ShouldBe(1);
    }

    [Fact]
    public async Task TwoLostExposuresInARowResetTheCameraAndPutItBackAsItWas()
    {
        var (camera, state, time) = await NewConnectedCameraAsync(canReset: true);
        await camera.SetGainAsync(42, TestContext.Current.CancellationToken);
        await camera.SetOffsetAsync(7, TestContext.Current.CancellationToken);
        await camera.SetSetCCDTemperatureAsync(-10, TestContext.Current.CancellationToken);
        await camera.SetCoolerOnAsync(true, TestContext.Current.CancellationToken);
        camera.BinX = 2;
        var binnedWidth = camera.NumX;

        state.LoseNext = 2;
        await LoseOneExposureAsync(camera, time);
        await LoseOneExposureAsync(camera, time);
        state.ResetCount.ShouldBe(0, "the reset waits for the next exposure, never runs inside a state poll");

        await camera.StartExposureAsync(Exposure, cancellationToken: TestContext.Current.CancellationToken);

        state.ResetCount.ShouldBe(1);
        state.Controls[CMOSControlType.Gain].ShouldBe(42);
        state.Controls[CMOSControlType.BlackLevel].ShouldBe(7);
        state.Controls[CMOSControlType.CoolerOn].ShouldBe(1, "a reset switched the cooler off; it is switched back on");
        state.Controls.ShouldContainKey(CMOSControlType.TargetTemperature);
        camera.BinX.ShouldBe(2, "binning lives in the driver's settings and survives the reset");
        camera.NumX.ShouldBe(binnedWidth);
        state.Width.ShouldBe(binnedWidth, "the exposure after the reset was started with the settings from before it");
        camera.ConsecutiveLostExposures.ShouldBe(0);

        time.Advance(Exposure);
        (await camera.GetImageReadyAsync(TestContext.Current.CancellationToken)).ShouldBeTrue("the exposure after the reset is a normal one");
    }

    [Fact]
    public async Task ACameraThatCannotBeResetKeepsTakingFramesWithoutOne()
    {
        var (camera, state, time) = await NewConnectedCameraAsync(canReset: false);
        state.LoseNext = 3;

        await LoseOneExposureAsync(camera, time);
        await LoseOneExposureAsync(camera, time);
        await LoseOneExposureAsync(camera, time);

        state.ResetCount.ShouldBe(0);
        state.StartCount.ShouldBe(3, "every exposure was still tried");
        camera.ConsecutiveLostExposures.ShouldBe(3);
    }

    [Fact]
    public async Task AFrameThatArrivesBetweenTwoLossesMeansNoReset()
    {
        var (camera, state, time) = await NewConnectedCameraAsync(canReset: true);

        state.LoseNext = 1;
        await LoseOneExposureAsync(camera, time);

        await camera.StartExposureAsync(Exposure, cancellationToken: TestContext.Current.CancellationToken);
        time.Advance(Exposure);
        (await camera.GetImageReadyAsync(TestContext.Current.CancellationToken)).ShouldBeTrue();

        state.LoseNext = 1;
        await LoseOneExposureAsync(camera, time);
        await camera.StartExposureAsync(Exposure, cancellationToken: TestContext.Current.CancellationToken);

        state.ResetCount.ShouldBe(0, "the losses were not in a row");
    }

    [Fact]
    public async Task AnExposureTheCameraReportsFailedCountsAsLost()
    {
        var (camera, state, time) = await NewConnectedCameraAsync(canReset: true);
        state.FailNext = 2;

        for (var i = 0; i < 2; i++)
        {
            await camera.StartExposureAsync(Exposure, cancellationToken: TestContext.Current.CancellationToken);
            time.Advance(TimeSpan.FromSeconds(1));
            (await camera.GetCameraStateAsync(TestContext.Current.CancellationToken)).ShouldBe(CameraState.Idle, "a failure is final at once, with no deadline to wait for");
        }

        camera.ConsecutiveLostExposures.ShouldBe(2);
        await camera.StartExposureAsync(Exposure, cancellationToken: TestContext.Current.CancellationToken);
        state.ResetCount.ShouldBe(1);
    }

    [Fact]
    public async Task ACameraThatDoesNotComeBackAfterItsResetIsGoneUntilAConnectFindsIt()
    {
        var (camera, state, time) = await NewConnectedCameraAsync(canReset: true);
        state.EnumerationsUntilBackAfterReset = int.MaxValue;
        state.LoseNext = 2;
        await LoseOneExposureAsync(camera, time);
        await LoseOneExposureAsync(camera, time);

        await Should.ThrowAsync<InvalidOperationException>(
            camera.StartExposureAsync(Exposure, cancellationToken: TestContext.Current.CancellationToken).AsTask());

        state.ResetCount.ShouldBe(1);
        (camera.Connected, camera.ConnectionLost).ShouldBe((true, true));
        await Should.ThrowAsync<IOException>(camera.GetCameraStateAsync(TestContext.Current.CancellationToken).AsTask());

        state.EnumerationsLeft = 1;
        await camera.ConnectAsync(TestContext.Current.CancellationToken);
        (await camera.GetCameraStateAsync(TestContext.Current.CancellationToken)).ShouldBe(CameraState.Idle);
    }

    [Fact]
    public async Task ACameraThatTakesAFewPollsToReappearIsWaitedFor()
    {
        var (camera, state, time) = await NewConnectedCameraAsync(canReset: true);
        state.EnumerationsUntilBackAfterReset = 4;
        state.LoseNext = 2;
        await LoseOneExposureAsync(camera, time);
        await LoseOneExposureAsync(camera, time);

        await camera.StartExposureAsync(Exposure, cancellationToken: TestContext.Current.CancellationToken);

        state.ResetCount.ShouldBe(1);
        state.StartCount.ShouldBe(3);
    }

    [Fact]
    public async Task ACameraFoundAgainAfterItsResetRunsItsVendorsSdkStepBeforeItIsUsed()
    {
        // #1759: the reset's reopen took a fresh handle and set the camera up on it without the vendor's own step, so a
        // QHY or ZWO body was asked and exposed on a handle never initialised.
        var (camera, state, time) = await NewConnectedCameraAsync(canReset: true);
        camera.SdkInits.ShouldBe(1, "the connect ran it once");
        state.CallsBeforeSdkStep.ShouldBe(0, "the connect set the camera up only after the step");
        state.LoseNext = 2;
        await LoseOneExposureAsync(camera, time);
        await LoseOneExposureAsync(camera, time);

        await camera.StartExposureAsync(Exposure, cancellationToken: TestContext.Current.CancellationToken);

        state.ResetCount.ShouldBe(1);
        camera.SdkInits.ShouldBe(2, "the handle found after the reset was initialised by the vendor's step");
        state.CallsBeforeSdkStep.ShouldBe(0, "nothing was read or set on the new handle until the step had run");
        state.StartCount.ShouldBe(3);
    }

    [Fact]
    public async Task ACameraWhoseSdkRefusesItsInitAfterItsResetIsGoneAndItsHandleStaysToBeClosed()
    {
        var (camera, state, time) = await NewConnectedCameraAsync(canReset: true);
        state.LoseNext = 2;
        await LoseOneExposureAsync(camera, time);
        await LoseOneExposureAsync(camera, time);
        state.RefuseSdkInit = true;

        var refused = await Should.ThrowAsync<InvalidOperationException>(
            camera.StartExposureAsync(Exposure, cancellationToken: TestContext.Current.CancellationToken).AsTask());

        refused.Message.ShouldContain("refused to initialise");
        state.ResetCount.ShouldBe(1);
        state.StartCount.ShouldBe(2, "no exposure is started on a handle its SDK refused");
        state.CallsBeforeSdkStep.ShouldBe(0, "nothing is read or set on a handle its SDK refused");
        (camera.Connected, camera.ConnectionLost).ShouldBe((true, true));

        // The refused handle stays open for the disconnect to close, as a camera that does not come back leaves none.
        state.Opens.ShouldBe(2);
        state.OpenHandles.ShouldBe(1, "the replug dropped the first handle; the refused one is still open");
        await camera.DisconnectAsync(TestContext.Current.CancellationToken);
        state.OpenHandles.ShouldBe(0, "the disconnect closes the handle the refusal left open");
    }

    [Fact]
    public async Task ACameraThatAnswersNoPixelFormatFailsItsConnectAndClosesWhatItOpened()
    {
        // A miniCAM8 that lost its 12 V answered no pixel format through the handle it was opened with (2026-10-29). The
        // initialisation that read it ran from the connected event, so its throw left the handle open and the driver
        // connected, and every reconnect failed the same way until the node was restarted.
        var time = new FakeTimeProviderWrapper();
        var external = new FakeExternal(output, time);
        var device = new FakeDevice(DeviceType.Camera, 1);
        var state = new FakeCmosState(device.DeviceId) { Formats = [] };
        var camera = new TestDalCameraDriver(device, external.BuildServiceProvider(), state);

        var refused = await Should.ThrowAsync<InvalidOperationException>(
            camera.ConnectAsync(TestContext.Current.CancellationToken).AsTask());

        refused.Message.ShouldContain("no integral pixel format");
        camera.Connected.ShouldBeFalse();
        state.Closes.ShouldBe(state.Opens, "the handle the failed connect opened is closed again");

        state.Formats = [PixelDataFormat.RAW16];
        await camera.ConnectAsync(TestContext.Current.CancellationToken);

        camera.Connected.ShouldBeTrue("the next connect runs the whole connect again on a fresh handle");
        state.Opens.ShouldBe(2);
    }

    [Fact]
    public async Task AVendorsSdkStepRunsFirstAndTheCameraIsSetUpAfterIt()
    {
        // Every vendor camera driver overrides the SDK step; when the set-up lived in the method they overrode, a real
        // camera connected without it (gain and sensor size unread) while this fake, which overrode nothing, passed.
        var (camera, _, _) = await NewConnectedCameraAsync();

        camera.GainMaxAtSdkInit.ShouldBe(short.MinValue, "the SDK step runs before the camera is read (short.MinValue: not read)");
        camera.GainMax.ShouldBe((short)100, "and the camera is read after it");
    }

    [Fact]
    public async Task ACameraWhoseSdkRefusesItsInitIsNotConnectedAndIsClosed()
    {
        var time = new FakeTimeProviderWrapper();
        var external = new FakeExternal(output, time);
        var device = new FakeDevice(DeviceType.Camera, 1);
        var state = new FakeCmosState(device.DeviceId) { RefuseSdkInit = true };
        var camera = new TestDalCameraDriver(device, external.BuildServiceProvider(), state);

        await Should.ThrowAsync<InvalidOperationException>(camera.ConnectAsync(TestContext.Current.CancellationToken).AsTask());

        camera.Connected.ShouldBeFalse();
        state.Closes.ShouldBe(state.Opens);
    }

    private static async Task LoseOneExposureAsync(TestDalCameraDriver camera, FakeTimeProviderWrapper time)
    {
        await camera.StartExposureAsync(Exposure, cancellationToken: TestContext.Current.CancellationToken);
        time.Advance(Exposure + TestDalCameraDriver.Grace(Exposure) + TimeSpan.FromSeconds(1));
        (await camera.GetCameraStateAsync(TestContext.Current.CancellationToken)).ShouldBe(CameraState.Idle);
    }

    private Task<(TestDalCameraDriver Camera, FakeCmosState State, FakeTimeProviderWrapper Time)> NewConnectedCameraAsync(bool canReset = false)
        => ScriptedDalCamera.ConnectAsync(output, canReset);
}

/// <summary>Connects a <see cref="TestDalCameraDriver"/> over a scripted SDK, for every DAL test class.</summary>
internal static class ScriptedDalCamera
{
    internal static async Task<(TestDalCameraDriver Camera, FakeCmosState State, FakeTimeProviderWrapper Time)> ConnectAsync(
        ITestOutputHelper output, bool canReset = false, IReadOnlyList<PixelDataFormat>? formats = null, bool canStream = false,
        BayerPattern bayerPattern = BayerPattern.Monochrome, bool hasHighSpeed = false, int bandwidthMax = 0, ILoggerProvider? logTo = null,
        IReadOnlyList<string>? readoutModes = null, string? uriReadoutMode = null, Action<FakeCmosState>? beforeConnect = null)
    {
        var time = new FakeTimeProviderWrapper();
        var external = new FakeExternal(output, time);
        var device = new FakeDevice(DeviceType.Camera, 1,
            uriReadoutMode is null ? null : new System.Collections.Specialized.NameValueCollection { [DeviceQueryKey.ReadoutMode.Key] = uriReadoutMode });
        var state = new FakeCmosState(device.DeviceId)
        {
            CanReset = canReset,
            Formats = formats ?? [PixelDataFormat.RAW16],
            CanStream = canStream,
            BayerPattern = bayerPattern,
            HasHighSpeed = hasHighSpeed,
            BandwidthMax = bandwidthMax,
            ReadoutModes = readoutModes ?? [],
        };
        beforeConnect?.Invoke(state);
        // A log the test reads takes the driver's lines from Debug up; with none, its loggers write nowhere.
        var camera = new TestDalCameraDriver(device, logTo is null ? external.BuildServiceProvider() : external.BuildServiceProvider(logTo, LogLevel.Debug), state);
        await camera.ConnectAsync(TestContext.Current.CancellationToken);
        camera.Connected.ShouldBeTrue();
        return (camera, state, time);
    }
}

internal sealed class TestDalCameraDriver(FakeDevice device, IServiceProvider sp, FakeCmosState state)
    : DALCameraDriver<FakeDevice, FakeCmosCamera>(device, sp)
{
    private readonly TaskCompletionSource _disconnectBegun = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static TimeSpan Grace(TimeSpan duration) => LostExposureGrace(duration);

    /// <summary>
    /// Completes as a disconnect reaches the driver's own disconnect: the driver reads as disconnecting already
    /// (<c>Connected</c> is false), and has not yet stopped a stream going on nor waited for it. A test holds a stream's pass
    /// on it to put the pass inside that window, released by the disconnect itself rather than by a clock (#1624).
    /// </summary>
    public Task DisconnectBegun => _disconnectBegun.Task;

    protected override Task<bool> DoDisconnectDeviceAsync(int connectionId, CancellationToken cancellationToken)
    {
        _disconnectBegun.TrySetResult();
        return base.DoDisconnectDeviceAsync(connectionId, cancellationToken);
    }

    /// <summary>
    /// Closes the camera as a caller of the protected SDK gate would, from a flow of its own and not through the stream's stop
    /// (#2574): shuts the gate and waits for the calls inside, closes only if that drained, and ends the close shut, as a
    /// disconnect does. Returns whether it closed. A test seam, not a close path: the driver's own disconnect would close the
    /// handle a second time, so a test that uses this does not disconnect the camera afterwards.
    /// </summary>
    public async ValueTask<bool> CloseFromAnotherFlowAsync()
    {
        var drained = await CloseSdkGateAsync("a test's close");
        try
        {
            return drained && _deviceInfo.Close();
        }
        finally
        {
            EndSdkClose(reopen: false);
        }
    }

    /// <summary>The gain range the camera had read when the vendor's SDK step ran: unread, if that step came first.</summary>
    public short? GainMaxAtSdkInit { get; private set; }

    /// <summary>How often the vendor's SDK step ran: once per connect, and again for every handle found after a reset or a reopen.</summary>
    public int SdkInits { get; private set; }

    /// <summary>
    /// Called with <see cref="SdkInits"/> as the vendor's step begins, on the thread that runs it: after the driver published
    /// the device info it found, before it reads anything from it. A test holds a recovery here.
    /// </summary>
    public Action<int>? OnSdkInit { get; set; }

    /// <summary>The device info as a reader on any thread takes it: one read of the published open, copied.</summary>
    public FakeCmosCamera ReadDeviceInfo() => _deviceInfo;

    /// <summary>A vendor's own step, overridden as every vendor camera driver overrides it.</summary>
    protected override ValueTask<bool> InitSdkAsync(CancellationToken cancellationToken)
    {
        SdkInits++;
        OnSdkInit?.Invoke(SdkInits);
        if (!state.RefuseSdkInit)
        {
            state.SdkStepRan();
        }
        GainMaxAtSdkInit = GainMax;
        return ValueTask.FromResult(!state.RefuseSdkInit);
    }

    public override string? DriverInfo => "Scripted DAL camera";

    public override string? Description => "Scripted DAL camera for recovery tests";

    public override double ExposureResolution => 1E-06;

    protected override INativeDeviceIterator<FakeCmosCamera> NewIterator() => new FakeCmosIterator(state);

    protected override Exception NotConnectedException() => new InvalidOperationException("not connected");

    protected override Exception OperationalException(CMOSErrorCode errorCode, string message) => new InvalidOperationException($"{message} ({errorCode})");
}

/// <summary>The camera's mutable state, shared by every copy of the device-info struct.</summary>
internal sealed class FakeCmosState(string serial)
{
    public enum Frame { None, Arriving, Lost, Failed }

    public string Serial { get; } = serial;

    public bool CanReset { get; init; }

    /// <summary>Whether the body has an ST-4 port whose pulse the driver times (switched on, then off), as a ZWO's is.</summary>
    public bool HasST4Port { get; init; }

    private TaskCompletionSource<TimeSpan>? _pulse;
    private long _pulseOnAt;

    /// <summary>Arms the next pulse: the task completes with how long the line was on, read off the body's own clock.</summary>
    public Task<TimeSpan> NextPulse()
    {
        var pulse = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _pulse, pulse);
        return pulse.Task;
    }

    /// <summary>
    /// Called as the ST-4 line is switched, in the order the driver switches it: <c>true</c> for on, <c>false</c> for off, with the
    /// direction. It runs on the thread that switched the line, before the pulse's task completes. A test of the ORDER of a
    /// pulse's events (<c>DALCameraPulseTests</c>) logs from it.
    /// </summary>
    public Action<GuideDirection, bool>? OnPulseLine { get; set; }

    public CMOSErrorCode PulseOn(GuideDirection direction)
    {
        OnPulseLine?.Invoke(direction, true);
        Volatile.Write(ref _pulseOnAt, System.Diagnostics.Stopwatch.GetTimestamp());
        return CMOSErrorCode.Success;
    }

    public CMOSErrorCode PulseOff(GuideDirection direction)
    {
        var length = System.Diagnostics.Stopwatch.GetElapsedTime(Volatile.Read(ref _pulseOnAt));
        OnPulseLine?.Invoke(direction, false);
        Interlocked.Exchange(ref _pulse, null)?.TrySetResult(length);
        return CMOSErrorCode.Success;
    }

    public bool Present { get; set; } = true;

    /// <summary>The camera was unplugged: its SDK lists none, and answers every call on the one it had open with <see cref="AnswerWhenUnplugged"/>.</summary>
    public bool IsUnplugged { get; set; }

    /// <summary>That it was removed, unless a test has it refuse in another way. Of the exposure's status it always says that: some SDKs say it nowhere else.</summary>
    public CMOSErrorCode AnswerWhenUnplugged { get; set; } = CMOSErrorCode.CameraRemoved;

    public int EnumerationsUntilBackAfterReset { get; set; } = 1;

    public int EnumerationsLeft { get; set; }

    public int LoseNext { get; set; }

    public int FailNext { get; set; }

    public Frame Current { get; set; }

    public int StartCount { get; set; }

    public int StopCount { get; set; }

    public int ResetCount { get; set; }

    public int Width { get; set; } = 100;

    public int Height { get; set; } = 100;

    public int Bin { get; set; } = 1;

    public PixelDataFormat Format { get; set; } = PixelDataFormat.RAW16;

    /// <summary>The pixel formats the SDK offers; a second one makes the bit depth settable.</summary>
    public IReadOnlyList<PixelDataFormat> Formats { get; set; } = [PixelDataFormat.RAW16];

    /// <summary>
    /// The bytes the SDK hands over on a download, exactly as it lays them out (16-bit pixels
    /// little-endian). Null leaves the driver's buffer untouched, which is all the recovery tests need.
    /// </summary>
    public byte[]? Pixels { get; set; }

    public int StartX { get; set; }

    public int StartY { get; set; }

    // Concurrent: a stream's own thread writes controls while a test reads them.
    public ConcurrentDictionary<CMOSControlType, int> Controls { get; } = PowerOnDefaults();

    public static ConcurrentDictionary<CMOSControlType, int> PowerOnDefaults() => new()
    {
        [CMOSControlType.Exposure] = 1000,
        [CMOSControlType.Gain] = 0,
        [CMOSControlType.BlackLevel] = 0,
        [CMOSControlType.CoolerOn] = 0,
        [CMOSControlType.TargetTemperature] = 20,
        [CMOSControlType.TemperatureDeci] = 200,
    };

    /// <summary>Whether the body streams, as a ZWO does: width steps of 8, height of 2, and a window that pans mid-stream.</summary>
    public bool CanStream { get; init; }

    public BayerPattern BayerPattern { get; init; } = BayerPattern.Monochrome;

    /// <summary>The body's readout modes; its second, when it has one, reads out twice as wide and high at half the pitch.</summary>
    public IReadOnlyList<string> ReadoutModes { get; init; } = [];

    public int ReadoutMode { get; set; }

    public int ReadoutModeSets { get; set; }

    public int ModeScale => ReadoutModes.Count > 1 && ReadoutMode == 1 ? 2 : 1;

    /// <summary>Whether the body has a high-speed readout (ZWO's <c>ASI_HIGH_SPEED_MODE</c>), a control of range 0 to 1.</summary>
    public bool HasHighSpeed { get; init; }

    /// <summary>The top of the body's USB bandwidth control (ZWO's runs 40 to 100); 0 for a body without one.</summary>
    public int BandwidthMax { get; init; }

    private volatile bool _streaming;

    public bool Streaming { get => _streaming; set => _streaming = value; }

    private int _videoStarts;
    private int _videoStops;
    private int _framesServed;
    private int _frameCalls;

    public int VideoStarts => Volatile.Read(ref _videoStarts);

    public int VideoStops => Volatile.Read(ref _videoStops);

    /// <summary>Frames the body has handed over; each frame's pixels are this count, so a test can tell frames apart.</summary>
    public int FramesServed => Volatile.Read(ref _framesServed);

    /// <summary>
    /// Every counter the fake SDK moves, summed: the progress probe of a pump (FakeTimeProviderWrapper.PumpUntilCompletedAsync), so
    /// its cap measures a stall and not how often the thread pool let the work see an advance. Without one,
    /// DALCameraSdkGateTests.AResetFromOutsideWaitsForARunningStreamAndRunsAfterItStopped failed on ubuntu in tianwen#2604's run
    /// (2026-11-30): 10.3 s of fake time over 5 advances, the stream still serving frames.
    /// </summary>
    public long Progress => (long)Volatile.Read(ref _frameCalls) + VideoStarts + VideoStops + FramesServed + ResetCount + StartCount + StopCount + Closes;

    /// <summary>Every Nth frame call answers Timeout, as a body does when no frame arrived in the wait.</summary>
    public int TimeoutEvery { get; set; }

    /// <summary>The next frame call answers this instead of a frame (a body gone from the bus).</summary>
    public CMOSErrorCode? FailNextFrameWith { get; set; }

    /// <summary>A body closed while it was still streaming: what a disconnect must never do.</summary>
    public bool ClosedWhileStreaming { get; set; }

    /// <summary>Called inside every control write, on the calling thread, so a test can hold a stream's pass there.</summary>
    public Action<CMOSControlType>? OnSetControl { get; set; }

    /// <summary>What a set of the cooler's target answers; anything but success leaves the target as it was.</summary>
    public CMOSErrorCode TargetTemperatureAnswer { get; set; } = CMOSErrorCode.Success;

    /// <summary>The range the SDK names for the cooler's target; null where it names none.</summary>
    public (int Min, int Max)? TargetTemperatureRange { get; set; } = (-40, 30);

    /// <summary>Called inside a control read, on the reader's thread: a test holds a call inside the SDK with it.</summary>
    public Action<CMOSControlType>? OnGetControl { get; set; }

    private int _callsWhileClosed;

    /// <summary>
    /// Control reads that reached the SDK while the camera was closed: on hardware each is a call on a freed handle, the
    /// access violation the driver's SDK gate exists to prevent (#1758).
    /// </summary>
    public int CallsWhileClosed => Volatile.Read(ref _callsWhileClosed);

    public void NoteCall()
    {
        if (Opens <= Closes)
        {
            Interlocked.Increment(ref _callsWhileClosed);
        }
    }

    private int _generation;
    private int _inside;
    private int _closedUnderACall;
    private int _resetWhileStreaming;
    private int _callsOnAStaleHandle;

    /// <summary>
    /// Which handle is current: a close and a reset each end one and begin the next. The iterator stamps the generation on every
    /// camera it yields, so a camera copy that outlives its handle is told from one opened since.
    /// </summary>
    public int Generation => Volatile.Read(ref _generation);

    /// <summary>
    /// A <c>Close()</c> or <c>ResetDevice()</c> that ran while a call was inside the fake: on hardware the handle is freed under
    /// a call that is using it, the access violation of #1758 and #2574.
    /// </summary>
    public int ClosedOrResetUnderACall => Volatile.Read(ref _closedUnderACall);

    /// <summary>A <c>ResetDevice()</c> that ran while the body's video stream was still running: the stream was never stopped first.</summary>
    public bool ResetWhileStreaming => Volatile.Read(ref _resetWhileStreaming) > 0;

    /// <summary>
    /// Calls made on a handle that had been closed or reset since it was opened. <see cref="CallsWhileClosed"/> only sees a
    /// closed camera nothing has opened since; this also sees a copy of the camera that outlived its reset.
    /// </summary>
    public int CallsOnAStaleHandle => Volatile.Read(ref _callsOnAStaleHandle);

    /// <summary>Calls inside the fake right now.</summary>
    public int CallsInside => Volatile.Read(ref _inside);

    /// <summary>One call enters the fake; the scope ends it. A call on a stale handle is counted as it enters.</summary>
    public CallScope EnterCall(int generation)
    {
        if (generation != Generation)
        {
            Interlocked.Increment(ref _callsOnAStaleHandle);
        }
        Interlocked.Increment(ref _inside);
        return new CallScope(this);
    }

    /// <summary>A close or a reset begins: it must find no call inside.</summary>
    public void Closing(bool reset)
    {
        if (Volatile.Read(ref _inside) > 0)
        {
            Interlocked.Increment(ref _closedUnderACall);
        }
        if (reset && Streaming)
        {
            Interlocked.Increment(ref _resetWhileStreaming);
        }
    }

    private void EndCall() => Interlocked.Decrement(ref _inside);

    internal readonly struct CallScope(FakeCmosState state) : IDisposable
    {
        public void Dispose() => state.EndCall();
    }

    /// <summary>What a stall needs before the body sends frames again.</summary>
    public enum Cure { Restart, Reopen, Reset, Never }

    private volatile bool _stalled;
    private Cure _stallCure;

    /// <summary>Whether the body has stopped sending: every frame call answers <see cref="StallCode"/> until it is cured.</summary>
    public bool Stalled => _stalled;

    /// <summary>What a stalled body answers a frame call with: ToupTek.SDK's GeneralError, or Timeout for one that goes silent.</summary>
    public CMOSErrorCode StallCode { get; set; } = CMOSErrorCode.GeneralError;

    /// <summary>Stops the body sending until <paramref name="cure"/>: a restart of the stream, a close and open, a reset, or nothing.</summary>
    public void Stall(Cure cure)
    {
        _stallCure = cure;
        _stalled = true;
    }

    /// <summary>Cures the stall if <paramref name="what"/> is enough: what a restart cures, a reopen or a reset does too.</summary>
    public void Undo(Cure what)
    {
        if (_stalled && _stallCure != Cure.Never && what >= _stallCure)
        {
            _stalled = false;
        }
    }

    private int _opens;
    private int _closes;

    public int Opens => Volatile.Read(ref _opens);

    public int Closes => Volatile.Read(ref _closes);

    /// <summary>Handles open now: a reset drops the old one with no close, as a replug does.</summary>
    public int OpenHandles => Opens - Closes - ResetCount;

    public void Opened()
    {
        var opens = Interlocked.Increment(ref _opens);
        Volatile.Write(ref _stepRanSinceOpen, false);
        OnOpened?.Invoke(opens);
    }

    /// <summary>
    /// Called with the open's number as the camera opens, on the thread that opens it, before the driver has published what it
    /// found: a test holds a recovery at the point before its publish (<c>DALCameraRecoveryPublicationTests</c>).
    /// </summary>
    public Action<int>? OnOpened { get; set; }

    private int _openNumbers;

    /// <summary>The number the iterator stamps on the next camera it yields: 1 for the first open, then one more for each.</summary>
    public int NextOpenNumber() => Interlocked.Increment(ref _openNumbers);

    private bool _stepRanSinceOpen;
    private int _callsBeforeSdkStep;

    /// <summary>The vendor's SDK step ran on the handle opened last.</summary>
    public void SdkStepRan() => Volatile.Write(ref _stepRanSinceOpen, true);

    /// <summary>
    /// Control and format calls that reached a handle its vendor's SDK step had not run on: on a QHY or ZWO body each is a call
    /// on a handle opened and never initialised (#1759).
    /// </summary>
    public int CallsBeforeSdkStep => Volatile.Read(ref _callsBeforeSdkStep);

    public void NoteUse()
    {
        if (!Volatile.Read(ref _stepRanSinceOpen))
        {
            Interlocked.Increment(ref _callsBeforeSdkStep);
        }
    }

    public void Closed()
    {
        Interlocked.Increment(ref _closes);
        Interlocked.Increment(ref _generation);
    }

    /// <summary>A body that opens at its defaults, as a camera whose SDK configures it on open: a reopen forgets the stream's settings.</summary>
    public bool ForgetSettingsOnOpen { get; set; }

    public void ForgetSettings()
    {
        Width = Height = 100;
        StartX = StartY = 0;
        Format = Formats[0];
        Controls.Clear();
        foreach (var (control, value) in PowerOnDefaults())
        {
            Controls[control] = value;
        }
    }

    /// <summary>Frames the body took under the old window and still holds when a pan returns, as a ToupTek's ring does.</summary>
    public int PanBacklog { get; set; }

    private int _backlog;

    /// <summary>The frame count served when the last pan of a running stream returned.</summary>
    public int ServedAtPan { get; private set; }

    public void Panned()
    {
        ServedAtPan = FramesServed;
        Volatile.Write(ref _backlog, PanBacklog);
    }

    /// <summary>Takes one frame of the backlog a pan left; false once it is empty.</summary>
    public bool TakeBacklog()
    {
        while (Volatile.Read(ref _backlog) is var left and > 0)
        {
            if (Interlocked.CompareExchange(ref _backlog, left - 1, left) == left)
            {
                return true;
            }
        }
        return false;
    }

    private volatile FrameCreditGate? _frameGate;

    /// <summary>The frames the body may still serve, granted by the test; null, the default, for as many as are asked for.</summary>
    public FrameCreditGate? FrameGate => _frameGate;

    /// <summary>
    /// From now on the body serves only frames the test grants, <paramref name="credits"/> of them to start with, so a
    /// test pauses its reader by a frame count rather than by the wall clock (#1615). Disposing the gate opens it for good.
    /// A test installs one gate: a second would replace the first without opening it, leaving a call blocked in the first.
    /// </summary>
    public FrameCreditGate GateFrames(int credits) => _frameGate = new FrameCreditGate(credits);

    /// <summary>Called inside every stream stop, on the calling thread, so a test can hold a recovery there.</summary>
    public Action? OnStopVideo { get; set; }

    /// <summary>What a frame call that may not wait answers instead, as an SDK never asked for one might; null to serve as any.</summary>
    public CMOSErrorCode? ErrorAtWaitZero { get; set; }

    /// <summary>A body whose vendor SDK refuses to initialise it after it opened.</summary>
    public bool RefuseSdkInit { get; set; }

    /// <summary>The next ROI read answers an error: a single-exposure start that fails on a camera that is open and initialised.</summary>
    public bool FailNextGetRoi { get; set; }

    /// <summary>A body that says it can be reset and then refuses to be.</summary>
    public bool RefuseReset { get; set; }

    public void StartedStreaming()
    {
        Interlocked.Increment(ref _videoStarts);
        BeginFrame();
        Streaming = true;
    }

    /// <summary>
    /// Timeout answers before each frame, every frame call that waits counting as one wait: a stream whose frame period is
    /// its READOUT, not its exposure (a large frame over a slow bus). 0, the default, for none.
    /// </summary>
    public int WaitsPerFrame { get; set; }

    /// <summary>
    /// Each frame comes as many waits (<see cref="WaitLength"/> each) after the last as the exposure it BEGAN with, read as the
    /// last was handed over: a body that finishes the frame in flight at the old exposure after a change, as a ZWO may.
    /// </summary>
    public bool PacedByExposure { get; set; }

    /// <summary>The wait a frame call stands for here, the stream's own (<c>VideoFrameWait</c>).</summary>
    public static readonly TimeSpan WaitLength = TimeSpan.FromMilliseconds(250);

    private int _waitsLeft;

    /// <summary>A frame begins: the waits before it is handed over.</summary>
    public void BeginFrame()
        => Volatile.Write(ref _waitsLeft, PacedByExposure
            ? (int)Math.Ceiling(Controls.GetValueOrDefault(CMOSControlType.Exposure) / (WaitLength.TotalMilliseconds * 1000))
            : WaitsPerFrame);

    /// <summary>Takes one of the waits before the frame in flight, if any is left.</summary>
    public bool TakeWait() => Interlocked.Decrement(ref _waitsLeft) >= 0;

    public void StoppedStreaming()
    {
        Interlocked.Increment(ref _videoStops);
        Streaming = false;
    }

    public int NextFrameCall() => Interlocked.Increment(ref _frameCalls);

    public int ServeFrame() => Interlocked.Increment(ref _framesServed);

    public void PowerCycle()
    {
        Interlocked.Increment(ref _generation);
        ResetCount++;
        Present = false;
        EnumerationsLeft = EnumerationsUntilBackAfterReset;
        Current = Frame.None;
        Width = Height = 100;
        Bin = 1;
        StartX = StartY = 0;
        Controls.Clear();
        foreach (var (control, value) in PowerOnDefaults())
        {
            Controls[control] = value;
        }
    }

    public bool Enumerate()
    {
        if (!Present && EnumerationsLeft != int.MaxValue && --EnumerationsLeft <= 0)
        {
            Present = true;
        }

        return Present && !IsUnplugged;
    }
}

/// <summary>
/// The frames a <see cref="FakeCmosState"/> may still serve: one credit a frame, and a frame call that finds none BLOCKS until
/// the test grants more, as a body does for a frame it has not taken yet. It never answers Timeout instead: each Timeout adds
/// the stream's frame wait to its silence, and the one that takes the silence past <c>VideoSilenceLimit</c> reads as a stall,
/// which restarts the stream: the ninth in a row at these tests' 1 ms exposure, and a later one once the exposure passes half
/// a second.
/// </summary>
internal sealed class FrameCreditGate(int initialCredits) : IDisposable
{
    // The credits left and the signal of the grant they came from, replaced as one, so a call that finds none left signals
    // the grant whose credits it used up, never a grant whose credits are on their way.
    private sealed class Credits(int left, TaskCompletionSource held)
    {
        public int Left => left;

        public TaskCompletionSource Held => held;
    }

    private Credits _credits = new(initialCredits, NewHeld());
    // Released once a grant, and once as the gate opens: a blocked call wakes and looks again. Never disposed, since a call
    // may still be waking on it as the gate opens; it holds no handle unless one is asked for.
    private readonly SemaphoreSlim _changed = new(0);
    private volatile bool _open;

    /// <summary>
    /// Lets <paramref name="frames"/> more frames through. The task completes once a frame call finds them all used up, and
    /// every one of them has then been read from the body and handed off: the driver asks for the next frame only after that.
    /// </summary>
    public Task Grant(int frames)
    {
        var held = NewHeld();
        Credits seen;
        do
        {
            seen = Volatile.Read(ref _credits);
        }
        while (Interlocked.CompareExchange(ref _credits, new Credits(seen.Left + frames, held), seen) != seen);
        _changed.Release();
        return held.Task;
    }

    /// <summary>Takes one frame's credit, blocking while there is none, unless the gate is open; the frame call's, just before it serves.</summary>
    public void Take()
    {
        while (!_open)
        {
            var credits = Volatile.Read(ref _credits);
            if (credits.Left == 0)
            {
                credits.Held.TrySetResult();
                _changed.Wait();
            }
            else if (Interlocked.CompareExchange(ref _credits, new Credits(credits.Left - 1, credits.Held), credits) == credits)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Opens the gate for good: a stream blocked in it never sees its stop, so a test disposes the gate before the stream,
    /// even when an assertion has failed.
    /// </summary>
    public void Dispose()
    {
        _open = true;
        _changed.Release();
    }

    private static TaskCompletionSource NewHeld() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed class FakeCmosIterator(FakeCmosState state) : INativeDeviceIterator<FakeCmosCamera>
{
    public IEnumerator<FakeCmosCamera> GetEnumerator()
    {
        if (state.Enumerate())
        {
            yield return new FakeCmosCamera(state, state.Generation, state.NextOpenNumber());
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// One handle on the scripted camera. <paramref name="generation"/> is the handle's life as the iterator found it: a close or a
/// reset ends it, and any call this copy makes after that is counted (<see cref="FakeCmosState.CallsOnAStaleHandle"/>).
/// Every call is counted in as it enters and out as it leaves, so a close or reset that runs meanwhile is seen.
/// <paramref name="openNumber"/> is which open of the camera this is, as the iterator found it (1 for the first), carried in three
/// fields that agree (<see cref="OpenNumber"/>, <see cref="OpenStamp"/>, <see cref="OpenLabel"/>): a copy that mixed two opens
/// breaks <see cref="IsWhole"/>. 0 is no open at all, so a default struct is never whole.
/// </summary>
internal readonly struct FakeCmosCamera(FakeCmosState state, int generation, int openNumber = 0) : ICMOSNativeInterface
{
    private static readonly IReadOnlyList<int> Bins = [1, 2, 0];

    private const long StampScale = 1_000_003L;

    /// <summary>Which open of the camera this struct was found by.</summary>
    public int OpenNumber { get; } = openNumber;

    /// <summary>The open number again, as a long scaled so it differs from <see cref="OpenNumber"/> in every bit pattern.</summary>
    public long OpenStamp { get; } = openNumber * StampScale;

    /// <summary>The open number again, as text.</summary>
    public string? OpenLabel { get; } = openNumber == 0 ? null : $"open-{openNumber}";

    /// <summary>Whether every field carries the same open: false for a struct built from two opens' fields, and for a default.</summary>
    public bool IsWhole => OpenNumber > 0 && OpenStamp == OpenNumber * StampScale && OpenLabel == $"open-{OpenNumber}";

    public int ID => 0;
    public string Name => "Scripted CMOS";
    public string CustomId => state.Serial;
    public bool Open()
    {
        if (!state.Present)
        {
            return false;
        }
        state.Opened();
        state.Undo(FakeCmosState.Cure.Reopen);
        if (state.ForgetSettingsOnOpen)
        {
            state.ForgetSettings();
        }
        return true;
    }

    public bool Close()
    {
        state.Closing(reset: false);
        if (state.Streaming)
        {
            state.ClosedWhileStreaming = true;
        }
        state.Closed();
        return true;
    }
    public string? SerialNumber => state.Serial;
    public bool IsUSB3Device => false;
    public bool CanResetDevice => state.CanReset;

    public CMOSErrorCode ResetDevice()
    {
        if (!state.CanReset || state.RefuseReset)
        {
            return CMOSErrorCode.GeneralError;
        }

        state.Closing(reset: true);
        state.PowerCycle();
        state.Undo(FakeCmosState.Cure.Reset);
        return CMOSErrorCode.Success;
    }

    public int MaxHeight => 100 * state.ModeScale;
    public int MaxWidth => 100 * state.ModeScale;
    public int BitDepth => 16;
    public double PixelSize => 3.76 / state.ModeScale;
    public IReadOnlyList<string> ReadoutModes => state.ReadoutModes;
    public int ReadoutMode => state.ReadoutModes.Count > 0 ? state.ReadoutMode : -1;

    public bool TrySetReadoutMode(int mode)
    {
        using var call = state.EnterCall(generation);
        if (mode < 0 || mode >= state.ReadoutModes.Count)
        {
            return false;
        }
        state.ReadoutMode = mode;
        state.ReadoutModeSets++;
        return true;
    }
    public BayerPattern BayerPattern => state.BayerPattern;
    public IReadOnlyList<int> SupportedBins => Bins;
    public IReadOnlyList<PixelDataFormat> SupportedPixelDataFormats => state.Formats;
    public bool IsTriggerCamera => false;
    public bool HasMechanicalShutter => false;
    public bool HasCooler => true;
    public bool HasST4Port => state.HasST4Port;
    public double ElectronPerADU => 1.0;

    public bool TryGetControlRange(CMOSControlType ctrlType, out int min, out int max)
    {
        using var call = state.EnterCall(generation);
        (min, max) = ctrlType switch
        {
            CMOSControlType.Exposure => (1, int.MaxValue),
            CMOSControlType.Gain => (0, 100),
            CMOSControlType.BlackLevel => (0, 100),
            CMOSControlType.TargetTemperature when state.TargetTemperatureRange is { } range => range,
            CMOSControlType.HighSpeedMode when state.HasHighSpeed => (0, 1),
            CMOSControlType.BandwidthOverload when state.BandwidthMax > 0 => (40, state.BandwidthMax),
            _ => (0, 0),
        };
        return max > min;
    }

    public CMOSErrorCode GetControlValue(CMOSControlType controlType, out int value, out bool isAuto)
    {
        using var call = state.EnterCall(generation);
        if (state.IsUnplugged)
        {
            (value, isAuto) = (0, false);
            return state.AnswerWhenUnplugged;
        }
        state.NoteCall();
        state.NoteUse();
        state.OnGetControl?.Invoke(controlType);
        isAuto = false;
        return state.Controls.TryGetValue(controlType, out value) ? CMOSErrorCode.Success : CMOSErrorCode.InvalidControlType;
    }

    public CMOSErrorCode SetControlValue(CMOSControlType controlType, int value, bool isAuto = false)
    {
        using var call = state.EnterCall(generation);
        if (state.IsUnplugged)
        {
            return state.AnswerWhenUnplugged;
        }
        state.NoteUse();
        state.OnSetControl?.Invoke(controlType);
        if (controlType is CMOSControlType.TargetTemperature && state.TargetTemperatureAnswer is not CMOSErrorCode.Success and var refused)
        {
            return refused;
        }
        state.Controls[controlType] = value;
        return CMOSErrorCode.Success;
    }

    public CMOSErrorCode PulseGuideOn(GuideDirection direction) => state.HasST4Port ? state.PulseOn(direction) : CMOSErrorCode.GeneralError;
    public CMOSErrorCode PulseGuideOff(GuideDirection direction) => state.HasST4Port ? state.PulseOff(direction) : CMOSErrorCode.GeneralError;

    public CMOSErrorCode StartLightExposure()
    {
        using var call = state.EnterCall(generation);
        if (state.IsUnplugged)
        {
            return state.AnswerWhenUnplugged;
        }
        state.StartCount++;
        if (state.LoseNext > 0)
        {
            state.LoseNext--;
            state.Current = FakeCmosState.Frame.Lost;
        }
        else if (state.FailNext > 0)
        {
            state.FailNext--;
            state.Current = FakeCmosState.Frame.Failed;
        }
        else
        {
            state.Current = FakeCmosState.Frame.Arriving;
        }

        return CMOSErrorCode.Success;
    }

    public CMOSErrorCode StartDarkExposure() => StartLightExposure();

    public CMOSErrorCode StopExposure()
    {
        using var call = state.EnterCall(generation);
        state.StopCount++;
        state.Current = FakeCmosState.Frame.None;
        return CMOSErrorCode.Success;
    }

    public CMOSErrorCode GetExposureStatus(out ExposureStatus exposureStatus)
    {
        using var call = state.EnterCall(generation);
        if (state.IsUnplugged)
        {
            exposureStatus = ExposureStatus.Idle;
            return CMOSErrorCode.CameraRemoved;
        }
        exposureStatus = state.Current switch
        {
            FakeCmosState.Frame.Lost => ExposureStatus.Working,
            FakeCmosState.Frame.Arriving => ExposureStatus.Success,
            FakeCmosState.Frame.Failed => ExposureStatus.Failed,
            _ => ExposureStatus.Idle,
        };
        return CMOSErrorCode.Success;
    }

    public CMOSErrorCode GetStartPosition(out int startX, out int startY)
    {
        using var call = state.EnterCall(generation);
        (startX, startY) = (state.StartX, state.StartY);
        return CMOSErrorCode.Success;
    }

    public CMOSErrorCode SetStartPosition(int startX, int startY)
    {
        using var call = state.EnterCall(generation);
        (state.StartX, state.StartY) = (startX, startY);
        if (state.Streaming)
        {
            state.Panned();
        }
        return CMOSErrorCode.Success;
    }

    public CMOSErrorCode GetROIFormat(out int width, out int height, out int bin, out PixelDataFormat pixelDataFormat)
    {
        using var call = state.EnterCall(generation);
        if (state.IsUnplugged)
        {
            (width, height, bin, pixelDataFormat) = (0, 0, 0, state.Format);
            return state.AnswerWhenUnplugged;
        }
        (width, height, bin, pixelDataFormat) = (state.Width, state.Height, state.Bin, state.Format);
        if (state.FailNextGetRoi)
        {
            state.FailNextGetRoi = false;
            return CMOSErrorCode.GeneralError;
        }
        return CMOSErrorCode.Success;
    }

    public CMOSErrorCode SetROIFormat(int width, int height, int bin, PixelDataFormat pixelDataFormat)
    {
        using var call = state.EnterCall(generation);
        state.NoteUse();
        if (state.Streaming)
        {
            // As ASISetROIFormat: the stream must be stopped before its size changes.
            return CMOSErrorCode.VideoModeActive;
        }
        (state.Width, state.Height, state.Bin, state.Format) = (width, height, bin, pixelDataFormat);
        return CMOSErrorCode.Success;
    }

    public void GetRoiSteps(out int widthStep, out int heightStep, out int originStepX, out int originStepY)
    {
        using var call = state.EnterCall(generation);
        (widthStep, heightStep) = state.CanStream ? (8, 2) : (1, 1);
        originStepX = originStepY = 1;
    }

    public bool CanVideoCapture => state.CanStream;

    public bool CanPanRoiWhileStreaming => state.CanStream;

    public CMOSErrorCode StartVideoCapture()
    {
        using var call = state.EnterCall(generation);
        state.Undo(FakeCmosState.Cure.Restart);
        state.StartedStreaming();
        return CMOSErrorCode.Success;
    }

    public CMOSErrorCode StopVideoCapture()
    {
        using var call = state.EnterCall(generation);
        state.OnStopVideo?.Invoke();
        state.StoppedStreaming();
        return CMOSErrorCode.Success;
    }

    public CMOSErrorCode GetVideoData(IntPtr buffer, int bufferSize, int waitMs)
    {
        using var call = state.EnterCall(generation);
        if (!state.Streaming)
        {
            return CMOSErrorCode.InvalidSequence;
        }
        if (state.FailNextFrameWith is { } failure)
        {
            state.FailNextFrameWith = null;
            return failure;
        }
        if (state.Stalled)
        {
            // A stalled body answers at once, as ToupTek.SDK does once it has heard the stall; a silent one waits first.
            if (state.StallCode is CMOSErrorCode.Timeout)
            {
                Thread.Sleep(1);
            }
            return state.StallCode;
        }
        var bytesPerPixel = state.Format is PixelDataFormat.RAW8 ? 1 : sizeof(ushort);
        if (bufferSize != state.Width * state.Height * bytesPerPixel)
        {
            return CMOSErrorCode.BufferTooSmall;
        }

        if (waitMs == 0 && state.ErrorAtWaitZero is { } refusal)
        {
            return refusal;
        }

        // A frame the body already holds is handed over at once; with none, a call that may not wait answers Timeout and
        // one that may waits for the body's cadence.
        if (!state.TakeBacklog())
        {
            if (waitMs == 0)
            {
                return CMOSErrorCode.Timeout;
            }
            Thread.Sleep(1);
            if (state.TimeoutEvery > 0 && state.NextFrameCall() % state.TimeoutEvery == 0)
            {
                return CMOSErrorCode.Timeout;
            }
            // A frame still being exposed or read out: this call's whole wait went by without it.
            if (state.TakeWait())
            {
                return CMOSErrorCode.Timeout;
            }
        }

        // A frame the test has not granted yet is one the body has not taken yet: the call waits for it.
        state.FrameGate?.Take();
        var value = state.ServeFrame();
        state.BeginFrame();
        unsafe
        {
            if (bytesPerPixel == 1)
            {
                new Span<byte>((void*)buffer, state.Width * state.Height).Fill((byte)value);
            }
            else
            {
                new Span<ushort>((void*)buffer, state.Width * state.Height).Fill((ushort)value);
            }
        }
        return CMOSErrorCode.Success;
    }

    public CMOSErrorCode GetDataAfterExposure(IntPtr buffer, int bufferSize)
    {
        using var call = state.EnterCall(generation);
        if (state.Pixels is { } pixels)
        {
            Marshal.Copy(pixels, 0, buffer, Math.Min(pixels.Length, bufferSize));
        }

        return CMOSErrorCode.Success;
    }
}

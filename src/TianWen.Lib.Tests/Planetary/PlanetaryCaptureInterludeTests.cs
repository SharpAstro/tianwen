using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Planetary;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A planetary capture's interlude (<see cref="PlanetaryCapture.InterludeAsync"/>): the stream stopped between two frames, a
/// caller's action run, and the stream started again at the settings it had or a transform's, its first frames dropped. The
/// one routine a filter change (#1618), a sequence's step (#1340) and a full-sensor still (#1033) go through. Over the fake
/// camera's video, the test stepping the loop one frame at a time through its frame gate.
/// </summary>
[Collection("Session")]
public class PlanetaryCaptureInterludeTests(ITestOutputHelper output) : IDisposable
{
    /// <summary>The temporary folders this test made, deleted after it (#1197).</summary>
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static readonly Uri CameraUri = new Uri("fake://camera/8");

    private async Task<FakeCameraDriver> CameraAsync(CancellationToken ct)
    {
        var timeProvider = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 10, 7, 11, 30, 0, TimeSpan.Zero));
        var camera = new FakeCameraDriver(new FakeDevice(DeviceType.Camera, 8), new FakeExternal(output, timeProvider).BuildServiceProvider());
        await camera.ConnectAsync(ct);
        camera.NumX = 128;
        camera.NumY = 128;
        camera.PlanetRadiusPixels = 40;
        return camera;
    }

    /// <summary>A claim on the camera whose one lease counts how often it is given back.</summary>
    private sealed class CountingLease : IDisposable
    {
        private int _disposals;

        public int Disposals => Volatile.Read(ref _disposals);

        public void Dispose() => Interlocked.Increment(ref _disposals);
    }

    private static DeviceLeaseSet Claim(CountingLease lease)
    {
        var hub = Substitute.For<IDeviceHub>();
        hub.TryAcquireLease(CameraUri, PlanetaryCapture.LeaseOwner, out Arg.Any<IDisposable?>()).Returns(call =>
        {
            call[2] = lease;
            return true;
        });
        DeviceLeaseSet.TryAcquire(hub, [CameraUri], PlanetaryCapture.LeaseOwner, out var claim, out _).ShouldBeTrue();
        return claim;
    }

    private static PlanetaryCapture NewCapture(Action<Image>? onFrame = null, ITimeProvider? clock = null)
    {
        var capture = new PlanetaryCapture(clock ?? new FakeTimeProviderWrapper(), NullLogger.Instance,
            new RollingWindowOptions { FallbackWindowFrames = 10, MaxWindowFrames = 16 }, onFrame);
        capture.ArmFrameGate();
        return capture;
    }

    // Lets the loop take one frame and waits until it is whole: pushed, or dropped, and signalled.
    private static async Task StepAsync(PlanetaryCapture capture, int frames, CancellationToken ct)
    {
        for (var i = 0; i < frames; i++)
        {
            var next = capture.WaitForNextFrameAsync(ct);
            capture.StepFrame();
            await next;
        }
    }

    // Steps the loop until `done` has completed, a frame at a time, within a bound the caller's assertion reports.
    private static async Task<int> StepUntilAsync(PlanetaryCapture capture, Task done, CancellationToken ct, int maxFrames = 50)
    {
        var stepped = 0;
        while (!done.IsCompleted && stepped < maxFrames)
        {
            await StepAsync(capture, 1, ct);
            stepped++;
        }
        return stepped;
    }

    private static PlanetaryInterlude Nothing(string what = "a test") => new PlanetaryInterlude(what, _ => ValueTask.CompletedTask);

    [Fact(Timeout = 30_000)]
    public async Task TheCaptureKeepsItsClaimThroughAnInterludeAndGivesItBackOnceAsItEnds()
    {
        // The loop's end gives the camera back. An interlude ends the stream's enumeration, never the loop, so the claim must
        // be held across it: let go there, a flat run could take the camera from under the restart; let go twice, a second
        // owner's claim could be dropped by the first's.
        var ct = TestContext.Current.CancellationToken;
        var camera = await CameraAsync(ct);
        var lease = new CountingLease();
        await using var capture = NewCapture();
        capture.Start(camera, new VideoCaptureOptions(TimeSpan.FromMilliseconds(2)), ct, Claim(lease)).ShouldBeTrue();
        await StepAsync(capture, 3, ct);

        var givenBackDuring = -1;
        var capturingDuring = false;
        var interlude = capture.InterludeAsync(new PlanetaryInterlude("a test", _ =>
        {
            givenBackDuring = lease.Disposals;
            capturingDuring = capture.IsCapturing;
            return ValueTask.CompletedTask;
        }), ct);
        await StepUntilAsync(capture, interlude, ct);

        (await interlude).ShouldBeNull("the stream is back");
        givenBackDuring.ShouldBe(0, "the camera stays the capture's while its stream is stopped");
        capturingDuring.ShouldBeTrue("an interlude is part of the capture, not its end");
        lease.Disposals.ShouldBe(0, "nor once the stream is back");

        var before = capture.FramesReceived;
        await StepAsync(capture, 3, ct);
        capture.FramesReceived.ShouldBe(before + 3, "the capture goes on after it");
        camera.VideoStarts.Length.ShouldBe(2, "the stream was stopped and started once");

        await capture.StopAsync(ct);
        capture.IsCapturing.ShouldBeFalse();
        lease.Disposals.ShouldBe(1, "the capture ends normally and gives the camera back");
        await capture.DisposeAsync();
        lease.Disposals.ShouldBe(1, "once");
    }

    /// <summary>
    /// A new stream starts its window centred, so every pan and recenter jog was lost at each filter change, and on the owner's
    /// ToupTek the planet could leave the frame (#1639 review round 1, B1). The fake re-centres window and planet together on every
    /// start, which hid it; the window's own origin is what is checked here.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AnInterludeTakesTheWindowBackToWhereItWasPanned()
    {
        var ct = TestContext.Current.CancellationToken;
        var camera = await CameraAsync(ct);
        await using var capture = NewCapture();
        capture.Start(camera, new VideoCaptureOptions(TimeSpan.FromMilliseconds(2)), ct).ShouldBeTrue();
        await StepAsync(capture, 2, ct);
        capture.JogRoi(40, 20);
        await StepAsync(capture, 3, ct);
        var panned = ((IVideoCameraDriver)camera).VideoRoi;
        output.WriteLine($"panned to {panned}");

        var interlude = capture.InterludeAsync(Nothing() with { DropFrames = 3 }, ct);
        await StepUntilAsync(capture, interlude, ct);
        (await interlude).ShouldBeNull();
        await StepAsync(capture, 4, ct);

        var after = ((IVideoCameraDriver)camera).VideoRoi;
        output.WriteLine($"after the interlude {after}");
        (after.X, after.Y).ShouldBe((panned.X, panned.Y), "the window is where it was panned to before the stream stopped");
    }

    /// <summary>A driver counts the frames it dropped per stream, so the count restarted near zero at each interlude (#1639 review round 1, B3).</summary>
    [Fact(Timeout = 30_000)]
    public async Task TheDroppedFramesOfAStreamBeforeAnInterludeStillCountAfterIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var camera = await CameraAsync(ct);
        await using var capture = NewCapture();
        capture.Start(camera, new VideoCaptureOptions(TimeSpan.FromMilliseconds(2)), ct).ShouldBeTrue();
        await StepAsync(capture, 2, ct);
        camera.ReportDroppedFrames(7);
        capture.DroppedFrames.ShouldBe(7);

        var interlude = capture.InterludeAsync(Nothing(), ct);
        await StepUntilAsync(capture, interlude, ct);
        (await interlude).ShouldBeNull();
        await StepAsync(capture, 2, ct);
        camera.ReportDroppedFrames(2);

        capture.DroppedFrames.ShouldBe(9, "the stream before the interlude dropped 7, the one after it 2");
    }

    [Fact(Timeout = 30_000)]
    public async Task AnInterludeStartsTheStreamAgainAtTheSettingsItHadItsLiveControlsIncluded()
    {
        var ct = TestContext.Current.CancellationToken;
        var camera = await CameraAsync(ct);
        await using var capture = NewCapture();
        capture.Start(camera, new VideoCaptureOptions(TimeSpan.FromMilliseconds(2), Gain: 50), ct).ShouldBeTrue();
        await StepAsync(capture, 2, ct);
        // Live controls a client turned after the start: the stream it starts again with is the one it was running.
        capture.SetExposure(TimeSpan.FromMilliseconds(3));
        capture.SetGain(80);
        await StepAsync(capture, 2, ct);

        var interlude = capture.InterludeAsync(Nothing(), ct);
        await StepUntilAsync(capture, interlude, ct);
        (await interlude).ShouldBeNull();

        camera.VideoStarts.Length.ShouldBe(2);
        var (options, width, height, bin) = camera.VideoStarts[1];
        output.WriteLine($"started again at {options}, {width}x{height} bin {bin}");
        (options.Exposure, options.Gain).ShouldBe((TimeSpan.FromMilliseconds(3), (short)80));
        (width, height, bin).ShouldBe((camera.VideoStarts[0].Width, camera.VideoStarts[0].Height, camera.VideoStarts[0].Bin));
    }

    [Fact(Timeout = 30_000)]
    public async Task AnInterludeStartsTheStreamAgainAtWhatItsTransformReturns()
    {
        // A full-sensor still (#1033) comes back at a window it proposes; a step of a sequence (#1340) at its own exposure.
        var ct = TestContext.Current.CancellationToken;
        var camera = await CameraAsync(ct);
        await using var capture = NewCapture();
        capture.Start(camera, new VideoCaptureOptions(TimeSpan.FromMilliseconds(2)), ct).ShouldBeTrue();
        await StepAsync(capture, 2, ct);
        capture.Stream.ShouldNotBeNull().Width.ShouldBe(128);

        PlanetaryStreamSettings? asked = null;
        var interlude = capture.InterludeAsync(Nothing() with
        {
            RestartAt = had =>
            {
                asked = had;
                return had with { RoiWidth = 64, RoiHeight = 48, Options = had.Options with { Exposure = TimeSpan.FromMilliseconds(4) } };
            },
        }, ct);
        await StepUntilAsync(capture, interlude, ct);
        (await interlude).ShouldBeNull();

        asked.ShouldNotBeNull().RoiWidth.ShouldBe(128, "the transform is given the settings the stream had");
        var (options, width, height, bin) = camera.VideoStarts[1];
        (options.Exposure, width, height, bin).ShouldBe((TimeSpan.FromMilliseconds(4), 64, 48, (short)1));
        await StepAsync(capture, 1, ct);
        var stream = capture.Stream.ShouldNotBeNull();
        (stream.Width, stream.Height).ShouldBe((64, 48), "the ring follows the new window");
    }

    [Fact(Timeout = 30_000)]
    public async Task TheFirstFramesAfterTheRestartReachNoRingNoHostAndNoRecording()
    {
        var ct = TestContext.Current.CancellationToken;
        var camera = await CameraAsync(ct);
        var shown = 0;
        await using var capture = NewCapture(onFrame: _ => Interlocked.Increment(ref shown));
        capture.Start(camera, new VideoCaptureOptions(TimeSpan.FromMilliseconds(2)), ct).ShouldBeTrue();
        await StepAsync(capture, 3, ct);
        var (received, latest, seen) = (capture.FramesReceived, capture.Stream.ShouldNotBeNull().LatestIndex, Volatile.Read(ref shown));

        // A recording asked for while the stream is stopped is refused until the stream is back past the dropped frames.
        var path = Path.Combine(_folders.Create("twint").FullName, "during.ser");
        string? refusedDuring = null;
        var interlude = capture.InterludeAsync(new PlanetaryInterlude("a test", stopped =>
        {
            capture.TryStartRecording(path, TimeSpan.FromHours(1), out _, out var refused).ShouldBeFalse();
            refusedDuring = refused;
            return ValueTask.CompletedTask;
        }) { DropFrames = 3 }, ct);
        // One step: the interlude is taken as the loop asks for its next frame, the stream starts again, and its first three
        // frames are dropped on the way to the one it keeps.
        await StepAsync(capture, 1, ct);
        (await interlude).ShouldBeNull("the stream is back at the first frame it keeps");

        refusedDuring.ShouldBe("The planetary capture stops its stream for a test; record once it streams again");
        capture.FramesDroppedAfterInterludes.ShouldBe(3);
        capture.FramesReceived.ShouldBe(received + 1, "of the four frames read since, only the one kept reached the ring");
        capture.Stream.ShouldNotBeNull().LatestIndex.ShouldBe(latest + 1);
        Volatile.Read(ref shown).ShouldBe(seen + 1, "and the host's live view");
        File.Exists(path).ShouldBeFalse("and no recording was made of any");

        capture.TryStartRecording(path, TimeSpan.FromHours(1), out var recording, out var refusal).ShouldBeTrue(refusal);
        await StepAsync(capture, 2, ct);
        await capture.StopAsync(ct);
        await recording.Completion.WaitAsync(ct);
        recording.FramesWritten.ShouldBe(2, "a recording made after it has the frames after it alone");
    }

    [Fact(Timeout = 30_000)]
    public async Task ARecordingRefusesAnInterludeInWordsAndTheStreamGoesOn()
    {
        var ct = TestContext.Current.CancellationToken;
        var camera = await CameraAsync(ct);
        await using var capture = NewCapture();
        capture.Start(camera, new VideoCaptureOptions(TimeSpan.FromMilliseconds(2)), ct).ShouldBeTrue();
        var path = Path.Combine(_folders.Create("twint").FullName, "recording.ser");
        capture.TryStartRecording(path, TimeSpan.FromHours(1), out var recording, out var refusal).ShouldBeTrue(refusal);
        await StepAsync(capture, 2, ct);

        var ran = false;
        var answer = await capture.InterludeAsync(new PlanetaryInterlude("a filter change", _ =>
        {
            ran = true;
            return ValueTask.CompletedTask;
        }), ct);

        output.WriteLine(answer ?? "no refusal");
        answer.ShouldBe("A recording is being made: a filter change would stop the stream it is made from, and put frames from before and "
            + "after it in one file. Stop the recording, or let it end, first");
        capture.InterludeRefusal("a filter change").ShouldBe(answer, "the refusal a host asks for first is the same");
        ran.ShouldBeFalse();
        await StepAsync(capture, 2, ct);
        camera.VideoStarts.Length.ShouldBe(1, "the stream was never stopped");
        await capture.StopAsync(ct);
        await recording.Completion.WaitAsync(ct);
        recording.FramesWritten.ShouldBe(4, "every frame the stream gave is in the one file");
    }

    [Fact(Timeout = 30_000)]
    public async Task AnInterludeAskedForFirstRefusesARecordingInWordsAndTheRecordingLeavesNoTrace()
    {
        var ct = TestContext.Current.CancellationToken;
        var camera = await CameraAsync(ct);
        await using var capture = NewCapture();
        capture.Start(camera, new VideoCaptureOptions(TimeSpan.FromMilliseconds(2)), ct).ShouldBeTrue();
        await StepAsync(capture, 2, ct);

        // Asked for and not yet taken: no step has let the loop ask for its next frame.
        var interlude = capture.InterludeAsync(Nothing(), ct);
        var path = Path.Combine(_folders.Create("twint").FullName, "refused.ser");
        capture.TryStartRecording(path, TimeSpan.FromHours(1), out var recording, out var refusal).ShouldBeFalse();

        refusal.ShouldBe("The planetary capture stops its stream for a test; record once it streams again");
        recording.ShouldBeNull();
        capture.Recording.ShouldBeNull("a refused recording is never the capture's");
        await StepUntilAsync(capture, interlude, ct);
        (await interlude).ShouldBeNull();
        await StepAsync(capture, 2, ct);
        File.Exists(path).ShouldBeFalse("and was never written");
    }

    [Fact(Timeout = 30_000)]
    public async Task ARecordingKeepsEveryFrameThroughTheInterludesItRefuses()
    {
        var ct = TestContext.Current.CancellationToken;
        var camera = await CameraAsync(ct);
        await using var capture = NewCapture();
        capture.Start(camera, new VideoCaptureOptions(TimeSpan.FromMilliseconds(2)), ct).ShouldBeTrue();
        var path = Path.Combine(_folders.Create("twint").FullName, "kept.ser");
        capture.TryStartRecording(path, TimeSpan.FromHours(1), out var recording, out var refusal).ShouldBeTrue(refusal);

        for (var round = 0; round < 3; round++)
        {
            await StepAsync(capture, 2, ct);
            (await capture.InterludeAsync(Nothing(), ct)).ShouldNotBeNull("a recording going on refuses it");
        }
        await StepAsync(capture, 2, ct);
        await capture.StopAsync(ct);
        await recording.Completion.WaitAsync(ct);

        (recording.FramesWritten, recording.FramesDropped).ShouldBe((8, 0), "every frame the stream gave since the recording began");
        camera.VideoStarts.Length.ShouldBe(1, "the stream was never stopped");
    }

    /// <summary>
    /// An interlude asked for while a recording is being armed (it holds the claim as "starting", before its writer is made) is
    /// refused and never runs. Caught by a clock that asks for the interlude from inside the recording's own read of the time,
    /// which TryStartRecording makes while it holds the claim; with the claim left out of the interlude's refusal, the interlude
    /// would take the stream and the recording would be armed across it.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AnInterludeAskedForWhileARecordingIsBeingArmedIsRefusedAndTheRecordingKeepsEveryFrame()
    {
        var ct = TestContext.Current.CancellationToken;
        var camera = await CameraAsync(ct);
        var clock = new ClockThatRunsOnceOnItsSettingThread(new FakeTimeProviderWrapper());
        await using var capture = NewCapture(clock: clock);
        capture.Start(camera, new VideoCaptureOptions(TimeSpan.FromMilliseconds(2)), ct).ShouldBeTrue();
        await StepAsync(capture, 2, ct);

        var ran = false;
        Task<string?>? interlude = null;
        clock.Once = () => interlude = capture.InterludeAsync(new PlanetaryInterlude("a filter change", _ =>
        {
            ran = true;
            return ValueTask.CompletedTask;
        }), ct);
        var path = Path.Combine(_folders.Create("twint").FullName, "arming.ser");
        capture.TryStartRecording(path, TimeSpan.FromHours(1), out var recording, out var refusal).ShouldBeTrue(refusal);

        var asked = interlude.ShouldNotBeNull("the clock was read while the recording held the claim");
        asked.IsCompleted.ShouldBeTrue("refused at once, never queued for the loop");
        (await asked).ShouldBe("A recording is being made: a filter change would stop the stream it is made from, and put frames from "
            + "before and after it in one file. Stop the recording, or let it end, first");
        await StepAsync(capture, 3, ct);
        ran.ShouldBeFalse();
        await capture.StopAsync(ct);
        await recording.Completion.WaitAsync(ct);
        recording.FramesWritten.ShouldBe(3, "every frame since the recording began");
        camera.VideoStarts.Length.ShouldBe(1, "the stream was never stopped");
    }

    /// <summary>
    /// A recording that looked at the claim, found it free, and is about to take it, while an interlude takes it in between, is
    /// refused and leaves no file. Caught by the test seam, which asks for the interlude in that gap; with the swap replaced by
    /// a plain write the recording would overwrite the interlude's claim and be armed across it.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AnInterludeThatTakesTheStreamBetweenARecordingsLookAndItsSwapMakesTheRecordingRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var camera = await CameraAsync(ct);
        await using var capture = NewCapture();
        capture.Start(camera, new VideoCaptureOptions(TimeSpan.FromMilliseconds(2)), ct).ShouldBeTrue();
        await StepAsync(capture, 2, ct);

        Task<string?>? interlude = null;
        capture.AfterClaimLook = () =>
        {
            capture.AfterClaimLook = null;
            interlude = capture.InterludeAsync(Nothing(), ct);
        };
        var path = Path.Combine(_folders.Create("twint").FullName, "between.ser");
        capture.TryStartRecording(path, TimeSpan.FromHours(1), out var recording, out var refusal).ShouldBeFalse();

        refusal.ShouldBe("The planetary capture stops its stream for a test; record once it streams again");
        recording.ShouldBeNull();
        capture.Recording.ShouldBeNull("a refused recording is never the capture's");
        var taken = interlude.ShouldNotBeNull("the seam ran in the gap");
        await StepUntilAsync(capture, taken, ct);
        (await taken).ShouldBeNull("the interlude had the stream");
        await StepAsync(capture, 2, ct);
        File.Exists(path).ShouldBeFalse("and no file was written");
    }

    /// <summary>
    /// The other way round: a recording that takes the stream between an interlude's look and its swap makes the interlude
    /// refused, and the recording keeps every later frame. Caught by the test seam; with the swap replaced by a plain write the
    /// interlude would replace the recording's claim and stop the stream under it.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task ARecordingThatTakesTheStreamBetweenAnInterludesLookAndItsSwapMakesTheInterludeRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var camera = await CameraAsync(ct);
        await using var capture = NewCapture();
        capture.Start(camera, new VideoCaptureOptions(TimeSpan.FromMilliseconds(2)), ct).ShouldBeTrue();
        await StepAsync(capture, 2, ct);

        var path = Path.Combine(_folders.Create("twint").FullName, "other.ser");
        SerRecording? made = null;
        string? recordRefusal = null;
        capture.AfterClaimLook = () =>
        {
            capture.AfterClaimLook = null;
            capture.TryStartRecording(path, TimeSpan.FromHours(1), out made, out recordRefusal);
        };
        var interlude = capture.InterludeAsync(Nothing(), ct);

        interlude.IsCompleted.ShouldBeTrue("refused at once");
        (await interlude).ShouldNotBeNull().ShouldStartWith("A recording is being made: a test would stop the stream");
        var recording = made.ShouldNotBeNull(recordRefusal);
        await StepAsync(capture, 3, ct);
        await capture.StopAsync(ct);
        await recording.Completion.WaitAsync(ct);
        recording.FramesWritten.ShouldBe(3, "every frame since the recording began");
        camera.VideoStarts.Length.ShouldBe(1, "the stream was never stopped");
    }

    /// <summary>A clock whose next read of the time runs one callback, once, and only on the thread that set it.</summary>
    private sealed class ClockThatRunsOnceOnItsSettingThread(FakeTimeProviderWrapper clock) : ITimeProvider
    {
        private Action? _once;
        private int _thread;

        public Action? Once
        {
            set
            {
                _thread = Environment.CurrentManagedThreadId;
                _once = value;
            }
        }

        public DateTimeOffset GetUtcNow()
        {
            if (_once is { } once && Environment.CurrentManagedThreadId == _thread)
            {
                _once = null;
                once();
            }
            return clock.GetUtcNow();
        }

        public long GetTimestamp() => clock.GetTimestamp();

        public long TimestampFrequency => clock.TimestampFrequency;

        public TimeProvider System => clock.System;

        public ValueTask SleepAsync(TimeSpan duration, CancellationToken cancellationToken = default) => clock.SleepAsync(duration, cancellationToken);

        public ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => clock.CreateTimer(callback, state, dueTime, period);
    }

    [Fact(Timeout = 30_000)]
    public async Task AnActionsFailureIsItsCallersOnceTheStreamIsBackAsItWas()
    {
        var ct = TestContext.Current.CancellationToken;
        var camera = await CameraAsync(ct);
        await using var capture = NewCapture();
        capture.Start(camera, new VideoCaptureOptions(TimeSpan.FromMilliseconds(2)), ct).ShouldBeTrue();
        await StepAsync(capture, 2, ct);

        var interlude = capture.InterludeAsync(new PlanetaryInterlude("a test", _ => throw new InvalidOperationException("the wheel jammed"))
        {
            RestartAt = had => had with { RoiWidth = 64, RoiHeight = 48 },
        }, ct);
        await StepUntilAsync(capture, interlude, ct);

        (await Should.ThrowAsync<InvalidOperationException>(interlude)).Message.ShouldBe("the wheel jammed");
        camera.VideoStarts[1].Width.ShouldBe(128, "a failed action's transform is not asked: the stream comes back as it was");
        capture.IsCapturing.ShouldBeTrue();
        capture.FailureReason.ShouldBeNull("the capture did not fail");
    }

    [Fact(Timeout = 30_000)]
    public async Task AnInterludeAskedOfACaptureThatEndsIsToldSo()
    {
        var ct = TestContext.Current.CancellationToken;
        var camera = await CameraAsync(ct);
        await using var capture = NewCapture();
        capture.InterludeRefusal("a test").ShouldBe("No planetary capture is streaming, so a test has no stream to stop");
        capture.Start(camera, new VideoCaptureOptions(TimeSpan.FromMilliseconds(2)), ct).ShouldBeTrue();
        await StepAsync(capture, 1, ct);

        var interlude = capture.InterludeAsync(Nothing(), ct);
        interlude.IsCompleted.ShouldBeFalse("taken only as the loop asks for its next frame, which no step has let it");
        await capture.StopAsync(ct);

        (await interlude).ShouldBe("The planetary capture ended before a test could stop its stream");
    }
}

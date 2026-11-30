using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using System;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A fake camera's exposure ends at the start it REPORTED plus its duration. The session plans its fetch from that start
/// (it waits out the rest of the exposure, then polls a fifth of a tick), so an end that drifts past it is a fetch given up.
/// A pumped test's clock moves on another thread, and it can move between the camera reading its start and arming the timer
/// that ends the exposure: on CI that put the end a whole pump step late and gave one fetch up
/// (<c>SessionImagingTests.GivenHighAltitudeTargetWhenImagingLoopThenHighUtilization</c>, #1414).
/// </summary>
public class FakeCameraExposureTests(ITestOutputHelper output)
{
    [Fact(Timeout = 60_000)]
    public async Task AnExposureEndsAtTheStartItReportedEvenWhenTheClockMovesAsItIsArmed()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 1, 1, 14, 0, 0, TimeSpan.Zero));
        var arming = new ClockThatMovesAsATimerIsArmed(clock);
        var external = new FakeExternal(output, clock);
        var services = new ServiceCollection()
            .AddSingleton<IExternal>(external)
            .AddSingleton<ITimeProvider>(arming)
            .AddSingleton<IDeviceHub, DeviceHub>()
            .AddLogging()
            .BuildServiceProvider();
        var camera = new FakeCameraDriver(new FakeDevice(DeviceType.Camera, 1), services);
        await camera.ConnectAsync(ct);

        // What the pump did on CI: moved the clock by a step between the camera reading its start and arming its timer.
        arming.MoveBy = TimeSpan.FromSeconds(2);
        var duration = TimeSpan.FromSeconds(10);
        var start = await camera.StartExposureAsync(duration, cancellationToken: ct);
        arming.Moved.ShouldBeTrue("the clock moved as the camera armed its exposure");

        clock.Advance(start + duration - clock.GetUtcNow());

        (await camera.GetImageReadyAsync(ct)).ShouldBeTrue("the exposure ended at the start it reported plus its duration");
        (await camera.GetCameraStateAsync(ct)).ShouldBe(CameraState.Idle);
        camera.LastExposureDuration.ShouldBe(duration);
        var image = (await ((ICameraDriver)camera).GetImageAsync(ct)).ShouldNotBeNull();
        image.Release();
    }

    /// <summary>
    /// A picture belongs to the exposure that took it. The fake renders its picture as an exposure ends, which takes
    /// milliseconds, and it read idle through all of them: a live view stopped in that time aborted (nothing to abort, the
    /// camera said), the loop started in its place found the camera idle and exposed, and the old exposure's picture landed
    /// in the new one. The loop read it as its first frame, 7 ms into a 100 ms exposure, went to start the next and met its
    /// own exposure still under way, which ended the live view for good (<c>NodeGuidingTests</c>, #2525).
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AnAbortWhileThePictureIsRenderedGivesTheCameraBackIdleAndThePictureLandsNowhere()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 1, 1, 14, 0, 0, TimeSpan.Zero));
        var render = new RenderHeldAtItsLogLine();
        var camera = new FakeCameraDriver(new FakeDevice(DeviceType.Camera, 1),
            new FakeExternal(output, clock).BuildServiceProvider(render, LogLevel.Debug));
        await camera.ConnectAsync(ct);

        var first = TimeSpan.FromMilliseconds(100);
        var second = TimeSpan.FromSeconds(10);
        await camera.StartExposureAsync(first, cancellationToken: ct);

        // The first exposure ends on another thread, as its timer's callback does, and its render stops half way.
        var ending = Task.Run(() => clock.Advance(first), ct);
        try
        {
            await render.Reached.WaitAsync(ct);

            // The consumer that had the camera aborts as it goes (RapidExposureFramesAsync), and the one that takes it over
            // asks whether the camera is busy before its first exposure (WaitForCameraIdleAsync).
            await camera.AbortExposureAsync(ct);
            (await camera.GetCameraStateAsync(ct)).ShouldBe(CameraState.Idle, "an abort gives the camera back idle");
            await camera.StartExposureAsync(second, cancellationToken: ct);
        }
        finally
        {
            render.Release();
            await ending;
        }

        (await camera.GetImageReadyAsync(ct)).ShouldBeFalse("the aborted exposure's picture landed in the one started after it");
        (await camera.GetCameraStateAsync(ct)).ShouldBe(CameraState.Exposing);

        clock.Advance(second);

        (await camera.GetImageReadyAsync(ct)).ShouldBeTrue("the second exposure ends with a picture of its own");
        camera.LastExposureDuration.ShouldBe(second);
        var image = (await ((ICameraDriver)camera).GetImageAsync(ct)).ShouldNotBeNull();
        image.Release();
    }

    /// <summary>
    /// The same time seen by a consumer that only asks: the camera is busy (downloading) until its picture is in place, so
    /// an idle camera has its picture, and an exposure asked for meanwhile is refused as a busy camera refuses it.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ACameraIsBusyUntilItsPictureIsInPlace()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProviderWrapper(new DateTimeOffset(2026, 1, 1, 14, 0, 0, TimeSpan.Zero));
        var render = new RenderHeldAtItsLogLine();
        var camera = new FakeCameraDriver(new FakeDevice(DeviceType.Camera, 1),
            new FakeExternal(output, clock).BuildServiceProvider(render, LogLevel.Debug));
        await camera.ConnectAsync(ct);

        var duration = TimeSpan.FromMilliseconds(100);
        await camera.StartExposureAsync(duration, cancellationToken: ct);

        var ending = Task.Run(() => clock.Advance(duration), ct);
        try
        {
            await render.Reached.WaitAsync(ct);

            (await camera.GetCameraStateAsync(ct)).ShouldBe(CameraState.Download, "the camera read idle before its picture was in place");
            (await camera.GetImageReadyAsync(ct)).ShouldBeFalse();
            await Should.ThrowAsync<InvalidOperationException>(async () => await camera.StartExposureAsync(duration, cancellationToken: ct));
        }
        finally
        {
            render.Release();
            await ending;
        }

        (await camera.GetCameraStateAsync(ct)).ShouldBe(CameraState.Idle);
        (await camera.GetImageReadyAsync(ct)).ShouldBeTrue("the exposure's own picture is in place once the camera reads idle");
        camera.LastExposureDuration.ShouldBe(duration);
        var image = (await ((ICameraDriver)camera).GetImageAsync(ct)).ShouldNotBeNull();
        image.Release();
    }

    /// <summary>
    /// A logger that stops the camera's first render at the line it logs half way through ("FakeCamera synth", written once
    /// the exposure has ended and before its picture is stored), so a test stands inside the time a render takes. Later
    /// renders are not held.
    /// </summary>
    private sealed class RenderHeldAtItsLogLine : ILoggerProvider
    {
        private readonly TaskCompletionSource _reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _released = new ManualResetEventSlim();
        private int _held;

        /// <summary>Completes once a render stands at its line.</summary>
        public Task Reached => _reached.Task;

        /// <summary>Lets the held render go on.</summary>
        public void Release() => _released.Set();

        public ILogger CreateLogger(string categoryName) => new HoldingLogger(this);

        // The event is left to the collector: a render may still be on its way out of the wait when a test ends.
        public void Dispose() => _released.Set();

        private void HoldTheFirst()
        {
            if (Interlocked.Exchange(ref _held, 1) == 0)
            {
                _reached.TrySetResult();
                _released.Wait();
            }
        }

        private sealed class HoldingLogger(RenderHeldAtItsLogLine owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (formatter(state, exception).StartsWith("FakeCamera synth", StringComparison.Ordinal))
                {
                    owner.HoldTheFirst();
                }
            }
        }
    }

    /// <summary>
    /// The test's clock, moved once by <see cref="MoveBy"/> the moment a timer is armed with a due time: between the camera
    /// reading its start and its timer taking the due time, as a pump on another thread can.
    /// </summary>
    private sealed class ClockThatMovesAsATimerIsArmed(FakeTimeProviderWrapper clock) : ITimeProvider
    {
        public TimeSpan MoveBy { get; set; }

        public bool Moved { get; private set; }

        public DateTimeOffset GetUtcNow() => clock.GetUtcNow();

        public long GetTimestamp() => clock.GetTimestamp();

        public long TimestampFrequency => clock.TimestampFrequency;

        public TimeProvider System => clock.System;

        public ValueTask SleepAsync(TimeSpan duration, CancellationToken cancellationToken = default) => clock.SleepAsync(duration, cancellationToken);

        public ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => new MovingTimer(this, clock.CreateTimer(callback, state, dueTime, period));

        private void MoveOnce()
        {
            if (MoveBy > TimeSpan.Zero && !Moved)
            {
                Moved = true;
                clock.Advance(MoveBy);
            }
        }

        private sealed class MovingTimer(ClockThatMovesAsATimerIsArmed owner, ITimer inner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    owner.MoveOnce();
                }

                return inner.Change(dueTime, period);
            }

            public void Dispose() => inner.Dispose();

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }
}

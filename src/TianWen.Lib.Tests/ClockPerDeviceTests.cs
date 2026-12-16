using System;
using System.Collections.Specialized;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The pump waits for a device that woke and has not done its work (#2330). What it did to a guide calibration is
/// <c>GuiderCalibrationOnFakeGuideCameraTests</c>; here is the rule alone, with nothing timed by the wall clock.
/// </summary>
public class ClockPerDeviceTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Start = new DateTimeOffset(2025, 6, 15, 22, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Pulse = TimeSpan.FromMilliseconds(750);

    private static FakeDevice SkyWatcher(int id) => new FakeDevice(DeviceType.Mount, id, new NameValueCollection
    {
        { "port", "SkyWatcher" },
        { "latitude", "48.2" },
        { "longitude", "16.3" },
    });

    /// <summary>
    /// A pulse of 750 ms is held for 750 ms, however long the thread that sends its stop is held up: the caller is parked
    /// on the clock all the while, which is what used to make the pump move on.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task TheClockStandsStillWhileADeviceThatWokeOwesItsStop()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProviderWrapper(Start) { ExternalTimePump = true };
        var device = new DeviceClock(time, wakesLate: TimeSpan.Zero);
        var threadRuns = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = 1;
        var stoppedAt = DateTimeOffset.MinValue;

        var pulse = Task.Run(async () =>
        {
            await device.SleepAsync(Pulse, ct);
            await threadRuns.Task;
            stoppedAt = time.GetUtcNow();
            Interlocked.Decrement(ref inFlight);
        }, ct);
        var caller = Task.Run(async () =>
        {
            while (Volatile.Read(ref inFlight) > 0)
            {
                await time.SleepAsync(TimeSpan.FromMilliseconds(50), ct);
            }
        }, ct);

        var askedWhileOwed = 0;
        await time.PumpUntilCompletedAsync(Task.WhenAll(pulse, caller), TimeSpan.FromMinutes(1), clockHeld: () =>
        {
            var held = Volatile.Read(ref inFlight) > device.Asleep;
            // The thread gets its processor back once the pump has asked many times over, never after a wait of its own.
            if (held && time.GetUtcNow() >= Start + Pulse && ++askedWhileOwed == 200)
            {
                threadRuns.TrySetResult();
            }
            return held;
        }, finestStep: TimeSpan.FromMilliseconds(50), cancellationToken: ct); // the default, 100 ms, steps over the pulse's end

        (stoppedAt - Start).TotalMilliseconds.ShouldBe(Pulse.TotalMilliseconds);
        askedWhileOwed.ShouldBeGreaterThanOrEqualTo(200);
    }

    /// <summary>A sleep whose time is up is over, although its thread has not run: the moment the pump must not miss.</summary>
    [Fact(Timeout = 30_000)]
    public async Task ASleepIsOverWhenTheClockReachesItNotWhenItReturns()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProviderWrapper(Start) { ExternalTimePump = true };
        var device = new DeviceClock(time, wakesLate: TimeSpan.Zero);

        var sleep = device.SleepAsync(Pulse, ct);
        device.Asleep.ShouldBe(1);
        time.Advance(Pulse - TimeSpan.FromMilliseconds(1));
        device.Asleep.ShouldBe(1);
        time.Advance(TimeSpan.FromMilliseconds(1));
        device.Asleep.ShouldBe(0);
        await sleep;
    }

    [Fact(Timeout = 30_000)]
    public async Task AHubGivesEachDeviceAClockOfItsOwnAndAMountThatSharesOneIsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProviderWrapper(Start);
        var external = new FakeExternal(output, time);
        await using var services = new ServiceCollection()
            .AddSingleton<IExternal>(external)
            .AddSingleton<ITimeProvider>(time)
            .AddLogging()
            .AddSingleton<IDeviceHub>(provider => ClockPerDevice.Hub(provider, time))
            .BuildServiceProvider();
        var hub = services.GetRequiredService<IDeviceHub>();

        var first = (IMountDriver)await hub.ConnectAsync(SkyWatcher(1), ct);
        var second = (IMountDriver)await hub.ConnectAsync(SkyWatcher(2), ct);

        first.TimeProvider.ShouldBeOfType<DeviceClock>().ShouldNotBeSameAs(second.TimeProvider);
        first.HasAPulseToAttendTo().ShouldBeFalse("no pulse is in flight");

        await using var shared = new FakeSkywatcherMountDriver(SkyWatcher(3), external.BuildServiceProvider());
        Should.Throw<InvalidOperationException>(() => shared.HasAPulseToAttendTo()).Message.ShouldContain(nameof(ClockPerDevice));
    }
}

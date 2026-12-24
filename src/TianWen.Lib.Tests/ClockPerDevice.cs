using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;

namespace TianWen.Lib.Tests;

/// <summary>
/// Gives each device a hub connects a <see cref="DeviceClock"/> of its own over the test's one fake clock, so a pump can
/// tell a mount that is waiting on the clock from one that has a command to send (#2330).
/// </summary>
/// <remarks>
/// <para>A SkyWatcher board has no "pulse for N ms": the driver starts the axis, sleeps the pulse's length on the clock
/// and sends the stop. A pump sees only that something is parked, and the pulse's caller parks a wait of its own. So
/// where the driver's thread was held up between the end of its sleep and the stop, the pump moved the clock on for the
/// caller, and the axis ran for all of that fake time: 40 ms of a busy machine became several pulse lengths, and a
/// calibration lost its star. On a real mount the same delay is 40 ms of motion, so it is the test's clock that is
/// wrong, not the driver.</para>
/// <para>A driver asks for its clock once, as it is made, which is what makes one clock for each device possible. So does a
/// session, which can be given one the same way (<see cref="SessionTestContext.RunClock"/>).</para>
/// </remarks>
/// <param name="next">The clock for whoever asks next.</param>
internal sealed class ClockPerDevice(IServiceProvider inner, Func<DeviceClock> next) : IKeyedServiceProvider
{
    /// <param name="wakesLate">Real time every device's thread is held up as each of its sleeps ends: a busy machine, on demand.</param>
    public ClockPerDevice(IServiceProvider inner, FakeTimeProviderWrapper clock, TimeSpan wakesLate = default)
        : this(inner, () => new DeviceClock(clock, wakesLate))
    {
    }

    public object? GetService(Type serviceType)
        => serviceType == typeof(ITimeProvider) ? next() : inner.GetService(serviceType);

    // The hub makes a device from its URI with a keyed lookup, so this answers those as the provider it stands before does.
    public object? GetKeyedService(Type serviceType, object? serviceKey)
        => Keyed(serviceType).GetKeyedService(serviceType, serviceKey);

    public object GetRequiredKeyedService(Type serviceType, object? serviceKey)
        => Keyed(serviceType).GetRequiredKeyedService(serviceType, serviceKey);

    private IKeyedServiceProvider Keyed(Type asked) => inner as IKeyedServiceProvider
        ?? throw new InvalidOperationException($"{asked.Name} was asked for by key, and the provider behind this one takes no keys.");

    /// <summary>The hub of a rig whose devices each have their own clock. For <c>AddSingleton&lt;IDeviceHub&gt;</c>.</summary>
    public static DeviceHub Hub(IServiceProvider services, FakeTimeProviderWrapper clock, TimeSpan wakesLate = default)
        => new DeviceHub(new ClockPerDevice(services, clock, wakesLate), services.GetRequiredService<ILogger<DeviceHub>>());

    /// <summary>The hub of a rig whose devices share <paramref name="clock"/> with the run that waits for them (<see cref="SessionTestContext.RunClock"/>).</summary>
    public static DeviceHub Hub(IServiceProvider services, DeviceClock clock)
        => new DeviceHub(new ClockPerDevice(services, () => clock), services.GetRequiredService<ILogger<DeviceHub>>());
}

/// <summary>One device's view of the test's clock: the same time, and a count of the device's own sleeps that are not over.</summary>
internal sealed class DeviceClock(FakeTimeProviderWrapper clock, TimeSpan wakesLate) : ITimeProvider
{
    private readonly ConcurrentDictionary<long, (long Until, TimeSpan Duration)> _sleeps = [];
    private long _nextSleep;

    /// <summary>
    /// How many of this device's sleeps the clock has not reached yet. Told by the clock and not by which sleeps have
    /// returned: one whose time is up counts as awake although its thread has not run, and that is the moment a pump must
    /// not miss.
    /// </summary>
    public int Asleep => AsleepButFor(Timeout.InfiniteTimeSpan);

    /// <summary>
    /// As <see cref="Asleep"/>, leaving out the sleeps of <paramref name="duration"/>: those of a poller that sleeps beside whoever a pump waits for, on the same
    /// clock, as a run's guide poll does while its guider calibrates.
    /// </summary>
    public int AsleepButFor(TimeSpan duration)
    {
        var now = clock.GetUtcNow().UtcTicks;
        return _sleeps.Values.Count(sleep => sleep.Until > now && sleep.Duration != duration);
    }

    /// <summary>
    /// Called with the sleep's length on the sleeper's own thread as it goes to sleep, before the clock can move on for it: whoever sleeps on this clock, so more
    /// than one thread where a poller sleeps beside a run. What a run says it waits for is noted here, however late a
    /// busy machine is with it: a look between two steps of the clock comes when the pump gets to it, and a short wait can begin and end between two (#2927).
    /// </summary>
    public Func<TimeSpan, ValueTask>? OnSleep { get; set; }

    public async ValueTask SleepAsync(TimeSpan duration, CancellationToken cancellationToken = default)
    {
        if (OnSleep is { } onSleep)
        {
            await onSleep(duration);
        }

        var id = Interlocked.Increment(ref _nextSleep);
        void Park(long until) => _sleeps[id] = (until, duration);
        try
        {
            // The instant counted is the park's own, told once the park is one the pump steps to: a read of the clock here
            // would be one the pump can advance past before the park is made, and the sleep would count as over while it is
            // still parked (#2330).
            await clock.SleepAsync(duration, cancellationToken, parked: Park);

            if (wakesLate > TimeSpan.Zero)
            {
                await Task.Delay(wakesLate, cancellationToken);
            }
        }
        finally
        {
            _sleeps.TryRemove(id, out _);
        }
    }

    public DateTimeOffset GetUtcNow() => clock.GetUtcNow();
    public long GetTimestamp() => clock.GetTimestamp();
    public long TimestampFrequency => clock.TimestampFrequency;
    public ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => clock.CreateTimer(callback, state, dueTime, period);
    public TimeProvider System => clock.System;
}

internal static class PulseOnAPumpedClock
{
    extension(IMountDriver mount)
    {
        /// <summary>
        /// Whether the mount has a guide pulse in flight that is not waiting on the clock: one still being commanded, or
        /// one whose time is up and whose stop the board has not acknowledged. The clock must not move while this holds,
        /// or the axis runs on for it: a pump's <c>clockHeld</c>.
        /// </summary>
        public bool HasAPulseToAttendTo() => mount switch
        {
            FakeSkywatcherMountDriver { TimeProvider: DeviceClock own } skywatcher => skywatcher.PulsesInFlight > own.Asleep,
            FakeSkywatcherMountDriver => throw new InvalidOperationException(
                $"This mount shares the test's clock, so nothing can tell its sleep from its caller's. Connect it through {nameof(ClockPerDevice)}.{nameof(ClockPerDevice.Hub)}."),
            _ => throw new ArgumentException($"{mount.GetType().Name} does not time its guide pulses on the clock, so no pump needs to wait for it.", nameof(mount)),
        };
    }
}

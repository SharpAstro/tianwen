using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Devices;
using Xunit;

namespace TianWen.Lib.Tests.Simulators;

internal static class SimulatorTestHelpers
{
    /// <summary>
    /// Polls <paramref name="condition"/> until it returns true or <paramref name="timeout"/> elapses,
    /// sleeping between polls. The wait goes through <see cref="ITimeProvider"/> (not raw
    /// <c>Task.Delay</c>/<c>Stopwatch</c>) to satisfy the project's "no raw Task.Delay" rule -- but the
    /// caller passes a real System-backed provider (<see cref="SystemTimeProvider.Instance"/>), NOT a
    /// fake one: the simulator runs in real wall-clock time over HTTP/COM, so a fake clock's
    /// auto-advancing <c>SleepAsync</c> would busy-spin instead of actually waiting.
    /// </summary>
    public static async Task<bool> WaitAsync(ITimeProvider timeProvider, Func<Task<bool>> condition, TimeSpan timeout, CancellationToken ct)
    {
        var start = timeProvider.GetTimestamp();
        while (timeProvider.GetElapsedTime(start) < timeout)
        {
            if (await condition()) return true;
            await timeProvider.SleepAsync(TimeSpan.FromMilliseconds(200), ct);
        }
        return await condition();
    }

    /// <summary>
    /// Asks a connected device everything a status read asks its type for. A read that fails faults (<c>docs/architecture/driver-resilience.md</c>), so a healthy
    /// device has to answer them all; and what a connect finds missing is not asked for again, so it must have found all that the simulator has.
    /// </summary>
    /// <param name="without">The members the simulator does without as it is set up. Any other one that is missing was lost on the way from it to us.</param>
    public static async Task AskEveryStatusReadAsync(DeviceType type, IDeviceDriver driver, string[] without, ITestOutputHelper output, CancellationToken ct)
    {
        List<string> failed = [], missing = [];
        foreach (var read in DeviceStatusReads.ByType[type])
        {
            object? answer = null;
            var failure = await Record.ExceptionAsync(async () => answer = await read.AskAsync(driver, ct));
            output.WriteLine($"{type} {read.Member}: {failure?.Message ?? answer ?? "nothing"}");
            if (failure is not null && Equals(failure.GetType(), read.WhereNotConnected))
            {
                // A driver that refuses to be asked for what its device has not has answered as well.
                missing.Add(read.Member);
            }
            else if (failure is not null)
            {
                failed.Add($"{read.Member}: {failure.GetType().Name}, {failure.Message}");
            }
            else if ((read.WhereMissing is null or double.NaN or int.MinValue or short.MinValue) && Equals(answer, read.WhereMissing))
            {
                missing.Add(read.Member);
            }
        }

        failed.ShouldBeEmpty();
        missing.Except(without).ShouldBeEmpty();
    }

    /// <summary>
    /// Sends a connected mount to a target as a run does, which converts it by the mount's own clock and site, and waits until it is there.
    /// </summary>
    public static async Task GoToATargetAsync(IMountDriver mount, ITestOutputHelper output, CancellationToken ct)
    {
        // Tracking cannot be enabled while parked; unpark first if the sim starts parked.
        if (mount.CanUnpark && await mount.AtParkAsync(ct))
        {
            await mount.UnparkAsync(ct);
        }
        (await mount.EnsureTrackingAsync(cancellationToken: ct)).ShouldBeTrue();

        // An hour before the meridian and well up, whatever the time of day.
        var target = new Target(CoordinateUtils.ConditionRA(await mount.GetSiderealTimeAsync(ct) + 1), 40, "Well up in the east", null);
        var slew = await mount.BeginSlewToTargetAsync(target, cancellationToken: ct);
        slew.PostCondition.ShouldBe(SlewPostCondition.Slewing);
        (await mount.WaitForSlewCompleteAsync(ct)).ShouldBeTrue();

        var (ra, dec) = (await mount.GetRaDecJ2000Async(ct)).ShouldNotBeNull();
        output.WriteLine($"Sent to RA {target.RA:0.0000} h, Dec {target.Dec:0.000}, and stands at RA {ra:0.0000} h, Dec {dec:0.000} (J2000)");
        ra.ShouldBe(target.RA, 0.02);
        dec.ShouldBe(target.Dec, 0.2);
    }
}

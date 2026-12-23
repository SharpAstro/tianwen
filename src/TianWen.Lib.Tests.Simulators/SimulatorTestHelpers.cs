using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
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
    public static async Task AskEveryStatusReadAsync(DeviceType type, IDeviceDriver driver, ITestOutputHelper output, CancellationToken ct)
    {
        List<string> failed = [], missing = [];
        foreach (var read in DeviceStatusReads.ByType[type])
        {
            object? answer = null;
            var failure = await Record.ExceptionAsync(async () => answer = await read.AskAsync(driver, ct));
            output.WriteLine($"{type} {read.Member}: {failure?.Message ?? answer ?? "nothing"}");
            if (failure is not null)
            {
                failed.Add($"{read.Member}: {failure.GetType().Name}, {failure.Message}");
            }
            else if ((read.WhereMissing is null or double.NaN or int.MinValue or short.MinValue) && Equals(answer, read.WhereMissing))
            {
                missing.Add(read.Member);
            }
        }

        failed.ShouldBeEmpty();
        missing.ShouldBeEmpty();
    }
}

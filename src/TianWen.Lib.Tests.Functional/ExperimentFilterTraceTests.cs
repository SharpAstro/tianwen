using Shouldly;
using System;
using System.Collections.Immutable;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing;
using TianWen.Lib.Tests;
using Xunit;

using System.Collections.Concurrent;
using System.Threading;
using System.Linq;

namespace TianWen.Lib.Tests.Functional;

// EXPERIMENT, not for main: the dual-plate filter test, traced. On a failure it prints the fake wheel's moves and the
// clock's live timers.
[Collection("Session")]
public class ExperimentFilterTraceWaits(ITestOutputHelper output)
{
    [Fact(Timeout = 3_000_000)]
    public Task WaitingForCallbacks() => new ExperimentFilterTrace(output).RunAsync("waiting for callbacks", waitForCallbacks: true, runs: 100);
}

internal sealed class ExperimentFilterTrace(ITestOutputHelper output)
{
    private static readonly Target HorseheadM42 = new Target(5.63, -3.67, "Horsehead+M42", null);

    // Vienna winter night: M42/Horsehead region is well-placed in December/January evenings
    // 22:00 UTC on Dec 15 = 23:00 CET, M42 is near transit from Vienna
    private static readonly DateTimeOffset WinterNight = new DateTimeOffset(2025, 12, 15, 22, 0, 0, TimeSpan.Zero);

    private const int TrueBestFocusPosition = 1000;

    public async Task RunAsync(string name, bool waitForCallbacks, int runs)
    {
        if (!OperatingSystem.IsLinux())
        {
            output.WriteLine("EXP traced: not run off Linux");
            return;
        }

        FakeTimeProviderWrapper.ExperimentWaitForCallbacks = waitForCallbacks;
        Interlocked.Exchange(ref FakeTimeProviderWrapper.ExperimentAdvancesBehindACallback, 0);
        Interlocked.Exchange(ref FakeTimeProviderWrapper.ExperimentCallbackWaitsRunOut, 0);
        Interlocked.Exchange(ref FakeTimeProviderWrapper.ExperimentLongestCallbackTicks, 0);
        Interlocked.Exchange(ref FakeTimeProviderWrapper.ExperimentCallbackWaits, 0);
        Interlocked.Exchange(ref FakeTimeProviderWrapper.ExperimentCallbackWaitTicks, 0);
        Interlocked.Exchange(ref FakeTimeProviderWrapper.ExperimentLongestCallbackWaitTicks, 0);
        FakeTimeProviderWrapper.ExperimentRunOuts.Clear();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var failures = 0;
        var done = 0;
        var runTimes = new System.Collections.Generic.List<double>();
        try
        {
        for (var i = 0; i < runs && System.Diagnostics.Stopwatch.GetElapsedTime(started) < TimeSpan.FromMinutes(8); i++)
        {
            done++;
            var runStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var trace = new ConcurrentQueue<string>();
            FakePositionBasedDriver.ExperimentTrace = trace;
            string? timers = null;
            try
            {
                await RunOnceAsync(t => timers = t);
            }
            catch (Exception ex)
            {
                failures++;
                Report($"EXP traced run {i}: {ex.GetType().Name}: {ex.Message}");
                Report($"EXP   live timers at the failure: {timers}");
                var lines = trace.ToArray();
                Report($"EXP   wheel trace, {lines.Length} lines; the first 40 and the last 40:");
                foreach (var line in lines.Take(40)) Report("EXP     " + line);
                if (lines.Length > 80) Report("EXP     ...");
                foreach (var line in lines.Skip(Math.Max(40, lines.Length - 40))) Report("EXP     " + line);
            }
            finally
            {
                FakePositionBasedDriver.ExperimentTrace = null;
                runTimes.Add(System.Diagnostics.Stopwatch.GetElapsedTime(runStarted).TotalSeconds);
            }
        }

        }
        finally
        {
            FakeTimeProviderWrapper.ExperimentWaitForCallbacks = false;
        }

        runTimes.Sort();
        Report($"EXP run times (s): min {runTimes.FirstOrDefault():F2}, median {(runTimes.Count == 0 ? 0 : runTimes[runTimes.Count / 2]):F2}, max {runTimes.LastOrDefault():F2}; "
            + $"callback waits {Interlocked.Read(ref FakeTimeProviderWrapper.ExperimentCallbackWaits)}, "
            + $"waited {TimeSpan.FromTicks(Interlocked.Read(ref FakeTimeProviderWrapper.ExperimentCallbackWaitTicks)).TotalSeconds:F1} s in all, "
            + $"longest {TimeSpan.FromTicks(Interlocked.Read(ref FakeTimeProviderWrapper.ExperimentLongestCallbackWaitTicks)).TotalMilliseconds:F1} ms");
        foreach (var runOut in FakeTimeProviderWrapper.ExperimentRunOuts) Report("EXP   " + runOut);
        Report($"EXP traced dual-plate filter, {name}: {failures}/{done} failed (of {runs} asked) in {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds:F0} s; "
            + $"advances asked for while a callback ran on another thread: {Interlocked.Read(ref FakeTimeProviderWrapper.ExperimentAdvancesBehindACallback)}; "
            + $"waits for callbacks that ran out (5 s): {Interlocked.Read(ref FakeTimeProviderWrapper.ExperimentCallbackWaitsRunOut)}; "
            + $"longest callback: {TimeSpan.FromTicks(Interlocked.Read(ref FakeTimeProviderWrapper.ExperimentLongestCallbackTicks)).TotalMilliseconds:F1} ms "
            + $"({FakeTimeProviderWrapper.ExperimentLongestCallbackName})");
    }

    private void Report(string line)
    {
        output.WriteLine(line);
        System.Console.WriteLine(line);
    }

    private static async Task RunOnceAsync(Action<string> onFailure)
    {
        var ct = TestContext.Current.CancellationToken;

        // Use uniform 30s sub-exposures so tick GCD = 30s and the fake camera can produce images each tick
        var filterPlan = ImmutableArray.Create(
            new FilterExposure(1, TimeSpan.FromSeconds(30), Count: 2), // SII
            new FilterExposure(2, TimeSpan.FromSeconds(30), Count: 2), // R
            new FilterExposure(0, TimeSpan.FromSeconds(30), Count: 2)  // L (top)
        );

        var observations = new[]
        {
            new ScheduledObservation(
                HorseheadM42,
                WinterNight,
                TimeSpan.FromMinutes(5),
                AcrossMeridian: false,
                FilterPlan: filterPlan,
                Gain: 0,
                Offset: 0
            )
        };

        var config = SessionTestHelper.DefaultConfiguration with { MinHeightAboveHorizon = 10 };
        await using var ctx = await SessionTestHelper.CreateDualOTASessionAsync(new SilentOutput(), configuration: config, observations: observations, now: WinterNight, cancellationToken: ct);

        // Set up both cameras at best focus so they produce synthetic star images
        ctx.OSCCamera.TrueBestFocus = TrueBestFocusPosition;
        ctx.OSCCamera.FocusPosition = TrueBestFocusPosition;
        ctx.MonoCamera.TrueBestFocus = TrueBestFocusPosition;
        ctx.MonoCamera.FocusPosition = TrueBestFocusPosition;

        // Move both focusers to best focus
        await ctx.OSCFocuser.BeginMoveAsync(TrueBestFocusPosition, ct);
        await ctx.MonoFocuser.BeginMoveAsync(TrueBestFocusPosition, ct);
        while (await ctx.OSCFocuser.GetIsMovingAsync(ct) || await ctx.MonoFocuser.GetIsMovingAsync(ct))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), ct);
        }

        ctx.Session.AdvanceObservationForTest();

        // Slew mount from home position to the target
        IMountDriver mount = ctx.Mount;
        var target = ctx.Session.ActiveObservation!.Target;
        await mount.BeginSlewRaDecAsync(target.RA, target.Dec, ct);
        while (await mount.IsSlewingAsync(ct))
        {
            await ctx.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), ct);
        }

        // Enable tracking and start guiding (required by imaging loop)
        await mount.EnsureTrackingAsync(cancellationToken: ct);
        var guider = (FakeGuider)ctx.Session.Setup.Guider.Driver;
        await guider.GuideAsync(0.3, 3, 30, ct);
        await ctx.TimeProvider.SleepAsync(TimeSpan.FromSeconds(4), ct);

        var observation = ctx.Session.ActiveObservation!;
        var hourAngle = await mount.GetHourAngleAsync(ct);
        ctx.TimeProvider.ExternalTimePump = true;
        var loopTask = ctx.Track(Task.Run(async () => await ctx.Session.ImagingLoopAsync(observation, hourAngle, cancellationToken: ctx.Token), ctx.Token));

        await ctx.TimeProvider.PumpUntilCompletedAsync(loopTask, TimeSpan.FromHours(4),
            progress: () => ctx.Session.ImagingLoopTicks, cancellationToken: ct);

        if (loopTask.IsFaulted) onFailure(ctx.TimeProvider.DescribeLiveTimers());
        loopTask.IsCompleted.ShouldBeTrue("imaging loop should complete within timeout");
        await loopTask;

        ctx.Session.TotalFramesWritten.ShouldBeGreaterThan(0, "should have written frames from both cameras");

    }
}

internal sealed class SilentOutput : ITestOutputHelper
{
    public string Output => "";
    public void Write(string message) { }
    public void Write(string format, params object?[] args) { }
    public void WriteLine(string message) { }
    public void WriteLine(string format, params object?[] args) { }
}

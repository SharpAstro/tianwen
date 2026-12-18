using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TianWen.Lib.Tests;
using Xunit;

namespace TianWen.Lib.Tests.Functional;

// EXPERIMENT, not for main: runs the three session tests that failed on the test clock since the pump's dwell skip,
// many times, with the skip on and off, on Linux only, and prints each failure whole. Pass or fail, the counts are in
// the output ("EXP ... failed"); the test itself never fails.

internal sealed class SilentOutput : ITestOutputHelper
{
    public string Output => "";
    public void Write(string message) { }
    public void Write(string format, params object?[] args) { }
    public void WriteLine(string message) { }
    public void WriteLine(string format, params object?[] args) { }
}

internal static class Experiment
{
    public static async Task RepeatAsync(ITestOutputHelper output, string name, bool skip, int runs, Func<Task> run)
    {
        if (!OperatingSystem.IsLinux())
        {
            output.WriteLine($"EXP {name} skip={skip}: not run off Linux");
            return;
        }

        FakeTimeProviderWrapper.ExperimentSkipDwells = skip;
        var failures = new List<string>();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            for (var i = 0; i < runs; i++)
            {
                try
                {
                    await run();
                }
                catch (Exception ex)
                {
                    failures.Add($"run {i}: {string.Join("\n      ", ex.ToString().Split('\n').Take(40))}");
                }
            }
        }
        finally
        {
            FakeTimeProviderWrapper.ExperimentSkipDwells = true;
        }

        var took = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        output.WriteLine($"EXP {name} skip={skip}: {failures.Count}/{runs} failed in {took.TotalSeconds:F0} s");
        System.Console.WriteLine($"EXP {name} skip={skip}: {failures.Count}/{runs} failed in {took.TotalSeconds:F0} s");
        foreach (var failure in failures)
        {
            output.WriteLine("EXP   " + failure);
            System.Console.WriteLine("EXP   " + failure);
        }
    }
}

[Collection("Session")]
public class ExperimentFilterClockDeath(ITestOutputHelper output)
{
    [Theory(Timeout = 3_000_000)]
    [InlineData(true, 100)]
    [InlineData(false, 30)]
    public Task DualPlateFilterTest(bool skip, int runs) => Experiment.RepeatAsync(output, "dual-plate filter", skip, runs,
        () => new SessionFilterTests(new SilentOutput()).GivenDualPlateWithFilterWheelWhenImagingThenBothCamerasProduceFrames());
}

[Collection("Session")]
public class ExperimentAltitudeClockDeath(ITestOutputHelper output)
{
    [Theory(Timeout = 3_000_000)]
    [InlineData(true, 60)]
    [InlineData(false, 15)]
    public Task HighAltitudeTest(bool skip, int runs) => Experiment.RepeatAsync(output, "high altitude 30 s", skip, runs,
        () => new SessionImagingTests(new SilentOutput()).GivenHighAltitudeTargetWhenImagingLoopThenHighUtilization(30, 0.75));
}

[Collection("Session")]
public class ExperimentMeridianClockDeath(ITestOutputHelper output)
{
    [Theory(Timeout = 3_000_000)]
    [InlineData(true, 30)]
    [InlineData(false, 8)]
    public Task SkywatcherMeridianTest(bool skip, int runs) => Experiment.RepeatAsync(output, "skywatcher meridian", skip, runs,
        () => new SessionObservationLoopTests(new SilentOutput()).GivenSkywatcherWithLimitsWhenTargetCrossesMeridianThenItFlipsAndTheLimitStaysClear());
}

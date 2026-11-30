using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The integration's ticks reach the stack's listener as the strategy reports them, in order and before the run moves on.
/// </summary>
/// <remarks>
/// The pipeline passed them on through <see cref="Progress{T}"/>, which posts each to the thread pool; the integration's own
/// parallel loops held the pool, so on DE1 none of them arrived while it ran and the strip stood on the last registration line
/// for 31.2 s of a 135 light stack (StackPhaseTimingProbe). <see cref="StackingPipeline.IntegrationTicks"/> passes them on inline.
/// </remarks>
[Collection("Imaging")]
public class StackingIntegrationTicksTests(ITestOutputHelper output)
{
    [Fact]
    public void AStrategysTickReachesTheListenerBeforeItsReportReturnsOnTheSameThread()
    {
        var heard = new List<(StackingProgress Tick, int Thread)>();
        var ticks = StackingPipeline.IntegrationTicks(
            new SynchronousProgress<StackingProgress>(t => heard.Add((t, Environment.CurrentManagedThreadId))), "M_31").ShouldNotBeNull();

        var said = new IntegrationProgress(IntegrationPhase.LoadingFrames, 3, 135, TimeSpan.FromSeconds(2));
        ticks.Report(said);

        heard.Count.ShouldBe(1, "the tick is passed on inside Report, not posted for later");
        var (tick, thread) = heard[0];
        thread.ShouldBe(Environment.CurrentManagedThreadId, "on the strategy's own thread");
        tick.Phase.ShouldBe(StackingPhase.Integrating);
        tick.GroupSlug.ShouldBe("M_31");
        (tick.CompletedItems, tick.TotalItems).ShouldBe((3, 135));
        tick.Integration.ShouldBe(said);
    }

    [Fact]
    public void NobodyListeningGivesTheStrategyNoListener()
        => StackingPipeline.IntegrationTicks(null, "M_31").ShouldBeNull();

    [Fact]
    public async Task AStackTicksOncePerFrameItIntegratesBetweenRegisteringAndPostProcessing()
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempStackingWorkspace();
        var darksDir = Path.Combine(workspace.RootDir, "DARK");
        Directory.CreateDirectory(darksDir);
        RgbBayerSyntheticFixture.WriteSyntheticLights(workspace.LightsDir);
        RgbBayerSyntheticFixture.WriteSyntheticDarks(darksDir);

        var heard = new ConcurrentQueue<StackingProgress>();
        var finished = 0;
        var lateTicks = 0;
        var pipeline = new StackingPipeline(
            new StackingOptions(DataRoot: workspace.RootDir, OutputDir: workspace.OutputDir, ForcedStrategy: IntegrationStrategyKind.InRamAllFrames),
            new XunitLogger(output), catalogDb: null,
            progress: new SynchronousProgress<StackingProgress>(t =>
            {
                if (Volatile.Read(ref finished) != 0)
                {
                    Interlocked.Increment(ref lateTicks);
                }

                heard.Enqueue(t);
            }));
        var results = new List<GroupResult>();
        await foreach (var r in pipeline.RunAsync(ct))
        {
            results.Add(r);
        }

        Volatile.Write(ref finished, 1);
        lateTicks.ShouldBe(0, "no tick comes after the run");
        results.Count.ShouldBe(1);
        results[0].SkipReason.ShouldBeEmpty();
        var matched = results[0].FramesMatched;

        var all = heard.ToList();
        var loads = all.Select((t, at) => (t, at))
            .Where(static x => x.t.Integration is { Phase: IntegrationPhase.LoadingFrames }).ToList();
        loads.Select(static x => x.t.CompletedItems).ShouldBe(Enumerable.Range(1, matched), "a tick per frame integrated, counting up, in order");
        loads.ShouldAllBe(x => x.t.TotalItems == matched);

        var lastRegistering = all.FindLastIndex(static t => t.Phase == StackingPhase.Registering);
        var firstPostProcessing = all.FindIndex(static t => t.Phase == StackingPhase.PostProcessing);
        loads[0].at.ShouldBeGreaterThan(lastRegistering, "integration ticks come after registration's");
        if (firstPostProcessing >= 0)
        {
            loads[^1].at.ShouldBeLessThan(firstPostProcessing, "and all before post-processing starts");
        }
    }
}

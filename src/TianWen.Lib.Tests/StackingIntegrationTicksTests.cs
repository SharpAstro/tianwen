using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Imaging;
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

    // A frame whose every pixel differs, so the normalisation has a median to find.
    private static Image Frame(int frame, int channels, int width, int height)
    {
        var planes = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            var plane = new float[height, width];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    plane[y, x] = 0.1f + (0.001f * (((x * 7) + (y * 13) + (frame * 5) + (c * 3)) % 100));
                }
            }

            planes[c] = plane;
        }

        return new Image(planes, BitDepth.Float32, 1f, 0f, 0f, default);
    }

    // 150 rows are three strips of a channel (64, 64 and 22 rows), so three channels are nine; 1,100 rows are eighteen, more than the threads are woken for at once.
    [Theory]
    [InlineData(150, 9)]
    [InlineData(1100, 54)]
    public void TheInRamCombineTicksAFrameMeasuredThenAStripCombinedInOrderOnItsOwnThread(int rows, int strips)
    {
        var frames = Enumerable.Range(0, 5).Select(f => Frame(f, 3, 8, rows)).ToList();
        var me = Environment.CurrentManagedThreadId;
        var heard = new List<(IntegrationPhase Phase, int Done, int Total)>();
        var threads = new List<int>();

        Integrator.Integrate(frames, new IntegrationOptions(), tick: (phase, done, total) =>
        {
            heard.Add((phase, done, total));
            threads.Add(Environment.CurrentManagedThreadId);
        });

        threads.ShouldAllBe(t => t == me, "told on the combine's own thread, so the ticks come in order");
        heard.ShouldBe(
            Enumerable.Range(1, 5).Select(d => (IntegrationPhase.Normalizing, d, 5))
                .Concat(Enumerable.Range(1, strips).Select(d => (IntegrationPhase.Integrating, d, strips))),
            "a tick a frame measured, then a tick a strip combined, every frame measured before the first strip");
    }

    [Theory]
    [InlineData(150, 9)]
    [InlineData(1100, 54)]
    public void TheStreamingCombineTicksAStripeCombinedInOrderOnItsOwnThread(int rows, int strips)
    {
        var staged = Enumerable.Range(0, 5).Select(f => Frame(f, 3, 8, rows))
            .Select(static i => new StagedAlignedFrame(StreamingFrameReader.InMemoryOnly(i), i.ImageMeta, i.MaxValue, i.Pedestal, null, null))
            .ToList();
        try
        {
            var me = Environment.CurrentManagedThreadId;
            var heard = new List<(IntegrationPhase Phase, int Done, int Total)>();
            var threads = new List<int>();

            StreamingIntegrator.Integrate(staged, new IntegrationOptions(ApplyNormalization: false), tick: (phase, done, total) =>
            {
                heard.Add((phase, done, total));
                threads.Add(Environment.CurrentManagedThreadId);
            });

            threads.ShouldAllBe(t => t == me, "told on the combine's own thread");
            heard.ShouldBe(Enumerable.Range(1, strips).Select(d => (IntegrationPhase.Integrating, d, strips)),
                "a tick a stripe of 64 rows combined, of each of three channels");
        }
        finally
        {
            foreach (var s in staged)
            {
                s.Dispose();
            }
        }
    }

    [Fact]
    public async Task AStackTicksPerFrameItLoadsAndMeasuresAndPerStripItCombinesBetweenRegisteringAndPostProcessing()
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

        // The dark master's combine ticks a strip at a time once its frames are read: the median of 200 bias frames of 2048 px
        // stood 5.2 s on its last read's line on DE1 (StackPhaseTimingProbe).
        var masterStrips = all.Select((t, at) => (t, at)).Where(static x => x.t is { Phase: StackingPhase.BuildingMasters, Unit: "strip" }).ToList();
        masterStrips.ShouldNotBeEmpty();
        masterStrips.Select(static x => x.t.CompletedItems).ShouldBe(Enumerable.Range(1, masterStrips[0].t.TotalItems), "a tick per strip of the dark master combined");
        var lastRead = all.FindLastIndex(static t => t.Phase == StackingPhase.BuildingMasters && t.Unit.Length == 0 && t.TotalItems > 0);
        masterStrips[0].at.ShouldBeGreaterThan(lastRead, "the combine follows the reads");

        // The combine said nothing between its first and last tick: 14.8 s of a 132 light stack on DE1 (StackPhaseTimingProbe).
        all.Where(static t => t.Integration is { Phase: IntegrationPhase.Normalizing }).Select(static t => t.CompletedItems)
            .ShouldBe(Enumerable.Range(1, matched), "then a tick per frame measured for the combine");
        var strips = all.Select((t, at) => (t, at)).Where(static x => x.t.Integration is { Phase: IntegrationPhase.Integrating }).ToList();
        strips.ShouldNotBeEmpty();
        strips.Select(static x => x.t.CompletedItems).ShouldBe(Enumerable.Range(1, strips[0].t.TotalItems), "then a tick per strip combined, up to the last");

        var lastRegistering = all.FindLastIndex(static t => t.Phase == StackingPhase.Registering);
        var firstPostProcessing = all.FindIndex(static t => t.Phase == StackingPhase.PostProcessing);
        loads[0].at.ShouldBeGreaterThan(lastRegistering, "integration ticks come after registration's");
        if (firstPostProcessing >= 0)
        {
            strips[^1].at.ShouldBeLessThan(firstPostProcessing, "and all before post-processing starts");
        }
    }
}

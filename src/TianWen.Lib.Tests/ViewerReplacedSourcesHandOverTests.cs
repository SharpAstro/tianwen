using System;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The sources a load replaces are handed from the load's pool thread to the frame thread, which disposes them in
/// <see cref="ViewerController.ReleaseCompletedTasks"/> (#2118).
/// </summary>
[Collection("Viewer")]
public class ViewerReplacedSourcesHandOverTests
{
    /// <summary>
    /// The defect itself, which only two threads at the same moment show: one hands over replaced sources, as a file load
    /// does from the pool, while the other releases them, as the frame does post-frame. A plain <c>List</c> bumps its count
    /// before it stores the element, so the walk met an empty slot and disposed null (a NullReferenceException in
    /// <c>StandaloneViewerHost.AfterFrame</c> on CI), and an add racing the walk's removal lost entries. Every source handed
    /// over is disposed exactly once, none is lost, and the frame never throws. A thread stress test, so off CI and on threads
    /// of its own (<see cref="StressTestGate"/>); both sides run a fixed count and wait for nothing but the shared start.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task SourcesHandedOverFromAnotherThreadAreAllDisposedByTheFrameThread()
    {
        StressTestGate.SkipOnCi();
        const int Handovers = 200_000;
        const int Frames = 200_000;
        var ct = TestContext.Current.CancellationToken;
        var controller = new ViewerController(new ViewerState(), Substitute.For<IDocumentCache>(), Substitute.For<IFileDialogs>(),
            Substitute.For<IPlateSolverFactory>(), new FakeTimeProviderWrapper(), new BackgroundTaskTracker(),
            NullLogger<ViewerController>.Instance);
        var source = new CountingDisposable();
        using var go = new ManualResetEventSlim();

        var load = Task.Factory.StartNew(() =>
        {
            go.Wait(ct);
            for (var i = 0; i < Handovers; i++)
            {
                controller.HandOverForDisposal(source);
            }
        }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var frame = Task.Factory.StartNew(() =>
        {
            go.Wait(ct);
            for (var i = 0; i < Frames; i++)
            {
                controller.ReleaseCompletedTasks();
            }
        }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        go.Set();
        await Task.WhenAll(load, frame);

        controller.ReleaseCompletedTasks();
        source.Disposals.ShouldBe(Handovers, "each source handed over is disposed once, none lost to the race");
    }

    /// <summary>A source handed over is disposed on the next frame's release, and only once.</summary>
    [Fact]
    public void ASourceHandedOverIsDisposedOnTheNextRelease()
    {
        var controller = new ViewerController(new ViewerState(), Substitute.For<IDocumentCache>(), Substitute.For<IFileDialogs>(),
            Substitute.For<IPlateSolverFactory>(), new FakeTimeProviderWrapper(), new BackgroundTaskTracker(),
            NullLogger<ViewerController>.Instance);
        var source = new CountingDisposable();

        controller.HandOverForDisposal(source);
        source.Disposals.ShouldBe(0, "nothing disposes it until the frame thread releases");

        controller.ReleaseCompletedTasks();
        controller.ReleaseCompletedTasks();

        source.Disposals.ShouldBe(1);
    }

    private sealed class CountingDisposable : IDisposable
    {
        private int _disposals;

        public int Disposals => Volatile.Read(ref _disposals);

        public void Dispose() => Interlocked.Increment(ref _disposals);
    }
}

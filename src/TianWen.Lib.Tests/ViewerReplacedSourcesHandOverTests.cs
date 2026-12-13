using System;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Devices;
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

    private static ViewerController NewController()
        => new(new ViewerState(), Substitute.For<IDocumentCache>(), Substitute.For<IFileDialogs>(),
            Substitute.For<IPlateSolverFactory>(), new FakeTimeProviderWrapper(), new BackgroundTaskTracker(),
            NullLogger<ViewerController>.Instance);

    private static IPreviewSource NewRaw() => Substitute.For<IPreviewSource, IDisposable>();

    private static (LiveStackPreviewSource Live, ILiveMasterSource Masters) NewLive()
    {
        var masters = Substitute.For<ILiveMasterSource>();
        return (new LiveStackPreviewSource(masters, "x.ser", SystemTimeProvider.Instance), masters);
    }

    /// <summary>
    /// The pool thread no longer decides whether a source is current (#2747): the frame thread does, when it walks the list. A
    /// source handed over that is the raw source on show at that moment is dropped from the list undisposed, and a later release
    /// does not dispose it either.
    /// </summary>
    [Fact]
    public void AHandedOverSourceThatIsTheCurrentRawSourceIsNotDisposed()
    {
        var controller = NewController();
        var raw = NewRaw();
        controller.InstallSourcesForTest(raw, null);

        controller.HandOverForDisposal((IDisposable)raw);
        controller.ReleaseCompletedTasks();
        controller.ReleaseCompletedTasks();

        ((IDisposable)raw).DidNotReceive().Dispose();
    }

    /// <summary>The same for the live source.</summary>
    [Fact]
    public void AHandedOverSourceThatIsTheCurrentLiveSourceIsNotDisposed()
    {
        var controller = NewController();
        var (live, masters) = NewLive();
        controller.InstallSourcesForTest(null, live);

        controller.HandOverForDisposal(live);
        controller.ReleaseCompletedTasks();
        controller.ReleaseCompletedTasks();

        masters.DidNotReceive().Dispose();
    }

    /// <summary>A handed-over source that is not current is disposed once, as before.</summary>
    [Fact]
    public void AHandedOverSourceThatIsNotCurrentIsDisposedOnce()
    {
        var controller = NewController();
        var stale = NewRaw();
        var (staleLive, staleMasters) = NewLive();
        controller.InstallSourcesForTest(NewRaw(), NewLive().Live);

        controller.HandOverForDisposal((IDisposable)stale);
        controller.HandOverForDisposal(staleLive);
        controller.ReleaseCompletedTasks();
        controller.ReleaseCompletedTasks();

        ((IDisposable)stale).Received(1).Dispose();
        staleMasters.Received(1).Dispose();
    }

    /// <summary>
    /// A source handed over and then made current again, as the frame thread does when it reverts an enhance, before the frame
    /// releases: it is on show again, so it is not disposed. The check runs at walk time, not at hand-over time.
    /// </summary>
    [Fact]
    public void ASourceHandedOverAndThenMadeCurrentAgainIsNotDisposed()
    {
        var controller = NewController();
        var raw = NewRaw();

        controller.HandOverForDisposal((IDisposable)raw);
        controller.InstallSourcesForTest(raw, null);
        controller.ReleaseCompletedTasks();

        ((IDisposable)raw).DidNotReceive().Dispose();
    }

    /// <summary>
    /// A source kept waiting because a decode still reads it, then made current again before the next frame: it leaves the list
    /// undisposed, though it was already drained when it became current.
    /// </summary>
    [Fact]
    public void ABusySourceMadeCurrentWhileItWaitsIsNotDisposedOnceItIdles()
    {
        var controller = NewController();
        var busy = Substitute.For<IPreviewSource, ISequencePlaybackSource, IDisposable>();
        ((ISequencePlaybackSource)busy).IsDecoding.Returns(true);

        controller.HandOverForDisposal((IDisposable)busy);
        controller.ReleaseCompletedTasks();
        ((IDisposable)busy).DidNotReceive().Dispose();

        controller.InstallSourcesForTest(busy, null);
        ((ISequencePlaybackSource)busy).IsDecoding.Returns(false);
        controller.ReleaseCompletedTasks();
        controller.ReleaseCompletedTasks();

        ((IDisposable)busy).DidNotReceive().Dispose();
    }

    /// <summary>
    /// At shutdown the current sources are disposed by their own (async) path, so a current source that is also in the list is
    /// disposed exactly once, not once by the list and once as current.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AtShutdownACurrentSourceThatWasHandedOverIsDisposedOnce()
    {
        var controller = NewController();
        var raw = NewRaw();
        var (live, masters) = NewLive();
        var stale = NewRaw();
        controller.InstallSourcesForTest(raw, live);
        controller.HandOverForDisposal((IDisposable)raw);
        controller.HandOverForDisposal(live);
        controller.HandOverForDisposal((IDisposable)stale);

        await controller.ShutdownAsync();

        ((IDisposable)raw).Received(1).Dispose();
        masters.Received(1).Dispose();
        ((IDisposable)stale).Received(1).Dispose();
    }

    private sealed class CountingDisposable : IDisposable
    {
        private int _disposals;

        public int Disposals => Volatile.Read(ref _disposals);

        public void Dispose() => Interlocked.Increment(ref _disposals);
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SharpAstro.Ser;
using Shouldly;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Unit tests for <see cref="ViewerController"/>.
/// Uses NSubstitute to mock <see cref="IDocumentCache"/>, <see cref="IFileDialogs"/>,
/// and <see cref="IPlateSolverFactory"/>.
/// </summary>
[Collection("Viewer")]
public class ViewerControllerTests
{
    private static (ViewerController Controller, ViewerState State,
        IDocumentCache Cache, IFileDialogs Dialog, IPlateSolverFactory Factory)
        CreateSut()
    {
        var state = new ViewerState();
        var cache = Substitute.For<IDocumentCache>();
        var dialog = Substitute.For<IFileDialogs>();
        var factory = Substitute.For<IPlateSolverFactory>();
        var timeProvider = new FakeTimeProviderWrapper();
        var logger = NullLogger<ViewerController>.Instance;
        var tracker = new BackgroundTaskTracker();
        var controller = new ViewerController(state, cache, dialog, factory, timeProvider, tracker, logger);
        return (controller, state, cache, dialog, factory);
    }

    // --- HandleFileRequest ---

    [Fact]
    public void HandleFileRequest_WhenNoRequestedPath_DoesNotStartLoad()
    {
        var (controller, state, cache, _, _) = CreateSut();
        state.RequestedFilePath = null;

        controller.HandleFileRequest(CancellationToken.None);

        controller.IsLoadPending.ShouldBeFalse();
        cache.DidNotReceive().GetOrLoadAsync(Arg.Any<string>(), Arg.Any<DebayerAlgorithm>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleFileRequest_WhenPathSet_LoadsDocumentAndFiresEvent()
    {
        var (controller, state, cache, _, _) = CreateSut();

        // Extract a real test FITS file so we can create a genuine AstroImageDocument
        var testFitsPath = await SharedTestData.ExtractGZippedFitsFileAsync("PlateSolveTestFile", TestContext.Current.CancellationToken);
        cache.GetOrLoadAsync(Arg.Any<string>(), Arg.Any<DebayerAlgorithm>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => AstroImageDocument.OpenAsync(testFitsPath, DebayerAlgorithm.AHD, CancellationToken.None));

        string? loadedFileName = null;
        controller.FileLoaded += name => loadedFileName = name;

        state.RequestedFilePath = "/test/image.fits";
        controller.HandleFileRequest(CancellationToken.None);
        controller.IsLoadPending.ShouldBeTrue();

        // Wait for background task to complete
        await WaitForLoadAsync(controller);

        controller.Document.ShouldNotBeNull();
        state.NeedsTextureUpdate.ShouldBeTrue();
        state.StatusMessage.ShouldBeNull();
        loadedFileName.ShouldBe("image.fits");
    }

    [Fact]
    public async Task HandleFileRequest_WhenCacheReturnsNull_SetsErrorStatus()
    {
        var (controller, state, cache, _, _) = CreateSut();
        cache.GetOrLoadAsync(Arg.Any<string>(), Arg.Any<DebayerAlgorithm>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<AstroImageDocument?>(null));

        state.RequestedFilePath = "/test/missing.fits";
        controller.HandleFileRequest(CancellationToken.None);

        await WaitForLoadAsync(controller);

        controller.Document.ShouldBeNull();
        state.StatusMessage.ShouldNotBeNull();
        state.StatusMessage.ShouldContain("Failed to open");
    }

    [Fact]
    public async Task HandleFileRequest_WhileLoadInProgress_IgnoresNewRequest()
    {
        var (controller, state, cache, _, _) = CreateSut();

        // Block the first load indefinitely, signalling when Task.Run enters GetOrLoadAsync
        var loadStarted = new SemaphoreSlim(0, 1);
        var tcs = new TaskCompletionSource<AstroImageDocument?>();
        cache.GetOrLoadAsync(Arg.Any<string>(), Arg.Any<DebayerAlgorithm>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                loadStarted.Release();
                return tcs.Task;
            });

        state.RequestedFilePath = "/test/first.fits";
        controller.HandleFileRequest(CancellationToken.None);

        // Wait for the Task.Run to actually call GetOrLoadAsync (fixes CI race)
        (await loadStarted.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).ShouldBeTrue();
        controller.IsLoadPending.ShouldBeTrue();

        // Set a new request while the first is still pending
        state.RequestedFilePath = "/test/second.fits";
        controller.HandleFileRequest(CancellationToken.None);

        // Only one call to cache (the first one)
        await cache.Received(1).GetOrLoadAsync(Arg.Any<string>(), Arg.Any<DebayerAlgorithm>(), Arg.Any<CancellationToken>());

        // Clean up: complete the pending task to avoid unobserved exceptions
        tcs.SetResult(null);
    }

    // --- HandleToolbarAction ---

    [Fact]
    public async Task HandleToolbarAction_Open_CallsFileDialog()
    {
        var (controller, state, _, dialog, _) = CreateSut();
        dialog.OpenAsync(Arg.Any<FileDialogRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new FileDialogResult())); // the user's Cancel

        controller.HandleToolbarAction(ToolbarAction.Open, reverse: false, CancellationToken.None);

        // Wait (bounded, ~5 s) for the background open task to reach the dialog -- a fixed
        // 200 ms Task.Delay raced the thread pool under full-suite load (maxParallelThreads: 4)
        // and flaked ~1 in 3 full runs while passing in isolation.
        for (var i = 0; i < 100 && !dialog.ReceivedCalls().Any(); i++)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        controller.ReleaseCompletedTasks();

        await dialog.Received(1).OpenAsync(
            Arg.Is<FileDialogRequest>(r => r.Filters.Count > 0 && r.Filters[0].Name == "All supported images"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void HandleToolbarAction_PlateSolve_WhenNoDocument_DoesNothing()
    {
        var (controller, state, _, _, factory) = CreateSut();

        controller.HandleToolbarAction(ToolbarAction.PlateSolve, reverse: false, CancellationToken.None);

        state.IsPlateSolving.ShouldBeFalse();
    }

    // --- What was loaded comes on show between two frames ---

    /// <summary>
    /// A load that ends while a frame is being drawn leaves that frame alone. The frame had the picture before it in hand, uploaded that and cleared the
    /// flag that asks for an upload, so the loaded one never reached the card: in the workbench, whose files are in the cache, a comparison showed the
    /// result on both sides.
    /// </summary>
    [Fact]
    public async Task WhatWasLoadedComesOnShowAtTheStartOfTheNextFrameAndNoSooner()
    {
        var ct = TestContext.Current.CancellationToken;
        var (controller, state, cache, _, _) = CreateSut();
        cache.GetOrLoadAsync("a.fits", Arg.Any<DebayerAlgorithm>(), Arg.Any<CancellationToken>()).Returns(_ => FlatDocumentAsync("a.fits", ct));
        cache.GetOrLoadAsync("b.fits", Arg.Any<DebayerAlgorithm>(), Arg.Any<CancellationToken>()).Returns(_ => FlatDocumentAsync("b.fits", ct));
        var announced = new List<string>();
        controller.FileLoaded += announced.Add;
        state.RequestedFilePath = "a.fits";
        controller.HandleFileRequest(ct);
        await WaitForLoadAsync(controller);
        var first = controller.Document.ShouldNotBeNull();

        state.RequestedFilePath = "b.fits";
        controller.HandleFileRequest(ct);
        state.NeedsTextureUpdate = false; // the first one is uploaded
        var generation = state.SourceGeneration;
        await controller.LoadEnded;

        controller.Source.ShouldBeSameAs(first, "the frame that is being drawn keeps the picture it began with");
        state.NeedsTextureUpdate.ShouldBeFalse("so it has nothing to upload");
        state.SourceGeneration.ShouldBe(generation);
        announced.ShouldBe(["a.fits"]);
        controller.FileWantsFrame.ShouldBeTrue("another frame is wanted");

        controller.ReleaseCompletedTasks();
        controller.HandleFileRequest(ct);

        controller.Source.ShouldNotBeSameAs(first);
        controller.Document.ShouldNotBeNull().FilePath.ShouldBe("b.fits");
        state.NeedsTextureUpdate.ShouldBeTrue();
        announced.ShouldBe(["a.fits", "b.fits"]);
        controller.IsLoadPending.ShouldBeFalse();
        controller.FileWantsFrame.ShouldBeFalse();
    }

    /// <summary>
    /// A window is quiet while a file is read, and wants one frame when another is asked for meanwhile: that frame tells the load to stop, and the next one that is wanted
    /// is the one that starts the file asked for last.
    /// </summary>
    [Fact]
    public async Task AFileAskedForWhileAnotherIsReadWantsTheFrameThatStopsTheOther()
    {
        var ct = TestContext.Current.CancellationToken;
        var (controller, state, cache, _, _) = CreateSut();
        cache.GetOrLoadAsync("slow.fits", Arg.Any<DebayerAlgorithm>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
            return null;
        });
        cache.GetOrLoadAsync("next.fits", Arg.Any<DebayerAlgorithm>(), Arg.Any<CancellationToken>()).Returns(_ => FlatDocumentAsync("next.fits", ct));
        state.RequestedFilePath = "slow.fits";
        controller.HandleFileRequest(ct);
        controller.FileWantsFrame.ShouldBeFalse("nothing to draw while it is read");

        state.RequestedFilePath = "next.fits";
        controller.FileWantsFrame.ShouldBeTrue("the one that is read is no longer wanted");
        controller.HandleFileRequest(ct);
        controller.FileWantsFrame.ShouldBe(controller.LoadEnded.IsCompleted, "it was told so once");
        await controller.LoadEnded;
        controller.FileWantsFrame.ShouldBeTrue("the slot is free");

        controller.ReleaseCompletedTasks();
        controller.HandleFileRequest(ct);
        await WaitForLoadAsync(controller);
        controller.Document.ShouldNotBeNull().FilePath.ShouldBe("next.fits");
    }

    /// <summary>A program that ends before the next frame shows nothing more, and waits for the load.</summary>
    [Fact]
    public async Task WhatWasLoadedDoesNotComeOnShowAfterTheEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        var (controller, state, cache, _, _) = CreateSut();
        cache.GetOrLoadAsync(Arg.Any<string>(), Arg.Any<DebayerAlgorithm>(), Arg.Any<CancellationToken>()).Returns(_ => FlatDocumentAsync("a.fits", ct));
        state.RequestedFilePath = "a.fits";
        controller.HandleFileRequest(ct);
        await controller.LoadEnded;

        await controller.ShutdownAsync();

        controller.Document.ShouldBeNull();
        controller.IsLoadPending.ShouldBeFalse();
    }

    /// <summary>A capture that was read and never came on show is closed with the program: nothing else would let go of its file.</summary>
    [Fact]
    public async Task ACaptureThatNeverCameOnShowIsClosedAtTheEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        using var folders = new TempFolders();
        var path = Path.Combine(folders.Create("never-shown").FullName, "never-shown.ser");
        using (var writer = new SerWriter(path, 16, 16, SerColorId.Mono, 8, "", "", ""))
        {
            writer.AppendFrame(new byte[16 * 16], new DateTimeOffset(2026, 10, 7, 21, 14, 3, TimeSpan.Zero));
        }
        var (controller, state, _, _, _) = CreateSut();
        state.RequestedFilePath = path;
        controller.HandleFileRequest(ct);
        await controller.LoadEnded;
        Should.Throw<IOException>(() => OpenAlone(path), "premise: what was read holds the file");

        await controller.ShutdownAsync();

        Should.NotThrow(() => OpenAlone(path));
        controller.Source.ShouldBeNull();

        static void OpenAlone(string path) => new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
    }

    // --- ShutdownAsync ---

    [Fact]
    public async Task ShutdownAsync_AwaitsRunningTasks()
    {
        var (controller, state, cache, _, _) = CreateSut();
        var tcs = new TaskCompletionSource<AstroImageDocument?>();
        cache.GetOrLoadAsync(Arg.Any<string>(), Arg.Any<DebayerAlgorithm>(), Arg.Any<CancellationToken>())
            .Returns(tcs.Task);

        state.RequestedFilePath = "/test/image.fits";
        controller.HandleFileRequest(CancellationToken.None);

        // Complete the pending task
        tcs.SetResult(null);

        // ShutdownAsync should complete without throwing
        await controller.ShutdownAsync();
    }

    // --- TickBlink (P19) ---

    /// <summary>
    /// A three-file folder with <paramref name="selected"/> showing. A FRESH controller each time, so
    /// the blink's first tick is always due and no test has to wait out an interval.
    /// </summary>
    private static (ViewerController Controller, ViewerState State) BlinkSut(int selected, int step)
    {
        var (controller, state, _, _, _) = CreateSut();
        state.CurrentFolder = "/frames";
        state.ImageFileNames = ["a.fits", "b.fits", "c.fits"];
        state.SelectedFileIndex = selected;
        state.IsBlinking = true;
        state.BlinkStep = step;
        return (controller, state);
    }

    [Fact]
    public void TickBlink_WhenNotBlinking_StepsNothing()
    {
        var (controller, state) = BlinkSut(selected: 0, step: 1);
        state.IsBlinking = false;

        controller.TickBlink().ShouldBeFalse();

        state.SelectedFileIndex.ShouldBe(0);
        state.RequestedFilePath.ShouldBeNull();
    }

    [Fact]
    public void TickBlink_StepsForward()
    {
        var (controller, state) = BlinkSut(selected: 0, step: 1);

        controller.TickBlink().ShouldBeTrue();

        state.SelectedFileIndex.ShouldBe(1);
        state.RequestedFilePath.ShouldBe(Path.Combine("/frames", "b.fits"));
    }

    [Fact]
    public void TickBlink_WrapsForwardOffTheEnd()
    {
        var (controller, state) = BlinkSut(selected: 2, step: 1);

        controller.TickBlink().ShouldBeTrue();

        state.SelectedFileIndex.ShouldBe(0, "a blink runs in a loop; stalling on the last file is not a blink");
    }

    [Fact]
    public void TickBlink_WrapsBackwardOffTheStart()
    {
        // Shift+Space. The off-by-one that matters: -1 must land on the LAST file, not clamp at 0.
        var (controller, state) = BlinkSut(selected: 0, step: -1);

        controller.TickBlink().ShouldBeTrue();

        state.SelectedFileIndex.ShouldBe(2);
    }

    [Fact]
    public void TickBlink_StepsBackward()
    {
        var (controller, state) = BlinkSut(selected: 2, step: -1);

        controller.TickBlink().ShouldBeTrue();

        state.SelectedFileIndex.ShouldBe(1);
    }

    [Fact]
    public void TickBlink_DoesNotQueueAStepBehindALoad()
    {
        // A folder that opens slower than the interval would otherwise build a backlog and keep
        // stepping after the user stopped.
        var (controller, state) = BlinkSut(selected: 0, step: 1);
        state.RequestedFilePath = "/frames/pending.fits";

        controller.TickBlink().ShouldBeFalse();

        state.SelectedFileIndex.ShouldBe(0);
        state.IsBlinking.ShouldBeTrue("a load in flight defers the step, it does not end the blink");
    }

    [Fact]
    public void TickBlink_WithNothingToBlinkBetween_StopsItself()
    {
        var (controller, state) = BlinkSut(selected: 0, step: 1);
        state.ImageFileNames = ["only.fits"];

        controller.TickBlink().ShouldBeFalse();

        state.IsBlinking.ShouldBeFalse("the status readout must not claim a blink that is not running");
    }

    [Fact]
    public void TickBlink_WhileASequenceIsLoaded_StopsItself()
    {
        // A SER owns Space and has its own transport; the two must not both be running.
        var (controller, state) = BlinkSut(selected: 0, step: 1);
        state.IsSequence = true;

        controller.TickBlink().ShouldBeFalse();

        state.IsBlinking.ShouldBeFalse();
    }

    // --- auto-crop ---

    /// <summary>
    /// A crop takes a border away and changes NOTHING else about the view. Raised by the user
    /// 2026-09-09: "it shouldn't actually refit the frame on crop, just cropping it".
    /// </summary>
    /// <remarks>
    /// It used to set <c>ZoomToFit</c> alongside the rectangle, so the picture jumped and grew at the
    /// exact moment the user was studying its edge -- a second change nobody asked for, on top of the
    /// one they did. Fit stays one keypress away, and with a crop in force it fits the CROP
    /// (<c>ViewerAutoCropTests.FitScalesToTheCropRatherThanTheFrame</c>), which is what makes leaving
    /// the view alone here safe rather than merely quieter.
    /// </remarks>
    [Fact]
    public async Task ApplyingACropLeavesTheZoomAndPanAlone()
    {
        var (controller, state, cache, _, _) = CreateSut();
        cache.GetOrLoadAsync(Arg.Any<string>(), Arg.Any<DebayerAlgorithm>(), Arg.Any<CancellationToken>())
            .Returns(_ => RingDocumentAsync(TestContext.Current.CancellationToken));

        state.RequestedFilePath = "ring.fits";
        controller.HandleFileRequest(TestContext.Current.CancellationToken);
        await WaitForLoadAsync(controller);
        controller.Document.ShouldNotBeNull();

        state.ZoomToFit = false;
        state.Zoom = 2f;
        state.PanOffset = (17f, -23f);

        controller.HandleToolbarAction(ToolbarAction.AutoCrop, reverse: false, TestContext.Current.CancellationToken);
        await WaitForCropAsync(controller, state);

        state.DisplayCrop.ShouldNotBeNull("the ring is what the crop is for");
        state.ZoomToFit.ShouldBeFalse("cropping is not a request to re-frame what is left");
        state.Zoom.ShouldBe(2f);
        state.PanOffset.ShouldBe((17f, -23f));
    }

    /// <summary>
    /// Switching the crop off and on again restores the SAME rectangle, without scanning. Raised by the
    /// user 2026-09-09 as "the crop is removed once auto-enhance finishes".
    /// </summary>
    /// <remarks>
    /// The crop turned out to survive an enhance untouched (verified in the running viewer); what the
    /// report had actually caught is that the toggle is one-way afterwards. Both scan tiers look for
    /// evidence a deblur, a gradient correction and a denoise destroy -- exact zeros, a noise step at the
    /// edge, a coverage sidecar belonging to the file on disk -- so a fresh scan on an enhanced frame
    /// answers "covered edge to edge" and the crop can never come back. The restore is SYNCHRONOUS,
    /// which is what this asserts: a scan would leave DisplayCrop null until its task completed.
    /// </remarks>
    [Fact]
    public async Task SwitchingTheCropOffAndOnAgainRestoresItWithoutScanning()
    {
        var (controller, state, cache, _, _) = CreateSut();
        cache.GetOrLoadAsync(Arg.Any<string>(), Arg.Any<DebayerAlgorithm>(), Arg.Any<CancellationToken>())
            .Returns(_ => RingDocumentAsync(TestContext.Current.CancellationToken));

        state.RequestedFilePath = "ring.fits";
        controller.HandleFileRequest(TestContext.Current.CancellationToken);
        await WaitForLoadAsync(controller);

        controller.HandleToolbarAction(ToolbarAction.AutoCrop, reverse: false, TestContext.Current.CancellationToken);
        await WaitForCropAsync(controller, state);
        var cropped = state.DisplayCrop.ShouldNotBeNull();

        controller.HandleToolbarAction(ToolbarAction.AutoCrop, reverse: false, TestContext.Current.CancellationToken);
        state.DisplayCrop.ShouldBeNull("the first press switches it off");

        controller.HandleToolbarAction(ToolbarAction.AutoCrop, reverse: false, TestContext.Current.CancellationToken);
        state.DisplayCrop.ShouldBe(cropped, "restored from memory, in the same press rather than a scan later");
        state.StatusMessage.ShouldEndWith("remembered)");
    }

    /// <summary>
    /// Reverting an Enhance restores the crop the ENHANCED document itself carries -- never a crop
    /// left over from a DIFFERENT file. Root-caused 2026-09-12: RevertEnhance's retained-document
    /// branch restored the sticky <c>_rememberedCrop</c> field unconditionally, and nothing clears it
    /// when a new file loads. So cropping file A, switching to an uncropped file B of the SAME
    /// dimensions (two exports of one stacked session, exactly what the Astro/My corpus looks like),
    /// enhancing B and reverting put A's leftover rectangle back on B -- a real crop, just the wrong
    /// one, which reads as "the crop doesn't cover the whole border" rather than "no crop at all".
    /// </summary>
    [Fact]
    public async Task RevertingAnEnhanceNeverRestoresAnotherDocumentsRememberedCrop()
    {
        var ct = TestContext.Current.CancellationToken;
        var (controller, state, cache, _, _) = CreateSut();
        cache.GetOrLoadAsync("a.fits", Arg.Any<DebayerAlgorithm>(), Arg.Any<CancellationToken>())
            .Returns(_ => RingDocumentAsync(ct));
        cache.GetOrLoadAsync("b.fits", Arg.Any<DebayerAlgorithm>(), Arg.Any<CancellationToken>())
            .Returns(_ => FlatDocumentAsync("b.fits", ct));

        // Crop file A.
        state.RequestedFilePath = "a.fits";
        controller.HandleFileRequest(ct);
        await WaitForLoadAsync(controller);
        controller.HandleToolbarAction(ToolbarAction.AutoCrop, reverse: false, ct);
        await WaitForCropAsync(controller, state);
        state.DisplayCrop.ShouldNotBeNull("file A is what got cropped");

        // Switch to an UNCROPPED file B of the same dimensions, never touching the crop button.
        state.RequestedFilePath = "b.fits";
        controller.HandleFileRequest(ct);
        await WaitForLoadAsync(controller);
        state.DisplayCrop.ShouldBeNull("a freshly opened file starts uncropped");

        var clone = new CloneEnhancer();
        controller.EnhancePipeline = new SharpenPipeline(
            starRemover: clone, stellarSharpener: clone, nonStellarDeconvolver: clone,
            denoiser: clone, gradientCorrector: clone);
        controller.HandleToolbarAction(ToolbarAction.Enhance, reverse: false, ct);
        await WaitForEnhanceAsync(controller, state);
        state.IsEnhanced.ShouldBeTrue("the fake pipeline must have completed for this test to mean anything");

        // Turn Enhance back off.
        controller.HandleToolbarAction(ToolbarAction.Enhance, reverse: false, ct);

        state.DisplayCrop.ShouldBeNull(
            "B was never cropped -- A's leftover rectangle must not reappear just because it fits");
    }

    /// <summary>Copies the input, per role, mirroring <c>EnhanceActionsTests.CloneEnhancer</c> --
    /// a trivial fake pipeline stage with no model files, fast enough to run inline in a unit test.</summary>
    private sealed class CloneEnhancer : IStarRemover, IStellarSharpener, INonStellarDeconvolver, IDenoiseEnhancer, IGradientCorrector
    {
        public string Name => "Test/CloneEnhancer";
        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
        {
            var (channels, w, h) = input.Shape;
            var data = new float[channels][,];
            for (var c = 0; c < channels; c++)
            {
                var plane = new float[h, w];
                var src = input.GetChannelSpan(c);
                for (var y = 0; y < h; y++)
                    for (var x = 0; x < w; x++)
                        plane[y, x] = src[y * w + x];
                data[c] = plane;
            }
            return Task.FromResult(new Image(data, BitDepth.Float32, 1.0f, 0f, 0f, input.ImageMeta));
        }
    }

    /// <summary>A 64 x 64 frame with NO zero ring -- file B in the cross-file crop-leak test, the same
    /// dimensions as <see cref="FrameWithAZeroRing"/> so a foreign crop rectangle would (incorrectly)
    /// fit it.</summary>
    private static Image FlatFrame(int size = 64)
    {
        var plane = new float[size, size];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
                plane[y, x] = 0.25f;

        return new Image([plane], BitDepth.Float32, maxValue: 1f, minValue: 0f, pedestal: 0f,
            imageMeta: new ImageMeta { Instrument = "synth", SensorType = SensorType.Monochrome });
    }

    /// <summary>The ring frame as a loaded document. Declared nullable to match what the cache
    /// returns; AdoptImageAsync's own task is not, and handing that over warns (CS8620).</summary>
    private static async Task<AstroImageDocument?> RingDocumentAsync(CancellationToken cancellationToken)
        => await AstroImageDocument.AdoptImageAsync(FrameWithAZeroRing(), DebayerAlgorithm.None,
            filePath: "ring.fits", cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <summary>A frame with no ring, opened as <paramref name="filePath"/>. Typed as the cache answers, like
    /// <see cref="RingDocumentAsync"/>, so a stub can hand it straight back.</summary>
    private static async Task<AstroImageDocument?> FlatDocumentAsync(string filePath, CancellationToken cancellationToken)
        => await AstroImageDocument.AdoptImageAsync(FlatFrame(), DebayerAlgorithm.None,
            filePath: filePath, cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <summary>A 64 x 64 frame with an 8 px border of exact zero: the canvas ring of a stacked
    /// master, in miniature, so the crop actually lands.</summary>
    private static Image FrameWithAZeroRing(int size = 64, int border = 8)
    {
        var plane = new float[size, size];
        for (var y = border; y < size - border; y++)
        {
            for (var x = border; x < size - border; x++)
            {
                plane[y, x] = 0.25f;
            }
        }

        return new Image([plane], BitDepth.Float32, maxValue: 1f, minValue: 0f, pedestal: 0f,
            imageMeta: new ImageMeta { Instrument = "synth", SensorType = SensorType.Monochrome });
    }

    /// <summary>
    /// The stall bound for the three waits below. It bounds a HANG, not the work: every scan here is
    /// on a 64 x 64 frame and finishes in microseconds once it runs, but it runs on the thread pool, and
    /// on the slowest CI leg (ubuntu-latest, four collections in flight, each with pool work of its own)
    /// a 5 s budget expired before the Task.Run was ever scheduled: the run that landed 8.1 failed
    /// <see cref="SwitchingTheCropOffAndOnAgainRestoresItWithoutScanning"/> with DisplayCrop still
    /// null at 8 s while the same commit passed on three other legs. A real hang still fails, in 30 s
    /// instead of 5.
    /// </summary>
    private const int StallBoundMs = 30_000;

    /// <summary>
    /// Polls until the crop scan has been applied, up to the stall bound. TryApplyPendingCrop returns
    /// at once while the scan is still running, so calling it in the loop is how the host drives it
    /// too. The loop leaves as soon as the scan has been APPLIED, whatever it answered: a scan that
    /// found nothing to crop leaves DisplayCrop null on purpose, and waiting on the value would burn the
    /// whole bound before the assertion could say so.
    /// </summary>
    private static async Task WaitForCropAsync(ViewerController controller, ViewerState state, int timeoutMs = StallBoundMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (state.DisplayCrop is null && controller.IsCropScanPending && Environment.TickCount64 < deadline)
        {
            controller.TryApplyPendingCrop();
            await Task.Delay(10);
        }
    }

    /// <summary>
    /// Polls until a pending Enhance run has been applied, up to a timeout, mirroring
    /// <see cref="WaitForCropAsync"/> for <see cref="ViewerController.TryApplyPendingEnhance"/>.
    /// </summary>
    private static async Task WaitForEnhanceAsync(ViewerController controller, ViewerState state, int timeoutMs = StallBoundMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!state.IsEnhanced && Environment.TickCount64 < deadline)
        {
            controller.TryApplyPendingEnhance();
            await Task.Delay(10);
        }
    }

    /// <summary>
    /// Begins frames, as the host does, until what the controller loads is on show, up to a timeout.
    /// </summary>
    private static async Task WaitForLoadAsync(ViewerController controller, int timeoutMs = StallBoundMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (controller.IsLoadPending && Environment.TickCount64 < deadline)
        {
            await Task.Delay(10);
            controller.HandleFileRequest(CancellationToken.None);
        }
    }
}

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Planetary;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What tianwen-fits' window tells the event loop that draws it (<see cref="FrameDemand"/>): when it wants a frame by itself, and how long it may be left alone. What a frame
/// repaints is in <see cref="ViewerFrameDamageTests"/>, <see cref="ViewerBeforeAfterTests"/> and <see cref="ViewerEnhanceSpinnerTests"/>.
/// </summary>
[Collection("Viewer")]
public class ViewerLoopTests
{
    private readonly record struct ASignal;

    [Fact(Timeout = 120_000)]
    public async Task AWindowInWhichNothingHappensIsLeftAlone()
    {
        await using var e2e = await OpenAsync();

        e2e.Loop.LeftAloneFor.ShouldBe(FrameDemand.IdleInterval);
    }

    /// <summary>The signals that were posted in a frame are handed out after it. What one of them asked for went with the wishes of the frame that had just been drawn without it.</summary>
    [Fact(Timeout = 120_000)]
    public async Task WhatASignalAsksForAfterAFrameGetsAFrame()
    {
        await using var e2e = await OpenAsync();
        e2e.Bus.Subscribe<ASignal>(_ => e2e.State.NeedsRedraw = true);

        e2e.Bus.Post(new ASignal());
        e2e.Frame();

        e2e.Loop.Ask().ShouldBeTrue("what it changed is not in that frame");
        e2e.Loop.Draw();
        e2e.Loop.Ask().ShouldBeFalse("once");
    }

    /// <summary>
    /// The sky map's layer palette rests a while after it was used and then fades, which is a frame at every refresh until it has. In this window nobody asked it: it stayed bright until something else
    /// was drawn.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task TheSkysPaletteGetsTheFramesOfItsFade()
    {
        await using var e2e = await OpenAsync();

        e2e.Viewer.PaletteMovesIn = TimeSpan.FromSeconds(2);
        e2e.Loop.Ask().ShouldBeFalse("it rests");
        e2e.Loop.LeftAloneFor.ShouldBe(FrameDemand.IdleInterval);
        e2e.Viewer.PaletteMovesIn = TimeSpan.FromMilliseconds(40);
        e2e.Loop.Ask().ShouldBeFalse();
        e2e.Loop.LeftAloneFor.ShouldBe(TimeSpan.FromMilliseconds(40), "and is asked when it begins to fade");

        e2e.Viewer.PaletteMovesIn = TimeSpan.Zero;
        for (var refresh = 0; refresh < 5; refresh++)
        {
            e2e.Loop.Ask().ShouldBeTrue("it fades");
            e2e.Loop.Draw();
        }

        e2e.Viewer.PaletteMovesIn = null;
        e2e.Loop.Ask().ShouldBeFalse("it has faded");
        e2e.Loop.LeftAloneFor.ShouldBe(FrameDemand.IdleInterval);
    }

    /// <summary>A blink through the files of a folder takes its next step by the clock, and only the redraw question looks at that.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ABlinkIsLookedForAtTheDisplaysPace()
    {
        await using var e2e = await OpenAsync("another.fits");
        e2e.State.ImageFileNames.Count.ShouldBe(2);

        e2e.State.IsBlinking = true;
        e2e.Loop.Ask();
        e2e.Controller.HasToBeAsked.ShouldBeTrue("a step is due by the clock, or as soon as the stars of this file are found");

        e2e.State.IsBlinking = false;
        e2e.Controller.HasToBeAsked.ShouldBeFalse();
    }

    /// <summary>A frame of a video that was asked for is decoded beside the window's own frames, and nobody reports that it is there.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ASeekIsLookedForUntilItsFrameIsOnShow()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(1f, 900, 600);
        var video = await PausedVideoAsync(e2e, ct);
        var wanted = (video.FrameIndex + 5) % video.FrameCount;

        e2e.State.RequestedFrame = wanted;

        e2e.Loop.Ask().ShouldBeFalse("it is being decoded");
        video.FrameIndex.ShouldNotBe(wanted);
        e2e.Loop.LeftAloneFor.ShouldBe(TimeSpan.Zero, "the window looks for it at the display's pace");
        await e2e.PumpWhenAskedAsync(() => video.FrameIndex == wanted && !video.ReadoutPending, "the frame asked for", ct);
        e2e.Settle();
        e2e.Loop.LeftAloneFor.ShouldBe(FrameDemand.IdleInterval);
    }

    [Fact(Timeout = 120_000)]
    public async Task TheRollingStackOfAVideoIsLookedForAndNothingIsDrawnMeanwhile()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(1f, 900, 600);
        await PausedVideoAsync(e2e, ct);

        await ItsSharpeningIsLookedForAsync(e2e, await LiveOnShowAsync(e2e, ct), ct);
    }

    /// <summary>The Live view of a video beside its Full stack, which an earlier session has left beside the file: the file is read, and then the stack sharpened by the same dials.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TheStackThatAVideoIsComparedWithIsLookedForAndNothingIsDrawnMeanwhile()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(1f, 900, 600);
        ViewerPlanetaryMasterTests.WriteMaster(PlanetaryAuto.OutputPaths(e2e.Folder, Video).Master);
        await PausedVideoAsync(e2e, ct);
        var live = await LiveOnShowAsync(e2e, ct);
        await e2e.PumpUntilAsync(() => live.PeerKnown, "the Full stack's file to be found", ct);

        e2e.Viewer.Split.Toggle(e2e.Viewer.Split.HasBefore);
        e2e.Viewer.Split.ChoosePlanetary(SplitCompare.LiveVsFull);
        e2e.State.NeedsRedraw = true;
        for (var looks = 0; e2e.Controller.FullPeerLayer is null || looks == 0;)
        {
            var isAsked = e2e.Loop.Ask();
            if (live.PeerWanted && e2e.Controller.FullPeerLayer is null)
            {
                e2e.Controller.HasToBeAsked.ShouldBeTrue("its file is being read");
                looks++;
            }
            if (isAsked)
            {
                e2e.Loop.Draw();
            }
            await Task.Delay(1, ct);
        }

        var full = e2e.Controller.FullPeerLayer.ShouldNotBeNull();
        await e2e.PumpUntilAsync(() => full is { HasMaster: true, IsSettled: true } && live.IsSettled, "the Full stack beside the Live one", ct);
        await ItsSharpeningIsLookedForAsync(e2e, full, ct);
    }

    /// <summary>The compare switched off while the Full stack's file is still being read: nothing is looked for any more, and the switch back on takes the read in.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ACompareSwitchedOffWhileItsStackIsReadLeavesTheWindowAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(1f, 900, 600);
        var held = new TaskCompletionSource();
        e2e.Controller.FullReadGate = held.Task;
        ViewerPlanetaryMasterTests.WriteMaster(PlanetaryAuto.OutputPaths(e2e.Folder, Video).Master);
        await PausedVideoAsync(e2e, ct);
        var live = await LiveOnShowAsync(e2e, ct);
        await e2e.PumpUntilAsync(() => live.PeerKnown, "the Full stack's file to be found", ct);

        e2e.Viewer.Split.Toggle(e2e.Viewer.Split.HasBefore);
        e2e.Viewer.Split.ChoosePlanetary(SplitCompare.LiveVsFull);
        e2e.State.NeedsRedraw = true;
        e2e.Settle();
        live.PeerWanted.ShouldBeTrue("premise: the compare is on");
        e2e.Loop.LeftAloneFor.ShouldBe(TimeSpan.Zero, "its file is being read");

        e2e.Viewer.Split.Toggle(e2e.Viewer.Split.HasBefore);
        e2e.State.NeedsRedraw = true;
        e2e.Settle();

        live.PeerWanted.ShouldBeFalse("premise: the compare is off");
        e2e.Controller.HasToBeAsked.ShouldBeFalse("nobody waits for that file");
        e2e.Loop.LeftAloneFor.ShouldBe(FrameDemand.IdleInterval);

        held.SetResult();
        e2e.Viewer.Split.Toggle(e2e.Viewer.Split.HasBefore);
        // A split switched on starts at the sharpening's before and after.
        e2e.Viewer.Split.ChoosePlanetary(SplitCompare.LiveVsFull);
        e2e.State.NeedsRedraw = true;
        await e2e.PumpUntilAsync(() => e2e.Controller.FullPeerLayer is { HasMaster: true, IsSettled: true }, "the Full stack beside the Live one", ct);
    }

    [Fact(Timeout = 120_000)]
    public async Task TheSharpeningOfAPlanetsMasterIsLookedForAndNothingIsDrawnMeanwhile()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(1f, 900, 600);
        await ViewerPlanetaryMasterTests.OpenMasterAsync(e2e, ct);
        e2e.State.WaveletSharpenEnabled = true;

        await ItsSharpeningIsLookedForAsync(e2e, e2e.Controller.ViewLayers.Live.ShouldNotBeNull(), ct);
    }

    // Asks for a stack to be sharpened again, as a dial does, and holds that: nothing is drawn for it, and the window looks for it at the display's pace until it is on show.
    private static async Task ItsSharpeningIsLookedForAsync(ViewerE2E e2e, LiveStackPreviewSource stack, CancellationToken ct)
    {
        await e2e.PumpUntilAsync(() => stack is { HasMaster: true, IsSettled: true }, "the stack", ct);
        var held = new TaskCompletionSource();
        stack.SharpenGate = held.Task;
        e2e.State.WaveletDirty = true;

        // The dial sharpens every stack on show, and only this one is held.
        await e2e.PumpUntilAsync(() => !stack.IsSettled && (ReferenceEquals(stack, e2e.Controller.ViewLayers.Live) || e2e.Controller.ViewLayers.Live is { IsSettled: true }), "the others", ct);
        e2e.Settle();
        for (var look = 0; look < 5; look++)
        {
            e2e.Loop.Ask().ShouldBeFalse("nothing has come of it yet");
            stack.IsSettled.ShouldBeFalse();
            e2e.Loop.LeftAloneFor.ShouldBe(TimeSpan.Zero, "nobody reports its end");
        }

        held.SetResult();
        await e2e.PumpWhenAskedAsync(() => stack.IsSettled, "the sharpened stack", ct);
        e2e.Settle();
        e2e.Loop.LeftAloneFor.ShouldBe(FrameDemand.IdleInterval, "it is on show, and nothing goes on any more");
    }

    /// <summary>The backends of the Enhance popover are asked for beside the frames, and only a frame takes the answer in.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TheBackendsOfTheEnhancePopoverComeOnShowWithNoInputAfterThePress()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = await OpenAsync();
        e2e.Controller.EnhancePipeline = new SharpenPipeline(denoiser: new PassThroughDenoiser());
        var held = new TaskCompletionSource();
        e2e.Controller.EnhanceChoicesGate = held.Task;
        e2e.Settle();

        e2e.OpenEnhancePopover();
        // The frames the press itself owes are drawn while the answer is held, so none of them can take it in by chance.
        e2e.Settle();
        e2e.State.EnhanceChoices.IsDefaultOrEmpty.ShouldBeTrue("they are being asked for");

        held.SetResult();
        var drawn = await e2e.PumpWhenAskedAsync(() => !e2e.State.EnhanceChoices.IsDefaultOrEmpty, "the backends that serve", ct);

        drawn.ShouldBe(1, "one answer, one frame");
        e2e.Controller.LookupWantsFrame.ShouldBeFalse("that frame took it in");
        // The buttons that came with the answer may slide into place, on a clock that only this test moves.
        e2e.Clock.Advance(TimeSpan.FromSeconds(1));
        e2e.Settle();
        e2e.Viewer.PaintedRegions().Any(static r => r.Result is HitResult.ButtonHit { Action: "EnhanceBackendTianWen" }).ShouldBeTrue("the popover offers them");
    }

    /// <summary>The Full stack beside a video is looked for off the thread that draws, and the split offers it from the next paint on.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TheFullStackBesideAVideoIsOfferedOnceItIsFoundWithNoInput()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(1f, 900, 600);
        var held = new TaskCompletionSource();
        e2e.Controller.FullProbeGate = held.Task;
        ViewerPlanetaryMasterTests.WriteMaster(PlanetaryAuto.OutputPaths(e2e.Folder, Video).Master);
        await PausedVideoAsync(e2e, ct);
        var live = await LiveOnShowAsync(e2e, ct);
        e2e.Settle();
        e2e.Viewer.Split.PeerAvailable.ShouldBeFalse("premise: it is not found yet");

        held.SetResult();
        var drawn = await e2e.PumpWhenAskedAsync(() => e2e.Viewer.Split.PeerAvailable, "the offer of the Full stack", ct);

        live.PeerKnown.ShouldBeTrue();
        drawn.ShouldBe(1, "one answer, one frame");
        e2e.Loop.Ask().ShouldBeFalse();
    }

    private sealed class PassThroughDenoiser : IDenoiseEnhancer
    {
        public string Name => "Test/PassThroughDenoiser";
        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default) => Task.FromResult(input);
    }

    private const string Video = "2024-12-15-1256_7-Jupiter";

    // A short video that stands still at a frame past its first, with nothing going on.
    private static async Task<SerPreviewSource> PausedVideoAsync(ViewerE2E e2e, CancellationToken ct)
    {
        var path = ViewerBestStackTests.WriteCapture(Path.Combine(e2e.Folder, Video + ".ser"));
        e2e.Host.HandleDropFile(path);
        await e2e.PumpUntilAsync(() => e2e.State.SequencePath == path && e2e.State is { IsSequence: true, FrameCount: > 1 }, "the video to open", ct);
        e2e.State.IsPlaying = false;
        var video = e2e.Controller.Source.ShouldBeOfType<SerPreviewSource>();
        await e2e.PumpUntilAsync(() => !video.ReadoutPending, "the statistics of its frame", ct);
        e2e.Settle();
        e2e.Loop.LeftAloneFor.ShouldBe(FrameDemand.IdleInterval, "it stands still");
        return video;
    }

    private static async Task<LiveStackPreviewSource> LiveOnShowAsync(ViewerE2E e2e, CancellationToken ct)
    {
        e2e.State.ChoosePlanetaryView(PlanetaryView.Live);
        await e2e.PumpUntilAsync(() => e2e.Controller.ViewLayers.Live is { HasMaster: true, IsSettled: true } live && ReferenceEquals(e2e.Controller.Source, live), "the rolling stack", ct);
        return e2e.Controller.ViewLayers.Live.ShouldNotBeNull();
    }

    // An open picture with all that follows an open done, so that nothing but the test asks for a frame.
    private static async Task<ViewerE2E> OpenAsync(params string[] others)
    {
        var ct = TestContext.Current.CancellationToken;
        var e2e = ViewerE2E.Start(1f, 900, 600);
        foreach (var other in others)
        {
            e2e.WriteColourFits(other, level: 5f);
        }
        await e2e.OpenAsync(e2e.WriteColourFits("frame.fits"), ct);
        await e2e.PumpUntilAsync(() => e2e.Controller is { Document.Findings.Stars: not null, IsMeasuringPicture: false }, "the opened frame's stars", ct);
        e2e.Settle();
        return e2e;
    }
}

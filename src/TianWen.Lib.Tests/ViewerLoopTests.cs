using System;
using System.Threading.Tasks;
using DIR.Lib;
using Shouldly;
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

    // An open picture with all that follows an open done, so that nothing but the test asks for a frame.
    private static async Task<ViewerE2E> OpenAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var e2e = ViewerE2E.Start(1f, 900, 600);
        await e2e.OpenAsync(e2e.WriteColourFits("frame.fits"), ct);
        await e2e.PumpUntilAsync(() => e2e.Controller is { Document.Findings.Stars: not null, IsMeasuringPicture: false }, "the opened frame's stars", ct);
        e2e.Settle();
        return e2e;
    }
}

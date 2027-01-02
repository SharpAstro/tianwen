using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Png;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The Tone popover's dial "Dust lanes" (#527). Where the lanes lie is looked for beside the frames, once for each picture and stretch, and the picture is drawn without them until they are found; a saved
/// picture has them always.
/// </summary>
[Collection("Viewer")]
public sealed class ViewerDustTests : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static string Write(string folder, Image? picture = null, string name = "nebula.fits")
    {
        var path = Path.Combine(folder, name);
        (picture ?? DustInARenderTests.Linear()).WriteToFitsFile(path);
        return path;
    }

    private static ViewerE2E Start()
    {
        var e2e = ViewerE2E.Start(1f, 900, 700);
        (e2e.State.ShowFileList, e2e.State.ShowInfoPanel, e2e.Viewer.PaintsPicture) = (false, false, true);
        return e2e;
    }

    private static async Task<AstroImageDocument> OpenAsync(ViewerE2E e2e, string path, CancellationToken ct)
    {
        await e2e.OpenAsync(path, ct);
        await e2e.PumpUntilAsync(() => e2e.Controller is { Document.Findings.Stars: not null, IsMeasuringPicture: false } && !e2e.State.NeedsTextureUpdate, "the picture", ct);
        return e2e.Controller.Document.ShouldNotBeNull();
    }

    private static async Task DarkenAsync(ViewerE2E e2e, float amount, CancellationToken ct)
    {
        (e2e.State.DustAmount, e2e.State.NeedsRedraw) = (amount, true);
        e2e.Frame();
        await e2e.PumpWhenAskedAsync(() => !LacksDust(e2e), "the lanes", ct);
        e2e.Settle();
    }

    // Whether the picture was last drawn without the lanes it is going to have.
    private static bool LacksDust(ViewerE2E e2e)
        => e2e.Viewer.Stretches.Picture is { DustAmount: > 0f } drawn && e2e.Controller.Document is { } document
            && (document.LacksDust(drawn, starless: document.StarSplit is not null) || !ReferenceEquals(drawn.Dust, document.Dust));

    // How bright the window shows the lane, and the nebula beside it.
    private static (double Lane, double Beside) Shown(ViewerE2E e2e)
    {
        var (pixels, at) = (e2e.Pixels(), e2e.Viewer.Placement);
        return DustInARenderTests.LaneIn((x, y) => pixels[((((int)(at.OffsetY + ((y + 0.5f) * at.Scale)) * e2e.Width) + (int)(at.OffsetX + ((x + 0.5f) * at.Scale))) * 4) + 1]);
    }

    /// <summary>Pressed half way along, the dial stands at 1, the step's own strength. The next frame is drawn at once, without the lanes, which come on show by themselves as soon as they are found.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TheDialDrawsTheLanesDarkerAsSoonAsTheyAreFound()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start();
        var document = await OpenAsync(e2e, Write(e2e.Folder), ct);
        e2e.Settle();
        var (button, plain) = (e2e.ToolbarButton(ToolbarAction.Tone), Shown(e2e));
        var unlit = Cut(e2e, button);

        e2e.Click(ToolbarAction.Tone);
        e2e.Click(e2e.Region(hit => hit is HitResult.SliderStateHit { State: var state } && ReferenceEquals(state, e2e.Viewer.ToneDustSliderState), "the dial's track"));

        e2e.State.DustAmount.ShouldBe(1f, 0.03f);
        (e2e.Viewer.Stretches.Picture.DustAmount, e2e.Viewer.Stretches.Picture.Dust).ShouldBe((e2e.State.DustAmount, (DustMap?)null), "a frame does not wait for them");
        await e2e.PumpWhenAskedAsync(() => e2e.Viewer.Stretches.Picture.Dust is not null, "the lanes", ct);

        var drawn = e2e.Viewer.Stretches.Picture;
        DustInARenderTests.MostApart(drawn.Dust.ShouldNotBeNull(), DustMap.Of(document.UnstretchedImage, stars: null, drawn, drawn.ComputePostStretchBackground(document.PerChannelBackground, document.LumaBackground)))
            .ShouldBe(0f, "those of the picture as it is shown");
        e2e.Key(InputKey.Escape);
        e2e.Settle();
        var dark = Shown(e2e);
        dark.Lane.ShouldBeLessThan(0.85 * plain.Lane);
        dark.Beside.ShouldBe(plain.Beside, 1.5);
        Cut(e2e, button).SequenceEqual(unlit).ShouldBeFalse("the button says that the tone is not as it was");

        static byte[] Cut(ViewerE2E e2e, RectF32 rect)
        {
            var (pixels, width) = (e2e.Pixels(), e2e.Width);
            return [.. Enumerable.Range((int)rect.Y, (int)rect.Height).SelectMany(y => pixels.Skip(((y * width) + (int)rect.X) * 4).Take((int)rect.Width * 4))];
        }
    }

    /// <summary>While the stretch is being moved the lanes found last stay on show, or the picture would flicker; then those of the new stretch take their place.</summary>
    [Fact(Timeout = 120_000)]
    public async Task WhileTheStretchMovesTheLanesFoundLastStayOnShow()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start();
        var document = await OpenAsync(e2e, Write(e2e.Folder), ct);
        await DarkenAsync(e2e, 1f, ct);
        var first = e2e.Viewer.Stretches.Picture.Dust.ShouldNotBeNull();

        (e2e.State.StretchParameters, e2e.State.NeedsRedraw) = (new StretchParameters(0.32, -1.5), true);
        e2e.Frame();
        e2e.Viewer.Stretches.Picture.Dust.ShouldBeSameAs(first);
        await e2e.PumpWhenAskedAsync(() => !ReferenceEquals(e2e.Viewer.Stretches.Picture.Dust, first), "the lanes of the new stretch", ct);

        var drawn = e2e.Viewer.Stretches.Picture;
        document.LacksDust(drawn, starless: false).ShouldBeFalse();
        DustInARenderTests.MostApart(drawn.Dust.ShouldNotBeNull(), DustMap.Of(document.UnstretchedImage, stars: null, drawn, drawn.ComputePostStretchBackground(document.PerChannelBackground, document.LumaBackground)))
            .ShouldBe(0f);
        e2e.Settle();
    }

    /// <summary>Another amount and another tone need no new search, and off the picture is as it was before.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AnAmountOrAToneThatIsMovedNeedsNoSearch()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start();
        var document = await OpenAsync(e2e, Write(e2e.Folder), ct);
        e2e.Settle();
        var plain = e2e.Pixels();
        await DarkenAsync(e2e, 1f, ct);
        var found = e2e.Viewer.Stretches.Picture.Dust.ShouldNotBeNull();

        foreach (var (amount, boost, contrast) in ((float, float, float)[])[(0.4f, 0f, 0f), (1.6f, 0.5f, 0f), (1.6f, 0.5f, 0.3f)])
        {
            (e2e.State.DustAmount, e2e.State.CurvesBoost, e2e.State.FinishContrast, e2e.State.NeedsRedraw) = (amount, boost, contrast, true);
            e2e.Frame();
            document.LacksDust(e2e.Viewer.Stretches.Picture, starless: false).ShouldBeFalse();
            e2e.Viewer.Stretches.Picture.Dust.ShouldBeSameAs(found);
        }

        (e2e.State.DustAmount, e2e.State.CurvesBoost, e2e.State.FinishContrast, e2e.State.NeedsRedraw) = (0f, 0f, 0f, true);
        e2e.Settle();
        e2e.Pixels().AsSpan().SequenceEqual(plain).ShouldBeTrue();
    }

    /// <summary>A big picture's pixels are on the card and in its file alone. They are read for the search, and nobody holds them afterwards.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TheSearchLeavesNoPixelsBehind()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start();
        var document = await OpenAsync(e2e, Write(e2e.Folder), ct);
        document.PlaneBudgetBytes = 0;
        document.ReleasePlanesAfterLoad();
        document.ResidentPlaneBytes.ShouldBe(0, "premise");

        await DarkenAsync(e2e, 1f, ct);

        e2e.Viewer.Stretches.Picture.Dust.ShouldNotBeNull();
        (document.PinCount, document.ResidentPlaneBytes, document.PlaneReloads).ShouldBe((0, 0L, 1));
    }

    /// <summary>While the lanes are being looked for no second search begins, however many frames are drawn meanwhile: each would read the picture for itself.</summary>
    [Fact(Timeout = 120_000)]
    public async Task OneSearchIsUnderWayAtATime()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start();
        var document = await OpenAsync(e2e, Write(e2e.Folder), ct);
        document.PlaneBudgetBytes = 0;
        document.ReleasePlanesAfterLoad();
        // Its pixels are in its file alone, and nobody may read them yet.
        await document.ReloadGate.WaitAsync(ct);
        (e2e.State.DustAmount, e2e.State.NeedsRedraw) = (1f, true);
        e2e.Frame();
        var search = e2e.Viewer.DustSearch;
        search.IsCompleted.ShouldBeFalse("premise");

        for (var frame = 0; frame < 3; frame++)
        {
            e2e.Frame();
            e2e.Viewer.DustSearch.ShouldBeSameAs(search);
        }

        document.ReloadGate.Release();
        await e2e.PumpWhenAskedAsync(() => !LacksDust(e2e), "the lanes", ct);
        document.PlaneReloads.ShouldBe(1);
    }

    /// <summary>A picture whose pixels cannot be read, for its file has gone since, is drawn without, which is said once: it is not tried again in every frame.</summary>
    [Fact(Timeout = 120_000)]
    public async Task APictureThatCannotBeReadIsNotTriedAgainInEveryFrame()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start();
        var path = Write(e2e.Folder);
        var document = await OpenAsync(e2e, path, ct);
        document.PlaneBudgetBytes = 0;
        document.ReleasePlanesAfterLoad();
        File.Delete(path);
        e2e.Settle();

        (e2e.State.DustAmount, e2e.State.NeedsRedraw) = (1f, true);
        await e2e.PumpWhenAskedAsync(() => e2e.State.StatusMessage?.StartsWith("The dust lanes of this picture could not be looked for: ", StringComparison.Ordinal) is true, "the reason", ct);

        e2e.Settle();
        (e2e.Viewer.Stretches.Picture.Dust, document.LacksDust(e2e.Viewer.Stretches.Picture, starless: false)).ShouldBe(((DustMap?)null, false));
    }

    /// <summary>After an enhance both halves of the comparison have their lanes darker, each by its own picture: they look as each picture by itself did.</summary>
    [Fact(Timeout = 120_000)]
    public async Task BothHalvesOfAComparisonHaveTheirOwnLanes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start();
        e2e.Controller.EnhancePipeline = new SharpenPipeline(denoiser: new ViewerPaletteTests.Halved());
        var original = await OpenAsync(e2e, Write(e2e.Folder), ct);
        await DarkenAsync(e2e, 1f, ct);
        var before = e2e.Pixels();
        e2e.Key(InputKey.E);
        await e2e.PumpWhenAskedAsync(() => e2e.State is { IsEnhanced: true, IsEnhancing: false, NeedsTextureUpdate: false } && !LacksDust(e2e), "the enhance", ct);
        e2e.Settle();
        var after = e2e.Pixels();

        e2e.Key(InputKey.A);
        await e2e.PumpWhenAskedAsync(() => Looks.Divider(e2e.Viewer) is not null && e2e.Viewer.Stretches.Before.Dust is not null, "the comparison", ct);
        e2e.Settle();

        var (split, divider) = (e2e.Pixels(), Looks.Divider(e2e.Viewer).ShouldNotBeNull());
        e2e.Viewer.Stretches.Before.Dust.ShouldNotBeSameAs(e2e.Viewer.Stretches.Picture.Dust);
        Looks.ShouldBeTheSame(split, before, e2e.Width, e2e.Viewer, 0f, divider, "the half from before");
        Looks.ShouldBeTheSame(split, after, e2e.Width, e2e.Viewer, divider, float.MaxValue, "the enhanced half");
        await original.PlanesGoing;
        (original.PinCount, original.ResidentPlaneBytes).ShouldBe((0, 0L));
    }

    /// <summary>A half that is pinned keeps the lanes it was pinned with, or stays without, whatever the dial does to the other one.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(0f, 1f)]
    [InlineData(1f, 0f)]
    [InlineData(1f, 0.4f)]
    public async Task APinnedHalfKeepsTheLanesItWasPinnedWith(float pinned, float now)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start();
        await OpenAsync(e2e, Write(e2e.Folder), ct);
        await DarkenAsync(e2e, now, ct);
        var right = e2e.Pixels();
        await DarkenAsync(e2e, pinned, ct);
        var left = e2e.Pixels();

        e2e.Key(InputKey.A);
        await DarkenAsync(e2e, now, ct);

        var (split, divider) = (e2e.Pixels(), Looks.Divider(e2e.Viewer).ShouldNotBeNull());
        Looks.Differing(left, right, e2e.Width, e2e.Viewer, 0f, float.MaxValue).Count.ShouldBeGreaterThan(5000, "premise: the two can be told apart");
        Looks.ShouldBeTheSame(split, left, e2e.Width, e2e.Viewer, 0f, divider, "the pinned half");
        Looks.ShouldBeTheSame(split, right, e2e.Width, e2e.Viewer, divider, float.MaxValue, "the other half");
    }

    /// <summary>A pinned half shows the picture that is on show, so when another one is opened it has that one's lanes, looked for under the stretch it was pinned with, and never those of the one before.</summary>
    [Fact(Timeout = 120_000)]
    public async Task APinnedHalfTakesTheLanesOfThePictureOnShow()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start();
        var first = await OpenAsync(e2e, Write(e2e.Folder), ct);
        await DarkenAsync(e2e, 1f, ct);
        e2e.Key(InputKey.A);
        e2e.Settle();
        var ofTheFirst = Pinned(e2e).Dust.ShouldNotBeNull();

        var second = await OpenAsync(e2e, Write(e2e.Folder, DustInARenderTests.Linear(lane: 1f), "without.fits"), ct);
        await e2e.PumpWhenAskedAsync(() => !LacksDust(e2e) && PinnedHasLanesOf(e2e, second), "the lanes of the second picture on both halves", ct);
        e2e.Settle();

        second.ShouldNotBeSameAs(first);
        Pinned(e2e).Dust.ShouldNotBeSameAs(ofTheFirst);
    }

    /// <summary>Pinned before the lanes were found, the half has them as soon as they are: its label says so.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AHalfPinnedBeforeTheLanesAreFoundGetsThem()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start();
        var document = await OpenAsync(e2e, Write(e2e.Folder), ct);
        document.PlaneBudgetBytes = 0;
        document.ReleasePlanesAfterLoad();
        await document.ReloadGate.WaitAsync(ct);
        (e2e.State.DustAmount, e2e.State.NeedsRedraw) = (1f, true);
        e2e.Frame();
        e2e.Key(InputKey.A);
        e2e.Frame();
        Pinned(e2e).Dust.ShouldBeNull("premise");

        document.ReloadGate.Release();
        await e2e.PumpWhenAskedAsync(() => !LacksDust(e2e) && Pinned(e2e).Dust is not null, "the lanes on both halves", ct);
        e2e.Settle();

        // The searches gave the pixels back, and what the map is held against is read from them.
        using (await document.EnsurePlanesAsync(ct))
        {
            PinnedHasLanesOf(e2e, document).ShouldBeTrue();
        }
    }

    /// <summary>The stretch moved after the pin, each half has the lanes of its own stretch, and once they are found nothing is looked for again.</summary>
    [Fact(Timeout = 120_000)]
    public async Task EachHalfHasTheLanesOfItsOwnStretch()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start();
        var document = await OpenAsync(e2e, Write(e2e.Folder), ct);
        await DarkenAsync(e2e, 1f, ct);
        e2e.Key(InputKey.A);
        e2e.Settle();
        var pinned = Pinned(e2e).Dust.ShouldNotBeNull();

        (e2e.State.StretchParameters, e2e.State.NeedsRedraw) = (new StretchParameters(0.32, -1.5), true);
        e2e.Frame();
        await e2e.PumpWhenAskedAsync(() => !LacksDust(e2e), "the lanes of the new stretch", ct);
        e2e.Settle();

        Pinned(e2e).Dust.ShouldBeSameAs(pinned);
        PinnedHasLanesOf(e2e, document).ShouldBeTrue();
        e2e.Viewer.Stretches.Picture.Dust.ShouldNotBeSameAs(pinned);
        var search = e2e.Viewer.DustSearch;
        e2e.Frame();
        e2e.Frame();
        e2e.Viewer.DustSearch.ShouldBeSameAs(search);
    }

    /// <summary>With one colour on show neither half has lanes, so neither label names them; back in colour the pinned half has them again and says so.</summary>
    [Fact(Timeout = 120_000)]
    public async Task WithOneColourOnShowNoLabelNamesTheLanes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start();
        await OpenAsync(e2e, Write(e2e.Folder), ct);
        await DarkenAsync(e2e, 1f, ct);
        e2e.Key(InputKey.A);
        e2e.Settle();
        Labels().ShouldBe(("Pinned: Dust lanes 100%", "Live (same)"), "premise");

        (e2e.State.ChannelView, e2e.State.NeedsTextureUpdate) = (ChannelView.Green, true);
        e2e.Settle();
        Labels().ShouldBe(("Pinned", "Live (same)"));

        (e2e.State.ChannelView, e2e.State.NeedsTextureUpdate) = (ChannelView.Composite, true);
        e2e.Settle();
        Labels().ShouldBe(("Pinned: Dust lanes 100%", "Live (same)"));

        (string, string) Labels() => e2e.Viewer.Split.HalfLabels(DisplayControls.FromState(e2e.State));
    }

    /// <summary>A raw frame has no lanes on either half whatever the dial says, so neither label names them; a stacked picture shown again has them named.</summary>
    [Fact(Timeout = 120_000)]
    public async Task OverARawFrameNoLabelNamesTheLanes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start();
        var stacked = Write(e2e.Folder);
        await OpenAsync(e2e, stacked, ct);
        e2e.Key(InputKey.A);
        e2e.Settle();
        await DarkenAsync(e2e, 1f, ct);
        Labels().ShouldBe(("Pinned", "Live: +Dust lanes 100%"), "premise");

        var mono = DustInARenderTests.Linear(1);
        await OpenAsync(e2e, Write(e2e.Folder, new Image([mono.GetChannelArray(0)], BitDepth.Float32, 1f, 0f, 0f, mono.ImageMeta with { SensorType = SensorType.RGGB }), "raw.fits"), ct);
        e2e.Settle();
        e2e.Viewer.Split.IsOn.ShouldBeTrue("premise");
        Labels().ShouldBe(("Pinned", "Live (same)"));

        await OpenAsync(e2e, stacked, ct);
        e2e.Settle();
        Labels().ShouldBe(("Pinned", "Live: +Dust lanes 100%"));

        (string, string) Labels() => e2e.Viewer.Split.HalfLabels(DisplayControls.FromState(e2e.State));
    }

    // What the pinned half is drawn with (SplitCompareController.ComparisonRendition).
    private static StretchUniforms Pinned(ViewerE2E e2e) => e2e.Viewer.Split.Pinned.ShouldNotBeNull().Stretch;

    // Whether the pinned half has the lanes of this picture as the pinned stretch shows it.
    private static bool PinnedHasLanesOf(ViewerE2E e2e, AstroImageDocument document)
    {
        var drawn = Pinned(e2e);
        return drawn.Dust is { } map && DustInARenderTests.MostApart(map,
            DustMap.Of(document.UnstretchedImage, stars: null, drawn, drawn.ComputePostStretchBackground(document.PerChannelBackground, document.LumaBackground))) == 0f;
    }

    /// <summary>With the stars drawn apart the lanes are those of the picture without them; with one colour on show, which is drawn with its stars, there are none.</summary>
    [Fact(Timeout = 120_000)]
    public async Task OfAStarSplitTheLanesAreThoseOfThePictureWithoutItsStars()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start();
        var document = await OpenAsync(e2e, Write(e2e.Folder), ct);
        document.UnstretchedImage[1, 100, 100].ShouldBe(DustInARenderTests.Linear()[1, 100, 100], 1e-6f, "premise: the file is on the scale it was drawn in");
        document.AttachStars(DustInARenderTests.Stars());
        e2e.State.NeedsTextureUpdate = true;

        await DarkenAsync(e2e, 1f, ct);

        var drawn = e2e.Viewer.Stretches.Picture;
        var background = drawn.ComputePostStretchBackground(document.PerChannelBackground, document.LumaBackground);
        DustInARenderTests.MostApart(drawn.Dust.ShouldNotBeNull(), DustMap.Of(DustInARenderTests.Linear(stars: false), stars: null, drawn, background)).ShouldBeLessThan(1e-3f);

        (e2e.State.ChannelView, e2e.State.NeedsTextureUpdate) = (ChannelView.Green, true);
        e2e.Settle();
        (e2e.Viewer.Stretches.Picture.DustStrength, e2e.Viewer.Stretches.Picture.Dust).ShouldBe((0f, (DustMap?)null));
    }

    /// <summary>Where the dial can do nothing it is dim and says why, and nothing is looked for.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData("three colours", null)]
    [InlineData("one colour", null)]
    [InlineData("raw frame", "needs a stacked picture, not a single raw frame")]
    [InlineData("one channel of three", "needs all channels on show")]
    [InlineData("one colour under a red view", null)]
    public async Task WhereItCanDoNothingTheDialSaysWhy(string kind, string? reason)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start();
        var picture = DustInARenderTests.Linear(kind is "one colour" or "raw frame" or "one colour under a red view" ? 1 : 3);
        if (kind is "raw frame")
        {
            picture = new Image([picture.GetChannelArray(0)], BitDepth.Float32, 1f, 0f, 0f, picture.ImageMeta with { SensorType = SensorType.RGGB });
        }
        var document = await OpenAsync(e2e, Write(e2e.Folder, picture), ct);
        if (kind is "one channel of three" or "one colour under a red view")
        {
            (e2e.State.ChannelView, e2e.State.NeedsTextureUpdate) = (ChannelView.Red, true);
        }

        await DarkenAsync(e2e, 1f, ct);
        e2e.Click(ToolbarAction.Tone);

        (e2e.Viewer.ToneDustSliderState.Enabled, e2e.Viewer.Stretches.Picture.DustStrength > 0f, document.Dust is not null).ShouldBe((reason is null, reason is null, reason is null));
        // A saved file claims the lanes in its name and its text only where they are drawn.
        ViewerController.SuggestedDisplayedFileName(document, e2e.State, "nebula").Contains("_dust", StringComparison.Ordinal).ShouldBe(reason is null);
        ViewerController.RenditionText(document, e2e.State, StretchMode.Linked, starSplitShown: false).ToString().Contains("\"dustLanes\":1", StringComparison.Ordinal).ShouldBe(reason is null);
        Said(e2e).Where(static words => words.StartsWith("needs a stacked picture", StringComparison.Ordinal) || words.StartsWith("needs all channels", StringComparison.Ordinal)).ShouldBe(reason is null ? [] : [reason]);
    }

    private static string[] Said(ViewerE2E e2e)
        => [.. e2e.Viewer.ToneLayoutForTest.Select(static n => n.Node is Layout.Node.Leaf { Content: Layout.Content.Text text } ? text.Value : "")];

    /// <summary>A saved picture has its lanes darker where no frame has looked for them, as from a command line, through either save, and with its stars apart.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ASavedPictureHasItsLanesDarker(bool annotated, bool starsApart)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("dust-save").FullName;
        var source = Write(folder);
        var plain = await SavedAsync(0f);

        var dark = await SavedAsync(1f);

        dark.Lane.ShouldBeLessThan(0.85 * plain.Lane);
        dark.Beside.ShouldBe(plain.Beside, 1.5);

        async Task<(double Lane, double Beside)> SavedAsync(float amount)
        {
            var document = (await AstroImageDocument.OpenAsync(source, cancellationToken: ct)).ShouldNotBeNull();
            if (starsApart)
            {
                document.AttachStars(DustInARenderTests.Stars());
            }
            var state = new ViewerState { ShowGrid = false, ShowOverlays = false, ShowStarOverlay = false, StretchMode = StretchMode.Linked, DustAmount = amount };
            var target = Path.Combine(folder, $"{amount}.png");
            await (annotated ? AnnotatedRasterExport.WriteAsync(document, state, target, AnnotatedRasterFormat.Png, cancellationToken: ct)
                : ViewerController.WriteDisplayedRasterAsync(document, state, target, DisplayRasterFormat.Png8, ct));
            document.LacksDust(ViewerController.DisplayedRendition(document, state).Stretch, starless: starsApart).ShouldBeFalse("they were looked for in the picture that is saved");
            return DustInARenderTests.LaneIn(PngReader.Decode(await File.ReadAllBytesAsync(target, ct)));
        }
    }

    /// <summary>The annotated save neutralises the background before it works out the curve's pivot and looks for the lanes, as a frame does: a document nobody has shown saves as one that has been.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AnAnnotatedSaveOfADocumentNobodyHasShownIsThatOfAShownOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("dust-save-fresh").FullName;
        var source = Write(folder);

        var fresh = await SavedAsync(neutralised: false);
        var shown = await SavedAsync(neutralised: true);

        fresh.AsSpan().SequenceEqual(shown).ShouldBeTrue("the background is neutralised before anything is worked out from it");

        async Task<byte[]> SavedAsync(bool neutralised)
        {
            var document = (await AstroImageDocument.OpenAsync(source, cancellationToken: ct)).ShouldNotBeNull();
            var state = new ViewerState { ShowGrid = false, ShowOverlays = false, ShowStarOverlay = false, StretchMode = StretchMode.Linked, CurvesBoost = 1f, DustAmount = 1f };
            if (neutralised)
            {
                ViewerActions.NeutraliseBackground(document, state);
            }
            var target = Path.Combine(folder, $"{neutralised}.png");
            await AnnotatedRasterExport.WriteAsync(document, state, target, AnnotatedRasterFormat.Png, cancellationToken: ct);
            return PngReader.Decode(await File.ReadAllBytesAsync(target, ct)).Pixels.ToArray();
        }
    }

    /// <summary>What the Foraxx palette learns of a picture changes how it is shown. The lanes are looked for once it has, or they would be looked for twice.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TheLanesAreLookedForOnceThePaletteKnowsThePicture()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start();
        var document = await OpenAsync(e2e, await ViewerPaletteTests.WriteAsync(e2e.Folder), ct);
        document.PlaneBudgetBytes = 0;
        document.ReleasePlanesAfterLoad();
        document.ResidentPlaneBytes.ShouldBe(0, "premise: the palette has to read its pixels");

        await document.ReloadGate.WaitAsync(ct);
        ViewerActions.ChooseStretchLink(e2e.State, StretchMode.Foraxx);
        e2e.State.DustAmount = 1f;
        e2e.Frame();
        e2e.Viewer.DustSearch.IsCompleted.ShouldBeTrue("nobody looks for them yet");
        document.ReloadGate.Release();

        await e2e.PumpWhenAskedAsync(() => e2e.Viewer.Stretches.Picture is { Lines.IsNone: false, Dust: not null } && !LacksDust(e2e), "the look with its lanes", ct);
        e2e.Settle();
    }
}

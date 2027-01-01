using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using Shouldly;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The viewer's before / after once an enhance has changed the pixels (docs/plans/before-after-slider.md): the left half is the picture as it was
/// on screen before, whatever the file, the enhance and the view; and it costs one picture on the card while somebody compares, and nothing else.
/// </summary>
/// <remarks>Every picture here is drawn by <see cref="CardStandIn"/> from what the viewer uploaded, so a half drawn from the wrong pixels, by the wrong
/// layout or with the other picture's stretch is another picture.</remarks>
[Collection("Viewer")]
public sealed class ViewerBeforeAfterTests
{
    private const int W = 240;
    private const int H = 160;

    // What the camera makes of white: the balance that undoes it is (2, 1, 1.5).
    private static readonly float[] s_cast = [0.5f, 1f, 1f / 1.5f];

    public static TheoryData<string, float> Cases()
    {
        var cases = new TheoryData<string, float>();
        foreach (var kind in (string[])["balanced", "plain", "stars apart", "raw mosaic", "cropped", "one channel", "split on first", "one plane"])
        {
            cases.Add(kind, 1f);
            cases.Add(kind, 1.5f);
        }
        return cases;
    }

    [Theory(Timeout = 120_000)]
    [MemberData(nameof(Cases))]
    public async Task TheLeftHalfIsThePictureAsItWasBeforeTheEnhance(string kind, float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(dpi, starsApart: kind == "stars apart");
        await OpenAsync(e2e, Write(e2e, kind), ct);
        if (kind == "cropped")
        {
            e2e.Key(InputKey.C, InputModifier.Shift);
            await e2e.PumpUntilAsync(() => e2e.State.DisplayCrop is not null, "the crop", ct);
        }
        else if (kind == "one channel")
        {
            e2e.State.ChannelView = ChannelView.Blue;
            e2e.State.NeedsTextureUpdate = true;
            e2e.Frame();
        }

        var before = Look(e2e);
        if (kind == "split on first")
        {
            e2e.Key(InputKey.A);
        }

        await EnhanceAsync(e2e, ct);
        if (!e2e.Viewer.Split.IsOn)
        {
            e2e.Key(InputKey.A);
        }

        await e2e.PumpUntilAsync(() => Divider(e2e) is not null, "the divider", ct);
        e2e.Viewer.Split.Mode.ShouldBe(SplitCompare.BeforePixels);
        var halves = Look(e2e);
        var divider = Divider(e2e) ?? throw new InvalidOperationException("no divider");
        e2e.Key(InputKey.A);
        var after = Look(e2e);

        ShouldBeTheSame(halves, before, e2e, 0f, divider, "the left half against the picture before the enhance");
        ShouldBeTheSame(halves, after, e2e, divider, float.MaxValue, "the right half against the enhanced picture");
        Differing(before, after, e2e, 0f, divider).Count.ShouldBeGreaterThan(1000, "the enhance shows, or equal halves would prove nothing");
    }

    [Theory(Timeout = 120_000)]
    [InlineData("balanced", 1f)]
    [InlineData("balanced", 1.5f)]
    [InlineData("stars apart", 1f)]
    [InlineData("plain", 1f)]
    [InlineData("raw mosaic", 1f)]
    public async Task ADialMovesBothHalvesAndTurningTheEnhanceOffShowsTheOriginalAgain(string kind, float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(dpi, starsApart: kind == "stars apart");
        await OpenAsync(e2e, Write(e2e, kind), ct);
        var opened = Look(e2e);
        await EnhanceAsync(e2e, ct);
        e2e.Key(InputKey.A);
        await e2e.PumpUntilAsync(() => Divider(e2e) is not null, "the divider", ct);

        var (mode, boost, sky) = (e2e.State.StretchMode, e2e.State.CurvesBoost, e2e.State.BackgroundNeutralizationMethod);
        (e2e.State.StretchMode, e2e.State.CurvesBoost, e2e.State.BackgroundNeutralizationMethod) = (StretchMode.Luma, 0.8f, BackgroundNeutralizationMethod.MinPivot);
        var halves = Look(e2e);
        var divider = Divider(e2e) ?? throw new InvalidOperationException("no divider");

        e2e.Key(InputKey.E);
        await e2e.PumpUntilAsync(() => !e2e.State.IsEnhanced && !e2e.State.NeedsTextureUpdate, "the original", ct);
        e2e.Viewer.Split.IsOn.ShouldBeFalse("nothing is left to compare with");
        var original = Look(e2e);
        ShouldBeTheSame(halves, original, e2e, 0f, divider, "the left half against the original under the dials as they stand");
        Differing(original, opened, e2e, 0f, divider).Count.ShouldBeGreaterThan(1000, "the dials show");

        (e2e.State.StretchMode, e2e.State.CurvesBoost, e2e.State.BackgroundNeutralizationMethod) = (mode, boost, sky);
        ShouldBeTheSame(Look(e2e), opened, e2e, 0f, float.MaxValue, "the original against itself as it was opened");
    }

    // The sky levelled or not, chosen while comparing, under the one stretch for all colours (one for each colour levels their skies by itself). N is the switch.
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSwitchForTheSkyMovesBothHalves(bool on)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(1f);
        (e2e.State.StretchMode, e2e.State.BackgroundNeutralizationEnabled) = (StretchMode.Linked, !on);
        await OpenAsync(e2e, Write(e2e, "plain"), ct);
        e2e.State.StretchMode = StretchMode.Linked;
        await EnhanceAsync(e2e, ct);
        e2e.Key(InputKey.A);
        await e2e.PumpUntilAsync(() => Divider(e2e) is not null, "the divider", ct);
        var until = Look(e2e);
        var divider = Divider(e2e) ?? throw new InvalidOperationException("no divider");

        e2e.Key(InputKey.N);
        e2e.State.BackgroundNeutralizationEnabled.ShouldBe(on, "premise: the key is the switch");
        var halves = Look(e2e);

        Differing(halves, until, e2e, 0f, divider).Count.ShouldBeGreaterThan(1000, "it shows on the left");
        Differing(halves, until, e2e, divider, float.MaxValue).Count.ShouldBeGreaterThan(1000, "and on the right");
        e2e.Key(InputKey.E);
        await e2e.PumpUntilAsync(() => !e2e.State.IsEnhanced && !e2e.State.NeedsTextureUpdate, "the original", ct);
        ShouldBeTheSame(halves, Look(e2e), e2e, 0f, divider, "the left half against the original by itself");
    }

    /// <summary>The stars that Calibrate measures on the enhanced picture are the original's too, so its balance is, in a comparison and once Enhance is off.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABalanceMeasuredOnTheEnhancedPictureIsTheOriginalsToo(bool comparing)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(1f);
        await OpenAsync(e2e, Write(e2e, "plain"), ct);
        var opened = Look(e2e);
        await EnhanceAsync(e2e, ct);
        var enhanced = e2e.Controller.Document.ShouldNotBeNull();
        (enhanced.ColorCalibration, enhanced.IsColourInPixels).ShouldBe((null, false), "premise: nothing has balanced it yet");
        if (comparing)
        {
            e2e.Key(InputKey.A);
            await e2e.PumpUntilAsync(() => Divider(e2e) is not null, "the divider", ct);
        }

        enhanced.InheritColorCalibration((1f / s_cast[0], 1f, 1f / s_cast[2]), summary: null);
        e2e.State.ColorCalibrationEnabled = true;
        var calibrated = Look(e2e);
        var divider = Divider(e2e);
        e2e.Key(InputKey.E);
        await e2e.PumpUntilAsync(() => !e2e.State.IsEnhanced && !e2e.State.NeedsTextureUpdate, "the original", ct);
        var original = Look(e2e);

        if (divider is { } x)
        {
            ShouldBeTheSame(calibrated, original, e2e, 0f, x, "the left half against the original by itself");
        }
        e2e.Controller.Document.ShouldNotBeNull().ColorCalibration.ShouldBe(enhanced.ColorCalibration);
        Differing(original, opened, e2e, 0f, float.MaxValue).Count.ShouldBeGreaterThan(1000, "the balance shows");
    }

    /// <summary>The enhance of a crop is numbered from the crop's corner and the picture from before from its own, and the grid lies on the sky of both.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheGridLiesOnTheSkyInBothHalvesOfACrop(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(dpi);
        var path = Path.Combine(e2e.Folder, "solved.fits");
        const double ra = 5.5, dec = -5.4;
        new Image(Scene(border: 16, 0f), BitDepth.Float32, 1f, 0f, 0f, new ImageMeta { Instrument = "drawn", SensorType = SensorType.Color, FrameType = FrameType.Light, TargetRA = double.NaN, TargetDec = double.NaN })
            .WriteToFitsFile(path, new WCS(ra, dec) { CRPix1 = W / 2, CRPix2 = H / 2, CD1_1 = -0.001, CD1_2 = 0.0002, CD2_1 = 0.0002, CD2_2 = 0.001 });
        await OpenAsync(e2e, path, ct);
        e2e.Key(InputKey.C, InputModifier.Shift);
        await e2e.PumpUntilAsync(() => e2e.State.DisplayCrop is not null, "the crop", ct);
        await EnhanceAsync(e2e, ct);
        e2e.State.ShowGrid = true;
        e2e.Key(InputKey.A);
        await e2e.PumpUntilAsync(() => Divider(e2e) is not null, "the divider", ct);
        e2e.Frame();

        var (picture, before) = (e2e.Viewer.Grids.Picture.ShouldNotBeNull(), e2e.Viewer.Grids.Before.ShouldNotBeNull());
        before.CRPix1.ShouldNotBe(picture.CRPix1, "premise: two numberings");
        var (quad, beforeQuad) = e2e.Viewer.Quads;
        var size = e2e.Controller.Document.ShouldNotBeNull().UnstretchedImage;
        foreach (var (atRa, atDec) in ((double, double)[])[(ra, dec), (ra + 0.004, dec + 0.03), (ra - 0.003, dec - 0.05)])
        {
            var (x, y) = picture.SkyToPixel(atRa, atDec) ?? throw new InvalidOperationException("off the picture");
            var (bx, by) = before.SkyToPixel(atRa, atDec) ?? throw new InvalidOperationException("off the picture from before");
            (beforeQuad.X + ((bx + 0.5) * beforeQuad.Width / W)).ShouldBe(quad.X + ((x + 0.5) * quad.Width / size.Width), 0.05, "across");
            (beforeQuad.Y + ((by + 0.5) * beforeQuad.Height / H)).ShouldBe(quad.Y + ((y + 0.5) * quad.Height / size.Height), 0.05, "down");
        }
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task AnotherChannelChosenWhileComparingIsShownOnBothHalves(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(dpi);
        await OpenAsync(e2e, Write(e2e, "balanced"), ct);
        var colours = Look(e2e);
        await EnhanceAsync(e2e, ct);
        e2e.Key(InputKey.A);
        await e2e.PumpUntilAsync(() => Divider(e2e) is not null, "the divider", ct);

        await ChooseAsync(e2e, ChannelView.Blue, ct);
        var blueHalves = Look(e2e);
        var divider = Divider(e2e) ?? throw new InvalidOperationException("no divider");
        e2e.Viewer.Card.Bytes.Before.ShouldBe(PlaneBytes, "one channel on show is one plane from before");
        await ChooseAsync(e2e, ChannelView.Composite, ct);
        ShouldBeTheSame(Look(e2e), colours, e2e, 0f, divider, "all three again");
        e2e.Viewer.Card.Bytes.Before.ShouldBe(3 * PlaneBytes);

        await ChooseAsync(e2e, ChannelView.Blue, ct);
        e2e.Key(InputKey.E);
        await e2e.PumpUntilAsync(() => !e2e.State.IsEnhanced && !e2e.State.NeedsTextureUpdate, "the original", ct);
        ShouldBeTheSame(blueHalves, Look(e2e), e2e, 0f, divider, "the original's blue");
    }

    // The switch for the balance does nothing to an enhanced picture that holds it, so it takes nothing from the other half either.
    [Fact(Timeout = 120_000)]
    public async Task TheSwitchForTheBalanceLeavesBothHalvesBalancedWhereThePixelsHoldIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(1f);
        await OpenAsync(e2e, Write(e2e, "balanced"), ct);
        await EnhanceAsync(e2e, ct);
        e2e.Controller.Document.ShouldNotBeNull().IsColourInPixels.ShouldBeTrue("the case this is about");
        e2e.Key(InputKey.A);
        await e2e.PumpUntilAsync(() => Divider(e2e) is not null, "the divider", ct);
        var on = Look(e2e);

        e2e.State.ColorCalibrationEnabled = false;

        ShouldBeTheSame(Look(e2e), on, e2e, 0f, float.MaxValue, "both halves with the switch off");
    }

    // The owner's word of 1 January 2027: "paramount is that we dont keep too many copies of the same image data around".
    [Theory(Timeout = 120_000)]
    [InlineData("balanced", 1, 2, 3)]
    [InlineData("stars apart", 1, 4, 5)]
    public async Task APictureIsHeldNoMoreOftenThanItIsShown(string kind, int opened, int enhanced, int comparing)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(1f, starsApart: kind == "stars apart");
        await OpenAsync(e2e, Write(e2e, kind), ct);
        var original = e2e.Controller.Document.ShouldNotBeNull();
        InMemory(original).ShouldBe(opened);

        await EnhanceAsync(e2e, ct);
        var result = e2e.Controller.Document.ShouldNotBeNull();
        result.ShouldNotBeSameAs(original);
        await original.PlanesGoing;
        original.ResidentPlaneBytes.ShouldBe(0, "the original's pixels went back to its file");
        e2e.Viewer.Card.Bytes.Before.ShouldBe(0, "nobody compares");
        Copies().ShouldBe(enhanced);

        for (var press = 0; press < 2; press++)
        {
            e2e.Key(InputKey.A);
            await e2e.PumpUntilAsync(() => Divider(e2e) is not null, "the divider", ct);
            e2e.Viewer.Card.Bytes.Before.ShouldBe(3 * PlaneBytes, "one picture on the card");
            await original.PlanesGoing;
            original.ResidentPlaneBytes.ShouldBe(0, "and only there");
            Copies().ShouldBe(comparing);

            e2e.Key(InputKey.A);
            e2e.Viewer.Card.Bytes.Before.ShouldBe(0, "nobody compares any more");
            Copies().ShouldBe(enhanced);
        }

        int Copies() => InMemory(original) + InMemory(result) + (int)((e2e.Viewer.Card.Bytes.Picture + e2e.Viewer.Card.Bytes.Before + e2e.Viewer.Card.Bytes.Stars) / (3 * PlaneBytes));

        static int InMemory(AstroImageDocument document)
            => (int)((document.ResidentPlaneBytes + (document.StarSplit is { } split ? PlaneResidencyPolicy.FootprintBytes(split.Stars) : 0)) / (3 * PlaneBytes));
    }

    // The read of the original ends when nobody waits for it any more: A was pressed again, or another picture is open.
    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReadThatNobodyWaitsForAnyMoreLeavesNothingBehind(bool anotherFile)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(1f);
        await OpenAsync(e2e, Write(e2e, "balanced"), ct);
        var original = e2e.Controller.Document.ShouldNotBeNull();
        await EnhanceAsync(e2e, ct);

        await original.ReloadGate.WaitAsync(ct);
        e2e.Key(InputKey.A);
        e2e.Frame();
        Divider(e2e).ShouldBeNull("its pixels are not here yet");
        if (anotherFile)
        {
            await OpenAsync(e2e, Write(e2e, "plain", "other.fits"), ct);
        }
        else
        {
            e2e.Key(InputKey.A);
            e2e.State.StatusMessage.ShouldBeNull("nobody waits for pixels");
        }

        original.ReloadGate.Release();
        await e2e.PumpUntilAsync(() => original is { PlaneReloads: 1, PinCount: 0, ResidentPlaneBytes: 0 }, "the original to go back to its file", ct);
        e2e.Viewer.Card.Bytes.Before.ShouldBe(0);
        e2e.Viewer.Split.IsOn.ShouldBeFalse();
    }

    // Its stars are still being looked for, or it is being written to a file, when the enhanced picture takes its place.
    [Fact(Timeout = 120_000)]
    public async Task AnOriginalThatSomebodyStillReadsGoesBackToItsFileWhenTheyAreDone()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(1f);
        await OpenAsync(e2e, Write(e2e, "balanced"), ct);
        var original = e2e.Controller.Document.ShouldNotBeNull();
        using (await original.EnsurePlanesAsync(ct))
        {
            await EnhanceAsync(e2e, ct);
            original.ResidentPlaneBytes.ShouldBe(3 * PlaneBytes, "they are being read");
        }

        await e2e.PumpUntilAsync(() => original.ResidentPlaneBytes == 0, "the original to go back to its file", ct);
    }

    // Off at once, while the original's planes are on their way out, or after they have gone: it is on show as it was after its open.
    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOriginalBackOnShowKeepsItsPlanesAsAfterItsOpen(bool atOnce)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(1f);
        await OpenAsync(e2e, Write(e2e, "balanced"), ct);
        var opened = Look(e2e);
        var original = e2e.Controller.Document.ShouldNotBeNull();
        await EnhanceAsync(e2e, ct);
        if (!atOnce)
        {
            await e2e.PumpUntilAsync(() => original.ResidentPlaneBytes == 0, "the original to go back to its file", ct);
        }

        e2e.Key(InputKey.E);
        await e2e.PumpUntilAsync(() => !e2e.State.IsEnhanced && !e2e.State.NeedsTextureUpdate, "the original", ct);

        ShouldBeTheSame(Look(e2e), opened, e2e, 0f, float.MaxValue, "the original");
        await original.PlanesGoing;
        original.ResidentPlaneBytes.ShouldBe(3 * PlaneBytes, "a channel is shown from them without a read");
    }

    // A large master holds no planes once it is open. The way back from an enhance has to read them, and leaves it as its open did.
    [Fact(Timeout = 120_000)]
    public async Task AnOriginalOverTheBudgetHoldsNoPlanesOnceItIsBackOnShow()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(1f);
        await OpenAsync(e2e, Write(e2e, "balanced"), ct);
        var opened = Look(e2e);
        var original = e2e.Controller.Document.ShouldNotBeNull();
        original.PlaneBudgetBytes = 1;
        await EnhanceAsync(e2e, ct);

        e2e.Key(InputKey.E);
        await e2e.PumpUntilAsync(() => !e2e.State.IsEnhanced && !e2e.State.NeedsTextureUpdate, "the original", ct);

        ShouldBeTheSame(Look(e2e), opened, e2e, 0f, float.MaxValue, "the original");
        original.ResidentPlaneBytes.ShouldBe(0, "the card has them");
    }

    [Fact(Timeout = 120_000)]
    public async Task ASplitThatIsOnTakesTheTexturesOverInsteadOfReadingThePictureOnceMore()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(1f);
        await OpenAsync(e2e, Write(e2e, "balanced"), ct);
        var original = e2e.Controller.Document.ShouldNotBeNull();
        e2e.Key(InputKey.A);

        await EnhanceAsync(e2e, ct);

        Divider(e2e).ShouldNotBeNull();
        (e2e.Viewer.Card.Retentions, e2e.Viewer.Card.BeforeUploads, original.PlaneReloads).ShouldBe((1, 0, 0));
    }

    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACardWithNoRoomForTheSecondPictureSaysSoAndTheNextPressTriesAgain(bool splitFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(1f);
        await OpenAsync(e2e, Write(e2e, "balanced"), ct);
        var before = Look(e2e);
        e2e.Viewer.Card.HasNoRoom = true;
        if (splitFirst)
        {
            e2e.Key(InputKey.A);
        }

        await EnhanceAsync(e2e, ct);
        if (!splitFirst)
        {
            e2e.Key(InputKey.A);
        }

        await e2e.PumpUntilAsync(() => !e2e.Viewer.Split.IsOn, "the split to go off", ct);
        e2e.State.StatusMessage.ShouldBe("Not enough memory to show the picture from before. Close other programs, then try again.");
        e2e.Viewer.CompareDimForTest.ShouldBeFalse("there is a picture to compare with, so the button says so");

        e2e.Viewer.Card.HasNoRoom = false;
        e2e.Key(InputKey.A);
        await e2e.PumpUntilAsync(() => Divider(e2e) is not null, "the divider", ct);
        ShouldBeTheSame(Look(e2e), before, e2e, 0f, Divider(e2e) ?? 0f, "the left half");
    }

    [Fact(Timeout = 120_000)]
    public async Task AnOriginalWrittenAnewMeanwhileIsSaidToBeGoneAndTheEnhancedPictureStays()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(1f);
        var path = Write(e2e, "balanced");
        await OpenAsync(e2e, path, ct);
        await EnhanceAsync(e2e, ct);
        var enhanced = Look(e2e);
        Write(e2e, "plain", Path.GetFileName(path), level: 0.002f);

        e2e.Key(InputKey.A);
        await e2e.PumpUntilAsync(() => !e2e.Viewer.Split.IsOn, "the split to go off", ct);
        e2e.State.StatusMessage.ShouldNotBeNull().ShouldContain("nebula.fits changed on disk");

        e2e.Key(InputKey.E);
        await e2e.PumpUntilAsync(() => e2e.State.StatusMessage is { } said && said.StartsWith("Cannot revert", StringComparison.Ordinal), "the refusal", ct);
        e2e.State.StatusMessage.ShouldNotBeNull().ShouldContain("nebula.fits changed on disk");
        e2e.State.IsEnhanced.ShouldBeTrue("the button says what is on show");
        ShouldBeTheSame(Look(e2e), enhanced, e2e, 0f, float.MaxValue, "the enhanced picture");

        e2e.State.RequestedFilePath = path;
        await e2e.PumpUntilAsync(() => !e2e.State.IsEnhanced && e2e.IsShowing(path), "the new file", ct);
        Differing(Look(e2e), enhanced, e2e, 0f, float.MaxValue).Count.ShouldBeGreaterThan(1000, "the file as it is now, not the one it was");
    }

    private const long PlaneBytes = (long)W * H * sizeof(float);

    private static ViewerE2E Start(float dpi, bool starsApart = false)
    {
        var e2e = ViewerE2E.Start(dpi, (uint)(700 * dpi), (uint)(520 * dpi));
        (e2e.State.ShowFileList, e2e.State.ShowInfoPanel) = (false, false);
        e2e.Controller.EnhancePipeline = new SharpenPipeline(starRemover: starsApart ? new DrawnEnhancer("Drawn/Starless", Opened) : null,
            denoiser: new DrawnEnhancer("Drawn/Smooth", Smoothed), gradientCorrector: new DrawnEnhancer("Drawn/Flat", Flattened));
        return e2e;
    }

    /// <summary>A channel chosen and taken back again before the original's pixels were read for it: the card still shows what it has, and the read leaves no pixels behind.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AChannelTakenBackBeforeItsPixelsWereReadLeavesNothingBehind()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(1f);
        await OpenAsync(e2e, Write(e2e, "balanced"), ct);
        var original = e2e.Controller.Document.ShouldNotBeNull();
        await EnhanceAsync(e2e, ct);
        e2e.Key(InputKey.A);
        await e2e.PumpUntilAsync(() => Divider(e2e) is not null, "the divider", ct);
        await original.PlanesGoing;
        var reads = original.PlaneReloads;

        await original.ReloadGate.WaitAsync(ct);
        (e2e.State.ChannelView, e2e.State.NeedsTextureUpdate) = (ChannelView.Blue, true);
        e2e.Frame();
        Divider(e2e).ShouldBeNull("that channel's pixels are not here yet");
        (e2e.State.ChannelView, e2e.State.NeedsTextureUpdate) = (ChannelView.Composite, true);
        e2e.Frame();
        Divider(e2e).ShouldNotBeNull("the card still has the colours");
        e2e.State.StatusMessage.ShouldBeNull("nobody waits for pixels");

        original.ReloadGate.Release();
        await e2e.PumpUntilAsync(() => original is { PinCount: 0, ResidentPlaneBytes: 0 } && original.PlaneReloads == reads + 1, "the original to go back to its file", ct);
    }

    // ---- a window that draws only when it is asked to

    /// <summary>
    /// What is read or worked out beside the frames asks for a redraw as it ends. One that ended while a frame was being drawn had that cleared with the frame's own, and
    /// under a moving mouse the next frame repainted the readout alone: the picture from before came on show when the mouse left the picture.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task WhatAnotherThreadAsksForWhileAFrameIsDrawnGetsAWholeFrameOfItsOwn()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(1f);
        e2e.State.ShowInfoPanel = true; // which has the values under the pointer
        await OpenAsync(e2e, Write(e2e, "plain"), ct);
        var area = e2e.Viewer.ImageArea;
        var (x, y) = (area.X + (area.Width / 2f), area.Y + (area.Height / 2f));
        e2e.Pointer(new InputEvent.MouseMove(x, y));
        e2e.Settle();
        // No await from here on: every frame and every move is on the one thread, as in the program.
        e2e.Pointer(new InputEvent.MouseMove(x + 4f, y)).ShouldBeTrue();
        e2e.Loop.Ask().ShouldBeTrue();
        e2e.Loop.Draw(meanwhile: () => e2e.State.NeedsRedraw = true);
        e2e.Loop.Repainted.ShouldNotBeEmpty("premise: a move over the picture repaints the readout alone");

        e2e.Pointer(new InputEvent.MouseMove(x + 8f, y)).ShouldBeTrue();
        e2e.Loop.Ask().ShouldBeTrue("that frame may have been drawn without it");
        e2e.Loop.Draw();
        e2e.Loop.Repainted.ShouldBeEmpty("nobody has said what changed");
        e2e.Loop.Ask().ShouldBeFalse("once");
    }

    /// <summary>Until the redraw question came to be the loop's own, a step of the divider repainted the whole window: the router asks for a frame after every step of a drag, and nobody asked what the step had said.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task AStepOfTheDividerRepaintsTheStripItCrossed(float dpi)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(dpi);
        await OpenAsync(e2e, Write(e2e, "balanced"), ct);
        await EnhanceAsync(e2e, ct);
        e2e.Key(InputKey.A);
        await e2e.PumpUntilAsync(() => Divider(e2e) is not null, "the divider", ct);

        Looks.EachStepOfTheDividerRepaintsItsStripAlone(e2e.Loop, e2e.Pointer, e2e.Viewer, () => e2e.State.NeedsRedraw = true);
    }

    /// <summary>Each picture comes on show by itself, and for no more frames than there is something new to see: the file is picked up in one and shown in the next, an enhance
    /// reports its progress, and each half comes with the frame that finds its pixels.</summary>
    [Fact(Timeout = 120_000)]
    public async Task EachPictureComesOnShowWithoutAMoveOfTheMouse()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(1f);
        var path = Write(e2e, "balanced");
        e2e.Host.HandleDropFile(path);
        await ShowsAsync(() => e2e.IsShowing(path) && !e2e.State.NeedsTextureUpdate, "the file", most: 4);

        e2e.Key(InputKey.E);
        await ShowsAsync(() => e2e.State is { IsEnhanced: true, IsEnhancing: false, NeedsTextureUpdate: false }, "the enhanced picture", most: 12);
        e2e.Key(InputKey.A);
        await ShowsAsync(() => Divider(e2e) is not null, "the two halves", most: 4);
        e2e.Key(InputKey.A);
        e2e.Key(InputKey.E);
        await ShowsAsync(() => e2e.State is { IsEnhanced: false, NeedsTextureUpdate: false }, "the original", most: 4);

        async Task ShowsAsync(Func<bool> shown, string what, int most)
            => (await e2e.PumpWhenAskedAsync(shown, what, ct)).ShouldBeLessThanOrEqualTo(most, $"frames until {what} is on show");
    }

    /// <summary>Nothing on the window changes while a file is read, so nothing is drawn: it was, at the display's rate. Another file that is asked for meanwhile is not kept waiting.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AWindowIsQuietWhileAFileIsRead()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(1f);
        var (slow, next) = (Write(e2e, "balanced"), Write(e2e, "plain", "other.fits"));
        await OpenAsync(e2e, slow, ct);
        var held = e2e.Controller.Document.ShouldNotBeNull();
        await OpenAsync(e2e, next, ct);
        held.LetPlanesGo();
        await held.PlanesGoing;
        await held.ReloadGate.WaitAsync(ct);

        e2e.Host.HandleDropFile(slow);
        e2e.Host.WantsFrame().ShouldBeTrue("a file is asked for, and a frame picks that up");
        e2e.Settle();
        e2e.Controller.IsLoadPending.ShouldBeTrue("it is still being read");
        e2e.Loop.LeftAloneFor.ShouldBe(TimeSpan.Zero, "which the window looks for itself");

        e2e.Host.HandleDropFile(next);
        await e2e.PumpWhenAskedAsync(() => e2e.Controller is { IsLoadPending: false } && e2e.IsShowing(next) && !e2e.State.NeedsTextureUpdate, "the file asked for last", ct);
        held.ReloadGate.Release();
    }

    /// <summary>
    /// Nor while the pixels of the picture on show are read back, which a big one gave up once the card had them: another channel needs them again. The upload is owed
    /// all the while, and asked for a frame after every frame.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AWindowIsQuietWhilePixelsAreReadBack()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = Start(1f);
        await OpenAsync(e2e, Write(e2e, "balanced"), ct);
        var document = e2e.Controller.Document.ShouldNotBeNull();
        document.PlaneBudgetBytes = 0;
        document.ReleasePlanesAfterLoad().ShouldBeTrue("premise: it gives its pixels up");
        await document.ReloadGate.WaitAsync(ct);

        (e2e.State.ChannelView, e2e.State.NeedsTextureUpdate) = (ChannelView.Blue, true);
        e2e.Settle();
        e2e.State.NeedsTextureUpdate.ShouldBeTrue("they are still being read");

        document.ReloadGate.Release();
        await e2e.PumpWhenAskedAsync(() => !e2e.State.NeedsTextureUpdate, "the blue channel", ct);
        document.PlaneReloads.ShouldBe(1);
    }

    private static async Task OpenAsync(ViewerE2E e2e, string path, CancellationToken ct)
    {
        await e2e.OpenAsync(path, ct);
        await MeasuredAsync(e2e, ct);
    }

    private static async Task EnhanceAsync(ViewerE2E e2e, CancellationToken ct)
    {
        e2e.Key(InputKey.E);
        await e2e.PumpUntilAsync(() => e2e.State is { IsEnhanced: true, IsEnhancing: false, NeedsTextureUpdate: false }, "the enhance", ct);
        await MeasuredAsync(e2e, ct);
    }

    // The sky's level is measured once more without the stars when those are found, which moves the stretch a little: a look waits for that.
    private static Task MeasuredAsync(ViewerE2E e2e, CancellationToken ct)
        => e2e.PumpUntilAsync(() => e2e.Controller is { Document.Findings.Stars: not null, IsMeasuringPicture: false }, "the stars", ct);

    private static async Task ChooseAsync(ViewerE2E e2e, ChannelView view, CancellationToken ct)
    {
        e2e.State.ChannelView = view;
        e2e.State.NeedsTextureUpdate = true;
        await e2e.PumpUntilAsync(() => !e2e.State.NeedsTextureUpdate && Divider(e2e) is not null, $"{view}", ct);
    }

    private static float? Divider(ViewerE2E e2e) => Looks.Divider(e2e.Viewer);

    // ---- what is on the window

    private static byte[] Look(ViewerE2E e2e)
    {
        e2e.Viewer.PaintsPicture = true;
        e2e.Frame();
        e2e.Viewer.PaintsPicture = false;
        return e2e.Pixels();
    }

    private static void ShouldBeTheSame(byte[] shown, byte[] expected, ViewerE2E e2e, float from, float to, string what)
        => Looks.ShouldBeTheSame(shown, expected, e2e.Width, e2e.Viewer, from, to, what);

    private static (int Count, int Most, int Asked) Differing(byte[] a, byte[] b, ViewerE2E e2e, float from, float to)
        => Looks.Differing(a, b, e2e.Width, e2e.Viewer, from, to);

    // ---- the picture: a red nebula in a grey sky with a gradient, through a camera that sees green best

    private static string Write(ViewerE2E e2e, string kind, string name = "nebula.fits", float level = 0f)
    {
        var planes = Scene(border: kind == "cropped" ? 16 : 0, level);
        var meta = new ImageMeta
        {
            Instrument = "drawn", SensorType = SensorType.Color, FrameType = FrameType.Light, ExposureDuration = TimeSpan.FromSeconds(60), TargetRA = double.NaN, TargetDec = double.NaN,
            ColourCalibration = kind is "plain" or "raw mosaic" or "one plane" ? null : new ColourCalibration(1f / s_cast[0], 1f, 1f / s_cast[2], ColourCalibrationSource.Spcc),
        };
        var image = kind switch
        {
            "raw mosaic" => new Image([Mosaic(planes)], BitDepth.Float32, 1f, 0f, 0f, meta with { SensorType = SensorType.RGGB }),
            "one plane" => new Image([planes[1]], BitDepth.Float32, 1f, 0f, 0f, meta with { SensorType = SensorType.Monochrome }),
            _ => new Image(planes, BitDepth.Float32, 1f, 0f, 0f, meta),
        };
        var path = Path.Combine(e2e.Folder, name);
        image.WriteToFitsFile(path);
        return path;
    }

    private static float[][,] Scene(int border, float level)
    {
        var random = new Random(11);
        float[][,] planes = [new float[H, W], new float[H, W], new float[H, W]];
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                double dx = (x - 130) / 42.0, dy = (y - 76) / 30.0;
                var glow = 0.0022 * Math.Exp(-0.5 * ((dx * dx) + (dy * dy)));
                var gradient = 0.0009 * x / W;
                double[] light = [gradient + glow, (0.8 * gradient) + (0.25 * glow), (0.6 * gradient) + (0.35 * glow)];
                for (var c = 0; c < 3; c++)
                {
                    planes[c][y, x] = (float)(0.001 + level + light[c] + (2.5e-5 * Gauss(random) / s_cast[c]));
                }
            }
        }

        for (var i = 0; i < 40; i++)
        {
            double sx = random.NextDouble() * W, sy = random.NextDouble() * H, peak = 0.0008 * Math.Pow(random.NextDouble() + 0.02, -1.3);
            for (var y = Math.Max(0, (int)sy - 5); y < Math.Min(H, (int)sy + 6); y++)
            {
                for (var x = Math.Max(0, (int)sx - 5); x < Math.Min(W, (int)sx + 6); x++)
                {
                    var light = (float)(peak * Math.Exp(-(((x - sx) * (x - sx)) + ((y - sy) * (y - sy))) / 3.0));
                    for (var c = 0; c < 3; c++)
                    {
                        planes[c][y, x] += light;
                    }
                }
            }
        }

        for (var c = 0; c < 3; c++)
        {
            for (var y = 0; y < H; y++)
            {
                for (var x = 0; x < W; x++)
                {
                    planes[c][y, x] = y < border || x < border || y >= H - border || x >= W - border ? 0f : planes[c][y, x] * s_cast[c];
                }
            }
        }
        return planes;
    }

    private static double Gauss(Random random) => Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

    private static float[,] Mosaic(float[][,] planes)
    {
        var mosaic = new float[H, W];
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                mosaic[y, x] = planes[(y & 1) + (x & 1)][y, x];
            }
        }
        return mosaic;
    }

    // ---- an enhance that can be seen

    private sealed class DrawnEnhancer(string name, Func<float[,], float[,]> make) : IStarRemover, IDenoiseEnhancer, IGradientCorrector
    {
        public string Name => name;

        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
        {
            var planes = new float[input.ChannelCount][,];
            for (var c = 0; c < planes.Length; c++)
            {
                var plane = new float[input.Height, input.Width];
                input.GetChannelSpan(c).CopyTo(System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref plane[0, 0], plane.Length));
                planes[c] = make(plane);
            }
            return Task.FromResult(new Image(planes, BitDepth.Float32, 1f, 0f, 0f, input.ImageMeta));
        }
    }

    private static float[,] Flattened(float[,] plane) => Each(plane, 0, static (p, y, x, _) => p[y, x] - (0.0005f * x / p.GetLength(1)));

    private static float[,] Smoothed(float[,] plane) => Each(plane, 1, static (p, y, x, reach) => Over(p, y, x, reach, 0f, static (sum, v) => sum + v) / Count(p, y, x, reach));

    // What is no wider than a star goes.
    private static float[,] Opened(float[,] plane)
    {
        var least = Each(plane, 4, static (p, y, x, reach) => Over(p, y, x, reach, float.MaxValue, Math.Min));
        var open = Each(least, 4, static (p, y, x, reach) => Over(p, y, x, reach, float.MinValue, Math.Max));
        return Each(plane, 0, (p, y, x, _) => Math.Min(p[y, x], open[y, x] + 6e-5f));
    }

    private static float[,] Each(float[,] plane, int reach, Func<float[,], int, int, int, float> make)
    {
        var made = new float[plane.GetLength(0), plane.GetLength(1)];
        for (var y = 0; y < made.GetLength(0); y++)
        {
            for (var x = 0; x < made.GetLength(1); x++)
            {
                made[y, x] = make(plane, y, x, reach);
            }
        }
        return made;
    }

    private static float Over(float[,] plane, int y, int x, int reach, float start, Func<float, float, float> add)
    {
        for (var row = Math.Max(0, y - reach); row <= Math.Min(plane.GetLength(0) - 1, y + reach); row++)
        {
            for (var column = Math.Max(0, x - reach); column <= Math.Min(plane.GetLength(1) - 1, x + reach); column++)
            {
                start = add(start, plane[row, column]);
            }
        }
        return start;
    }

    private static int Count(float[,] plane, int y, int x, int reach)
        => (Math.Min(plane.GetLength(0) - 1, y + reach) - Math.Max(0, y - reach) + 1) * (Math.Min(plane.GetLength(1) - 1, x + reach) - Math.Max(0, x - reach) + 1);
}

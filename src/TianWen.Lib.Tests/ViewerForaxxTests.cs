using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Png;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.ColorCalibration;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The Foraxx palette in the viewer (<see cref="ForaxxLook"/>): what it has to know of a picture is read off the pixels beside the frames, in time for a picture that opens
/// in the palette, for both halves of a comparison and for a file that is written, and again where the picture's balance changes.
/// </summary>
[Collection("Viewer")]
public sealed class ViewerForaxxTests : IDisposable
{
    private readonly TempFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    internal static async Task<string> WriteAsync(string folder, PictureColours colours = PictureColours.Auto, bool isMeasured = true)
    {
        var meta = ForaxxLookTests.Osc(isBalanced: false);
        var picture = await ForaxxLookTests.LinearAsync(meta);
        var path = Path.Combine(folder, "nebula.fits");
        new Image([picture.GetChannelArray(0), picture.GetChannelArray(1), picture.GetChannelArray(2)], BitDepth.Float32, picture.MaxValue, picture.MinValue, 0f,
            meta with { Colours = colours, ColourCalibration = isMeasured ? meta.ColourCalibration : null }).WriteToFitsFile(path);
        return path;
    }

    private static void ShouldBeTheWholeLook(StretchUniforms stretch, string what)
    {
        stretch.IsForaxx.ShouldBeTrue(what);
        stretch.Lines.IsNone.ShouldBeFalse($"{what}: its lines are apart");
        stretch.Oxygen.IsNone.ShouldBeFalse($"{what}: its oxygen is lifted");
    }

    /// <summary>A master that says it is to be shown in the palette is, from the first frame that shows it: not first with its lines mixed, and then another picture.</summary>
    [Fact(Timeout = 120_000)]
    public async Task APictureThatOpensInThePaletteHasTheWholeLookFromItsFirstFrame()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(1f);
        var path = await WriteAsync(e2e.Folder, PictureColours.Foraxx);

        e2e.Host.HandleDropFile(path);
        await e2e.PumpWhenAskedAsync(() => e2e.Viewer.Stretches.Picture.IsForaxx, "the picture in the palette", ct);

        ShouldBeTheWholeLook(e2e.Viewer.Stretches.Picture, "the first frame");
    }

    /// <summary>Chosen for a picture that is on show, the palette comes at once, and what it has to know of the picture as soon as that is read, with no move of the mouse.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ChosenThePaletteIsThereAtOnceAndTheLookFollowsByItself()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(1f);
        await OpenAsync(e2e, await WriteAsync(e2e.Folder), ct);
        e2e.Settle();
        e2e.Controller.Document.ShouldNotBeNull().LacksForaxxLook(StretchMode.Foraxx).ShouldBeTrue("nothing is read for a palette that nobody chose");

        ViewerActions.ChooseStretchLink(e2e.State, StretchMode.Foraxx);
        e2e.Frame();
        e2e.Viewer.Stretches.Picture.IsForaxx.ShouldBeTrue();
        e2e.Viewer.Stretches.Picture.Lines.IsNone.ShouldBeTrue("the frame does not wait for the pixels to be read");
        await e2e.PumpWhenAskedAsync(() => !e2e.Viewer.Stretches.Picture.Lines.IsNone, "the look", ct);

        ShouldBeTheWholeLook(e2e.Viewer.Stretches.Picture, "once it is read");
        e2e.Settle();
    }

    /// <summary>A picture whose pixels cannot be read, for its file has gone since, is shown in the palette alone, which is said once: it is not tried again in every frame.</summary>
    [Fact(Timeout = 120_000)]
    public async Task APictureThatCannotBeReadIsNotTriedAgainInEveryFrame()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(1f);
        var path = await WriteAsync(e2e.Folder);
        await OpenAsync(e2e, path, ct);
        var document = e2e.Controller.Document.ShouldNotBeNull();
        document.PlaneBudgetBytes = 0;
        document.ReleasePlanesAfterLoad();
        document.ResidentPlaneBytes.ShouldBe(0, "premise: its pixels are on the card and in the file alone, as a big picture's are");
        File.Delete(path);
        e2e.Settle();

        ViewerActions.ChooseStretchLink(e2e.State, StretchMode.Foraxx);
        await e2e.PumpWhenAskedAsync(() => e2e.State.StatusMessage?.StartsWith("The lines of this picture could not be read for the Foraxx palette: ", StringComparison.Ordinal) is true, "the reason", ct);

        e2e.Settle();
        (e2e.Viewer.Stretches.Picture.IsForaxx, e2e.Viewer.Stretches.Picture.Lines.IsNone).ShouldBe((true, true));
    }

    /// <summary>A big picture's pixels are on the card and in its file alone. They are read back for the palette, and nobody holds them afterwards.</summary>
    [Fact(Timeout = 120_000)]
    public async Task WhatIsReadForThePaletteLeavesNoPixelsBehind()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(1f);
        await OpenAsync(e2e, await WriteAsync(e2e.Folder), ct);
        var document = e2e.Controller.Document.ShouldNotBeNull();
        document.PlaneBudgetBytes = 0;
        document.ReleasePlanesAfterLoad();
        document.ResidentPlaneBytes.ShouldBe(0, "premise");

        ViewerActions.ChooseStretchLink(e2e.State, StretchMode.Foraxx);
        await e2e.PumpWhenAskedAsync(() => !e2e.Viewer.Stretches.Picture.Lines.IsNone, "the look", ct);

        e2e.Settle();
        (document.PinCount, document.ResidentPlaneBytes, document.PlaneReloads).ShouldBe((0, 0L, 1));
    }

    /// <summary>Without a balance measured from the stars it is not known how to take the lines apart; once there is one, they are.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ABalanceThatIsMeasuredLaterTakesTheLinesApart()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(1f);
        await OpenAsync(e2e, await WriteAsync(e2e.Folder, PictureColours.Foraxx, isMeasured: false), ct);
        e2e.Viewer.Stretches.Picture.Lines.IsNone.ShouldBeTrue("premise: nothing says how strongly its colours stand beside each other");
        e2e.Viewer.Stretches.Picture.Oxygen.IsNone.ShouldBeFalse("the rest of the look is there");

        e2e.Controller.Document.ShouldNotBeNull().InheritColorCalibration((0.7f, 1f, 0.9f), new ColorCalibrationSummary("SPCC", 0.7f, 1f, 0.9f, StarCount: 120, WhiteReference: null)
        {
            White = ColourWhite.SunLikeStar,
        }, isNarrowband: true);
        e2e.State.NeedsRedraw = true;
        await e2e.PumpWhenAskedAsync(() => !e2e.Viewer.Stretches.Picture.Lines.IsNone, "the lines apart", ct);

        ShouldBeTheWholeLook(e2e.Viewer.Stretches.Picture, "with the balance");
    }

    /// <summary>
    /// Both halves of a comparison are in the palette, each read off its own pixels, and the one from before holds none of them afterwards: in a picture that opened in the
    /// palette, and where it is chosen while the two stand side by side.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothHalvesOfAComparisonHaveTheWholeLook(bool fromTheStart)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(1f);
        e2e.Controller.EnhancePipeline = new SharpenPipeline(denoiser: new Halved());
        await OpenAsync(e2e, await WriteAsync(e2e.Folder, fromTheStart ? PictureColours.Foraxx : PictureColours.Auto), ct);
        var original = e2e.Controller.Document.ShouldNotBeNull();

        e2e.Key(InputKey.E);
        await e2e.PumpWhenAskedAsync(() => e2e.State is { IsEnhanced: true, IsEnhancing: false, NeedsTextureUpdate: false }, "the enhance", ct);
        e2e.Key(InputKey.A);
        if (!fromTheStart)
        {
            await e2e.PumpWhenAskedAsync(() => Looks.Divider(e2e.Viewer) is not null, "the comparison", ct);
            original.LacksForaxxLook(StretchMode.Foraxx).ShouldBeTrue("premise: nobody has read it of the picture from before");
            ViewerActions.ChooseStretchLink(e2e.State, StretchMode.Foraxx);
        }

        await e2e.PumpWhenAskedAsync(() => Looks.Divider(e2e.Viewer) is not null && e2e.Viewer.Stretches is { Before.Lines.IsNone: false, Picture.Lines.IsNone: false }, "both halves", ct);

        ShouldBeTheWholeLook(e2e.Viewer.Stretches.Picture, "the enhanced half");
        ShouldBeTheWholeLook(e2e.Viewer.Stretches.Before, "the half from before");
        e2e.Viewer.Stretches.Before.ShouldNotBe(e2e.Viewer.Stretches.Picture, "each goes by its own pixels");
        await original.PlanesGoing;
        (original.PinCount, original.ResidentPlaneBytes).ShouldBe((0, 0L));
    }

    /// <summary>A saved picture has the whole look where no frame has read it, as from a command line: it is the one saved of a picture that is on show in it.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASavedPictureHasTheWholeLook(bool annotated)
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = _folders.Create("foraxx-").FullName;
        var source = await WriteAsync(folder);
        var state = new ViewerState { StretchMode = StretchMode.Foraxx, ShowGrid = false, ShowOverlays = false, ShowStarOverlay = false };
        var onShow = (await AstroImageDocument.OpenAsync(source, cancellationToken: ct)).ShouldNotBeNull();
        await onShow.ReadForaxxLookAsync(StretchMode.Foraxx, cancellationToken: ct);
        ShouldBeTheWholeLook(onShow.ComputeStretchUniforms(StretchMode.Foraxx, state.StretchParameters), "premise: the picture on show");
        var fresh = (await AstroImageDocument.OpenAsync(source, cancellationToken: ct)).ShouldNotBeNull();
        fresh.LacksForaxxLook(StretchMode.Foraxx).ShouldBeTrue("premise: nobody has read it");

        var (expected, saved) = (await SavedAsync(onShow, "a.png"), await SavedAsync(fresh, "b.png"));

        saved.SequenceEqual(expected).ShouldBeTrue("the two files show one picture");

        async Task<byte[]> SavedAsync(AstroImageDocument document, string name)
        {
            var target = Path.Combine(folder, name);
            await (annotated ? AnnotatedRasterExport.WriteAsync(document, state, target, AnnotatedRasterFormat.Png, cancellationToken: ct)
                : ViewerController.WriteDisplayedRasterAsync(document, state, target, DisplayRasterFormat.Png8, ct));
            return PngReader.Decode(await File.ReadAllBytesAsync(target, ct)).Pixels.ToArray();
        }
    }

    /// <summary>
    /// The Background popover's sky readout is measured from the zero the picture is drawn from: with the lines apart the picture has a darkest value of its own.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task TheSkyReadoutIsMeasuredFromTheZeroTheLookIsDrawnFrom()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(1f);
        await OpenAsync(e2e, await WriteAsync(e2e.Folder, PictureColours.Foraxx), ct);
        var document = e2e.Controller.Document.ShouldNotBeNull();
        e2e.State.BackgroundNeutralizationMethod = BackgroundNeutralizationMethod.Mean;
        document.ComputeBackgroundNeutralization(BackgroundNeutralizationMethod.Mean, e2e.State.ColorCalibrationEnabled);
        e2e.State.BackgroundNeutralizationEnabled = true;
        e2e.Click(ToolbarAction.BackgroundNeutralize);
        e2e.Settle();

        var stretch = e2e.Viewer.Stretches.Picture;
        var sky = document.PerChannelBackground;
        var without = stretch with { BackgroundNeutralization = (1f, 1f, 1f) };
        var expected = $"sky RGB {Levels(without, shifted: true)} to {Levels(stretch, shifted: true)}";
        expected.ShouldNotBe($"sky RGB {Levels(without, shifted: false)} to {Levels(stretch, shifted: false)}", "premise: the shift moves a level");

        e2e.Viewer.BackgroundLayoutForTest
            .Select(static n => n.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value: var said } } ? said : null)
            .Single(static said => said?.StartsWith("sky RGB ", StringComparison.Ordinal) is true)
            .ShouldBe(expected);

        string Levels(StretchUniforms by, bool shifted)
        {
            var shift = shifted ? by.SkyShift : default;
            return string.Join(", ", new[] { shift.R, shift.G, shift.B }.Select((add, c) =>
                ((int)MathF.Round(Math.Clamp(Image.StretchNormalisedCpu(sky[c] + add, c, by), 0f, 1f) * 255f)).ToString(CultureInfo.InvariantCulture)));
        }
    }

    private static async Task OpenAsync(ViewerE2E e2e, string path, CancellationToken ct)
    {
        await e2e.OpenAsync(path, ct);
        await e2e.PumpUntilAsync(() => e2e.Controller is { Document.Findings.Stars: not null, IsMeasuringPicture: false } && !e2e.State.NeedsTextureUpdate, "the picture", ct);
    }

    internal sealed class Halved : IDenoiseEnhancer
    {
        public string Name => "Drawn/Halved";

        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
        {
            var planes = new float[input.ChannelCount][,];
            for (var c = 0; c < planes.Length; c++)
            {
                planes[c] = new float[input.Height, input.Width];
                var from = input.GetChannelSpan(c);
                var sky = from[0];
                for (var i = 0; i < from.Length; i++)
                {
                    planes[c][i / input.Width, i % input.Width] = sky + ((from[i] - sky) * 0.8f);
                }
            }
            return Task.FromResult(new Image(planes, BitDepth.Float32, 1f, 0f, 0f, input.ImageMeta));
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using SharpAstro.Ser;
using Shouldly;
using TianWen.Lib.Imaging;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The palettes for two lines in the viewer (<see cref="LinePalette"/>), chosen from small pictures of the one on show: behind the last row of the stretch menu, in a
/// popover that stays open while they are tried.
/// </summary>
[Collection("Viewer")]
public class ViewerPalettePopoverTests
{
    private static LinePalette?[] Offered => [null, .. LinePalette.All];

    private static async Task<ViewerE2E> OpenedAsync(float dpiScale = 1f, PictureColours colours = PictureColours.Auto, bool isRaw = false)
    {
        var ct = TestContext.Current.CancellationToken;
        var e2e = ViewerE2E.Start(dpiScale);
        await e2e.OpenAsync(await ViewerPaletteTests.WriteAsync(e2e.Folder, colours, isRaw: isRaw), ct);
        await e2e.PumpUntilAsync(() => e2e.Controller.Document?.Findings.Stars is not null, "the opened picture's star detection", ct);
        e2e.Settle();
        return e2e;
    }

    private static async Task<PalettePreviews> WithThePicturesAsync(ViewerE2E e2e)
    {
        e2e.State.PalettePopover.Open();
        e2e.State.NeedsRedraw = true;
        await e2e.PumpWhenAskedAsync(() => e2e.Viewer.PalettePreviewsForTest is { } small
            && Offered.All(palette => small.For(palette) is null || e2e.Viewer.Rasters.ContainsKey(PaletteTiles.PictureKey(palette))), "the small pictures into the tiles", TestContext.Current.CancellationToken);
        e2e.Settle();
        return e2e.Viewer.PalettePreviewsForTest.ShouldNotBeNull();
    }

    private static RectF32 Tile(ViewerE2E e2e, LinePalette? palette) => e2e.Region(hit => hit == PaletteTiles.Hit(palette), $"the tile of {palette?.Name ?? PaletteTiles.NoPalette}");

    private static string[] OpenTheMenu(ViewerE2E e2e)
    {
        e2e.Click(e2e.ToolbarButton(ToolbarAction.StretchLink));
        e2e.State.ToolbarDropdown.IsOpen.ShouldBeTrue();
        return [.. e2e.State.ToolbarDropdown.Items.Select(static item => item.Label)];
    }

    /// <summary>A name does not say what a palette makes of a picture, so the menu has one row for all of them, which opens the popover under the same button.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task TheLastRowOfTheStretchMenuOpensThem(float dpiScale)
    {
        await using var e2e = await OpenedAsync(dpiScale, PictureColours.NaturalMix);

        var rows = OpenTheMenu(e2e);
        rows.ShouldBe(["Auto", "Linked", "Unlinked", "Luma", "Planetary", "Two-line palettes..."]);
        e2e.State.ToolbarDropdown.HighlightIndex.ShouldBe(0, "premise: the master asks for its palette, and nobody chose one in the viewer");
        var first = DropdownRows.First(e2e.Viewer);
        e2e.Click(new RectF32(first.X, first.Y + ((rows.Length - 1) * first.Height), first.Width, first.Height));

        (e2e.State.ToolbarDropdown.IsOpen, e2e.State.PalettePopover.IsOpen).ShouldBe((false, true));
        e2e.Frame();
        var button = e2e.ToolbarButton(ToolbarAction.StretchLink);
        var tiles = Offered.Select(palette => Tile(e2e, palette)).ToArray();
        tiles.ShouldAllBe(tile => tile.Y >= button.Y + button.Height && tile.Y + tile.Height <= e2e.Renderer.Surface.Height && tile.X >= 0f && tile.X + tile.Width <= e2e.Renderer.Surface.Width, "under the button, whole");
        tiles.Select(static tile => (MathF.Round(tile.Width), MathF.Round(tile.Height))).Distinct().Count().ShouldBe(1, "all of one size");
        tiles[0].Width.ShouldBeLessThan(240f * dpiScale, "the popover is as wide as two small pictures, not as the window");
        (tiles[1].Y, tiles[2].X, tiles[3].X, tiles[3].Y).ShouldBe((tiles[0].Y, tiles[0].X, tiles[1].X, tiles[2].Y), "two beside two");
        (tiles[1].X > tiles[0].X + tiles[0].Width, tiles[2].Y > tiles[0].Y + tiles[0].Height).ShouldBe((true, true));

        e2e.Key(InputKey.Escape);
        e2e.State.PalettePopover.IsOpen.ShouldBeFalse();
        e2e.ExitRequests.ShouldBe(0);
    }

    /// <summary>
    /// Each small picture is the picture made small and drawn with the numbers that it is drawn with itself once its palette is chosen: with its lines taken apart and its
    /// oxygen lifted, as they are then. So is a raw photo's, whose colours lie in different pixels.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachTileShowsThePictureAsItIsInThatPalette(bool isRaw)
    {
        await using var e2e = await OpenedAsync(isRaw: isRaw);
        var previews = await WithThePicturesAsync(e2e);
        var document = e2e.Controller.Document.ShouldNotBeNull();
        document.UnstretchedImage.ChannelCount.ShouldBe(isRaw ? 1 : 3, "premise");
        var half = isRaw ? document.UnstretchedImage.DownsampleMosaic(2) : document.UnstretchedImage.Downsample(2);

        var others = new List<byte[]>();
        foreach (var palette in Offered)
        {
            ViewerActions.ChooseStretchLink(e2e.State, palette?.Mode ?? StretchMode.Auto);
            e2e.Frame();
            var stretch = e2e.Viewer.Stretches.Picture;
            (stretch.Palette, stretch.Lines.IsNone).ShouldBe((palette, palette is null), "premise: the whole look");
            var expected = new byte[half.Width * half.Height * 4];
            half.RenderStretchedRgba(stretch, expected, curvesMidpoint: stretch.ComputePostStretchBackground(document.PerChannelBackground, document.LumaBackground));

            var small = previews.For(palette).ShouldNotBeNull();
            (small.Width, small.Height).ShouldBe((320, 320));
            Apart(small.Rgba, expected).ShouldBe(0, $"{palette}: as the picture is drawn in it");
            others.Select(other => Apart(small.Rgba, other)).ShouldAllBe(apart => apart > 0.1, $"{palette}: and as none of those before it");
            others.Add(small.Rgba);
        }
    }

    private static double Apart(byte[] one, byte[] other) => one.Zip(other, static (a, b) => Math.Abs(a - b)).Average();

    /// <summary>A press on a tile shows the picture in it, and the next one can be tried: the popover stays and says which is on. The small pictures stay as they are.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public async Task APressShowsThePictureInItAndThePopoverStays(float dpiScale)
    {
        await using var e2e = await OpenedAsync(dpiScale);
        var previews = await WithThePicturesAsync(e2e);

        foreach (var palette in Offered.AsEnumerable().Reverse())
        {
            e2e.Click(Tile(e2e, palette));
            e2e.Settle();

            e2e.State.StretchMode.ShouldBe(palette?.Mode ?? StretchMode.Auto);
            e2e.Viewer.Stretches.Picture.Palette.ShouldBe(palette);
            e2e.Viewer.Stretches.Picture.Lines.IsNone.ShouldBe(palette is null, "what the palette has to know of the picture is known by now");
            e2e.State.PalettePopover.IsOpen.ShouldBeTrue();
            e2e.Viewer.PalettePreviewsForTest.ShouldBeSameAs(previews);
            Offered.Where(one => LooksChosen(e2e, one)).ShouldBe([palette]);
        }
    }

    /// <summary>
    /// A master that asks for a palette itself (<c>stack --colours naturalmix</c>) is shown in it under Auto: its tile is the one that is on, and the tile for none is the
    /// picture in none.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task APictureThatAsksForAPaletteCanBeShownInNone()
    {
        await using var e2e = await OpenedAsync(colours: PictureColours.NaturalMix);
        var previews = await WithThePicturesAsync(e2e);
        e2e.State.StretchMode.ShouldBe(StretchMode.Auto, "premise: nobody chose a stretch");
        e2e.Viewer.Stretches.Picture.Palette.ShouldBe(LinePalette.NaturalMix, "premise: it is shown as it asks");
        Offered.Where(one => LooksChosen(e2e, one)).ShouldBe([LinePalette.NaturalMix]);
        Apart(previews.For(null).ShouldNotBeNull().Rgba, previews.For(LinePalette.NaturalMix).ShouldNotBeNull().Rgba).ShouldBeGreaterThan(0.1);

        e2e.Click(Tile(e2e, null));
        e2e.Settle();

        e2e.Viewer.Stretches.Picture.Palette.ShouldBeNull();
        Offered.Where(one => LooksChosen(e2e, one)).ShouldBe([null]);
        e2e.Viewer.PalettePreviewsForTest.ShouldBeSameAs(previews, "the small picture in none is that one");
    }

    /// <summary>A press on a tile shows the picture as the tile does: under the stretch that is on where that lays no palette, and with the stretch switched on where it is off.</summary>
    [Fact(Timeout = 120_000)]
    public async Task InNoPaletteItKeepsItsStretch()
    {
        await using var e2e = await OpenedAsync();
        ViewerActions.ChooseStretchLink(e2e.State, StretchMode.Luma);
        await WithThePicturesAsync(e2e);
        Offered.Where(one => LooksChosen(e2e, one)).ShouldBe([null]);

        e2e.Click(Tile(e2e, null));
        e2e.State.StretchMode.ShouldBe(StretchMode.Luma);

        ViewerActions.ToggleStretch(e2e.State);
        e2e.State.StretchMode.ShouldBe(StretchMode.None, "premise: the picture is shown as it is in the file");
        e2e.Settle();
        Offered.Where(one => LooksChosen(e2e, one)).ShouldBeEmpty("no tile shows it so");

        e2e.Click(Tile(e2e, null));
        e2e.State.StretchMode.ShouldBe(StretchMode.Luma);
    }

    private static bool LooksChosen(ViewerE2E e2e, LinePalette? palette)
        => e2e.Viewer.PaletteLayoutForTest.Single(arranged => arranged.Node.Hit == PaletteTiles.Hit(palette)).Node.Background == GuiTheme.Chosen.Fill;

    /// <summary>Shown otherwise, the picture looks otherwise in every palette: they are drawn anew, from the small picture that is there.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ShownOtherwiseTheyAreDrawnAnewAndThePictureIsNotReadAgain()
    {
        await using var e2e = await OpenedAsync();
        var document = e2e.Controller.Document.ShouldNotBeNull();
        LeavePixelsInTheFile(document);
        var previews = await WithThePicturesAsync(e2e);
        (document.PlaneReloads, document.PinCount, document.ResidentPlaneBytes).ShouldBe((1, 0, 0L), "a big picture's pixels come from its file once, for the look and the small copy together, and stay nowhere");

        e2e.State.StretchParameters = new StretchParameters(0.35, -2.8);
        e2e.State.NeedsRedraw = true;
        await e2e.PumpWhenAskedAsync(() => !ReferenceEquals(e2e.Viewer.PalettePreviewsForTest, previews), "the small pictures under the other stretch", TestContext.Current.CancellationToken);

        e2e.Settle();
        var anew = e2e.Viewer.PalettePreviewsForTest.ShouldNotBeNull();
        foreach (var palette in Offered)
        {
            Apart(anew.For(palette).ShouldNotBeNull().Rgba, previews.For(palette).ShouldNotBeNull().Rgba).ShouldBeGreaterThan(8, $"{palette}: a stronger stretch is a brighter picture");
        }
        document.PlaneReloads.ShouldBe(1);
    }

    private static void LeavePixelsInTheFile(AstroImageDocument document)
    {
        document.PlaneBudgetBytes = 0;
        document.ReleasePlanesAfterLoad();
        document.ResidentPlaneBytes.ShouldBe(0, "premise: its pixels are on the card and in the file alone, as a big picture's are");
    }

    /// <summary>Cut to a part of it, the picture is that part in the tiles too. A raw photo's smallest blocks are its pattern's cells of two by two.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(false, 300, 200)]
    [InlineData(true, 150, 100)]
    public async Task OfACroppedPictureTheyShowThePartOnShow(bool isRaw, int width, int height)
    {
        await using var e2e = await OpenedAsync(isRaw: isRaw);
        e2e.State.DisplayCrop = new TianWen.Lib.Geometry.PixelRect(200, 120, 300, 200);

        var previews = await WithThePicturesAsync(e2e);

        var small = previews.For(LinePalette.RedTeal).ShouldNotBeNull();
        (small.Width, small.Height).ShouldBe((width, height));
        var tile = e2e.Viewer.Rasters[PaletteTiles.PictureKey(LinePalette.RedTeal)];
        (tile.Width / tile.Height).ShouldBe(1.5f, 0.02f, "and a tile has its shape");
    }

    /// <summary>Nobody keeps the small pictures of a popover that is closed.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ClosedItLetsGoOfThem()
    {
        await using var e2e = await OpenedAsync();
        await WithThePicturesAsync(e2e);
        e2e.Viewer.Rasters.Count.ShouldBe(Offered.Length, "premise: each was drawn into its tile");

        e2e.Key(InputKey.Escape);
        e2e.Settle();

        e2e.State.PalettePopover.IsOpen.ShouldBeFalse();
        e2e.Viewer.PalettePreviewsForTest.ShouldBeNull();
    }

    /// <summary>A picture whose pixels cannot be read, for its file has gone since, has tiles without pictures, which is said once: they are not tried again in every frame.</summary>
    [Fact(Timeout = 120_000)]
    public async Task WhereThePictureCannotBeReadItIsSaidOnceAndTheTilesStillWork()
    {
        await using var e2e = await OpenedAsync();
        var document = e2e.Controller.Document.ShouldNotBeNull();
        LeavePixelsInTheFile(document);
        File.Delete(document.FilePath.ShouldNotBeNull());

        var previews = await WithThePicturesAsync(e2e);

        e2e.State.StatusMessage.ShouldNotBeNull().ShouldStartWith("The small pictures of the palettes could not be drawn: ");
        previews.For(LinePalette.NaturalMix).ShouldBeNull();
        e2e.Viewer.PalettePreviewsForTest.ShouldBeSameAs(previews);
        e2e.Click(Tile(e2e, LinePalette.NaturalMix));
        e2e.State.StretchMode.ShouldBe(StretchMode.NaturalMix);
    }

    /// <summary>A video's frames go to the graphics card as they come, so there is nothing to draw a small picture from. Its tiles show a sample of each palette's colours, and they work.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AVideoHasASampleOfEachPaletteInstead()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(1f);
        var video = Path.Combine(e2e.Folder, "nebula.ser");
        using (var writer = new SerWriter(video, 64, 64, SerColorId.BayerRGGB, 8))
        {
            for (var i = 0; i < 4; i++)
            {
                writer.AppendFrame([.. Enumerable.Range(0, 64 * 64).Select(at => (byte)(20 + ((at + i) % 7)))], new DateTimeOffset(2026, 8, 1, 12, 0, i, TimeSpan.Zero));
            }
        }
        e2e.Host.HandleDropFile(video);
        await e2e.PumpUntilAsync(() => e2e.State.SequencePath == video, "the video to open", ct);
        OpenTheMenu(e2e).ShouldContain("Two-line palettes...", "premise: its frames are in colour");
        e2e.Key(InputKey.Escape);

        e2e.State.PalettePopover.Open();
        e2e.State.NeedsRedraw = true;
        e2e.Settle();

        e2e.Viewer.PalettePreviewsForTest.ShouldBeNull();
        var colours = e2e.Viewer.PaletteLayoutForTest.Select(static arranged => arranged.Node.Background).OfType<RGBAColor32>().ToArray();
        colours.ShouldContain(RGBAColor32.FromFloat(1f, 0.3f, 0.1f, 1f), "hydrogen alone in the natural mix");
        colours.ShouldContain(RGBAColor32.FromFloat(0f, 1f, 1f, 1f), "oxygen alone in red and teal");
        e2e.Click(Tile(e2e, LinePalette.NaturalMix));
        e2e.State.StretchMode.ShouldBe(StretchMode.NaturalMix);
    }

    private static Image OneColour(ImageMeta meta)
    {
        var plane = new float[64, 64];
        for (var i = 0; i < plane.Length; i++)
        {
            plane[i / 64, i % 64] = 0.1f + (0.001f * (i % 7));
        }

        return new Image([plane], BitDepth.Float32, 1f, 0f, 0f, meta);
    }

    /// <summary>A picture of one colour has nothing to mix, so it is not offered.</summary>
    [Fact(Timeout = 120_000)]
    public async Task APictureOfOneColourIsNotOfferedThem()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(1f);
        var mono = Path.Combine(e2e.Folder, "mono.fits");
        OneColour(new ImageMeta { Instrument = "mono", SensorType = SensorType.Monochrome, TargetRA = double.NaN, TargetDec = double.NaN }).WriteToFitsFile(mono);
        await e2e.OpenAsync(mono, ct);

        OpenTheMenu(e2e).ShouldBe(["Auto", "Linked", "Unlinked", "Luma", "Planetary"]);
    }

    /// <summary>Where it is not known how to take a picture's lines apart, the popover says why: the palettes show it with the lines as the camera mixed them.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ItSaysWhyAPicturesLinesStayMixed()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(1f);
        await e2e.OpenAsync(e2e.WriteColourFits("frame.fits", level: 0.1f), ct);
        await WithThePicturesAsync(e2e);

        var tiles = Offered.Select(palette => Tile(e2e, palette)).ToArray();
        var underThem = tiles.Max(static tile => tile.Y + tile.Height);
        var words = e2e.Viewer.PaletteLayoutForTest.Where(arranged => arranged.Bounds.Y >= underThem && arranged.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).ToArray();
        string.Join(' ', words.Select(static word => word.Node is Layout.Node.Leaf { Content: Layout.Content.Text text } ? text.Value : null))
            .ShouldStartWith("The lines of this picture stay as the camera mixed them: it names no filter whose curve is known here");
        var (left, right) = (tiles.Min(static tile => tile.X) - 0.5f, tiles.Max(static tile => tile.X + tile.Width) + 0.5f);
        words.Count(word => word.Bounds.X < left || word.Bounds.X + word.Bounds.Width > right).ShouldBe(0, "a sentence wraps under the tiles and never widens the popover");
    }
}

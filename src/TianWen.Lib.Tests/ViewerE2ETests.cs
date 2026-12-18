using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;
using DIR.Lib;
using SharpAstro.Raster;
using SharpAstro.Ser;
using Shouldly;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <c>tianwen-fits</c> end to end, through the host the window runs (see <see cref="ViewerE2E"/>): what a
/// user does in the first minute with a file open, at an ordinary and a high DPI scale.
/// </summary>
/// <remarks>
/// <para>
/// Each case here is something that shipped broken or was checked by hand in the live inspector because
/// nothing else could: toolbar presses that hit-tested and did nothing under a router, menus drawn at the
/// square of the DPI scale, a file-list row that did not open its file. Two scales are the whole point of
/// the theory: every older viewer test ran at 1x, where applying the scale twice changes nothing.
/// </para>
/// <para>
/// Assertions read STATE and the painted REGIONS, never pixels: the CPU surface does not draw the picture
/// (that is the GPU's), and a region is what a click and the inspector both resolve against.
/// </para>
/// </remarks>
[Collection("Viewer")]
public class ViewerE2ETests
{
    public static TheoryData<float> Scales => new TheoryData<float> { 1f, 1.5f };

    // Every toolbar button that opens a menu on a colour frame with no plate solution. Debayer is absent
    // because it is enabled only for a raw mosaic.
    private static readonly ToolbarAction[] MenuButtons =
    [
        ToolbarAction.Save,
        ToolbarAction.StretchLink,
        ToolbarAction.StretchParams,
        ToolbarAction.Channel,
        ToolbarAction.Zoom,
        ToolbarAction.Shortcuts,
    ];

    /// <summary>
    /// The pointer over a colour master reads the same three values from the FILE as from the planes, through the host's own
    /// pointer path, so the readout can serve a master whose planes are released (#368).
    /// </summary>
    [Theory(Timeout = 120_000)]
    [MemberData(nameof(Scales))]
    public async Task TheReadoutUnderThePointerComesOffTheFileAsItDoesOffThePlanes(float dpiScale)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(dpiScale);
        var path = e2e.WriteColourFits("readout.fits", level: 7f);
        await e2e.OpenAsync(path, ct);
        var document = e2e.Controller.Document.ShouldNotBeNull();
        var tiles = document.ReadoutTiles.ShouldNotBeNull("a FITS opened from a file reads its pixels through a tile cache");

        var compared = 0;
        for (var y = 300f; y < 700f; y += 37f)
        {
            for (var x = 500f; x < 1100f; x += 41f)
            {
                document.ReadoutPrefersFile = false;
                e2e.Host.HandlePointer(new InputEvent.MouseMove(x, y));
                if (e2e.State.CursorPixelInfo is not { Values.Length: 3 } fromPlanes || e2e.State.CursorImagePosition is not { } at)
                {
                    continue;
                }

                var planeValues = fromPlanes.Values;
                document.ReadoutPrefersFile = true;
                e2e.Host.HandlePointer(new InputEvent.MouseMove(x + 0.01f, y));
                e2e.State.CursorImagePosition.ShouldBe(at, "the same pixel under the pointer");
                var fileValues = e2e.State.CursorPixelInfo.ShouldNotBeNull().Values;
                for (var c = 0; c < 3; c++)
                {
                    BitConverter.SingleToInt32Bits(fileValues[c]).ShouldBe(BitConverter.SingleToInt32Bits(planeValues[c]), $"channel {c} at {at}");
                }

                compared++;
            }
        }

        compared.ShouldBeGreaterThan(5, "the sweep must land on the image");
        tiles.TilesRead.ShouldBeGreaterThan(0, "the file answered");
    }

    /// <summary>
    /// A link on the object panel opens its page, once, through this host. The standalone host's router had
    /// no <c>OpenUrl</c> subscriber, so a press on a link took the hand pointer, was consumed and opened
    /// nothing, while the same panel in the GUI worked (2026-09-18).
    /// </summary>
    [Theory]
    [MemberData(nameof(Scales))]
    public async Task APressOnThePanelsAtlasLinkOpensThePageOnce(float dpiScale)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(dpiScale);
        await e2e.OpenAsync(e2e.WriteColourFits("frame.fits"), ct);
        var opened = new List<string>();
        e2e.Bus.Subscribe<OpenUrlSignal>(sig => opened.Add(sig.Url));

        var link = SelectAndFindTheAtlasLink(e2e);
        e2e.Click(link);

        // Once: the link opens the page and the panel's own callback only says so on the status line.
        opened.ShouldHaveSingleItem().ShouldStartWith(SkyAtlasLink.BaseUrl);
        e2e.State.StatusMessage.ShouldBe("Opening the sky atlas...");
    }

    /// <summary>
    /// Crossing onto a panel link asks for a frame, so the link lights under the pointer, and moving on
    /// inside it does not. This host used to route motion around the router, which is what repaints a
    /// hover, so nothing drew the hover until something unrelated forced a frame; and the router, keyed on
    /// a node remembered from an earlier frame, then asked for a frame on every move inside a lit control
    /// (SharpAstro/DIR.Lib#90).
    /// </summary>
    [Theory]
    [MemberData(nameof(Scales))]
    public async Task CrossingOntoAPanelLinkRepaintsAndMovingWithinItDoesNot(float dpiScale)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(dpiScale);
        await e2e.OpenAsync(e2e.WriteColourFits("frame.fits"), ct);
        var link = SelectAndFindTheAtlasLink(e2e);
        var y = link.Y + (link.Height / 2f);

        e2e.Host.HandlePointer(new InputEvent.MouseMove(link.X - 2f, y));
        e2e.Frame();
        var pixel = e2e.State.CursorImagePosition;

        e2e.Host.HandlePointer(new InputEvent.MouseMove(link.X + 2f, y));
        e2e.State.CursorImagePosition.ShouldBe(pixel,
            "both probes are over one picture pixel, so the readout cannot be what asks for the frame");
        e2e.State.NeedsRedraw.ShouldBeTrue("the pointer crossed onto the link");
        e2e.Frame();

        e2e.Host.HandlePointer(new InputEvent.MouseMove(link.X + 3f, y));
        e2e.State.CursorImagePosition.ShouldBe(pixel);
        e2e.State.NeedsRedraw.ShouldBeFalse("moving within the lit link changes nothing on screen");
    }

    /// <summary>
    /// A popover's dial follows a DRAG through this host, not only the press. The host routed presses
    /// through the router, which arms a dial's drag there, and sent the moves and the release straight to
    /// the viewer, so the armed drag never saw a move: a dial jumped to where it was pressed and stayed
    /// (2026-09-18, the tone popover's Boost). The popover tests drove a copy of the routing that sent
    /// every event through a router, and passed.
    /// </summary>
    [Theory]
    [MemberData(nameof(Scales))]
    public async Task APopoverDialFollowsADragAcrossItsTrack(float dpiScale)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(dpiScale);
        await e2e.OpenAsync(e2e.WriteColourFits("frame.fits"), ct);

        // The soft clip's Amount rather than Boost: Boost wants stars, which this synthetic frame has none
        // of. Every dial arms its drag the same way. White balance's R dial is the popover's other kind.
        foreach (var (action, dial) in new[]
                 {
                     (ToolbarAction.Tone, e2e.Viewer.ToneAmountSliderState),
                     (ToolbarAction.WhiteBalance, e2e.Viewer.WhiteBalanceSliderState(0)),
                     (ToolbarAction.BackgroundNeutralize, e2e.Viewer.BackgroundReduceSliderState),
                 })
        {
            e2e.Click(action);
            var track = e2e.Region(hit => hit is HitResult.SliderStateHit { State: var state } && ReferenceEquals(state, dial),
                $"the {action} dial's track");
            var y = track.Y + (track.Height / 2f);

            e2e.Drag(track.X + (track.Width * 0.25f), y, track.X + (track.Width * 0.75f), y);

            // The press alone lands a quarter of the way along; only the moves carry it to three quarters.
            ((dial.Value - dial.Min) / (dial.Max - dial.Min)).ShouldBe(0.75f, 0.05f,
                $"the {action} dial follows the drag to its end at dpi {dpiScale}");
            e2e.Key(InputKey.Escape);
        }
    }

    /// <summary>
    /// A tap on a detected star selects it and shows its panel, and the panel's Close press clears it without the
    /// press reaching the picture (#708). Escape clears it too. At both scales, so a panel laid out at the square
    /// of the DPI would show.
    /// </summary>
    [Theory]
    [MemberData(nameof(Scales))]
    public async Task ATapOnADetectedStarShowsItsPanelAndClosePutsItAway(float dpiScale)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(dpiScale);
        await e2e.OpenAsync(e2e.WriteColourFits("frame.fits"), ct);
        // Opening a file starts its own star detection on the pool, which ends by recording what it found: recorded before
        // it lands, the star below was replaced by the frame's real (empty) list and the tap selected nothing (ARM CI, #2000).
        await e2e.PumpUntilAsync(() => e2e.Controller.Document?.Findings.Stars is not null, "the opened frame's star detection", ct);

        var star = new ImagedStar(HFD: 6f, StarFWHM: 7f, SNR: 40f, Flux: 1000f, XCentroid: 32f, YCentroid: 24f,
            Ellipticity: 0.1f, LocalBackground: 10f);
        e2e.Controller.Document.ShouldNotBeNull().RecordStars(
            new StarList(new System.Collections.Concurrent.ConcurrentBag<ImagedStar>([star])));
        e2e.State.ShowStarOverlay = true;
        e2e.Frame();

        var placement = e2e.Viewer.Placement;
        var x = placement.OffsetX + ((star.XCentroid + 0.5f) * placement.Scale);
        var y = placement.OffsetY + ((star.YCentroid + 0.5f) * placement.Scale);

        e2e.Click(x, y);
        e2e.State.SelectedStar.ShouldBe(star, $"a tap on the star selects it at dpi {dpiScale}");
        var panelClose = e2e.Region(hit => hit is HitResult.ButtonHit { Action: "ObjectInfoClose" }, "the star panel's Close");
        // Painted at the window's scale, once: applying the DPI twice would make it 1.5 times too big at 1.5x.
        panelClose.Width.ShouldBe(ObjectInfoPanel.DesignCloseSize * dpiScale, 1f, $"Close is painted at the scale at dpi {dpiScale}");
        var area = e2e.Viewer.ImageArea;
        (panelClose.X >= area.X && panelClose.X + panelClose.Width <= area.X + area.Width
            && panelClose.Y >= area.Y && panelClose.Y + panelClose.Height <= area.Y + area.Height)
            .ShouldBeTrue($"the star panel lies inside the image area at dpi {dpiScale}");

        e2e.Click(panelClose);
        e2e.State.SelectedStar.ShouldBeNull($"Close clears the star at dpi {dpiScale}");

        e2e.Click(x, y);
        e2e.State.SelectedStar.ShouldBe(star);
        e2e.Key(InputKey.Escape);
        e2e.State.SelectedStar.ShouldBeNull($"Escape clears the star at dpi {dpiScale}");
    }

    /// <summary>
    /// Selects an object with no catalogue entry, whose panel therefore has exactly one link, the sky atlas's,
    /// and returns where it was painted.
    /// </summary>
    private static RectF32 SelectAndFindTheAtlasLink(ViewerE2E e2e)
    {
        e2e.State.SelectedObject = SkyMapInfoPanelData.FromPosition(
            "M 42", 5.588, -5.391, double.NaN, double.NaN, DateTimeOffset.UnixEpoch, default);
        e2e.Frame();
        return e2e.Region(hit => hit is HitResult.LinkHit, "the panel's sky-atlas link");
    }

    [Theory]
    [MemberData(nameof(Scales))]
    public async Task EveryToolbarMenuOpensAtTheButtonsScaleAndEscapeClosesIt(float dpiScale)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(dpiScale);
        await e2e.OpenAsync(e2e.WriteColourFits("frame.fits"), ct);

        foreach (var action in MenuButtons)
        {
            var button = e2e.ToolbarButton(action);
            e2e.Click(button);
            e2e.State.ToolbarDropdown.IsOpen.ShouldBeTrue($"{action} opens its menu");

            // A row is the toolbar font times 1.8 and a button is the bar's height less its spacing, which
            // come out within 2 percent of each other at every scale. Applying the scale twice put the rows
            // at 1.5 times the button at 1.5x, so this ratio is the DPI regression in one number.
            var row = DropdownRows.First(e2e.Viewer);
            (row.Height / button.Height).ShouldBeInRange(0.9f, 1.1f,
                $"{action}'s rows are the height of the button that opened them at {dpiScale}x");

            e2e.Key(InputKey.Escape);
            e2e.State.ToolbarDropdown.IsOpen.ShouldBeFalse($"Escape closes {action}'s menu");
        }

        e2e.ExitRequests.ShouldBe(0, "an open menu takes Escape, so it never reaches the exit binding");
    }

    /// <summary>
    /// An open toolbar menu hangs from its button while the window changes size. The anchor was taken once,
    /// at the press, so a "?" menu opened in a small window stayed where that window's right edge had been
    /// after it was maximised, and one opened in a large window hung past the edge of a smaller one
    /// (2026-09-19). The "?" button is pinned to the right edge; Zoom's moves down a row when the bar wraps.
    /// </summary>
    [Theory]
    [MemberData(nameof(Scales))]
    public async Task AnOpenToolbarMenuFollowsItsButtonWhenTheWindowResizes(float dpiScale)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(dpiScale);
        await e2e.OpenAsync(e2e.WriteColourFits("frame.fits"), ct);

        // Narrower than the window the menu opened in, then narrower than the "?" menu ITSELF (as wide as its
        // install-path line, about 1000 design units: it was pushed to x = 0 and ran off the far side, away
        // from its right-edge button), then wider. Scaled with the DPI so each case is the same case at both.
        var sizes = new[]
        {
            ((uint)(1100 * dpiScale), 700u),
            ((uint)(700 * dpiScale), 700u),
            ((uint)(1800 * dpiScale), 1000u),
        };
        foreach (var action in new[] { ToolbarAction.Shortcuts, ToolbarAction.Zoom })
        {
            e2e.Click(action);
            foreach (var (width, height) in sizes)
            {
                e2e.Resize(width, height);
                e2e.State.ToolbarDropdown.IsOpen.ShouldBeTrue($"{action}'s menu stays open across a resize");

                var button = e2e.ToolbarButton(action);
                var row = DropdownRows.First(e2e.Viewer);
                row.Y.ShouldBe(button.Y + button.Height, 0.5f,
                    $"{action}'s menu hangs from where its button is at {width}x{height}, dpi {dpiScale}");
                // Staying on screen is not enough, and was never what went wrong: the stale menu stayed on
                // screen, under where the button HAD been, so it must span the button it hangs from.
                (row.X <= button.X + button.Width && row.X + row.Width >= button.X).ShouldBeTrue(
                    $"{action}'s menu [{row.X:F0}, {row.X + row.Width:F0}] spans its button "
                    + $"[{button.X:F0}, {button.X + button.Width:F0}] at {width}x{height}, dpi {dpiScale}");
                row.X.ShouldBeGreaterThanOrEqualTo(-0.5f, $"{action}'s menu starts inside the window at {width}x{height}");
                (row.X + row.Width).ShouldBeLessThanOrEqualTo(width + 0.5f,
                    $"{action}'s menu ends inside the window at {width}x{height}, dpi {dpiScale}");
            }

            e2e.Key(InputKey.Escape);
        }
    }

    /// <summary>
    /// The wheel over a menu too long for the window scrolls the menu, not the picture under it. DIR.Lib
    /// 10.2 made a declared dropdown a scroll container the router hands the wheel to, and this host sent
    /// the wheel straight to the viewer, around the router, so it zoomed the image beneath the open "?"
    /// menu instead (2026-09-19, live, on the keyboard-shortcuts page).
    /// </summary>
    [Theory]
    [MemberData(nameof(Scales))]
    public async Task TheWheelOverALongMenuScrollsTheMenuNotThePicture(float dpiScale)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(dpiScale, width: 1600, height: 500);
        await e2e.OpenAsync(e2e.WriteColourFits("frame.fits"), ct);
        e2e.Click(ToolbarAction.Shortcuts);

        // The root page's "Keyboard shortcuts" row; a page change reopens the menu on the next frame.
        e2e.Click(e2e.Region(h => h is HitResult.ListItemHit { ListId: DropdownMenuState<string>.ListId, Index: 3 },
            "the root page's keyboard-shortcuts row"));
        e2e.Frame();
        MenuRowIndices(e2e).Min().ShouldBe(0, "the shortcuts page opens at its top");
        var zoom = (e2e.State.Zoom, e2e.State.ZoomToFit);

        var first = DropdownRows.First(e2e.Viewer);
        e2e.Host.HandlePointer(new InputEvent.Scroll(-3f, first.X + (first.Width / 2f), first.Y + (first.Height * 4f)));
        e2e.Frame();

        MenuRowIndices(e2e).Min().ShouldBeGreaterThan(0, $"the wheel scrolled the menu at dpi {dpiScale}");
        (e2e.State.Zoom, e2e.State.ZoomToFit).ShouldBe(zoom, "the picture under the menu did not zoom");
    }

    private static int[] MenuRowIndices(ViewerE2E e2e)
        => [.. e2e.Viewer.GetRegisteredRegions()
            .Select(r => r.Result)
            .OfType<HitResult.ListItemHit>()
            .Where(h => h.ListId == DropdownMenuState<string>.ListId)
            .Select(h => h.Index)];

    [Theory]
    [MemberData(nameof(Scales))]
    public async Task EveryPopoverOpensAndEscapeClosesIt(float dpiScale)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(dpiScale);
        await e2e.OpenAsync(e2e.WriteColourFits("frame.fits"), ct);

        foreach (var (action, popover) in new[]
                 {
                     (ToolbarAction.Tone, e2e.State.TonePopover),
                     (ToolbarAction.WhiteBalance, e2e.State.WhiteBalancePopover),
                     (ToolbarAction.BackgroundNeutralize, e2e.State.BackgroundPopover),
                 })
        {
            e2e.Click(action);
            popover.IsOpen.ShouldBeTrue($"{action} opens its popover");

            e2e.Key(InputKey.Escape);
            popover.IsOpen.ShouldBeFalse($"Escape closes the {action} popover");
        }

        e2e.ExitRequests.ShouldBe(0, "an open popover takes Escape, so it never reaches the exit binding");
    }

    [Fact]
    public async Task EscapeWithNothingOpenAsksToExit()
    {
        await using var e2e = ViewerE2E.Start(1f);

        e2e.Key(InputKey.Escape);

        e2e.ExitRequests.ShouldBe(1);
    }

    [Theory]
    [MemberData(nameof(Scales))]
    public async Task TheToggleButtonsChangeWhatTheyToggle(float dpiScale)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(dpiScale);
        await e2e.OpenAsync(e2e.WriteColourFits("frame.fits"), ct);

        var stretch = e2e.State.StretchMode;
        e2e.Click(ToolbarAction.StretchToggle);
        e2e.State.StretchMode.ShouldNotBe(stretch, "the stretch button toggles the stretch");

        var showFileList = e2e.State.ShowFileList;
        e2e.Click(ToolbarAction.FileList);
        e2e.State.ShowFileList.ShouldBe(!showFileList, "the file-list button toggles the list");
        e2e.Click(ToolbarAction.FileList);

        // One of the four regions that swallowed its press before this host routed presses.
        e2e.State.InfoPanelStatisticsPinned.ShouldBeNull("the room decides the table until the heading is pressed");
        e2e.Click(e2e.Region(h => h is HitResult.ButtonHit { Action: "ToggleStatistics" }, "the statistics heading"));
        e2e.State.InfoPanelStatisticsPinned.ShouldNotBeNull("the statistics heading pins the table the other way");
    }

    [Theory]
    [MemberData(nameof(Scales))]
    public async Task TheZoomKeysReachTheViewer(float dpiScale)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(dpiScale);
        await e2e.OpenAsync(e2e.WriteColourFits("frame.fits"), ct);

        e2e.Key(InputKey.R);
        e2e.State.ZoomToFit.ShouldBeFalse("R leaves fit");
        e2e.State.Zoom.ShouldBe(1f, "R is 1:1");

        e2e.Key(InputKey.D2, InputModifier.Ctrl);
        e2e.State.Zoom.ShouldBe(0.5f, "Ctrl+2 is 1:2");

        e2e.Key(InputKey.F);
        e2e.State.ZoomToFit.ShouldBeTrue("F fits the frame again");
    }

    [Theory]
    [MemberData(nameof(Scales))]
    public async Task AFileListRowOpensItsFile(float dpiScale)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(dpiScale);
        var first = e2e.WriteColourFits("a.fits");
        var second = e2e.WriteColourFits("b.fits", level: 500f);
        await e2e.OpenAsync(first, ct);

        var index = e2e.State.ImageFileNames.IndexOf("b.fits");
        index.ShouldBeGreaterThanOrEqualTo(0, "the folder scan lists the second file");
        var row = e2e.Region(h => h is HitResult.ListItemHit { ListId: ImageRendererBase<RgbaImage>.FileListId } item
            && item.Index == index, "the second file's row");

        e2e.Click(row);
        await e2e.PumpUntilAsync(() => e2e.IsShowing(second), "the clicked row's file to open", ct);
    }

    /// <summary>
    /// A right press on a file row opens the image's own dropdown with the row's path and folder, and neither
    /// selects the row nor arms a scroll gesture; picking an entry hands the payload on (#1326).
    /// </summary>
    [Theory]
    [MemberData(nameof(Scales))]
    public async Task ARightPressOnAFileRowOffersItsPathAndFolder(float dpiScale)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(dpiScale);
        var first = e2e.WriteColourFits("a.fits");
        var second = e2e.WriteColourFits("b.fits", level: 500f);
        await e2e.OpenAsync(first, ct);
        var copied = new List<string>();
        var opened = new List<string>();
        e2e.Viewer.SetClipboardText = copied.Add;
        e2e.Bus.Subscribe<OpenUrlSignal>(sig => opened.Add(sig.Url));

        var index = e2e.State.ImageFileNames.IndexOf("b.fits");
        var selected = e2e.State.SelectedFileIndex;
        var rowIs = (Func<HitResult, bool>)(h => h is HitResult.ListItemHit { ListId: ImageRendererBase<RgbaImage>.FileListId } item
            && item.Index == index);

        foreach (var (item, expectStatus) in new[] { (0, "Copied full path"), (1, "Opening the containing folder...") })
        {
            e2e.Click(e2e.Region(rowIs, "the second file's row"), MouseButton.Right);
            e2e.State.ToolbarDropdown.IsOpen.ShouldBeTrue("a right press on a row opens the menu");
            e2e.State.SelectedFileIndex.ShouldBe(selected, "a right press selects nothing");

            e2e.Click(e2e.Region(h => h is HitResult.ListItemHit { ListId: DropdownMenuState<string>.ListId, Index: var i } && i == item,
                $"menu item {item}"));
            e2e.State.StatusMessage.ShouldBe(expectStatus);
            e2e.State.SelectedFileIndex.ShouldBe(selected, "picking an entry selects nothing either");
            e2e.IsShowing(first).ShouldBeTrue();
        }

        copied.ShouldHaveSingleItem().ShouldBe(Path.GetFullPath(second));
        opened.ShouldHaveSingleItem().ShouldBe(Path.GetDirectoryName(Path.GetFullPath(second)));
    }

    /// <summary>
    /// A press on the transport's scrub track seeks to where it landed and pauses, and the drag that follows goes on
    /// seeking until the button comes up: the track is DIR.Lib's slider, whose press arms its own drag (#1489), not a
    /// flag on the state that the move and release handlers each had to remember. After the release a move seeks
    /// nothing.
    /// </summary>
    [Theory]
    [MemberData(nameof(Scales))]
    public async Task DraggingTheScrubTrackSeeksUntilTheButtonComesUp(float dpiScale)
    {
        var ct = TestContext.Current.CancellationToken;
        // One design size at both scales: at 1.5x in the usual 1600 x 1000 the transport's controls leave the track no
        // width and it is not drawn at all (#1509).
        await using var e2e = ViewerE2E.Start(dpiScale, width: (uint)(1600 * dpiScale), height: (uint)(1000 * dpiScale));
        var path = Path.Combine(e2e.Folder, "run.ser");
        using (var writer = new SerWriter(path, ViewerE2E.ImageW, ViewerE2E.ImageH, SerColorId.Mono, 8))
        {
            var frame = new byte[ViewerE2E.ImageW * ViewerE2E.ImageH];
            for (var i = 0; i < 10; i++)
            {
                Array.Fill(frame, (byte)(20 + (i * 20)));
                writer.AppendFrame(frame, DateTimeOffset.UnixEpoch.AddSeconds(i));
            }
        }
        // A capture opens as a frame source, not a document, so it is waited for by its frames.
        e2e.Host.HandleDropFile(path);
        await e2e.PumpUntilAsync(() => e2e.State.FrameCount == 10 && e2e.State.IsSequence, "the capture's ten frames to be known", ct);
        bool IsTheTrack(HitResult hit) => hit is HitResult.SliderStateHit { State: var slider } && ReferenceEquals(slider, e2e.Viewer.Scrub);
        await e2e.PumpUntilAsync(() => e2e.Viewer.PaintedRegions().Any(r => IsTheTrack(r.Result)), "the transport to be painted", ct);
        e2e.State.IsPlaying = true;

        // The track is DIR.Lib's slider over the frame indices: one region, the slider's own, which arms its own drag.
        var track = e2e.Region(IsTheTrack, "the scrub track");
        var y = track.Y + (track.Height / 2f);
        e2e.Host.HandlePointer(new InputEvent.MouseDown(track.X + 1f, y));
        e2e.State.IsPlaying.ShouldBeFalse("a scrub pauses playback");
        e2e.State.RequestedFrame.ShouldBe(0, "the press seeks to where it landed");

        e2e.Host.HandlePointer(new InputEvent.MouseMove(track.X + track.Width + 50f, y, MouseButton.Left));
        e2e.State.RequestedFrame.ShouldBe(9, "the drag seeks as the pointer moves, past the end to the last frame");

        e2e.Host.HandlePointer(new InputEvent.MouseUp(track.X + track.Width + 50f, y));
        e2e.State.RequestedFrame = null;
        e2e.Host.HandlePointer(new InputEvent.MouseMove(track.X + 1f, y));
        e2e.State.RequestedFrame.ShouldBeNull("the release ended the drag, so a move seeks nothing");
    }

    [Theory]
    [MemberData(nameof(Scales))]
    public async Task ARightPressOnThePictureOpensItsContextMenu(float dpiScale)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(dpiScale);
        await e2e.OpenAsync(e2e.WriteColourFits("frame.fits"), ct);

        // The fallback the router hands an unclaimed press to, which exists only in this host.
        e2e.Click(e2e.Viewer.ImageArea, MouseButton.Right);

        e2e.State.ToolbarDropdown.IsOpen.ShouldBeTrue("a right press on the picture opens its context menu");
    }

    [Theory]
    [MemberData(nameof(Scales))]
    public async Task ALeftDragOnThePicturePansIt(float dpiScale)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(dpiScale);
        await e2e.OpenAsync(e2e.WriteColourFits("frame.fits"), ct);
        e2e.Key(InputKey.R);

        var area = e2e.Viewer.ImageArea;
        var (cx, cy) = (area.X + (area.Width / 2f), area.Y + (area.Height / 2f));
        var before = e2e.State.PanOffset;

        // The other half of the same fallback: an unclaimed left press starts the pan.
        e2e.Drag(cx, cy, cx + 40f, cy + 30f);

        e2e.State.PanOffset.ShouldNotBe(before, "dragging the picture pans it");
    }

    /// <summary>
    /// A right press on the sparkles button goes through the host's own press policy to the controller, where it used to cycle
    /// the backend and now does nothing: it starts no enhance, and the backend is chosen in the popover alone (#1345).
    /// </summary>
    [Theory]
    [MemberData(nameof(Scales))]
    public async Task ARightPressOnTheEnhanceButtonStartsNothing(float dpiScale)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(dpiScale);
        await e2e.OpenAsync(e2e.WriteColourFits("frame.fits"), ct);
        var clone = new CloneEnhancer();
        e2e.Controller.EnhancePipeline = new SharpenPipeline(
            starRemover: clone, stellarSharpener: clone, nonStellarDeconvolver: clone,
            denoiser: clone, gradientCorrector: clone);
        var backend = e2e.State.PreferredEnhanceBackend;

        e2e.Click(e2e.ToolbarButton(ToolbarAction.Enhance), MouseButton.Right);

        e2e.State.PreferredEnhanceBackend.ShouldBe(backend, "a right press cycles nothing");
        e2e.State.IsEnhancing.ShouldBeFalse("a right press starts no enhance");
        e2e.State.IsEnhanced.ShouldBeFalse();
        e2e.State.EnhancePopover.IsOpen.ShouldBeFalse("a right press is not the menu either");
    }

    /// <summary>
    /// On a planet's way the deep-sky models do not serve the frame and the popover shows the planetary half, which has no progress
    /// or Cancel for the AI program: the E key runs nothing there, even on a planetary master with a document (#1345).
    /// </summary>
    [Theory]
    [MemberData(nameof(Scales))]
    public async Task TheEnhanceKeyRunsNothingOnAPlanetaryMaster(float dpiScale)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var e2e = ViewerE2E.Start(dpiScale);
        await e2e.OpenAsync(e2e.WriteColourFits("frame.fits"), ct);
        var clone = new CloneEnhancer();
        e2e.Controller.EnhancePipeline = new SharpenPipeline(
            starRemover: clone, stellarSharpener: clone, nonStellarDeconvolver: clone,
            denoiser: clone, gradientCorrector: clone);
        e2e.State.MasterPlanet = TianWen.Lib.Astrometry.Catalogs.CatalogIndex.Jupiter;
        e2e.State.EnhancesAsPlanet.ShouldBeTrue();

        e2e.Key(InputKey.E);

        e2e.State.IsEnhancing.ShouldBeFalse("the deep-sky program is not run on a planetary master");
        e2e.State.IsEnhanced.ShouldBeFalse();
    }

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
                {
                    for (var x = 0; x < w; x++)
                    {
                        plane[y, x] = src[(y * w) + x];
                    }
                }

                data[c] = plane;
            }

            return Task.FromResult(new Image(data, BitDepth.Float32, 1.0f, 0f, 0f, input.ImageMeta));
        }
    }
}

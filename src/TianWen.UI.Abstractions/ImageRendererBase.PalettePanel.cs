using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading.Tasks;
using DIR.Lib;
using TianWen.Lib;
using TianWen.Lib.Imaging;

namespace TianWen.UI.Abstractions;

/// <summary>
/// The palettes' popover under the toolbar's <see cref="ToolbarAction.StretchLink"/> button, opened from the last row of its menu: the picture on show in every palette
/// for two lines (<see cref="LinePalette"/>) and in none, small, side by side, and a press shows the picture itself in it. It stays open, so they can be tried one after
/// the other.
/// </summary>
/// <remarks>
/// The small pictures are drawn beside the frames (<see cref="PalettePreviews"/>) and let go of when the popover closes. A source whose colours are only put together
/// on the graphics card (a raw photo, a video, the live preview) has none; a sample of each palette's colours stands in their place.
/// </remarks>
partial class ImageRendererBase<TSurface>
{
    private const string PalettesHeading = "Hydrogen and oxygen, taken through a two-line filter";

    /// <summary>The popover's one width, in design units, whatever it says under the pictures (as the Enhance popover's).</summary>
    private const float PalettePopoverWidth = 496f;
    private const int PaletteColumns = 3;

    /// <summary>About the width that leaves a picture, which its height goes by.</summary>
    private const float PalettePictureWidth = 148f;

    private PalettePreviews? _palettePreviews;
    private Task? _palettesDrawn;
    private ImmutableArray<Layout.ArrangedNode<float>> _paletteArranged = [];
    private readonly ListScrollController _paletteScroll = new() { Mode = ScrollBarMode.Decorative, AtomDesignUnits = BaseFontSize };

    /// <summary>Test seam: the popover as the engine arranged it.</summary>
    internal ImmutableArray<Layout.ArrangedNode<float>> PaletteLayoutForTest => _paletteArranged;

    /// <summary>The small pictures of the popover; null while it is closed and until they are drawn.</summary>
    internal PalettePreviews? PalettePreviewsForTest => _palettePreviews;

    /// <summary>Has the small pictures drawn while the popover is open, and again once the picture is another one or is shown differently.</summary>
    private void PreparePalettePreviews(AstroImageDocument? document, ViewerState state)
    {
        if (!state.PalettePopover.IsOpen)
        {
            _palettePreviews = null;
            return;
        }

        // What a palette has to know of the picture may be on its way already (ReadPaletteLooks).
        if (document is null || !PalettePreviews.CanShow(document) || _palettesDrawn is { IsCompleted: false } || _paletteRead is { IsCompleted: false })
        {
            return;
        }

        var last = _palettePreviews;
        if (last?.Of == PalettePreviews.Shown.Now(document, state))
        {
            return;
        }

        _palettesDrawn = Task.Run(async () =>
        {
            try
            {
                _palettePreviews = await PalettePreviews.DrawAsync(document, state, last).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _palettePreviews = PalettePreviews.None(PalettePreviews.Shown.Now(document, state));
                state.StatusMessage = $"The small pictures of the palettes could not be drawn: {StatusText.FromException(ex)}";
            }
            state.NeedsRedraw = true;
        });
    }

    private Layout.Node BuildPaletteTree(ViewerState state, float roomBelowAnchor)
    {
        var small = BaseFontSize * 0.85f;
        var document = _document;
        var hasPictures = document is not null && PalettePreviews.CanShow(document);

        // A picture that is very wide or very tall is drawn fitted into a tile that is not.
        var onShow = VisibleImageRegion(state);
        var aspect = Math.Clamp(onShow.Height > 0 ? (float)onShow.Width / onShow.Height : 1.5f, 1f, 1.8f);
        var rows = new List<Layout.Node>
        {
            Layout.Builder.Text(PalettesHeading, small, ViewerTheme.Palette.DimText, trim: TextTrim.End).WStar(),
            PaletteTiles.Build([null, .. LinePalette.All], palette => IsShownIn(palette, state), palette => ShowIn(palette, state), palette => hasPictures ? _palettePreviews?.For(palette) is not null : null,
                MathF.Round(PalettePictureWidth / aspect), PaletteColumns, small),
        };
        if (document?.LinesLeftMixed is { } why)
        {
            rows.Add(FormRowLayout.Paragraph(why, small, ViewerTheme.Palette.DimText));
        }

        // The Tone popover's frame: a one-unit ring round the padded body, which swallows a press anywhere on it, and scrolls where the window is shorter than it.
        return Layout.Builder.VStack(
                Layout.Builder.VStack([.. rows])
                    .WithGap(ToneGap)
                    .Pad(BasePanelPadding)
                    .Bg(ViewerTheme.InfoPanelBg)
                    .Clickable(new HitResult.ButtonHit("PalettePanelBackground"), _ => { })
                    .WithScroll(GuiTheme.Themed(_paletteScroll))
                    .WStar()
                    .HClamp(0f, MathF.Max(0f, roomBelowAnchor - 2f)))
            .Pad(1f)
            .Bg(ViewerTheme.Palette.SeparatorStrong)
            .WFixed(PalettePopoverWidth);
    }

    // The picture may ask for a palette itself, which it is shown in under Auto. While the stretch is off it is as no tile shows it.
    private bool IsShownIn(LinePalette? palette, ViewerState state)
        => state.StretchMode is not StretchMode.None && palette == (_document?.PaletteUnder(state.StretchMode, state.ColorCalibrationEnabled) ?? state.StretchMode.Palette);

    private void ShowIn(LinePalette? palette, ViewerState state)
    {
        if (IsShownIn(palette, state))
        {
            return;
        }

        ViewerActions.ChooseStretchLink(state, palette?.Mode
            ?? _document?.InNoPalette(state.StretchModeOn, state.ColorCalibrationEnabled)
            ?? (state.StretchModeOn.Palette is null ? state.StretchModeOn : ViewerActions.DefaultStretchMode));
    }

    private void RenderPalettePanel(ViewerState state)
    {
        // As the Tone popover: a closed popover is not measured, and one with no button to hang from closes.
        if (!state.PalettePopover.IsOpen)
        {
            _paletteArranged = [];
            return;
        }
        if (!TryGetPaintedToolbarRect(ToolbarAction.StretchLink, out var anchor))
        {
            state.PalettePopover.Close();
            _paletteArranged = [];
            return;
        }

        var ctx = MeasureContext();
        var floor = _layout.StatusBar is { Height: > 0f } bar ? bar.Y : Height;
        var tree = Layout.Builder.Popover(anchor, BuildPaletteTree(state, (floor - anchor.Y - anchor.Height) / DpiScale), state.PalettePopover);
        _paletteArranged = ArrangeLayout(tree, new RectF32(0f, 0f, Width, floor), ctx);
        PaintLayout(_paletteArranged, ctx, drawFill: (fill, rect) =>
        {
            if (PaletteTiles.TryOfPicture(fill.Key, out var palette) && _palettePreviews?.For(palette) is { } picture)
            {
                DrawRaster(PaletteTiles.PictureKey(palette), picture, rect);
            }
        });
    }
}

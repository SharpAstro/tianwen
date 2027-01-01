using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;

namespace TianWen.UI.Abstractions;

/// <summary>
/// A picture in every palette for two lines (<see cref="LinePalette"/>) and in none, each small and as the picture itself would be shown in it: what a choice of
/// palette is made by. The picture is read once and made small, and the small one, under a megabyte, is drawn for each.
/// </summary>
internal sealed class PalettePreviews
{
    /// <summary>The longer side of a small picture, in pixels: a tile's width on a screen of twice the usual density.</summary>
    public const int LongSide = 320;

    private readonly Image? _small;

    private PalettePreviews(Shown of, Image? small, ThumbnailRaster? plain, ImmutableArray<ThumbnailRaster> inPalettes)
        => (Of, _small, Plain, InPalettes) = (of, small, plain, inPalettes);

    /// <summary>
    /// What the small pictures are drawn from: a document, how it is shown in a palette (the same for each) and in none, and the part of it that is on show. Whoever
    /// draws in every frame compares it with what the picture is shown with now.
    /// </summary>
    internal readonly record struct Shown(AstroImageDocument Document, DisplayRendition InPalette, DisplayRendition Plain, PixelRect? Part)
    {
        /// <summary>What <paramref name="document"/> is shown with under <paramref name="state"/>. In no palette it is the stretch that is on, or the default where that lays one.</summary>
        public static Shown Now(AstroImageDocument document, ViewerState state)
        {
            return new Shown(document, In(LinePalette.Foraxx.Mode), In(state.StretchModeOn.Palette is null ? state.StretchModeOn : ViewerActions.DefaultStretchMode),
                ViewerState.ResolveDisplayCrop(state.DisplayCrop, document.UnstretchedImage.Width, document.UnstretchedImage.Height));

            // Dark structures are looked for in the whole picture under each stretch (DustMap), which is too long for a preview.
            DisplayRendition In(StretchMode mode) => DisplayRendition.FromState(document.ComputeStretchUniforms(mode, state.StretchParameters,
                bgNeutralizationStrength: state.BackgroundNeutralizationStrength, manualWhiteBalance: state.ManualWhiteBalance, applyColorCalibration: state.ColorCalibrationEnabled), state) is var shown
                ? shown with { Stretch = shown.Stretch with { DustAmount = 0f } } : default;
        }
    }

    /// <summary>What they were drawn from.</summary>
    public Shown Of { get; }

    /// <summary>The picture in no palette; null where it could not be read.</summary>
    public ThumbnailRaster? Plain { get; }

    /// <summary>The picture in each palette, in the order of <see cref="LinePalette.All"/>; none where it could not be read.</summary>
    public ImmutableArray<ThumbnailRaster> InPalettes { get; }

    /// <summary>The small picture that is shown for <paramref name="palette"/>, or for none.</summary>
    public ThumbnailRaster? For(LinePalette? palette)
        => palette is not { } one ? Plain : LinePalette.All.IndexOf(one) is var at && at < InPalettes.Length ? InPalettes[at] : null;

    /// <summary>Whether a document's pixels hold three colours each. A raw mosaic's lie in different pixels and are put together on the graphics card.</summary>
    public static bool CanShow(AstroImageDocument document) => document.UnstretchedImage.ChannelCount >= 3;

    /// <summary>In place of pictures that could not be drawn, so that they are not tried again in every frame.</summary>
    public static PalettePreviews None(in Shown of) => new PalettePreviews(of, null, null, []);

    /// <summary>
    /// Draws them, off the thread that draws the window. The picture is read again only where <paramref name="last"/> was of another one or another part of it.
    /// </summary>
    public static async Task<PalettePreviews> DrawAsync(Shown of, PalettePreviews? last, CancellationToken cancellationToken = default)
    {
        var small = last?._small is { } kept && last.Of.Document == of.Document && last.Of.Part == of.Part ? kept
            : await of.Document.MadeSmallAsync(LongSide, of.Part, cancellationToken).ConfigureAwait(false);
        var inPalettes = ImmutableArray.CreateBuilder<ThumbnailRaster>(LinePalette.All.Length);
        foreach (var palette in LinePalette.All)
        {
            inPalettes.Add(Draw(of.InPalette with { Stretch = of.InPalette.Stretch with { Palette = palette } }));
        }

        return new PalettePreviews(of, small, Draw(of.Plain), inPalettes.MoveToImmutable());

        ThumbnailRaster Draw(in DisplayRendition rendition)
        {
            var rgba = new byte[small.Width * small.Height * 4];
            small.RenderStretchedRgba(rendition.Stretch, rgba, rendition.CurvesBoost, rendition.CurvesMode, rendition.CurveSpan,
                rendition.Stretch.ComputePostStretchBackground(of.Document.PerChannelBackground, of.Document.LumaBackground), rendition.HdrAmount, rendition.HdrKnee);
            return new ThumbnailRaster(rgba, small.Width, small.Height);
        }
    }
}

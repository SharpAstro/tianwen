using System;
using System.Collections.Immutable;
using System.Linq;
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

    // The picture, or the part of it that is on show, by the means of blocks and on its own scale, so that what stretches the one stretches the other.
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
            var plain = state.StretchModeOn.Palette is null ? state.StretchModeOn : ViewerActions.DefaultStretchMode;
            return new Shown(document, In(LinePalette.Foraxx.Mode), In(plain), PartOnShow(document, state));

            DisplayRendition In(StretchMode mode)
            {
                var shown = DisplayRendition.FromState(document.ComputeStretchUniforms(mode, state.StretchParameters, bgNeutralizationStrength: state.BackgroundNeutralizationStrength,
                    manualWhiteBalance: state.ManualWhiteBalance, applyColorCalibration: state.ColorCalibrationEnabled), state);

                // Dark structures are looked for in the whole picture under each stretch (DustMap), which is too long for a preview.
                return shown with { Stretch = shown.Stretch with { DustAmount = 0f } };
            }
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
        => palette is not { } one ? Plain : LinePalette.All.IndexOf(one) is var at && at < InPalettes.Length ? InPalettes[at] : null as ThumbnailRaster?;

    /// <summary>Whether a document's pixels hold three colours each. A raw mosaic's lie in different pixels and are put together on the graphics card.</summary>
    public static bool CanShow(AstroImageDocument document) => document.UnstretchedImage.ChannelCount >= 3;

    private static PixelRect? PartOnShow(AstroImageDocument document, ViewerState state)
        => ViewerState.ResolveDisplayCrop(state.DisplayCrop, document.UnstretchedImage.Width, document.UnstretchedImage.Height);

    private static Image MadeSmall(Image picture, PixelRect? part)
    {
        var factor = Math.Max(1, (Math.Max(part?.Width ?? picture.Width, part?.Height ?? picture.Height) + LongSide - 1) / LongSide);
        var small = picture.Downsample(factor);
        return part is { } on ? small.Crop(new PixelRect(on.X / factor, on.Y / factor, Math.Max(1, on.Width / factor), Math.Max(1, on.Height / factor))) : small;
    }

    /// <summary>In place of pictures that could not be drawn, so that they are not tried again in every frame.</summary>
    public static PalettePreviews None(in Shown of) => new PalettePreviews(of, null, null, []);

    /// <summary>
    /// Draws them as <paramref name="document"/> is shown under <paramref name="state"/>, off the thread that draws the window. Its pixels are read only where <paramref name="last"/> was of
    /// another picture or another part of it, and then in one go with what a palette has to know of them (<see cref="AstroImageDocument.ReadPaletteLookAsync"/>): those of a big one come from
    /// its file.
    /// </summary>
    public static async Task<PalettePreviews> DrawAsync(AstroImageDocument document, ViewerState state, PalettePreviews? last, CancellationToken cancellationToken = default)
    {
        var part = PartOnShow(document, state);
        var small = last?._small is { } kept && last.Of.Document == document && last.Of.Part == part ? kept : null;
        if (small is null || document.LacksPaletteLook(LinePalette.Foraxx.Mode, state.ColorCalibrationEnabled))
        {
            await document.ReadPixelsAsync(async picture =>
            {
                await document.ReadPaletteLookAsync(LinePalette.Foraxx.Mode, state.ColorCalibrationEnabled, cancellationToken).ConfigureAwait(false);
                small ??= MadeSmall(picture, part);
            }, cancellationToken).ConfigureAwait(false);
        }

        // Another part may be on show by now: then these are of the one before, and the next frame asks again.
        var of = Shown.Now(document, state) with { Part = part };
        var drawn = small ?? throw new InvalidOperationException("the picture was not read");
        var inPalettes = ImmutableArray.CreateBuilder<ThumbnailRaster>(LinePalette.All.Length);
        foreach (var palette in LinePalette.All)
        {
            inPalettes.Add(Draw(of.InPalette with { Stretch = of.InPalette.Stretch with { Palette = palette } }));
        }

        return new PalettePreviews(of, drawn, Draw(of.Plain), inPalettes.MoveToImmutable());

        ThumbnailRaster Draw(in DisplayRendition rendition)
        {
            var rgba = new byte[drawn.Width * drawn.Height * 4];
            drawn.RenderStretchedRgba(rendition.Stretch, rgba, rendition.CurvesBoost, rendition.CurvesMode, rendition.CurveSpan,
                rendition.Stretch.ComputePostStretchBackground(document.PerChannelBackground, document.LumaBackground), rendition.HdrAmount, rendition.HdrKnee);
            return new ThumbnailRaster(rgba, drawn.Width, drawn.Height);
        }
    }

    /// <summary>
    /// The stretched picture of a file in each palette, small and in the order of <see cref="LinePalette.All"/>: what a workbench step that lays one on would make of its
    /// input. None for a file that holds no three colours or cannot be read by itself (<see cref="Image.TryReadSmall"/>).
    /// </summary>
    public static ImmutableArray<ThumbnailRaster> OfStretched(string file)
    {
        if (!Image.TryReadSmall(file, LongSide, out var small) || small.ChannelCount < 3)
        {
            return [];
        }

        var unit = 1f / small.UnitScaleDivisor;
        var asItIs = new StretchUniforms(StretchMode.None, 1f, default, default, default, default, default) { WhiteBalance = (unit, unit, unit) };
        return [.. LinePalette.All.Select(palette =>
        {
            var rgba = new byte[small.Width * small.Height * 4];
            small.RenderStretchedRgba(asItIs with { Palette = palette }, rgba);
            return new ThumbnailRaster(rgba, small.Width, small.Height);
        })];
    }
}

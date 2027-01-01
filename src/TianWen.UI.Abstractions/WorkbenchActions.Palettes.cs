using System.Collections.Immutable;
using System.Threading.Tasks;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

// The palette step's small pictures: its input in each palette for two lines, read from the input's file beside the frames and kept for the step that is selected.
public sealed partial class WorkbenchActions
{
    // The input they are of, or that is being read for them, and what came of it. The frame's thread only.
    private string? _palettesOf;
    private bool _palettesAreRead;
    private ImmutableArray<ThumbnailRaster> _palettePictures = [];

    /// <summary>Whether the selected step lays a palette on an input whose small pictures are there or on their way. Where not, its tiles show samples of the colours.</summary>
    internal bool HasPalettePictures => _palettesOf is not null && !(_palettesAreRead && _palettePictures.IsEmpty);

    /// <summary>The selected palette step's input in <paramref name="palette"/>, small; null where there is none, or not yet.</summary>
    internal ThumbnailRaster? PalettePictureOf(LinePalette? palette)
        => palette is { } one && LinePalette.All.IndexOf(one) is var at && at < _palettePictures.Length ? _palettePictures[at] : null as ThumbnailRaster?;

    /// <summary>Between frames: has the small pictures read where a palette step was selected, or its input is another file now, and lets go of them where none is.</summary>
    internal void PreparePalettePictures()
    {
        var file = TrySelected(out _, out var image, out var index) && image.Steps[index] is { Operation: PaletteOperation.Id } step ? InputOf(image, step, out _) : null;
        if (file == _palettesOf)
        {
            return;
        }

        (_palettesOf, _palettesAreRead, _palettePictures) = (file, false, []);
        if (file is null)
        {
            return;
        }

        tracker.RunGuarded(async ct =>
        {
            var pictures = await Task.Run(() => PalettePreviews.OfStretched(file), ct);
            HandToFrame(() => Show(pictures));
        }, appToken, logger, "Draw the palettes of a step's input", onError: _ => HandToFrame(() => Show([])));

        void Show(ImmutableArray<ThumbnailRaster> pictures)
        {
            // Another step may be selected by now.
            if (file == _palettesOf)
            {
                (_palettesAreRead, _palettePictures) = (true, pictures);
                state.NeedsRedraw = true;
            }
        }
    }
}

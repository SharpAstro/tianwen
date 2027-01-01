using System;
using System.Threading.Tasks;
using TianWen.Lib.Imaging;
using TianWen.Lib;

namespace TianWen.UI.Abstractions
{
    // What a palette for two lines has to know of a picture is read off its pixels (PaletteLook), which takes longer than a frame has. It is read beside the frames, and the
    // picture is drawn in the palette alone until it is there.
    public abstract partial class ImageRendererBase<TSurface>
    {
        private Task? _paletteRead;

        /// <summary>Reads what the palette lacks, one picture after the other: of the one on show first, then of the one it is compared with.</summary>
        private void ReadPaletteLooks(AstroImageDocument? shown, ViewerState state)
        {
            if (_paletteRead is { IsCompleted: false })
            {
                return;
            }

            _paletteRead = null;
            // While they are chosen from, the picture is shown in every palette, whichever is on.
            var asked = state.PalettePopover.IsOpen ? LinePalette.Foraxx.Mode : state.StretchMode;
            var lacking = shown?.LacksPaletteLook(asked, state.ColorCalibrationEnabled) is true ? shown
                : Compared is { } before && BeforeIsShownIn(before, shown, state) is var (mode, balanced) && before.LacksPaletteLook(mode, balanced) ? before
                : null;
            if (lacking is null)
            {
                return;
            }

            _paletteRead = Task.Run(async () =>
            {
                try
                {
                    // It is the same for every palette, so any will do to ask for it.
                    await lacking.ReadPaletteLookAsync(LinePalette.Foraxx.Mode).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    state.StatusMessage = $"The lines of this picture could not be read for the palette: {StatusText.FromException(ex)}";
                }
                state.NeedsRedraw = true;
            });
        }
    }
}

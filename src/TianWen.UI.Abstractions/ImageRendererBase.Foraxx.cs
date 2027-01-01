using System;
using System.Threading.Tasks;
using TianWen.Lib.Imaging;
using TianWen.Lib;

namespace TianWen.UI.Abstractions
{
    // What the Foraxx palette has to know of a picture is read off its pixels (ForaxxLook), which takes longer than a frame has. It is read beside the frames, and the
    // picture is drawn in the palette alone until it is there.
    public abstract partial class ImageRendererBase<TSurface>
    {
        private Task? _foraxxRead;

        /// <summary>Reads what the palette lacks, one picture after the other: of the one on show first, then of the one it is compared with.</summary>
        private void ReadForaxxLooks(AstroImageDocument? shown, ViewerState state)
        {
            if (_foraxxRead is { IsCompleted: false })
            {
                return;
            }

            _foraxxRead = null;
            var lacking = shown?.LacksForaxxLook(state.StretchMode, state.ColorCalibrationEnabled) is true ? shown
                : Compared is { } before && BeforeIsShownIn(before, shown, state) is var (mode, balanced) && before.LacksForaxxLook(mode, balanced) ? before
                : null;
            if (lacking is null)
            {
                return;
            }

            _foraxxRead = Task.Run(async () =>
            {
                try
                {
                    await lacking.ReadForaxxLookAsync(StretchMode.Foraxx).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    state.StatusMessage = $"The lines of this picture could not be read for the Foraxx palette: {StatusText.FromException(ex)}";
                }
                state.NeedsRedraw = true;
            });
        }
    }
}

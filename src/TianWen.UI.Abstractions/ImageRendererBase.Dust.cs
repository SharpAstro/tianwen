using System;
using System.Threading.Tasks;
using TianWen.Lib;
using TianWen.Lib.Imaging;

namespace TianWen.UI.Abstractions
{
    // Dust lanes made darker as the picture is drawn (ViewerState.DustAmount). Where they lie is looked for in the picture as it is shown (DustMap), which takes longer than a frame has, so that is done beside
    // the frames. Until they are found the picture is drawn without, and while its stretch is being changed by those found last.
    public abstract partial class ImageRendererBase<TSurface>
    {
        private Task? _dustSearch;
        private DustMap? _dustOnShow;

        /// <summary>A test seam: done once the lanes are found that are being looked for.</summary>
        internal Task DustSearch => _dustSearch ?? Task.CompletedTask;

        /// <summary>Gives each half of the view the dark structures of the picture it shows, and has those looked for that are not known: of the picture on show first, then of the one it is compared with.</summary>
        private void PrepareDust(AstroImageDocument? shown, ViewerState state)
        {
            (AstroImageDocument Picture, StretchUniforms Stretch, bool Starless)? lacking = null;
            if (shown is not null)
            {
                // A star split is drawn as its starless plate, with the stars over it.
                _preparedStretch = WithDust(shown, _preparedStretch, starless: shown.StarSplit is not null && PlanesShown(shown, state.ChannelView).Length == 3);
            }

            if (Compared is { } before && _preparedBefore is { } own)
            {
                _preparedBefore = WithDust(before, own, starless: false);
            }

            if (!ReferenceEquals(_dustOnShow, _preparedStretch.Dust))
            {
                // The layer that holds the drawn picture goes by the numbers the shader is given, and the map is none of them.
                _dustOnShow = _preparedStretch.Dust;
                InvalidateCachedImageLayer();
            }

            KeepDustMaps(_dustOnShow, !Split.IsOn ? null : _preparedBefore is { } compared ? compared.Dust : Split.ComparisonRendition(DisplayRendition.FromState(_preparedStretch, state)).Stretch.Dust);
            LookForDust(lacking, state);

            StretchUniforms WithDust(AstroImageDocument picture, in StretchUniforms stretch, bool starless)
            {
                var drawn = DisplayRendition.FromState(stretch, state).Stretch;
                if (!(drawn.DustAmount > 0f))
                {
                    return stretch;
                }

                if (lacking is null && picture.LacksDust(drawn, starless))
                {
                    lacking = (picture, drawn, starless);
                }

                return stretch with { Dust = picture.Dust };
            }
        }

        private void LookForDust((AstroImageDocument Picture, StretchUniforms Stretch, bool Starless)? lacking, ViewerState state)
        {
            // What the palette is about to learn of the picture changes how it is shown, so what was found before that would be looked for again.
            if (lacking is not var (picture, stretch, starless) || _dustSearch is { IsCompleted: false } || _paletteRead is { IsCompleted: false })
            {
                return;
            }

            _dustSearch = Task.Run(async () =>
            {
                try
                {
                    await picture.FindDustAsync(stretch, starless).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    state.StatusMessage = $"The dust lanes of this picture could not be looked for: {StatusText.FromException(ex)}";
                }
                state.NeedsRedraw = true;
            });
        }

        /// <summary>
        /// Holds on the card what the frame about to be drawn samples to make dust lanes darker, and nothing else: the map of the picture on show and that of the picture it is compared with, null where there is
        /// none. By default there is no card, and a render on the processor reads the map itself (<see cref="StretchUniforms.Dust"/>).
        /// </summary>
        protected virtual void KeepDustMaps(DustMap? shown, DustMap? compared)
        {
        }
    }
}

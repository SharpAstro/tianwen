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

        // The pinned half of a comparison shows the picture on show under the stretch it was pinned with, so its structures have a place of their own: the document keeps those of one stretch only, and the
        // two halves would take it from each other in every frame. Also written where a search ends.
        private PinnedDust? _pinnedDust;

        private sealed record PinnedDust(AstroImageDocument Picture, AstroImageDocument.DustSought Under, DustMap? Map);

        /// <summary>A test seam: done once the lanes are found that are being looked for.</summary>
        internal Task DustSearch => _dustSearch ?? Task.CompletedTask;

        /// <summary>Gives each half of the view the dark structures of the picture it shows, and has those looked for that are not known: of the picture on show first, then of the one it is compared with.</summary>
        private void PrepareDust(AstroImageDocument? shown, ViewerState state)
        {
            (AstroImageDocument Picture, StretchUniforms Stretch, bool Starless, bool Pinned)? lacking = null;
            // A star split is drawn as its starless plate, with the stars over it.
            var starless = shown?.StarSplit is not null && PlanesShown(shown, state.ChannelView).Length == 3;
            if (shown is not null)
            {
                _preparedStretch = WithDust(shown, _preparedStretch, starless);
            }

            if (Compared is { } before && _preparedBefore is { } own)
            {
                _preparedBefore = WithDust(before, own, starless: false);
            }

            PreparePinned();

            if (!ReferenceEquals(_dustOnShow, _preparedStretch.Dust))
            {
                // The layer that holds the drawn picture goes by the numbers the shader is given, and the map is none of them.
                _dustOnShow = _preparedStretch.Dust;
                InvalidateCachedImageLayer();
            }

            KeepDustMaps(_dustOnShow, !Split.IsOn ? null : _preparedBefore is { } compared ? compared.Dust : Split.ComparisonRendition(DisplayRendition.FromState(_preparedStretch, state, _source?.ChannelCount ?? 0)).Stretch.Dust);
            LookForDust(lacking, state);

            StretchUniforms WithDust(AstroImageDocument picture, in StretchUniforms stretch, bool starless)
            {
                var drawn = DisplayRendition.FromState(stretch, state, picture.UnstretchedImage.ChannelCount).Stretch;
                if (!(drawn.DustAmount > 0f))
                {
                    return stretch;
                }

                if (lacking is null && picture.LacksDust(drawn, starless))
                {
                    lacking = (picture, drawn, starless, false);
                }

                return stretch with { Dust = picture.Dust };
            }

            // The pin holds the stretch the half is drawn with, never the map it was taken with: that is of the picture that was on show then, if it had been found at all.
            void PreparePinned()
            {
                var oneColour = shown is not null && state.ChannelView.ShowsOneColourOf(shown.UnstretchedImage.ChannelCount);
                Split.NoDustOnShow = shown is not { CanDarkenDust: true } || oneColour;
                if (!Split.IsOn || Split.Mode is not SplitCompare.PinnedSettings || Split.Pinned is not { } pinned)
                {
                    _pinnedDust = null;
                    return;
                }

                if (!(pinned.Stretch.DustAmount > 0f) || shown is null || Split.NoDustOnShow)
                {
                    _pinnedDust = null;
                    Split.HoldPinnedDust(null);
                    return;
                }

                var sought = shown.SoughtUnder(pinned.Stretch, starless);
                var held = _pinnedDust is { } kept && ReferenceEquals(kept.Picture, shown) ? kept : null;
                if (shown.HasDustFor(sought))
                {
                    // The two halves show the picture under one stretch, or did when it was looked for.
                    if (held is null || held.Under != sought || !ReferenceEquals(held.Map, shown.Dust))
                    {
                        _pinnedDust = held = new PinnedDust(shown, sought, shown.Dust);
                    }
                }
                else if (held?.Under != sought)
                {
                    // After the picture on show, whose lanes come first.
                    lacking ??= (shown, pinned.Stretch, starless, true);
                }

                Split.HoldPinnedDust(held?.Map);
            }
        }

        private void LookForDust((AstroImageDocument Picture, StretchUniforms Stretch, bool Starless, bool Pinned)? lacking, ViewerState state)
        {
            // What the palette is about to learn of the picture changes how it is shown, so what was found before that would be looked for again.
            if (lacking is not var (picture, stretch, starless, pinned) || _dustSearch is { IsCompleted: false } || _paletteRead is { IsCompleted: false })
            {
                return;
            }

            _dustSearch = Task.Run(async () =>
            {
                var sought = picture.SoughtUnder(stretch, starless);
                DustMap? map = null;
                try
                {
                    map = pinned
                        ? await picture.MakeDustMapAsync(sought).ConfigureAwait(false)
                        : await picture.FindDustAsync(stretch, starless).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    state.StatusMessage = $"The dust lanes of this picture could not be looked for: {StatusText.FromException(ex)}";
                }
                if (pinned)
                {
                    // Without a map where looking failed, which is not tried again.
                    _pinnedDust = new PinnedDust(picture, sought, map);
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

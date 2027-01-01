using System;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Imaging;

namespace TianWen.UI.Abstractions
{
    /// <summary>How a set of image textures is laid out: what a draw tells the shader about the planes it samples, beside the stretch.</summary>
    /// <param name="ChannelCount">How many colours they give (<see cref="ImageRendererBase{TSurface}.ChannelTextureCount"/>).</param>
    /// <param name="SourceMode">What they hold (<see cref="ImageRendererBase{TSurface}.ImageSourceMode"/>).</param>
    /// <param name="DebayerMode">The demosaic of a raw mosaic (<see cref="ImageRendererBase{TSurface}.RawBayerDebayerMode"/>).</param>
    /// <param name="BayerOffsetX">Where its colour pattern begins, across.</param>
    /// <param name="BayerOffsetY">Where its colour pattern begins, down.</param>
    /// <param name="Width">Their width in pixels.</param>
    /// <param name="Height">Their height in pixels.</param>
    public readonly record struct TextureLayout(
        int ChannelCount, int SourceMode, int DebayerMode, int BayerOffsetX, int BayerOffsetY, int Width, int Height);

    // The left half of a before / after split where it shows other PIXELS than the right (docs/plans/before-after-slider.md). What an enhance
    // replaced is held as its document, which knows how it was shown, and never as pixels: those are on the card while somebody compares, and
    // in the document's file always.
    partial class ImageRendererBase<TSurface>
    {
        private const string ReadingPixels = "Reading pixels...";

        // The source whose pixels the live textures hold, and the channel view they were uploaded for: what an upload is about to replace.
        private IPreviewSource? _uploadedSource;
        private ChannelView _uploadedView;

        // Whose pixels the before slots hold, and for which channel view; null while they hold none.
        private (IPreviewSource Picture, ChannelView View)? _before;

        // The stretch of the before half, solved for its own picture; null where the split compares something else.
        private StretchUniforms? _preparedBefore;

        private readonly PlaneReader _beforeReader = new();

        /// <summary>Why the comparison somebody asked for could not be shown, in words; null while nothing stands against it.</summary>
        internal string? BeforeRefusal { get; private set; }

        /// <summary>
        /// How the textures a draw samples are laid out: the picture's on show, or, for the split's left half, those in the before slots. The two
        /// differ where an enhance made three colours of a raw mosaic.
        /// </summary>
        protected TextureLayout TexturesOf(bool before, ViewerState state)
            => before && _before is { } held
                ? LayoutOf(held.Picture, held.View, state.DebayerAlgorithm)
                : new TextureLayout(ChannelTextureCount, ImageSourceMode, RawBayerDebayerMode, BayerOffsetX, BayerOffsetY, ImageWidth, ImageHeight);

        /// <summary>Lets go of the picture from before, its textures and a split that shows it.</summary>
        internal void DropBefore()
        {
            BeforeRefusal = null;
            Split.DropBefore();
            FreeBeforeTextures();
        }

        private void FreeBeforeTextures()
        {
            _before = null;
            _beforeReader.LetGo();
            ReleaseBeforeImageTextures();
        }

        /// <summary>Makes the outgoing picture the before of the one about to be uploaded.</summary>
        /// <remarks>
        /// A split that is on gets its textures: they are on the card already, so they move aside and nothing is copied. With the split off they
        /// go. Kept for a press that may never come they would be one more copy of the picture, and a press has them again from the document.
        /// The document's planes go as well: it is off the screen, and its file gives them back to whoever asks. So this is called only by an upload of
        /// another source than the one on show, whose planes that upload does not read.
        /// </remarks>
        private void KeepOutgoingAsBefore(ViewerState state)
        {
            _unsharpenedUploaded = null; // the slots are the enhance's now
            BeforeRefusal = null;
            FreeBeforeTextures();
            if (_uploadedSource is not AstroImageDocument outgoing)
            {
                Split.DropBefore();
                return;
            }

            // A star split's textures are its starless plate alone; that picture is had from its document, which holds the stars too.
            if (Split.IsOn && outgoing.StarSplit is null && TryRetainImageTexturesAsBefore())
            {
                _before = (outgoing, _uploadedView);
            }

            Split.KeepBefore(state.SourceGeneration, outgoing);
            // An enhance that lands while the split is already up switches it to comparing pixels.
            Split.AdoptBeforePixels();
            outgoing.LetPlanesGo();
        }

        // Where the divider stands, or null where none is drawn. An enhance's comparison waits until the slots hold its picture for the channel
        // view on show; the planetary ones say so themselves (SplitCompareController.ResolveDividerX).
        private float? DividerX(ViewerState state)
            => Split.ResolveDividerX(Split.Mode is SplitCompare.BeforePixels ? BeforeIsOnTheCard(state) : HasBeforeImageTextures, DpiScale, _cropActive);

        private bool BeforeIsOnTheCard(ViewerState state)
            => HasBeforeImageTextures && Split.BeforeDocument is { } document
                && _before is { } held && ReferenceEquals(held.Picture, document) && held.View == state.ChannelView;

        /// <summary>
        /// Keeps the before slots to what an enhance's comparison shows now: empty while nobody compares, else its picture for the channel view on
        /// show. That is uploaded from the document, whose planes are read from its file first, off this thread, and go back once the card has
        /// them; the divider waits.
        /// </summary>
        private void SyncBeforePixels(ViewerState state)
        {
            if (!Split.IsOn || Split.Mode is not SplitCompare.BeforePixels || Split.BeforeDocument is not { } before)
            {
                StopReading(state);
                // The planetary comparisons fill the same slots and empty them themselves.
                if (_before is { } shown && ReferenceEquals(shown.Picture, Split.BeforeDocument))
                {
                    FreeBeforeTextures();
                }
                return;
            }

            if (BeforeIsOnTheCard(state))
            {
                // Another channel was chosen and taken back before its pixels were read.
                StopReading(state);
                return;
            }

            if (_beforeReader.TakeFailure(before) is { } why)
            {
                RefuseBefore(state, $"The picture from before could not be read: {why}");
                return;
            }

            if (before.ReadsItsPlanesBack && !_beforeReader.Holds(before))
            {
                _beforeReader.Request(before, state);
                return;
            }

            // Somebody asked to see it, so the card is asked for the memory, not guessed at: it says no where it has none left.
            var uploaded = TryUploadAsBefore(before, state);
            StopReading(state);
            before.LetPlanesGo();
            if (!uploaded)
            {
                RefuseBefore(state, "Not enough memory to show the picture from before. Close other programs, then try again.");
                return;
            }

            BeforeRefusal = null;
        }

        // Nobody waits for the pixels any more: they go, or as soon as a read that is still under way has ended, and so does the word that they are being read.
        private void StopReading(ViewerState state)
        {
            if (_beforeReader.LetGo() && state.StatusMessage == ReadingPixels)
            {
                state.StatusMessage = null;
            }
        }

        // The split goes off and says why. What it compares with stays known, so the next press tries again.
        private void RefuseBefore(ViewerState state, string why)
        {
            FreeBeforeTextures();
            Split.TurnOff();
            state.StatusMessage = BeforeRefusal = why;
        }

        // The planes of a source an upload puts into the texture slots, in their order: the three colours, the mosaic the shader demosaics,
        // or the one plane the channel view shows.
        private static ReadOnlySpan<int> PlanesShown(IPreviewSource source, ChannelView view)
            => view is ChannelView.Composite && source.ChannelCount >= 3 ? [0, 1, 2]
                // Composite reaches this only for an image with fewer than 3 channels, so channel 0 is what it displays. The
                // mapping itself lives on ChannelView so the cursor readout resolves it the same way.
                : (view.DisplayedSourceChannel(source.ChannelCount) ?? 0) switch { 1 => [1], 2 => [2], _ => [0] };

        // How those planes are to be read. A raw mosaic's demosaic is resolved HERE rather than passed through: Auto is a UI intent and the
        // shader has no branch for it, exactly as StretchMode.Auto never reaches the stretch.
        private static TextureLayout LayoutOf(IPreviewSource source, ChannelView view, DebayerAlgorithm algorithm)
            => source.SensorType is SensorType.RGGB && source.ChannelCount == 1 && view is ChannelView.Composite
                ? new TextureLayout(
                    3, // the shader produces RGB
                    2, // RawBayer
                    GpuDebayerMode(algorithm.ResolveAuto(isBayerMosaic: true, isColour: false, isVideoStream: source.IsVideoStream)),
                    source.BayerOffsetX, source.BayerOffsetY, source.Width, source.Height)
                : new TextureLayout(
                    PlanesShown(source, view).Length,
                    source.ChannelCount == 1 ? 1 : 0, // RawMono or ProcessedChannels
                    0, 0, 0, source.Width, source.Height);

        /// <summary>
        /// Uploads a picture into the before slots as the live upload would for the channel view on show. False where the backend has no such slots
        /// or no memory for them.
        /// </summary>
        private bool TryUploadAsBefore(IPreviewSource picture, ViewerState state)
        {
            var planes = PlanesShown(picture, state.ChannelView);
            if (_before is { } held && PlanesShown(held.Picture, held.View).Length > planes.Length)
            {
                // What is not written over would stay on the card unseen. The textures alone go: the planes about to be uploaded are held by their read,
                // and let go of they could be given back to their file before they were copied.
                ReleaseBeforeImageTextures();
            }

            _before = null;
            for (var slot = 0; slot < planes.Length; slot++)
            {
                if (!TryUploadBeforeImageChannel(picture.GetChannelData(planes[slot]), slot, picture.Width, picture.Height))
                {
                    return false;
                }
            }

            _before = (picture, state.ChannelView);
            return true;
        }

        /// <summary>The picture the before half shows; null where the two halves do not differ by their pixels.</summary>
        private AstroImageDocument? Compared => Split.IsOn && Split.Mode is SplitCompare.BeforePixels ? Split.BeforeDocument : null;

        private static (StretchMode Mode, bool Balanced) BeforeIsShownIn(AstroImageDocument before, AstroImageDocument? shown, ViewerState state) =>
        (
            // One of the two can be stretched already and the other not (the workbench's stretch step): each is then shown as it opens by itself.
            // An enhance's result is of its original's kind, whatever its statistics look like.
            shown is { IsEnhanceResult: false } && shown.IsPreStretched != before.IsPreStretched
                ? ViewerActions.StretchModeOnOpen(before, state.StretchMode)
                : state.StretchMode,
            // The switch for the balance does nothing to pixels that hold it, so it leaves the other half balanced as well.
            state.ColorCalibrationEnabled || shown is { IsColourInPixels: true }
        );

        /// <summary>
        /// The stretch of the before half: what the viewer would show that picture with under the dials as they stand now. So a dial still moves
        /// both halves, and each is solved from its own pixels.
        /// </summary>
        private StretchUniforms? PrepareBeforeStretch(AstroImageDocument? shown, ViewerState state)
        {
            if (Compared is not { } before)
            {
                return null;
            }

            if (shown is not null)
            {
                before.TakeBalanceOf(shown);
            }

            var (mode, balanced) = BeforeIsShownIn(before, shown, state);
            if (state.BackgroundNeutralizationEnabled)
            {
                before.ComputeBackgroundNeutralization(state.BackgroundNeutralizationMethod, balanced);
            }

            return before.ComputeStretchUniforms(mode, state.StretchParameters,
                bgNeutralizationStrength: state.BackgroundNeutralizationStrength,
                manualWhiteBalance: state.ManualWhiteBalance,
                applyColorCalibration: balanced);
        }

        // The plate solution of the before half, whose pixels are numbered from its own corner: the one on show moved back by the crop that made it,
        // or the picture's own where it is another size for another reason.
        private WCS? BeforeGrid(WCS? shown, AstroImageDocument? document)
        {
            if (shown is not { } wcs || BeforeImageSize is not { Width: > 0, Height: > 0 } size || size == (ImageWidth, ImageHeight))
            {
                return shown;
            }

            return document?.SourceCrop is { } crop
                ? wcs.CroppedTo(-crop.X, -crop.Y)
                : Split.BeforeDocument?.Findings.Wcs is { HasCDMatrix: true } own ? own : null as WCS?;
        }

        /// <summary>
        /// Gets hold of a document's planes for an upload, read back from its file where they went there: off the render thread, which alone calls
        /// this and looks at the end of a read in its next frame.
        /// </summary>
        private sealed class PlaneReader
        {
            private (AstroImageDocument Document, Task<PlanesPin> Read)? _current;

            /// <summary>Whether this document's planes are here, and stay until <see cref="LetGo"/>.</summary>
            public bool Holds(AstroImageDocument document) => Of(document) is { IsCompletedSuccessfully: true };

            /// <summary>Whether this document's planes are still on their way. Their end asks for a frame.</summary>
            public bool IsReading(AstroImageDocument document) => Of(document) is { IsCompleted: false };

            /// <summary>Starts the read, unless it is under way or done, and asks for a frame at its end.</summary>
            public void Request(AstroImageDocument document, ViewerState state)
            {
                if (Of(document) is not null)
                {
                    return;
                }

                LetGo();
                if (document.UnstretchedImage.PlanesNeedReload)
                {
                    state.StatusMessage = ReadingPixels;
                }

                var read = Task.Run(async () => await document.EnsurePlanesAsync().ConfigureAwait(false));
                _ = read.ContinueWith(_ => state.NeedsRedraw = true, TaskScheduler.Default);
                _current = (document, read);
            }

            /// <summary>Why this document's planes could not be read, told once.</summary>
            public string? TakeFailure(AstroImageDocument document)
            {
                if (Of(document)?.Exception is not { } failed)
                {
                    return null;
                }

                _current = null;
                return TianWen.Lib.StatusText.FromException(failed.GetBaseException());
            }

            /// <summary>
            /// Lets the planes go, which have been uploaded or which nobody wants any more; those of a read that is under way as soon as it ends.
            /// False where there were none to let go.
            /// </summary>
            public bool LetGo()
            {
                if (_current is not { } current)
                {
                    return false;
                }

                _current = null;
                if (current.Read.IsCompletedSuccessfully)
                {
                    current.Read.Result.Dispose();
                }
                else
                {
                    _ = current.Read.ContinueWith(static ended =>
                    {
                        // A failure is nobody's any more, but it is looked at, or it would be logged as one that was missed.
                        if (ended.Exception is null)
                        {
                            ended.Result.Dispose();
                        }
                    }, TaskScheduler.Default);
                }
                return true;
            }

            private Task<PlanesPin>? Of(AstroImageDocument document)
                => _current is { } current && ReferenceEquals(current.Document, document) ? current.Read : null;
        }
    }
}

using System;
using System.Collections.Generic;
using DIR.Lib;
using TianWen.Lib.Imaging;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// The before/after split: the divider's position, its drag, which comparison is shown, and the
    /// pinned settings it compares against. A <b>control</b> in the taxonomy sense
    /// (docs/architecture/widgets-and-controls.md) -- the owning widget delegates to it, and it owns all
    /// of its own state.
    /// </summary>
    /// <remarks>
    /// <para><b>This exists because the alternative was five fields on <see cref="ViewerState"/> plus a
    /// press, a move and a release branch in each of the viewer's TWO press dispatchers.</b> That shape
    /// is what rule 1 of the taxonomy calls a defect of layering, and it fails in practice as well as in
    /// principle: the split divider was added to the shared dispatcher only, so it drew, stated a resize
    /// cursor, and could not be dragged in the standalone viewer -- silently, because nothing connects
    /// the two copies.</para>
    /// <para><b>No host has a branch for it at all.</b> The divider is a declared split over the image pane
    /// (DIR.Lib 11.18's <c>Layout.Builder.Split</c> with an <c>onResize</c>), so the engine draws the line,
    /// binds its grab band from the same arrangement and owns the drag: the press, its moves and its release
    /// reach it through whichever router the host runs, and each step arrives here as <see cref="DragTo"/>.
    /// It used to arm a flag from the region's <c>onClick</c> and take its moves and release through a branch
    /// in the viewer's input handler (#1489).</para>
    /// <para>Lives in UI.Abstractions rather than DIR.Lib for now, following the <c>TrackSlider</c>
    /// precedent: prove it with a consumer, then promote. The drag half has no TianWen dependency and is
    /// a promotion candidate; see docs/plans/controls-upstreaming.md.</para>
    /// </remarks>
    public sealed class SplitCompareController
    {
        // The image-area rect the divider slides along, restated by the paint that draws it. Holding the
        // track here is what lets the drag convert a pointer position without the widget doing the
        // arithmetic -- and what keeps the drag and the divider reading the same geometry.
        private RectF32 _track;

        /// <summary>Design-unit width each half keeps, so neither can collapse to nothing (a zero-width
        /// half reads as the feature being broken rather than as the divider being at its limit).</summary>
        public const float MinHalfWidth = 24f;

        /// <summary>
        /// Divider position as a fraction (0..1) of the image area's width, or <c>null</c> when the split
        /// is off.
        /// </summary>
        public float? Fraction { get; set; }

        /// <summary>True while the user is dragging the divider.</summary>
        public bool IsDragging { get; private set; }

        /// <summary>What the left half shows.</summary>
        public SplitCompare Mode { get; set; } = SplitCompare.PinnedSettings;

        /// <summary>The pinned display settings the split compares against in
        /// <see cref="SplitCompare.PinnedSettings"/> mode, or <c>null</c> when nothing is pinned.</summary>
        public DisplayRendition? Pinned { get; private set; }

        /// <summary>
        /// The picture the left half of <see cref="SplitCompare.BeforePixels"/> shows: the one the last change of pixels replaced, or null. It is
        /// shown as the viewer showed it then, by its OWN statistics and its own colour balance: under those of the picture that replaced it, a
        /// master whose balance an enhance put into the pixels lost its colours. It holds no pixels for the split's sake
        /// (<see cref="AstroImageDocument.LetPlanesGo"/>); its file gives them where the card has none.
        /// </summary>
        public AstroImageDocument? BeforeDocument { get; private set; }

        /// <summary>The <see cref="ViewerState.SourceGeneration"/> it is the before of.</summary>
        public int BeforeGeneration { get; private set; }

        /// <summary>Whether there is a picture from before the last change of pixels to compare with.</summary>
        public bool HasBefore => BeforeDocument is not null;

        /// <summary>Says what <see cref="SplitCompare.BeforePixels"/> compares with from now on, as of the source that just replaced it.</summary>
        public void KeepBefore(int sourceGeneration, AstroImageDocument document)
        {
            BeforeGeneration = sourceGeneration;
            BeforeDocument = document;
        }

        /// <summary>Lets go of it, and takes down a split that shows it.</summary>
        public void DropBefore()
        {
            BeforeDocument = null;
            if (Mode is SplitCompare.BeforePixels)
            {
                TurnOff();
            }
        }

        /// <summary>Takes the split down, whatever it shows; nothing to do where it is off.</summary>
        public void TurnOff()
        {
            Fraction = null;
            IsDragging = false;
        }

        // One-shot: the live uniforms are solved per frame during rendering and are not stored anywhere,
        // so an input handler has nothing to copy and can only ask for the pin to happen next paint.
        private bool _pinRequested;

        /// <summary>True when the split is showing.</summary>
        public bool IsOn => Fraction is not null;

        /// <summary>True where the host says which half is which in words of its own, as the workbench does at the foot of its canvas. The viewer then writes none beside the divider.</summary>
        public bool HostNamesHalves { get; set; }

        /// <summary>True while a planetary stack is on show (a source that can show its master unsharpened). Restated by the
        /// widget each frame, like the track.</summary>
        public bool OnStackView { get; set; }

        /// <summary>True while that stack is sharpened, so there is an unsharpened master to compare it with.</summary>
        public bool SharpeningOn { get; set; }

        /// <summary>True when <see cref="SplitCompare.Unsharpened"/> has two halves that differ: a stack on show, sharpened.</summary>
        public bool StackCompares => OnStackView && SharpeningOn;

        /// <summary>True when the stack on show is over a capture's own frames, so <see cref="SplitCompare.RawVsStack"/> has a raw frame to show.</summary>
        public bool RawAvailable { get; set; }

        /// <summary>True when the OTHER stack of the capture exists (Live while Full is on show and the reverse), so <see cref="SplitCompare.LiveVsFull"/> has a second master to show.</summary>
        public bool PeerAvailable { get; set; }

        /// <summary>What the view on show is called in a Live | Full comparison (the right half): "Live" or "Full".</summary>
        public string OwnName { get; set; } = "Live";

        /// <summary>What the other stack is called (the left half).</summary>
        public string PeerName { get; set; } = "Full";

        /// <summary>
        /// Where the left half's pixels are drawn from the right half's origin, in image pixels: the raw frame's placement on the stack's
        /// disk (<see cref="SplitCompare.RawVsStack"/>), zero for every other mode but <see cref="SplitCompare.LiveVsFull"/>, where it places the other stack's disk on this one's. Set by the widget with the pixels it uploads.
        /// </summary>
        public (float X, float Y) ComparisonOffset { get; set; }

        /// <summary>The planetary comparisons a stack view offers, in the order the choice lists them: Unsharpened first, the default.</summary>
        public static ReadOnlySpan<SplitCompare> PlanetaryChoices => [SplitCompare.Unsharpened, SplitCompare.RawVsStack, SplitCompare.LiveVsFull];

        /// <summary>
        /// Picks which planetary comparison the open split shows. A no-op unless the split is on over a stack view: the choice is this
        /// control's state, per viewer, and never saved. An option that cannot compare is still chosen (its reason is shown by
        /// <see cref="AvailabilityOf"/>), so the dimmed state says why instead of the press doing nothing.
        /// </summary>
        public void ChoosePlanetary(SplitCompare mode)
        {
            if (IsOn && OnStackView && mode is SplitCompare.Unsharpened or SplitCompare.RawVsStack or SplitCompare.LiveVsFull)
            {
                Mode = mode;
            }
        }

        private const string RawUnavailableReason = "Nothing to compare: this stack's frames are not in hand here (a node's masters, or a master opened as a file). Open the capture's SER (Shift+K).";

        private const string PeerUnavailableReason = "Nothing to compare: the other stack does not exist yet. Build the Full stack (Auto, Shift+K), or open the capture where its Full master is beside it.";

        private const string SharpeningOffReason = "Nothing to compare: sharpening is off, so the master is shown as stacked. Turn sharpening on (Enhance) to compare it with the unsharpened master.";

        /// <summary>Restates the track the divider slides along. Call from the paint that draws it.</summary>
        public void SetTrack(in RectF32 track) => _track = track;

        /// <summary>
        /// One step of the divider's drag: the divider's centre <paramref name="offset"/> surface pixels from the
        /// track's left edge, and whether this step is the release that ends the drag. Called by the declared
        /// divider's resize, never by a host.
        /// </summary>
        /// <remarks>
        /// A step that arrives with the split off is dropped rather than applied: the drag outlives nothing, but a
        /// capture armed before a toggle still delivers its release, and applying it would turn the split back on.
        /// </remarks>
        public void DragTo(float offset, bool ended)
        {
            if (Fraction is null)
            {
                IsDragging = false;
                return;
            }

            IsDragging = !ended;
            if (_track.Width > 0f)
            {
                var before = Fraction;
                Fraction = Math.Clamp(offset / _track.Width, 0f, 1f);
                LastDragSweep = SweepBetween(before, Fraction);
            }
        }

        /// <summary>
        /// The strip the divider just swept across, or null when it has not moved. Only these pixels
        /// differ between the two frames.
        /// </summary>
        /// <remarks>
        /// <para>Both halves draw the SAME quad into complementary clips, so moving the divider
        /// changes nothing except which side of it each pixel belongs to -- and therefore only the
        /// pixels between the old and the new position. Everything to the left of both, and
        /// everything to the right of both, is identical.</para>
        /// <para>Widened by the half LABELS' own measured extents, because they are aligned against
        /// the divider and travel with it -- so the strip that changed is wider than the divider's own
        /// path. That widening used to be a guessed constant, and a guess cannot work here: the labels
        /// name WHAT DIFFERS between the two halves, so their width is a property of the user's
        /// settings rather than of the layout. See <see cref="SetLabelExtents"/>.</para>
        /// <para>Worth knowing what this does NOT fix: a RAPID drag sweeps most of the pane, so the
        /// strip approaches the whole thing and the saving approaches nothing. It helps a slow,
        /// deliberate comparison. Making a fast drag cheap needs the two renditions cached, which is
        /// a layer per rendition.</para>
        /// </remarks>
        public RectF32? LastDragSweep { get; private set; }

        /// <summary>
        /// How far the half labels reach either side of the divider, in surface pixels. Call from the
        /// paint that draws them, with the extents it just measured.
        /// </summary>
        /// <remarks>
        /// <para><b>This replaced a guessed 220-unit margin that was wrong twice over.</b> It was a
        /// DESIGN-unit constant subtracted from a SURFACE-pixel coordinate and never scaled, so a 150%
        /// display got two thirds of the slack it was owed -- and the labels are the delta between the
        /// two halves, so two differing controls already outgrow 220 units at 100%. Dragging the
        /// divider then left the head of the left label and the tail of the right one on screen.</para>
        /// <para>Measured at PAINT and read during INPUT, so these are the extents at the divider's OLD
        /// position -- which is what the sweep needs, since a label's width depends on the controls and
        /// those do not change while the divider is being dragged. Reported whether or not the label was
        /// actually drawn, so the frame where one stops fitting its half still erases it.</para>
        /// </remarks>
        public void SetLabelExtents(float left, float right)
        {
            _labelExtentLeft = MathF.Max(0f, left);
            _labelExtentRight = MathF.Max(0f, right);
        }

        private float _labelExtentLeft;
        private float _labelExtentRight;

        private RectF32? SweepBetween(float? from, float? to)
        {
            if (from is not { } a || to is not { } b || _track.Width <= 0f)
            {
                return null;
            }

            var x0 = _track.X + MathF.Min(a, b) * _track.Width - _labelExtentLeft;
            var x1 = _track.X + MathF.Max(a, b) * _track.Width + _labelExtentRight;
            x0 = MathF.Max(x0, _track.X);
            x1 = MathF.Min(x1, _track.X + _track.Width);
            return x1 <= x0 ? null : new RectF32(x0, _track.Y, x1 - x0, _track.Height);
        }
        /// <summary>
        /// Toggles the split on or off.
        /// </summary>
        /// <remarks>
        /// Enabling and pinning are ONE action, deliberately: a divider that is up with nothing to
        /// compare against draws two identical halves, which is indistinguishable from the feature being
        /// broken. When pre-enhance pixels are retained those win, because a user who just enhanced wants
        /// to compare PIXELS -- which also makes the mode a consequence of what exists rather than a
        /// setting to learn.
        /// </remarks>
        public void Toggle(bool hasBeforePixels, bool hasCrop = false)
        {
            if (IsOn)
            {
                TurnOff();
                return;
            }

            if (StackCompares)
            {
                // On a planetary stack the sharpening IS the enhance, and the question is what it did. The before slots on such a
                // view are this mode's own, so retained pixels never outrank it.
                Mode = SplitCompare.Unsharpened;
            }
            else if (RawCompares(hasBeforePixels, hasCrop))
            {
                // A stack with no sharpening: what stacking bought is the question left.
                Mode = SplitCompare.RawVsStack;
            }
            else if (hasBeforePixels)
            {
                Mode = SplitCompare.BeforePixels;
            }
            else if (hasCrop)
            {
                // A crop with nothing enhanced yet: what the user just did IS the difference, and the
                // question it raises -- what did that take off? -- has no other answer in the app.
                // Pinning the settings here would put two identically-framed halves on screen instead.
                Mode = SplitCompare.CropExtent;
            }
            else
            {
                Mode = SplitCompare.PinnedSettings;
                _pinRequested = true;
            }

            Fraction = 0.5f;
        }

        /// <summary>
        /// Adopts freshly-retained pre-enhance pixels, switching an already-open split over to comparing
        /// PIXELS.
        /// </summary>
        /// <remarks>
        /// <para><see cref="Toggle"/> states the rule -- retained pixels win, because a user who just
        /// enhanced wants to compare pixels, "which also makes the mode a consequence of what exists
        /// rather than a setting to learn". That rule was only ever applied at the moment A/B was
        /// pressed, so enhancing while the split was ALREADY up left it comparing settings: both halves
        /// then draw enhanced pixels, differing only by a frozen set of dials, and NOTHING on screen says
        /// an enhance happened. Reported as "the after side doesn't show that we did AI".</para>
        /// <para>A consequence of what exists has to be re-evaluated when what exists changes, which is
        /// what this is. <see cref="RequestPin"/> (Shift+A) remains the explicit way back to comparing
        /// settings, so the switch costs the user nothing they cannot undo.</para>
        /// </remarks>
        public void AdoptBeforePixels()
        {
            if (IsOn && Mode is SplitCompare.PinnedSettings or SplitCompare.CropExtent)
            {
                Mode = SplitCompare.BeforePixels;
            }
        }

        /// <summary>
        /// Pins the current display settings as what the split compares against, turning it on if it was
        /// off. The "pin, then fiddle" gesture: pin what you have, then move the dials and watch the
        /// difference.
        /// </summary>
        public void RequestPin()
        {
            Mode = SplitCompare.PinnedSettings;
            _pinRequested = true;
            Fraction ??= 0.5f;
        }

        /// <summary>
        /// Consumes a pending pin request against the rendition being displayed right now. Called from
        /// the paint, the one place the live uniforms exist.
        /// </summary>
        public void ConsumePinRequest(in DisplayRendition live, in DisplayControls liveControls)
        {
            if (_pinRequested)
            {
                Pinned = live;
                // The controls are pinned WITH the rendition, because the label has to answer "what
                // differs" and a rendition cannot: its fields are derived and coupled, so a diff of
                // them names controls the user never touched.
                PinnedControls = liveControls;
                _pinRequested = false;
            }
        }

        /// <summary>
        /// Gives the pinned rendition the dark structures of the picture on show, as its own stretch shows it; null where there are none to draw. The map it was pinned with is of the picture that was on show
        /// then, and everyone who draws the pinned half takes it from <see cref="Pinned"/>.
        /// </summary>
        internal void HoldPinnedDust(DustMap? map)
        {
            if (Pinned is { } pinned && !ReferenceEquals(pinned.Stretch.Dust, map))
            {
                Pinned = pinned with { Stretch = pinned.Stretch with { Dust = map } };
            }
        }

        /// <summary>Whether what the frame draws has no dust lanes on either half whatever the dial says (a raw frame, a video, one colour by itself): then neither label names them.</summary>
        internal bool NoDustOnShow { get; set; }

        /// <summary>The user-facing controls as they stood when the pin was taken.</summary>
        /// <remarks>
        /// Starts at <see cref="DisplayControls.Defaults"/>, never <c>default</c>: an all-zero struct
        /// describes a white balance of (0,0,0) and a stretch of (0, -0), so a controller with no pin
        /// yet would label its own untouched half with settings no viewer has ever displayed.
        /// </remarks>
        public DisplayControls PinnedControls { get; private set; } = DisplayControls.Defaults;

        /// <summary>
        /// Drops a before that no longer belongs to what is displayed, and takes the split
        /// down with it. Returns true when something was dropped, so the caller can free the pixels.
        /// </summary>
        /// <remarks>
        /// This is INVALIDATION, not eviction: the pixels are the before of a source that is gone, so
        /// there is nothing to reload. Asked where the comparison is DRAWN, so none of the eight paths
        /// that swap the displayed image has to remember it.
        /// </remarks>
        public bool DropIfStale(int sourceGeneration)
        {
            if (!HasBefore || BeforeGeneration == sourceGeneration)
            {
                return false;
            }

            DropBefore();
            return true;
        }

        /// <summary>
        /// Whether a comparison mode has what it needs, and when it has not, why in plain words. The ONE rule:
        /// <see cref="ResolveDividerX"/> (is a divider drawn) and the toolbar's A | B button (is it dim, and what
        /// its tooltip says) both read it, so the two can never disagree.
        /// </summary>
        public (bool Available, string? Reason) AvailabilityOf(SplitCompare mode, bool hasBeforePixels, bool hasCrop)
            => mode switch
            {
                SplitCompare.BeforePixels => hasBeforePixels
                    ? (true, null)
                    : (false, "Nothing to compare: the image is not enhanced. Enhance it first."),
                SplitCompare.CropExtent => hasCrop
                    ? (true, null)
                    : (false, "Nothing to compare: the image is not cropped. Crop it first (Shift+C)."),
                SplitCompare.Unsharpened => !OnStackView
                    ? (false, "Nothing to compare: only a planetary stack view has an unsharpened master. Open one (Shift+K).")
                    : SharpeningOn ? (true, null) : (false, SharpeningOffReason),
                SplitCompare.RawVsStack => !OnStackView
                    ? (false, "Nothing to compare: only a planetary stack view has a raw frame to compare with. Open one (Shift+K).")
                    : RawAvailable ? (true, null) : (false, RawUnavailableReason),
                SplitCompare.LiveVsFull => !OnStackView
                    ? (false, "Nothing to compare: only a planetary stack view has a Live and a Full stack to compare. Open one (Shift+K).")
                    : PeerAvailable ? (true, null) : (false, PeerUnavailableReason),
                _ => Pinned is not null || _pinRequested
                    ? (true, null)
                    : (false, "Nothing is pinned yet: pin the display settings (right-click or Shift+A), then move a dial."),
            };

        /// <summary>The mode <see cref="Toggle"/> picks when pressed with the split off, by the same precedence.</summary>
        public static SplitCompare ModeOnPress(bool hasBeforePixels, bool hasCrop, bool stackCompares = false, bool rawCompares = false)
            => stackCompares ? SplitCompare.Unsharpened
                : rawCompares ? SplitCompare.RawVsStack
                : hasBeforePixels ? SplitCompare.BeforePixels : hasCrop ? SplitCompare.CropExtent : SplitCompare.PinnedSettings;

        // A stack with nothing else to compare, and its raw frame in hand: a press compares the frame with the stack.
        private bool RawCompares(bool hasBeforePixels, bool hasCrop) => OnStackView && RawAvailable && !hasBeforePixels && !hasCrop;

        /// <summary>
        /// What the A | B button says in advance. <c>Compares</c> is true when a press (or the open split) shows two
        /// halves that differ; otherwise <c>Reason</c> says what to do. A split that is on is judged by its own mode;
        /// one that is off by what a press would pick, where pinning compares identical halves until a dial moves.
        /// </summary>
        public (bool Compares, string? Reason) ButtonState(bool hasBeforePixels, bool hasCrop)
        {
            if (IsOn)
            {
                var (available, reason) = AvailabilityOf(Mode, hasBeforePixels, hasCrop);
                return (available, reason);
            }

            if (OnStackView && !SharpeningOn && !RawAvailable && !hasBeforePixels && !hasCrop)
            {
                return (false, SharpeningOffReason);
            }

            return ModeOnPress(hasBeforePixels, hasCrop, StackCompares, RawCompares(hasBeforePixels, hasCrop)) is SplitCompare.PinnedSettings
                ? (false, "Nothing to compare yet: a press pins the display settings, then move a dial (stretch, white balance, boost) to see the difference. Enhancing or cropping also gives something to compare.")
                : (true, null);
        }

        /// <summary>
        /// The divider's X in surface pixels, or <c>null</c> when the split is off or cannot be shown.
        /// </summary>
        /// <param name="hasBeforePixels">Whether the backend is holding pre-enhance pixels.</param>
        /// <param name="dpiScale">Scales <see cref="MinHalfWidth"/> into surface pixels.</param>
        public float? ResolveDividerX(bool hasBeforePixels, float dpiScale, bool hasCrop = false)
        {
            if (Fraction is not { } fraction)
            {
                return null;
            }

            // Each mode has its own precondition (AvailabilityOf), and a mode whose precondition fails must
            // not draw a divider: two identical halves with a line between them is indistinguishable from a bug.
            if (!AvailabilityOf(Mode, hasBeforePixels, hasCrop).Available)
            {
                return null;
            }

            // Its left half is uploaded by the widget's next frame after the press; until then both halves would be the live one.
            if (Mode is SplitCompare.Unsharpened or SplitCompare.RawVsStack or SplitCompare.LiveVsFull && !hasBeforePixels)
            {
                return null;
            }

            var minHalf = MinHalfWidth * dpiScale;
            if (_track.Width <= minHalf * 2f)
            {
                return null;
            }

            var x = _track.X + Math.Clamp(fraction, 0f, 1f) * _track.Width;
            return Math.Clamp(x, _track.X + minHalf, _track.Right - minHalf);
        }

        /// <summary>The rendition the left half draws with, given the one being displayed live.</summary>
        public DisplayRendition ComparisonRendition(in DisplayRendition live)
            => Mode is SplitCompare.BeforePixels or SplitCompare.CropExtent or SplitCompare.Unsharpened or SplitCompare.RawVsStack or SplitCompare.LiveVsFull ? live : Pinned ?? live;

        /// <summary>Whether the left half samples the retained pixels rather than the live ones.</summary>
        public bool ComparesPixels => Mode is SplitCompare.BeforePixels or SplitCompare.Unsharpened or SplitCompare.RawVsStack or SplitCompare.LiveVsFull;

        /// <summary>
        /// Whether the left half is the same pixels WITHOUT the display crop. The one mode whose halves
        /// deliberately cover different areas of the frame; every other one differs in what is drawn,
        /// not in how much.
        /// </summary>
        public bool ComparesCropExtent => Mode is SplitCompare.CropExtent;

        /// <summary>What each half is, named for the user.</summary>
        /// <remarks>
        /// <para>A split with no labels does not say what it is COMPARING, and here that is not
        /// derivable from the picture: the left half is either pre-enhance pixels or the same pixels
        /// under a frozen set of display settings, and after a few button presses the difference on
        /// screen looks the same either way.</para>
        /// <para>"Pinned" rather than naming the settings themselves: a rendition is a stretch mode,
        /// parameters, white balance, curves, HDR and background neutralisation at once, and a label
        /// listing them would be longer than the pane. What the user needs to know is that the left
        /// half stopped following the controls, which is what "Pinned" says.</para>
        /// </remarks>
        /// <param name="pixelsEnhanced">
        /// Whether the pixels BOTH halves are drawing have an enhancement applied. Only consulted in
        /// <see cref="SplitCompare.PinnedSettings"/> mode, where it is the one fact the labels otherwise
        /// cannot state: the enhance is common to both halves, so it is not a difference between them and
        /// the delta label correctly stays silent about it -- leaving nothing at all to say the image is
        /// enhanced. Reachable when the before-pixel cache was skipped under memory pressure, so there
        /// were no pre-enhance pixels to switch to.
        /// </param>
        public (string Left, string Right) HalfLabels(in DisplayControls live, bool pixelsEnhanced = false)
        {
            if (Mode is SplitCompare.CropExtent)
            {
                // Names the axis, which here is the FRAME rather than the pixels: same data, same dials,
                // one side showing what the crop took off.
                return ("Uncropped", "Cropped");
            }

            if (Mode is SplitCompare.Unsharpened)
            {
                // The sharpening is the difference, and the display settings are the live ones on both halves, as for BeforePixels.
                return ("Unsharpened", "Sharpened");
            }

            if (Mode is SplitCompare.RawVsStack)
            {
                // What stacking bought: the one frame at the playhead against the stack, under the same display settings.
                return ("Raw", "Stack");
            }

            if (Mode is SplitCompare.LiveVsFull)
            {
                // The two stacks of one capture, each sharpened by the same dials: the other is the left half, the one on show the right.
                return (PeerName, OwnName);
            }

            if (Mode is SplitCompare.BeforePixels)
            {
                // Pixel comparison: the display settings are IDENTICAL on both halves by construction
                // (ComparisonRendition hands the live rendition to both), so there is nothing to name --
                // and the enhance IS the difference here, which is what these two words already say.
                return ("Before", "After");
            }

            var pinned = NoDustOnShow ? PinnedControls.WithoutDust() : PinnedControls;
            var drawnLive = NoDustOnShow ? live.WithoutDust() : live;
            if (_labelLive is not { } cached || !drawnLive.Equals(cached) || !pinned.Equals(_labelPinned)
                || pixelsEnhanced != _labelEnhanced)
            {
                _labelLive = drawnLive;
                _labelPinned = pinned;
                _labelEnhanced = pixelsEnhanced;
                (_pinnedLabel, _liveLabel) = DisplayControls.Labels(pinned, drawnLive, _labelScratch);

                if (pixelsEnhanced)
                {
                    // On BOTH halves, deliberately. A fact that is true of both, stated on one, reads as
                    // a difference -- which is the exact error the delta label was built to avoid. Saying
                    // it twice is the honest shape: it is a property of the pixels underneath, not of
                    // either side of the divider.
                    _pinnedLabel += EnhancedSuffix;
                    _liveLabel += EnhancedSuffix;
                }
            }
            return (_pinnedLabel, _liveLabel);
        }

        private const string EnhancedSuffix = " + AI";

        // Memoised on the live controls: this is asked once per painted frame and the answer only
        // moves when a control does. DisplayControls is a record struct, so the check is a field
        // compare and the string is rebuilt a handful of times per session rather than 60 times a
        // second.
        // NULLABLE, so "nothing cached yet" is distinguishable from "cached the default value". A
        // non-nullable key starts equal to a perfectly valid query -- default controls, which is
        // exactly the state a fresh pin is compared against -- and the first answer is then the
        // placeholder rather than the computed one.
        private DisplayControls? _labelLive;
        private DisplayControls _labelPinned;
        private bool _labelEnhanced;
        private string _pinnedLabel = "Pinned";
        private string _liveLabel = "Live";
        private readonly List<string> _labelScratch = new();
    }
}

using System.Collections.Generic;
using DIR.Lib;

namespace TianWen.UI.Abstractions
{
    // Which rects this frame changed, so the surface can repaint those instead of everything. The
    // measurement that justifies it: repainting the whole window to update one number in the status bar
    // costs 8% GPU on an Adreno X1-85 over a 4 Mpix pane, and a viewer's most common gesture by far is
    // moving the pointer across the image, which changes exactly that one number.
    //
    // SAFE BY CONSTRUCTION, which is the only way this can be maintained. A frame that asks for a
    // repaint without saying what changed gets a FULL one, so the default for any code path -- including
    // one written later by someone who has never read this file -- is the old behaviour. Only a site
    // that positively knows what moved may narrow it, and narrowing wrongly is the one failure mode that
    // shows on screen (stale pixels), while failing to narrow merely costs what it always cost.
    public abstract partial class ImageRendererBase<TSurface>
    {
        private readonly List<RectF32> _damage = [];
        private bool _fullDamage;
        private bool _narrowedThisEvent;

        /// <summary>
        /// Declares that only <paramref name="rect"/> changed. Call ONLY where the full extent of the
        /// change is known.
        /// </summary>
        protected void RequestDamage(RectF32 rect)
        {
            if (rect.Width <= 0f || rect.Height <= 0f)
            {
                return;
            }

            _damage.Add(rect);
            _narrowedThisEvent = true;
        }

        /// <summary>
        /// Where the host shows the values under the pointer, in the surface's pixels: for a host with a place of its own for them (the workbench's pixel strip), which
        /// says so as it paints, and says an empty one where that place shows no values (the workbench: on its pages and in the Log and Files views). A canvas that
        /// draws no picture for another reason still names its place, and a move over it repaints that place with the values of the picture the viewer was last
        /// given. Null for a host that has none: the info panel has them.
        /// </summary>
        public RectF32? HostReadout { get; set; }

        // Declares the places a move over the picture changes: the host's own, and the info panel's list of values, each where it is on show. False where
        // neither is, and where the host hands over an empty place.
        private bool DamageReadouts(ViewerState state)
        {
            if (HostReadout is { } none && (none.Width <= 0f || none.Height <= 0f))
            {
                return false;
            }

            var host = HostReadout ?? default;
            var panel = state.ShowInfoPanel ? _layout.InfoPanel : default;
            RequestDamage(host);
            RequestDamage(panel);
            return host is { Width: > 0f, Height: > 0f } || panel is { Width: > 0f, Height: > 0f };
        }

        /// <summary>Declares that an unknown region changed, so the whole surface must be repainted.</summary>
        public void RequestFullFrameDamage() => _fullDamage = true;

        /// <summary>
        /// Takes the damage accumulated for the frame about to be drawn. False means repaint everything,
        /// which is also the answer when nothing was declared at all -- a frame being drawn for a reason
        /// nobody described is not a frame to take chances with.
        /// </summary>
        public bool TryTakeFrameDamage(List<RectF32> into)
        {
            var narrow = !_fullDamage && _damage.Count > 0;
            if (narrow)
            {
                into.AddRange(_damage);
            }

            _damage.Clear();
            _fullDamage = false;
            return narrow;
        }

        /// <summary>
        /// Wraps input dispatch so any handler that requests a repaint without narrowing gets a full
        /// one.
        /// </summary>
        /// <remarks>
        /// Both signals matter and they are not the same: a handler's RETURN value asks the host to draw,
        /// and several handlers instead set <c>ViewerState.NeedsRedraw</c> and fall through. Watching only
        /// one of them would let the other silently inherit a narrowed region belonging to a different
        /// change -- which is exactly the shape of bug that makes damage tracking distrusted.
        /// </remarks>
        /// <remarks>
        /// Sealed, so every viewer's input passes through this wrapper. VkPlanetaryTab used to override it
        /// for its picture-in-picture's drag, which kept it open; that drag is now a press declared on the
        /// capture panel (<see cref="PlanetaryControlPanel"/>, #1635), and nothing else overrides it.
        /// </remarks>
        public sealed override bool HandleInput(InputEvent evt)
        {
            _narrowedThisEvent = false;
            var redrawBefore = _state?.NeedsRedraw ?? false;

            var handled = HandleViewerInput(evt);

            var askedForAFrame = handled || (_state?.NeedsRedraw ?? false) != redrawBefore;
            if (askedForAFrame && !_narrowedThisEvent)
            {
                RequestFullFrameDamage();
            }

            return handled;
        }
    }
}

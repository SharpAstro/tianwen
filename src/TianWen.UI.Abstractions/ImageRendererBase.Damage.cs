using System;
using DIR.Lib;

namespace TianWen.UI.Abstractions
{
    // Which rects a gesture changed, so the window can repaint those instead of everything. The
    // measurement that justifies it: repainting the whole window to update one number in the status bar
    // costs 8% GPU on an Adreno X1-85 over a 4 Mpix pane, and a viewer's most common gesture by far is
    // moving the pointer across the image, which changes exactly that one number.
    //
    // SAFE BY CONSTRUCTION, which is the only way this can be maintained. A frame that is asked for
    // without saying what changed is a FULL one, so the default for any code path -- including
    // one written later by someone who has never read this file -- is the old behaviour. Only a site
    // that positively knows what moved may say so, and saying it wrongly is the one failure mode that
    // shows on screen (stale pixels), while failing to say it merely costs what it always cost.
    //
    // The viewer keeps no list of its own. It says it to its host, in the moment of the change, and the
    // host's event loop holds it against everything else the same frame was asked for (FrameDemand): a
    // raised redraw flag, a handler that took an input and said nothing, each makes the frame full.
    public abstract partial class ImageRendererBase<TSurface>
    {
        /// <summary>
        /// What the host does with a rectangle that is all that has changed (<see cref="FrameDemand.OnlyThisChanged"/>). Null in a host that repaints everything
        /// with every frame, as the GUI's window does where it shows the viewer.
        /// </summary>
        public Action<RectF32>? OnlyThisChanged { get; set; }

        /// <summary>
        /// Says that only <paramref name="rect"/> changed. Call ONLY where the full extent of the
        /// change is known. False where nobody listens, and for an empty rectangle.
        /// </summary>
        private bool SayWhatChanged(RectF32 rect)
        {
            if (OnlyThisChanged is not { } say || rect is not { Width: > 0f, Height: > 0f })
            {
                return false;
            }

            say(rect);
            return true;
        }

        /// <summary>
        /// Where the host shows the values under the pointer, in the surface's pixels: for a host with a place of its own for them (the workbench's pixel strip), which
        /// says so as it paints, and says an empty one where that place shows no values (the workbench: on its pages and in the Log and Files views). A canvas that
        /// draws no picture for another reason still names its place, and a move over it repaints that place with the values of the picture the viewer was last
        /// given. Null for a host that has none: the info panel has them.
        /// </summary>
        public RectF32? HostReadout { get; set; }

        // Says which places a move over the picture changes: the host's own, and the info panel's list of values, each where it is on show. False where
        // neither is, and where the host hands over an empty place.
        private bool SayReadoutsChanged(ViewerState state)
        {
            if (HostReadout is { } none && (none.Width <= 0f || none.Height <= 0f))
            {
                return false;
            }

            var host = HostReadout ?? default;
            var panel = state.ShowInfoPanel ? _layout.InfoPanel : default;
            SayWhatChanged(host);
            SayWhatChanged(panel);
            return host is { Width: > 0f, Height: > 0f } || panel is { Width: > 0f, Height: > 0f };
        }
    }
}

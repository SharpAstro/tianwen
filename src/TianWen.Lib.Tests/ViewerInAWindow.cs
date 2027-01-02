using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using TianWen.UI.Abstractions;

namespace TianWen.Lib.Tests;

/// <summary>
/// A viewer alone in a window, with no host round it: the hosts' rule of when a frame is drawn and what it repaints (<see cref="FrameDemand"/>), their way of handing it input
/// (a router, and the viewer for what that leaves), and the event loop's stand-in.
/// </summary>
internal sealed class ViewerInAWindow
{
    private readonly FrameDemand _frames;

    internal ViewerInAWindow(ImageRendererBase<RgbaImage> viewer, RgbaImageRenderer renderer, IPreviewSource source, ViewerState state)
    {
        _frames = new FrameDemand(state.Redraw);
        viewer.OnlyThisChanged = _frames.OnlyThisChanged;
        Router = new InputRouter(viewer.Ui, new BackgroundTaskTracker(), _frames.RouterAsks)
        {
            Widgets = () => [viewer],
            Unhandled = viewer.HandleInput,
        };
        Loop = new LoopStandIn(renderer, new FakeTimeProviderWrapper(), () => _frames.IsWanted(owed: false), BeforeFrame, () => viewer.Render(source, state), _frames.End, () => state.Redraw.IsRaised);
        _frames.Loop = Loop;
    }

    internal LoopStandIn Loop { get; }

    internal InputRouter Router { get; }

    /// <summary>Hands the window an input, as the loop does. True where it was taken.</summary>
    internal bool Handle(InputEvent input) => Loop.Handle(input, evt => evt is InputEvent.MouseMove move ? _frames.Move(Router, move) : Router.Handle(evt));

    /// <summary>Draws the frame that is owed, and answers what it repainted: rectangles, or none of them for the whole window. Fails where none is owed.</summary>
    internal RectF32[] Draw()
    {
        Loop.Ask().ShouldBeTrue("a frame is owed");
        Loop.Draw();
        return Loop.Repainted;
    }

    private void BeforeFrame()
    {
        _frames.Begin();
        _frames.Prepared(changed: false);
    }
}

using System;
using System.Threading;
using DIR.Lib;
using Microsoft.Extensions.Logging;

using TianWen.Lib.Devices;

namespace TianWen.UI.Abstractions;

/// <summary>
/// Everything <c>tianwen-fits</c> does with input and between frames that is not SDL, Vulkan or the
/// window: the input router and what it falls back to, this host's toolbar policy, the steps that may
/// swap the document, the redraw question and the signals that reach the controller.
/// </summary>
/// <remarks>
/// <para>
/// It used to be written inline in <c>Program.cs</c>, where no test could reach it. The tests drove the
/// viewer through a COPY of this wiring (<c>UiRouting.RouterFor</c>), so a host that wired its router
/// differently from the copy passed every test: that is how a routed press on four regions of this host
/// did nothing while the suite was green. The host and the tests now construct this one class, so the
/// path a test drives is the path the window runs.
/// </para>
/// <para>
/// The GUI's viewer tab is a different host with a different policy (it cycles every stateful toolbar
/// button and has no reverse), which is why this is the STANDALONE viewer's host and not "the" viewer
/// host.
/// </para>
/// </remarks>
public sealed class StandaloneViewerHost<TSurface>
{
    private readonly ImageRendererBase<TSurface> _viewer;
    private readonly ViewerState _state;
    private readonly ViewerController _controller;
    private readonly BackgroundTaskTracker _tracker;
    private readonly SignalBus _bus;
    private readonly ILogger _logger;
    private readonly IExternal? _external;
    private readonly CancellationToken _appToken;

    /// <param name="external">Where the Best stack panel's telescope is remembered; null keeps it for the run only (a test).</param>
    public StandaloneViewerHost(ImageRendererBase<TSurface> viewer, ViewerState state, ViewerController controller,
        BackgroundTaskTracker tracker, SignalBus bus, ILogger logger, IExternal? external, CancellationToken appToken)
    {
        _viewer = viewer;
        _state = state;
        _controller = controller;
        _tracker = tracker;
        _bus = bus;
        _logger = logger;
        _external = external;
        _appToken = appToken;

        if (external is not null)
        {
            tracker.Run(() => PlanetaryTelescopePersistence.LoadAsync(state, external, appToken), "Restore the panel's telescope");
        }

        // Keys go through the engine's router, which answers the three things every surface answers the
        // same way -- an overlay that claimed the keyboard, a chord declared on a painted node, the focused
        // field -- before anything of this viewer's own runs. Presses route the same way: the regions the
        // last paint declared answer first, and whatever they decline reaches HandleUnroutedPress.
        //
        // A frame the ROUTER asks for repaints the whole surface. It asks for a changed hover, a tooltip, a
        // dial's drag or a focus change, none of which it can bound, and it asks BEFORE the viewer's own move
        // handler runs, which narrows a move's damage to the pixel readout: without the full frame a
        // button crossed while the pointer changed picture pixel kept its old fill.
        Router = new InputRouter(viewer.Ui, tracker, () =>
        {
            state.NeedsRedraw = true;
            viewer.RequestFullFrameDamage();
        })
        {
            Widgets = () => [viewer],
            Unhandled = evt => evt is InputEvent.MouseDown down
                ? HandleUnroutedPress(down)
                : viewer.HandleInput(evt),
        };

        // A link -- the object panel's Wikipedia and sky-atlas links, a picture's credit -- opens through the
        // signal the "?" menu's rows already post, which Program.cs answers with the OS browser. The GUI wires
        // its own router the same way (GuiEventHandlerBase). This host had no subscriber, so every link in the
        // viewer drew, took the hand pointer, swallowed the press and opened nothing (2026-09-18).
        Router.OpenUrl += url => bus.Post(new OpenUrlSignal(url));

        // THIS host's toolbar policy, which is not the embedded one. A left press opens whichever menu the
        // button has (OpenToolbarDropdown answers false for a button with none, so no parallel list of which
        // buttons are dropdowns is needed here); a right press falls past it so power users can still
        // reverse-cycle without summoning the popup; and an action the pure-state handler does not own goes
        // to the controller, which is where the DI-dependent ones live.
        //
        // The GUI's viewer tab wants none of that -- it cycles every stateful button and has no reverse --
        // and the two policies used to be two press WALKS, which is how single-click selection stayed broken
        // here after the embedded one was fixed. One hook, two policies, one walk.
        //
        // It runs every press, so it answers true. A key for an action only the controller can run (the solve,
        // Enhance, the crop, Open) presses its button, so it arrives here too: one path to the controller.
        viewer.ToolbarPressPolicy = (viewerState, action, button) =>
        {
            if (button == MouseButton.Left && viewer.OpenToolbarDropdown(viewerState, action))
            {
                return true;
            }

            var reverse = button == MouseButton.Right;
            if (!ViewerActions.HandleToolbarAction(viewerState, controller.Source, action, reverse,
                    split: viewer.Split, hasBeforePixels: viewer.Split.HasBefore,
                    hasCrop: viewer.HasDisplayCrop))
            {
                controller.HandleToolbarAction(action, reverse, appToken);
            }
            return true;
        };
        viewer.AppToken = appToken;

        // The one app-level action the renderer still reaches by posting is the save below. The solve, Enhance,
        // the crop and Open are presses (their keys press their buttons), and reach the controller through the
        // policy above. The ones that need the window or the shell (exit, fullscreen, opening a URL) stay with
        // the host that has them.

        // The Save dropdown's two rows. The annotation is read off the renderer here rather than reached for
        // inside the controller, because the renderer is what holds it -- so a plate-solve verification or a
        // polar-alignment overlay lands in the saved file too.
        bus.Subscribe<SaveImageSignal>(sig =>
            controller.SaveImage(sig.WithOverlays, sig.PngDepth, appToken, viewer.Annotation));

        // Reset display (#1814): the defaults back, and the file's remembered display forgotten.
        bus.Subscribe<ResetDisplaySignal>(_ => controller.ResetDisplay());
    }

    /// <summary>The router every key and press goes through.</summary>
    public InputRouter Router { get; }

    /// <summary>
    /// Whether the window's loop owes a frame for a cause of its own, beyond this host's redraw answers and pointer moves: an
    /// expose, a restored or resized window, a key, a press. Such a frame is drawn whole (<see cref="WantsFrame"/>), the rule
    /// SdlVulkan.Renderer states for an app that narrows its frames. <c>Program.cs</c> hands in the loop's own answer; null (a test
    /// without a window) is never.
    /// </summary>
    public Func<bool>? LoopOwesAFrameOfItsOwn { get; set; }

    /// <summary>
    /// One pointer event from the platform. A press, a move, a release and the wheel all go through the
    /// router, and whatever it does not claim reaches the viewer's own input path exactly as before.
    /// </summary>
    /// <remarks>
    /// The move and the release have to reach the router because a press ARMS gestures there: a
    /// <c>Layout.Content.Slider</c>'s press returns a capture the router holds, and only the router feeds
    /// it the moves and ends it on the release. This host used to route the press alone, so every popover
    /// dial jumped to where it was pressed and never followed the drag (2026-09-18, the tone popover's
    /// Boost), while the popover tests passed through a copy of the routing that sent every event to a
    /// router. With no capture held the router passes a move or release to <c>Unhandled</c>, which is the
    /// viewer, so the pan, the readout and the file-list gestures see what they always saw.
    /// <para>
    /// The wheel reaches the router for the same kind of reason: since DIR.Lib 10.2 a declared dropdown is a
    /// scroll container, and the router is what hands the wheel to the one under the pointer. This host sent
    /// the wheel straight to the viewer, so over the "?" menu's long keyboard page it zoomed the picture
    /// beneath the menu and the menu never moved (2026-09-19). Where no container claims it, the router's
    /// <c>Unhandled</c> passes it to the viewer, so the zoom and the file list's wheel are unchanged.
    /// </para>
    /// </remarks>
    public bool HandlePointer(InputEvent evt) => evt switch
    {
        InputEvent.MouseDown down => RoutePress(down),
        InputEvent.MouseMove or InputEvent.MouseUp or InputEvent.Scroll => Router.Handle(evt),
        _ => _viewer.HandleInput(evt),
    };

    /// <summary>A key press, through the router.</summary>
    public bool HandleKeyDown(InputEvent.KeyDown keyEvent)
    {
        Router.Handle(keyEvent);
        return true;
    }

    /// <summary>
    /// The release half. Bound because holding Space suspends a blink, which is the one binding here whose
    /// meaning lasts as long as the key is down.
    /// </summary>
    public bool HandleKeyUp(InputEvent.KeyUp keyEvent)
    {
        _viewer.HandleInput(keyEvent);
        return true;
    }

    /// <summary>
    /// A touchscreen pinch is its own input path -- a finger gesture, not a wheel. The viewer decides what
    /// to do with the source; this host only forwards.
    /// </summary>
    public void HandlePinch(float scale, float x, float y, PinchSource source)
        => _viewer.HandleInput(new InputEvent.Pinch(scale, x, y) { Source = source });

    /// <summary>The end of a pinch.</summary>
    public void HandlePinchEnd() => _viewer.HandleInput(new InputEvent.PinchEnd());

    /// <summary>A file dropped on the window: the same entry point a hand-off from a later launch uses.</summary>
    public void HandleDropFile(string path) => ViewerActions.HandleFileDrop(_state, path);

    /// <summary>
    /// The work that must run BETWEEN frames, before this frame's command buffer exists.
    /// </summary>
    /// <remarks>
    /// The document may only change between frames. A swap recreates the channel textures, and the
    /// recreate destroys the previous views; done inside a frame it invalidated whatever this frame's
    /// command buffer had already recorded against them (the cached-layer pre-pass), and the GPU faulted on
    /// submit -- the LiveKernelEvent 141 that took the Store viewer down on 2026-08-27, "VkImageView was
    /// destroyed" under the validation layer. So every step that can replace <c>controller.Source</c> runs
    /// here, a load that has ended included, and the upload itself runs in PrepareFrame.
    /// </remarks>
    public void BeforeFrame()
    {
        // Retire finished background work (the file dialog, a plate solve) and log anything that faulted.
        // Deliberately NOT gated on tracker.HasPending in WantsFrame: that would spin the render loop for
        // the whole of a multi-second solve on a GPU we want quiet. Each guarded operation flags a redraw in
        // its onFinally instead, so the loop wakes exactly once, here.
        _tracker.ProcessCompletions(_logger);

        _controller.HandleFileRequest(_appToken);

        // Apply a finished AI-enhance result (swaps in the enhanced document + flags a texture re-upload).
        // No-op until the background enhance task completes.
        _controller.TryApplyPendingEnhance(_appToken);
        _controller.TryApplyPendingCrop();

        // Look for what the star overlay shows, while it is on.
        _controller.TickStarMarks(_appToken);

        // Start, cancel, report or finish the best stack of the SER on screen; a finished run asks for its sharpened master.
        _controller.TickAutoStack(_appToken);

        // Put the colour look on the planet's master on show, or give the master back as balanced (#1277).
        _controller.TickPlanetaryLook(_appToken);

        if (_state.NeedsReprocess)
        {
            ViewerActions.Reprocess(_state);
        }

        // A frame that swaps its document repaints everything, whatever narrowing a mouse move in the same
        // tick may have declared: stale pixels from the previous document are the one failure the damage
        // tracking must never produce.
        if (_controller.TextureUploadWantsFrame)
        {
            _viewer.RequestFullFrameDamage();
        }

        // A frame asked for only to turn the spinner repaints the spinner's rect, but something else may have changed since the ask
        // (an enhance's progress lands from the pool, or a step above swapped the document): then it repaints everything.
        if (_motionOnlyFrame && (_state.NeedsRedraw || _controller.TextureUploadWantsFrame))
        {
            _viewer.RequestFullFrameDamage();
        }
        _motionOnlyFrame = false;

        // The motion clock, once a frame, off the controller's own clock (a test turns it): the Enhance popover's busy button
        // turns its spinner on it and a switch's knob slides by it. This host paints both, so it sets the clock as tianwen-gui does.
        _viewer.Ui.MotionMilliseconds = BusyOutcome.Now(_controller.TimeProvider);
    }

    /// <summary>The frame about to be drawn was asked for by <see cref="MotionFrameDue"/> alone.</summary>
    private bool _motionOnlyFrame;

    /// <summary>
    /// The least time between two frames drawn only because something moves while an enhance runs, milliseconds: twenty a second. The
    /// enhance is the one thing that spins here, and it runs on the GPU the window draws with, so its spinner is not drawn at the
    /// display's rate. With none running, what moves is a switch's knob, for <see cref="MotionClock.KnobSlideMilliseconds"/> after a
    /// press: four frames at this pace, so it is drawn as often as the loop asks, which is once a refresh.
    /// </summary>
    internal const long MotionFrameMilliseconds = 50;

    private long _lastMotionFrame = long.MinValue / 2;

    /// <summary>
    /// Whether a frame is owed because something painted moves (<see cref="WindowUiSettings.IsMoving"/>) and, while an enhance runs, the
    /// last such frame is <see cref="MotionFrameMilliseconds"/> old; it declares that frame's damage, the moving control's rect alone.
    /// Asked only when nothing else wants the frame, since another reason's change lies outside that rect.
    /// </summary>
    private bool MotionFrameDue()
    {
        if (!_viewer.Ui.IsMoving)
        {
            return false;
        }

        var now = BusyOutcome.Now(_controller.TimeProvider);
        if (_state.IsEnhancing && now - _lastMotionFrame < MotionFrameMilliseconds)
        {
            return false;
        }

        _lastMotionFrame = now;
        _motionOnlyFrame = true;
        _viewer.RequestMotionDamage();
        return true;
    }

    /// <summary>Whether this iteration of the loop should draw a frame.</summary>
    /// <remarks>
    /// Every step with a side effect is EVALUATED before anything is combined, so none may sit on the right
    /// of a ||. TickPlayback paces SER playback (it decodes the next frame ahead off the render thread and
    /// returns true only when a frame should be shown now), TickBlink paces the file-list step, and the sky
    /// request is CONSUMED by reading it -- on the right of a || a frame the star buffer asked for would be
    /// swallowed by an unrelated true and never drawn. A host adding its own step (the instance gate) owes
    /// it the same rule.
    /// </remarks>
    public bool WantsFrame()
    {
        // A frame the loop owes for a cause of its own (an expose, a restored or resized window, a key or a press) is drawn whole:
        // nothing this host declares can say what it needs. Read here, as the loop asks, because the loop disarms its flag before
        // the frame step runs. Without it a spinner's narrowed frame that met an expose painted the button and left the rest stale.
        if (LoopOwesAFrameOfItsOwn?.Invoke() == true)
        {
            _viewer.RequestFullFrameDamage();
        }

        var playback = _controller.TickPlayback();
        var blinked = _controller.TickBlink();
        var skyMoved = _viewer.TakeSkyRedrawRequest();
        // A tooltip's hover delay runs out while the pointer RESTS, which nothing else notices; its frame is
        // whole-surface, like every frame the router asks for, since the box can land anywhere.
        var tooltipDue = Router.TooltipNeedsFrame;
        if (tooltipDue)
        {
            _viewer.RequestFullFrameDamage();
        }
        var wanted = playback || blinked || skyMoved || tooltipDue || _controller.AutoStackWantsFrame || _controller.SelfFitWantsFrame
            || _controller.StarMarksWantFrame || _controller.EnhanceWantsFrame || _viewer.ReadWantsFrame
            || _state.NeedsRedraw || _controller.TextureUploadWantsFrame || _state.RequestedFilePath is not null
            || _controller.IsLoadPending || _state.PendingMark is { Rename.IsCompleted: true };
        // Last and only when nothing else wants the frame: a spinner's frame repaints the spinner's rect alone.
        return wanted || MotionFrameDue();
    }

    /// <summary>
    /// Paints the router's due tooltip over the viewer, through the one painter (#1446). The host calls it
    /// after the viewer's own paint, so it is the last thing drawn.
    /// </summary>
    public void PaintTooltip() => _viewer.RenderTooltip(Router.Tooltip);

    /// <summary>The work after a frame is drawn.</summary>
    public void AfterFrame()
    {
        _bus.ProcessPending();
        _state.NeedsRedraw = false;
        // The router's after-paint step, which this host never ran: a field that left the screen keeps the
        // keyboard without it, a focusOnOpen is never answered and a tooltip never expires. After the flag is
        // cleared, so a frame the step asks for (a tooltip that went with its region) is not lost.
        Router.AfterPaint();
        _controller.ReleaseCompletedTasks();
        if (_state.PlanetaryTelescopeChanged)
        {
            _state.PlanetaryTelescopeChanged = false;
            if (_external is { } external)
            {
                _tracker.Run(() => PlanetaryTelescopePersistence.SaveAsync(_state, external, _appToken), "Save the panel's telescope");
                // Set with a capture on show, the telescope is that capture's camera's, which AUTO takes next time (A4, #1391).
                if (_state.SequenceCamera is { } camera && _state.PlanetaryApertureMm is { } apertureMm)
                {
                    var design = _state.PlanetaryDesign;
                    _tracker.Run(() => TianWen.Lib.Imaging.Planetary.PlanetaryTelescopeMemory.RememberAsync(external, camera, apertureMm, design, _appToken),
                        "Remember the telescope for the capture's camera");
                }
            }
        }
    }

    // The press walk this host used to carry is gone: every region it branched on now acts for itself --
    // a toolbar button through ToolbarPressPolicy, the file-list divider and its rows, the transport scrub,
    // and a Content.Slider through the engine's own drag. What is left is genuinely this host's and reaches
    // the router's Unhandled: the context menu on an unclaimed right press, and the pan.
    //
    // The order that mattered in the walk is the region stack's now -- topmost wins, later registration
    // wins -- and the one thing that is NOT automatic is that a region with a hit and no handler still
    // SWALLOWS the press. That was a live bug on four regions before this, so the rule to keep is:
    // registering a hit without a handler means "nothing happens here", never "someone else will do it".
    private bool RoutePress(InputEvent.MouseDown down)
    {
        _state.MouseScreenPosition = (down.X, down.Y);
        Router.Handle(down);
        return true; // every press consumed, as the old always-true OnMouseDown lambda was
    }

    private bool HandleUnroutedPress(InputEvent.MouseDown down)
    {
        var (px, py) = (down.X, down.Y);

        // An unclaimed right press on the image is the context menu. Only a press that would otherwise start
        // a pan opens one; a right press that already meant something was consumed by its region.
        if (down.Button == MouseButton.Right && _viewer.TryOpenImageContextMenu(_state, px, py))
        {
            return true;
        }

        // Left or middle starts panning (the PanZoomController gesture on the renderer; move and release
        // continue through the viewer's HandleInput).
        if (down.Button is MouseButton.Left or MouseButton.Middle)
        {
            _viewer.BeginViewportPan(px, py);
        }

        return true;
    }
}

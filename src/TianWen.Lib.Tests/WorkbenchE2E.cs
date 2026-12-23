using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TianWen.Lib.Astrometry.PlateSolve;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging.Workbench;
using TianWen.UI.Abstractions;

namespace TianWen.Lib.Tests;

/// <summary>
/// <c>tianwen-edit</c> without its window: the real <see cref="WorkbenchHost{TSurface}"/>, the real
/// <see cref="WorkbenchRunner"/> asked off the render thread, the real <see cref="ViewerController"/> opening the original
/// through the real <see cref="DocumentCache"/>, and the real viewer painting onto a CPU surface. Input goes in the way SDL
/// hands it to <c>Program.cs</c> and a frame runs the loop's own steps in the loop's own order, as <see cref="ViewerE2E"/> does
/// for <c>tianwen-fits</c>.
/// </summary>
/// <remarks>
/// What is not here is what cannot be: SDL's event pump, the Vulkan draw, the window. Positions are read off what the layout
/// painted (the regions and the text leaves it arranged), never summed from constants, and the clipboard is a recorder.
/// </remarks>
internal sealed class WorkbenchE2E : IAsyncDisposable
{
    private readonly RgbaImageRenderer _renderer;
    private readonly CancellationTokenSource _appCts = new();

    private WorkbenchE2E(uint width, uint height, float dpiScale, WorkbenchRunner runner, OperationCatalog catalog, IExternal? external)
    {
        Clock = new FakeTimeProviderWrapper();
        // The recent-projects list is kept in AppData: a test that gives none gets a folder of its own, taken away with the harness.
        External = external ?? new FakeExternal(Substitute.For<Xunit.ITestOutputHelper>(), Clock, _ownFolders.Create("workbench-e2e-"));
        _renderer = new RgbaImageRenderer(width, height);
        Bus = new SignalBus();
        ViewerState = new ViewerState();
        Tracker = new BackgroundTaskTracker();
        FileDialog = Substitute.For<IFileDialogs>();
        Controller = new ViewerController(ViewerState, new DocumentCache(), FileDialog, Substitute.For<IPlateSolverFactory>(),
            Clock, Tracker, NullLogger<ViewerController>.Instance, external: null);
        Viewer = new RetainingSurface(_renderer, Bus) { DpiScale = dpiScale };
        // The app draws with its bundled face, not the machine's: the marks, the widths and the ellipsis points of a capture are
        // then the app's own (the test host bundles it under TestFonts, as the apps do under Fonts).
        var face = AppFace.Text;
        var emoji = Path.Combine(AppContext.BaseDirectory, "TestFonts", "NotoEmoji-Web.ttf");
        Viewer.FontPath = face;
        Viewer.EmojiFontPath = File.Exists(emoji) ? emoji : string.Empty;
        Viewer.FontFallback = FontFallbackResolver.FromRoles(face, emojiFontPath: File.Exists(emoji) ? emoji : null, scriptFontPaths: []);
        State = new WorkbenchState();
        Actions = new WorkbenchActions(State, runner, catalog, Tracker, FileDialog, External, Clock, Clipboard.Add,
            NullLogger.Instance, _appCts.Token);
        Host = new WorkbenchHost<RgbaImage>(_renderer, Viewer, ViewerState, Controller, State, Actions, Tracker, Bus,
            NullLogger.Instance, _appCts.Token);
        Host.Resize(width, height);
    }

    /// <summary>A window the size of an ordinary one at the given DPI scale, with no project open.</summary>
    internal static WorkbenchE2E Start(float dpiScale, WorkbenchRunner runner, OperationCatalog catalog, uint width = 1600, uint height = 1000, IExternal? external = null)
    {
        var e2e = new WorkbenchE2E(width, height, dpiScale, runner, catalog, external);
        e2e.Frame();
        return e2e;
    }

    /// <summary>
    /// <see cref="Start"/>, then the Home screen's first load settled. The first frame starts that load, and it hands its list to the
    /// frame through the tail queue whenever its file read ends, which can be after a test's own next frame (#2619). A test that
    /// reads the queue itself (<see cref="WorkbenchActions.HasTailForFrame"/>, <see cref="WorkbenchState.TailsForFrame"/>) starts
    /// here, so the only tails in it are the ones the test is about.
    /// </summary>
    internal static async Task<WorkbenchE2E> StartSettledAsync(float dpiScale, WorkbenchRunner runner, OperationCatalog catalog, CancellationToken ct)
    {
        var e2e = Start(dpiScale, runner, catalog);
        try
        {
            // Not HomeLoading, which also reads true when no load was started at all: a Home the first frame did not load is settled.
            await e2e.PumpUntilAsync(() => e2e.State.Home is not { Loading: true }, "the Home screen's first load", ct);
            return e2e;
        }
        catch
        {
            await e2e.DisposeAsync();
            throw;
        }
    }

    private readonly TempFolders _ownFolders = new();

    /// <summary>Where the recent-projects list is kept (AppData): the test's own when it gave one, else a folder of the harness's.</summary>
    internal IExternal External { get; }

    internal WorkbenchHost<RgbaImage> Host { get; }

    internal WorkbenchState State { get; }

    internal WorkbenchActions Actions { get; }

    internal ViewerState ViewerState { get; }

    internal ViewerController Controller { get; }

    internal RetainingSurface Viewer { get; }

    internal BackgroundTaskTracker Tracker { get; }

    internal SignalBus Bus { get; }

    internal FakeTimeProviderWrapper Clock { get; }

    internal IFileDialogs FileDialog { get; }

    /// <summary>What the host put on the clipboard, in order.</summary>
    internal List<string> Clipboard { get; } = [];

    /// <summary>The window's pixels as last painted.</summary>
    internal RgbaImageRenderer Renderer => _renderer;

    /// <summary>One iteration of the loop, in <c>Program.cs</c>'s order, drawn whatever the redraw question answers.</summary>
    internal void Frame()
    {
        _ = Host.WantsFrame();
        Host.BeforeFrame();
        _renderer.Surface.Clear(new RGBAColor32(0, 0, 0, 255));
        Host.Paint();
        Host.PaintTooltip();
        Host.AfterFrame();
    }

    /// <summary>
    /// Runs frames until <paramref name="done"/> holds and no background work is left. Work runs on the pool, so this waits
    /// between frames, for as long as the test's own <c>Timeout</c> allows (its token) and no longer; giving up names what it
    /// waited for.
    /// </summary>
    internal async Task PumpUntilAsync(Func<bool> done, string what, CancellationToken ct)
    {
        while (true)
        {
            Frame();
            if (done() && !Host.IsBusy)
            {
                // One more, so the frame a test inspects is the one drawn after the answer was adopted.
                Frame();
                return;
            }

            try
            {
                await Task.Delay(10, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                var stage = State.Stage;
                var import = State.Import;
                var newProjectRefusal = State.NewProjectRefusal;
                var asks = FolderDialogAsks;
                var importWords = import is null
                    ? "none, so detecting: False, refusal ''"
                    : $"folder '{import.Folder}', detecting: {import.Detecting}, reassigning: {import.Reassigning}, applying: {import.Applying}, "
                        + $"refusal '{import.Refusal}', header progress: {import.HeaderProgress.Read} of {import.HeaderProgress.Total}, "
                        + $"capture: {(import.Capture is { } capture ? $"{capture.Groups.Length} groups" : "null")}";
                throw new TimeoutException($"gave up waiting for {what}; New project: stage {stage}, import [{importWords}], "
                    + $"NewProjectRefusal '{newProjectRefusal}', folder dialog asked {asks} times; status: '{ViewerState.StatusMessage}'; the viewer holds "
                    + $"'{Controller.Document?.FilePath}', is asked for '{ViewerState.RequestedFilePath}', loading: {Controller.IsLoadPending}, "
                    + $"texture update pending: {ViewerState.NeedsTextureUpdate}; the screen wants {Actions.Wanted()}; reading: {State.IsReading}, "
                    + $"view shown: {State.View is not null} (refusal '{State.View?.Refusal}'), host busy: {Host.IsBusy}, tail waiting: {Actions.HasTailForFrame}, "
                    + $"pending: [{string.Join("; ", Tracker.PendingDescriptions)}]");
            }
        }
    }

    /// <summary>
    /// Runs frames until <paramref name="done"/> holds and stops on that frame, drawing none after it: for a test about what is
    /// still queued for the next frame. A frame starts by applying the tails the jobs handed over (<see cref="WorkbenchActions.TryAdoptStatus"/>),
    /// so the one more frame <see cref="PumpFramesUntilAsync"/> draws applies a tail of a job that ended quickly enough, which a
    /// fast runner's job does. As <see cref="PumpUntilAsync"/> it waits between frames only as long as the test's token allows.
    /// </summary>
    internal async Task PumpFramesUntilFirstAsync(Func<bool> done, string what, CancellationToken ct)
    {
        while (true)
        {
            Frame();
            if (done())
            {
                return;
            }

            try
            {
                await Task.Delay(10, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw new TimeoutException($"gave up waiting for {what}");
            }
        }
    }

    /// <summary>
    /// Runs frames until <paramref name="done"/> holds, whatever work is still going: for a state that is only there while a run
    /// is, such as a step waiting at its gate. As <see cref="PumpUntilAsync"/> it waits between frames only as long as the test's
    /// token allows.
    /// </summary>
    internal async Task PumpFramesUntilAsync(Func<bool> done, string what, CancellationToken ct)
    {
        while (true)
        {
            Frame();
            if (done())
            {
                Frame();
                return;
            }

            try
            {
                await Task.Delay(10, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw new TimeoutException($"gave up waiting for {what}");
            }
        }
    }

    /// <summary>A viewer that keeps what a before-pixels request asks it to, as the GPU viewer does, and counts the retentions.</summary>
    internal sealed class RetainingSurface(RgbaImageRenderer renderer, SignalBus bus) : ViewerE2E.Surface(renderer, bus)
    {
        private bool _retained;

        /// <summary>How often the viewer was asked to keep the pixels on show as the before half.</summary>
        internal int Retentions { get; private set; }

        public override bool HasBeforeImageTextures => _retained;

        // The default reads the machine-wide GC memory load, so a run of many classes on a loaded machine declines the
        // retention and the comparison never starts; this surface always keeps, as ViewerSplitTests pins it too.
        protected override bool ShouldSkipBeforePixelCache(long bytes) => Declines;

        /// <summary>True to play a machine short of memory: the viewer then declines to keep the before pixels.</summary>
        internal bool Declines { get; set; }

        public override bool TryRetainImageTexturesAsBefore()
        {
            _retained = true;
            Retentions++;
            return true;
        }

        public override void ReleaseBeforeImageTextures() => _retained = false;

        /// <summary>True to paint the picture on the canvas (<see cref="RenderImageQuad"/>), for a capture to be looked at.</summary>
        internal bool PaintsPicture { get; set; }

        /// <summary>
        /// Paints the picture as the shader would show it, so a capture of the canvas has the picture on it: the source's pixels
        /// stretched on the CPU with the rendition's own uniforms (<see cref="TianWen.Lib.Imaging.Image.RenderStretchedRgba"/>,
        /// the shader's CPU twin), each pixel filled as a block over the quad, inside the clip the viewer pushed. The base surface
        /// draws nothing here, which left every workbench capture's canvas empty. A one-channel (CFA) source shows grey, undebayered.
        /// Off unless <see cref="PaintsPicture"/>: a block per pixel on every frame is a capture's cost, not every test's.
        /// </summary>
        protected override void RenderImageQuad(IPreviewSource? source, ViewerState state,
            in DisplayRendition rendition, TianWen.Lib.Astrometry.WCS? wcs,
            float left, float top, float right, float bottom, uint projW, uint projH,
            RenditionSlot slot, bool sampleBeforeChannels)
        {
            if (!PaintsPicture || source is null || source.Width <= 0 || source.Height <= 0 || source.ChannelCount <= 0 || right <= left || bottom <= top)
            {
                return;
            }

            var (width, height) = (source.Width, source.Height);
            var channels = new float[Math.Min(source.ChannelCount, 3)][,];
            for (var c = 0; c < channels.Length; c++)
            {
                var data = source.GetChannelData(c);
                var plane = new float[height, width];
                for (var y = 0; y < height; y++)
                {
                    for (var x = 0; x < width; x++)
                    {
                        plane[y, x] = data[(y * width) + x];
                    }
                }

                channels[c] = plane;
            }

            var image = new TianWen.Lib.Imaging.Image(channels, TianWen.Lib.Imaging.BitDepth.Float32, 1f, 0f, 0f, default);
            var rgba = new byte[width * height * 4];
            image.RenderStretchedRgba(rendition.Stretch, rgba, rendition.CurvesBoost, rendition.CurvesMode, rendition.CurveSpan,
                hdrAmount: rendition.HdrAmount, hdrKnee: rendition.HdrKnee);
            var (cellW, cellH) = ((right - left) / width, (bottom - top) / height);
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var i = ((y * width) + x) * 4;
                    FillRect(left + (x * cellW), top + (y * cellH), MathF.Ceiling(cellW), MathF.Ceiling(cellH), new RGBAColor32(rgba[i], rgba[i + 1], rgba[i + 2], 0xff));
                }
            }
        }
    }

    /// <summary>Opens a project folder and pumps frames until the runner's answer is on screen.</summary>
    internal async Task OpenProjectAsync(string folder, CancellationToken ct, string? image = null)
    {
        Host.OpenProject(folder, image);
        await PumpUntilAsync(() => State.View is not null && !State.IsReading, "the project's status", ct);
    }

    /// <summary>
    /// Selects the image's first step of this operation, then a frame: a project opens on its first step, which a new project's
    /// Grade is (#2649), so a test of the stack's panel selects the stack.
    /// </summary>
    internal void SelectStepOf(string operation)
    {
        var steps = State.View?.Image?.Steps ?? throw new InvalidOperationException("no image on show");
        var index = steps.Select(static step => step.Operation).ToList().IndexOf(operation);
        Actions.SelectStep(index >= 0 ? index : throw new InvalidOperationException($"the image has no {operation} step"));
        Frame();
    }

    /// <summary>A left click: press and release through the host, then a frame.</summary>
    internal void Click(RectF32 rect)
    {
        var (x, y) = (rect.X + (rect.Width / 2f), rect.Y + (rect.Height / 2f));
        Host.HandlePointer(new InputEvent.MouseDown(x, y, MouseButton.Left));
        Host.HandlePointer(new InputEvent.MouseUp(x, y, MouseButton.Left));
        Frame();
    }

    /// <summary>A left click in the middle of a painted region.</summary>
    internal void Click(ClickableRegion region) => Click(new RectF32(region.X, region.Y, region.Width, region.Height));

    /// <summary>Clicks where the last frame painted this text, which a button or a choice declares as its label.</summary>
    /// <summary>Presses the toolbar's Run to the selected step (the topmost painted "▶ Run", the canvas's empty state having another below it).</summary>
    internal void ClickRun() => Click(Texts().Where(static t => t.Text.StartsWith("▶ Run", StringComparison.Ordinal)).OrderBy(static t => t.Bounds.Y).First().Bounds);

    internal void ClickText(string text)
    {
        var found = Texts().Where(t => t.Text == text).ToArray();
        if (found.Length != 1)
        {
            throw new InvalidOperationException($"{found.Length} painted texts are '{text}', not one");
        }

        Click(found[0].Bounds);
    }

    /// <summary>Every clickable region of the last frame.</summary>
    internal IReadOnlyList<ClickableRegion> Regions() => Host.Screen.PaintedRegions();

    /// <summary>The one region the last frame painted for a button of this action, as a click would find it.</summary>
    internal RectF32 Region(string action)
    {
        var found = Regions().Where(r => r.Result is HitResult.ButtonHit hit && hit.Action == action).ToArray();
        if (found.Length != 1)
        {
            throw new InvalidOperationException($"{found.Length} painted regions are '{action}', not one");
        }

        return new RectF32(found[0].X, found[0].Y, found[0].Width, found[0].Height);
    }

    /// <summary>The one button region of the last frame that holds this label, as a click would find it.</summary>
    internal ClickableRegion RegionOfLabel(string label)
    {
        var text = Texts().Single(t => t.Text == label).Bounds;
        var (cx, cy) = (text.X + (text.Width / 2f), text.Y + (text.Height / 2f));
        return Regions().Single(r => r.Result is HitResult.ButtonHit && cx >= r.X && cx <= r.X + r.Width && cy >= r.Y && cy <= r.Y + r.Height);
    }

    private int _folderDialogAsks;

    /// <summary>How many times the folder dialog was asked in all, across every <see cref="FakeFolderPicks"/> call, those past the picks included.</summary>
    internal int FolderDialogAsks => Volatile.Read(ref _folderDialogAsks);

    /// <summary>Answers the next folder dialogs in order: a path is a pick, null is a cancel. Further asks are cancelled.</summary>
    internal void FakeFolderPicks(params string?[] picks)
    {
        var next = 0;
        FileDialog.OpenFolderAsync(default!, default).ReturnsForAnyArgs(_ =>
        {
            Interlocked.Increment(ref _folderDialogAsks);
            var pick = next < picks.Length ? picks[next++] : null;
            return Task.FromResult(pick is null ? new FileDialogResult() : new FileDialogResult { Paths = [pick] });
        });
    }

    /// <summary>The rows of the open dropdown menu, in its order, as painted; empty while no menu is open.</summary>
    internal ImmutableArray<RectF32> MenuRows()
        => [.. Regions().Where(static r => r.Result is HitResult.ListItemHit { ListId: DropdownMenuState<string>.ListId })
            .OrderBy(static r => ((HitResult.ListItemHit)r.Result).Index).Select(static r => new RectF32(r.X, r.Y, r.Width, r.Height))];

    /// <summary>The rows of the current image's steps in the project tree, top to bottom, as painted.</summary>
    internal ImmutableArray<RectF32> StepCells()
        => [.. Regions().Where(r => r.Result is HitResult.ButtonHit hit && hit.Action.StartsWith("Step:", StringComparison.Ordinal))
            .OrderBy(static r => r.Y).Select(static r => new RectF32(r.X, r.Y, r.Width, r.Height))];

    /// <summary>The runner's state words the tree shows for step <paramref name="index"/> of the image on show (the row's hover carries them).</summary>
    internal string StepWords(int index)
        => Actions.Tree().First(row => row.Row.EditIndex == index && row.Row.Image == State.View?.ImageName).Words;

    /// <summary>Every text leaf the last frame painted, with where it was arranged.</summary>
    internal ImmutableArray<(string Text, RectF32 Bounds)> Texts()
    {
        var nodes = new List<Layout.ArrangedNode<float>>();
        Host.Screen.CollectPaintedNodes(nodes);
        return [.. nodes.Where(static n => n.Node is Layout.Node.Leaf { Content: Layout.Content.Text })
            .Select(static n => (((Layout.Content.Text)((Layout.Node.Leaf)n.Node).Content).Value,
                new RectF32(n.Bounds.X, n.Bounds.Y, n.Bounds.Width, n.Bounds.Height)))];
    }

    /// <summary>
    /// Every text the last frame drew past the end of the wrapping flow it stands in, which the panel or the list that holds the flow then
    /// cuts with nothing to say so. A word is broken at the width the engine gave its flow, so there is none, at any scale and any window size.
    /// </summary>
    internal ImmutableArray<string> TextsPastTheirFlow()
    {
        var nodes = new List<Layout.ArrangedNode<float>>();
        Host.Screen.CollectPaintedNodes(nodes);
        var flows = new Stack<(int Depth, float Right)>();
        var past = ImmutableArray.CreateBuilder<string>();
        foreach (var node in nodes)
        {
            while (flows.TryPeek(out var ended) && ended.Depth >= node.Depth)
            {
                flows.Pop();
            }

            if (node.Node is Layout.Node.Wrap { Axis: Layout.Axis.Horizontal })
            {
                flows.Push((node.Depth, node.Bounds.X + node.Bounds.Width));
            }
            else if (node.Node is Layout.Node.Leaf { Content: Layout.Content.Text text } && flows.TryPeek(out var flow)
                && node.Bounds.X + node.Bounds.Width > flow.Right + 0.5f)
            {
                past.Add(text.Value);
            }
        }

        return past.ToImmutable();
    }

    /// <summary>Every text leaf the last frame painted with the colour its author gave the glyphs.</summary>
    internal ImmutableArray<(string Text, RectF32 Bounds, RGBAColor32 Ink)> TextInks()
    {
        var nodes = new List<Layout.ArrangedNode<float>>();
        Host.Screen.CollectPaintedNodes(nodes);
        return [.. nodes.Where(static n => n.Node is Layout.Node.Leaf { Content: Layout.Content.Text })
            .Select(static n =>
            {
                var text = (Layout.Content.Text)((Layout.Node.Leaf)n.Node).Content;
                return (text.Value, new RectF32(n.Bounds.X, n.Bounds.Y, n.Bounds.Width, n.Bounds.Height), text.Color);
            })];
    }

    /// <summary>Every icon leaf the last frame painted, with its kind, where it was arranged and its colour.</summary>
    internal ImmutableArray<(Layout.IconKind Kind, RectF32 Bounds, RGBAColor32 Ink)> Icons()
    {
        var nodes = new List<Layout.ArrangedNode<float>>();
        Host.Screen.CollectPaintedNodes(nodes);
        return [.. nodes.Where(static n => n.Node is Layout.Node.Leaf { Content: Layout.Content.Icon })
            .Select(static n =>
            {
                var icon = (Layout.Content.Icon)((Layout.Node.Leaf)n.Node).Content;
                return (icon.Kind, new RectF32(n.Bounds.X, n.Bounds.Y, n.Bounds.Width, n.Bounds.Height), icon.Color);
            })];
    }

    /// <summary>The painted pixel at (<paramref name="x"/>, <paramref name="y"/>) of the last frame, opaque.</summary>
    internal RGBAColor32 PixelAt(float x, float y)
    {
        var surface = Renderer.Surface;
        var i = (((int)y * (int)surface.Width) + (int)x) * 4;
        return new RGBAColor32(surface.Pixels[i], surface.Pixels[i + 1], surface.Pixels[i + 2], 255);
    }

    /// <summary>The fill just left of a button's label, on the middle line: the button's own fill, never a glyph.</summary>
    internal RGBAColor32 FillBesideLabel(RectF32 label) => PixelAt(label.X - 4f, label.Y + (label.Height / 2f));

    /// <summary>The hover text of the painted region under the middle of <paramref name="rect"/>; null when none carries one.</summary>
    internal string? TooltipAt(RectF32 rect)
    {
        var (cx, cy) = (rect.X + (rect.Width / 2f), rect.Y + (rect.Height / 2f));
        return Regions().Where(r => cx >= r.X && cx <= r.X + r.Width && cy >= r.Y && cy <= r.Y + r.Height && r.Tooltip is not null)
            .Select(static r => r.Tooltip).FirstOrDefault();
    }

    /// <summary>The text leaves whose box lies inside <paramref name="rect"/>, left to right.</summary>
    internal IEnumerable<string> TextsIn(RectF32 rect)
        => Texts().Where(t => Inside(t.Bounds, rect))
            .OrderBy(static t => t.Bounds.Y).ThenBy(static t => t.Bounds.X).Select(static t => t.Text);

    /// <summary>The words painted inside <paramref name="rect"/> with their places and inks: what stands over or under it is another part of the screen.</summary>
    internal IEnumerable<(string Text, RectF32 Bounds, RGBAColor32 Ink)> TextInksIn(RectF32 rect) => TextInks().Where(t => Inside(t.Bounds, rect));

    private static bool Inside(RectF32 bounds, RectF32 rect)
        => bounds.X >= rect.X - 0.5f && bounds.Y >= rect.Y - 0.5f
            && bounds.X + bounds.Width <= rect.X + rect.Width + 0.5f && bounds.Y + bounds.Height <= rect.Y + rect.Height + 0.5f;

    /// <summary>The words painted in the step panel, in reading order, joined by a space.</summary>
    internal string PanelText() => string.Join(' ', TextsIn(Host.Screen.PanelRect));

    /// <summary>Every word the last frame painted, in reading order, joined by a space: the job strip and the log are outside the step panel.</summary>
    internal string ScreenText() => string.Join(' ', Texts().OrderBy(static t => t.Bounds.Y).ThenBy(static t => t.Bounds.X).Select(static t => t.Text));

    /// <summary>Cancels the app's token, as closing the window does, so a job started after it ends at its first await.</summary>
    internal void CancelApp() => _appCts.Cancel();

    public async ValueTask DisposeAsync()
    {
        _appCts.Cancel();
        await Controller.ShutdownAsync();
        _appCts.Dispose();
        _renderer.Dispose();
        _ownFolders.Dispose();
    }
}

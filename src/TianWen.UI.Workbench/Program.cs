using System.CommandLine;
using DIR.Lib;
using SharpAstro.Raster;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SdlVulkan.Renderer;
using SharpAstro.AppShell;
using TianWen.AI.Imaging;
using TianWen.AI.Imaging.RcAstro;
using TianWen.Compute;
using TianWen.Lib;
using TianWen.Lib.Devices;
using TianWen.Lib.Extensions;
using TianWen.Lib.Imaging.Stacking;
using TianWen.Lib.Imaging.Workbench;
using TianWen.Lib.Logging;
using TianWen.UI.Abstractions;
using TianWen.UI.Abstractions.Extensions;
using TianWen.UI.Shared;
using static SDL3.SDL;

// tianwen-edit, the processing application: it opens a `tianwen workbench` project and shows one image's guided screen.
// This file is wiring only. What a test should reach (the input, the between-frames steps, the screen) is WorkbenchHost.

var services = new ServiceCollection();
services
#if DEBUG
    .AddFileLogging("Edit", LogLevel.Debug)
#else
    .AddFileLogging("Edit")
#endif
    .AddFitsViewer()
    .AddExternal()
    .AddAstrometry()
    // What a drizzled stack is added up on where the computer has one.
    .AddGraphicsCards()
    // The enhancers the workbench's enhance steps run on, then the operations (AddWorkbench says why it comes after).
    .AddRcAstroAi()
    .AddWorkbench()
    .AddSingleton<BackgroundTaskTracker>()
    .AddSingleton<ViewerController>();

var sp = services.BuildServiceProvider();
var state = sp.GetRequiredService<ViewerState>();
var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("TianWen.UI.Workbench");
// A windowed app has no console to die on: whatever takes it down, and a task's exception nobody awaited, go to its log (#1811).
UnhandledExceptionLog.HookForTheProcess(logger);
SdlVulkanLog.Logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("SdlVulkan.Renderer");
var controller = sp.GetRequiredService<ViewerController>();
var tracker = sp.GetRequiredService<BackgroundTaskTracker>();

var projectArg = new Argument<string?>("project")
{
    Description = "The workbench project folder (or its project.json) to open",
    Arity = ArgumentArity.ZeroOrOne,
};
var imageOption = new Option<string?>("--image") { Description = "The image of the project to show (default: the first)" };
var rootCommand = new RootCommand($"{DesktopAppIdentity.WorkbenchName}, the processing application {BuildInfo.Describe()} at {BuildInfo.InstallFolder}")
{
    projectArg,
    imageOption,
};

var actionCalled = false;
string? projectPath = null;
string? imageName = null;
rootCommand.SetAction(parseResult =>
{
    actionCalled = true;
    projectPath = parseResult.GetValue(projectArg);
    imageName = parseResult.GetValue(imageOption);
    return Task.CompletedTask;
});

var parsed = rootCommand.Parse(args);
if (parsed.Errors.Count > 0)
{
    foreach (var error in parsed.Errors)
    {
        logger.LogError("{Error}", error.Message);
    }

    return 1;
}

await parsed.InvokeAsync();
if (!actionCalled)
{
    return 0;
}

if (projectPath is not null && !Directory.Exists(projectPath) && !File.Exists(projectPath))
{
    logger.LogError("Project not found: {Path}", projectPath);
    return 1;
}

using var cts = new CancellationTokenSource();
var external = sp.GetRequiredService<IExternal>();
// The log's level is the person's own, kept between starts. It is read BEFORE the window: from here to loop.Run nothing may
// await, because an await that completes on another thread splits the window, the Vulkan context and the event loop across
// threads (the window made on one, the loop run on another), and the first frame dies there in the driver (an access violation in
// vkCmdWriteTimestamp). This await is still before the window, so with a kept setting all three are made and run on the one
// thread the continuation lands on, which may be a pool thread: what is guaranteed is one thread, not the main thread (SDL on
// macOS wants the main thread for the window; tianwen-edit is not shipped there). WorkbenchProjectFolderOfTests.TheWorkbenchAwaitsNothingBetweenItsWindowAndItsEventLoop keeps the order.
var keptLogLevel = await WorkbenchLogLevelSettings.LoadAsync(external, cts.Token, logger);

// Who the app is to the OS, before its first window.
var appIdentity = DesktopAppIdentity.Workbench;
var startMenuShortcut = AppIdentity.Claim(appIdentity.Id, appIdentity.DisplayName);
if (startMenuShortcut is StartMenuShortcut.Foreign or StartMenuShortcut.Failed)
{
    logger.LogWarning("App identity {Id}: Start menu shortcut {Shortcut}; the OS may show this app as an unknown app", appIdentity.Id, startMenuShortcut);
}

NativeLoaderDiagnostics.Install(logger);
using var sdlWindow = NativeLoaderDiagnostics.InitNative(logger, "SDL3 + Vulkan window",
    () => SdlVulkanWindow.Create(DesktopAppIdentity.WorkbenchName, 1536, 1000, appMetadata: appIdentity.SdlMetadataFor(startMenuShortcut == StartMenuShortcut.Packaged)));
sp.GetRequiredService<HostFileDialogs>().Bind(new SdlFileDialogs(sdlWindow));
sdlWindow.GetSizeInPixels(out var pixW, out var pixH);

var bus = new SignalBus();
using var gpu = new GpuStack<VkImageRenderer>(logger, sdlWindow, (uint)pixW, (uint)pixH,
    r => new VkImageRenderer(r, (uint)pixW, (uint)pixH)
    {
        Bus = bus,
        DpiScale = sdlWindow.DisplayScale,
        Tracker = tracker,
        Logger = logger,
        SetClipboardText = text => SetClipboardText(text),
        // The viewer inside the canvas shows one picture and nothing else: the host cuts the toolbar to the display controls.
        Offer = WorkbenchHost<VulkanContext>.ViewerOffer,
        UseCachedImageLayer = !string.Equals(
            Environment.GetEnvironmentVariable("TIANWEN_EDIT_CACHED_LAYER"), "0", StringComparison.Ordinal),
    });
var renderer = gpu.Renderer;
var imageRenderer = gpu.Top;

var workbenchState = new WorkbenchState();
var actions = new WorkbenchActions(workbenchState, sp.GetRequiredService<WorkbenchRunner>(),
    sp.GetRequiredService<OperationCatalog>(), tracker, sp.GetRequiredService<IFileDialogs>(),
    external, sp.GetRequiredService<ITimeProvider>(), text => SetClipboardText(text), logger, cts.Token);
// Where a step runs is decided once, here: in the contained worker (the tianwen CLI beside this program, told a share of the RAM
// measured now) where it is there, else in this process. The choice's note says which and why.
var execution = WorkbenchExecutionChoice.Choose(AppContext.BaseDirectory, MemoryBudget.Unstated.TotalBytes, canStartProcesses: true, File.Exists);
actions.Jobs.Execution = execution.Setting;
logger.LogInformation("{Note}", execution.Note);
// A row of the Files view is shown in the file manager.
actions.RevealFile = path =>
{
    try
    {
        if (OperatingSystem.IsWindows())
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { ArgumentList = { "/select,", path } })?.Dispose();
        }
        else if (OperatingSystem.IsMacOS())
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("open") { ArgumentList = { "-R", path } })?.Dispose();
        }
        else
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("xdg-open") { ArgumentList = { System.IO.Path.GetDirectoryName(path) ?? path } })?.Dispose();
        }
    }
    catch (System.ComponentModel.Win32Exception ex)
    {
        logger.LogWarning(ex, "The file manager could not be started for {Path}", path);
    }
};
workbenchState.LogLevel = keptLogLevel;
actions.LogLevelChosen = level => tracker.RunGuarded(
    async ct => await WorkbenchLogLevelSettings.SaveAsync(external, level, ct),
    cts.Token, logger, "Keep the Workbench log level",
    onError: ex => logger.LogWarning(ex, "The Workbench log level was not kept"));
var host = new WorkbenchHost<VulkanContext>(renderer, imageRenderer, state, controller, workbenchState, actions, tracker, bus,
    logger, cts.Token);
host.Resize((uint)pixW, (uint)pixH);
if (projectPath is not null)
{
    host.OpenProject(projectPath, imageName);
}

renderer.OnPreRenderPass = _ =>
{
    imageRenderer.PrepareFrame(controller.Source, state);
    imageRenderer.PrepareCachedImageLayer();
};

var canvasBackground = new RGBAColor32(0x1a, 0x1a, 0x1a, 0xff);
imageRenderer.CanvasBackground = canvasBackground;

var loop = new SdlEventLoop(sdlWindow, renderer)
{
    BackgroundColor = canvasBackground,
    // The loop blinks the caret of the screen's text fields and lets it rest 5 s after the last input (#2723).
    Ui = host.Screen.Ui,
    OnResize = (rw, rh) =>
    {
        imageRenderer.DpiScale = sdlWindow.DisplayScale;
        host.Resize(rw, rh);
    },
    OnPointerInput = evt =>
    {
        var handled = host.HandlePointer(evt);
        if (evt is InputEvent.MouseMove)
        {
            UpdateCursor();
        }

        return handled;
    },
    OnPinch = host.HandlePinch,
    OnPinchEnd = host.HandlePinchEnd,
    CheckNeedsRedraw = host.WantsFrame,
    OnRender = () =>
    {
        host.Paint();
        host.PaintTooltip();
        UpdateCursor();
    },
    OnPostFrame = host.AfterFrame,
};

bus.Subscribe<RequestExitSignal>(_ => loop.Stop());
bus.Subscribe<ToggleFullscreenSignal>(_ => sdlWindow.ToggleFullscreen());
bus.Subscribe<OpenUrlSignal>(sig =>
{
    try
    {
        using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(sig.Url) { UseShellExecute = true });
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "Failed to open URL {Url}", sig.Url);
    }
});

// The host tells the loop what each frame is for, and a redraw flag raised on another thread wakes the loop (tianwen-fits' Program.cs says more).
host.Loop = new SdlFrameLoop(loop, renderer);
RedrawFlag.WakeHostOnRaise(loop.Wake);

var lastWindowTitle = DesktopAppIdentity.WorkbenchName;
var lastTaskbarProgress = WindowProgress.None;
loop.OnBeforeFrame = () =>
{
    host.BeforeFrame();
    // The window title is the app's name and, once a project is open, its target (else its folder's name).
    var projectName = actions.Target is { Length: > 0 } t ? t
        : workbenchState.View is { } v ? WorkbenchOpening.NameOf(v.Folder) : null;
    var windowTitle = DesktopAppIdentity.WorkbenchWindowTitle(projectName);
    if (windowTitle != lastWindowTitle)
    {
        lastWindowTitle = windowTitle;
        SetWindowTitle(sdlWindow.Handle, windowTitle);
    }

    // The run's progress on the taskbar button (the dock or launcher entry elsewhere), set only when what it shows changes: a run's
    // progress and its end each ask for a frame, so this sees both. The value is held to half a percent, the finest step a button shows.
    var progress = actions.TaskbarProgress();
    var shown = progress with { Value = MathF.Round(progress.Value * 200f) / 200f };
    if (shown != lastTaskbarProgress)
    {
        if (shown.Kind != lastTaskbarProgress.Kind)
        {
            SetWindowProgressState(sdlWindow.Handle, shown.Kind switch
            {
                WindowProgressKind.Normal => ProgressState.Normal,
                WindowProgressKind.Indeterminate => ProgressState.Indeterminate,
                _ => ProgressState.None,
            });
        }

        if (shown.Kind is WindowProgressKind.Normal)
        {
            SetWindowProgressValue(sdlWindow.Handle, shown.Value);
        }

        lastTaskbarProgress = shown;
    }
};
loop.OnKeyDown = host.HandleKeyDown;
loop.OnKeyUp = host.HandleKeyUp;

#if SIBLING_DEBUG_INSPECTORS
// Live UI debug inspector (DEBUG only, compiled out of Release): exposes this process to the SdlVulkan.Renderer.Inspector sidecar.
using var debugInspector = DebugInspector.Attach(loop, new DebugInspectorOptions
{
    AppName = "Edit",
    WindowTitle = () => DesktopAppIdentity.WorkbenchName,
    GetRegions = () => host.Screen.PaintedRegions(),
    GetLayout = () => host.Screen.GetCapturedLayout(),
    AppState = w =>
    {
        var view = workbenchState.View;
        w.Set("project", view?.Folder ?? "");
        w.Set("image", view?.ImageName ?? "");
        w.Set("selectedStep", workbenchState.SelectedStep);
        w.Set("reading", workbenchState.IsReading);
        w.Set("file", controller.Source is AstroImageDocument d ? System.IO.Path.GetFileName(d.FilePath) : "");
    },
});
#endif

loop.Run(cts.Token);

// The window and the Vulkan context can only be destroyed on THIS thread, so the drain neither awaits nor blocks (ShutdownDrain says why).
cts.Cancel();
// The drain looks for the end of the work in the redraw question, which an idle window is hardly asked.
loop.IdleCheckInterval = TimeSpan.Zero;
ShutdownDrain.PumpUntilComplete(loop, controller.ShutdownAsync(), sp.GetRequiredService<TianWen.Lib.Devices.ITimeProvider>().System, logger);
return 0;

void UpdateCursor()
{
    var (mx, my) = state.MouseScreenPosition;
    var cursor = host.Router.CursorAt(mx, my) ?? CursorKind.Default;
    sdlWindow.SetSystemCursor(cursor.ToSystemCursor);
}

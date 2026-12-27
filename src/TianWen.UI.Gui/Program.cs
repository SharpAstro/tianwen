using SharpAstro.Raster;
﻿using DIR.Lib;
using LAN.Lib;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Node.Lib;
using SdlVulkan.Renderer;
using TianWen.Lib;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Imaging.Planetary;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Discovery;
using TianWen.Lib.Extensions;
using TianWen.Lib.Logging;
using TianWen.Lib.Sequencing;
using TianWen.Lib.Sequencing.PolarAlignment;
using TianWen.RemoteClient;
using TianWen.UI.Abstractions;
using TianWen.UI.Abstractions.Extensions;
using TianWen.UI.Gui;
using TianWen.UI.Shared;
using static SDL3.SDL;
using SharpAstro.AppShell;

// Whether this process binds nothing but loopback (TIANWEN_LOCAL_ONLY, which an agent's launcher sets so a build in a
// fresh folder raises no firewall prompt): no LAN discovery, and a node started local-only. Decided once, here. The DEBUG
// inspector keeps its own default discovery (docs/architecture/hosting-api.md, "Local-only").
var localOnly = LocalOnlyMode.OfThisProcess();

// DI setup
var services = new ServiceCollection();
services
    .AddLogging(static builder =>
    {
        builder.AddProvider(new FileLoggerProvider("GUI"));
#if SIBLING_DEBUG_INSPECTORS
        builder.SetMinimumLevel(LogLevel.Debug);
#endif
    })
    .AddExternal()
    .AddAstrometry()
    // The rig is this computer's node's (P6 of docs/plans/hardware-in-the-server.md, #936): no device source, no hub
    // and no session factory here. The weather is the one device kind a client reads for itself, over HTTP.
    .AddOpenMeteo()
    .AddOpenWeatherMap()
    .AddFitsViewer()
    // Live planetary capture controller (drives the 🪐 tab's video capture + rolling-window stack).
    .AddSingleton<PlanetaryCaptureController>()
    // The Preview mode's live view (#1111): the node streams the camera, the preview pane shows it.
    .AddSingleton<LiveViewController>()
    .AddSingleton<GuideLoopController>()
    .AddSingleton(sp => new GuiAppState { PeerTable = sp.GetService<IPeerTable>() });

// LAN peer discovery (docs/plans/remote-profile.md): what the Equipment tab's no-profile screen
// lists the tianwen-server rigs on the LAN from. The GUI listens and announces nothing, as it
// serves nothing that anybody could connect to. Not in a local-only process: the transport binds
// the discovery port on every interface whatever it is told to do, so there is no transport at all,
// the peer table is null, and a rig bound by address is still reached by its last address.
if (localOnly.MayBindTheNetwork)
{
    services.AddLanDiscovery(o =>
    {
        o.ServiceName = "tianwen-gui";
        o.Announce = false;
    });
}

var sp = services.BuildServiceProvider();
var appState = sp.GetRequiredService<GuiAppState>();

// Begin peer tracking now. AddLanDiscovery only registers the DI graph -- the GUI runs
// a bare ServiceCollection, not a generic Host, so nothing calls LanDiscoveryHostedService for us;
// resolve the concrete LanDiscovery and drive its lifecycle directly (mirrors what the hosted
// service would do). Changed hints a redraw so a rig that appears/disappears while the no-profile
// screen is showing doesn't wait for the 1Hz clock-tick fallback redraw.
var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("TianWen.UI.Gui");
// A windowed app has no console to die on: whatever takes it down, and a task's exception nobody awaited, go to
// its log first, with the stack (#1811).
UnhandledExceptionLog.HookForTheProcess(logger);
// The renderer's GPU forensics (rejected submits, device loss, recovery, slow GPU frames) default to
// stderr, which only a launcher that redirects it ever keeps: point them at this app's log file,
// before anything touches Vulkan.
SdlVulkanLog.Logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("SdlVulkan.Renderer");

// Null in a local-only process, which registered none.
var lanDiscovery = sp.GetService<LanDiscovery>();
if (lanDiscovery is not null)
{
    // The window only listens, as it serves nothing to connect to. A transport that could not bind the
    // discovery port hears nobody, so the Equipment tab finds no rig, which looks like a network with nothing
    // on it (a rig bound earlier is still listed, as offline). Exactly one warning, which is what
    // LanDiscoveryHostedService does for the server -- the GUI drives the lifecycle by hand, so it owes the
    // same line. Known at construction (the bind is in UdpLanTransport's ctor), so reading it before
    // StartAsync is deliberate rather than early.
    if (lanDiscovery.Degradation is { } lanDegradation)
    {
        logger.LogWarning("No rig on the LAN will be discovered. This window only listens, and could not: {Degradation}", lanDegradation);
    }

    lanDiscovery.Changed += () => appState.NeedsRedraw = true;
    await lanDiscovery.StartAsync();
}
else
{
    logger.LogInformation("Local-only ({EnvVar}): no LAN discovery, so no LAN rig is discovered; this window and its node bind nothing but loopback",
        LocalOnlyMode.EnvironmentVariable);
}

var plannerState = sp.GetRequiredService<PlannerState>();
var viewerState = sp.GetRequiredService<ViewerState>();
var external = sp.GetRequiredService<IExternal>();
var timeProvider = sp.GetRequiredService<ITimeProvider>();

// Dev/test: TIANWEN_NOW anchors the whole system clock to a simulated instant (see StartupTimeOverride).
// Surface it loudly so a shifted "now" is never mistaken for a bug.
if (StartupTimeOverride.TryGet(out var simulatedNow, out var clockOffset))
{
    logger.LogWarning(
        "SIMULATED CLOCK ACTIVE ({EnvVar}={Raw}): now anchored to {SimulatedNow:o} (offset {Offset} from the real clock), advancing at real-time rate. Planner, session and fake devices all use this clock. Dev/test only.",
        StartupTimeOverride.EnvVarName, StartupTimeOverride.RawValue, simulatedNow, clockOffset);
}

// The profile is the node's (P6 of docs/plans/hardware-in-the-server.md, #936): --active asks the node to run it, and with
// none asked for, the node's own active profile, else the only one there is (AppSignalHandler.ConnectLocalNodeAsync).
var requestedProfile = args.Length >= 2 && args[0] is "--active" or "-a" ? args[1] : null;

// --- One instance for the whole application ---
// Unlike the viewer, this is NOT keyed on anything: a second GUI would only be a second client of this
// computer's node (which the design allows), and the multi-rig Home tab already exists so one GUI can
// watch several rigs.
// So a second launch activates the running window and exits.
//
// The payload is empty because there is no document to hand over, and an empty payload is a
// request to activate. A second launch passing --active does NOT switch the running profile:
// that is gated (ProfileSwitchGate refuses while connected or running), so it is logged as
// ignored rather than silently dropped. Acting on it is deferred.
const string GuiGateScope = "tianwen-gui";
const string GuiSingleInstanceEnvVar = "TIANWEN_GUI_SINGLE_INSTANCE";
// A click on a desktop alert starts this executable with a launch link as its one argument (LaunchScheme). Only a link of
// the GUI's own scheme is one; the payload inside is untrusted and is only ever looked up (DesktopAlertLink.Resolve).
string? startupLaunchLink = args.Length > 0 && LaunchScheme.TryRead(args[0], DesktopAppIdentity.GuiLaunchScheme, out _) ? args[0] : null;

// A window that replaces one whose GPU could not draw again (P7, #937) waits for that one to go first: the gate would
// otherwise hand this start to the process that is dying. The night is the node's, so the wait costs it nothing.
var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
var generation = GuiSuccession.GenerationOf(Environment.GetEnvironmentVariable);
var predecessorId = GuiSuccession.PredecessorOf(Environment.GetEnvironmentVariable);
var predecessorStarted = GuiSuccession.PredecessorStartedOf(Environment.GetEnvironmentVariable);
// Read, so taken out: what this window starts (its node, a solver) must not inherit them and read as a successor (#1414).
GuiSuccession.ClearFrom(Environment.SetEnvironmentVariable);
if (predecessorId is { } predecessor)
{
    var waited = await GuiSuccession.WaitForPredecessorAsync(predecessor, predecessorStarted, GuiSuccession.PredecessorExitBudget, timeProvider,
        CancellationToken.None);
    logger.LogWarning("This window replaces {Predecessor}, whose display was lost (window {Generation} in a row){Waited}",
        predecessor, generation, GuiSuccession.Says(waited, GuiSuccession.PredecessorExitBudget));
    appState.RecordNotification(timeProvider.GetUtcNow(), NotificationSeverity.Warning,
        "The last window lost its display, so this one replaced it. The rig went on on this computer's node.");
}

InstanceGate? instanceGate = null;
if (!string.Equals(Environment.GetEnvironmentVariable(GuiSingleInstanceEnvVar), "0", StringComparison.Ordinal))
{
    var gateChannel = InstanceGate.ChannelFor(GuiGateScope);
    instanceGate = InstanceGate.TryClaim(gateChannel, logger);
    if (instanceGate is null)
    {
        if (args.Length >= 2 && args[0] is "--active" or "-a")
        {
            logger.LogWarning(
                "A TianWen GUI is already running; activating it. The requested profile {Profile} is ignored, "
                + "because switching profiles is refused while a session is connected or running.", args[1]);
        }

        if (InstanceGate.TryHandOff(gateChannel, startupLaunchLink ?? string.Empty, TimeSpan.FromSeconds(5), logger))
        {
            logger.LogInformation("Activated the running TianWen GUI instead of starting a second one");
            return 0;
        }

        // Nobody answered in time. A second GUI is a poor outcome, but a launch that does nothing
        // at all is worse, so fall through and start.
        logger.LogWarning("An instance holds the GUI channel but did not answer; starting anyway");
    }
}

// Who the app is to the OS, before its first window: Windows gives a window its process's app id when the window is
// created. In an app package the manifest names the app and Claim leaves it alone.
var appIdentity = DesktopAppIdentity.Gui;
var startMenuShortcut = AppIdentity.Claim(appIdentity.Id, appIdentity.DisplayName);
if (startMenuShortcut is StartMenuShortcut.Foreign or StartMenuShortcut.Failed)
{
    logger.LogWarning("App identity {Id}: Start menu shortcut {Shortcut}; the OS may show this app as an unknown app", appIdentity.Id, startMenuShortcut);
}
else
{
    logger.LogDebug("App identity {Id}: Start menu shortcut {Shortcut}", appIdentity.Id, startMenuShortcut);
}

// The click on a desktop alert: the shell starts this executable with the scheme's link (a running window gets it through
// the gate above). Registered after the identity, whose id marks the scheme as ours.
var launchScheme = LaunchScheme.Register(DesktopAppIdentity.GuiLaunchScheme, appIdentity.Id, appIdentity.DisplayName);
if (launchScheme is LaunchSchemeRegistration.Foreign or LaunchSchemeRegistration.Failed)
{
    logger.LogWarning("Launch scheme {Scheme}: {Registration}; a click on a desktop alert will not reach this app", DesktopAppIdentity.GuiLaunchScheme, launchScheme);
}
else
{
    logger.LogDebug("Launch scheme {Scheme}: {Registration}", DesktopAppIdentity.GuiLaunchScheme, launchScheme);
}
DesktopNotification.LogOnce(logger);

// SDL3 + Vulkan init. Install the native-library resolver before the first
// P/Invoke into SDL3 so a failed DLL load lands in the file logger instead of
// crashing silently behind a WinExe (no stderr visible to the user).
NativeLoaderDiagnostics.Install(logger);

using var sdlWindow = NativeLoaderDiagnostics.InitNative(logger, "SDL3 + Vulkan window",
    () => SdlVulkanWindow.Create("TianWen", 1280, 900, appMetadata: appIdentity.SdlMetadataFor(startMenuShortcut == StartMenuShortcut.Packaged)));
// The viewer's Open and Save dialogs are this window's (SdlVulkan.Renderer, over SDL's platform dialogs), bound now that
// it exists; the services were built before it (HostFileDialogs).
sp.GetRequiredService<HostFileDialogs>().Bind(new SdlFileDialogs(sdlWindow));

sdlWindow.GetSizeInPixels(out var pixW, out var pixH);

var bus = new SignalBus();
// One owner for the GPU trio: created here, disposed at scope end in top-down order (gui, renderer,
// context) by its own Dispose -- and before sdlWindow, whose using is declared above this line.
using var gpu = new GpuStack<VkGuiRenderer>(logger, sdlWindow, (uint)pixW, (uint)pixH,
    r => new VkGuiRenderer(r, (uint)pixW, (uint)pixH, bus, logger) { DpiScale = sdlWindow.DisplayScale });
var renderer = gpu.Renderer;
var guiRenderer = gpu.Top;
// The atlas info panel's picture of the object, fetched on selection and cached on disk.
guiRenderer.ObjectPictureStore = sp.GetRequiredService<IObjectPictureStore>();
guiRenderer.PlanetMapStore = sp.GetRequiredService<IPlanetMapStore>();
// The Live Session preview's object overlay reads the catalogue the planner loads: the same singleton, whose
// InitDBAsync is idempotent and serialised, behind a lazy, so this starts nothing until the overlay asks.
guiRenderer.CelestialObjectDB = new DotNext.Threading.AsyncLazy<TianWen.Lib.Astrometry.Catalogs.ICelestialObjectDB>(async ct =>
{
    var db = sp.GetRequiredService<TianWen.Lib.Astrometry.Catalogs.ICelestialObjectDB>();
    await db.InitDBAsync(cancellationToken: ct);
    return db;
});
// The 🪐 planetary tab renders the live capture/stack via this shared controller (also driven by
// StartVideoCaptureSignal/StopVideoCaptureSignal in AppSignalHandler).
var planetaryCapture = sp.GetRequiredService<PlanetaryCaptureController>();
guiRenderer.PlanetaryCapture = planetaryCapture;
// The Preview mode's live view (#1111), driven by StartLiveViewSignal/StopLiveViewSignal in AppSignalHandler.
var liveView = sp.GetRequiredService<LiveViewController>();
guiRenderer.LiveView = liveView;
guiRenderer.GuideLoop = sp.GetRequiredService<GuideLoopController>();

// Event handler setup
using var cts = new CancellationTokenSource();
// Separate CTS for non-session background work (planner init, weather, live planetary capture) -- cancelled
// on quit (RequestQuit) without tearing down the SDL loop early or affecting running sessions. Its token is
// handed to the planetary capture's Start, so quitting cancels the capture (and its token-polling loops).
using var backgroundCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
var tracker = new BackgroundTaskTracker();
var lastWindowTitle = "TianWen";

// Stopping the rig when the user asks for it at a quit: the node's run through its own ending, then its devices
// (RigShutdown says why the order matters). The node does it; this follows it.
var rigShutdown = new RigShutdown(timeProvider, logger);
var displayLost = false;
var handlers = new GuiEventHandlers(sp, appState, plannerState, guiRenderer, cts, backgroundCts.Token, external, tracker)
{
    GetClipboardText = GetClipboardText,
    SetClipboardText = text => SetClipboardText(text)
};

// The platform's text-input lifecycle, bound ONCE to the focus owner's transition event. This is the only
// place in the app that knows SDL text input exists: every other path moves focus through TextInputFocus and
// gets the Start/Stop for free, so a field can no longer stop taking input while the IME stays up (which is
// what a hand-assigned focus pointer used to produce).
appState.TextInputFocus.FocusChanged += (_, next) =>
{
    if (next is null)
    {
        StopTextInput(sdlWindow.Handle);
    }
    else
    {
        StartTextInput(sdlWindow.Handle);
    }

    appState.NeedsRedraw = true;
};

// A release stays a signal, so it keeps its place in the deferred bus ordering alongside everything else a
// frame does. Taking the keyboard is not one any more: a field declares focusOnOpen, and the router applies it
// after the paint (#1491).
bus.Subscribe<DeactivateTextInputSignal>(_ => appState.TextInputFocus.Blur());
// Open an external URL in the OS default browser (planner details -> Wikipedia link). Host-level +
// desktop-only on purpose: UseShellExecute routes a URL through the shell (ShellExecute on Windows,
// xdg-open/open on Linux/macOS), which the WASM-shared abstraction layer cannot do. Best-effort.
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

// BuildScheduleSignal is now handled inside AppSignalHandler; no host-level subscription needed

// Load saved session configuration + initialize planner (shared logic in AppSignalHandler)
// ESC quit confirmation: first ESC shows message, second ESC within 3s actually quits
long escConfirmTimestamp = 0;
int _lastShutdownPendingCount = -1;
string? _lastShutdownProgress = null;
var signalHandler = handlers.SignalHandler;

// Quitting, the one rule the TUI shares (AppQuit, decision 1): the rig is this computer's node's, so only the last
// client asks, whether to leave a run going or stop the rig, or whether to warm up and disconnect what is connected; the
// background work is cancelled either way, and the loop shows a stop's progress. Recording how recently each watched rig
// answered goes first, before its mirror goes away.
var appQuit = new AppQuit(appState, guiRenderer.ViewContexts, rigShutdown, tracker, backgroundCts, timeProvider, logger,
    () => signalHandler.FlushRigLastSeenAsync(System.Threading.CancellationToken.None));
bus.Subscribe<AnswerQuitSignal>(sig => appQuit.Answer(sig.Action));

// Desktop alerts (#2507): DesktopAlerts is the one place an alert is decided; the sink is AppShell's toast. Whether the
// window is in front is written on the main thread by the loop (below) and only read here, never asked of SDL from another
// thread. Its consumer runs on the background token, so quit ends it.
var windowInFront = 0;
var desktopAlerts = new DesktopAlerts(new AppShellDesktopAlert(DesktopAppIdentity.GuiLaunchScheme), timeProvider,
    () => Volatile.Read(ref windowInFront) != 0, logger);
appState.DesktopAlerts = desktopAlerts;
tracker.Run(async () => desktopAlerts.Level = await DesktopAlertSettings.LoadAsync(external, backgroundCts.Token, logger), "Load the desktop alert level");
tracker.Run(() => desktopAlerts.RunAsync(backgroundCts.Token), "Desktop alerts");
// This computer's node, found or started (P6): it holds the rig, and the local view reads it as it reads a rig. In the
// background, since a node can take seconds to come up and the window says so meanwhile; the profile, the planner's start
// and the session setup follow once it answers. A node it starts is in this window's mode (local-only or not).
tracker.Run(() => signalHandler.ConnectLocalNodeAsync(new LocalNodeOptions { LocalOnly = localOnly }, requestedProfile, includeFake: false, backgroundCts.Token),
    "Connect to this computer's node");


// --- Main event loop via SdlEventLoop ---
// WHETHER a frame is owed and WHAT it repaints is the loop's frame schedule (SdlVulkan.Renderer 9.2, #2838): the clock's tick,
// the tab's time-driven content, a change and a pointer move are causes this host TELLS the loop as they happen, and the
// loop narrows a frame only when every one of them stated a rectangle. What is tianwen's own (which tabs may be narrowed,
// the clock's rectangle, the settling frame) is GuiFrameScheduler's.
var frames = new GuiFrameScheduler(timeProvider.TimestampFrequency);
// Which repaint path each frame took. Counted because a partial frame is identical on screen to a full one, so no
// capture can tell them apart: the DEBUG inspector's state reports both.
long fullFrames = 0;
long partialFrames = 0;
// Of the partial frames, those that painted the clock alone (GuiWindowChrome.TryRepaintClockAlone).
long clockAloneFrames = 0;
long _lastLoggedClockAlone = 0;
// TIANWEN_FRAME_LOG=1 writes those counts, the tab on show and each cause's count to the log every five seconds: the
// evidence for a measurement on a machine no inspector reaches (a software renderer in WSL, a Raspberry Pi).
// TIANWEN_FRAME_LOG=2 adds a line for EVERY frame: when it began, how long the paint took and how long the whole frame
// did, to the hand-back after present. A stall or a stutter is a gap or a long frame in that list, which no count per
// five seconds can show; a gesture's upper limit is the frames per second it reads.
var frameLogLevel = Environment.GetEnvironmentVariable("TIANWEN_FRAME_LOG");
var frameLog = frameLogLevel is "1" or "2";
var frameTrace = frameLogLevel == "2";
long _frameTraceOrigin = System.Diagnostics.Stopwatch.GetTimestamp();
long _frameBegan = 0;
double _frameRenderMs = 0;
double _frameBeginMs = 0;
double _frameAfterPaintMs = 0;
var _lastFrameLogTimestamp = timeProvider.GetTimestamp();
long _lastLoggedFull = 0;
long _lastLoggedPartial = 0;
// For the same log line: the frames that found each redraw flag set as they began. A frame can count under several.
int _lastHoverResolves = 0, _lastHoverRequests = 0;
int flagApp = 0, flagPlanner = 0, flagSky = 0, flagContexts = 0;
// How often the loop asked the redraw check (counted for the frame log only).
int redrawChecks = 0;
// The account of a traced run (TIANWEN_FRAME_LOG): what the redraw checks and the frames' own callbacks took of the
// render thread, and what the whole process took of the processor, since the last line. Measured, never sampled: a
// sampling profiler parks a thread at its native calls and so bills the clock reads for time nothing spent there.
long redrawCheckTicks = 0;
double frameCallbackMs = 0;
// The three figures a paint is held to, since the last line: the longest paint and how many took over 8 ms (half a
// refresh), and what the render thread allocated, in its largest paint and in all (frames, checks and signals together,
// which over the frames drawn is its allocation a frame).
double paintMostMs = 0, paintAllocatedMostKb = 0;
int paintsOverHalfARefresh = 0;
// Every paint's time since the last line, for its median and 90th percentile: the slow ones are logged one by one, and
// these say where the rest of them are.
var paintTimes = new List<double>(1024);
long _lastLoggedRenderThreadAllocated = GC.GetAllocatedBytesForCurrentThread();
// The collector's pause is taken after a frame, where the frame has its interval to spare, and not inside a paint.
var betweenFrames = new BetweenFramesCollector();
// When the window began, for the glyph warm-up a few seconds in (GlyphWarmUp).
var glyphWarmUpFrom = System.Diagnostics.Stopwatch.GetTimestamp();
var glyphsWarmed = false;
int _lastLoggedBetweenFrames = 0;
// The longest the redraw check goes unasked while nothing is owed and nothing wakes the loop. The polls the check runs
// (camera and preview telemetry, the node's profile and devices, a later launch's hand-off) are each limited to seconds
// by themselves and take their turn at this pace; each rig's presence beat, which the loop's pass sends, is owed once a
// second (NodeWire.PresenceBeatInterval). And it bounds what a change that failed to wake the loop could cost.
var idlePollInterval = TimeSpan.FromMilliseconds(250);
var _lastLoggedProcessCpu = Environment.CpuUsage.TotalTime;
// And the collector's share of it: collections, what they paused, and what was allocated to make them happen.
var _lastLoggedGen0 = GC.CollectionCount(0);
var _lastLoggedGen2 = GC.CollectionCount(2);
var _lastLoggedPause = GC.GetTotalPauseDuration();
var _lastLoggedAllocated = GC.GetTotalAllocatedBytes();
// The shutdown drain's redraw tick (see CheckNeedsRedraw): 0 so its first check draws at once.
long _lastShutdownRedrawTimestamp = 0;
long _lastSlowFrameLogTimestamp = 0;

// One literal for the window's clear and for the image pane the viewer tab hosts, for the reason stated
// on ImageRendererBase.CanvasBackground: SdlVulkan 9.2 clears a narrowed frame's region to the frame's clear
// colour, but the pane still paints its own ground so the letterbox is a stated colour, and the two colours
// have to be the same one.
var canvasBackground = new RGBAColor32(0x12, 0x12, 0x18, 0xff);
guiRenderer.CanvasBackground = canvasBackground;

// The loop, for the hooks in its own initialiser, which cannot name it; null only until the line after it is built.
SdlEventLoop? eventLoop = null;
var loop = new SdlEventLoop(sdlWindow, renderer)
{
    BackgroundColor = canvasBackground,
    // The loop blinks the caret for this window and lets it rest 5 s after the last input.
    Ui = guiRenderer.Ui,
    // The loop asks it after every presented frame, right after OnPostFrame: where a collection that is nearly due
    // costs no frame anything (BetweenFramesCollector, the renderer's since 7.115, its threshold learned since 7.116).
    BetweenFrames = betweenFrames,

    OnResize = (rw, rh) =>
    {
        guiRenderer.DpiScale = sdlWindow.DisplayScale;
        guiRenderer.Resize(rw, rh);
    },

    // The renderer's swapchain recovery isn't sticking; it kept wedging + recovering, meaning the
    // current workload keeps re-saturating the GPU (the classic case: a runaway sky-map zoom producing
    // a multi-second frame). Shed load so the GPU can drain: leave the heavy view for the cheap
    // Notifications tab and reset the sky-map zoom so the runaway frame stops being submitted. Runs on
    // the render thread; hardware + session control run on a background task and are unaffected by a
    // render stall, so this only changes what's on screen, never what the mount/camera are doing.
    OnRenderDegraded = () =>
    {
        var wasTab = appState.ActiveTab;
        var fovAtStall = guiRenderer.SkyMapState.FieldOfViewDeg; // capture for the trace before resetting
        appState.SetActiveTabWithoutHistory(GuiTab.Notifications); // shedding load is no move the person made
        guiRenderer.SkyMapState.FieldOfViewDeg = 60.0; // reset a runaway zoom to a sane default
        guiRenderer.SkyMapState.NeedsRedraw = true;
        appState.NeedsRedraw = true;
        appState.RecordNotification(timeProvider.GetUtcNow(), NotificationSeverity.Warning,
            $"Display recovered from a GPU stall on the {wasTab} view (sky-map FOV was {fovAtStall:F0} deg) - switched to a safe view and reset the zoom. Hardware and session control were unaffected.");
    },

    // The renderer gave the device up (SdlVulkan.Renderer 7.48 declares a device that keeps refusing work
    // dead, which is the Adreno's actual failure). The loop stops after this, and the window's process leaves:
    // the night is the node's, and goes on without it (P0a, #743; P6, #936).
    OnGpuWedged = () =>
    {
        displayLost = true;
        logger.LogCritical("The GPU was declared wedged: this window cannot draw again. It leaves, and the rig goes on on this computer's node.");
    },

    // One pointer callback: the loop synthesizes the InputEvents with the real release coordinates
    // on MouseUp (the previous hand-wired OnMouseUp reconstructed them from a cached position, 
    // without them the click-vs-drag detection in SkyMapTab compared (0, 0) to the real mouse-down
    // position). Presses route left-button only, as before, but for Back and Forward; everything else flows through.
    OnPointerInput = evt =>
    {
        // The pointer's appearance comes from the regions painted last frame (active tab first, then the
        // chrome), never from a predicate here: each region states its own kind, so a hyperlink asks for
        // the hand and a text field for the I-beam without this host knowing either exists. The previous
        // form could only ever answer "link?", which is why every text field in the GUI showed an arrow.
        // Non-dispatching, so hover never fires a click handler; cheap and idempotent, since
        // SetSystemCursor no-ops when the cursor is already active.
        if (evt is InputEvent.MouseMove(var mx, var my))
        {
            sdlWindow.SetSystemCursor((guiRenderer.CursorAt(mx, my) ?? CursorKind.Default).ToSystemCursor);
        }

        var taken = evt switch
        {
            // The mouse's back and forward buttons are Back and Forward (and their release is swallowed),
            // decided by the handler ahead of whatever is under the pointer; any other non-left press stays off.
            InputEvent.MouseDown { Button: not (MouseButton.Left or MouseButton.Back or MouseButton.Forward) } => true,
            _ => handlers.HandleInput(evt),
        };
        // What a taken move changed, when the tab that took it said: stated to the loop inside this dispatch, which is the
        // only place it narrows a move's frame to a rectangle. A taken move that states none is a full frame, as it always
        // was for a tab that only answers "handled".
        if (evt is InputEvent.MouseMove && handlers.TakeMoveStated() is { } moved && eventLoop is { } stating)
        {
            stating.RequestRedraw(moved);
        }

        return taken;
    },

    OnPinch = (scale, mx, my, source) =>
    {
        handlers.HandleInput(new InputEvent.Pinch(scale, mx, my) { Source = source });
    },

    OnPinchEnd = () =>
    {
        handlers.HandleInput(new InputEvent.PinchEnd());
    },

    OnTextInput = text => handlers.HandleInput(new InputEvent.TextInput(text)),

    // The IME's in-progress composition. This goes STRAIGHT to the focused field rather than through
    // handlers.HandleInput, because it is not input to be interpreted: nothing may bind it, consume it, or
    // treat it as a shortcut. It is the input method telling us what to draw until it commits, and the
    // committed characters then arrive through OnTextInput above like any other text.
    OnTextEditing = (text, cursor, length) =>
    {
        if (appState.TextInputFocus.Current is { } field)
        {
            field.SetComposition(text, cursor, length);
            appState.NeedsRedraw = true;
        }
    },

    CheckNeedsRedraw = () =>
    {
        // First, and above the early returns below: this is the only place a hand-off from a
        // later launch is noticed, and CheckNeedsRedraw is the callback the loop asks while idle
        // too (about once a refresh, SdlVulkan.Renderer's RedrawCheckPacing, and right before every frame).
        PumpInstanceGate();

        if (frameLog)
        {
            redrawChecks++;
        }

        // The window is cleared to what the viewers paint round a picture, which the theme can have changed since the last frame (F12).
        if (eventLoop is { } clearing)
        {
            clearing.BackgroundColor = guiRenderer.CanvasGround;
        }

        // Recompute targets when site/date changes (shared logic in AppSignalHandler)
        signalHandler.CheckRecompute();
        // Skip telemetry / preview polls during shutdown: they're pointless while we're
        // disconnecting, and they spawn short-lived tracker tasks that race with the
        // long-running warm/disconnect task. The shutdown banner shows the first pending
        // task when only one is active, falling back to "(N tasks)" otherwise, without
        // this gate the count flips 1 <-> 2 every 2s and the banner flickers between
        // "Shutting down... Disconnecting <camera>" and "Shutting down... (2 tasks)".
        //
        // They run on every ask, and the loop asks right before every frame, so what they publish for the tab on show
        // (the Home board) is fresh in the frame that draws it; between frames the loop asks about once a refresh, never on
        // every wake a burst of input makes.
        if (!appState.ShuttingDown)
        {
            // Sample camera cooler/temperature telemetry while the equipment tab is visible.
            // Internally rate-limited per-camera so calling every frame is cheap.
            signalHandler.PollCameraTelemetry();
            // Sample preview telemetry (camera/focuser/mount) while live session tab is visible
            // and no session is running. Internally rate-limited.
            signalHandler.PollPreviewTelemetry();
        }

        // During shutdown, show progress and signal ready to stop. This is where the cameras WARM, so it
        // can run for minutes, and it used to ask for a frame on every loop iteration, which rendered the
        // whole GUI flat out for the length of the warm-up. It still needs frames: signals (the warm-up
        // progress) and task completions are processed in OnPostFrame, which runs only after a frame, and
        // so is the Stop once everything has finished. So: one frame when the pending set changes, one
        // when it empties (whose post-frame stops the loop), and a 500 ms tick in between, the cadence a
        // running session already uses for its progress. NeedsRedraw is not consulted here: OnPostFrame
        // leaves it set for the whole shutdown, so it would answer true on every iteration.
        if (appState.ShuttingDown)
        {
            var shutdownNow = timeProvider.GetTimestamp();
            var shutdownChanged = false;
            // What the rig's stop is doing now ("Finalising the session...", "Warming <camera>"), which says
            // more than a task count and moves as the stop does.
            var progressNow = appQuit.Progress;
            if (!tracker.HasPending)
            {
                appState.ShutdownComplete = true;
                shutdownChanged = true;
            }
            else if (tracker.PendingCount != _lastShutdownPendingCount || !ReferenceEquals(progressNow, _lastShutdownProgress))
            {
                _lastShutdownPendingCount = tracker.PendingCount;
                _lastShutdownProgress = progressNow;
                appState.StatusMessage = progressNow is { } stopping
                    ? $"Shutting down\u2026 {stopping}"
                    : _lastShutdownPendingCount == 1
                        ? $"Shutting down\u2026 {tracker.PendingDescriptions.First()}"
                        : $"Shutting down\u2026 ({_lastShutdownPendingCount} tasks)";
                shutdownChanged = true;
            }

            if (shutdownChanged
                || timeProvider.GetElapsedTime(_lastShutdownRedrawTimestamp, shutdownNow) >= TimeSpan.FromMilliseconds(500))
            {
                _lastShutdownRedrawTimestamp = shutdownNow;
                return true;
            }
            return false;
        }

        if (frameLog && timeProvider.GetElapsedTime(_lastFrameLogTimestamp, timeProvider.GetTimestamp()) >= TimeSpan.FromSeconds(5))
        {
            _lastFrameLogTimestamp = timeProvider.GetTimestamp();
            var scheduled = eventLoop?.TakeFrameScheduleCounts() ?? default;
            var (flaggedFrames, settlingFrames) = frames.TakeCounts();
            // What was on screen, so a line answers "with what open?" by itself (2026-11-25): the atlas's info panel, field and mode.
            var sky = guiRenderer.SkyMapState;
            var infoPanel = sky.Search.InfoPanel is not { } info ? "none"
                : info.IsMount ? "mount"
                : info.FixedPoint != SkyFixedPoint.None ? info.FixedPoint.ToString()
                : info.Index is { IsSolarSystemObject: true } ? "solar-system body"
                : "object";
            var processCpu = Environment.CpuUsage.TotalTime;
            logger.LogInformation(
                "Frames in 5 s on {ActiveTab}: {Full} full, {Partial} partial ({ClockAlone} of them the clock alone); asked full={AskedFull} narrow={AskedNarrow} tick={AskedTick} time-driven={AskedTimeDriven} moving={AskedMoving}; time-driven interval used {IntervalMs:F0} ms, a full frame costs {FullFrameCostMs:F1} ms of CPU; settling={Settling} flagged={Flagged}; frames with flag app={App} planner={Planner} sky={Sky} contexts={Contexts}; atlas hover resolves={HoverResolves} asked for a frame={HoverRequests}; redraw checks={Checks}; cost: checks {CheckMs:F1} ms, frames {FrameMs:F1} ms, process {ProcessMs:F0} ms of CPU; collections gen0 {Gen0} (between frames {BetweenFrames}) gen2 {Gen2} paused {PauseMs:F1} ms, allocated {AllocatedMb:F1} MB; paints: median {PaintMedianMs:F1} ms, 90% under {PaintP90Ms:F1} ms, longest {PaintMostMs:F1} ms, {PaintsOver} over 8 ms; render thread allocated {FrameKb:F0} KB a frame, {PaintMostKb:F0} KB in its largest paint; atlas info panel={InfoPanel} fov={Fov:F1} mode={Mode}",
                appState.ActiveTab, scheduled.FullFrames, scheduled.NarrowedFrames, clockAloneFrames - _lastLoggedClockAlone,
                scheduled.AskedFull, scheduled.AskedNarrow, scheduled.AskedTick, scheduled.AskedTimeDriven, scheduled.AskedMoving,
                scheduled.TimeDrivenIntervalUsed.TotalMilliseconds, scheduled.FullFrameCost.TotalMilliseconds,
                settlingFrames, flaggedFrames,
                flagApp, flagPlanner, flagSky, flagContexts,
                guiRenderer.SkyMapHoverCounts.Resolves - _lastHoverResolves, guiRenderer.SkyMapHoverCounts.FrameRequests - _lastHoverRequests,
                redrawChecks, System.Diagnostics.Stopwatch.GetElapsedTime(0, redrawCheckTicks).TotalMilliseconds, frameCallbackMs,
                (processCpu - _lastLoggedProcessCpu).TotalMilliseconds,
                GC.CollectionCount(0) - _lastLoggedGen0, betweenFrames.Collections - _lastLoggedBetweenFrames,
                GC.CollectionCount(2) - _lastLoggedGen2,
                (GC.GetTotalPauseDuration() - _lastLoggedPause).TotalMilliseconds,
                (GC.GetTotalAllocatedBytes() - _lastLoggedAllocated) / (1024.0 * 1024.0),
                PaintPercentile(paintTimes, 0.5), PaintPercentile(paintTimes, 0.9), paintMostMs, paintsOverHalfARefresh,
                (GC.GetAllocatedBytesForCurrentThread() - _lastLoggedRenderThreadAllocated) / 1024.0
                    / Math.Max(1, (fullFrames - _lastLoggedFull) + (partialFrames - _lastLoggedPartial)),
                paintAllocatedMostKb,
                infoPanel, sky.FieldOfViewDeg, sky.Mode);
            paintMostMs = paintAllocatedMostKb = 0;
            paintTimes.Clear();
            paintsOverHalfARefresh = 0;
            _lastLoggedBetweenFrames = betweenFrames.Collections;
            _lastLoggedRenderThreadAllocated = GC.GetAllocatedBytesForCurrentThread();
            _lastLoggedGen0 = GC.CollectionCount(0);
            _lastLoggedGen2 = GC.CollectionCount(2);
            _lastLoggedPause = GC.GetTotalPauseDuration();
            _lastLoggedAllocated = GC.GetTotalAllocatedBytes();
            (_lastHoverResolves, _lastHoverRequests) = guiRenderer.SkyMapHoverCounts;
            flagApp = flagPlanner = flagSky = flagContexts = 0;
            redrawChecks = 0;
            redrawCheckTicks = 0;
            frameCallbackMs = 0;
            _lastLoggedProcessCpu = processCpu;
            _lastLoggedFull = fullFrames;
            _lastLoggedPartial = partialFrames;
            _lastLoggedClockAlone = clockAloneFrames;
        }

        // A run's faster cadence follows the LOCAL run even when it is off screen (its progress and notifications still
        // surface at 2 Hz while a remote context is displayed), and the viewed context's own.
        var localLive = guiRenderer.ViewContexts.Local.LiveSession;
        var viewedLive = guiRenderer.ViewContexts.Active.LiveSession;
        var runGoingOn = localLive.IsRunning || viewedLive.IsRunning
            || (localLive.Mode == LiveSessionMode.PolarAlign && localLive.PolarPhase != PolarAlignmentPhase.Idle)
            || (viewedLive.Mode == LiveSessionMode.PolarAlign && viewedLive.PolarPhase != PolarAlignmentPhase.Idle);
        var previewCapturing = false;
        foreach (var capturing in viewedLive.PreviewCapturing)
        {
            previewCapturing |= capturing;
        }
        // Live-session / planner state changes (progress callbacks fired from
        // the thread pool, etc.) push their redraw flag here -- treat them as
        // first-class triggers so per-rung polar status updates surface within
        // a frame instead of waiting for the periodic tick to catch them.
        // A deferred chart-texture upload (planner) leaves a freshly-uploaded texture
        // undrawn until the next frame; force that follow-up frame so the chart doesn't
        // lag one selection behind. Gated to the Planner tab so it can't spin a redraw
        // loop while another tab is active (the flag clears once RenderChart draws it).
        var changed = appState.NeedsRedraw || plannerState.NeedsRedraw
            || guiRenderer.SkyMapState.NeedsRedraw
            || guiRenderer.ViewContexts.AnyNeedsRedraw
            || (appState.ActiveTab == GuiTab.Planner && guiRenderer.PlannerChartPendingDraw)
            // The orrery playing: a standing reason, since the one-shot flag a played frame sets is cleared after it.
            || (appState.ActiveTab == GuiTab.SkyMap && guiRenderer.SkyMapState.NeedsContinuousFrames)
            // A tooltip's hover delay runs out while the pointer RESTS, which nothing else notices.
            || handlers.TooltipNeedsFrame;

        // The tab on show catches up with where the pointer is now, and what that changed is stated to the loop as a
        // rectangle, which narrows the frame it arms to that. Asked right before every frame, and between frames about
        // once a refresh.
        if (handlers.SettlePointer() is { } settled)
        {
            eventLoop?.RequestRedraw(settled);
        }

        if (eventLoop is not { } scheduling)
        {
            return changed;
        }

        // The loop owns the rest: the clock's tick is declared once (below), the tab's time-driven content is its interval
        // (paced by what a full frame costs, drawn when it falls due, and slept until), a spinner's motion is read off
        // Ui.IsMoving, and a held frame, an expose or input arm themselves. The atlas is redrawn when its sky has moved,
        // which the view's scale decides, and a Done or Failed busy button on the tab on show rests after three seconds:
        // nothing moves while it is held, so the frame that ends it is owed (GuiTimeCadence.Progress).
        var busyDoneHeld = appState.ActiveTab switch
        {
            GuiTab.SkyMap => BusyOutcome.IsHolding(guiRenderer.SkyMapState.GotoOutcome, BusyOutcome.Now(timeProvider))
                || BusyOutcome.IsHolding(guiRenderer.SkyMapState.SolveOutcome, BusyOutcome.Now(timeProvider)),
            GuiTab.Equipment => BusyOutcome.IsHolding(guiRenderer.EquipmentState.DiscoverOutcome, BusyOutcome.Now(timeProvider)),
            _ => false,
        };
        scheduling.TimeDrivenInterval = GuiTimeCadence.Interval(appState.ActiveTab, runGoingOn, previewCapturing,
            slewInFlight: guiRenderer.SkyMapState.ActiveSlewTarget is not null,
            GuiTimeCadence.SkyDrift(guiRenderer.SkyMapState.FieldOfViewDeg, guiRenderer.SkyMapState.LastContentRect.Height),
            busyDoneHeld);

        // With nothing owed, the loop need not ask again until the polls above can wait for their turn: the loop folds
        // the schedule's own next need (the tick, a time-driven frame, a due time) into its wait. Everything else that can
        // owe a frame reaches the loop without being asked for: input is an event, and a redraw flag raised on another
        // thread wakes it (RedrawFlag.WakeHostOnRaise). The loop itself keeps the refresh's pace for a second after input,
        // which is what a tooltip's delay and a double click need.
        scheduling.IdleCheckInterval = changed ? TimeSpan.Zero : idlePollInterval;

        return changed;
    },

    // Committed to a frame. The flags are PEEKED here, never consumed: a narrowed frame takes no part in their life, and
    // they are cleared after a full frame only (OnPostFrame), as they always were.
    OnBeforeFrame = () =>
    {
        _frameBegan = System.Diagnostics.Stopwatch.GetTimestamp();
        var flagged = appState.NeedsRedraw || plannerState.NeedsRedraw || guiRenderer.SkyMapState.NeedsRedraw
            || guiRenderer.ViewContexts.AnyNeedsRedraw;
        // The frame starts here for every redraw flag (RedrawFlag.BeginDraw): what was raised before now is this frame's
        // to draw, and what another thread raises from here until the clear in OnPostFrame is the next frame's. The
        // atlas's own flag begins with its tab's draw.
        appState.BeginDraw();
        plannerState.BeginDraw();
        guiRenderer.ViewContexts.BeginDraw();
        if (frameLog)
        {
            if (appState.NeedsRedraw) { flagApp++; }
            if (plannerState.NeedsRedraw) { flagPlanner++; }
            if (guiRenderer.SkyMapState.NeedsRedraw) { flagSky++; }
            if (guiRenderer.ViewContexts.AnyNeedsRedraw) { flagContexts++; }
        }
        // The loop set this frame's damage from the causes it was told (a stated rectangle each, or full), and this runs
        // after it: what only tianwen knows makes the frame full over it.
        if (frames.BeginFrame(flagged, appState.ShuttingDown, appState.ActiveTab))
        {
            renderer.MarkFullFrameDamage();
        }
    },

    OnRender = () =>
    {
        var renderStart = System.Diagnostics.Stopwatch.GetTimestamp();
        _frameBeginMs = System.Diagnostics.Stopwatch.GetElapsedTime(_frameBegan, renderStart).TotalMilliseconds;
        // Traced: what the atlas and the collector stood at before the paint, so a slow frame can say where it went.
        var costsBefore = frameLog ? guiRenderer.SkyMapLayerCosts : default;
        var overlayBefore = frameLog ? guiRenderer.SkyMapOverlayPhases : default;
        var kilobytesBefore = frameLog ? guiRenderer.SkyMapLayerKilobytes : default;
        var gathersBefore = frameLog ? guiRenderer.SkyMapGathers : default;
        var pauseBefore = frameLog ? GC.GetTotalPauseDuration() : default;
        var gen0Before = frameLog ? GC.CollectionCount(0) : 0;
        var gen2Before = frameLog ? GC.CollectionCount(2) : 0;
        var allocatedBefore = frameLog ? GC.GetAllocatedBytesForCurrentThread() : 0;

        // A frame owed to the clock's tick alone, which the renderer confined to the clock's pixels, paints the clock and
        // nothing else (GuiWindowChrome.TryRepaintClockAlone): the window's tabs and chrome were built and painted whole
        // for it, a few milliseconds of processor a second on an idle window, to change one run of text. Not with a
        // tooltip up, which is painted last over everything and may be over the clock.
        var region = renderer.Context.LastFrameRegion;
        var clockAlone = eventLoop is { FrameIsTickAlone: true } && renderer.LastFrameWasPartial && handlers.Tooltip is null
            && guiRenderer.TryRenderClockAlone(appState, plannerState, timeProvider,
                new RectF32(region.offset.x, region.offset.y, region.extent.width, region.extent.height));
        if (clockAlone)
        {
            // No frame is counted: the clock registers nothing, and every region the last full frame registered is still
            // what is on screen, so it goes on answering.
            clockAloneFrames++;
        }
        else
        {
            // Count the frame BEFORE painting it. DIR.Lib gates "are this widget's registered regions current"
            // on Ui.FrameId, and a host that never moves it leaves that test always true, so a widget the host
            // has stopped drawing goes on answering with whatever it last painted. That is not theoretical
            // here: the chrome's children are ALL the tabs, not just the active one, so with the counter
            // parked the Tab ring spanned every tab that had ever been on screen and the keyboard could land
            // in a field on a tab nobody can see. Counting is the opt-in DIR.Lib documents for exactly this,
            // and it is one line rather than a rule the tab ring would otherwise have to special-case.
            guiRenderer.Ui.FrameId++;
            guiRenderer.Render(appState, plannerState, viewerState, timeProvider);
            // Where the clock was painted, for the loop's next tick: none on a tab that may not be narrowed, whose tick is
            // then a full frame.
            if (eventLoop is { } ticking)
            {
                ticking.TickRect = GuiFrameScheduler.TickRect(appState.ActiveTab, guiRenderer.ClockRect);
            }
            // Last, over everything: the one tooltip the router has due, whichever region declared it (#1446).
            guiRenderer.RenderTooltip(handlers.Tooltip);
        }
        if (renderer.LastFrameWasPartial) { partialFrames++; } else { fullFrames++; }
        var renderElapsed = System.Diagnostics.Stopwatch.GetElapsedTime(renderStart);
        _frameRenderMs = renderElapsed.TotalMilliseconds;

        if (!clockAlone)
        {
            // Everything that can only be decided once the frame exists: a field that stopped being drawn
            // loses the keyboard (scroll one out of a culled list, or switch tabs away from it, and typing
            // would go on editing a box nobody can see), a field that asked for the keyboard as it appeared
            // gets it, and a tooltip whose region has gone expires. Asked AFTER the paint, of everything the
            // frame actually painted -- doing it before, or of one surface when the frame draws two, does the
            // opposite of what it is for. Only reached on a frame that rendered (CheckNeedsRedraw gates this),
            // and not on one that painted the clock alone, which painted nothing it could judge.
            handlers.AfterPaint();

            // Tell the platform where the caret is, so an input method puts its candidate window beside the text
            // rather than over it. SDL does not track our caret and has no other way to find out, so without this
            // a CJK IME has nothing to anchor to. Sent after the paint, from the rect the caret was actually drawn
            // at (the BlurIfUnpainted above guarantees a focused field was painted this frame), and only while a
            // field is focused -- there is no area to report otherwise, and text input is stopped anyway.
            if (appState.TextInputFocus.Current is not null && guiRenderer.FocusedCaretRect is { Width: > 0 } caret)
            {
                sdlWindow.SetTextInputArea(caret.UpperLeft.X, caret.UpperLeft.Y, (int)caret.Width, (int)caret.Height, 0);
            }
        }

        // Only log frames that take meaningfully long, and rate-limit to once per
        // ~250ms so we don't drown SEQ during sustained slowness. The threshold is
        // 20ms (~50fps target); below that the user can't perceive the cost.
        if (renderElapsed.TotalMilliseconds > 20.0)
        {
            var nowTicks = timeProvider.GetTimestamp();
            if (timeProvider.GetElapsedTime(_lastSlowFrameLogTimestamp, nowTicks).TotalMilliseconds > 250.0)
            {
                _lastSlowFrameLogTimestamp = nowTicks;
                logger.LogInformation(
                    "Slow frame: render={RenderMs:F1}ms tab={ActiveTab}",
                    renderElapsed.TotalMilliseconds, appState.ActiveTab);
            }
        }

        _frameAfterPaintMs = System.Diagnostics.Stopwatch.GetElapsedTime(renderStart).TotalMilliseconds - _frameRenderMs;
        if (frameLog)
        {
            frameCallbackMs += _frameBeginMs + _frameRenderMs + _frameAfterPaintMs;
            var paintKb = (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / 1024.0;
            paintMostMs = Math.Max(paintMostMs, _frameRenderMs);
            paintTimes.Add(_frameRenderMs);
            paintAllocatedMostKb = Math.Max(paintAllocatedMostKb, paintKb);
            if (_frameRenderMs > 8.0)
            {
                paintsOverHalfARefresh++;
            }

            // A frame that takes half a refresh says where it went: the atlas's parts by their own stopwatches, the rest
            // of the paint (the chrome, the tooltip), and what the collector did meanwhile. Measured, because a sampling
            // profiler bills such a frame to wherever it parked the thread.
            // And a paint that allocates more than the 150 KB a frame is held to says where that went.
            if (paintKb > 150.0)
            {
                var kb = guiRenderer.SkyMapLayerKilobytes.Since(kilobytesBefore);
                logger.LogInformation(
                    "Large paint {PaintKb:F0} KB on {ActiveTab}: atlas map {Map:F0}, grid labels {Grid:F0}, constellation names {Names:F0}, planets {Planets:F0}, comets {Comets:F0}, objects {Objects:F0}, fixed markers {Fixed:F0}, info strip {Info:F0}, search and panel {Search:F0}; everything else {Rest:F0} KB",
                    paintKb, appState.ActiveTab, kb.Map, kb.GridLabels, kb.ConstellationNames, kb.PlanetLabels, kb.CometLabels,
                    kb.ObjectOverlay, kb.FixedMarkers, kb.InfoStrip, kb.SearchPanel, paintKb - kb.Total);
            }

            if (_frameRenderMs > 8.0)
            {
                var spent = guiRenderer.SkyMapLayerCosts.Since(costsBefore);
                logger.LogInformation(
                    "Slow paint {RenderMs:F1} ms on {ActiveTab} ({Kind}): atlas map {Map:F1}, grid labels {Grid:F1}, constellation names {Names:F1}, planets {Planets:F1}, comets {Comets:F1}, objects {Objects:F1} (project {OverlayProject:F1}, place {OverlayPlace:F1}, draw {OverlayDraw:F1}), fixed markers {Fixed:F1}, info strip {Info:F1}, search {Search:F1}; everything else {Rest:F1}; object gather running before {GatherBefore} after {GatherAfter}, installed {GathersInstalled}; collections gen0 {Gen0} gen2 {Gen2}, paused {PauseMs:F1} ms; allocated {AllocatedKb:F0} KB",
                    _frameRenderMs, appState.ActiveTab, renderer.LastFrameWasPartial ? "partial" : "full",
                    spent.Map, spent.GridLabels, spent.ConstellationNames, spent.PlanetLabels, spent.CometLabels,
                    spent.ObjectOverlay,
                    guiRenderer.SkyMapOverlayPhases.Project - overlayBefore.Project,
                    guiRenderer.SkyMapOverlayPhases.Place - overlayBefore.Place,
                    guiRenderer.SkyMapOverlayPhases.Draw - overlayBefore.Draw,
                    spent.FixedMarkers, spent.InfoStrip, spent.SearchPanel,
                    _frameRenderMs - spent.Total,
                    gathersBefore.InFlight, guiRenderer.SkyMapGathers.InFlight,
                    guiRenderer.SkyMapGathers.Installed - gathersBefore.Installed,
                    GC.CollectionCount(0) - gen0Before, GC.CollectionCount(2) - gen2Before,
                    (GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds,
                    (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / 1024.0);
            }
        }
    },

};
eventLoop = loop;
// The clock on the top bar repaints its own rectangle every second; its rectangle is stated after each paint (OnRender).
loop.DeclareTick(GuiTimeCadence.Second);
// A redraw flag raised on another thread (a run's progress, a mirror's reading, a load that finished) wakes the loop,
// which otherwise sleeps until its idle interval runs out.
RedrawFlag.WakeHostOnRaise(loop.Wake);
if (frameLog && loop.CheckNeedsRedraw is { } untimedCheck)
{
    // Traced: the redraw check is timed, every ask of it, so the trace line can say what the asking costs.
    loop.CheckNeedsRedraw = () =>
    {
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        var owed = untimedCheck();
        redrawCheckTicks += System.Diagnostics.Stopwatch.GetTimestamp() - began;
        return owed;
    };
}

// A quit (the window's close button, Esc twice): the shared rule, AppQuit.
void RequestQuit() => appQuit.Request();

// Presence: every loop iteration, drawn or idle, tells each remote rig's node this window can see a prompt. The
// loop's own hook, since OnPostFrame runs only after a rendered frame and an idle window renders nothing; not once the
// display is lost, when the window cannot show a prompt any more. Composed, so the debug inspector's pump still runs.
var previousLoopIteration = loop.OnLoopIteration;
loop.OnLoopIteration = () =>
{
    previousLoopIteration?.Invoke();
    // In front: SDL says the window has input focus and it is not minimised or hidden. Read here, on the main thread, for
    // DesktopAlerts to read from any thread.
    var windowFlags = GetWindowFlags(sdlWindow.Handle);
    Volatile.Write(ref windowInFront,
        (windowFlags & WindowFlags.InputFocus) != 0 && (windowFlags & (WindowFlags.Minimized | WindowFlags.Hidden)) == 0 ? 1 : 0);
    if (!displayLost)
    {
        signalHandler.BeatNodes();
    }
};

// Set separately to allow loop.Stop() self-reference
loop.OnPostFrame = () =>
{
    // Once, a few seconds in: the glyphs a panel can show, rasterised on other threads (GlyphWarmUp).
    if (!glyphsWarmed && System.Diagnostics.Stopwatch.GetElapsedTime(glyphWarmUpFrom).TotalSeconds >= 3.0)
    {
        glyphsWarmed = true;
        GlyphWarmUp.Queue(renderer, guiRenderer.FontPath);
    }

    if (frameTrace)
    {
        var region = renderer.Context.LastFrameRegion;
        logger.LogInformation("Frame {Kind} on {ActiveTab} at {AtMs:F0} ms: paint {PaintMs:F1} ms, whole {WholeMs:F1} ms, region {X},{Y} {Width}x{Height}, begin {BeginMs:F1} ms, after paint {AfterPaintMs:F1} ms",
            renderer.LastFrameWasPartial ? "partial" : "full", appState.ActiveTab,
            System.Diagnostics.Stopwatch.GetElapsedTime(_frameTraceOrigin, _frameBegan).TotalMilliseconds,
            _frameRenderMs, System.Diagnostics.Stopwatch.GetElapsedTime(_frameBegan).TotalMilliseconds,
            region.offset.x, region.offset.y, region.extent.width, region.extent.height,
            _frameBeginMs, _frameAfterPaintMs);
    }

    // The redraw flags are cleared FIRST, of what the frame just drawn drew, and the signals are processed after, so
    // what a signal changes is a raise like any other and stands for the next frame.
    //
    // A frame that repainted part of the window drew nothing a flag asked for, so it clears none (#2130). Asked of what
    // the renderer DID, never of what the scheduler meant: a swapchain image that missed a full frame is repainted whole
    // whatever damage was declared, and such a frame drew everything. Left uncleared, a flag raised while it was drawn
    // (the atlas levels its roll in the draw) bought a second full frame, which put every other image a full frame
    // behind again, so on the Sky Map no narrowed frame was ever drawn as one.
    //
    // Each flag is a RedrawFlag, so a clear takes neither what another thread raised while the frame was drawn (a run's
    // progress, a load that finished) nor a frame asked for from inside the draw. What it does take is a plain raise the
    // draw itself made, and it says so: such a raise is owed a settling frame, the one thing that is. The atlas's own
    // flag is never counted, since its draw raises it for what its frame shows, every frame (it levels the roll), and
    // what it needs frames FOR it states as a standing reason (SkyMapState.NeedsContinuousFrames).
    var raiseDropped = false;
    if (!renderer.LastFrameWasPartial)
    {
        var dropped = plannerState.ClearRedrawAfterFrame();
        // OnPostFrame leaves the flags set for the whole of a shutdown, whose frames the redraw check paces itself.
        if (!appState.ShuttingDown)
        {
            dropped |= appState.ClearRedrawAfterFrame();
            guiRenderer.SkyMapState.NeedsRedraw = false;
            dropped |= guiRenderer.ViewContexts.ClearNeedsRedraw();
        }
        raiseDropped = dropped;
    }

    // The settling frame, if this full frame's clear dropped a raise its own draw made (or cancels one this frame made
    // needless): asked of the loop as a due time, which it paces by what a full frame costs and spends on the full frame
    // that reaches it.
    if (frames.EndFrame(timeProvider.GetTimestamp(), !renderer.LastFrameWasPartial, raiseDropped, out var settlingDueIn))
    {
        loop.SetTimeDrivenDueIn(settlingDueIn);
    }

    // Any signal processed this post-frame may have mutated state that the just-rendered frame doesn't reflect, whether
    // or not its handler raised a flag for it: it is owed the next frame.
    var processedAny = bus.ProcessPending(tracker);
    if (tracker.ProcessCompletions(logger) || processedAny)
    {
        appState.NeedsRedraw = true;
    }

    // During shutdown, stop the loop once all tasks (Finalise) have completed
    if (appState.ShutdownComplete)
    {
        loop.Stop();
        return;
    }

    // Update window title (only when changed). The title names what you are LOOKING at: the active
    // tab's icon + name exactly as the sidebar draws them (TabTitleChrome, so the Live Session glyph
    // follows the mode), the profile it runs -- prefixed with WHICH rig, when that is not this
    // computer -- and, while a session runs, its phase + target after a separating middle dot.
    var ls = guiRenderer.ViewContexts.Active.LiveSession;
    var viewed = guiRenderer.ViewContexts.Active;

    // The profile label is the home board's own for the context on screen (HomeBoard.ViewedProfile, the rule its cards
    // use), so the title and the card can never disagree about what a rig runs. Asked of the board rather than read off its
    // cards: those are built only while the Home tab shows them.
    var viewedProfile = HomeBoard.ViewedProfile(guiRenderer.ViewContexts, signalHandler.Rigs, appState);

    // Words only, no tab emoji: a window title is drawn by the desktop's own font, and one without colour emoji (a
    // Raspberry Pi's, seen 2026-11-14) shows a missing-glyph box where "Home" should start.
    var (_, tabLabel) = guiRenderer.TabTitleChrome(appState.ActiveTab);
    // The local rig is implied by the window itself, so only a remote rig names itself.
    var context = viewed.IsLocal
        ? viewedProfile
        : viewedProfile is { Length: > 0 } p ? $"{viewed.DisplayName} - {p}" : viewed.DisplayName;
    var newTitle = context is { Length: > 0 }
        ? $"{tabLabel} - {context}"
        : tabLabel;
    if (ls.IsRunning)
    {
        newTitle = ls.ActiveObservation is { Target: var target }
            ? $"{newTitle} · {LiveSessionActions.PhaseLabel(ls.Phase)} - {target.Name}"
            : $"{newTitle} · {LiveSessionActions.PhaseLabel(ls.Phase)}";
    }
    if (newTitle != lastWindowTitle)
    {
        lastWindowTitle = newTitle;
        SetWindowTitle(sdlWindow.Handle, newTitle);
    }
};

loop.OnKeyDown = evt =>
{
    if (appState.ShuttingDown) return false; // ignore keys during shutdown

    if (handlers.HandleInput(evt))
    {
        return true;
    }

    // Route to active tab first: tab may consume Escape (e.g. dismiss abort confirm)
    if (guiRenderer.ActiveTab?.HandleInput(evt) == true)
    {
        return true;
    }

    // Global keys (not consumed by active tab or text input)
    switch (evt.Key)
    {
        case InputKey.Escape:
            var now2 = timeProvider.GetTimestamp();
            if (escConfirmTimestamp != 0
                && timeProvider.GetElapsedTime(escConfirmTimestamp, now2) < TimeSpan.FromSeconds(3))
            {
                // Second ESC within 3s: actually quit
                escConfirmTimestamp = 0;
                RequestQuit();
            }
            else
            {
                // First ESC: show confirmation message
                escConfirmTimestamp = now2;
                appState.StatusMessage = "Press ESC again to quit";
                appState.NeedsRedraw = true;
            }
            return true;
        case InputKey.F11:
            sdlWindow.ToggleFullscreen();
            return true;
        // F12 = dark-adaptation mode, matching SharpCap's night-vision key so it is the one an
        // observer already has in their fingers at the mount. Posted rather than applied here: the
        // theme is app state, so the handler that owns it lives in AppSignalHandler.
        case InputKey.F12:
            bus.Post(new ToggleNightModeSignal());
            return true;
    }

    return true;
};

// The window's close button is a quit, which asks the node what it holds before it asks the user anything, so the close
// is always intercepted: the loop stops itself once the quit is complete (ShutdownComplete).
loop.OnQuit = () =>
{
    RequestQuit();
    return true;
};

#if SIBLING_DEBUG_INSPECTORS
// Live UI debug inspector (DEBUG only -- compiled out of Release entirely). Exposes this running
// process to the SdlVulkan.Renderer.Inspector MCP sidecar so an agent can discover it, read the
// widget tree, screenshot the window, inject input, and post a curated set of signals. All of the
// in-process machinery lives in the framework under #if SIBLING_DEBUG_INSPECTORS; this block is the only wiring.
using var debugInspector = DebugInspector.Attach(loop, new DebugInspectorOptions
{
    AppName = "TianWen",
    WindowTitle = () => lastWindowTitle,
    // Chrome + navigation rail + active tab, rebuilt each frame and composed by the RENDERER: which
    // widgets make up a frame is its knowledge, not this host's, and assembling the list here meant a
    // new child widget silently dropped out of the inspector (its controls just stop appearing).
    // Read on the render thread inside the inspector's command pump.
    GetRegions = () => guiRenderer.InspectorRegions(),
    GetLayout = () =>
    {
        // Full arranged layout tree (chrome + active tab), the structural counterpart to GetRegions
        // (which only exposes the clickable subset). Both rebuilt each frame, read on the render thread.
        var nodes = new List<Layout.ArrangedNode<float>>();
        nodes.AddRange(guiRenderer.GetCapturedLayout());
        if (guiRenderer.ActiveTab is PixelWidgetBase<VulkanContext> activeTab)
        {
            nodes.AddRange(activeTab.GetCapturedLayout());
        }
        return nodes;
    },
    AppState = s =>
    {
        // Curated snapshot (NOT a full GuiAppState dump -- it holds non-serializable handles).
        // The framework owns serialization; we just declare named values.
        var contexts = guiRenderer.ViewContexts;
        var ls = contexts.Active.LiveSession;
        s.Set("activeTab", appState.ActiveTab.ToString());
        s.Set("fullFrames", fullFrames);
        s.Set("partialFrames", partialFrames);
        s.Set("clockAloneFrames", clockAloneFrames);
        // Which context the tabs are rendering, and whether this node's own session is running
        // underneath it -- the two facts an agent needs to interpret every field below.
        s.Set("viewContext", contexts.Active.DisplayName);
        s.Set("viewContextCount", contexts.All.Length);
        s.Set("localSessionRunning", contexts.Local.LiveSession.IsRunning);
        s.Set("profile", appState.ActiveProfile?.DisplayName);
        s.Set("status", appState.StatusMessage);
        s.Set("sessionRunning", ls.IsRunning);
        s.Set("phase", ls.Phase.ToString());
        s.Set("unreadNotifications", appState.UnreadNotificationCount);

        // Live Session tab mode (Preview / PolarAlign / Planetary / Flats). Mode entry is local UI
        // state (not a bus signal), so expose it here for read-back; the flat run itself is driven by
        // posting StartFlats (which runs regardless of the visible mode) and observed via phase +
        // these fields.
        s.Set("liveSessionMode", ls.Mode.ToString());
        s.Set("flatRunActive", ls.IsFlatRunGoingOn);
        // The quit's question while it is asked (decision 1): answered by posting AnswerQuit.
        s.Set("quitQuestion", contexts.Local.LiveSession.QuitDialog?.Message);
        s.Set("flatStatus", ls.FlatStatusMessage);

        // Sky-map viewport: lets the inspector frame the view deterministically (via the
        // SkyMapSetView signal) and read back where it landed instead of eyeballing a screenshot.
        var sky = guiRenderer.SkyMapState;
        s.Set("mapCenterRaHours", sky.CenterRA);
        s.Set("mapCenterDec", sky.CenterDec);
        s.Set("mapFovDeg", sky.FieldOfViewDeg);
        s.Set("mapMode", sky.Mode.ToString());
        s.Set("mapShowObjectOverlay", sky.ShowObjectOverlay);
        s.Set("mapShowDarkNebulae", sky.ShowDarkNebulae);
        // Time scrub offset (Stellarium-style): minutes for assertions, formatted for readability.
        s.Set("mapTimeOffsetMinutes", sky.TimeOffset.TotalMinutes);
        s.Set("mapTimeOffset", SkyMapState.FormatOffset(sky.TimeOffset));

        // Mount marker (the believed-pointing reticle): the Solve & Sync witness. After a
        // sync the believed pointing jumps to truth, so polling this RA/Dec before/after
        // shows the marker move; the arcmin offset itself surfaces in lastNotification.
        if (sky.MountOverlay is { } mo)
        {
            s.Set("mountConnected", true);
            s.Set("mountName", mo.DisplayName);
            s.Set("mountRaJ2000", mo.RaJ2000);
            s.Set("mountDecJ2000", mo.DecJ2000);
            s.Set("mountSlewing", mo.IsSlewing);
            s.Set("mountTracking", mo.IsTracking);
        }
        else
        {
            s.Set("mountConnected", false);
        }

        // Newest notification text, where the Solve & Sync arcmin offset, slew results,
        // and error messages all land. Newest entry is at index 0.
        var notes = appState.Notifications;
        s.Set("lastNotification", notes.IsDefaultOrEmpty ? null : notes[0].Message);
    },
    // Every postable *Signal in this assembly is source-generated into the directory (SignalDirectory, by
    // DIR.Lib's SignalDirectoryGenerator) with no runtime reflection, so the inspector can list + post any
    // of them by name -- no hand-maintained list. Fully qualified because DIR.Lib generates its own
    // DIR.Lib.SignalDirectory for its chrome signals, so the bare name is ambiguous. DEBUG-only; nothing is
    // generated in Release. BuildFactories still takes an optional `overrides` map for a signal that ever
    // needs a curated JSON shape -- none do today (the generated factories derive keys from the parameter
    // names and honour each signal's declared ctor defaults), so it is omitted.
    SignalFactories = TianWen.UI.Abstractions.SignalDirectory.BuildFactories(bus),
});
#endif

Exception? loopFault = null;
try
{
    loop.Run(cts.Token);
}
catch (Exception ex)
{
    // An exception out of a render, an input handler or a post-frame step is an app bug (the renderer
    // resolves the frame and rethrows it on purpose). It must not end the night either: the window can
    // no longer be trusted to draw, so it goes the way a dead GPU does. It used to crash the process
    // here, with no drain and no Finalise.
    loopFault = ex;
    logger.LogCritical(ex, "The GUI's event loop failed: this window stops drawing, and runs go on without it.");
}

if (displayLost || loopFault is not null)
{
    // P0a (#743), P6 (#936) and P7 (#937): the window cannot draw any more, and the rig must not notice, which it no longer
    // can: the runs are this computer's node's and go on without the window. A fresh process gets a fresh driver
    // instance, so a successor takes the night over within the grace an interactive run is given, and this one leaves
    // WITHOUT its Vulkan teardown, which blocks for ever on a hung device (docs/plans/gpu-device-recovery.md).
    var why = loopFault is null ? "Display lost" : "Display failed";
    var uptime = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);
    if (Environment.ProcessPath is { } exe
        && GuiSuccession.SuccessorFor(exe, args, Environment.ProcessId, generation, uptime, GuiSuccession.ThisProcessStarted()) is { } successor)
    {
        // Does not return. The file log writes through, so nothing is lost with the teardown skipped.
        GuiSuccession.LeaveFor(successor, why, instanceGate, logger);
    }
    // This window and the successors before it: past the cap, a GPU that fails every window is not one to keep starting on.
    logger.LogWarning("{Why}: {Count} windows in a row lost their display, so no new one is started; the rig goes on on this computer's node.",
        why, generation + 1);
}

// Final cleanup: drain should complete quickly since we already waited in the loop.
// Use a timeout so force-quit (second X press) doesn't hang on warm-up tasks.
cts.Cancel();

// Drain completes quickly: warm-up already finished while the loop was alive. Bound it anyway so a
// straggler that won't cancel (e.g. a slow network discovery) can't leave the window Not Responding while
// the process exits -- the timeout the comment above always promised but never actually had.
// One drain, pumped rather than awaited or blocked on. The window and the Vulkan context can only
// be destroyed on THIS thread: awaiting here resumes the disposals on whichever thread finished the
// last task (a deadlock, since this thread is blocked inside async Main waiting for it), and
// blocking instead would leave the window Not Responding for the whole drain -- which is exactly
// the failure the 5s timeout below was reaching for and could not fix on its own.
async Task DrainShutdownAsync()
{
    try
    {
        // Bounded via the injected TimeProvider (FakeTimeProvider-controllable), not the raw system clock.
        await tracker.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5), timeProvider.System);
    }
    catch (TimeoutException)
    {
        logger.LogWarning("Shutdown: background tasks did not drain within 5s; abandoning them.");
    }

    // Stop + dispose the planetary capture (cancels the capture loop; bounded drain of any in-flight stack).
    await planetaryCapture.DisposeAsync();
    await liveView.DisposeAsync();

    // Say bye so peers drop us promptly (expiry is the fallback for an unclean exit).
    if (lanDiscovery is not null)
    {
        await lanDiscovery.SendByeAsync();
    }
}

ShutdownDrain.PumpUntilComplete(loop, DrainShutdownAsync(), timeProvider.System, logger);
lanDiscovery?.Dispose();

// The GPU trio (guiRenderer, renderer and the Vulkan context) is disposed by `using var gpu` at
// scope end, top-down, still ahead of sdlWindow's own using.

// Raises the window when another launch asks for it. An empty payload is the plain activation; a launch link of the
// GUI's scheme (a click on a desktop alert) also opens the Notifications tab of the view it names.
void PumpInstanceGate()
{
    if (startupLaunchLink is { } first)
    {
        // A first window started by a click: routed once, now that the window and its views exist.
        startupLaunchLink = null;
        OpenLaunchLink(first);
    }

    if (instanceGate is null)
    {
        return;
    }

    while (instanceGate.TryDequeue(out var request))
    {
        OpenLaunchLink(request.Payload);
        // Restores only if minimised, then raises. SdlVulkanWindow implements
        // IActivatableWindow, so this is AppShell's own rule, not a local copy of it; the
        // reason it is not simply "restore, then raise" is on WindowActivation.
        sdlWindow.Activate();
        appState.NeedsRedraw = true;
    }
}

return 0;

// Selects the view a launch link names, the way the rig picker does (its signal), with the Notifications tab open.
// The payload is untrusted: DesktopAlertLink.Resolve only matches it against the NodeIds this window knows.
void OpenLaunchLink(string? link)
{
    if (string.IsNullOrEmpty(link) || !LaunchScheme.TryRead(link, DesktopAppIdentity.GuiLaunchScheme, out var payload))
    {
        return;
    }

    var view = DesktopAlertLink.Resolve(payload, guiRenderer.ViewContexts);
    if (view.IsLocal)
    {
        bus.Post(new SelectLocalContextSignal(GuiTab.Notifications));
    }
    else
    {
        bus.Post(new SelectRemoteRigSignal(NodeId: view.NodeId, OpenTab: GuiTab.Notifications));
    }
}

// The paint time below which the given share of the paints since the last line came in (sorted in place: the list is
// emptied once read).
static double PaintPercentile(List<double> times, double share)
{
    if (times.Count == 0)
    {
        return 0;
    }

    var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(times);
    span.Sort();
    return span[Math.Min(span.Length - 1, (int)(share * span.Length))];
}

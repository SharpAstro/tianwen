using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using SharpAstro.Raster;
using SharpAstro.Png;
using Shouldly;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Fake;
using TianWen.Lib.Devices.Weather;
using TianWen.Lib.Devices.Guider;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Every tab drawn at one size after another on DIR.Lib's <see cref="WireframeRenderer"/>, and each frame judged
/// by <see cref="Wireframe.Check"/>: no text over text, no text half on a control, no control over a control,
/// nothing off the surface, no text cut without an ellipsis. A row packed from both ends draws over itself once
/// the window is narrower than the two together (the atlas's strip did from about 1100 px, #2133), and that is
/// only seen at the width where it happens, so the widths are swept here (#2139).
/// </summary>
/// <remarks>
/// Set <c>TIANWEN_WIREFRAME_PICTURES</c> to a folder to have every frame painted and saved there as a PNG.
/// The window's top bar and sidebar are swept too, as <see cref="GuiWindowChrome{TSurface}"/> over the whole window
/// (the content widths plus the sidebar) in the states that stress them, among them the night calendar open under the
/// top bar (#2139). The Sky Map is swept with its search window open, its layer palette up and an object selected
/// (the info panel), the Planner with its suggestion dropdown open, and the Equipment and Live Session tabs on a rig
/// of vendor-length device names (Live Session shows them connected; Equipment has no local node here, so it shows the
/// profile's names, not the discovered or connected device rows). DSN-1 v4's stateful controls are swept in the states that
/// open them: the Session tab running (the Warn banner, locked switches), the polar setup, and each question asked in place
/// after the press a host routes (a cooled camera's switch turned off, with its device rows shown through the tab's
/// reachability seam; an OTA's Remove; the Sun's Goto; a running session's Abort). The map's own text is judged only where the overlay engine placed it with collision
/// avoidance (<c>SkyMapTab.PlacedMapLabels</c>); the best-effort placer the CPU map uses overlaps by design and stays
/// out, see <c>SkyChromeOnly</c>. What the sweep cannot see: anything a GPU pipeline draws (the GPU atlas's labels
/// included), and any state the scenarios below do not put on screen. The sweep is written up in
/// docs/architecture/widgets-and-controls.md, "The wireframe sweep".
/// The Notifications tab and the FITS viewer's chrome (toolbar, info strip and panel, file list, status bar, and the Tone,
/// Enhance and White Balance popovers open in turn) are swept too (#2139), the viewer as the no-op <c>SweepViewer</c> on
/// the wireframe renderer. The image quad and the histogram quad are GPU-drawn and unseen here, as are the planetary
/// panels, the help panel and the context menu.
/// <para>
/// Every text is measured in the face the apps draw, <see cref="AppFace.Text"/> (the bundled DejaVu Sans), never in the
/// platform's monospace default: Consolas on Windows and DejaVu Sans Mono on Linux CI answer differently, so a Windows run
/// could not see an overflow that turned CI red (#2560). <c>SweepMeasuresInTheAppFaceTests</c> guards it.
/// </para>
/// </remarks>
[Collection(ThemeCollection.Name)]
public class WireframeSweepTests
{
    // The content area a tab is given: the window less the sidebar and the bars, from a narrow half-screen window
    // to a wide one.
    private static readonly uint[] Widths = [560, 640, 720, 800, 900, 1000, 1100, 1280, 1440, 1700, 2000, 2400];
    private static readonly uint[] Heights = [520, 900];
    private static readonly float[] Scales = [1f, 1.5f];

    private const string PicturesEnvVar = "TIANWEN_WIREFRAME_PICTURES";
    private const string ThemeEnvVar = "TIANWEN_WIREFRAME_THEME";

    private static readonly DateTimeOffset Now = new DateTimeOffset(2026, 6, 21, 22, 0, 0, TimeSpan.Zero);

    public static TheoryData<string> Tabs => [.. Scenarios.Keys];

    // Draws a frame and hands back what drew it.
    private delegate Task<IPixelWidget> Draw(WireframeRenderer renderer, RectF32 content, float scale);

    private static Task<IPixelWidget> Drawn(IPixelWidget widget) => Task.FromResult(widget);

    private const string PlannerNightScene = "planner, a night of pinned targets";

    private static readonly Dictionary<string, Draw> Scenarios = new Dictionary<string, Draw>(StringComparer.Ordinal)
    {
        ["guider"] = (renderer, content, scale) =>
        {
            var tab = new GuiderTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            tab.Render(RunningSession(), content, new FakeTimeProviderWrapper(Now));
            return Drawn(tab);
        },
        ["live session"] = (renderer, content, scale) =>
        {
            var tab = new LiveSessionTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            tab.Render(RunningSession(), content, new FakeTimeProviderWrapper(Now));
            return Drawn(tab);
        },
        ["planner"] = (renderer, content, scale) =>
        {
            var tab = new PlannerTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            tab.Render(PlannerTabLayoutTests.BuildState(), content,
                new FakeTimeProviderWrapper(new DateTimeOffset(2025, 12, 15, 22, 0, 0, TimeSpan.Zero)));
            return Drawn(tab);
        },
        // A night as the app computes one: five pinned targets, the handoffs between them and a forecast.
        [PlannerNightScene] = (renderer, content, scale) =>
        {
            var tab = new PlannerTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            tab.Render(PlannerNight.Build(), content, new FakeTimeProviderWrapper(PlannerNight.Now));
            return Drawn(tab);
        },
        // With the pointer on the name of the target that culminates highest, where the time under the pointer is written too, and on the forecast's first hour.
        [$"{PlannerNightScene}, the pointer on a name"] = PlannerHover(static (chart, _, frame) =>
        {
            var at = frame.Texts.Where(static t => t.Text == "NGC 1365").Select(static t => t.Box).Append(chart).First();
            return (at.X + at.Width / 2f, at.Y + at.Height / 2f);
        }),
        [$"{PlannerNightScene}, the pointer on the forecast"] = PlannerHover(static (chart, state, _) =>
        {
            var (x, y, _, _) = AltitudeChartRenderer.GetWeatherBandLayout(state, (int)chart.X, (int)chart.Y, (int)chart.Width, (int)chart.Height).ShouldNotBeNull();
            return (x + 2f, y + 2f);
        }),
        ["sky map"] = SkyMap((_, _, _) => { }),
        // The F3 search window open over the map with a query that has many rows (the palette gives way to it).
        ["sky map, search open"] = SkyMap((tab, planner, db) =>
        {
            var search = tab.State.Search;
            search.Interaction = new SkyMapSearchInteraction(search, db, commit: () => { }, close: () => { }, requestRedraw: () => { });
            SkyMapSearchActions.OpenSearch(search, db, new TextInputFocus());
            search.SearchInput.OnTextChanged?.Invoke("NGC 7");
        }),
        // The same window over a name nobody knows: the sentence that says so and what to type instead.
        ["sky map, search finds nothing"] = SkyMap((tab, planner, db) =>
        {
            var search = tab.State.Search;
            search.Interaction = new SkyMapSearchInteraction(search, db, commit: () => { }, close: () => { }, requestRedraw: () => { });
            SkyMapSearchActions.OpenSearch(search, db, new TextInputFocus());
            search.SearchInput.Text = "Nebula of my grandmother";
            search.SearchInput.OnTextChanged?.Invoke(search.SearchInput.Text);
        }),
        // The layer palette with its key hints, over a map with the search closed.
        ["sky map, layer palette"] = SkyMap((tab, _, _) => tab.State.ShowLayerPalette = true),
        // A selected atlas object: the info panel for the catalogue object with the longest common name of a few known ones.
        ["sky map, selected object"] = SkyMap((tab, planner, db) =>
        {
            var obj = LongestNamed(db, "NGC 7000", "NGC 7293", "NGC 1499", "NGC 2237", "IC 1396", "IC 5070", "M42", "M8", "M20", "NGC 6992");
            var site = SiteContext.Create(planner.SiteLatitude, planner.SiteLongitude, Now);
            tab.State.Search.InfoPanel = SkyMapInfoPanelData.FromCatalogObject(
                obj, planner.SiteLatitude, planner.SiteLongitude, Now, site, null, db);
        }),
        // The planner's target search with its suggestion dropdown open.
        ["planner, suggestions open"] = (renderer, content, scale) =>
        {
            var tab = new PlannerTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            var state = PlannerTabLayoutTests.BuildState();
            new TextInputFocus().Focus(state.SearchInput, "NGC");
            state.Search = new PlannerSearchInteraction(
                state, db: null!, createTransform: () => null,
                autoComplete: () =>
                [
                    "NGC 7000 North America Nebula", "NGC 7293 Helix Nebula", "NGC 6992 Eastern Veil Nebula, Cygnus Loop",
                    "NGC 2237 Rosette Nebula and the open cluster NGC 2244", "NGC 1499 California Nebula", "NGC 281 Pacman Nebula",
                    "NGC 6888 Crescent Nebula", "NGC 7380 Wizard Nebula",
                ],
                ensureVisible: null, deactivate: () => { }, requestRedraw: () => { });
            state.SearchInput.OnTextChanged!("NGC");
            tab.Render(state, content, new FakeTimeProviderWrapper(new DateTimeOffset(2025, 12, 15, 22, 0, 0, TimeSpan.Zero)));
            return Drawn(tab);
        },
        // A rig of devices whose names are what a vendor and a driver give them: a model, a serial number and a port.
        ["equipment, long device names"] = (renderer, content, scale) =>
        {
            var tab = new EquipmentTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            tab.Render(LongNamedRig(), content);
            return Drawn(tab);
        },
        ["live session, long device names"] = (renderer, content, scale) =>
        {
            var tab = new LiveSessionTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            var state = new LiveSessionState
            {
                Mode = LiveSessionMode.Preview,
                MountDisplayName = LongMount,
                CivilSet = Now.AddMinutes(-50),
                NauticalSet = Now.AddMinutes(-15),
                AstroDark = Now.AddMinutes(20),
                AstroTwilight = Now.AddHours(4),
                NauticalRise = Now.AddMinutes(275),
                CivilRise = Now.AddMinutes(310),
                PreviewOTATelemetry =
                [
                    PreviewOTATelemetry.Unknown with
                    {
                        OtaName = "Main imaging train, Takahashi FSQ-106EDX4 on the east pier",
                        CameraDisplayName = LongCamera,
                        CameraConnected = true,
                        FocuserConnected = true,
                        FilterWheelConnected = true,
                        CcdTempC = -10.1,
                        SetpointC = -10,
                        CoolerPowerPct = 62,
                        CoolerOn = true,
                        FocusPosition = 12345,
                        FilterName = "Hydrogen alpha 3 nm narrowband (Astrodon)",
                    },
                ],
            };
            tab.Render(state, content, new FakeTimeProviderWrapper(Now));
            return Drawn(tab);
        },
        ["home"] = (renderer, content, scale) =>
        {
            var tab = new HomeTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            ImmutableArray<RigCard> cards =
            [
                HomeTabLayoutTests.Card("This computer", running: true, hfd: 2.41),
                HomeTabLayoutTests.Card("Observatory on the hill, east pier", running: true),
                HomeTabLayoutTests.Card("Backyard"),
            ];
            tab.Render(new GuiAppState { HomeCards = cards }, content, Now);
            return Drawn(tab);
        },
        ["equipment"] = (renderer, content, scale) =>
        {
            var tab = new EquipmentTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            tab.Render(new GuiAppState(), content);
            return Drawn(tab);
        },
        ["session"] = Session(running: false),
        // DSN-1 v4's locked page: the Warn banner over the form and every switch locked with its value kept.
        ["session, running"] = Session(running: true),
        // The polar setup panel: steppers, the On done cycle and the Save frames and Incremental switches.
        ["live session, polar setup"] = (renderer, content, scale) =>
        {
            var tab = new LiveSessionTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            tab.Render(new LiveSessionState { Mode = LiveSessionMode.PolarAlign }, content, new FakeTimeProviderWrapper(Now));
            return Drawn(tab);
        },
        // What the tab is open for all night: one camera two thirds through its exposure, the other fetching its last one.
        ["live session, observing"] = (renderer, content, scale) =>
        {
            var tab = new LiveSessionTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            tab.Render(LiveSessionSentencesTests.Observing(), content, new FakeTimeProviderWrapper(LiveSessionSentencesTests.Now));
            return Drawn(tab);
        },
        // The same session while its telescopes were focused: the last run's curve with its fit, before the guider is calibrated.
        ["live session, focused"] = (renderer, content, scale) =>
        {
            var tab = new LiveSessionTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            var state = LiveSessionSentencesTests.Observing();
            state.Phase = SessionPhase.CalibratingGuider;
            state.FocusHistory = [state.FocusHistory[^1] with { FitA = 2.1, FitB = 40 }];
            tab.Render(state, content, new FakeTimeProviderWrapper(LiveSessionSentencesTests.Now));
            return Drawn(tab);
        },
        // A session started before the night, which stands like this for hours.
        ["live session, waiting for dark"] = (renderer, content, scale) =>
        {
            var tab = new LiveSessionTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            var state = LiveSessionSentencesTests.Observing();
            var now = LiveSessionSentencesTests.Now;
            state.Phase = SessionPhase.WaitingForDark;
            state.PhaseTimeline = [new PhaseTimestamp(SessionPhase.Initialising, now.AddMinutes(-50)), new PhaseTimestamp(SessionPhase.WaitingForDark, now.AddMinutes(-40))];
            state.CameraStates = [.. state.CameraStates.Select(static c => c with { State = CameraState.Idle })];
            state.ExposureLog = [];
            state.FocusHistory = [];
            tab.Render(state, content, new FakeTimeProviderWrapper(now));
            return Drawn(tab);
        },
        // The flats' setup, a flat run with a filter of a long name, an alignment that failed with the longest reason it gives, and one being
        // refined with its error gauges: the rows of each share the panel's height with its buttons.
        ["live session, flats setup"] = SidePanel("flats by calibrator"),
        ["live session, flat run"] = SidePanel("flat run"),
        ["live session, polar alignment failed"] = SidePanel("polar alignment failed"),
        ["live session, polar alignment refining"] = SidePanel("polar alignment refining"),
        // The questions that stand on a card over a tab, each with the longest words it is asked in.
        ["live session, a prompt asks"] = Asked("a prompt"),
        ["live session, the quit asks"] = Asked("the quit"),
        ["live session, the quit asks with a camera to warm up"] = Asked("the quit with a camera to warm up"),
        ["live session, control is asked for"] = Asked("a request for control"),
        ["live session, a wrong code was typed"] = Asked("a wrong code"),
        ["live session, the second code is shown"] = Asked("the second code"),
        ["home, this window asks for control"] = PairingHome(ControlAskState.Asking),
        ["home, this window wants the second code"] = PairingHome(ControlAskState.AwaitingSecondCode),
        ["equipment, a profile switch is refused"] = Asked("a refused profile switch"),
        // Abort pressed on a running session: the question in Abort's place.
        ["live session, abort asks"] = (renderer, content, scale) =>
        {
            var tab = new LiveSessionTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            var state = RunningSession();
            var clock = new FakeTimeProviderWrapper(Now);
            PressThenRedraw(renderer, tab, r => r is HitResult.ButtonHit { Action: "AbortSession" }, () => tab.Render(state, content, clock));
            return Drawn(tab);
        },
        // A connected, cooled camera's switch turned off: the switch rings and the choices open under its row.
        ["equipment, an unsafe off asks"] = (renderer, content, scale) =>
        {
            var tab = new EquipmentTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            var app = CooledCameraRig(tab);
            PressThenRedraw(renderer, tab, r => r is HitResult.ButtonHit { Action: "Disconnect" }, () => tab.Render(app, content));
            return Drawn(tab);
        },
        // An OTA's Remove pressed: the question in its place, naming the OTA.
        ["equipment, remove asks"] = (renderer, content, scale) =>
        {
            var tab = new EquipmentTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            var app = LongNamedRig();
            PressThenRedraw(renderer, tab, r => r is HitResult.ButtonHit { Action: "RemoveOta0" }, () => tab.Render(app, content));
            return Drawn(tab);
        },
        // An OTA being edited: Save in Edit's place, the property fields under the header.
        ["equipment, an OTA being edited"] = (renderer, content, scale) =>
        {
            var tab = new EquipmentTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            // The long names are the devices'; the OTA's own name is the one the field holds, and a text field shows its text
            // as typed (scrolling to the caret), so it is kept to what the narrowest field fits.
            var app = CooledCameraRig(tab);
            tab.State.BeginEditingOta(0, app.ActiveProfile!.Data!.Value.OTAs[0]);
            tab.Render(app, content);
            return Drawn(tab);
        },
        // An OTA with a device the node holds connected: Remove stays, dimmed, with its reason.
        ["equipment, an OTA with a device connected"] = (renderer, content, scale) =>
        {
            var tab = new EquipmentTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            var app = CooledCameraRig(tab);
            tab.Render(app, content);
            return Drawn(tab);
        },
        // The camera's slot pressed: its row and the device in it are lit, and the devices of other kinds stand back.
        ["equipment, a slot being assigned"] = (renderer, content, scale) =>
        {
            var tab = new EquipmentTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            var app = CooledCameraRig(tab);
            tab.State.ActiveAssignment = new AssignTarget.OTALevel(0, "Camera");
            tab.Render(app, content);
            return Drawn(tab);
        },
        // The Sun's Goto pressed: the question in the Goto row's place.
        ["sky map, the Sun's goto asks"] = SkyMap(
            (tab, _, _) => tab.State.Search.InfoPanel = SkyMapInfoPanelData.FromPosition("Sun", 6.0, 23.0, 45.0, -75.0, Now, default) with { Index = CatalogIndex.Sol },
            press: r => r is HitResult.ButtonHit { Action: "ObjectInfoGoto" }),
    };

    // States drawn for their colours alone, by the two tests that read them in every theme; how each is laid out at every size is its own tests' to ask. With them,
    // the buttons that have an edge at night in that state: each is what is chosen, or shows a value.
    private static readonly Dictionary<string, (Draw Draw, string[] Edged)> Dressed = new Dictionary<string, (Draw Draw, string[] Edged)>(StringComparer.Ordinal)
    {
        ["planner, a rating filter on"] = ((renderer, content, scale) =>
        {
            var tab = new PlannerTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
            var state = PlannerTabLayoutTests.BuildState();
            state.MinRatingFilter = 3f;
            tab.Render(state, content, new FakeTimeProviderWrapper(new DateTimeOffset(2025, 12, 15, 22, 0, 0, TimeSpan.Zero)));
            return Drawn(tab);
        }, ["CycleFilter"]),
        ["equipment, the filters open"] = (Equipment(static (state, data) =>
        {
            state.ExpandedFilterOtaIndex = 0;
            state.BeginEditingFilters(EquipmentActions.GetFilterConfig(data, 0));
        }), ["FilterOffDec0_0", "FilterOffInc0_1"]),
        ["equipment, the guider's settings open"] = (Equipment(static (state, data) =>
        {
            state.BeginEditingDeviceSettings(data.Guider);
            state.AdvancedDeviceSettingsExpanded = true;
        }), [$"Cycle_{DeviceQueryKey.PulseGuideSource.Key}", $"Inc_{DeviceQueryKey.MaxCalibrationAttempts.Key}"]),
        ["equipment, the mount's limits being edited"] = (Equipment(static (state, _) => state.IsEditingMountLimits = true), ["CycleLimitsEnabled"]),
        ["equipment, the mount tracks"] = (MountStatus(slewing: false), []),
        ["equipment, the mount slews"] = (MountStatus(slewing: true), []),
        // High speed's switch is on from the start.
        ["planetary, the capture panel"] = (CapturePanel(press: null), []),
        ["planetary, high speed off"] = (CapturePanel(press: "HighSpeed"), []),
        // The first telescope's picture chosen, and a button of its camera's lens held down.
        ["live session, a lens button held"] = ((renderer, content, scale) =>
        {
            var live = new LiveViewController(new FakeTimeProviderWrapper(Now) { ExternalTimePump = true },
                Microsoft.Extensions.Logging.Abstractions.NullLogger<LiveViewController>.Instance);
            live.Began(0, new TianWen.Hosting.Dto.LiveViewStateDto { Camera = "Canon EOS 6D", Running = true, CanDriveLens = true });
            live.BeginLensHold(LensFocusStep.NearSmall);
            var tab = new LiveSessionTab<RgbaImage>(renderer)
            {
                DpiScale = scale,
                FontPath = AppFace.Text,
                PreviewView = new ViewerE2E.Surface(renderer, new SignalBus()),
                LiveView = live,
            };
            var state = new LiveSessionState { Mode = LiveSessionMode.Preview };
            state.ResizePreviewArrays(2);
            state.LastCapturedImages = [LiveSessionPreviewViewerTests.Frame(), null];
            PressThenRedraw(renderer, tab, r => r is HitResult.ButtonHit { Action: "ViewerOTA0" }, () => tab.Render(state, content, new FakeTimeProviderWrapper(Now)));
            live.EndLensHold();
            return Drawn(tab);
        }, ["ViewerOTA0", "LensNearSmall"]),
        ["viewer, white balance popover with its calibration on"] = (ViewerScenario("white balance popover, calibrated"), ["ToggleColorCalibration"]),
        ["viewer, enhance popover of a planet"] = (ViewerScenario("enhance popover of a planet, sharpened"), ["WaveletToggle"]),
        ["viewer, background popover of a stretched picture"] = (ViewerScenario("background popover, stretched"), []),
        ["viewer, files with marks"] = (ViewerScenario("files with marks"), []),
    };

    // The long-named rig with its mount connected and the section open that says what the mount does.
    private static Draw MountStatus(bool slewing) => (renderer, content, scale) =>
    {
        var app = LongNamedRig();
        var mount = app.ActiveProfile?.Data?.Mount ?? throw new InvalidOperationException("the rig has a mount");
        var tab = new EquipmentTab<RgbaImage>(renderer)
        {
            DpiScale = scale,
            FontPath = AppFace.Text,
            ReachabilityOverride = uri => DeviceBase.SameDevice(uri, mount) ? EquipmentActions.DeviceReachability.Connected : EquipmentActions.DeviceReachability.Disconnected,
        };
        tab.State.ExpandedDeviceSettingsUri = $"MountStatusPane:{mount.DeviceKey}";
        tab.Render(app, content, new LiveSessionState { MountState = new MountState(5.59, -5.39, -1.2, PointingState.Normal, IsSlewing: slewing, IsTracking: true) });
        return Drawn(tab);
    };

    private static Draw CapturePanel(string? press) => (renderer, content, scale) =>
    {
        var host = new PlanetaryControlPanelTests.Host(renderer) { DpiScale = scale, FontPath = AppFace.Text };
        var (panel, capture) = (new PlanetaryControlPanel(), new NodePlanetaryCapture());
        void Paint() => host.Paint(panel, capture, PlanetaryControlPanelTests.Rig, bus: null,
            new RectF32(content.X, content.Y, PlanetaryControlPanel.BaseWidth * scale, content.Height));

        Paint();
        if (press is not null)
        {
            host.Press(press);
            renderer.Begin();
            Paint();
        }

        return Drawn(host);
    };

    // The long-named rig with a guider of the app's own, whose settings the Equipment tab offers, and one of the tab's editors open.
    private static Draw Equipment(Action<EquipmentTabState, ProfileData> open) => (renderer, content, scale) =>
    {
        var data = (LongNamedRig().ActiveProfile?.Data ?? throw new InvalidOperationException("the rig has a profile")) with { Guider = new BuiltInGuiderDevice().DeviceUri };
        var tab = new EquipmentTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
        open(tab.State, data);
        tab.Render(new GuiAppState { LocalProfileKnown = true, ActiveProfile = new Profile(Guid.NewGuid(), "Observatory east pier", data) }, content);
        return Drawn(tab);
    };

    private static Draw Session(bool running) => (renderer, content, scale) =>
    {
        var tab = new SessionTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
        tab.State.IsSessionRunning = running;
        var planner = PlannerTabLayoutTests.BuildState();
        planner.Proposals =
        [
            new ProposedObservation(new Target(18.06, -24.38, "M8, the Lagoon Nebula in Sagittarius", null)),
            new ProposedObservation(new Target(5.58, -5.39, "M42", null), SubExposure: TimeSpan.FromSeconds(120)),
        ];
        tab.Render(new GuiAppState(), planner, content, new FakeTimeProviderWrapper(Now));
        return Drawn(tab);
    };

    /// <summary>
    /// Draws a tab, presses the region <paramref name="target"/> names as a host does (down and up through the router), and
    /// draws it again on a fresh frame, so the frame judged (and painted) is the one the press opened.
    /// </summary>
    private static void PressThenRedraw(WireframeRenderer renderer, PixelWidgetBase<RgbaImage> tab, Func<HitResult, bool> target, Action render)
    {
        render();
        var region = tab.GetRegisteredRegions().First(r => target(r.Result));
        var (x, y) = (region.X + region.Width / 2f, region.Y + region.Height / 2f);
        UiRouting.Route(tab, new InputEvent.MouseDown(x, y), new InputEvent.MouseUp(x, y));
        renderer.Begin();
        render();
    }

    // A camera the node holds connected and cooled (through the tab's reachability seam, as no node is reachable here), in
    // the profile and among the discovered devices beside a focuser that is not connected.
    private static GuiAppState CooledCameraRig(EquipmentTab<RgbaImage> tab)
    {
        var camera = new Uri($"Camera://FakeDevice/FakeCamera1#{LongCamera}");
        var focuser = new Uri("Focuser://FakeDevice/FakeFocuser1#Pegasus Astro Focus Cube 3 (serial FC3-2024-000417) on COM14");
        tab.State.DiscoveredDevices = [new FakeDevice(camera), new FakeDevice(focuser)];
        tab.ReachabilityOverride = uri => DeviceBase.SameDevice(uri, camera)
            ? EquipmentActions.DeviceReachability.Connected
            : EquipmentActions.DeviceReachability.Disconnected;
        var buffer = new CameraTelemetryBuffer();
        buffer.Add(new CameraTelemetrySample(Now, -10.2, null, -10, 62, CoolerOn: true, Busy: false));
        tab.State.CameraTelemetry[camera.DeviceKey] = buffer;
        return new GuiAppState
        {
            LocalProfileKnown = true,
            ActiveProfile = new Profile(Guid.NewGuid(), "Observatory east pier",
                new ProfileData(Mount: NoneDevice.Instance.DeviceUri, Guider: NoneDevice.Instance.DeviceUri,
                    OTAs: [new OTAData("Main imaging train", 530, Camera: camera, Cover: null,
                        Focuser: focuser, FilterWheel: null, PreferOutwardFocus: null, OutwardIsPositive: null)])),
        };
    }

    private const string LongMount = "Sky-Watcher EQ6-R Pro (serial EQ6R-20230417-00981) via EQMOD on COM12";
    private const string LongCamera = "ZWO ASI2600MM Pro (serial 0123456789ABCDEF0123456789ABCDEF) on USB 3.0 hub port 4";

    internal static GuiAppState LongNamedRig()
    {
        var mount = new Uri($"Mount://FakeDevice/FakeMount1?latitude=48.2&longitude=16.3#{LongMount}");
        var camera = new Uri($"Camera://FakeDevice/FakeCamera1#{LongCamera}");
        var focuser = new Uri("Focuser://FakeDevice/FakeFocuser1#Pegasus Astro Focus Cube 3 (serial FC3-2024-000417) on COM14");
        var wheel = new Uri("FilterWheel://FakeDevice/cfw?filter1=Luminance&filter2=Red#ZWO EFW 8x1.25 inch (serial EFW8-0042) on COM15");
        return new GuiAppState
        {
            LocalProfileKnown = true,
            ActiveProfile = new Profile(Guid.NewGuid(), "Observatory east pier, Takahashi FSQ-106EDX4 and the guide scope",
                new ProfileData(Mount: mount, Guider: NoneDevice.Instance.DeviceUri,
                    OTAs: [new OTAData("Main imaging train, Takahashi FSQ-106EDX4 on the east pier", 530, Camera: camera, Cover: null,
                        Focuser: focuser, FilterWheel: wheel, PreferOutwardFocus: null, OutwardIsPositive: null)])),
        };
    }

    // The catalogue object, of those named, whose common names are longest: a panel title that has to wrap or cut.
    private static CelestialObject LongestNamed(ICelestialObjectDB db, params string[] indices)
    {
        CelestialObject? best = null;
        var bestLength = -1;
        foreach (var name in indices)
        {
            if (db.TryLookupByIndex(name, out var obj) && obj.DisplayName.Length > bestLength)
            {
                best = obj;
                bestLength = obj.DisplayName.Length;
            }
        }

        return best ?? throw new InvalidOperationException("none of the named objects is in the catalogue");
    }

    // The sky map over a catalogue, with a state put on it by the scenario. The tab is kept for the options: the map's own labels
    // are judged through what it says it placed. Static, which is safe only because the class is [Collection("UI")], whose
    // tests run one after another.
    private static SkyMapTab<RgbaImage>? _sky;

    private static Draw SkyMap(Action<SkyMapTab<RgbaImage>, PlannerState, ICelestialObjectDB> setup, Func<HitResult, bool>? press = null) => async (renderer, content, scale) =>
    {
        var db = await SharedCatalogDB.InitAsync(TestContext.Current.CancellationToken);
        var tab = new SkyMapTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text, RecordPlacedLabels = true };
        var planner = new PlannerState
        {
            ObjectDb = db,
            SiteLatitude = 45.0,
            SiteLongitude = -75.0,
            SiteTimeZone = TimeSpan.Zero,
            PlanningDate = Now,
        };
        setup(tab, planner, db);
        var clock = new FakeTimeProviderWrapper(Now);
        if (press is null)
        {
            Render();
        }
        else
        {
            PressThenRedraw(renderer, tab, press, Render);
        }
        _sky = tab;
        return tab;

        // The layer panel fades 2.5 s after it was last used, by the computer's own clock, and a busy machine takes longer than that to come
        // here. A held grip keeps it in use, so every machine draws the same panel.
        void Render()
        {
            tab.State.LayerPalette.BeginGripDrag(0f, 0f);
            tab.Render(planner, content, clock);
        }
    };

    // What a tab is opened for, which must be on screen whole at every size. A row left undrawn overlaps nothing, so
    // the overlap rules cannot see it go: the Session tab once stacked its form over the observations at a fixed
    // share of a short tab and showed their header alone.
    private static readonly Dictionary<string, string[]> MustShow = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["session"] = ["M8", "M42", "Start Session"],
        ["sky map, the Sun's goto asks"] = ["Unfiltered Sun?"],
        ["sky map, search finds nothing"] = ["Nothing", "found.", "Sh2-101."],
        ["live session, a prompt asks"] = ["Manual flat panel", "Skip", "Continue"],
        ["live session, observing"] = ["Observing", "40s left", "Downloading #24\u2026", "Abort"],
        ["live session, focused"] = ["Calibrating Guider", "40s left", "Downloading #24\u2026", "Abort"],
        ["live session, the quit asks"] = ["Quit TianWen", "Escape: stay", "Stop the rig and quit", "Leave the rig running"],
        ["live session, the quit asks with a camera to warm up"] = ["Quit TianWen", "Escape: stay", "Warm up and disconnect"],
        ["live session, control is asked for"] = [ControlRequestQuestion.Title, "Escape: answer later, on the Home card", "Later", "Decline"],
        ["equipment, a profile switch is refused"] = ["Cannot switch profile", "OK"],
        ["live session, a wrong code was typed"] = [ControlRequestQuestion.Title, "Later", "Decline"],
        ["live session, the second code is shown"] = [ControlRequestQuestion.Title, "814 207", "Close"],
        ["home, this window asks for control"] = ["Cancel"],
        ["home, this window wants the second code"] = ["Cancel"],
        ["equipment, the mount tracks"] = ["Tracking"],
        ["equipment, the mount slews"] = ["Slewing"],
    };

    /// <summary>
    /// The Session form at its floor: the tab drawn exactly as wide as the form, the rule and the panel's least
    /// need side by side, which no width of the sweep happens to be. There the form has what it measured and no
    /// more, so a measure that leaves the scrollbar's column out (the bare tree, before DIR.Lib 11.66 counted it
    /// in a scrolled stack's measure) cuts the widest row by one bar.
    /// </summary>
    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    public void TheSessionFormIsWholeWhereItHasOnlyItsFloor(float scale)
    {
        var planner = PlannerTabLayoutTests.BuildState();
        planner.Proposals = [new ProposedObservation(new Target(5.58, -5.39, "M42", null))];

        float floor;
        using (var wide = new WireframeRenderer(2400, 900))
        {
            var probe = new SessionTab<RgbaImage>(wide) { DpiScale = scale, FontPath = AppFace.Text };
            wide.Begin();
            probe.Render(new GuiAppState(), planner, new RectF32(0, 0, 2400, 900), new FakeTimeProviderWrapper(Now));
            floor = probe.SideBySideLeastWidth;
        }

        floor.ShouldBeGreaterThan(300f);
        var width = (uint)MathF.Ceiling(floor * scale);
        var pictures = Environment.GetEnvironmentVariable(PicturesEnvVar) is { Length: > 0 } folder
            ? Directory.CreateDirectory(folder).FullName
            : null;
        using var renderer = new WireframeRenderer(width, 900, paint: pictures is not null);
        var tab = new SessionTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
        renderer.Begin();
        tab.Render(new GuiAppState(), planner, new RectF32(0, 0, width, 900), new FakeTimeProviderWrapper(Now));
        if (pictures is not null)
        {
            File.WriteAllBytes(Path.Combine(pictures, $"session-at-its-floor_{width}x900_{scale:0.0}.png"),
                PngWriter.Encode(renderer.Surface.Pixels, (int)width, 900));
        }

        var frame = renderer.Frame;
        string.Join("; ", Wireframe.Check(frame).Select(f => f.Message)).ShouldBeEmpty();
        // Side by side, not stacked: the panel's button is beside the form, not under it.
        var start = frame.Texts.First(t => t.Text.Contains("Start Session", StringComparison.Ordinal));
        start.Ink.X.ShouldBeGreaterThan(width / 2f);

        // Read from where the engine ARRANGED the form, not from what the tab measured: the form overflows this
        // height, so a bar's column was reserved, and no control in a row reaches into it.
        var (viewport, content) = tab.FormArea;
        content.Width.ShouldBeLessThan(viewport.Width, "the form does not overflow here, so no scrollbar was reserved and the test shows nothing");
        // A row is itself a region as wide as the form; the controls in it (a stepper's buttons, a toggle) are not.
        var rightmost = frame.Regions
            .Where(r => r.Rect.X < viewport.X + viewport.Width && r.Rect.Width < viewport.Width / 2f)
            .Max(r => r.Rect.X + r.Rect.Width);
        rightmost.ShouldBeLessThanOrEqualTo(content.X + content.Width + 1f,
            $"a form control reaches {rightmost:0.#} px; the form's content ends at {content.X + content.Width:0.#} px and its scrollbar takes the rest up to {viewport.X + viewport.Width:0.#} px");
    }

    private static IEnumerable<string> NotShownWhole(WireframeFrame frame, string[] shown)
        => shown
            .Where(part => !frame.Texts.Any(t => t.Text.Contains(part, StringComparison.Ordinal)
                && t.Visible.Width > 0f && t.Visible.Height >= t.Ink.Height - 0.5f))
            .Select(part => $"no text holding \"{part}\" is shown whole");

    private static Draw PlannerHover(Func<RectF32, PlannerState, WireframeFrame, (float X, float Y)> pointer) => (renderer, content, scale) =>
    {
        var tab = new PlannerTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
        var state = PlannerNight.Build();
        var time = new FakeTimeProviderWrapper(PlannerNight.Now);
        tab.Render(state, content, time);
        var at = pointer(tab.ChartRect, state, renderer.Frame);
        renderer.Begin();
        tab.Render(state, content, time, at);
        return Drawn(tab);
    };

    // A rig this window is pairing with (#2981): its card stands alone, with the first code and the field for the second.
    private static Draw PairingHome(ControlAskState step) => (renderer, content, scale) =>
    {
        // With a bus, as the window has one: without it the card offers no Cancel.
        var tab = new HomeTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text, Bus = new SignalBus() };
        var ask = new ControlAsk(step, null, "482 915", step == ControlAskState.AwaitingSecondCode ? 2 : null, "OBSERVATORY-PC (192.168.100.179)");
        var sharing = new RigSharing(false, ask, null, RequestCode: null, SecondCode: new PairingCodeField());
        ImmutableArray<RigCard> cards =
        [
            HomeTabLayoutTests.Card("This computer", running: true, hfd: 2.41),
            HomeTabLayoutTests.Card("Observatory on the hill, east pier") with { Sharing = sharing, BindingId = Guid.Empty },
        ];
        tab.Render(new GuiAppState { HomeCards = cards }, content, Now);
        return Drawn(tab);
    };

    private static Draw Asked(string question) => (renderer, _, scale) =>
    {
        return Drawn(QuestionCardTests.Ask(question, renderer, scale).Tab);
    };

    private static Draw SidePanel(string name) => (renderer, content, scale) =>
    {
        var tab = new LiveSessionTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
        tab.Render(LiveSessionSentencesTests.Panel(name).State, content, new FakeTimeProviderWrapper(Now));
        return Drawn(tab);
    };

    private static LiveSessionState RunningSession() => new LiveSessionState
    {
        IsRunning = true,
        Phase = SessionPhase.Observing,
        LastGuideStats = GuideStats.FromRms(0.62, 0.41, 0.46, 1.2, 1.4),
    };

    // What the map draws lies where the sky puts it: a constellation's name runs off the edge, a grid label sits
    // under the layer palette, and none of that is a layout. The map is drawn first, so everything before the
    // first control that is not of the map is the map, and the rules are asked of the chrome after it.
    // Of the map's own text, one kind is judged: a catalogue label the overlay engine placed WITH collision avoidance
    // (OverlayEngine.PlaceLabels), whose promise is that no two overlap and none lies under what is drawn after it. The
    // map's own placer is the best-effort one (PlaceLabelsBestEffort: Stellarium-style, overlaps accepted by design, and a
    // label under a panel is covered, not cut), so those stay out, as do the planet, comet and constellation names, the grid
    // numbers and everything a GPU pipeline draws, which this renderer does not see. SkyMapTab.PlacedMapLabels says which
    // placer put each label where. Today the atlas places every label best-effort, so no swept frame holds a Collision entry
    // and the judgement is mechanism-only until a painter records one; TheCollisionPlacedLabelJudgementBites drives it.
    private static WireframeOptions SkyChromeOnly(WireframeFrame frame)
        => SkyChromeOnly(frame, _sky?.PlacedMapLabels ?? []);

    private static WireframeOptions SkyChromeOnly(WireframeFrame frame, IReadOnlyList<SkyMapTab<RgbaImage>.PlacedMapLabel> placed,
        bool panelMayCoverTheBar = false)
    {
        static bool OfTheMap(WireframeRegion r)
            => r.Result is HitResult.ButtonHit { Action: var action }
                && (action.StartsWith("SkyMapPlanetLabel", StringComparison.Ordinal)
                    || action.StartsWith("SkyMapObjectLabel", StringComparison.Ordinal));

        var collisionPlaced = placed
            .Where(l => l.Placement == SkyMapTab<RgbaImage>.LabelPlacement.Collision)
            .Select(l => l.Box).ToArray() ?? [];
        bool InCollisionLabel(WireframeText t)
        {
            var cx = t.Ink.X + t.Ink.Width / 2f;
            var cy = t.Ink.Y + t.Ink.Height / 2f;
            return collisionPlaced.Any(b => cx >= b.X && cx <= b.X + b.Width && cy >= b.Y && cy <= b.Y + b.Height);
        }

        var chromeFrom = frame.Regions.Where(r => !OfTheMap(r)).Select(r => r.Order).DefaultIfEmpty(int.MaxValue).Min();
        return new WireframeOptions
        {
            IgnoreText = t => t.Order < chromeFrom && !InCollisionLabel(t),
            IgnoreRegion = r => OfTheMap(r) || (panelMayCoverTheBar && r.Result is HitResult.ButtonHit { Action: "InfoPanelBackground" }),
        };
    }

    [Theory(Timeout = 120_000)]
    [MemberData(nameof(Tabs))]
    public async Task NothingOverlapsAtAnyWindowSize(string tab)
    {
        var report = await Sweep(tab, (width, height, _) => (width, height), Scenarios[tab],
            frame => tab.StartsWith("sky map", StringComparison.Ordinal)
                ? SkyChromeOnly(frame, _sky?.PlacedMapLabels ?? [], panelMayCoverTheBar: PanelTallerThanTheShortestMap.Contains(tab))
                : tab.StartsWith(PlannerNightScene, StringComparison.Ordinal) ? new WireframeOptions { IgnoreRegion = IsHandoffGrip }
                : null,
            MustShow.TryGetValue(tab, out var shown) ? shown : null, TestContext.Current.CancellationToken);
        report.ShouldBeEmpty();

        // A handoff's grip is a band as tall as the plot: what stands in the plot lies under it, and two handoffs a quarter of an hour apart share one.
        static bool IsHandoffGrip(WireframeRegion r) => r.Result is HitResult.ButtonHit { Action: PlannerSliderInteraction.DividerRegion };
    }

    private const string OfTheChrome = "window chrome, ", OfTheNotifications = "notifications, ", OfTheViewer = "viewer, ";

    /// <summary>
    /// Every frame the sweeps draw, by the name their reports use: the tabs, the window's chrome, the notifications and the viewer's chrome, and the states that are
    /// drawn for their colours alone.
    /// </summary>
    public static TheoryData<string> Frames =>
        [.. Scenarios.Keys, .. Dressed.Keys, .. ChromeStateNames.Select(static s => OfTheChrome + s), .. NotificationStateNames.Select(static s => OfTheNotifications + s),
         .. ViewerStateNames.Select(static s => OfTheViewer + s)];

    private static Draw DrawOf(string frame)
        => Scenarios.TryGetValue(frame, out var tab) ? tab
            : Dressed.TryGetValue(frame, out var dressed) ? dressed.Draw
            : frame.StartsWith(OfTheChrome, StringComparison.Ordinal) ? ChromeScenario(frame[OfTheChrome.Length..])
            : frame.StartsWith(OfTheNotifications, StringComparison.Ordinal) ? NotificationScenario(frame[OfTheNotifications.Length..])
            : ViewerScenario(frame[OfTheViewer.Length..]);

    /// <summary>The room a frame is drawn in on a surface of a size: the window's chrome is asked for by the content it leaves.</summary>
    private static RectF32 ContentOf(string frame, uint width, uint height)
        => frame.StartsWith(OfTheChrome, StringComparison.Ordinal) ? new RectF32(0, 0, width - 52, height - 28) : new RectF32(0, 0, width, height);

    /// <summary>
    /// Every word a tab writes is read on what it stands on, in each theme: at <see cref="GuiTheme.WordContrast"/>, the floor
    /// <c>GuiThemeTests</c> asks of the palette's own pairs without seeing which pair a tab draws, and at 3:1 in a control that says it takes
    /// no press.
    /// </summary>
    /// <remarks>
    /// Judged on the pixels behind the word just before it is drawn, so a translucent panel or a chart's band counts as the eye gets it, and a
    /// word over two fills is read on both.
    /// </remarks>
    [Theory(Timeout = 120_000)]
    [MemberData(nameof(Frames))]
    public async Task EveryWordIsReadOnWhatItStandsOn(string tab)
    {
        const uint Width = 1280, Height = 900;
        var ofTheSky = tab.StartsWith("sky map", StringComparison.Ordinal);
        var ofTheRail = tab.StartsWith(OfTheChrome, StringComparison.Ordinal);
        var unread = new StringBuilder();
        try
        {
            foreach (var theme in new[] { UiThemeState.Light, UiThemeState.Dark, UiThemeState.Night })
            {
                TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
                GuiTheme.Apply(theme, true);
                using var renderer = new InkedRenderer(Width, Height);
                renderer.Begin();
                await DrawOf(tab)(renderer, ContentOf(tab, Width, Height), 1f);

                var frame = renderer.Frame;
                var ofTheMap = ofTheSky ? SkyChromeOnly(frame).IgnoreText : null;
                // The layer panel greys a layer that cannot be shown (the Milky Way's picture is not there, on this surface) without declaring it.
                HashSet<string> greyed = ofTheSky && _sky is { State: var sky }
                    ? [.. SkyMapLayers.All.Where(l => !l.Available(sky)).SelectMany(l => new[] { l.Label, l.KeyLabel })]
                    : [];
                // A state drawn for the sake of a word says it, or that word is read nowhere.
                foreach (var must in MustShow.TryGetValue(tab, out var said) && Dressed.ContainsKey(tab) ? said : [])
                {
                    frame.Texts.ShouldContain(t => t.Text == must && t.Visible.Width > 0f && t.Visible.Height > 0f, $"{tab}, {theme}");
                }

                var seen = new HashSet<(RGBAColor32, RGBAColor32)>();
                foreach (var word in renderer.Words())
                {
                    var text = word.Text;
                    if (text.Visible.Width <= 0f || text.Visible.Height <= 0f || ofTheMap?.Invoke(text) == true
                        // A locked tab's sign on the rail is fainter than any word on purpose (GuiWindowChrome.LockedIcon says why).
                        || (ofTheRail && word.Ink == GuiTheme.Palette.SeparatorStrong)
                        // Something opaque was painted over it since.
                        || frame.Fills.Any(f => f.Order > text.Order && HoldsTheMiddleOf(f.Rect, text.Visible)))
                    {
                        continue;
                    }

                    var takesNoPress = renderer.Disabled.Any(d => HoldsTheMiddleOf(d, text.Visible)) || greyed.Contains(text.Text);
                    var floor = takesNoPress ? GuiTheme.MarkContrast : GuiTheme.WordContrast;
                    foreach (var ground in word.Grounds())
                    {
                        var ratio = RGBAColor32.ContrastRatio(word.InkOn(ground), ground);
                        if (ratio < floor && seen.Add((word.Ink, ground)))
                        {
                            unread.AppendLine($"{theme}: \"{text.Text}\" in {Hex(word.Ink)} on {Hex(ground)} is {ratio:F2}:1, not {floor:F2}:1");
                        }
                    }
                }
            }
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, true);
        }

        unread.ToString().ShouldBeEmpty(tab);

        static bool HoldsTheMiddleOf(RectF32 outer, RectF32 word)
        {
            var (x, y) = (word.X + word.Width / 2f, word.Y + word.Height / 2f);
            return x >= outer.X && x < outer.X + outer.Width && y >= outer.Y && y < outer.Y + outer.Height;
        }
    }

    private static string Hex(RGBAColor32 c) => $"#{c.Red:x2}{c.Green:x2}{c.Blue:x2}{(c.Alpha == 0xff ? "" : $"{c.Alpha:x2}")}";

    /// <summary>
    /// The controls of a frame that stand and light as one of Night's looks with an edge (<see cref="GuiTheme.Chosen"/>, <see cref="GuiTheme.ValueButtonOr"/>) and
    /// have no such edge round them; none by day, when no look has one. One written in another ink is a button flat on its ground, as the arrows beside the status
    /// bar's date are.
    /// </summary>
    private static IEnumerable<string> WithoutTheirEdge(IPixelWidget widget)
    {
        var nodes = new List<Layout.ArrangedNode<float>>();
        widget.CollectPaintedNodes(nodes);
        foreach (var look in new[] { GuiTheme.Chosen, GuiTheme.ValueButtonOr(GuiTheme.Chosen) })
        {
            if (look.Edge is not { } edge)
            {
                continue;
            }

            var edged = nodes.Where(n => n.Node.BorderStyle is { Width: > 0f } border && border.Color == edge).Select(static n => n.Bounds).ToHashSet();
            for (var i = 0; i < nodes.Count; i++)
            {
                var control = nodes[i];
                if (control.Node.Background != look.Fill || control.Node.HoverBackground != look.Lit || edged.Contains(control.Bounds))
                {
                    continue;
                }

                // Its own words or mark, and those of the nodes inside it, which follow it in the order of painting.
                List<RGBAColor32> inks = [.. nodes.Skip(i).TakeWhile((n, place) => place == 0 || n.Depth > control.Depth)
                    .Select(static n => (n.Node as Layout.Node.Leaf)?.Content switch
                    {
                        Layout.Content.Text words => words.Color,
                        Layout.Content.Icon mark => mark.Color,
                        _ => (RGBAColor32?)null,
                    }).OfType<RGBAColor32>()];
                if (inks.Count == 0 || inks.Contains(look.Ink))
                {
                    yield return $"{control.Node.Hit} stands on {Hex(look.Fill)}";
                }
            }
        }
    }

    /// <summary>Whether a control a frame painted has round it the edge of one of Night's looks (<see cref="GuiTheme.Chosen"/>, <see cref="GuiTheme.ValueButtonOr"/>), or lies in a row that has it.</summary>
    private static bool HasAnEdge(IPixelWidget widget, Func<HitResult, bool> control)
    {
        var nodes = new List<Layout.ArrangedNode<float>>();
        widget.CollectPaintedNodes(nodes);
        var (chosen, value) = (GuiTheme.Chosen.Edge, GuiTheme.ValueButtonOr(GuiTheme.Chosen).Edge);
        return nodes.Where(n => n.Node.Hit is { } hit && control(hit)).Any(n => nodes.Any(e => e.Node.BorderStyle is { Width: > 0f } border && (border.Color == chosen || border.Color == value)
            && e.Bounds.X <= n.Bounds.X && e.Bounds.Y <= n.Bounds.Y
            && e.Bounds.X + e.Bounds.Width >= n.Bounds.X + n.Bounds.Width && e.Bounds.Y + e.Bounds.Height >= n.Bounds.Y + n.Bounds.Height));
    }

    /// <summary>
    /// The slot being filled and the device that is in it have an edge at night, where their rows are as dark as a heading. Neither row lights under the pointer,
    /// which is what <see cref="WhatStandsOnAControlIsReadWhenItIsLit"/> knows a control by.
    /// </summary>
    [Fact]
    public async Task TheSlotBeingFilledAndItsDeviceHaveAnEdgeAtNight()
    {
        try
        {
            GuiTheme.Apply(UiThemeState.Night, true);
            using var renderer = new WireframeRenderer(1280, 900);
            renderer.Begin();
            var tab = await Scenarios["equipment, a slot being assigned"](renderer, new RectF32(0, 0, 1280, 900), 1f);

            HasAnEdge(tab, static hit => hit is HitResult.SlotHit<AssignTarget> { Slot: AssignTarget.OTALevel { OtaIndex: 0, Field: "Camera" } }).ShouldBeTrue("the slot's row");
            HasAnEdge(tab, static hit => hit is HitResult.SlotHit<AssignTarget> { Slot: AssignTarget.OTALevel { OtaIndex: 0, Field: "Focuser" } }).ShouldBeFalse("the next slot's");
            HasAnEdge(tab, static hit => hit is HitResult.ListItemHit { ListId: "DeviceName", Index: 0 }).ShouldBeTrue("the row of the camera that is in it");
            HasAnEdge(tab, static hit => hit is HitResult.ListItemHit { ListId: "DeviceName", Index: 1 }).ShouldBeFalse("the row of the focuser");
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, true);
        }
    }

    /// <summary>
    /// The dials of the Tone and the Background popover and of the wavelets are told apart by a hue for each group by day. At night, which spends
    /// no blue, they are the accent, and the dim ink where the sharpening is off. Read off the dials, not off the frame's pixels: the toolbar's
    /// swatches keep their blue there (#2858).
    /// </summary>
    [Theory]
    [InlineData(UiThemeState.Light)]
    [InlineData(UiThemeState.Dark)]
    [InlineData(UiThemeState.Night)]
    public async Task ADialsHueIsForTheDay(UiThemeState theme)
    {
        try
        {
            GuiTheme.Apply(theme, true);
            var tone = await Fills("tone popover");
            var background = await Fills("background popover, stretched");
            var on = (await Fills("enhance popover of a planet, sharpened")).ShouldHaveSingleItem();
            var off = (await Fills("enhance popover of a planet")).ShouldHaveSingleItem();
            if (theme is UiThemeState.Night)
            {
                tone.ShouldBe([GuiTheme.Palette.Accent]);
                background.ShouldBe([GuiTheme.Palette.Accent]);
                (on, off).ShouldBe((GuiTheme.Palette.Accent, GuiTheme.Palette.DimText));
            }
            else
            {
                tone.Length.ShouldBeGreaterThan(2);
                background.Length.ShouldBe(2, "the strength and the sky level");
                new[] { on, off, GuiTheme.Palette.Accent }.ShouldBeUnique();
            }
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, true);
        }

        static async Task<RGBAColor32[]> Fills(string popover)
        {
            using var renderer = new WireframeRenderer(1280, 900);
            renderer.Begin();
            var nodes = new List<Layout.ArrangedNode<float>>();
            (await ViewerScenario(popover)(renderer, new RectF32(0, 0, 1280, 900), 1f)).CollectPaintedNodes(nodes);
            return [.. nodes.Select(static n => (n.Node as Layout.Node.Leaf)?.Content).OfType<Layout.Content.Slider>().Select(static dial => dial.FillColor).Distinct()];
        }
    }

    /// <summary>
    /// What stands on a control is read while the pointer lights it as well, and its marks as much as its words: a mark at 3:1, on the resting fill and the lit one.
    /// </summary>
    /// <remarks>
    /// Read off the nodes the frame painted, so nothing has to be pointed at. <see cref="EveryWordIsReadOnWhatItStandsOn"/> sees neither: no pointer is in its
    /// frames, and a mark is drawn as a shape. At night what is chosen, and a button that shows a value, stand on a dark fill that says nothing alone, so their edges are
    /// asked for here too.
    /// </remarks>
    [Theory(Timeout = 120_000)]
    [MemberData(nameof(Frames))]
    public async Task WhatStandsOnAControlIsReadWhenItIsLit(string tab)
    {
        const uint Width = 1280, Height = 900;
        var unread = new StringBuilder();
        try
        {
            foreach (var theme in new[] { UiThemeState.Light, UiThemeState.Dark, UiThemeState.Night })
            {
                TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
                GuiTheme.Apply(theme, true);
                using var renderer = new WireframeRenderer(Width, Height);
                renderer.Begin();
                var widget = await DrawOf(tab)(renderer, ContentOf(tab, Width, Height), 1f);

                var seen = new HashSet<(RGBAColor32, RGBAColor32)>();
                foreach (var (what, ink, fill, lit, isMark, takesNoPress) in Inked(widget))
                {
                    // A locked tab's sign on the rail is fainter than any word on purpose (GuiWindowChrome.LockedIcon says why).
                    if (tab.StartsWith(OfTheChrome, StringComparison.Ordinal) && ink == GuiTheme.Palette.SeparatorStrong)
                    {
                        continue;
                    }

                    // The words of DIR.Lib's segmented control that are not chosen: it states that it does not hold them to the floor on the pill that
                    // lights under them (Segmented.cs), and they are 4.3:1 there in Dark.
                    var ofASegment = lit && ink == GuiTheme.Palette.DimText && fill == GuiTheme.Palette.Separator;
                    var least = isMark || takesNoPress || ofASegment ? GuiTheme.MarkContrast : GuiTheme.WordContrast;
                    var ratio = RGBAColor32.ContrastRatio(ink, fill);
                    if (ratio < least && seen.Add((ink, fill)))
                    {
                        unread.AppendLine($"{theme}: {what} in {Hex(ink)} on {Hex(fill)}{(lit ? " under the pointer" : "")} is {ratio:F2}:1, not {least:F2}:1");
                    }
                }

                foreach (var bare in WithoutTheirEdge(widget))
                {
                    unread.AppendLine($"{theme}: {bare} and has not the edge that goes with it");
                }

                if (theme is UiThemeState.Night && Dressed.TryGetValue(tab, out var state))
                {
                    foreach (var button in state.Edged.Where(name => !HasAnEdge(widget, hit => hit is HitResult.ButtonHit { Action: var action } && action == name)))
                    {
                        unread.AppendLine($"{theme}: no {button} with an edge round it is on show");
                    }
                }
            }
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, true);
        }

        unread.ToString().ShouldBeEmpty(tab);
    }

    /// <summary>The words and marks a widget painted, each with the fills it is seen on: those of the nearest node round it that has one, its own among them.</summary>
    /// <remarks>What stands on no declared fill, or on one that lets through what is behind it, is left out.</remarks>
    private static IEnumerable<(string What, RGBAColor32 Ink, RGBAColor32 Fill, bool Lit, bool IsMark, bool TakesNoPress)> Inked(IPixelWidget widget)
    {
        var nodes = new List<Layout.ArrangedNode<float>>();
        widget.CollectPaintedNodes(nodes);
        var round = new Stack<(int Depth, RGBAColor32? Fill, RGBAColor32? Lit)>();
        foreach (var arranged in nodes)
        {
            while (round.TryPeek(out var before) && before.Depth >= arranged.Depth)
            {
                round.Pop();
            }

            var node = arranged.Node;
            var (_, rest, lit) = round.TryPeek(out var outer) ? outer : (0, null, null);
            if (node.Background is { } own)
            {
                // Its own fill covers the one that lights round it.
                (rest, lit) = (own, null);
            }

            if (!arranged.IsDisabled && (node.HoverBackground ?? node.HitHoverBackground) is { } hovered)
            {
                lit = hovered;
            }

            round.Push((arranged.Depth, rest, lit));
            if (node is Layout.Node.Leaf { Content: var content } && content switch
                {
                    Layout.Content.Text { Value: var words, Color: var ink } when !string.IsNullOrWhiteSpace(words) => ($"\"{words}\"", ink, IsMark: false),
                    Layout.Content.Icon icon => ($"the {icon.Kind} mark", icon.Color, IsMark: true),
                    _ => ((string, RGBAColor32, bool IsMark)?)null,
                } is { } inked)
            {
                foreach (var (fill, isLit) in new[] { (rest, false), (lit, true) })
                {
                    if (fill is { Alpha: 0xff } opaque && inked.Item2.Alpha == 0xff)
                    {
                        yield return (inked.Item1, inked.Item2, opaque, isLit, inked.IsMark, arranged.IsDisabled);
                    }
                }
            }
        }
    }

    /// <summary>
    /// No screen spends blue in the night theme: <c>GuiThemeTests</c> asks that of the palette, and a screen can still paint a colour of its own, as the atlas, the
    /// planner's chart and the viewer did. Two things do by the owner's choice (docs/plans/colour-theme.md) and are left out: the three dials of the white balance, where
    /// the hue is what the dial is, and the guide graph's two traces, which the guider's tab writes their two numbers in. What this surface does not draw is asked
    /// elsewhere: the atlas's stars and Milky Way are the GPU's (<c>SkyMapNightGpuTests</c>), so are the histogram and what lies over a picture
    /// (<c>ViewerNightGpuTests</c>), and the glyphs that take a face of their own are <c>AltitudeChartNightTests</c>' and <c>NightGlyphTintCaptureTests</c>'.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [MemberData(nameof(Frames))]
    public async Task NoScreenSpendsBlueAtNight(string tab)
    {
        try
        {
            GuiTheme.Apply(UiThemeState.Night, true);
            using var renderer = new InkedRenderer(1280, 900);
            renderer.Begin();
            var widget = await DrawOf(tab)(renderer, ContentOf(tab, 1280, 900), 1f);
            RectF32[] byChoice = widget is SweepViewer viewer
                ? [.. viewer.GetRegisteredRegions().Where(region => region.Result is HitResult.SliderStateHit { State: var dial }
                    && Enumerable.Range(0, 3).Any(channel => ReferenceEquals(dial, viewer.WhiteBalanceSliderState(channel))))
                    // A pixel more either side: the track is painted from the pixel its left edge lies in.
                    .Select(static region => new RectF32(region.X - 1f, region.Y, region.Width + 2f, region.Height))]
                : [.. renderer.Words().Where(static word => word.Ink == GuideGraphRenderer.RaColor || word.Ink == GuideGraphRenderer.DecColor).Select(static word => word.Text.Visible)];

            var pixels = renderer.Surface.Pixels;
            var blue = new Dictionary<string, (int Count, int X, int Y)>();
            for (var at = 0; at < pixels.Length; at += 4)
            {
                if (pixels[at + 2] > 0 && !byChoice.Any(place => place.Contains(at / 4 % 1280 + 0.5f, at / 4 / 1280 + 0.5f)))
                {
                    var color = $"#{pixels[at]:x2}{pixels[at + 1]:x2}{pixels[at + 2]:x2}";
                    var first = blue.GetValueOrDefault(color, (0, at / 4 % 1280, at / 4 / 1280));
                    blue[color] = first with { Item1 = first.Item1 + 1 };
                }
            }
            string.Join(", ", blue.OrderByDescending(static b => b.Value.Count).Take(8).Select(static b => $"{b.Key} {b.Value.Count} times, first at {b.Value.X},{b.Value.Y}"))
                .ShouldBeEmpty();
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, true);
        }
    }

    /// <summary>A word as it was drawn: its place, its ink, and the pixels of its box before it.</summary>
    /// <param name="Box">The part of its box that lies on the surface, which <paramref name="Behind"/> holds row by row, four bytes a pixel.</param>
    private readonly record struct InkedWord(WireframeText Text, RGBAColor32 Ink, RectInt Box, byte[] Behind)
    {
        /// <summary>The colours the word stands on: each that makes up a tenth of what is behind it, or the commonest where none does.</summary>
        public IEnumerable<RGBAColor32> Grounds()
        {
            var counts = new Dictionary<RGBAColor32, int>();
            var (left, top) = (Math.Max((int)Text.Visible.X, Box.UpperLeft.X), Math.Max((int)Text.Visible.Y, Box.UpperLeft.Y));
            var right = Math.Min((int)MathF.Ceiling(Text.Visible.X + Text.Visible.Width), Box.LowerRight.X);
            var bottom = Math.Min((int)MathF.Ceiling(Text.Visible.Y + Text.Visible.Height), Box.LowerRight.Y);
            for (var y = top; y < bottom; y++)
            {
                for (var x = left; x < right; x++)
                {
                    var at = ((y - Box.UpperLeft.Y) * Box.Width + (x - Box.UpperLeft.X)) * 4;
                    var pixel = new RGBAColor32(Behind[at], Behind[at + 1], Behind[at + 2], 0xff);
                    counts[pixel] = counts.GetValueOrDefault(pixel) + 1;
                }
            }

            var all = counts.Values.Sum();
            var grounds = counts.Where(c => c.Value * 10 >= all).Select(c => c.Key).ToArray();
            return grounds is [] && all > 0 ? [counts.MaxBy(c => c.Value).Key] : grounds;
        }

        /// <summary>The ink as it lands on <paramref name="ground"/>, which shows through a translucent one.</summary>
        public RGBAColor32 InkOn(RGBAColor32 ground) => RGBAColor32.Mix(ground, Ink with { Alpha = 0xff }, Ink.Alpha / 255f);
    }

    /// <summary>A wireframe that is painted as well, and keeps of each of its texts the ink and what was behind it.</summary>
    private sealed class InkedRenderer(uint width, uint height) : WireframeRenderer(width, height, paint: true)
    {
        private readonly List<(RGBAColor32 Ink, RectInt Box, byte[] Behind)> _drawn = [];
        private readonly List<RectF32> _disabled = [];

        /// <summary>Where a control said it takes no press.</summary>
        public IReadOnlyList<RectF32> Disabled => _disabled;

        /// <summary>The frame's words. A scenario that draws twice begins the frame again, so the texts are those of the last inks.</summary>
        public IEnumerable<InkedWord> Words()
        {
            var texts = Frame.Texts;
            return texts.Zip(_drawn.Skip(_drawn.Count - texts.Length), (text, drawn) => new InkedWord(text, drawn.Ink, drawn.Box, drawn.Behind));
        }

        public override void NoteRegion(in ClickableRegion region)
        {
            if (region.IsDisabled)
            {
                _disabled.Add(new RectF32(region.X, region.Y, region.Width, region.Height));
            }
            base.NoteRegion(region);
        }

        public override void DrawText(ReadOnlySpan<char> text, string fontFamily, float fontSize, RGBAColor32 fontColor,
            in RectInt layout, TextAlign horizAlignment = TextAlign.Center, TextAlign vertAlignment = TextAlign.Near)
        {
            // The wireframe records a text for each line that is not blank, and none for a transparent one.
            if (fontColor.Alpha > 0 && !text.IsWhiteSpace())
            {
                var (box, behind) = Behind(layout);
                foreach (var line in text.Split('\n'))
                {
                    if (!text[line].IsWhiteSpace())
                    {
                        _drawn.Add((fontColor, box, behind));
                    }
                }
            }
            base.DrawText(text, fontFamily, fontSize, fontColor, layout, horizAlignment, vertAlignment);
        }

        private (RectInt Box, byte[] Pixels) Behind(in RectInt layout)
        {
            var box = layout.Normalized();
            var (left, top) = (Math.Clamp(box.UpperLeft.X, 0, Surface.Width), Math.Clamp(box.UpperLeft.Y, 0, Surface.Height));
            var (right, bottom) = (Math.Clamp(box.LowerRight.X, left, Surface.Width), Math.Clamp(box.LowerRight.Y, top, Surface.Height));
            var row = (right - left) * 4;
            var pixels = new byte[row * (bottom - top)];
            for (var y = top; y < bottom; y++)
            {
                Surface.Pixels.AsSpan((y * Surface.Width + left) * 4, row).CopyTo(pixels.AsSpan((y - top) * row));
            }
            return (new RectInt(new PointInt(right, bottom), new PointInt(left, top)), pixels);
        }
    }

    // A solar-system body's info panel (the Sun's) is a couple of units taller than the map's content at the shortest
    // window and 1.5 (325 against 323). There SkyMapTab's documented clamp keeps the object's name and gives up the panel's
    // bottom, so the panel's backdrop region lies over the map's bottom bar; the scenario sweeps the question in the
    // button row, which the clamp does not touch, so only that backdrop is let through.
    private static readonly HashSet<string> PanelTallerThanTheShortestMap = new(StringComparer.Ordinal) { "sky map, the Sun's goto asks" };

    // One sweep of a scenario over every scale, height and width. The surface is the size the scenario asks for from the
    // swept content size (a tab's is the content; the window chrome's is the content plus the sidebar and the top bar).
    // It ends at a test's timeout: left to run on, it would hold the theme of the tests after it.
    private static async Task<string> Sweep(string name,
        Func<uint, uint, float, (uint Width, uint Height)> surface, Draw draw,
        Func<WireframeFrame, WireframeOptions?> options, string[]? shown, CancellationToken ct)
    {
        // Set to a folder, every frame is also painted and saved there, to look at what a finding names.
        var pictures = Environment.GetEnvironmentVariable(PicturesEnvVar) is { Length: > 0 } folder
            ? Directory.CreateDirectory(folder).FullName
            : null;
        var report = new StringBuilder();
        // Names a palette (Light, Dark or Night) the pictures are painted in; Dark when unset.
        var theme = Environment.GetEnvironmentVariable(ThemeEnvVar) is { Length: > 0 } t
            && Enum.TryParse<UiThemeState>(t, true, out var picked) ? picked : UiThemeState.Dark;
        GuiTheme.Apply(theme, true);
        try
        {
            foreach (var scale in Scales)
            {
                foreach (var height in Heights)
                {
                    foreach (var width in Widths)
                    {
                        ct.ThrowIfCancellationRequested();
                        var (surfaceW, surfaceH) = surface(width, height, scale);
                        using var renderer = new WireframeRenderer(surfaceW, surfaceH, paint: pictures is not null);
                        renderer.Begin();
                        await draw(renderer, new RectF32(0, 0, width, height), scale);
                        if (pictures is not null)
                        {
                            var file = $"{name.Replace(' ', '-').Replace(',', '_')}_{width}x{height}_{scale:0.0}.png";
                            await File.WriteAllBytesAsync(Path.Combine(pictures, file),
                                PngWriter.Encode(renderer.Surface.Pixels, (int)surfaceW, (int)surfaceH), ct);
                        }

                        var frame = renderer.Frame;
                        (frame.Texts.Length + frame.Regions.Length).ShouldBeGreaterThan(0, $"{name} drew nothing at {width}x{height}");
                        var findings = Wireframe.Check(frame, options(frame))
                            .Select(f => f.Message)
                            .Concat(shown is not null ? NotShownWhole(frame, shown) : [])
                            .ToArray();
                        if (findings.Length > 0)
                        {
                            report.Append($"{name} at {width}x{height}, scale {scale:0.0}:\n  ")
                                .Append(string.Join("\n  ", findings)).Append('\n');
                        }
                    }
                }
            }
        }
        finally
        {
            GuiTheme.Apply(UiThemeState.Dark, true);
        }

        return report.ToString();
    }

    // The window chrome's states that stress it.
    public static TheoryData<string> ChromeStates => [.. ChromeStateNames];

    private static string[] ChromeStateNames =>
        ["no status message", "long status message", "connect all", "session running", "pinned date with verdict",
         "everything at once", "night calendar open"];

    private const string LongStatusMessage =
        "Could not open the mount on COM12: Access to the path 'C:\\Users\\observer\\AppData\\Local\\TianWen\\Profiles\\Observatory east pier\\mount.json' is denied";

    private static Draw ChromeScenario(string state) => (renderer, content, scale) =>
    {
        var font = AppFace.Text;
        var chrome = new GuiWindowChrome<RgbaImage>(renderer) { FontPath = font, DpiScale = scale };
        chrome.Sidebar.FontPath = font;
        chrome.Sidebar.DpiScale = scale;
        chrome.NavigationStrip.FontPath = font;
        chrome.NavigationStrip.DpiScale = scale;

        var everything = state is "everything at once" or "night calendar open";
        var connectAll = state is "connect all" || everything;
        var appState = new GuiAppState
        {
            ActiveProfile = new Profile(Guid.NewGuid(), "Observatory",
                connectAll
                    ? ProfileData.Empty with { Mount = new Uri("Mount://FakeDevice/FakeMount1?latitude=48.2&longitude=16.3#Fake Mount") }
                    : ProfileData.Empty),
        };
        if (state is "long status message" || everything)
        {
            appState.StatusMessage = LongStatusMessage;
        }
        else if (state is not "no status message")
        {
            appState.StatusMessage = "Found 3 devices";
        }

        var planner = new PlannerState();
        if (state is "pinned date with verdict" || everything)
        {
            var pinned = new DateTimeOffset(2026, 6, 23, 22, 0, 0, TimeSpan.Zero);
            planner.PlanningDate = pinned;
            planner.AstroDark = pinned.AddHours(1);
            planner.AstroTwilight = pinned.AddHours(5);
            var night = new NightSummary(new DateOnly(2026, 6, 23), planner.AstroDark, planner.AstroTwilight,
                EventType.AmateurAstronomicalTwilight, 0.1, true, TimeSpan.FromHours(4),
                new NightForecast(TimeSpan.FromHours(4), TimeSpan.FromHours(3.5), TimeSpan.FromHours(3.5), 10, 0, SeeingClass.Good));
            planner.Calendar.Publish(NightCalendarData.Empty with
            {
                Nights = NightCalendarData.Empty.Nights.SetItem(new DateOnly(2026, 6, 23), night),
            });
        }

        var local = new LiveSessionState { IsRunning = state is "session running" };
        chrome.Render(appState, planner, new FakeTimeProviderWrapper(Now), local, local,
            new EquipmentTabState(), new SessionTabState(), new SkyMapState(),
            content.Width + chrome.SidebarWidth, content.Height + chrome.StatusBarHeight);

        if (state == "night calendar open")
        {
            // The calendar hangs from the date label the bar just painted, over the window, as a host paints it.
            planner.Calendar.Popover.Open();
            var calendar = new NightCalendarPopover<RgbaImage>(renderer) { FontPath = font, DpiScale = scale };
            var anchor = chrome.DateCalendarAnchor ?? throw new InvalidOperationException("the bar drew no date label");
            calendar.Render(planner, anchor,
                new RectF32(0, 0, content.Width + chrome.SidebarWidth, content.Height + chrome.StatusBarHeight),
                new FakeTimeProviderWrapper(Now));
        }

        return Drawn(chrome);
    };

    [Theory(Timeout = 120_000)]
    [MemberData(nameof(ChromeStates))]
    public async Task TheWindowChromeFitsAtAnyWindowSize(string state)
    {
        var report = await Sweep($"window chrome, {state}",
            (width, height, scale) =>
            {
                // The window is the content area plus the sidebar and the top bar, so the swept widths keep their meaning.
                var side = (uint)MathF.Ceiling(52f * scale);
                var bar = (uint)MathF.Ceiling(28f * scale);
                return (width + side, height + bar);
            },
            ChromeScenario(state), _ => null, null, TestContext.Current.CancellationToken);
        report.ShouldBeEmpty();
    }

    // The Notifications tab: empty, forty entries, and one of each severity with a message far longer than any window.
    public static TheoryData<string> NotificationStates => [.. NotificationStateNames];

    private static string[] NotificationStateNames => ["empty", "forty entries", "very long, every severity"];

    private static Draw NotificationScenario(string state) => (renderer, content, scale) =>
    {
        // The header carries the desktop alert choice beside Clear, so the sweep draws it too (#2507).
        var app = new GuiAppState
        {
            DesktopAlerts = new DesktopAlerts(new NotificationsTabAlertSettingTests.Sink(), new FakeTimeProviderWrapper(Now), () => false)
        };
        var longText = string.Join(' ', Enumerable.Repeat(
            "Mount://ASCOMDevice/ASCOM.OnStep.Telescope refused the slew to Sharpless 2-132 (the Lion Nebula) in Cepheus", 3));
        if (state == "forty entries")
        {
            for (var i = 0; i < 40; i++)
            {
                app.RecordNotification(Now.AddMinutes(i), (NotificationSeverity)(i % 3), $"Entry {i}: guiding RMS 0.6 arcsec");
            }
        }
        else if (state != "empty")
        {
            foreach (var severity in Enum.GetValues<NotificationSeverity>())
            {
                app.RecordNotification(Now, severity, $"{severity}: {longText}");
                app.RecordNotification(Now, severity, $"{severity}: {new string('W', 160)}");
            }
        }

        var tab = new NotificationsTab<RgbaImage>(renderer) { DpiScale = scale, FontPath = AppFace.Text };
        tab.Render(app, new ViewContexts().Local, content);
        return Drawn(tab);
    };

    [Theory(Timeout = 120_000)]
    [MemberData(nameof(NotificationStates))]
    public async Task TheNotificationsTabFitsAtAnyWindowSize(string state)
    {
        var report = await Sweep($"notifications, {state}", (width, height, _) => (width, height),
            NotificationScenario(state), _ => null, null, TestContext.Current.CancellationToken);
        report.ShouldBeEmpty();
    }

    // The viewer's chrome with an image loaded, the file list (long names) and the info panel shown, then each popover
    // open in turn. The viewer chrome has its own scale (InterfaceScale 1), so only the DPI is swept.
    public static TheoryData<string> ViewerStates => [.. ViewerStateNames];

    private static string[] ViewerStateNames => ["chrome", "tone popover", "enhance popover", "white balance popover", "background popover"];

    private static Draw ViewerScenario(string state) => async (renderer, content, scale) =>
    {
        var ct = TestContext.Current.CancellationToken;
        var document = await ViewerInfoPanelCollapseTests.NewColourDocumentAsync(ct);
        var viewer = new SweepViewer(renderer, scale)
        {
            Offer = ToolbarOffer.FileViewer.With(ToolbarAction.Enhance),
        };
        viewer.UploadChannelTexture(ReadOnlySpan<float>.Empty, 0, 8, 6);
        var viewerState = new ViewerState
        {
            ShowFileList = true,
            ShowHistogram = true,
            ShowInfoPanel = true,
            StretchMode = StretchMode.None,
            ZoomToFit = false,
            Zoom = 1f,
        };
        viewerState.ImageFileNames.AddRange(
        [
            "M31_Andromeda_Galaxy_LRGB_Light_300s_-10C_gain100_0001_with_a_very_long_session_suffix_for_the_east_pier.fits",
            "IC 1805.fit",
            "NGC 7000 North America Nebula Ha OIII SII mosaic panel 2 of 4 integration 12h40m.xisf",
        ]);
        viewerState.EnhanceChoices =
        [
            new(EnhanceBackend.Auto, EnhanceChoices.AutoLabel, ["gradient-correction", "denoise-starless"]),
            new(EnhanceBackend.TianWen, EnhanceChoices.BuiltInLabel, ["gradient-correction", "denoise-frame"]),
        ];
        switch (state)
        {
            case "tone popover": viewerState.TonePopover.Open(); break;
            case "enhance popover": viewerState.EnhancePopover.Open(); break;
            case "enhance popover of a planet" or "enhance popover of a planet, sharpened":
                viewerState.MasterPlanet = CatalogIndex.Jupiter;
                viewerState.WaveletSharpenEnabled = state.EndsWith("sharpened", StringComparison.Ordinal);
                viewerState.EnhancePopover.Open();
                break;
            // Every mark a name earns in the list and the Grade section's buttons, baked: this viewer has no emoji face.
            case "files with marks":
                viewerState.CurrentFolder = Path.GetDirectoryName(Path.GetFullPath(document.FilePath));
                viewerState.ImageFileNames.Clear();
                viewerState.ImageFileNames.AddRange(["BAD_light_0001.fits", "BAD_CLOUD_light_0002.fits", "BAD_STREAKY_light_0003.fits", "BAD_DEFOCUSED_light_0004.fits",
                    "BAD_OBSTRUCTION_light_0005.fits", "MAYBE_CLOUD_light_0006.fits"]);
                viewerState.RecordFrameGrade(document.FilePath, new LightGrade(LightGradeKey.Of(document.UnstretchedImage), new Lib.Imaging.Stacking.FrameMetrics(2f, 2.2f, 0.1f, 100), 4f));
                break;
            case "white balance popover": viewerState.WhiteBalancePopover.Open(); break;
            // Without a stretch its reduce cannot run: the switch is locked and the dial under it dimmed.
            case "background popover": viewerState.BackgroundPopover.Open(); break;
            case "background popover, stretched":
                viewerState.StretchMode = StretchMode.Unlinked;
                viewerState.BackgroundPopover.Open();
                break;
            case "white balance popover, calibrated":
                viewerState.WhiteBalancePopover.Open();
                // Five stars are what a calibration asks for, and its button takes no press without them.
                document.RecordStars(new StarList([.. Enumerable.Range(1, 5).Select(static x
                    => new ImagedStar(HFD: 4f, StarFWHM: 3f, SNR: 50f, Flux: 1000f, XCentroid: x, YCentroid: 3f, Ellipticity: 0f))]));
                document.InheritColorCalibration((1.4429f, 1f, 1.2284f), summary: null);
                ViewerActions.SetColorCalibrationEnabled(viewerState, true);
                break;
        }

        // Twice, as a window does: the first frame uploads the histogram the second paints. On a cleared surface, as a window's is: a word drawn over its own
        // last frame would be judged against itself.
        viewer.Render(document, viewerState);
        renderer.Begin();
        viewer.Render(document, viewerState);
        return viewer;
    };

    [Theory(Timeout = 120_000)]
    [MemberData(nameof(ViewerStates))]
    public async Task TheViewerChromeFitsAtAnyWindowSize(string state)
    {
        var report = await Sweep($"viewer, {state}", (width, height, _) => (width, height),
            ViewerScenario(state), _ => new WireframeOptions { IgnoreRegion = Overlaps }, null, TestContext.Current.CancellationToken);
        report.ShouldBeEmpty();

        // Two regions that lie over one another by design, not by a layout's mistake: the file list's splitter handle is a
        // grab zone wider than the divider, so it reaches over the list and the image beside it; and a popover's
        // background is a click sink under the panel, drawn over the toolbar and the picture it floats on.
        // Lost with it: IgnoreRegion drops EVERY rule for those regions, not only "may lie under others", so text that
        // runs past a popover panel's edge is not reported as half on a control (WireframeOptions has no narrower switch).
        static bool Overlaps(WireframeRegion r)
            => r.Result is ResizeHandleHit
                || r.Result is HitResult.ButtonHit { Action: var action }
                    && action.EndsWith("PanelBackground", StringComparison.Ordinal);
    }

    // Two map texts that overlap, as the best-effort placer lets them. Judged only when the engine says it placed them with
    // collision avoidance, whose promise they would break.
    private static (WireframeFrame Frame, SkyMapTab<RgbaImage>.PlacedMapLabel[] Boxes) OverlappingMapLabels(
        SkyMapTab<RgbaImage>.LabelPlacement placement)
    {
        using var renderer = new WireframeRenderer(400, 200);
        renderer.Begin();
        var font = AppFace.Text;
        var white = new RGBAColor32(0xff, 0xff, 0xff, 0xff);
        renderer.DrawText("Veil Nebula".AsSpan(), font, 14f, white,
            new RectInt(new PointInt(20, 20), new PointInt(120, 40)), horizAlignment: TextAlign.Near, vertAlignment: TextAlign.Near);
        renderer.DrawText("Pelican Nebula".AsSpan(), font, 14f, white,
            new RectInt(new PointInt(30, 24), new PointInt(150, 44)), horizAlignment: TextAlign.Near, vertAlignment: TextAlign.Near);
        var frame = renderer.Frame;
        var boxes = frame.Texts
            .Select(t => new SkyMapTab<RgbaImage>.PlacedMapLabel(new RectF32(t.Ink.X, t.Ink.Y, t.Ink.Width, t.Ink.Height), placement))
            .ToArray();
        return (frame, boxes);
    }

    [Fact]
    public void TheCollisionPlacedLabelJudgementBites()
    {
        var (frame, boxes) = OverlappingMapLabels(SkyMapTab<RgbaImage>.LabelPlacement.Collision);
        frame.Texts.Length.ShouldBe(2);
        Wireframe.Check(frame, SkyChromeOnly(frame, boxes)).ShouldNotBeEmpty();
    }

    [Fact]
    public void ABestEffortLabelIsNotJudged()
    {
        var (frame, boxes) = OverlappingMapLabels(SkyMapTab<RgbaImage>.LabelPlacement.BestEffort);
        frame.Texts.Length.ShouldBe(2);
        Wireframe.Check(frame, SkyChromeOnly(frame, boxes)).ShouldBeEmpty();
    }

    // A chrome text drawn over a map label: the map is drawn first, then a control that is not of the map, then its text.
    private static (WireframeFrame Frame, SkyMapTab<RgbaImage>.PlacedMapLabel[] Boxes) ChromeOverMapLabel(
        SkyMapTab<RgbaImage>.LabelPlacement placement)
    {
        using var renderer = new WireframeRenderer(400, 200);
        renderer.Begin();
        var font = AppFace.Text;
        var white = new RGBAColor32(0xff, 0xff, 0xff, 0xff);
        renderer.DrawText("Veil Nebula".AsSpan(), font, 14f, white,
            new RectInt(new PointInt(20, 20), new PointInt(120, 40)), horizAlignment: TextAlign.Near, vertAlignment: TextAlign.Near);
        renderer.DrawText("Layers".AsSpan(), font, 14f, white,
            new RectInt(new PointInt(24, 22), new PointInt(124, 42)), horizAlignment: TextAlign.Near, vertAlignment: TextAlign.Near);
        var drawn = renderer.Frame;
        var mapInk = drawn.Texts[0].Ink;
        // The chrome's control sits between the two texts in paint order: its region's order is the chrome text's own.
        var control = new RectF32(20, 20, 100, 20);
        var frame = new WireframeFrame(drawn.Bounds, drawn.Texts, drawn.Fills,
            [new WireframeRegion(drawn.Texts[1].Order, control, control, new HitResult.ButtonHit("LayerPalette"))]);
        var boxes = new[] { new SkyMapTab<RgbaImage>.PlacedMapLabel(new RectF32(mapInk.X, mapInk.Y, mapInk.Width, mapInk.Height), placement) };
        return (frame, boxes);
    }

    [Fact]
    public void ACollisionPlacedLabelIsJudgedAgainstTheChromeAboveIt()
    {
        var (frame, boxes) = ChromeOverMapLabel(SkyMapTab<RgbaImage>.LabelPlacement.Collision);
        frame.Texts.Length.ShouldBe(2);
        Wireframe.Check(frame, SkyChromeOnly(frame, boxes)).ShouldNotBeEmpty();
    }

    [Fact]
    public void ABestEffortLabelUnderChromeIsNotJudged()
    {
        var (frame, boxes) = ChromeOverMapLabel(SkyMapTab<RgbaImage>.LabelPlacement.BestEffort);
        frame.Texts.Length.ShouldBe(2);
        Wireframe.Check(frame, SkyChromeOnly(frame, boxes)).ShouldBeEmpty();
    }

    /// <summary>
    /// More observations than a short tab has room for scroll, every one reachable; the list used to build the rows
    /// that fit and leave the rest out without a word. Two in a tall tab fit, and nothing scrolls (DIR.Lib 11.62: a
    /// list given the room its fractional rows take used to read as one surface unit too long, and drew a bar).
    /// </summary>
    [Fact]
    public void TheObservationListScrollsOnlyWhenItHoldsMoreThanShows()
    {
        var planner = PlannerTabLayoutTests.BuildState();
        planner.Proposals = [.. Enumerable.Range(1, 12).Select(i => new ProposedObservation(new Target(i, 10, $"Target {i}", null)))];
        using var renderer = new WireframeRenderer(800, 520);
        var tab = new SessionTab<RgbaImage>(renderer) { DpiScale = 1.5f, FontPath = AppFace.Text };
        var content = new RectF32(0, 0, 800, 520);
        renderer.Begin();
        tab.Render(new GuiAppState(), planner, content, new FakeTimeProviderWrapper(Now));

        tab.ObservationScroll.MaxOffset.ShouldBeGreaterThan(0f);

        // Scrolled to its end, the last target is shown whole, and the button stays below the list.
        tab.ObservationScroll.EnsureVisible(tab.ObservationScroll.TotalAtoms - 1);
        renderer.Begin();
        tab.Render(new GuiAppState(), planner, content, new FakeTimeProviderWrapper(Now));
        NotShownWhole(renderer.Frame, ["Target 12", "Start Session"]).ShouldBeEmpty();

        planner.Proposals = [.. planner.Proposals.Take(2)];
        using var tall = new WireframeRenderer(1440, 900);
        var fits = new SessionTab<RgbaImage>(tall) { DpiScale = 1.5f, FontPath = AppFace.Text };
        fits.Render(new GuiAppState(), planner, new RectF32(0, 0, 1440, 900), new FakeTimeProviderWrapper(Now));
        fits.ObservationScroll.MaxOffset.ShouldBe(0f);
    }
}

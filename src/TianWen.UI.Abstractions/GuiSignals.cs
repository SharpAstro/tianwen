using DIR.Lib;
using System;
using TianWen.DAL;
using TianWen.Hosting.Dto;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;
using TianWen.Lib.Sequencing.PolarAlignment;

namespace TianWen.UI.Abstractions;

/// <summary>Request device discovery.</summary>
public readonly record struct DiscoverDevicesSignal(bool IncludeFake = false);

/// <summary>Add a new OTA to the active profile.</summary>
public readonly record struct AddOtaSignal;

/// <summary>Start editing site coordinates.</summary>
public readonly record struct EditSiteSignal;

/// <summary>Opens the editor of the user's key for the blind solve of last resort (nova.astrometry.net).</summary>
public readonly record struct EditBlindSolveKeySignal;

/// <summary>Takes one full-sensor still of the planetary capture on show and shows it to reframe on (#1033).</summary>
public readonly record struct TakeFullFrameSignal;

/// <summary>Moves the planetary capture's window to the reframe's proposal (#1033).</summary>
public readonly record struct CommitReframeSignal;

/// <summary>Leaves a reframe, the window where it is (#1033).</summary>
public readonly record struct CancelReframeSignal;

/// <summary>Starts the sequence the SEQUENCE section edits on the planetary capture on show (#1340).</summary>
public sealed record StartPlanetarySequenceSignal(PlanetarySequenceRequestDto Request);

/// <summary>
/// Finds where the mount really points (#1684): one full-sensor still of the planetary capture on show at
/// <paramref name="ExposureSeconds"/>, solved by the node, for <paramref name="Planet"/> (null for the one the capture found).
/// </summary>
public readonly record struct FindPlanetSignal(double ExposureSeconds, TianWen.Lib.Astrometry.Catalogs.CatalogIndex? Planet);

/// <summary>Syncs the mount to the last find and, unless <paramref name="SyncOnly"/>, goes to <paramref name="Planet"/> (#1684).</summary>
public readonly record struct FindPlanetGoSignal(TianWen.Lib.Astrometry.Catalogs.CatalogIndex? Planet, bool SyncOnly);

/// <summary>Writes the focal length a find measured into OTA <paramref name="OtaIndex"/> of the active profile, which the operator asked for (#1684).</summary>
public readonly record struct UseMeasuredFocalLengthSignal(int OtaIndex, int FocalLengthMm);

/// <summary>Stops the sequence going on, its step's frames kept (#1340).</summary>
public readonly record struct StopPlanetarySequenceSignal;

/// <summary>Turns OTA <paramref name="OtaIndex"/>'s filter wheel to slot <paramref name="Position"/> (counted from 0), on the node on show (#1618).</summary>
public readonly record struct ChangeFilterSignal(int OtaIndex, int Position);

/// <summary>Start editing the profile's mount safety limits (the numeric fields; the on/off and response choices save at once).</summary>
public readonly record struct EditMountLimitsSignal;

/// <summary>Start creating a new profile.</summary>
public readonly record struct CreateProfileSignal;

/// <summary>
/// Re-bind THIS node's active profile to an already-registered <b>local</b> profile (profile-panel
/// header dropdown, or the no-profile screen's picker when >1 profile already exists locally).
/// Gated by <c>ProfileSwitchGate</c> in the handler: it changes which equipment this node owns.
/// </summary>
public readonly record struct SwitchProfileSignal(System.Guid ProfileId);

/// <summary>
/// User picked a discovered remote rig from the profile dropdown. Deliberately a <b>separate signal
/// from <see cref="SwitchProfileSignal"/>, and deliberately ungated</b>: selecting a rig is a
/// view-context <i>overlay</i>, not a rebind of this node's equipment. A local session (if any) keeps
/// running underneath with its devices untouched -- it is only hidden from view, and its
/// notifications/warnings still bubble up -- so <c>ProfileSwitchGate</c> must never be applied here.
/// The handler binds on first select (writing a <c>RemoteRigBinding</c> under
/// <c>AppData/RemoteProfiles</c>) and reuses that binding thereafter, so a rig is bound by being
/// looked at rather than through a separate setup step.
/// </summary>
/// <param name="BindingId">The binding of the rig chosen, or null for one that is not bound yet.</param>
/// <param name="NodeId">The node id of the rig chosen, where it is not named by its binding. Never a name: two rigs may
/// announce one (#2981).</param>
/// <param name="OpenTab">A tab to switch to as well, or null to change only what is looked at. The home
/// board's double-click passes one; the profile picker does not.</param>
public readonly record struct SelectRemoteRigSignal(Guid? BindingId = null, string? NodeId = null, GuiTab? OpenTab = null);

/// <summary>
/// Return the view to this computer's own context. The inverse of <see cref="SelectRemoteRigSignal"/>;
/// like it, it changes only what is displayed -- the rig keeps running and its mirror keeps polling, so
/// coming back is free and instant.
/// </summary>
/// <param name="OpenTab">A tab to switch to as well, or null to change only what is looked at. The home
/// board passes one for a double-click.</param>
public readonly record struct SelectLocalContextSignal(GuiTab? OpenTab = null);

/// <summary>
/// Set which notes become a desktop alert on this computer (#2507). A per-computer choice: the handler sets
/// <see cref="DesktopAlerts.Level"/> and saves it, whichever rig is on show.
/// </summary>
public readonly record struct SetDesktopAlertLevelSignal(DesktopAlertLevel Level);

/// <summary>
/// Drop a bound rig entirely: disconnect its mirror and delete its binding record. Distinct from
/// <see cref="SelectLocalContextSignal"/>, which merely looks away.
/// </summary>
public readonly record struct ForgetRemoteRigSignal(Guid BindingId);

/// <summary>
/// Ask a node over TCP for control of it (P6b of docs/plans/hardware-in-the-server.md, #1021): a bound rig, or with no
/// binding this computer's node when it runs under another account. The rig's machine answers; until then its view sees.
/// </summary>
public readonly record struct AskForControlSignal(Guid? BindingId = null);

/// <summary>Stop asking for control; the node lets the request lapse.</summary>
public readonly record struct CancelControlAskSignal(Guid? BindingId = null);

/// <summary>The person here typed the code the asking window shows, for request <paramref name="RequestId"/> of this computer's node or a rig's.</summary>
public readonly record struct TypeControlCodeSignal(string RequestId, string Code, Guid? BindingId = null);

/// <summary>Declines the request for control <paramref name="RequestId"/>.</summary>
public readonly record struct DeclineControlRequestSignal(string RequestId, Guid? BindingId = null);

/// <summary>The second code, typed here from the rig's screen, for this client's own pairing with a rig.</summary>
public readonly record struct TypeSecondCodeSignal(string Code, Guid? BindingId = null);

/// <summary>
/// Put the request for control drawn over this computer's view away, to answer later (Escape): it waits in the Home card's
/// Sharing panel while its asker still asks.
/// </summary>
public readonly record struct DismissControlRequestSignal;

/// <summary>Puts the second code of a pairing away (#2981), on this computer's view and on the rig's Home card.</summary>
public readonly record struct CloseSecondCodeSignal(Guid? BindingId = null);

/// <summary>Revoke a grant: its holder is refused from its next command on, and sees.</summary>
public readonly record struct RevokeGrantSignal(string GrantId, Guid? BindingId = null);

/// <summary>Let another application at an address command the rig: until its node restarts, or always by its host name.</summary>
public readonly record struct AllowAppSignal(string Address, bool Always, Guid? BindingId = null);

/// <summary>End an address's allowance until restart.</summary>
public readonly record struct RevokeAppSignal(string Address, Guid? BindingId = null);

/// <summary>Forget a host name as always allowed.</summary>
public readonly record struct RevokeHostSignal(string Host, Guid? BindingId = null);

/// <summary>Forget another application's refused command (Ignore); its next refusal is recorded again.</summary>
public readonly record struct IgnoreRefusedAppSignal(string Address, Guid? BindingId = null);

/// <summary>Turn "Share this rig on the LAN" on or off, on this computer's node or a rig this client controls.</summary>
public readonly record struct SetLanShareSignal(bool Shared, Guid? BindingId = null);

/// <summary>
/// Choose the home board's shape from its header selector. A display preference only -- it changes nothing
/// about any rig, and <see cref="HomeBoardView.Auto"/> hands the choice back to the window size.
/// </summary>
public readonly record struct SetHomeBoardViewSignal(HomeBoardView View);

/// <summary>Assign a discovered device to the active slot.</summary>
public readonly record struct AssignDeviceSignal(int DeviceIndex);

/// <summary>
/// The night calendar moved to <paramref name="Month"/> (its first day): summarise that month's nights, off the
/// render thread, if they are not already (<see cref="NightCalendarActions.EnsureMonth"/>).
/// </summary>
public readonly record struct NightCalendarMonthSignal(System.DateOnly Month);

/// <summary>Connect a device via the device hub (out-of-session).</summary>
public readonly record struct ConnectDeviceSignal(System.Uri DeviceUri);

/// <summary>
/// Connect every assigned device in the active profile that is currently
/// resolvable by the device hub or appears in the discovery cache. The handler
/// fans out to per-URI <see cref="ConnectDeviceSignal"/> dispatch; bulk action
/// composed from the existing single-device flow rather than a parallel one,
/// so PendingTransitions / notifications stay consistent.
/// </summary>
public readonly record struct ConnectAllDevicesSignal;

/// <summary>Disconnect a device via the device hub (out-of-session).
/// The handler safety-checks first; for an unsafe device it sets a confirmation
/// state instead of disconnecting immediately.</summary>
public readonly record struct DisconnectDeviceSignal(System.Uri DeviceUri);

/// <summary>Warm a cooled camera to ambient (gradual ramp), then disconnect.
/// Posted from the per-row "Warm &amp; Disconnect" confirmation button.</summary>
public readonly record struct WarmAndDisconnectDeviceSignal(System.Uri DeviceUri);

/// <summary>Force-disconnect bypassing safety checks (no warm-up, no idle wait).
/// Posted only after the secondary force-confirmation button is clicked.</summary>
public readonly record struct ForceDisconnectDeviceSignal(System.Uri DeviceUri);

/// <summary>
/// Switch a hub-connected camera to one of its readout modes, and keep it on the camera's URI so the next connect, and every
/// run, starts in it.
/// </summary>
public readonly record struct SetCameraReadoutModeSignal(System.Uri DeviceUri, string ReadoutMode);

/// <summary>Set the cooler setpoint (°C) on a hub-connected camera and turn the cooler on.</summary>
public readonly record struct SetCoolerSetpointSignal(System.Uri DeviceUri, double SetpointC);

/// <summary>Direct cooler-off (bypass safety). Posted only after force confirmation,
/// or when the camera is already safe (idle + near ambient).</summary>
public readonly record struct SetCoolerOffSignal(System.Uri DeviceUri);

/// <summary>Warm a cooled camera to ambient (gradual ramp), then turn the cooler off
/// without disconnecting. Posted from the cooler-panel "Warm up &amp; Off" confirmation.</summary>
public readonly record struct WarmAndCoolerOffSignal(System.Uri DeviceUri);

/// <summary>Update profile data (filter config, OTA props, etc.).</summary>
public readonly record struct UpdateProfileSignal(ProfileData Data);

/// <summary>Build the observation schedule from pinned targets.</summary>
public readonly record struct BuildScheduleSignal;

/// <summary>Toggle fullscreen mode.</summary>
public readonly record struct ToggleFullscreenSignal;

/// <summary>
/// Toggle dark-adaptation (Night) mode on or off -- F12, matching SharpCap's night-vision gesture.
/// Toggling off returns to whichever state Night was entered from, not to a fixed default.
/// </summary>
public readonly record struct ToggleNightModeSignal;

/// <summary>
/// Advance to the next of the four theme states (System, Light, Dark, Night). Posted by the Home
/// screen's theme control; <see cref="ToggleNightModeSignal"/> stays the F12 gesture and the two compose,
/// since both go through the same remember-where-Night-came-from path.
/// </summary>
public readonly record struct CycleUiThemeSignal;

/// <summary>
/// Open an external URL in the user's default browser. Posted by desktop (SDL/Vulkan) hosts, which have
/// no DOM and handle it through the OS shell; the web host renders links as real &lt;a&gt; elements and
/// never posts this. A host with no subscriber simply drops it (no-op), so it is safe to post anywhere.
/// </summary>
public readonly record struct OpenUrlSignal(string Url);

/// <summary>
/// Request a save of the displayed image, with or without the overlays drawn over it.
/// </summary>
/// <remarks>
/// A signal rather than a <see cref="ToolbarAction"/> because the choice is made in a dropdown row,
/// which runs inside the renderer, and the save itself needs the controller (the file dialog, the
/// document, the background tracker). The renderer reaches the controller the way everything else
/// does: it posts. A host with no subscriber drops it. (The solve, Enhance, the crop and Open are
/// toolbar presses instead, which the host's <c>ImageRendererBase.ToolbarPressPolicy</c> runs.)
/// </remarks>
/// <param name="WithOverlays">
/// <c>false</c> writes the clean display raster (<see cref="DisplayRasterExport"/>), which is what
/// "as displayed" has always meant here. <c>true</c> writes the same pixels with the WCS grid, the
/// star markers and the object labels drawn over them (<see cref="AnnotatedRasterExport"/>).
/// </param>
/// <param name="PngDepth">
/// Which PNG a <c>.png</c> path should mean. Ignored when <paramref name="WithOverlays"/> is set,
/// the annotated raster being 8-bit by construction: it is drawn by a CPU rasteriser that has no
/// other depth.
/// </param>
public readonly record struct SaveImageSignal(bool WithOverlays, PngDepth PngDepth = PngDepth.SixteenBit);

/// <summary>
/// The viewer's Reset display (#1814): the file on show goes back to the display defaults and its remembered record is forgotten.
/// Answered by the host that has a controller and a data root (<c>StandaloneViewerHost</c>); another host posts it to nobody.
/// </summary>
public readonly record struct ResetDisplaySignal;

/// <summary>Planner session state changed (proposals, sliders, settings). Triggers auto-save.</summary>
public readonly record struct SavePlannerSessionSignal;

/// <summary>Session configuration changed. Triggers auto-save.</summary>
public readonly record struct SaveSessionConfigSignal;

/// <summary>Start a new session from the current profile, config, and schedule.</summary>
public readonly record struct StartSessionSignal;

/// <summary>
/// Begin the SharpCap-style polar-alignment routine on the manually-connected
/// mount. Switches the live view into <see cref="LiveSessionMode.PolarAlign"/>.
/// </summary>
/// <param name="OtaIndex">Which OTA's camera to use as the capture source when
/// <paramref name="UseGuider"/> is false. Defaults to the auto-pick from
/// <c>CaptureSourceRanker</c> when -1. Ignored when <paramref name="UseGuider"/>
/// is true.</param>
/// <param name="DeltaRaDeg">RA-axis rotation angle in degrees (typically 45-90).</param>
/// <param name="UseGuider">If true, use the connected guider (built-in or PHD2)
/// as the capture source instead of the main camera. PHD2 requires <c>Save Images</c>
/// to be enabled in its profile: failure to find a saved frame surfaces as a
/// failure reason on Phase A. Selected by the user via a separate UI toggle so
/// the choice is explicit; the auto-ranker remains a future enhancement.</param>
/// <param name="Configuration">Optional full configuration captured from the
/// setup panel. When null, the signal handler falls back to
/// <see cref="PolarAlignmentConfiguration.Default"/> with <paramref name="DeltaRaDeg"/>
/// applied as <c>RotationDeg</c> -- preserves the legacy "fire from toolbar
/// with rotation only" behaviour while letting the live-view setup panel
/// surface every tunable.</param>
public readonly record struct StartPolarAlignmentSignal(
    int OtaIndex = -1,
    double DeltaRaDeg = 45.0,
    bool UseGuider = false,
    PolarAlignmentConfiguration? Configuration = null)
{
    // Same record-struct trap as SkyMapSolveSyncSignal: a parameterless `new()` would skip
    // these defaults (OtaIndex 0 not -1, DeltaRaDeg 0 not 45). Route through the primary
    // ctor so a no-arg construction means "auto-pick OTA, 45 deg sweep" as declared.
    public StartPolarAlignmentSignal() : this(OtaIndex: -1) { }
}

/// <summary>
/// Cancel an in-flight polar-alignment routine. The orchestrator's reverse-axis
/// restore (per <c>PolarAlignmentOnDone</c>) still runs on disposal.
/// </summary>
public readonly record struct CancelPolarAlignmentSignal;

/// <summary>
/// Test-only: nudge the connected fake Skywatcher mount's simulated topocentric
/// (az, alt) misalignment by the given delta in arcminutes. No-op for any
/// non-fake mount driver. Used by the polar-align refining UI to simulate the
/// observer twisting the alt/az adjustment knobs without leaving the GUI --
/// the next plate solve picks up the new pointing and the smoothed errors
/// converge toward zero.
/// </summary>
/// <param name="DeltaAzArcmin">Signed change in azimuth misalignment (arcminutes).</param>
/// <param name="DeltaAltArcmin">Signed change in altitude misalignment (arcminutes).</param>
public readonly record struct NudgeFakeMountMisalignmentSignal(
    double DeltaAzArcmin,
    double DeltaAltArcmin);

/// <summary>
/// User clicked Done after the routine reached <see cref="PolarAlignmentPhase.Aligned"/>.
/// Triggers the configured on-done behaviour (reverse-axis / park / leave-in-place).
/// </summary>
public readonly record struct DonePolarAlignmentSignal;

/// <summary>
/// UI-level illumination-source choice for the Flats live-session mode. Collapses the
/// <see cref="TianWen.Lib.Sequencing.FlatIlluminationSource"/> + <see cref="TianWen.Lib.Sequencing.TwilightPeriod"/>
/// pair into a single flat selector the side panel cycles through. The bootstrapper maps it back:
/// <see cref="Calibrator"/> -> (Calibrator, period ignored); <see cref="SkyDusk"/> -> (TwilightSky, Dusk);
/// <see cref="SkyDawn"/> -> (TwilightSky, Dawn).
/// </summary>
public enum FlatIlluminationChoice
{
    /// <summary>Any cover/calibrator device (flip-flat, lightbox, Gemini panel, or a manual light panel).</summary>
    Calibrator = 0,
    /// <summary>Evening twilight sky-flats (exposures lengthen as the sky darkens).</summary>
    SkyDusk = 1,
    /// <summary>Morning twilight sky-flats (exposures shorten as the sky brightens).</summary>
    SkyDawn = 2,
}

/// <summary>
/// Start an on-demand flat-frame run from the Flats live-session mode, driving
/// <see cref="TianWen.Lib.Sequencing.ISession.RunFlatsOnlyAsync"/> as a tracked background task.
/// The handler re-validates preconditions (no session running, profile + OTA present, device hub,
/// a cover/calibrator for <see cref="FlatIlluminationChoice.Calibrator"/> or the mount for sky-flats).
/// </summary>
/// <param name="Source">Illumination source + twilight period, collapsed into one selector.</param>
/// <param name="FlatsPerFilter">Frames to keep per installed filter at the converged exposure.</param>
public readonly record struct StartFlatsSignal(
    FlatIlluminationChoice Source = FlatIlluminationChoice.Calibrator,
    int FlatsPerFilter = 15)
{
    // Same record-struct trap as SkyMapSolveSyncSignal: a parameterless `new()` zero-inits
    // every field and SKIPS these primary-ctor defaults, so a plain `new StartFlatsSignal()`
    // would give FlatsPerFilter = 0 (no frames kept). Route through the primary ctor so a
    // no-arg construction means "Calibrator source, 15 frames per filter" as declared. Guarded
    // by SignalDefaultsTests.
    public StartFlatsSignal() : this(FlatIlluminationChoice.Calibrator, 15) { }
}

/// <summary>Cancel an in-flight on-demand flat run. The finaliser (close covers, warm, disconnect) still runs.</summary>
public readonly record struct CancelFlatsSignal;

/// <summary>
/// The user's answer to the open session prompt (<see cref="LiveSessionState.PendingPrompt"/>):
/// <c>Proceed=true</c> continues the gated step, <c>false</c> declines/skips it. The handler forwards it
/// to <see cref="TianWen.Lib.Sequencing.SessionPromptEventArgs.Respond"/> and clears the pending prompt.
/// </summary>
public readonly record struct RespondSessionPromptSignal(bool Proceed);

/// <summary>
/// The user's answer to the quit's question (<see cref="LiveSessionState.QuitDialog"/>): the choice taken, or null to stay.
/// The host hands it to its <see cref="AppQuit"/>, which owns the quit.
/// </summary>
public readonly record struct AnswerQuitSignal(QuitAction? Action);

/// <summary>
/// Assign a Manual Light Panel (a hand-switched <see cref="TianWen.Lib.Devices.ManualCoverDevice"/>) to
/// the equipment tab's currently-active Cover slot. The manual panel is not discoverable, so it can't be
/// picked from the discovered-device list; this is the explicit "add" affordance. Once assigned it flows
/// through the ordinary <see cref="FlatIlluminationChoice.Calibrator"/> flat path with no branching.
/// </summary>
public readonly record struct AssignManualCoverSignal;

/// <summary>Request abort: shows confirmation strip in the live session tab.</summary>
public readonly record struct RequestAbortSessionSignal;

/// <summary>Confirmed abort: cancels the running session.</summary>
public readonly record struct ConfirmAbortSessionSignal;

/// <summary>
/// Take a single preview exposure on one OTA's camera and display it in the mini viewer.
/// NOT written to disk: transient. Only valid when no session is running.
/// </summary>
public readonly record struct TakePreviewSignal(
    int OtaIndex,
    double ExposureSeconds,
    int? Gain = null,
    short Binning = 1);

/// <summary>
/// Stop the preview exposure that is running: the node's job is cancelled, which frees the camera. The preview's own wait
/// then sees its job end and clears the progress bar.
/// </summary>
public readonly record struct StopPreviewSignal(int OtaIndex = 0);

/// <summary>
/// Start a live view of one OTA's camera in the Preview mode (#1111): the node streams it, and the pane shows its frames
/// until <see cref="StopLiveViewSignal"/>, a <see cref="TakePreviewSignal"/> (which takes its still once the live view has
/// ended), or the node ending it.
/// </summary>
public readonly record struct StartLiveViewSignal(int OtaIndex, double ExposureSeconds, int? Gain = null, short Binning = 1);

/// <summary>Stop the live view started by <see cref="StartLiveViewSignal"/>.</summary>
public readonly record struct StopLiveViewSignal;

/// <summary>
/// Write the current preview frame to disk under a "Snapshot" target.
/// Only valid when a preview image exists and no session is running.
/// </summary>
public readonly record struct SaveSnapshotSignal(int OtaIndex = 0);

/// <summary>
/// Plate-solve the current preview image (in-memory, not FITS viewer).
/// Result stored in <see cref="LiveSessionState.PreviewPlateSolveResult"/>.
/// </summary>
public readonly record struct PlateSolvePreviewSignal(int OtaIndex = 0);

/// <summary>
/// Jog the focuser by a relative step amount. Positive = outward, negative = inward.
/// Only valid when no session is running and the focuser is connected.
/// </summary>
public readonly record struct JogFocuserSignal(int OtaIndex, int Steps);

/// <summary>
/// Move the focuser to an absolute target position. Only valid when no session
/// is running and the focuser is connected.
/// </summary>
public readonly record struct GotoFocuserSignal(int OtaIndex, int TargetPosition);

/// <summary>
/// Start a live planetary video capture from the OTA's camera into the 🪐 tab's rolling-window stack.
/// Only valid when no session is running and the camera is connected. Defaults give a sensible planetary
/// run (10 ms exposure, 640x320 sub-frame ROI); the DEBUG inspector / capture strip can override any field.
/// <para>
/// Deliberately a <b>record class</b>, NOT a <c>record struct</c>: a struct's <c>new StartVideoCaptureSignal()</c>
/// invokes the implicit parameterless constructor that zero-initialises every field, silently ignoring the
/// primary-constructor defaults below -- which is exactly how the strip's Start button used to post a 0 ms
/// exposure + a 0x0 (-> clamped 16x16) ROI. As a class, <c>new()</c> runs the primary ctor, so the defaults apply.
/// </para>
/// </summary>
/// <param name="BitDepth">The depth the camera streams in, one of its <see cref="PreviewOTATelemetry.VideoBitDepths"/>; null for its own.</param>
/// <param name="HighSpeed">Its high-speed readout, where it has one; null for on.</param>
public sealed record StartVideoCaptureSignal(
    int OtaIndex = 0, double ExposureMs = 10.0, short? Gain = null, int RoiWidth = 640, int RoiHeight = 320,
    BitDepth? BitDepth = null, bool? HighSpeed = null);

/// <summary>Stop the live planetary video capture started by <see cref="StartVideoCaptureSignal"/>.</summary>
public readonly record struct StopVideoCaptureSignal;

/// <summary>
/// Record the planetary capture going on to a SER file for <paramref name="Duration"/>: the Record control's start (#1344).
/// The capture's own node writes it, the one the capture was started on, never the view's command target
/// (<c>POST /api/v1/planetary/record</c>, <c>SerRecording</c>), and finishes it whether or not this window watches; the panel
/// reads it back from the capture's state. With no capture on show, or one already recording, it is refused in words. No
/// defaults: a zero duration is the node's to refuse, never a silent sixty seconds.
/// </summary>
public readonly record struct StartPlanetaryRecordingSignal(TimeSpan Duration);

/// <summary>End the recording started by <see cref="StartPlanetaryRecordingSignal"/> sooner than its duration; the capture goes on.</summary>
public readonly record struct StopPlanetaryRecordingSignal;

/// <summary>
/// Nudge the mount by a small angular step in a cardinal guide direction -- the manual coarse-recenter /
/// framing control on the planetary panel (the same pulse-guide actuator the COM recenter loop uses for its
/// edge-blocked fallback). Only valid when no session is running and a mount supporting pulse-guide is
/// connected.
/// </summary>
public readonly record struct JogMountSignal(GuideDirection Direction, double Arcsec);

/// <summary>Moves the mount in <paramref name="Direction"/> at <paramref name="SiderealMultiple"/> times sidereal until a
/// <see cref="StopMountMoveSignal"/> (a held button, 2026-10-20), riding on tracking where the mount tracks.</summary>
public readonly record struct StartMountMoveSignal(GuideDirection Direction, double SiderealMultiple);

/// <summary>Ends the held move going on: the button was let go of.</summary>
public readonly record struct StopMountMoveSignal;

/// <summary>
/// Tracks at <paramref name="Speed"/>, or stops tracking at <see cref="TrackingSpeed.None"/>, through the node (the Preview's
/// Tracking stepper, Stopped / Sidereal / Lunar / Solar / King, as N.I.N.A. offers it).
/// </summary>
public readonly record struct SetMountTrackingSignal(TrackingSpeed Speed);

/// <summary>What the Preview's mount buttons ask of the node.</summary>
public enum MountPositionCommand { Home, Park, Unpark, SetPark, UnparkThenHome, RestoreLastKnown, RestoreAtHome }

/// <summary>Home, Park, Unpark or Set park, through the node (the Preview's mount buttons); UnparkThenHome runs the two in turn.</summary>
public readonly record struct MountPositionSignal(MountPositionCommand Command);

/// <summary>What to do with a site held for a mount away from home (<see cref="EquipmentTabState.HeldSite"/>).</summary>
public enum HeldSiteChoice { SaveAnyway, Cancel }

/// <summary>The site editor's answer to a held site.</summary>
public readonly record struct HeldSiteSignal(HeldSiteChoice Choice);

/// <summary>
/// Open the F3 sky-map search modal. Posted from the sky-map tab's key handler;
/// subscriber wires up callbacks and lazy-builds the catalog index.
/// </summary>
public readonly record struct OpenSkyMapSearchSignal;

/// <summary>
/// Close the F3 sky-map search modal (Esc, click-outside, or close button).
/// </summary>
public readonly record struct CloseSkyMapSearchSignal;

/// <summary>
/// The search modal text changed: recompute the result list.
/// Posted from the search input's <c>OnTextChanged</c> callback so filtering
/// runs on the render thread alongside other signal processing.
/// </summary>
public readonly record struct SkyMapSearchQueryChangedSignal;

/// <summary>
/// Commit the currently-highlighted search result: slew the sky map, populate
/// the info panel, close the modal.
/// </summary>
public readonly record struct SkyMapSearchCommitSignal;

/// <summary>
/// User clicked on the sky map itself (non-drag). Payload is the pixel
/// coordinates; the handler projects to RA/Dec and picks the nearest object.
/// <para><see cref="Modifiers"/> carries the keyboard modifiers held at mouse-down.
/// Ctrl forces a point-source ("prefer the star") pick so a click inside a large
/// extended-object ellipse (e.g. an IC nebula) can still select a star underneath it
/// instead of being swallowed by the enclosing shape.</para>
/// <para><see cref="Named"/> is the object of a written name that was clicked. A name opens what it says, whatever else lies
/// where its marker is, so nothing is searched for.</para>
/// </summary>
public readonly record struct SkyMapClickSelectSignal(
    float ScreenX, float ScreenY, InputModifier Modifiers = InputModifier.None, TianWen.Lib.Astrometry.Catalogs.CatalogIndex? Named = null);

/// <summary>
/// Toggle an object in <see cref="PlannerState.Proposals"/> from the sky map
/// info panel. Unpins if already pinned, otherwise pins. Handler triggers
/// the usual schedule recompute and persistence.
/// </summary>
public readonly record struct SkyMapPinObjectSignal(
    string Name,
    double RA,
    double Dec,
    TianWen.Lib.Astrometry.Catalogs.CatalogIndex? Index,
    TianWen.Lib.Astrometry.Catalogs.ObjectType ObjectType);

/// <summary>
/// Switch to the Planner tab and scroll the target matching this object into view.
/// If the object isn't already in <c>TonightsBest</c> / <c>SearchResults</c>, it is
/// added as a search result so the planner can display it.
/// </summary>
public readonly record struct ViewInPlannerSignal(
    string Name,
    double RA,
    double Dec,
    TianWen.Lib.Astrometry.Catalogs.CatalogIndex? Index,
    TianWen.Lib.Astrometry.Catalogs.ObjectType ObjectType);

/// <summary>
/// Switch to the sky atlas with this object centred and selected, its info panel open: the planner's
/// Show in atlas, the mirror of <see cref="ViewInPlannerSignal"/>. Selected through
/// <c>SkyMapSearchActions.SelectTarget</c>, one path for every host.
/// </summary>
public readonly record struct ViewInSkyMapSignal(
    string Name,
    double RA,
    double Dec,
    TianWen.Lib.Astrometry.Catalogs.CatalogIndex? Index,
    TianWen.Lib.Astrometry.Catalogs.ObjectType ObjectType);

/// <summary>
/// Goto: command the active profile's connected mount to slew to this object's
/// J2000 coordinates. Handler picks Solar/Lunar tracking from <c>Index</c> with
/// fallback to Sidereal, enforces <c>PlannerState.MinHeightAboveHorizon</c> (min 1),
/// and refuses when a session is running or the mount is not connected.
/// A slew to <c>CatalogIndex.Sol</c> is refused unless <paramref name="Confirmed"/> says the user confirmed it.
/// </summary>
public readonly record struct SkyMapSlewToObjectSignal(
    string Name,
    double RA,
    double Dec,
    TianWen.Lib.Astrometry.Catalogs.CatalogIndex? Index,
    TianWen.Lib.Astrometry.Catalogs.ObjectType ObjectType,
    bool Confirmed = false);

/// <summary>
/// Open the sky-map info panel for a non-catalog fixed point (NCP / SCP / Zenith).
/// Handler builds <see cref="SkyMapInfoPanelData"/> via
/// <see cref="SkyMapInfoPanelData.FromPosition"/> and assigns it to
/// <c>SkyMapSearchState.InfoPanel</c> so the standard panel renders with a Goto
/// button. Slewing always goes through that button; clicking the marker on the
/// map only opens the panel, never slews directly.
/// </summary>
public readonly record struct SkyMapShowFixedPointInfoSignal(
    string Name,
    double RaHours,
    double DecDeg,
    // Which fixed point was clicked. SkyFixedPoint.Zenith flags the info panel as horizon-relative
    // so the renderer re-resolves it to the current overhead point each frame; NCP/SCP are
    // equatorially fixed (no re-resolution).
    SkyFixedPoint FixedPoint = SkyFixedPoint.None);

/// <summary>
/// Open the sky-map info panel for the MOUNT marker (the believed pointing reticle).
/// Handler builds <see cref="SkyMapInfoPanelData"/> flagged as the mount entry so the
/// panel renders a "Solve &amp; Sync" button instead of Goto/Pin (a goto to the mount's
/// own reported position is meaningless). Same UX rule as the rest of the map: the
/// click only opens the panel, the button acts.
/// </summary>
public readonly record struct SkyMapShowMountInfoSignal(
    string Name,
    double RaHours,
    double DecDeg);

/// <summary>
/// Capture a frame on the OTA's camera, plate-solve it, and SYNC the mount to the
/// solved position (no re-slew - that stays the user's decision, via Goto). This is
/// how the sky-map marker is brought back to truth: the mount only knows its believed
/// (encoder) pointing; the camera is the only witness of where it ACTUALLY points.
/// For slew-less trackers (SkyGuider Pro: CanSlew=false, CanSync=true) this is the
/// only way the marker can ever be correct - aim by hand, solve &amp; sync, repeat.
/// Routed to <c>MountSolveSync.SolveAndSyncAsync</c>; only valid when no session is
/// running and both a camera and a sync-capable mount are connected. The captured
/// frame lands in the preview slot and the solve result in
/// <see cref="LiveSessionState.PreviewPlateSolveResult"/>, mirroring
/// <see cref="TakePreviewSignal"/> + <see cref="PlateSolvePreviewSignal"/>.
/// </summary>
public readonly record struct SkyMapSolveSyncSignal(
    int OtaIndex = 0,
    double ExposureSeconds = 5.0,
    int? Gain = null,
    short Binning = 1)
{
    // A record struct's implicit parameterless constructor zero-inits every field and
    // SKIPS these primary-ctor defaults, so a plain `new SkyMapSolveSyncSignal()` (as the
    // mount info-panel button posts) would give ExposureSeconds = 0 -> a floored ~10 ms
    // solve frame, too few stars to plate-solve in sparse fields. Routing the parameterless
    // ctor through the primary ctor makes the declared defaults actually apply. See the
    // SignalDefaultsTests guard that fails the build if any signal struct re-introduces this.
    public SkyMapSolveSyncSignal() : this(OtaIndex: 0) { }
}

/// <summary>
/// Set the sky-map viewport directly: recentre on the given J2000 RA/Dec and/or change
/// the field of view, and optionally flip overlay layers. Every field is nullable so a
/// caller can do a partial update (e.g. just the FOV). Primarily a programmatic control
/// seam for the DEBUG inspector - it lets an agent frame the view deterministically (on
/// the mount marker, on a known sky position) without synthesising drag/scroll gestures,
/// which is what makes a scripted Solve &amp; Sync / jank-measurement loop possible. Routed
/// to <c>SkyMapViewActions.SetView</c>; the handler is route-only (just mutates
/// <see cref="SkyMapState"/> and flags a redraw).
/// </summary>
/// <param name="CenterRaHours">New viewport-centre RA in hours (J2000), [0, 24). Null leaves it unchanged.</param>
/// <param name="CenterDecDeg">New viewport-centre Dec in degrees (J2000). Null leaves it unchanged.</param>
/// <param name="FieldOfViewDeg">New vertical FOV in degrees; clamped to [0.5, 180]. Null leaves it unchanged.</param>
/// <param name="ShowObjectOverlay">When set, toggles the catalog object overlay ([O]).</param>
/// <param name="ShowDarkNebulae">When set, toggles the dark-nebula overlay ([D]).</param>
public readonly record struct SkyMapSetViewSignal(
    double? CenterRaHours = null,
    double? CenterDecDeg = null,
    double? FieldOfViewDeg = null,
    bool? ShowObjectOverlay = null,
    bool? ShowDarkNebulae = null);

/// <summary>
/// Loop the profile's guide camera on the Guider tab while no session runs (#1915): the node streams it as a live view of
/// the guide camera and the tab shows its frames, stretched as a session's guide frames are.
/// </summary>
public readonly record struct StartGuideLoopSignal(double ExposureSeconds, int? Gain = null);

/// <summary>Stop the guide-camera loop started by <see cref="StartGuideLoopSignal"/>.</summary>
public readonly record struct StopGuideLoopSignal;

/// <summary>
/// Calibrate, or calibrate and guide, off the guide-camera loop (#1915): the node's guiding run replaces the loop, on the star
/// chosen on it (both coordinates, or neither for the guider's own choice) at the loop's exposure and gain, and puts the loop
/// back as it ends.
/// </summary>
public readonly record struct StartGuidingSignal(GuideRunMode Mode, double ExposureSeconds, int? Gain = null, double? StarX = null, double? StarY = null);

/// <summary>Stop the guiding run started by <see cref="StartGuidingSignal"/>: the node puts the loop back.</summary>
public readonly record struct StopGuidingSignal;

/// <summary>
/// Take the guide camera's dark library (#1915): the node's dark library on the profile's guide camera, at the exposures round
/// the loop's one and at its gain, <c>Count</c> frames each, which the guide loop and the guiding then subtract.
/// </summary>
public readonly record struct StartGuideDarksSignal(double ExposureSeconds, int? Gain = null);

/// <summary>Stop the guide camera's dark library started by <see cref="StartGuideDarksSignal"/> after the frame in hand.</summary>
public readonly record struct StopGuideDarksSignal;

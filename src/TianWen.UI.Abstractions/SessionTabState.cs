using System;
using System.Collections.Immutable;
using System.Linq;
using DIR.Lib;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// Shared state for the session configuration tab, used by both GUI and TUI.
    /// </summary>
    public class SessionTabState : PersistableState<SaveSessionConfigSignal>
    {
    /// <summary>
    /// The active profile's data as of the last render, for the config form's caveats (a preference judged
    /// against a fact about the rig, e.g. the flip deadline against the mount safety limit). Written by the
    /// tab's render entry point, which has the app state; read where the form is built, which does not.
    /// </summary>
    public ProfileData? ActiveProfileData { get; set; }

        /// <summary>The computed schedule from proposals. Null until scheduling is run from this tab.</summary>
        public ScheduledObservationTree? Schedule { get; set; }

        /// <summary>Whether a session is currently running (config fields become read-only).</summary>
        public bool IsSessionRunning { get; set; }

        /// <summary>The session configuration being edited.</summary>
        public SessionConfiguration Configuration { get; set; } = DefaultConfiguration;

        /// <summary>
        /// Per-OTA camera settings for this session. One entry per OTA in the profile. Replaced whole (<see cref="ChangeCamera"/>,
        /// <see cref="InitializeFromProfile"/>): a handler lays them out again off the render thread, and used to clear and refill the very list
        /// the tab was drawing.
        /// </summary>
        public ImmutableArray<PerOtaCameraSettings> CameraSettings => _cameraSettings;
        private ImmutableArray<PerOtaCameraSettings> _cameraSettings = [];

        /// <summary>Tracks the profile identity to detect when reinitialisation is needed.</summary>
        private Guid? _lastProfileId;

        /// <summary>The OTAs the settings were laid out for, to detect a profile written since (compared as one array, not one by one).</summary>
        private ImmutableArray<OTAData> _lastOtas = [];

        /// <summary>
        /// Config-panel scroll offset in canonical <b>atoms</b> (one atom = one config line: a
        /// <c>BaseItemHeight</c> row in the GUI, one cell row in the TUI), never pixels. Each host's
        /// scroll controller is authoritative and mirrors its snapped atom offset here
        /// (<c>ListScrollController.AtomOffset</c> in the GUI, <c>ScrollableList.ScrollOffset</c> in
        /// the TUI), so the shared field always carries the same unit across hosts.
        /// </summary>
        public int ConfigScrollOffset { get; set; }

        /// <summary>Currently selected config field index (-1 = none).</summary>
        public int SelectedFieldIndex { get; set; } = -1;

        /// <summary>Total number of editable config fields (computed during render).</summary>
        public int FieldCount { get; set; }

        /// <summary>Index of the observation whose exposure is being edited via text input, or -1 if none.</summary>
        public int EditingExposureIndex { get; set; } = -1;

        /// <summary>Text input for editing an observation's sub-exposure duration (in seconds).</summary>
        public TextInputState ExposureInput { get; } = new() { Placeholder = "seconds" };

        /// <summary>Which telescope's camera setting is being typed, and which of them; null while none is.</summary>
        public (int Ota, CameraSettingKind Kind)? EditingCameraSetting { get; set; }

        /// <summary>Text input for typing one of a camera's settings.</summary>
        public TextInputState CameraSettingInput { get; } = new TextInputState();

        /// <summary>Whether the display needs a redraw.</summary>
        public bool NeedsRedraw { get; set; }

        /// <summary>
        /// The declared defaults, the same ones every host starts from (the parameterless constructor), so
        /// the GUI and a session started over the API cannot disagree about them.
        /// </summary>
        public static SessionConfiguration DefaultConfiguration { get; } = new SessionConfiguration();

        /// <summary>
        /// Returns true if the profile has changed since the last initialization
        /// (a different profile, or its OTAs written since).
        /// </summary>
        public bool NeedsReinitialization(Profile? profile)
            => profile is null ? CameraSettings.Length > 0 : profile.ProfileId != _lastProfileId || OtasOf(profile) != _lastOtas;

        private static ImmutableArray<OTAData> OtasOf(Profile? profile) => profile?.Data is { OTAs: { IsDefault: false } otas } ? otas : [];

        /// <summary>
        /// Puts what <paramref name="change"/> makes of the camera settings of OTA <paramref name="ota"/> in their place, and asks for them to be
        /// saved and shown. Nothing happens where that OTA is gone, or where nothing changed.
        /// </summary>
        public void ChangeCamera(int ota, Func<PerOtaCameraSettings, PerOtaCameraSettings> change)
        {
            var changed = ImmutableInterlocked.Update(ref _cameraSettings, static (cameras, arg) =>
            {
                if (arg.ota < 0 || arg.ota >= cameras.Length)
                {
                    return cameras;
                }
                var before = cameras[arg.ota];
                var after = arg.change(before);
                return after == before ? cameras : cameras.SetItem(arg.ota, after);
            }, (ota, change));
            if (changed)
            {
                IsDirty = true;
                NeedsRedraw = true;
            }
        }

        /// <summary>Gives each camera the settings <paramref name="saved"/> answers for it; nothing is asked to be saved, since they come from the file.</summary>
        internal void RestoreCameras(Func<PerOtaCameraSettings, PerOtaCameraSettings> saved)
            => ImmutableInterlocked.Update(ref _cameraSettings, static (cameras, saved) => [.. cameras.Select(saved)], saved);

        /// <summary>
        /// Lays <see cref="CameraSettings"/> out for the active profile's OTAs. A camera that was there before, in the same profile, keeps what was
        /// set for it, also when it moved to another OTA; a new one starts with nothing set.
        /// </summary>
        /// <remarks>
        /// This runs after every edit of the profile, every discovery and every profile the node pushes, and it used to put each camera back to
        /// its defaults: a setpoint of -20 °C was -10 °C again for the night after a site was typed in, and the next save kept that.
        /// </remarks>
        /// <param name="capabilitiesOf">What each camera is (its named gains, whether it cools), as the node listed it
        /// (<see cref="GuiAppState.CameraCapabilitiesOf"/>); a camera it answers nothing for takes a gain value and cools. Not optional: the
        /// terminal left it out, and a Canon lost its named gains there with every edit of the profile.</param>
        public void InitializeFromProfile(Profile? profile, Func<Uri, CameraCapabilities?>? capabilitiesOf)
        {
            var otas = OtasOf(profile);
            var sameProfile = profile is not null && profile.ProfileId == _lastProfileId;
            _lastProfileId = profile?.ProfileId;
            _lastOtas = otas;
            ImmutableInterlocked.Update(ref _cameraSettings, LaidOut, (Otas: otas, SameProfile: sameProfile, CapabilitiesOf: capabilitiesOf));

            static ImmutableArray<PerOtaCameraSettings> LaidOut(ImmutableArray<PerOtaCameraSettings> before,
                (ImmutableArray<OTAData> Otas, bool SameProfile, Func<Uri, CameraCapabilities?>? CapabilitiesOf) profile)
            {
                var cameras = ImmutableArray.CreateBuilder<PerOtaCameraSettings>(profile.Otas.Length);
                foreach (var ota in profile.Otas)
                {
                    var kept = profile.SameProfile ? SettingsOf(before, cameras.Count, ota.Camera) : null;
                    var capabilities = profile.CapabilitiesOf?.Invoke(ota.Camera) ?? CameraCapabilities.Unknown;
                    cameras.Add(new PerOtaCameraSettings
                    {
                        OtaName = ota.Name,
                        FocalLength = ota.FocalLength,
                        Aperture = ota.Aperture,
                        Camera = ota.Camera,
                        HasCooling = capabilities.CanCool,
                        GainModes = capabilities.GainModes,
                        SetpointTempC = kept?.SetpointTempC ?? PerOtaCameraSettings.DefaultSetpointTempC,
                        Gain = kept?.Gain,
                        Offset = kept?.Offset,
                    });
                }
                return cameras.MoveToImmutable();
            }
        }

        /// <summary>The settings of the camera <paramref name="camera"/>, which is on OTA <paramref name="ota"/> now; null for one there are none of.</summary>
        internal PerOtaCameraSettings? SettingsOf(int ota, Uri camera) => SettingsOf(CameraSettings, ota, camera);

        /// <summary>
        /// The settings among <paramref name="cameras"/> that are <paramref name="camera"/>'s: the ones at the OTA <paramref name="ota"/> where that
        /// had this camera, else whichever has it; null where none does.
        /// </summary>
        private static PerOtaCameraSettings? SettingsOf(ImmutableArray<PerOtaCameraSettings> cameras, int ota, Uri camera)
        {
            if (ota < cameras.Length && DeviceBase.SameDevice(cameras[ota].Camera, camera))
            {
                return cameras[ota];
            }
            foreach (var settings in cameras)
            {
                if (DeviceBase.SameDevice(settings.Camera, camera))
                {
                    return settings;
                }
            }
            return null;
        }

        /// <summary>
        /// Computes a default sub-exposure in seconds based on f-ratio.
        /// Rule of thumb: ~5 * (f/ratio)^2, clamped to [10, 600].
        /// </summary>
        public static int DefaultExposureFromFRatio(double fRatio)
        {
            if (double.IsNaN(fRatio) || fRatio <= 0)
            {
                return 120; // fallback
            }

            var seconds = (int)(5.0 * fRatio * fRatio);
            return Math.Clamp(seconds, 10, 600);
        }

        /// <summary>
        /// Steps an exposure time intelligently: 10s steps below 1min, 30s steps 1-2min, 60s steps above 2min.
        /// </summary>
        public static TimeSpan StepExposure(TimeSpan current, bool up)
        {
            var sec = current.TotalSeconds;

            // When stepping down, use the zone we'd enter (e.g. 60→50 uses 10s step, not 30s)
            var refSec = up ? sec : sec - 0.001;
            var step = refSec switch
            {
                < 10 => 1,
                < 60 => 10,
                < 120 => 30,
                _ => 60
            };

            // Snap to step grid: if not on a grid line, snap to the nearest grid line in the
            // requested direction first; if already on a grid line, step normally.
            double newSec;
            if (up)
            {
                var snapped = Math.Ceiling(sec / step) * step;
                newSec = snapped > sec ? snapped : snapped + step;
            }
            else
            {
                var snapped = Math.Floor(sec / step) * step;
                newSec = snapped < sec ? snapped : snapped - step;
            }

            newSec = Math.Clamp(newSec, 1, 3600);
            return TimeSpan.FromSeconds(newSec);
        }

        /// <summary>
        /// Estimates the number of frames given window duration and sub-exposure.
        /// <para>
        /// Delegates to <see cref="FrameCountEstimate"/> in the Lib, which is the single source: this
        /// used to carry its own copy of the arithmetic, and the copy disagreed with
        /// <see cref="ScheduledObservation.PlannedFrameCount"/> by 245x on the same observation --
        /// this tab said "~245" while the Home board said "1". Do not re-inline it.
        /// </para>
        /// </summary>
        public static int EstimateFrameCount(TimeSpan window, TimeSpan subExposure)
            => FrameCountEstimate.ForWindow(window, subExposure);

        /// <summary>
        /// Finds the <see cref="ConfigFieldDescriptor"/> at the given flat field index
        /// across all config groups. Returns null if out of range.
        /// </summary>
        public static ConfigFieldDescriptor? FindField(int targetIndex)
        {
            var idx = 0;
            foreach (var group in SessionConfigGroups.Groups)
            {
                foreach (var field in group.Fields)
                {
                    if (idx == targetIndex)
                    {
                        return field;
                    }
                    idx++;
                }
            }
            return null;
        }

        /// <summary>
        /// Increments the selected field's value.
        /// </summary>
        public void IncrementSelectedField()
        {
            if (FindField(SelectedFieldIndex) is { } field)
            {
                Configuration = field.Increment(Configuration);
                IsDirty = true;
                NeedsRedraw = true;
            }
        }

        /// <summary>
        /// Decrements the selected field's value.
        /// </summary>
        public void DecrementSelectedField()
        {
            if (FindField(SelectedFieldIndex) is { } field)
            {
                Configuration = field.Decrement(Configuration);
                IsDirty = true;
                NeedsRedraw = true;
            }
        }

        /// <summary>
        /// Tries to parse a user-entered exposure string as seconds.
        /// Accepts plain numbers (e.g. "120"), or suffixed values ("2m", "2min", "1.5m").
        /// </summary>
        public static bool TryParseExposureInput(string input, out TimeSpan result)
        {
            result = default;
            var trimmed = input.Trim();
            if (trimmed.Length == 0)
            {
                return false;
            }

            // Try "Nm" or "Nmin" suffix
            if (trimmed.EndsWith("min", StringComparison.OrdinalIgnoreCase))
            {
                if (double.TryParse(trimmed.AsSpan(0, trimmed.Length - 3), out var minutes) && minutes > 0)
                {
                    result = TimeSpan.FromMinutes(minutes);
                    return result.TotalSeconds is >= 1 and <= 3600;
                }
                return false;
            }

            if (trimmed.EndsWith('m') || trimmed.EndsWith('M'))
            {
                if (double.TryParse(trimmed.AsSpan(0, trimmed.Length - 1), out var minutes) && minutes > 0)
                {
                    result = TimeSpan.FromMinutes(minutes);
                    return result.TotalSeconds is >= 1 and <= 3600;
                }
                return false;
            }

            // Try "Ns" suffix or plain number (seconds)
            var numSpan = trimmed.EndsWith('s') || trimmed.EndsWith('S')
                ? trimmed.AsSpan(0, trimmed.Length - 1)
                : trimmed.AsSpan();

            if (double.TryParse(numSpan, out var seconds) && seconds >= 1 && seconds <= 3600)
            {
                result = TimeSpan.FromSeconds(seconds);
                return true;
            }

            return false;
        }
    }
}

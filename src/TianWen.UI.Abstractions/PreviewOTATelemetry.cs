using System.Collections.Immutable;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// Per-OTA telemetry snapshot for preview mode (no active session).
    /// Populated by <see cref="AppSignalHandler.PollPreviewTelemetry"/> from hub-connected drivers.
    /// Index matches <c>ActiveProfile.Data.OTAs</c>.
    /// </summary>
    public readonly record struct PreviewOTATelemetry(
        string OtaName,
        string CameraDisplayName,
        double CcdTempC,
        double SetpointC,
        double CoolerPowerPct,
        bool CoolerOn,
        int FocusPosition,
        double FocuserTempC,
        bool FocuserIsMoving,
        string FilterName,
        bool CameraConnected,
        bool FocuserConnected,
        bool FilterWheelConnected,
        bool UsesGainValue = false,
        bool UsesGainMode = false,
        short GainMin = 0,
        short GainMax = 0,
        short CurrentGain = 0,
        ImmutableArray<string> GainModes = default,
        // Sensor geometry + ROI rules of the connected camera, snapshotted here so the planetary ROI picker
        // (PiP + size presets) reads the REAL constraints off the render thread without touching the driver.
        // SensorWidth <= 0 means "no camera connected / not yet sampled" -> the picker uses a fallback.
        int SensorWidth = 0,
        int SensorHeight = 0,
        RoiConstraints RoiConstraints = default,
        // What the planetary panel may switch: the depths the camera streams in (empty: no choice) and its high-speed
        // readout.
        ImmutableArray<BitDepth> VideoBitDepths = default,
        bool CanFastReadout = false,
        // The wheel's slot in the beam (-1 while it turns or when there is no wheel) and every slot's filter as the wheel's
        // driver names them, which a filter change goes by, for the planetary panel's FILTER section (#1618).
        int FilterPosition = -1,
        ImmutableArray<string> FilterSlots = default,
        // Each slot's focus offset as the wheel reports it, beside FilterSlots, so the Equipment tab can show a wheel's own slots.
        ImmutableArray<int> FilterOffsets = default,
        // Arcseconds a pixel, unbinned, from the profile's focal length and the camera's photosite; NaN when either is unknown.
        // What a sequence's rotation light reads a planet's turn in (#1340).
        double PixelScaleArcsec = double.NaN)
    {
        /// <summary>The gain the camera stands at, or null when it has none or cannot say (<see cref="CameraReading.Gain"/>).</summary>
        public short? KnownGain => CurrentGain == short.MinValue ? null : CurrentGain;

        /// <summary>Default instance with NaN temperatures and no connections.</summary>
        public static readonly PreviewOTATelemetry Unknown = new PreviewOTATelemetry(
            "", "", double.NaN, double.NaN, double.NaN,
            false, FocuserPositions.None, double.NaN, false, "--",
            false, false, false);

        /// <summary>
        /// One OTA's telemetry from what its devices read, a device that is not connected read as <see langword="null"/>:
        /// ONE rule for every view's devices, read by its node and sent as its device states (P5b part 9 and P6 of
        /// docs/plans/hardware-in-the-server.md), this computer's included since its devices are its node's. The camera is named by its URI, as every device is
        /// (<see cref="DeviceBase.DisplayNameOf"/>), else by the OTA.
        /// </summary>
        public static PreviewOTATelemetry From(OTAData ota, CameraReading? camera, FocuserReading? focuser, FilterWheelReading? filterWheel) =>
            new PreviewOTATelemetry(
                OtaName: ota.Name,
                CameraDisplayName: DeviceBase.DisplayNameOf(ota.Camera) is { Length: > 0 } name ? name : ota.Name,
                CcdTempC: camera?.CcdTemperatureC ?? double.NaN,
                SetpointC: camera?.SetpointC ?? double.NaN,
                CoolerPowerPct: camera?.CoolerPowerPercent ?? double.NaN,
                CoolerOn: camera?.CoolerOn ?? false,
                FocusPosition: focuser?.Position ?? FocuserPositions.None,
                FocuserTempC: focuser?.TemperatureC ?? double.NaN,
                FocuserIsMoving: focuser?.IsMoving ?? false,
                FilterName: filterWheel?.FilterName ?? "--",
                CameraConnected: camera is not null,
                FocuserConnected: focuser is not null,
                FilterWheelConnected: filterWheel is not null,
                UsesGainValue: camera?.UsesGainValue ?? false,
                UsesGainMode: camera?.UsesGainMode ?? false,
                GainMin: camera?.GainMin ?? 0,
                GainMax: camera?.GainMax ?? 0,
                CurrentGain: camera?.Gain ?? 0,
                GainModes: camera?.GainModes ?? ImmutableArray<string>.Empty,
                SensorWidth: camera?.SensorWidth ?? 0,
                SensorHeight: camera?.SensorHeight ?? 0,
                RoiConstraints: camera?.RoiConstraints ?? default,
                VideoBitDepths: camera?.VideoBitDepths ?? [],
                CanFastReadout: camera?.CanFastReadout ?? false,
                FilterPosition: filterWheel?.Position ?? -1,
                FilterSlots: filterWheel?.Slots is { IsDefault: false } slots ? slots : [],
                FilterOffsets: filterWheel?.Offsets is { IsDefault: false } offsets ? offsets : [],
                PixelScaleArcsec: ota is { FocalLength: > 0, CameraPixelSizeUm: > 0 and var pixelUm } ? 206.264806 * pixelUm / ota.FocalLength : double.NaN);
    }
}

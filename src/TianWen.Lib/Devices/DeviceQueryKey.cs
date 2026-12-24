using System;
using System.Collections.Specialized;
using System.Globalization;
using System.Web;

namespace TianWen.Lib.Devices;

public enum DeviceQueryKey
{
    Latitude,
    Longitude,
    Elevation,
    Port,
    Baud,
    Gain,
    Offset,
    Host,
    DeviceNumber,
    Data,
    PulseGuideSource,
    ReverseDecAfterFlip,
    UseNeuralGuider,
    NeuralBlendFactor,
    PePeriodSeconds,
    PePeakTopeakArcsec,
    ReuseCalibration,
    AssumeDecOrthogonal,
    MaxCalibrationAttempts,
    MaxRecalibrationAttempts,
    CalibrationRetryDelaySeconds,
    NeuralSettleFailSafeFraction,
    FocuserInitialPosition,
    FocuserBestFocus,
    FocuserBacklashIn,
    FocuserBacklashOut,
    FocuserMinStep,
    ApiKey,
    PolarMisalignmentAzArcmin,
    PolarMisalignmentAltArcmin,
    DecPulseGoTo,

    /// <summary>
    /// Fake SkyWatcher only: milliseconds after <c>:J</c> before the controller reports the axis
    /// "running". Models firmware that answers a status query a moment late, the window in which a
    /// poller must still read "slewing" (GSS audit finding 2 for slews). Zero/absent = immediate.
    /// </summary>
    SlewStartLatencyMs,

    /// <summary>
    /// Fake OnStep only: <c>true</c> opens the port with a partial command already in the controller's command buffer,
    /// as another program or another family's discovery probe leaves it. The next command is read as its tail and
    /// answered with OnStep's unterminated <c>0</c>; a bare <c>#</c> ends it harmlessly.
    /// </summary>
    StaleCommandBuffer,

    /// <summary>
    /// Fake OnStep only: what <c>:hC#</c> (return home) comes to: <c>reached</c> (default, the <c>H</c> flag in <c>:GU#</c>
    /// after a moment), <c>fail</c> (the <c>F</c> flag) or <c>never</c> (neither, so the driver's timeout is what ends it).
    /// </summary>
    HomeOutcome,
    Alignment,
    HasCover,

    /// <summary>
    /// A Canon body's current WPD device id (the Windows device instance, which encodes the USB port), kept in the query
    /// while the path names the body by its serial (#1097). Transport state: refreshed from discovery when the cable moves.
    /// </summary>
    WpdDeviceId,

    /// <summary>
    /// A DSLR's Mirror lockup setting: each exposure is taken with the mirror raised first and left to settle, so its slap does
    /// not shake the start of the exposure. On unless false; how a body is asked for it is its driver's.
    /// </summary>
    MirrorLockup,

    /// <summary>
    /// A camera's White balance setting, for one that records a white balance with its raw (a DSLR or a mirrorless body): the
    /// connect fixes it at Daylight, so every frame is taken under the same one. On unless false.
    /// </summary>
    DaylightWhiteBalance,

    /// <summary>
    /// A camera's readout mode by the vendor's own name (a QHY294PROC's "11M MODE" or "47M MODE"), set on connect before
    /// the sensor's geometry is read, so every frame of a connection is taken in it. Absent keeps the mode the body has.
    /// </summary>
    ReadoutMode,

    /// <summary>
    /// How stable a serial device's port is, as discovery found it (#1090): <c>device</c> (the adapter reports a USB serial
    /// number, so it is the same device in any socket), <c>socket</c> (no serial; the USB socket names it, so a move to another
    /// socket loses it) or <c>name</c> (only the OS port name). Serial.Lib's <c>SerialIdentityKind</c>. Transport state: every
    /// discovery writes it afresh, so a profile never keeps an old value.
    /// </summary>
    PortIdentity,

    /// <summary>
    /// The serial port's own identity key, as Serial.Lib's <c>SerialPortInfo.IdentityKey</c> gives it
    /// (<c>usb:0403:6001:A10MOSEFA</c>, <c>socket:...</c> or <c>name:COM14</c>), beside <see cref="PortIdentity"/>. Transport
    /// state, written by discovery.
    /// </summary>
    PortKey,

    /// <summary>
    /// True where a person typed the port (a device's settings, <c>profile set-mount-port</c>), so a connect opens it as typed and
    /// does not look for <see cref="PortKey"/>. The key stays beside it: an id that ends in it is only recognised by it
    /// (<see cref="DeviceUriExtensions.ModelKey"/>), and without that no discovery would follow the device to its new port.
    /// Transport state: a discovery that finds the device writes its port afresh, and this goes.
    /// </summary>
    PortTyped,

    /// <summary>
    /// The firmware the device reported when discovery last saw it (#2040): a Skywatcher's motor board, a SkyGuider Pro's
    /// date code, an LX200/OnStep mount's <c>:GVN#</c>, a Gemini or QFOC board's version. EVIDENCE, never identity: an update
    /// changes it, so it is kept out of every device id and matched on by <c>FollowMovedPort</c>. Transport state, written by
    /// discovery.
    /// </summary>
    Firmware,
}

public static class DeviceQueryKeyExtensions
{
    extension(DeviceQueryKey key)
    {
        /// <summary>
        /// True if this key carries transport-level state (how to reach the device)
        /// rather than user-configured preferences. Transport params should be refreshed
        /// from discovery on reconcile (COM port swap, new DHCP lease, etc.) while
        /// user-config params must be preserved to avoid clobbering user edits like
        /// site coordinates or filter wheel slot names.
        /// </summary>
        public bool IsTransport => key switch
        {
            DeviceQueryKey.Port => true,
            DeviceQueryKey.Baud => true,
            DeviceQueryKey.Host => true,
            DeviceQueryKey.DeviceNumber => true,
            DeviceQueryKey.WpdDeviceId => true,
            DeviceQueryKey.PortIdentity => true,
            DeviceQueryKey.PortKey => true,
            DeviceQueryKey.PortTyped => true,
            DeviceQueryKey.Firmware => true,
            _ => false
        };

        public string Key => key switch
        {
            DeviceQueryKey.Latitude => "latitude",
            DeviceQueryKey.Longitude => "longitude",
            DeviceQueryKey.Elevation => "elevation",
            DeviceQueryKey.Port => "port",
            DeviceQueryKey.Baud => "baud",
            DeviceQueryKey.Gain => "gain",
            DeviceQueryKey.Offset => "offset",
            DeviceQueryKey.Host => "host",
            DeviceQueryKey.WpdDeviceId => "wpd",
            DeviceQueryKey.DeviceNumber => "deviceNumber",
            DeviceQueryKey.Data => "data",
            DeviceQueryKey.PulseGuideSource => "pulseGuideSource",
            DeviceQueryKey.ReverseDecAfterFlip => "reverseDecAfterFlip",
            DeviceQueryKey.UseNeuralGuider => "useNeuralGuider",
            DeviceQueryKey.NeuralBlendFactor => "neuralBlendFactor",
            DeviceQueryKey.PePeriodSeconds => "pePeriodSeconds",
            DeviceQueryKey.PePeakTopeakArcsec => "pePeakTopeakArcsec",
            DeviceQueryKey.ReuseCalibration => "reuseCalibration",
            DeviceQueryKey.AssumeDecOrthogonal => "assumeDecOrthogonal",
            DeviceQueryKey.MaxCalibrationAttempts => "maxCalibrationAttempts",
            DeviceQueryKey.MaxRecalibrationAttempts => "maxRecalibrationAttempts",
            DeviceQueryKey.CalibrationRetryDelaySeconds => "calibrationRetryDelaySeconds",
            DeviceQueryKey.NeuralSettleFailSafeFraction => "neuralSettleFailSafeFraction",
            DeviceQueryKey.FocuserInitialPosition => "focuserInitialPosition",
            DeviceQueryKey.FocuserBestFocus => "focuserBestFocus",
            DeviceQueryKey.FocuserBacklashIn => "focuserBacklashIn",
            DeviceQueryKey.FocuserBacklashOut => "focuserBacklashOut",
            DeviceQueryKey.FocuserMinStep => "focuserMinStep",
            DeviceQueryKey.ApiKey => "apiKey",
            DeviceQueryKey.PolarMisalignmentAzArcmin => "polarMisalignmentAzArcmin",
            DeviceQueryKey.PolarMisalignmentAltArcmin => "polarMisalignmentAltArcmin",
            DeviceQueryKey.DecPulseGoTo => "decPulseGoto",
            DeviceQueryKey.SlewStartLatencyMs => "slewStartLatencyMs",
            DeviceQueryKey.StaleCommandBuffer => "staleCommandBuffer",
            DeviceQueryKey.HomeOutcome => "homeOutcome",
            DeviceQueryKey.Alignment => "alignment",
            DeviceQueryKey.HasCover => "hasCover",
            DeviceQueryKey.MirrorLockup => "mirrorLockup",
            DeviceQueryKey.DaylightWhiteBalance => "daylightWhiteBalance",
            DeviceQueryKey.ReadoutMode => "readoutMode",
            DeviceQueryKey.PortIdentity => "portIdentity",
            DeviceQueryKey.PortKey => "portKey",
            DeviceQueryKey.PortTyped => "portTyped",
            DeviceQueryKey.Firmware => "firmware",
            _ => key.ToString().ToLowerInvariant()
        };
    }

    /// <summary>
    /// Query key for a named filter slot (1-based), e.g. "filter1", "filter2".
    /// </summary>
    public static string FilterKey(int slotNumber) => $"filter{slotNumber.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Query key for a filter's focus offset (1-based), e.g. "offset1", "offset2".
    /// Distinct from <see cref="DeviceQueryKey.Offset"/> which is the camera ADC offset.
    /// </summary>
    public static string FilterOffsetKey(int slotNumber) => $"offset{slotNumber.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Classify a raw query key string as transport-level. Used by URI reconcile
    /// when the <see cref="DeviceQueryKey"/> enum doesn't have a matching entry
    /// (e.g. dynamic filter slot keys "filter3" default to user-config).
    /// </summary>
    public static bool IsTransportKey(string rawKey)
    {
        // Case-insensitive match against the Key strings of transport enum members.
        foreach (DeviceQueryKey k in Enum.GetValues<DeviceQueryKey>())
        {
            if (k.IsTransport && string.Equals(k.Key, rawKey, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    extension(NameValueCollection query)
    {
        public string? QueryValue(DeviceQueryKey key) => query[key.Key];
    }

    extension(Uri uri)
    {
        public string? QueryValue(DeviceQueryKey key) => HttpUtility.ParseQueryString(uri.Query)[key.Key];

        /// <summary>
        /// Returns a copy of <paramref name="uri"/> with the given query keys upserted (added when
        /// missing, replaced when present). Other query keys are preserved unchanged. Pass
        /// <c>null</c> as a value to remove the key. Useful for writing back driver-discovered
        /// or session-inferred state (filter focus offsets, backlash estimates, ...) without
        /// disturbing user-edited keys on the same URI.
        /// </summary>
        public Uri WithQueryValues(params ReadOnlySpan<(string Key, string? Value)> updates)
        {
            if (updates.Length == 0)
            {
                return uri;
            }

            var query = HttpUtility.ParseQueryString(uri.Query);
            foreach (var (key, value) in updates)
            {
                if (value is null)
                {
                    query.Remove(key);
                }
                else
                {
                    query[key] = value;
                }
            }

            var builder = new UriBuilder(uri) { Query = query.ToQueryString() };
            return builder.Uri;
        }
    }
}

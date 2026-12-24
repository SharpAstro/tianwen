using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Lib.Imaging;

namespace TianWen.Lib.Devices.DAL;

internal abstract partial class DALCameraDriver<TDevice, TDeviceInfo> : DALDeviceDriverBase<TDevice, TDeviceInfo>, ICameraDriver
    where TDevice : DeviceBase
    where TDeviceInfo : struct, ICMOSNativeInterface
{
    protected record class NativeBuffer(nint Pointer, int Size);

    const int IMAGE_STATE_NO_IMG = 0;
    const int IMAGE_STATE_READY_TO_DOWNLOAD = 1;
    const int IMAGE_STATE_DOWNLOADED = 2;

    /// <summary>
    /// The camera's settings as one immutable holder, replaced by reference (#1598): a reader on any thread sees one whole
    /// set, never fields torn between two, and a reopen or a reset never publishes the power-on defaults on the way.
    /// </summary>
    private sealed class SettingsHolder(CameraSettings value, int revision = 0)
    {
        public CameraSettings Value { get; } = value;

        /// <summary>How many times the settings were replaced before this holder.</summary>
        public int Revision { get; } = revision;
    }

    private SettingsHolder _settingsHolder = new(default);

    /// <summary>
    /// How many times the settings were changed. A stream pass can fall between any two changes, so a test that two fields
    /// are set as one change reads it before and after (#2760).
    /// </summary>
    internal int SettingsRevision => Volatile.Read(ref _settingsHolder).Revision;

    /// <summary>One whole snapshot of the settings; a method that reads more than one field takes it once.</summary>
    private CameraSettings Settings => Volatile.Read(ref _settingsHolder).Value;

    /// <summary>
    /// Changes the settings by compare-and-swap: the new holder is built into a local outside the exchange and a lost race
    /// builds again from the winner's settings, so a setter that lands during a recovery is kept.
    /// </summary>
    private void UpdateSettings(Func<CameraSettings, CameraSettings> change)
    {
        while (true)
        {
            var current = Volatile.Read(ref _settingsHolder);
            var next = new SettingsHolder(change(current.Value), current.Revision + 1);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _settingsHolder, next, current), current))
            {
                return;
            }
        }
    }

    private void PublishSettings(CameraSettings settings) => Volatile.Write(ref _settingsHolder, new SettingsHolder(settings));

    /// <summary>The settings the running exposure was started with, one whole holder swapped by reference like <see cref="_settingsHolder"/> (#1598).</summary>
    private SettingsHolder _exposureHolder = new(default);
    private CameraSettings ExposureSettings => Volatile.Read(ref _exposureHolder).Value;
    private ExposureData? _exposureData;

    /// <summary>
    /// Frames started since this camera was opened; -1 until the first one. Reset in
    /// <see cref="InitCamera"/>, which runs on every connect, so it counts per OPEN and not per
    /// process: re-opening the same body starts again at 0, which is the whole point of it.
    /// </summary>
    /// <remarks>
    /// <para>Incremented when an exposure STARTS rather than when it is read out, so the ordinal is
    /// fixed for the whole exposure and is already answerable while the frame is in flight. A frame
    /// that starts and then fails to read out therefore consumes its number, which is the honest
    /// record of what the camera was asked to do.</para>
    /// <para>Counting here and not in each concrete driver is what makes it true for ZWO and QHY
    /// alike; see <see cref="ICameraDriver.FrameSequence"/> for why it exists at all.</para>
    /// </remarks>
    private long _frameSequence = -1;

    /// <summary>
    /// What the SENSOR says about its own geometry, in unbinned photosites from the readout origin,
    /// read once per connect. Null when the body declares none, which is the common case.
    /// </summary>
    private Geometry.PixelRect? _sensorEffectiveArea;

    /// <summary>The shielded strip in the same coordinates, null when the body exposes none.</summary>
    private Geometry.PixelRect? _sensorOverscanArea;

    /// <summary>The readout mode the geometry was read in, for a video frame's <c>READOUTM</c>; null on a single-mode body.</summary>
    private string? _readoutModeName;
    private IReadOnlySet<BitDepth> _supportedBitDepth = ImmutableHashSet.Create<BitDepth>();

    /// <summary>
    /// Camera state
    /// </summary>
    private volatile CameraState _camState = CameraState.Idle;
    private int _pulseGuideDirections;

    /// <summary>
    /// Holds a native (COM) buffer that can be filled by the native ASI SDK.
    /// </summary>
    private NativeBuffer? _nativeBuffer;

    // Initialise variables to hold values required for functionality tested by Conform

    private int _camImageReady = 0;
    private Imaging.Channel? _camImageArray;
    private readonly System.Collections.Concurrent.ConcurrentBag<float[,]> _freeBuffers = [];
    private readonly ITimer?[] _pulseGuiderTimers = new ITimer?[4];

    public DALCameraDriver(TDevice device, IServiceProvider serviceProvider) : base(device, serviceProvider)
    {
    }

    private Imaging.AdcResolution? AdcDepth { get; set; }

    public bool CanGetCoolerPower { get; private set; }

    public bool CanGetCoolerOn { get; private set; }

    public bool CanSetCoolerOn { get; private set; }

    public bool CanGetHeatsinkTemperature { get; private set; }

    public bool CanGetCCDTemperature { get; private set; }

    public bool CanSetCCDTemperature { get; private set; }

    public bool CanStopExposure { get; } = true;

    public bool CanAbortExposure { get; } = true;

    public bool CanFastReadout { get; private set; }

    public bool CanSetBitDepth => _supportedBitDepth.Count > 1;

    public bool CanPulseGuide { get; private set; }

    /// <summary>
    /// Matches <see cref="CanPulseGuide"/>: an ST-4 port is four independent relay lines, and this
    /// driver already keys its stop timers per DIRECTION (<c>_pulseGuiderTimers[(int)direction]</c>)
    /// with the in-flight set held as a CAS'd bitmask, so a diagonal pulse needs nothing new.
    /// </summary>
    public bool CanPulseGuideSimultaneously => CanPulseGuide;

    public bool UsesGainValue { get; private set; }

    public bool UsesGainMode => false;

    public bool UsesOffsetValue { get; private set; }

    public bool UsesOffsetMode => false;

    public double PixelSizeX { get; private set; } = double.NaN;

    public double PixelSizeY { get; private set; } = double.NaN;

    public short MaxBinX { get; private set; }

    public short MaxBinY { get; private set; }

    public int CameraXSize { get; private set; } = int.MinValue;

    public int CameraYSize { get; private set; } = int.MinValue;

    public ValueTask<BitDepth?> GetBitDepthAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Connected ? (BitDepth?)Settings.BitDepth : null);

    public ValueTask SetBitDepthAsync(BitDepth? value, CancellationToken cancellationToken = default)
    {
        if (Connected && value is { } bitDepth && _supportedBitDepth.Contains(bitDepth))
        {
            UpdateSettings(s => s with { BitDepth = bitDepth });
        }
        return ValueTask.CompletedTask;
    }

    public abstract double ExposureResolution { get; }

    protected abstract Exception NotConnectedException();

    protected abstract Exception OperationalException(CMOSErrorCode errorCode, string message);

    public int BinX
    {
        get
        {
            if (!Connected)
            {
                throw NotConnectedException();
            }
            return Settings.BinX;
        }

        set
        {
            if (Connected && value >= 1 && value <= MaxBinX && value <= MaxBinY && value <= byte.MaxValue)
            {
                UpdateSettings(s => RebinnedToFullFrame(s with { BinX = (byte)value }, value));
            }
        }
    }

    /// <summary>
    /// Rescales the region of interest to the full frame AT THE NEW BIN.
    /// </summary>
    /// <remarks>
    /// <para><b>Width and Height are in BINNED pixels, and changing the bin without rescaling them
    /// asks the sensor for a region it does not have.</b> The ROI is set at exposure time as
    /// <c>SetROIFormat(Width, Height, BinX, ...)</c>, so a body connected at 3856 x 2180 and then
    /// switched to bin 2 asked for 3856 x 2180 BINNED pixels, which is four times the binned sensor.
    /// Measured on a Uranus-C: the frame came back at the full 3856 x 2180 with only the valid
    /// quarter populated and the rest zero, and nothing failed. A bias taken that way read a mean of
    /// 8.2 ADU against the correct 32.5, purely because three quarters of it was zero.</para>
    /// <para>Resetting to the full binned frame is the least surprising behaviour and matches what a
    /// caller changing only the bin means. A caller that wants a sub-frame sets
    /// <see cref="NumX"/>/<see cref="NumY"/> AFTER the bin, which is the ASCOM ordering anyway,
    /// since those are expressed in binned pixels and their meaning changes with the bin.</para>
    /// <para>The start position is reset with them: an offset valid at bin 1 can sit outside the
    /// binned sensor entirely.</para>
    /// </remarks>
    private CameraSettings RebinnedToFullFrame(CameraSettings settings, int bin)
        => settings with
        {
            Width = _deviceInfo.MaxWidth / bin,
            Height = _deviceInfo.MaxHeight / bin,
            StartX = 0,
            StartY = 0
        };

    public int BinY
    {
        get
        {
            if (!Connected)
            {
                throw NotConnectedException();
            }
            return Settings.BinY;
        }

        set
        {
            if (Connected && value >= 1 && value <= MaxBinX && value <= MaxBinY && value <= byte.MaxValue)
            {
                UpdateSettings(s => RebinnedToFullFrame(s with { BinY = (byte)value }, value));
            }
        }
    }

    public int StartX
    {
        get
        {
            if (!Connected)
            {
                throw NotConnectedException();
            }
            return Settings.StartX;
        }

        set
        {
            if (!Connected)
            {
                throw NotConnectedException();
            }
            else if (value >= 0 && value * BinX < CameraXSize)
            {
                UpdateSettings(s => s with { StartX = value });
            }
            else
            {
                throw new ArgumentOutOfRangeException(nameof(value), "StartX must be between 0 and Camera size (binned)");
            }
        }
    }

    public int StartY
    {
        get
        {
            if (!Connected)
            {
                throw NotConnectedException();
            }

            return Settings.StartY;
        }

        set
        {
            if (!Connected)
            {
                throw NotConnectedException();
            }
            else if (value >= 0 && value * BinY < CameraYSize)
            {
                UpdateSettings(s => s with { StartY = value });
            }
            else
            {
                throw new ArgumentOutOfRangeException(nameof(value), "StartY must be between 0 and Camera size (binned)");
            }
        }
    }

    public int NumX
    {
        get
        {
            if (!Connected)
            {
                throw NotConnectedException();
            }

            // Width, not Height. Both accessors returned Height, so NumX reported the frame's height
            // on every non-square sensor and a caller reading it back got a square ROI.
            return Settings.Width;
        }

        set
        {
            if (!Connected)
            {
                throw NotConnectedException();
            }
            // <=, not <. The bound is inclusive: the whole point of a binned full frame is that
            // value * BinX EQUALS the sensor width, so the strict test rejected precisely the most
            // common ROI there is (1928 x 2 == 3856 on an IMX585 at bin 2) and left no way to ask
            // for the full binned frame at all.
            else if (value >= 1 && value * BinX <= CameraXSize)
            {
                UpdateSettings(s => s with { Width = value });
            }
            else
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Width must be between 1 and Camera size (binned)");
            }
        }
    }

    public int NumY
    {
        get
        {
            if (!Connected)
            {
                throw NotConnectedException();
            }
            return Settings.Height;
        }

        set
        {
            if (!Connected)
            {
                throw NotConnectedException();
            }
            // <=, not <; see NumX for why the strict bound made a full binned frame unreachable.
            else if (value >= 1 && value * BinY <= CameraYSize)
            {
                UpdateSettings(s => s with { Height = value });
            }
            else
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Height must be between 1 and Camera size (binned)");
            }
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One change to the settings, which the stream reads whole once a pass, so it sees the old size or the new one and never
    /// the new width with the old height (#2760). A size that does not fit changes neither.
    /// </remarks>
    public void SetFrameSize(int width, int height)
    {
        if (!Connected)
        {
            throw NotConnectedException();
        }
        // <=, not <; see NumX for why the strict bound made a full binned frame unreachable.
        if (width < 1 || width * BinX > CameraXSize)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be between 1 and Camera size (binned)");
        }
        if (height < 1 || height * BinY > CameraYSize)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be between 1 and Camera size (binned)");
        }

        UpdateSettings(s => s with { Width = width, Height = height });
    }

    public int OffsetMin { get; private set; }

    public int OffsetMax { get; private set; }

    public short GainMin { get; private set; } = short.MinValue;

    public short GainMax { get; private set; } = short.MinValue;

    public IReadOnlyList<string> Offsets => throw new InvalidOperationException($"{nameof(Offsets)} is not supported");

    public DateTimeOffset? LastExposureStartTime => _exposureData?.StartTime;

    public TimeSpan? LastExposureDuration => _exposureData?.ActualDuration;

    public FrameType LastExposureFrameType => _exposureData?.FrameType ?? FrameType.None;

    public virtual string? SensorModelName => _deviceInfo.SensorModel;

    public SensorType SensorType { get; private set; }

    public int BayerOffsetX { get; private set; } = int.MinValue;

    public int BayerOffsetY { get; private set; } = int.MinValue;

    public IReadOnlyList<string> ReadoutModes
    {
        get
        {
            using var sdk = EnterSdk();
            return sdk.Entered ? _deviceInfo.ReadoutModes : [];
        }
    }

    public ValueTask<string?> GetReadoutModeAsync(CancellationToken cancellationToken = default)
    {
        using var sdk = EnterSdk();
        return ValueTask.FromResult(sdk.Entered && _deviceInfo.ReadoutModes is { Count: > 0 } modes && _deviceInfo.ReadoutMode is var mode && mode >= 0 && mode < modes.Count
            ? modes[mode]
            : null);
    }

    /// <summary>
    /// Switches the readout mode and reads the sensor's geometry again, since a mode can change it (a QHY294PROC's 47M mode
    /// is 8432 x 5648 at 2.315 um, its 11M mode 4212 x 2850 at 4.63 um). The frame goes back to the whole sensor at bin 1;
    /// gain, offset and the cooler are the body's and stay where they were. Refused during an exposure or a stream.
    /// </summary>
    public ValueTask SetReadoutModeAsync(string? value, CancellationToken cancellationToken = default)
    {
        if (value is not { Length: > 0 })
        {
            return ValueTask.CompletedTask;
        }

        using var sdk = EnterSdk();
        if (!sdk.Entered)
        {
            throw NotConnectedException();
        }

        var index = CameraReadoutMode.Find(_deviceInfo.ReadoutModes, value);
        if (index == _deviceInfo.ReadoutMode)
        {
            return ValueTask.CompletedTask;
        }
        if (_camState is not CameraState.Idle || Volatile.Read(ref _videoActive) == 1)
        {
            throw new InvalidOperationException($"The readout mode cannot change while the camera is {(_camState is CameraState.Idle ? "streaming" : _camState.ToString().ToLowerInvariant())}");
        }
        if (!_deviceInfo.TrySetReadoutMode(index))
        {
            throw OperationalException(CMOSErrorCode.GeneralError, $"The camera refused readout mode {value}");
        }

        // By compare-and-swap, so a bit depth or fast readout set while the geometry is read is kept (#1598).
        UpdateSettings(s => ReadSensorGeometry(s.BitDepth, s.FastReadout));
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> GetFastReadoutAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Connected && CanFastReadout && Settings.FastReadout);

    public ValueTask SetFastReadoutAsync(bool value, CancellationToken cancellationToken = default)
    {
        if (Connected && CanFastReadout)
        {
            UpdateSettings(s => s with { FastReadout = value });
        }
        return ValueTask.CompletedTask;
    }

    public int MaxADU => Connected ? MaxAduFor(Settings.BitDepth) : int.MinValue;

    /// <summary>
    /// The full scale a frame read out in <paramref name="bitDepth"/> declares: ONE rule for a single exposure, whose depth
    /// is the camera's setting, and a video stream, whose depth is its own (<see cref="VideoCaptureOptions.BitDepth"/>). A
    /// stream stamping the camera's full scale instead declared a 12-bit sensor's 4095 on an 8-bit frame, which the live
    /// stack then divided down to a sixteenth of its brightness.
    /// </summary>
    private int MaxAduFor(BitDepth bitDepth)
    {
        if (bitDepth.IsIntegral && bitDepth.BitSize is { } bitSize and > 0)
        {
            return bitSize switch
            {
                8 => byte.MaxValue,
                // WHERE the converter's levels sit in the 16-bit word, which the ADC depth does
                // not say and the two vendors do not agree on. TianWen never shifts a delivered
                // buffer either way, so this only decides what saturation is DECLARED.
                //
                // Native scale (16383 for the 14-bit ASI533MC Pro) is the ZWO and QHY answer: the
                // SDK hands over the converter's own values. Player One hands over the same bits
                // LEFT-ALIGNED, so a 12-bit Uranus-C spans 0..65520 in steps of 16 and the native
                // reading is 16x too small; measured over the archive 2026-09-23, and SharpCap's
                // own Uranus-C captures carry the same quantum, so it is the SDK's doing rather
                // than any one consumer's. ICMOSNativeInterface.DeliversContainerScaledPixels is
                // the SDK saying which it is, defaulting to native so a binding that has not been
                // taught it behaves as before.
                //
                // (N.I.N.A.'s FITS files from the same cameras span [0, 65532] only because
                // N.I.N.A. multiplies on recording; do not infer the SDK's delivered scale from
                // N.I.N.A. files -- for those, the container full-scale
                // BitDepthEx.UnsignedFullScale is the right divisor, see the dataset builder.)
                // Bits <= 16 also guards the (int) cast against a nonsense >16-bit ADC report.
                16 => _deviceInfo.DeliversContainerScaledPixels
                    ? ushort.MaxValue
                    : AdcDepth is { Bits: <= 16 } adcDepth ? (int)adcDepth.FullScaleAdu : ushort.MaxValue,
                _ => int.MinValue
            };
        }
        return int.MinValue;
    }

    public double ElectronsPerADU { get; private set; } = double.NaN;

    public double FullWellCapacity => ElectronsPerADU * MaxADU;

    public Imaging.Channel? ImageData
    {
        get
        {
            switch (Interlocked.CompareExchange(ref _camImageReady, IMAGE_STATE_DOWNLOADED, IMAGE_STATE_READY_TO_DOWNLOAD))
            {
                case IMAGE_STATE_NO_IMG:
                    throw new InvalidOperationException("Call to ImageArray before the first image has been taken!");

                case IMAGE_STATE_READY_TO_DOWNLOAD:
                    _camState = CameraState.Download;

                    return DownloadImage(ExposureSettings);
            }

            return _camImageArray;
        }
    }

    public void ReleaseImageData()
    {
        _camImageArray = null;
    }

    /// <summary>
    /// Passes on what the SDK answered, noting where a refusal says that the camera itself is gone: unplugged, or back from that as one the SDK does not
    /// know as open, for the next connect to open again (<see cref="IDeviceDriver.ConnectionLost"/>). One library says so in every answer and another only
    /// of the exposure's status, so a refusal with another reason asks for that as well. Inside an SDK scope, as every call.
    /// </summary>
    private CMOSErrorCode Heard(CMOSErrorCode answer)
    {
        if (answer is not CMOSErrorCode.Success && (SaysGone(answer) ? answer : _deviceInfo.GetExposureStatus(out _)) is var said && SaysGone(said))
        {
            NoteConnectionLost($"its SDK answers {said}");
        }
        return answer;

        static bool SaysGone(CMOSErrorCode code) => code is CMOSErrorCode.CameraRemoved or CMOSErrorCode.CameraClosed or CMOSErrorCode.InvalidId;
    }

    /// <summary>
    /// What the open camera's SDK says a control stands at. One it does not say is a fault and never a value, so that a resilient call asks again
    /// (<c>docs/architecture/driver-resilience.md</c>). A camera that is closed, or closing, is not asked and keeps <paramref name="whereNotOpen"/>.
    /// </summary>
    private ValueTask<T> ReadControlAsync<T>(CMOSControlType control, string what, T whereNotOpen, Func<int, T> convert)
    {
        using var sdk = EnterSdk();
        if (!sdk.Entered)
        {
            return ConnectionLost ? ValueTask.FromException<T>(ConnectionGone()) : ValueTask.FromResult(whereNotOpen);
        }
        if (Heard(_deviceInfo.GetControlValue(control, out var value, out _)) is var code and not CMOSErrorCode.Success)
        {
            return ValueTask.FromException<T>(new IOException($"Could not read the {what} of {_device.DisplayName}: its SDK answered {code}",
                OperationalException(code, $"Failed to read {control}, with error code {code}")));
        }
        return ValueTask.FromResult(convert(value));
    }

    /// <summary>The gain; <see cref="short.MinValue"/> where the camera has none, is not open, or stands at one outside the range it names.</summary>
    public ValueTask<short> GetGainAsync(CancellationToken cancellationToken = default)
        => UsesGainValue
            ? ReadControlAsync(CMOSControlType.Gain, "gain", short.MinValue, gain => gain >= GainMin && gain <= GainMax ? (short)gain : short.MinValue)
            : ValueTask.FromResult(short.MinValue);

    public ValueTask SetGainAsync(short value, CancellationToken cancellationToken = default)
    {
        using var sdk = EnterSdk();
        if (!sdk.Entered)
        {
            throw NotConnectedException();
        }
        else if (value < GainMin || value > GainMax || Heard(_deviceInfo.SetControlValue(CMOSControlType.Gain, value)) is not CMOSErrorCode.Success)
        {
            ThrowIfConnectionLost();
            throw new ArgumentOutOfRangeException(nameof(value), value, $"Gain must be between {GainMin} and {GainMax} inclusive");
        }
        return ValueTask.CompletedTask;
    }

    public IReadOnlyList<string> Gains => throw new InvalidOperationException("Gains is not supported");

    /// <summary>The offset, as <see cref="GetGainAsync"/> the gain, with <see cref="int.MinValue"/>.</summary>
    public ValueTask<int> GetOffsetAsync(CancellationToken cancellationToken = default)
        => UsesOffsetValue
            ? ReadControlAsync(CMOSControlType.BlackLevel, "offset", int.MinValue, offset => offset >= OffsetMin && offset <= OffsetMax ? offset : int.MinValue)
            : ValueTask.FromResult(int.MinValue);

    public ValueTask SetOffsetAsync(int value, CancellationToken cancellationToken = default)
    {
        using var sdk = EnterSdk();
        if (!sdk.Entered)
        {
            throw NotConnectedException();
        }
        else if (value < OffsetMin || value > OffsetMax || Heard(_deviceInfo.SetControlValue(CMOSControlType.BlackLevel, value)) is not CMOSErrorCode.Success)
        {
            ThrowIfConnectionLost();
            throw new ArgumentOutOfRangeException(nameof(value), value, $"Offset must be between {OffsetMin} and {OffsetMax} inclusive");
        }
        return ValueTask.CompletedTask;
    }

    private void SetImageReadyToDownload(TimeSpan? actualDuration)
    {
        if (Interlocked.CompareExchange(ref _camImageReady, IMAGE_STATE_READY_TO_DOWNLOAD, IMAGE_STATE_NO_IMG) is IMAGE_STATE_NO_IMG
                                    && _exposureData is { } data
                                    && !data.ActualDuration.HasValue
                                )
        {
            _exposureData = data with { ActualDuration = actualDuration ?? data.IntendedDuration };
        }
    }


    /// <summary>
    /// The vendor's own SDK step (<see cref="InitSdkAsync"/>), then the camera read and set up, both inside the connect, so
    /// an initialisation that throws fails the connect and closes the SDK handle it opened. Run from the connected event,
    /// as it was, a throw left the handle open and the driver connected: every later connect opened the same camera a
    /// second time and got an unusable handle (a miniCAM8 that lost its 12 V answered no pixel format at all until the node
    /// was restarted, 2026-10-29). Sealed, so a vendor cannot override it and skip the set-up: its step is the hook.
    /// </summary>
    protected sealed override async ValueTask<bool> InitDeviceAsync(CancellationToken cancellationToken)
    {
        if (!await InitSdkAsync(cancellationToken))
        {
            return false;
        }

        // Opened again after its connection was lost, the camera keeps the settings its owner published, as it does over a reset
        // (FindAgainAndRestoreAsync). The exposure that was under way is gone with the handle it was started on.
        InitCamera(publishSettings: !IsReopening);
        Interlocked.Exchange(ref _camImageReady, IMAGE_STATE_NO_IMG);
        _camState = CameraState.Idle;
        return true;
    }

    /// <summary>
    /// The vendor SDK's own initialisation of an opened camera, run before the camera is read and set up. False refuses the
    /// connect, which then closes what it opened.
    /// </summary>
    protected virtual ValueTask<bool> InitSdkAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);

    private void InitCamera(bool publishSettings = true)
    {
        // The URI's readout mode is set FIRST, since a mode decides the geometry read below. A name the body does not have
        // is logged and the body's own mode kept, so a profile from another camera never fails a connect.
        if (_device.Query.QueryValue(DeviceQueryKey.ReadoutMode) is { Length: > 0 } wanted)
        {
            var index = CameraReadoutMode.IndexOf(_deviceInfo.ReadoutModes, wanted);
            if (index < 0)
            {
                Logger.LogWarning("{Camera} has no readout mode {Mode} (it has {Modes}); keeping its own", _device.DisplayName, wanted,
                    _deviceInfo.ReadoutModes.Count > 0 ? string.Join(", ", _deviceInfo.ReadoutModes) : "one");
            }
            else if (index != _deviceInfo.ReadoutMode && !_deviceInfo.TrySetReadoutMode(index))
            {
                Logger.LogWarning("{Camera} refused readout mode {Mode}; keeping its own", _device.DisplayName, wanted);
            }
        }

        // update supported bidepth set
        {
            var supported = new HashSet<BitDepth>();

            foreach (var pixelFormat in _deviceInfo.SupportedPixelDataFormats)
            {
                if (pixelFormat.ToBitDepth() is { } bitDepth)
                {
                    supported.Add(bitDepth);
                }
            }

            _ = Interlocked.Exchange(ref _supportedBitDepth, supported);
        }

        var highestPossibleBitDepth = _supportedBitDepth.Where(x => x.IsIntegral).OrderByDescending(x => x.BitSize).FirstOrDefault();
        if (!highestPossibleBitDepth.IsIntegral)
        {
            throw new InvalidOperationException(
                $"{_device.DisplayName} answers no integral pixel format, so its SDK handle is not usable; unplug and reconnect the camera");
        }
        var fullFrame = ReadSensorGeometry(highestPossibleBitDepth, fastReadout: false);
        if (publishSettings)
        {
            // A connect starts from the whole sensor at bin 1. A recovery leaves the published settings alone, so no reader
            // sees the power-on default in the middle of it (#1598).
            PublishSettings(fullFrame);
        }

        var isCoolerCam = _deviceInfo.HasCooler;
        CanSetCCDTemperature = isCoolerCam;
        CanGetCoolerPower = isCoolerCam;
        CanGetCoolerOn = isCoolerCam;
        CanSetCoolerOn = isCoolerCam;
        CanPulseGuide =  _deviceInfo.HasST4Port;

        // HeatSinkTemperature is not available for DAL cameras
        CanGetHeatsinkTemperature = false;

        try
        {
            CanGetCCDTemperature = _deviceInfo.GetControlValue(CMOSControlType.TemperatureDeci, out _, out _) is CMOSErrorCode.Success;
        }
        catch
        {
            CanGetCCDTemperature = false;
        }

        ElectronsPerADU = _deviceInfo.ElectronPerADU is var elecPerADU and > 0f ? elecPerADU : double.NaN;

        CanFastReadout = _deviceInfo.TryGetControlRange(CMOSControlType.HighSpeedMode, out _, out _);

        SetpointRangeC = isCoolerCam && _deviceInfo.TryGetControlRange(CMOSControlType.TargetTemperature, out var coldest, out var warmest)
            ? (coldest, warmest)
            : null;

        // min max offset and gain
        if (_deviceInfo.TryGetControlRange(CMOSControlType.BlackLevel, out var offsetMin, out var offsetMax))
        {
            OffsetMin = offsetMin;
            OffsetMax = offsetMax;
            UsesOffsetValue = true;
        }
        else
        {
            UsesOffsetValue = false;
            OffsetMin = int.MinValue;
            OffsetMax = int.MinValue;
        }

        if (_deviceInfo.TryGetControlRange(CMOSControlType.Gain, out var gainMin, out var gainMax))
        {
            GainMin = gainMin <= short.MaxValue ? (short)gainMin : short.MinValue;
            GainMax = gainMax <= short.MaxValue ? (short)gainMax : short.MaxValue;
            UsesGainValue = true;
        }
        else
        {
            UsesGainValue = false;
            GainMin = short.MinValue;
            GainMax = short.MinValue;
        }

        // A fresh open is a fresh sequence: this runs on every connect, and the first frames after an
        // open are exactly what the number exists to identify.
        Interlocked.Exchange(ref _frameSequence, -1);

        var initControlValues = new Dictionary<CMOSControlType, int>
        {
            [CMOSControlType.Flip] = 0,
            [CMOSControlType.Gamma] = 50,
            [CMOSControlType.HighSpeedMode] = Convert.ToInt32(Settings.FastReadout),
            [CMOSControlType.MonoBin] = 0,
            [CMOSControlType.HardwareBin] = 0,
            [CMOSControlType.PatternAdjust] = 0,
            [CMOSControlType.BandwidthOverload] = 50,
            [CMOSControlType.EnableDDR] = 1,
            [CMOSControlType.Gain] = (int)MathF.FusedMultiplyAdd(GainMax - GainMin, 0.4f, GainMin),
            [CMOSControlType.BlackLevel] = (int)MathF.FusedMultiplyAdd(OffsetMax - OffsetMin, 0.1f, OffsetMin),
        };

        foreach (var pair in initControlValues)
        {
            // One list for every vendor, and each maps a different subset, so a refusal is expected
            // and ignored. A vendor refuses by code (InvalidControlType), never by throwing, which would
            // fail the connect: VendorControlContractTests.
            _ = _deviceInfo.SetControlValue(pair.Key, pair.Value);
        }

        SetNeutralWhiteBalance();
    }

    /// <summary>
    /// Reads what the readout mode decides: the frame size, the photosite, the converter's depth, the bins, the colour
    /// filter's phase and the lit and shielded areas. The frame goes back to the whole sensor at bin 1. Asked on connect
    /// and after a readout mode changes, never per frame.
    /// </summary>
    private CameraSettings ReadSensorGeometry(BitDepth bitDepth, bool fastReadout)
    {
        short maxBin = 0;
        foreach (var supportedBin in _deviceInfo.SupportedBins)
        {
            if (supportedBin is 0)
            {
                break;
            }
            else if (supportedBin is <= short.MaxValue)
            {
                maxBin = Math.Max(maxBin, (short)supportedBin);
            }
        }
        MaxBinX = maxBin;
        MaxBinY = maxBin;

        if (_deviceInfo.BayerPattern is BayerPattern.Monochrome)
        {
            BayerOffsetX = 0;
            BayerOffsetY = 0;
            SensorType = SensorType.Monochrome;
        }
        else
        {
            (BayerOffsetX, BayerOffsetY) = _deviceInfo.BayerPattern.GetOffsets();
            SensorType = SensorType.RGGB;
        }

        var fullFrame = new CameraSettings(0, 0, CameraXSize = _deviceInfo.MaxWidth, CameraYSize = _deviceInfo.MaxHeight, 1, 1, bitDepth, fastReadout);
        PixelSizeX = PixelSizeY = _deviceInfo.PixelSize;
        _readoutModeName = _deviceInfo.ReadoutModes is { Count: > 1 } modes && _deviceInfo.ReadoutMode is var mode && mode >= 0 && mode < modes.Count
            ? modes[mode]
            : null;
        AdcDepth = _deviceInfo.BitDepth is > 0 and <= 32 ? new Imaging.AdcResolution(_deviceInfo.BitDepth) : null;

        // Both are routinely absent (a QHY178M reports its effective area as the whole readout and an overscan of 0 x 0),
        // and absent is a real answer, not a failure.
        _sensorEffectiveArea = _deviceInfo.TryGetEffectiveArea(out var effX, out var effY, out var effW, out var effH)
            ? new Geometry.PixelRect(effX, effY, effW, effH)
            : null;
        _sensorOverscanArea = _deviceInfo.TryGetOverscanArea(out var osX, out var osY, out var osW, out var osH)
            ? new Geometry.PixelRect(osX, osY, osW, osH)
            : null;
        return fullFrame;
    }

    /// <summary>
    /// Puts the white balance where it applies NO gain, asking the camera what that value is.
    /// </summary>
    /// <remarks>
    /// <para><b>This used to be a literal 50 written to red and blue, which is neutral on exactly
    /// one vendor.</b> ZWO's channels run about [1, 99] with unity at the midpoint, so 50 was right
    /// there and was quietly wrong everywhere else: a Player One body scales [-1200, 1200] about a
    /// neutral of 0, so 50 is a small red and blue lift applied to every frame captured through this
    /// driver. It went unnoticed because NO FITS header records a white balance. It is baked into
    /// the pixels, so the only way to see it afterwards is to measure the per-photosite quantisation
    /// step.</para>
    /// <para>It is not a preview matter. A white balance is a digital gain on the RAW stream, so it
    /// scales the PEDESTAL, and a dark library shot at one balance does not describe lights shot at
    /// another. That is a calibration error, not a colour cast.</para>
    /// <para><b>Green is written only where the body has a green channel.</b> ZWO balances red and
    /// blue against an implicit green and has no <see cref="CMOSControlType.WB_G"/> at all, while
    /// Player One has all three, and writing two of three leaves the third wherever it was last
    /// put.</para>
    /// <para>The 50 remains as the fallback for a device that does not yet answer
    /// <see cref="ICMOSNativeInterface.TryGetWhiteBalanceRange"/>, which is right only on ZWO. On a colour QHY it put red
    /// and blue at 3.1 times green (unity there is 16), until QHYCCD.SDK 2.1 answered the member (measured on a
    /// QHY294PROC, 2026-10-25).</para>
    /// </remarks>
    private void SetNeutralWhiteBalance()
    {
        var hasScale = _deviceInfo.TryGetWhiteBalanceRange(out _, out _, out var neutral);
        if (!hasScale)
        {
            neutral = 50;
        }

        _ = _deviceInfo.SetControlValue(CMOSControlType.WB_R, neutral);
        _ = _deviceInfo.SetControlValue(CMOSControlType.WB_B, neutral);

        if (hasScale && _deviceInfo.HasThreeChannelWhiteBalance)
        {
            _ = _deviceInfo.SetControlValue(CMOSControlType.WB_G, neutral);
        }
    }

    private CameraState GetCameraStateInternal()
    {
        if (_camState is not CameraState.Exposing)
        {
            return _camState;
        }

        // Closed or closing under an exposure: the state stands until a connect or a reset says otherwise.
        using var sdk = EnterSdk();
        if (!sdk.Entered)
        {
            return _camState;
        }

        if (Heard(_deviceInfo.GetExposureStatus(out var snapStatus)) is CMOSErrorCode.Success)
        {
            switch (snapStatus)
            {
                case ExposureStatus.Idle:
                    _camState = CameraState.Idle;
                    Interlocked.Exchange(ref _camImageReady, IMAGE_STATE_NO_IMG);
                    break;

                case ExposureStatus.Failed:
                    _camState = CameraState.Idle;
                    Interlocked.Exchange(ref _camImageReady, IMAGE_STATE_NO_IMG);
                    NoteLostExposure("the camera reported the exposure failed");
                    break;

                case ExposureStatus.Success:
                    _camState = CameraState.Idle;
                    Interlocked.Exchange(ref _consecutiveLostExposures, 0);
                    // do not provide the actual time as it is not clear how long ago it finished
                    SetImageReadyToDownload(null);
                    break;

                case ExposureStatus.Working when IsPastLostExposureDeadline():
                    AbandonLostExposure("it was still exposing");
                    break;

                case ExposureStatus.Working:
                    _camState = CameraState.Exposing;
                    break;
            }
        }
        else if (IsPastLostExposureDeadline())
        {
            AbandonLostExposure("its status could not be read");
        }

        return _camState;
    }

    // Async-primary members
    public ValueTask<bool> GetImageReadyAsync(CancellationToken cancellationToken = default)
    {
        if (!Connected)
        {
            throw NotConnectedException();
        }

        var state = GetCameraStateInternal();
        if (ConnectionLost)
        {
            return ValueTask.FromException<bool>(ConnectionGone());
        }
        else if (state is CameraState.Error)
        {
            return ValueTask.FromResult(false);
        }

        var isReady = IMAGE_STATE_NO_IMG != Interlocked.CompareExchange(ref _camImageReady, IMAGE_STATE_NO_IMG, IMAGE_STATE_NO_IMG);

        return ValueTask.FromResult(isReady);
    }

    /// <summary>
    /// A fault where the camera is gone: the state it was last in is no answer of its own, and it is this that a run takes for the camera's sign of life.
    /// </summary>
    public ValueTask<CameraState> GetCameraStateAsync(CancellationToken cancellationToken = default)
    {
        var state = GetCameraStateInternal();
        return ConnectionLost ? ValueTask.FromException<CameraState>(ConnectionGone()) : ValueTask.FromResult(state);
    }

    public ValueTask<double> GetCCDTemperatureAsync(CancellationToken cancellationToken = default)
        => CanGetCCDTemperature
            ? ReadControlAsync(CMOSControlType.TemperatureDeci, "sensor temperature", double.NaN, static tenths => tenths * 0.1d)
            : ValueTask.FromResult(double.NaN);

    public ValueTask<double> GetHeatSinkTemperatureAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult(double.NaN);

    public ValueTask<double> GetCoolerPowerAsync(CancellationToken cancellationToken = default)
    {
        using var sdk = EnterSdk();
        if (!sdk.Entered)
        {
            throw NotConnectedException();
        }
        else if (!CanGetCoolerPower)
        {
            throw OperationalException(CMOSErrorCode.GeneralError, "Getting cooler power on is not supported");
        }
        else if (Heard(_deviceInfo.GetControlValue(CMOSControlType.CoolerPowerPercent, out var percentage, out _)) is var code and not CMOSErrorCode.Success)
        {
            throw OperationalException(code, $"Failed to get cooler power, with error code {code}");
        }
        else
        {
            return ValueTask.FromResult((double)percentage);
        }
    }

    public ValueTask<bool> GetCoolerOnAsync(CancellationToken cancellationToken = default)
        => CanGetCoolerOn
            ? ReadControlAsync(CMOSControlType.CoolerOn, "cooler state", false, static isOn => isOn == Convert.ToInt32(true))
            : ValueTask.FromResult(false);

    public ValueTask SetCoolerOnAsync(bool value, CancellationToken cancellationToken = default)
    {
        using var sdk = EnterSdk();
        if (!sdk.Entered)
        {
            throw NotConnectedException();
        }
        else if (!CanSetCoolerOn)
        {
            throw OperationalException(CMOSErrorCode.GeneralError, "Cooler on is not supported");
        }
        else if (Heard(_deviceInfo.SetControlValue(CMOSControlType.CoolerOn, Convert.ToInt32(value))) is var code and not CMOSErrorCode.Success)
        {
            throw OperationalException(code, $"Failed to turn cooler {(value ? "on" : "off")}, with error code {code}");
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask<double> GetSetCCDTemperatureAsync(CancellationToken cancellationToken = default)
    {
        using var sdk = EnterSdk();
        if (!sdk.Entered)
        {
            throw NotConnectedException();
        }
        else if (!CanSetCCDTemperature)
        {
            throw OperationalException(CMOSErrorCode.GeneralError, "Cooler set CCD temp is not supported");
        }
        else if (Heard(_deviceInfo.GetControlValue(CMOSControlType.TargetTemperature, out var val, out _)) is not CMOSErrorCode.Success)
        {
            ThrowIfConnectionLost();
            // NOT an error: a camera with no setpoint engaged has no target to report, which QHY
            // signals by answering out of band. Throwing here would be counted as a driver fault by
            // the resilience layer on EVERY telemetry poll and eventually trigger a spurious
            // reconnect, so the honest answer is "unknown", which is what NaN means for this value
            // everywhere it lands (ImageMeta.SetCCDTemperature, the cooling graph).
            return ValueTask.FromResult(double.NaN);
        }
        else
        {
            return ValueTask.FromResult((double)val);
        }
    }

    /// <summary>The vendor SDKs take a whole-degree target temperature.</summary>
    public double SetpointResolutionC => 1d;

    /// <summary>What the SDK says it takes, read as the camera is opened; null where it names no range.</summary>
    public (double MinC, double MaxC)? SetpointRangeC { get; private set; }

    /// <summary>
    /// Sets the cooler's target, rounded to the nearest whole degree (half a degree away from zero), which is all the vendor SDKs
    /// take. It throws where it cannot: each of these used to be dropped without a word, so a caller believed the camera was cooling (#426).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The camera does not take this temperature (<see cref="SetpointRangeC"/>).</exception>
    public ValueTask SetSetCCDTemperatureAsync(double value, CancellationToken cancellationToken = default)
    {
        using var sdk = EnterSdk();
        if (!sdk.Entered)
        {
            throw NotConnectedException();
        }
        else if (!CanSetCCDTemperature)
        {
            throw OperationalException(CMOSErrorCode.GeneralError, "Cooler set CCD temp is not supported");
        }
        else if (this.SetpointRefusal(value) is { } refusal)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, refusal);
        }

        var wholeDegrees = (int)Math.Round(value, MidpointRounding.AwayFromZero);
        if (Heard(_deviceInfo.SetControlValue(CMOSControlType.TargetTemperature, wholeDegrees)) is var code and not CMOSErrorCode.Success)
        {
            throw OperationalException(code, $"Failed to set the cooler's target to {wholeDegrees} °C, with error code {code}");
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> GetIsPulseGuidingAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Interlocked.CompareExchange(ref _pulseGuideDirections, 0, 0) is not 0);


    Imaging.Channel DownloadImage(in CameraSettings exposureSettings)
    {
        var w = exposureSettings.Width;
        var h = exposureSettings.Height;
        var nativeBuffer = Interlocked.CompareExchange(ref _nativeBuffer, null, null);

        if (nativeBuffer is null || nativeBuffer.Pointer == IntPtr.Zero)
        {
            throw new InvalidOperationException("No native image array present!");
        }

        var expBufferSize = CalculateBufferSize(exposureSettings);
        if (nativeBuffer.Size < expBufferSize)
        {
            throw new InvalidOperationException($"Native buffer size {nativeBuffer.Size} smaller than required {expBufferSize}");
        }

        CMOSErrorCode dataAfterExpErrorCode;
        using (var sdk = EnterSdk())
        {
            if (!sdk.Entered)
            {
                throw NotConnectedException();
            }

            dataAfterExpErrorCode = Heard(_deviceInfo.GetDataAfterExposure(nativeBuffer.Pointer, expBufferSize));
        }
        if (dataAfterExpErrorCode is not CMOSErrorCode.Success)
        {
            throw new InvalidOperationException($"Getting data after exposure returned {dataAfterExpErrorCode} w={w} h={h} bit={exposureSettings.BitDepth}");
        }

        float[,] channel;
        if (_freeBuffers.TryTake(out var recycled) && recycled.GetLength(0) == h && recycled.GetLength(1) == w)
        {
            channel = recycled;
        }
        else
        {
            channel = new float[h, w];
        }
        // The SDK's buffer is read IN PLACE, as UNSIGNED samples, straight into the (recycled) float[,],
        // in one pass that also finds the range. It used to be Marshal.Copy'd into a new short[] first:
        // 52 MB of garbage per 26 MP frame, and SIGNED, so every pixel of 32768 or more became a large
        // negative float. Invisible on a 12- or 14-bit ZWO or QHY sensor, whose native scale stays below
        // 32768; every bright star core on a 16-bit converter (IMX571, IMX455) or on Player One's
        // left-aligned 12-bit data (see RawPixelConversion, DALCameraDownloadTests).
        var (minValue, maxValue) = WidenNativeFrame(nativeBuffer.Pointer, channel, exposureSettings.BitDepth);

        // Wrap in ChannelBuffer for ref-counted lifecycle; onRelease recycles the float[,];
        // the buffer travels ON the Channel into GetImageAsync's Image (which harvests the ref).
        var buffer = new Imaging.ChannelBuffer(channel, onRelease: recycledBuf => _freeBuffers.Add(recycledBuf));
        var result = new Imaging.Channel(channel, default, minValue, maxValue, 0) { Buffer = buffer };
        _camImageArray = result;
        _camState = CameraState.Idle;

        return result;
    }

    /// <summary>
    /// Reads an SDK frame of <paramref name="plane"/>'s shape at <paramref name="source"/> IN PLACE, as UNSIGNED samples,
    /// straight into <paramref name="plane"/>, in one pass that also finds the range: a single exposure's download and a
    /// video frame alike.
    /// </summary>
    private static unsafe (float Min, float Max) WidenNativeFrame(nint source, float[,] plane, BitDepth bitDepth)
    {
        var pixels = plane.Length;
        var destination = MemoryMarshal.CreateSpan(ref Unsafe.As<byte, float>(ref MemoryMarshal.GetArrayDataReference(plane)), pixels);
        return bitDepth.BitSize switch
        {
            8 => RawPixelConversion.WidenToSingle(new ReadOnlySpan<byte>((void*)source, pixels), destination),
            16 => RawPixelConversion.WidenToSingle(new ReadOnlySpan<ushort>((void*)source, pixels), destination),
            _ => throw new InvalidOperationException($"Cannot handle bit depth {bitDepth}"),
        };
    }

    /// <summary>
    /// A close or a reset is waiting for the calls inside the SDK: an exposure going on is aborted (directly, the gate being
    /// shut), so a download blocked on it comes back rather than keep the close waiting for the whole exposure.
    /// </summary>
    protected override void OnSdkClosing()
    {
        if (_camState is not CameraState.Exposing)
        {
            return;
        }

        try
        {
            _ = _deviceInfo.StopExposure();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "{Camera}: could not abort its exposure before closing: {Message}", Name, ex.Message);
        }
    }

    private void StopExposureInternal()
    {
        // Asked of the camera, not remembered: an exposure that has ended since the last poll has nothing left to stop, and
        // its picture stays to be read. A cancel sent with nothing under way is not harmless: a ToupTek G3M678M that got
        // one after each of six finished, unread exposures stopped answering its trigger until it was reconnected, and
        // with the state asked first it took 150 such aborts and lost no picture (ToupTekHandBackProbe, 2026-11-30).
        if (GetCameraStateInternal() is CameraState.Idle)
        {
            return;
        }

        using var sdk = EnterSdk();
        if (sdk.Entered && _deviceInfo.StopExposure() is CMOSErrorCode.Success)
        {
            Interlocked.Exchange(ref _camState, CameraState.Idle);
            SetImageReadyToDownload(_exposureData is { } data ? TimeProvider.GetUtcNow() - data.StartTime : null);
        }
    }

    public ValueTask AbortExposureAsync(CancellationToken cancellationToken = default)
    {
        StopExposureInternal();
        return ValueTask.CompletedTask;
    }

    public ValueTask StopExposureAsync(CancellationToken cancellationToken = default)
    {
        StopExposureInternal();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public long FrameSequence => Interlocked.Read(ref _frameSequence);

    /// <inheritdoc/>
    /// <remarks>
    /// Always <see cref="FrameCounterSource.Software"/>, and deliberately not conditional on the
    /// camera's own capability. QHY does expose a hardware counter, but only as part of BURST mode
    /// (<c>EnableQHYCCDBurstCountFun</c> plus <c>ResetQHYCCDFrameCounter</c>, a sub-mode of continuous
    /// mode) and with no function anywhere in the SDK to read the value back, so there is nothing to
    /// prefer here yet; ZWO offers none at all. Reporting Software is what keeps a consumer from
    /// reading a dense sequence as proof that no frame was dropped.
    /// </remarks>
    public FrameCounterSource FrameCounterSource => FrameCounterSource.Software;

    /// <inheritdoc/>
    public Geometry.PixelRect? DataSection => PictureSection();

    /// <inheritdoc/>
    public Geometry.PixelRect? BiasSection => SectionForStoredFrame(_sensorOverscanArea);

    private Geometry.PixelRect? PictureSection()
    {
        if (SectionForStoredFrame(_sensorEffectiveArea) is not { } area)
        {
            return null;
        }

        // An effective area equal to the whole readout states NOTHING, and must be reported as
        // absent rather than as a full-frame section: the card's only job is to tell a frame with a
        // shielded margin from one without, so stamping the whole raster on every file from a body
        // that has no margin (a QHY178M reports exactly this, 3056 x 2048 with an empty overscan)
        // would destroy the distinction it exists to make.
        return area.X is 0 && area.Y is 0 && area.Width == _deviceInfo.MaxWidth && area.Height == _deviceInfo.MaxHeight
            ? null
            : area;
    }

    /// <summary>
    /// Maps a sensor-stated area onto the frame actually being stored, or null when that mapping is
    /// not certain.
    /// </summary>
    /// <remarks>
    /// The sensor states its geometry in UNBINNED photosites from the readout's own origin, and only
    /// a full-frame unbinned capture carries those coordinates onto the stored raster unchanged.
    /// Under a bin or an ROI the mapping is a translate and a divide whose exact convention varies by
    /// vendor and by which SDK call set the ROI, and <b>a section that is wrong is worse than one
    /// that is absent</b>: absent means "the whole raster is the picture", which is what every
    /// consumer already assumed, while a wrong one silently mislabels which pixels are lit and which
    /// are the black reference. So this declares a section only where it is certain. Widening it
    /// wants a body that actually exposes an overscan to measure against, which the QHY178M does not.
    /// </remarks>
    private Geometry.PixelRect? SectionForStoredFrame(Geometry.PixelRect? sensorArea)
    {
        var settings = ExposureSettings;
        return sensorArea is { } area
            && BinX is 1 && BinY is 1
            && settings.StartX is 0 && settings.StartY is 0
            && settings.Width == _deviceInfo.MaxWidth && settings.Height == _deviceInfo.MaxHeight
            ? area
            : null;
    }

    public ValueTask<DateTimeOffset> StartExposureAsync(TimeSpan duration, FrameType frameType = FrameType.Light, CancellationToken cancellationToken = default)
    {
        // A start that will be refused must never reset the camera first: the reset would close the handle under a live view
        // (#2574). StartExposureCore keeps the same check for a stream that begins after this one.
        if (Volatile.Read(ref _videoActive) == 1)
        {
            throw new InvalidOperationException($"{Name} is streaming video, and a camera streams or exposes, never both");
        }

        return ShouldResetBeforeNextExposure
            ? ResetThenStartExposureAsync(duration, frameType, cancellationToken)
            : ValueTask.FromResult(StartExposureCore(duration, frameType));
    }

    private DateTimeOffset StartExposureCore(TimeSpan duration, FrameType frameType)
    {
        var settingsSnapshot = Settings;

        // One stay inside the SDK for the whole start: the window, the exposure and the start itself.
        using var sdk = EnterSdk();
        if (!sdk.Entered)
        {
            throw NotConnectedException();
        }

        if (duration < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(duration), duration, "0.0 upwards");
        if (Volatile.Read(ref _videoActive) == 1)
        {
            throw new InvalidOperationException($"{Name} is streaming video, and a camera streams or exposes, never both");
        }

        var durationInNanoSecs = ExposureControlValue(duration);

        var getROIErrorCode = _deviceInfo.GetROIFormat(out var currentWidth, out var currentHeight, out var currentBin, out var currentImgType);
        var getStartXYErrorCode = _deviceInfo.GetStartPosition(out var currentStartX, out var currentStartY);

        // check if any parameters that require stopping expore changed
        bool bitDepthChanged;
        if (getROIErrorCode is CMOSErrorCode.Success && getStartXYErrorCode is CMOSErrorCode.Success)
        {
            bitDepthChanged = currentImgType.ToBitDepth() != settingsSnapshot.BitDepth;

            if (bitDepthChanged
                || currentBin != BinX
                || currentBin != BinY
                || currentWidth != settingsSnapshot.Width
                || currentHeight != settingsSnapshot.Height
                || currentStartX != settingsSnapshot.StartX
                || currentStartY != settingsSnapshot.StartY
            )
            {
                StopExposureInternal();

                var setROIErrorCode = _deviceInfo.SetROIFormat(settingsSnapshot.Width, settingsSnapshot.Height, BinX, settingsSnapshot.BitDepth.ToRawPixelFormat());
                var setStartXYErrorCode = _deviceInfo.SetStartPosition(settingsSnapshot.StartX, settingsSnapshot.StartY);
                if (setROIErrorCode is not CMOSErrorCode.Success)
                {
                    throw StartRefused(setROIErrorCode, $"Failed to set ROI format: {settingsSnapshot}");
                }
                else if (setStartXYErrorCode is not CMOSErrorCode.Success)
                {
                    throw StartRefused(setStartXYErrorCode, $"Failed to set X-Y offset of ROI to x={settingsSnapshot.StartX}, y={settingsSnapshot.StartY}");
                }
            }
        }
        else if (getROIErrorCode is not CMOSErrorCode.Success)
        {
            throw StartRefused(getROIErrorCode, "Failed to retrieve current ROI format");
        }
        else
        {
            throw StartRefused(getStartXYErrorCode, "Failed to retrieve X-Y offset of ROI");
        }

        // reallocate buffer if required
        int bufferSize = CalculateBufferSize(settingsSnapshot);
        var existingBuffer = Interlocked.CompareExchange(ref _nativeBuffer, null, null);

        if (bitDepthChanged || existingBuffer is null || existingBuffer.Pointer == IntPtr.Zero || existingBuffer.Size < bufferSize)
        {
            AllocateNativeBuffer(bufferSize);
        }

        // check if we need to update exposure time
        // TODO: Support auto-exposure
        var getExposureErrorCode = _deviceInfo.GetControlValue(CMOSControlType.Exposure, out int currentExposure, out _);
        if (getExposureErrorCode is CMOSErrorCode.Success)
        {
            if (currentExposure != durationInNanoSecs)
            {
                var setExposureErrorCode = _deviceInfo.SetControlValue(CMOSControlType.Exposure, durationInNanoSecs);
                if (setExposureErrorCode is not CMOSErrorCode.Success)
                {
                    throw StartRefused(setExposureErrorCode, $"Failed to set exposure to {durationInNanoSecs} ns");
                }
            }
        }
        else
        {
            throw StartRefused(getExposureErrorCode, "Failed to retrieve current exposure settings");
        }

        var startExposureErrorCode = frameType.NeedsOpenShutter
            ? _deviceInfo.StartLightExposure()
            : _deviceInfo.StartDarkExposure();
        if (startExposureErrorCode is CMOSErrorCode.Success)
        {
            _camState = CameraState.Exposing;
            Interlocked.Increment(ref _frameSequence);
            var startTime = TimeProvider.GetUtcNow();
            _deviceInfo.GetControlValue(CMOSControlType.Gain, out var currentGain, out _);
            _deviceInfo.GetControlValue(CMOSControlType.BlackLevel, out var currentOffset, out _);
            _exposureData = new ExposureData(startTime, duration, null, frameType, currentGain, currentOffset);
            // ensure that on image readout we use the settings that the image was exposed with
            Volatile.Write(ref _exposureHolder, new SettingsHolder(settingsSnapshot));
            Interlocked.Exchange(ref _camImageReady, IMAGE_STATE_NO_IMG);

            return startTime;
        }
        else
        {
            throw StartRefused(startExposureErrorCode, $"Failed to start exposure frame type={frameType} duration={durationInNanoSecs} ns");
        }

        Exception StartRefused(CMOSErrorCode code, string message)
        {
            _ = Heard(code);
            _camState = CameraState.Error;
            return OperationalException(code, message);
        }
    }

    /// <summary>
    /// <paramref name="duration"/> as the exposure control's value, microseconds clamped to the range the camera
    /// reports: for a single exposure and a video stream alike.
    /// </summary>
    private int ExposureControlValue(TimeSpan duration)
        => _deviceInfo.TryGetControlRange(CMOSControlType.Exposure, out var min, out var max)
            ? Math.Min(max, Math.Max(min, (int)Math.Round(duration.TotalMilliseconds * 1000)))
            : throw new ArgumentOutOfRangeException(nameof(duration), duration, "Could not find min,max");

    public ValueTask StartPulseGuideAsync(GuideDirection guideDirection, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        using var sdk = EnterSdk();
        if (!sdk.Entered)
        {
            throw NotConnectedException();
        }

        var timer = TimeProvider.CreateTimer(StopPulseGuiding, guideDirection, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        // A device that times its own pulse is TOLD the duration; one that does not is started here
        // and stopped by the timer below. The timer runs either way, because the in-flight bookkeeping
        // that IsPulseGuidingAsync reports has to be cleared when the pulse ends whoever ended it.
        // The real clock times a short one-shot to the millisecond (HighResolutionTimer, #2020): a ZWO or PlayerOne
        // ST-4 pulse lasts as long as this timer, and a timer that waited out the 15.6 ms Windows tick was guiding error.
        var selfTimed = _deviceInfo.CanPulseGuideForDuration;
        var startCode = selfTimed
            ? _deviceInfo.PulseGuideOn(guideDirection, duration)
            : _deviceInfo.PulseGuideOn(guideDirection);
        if (Heard(startCode) is var code and not CMOSErrorCode.Success)
        {
            throw OperationalException(code, $"Failed to pulse guide {guideDirection} for {duration:o}");
        }
        else
        {
            UpdateGuideDirections(guideDirection, (existing, bit) => existing | bit);

            Interlocked.Exchange(ref _pulseGuiderTimers[(int)guideDirection], timer)?.Dispose();
            timer.Change(duration, Timeout.InfiniteTimeSpan);
        }
        return ValueTask.CompletedTask;
    }

    private void UpdateGuideDirections(GuideDirection guideDirection, Func<int, int, int> updateFunc)
    {
        var dirAsInt = (int)guideDirection;
        var bit = 1 << dirAsInt;
        var existing = _pulseGuideDirections;
        int set;
        do
        {
            set = updateFunc(existing, bit);
        } while ((existing = Interlocked.CompareExchange(ref _pulseGuideDirections, set, existing)) != existing);
    }

    private void StopPulseGuiding(object? obj)
    {
        if (obj is GuideDirection guideDirection)
        {
            // Only ASK to stop a device that needs stopping. On one that timed its own pulse the
            // pulse is already over, and an extra stop is at best a wasted call and at worst a
            // command the SDK does not have, so the timer here only clears the in-flight state.
            // A device closed meanwhile has no pulse left to stop: only the bookkeeping is cleared.
            using var sdk = EnterSdk();
            var code = !sdk.Entered || _deviceInfo.CanPulseGuideForDuration
                ? CMOSErrorCode.Success
                : _deviceInfo.PulseGuideOff(guideDirection);
            if (code is not CMOSErrorCode.Success)
            {
                Logger.LogError("Failed to stop guiding in direction {GuideDirection} due to error: {ErrorCode}", guideDirection, code);
            }
            else
            {
                UpdateGuideDirections(guideDirection, (existing, bit) => existing & ~bit);

                Interlocked.Exchange(ref _pulseGuiderTimers[(int)guideDirection], null)?.Dispose();
            }
        }
        else
        {
            Logger.LogCritical("Invalid state: {obj} in stop pulse guiding callback", obj);
        }
    }

    /// <summary>
    /// Allocates memory from the COM task scheduler.
    /// </summary>
    /// <param name="bufferSize">new buffer size in bytes</param>
    /// <returns>True if a buffer is allocated.</returns>
    private void AllocateNativeBuffer(int bufferSize)
    {
        if (bufferSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bufferSize), $"Buffer size {bufferSize} is not large enough");
        }

        var newBuffer = new NativeBuffer(Marshal.AllocCoTaskMem(bufferSize), bufferSize);

        var existingBuffer = Interlocked.Exchange(ref _nativeBuffer, newBuffer);

        if (existingBuffer is not null && existingBuffer.Pointer != IntPtr.Zero && existingBuffer.Pointer != newBuffer.Pointer)
        {
            Marshal.FreeCoTaskMem(existingBuffer.Pointer);
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        if (disposing)
        {
            for (var i = 0; i < _pulseGuiderTimers.Length; i++)
            {
                Interlocked.Exchange(ref _pulseGuiderTimers[i], null)?.Dispose();
            }
        }
    }

    protected override void DisposeUnmanaged()
    {
        var existingBuffer = Interlocked.Exchange(ref _nativeBuffer, null);

        if (existingBuffer is not null && existingBuffer.Pointer != IntPtr.Zero)
        {
            Marshal.FreeCoTaskMem(existingBuffer.Pointer);
        }
    }

    static int CalculateBufferSize(in CameraSettings settings) => settings.BitDepth.BitSize / 8 * settings.Width * settings.Height;

    #region Denormalised properties
    public string? Telescope { get; set; }

    public int FocalLength { get; set; } = -1;

    public int? Aperture { get; set; }

    public int FocusPosition { get; set; } = FocuserPositions.None;

    public Filter Filter { get; set; } = Filter.Unknown;

    public double? Latitude { get; set; }

    public double? Longitude { get; set; }

    public double? SiteElevation { get; set; }

    public Target? Target { get; set; }

    /// <inheritdoc />
    public Imaging.GuidingStats? GuideStats { get; set; }
    #endregion
}

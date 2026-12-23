using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Lib.Devices.Ascom.ComInterop;
using TianWen.Lib.Imaging;

namespace TianWen.Lib.Devices.Ascom;

[SupportedOSPlatform("windows")]
internal class AscomCameraDriver : AscomDeviceDriverBase, ICameraDriver
{
    private readonly AscomDispatchCamera _camera;

    internal AscomCameraDriver(AscomDevice device, IServiceProvider sp) : base(device, sp)
    {
        _camera = new AscomDispatchCamera(_dispatchDevice.Dispatch);
    }

    protected override ValueTask<bool> InitDeviceAsync(CancellationToken cancellationToken)
    {
        CanGetCoolerPower = SafeGet(() => _camera.CanGetCoolerPower, false);
        CanSetCCDTemperature = SafeGet(() => _camera.CanSetCCDTemperature, false);
        CanStopExposure = SafeGet(() => _camera.CanStopExposure, false);
        CanAbortExposure = SafeGet(() => _camera.CanAbortExposure, false);
        CanFastReadout = SafeGet(() => _camera.CanFastReadout, false);
        CanPulseGuide = SafeGet(() => _camera.CanPulseGuide, false);

        try
        {
            _ = _camera.CoolerOn;
            CanGetCoolerOn = true;
            CanSetCoolerOn = true;
        }
        catch
        {
            CanGetCoolerOn = false;
            CanSetCoolerOn = false;
        }

        try
        {
            CanGetHeatsinkTemperature = !double.IsNaN(_camera.HeatSinkTemperature);
        }
        catch
        {
            CanGetHeatsinkTemperature = false;
        }

        try
        {
            CanGetCCDTemperature = !double.IsNaN(_camera.CCDTemperature);
        }
        catch
        {
            CanGetCCDTemperature = false;
        }

        if (SafeGet(() => _camera.InterfaceVersion, (short)0) >= 3)
        {
            try
            {
                _ = _camera.Offset;
                var min = _camera.OffsetMin;
                var max = _camera.OffsetMax;
                UsesOffsetValue = true;
                OffsetMin = min;
                OffsetMax = max;
            }
            catch
            {
                UsesOffsetValue = false;
                OffsetMin = int.MinValue;
                OffsetMax = int.MinValue;
            }

            if (!UsesOffsetValue)
            {
                try
                {
                    _ = _camera.Offset;
                    _ = _camera.Offsets;
                    UsesOffsetMode = true;
                }
                catch
                {
                    UsesOffsetMode = false;
                }
            }
        }
        else
        {
            UsesOffsetValue = false;
            UsesOffsetMode = false;
        }

        try
        {
            _ = _camera.Gain;
            var min = _camera.GainMin;
            var max = _camera.GainMax;
            UsesGainValue = true;
            GainMin = min;
            GainMax = max;
        }
        catch
        {
            UsesGainValue = false;
            GainMin = short.MinValue;
            GainMax = short.MinValue;
        }

        if (!UsesGainValue)
        {
            try
            {
                _ = _camera.Gain;
                _ = _camera.Gains;
                UsesGainMode = true;
            }
            catch
            {
                UsesGainMode = false;
            }
        }

        try
        {
            // A camera with a fast readout has to throw here, by the ASCOM contract, and one of interface version 1 does not know the name.
            _ = _camera.ReadoutModes;
            _hasReadoutModes = true;
        }
        catch
        {
            _hasReadoutModes = false;
        }

        return ValueTask.FromResult(true);
    }

    public bool CanGetCoolerPower { get; private set; }

    public bool CanGetCoolerOn { get; private set; }

    public bool CanSetCoolerOn { get; private set; }

    public bool CanGetHeatsinkTemperature { get; private set; }

    public bool CanGetCCDTemperature { get; private set; }

    public bool CanSetCCDTemperature { get; private set; }

    public bool CanStopExposure { get; private set; }

    public bool CanAbortExposure { get; private set; }

    public bool CanFastReadout { get; private set; }

    public bool CanSetBitDepth { get; } = false;

    public bool CanPulseGuide { get; private set; }

    /// <summary>
    /// False, for the same reason as the telescope driver: the ST-4 wiring could carry a diagonal
    /// pulse, but nothing in the ASCOM contract says the driver behind it will.
    /// </summary>
    public bool CanPulseGuideSimultaneously => false;

    public bool UsesGainValue { get; private set; }

    public bool UsesGainMode { get; private set; }

    public bool UsesOffsetValue { get; private set; }

    public bool UsesOffsetMode { get; private set; }

    public double PixelSizeX => SafeGet(() => _camera.PixelSizeX, double.NaN);

    public double PixelSizeY => SafeGet(() => _camera.PixelSizeY, double.NaN);

    public int StartX
    {
        get => SafeGet(() => _camera.StartX, 0);
        set => SafeDo(() => _camera.StartX = value);
    }

    public int StartY
    {
        get => SafeGet(() => _camera.StartY, 0);
        set => SafeDo(() => _camera.StartY = value);
    }

    public int BinX
    {
        get => SafeGet(() => (int)_camera.BinX, 1);
        set => SafeDo(() => _camera.BinX = (short)value);
    }

    public int BinY
    {
        get => SafeGet(() => (int)_camera.BinY, 1);
        set => SafeDo(() => _camera.BinY = (short)value);
    }

    public short MaxBinX => SafeGet(() => _camera.MaxBinX, (short)1);

    public short MaxBinY => SafeGet(() => _camera.MaxBinY, (short)1);

    public int NumX
    {
        get => SafeGet(() => _camera.NumX, 0);
        set => SafeDo(() => _camera.NumX = value);
    }

    public int NumY
    {
        get => SafeGet(() => _camera.NumY, 0);
        set => SafeDo(() => _camera.NumY = value);
    }

    public int CameraXSize => Connected ? SafeGet(() => _camera.CameraXSize, 0) : throw new InvalidOperationException("Camera is not connected");

    public int CameraYSize => Connected ? SafeGet(() => _camera.CameraYSize, 0) : throw new InvalidOperationException("Camera is not connected");

    /// <remarks>As <see cref="GetGainAsync"/>; a camera with no offset is not asked and says <see cref="int.MinValue"/>.</remarks>
    public ValueTask<int> GetOffsetAsync(CancellationToken cancellationToken = default)
        => Connected && (UsesOffsetValue || UsesOffsetMode)
            ? ReadOrFaultAsync(() => _camera.Offset, "offset", int.MinValue)
            : ValueTask.FromResult(int.MinValue);

    public ValueTask SetOffsetAsync(int value, CancellationToken cancellationToken = default)
        => SafeValueTask(() => _camera.Offset = value);

    public int OffsetMin { get; private set; }

    public int OffsetMax { get; private set; }

    public IReadOnlyList<string> Offsets => Connected && UsesOffsetMode ? SafeGet(() => (IReadOnlyList<string>)_camera.Offsets.AsReadOnly(), []) : [];

    /// <remarks>
    /// A camera without a gain, which the connect found out, is not asked again: its driver throws each time, and a poll every two seconds logged
    /// each as a warning with its stack trace (#1901). The temperatures, the cooler, the offset and the readout modes are read the same way.
    /// It says <see cref="short.MinValue"/>, as one not connected does. A connected camera that has a gain and does not answer for it is an
    /// <see cref="System.IO.IOException"/>, never a value: a run compares frames by their gain. So is every other status it does not answer for
    /// (<c>docs/architecture/driver-resilience.md</c>).
    /// </remarks>
    public ValueTask<short> GetGainAsync(CancellationToken cancellationToken = default)
        => Connected && (UsesGainValue || UsesGainMode)
            ? ReadOrFaultAsync(() => _camera.Gain, "gain", short.MinValue)
            : ValueTask.FromResult(short.MinValue);

    public ValueTask SetGainAsync(short value, CancellationToken cancellationToken = default)
        => SafeValueTask(() => _camera.Gain = value);

    public short GainMin { get; private set; }

    public short GainMax { get; private set; }

    public IReadOnlyList<string> Gains => Connected && UsesGainMode ? SafeGet(() => (IReadOnlyList<string>)_camera.Gains.AsReadOnly(), []) : [];

    public ValueTask<bool> GetFastReadoutAsync(CancellationToken cancellationToken = default)
        => !Connected ? NotConnected<bool>()
            : CanFastReadout ? ReadOrFaultAsync(() => _camera.FastReadout, "fast readout", false)
            : ValueTask.FromException<bool>(new InvalidOperationException("Fast readout is not supported"));

    /// <summary>What a read answers with while there is no camera to ask: its task faults, and the call itself never throws.</summary>
    private static ValueTask<T> NotConnected<T>() => ValueTask.FromException<T>(new InvalidOperationException("Camera is not connected"));

    public ValueTask SetFastReadoutAsync(bool value, CancellationToken cancellationToken = default)
    {
        if (!Connected)
        {
            throw new InvalidOperationException("Camera is not connected");
        }
        else if (CanFastReadout)
        {
            return SafeValueTask(() => _camera.FastReadout = value);
        }
        else
        {
            throw new InvalidOperationException("Fast readout is not supported");
        }
    }

    /// <summary>Whether the camera named its readout modes at the connect.</summary>
    private bool _hasReadoutModes;

    public IReadOnlyList<string> ReadoutModes
        => Connected && _hasReadoutModes ? SafeGet(() => (IReadOnlyList<string>)_camera.ReadoutModes.AsReadOnly(), []) : [];

    public ValueTask<string?> GetReadoutModeAsync(CancellationToken cancellationToken = default)
        => Connected && _hasReadoutModes
            ? ReadOrFaultAsync(() =>
            {
                var modes = _camera.ReadoutModes;
                return _camera.ReadoutMode is var readoutMode && readoutMode >= 0 && readoutMode < modes.Length ? modes[readoutMode] : null;
            }, "readout mode", null)
            : ValueTask.FromResult<string?>(null);

    public ValueTask SetReadoutModeAsync(string? value, CancellationToken cancellationToken = default)
    {
        int idx;
        if (Connected && value is { Length: > 0 } && (idx = ReadoutModes.IndexOf(value)) is >= 0 and <= short.MaxValue)
        {
            return SafeValueTask(() => _camera.ReadoutMode = (short)idx);
        }
        return ValueTask.CompletedTask;
    }

    // Cached on first read: _camera.ImageArray marshals the ENTIRE frame over COM on every access,
    // so the download + its conversion into a float plane must happen exactly once per exposure. The cache
    // restores the "ImageData reads null after GetImageAsync" contract (ReleaseImageData clears it)
    // that the old computed property silently broke, and StartExposureAsync drops a stale frame so
    // the next read re-downloads: mirroring AlpacaCameraDriver.
    private Imaging.Channel? _imageData;

    // Recycled frame buffers returned by consumers via ChannelBuffer.onRelease (the DAL pattern);
    // a shape-mismatched buffer (ROI/bin change) is dropped inside ReadImageArray, never re-added.
    // Over in-proc COM that read widens the SAFEARRAY straight into the buffer, so a recycled frame
    // allocates nothing (SafeArrayMarshal.ToImageChannel); the JSON-RPC host keeps the int[,] path.
    private readonly ConcurrentBag<float[,]> _freeBuffers = [];

    public Imaging.Channel? ImageData
    {
        get
        {
            if (!Connected)
            {
                return null;
            }
            if (_imageData is { } cached)
            {
                return cached;
            }

            var recycled = _freeBuffers.TryTake(out var buffer) ? buffer : null;
            if (SafeGet<Imaging.Channel?>(() => _camera.ReadImageArray(recycled), null) is { } channel)
            {
                // The ref-counted buffer travels ON the Channel into GetImageAsync's Image.
                _imageData = channel with { Buffer = new Imaging.ChannelBuffer(channel.Data, onRelease: recycledBuf => _freeBuffers.Add(recycledBuf)) };
                return _imageData;
            }
            return null;
        }
    }

    public void ReleaseImageData()
    {
        _imageData = null;
    }

    // Cached on first successful read (ASCOM defines MaxADU as a fixed sensor property, so it cannot
    // change while the driver maps the same device): ICameraDriver.GetImageAsync reads MaxADU twice
    // per frame (inside GetBitDepthAsync + for the SensorFullScaleAdu stamp), and the planetary
    // rapid-exposure fallback loop calls GetImageAsync per video frame -- uncached, that is 1-2 COM
    // round-trips (plus a FullWellCapacity read on the QHYCCD path) per millisecond-scale frame.
    // 0 = not read yet; only positive reads are cached so a transient SafeGet failure can never pin
    // a bogus value. The int write is atomic; a benign race just recomputes the same value.
    private int _maxAduCached;

    /// <summary>
    /// The camera's reported full-scale ADU, with the SharpCap-ported QHYCCD correction applied AT THE
    /// SOURCE: the ASCOM QHYCCD driver misreports MaxADU as 255 on 16-bit cameras while carrying the
    /// true ADU ceiling in <see cref="FullWellCapacity"/>. Correcting here (rather than locally inside
    /// <see cref="GetBitDepthAsync"/>, where the hack originally lived) means EVERY consumer sees the
    /// corrected value -- bit-depth derivation and the <c>ImageMeta.SensorFullScaleAdu</c> stamp in
    /// <see cref="ICameraDriver.GetImageAsync"/> alike.
    /// <para>
    /// <b>Units caveat (inherited from SharpCap's workaround):</b> the ASCOM spec defines
    /// <see cref="FullWellCapacity"/> in ELECTRONS, but the correction -- like SharpCap's original --
    /// treats the QHYCCD driver's value as ADU-comparable, because that driver populates it with the
    /// delivered full-scale (which is what makes the workaround function at all). Should a QHYCCD
    /// driver ever report true electrons here, the stamped <c>SensorFullScaleAdu</c> would be off by
    /// the e-/ADU factor; <c>Image.UnitScaleDivisor</c>'s clamp (never below the observed peak)
    /// bounds the damage to a too-dim -- never clipped -- normalisation. Only reachable on cameras
    /// already misreporting MaxADU as 255.
    /// </para>
    /// </summary>
    public int MaxADU
    {
        get
        {
            if (!Connected)
            {
                throw new InvalidOperationException("Camera is not connected");
            }
            if (_maxAduCached > 0)
            {
                return _maxAduCached;
            }
            var maxADU = SafeGet(() => _camera.MaxADU, 0);
            if (maxADU == byte.MaxValue
                && FullWellCapacity is var fullWell && !double.IsNaN(fullWell) && maxADU < fullWell
                && Name.Contains("QHYCCD", StringComparison.OrdinalIgnoreCase))
            {
                maxADU = (int)fullWell;
            }
            if (maxADU > 0)
            {
                _maxAduCached = maxADU;
            }
            return maxADU;
        }
    }

    public double FullWellCapacity => SafeGet(() => _camera.FullWellCapacity, double.NaN);

    public double ElectronsPerADU => Connected ? SafeGet(() => _camera.ElectronsPerADU, double.NaN) : throw new InvalidOperationException("Camera is not connected");

    public DateTimeOffset? LastExposureStartTime { get; private set; }

    public TimeSpan? LastExposureDuration
        => Connected ? SafeGet(() => TimeSpan.FromSeconds(_camera.LastExposureDuration), (TimeSpan?)null) : default;

    public FrameType LastExposureFrameType { get; internal set; }

    public ValueTask<BitDepth?> GetBitDepthAsync(CancellationToken cancellationToken = default)
    {
        // MaxADU already carries the SharpCap-ported QHYCCD 255-misreport correction (see there). The full well is not asked: the ASCOM contract
        // lets a camera do without one, and a camera that did had no bit depth here, so not one of its pictures was ever read.
        var maxADU = MaxADU;
        if (maxADU <= 0)
        {
            return ValueTask.FromResult<BitDepth?>(null);
        }

        int log2 = (int)MathF.Ceiling(MathF.Log(maxADU) / MathF.Log(2.0f));
        var bytesPerPixel = (log2 + 7) / 8;
        int bitDepth = bytesPerPixel * 8;

        return ValueTask.FromResult(BitDepthEx.FromValue(bitDepth));
    }

    public ValueTask SetBitDepthAsync(BitDepth? value, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("Setting bit depth is not supported!");

    public double ExposureResolution => Connected ? SafeGet(() => _camera.ExposureResolution, double.NaN) : throw new InvalidOperationException("Camera is not connected");

    public SensorType SensorType => Connected ? SafeGet(() => (SensorType)_camera.SensorType, SensorType.Unknown) : SensorType.Unknown;

    /// <summary>
    /// ASCOM doesn't expose sensor die model natively; use the camera name.
    /// <see cref="FilterCurveDatabase.TryMatchSensor"/> can resolve e.g. "ZWO ASI533MC Pro" → "IMX533".
    /// </summary>
    public string? SensorModelName => Name;

    public int BayerOffsetX => SafeGet(() => (int)_camera.BayerOffsetX, 0);

    public int BayerOffsetY => SafeGet(() => (int)_camera.BayerOffsetY, 0);

    // Async-primary members
    public ValueTask<bool> GetImageReadyAsync(CancellationToken cancellationToken = default)
        => Connected ? ReadOrFaultAsync(() => _camera.ImageReady, "image ready state", false) : NotConnected<bool>();

    public ValueTask<CameraState> GetCameraStateAsync(CancellationToken cancellationToken = default)
        => Connected
            ? ReadOrFaultAsync(() => (CameraState)_camera.CameraState, "camera state", CameraState.Error)
            : ValueTask.FromResult(CameraState.NotConnected);

    public ValueTask<double> GetCCDTemperatureAsync(CancellationToken cancellationToken = default)
        => Connected && CanGetCCDTemperature ? ReadOrFaultAsync(() => _camera.CCDTemperature, "sensor temperature", double.NaN) : ValueTask.FromResult(double.NaN);

    public ValueTask<double> GetHeatSinkTemperatureAsync(CancellationToken cancellationToken = default)
        => Connected && CanGetHeatsinkTemperature
            ? ReadOrFaultAsync(() => _camera.HeatSinkTemperature, "heat sink temperature", double.NaN)
            : ValueTask.FromResult(double.NaN);

    public ValueTask<double> GetCoolerPowerAsync(CancellationToken cancellationToken = default)
        => !Connected ? NotConnected<double>()
            : CanGetCoolerPower ? ReadOrFaultAsync(() => _camera.CoolerPower, "cooler power", double.NaN)
            : ValueTask.FromResult(double.NaN);

    public ValueTask<bool> GetCoolerOnAsync(CancellationToken cancellationToken = default)
        => Connected && CanGetCoolerOn ? ReadOrFaultAsync(() => _camera.CoolerOn, "cooler state", false) : ValueTask.FromResult(false);

    public ValueTask SetCoolerOnAsync(bool value, CancellationToken cancellationToken = default)
    {
        if (Connected)
        {
            return SafeValueTask(() => _camera.CoolerOn = value);
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask<double> GetSetCCDTemperatureAsync(CancellationToken cancellationToken = default)
        => !Connected ? NotConnected<double>()
            : CanSetCCDTemperature ? ReadOrFaultAsync(() => _camera.SetCCDTemperature, "temperature setpoint", double.NaN)
            : ValueTask.FromException<double>(new InvalidOperationException("The camera has no temperature setpoint"));

    public ValueTask SetSetCCDTemperatureAsync(double value, CancellationToken cancellationToken = default)
    {
        if (Connected && CanSetCCDTemperature)
        {
            return SafeValueTask(() => _camera.SetCCDTemperature = value);
        }
        return ValueTask.CompletedTask;
    }

    // The contract has a camera without a guide port refuse this one.
    public ValueTask<bool> GetIsPulseGuidingAsync(CancellationToken cancellationToken = default)
        => !Connected ? NotConnected<bool>()
            : CanPulseGuide ? ReadOrFaultAsync(() => _camera.IsPulseGuiding, "pulse guiding state", false)
            : ValueTask.FromResult(false);

    public ValueTask<DateTimeOffset> StartExposureAsync(TimeSpan duration, FrameType frameType = FrameType.Light, CancellationToken cancellationToken = default)
    {
        // Drop any previous frame so the next ImageData read re-downloads (mirrors Alpaca).
        _imageData = null;
        try
        {
            _camera.StartExposure(duration.TotalSeconds, frameType.NeedsOpenShutter);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "ASCOM {DeviceId} StartExposure threw {Type}: {Msg}",
                _device.DeviceId, ex.GetType().Name, ex.Message);
            return ValueTask.FromException<DateTimeOffset>(ex);
        }
        var startTime = TimeProvider.GetUtcNow();
        LastExposureStartTime = startTime;
        LastExposureFrameType = frameType;
        return ValueTask.FromResult(startTime);
    }

    public ValueTask StopExposureAsync(CancellationToken cancellationToken = default)
    {
        if (CanStopExposure && Connected)
        {
            return SafeValueTask(() => _camera.StopExposure());
        }
        else
        {
            throw new InvalidOperationException("Failed to stop exposure");
        }
    }

    public ValueTask AbortExposureAsync(CancellationToken cancellationToken = default)
    {
        if (CanAbortExposure && Connected)
        {
            return SafeValueTask(() => _camera.AbortExposure());
        }
        else
        {
            throw new InvalidOperationException("Failed to abort exposure");
        }
    }

    public ValueTask StartPulseGuideAsync(GuideDirection direction, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        var durationMs = (int)duration.Round(TimeSpanRoundingType.Millisecond).TotalMilliseconds;

        if (Connected)
        {
            return SafeValueTask(() => _camera.PulseGuide((int)direction, durationMs));
        }
        else
        {
            throw new InvalidOperationException("Camera is not connected, cannot pulse guide");
        }
    }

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

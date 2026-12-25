using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Lib.Astrometry.Catalogs;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Devices.Fake.Disturbance;
using TianWen.Lib.Devices.Fake.Disturbance.Terms;
using TianWen.Lib.Imaging;

namespace TianWen.Lib.Devices.Fake;

internal sealed class FakeCameraDriver : FakeDeviceDriverBase, ICameraDriver, IVideoCameraDriver
{
    public FakeCameraDriver(FakeDevice fakeDevice, IServiceProvider serviceProvider) : base(fakeDevice, serviceProvider)
    {
        var preset = GetPreset(fakeDevice);
        PixelSizeX = preset.PixelSize;
        PixelSizeY = preset.PixelSize;
        MaxBinX = preset.MaxBin;
        MaxBinY = preset.MaxBin;
        CameraXSize = preset.Width;
        CameraYSize = preset.Height;
        GainMin = preset.GainMin;
        GainMax = preset.GainMax;
        MaxADU = preset.MaxADU;
        SensorType = preset.SensorType;
    }

    // Guards the camera settings and the per-exposure snapshots below, written by the async driver calls and
    // read by the synthetic frame render (star-field synthesis, not a UI render thread). A lock rather than a
    // CAS swap because several fields move together (ROI + binning, a pointing snapshot's RA/Dec/pier side).
    private readonly Lock _lock = new Lock();
    private readonly Random _frameRng = new Random(42);

    protected override void OnConnected()
    {
        // The hub is resolved HERE, never from a frame's end: that runs on the exposure timer, and a host going down
        // marks its service provider disposed BEFORE it disposes the hub, which then disconnects this camera. A frame
        // ending in that window asked a disposed provider for the hub and threw on the clock's thread (#2025's CI).
        _hub ??= ServiceProvider.GetService<IDeviceHub>();

        // Initialize sensor readout area to full frame on first connect.
        // BinX must be set first: NumX/NumY setters validate against binned size.
        lock (_lock)
        {
            if (_cameraSettings.BinX <= 0)
            {
                _cameraSettings = _cameraSettings with { BinX = 1 };
            }
            if (_cameraSettings.Width <= 0)
            {
                _cameraSettings = _cameraSettings with { Width = (ushort)CameraXSize };
            }
            if (_cameraSettings.Height <= 0)
            {
                _cameraSettings = _cameraSettings with { Height = (ushort)CameraYSize };
            }
        }

        // Read PE simulation parameters from device URI query params
        if (_fakeDevice.Query.QueryValue(DeviceQueryKey.PePeriodSeconds) is { } pePeriod
            && double.TryParse(pePeriod, System.Globalization.CultureInfo.InvariantCulture, out var period)
            && period > 0)
        {
            PePeriodSeconds = period;
        }
        if (_fakeDevice.Query.QueryValue(DeviceQueryKey.PePeakTopeakArcsec) is { } peAmplitude
            && double.TryParse(peAmplitude, System.Globalization.CultureInfo.InvariantCulture, out var amplitude)
            && amplitude >= 0)
        {
            PePeakTopeakArcsec = amplitude;
        }
    }

    /// <summary>The exposure that was under way is lost with the connection, and a picture that was not fetched.</summary>
    protected override void OnOpenedAgain()
    {
        Interlocked.Exchange(ref _cameraState, (int)CameraState.Idle);
        lock (_lock)
        {
            _lastImageData = null;
        }
    }

    private Imaging.Channel? _lastImageData;
    private bool _handedOver; // the last exposure's picture was taken (ReleaseImageData) and is no longer here

    // Recycled buffers returned by consumers via ChannelBuffer.onRelease.
    // Camera picks from here before allocating fresh in Render(dest:).
    private readonly System.Collections.Concurrent.ConcurrentBag<float[,]> _freeBuffers = new();
    private CameraSettings _cameraSettings;
    private CameraSettings _exposureSettings;
    private ExposureData? _exposureData;
    private short _gain;
    private int _offset;
    private int _cameraState = (int)CameraState.Idle;

    // Which exposure the state belongs to, counted up under _lock as one starts: a picture rendered for an exposure is
    // stored only while that exposure is still the camera's (StopExposureCore).
    private long _exposureNumber;
    private ITimer? _exposureTimer;

    /// <summary>
    /// Ground-truth focuser step position used by the synthetic star renderer
    /// to compute defocus (and therefore PSF FWHM). Defaults to 1000 to match
    /// <see cref="FakeFocuserDriver"/>'s default base best focus, so a vanilla
    /// fake-camera + fake-focuser pair lands on sharp frames once the focuser
    /// reaches step 1000 (initial position is 980 -- jog +20 or use the goto
    /// input). AutoFocus tests override this explicitly to verify the V-curve
    /// fit converges back from a deliberately-drifted FocusPosition.
    /// </summary>
    public int TrueBestFocus { get; set; } = 1000;

    // Cooling simulation
    private double _ccdTemperature = 20.0;
    private double _heatsinkTemperature = 20.0;
    private double _setpointTemperature = 20.0;
    private bool _coolerOn;
    private double _coolerPower;
    private double _ccdCeiling = double.PositiveInfinity;

    /// <summary>
    /// Test seam: the camera reports NO heat sink (as QHY and ZWO do) and the room is <paramref name="ambientC"/>;
    /// with <paramref name="sensorCannotPassAmbient"/> the sensor never reads above it, as a real cooler cannot warm one past ambient.
    /// </summary>
    internal void MakeHeatsinkless(double ambientC, bool sensorCannotPassAmbient)
    {
        HasHeatsink = false;
        _heatsinkTemperature = ambientC;
        _ccdCeiling = sensorCannotPassAmbient ? ambientC : double.PositiveInfinity;
    }

    private double _maxCoolerStepPerRead = 1.0;
    private readonly List<(double SetpointC, double SensorC)> _setpointsGiven = [];

    /// <summary>
    /// Test seam: a lagging cooler. The sensor moves at most <paramref name="maxCPerRead"/> degrees toward the setpoint per
    /// read of its temperature (a degree, the fake's own speed, by default), so a setpoint can run ahead of the sensor.
    /// </summary>
    internal void MakeCoolerLag(double maxCPerRead) => _maxCoolerStepPerRead = maxCPerRead;

    private int _unreadableTemperatureReads;
    private bool _unreadableTemperatureThrows;

    /// <summary>
    /// Test seam: the next <paramref name="reads"/> reads of the sensor's temperature fail, thrown as a transient fault when
    /// <paramref name="throws"/> and answered NaN otherwise; the sensor does not move on such a read.
    /// </summary>
    internal void MakeNextTemperatureReadsUnreadable(int reads, bool throws)
    {
        _unreadableTemperatureReads = reads;
        _unreadableTemperatureThrows = throws;
    }

    private bool _wholeDegreeSetpoint;

    /// <summary>
    /// Test seam: the camera takes whole degrees only, rounding to the nearest exactly as <c>DALCameraDriver</c> does, so a
    /// test can see a ceiling that a fractional setpoint would silently lose.
    /// </summary>
    internal void MakeWholeDegreeSetpoint() => _wholeDegreeSetpoint = true;

    public double SetpointResolutionC => _wholeDegreeSetpoint ? 1d : 0d;

    /// <summary>Null, a camera that takes any setpoint, until <see cref="MakeSetpointRange"/> gives it one.</summary>
    public (double MinC, double MaxC)? SetpointRangeC { get; private set; }

    /// <summary>Test seam: the camera takes setpoints from <paramref name="minC"/> to <paramref name="maxC"/> and refuses the rest, as a native camera does.</summary>
    internal void MakeSetpointRange(double minC, double maxC) => SetpointRangeC = (minC, maxC);

    private int _setpointsToFail;

    /// <summary>Test seam: the next <paramref name="count"/> setpoints fail as a vendor SDK's set does, and are not taken.</summary>
    internal void MakeNextSetpointsFail(int count) => _setpointsToFail = count;

    /// <summary>Test seam: every setpoint this camera was given, with the sensor's reading when it was given.</summary>
    internal IReadOnlyList<(double SetpointC, double SensorC)> SetpointsGiven => _setpointsGiven;

    /// <summary>Test seam: <see cref="CanGetCoolerPower"/> false makes the camera one that cannot report its cooler power.</summary>
    internal void MakeCoolerPowerUnreadable() => CanGetCoolerPower = false;

    public bool CanGetCoolerPower { get; private set; } = true;

    public bool CanGetCoolerOn { get; } = true;

    public bool CanSetCoolerOn { get; } = true;

    public bool CanGetCCDTemperature { get; } = true;

    public bool CanSetCCDTemperature { get; private set; } = true;

    /// <summary>Test seam: a camera whose sensor temperature cannot be set, as ASCOM answers with NotImplemented.</summary>
    internal void MakeSetpointNotSettable() => CanSetCCDTemperature = false;

    /// <summary>Whether the fake reports a heat-sink temperature; false models a fan-cooled body that gives none (#1842).</summary>
    public bool HasHeatsink { get; set; } = true;

    public bool CanGetHeatsinkTemperature => HasHeatsink;

    public bool CanStopExposure { get; } = true;

    public bool CanAbortExposure { get; } = true;

    public bool CanFastReadout { get; } = false;

    public bool CanSetBitDepth { get; } = false;

    public bool CanPulseGuide { get; } = true;

    /// <summary>
    /// Forwards the coupled mount's answer, because an ST-4 pulse from this camera IS a pulse on
    /// that mount -- a camera cannot be more capable than the thing its cable is plugged into. With
    /// no mount coupled the in-camera fallback shifts a per-axis accumulator, so a diagonal pulse is
    /// fine.
    /// </summary>
    public bool CanPulseGuideSimultaneously
        => ResolveCoupledMount() is { CanPulseGuide: true } mount
            ? mount.CanPulseGuideSimultaneously
            : true;

    // Accumulated star position (PE drift + ST-4 corrections share the same integrator)
    private double _starPositionX;
    private double _starPositionY;
    private long _peStartTicks;  // phase reference (never updated)
    private long _lastPeTicks;   // last integration timestamp

    // ── Part 2: guide-camera mount coupling ──────────────────────────────────
    // The guide star drifts on the sensor by the coupled mount's misalignment
    // pointing change (the fake SkyWatcher mount drifts mostly in Dec while
    // tracking about a tilted polar axis). Guide corrections counter that drift
    // by MOVING THE MOUNT: pulses routed to the mount directly
    // (pulseGuideSource=Mount/Auto) or via this camera's ST-4 port
    // (pulseGuideSource=Camera, forwarded as if a guide cable were wired to the
    // mount's autoguide port) change the encoders and hence the pointing the
    // next exposure snapshots: the loop closes through the mount with no
    // session awareness; the camera self-resolves the mount from the device
    // hub, mirroring how it self-resolves the catalog DB. The in-camera
    // _starPositionX/Y integrator only models sensor-visible periodic error
    // (worm PE never appears in encoder/pointing reads) plus, when no mount is
    // coupled at all, the legacy self-contained ST-4 shift for standalone tests.
    // Cached pointing is read in the (async) StartExposureAsync and consumed by
    // the (sync) render path; both are guarded by _lock.

    /// <summary>
    /// Whether this camera renders against the mount the hub holds. On by default, the production shape.
    /// A test that wants the self-contained drift turns it off HERE, on the camera's own driver: hub
    /// presence cannot be the switch, because a session's initialisation adopts its mount into the hub
    /// (<c>ControllableDeviceBase.ConnectAsync</c>), and this instance is the one the hub adopts with it.
    /// </summary>
    public bool CouplesToMount { get; set; } = true;

    private IDeviceHub? _hub;
    private IMountDriver? _coupledMount;
    private Transform? _coupledMountTransform; // reused SOFA transform for native -> J2000 (built once, time refreshed per exposure)
    private bool _mountRefCaptured;     // reference (zero-drift) pointing captured?
    private double _mountRefRa;         // believed RA at first guide exposure (J2000 hours)
    private double _mountRefDec;        // believed Dec (J2000 degrees)
    private double _mountCachedRa;      // mount RA snapshot from the last StartExposureAsync (J2000 hours)
    private double _mountCachedDec;     // mount Dec snapshot (J2000 degrees)
    private bool _mountPointingValid;   // a snapshot has been taken at least once

    // Which side of the pier the OTA is PHYSICALLY on, snapshotted per exposure from the coupled
    // mount's mechanical state (IFakeMechanicalPointingStateSource). A German mount looking through
    // the pole carries its whole instrument assembly -- OTA, camera, guide scope -- turned over, so
    // everything downstream of it arrives rotated 180 degrees. Unknown for a mount with no mechanical
    // model (and for an alt-az, which has no pier side at all), which renders square. Guarded by
    // _lock like the other snapshots.
    private PointingState _mountCachedPierSide = PointingState.Unknown;

    // Sensor-side seeing (SensorDelta): a one-term DisturbanceModel built lazily on the first frame
    // after SeeingArcsec is set, then cached so the per-frame draw advances off a stable epoch.
    private DisturbanceModel? _sensorModel;
    private DateTimeOffset? _seeingEpoch;

    // Main-camera-only: (true - believed) J2000 pointing delta snapshot taken per
    // exposure when the coupled mount models hidden alignment errors
    // (IFakeTruePointingSource). The stamped Target is a believed-pointing quantity
    // (session/preview stamp it from the mount's public reads), but the sensor sees
    // the TRUE sky - the render path shifts the catalog projection centre by this
    // delta so a plate solve of a main frame reveals the hidden cone/polar error
    // (which is exactly what the centering loop syncs away). Stays (0, 0) for guide
    // cameras (their projection centre is the live true pointing already), real
    // mounts, or no coupled mount. Guarded by _lock like the other snapshots.
    private double _trueMinusBelievedRa;  // J2000 hours
    private double _trueMinusBelievedDec; // J2000 degrees

    /// <summary>
    /// True when this fake camera is the rig's guide camera (its URI names it so).
    /// Reuses the same path convention <see cref="GetPreset"/> keys off to pick the
    /// IMX178M preset, so "the guide cam" is identified consistently. Only the guide
    /// camera couples its rendered star field to the mount's drift; main imaging
    /// cameras render at their stamped <see cref="Target"/> and must not double-count
    /// the drift (the session's centering loop plate-solves and re-syncs them).
    /// </summary>
    private bool IsGuideCamera => _fakeDevice.DeviceUri.AbsolutePath.Contains("GuideCam", StringComparison.OrdinalIgnoreCase);

    // The guide scope's aim relative to the main OTA's, as the polar pair it physically is: a
    // distance and a bearing, both fixed in the INSTRUMENT frame by how the scope is bolted on.
    // Stated as an east/north pair here only so the default rig reads as the ~10' misalignment of a
    // typical mini guide scope in adjustable rings rather than as two derived decimals.
    private const double DefaultGuideOffsetEastArcmin = 9.0;
    private const double DefaultGuideOffsetNorthArcmin = -6.0;

    /// <summary>
    /// How far the guide scope aims from the main OTA's axis, arcminutes (guide camera only). The
    /// guide scope never points exactly where the mount believes the main OTA points, so the catalog
    /// star field is projected at the mount pointing offset by this.
    /// </summary>
    internal double GuideOffsetArcmin { get; set; }
        = double.Hypot(DefaultGuideOffsetEastArcmin, DefaultGuideOffsetNorthArcmin);

    /// <summary>
    /// The bearing of that offset, degrees, as a position angle in the INSTRUMENT frame: 0 points
    /// along the instrument's own "north", rising toward its "east". It is fixed by the guide scope's
    /// rings, NOT by the sky, so a meridian flip turns it over with the rest of the assembly and the
    /// offset lands on the opposite side of the target. Splitting it into sky-frame RA and Dec
    /// components -- which is how this used to be written -- states it in a frame it does not live in,
    /// and a flip then silently leaves the guide scope aiming somewhere the rig cannot put it.
    /// </summary>
    internal double GuideOffsetBearingDeg { get; set; }
        = double.RadiansToDegrees(Math.Atan2(DefaultGuideOffsetEastArcmin, DefaultGuideOffsetNorthArcmin));

    /// <summary>
    /// This camera's roll in its focuser, degrees -- how the sensor is clocked relative to the
    /// instrument it is bolted to, and so a constant of the rig, not of where it points. Real guide
    /// cams are never square; the guider's calibration sweep measures the angle empirically, so a
    /// guide camera defaults to a non-zero roll to exercise that path while a main imaging camera
    /// defaults to square and renders north-up.
    /// <para>
    /// This is NOT the field rotation the sensor sees: that is this angle plus whatever the mount
    /// contributes, which <see cref="FieldRotationDeg"/> resolves.
    /// </para>
    /// </summary>
    internal double CameraRollDeg
    {
        get => _cameraRollDeg ?? (IsGuideCamera ? DefaultGuideCameraRollDeg : 0.0);
        set => _cameraRollDeg = value;
    }

    private double? _cameraRollDeg;

    private const double DefaultGuideCameraRollDeg = 15.0;

    /// <summary>
    /// Pointing jump (arcseconds) between consecutive guide exposures beyond which the coupled
    /// mount is considered to have slewed (GOTO) rather than drifted: misalignment drift is
    /// arcseconds-per-minute, so 10 arcminutes between frames can only be a slew. On detection the
    /// zero-drift reference re-baselines to the new pointing and the in-camera star-position
    /// integrator resets: the guide cam sees a fresh field at the new target instead of the old
    /// field offset by the (sensor-dwarfing) slew distance.
    /// </summary>
    private const double SlewDetectionThresholdArcsec = 600.0;

    /// <summary>Periodic error period in seconds (typical worm gear ~10 minutes).</summary>
    internal double PePeriodSeconds { get; set; } = 600.0;

    /// <summary>
    /// Periodic error peak-to-peak amplitude in arcseconds (typical ~20").
    /// </summary>
    internal double PePeakTopeakArcsec { get; set; } = 20.0;

    /// <summary>
    /// Atmospheric seeing (arcsec). When &gt; 0, a per-frame zero-mean centroid wander is added to
    /// the rendered star position (the canonical <see cref="AtmosphericSeeingTerm"/> via
    /// <see cref="DisturbanceModel.SensorDelta"/>). This is a SENSOR-side disturbance: a mount pulse
    /// cannot null it, so it is the irreducible noise floor a guide loop sees. 0 = off (default).
    /// </summary>
    internal double SeeingArcsec { get; set; }

    /// <summary>Deterministic seed for the seeing draw, so a coupled scenario replays identically.</summary>
    internal int SeeingSeed { get; set; } = 101;

    /// <summary>
    /// Guide rate in pixels per second, derived from 0.5x sidereal rate and the camera's pixel scale.
    /// Falls back to 2 px/s when FocalLength is not configured (typical for ~130mm guide scope + small pixels).
    /// </summary>
    internal double GuideRatePixelsPerSecond
    {
        get
        {
            if (FocalLength <= 0)
            {
                return 2.0; // sensible default for guide cameras
            }
            const double halfSiderealArcsecPerSec = 15.041 * 0.5;
            var pixelScaleArcsec = Astrometry.CoordinateUtils.PixelScaleArcsec(PixelSizeX, FocalLength);
            return halfSiderealArcsecPerSec / pixelScaleArcsec;
        }
    }

    /// <summary>
    /// PE displacement amplitude in pixels (half the peak-to-peak swing).
    /// </summary>
    private double PeAmplitudePixels
    {
        get
        {
            var pixelScaleArcsec = FocalLength > 0 ? Astrometry.CoordinateUtils.PixelScaleArcsec(PixelSizeX, FocalLength) : 3.8; // ~130mm + 2.4µm default
            return PePeakTopeakArcsec / 2.0 / pixelScaleArcsec;
        }
    }

    /// <summary>
    /// PE drift rate amplitude in pixels/second.
    /// Derived from peak-to-peak arcsec → amplitude pixels → rate via ω.
    /// </summary>
    private double PeRateAmplitude => 2.0 * Math.PI / PePeriodSeconds * PeAmplitudePixels;

    /// <summary>
    /// Updates the PE component of the star position. Called each frame before rendering.
    /// STANDALONE ONLY (no coupled mount): the original wall-clock sine integration, kept for the
    /// self-contained unit-test camera. When a mount IS coupled, periodic error is the mount's
    /// responsibility: it rides on the mount's TRUE pointing (FakeSkywatcher's positional
    /// <see cref="Disturbance.Terms.PeriodicErrorTerm"/>, keyed to the RA worm encoder) and reaches
    /// the sensor through the moving projection centre (guide cam: the live mount pointing snapshot;
    /// main cam: the true-minus-believed delta). Applying it here too would double-count it
    /// (<c>_starPositionX</c> + the mount-drift term both carrying the same swing).
    /// </summary>
    private void IntegratePeDrift()
    {
        if (PePeakTopeakArcsec <= 0)
        {
            return;
        }

        // Coupled: the mount owns periodic error (see remarks). Leave _starPositionX untouched; 
        // when coupled, ST-4 forwards to the mount and never writes it either, so it stays 0.
        if (ResolveCoupledMount() is not null)
        {
            return;
        }

        var now = TimeProvider.GetTimestamp();
        if (_peStartTicks == 0)
        {
            _peStartTicks = now;
            _lastPeTicks = now;
            return;
        }

        var dt = TimeProvider.GetElapsedTime(_lastPeTicks).TotalSeconds;
        _lastPeTicks = now;

        // Phase from session start (stable reference, not affected by dt update)
        var phase = TimeProvider.GetElapsedTime(_peStartTicks).TotalSeconds;
        var driftRate = PeRateAmplitude * Math.Sin(2.0 * Math.PI * phase / PePeriodSeconds);
        _starPositionX += driftRate * dt;
    }

    /// <summary>
    /// Per-frame atmospheric-seeing centroid wander in PIXELS, from the canonical
    /// <see cref="AtmosphericSeeingTerm"/> via <see cref="DisturbanceModel.SensorDelta"/>. Returns
    /// (0, 0) when <see cref="SeeingArcsec"/> is off or the pixel scale is unavailable. The term is
    /// idempotent within a single instant (one fresh draw per advancing frame), so repeated reads at
    /// the same time are safe. Converts the term's native arcsec to pixels via the camera's pixel
    /// scale -- a pure sensor offset, never folded back into the mount pointing.
    /// </summary>
    private (double X, double Y) SeeingOffsetPixels()
    {
        if (SeeingArcsec <= 0.0 || FocalLength <= 0)
        {
            return (0.0, 0.0);
        }
        _sensorModel ??= new DisturbanceModel(new IDisturbanceTerm[] { new AtmosphericSeeingTerm(SeeingArcsec, SeeingSeed) });
        var epoch = _seeingEpoch ??= TimeProvider.GetUtcNow();
        var elapsedSeconds = (TimeProvider.GetUtcNow() - epoch).TotalSeconds;

        var (dRaArcsec, dDecArcsec) = _sensorModel.SensorDelta(new DisturbanceContext(elapsedSeconds, double.NaN));
        var pixelScaleArcsec = Astrometry.CoordinateUtils.PixelScaleArcsec(PixelSizeX, FocalLength);
        if (pixelScaleArcsec <= 0.0)
        {
            return (0.0, 0.0);
        }
        return (dRaArcsec / pixelScaleArcsec, dDecArcsec / pixelScaleArcsec);
    }

    public bool UsesGainValue { get; private set; } = true;

    public bool UsesGainMode { get; } = false;

    public bool UsesOffsetValue { get; private set; } = true;

    public bool UsesOffsetMode { get; } = false;

    public double PixelSizeX { get; }

    public double PixelSizeY { get; }

    public short MaxBinX { get; }

    public short MaxBinY { get; }

    public int BinX
    {
        get
        {
            lock (_lock)
            {
                return _cameraSettings.BinX;
            }
        }

        set
        {
            if (value < 0 || value > MaxBinX)
            {
                throw new ArgumentException($"Bin must be between 0 and {MaxBinX}");
            }

            lock (_lock)
            {
                _cameraSettings = _cameraSettings with { BinX = (byte)value };
            }
        }
    }

    public int BinY { get => BinX; set => BinX = value; }

    public int StartX
    {
        get
        {
            lock (_lock)
            {
                return _cameraSettings.StartX;
            }
        }

        set
        {
            // Inside the BINNED sensor, as DAL's setter rules. It compared against PixelSizeX, the pixel pitch in
            // microns, so every origin past a few pixels threw.
            if (value < 0 || value * BinX >= CameraXSize)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "StartX must be between 0 and Camera size (binned)");
            }

            lock (_lock)
            {
                _cameraSettings = _cameraSettings with { StartX = value };
            }
        }
    }

    public int StartY
    {
        get
        {
            lock (_lock)
            {
                return _cameraSettings.StartY;
            }
        }

        set
        {
            if (value < 0 || value * BinY >= CameraYSize)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "StartY must be between 0 and Camera size (binned)");
            }

            lock (_lock)
            {
                _cameraSettings = _cameraSettings with { StartY = value };
            }
        }
    }

    public int NumX
    {
        get
        {
            if (!Connected)
            {
                throw new InvalidOperationException("Camera is not connected");
            }

            return _cameraSettings.Width;
        }

        set
        {
            if (!Connected)
            {
                throw new InvalidOperationException("Camera is not connected");
            }
            // <=, not <, as DAL's: the full binned frame is value * BinX == the sensor width, which the strict test
            // rejected, so no caller could ask the fake for its whole sensor.
            else if (value >= 1 && value * BinX <= CameraXSize)
            {
                lock (_lock)
                {
                    _cameraSettings = _cameraSettings with { Width = value };
                }
            }
            else
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Width must be between 1 and Camera size (binned)");
            }
        }
    }

    public int NumY
    {
        get
        {
            if (!Connected)
            {
                throw new InvalidOperationException("Camera is not connected");
            }

            return _cameraSettings.Height;
        }

        set
        {
            if (!Connected)
            {
                throw new InvalidOperationException("Camera is not connected");
            }
            else if (value >= 1 && value * BinY <= CameraYSize)
            {
                lock (_lock)
                {
                    _cameraSettings = _cameraSettings with { Height = value };
                }
            }
            else
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Height must be between 1 and Camera size (binned)");
            }
        }
    }

    /// <inheritdoc/>
    /// <remarks>Both under the one lock the stream reads the size under, so it sees the old size or the new one, as DAL's does.</remarks>
    public void SetFrameSize(int width, int height)
    {
        if (!Connected)
        {
            throw new InvalidOperationException("Camera is not connected");
        }
        if (width < 1 || width * BinX > CameraXSize)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be between 1 and Camera size (binned)");
        }
        if (height < 1 || height * BinY > CameraYSize)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be between 1 and Camera size (binned)");
        }

        lock (_lock)
        {
            _cameraSettings = _cameraSettings with { Width = width, Height = height };
        }
    }

    public int CameraXSize { get; }

    public int CameraYSize { get; }

    private string _readoutMode = "Normal";

    /// <summary>None, as a camera says that has only one. Test seam: what one with several offers.</summary>
    public IReadOnlyList<string> ReadoutModes { get; internal set; } = [];

    public ValueTask<string?> GetReadoutModeAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult<string?>(_readoutMode);

    public ValueTask SetReadoutModeAsync(string? value, CancellationToken cancellationToken = default)
    {
        if (!Connected)
        {
            throw new InvalidOperationException("Camera is not connected");
        }
        else if (value is not "Normal" && (value is null || !ReadoutModes.Contains(value)))
        {
            throw new ArgumentException("Readout mode must be \"Normal\"", nameof(value));
        }
        _readoutMode = value;
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> GetFastReadoutAsync(CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("Fast readout not supported");

    public ValueTask SetFastReadoutAsync(bool value, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("Fast readout not supported");

    public Imaging.Channel? ImageData
    {
        get
        {
            if (!Connected)
            {
                throw new InvalidOperationException("Camera is not connected");
            }
            ThrowIfUnplugged();

            EndExposureIfDue();

            lock (_lock)
            {
                return WithholdsPicture ? null : _lastImageData;
            }
        }
    }

    /// <summary>Test seam: the picture reads as absent while <see cref="GetImageReadyAsync"/> still says it is ready, as a driver whose frame cannot be turned into an image.</summary>
    internal volatile bool WithholdsPicture;

    public void ReleaseImageData()
    {
        lock (_lock)
        {
            // The picture went to the Image in GetImageAsync, buffer and all, so there is none to hand over a second time: a native
            // driver's reads as absent from here on too (DALCameraDriver). GetImageReadyAsync still returns true until the next StartExposureAsync.
            _handedOver |= _lastImageData is not null;
            _lastImageData = null;
        }
    }

    public ValueTask<BitDepth?> GetBitDepthAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult<BitDepth?>(Imaging.BitDepth.Int16);

    public ValueTask SetBitDepthAsync(BitDepth? value, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("Cannot change bit depth");

    /// <summary>Test seam: a camera with neither a gain nor an offset, as a CCD is: none to set, and none it can say.</summary>
    internal void MakeWithoutGainAndOffset() => (UsesGainValue, UsesOffsetValue) = (false, false);

    /// <summary>Test seam: the camera takes a gain without a word and stays at the one it had, as a Canon's driver does with one its body has not.</summary>
    internal bool DropsGains { get; set; }

    private readonly List<short> _gainsGiven = [];

    /// <summary>Test seam: every gain this camera was given, in order.</summary>
    internal IReadOnlyList<short> GainsGiven => _gainsGiven;

    /// <summary>Test seam: the camera does not answer when asked its gain, as one behind a lost network does not.</summary>
    internal bool FailsGainReads { get; set; }

    /// <summary>Test seam: the camera answers that it cannot say its gain, as a native one does that stands outside the range its SDK gives.</summary>
    internal bool AnswersGainUnknown { get; set; }

    public ValueTask<short> GetGainAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfUnplugged();
        if (FailsGainReads)
        {
            return ValueTask.FromException<short>(new System.IO.IOException("The camera does not answer for its gain"));
        }

        lock (_lock)
        {
            return ValueTask.FromResult(UsesGainValue && !AnswersGainUnknown ? _gain : short.MinValue);
        }
    }

    public ValueTask SetGainAsync(short value, CancellationToken cancellationToken = default)
    {
        ThrowIfUnplugged();
        if (value < GainMin || value > GainMax)
        {
            throw new ArgumentException($"Gain must be between {GainMin} and {GainMax}", nameof(value));
        }

        lock (_lock)
        {
            _gainsGiven.Add(value);
            _gain = DropsGains ? _gain : value;
        }
        return ValueTask.CompletedTask;
    }

    public short GainMin { get; }

    public short GainMax { get; }

    public IReadOnlyList<string> Gains { get; } = [];

    public ValueTask<int> GetOffsetAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfUnplugged();
        lock (_lock)
        {
            return ValueTask.FromResult(UsesOffsetValue ? _offset : int.MinValue);
        }
    }

    public ValueTask SetOffsetAsync(int value, CancellationToken cancellationToken = default)
    {
        ThrowIfUnplugged();
        if (value < OffsetMin || value > OffsetMax)
        {
            throw new ArgumentException($"Offset must be between {OffsetMin} and {OffsetMax}", nameof(value));
        }

        lock (_lock)
        {
            _offset = value;
        }
        return ValueTask.CompletedTask;
    }

    public int OffsetMin { get; } = 0;

    public int OffsetMax { get; } = 100;

    public IReadOnlyList<string> Offsets { get; } = [];

    public double ExposureResolution { get; } = 0.01d;

    public int MaxADU { get; }

    public double FullWellCapacity => throw new NotImplementedException();

    public double ElectronsPerADU => throw new NotImplementedException();

    public DateTimeOffset? LastExposureStartTime
    {
        get
        {
            lock (_lock)
            {
                return _exposureData?.StartTime;
            }
        }
    }

    public TimeSpan? LastExposureDuration
    {
        get
        {
            lock (_lock)
            {
                return _exposureData?.ActualDuration;
            }
        }
    }

    /// <summary>Test seam: how long the last exposure was asked to be, known from its start on; <see cref="LastExposureDuration"/> is how long it was, once it is over.</summary>
    internal TimeSpan? LastExposureIntended
    {
        get
        {
            lock (_lock)
            {
                return _exposureData?.IntendedDuration;
            }
        }
    }

    public FrameType LastExposureFrameType
    {
        get
        {
            lock (_lock)
            {
                return _exposureData?.FrameType ?? FrameType.None;
            }
        }
    }

    public SensorType SensorType { get; }

    public int BayerOffsetX { get; } = 0;

    public int BayerOffsetY { get; } = 0;

    public string? Telescope { get; set; }
    public int FocalLength { get; set; }
    public int? Aperture { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }

    public double? SiteElevation { get; set; }
    public Filter Filter { get; set; } = Filter.Unknown;
    /// <summary>
    /// The focuser's position as the session last gave it, <see cref="FocuserPositions.None"/> until it gives one: a camera
    /// with no focuser wired up (a guide camera) renders in perfect focus. Never a sign test, since a focuser's position can
    /// be negative (IFocuserDriver.MinStep).
    /// </summary>
    public int FocusPosition { get; set; } = FocuserPositions.None;
    public Target? Target { get; set; }

    /// <inheritdoc />
    public Imaging.GuidingStats? GuideStats { get; set; }

    /// <summary>
    /// When set together with <see cref="Target"/> and <see cref="TrueBestFocus"/>,
    /// renders catalog stars from Tycho-2 projected onto the sensor via TAN projection
    /// instead of generating random star positions.
    /// <para>
    /// Normally left for the driver to resolve itself, lazily, from the DI-provided
    /// <see cref="FakeDeviceDriverBase.External"/> on the first exposure (see
    /// <see cref="StartExposureAsync"/>) -- so nothing in the session / shared layer
    /// needs to know this fake-only dependency exists. Test code may assign it
    /// directly, which short-circuits the lazy resolve.
    /// </para>
    /// </summary>
    public ICelestialObjectDB? CelestialObjectDB { get; set; }

    // One-shot gate for the lazy catalog-DB resolve in StartExposureAsync.
    // 0 = open (not yet claimed), 1 = claimed (resolve in-flight or finished).
    // Claimed atomically via Interlocked so at most one caller ever runs the
    // (idempotent) resolve even if two exposures overlap -- the resolve block
    // sits BEFORE the camera-state CAS, so it is not otherwise serialised. The
    // gate is reset to 0 only on cancellation, so a genuinely transient OCE stays
    // retryable while a real failure (DB unavailable) gives up for good (avoids
    // re-awaiting every exposure).
    private int _catalogDbResolveGate;

    /// <summary>
    /// Simulated cloud coverage (0.0 = clear, 1.0 = overcast). Applied to rendered frames
    /// as streaky attenuation + diffuse glow. Set dynamically during a session to simulate
    /// clouds rolling in/out.
    /// </summary>
    public double CloudCoverage { get; set; }

    /// <summary>
    /// Which deck <see cref="CloudCoverage"/> describes. Coverage says how much of the sky is
    /// covered; this says what the covering is made of, and the two together are what decide
    /// whether a session shrugs, pauses and recovers, or gives the target up. Thin cirrus over the
    /// whole sky and a closed stratus deck are both coverage 1.0 and could hardly be less alike to
    /// a star detector.
    /// </summary>
    public CloudLayer CloudLayer { get; set; } = CloudLayer.Altocumulus;

    /// <summary>
    /// Test seam: how many times as bright as a dark sky the sky is, as a Moon or a dawn makes it. The light it adds carries its own shot noise, so fewer
    /// stars stand out of it, and those that do are as bright as before.
    /// </summary>
    internal double SkyBrightness { get; set; } = 1.0;

    /// <summary>Test seam: how many stars the field holds that is drawn where no catalogue is bound. A smaller number leaves out the last of the same stars.</summary>
    internal int FieldStarCount { get; set; } = 50;

    /// <summary>The sky's level per second and the width of the band its noise is drawn from, for the renderers: <see cref="SkyBrightness"/> times the dark sky's.</summary>
    private (double Level, double NoiseWidth) SkyOf(double exposureSeconds)
    {
        const double darkLevel = 100.0;
        const double darkNoiseWidth = 5.0;
        // The variance of an even band is a twelfth of its width squared, and of shot noise the light itself.
        var added = Math.Max(0.0, SkyBrightness - 1.0) * darkLevel * exposureSeconds;
        return (darkLevel * SkyBrightness, Math.Sqrt(darkNoiseWidth * darkNoiseWidth + 12.0 * added));
    }

    /// <summary>
    /// Fixed sky mottle, as a fraction of the sky level (0 = off): a gain per 64 px block drawn once from a fixed hash, so it
    /// is the SAME on every frame, like the dust, vignetting and light-pollution structure a real sensor's sky carries.
    /// Without it a simulated clear sky is shot noise alone, and the sky patchiness (<c>Image.SkyPatchiness</c>, the tile
    /// medians' residual about a smooth surface) of two clear frames is the ratio of two noise draws, which reads 1.0 to 1.7 and
    /// makes the session's live cloud judge call a clear frame cloud one time in five (#1977). Real clear skies hold a floor, so
    /// it is on by default (<see cref="DefaultSkyMottle"/>): every fake-driven run, the functional suites and an unattended GUI
    /// or TUI run on fake devices alike, images a clear sky the judge reads as clear.
    /// <para><b>The field is smooth.</b> A block keeps its own gain across its interior, so a 64 px tile's median is its
    /// block's (the floor the patchiness needs), and eases to its neighbour's over <see cref="SkyMottleRampHalf"/> pixels either
    /// side of the edge. A hard step at the edge was found as a row of faint "stars" by the built-in guider on a starless
    /// overcast frame, so it re-acquired a new one every frame where it should have failed acquisition
    /// (<c>FakeCameraMountCouplingTests.GivenCloudWhenGuidingRestartsWithReusedCalibrationThenAcquisitionFailsLoudly</c>).</para>
    /// </summary>
    public double SkyMottle { get; set; } = DefaultSkyMottle;

    /// <summary>The default <see cref="SkyMottle"/>: 1 % of the sky level.</summary>
    public const double DefaultSkyMottle = 0.01;

    private const int SkyMottleBlock = 64;

    /// <summary>Half the width, in pixels, of the ramp between two blocks' gains, centred on the edge between them.</summary>
    private const int SkyMottleRampHalf = 8;

    /// <summary>A block's gain, from a hash of its position: fixed across frames, independent between blocks.</summary>
    private static float SkyMottleGain(int blockX, int blockY, double fraction)
    {
        var h = unchecked((uint)(blockX * 73856093) ^ (uint)(blockY * 19349663));
        h = unchecked((h ^ (h >> 13)) * 1274126177u);
        var unit = ((h ^ (h >> 16)) & 0xFFFF) / 32767.5 - 1.0; // [-1, 1]
        return (float)(1.0 + fraction * unit);
    }

    /// <summary>
    /// How far a pixel (along one axis) has eased from block <paramref name="lowBlock"/>'s gain to the next block's: 0 across a
    /// block's interior, a smoothstep through the ramp centred on the edge, 1 past it. Measured from the block centres, so
    /// <paramref name="lowBlock"/> is the pixel's own block or, in the first half of the ramp, the one before it (-1 before the first).
    /// </summary>
    private static float SkyMottleEase(int pixel, out int lowBlock)
    {
        var fromCentre = pixel - SkyMottleBlock / 2;
        lowBlock = fromCentre >= 0 ? fromCentre / SkyMottleBlock : -1;
        var along = fromCentre - lowBlock * SkyMottleBlock; // [0, SkyMottleBlock); the edge is half a block along
        var u = (along - (SkyMottleBlock / 2 - SkyMottleRampHalf)) / (2f * SkyMottleRampHalf);
        return u <= 0f ? 0f : u >= 1f ? 1f : u * u * (3f - 2f * u);
    }

    private static void ApplySkyMottle(float[,] data, double fraction)
    {
        var height = data.GetLength(0);
        var width = data.GetLength(1);
        var blocksX = (width + SkyMottleBlock - 1) / SkyMottleBlock;
        var blocksY = (height + SkyMottleBlock - 1) / SkyMottleBlock;
        var flat = MemoryMarshal.CreateSpan(ref Unsafe.As<byte, float>(ref MemoryMarshal.GetArrayDataReference(data)), data.Length);

        // Each column's ease and the block it eases from, once per frame.
        using var easeX = ArrayPoolHelper.Rent<float>(width);
        using var lowX = ArrayPoolHelper.Rent<int>(width);
        for (var x = 0; x < width; x++)
        {
            easeX[x] = SkyMottleEase(x, out var columnBlock);
            lowX[x] = columnBlock;
        }

        // A block row's gain across the frame (its profile); a pixel row is the profile of its block row, or a blend of two
        // inside the ramp, multiplied in one vector pass. Two profiles are kept, rebuilt when the rows move on to the next pair.
        using var profileLow = ArrayPoolHelper.Rent<float>(width);
        using var profileHigh = ArrayPoolHelper.Rent<float>(width);
        using var blended = ArrayPoolHelper.Rent<float>(width);
        var low = profileLow.AsSpan(0, width);
        var high = profileHigh.AsSpan(0, width);
        var blend = blended.AsSpan(0, width);
        var builtFor = int.MinValue;
        for (var y = 0; y < height; y++)
        {
            var easeY = SkyMottleEase(y, out var lowY);
            if (lowY != builtFor)
            {
                Profile(Math.Clamp(lowY, 0, blocksY - 1), low);
                Profile(Math.Clamp(lowY + 1, 0, blocksY - 1), high);
                builtFor = lowY;
            }
            var row = flat.Slice(y * width, width);
            if (easeY <= 0f)
            {
                TensorPrimitives.Multiply(row, low, row);
            }
            else if (easeY >= 1f)
            {
                TensorPrimitives.Multiply(row, high, row);
            }
            else
            {
                TensorPrimitives.Lerp(low, high, easeY, blend);
                TensorPrimitives.Multiply(row, blend, row);
            }
        }

        void Profile(int blockY, Span<float> profile)
        {
            for (var x = 0; x < width; x++)
            {
                var from = SkyMottleGain(Math.Clamp(lowX[x], 0, blocksX - 1), blockY, fraction);
                var to = SkyMottleGain(Math.Clamp(lowX[x] + 1, 0, blocksX - 1), blockY, fraction);
                profile[x] = from + (to - from) * easeX[x];
            }
        }
    }

    /// <summary>
    /// Test seam: when &gt; 0, the next <see cref="StartExposureAsync"/> call throws
    /// <see cref="System.IO.IOException"/> (classified as transient by
    /// <c>ResilientCall</c>) and decrements the counter. Use to script
    /// "first attempt fails, second succeeds" scenarios for verifying
    /// <c>TakeScoutFrameAsync</c>'s Layer 2 retry recovers correctly.
    /// </summary>
    internal int TransientStartExposureFailures;

    /// <summary>Test seam: told of each exposure as it starts, with the gain and the offset it is taken at.</summary>
    internal Action<ExposureData>? ExposureStarted { get; set; }

    /// <summary>
    /// Test seam: whether the sensor is still being read out, asked each time somebody reads the state or the picture of an exposure
    /// whose shutter has closed. While it says so the camera reads <see cref="CameraState.Download"/> and has no picture, as a real one.
    /// </summary>
    internal Func<bool>? ReadingOut { get; set; }

    // Async-primary members
    public ValueTask<bool> GetImageReadyAsync(CancellationToken cancellationToken = default)
    {
        if (!Connected)
        {
            throw new InvalidOperationException("Camera is not connected");
        }

        EndExposureIfDue();

        lock (_lock)
        {
            return Answer(_handedOver || _lastImageData is not null);
        }
    }

    public ValueTask<CameraState> GetCameraStateAsync(CancellationToken cancellationToken = default)
    {
        EndExposureIfDue();

        var state = (CameraState)Interlocked.CompareExchange(ref _cameraState, (int)CameraState.Error, (int)CameraState.Error);
        if (state is CameraState.Exposing && ReadingOut is not null)
        {
            lock (_lock)
            {
                if (_exposureData is { } data && TimeProvider.GetUtcNow() >= data.StartTime + data.IntendedDuration)
                {
                    state = CameraState.Download;
                }
            }
        }
        return Answer(state);
    }

    public ValueTask<double> GetCCDTemperatureAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfUnplugged();
        if (_unreadableTemperatureReads > 0)
        {
            _unreadableTemperatureReads--;
            if (_unreadableTemperatureThrows)
            {
                throw new System.IO.IOException("Simulated unreadable sensor temperature (test seam).");
            }
            return ValueTask.FromResult(double.NaN);
        }

        if (_coolerOn)
        {
            // Move 1°C toward setpoint per call when cooler is on
            var delta = _setpointTemperature - _ccdTemperature;
            if (Math.Abs(delta) > 0.1)
            {
                _ccdTemperature += Math.Sign(delta) * Math.Min(_maxCoolerStepPerRead, Math.Abs(delta));
            }
            else
            {
                _ccdTemperature = _setpointTemperature;
            }

            _ccdTemperature = Math.Min(_ccdTemperature, _ccdCeiling);

            // Cooler power proportional to temperature difference from heatsink
            _coolerPower = Math.Clamp((_heatsinkTemperature - _ccdTemperature) / 40.0 * 100.0, 0, 100);
        }

        return ValueTask.FromResult(_ccdTemperature);
    }

    public ValueTask<double> GetHeatSinkTemperatureAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult(HasHeatsink ? _heatsinkTemperature : double.NaN);

    public ValueTask<double> GetCoolerPowerAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_coolerPower);

    public ValueTask<bool> GetCoolerOnAsync(CancellationToken cancellationToken = default)
        => Answer(_coolerOn);

    public ValueTask SetCoolerOnAsync(bool value, CancellationToken cancellationToken = default)
    {
        ThrowIfUnplugged();
        _coolerOn = value;
        if (!value)
        {
            _coolerPower = 0;
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask<double> GetSetCCDTemperatureAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_setpointTemperature);

    public ValueTask SetSetCCDTemperatureAsync(double value, CancellationToken cancellationToken = default)
    {
        ThrowIfUnplugged();
        if (this.SetpointRefusal(value) is { } refusal)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, refusal);
        }
        if (_setpointsToFail > 0)
        {
            _setpointsToFail--;
            throw new InvalidOperationException("Simulated failure of a setpoint (test seam).");
        }
        if (_wholeDegreeSetpoint)
        {
            value = Math.Round(value, MidpointRounding.AwayFromZero);
        }
        _setpointTemperature = value;
        _setpointsGiven.Add((value, _ccdTemperature));
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> GetIsPulseGuidingAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Connected ? false : throw new InvalidOperationException("Camera is not connected"));

    public async ValueTask<DateTimeOffset> StartExposureAsync(TimeSpan duration, FrameType frameType = FrameType.Light, CancellationToken cancellationToken = default)
    {
        ThrowIfUnplugged();
        // Test seam: simulate a transient driver fault (USB bump, COM glitch).
        // ResilientCall classifies IOException as transient, so it triggers the
        // appropriate retry/reconnect path depending on the call's preset.
        if (Interlocked.Decrement(ref TransientStartExposureFailures) >= 0)
        {
            throw new System.IO.IOException("Simulated transient camera fault (test seam).");
        }
        // Decrement went below 0: clamp to 0 so steady state stays at 0.
        Interlocked.CompareExchange(ref TransientStartExposureFailures, 0, -1);

        // Fake-only: the synthetic-star renderer needs the celestial catalog to
        // project real stars at the target, so the (real) plate solver in a
        // centering / focus / guider loop can match the rendered frame. Resolve
        // it lazily from the same DI container the rest of the app uses
        // -- the session / shared layer stays unaware of this fake-only need.
        // InitDBAsync is idempotent and serialised, so by the
        // time StopExposureCore renders, the catalog is loaded. A host that
        // registered no catalogue leaves it unavailable. Explicit test
        // wiring of CelestialObjectDB short-circuits this; on failure the synth
        // falls back to a random star field (the prior behaviour).
        // Claim the resolve atomically: only the caller that flips the gate 0 -> 1
        // runs it. The CelestialObjectDB null-check short-circuits the common
        // steady-state path (already resolved) so we don't touch the gate once set.
        if (CelestialObjectDB is null
            && Interlocked.CompareExchange(ref _catalogDbResolveGate, 1, 0) == 0)
        {
            try
            {
                if (ServiceProvider.GetService<Astrometry.Catalogs.ICelestialObjectDB>() is { } db)
                {
                    await db.InitDBAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                    CelestialObjectDB = db;
                }
                else
                {
                    Logger.LogWarning("FakeCamera: no catalog DB registered; synthetic frames will use a RANDOM star field, which cannot plate-solve");
                }
                // Success or nothing registered: leave the gate claimed (1) -- never re-attempt.
            }
            catch (OperationCanceledException)
            {
                // The token was cancelled mid-resolve (e.g. session abort during
                // the first exposure). This is transient and tied to THIS call,
                // not a permanent property of the catalog: release the gate so a
                // later exposure on this (reused) driver retries, and let the
                // cancellation propagate instead of arming an exposure on a dead
                // token.
                Interlocked.Exchange(ref _catalogDbResolveGate, 0);
                throw;
            }
            catch (Exception ex)
            {
                // Genuine failure (e.g. catalog not installed). Leave the gate
                // claimed so we don't re-await every exposure; the synth falls
                // back to a random star field (the prior behaviour).
                // WARNING, not Debug: a caller that wanted a real field and silently got noise has no
                // other way to find out, and a random field can never plate-solve against a catalog.
                Logger.LogWarning(ex, "FakeCamera: catalog DB resolve failed; synthetic frames will use a RANDOM star field, which cannot plate-solve");
            }
        }

        // Fake-only (both camera roles): snapshot which side of the pier the OTA is PHYSICALLY on, so
        // the (sync) render path knows how the instrument is clocked. It must be the MECHANICAL state
        // and never the mount's own GetSideOfPierAsync report: on a mount whose pointing state is
        // merely COMPUTED from the hour angle that report turns over the instant the pointing crosses
        // the meridian, whether or not anything moved, so a camera keyed to it would render a flip
        // that never happened -- and could never show the missed one, which is the whole failure the
        // image is here to witness.
        if (FocalLength > 0 && ResolveCoupledMount() is IFakeMechanicalPointingStateSource pierSource)
        {
            try
            {
                var pierSide = await pierSource.GetMechanicalPointingStateAsync(cancellationToken).ConfigureAwait(false);
                lock (_lock)
                {
                    _mountCachedPierSide = pierSide;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.LogDebug(ex, "FakeCamera: pier-side read failed; the rendered field keeps its previous orientation this frame");
            }
        }

        // Fake-only (guide camera): snapshot the coupled mount's current pointing so
        // the (sync) render path can offset the guide star by the mount's drift.
        // Reading RA/Dec is async (per-call SOFA recompute) and StopExposureCore is a
        // sync timer callback, so we cache here and consume it at render time. The
        // first successful snapshot also fixes the zero-drift reference, so the star
        // starts centred at acquisition and drifts thereafter -- exactly the residual
        // a real polar-misaligned mount leaves for the guider to chase. Main imaging
        // cameras (IsGuideCamera == false) never take this path. OperationCanceledException
        // propagates (the exposure must not arm on a cancelled token); any other fault
        // falls back to the self-contained PE+ST-4 drift for this frame.
        if (IsGuideCamera && FocalLength > 0 && ResolveCoupledMount() is { } coupledMount)
        {
            try
            {
                // The catalog projection centre and the drift reference are J2000 quantities;
                // read the pointing via the frame-converting helper; a raw native (JNOW) read
                // here would shift the rendered sky by ~22' of precession at epoch 2026, which
                // is exactly the offset that wedged plate-solve centering. The transform is
                // built once and its clock refreshed per exposure (updateTime: true).
                // The sensor sees the TRUE sky: prefer the fake mount's hidden-error seam
                // (polar misalignment, post-sync drift) over the public believed read - a
                // real mount only exposes the believed pointing, where the two coincide.
                _coupledMountTransform ??= await coupledMount.TryGetTransformAsync(cancellationToken).ConfigureAwait(false);
                if (_coupledMountTransform is not { } mountTransform
                    || await ReadMountPointingJ2000Async(coupledMount, mountTransform, cancellationToken).ConfigureAwait(false) is not { } pointing)
                {
                    throw new InvalidOperationException("mount pointing unavailable in J2000 (transform unavailable)");
                }
                var (mountRa, mountDec) = pointing;

                // Worm-gear periodic error rides on the mount's TRUE pointing now (FakeSkywatcher's
                // positional PeriodicErrorTerm, keyed to its own RA worm encoder), so the swing is
                // already in (mountRa, mountDec) above and reaches the sensor through the live
                // projection centre: no encoder snapshot needed here, and IntegratePeDrift no longer
                // applies camera-side PE when a mount is coupled (it would double-count this term).
                var slewDetected = false;
                lock (_lock)
                {
                    if (_mountPointingValid && IsSlewSizedJump(_mountCachedRa, _mountCachedDec, mountRa, mountDec))
                    {
                        // GOTO between exposures: re-baseline the zero-drift reference and reset
                        // the in-camera star integrator (ST-4 corrections + PE accumulated for the
                        // OLD field are meaningless at the new pointing). Without this the random
                        // star field rendered "drift" equal to the whole slew; tens of thousands
                        // of pixels: leaving every post-slew guide frame starless.
                        _starPositionX = 0;
                        _starPositionY = 0;
                        slewDetected = true;
                    }

                    _mountCachedRa = mountRa;
                    _mountCachedDec = mountDec;
                    _mountPointingValid = true;
                    if (!_mountRefCaptured || slewDetected)
                    {
                        _mountRefRa = mountRa;
                        _mountRefDec = mountDec;
                        _mountRefCaptured = true;
                    }
                }
                if (slewDetected)
                {
                    Logger.LogInformation(
                        "FakeCamera: GOTO detected (pointing jumped to RA={Ra:F4}h Dec={Dec:F4}°); re-baselined zero-drift reference and reset star integrator.",
                        mountRa, mountDec);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.LogDebug(ex, "FakeCamera: mount pointing read failed; guide star falls back to self-contained drift this frame");
            }
        }

        // Fake-only (main imaging camera): snapshot the (true - believed) pointing delta
        // so the (sync) render path can shift the stamped-Target projection centre to the
        // TRUE sky the sensor would see (see _trueMinusBelievedRa). Without this, a main
        // frame would render exactly at the believed pointing and plate solving could
        // never reveal the mount's hidden cone/polar error. OperationCanceledException
        // propagates; any other fault leaves the previous delta in place for this frame.
        if (!IsGuideCamera && FocalLength > 0 && Target is not null
            && ResolveCoupledMount() is IFakeTruePointingSource trueSource and IMountDriver trueMount)
        {
            try
            {
                _coupledMountTransform ??= await trueMount.TryGetTransformAsync(cancellationToken).ConfigureAwait(false);
                if (_coupledMountTransform is { } mountTransform
                    && await trueMount.GetRaDecJ2000Async(mountTransform, updateTime: true, cancellationToken).ConfigureAwait(false) is { } believed
                    // Time already refreshed by the believed read; both legs must share the
                    // same transform epoch or the delta picks up a spurious offset.
                    && await trueSource.GetTruePointingJ2000Async(mountTransform, updateTime: false, cancellationToken).ConfigureAwait(false) is { } truePointing)
                {
                    // Wrap the RA delta into (-12, 12]h so a believed/true pair straddling
                    // the 0/24h seam never produces a spurious ~24h jump.
                    var dRaHours = truePointing.RaJ2000 - believed.RaJ2000;
                    if (dRaHours > 12.0) dRaHours -= 24.0;
                    else if (dRaHours < -12.0) dRaHours += 24.0;
                    var dDecDeg = truePointing.DecJ2000 - believed.DecJ2000;
                    lock (_lock)
                    {
                        _trueMinusBelievedRa = dRaHours;
                        _trueMinusBelievedDec = dDecDeg;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.LogDebug(ex, "FakeCamera: true-pointing delta read failed; main frame renders at the stamped Target this frame");
            }
        }

        var minDuration = TimeSpan.FromSeconds(ExposureResolution);
        var intentedDuration = duration < minDuration ? minDuration : duration;

        if (frameType is FrameType.None)
        {
            throw new ArgumentException("Fame type cannot be None", nameof(frameType));
        }

        // The state and the exposure it belongs to change together, under the lock EndExposureIfDue reads them under: a
        // reader between the two would end this exposure on the last one's start.
        CameraState previousState;
        var startTime = default(DateTimeOffset);
        var started = default(ExposureData);
        lock (_lock)
        {
            previousState = (CameraState)Interlocked.CompareExchange(ref _cameraState, (int)CameraState.Exposing, (int)CameraState.Idle);
            if (previousState is CameraState.Idle)
            {
                startTime = TimeProvider.GetUtcNow();
                _exposureNumber++;
                (_lastImageData, _handedOver) = (null, false); // Clear previous image so GetImageReadyAsync returns false
                _exposureSettings = _cameraSettings;
                started = new ExposureData(startTime, intentedDuration, null, frameType, _gain, _offset);
                _exposureData = started;

                var timer = _exposureTimer ??= TimeProvider.CreateTimer(_ => OnExposureTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                timer.Change(intentedDuration, Timeout.InfiniteTimeSpan);
            }
        }

        if (previousState is CameraState.Idle)
        {
            ExposureStarted?.Invoke(started);
            return startTime;
        }
        else
        {
            throw new InvalidOperationException($"Failed to start exposure frame type={frameType} and duration {duration} due to camera state being {previousState}");
        }
    }

    /// <summary>
    /// Ends the exposure under way once the clock has reached the start it reported plus its duration, as a camera's
    /// hardware does, whatever the timer that also ends it read. The timer takes its due time from a second reading of
    /// the clock, and a pumped test's clock moves on another thread, so a step that lands between the two readings put
    /// the end that step late: the session, which waits for the reported end and then polls a fifth of a tick, gave the
    /// fetch up (#1414). Asked by every reader of the frame and the state, so none sees an exposure past its end.
    /// </summary>
    private void EndExposureIfDue()
    {
        if (Volatile.Read(ref _cameraState) is not (int)CameraState.Exposing)
        {
            return;
        }

        DateTimeOffset end;
        Claim claim;
        lock (_lock)
        {
            // Under the lock StartExposureAsync changes the state and its exposure under, so the exposure read here is the
            // one the state belongs to, and the claim (Exposing to Download) is made on it, with its number.
            if (_exposureData is not { } current
                || TimeProvider.GetUtcNow() < (end = current.StartTime + current.IntendedDuration)
                || ReadingOut?.Invoke() is true
                || Interlocked.CompareExchange(ref _cameraState, (int)CameraState.Download, (int)CameraState.Exposing) is not (int)CameraState.Exposing)
            {
                return;
            }

            claim = new Claim(current, _exposureNumber, _exposureSettings);
        }

        StopExposureCore(end, claim);
    }

    /// <summary>The shutter closes. With <see cref="ReadingOut"/> set the picture may come later, to the reader that asks after it.</summary>
    private void OnExposureTimer()
    {
        if (ReadingOut is not null)
        {
            EndExposureIfDue();
        }
        else
        {
            StopExposureCore();
        }
    }

    /// <summary>The exposure a stop has moved from Exposing to Download, read in the same locked step as the move.</summary>
    private readonly record struct Claim(ExposureData Data, long Number, CameraSettings Settings);

    /// <param name="endedAt">When the exposure ended: the clock's reading when not given.</param>
    /// <param name="claimedBy">The claim the caller already made (<see cref="EndExposureIfDue"/>); null makes it here.</param>
    private void StopExposureCore(DateTimeOffset? endedAt = null, Claim? claimedBy = null)
    {
        var stopTime = endedAt ?? TimeProvider.GetUtcNow();

        var claim = claimedBy;
        if (claim is null)
        {
            lock (_lock)
            {
                if (_exposureData is { } data
                    && Interlocked.CompareExchange(ref _cameraState, (int)CameraState.Download, (int)CameraState.Exposing) is (int)CameraState.Exposing)
                {
                    claim = new Claim(data, _exposureNumber, _exposureSettings);
                }
            }
        }

        if (claim is { } claimed)
        {
            var current = claimed.Data;
            var exposureNumber = claimed.Number;
            var lastExposureSettings = claimed.Settings;
            bool stillTheCameras;
            lock (_lock)
            {
                // An abort and a new exposure may both have landed since the claim: then the data and the timer are the new
                // exposure's, and this one writes and disarms nothing.
                stillTheCameras = _exposureNumber == exposureNumber;
                if (stillTheCameras)
                {
                    _exposureData = current with { ActualDuration = stopTime - current.StartTime };
                    _exposureTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
            }

            {
                // The camera reads Download until its picture is in place, as a camera does while it reads its sensor out.
                // It used to read Idle from here on, through the milliseconds the render takes: a consumer handed the camera
                // in that time was told it could start, and this exposure's picture then landed in that one, read as its
                // first frame (#2525). An abort meanwhile has given the camera back, and nothing is rendered for it.
                if (stillTheCameras && Volatile.Read(ref _cameraState) is (int)CameraState.Download)
                {
                    var imgHeight = lastExposureSettings.Height - lastExposureSettings.StartY;
                    var imgWidth = lastExposureSettings.Width - lastExposureSettings.StartX;

                    // Try to reuse a recycled buffer from the free pool
                    float[,]? dest = null;
                    while (_freeBuffers.TryTake(out var free))
                    {
                        if (free.GetLength(0) == imgHeight && free.GetLength(1) == imgWidth)
                        {
                            dest = free;
                            break;
                        }
                        // Wrong size: drop it
                    }

                    float[,] array;
                    var exposureSec = current.IntendedDuration.TotalSeconds;
                    // Defocus = |FocusPosition - TrueBestFocus|. A camera never given a focus
                    // position has no focuser wired up (e.g. a guide camera with no dedicated
                    // focuser) and renders in perfect focus; a position may be negative.
                    var defocus = FocuserPositions.IsKnown(FocusPosition) ? Math.Abs(FocusPosition - TrueBestFocus) : 0;

                    // Projection centre for the catalog star field. Main imaging cameras render at
                    // their stamped Target - a believed-pointing quantity - shifted by the
                    // (true - believed) delta snapshot so the frame shows the TRUE sky including
                    // the coupled mount's hidden cone/polar error (the session's centering loop
                    // plate-solves that offset and syncs it away). The guide camera has no Target:
                    // it renders at the coupled mount's LIVE true pointing (snapshot taken in
                    // StartExposureAsync) offset by where the guide scope actually aims, at the
                    // field rotation the instrument is clocked to - so the field is correct at any
                    // pointing and mount drift shows up as field motion automatically. In that
                    // branch the star offset must
                    // be the in-camera part only (PE + ST-4); the mount-drift term already lives
                    // in the moving projection centre.
                    var pointingRa = 0.0;
                    var pointingDec = 0.0;
                    var hasPointing = false;
                    // How the whole instrument is clocked for this frame: the camera's own roll in
                    // its focuser plus the half-turn a mount looking through the pole applies to
                    // everything it carries. Resolved once, because the guide scope's aim is measured
                    // in the same frame and has to turn over with it.
                    var rotationDeg = FieldRotationDeg();
                    if (Target is { } target)
                    {
                        double trueDeltaRa, trueDeltaDec;
                        lock (_lock)
                        {
                            trueDeltaRa = _trueMinusBelievedRa;
                            trueDeltaDec = _trueMinusBelievedDec;
                        }
                        pointingRa = (target.RA + trueDeltaRa) % 24.0;
                        if (pointingRa < 0.0) pointingRa += 24.0;
                        pointingDec = Math.Clamp(target.Dec + trueDeltaDec, -90.0, 90.0);
                        hasPointing = true;
                    }
                    else if (IsGuideCamera)
                    {
                        // The guide scope's aim, carried from the instrument frame onto the sky: its
                        // bearing turns with the assembly, so the mount's half-turn (already in
                        // rotationDeg) is what puts the offset on the other side of the target after
                        // a flip. The camera's own roll is deliberately NOT in this term -- clocking
                        // a camera in its focuser does not re-aim the scope it sits in.
                        var bearingRad = (GuideOffsetBearingDeg + InstrumentRotationDeg()) * Math.PI / 180.0;
                        var offsetEastArcmin = GuideOffsetArcmin * Math.Sin(bearingRad);
                        var offsetNorthArcmin = GuideOffsetArcmin * Math.Cos(bearingRad);
                        lock (_lock)
                        {
                            if (_mountPointingValid)
                            {
                                var cosPointingDec = Math.Max(Math.Cos(_mountCachedDec * Math.PI / 180.0), 0.01);
                                pointingRa = _mountCachedRa + offsetEastArcmin / (60.0 * 15.0 * cosPointingDec);
                                pointingDec = Math.Clamp(_mountCachedDec + offsetNorthArcmin / 60.0, -90.0, 90.0);
                                hasPointing = true;
                            }
                        }
                    }

                    LastCatalogRenderCentre = CelestialObjectDB is not null && hasPointing && FocalLength > 0
                        ? (pointingRa, pointingDec)
                        : null;
                    LastRenderRotationDeg = rotationDeg;

                    if (CelestialObjectDB is { } db && hasPointing && FocalLength > 0)
                    {
                        // Synth flux scales with collecting area (aperture^2)
                        // referenced to a 50mm light bucket -- a 200mm f/3 OTA
                        // collects 16x more photons than a 50mm mini-guider at
                        // the same exposure. The magnitude cutoff is then SNR-
                        // derived: include exactly the stars whose peak per-
                        // pixel ADU clears FindStarsAsync's snrMin=5 detection
                        // floor (matched with the renderer's defaults: FWHM=2px,
                        // readNoise=5). This keeps "stars in the synth" aligned
                        // with "stars the detector can find" -- the previous
                        // photon-budget formula projected mag-15 stars at 5s/
                        // 200mm and gave the catalog plate solver 1600+
                        // candidates against ~30 detections, blowing the
                        // proximity matcher's tolerance and timing rungs out.
                        // Aperture is denormalised onto the camera in
                        // Session.Lifecycle and the polar-alignment
                        // AppSignalHandler. Without it, scale=1.0 (50mm) and
                        // existing standalone FakeCameraDriver tests keep
                        // their previous brightness budget.
                        var apertureScale = Aperture is int apertureMm and > 0
                            ? Math.Pow(apertureMm / 50.0, 2.0)
                            : 1.0;
                        var magCutoff = Math.Min(15.0,
                            SyntheticStarFieldRenderer.DetectabilityMagCutoff(
                                apertureScale, exposureSec));
                        var stars = SyntheticStarFieldRenderer.ProjectCatalogStars(
                            pointingRa, pointingDec, FocalLength, PixelSizeX, imgWidth, imgHeight, db, magCutoff,
                            rotationDeg: rotationDeg);
                        // Diagnostic: confirm aperture / scale / cutoff / cap during synth render.
                        Logger.LogDebug(
                            "FakeCamera synth: aperture={Aperture} focal={FocalLength} t={ExposureSec:F3}s defocus={Defocus} scale={Scale:F2} magCutoff={Cutoff:F2} placedStars={Stars} rot={RotationDeg:F1}",
                            Aperture, FocalLength, exposureSec, defocus, apertureScale, magCutoff, stars.Count, rotationDeg);
                        var (offsetX, offsetY) = Target is not null ? TotalStarOffset : InCameraStarOffset;
                        // Atmospheric seeing is a SENSOR-side disturbance (SensorDelta): a per-frame
                        // centroid wander added post-projection, on top of the pointing offset. It is
                        // NOT correctable by a mount pulse -- chasing it just feeds the seeing variance
                        // into the corrections -- so it is the noise floor the coupling-harness guide
                        // tests see. (0 = off; computed once per frame into locals so X/Y share one draw.)
                        var (seeingX, seeingY) = SeeingOffsetPixels();
                        offsetX += seeingX;
                        offsetY += seeingY;
                        var cloudSeed = _frameRng.Next();
                        var sky = SkyOf(exposureSec);
                        var starSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(stars);
                        array = SensorType is Imaging.SensorType.RGGB
                            ? SyntheticStarFieldRenderer.RenderBayer(imgWidth, imgHeight, defocus, starSpan,
                                offsetX: offsetX, offsetY: offsetY,
                                exposureSeconds: exposureSec, noiseSeed: _frameRng.Next(),
                                skyBackground: sky.Level, readNoise: sky.NoiseWidth,
                                cloudCoverage: CloudCoverage, cloudSeed: cloudSeed, cloudLayer: CloudLayer,
                                apertureScaleFactor: apertureScale, dest: dest)
                            : SyntheticStarFieldRenderer.Render(imgWidth, imgHeight, defocus,
                                stars: starSpan, offsetX: offsetX, offsetY: offsetY,
                                exposureSeconds: exposureSec, noiseSeed: _frameRng.Next(),
                                skyBackground: sky.Level, readNoise: sky.NoiseWidth,
                                cloudCoverage: CloudCoverage, cloudSeed: cloudSeed, cloudLayer: CloudLayer,
                                apertureScaleFactor: apertureScale, dest: dest);
                    }
                    else
                    {
                        // No catalog binding -- random star field. Logged at Debug
                        // because legacy guide-cam / unit-test scenarios fall
                        // here intentionally; it's only suspect inside a
                        // session/polar-align flow that *should* have wired up
                        // a catalog.
                        Logger.LogDebug(
                            "FakeCamera synth: no catalog binding (catalogDb={HasDb} target={HasTarget} focalLen={FocalLength}) -- rendering {StarCount} random stars",
                            CelestialObjectDB is not null, Target is not null, FocalLength, FieldStarCount);
                        var cloudSeed = _frameRng.Next();
                        var sky = SkyOf(exposureSec);
                        array = SyntheticStarFieldRenderer.Render(imgWidth, imgHeight, defocusSteps: defocus,
                            offsetX: TotalStarOffset.X, offsetY: TotalStarOffset.Y,
                            exposureSeconds: exposureSec, noiseSeed: _frameRng.Next(),
                            skyBackground: sky.Level, readNoise: sky.NoiseWidth, starCount: FieldStarCount,
                            cloudCoverage: CloudCoverage, cloudSeed: cloudSeed, cloudLayer: CloudLayer, dest: dest);
                    }

                    if (SkyMottle > 0)
                    {
                        ApplySkyMottle(array, SkyMottle);
                    }

                    // Compute actual min/max of the rendered data. Vectorised via
                    // TensorPrimitives + a flat span -- the previous nested
                    // multidim-array loop spent ~400ms on a 61MP IMX455 frame
                    // (entirely scalar, with multi-dim bounds checks per index)
                    // and was the dominant cost on the StopExposureCore callback
                    // path, dwarfing the renderer itself. Reinterpret the
                    // float[,] as a flat ref float to side-step the missing
                    // generic GetArrayDataReference overload for multi-dim.
                    ref var firstByte = ref MemoryMarshal.GetArrayDataReference(array);
                    ref var firstFloat = ref Unsafe.As<byte, float>(ref firstByte);
                    var flatSpan = MemoryMarshal.CreateReadOnlySpan(ref firstFloat, imgHeight * imgWidth);
                    var dataMin = TensorPrimitives.Min(flatSpan);
                    var dataMax = TensorPrimitives.Max(flatSpan);

                    // The picture and the state it ends change together, under the lock an exposure starts under, and only
                    // while this exposure is still the camera's: aborted during the render (and perhaps followed by another
                    // exposure already), its picture is nobody's and its plane goes back to the pool.
                    lock (_lock)
                    {
                        if (_exposureNumber == exposureNumber
                            && Interlocked.CompareExchange(ref _cameraState, (int)CameraState.Idle, (int)CameraState.Download) is (int)CameraState.Download)
                        {
                            // The ref-counted buffer travels ON the Channel into GetImageAsync's Image
                            // (which harvests the ref); onRelease recycles the float[,] for the next frame.
                            var buffer = new ChannelBuffer(array, onRelease: recycled => _freeBuffers.Add(recycled));
                            _lastImageData = new Imaging.Channel(array, Filter, dataMin, dataMax, 0) { Buffer = buffer };
                        }
                        else
                        {
                            _freeBuffers.Add(array);
                        }
                    }
                }
            }
        }
    }

    public ValueTask StopExposureAsync(CancellationToken cancellationToken = default)
    {
        StopExposureCore();
        return ValueTask.CompletedTask;
    }

    public ValueTask AbortExposureAsync(CancellationToken cancellationToken = default)
    {
        var previousState = (CameraState)Interlocked.CompareExchange(ref _cameraState, (int)CameraState.Idle, (int)CameraState.Exposing);

        // An exposure that has ended and whose picture is still being rendered is aborted too: the camera is given back
        // idle at once, and the picture is dropped where it would have been stored (StopExposureCore). Idle here means the
        // render finished between the two looks, and there is nothing left to abort.
        if (previousState is CameraState.Download)
        {
            previousState = (CameraState)Interlocked.CompareExchange(ref _cameraState, (int)CameraState.Idle, (int)CameraState.Download);
        }

        if (previousState is not (CameraState.Exposing or CameraState.Download or CameraState.Idle))
        {
            throw new InvalidOperationException("Failed to abort exposure");
        }
        return ValueTask.CompletedTask;
    }

    public async ValueTask StartPulseGuideAsync(GuideDirection direction, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        // ST-4 models a guide cable wired from this camera's port to the coupled
        // mount's autoguide port: the pulse physically moves the MOUNT (encoders and
        // pointing change; the star field follows via the live projection centre /
        // MountDriftPixels), exactly like real hardware. The previous in-camera
        // shortcut (shift the star integrator, mount untouched) closed the guide loop
        // with dynamics no real rig has: instantaneous full-magnitude corrections,
        // perfectly sensor-axis-aligned, encoders frozen, which let a neural guider
        // train on a plant that doesn't exist.
        if (ResolveCoupledMount() is { CanPulseGuide: true } mount)
        {
            await mount.StartPulseGuideAsync(direction, duration, cancellationToken).ConfigureAwait(false);
            return;
        }

        // No mount coupled (standalone / unit-test use): legacy in-camera shift.
        var pixels = GuideRatePixelsPerSecond * duration.TotalSeconds;
        // ST-4 corrections modify the same accumulator as PE drift.
        // West = speed up RA tracking = stars shift -X (counteracts +X drift)
        switch (direction)
        {
            case GuideDirection.North: _starPositionY -= pixels; break;
            case GuideDirection.South: _starPositionY += pixels; break;
            case GuideDirection.West:  _starPositionX -= pixels; break;
            case GuideDirection.East:  _starPositionX += pixels; break;
        }
    }

    /// <summary>
    /// Current star offset: integrated PE drift + accumulated ST-4 corrections +
    /// (guide camera only) the coupled mount's misalignment drift. All operate on
    /// the same sensor position, so the guider's ST-4 corrections push back against
    /// both the PE wobble and the mount drift.
    /// </summary>
    private (double X, double Y) TotalStarOffset
    {
        get
        {
            IntegratePeDrift();
            var (mountX, mountY) = MountDriftPixels();
            return (_starPositionX + mountX, _starPositionY + mountY);
        }
    }

    /// <summary>
    /// In-camera star offset only: integrated PE wobble + accumulated ST-4 corrections, WITHOUT
    /// the mount-drift term. Used by the guide-camera catalog render path, where the mount's
    /// pointing change (drift and slews alike) is already expressed through the live projection
    /// centre: adding <see cref="MountDriftPixels"/> on top would double-count it.
    /// </summary>
    private (double X, double Y) InCameraStarOffset
    {
        get
        {
            IntegratePeDrift();
            return (_starPositionX, _starPositionY);
        }
    }

    /// <summary>
    /// True when the pointing change between two consecutive guide exposures exceeds
    /// <see cref="SlewDetectionThresholdArcsec"/> on either axis, i.e. a GOTO, not drift.
    /// Caller must hold <c>_lock</c>.
    /// </summary>
    private static bool IsSlewSizedJump(double prevRaHours, double prevDecDeg, double raHours, double decDeg)
    {
        // Wrap the RA delta into (-12, 12]h so a jump across the 0/24h seam is not misread.
        var dRaHours = raHours - prevRaHours;
        if (dRaHours > 12.0) dRaHours -= 24.0;
        else if (dRaHours < -12.0) dRaHours += 24.0;

        var cosDec = Math.Cos(prevDecDeg * Math.PI / 180.0);
        var raArcsec = Math.Abs(dRaHours * 15.0 * 3600.0 * cosDec);
        var decArcsec = Math.Abs((decDeg - prevDecDeg) * 3600.0);
        return raArcsec > SlewDetectionThresholdArcsec || decArcsec > SlewDetectionThresholdArcsec;
    }

    /// <summary>
    /// The mount pointing the SENSOR sees, in J2000: the fake true-pointing seam
    /// (hidden polar misalignment / post-sync drift) when the coupled mount models
    /// one, else the public believed read - on real mounts the two coincide by
    /// definition (the believed read is all that exists).
    /// </summary>
    private static ValueTask<(double RaJ2000, double DecJ2000)?> ReadMountPointingJ2000Async(
        IMountDriver mount, Transform transform, CancellationToken cancellationToken)
        => mount is IFakeTruePointingSource trueSource
            ? trueSource.GetTruePointingJ2000Async(transform, updateTime: true, cancellationToken)
            : mount.GetRaDecJ2000Async(transform, updateTime: true, cancellationToken);

    /// <summary>
    /// Lazily finds the connected mount in the device hub (single-mount invariant),
    /// caching it once found. Returns <c>null</c> when no hub is registered (unit
    /// tests) or no mount is connected yet -- the guide star then uses only the
    /// self-contained PE+ST-4 drift. The hub is the one the retained
    /// <see cref="FakeDeviceDriverBase.ServiceProvider"/> gave at connect, so nothing in the session /
    /// shared layer needs to know this fake-only coupling exists, and a frame ending on the timer never
    /// asks a provider that may already be disposed.
    /// </summary>
    internal IMountDriver? ResolveCoupledMount()
    {
        if (!CouplesToMount)
        {
            return null;
        }

        if (_coupledMount is { Connected: true })
        {
            return _coupledMount;
        }

        if (_hub is not { } hub)
        {
            return null;
        }

        foreach (var (_, driver) in hub.ConnectedDevices)
        {
            if (driver is IMountDriver mount && mount.Connected)
            {
                _coupledMount = mount;
                return mount;
            }
        }

        return null;
    }

    /// <summary>
    /// Guide-camera-only: the star offset (px) induced by the coupled mount's
    /// misalignment drift since the zero-drift reference was captured, computed from
    /// the pointing snapshot taken in <see cref="StartExposureAsync"/> (the render path
    /// is sync and cannot await). Converts the believed-vs-current pointing delta to
    /// pixels via the guide pixel scale. Returns <c>(0, 0)</c> for main imaging cameras
    /// (no snapshot ever taken) or before a reference exists. The Dec delta maps to Y
    /// and the RA delta (scaled by cos Dec) to X, matching the ST-4 accumulator axes
    /// (N/S -> Y, E/W -> X); the sign is otherwise arbitrary because the guider learns
    /// the calibration mapping empirically, then nulls whatever it sees.
    /// </summary>
    private (double X, double Y) MountDriftPixels()
    {
        double ra, dec, refRa, refDec;
        lock (_lock)
        {
            if (!_mountPointingValid || !_mountRefCaptured)
            {
                return (0.0, 0.0);
            }
            ra = _mountCachedRa;
            dec = _mountCachedDec;
            refRa = _mountRefRa;
            refDec = _mountRefDec;
        }

        var pixelScaleArcsec = Astrometry.CoordinateUtils.PixelScaleArcsec(PixelSizeX, FocalLength);
        if (pixelScaleArcsec <= 0)
        {
            return (0.0, 0.0);
        }

        // Wrap the RA delta into (-12, 12]h so a reference near the 0/24h seam never
        // produces a spurious ~24h jump (the real drift is sub-arcminute).
        var dRaHours = ra - refRa;
        if (dRaHours > 12.0) dRaHours -= 24.0;
        else if (dRaHours < -12.0) dRaHours += 24.0;

        var cosDec = Math.Cos(refDec * Math.PI / 180.0);
        var raArcsec = dRaHours * 15.0 * 3600.0 * cosDec;
        var decArcsec = (dec - refDec) * 3600.0;
        return (raArcsec / pixelScaleArcsec, decArcsec / pixelScaleArcsec);
    }

    /// <summary>
    /// Test seam: the guide-star pixel offset currently induced by the coupled
    /// mount's misalignment drift (the value folded into <see cref="TotalStarOffset"/>
    /// for rendering). <c>(0, 0)</c> when this is not a guide camera, no mount is
    /// coupled, or no zero-drift reference has been captured yet. Reflects the mount
    /// pointing snapshot taken by the most recent <see cref="StartExposureAsync"/>.
    /// </summary>
    internal (double X, double Y) CurrentMountDriftPixels => MountDriftPixels();

    /// <summary>
    /// Test seam: J2000 projection centre (RA hours, Dec degrees) of the most recent
    /// catalog-star render, i.e. the stamped <see cref="Target"/> for main cameras, or the
    /// coupled mount's frame-converted pointing plus cone error for the guide camera. Null when
    /// the last render fell back to the random star field.
    /// </summary>
    internal (double RaJ2000, double DecJ2000)? LastCatalogRenderCentre { get; private set; }

    /// <summary>
    /// Test seam: the field rotation (degrees) the most recent catalog-star render was drawn at.
    /// 0 until the first render.
    /// </summary>
    internal double LastRenderRotationDeg { get; private set; }

    /// <summary>
    /// The half-turn the MOUNT contributes: 180 while the OTA is through the pole, 0 while it is
    /// normal, and 0 for a mount with no pier side to speak of. It is an absolute function of where
    /// the tube is now, not of any remembered starting state -- a flip and a flip back land on the
    /// same two orientations however the rig got there.
    /// </summary>
    private double InstrumentRotationDeg()
    {
        lock (_lock)
        {
            return _mountCachedPierSide is PointingState.ThroughThePole ? 180.0 : 0.0;
        }
    }

    /// <summary>
    /// The rotation of the sky on THIS sensor: the camera's roll in its focuser plus the mount's
    /// half-turn. Both are simple angles about the optical axis and they add, because a German flip
    /// is a pure rotation -- parity is fixed by the optical train and a flip does not change it,
    /// whatever the mirror count.
    /// </summary>
    private double FieldRotationDeg() => CameraRollDeg + InstrumentRotationDeg();

    // ── Video / planetary lucky-imaging capture (IVideoCameraDriver) ─────────────
    // The fake renders a drifting synthetic planet disk (SyntheticPlanetRenderer) into a software ROI
    // window over the virtual full sensor. JogRoiAsync pans that window -- the COM-recenter actuator --
    // so the recenter loop can null the disk's drift with no mount involved (Phase C). Frames are mono,
    // deterministic, and paced at the requested exposure via the (fake) TimeProvider so a FakeTimeProvider
    // pump drives the whole live-stack loop in CI. The video path is independent of the single-shot
    // StartExposureAsync exposure path (you stream OR expose, not both).
    private int _videoActive;             // 0/1; gates CanJogRoi + enforces one concurrent stream

    // The video frames' planes, handed back by each frame's release; the renderers' own working planes are
    // rented from Array2DPool, so a steady stream allocates no plane at all.
    private readonly Imaging.PlaneRecycler _videoPlanes = new Imaging.PlaneRecycler(nameof(FakeCameraDriver) + ".Video");

    /// <summary>How many video frame planes the stream has had to allocate (tests pin a steady stream at none).</summary>
    internal int VideoPlanesAllocated => _videoPlanes.PlanesAllocated;
    private int _droppedFrames;           // always 0 for the fake (no buffer starvation to model)
    // The ROI window (origin + size) is written and read ONLY on the active capture loop's thread
    // (CaptureVideoAsync, the per-frame resize, JogRoiAsync drained on that loop, and RenderVideoFrame all
    // run there), so no lock is needed -- a lock here would be dead synchronisation. Lock-free by ownership.
    private int _videoRoiStartX;          // ROI window top-left on the virtual sensor (unbinned px)
    private int _videoRoiStartY;
    private int _videoRoiWidth;           // ROI (frame) size; re-read from NumX/NumY each frame (live-resizable)
    private int _videoRoiHeight;
    // When the planet started drifting: this driver's FIRST stream, never each stream's start. A real sky keeps the planet
    // where it is on the sensor when a stream is stopped and started again (a filter change's interlude), while the window
    // starts centred; resetting the planet with each stream hid that the window lost its pan (#1639 review round 1, B1).
    private long _planetEpochTimestamp;
    private long _videoExposureTicks;     // current per-frame exposure; live-tunable via ApplyVideoControlsAsync
    private int _videoBitDepth = (int)Imaging.BitDepth.Int16; // the stream's depth, re-read each frame; live-tunable too

    /// <summary>Planet drift across the virtual sensor in X (px/s) -- the residual the recenter loop chases.</summary>
    internal double PlanetDriftPixelsPerSecX { get; set; } = 0.9;

    /// <summary>Planet drift across the virtual sensor in Y (px/s).</summary>
    internal double PlanetDriftPixelsPerSecY { get; set; } = 0.5;

    /// <summary>Synthetic planet disk radius in pixels. Used as the fallback disk size when no
    /// <see cref="FocalLength"/> is configured (e.g. unit tests); otherwise the radius is derived
    /// physically from the pixel scale + <see cref="SimJupiterArcsec"/>.</summary>
    internal double PlanetRadiusPixels { get; set; } = 70.0;

    /// <summary>Jupiter's apparent equatorial diameter in arcsec (near opposition ~44-48"). Together with
    /// the pixel scale (<see cref="PixelSizeX"/> + <see cref="FocalLength"/>) this sets the physically-correct
    /// disk size; when <see cref="FocalLength"/> is unset (0) the renderer falls back to
    /// <see cref="PlanetRadiusPixels"/>.</summary>
    internal double SimJupiterArcsec { get; set; } = 44.0;

    /// <summary>Telescope aperture in mm, for the diffraction-limited PSF (Phase 2). Default 200 mm (8").</summary>
    internal double SimApertureMm { get; set; } = 200.0;

    /// <summary>Reference exposure (ms) at which the simulated disk fills ~50% of the well at <see cref="RefGain"/>.
    /// A short planetary live exposure (~10 ms) peaks mid-histogram, not near saturation, so the linear
    /// preview shows the belts; longer exposures scale up toward clipping.</summary>
    private const double RefExposureMs = 10.0;

    /// <summary>Reference gain for the photon-budget calibration (the planetary panel's default gain).</summary>
    private const double RefGain = 100.0;

    /// <summary>Deterministic base seed for the per-frame seeing draw + pixel noise.</summary>
    internal int VideoBaseSeed { get; set; } = 1234;

    /// <inheritdoc/>
    /// <remarks>
    /// Not the guide camera (#1915): its stream would be the synthetic planet disk above, while the star field the guider
    /// measures comes only from the exposure path, so a guide-camera loop would show a sky the guider then cannot find. A
    /// guide camera loops short exposures instead, as any camera without native video does.
    /// </remarks>
    public bool CanVideoCapture => !IsGuideCamera;

    /// <inheritdoc/>
    // Report ZWO-style alignment (width % 8 == 0, height % 2 == 0, origin on the same steps) so the ROI
    // picker's snap + clamp path is exercised end-to-end against a fake -- not the free step-1 default.
    public RoiConstraints RoiConstraints => new(
        MaxWidth: CameraXSize,
        MaxHeight: CameraYSize,
        MinWidth: 16,
        MinHeight: 16,
        WidthStep: 8,
        HeightStep: 2,
        OriginStepX: 8,
        OriginStepY: 2);

    /// <inheritdoc/>
    public bool CanJogRoi => Volatile.Read(ref _videoActive) == 1;

    /// <inheritdoc/>
    /// <remarks>Both depths a ZWO body streams in, so a stream's choice reaches its frames end to end.</remarks>
    public System.Collections.Immutable.ImmutableArray<Imaging.BitDepth> VideoBitDepths { get; } = [Imaging.BitDepth.Int8, Imaging.BitDepth.Int16];

    /// <inheritdoc/>
    public int DroppedFrames => Volatile.Read(ref _droppedFrames);

    /// <summary>Has the running stream report <paramref name="frames"/> more dropped, as a starved SDK buffer does; counted per stream like a real driver's. Test seam.</summary>
    internal void ReportDroppedFrames(int frames) => Interlocked.Add(ref _droppedFrames, frames);

    /// <inheritdoc/>
    public RoiRect VideoRoi =>
        // The ROI-window fields are owned by the capture loop (where the recenter loop reads this); when not
        // streaming, report a sensor-sized window at the origin. int reads are atomic, so a cross-thread peek
        // (e.g. a UI telemetry probe) is coherent if slightly stale.
        Volatile.Read(ref _videoActive) == 1
            ? new RoiRect(_videoRoiStartX, _videoRoiStartY, _videoRoiWidth, _videoRoiHeight)
            : new RoiRect(0, 0, CameraXSize, CameraYSize);

    /// <summary>
    /// What each video stream of this camera was started with, in order: its options and its window's size and binning. A test
    /// seam for a stream started again (an interlude restarts it at the settings it had, <c>PlanetaryCapture.InterludeAsync</c>).
    /// Written as each stream starts, one stream at a time.
    /// </summary>
    internal System.Collections.Immutable.ImmutableArray<(VideoCaptureOptions Options, int Width, int Height, short Bin)> VideoStarts { get; private set; } = [];

    /// <inheritdoc/>
    public async IAsyncEnumerable<Image> CaptureVideoAsync(
        VideoCaptureOptions options,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!Connected)
        {
            throw new InvalidOperationException("Camera is not connected");
        }

        if (Interlocked.CompareExchange(ref _videoActive, 1, 0) != 0)
        {
            throw new InvalidOperationException("A video capture is already running on this camera.");
        }

        try
        {
            // The planet every frame is drawn from, through the data file source: a host whose build does not
            // embed it fetches it here, and one that has it nowhere is told so before the first frame.
            await JupiterTextureRenderer.LoadAsync(cancellationToken);
            VideoStarts = VideoStarts.Add((options, NumX, NumY, (short)BinX));
            if (options.Gain is { } gain)
            {
                await SetGainAsync(gain, cancellationToken).ConfigureAwait(false);
            }

            Interlocked.Exchange(ref _droppedFrames, 0);
            Volatile.Write(ref _videoExposureTicks, options.Exposure.Ticks);
            Volatile.Write(ref _videoBitDepth, (int)VideoDepth(options.BitDepth));
            if (_planetEpochTimestamp == 0)
            {
                _planetEpochTimestamp = TimeProvider.GetTimestamp();
            }

            // Initial ROI window = the configured sub-frame (NumX/NumY), centred on the virtual sensor, as a real
            // driver starts it; the disk starts centred within it on the first stream only, and later streams find it
            // where its drift has taken it. The size is re-read from NumX/NumY every frame below, so a live
            // resize (the panel's Size stepper mid-capture) takes effect on the next frame. All ROI-window
            // state below is owned by this capture loop thread, so no lock is taken.
            var (initW, initH) = ClampRoiSize();
            _videoRoiWidth = initW;
            _videoRoiHeight = initH;
            _videoRoiStartX = Math.Clamp((CameraXSize - initW) / 2, 0, Math.Max(0, CameraXSize - initW));
            _videoRoiStartY = Math.Clamp((CameraYSize - initH) / 2, 0, Math.Max(0, CameraYSize - initH));

            var frameIndex = 0;
            while (!cancellationToken.IsCancellationRequested)
            {
                // The camera being disconnected out from under an active stream (e.g. during app
                // shutdown) is a stop signal too -- complete the sequence cleanly rather than keep
                // yielding frames from a disconnected device.
                if (!Connected)
                {
                    yield break;
                }

                // Re-read the (live-tunable) ROI size each frame: when NumX/NumY changed mid-stream, resize
                // the window and re-clamp the origin so it stays on the sensor (keep the top-left, the
                // recenter loop / pan will re-position). The consumer resizes its frame stream on the size
                // change. ClampRoiSize reads NumX/NumY under _lock; the ROI-window fields are this loop's own.
                var (w, h) = ClampRoiSize();
                if (w != _videoRoiWidth || h != _videoRoiHeight)
                {
                    _videoRoiWidth = w;
                    _videoRoiHeight = h;
                    _videoRoiStartX = Math.Clamp(_videoRoiStartX, 0, Math.Max(0, CameraXSize - w));
                    _videoRoiStartY = Math.Clamp(_videoRoiStartY, 0, Math.Max(0, CameraYSize - h));
                }

                var roiW = _videoRoiWidth;
                var roiH = _videoRoiHeight;

                yield return RenderVideoFrame(roiW, roiH, frameIndex, new TimeSpan(Volatile.Read(ref _videoExposureTicks)));
                frameIndex++;

                // Pace at the (live) exposure cadence. FakeTimeProvider.SleepAsync auto-advances fake time;
                // a cancel is the stop signal, so swallow the OCE and complete the sequence cleanly.
                var cancelled = false;
                try
                {
                    await TimeProvider.SleepAsync(new TimeSpan(Volatile.Read(ref _videoExposureTicks)), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
                if (cancelled)
                {
                    yield break;
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _videoActive, 0);
        }
    }

    /// <inheritdoc/>
    public ValueTask JogRoiAsync(int dxPixels, int dyPixels, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _videoActive) != 1)
        {
            throw new InvalidOperationException("ROI jog requires an active video capture.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        // The ROI window is owned by the capture loop. Callers serialise with it (the GUI drains JogRoi on
        // the loop, between frames; the test pauses the enumerator before jogging), so this read-modify-write
        // never runs concurrently with RenderVideoFrame -- no lock needed. Snap the start to even pixels
        // (Bayer-safe alignment, mirroring a real CMOS ROI constraint) and clamp it fully onto the sensor.
        var nx = (_videoRoiStartX + dxPixels) & ~1;
        var ny = (_videoRoiStartY + dyPixels) & ~1;
        _videoRoiStartX = Math.Clamp(nx, 0, Math.Max(0, CameraXSize - _videoRoiWidth));
        _videoRoiStartY = Math.Clamp(ny, 0, Math.Max(0, CameraYSize - _videoRoiHeight));

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public async ValueTask ApplyVideoControlsAsync(VideoCaptureOptions controls, CancellationToken cancellationToken = default)
    {
        // Live-tune the running stream: exposure (the loop re-reads _videoExposureTicks each frame) + gain
        // (RenderVideoFrame reads _gain each frame). ROI size goes through NumX/NumY (re-read per frame);
        // ROI position through JogRoiAsync. No-op gain when null. Safe to call when idle (just stages values).
        if (controls.Exposure > TimeSpan.Zero)
        {
            Volatile.Write(ref _videoExposureTicks, controls.Exposure.Ticks);
        }

        if (controls.BitDepth is { } bitDepth)
        {
            Volatile.Write(ref _videoBitDepth, (int)VideoDepth(bitDepth));
        }

        if (controls.Gain is { } gain)
        {
            await SetGainAsync(gain, cancellationToken).ConfigureAwait(false);
        }
    }

    // The depth a stream asked for streams in: one of VideoBitDepths, else the fake's own 16 bits.
    private Imaging.BitDepth VideoDepth(Imaging.BitDepth? asked)
        => asked is { } depth && VideoBitDepths.Contains(depth) ? depth : Imaging.BitDepth.Int16;

    // The current ROI (frame) size = NumX/NumY clamped to a sane planetary window [16, sensor]. Reads
    // _cameraSettings under _lock (its guard); the ROI-window fields it feeds are the capture loop's own.
    private (int Width, int Height) ClampRoiSize()
    {
        int w, h;
        lock (_lock)
        {
            w = _cameraSettings.Width;
            h = _cameraSettings.Height;
        }

        return (Math.Clamp(w, 16, CameraXSize), Math.Clamp(h, 16, CameraYSize));
    }

    private Image RenderVideoFrame(int roiW, int roiH, int frameIndex, TimeSpan exposure)
    {
        var elapsedSec = TimeProvider.GetElapsedTime(_planetEpochTimestamp).TotalSeconds;

        // Planet true position on the virtual sensor: centred at the first stream, drifting deterministically since,
        // across every stream after it.
        var planetVirtualX = (CameraXSize / 2.0) + (PlanetDriftPixelsPerSecX * elapsedSec);
        var planetVirtualY = (CameraYSize / 2.0) + (PlanetDriftPixelsPerSecY * elapsedSec);

        // ROI origin is owned by this capture loop (RenderVideoFrame runs on it), so read it directly.
        var startX = _videoRoiStartX;
        var startY = _videoRoiStartY;

        // Lucky-imaging seeing: per-frame blur sigma, deterministic from the base seed + frame index.
        // Most frames are moderately soft; a minority are sharp -- exactly what the grader ranks.
        var seeingRng = new Random(unchecked((VideoBaseSeed * 31) + frameIndex));
        var blurSigma = 0.6 + (2.4 * Math.Abs(NextGaussian(seeingRng)));

        // Physically-scaled disk: Jupiter's apparent diameter / the pixel scale (pixel size + focal length).
        // Falls back to the fixed PlanetRadiusPixels when no focal length is configured (e.g. unit tests).
        var pixelScale = FocalLength > 0 ? Astrometry.CoordinateUtils.PixelScaleArcsec(PixelSizeX, FocalLength) : 0.0;
        var equatorialRadius = pixelScale > 0 ? (SimJupiterArcsec / 2.0) / pixelScale : PlanetRadiusPixels;

        // Photon budget: the disk peak scales with EXPOSURE x GAIN. Calibrated so the reference 10 ms at
        // gain 100 fills ~50% of the well -- a real planetary live preview at this short an exposure peaks
        // around mid-histogram, NOT near saturation, so the (correct) linear preview stretch shows the belts
        // instead of clipping the disk to flat white. Longer exposures / higher gain approach saturation;
        // clamped just below full scale. An unset gain (_gain == 0, the GainMin default) is treated as the
        // nominal RefGain so an unconfigured fake still renders a usable planet; an explicit gain scales it.
        var gain = _gain > 0 ? _gain : RefGain;
        var bodyLevel = Math.Clamp(exposure.TotalMilliseconds / RefExposureMs * (gain / RefGain) * 0.5, 0.02, 0.95);

        // Render the real Jupiter texture (NASA OPAL) scaled to that radius, drifting, with the seeing blur.
        // A colour (RGGB) sensor delivers a raw Bayer mosaic so the live stack debayers to colour Jupiter and
        // the wavelet deblur runs on real colour data; a mono sensor delivers luminance. Mirrors the
        // SensorType branch in the single-shot star-field path.
        // Into a recycled plane: the frame's release hands it back (the capture loop releases each frame
        // before the next), so this is a recycled camera frame like a real driver's.
        var output = _videoPlanes.Take(roiH, roiW);
        var depth = (Imaging.BitDepth)Volatile.Read(ref _videoBitDepth);
        float[,] array;
        Imaging.ImageMeta meta;
        if (SensorType is Imaging.SensorType.RGGB)
        {
            array = JupiterTextureRenderer.RenderBayer(
                roiW, roiH,
                centerX: planetVirtualX - startX,
                centerY: planetVirtualY - startY,
                equatorialRadius: equatorialRadius,
                bayerOffsetX: BayerOffsetX,
                bayerOffsetY: BayerOffsetY,
                blurSigma: blurSigma,
                maxAdu: MaxADU,
                bodyLevel: bodyLevel,
                noiseSeed: unchecked(VideoBaseSeed + frameIndex),
                dest: output);
            meta = new Imaging.ImageMeta
            {
                SensorType = Imaging.SensorType.RGGB,
                BayerOffsetX = BayerOffsetX,
                BayerOffsetY = BayerOffsetY,
            };
        }
        else
        {
            array = JupiterTextureRenderer.Render(
                roiW, roiH,
                centerX: planetVirtualX - startX,
                centerY: planetVirtualY - startY,
                equatorialRadius: equatorialRadius,
                blurSigma: blurSigma,
                maxAdu: MaxADU,
                bodyLevel: bodyLevel,
                noiseSeed: unchecked(VideoBaseSeed + frameIndex),
                dest: output);
            meta = new Imaging.ImageMeta { SensorType = Imaging.SensorType.Monochrome };
        }

        // An 8-bit stream reads out the same light on a 255 scale, as a real body's 8-bit mode keeps the top bits of the
        // same readout. Rendered at the full scale first, since the renderer's sky and noise are in whole ADU.
        float fullScale = MaxADU;
        if (depth is Imaging.BitDepth.Int8)
        {
            fullScale = byte.MaxValue;
            var toEight = (float)byte.MaxValue / MaxADU;
            var samples = System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref array[0, 0], array.Length);
            for (var i = 0; i < samples.Length; i++)
            {
                samples[i] = MathF.Round(samples[i] * toEight);
            }
        }

        // MaxValue is the peak pixel actually observed in this frame (mirrors what a real driver
        // reports: see DALCameraDriver.DownloadImage), NOT the sensor's fixed ADC full-scale: bodyLevel
        // is clamped well below 1.0 for a realistic short-exposure preview, so the true max is usually
        // far under MaxADU. The fixed full-scale still travels separately via ImageMeta.SensorFullScaleAdu
        // (mirrors ICameraDriver.GetImageAsync's wiring) so LiveCameraFrameStream.DeepCopy normalises the
        // fake exactly the way it would a real ZWO/QHY/ASCOM/Alpaca capture.
        var maxValue = 0f;
        foreach (var v in array) maxValue = MathF.Max(maxValue, v);

        return new Image([_videoPlanes.Wrap(array, minValue: 0f, maxValue, 0)], depth, pedestal: 0f,
            meta with { SensorFullScaleAdu = fullScale });
    }

    private static double NextGaussian(Random rng)
    {
        var u1 = 1.0 - rng.NextDouble();
        var u2 = 1.0 - rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        Interlocked.Exchange(ref _exposureTimer, null)?.Dispose();
    }

    /// <summary>
    /// A frame's end runs on the exposure timer and resolves the coupled mount from the service provider, so a
    /// frame still exposing when the hub lets this camera go must not end afterwards, when that provider may be
    /// gone. Awaiting the timer's disposal also waits out an end already running, which <c>Dispose</c> does not.
    /// </summary>
    protected override async ValueTask DisposeAsyncCore()
    {
        await base.DisposeAsyncCore();

        if (Interlocked.Exchange(ref _exposureTimer, null) is { } timer)
        {
            await timer.DisposeAsync();
        }
    }

    /// <summary>
    /// Sensor preset for a fake camera. Each fake device ID maps to a real sensor model.
    /// </summary>
    internal readonly record struct SensorPreset(
        string SensorName,
        int Width,
        int Height,
        double PixelSize,
        SensorType SensorType,
        short MaxBin,
        short GainMin,
        short GainMax,
        int MaxADU);

    /// <summary>
    /// Sensor presets indexed by fake device ID (mod table length).
    /// </summary>
    /// <summary>Guide camera preset (IMX178M). Not in the main list; used only for FakeGuideCam.</summary>
    internal static readonly SensorPreset GuideCameraPreset =
        new SensorPreset("IMX178M", 3096, 2080, 2.4, SensorType.Monochrome, 4, 0, 570, 16383);

    /// <summary>
    /// Imaging camera presets indexed by (deviceId - 1) mod length.
    /// Alternates color/mono: odd IDs = color, even IDs = mono.
    /// </summary>
    private static readonly SensorPreset[] Presets =
    [
        // ID 1: Sony IMX294C; large color, deep sky workhorse
        new SensorPreset("IMX294C", 4144, 2822, 4.63, SensorType.RGGB, 4, 0, 570, 65535),
        // ID 2: Sony IMX533M; square mono, narrowband
        new SensorPreset("IMX533M", 3008, 3008, 3.76, SensorType.Monochrome, 4, 0, 460, 65535),
        // ID 3: Sony IMX571C; APS-C color, wide-field
        new SensorPreset("IMX571C", 6248, 4176, 3.76, SensorType.RGGB, 4, 0, 100, 65535),
        // ID 4: Sony IMX455M; full-frame mono, premium
        new SensorPreset("IMX455M", 9576, 6388, 3.76, SensorType.Monochrome, 4, 0, 100, 65535),
        // ID 5: Sony IMX585C; color, fast planetary/EAA
        new SensorPreset("IMX585C", 3856, 2180, 2.9, SensorType.RGGB, 4, 0, 570, 65535),
        // ID 6: Sony IMX411M; medium-format mono
        new SensorPreset("IMX411M", 14208, 10656, 3.76, SensorType.Monochrome, 4, 0, 100, 65535),
        // ID 7: Sony IMX410C; full-frame color
        new SensorPreset("IMX410C", 6072, 4042, 3.76, SensorType.RGGB, 4, 0, 100, 65535),
        // ID 8: Sony IMX464M; compact mono, planetary
        new SensorPreset("IMX464M", 2712, 1538, 2.9, SensorType.Monochrome, 4, 0, 570, 65535),
        // ID 9: Sony IMX678C; small color, high QE
        new SensorPreset("IMX678C", 3856, 2180, 2.0, SensorType.RGGB, 4, 0, 570, 65535),
    ];

    private static SensorPreset GetPreset(FakeDevice device)
    {
        // Guide camera uses a dedicated preset (IMX178M)
        if (device.DeviceUri.AbsolutePath.Contains("GuideCam", StringComparison.OrdinalIgnoreCase))
        {
            return GuideCameraPreset;
        }
        return GetPresetForId(ExtractId(device.DeviceUri));
    }

    /// <summary>
    /// Returns the sensor preset for a given device ID (1-based, maps to 0-based index mod preset count).
    /// </summary>
    internal static SensorPreset GetPresetForId(int id) => Presets[(id - 1) % Presets.Length];

    /// <summary>
    /// Extracts the numeric ID from a fake device URI path (e.g. "FakeCamera1" → 1).
    /// </summary>
    internal static int ExtractId(Uri deviceUri)
    {
        var path = deviceUri.AbsolutePath.TrimStart('/');
        var id = 0;
        for (var i = path.Length - 1; i >= 0 && char.IsAsciiDigit(path[i]); i--)
        {
            id += (path[i] - '0') * (int)Math.Pow(10, path.Length - 1 - i);
        }
        return id;
    }
}

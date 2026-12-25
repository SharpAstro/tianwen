using Microsoft.Extensions.Logging;
using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Astrometry.SOFA;
using TianWen.Lib.Connections;
using static TianWen.Lib.Astrometry.Constants;
using static TianWen.Lib.Astrometry.CoordinateUtils;

namespace TianWen.Lib.Devices.Fake;

internal class FakeMeadeLX200SerialDevice: ISerialConnection
{
    public TimeSpan ReplyTimeout { get; set; } = ISerialConnection.DefaultReplyTimeout;

    private readonly AlignmentMode _alignmentMode = AlignmentMode.GermanPolar;
    private readonly Transform _transform;
    private readonly ITimeProvider _timeProvider;
    private readonly int _alignmentStars = 0;
    private double _slewRate = 1.5d; // degrees per second
    // Promoted to protected so OnStep subclass can implement :Te#/:Td# (tracking on/off
    // with 0/1 response) and :TK#/:TS# (king/solar tracking rates).
    protected volatile bool _isTracking = false;
    protected volatile bool _isSlewing = false;
    private volatile bool _highPrecision = false;
    protected volatile int _trackingFrequency = 601; // 60.1 Hz * 10, sidereal tracking rate
    private TimeSpan _utcOffset = TimeSpan.Zero;

    /// <summary>What <c>:GG#</c> answers: the time to ADD to local time to give UTC. A test sets it non-zero to tell a clock set from local time from one set from UTC.</summary>
    internal TimeSpan UtcOffset
    {
        get => _utcOffset;
        set => _utcOffset = value;
    }
    private DateTime _localDateTime;

    // Mount axis angles (German Equatorial Mount)
    // HA axis: 0 = pointing at meridian (home position), positive = west of meridian
    // DEC axis: angle from equator, at home position = site latitude (pointing at pole)
    // protected so the OnStep subclass can answer its :GX42#/:GX43# axis angles from them.
    protected double _haAxisAngle;  // Hour angle axis position in hours
    protected double _decAxisAngle; // Declination axis position in degrees

    private double _targetRa;
    private double _targetDec;
    private ITimer? _slewTimer;
    private ITimer? _trackingTimer;
    private long _pulseGuideEndTicks;
    private long _lastTrackingTicks;
    private readonly ILogger _logger;

    // Guide rate: 2/3 sidereal rate in degrees per second
    private const double GUIDE_RATE_DEG_PER_SEC = SIDEREAL_RATE * 2.0 / 3.0 / 3600.0;

    // I/O properties
    // _responseBuffer and _lockObj are protected so a subclass extension hook can
    // append responses inside the same lock that the base switch holds.
    protected readonly StringBuilder _responseBuffer = new StringBuilder();
    private int _responsePointer = 0;
    private readonly SemaphoreSlim _semaphore = new SemaphoreSlim(1, 1);
    // Guards the mount state machine, the response buffer and the command log against the slew, tracking and pulse-guide timers.
    // A lock rather than a CAS swap because one command mutates several fields and appends its reply as one
    // step; a fake serial device, never reached from a render thread.
    protected readonly Lock _lockObj = new Lock();

    /// <summary>
    /// Whether the mount is on the "through the pole" pier side.
    /// NH: decAxisAngle &gt; 90, SH: decAxisAngle &lt; -90.
    /// </summary>
    protected bool IsFlippedPierSide => _transform.SiteLatitude >= 0
        ? _decAxisAngle > 90
        : _decAxisAngle < -90;

    public FakeMeadeLX200SerialDevice(ILogger logger, Encoding encoding, ITimeProvider timeProvider, double siteLatitude, double siteLongitude, bool isOpen)
    {
        _timeProvider = timeProvider;
        _transform = new Transform(timeProvider)
        {
            SiteElevation = 100,
            SiteLatitude = siteLatitude,
            SiteLongitude = siteLongitude
        };

        // Home position: counterweight-down, scope pointing at pole (HA=6h, Dec=±90°)
        // HA=6h = 90° west of meridian, the standard GEM park/home position
        _haAxisAngle = 6;
        _decAxisAngle = siteLatitude >= 0 ? 90 : -90;

        // Initialize target to current position (pole)
        UpdateTransformFromAxisAngles();
        _targetRa = CurrentRA;
        _targetDec = CurrentDec;

        _lastTrackingTicks = timeProvider.GetTimestamp();

        // Initialize local date/time from the time provider
        _localDateTime = timeProvider.GetUtcNow().UtcDateTime;

        _logger = logger;
        IsOpen = isOpen;
        Encoding = encoding;

        // Start tracking timer (updates position based on sidereal rate)
        StartTrackingTimer();
    }

    public bool IsOpen { get; private set; }

    /// <summary>Test seam: the mount is unplugged under its driver: its port takes nothing any more, and says that it is gone.</summary>
    internal bool IsUnplugged { get; set; }

    /// <inheritdoc/>
    public bool IsLost => IsOpen && IsUnplugged;

    /// <summary>Test seam: how many more replies are lost on their way.</summary>
    internal int RepliesToLose { get; set; }

    private bool IsReplyLost()
    {
        if (RepliesToLose is 0)
        {
            return false;
        }

        RepliesToLose--;
        _responseBuffer.Clear();
        _responsePointer = 0;
        return true;
    }

    private ImmutableArray<string> _commands = [];

    /// <summary>
    /// Every command written to the fake, exactly as it arrived on the wire (<c>:</c> to <c>#</c>), oldest first.
    /// Appended under <see cref="_lockObj"/>, read as one reference.
    /// </summary>
    internal ImmutableArray<string> Commands => _commands;

    /// <summary>The site latitude, as the fake holds it (set by the URI, then by <c>:St</c>).</summary>
    internal double SiteLatitude => _transform.SiteLatitude;

    /// <summary>The site longitude, east positive, as the fake holds it (set by the URI, then by <c>:Sg</c>).</summary>
    internal double SiteLongitude => _transform.SiteLongitude;

    /// <summary>
    /// Whether a guide pulse is under way: until the later end of the two axes'.
    /// </summary>
    public bool IsPulseGuiding => _timeProvider.GetTimestamp() < Volatile.Read(ref _pulseGuideEndTicks);

    /// <summary>
    /// Subclass hook for handling firmware-specific commands (e.g. OnStep <c>:GU#</c>,
    /// <c>:Gm#</c>, <c>:hR#</c>) before the LX200 base switch runs. The caller holds
    /// <see cref="_lockObj"/>, so subclasses may freely read/write protected state and
    /// append to <see cref="_responseBuffer"/>. Return <c>true</c> if the command was
    /// handled (skipping the base switch), <c>false</c> to fall through.
    /// </summary>
    protected virtual bool TryHandleExtensionCommand(string dataStr) => false;

    public Encoding Encoding { get; private set; }

    /// <summary>
    /// Current Right Ascension calculated from hour angle axis and local sidereal time.
    /// RA = LST - HA (accounting for GEM pier side)
    /// </summary>
    private double CurrentRA
    {
        get
        {
            // For GEM, when DEC > 90 or < -90, we're on the "other side" of the pier
            var effectiveHA = _haAxisAngle;

            // Normalize DEC axis to actual declination (handle pole crossing)
            if (_transform.SiteLatitude >= 0)
            {
                // Northern hemisphere
                if (_decAxisAngle > 90)
                {
                    effectiveHA = _haAxisAngle + 12; // Flip HA by 12 hours
                }
            }
            else
            {
                // Southern hemisphere
                if (_decAxisAngle < -90)
                {
                    effectiveHA = _haAxisAngle + 12;
                }
            }

            return ConditionRA(SiderealTime - effectiveHA);
        }
    }

    /// <summary>
    /// Current Declination from the DEC axis angle.
    /// </summary>
    private double CurrentDec
    {
        get
        {
            // Normalize DEC axis to actual declination
            if (_transform.SiteLatitude >= 0)
            {
                if (_decAxisAngle > 90)
                    return 180 - _decAxisAngle;
            }
            else
            {
                if (_decAxisAngle < -90)
                    return -180 - _decAxisAngle;
            }
            return _decAxisAngle;
        }
    }

    /// <summary>
    /// Updates the transform with current RA/DEC calculated from axis angles.
    /// </summary>
    private void UpdateTransformFromAxisAngles()
    {
        _transform.RefreshDateTimeFromTimeProvider();
        _transform.SetTopocentric(CurrentRA, CurrentDec);
    }

    private void StartTrackingTimer()
    {
        var period = TimeSpan.FromMilliseconds(50);
        _trackingTimer = _timeProvider.CreateTimer(TrackingTimerCallback, null, period, period);
    }

    /// <summary>
    /// Tracking timer callback - advances HA axis at sidereal rate when tracking is enabled.
    /// </summary>
    private void TrackingTimerCallback(object? state)
    {
        if (!IsOpen) return;

        var currentTicks = _timeProvider.GetTimestamp();
        var elapsedTicks = currentTicks - _lastTrackingTicks;
        _lastTrackingTicks = currentTicks;

        if (_isTracking && !_isSlewing)
        {
            var elapsedSeconds = (double)elapsedTicks / _timeProvider.TimestampFrequency;
            // Sidereal rate: Earth rotates 360° in ~23h56m = 15.041°/hour = 0.004178°/s
            // Tracking frequency 60.1 Hz is the standard sidereal rate
            // 1 sidereal day = 86164.0905 seconds, so rate = 24h / 86164.0905s = 0.0002778 h/s
            var siderealRateHoursPerSecond = 24.0 / 86164.0905;

            lock (_lockObj)
            {
                // Advance HA axis to compensate for Earth's rotation (track the object)
                // Note: HA increases as Earth rotates, so we add to keep pointing at same RA
                _haAxisAngle += siderealRateHoursPerSecond * elapsedSeconds;

                // Keep HA in reasonable range (-12 to +12 hours)
                if (_haAxisAngle > 12) _haAxisAngle -= 24;
                if (_haAxisAngle < -12) _haAxisAngle += 24;
            }
        }
    }

    public ValueTask<ResourceLock> WaitAsync(CancellationToken cancellationToken) => _semaphore.AcquireLockAsync(cancellationToken);

    public ValueTask DisposeAsync()
    {
        _ = Close();
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> TryCloseAsync() => ValueTask.FromResult(Close());

    private bool Close()
    {
        IsOpen = false;
        Interlocked.Exchange(ref _trackingTimer, null)?.Dispose();
        Interlocked.Exchange(ref _slewTimer, null)?.Dispose();
        _responseBuffer.Clear();
        _responsePointer = 0;

        return true;
    }

    public async ValueTask<bool> TryReadExactlyRawAsync(Memory<byte> message, CancellationToken cancellationToken)
    {
        var messageStr = await TryReadExactlyAsync(message.Length, cancellationToken);
        if (messageStr is null)
        {
            return false;
        }

        return Encoding.GetBytes(messageStr, message.Span) == message.Length;
    }

    public ValueTask<string?> TryReadExactlyAsync(int count, CancellationToken cancellationToken)
    {
        if (IsReplyLost())
        {
            return ValueTask.FromResult<string?>(null);
        }

        if (_responsePointer + count <= _responseBuffer.Length)
        {
            var chars = new char[count];
            _responseBuffer.CopyTo(_responsePointer, chars, count);
            _responsePointer += count;
            ClearBufferIfEmpty();

            var message = new string(chars);

#if DEBUG
            _logger.LogTrace("<-- {Response} ({Length})", message.ReplaceNonPrintableWithHex(), message.Length);
#endif

            return ValueTask.FromResult<string?>(message);
        }

        return ValueTask.FromResult<string?>(null);
    }

    public async ValueTask<int> TryReadTerminatedRawAsync(Memory<byte> message, ReadOnlyMemory<byte> terminators, CancellationToken cancellationToken)
    {
        var messageStr = await TryReadTerminatedAsync(terminators, cancellationToken);
        if (messageStr is null)
        {
            return -1;
        }

        return Encoding.GetBytes(messageStr, message.Span);
    }

    public ValueTask<string?> TryReadTerminatedAsync(ReadOnlyMemory<byte> terminators, CancellationToken cancellationToken)
    {
        if (IsReplyLost())
        {
            return ValueTask.FromResult<string?>(null);
        }

        var chars = new char[_responseBuffer.Length - _responsePointer];
        var terminatorChars = Encoding.GetString(terminators.Span);

        int i = 0;
        while (_responsePointer < _responseBuffer.Length)
        {
            var @char = _responseBuffer[_responsePointer++];

            if (terminatorChars.Contains(@char))
            {
                ClearBufferIfEmpty();

                var message = new string(chars, 0, i);

#if DEBUG
                _logger.LogTrace("<-- {Response}", (message + @char).ReplaceNonPrintableWithHex());
#endif
                return ValueTask.FromResult<string?>(new string(chars, 0, i));
            }
            else
            {
                chars[i++] = @char;
            }
        }

        return ValueTask.FromResult<string?>(null);
    }

    private void ClearBufferIfEmpty()
    {
        if (_responsePointer == _responseBuffer.Length)
        {
            _responseBuffer.Clear();
            _responsePointer = 0;
        }
    }

    public ValueTask<bool> TryWriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (IsUnplugged)
        {
            return ValueTask.FromResult(false);
        }

        var dataStr = Encoding.GetString(data.Span);

#if DEBUG
        _logger.LogTrace("--> {Message}", dataStr.ReplaceNonPrintableWithHex());
#endif
        lock (_lockObj)
        {
            _commands = _commands.Add(dataStr);

            // Subclass extension hook: try OnStep / firmware-specific commands first,
            // fall through to the LX200 base command set if not handled.
            if (TryHandleExtensionCommand(dataStr))
            {
                return ValueTask.FromResult(true);
            }

            switch (dataStr)
            {
                case "#":
                    // A bare terminator ends whatever partial command was pending; this fake keeps none, so nothing to answer.
                    break;

                case ":GVP#":
                    _responseBuffer.Append("Fake LX200 Mount#");
                    break;

                case ":GW#":
                    _responseBuffer.AppendFormat("{0}{1}{2:0}",
                        _alignmentMode switch { AlignmentMode.GermanPolar => 'G', _ => '?' },
                        _isTracking ? 'T' : 'N',
                        _alignmentStars
                    );
                    break;

                case ":AL#":
                    _isTracking = false;
                    break;

                case ":AP#":
                    _isTracking = true;
                    break;

                case ":hP#":
                    // Goes to its park, which is not modelled but for the tracking, and answers nothing.
                    _isTracking = false;
                    break;

                case ":TQ#":
                    // Set tracking speed to sidereal
                    _trackingFrequency = 601;
                    break;

                case ":TL#":
                    // Set tracking speed to lunar: 57.9 Hz, inside the driver's 57.3 to 58.9 band
                    _trackingFrequency = 579;
                    break;

                case ":Q#":
                    // Halt all slewing
                    _isSlewing = false;
                    Interlocked.Exchange(ref _slewTimer, null)?.Dispose();
                    break;

                case ":GVN#":
                    _responseBuffer.Append("A4s4#");
                    break;

                case ":GR#":
                    RespondHMS(CurrentRA);
                    break;

                case ":Gr#":
                    RespondHMS(_targetRa);
                    break;

                case ":GD#":
                    RespondDMS(CurrentDec);
                    break;

                case ":Gd#":
                    RespondDMS(_targetDec);
                    break;

                case ":GS#":
                    _responseBuffer.AppendFormat("{0}#", HoursToHMS(SiderealTime, precision: SexagesimalPrecision.Second, modulo24: true));
                    break;

                case ":Gt#":
                    _responseBuffer.AppendFormat("{0}#", DegreesToDM(_transform.SiteLatitude));
                    break;

                case ":Gg#":
                    // LX200 convention: returns degrees west of Greenwich
                    // For east longitude 16.3°, we return -16°18' so that
                    // GetLatOrLongAsync returns -16.3 and GetSiteLongitudeAsync negates to +16.3
                    _responseBuffer.AppendFormat("{0}#", DegreesToDM(-_transform.SiteLongitude));
                    break;

                case ":GG#":
                    // UTC offset: sHH# format
                    var offsetHours = _utcOffset.TotalHours;
                    _responseBuffer.AppendFormat("{0}{1:00}#",
                        offsetHours >= 0 ? "+" : "",
                        (int)offsetHours);
                    break;

                case ":GL#":
                    // Local time: HH:MM:SS#; uses time provider so it advances with FakeTimeProvider
                    var currentLocalTime = _timeProvider.GetUtcNow().UtcDateTime - _utcOffset;
                    _responseBuffer.AppendFormat("{0:HH\\:mm\\:ss}#", currentLocalTime);
                    break;

                case ":GC#":
                    // Local date: MM/DD/YY#; uses time provider so it advances with FakeTimeProvider
                    var currentLocalDate = _timeProvider.GetUtcNow().UtcDateTime - _utcOffset;
                    _responseBuffer.AppendFormat("{0:MM/dd/yy}#", currentLocalDate);
                    break;

                case ":GT#":
                    var (trackingHz, tracking10thHz) = Math.DivRem(_trackingFrequency, 10);
                    _responseBuffer.AppendFormat("{0:00}.{1:0}#", trackingHz, tracking10thHz);
                    break;

                case ":U#":
                    _highPrecision = !_highPrecision;
                    break;

                case ":MS#":
                    _responseBuffer.Append(SlewToTarget());
                    break;

                case ":CM#":
                {
                    // Sync: update mount axis position to match target RA/Dec,
                    // preserving the current pier side so axis angles remain consistent
                    var syncHA = ConditionHA(SiderealTime - _targetRa);
                    var isNorth = _transform.SiteLatitude >= 0;
                    if (IsFlippedPierSide)
                    {
                        _haAxisAngle = ConditionHA(syncHA - 12);
                        _decAxisAngle = isNorth ? 180 - _targetDec : -180 - _targetDec;
                    }
                    else
                    {
                        _haAxisAngle = syncHA;
                        _decAxisAngle = _targetDec;
                    }
                    UpdateTransformFromAxisAngles();
                    _responseBuffer.Append("Synced#");
                    break;
                }

                case ":D#":
                    _responseBuffer.Append(_isSlewing ? "\x7f#" : "#");
                    break;

                default:
                    if (dataStr.StartsWith(":Mg", StringComparison.Ordinal) && dataStr.Length >= 8)
                    {
                        // Pulse guide: :Mg<dir><ms4>#
                        // dir: n/s/e/w, ms4: 4-digit milliseconds (e.g., "0500")
                        var dir = dataStr[3];
                        if (int.TryParse(dataStr[4..8], CultureInfo.InvariantCulture, out var ms) && ms > 0)
                        {
                            var durationSec = ms / 1000.0;

                            switch (dir)
                            {
                                case 'w':
                                    // West: increase HA (star drifts west on sensor)
                                    _haAxisAngle += GUIDE_RATE_DEG_PER_SEC * durationSec * DEG2HOURS;
                                    break;
                                case 'e':
                                    // East: decrease HA
                                    _haAxisAngle -= GUIDE_RATE_DEG_PER_SEC * durationSec * DEG2HOURS;
                                    break;
                                case 'n':
                                    _decAxisAngle += GUIDE_RATE_DEG_PER_SEC * durationSec;
                                    break;
                                case 's':
                                    _decAxisAngle -= GUIDE_RATE_DEG_PER_SEC * durationSec;
                                    break;
                            }

                            var end = _timeProvider.GetTimestamp() + ms * _timeProvider.TimestampFrequency / 1000;
                            Volatile.Write(ref _pulseGuideEndTicks, Math.Max(end, Volatile.Read(ref _pulseGuideEndTicks)));
                        }
                    }
                    else if (dataStr.StartsWith(":Sr", StringComparison.Ordinal))
                    {
                        _responseBuffer.Append(ParseTargetRa(dataStr) ? '1' : '0');
                    }
                    else if (dataStr.StartsWith(":Sd", StringComparison.Ordinal))
                    {
                        _responseBuffer.Append(ParseTargetDec(dataStr) ? '1' : '0');
                    }
                    else if (dataStr.StartsWith(":St", StringComparison.Ordinal))
                    {
                        // Set site latitude: :StsDD*MM# (sign required where RequiresExplicitSign), answered with a bare 1 (valid) or 0 (invalid), like :Sr / :Sd
                        if (TryParseSiteAngle(dataStr, SiteLatitudeParser, 90, RequiresExplicitSign) is { } latitude)
                        {
                            _transform.SiteLatitude = latitude;
                            _responseBuffer.Append('1');
                        }
                        else
                        {
                            _responseBuffer.Append('0');
                        }
                    }
                    else if (dataStr.StartsWith(":Sg", StringComparison.Ordinal))
                    {
                        // Set site longitude: :SgDDD*MM#, degrees WEST of Greenwich, 0 to 360, answered as :St
                        if (TryParseSiteAngle(dataStr, SiteLongitudeParser, 360, requiresSign: false) is { } west and < 360)
                        {
                            _transform.SiteLongitude = west > 180 ? 360 - west : -west;
                            _responseBuffer.Append('1');
                        }
                        else
                        {
                            _responseBuffer.Append('0');
                        }
                    }
                    else if (dataStr.StartsWith(":SL", StringComparison.Ordinal))
                    {
                        // Set local time: :SLHH:MM:SS#
                        if (TimeSpan.TryParseExact(dataStr[3..^1], "hh\\:mm\\:ss", CultureInfo.InvariantCulture, out var time))
                        {
                            _localDateTime = _localDateTime.Date + time;
                            _responseBuffer.Append('0'); // 0 = success
                        }
                        else
                        {
                            _responseBuffer.Append('1'); // 1 = error
                        }
                    }
                    else if (dataStr.StartsWith(":SC", StringComparison.Ordinal))
                    {
                        // Set calendar date: :SCMM/DD/YY#
                        if (DateTime.TryParseExact(dataStr[3..^1], "MM/dd/yy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                        {
                            _localDateTime = date + _localDateTime.TimeOfDay;
                            _responseBuffer.Append("0Updating Planetary Data#                       #");
                        }
                        else
                        {
                            _responseBuffer.Append('1');
                        }
                    }
                    else
                    {
                        return ValueTask.FromResult(false);
                    }
                    break;
            }
        }
        return ValueTask.FromResult(true);

        void RespondHMS(double ra) => _responseBuffer.AppendFormat("{0}#",
            _highPrecision ? HoursToHMS(ra, precision: SexagesimalPrecision.Second, modulo24: true) : HoursToHMT(ra));

        void RespondDMS(double dec) => _responseBuffer.AppendFormat("{0}#",
            _highPrecision ? DegreesToDMS(dec, withPlus: false, degreeSign: DegreeSign, precision: SexagesimalPrecision.Second) : DegreesToDM(dec));
    }

    private double SiderealTime
    {
        get
        {
            _transform.RefreshDateTimeFromTimeProvider();
            return _transform.LocalSiderealTime;
        }
    }

    private static readonly Regex HMTParser = new Regex(@"^(\d{2}):(\d{2})[.](\d)$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex HMSParser = new Regex(@"^(\d{2}):(\d{2}):(\d{2})$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private bool ParseTargetRa(string dataStr)
    {
        if (dataStr[^1] != '#')
        {
            return false;
        }

        var regex = _highPrecision ? HMSParser : HMTParser;
        var match = regex.Match(dataStr[3..^1]);
        if (match.Success
            && int.TryParse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture, out var hours)
            && int.TryParse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture, out var min)
            && int.TryParse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture, out var tenthMinOrSec)
            && hours is >= 0 and < 24
            && min is >= 0 and < 60
        )
        {
            if (_highPrecision)
            {
                if (tenthMinOrSec is >= 0 and < 60)
                {
                    var ra = HMSToHours($"{hours}:{min}:{tenthMinOrSec}");
                    if (!double.IsNaN(ra))
                    {
                        _targetRa = ra;
                        return true;
                    }
                }
            }
            else
            {
                if (tenthMinOrSec is >= 0 and < 10)
                {
                    var ra = HMSToHours($"{hours}:{min}:{tenthMinOrSec * 6}");
                    if (!double.IsNaN(ra))
                    {
                        _targetRa = ra;
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static readonly Regex DMParser = new Regex(@"^([-+]?)(\d{2})[\xdf*\xb0](\d{2})$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex DMSParser = new Regex(@"^([-+]?)(\d{2})[\xdf*\xb0](\d{2}):(\d{2})$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Whether <c>:Sd</c> and <c>:St</c> must carry an explicit <c>+</c> or <c>-</c> (<c>sDD*MM</c>). This fake
    /// accepts either form; OnStepX refuses an unsigned value with <c>0</c>, so <see cref="FakeOnStepSerialDevice"/>
    /// overrides this to be as strict as the firmware it stands in for.
    /// </summary>
    protected virtual bool RequiresExplicitSign => false;

    /// <summary>
    /// The degree mark this fake answers with in <c>:GD#</c>, <c>:Gd#</c>, <c>:Gt#</c> and <c>:Gg#</c>: Meade's
    /// <c>\xdf</c>. <see cref="FakeOnStepSerialDevice"/> answers <c>*</c>, as the firmware does (#1898).
    /// </summary>
    protected virtual char DegreeSign => '\xdf';

    private bool ParseTargetDec(string dataStr)
    {
        if (dataStr[^1] != '#')
        {
            return false;
        }

        var regex = _highPrecision ? DMSParser : DMParser;
        var match = regex.Match(dataStr[3..^1]);
        if (match.Success
            && (!RequiresExplicitSign || match.Groups[1].Length > 0)
            && int.TryParse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture, out var deg)
            && int.TryParse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture, out var min)
            && min is >= 0 and < 60
        )
        {
            var sec = 0;
            if (_highPrecision
                && !(int.TryParse(match.Groups[4].ValueSpan, CultureInfo.InvariantCulture, out sec) && sec is >= 0 and < 60))
            {
                return false;
            }

            // the sign is a field of its own, so -00*30 is south of the equator
            var dec = (match.Groups[1].ValueSpan is "-" ? -1 : 1) * (deg + min / 60d + sec / 3600d);
            if (Math.Abs(dec) <= 90)
            {
                _targetDec = dec;
                return true;
            }
        }

        return false;
    }

    private static readonly Regex SiteLatitudeParser = new Regex(@"^([-+]?)(\d{2})[\xdf*\xb0](\d{2})$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex SiteLongitudeParser = new Regex(@"^()(\d{3})[\xdf*\xb0](\d{2})$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Parses the <c>sDD*MM</c> / <c>DDD*MM</c> body of <c>:St</c> / <c>:Sg</c>; null for anything a mount
    /// would refuse (a malformed body, 60 minutes or more, beyond <paramref name="maxDegrees"/>).
    /// </summary>
    private static double? TryParseSiteAngle(string dataStr, Regex parser, int maxDegrees, bool requiresSign)
    {
        if (dataStr[^1] != '#')
        {
            return null;
        }

        var match = parser.Match(dataStr[3..^1]);
        if (match.Success
            && (!requiresSign || match.Groups[1].Length > 0)
            && int.TryParse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture, out var deg)
            && int.TryParse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture, out var min)
            && min is >= 0 and < 60
            && deg + min / 60d <= maxDegrees
        )
        {
            return (match.Groups[1].ValueSpan is "-" ? -1 : 1) * (deg + min / 60d);
        }

        return null;
    }

    private char SlewToTarget()
    {
        _transform.RefreshDateTimeFromTimeProvider();

        var targetTransform = new Transform(_timeProvider)
        {
            DateTime = _transform.DateTime,
            SiteElevation = _transform.SiteElevation,
            SiteLatitude = _transform.SiteLatitude,
            SiteLongitude = _transform.SiteLongitude
        };
        targetTransform.SetTopocentric(_targetRa, _targetDec);

        if (targetTransform.ElevationTopocentric <= 0)
        {
            return '1';
        }

        _isTracking = true; // LX85 seems to start tracking on first slew, replicate this here
        _isSlewing = true;

        // Calculate target axis positions
        // Target HA = LST - Target RA
        var targetHA = ConditionHA(SiderealTime - _targetRa);
        var targetDecAxis = _targetDec;

        // For GEM, determine pier side: when target is east of meridian (HA < 0), whatever its Dec, the mount
        // must use the "through the pole" pier side to avoid the meridian limit.
        var isNorthernHemisphere = _transform.SiteLatitude >= 0;
        if (targetHA < 0)
        {
            targetDecAxis = isNorthernHemisphere ? 180 - _targetDec : -180 - _targetDec;
            targetHA = ConditionHA(targetHA + 12);
        }

        var period = TimeSpan.FromMilliseconds(100);

        var state = new SlewState(targetHA, targetDecAxis, _slewRate, _timeProvider.GetTimestamp());

        var slewTimer = _timeProvider.CreateTimer(SlewTimerCallback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        Interlocked.Exchange(ref _slewTimer, slewTimer)?.Dispose();

        slewTimer.Change(period, period);

        return '0';
    }

    /// <summary>
    /// Conditions hour angle to range -12 to +12 hours.
    /// </summary>
    private static double ConditionHA(double ha)
    {
        while (ha > 12) ha -= 24;
        while (ha < -12) ha += 24;
        return ha;
    }

    /// <summary>
    /// Callback from slew timer. Moves axis angles toward target positions.
    /// </summary>
    /// <param name="state">state is of type <see cref="SlewState"/></param>
    private void SlewTimerCallback(object? state)
    {
        if (state is SlewState slewState && IsOpen && _isSlewing)
        {
            var now = _timeProvider.GetTimestamp();
            var elapsedSeconds = TimeSpan.FromSeconds((now - slewState.LastTicks) / (double)_timeProvider.TimestampFrequency).TotalSeconds;
            slewState.LastTicks = now;
            var slewRateHoursPerPeriod = slewState.SlewRate * DEG2HOURS * elapsedSeconds;
            var slewRateDegreesPerPeriod = slewState.SlewRate * elapsedSeconds;
            bool isHAReached;
            bool isDecReached;

            lock (_lockObj)
            {
                var targetHA = slewState.TargetHAAxis;
                var targetDec = slewState.TargetDecAxis;

                // Determine slew direction
                var haDiff = targetHA - _haAxisAngle;
                var decDiff = targetDec - _decAxisAngle;

                // Take shortest path for HA (accounting for wrap-around)
                if (haDiff > 12) haDiff -= 24;
                if (haDiff < -12) haDiff += 24;

                var haStep = Math.Sign(haDiff) * Math.Min(Math.Abs(haDiff), slewRateHoursPerPeriod);
                var decStep = Math.Sign(decDiff) * Math.Min(Math.Abs(decDiff), slewRateDegreesPerPeriod);

                _haAxisAngle += haStep;
                _decAxisAngle += decStep;

                // Normalize HA axis
                if (_haAxisAngle > 12) _haAxisAngle -= 24;
                if (_haAxisAngle < -12) _haAxisAngle += 24;

                // Check if we've reached target
                isHAReached = Math.Abs(_haAxisAngle - targetHA) < 0.0001;
                isDecReached = Math.Abs(_decAxisAngle - targetDec) < 0.0001;

                if (isHAReached)
                {
                    _haAxisAngle = targetHA;
                }
                if (isDecReached)
                {
                    _decAxisAngle = targetDec;
                }

                if (isHAReached && isDecReached)
                {
                    _isSlewing = false;
                }

                // Update transform with new position
                UpdateTransformFromAxisAngles();
            }

            if (isHAReached && isDecReached)
            {
                Interlocked.Exchange(ref _slewTimer, null)?.Dispose();
            }
        }
    }

    private string DegreesToDM(double degrees)
        => DegreesToDMS(degrees, withPlus: false, degreeSign: DegreeSign, precision: SexagesimalPrecision.Minute);

    private record SlewState(double TargetHAAxis, double TargetDecAxis, double SlewRate, long LastTicks)
    {
        public long LastTicks { get; set; } = LastTicks;
    }
}

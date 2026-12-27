using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices.Skywatcher;

namespace TianWen.Lib.Devices.Fake;

/// <summary>
/// Fake serial device simulating a Skywatcher motor controller (EQ6-R model).
/// Responds to Skywatcher protocol commands for testing.
/// </summary>
internal class FakeSkywatcherSerialDevice : ISerialConnection
{
    public TimeSpan ReplyTimeout { get; set; } = ISerialConnection.DefaultReplyTimeout;

    private readonly ITimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly StringBuilder _responseBuffer = new();
    private int _responsePointer;
    // The PORT's lock, not the board's: a reopen is a new port handle with a lock of its own, as a real reconnect opens a new SerialConnection.
    private SemaphoreSlim _semaphore = new(1, 1);
    // Guards the axis state, the response buffer and the command log against the tracking timer. A lock
    // rather than a CAS swap because one command mutates several fields and appends its reply as one step;
    // a fake serial device, never reached from a render thread.
    private readonly Lock _lockObj = new();

    // Mount parameters (EQ6-R defaults)
    private const uint DEFAULT_CPR = 9024000; // counts per revolution
    private const uint DEFAULT_TMR_FREQ = 1500000; // timer frequency
    private const uint DEFAULT_HIGH_SPEED_RATIO = 16;
    private const uint DEFAULT_WORM_PERIOD = 50133; // steps per worm revolution (CPR / 180 teeth)
    private const SkywatcherMountModel MOUNT_MODEL = SkywatcherMountModel.Eq6;

    // Encoder positions (steps relative to home)
    private int _posRa;
    private int _posDec;

    // Start latency (see DeviceQueryKey.SlewStartLatencyMs): after :J the axis stays "not running" in
    // the status reply until this many ticks have passed -- the window a real controller can show and a
    // driver poller must survive. Zero = the axis runs the instant :J is acknowledged.
    private readonly long _slewStartLatencyTicks;
    private long _raPendingStartTicks;
    private long _decPendingStartTicks;

    // Axis status
    private bool _raRunning;
    private bool _raTracking; // true=tracking rate, false=slewing rate
    private bool _decRunning;
    private bool _raInitDone;
    private bool _decInitDone;

    // Slew state
    private int _targetRaSteps;
    private int _targetDecSteps;
    private int _raDirection; // 0=forward, 1=reverse
    private int _decDirection;
    private bool _raGotoMode; // true=goto (move to H/S target), false=tracking/guide (constant speed)
    private bool _decGotoMode;
    // High-speed-mode flag, captured from the latest G command's mode byte (bit 1
    // cleared = high-speed, set = low-speed). The driver inflates the I T1 preset
    // by highSpeedRatio (16x) when high-speed is selected; the fake must reverse
    // that scaling when decoding T1 -> deg/sec, otherwise MoveAxisAsync at any
    // rate above 2x sidereal arrives as 1/16 of the requested speed (polar-align
    // 60deg rotation at 3deg/s should take ~20s but ran for ~5min before the fix).
    private bool _raHighSpeed;
    private bool _decHighSpeed;

    // Southern-hemisphere flag from the latest RA :G command's dir bit 1. The bit is
    // informational for motion (bit 0 alone sets rotation direction, matching GSS's
    // pulse path which omits it entirely), but the firmware uses it to pick the
    // direction when auto-resuming sidereal tracking after a GOTO completes; in the
    // south the RA worm tracks in reverse. Only RA needs it; Dec has no tracking.
    private bool _raSouthern;

    // Constant-speed slew rate captured from the most recent ':I' (T1 preset)
    // command, in degrees-per-second. The simulation integrates at this rate
    // when the axis is running in non-goto, non-tracking mode -- without it
    // MoveAxisAsync(rate=4deg/s) was a no-op in the fake (the axis stayed put,
    // breaking polar-alignment Phase A which relies on a 60deg RA delta to
    // recover the mount axis). Zero means "no slew rate captured yet".
    private double _raSlewDegPerSec;
    private double _decSlewDegPerSec;

    // Fractional step remainders for the constant-speed integrators. At tracking /
    // guide rates the 50ms simulation tick only advances a handful of steps
    // (sidereal = ~5.2 steps/tick, 0.5x guide = ~2.6) and a plain (int) cast
    // truncated the fraction every tick: the axis systematically under-ran by ~4%
    // at sidereal (a spurious ~36"/min east drift on top of the modelled
    // misalignment) and ~24% at 0.5x guide rate. Carrying the remainder across
    // ticks makes the long-run rate exact.
    private double _raStepFrac;
    private double _decStepFrac;

    // Guide speed
    private readonly int[] _guideSpeedIndices = [2, 2]; // 0-4, RA and Dec

    // Wire transcript seam for tests: the most recent commands received (terminator
    // stripped), oldest first, capped so multi-hour fake sessions don't grow unbounded.
    private const int COMMAND_LOG_CAP = 4096;
    private readonly Queue<string> _commandLog = new();

    /// <summary>The RA motor as the board holds it, for tests: running, forward, high speed, and its constant-speed rate.</summary>
    internal (bool Running, bool Forward, bool HighSpeed, double DegPerSec) RaMotion
    {
        get
        {
            lock (_lockObj)
            {
                return (_raRunning, _raDirection == 0, _raHighSpeed, _raSlewDegPerSec);
            }
        }
    }

    /// <summary>The encoders as the board holds them, for tests: steps from home on each axis (home is 0, 0).</summary>
    internal (int Ra, int Dec) Steps
    {
        get
        {
            lock (_lockObj)
            {
                return (_posRa, _posDec);
            }
        }
    }

    /// <summary>Whether the snap port's line is on, for tests.</summary>
    internal bool SnapActive
    {
        get
        {
            lock (_lockObj)
            {
                return _snapActive;
            }
        }
    }

    /// <summary>The ST-4 guide speed each axis was told with <c>:P</c>, 0 to 4, for tests.</summary>
    internal (int Ra, int Dec) GuideSpeedIndices
    {
        get
        {
            lock (_lockObj)
            {
                return (_guideSpeedIndices[0], _guideSpeedIndices[1]);
            }
        }
    }

    /// <summary>How many times the snap port's line has gone on, for tests.</summary>
    internal int SnapsTaken
    {
        get
        {
            lock (_lockObj)
            {
                return _snapsTaken;
            }
        }
    }

    /// <summary>Snapshot of the most recent wire commands (up to <see cref="COMMAND_LOG_CAP"/>),
    /// for wire-level protocol assertions in tests.</summary>
    internal string[] CommandLogSnapshot
    {
        get
        {
            lock (_lockObj)
            {
                return _commandLog.ToArray();
            }
        }
    }

    // Fault injection: the next _faultOccurrences occurrences of :_faultCmd_faultAxis answer with
    // _faultResponse ("!2\r" for a firmware refusal) or, when it is null, with NOTHING at all --
    // the read timeout a desynced line produces. A faulted command is still recorded in the command
    // log (a test wants to see it was attempted) but does NOT reach the state machine, which is the
    // point: a refused :I restore must leave the fake running at the pulse rate, exactly as a real
    // board would.
    private char _faultCmd;
    private char _faultAxis;
    private int _faultOccurrences;
    private int _faultSkipRemaining;
    private string? _faultResponse;

    /// <summary>
    /// Make sends of <c>:cmd axis</c> fail: let <paramref name="skipFirstMatches"/> of them through
    /// untouched, then fault the next <paramref name="occurrences"/>. Pass
    /// <paramref name="response"/> null for "the board never answers".
    /// </summary>
    /// <remarks>
    /// <paramref name="skipFirstMatches"/> is what lets a test aim at ONE command inside a sequence
    /// that sends the same one twice. An RA pulse sends <c>:I1</c> for the pulse rate and again to
    /// restore sidereal; skipping the first aims the fault at the restore alone, which is the
    /// command under test, rather than at the whole channel.
    /// </remarks>
    internal void InjectCommandFault(char cmd, char axis, int occurrences, string? response, int skipFirstMatches = 0)
    {
        lock (_lockObj)
        {
            _faultCmd = cmd;
            _faultAxis = axis;
            _faultOccurrences = occurrences;
            _faultSkipRemaining = skipFirstMatches;
            _faultResponse = response;
        }
    }

    // Snap port
    private bool _snapActive;
    private int _snapsTaken;

    // Tracking simulation
    private long _lastTrackingTicks;
    private ITimer? _trackingTimer;

    // Firmware: EQ6-R, version 3.39
    private const int FIRMWARE_MAJOR = 3;
    private const int FIRMWARE_MINOR = 39;

    public FakeSkywatcherSerialDevice(ILogger logger, Encoding encoding, ITimeProvider timeProvider, bool isOpen, TimeSpan slewStartLatency = default)
    {
        _logger = logger;
        _slewStartLatencyTicks = slewStartLatency > TimeSpan.Zero ? (long)(slewStartLatency.TotalSeconds * timeProvider.TimestampFrequency) : 0;
        _timeProvider = timeProvider;
        _lastTrackingTicks = timeProvider.GetTimestamp();
        IsOpen = isOpen;
        Encoding = encoding;
        StartSimulationTimer();
    }

    private void StartSimulationTimer()
    {
        var period = TimeSpan.FromMilliseconds(50);
        Interlocked.Exchange(ref _trackingTimer, _timeProvider.CreateTimer(SimulationTimerCallback, null, period, period))?.Dispose();
    }

    /// <summary>
    /// Opens the board again for a new connection, as a real mount keeps its motion, encoders and init bits while the
    /// computer disconnects and reconnects (<see cref="FakeDevice"/> hands the same board to every connect of one device).
    /// Motion carries on through the gap: the next command integrates it.
    /// </summary>
    internal void Reopen()
    {
        lock (_lockObj)
        {
            IsOpen = true;
            IsUnplugged = false;
            OpenedBefore = true;
        }
        Volatile.Write(ref _semaphore, new SemaphoreSlim(1, 1));
        StartSimulationTimer();
    }

    /// <summary>
    /// The board has been connected to before in this process: a reconnect, not a mount just switched on. A fresh board is a
    /// mount at home whatever an earlier process wrote down, so only a board opened before has a last known position (#1954).
    /// </summary>
    internal bool OpenedBefore { get; private set; }

    /// <summary>
    /// Cuts the board's power and restores it, as pulling a mount's plug does: the motors stop where they are, the encoders
    /// read home again, and neither axis is initialised (#1954). The serial link stays as it was.
    /// </summary>
    internal void PowerCycle()
    {
        lock (_lockObj)
        {
            _posRa = 0;
            _posDec = 0;
            _raRunning = false;
            _decRunning = false;
            _raTracking = false;
            _raGotoMode = false;
            _decGotoMode = false;
            _raPendingStartTicks = 0;
            _decPendingStartTicks = 0;
            _raSlewDegPerSec = 0;
            _decSlewDegPerSec = 0;
            _raStepFrac = 0;
            _decStepFrac = 0;
            _raInitDone = false;
            _decInitDone = false;
        }
    }

    /// <summary>The clock the board's motors run on: a board is the same mount only to a connect on this clock.</summary>
    internal ITimeProvider TimeProvider => _timeProvider;

    public bool IsOpen { get; private set; }

    /// <summary>Test seam: told of each command as the board takes it, terminator stripped, for a test to act in the middle of a sequence.</summary>
    internal Action<string>? CommandReceived { get; set; }

    /// <summary>Test seam: the board stops its axes at the end of a goto, and tracks only once it is told to.</summary>
    internal bool StopsAtTheEndOfAGoto { get; set; }

    /// <summary>Test seam: the mount is unplugged under its driver: its port takes nothing any more, and says that it is gone.</summary>
    internal bool IsUnplugged { get; set; }

    /// <inheritdoc/>
    public bool IsLost => IsOpen && IsUnplugged;
    public Encoding Encoding { get; }

    private void SimulationTimerCallback(object? state) => AdvanceSimulation();

    /// <summary>
    /// Integrates axis motion since the last call. Invoked by the 50ms simulation
    /// timer AND synchronously at the head of every protocol command, without the
    /// latter, a guide pulse shorter than the timer period (J ... K inside one tick)
    /// would move the axis by nothing at all: the stop command must first account
    /// for the motion that occurred while the axis was running.
    /// </summary>
    private void AdvanceSimulation()
    {
        if (!IsOpen) return;

        lock (_lockObj)
        {
            var currentTicks = _timeProvider.GetTimestamp();
            var elapsedTicks = currentTicks - _lastTrackingTicks;
            _lastTrackingTicks = currentTicks;

            var elapsedSeconds = (double)elapsedTicks / _timeProvider.TimestampFrequency;

            // A slow-starting controller: promote a pending :J to "running" once its latency has passed.
            if (_raPendingStartTicks != 0 && currentTicks >= _raPendingStartTicks)
            {
                _raRunning = true;
                _raPendingStartTicks = 0;
            }
            if (_decPendingStartTicks != 0 && currentTicks >= _decPendingStartTicks)
            {
                _decRunning = true;
                _decPendingStartTicks = 0;
            }

            // Simulate tracking: advance RA at sidereal rate when in tracking
            // mode (G mode bit cleared by tracking-rate path). For constant-
            // speed MoveAxis slews, _raTracking is set true by the J command's
            // current logic but the requested rate from the I command exceeds
            // sidereal, so we prefer _raSlewDegPerSec when set: the user's
            // MoveAxisAsync(rate) actually moves the axis at that rate.
            if (_raRunning && _raTracking)
            {
                double stepsPerSec;
                if (_raSlewDegPerSec > 0)
                {
                    stepsPerSec = _raSlewDegPerSec * (double)DEFAULT_CPR / 360.0;
                }
                else
                {
                    // Sidereal rate in steps/sec = CPR / 86164.0905 (sidereal day seconds)
                    stepsPerSec = (double)DEFAULT_CPR / 86164.0905;
                }
                var direction = _raDirection == 0 ? 1.0 : -1.0;
                _raStepFrac += direction * stepsPerSec * elapsedSeconds;
                var raWholeSteps = (int)_raStepFrac;
                _posRa += raWholeSteps;
                _raStepFrac -= raWholeSteps;
            }

            // Simulate goto slew: move toward target, auto-start tracking when done
            if (_raRunning && _raGotoMode)
            {
                var slewRate = (double)DEFAULT_CPR / 360.0 * 3.0; // 3 deg/s slew speed in steps
                var delta = _targetRaSteps - _posRa;
                if (Math.Abs(delta) < slewRate * elapsedSeconds)
                {
                    _posRa = _targetRaSteps;
                    // Real SW mounts auto-start sidereal tracking after goto completes
                    _raGotoMode = false;
                    _raTracking = true;
                    // Tracking always runs at sidereal in the hemisphere's tracking
                    // direction (forward north, reverse south per the stored :G dir
                    // bit 1): the goto's direction and rate must not leak into it. A
                    // reverse goto (slew toward larger RA) used to leave _raDirection=1,
                    // so the auto-resumed "tracking" ran the axis backward and the
                    // believed RA drifted at 2x sidereal.
                    _raDirection = _raSouthern ? 1 : 0;
                    _raSlewDegPerSec = 0;
                    _raHighSpeed = false;
                    // _raRunning stays true, now tracking at sidereal rate, but for a board that stops here.
                    _raRunning = !StopsAtTheEndOfAGoto;
                }
                else
                {
                    _posRa += (int)(Math.Sign(delta) * slewRate * elapsedSeconds);
                }
            }

            if (_decRunning)
            {
                if (_decGotoMode)
                {
                    // Goto: move toward target, stop when reached.
                    // On arrival we both stop the axis and clear _decGotoMode; leaving
                    // the goto flag set after the slew completes makes the next status
                    // query report Dec as "not tracking" (same convention as RA), and
                    // matches the post-arrival state the RA branch maintains.
                    var slewRate = (double)DEFAULT_CPR / 360.0 * 3.0;
                    var delta = _targetDecSteps - _posDec;
                    if (Math.Abs(delta) < slewRate * elapsedSeconds)
                    {
                        _posDec = _targetDecSteps;
                        _decRunning = false;
                        _decGotoMode = false;
                    }
                    else
                    {
                        _posDec += (int)(Math.Sign(delta) * slewRate * elapsedSeconds);
                    }
                }
                else
                {
                    // Constant-speed guide/slew: move Dec at the rate the most recent
                    // ':I' command set (pulse guide / MoveAxis), falling back to 0.5x
                    // sidereal when none was captured. Hardcoding 0.5x here made the
                    // fake ignore the mount's configured guide speed entirely.
                    var stepsPerSec = _decSlewDegPerSec > 0
                        ? _decSlewDegPerSec * (double)DEFAULT_CPR / 360.0
                        : (double)DEFAULT_CPR / 86164.0905 * 0.5;
                    var direction = _decDirection == 0 ? 1.0 : -1.0;
                    _decStepFrac += direction * stepsPerSec * elapsedSeconds;
                    var decWholeSteps = (int)_decStepFrac;
                    _posDec += decWholeSteps;
                    _decStepFrac -= decWholeSteps;
                }
            }
        }
    }

    public ValueTask<ResourceLock> WaitAsync(CancellationToken cancellationToken) => Volatile.Read(ref _semaphore).AcquireLockAsync(cancellationToken);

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
        _responseBuffer.Clear();
        _responsePointer = 0;
        return true;
    }

    public ValueTask<bool> TryWriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (IsUnplugged)
        {
            return ValueTask.FromResult(false);
        }

        var dataStr = Encoding.GetString(data.Span);

#if DEBUG
        _logger.LogTrace("--> {Message}", dataStr);
#endif
        // Bring axis positions up to date before the command takes effect; a stop
        // command must observe the motion that ran since the last 50ms tick, or
        // sub-tick guide pulses (J ... K within one period) would be lost entirely.
        AdvanceSimulation();
        CommandReceived?.Invoke(dataStr.TrimEnd('\r'));

        lock (_lockObj)
        {
            if (dataStr.Length < 3 || dataStr[0] != ':')
            {
                return ValueTask.FromResult(false);
            }

            _commandLog.Enqueue(dataStr.TrimEnd('\r'));
            if (_commandLog.Count > COMMAND_LOG_CAP)
            {
                _commandLog.Dequeue();
            }

            var cmd = dataStr[1];
            var axis = dataStr[2];
            // Data is everything between axis char and \r terminator
            var payloadEnd = dataStr.IndexOf('\r');
            var payload = payloadEnd > 3 ? dataStr[3..payloadEnd] : (payloadEnd == 3 ? "" : dataStr[3..]);
            if (payload.EndsWith('\r'))
            {
                payload = payload[..^1];
            }

            // Injected fault, before the state machine so the command genuinely does not take effect.
            if (_faultOccurrences > 0 && cmd == _faultCmd && axis == _faultAxis)
            {
                if (_faultSkipRemaining > 0)
                {
                    _faultSkipRemaining--;
                }
                else
                {
                    _faultOccurrences--;
                    if (_faultResponse is { } faultResponse)
                    {
                        _responseBuffer.Append(faultResponse);
                    }
                    return ValueTask.FromResult(true);
                }
            }

            switch (cmd)
            {
                case 'e': // Firmware query
                {
                    // Response in wire order major, minor, mount code (LE encoded), as a real mount sends it: an AZ-GTi
                    // with firmware 3.40 answers =0328A5.
                    var fwBytes = (uint)(FIRMWARE_MAJOR | (FIRMWARE_MINOR << 8) | ((int)MOUNT_MODEL << 16));
                    _responseBuffer.Append('=');
                    _responseBuffer.Append(SkywatcherProtocol.EncodeUInt24(fwBytes));
                    _responseBuffer.Append('\r');
                    break;
                }

                case 'a': // Counts per revolution
                {
                    _responseBuffer.Append('=');
                    _responseBuffer.Append(SkywatcherProtocol.EncodeUInt24(DEFAULT_CPR));
                    _responseBuffer.Append('\r');
                    break;
                }

                case 'b': // Timer frequency
                {
                    _responseBuffer.Append('=');
                    _responseBuffer.Append(SkywatcherProtocol.EncodeUInt24(DEFAULT_TMR_FREQ));
                    _responseBuffer.Append('\r');
                    break;
                }

                case 's': // Steps per worm revolution (PEC period)
                {
                    _responseBuffer.Append('=');
                    _responseBuffer.Append(SkywatcherProtocol.EncodeUInt24(DEFAULT_WORM_PERIOD));
                    _responseBuffer.Append('\r');
                    break;
                }

                case 'g': // High-speed ratio
                {
                    _responseBuffer.Append('=');
                    _responseBuffer.Append(DEFAULT_HIGH_SPEED_RATIO.ToString("X2"));
                    _responseBuffer.Append('\r');
                    break;
                }

                case 'j': // Current position
                case 'd': // Secondary (dual-)encoder count; GSS queries it during init;
                          // the fake has one perfect encoder, so both report the same.
                {
                    var pos = axis == '1' ? _posRa : _posDec;
                    _responseBuffer.Append('=');
                    _responseBuffer.Append(SkywatcherProtocol.EncodePosition(pos));
                    _responseBuffer.Append('\r');
                    break;
                }

                case 'f': // Axis status
                {
                    // Real firmware replies 3 status nibbles (reference: GSServer GetAxisStatus):
                    // nibble 0: bit0 = constant-speed (slew/tracking) mode vs GOTO, bit1 = reverse, bit2 = high speed
                    // nibble 1: bit0 = running (0 = full stop)
                    // nibble 2: bit0 = init done
                    var isRunning = axis == '1' ? _raRunning : _decRunning;
                    var isInitDone = axis == '1' ? _raInitDone : _decInitDone;
                    var isGotoMode = axis == '1' ? _raGotoMode : _decGotoMode;
                    var isHighSpeed = axis == '1' ? _raHighSpeed : _decHighSpeed;
                    var isReverse = (axis == '1' ? _raDirection : _decDirection) != 0;

                    var n0 = (isGotoMode ? 0 : 1) | (isReverse ? 2 : 0) | (isHighSpeed ? 4 : 0);
                    var n1 = isRunning ? 1 : 0;
                    var n2 = isInitDone ? 1 : 0;
                    _responseBuffer.Append('=');
                    _responseBuffer.Append((char)(n0 < 10 ? '0' + n0 : 'A' + n0 - 10));
                    _responseBuffer.Append((char)('0' + n1));
                    _responseBuffer.Append((char)('0' + n2));
                    _responseBuffer.Append('\r');
                    break;
                }

                case 'E': // Set position (sync)
                {
                    // "Motor must be full stopped", as for :G (Sky-Watcher's motor controller command set). Taken on a running axis, a sync of a
                    // tracking mount works here where a real board is to refuse it.
                    if (axis == '1' ? _raRunning : _decRunning)
                    {
                        _responseBuffer.Append("!2\r");
                        break;
                    }
                    if (payload.Length >= 6)
                    {
                        var pos = SkywatcherProtocol.DecodePosition(payload.AsSpan(0, 6));
                        if (axis == '1') _posRa = pos;
                        else _posDec = pos;
                    }
                    _responseBuffer.Append("=\r");
                    break;
                }

                case 'F': // Init done
                {
                    // One axis at a time: a real AZ-GTi (firmware 3.40) answers :F3 with !0, unknown command (#1953),
                    // and GSServer never addresses both axes for :F.
                    if (axis == '1') _raInitDone = true;
                    else if (axis == '2') _decInitDone = true;
                    else
                    {
                        _responseBuffer.Append("!0\r");
                        break;
                    }
                    _responseBuffer.Append("=\r");
                    break;
                }

                case 'G': // Motion mode
                {
                    // Real firmware rejects :G while the motor is running; error !2
                    // "Motor not Stopped", and ignores the command. Emulating that makes
                    // the whole test suite enforce the stop-then-:G contract: any driver
                    // path that forgets StopAxisAndWaitAsync diverges loudly instead of
                    // silently working on the fake but failing on hardware.
                    if (axis == '1' ? _raRunning : _decRunning)
                    {
                        _responseBuffer.Append("!2\r");
                        break;
                    }
                    // Real wire format (GSServer Commands.SetMotionMode): 2 data chars
                    // <func><dir>. func: 0=hs-GOTO, 1=ls-slew (tracking/guide), 2=ls-GOTO,
                    // 3=hs-slew: the speed bit inverts meaning between goto and slew.
                    // dir: bit0=reverse, bit1=southern hemisphere. Motion follows bit0
                    // only; the hemisphere bit is stored so post-GOTO tracking auto-resume
                    // runs in the correct direction for the site.
                    if (SkywatcherProtocol.TryDecodeMotionMode(payload.AsSpan(), out var func, out var forward, out var southern))
                    {
                        var isGoto = func.IsGoto;
                        var isHighSpeed = func.IsHighSpeed;
                        var dir = forward ? 0 : 1;
                        if (axis == '1') { _raGotoMode = isGoto; _raDirection = dir; _raHighSpeed = isHighSpeed; _raSouthern = southern; }
                        else { _decGotoMode = isGoto; _decDirection = dir; _decHighSpeed = isHighSpeed; }
                    }
                    _responseBuffer.Append("=\r");
                    break;
                }

                case 'H': // Goto increment (relative goto step count)
                {
                    if (payload.Length >= 6)
                    {
                        var steps = (int)SkywatcherProtocol.DecodeUInt24(payload.AsSpan(0, 6));
                        if (axis == '1')
                        {
                            _targetRaSteps = _raDirection == 0 ? _posRa + steps : _posRa - steps;
                        }
                        else
                        {
                            _targetDecSteps = _decDirection == 0 ? _posDec + steps : _posDec - steps;
                        }
                    }
                    _responseBuffer.Append("=\r");
                    break;
                }

                case 'S': // Absolute goto position
                {
                    if (payload.Length >= 6)
                    {
                        var targetPos = SkywatcherProtocol.DecodePosition(payload.AsSpan(0, 6));
                        if (axis == '1') _targetRaSteps = targetPos;
                        else _targetDecSteps = targetPos;
                    }
                    _responseBuffer.Append("=\r");
                    break;
                }

                case 'i': // What :I last set
                {
                    _responseBuffer.Append('=');
                    _responseBuffer.Append(SkywatcherProtocol.EncodeUInt24(axis == '1'
                        ? SkywatcherProtocol.ComputeT1Preset(DEFAULT_TMR_FREQ, DEFAULT_CPR, _raSlewDegPerSec, _raHighSpeed, DEFAULT_HIGH_SPEED_RATIO)
                        : SkywatcherProtocol.ComputeT1Preset(DEFAULT_TMR_FREQ, DEFAULT_CPR, _decSlewDegPerSec, _decHighSpeed, DEFAULT_HIGH_SPEED_RATIO)));
                    _responseBuffer.Append('\r');
                    break;
                }

                case 'I': // Step period (T1 preset / speed)
                {
                    // T1 = tmrFreq * 360 / speed / cpr  (* highSpeedRatio if high-speed)
                    // Inverting: speed = tmrFreq * 360 / (cpr * T1) [* highSpeedRatio
                    // when the most recent G command set high-speed mode]. Without the
                    // high-speed factor, MoveAxisAsync at slew rates (>2x sidereal)
                    // arrives at the simulation 16x too slow -- the polar-alignment
                    // 60deg rotation took ~5min instead of the expected ~20s.
                    if (payload.Length >= 6)
                    {
                        var t1 = (uint)SkywatcherProtocol.DecodeUInt24(payload.AsSpan(0, 6));
                        if (t1 > 0)
                        {
                            var degPerSec = (double)DEFAULT_TMR_FREQ * 360.0 / (DEFAULT_CPR * (double)t1);
                            var isHighSpeed = axis == '1' ? _raHighSpeed : _decHighSpeed;
                            if (isHighSpeed)
                            {
                                degPerSec *= DEFAULT_HIGH_SPEED_RATIO;
                            }
                            if (axis == '1') _raSlewDegPerSec = degPerSec;
                            else if (axis == '2') _decSlewDegPerSec = degPerSec;
                        }
                    }
                    _responseBuffer.Append("=\r");
                    break;
                }

                case 'J': // Start motion
                {
                    var startsAt = _slewStartLatencyTicks > 0 ? _timeProvider.GetTimestamp() + _slewStartLatencyTicks : 0;
                    if (axis == '1' || axis == '3')
                    {
                        // Goto mode moves to H/S target; constant-speed mode is tracking/guide
                        _raTracking = !_raGotoMode;
                        if (startsAt == 0) _raRunning = true; else _raPendingStartTicks = startsAt;
                    }
                    if (axis == '2' || axis == '3')
                    {
                        if (startsAt == 0) _decRunning = true; else _decPendingStartTicks = startsAt;
                    }
                    _responseBuffer.Append("=\r");
                    break;
                }

                case 'K': // Decelerate stop
                {
                    if (axis == '1' || axis == '3')
                    {
                        _raRunning = false;
                        _raTracking = false;
                        _raPendingStartTicks = 0;
                        _raSlewDegPerSec = 0;
                        _raHighSpeed = false;
                    }
                    if (axis == '2' || axis == '3')
                    {
                        _decRunning = false;
                        _decSlewDegPerSec = 0;
                        _decPendingStartTicks = 0;
                        _decHighSpeed = false;
                    }
                    _responseBuffer.Append("=\r");
                    break;
                }

                case 'L': // Instant stop
                {
                    if (axis == '1' || axis == '3')
                    {
                        _raRunning = false;
                        _raTracking = false;
                        _raPendingStartTicks = 0;
                        _raSlewDegPerSec = 0;
                        _raHighSpeed = false;
                    }
                    if (axis == '2' || axis == '3')
                    {
                        _decRunning = false;
                        _decSlewDegPerSec = 0;
                        _decPendingStartTicks = 0;
                        _decHighSpeed = false;
                    }
                    _responseBuffer.Append("=\r");
                    break;
                }

                case 'P': // Guide speed
                {
                    if (payload.Length >= 1 && int.TryParse(payload.AsSpan(0, 1), CultureInfo.InvariantCulture, out var speedIdx) && speedIdx is >= 0 and <= 4)
                    {
                        _guideSpeedIndices[axis == '2' ? 1 : 0] = speedIdx;
                    }
                    _responseBuffer.Append("=\r");
                    break;
                }

                case 'O': // Snap port (aux on/off)
                {
                    var on = payload.Length >= 1 && payload[0] == '1';
                    if (on && !_snapActive)
                    {
                        _snapsTaken++;
                    }
                    _snapActive = on;
                    _responseBuffer.Append("=\r");
                    break;
                }

                case 'D': // Sidereal period
                {
                    _responseBuffer.Append("=\r");
                    break;
                }

                case 'q': // Extended inquiry
                {
                    // Return default capabilities: PPec, HomeSensors
                    // Nibble 0: no PEC training/on
                    // Nibble 1: CanPPec (0x2) | CanHomeSensors (0x4) = 0x6
                    // Nibble 2: none (0x0)
                    _responseBuffer.Append("=060000\r");
                    break;
                }

                case 'W': // Extended setting
                {
                    _responseBuffer.Append("=\r");
                    break;
                }

                case 'M': // Brake point
                {
                    _responseBuffer.Append("=\r");
                    break;
                }

                default:
                    return ValueTask.FromResult(false);
            }
        }
        return ValueTask.FromResult(true);
    }

    /// <inheritdoc/>
    public void DiscardInBuffer()
    {
        lock (_lockObj)
        {
            _responseBuffer.Clear();
            _responsePointer = 0;
        }
    }

    public ValueTask<string?> TryReadTerminatedAsync(ReadOnlyMemory<byte> terminators, CancellationToken cancellationToken)
    {
        var terminatorChars = Encoding.GetString(terminators.Span);
        var chars = new char[_responseBuffer.Length - _responsePointer];

        int i = 0;
        while (_responsePointer < _responseBuffer.Length)
        {
            var @char = _responseBuffer[_responsePointer++];

            if (terminatorChars.Contains(@char))
            {
                ClearBufferIfEmpty();
                var message = new string(chars, 0, i);
#if DEBUG
                _logger.LogTrace("<-- {Response}", message + @char);
#endif
                return ValueTask.FromResult<string?>(message);
            }
            else
            {
                chars[i++] = @char;
            }
        }

        return ValueTask.FromResult<string?>(null);
    }

    public ValueTask<string?> TryReadExactlyAsync(int count, CancellationToken cancellationToken)
    {
        if (_responsePointer + count <= _responseBuffer.Length)
        {
            var chars = new char[count];
            _responseBuffer.CopyTo(_responsePointer, chars, count);
            _responsePointer += count;
            ClearBufferIfEmpty();
            return ValueTask.FromResult<string?>(new string(chars));
        }

        return ValueTask.FromResult<string?>(null);
    }

    public async ValueTask<int> TryReadTerminatedRawAsync(Memory<byte> message, ReadOnlyMemory<byte> terminators, CancellationToken cancellationToken)
    {
        var messageStr = await TryReadTerminatedAsync(terminators, cancellationToken);
        if (messageStr is null) return -1;
        return Encoding.GetBytes(messageStr, message.Span);
    }

    public async ValueTask<bool> TryReadExactlyRawAsync(Memory<byte> message, CancellationToken cancellationToken)
    {
        var messageStr = await TryReadExactlyAsync(message.Length, cancellationToken);
        if (messageStr is null) return false;
        return Encoding.GetBytes(messageStr, message.Span) == message.Length;
    }

    private void ClearBufferIfEmpty()
    {
        if (_responsePointer == _responseBuffer.Length)
        {
            _responseBuffer.Clear();
            _responsePointer = 0;
        }
    }
}

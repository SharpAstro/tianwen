using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Devices.Discovery;

namespace TianWen.Lib.Devices.QHYCCD;

/// <summary>
/// Device info wrapper for the serial connection used by <see cref="QHYFocuserDriver"/>.
/// </summary>
internal record struct QHYFocuserInfo(QfocConnection? Focuser);

/// <summary>
/// Focuser driver for QHY QFOC (Standard and High Precision) connected via USB-Serial.
/// Uses a JSON-over-serial protocol at 9600 baud (<see cref="QfocConnection"/>, <c>docs/architecture/qhy-serial-protocols.md</c>).
///
/// <para><b>Supported URI query parameters:</b></para>
/// <list type="bullet">
///   <item><see cref="DeviceQueryKey.Port"/>: serial port name (required)</item>
///   <item><see cref="DeviceQueryKey.FocuserBacklashIn"/>; known backlash steps inward</item>
///   <item><see cref="DeviceQueryKey.FocuserBacklashOut"/>; known backlash steps outward</item>
/// </list>
/// </summary>
/// <remarks>
/// Position, movement and temperature are asked of the device each time. One that is connected and does not answer is an
/// <see cref="IOException"/>, never a value (<c>docs/architecture/driver-resilience.md</c>); one that is not connected has no position, does
/// not move and has no temperature.
/// </remarks>
internal class QHYFocuserDriver(QHYDevice device, IServiceProvider serviceProvider)
    : DeviceDriverBase<QHYDevice, QHYFocuserInfo>(device, serviceProvider), IFocuserDriver
{
    /// <summary>
    /// How long the focuser may stand still short of its target before the move counts as over. The controller has no word for "moving", so a move
    /// is under way while the position is short of its target and changes. INDIGO's driver gives it as long, for a firmware that now and then stops short.
    /// </summary>
    internal static readonly TimeSpan StandsStillAfter = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long after a movement the last temperature stands. The controller leaves its telemetry unanswered for that long after a move (9.8 s after
    /// the command, measured on firmware 20231207), while it answers its position throughout.
    /// </summary>
    internal static readonly TimeSpan TelemetryRests = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a temperature stands before the controller is asked again. It hears nothing for about half a second after each telemetry reply, so
    /// callers side by side share one.
    /// </summary>
    internal static readonly TimeSpan TelemetryStands = TimeSpan.FromSeconds(1);

    /// <summary>What QHY's own ASCOM driver sets as the normal speed; about 1,000 steps a second.</summary>
    private const int NormalSpeed = 0;

    private const int HandshakeAsks = 5;

    /// <summary>
    /// What the motor was last sent to and seen at. Replaced whole, since a run and the node's readings ask side by side.
    /// </summary>
    /// <param name="Target">Where a move under way goes; null when none is.</param>
    /// <param name="Position">Where the focuser was last seen; null before the first look.</param>
    /// <param name="MovedAt">When it last moved, or was told to, by the driver's clock; null when it has not since TianWen knows it.</param>
    private sealed record Motion(int? Target, int? Position, long? MovedAt);

    private Motion _motion = new Motion(null, null, null);

    /// <summary>The last telemetry the controller gave, and when by the driver's clock.</summary>
    private sealed record Reading(QfocTelemetry Telemetry, long At);

    /// <summary>Null before the first.</summary>
    private volatile Reading? _reading;

    private string? _firmwareVersion;
    private string? _boardVersion;

    public override string? DriverInfo => _firmwareVersion is not null
        ? $"QHY QFOC Focuser Driver (FW {_firmwareVersion}, Board {_boardVersion})"
        : "QHY QFOC Focuser Driver";

    public override string? Description => "QHY QFOC serial protocol focuser driver";

    /// <summary>
    /// Firmware version string (yyyyMMdd format) returned by the handshake, or <c>null</c> if not yet connected.
    /// </summary>
    public string? FirmwareVersion => _firmwareVersion;

    /// <summary>
    /// Board version string: "108" on a standard focuser, "208" on a high precision one.
    /// </summary>
    public string? BoardVersion => _boardVersion;

    #region IFocuserDriver

    public bool Absolute => true;

    public int MaxIncrement => 1_000_000;

    public int MaxStep => 1_000_000;

    /// <summary>
    /// The QFOC's counter is SIGNED and non-volatile: it read -559 on connect, ran through zero on a move and kept its
    /// value across a full power-down (bench, 2026-10-22, #1763). So its floor mirrors <see cref="MaxStep"/>: the
    /// counter's range, not the drawtube's travel, which the counter alone cannot tell.
    /// </summary>
    public int MinStep => -1_000_000;

    public bool CanGetStepSize => false;

    public double StepSize => double.NaN;

    public bool TempCompAvailable => false;

    public int BacklashStepsIn => int.TryParse(_device.Query.QueryValue(DeviceQueryKey.FocuserBacklashIn), out var bi) ? bi : -1;

    public int BacklashStepsOut => int.TryParse(_device.Query.QueryValue(DeviceQueryKey.FocuserBacklashOut), out var bo) ? bo : -1;

    public async ValueTask<int> GetPositionAsync(CancellationToken cancellationToken = default)
    {
        if (!Connected || _deviceInfo.Focuser is not { } focuser)
        {
            return FocuserPositions.None;
        }

        var before = Volatile.Read(ref _motion);
        var position = await focuser.ReadPositionAsync(cancellationToken) ?? throw NoValidReply("where it stands");
        Note(before, position);
        return position;
    }

    public async ValueTask<bool> GetIsMovingAsync(CancellationToken cancellationToken = default)
    {
        if (!Connected)
        {
            return false;
        }

        ThrowIfConnectionLost();

        // Never asked to move, or seen to arrive: nothing to ask the device.
        if (Volatile.Read(ref _motion).Target is null)
        {
            return false;
        }

        // The look is what ends a move.
        _ = await GetPositionAsync(cancellationToken);
        return Volatile.Read(ref _motion).Target is not null;
    }

    /// <summary>The external probe's temperature; NaN when none is plugged in.</summary>
    public async ValueTask<double> GetTemperatureAsync(CancellationToken cancellationToken = default)
    {
        if (!Connected || _deviceInfo.Focuser is not { } focuser)
        {
            return double.NaN;
        }

        if (_reading is { } last && (Within(last.At, TelemetryStands) || MovedWithin(Volatile.Read(ref _motion), TelemetryRests)))
        {
            return last.Telemetry.ProbeCelsius;
        }

        var telemetry = await focuser.ReadTelemetryAsync(cancellationToken) ?? throw NoValidReply("its temperature");
        _reading = new Reading(telemetry, TimeProvider.GetTimestamp());
        return telemetry.ProbeCelsius;
    }

    public ValueTask<bool> GetTempCompAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult(false);

    public ValueTask SetTempCompAsync(bool value, CancellationToken cancellationToken = default)
        => throw new QHYDriverException("Temperature compensation is not supported on QFOC");

    public async Task BeginMoveAsync(int position, CancellationToken cancellationToken = default)
    {
        var focuser = OpenFocuser;
        if (!this.IsWithinTravel(position))
        {
            throw new ArgumentOutOfRangeException(nameof(position), position, $"{Name} moves {this.TravelInWords}");
        }

        // Before it is sent: a move whose acknowledgement gets lost may be under way all the same, and only the position can say.
        Volatile.Write(ref _motion, new Motion(position, Volatile.Read(ref _motion).Position, TimeProvider.GetTimestamp()));
        if (!await focuser.MoveToAsync(position, cancellationToken))
        {
            throw NoValidReply($"a move to {position}");
        }
    }

    public async Task BeginHaltAsync(CancellationToken cancellationToken = default)
    {
        if (!await OpenFocuser.HaltAsync(cancellationToken))
        {
            throw NoValidReply("a halt");
        }

        Volatile.Write(ref _motion, new Motion(null, Volatile.Read(ref _motion).Position, TimeProvider.GetTimestamp()));
    }

    #endregion

    /// <summary>
    /// Takes a look at <paramref name="position"/> into account: a move that arrived, goes on or stands still, or a counter that jumped.
    /// Nothing where something newer has replaced <paramref name="before"/>, the state the look was taken in; the next one decides then.
    /// </summary>
    private void Note(Motion before, int position)
    {
        var changed = before.Position is { } last && position != last;
        var stoodStill = before.Target is not null && !changed && !MovedWithin(before, StandsStillAfter);
        var after = before.Target == position ? new Motion(null, position, TimeProvider.GetTimestamp())
            : changed ? before with { Position = position, MovedAt = TimeProvider.GetTimestamp() }
            : stoodStill ? before with { Target = null, Position = position }
            : before with { Position = position };
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _motion, after, before), before))
        {
            return;
        }

        if (before.Target is { } target)
        {
            if (stoodStill && position != target)
            {
                Logger.LogWarning("{Name} stands at {Position} and was sent to {Target}: it has not moved for {Seconds:F0} s, so the move counts as over",
                    Name, position, target, StandsStillAfter.TotalSeconds);
            }
        }
        else if (changed && !MovedWithin(before, StandsStillAfter))
        {
            // The controller keeps its counter without power (#1761), so this is worth a look and not to be put right by a guess.
            Logger.LogWarning("{Name} reads {Position} and read {Last} before, with no move of TianWen's between: was it moved by hand or by another program?",
                Name, position, before.Position);
        }
    }

    private bool MovedWithin(Motion motion, TimeSpan time) => motion.MovedAt is { } movedAt && Within(movedAt, time);

    private bool Within(long since, TimeSpan time) => TimeProvider.GetElapsedTime(since) < time;

    private QfocConnection OpenFocuser => Connected && _deviceInfo.Focuser is { } focuser ? focuser : throw new QHYDriverException($"{Name} is not connected");

    private IOException NoValidReply(string to) => new($"{Name}: no valid reply to {to}");

    #region Connection lifecycle

    protected override async Task<(bool Success, int ConnectionId, QHYFocuserInfo DeviceInfo)> DoConnectDeviceAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (await _device.ConnectSerialDeviceAsync(External, Logger, TimeProvider, QfocConnection.Baud, Encoding.ASCII, cancellationToken) is { IsOpen: true } conn)
            {
                return (true, CONNECTION_ID_EXCLUSIVE, new QHYFocuserInfo(new QfocConnection(conn)));
            }
        }
        catch (Exception ex) when (ex is not SerialPortTakenException)
        {
            Logger.LogError(ex, "Failed to open serial port for QFOC focuser {DeviceId}", _device.DeviceId);
        }

        return (false, CONNECTION_ID_UNKNOWN, default(QHYFocuserInfo));
    }

    protected override async Task<bool> DoDisconnectDeviceAsync(int connectionId, CancellationToken cancellationToken)
    {
        if (_deviceInfo.Focuser is { } focuser)
        {
            await focuser.TryCloseAsync();
        }
        return true;
    }

    /// <inheritdoc/>
    protected override bool TransportIsLost => _deviceInfo.Focuser is not { CanExchange: true };

    protected override async ValueTask<bool> InitDeviceAsync(CancellationToken cancellationToken)
    {
        if (_deviceInfo.Focuser is not { } focuser)
        {
            return false;
        }

        if (await focuser.IdentifyAsync(HandshakeAsks, cancellationToken) is not var (firmware, board))
        {
            throw NoValidReply("the handshake of a QFOC");
        }

        (_firmwareVersion, _boardVersion) = (firmware, board);

        if (!await focuser.SetSpeedAsync(NormalSpeed, cancellationToken))
        {
            Logger.LogWarning("{Name} did not take its normal speed and keeps the one it had", Name);
        }

        var position = await GetPositionAsync(cancellationToken);

        // Not needed to connect: it goes unanswered for a while after a move, and that may have been another program's.
        var telemetry = await focuser.ReadTelemetryAsync(cancellationToken);
        _reading = telemetry is null ? null : new Reading(telemetry, TimeProvider.GetTimestamp());

        Logger.LogInformation("QFOC connected: firmware={FirmwareVersion}, board={BoardVersion}, position={Position}, probe={Probe} °C, supply={Supply} V",
            firmware, board, position, telemetry?.ProbeCelsius, telemetry?.SupplyVolts);

        return true;
    }

    #endregion
}

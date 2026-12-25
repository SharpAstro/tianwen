using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;

namespace TianWen.Lib.Devices.Gemini;

/// <summary>
/// Native (ASCOM-free) driver for the Gemini Focuser Pro, a serial absolute focuser built on a
/// <c>myFocuserPro2</c> Arduino controller. Drives the <see cref="GeminiFocuserProtocol"/> <c>:NN#</c> wire
/// codec over an <see cref="ISerialConnection"/> and maps it to <see cref="IFocuserDriver"/>. Works on any
/// platform with a COM port (no ASCOM Platform required).
/// </summary>
internal sealed class GeminiFocuserDriver(GeminiFocuserDevice device, IServiceProvider serviceProvider) : IFocuserDriver
{
    // The Arduino resets when the port opens (DTR auto-reset) and ignores input for ~2s while it boots; the
    // vendor ASCOM driver hard-sleeps on connect. We sleep through the boot before the first handshake so
    // early writes aren't dropped and their late replies can't desync later reads. Reconnect goes through the
    // liveness path (already-open conn), not here, so this cost is paid only on a genuine cold open.
    private static readonly TimeSpan BootDelay = TimeSpan.FromMilliseconds(2200);
    private const int HandshakeAttempts = 3;
    /// <summary>How long one handshake attempt waits for the device, on the injected clock; a test sets it far past every other timer.</summary>
    internal TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan HandshakeRetryInterval = TimeSpan.FromMilliseconds(400);

    private volatile ISerialConnection? _conn;
    private volatile bool _connected;

    // Immutable-ish capabilities cached at connect (a COM round-trip per read would be another place a
    // stalled controller could throw on the hot path).
    private int _maxStep = int.MaxValue;
    private double _stepSize = double.NaN;
    private bool _tempCompAvailable;

    public bool Absolute => true;

    public int MaxStep => _maxStep;

    // A myFocuserPro2 accepts an absolute move anywhere in [0, MaxStep], so the largest single increment is
    // the full travel: the vendor driver reports MaxStep for MaxIncrement too.
    public int MaxIncrement => _maxStep;

    public bool CanGetStepSize => !double.IsNaN(_stepSize);

    public double StepSize => _stepSize;

    public bool TempCompAvailable => _tempCompAvailable;

    // Unknown/unmeasured: TianWen's own backlash auto-tuning owns these (mirrors the ZWO/ASCOM native paths).
    public int BacklashStepsIn => -1;

    public int BacklashStepsOut => -1;

    // Not connected reads as no position and not moving, as on every driver. Connected with no valid reply is
    // a FAULT and throws IOException, which the session's resilience layer retries and counts: the sentinel it
    // used to return was taken as a value, so a move-wait read "not moving" and stopped polling while the
    // focuser travelled on (#781).
    public async ValueTask<int> GetPositionAsync(CancellationToken cancellationToken = default)
        => ConnectionToAsk() is not { } conn
            ? int.MinValue
            : await GeminiFocuserProtocol.GetPositionAsync(conn, cancellationToken).ConfigureAwait(false) ?? throw NoValidReply(":00#");

    public async ValueTask<bool> GetIsMovingAsync(CancellationToken cancellationToken = default)
        => ConnectionToAsk() is { } conn
            && (await GeminiFocuserProtocol.GetIsMovingAsync(conn, cancellationToken).ConfigureAwait(false) ?? throw NoValidReply(":01#"));

    // The open connection, or null while the focuser is not connected. Connected without one, it is gone, a fault like any other missing reply.
    private ISerialConnection? ConnectionToAsk()
        => _conn is { IsOpen: true } conn ? conn : _connected ? throw new IOException($"The connection to {device.DisplayName} is gone") : null;

    private IOException NoValidReply(string command) => new($"{device.DisplayName}: no valid reply to {command}");

    // No probe reads as NaN. The firmware looks for its DS18B20 once, at boot, and with none found ':06#'
    // still answers, with a placeholder a reader cannot tell from a room temperature: 20.00 C on stock
    // myFocuserPro2, 18.00 on the Gemini build. ':25#' (temp comp available) is what says a probe was
    // found, on both firmwares, as is the dedicated ':83#' (measured on two units, 2026-09-25, #654).
    public ValueTask<double> GetTemperatureAsync(CancellationToken cancellationToken = default)
        => _conn is { IsOpen: true } conn && _tempCompAvailable
            ? GeminiFocuserProtocol.GetTemperatureAsync(conn, cancellationToken)
            : ValueTask.FromResult(double.NaN);

    public ValueTask<bool> GetTempCompAsync(CancellationToken cancellationToken = default)
        => _conn is { IsOpen: true } conn && _tempCompAvailable
            ? GeminiFocuserProtocol.GetTempCompAsync(conn, cancellationToken)
            : ValueTask.FromResult(false);

    public async ValueTask SetTempCompAsync(bool value, CancellationToken cancellationToken = default)
    {
        if (_conn is { IsOpen: true } conn && _tempCompAvailable)
        {
            await GeminiFocuserProtocol.SetTempCompAsync(conn, value, TimeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task BeginMoveAsync(int position, CancellationToken cancellationToken = default)
    {
        if (ConnectionToAsk() is not { } conn)
        {
            throw new InvalidOperationException($"{device.DisplayName} is not connected");
        }

        if (position is < 0 || position > _maxStep)
        {
            throw new ArgumentOutOfRangeException(nameof(position), position, $"Absolute position must be between 0 and {_maxStep}");
        }

        await GeminiFocuserProtocol.MoveAsync(conn, position, cancellationToken).ConfigureAwait(false);
    }

    public async Task BeginHaltAsync(CancellationToken cancellationToken = default)
    {
        if (ConnectionToAsk() is { } conn)
        {
            await GeminiFocuserProtocol.HaltAsync(conn, cancellationToken).ConfigureAwait(false);
        }
    }

    public string Name => device.DisplayName;

    public string? Description => "Gemini Focuser Pro serial focuser";

    public string? DriverInfo => Description;

    public string? DriverVersion => typeof(IDeviceDriver).Assembly.GetName().Version?.ToString() ?? "1.0";

    public bool Connected => _connected;

    /// <inheritdoc/>
    public bool ConnectionLost => _connected && _conn is not { CanExchange: true };

    public DeviceType DriverType => DeviceType.Focuser;

    public IExternal External { get; } = serviceProvider.GetRequiredService<IExternal>();

    public ILogger Logger { get; } = serviceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(GeminiFocuserDriver));

    public ITimeProvider TimeProvider { get; } = serviceProvider.GetRequiredService<ITimeProvider>();

    public async ValueTask ConnectAsync(CancellationToken cancellationToken = default)
    {
        // SerialPort.IsOpen only records that Open() succeeded; a dead USB bridge (unplugged CH34x,
        // re-enumerated port) keeps reporting IsOpen until an actual read/write fails. Re-verify with the
        // cheap :02# handshake so a reconnect (e.g. ResilientCall's fault callback) rebuilds the connection
        // instead of no-opping against a dead handle. TryClose evicts it from IExternal's per-address cache.
        // One that is known to be gone is not asked first.
        if (_conn is { } existing)
        {
            if (existing.CanExchange)
            {
                string? identity = null;
                try
                {
                    identity = await GeminiFocuserProtocol.IdentifyAsync(existing, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.LogWarning(ex, "Gemini Focuser {DeviceId}: liveness handshake threw on a nominally open connection.", device.DeviceId);
                }

                if (identity == GeminiFocuserProtocol.PresentReply)
                {
                    _connected = true;
                    return;
                }

                Logger.LogWarning("Gemini Focuser {DeviceId}: open connection did not answer the handshake; rebuilding the connection.", device.DeviceId);
            }

            await existing.TryCloseAsync().ConfigureAwait(false);
            _conn = null;
        }

        if (await device.ConnectSerialDeviceAsync(External, Logger, TimeProvider, GeminiFocuserProtocol.Baud, Encoding.ASCII, cancellationToken).ConfigureAwait(false)
            is not { IsOpen: true } conn)
        {
            throw new InvalidOperationException($"Could not open serial port for {device.DisplayName}");
        }

        try
        {
            // Sleep through the controller's power-on-reset boot before the first handshake (see BootDelay).
            await TimeProvider.SleepAsync(BootDelay, cancellationToken).ConfigureAwait(false);

            // Booted now: a couple of clean handshake attempts. Retry only on NO answer.
            string? identity = null;
            for (var attempt = 0; attempt < HandshakeAttempts; attempt++)
            {
                // The attempt's deadline is built on the injected clock, so a fake clock ends it when advanced past it.
                using var attemptDeadline = TimeProvider.CancelAfter(HandshakeTimeout);
                using (var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, attemptDeadline.Token))
                {
                    try
                    {
                        identity = await GeminiFocuserProtocol.IdentifyAsync(conn, attemptCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        identity = null;
                    }
                }

                if (identity is not null)
                {
                    break;
                }

                await TimeProvider.SleepAsync(HandshakeRetryInterval, cancellationToken).ConfigureAwait(false);
            }

            if (identity != GeminiFocuserProtocol.PresentReply)
            {
                throw new InvalidOperationException($"Device on {device.DeviceId} is not a Gemini Focuser (handshake: '{identity ?? "<none>"}')");
            }

            var firmware = await GeminiFocuserProtocol.GetFirmwareAsync(conn, cancellationToken).ConfigureAwait(false);
            if (firmware is { } fw)
            {
                Logger.LogInformation("Gemini Focuser {DeviceId}: firmware '{Name}' version {Version}.", device.DeviceId, fw.Name, fw.Version?.ToString() ?? "?");
            }

            // Cache the immutable-ish capabilities once (see field comment).
            if (await GeminiFocuserProtocol.GetMaxStepAsync(conn, cancellationToken).ConfigureAwait(false) is { } maxStep)
            {
                _maxStep = maxStep;
            }
            else
            {
                Logger.LogWarning("Gemini Focuser {DeviceId}: MaxStep query returned no value; defaulting to {Default}.", device.DeviceId, _maxStep);
            }

            _stepSize = await GeminiFocuserProtocol.GetStepSizeAsync(conn, cancellationToken).ConfigureAwait(false) is { } stepSize && stepSize > 0
                ? stepSize
                : double.NaN;

            _tempCompAvailable = await GeminiFocuserProtocol.GetTempCompAvailableAsync(conn, cancellationToken).ConfigureAwait(false);
            if (!_tempCompAvailable)
            {
                Logger.LogInformation("Gemini Focuser {DeviceId}: no temperature probe found at boot; temperature reads as unavailable.", device.DeviceId);
            }
        }
        catch
        {
            await conn.TryCloseAsync().ConfigureAwait(false);
            throw;
        }

        _conn = conn;
        _connected = true;
    }

    public async ValueTask DisconnectAsync(CancellationToken cancellationToken = default)
    {
        var conn = _conn;
        _conn = null;
        if (conn is not null)
        {
            await conn.TryCloseAsync().ConfigureAwait(false);
        }
        _connected = false;
    }

    // A synchronous Dispose cannot await the close: it starts it, and DisposeAsync is the path that waits.
    public void Dispose() => _conn?.CloseInBackground(Logger);

    public ValueTask DisposeAsync() => DisconnectAsync();
}

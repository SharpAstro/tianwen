using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Devices;

internal abstract class DeviceDriverBase<TDevice, TDeviceInfo>(TDevice device, IServiceProvider serviceProvider) : IDeviceDriver
    where TDevice : DeviceBase
    where TDeviceInfo : struct
{
    protected readonly TDevice _device = device;

    /// <summary>
    /// The device info as one open of the device: the struct a connect or a reopen found, held in a heap cell that is
    /// replaced whole, never written in place (#1598).
    /// </summary>
    /// <remarks>
    /// The value field is mutable on purpose: the vendor structs write their own state in place (QHYCCD's
    /// <c>QHYCCD_CAMERA_INFO</c> its handle at <c>Open</c> and <c>Close</c>, Player One's <c>POACameraProperties</c> its
    /// <c>_readDirectly</c> and <c>_exposureStartTicks</c> at an exposure start), and those writes land on the published cell.
    /// What is never written in place is the cell's own value being REPLACED: a recovery builds a new cell and swaps it in
    /// with one reference write (<see cref="PublishDeviceInfo"/>), so a reader holding the cell sees one whole open.
    /// Internal rather than private so a test can hold the cell a reader had before a recovery.
    /// </remarks>
    internal sealed class DeviceInfoCell(TDeviceInfo value)
    {
        public TDeviceInfo Value = value;
    }

    private DeviceInfoCell _deviceInfoCell = new(default);

    /// <summary>The cell the driver publishes now; a reader that holds it keeps one whole open whatever is published after.</summary>
    internal DeviceInfoCell PublishedDeviceInfoCell => Volatile.Read(ref _deviceInfoCell);

    /// <summary>
    /// The device info of the open the driver publishes now, as a reference into the published cell. The name stays
    /// <c>_deviceInfo</c> so every call site, and the rule that every SDK call through it goes inside
    /// <c>EnterSdk()</c>, read as they did when this was a field.
    /// </summary>
    /// <remarks>
    /// <para>Ref, never <c>ref readonly</c> and never a copy: the QHY and Player One structs mutate themselves, and a copy
    /// or a readonly ref would drop those writes silently.</para>
    /// <para>Never assigned through: <c>_deviceInfo = x</c> compiles and writes the struct into the published cell in
    /// place, which is the torn publication this exists to prevent. Publish with <see cref="PublishDeviceInfo"/>. A method
    /// that needs several reads to agree takes <c>ref var info = ref _deviceInfo;</c> once, so a publish between two
    /// reads cannot hand it two opens.</para>
    /// </remarks>
    protected ref TDeviceInfo _deviceInfo => ref Volatile.Read(ref _deviceInfoCell).Value;

    /// <summary>
    /// Publishes <paramref name="deviceInfo"/> as a new cell by one reference write: the one way the device info found by
    /// a connect, a reopen or a reset replaces the last open's.
    /// </summary>
    protected void PublishDeviceInfo(in TDeviceInfo deviceInfo) => Volatile.Write(ref _deviceInfoCell, new DeviceInfoCell(deviceInfo));

    public virtual string Name => _device.DisplayName;

    public abstract string? DriverInfo { get; }

    public abstract string? Description { get; }

    public virtual string? DriverVersion { get; } = typeof(IDeviceDriver).Assembly.GetName().Version?.ToString() ?? "0.0.1";

    public virtual DeviceType DriverType => _device.DeviceType;

    public IExternal External { get; } = serviceProvider.GetRequiredService<IExternal>();

    public ILogger Logger { get; } = serviceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(device.GetType().Name);

    public ITimeProvider TimeProvider { get; } = serviceProvider.GetRequiredService<ITimeProvider>();

    // CONNECTION_ID_UNKNOWN while nothing is open: 0 is a real id to an SDK that numbers its devices from 0.
    private int _connectionId = CONNECTION_ID_UNKNOWN;

    protected int ConnectionId => _connectionId;

    internal const int CONNECTION_ID_EXCLUSIVE = -100;
    internal const int CONNECTION_ID_UNKNOWN   = -200;

    const int CONNECTED = 1;
    const int CONNECTING = 2;
    const int DISCONNECTING = 9;
    const int DISCONNECTED = 10;
    const int CONNECTION_FAILURE = 99;

    private int _connectionState = DISCONNECTED;
    private bool disposedValue;

    // One connect or disconnect at a time (#806): an async transition awaits I/O, so a compare-and-swap on the
    // state cannot hold the second caller back while the first opens the port. Never disposed: a SemaphoreSlim
    // allocates a wait handle only when AvailableWaitHandle is read, which nothing here does.
    private readonly SemaphoreSlim _transition = new SemaphoreSlim(1, 1);

    public bool Connected => Volatile.Read(ref _connectionState) == CONNECTED;

    // Set by a call whose failure shows it (NoteConnectionLost), and by a reopen that has not succeeded. Cleared once the device is open again.
    private bool _connectionLost;

    /// <inheritdoc/>
    public bool ConnectionLost => Connected && (Volatile.Read(ref _connectionLost) || TransportIsLost);

    /// <summary>Whether the connection itself says that it is gone, for a driver that holds one that can (<see cref="Connections.ISerialConnection.IsLost"/>).</summary>
    protected virtual bool TransportIsLost => false;

    /// <summary>
    /// For a driver whose SDK or server says it in the answer to a call: the device was removed, or does not know this connection any more. The next
    /// connect opens it again. Never for a call that got no answer, which says nothing about the connection.
    /// </summary>
    /// <param name="reason">What the SDK or the server said.</param>
    protected void NoteConnectionLost(string reason)
    {
        if (Connected && !Interlocked.Exchange(ref _connectionLost, true))
        {
            Logger.LogWarning("{DeviceId} ({DisplayName}): its connection is gone, {Reason}", _device.DeviceId, _device.DisplayName, reason);
        }
    }

    /// <summary>
    /// For a driver about to answer for its device, from memory or with a neutral value: fails instead while the connection is gone, since a run would
    /// take the answer for the device's own.
    /// </summary>
    /// <exception cref="IOException">The connection is gone.</exception>
    protected void ThrowIfConnectionLost()
    {
        if (ConnectionLost)
        {
            throw ConnectionGone();
        }
    }

    /// <summary>What <see cref="ThrowIfConnectionLost"/> throws, for a call that answers with a task that failed.</summary>
    protected IOException ConnectionGone() => new($"The connection to {_device.DisplayName} is gone");

    /// <summary>
    /// True while a connect opens a device again whose connection was lost, for an initialisation that has to tell the two apart: what a first connect
    /// sets up from nothing may be what the user of the driver has set since.
    /// </summary>
    protected bool IsReopening { get; private set; }

    /// <summary>
    /// Opens the transport and initialises the device. A connect that fails, whether the transport would not open or the
    /// initialisation refused or threw, closes what it opened and throws, leaving the driver not connected, so the next
    /// connect runs the whole of it again rather than reading as a success (#806).
    /// </summary>
    /// <remarks>
    /// A connected driver whose connection is lost is opened again the same way, and stays <see cref="Connected"/> all the while, also when that fails: it goes on
    /// failing what it is asked, and the next connect tries again. Not connected, it would answer with neutral values instead, which a run
    /// takes for the device's.
    /// </remarks>
    public async ValueTask ConnectAsync(CancellationToken cancellationToken = default)
    {
        await _transition.WaitAsync(cancellationToken);
        try
        {
            var reopening = Volatile.Read(ref _connectionState) == CONNECTED;
            if (reopening && !ConnectionLost)
            {
                return;
            }

            // Lost until it is open again, whatever a connection that is closed by then says of itself.
            Volatile.Write(ref _connectionLost, reopening);
            IsReopening = reopening;
            var stateOnFailure = reopening ? CONNECTED : CONNECTION_FAILURE;

            // A disconnect that failed left its transport open: closed first, or this would open a second one. So is a lost connection: an SDK hands out
            // one handle per device and an open port is handed out again, so opened beside the dead one, the device would be reached through that.
            if (Volatile.Read(ref _connectionId) is var stale and not CONNECTION_ID_UNKNOWN)
            {
                await ReleaseFailedConnectionAsync(stale);
            }

            if (!reopening)
            {
                Volatile.Write(ref _connectionState, CONNECTING);
            }

            bool connectSuccess;
            int connectionId;
            try
            {
                TDeviceInfo connectedInfo;
                (connectSuccess, connectionId, connectedInfo) = await DoConnectDeviceAsync(cancellationToken);
                if (connectSuccess || !reopening)
                {
                    PublishDeviceInfo(connectedInfo);
                }
                // else: the closed connection stays published. With none at all, the driver would answer as one that was never connected.
            }
            catch
            {
                Volatile.Write(ref _connectionState, stateOnFailure);
                throw;
            }

            if (!connectSuccess)
            {
                Volatile.Write(ref _connectionState, stateOnFailure);
                throw ConnectFailure();
            }

            // CONNECTED while it initialises, since an initialisation talks to the device through the driver's own
            // members, and they may ask whether it is connected; the connection id is the one it was opened with.
            Volatile.Write(ref _connectionId, connectionId);
            Volatile.Write(ref _connectionLost, false);
            OnDeviceInfoPublished();
            Volatile.Write(ref _connectionState, CONNECTED);

            Exception? initFailure = null;
            bool initSuccess;
            try
            {
                initSuccess = await InitDeviceAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                initSuccess = false;
                initFailure = ex;
            }

            if (!initSuccess)
            {
                // A device that would not initialise is not connected, and the transport it was reached through goes
                // back: left open, a retry found the driver CONNECTED and skipped init, and its disconnect was handed
                // no connection id to close.
                Volatile.Write(ref _connectionLost, reopening);
                Volatile.Write(ref _connectionState, stateOnFailure);
                await ReleaseFailedConnectionAsync(connectionId);

                // The driver's own reason in the message, not only the inner exception: a job's Error and the GUI show
                // ex.Message alone.
                throw new InvalidOperationException(
                    $"Failed to initialise device {_device.DeviceId} ({_device.DisplayName}): {initFailure?.Message ?? "the device refused its initialisation"}",
                    initFailure);
            }
        }
        finally
        {
            IsReopening = false;
            _transition.Release();
        }
    }

    /// <summary>What a connect that could not open the device throws. The reason goes into the message too: a job's Error and the GUI show that alone.</summary>
    protected InvalidOperationException ConnectFailure(Exception? reason = null)
        => new($"Could not connect to device {_device.DeviceId} ({_device.DisplayName}){(reason is null ? "" : $": {reason.Message}")}", reason);

    /// <summary>
    /// Closes the transport. A driver with nothing open (it never connected, it was disconnected already, or a connect
    /// failed and released what it opened) has nothing to close, and this returns.
    /// </summary>
    public async ValueTask DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await _transition.WaitAsync(cancellationToken);
        try
        {
            // Nothing open: never connected, disconnected already, or a connect that failed and released what it opened.
            // A DISCONNECT that failed keeps its connection id, and is tried again.
            var state = Volatile.Read(ref _connectionState);
            if (state != CONNECTED && (state != CONNECTION_FAILURE || Volatile.Read(ref _connectionId) == CONNECTION_ID_UNKNOWN))
            {
                Volatile.Write(ref _connectionState, DISCONNECTED);
                return;
            }

            // A lost connection has no device behind it to disconnect. What is left of it is given back as far as it goes, or it could never be let go of.
            if (ConnectionLost)
            {
                Volatile.Write(ref _connectionState, DISCONNECTING);
                if (Volatile.Read(ref _connectionId) is var lost and not CONNECTION_ID_UNKNOWN)
                {
                    await ReleaseFailedConnectionAsync(lost);
                }

                Volatile.Write(ref _connectionState, DISCONNECTED);
                return;
            }

            Volatile.Write(ref _connectionState, DISCONNECTING);
            bool disconnectSuccess;
            try
            {
                disconnectSuccess = await DoDisconnectDeviceAsync(Volatile.Read(ref _connectionId), cancellationToken);
            }
            catch
            {
                Volatile.Write(ref _connectionState, CONNECTION_FAILURE);
                throw;
            }

            if (!disconnectSuccess)
            {
                Volatile.Write(ref _connectionState, CONNECTION_FAILURE);
                throw new InvalidOperationException($"Could not disconnect device {_device.DeviceId} ({_device.DisplayName})");
            }

            Volatile.Write(ref _connectionId, CONNECTION_ID_UNKNOWN);
            Volatile.Write(ref _connectionState, DISCONNECTED);
        }
        finally
        {
            _transition.Release();
        }
    }

    private async ValueTask ReleaseFailedConnectionAsync(int connectionId)
    {
        try
        {
            // Not the caller's token: a connect cancelled during its initialisation must still close what it opened.
            if (!await DoDisconnectDeviceAsync(connectionId, CancellationToken.None))
            {
                Logger.LogWarning("Could not close {DeviceId} ({DisplayName}) after a failed connect or disconnect, or a lost connection", _device.DeviceId, _device.DisplayName);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not close {DeviceId} ({DisplayName}) after a failed connect or disconnect, or a lost connection: {ErrorMessage}", _device.DeviceId, _device.DisplayName, ex.Message);
        }
        finally
        {
            Volatile.Write(ref _connectionId, CONNECTION_ID_UNKNOWN);
        }
    }

    /// <summary>
    /// Called once an opened device's info is published (<see cref="PublishDeviceInfo"/>) and before it is initialised, for a driver that keeps calls out
    /// until then: other callers go on asking a device that is opened again, and must not reach the connection before it.
    /// </summary>
    protected virtual void OnDeviceInfoPublished()
    {
    }

    /// <summary>
    /// Called after a connect is successful, but before the events are issued. Called once per open: again when a lost connection is opened again
    /// (<see cref="IsReopening"/>).
    /// </summary>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    protected virtual ValueTask<bool> InitDeviceAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);

    protected abstract Task<(bool Success, int ConnectionId, TDeviceInfo DeviceInfo)> DoConnectDeviceAsync(CancellationToken cancellationToken);

    protected abstract Task<bool> DoDisconnectDeviceAsync(int connectionId, CancellationToken cancellationToken);

    protected virtual ValueTask DisposeAsyncCore() => DisconnectAsync();

    protected virtual void DisposeUnmanaged()
    {
        // empty
    }

    public async ValueTask DisposeAsync()
    {
        // Perform async cleanup.
        await DisposeAsyncCore();

        // Dispose of unmanaged resources.
        Dispose(false);

        // Suppress finalization.
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposedValue)
        {
            if (!disposing)
            {
                DisposeUnmanaged();
            }

            disposedValue = true;
        }
    }

    ~DeviceDriverBase()
    {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: false);
    }

    public void Dispose()
    {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}

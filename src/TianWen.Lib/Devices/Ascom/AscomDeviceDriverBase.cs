using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices.Ascom.ComInterop;

namespace TianWen.Lib.Devices.Ascom;

[SupportedOSPlatform("windows")]
internal abstract class AscomDeviceDriverBase(AscomDevice device, IServiceProvider serviceProvider)
    : DeviceDriverBase<AscomDevice, AscomDeviceInfo>(device, serviceProvider), IDeviceDriver
{
    // ASCOM Platform 7 introduced the Connect() / Disconnect() methods and Connecting
    // property; Platform 6 drivers (GS Server, many OnStep ASCOM forks) only expose
    // the legacy `Connected = bool` property setter, which blocks until the handshake
    // completes. COMException(DISP_E_UNKNOWNNAME, 0x80020006) from GetDispId signals
    // "this driver doesn't expose that name": we treat that as "Platform 6 driver"
    // and fall back.
    private const int DISP_E_UNKNOWNNAME = unchecked((int)0x80020006);

    // The other three ways a driver says it has no such member: nothing to read behind the name, ASCOM's own code
    // (ASCOM.ErrorCodes.NotImplemented), and .NET's NotImplementedException.
    private const int DISP_E_MEMBERNOTFOUND = unchecked((int)0x80020003);
    private const int ASCOM_NOT_IMPLEMENTED = unchecked((int)0x80040400);
    private const int E_NOTIMPL = unchecked((int)0x80004001);

    // What COM says of an object whose program has ended.
    private const int RPC_E_SERVER_DIED = unchecked((int)0x80010007);
    private const int RPC_E_SERVER_DIED_DNE = unchecked((int)0x80010012);
    private const int RPC_E_DISCONNECTED = unchecked((int)0x80010108);
    private const int CO_E_OBJNOTCONNECTED = unchecked((int)0x800401FD);
    private const int RPC_S_SERVER_UNAVAILABLE = unchecked((int)0x800706BA);
    private const int RPC_S_CALL_FAILED = unchecked((int)0x800706BE);
    private const int RPC_S_CALL_FAILED_DNE = unchecked((int)0x800706BF);

    // serviceProvider is the base primary-ctor parameter (in scope for field initializers); the factory
    // resolves an ILoggerFactory from it to log the in-proc-vs-out-of-process routing decision.
    protected readonly AscomDispatchDevice _dispatchDevice = new(device.DeviceId, serviceProvider);

    // The program behind the COM object has ended: the next connect makes the object anew, which starts it again.
    private bool _programEnded;

    public override string Name => SafeGet(() => _dispatchDevice.Name, _device.DisplayName);

    public override string? Description => SafeGet(() => _dispatchDevice.Description, null);

    public override string? DriverInfo => SafeGet(() => _dispatchDevice.DriverInfo, null);

    public override string? DriverVersion => SafeGet(() => _dispatchDevice.DriverVersion, null);

    // ASCOM drivers routinely throw COMException for unimplemented members, partially-connected
    // hubs, or transient hardware faults. Any such exception escaping to AOT's unhandled-exception
    // handler fail-fasts the process (STATUS_STACK_BUFFER_OVERRUN 0xc0000409). Every COM property/
    // method call in a driver subclass goes through one of these helpers.
    protected T SafeGet<T>(Func<T> read, T fallback, [CallerMemberName] string? member = null)
    {
        try
        {
            return read();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "ASCOM {DeviceId} {Member} threw {Type}: {Msg}",
                _device.DeviceId, member, ex.GetType().Name, ex.Message);
            AskWhetherStillConnected(ex);
            return fallback;
        }
    }

    protected void SafeDo(Action op, [CallerMemberName] string? member = null)
    {
        try
        {
            op();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "ASCOM {DeviceId} {Member} threw {Type}: {Msg}",
                _device.DeviceId, member, ex.GetType().Name, ex.Message);
            AskWhetherStillConnected(ex);
        }
    }

    // Async-facing COM invoke: never throws sync; faults the returned task on COM failure so
    // `await` sees the error (but the call-site expression, e.g. `return SafeTask(...)`, 
    // can't escape with an unhandled sync throw out of a Task-returning method).
    protected Task SafeTask(Action op, [CallerMemberName] string? member = null)
    {
        try
        {
            op();
            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "ASCOM {DeviceId} {Member} threw {Type}: {Msg}",
                _device.DeviceId, member, ex.GetType().Name, ex.Message);
            AskWhetherStillConnected(ex);
            return Task.FromException(ex);
        }
    }

    protected ValueTask SafeValueTask(Action op, [CallerMemberName] string? member = null)
    {
        try
        {
            op();
            return ValueTask.CompletedTask;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "ASCOM {DeviceId} {Member} threw {Type}: {Msg}",
                _device.DeviceId, member, ex.GetType().Name, ex.Message);
            AskWhetherStillConnected(ex);
            return ValueTask.FromException(ex);
        }
    }

    /// <summary>
    /// A read whose failure is told, where <see cref="SafeGet{T}"/> puts a value in its place: the returned task faults with an
    /// <see cref="IOException"/>, so that a resilient call tries again (<c>docs/architecture/driver-resilience.md</c>). Logging it is the caller's.
    /// </summary>
    /// <param name="read">Asks the connected device.</param>
    /// <param name="what">What is read, as a noun: "position", "park state".</param>
    /// <param name="whereMissing">The value of a driver that says it has no such member, one written before the member was in the interface or one that does
    /// not keep to the contract. That is an answer, and the same as before the device is connected: "not parked", no position.</param>
    protected ValueTask<T> ReadOrFaultAsync<T>(Func<T> read, string what, T whereMissing)
    {
        try
        {
            return ValueTask.FromResult(read());
        }
        catch (Exception ex) when (SaysItHasNoSuchMember(ex))
        {
            return ValueTask.FromResult(whereMissing);
        }
        catch (Exception ex)
        {
            AskWhetherStillConnected(ex);
            return ValueTask.FromException<T>(new IOException($"Could not read the {what} of {_device.DisplayName}: {ex.Message}", ex));
        }
    }

    private static bool SaysItHasNoSuchMember(Exception ex)
        => ex.HResult is DISP_E_UNKNOWNNAME or DISP_E_MEMBERNOTFOUND or ASCOM_NOT_IMPLEMENTED or E_NOTIMPL;

    // A helper process of ours that ended breaks its pipe, which is no error of COM's.
    private bool SaysItsProgramEnded(Exception ex)
        => ex is IOException ? _dispatchDevice.IsHosted
        : ex.HResult is RPC_E_SERVER_DIED or RPC_E_SERVER_DIED_DNE or RPC_E_DISCONNECTED or CO_E_OBJNOTCONNECTED
            or RPC_S_SERVER_UNAVAILABLE or RPC_S_CALL_FAILED or RPC_S_CALL_FAILED_DNE;

    /// <summary>
    /// Asks the driver, after a call that failed, whether it is connected at all. That tells a connection that is gone, for the next connect to open again
    /// (<see cref="IDeviceDriver.ConnectionLost"/>), from a call that was refused or lost: the codes a driver gives for either are its own.
    /// </summary>
    private void AskWhetherStillConnected(Exception failure)
    {
        if (!Connected || ConnectionLost || SaysItHasNoSuchMember(failure))
        {
            return;
        }

        try
        {
            if (!_dispatchDevice.Connected)
            {
                NoteConnectionLost("its driver says that it is not connected");
            }
        }
        catch (Exception ex) when (SaysItsProgramEnded(ex))
        {
            Volatile.Write(ref _programEnded, true);
            NoteConnectionLost($"the program of its driver has ended ({ex.Message})");
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "ASCOM {DeviceId} did not say whether it is connected: {Msg}", _device.DeviceId, ex.Message);
        }
    }

    /// <summary>
    /// Whether the driver answers for a member the ASCOM contract lets it do without, asked once, at the connect. One without it throws on every read, so
    /// what gave no answer here keeps its neutral value and is not asked again until the next connect (#1901).
    /// </summary>
    protected bool Answers<T>(Func<T> read, string what)
    {
        try
        {
            _ = read();
            return true;
        }
        catch (Exception ex)
        {
            Logger.Log(SaysItHasNoSuchMember(ex) ? LogLevel.Debug : LogLevel.Warning, "{Device} gives no {What}, so it is not asked for it while it is connected: {Reason}",
                _device.DisplayName, what, ex.Message);
            return false;
        }
    }

    protected override async Task<(bool Success, int ConnectionId, AscomDeviceInfo DeviceInfo)> DoConnectDeviceAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (Volatile.Read(ref _programEnded))
            {
                _dispatchDevice.Renew();
                Volatile.Write(ref _programEnded, false);
            }

            var usedLegacyConnect = TryPlatform7Connect() is false;
            if (usedLegacyConnect)
            {
                _dispatchDevice.Connected = true;
            }
            else
            {
                await PollWhileConnectingAsync(cancellationToken);
            }

            var success = _dispatchDevice.Connected;
            return (success, success ? CONNECTION_ID_EXCLUSIVE : CONNECTION_ID_UNKNOWN, new AscomDeviceInfo());
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            Logger.LogError(e, "Failed to connect to ASCOM device {DeviceId} ({DisplayName}): {ErrorMessage}", _device.DeviceId, _device.DisplayName, e.Message);
            throw ConnectFailure(e);
        }
    }

    protected override async Task<bool> DoDisconnectDeviceAsync(int connectionId, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _programEnded))
        {
            return true;
        }

        try
        {
            var usedLegacyDisconnect = TryPlatform7Disconnect() is false;
            if (usedLegacyDisconnect)
            {
                _dispatchDevice.Connected = false;
            }
            else
            {
                await PollWhileConnectingAsync(cancellationToken);
            }

            return !_dispatchDevice.Connected;
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Failed to disconnect from ASCOM device {DeviceId} ({DisplayName}): {ErrorMessage}", _device.DeviceId, _device.DisplayName, e.Message);
            return false;
        }
    }

    /// <summary>
    /// Returns true if the driver's <c>Connect()</c> method was invoked successfully,
    /// false if the method is missing (Platform 6 driver). Any other error propagates.
    /// </summary>
    private bool TryPlatform7Connect()
    {
        try
        {
            _dispatchDevice.Connect();
            return true;
        }
        catch (COMException ex) when (ex.HResult == DISP_E_UNKNOWNNAME)
        {
            Logger.LogDebug("ASCOM driver {DeviceId} has no Connect() method, falling back to Platform 6 `Connected = true`.", _device.DeviceId);
            return false;
        }
    }

    private bool TryPlatform7Disconnect()
    {
        try
        {
            _dispatchDevice.Disconnect();
            return true;
        }
        catch (COMException ex) when (ex.HResult == DISP_E_UNKNOWNNAME)
        {
            Logger.LogDebug("ASCOM driver {DeviceId} has no Disconnect() method, falling back to Platform 6 `Connected = false`.", _device.DeviceId);
            return false;
        }
    }

    /// <summary>
    /// Platform 7 <c>Connecting</c> polling. Platform 6 drivers don't expose
    /// <c>Connecting</c>; treat DISP_E_UNKNOWNNAME as "handshake was synchronous, done."
    /// </summary>
    private async Task PollWhileConnectingAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            bool stillConnecting;
            try
            {
                stillConnecting = _dispatchDevice.Connecting;
            }
            catch (COMException ex) when (ex.HResult == DISP_E_UNKNOWNNAME)
            {
                return;
            }

            if (!stillConnecting) return;
            await TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
        }
    }

    protected override void DisposeUnmanaged()
    {
        // Null-safe: the field initializer `= new(device.DeviceId)` can throw (e.g.
        // CoCreateInstance fails with CLASS_NOT_REGISTERED for a 32-bit-only ProgID
        // in a 64-bit process). The object is then partially-constructed, becomes
        // eligible for finalization, and the GC calls DisposeUnmanaged on a still-
        // null `_dispatchDevice`. Guarding here keeps the finalizer safe so the
        // original construction exception (already logged upstream) is the only
        // thing that surfaces to the user.
        _dispatchDevice?.Dispose();
        base.DisposeUnmanaged();
    }
}

internal record struct AscomDeviceInfo();

using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Devices.Alpaca;


internal record struct AlpacaDeviceInfo();

/// <summary>
/// Base driver class for ASCOM Alpaca devices. Connects/disconnects via the Alpaca REST API
/// and provides convenience methods for property access and method invocation.
/// </summary>
internal abstract class AlpacaDeviceDriverBase(AlpacaDevice device, IServiceProvider serviceProvider)
    : DeviceDriverBase<AlpacaDevice, AlpacaDeviceInfo>(device, serviceProvider), IDeviceDriver
{
    protected AlpacaClient Client => _device.Client ?? throw new InvalidOperationException("AlpacaClient is not set on the device");

    protected string BaseUrl => _device.BaseUrl;
    protected string AlpacaDeviceType => _device.AlpacaDeviceType;
    protected int AlpacaDeviceNumber => _device.DeviceNumber;

    public override string? Description => null;

    public override string? DriverInfo => $"Alpaca {_device.AlpacaDeviceType} at {_device.Host}:{_device.Port}";

    // ASCOM.ErrorCodes.NotImplemented, as it crosses the wire.
    private const int NotImplemented = 0x400;

    /// <summary>
    /// Whether the device answers for a member it may do without, asked once, at the connect, as an ASCOM driver is: one without it refuses every read, so what
    /// it refuses here keeps its neutral value and is not asked for again until the next connect. A device that could not be asked, the network or the time
    /// budget being what failed, may well have it: its reads fault then (<c>docs/architecture/driver-resilience.md</c>).
    /// </summary>
    protected async ValueTask<bool> AnswersAsync<T>(Func<CancellationToken, Task<T>> read, string what, CancellationToken cancellationToken)
    {
        try
        {
            _ = await read(cancellationToken);
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var couldNotBeAsked = ex is HttpRequestException { StatusCode: null } or TaskCanceledException;
            Logger.Log(couldNotBeAsked ? LogLevel.Warning : LogLevel.Debug, "{Device} gave no {What} at the connect: {Reason}", _device.DisplayName, what, ex.Message);
            return couldNotBeAsked;
        }
    }

    /// <summary>A flag of a device that may have no such member: one that says so has answered, and the flag is not set.</summary>
    protected static async ValueTask<bool> IsSetAsync(Task<bool> read)
    {
        try
        {
            return await read;
        }
        catch (AlpacaException ex) when (ex.ErrorNumber is NotImplemented)
        {
            return false;
        }
    }

    /// <summary>
    /// PUT (set a property or invoke a method) on the Alpaca device.
    /// </summary>
    protected Task PutMethodAsync(string method, IEnumerable<KeyValuePair<string, string>>? parameters = null, CancellationToken cancellationToken = default)
    {
        return Client.PutAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, method, parameters, cancellationToken);
    }

    protected override async Task<(bool Success, int ConnectionId, AlpacaDeviceInfo DeviceInfo)> DoConnectDeviceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await PutMethodAsync("connected", [new("Connected", "true")], cancellationToken);

            // Poll until connected or cancelled
            for (int i = 0; i < IDeviceDriver.MAX_FAILSAFE && !cancellationToken.IsCancellationRequested; i++)
            {
                if (await Client.GetBoolAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "connected", cancellationToken))
                {
                    return (true, CONNECTION_ID_EXCLUSIVE, new AlpacaDeviceInfo());
                }

                await TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
            }

            return (false, CONNECTION_ID_UNKNOWN, new AlpacaDeviceInfo());
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Failed to connect to Alpaca device {DeviceId} ({DisplayName}): {ErrorMessage}", _device.DeviceId, _device.DisplayName, e.Message);
            return (false, CONNECTION_ID_UNKNOWN, new AlpacaDeviceInfo());
        }
    }

    protected override async Task<bool> DoDisconnectDeviceAsync(int connectionId, CancellationToken cancellationToken)
    {
        try
        {
            await PutMethodAsync("connected", [new("Connected", "false")], cancellationToken);

            for (int i = 0; i < IDeviceDriver.MAX_FAILSAFE && !cancellationToken.IsCancellationRequested; i++)
            {
                if (!await Client.GetBoolAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, "connected", cancellationToken))
                {
                    return true;
                }

                await TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
            }

            return false;
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Failed to disconnect from Alpaca device {DeviceId} ({DisplayName}): {ErrorMessage}", _device.DeviceId, _device.DisplayName, e.Message);
            return false;
        }
    }
}

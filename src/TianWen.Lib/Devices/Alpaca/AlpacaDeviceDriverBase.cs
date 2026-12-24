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
    private AlpacaClient? _client;

    /// <summary>The device's client, with this driver told of what the device refuses (<see cref="OnErrorAnswered"/>).</summary>
    protected AlpacaClient Client => _client ??= _device.Client?.For(OnErrorAnswered) ?? throw new InvalidOperationException("AlpacaClient is not set on the device");

    protected string BaseUrl => _device.BaseUrl;
    protected string AlpacaDeviceType => _device.AlpacaDeviceType;
    protected int AlpacaDeviceNumber => _device.DeviceNumber;

    public override string? Description => null;

    public override string? DriverInfo => $"Alpaca {_device.AlpacaDeviceType} at {_device.Host}:{_device.Port}";

    // ASCOM.ErrorCodes, as they cross the wire.
    private const int NotImplemented = 0x400;
    private const int NotConnected = 0x407;

    /// <summary>
    /// A device that says it is not connected has lost its connection, as one does whose server was started again. A server that does not answer at all has
    /// said nothing of the kind: it may be the network, and there is nothing to connect until it answers.
    /// </summary>
    private void OnErrorAnswered(int errorNumber)
    {
        if (errorNumber is NotConnected)
        {
            NoteConnectionLost("its server says that it is not connected");
        }
    }

    /// <summary>
    /// What the device answers, at the connect, for something it may do without, or <paramref name="whereRefused"/>: one without it refuses every read, so that
    /// is its answer until the next connect. A request that got no answer says nothing about the device, so it fails the connect, which is all or nothing: taken
    /// for a refusal, one of them left a mount that could not be sent anywhere, or a camera that could not cool, until somebody connected it anew
    /// (<c>docs/architecture/driver-resilience.md</c>).
    /// </summary>
    protected async ValueTask<T> AskAsync<T>(Func<CancellationToken, Task<T>> read, string what, T whereRefused, CancellationToken cancellationToken)
    {
        try
        {
            return await read(cancellationToken);
        }
        catch (Exception ex) when (!GotNoAnswer(ex))
        {
            Logger.LogDebug("{Device} gave no {What} at the connect: {Reason}", _device.DisplayName, what, ex.Message);
            return whereRefused;
        }
    }

    /// <summary>Whether the device can do what its member <paramref name="can"/> asks about (<see cref="AskAsync{T}"/>).</summary>
    protected ValueTask<bool> CanAsync(string can, CancellationToken cancellationToken)
        => AskAsync(ct => Client.GetBoolAsync(BaseUrl, AlpacaDeviceType, AlpacaDeviceNumber, can, ct), can, whereRefused: false, cancellationToken);

    /// <summary>Whether the device has what <paramref name="read"/> asks for: it is not asked for again if not (<see cref="AskAsync{T}"/>).</summary>
    protected ValueTask<bool> AnswersAsync<T>(Func<CancellationToken, Task<T>> read, string what, CancellationToken cancellationToken)
        => AskAsync(async ct =>
        {
            _ = await read(ct);
            return true;
        }, what, whereRefused: false, cancellationToken);

    /// <summary>Whether a request failed without an answer about what it asked: the network, the time budget or the caller ended it, or the device says that it is not connected.</summary>
    protected static bool GotNoAnswer(Exception ex)
        => ex is HttpRequestException { StatusCode: null } or OperationCanceledException or AlpacaException { ErrorNumber: NotConnected };

    /// <summary>A read of something the device may be without: one that says so has answered, with <paramref name="whereMissing"/>.</summary>
    protected static async ValueTask<T> ReadOrAsync<T>(Task<T> read, T whereMissing)
    {
        try
        {
            return await read;
        }
        catch (AlpacaException ex) when (ex.ErrorNumber is NotImplemented)
        {
            return whereMissing;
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
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            Logger.LogError(e, "Failed to connect to Alpaca device {DeviceId} ({DisplayName}): {ErrorMessage}", _device.DeviceId, _device.DisplayName, e.Message);
            throw ConnectFailure(e);
        }
    }

    protected override async Task<bool> DoDisconnectDeviceAsync(int connectionId, CancellationToken cancellationToken)
    {
        if (IsReopening)
        {
            // It says itself that it is not connected, so there is nothing to disconnect; and one that said so by mistake is not stopped in what it does.
            return true;
        }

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

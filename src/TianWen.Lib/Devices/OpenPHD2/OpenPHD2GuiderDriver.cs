/*

MIT License

Copyright (c) 2018 Andy Galasso

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

*/

using DotNext.Threading;
using Microsoft.Extensions.Logging;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices.Guider;

namespace TianWen.Lib.Devices.OpenPHD2;

internal class OpenPHD2GuiderDriver : IGuider, IDeviceSource<OpenPHD2GuiderDevice>
{
    private readonly OpenPHD2GuiderDevice _guiderDevice;
    private readonly SemaphoreSlim _sync = new(1, 1);

    // PHD2 answers one request after another, on the thread of its window, so they go to it one after another: the patience with one (ReplyTimeout) then runs
    // from when PHD2 has it, and one that would wait behind the connecting of the equipment is not taken for lost. Never asked for while _sync is held.
    private readonly SemaphoreSlim _request = new(1, 1);

    // One connect at a time: a second one finds the first one's connection, where it would have replaced it under its first request.
    private readonly SemaphoreSlim _connect = new(1, 1);

    private IUtf8TextBasedConnection? _connection;
    // JSON-RPC id-correlation + the receive loop now live in the shared JsonRpcClient; this driver
    // supplies only the PHD2-specific concerns (event handling, param serialization, error wrapping).
    private JsonRpcClient? _rpcClient;

    // The profile this driver's events name: the one its device names, else the one PHD2 stood at when the equipment was connected.
    private string? _selectedProfileName;
    private List<OpenPHD2GuiderDevice> _equipmentProfiles = [];
    private CancellationTokenSource _cts = new();
    private Task? _receiveTask;

    // That PHD2 was told to connect its equipment. A connection that is opened anew tells it again: a PHD2 that was started afresh has neither camera nor mount.
    private volatile bool _equipmentConnected;

    // When PHD2 was last heard, by an event or an answer. What this driver says of PHD2 is what PHD2 said last (AskWhereSilentAsync).
    private long _heardAt;

    // When a start last came forward, and whether the star has been lost since (StartPatience).
    private long _cameForwardAt;
    private volatile bool _starIsLost;

    // That PHD2 was told to stop: a start that ends with it was ended, and has not failed.
    private volatile bool _toldToStop;

    /// <summary>
    /// How long PHD2 may take to answer a request, which is a matter of milliseconds. One that hangs, or crashed and still stands on the screen, keeps its
    /// connection and answers nothing: without a limit whoever asked waited for ever, a run's end (parking, warming up, closing the covers) included. A PHD2
    /// that ran out of it is gone (<see cref="Connected"/>), and with it the "Guiding" it said last, until a new connection is answered.
    /// </summary>
    internal static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(30);

    /// <summary>As <see cref="ReplyTimeout"/>, for connecting the equipment: that is answered once the camera and the mount are connected.</summary>
    internal static readonly TimeSpan EquipmentTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long a start may stand still. PHD2 that loses its star in a calibration goes on without one and has no end to that, as with a hot pixel it took for a
    /// star (seen on 2.6.14); its own time limit counts only once it settles. Long enough for a cloud to pass, which PHD2 goes on after.
    /// </summary>
    internal static readonly TimeSpan StartPatience = TimeSpan.FromMinutes(5);

    private Accum AccumRA { get; } = new Accum();
    private Accum AccumDEC { get; } = new Accum();
    private bool IsAccumActive { get; set; }
    private double SettlePixels { get; set; }
    private bool _forceCalibration;
    private string? AppState { get; set; }
    private double AverageDistance { get; set; }
    private GuideStats? Stats { get; set; }
    private string? Version { get; set; }
    private string? PHDSubvVersion { get; set; }
    private SettleProgress? Settle { get; set; }

    // Written on the event pump, read by the GUI's per-frame poll. A double? is 16 bytes and its read
    // can tear, so the value is a plain double with NaN meaning "no guide star", published with
    // Volatile.Write/Read rather than a lock on a render-reachable path.
    private double _guideStarSNR = double.NaN;

    /// <summary>
    /// SNR of the guide star from PHD2's latest <c>GuideStep</c> event, or null when no star is
    /// being guided (lost, stopped, disconnected, or a PHD2 build that does not report it).
    /// </summary>
    public double? GuideStarSNR => Volatile.Read(ref _guideStarSNR) is var snr && double.IsNaN(snr) ? null : snr;

    public OpenPHD2GuiderDriver(IExternal external, ILogger<OpenPHD2GuiderDriver> logger, ITimeProvider timeProvider)
        : this(MakeDefaultRootDevice(external), external, logger, timeProvider)
    {
        // root device source ctor used by DI; per-profile drivers go through the device-bound ctor below
    }

    public OpenPHD2GuiderDriver(OpenPHD2GuiderDevice guiderDevice, IExternal external, ILogger logger, ITimeProvider timeProvider)
    {
        if (guiderDevice.DeviceType != DeviceType.Guider)
        {
            throw new ArgumentException($"{guiderDevice} is a guider, but of type: {guiderDevice.DeviceType}", nameof(guiderDevice));
        }

        External = external;
        Logger = logger;
        TimeProvider = timeProvider;
        _guiderDevice = guiderDevice;

        if (_guiderDevice.ProfileName is { } profileName)
        {
            _selectedProfileName = profileName;
        }
    }

    /// <summary>PHD2 in the words of a message. The device's own name is that of the profile in PHD2.</summary>
    private string Who => _guiderDevice.InstanceId is 1 ? $"PHD2 on {_guiderDevice.Host}" : $"PHD2 instance {_guiderDevice.InstanceId} on {_guiderDevice.Host}";

    private OpenPHD2GuiderDevice ActiveGuiderDevice => _selectedProfileName is { } ? _guiderDevice.WithProfile(_selectedProfileName) : _guiderDevice;

    private static OpenPHD2GuiderDevice MakeDefaultRootDevice(IExternal external)
    {
        var (host, instanceId) = OpenPHD2GuiderDevice.ParseEndpoint(external.DefaultGuiderAddress);
        var deviceId = OpenPHD2GuiderDevice.MakeDeviceId(host, instanceId);
        return new OpenPHD2GuiderDevice(DeviceType.Guider, deviceId, $"PHD2 instance {instanceId} on {host}");
    }

    /// <summary>
    /// PHD2 is in principle always supported on any platform.
    /// </summary>
    public ValueTask<bool> CheckSupportAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);

    public async ValueTask DiscoverAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!Connected)
            {
                await ConnectAsync(cancellationToken).ConfigureAwait(false);
            }

            var profileNames = await GetEquipmentProfilesAsync(cancellationToken).ConfigureAwait(false);

            var equipmentProfiles = profileNames.Select(_guiderDevice.WithProfile).ToList();

            Interlocked.Exchange(ref _equipmentProfiles, equipmentProfiles);
        }
        catch (Exception ex) when (ex is SocketException or IOException or GuiderException)
        {
            // PHD2 not running (or not answering), not an error during discovery, just means no guider available
            Logger.LogDebug(ex, "PHD2 not reachable during discovery");
        }
    }

    /// <summary>
    /// Caller should ensure that device is connected
    /// </summary>
    /// <param name="deviceType"></param>
    /// <returns></returns>
    public IEnumerable<OpenPHD2GuiderDevice> RegisteredDevices(DeviceType deviceType) => deviceType is DeviceType.Guider ? _equipmentProfiles : [];

    internal async ValueTask HandleEventAsync(JsonDocument @event, CancellationToken cancellationToken = default)
    {
        string? eventName = @event.RootElement.GetProperty("Event").GetString();
        string? newAppState = null;

        if (eventName is "StartCalibration" or "Calibrating" or "CalibrationComplete" or "StartGuiding" or "GuideStep" or "SettleBegin" or "Settling")
        {
            NoteComingForward();
        }

        if (eventName is "AppState")
        {
            using var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false);

            newAppState = AppState = @event.RootElement.GetProperty("State").GetString();
            if (IsGuidingAppState(AppState))
            {
                AverageDistance = 0.0;   // until we get a GuideStep event
            }
        }
        else if (eventName is "Version")
        {
            using var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false);

            Version = @event.RootElement.GetProperty("PHDVersion").GetString();
            PHDSubvVersion = @event.RootElement.GetProperty("PHDSubver").GetString();
        }
        else if (eventName is "StartGuiding")
        {
            IsAccumActive = true;
            AccumRA.Reset();
            AccumDEC.Reset();

            using var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false);

            newAppState = AppState = "Guiding";
            Stats = new GuideStats();
        }
        else if (eventName is "GuideStep")
        {
            GuideStats? stats = null;
            if (IsAccumActive)
            {
                AccumRA.Add(@event.RootElement.GetProperty("RADistanceRaw").GetDouble());
                AccumDEC.Add(@event.RootElement.GetProperty("DECDistanceRaw").GetDouble());
                stats = AccumulateGuidingStats(AccumRA, AccumDEC);
            }

            using var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false);

            newAppState = AppState = "Guiding";
            AverageDistance = @event.RootElement.GetProperty("AvgDist").GetDouble();
            Volatile.Write(ref _guideStarSNR,
                @event.RootElement.TryGetProperty("SNR", out var snr) && snr.ValueKind is JsonValueKind.Number
                    ? snr.GetDouble()
                    : double.NaN);
            if (IsAccumActive)
            {
                Stats = stats;
            }

            // One correction per GuideStep, settling steps included (they are flagged by the session).
            RaiseGuideCorrection(@event.RootElement);
        }
        else if (eventName is "SettleBegin")
        {
            IsAccumActive = false;  // exclude GuideStep messages from stats while settling
        }
        else if (eventName is "Settling")
        {
            var settingProgress = new SettleProgress
            {
                Done = false,
                Distance = @event.RootElement.GetProperty("Distance").GetDouble(),
                SettlePx = SettlePixels,
                Time = @event.RootElement.GetProperty("Time").GetDouble(),
                SettleTime = @event.RootElement.GetProperty("SettleTime").GetDouble(),
                Status = 0,
                StarLocked = @event.RootElement.GetProperty("StarLocked").GetBoolean(),
            };
            using var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false);

            Settle = settingProgress;
        }
        else if (eventName is "SettleDone")
        {
            IsAccumActive = true;
            AccumRA.Reset();
            AccumDEC.Reset();

            GuideStats stats = AccumulateGuidingStats(AccumRA, AccumDEC);

            var settleProgress = new SettleProgress
            {
                Done = true,
                Status = @event.RootElement.GetProperty("Status").GetInt32(),
                Error = @event.RootElement.TryGetProperty("Error", out var error) ? error.GetString() : null
            };

            bool startFailed;
            using (var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false))
            {
                // One that ran out of its time to settle guides all the same.
                startFailed = Settle is { Done: false } && settleProgress.Status is not 0 && !IsGuidingAppState(AppState);
                Settle = settleProgress;
                Stats = stats;
            }
            if (startFailed)
            {
                TellThatTheStartFailed(settleProgress.Error);
            }
        }
        else if (eventName is "CalibrationFailed")
        {
            using (var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false))
            {
                newAppState = AppState = "Looping";
            }
            // The one end of a start that PHD2 does not call "SettleDone": waited for, it was waited for by the hour.
            await EndStartAsync(@event.RootElement.TryGetProperty("Reason", out var reason) ? reason.GetString() : null, cancellationToken).ConfigureAwait(false);
        }
        else if (eventName is "Paused")
        {
            using var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false);

            newAppState = AppState = "Paused";
        }
        else if (eventName is "StartCalibration")
        {
            using var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false);

            newAppState = AppState = "Calibrating";
        }
        else if (eventName is "StarSelected")
        {
            using var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false);

            newAppState = AppState = "Selected";
        }
        else if (eventName is "LoopingExposures")
        {
            using var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false);

            newAppState = AppState = "Looping";
        }
        else if (eventName is "LoopingExposuresStopped" or "GuidingStopped")
        {
            using var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false);

            newAppState = AppState = "Stopped";
            Volatile.Write(ref _guideStarSNR, double.NaN);
        }
        else if (eventName is "StarLost")
        {
            using var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false);

            _starIsLost = true;
            // Only one that guides is in "LostLock". PHD2 says StarLost while it calibrates or loops as well, and calls itself "Calibrating" or "Looping" then:
            // taken for LostLock, a calibration without a star passed for guiding.
            if (AppState is null || IsGuidingAppState(AppState))
            {
                newAppState = AppState = "LostLock";
            }
            // StarLost carries an SNR too, but it describes the frame that lost the star, not a guided star.
            Volatile.Write(ref _guideStarSNR, double.NaN);
            AverageDistance = @event.RootElement.GetProperty("AvgDist").GetDouble();
        }

        OnGuiderStateChangedEvent(new GuiderStateChangedEventArgs(ActiveGuiderDevice, eventName ?? "Unknown", newAppState ?? "Unknown"));
    }

    // PHD2 parameter serialization (array form: primitives, null, and the SettleRequest object),
    // lifted verbatim from the old MakeJsonRPCCall. The JSON-RPC envelope (method/id) and response
    // correlation are now the shared JsonRpcClient's job; this writes only the `params` value.
    static void WriteParams(Utf8JsonWriter req, object[] @params)
    {
        req.WriteStartArray();
        foreach (var param in @params)
        {
            if (param is null)
            {
                req.WriteNullValue();
            }
            else
            {
                var typeCode = Type.GetTypeCode(param.GetType());
                switch (typeCode)
                {
                    case TypeCode.Boolean:
                        req.WriteBooleanValue((bool)param);
                        break;

                    case TypeCode.Int32:
                        req.WriteNumberValue((int)param);
                        break;

                    case TypeCode.Int64:
                        req.WriteNumberValue((long)param);
                        break;

                    case TypeCode.Single:
                        req.WriteNumberValue((float)param);
                        break;

                    case TypeCode.Double:
                        req.WriteNumberValue((double)param);
                        break;

                    case TypeCode.String:
                        req.WriteStringValue((string)param);
                        break;

                    case TypeCode.Object:
                        if (param is SettleRequest settleRequest)
                        {
                            req.WriteStartObject();
                            req.WriteNumber("pixels", settleRequest.Pixels);
                            req.WriteNumber("time", settleRequest.Time);
                            req.WriteNumber("timeout", settleRequest.Timeout);
                            req.WriteEndObject();
                        }
                        else
                        {
                            throw new ArgumentException($"Param {param} of type {param.GetType()} which is an object is not handled", nameof(@params));
                        }
                        break;

                    default:
                        throw new ArgumentException($"Param {param} of type {param.GetType()} which is type code {typeCode} is not handled", nameof(@params));
                }
            }
        }
        req.WriteEndArray();
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        Dispose(true);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cts.Dispose();
            Interlocked.Exchange(ref _rpcClient, null)?.Dispose();
            Interlocked.Exchange(ref _connection, null)?.Dispose();
        }
    }

    protected virtual async ValueTask DisposeAsyncCore()
    {
        await DisconnectAsync();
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

    // The socket alone does not tell: it goes on saying that it is connected after PHD2 was closed (JsonRpcClient.HasEnded).
    public bool Connected => _connection is { IsConnected: true } && _rpcClient is { HasEnded: false };

    public async ValueTask ConnectAsync(CancellationToken cancellationToken = default)
    {
        using var turn = await _connect.AcquireLockAsync(cancellationToken).ConfigureAwait(false);
        if (Connected)
        {
            return;
        }

        await OpenAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The system takes the connection also for a PHD2 that hangs, so connected is one that answers. What it does at the moment it says first thing on a
            // new connection, so that is known by the time the answer is here.
            var appState = await AskAppStateAsync(cancellationToken).ConfigureAwait(false);
            using (var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false))
            {
                AppState ??= appState;
            }

            if (_equipmentConnected)
            {
                await ConnectEquipmentAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            // All or nothing: left open it would pass for connected, and nobody would ask for the equipment again.
            await CloseAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisconnectAsync(CancellationToken cancellationToken = default)
    {
        _equipmentConnected = false;
        await CloseAsync(cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask OpenAsync(CancellationToken cancellationToken)
    {
        var instanceId = _guiderDevice.InstanceId;
        var host = _guiderDevice.Host;
        var port = (ushort)(4400 + instanceId - 1);
        EndPoint endPoint = IPAddress.TryParse(host, out var ipAddress)
            ? new IPEndPoint(ipAddress, port)
            : new DnsEndPoint(host, port);

        var connection = await ReachAsync(endPoint, cancellationToken).ConfigureAwait(false);
        // Held for moments only, and a connect given up here would leave the connection open.
        using var @lock = await _sync.AcquireLockAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            Interlocked.Exchange(ref _connection, connection)?.Dispose();

            // What PHD2 did on the last connection is over: one that was closed while it settled never says that it is done, and every later start was
            // refused with "cannot guide while settling". What it does now it says first thing.
            AppState = null;
            Settle = null;
            Stats = null;
            IsAccumActive = false;
            Volatile.Write(ref _guideStarSNR, double.NaN);
            NoteHeard();

            // The shared JsonRpcClient owns id-correlation + the receive loop over this connection.
            // PHD2 supplies: notifications -> HandleEventAsync (which then owns/disposes the doc), and
            // read/parse faults -> a guiding-error event. Reconnect makes a fresh client each time.
            var rpcClient = new JsonRpcClient(
                connection,
                onNotification: async (doc, ct) =>
                {
                    NoteHeard();
                    try { await HandleEventAsync(doc, ct).ConfigureAwait(false); }
                    finally { doc.Dispose(); }
                },
                onError: (ex, context) => OnGuidingErrorEvent(new GuidingErrorEventArgs(
                    ActiveGuiderDevice,
                    ex is EndOfStreamException ? $"{Who} closed the connection" : $"Error {ex.Message} while {context}",
                    ex)));
            Interlocked.Exchange(ref _rpcClient, rpcClient)?.Dispose();

            var cts = new CancellationTokenSource();
            var oldCts = Interlocked.Exchange(ref _cts, cts);
            var oldTask = Interlocked.Exchange(ref _receiveTask, rpcClient.ReceiveLoopAsync(cts.Token));
            try
            {
                if (oldTask is { IsCanceled: false })
                {
                    await oldCts.CancelAsync();
                }
            }
            finally
            {
                oldCts.Dispose();
            }
        }
        catch (Exception e)
        {
            throw new GuiderException($"Failed to connect to {Who}: {e.Message}", e);
        }
    }

    /// <summary>The connection to PHD2's port, or what to do where there is none.</summary>
    private async ValueTask<IUtf8TextBasedConnection> ReachAsync(EndPoint endPoint, CancellationToken cancellationToken)
    {
        using var deadline = TimeProvider.CancelAfter(ReplyTimeout);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            return await External.ConnectGuiderAsync(endPoint, CommunicationProtocol.JsonRPC, attempt.Token).ConfigureAwait(false);
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionRefused)
        {
            throw new GuiderException($"{Who} takes no connection. Start PHD2, and check that \"Enable Server\" in its Tools menu is ticked.", ex);
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            throw new GuiderException($"{Who} cannot be reached: {ex.Message}", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GuiderException($"{Who} cannot be reached: nothing answered within {ReplyTimeout.TotalSeconds:0} s", ex);
        }
    }

    /// <summary>
    /// Lets go of the connection, of the one <paramref name="only"/> speaks over when given: a newer one is somebody else's. A driver with none has nothing to
    /// let go of.
    /// </summary>
    private async ValueTask CloseAsync(CancellationToken cancellationToken, JsonRpcClient? only = null)
    {
        if (_connection is null)
        {
            return;
        }

        using var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false);
        if (only is not null && !ReferenceEquals(only, _rpcClient))
        {
            return;
        }

        var oldCts = Interlocked.Exchange(ref _cts, new CancellationTokenSource());
        try
        {
            await oldCts.CancelAsync();
        }
        finally
        {
            oldCts.Dispose();
        }
        Interlocked.Exchange(ref _rpcClient, null)?.Dispose();
        Interlocked.Exchange(ref _connection, null)?.Dispose();
        Volatile.Write(ref _guideStarSNR, double.NaN);
    }

    static GuideStats AccumulateGuidingStats(Accum ra, Accum dec) => new()
    {
        RaRMS = ra.Stdev,
        DecRMS = dec.Stdev,
        PeakRa = ra.Peak,
        PeakDec = dec.Peak
    };

    static bool IsGuidingAppState(string? appState) => appState is "Guiding" or "LostLock";

    /// <summary>
    /// support raw JSONRPC method invocation. Generally you won't need to
    /// use this function as it is much more convenient to use the higher-level methods below
    /// </summary>
    /// <param name="method"></param>
    /// <param name="params"></param>
    /// <returns></returns>
    protected async ValueTask<JsonDocument> CallAsync(string method, CancellationToken cancellationToken, params object[] @params)
    {
        using var turn = await _request.AcquireLockAsync(cancellationToken).ConfigureAwait(false);
        EnsureConnected();

        if (_rpcClient is not { } client)
        {
            throw new GuiderException($"Not connected to {Who}; cannot send '{method}'");
        }

        var limit = method is "set_connected" ? EquipmentTimeout : ReplyTimeout;
        using var deadline = TimeProvider.CancelAfter(limit);
        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            var response = await client.CallAsync(
                method,
                @params is { Length: > 0 } ? writer => WriteParams(writer, @params) : null,
                call.Token).ConfigureAwait(false);
            NoteHeard();
            return response;
        }
        catch (JsonRpcException ex)
        {
            // Preserve the driver's existing exception contract (callers catch GuiderException).
            throw new GuiderException(ex.Message, ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            var noAnswer = $"{Who} did not answer '{method}' within {limit.TotalSeconds:0} s";
            Logger.LogWarning("{NoAnswer}. The connection is given up.", noAnswer);
            await CloseAsync(CancellationToken.None, client).ConfigureAwait(false);
            OnGuidingErrorEvent(new GuidingErrorEventArgs(ActiveGuiderDevice, noAnswer, ex));
            throw new GuiderException(noAnswer, ex);
        }
    }

    public IEnumerable<DeviceType> RegisteredDeviceTypes => [DriverType];

    public string Name => "PHD2 Driver";

    public string? Description => "PHD2 Driver uses JSON RPC event stream to drive an instance of PHD2";

    public string? DriverInfo => $"PHD2 {Version} {PHDSubvVersion}";

    public string? DriverVersion => Version;

    public DeviceType DriverType { get; } = DeviceType.Guider;

    public IExternal External { get; }
    public ILogger Logger { get; }
    public ITimeProvider TimeProvider { get; }

    [DebuggerStepThrough]
    void EnsureConnected()
    {
        if (!Connected)
        {
            throw new GuiderException("PHD2 Server disconnected");
        }
    }

    public async ValueTask ClearCalibrationAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();

        using var response = await CallAsync("clear_calibration", cancellationToken, "both");
        _forceCalibration = true;
    }

    public async ValueTask FlipCalibrationAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();

        using var _ = await CallAsync("flip_calibration", cancellationToken);
    }

    public async ValueTask GuideAsync(double settlePixels, double settleTime, double settleTimeout, CancellationToken cancellationToken = default)
    {
        EnsureConnected();

        var settleProgress = new SettleProgress
        {
            Done = false,
            Distance = 0.0,
            SettlePx = settlePixels,
            Time = 0.0,
            SettleTime = settleTime,
            Status = 0
        };

        // Read the pixel scale and the guide exposure ahead of the GuideSteps they convert and stamp (see
        // ArcsecPerPixel, GuideExposure). Best effort: without the scale a step is reported unmeasured, which
        // records nothing, and without the exposure it is stamped at its arrival; guiding is unaffected either way.
        try
        {
            if (double.IsNaN(await PixelScaleAsync(cancellationToken).ConfigureAwait(false)))
            {
                Logger.LogWarning(
                    "{Who} does not know its pixel scale: there is no guide graph, the lights carry no guiding quality, and the guide errors shown are in pixels. Enter the guide scope's focal length and the camera's pixel size in PHD2.",
                    Who);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "PHD2: could not read the pixel scale; guide steps will carry no error in arcseconds.");
        }

        try
        {
            await ExposureTimeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "PHD2: could not read the guide exposure; guide steps will be stamped at their arrival.");
        }

        using (var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false))
        {
            if (Settle != null && !Settle.Done)
            {
                throw new GuiderException("cannot guide while settling");
            }
            Settle = settleProgress;
            NoteComingForward();
            _toldToStop = false;
        }

        // Never under the lock: a PHD2 that is looping already says what it does (a star chosen, the calibration begun, a start that failed) before it answers,
        // and the reader, which has to bring the answer too, waits for the lock to note that. Neither ever came to an end.
        try
        {
            var recalibrate = _forceCalibration;
            using var response = await CallAsync("guide", cancellationToken, new SettleRequest(settlePixels, settleTime, settleTimeout), recalibrate);
            SettlePixels = settlePixels;
            if (recalibrate)
            {
                _forceCalibration = false; // once PHD2 has taken it: a start it refused leaves the new calibration to the next one
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await ForgetSettleAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            // Told once the settle state is gone, so that whoever starts anew on hearing it can.
            await ForgetSettleAsync().ConfigureAwait(false);
            // Shown to a person as why a run did not start, so PHD2's own words are said to be PHD2's.
            var words = ex.InnerException is JsonRpcException ? $"{Who} refused to guide: {ex.Message}" : ex.Message;
            var guidingErrorEventArgs = new GuidingErrorEventArgs(ActiveGuiderDevice, words, ex);
            OnGuidingErrorEvent(guidingErrorEventArgs);
            throw new GuiderException(guidingErrorEventArgs.Message, guidingErrorEventArgs.Exception);
        }
    }

    /// <summary>
    /// Takes back the settle state of a start or a dither that failed or was given up. Left standing it refused every later one with "cannot guide while
    /// settling", so it goes whatever became of the caller.
    /// </summary>
    private async ValueTask ForgetSettleAsync()
    {
        using var @lock = await _sync.AcquireLockAsync(CancellationToken.None).ConfigureAwait(false);
        Settle = null;
    }

    /// <summary>
    /// Ends a start, or a dither, that PHD2 itself does not end. Nothing where neither is under way. PHD2 refuses the next one until it was stopped
    /// (<see cref="IGuider.StartGuidingLoopAsync"/> does).
    /// </summary>
    private async ValueTask EndStartAsync(string? reason, CancellationToken cancellationToken)
    {
        using (var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false))
        {
            if (Settle is not { Done: false })
            {
                return;
            }
            Settle = new SettleProgress { Done = true, Status = 1, Error = reason };
        }
        TellThatTheStartFailed(reason);
    }

    private void TellThatTheStartFailed(string? reason)
    {
        if (!_toldToStop)
        {
            var words = $"{Who}: {(string.IsNullOrEmpty(reason) ? "guiding did not start, for no reason it gave" : reason)}";
            Logger.LogWarning("{Words}", words);
            OnGuidingErrorEvent(new GuidingErrorEventArgs(ActiveGuiderDevice, words));
        }
    }

    private void NoteComingForward()
    {
        _starIsLost = false;
        Volatile.Write(ref _cameForwardAt, TimeProvider.GetTimestamp());
    }

    public async ValueTask DitherAsync(double ditherPixels, double settlePixels, double settleTime, double settleTimeout, bool raOnly = false, CancellationToken cancellationToken = default)
    {
        EnsureConnected();

        var settleProgress = new SettleProgress()
        {
            Done = false,
            Distance = ditherPixels,
            SettlePx = settlePixels,
            Time = 0.0,
            SettleTime = settleTime,
            Status = 0
        };

        using (var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false))
        {
            if (Settle != null && !Settle.Done)
                throw new GuiderException("cannot dither while settling");

            Settle = settleProgress;
            NoteComingForward();
        }

        try
        {
            using var response = await CallAsync("dither", cancellationToken, ditherPixels, raOnly, new SettleRequest(settlePixels, settleTime, settleTimeout)).ConfigureAwait(false);
            SettlePixels = settlePixels;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await ForgetSettleAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await ForgetSettleAsync().ConfigureAwait(false);
            var guidingErrorEventArgs = new GuidingErrorEventArgs(
                ActiveGuiderDevice,
                $"while calling dither(ditherPixels: {ditherPixels}, raOnly: {raOnly}, " +
                $"(settlePixels: {settlePixels}, settleTime: {settleTime}, settleTimeout: {settleTimeout}): {ex.Message}",
                ex
            );
            OnGuidingErrorEvent(guidingErrorEventArgs);
            throw new GuiderException(guidingErrorEventArgs.Message, guidingErrorEventArgs.Exception);
        }
    }

    public async ValueTask<bool> IsLoopingAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();

        using var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false);

        return AppState == "Looping";
    }

    public async ValueTask<bool> IsSettlingAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        await AskWhereSilentAsync(cancellationToken).ConfigureAwait(false);

        if (TimeProvider.GetElapsedTime(Volatile.Read(ref _cameForwardAt)) >= StartPatience)
        {
            var stoodStill = _starIsLost ? "the guide star stayed lost" : $"it came no further with \"{AppState}\"";
            await EndStartAsync($"{stoodStill} for {StartPatience.TotalMinutes:0} minutes", cancellationToken).ConfigureAwait(false);
        }

        using (var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false))
        {
            if (Settle != null)
            {
                return !Settle.Done;
            }
        }

        // for app init, initialize the settle state to a consistent value
        // as if Guide had been called

        using var settlingResponse = await CallAsync("get_settling", cancellationToken).ConfigureAwait(false);

        bool isSettling = settlingResponse.RootElement.GetProperty("result").GetBoolean();

        if (isSettling)
        {
            var settleProgress = new SettleProgress
            {
                Done = false,
                Distance = -1.0,
                SettlePx = 0.0,
                Time = 0.0,
                SettleTime = 0.0,
                Status = 0
            };

            using var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false);
            Settle ??= settleProgress;
            NoteComingForward();
        }

        return isSettling;
    }

    public async ValueTask<SettleProgress?> GetSettleProgressAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();

        await _sync.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Settle == null)
            {
                return null;
            }

            if (Settle.Done)
            {
                var settleProgress = new SettleProgress
                {
                    Done = true,
                    Status = Settle.Status,
                    Error = Settle.Error
                };
                Settle = null;

                return settleProgress;
            }
            else
            {
                return new SettleProgress
                {
                    Done = false,
                    Distance = Settle.Distance,
                    SettlePx = SettlePixels,
                    Time = Settle.Time,
                    SettleTime = Settle.SettleTime
                };
            }
        }
        finally
        {
            _sync?.Release();
        }
    }

    public async ValueTask<GuideStats?> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();

        GuideStats? stats;
        double? lastRaErr;
        double? lastDecErr;
        await _sync.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            stats = Stats?.Clone();
            lastRaErr = AccumRA.Last;
            lastDecErr = AccumDEC.Last;
        }
        finally
        {
            _sync?.Release();
        }

        return stats is null ? null : Completed(stats, lastRaErr, lastDecErr, ArcsecPerPixel);
    }

    /// <summary>
    /// Completes a snapshot of PHD2's accumulated stats with its total and last errors, in ARCSECONDS where the
    /// pixel scale is known. PHD2's <c>GuideStep</c> distances, and so every figure accumulated from them, are
    /// in pixels, while every reader of <see cref="GuideStats"/> shows arcseconds (the guider tab, the Live
    /// Session line, the Home card) and the in-process guiders report arcseconds. With no scale known
    /// (<paramref name="arcsecPerPixel"/> NaN) the pixels are left as they were, which is no worse than before;
    /// a session's samples, which go into the light's cards, never carry them (<see cref="RaiseGuideCorrection"/>).
    /// </summary>
    internal static GuideStats Completed(GuideStats stats, double? lastRaErr, double? lastDecErr, double arcsecPerPixel)
    {
        if (!double.IsNaN(arcsecPerPixel))
        {
            stats.RaRMS *= arcsecPerPixel;
            stats.DecRMS *= arcsecPerPixel;
            stats.PeakRa *= arcsecPerPixel;
            stats.PeakDec *= arcsecPerPixel;
            lastRaErr *= arcsecPerPixel;
            lastDecErr *= arcsecPerPixel;
        }

        stats.TotalRMS = Math.Sqrt(stats.RaRMS * stats.RaRMS + stats.DecRMS * stats.DecRMS);
        stats.LastRaErr = lastRaErr;
        stats.LastDecErr = lastDecErr;
        return stats;
    }

    public async ValueTask StopCaptureAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        _toldToStop = true;
        using var stopCaptureResponse = await CallAsync("stop_capture", cancellationToken).ConfigureAwait(false);

        var totalSeconds = (uint)timeout.TotalSeconds;
        for (uint i = 0; i < totalSeconds; i++)
        {
            string? appstate;
            using (var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false))
            {
                appstate = AppState;
            }

            if (appstate is "Stopped")
            {
                return;
            }

            await TimeProvider.SleepAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            EnsureConnected();
        }

        // hack! workaround bug where PHD2 sends a GuideStep after stop request and fails to send GuidingStopped
        if (await AskAndNoteAppStateAsync(cancellationToken).ConfigureAwait(false) == "Stopped")
            return;
        // end workaround

        throw new GuiderException($"Guider did not stop capture after {totalSeconds} seconds!");
    }

    private async ValueTask<string?> AskAppStateAsync(CancellationToken cancellationToken)
    {
        using var response = await CallAsync("get_app_state", cancellationToken).ConfigureAwait(false);
        return response.RootElement.GetProperty("result").GetString();
    }

    private async ValueTask<string?> AskAndNoteAppStateAsync(CancellationToken cancellationToken)
    {
        var appState = await AskAppStateAsync(cancellationToken).ConfigureAwait(false);
        using var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false);
        return AppState = appState;
    }

    private void NoteHeard() => Volatile.Write(ref _heardAt, TimeProvider.GetTimestamp());

    /// <summary>
    /// PHD2 speaks at every exposure while it guides, calibrates or settles, and nobody asks it anything then. One that has said nothing for as long as an answer
    /// may take is asked what it does: it may hang, and what it said last stood for good. A start that was still settling was waited for by it for hours.
    /// </summary>
    private async ValueTask AskWhereSilentAsync(CancellationToken cancellationToken)
    {
        if (TimeProvider.GetElapsedTime(Volatile.Read(ref _heardAt)) >= ReplyTimeout)
        {
            await AskAndNoteAppStateAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask<bool> LoopAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        EnsureConnected();

        // already looping?
        using (var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false))
        {
            if (AppState == "Looping")
            {
                return true;
            }
        }

        var exposureTime = await ExposureTimeAsync(cancellationToken).ConfigureAwait(false);

        using var loopingResponse = await CallAsync("loop", cancellationToken).ConfigureAwait(false);

        await TimeProvider.SleepAsync(exposureTime, cancellationToken).ConfigureAwait(false);

        var totalSeconds = (uint)timeout.TotalSeconds;
        for (uint i = 0; i < totalSeconds; i++)
        {
            using (var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false))
            {
                if (AppState == "Looping")
                {
                    return true;
                }
            }

            await TimeProvider.SleepAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);

            EnsureConnected();
        }

        return false;
    }

    public async ValueTask<double> PixelScaleAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();

        using var response = await CallAsync("get_pixel_scale", cancellationToken).ConfigureAwait(false);
        // Null from a PHD2 that was not told the guide scope's focal length or the camera's pixel size.
        var result = response.RootElement.GetProperty("result");
        return ArcsecPerPixel = result.ValueKind is JsonValueKind.Number ? result.GetDouble() : double.NaN;
    }

    /// <summary>
    /// PHD2's pixel scale (arcsec per pixel) as last read, NaN while unknown (a non-positive or non-finite
    /// value is stored as unknown). A <c>GuideStep</c> reports its error in pixels and arrives on the event
    /// reader, which cannot make an RPC of its own, so the scale is read ahead (<see cref="GuideAsync"/>)
    /// and the step converted with it.
    /// </summary>
    internal double ArcsecPerPixel
    {
        get => Volatile.Read(ref _arcsecPerPixel);
        set => Volatile.Write(ref _arcsecPerPixel, double.IsFinite(value) && value > 0 ? value : double.NaN);
    }

    private double _arcsecPerPixel = double.NaN;

    /// <summary>
    /// PHD2's guide exposure as last read (<see cref="ExposureTimeAsync"/>, read ahead in <see cref="GuideAsync"/>),
    /// zero while unknown. A <c>GuideStep</c> does not carry it, and the event reader cannot ask.
    /// </summary>
    internal TimeSpan GuideExposure
    {
        get => TimeSpan.FromTicks(Volatile.Read(ref _guideExposureTicks));
        set => Volatile.Write(ref _guideExposureTicks, value > TimeSpan.Zero ? value.Ticks : 0);
    }

    private long _guideExposureTicks;

    /// <summary>
    /// Raises <see cref="GuideCorrectionEvent"/> for one PHD2 <c>GuideStep</c> (#821). With no pixel scale known,
    /// or a distance PHD2 did not send, the step is reported with no measured error, which a session records as
    /// nothing rather than as pixels mislabelled arcseconds.
    /// <para>
    /// <b>Stamped on THIS node's clock, at the step's arrival less half the guide exposure, never with the
    /// step's own <c>Timestamp</c>.</b> A session assigns each sample to a light by that light's exposure
    /// window on its own clock (<see cref="ITimeProvider"/>), and PHD2's <c>Timestamp</c> is another clock: the
    /// clock of the computer PHD2 runs on, which may not be this one, and the real one where this node's is
    /// anchored elsewhere (<c>TIANWEN_NOW</c>), where every PHD2 sample would fall outside every light. A step
    /// arrives once PHD2 has downloaded and measured its frame, so its arrival less half the exposure is the
    /// nearest this node can come to the frame's middle, the instant the in-process guiders stamp. It is NOT that
    /// middle: it runs late by the frame's download, PHD2's measuring and the hop to this node, none of which the
    /// step reports. PHD2's own <c>Timestamp</c> would not mend that either: it is the time of the event, not of the
    /// exposure (#1414).
    /// </para>
    /// </summary>
    private void RaiseGuideCorrection(JsonElement step)
    {
        if (GuideCorrectionEvent is not { } handler)
        {
            return;
        }

        var frameTime = TimeProvider.GetUtcNow() - GuideExposure / 2;

        var scale = ArcsecPerPixel;
        double? raError = !double.IsNaN(scale) && TryGetFinite(step, "RADistanceRaw") is { } ra ? ra * scale : null;
        double? decError = !double.IsNaN(scale) && TryGetFinite(step, "DECDistanceRaw") is { } dec ? dec * scale : null;

        // A subscriber that throws must not take the event reader down with it, as the in-process guide loop
        // guards its own (GuideLoop.Corrected).
        try
        {
            handler(this, new GuideCorrectionEventArgs(
                frameTime, raError, decError,
                SignedPulseMs(step, "RADuration", "RADirection", positive: "West"),
                SignedPulseMs(step, "DECDuration", "DECDirection", positive: "North")));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "PHD2: a guide-correction subscriber threw; the event stream continues.");
        }

        static double? TryGetFinite(JsonElement e, string name)
            => e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.Number && v.GetDouble() is var d && double.IsFinite(d) ? d : null;

        static double SignedPulseMs(JsonElement e, string durationName, string directionName, string positive)
        {
            if (TryGetFinite(e, durationName) is not { } ms)
            {
                return 0;
            }

            return e.TryGetProperty(directionName, out var dir) && dir.ValueKind is JsonValueKind.String
                && !string.Equals(dir.GetString(), positive, StringComparison.OrdinalIgnoreCase)
                ? -ms
                : ms;
        }
    }

    public async ValueTask<(int Width, int Height)?> CameraFrameSizeAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();

        using var response = await CallAsync("get_camera_frame_size", cancellationToken).ConfigureAwait(false);

        var result = response.RootElement.GetProperty("result");
        if (result.ValueKind is JsonValueKind.Array && result.GetArrayLength() == 2)
        {
            return (result[0].GetInt32(), result[1].GetInt32());
        }

        return default;
    }

    public async ValueTask<TimeSpan> ExposureTimeAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();

        using var exposureResponse = await CallAsync("get_exposure", cancellationToken).ConfigureAwait(false);
        var exposure = TimeSpan.FromMilliseconds(exposureResponse.RootElement.GetProperty("result").GetInt32());
        GuideExposure = exposure;
        return exposure;
    }

    public async ValueTask<IReadOnlyList<string>> GetEquipmentProfilesAsync(CancellationToken cancellationToken = default)
    {
        using var response = await CallAsync("get_profiles", cancellationToken).ConfigureAwait(false);

        var profiles = new List<string>();
        var jsonResultArray = response.RootElement.GetProperty("result");
        foreach (var item in jsonResultArray.EnumerateArray())
        {
            if (item.GetProperty("name").GetString() is string name)
            {
                profiles.Add(name);
            }
        }

        return profiles;
    }

    static readonly TimeSpan DEFAULT_STOPCAPTURE_TIMEOUT = TimeSpan.FromSeconds(10);

    public event EventHandler<GuidingErrorEventArgs>? GuidingErrorEvent;

    protected virtual void OnGuidingErrorEvent(GuidingErrorEventArgs eventArgs) => GuidingErrorEvent?.Invoke(this, eventArgs);

    public event EventHandler<GuiderStateChangedEventArgs>? GuiderStateChangedEvent;

    /// <inheritdoc/>
    public event EventHandler<GuideCorrectionEventArgs>? GuideCorrectionEvent;

    protected virtual void OnGuiderStateChangedEvent(GuiderStateChangedEventArgs eventArgs) => GuiderStateChangedEvent?.Invoke(this, eventArgs);

    public async ValueTask<string?> GetActiveProfileNameAsync(CancellationToken cancellationToken = default)
    {
        using var profileResponse = await CallAsync("get_profile", cancellationToken).ConfigureAwait(false);

        if (profileResponse.RootElement.TryGetProperty("result", out var activeProfileProp)
            && activeProfileProp.TryGetProperty("name", out var nameProp)
            && nameProp.ValueKind is JsonValueKind.String
            && nameProp.GetString() is string name
        )
        {
            return name;
        }

        return null;
    }

    public async ValueTask ConnectEquipmentAsync(CancellationToken cancellationToken = default)
    {
        // this allows us to reuse the connection if we just want to connect to whatever profile has been selected by the user
        var activeProfileName = await GetActiveProfileNameAsync(cancellationToken).ConfigureAwait(false);
        if (activeProfileName is not null && _guiderDevice.ProfileName is { } chosenProfileName && !IsSameProfile(activeProfileName, chosenProfileName))
        {
            using var profilesResponse = await CallAsync("get_profiles", cancellationToken).ConfigureAwait(false);
            var profiles = profilesResponse.RootElement.GetProperty("result");
            int profileId = -1;
            foreach (var profile in profiles.EnumerateArray())
            {
                string? name = profile.GetProperty("name").GetString();
                Debug.WriteLine($"found profile {name}");
                if (IsSameProfile(name, chosenProfileName))
                {
                    profileId = profile.TryGetProperty("id", out var id) ? id.GetInt32() : -1;
                    Debug.WriteLine($"found profid {profileId}");
                    break;
                }
            }

            if (profileId == -1)
            {
                throw new GuiderException($"{Who} has no profile named \"{chosenProfileName}\". Choose another guider in the Equipment tab, or give the profile that name in PHD2.");
            }

            await StopCaptureAsync(DEFAULT_STOPCAPTURE_TIMEOUT, cancellationToken).ConfigureAwait(false);

            using var disconnectResponse = await CallAsync("set_connected", cancellationToken, false).ConfigureAwait(false);
            using var updateProfileResponse = await CallAsync("set_profile", cancellationToken, profileId).ConfigureAwait(false);
            Logger.LogInformation("{Who} was at the profile \"{Active}\" and is now at \"{Chosen}\".", Who, activeProfileName, chosenProfileName);
            activeProfileName = chosenProfileName;
        }

        // Only a name: the profile a guider is told to take is its device's, and one that names none goes with what is chosen in PHD2 by then.
        _selectedProfileName = activeProfileName ?? _selectedProfileName;

        using var connectResponse = await CallAsync("set_connected", cancellationToken, true).ConfigureAwait(false);
        _equipmentConnected = true;
    }

    /// <summary>PHD2 keeps a space before or after a profile's name, an address does not.</summary>
    private static bool IsSameProfile(string? name, string other) => string.Equals(name?.Trim(), other.Trim(), StringComparison.Ordinal);

    public async ValueTask DisconnectEquipmentAsync(CancellationToken cancellationToken = default)
    {
        _equipmentConnected = false;
        await StopCaptureAsync(DEFAULT_STOPCAPTURE_TIMEOUT, cancellationToken).ConfigureAwait(false);
        using var disconnectResponse = await CallAsync("set_connected", cancellationToken, false).ConfigureAwait(false);
    }

    public async ValueTask<(string? AppState, double AvgDist)> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        await AskWhereSilentAsync(cancellationToken).ConfigureAwait(false);

        using var @lock = await _sync.AcquireLockAsync(cancellationToken).ConfigureAwait(false);

        return (AppState, AverageDistance);
    }

    public async ValueTask<bool> IsGuidingAsync(CancellationToken cancellationToken = default)
    {
        var (appState, _) = await GetStatusAsync(cancellationToken).ConfigureAwait(false);

        return IsGuidingAppState(appState);
    }

    public async ValueTask PauseAsync(CancellationToken cancellationToken = default)
    {
        using var response = await CallAsync("set_paused", cancellationToken, true).ConfigureAwait(false);
    }

    public async ValueTask UnpauseAsync(CancellationToken cancellationToken = default)
    {
        using var response = await CallAsync("set_paused", cancellationToken, false).ConfigureAwait(false);

        // PHD2 says that it goes on, but not what it does: asked, or "Paused" stood until the next guide step.
        await AskAndNoteAppStateAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <remarks>
    /// The picture comes as a file, so only from a PHD2 on this computer, and only the file PHD2 makes for <c>save_image</c>
    /// (<see cref="Phd2SavedImage"/>): that file is read and deleted, and nothing else is touched (#2995). Otherwise there is no
    /// guide picture, which the log says.
    /// </remarks>
    public async ValueTask<string?> SaveImageAsync(string outputFolder, CancellationToken cancellationToken)
    {
        if (!Phd2SavedImage.IsThisComputer(_guiderDevice.Host))
        {
            Logger.LogWarning("No guide picture: {Phd2} is another computer, and PHD2 gives its picture only as a file of its own computer", Who);
            return null;
        }

        using var response = await CallAsync("save_image", cancellationToken).ConfigureAwait(false);
        if (response.RootElement.GetProperty("result").GetProperty("filename").GetString() is not { Length: > 0 } named)
        {
            return null;
        }
        if (Phd2SavedImage.TryResolve(named, Phd2DataFolder) is not { } saved)
        {
            Logger.LogWarning("No guide picture: {Phd2} named a file that is not one it makes in {Folder} for save_image", Who, Phd2DataFolder);
            return null;
        }

        var outputFolderFullName = Directory.CreateDirectory(outputFolder).FullName;
        var copiedFile = Path.Combine(outputFolderFullName, $"{Guid.NewGuid():D}.fits");
        File.Copy(saved, copiedFile);
        File.Delete(saved);

        return copiedFile;
    }

    /// <summary>Where the PHD2 of this account on this computer puts its files. A seam for a test, which has a folder of its own.</summary>
    internal string Phd2DataFolder { get; init; } = Phd2SavedImage.DefaultFolder;

    public override string ToString() =>
        Connected
            ? $"PHD2 {_guiderDevice.DeviceId} {Version}/{PHDSubvVersion}: AppState: {AppState ?? "Unkown"}"
            : $"PHD2 {_guiderDevice.DeviceId} not connected!";
}
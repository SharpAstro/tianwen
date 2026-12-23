using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using TianWen.Lib.Connections;

namespace TianWen.Lib.Tests;

/// <summary>
/// PHD2 at the other end of its event server, in memory. What it answers, what it refuses and what it says unasked follow PHD2's public source
/// (<c>event_server.cpp</c>, <c>phdcontrol.cpp</c>, <c>gear_dialog.cpp</c>); it can be closed, started again and made to hang, and a request can be held.
/// </summary>
internal sealed class FakePhd2
{
    private readonly Lock _gate = new Lock();
    private readonly List<Connection> _connections = [];
    private readonly Dictionary<string, HeldRequest> _held = [];
    private readonly List<string> _requests = [];
    private bool _runs = true;
    private string? _pausedFrom;

    /// <summary>The profiles, each with the id PHD2 gives it.</summary>
    public List<(int Id, string Name)> Profiles { get; } = [(1, "Simulator"), (2, "My Equipment"), (5, "Rig #2")];

    public int ProfileId { get; set; } = 1;

    public bool EquipmentConnected { get; private set; }

    /// <summary>What PHD2 says when its equipment does not connect, null where it does.</summary>
    public string? EquipmentFailure { get; set; }

    /// <summary>How often <c>guide</c> is refused before it is taken, as while PHD2 is still busy with a dither.</summary>
    public int GuideRefusals { get; set; }

    /// <summary>Whether a new connection is told PHD2's version and state unasked, as PHD2 does; a proxy in front of it may not.</summary>
    public bool Greets { get; set; } = true;

    /// <summary>A request has come, by its method. The driver waits for the answer meanwhile.</summary>
    public event Action<string>? RequestTaken;

    /// <summary>The state in the words PHD2 uses: Stopped, Selected, Calibrating, Guiding, LostLock, Paused, Looping.</summary>
    public string AppState { get; private set; } = "Stopped";

    /// <summary>Every request PHD2 has got, in order.</summary>
    public string[] Requests
    {
        get
        {
            lock (_gate)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>Whether a new calibration was asked for, per <c>guide</c> that PHD2 took.</summary>
    public List<bool> Recalibrations { get; } = [];

    /// <summary>What a computer does with a connection to PHD2's port: refused while PHD2 does not run, and greeted with PHD2's version and its state else.</summary>
    public Task<IUtf8TextBasedConnection> AcceptAsync()
    {
        lock (_gate)
        {
            if (!_runs)
            {
                return Task.FromException<IUtf8TextBasedConnection>(new SocketException((int)SocketError.ConnectionRefused));
            }

            var connection = new Connection(this);
            _connections.Add(connection);
            // A PHD2 that hangs greets nobody: the connection is the system's doing.
            if (Greets && !_held.ContainsKey(Everything))
            {
                connection.Say(Event("Version", ("PHDVersion", "2.6.13"), ("PHDSubver", "dev7")));
                connection.Say(Event("AppState", ("State", AppState)));
            }
            return Task.FromResult<IUtf8TextBasedConnection>(connection);
        }
    }

    /// <summary>PHD2 is closed: its connections end in good order.</summary>
    public void Quit()
    {
        lock (_gate)
        {
            _runs = false;
            _connections.ForEach(c => c.End());
            _connections.Clear();
        }
    }

    /// <summary>PHD2 is started again: nothing connected, nothing running, the profile it was closed with.</summary>
    public void Start()
    {
        lock (_gate)
        {
            _runs = true;
            _held.Clear();
            EquipmentConnected = false;
            AppState = "Stopped";
        }
    }

    /// <summary>Exposures without guiding, as after a press on PHD2's loop button.</summary>
    public void Loop()
    {
        lock (_gate)
        {
            AppState = "Looping";
            SayToAll(Event("LoopingExposures", ("Frame", 1)));
        }
    }

    /// <summary>Stops, and does not say so.</summary>
    public void StopWithoutAWord()
    {
        lock (_gate)
        {
            AppState = "Stopped";
        }
    }

    /// <summary>Says a line as it is.</summary>
    public void Say(string line)
    {
        lock (_gate)
        {
            SayToAll(line);
        }
    }

    private const string Everything = "*";

    /// <summary>PHD2 hangs: every connection stays, no request is answered.</summary>
    public HeldRequest Hang() => Hold(Everything);

    /// <summary>Holds the next answer to <paramref name="method"/> until <see cref="Release"/>.</summary>
    public HeldRequest Hold(string method)
    {
        lock (_gate)
        {
            return _held[method] = new HeldRequest();
        }
    }

    /// <summary>Lets go of what was held for <paramref name="method"/>, and answers it where it has come.</summary>
    public void Release(string method)
    {
        lock (_gate)
        {
            if (_held.Remove(method, out var held) && held.Request is { } request)
            {
                Answer(request.Connection, request.Line);
            }
        }
    }

    public sealed class HeldRequest
    {
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Ends once the request is there, unanswered.</summary>
        public Task Asked => _asked.Task;

        internal (Connection Connection, string Line)? Request { get; private set; }

        internal void Take(Connection connection, string line)
        {
            Request = (connection, line);
            _asked.TrySetResult();
        }
    }

    private void Take(Connection connection, string line)
    {
        lock (_gate)
        {
            var method = Parse(line)["method"]?.GetValue<string>() ?? "";
            _requests.Add(method);
            RequestTaken?.Invoke(method);
            if (_held.GetValueOrDefault(Everything) is { } hung)
            {
                hung.Take(connection, line);
            }
            else if (_held.GetValueOrDefault(method) is { } held)
            {
                held.Take(connection, line);
            }
            else
            {
                Answer(connection, line);
            }
        }
    }

    private void Answer(Connection connection, string line)
    {
        var request = Parse(line);
        var id = request["id"]?.GetValue<long>() ?? 0;
        var arguments = request["params"] as JsonArray;
        var argument = arguments is { Count: > 0 } ? arguments[0] : null;
        var capturing = AppState is not "Stopped";
        switch (request["method"]?.GetValue<string>())
        {
            case "get_app_state":
                Result(AppState);
                break;

            case "get_profile":
                Result(new JsonObject { ["id"] = ProfileId, ["name"] = Profiles.First(p => p.Id == ProfileId).Name });
                break;

            case "get_profiles":
                Result(new JsonArray([.. Profiles.Select(p => (JsonNode)new JsonObject { ["id"] = p.Id, ["name"] = p.Name })]));
                break;

            case "set_profile" when EquipmentConnected:
                Error("cannot set profile when equipment is connected");
                break;

            case "set_profile":
                ProfileId = argument?.GetValue<int>() ?? 0;
                Result(0);
                break;

            case "set_connected" when argument?.GetValue<bool>() is true:
                if (!EquipmentConnected && capturing)
                {
                    Error("cannot connect equipment when capture is active");
                }
                else if (!EquipmentConnected && EquipmentFailure is { } failure)
                {
                    Error(failure);
                }
                else
                {
                    EquipmentConnected = true;
                    Result(0);
                }
                break;

            case "set_connected" when EquipmentConnected && capturing:
                Error("cannot disconnect equipment while capture active");
                break;

            case "set_connected":
                EquipmentConnected = false;
                Result(0);
                break;

            case "get_exposure":
                Result(2000);
                break;

            case "get_pixel_scale":
                Result(1.23);
                break;

            case "get_settling":
                Result(false);
                break;

            case "set_paused" when argument?.GetValue<bool>() is true:
                (_pausedFrom, AppState) = (AppState, "Paused");
                SayToAll(Event("Paused"));
                Result(0);
                break;

            case "set_paused":
                AppState = _pausedFrom ?? AppState;
                SayToAll(Event("Resumed"));
                Result(0);
                break;

            case "clear_calibration" when argument is not null && argument.GetValue<string>() is not ("mount" or "ao" or "both"):
                Error("expected param \"mount\", \"ao\", or \"both\"", -32602);
                break;

            case "clear_calibration":
                Result(0);
                break;

            case "stop_capture":
                Result(0);
                if (capturing)
                {
                    var wasGuiding = AppState is "Guiding";
                    AppState = "Stopped";
                    if (wasGuiding)
                    {
                        SayToAll(Event("GuidingStopped"));
                    }
                    SayToAll(Event("LoopingExposuresStopped"));
                }
                break;

            case "guide" when !EquipmentConnected:
                Error("all equipment must be connected first");
                break;

            case "guide" when GuideRefusals > 0:
                GuideRefusals--;
                Error("Cannot initiate guide while dither is in progress");
                break;

            case "guide":
                Recalibrations.Add(arguments is { Count: > 1 } && arguments[1]?.GetValue<bool>() is true);
                if (AppState is "Looping")
                {
                    // It chooses its star while it takes the request, and says so before it answers.
                    AppState = "Selected";
                    SayToAll(Event("StarSelected", ("X", 512.3), ("Y", 384.1)));
                }
                Result(0);
                AppState = "Guiding";
                SayToAll(Event("StartGuiding"));
                SayToAll(Event("SettleBegin"));
                SayToAll(Event("AppState", ("State", AppState)));
                break;

            case var unknown:
                Error($"method not found: {unknown}");
                break;
        }

        void Result(JsonNode? result) => connection.Say(new JsonObject { ["jsonrpc"] = "2.0", ["result"] = result, ["id"] = id }.ToJsonString());

        void Error(string message, int code = 1) =>
            connection.Say(new JsonObject { ["jsonrpc"] = "2.0", ["error"] = new JsonObject { ["code"] = code, ["message"] = message }, ["id"] = id }.ToJsonString());
    }

    /// <summary>The guiding has settled, or has not: <paramref name="error"/> is PHD2's reason.</summary>
    public void SettleDone(string? error = null)
    {
        lock (_gate)
        {
            SayToAll(error is null
                ? Event("SettleDone", ("Status", 0), ("TotalFrames", 5), ("DroppedFrames", 0))
                : Event("SettleDone", ("Status", 1), ("Error", error), ("TotalFrames", 5), ("DroppedFrames", 0)));
        }
    }

    private void SayToAll(string line) => _connections.ForEach(c => c.Say(line));

    private static string Event(string name, params ReadOnlySpan<(string Name, JsonNode? Value)> fields)
    {
        var @event = new JsonObject { ["Event"] = name, ["Timestamp"] = 1798070400.5, ["Host"] = "obs", ["Inst"] = 1 };
        foreach (var (field, value) in fields)
        {
            @event[field] = value;
        }
        return @event.ToJsonString();
    }

    private static JsonObject Parse(string line) => JsonNode.Parse(line) as JsonObject ?? throw new JsonException($"Not a request: {line}");

    /// <summary>
    /// The driver's end. As with a <see cref="TcpClient"/>, <see cref="IsConnected"/> stays true after PHD2 closed its end, and the next write is what finds
    /// out: it is refused (measured on a loopback socket; over a network it can be taken, and lost).
    /// </summary>
    public sealed class Connection(FakePhd2 phd2) : IUtf8TextBasedConnection
    {
        private readonly Channel<string> _said = Channel.CreateUnbounded<string>();
        private volatile bool _endedByPhd2;
        private volatile bool _disposed;

        public bool IsConnected => !_disposed;

        public CommunicationProtocol HighLevelProtocol => CommunicationProtocol.JsonRPC;

        public ValueTask ConnectAsync(EndPoint endPoint, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        internal void Say(string line) => _said.Writer.TryWrite(line);

        internal void End()
        {
            _endedByPhd2 = true;
            _said.Writer.TryComplete();
        }

        public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken = default)
            => await _said.Reader.WaitToReadAsync(cancellationToken) && _said.Reader.TryRead(out var line) ? line : null;

        public ValueTask<bool> WriteLineAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_endedByPhd2)
            {
                throw new IOException("Unable to write data to the transport connection: An established connection was aborted by the software in your host machine.");
            }

            phd2.Take(this, System.Text.Encoding.UTF8.GetString(message.Span));
            return ValueTask.FromResult(true);
        }

        public void Dispose()
        {
            _disposed = true;
            _said.Writer.TryComplete();
        }
    }
}

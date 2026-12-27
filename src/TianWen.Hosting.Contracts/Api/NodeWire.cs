namespace TianWen.Hosting.Api;

/// <summary>
/// The version of the wire a node and its clients speak. A client and the node it spawns ship together, but a
/// node from an older install can still be running a night after an update, so the two compare this before
/// anything else (<c>GET /api/v1/node</c>), and never the build version.
/// </summary>
/// <remarks>
/// Raise it when a change would make an older client misread a newer node, or the reverse: a route removed or
/// renamed, a field whose meaning changed, an event a client must handle. Adding an endpoint or an optional
/// field does not raise it. The cooling ramp's rate (#1839) did not: it renamed the session configuration's two ramp times
/// to <c>CooldownMaxRate</c> / <c>WarmupMaxRate</c> and the cool request's <c>RampMinutes</c> to <c>MaxRateCPerMinute</c>,
/// all optional, so a side that does not know one reads it absent and ramps at its own default, never a jump; and a
/// client replaces an idle node of another build anyway.
/// </remarks>
public static class NodeWire
{
    /// <summary>
    /// 5: a window and a rig pair by two typed codes and talk encrypted (#2981): the ask carries the asker's key and there
    /// is no bearer token, so neither side can ask the other for control across this line. 4: a focus position the node has none of is null, never -1 (#1764), so a client of wire 3, whose focus position is a
    /// required number, cannot read a camera or focuser without one. 3: over TCP a command needs a grant (P6b, decision 13,
    /// #1021), so a client of wire 2 sees a rig and every command it sends is refused. 2: the native state plane sends an unknown number as null, never 0 (P5b part 2), so a client
    /// of wire 1, whose fields are required numbers, cannot read it.
    /// </summary>
    public const int Version = 5;

    /// <summary>The TCP port a node listens on for the LAN: a node run by hand, or one whose rig is shared.</summary>
    public const int LanPort = 1888;

    /// <summary>
    /// The text frame a client sends on its event socket to say it can SEE a prompt: its window is drawing, its loop is
    /// running (docs/plans/hardware-in-the-server.md, "A prompt is held only while a client can SEE it"). A client
    /// beats from the loop that draws it, never from its socket's own thread, so a frozen window falls silent while
    /// its socket stays open.
    /// </summary>
    public const string PresenceBeat = "BEAT";

    /// <summary>How often a client sends <see cref="PresenceBeat"/>, when its loop has asked for one since the last.</summary>
    public static readonly System.TimeSpan PresenceBeatInterval = System.TimeSpan.FromSeconds(1);

    /// <summary>How long a client may go without a beat and still count as seeing a prompt: a few missed beats.</summary>
    public static readonly System.TimeSpan PresenceLapse = System.TimeSpan.FromSeconds(5);

    /// <summary>
    /// The event a node pushes when a device's state changes, carrying the device's state under <c>Device</c>
    /// (<see cref="Dto.DeviceStateDto.TryFromEvent"/>). A latency hint: <c>GET /api/v1/devices/state</c> is authoritative.
    /// </summary>
    public const string DeviceStateEvent = "DEVICE-STATE";

    /// <summary>
    /// The event a node pushes for every profile it writes or deletes, whoever asked, carrying the change under
    /// <c>Profile</c> (<see cref="Dto.ProfileChangedDto.TryFromEvent"/>). A latency hint:
    /// <c>GET /api/v1/profiles/{id}</c> is authoritative.
    /// </summary>
    public const string ProfileChangedEvent = "PROFILE-CHANGED";

    /// <summary>
    /// The event a node pushes when a frame source shows a new frame, carrying its source and number under <c>Frame</c>
    /// (<see cref="Dto.FrameAvailableDto.TryFromEvent"/>). A latency hint: <c>GET /api/v1/frames/{source}/latest</c> is
    /// authoritative.
    /// </summary>
    public const string FrameAvailableEvent = "FRAME-AVAILABLE";

    /// <summary>
    /// The event a node pushes when who may command it changes: a request for control made, answered or withdrawn, a
    /// grant revoked, an application refused for the first time, allowed or revoked. It carries nothing, since who may
    /// command the rig is not for every watcher: a client that may manage access reads <c>GET /api/v1/node/access</c>.
    /// </summary>
    public const string AccessChangedEvent = "ACCESS-CHANGED";

    /// <summary>
    /// The event a node pushes for every USB device that arrives at its computer or leaves it, carrying the change under <c>Usb</c>
    /// (<see cref="Dto.UsbChangeDto.TryFromEvent"/>). A latency hint: <c>GET /api/v1/usb/changes</c> is authoritative.
    /// </summary>
    public const string UsbChangedEvent = "USB-CHANGED";

    /// <summary>How often a client asking for control polls its request, which is what keeps the request alive.</summary>
    public static readonly System.TimeSpan ControlRequestPollInterval = System.TimeSpan.FromSeconds(2);

    /// <summary>How long a request for control waits without a poll before it is withdrawn: its asker has gone.</summary>
    public static readonly System.TimeSpan ControlRequestLapse = System.TimeSpan.FromSeconds(15);

    /// <summary>How long a pairing waits for its codes, on both sides, before it is over.</summary>
    public static readonly System.TimeSpan PairingLifetime = System.TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long an ask holds the rig's one place while its key has not come (#2981): until then nobody at the rig can see
    /// it, so however often it is polled it gives the place up.
    /// </summary>
    public static readonly System.TimeSpan ControlKeyWait = System.TimeSpan.FromSeconds(10);

    /// <summary>The longest request body the routes read that anybody may ask of, in bytes (#2981); a longer one is a 413.</summary>
    public const long ControlRequestBodyLimit = 4 * 1024;

    /// <summary>
    /// How long the body of a command over TCP may take to arrive (#2995): the node reads it whole and only then judges who
    /// may command, so a longer wait is a 408.
    /// </summary>
    public static readonly System.TimeSpan CommandBodyTime = System.TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a mount's axis keeps moving after the last <c>POST /api/v1/devices/mount/move-axis</c> that asked for it:
    /// a client holding a move repeats the request well inside this (every half second is right), and one that stops
    /// asking, or dies, stops the axis within it. A move-axis used to run until something stopped it, so a client that
    /// died mid-move left the axis running.
    /// </summary>
    public static readonly System.TimeSpan MoveAxisLease = System.TimeSpan.FromSeconds(2);
}

/// <summary>
/// How a node process ends, for whoever started it: a keeper restarts a node that crashed, and must not restart
/// one that exited because another node already runs.
/// </summary>
public static class NodeExitCodes
{
    /// <summary>A clean stop.</summary>
    public const int Stopped = 0;

    /// <summary>The command line was wrong, or named a socket this system cannot bind (<see cref="NodeSocket.TryValidate"/>).</summary>
    public const int InvalidArguments = 2;

    /// <summary>Another node holds the lock on the socket, so this one never started.</summary>
    public const int AlreadyRunning = 3;

    /// <summary>A keeper's node crashed twice within a few minutes, so the keeper left it down.</summary>
    public const int CrashLoop = 4;

    /// <summary>A keeper could not start its node at all (the executable is missing or cannot run).</summary>
    public const int CouldNotStart = 5;

    /// <summary>
    /// The node stopped to start again at once, to apply a change it reads only at start (sharing the rig on the LAN).
    /// Its keeper starts it again, and does not count it as a crash.
    /// </summary>
    public const int Restart = 6;
}

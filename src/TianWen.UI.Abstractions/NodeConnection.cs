using LAN.Lib;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Hosting.Api;
using TianWen.Hosting.Dto;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;
using TianWen.RemoteClient;

namespace TianWen.UI.Abstractions;

/// <summary>
/// A node, live, as a view reads it: its client, its event stream and the <see cref="RemoteSessionMirror"/> that mirrors its
/// session, handed to a <see cref="ViewContext"/> so the tabs render it exactly as they render any session, and the profile
/// and devices the view shows of it. ONE for the machine's own node, over its socket (P6 of
/// docs/plans/hardware-in-the-server.md, #936), and for a rig over the LAN (<see cref="RemoteRigConnection"/>), so the two
/// are read the same way and a gap in one is a gap in both.
/// </summary>
public abstract class NodeConnection : IAsyncDisposable
{
    /// <summary>
    /// How often the node is re-asked which profile it runs, and for that profile. Slow on purpose: it changes when somebody
    /// reconfigures the rig, not during a night, so this is two orders of magnitude rarer than the state poll and its traffic
    /// is noise next to it.
    /// </summary>
    public static readonly TimeSpan ProfileRefreshInterval = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How often an idle view's devices are read, and how often while one moves (a focuser, or the mount slewing): the
    /// cadences this computer's idle view read its own devices at before the cut.
    /// </summary>
    public static readonly TimeSpan DevicesRefreshInterval = TimeSpan.FromSeconds(2);

    /// <inheritdoc cref="DevicesRefreshInterval"/>
    public static readonly TimeSpan DevicesRefreshIntervalMoving = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How often who may command the node is read when nothing has been pushed (P6b): a backstop only, since every change
    /// pushes <c>ACCESS-CHANGED</c>, which asks for a read at once.
    /// </summary>
    public static readonly TimeSpan AccessRefreshInterval = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly IDisposable _prompts;
    private readonly ITimeProvider _timeProvider;

    private string? _profileName;
    // UTC ticks of the last profile read, 0 for none yet (or a push that asked for one now). A long read and written
    // volatile, since the event stream, the render thread and a refresh all touch it.
    private long _profileCheckedUtcTicks;
    private int _profileRefreshInFlight;
    private string? _profileRevision;
    private long _devicesCheckedTicks;
    private int _devicesRefreshInFlight;
    private int _unansweredDeviceReads;
    private ImmutableDictionary<string, DeviceStateDto> _devices = ImmutableDictionary<string, DeviceStateDto>.Empty.WithComparers(DeviceUriExtensions.DeviceKeyComparer);
    private ImmutableArray<NodeDevice> _listed = [];

    private readonly RigKeys? _keys;
    // UTC ticks of the last read of who may command the node, 0 for none yet (or a push that asked for one now).
    private long _accessCheckedUtcTicks;
    private int _accessRefreshInFlight;
    private int _mayCommand;
    private NodeAccessDto? _access;
    private ControlAsk _ask = ControlAsk.None;
    private CancellationTokenSource? _asking;
    // The second code's entry and what it came to, while this client waits for it.
    private SecondCodeWait? _secondCode;
    private ControlReply? _reply;

    /// <summary>
    /// Connects <paramref name="context"/> to the node at <paramref name="transport"/> and starts mirroring it. No request is
    /// made here: the mirror's first poll is the first word, and <see cref="RemoteSessionMirror.Contact"/> says how it went.
    /// </summary>
    /// <param name="promptsApp">The app a prompt is brought to the front of, or null to leave it on its own view.</param>
    /// <param name="keys">The rigs this client paired with and its own key, or null to keep none.</param>
    private protected NodeConnection(ViewContext context, NodeTransport transport, GuiAppState? promptsApp, RigKeys? keys,
        ITimeProvider timeProvider, ILogger logger, CancellationToken cancellationToken)
    {
        Context = context;
        Transport = transport;
        _keys = keys;
        _timeProvider = timeProvider;
        Logger = logger;

        // The HTTP client's timeout is the backstop only (NodeTransport): the per-request budgets in NodeTimeouts are what
        // actually bite.
        _http = transport.CreateHttpClient();
        Client = new TianWenNodeClient(_http, timeProvider: timeProvider);
        // A view's frames are asked for while it is on screen (ViewContexts.PollAll), never here: every connected node would
        // otherwise pull full frames, which the mirror's opt-in exists to prevent.
        Mirror = new RemoteSessionMirror(Client, transport.CreateEventStream(timeProvider, logger), timeProvider, logger)
        {
            IsOnThisMachine = transport.SocketPath is not null,
        };

        // The payoff of the ISessionTelemetry split: from here the Live Session and Guider tabs render the node with no
        // knowledge of where it runs.
        context.LiveSession.ActiveSession = Mirror;
        context.Mirror = Mirror;
        // The node's prompts on its own view (and its Home card), answered back to it through the mirror.
        _prompts = LiveSessionPrompts.ShowOn(Mirror, context.LiveSession, promptsApp);
        Mirror.NodeEventNotTheSessions += OnNodeEvent;

        if (transport.IsWithheld)
        {
            Mirror.Withhold();
        }
        else
        {
            Mirror.Start(cancellationToken);
        }
    }

    /// <summary>
    /// The devices the node holds, connected or leased by a run, as a view knows them between reads (P6): a full read
    /// (<see cref="MaybeRefreshDevicesAsync"/>) replaces them, each <c>DEVICE-STATE</c> push replaces one. Every per-frame
    /// question a view asks of a device (is it connected, does a run hold it, what did it last read) answers from here, never
    /// with a request. Keyed by the hub's identity rule (scheme, host and path, <see cref="DeviceBase.SameDevice"/>).
    /// </summary>
    public ImmutableDictionary<string, DeviceStateDto> Devices => Volatile.Read(ref _devices);

    /// <summary>
    /// How many device reads in a row the node did not answer at all (no connection, or no reply within the budget), 0 once
    /// one is answered. For the host to tell a node that has gone from one that is quiet (<see cref="MaybeRefreshDevicesAsync"/>).
    /// </summary>
    public int UnansweredDeviceReads => Volatile.Read(ref _unansweredDeviceReads);

    /// <summary>What the node holds of the device <paramref name="deviceUri"/> names, or null when it holds nothing of it.</summary>
    public DeviceStateDto? Device(Uri deviceUri) => Devices.TryGetValue(KeyOf(deviceUri), out var device) ? device : null;

    /// <summary>Whether the node holds the device connected.</summary>
    public bool IsConnected(Uri deviceUri) => Device(deviceUri) is { Connected: true };

    /// <summary>
    /// Every device the node knows of, connected or not, as it last listed them (<see cref="RefreshListingAsync"/>, after a
    /// discovery): what the Equipment tab lists and assigns from. Empty until the first listing.
    /// </summary>
    public ImmutableArray<NodeDevice> Listed => _listed;

    /// <summary>
    /// Reads the node's device listing (<c>GET /api/v1/devices/structured</c>) into <see cref="Listed"/>. Answers the
    /// failure, or null once read.
    /// </summary>
    public async Task<string?> RefreshListingAsync(CancellationToken cancellationToken)
    {
        var listing = await Client.GetDevicesAsync(cancellationToken).ConfigureAwait(false);
        if (listing is not { IsSuccess: true, Value: { } devices })
        {
            return listing.Error ?? "The node did not list its devices";
        }
        var listed = ImmutableArray.CreateBuilder<NodeDevice>(devices.Length);
        foreach (var device in devices)
        {
            if (Uri.TryCreate(device.Uri, UriKind.Absolute, out _))
            {
                listed.Add(new NodeDevice(device));
            }
        }
        ImmutableInterlocked.InterlockedExchange(ref _listed, listed.ToImmutable());
        return null;
    }

    /// <summary>What the camera <paramref name="camera"/> is, as the node listed it; null for one it did not list.</summary>
    public CameraCapabilities? CameraCapabilitiesOf(Uri camera)
    {
        foreach (var device in Listed)
        {
            if (DeviceBase.SameDevice(device.DeviceUri, camera))
            {
                return device.Capabilities;
            }
        }
        return null;
    }

    /// <summary>
    /// Whether the node would let <paramref name="action"/> be done to the device, by the run it names as holding it: the
    /// ownership rule's own verdict and wording (<see cref="DeviceOwnershipVerdict"/>), sourced from the node, which holds
    /// the lease. For a view to say why before it asks; the node refuses the same action itself whatever a view says.
    /// </summary>
    public DeviceOwnershipVerdict Ownership(Uri deviceUri, DeviceAction action) =>
        new DeviceOwnershipVerdict(Device(deviceUri)?.LeaseOwner is { } owner ? new DeviceLease(deviceUri, owner) : null, action);

    /// <summary>The identity a device is keyed by, <see cref="DeviceUriExtensions.DeviceKey"/>, as <see cref="DeviceBase.SameDevice"/> compares.</summary>
    internal static string KeyOf(Uri deviceUri) => deviceUri.DeviceKey;

    private void OnNodeEvent(object? sender, WebSocketEventDto dto)
    {
        if (dto.Event is NodeWire.AccessChangedEvent)
        {
            // Who may command the node changed (a request, an answer, a grant revoked): read it at the next poll.
            Volatile.Write(ref _accessCheckedUtcTicks, 0);
            return;
        }
        if (ProfileChangedDto.TryFromEvent(dto, out var change))
        {
            // A write the node made, whoever asked for it: the profile is read again at the next poll rather than in two
            // minutes, unless the change is the revision already held (this client's own write, adopted as it was answered).
            if (!string.Equals(change.Revision, Volatile.Read(ref _profileRevision), StringComparison.Ordinal))
            {
                Volatile.Write(ref _profileCheckedUtcTicks, 0);
            }
            return;
        }
        if (!DeviceStateDto.TryFromEvent(dto, out var device) || !Uri.TryCreate(device.DeviceUri, UriKind.Absolute, out var uri))
        {
            return;
        }
        ImmutableInterlocked.AddOrUpdate(ref _devices, KeyOf(uri), device, (_, _) => device);
        LayOutIdleDevices();
    }

    /// <summary>
    /// The view's OTA panels and mount from the devices held, while the node runs no session (a run's state carries its own
    /// devices), and once the view's profile is known, since its OTAs are what the devices are laid out by. The profile's
    /// telescopes are also the frames the mirror fetches from a node with no session (a preview, a solve's frame).
    /// </summary>
    private void LayOutIdleDevices()
    {
        var view = Context.LiveSession;
        // What this layout was made from, beside the devices: a read that finds all three unchanged lays nothing out.
        Volatile.Write(ref _laidOutProfile, ProfileOnView);
        Volatile.Write(ref _laidOutWhileRunning, view.IsRunning ? 1 : 0);
        if (ProfileOnView?.Data is { } profile)
        {
            Mirror.IdleOtaCount = profile.OTAs.Length;
            if (!view.IsRunning)
            {
                RigDevices.Apply(view, profile, [.. Devices.Values]);
            }
        }
        view.NeedsRedraw = true;
    }

    /// <summary>The view context whose <see cref="ViewContext.LiveSession"/> this connection feeds.</summary>
    public ViewContext Context { get; }

    /// <summary>How the node is reached: its socket on this machine, or its address on the LAN.</summary>
    public NodeTransport Transport { get; }

    /// <summary>The node's API.</summary>
    public TianWenNodeClient Client { get; }

    /// <summary>The live mirror. Also the control surface of the node's runs (start, flats, abort, prompts).</summary>
    public RemoteSessionMirror Mirror { get; }

    private protected ILogger Logger { get; }

    /// <summary>What the node is called in this connection's log lines.</summary>
    private protected abstract string Name { get; }

    /// <summary>The profile the view plans with, given the one the node runs: that one, unless a subclass has a choice of its own.</summary>
    private protected virtual Guid? ProfileToPlanWith(Guid? running) => running;

    /// <summary>Where a profile read lands: the view's own profile for a rig; this computer's active profile for its node.</summary>
    private protected abstract void OnProfileRead(Profile profile);

    /// <summary>The profile the view shows, which its devices are laid out by.</summary>
    private protected abstract Profile? ProfileOnView { get; }

    /// <summary>
    /// The profile the node is set up to run, or <see langword="null"/> until it has been learned (and for a node with no
    /// active profile, or one too old to report it). Written by <see cref="MaybeRefreshProfileAsync"/> on a background task
    /// and read on the render thread, hence the volatile reference read.
    /// </summary>
    public string? ProfileName => Volatile.Read(ref _profileName);

    /// <summary>
    /// Whether <see cref="MaybeRefreshProfileAsync"/> would actually do anything. A synchronous predicate so a per-frame caller
    /// can skip the call entirely rather than allocating a completed task per connection per frame; the async path re-checks
    /// it, so this is one rule, not two.
    /// </summary>
    public bool ProfileRefreshDue =>
        Volatile.Read(ref _profileCheckedUtcTicks) is var last && (last == 0 || _timeProvider.GetUtcNow().UtcTicks - last >= ProfileRefreshInterval.Ticks);

    /// <summary>
    /// Re-asks the node which profile it runs, and reads the profile the view plans with whole (<see cref="OnProfileRead"/>,
    /// P5b part 8): its site is where the view's nights are planned and its twilight and clock are drawn, and its sensor the
    /// rectangle drawn at its pointing. At most once every <see cref="ProfileRefreshInterval"/> and never concurrently with
    /// itself. Returns <see langword="true"/> only when the name or the profile <i>changed</i> (by the revision the node reads
    /// it at), so a caller can redraw, and replan, on the transition rather than every tick.
    /// <para>
    /// A failure leaves the previous name in place and is <b>not</b> logged as a warning: the common cause is a node that has
    /// gone quiet, which the view already says plainly. Only a 404 clears the name, because that is the node stating it has
    /// no active profile.
    /// </para>
    /// </summary>
    public async Task<bool> MaybeRefreshProfileAsync(CancellationToken cancellationToken)
    {
        if (!ProfileRefreshDue)
        {
            return false;
        }

        // One in flight at a time. Claimed before the timestamp is written so a slow request cannot be joined by a second one
        // that sees a stale timestamp.
        if (Interlocked.CompareExchange(ref _profileRefreshInFlight, 1, 0) != 0)
        {
            return false;
        }

        try
        {
            Volatile.Write(ref _profileCheckedUtcTicks, _timeProvider.GetUtcNow().UtcTicks);
            var result = await Client.GetActiveProfileAsync(cancellationToken).ConfigureAwait(false);

            var resolved = result switch
            {
                { IsSuccess: true, Value: { } profile } => profile.Name,
                // The node answered that it has none -- that IS the answer, so drop any stale label.
                { IsNotFound: true } => null,
                // Unreachable or errored: keep what we had rather than blanking a good label.
                _ => ProfileName,
            };
            var changed = !string.Equals(resolved, ProfileName, StringComparison.Ordinal);
            Volatile.Write(ref _profileName, resolved);

            if (ProfileToPlanWith(result is { IsSuccess: true, Value: { } running } ? running.ProfileId : null) is { } profileId)
            {
                var detail = await Client.GetProfileAsync(profileId, cancellationToken).ConfigureAwait(false);
                if (detail is { IsSuccess: true, Value: { Data: { } data } profile }
                    && !string.Equals(profile.Revision, Volatile.Read(ref _profileRevision), StringComparison.Ordinal))
                {
                    Volatile.Write(ref _profileRevision, profile.Revision);
                    OnProfileRead(new Profile(profile.ProfileId, profile.Name, data));
                    changed = true;
                }
                else if (detail.Error is { } error && !detail.IsSuccess)
                {
                    // A failure keeps the profile held, as a failed name keeps the name: most often the node is quiet.
                    Logger.LogDebug("Could not read profile {ProfileId} of {Name}: {Error}", profileId, Name, error);
                }
            }

            return changed;
        }
        finally
        {
            Volatile.Write(ref _profileRefreshInFlight, 0);
        }
    }

    /// <summary>
    /// The revision the view's profile was read at (the hash of the node's stored bytes), which an edit of it names so the
    /// node can refuse one made against a profile that has moved on since (a 412); null until it has been read.
    /// </summary>
    public string? ProfileRevision => Volatile.Read(ref _profileRevision);

    /// <summary>
    /// Takes a profile this client wrote, as the node answered the write: its revision is the one the next edit names,
    /// and it is the view's profile from here, with no second read (the write's own <c>PROFILE-CHANGED</c> push is then
    /// at the revision held, and asks for none).
    /// </summary>
    public void AdoptProfileWrite(ProfileDetailDto written)
    {
        if (written.Data is not { } data)
        {
            return;
        }
        Volatile.Write(ref _profileRevision, written.Revision);
        OnProfileRead(new Profile(written.ProfileId, written.Name, data));
    }

    /// <summary>
    /// Whether <see cref="MaybeRefreshDevicesAsync"/> would read now: a synchronous check, as <see cref="ProfileRefreshDue"/>
    /// is, so the render loop asks it for nothing. Faster while a device moves, which is when the readout is watched.
    /// </summary>
    public bool DevicesRefreshDue
    {
        get
        {
            var last = Volatile.Read(ref _devicesCheckedTicks);
            return last == 0 || _timeProvider.GetElapsedTime(last) >= (AnyDeviceMoving(Context.LiveSession) ? DevicesRefreshIntervalMoving : DevicesRefreshInterval);
        }
    }

    private static bool AnyDeviceMoving(LiveSessionState view)
    {
        if (view.MountState.IsSlewing)
        {
            return true;
        }
        foreach (var ota in view.PreviewOTATelemetry)
        {
            if (ota.FocuserIsMoving)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Reads every device the node holds (<see cref="Devices"/>, the authoritative read the pushes between are hints to) and
    /// lays the view's idle panels out from them (P5b part 9, <see cref="RigDevices"/>): the OTA panels and the mount an idle
    /// Live Session lays out, and the mount its sky map draws. For the host to call while the view needs them, at most every
    /// <see cref="DevicesRefreshInterval"/> and never concurrently with itself. Returns <see langword="true"/> when what it
    /// read CHANGES what the view shows, so the caller redraws: a read that finds every device as it was held, under the
    /// profile and the run state the panels were last laid out for, lays nothing out and asks for no frame. It used to
    /// answer true for every read, and an idle rig redrew its whole window every two seconds for nothing (#2130).
    /// </summary>
    public async Task<bool> MaybeRefreshDevicesAsync(CancellationToken cancellationToken)
    {
        if (!DevicesRefreshDue)
        {
            return false;
        }
        if (Interlocked.CompareExchange(ref _devicesRefreshInFlight, 1, 0) != 0)
        {
            return false;
        }

        try
        {
            Volatile.Write(ref _devicesCheckedTicks, _timeProvider.GetTimestamp());
            var result = await Client.GetDeviceStatesAsync(cancellationToken).ConfigureAwait(false);
            if (result is not { IsSuccess: true, Value: { } devices })
            {
                // Most often the node is quiet, which the view already says: keep the last reading shown.
                Logger.LogDebug("Could not read the devices of {Name}: {Error}", Name, result.Error);
                if (result.StatusCode == (int)System.Net.HttpStatusCode.ServiceUnavailable)
                {
                    Interlocked.Increment(ref _unansweredDeviceReads);
                }
                return false;
            }
            Volatile.Write(ref _unansweredDeviceReads, 0);
            var read = Keyed(devices);
            var unchanged = SameReadings(Volatile.Read(ref _devices), read)
                && ReferenceEquals(Volatile.Read(ref _laidOutProfile), ProfileOnView)
                && Volatile.Read(ref _laidOutWhileRunning) == (Context.LiveSession.IsRunning ? 1 : 0);
            // The newest reading is held either way: its read time is what a telemetry sampler keys on.
            Volatile.Write(ref _devices, read);
            if (unchanged)
            {
                return false;
            }
            LayOutIdleDevices();
            return true;
        }
        finally
        {
            Volatile.Write(ref _devicesRefreshInFlight, 0);
        }
    }

    /// <summary>
    /// Reads the devices now, whatever the cadence says: after a device job this view started, so its row shows what the
    /// job did without waiting for the next read. Joins nothing and waits for nothing already in flight, which is
    /// reading the same thing.
    /// </summary>
    public Task<bool> RefreshDevicesNowAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _devicesCheckedTicks, 0);
        return MaybeRefreshDevicesAsync(cancellationToken);
    }

    /// <summary>
    /// Reads the view's profile now, whatever the cadence says: after this view switched the node's profile or the node
    /// wrote it for this view (a device setting, a connect's reconcile).
    /// </summary>
    public Task<bool> RefreshProfileNowAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _profileCheckedUtcTicks, 0);
        return MaybeRefreshProfileAsync(cancellationToken);
    }

    // What the idle panels were last laid out for. -1: never laid out, so the first read always is.
    private Profile? _laidOutProfile;
    private int _laidOutWhileRunning = -1;

    /// <summary>
    /// Whether two readings of the node's devices show the same thing: every device present in both and the same as the
    /// node itself compares it before a push (<see cref="DeviceStateDto.ShownBytes"/>: not the time it was read at, each
    /// sensor at the resolution it is shown, arrays by content).
    /// </summary>
    internal static bool SameReadings(ImmutableDictionary<string, DeviceStateDto> held, ImmutableDictionary<string, DeviceStateDto> read)
    {
        if (held.Count != read.Count)
        {
            return false;
        }

        foreach (var (key, device) in read)
        {
            if (!held.TryGetValue(key, out var was) || !was.ShownBytes().AsSpan().SequenceEqual(device.ShownBytes()))
            {
                return false;
            }
        }

        return true;
    }

    // RENDER THREAD ONLY: the periodic read in flight, handed back through its own task (the lock-free hand-off of
    // CLAUDE.md's Concurrency section). Never a tracked task: a tracked task's completion asks for a frame whatever it
    // found, which was one full redraw per read on an idle rig.
    private Task<bool>? _devicesRead;

    /// <summary>
    /// The periodic device read, pumped once per frame poll from the render thread: collects a read that has finished and
    /// starts one when <see cref="DevicesRefreshDue"/>. True when a finished read changed what the view shows;
    /// <paramref name="failure"/> is what a read threw, a cancellation excepted.
    /// </summary>
    public bool PumpDevicesRead(CancellationToken cancellationToken, out Exception? failure)
    {
        failure = null;
        var changed = false;
        if (_devicesRead is { IsCompleted: true } done)
        {
            _devicesRead = null;
            if (done.IsCompletedSuccessfully)
            {
                changed = done.Result;
            }
            else if (done.IsFaulted && !cancellationToken.IsCancellationRequested)
            {
                failure = done.Exception?.GetBaseException();
            }
        }

        if (_devicesRead is null && DevicesRefreshDue)
        {
            _devicesRead = Task.Run(() => MaybeRefreshDevicesAsync(cancellationToken), cancellationToken);
        }

        return changed;
    }

    private static ImmutableDictionary<string, DeviceStateDto> Keyed(IEnumerable<DeviceStateDto> devices)
    {
        var keyed = ImmutableDictionary.CreateBuilder<string, DeviceStateDto>(DeviceUriExtensions.DeviceKeyComparer);
        foreach (var device in devices)
        {
            if (Uri.TryCreate(device.DeviceUri, UriKind.Absolute, out var uri))
            {
                keyed[KeyOf(uri)] = device;
            }
        }
        return keyed.ToImmutable();
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Control (P6b of docs/plans/hardware-in-the-server.md, decision 13, #1021)
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>What a subclass notes when the rig's key has been kept.</summary>
    private protected virtual void OnKeyKept()
    {
    }

    /// <summary>
    /// Whether this client may command the node: always over its socket; over TCP only over an encrypted connection, once
    /// the node has said on it that this client's key is granted (<see cref="NodeInfoDto.CallerMayCommand"/>), which is read at first contact and after every
    /// <c>ACCESS-CHANGED</c> (<see cref="MaybeRefreshAccessAsync"/>). Until then a view of the node sees, and asks.
    /// </summary>
    public bool MayCommand => Transport.SocketPath is not null || Transport.IsEncrypted && Volatile.Read(ref _mayCommand) == 1;

    /// <summary>
    /// Who may command the node and who was refused, as it was last read, for the Sharing panel: read only while this client
    /// may manage it (<see cref="MayCommand"/>), null otherwise and until the first read.
    /// </summary>
    public NodeAccessDto? Access => Volatile.Read(ref _access);

    /// <summary>Where this client's own request for control stands (<see cref="AskForControlAsync"/>).</summary>
    public ControlAsk Ask => Volatile.Read(ref _ask);

    /// <summary>Whether <see cref="MaybeRefreshAccessAsync"/> would read now: a synchronous check, as <see cref="ProfileRefreshDue"/> is.</summary>
    public bool AccessRefreshDue =>
        Volatile.Read(ref _accessCheckedUtcTicks) is var last && (last == 0 || _timeProvider.GetUtcNow().UtcTicks - last >= AccessRefreshInterval.Ticks);

    /// <summary>
    /// Reads whether this client may command the node, and, if it may, who else may (<see cref="Access"/>). A grant the node
    /// no longer holds (revoked) makes this view see again; the rig's key is kept, so it goes on seeing encrypted and may
    /// ask again over that connection. At most every <see cref="AccessRefreshInterval"/> unless a push asked for it, and
    /// never concurrently with itself. Returns <see langword="true"/> when anything changed, so the caller redraws.
    /// </summary>
    public async Task<bool> MaybeRefreshAccessAsync(CancellationToken cancellationToken)
    {
        if (!AccessRefreshDue || Interlocked.CompareExchange(ref _accessRefreshInFlight, 1, 0) != 0)
        {
            return false;
        }

        try
        {
            Volatile.Write(ref _accessCheckedUtcTicks, _timeProvider.GetUtcNow().UtcTicks);
            var node = await Client.GetNodeAsync(cancellationToken).ConfigureAwait(false);
            if (node is not { IsSuccess: true, Value: { } info })
            {
                // A rig that answers with another key commands nothing of this client's any more, and offers to pair again.
                if (node.Refusal is not null && Interlocked.Exchange(ref _mayCommand, 0) == 1)
                {
                    Interlocked.Exchange(ref _access, null);
                    return true;
                }
                // Most often the node is quiet, which the view already says: keep what was known.
                Logger.LogDebug("Could not read who may command {Name}: {Error}", Name, node.Error);
                return false;
            }

            // Over plain HTTP anything may answer, so what it says of control counts for nothing.
            var mayCommand = Transport.SocketPath is not null || Transport.IsEncrypted && info.CallerMayCommand;
            var changed = Interlocked.Exchange(ref _mayCommand, mayCommand ? 1 : 0) != (mayCommand ? 1 : 0);

            NodeAccessDto? access = null;
            if (mayCommand)
            {
                var read = await Client.GetAccessAsync(cancellationToken).ConfigureAwait(false);
                access = read is { IsSuccess: true, Value: { } value } ? value : Access;
            }
            var previous = Interlocked.Exchange(ref _access, access);
            return changed || !ReferenceEquals(previous, access);
        }
        finally
        {
            Volatile.Write(ref _accessRefreshInFlight, 0);
        }
    }

    /// <summary>Reads who may command the node now, whatever the cadence says: after this client changed it.</summary>
    public Task<bool> RefreshAccessNowAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _accessCheckedUtcTicks, 0);
        return MaybeRefreshAccessAsync(cancellationToken);
    }

    /// <summary>
    /// The computer's name the pairing says of the other side, in the form a computer's name has, with where it is when
    /// it has none (<see cref="MachineNames.Shown"/>): until both codes are right this client shows nothing else of it.
    /// </summary>
    internal virtual string PairingName => $"the node at {Transport.BaseAddress.Host}";

    /// <summary>
    /// Asks the node's machine for control and pairs with it, by two codes of six digits (#2981): this client shows the
    /// first (<see cref="Ask"/>), which is typed on the rig; the rig then shows the second, which is typed here
    /// (<see cref="TypeSecondCode"/>). With the right one the rig's key is kept, and this answers true: the caller
    /// connects anew, over an encrypted connection. It ends by a decline, three wrong codes, five minutes or
    /// <see cref="CancelAsk"/>, and never starts again by itself. <paramref name="label"/> is this computer's name.
    /// </summary>
    public async Task<bool> AskForControlAsync(string label, CancellationToken cancellationToken)
    {
        var anotherKey = Mirror.Contact.Refusal is NodeContactRefusal.AnotherKey or NodeContactRefusal.NoKey;
        if (Transport.SocketPath is not null || MayCommand && !anotherKey)
        {
            return false;
        }
        using var asking = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (Interlocked.CompareExchange(ref _asking, asking, null) is not null)
        {
            return false;
        }

        var rig = PairingName;
        try
        {
            if (_keys is not { } keys || Context.NodeId is not { } nodeId)
            {
                return Ended(ControlAskState.Failed, "This computer has nowhere to keep a key, so it cannot pair");
            }
            SetAsk(new ControlAsk(ControlAskState.Asking, null, RigName: rig));
            // Over a plain connection only for a rig that answered with another key, or whose key cannot be read, because a
            // person asked to pair again;
            // the key held stays until the new second code was right.
            using var client = Transport.CreatePairingClient(_timeProvider, overPlain: Transport.IsEncrypted && anotherKey);

            var node = await client.GetNodeAsync(asking.Token).ConfigureAwait(false);
            if (node.Value is not { } info)
            {
                return Ended(ControlAskState.Failed, PairingWords.Of(node.Failure, node.Status, rig));
            }
            if (PairingWords.Versions(rig, info.WireVersion) is { } update)
            {
                return Ended(ControlAskState.Failed, update);
            }

            // An address can go stale and another rig answer there: what would be kept is its key under this rig's binding.
            if (!string.Equals(info.NodeId, nodeId, StringComparison.Ordinal))
            {
                return Ended(ControlAskState.Failed, $"Another node answers where {rig} was, so nothing was paired");
            }

            LanDeviceKey own;
            try
            {
                own = await keys.OwnForPairingAsync(asking.Token).ConfigureAwait(false);
            }
            catch (LanDeviceKeyException ex)
            {
                return Ended(ControlAskState.Failed, ex.Message);
            }

            var requested = await client.RequestControlAsync(label, asking.Token).ConfigureAwait(false);
            if (requested.Value is not { } ticket)
            {
                return Ended(ControlAskState.Failed, PairingWords.Of(requested.Failure, requested.Status, rig));
            }
            if (!IsTicket(ticket.Id) || !IsTicket(ticket.Secret))
            {
                return Ended(ControlAskState.Failed, PairingWords.Of(PairingFailure.Unreadable, 0, rig));
            }

            var asker = new LanPairingAsker(own, keys.Limit);
            byte[]? key;
            LanRefusal why;
            try
            {
                if (!asker.TryShowKey(ticket.Commitment, out key, out why))
                {
                    return Ended(ControlAskState.Failed, PairingWords.Of(why, rig));
                }
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                return Ended(ControlAskState.Failed, $"This computer could not count the code it would show, so it showed none: {ex.Message}");
            }

            var shown = await client.ShowKeyAsync(ticket, key, asking.Token).ConfigureAwait(false);
            if (shown.Value is not { } revealed)
            {
                return Ended(ControlAskState.Failed, PairingWords.Of(shown.Failure, shown.Status, rig));
            }
            if (!asker.TryFinish(revealed.Reveal, out var candidate, out why))
            {
                return Ended(ControlAskState.Failed, PairingWords.Of(why, rig));
            }
            if (candidate.Peer == own.Public)
            {
                return Ended(ControlAskState.Failed, $"{rig} is this computer's own node");
            }

            var started = _timeProvider.GetTimestamp();
            var wait = new SecondCodeWait(candidate.Reply);
            SetAsk(new ControlAsk(ControlAskState.Asking, null, PairingCode.Spaced(candidate.Code), RigName: rig));
            var lastAnswered = started;
            while (true)
            {
                await _timeProvider.SleepAsync(NodeWire.ControlRequestPollInterval, asking.Token).ConfigureAwait(false);
                if (_timeProvider.GetElapsedTime(started) >= NodeWire.PairingLifetime)
                {
                    return Ended(ControlAskState.Failed, $"Nobody typed the code on {rig} in time");
                }
                var polled = await client.PollAsync(ticket, asking.Token).ConfigureAwait(false);
                if (polled.Value is not { } outcome)
                {
                    // A node that stopped answering for as long as a request lives has let it lapse.
                    if (_timeProvider.GetElapsedTime(lastAnswered) >= NodeWire.ControlRequestLapse)
                    {
                        return Ended(ControlAskState.Failed, $"{rig} stopped answering, so the request lapsed");
                    }
                    continue;
                }
                lastAnswered = _timeProvider.GetTimestamp();
                if (outcome.State is ControlRequestState.Granted)
                {
                    break;
                }
                switch (outcome.State)
                {
                    case ControlRequestState.Pending:
                        continue;
                    case ControlRequestState.Declined:
                        return Ended(ControlAskState.Declined, $"{rig} declined, or the code was typed wrong there three times");
                    default:
                        return Ended(ControlAskState.Failed, $"The request lapsed on {rig}: ask again");
                }
            }

            Volatile.Write(ref _secondCode, wait);
            // The first code stays with the ask, so the card that shows it does not change its height while the second is typed.
            SetAsk(new ControlAsk(ControlAskState.AwaitingSecondCode, null, PairingCode.Spaced(candidate.Code), RigName: rig,
                TriesLeft: LanCodeEntry.DefaultTries));
            var left = NodeWire.PairingLifetime - _timeProvider.GetElapsedTime(started);
            if (left > TimeSpan.Zero)
            {
                using var late = CancellationTokenSource.CreateLinkedTokenSource(asking.Token);
                var timeout = _timeProvider.SleepAsync(left, late.Token).AsTask();
                await Task.WhenAny(wait.Right.Task, timeout).ConfigureAwait(false);
                await late.CancelAsync().ConfigureAwait(false);
            }
            asking.Token.ThrowIfCancellationRequested();
            if (!wait.Right.Task.IsCompleted)
            {
                return Ended(ControlAskState.Failed, $"Nobody typed the code of {rig} here in time");
            }
            if (!await wait.Right.Task.ConfigureAwait(false))
            {
                return Ended(ControlAskState.Failed, "That was the third wrong code, so the pairing is over");
            }

            keys.Keep(nodeId, candidate.Peer);
            OnKeyKept();
            Logger.LogInformation("Paired with {Name}", Name);
            SetAsk(ControlAsk.None);
            return true;
        }
        catch (OperationCanceledException) when (asking.IsCancellationRequested)
        {
            // Stopped asking, or the app is going: the request lapses on the node by itself.
            SetAsk(ControlAsk.None);
            return false;
        }
        finally
        {
            Volatile.Write(ref _secondCode, null);
            Interlocked.CompareExchange(ref _asking, null, asking);
        }

        bool Ended(ControlAskState state, string why)
        {
            SetAsk(new ControlAsk(state, why, RigName: rig));
            return false;
        }
    }

    /// <summary>
    /// The second code, typed here from the rig's screen. Taken only while this client waits for it, so one typed before the
    /// first code was right there says nothing and uses no try. Returns whether it was taken.
    /// </summary>
    public bool TypeSecondCode(string typed)
    {
        if (Volatile.Read(ref _secondCode) is not { } wait || Ask is not { State: ControlAskState.AwaitingSecondCode } ask)
        {
            return false;
        }
        if (wait.Entry.TryEnter(typed, out var left))
        {
            wait.Right.TrySetResult(true);
        }
        else if (left == 0)
        {
            wait.Right.TrySetResult(false);
        }
        else
        {
            SetAsk(ask with { TriesLeft = left });
        }
        return true;
    }

    /// <summary>Stops asking for control; the node lets the request lapse.</summary>
    public void CancelAsk() => Volatile.Read(ref _asking)?.Cancel();

    /// <summary>Where the code of a window that asks for control of this node is typed, on the node's Home card (#2981).</summary>
    public PairingCodeField RequestCode { get; } = new PairingCodeField();

    /// <summary>Where the code this node shows is typed while this client asks it for control (#2981).</summary>
    public PairingCodeField SecondCode { get; } = new PairingCodeField();

    /// <summary>What this client's last answer to a request for control of this node came to, until it is put away.</summary>
    public ControlReply? Reply
    {
        get => Volatile.Read(ref _reply);
        set => Volatile.Write(ref _reply, value);
    }

    private static bool IsTicket(string id) => id.Length is > 0 and <= 128 && System.Linq.Enumerable.All(id, char.IsAsciiHexDigit);

    private void SetAsk(ControlAsk ask)
    {
        Volatile.Write(ref _ask, ask);
        Context.LiveSession.NeedsRedraw = true;
    }

    /// <summary>The second code's one entry, for as long as the pairing waits for it, and whether it was typed right.</summary>
    private sealed class SecondCodeWait(string code)
    {
        public LanCodeEntry Entry { get; } = new LanCodeEntry(code);

        public TaskCompletionSource<bool> Right { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>What the view forgets of the node as the connection goes, beyond its session: a rig's view, its profile.</summary>
    private protected virtual void OnDetached()
    {
    }

    public async ValueTask DisposeAsync()
    {
        // Detach BEFORE tearing the mirror down: a render pass between dispose and detach would read a mirror whose poll loop
        // has already stopped, and show a frozen session as though live.
        Mirror.NodeEventNotTheSessions -= OnNodeEvent;
        CancelAsk();
        Context.LiveSession.ActiveSession = null;
        Context.Mirror = null;
        OnDetached();
        _prompts.Dispose();
        Context.LiveSession.PendingPrompt = null;

        await Mirror.DisposeAsync().ConfigureAwait(false);
        _http.Dispose();
        GC.SuppressFinalize(this);
    }
}

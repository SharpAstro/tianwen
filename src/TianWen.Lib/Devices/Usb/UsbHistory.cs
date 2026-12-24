using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using SharpAstro.Usb;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices.Discovery;
using TianWen.Lib.Sequencing;

namespace TianWen.Lib.Devices.Usb;

/// <summary>One arrival or removal, as the node keeps it.</summary>
/// <param name="HasArrived">Whether it arrived; false when it left.</param>
/// <param name="At">When, on the node's clock.</param>
/// <param name="Device">The device; one that left is described as it was while attached.</param>
/// <param name="Hub">The hub it is, or was, plugged into; null for one of the computer's own (root) hubs.</param>
/// <param name="SerialPort">The name of its serial port (<c>COM5</c>), or null: it has none, or its driver is still starting.</param>
public sealed record UsbEvent(bool HasArrived, DateTimeOffset At, UsbDevice Device, UsbDevice? Hub, string? SerialPort);

/// <summary>What there is to say about an incident that is over (<see cref="UsbHistory.Settle"/>).</summary>
/// <param name="At">When it began, seconds before anyone can say what it was; for what came back late, when it did.</param>
/// <param name="Line">For the log: every device by its USB name, and the hub by its place.</param>
/// <param name="Note">For a person, where devices the node uses were hit; null where none was.</param>
/// <param name="Devices">Those devices, by the key their URI is known by (its <c>DeviceKey</c>).</param>
public sealed record UsbReport(DateTimeOffset At, string Line, SessionNote? Note, ImmutableArray<string> Devices);

/// <summary>
/// What has come and gone on this computer's USB while the node runs (#1745), folded into incidents: what leaves together is one thing that
/// happened, however many changes it is reported as.
/// </summary>
/// <remarks>
/// One writer, the node's watch, which hands on each change (<see cref="Take"/>) and comes back when an incident is due (<see cref="Settle"/>).
/// Everyone else reads, from any thread: the state is immutable and replaced whole.
/// </remarks>
public sealed class UsbHistory(ITimeProvider timeProvider) : IUsbHistory
{
    /// <summary>What leaves this soon after another left for the same reason: a hub's devices are reported one by one, not always in one go.</summary>
    internal static readonly TimeSpan Together = TimeSpan.FromSeconds(2);

    /// <summary>How long nothing more is seen of an incident that is over, once everything is back.</summary>
    internal static readonly TimeSpan Quiet = TimeSpan.FromSeconds(2);

    /// <summary>The same while something is missing: time enough for a hub and what is on it to come back one after the other.</summary>
    internal static readonly TimeSpan WaitForReturn = TimeSpan.FromSeconds(10);

    /// <summary>How many incidents are kept, each with the devices attached before it.</summary>
    internal const int IncidentCapacity = 64;

    /// <summary>How many arrivals and removals are kept.</summary>
    internal const int EventCapacity = 256;

    private sealed record State(ImmutableArray<UsbIncident> Incidents, ImmutableArray<UsbEvent> Events, ImmutableArray<ListedSerialPort> Ports);

    private State _state = new State([], [], []);

    /// <summary>The arrivals and removals so far, the newest last, the oldest dropped past <see cref="EventCapacity"/>.</summary>
    public ImmutableArray<UsbEvent> Events => Volatile.Read(ref _state).Events;

    /// <summary>When the next incident is over unless more of it is seen; null while none is open.</summary>
    public DateTimeOffset? NextDue
    {
        get
        {
            DateTimeOffset? next = null;
            foreach (var incident in Volatile.Read(ref _state).Incidents)
            {
                if (!incident.IsOver && (next is not { } sooner || incident.DueAt < sooner))
                {
                    next = incident.DueAt;
                }
            }
            return next;
        }
    }

    /// <summary>
    /// Takes in one change. Answers it as it is kept, or null for a device that was attached when the watch began, which is no event.
    /// </summary>
    /// <param name="change">The change.</param>
    /// <param name="inUse">The devices the node is using, asked for as an incident begins: a driver may be gone by the time it is over.</param>
    public UsbEvent? Take(UsbBusChange change, Func<IReadOnlyList<DeviceBase>> inUse)
    {
        var now = timeProvider.GetUtcNow();
        var state = Volatile.Read(ref _state);

        if (change.Kind is UsbChangeKind.Left)
        {
            return Keep(state with { Incidents = WithDeparture(state, change, now, inUse) }, change, hasArrived: false);
        }

        // The newest first: a device that drops off again and again is missing from the last of them.
        for (var i = state.Incidents.Length - 1; i >= 0; i--)
        {
            var incident = state.Incidents[i];
            if (incident.MissingOne(change.Device) is { } gone)
            {
                incident = incident with { Back = incident.Back.Add(gone.InstanceId, new UsbMoment(change.Device, change.At)), IsOver = false };
                return Keep(state with { Incidents = state.Incidents.SetItem(i, SeenAt(incident, now)) }, change, hasArrived: true);
            }
        }

        // Attached before the watch began, and nobody missed it. A watch that broke and began again finds what came back meanwhile above,
        // and while it is still listing what is attached, what it has not come to yet is not missing.
        if (change.Kind is UsbChangeKind.Present)
        {
            if (state.Incidents.Any(incident => !incident.IsOver && incident.DueAt < now + Quiet))
            {
                Volatile.Write(ref _state, state with
                {
                    Incidents = [.. state.Incidents.Select(incident => incident.DueAt < now + Quiet ? incident with { DueAt = now + Quiet } : incident)],
                });
            }
            return null;
        }

        // Another device is in this socket now, so a port that was there is gone for good.
        var ports = state.Ports.RemoveAll(port => UsbIncident.IsSameId(port.UsbLocation, change.Device.LocationPath));
        return Keep(state with { Incidents = WithArrival(state, change, now), Ports = ports }, change, hasArrived: true);
    }

    /// <summary>
    /// Takes in the computer's serial ports as they are now. A port says which USB device a mount or a focuser is, and it goes when the
    /// device does, so one that is away keeps the last it had, unless another device has that name or that socket by now.
    /// </summary>
    public void TakePorts(IReadOnlyList<ListedSerialPort> ports)
    {
        var state = Volatile.Read(ref _state);
        ListedSerialPort[] now = [.. ports.Where(static port => port.UsbLocation is not null)];
        ImmutableArray<ListedSerialPort> onUsb =
        [
            .. now,
            .. state.Ports.Where(old => !now.Any(port => UsbIncident.IsSameId(port.UsbLocation, old.UsbLocation) || StoredSerialPort.IsSamePort(port.Port, old.Port))),
        ];

        // Only the newest event of a socket is about what is in it now.
        var events = state.Events.ToBuilder();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = events.Count - 1; i >= 0; i--)
        {
            if (events[i] is { Device.LocationPath: { } location } known && seen.Add(location) && known is { HasArrived: true, SerialPort: null })
            {
                events[i] = known with { SerialPort = PortOf(known.Device, onUsb) };
            }
        }

        Volatile.Write(ref _state, state with { Ports = onUsb, Events = events.ToImmutable() });
    }

    /// <summary>What there is to say of the incidents that are over by now.</summary>
    /// <param name="inUse">The devices the node is using now.</param>
    public ImmutableArray<UsbReport> Settle(IReadOnlyList<DeviceBase> inUse)
    {
        var now = timeProvider.GetUtcNow();
        var state = Volatile.Read(ref _state);
        var reports = ImmutableArray.CreateBuilder<UsbReport>();
        var kept = ImmutableArray.CreateBuilder<UsbIncident>(state.Incidents.Length);
        foreach (var incident in state.Incidents)
        {
            if (incident.IsOver || incident.DueAt > now)
            {
                kept.Add(incident);
                continue;
            }

            var over = incident with { IsOver = true };
            reports.Add(ReportOf(over, state.Ports, inUse));
            // One that only brought devices has nothing more to answer.
            if (!over.Left.IsEmpty)
            {
                kept.Add(over with { BackWhenSaid = over.Back, New = [] });
            }
        }

        if (reports.Count > 0)
        {
            Volatile.Write(ref _state, state with { Incidents = kept.ToImmutable() });
        }
        return reports.ToImmutable();
    }

    /// <inheritdoc />
    public UsbTrouble? TroubleOf(DeviceBase device, DateTimeOffset since)
    {
        var incidents = Volatile.Read(ref _state).Incidents;
        UsbAway? last = null;
        var times = 0;
        var timesWithItsHub = 0;
        for (var i = incidents.Length - 1; i >= 0; i--)
        {
            // One it was back from before then is another story.
            if (incidents[i].AwayOf(device) is not { } away || away.BackAt < since)
            {
                continue;
            }

            last ??= away;
            times++;
            timesWithItsHub += away.WithItsHub ? 1 : 0;
        }

        return last is { } latest
            ? new UsbTrouble(UsbWords.Beside(latest, times, timesWithItsHub, timeProvider.GetUtcNow()), IsItsHub: timesWithItsHub == times)
            : null;
    }

    private UsbEvent Keep(State state, UsbBusChange change, bool hasArrived)
    {
        var kept = new UsbEvent(hasArrived, change.At, change.Device, UsbIncident.HubOf(change.Device, change.Attached),
            // A port that was in this socket may have been another device's: an arrival's own is known once the ports are read again.
            hasArrived ? null : PortOf(change.Device, state.Ports));
        Volatile.Write(ref _state, state with
        {
            Incidents = Newest(state.Incidents, IncidentCapacity),
            Events = Newest(state.Events.Add(kept), EventCapacity),
        });
        return kept;
    }

    private static ImmutableArray<UsbIncident> WithDeparture(State state, UsbBusChange change, DateTimeOffset now, Func<IReadOnlyList<DeviceBase>> inUse)
    {
        var gone = new UsbMoment(change.Device, change.At);
        // One that left in it already is back and leaves again: that is the next time.
        if (state.Incidents is [.., { IsOver: false, LastLeftSeenAt: { } last } newest] && now - last <= Together && !newest.HasLeft(change.Device))
        {
            var before = newest.Before.Any(device => UsbIncident.IsSameId(device.InstanceId, change.Device.InstanceId))
                ? newest.Before
                : [.. newest.Before, change.Device];
            return state.Incidents.SetItem(state.Incidents.Length - 1,
                SeenAt(newest with { Before = before, Left = newest.Left.Add(gone), LastLeftSeenAt = now }, now));
        }

        return state.Incidents.Add(SeenAt(new UsbIncident(change.Attached, state.Ports, inUse()) { Left = [gone], LastLeftSeenAt = now }, now));
    }

    private static ImmutableArray<UsbIncident> WithArrival(State state, UsbBusChange change, DateTimeOffset now)
        => state.Incidents is [.., { IsOver: false } newest]
            ? state.Incidents.SetItem(state.Incidents.Length - 1, SeenAt(newest with { New = newest.New.Add(new UsbMoment(change.Device, change.At)) }, now))
            : state.Incidents.Add(SeenAt(new UsbIncident(change.Attached, state.Ports, []) { New = [new UsbMoment(change.Device, change.At)] }, now));

    private static UsbIncident SeenAt(UsbIncident incident, DateTimeOffset now)
        => incident with { DueAt = now + (incident.IsSomethingMissing ? WaitForReturn : Quiet) };

    private static UsbReport ReportOf(UsbIncident incident, ImmutableArray<ListedSerialPort> portsNow, IReadOnlyList<DeviceBase> inUseNow)
    {
        var isLate = incident.BackWhenSaid is not null;
        var said = new List<string>();
        UsbAway? AwayOf(UsbMoment gone) => incident.AwayOf(gone.Device, NameOf(gone.Device, incident.Ports));

        var left = WithoutHubs(incident.Left);
        if (isLate)
        {
            var away = left.Select(AwayOf).OfType<UsbAway>().ToArray();
            // Its hub is back, and none of them yet.
            var hubs = away.Any(static a => a.IsNews) ? [] : incident.Left.Except(left).Select(AwayOf).OfType<UsbAway>().Where(static a => a.IsNews);
            said.Add(UsbWords.Late([.. hubs, .. away]));
        }
        else if (!left.IsEmpty)
        {
            said.Add(UsbWords.Incident([.. left.Select(AwayOf).OfType<UsbAway>()], inUse: false));
            said.AddRange(left.Select(gone => incident.HubItLeftWith(gone.Device)).OfType<UsbDevice>().Distinct().Select(PlaceOf));
        }
        if (!incident.New.IsEmpty)
        {
            said.Add(UsbWords.Arrived([.. WithoutHubs(incident.New).Select(arrived => NameOf(arrived.Device, portsNow))]));
        }

        var hit = incident.InUse.Concat(inUseNow)
            .DistinctBy(static device => device.DeviceUri.DeviceKey, DeviceUriExtensions.DeviceKeyComparer)
            .Select(device => (Device: device, Away: incident.AwayOf(device)))
            .Where(static it => it.Away is not null)
            .Select(static it => (it.Device, Away: it.Away.GetValueOrDefault()))
            .ToArray();
        // Of one that was said already, only what is back since is news.
        var note = hit.Length == 0 || isLate && !hit.Any(static it => it.Away.IsNews) ? (SessionNote?)null : NoteOn([.. hit.Select(static it => it.Away)], isLate);
        if (note is not null)
        {
            said.Add($"In use here: {UsbWords.Names([.. hit.Select(static it => it.Device.DisplayName)])}.");
        }

        var began = incident.BackWhenSaid is { } before ? incident.Back.Where(back => !before.ContainsKey(back.Key)).Min(static back => back.Value.At)
            : (incident.Left.IsEmpty ? incident.New : incident.Left).Min(static moment => moment.At);
        return new UsbReport(began, string.Join(' ', said), note, note is null ? [] : [.. hit.Select(static it => it.Device.DeviceUri.DeviceKey)]);
    }

    private static SessionNote NoteOn(IReadOnlyCollection<UsbAway> away, bool isLate)
        => isLate ? new SessionNote(NotificationSeverity.Info, UsbWords.Late(away), NoteKind.UsbDeviceBack)
            : new SessionNote(NotificationSeverity.Warning, UsbWords.Incident(away, inUse: true),
                away.Any(static a => a.BackAt is null) ? NoteKind.UsbDeviceGone : NoteKind.UsbDeviceDropped);

    /// <summary>A hub is named by what is on it; one that had nothing on it is a device like any other.</summary>
    private static ImmutableArray<UsbMoment> WithoutHubs(ImmutableArray<UsbMoment> all)
        => all.Any(static one => !one.Device.IsHub) ? [.. all.Where(static one => !one.Device.IsHub)] : all;

    private static string NameOf(UsbDevice device, ImmutableArray<ListedSerialPort> ports)
        // Windows' own name for a serial bridge ends in its port already.
        => PortOf(device, ports) is { } port && !device.DisplayName.Contains(port, StringComparison.OrdinalIgnoreCase)
            ? $"{device.DisplayName} ({port})"
            : device.DisplayName;

    /// <summary>Which hub it was, for whoever goes looking for it: they are all called "USB2.0 Hub".</summary>
    private static string PlaceOf(UsbDevice hub)
        => $"The hub: {hub.DisplayName}, {hub.VendorId:x4}:{hub.ProductId:x4}, at {hub.LocationPath ?? hub.InstanceId}.";

    private static string? PortOf(UsbDevice device, ImmutableArray<ListedSerialPort> ports)
    {
        foreach (var port in ports)
        {
            if (UsbIncident.IsSameId(port.UsbLocation, device.LocationPath))
            {
                return ISerialConnection.RemoveProtoPrrefix(port.Port);
            }
        }
        return null;
    }

    private static ImmutableArray<T> Newest<T>(ImmutableArray<T> all, int capacity)
        => all.Length <= capacity ? all : all.RemoveRange(0, all.Length - capacity);
}

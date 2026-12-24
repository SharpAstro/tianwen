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

    /// <summary>
    /// When the serial ports are read again, counted from its arrival, for a device that is in the socket of a missing serial adapter and has no port yet
    /// (<see cref="UsbIncident.ReplacedBy"/>). Windows installs a driver in seconds where it has it and in minutes where it has to fetch it, and nothing on
    /// the bus says when it is done.
    /// </summary>
    internal static readonly ImmutableArray<TimeSpan> PortLooks = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)];

    /// <summary>How many incidents are kept, each with the devices attached before it. One that something is still away from goes last.</summary>
    internal const int IncidentCapacity = 64;

    /// <summary>How many arrivals and removals are kept.</summary>
    internal const int EventCapacity = 256;

    /// <param name="PortsReadAt">When <paramref name="Ports"/> was read (<see cref="TakePorts"/>).</param>
    private sealed record State(ImmutableArray<UsbIncident> Incidents, ImmutableArray<UsbEvent> Events, ImmutableArray<ListedSerialPort> Ports, DateTimeOffset PortsReadAt);

    private State _state = new State([], [], [], DateTimeOffset.MinValue);

    /// <summary>The arrivals and removals so far, the newest last, the oldest dropped past <see cref="EventCapacity"/>.</summary>
    public ImmutableArray<UsbEvent> Events => Volatile.Read(ref _state).Events;

    /// <summary>
    /// When to look again (<see cref="TakePorts"/>, then <see cref="Settle"/>): the next incident is over then unless more of it is seen, or an adapter may have
    /// its port (<see cref="PortLooks"/>). Null while there is nothing to come back for.
    /// </summary>
    public DateTimeOffset? NextDue
    {
        get
        {
            var state = Volatile.Read(ref _state);
            return state.Incidents.Where(static incident => !incident.IsOver).Select(static incident => (DateTimeOffset?)incident.DueAt)
                .Concat(NewestOfEachSocket(state.Events).Select(i => NextPortLook(state, state.Events[i])))
                .Min();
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

        // A camera without its firmware is not back yet, and has not left once it has it: it is on its way.
        if (IsBeforeItsFirmware(change, state.Incidents))
        {
            ImmutableArray<UsbIncident> waiting =
                [.. state.Incidents.Select(incident => !incident.IsOver && incident.IsWaitingFor(change.Device) ? SeenAt(incident, now) : incident)];
            return Keep(state with { Incidents = waiting }, change, hasArrived: change.Kind is not UsbChangeKind.Left);
        }

        if (change.Kind is UsbChangeKind.Left)
        {
            return Keep(state with { Incidents = WithDeparture(state, change, now, inUse) }, change, hasArrived: false);
        }

        state = state with { Incidents = WithoutBareFormOf(change.Device, state.Incidents) };

        // Back where it was, whenever it left.
        if (MissedBy(state.Incidents, incident => incident.MissingOne(change.Device)) is { } own)
        {
            return Keep(state with { Incidents = WithReturn(state.Incidents, own, change, now) }, change, hasArrived: true);
        }

        // Or plugged in elsewhere. What a new watch lists may have been attached beside the missing one all along.
        var isListed = change.Kind is UsbChangeKind.Present;
        if (MissedBy(state.Incidents, incident => isListed && incident.WasAttached(change.Device) ? null : incident.MissingOneLike(change.Device)) is { } alike)
        {
            var (index, gone) = alike;
            var incident = state.Incidents[index];
            if (!incident.IsOneOfMany(gone))
            {
                return Keep(state with { Incidents = WithReturn(state.Incidents, alike, change, now) }, change, hasArrived: true);
            }

            state = state with { Incidents = state.Incidents.SetItem(index, WithPerhapsBack(incident, gone, change.Device, change.At)) };
        }

        // Attached before the watch began, and nobody missed it. A watch that broke and began again finds what came back meanwhile above,
        // and while it is still listing what is attached, what it has not come to yet is not missing.
        if (isListed)
        {
            Volatile.Write(ref _state, state with
            {
                Incidents = [.. state.Incidents.Select(incident => incident.DueAt < now + Quiet ? incident with { DueAt = now + Quiet } : incident)],
            });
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

        var events = state.Events.ToBuilder();
        var incidents = state.Incidents;
        foreach (var i in NewestOfEachSocket(state.Events))
        {
            if (state.Events[i] is { HasArrived: true, SerialPort: null } arrival && PortOf(arrival.Device, onUsb) is { } port)
            {
                events[i] = arrival with { SerialPort = port };
                // Now it is known to be a serial adapter, and so what the one before it in this socket was replaced by.
                incidents = [.. incidents.Select(incident => incident.ReplacedBy(arrival.Device) is { } gone ? WithPerhapsBack(incident, gone, arrival.Device, arrival.At) : incident)];
            }
        }

        Volatile.Write(ref _state, new State(incidents, events.ToImmutable(), onUsb, PortsReadAt: timeProvider.GetUtcNow()));
    }

    /// <summary>The newest event of each socket, by its place in <paramref name="events"/>: only that one is about what is in the socket now.</summary>
    private static IEnumerable<int> NewestOfEachSocket(ImmutableArray<UsbEvent> events)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = events.Length - 1; i >= 0; i--)
        {
            if (events[i].Device.LocationPath is { } location && seen.Add(location))
            {
                yield return i;
            }
        }
    }

    /// <summary>When the ports are read again for <paramref name="newest"/>, the newest event of its socket (<see cref="PortLooks"/>); null for most.</summary>
    private static DateTimeOffset? NextPortLook(State state, UsbEvent newest)
        => newest is { HasArrived: true, SerialPort: null, Device.IsHub: false } && state.Incidents.Any(incident => incident.ReplacedBy(newest.Device) is not null)
            ? PortLooks.Select(after => (DateTimeOffset?)(newest.At + after)).FirstOrDefault(at => at > state.PortsReadAt)
            : null;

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
            if (ReportOf(over, state.Ports, inUse) is { } report)
            {
                reports.Add(report);
            }
            // One that only brought devices has nothing more to answer.
            if (!over.Left.IsEmpty)
            {
                kept.Add(over with { BackWhenSaid = over.Back, New = [] });
            }
        }

        Volatile.Write(ref _state, state with { Incidents = kept.ToImmutable() });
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
            // One it was back from before then, or may have been, is another story.
            if (incidents[i].AwayOf(device) is not { } away || (away.BackAt ?? away.PerhapsBackAt) < since)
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
            Incidents = WithinCapacity(state.Incidents),
            Events = Newest(state.Events.Add(kept), EventCapacity),
        });
        return kept;
    }

    /// <summary>
    /// Whether the change is of a camera that has yet to load its firmware (<see cref="UsbDeviceMatch.IsBareFormOf"/>), as far as anyone can
    /// tell yet: what it is with its firmware is missing, or attached already. One that nobody has seen before arrives like any other device.
    /// </summary>
    private static bool IsBeforeItsFirmware(UsbBusChange change, ImmutableArray<UsbIncident> incidents)
        => incidents.Any(incident => incident.IsWaitingFor(change.Device))
            || change.Kind is UsbChangeKind.Left && change.Attached.Any(other => UsbDeviceMatch.IsBareFormOf(change.Device, other));

    /// <summary>
    /// Without what <paramref name="arrived"/> was before it had its firmware, and with it the incidents that were nothing else: one camera was
    /// plugged in, and nothing left.
    /// </summary>
    private static ImmutableArray<UsbIncident> WithoutBareFormOf(UsbDevice arrived, ImmutableArray<UsbIncident> incidents)
    {
        bool IsIt(UsbMoment one) => UsbDeviceMatch.IsBareFormOf(one.Device, arrived);
        return
        [
            .. incidents.Select(incident => incident with { Left = incident.Left.RemoveAll(IsIt), New = incident.New.RemoveAll(IsIt) })
                .Where(static incident => !incident.Left.IsEmpty || !incident.New.IsEmpty),
        ];
    }

    /// <summary>
    /// The newest incident that misses what arrived, and what it left as there; null where none does. The newest, since a device that drops off
    /// again and again is missing from the last of them, and of two alike the last to leave is the one in somebody's hand.
    /// </summary>
    private static (int Index, UsbDevice Gone)? MissedBy(ImmutableArray<UsbIncident> incidents, Func<UsbIncident, UsbDevice?> missing)
    {
        for (var i = incidents.Length - 1; i >= 0; i--)
        {
            if (missing(incidents[i]) is { } gone)
            {
                return (i, gone);
            }
        }
        return null;
    }

    private static ImmutableArray<UsbIncident> WithReturn(ImmutableArray<UsbIncident> incidents, (int Index, UsbDevice Gone) missed, UsbBusChange change, DateTimeOffset now)
    {
        var incident = incidents[missed.Index];
        incident = incident with { Back = incident.Back.Add(missed.Gone.InstanceId, new UsbMoment(change.Device, change.At)), IsOver = false };
        return incidents.SetItem(missed.Index, SeenAt(incident, now));
    }

    private static UsbIncident WithPerhapsBack(UsbIncident incident, UsbDevice gone, UsbDevice arrived, DateTimeOffset at)
        => incident with { PerhapsBack = incident.PerhapsBack.Add(gone.InstanceId, new UsbMoment(arrived, at)) };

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

        ImmutableArray<UsbAbsence> awayAlready = [.. state.Incidents.SelectMany(static incident => incident.Missing.Select(device => new UsbAbsence(device, incident.InUse)))];
        return state.Incidents.Add(SeenAt(new UsbIncident(change.Attached, awayAlready, state.Ports, inUse()) { Left = [gone], LastLeftSeenAt = now }, now));
    }

    private static ImmutableArray<UsbIncident> WithArrival(State state, UsbBusChange change, DateTimeOffset now)
        => state.Incidents is [.., { IsOver: false } newest]
            ? state.Incidents.SetItem(state.Incidents.Length - 1, SeenAt(newest with { New = newest.New.Add(new UsbMoment(change.Device, change.At)) }, now))
            : state.Incidents.Add(SeenAt(new UsbIncident(change.Attached, [], state.Ports, []) { New = [new UsbMoment(change.Device, change.At)] }, now));

    private static UsbIncident SeenAt(UsbIncident incident, DateTimeOffset now)
        => incident with { DueAt = now + (incident.IsSomethingMissing ? WaitForReturn : Quiet) };

    /// <summary>
    /// What there is to say of an incident that is over; null for nothing: it was said already, and all that came back since was a camera without
    /// its firmware, which it has by now (<see cref="WithoutBareFormOf"/>).
    /// </summary>
    private static UsbReport? ReportOf(UsbIncident incident, ImmutableArray<ListedSerialPort> portsNow, IReadOnlyList<DeviceBase> inUseNow)
    {
        var isLate = incident.BackWhenSaid is not null;
        // When the first of what is said happened.
        if ((isLate ? incident.News.Concat(incident.New) : incident.Left.IsEmpty ? incident.New : incident.Left)
            .Select(static moment => (DateTimeOffset?)moment.At).Min() is not { } began)
        {
            return null;
        }

        var said = new List<string>();
        UsbAway? AwayOf(UsbMoment gone) => incident.AwayOf(gone.Device, NameOf(gone.Device, incident.Ports));

        var left = WithoutHubs(incident.Left);
        if (isLate && incident.News.Any())
        {
            var away = left.Select(AwayOf).OfType<UsbAway>().ToArray();
            // Its hub is back, and none of them yet.
            var hubs = away.Any(static a => a.IsNews) ? [] : incident.Left.Except(left).Select(AwayOf).OfType<UsbAway>().Where(static a => a.IsNews);
            said.Add(UsbWords.Late([.. hubs, .. away]));
        }
        else if (!isLate && !left.IsEmpty)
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

    /// <summary>
    /// One fewer where there is one too many: the oldest that nothing is away from any more, else the oldest. A hub that resets all night must not
    /// push out the camera that left at dusk, which is still not back.
    /// </summary>
    private static ImmutableArray<UsbIncident> WithinCapacity(ImmutableArray<UsbIncident> incidents)
    {
        if (incidents.Length <= IncidentCapacity)
        {
            return incidents;
        }

        // The newest is what has just changed.
        var settled = 0;
        while (settled < incidents.Length - 1 && incidents[settled].IsSomethingMissing)
        {
            settled++;
        }
        return incidents.RemoveAt(settled < incidents.Length - 1 ? settled : 0);
    }

    private static ImmutableArray<T> Newest<T>(ImmutableArray<T> all, int capacity)
        => all.Length <= capacity ? all : all.RemoveRange(0, all.Length - capacity);
}

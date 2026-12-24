using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using SharpAstro.Usb;
using TianWen.Lib.Devices.Discovery;

namespace TianWen.Lib.Devices.Usb;

/// <summary>A USB device, and when it left or came.</summary>
internal readonly record struct UsbMoment(UsbDevice Device, DateTimeOffset At);

/// <summary>
/// What happened on USB in one go (#1745): what left together, what of it came back, and what arrived besides. A hub that resets takes
/// everything on it along and brings it back, which the bus reports as a dozen changes and is one thing to say. Immutable:
/// <see cref="UsbHistory"/> replaces it as more of it is seen.
/// </summary>
/// <param name="Before">Every device attached as it began, what left among them.</param>
/// <param name="Ports">The serial ports as they were known then: Linux may have given a missing device's name to another one since.</param>
/// <param name="InUse">The devices the node was using as it began.</param>
internal sealed record UsbIncident(IReadOnlyList<UsbDevice> Before, ImmutableArray<ListedSerialPort> Ports, IReadOnlyList<DeviceBase> InUse)
{
    private static readonly ImmutableDictionary<string, UsbMoment> NothingBack =
        ImmutableDictionary.Create<string, UsbMoment>(StringComparer.OrdinalIgnoreCase);

    /// <summary>What left, in the order it was reported: a hub after what was on it.</summary>
    public ImmutableArray<UsbMoment> Left { get; init; } = [];

    /// <summary>What of <see cref="Left"/> is back, by the instance id it left with, as it is now.</summary>
    public ImmutableDictionary<string, UsbMoment> Back { get; init; } = NothingBack;

    /// <summary>What arrived without having left.</summary>
    public ImmutableArray<UsbDevice> New { get; init; } = [];

    /// <summary>When the last of <see cref="Left"/> was seen to be gone; null while nothing has left.</summary>
    public DateTimeOffset? LastLeftSeenAt { get; init; }

    /// <summary>When it is over unless something more of it is seen.</summary>
    public DateTimeOffset DueAt { get; init; }

    /// <summary>Whether it is over, as far as anyone can tell: nothing more of it was seen for a while.</summary>
    public bool IsOver { get; init; }

    /// <summary>
    /// What was back when it was last over, and so was said; null while it has not been over yet. What comes back after that is said on
    /// its own.
    /// </summary>
    public ImmutableDictionary<string, UsbMoment>? BackWhenSaid { get; init; }

    /// <summary>Whether something that left is not back.</summary>
    public bool IsSomethingMissing => Left.Any(gone => !Back.ContainsKey(gone.Device.InstanceId));

    /// <summary>Whether <paramref name="device"/> left in it, back by now or not.</summary>
    public bool HasLeft(UsbDevice device) => MomentItLeft(device) is not null;

    /// <summary>
    /// What <paramref name="arrived"/> left as, when it is one of the missing. The instance id alone does not tell: on Linux it names the
    /// socket, whatever is plugged in there. And one device can come back as another: a QHY camera is one product until its firmware is
    /// loaded and another after, seconds later in the same socket.
    /// </summary>
    public UsbDevice? MissingOne(UsbDevice arrived)
    {
        foreach (var (gone, _) in Left)
        {
            if (Back.ContainsKey(gone.InstanceId) || gone.VendorId != arrived.VendorId)
            {
                continue;
            }

            var isTheSame = IsSameId(gone.InstanceId, arrived.InstanceId) && gone.ProductId == arrived.ProductId && gone.SerialNumber == arrived.SerialNumber;
            var isWithItsFirmware = !IsOver && gone.ProductId != arrived.ProductId && IsSameId(gone.LocationPath, arrived.LocationPath);
            if (isTheSame || isWithItsFirmware)
            {
                return gone;
            }
        }
        return null;
    }

    /// <summary>
    /// The hub <paramref name="device"/> left with, or null when it left on its own. Its hub left too, or stayed and lost everything on
    /// it, two devices or more, which is a hub that reset its ports. Never one of the computer's own (root) hubs in that second case:
    /// two devices plugged straight into the computer have no more in common than that, and may as well share a power supply.
    /// </summary>
    public UsbDevice? HubItLeftWith(UsbDevice device)
    {
        var direct = HubOf(device);
        var hub = direct;
        // Bounded by the number of devices: a description that named itself as its own hub would never end.
        for (var above = 0; hub is not null && above < Before.Count; above++)
        {
            if (HasLeft(hub))
            {
                return hub;
            }
            hub = HubOf(hub);
        }

        if (direct is not { ParentInstanceId: not null })
        {
            return null;
        }

        var onIt = Before.Where(other => IsSameId(other.ParentInstanceId, direct.InstanceId)).ToArray();
        return onIt.Length > 1 && onIt.All(HasLeft) ? direct : null;
    }

    /// <summary>How it went for <paramref name="device"/>, called <paramref name="name"/>; null when it did not leave.</summary>
    public UsbAway? AwayOf(UsbDevice device, string name)
    {
        if (MomentItLeft(device) is not { } gone)
        {
            return null;
        }

        var hub = HubItLeftWith(device);
        return new UsbAway(name, gone.At)
        {
            BackAt = Back.TryGetValue(device.InstanceId, out var back) ? back.At : null,
            WithItsHub = hub is not null,
            IsHubBack = hub is not null && (!HasLeft(hub) || Back.ContainsKey(hub.InstanceId)),
            IsOver = IsOver,
            IsNews = BackWhenSaid is { } said && Back.ContainsKey(device.InstanceId) && !said.ContainsKey(device.InstanceId),
        };
    }

    /// <summary>
    /// How it went for a device of the node's, or null: it did not leave, or nothing says which USB device it is
    /// (<see cref="UsbDeviceMatch"/>). Where it can be any of several, it is said to have left only if all of them did, and to be back only
    /// if all of them are.
    /// </summary>
    public UsbAway? AwayOf(DeviceBase device)
    {
        UsbAway? all = null;
        foreach (var candidate in UsbDeviceMatch.In(Before, device, Ports))
        {
            if (AwayOf(candidate, device.DisplayName) is not { } away)
            {
                return null;
            }

            all = all is not { } others ? away : others with
            {
                LeftAt = away.LeftAt < others.LeftAt ? away.LeftAt : others.LeftAt,
                BackAt = away.BackAt is { } a && others.BackAt is { } b ? (a > b ? a : b) : null,
                WithItsHub = away.WithItsHub && others.WithItsHub,
                IsHubBack = away.IsHubBack && others.IsHubBack,
                IsNews = away.IsNews || others.IsNews,
            };
        }
        return all;
    }

    /// <summary>The hub <paramref name="device"/> was plugged into, or null for a root hub.</summary>
    private UsbDevice? HubOf(UsbDevice device) => HubOf(device, Before);

    /// <summary>The hub <paramref name="device"/> is plugged into, or null for a root hub.</summary>
    public static UsbDevice? HubOf(UsbDevice device, IReadOnlyList<UsbDevice> attached)
        => device.ParentInstanceId is { } parent ? attached.FirstOrDefault(other => IsSameId(other.InstanceId, parent)) : null;

    private UsbMoment? MomentItLeft(UsbDevice device)
    {
        foreach (var gone in Left)
        {
            if (IsSameId(gone.Device.InstanceId, device.InstanceId))
            {
                return gone;
            }
        }
        return null;
    }

    /// <summary>Instance ids and location paths are the system's names for things, compared without case.</summary>
    public static bool IsSameId(string? a, string? b) => a is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

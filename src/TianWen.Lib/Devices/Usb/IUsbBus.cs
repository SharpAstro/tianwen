using System;
using System.Collections.Generic;
using System.Threading;
using SharpAstro.Usb;

namespace TianWen.Lib.Devices.Usb;

/// <summary>One USB device's arrival or removal, as the node takes it in (#1745).</summary>
/// <param name="Kind">What happened; <see cref="UsbChangeKind.Present"/> is a device that was attached when the watch began.</param>
/// <param name="Device">The device; one that left is described as it was while attached.</param>
/// <param name="At">When, on the node's clock.</param>
/// <param name="Attached">Every device attached then, <paramref name="Device"/> among them even when it left.</param>
public sealed record UsbBusChange(UsbChangeKind Kind, UsbDevice Device, DateTimeOffset At, IReadOnlyList<UsbDevice> Attached);

/// <summary>This computer's USB devices as they come and go: <see cref="UsbBus"/> on a real computer, a script in a test.</summary>
public interface IUsbBus
{
    /// <summary>Whether this system can be watched at all.</summary>
    bool IsSupported { get; }

    /// <summary>
    /// Every device attached now, then each arrival and removal, until <paramref name="cancellationToken"/> is cancelled. What leaves
    /// with a hub is reported before the hub, and what comes back with it after.
    /// </summary>
    IAsyncEnumerable<UsbBusChange> WatchAsync(CancellationToken cancellationToken);
}

using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace TianWen.Hosting.Dto;

/// <summary>
/// A USB device that arrived at the node's computer or left it (#1745). A <c>USB-CHANGED</c> event carries one as it happens; a latency
/// hint, as every push is: <c>GET /api/v1/usb/changes</c> lists the ones of late and is authoritative.
/// </summary>
/// <remarks>
/// The serial number, the instance id that holds it and the name the system gave the device are never sent: a phone's can be its owner's.
/// They stand in the node's own log.
/// </remarks>
public sealed record UsbChangeDto
{
    /// <summary>When it happened, on the node's clock: as the system recorded it, where it does.</summary>
    public required DateTimeOffset AtUtc { get; init; }

    /// <summary>Whether the device arrived; false when it left.</summary>
    public required bool Arrived { get; init; }

    /// <summary>What the device calls itself; null when it says nothing.</summary>
    public string? Product { get; init; }

    /// <summary>The USB vendor id, as it is written everywhere: <c>03c3</c>.</summary>
    public string? VendorId { get; init; }

    /// <summary>The USB product id, written the same way.</summary>
    public string? ProductId { get; init; }

    public bool IsHub { get; init; }

    /// <summary>The way to its socket from the USB controller down, the same for whatever is plugged in there.</summary>
    public string? Location { get; init; }

    /// <summary>
    /// The name of its serial port (<c>COM5</c>, <c>/dev/ttyUSB0</c>); null when it has none. Of a device that has just arrived it is
    /// known a few seconds later, once its driver has started, so not in the push.
    /// </summary>
    public string? SerialPort { get; init; }

    /// <summary>The hub it is, or was, plugged into; null for one of the computer's own.</summary>
    public UsbHubDto? Hub { get; init; }

    /// <summary>The key a <c>USB-CHANGED</c> event carries the change under.</summary>
    public const string EventKey = "Usb";

    /// <summary>
    /// The change a <c>USB-CHANGED</c> event carries (<see cref="Api.NodeWire.UsbChangedEvent"/>): false for any other event, or one
    /// whose payload does not read as one.
    /// </summary>
    public static bool TryFromEvent(WebSocketEventDto dto, [NotNullWhen(true)] out UsbChangeDto? change)
    {
        change = dto.Event == Api.NodeWire.UsbChangedEvent && dto.Data is { } data && data.TryGetValue(EventKey, out var value)
            ? value switch
            {
                UsbChangeDto inProcess => inProcess,
                JsonElement { ValueKind: JsonValueKind.Object } element => element.Deserialize(HostingJsonContext.Default.UsbChangeDto),
                _ => null,
            }
            : null;
        return change is not null;
    }
}

/// <summary>The hub of a <see cref="UsbChangeDto"/>. Most are called "USB2.0 Hub", so its place is what tells it from the next.</summary>
public sealed record UsbHubDto
{
    public string? Product { get; init; }

    public string? VendorId { get; init; }

    public string? ProductId { get; init; }

    public string? Location { get; init; }
}

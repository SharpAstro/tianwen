using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using SharpAstro.Usb;
using TianWen.Lib.Devices.Discovery;

namespace TianWen.Lib.Devices.Usb;

/// <summary>
/// Finds a device of the node's among the computer's USB devices (#1745): a serial one by its port, any other by its maker's ids and its
/// name (<see cref="DeviceBase.CanBeUsbDevice"/>), since no camera maker's SDK says which USB device its camera is.
/// </summary>
internal static class UsbDeviceMatch
{
    /// <summary>
    /// The devices of <paramref name="attached"/> that <paramref name="device"/> can be: one, where something says which; several, where two
    /// alike are attached, and then only what is true of all of them is true of it; none, where nothing says (an ASCOM driver, a device on
    /// the network).
    /// </summary>
    public static ImmutableArray<UsbDevice> In(IReadOnlyList<UsbDevice> attached, DeviceBase device, ImmutableArray<ListedSerialPort> ports)
    {
        // The port a connect would open, so a device that swapped names with another is not taken for it (#784).
        if (device.Query.QueryValue(DeviceQueryKey.Port) is { Length: > 0 } stored
            && StoredSerialPort.PortNow(device.DeviceUri, stored, ports) is { } port)
        {
            foreach (var listed in ports)
            {
                if (listed.UsbLocation is { } location && StoredSerialPort.IsSamePort(listed.Port, port))
                {
                    return [.. attached.Where(usb => UsbIncident.IsSameId(usb.LocationPath, location))];
                }
            }
        }

        ImmutableArray<UsbDevice> ofItsMaker = [.. attached.Where(usb => !usb.IsHub && device.CanBeUsbDevice(usb))];
        if (ofItsMaker.Length < 2)
        {
            return ofItsMaker;
        }

        // The nearest name: "ZWO ASI294MC Pro" holds both "ASI294MC Pro" and "ASI294MC", and only the first is it.
        var name = Letters(device.DisplayName);
        var named = ofItsMaker.Select(usb => (Usb: usb, Off: Math.Min(Off(usb.Product, name), Off(usb.SystemName, name)))).ToArray();
        var nearest = named.Min(static match => match.Off);
        return nearest == NotNamed ? ofItsMaker : [.. named.Where(match => match.Off == nearest).Select(static match => match.Usb)];
    }

    private const int NotNamed = int.MaxValue;

    /// <summary>How many letters lie between a USB device's name and <paramref name="name"/> where one holds the other, else <see cref="NotNamed"/>.</summary>
    private static int Off(string? usbName, string name)
    {
        if (usbName is null || name.Length == 0 || Letters(usbName) is not { Length: > 0 } other)
        {
            return NotNamed;
        }
        return other.Contains(name, StringComparison.Ordinal) || name.Contains(other, StringComparison.Ordinal)
            ? Math.Abs(other.Length - name.Length)
            : NotNamed;
    }

    /// <summary>The letters and digits of a name, in lower case: "ASI294MC Pro" and "ASI294MC-Pro" are one.</summary>
    private static string Letters(string name) => string.Concat(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant));
}

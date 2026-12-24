using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.RegularExpressions;
using SharpAstro.Usb;
using TianWen.Lib.Devices.Discovery;

namespace TianWen.Lib.Devices.Usb;

/// <summary>
/// Finds a device of the node's among the computer's USB devices (#1745): a serial one by its port, any other by its maker's ids and its
/// name (<see cref="DeviceBase.CanBeUsbDevice"/>), since no camera maker's SDK says which USB device its camera is.
/// </summary>
internal static partial class UsbDeviceMatch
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

        ImmutableArray<UsbDevice> ofItsMaker = [.. attached.Where(usb => !usb.IsHub && device.CanBeUsbDevice(usb) && !IsAnotherModel(usb, device.DisplayName))];
        if (ofItsMaker.Length < 2)
        {
            return ofItsMaker;
        }

        // The nearest name: "ZWO ASI294MC Pro" holds both "ASI294MC Pro" and "ASI294MC", and only the first is it.
        var name = Letters(device.DisplayName);
        var named = ofItsMaker.Select(usb => (Usb: usb, Off: NamesOf(usb).Min(other => Off(Letters(other), name)))).ToArray();
        var nearest = named.Min(static match => match.Off);
        return nearest == NotNamed ? ofItsMaker : [.. named.Where(match => match.Off == nearest).Select(static match => match.Usb)];
    }

    /// <summary>
    /// Whether <paramref name="bare"/> is what <paramref name="camera"/> is before it has its firmware. A QHY camera has none until its driver
    /// loads it: it arrives, leaves a second or two later and is back as the product with the next number, one on USB 3 in another socket. So
    /// QHY's Windows driver lists them, 73 cameras both ways and no number for both.
    /// </summary>
    public static bool IsBareFormOf(UsbDevice bare, UsbDevice camera)
        => bare.VendorId == QhyVendorId && camera.VendorId == QhyVendorId && camera.ProductId == bare.ProductId + 1;

    private const ushort QhyVendorId = 0x1618;

    /// <summary>
    /// Whether <paramref name="usb"/> says that it is another model than <paramref name="name"/>: each has a model number, and none is the
    /// other's. An ASI120MM-S is not the ASI294MC Pro for being the only camera of the maker's attached.
    /// </summary>
    private static bool IsAnotherModel(UsbDevice usb, string name)
    {
        var numbers = NamesOf(usb).SelectMany(ModelNumbers).ToArray();
        var wanted = ModelNumbers(name);
        return numbers.Length > 0 && wanted.Length > 0 && !numbers.Intersect(wanted).Any();
    }

    /// <summary>The numbers in a name that can be a model's: "ASI294MC Pro" has 294, "USB2.0 Camera" has none.</summary>
    private static string[] ModelNumbers(string name) => [.. ModelNumber().Matches(name).Select(static match => match.Value)];

    [GeneratedRegex(@"\d{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex ModelNumber();

    /// <summary>
    /// What a USB device calls itself, and what the system calls it; empty where they do not say. Without the date of its firmware, which a QHY camera
    /// puts behind its name: a miniCam8 is "QHYminiCam8-20250408" there and "QHYminiCam8M" to QHY's SDK.
    /// </summary>
    private static ImmutableArray<string> NamesOf(UsbDevice usb) => [WithoutDate(usb.Product), WithoutDate(usb.SystemName)];

    private static string WithoutDate(string? name) => name is null ? "" : FirmwareDate().Replace(name, "");

    [GeneratedRegex(@"-20\d{6}(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex FirmwareDate();

    private const int NotNamed = int.MaxValue;

    /// <summary>How many letters lie between a USB device's name and <paramref name="name"/> where one holds the other, else <see cref="NotNamed"/>.</summary>
    private static int Off(string usbName, string name)
        => usbName.Length > 0 && name.Length > 0 && (usbName.Contains(name, StringComparison.Ordinal) || name.Contains(usbName, StringComparison.Ordinal))
            ? Math.Abs(usbName.Length - name.Length)
            : NotNamed;

    /// <summary>The letters and digits of a name, in lower case: "ASI294MC Pro" and "ASI294MC-Pro" are one.</summary>
    private static string Letters(string name) => string.Concat(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant));
}

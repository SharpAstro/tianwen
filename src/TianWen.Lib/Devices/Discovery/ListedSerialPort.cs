using SharpAstro.Serial;

namespace TianWen.Lib.Devices.Discovery;

/// <summary>One serial port there is now, in use or not (<see cref="IExternal.ListSerialPorts"/>).</summary>
/// <param name="Port">Its name with the <c>serial:</c> prefix, as <see cref="IExternal.EnumerateAvailableSerialPorts"/> gives it.</param>
/// <param name="Identity">Its own identity, which stays with the device or the socket when the name does not.</param>
public readonly record struct ListedSerialPort(string Port, SerialPortIdentity Identity)
{
    /// <summary>
    /// Which USB socket it is in, written as USB.Lib writes one (<c>SharpAstro.Usb.UsbDevice.LocationPath</c>), so that the two find each
    /// other (#1745). Null for a port that is not on USB.
    /// </summary>
    public string? UsbLocation { get; init; }

    /// <summary><see cref="UsbLocation"/> of <paramref name="info"/>: the location path on Windows, the device's sysfs folder on Linux.</summary>
    internal static string? UsbLocationOf(SerialPortInfo info)
        => info.VendorId is null ? null
            : info.DeviceInstanceId is { } id && id.StartsWith("/sys/", System.StringComparison.Ordinal) ? id
            : info.LocationPath;
}

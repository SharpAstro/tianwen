using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using SharpAstro.Serial;
using SharpAstro.Usb;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Discovery;
using TianWen.Lib.Devices.Usb;

namespace TianWen.Lib.Tests;

/// <summary>
/// A computer's USB in a test (#1745), named as Windows names it: one root hub, and whatever a test plugs into it. What leaves or comes
/// back is answered as the changes the real watch reports, each with the devices attached then: a hub last when it leaves, and first when it
/// comes back.
/// </summary>
internal sealed class FakeUsbTree(ITimeProvider clock)
{
    public static readonly UsbDevice Root = new UsbDevice(@"USB\ROOT_HUB30\4&2c1d3e")
    {
        IsHub = true,
        SystemName = "USB Root Hub (USB 3.0)",
        LocationPath = "PCIROOT(0)#PCI(1400)#USBROOT(0)",
    };

    public ImmutableList<UsbDevice> Attached { get; private set; } = [Root];

    /// <summary>A hub in <paramref name="port"/> of <paramref name="on"/>, the root unless told.</summary>
    public static UsbDevice Hub(int port, UsbDevice? on = null)
        => In(on ?? Root, port, 0x05E3, 0x0608, "USB2.0 Hub") with { IsHub = true };

    /// <summary>A device in <paramref name="port"/> of <paramref name="hub"/>. Without a serial number Windows names it after its socket.</summary>
    public static UsbDevice In(UsbDevice hub, int port, ushort vendorId, ushort productId, string? product, string? serialNumber = null)
    {
        var location = $"{hub.LocationPath}#USB({port})";
        return new UsbDevice($@"USB\VID_{vendorId:X4}&PID_{productId:X4}\{serialNumber ?? $"5&{hub.Port ?? 0}&0&{port}"}")
        {
            VendorId = vendorId,
            ProductId = productId,
            Product = product,
            SerialNumber = serialNumber,
            ParentInstanceId = hub.InstanceId,
            Port = port,
            LocationPath = location,
        };
    }

    /// <summary>The serial port of <paramref name="usb"/>, as this computer lists it.</summary>
    public static ListedSerialPort PortOf(UsbDevice usb, string name)
        => new ListedSerialPort($"serial:{name}", new SerialPortIdentity(SerialIdentityKind.Socket, $"socket:{usb.LocationPath}")) { UsbLocation = usb.LocationPath };

    /// <summary>Attached before anybody watched: the watch's first look at it.</summary>
    public UsbBusChange[] Present(params UsbDevice[] devices)
    {
        Attached = Attached.AddRange(devices.Where(device => !Attached.Contains(device)));
        return [.. devices.Select(device => new UsbBusChange(UsbChangeKind.Present, device, clock.GetUtcNow(), Attached))];
    }

    /// <summary>Plugged in, or back, in the order given.</summary>
    public UsbBusChange[] Arrive(params UsbDevice[] devices)
    {
        Attached = Attached.AddRange(devices);
        return [.. devices.Select(device => new UsbBusChange(UsbChangeKind.Arrived, device, clock.GetUtcNow(), Attached))];
    }

    /// <summary>Gone in one go, in the order given, <paramref name="late"/> after it happened.</summary>
    public UsbBusChange[] Leave(TimeSpan late, params UsbDevice[] devices)
    {
        IReadOnlyList<UsbDevice> before = Attached;
        Attached = Attached.RemoveRange(devices);
        return [.. devices.Select(device => new UsbBusChange(UsbChangeKind.Left, device, clock.GetUtcNow() - late, before))];
    }

    public UsbBusChange[] Leave(params UsbDevice[] devices) => Leave(TimeSpan.Zero, devices);
}

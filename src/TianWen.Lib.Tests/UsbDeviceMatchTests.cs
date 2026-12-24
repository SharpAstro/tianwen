using System;
using System.Collections.Immutable;
using System.Linq;
using SharpAstro.Serial;
using SharpAstro.Usb;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Canon;
using TianWen.Lib.Devices.Discovery;
using TianWen.Lib.Devices.PlayerOne;
using TianWen.Lib.Devices.QHYCCD;
using TianWen.Lib.Devices.SVBony;
using TianWen.Lib.Devices.ToupTek;
using TianWen.Lib.Devices.Usb;
using TianWen.Lib.Devices.ZWO;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Which of the computer's USB devices a device of the node's is (#1745, <see cref="UsbDeviceMatch"/>). No maker's SDK says it, so it goes by the
/// maker's ids, which here are those of real devices, and by the name.
/// </summary>
public class UsbDeviceMatchTests
{
    private static readonly UsbDevice Hub = FakeUsbTree.Hub(2);

    private static readonly DeviceBase CanonOnUsb = new CanonDevice(new Uri("Camera://CanonDevice/063051001234?port=wpd#Canon%20EOS%206D"));
    private static readonly DeviceBase CanonOnWifi = new CanonDevice(new Uri("Camera://CanonDevice/063051001234?port=wifi&host=192.168.0.1#Canon%20EOS%206D"));

    /// <summary>
    /// Real devices of every maker's, by the names that they and Windows give them (read on one computer, 2026-12-24). Few are the
    /// names their SDKs have, and a QHY camera's ends with the date of its firmware.
    /// </summary>
    [Fact]
    public void Each_makers_device_is_found_among_all_the_others()
    {
        (DeviceBase Device, UsbDevice Usb)[] bench =
        [
            (new ZWODevice(DeviceType.Camera, "a", "ZWO ASI462MC"), Real(1, 0x03C3, 0x462B, "ASI462MC", "ZWO ASI462MC Camera")),
            (new ZWODevice(DeviceType.Camera, "b", "ZWO ASI120MM-S"), Real(2, 0x03C3, 0x120D, "ASI120MM-S", "ZWO ASI120MM-S Camera")),
            (new ZWODevice(DeviceType.FilterWheel, "c", "EFW 7"), Real(3, 0x03C3, 0x1F01, "ZWO EFW", "USB Input Device")),
            (new ZWODevice(DeviceType.Focuser, "d", "EAF 0"), Real(4, 0x03C3, 0x1F10, "ZWO EFF", "USB Input Device")),
            (new QHYDevice(DeviceType.Camera, "e", "QHYminiCam8M"), Real(5, 0x1618, 0x0588, "QHYminiCam8-20250408", "QHYCameras_IO")),
            (new QHYDevice(DeviceType.Camera, "f", "POLEMASTER"), Real(6, 0x1618, 0x0941, "QHY-PoleMaster   ", "QHYCameras_IO")),
            (new PlayerOneDevice(DeviceType.Camera, "g", "Uranus-C (IMX585)"), Real(7, 0xA0A0, 0x5850, "Uranus-C", "POA URANUS-C Camera")),
            (new SVBonyDevice(DeviceType.Camera, "h", "SVBONY SV605CC"), Real(8, 0xF266, 0x9A0A, "SVBONY SV605CC", "SVBONY USB Camera")),
            (new ToupTekDevice(DeviceType.Camera, "i", "GPM462M"), Real(9, 0x0547, 0x14BC, "USB3.0 Camera", "USB3.0 Camera")),
            (CanonOnUsb, Real(10, 0x04A9, 0x3250, "Canon Digital Camera", "Canon EOS 6D")),
        ];
        UsbDevice[] attached = [FakeUsbTree.Root, Hub, .. bench.Select(static pair => pair.Usb)];

        foreach (var (device, usb) in bench)
        {
            UsbDeviceMatch.In(attached, device, []).ShouldBe([usb], device.DisplayName);
        }
    }

    private static UsbDevice Real(int port, ushort vendorId, ushort productId, string product, string systemName)
        => FakeUsbTree.In(Hub, port, vendorId, productId, product) with { SystemName = systemName };

    [Fact]
    public void A_camera_on_the_network_is_no_USB_device()
        => UsbDeviceMatch.In([FakeUsbTree.In(Hub, 1, 0x04A9, 0x3250, "Canon Digital Camera")], CanonOnWifi, []).ShouldBeEmpty();

    /// <summary>"ZWO ASI294MC Pro" holds the plain camera's name too, and is not it.</summary>
    [Theory]
    [InlineData("ZWO ASI294MC", "ASI294MC")]
    [InlineData("ZWO ASI294MC Pro", "ASI294MC-Pro")]
    [InlineData("ZWO ASI294MM", "ASI294MC, ASI294MC-Pro")] // named by neither, so it can be either
    [InlineData("ZWO ASI120MM-S", "")] // both are another model by their number
    public void Of_one_makers_cameras_it_is_the_one_with_the_nearest_name(string camera, string can)
    {
        UsbDevice[] attached = [Hub, FakeUsbTree.In(Hub, 1, 0x03C3, 0x294A, "ASI294MC"), FakeUsbTree.In(Hub, 2, 0x03C3, 0x294B, "ASI294MC-Pro")];

        var found = UsbDeviceMatch.In(attached, new ZWODevice(DeviceType.Camera, "a", camera), []);

        string.Join(", ", found.Select(static usb => usb.Product)).ShouldBe(can);
    }

    /// <summary>
    /// The main camera's cable is still in the bag, and the guide camera is the only one of the maker's attached. Its name says that it is another, where
    /// USB has a name for it that holds a model number.
    /// </summary>
    [Theory]
    [InlineData("ZWO ASI294MC Pro", "ASI120MM-S", false)]
    [InlineData("ZWO ASI294MC Pro", "ASI294MC-Pro", true)]
    [InlineData("ZWO ASI120MM Mini(guider)", "ASI120MM Mini", true)]
    [InlineData("ZWO ASI294MC Pro", "USB2.0 Camera", true)]
    [InlineData("ZWO ASI294MC Pro", null, true)]
    public void The_only_camera_attached_is_not_it_when_it_is_another_model(string camera, string? product, bool canBe)
    {
        var usb = FakeUsbTree.In(Hub, 1, 0x03C3, 0x120A, product);

        UsbDeviceMatch.In([Hub, usb], new ZWODevice(DeviceType.Camera, "a", camera), []).Contains(usb).ShouldBe(canBe);
    }

    /// <summary>
    /// The product a QHY camera is without its firmware, and with it. The numbers are those of QHY's own Windows driver; the first two pairs were seen on a
    /// computer of ours.
    /// </summary>
    [Theory]
    [InlineData(0x0940, 0x0941, true)] // PoleMaster
    [InlineData(0x0587, 0x0588, true)] // miniCam8
    [InlineData(0x0462, 0x0463, true)] // QHY5III462
    [InlineData(0x0941, 0x0940, false)]
    [InlineData(0x0941, 0x0941, false)]
    [InlineData(0x0587, 0x0941, false)]
    public void A_camera_without_its_firmware_is_the_product_before(int bare, int camera, bool isIt)
        => UsbDeviceMatch.IsBareFormOf(FakeUsbTree.In(Hub, 1, 0x1618, (ushort)bare, null), FakeUsbTree.In(Hub, 2, 0x1618, (ushort)camera, null)).ShouldBe(isIt);

    /// <summary>Two products of another maker's with neighbouring numbers are two products.</summary>
    [Fact]
    public void Only_QHY_numbers_its_cameras_that_way()
        => UsbDeviceMatch.IsBareFormOf(FakeUsbTree.In(Hub, 1, 0x03C3, 0x294A, null), FakeUsbTree.In(Hub, 1, 0x03C3, 0x294B, null)).ShouldBeFalse();

    /// <summary>A QHY wheel on a camera's cable is on USB as that camera. One with a serial port of its own is not, port listed or not.</summary>
    [Fact]
    public void A_wheel_with_a_serial_port_is_found_by_it_and_never_taken_for_the_camera()
    {
        var camera = FakeUsbTree.In(Hub, 1, 0x1618, 0x0588, null);
        var bridge = FakeUsbTree.In(Hub, 2, 0x0403, 0x6001, "FT232R USB UART");
        UsbDevice[] attached = [Hub, camera, bridge];
        var onTheCamera = new QHYDevice(DeviceType.FilterWheel, "a", "QHYCFW3");
        var onItsPort = new QHYDevice(new Uri("FilterWheel://QHYDevice/a?port=COM7#QHYCFW3"));

        UsbDeviceMatch.In(attached, onTheCamera, []).ShouldBe([camera]);
        UsbDeviceMatch.In(attached, onItsPort, [FakeUsbTree.PortOf(bridge, "COM7")]).ShouldBe([bridge]);
        UsbDeviceMatch.In(attached, onItsPort, []).ShouldBeEmpty();
    }

    /// <summary>
    /// Serial.Lib and USB.Lib write a socket alike, each system in another field. A port on the mainboard has a place too, and is not on USB.
    /// </summary>
    [Theory]
    [InlineData(0x1A86, @"USB\VID_1A86&PID_7523\5&2C1D3E&0&3", "PCIROOT(0)#PCI(1400)#USBROOT(0)#USB(3)", "PCIROOT(0)#PCI(1400)#USBROOT(0)#USB(3)")]
    [InlineData(0x1A86, "/sys/devices/pci0000:00/0000:00:14.0/usb1/1-3", "pci-0000:00:14.0-usb-0:3:1.0", "/sys/devices/pci0000:00/0000:00:14.0/usb1/1-3")]
    [InlineData(null, @"ACPI\PNP0501\1", "ACPI(_SB_)#ACPI(PCI0)#ACPI(COM1)", null)]
    public void A_ports_socket_is_named_as_the_USB_watch_names_it(int? vendorId, string instanceId, string locationPath, string? socket)
        => ListedSerialPort.UsbLocationOf(new SerialPortInfo("a port") { VendorId = (ushort?)vendorId, DeviceInstanceId = instanceId, LocationPath = locationPath })
            .ShouldBe(socket);
}

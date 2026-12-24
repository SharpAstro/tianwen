using System;
using TianWen.Lib;

namespace TianWen.Lib.Devices.ZWO;

public record class ZWODevice(Uri DeviceUri) : DeviceBase(DeviceUri)
{
    public ZWODevice(DeviceType deviceType, string deviceId, string displayName)
        : this(new Uri($"{deviceType}://{typeof(ZWODevice).Name}/{deviceId}#{displayName}"))
    {
        // calls primary constructor
    }

    /// <summary>The products as ZWO's own udev rules name them: the EFW and the EAF, and every other one is a camera.</summary>
    internal override bool CanBeUsbDevice(SharpAstro.Usb.UsbDevice usb) => usb.VendorId == 0x03C3 && DeviceType switch
    {
        DeviceType.FilterWheel => usb.ProductId == EfwProductId,
        DeviceType.Focuser => usb.ProductId == EafProductId,
        _ => usb.ProductId is not (EfwProductId or EafProductId),
    };

    private const ushort EfwProductId = 0x1F01;
    private const ushort EafProductId = 0x1F10;

    protected override IDeviceDriver? NewInstanceFromDevice(IServiceProvider sp) => DeviceType switch
    {
        DeviceType.Camera => new ZWOCameraDriver(this, sp),
        DeviceType.FilterWheel => new ZWOFilterWheelDriver(this, sp),
        DeviceType.Focuser => new ZWOFocuserDriver(this, sp),
        _ => null
    };
}
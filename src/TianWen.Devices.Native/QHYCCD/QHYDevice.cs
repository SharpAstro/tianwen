using System;
using TianWen.Lib;

namespace TianWen.Lib.Devices.QHYCCD;

public record class QHYDevice(Uri DeviceUri) : DeviceBase(DeviceUri)
{
    public QHYDevice(DeviceType deviceType, string deviceId, string displayName)
        : this(new Uri($"{deviceType}://{typeof(QHYDevice).Name}/{deviceId}#{displayName}"))
    {
        // calls primary constructor
    }

    /// <summary>A camera, and a wheel on a camera's cable, which is on USB as that camera. A wheel or a focuser with a serial port is found by it.</summary>
    internal override bool CanBeUsbDevice(SharpAstro.Usb.UsbDevice usb)
        => usb.VendorId == 0x1618 && Query.QueryValue(DeviceQueryKey.Port) is not { Length: > 0 };

    protected override IDeviceDriver? NewInstanceFromDevice(IServiceProvider sp) => DeviceType switch
    {
        DeviceType.Camera => new QHYCameraDriver(this, sp),
        // Serial port in URI → standalone USB CFW; otherwise → camera-cable CFW
        DeviceType.FilterWheel => Query.QueryValue(DeviceQueryKey.Port) is { Length: > 0 }
            ? new QHYSerialControlledFilterWheelDriver(this, sp)
            : new QHYCameraControlledFilterWheelDriver(this, sp),
        // QFOC focuser, always serial
        DeviceType.Focuser => new QHYFocuserDriver(this, sp),
        _ => null
    };
}

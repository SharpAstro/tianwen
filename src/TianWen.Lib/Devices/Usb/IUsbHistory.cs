using System;

namespace TianWen.Lib.Devices.Usb;

/// <summary>
/// What has come and gone on this computer's USB (#1745), for whoever has a device's fault to say. Registered by a node that watches USB, so
/// a run asks for it as an optional service.
/// </summary>
public interface IUsbHistory
{
    /// <summary>
    /// What USB did to <paramref name="device"/> since <paramref name="since"/>, or null: it never left the bus, or nothing says which USB device
    /// it is (an ASCOM or Alpaca driver, a device on the network).
    /// </summary>
    UsbTrouble? TroubleOf(DeviceBase device, DateTimeOffset since);
}

/// <summary>What USB did to a device.</summary>
/// <param name="Said">A sentence to put behind the device's fault: "Its USB hub reset 2 s earlier."</param>
/// <param name="IsItsHub">Whether it went with its hub, every time.</param>
public readonly record struct UsbTrouble(string Said, bool IsItsHub)
{
    /// <summary>What a person should look at first: "the hub's power and its cable", else "its power and its cable".</summary>
    public string WhatToCheck => UsbWords.WhatToCheck(IsItsHub);
}

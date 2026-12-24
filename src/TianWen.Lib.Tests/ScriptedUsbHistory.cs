using System;
using System.Collections.Concurrent;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Usb;

namespace TianWen.Lib.Tests;

/// <summary>A USB history that has <paramref name="trouble"/> to tell of the devices of one type and of no other (#1745).</summary>
internal sealed class ScriptedUsbHistory(DeviceType type, UsbTrouble trouble) : IUsbHistory
{
    private readonly ConcurrentQueue<DateTimeOffset> _askedSince = new ConcurrentQueue<DateTimeOffset>();

    /// <summary>Since when a run asked about them, in order.</summary>
    public DateTimeOffset[] AskedSince => [.. _askedSince];

    public UsbTrouble? TroubleOf(DeviceBase device, DateTimeOffset since)
    {
        if (device.DeviceType != type)
        {
            return null;
        }
        _askedSince.Enqueue(since);
        return trouble;
    }
}

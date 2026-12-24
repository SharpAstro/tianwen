using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using SharpAstro.Usb;

namespace TianWen.Lib.Devices.Usb;

/// <summary>
/// The computer's USB, watched by USB.Lib. It opens no device and disturbs none. USB.Lib is given no logger: its own line for each
/// change would stand beside <c>NodeUsbWatch</c>'s, six of them for the one a hub reset is worth.
/// </summary>
public sealed class UsbBus(ITimeProvider timeProvider) : IUsbBus
{
    public bool IsSupported => UsbDevices.IsSupported;

    public async IAsyncEnumerable<UsbBusChange> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Windows records when a device left on the computer's own clock, and the node's can be set to another night
        // (TIANWEN_NOW): every time is read on the computer's and moved by what lies between the two.
        var computer = TimeProvider.System;
        var apart = timeProvider.GetUtcNow() - computer.GetUtcNow();

        await foreach (var change in UsbDevices.WatchAsync(logger: null, computer, cancellationToken).ConfigureAwait(false))
        {
            yield return new UsbBusChange(change.Kind, change.Device, change.At + apart, change.Tree.Devices);
        }
    }
}

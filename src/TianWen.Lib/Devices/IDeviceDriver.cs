using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Devices;

public interface IDeviceDriver : IAsyncDisposable, IDisposable
{
    internal const int MAX_FAILSAFE = 1_000;

    string Name { get; }

    string? Description { get; }

    string? DriverInfo { get; }

    string? DriverVersion { get; }

    DeviceType DriverType { get; }

    IExternal External { get; }

    /// <summary>
    /// Logger for this driver instance. Used by interface default methods that need logging.
    /// </summary>
    ILogger Logger { get; }

    /// <summary>
    /// Time provider for this driver instance. Used by interface default methods that need time.
    /// </summary>
    ITimeProvider TimeProvider { get; }

    /// <summary>
    /// Whether the driver was connected and not disconnected since. A device that dropped off changes nothing about it: its driver stays connected and
    /// fails what it is asked, since one that is not connected answers with neutral values (not slewing, not parked) that would be taken for the device's.
    /// </summary>
    bool Connected { get; }

    /// <summary>
    /// Whether a <see cref="Connected"/> driver knows that its connection is gone, so that nothing it is asked can reach the device until
    /// <see cref="ConnectAsync"/> has opened it again: its port was unplugged or has a dead handle, its SDK says the device was removed, its server says it
    /// is not connected. A device that does not answer is NOT that, and one lost reply never is (<c>docs/architecture/driver-resilience.md</c>,
    /// "A connection that is gone"). False where the driver cannot tell.
    /// </summary>
    bool ConnectionLost => false;

    /// <summary>
    /// Connects to the device asynchronously.
    /// Will throw if <see cref="CanAsyncConnect"/> is <see langword="false"/>.
    /// Should return immidiately if already <see cref="Connected"/>, unless <see cref="ConnectionLost"/>: then the device is opened again. One that will not
    /// open yet throws and stays connected and lost, for the next call to try.
    /// </summary>
    /// <returns>Awaitable task, if completed, device is connected</returns>
    /// <exception cref="InvalidOperationException">Thrown if async connection is not supported</exception>
    ValueTask ConnectAsync(CancellationToken cancellationToken = default);


    /// <summary>
    /// Disconnects to the device asynchronously.
    /// </summary>
    /// <returns>Awaitable task, if completed, device is dis-connected</returns>
    ValueTask DisconnectAsync(CancellationToken cancellationToken = default);
}

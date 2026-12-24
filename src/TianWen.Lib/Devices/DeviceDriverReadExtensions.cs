using System;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Sequencing;

namespace TianWen.Lib.Devices;

/// <summary>How a caller that is not a run reads the status of a device (<c>docs/architecture/driver-resilience.md</c>).</summary>
public static class DeviceDriverReadExtensions
{
    extension(IDeviceDriver driver)
    {
        /// <summary>
        /// Asks a connected device for a status up to three times, a quarter and then three quarters of a second apart, so that one lost reply does not fail a
        /// park, a move or a preview that goes on well. A device that never answers throws what its driver threw. It is never connected from here: a disconnect
        /// may be one somebody asked for. A run asks through <c>Session.ResilientInvokeAsync</c>, which has a device opened again whose connection is gone.
        /// </summary>
        /// <param name="read">The read, as the driver's method: <c>mount.AtParkAsync</c>.</param>
        /// <param name="cancellationToken">Ends the wait between two attempts, and the read.</param>
        public ValueTask<T> ReadStatusAsync<T>(Func<CancellationToken, ValueTask<T>> read, CancellationToken cancellationToken)
            => ResilientCall.InvokeAsync(driver, read, ResilientCallOptions.IdempotentRead, cancellationToken);
    }
}

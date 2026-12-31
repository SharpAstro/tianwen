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

    extension(IMountDriver mount)
    {
        /// <summary>
        /// Waits until the mount says that it has stopped slewing: true then, false when it is not connected or is still slewing after
        /// <see cref="IDeviceDriver.MAX_FAILSAFE"/> seconds. A cancel is thrown, also over a driver that does not look at its token, and the mount is sent
        /// nothing: what becomes of the slew is the caller's to say. <see cref="IMountDriver.WaitForSlewCompleteAsync(CancellationToken)"/> stops it.
        /// </summary>
        /// <param name="onPoll">Called between two reads of a mount that still slews, and once more when it stands.</param>
        /// <param name="cancellationToken">Ends the wait.</param>
        internal async ValueTask<bool> WaitWhileSlewingAsync(Func<CancellationToken, ValueTask>? onPoll, CancellationToken cancellationToken)
        {
            var period = TimeSpan.FromMilliseconds(251);
            var maxSlewTime = TimeSpan.FromSeconds(IDeviceDriver.MAX_FAILSAFE);

            if (!mount.Connected)
            {
                return false;
            }

            // Measured on this computer's clock: a mount whose own clock does not answer can still say whether it slews.
            var started = mount.TimeProvider.GetTimestamp();
            while (await mount.ReadStatusAsync(mount.IsSlewingAsync, cancellationToken)
                && mount.TimeProvider.GetElapsedTime(started) < maxSlewTime
            )
            {
                if (onPoll is not null)
                {
                    await onPoll(cancellationToken);
                }
                await mount.TimeProvider.SleepAsync(period, cancellationToken);
            }

            var stands = !await mount.ReadStatusAsync(mount.IsSlewingAsync, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (stands && onPoll is not null)
            {
                await onPoll(cancellationToken);
            }
            return stands;
        }
    }
}

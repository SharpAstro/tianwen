using System;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Devices;

/// <summary>
/// Parking a mount and waiting until it stands there: the one wait of every caller but a run, whose end opens a lost connection again while it waits
/// (<c>Session.SendToParkAsync</c>).
/// </summary>
public static class MountPark
{
    /// <summary>The longest a park may take: half a turn at the slowest mount's rate.</summary>
    public static readonly TimeSpan LongestPark = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a mount may say neither that it is parked nor that it slews. It may not have set off yet, and a driver may say that it stands before it says that it is parked.
    /// </summary>
    internal static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Parks <paramref name="mount"/> and returns once it says that it is parked and that it no longer slews. The first alone is not enough: ASCOM has a driver say it before the
    /// second, and there are drivers that say it as the mount sets out.
    /// </summary>
    /// <param name="mount">A connected mount that can park.</param>
    /// <param name="name">What the person calls it, for what is said where it does not get there.</param>
    /// <param name="timeProvider">The clock of the wait.</param>
    /// <param name="cancellationToken">Ends the wait, and not the mount's way: whoever cancels stops the mount.</param>
    /// <exception cref="InvalidOperationException">The mount stands and does not say that it is parked: it was stopped on its way, or it never says so (an LX200).</exception>
    /// <exception cref="TimeoutException">It was still on its way after <see cref="LongestPark"/>.</exception>
    public static async ValueTask ParkAsync(IMountDriver mount, string name, ITimeProvider timeProvider, CancellationToken cancellationToken)
    {
        await mount.ParkAsync(cancellationToken).ConfigureAwait(false);

        var setOutAt = timeProvider.GetTimestamp();
        var movedAt = setOutAt;
        while (true)
        {
            var isParked = await mount.ReadStatusAsync(mount.AtParkAsync, cancellationToken).ConfigureAwait(false);
            var isSlewing = await mount.ReadStatusAsync(mount.IsSlewingAsync, cancellationToken).ConfigureAwait(false);
            if (isParked && !isSlewing)
            {
                return;
            }
            if (isParked || isSlewing)
            {
                movedAt = timeProvider.GetTimestamp();
            }
            else if (timeProvider.GetElapsedTime(movedAt) >= LongestPause)
            {
                throw new InvalidOperationException($"{name} has stopped and does not say that it is parked. Check where it stands.");
            }
            if (timeProvider.GetElapsedTime(setOutAt) >= LongestPark)
            {
                throw new TimeoutException($"{name} did not report itself parked within {LongestPark.TotalMinutes:F0} minutes");
            }
            await timeProvider.SleepAsync(Poll, cancellationToken).ConfigureAwait(false);
        }
    }
}

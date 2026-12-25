using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;

namespace TianWen.Lib.Sequencing;

/// <summary>
/// What a mount is told at its limit: by the run that holds it (<c>Session.EnforceMountLimitsAsync</c>), and by <see cref="MountLimitWatcher"/> where none does.
/// </summary>
internal static class MountLimitAction
{
    /// <summary>A stop may be asked for as often as it takes. Nothing is connected for it: a mount somebody disconnected is theirs.</summary>
    private static readonly ResilientCallOptions Stop = ResilientCallOptions.IdempotentRead with { OperationName = "stop" };
    private static readonly ResilientCallOptions Park = ResilientCallOptions.NonIdempotentAction with { OperationName = "park" };

    /// <summary>
    /// Ends a goto under way, and waits until the mount stands: it runs out over a second or two, and an LX200 takes no word about its tracking before that.
    /// </summary>
    public static async ValueTask EndGotoAsync(IMountDriver mount, CancellationToken cancellationToken)
    {
        await ResilientCall.InvokeAsync(mount, mount.AbortSlewAsync, Stop, cancellationToken).ConfigureAwait(false);
        for (var look = 0; look < 20 && await mount.ReadStatusAsync(mount.IsSlewingAsync, cancellationToken).ConfigureAwait(false); look++)
        {
            await mount.TimeProvider.SleepAsync(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ends a goto under way, stops the tracking, and parks the mount where <paramref name="verdict"/> asks for it and the mount can. The tracking goes off first
    /// whatever the response: a park is motion across a path nothing has checked, so the axis should not still be driving toward the limit while it is under
    /// way, and if the park then fails, a stopped mount is a better place to have left the rig than a tracking one.
    /// </summary>
    /// <returns>
    /// False, and logged, where the mount still turns: a reply was lost, or it takes no stop while a guide pulse runs. Whoever asked asks again.
    /// </returns>
    public static async ValueTask<bool> CarryOutAsync(
        IMountDriver mount, MountLimitVerdict verdict, bool isSlewing, ILogger logger, CancellationToken cancellationToken)
    {
        var stopped = false;
        try
        {
            if (isSlewing)
            {
                await EndGotoAsync(mount, cancellationToken).ConfigureAwait(false);
            }

            // Where the mount can. A tracker with no tracking-off (the SkyGuider Pro) used to be "stopped" by a call that
            // did nothing, and was then said to be stopped while it turned on towards the limit (#1483).
            if (mount.CanSetTracking)
            {
                await ResilientCall.InvokeAsync(mount, ct => mount.SetTrackingAsync(false, ct), Stop, cancellationToken).ConfigureAwait(false);
                stopped = true;
            }

            if (verdict.Response is MountLimitResponse.Park && mount.CanPark)
            {
                await ResilientCall.InvokeAsync(mount, mount.ParkAsync, Park, cancellationToken).ConfigureAwait(false);
            }
            else if (verdict.Response is MountLimitResponse.Park && mount.CanSetTracking)
            {
                // A mount that can neither park nor stop was told so in the line that acts (ActingNote), once.
                logger.LogWarning("{Mount} mount safety limit asked for a park, but this mount cannot park; tracking was stopped instead.", mount.Name);
            }

            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (stopped)
            {
                logger.LogError(ex, "{Mount} was stopped at its safety limit, and did not park: {Message}", mount.Name, ex.Message);
            }
            else
            {
                logger.LogError(ex, "{Mount} did not stop at its safety limit, and is told again: {Message}", mount.Name, ex.Message);
            }
            return stopped;
        }
    }
}

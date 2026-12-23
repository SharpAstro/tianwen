using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Extensions;

namespace TianWen.Lib.Sequencing;

internal partial record Session
{
    /// <summary>
    /// How long a cover that answers nothing is waited for. One that says it is moving is waited for much longer; one that is gone must not hold up the parking
    /// and the warming up of a run that ends.
    /// </summary>
    private static readonly TimeSpan MaxCoverSilence = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Closes or opens telescope covers (if any). Also turns of a present calibrator when opening cover.
    /// </summary>
    /// <param name="finalCoverState">One of <see cref="CoverStatus.Open"/> or <see cref="CoverStatus.Closed"/></param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns></returns>
    /// <exception cref="ArgumentException"></exception>
    internal async ValueTask<bool> MoveTelescopeCoversToStateAsync(CoverStatus finalCoverState, CancellationToken cancellationToken)
    {
        var scopes = Setup.Telescopes.Length;

        var finalCoverStateReached = new bool[scopes];
        var coversToWait = new List<int>();
        var shouldOpen = finalCoverState is CoverStatus.Open;

        for (var i = 0; i < scopes; i++)
        {
            if (Setup.Telescopes[i].Cover is { } cover)
            {
                // A cover that fails to connect (dead/unplugged panel, port busy) must not abort the whole
                // sweep -- leave it not-reached (overall result false) so the healthy OTAs still move and
                // per-OTA consumers (e.g. the flats loop) can skip just this one.
                if (!await CatchAsync(ct => cover.ConnectAsync(DeviceHub, ct), cancellationToken).ConfigureAwait(false))
                {
                    _logger.LogWarning("Could not connect cover of telescope {TelescopeNumber}; skipping its cover state change.", i + 1);
                    continue;
                }

                bool calibratorActionCompleted;
                // Nor must a failed read or a refused command: a cover that does not say whether it is there is told to move, and asked again.
                if (await PollDriverReadAsync(cover.Driver, cover.Driver.GetCoverStateAsync, CoverStatus.Unknown, cancellationToken) is CoverStatus.NotPresent)
                {
                    calibratorActionCompleted = true;
                    finalCoverStateReached[i] = true;
                }
                else if (finalCoverState is CoverStatus.Open)
                {
                    calibratorActionCompleted = await CatchAsync(cover.Driver.TurnOffCalibratorAndWaitAsync, cancellationToken).ConfigureAwait(false);
                }
                else if (finalCoverState is CoverStatus.Closed)
                {
                    calibratorActionCompleted = true;
                }
                else
                {
                    throw new ArgumentException($"Invalid final cover state {finalCoverState}, can only be open or closed", nameof(finalCoverState));
                }

                if (calibratorActionCompleted && !finalCoverStateReached[i])
                {
                    // Whether a command that failed reached the cover is seen by its state, so it is waited for either way.
                    if (!await CatchAsync(ct => shouldOpen ? cover.Driver.BeginOpen(ct) : cover.Driver.BeginClose(ct), cancellationToken).ConfigureAwait(false))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    coversToWait.Add(i);
                }
                else if (!calibratorActionCompleted)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _logger.LogError("Failed to turn off calibrator of telescope {TelescopeNumber}, current state {CalibratorState}", i+1,
                        await PollDriverReadOrNullAsync(cover.Driver, cover.Driver.GetCalibratorStateAsync, cancellationToken));
                }
            }
            else
            {
                finalCoverStateReached[i] = true;
            }
        }

        foreach (var i in coversToWait)
        {
            if (Setup.Telescopes[i].Cover is { } cover)
            {
                int failSafe = 0;
                CoverStatus cs;
                while ((finalCoverStateReached[i] = (cs = await PollDriverReadAsync(cover.Driver, cover.Driver.GetCoverStateAsync, CoverStatus.Unknown, cancellationToken)) == finalCoverState) is false
                    && cs is CoverStatus.Moving or CoverStatus.Unknown
                    && !cancellationToken.IsCancellationRequested
                    && SilentFor(cover.Driver) < MaxCoverSilence
                    && ++failSafe < IDeviceDriver.MAX_FAILSAFE
                )
                {
                    _logger.LogInformation("Cover {Cover} of telescope {TelescopeNumber} is still {CurrentState} while reaching {FinalCoverState}, waiting.",
                        cover, i + 1, cs, finalCoverState);
                    await _timeProvider.SleepAsync(TimeSpan.FromSeconds(3), cancellationToken);
                }

                var finalCoverStateAfterMoving = await PollDriverReadAsync(cover.Driver, cover.Driver.GetCoverStateAsync, CoverStatus.Unknown, cancellationToken);
                finalCoverStateReached[i] |= finalCoverStateAfterMoving == finalCoverState;

                if (!finalCoverStateReached[i])
                {
                    _logger.LogError("Failed to {CoverAction} cover of telescope {TelescopeNumber} after moving, current state {CurrentCoverState}",
                        shouldOpen ? "open" : "close",  i + 1, finalCoverStateAfterMoving);
                }
            }
        }

        return finalCoverStateReached.All(x => x);
    }



}
